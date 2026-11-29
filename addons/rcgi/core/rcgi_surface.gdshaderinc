// Level material body: a minimal StandardMaterial3D replacement whose ambient light comes from the
// Radiance Cascades (RCGIScene.Mode): 0 = engine ambient, 1 = Radiance Cascades.
// IRRADIANCE/RADIANCE override the engine's ambient + reflection. Godot applies SDFGI and VoxelGI
// after this, so keep them off in scenes that use RC.
//
// Included by rcgi_surface.gdshader (opaque, back faces culled) and by the variants RCGIScene builds per
// source material (shader_type + render_mode, then these defines before the include):
//   GI_DOUBLE_SIDED  render_mode cull_disabled: back faces lit with the flipped normal
//   GI_ALPHA_SCISSOR alpha-tested (alpha scissor / hash materials)
//   GI_ALPHA_BLEND   alpha-blended (alpha / depth pre-pass materials)
//   GI_NORMAL_MAP    normal-mapped: direct light and the GI lookup use the perturbed normal

uniform vec4 albedo : source_color = vec4(1.0);
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable, hint_default_white;
uniform vec3 uv1_scale = vec3(1.0);
uniform vec3 uv1_offset = vec3(0.0);
uniform float alpha_scissor_threshold : hint_range(0.0, 1.0) = 0.5;
uniform float roughness : hint_range(0.0, 1.0) = 0.9;
uniform vec4 emission_color : source_color = vec4(0.0, 0.0, 0.0, 1.0);
uniform float emission_energy = 0.0;
#ifdef GI_NORMAL_MAP
uniform sampler2D normal_texture : hint_roughness_normal, filter_linear_mipmap_anisotropic, repeat_enable;
uniform float normal_scale = 1.0;
#endif
uniform int rcgi_mode = 0;
uniform int rcgi_debug = 0;
// Character occlusion (RCGIScene.UpdateCapsules, CharactersAffectGi off): 2 texels per capsule,
// (end a, radius) and (end b, 0); skipped outside the bounding sphere (xyz centre, w radius).
uniform sampler2D rcgi_capsules : filter_nearest, repeat_disable;
uniform int rcgi_capsule_count = 0;
uniform vec4 rcgi_capsule_bounds = vec4(0.0);
uniform float rcgi_capsule_strength = 1.0;
uniform bool rcgi_capsule_receive = true; // false on characters' own materials // 1 = show only the GI (indirect) light; 2 = RC region map (colour = region share)

#include "res://addons/rcgi/rc/rc_sample.gdshaderinc"

// Ambient occlusion of the capsules at P (normal N): per capsule the cosine-weighted solid angle of a
// sphere at its closest axis point, (r / l)^2 * max(cos, 0), at most 0.6 per capsule.
float rcgi_capsule_occlusion(vec3 P, vec3 N) {
	if (!rcgi_capsule_receive || rcgi_capsule_count == 0 || distance(P, rcgi_capsule_bounds.xyz) > rcgi_capsule_bounds.w) {
		return 1.0;
	}
	float vis = 1.0;
	for (int i = 0; i < rcgi_capsule_count; i++) {
		vec4 a = texelFetch(rcgi_capsules, ivec2(i * 2, 0), 0);
		vec3 b = texelFetch(rcgi_capsules, ivec2(i * 2 + 1, 0), 0).xyz;
		vec3 ba = b - a.xyz;
		float h = clamp(dot(P - a.xyz, ba) / max(dot(ba, ba), 1e-6), 0.0, 1.0);
		vec3 d = a.xyz + ba * h - P;
		float l2 = max(dot(d, d), 1e-6);
		float o = max(dot(N, d) * inversesqrt(l2), 0.0) * a.w * a.w / max(l2, a.w * a.w);
		vis *= 1.0 - min(o, 0.6); // capped: a foot capsule dipping into the floor would go black
	}
	return mix(1.0, vis, rcgi_capsule_strength);
}

varying vec3 v_world_pos;
varying vec3 v_world_normal;

void vertex() {
	UV = UV * uv1_scale.xy + uv1_offset.xy;
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize(MODEL_NORMAL_MATRIX * NORMAL);
}

void fragment() {
	vec4 tex = texture(albedo_texture, UV);
	ALBEDO = albedo.rgb * tex.rgb;
	ROUGHNESS = roughness;
	EMISSION = emission_color.rgb * emission_energy;
#ifdef GI_NORMAL_MAP
	vec3 nm = texture(normal_texture, UV).rgb;
	NORMAL_MAP = nm;
	NORMAL_MAP_DEPTH = normal_scale;
#endif
#ifdef GI_ALPHA_SCISSOR
	ALPHA = albedo.a * tex.a;
	ALPHA_SCISSOR_THRESHOLD = alpha_scissor_threshold;
#endif
#ifdef GI_ALPHA_BLEND
	ALPHA = albedo.a * tex.a;
#endif

	vec4 gi = vec4(0.0); // a = 0 keeps the engine's ambient
	if (rcgi_mode != 0) {
		vec3 n = normalize(v_world_normal);
#ifdef GI_DOUBLE_SIDED
		n = FRONT_FACING ? n : -n;
#endif
		vec3 s = n;
#ifdef GI_NORMAL_MAP
		// The perturbation Godot applies for direct light (NORMAL is view space, already flipped on
		// back faces). Only the irradiance lookup uses it; probe choice and bias keep the geometric
		// normal so a steep bump can't reach probes behind the surface.
		vec2 nxy = nm.xy * 2.0 - 1.0;
		vec3 bumped = TANGENT * nxy.x + BINORMAL * nxy.y + NORMAL * sqrt(max(0.0, 1.0 - dot(nxy, nxy)));
		s = normalize((INV_VIEW_MATRIX * vec4(normalize(mix(NORMAL, bumped, normal_scale)), 0.0)).xyz);
#endif
		vec3 v = normalize(CAMERA_POSITION_WORLD - v_world_pos);
		vec4 rc = rc_sample(v_world_pos, n, s, v);
		gi = vec4(rc.rgb * rc_energy * rcgi_capsule_occlusion(v_world_pos, n), rc.a);
	}
	IRRADIANCE = gi;
	// Rough materials: use the diffuse GI as a stand-in for reflections, otherwise interiors pick
	// up bright sky reflections.
	RADIANCE = gi;
	if (rcgi_debug == 1) {
		// GI-only view: no direct light or reflections, irradiance shown as emission.
		ALBEDO = vec3(0.0);
		SPECULAR = 0.0;
		EMISSION = gi.rgb;
	} else if (rcgi_debug == 2) {
		// Region map: which RC region shades this point; blend bands show as colour gradients.
		ALBEDO = vec3(0.0);
		SPECULAR = 0.0;
		EMISSION = rc_region_debug(v_world_pos) * 0.5;
	}
}
