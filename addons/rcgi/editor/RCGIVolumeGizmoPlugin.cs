#if TOOLS
using Godot;
using System.Collections.Generic;

/// RCGIVolume gizmo:
/// - click a volume's box (its faces or outline) in the 3D view to select it; the "RC volumes" toggle in
///   the 3D toolbar turns face picking off when volumes are in the way of clicking level geometry;
/// - a selected volume shows tinted faces and six face dots: drag a dot to move that face (the opposite
///   one stays), hold Ctrl to snap it to a 0.25 m grid; undoable.
/// The visible outline is drawn by RCGIVolume itself, so it shows even without this plugin.
[Tool]
public partial class RCGIVolumeGizmoPlugin : EditorNode3DGizmoPlugin
{
	private static readonly string[] HandleNames = { "+X", "-X", "+Y", "-Y", "+Z", "-Z" };

	public EditorUndoRedoManager UndoRedo { get; set; }

	/// Faces take clicks (RCGIPlugin's toolbar toggle). Outline edges and dots always do.
	public static bool FacesPickable = true;

	private const float SnapStep = 0.25f; // m, with Ctrl held while dragging a face dot

	public RCGIVolumeGizmoPlugin()
	{
		CreateMaterial("lines", new Color(0.3f, 1f, 0.6f), false, true); // on top: visible through walls
		CreateHandleMaterial("handles");
		CreateMaterial("faces", new Color(0.3f, 1f, 0.6f, 0.07f), false, false); // translucent, selected volume only
	}

	public override string _GetGizmoName() => "RCGIVolume";

	public override bool _HasGizmo(Node3D forNode3D) => forNode3D is RCGIVolume;

	public override void _Redraw(EditorNode3DGizmo gizmo)
	{
		gizmo.Clear();
		if (gizmo.GetNode3D() is not RCGIVolume v)
			return;

		// The region is axis-aligned in world space and ignores node rotation/scale; gizmo geometry is in
		// node-local space, so world offsets are mapped through the inverse basis.
		Basis toLocal = v.GlobalBasis.Inverse();
		Vector3 h = v.Size * 0.5f;
		var lines = new List<Vector3>();
		void Line(Vector3 a, Vector3 b)
		{
			lines.Add(toLocal * a);
			lines.Add(toLocal * b);
		}

		for (int i = 0; i < 4; i++)
		{
			float sx = (i & 1) == 0 ? -1 : 1, sz = (i & 2) == 0 ? -1 : 1;
			Line(new Vector3(sx * h.X, -h.Y, sz * h.Z), new Vector3(sx * h.X, h.Y, sz * h.Z));
		}
		foreach (float y in new[] { -h.Y, h.Y })
		{
			Line(new Vector3(-h.X, y, -h.Z), new Vector3(h.X, y, -h.Z));
			Line(new Vector3(-h.X, y, h.Z), new Vector3(h.X, y, h.Z));
			Line(new Vector3(-h.X, y, -h.Z), new Vector3(-h.X, y, h.Z));
			Line(new Vector3(h.X, y, -h.Z), new Vector3(h.X, y, h.Z));
		}
		gizmo.AddCollisionSegments(lines.ToArray());

		// The six faces, as triangles: clickable (when enabled) and, while selected, drawn tinted.
		var faces = new List<Vector3>();
		void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
		{
			faces.Add(toLocal * a); faces.Add(toLocal * b); faces.Add(toLocal * c);
			faces.Add(toLocal * a); faces.Add(toLocal * c); faces.Add(toLocal * d);
		}
		for (int axis = 0; axis < 3; axis++)
			for (int side = -1; side <= 1; side += 2)
			{
				int u = (axis + 1) % 3, w = (axis + 2) % 3;
				Vector3 Corner(float su, float sw)
				{
					var p = Vector3.Zero;
					p[axis] = side * h[axis];
					p[u] = su * h[u];
					p[w] = sw * h[w];
					return p;
				}
				Quad(Corner(-1, -1), Corner(1, -1), Corner(1, 1), Corner(-1, 1));
			}
		var faceMesh = new ArrayMesh();
		var arrays = new Godot.Collections.Array();
		arrays.Resize((int)Mesh.ArrayType.Max);
		arrays[(int)Mesh.ArrayType.Vertex] = faces.ToArray();
		faceMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
		if (FacesPickable)
			gizmo.AddCollisionTriangles(faceMesh.GenerateTriangleMesh());
		if (EditorInterface.Singleton.GetSelection().GetSelectedNodes().Contains(v))
			gizmo.AddMesh(faceMesh, GetMaterial("faces", gizmo));

		var handles = new Vector3[6];
		for (int i = 0; i < 6; i++)
		{
			var offset = Vector3.Zero;
			int axis = i / 2;
			offset[axis] = (i % 2 == 0 ? 1 : -1) * h[axis];
			handles[i] = toLocal * offset;
		}
		gizmo.AddHandles(handles, GetMaterial("handles", gizmo), []);
	}

	public override string _GetHandleName(EditorNode3DGizmo gizmo, int handleId, bool secondary)
		=> handleId >= 0 && handleId < 6 ? HandleNames[handleId] : "";

	public override Variant _GetHandleValue(EditorNode3DGizmo gizmo, int handleId, bool secondary)
	{
		var v = (RCGIVolume)gizmo.GetNode3D();
		return new Godot.Collections.Array { v.Size, v.GlobalPosition };
	}

	public override void _SetHandle(EditorNode3DGizmo gizmo, int handleId, bool secondary, Camera3D camera, Vector2 screenPos)
	{
		var v = (RCGIVolume)gizmo.GetNode3D();
		int axis = handleId / 2;
		float sign = handleId % 2 == 0 ? 1f : -1f;
		var dir = Vector3.Zero;
		dir[axis] = 1f;

		Vector3 center = v.GlobalPosition;
		Vector3 rayFrom = camera.ProjectRayOrigin(screenPos);
		Vector3 rayDir = camera.ProjectRayNormal(screenPos);
		Vector3[] closest = Geometry3D.GetClosestPointsBetweenSegments(
			center - dir * 10000f, center + dir * 10000f, rayFrom, rayFrom + rayDir * 10000f);
		float face = (closest[0] - center).Dot(dir); // dragged face, relative to the current centre
		if (Input.IsKeyPressed(Key.Ctrl))
			face = Mathf.Snapped(center[axis] + face, SnapStep) - center[axis]; // snap the face's world position

		// Keep the opposite face where it is.
		float opposite = -sign * v.Size[axis] * 0.5f;
		float newSize = Mathf.Max(sign * (face - opposite), 0.1f);
		Vector3 size = v.Size;
		size[axis] = newSize;
		v.Size = size;
		v.GlobalPosition = center + dir * (opposite + sign * newSize * 0.5f);
	}

	public override void _CommitHandle(EditorNode3DGizmo gizmo, int handleId, bool secondary, Variant restore, bool cancel)
	{
		var v = (RCGIVolume)gizmo.GetNode3D();
		Godot.Collections.Array old = restore.AsGodotArray();
		Vector3 oldSize = old[0].AsVector3(), oldPos = old[1].AsVector3();
		if (cancel || UndoRedo == null)
		{
			if (cancel)
			{
				v.Size = oldSize;
				v.GlobalPosition = oldPos;
			}
			return;
		}
		UndoRedo.CreateAction("Resize RC volume");
		UndoRedo.AddDoProperty(v, "Size", v.Size);
		UndoRedo.AddDoProperty(v, "global_position", v.GlobalPosition);
		UndoRedo.AddUndoProperty(v, "Size", oldSize);
		UndoRedo.AddUndoProperty(v, "global_position", oldPos);
		UndoRedo.CommitAction();
	}
}
#endif
