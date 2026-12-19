using Godot;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;

/// Looks after the AudioStreamPlayer3DRTA nodes: hands them to the GI to trace (RCGIManager.RTA), a few every frame when there are
/// many, and plays each as the answers say. There is one, made by the RCGI node or the first AudioStreamPlayer3DRTA; it goes by the current
/// camera. Without an RCGI node in the scene (or a GPU) sounds play plainly.
public partial class RCGIRTA : Node
{
	/// The listener or a sound further than this from where it was: somewhere else, nothing to ease from.
	private const float Jump = 3f;
	/// Sounds that aren't playing are looked at now and then too, seconds: one that starts is known already.
	private const float IdleEvery = 0.5f;
	/// What is known about a sound is worth this long, seconds, if neither it nor the listener has moved on by more
	/// than the metres.
	private const float KnownFor = 1.5f, KnownWithin = 1f;
	/// An answer traced from where the listener and the sound still are, closer than this (metres), through the
	/// same scene (RCGI.SoundVersion), is what tracing again would find: it isn't traced again. Standing still
	/// costs nothing.
	internal const float StillWithin = 0.05f;
	/// A sound nothing is known about waits for its first answer this long at most, seconds; a level just started
	/// has to get going first.
	private const double WaitMost = 0.15, WaitAtStart = 10;
	/// Without an answer for this long the GI isn't running (yet), seconds; longer when sounds are traced only every
	/// few frames (RCGI.AudioRaySpreadFrames).
	private const double SilenceLeast = 0.5;
	private double Silence => Math.Max(SilenceLeast, 3.0 * _spread * _frameTime);

	public static RCGIRTA inst { get; private set; }

	/// One frame's work for the GPU: the listener, then the sounds.
	public sealed class Batch
	{
		public AudioStreamPlayer3DRTA[] Sounds;
		public Vector3[] At;
		public int[] Set; // which set of directions each sound was traced with
		public Vector3 Ear;
		/// The listener is suddenly somewhere else than in the batch before.
		public bool Fresh;
		/// Sets of directions taking turns (RCGIManager.SoundSizes).
		public int Sets;
		/// What the GPU traces it through.
		public RCGI.SoundVersion Version;
		/// The listener's set its room answer (the first) is of.
		public int EarSet;
		public byte[] Points;
		public byte[] Results;
		/// Render thread: the listener's paths were kept from a few steps away (RCGIManager.RTA): the answers are
		/// asked for again once they are traced from where it is.
		public bool Rough;
		/// Hearing queries (RCGIRTA.Hear, AudioListener3DRTA), all heard at the same place: the ear is there, the points are
		/// each query's player in EarSets sets, of the ear's too (all of them traced anew).
		internal Query[] Queries;
		public int EarSets;

		/// Points after the ear.
		public int Count => Points.Length / RCGIManager.SoundPointStride - 1;

		/// Render thread.
		public void Answered(byte[] results)
		{
			Results = results;
			Answers.Enqueue(this);
		}
	}

	/// rcgi_rta.comp SoundResult.
	[StructLayout(LayoutKind.Sequential)]
	public struct Answer
	{
		public float Low, High, Focus, Clear;
		public Vector3 From;
		public float Together;
		public float MeanPath, LossLow, LossHigh;
		public uint Route; // the way the first of it comes from (RouteDir), not its echoes off what is near the ear

		/// Route as a unit vector (rcgi_rta.comp sound_unpack_dir).
		public readonly Vector3 RouteDir
		{
			get
			{
				var n = new Vector3((short)(Route & 0xffff) / 32767f, (short)(Route >> 16) / 32767f, 0f);
				n.X = Mathf.Max(n.X, -1f);
				n.Y = Mathf.Max(n.Y, -1f);
				n.Z = 1f - Mathf.Abs(n.X) - Mathf.Abs(n.Y);
				float f = Mathf.Max(-n.Z, 0f);
				n.X += n.X >= 0f ? -f : f;
				n.Y += n.Y >= 0f ? -f : f;
				return n.LengthSquared() > 1e-12f ? n.Normalized() : Vector3.Zero;
			}
		}
	}

	private static readonly ConcurrentQueue<Batch> Answers = new();
	public readonly List<AudioStreamPlayer3DRTA> Sounds = [];
	// Every AudioStreamPlayer3DRTA there is, in the tree or not (Hear(at, ...) and the rest look through it): each puts itself in when it
	// is made and takes itself out when it leaves the tree (back in when it comes back) or is freed. Main thread.
	private static readonly HashSet<AudioStreamPlayer3DRTA> _players = [];

	internal static void Register(AudioStreamPlayer3DRTA player) => _players.Add(player);

	internal static void Unregister(AudioStreamPlayer3DRTA player) => _players.Remove(player);
	public RCGIRTAEchoes Echoes { get; private set; }

	private RCGIRoomEcho _here = new() { Time = 0.3f, Damp = 0.5f };
	private readonly Answer[] _rooms = new Answer[RCGIManager.SoundSetsMost]; // the last of the listener's
	private int _roomSets;
	private bool _heard; // anything since the last silence: `_here` is this room's
	private Vector3 _lastEar;
	private double _now, _lastAnswer = double.NegativeInfinity;
	private ulong _order;
	private double _lastBatch = double.NegativeInfinity;
	private Vector3 _batchEar;
	private int _earSet, _batchSets;
	// where each of the listener's sets of paths was traced from, and through what (`_earHave`: which are there)
	private readonly Vector3[] _earSetAt = new Vector3[RCGIManager.SoundSetsMost];
	private readonly RCGI.SoundVersion[] _earSetVersion = new RCGI.SoundVersion[RCGIManager.SoundSetsMost];
	private uint _earHave;
	// nothing needed tracing (all known): not a silence
	private bool _resting;
	private readonly List<AudioStreamPlayer3DRTA> _due = [];
	// what a batch traces: a sound and the set of directions, a sound more than once when the budget has room
	private readonly List<(AudioStreamPlayer3DRTA Sound, Vector3 At, int Set)> _entries = [];
	private int _spread = 1;
	private double _frameTime = 1.0 / 60.0;

	/// For the readout: sounds traced a frame, on average (they go to the GPU every few frames).
	public float Traced { get; private set; }

	/// Something for the GI to do.
	public static bool Wanted => IsInstanceValid(inst) && (inst.Sounds.Count > 0 || inst._toTrace.Count + inst._rechecks.Count > 0);

	/// The one there is, made when there is none yet.
	public static RCGIRTA Of(Node node)
	{
		if (IsInstanceValid(inst))
			return inst;
		inst = new RCGIRTA { Name = "RCGIRTA" };
		// (the tree is busy while a scene is being added to it)
		node.GetTree().Root.CallDeferred(Node.MethodName.AddChild, inst);
		return inst;
	}

	public override void _Ready()
	{
		Echoes = new RCGIRTAEchoes();
	}

	public override void _ExitTree()
	{
		Echoes?.Remove();
		if (inst == this)
			inst = null;
	}

	public void Add(AudioStreamPlayer3DRTA sound)
	{
		if (!Sounds.Contains(sound))
			Sounds.Add(sound);
	}

	public void Remove(AudioStreamPlayer3DRTA sound) => Sounds.Remove(sound);

	// Where the sound is heard from: as the engine plays it, the viewport's current AudioListener3D (an AudioListener3DRTA
	// with Output on has one), else its camera.
	private static Vector3? Ear(Node node)
	{
		Viewport view = node.GetViewport();
		if (view?.GetAudioListener3D() is AudioListener3D listener && listener.IsInsideTree() && listener.IsCurrent())
			return listener.GlobalPosition;
		return view?.GetCamera3D()?.GlobalPosition;
	}

	// ---------------------------------------------------------------- to the GPU

	/// Main thread, once a drawn frame: the sounds to trace now, `amount` at most, with `sets` sets of directions.
	/// One a frame in turn, or as many as it takes for every one to be traced once in `spread` frames; one that is
	/// waiting to start at once. Those that wait to start first,
	/// then the playing ones in turn, then the idle ones. Null: nothing to do.
	public Batch NextBatch(int amount, int sets, int spread, int frames, RCGI.SoundVersion traced)
	{
		_spread = Math.Max(spread, 1);
		if (!IsInsideTree() || Ear(this) is not Vector3 ear)
			return null;
		RCGI.SoundVersion now = IsInstanceValid(RCGI.SoundScene) ? RCGI.SoundScene.SoundVersionNow : traced;
		_due.Clear();
		bool known = false;
		foreach (AudioStreamPlayer3DRTA s in Sounds)
		{
			if (!s.IsInsideTree())
				continue;
			Vector3 at = s.GlobalPosition;
			// (10% nearer: one about to come within hearing is known by then)
			bool near = s.Audible(at.DistanceTo(ear) * 0.9f);
			// the next of its sets that isn't known (-1: all are)
			s.Path.NextSet = s.Path.Stale(sets, at, ear, now, (int)(s.Path.Count % (uint)sets), _now);
			bool stale = s.Path.NextSet >= 0;
			// 0: first, 1: playing, 2: idle
			s.Path.Rank = s.Active ? !s.Path.Measured ? 0 : near && stale ? 1 : 3 : near && stale && _now - s.Path.Asked > IdleEvery ? 2 : 3;
			if (s.Path.Rank < 3)
				_due.Add(s);
			else if (near && !stale && s.Active)
			{
				s.Path.Resting = true;
				known = true;
			}
			else if (!near && s.Active)
				known = true; // (too far to be heard: nothing to trace for it, not a silence)
		}
		int first = 0;
		foreach (AudioStreamPlayer3DRTA s in _due)
			first += s.Path.Rank == 0 ? 1 : 0;
		int rest = _due.Count - first;
		// One a frame, more when they wouldn't all get their turn within `spread` frames (`frames` since the last).
		int count = Math.Min(amount, first + Math.Min(rest, Math.Max(frames, (rest * frames + _spread - 1) / _spread)));
		if (count == 0)
		{
			// (all known: as good as answered now)
			_resting = known;
			return null;
		}
		_resting = false;
		_due.Sort(static (a, b) => a.Path.Rank != b.Path.Rank ? a.Path.Rank.CompareTo(b.Path.Rank) : a.Path.Turn.CompareTo(b.Path.Turn));

		_entries.Clear();
		for (int i = 0; i < count; i++)
		{
			AudioStreamPlayer3DRTA s = _due[i];
			int set = s.Path.NextSet >= 0 ? s.Path.NextSet : (int)(s.Path.Count % (uint)sets);
			_entries.Add((s, s.GlobalPosition, set));
			s.Path.Picked = 1u << set;
		}
		// Room left in the budget: more of their sets that aren't known, in turns, the first sounds first. It costs
		// next to nothing (the GPU takes about as long either way) and a change is heard in full at once, not over
		// as many runs as there are sets. Not with a longer spread: that is to be cheaper.
		for (bool more = _spread == 1; more && _entries.Count < amount;)
		{
			more = false;
			for (int i = 0; i < count && _entries.Count < amount; i++)
			{
				(AudioStreamPlayer3DRTA s, Vector3 at, _) = _entries[i];
				int set = s.Path.Stale(sets, at, ear, now, (int)(s.Path.Count % (uint)sets), _now, s.Path.Picked);
				if (set < 0)
					continue;
				_entries.Add((s, at, set));
				s.Path.Picked |= 1u << set;
				more = true;
			}
		}
		int entries = _entries.Count;

		var batch = new Batch { Sounds = new AudioStreamPlayer3DRTA[entries], At = new Vector3[entries], Set = new int[entries], Ear = ear, Sets = sets, Version = traced, Points = new byte[(entries + 1) * RCGIManager.SoundPointStride] };
		Span<float> points = MemoryMarshal.Cast<byte, float>(batch.Points.AsSpan());
		batch.Fresh = _now - _lastBatch > Silence || _batchEar.DistanceTo(ear) > 1f || sets != _batchSets;
		_batchSets = sets;
		_lastBatch = _now;
		_batchEar = ear;
		// The listener's paths: all anew when it is somewhere else, else the next set that isn't known, or none.
		int earFirst = (_earSet + 1) % sets;
		if (batch.Fresh)
		{
			batch.EarSets = sets;
			_earHave = 0;
		}
		else
		{
			batch.EarSets = 0;
			for (int k = 0; k < sets; k++)
			{
				int e = (earFirst + k) % sets;
				if ((_earHave & (1u << e)) == 0 || _earSetVersion[e] != now || _earSetAt[e].DistanceSquaredTo(ear) > StillWithin * StillWithin)
				{
					earFirst = e;
					batch.EarSets = 1;
					break;
				}
			}
		}
		for (int k = 0; k < batch.EarSets; k++)
		{
			int e = (earFirst + k) % sets;
			_earSetAt[e] = ear;
			_earSetVersion[e] = traced;
			_earHave |= 1u << e;
		}
		_earSet = batch.EarSet = earFirst;
		Put(points, ear, 0, _earSet);
		for (int i = 0; i < entries; i++)
		{
			(AudioStreamPlayer3DRTA s, Vector3 at, int set) = _entries[i];
			s.Path.Turn = ++_order;
			s.Path.Asked = _now;
			batch.Sounds[i] = s;
			batch.At[i] = at;
			batch.Set[i] = set;
			s.Path.Count++;
			s.Path.Asking(set, at, ear, _now, traced);
			Put(points.Slice((i + 1) * RCGIManager.SoundPointStride / 4), at, s.Owner3D, set, s.Path.DetailFor(s.HeardDb(at.DistanceTo(ear))));
		}
		Traced += entries * 0.05f;
		return batch;
	}

	/// rcgi_rta.comp SoundPoint.
	private static void Put(Span<float> dst, Vector3 p, uint owner, int set, int detail = 1)
	{
		dst[0] = p.X;
		dst[1] = p.Y;
		dst[2] = p.Z;
		dst[3] = BitConverter.UInt32BitsToSingle(owner);
		dst[4] = BitConverter.Int32BitsToSingle(set);
		dst[7] = BitConverter.Int32BitsToSingle(detail);
	}

	// ---------------------------------------------------------------- and back

	public override void _Process(double delta)
	{
		Traced += (0f - Traced) * 0.05f; // (what is traced is added in NextBatch)
		_now += delta;
		_frameTime += (delta - _frameTime) * 0.05;
		RCGIRoomEcho.Strength = IsInstanceValid(RCGI.SoundScene) ? RCGI.SoundScene.AudioEchoStrength : 1f;
		bool fresh = TakeAnswers();
		if (_resting)
		{
			_lastAnswer = _lastBatch = _now; // all known, nothing to trace: not a silence
			_resting = false;
		}
		RCGI scene = IsInstanceValid(RCGI.SoundScene) ? RCGI.SoundScene : null;
		bool possible = scene is { SoundPossible: true };
		HearLate(possible);
		Listen();
		if (Ear(this) is not Vector3 ear)
			return;

		bool running = possible && _now - _lastAnswer < Silence;
		foreach (AudioStreamPlayer3DRTA s in Sounds)
		{
			if (!s.Sync())
				continue;
			if (!s.Path.Measured && s.Waiting)
			{
				s.Waited += delta;
				// Nothing between, by a quick look: it starts now. Else it waits a moment: better than a
				// first bang as if there was no wall.
				if (possible && s.Waited < (running || s.WaitedRunning ? WaitMost : WaitAtStart) && !(running && scene.SoundLineClear(ear, s.GlobalPosition)))
				{
					s.WaitedRunning |= running;
					continue;
				}
			}
			if (!possible)
				s.Path.Plain();
			s.Path.Ease((float)delta);
			s.Apply(ear, Echoes);
		}
		if (_heard || fresh)
			Echoes.Update(_here, fresh, (float)delta);
	}

	/// True: the listener is somewhere else than in the answers before.
	private bool TakeAnswers()
	{
		bool elsewhere = false;
		while (Answers.TryDequeue(out Batch b))
		{
			ReadOnlySpan<Answer> answers = MemoryMarshal.Cast<byte, Answer>(b.Results.AsSpan());
			if (b.Queries != null)
			{
				if (answers.Length > b.Count)
					for (int j = 0; j < b.Queries.Length; j++)
						Reply(b.Queries[j], answers.Slice(1 + j * b.EarSets, b.EarSets));
				continue;
			}
			if (answers.Length <= b.Sounds.Length)
				continue;
			bool jumped = _lastEar.DistanceTo(b.Ear) > Jump || _now - _lastAnswer > Silence || b.Sets != _roomSets;
			_roomSets = b.Sets;
			elsewhere |= jumped;
			_lastAnswer = _now;
			_lastEar = b.Ear;
			_rooms[b.EarSet] = answers[0];
			if (jumped)
				Array.Fill(_rooms, answers[0]);
			_here = RCGIRoomEcho.Of(Mean(_rooms.AsSpan(0, b.Sets), out _));
			_heard = true;
			for (int i = 0; i < b.Sounds.Length; i++)
				if (IsInstanceValid(b.Sounds[i]))
					b.Sounds[i].Path.Take(answers[i + 1], b.At[i], b.Ear, _now, b.Sets, b.Set[i], b.Version, b.Rough);
		}
		return elsewhere;
	}

	/// Whether what is known about a sound still holds, for one that starts.
	public bool Knows(AudioStreamPlayer3DRTA s) =>
		s.Path.Measured && Ear(this) is Vector3 ear
		&& ((_now - s.Path.Answered < KnownFor && s.Path.At.DistanceTo(s.GlobalPosition) < KnownWithin && s.Path.Ear.DistanceTo(ear) < KnownWithin)
			|| (_batchSets > 0 && IsInstanceValid(RCGI.SoundScene)
				&& s.Path.Stale(_batchSets, s.GlobalPosition, ear, RCGI.SoundScene.SoundVersionNow, 0, double.PositiveInfinity) < 0));

	/// For the direction, no answer counts for more than this many times the middle one (the median): a lucky path
	/// through a gap that one set found is heard (it is real), but it doesn't turn the sound towards itself.
	private const float MostOverMiddle = 4f;

	/// Energies are averaged, and the directions weighed by them; `from` = the way it comes from, any length.
	internal static Answer Mean(ReadOnlySpan<Answer> answers, out Vector3 from)
	{
		var sum = new Answer();
		from = Vector3.Zero;
		float energy = 0f;
		float most = float.MaxValue;
		if (answers.Length >= 3)
		{
			Span<float> es = stackalloc float[answers.Length];
			float all = 0f;
			for (int i = 0; i < answers.Length; i++)
				all += es[i] = answers[i].Low * answers[i].Low + answers[i].High * answers[i].High;
			es.Sort();
			int h = es.Length / 2;
			float middle = es.Length % 2 == 1 ? es[h] : 0.5f * (es[h - 1] + es[h]);
			most = middle > 0f ? MostOverMiddle * middle : all / es.Length;
		}
		foreach (ref readonly Answer a in answers)
		{
			float low = a.Low * a.Low, high = a.High * a.High, e = Math.Min(low + high, most) + 1e-9f;
			sum.Low += low;
			sum.High += high;
			from += a.From * e;
			sum.Focus += a.Focus * e;
			energy += e;
			sum.Clear += a.Clear;
			sum.Together += a.Together;
			sum.MeanPath += a.MeanPath;
			sum.LossLow += a.LossLow;
			sum.LossHigh += a.LossHigh;
		}
		float n = Math.Max(answers.Length, 1);
		sum.Low = Mathf.Sqrt(sum.Low / n);
		sum.High = Mathf.Sqrt(sum.High / n);
		sum.Focus /= Math.Max(energy, 1e-9f);
		sum.Clear /= n;
		sum.Together /= n;
		sum.MeanPath /= n;
		sum.LossLow /= n;
		sum.LossHigh /= n;
		return sum;
	}

	/// How one sound gets to the ear, as loudness left of it (amplitude 0..1), low and high frequencies apart, and which
	/// way it seems to come from: the last answer, and eased towards it what is heard.
	public sealed class SoundPath
	{
		/// Seconds a change takes to be heard, and the direction to turn.
		private const float EaseTime = 0.1f, TurnTime = 0.15f;
		/// Seconds between its last answers: traced only every few frames, a change is eased over that long.
		private float _every;
		/// Share of the sound's surroundings the ear sees: from the second up they are in the same room.
		internal const float Apart0 = 0.15f, Together = 0.55f;

		public float Low = 1f, High = 1f;
		/// Where it seems to come from, against the true direction (added to it), and whether from there (1) or from all
		/// around (0).
		public Vector3 Shift;
		public float Focus = 1f;
		/// 0: the ear is in the same room, 1: in another.
		public float Apart;
		/// Nothing between the ear and the sound.
		public bool Clear = true;
		/// The echo of the sound's own room.
		public RCGIRoomEcho Room;
		public bool Measured;

		/// How exact it is traced (rcgi_rta.comp SoundPoint detail): a sound heard this quiet (dB, as loud as it
		/// would be in the open, times what got there last time) has every 2nd / 4th of the paths connected. A step
		/// back takes this much louder, so it doesn't go to and fro.
		private const float HalfDetailDb = -36f, QuarterDetailDb = -50f, DetailStepDb = 3f;
		private int _detail = 1;

		internal int DetailFor(float openDb)
		{
			float db = openDb + (Measured ? Mathf.LinearToDb(Mathf.Max(Mathf.Max(Low, High), 1e-4f)) : 0f);
			int want = db > HalfDetailDb ? 1 : db > QuarterDetailDb ? 2 : 4;
			if (want < _detail && db < (_detail == 4 ? QuarterDetailDb : HalfDetailDb) + DetailStepDb)
				want = _detail; // (not loud enough by far enough yet)
			return _detail = want;
		}

		internal int Rank;
		/// The set it is traced with next (NextBatch); all known since the last answer (its time apart doesn't count).
		internal int NextSet;
		internal uint Picked; // sets in the batch being made
		internal bool Resting;
		internal ulong Turn;
		internal uint Count; // times it was traced
		internal double Asked = double.NegativeInfinity, Answered = double.NegativeInfinity;
		internal Vector3 At, Ear;
		/// A set's answer that is off its last one by more than this (energy, either band) is something that changed
		/// (a door, a step round a corner), not noise: a set finds the same every time while nothing moves. Then the
		/// answers older than the seconds are from before and drop out (until they have been traced again): when
		/// sounds are traced only every few frames, a round of all sets takes long.
		private const float Changed = 2f, ChangedLeast = 1e-4f;
		private const double ChangedKeep = 0.3;

		private readonly Answer[] _bySet = new Answer[RCGIManager.SoundSetsMost];
		private readonly double[] _when = new double[RCGIManager.SoundSetsMost];
		// where each set's answer was traced from, and through what
		private readonly Vector3[] _setAt = new Vector3[RCGIManager.SoundSetsMost], _setEar = new Vector3[RCGIManager.SoundSetsMost];
		private readonly RCGI.SoundVersion[] _setVersion = new RCGI.SoundVersion[RCGIManager.SoundSetsMost];
		private uint _have, _seen; // which sets' answers count, which have one from here at all
		private uint _rough; // which sets' answers were found with the listener's paths from a few steps away (Batch.Rough)
		private int _sets;
		private Answer _to = new() { Low = 1f, High = 1f, Focus = 1f, Clear = 1f, Together = 1f };
		private Vector3 _toShift;

		/// A set asked for is on its way for as long as this, seconds (the GPU answers a run later): it isn't asked
		/// for again from the same place meanwhile.
		private const double OnItsWay = 0.3;
		private readonly Vector3[] _askAt = new Vector3[RCGIManager.SoundSetsMost], _askEar = new Vector3[RCGIManager.SoundSetsMost];
		private readonly RCGI.SoundVersion[] _askVersion = new RCGI.SoundVersion[RCGIManager.SoundSetsMost];
		private readonly double[] _askWhen = new double[RCGIManager.SoundSetsMost];

		internal void Asking(int set, Vector3 at, Vector3 ear, double now, in RCGI.SoundVersion version)
		{
			_askAt[set] = at;
			_askEar[set] = ear;
			_askVersion[set] = version;
			_askWhen[set] = now;
		}

		/// `a` found with direction set `set` of `sets`: the mean of the sets' last answers is what they all found.
		/// The first of the sets from `from` on, but those in `except`, whose answer isn't known for the sound at `at`
		/// and the listener at `ear` through the scene `version`, or on its way (asked for at `now`, seconds, from there;
		/// +infinity: that doesn't count); -1: all are.
		internal int Stale(int sets, Vector3 at, Vector3 ear, in RCGI.SoundVersion version, int from, double now, uint except = 0)
		{
			bool none = !Measured || sets != _sets;
			const float still = StillWithin * StillWithin;
			for (int k = 0; k < sets; k++)
			{
				int s = (from + k) % sets;
				if ((except & (1u << s)) != 0)
					continue;
				if (none || (_have & (1u << s)) == 0 || (_rough & (1u << s)) != 0 || _setVersion[s] != version || _setAt[s].DistanceSquaredTo(at) > still || _setEar[s].DistanceSquaredTo(ear) > still)
				{
					bool onItsWay = now - _askWhen[s] < OnItsWay && _askVersion[s] == version
						&& _askAt[s].DistanceSquaredTo(at) <= still && _askEar[s].DistanceSquaredTo(ear) <= still;
					if (!onItsWay)
						return s;
				}
			}
			return -1;
		}

		internal void Take(in Answer a, Vector3 at, Vector3 ear, double now, int sets, int set, in RCGI.SoundVersion version, bool rough)
		{
			if (rough)
				_rough |= 1u << set;
			else
				_rough &= ~(1u << set);
			bool jump = !Measured || At.DistanceTo(at) > Jump || Ear.DistanceTo(ear) > Jump;
			uint bit = 1u << set;
			if (jump || sets != _sets)
				_have = _seen = 0;
			else if ((_seen & bit) != 0 && Differs(_bySet[set], a))
				for (int k = 0; k < sets; k++)
					if (now - _when[k] > ChangedKeep)
						_have &= ~(1u << k);
			_sets = sets;
			_bySet[set] = a;
			_when[set] = now;
			_setAt[set] = at;
			_setEar[set] = ear;
			_setVersion[set] = version;
			_have |= bit;
			_seen |= bit;
			Span<Answer> known = stackalloc Answer[RCGIManager.SoundSetsMost];
			int n = 0;
			for (int k = 0; k < sets; k++)
				if ((_have & (1u << k)) != 0)
					known[n++] = _bySet[k];
			_to = Mean(known[..n], out Vector3 from);
			Clear = a.Clear > 0.5f;
			Vector3 straight = (at - ear).Normalized();
			_toShift = from.LengthSquared() > 1e-6f ? from.Normalized() - straight : Vector3.Zero;
			Room = RCGIRoomEcho.Of(_to);
			At = at;
			Ear = ear;
			// (a pause while all was known isn't how often it is traced)
			if (jump)
				_every = 0f;
			else if (!Resting)
				_every = Mathf.Lerp(_every, (float)Math.Min(now - Answered, 1.0), 0.3f);
			Resting = false;
			Answered = now;
			Measured = true;
			if (jump)
				Ease(float.MaxValue);
		}

		private static bool Differs(in Answer was, in Answer now)
		{
			return Band(was.Low, now.Low) || Band(was.High, now.High) || (was.Clear > 0.5f) != (now.Clear > 0.5f);

			static bool Band(float a, float b)
			{
				float x = a * a, y = b * b;
				return Math.Max(x, y) > ChangedLeast && Math.Max(x, y) > Changed * Math.Min(x, y);
			}
		}

		/// No tracing: as it is.
		internal void Plain()
		{
			Measured = false;
			_have = _seen = 0;
			Clear = true;
			_to = new Answer { Low = 1f, High = 1f, Focus = 1f, Clear = 1f, Together = 1f };
			_toShift = Vector3.Zero;
		}

		internal void Ease(float dt)
		{
			float k = 1f - Mathf.Exp(-dt / Math.Max(EaseTime, _every));
			Low += (_to.Low - Low) * k;
			High += (_to.High - High) * k;
			k = 1f - Mathf.Exp(-dt / Math.Max(TurnTime, _every));
			Shift += (_toShift - Shift) * k;
			Focus += (_to.Focus - Focus) * k;
			Apart += (1f - Mathf.SmoothStep(Apart0, Together, _to.Together) - Apart) * k;
		}
	}
}
