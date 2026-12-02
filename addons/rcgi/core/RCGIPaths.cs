/// Where the GI addon lives. Shaders are loaded from here at runtime (and the material shaders
/// #include these paths literally), so move the folder only together with those strings.
public static class RCGIPaths
{
	public const string Root = "res://addons/rcgi";
	public const string Core = Root + "/core";
	public const string Rc = Root + "/rc";

	private static bool _missingReported;

	/// A compute shader's source (*.comp, read as text). Missing in an exported game when the export didn't
	/// include it: RCGIExportPlugin adds them, but only while the plugin is enabled in that project.
	public static string ReadShader(string path)
	{
		if (Godot.FileAccess.FileExists(path))
			return Godot.FileAccess.GetFileAsString(path);
		if (!_missingReported)
		{
			_missingReported = true;
			Godot.GD.PushError($"Radiance Cascades GI: shader source {path} not found - the GI can't run. In an " +
				"exported game: enable the \"Radiance Cascades GI\" plugin (Project Settings > Plugins) and export " +
				"again; it adds the shader sources to the export.");
		}
		return "";
	}
}
