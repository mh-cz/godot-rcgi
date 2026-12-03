using Godot;

/// Info lines for the console (scene stats, probe counts, streaming...): printed only while the RCGI node's
/// PrintInfo is on. Warnings and errors go through GD.PushWarning / GD.PushError and always show.
public static class RCGILog
{
	/// Set by RCGI.PrintInfo; off until an RCGI node turns it on.
	public static bool Enabled;

	public static void Info(string text)
	{
		if (Enabled)
			GD.Print(text);
	}
}
