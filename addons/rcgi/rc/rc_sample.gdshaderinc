// Radiance Cascades sampling for spatial shaders. Uniforms are set by RCGIManager.cs.
// The lookup itself is in rc_lookup.gdshaderinc (shared with the screen GI). rc_scene.comp's sample_region() /
// sample_rc() (bounce light at ray hits) follow the same algorithm on the GI's own buffers - keep them in sync.
// Every local and parameter is rcl_-prefixed: this code is added to any material's shader (rcgi_gi.gdshaderinc),
// and a local named like one of that shader's uniforms (albedo, roughness, color...) is a redefinition error.

group_uniforms rc;
uniform float rc_energy = 1.0;
uniform float rc_gamma = 1.0; // RCGI.Gamma: curve on the GI's brightness (1 = linear)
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
// Objects moving now (RCGIManager.PushMoverBoxes), 3 texels per box: the rows of world -> box space, where the
// box is |x|, |y|, |z| < 1. A probe inside one is left out at once: its light is from before the object
// got there, and its re-trace (which turns it off) comes a few frames later.
uniform sampler2D rc_mover_boxes : filter_nearest, repeat_disable;
uniform int rc_mover_count = 0;
// The first rc_mover_current are where the objects are now; the rest where they were in the last ~0.1 s:
// probes there were traced with the object over them, and are left out as well.
uniform int rc_mover_current = 0;
group_uniforms;

// Where rc_lookup.gdshaderinc finds the settings above.
#define RC_TILE rc_tile
#define RC_VIS_RES rc_vis_res
#define RC_SMOOTH_VIS rc_smooth_visibility
#define RC_VIS_RANGE rc_vis_range
#define RC_NORMAL_BIAS rc_normal_bias
#define RC_VIEW_BIAS rc_view_bias
#define RC_USE_VIS rc_use_visibility
#define RC_REGION_COUNT rc_region_count
#define RC_REGION_TABLE(i) rc_region_table[i]
#define RC_MOVER_ROW(i) texelFetch(rc_mover_boxes, ivec2(i, 0), 0)
#define RC_MOVER_COUNT rc_mover_count
#define RC_MOVER_CURRENT rc_mover_current
#include "res://addons/rcgi/rc/rc_lookup.gdshaderinc"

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

