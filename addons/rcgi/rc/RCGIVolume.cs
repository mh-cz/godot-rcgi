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

	/// With RCGIScene.LoadDistance (large worlds): keep this volume loaded wherever the camera is, e.g.
	/// a coarse volume over the whole map that the finer room volumes fall back to.
	[Export] public bool AlwaysLoaded;

	/// Open worlds: the volume moves with the camera instead of staying where it is placed (a "clipmap":
	/// fixed cost and memory however big the world). Each time the camera has moved FollowStep from the
	/// volume's centre, the GI around the new centre is built in the background while the current one
	/// keeps lighting, then takes over. Give it a coarse ProbeSpacing and a low Priority so placed room
	/// volumes win where they exist. In the editor the outline stays at the node; the GI preview follows
	/// the editor camera.
	[Export] public bool FollowCamera;
	/// How far (m) the camera moves before the volume re-centres. 0 = a quarter of its size on each axis.
	/// Smaller = the camera stays nearer the middle, but more rebuilds.
	[Export(PropertyHint.Range, "0,64,0.5,or_greater,suffix:m")] public float FollowStep;

	/// Re-centring step per axis.
	public Vector3 FollowSteps => FollowStep > 0f ? new Vector3(FollowStep, FollowStep, FollowStep) : _size * 0.25f;

	/// Width (m) of the fade into lower-priority regions at this region's faces. Extend the region through
	/// its bounding walls by at least this much so the fade happens inside the walls.
	[Export(PropertyHint.Range, "0.05,4,0.05,or_greater")] public float BlendDistance = 0.5f;

	private bool _showProbes;
	/// Editor: a dot at every level-0 probe position (the finest probes; each coarser level has half as
	/// many per axis), to see the probe density. Very large volumes show every n-th probe (at most 100k
	/// dots). Not drawn in the game.
	[Export]
	public bool ShowProbes
	{
		get => _showProbes;
		set
		{
			_showProbes = value;
			RefreshEditorView();
		}
	}

	/// Editor: whether volumes are drawn and clickable (RCGIPlugin's "RCGI Volumes" toggle). When off, only
	/// the selected volume shows (outline, probe dots, handles). Kept on the main loop object so it
	/// survives the C# reload after a build.
	public static bool EditorShowVolumes
	{
		get
		{
			GodotObject loop = Engine.GetMainLoop();
			return loop == null || !loop.HasMeta("rcgi_show_volumes") || loop.GetMeta("rcgi_show_volumes").AsBool();
		}
		set => Engine.GetMainLoop()?.SetMeta("rcgi_show_volumes", value);
	}

	/// Drawn in the editor right now: volumes shown, or this one selected.
	/// Made by RCGIScene's Large World settings at start (not saved, not drawn in the editor).
	public bool Generated;

	public bool EditorDrawn()
	{
		if (Generated)
			return false;
#if TOOLS
		return EditorShowVolumes || EditorInterface.Singleton.GetSelection().GetSelectedNodes().Contains(this);
#else
		return true;
#endif
	}

	private MultiMeshInstance3D _dots;
	private const int MaxDots = 100_000;

	public Vector3 Min => GlobalPosition - _size * 0.5f;
	public Vector3 Max => GlobalPosition + _size * 0.5f;

	// ---------------------------------------------------------------- editor outline

	private MeshInstance3D _outline;

	public const string Group = "rcgi_volumes";

	public override void _EnterTree() => AddToGroup(Group);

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

	/// Redraws the editor view (outline, probe dots, gizmo): after edits, selection changes and the
	/// "RCGI Volumes" toggle (RCGIPlugin).
	public void RefreshEditorView()
	{
		if (!Engine.IsEditorHint() || !IsInsideTree())
			return;
		UpdateGizmos(); // selection edges + resize handles from the plugin
		if (!EditorDrawn())
		{
			if (_outline != null)
				_outline.Visible = false;
			if (_dots != null)
				_dots.Visible = false;
			return;
		}
		DrawOutline();
		_outline.Visible = true;
		DrawProbes();
		if (_dots != null)
			_dots.Visible = true;
	}

	/// Wireframe of the region (axis-aligned, like the probe grid), coloured by priority, with the
	/// level-0 probe spacing as tick marks along two bottom edges. Drawn through walls.
	/// The level-0 probe grid as RCGIManager builds it: per axis max(2, ceil(size / spacing)) probes,
	/// the first half a spacing in from the minimum corner.
	private void DrawProbes()
	{
		if (!_showProbes)
		{
			_dots?.QueueFree();
			_dots = null;
			return;
		}
		if (_dots == null || !IsInstanceValid(_dots))
		{
			var material = new StandardMaterial3D
			{
				ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
				UsePointSize = true,
				PointSize = 3f,
				AlbedoColor = new Color(0.35f, 1f, 0.55f),
			};
			_dots = new MultiMeshInstance3D
			{
				TopLevel = true, // world positions, whatever the node's own transform
				CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
				Multimesh = new MultiMesh
				{
					TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
					Mesh = new PointMesh { Material = material },
				},
			};
			AddChild(_dots, false, InternalMode.Back); // no owner: never saved
		}
		float s = _probeSpacing;
		var counts = new Vector3I(Mathf.Max(2, Mathf.CeilToInt(_size.X / s)), Mathf.Max(2, Mathf.CeilToInt(_size.Y / s)),
			Mathf.Max(2, Mathf.CeilToInt(_size.Z / s)));
		long total = (long)counts.X * counts.Y * counts.Z;
		int stride = total <= MaxDots ? 1 : Mathf.CeilToInt(Mathf.Pow(total / (float)MaxDots, 1f / 3f));
		var shown = new Vector3I((counts.X + stride - 1) / stride, (counts.Y + stride - 1) / stride, (counts.Z + stride - 1) / stride);
		int n = shown.X * shown.Y * shown.Z;
		var buffer = new float[n * 12]; // per instance: 3x4 row-major transform (identity basis + position)
		Vector3 origin = Min + Vector3.One * (0.5f * s);
		int k = 0;
		for (int z = 0; z < counts.Z; z += stride)
		for (int y = 0; y < counts.Y; y += stride)
		for (int x = 0; x < counts.X; x += stride)
		{
			Vector3 p = origin + new Vector3(x, y, z) * s;
			int o = k++ * 12;
			buffer[o] = 1f; buffer[o + 3] = p.X;
			buffer[o + 5] = 1f; buffer[o + 7] = p.Y;
			buffer[o + 10] = 1f; buffer[o + 11] = p.Z;
		}
		_dots.GlobalTransform = Transform3D.Identity;
		_dots.Multimesh.InstanceCount = n;
		_dots.Multimesh.Buffer = buffer; // one call for all dots (per-instance calls are slow when dragging)
	}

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
