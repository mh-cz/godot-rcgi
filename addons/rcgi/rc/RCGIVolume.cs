using Godot;

/// A Radiance Cascades region: an axis-aligned box with its own cascade stack. Place it with the node
/// position (its centre) and set its extent with Size, not node scale. Rotation and scale are ignored.
///
/// Regions may overlap: higher Priority wins (ties go to the denser region), fading into the next region
/// over BlendDistance at its faces. Extend a region through the walls that bound it by at least
/// BlendDistance so the fade happens inside the walls. Read once by RCGIManager when the scene starts.
///
/// Editor: the region draws its own outline (always visible). The "Radiance Cascades GI" plugin (addons/rcgi, enabled in Project Settings > Plugins)
/// adds click-to-select on the outline and face handles to resize it.
[Tool]
[GlobalClass]
public partial class RCGIVolume : Node3D
{
	private Vector3 _size = new(10, 4, 10);
	private float _probeSpacing = 1f;
	private int _priority;

	/// Extent of the region in metres, centred on the node's position (node scale and rotation are ignored).
	[Export]
	public Vector3 Size
	{
		get => _size;
		set
		{
			_size = new Vector3(Mathf.Max(value.X, 0.1f), Mathf.Max(value.Y, 0.1f), Mathf.Max(value.Z, 0.1f));
			RefreshEditorView();
			UpdateConfigurationWarnings();
		}
	}

	/// Level-0 probe spacing (m); each cascade level doubles it. Roughly half the width of the narrowest
	/// space the region covers. Neighbouring regions with the same spacing blend most seamlessly.
	[Export(PropertyHint.Range, "0.25,8,0.05,or_greater")]
	public float ProbeSpacing
	{
		get => _probeSpacing;
		set
		{
			_probeSpacing = Mathf.Max(value, 0.05f);
			UpdateConfigurationWarnings();
			RefreshEditorView();
		}
	}

	/// Where regions overlap, the higher priority wins (ties go to the denser region); it fades into the
	/// next region over BlendDistance at its faces.
	[Export]
	public int Priority
	{
		get => _priority;
		set
		{
			_priority = value;
			RefreshEditorView();
		}
	}

	/// Width (m) of the fade into lower-priority regions at this region's faces. Extend the region through
	/// its bounding walls by at least this much so the fade happens inside the walls.
	[Export(PropertyHint.Range, "0.05,4,0.05,or_greater")] public float BlendDistance = 0.5f;

	public Vector3 Min => GlobalPosition - _size * 0.5f;
	public Vector3 Max => GlobalPosition + _size * 0.5f;

	// ---------------------------------------------------------------- editor outline

	private MeshInstance3D _outline;

	public override void _Ready()
	{
		if (!Engine.IsEditorHint())
			return;
		SetNotifyTransform(true);
		RefreshEditorView();
	}

	public override void _Notification(int what)
	{
		if (what == NotificationTransformChanged && Engine.IsEditorHint())
		{
			RefreshEditorView();
			UpdateConfigurationWarnings();
		}
	}

	/// Editor warnings: scale / rotation (ignored) and probe counts that would need a lot of GPU memory.
	public override string[] _GetConfigurationWarnings()
	{
		var warnings = new System.Collections.Generic.List<string>();
		Basis b = GlobalBasis;
		if (!b.Scale.IsEqualApprox(Vector3.One))
			warnings.Add($"Node scale {b.Scale} is ignored: the region is Size ({_size}) around the node. Set Size instead, or reset the scale.");
		if (!b.Orthonormalized().IsEqualApprox(Basis.Identity))
			warnings.Add("Rotation is ignored: regions are axis-aligned boxes.");
		double probes = (double)(_size.X / _probeSpacing) * (_size.Y / _probeSpacing) * (_size.Z / _probeSpacing);
		if (probes > 1_000_000)
			warnings.Add($"~{probes / 1e6:0.#} million level-0 probes (several hundred MB of GPU memory). For open ground " +
				"use a coarse ProbeSpacing (2-4 m) and keep fine spacing for rooms.");
		return warnings.ToArray();
	}

	private void RefreshEditorView()
	{
		if (!Engine.IsEditorHint() || !IsInsideTree())
			return;
		UpdateGizmos(); // selection edges + resize handles from the RC Tools plugin
		DrawOutline();
	}

	/// Wireframe of the region (axis-aligned, like the probe grid), coloured by priority, with the
	/// level-0 probe spacing as tick marks along two bottom edges. Drawn through walls.
	private void DrawOutline()
	{
		if (_outline == null)
		{
			_outline = new MeshInstance3D
			{
				CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
				GIMode = GeometryInstance3D.GIModeEnum.Disabled,
				TopLevel = true, // the region ignores the node's rotation and scale
			};
			AddChild(_outline, false, InternalMode.Front); // internal: not saved, not shown in the tree
		}
		_outline.GlobalTransform = new Transform3D(Basis.Identity, GlobalPosition);

		var mat = new StandardMaterial3D
		{
			ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
			VertexColorUseAsAlbedo = true,
			NoDepthTest = true,
		};
		var mesh = new ImmediateMesh();
		mesh.SurfaceBegin(Mesh.PrimitiveType.Lines, mat);
		Vector3 h = _size * 0.5f;
		Color color = Color.FromHsv(Mathf.PosMod(0.4f + 0.13f * _priority, 1f), 0.8f, 1f);
		for (int i = 0; i < 4; i++)
		{
			float sx = (i & 1) == 0 ? -1 : 1, sz = (i & 2) == 0 ? -1 : 1;
			Line(mesh, color, new Vector3(sx * h.X, -h.Y, sz * h.Z), new Vector3(sx * h.X, h.Y, sz * h.Z));
		}
		foreach (float y in new[] { -h.Y, h.Y })
		{
			Line(mesh, color, new Vector3(-h.X, y, -h.Z), new Vector3(h.X, y, -h.Z));
			Line(mesh, color, new Vector3(-h.X, y, h.Z), new Vector3(h.X, y, h.Z));
			Line(mesh, color, new Vector3(-h.X, y, -h.Z), new Vector3(-h.X, y, h.Z));
			Line(mesh, color, new Vector3(h.X, y, -h.Z), new Vector3(h.X, y, h.Z));
		}
		float s = _probeSpacing;
		float tick = Mathf.Min(0.3f, s * 0.4f);
		if (_size.X / s <= 2000)
			for (float x = -h.X + 0.5f * s; x < h.X; x += s)
				Line(mesh, color, new Vector3(x, -h.Y, -h.Z), new Vector3(x, -h.Y + tick, -h.Z));
		if (_size.Z / s <= 2000)
			for (float z = -h.Z + 0.5f * s; z < h.Z; z += s)
				Line(mesh, color, new Vector3(-h.X, -h.Y, z), new Vector3(-h.X, -h.Y + tick, z));
		mesh.SurfaceEnd();
		_outline.Mesh = mesh;
	}

	private static void Line(ImmediateMesh mesh, Color color, Vector3 a, Vector3 b)
	{
		mesh.SurfaceSetColor(color);
		mesh.SurfaceAddVertex(a);
		mesh.SurfaceSetColor(color);
		mesh.SurfaceAddVertex(b);
	}
}
