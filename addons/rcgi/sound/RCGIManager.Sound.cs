using Godot;
using System;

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
		RCGI.AudioRayQualityLevel.Low => new SoundSizes(64, 32, 8, 2, 16, 32, 16),
		RCGI.AudioRayQualityLevel.Medium => new SoundSizes(128, 64, 8, 2, 16, 32, 16),
		RCGI.AudioRayQualityLevel.High => new SoundSizes(256, 128, 8, 2, 16, 32, 8),
		_ => new SoundSizes(512, 256, 8, 2, 16, 32, 4),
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
	private Rid _soundSumShader, _soundSumPipeline, _soundSumSet;
	private Rid _soundPointBuffer, _soundSpotBuffer, _soundWayBuffer, _soundResultBuffer, _soundPrimBuffer;
	private uint _soundPrimCap;
	private SoundSizes _soundSizes; // render thread: what the shaders and buffers are made for
	private bool _soundFailed;
	private bool _soundSpotsEmpty = true;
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
		RCGISound.Batch query = RCGISound.inst.NextQuery(budget / (sizes.EarRays + sizes.RaysPerSound), sizes.Sets, QueryEar(sizes));
		_soundLastRun = drawn;
		_soundLastRunTime = time;
		// (as long as one run takes, on the frames that run one)
		_gpuSoundMsFrame = Mathf.Lerp(_gpuSoundMsFrame, batch == null && query == null ? 0f : _gpuSoundMs, TimingSmoothing);
		if (batch == null && query == null)
			return;
		byte[] upload = ReferenceEquals(prims, _sentSoundPrims) ? null : prims;
		_sentSoundPrims = prims;
		int terrains = _soundFirstTerrain;
		RenderThread(() => TraceSound(batch, query, upload, terrains, sizes));
	}

	/// Where a hearing query's ear has its paths (rcgi_sound.comp pc.info.w): after the listener's and the sounds'.
	private static int QueryEar(SoundSizes s) => s.Sets * s.EarPaths + SoundsPerFrame * s.SourcePaths;

	private void TraceSound(RCGISound.Batch batch, RCGISound.Batch query, byte[] prims, int firstTerrain, SoundSizes sizes)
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
		if (batch != null)
		{
			// The ear's paths of every set are kept: all anew when they are from somewhere else (or none are there yet).
			int earSets = batch.Fresh || _soundSpotsEmpty ? sizes.Sets : batch.EarSets;
			_soundSpotsEmpty = false;
			TraceBatch(batch, firstTerrain, earSets, 0, sizes);
		}
		// (its ear is somewhere else every time: all its sets anew)
		if (query != null)
			TraceBatch(query, firstTerrain, query.EarSets, QueryEar(sizes), sizes);
		_rd.CaptureTimestamp("sound_end");
	}

	/// The three passes for one batch, its answers read back. `earSets`: how many of the ear's sets to trace anew,
	/// `ear`: where its paths are (rcgi_sound.comp pc.info.w).
	private void TraceBatch(RCGISound.Batch batch, int firstTerrain, int earSets, int ear, SoundSizes sizes)
	{
		_rd.BufferUpdate(_soundPointBuffer, 0, (uint)batch.Points.Length, batch.Points);
		int sounds = batch.Count;
		long list = BeginList(_soundPathPipeline, _soundPathSet);
		// (the paths, then every sound's straight lines)
		DispatchIn(list, GroupsFor((long)earSets * sizes.EarPaths + (long)sounds * (sizes.SourcePaths + sizes.Direct), 64), sounds + 1, firstTerrain, earSets, ear);
		_rd.ComputeListAddBarrier(list);
		_rd.ComputeListBindComputePipeline(list, _soundConnectPipeline);
		_rd.ComputeListBindUniformSet(list, _soundConnectSet, 0);
		_rd.ComputeListSetPushConstant(list, _push, 16);
		_rd.ComputeListDispatch(list, (uint)GroupsFor(sizes.Ways, 64), (uint)sounds, 1);
		_rd.ComputeListAddBarrier(list);
		_rd.ComputeListBindComputePipeline(list, _soundSumPipeline);
		_rd.ComputeListBindUniformSet(list, _soundSumSet, 0);
		_rd.ComputeListSetPushConstant(list, _push, 16);
		_rd.ComputeListDispatch(list, (uint)(sounds + 1), 1, 1);
		_rd.ComputeListEnd();
		_rd.BufferGetDataAsync(_soundResultBuffer, Callable.From<byte[]>(batch.Answered), 0, (uint)((sounds + 1) * SoundResultStride));
	}

	private bool InitSound(SoundSizes s)
	{
		_soundSizes = s;
		_soundSpotsEmpty = true;
		string sizes = $"#define SOUND_EAR_PATHS {s.EarPaths}\n#define SOUND_SOURCE_PATHS {s.SourcePaths}\n#define SOUND_BOUNCES {s.Bounces}\n"
			+ $"#define SOUND_PARTNERS {s.Partners}\n#define SOUND_DIRECT {s.Direct}\n#define SOUND_SETS {s.Sets}\n#define SOUND_CANDIDATES {s.Candidates}\n";
		_soundPathShader = CompileShader("rcgi_sound_paths", sizes + "#define SOUND_PATHS", "rc_common", "core/rcgi_geometry", "sound/rcgi_sound");
		_soundConnectShader = CompileShader("rcgi_sound_connect", sizes + "#define SOUND_CONNECT", "rc_common", "core/rcgi_geometry", "sound/rcgi_sound");
		_soundSumShader = CompileShader("rcgi_sound_sum", sizes + "#define SOUND_SUM", "sound/rcgi_sound");
		if (!_soundPathShader.IsValid || !_soundConnectShader.IsValid || !_soundSumShader.IsValid)
			return false;
		_soundPathPipeline = _rd.ComputePipelineCreate(_soundPathShader);
		_soundConnectPipeline = _rd.ComputePipelineCreate(_soundConnectShader);
		_soundSumPipeline = _rd.ComputePipelineCreate(_soundSumShader);
		const int points = SoundsPerFrame + 1;
		_soundPointBuffer = _rd.StorageBufferCreate(points * SoundPointStride);
		// the listener's, the sounds', and a hearing query's ear's (QueryEar)
		_soundSpotBuffer = _rd.StorageBufferCreate((uint)((QueryEar(s) + s.Sets * s.EarPaths) * s.Bounces * SpotStride));
		_soundWayBuffer = _rd.StorageBufferCreate((uint)(SoundsPerFrame * s.Ways * WayStride));
		_soundResultBuffer = _rd.StorageBufferCreate(points * SoundResultStride);
		return true;
	}

	/// Render thread: everything of the sound's own, for InitSound to make it again (the primitives' buffer stays).
	private void FreeSound()
	{
		foreach (Rid rid in SoundRids())
			if (rid.IsValid && rid != _soundPrimBuffer)
				_rd.FreeRid(rid);
		_soundPathSet = _soundConnectSet = _soundSumSet = default;
		_soundPathPipeline = _soundConnectPipeline = _soundSumPipeline = default;
		_soundPathShader = _soundConnectShader = _soundSumShader = default;
		_soundPointBuffer = _soundSpotBuffer = _soundWayBuffer = _soundResultBuffer = default;
	}

	/// Remade when a buffer they use was replaced (RD freed them with it).
	private void MakeSoundSets()
	{
		if (!_soundSumSet.IsValid)
			_soundSumSet = _rd.UniformSetCreate([Ssbo(40, _soundPointBuffer), Ssbo(41, _soundSpotBuffer), Ssbo(42, _soundWayBuffer),
				Ssbo(43, _soundResultBuffer)], _soundSumShader, 0);
		Godot.Collections.Array<RDUniform> Scene(params RDUniform[] own)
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
				Ssbo(40, _soundPointBuffer), Ssbo(41, _soundSpotBuffer), Ssbo(44, _soundPrimBuffer), .. own,
			];
		}
		if (!_soundPathSet.IsValid || !_rd.UniformSetIsValid(_soundPathSet))
			_soundPathSet = _rd.UniformSetCreate(Scene(Ssbo(42, _soundWayBuffer)), _soundPathShader, 0);
		if (!_soundConnectSet.IsValid || !_rd.UniformSetIsValid(_soundConnectSet))
			_soundConnectSet = _rd.UniformSetCreate(Scene(Ssbo(42, _soundWayBuffer)), _soundConnectShader, 0);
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
		_soundPathSet, _soundConnectSet, _soundSumSet, _soundPathPipeline, _soundConnectPipeline, _soundSumPipeline,
		_soundPathShader, _soundConnectShader, _soundSumShader,
		_soundPointBuffer, _soundSpotBuffer, _soundWayBuffer, _soundResultBuffer, _soundPrimBuffer,
	];
}
