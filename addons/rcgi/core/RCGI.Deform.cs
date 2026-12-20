using Godot;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;

/// Deformed skeleton meshes for reflections. The GI traces a skinned surface as rigid bone pieces (cheap
/// to move, close enough for probes), but in a mirror their gaps and kinks at the joints show. So each
/// skinned surface also gets one BVH over all its triangles (RCGIMeshBlas.DeformSource), a copy per
/// instance, which the GI managers deform every frame on the GPU (RCGIManager.Deform.cs,
/// rcgi_deform.comp) to the pose the engine draws. Only reflection rays see it (MESH_REFLECT_ONLY), and
/// they skip the rigid pieces it stands for (MESH_NO_REFLECT). Hair cards get the same, instead of pieces.
public partial class RCGI : ISerializationListener
{
	/// A deformed instance's skinning setup and its place in the packed data.
	public sealed class DeformInfo
	{
		public RCGIMeshBlas.DeformSource Src;
		public Skeleton3D Skeleton;
		public Skin Skin; // null: the skeleton's rest binds (surfaces with the same skeleton and skin share matrices)
		public int[] BindBones; // skin bind -> skeleton bone (-1: none)
		public Transform3D[] BindPoses;
		/// World bounds as last given to the top-level BVH: a little bigger than the shape, so they only
		/// change (BoundsGen) when it moves out of them.
		public Aabb Published;
		public bool HasPublished;
		public int BoundsGen;
		public int VertBase, TriBase, RefitBase, LevelCount; // in DeformStatic (AssembleDeformStatic)
	}

	/// The deformed instances' vertices, triangle vertex indices and refit orders (rcgi_deform.comp bindings 2-4).
	public sealed class DeformStaticData
	{
		public byte[] Verts, Tris, Refit;
	}

	/// This frame's deform jobs (one per visible deformed instance) and skinning matrices (bindings 5, 6).
	public sealed class DeformFrameData
	{
		public byte[] Jobs, Bones;
		public int Count, MaxTris;
	}

	private const int DeformJobStride = 32;
	private readonly Dictionary<object, RCGIMeshBlas.DeformSource> _deformTemplates = [];
	private readonly HashSet<RCGIMeshBlas> _deformBlas = []; // per-instance copies (ReclaimUnused)
	private bool _deformStaticDirty;
	private int _deformStaticVersion;
	private DeformStaticData _deformStatic;
	private DeformFrameData _deformFrame;
	private int[] _deformSeenGen = [];
	private readonly Dictionary<(Skeleton3D, Skin), DeformSkin> _deformSkins = []; // this frame's (UpdateDeformFrame)
	private float[] _deformBones = new float[12];

	/// Read by the GI managers' frames (captured with the frame's snapshot).
	public int DeformStaticVersion => _deformStaticVersion;
	public DeformStaticData DeformStatic => _deformStatic;
	public DeformFrameData DeformFrame => _deformFrame;

	/// After a skinned surface's pieces were added (main thread): its deformed instance, if its build made
	/// one. Then the pieces leave reflections to it (hair cards, seen only by reflections, go altogether).
	private void AddDeformed(object key, MeshInstance3D mi, int surface, Skeleton3D skeleton, Skin skin, int[] bindBones,
		Transform3D[] bindPoses, MeshSource like, bool reflectOnly)
	{
		if (!_deformTemplates.TryGetValue(key, out RCGIMeshBlas.DeformSource src) || src == null)
			return;
		RCGIMeshBlas blas = null;
		List<RCGIMeshBlas> fitted = BuildWithinCapacity(() =>
		{
			blas = RCGIMeshBlas.AppendDeform(src, _blasNodeList, _triangleList);
			return ([blas], null);
		}, $"{mi.Name} surface {surface} (deformed, for reflections)", out _);
		if (fitted == null)
			return;
		_deformBlas.Add(blas);
		MeshSource source = like with
		{
			Blas = blas,
			Bone = -1,
			ReflectOnly = true,
			NoReflect = false,
			Deform = new DeformInfo { Src = src, Skeleton = skeleton, Skin = skin, BindBones = bindBones, BindPoses = bindPoses },
		};
		if (!AddMeshPiece(source))
			return;
		_deformStaticDirty = true;
		for (int i = 0; i < _meshes.Count; i++)
		{
			MeshSource m = _meshes[i];
			if (!m.Alive || m.Node != mi || m.Surface != surface || m.Deform != null)
				continue;
			if (reflectOnly)
			{
				_meshes[i] = m with { Alive = false };
				_freeMeshes.Push(i);
				m.Blas.Users--;
			}
			else
				_meshes[i] = m with { NoReflect = true };
		}
	}

	/// Main thread, in RefreshMeshTransforms: the skinning matrices of each skin in use (shared by its
	/// surfaces), each visible deformed instance's bounds, and the packed data the GI managers deform with
	/// this frame.
	private void UpdateDeformFrame()
	{
		if (_deformStaticDirty)
		{
			_deformStaticDirty = false;
			AssembleDeformStatic();
		}
		if (_deformSeenGen.Length < _meshes.Count)
			Array.Resize(ref _deformSeenGen, _meshes.Count);
		if (!Reflections)
		{
			_deformFrame = null;
			return;
		}
		var jobs = new List<byte>();
		int boneUsed = 0, count = 0, maxTris = 0;
		Span<byte> job = stackalloc byte[DeformJobStride];
		_deformSkins.Clear();
		for (int i = 0; i < _meshes.Count; i++)
		{
			MeshSource m = _meshes[i];
			DeformInfo d = m.Deform;
			if (d == null || !m.Alive || !IsInstanceValid(m.Node) || !IsInstanceValid(d.Skeleton) || !m.Node.IsVisibleInTree())
				continue;
			RCGIMeshBlas.DeformSource src = d.Src;
			// The skin's matrices (pose(bone) x bind pose) at a place of their own in the bone buffer, each
			// computed once per frame for all surfaces with this skeleton and skin, when one needs it.
			var skinKey = (d.Skeleton, d.Skin);
			if (!_deformSkins.TryGetValue(skinKey, out DeformSkin skin))
			{
				int n = d.BindPoses.Length;
				skin = new DeformSkin { Base = boneUsed, Matrices = new Transform3D[n], Scale = new float[n], Have = new bool[n] };
				boneUsed += n;
				if (_deformBones.Length < boneUsed * 12)
					Array.Resize(ref _deformBones, Math.Max(boneUsed * 12, _deformBones.Length * 2));
				_deformSkins[skinKey] = skin;
			}
			int boneCount = d.Skeleton.GetBoneCount();
			Vector3 lo = new(float.MaxValue, float.MaxValue, float.MaxValue), hi = -lo;
			int[] used = src.UsedBinds;
			for (int k = 0; k < used.Length; k++)
			{
				int b = used[k];
				if (b >= skin.Have.Length)
					continue; // a bind the skin doesn't have: its vertices stay put (zero matrix)
				if (!skin.Have[b])
				{
					int bone = d.BindBones[b];
					Transform3D s = bone >= 0 && bone < boneCount ? BonePose(d.Skeleton, bone) * d.BindPoses[b] : Transform3D.Identity;
					skin.Matrices[b] = s;
					skin.Have[b] = true;
					Basis x = s.Basis;
					skin.Scale[b] = Mathf.Sqrt(Mathf.Max(x.Column0.LengthSquared(), Mathf.Max(x.Column1.LengthSquared(), x.Column2.LengthSquared())));
					float[] o = _deformBones;
					int at = (skin.Base + b) * 12;
					o[at] = x.Column0.X; o[at + 1] = x.Column1.X; o[at + 2] = x.Column2.X; o[at + 3] = s.Origin.X;
					o[at + 4] = x.Column0.Y; o[at + 5] = x.Column1.Y; o[at + 6] = x.Column2.Y; o[at + 7] = s.Origin.Y;
					o[at + 8] = x.Column0.Z; o[at + 9] = x.Column1.Z; o[at + 10] = x.Column2.Z; o[at + 11] = s.Origin.Z;
				}
				// The bind's vertices lie in a sphere around their box's centre, moved by the matrix.
				Vector3 c = skin.Matrices[b] * src.BindCenters[k];
				float r = src.BindRadii[k] * skin.Scale[b];
				lo = lo.Min(c - new Vector3(r, r, r));
				hi = hi.Max(c + new Vector3(r, r, r));
			}
			// World bounds with a margin (10 cm, more for big surfaces) for the swing of an animation in place,
			// so the top-level BVH rarely needs a refit: small surfaces (eyes, teeth) move far for their size.
			if (lo.X <= hi.X && _meshXf[i] * new Aabb(lo, hi - lo) is Aabb t && (!d.HasPublished || !d.Published.Encloses(t)))
			{
				Vector3 size = t.Size;
				d.Published = t.Grow(Mathf.Max(0.1f, 0.1f * Mathf.Max(size.X, Mathf.Max(size.Y, size.Z))));
				d.HasPublished = true;
				d.BoundsGen++;
			}
			BinaryPrimitives.WriteInt32LittleEndian(job, m.Blas.TriBase);
			BinaryPrimitives.WriteInt32LittleEndian(job.Slice(4), m.Blas.TriCount);
			BinaryPrimitives.WriteInt32LittleEndian(job.Slice(8), d.TriBase);
			BinaryPrimitives.WriteInt32LittleEndian(job.Slice(12), d.VertBase);
			BinaryPrimitives.WriteInt32LittleEndian(job.Slice(16), skin.Base);
			BinaryPrimitives.WriteInt32LittleEndian(job.Slice(20), m.Blas.NodeBase);
			BinaryPrimitives.WriteInt32LittleEndian(job.Slice(24), d.RefitBase);
			BinaryPrimitives.WriteInt32LittleEndian(job.Slice(28), d.LevelCount);
			jobs.AddRange(job);
			count++;
			maxTris = Math.Max(maxTris, m.Blas.TriCount);
		}
		if (count == 0)
		{
			_deformFrame = null;
			return;
		}
		var boneBytes = new byte[boneUsed * 48];
		Buffer.BlockCopy(_deformBones, 0, boneBytes, 0, boneBytes.Length);
		_deformFrame = new DeformFrameData { Jobs = jobs.ToArray(), Bones = boneBytes, Count = count, MaxTris = maxTris };
	}

	/// Bone poses as the engine skins with them, per skeleton. SkeletonModifier3Ds (IK, look-at, code turning
	/// a head) change the poses only while the skeleton updates: the engine puts the animated poses back
	/// afterwards, so reading them later in the frame misses the modifiers. They are read in the skeleton's
	/// skeleton_updated signal instead, where the modified poses are still in place.
	private readonly Dictionary<Skeleton3D, RCGISkeletonPoses> _skeletonPoses = [];

	/// Disconnects this node's skeleton_updated hooks (leaving the tree, before a C# reload).
	private void UnhookSkeletons()
	{
		foreach ((Skeleton3D sk, RCGISkeletonPoses p) in _skeletonPoses)
			if (IsInstanceValid(sk) && sk.IsConnected(Skeleton3D.SignalName.SkeletonUpdated, p.Hook))
				sk.Disconnect(Skeleton3D.SignalName.SkeletonUpdated, p.Hook);
		_skeletonPoses.Clear();
		_posesSkeleton = null;
		_posesLast = null;
	}

	/// The editor reloads C#: the hooks go now, while they are valid (BonePose connects new ones after).
	public void OnBeforeSerialize() => UnhookSkeletons();

	public void OnAfterDeserialize() { }

	/// Bone `bone` of `skeleton`'s global pose (skeleton space) as drawn, modifiers included. Main thread.
	private Transform3D BonePose(Skeleton3D skeleton, int bone)
	{
		Transform3D[] poses = SkeletonPoses(skeleton);
		return poses != null && bone < poses.Length ? poses[bone] : skeleton.GetBoneGlobalPose(bone);
	}

	private Skeleton3D _posesSkeleton;
	private RCGISkeletonPoses _posesLast;

	/// All of `skeleton`'s global bone poses as last drawn, or null before its first update (then read the
	/// skeleton directly). Main thread.
	private Transform3D[] SkeletonPoses(Skeleton3D skeleton)
	{
		if (skeleton == _posesSkeleton && _posesLast != null)
			return _posesLast.Fresh ? _posesLast.Poses : null;
		if (!_skeletonPoses.TryGetValue(skeleton, out RCGISkeletonPoses p))
		{
			if (_skeletonPoses.Count > 0 && _skeletonPoses.Count % 32 == 0) // drop freed skeletons now and then
				foreach (Skeleton3D gone in new List<Skeleton3D>(_skeletonPoses.Keys))
					if (!IsInstanceValid(gone))
						_skeletonPoses.Remove(gone); // its connection went with it
			p = new RCGISkeletonPoses { Skeleton = skeleton };
			_skeletonPoses[skeleton] = p;
			skeleton.Connect(Skeleton3D.SignalName.SkeletonUpdated, p.Hook);
		}
		_posesSkeleton = skeleton;
		_posesLast = p;
		return p.Fresh ? p.Poses : null;
	}

	/// One skin's matrices this frame (UpdateDeformFrame).
	private sealed class DeformSkin
	{
		public int Base; // first matrix in the bone buffer
		public Transform3D[] Matrices;
		public float[] Scale; // largest axis scale of each matrix (bounds)
		public bool[] Have;
	}

	/// The live deformed instances' vertices, triangles and refit orders, one after another.
	private void AssembleDeformStatic()
	{
		var verts = new List<byte>();
		var tris = new List<byte>();
		var refit = new List<int>();
		foreach (MeshSource m in _meshes)
		{
			if (!m.Alive || m.Deform is not DeformInfo d)
				continue;
			RCGIMeshBlas.DeformSource src = d.Src;
			d.VertBase = verts.Count / 32;
			d.TriBase = tris.Count / 16;
			d.RefitBase = refit.Count;
			d.LevelCount = src.Levels.Length - 1;
			verts.AddRange(src.Verts);
			tris.AddRange(src.TriVerts);
			// Level starts (absolute indices into this array), then the node order.
			int order = refit.Count + src.Levels.Length;
			foreach (int start in src.Levels)
				refit.Add(order + start);
			refit.AddRange(src.Order);
		}
		var refitBytes = new byte[refit.Count * 4];
		Buffer.BlockCopy(refit.ToArray(), 0, refitBytes, 0, refitBytes.Length);
		_deformStatic = new DeformStaticData { Verts = verts.ToArray(), Tris = tris.ToArray(), Refit = refitBytes };
		_deformStaticVersion++;
	}

	/// RefreshGeometry: whether deformed instance m's bounds changed since the top-level BVH last saw them.
	private bool DeformBoundsChanged(int m)
	{
		DeformInfo d = _meshes[m].Deform;
		if (d == null || m >= _deformSeenGen.Length || _deformSeenGen[m] == d.BoundsGen)
			return false;
		_deformSeenGen[m] = d.BoundsGen;
		return true;
	}
}
