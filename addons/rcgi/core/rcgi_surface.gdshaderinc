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
uniform float metallic : hint_range(0.0, 1.0) = 0.0;
uniform vec4 emission_color : source_color = vec4(0.0, 0.0, 0.0, 1.0);
uniform float emission_energy = 0.0;
#ifdef GI_NORMAL_MAP
uniform sampler2D normal_texture : hint_roughness_normal, filter_linear_mipmap_anisotropic, repeat_enable;
uniform float normal_scale = 1.0;
#endif
uniform int rcgi_mode = 0;
uniform int rcgi_debug = 0;
// Skeleton mesh occlusion (RCGIScene.UpdateCapsules, SkeletonMeshesAffectGi off): 2 texels per capsule,
// (end a, radius) and (end b, 0); skipped outside the bounding sphere (xyz centre, w radius).
uniform sampler2D rcgi_capsules : filter_nearest, repeat_disable;
uniform int rcgi_capsule_count = 0;
uniform vec4 rcgi_capsule_bounds = vec4(0.0);
uniform float rcgi_capsule_strength = 1.0;
// Contact shadows (RCGIScene.ContactShadows, RCGIContactShadows): a screen mask with one channel per
// light, computed after the depth prepass; light() finds which of rcgi_contact_lights (world xyz
// position, w = 1, or direction to the light, w = 2; w = 0 unused) it is lighting and multiplies by it.
// (Reading the depth texture here would move these materials out of the opaque pass.)
uniform bool rcgi_contact_on = false;
uniform sampler2D rcgi_contact_mask : filter_nearest, repeat_disable, hint_default_white;
uniform sampler2D rcgi_contact_mask_depth : filter_nearest, repeat_disable; // view depth per mask sample
uniform int rcgi_contact_scale = 1; // full-res pixels per mask pixel (RCGI.ContactShadowResolution)
uniform vec4 rcgi_contact_lights[4];
uniform bool rcgi_capsule_receive = true; // false on skeleton meshes' own materials // 1 = show only the GI (indirect) light; 2 = RC region map (colour = region share)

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

// Screen GI (RCGIScreenGi): this pixel's irradiance, a = 1 where GI covers it, made after the depth
// prepass. Opaque materials only read it: the GI lookup itself (rc_sample) is in the compute pass, as its
// code here made every pixel slower to shade (registers) even where it never ran. Alpha-blended materials
// aren't in the depth prepass, so they still look it up themselves.
uniform bool rcgi_screen_gi_on = false;
uniform sampler2D rcgi_screen_gi : filter_nearest, repeat_disable;
// Traced reflections (RCGI.Reflections, rcgi_reflect.comp, drawn with the screen GI): radiance along the
// mirror direction, a = view depth like rcgi_screen_gi; for surfaces up to rcgi_reflect_roughness
// (< 0: off). Opaque materials only.
uniform float rcgi_reflect_roughness = -1.0;
uniform sampler2D rcgi_reflection : filter_nearest, repeat_disable;
uniform int rcgi_reflect_scale = 1; // full-res pixels per reflection texel (RCGI.ReflectionResolution)

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec4 v_contact; // contact shadow mask at this pixel, one channel per rcgi_contact_lights

void vertex() {
	UV = UV * uv1_scale.xy + uv1_offset.xy;
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize(MODEL_NORMAL_MATRIX * NORMAL);
}

void fragment() {
	// This pixel's view depth, and how far a screen texture's stored depth may be from it and still be
	// this pixel's (derivatives taken here: not valid inside the branches below).
	float z = -VERTEX.z;
	float z_tol = 0.01 * z + 2.0 * fwidth(z);
	v_contact = vec4(1.0);
	if (rcgi_contact_on) {
		int cs = max(rcgi_contact_scale, 1);
		// Every camera's view is drawn into the mask (RCGIContactShadows), each in its top-left corner: this
		// view's part, and of it only samples of this pixel's own depth (another camera's, or none yet: unused).
		ivec2 ts = min(textureSize(rcgi_contact_mask, 0), (ivec2(VIEWPORT_SIZE) + cs - 1) / cs);
		if (cs == 1) {
			if (all(lessThan(ivec2(FRAGCOORD.xy), ts))) {
				ivec2 q = ivec2(FRAGCOORD.xy);
				if (abs(texelFetch(rcgi_contact_mask_depth, q, 0).r - z) <= z_tol) {
					v_contact = texelFetch(rcgi_contact_mask, q, 0);
				}
			}
		} else {
			// The 4 mask samples around this pixel, bilinear, from this pixel's own surface only (depth
			// within a few percent); none on it = no contact shadow here.
			vec2 lp = FRAGCOORD.xy / float(cs) - 0.5;
			ivec2 b = ivec2(floor(lp));
			vec2 f = lp - vec2(b);
			vec4 sum = vec4(0.0);
			float wsum = 0.0;
			for (int i = 0; i < 4; i++) {
				ivec2 o = ivec2(i & 1, i >> 1);
				ivec2 q = clamp(b + o, ivec2(0), ts - 1);
				float dz = abs(texelFetch(rcgi_contact_mask_depth, q, 0).r - z) / max(z, 1e-3);
				float w = (o.x == 1 ? f.x : 1.0 - f.x) * (o.y == 1 ? f.y : 1.0 - f.y) * clamp(1.0 - dz / 0.03, 0.0, 1.0);
				sum += texelFetch(rcgi_contact_mask, q, 0) * w;
				wsum += w;
			}
			if (wsum > 1e-3) {
				v_contact = sum / wsum;
			}
		}
	}
	vec4 tex = texture(albedo_texture, UV);
	ALBEDO = albedo.rgb * tex.rgb;
	ROUGHNESS = roughness;
	METALLIC = metallic;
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
		vec4 rc = vec4(0.0);
#ifdef GI_ALPHA_BLEND
		rc = rc_sample(v_world_pos, n, s, normalize(CAMERA_POSITION_WORLD - v_world_pos));
#else
		// Every camera's view is drawn into this texture (RCGIScreenGi): a texel is this view's only if it
		// holds this pixel's view depth (a < 0: no GI covers it). Another camera's, or none yet: no GI.
		if (rcgi_screen_gi_on && all(lessThan(ivec2(FRAGCOORD.xy), textureSize(rcgi_screen_gi, 0)))) {
			vec4 t = texelFetch(rcgi_screen_gi, ivec2(FRAGCOORD.xy), 0);
			if (t.a > 0.0 && abs(t.a - z) <= z_tol) {
				rc = vec4(t.rgb, 1.0);
			}
		}
#endif
		gi = vec4(rc.rgb * rc_energy * rcgi_capsule_occlusion(v_world_pos, n), rc.a);
	}
	IRRADIANCE = gi;
	// Rough materials: use the diffuse GI as a stand-in for reflections, otherwise interiors pick
	// up bright sky reflections.
	RADIANCE = gi;
#ifndef GI_ALPHA_BLEND
	// Smooth ones: the traced reflection where it was made for this pixel's surface (its depth, as the
	// screen GI; at reduced resolution the 4 samples around it, bilinear, from this surface only), fading
	// into the stand-in towards the roughest reflecting surface.
	if (rcgi_mode != 0 && roughness <= rcgi_reflect_roughness) {
		int rs = max(rcgi_reflect_scale, 1);
		ivec2 rts = min(textureSize(rcgi_reflection, 0), (ivec2(VIEWPORT_SIZE) + rs - 1) / rs);
		vec3 sum = vec3(0.0);
		float wsum = 0.0;
		if (rs == 1) {
			if (all(lessThan(ivec2(FRAGCOORD.xy), rts))) {
				vec4 r = texelFetch(rcgi_reflection, ivec2(FRAGCOORD.xy), 0);
				wsum = r.a > 0.0 && abs(r.a - z) <= z_tol ? 1.0 : 0.0;
				sum = r.rgb * wsum;
			}
		} else {
			vec2 lp = FRAGCOORD.xy / float(rs) - 0.5;
			ivec2 b = ivec2(floor(lp));
			vec2 f = lp - vec2(b);
			for (int i = 0; i < 4; i++) {
				ivec2 o = ivec2(i & 1, i >> 1);
				vec4 r = texelFetch(rcgi_reflection, clamp(b + o, ivec2(0), rts - 1), 0);
				float dz = abs(r.a - z) / max(z, 1e-3);
				float w = (o.x == 1 ? f.x : 1.0 - f.x) * (o.y == 1 ? f.y : 1.0 - f.y) * (r.a > 0.0 ? clamp(1.0 - dz / 0.03, 0.0, 1.0) : 0.0);
				sum += r.rgb * w;
				wsum += w;
			}
		}
		if (wsum > 1e-3) {
			float rough = smoothstep(0.5 * rcgi_reflect_roughness, rcgi_reflect_roughness, roughness);
			RADIANCE = vec4(mix(sum / wsum, gi.rgb, rough), 1.0);
		}
	}
#endif
	if (rcgi_debug == 1) {
		// GI-only view: no direct light or reflections, irradiance shown as emission.
		ALBEDO = vec3(0.0);
		SPECULAR = 0.0;
		EMISSION = gi.rgb;
	} else if (rcgi_debug == 3) {
		// Contact shadow mask: the 4 lights' channels as red, green, blue and (dimming all) alpha.
		ALBEDO = vec3(0.0);
		SPECULAR = 0.0;
		EMISSION = v_contact.rgb * mix(0.5, 1.0, v_contact.a);
	} else if (rcgi_debug == 2) {
		// Region map: which RC region shades this point; blend bands show as colour gradients.
		ALBEDO = vec3(0.0);
		SPECULAR = 0.0;
		EMISSION = rc_region_debug(v_world_pos) * 0.5;
	}
}

// ---------------------------------------------------------------- direct light

// Godot's own direct lighting (scene_forward_lights.glsl as this engine runs it: Lambert diffuse,
// Schlick-GGX specular, the material's specular 0.5), so a light() function changes nothing but the
// contact shadows. (Metallic: the engine scales DIFFUSE_LIGHT by 1 - metallic afterwards.)
float rcgi_schlick(float u) {
	float m = 1.0 - u;
	float m2 = m * m;
	return m2 * m2 * m;
}

void light() {
	float cNdotL = clamp(dot(NORMAL, LIGHT), 0.0, 1.0);
	// Debug views show only the GI. ('return' isn't allowed in light().)
	if (rcgi_debug == 0 && cNdotL > 0.0 && ATTENUATION > 0.0) {
		float atten = ATTENUATION;
		if (rcgi_contact_on) {
			// Which of the contact-shadowed lights this is: the one in the same direction.
			vec3 Lw = normalize((INV_VIEW_MATRIX * vec4(LIGHT, 0.0)).xyz);
			for (int k = 0; k < 4; k++) {
				vec4 cl = rcgi_contact_lights[k];
				if (cl.w > 0.5) {
					vec3 d = cl.w < 1.5 ? normalize(cl.xyz - v_world_pos) : normalize(cl.xyz);
					if (dot(d, Lw) > 0.9995) {
						atten *= v_contact[k];
						break;
					}
				}
			}
		}
		float cNdotV = max(dot(NORMAL, VIEW), 1e-4);
		vec3 H = normalize(VIEW + LIGHT);
		float cNdotH = clamp(dot(NORMAL, H), 0.0, 1.0);
		float cLdotH = clamp(dot(LIGHT, H), 0.0, 1.0);
		// Lambert diffuse (the albedo is applied by the engine afterwards).
		DIFFUSE_LIGHT += LIGHT_COLOR * (cNdotL / PI) * atten;
		// Schlick-GGX specular: f0 = 0.16 * 0.5^2 for dielectrics, the albedo for metals.
		float alpha = ROUGHNESS * ROUGHNESS;
		float a = cNdotH * alpha;
		float k = alpha / (1.0 - cNdotH * cNdotH + a * a);
		float D = k * k * (1.0 / PI);
		float G = 0.5 / mix(2.0 * cNdotL * cNdotV, cNdotL + cNdotV, alpha);
		vec3 f0 = mix(vec3(0.04), ALBEDO, METALLIC);
		float f90 = clamp(dot(f0, vec3(50.0 * 0.33)), METALLIC, 1.0);
		vec3 F = f0 + (f90 - f0) * rcgi_schlick(cLdotH);
		SPECULAR_LIGHT += cNdotL * D * F * G * LIGHT_COLOR * atten * SPECULAR_AMOUNT;
	}
}
