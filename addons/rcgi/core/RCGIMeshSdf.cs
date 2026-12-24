using Godot;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

/// Distance queries against the mesh pieces present at load (probe placement: RCGI.SceneDistance /
/// DistanceBelow), on their bottom-level BVHs (RCGIMeshBlas). A frozen snapshot: arrays are never changed
/// after construction, so worker threads (streaming layouts) can query it while the scene goes on.
///
/// Distances are in world units, exact for uniformly scaled instances and a lower bound otherwise.
/// Negative inside a closed mesh: decided like the GPU does (rcgi_geometry), by whether a ray from the
/// point first hits a triangle from behind. Open meshes (rcgi_two_sided) are never "inside".
/// A mesh is often several pieces (one per surface: a dirt block and the concrete lining of the tunnel
/// cut through it), none of them closed on its own; the inside test casts its ray against all pieces of
/// the same mesh (Instance.Group) together, else the tunnel's air counted as inside the dirt (the ray
/// passed the lining's ceiling, a different piece, and hit the dirt's top from below): every probe in it
/// was turned off, and its surfaces got the light of the probes outside.
public sealed class RCGIMeshSdf
{
	public struct Instance
	{
		public Transform3D WorldToLocal;
		public float MinScale; // smallest axis scale of local -> world
		public Aabb World;
		public int NodeBase, TriBase;
		public bool TwoSided;
		public int Group; // pieces of the same mesh (MeshInstance3D) share it: the inside test takes them together
	}

	private readonly Instance[] _inst;
	private readonly float[] _nodes; // RCGIBoxBvh layout, 8 floats per node (skip / leaf as uint bits)
	private readonly float[] _tris; // RCGIMeshBlas layout, 20 floats per triangle: v0, e1, e2, uv, n
	private const float Cell = 4f;
	private readonly Vector3 _gridMin;
	private readonly Vector3I _dims;
	private readonly int[][] _grid;
	private readonly int[][] _groupPieces; // per group: its closed (not two-sided) pieces
	private readonly Aabb[] _groupWorld; // per group: the bounds of those pieces

	public int Count => _inst.Length;

	public RCGIMeshSdf(List<Instance> instances, byte[] nodes, byte[] tris)
	{
		_inst = instances.ToArray();
		_nodes = MemoryMarshal.Cast<byte, float>(nodes).ToArray();
		_tris = MemoryMarshal.Cast<byte, float>(tris).ToArray();
		Vector3 min = Vector3.Inf, max = -Vector3.Inf;
		foreach (Instance i in _inst)
		{
			min = min.Min(i.World.Position);
			max = max.Max(i.World.End);
		}
		if (_inst.Length == 0)
			min = max = Vector3.Zero;
		_gridMin = min;
		_dims = new Vector3I(Math.Max(1, Mathf.CeilToInt((max.X - min.X) / Cell)), Math.Max(1, Mathf.CeilToInt((max.Y - min.Y) / Cell)),
			Math.Max(1, Mathf.CeilToInt((max.Z - min.Z) / Cell)));
		if ((long)_dims.X * _dims.Y * _dims.Z > 4_000_000)
			_dims = Vector3I.One; // huge sparse level: one cell (the BVHs still prune)
		var lists = new List<int>[_dims.X * _dims.Y * _dims.Z];
		for (int k = 0; k < _inst.Length; k++)
			ForCells(_inst[k].World, c => (lists[c] ??= []).Add(k));
		_grid = new int[lists.Length][];
		for (int c = 0; c < lists.Length; c++)
			_grid[c] = lists[c]?.ToArray() ?? [];
		int groups = 0;
		foreach (Instance i in _inst)
			groups = Math.Max(groups, i.Group + 1);
		var pieces = new List<int>[groups];
		_groupWorld = new Aabb[groups];
		for (int k = 0; k < _inst.Length; k++)
		{
			if (_inst[k].TwoSided)
				continue;
			int g = _inst[k].Group;
			if (pieces[g] == null)
			{
				pieces[g] = [];
				_groupWorld[g] = _inst[k].World;
			}
			else
				_groupWorld[g] = _groupWorld[g].Merge(_inst[k].World);
			pieces[g].Add(k);
		}
		_groupPieces = new int[groups][];
		for (int g = 0; g < groups; g++)
			_groupPieces[g] = pieces[g]?.ToArray() ?? [];
	}

	private void ForCells(Aabb box, Action<int> f)
	{
		if (_dims == Vector3I.One)
		{
			f(0);
			return;
		}
		Vector3 lo = (box.Position - _gridMin) / Cell, hi = (box.End - _gridMin) / Cell;
		for (int z = Math.Max(0, (int)lo.Z); z <= Math.Min(_dims.Z - 1, (int)hi.Z); z++)
			for (int y = Math.Max(0, (int)lo.Y); y <= Math.Min(_dims.Y - 1, (int)hi.Y); y++)
				for (int x = Math.Max(0, (int)lo.X); x <= Math.Min(_dims.X - 1, (int)hi.X); x++)
					f(x + _dims.X * (y + _dims.Y * z));
	}

	/// Signed distance to the nearest mesh surface, exact below maxDistance, else maxDistance.
	public float Distance(Vector3 p, float maxDistance)
	{
		float best = maxDistance;
		if (_inst.Length == 0)
			return best;
		var query = new Aabb(p - Vector3.One * maxDistance, Vector3.One * (2 * maxDistance));
		Span<ulong> seen = stackalloc ulong[(_inst.Length + 63) / 64];
		// Each mesh's inside test once per query: tested / inside bits per group.
		int groupWords = (_groupPieces.Length + 63) / 64;
		Span<ulong> tested = groupWords <= 256 ? stackalloc ulong[groupWords] : new ulong[groupWords];
		Span<ulong> within = groupWords <= 256 ? stackalloc ulong[groupWords] : new ulong[groupWords];
		bool inside = false;
		Vector3 lo = ((query.Position - _gridMin) / Cell).Floor(), hi = ((query.End - _gridMin) / Cell).Floor();
		int x0 = 0, x1 = 0, y0 = 0, y1 = 0, z0 = 0, z1 = 0;
		if (_dims != Vector3I.One)
		{
			x0 = Math.Max(0, (int)lo.X); x1 = Math.Min(_dims.X - 1, (int)hi.X);
			y0 = Math.Max(0, (int)lo.Y); y1 = Math.Min(_dims.Y - 1, (int)hi.Y);
			z0 = Math.Max(0, (int)lo.Z); z1 = Math.Min(_dims.Z - 1, (int)hi.Z);
		}
		for (int z = z0; z <= z1; z++)
			for (int y = y0; y <= y1; y++)
				for (int x = x0; x <= x1; x++)
					foreach (int k in _grid[x + _dims.X * (y + _dims.Y * z)])
					{
						ulong bit = 1UL << (k & 63);
						if ((seen[k >> 6] & bit) != 0)
							continue;
						seen[k >> 6] |= bit;
						ref readonly Instance inst = ref _inst[k];
						if (!inst.World.Grow(best).HasPoint(p) && !inst.World.HasPoint(p))
							continue;
						Vector3 q = inst.WorldToLocal * p;
						float d = NearestLocal(inst, q, best / inst.MinScale) * inst.MinScale;
						if (!inst.TwoSided && InsideGroup(inst.Group, p, tested, within))
						{
							inside = true;
							best = MathF.Min(best, d);
						}
						else if (d < best)
						{
							best = d;
						}
					}
		return inside ? -best : best;
	}

	/// Distance straight down to the first mesh surface (+infinity if none within maxDistance).
	public float DistanceBelow(Vector3 p, float maxDistance)
	{
		float best = float.PositiveInfinity;
		var ray = new Aabb(p - new Vector3(0, maxDistance, 0), new Vector3(0, maxDistance, 0));
		for (int k = 0; k < _inst.Length; k++)
		{
			ref readonly Instance inst = ref _inst[k];
			if (!inst.World.Grow(1e-3f).Intersects(ray.Grow(1e-3f)))
				continue;
			Vector3 o = inst.WorldToLocal * p;
			Vector3 d = inst.WorldToLocal.Basis * Vector3.Down;
			float len = d.Length();
			if (len < 1e-8f)
				continue;
			float t = RayLocal(inst, o, d / len, maxDistance * len, out _);
			if (t >= 0f)
				best = MathF.Min(best, t / len);
		}
		return best;
	}

	// ---------------------------------------------------------------- BVH walks (mesh space)

	private uint Skip(int node) => BitConverter.SingleToUInt32Bits(_nodes[node * 8 + 3]);
	private uint Leaf(int node) => BitConverter.SingleToUInt32Bits(_nodes[node * 8 + 7]);

	private float NearestLocal(in Instance inst, Vector3 q, float radius)
	{
		float bestSq = radius * radius;
		int end = (int)Skip(inst.NodeBase);
		int node = 0;
		while (node < end)
		{
			int n = inst.NodeBase + node;
			float dx = MathF.Max(MathF.Max(_nodes[n * 8] - q.X, q.X - _nodes[n * 8 + 4]), 0f);
			float dy = MathF.Max(MathF.Max(_nodes[n * 8 + 1] - q.Y, q.Y - _nodes[n * 8 + 5]), 0f);
			float dz = MathF.Max(MathF.Max(_nodes[n * 8 + 2] - q.Z, q.Z - _nodes[n * 8 + 6]), 0f);
			bool near = dx * dx + dy * dy + dz * dz < bestSq;
			uint leaf = Leaf(n);
			if (near && leaf != 0)
			{
				int first = (int)(leaf >> 8), count = (int)(leaf & 0xFF);
				for (int t = first; t < first + count; t++)
					bestSq = MathF.Min(bestSq, TriangleDistanceSq(inst.TriBase + t, q));
				node = (int)Skip(n);
			}
			else
			{
				node = near && leaf == 0 ? node + 1 : (int)Skip(n);
			}
		}
		return MathF.Sqrt(bestSq);
	}

	/// Closest hit distance along a unit local ray within maxT (-1 = none); back = hit from behind.
	private float RayLocal(in Instance inst, Vector3 o, Vector3 d, float maxT, out bool back)
	{
		back = false;
		float best = maxT;
		bool hit = false;
		var inv = new Vector3(MathF.Abs(d.X) > 1e-12f ? 1f / d.X : 1e30f, MathF.Abs(d.Y) > 1e-12f ? 1f / d.Y : 1e30f,
			MathF.Abs(d.Z) > 1e-12f ? 1f / d.Z : 1e30f);
		int end = (int)Skip(inst.NodeBase);
		int node = 0;
		while (node < end)
		{
			int n = inst.NodeBase + node;
			float tx1 = (_nodes[n * 8] - o.X) * inv.X, tx2 = (_nodes[n * 8 + 4] - o.X) * inv.X;
			float ty1 = (_nodes[n * 8 + 1] - o.Y) * inv.Y, ty2 = (_nodes[n * 8 + 5] - o.Y) * inv.Y;
			float tz1 = (_nodes[n * 8 + 2] - o.Z) * inv.Z, tz2 = (_nodes[n * 8 + 6] - o.Z) * inv.Z;
			float tn = MathF.Max(MathF.Max(MathF.Min(tx1, tx2), MathF.Min(ty1, ty2)), MathF.Max(MathF.Min(tz1, tz2), 0f));
			float tf = MathF.Min(MathF.Min(MathF.Max(tx1, tx2), MathF.Max(ty1, ty2)), MathF.Min(MathF.Max(tz1, tz2), best));
			bool over = tn <= tf;
			uint leaf = Leaf(n);
			if (over && leaf != 0)
			{
				int first = (int)(leaf >> 8), count = (int)(leaf & 0xFF);
				for (int t = first; t < first + count; t++)
					if (RayTriangle(inst.TriBase + t, o, d, best, out float th, out bool b))
					{
						best = th;
						back = b;
						hit = true;
					}
				node = (int)Skip(n);
			}
			else
			{
				node = over && leaf == 0 ? node + 1 : (int)Skip(n);
			}
		}
		return hit ? best : -1f;
	}

	/// Inside a closed mesh: a ray (fixed odd direction) first hits a triangle of the mesh - any of its
	/// pieces - from behind. Remembered per group for the rest of the query (tested / within bits).
	private bool InsideGroup(int g, Vector3 p, Span<ulong> tested, Span<ulong> within)
	{
		ulong bit = 1UL << (g & 63);
		if ((tested[g >> 6] & bit) != 0)
			return (within[g >> 6] & bit) != 0;
		tested[g >> 6] |= bit;
		if (!_groupWorld[g].HasPoint(p))
			return false;
		var dir = new Vector3(0.5773f, 0.5774f, 0.5772f);
		float best = float.PositiveInfinity;
		bool back = false;
		foreach (int k in _groupPieces[g])
		{
			ref readonly Instance inst = ref _inst[k];
			Vector3 o = inst.WorldToLocal * p;
			Vector3 d = inst.WorldToLocal.Basis * dir;
			float len = d.Length();
			if (len < 1e-8f)
				continue;
			// Local ray length per world unit is len: compare hits in world units.
			float t = RayLocal(inst, o, d / len, float.IsPositiveInfinity(best) ? 1e30f : best * len, out bool b);
			if (t >= 0f && t / len < best)
			{
				best = t / len;
				back = b;
			}
		}
		if (back)
			within[g >> 6] |= bit;
		return back;
	}

	private bool RayTriangle(int t, Vector3 o, Vector3 d, float maxT, out float th, out bool back)
	{
		int b = t * 20;
		var v0 = new Vector3(_tris[b], _tris[b + 1], _tris[b + 2]);
		var e1 = new Vector3(_tris[b + 4], _tris[b + 5], _tris[b + 6]);
		var e2 = new Vector3(_tris[b + 8], _tris[b + 9], _tris[b + 10]);
		th = 0f;
		back = false;
		Vector3 pv = d.Cross(e2);
		float det = e1.Dot(pv);
		if (MathF.Abs(det) < 1e-12f)
			return false;
		float inv = 1f / det;
		Vector3 tv = o - v0;
		float u = tv.Dot(pv) * inv;
		if (u < 0f || u > 1f)
			return false;
		Vector3 qv = tv.Cross(e1);
		float v = d.Dot(qv) * inv;
		if (v < 0f || u + v > 1f)
			return false;
		th = e2.Dot(qv) * inv;
		if (th <= 1e-6f || th >= maxT)
			return false;
		back = e1.Cross(e2).Dot(d) > 0f; // cross(e1, e2) points out of the mesh
		return true;
	}

	/// Squared distance from q to triangle t (Ericson, Real-Time Collision Detection 5.1.5).
	private float TriangleDistanceSq(int t, Vector3 p)
	{
		int b = t * 20;
		var a = new Vector3(_tris[b], _tris[b + 1], _tris[b + 2]);
		var ab = new Vector3(_tris[b + 4], _tris[b + 5], _tris[b + 6]);
		var ac = new Vector3(_tris[b + 8], _tris[b + 9], _tris[b + 10]);
		Vector3 ap = p - a;
		float d1 = ab.Dot(ap), d2 = ac.Dot(ap);
		if (d1 <= 0f && d2 <= 0f)
			return ap.LengthSquared();
		Vector3 bp = ap - ab;
		float d3 = ab.Dot(bp), d4 = ac.Dot(bp);
		if (d3 >= 0f && d4 <= d3)
			return bp.LengthSquared();
		float vc = d1 * d4 - d3 * d2;
		if (vc <= 0f && d1 >= 0f && d3 <= 0f)
			return (ap - ab * (d1 / (d1 - d3))).LengthSquared();
		Vector3 cp = ap - ac;
		float d5 = ab.Dot(cp), d6 = ac.Dot(cp);
		if (d6 >= 0f && d5 <= d6)
			return cp.LengthSquared();
		float vb = d5 * d2 - d1 * d6;
		if (vb <= 0f && d2 >= 0f && d6 <= 0f)
			return (ap - ac * (d2 / (d2 - d6))).LengthSquared();
		float va = d3 * d6 - d5 * d4;
		if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f)
		{
			float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
			return (bp - (ac - ab) * w).LengthSquared();
		}
		float denom = 1f / (va + vb + vc);
		float vv = vb * denom, ww = vc * denom;
		return (ap - ab * vv - ac * ww).LengthSquared();
	}
}
