#if TOOLS
using Godot;

/// Puts the GI's compute shader sources (*.comp under addons/rcgi) into every export. They are read as text
/// at runtime (RCGIPaths.ReadShader) and Godot exports only files it knows as resources, so without this an
/// exported game finds none of them and runs without GI. Registered by RCGIPlugin: the plugin has to be
/// enabled in the project that exports.
[Tool]
public partial class RCGIExportPlugin : EditorExportPlugin
{
	public override string _GetName() => "RCGIShaderSources";

	public override void _ExportBegin(string[] features, bool isDebug, string path, uint flags)
	{
		int count = 0;
		AddShaders(RCGIPaths.Root, ref count);
		RCGILog.Info($"Radiance Cascades GI: {count} compute shader sources added to the export.");
	}

	private void AddShaders(string dir, ref int count)
	{
		foreach (string file in DirAccess.GetFilesAt(dir))
			if (file.EndsWith(".comp"))
			{
				string path = $"{dir}/{file}";
				AddFile(path, FileAccess.GetFileAsBytes(path), false);
				count++;
			}
		foreach (string sub in DirAccess.GetDirectoriesAt(dir))
			AddShaders($"{dir}/{sub}", ref count);
	}
}
#endif
