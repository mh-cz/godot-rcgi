/// Where the GI addon lives. Shaders are loaded from here at runtime (and the material shaders
/// #include these paths literally), so move the folder only together with those strings.
public static class GiPaths
{
	public const string Root = "res://addons/gi";
	public const string Core = Root + "/core";
	public const string Rc = Root + "/rc";
}
