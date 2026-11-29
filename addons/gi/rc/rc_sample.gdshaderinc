// Radiance Cascades sampling for spatial shaders. Uniforms are set by RcManager.cs.
// Same algorithm as sample_region()/sample_rc() in rc_scene.comp - keep them in sync.

group_uniforms rc;
uniform float rc_energy = 1.0;
uniform sampler2D rc_irradiance : filter_linear, repeat_disable;
// Visibility map: RC_VIS x RC_VIS hit distances per active level-0 probe (r16f).
uniform sampler2D rc_visibility : filter_nearest, repeat_disable;
// Per global level-0 probe (1 texel, RC_PROBE_DATA_WIDTH wide): xyz relocation offset,
// w = atlas slot + 1 (0 = disabled). Only active probes have tiles in rc_irradiance / rc_visibility.
uniform sampler2D rc_probe_data : filter_nearest, repeat_disable;
// Region table, 4 texels per region, sorted by priority (RcManager.PackRegionTexture):
//   [0] xyz min, w blend distance   [1] xyz max   [2] xyz level-0 origin, w spacing
//   [3] xyz level-0 probe counts, w first global level-0 probe
uniform sampler2D rc_regions : filter_nearest, repeat_disable;
uniform int rc_region_count = 0;
uniform int rc_vis_res = 12;
uniform float rc_vis_range = 2.0; // fraction of the region's level-0 spacing
uniform int rc_tile = 4; // directions per side of a level-0 probe = atlas tile size
uniform int rc_tiles_per_row = 1; // atlas tiles per row (irradiance and visibility)
uniform float rc_normal_bias = 0.25; // fraction of the region's level-0 spacing
uniform float rc_view_bias = 0.25; // fraction of the region's level-0 spacing
uniform bool rc_use_visibility = true; // debug: switch the per-probe visibility test off
group_uniforms;

const int RC_PROBE_DATA_WIDTH = 1024; // must match RcManager.ProbeDataWidth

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

vec4 rc_region(int r, int k) {
	return texelFetch(rc_regions, ivec2(r * 4 + k, 0), 0);
}

vec4 rc_probe(int gp) {
	return texelFetch(rc_probe_data, ivec2(gp % RC_PROBE_DATA_WIDTH, gp / RC_PROBE_DATA_WIDTH), 0);
}

vec4 rc_probe_irradiance(int slot, vec3 dir) {
	float s = float(rc_tile);
	vec2 origin = vec2(float(slot % rc_tiles_per_row), float(slot / rc_tiles_per_row)) * s;
	vec2 t = clamp((rc_oct_encode(dir) * 0.5 + 0.5) * s, vec2(0.5), vec2(s - 0.5));
	return texture(rc_irradiance, (origin + t) / vec2(textureSize(rc_irradiance, 0)));
}

float rc_probe_visibility(int slot, vec3 dir) {
	ivec2 t = clamp(ivec2((rc_oct_encode(dir) * 0.5 + 0.5) * float(rc_vis_res)), ivec2(0), ivec2(rc_vis_res - 1));
	ivec2 tile = ivec2(slot % rc_tiles_per_row, slot / rc_tiles_per_row) * rc_vis_res;
	return texelFetch(rc_visibility, tile + t, 0).x;
}

// One region's level-0 probes. Returns rgb = irradiance, a = total probe weight (0 = none usable).
// N = geometric normal (offset, probe weights), S = shading normal (irradiance direction, e.g. normal-mapped).
vec4 rc_sample_region(int r, vec3 P, vec3 N, vec3 S, vec3 V) {
	vec4 r2 = rc_region(r, 2);
	vec4 r3 = rc_region(r, 3);
	vec3 origin = r2.xyz;
	float spacing = r2.w;
	ivec3 counts = ivec3(r3.xyz + 0.5);
	int first = int(r3.w + 0.5);
	float range = rc_vis_range * spacing;

	vec3 Pb = P + N * (rc_normal_bias * spacing) + V * (rc_view_bias * spacing);
	vec3 rel = (Pb - origin) / spacing;
	ivec3 base = clamp(ivec3(floor(rel)), ivec3(0), counts - ivec3(2));
	vec3 alpha = clamp(rel - vec3(base), vec3(0.0), vec3(1.0));

	vec3 sum = vec3(0.0);
	float wsum = 0.0;
	for (int i = 0; i < 8; i++) {
		ivec3 off = ivec3(i & 1, (i >> 1) & 1, (i >> 2) & 1);
		ivec3 pc = base + off;
		int gp = first + pc.x + counts.x * (pc.y + counts.y * pc.z);
		vec4 pd = rc_probe(gp);
		if (pd.w < 0.5) {
			continue; // disabled probe (inside geometry / unused)
		}
		int slot = int(pd.w + 0.5) - 1;
		vec3 pp = origin + vec3(pc) * spacing + pd.xyz;
		vec3 tri = mix(vec3(1.0) - alpha, alpha, vec3(off));

		vec3 to_probe = normalize(pp - P);
		float wrap = (dot(to_probe, N) + 1.0) * 0.5;
		float w = wrap * wrap + 0.2;

		vec3 d = Pb - pp;
		float dist = length(d);
		float hit = rc_probe_visibility(slot, d / max(dist, 1e-4));
		if (rc_use_visibility && hit < range * 0.999) {
			float vis = clamp((hit - dist) / (0.1 * spacing) + 1.0, 0.0, 1.0);
			w *= vis * vis;
		}
		w = max(w, 1e-6);
		if (w < 0.2) {
			w *= w * w / 0.04;
		}

		vec4 irr = rc_probe_irradiance(slot, S);
		w *= tri.x * tri.y * tri.z * irr.a;
		sum += irr.rgb * w;
		wsum += w;
	}
	return wsum > 1e-5 ? vec4(sum / wsum, wsum) : vec4(0.0);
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
		vec4 s = rc_sample_region(r, P, N, S, V);
		if (s.a <= 1e-5) {
			continue;
		}
		vec3 e = min(P - bmin, bmax - P);
		float edge = smoothstep(0.0, 1.0, min(e.x, min(e.y, e.z)) / max(r0.w, 1e-3));
		float take = remaining * max(edge, 1e-3);
		result += s.rgb * take;
		remaining -= take;
	}
	float used = 1.0 - remaining;
	return used > 1e-6 ? vec4(result / used, 1.0) : vec4(0.0);
}
