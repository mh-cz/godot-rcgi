using Godot;

/// The Upscaling group: the game viewport's 3D render scale and upscaler, applied when the settings change
/// (so whatever else sets the viewport afterwards - e.g. a benchmark script - isn't fought every frame) and
/// put back to the project's settings when the node leaves the tree. Never in the editor.
public partial class RCGI
{
	public enum UpscaleMode { Off, Bilinear, Fsr, Fsr2 }

	private (UpscaleMode Mode, float Scale, float Sharpness)? _upscaleApplied;

	private void UpdateUpscale()
	{
		if (Engine.IsEditorHint() || _isPreview || GetViewport() is not Viewport vp)
			return;
		var want = (Upscale, Mathf.Clamp(RenderScale, 0.25f, 1f), Mathf.Clamp(FsrSharpness, 0f, 2f));
		if (_upscaleApplied == want)
			return;
		bool wasOn = _upscaleApplied is { Mode: not UpscaleMode.Off };
		_upscaleApplied = want;
		if (want.Item1 == UpscaleMode.Off)
		{
			if (wasOn)
				RestoreUpscale(vp);
			return;
		}
		vp.Scaling3DMode = want.Item1 switch
		{
			UpscaleMode.Fsr => Viewport.Scaling3DModeEnum.Fsr,
			UpscaleMode.Fsr2 => Viewport.Scaling3DModeEnum.Fsr2,
			_ => Viewport.Scaling3DModeEnum.Bilinear,
		};
		vp.Scaling3DScale = want.Item2;
		vp.FsrSharpness = want.Item3;
	}

	private void ReleaseUpscale()
	{
		if (_upscaleApplied is { Mode: not UpscaleMode.Off } && GetViewport() is Viewport vp)
			RestoreUpscale(vp);
		_upscaleApplied = null;
	}

	private static void RestoreUpscale(Viewport vp)
	{
		vp.Scaling3DMode = (Viewport.Scaling3DModeEnum)ProjectSettings.GetSetting("rendering/scaling_3d/mode", 0).AsInt32();
		vp.Scaling3DScale = ProjectSettings.GetSetting("rendering/scaling_3d/scale", 1f).AsSingle();
		vp.FsrSharpness = ProjectSettings.GetSetting("rendering/scaling_3d/fsr_sharpness", 0.2f).AsSingle();
	}
}
