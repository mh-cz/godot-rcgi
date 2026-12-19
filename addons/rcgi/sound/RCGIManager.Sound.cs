using Godot;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

/// Raytraced audio on the GPU (sound/rcgi_sound.comp): through the same geometry buffers the GI traces, right
/// after a frame's changes to them were uploaded. RCGISound says from where, and gets the answers a few frames
/// later (an asynchronous readback, nothing waits).
public partial class RCGIManager
{
	/// What one trace of a sound is made of (rcgi_sound.comp): paths from the listener and from each sound, bounces
	/// of each, how many of the sound's spots each of the listener's is joined with and out of how many candidates,
	/// and straight lines through the walls; and how many sets of directions take turns (RCGISound goes by the mean of
	/// as many answers).
	private readonly record struct SoundSizes(int EarPaths, int SourcePaths, int Bounces, int Partners, int Direct, int Candidates, int Sets)
	{
		public int Ways => EarPaths * Bounces * (1 + Partners) + SourcePaths * Bounces + Direct;
		/// Rays one sound takes, and the listener's own paths, which come on top once a frame.
		public int RaysPerSound => SourcePaths * Bounces + Ways;
		public int EarRays => EarPaths * Bounces;
	}

	/// Fewer paths: cheaper, but each answer is rougher. More sets make up for it where nothing moves (the mean of
	/// as many answers has as many paths in all as Ultra's), but a change takes more answers to be heard fully. Each
	/// level is half the one above; Low is the least that still sounds right (behind doors and in the open more
	/// muffled than it should be), below it walking gets jumpy and directions drift.
	private static SoundSizes SoundSizesFor(RCGI.AudioRayQualityLevel quality) => quality switch
	{
		RCGI.AudioRayQualityLevel.Low => new SoundSizes(64, 32, 8, 2, 16, 16, 16),
		RCGI.AudioRayQualityLevel.Medium => new SoundSizes(128, 64, 8, 2, 16, 16, 16),
		RCGI.AudioRayQualityLevel.High => new SoundSizes(256, 128, 8, 2, 16, 16, 8),
		_ => new SoundSizes(512, 256, 8, 2, 16, 16, 4),
	};

	/// Rays one sound takes at a quality, and the listener's a frame (for the readout and the budget).
	public static int RaysPerSound(RCGI.AudioRayQualityLevel quality) => SoundSizesFor(quality).RaysPerSound;
	public static int EarRays(RCGI.AudioRayQualityLevel quality) => SoundSizesFor(quality).EarRays;

	private const int SpotStride = 32, WayStride = 16;
	public const int SoundPointStride = 32, SoundResultStride = 48;
	/// Sets of directions at the most (SoundSizes.Sets).
	public const int SoundSetsMost = 16;
	/// Sounds traced in one go at most (RCGI.AudioRayBudget allows fewer).
	public const int SoundsPerFrame = 32;
	/// The sound's GPU work takes about as long for one sound as for many: a path's bounces are traced one after the
	/// other, each waiting for what it reads, and the rest of the GPU idles meanwhile. So it runs at most this often
	/// (seconds; every frame at 30 fps, every 2nd at 60, every 5th at 144), with the frames' worth of sounds since:
	/// each sound is traced as often, for a fraction of the time. Faster isn't heard: what is heard eases towards
	/// the answers over 0.1 s (RCGISound.SoundPath).
	private const double SoundEvery = 1.0 / 30.0;
	/// (a frame's time early rather than one late)
	private const double SoundEarly = 0.004;
	private ulong _soundLastRun;
	private double _soundLastRunTime = double.NegativeInfinity;

	private Rid _soundPathShader, _soundPathPipeline, _soundPathSet;
	private Rid _soundConnectShader, _soundConnectPipeline, _soundConnectSet;
	private Rid _soundSumShader, _soundSumPipeline;
	private Rid _soundPrimBuffer;
	private uint _soundPrimCap;
	private SoundSizes _soundSizes; // render thread: what the shaders and buffers are made for
	private bool _soundFailed;

	/// A batch's own buffers and uniform sets on the GPU. Two take turns: a run traces one batch's paths and, at
	/// the same time, connects and sums the batch before (the paths keep the GPU waiting on what they read, the
	/// rest has plenty to do meanwhile); its answers come a run later. The third is for hearing queries, all in
	/// one run, alongside. Nothing is shared between them, so the GPU can run them side by side.
	private sealed class SoundSlot
	{
		public Rid Points, Spots, Ways, Results, Plan, PathSet, ConnectSet, SumSet;
		/// Render thread: its paths are traced, the rest waits for the next run.
		public RCGISound.Batch Pending;
	}
	private readonly SoundSlot[] _soundSlots = [new(), new(), new()];
	private int _soundTurn; // render thread: the slot the next batch goes to (0 or 1)
	private long _soundRun; // render thread: runs so far

	// The sounds' paths kept on the GPU (rcgi_sound.comp sound_spots): an entry per sound (where it is, what it sits
	// on) and set, through the scene it was traced through. Render thread: which is whose, when it was last asked
	// for, and the run till which one is read (not to be handed out again before).
	private const int SoundCacheBytes = 16 << 20;
	private Rid _soundCache;
	private readonly Dictionary<(Vector3 At, uint Owner, int Set), int> _cacheOf = new();
	private (Vector3 At, uint Owner, int Set)[] _cacheKey = [];
	private bool[] _cacheHas = [];
	private long[] _cacheUsed = [], _cacheBusy = [];
	private RCGI.SoundVersion _cacheVersion;

	// The listener's paths kept on the GPU (rcgi_sound.comp ear_store), two of each set: the ones done, traced from
	// `_earFrom`, and the ones being traced anew from `_buildFrom`, SoundBuildStep bounces a run. Render thread.
	private const int SoundBuildStep = 2;
	/// Kept paths are traced anew once the listener is this far from where they were traced from (metres); the
	/// answers found with them farther than that are asked for again (RCGISound.Batch.Rough).
	private const float EarRebuildAfter = RCGISound.StillWithin;
	/// Farther than this, or through another scene, they are traced in full right away (metres).
	private const float EarKeepWithin = 2f;
	private Rid _earStore;
	private bool _earKept;
	private int _earDone; // which of the two
	private Vector3 _earFrom, _buildFrom;
	private RCGI.SoundVersion _earVersion;
	private int _buildNext = -1; // the bounce the new ones go on from (-1: none being traced)
	// Main thread reads: new ones are being traced (runs go on without sounds till they're done).
	private volatile bool _earBuilding;
	private readonly byte[] _earPoint = new byte[SoundPointStride]; // the listener's SoundPoint in the last batch
	private Vector3 _earLast;
	private readonly byte[] _plan = new byte[32];
	// Main thread: a batch is waiting to be finished on the GPU (a run is due even with nothing new).
	private bool _soundInFlight;
	private volatile float _gpuSoundMs;
	// What the captured frame's primitives do to sound: goes to the GPU together with that frame's geometry.
	private byte[] _inSoundPrims;
	// what goes with the geometry the GPU has (the last frame's that was submitted), sent or not yet
	private byte[] _gpuSoundPrims;
	// The scene's sound version (RCGI.SoundVersion) of what was packed with the GI's frame and of the captured
	// primitives, and of what the GPU traces through: the sounds keep answers from the same one (RCGISound).
	private int _inSoundPrimsVersion;
	private RCGI.SoundVersion _packedSoundVersion, _gpuSoundVersion = new(-1, -1, -1, -1);
	private byte[] _sentSoundPrims;
	private int _soundFirstTerrain;
	private ulong _soundDrawn = ulong.MaxValue;

	/// GPU time of the sound, ms a frame on average (it runs every few frames: SoundEvery).
	public float GpuSoundMs => _gpuSoundMsFrame;
	private float _gpuSoundMsFrame;
	/// Main thread: ready to trace sound (or not yet: shaders, probe layout).
	public bool SoundReady => _gpuReady && !_soundFailed;

	private bool SoundWanted => Active && _scene.RaytracedAudio && RCGISound.Wanted;

	/// Main thread, once a drawn frame: the sounds where they are now. `fresh`: with the frame's geometry, just
	/// submitted (and what its primitives do to sound); else through what the GPU has (the GI's frame is still
	/// being worked out, or there was nothing new).
	private void SubmitSound(bool fresh)
	{
		ulong drawn = (ulong)Engine.GetFramesDrawn();
		if (fresh && _inSoundPrims != null)
		{
			// (kept until traced through: the frames between may have nothing to trace, or not be due)
			_gpuSoundPrims = _inSoundPrims;
			_soundFirstTerrain = _inSoundPrims.Length / RCGI.SoundPrimStride - _scene.TerrainCount;
			_gpuSoundVersion = _packedSoundVersion with { Prims = _inSoundPrimsVersion };
		}
		byte[] prims = _gpuSoundPrims;
		if (drawn == _soundDrawn || !_gpuReady || !SoundWanted || _soundFailed || prims == null)
			return;
		_soundDrawn = drawn;
		double time = Time.GetTicksUsec() / 1e6;
		if (time - _soundLastRunTime < SoundEvery - SoundEarly)
		{
			_gpuSoundMsFrame = Mathf.Lerp(_gpuSoundMsFrame, 0f, TimingSmoothing);
			return;
		}
		int frames = (int)Math.Clamp(drawn - _soundLastRun, 1, 8);
		SoundSizes sizes = SoundSizesFor(_scene.AudioRayQuality);
		int budget = _scene.AudioRayBudget * frames;
		RCGISound.Batch batch = RCGISound.inst.NextBatch(Math.Clamp((budget - sizes.EarRays) / sizes.RaysPerSound, 1, SoundsPerFrame), sizes.Sets, _scene.AudioRaySpreadFrames, frames, _gpuSoundVersion);
		// and one hearing query, in as many sets as the budget has room for
		RCGISound.Batch query = RCGISound.inst.NextQuery(budget / (sizes.EarRays + sizes.RaysPerSound), sizes.Sets);
		_soundLastRun = drawn;
		_soundLastRunTime = time;
		// (as long as one run takes, on the frames that run one)
		bool run = batch != null || query != null || _soundInFlight || _earBuilding;
		_gpuSoundMsFrame = Mathf.Lerp(_gpuSoundMsFrame, run ? _gpuSoundMs : 0f, TimingSmoothing);
		if (!run)
			return;
		_soundInFlight = batch != null;
		byte[] upload = ReferenceEquals(prims, _sentSoundPrims) ? null : prims;
		_sentSoundPrims = prims;
		int terrains = _soundFirstTerrain;
		RCGI.SoundVersion version = _gpuSoundVersion;
		RenderThread(() => TraceSound(batch, query, upload, terrains, sizes, version));
	}


	private void TraceSound(RCGISound.Batch batch, RCGISound.Batch query, byte[] prims, int firstTerrain, SoundSizes sizes, RCGI.SoundVersion version)
	{
		if (!_gpuReady || _soundFailed)
			return;
		if (_soundPathShader.IsValid && sizes != _soundSizes)
			FreeSound(); // another quality: made anew
		if (!_soundPathShader.IsValid && !InitSound(sizes))
		{
			_soundFailed = true;
			return;
		}
		if (prims != null)
		{
			Grow(ref _soundPrimBuffer, ref _soundPrimCap, prims.Length);
			_rd.BufferUpdate(_soundPrimBuffer, 0, (uint)prims.Length, prims);
		}
		MakeSoundSets();
		ReadSoundTimestamps();
		_rd.CaptureTimestamp("sound_begin");
		SoundSlot now = _soundSlots[_soundTurn], before = _soundSlots[1 - _soundTurn], hear = _soundSlots[2];
		_soundRun++;
		if (version != _cacheVersion)
		{
			_cacheOf.Clear(); // (all traced anew; what is still read stays till it's done)
			Array.Clear(_cacheHas);
			_cacheVersion = version;
		}
		int builds = 0;
		if (batch != null)
		{
			Cached(batch.Points, 1);
			_rd.BufferUpdate(now.Points, 0, (uint)batch.Points.Length, batch.Points);
			builds = PlanEar(batch.Ear, version, sizes);
			batch.Rough = _earFrom.DistanceTo(batch.Ear) > EarRebuildAfter;
			_rd.BufferUpdate(now.Plan, 0, (uint)_plan.Length, _plan);
			Array.Copy(batch.Points, _earPoint, SoundPointStride);
			_earLast = batch.Ear;
		}
		else if (_buildNext >= 0 && _earVersion == version)
		{
			// nothing to trace, but the listener's new paths go on (where it was in the last batch): until they are
			// done, the answers found with the kept ones are rough (RCGISound asks for them again)
			builds = PlanEar(_earLast, version, sizes);
			_rd.BufferUpdate(now.Points, 0, SoundPointStride, _earPoint);
			_rd.BufferUpdate(now.Plan, 0, (uint)_plan.Length, _plan);
		}
		else
			_buildNext = -1;
		if (query != null)
		{
			Cached(query.Points, 0);
			_rd.BufferUpdate(hear.Points, 0, (uint)query.Points.Length, query.Points);
			Array.Clear(_plan); // (its ear is someone's: traced in full, not kept)
			BitConverter.TryWriteBytes(_plan.AsSpan(8, 4), -1);
			_rd.BufferUpdate(hear.Plan, 0, (uint)_plan.Length, _plan);
		}
		// Dispatches in one list run side by side unless a barrier is between them (it waits for all before it),
		// so: the paths and the batch before's connect at once, then the sums (and a query's connect), then its sum.
		// The listener's paths of every set, in each batch's own buffers (they cost next to nothing more: the GPU
		// waits on the paths' bounces either way). A query's ear is somewhere else every time: all of its sets.
		long list = _rd.ComputeListBegin();
		if (batch != null || builds > 0)
			Paths(list, now, batch?.Count ?? 0, firstTerrain, batch != null ? sizes.Sets : 0, builds, sizes);
		if (before.Pending != null)
			Connect(list, before, before.Pending, firstTerrain, sizes);
		if (query != null)
			Paths(list, hear, query.Count, firstTerrain, query.EarSets, 0, sizes);
		_rd.ComputeListAddBarrier(list);
		if (before.Pending != null)
			Sum(list, before, before.Pending);
		if (query != null)
		{
			Connect(list, hear, query, firstTerrain, sizes);
			_rd.ComputeListAddBarrier(list);
			Sum(list, hear, query);
		}
		_rd.ComputeListEnd();
		_rd.CaptureTimestamp("sound_end");
		if (before.Pending != null)
			ReadBack(before, before.Pending);
		if (query != null)
			ReadBack(hear, query);
		before.Pending = null;
		if (batch != null)
		{
			now.Pending = batch;
			_soundTurn = 1 - _soundTurn;
		}
		if (builds > 0 && _buildNext >= sizes.Bounces)
		{
			// the new ones are done (after this run): they are the kept ones from now on
			_buildNext = -1;
			_earDone = 1 - _earDone;
			_earFrom = _buildFrom;
		}
		_earBuilding = _buildNext >= 0;
	}

	/// The sounds' entries in the paths kept on the GPU (SoundPoint cache, trace: whether it's to be traced into it).
	/// `later`: runs after this one that read them (a batch's are connected in the next).
	private void Cached(byte[] points, int later)
	{
		Span<float> f = MemoryMarshal.Cast<byte, float>(points.AsSpan());
		const int each = SoundPointStride / 4;
		for (int at = each; at + each <= f.Length; at += each)
		{
			var key = (new Vector3(f[at], f[at + 1], f[at + 2]), BitConverter.SingleToUInt32Bits(f[at + 3]), BitConverter.SingleToInt32Bits(f[at + 4]));
			bool trace = !_cacheOf.TryGetValue(key, out int e);
			if (trace)
			{
				e = FreeEntry();
				if (_cacheHas[e])
					_cacheOf.Remove(_cacheKey[e]);
				_cacheKey[e] = key;
				_cacheHas[e] = true;
				_cacheOf[key] = e;
			}
			_cacheUsed[e] = _soundRun;
			_cacheBusy[e] = Math.Max(_cacheBusy[e], _soundRun + later);
			f[at + 5] = BitConverter.Int32BitsToSingle(e);
			f[at + 6] = BitConverter.Int32BitsToSingle(trace ? 1 : 0);
		}
	}

	/// The entry asked for the longest ago that nothing reads now.
	private int FreeEntry()
	{
		int best = -1;
		for (int e = 0; e < _cacheUsed.Length; e++)
			if (_cacheBusy[e] < _soundRun && (best < 0 || _cacheUsed[e] < _cacheUsed[best]))
				best = e;
		return best; // (there are many more than three runs' worth: SoundCacheEntries)
	}

	/// How the listener's paths are traced in a run (`_plan`, rcgi_sound.comp EarPlan): kept, and as many of them
	/// traced anew as returned (paths); or in full, from where it is.
	private int PlanEar(Vector3 ear, RCGI.SoundVersion version, SoundSizes sizes)
	{
		bool keep = _earKept && _earVersion == version && _earFrom.DistanceTo(ear) <= EarKeepWithin;
		if (!keep)
		{
			_earKept = true;
			_earFrom = ear;
			_earVersion = version;
			_buildNext = -1;
		}
		else if (_buildNext < 0 && _earFrom.DistanceTo(ear) > EarRebuildAfter)
		{
			_buildNext = 0;
			_buildFrom = ear;
		}
		int from = keep ? _buildNext : -1;
		if (from >= 0)
			_buildNext += SoundBuildStep;
		Span<int> plan = MemoryMarshal.Cast<byte, int>(_plan.AsSpan(0, 16));
		plan[0] = keep ? 1 : 0;
		plan[1] = _earDone;
		plan[2] = from;
		plan[3] = keep ? 0 : 1;
		Span<float> at = MemoryMarshal.Cast<byte, float>(_plan.AsSpan(16, 16));
		at[0] = _buildFrom.X;
		at[1] = _buildFrom.Y;
		at[2] = _buildFrom.Z;
		at[3] = 0f;
		return from >= 0 ? sizes.Sets * sizes.EarPaths : 0;
	}

	private static int SoundCacheEntries(SoundSizes s) => Math.Max(4 * SoundsPerFrame, SoundCacheBytes / (s.SourcePaths * s.Bounces * SpotStride));

	/// The paths of a batch (and every sound's straight lines, after them), into its slot.
	private void Paths(long list, SoundSlot slot, int sounds, int firstTerrain, int earSets, int builds, SoundSizes sizes)
	{
		_rd.ComputeListBindComputePipeline(list, _soundPathPipeline);
		_rd.ComputeListBindUniformSet(list, slot.PathSet, 0);
		DispatchIn(list, GroupsFor((long)earSets * sizes.EarPaths + builds + (long)sounds * (sizes.SourcePaths + sizes.Direct), 64), sounds + 1, firstTerrain, earSets, builds);
	}

	/// A batch whose paths were traced (after a barrier, or in an earlier list): its ways.
	private void Connect(long list, SoundSlot slot, RCGISound.Batch batch, int firstTerrain, SoundSizes sizes)
	{
		Push(batch.Count + 1, firstTerrain);
		_rd.ComputeListBindComputePipeline(list, _soundConnectPipeline);
		_rd.ComputeListBindUniformSet(list, slot.ConnectSet, 0);
		_rd.ComputeListSetPushConstant(list, _push, 16);
		_rd.ComputeListDispatch(list, (uint)GroupsFor(sizes.Ways, 64), (uint)batch.Count, 1);
	}

	/// After its Connect and a barrier: one result per point.
	private void Sum(long list, SoundSlot slot, RCGISound.Batch batch)
	{
		Push(batch.Count + 1, 0);
		_rd.ComputeListBindComputePipeline(list, _soundSumPipeline);
		_rd.ComputeListBindUniformSet(list, slot.SumSet, 0);
		_rd.ComputeListSetPushConstant(list, _push, 16);
		_rd.ComputeListDispatch(list, (uint)(batch.Count + 1), 1, 1);
	}

	private void Push(int points, int firstTerrain)
	{
		Array.Clear(_push);
		BitConverter.TryWriteBytes(_push.AsSpan(0, 4), points);
		BitConverter.TryWriteBytes(_push.AsSpan(4, 4), firstTerrain);
	}

	private void ReadBack(SoundSlot slot, RCGISound.Batch batch) =>
		_rd.BufferGetDataAsync(slot.Results, Callable.From<byte[]>(batch.Answered), 0, (uint)((batch.Count + 1) * SoundResultStride));

	private bool InitSound(SoundSizes s)
	{
		_soundSizes = s;
		string sizes = $"#define SOUND_EAR_PATHS {s.EarPaths}\n#define SOUND_SOURCE_PATHS {s.SourcePaths}\n#define SOUND_BOUNCES {s.Bounces}\n"
			+ $"#define SOUND_PARTNERS {s.Partners}\n#define SOUND_DIRECT {s.Direct}\n#define SOUND_SETS {s.Sets}\n#define SOUND_CANDIDATES {s.Candidates}\n"
			+ $"#define SOUND_BUILD_STEP {SoundBuildStep}\n";
		_soundPathShader = CompileShader("rcgi_sound_paths", sizes + "#define SOUND_PATHS", "rc_common", "core/rcgi_geometry", "sound/rcgi_sound");
		_soundConnectShader = CompileShader("rcgi_sound_connect", sizes + "#define SOUND_CONNECT", "rc_common", "core/rcgi_geometry", "sound/rcgi_sound");
		_soundSumShader = CompileShader("rcgi_sound_sum", sizes + "#define SOUND_SUM", "sound/rcgi_sound");
		if (!_soundPathShader.IsValid || !_soundConnectShader.IsValid || !_soundSumShader.IsValid)
			return false;
		_soundPathPipeline = _rd.ComputePipelineCreate(_soundPathShader);
		_soundConnectPipeline = _rd.ComputePipelineCreate(_soundConnectShader);
		_soundSumPipeline = _rd.ComputePipelineCreate(_soundSumShader);
		const int points = SoundsPerFrame + 1;
		uint earSpots = (uint)(s.Sets * s.EarPaths * s.Bounces * SpotStride);
		foreach (SoundSlot slot in _soundSlots)
		{
			slot.Points = _rd.StorageBufferCreate(points * SoundPointStride);
			slot.Spots = _rd.StorageBufferCreate(earSpots); // the ear's paths of every set
			slot.Ways = _rd.StorageBufferCreate((uint)(SoundsPerFrame * s.Ways * WayStride));
			slot.Results = _rd.StorageBufferCreate(points * SoundResultStride);
			slot.Plan = _rd.StorageBufferCreate((uint)_plan.Length);
			slot.Pending = null;
		}
		int entries = SoundCacheEntries(s);
		_soundCache = _rd.StorageBufferCreate((uint)(entries * s.SourcePaths * s.Bounces * SpotStride));
		_earStore = _rd.StorageBufferCreate(2 * earSpots);
		_cacheOf.Clear();
		_cacheKey = new (Vector3, uint, int)[entries];
		_cacheHas = new bool[entries];
		_cacheUsed = new long[entries];
		_cacheBusy = new long[entries];
		_earKept = false;
		_buildNext = -1;
		_earBuilding = false;
		return true;
	}

	/// Render thread: everything of the sound's own, for InitSound to make it again (the primitives' buffer stays).
	private void FreeSound()
	{
		foreach (Rid rid in SoundRids())
			if (rid.IsValid && rid != _soundPrimBuffer)
				_rd.FreeRid(rid);
		_soundPathPipeline = _soundConnectPipeline = _soundSumPipeline = default;
		_soundPathShader = _soundConnectShader = _soundSumShader = default;
		foreach (SoundSlot slot in _soundSlots)
		{
			slot.Points = slot.Spots = slot.Ways = slot.Results = slot.Plan = slot.PathSet = slot.ConnectSet = slot.SumSet = default;
			slot.Pending = null; // (its answer never comes: the sounds trace it again)
		}
		_soundCache = _earStore = default;
		_cacheOf.Clear();
		_earKept = false;
		_buildNext = -1;
	}

	/// Remade when a buffer they use was replaced (RD freed them with it).
	private void MakeSoundSets()
	{
		foreach (SoundSlot slot in _soundSlots)
		{
			if (!slot.SumSet.IsValid)
				slot.SumSet = _rd.UniformSetCreate([Ssbo(40, slot.Points), Ssbo(41, slot.Spots), Ssbo(42, slot.Ways), Ssbo(43, slot.Results), Ssbo(45, _soundCache)],
					_soundSumShader, 0);
			if (!slot.PathSet.IsValid || !_rd.UniformSetIsValid(slot.PathSet))
			{
				var all = Scene(slot);
				all.Add(Ssbo(46, _earStore));
				all.Add(Ssbo(47, slot.Plan));
				slot.PathSet = _rd.UniformSetCreate(all, _soundPathShader, 0);
			}
			if (!slot.ConnectSet.IsValid || !_rd.UniformSetIsValid(slot.ConnectSet))
				slot.ConnectSet = _rd.UniformSetCreate(Scene(slot), _soundConnectShader, 0);
		}
		Godot.Collections.Array<RDUniform> Scene(SoundSlot slot)
		{
			var parameters = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
			parameters.AddId(_paramsBuffer);
			var textures = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 37 };
			textures.AddId(_texSampler);
			textures.AddId(_texAtlas);
			return
			[
				parameters, Ssbo(1, _boxBuffer), Ssbo(5, _cascadeBuffer), Ssbo(6, _probeDataBuffer), Ssbo(15, _bvhBuffer), Ssbo(16, _bvhPrimBuffer),
				Ssbo(19, _instanceBuffer), Ssbo(20, _blasBuffer), Ssbo(21, _triBuffer), Ssbo(23, _hitPageBuffer), Ssbo(25, _terrainBuffer),
				Ssbo(26, _terrainHeightBuffer), Ssbo(29, _tbvhBuffer), Ssbo(30, _tbvhPrimBuffer), textures,
				Ssbo(40, slot.Points), Ssbo(41, slot.Spots), Ssbo(42, slot.Ways), Ssbo(44, _soundPrimBuffer), Ssbo(45, _soundCache),
			];
		}
	}

	private ulong _soundTimestampRead;

	/// Render thread: the last captured frame's sound time, if it had any.
	private void ReadSoundTimestamps()
	{
		ulong begin = 0, end = 0;
		uint count = _rd.GetCapturedTimestampsCount();
		for (uint i = 0; i < count; i++)
			switch (_rd.GetCapturedTimestampName(i))
			{
				case "sound_begin": begin = _rd.GetCapturedTimestampGpuTime(i); break;
				case "sound_end": end = _rd.GetCapturedTimestampGpuTime(i); break;
			}
		if (begin == _soundTimestampRead)
			return; // (read already)
		_soundTimestampRead = begin;
		if (begin != 0 && end >= begin)
			_gpuSoundMs = Mathf.Lerp(_gpuSoundMs, (end - begin) / 1e6f, TimingSmoothing);
	}

	/// Sets first, then pipelines, shaders and buffers (AllRids frees in this order).
	private Rid[] SoundRids() =>
	[
		.. SlotRids(s => s.PathSet), .. SlotRids(s => s.ConnectSet), .. SlotRids(s => s.SumSet),
		_soundPathPipeline, _soundConnectPipeline, _soundSumPipeline, _soundPathShader, _soundConnectShader, _soundSumShader,
		.. SlotRids(s => s.Points), .. SlotRids(s => s.Spots), .. SlotRids(s => s.Ways), .. SlotRids(s => s.Results), .. SlotRids(s => s.Plan),
		_soundCache, _earStore, _soundPrimBuffer,
	];

	private Rid[] SlotRids(Func<SoundSlot, Rid> rid) => [rid(_soundSlots[0]), rid(_soundSlots[1]), rid(_soundSlots[2])];
}
