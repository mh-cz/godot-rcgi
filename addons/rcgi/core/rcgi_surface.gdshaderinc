// Fallback level material: a minimal StandardMaterial3D replacement with RCGI's indirect light
// (rcgi_gi.gdshaderinc). RCGI shows a StandardMaterial3D with the engine's own generated code for it, GI
// added (RCGI.Materials.cs); this stands in until that code has arrived (a frame), and wherever the engine
// doesn't hand it out.
//
// Included by rcgi_surface.gdshader (opaque, back faces culled) and by the variants RCGI builds per
// source material (shader_type + render_mode, then these defines before the include):
//   GI_DOUBLE_SIDED  render_mode cull_disabled (NORMAL already faces the camera on back faces)
//   GI_ALPHA_SCISSOR alpha-tested (alpha scissor / hash materials)
//   GI_ALPHA_BLEND   alpha-blended (alpha / depth pre-pass materials)
//   GI_NORMAL_MAP    normal-mapped: direct light and the GI lookup use the perturbed normal
//   GI_TRIPLANAR     uv1 triplanar mapping (as StandardMaterial3D's uv1_triplanar), with
//   GI_TRIPLANAR_WORLD  in world space (uv1_world_triplanar) instead of the mesh's own

#define RCGI_LIGHT
#ifdef GI_ALPHA_BLEND
#define RCGI_ALPHA_BLEND
#endif
#include "res://addons/rcgi/core/rcgi_gi.gdshaderinc"

uniform vec4 albedo : source_color = vec4(1.0);
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap_anisotropic, repeat_enable, hint_default_white;
uniform vec3 uv1_scale = vec3(1.0);
uniform vec3 uv1_offset = vec3(0.0);
#ifdef GI_TRIPLANAR
uniform float uv1_blend_sharpness = 1.0;
varying vec3 v_triplanar_pos;
varying vec3 v_triplanar_weights;

// StandardMaterial3D's triplanar_texture: the three planar projections blended by the normal.
vec4 rcgi_triplanar(sampler2D s, vec3 w, vec3 p) {
	return texture(s, p.xy) * w.z + texture(s, p.xz) * w.y + texture(s, p.zy * vec2(-1.0, 1.0)) * w.x;
}
#endif
uniform float alpha_scissor_threshold : hint_range(0.0, 1.0) = 0.5;
uniform float roughness : hint_range(0.0, 1.0) = 0.9;
uniform float metallic : hint_range(0.0, 1.0) = 0.0;
uniform vec4 emission_color : source_color = vec4(0.0, 0.0, 0.0, 1.0);
uniform float emission_energy = 0.0;
#ifdef GI_NORMAL_MAP
uniform sampler2D normal_texture : hint_roughness_normal, filter_linear_mipmap_anisotropic, repeat_enable;
uniform float normal_scale = 1.0;
#endif

void vertex() {
#ifdef GI_TRIPLANAR
	// Same projection, tangents and weights as StandardMaterial3D.
#ifdef GI_TRIPLANAR_WORLD
	vec3 tn = normalize(MODEL_NORMAL_MATRIX * NORMAL);
	v_triplanar_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz * uv1_scale + uv1_offset;
#else
	vec3 tn = NORMAL;
	v_triplanar_pos = VERTEX * uv1_scale + uv1_offset;
#endif
	vec3 an = abs(tn);
	TANGENT = normalize(vec3(0.0, 0.0, -1.0) * an.x + vec3(1.0, 0.0, 0.0) * an.y + vec3(1.0, 0.0, 0.0) * an.z);
	BINORMAL = normalize(vec3(0.0, 1.0, 0.0) * an.x + vec3(0.0, 0.0, -1.0) * an.y + vec3(0.0, 1.0, 0.0) * an.z);
	v_triplanar_weights = pow(an, vec3(uv1_blend_sharpness));
	v_triplanar_weights /= dot(v_triplanar_weights, vec3(1.0));
	v_triplanar_pos *= vec3(1.0, -1.0, 1.0);
#else
	UV = UV * uv1_scale.xy + uv1_offset.xy;
#endif
}

void fragment() {
#ifdef GI_TRIPLANAR
	vec4 tex = rcgi_triplanar(albedo_texture, v_triplanar_weights, v_triplanar_pos);
#else
	vec4 tex = texture(albedo_texture, UV);
#endif
	ALBEDO = albedo.rgb * tex.rgb;
	ROUGHNESS = roughness;
	METALLIC = metallic;
	EMISSION = emission_color.rgb * emission_energy;
#ifdef GI_NORMAL_MAP
#ifdef GI_TRIPLANAR
	NORMAL_MAP = rcgi_triplanar(normal_texture, v_triplanar_weights, v_triplanar_pos).rgb;
#else
	NORMAL_MAP = texture(normal_texture, UV).rgb;
#endif
	NORMAL_MAP_DEPTH = normal_scale;
#endif
#ifdef GI_ALPHA_SCISSOR
	ALPHA = albedo.a * tex.a;
	ALPHA_SCISSOR_THRESHOLD = alpha_scissor_threshold;
#endif
#ifdef GI_ALPHA_BLEND
	ALPHA = albedo.a * tex.a;
#endif
	RCGI_APPLY;
}
