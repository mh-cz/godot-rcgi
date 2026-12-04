using Godot;
using System;

/// Debug view of the traced mesh geometry: each mesh instance RCGI traces (for skinned meshes, one
/// rigid piece per bone) drawn as a wireframe of its mesh-space bounding box at its current transform,
/// i.e. exactly where the GI tracer thinks it is. Colour per bone (per surface for rigid meshes).
/// Drawn on top of everything.
public partial class RCGIMeshDebug : MeshInstance3D
{
	public RCGI Scene;

	private readonly ImmediateMesh _mesh = new();

	public override void _Ready()
	{
		Mesh = _mesh;
		CastShadow = ShadowCastingSetting.Off;
		MaterialOverride = new StandardMaterial3D
		{
			ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
			VertexColorUseAsAlbedo = true,
			NoDepthTest = true,
			RenderPriority = 100,
		};
		Visible = false;
	}

	public override void _Process(double delta)
	{
		_mesh.ClearSurfaces();
		if (!Visible || Scene == null || Scene.Meshes.Count == 0)
			return;
		_mesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
		for (int i = 0; i < Scene.Meshes.Count; i++)
		{
			RCGI.MeshSource m = Scene.Meshes[i];
			if (!m.Alive || m.Deform != null || !IsInstanceValid(m.Node) || !m.Node.IsVisibleInTree())
				continue;
			Transform3D xf = Scene.MeshTransform(i);
			int key = m.Skeleton != null ? m.Bone : i;
			Color c = Color.FromHsv(Mathf.PosMod(key * 0.618034f, 1f), 0.8f, 1f);
			DrawBox(xf, m.Blas.Lo, m.Blas.Hi, c);
		}
		_mesh.SurfaceEnd();
	}

	private void DrawBox(Transform3D xf, Vector3 lo, Vector3 hi, Color c)
	{
		Span<Vector3> p = stackalloc Vector3[8];
		for (int k = 0; k < 8; k++)
			p[k] = xf * new Vector3((k & 1) != 0 ? hi.X : lo.X, (k & 2) != 0 ? hi.Y : lo.Y, (k & 4) != 0 ? hi.Z : lo.Z);
		for (int k = 0; k < 8; k++)
			for (int axis = 1; axis < 8; axis <<= 1)
				if ((k & axis) == 0)
				{
					_mesh.SurfaceSetColor(c);
					_mesh.SurfaceAddVertex(p[k]);
					_mesh.SurfaceSetColor(c);
					_mesh.SurfaceAddVertex(p[k | axis]);
				}
	}
}
