using Godot;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;

/// Raytraced audio (Audio group): what the traced scene does to sound. RCGIManager.RTA traces it, RCGIRTA
/// looks after the sounds.
public partial class RCGI
{
	public const int SoundPrimStride = 16; // rcgi_rta.comp SoundPrims
	private const uint SoundSmall = 0x80000000u;
	/// Sound bends around small things: fixed objects shorter than this don't count, metres (a switch), and loose
	/// ones (rigid bodies) whose middle dimension of height, width and depth is below the second (a plank, a bottle).
	private const float SoundLeastSize = 0.3f, SoundLeastLooseSize = 0.35f;
	/// Up to this long, a sound inside an object's box is taken to belong to it (a lamp, a speaker).
	private const float SoundSmallSize = 2.5f;

	/// The scene that traces sound: the game's RCGI (one at a time; the editor preview never).
	public static RCGI SoundScene { get; private set; }

	/// Sound can be traced, now or once the GI has started: it has a GPU to run on and volumes to start with.
	public bool SoundPossible => RaytracedAudio && IsInstanceValid(Rc) && !Rc.Failed && _hasGpu;
	private bool _hasGpu;

	private void StartSound()
	{
		if (Engine.IsEditorHint() || _isPreview)
			return;
		_hasGpu = RenderingServer.GetRenderingDevice() != null;
		SoundScene = this;
		if (SoundPossible)
			RCGIRTA.Of(this); // with the level, not with the first sound (its echo buses take a moment)
	}

	private void StopSound()
	{
		if (SoundScene == this)
			SoundScene = null;
	}

	// ---------------------------------------------------------------- primitives

	private struct SoundSlot
	{
		public MeshInstance3D Node;
		public Material Material;
		public bool Alive; // and not hidden: sound passes a hidden mesh (a broken pane, a door taken away)
	}

	private bool _soundPrimsDirty = true;

	/// What the sound is traced through, by versions: what blocks it moved, came or went (RefreshGeometry; characters
	/// and colours don't count), a terrain changed, or what a primitive does to sound (PackSoundPrims). An answer
	/// traced through the same version from the same places is what tracing again would find (RCGIRTA).
	public readonly record struct SoundVersion(int Geometry, int Terrain, int Heights, int Prims);

	private volatile int _soundGeometryVersion;
	/// Something that keeps moving (a door) counts as a change this often at most (s): each one has every sound
	/// and the listener's kept paths traced anew, ~5 ms of GPU a run, and the answers are eased into anyway.
	private const double SoundMoveEvery = 0.1;
	private bool _soundMovePending;
	private long _soundMoveTicks;

	/// RefreshGeometry: moved = something that blocks sound did since the last call; at once = it came or went.
	private void SoundGeometryChanged(bool moved, bool atOnce, long now)
	{
		_soundMovePending |= moved;
		if (!_soundMovePending || (!atOnce && now - _soundMoveTicks < SoundMoveEvery * System.Diagnostics.Stopwatch.Frequency))
			return; // (its last move is taken by a later frame's call)
		_soundMovePending = false;
		_soundMoveTicks = now;
		_soundGeometryVersion++;
	}

	private int _soundPrimsVersion;

	/// Now, as far as the scene has looked (any thread; may be a moment behind what the GPU traces through).
	public SoundVersion SoundVersionNow => new(_soundGeometryVersion, _terrainVersion, _terrainHeightsVersion, _soundPrimsVersion);

	/// Primitive i (boxes, then meshes) is in sound's way when it is there: what characters are and carry isn't.
	private bool SoundBlocks(int i, int boxes) => i < boxes || (_meshes[i - boxes].Skeleton == null && !_meshes[i - boxes].ReflectOnly);
	private SoundSlot[] _soundSlots = [];
	private int _soundSlotBoxes = -1;
	private byte[] _soundPrims = [];

	/// What every traced primitive does to sound (boxes, meshes, then terrains), as rcgi_rta.comp reads it. Only
	/// slots whose object changed are worked out again; the same array while nothing did. Main thread, with the
	/// geometry of the same frame (CaptureInputs).
	public byte[] PackSoundPrims()
	{
		if (!_soundPrimsDirty)
			return _soundPrims;
		_soundPrimsDirty = false;
		_soundPrimsVersion++;

		int boxes = _boxes.Count, prims = boxes + _meshes.Count, all = prims + _terrains.Count;
		// New: the render thread may still be uploading the last one.
		var data = new byte[Math.Max(all, 1) * SoundPrimStride];
		var slots = new SoundSlot[all];
		bool known = boxes == _soundSlotBoxes && _soundSlots.Length <= all;
		for (int i = 0; i < all; i++)
		{
			SoundSlot now = i < boxes ? new SoundSlot { Node = _boxes[i].Node, Material = _boxes[i].Material, Alive = _boxes[i].Alive && PrimVisible(i) }
				: i < prims ? new SoundSlot { Node = _meshes[i - boxes].Node, Material = _meshes[i - boxes].Material, Alive = _meshes[i - boxes].Alive && PrimVisible(i) }
				: new SoundSlot { Node = _terrains[i - prims].Node, Alive = true };
			slots[i] = now;
			Span<byte> dst = data.AsSpan(i * SoundPrimStride, SoundPrimStride);
			// (terrains move up and down behind the meshes)
			if (known && i < prims && i < _soundSlots.Length && now.Equals(_soundSlots[i]))
				_soundPrims.AsSpan(i * SoundPrimStride, SoundPrimStride).CopyTo(dst);
			else if (now.Alive && IsInstanceValid(now.Node))
				PackSoundPrim(dst, now, i < boxes ? new Aabb(_boxes[i].Size * -0.5f, _boxes[i].Size) : i < prims
					? new Aabb(_meshes[i - boxes].Blas.Lo, _meshes[i - boxes].Blas.Hi - _meshes[i - boxes].Blas.Lo) : null);
		}
		_soundSlots = slots;
		_soundSlotBoxes = boxes;
		return _soundPrims = data;
	}

	/// `box`: its bounds in its node's space, null for a terrain. Left at zero: sound passes it by.
	private void PackSoundPrim(Span<byte> dst, in SoundSlot slot, Aabb? box)
	{
		// The nearest body it is part of: what moves as one, and what a sound on it isn't blocked by.
		PhysicsBody3D body = null;
		bool hasBody = false;
		foreach (Node c in slot.Node.GetChildren())
			hasBody |= c is PhysicsBody3D;
		for (Node n = slot.Node; n != null && body == null; n = n.GetParent())
			body = n as PhysicsBody3D;
		if (body is CharacterBody3D)
			return; // what a character wears and carries

		BaseMaterial3D source = SourceMaterial(slot.Material);
		RCGIRTAMaterial m = RCGIRTAMaterial.Tagged(slot.Node, source);
		float size = float.MaxValue, longest = float.MaxValue;
		if (box is Aabb b)
		{
			Vector3 d = b.Size * slot.Node.GlobalBasis.Scale.Abs();
			longest = Mathf.Max(d.X, Mathf.Max(d.Y, d.Z));
			size = d.X + d.Y + d.Z - longest - Mathf.Min(d.X, Mathf.Min(d.Y, d.Z));
		}
		if (m == null)
		{
			bool loose = body is RigidBody3D or PhysicalBone3D;
			if (loose ? size < SoundLeastLooseSize : longest < SoundLeastSize)
				return;
			// See-through things without a body: water, fog cards, leaves.
			if (source != null && source.Transparency != BaseMaterial3D.TransparencyEnum.Disabled && body == null && !hasBody)
				return;
			m = loose ? RCGIRTAMaterial.Loose(size) : box == null ? RCGIRTAMaterial.Ground : RCGIRTAMaterial.Guess(source);
		}

		Span<float> halves = stackalloc float[6] { m.AbsorbLow, m.AbsorbHigh, m.SkinLow, m.SkinHigh, m.MetreLow, m.MetreHigh };
		for (int k = 0; k < 6; k++)
			BinaryPrimitives.WriteHalfLittleEndian(dst.Slice(k * 2), (Half)halves[k]);
		BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(12), SoundOwner(body) | (longest <= SoundSmallSize ? SoundSmall : 0u));
	}

	/// A body as rcgi_rta.comp knows it: 31 bits, 0 = none.
	public static uint SoundOwner(PhysicsBody3D body)
	{
		if (body == null)
			return 0;
		ulong id = body.GetInstanceId();
		return Math.Max((uint)(id ^ (id >> 31)) & ~SoundSmall, 1u);
	}

	// ---------------------------------------------------------------- a quick look

	/// Whether nothing of the level is between two points: rough (the level as it was at load, through its distance
	/// field), but at once. For a sound that starts before it has been traced.
	public bool SoundLineClear(Vector3 from, Vector3 to)
	{
		const float ends = 0.4f, most = 2f, closest = 0.03f;
		float far = from.DistanceTo(to);
		Vector3 dir = (to - from) / Mathf.Max(far, 0.001f);
		for (float t = ends; t < far - ends;)
		{
			float d = SceneDistance(from + dir * t, most);
			if (d < closest)
				return false;
			t += Mathf.Max(d, 0.05f);
		}
		return true;
	}
}
