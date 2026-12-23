using Godot;

/// Every StringName the project passes to Godot (shader parameters, groups, metadata, node names, theme
/// overrides), made once here instead of converted from a string at every call.
public static class RCGISN
{
	// ---------------------------------------------------------------- groups

	/// Group that makes a subtree tracked outside RCGI.LevelPath (e.g. a spawned skeleton mesh).
	public static StringName rcgi = "rcgi";
	/// Group (or bool metadata of the same name) that marks a light as moving: flashlights, lamps carried
	/// or swinging. See RCGI.DynamicLightReach.
	public static StringName rcgi_dynamic = "rcgi_dynamic";
	/// Group that keeps a subtree out of the GI (not traced, materials untouched): HUD props, view models.
	public static StringName rcgi_ignore = "rcgi_ignore";
	public static StringName rcgi_moving_gi = "rcgi_moving_gi";
	/// Group (or bool metadata of the same name) that traces a ground mesh as a heightfield (RCGITerrain):
	/// much cheaper than its triangles, below it counts as solid. Static, height-map-shaped ground only.
	/// Optional float metadata rcgi_terrain_cell sets the grid spacing (m; default: the mesh's own).
	public static StringName rcgi_terrain = "rcgi_terrain";
	/// Group (or bool metadata of the same name) for a mesh that gets the GI's lighting but isn't traced:
	/// something else stands in for it in the GI's scene (a terrain's render chunks, traced as one
	/// rcgi_terrain mesh per tile: every traced terrain costs every ray a little).
	public static StringName rcgi_untraced = "rcgi_untraced";
	/// Every RCGIVolume (RCGIVolume._EnterTree).
	public static StringName rcgi_volumes = "rcgi_volumes";

	// ---------------------------------------------------------------- metadata

	public static StringName rcgi_terrain_cell = "rcgi_terrain_cell";
	public static StringName rcgi_two_sided = "rcgi_two_sided";
	/// Marks RCGI's editor preview copies; engine-side, survives C# reloads.
	public static StringName rcgi_preview_copy = "rcgi_preview_copy";
	// On the main loop (survive C# reloads in the editor):
	public static StringName rcgi_editor_preview = "rcgi_editor_preview";
	public static StringName rcgi_show_volumes = "rcgi_show_volumes";
	public static StringName rcgi_low_processor = "rcgi_low_processor";
	public static StringName shadow_tuner_lamps = "shadow_tuner_lamps";

	// ---------------------------------------------------------------- level material (rcgi_surface)

	public static StringName albedo = "albedo";
	public static StringName albedo_texture = "albedo_texture";
	public static StringName normal_texture = "normal_texture";
	public static StringName normal_scale = "normal_scale";
	public static StringName uv1_scale = "uv1_scale";
	public static StringName uv1_blend_sharpness = "uv1_blend_sharpness";
	public static StringName rcgi_albedo = "rcgi_albedo";
	public static StringName rcgi_emission = "rcgi_emission";
	public static StringName rcgi_emission_energy = "rcgi_emission_energy";
	public static StringName uv1_offset = "uv1_offset";
	public static StringName alpha_scissor_threshold = "alpha_scissor_threshold";
	public static StringName roughness = "roughness";
	public static StringName metallic = "metallic";
	public static StringName emission_color = "emission_color";
	public static StringName emission_energy = "emission_energy";
	public static StringName rcgi_mode = "rcgi_mode";
	public static StringName rcgi_debug = "rcgi_debug";
	public static StringName rcgi_capsules = "rcgi_capsules";
	public static StringName rcgi_capsule_count = "rcgi_capsule_count";
	public static StringName rcgi_capsule_strength = "rcgi_capsule_strength";
	public static StringName rcgi_capsule_receive = "rcgi_capsule_receive";
	public static StringName rcgi_contact_on = "rcgi_contact_on";
	public static StringName rcgi_contact_mask = "rcgi_contact_mask";
	public static StringName rcgi_contact_lights = "rcgi_contact_lights";
	public static StringName rcgi_contact_mask_depth = "rcgi_contact_mask_depth";
	public static StringName rcgi_contact_scale = "rcgi_contact_scale";
	public static StringName rcgi_screen_gi_on = "rcgi_screen_gi_on";
	public static StringName rcgi_screen_gi = "rcgi_screen_gi";
	public static StringName rcgi_reflection = "rcgi_reflection";
	public static StringName rcgi_reflect_roughness = "rcgi_reflect_roughness";
	public static StringName rcgi_reflect_scale = "rcgi_reflect_scale";

	// ---------------------------------------------------------------- level material (rc_sample)

	public static StringName rc_energy = "rc_energy";
	public static StringName rc_gamma = "rc_gamma";
	public static StringName forward_clustered = "forward_clustered";
	public static StringName normal_roughness = "normal_roughness";
	public static StringName normal_roughness_msaa = "normal_roughness_msaa";
	public static StringName rc_irradiance = "rc_irradiance";
	public static StringName rc_visibility = "rc_visibility";
	public static StringName rc_probe_data = "rc_probe_data";
	public static StringName rc_region_table = "rc_region_table";
	public static StringName rc_region_count = "rc_region_count";
	public static StringName rc_mover_boxes = "rc_mover_boxes";
	public static StringName rc_mover_count = "rc_mover_count";
	public static StringName rc_mover_current = "rc_mover_current";
	public static StringName rcgi_occluders = "rcgi_occluders";
	public static StringName rcgi_occluder_count = "rcgi_occluder_count";
	public static StringName rcgi_occluder_strength = "rcgi_occluder_strength";
	public static StringName rc_vis_res = "rc_vis_res";
	public static StringName rc_vis_range = "rc_vis_range";
	public static StringName rc_tile = "rc_tile";
	public static StringName rc_normal_bias = "rc_normal_bias";
	public static StringName rc_view_bias = "rc_view_bias";
	public static StringName rc_use_visibility = "rc_use_visibility";
	public static StringName rc_smooth_visibility = "rc_smooth_visibility";

	// ---------------------------------------------------------------- engine methods

	/// CSGShape3D: builds its mesh now instead of in its deferred update (RCGI.Csg.cs).
	public static StringName _update_shape = "_update_shape";

	// ---------------------------------------------------------------- theme (RCGIDemo HUD)

	public static StringName font_size = "font_size";
	public static StringName font_color = "font_color";
}
