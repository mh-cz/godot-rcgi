// RCGI's indirect light for any spatial shader. RCGI adds this to every material it shows (StandardMaterial3D
// through the engine's own generated code, other shaders by injection), and a shader of your own can opt in:
//
//     shader_type spatial;
//     #define RCGI_LIGHT          // optional: RCGI's light() (contact shadows); leave out if you have a light()
//     #define RCGI_ALPHA_BLEND    // only if the shader is alpha-blended (writes ALPHA, no alpha scissor / hash)
//     #include "res://addons/rcgi/core/rcgi_gi.gdshaderinc"
//     void fragment() {
//         ... your code ...
//         RCGI_APPLY;         // last: reads VERTEX, NORMAL, ROUGHNESS; writes IRRADIANCE / RADIANCE
//     }
//
// Your own light() can still have RCGI's contact shadows: ATTENUATION * RCGI_CONTACT_SHADOW.
// RCGI then feeds the shader its uniforms (all rcgi_ / rc_), and leaves every other uniform alone.
//
// IRRADIANCE / RADIANCE override the engine's ambient + reflection (a = 0 keeps the engine's ambient). Godot
// applies SDFGI and VoxelGI after this, so keep them off in scenes that use RC.
//
// Every local and parameter is rcl_-prefixed: this code is added to any material's shader,
// and a local named like one of that shader's uniforms (albedo, roughness, color...) is a redefinition error.

#include "res://addons/rcgi/rc/rc_sample.gdshaderinc"

uniform int rcgi_mode = 0; // 0 = engine ambient, 1 = Radiance Cascades
uniform int rcgi_debug = 0; // 1 = only the GI (indirect) light; 2 = RC region map; 3 = contact shadow mask
// Skeleton mesh occlusion (RCGIScene.UpdateCapsules, SkeletonMeshesAffectGi off): 2 texels per capsule,
// (end a, radius) and (end b, 0); skipped outside the bounding sphere (xyz centre, w radius) in texel 128.
uniform sampler2D rcgi_capsules : filter_nearest, repeat_disable;
uniform int rcgi_capsule_count = 0;
uniform float rcgi_capsule_strength = 1.0;
uniform bool rcgi_capsule_receive = true; // false on skeleton meshes' own materials
// Moving objects the GI leaves out while they move (RCGI.MovingObjectsAffectGi off, RCGIManager.UploadOccluders):
// 4 texels per box (centre, then its half-axes x, y, z); skipped outside the bounding sphere in texel 128.
uniform sampler2D rcgi_occluders : filter_nearest, repeat_disable;
uniform int rcgi_occluder_count = 0;
uniform float rcgi_occluder_strength = 1.0;
// Contact shadows (RCGIScene.ContactShadows, RCGIContactShadows): a screen mask with one channel per
// light, computed after the depth prepass; light() finds which of rcgi_contact_lights (world xyz
// position, w = 1, or direction to the light, w = 2; w = 0 unused) it is lighting and multiplies by it.
// (Reading the depth texture here would move these materials out of the opaque pass.)
uniform bool rcgi_contact_on = false;
uniform sampler2D rcgi_contact_mask : filter_nearest, repeat_disable, hint_default_white;
uniform sampler2D rcgi_contact_mask_depth : filter_nearest, repeat_disable; // view depth per mask sample
uniform int rcgi_contact_scale = 1; // full-res pixels per mask pixel (RCGI.ContactShadowResolution)
uniform vec4 rcgi_contact_lights[4];
// Screen GI (RCGIScreenGi): this pixel's irradiance, a = 1 where GI covers it, made after the depth
// prepass. Opaque materials only read it: the GI lookup itself (rc_sample) is in the compute pass, as its
// code here made every pixel slower to shade (registers) even where it never ran. Alpha-blended materials
// aren't in the depth prepass, so they still look it up themselves (RCGI_ALPHA_BLEND).
uniform bool rcgi_screen_gi_on = false;
uniform sampler2D rcgi_screen_gi : filter_nearest, repeat_disable;
// Traced reflections (RCGI.Reflections, rcgi_reflect.comp, drawn with the screen GI): radiance along the
// mirror direction, a = view depth like rcgi_screen_gi; for surfaces up to rcgi_reflect_roughness
// (< 0: off). Opaque materials only.
uniform float rcgi_reflect_roughness = -1.0;
uniform sampler2D rcgi_reflection : filter_nearest, repeat_disable;
uniform int rcgi_reflect_scale = 1; // full-res pixels per reflection texel (RCGI.ReflectionResolution)

varying vec3 rcgi_v_world_pos;
varying vec4 rcgi_v_contact; // contact shadow mask at this pixel, one channel per rcgi_contact_lights

// Ambient occlusion of the capsules at P (normal N): per capsule the cosine-weighted solid angle of a
// sphere at its closest axis point, (r / l)^2 * max(cos, 0), at most 0.6 per capsule.
float rcgi_capsule_occlusion(vec3 rcl_P, vec3 rcl_N) {
	if (!rcgi_capsule_receive || rcgi_capsule_count == 0) {
		return 1.0;
	}
	vec4 rcl_bounds = texelFetch(rcgi_capsules, ivec2(128, 0), 0); // RCGI.MaxCapsules * 2
	if (distance(rcl_P, rcl_bounds.xyz) > rcl_bounds.w) {
		return 1.0;
	}
	float rcl_vis = 1.0;
	for (int rcl_i = 0; rcl_i < rcgi_capsule_count; rcl_i++) {
		vec4 rcl_a = texelFetch(rcgi_capsules, ivec2(rcl_i * 2, 0), 0);
		vec3 rcl_b = texelFetch(rcgi_capsules, ivec2(rcl_i * 2 + 1, 0), 0).xyz;
		vec3 rcl_ba = rcl_b - rcl_a.xyz;
		float rcl_h = clamp(dot(rcl_P - rcl_a.xyz, rcl_ba) / max(dot(rcl_ba, rcl_ba), 1e-6), 0.0, 1.0);
		vec3 rcl_d = rcl_a.xyz + rcl_ba * rcl_h - rcl_P;
		float rcl_l2 = max(dot(rcl_d, rcl_d), 1e-6);
		float rcl_o = max(dot(rcl_N, rcl_d) * inversesqrt(rcl_l2), 0.0) * rcl_a.w * rcl_a.w / max(rcl_l2, rcl_a.w * rcl_a.w);
		rcl_vis *= 1.0 - min(rcl_o, 0.6); // capped: a foot capsule dipping into the floor would go black
	}
	return mix(1.0, rcl_vis, rcgi_capsule_strength);
}

// Ambient occlusion of the moving objects' boxes at P (normal N): per box the cosine-weighted solid angle
// of a disc as large as the box's silhouette seen from P, at its centre's distance, at most 0.6 per box.
// Points inside a box (its own surface) aren't occluded by it.
float rcgi_box_occlusion(vec3 rcl_P, vec3 rcl_N) {
	if (rcgi_occluder_count == 0) {
		return 1.0;
	}
	vec4 rcl_bounds = texelFetch(rcgi_occluders, ivec2(128, 0), 0); // RCGIManager.MaxOccluders * 4
	if (distance(rcl_P, rcl_bounds.xyz) > rcl_bounds.w) {
		return 1.0;
	}
	float rcl_vis = 1.0;
	for (int rcl_i = 0; rcl_i < rcgi_occluder_count; rcl_i++) {
		vec3 rcl_c = texelFetch(rcgi_occluders, ivec2(rcl_i * 4, 0), 0).xyz;
		vec3 rcl_ax = texelFetch(rcgi_occluders, ivec2(rcl_i * 4 + 1, 0), 0).xyz;
		vec3 rcl_ay = texelFetch(rcgi_occluders, ivec2(rcl_i * 4 + 2, 0), 0).xyz;
		vec3 rcl_az = texelFetch(rcgi_occluders, ivec2(rcl_i * 4 + 3, 0), 0).xyz;
		vec3 rcl_d = rcl_c - rcl_P;
		vec3 rcl_l = vec3(dot(rcl_d, rcl_ax) / max(dot(rcl_ax, rcl_ax), 1e-8), dot(rcl_d, rcl_ay) / max(dot(rcl_ay, rcl_ay), 1e-8),
			dot(rcl_d, rcl_az) / max(dot(rcl_az, rcl_az), 1e-8));
		if (all(lessThan(abs(rcl_l), vec3(1.05)))) {
			continue;
		}
		float rcl_l2 = max(dot(rcl_d, rcl_d), 1e-6);
		vec3 rcl_u = rcl_d * inversesqrt(rcl_l2);
		float rcl_area = 4.0 * (abs(dot(rcl_u, cross(rcl_ay, rcl_az))) + abs(dot(rcl_u, cross(rcl_az, rcl_ax))) + abs(dot(rcl_u, cross(rcl_ax, rcl_ay))));
		float rcl_r2 = rcl_area / PI;
		float rcl_o = max(dot(rcl_N, rcl_u), 0.0) * rcl_r2 / (rcl_r2 + rcl_l2);
		rcl_vis *= 1.0 - min(rcl_o, 0.6);
	}
	return mix(1.0, rcl_vis, rcgi_occluder_strength);
}

// The contact shadow mask at this pixel (view depth z, matching within z_tol), 1 where there is none.
vec4 rcgi_contact_at(vec2 rcl_fragcoord, vec2 rcl_viewport, float rcl_z, float rcl_z_tol) {
	vec4 rcl_contact = vec4(1.0);
	if (!rcgi_contact_on) {
		return rcl_contact;
	}
	int rcl_cs = max(rcgi_contact_scale, 1);
	// Every camera's view is drawn into the mask (RCGIContactShadows), each in its top-left corner: this
	// view's part, and of it only samples of this pixel's own depth (another camera's, or none yet: unused).
	ivec2 rcl_ts = min(textureSize(rcgi_contact_mask, 0), (ivec2(rcl_viewport) + rcl_cs - 1) / rcl_cs);
	if (rcl_cs == 1) {
		if (all(lessThan(ivec2(rcl_fragcoord), rcl_ts))) {
			ivec2 rcl_q = ivec2(rcl_fragcoord);
			if (abs(texelFetch(rcgi_contact_mask_depth, rcl_q, 0).r - rcl_z) <= rcl_z_tol) {
				rcl_contact = texelFetch(rcgi_contact_mask, rcl_q, 0);
			}
		}
	} else {
		// The 4 mask samples around this pixel, bilinear, from this pixel's own surface only (depth
		// within a few percent); none on it = no contact shadow here.
		vec2 rcl_lp = rcl_fragcoord / float(rcl_cs) - 0.5;
		ivec2 rcl_b = ivec2(floor(rcl_lp));
		vec2 rcl_f = rcl_lp - vec2(rcl_b);
		vec4 rcl_sum = vec4(0.0);
		float rcl_wsum = 0.0;
		for (int rcl_i = 0; rcl_i < 4; rcl_i++) {
			ivec2 rcl_o = ivec2(rcl_i & 1, rcl_i >> 1);
			ivec2 rcl_q = clamp(rcl_b + rcl_o, ivec2(0), rcl_ts - 1);
			float rcl_dz = abs(texelFetch(rcgi_contact_mask_depth, rcl_q, 0).r - rcl_z) / max(rcl_z, 1e-3);
			float rcl_w = (rcl_o.x == 1 ? rcl_f.x : 1.0 - rcl_f.x) * (rcl_o.y == 1 ? rcl_f.y : 1.0 - rcl_f.y) * clamp(1.0 - rcl_dz / 0.03, 0.0, 1.0);
			rcl_sum += texelFetch(rcgi_contact_mask, rcl_q, 0) * rcl_w;
			rcl_wsum += rcl_w;
		}
		if (rcl_wsum > 1e-3) {
			rcl_contact = rcl_sum / rcl_wsum;
		}
	}
	return rcl_contact;
}

// The GI at this pixel: VERTEX / NORMAL (view space; NORMAL already faces the camera on back faces),
// s_view the normal the irradiance lookup uses (normal-mapped, alpha-blended materials only). Writes the
// world position and contact mask for light(), and the material's IRRADIANCE / RADIANCE (and, in the
// debug views, ALBEDO / SPECULAR / EMISSION). Call it through RCGI_APPLY, at the end of fragment().
void rcgi_gi(vec3 rcl_vertex, vec3 rcl_normal, vec3 rcl_s_view, vec2 rcl_fragcoord, vec2 rcl_viewport, mat4 rcl_inv_view, float rcl_roughness,
		out vec3 rcl_world_pos, out vec4 rcl_contact,
		inout vec4 rcl_irradiance, inout vec4 rcl_radiance, inout vec3 rcl_albedo, inout float rcl_specular, inout vec3 rcl_emission) {
	// This pixel's view depth, and how far a screen texture's stored depth may be from it and still be
	// this pixel's (derivatives taken here, in uniform control flow).
	float rcl_z = -rcl_vertex.z;
	float rcl_z_tol = 0.01 * rcl_z + 2.0 * fwidth(rcl_z);
	rcl_world_pos = (rcl_inv_view * vec4(rcl_vertex, 1.0)).xyz;
	rcl_contact = rcgi_contact_at(rcl_fragcoord, rcl_viewport, rcl_z, rcl_z_tol);

	vec4 rcl_gi = vec4(0.0); // a = 0 keeps the engine's ambient
	vec3 rcl_n = normalize((rcl_inv_view * vec4(rcl_normal, 0.0)).xyz);
	if (rcgi_mode != 0) {
		vec4 rcl_rc = vec4(0.0);
#ifdef RCGI_ALPHA_BLEND
		// Probe choice and bias keep the geometric normal, so a steep bump can't reach probes behind the surface.
		vec3 rcl_s = normalize((rcl_inv_view * vec4(rcl_s_view, 0.0)).xyz);
		rcl_rc = rc_sample(rcl_world_pos, rcl_n, rcl_s, normalize(rcl_inv_view[3].xyz - rcl_world_pos));
#else
		// Every camera's view is drawn into this texture (RCGIScreenGi): a texel is this view's only if it
		// holds this pixel's view depth (a < 0: no GI covers it). Another camera's, or none yet: no GI.
		if (rcgi_screen_gi_on && all(lessThan(ivec2(rcl_fragcoord), textureSize(rcgi_screen_gi, 0)))) {
			vec4 rcl_t = texelFetch(rcgi_screen_gi, ivec2(rcl_fragcoord), 0);
			if (rcl_t.a > 0.0 && abs(rcl_t.a - rcl_z) <= rcl_z_tol) {
				rcl_rc = vec4(rcl_t.rgb, 1.0);
			}
		}
#endif
		// Gamma (RCGI.Gamma) by brightness, so the colour stays: brightness 1 is the pivot.
		if (rc_gamma != 1.0) {
			float rcl_lum = max(dot(rcl_rc.rgb, vec3(0.2126, 0.7152, 0.0722)), 1e-6);
			rcl_rc.rgb *= pow(rcl_lum, 1.0 / rc_gamma - 1.0);
		}
		rcl_gi = vec4(rcl_rc.rgb * rc_energy * rcgi_capsule_occlusion(rcl_world_pos, rcl_n) * rcgi_box_occlusion(rcl_world_pos, rcl_n), rcl_rc.a);
	}
	rcl_irradiance = rcl_gi;
	// Rough materials: use the diffuse GI as a stand-in for reflections, otherwise interiors pick
	// up bright sky reflections.
	rcl_radiance = rcl_gi;
#ifndef RCGI_ALPHA_BLEND
	// Smooth ones: the traced reflection where it was made for this pixel's surface (its depth, as the
	// screen GI; at reduced resolution the 4 samples around it, bilinear, from this surface only), fading
	// into the stand-in towards the roughest reflecting surface.
	if (rcgi_mode != 0 && rcl_roughness <= rcgi_reflect_roughness) {
		int rcl_rs = max(rcgi_reflect_scale, 1);
		ivec2 rcl_rts = min(textureSize(rcgi_reflection, 0), (ivec2(rcl_viewport) + rcl_rs - 1) / rcl_rs);
		vec3 rcl_sum = vec3(0.0);
		float rcl_wsum = 0.0;
		if (rcl_rs == 1) {
			if (all(lessThan(ivec2(rcl_fragcoord), rcl_rts))) {
				vec4 rcl_r = texelFetch(rcgi_reflection, ivec2(rcl_fragcoord), 0);
				rcl_wsum = rcl_r.a > 0.0 && abs(rcl_r.a - rcl_z) <= rcl_z_tol ? 1.0 : 0.0;
				rcl_sum = rcl_r.rgb * rcl_wsum;
			}
		} else {
			vec2 rcl_lp = rcl_fragcoord / float(rcl_rs) - 0.5;
			ivec2 rcl_b = ivec2(floor(rcl_lp));
			vec2 rcl_f = rcl_lp - vec2(rcl_b);
			for (int rcl_i = 0; rcl_i < 4; rcl_i++) {
				ivec2 rcl_o = ivec2(rcl_i & 1, rcl_i >> 1);
				vec4 rcl_r = texelFetch(rcgi_reflection, clamp(rcl_b + rcl_o, ivec2(0), rcl_rts - 1), 0);
				float rcl_dz = abs(rcl_r.a - rcl_z) / max(rcl_z, 1e-3);
				float rcl_w = (rcl_o.x == 1 ? rcl_f.x : 1.0 - rcl_f.x) * (rcl_o.y == 1 ? rcl_f.y : 1.0 - rcl_f.y) * (rcl_r.a > 0.0 ? clamp(1.0 - rcl_dz / 0.03, 0.0, 1.0) : 0.0);
				rcl_sum += rcl_r.rgb * rcl_w;
				rcl_wsum += rcl_w;
			}
		}
		if (rcl_wsum > 1e-3) {
			float rcl_rough = smoothstep(0.5 * rcgi_reflect_roughness, rcgi_reflect_roughness, rcl_roughness);
			rcl_radiance = vec4(mix(rcl_sum / rcl_wsum, rcl_gi.rgb, rcl_rough), 1.0);
		}
	}
#endif
	if (rcgi_debug == 1) {
		// GI-only view: no direct light or reflections, irradiance shown as emission.
		rcl_albedo = vec3(0.0);
		rcl_specular = 0.0;
		rcl_emission = rcl_gi.rgb;
	} else if (rcgi_debug == 3) {
		// Contact shadow mask: the 4 lights' channels as red, green, blue and (dimming all) alpha.
		rcl_albedo = vec3(0.0);
		rcl_specular = 0.0;
		rcl_emission = rcl_contact.rgb * mix(0.5, 1.0, rcl_contact.a);
	} else if (rcgi_debug == 2) {
		// Region map: which RC region shades this point; blend bands show as colour gradients.
		rcl_albedo = vec3(0.0);
		rcl_specular = 0.0;
		rcl_emission = rc_region_debug(rcl_world_pos) * 0.5;
	}
}

// The normal the irradiance lookup uses on alpha-blended surfaces: the perturbation Godot applies for direct
// light (NORMAL_MAP is (0.5, 0.5, 1) or unused when the shader has no normal map: then the plain normal).
vec3 rcgi_bumped(vec3 rcl_normal, vec3 rcl_tangent, vec3 rcl_binormal, vec3 rcl_normal_map, float rcl_depth) {
	vec2 rcl_nxy = rcl_normal_map.xy * 2.0 - 1.0;
	vec3 rcl_bumped = rcl_tangent * rcl_nxy.x + rcl_binormal * rcl_nxy.y + rcl_normal * sqrt(max(0.0, 1.0 - dot(rcl_nxy, rcl_nxy)));
	return normalize(mix(rcl_normal, rcl_bumped, rcl_depth));
}

// (One line each: the shader preprocessor has no line continuation.)
#ifdef RCGI_ALPHA_BLEND
#define RCGI_APPLY { vec3 rcgi_p; vec4 rcgi_c; rcgi_gi(VERTEX, NORMAL, rcgi_bumped(NORMAL, TANGENT, BINORMAL, NORMAL_MAP, NORMAL_MAP_DEPTH), FRAGCOORD.xy, VIEWPORT_SIZE, INV_VIEW_MATRIX, ROUGHNESS, rcgi_p, rcgi_c, IRRADIANCE, RADIANCE, ALBEDO, SPECULAR, EMISSION); rcgi_v_world_pos = rcgi_p; rcgi_v_contact = rcgi_c; }
#else
#define RCGI_APPLY { vec3 rcgi_p; vec4 rcgi_c; rcgi_gi(VERTEX, NORMAL, NORMAL, FRAGCOORD.xy, VIEWPORT_SIZE, INV_VIEW_MATRIX, ROUGHNESS, rcgi_p, rcgi_c, IRRADIANCE, RADIANCE, ALBEDO, SPECULAR, EMISSION); rcgi_v_world_pos = rcgi_p; rcgi_v_contact = rcgi_c; }
#endif

// ---------------------------------------------------------------- direct light

// How much of the light (LIGHT, view space) reaches this pixel past the contact shadows: 1 for lights
// without them. In light(): ATTENUATION * RCGI_CONTACT_SHADOW.
float rcgi_contact_shadow(vec3 rcl_light_view, mat4 rcl_inv_view, vec3 rcl_world_pos, vec4 rcl_contact) {
	if (!rcgi_contact_on) {
		return 1.0;
	}
	// Which of the contact-shadowed lights this is: the one in the same direction.
	vec3 rcl_Lw = normalize((rcl_inv_view * vec4(rcl_light_view, 0.0)).xyz);
	for (int rcl_k = 0; rcl_k < 4; rcl_k++) {
		vec4 rcl_cl = rcgi_contact_lights[rcl_k];
		if (rcl_cl.w > 0.5) {
			vec3 rcl_d = rcl_cl.w < 1.5 ? normalize(rcl_cl.xyz - rcl_world_pos) : normalize(rcl_cl.xyz);
			if (dot(rcl_d, rcl_Lw) > 0.9995) {
				return rcl_contact[rcl_k];
			}
		}
	}
	return 1.0;
}
#define RCGI_CONTACT_SHADOW rcgi_contact_shadow(LIGHT, INV_VIEW_MATRIX, rcgi_v_world_pos, rcgi_v_contact)

#ifdef RCGI_LIGHT
// Godot's own direct lighting (scene_forward_lights.glsl as this engine runs it: Lambert diffuse,
// Schlick-GGX specular), so this light() changes nothing but the contact shadows. RCGI adds it only to
// materials whose lighting it matches. (Metallic: the engine scales DIFFUSE_LIGHT by 1 - metallic afterwards.)
float rcgi_schlick(float rcl_u) {
	float rcl_m = 1.0 - rcl_u;
	float rcl_m2 = rcl_m * rcl_m;
	return rcl_m2 * rcl_m2 * rcl_m;
}

void light() {
	float rcl_cNdotL = clamp(dot(NORMAL, LIGHT), 0.0, 1.0);
	// Debug views show only the GI. ('return' isn't allowed in light().)
	if (rcgi_debug == 0 && rcl_cNdotL > 0.0 && ATTENUATION > 0.0) {
		float rcl_atten = ATTENUATION * RCGI_CONTACT_SHADOW;
		float rcl_cNdotV = max(dot(NORMAL, VIEW), 1e-4);
		vec3 rcl_H = normalize(VIEW + LIGHT);
		float rcl_cNdotH = clamp(dot(NORMAL, rcl_H), 0.0, 1.0);
		float rcl_cLdotH = clamp(dot(LIGHT, rcl_H), 0.0, 1.0);
		// Lambert diffuse (the albedo is applied by the engine afterwards).
		DIFFUSE_LIGHT += LIGHT_COLOR * (rcl_cNdotL / PI) * rcl_atten;
		// Schlick-GGX specular: f0 = 0.16 * 0.5^2 for dielectrics, the albedo for metals.
		float rcl_alpha = ROUGHNESS * ROUGHNESS;
		float rcl_a = rcl_cNdotH * rcl_alpha;
		float rcl_k = rcl_alpha / (1.0 - rcl_cNdotH * rcl_cNdotH + rcl_a * rcl_a);
		float rcl_D = rcl_k * rcl_k * (1.0 / PI);
		float rcl_G = 0.5 / mix(2.0 * rcl_cNdotL * rcl_cNdotV, rcl_cNdotL + rcl_cNdotV, rcl_alpha);
		vec3 rcl_f0 = mix(vec3(0.04), ALBEDO, METALLIC);
		float rcl_f90 = clamp(dot(rcl_f0, vec3(50.0 * 0.33)), METALLIC, 1.0);
		vec3 rcl_F = rcl_f0 + (rcl_f90 - rcl_f0) * rcgi_schlick(rcl_cLdotH);
		SPECULAR_LIGHT += rcl_cNdotL * rcl_D * rcl_F * rcl_G * LIGHT_COLOR * rcl_atten * SPECULAR_AMOUNT;
	}
}
#endif
