using Godot;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading.Tasks;

/// Bottom-level BVH of one mesh surface for core/rcgi_geometry.comp: built once at load in the mesh's local
/// space and shared by every MeshInstance3D that uses that surface.
public sealed class RCGIMeshBlas
{
	/// bytes: vec4 v0, vec4 e1, vec4 e2, vec4 uv, uvec4 n. Texture coordinates (RCGI.TracedTextures): uv = (uv0, uv1 - uv0),
	/// v0.w / e1.w = uv2 - uv0; uv.x = NaN without texture coordinates. Vertex normals (RCGI.SmoothTracedNormals):
	/// n.xyz = octahedral snorm16 x 2 per vertex, n.w = 1 (0 without normals).
	public const int TriangleStride = 80;
	public const int MaxTriangles = 1 << 24; // BVH leaves address 2^24 triangles of a surface
	/// AABB padding (m) so float error in the slab test never culls a grazing hit on a flat triangle.
	private const float Pad = 1e-4f;

	public int NodeBase; // first node in the shared node buffer (moves when RCGI compacts the buffers)
	public int TriBase; // first triangle in the shared triangle buffer (likewise)
	public int NodeCount;
	public int TriCount;
	/// Live traced pieces using this BVH (RCGI); at 0 its space can be reclaimed.
	public int Users;
	public Vector3 Lo, Hi; // mesh-space bounds
	public float Area; // mesh-space surface area (glowing meshes: RCGI.PackEmitters)
	/// Hash of the triangles (disk cache key; null without the cache): identifies the shape in cache keys.
	public string Key;
	/// Glowing meshes: compact boxes covering the triangles (EmitterParts), computed on first use.
	public (Vector3 Lo, Vector3 Hi, float Area)[] Parts;

	/// One surface triangle, oriented outward (cross(B - A, C - A) points out), with its vertex indices.
	private struct Tri
	{
		public Vector3 A, B, C;
		public int I0, I1, I2;
		public Vector2 UA, UB, UC; // texture coordinates (UV1); NaN without
		public Vector3 NA, NB, NC; // vertex normals (unit); NaN without

		/// The same triangle with the opposite winding (B and C swapped, with their indices, UVs and normals).
		public readonly Tri Flipped() => new()
		{
			A = A, B = C, C = B, I0 = I0, I1 = I2, I2 = I1, UA = UA, UB = UC, UC = UB, NA = NA, NB = NC, NC = NB,
		};

		/// Transformed by `xf` (normals by its inverse transpose), keeping indices and UVs.
		public readonly Tri Transformed(Transform3D xf)
		{
			Basis nb = xf.Basis.Inverse().Transposed();
			return this with
			{
				A = xf * A, B = xf * B, C = xf * C,
				NA = (nb * NA).Normalized(), NB = (nb * NB).Normalized(), NC = (nb * NC).Normalized(),
			};
		}
	}

	/// Appends the surface's BVH nodes and triangles (leaf order) to the shared buffers. Returns null
	/// (with a reason) when the surface can't be traced.
	/// A BVH build started on the main thread (StartRigid / StartSkinned: the mesh arrays are read there)
	/// and run on a background task. Append adds the result to the shared buffers (main thread, any number
	/// of times: a build that didn't fit is retried after reclaiming space).
	public sealed class Job
	{
		private readonly Task<(List<(int Piece, Prepared P)> Pieces, string Error)> _task;
		private readonly Task<DeformSource> _deform;

		internal Job(Task<(List<(int, Prepared)>, string)> task, Task<DeformSource> deform = null)
		{
			_task = task;
			_deform = deform;
		}

		internal static Job Failed(string error) => new(Task.FromResult((new List<(int, Prepared)>(), error)));

		public bool IsCompleted => _task.IsCompleted && (_deform?.IsCompleted ?? true);

		public void Wait()
		{
			_task.Wait();
			_deform?.Wait();
		}

		/// A skinned surface's whole-surface BVH for deforming (StartSkinned with deform), null if none.
		public DeformSource Deform => _deform != null && _deform.IsCompletedSuccessfully ? _deform.Result : null;

		/// Piece -> BVH (a rigid surface: piece 0). Empty if nothing could be built (error says why).
		public Dictionary<int, RCGIMeshBlas> Append(List<byte> nodeBuffer, List<byte> triBuffer, out string error)
		{
			var (pieces, err) = _task.Result;
			error = err;
			var result = new Dictionary<int, RCGIMeshBlas>();
			foreach (var (piece, p) in pieces)
			{
				if (p.Error != null)
				{
					error = p.Error;
					continue;
				}
				result[piece] = RCGIMeshBlas.Append(p, nodeBuffer, triBuffer);
			}
			if (result.Count == 0 && error == null)
				error = "no triangles";
			return result;
		}
	}

	/// A rigid surface's BVH: arrays read now (main thread), built on a background task.
	public static Job StartRigid(Mesh mesh, int surface)
	{
		if (!ReadArrays(mesh, surface, skinned: false, out SurfaceData data, out string error))
			return Job.Failed(error);
		return new Job(Task.Run(() =>
		{
			if (!Triangulate(data, out List<Tri> tris, out string err))
				return (new List<(int, Prepared)>(), err);
			Prepared p = Prepare(tris);
			return (new List<(int, Prepared)> { (0, p) }, p.Error);
		}));
	}

	/// Decides the rigid pieces of a skinned surface: given each skin bind's triangle bounds (mesh space),
	/// returns for each bind to keep the piece it belongs to and the mesh-space -> piece-space transform
	/// (that piece's bind pose). Binds left out are dropped. Runs on the build's background task.
	public delegate Dictionary<int, (int Piece, Transform3D Space)> PieceMapper(Dictionary<int, Aabb> bindBounds);

	/// Skinned surface, approximated as rigid pieces: each triangle goes to the skin bind with the most
	/// weight on its vertices, `mapPieces` groups binds into pieces (e.g. small bones into their parent),
	/// and each piece's triangles get their own BVH in the piece's space, so an instance placed at the
	/// piece bone's pose follows the animation. Arrays read now (main thread), the rest on a background task.
	/// keepEvery > 1: only every keepEvery-th pair of triangles (hair cards are quads), for RCGI.ReflectionHairReduction.
	/// pieceScale: each piece's triangles scaled about the piece's centre in its own space (y = along the
	/// bone) before its BVH is built, for RCGI.SkinnedTraceScale / SkinnedTraceLength.
	/// jointShare > 0: a triangle with at least this share of its weight on another bind also goes to a joint
	/// piece of the triangles with the same weights (JointInfo), moved as skinning moves them (joint regions
	/// bend with the joint instead of leaving gaps), for RCGI.SkinnedJointOverlap. Joint pieces have negative keys.
	/// deform: also a DeformSource (Job.Deform) of the same triangles, for reflections of the drawn shape.
	public static Job StartSkinned(Mesh mesh, int surface, PieceMapper mapPieces, int[] bindBones, Transform3D[] bindPoses,
		int keepEvery = 1, Vector3? pieceScale = null, float jointShare = 0f, bool deform = false)
	{
		if (!ReadArrays(mesh, surface, skinned: true, out SurfaceData data, out string error))
			return Job.Failed(error);
		Task<List<Tri>> triangulated = Task.Run(() =>
		{
			if (!Triangulate(data, out List<Tri> tris, out string err))
				throw new InvalidOperationException(err);
			if (keepEvery > 1)
			{
				var kept = new List<Tri>();
				for (int i = 0; i < tris.Count; i++)
					if ((i / 2) % keepEvery == 0)
						kept.Add(tris[i]);
				tris = kept;
			}
			return tris;
		});
		Task<(List<(int, Prepared)>, string)> pieces = triangulated.ContinueWith(t => t.IsCompletedSuccessfully
			? PrepareSkinned(data, t.Result, mapPieces, bindBones, bindPoses, pieceScale ?? Vector3.One, jointShare)
			: (new List<(int, Prepared)>(), t.Exception?.InnerException?.Message ?? "no triangles"));
		Task<DeformSource> deformed = deform
			? triangulated.ContinueWith(t =>
			{
				if (!t.IsCompletedSuccessfully)
					return null;
				try
				{
					return PrepareDeform(data, t.Result);
				}
				catch (Exception e)
				{
					GD.PushWarning($"GI: no deformed shape for reflections ({e.Message}); they show the bone pieces.");
					return null;
				}
			})
			: null;
		return new Job(pieces, deformed);
	}

	/// A skinned surface as one BVH over all its (kept) triangles in mesh space at the bind pose, with what
	/// the GPU needs to deform it each frame as skinning does (core/rcgi_deform.comp): the vertices with
	/// their 4 strongest skin binds, each triangle's vertex indices (leaf order), and the BVH's nodes
	/// grouped by depth, deepest first, for a bottom-up refit. Each instance gets its own copy
	/// (RCGI.AddDeformed): the copies in the shared buffers are rewritten every frame.
	public sealed class DeformSource
	{
		internal Prepared P;
		/// Per vertex 32 bytes: position xyz (float), normal (octahedral snorm16 x 2; 0 = none), 4 binds
		/// (uint16 x 4), 4 weights (unorm16 x 4, sum 1).
		public byte[] Verts;
		/// Per triangle in leaf order 16 bytes: its three vertex indices (outward winding), 0.
		public byte[] TriVerts;
		/// Node indices (relative to the BVH) by depth, deepest first: level l is Order[Levels[l] .. Levels[l + 1]).
		public int[] Order, Levels;
		/// Each skin bind's vertices' bounds (mesh space), for the deformed shape's bounds: every skinned
		/// vertex lies within the union of its binds' boxes moved by their skinning matrices.
		public Dictionary<int, Aabb> BindBounds;
		public int BindCount; // highest bind index + 1
		/// The same as arrays: each bind with vertices, its box's centre and half diagonal (a sphere around them).
		public int[] UsedBinds;
		public Vector3[] BindCenters;
		public float[] BindRadii;
		public int VertCount => Verts.Length / 32;
	}

	private static DeformSource PrepareDeform(SurfaceData data, List<Tri> tris)
	{
		int vertexCount = data.Verts.Length;
		int per = vertexCount > 0 && data.Bones != null ? data.Bones.Length / vertexCount : 0;
		if (per == 0 || data.Weights.Length != data.Bones.Length || tris.Count == 0 || tris.Count > MaxTriangles)
			return null;
		var order = new int[tris.Count];
		Prepared p = PrepareNow(tris, order);
		if (p.Error != null)
			return null;
		var d = new DeformSource { P = p, BindBounds = [] };

		d.TriVerts = new byte[tris.Count * 16];
		var used = new bool[vertexCount];
		for (int k = 0; k < tris.Count; k++)
		{
			Tri t = tris[order[k]];
			Span<byte> s = d.TriVerts.AsSpan(k * 16, 16);
			BinaryPrimitives.WriteInt32LittleEndian(s, t.I0);
			BinaryPrimitives.WriteInt32LittleEndian(s.Slice(4), t.I1);
			BinaryPrimitives.WriteInt32LittleEndian(s.Slice(8), t.I2);
			used[t.I0] = used[t.I1] = used[t.I2] = true;
		}

		Vector3[] normals = data.Normals != null && data.Normals.Length == vertexCount ? data.Normals : null;
		d.Verts = new byte[vertexCount * 32];
		Span<int> bind = stackalloc int[4];
		Span<float> weight = stackalloc float[4];
		for (int v = 0; v < vertexCount; v++)
		{
			// The 4 strongest binds, renormalized (8-weight meshes lose their weakest four).
			bind.Clear();
			weight.Clear();
			for (int k = 0; k < per; k++)
			{
				float w = data.Weights[v * per + k];
				if (!(w > 0f))
					continue;
				int slot = 0;
				for (int j = 1; j < 4; j++)
					if (weight[j] < weight[slot])
						slot = j;
				if (w > weight[slot])
				{
					weight[slot] = w;
					bind[slot] = data.Bones[v * per + k];
				}
			}
			float sum = weight[0] + weight[1] + weight[2] + weight[3];
			Span<byte> s = d.Verts.AsSpan(v * 32, 32);
			Vector3 pos = data.Verts[v];
			PutVec3(s, pos, 0f);
			Vector3 n = normals != null ? normals[v] : Vector3.Zero;
			BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(12), n.LengthSquared() > 1e-12f ? OctPack(n.Normalized()) : 0u);
			for (int j = 0; j < 4; j++)
			{
				float w = sum > 0f ? weight[j] / sum : 0f;
				int b = w > 0f ? Math.Clamp(bind[j], 0, 65535) : 0;
				BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(16 + 2 * j), (ushort)b);
				BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(24 + 2 * j), (ushort)Math.Round(w * 65535f));
				if (w <= 0f || !used[v])
					continue;
				d.BindBounds[b] = d.BindBounds.TryGetValue(b, out Aabb box) ? box.Expand(pos) : new Aabb(pos, Vector3.Zero);
				d.BindCount = Math.Max(d.BindCount, b + 1);
			}
		}

		d.UsedBinds = new int[d.BindBounds.Count];
		d.BindCenters = new Vector3[d.BindBounds.Count];
		d.BindRadii = new float[d.BindBounds.Count];
		int u = 0;
		foreach (var (b, box) in d.BindBounds)
		{
			d.UsedBinds[u] = b;
			d.BindCenters[u] = box.GetCenter();
			d.BindRadii[u++] = box.Size.Length() * 0.5f;
		}

		// Node depths (the first child of node i is i + 1, the second the first child's skip), grouped deepest first.
		ReadOnlySpan<byte> nodes = p.Nodes;
		int count = nodes.Length / RCGIBoxBvh.NodeStride;
		var depth = new int[count];
		int maxDepth = 0;
		for (int i = 0; i < count; i++)
		{
			if (BinaryPrimitives.ReadUInt32LittleEndian(nodes.Slice(i * RCGIBoxBvh.NodeStride + 28)) != 0)
				continue; // leaf
			int c1 = i + 1, c2 = (int)BinaryPrimitives.ReadUInt32LittleEndian(nodes.Slice(c1 * RCGIBoxBvh.NodeStride + 12));
			depth[c1] = depth[c2] = depth[i] + 1;
			maxDepth = Math.Max(maxDepth, depth[i] + 1);
		}
		d.Levels = new int[maxDepth + 2];
		var perLevel = new int[maxDepth + 1];
		foreach (int dep in depth)
			perLevel[maxDepth - dep]++;
		for (int l = 0; l <= maxDepth; l++)
			d.Levels[l + 1] = d.Levels[l] + perLevel[l];
		d.Order = new int[count];
		var fill = (int[])d.Levels.Clone();
		for (int i = 0; i < count; i++)
			d.Order[fill[maxDepth - depth[i]]++] = i;
		return d;
	}

	/// Appends one instance's copy of a deforming BVH to the shared buffers.
	public static RCGIMeshBlas AppendDeform(DeformSource d, List<byte> nodeBuffer, List<byte> triBuffer) => Append(d.P, nodeBuffer, triBuffer);

	private static (List<(int, Prepared)>, string) PrepareSkinned(SurfaceData data, List<Tri> tris, PieceMapper mapPieces, int[] bindBones,
		Transform3D[] bindPoses, Vector3 pieceScale, float jointShare)
	{
		var result = new List<(int, Prepared)>();
		int[] bones = data.Bones;
		float[] weights = data.Weights;
		int vertexCount = data.Verts.Length;
		int per = vertexCount > 0 ? bones.Length / vertexCount : 0; // 4 or 8 influences per vertex
		if (per == 0 || weights.Length != bones.Length)
			return (result, "unexpected bone weight layout");

		var byBind = new Dictionary<int, List<Tri>>();
		// Joint triangles (another bind with at least jointShare of the weight), grouped by their weights:
		// up to 3 binds, in quarters (JointQuant), as "bind:quarters|..." -> mesh-space triangles.
		const int JointQuant = 4;
		var byWeights = new Dictionary<string, (List<Tri> Tris, (int Bind, int Q)[] Weights)>();
		var top = new List<(int Bind, float W)>(3);
		// Per triangle: total weight per bind over its 3 vertices (at most 3 * per distinct binds; small
		// arrays instead of a dictionary - this runs for every triangle of the skeleton mesh).
		var scoreBind = new int[3 * per];
		var scoreWeight = new float[3 * per];
		foreach (Tri t in tris)
		{
			int n = 0;
			for (int vi = 0; vi < 3; vi++)
			{
				int v = vi == 0 ? t.I0 : vi == 1 ? t.I1 : t.I2;
				for (int k = 0; k < per; k++)
				{
					float w = weights[v * per + k];
					if (!(w > 0f))
						continue;
					int b = bones[v * per + k];
					int j = 0;
					while (j < n && scoreBind[j] != b)
						j++;
					if (j == n)
					{
						scoreBind[n] = b;
						scoreWeight[n++] = 0f;
					}
					scoreWeight[j] += w;
				}
			}
			int bind = -1;
			float best = 0f;
			for (int j = 0; j < n; j++)
				if (scoreWeight[j] > best || (scoreWeight[j] == best && scoreBind[j] < bind))
				{
					best = scoreWeight[j];
					bind = scoreBind[j];
				}
			if (bind < 0)
				continue; // unweighted triangle
			if (!byBind.TryGetValue(bind, out List<Tri> list))
				byBind[bind] = list = [];
			list.Add(t);
			if (jointShare > 0f)
			{
				float total = 0f;
				for (int j = 0; j < n; j++)
					total += scoreWeight[j];
				bool joint = false;
				for (int j = 0; j < n; j++)
					joint |= scoreBind[j] != bind && scoreWeight[j] >= jointShare * total;
				if (joint)
				{
					// The 3 heaviest binds that have a bone, renormalized, in quarters. The second one's share is
					// rounded both down and up (two groups): neighbouring triangles then always share one rounding,
					// so their copies there meet edge to edge (one rounding left cracks between groups at bent knees).
					top.Clear();
					for (int j = 0; j < n; j++)
					{
						int b = scoreBind[j];
						if (b < 0 || b >= bindBones.Length || b >= bindPoses.Length || bindBones[b] < 0)
							continue;
						top.Add((b, scoreWeight[j]));
					}
					top.Sort((x, y) => y.W.CompareTo(x.W));
					if (top.Count > 3)
						top.RemoveRange(3, top.Count - 3);
					float sum = 0f;
					foreach (var (_, w) in top)
						sum += w;
					if (top.Count >= 2 && sum > 0f)
					{
						float second = top[1].W / sum * JointQuant;
						int third = top.Count > 2 ? (int)Math.Round(top[2].W / sum * JointQuant) : 0;
						int lo = (int)Math.Floor(second), hi = (int)Math.Ceiling(second);
						for (int k = lo; k <= hi; k++)
						{
							int first = JointQuant - k - third;
							var q = new List<(int Bind, int Q)>(3);
							if (first > 0)
								q.Add((top[0].Bind, first));
							if (k > 0)
								q.Add((top[1].Bind, k));
							if (third > 0)
								q.Add((top[2].Bind, third));
							if (q.Count < 2 || first < 0)
								continue; // one bone: its main piece already has it
							q.Sort((x, y) => x.Bind.CompareTo(y.Bind));
							string key = string.Join("|", q.ConvertAll(e => $"{e.Bind}:{e.Q}"));
							if (!byWeights.TryGetValue(key, out var group))
								byWeights[key] = group = ([], q.ToArray());
							group.Tris.Add(t);
						}
					}
				}
			}
		}

		var bindBounds = new Dictionary<int, Aabb>();
		foreach (var (bind, list) in byBind)
		{
			var box = new Aabb(list[0].A, Vector3.Zero);
			foreach (Tri t in list)
				box = box.Expand(t.A).Expand(t.B).Expand(t.C);
			bindBounds[bind] = box;
		}
		Dictionary<int, (int Piece, Transform3D Space)> plan = mapPieces(bindBounds);
		var byPiece = new Dictionary<int, List<Tri>>();
		foreach (var (bind, list) in byBind)
		{
			if (!plan.TryGetValue(bind, out var target))
				continue;
			Transform3D bp = target.Space;
			bool mirrored = bp.Basis.Determinant() < 0f; // keeps cross(e1, e2) pointing out
			if (!byPiece.TryGetValue(target.Piece, out List<Tri> pieceTris))
				byPiece[target.Piece] = pieceTris = [];
			foreach (Tri t in list)
			{
				Tri moved = t.Transformed(bp);
				pieceTris.Add(mirrored ? moved.Flipped() : moved);
			}
		}
		// Joint triangles also into a joint piece per weight group, kept in mesh space and moved by the
		// weighted sum of their bones' skinning matrices - what skinning does to vertices with those weights,
		// so they sit where the drawn mesh is. (A rigid copy on either bone would stick out when the joint
		// bends far from the bind pose: a T-pose shoulder with the arm down.)
		var pieces = new List<(int Key, List<Tri> Tris, JointInfo Joint)>();
		foreach (var (piece, pieceTris) in byPiece)
			pieces.Add((piece, pieceTris, null));
		int jointKey = -1;
		foreach (var (_, group) in byWeights)
		{
			int total = 0;
			foreach (var (_, k) in group.Weights)
				total += k;
			var info = new JointInfo
			{
				Bones = new int[group.Weights.Length],
				Weights = new float[group.Weights.Length],
				Binds = new Transform3D[group.Weights.Length],
			};
			for (int i = 0; i < group.Weights.Length; i++)
			{
				int bind = group.Weights[i].Bind;
				info.Bones[i] = bindBones[bind];
				info.Weights[i] = group.Weights[i].Q / (float)total;
				info.Binds[i] = bindPoses[bind];
			}
			pieces.Add((jointKey--, group.Tris, info));
		}
		if (pieceScale != Vector3.One)
			foreach (var piece in pieces) // joint pieces are in mesh space (no bone axis): uniform part only
				ScalePiece(piece.Tris, piece.Joint == null ? pieceScale : new Vector3(pieceScale.X, pieceScale.X, pieceScale.X));
		// Each piece's BVH is independent: build them in parallel, appended in order later (the buffers
		// come out exactly as with a sequential build).
		var prepared = new Prepared[pieces.Count];
		Parallel.For(0, pieces.Count, i => prepared[i] = Prepare(pieces[i].Tris));
		for (int i = 0; i < pieces.Count; i++)
		{
			prepared[i].Joint = pieces[i].Joint;
			result.Add((pieces[i].Key, prepared[i]));
		}
		return (result, pieces.Count == 0 ? "no weighted triangles" : null);
	}

	/// Scales a piece's triangles about the centre of their bounds (positive scale: winding unchanged).
	private static void ScalePiece(List<Tri> tris, Vector3 scale)
	{
		if (tris.Count == 0)
			return;
		var box = new Aabb(tris[0].A, Vector3.Zero);
		foreach (Tri t in tris)
			box = box.Expand(t.A).Expand(t.B).Expand(t.C);
		Vector3 c = box.GetCenter();
		for (int i = 0; i < tris.Count; i++)
		{
			Tri t = tris[i];
			t.A = c + (t.A - c) * scale;
			t.B = c + (t.B - c) * scale;
			t.C = c + (t.C - c) * scale;
			t.NA = (t.NA / scale).Normalized(); // inverse transpose of the scale
			t.NB = (t.NB / scale).Normalized();
			t.NC = (t.NC / scale).Normalized();
			tris[i] = t;
		}
	}

	/// A surface's arrays, copied out of the engine (main thread) for a build on any thread.
	private sealed class SurfaceData
	{
		public Vector3[] Verts, Normals;
		public Vector2[] Uvs; // null without texture coordinates
		public int[] Indices, Bones;
		public float[] Weights;
	}

	private static bool ReadArrays(Mesh mesh, int surface, bool skinned, out SurfaceData data, out string error)
	{
		error = null;
		data = null;
		// Only ArrayMesh can hold other primitive types; PrimitiveMeshes (sphere, cylinder, ...) are triangles.
		if (mesh is ArrayMesh am && am.SurfaceGetPrimitiveType(surface) != Mesh.PrimitiveType.Triangles)
		{
			error = "not a triangle surface";
			return false;
		}
		Godot.Collections.Array arrays = mesh.SurfaceGetArrays(surface);
		data = new SurfaceData { Verts = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array() };
		Variant normalsVar = arrays[(int)Mesh.ArrayType.Normal];
		data.Normals = normalsVar.VariantType == Variant.Type.Nil ? null : normalsVar.AsVector3Array();
		Variant uvVar = arrays[(int)Mesh.ArrayType.TexUV];
		data.Uvs = uvVar.VariantType == Variant.Type.Nil ? null : uvVar.AsVector2Array();
		if (data.Uvs != null && data.Uvs.Length != data.Verts.Length)
			data.Uvs = null;
		Variant indexVar = arrays[(int)Mesh.ArrayType.Index];
		data.Indices = indexVar.VariantType == Variant.Type.Nil ? [] : indexVar.AsInt32Array();
		if (skinned)
		{
			Variant bonesVar = arrays[(int)Mesh.ArrayType.Bones], weightsVar = arrays[(int)Mesh.ArrayType.Weights];
			if (bonesVar.VariantType == Variant.Type.Nil || weightsVar.VariantType == Variant.Type.Nil)
			{
				error = "no bone weights";
				return false;
			}
			data.Bones = bonesVar.AsInt32Array();
			data.Weights = weightsVar.AsFloat32Array();
		}
		return true;
	}

	private static bool Triangulate(SurfaceData data, out List<Tri> tris, out string error)
	{
		error = null;
		Vector3[] verts = data.Verts, normals = data.Normals;
		if (normals != null && normals.Length != verts.Length)
			normals = null;
		int[] indices = data.Indices;
		int triCount = (indices.Length > 0 ? indices.Length : verts.Length) / 3;

		// Triangles oriented outward: cross(e1, e2) agrees with the vertex normals. Without normals use
		// Godot's winding (clockwise front faces, so the right-hand cross product points inward).
		tris = new List<Tri>(triCount);
		var noUv = new Vector2(float.NaN, float.NaN);
		var noN = new Vector3(float.NaN, float.NaN, float.NaN);
		for (int t = 0; t < triCount; t++)
		{
			int i0 = indices.Length > 0 ? indices[3 * t] : 3 * t;
			int i1 = indices.Length > 0 ? indices[3 * t + 1] : 3 * t + 1;
			int i2 = indices.Length > 0 ? indices[3 * t + 2] : 3 * t + 2;
			Vector3 a = verts[i0], b = verts[i1], c = verts[i2];
			Vector3 n = (b - a).Cross(c - a);
			if (n.LengthSquared() < 1e-20f)
				continue; // degenerate
			bool flip = normals != null ? n.Dot(normals[i0] + normals[i1] + normals[i2]) < 0f : true;
			var tri = new Tri { A = a, B = b, C = c, I0 = i0, I1 = i1, I2 = i2, UA = noUv, UB = noUv, UC = noUv, NA = noN, NB = noN, NC = noN };
			if (normals != null)
			{
				tri.NA = normals[i0].Normalized();
				tri.NB = normals[i1].Normalized();
				tri.NC = normals[i2].Normalized();
			}
			if (data.Uvs != null)
			{
				tri.UA = data.Uvs[i0];
				tri.UB = data.Uvs[i1];
				tri.UC = data.Uvs[i2];
			}
			tris.Add(flip ? tri.Flipped() : tri);
		}
		if (tris.Count == 0)
		{
			error = "no triangles";
			return false;
		}
		return true;
	}

	/// One surface's BVH and triangle data, built without touching the shared buffers (thread-safe).
	internal sealed class Prepared
	{
		public byte[] Nodes, Tris;
		public int Count;
		public string Key;
		public Vector3 Lo, Hi;
		public string Error;
		public JointInfo Joint;
	}

	/// A skinned joint piece (StartSkinned's jointShare): triangles in mesh space with the same skin weights,
	/// placed as skinning places them: node x sum(Weights[i] x pose(Bones[i]) x Binds[i]).
	public sealed class JointInfo
	{
		public int[] Bones;
		public float[] Weights; // sum 1
		public Transform3D[] Binds; // bind poses (mesh -> bone space)
	}

	/// Skinned joint piece (StartSkinned), else null.
	public JointInfo Joint;

	/// Prepare with the disk cache (RCGIDiskCache): the BVH depends only on the triangles.
	private static Prepared Prepare(List<Tri> tris)
	{
		if (tris.Count > MaxTriangles || tris.Count == 0 || !RCGIDiskCache.Enabled)
			return PrepareNow(tris);
		string key;
		using (var kb = new RCGIDiskCache.KeyBuilder("blas3"))
			key = kb.Add(System.Runtime.InteropServices.MemoryMarshal.AsBytes(
				System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tris))).Finish();
		byte[] cached = RCGIDiskCache.Load("blas3", key);
		if (cached != null && cached.Length >= 36)
		{
			Prepared fromCache = null;
			ReadOnlySpan<byte> c = cached;
			int count = BinaryPrimitives.ReadInt32LittleEndian(c);
			int nodeBytes = BinaryPrimitives.ReadInt32LittleEndian(c.Slice(4));
			int triBytes = count * TriangleStride;
			if (count == tris.Count && 32 + nodeBytes + triBytes == cached.Length)
				fromCache = new Prepared
				{
					Key = key,
					Count = count,
					Lo = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(c.Slice(8)), BinaryPrimitives.ReadSingleLittleEndian(c.Slice(12)),
						BinaryPrimitives.ReadSingleLittleEndian(c.Slice(16))),
					Hi = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(c.Slice(20)), BinaryPrimitives.ReadSingleLittleEndian(c.Slice(24)),
						BinaryPrimitives.ReadSingleLittleEndian(c.Slice(28))),
					Nodes = c.Slice(32, nodeBytes).ToArray(),
					Tris = c.Slice(32 + nodeBytes, triBytes).ToArray(),
				};
			if (fromCache != null)
				return fromCache;
		}
		Prepared p = PrepareNow(tris);
		p.Key = key;
		if (p.Error == null)
		{
			var data = new byte[32 + p.Nodes.Length + p.Tris.Length];
			Span<byte> d = data;
			BinaryPrimitives.WriteInt32LittleEndian(d, p.Count);
			BinaryPrimitives.WriteInt32LittleEndian(d.Slice(4), p.Nodes.Length);
			for (int k = 0; k < 3; k++)
			{
				BinaryPrimitives.WriteSingleLittleEndian(d.Slice(8 + 4 * k), p.Lo[k]);
				BinaryPrimitives.WriteSingleLittleEndian(d.Slice(20 + 4 * k), p.Hi[k]);
			}
			p.Nodes.CopyTo(d.Slice(32));
			p.Tris.CopyTo(d.Slice(32 + p.Nodes.Length));
			RCGIDiskCache.Save("blas3", key, data);
		}
		return p;
	}

	/// orderOut (tris.Count long, or null): the triangle index of each leaf-order slot.
	private static Prepared PrepareNow(List<Tri> tris, int[] orderOut = null)
	{
		int count = tris.Count;
		if (count > MaxTriangles)
			return new Prepared { Error = $"{count} triangles (max {MaxTriangles})" };
		var lo = new Vector3[count];
		var hi = new Vector3[count];
		var pad = new Vector3(Pad, Pad, Pad);
		Vector3 mlo = tris[0].A, mhi = tris[0].A;
		for (int t = 0; t < count; t++)
		{
			Vector3 a = tris[t].A, b = a + (tris[t].B - a), c = a + (tris[t].C - a);
			lo[t] = a.Min(b).Min(c) - pad;
			hi[t] = a.Max(b).Max(c) + pad;
			mlo = mlo.Min(lo[t]);
			mhi = mhi.Max(hi[t]);
		}
		int[] order = orderOut ?? new int[count];
		byte[] nodes = RCGIBoxBvh.Build(lo, hi, order);
		var tri = new byte[count * TriangleStride];
		Span<byte> all = tri;
		for (int k = 0; k < count; k++)
		{
			Tri t = tris[order[k]];
			Span<byte> s = all.Slice(k * TriangleStride, TriangleStride);
			Vector2 d1 = t.UB - t.UA, d2 = t.UC - t.UA;
			PutVec3(s, t.A, d2.X);
			PutVec3(s.Slice(16), t.B - t.A, d2.Y);
			PutVec3(s.Slice(32), t.C - t.A, 0f);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(48), t.UA.X); // NaN: no texture coordinates
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(52), t.UA.Y);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(56), d1.X);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(60), d1.Y);
			bool hasNormals = t.NA.IsFinite() && t.NB.IsFinite() && t.NC.IsFinite();
			BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(64), hasNormals ? OctPack(t.NA) : 0u);
			BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(68), hasNormals ? OctPack(t.NB) : 0u);
			BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(72), hasNormals ? OctPack(t.NC) : 0u);
			BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(76), hasNormals ? 1u : 0u);
		}
		return new Prepared { Nodes = nodes, Tris = tri, Count = count, Lo = mlo, Hi = mhi };
	}

	private static RCGIMeshBlas Append(Prepared p, List<byte> nodeBuffer, List<byte> triBuffer)
	{
		var blas = new RCGIMeshBlas
		{
			NodeBase = nodeBuffer.Count / RCGIBoxBvh.NodeStride,
			TriBase = triBuffer.Count / TriangleStride,
			NodeCount = p.Nodes.Length / RCGIBoxBvh.NodeStride,
			TriCount = p.Count,
			Lo = p.Lo,
			Hi = p.Hi,
		};
		nodeBuffer.AddRange(p.Nodes);
		triBuffer.AddRange(p.Tris);
		ReadOnlySpan<byte> t = p.Tris;
		double area = 0;
		for (int k = 0; k < p.Count; k++)
		{
			ReadOnlySpan<byte> s = t.Slice(k * TriangleStride, TriangleStride);
			var e1 = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(s.Slice(16)), BinaryPrimitives.ReadSingleLittleEndian(s.Slice(20)),
				BinaryPrimitives.ReadSingleLittleEndian(s.Slice(24)));
			var e2 = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(s.Slice(32)), BinaryPrimitives.ReadSingleLittleEndian(s.Slice(36)),
				BinaryPrimitives.ReadSingleLittleEndian(s.Slice(40)));
			area += 0.5 * e1.Cross(e2).Length();
		}
		blas.Area = (float)area;
		blas.Key = p.Key;
		blas.Joint = p.Joint;
		return blas;
	}

	/// Unit vector -> octahedral encoding, two snorm16 (GLSL unpackSnorm2x16; rcgi_geometry tri_normal).
	private static uint OctPack(Vector3 n)
	{
		n /= Math.Abs(n.X) + Math.Abs(n.Y) + Math.Abs(n.Z);
		float x = n.X, y = n.Y;
		if (n.Z < 0f)
		{
			x = (1f - Math.Abs(n.Y)) * (n.X >= 0f ? 1f : -1f);
			y = (1f - Math.Abs(n.X)) * (n.Y >= 0f ? 1f : -1f);
		}
		static uint Snorm(float v) => (ushort)(short)Math.Round(Math.Clamp(v, -1f, 1f) * 32767f);
		return Snorm(x) | (Snorm(y) << 16);
	}

	private static void PutVec3(Span<byte> s, Vector3 v, float w)
	{
		BinaryPrimitives.WriteSingleLittleEndian(s, v.X);
		BinaryPrimitives.WriteSingleLittleEndian(s.Slice(4), v.Y);
		BinaryPrimitives.WriteSingleLittleEndian(s.Slice(8), v.Z);
		BinaryPrimitives.WriteSingleLittleEndian(s.Slice(12), w);
	}

	/// Glowing meshes as area lights (RCGI.PackEmitters): boxes that hug the triangles. A box is split
	/// at the median along its longest side while it is elongated (longest > 2x the middle side) or mostly
	/// empty (its triangles' area under 40% of half its surface), up to 16 parts: a long or bent glowing
	/// mesh then lights from where it is instead of from one box around all of it. `tris` = the shared
	/// triangle buffer this BVH's TriBase refers to.
	public (Vector3 Lo, Vector3 Hi, float Area)[] EmitterParts(byte[] tris)
	{
		if (Parts != null)
			return Parts;
		var items = new List<(Vector3 C, Vector3 Lo, Vector3 Hi, float A)>(TriCount);
		ReadOnlySpan<byte> all = tris;
		for (int k = 0; k < TriCount && (TriBase + k + 1) * TriangleStride <= all.Length; k++)
		{
			ReadOnlySpan<byte> s = all.Slice((TriBase + k) * TriangleStride, TriangleStride);
			Vector3 a = Read3(s), e1 = Read3(s.Slice(16)), e2 = Read3(s.Slice(32));
			Vector3 b = a + e1, c = a + e2;
			items.Add(((a + b + c) / 3f, a.Min(b).Min(c), a.Max(b).Max(c), 0.5f * e1.Cross(e2).Length()));
		}
		var parts = new List<(Vector3, Vector3, float)>();
		void Split(List<(Vector3 C, Vector3 Lo, Vector3 Hi, float A)> list, int depth)
		{
			Vector3 lo = Vector3.Inf, hi = -Vector3.Inf;
			float area = 0f;
			foreach (var t in list)
			{
				lo = lo.Min(t.Lo);
				hi = hi.Max(t.Hi);
				area += t.A;
			}
			Vector3 size = (hi - lo).Max(new Vector3(1e-4f, 1e-4f, 1e-4f));
			float[] sorted = [size.X, size.Y, size.Z];
			Array.Sort(sorted);
			float halfSurface = size.X * size.Y + size.Y * size.Z + size.Z * size.X;
			bool split = depth < 4 && list.Count > 1 && (sorted[2] > 2f * sorted[1] || area < 0.4f * halfSurface);
			if (!split)
			{
				parts.Add((lo, hi, area));
				return;
			}
			int axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
			list.Sort((p, q) => p.C[axis].CompareTo(q.C[axis]));
			int mid = list.Count / 2;
			Split(list.GetRange(0, mid), depth + 1);
			Split(list.GetRange(mid, list.Count - mid), depth + 1);
		}
		if (items.Count > 0)
			Split(items, 0);
		else
			parts.Add((Lo, Hi, Area));
		return Parts = parts.ToArray();
	}

	private static Vector3 Read3(ReadOnlySpan<byte> s) => new(BinaryPrimitives.ReadSingleLittleEndian(s),
		BinaryPrimitives.ReadSingleLittleEndian(s.Slice(4)), BinaryPrimitives.ReadSingleLittleEndian(s.Slice(8)));
}
