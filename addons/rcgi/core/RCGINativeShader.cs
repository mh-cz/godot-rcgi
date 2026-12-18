using Godot;

/// Catches the shader a StandardMaterial3D really draws with. Material.InspectNativeShaderCode (the editor's
/// "Inspect Native Shader Code") hands the material's generated shader, a frame later (deferred), to every
/// node in the group "_native_shader_source_visualizer", method "_inspect_shader": the only way a script can
/// reach that code. RCGI.Materials.cs asks, and reads Last after each answer.
[Tool]
public partial class RCGINativeShader : Node
{
	/// The shader of the latest answer (invalid: none since RCGI last read it).
	public Rid Last;

	// Name and argument fixed by the engine (Material::inspect_native_shader_code).
	public void _inspect_shader(Rid shader) => Last = shader;
}
