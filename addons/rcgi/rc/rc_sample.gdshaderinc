// Radiance Cascades sampling for spatial shaders. Uniforms are set by RCGIManager.cs.
// Same algorithm as sample_region()/sample_rc() in rc_scene.comp - keep them in sync.

group_uniforms rc;
uniform float rc_energy = 1.0;
uniform sampler2D rc_irradiance : filter_linear, repeat_disable;
// Visibility map: RC_VIS x RC_VIS hit distances per active level-0 probe (r16f).
uniform sampler2D rc_visibility : filter_nearest, repeat_disable;
// Per global level-0 probe (1 texel, RC_PROBE_DATA_WIDTH wide): xyz relocation offset,
// w = atlas slot + 1 (0 = disabled). Only active probes have tiles in rc_irradiance / rc_visibility.
uniform sampler2D rc_probe_data : filter_nearest, repeat_disable;
// Region table, 4 vec4 per region, sorted by priority (RCGIManager.PackRegionTexture; RCGIManager.MaxRegions):
//   [0] xyz min, w blend distance   [1] xyz max, w level-0 wrap in bricks (x + 256 y + 65536 z)
//   [2] xyz level-0 origin, w spacing   [3] xyz level-0 probe counts, w first global level-0 probe
// Probe data is stored wrapped (camera-following regions scroll): storage = (logical + wrap) mod counts.
// A uniform array, not a texture: every pixel tests every region, and uniform reads are nearly free.
uniform vec4 rc_region_table[64];
uniform int rc_region_count = 0;
uniform int rc_vis_res = 12;
uniform float rc_vis_range = 2.0; // fraction of the region's level-0 spacing
uniform int rc_tile = 8; // irradiance atlas tile size (RCGIManager.IrradianceResolution)
uniform float rc_normal_bias = 0.25; // fraction of the region's level-0 spacing
uniform float rc_view_bias = 0.25; // fraction of the region's level-0 spacing
uniform bool rc_use_visibility = true; // debug: switch the per-probe visibility test off
uniform bool rc_smooth_visibility = true; // RCGIScene.SmoothVisibility: 2x2 filtered test, else nearest texel
group_uniforms;

const int RC_PROBE_DATA_WIDTH = 1024; // must match RCGIManager.ProbeDataWidth
const float RC_PROBE_PENDING = 4194304.0; // rc_common PROBE_PENDING: on, but no light yet

// A probe that just got its light fades in (RCGI.FadeInTime): its slot value sits up to 0.45 below
// slot + 1 meanwhile (rounding still gives the slot). 0 = just came on, 1 = fully in.
float rc_probe_fade(float w) {
	return clamp(1.0 - (floor(w + 0.5) - w) / 0.45, 0.0, 1.0);
}

vec2 rc_sign_nz(vec2 v) {
	return vec2(v.x >= 0.0 ? 1.0 : -1.0, v.y >= 0.0 ? 1.0 : -1.0);
}

vec2 rc_oct_encode(vec3 dir) {
	vec3 n = dir / (abs(dir.x) + abs(dir.y) + abs(dir.z));
	vec2 p = n.xz;
	if (n.y < 0.0) {
		p = (1.0 - abs(p.yx)) * rc_sign_nz(p);
	}
	return p;
}

// Atlas tile of a slot: 2D Morton (Z-order) layout, so consecutive slots - which RCGIManager hands out in
// 3D Morton order of the probes - fill compact squares of tiles. A lookup's 8 neighbouring probes then
// read from one small patch of the atlas instead of several rows apart (texture-cache bound).
int rc_morton_compact(int v) {
	uint x = uint(v) & 0x55555555u;
	x = (x | (x >> 1u)) & 0x33333333u;
	x = (x | (x >> 2u)) & 0x0F0F0F0Fu;
	x = (x | (x >> 4u)) & 0x00FF00FFu;
	x = (x | (x >> 8u)) & 0x0000FFFFu;
	return int(x);
}

ivec2 rc_slot_tile(int slot) {
	return ivec2(rc_morton_compact(slot), rc_morton_compact(slot >> 1));
}

vec4 rc_region(int r, int k) {
	return rc_region_table[r * 4 + k];
}

vec4 rc_probe(int gp) {
	return texelFetch(rc_probe_data, ivec2(gp % RC_PROBE_DATA_WIDTH, gp / RC_PROBE_DATA_WIDTH), 0);
}

// The 2x2 texels around direction S in a probe's octahedral tile, and their bilinear weights - once per
// lookup (the same for all 8 probes). Texels past the tile's edge are folded across the octahedral seam
// onto the texel they continue into: a direction on a seam - straight down is all four corners - blends
// the texels on both sides. (Hardware filtering clamped inside the tile took one side only, picked by the
// sign of the normal's tiny x / z: on a ceiling, the screen normal's rounding then flipped the light
// between corners - tilted ~10 degrees apart - as the camera turned.)
ivec2 rc_oct_fold(ivec2 t, int s) {
	if (t.x < 0) {
		t = ivec2(-1 - t.x, s - 1 - t.y);
	} else if (t.x >= s) {
		t = ivec2(2 * s - 1 - t.x, s - 1 - t.y);
	}
	if (t.y < 0) {
		t = ivec2(s - 1 - t.x, -1 - t.y);
	} else if (t.y >= s) {
		t = ivec2(s - 1 - t.x, 2 * s - 1 - t.y);
	}
	return t;
}

void rc_irradiance_taps(vec3 S, out ivec2 t0, out ivec2 t1, out ivec2 t2, out ivec2 t3, out vec4 tw) {
	int s = rc_tile;
	vec2 tc = (rc_oct_encode(S) * 0.5 + 0.5) * float(s) - 0.5;
	ivec2 b = ivec2(floor(tc));
	vec2 f = tc - vec2(b);
	t0 = rc_oct_fold(b, s);
	t1 = rc_oct_fold(b + ivec2(1, 0), s);
	t2 = rc_oct_fold(b + ivec2(0, 1), s);
	t3 = rc_oct_fold(b + ivec2(1, 1), s);
	tw = vec4((1.0 - f.x) * (1.0 - f.y), f.x * (1.0 - f.y), (1.0 - f.x) * f.y, f.x * f.y);
}

vec4 rc_probe_irradiance_at(int slot, ivec2 t0, ivec2 t1, ivec2 t2, ivec2 t3, vec4 tw) {
	ivec2 o = rc_slot_tile(slot) * rc_tile;
	return texelFetch(rc_irradiance, o + t0, 0) * tw.x + texelFetch(rc_irradiance, o + t1, 0) * tw.y
		+ texelFetch(rc_irradiance, o + t2, 0) * tw.z + texelFetch(rc_irradiance, o + t3, 0) * tw.w;
}

// How visible a point at distance `dist` along `dir` is from the probe (0..1). The 2x2 map texels
// around the direction are each tested (one textureGather) and blended bilinearly, like filtered
// shadow-map lookups: testing only the nearest texel made the probe pop in and out along a hard line,
// a visible cut in the light next to thin occluders. Texels whose ray reached `range` hit nothing.
// inv_size = 1 / the visibility atlas size (once per lookup).
float rc_probe_visibility_factor(int slot, vec3 dir, float dist, float range, float ramp, vec2 inv_size) {
	float res = float(rc_vis_res);
	// Texel space, kept half a texel inside the tile so the 2x2 footprint stays in this probe's map.
	vec2 t = clamp((rc_oct_encode(dir) * 0.5 + 0.5) * res, vec2(0.5), vec2(res - 0.5));
	vec2 tile = vec2(rc_slot_tile(slot)) * res;
	if (!rc_smooth_visibility) {
		float hit = texelFetch(rc_visibility, ivec2(tile + t), 0).x; // nearest texel only
		return hit >= range * 0.999 ? 1.0 : clamp((hit - dist) / ramp + 1.0, 0.0, 1.0);
	}
	vec4 hits = textureGather(rc_visibility, (tile + t) * inv_size, 0);
	vec4 vis = clamp((hits - dist) / ramp + 1.0, 0.0, 1.0);
	vis = mix(vis, vec4(1.0), step(vec4(range * 0.999), hits));
	vec2 f = fract(t - 0.5);
	// textureGather order: x = (0,1), y = (1,1), z = (1,0), w = (0,0).
	return mix(mix(vis.w, vis.z, f.x), mix(vis.x, vis.y, f.x), f.y);
}

// One region's level-0 probes. Returns rgb = irradiance, a = total probe weight (0 = none usable).
// N = geometric normal (offset, probe weights), S = shading normal (irradiance direction, e.g. normal-mapped).
// fade = how far its probes here have faded in (weighted; 1 = all in): the region takes that share.
vec4 rc_sample_region(int r, vec3 P, vec3 N, vec3 S, vec3 V, out float fade) {
	vec4 r2 = rc_region(r, 2);
	vec4 r3 = rc_region(r, 3);
	vec3 origin = r2.xyz;
	float spacing = r2.w;
	ivec3 counts = ivec3(r3.xyz + 0.5);
	int first = int(r3.w + 0.5);
	int wrap_packed = int(rc_region(r, 1).w + 0.5);
	ivec3 wrap = ivec3(wrap_packed & 255, (wrap_packed >> 8) & 255, wrap_packed >> 16) * 4;
	float range = rc_vis_range * spacing;

	vec3 Pb = P + N * (rc_normal_bias * spacing) + V * (rc_view_bias * spacing);
	vec3 rel = (Pb - origin) / spacing;
	ivec3 base = clamp(ivec3(floor(rel)), ivec3(0), counts - ivec3(2));
	vec3 alpha = clamp(rel - vec3(base), vec3(0.0), vec3(1.0));

	ivec2 it0, it1, it2, it3;
	vec4 itw;
	rc_irradiance_taps(S, it0, it1, it2, it3, itw); // once per lookup, not per probe
	vec2 vis_inv_size = 1.0 / vec2(textureSize(rc_visibility, 0));

	vec3 sum = vec3(0.0);
	float wsum = 0.0, wfull = 0.0;
	for (int i = 0; i < 8; i++) {
		ivec3 off = ivec3(i & 1, (i >> 1) & 1, (i >> 2) & 1);
		ivec3 pc = base + off;
		ivec3 sc = (pc + wrap) % counts;
		int gp = first + sc.x + counts.x * (sc.y + counts.y * sc.z);
		vec4 pd = rc_probe(gp);
		if (pd.w < 0.5 || pd.w >= RC_PROBE_PENDING) {
			continue; // disabled probe (inside geometry / unused), or not lit yet
		}
		int slot = int(pd.w + 0.5) - 1;
		vec3 pp = origin + vec3(pc) * spacing + pd.xyz;
		vec3 tri = mix(vec3(1.0) - alpha, alpha, vec3(off));

#if defined(GI_ALPHA_BLEND) || defined(GI_ALPHA_SCISSOR)
		// Glass / cut-outs: nothing blocks the probes behind the surface (it doesn't count as geometry
		// for the visibility maps), and their light - arriving from behind - would show on the surface
		// as sharp-edged bright patches. What is behind already shows through the transparency.
		if (dot(pp - Pb, N) < 0.0) {
			continue;
		}
#endif
		vec3 to_probe = normalize(pp - P);
		float wrap = (dot(to_probe, N) + 1.0) * 0.5;
		float w = wrap * wrap + 0.2;

		vec3 d = Pb - pp;
		float dist = length(d);
		if (rc_use_visibility) {
			float vis = rc_probe_visibility_factor(slot, d / max(dist, 1e-4), dist, range, 0.1 * spacing, vis_inv_size);
			w *= vis * vis;
		}
		w = max(w, 1e-6);
		if (w < 0.2) {
			w *= w * w / 0.04;
		}

		vec4 irr = rc_probe_irradiance_at(slot, it0, it1, it2, it3, itw);
		w *= tri.x * tri.y * tri.z * irr.a;
		wfull += w;
		w *= rc_probe_fade(pd.w);
		sum += irr.rgb * w;
		wsum += w;
	}
	fade = wfull > 1e-5 ? wsum / wfull : 0.0;
	return wfull > 1e-5 ? vec4(sum / max(wsum, 1e-8), wfull) : vec4(0.0);
}

// Debug view: each region's share of the point as a colour (hue by region order, i.e. priority).
// Uses the same blend weights as rc_sample, ignoring probe validity.
vec3 rc_region_debug(vec3 P) {
	vec3 color = vec3(0.0);
	float remaining = 1.0;
	for (int r = 0; r < rc_region_count; r++) {
		vec4 r0 = rc_region(r, 0);
		vec3 bmin = r0.xyz;
		vec3 bmax = rc_region(r, 1).xyz;
		if (any(lessThan(P, bmin)) || any(greaterThan(P, bmax))) {
			continue;
		}
		vec3 e = min(P - bmin, bmax - P);
		float edge = smoothstep(0.0, 1.0, min(e.x, min(e.y, e.z)) / max(r0.w, 1e-3));
		float take = remaining * max(edge, 1e-3);
		float hue = fract(float(r) * 0.37);
		vec3 c = clamp(abs(mod(hue * 6.0 + vec3(0.0, 4.0, 2.0), 6.0) - 3.0) - 1.0, 0.0, 1.0);
		color += c * take;
		remaining -= take;
	}
	return color;
}

// How much a region's sample can be trusted, from its total probe weight (rgb/a of the sample): near
// zero where its probes are nearly all behind walls or disabled - e.g. on the outside of a room whose
// volume ends just past its walls. Such a region hands the point over to the next one instead of
// shading it with its few, dark, barely visible probes.
float rc_region_confidence(float w) {
	return smoothstep(0.01, 0.15, w);
}

// Returns rgb = irradiance, a = 1 if some region covers the point with usable probes.
// Regions are sorted by priority; each takes its share (fading out over its blend distance at its
// faces) of what higher-priority regions left.
vec4 rc_sample(vec3 P, vec3 N, vec3 S, vec3 V) {
	vec3 result = vec3(0.0);
	float remaining = 1.0;
	for (int r = 0; r < rc_region_count; r++) {
		if (remaining <= 1e-4) {
			break;
		}
		vec4 r0 = rc_region(r, 0);
		vec3 bmin = r0.xyz;
		vec3 bmax = rc_region(r, 1).xyz;
		if (any(lessThan(P, bmin)) || any(greaterThan(P, bmax))) {
			continue;
		}
		float fade;
		vec4 s = rc_sample_region(r, P, N, S, V, fade);
		if (s.a <= 1e-5 || fade <= 1e-4) {
			continue;
		}
		vec3 e = min(P - bmin, bmax - P);
		float edge = smoothstep(0.0, 1.0, min(e.x, min(e.y, e.z)) / max(r0.w, 1e-3));
		// Probes fading in take only their share: the rest still comes from the regions below.
		float take = remaining * max(edge * rc_region_confidence(s.a) * fade, 1e-3);
		result += s.rgb * take;
		remaining -= take;
	}
	float used = 1.0 - remaining;
	return used > 1e-6 ? vec4(result / used, 1.0) : vec4(0.0);
}
