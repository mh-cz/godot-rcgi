using Godot;
using System.Collections.Generic;

/// Debug view of the camera volumes (RCGI.ShowCameraVolumes): each one's box where it has scrolled to,
/// as translucent faces (seen from inside too, and through walls) with solid edges, one colour per level - finest cyan, then
/// yellow, magenta, green, orange, blue.
public partial class RCGIVolumeDebug : MeshInstance3D
{
	public RCGI Scene;

	private readonly ImmediateMesh _mesh = new();
	private readonly List<(Aabb Box, float Spacing)> _boxes = [];
	private static readonly Color[] Colors =
	[
		new(0.1f, 0.85f, 1f), new(1f, 0.85f, 0.1f), new(1f, 0.2f, 0.9f),
		new(0.3f, 1f, 0.3f), new(1f, 0.5f, 0.1f), new(0.3f, 0.4f, 1f),
	];

	public override void _Ready()
	{
		Mesh = _mesh;
		CastShadow = ShadowCastingSetting.Off;
		MaterialOverride = new StandardMaterial3D
		{
			ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
			VertexColorUseAsAlbedo = true,
			Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
			CullMode = BaseMaterial3D.CullModeEnum.Disabled,
			NoDepthTest = true, // seen through walls, like the other debug views
			RenderPriority = 90,
		};
		Visible = false;
	}

	public override void _Process(double delta)
	{
		if (!Visible || Scene?.Rc is not RCGIManager rc)
		{
			_mesh.ClearSurfaces();
			return;
		}
		rc.CameraVolumeBoxes(_boxes);
		_boxes.Sort((a, b) => a.Spacing.CompareTo(b.Spacing));
		_mesh.ClearSurfaces();
		if (_boxes.Count == 0)
			return;
		_mesh.SurfaceBegin(Mesh.PrimitiveType.Triangles);
		for (int i = 0; i < _boxes.Count; i++)
			Faces(_boxes[i].Box, Colors[i % Colors.Length] with { A = 0.035f });
		_mesh.SurfaceEnd();
		_mesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
		for (int i = 0; i < _boxes.Count; i++)
			Edges(_boxes[i].Box, Colors[i % Colors.Length] with { A = 0.9f });
		_mesh.SurfaceEnd();
	}

	private static Vector3 Corner(Aabb b, int i) =>
		b.Position + new Vector3((i & 1) != 0 ? b.Size.X : 0f, (i & 2) != 0 ? b.Size.Y : 0f, (i & 4) != 0 ? b.Size.Z : 0f);

	private void Faces(Aabb b, Color c)
	{
		// Six faces as corner indices (bit 0 = x, 1 = y, 2 = z), two triangles each.
		int[][] faces = [[0, 1, 3, 2], [4, 6, 7, 5], [0, 4, 5, 1], [2, 3, 7, 6], [0, 2, 6, 4], [1, 5, 7, 3]];
		foreach (int[] f in faces)
			foreach (int k in (int[])[f[0], f[1], f[2], f[0], f[2], f[3]])
			{
				_mesh.SurfaceSetColor(c);
				_mesh.SurfaceAddVertex(Corner(b, k));
			}
	}

	private void Edges(Aabb b, Color c)
	{
		for (int i = 0; i < 8; i++)
			for (int axis = 1; axis < 8; axis <<= 1)
				if ((i & axis) == 0)
				{
					_mesh.SurfaceSetColor(c);
					_mesh.SurfaceAddVertex(Corner(b, i));
					_mesh.SurfaceSetColor(c);
					_mesh.SurfaceAddVertex(Corner(b, i | axis));
				}
	}
}
