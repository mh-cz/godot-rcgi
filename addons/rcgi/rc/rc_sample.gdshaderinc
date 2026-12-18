// Radiance Cascades sampling for spatial shaders. Uniforms are set by RCGIManager.cs.
// Same algorithm as sample_region()/sample_rc() in rc_scene.comp - keep them in sync.
// Every local and parameter is rcl_-prefixed: this code is added to any material's shader (rcgi_gi.gdshaderinc),
// and a local named like one of that shader's uniforms (albedo, roughness, color...) is a redefinition error.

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
float rc_probe_fade(float rcl_w) {
	return clamp(1.0 - (floor(rcl_w + 0.5) - rcl_w) / 0.45, 0.0, 1.0);
}

vec2 rc_sign_nz(vec2 rcl_v) {
	return vec2(rcl_v.x >= 0.0 ? 1.0 : -1.0, rcl_v.y >= 0.0 ? 1.0 : -1.0);
}

vec2 rc_oct_encode(vec3 rcl_dir) {
	vec3 rcl_n = rcl_dir / (abs(rcl_dir.x) + abs(rcl_dir.y) + abs(rcl_dir.z));
	vec2 rcl_p = rcl_n.xz;
	if (rcl_n.y < 0.0) {
		rcl_p = (1.0 - abs(rcl_p.yx)) * rc_sign_nz(rcl_p);
	}
	return rcl_p;
}

// Atlas tile of a slot: 2D Morton (Z-order) layout, so consecutive slots - which RCGIManager hands out in
// 3D Morton order of the probes - fill compact squares of tiles. A lookup's 8 neighbouring probes then
// read from one small patch of the atlas instead of several rows apart (texture-cache bound).
int rc_morton_compact(int rcl_v) {
	uint rcl_x = uint(rcl_v) & 0x55555555u;
	rcl_x = (rcl_x | (rcl_x >> 1u)) & 0x33333333u;
	rcl_x = (rcl_x | (rcl_x >> 2u)) & 0x0F0F0F0Fu;
	rcl_x = (rcl_x | (rcl_x >> 4u)) & 0x00FF00FFu;
	rcl_x = (rcl_x | (rcl_x >> 8u)) & 0x0000FFFFu;
	return int(rcl_x);
}

ivec2 rc_slot_tile(int rcl_slot) {
	return ivec2(rc_morton_compact(rcl_slot), rc_morton_compact(rcl_slot >> 1));
}

vec4 rc_region(int rcl_r, int rcl_k) {
	return rc_region_table[rcl_r * 4 + rcl_k];
}

vec4 rc_probe(int rcl_gp) {
	return texelFetch(rc_probe_data, ivec2(rcl_gp % RC_PROBE_DATA_WIDTH, rcl_gp / RC_PROBE_DATA_WIDTH), 0);
}

// The 2x2 texels around direction S in a probe's octahedral tile, and their bilinear weights - once per
// lookup (the same for all 8 probes). Texels past the tile's edge are folded across the octahedral seam
// onto the texel they continue into: a direction on a seam - straight down is all four corners - blends
// the texels on both sides. (Hardware filtering clamped inside the tile took one side only, picked by the
// sign of the normal's tiny x / z: on a ceiling, the screen normal's rounding then flipped the light
// between corners - tilted ~10 degrees apart - as the camera turned.)
ivec2 rc_oct_fold(ivec2 rcl_t, int rcl_s) {
	if (rcl_t.x < 0) {
		rcl_t = ivec2(-1 - rcl_t.x, rcl_s - 1 - rcl_t.y);
	} else if (rcl_t.x >= rcl_s) {
		rcl_t = ivec2(2 * rcl_s - 1 - rcl_t.x, rcl_s - 1 - rcl_t.y);
	}
	if (rcl_t.y < 0) {
		rcl_t = ivec2(rcl_s - 1 - rcl_t.x, -1 - rcl_t.y);
	} else if (rcl_t.y >= rcl_s) {
		rcl_t = ivec2(rcl_s - 1 - rcl_t.x, 2 * rcl_s - 1 - rcl_t.y);
	}
	return rcl_t;
}

void rc_irradiance_taps(vec3 rcl_S, out ivec2 rcl_t0, out ivec2 rcl_t1, out ivec2 rcl_t2, out ivec2 rcl_t3, out vec4 rcl_tw) {
	int rcl_s = rc_tile;
	vec2 rcl_tc = (rc_oct_encode(rcl_S) * 0.5 + 0.5) * float(rcl_s) - 0.5;
	ivec2 rcl_b = ivec2(floor(rcl_tc));
	vec2 rcl_f = rcl_tc - vec2(rcl_b);
	rcl_t0 = rc_oct_fold(rcl_b, rcl_s);
	rcl_t1 = rc_oct_fold(rcl_b + ivec2(1, 0), rcl_s);
	rcl_t2 = rc_oct_fold(rcl_b + ivec2(0, 1), rcl_s);
	rcl_t3 = rc_oct_fold(rcl_b + ivec2(1, 1), rcl_s);
	rcl_tw = vec4((1.0 - rcl_f.x) * (1.0 - rcl_f.y), rcl_f.x * (1.0 - rcl_f.y), (1.0 - rcl_f.x) * rcl_f.y, rcl_f.x * rcl_f.y);
}

vec4 rc_probe_irradiance_at(int rcl_slot, ivec2 rcl_t0, ivec2 rcl_t1, ivec2 rcl_t2, ivec2 rcl_t3, vec4 rcl_tw) {
	ivec2 rcl_o = rc_slot_tile(rcl_slot) * rc_tile;
	return texelFetch(rc_irradiance, rcl_o + rcl_t0, 0) * rcl_tw.x + texelFetch(rc_irradiance, rcl_o + rcl_t1, 0) * rcl_tw.y
		+ texelFetch(rc_irradiance, rcl_o + rcl_t2, 0) * rcl_tw.z + texelFetch(rc_irradiance, rcl_o + rcl_t3, 0) * rcl_tw.w;
}

// How visible a point at distance `dist` along `dir` is from the probe (0..1). The 2x2 map texels
// around the direction are each tested (one textureGather) and blended bilinearly, like filtered
// shadow-map lookups: testing only the nearest texel made the probe pop in and out along a hard line,
// a visible cut in the light next to thin occluders. Texels whose ray reached `range` hit nothing.
// inv_size = 1 / the visibility atlas size (once per lookup).
float rc_probe_visibility_factor(int rcl_slot, vec3 rcl_dir, float rcl_dist, float rcl_range, float rcl_ramp, vec2 rcl_inv_size) {
	float rcl_res = float(rc_vis_res);
	// Texel space, kept half a texel inside the tile so the 2x2 footprint stays in this probe's map.
	vec2 rcl_t = clamp((rc_oct_encode(rcl_dir) * 0.5 + 0.5) * rcl_res, vec2(0.5), vec2(rcl_res - 0.5));
	vec2 rcl_tile = vec2(rc_slot_tile(rcl_slot)) * rcl_res;
	if (!rc_smooth_visibility) {
		float rcl_hit = texelFetch(rc_visibility, ivec2(rcl_tile + rcl_t), 0).x; // nearest texel only
		return rcl_hit >= rcl_range * 0.999 ? 1.0 : clamp((rcl_hit - rcl_dist) / rcl_ramp + 1.0, 0.0, 1.0);
	}
	vec4 rcl_hits = textureGather(rc_visibility, (rcl_tile + rcl_t) * rcl_inv_size, 0);
	vec4 rcl_vis = clamp((rcl_hits - rcl_dist) / rcl_ramp + 1.0, 0.0, 1.0);
	rcl_vis = mix(rcl_vis, vec4(1.0), step(vec4(rcl_range * 0.999), rcl_hits));
	vec2 rcl_f = fract(rcl_t - 0.5);
	// textureGather order: x = (0,1), y = (1,1), z = (1,0), w = (0,0).
	return mix(mix(rcl_vis.w, rcl_vis.z, rcl_f.x), mix(rcl_vis.x, rcl_vis.y, rcl_f.x), rcl_f.y);
}

// One region's level-0 probes. Returns rgb = irradiance, a = total probe weight (0 = none usable).
// N = geometric normal (offset, probe weights), S = shading normal (irradiance direction, e.g. normal-mapped).
// fade = how far its probes here have faded in (weighted; 1 = all in): the region takes that share.
vec4 rc_sample_region(int rcl_r, vec3 rcl_P, vec3 rcl_N, vec3 rcl_S, vec3 rcl_V, out float rcl_fade) {
	vec4 rcl_r2 = rc_region(rcl_r, 2);
	vec4 rcl_r3 = rc_region(rcl_r, 3);
	vec3 rcl_origin = rcl_r2.xyz;
	float rcl_spacing = rcl_r2.w;
	ivec3 rcl_counts = ivec3(rcl_r3.xyz + 0.5);
	int rcl_first = int(rcl_r3.w + 0.5);
	int rcl_wrap_packed = int(rc_region(rcl_r, 1).w + 0.5);
	ivec3 rcl_wrap = ivec3(rcl_wrap_packed & 255, (rcl_wrap_packed >> 8) & 255, rcl_wrap_packed >> 16) * 4;
	float rcl_range = rc_vis_range * rcl_spacing;

	vec3 rcl_Pb = rcl_P + rcl_N * (rc_normal_bias * rcl_spacing) + rcl_V * (rc_view_bias * rcl_spacing);
	vec3 rcl_rel = (rcl_Pb - rcl_origin) / rcl_spacing;
	ivec3 rcl_base = clamp(ivec3(floor(rcl_rel)), ivec3(0), rcl_counts - ivec3(2));
	vec3 rcl_alpha = clamp(rcl_rel - vec3(rcl_base), vec3(0.0), vec3(1.0));

	ivec2 rcl_it0, rcl_it1, rcl_it2, rcl_it3;
	vec4 rcl_itw;
	rc_irradiance_taps(rcl_S, rcl_it0, rcl_it1, rcl_it2, rcl_it3, rcl_itw); // once per lookup, not per probe
	vec2 rcl_vis_inv_size = 1.0 / vec2(textureSize(rc_visibility, 0));

	vec3 rcl_sum = vec3(0.0);
	float rcl_wsum = 0.0, rcl_wfull = 0.0;
	for (int rcl_i = 0; rcl_i < 8; rcl_i++) {
		ivec3 rcl_off = ivec3(rcl_i & 1, (rcl_i >> 1) & 1, (rcl_i >> 2) & 1);
		ivec3 rcl_pc = rcl_base + rcl_off;
		ivec3 rcl_sc = (rcl_pc + rcl_wrap) % rcl_counts;
		int rcl_gp = rcl_first + rcl_sc.x + rcl_counts.x * (rcl_sc.y + rcl_counts.y * rcl_sc.z);
		vec4 rcl_pd = rc_probe(rcl_gp);
		if (rcl_pd.w < 0.5 || rcl_pd.w >= RC_PROBE_PENDING) {
			continue; // disabled probe (inside geometry / unused), or not lit yet
		}
		int rcl_slot = int(rcl_pd.w + 0.5) - 1;
		vec3 rcl_pp = rcl_origin + vec3(rcl_pc) * rcl_spacing + rcl_pd.xyz;
		vec3 rcl_tri = mix(vec3(1.0) - rcl_alpha, rcl_alpha, vec3(rcl_off));

#if defined(GI_ALPHA_BLEND) || defined(GI_ALPHA_SCISSOR)
		// Glass / cut-outs: nothing blocks the probes behind the surface (it doesn't count as geometry
		// for the visibility maps), and their light - arriving from behind - would show on the surface
		// as sharp-edged bright patches. What is behind already shows through the transparency.
		if (dot(rcl_pp - rcl_Pb, rcl_N) < 0.0) {
			continue;
		}
#endif
		vec3 rcl_to_probe = normalize(rcl_pp - rcl_P);
		float rcl_wrap = (dot(rcl_to_probe, rcl_N) + 1.0) * 0.5;
		float rcl_w = rcl_wrap * rcl_wrap + 0.2;

		vec3 rcl_d = rcl_Pb - rcl_pp;
		float rcl_dist = length(rcl_d);
		if (rc_use_visibility) {
			float rcl_vis = rc_probe_visibility_factor(rcl_slot, rcl_d / max(rcl_dist, 1e-4), rcl_dist, rcl_range, 0.1 * rcl_spacing, rcl_vis_inv_size);
			rcl_w *= rcl_vis * rcl_vis;
		}
		rcl_w = max(rcl_w, 1e-6);
		if (rcl_w < 0.2) {
			rcl_w *= rcl_w * rcl_w / 0.04;
		}

		vec4 rcl_irr = rc_probe_irradiance_at(rcl_slot, rcl_it0, rcl_it1, rcl_it2, rcl_it3, rcl_itw);
		rcl_w *= rcl_tri.x * rcl_tri.y * rcl_tri.z * rcl_irr.a;
		rcl_wfull += rcl_w;
		rcl_w *= rc_probe_fade(rcl_pd.w);
		rcl_sum += rcl_irr.rgb * rcl_w;
		rcl_wsum += rcl_w;
	}
	rcl_fade = rcl_wfull > 1e-5 ? rcl_wsum / rcl_wfull : 0.0;
	return rcl_wfull > 1e-5 ? vec4(rcl_sum / max(rcl_wsum, 1e-8), rcl_wfull) : vec4(0.0);
}

// Debug view: each region's share of the point as a colour (hue by region order, i.e. priority).
// Uses the same blend weights as rc_sample, ignoring probe validity.
vec3 rc_region_debug(vec3 rcl_P) {
	vec3 rcl_color = vec3(0.0);
	float rcl_remaining = 1.0;
	for (int rcl_r = 0; rcl_r < rc_region_count; rcl_r++) {
		vec4 rcl_r0 = rc_region(rcl_r, 0);
		vec3 rcl_bmin = rcl_r0.xyz;
		vec3 rcl_bmax = rc_region(rcl_r, 1).xyz;
		if (any(lessThan(rcl_P, rcl_bmin)) || any(greaterThan(rcl_P, rcl_bmax))) {
			continue;
		}
		vec3 rcl_e = min(rcl_P - rcl_bmin, rcl_bmax - rcl_P);
		float rcl_edge = smoothstep(0.0, 1.0, min(rcl_e.x, min(rcl_e.y, rcl_e.z)) / max(rcl_r0.w, 1e-3));
		float rcl_take = rcl_remaining * max(rcl_edge, 1e-3);
		float rcl_hue = fract(float(rcl_r) * 0.37);
		vec3 rcl_c = clamp(abs(mod(rcl_hue * 6.0 + vec3(0.0, 4.0, 2.0), 6.0) - 3.0) - 1.0, 0.0, 1.0);
		rcl_color += rcl_c * rcl_take;
		rcl_remaining -= rcl_take;
	}
	return rcl_color;
}

// How much a region's sample can be trusted, from its total probe weight (rgb/a of the sample): near
// zero where its probes are nearly all behind walls or disabled - e.g. on the outside of a room whose
// volume ends just past its walls. Such a region hands the point over to the next one instead of
// shading it with its few, dark, barely visible probes.
float rc_region_confidence(float rcl_w) {
	return smoothstep(0.01, 0.15, rcl_w);
}

// Returns rgb = irradiance, a = 1 if some region covers the point with usable probes.
// Regions are sorted by priority; each takes its share (fading out over its blend distance at its
// faces) of what higher-priority regions left.
vec4 rc_sample(vec3 rcl_P, vec3 rcl_N, vec3 rcl_S, vec3 rcl_V) {
	vec3 rcl_result = vec3(0.0);
	float rcl_remaining = 1.0;
	for (int rcl_r = 0; rcl_r < rc_region_count; rcl_r++) {
		if (rcl_remaining <= 1e-4) {
			break;
		}
		vec4 rcl_r0 = rc_region(rcl_r, 0);
		vec3 rcl_bmin = rcl_r0.xyz;
		vec3 rcl_bmax = rc_region(rcl_r, 1).xyz;
		if (any(lessThan(rcl_P, rcl_bmin)) || any(greaterThan(rcl_P, rcl_bmax))) {
			continue;
		}
		float rcl_fade;
		vec4 rcl_s = rc_sample_region(rcl_r, rcl_P, rcl_N, rcl_S, rcl_V, rcl_fade);
		if (rcl_s.a <= 1e-5 || rcl_fade <= 1e-4) {
			continue;
		}
		vec3 rcl_e = min(rcl_P - rcl_bmin, rcl_bmax - rcl_P);
		float rcl_edge = smoothstep(0.0, 1.0, min(rcl_e.x, min(rcl_e.y, rcl_e.z)) / max(rcl_r0.w, 1e-3));
		// Probes fading in take only their share: the rest still comes from the regions below.
		float rcl_take = rcl_remaining * max(rcl_edge * rc_region_confidence(rcl_s.a) * rcl_fade, 1e-3);
		rcl_result += rcl_s.rgb * rcl_take;
		rcl_remaining -= rcl_take;
	}
	float rcl_used = 1.0 - rcl_remaining;
	return rcl_used > 1e-6 ? vec4(rcl_result / rcl_used, 1.0) : vec4(0.0);
}
