using Godot;
using System.Collections.Generic;

/// CSG in the level, turned into meshes at startup (BakeCsg): the GI traces only MeshInstance3Ds.
public partial class RCGI
{
	private Node3D _bakedCsg; // baked CSG whose parent couldn't take a new child (see BakeCsgShape)
	private StandardMaterial3D _csgMaterial; // for baked surfaces without a material

	/// Before the scene is collected: each CSG tree in `level` becomes a StaticBody3D in its place, with
	/// the baked MeshInstance3D and (Use Collision) its trimesh shape, and the CSG is freed.
	private void BakeCsgShapes(Node level)
	{
		var roots = new List<CsgShape3D>();
		FindCsgRoots(level, roots);
		if (roots.Count == 0)
			return;
		long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
		long triangles = 0;
		foreach (CsgShape3D csg in roots)
			triangles += BakeCsgShape(csg);
		double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
		RCGILog.Info($"GI: {roots.Count} CSG trees baked to meshes ({triangles} triangles) in {ms:0} ms");
	}

	/// CSG roots: CSG nodes whose parent isn't one. Not below this node or in "rcgi_ignore" subtrees.
	private void FindCsgRoots(Node node, List<CsgShape3D> roots)
	{
		foreach (Node c in node.GetChildren())
		{
			if (c == this || c.IsInGroup(RCGISN.rcgi_ignore))
				continue;
			if (c is CsgShape3D csg)
				roots.Add(csg);
			else
				FindCsgRoots(c, roots);
		}
	}

	private long BakeCsgShape(CsgShape3D csg)
	{
		Node parent = csg.GetParent();
		// CSG builds its mesh in a deferred call after entering the tree: build it now.
		csg.Call(RCGISN._update_shape);
		ArrayMesh mesh = csg.BakeStaticMesh();
		// This node's ancestors are readying their children (this node among them): until that is done
		// they take no new child and give none away.
		bool busy = parent.IsAncestorOf(this);
		long triangles = 0;
		if (mesh != null && mesh.GetSurfaceCount() > 0)
		{
			for (int s = 0; s < mesh.GetSurfaceCount(); s++)
			{
				triangles += mesh.SurfaceGetArrayLen(s) / 3;
				if (mesh.SurfaceGetMaterial(s) == null)
					mesh.SurfaceSetMaterial(s, _csgMaterial ??= new StandardMaterial3D { AlbedoColor = CsgAlbedo });
			}
			var body = new StaticBody3D { CollisionLayer = csg.CollisionLayer, CollisionMask = csg.CollisionMask };
			body.AddChild(new MeshInstance3D { Name = "Mesh", Mesh = mesh });
			if (csg.UseCollision && csg.BakeCollisionShape() is Shape3D shape)
				body.AddChild(new CollisionShape3D { Name = "Shape", Shape = shape });
			string name = csg.Name;
			csg.Name = name + "_csg";
			body.Name = name;
			if (busy)
			{
				// Kept under this node instead (a plain Node: its Node3D children are in world space).
				if (_bakedCsg == null)
				{
					_bakedCsg = new Node3D { Name = "BakedCsg" };
					AddChild(_bakedCsg);
				}
				body.Transform = csg.GlobalTransform;
				_bakedCsg.AddChild(body);
			}
			else
			{
				body.Transform = csg.Transform;
				parent.AddChild(body);
			}
		}
		if (busy)
		{
			csg.UseCollision = false;
			csg.Visible = false;
			csg.QueueFree();
		}
		else
		{
			parent.RemoveChild(csg);
			csg.Free(); // its queued mesh update goes with it
		}
		return triangles;
	}
}
