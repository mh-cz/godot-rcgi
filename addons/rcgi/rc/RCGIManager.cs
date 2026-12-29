using Godot;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Threading;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using RDUniforms = Godot.Collections.Array<Godot.RDUniform>;

/// World-space 3D Radiance Cascades over any number of RCGIVolume regions. Boxes, lights and level
/// materials come from the RCGI node.
///
/// Each region has its own cascade stack: level l has cell-centred probes with spacing
/// region.ProbeSpacing * 2^l and (DirectionResolution * 2^l)^2 directions (octahedral), rays over
/// [I * (S^l - 1)/(S - 1), I * (S^(l+1) - 1)/(S - 1)] with I = IntervalFactor * region spacing and
/// S = IntervalScale. Every (region, level) pair is one "cascade entry"; all entries share the GPU
/// buffers. Rays trace against the whole level, so small regions still see distant light, and bounce
/// light at ray hits is looked up in whichever region contains the hit, so light passes between regions.
///
/// Every frame: refresh cached data where needed, pick 4x4x4 probe bricks within RayBudget (changed areas
/// first, then the most overdue by camera distance), and for just those probes trace, merge each region
/// from its top level down (raw + far light into a separate merged buffer), and update level-0 irradiance
/// for the materials. Rays are fixed (no jitter, no history needed): noise-free, responds the next frame.
///
/// Light-leak counter-measures:
///   - level-0 probes are moved out of geometry at load (CPU, box distance field); probes still inside,
///     or too far from any surface to be used, are disabled and skipped by every pass;
///   - each level-0 probe has a VisibilityResolution^2 hit-distance map used at shading to reject probes
///     behind walls (traced at start, spread over frames, then refreshed only near moved boxes);
///   - merging ignores upper probes the lower probe can't see (links) and, per direction, those whose ray
///     start is behind a wall from this ray's end (parallax). Both are cached masks, computed at start
///     (spread over frames) and recomputed only near boxes that moved.
/// Regions come and go while running (streaming: RCGIManager.Regions); box transforms, lights and emission are live.
[Tool] // runs in the editor for RCGI's editor preview; does nothing until RCGI attaches it
public partial class RCGIManager : Node
{
	private const int ProbeDataWidth = 1024; // must match RC_PROBE_DATA_WIDTH in rc_sample.gdshaderinc
	private const int MaxTextureSize = 16384;
	private const int ParamsFloats = 44 + RCGI.SkyMapFloats; // 11 vec4 + the sky map
	private const int MaxGroupsX = 65535;
	private const int BrickSize = 4;
	private const float TopRayLength = 10000f; // "infinite" interval end of each region's top level

	// All settings live on RCGI (the one node users add; it starts this manager). The probe layout
	// is copied once at start: buffers and shaders are built for it.
	public int Cascades { get; private set; }
	public int DirectionResolution { get; private set; }
	/// Irradiance atlas tile size (rc_common RC_IRR): at least 8, so surfaces read light from close to
	/// their own normal even with few probe directions.
	public int IrradianceResolution => Math.Max(DirectionResolution, 8);
	public float IntervalFactor { get; private set; }
	public float IntervalScale { get; private set; }
	public int VisibilityResolution { get; private set; }
	public float Clearance { get; private set; }
	public float MaxRelocation { get; private set; }
	public RCGI.ProbesInGeometryMode ProbesInGeometry { get; private set; }
	public float FarFromSurface { get; private set; }
	public float KeepAboveFloor { get; private set; }
	public float EmissiveClearance { get; private set; }

	// Runtime settings live on RCGI (Radiance Cascades group); these forward to it.
	public bool UseVisibility { get => Scene?.UseVisibility ?? true; set { if (Scene != null) Scene.UseVisibility = value; } }
	public bool SmoothVisibility { get => Scene?.SmoothVisibility ?? true; set { if (Scene != null) Scene.SmoothVisibility = value; } }
	public bool UseMergeLinks { get => Scene?.UseMergeLinks ?? true; set { if (Scene != null) Scene.UseMergeLinks = value; } }
	public bool UseMergeParallax { get => Scene?.UseMergeParallax ?? true; set { if (Scene != null) Scene.UseMergeParallax = value; } }
	/// Effective count: RCGI's -1 (default) = every merge (Cascades - 1).
	public int MergeParallaxCascades
	{
		get
		{
			int v = Scene?.MergeParallaxCascades ?? -1;
			return v < 0 ? Math.Max(Cascades - 1, 0) : v;
		}
		set { if (Scene != null) Scene.MergeParallaxCascades = value; }
	}
	public bool BounceFromBaseRegion { get => Scene?.BounceFromBaseRegion ?? true; set { if (Scene != null) Scene.BounceFromBaseRegion = value; } }
	public int RayBudget { get => Scene?.RayBudget ?? 1_000_000; set { if (Scene != null) Scene.RayBudget = value; } }
	public float DistanceFalloff { get => Scene?.DistanceFalloff ?? 16f; set { if (Scene != null) Scene.DistanceFalloff = value; } }
	public float OffViewSlowdown => Scene?.OffViewSlowdown ?? 2f;
	public float ViewNear => Scene?.ViewNear ?? 4f;
	public bool SleepWhenSettled { get => Scene?.SleepWhenSettled ?? true; set { if (Scene != null) Scene.SleepWhenSettled = value; } }
	public int SettleUpdates { get => Scene?.SettleUpdates ?? 4; set { if (Scene != null) Scene.SettleUpdates = value; } }
	public float Gamma => Scene?.Gamma ?? 1f;
	public float Energy { get => Scene?.Energy ?? 1.5f; set { if (Scene != null) Scene.Energy = value; } }
	// SingleBounce: no light from the probes at ray hits (rc_scene bounce_light scales it by this).
	public float ColorBleed => Mathf.Clamp(Scene?.ColorBleed ?? 0.5f, 0f, 1f);
	public float BounceIntensity => Mathf.Max(Scene?.BounceIntensity ?? 1f, 0f);
	public float BounceEnergy { get => Scene == null ? 2f : Scene.SingleBounce ? 0f : Scene.BounceEnergy; set { if (Scene != null) Scene.BounceEnergy = value; } }
	private bool SingleBounce => Scene?.SingleBounce ?? false;
	public float NormalBias { get => Scene?.NormalBias ?? 0.25f; set { if (Scene != null) Scene.NormalBias = value; } }
	public float ViewBias { get => Scene?.ViewBias ?? 0.25f; set { if (Scene != null) Scene.ViewBias = value; } }
	public float SkeletonMeshClearance { get => Scene?.SkeletonMeshClearance ?? 0.5f; set { if (Scene != null) Scene.SkeletonMeshClearance = value; } }
	public float SkeletonMeshReach { get => Scene?.SkeletonMeshReach ?? 4f; set { if (Scene != null) Scene.SkeletonMeshReach = value; } }
	public int MovingSettleUpdates { get => Scene?.MovingSettleUpdates ?? 1; set { if (Scene != null) Scene.MovingSettleUpdates = value; } }
	public float DynamicLightReach { get => Scene?.DynamicLightReach ?? 6f; set { if (Scene != null) Scene.DynamicLightReach = value; } }
	public float VisibilityRange { get => Scene?.VisibilityRange ?? 2f; set { if (Scene != null) Scene.VisibilityRange = value; } }
	public int VisibilityProbesPerFrame { get => Scene?.VisibilityProbesPerFrame ?? 8192; set { if (Scene != null) Scene.VisibilityProbesPerFrame = value; } }
	public int[] UpdateIntervals { get => Scene?.UpdateIntervals ?? [1, 2, 4, 8]; set { if (Scene != null) Scene.UpdateIntervals = value; } }
	public int MaskRaysPerFrame { get => Scene?.MaskRaysPerFrame ?? 262144; set { if (Scene != null) Scene.MaskRaysPerFrame = value; } }
	public float BounceWakeDistance { get => Scene?.BounceWakeDistance ?? 8f; set { if (Scene != null) Scene.BounceWakeDistance = value; } }
	public float SmallObjectSize { get => Scene?.SmallObjectSize ?? 2.5f; set { if (Scene != null) Scene.SmallObjectSize = value; } }
	public float SmallObjectReach { get => Scene?.SmallObjectReach ?? 12f; set { if (Scene != null) Scene.SmallObjectReach = value; } }
	public int MergeBudget { get => Scene?.MergeBudget ?? 500_000; set { if (Scene != null) Scene.MergeBudget = value; } }
	public int SkeletonMeshRayBudget { get => Scene?.SkeletonMeshRayBudget ?? 300_000; set { if (Scene != null) Scene.SkeletonMeshRayBudget = value; } }
	public int SkeletonMeshMergeBudget { get => Scene?.SkeletonMeshMergeBudget ?? 300_000; set { if (Scene != null) Scene.SkeletonMeshMergeBudget = value; } }
	public int MovingObjectRayBudget => Scene?.MovingObjectRayBudget ?? 300_000;
	public int MovingObjectMergeBudget => Scene?.MovingObjectMergeBudget ?? 300_000;
	public float MovingUpdateRate { get => Scene?.MovingUpdateRate ?? 30f; set { if (Scene != null) Scene.MovingUpdateRate = value; } }
	public float RelightCost { get => Scene?.RelightCost ?? 0.6f; set { if (Scene != null) Scene.RelightCost = value; } }
	public float BounceCost { get => Scene?.BounceCost ?? 0.3f; set { if (Scene != null) Scene.BounceCost = value; } }
	public float BackfaceThreshold { get => Scene?.BackfaceThreshold ?? 0.25f; set { if (Scene != null) Scene.BackfaceThreshold = value; } }

	private bool _enabled = true;
	/// Radiance Cascades on/off at runtime (debug HUD). Off = the materials fall back to the engine's
	/// ambient light. RCGI.GiEnabled is the user-facing switch.
	public bool Enabled
	{
		get => _enabled;
		set { JoinFrame(); _enabled = value; ApplyMode(); }
	}

	/// Streaming (RCGI.LoadDistance, RCGIVolume.FollowCamera): the volumes this manager builds and
	/// the box each one covers; null = every volume at its own box.
	public Dictionary<RCGIVolume, Aabb> Layout;
	/// The volumes it was built with.
	public HashSet<RCGIVolume> BuiltVolumes { get; } = [];
	/// Drives the materials (material parameters, Mode). A streaming rebuild runs inactive next to the
	/// active manager until it is Warm, then takes over (Activate) and the old one is freed.
	public bool Active = true;
	/// Lays the probes out on background threads though it is Active (RCGI.LoadBudget); lights nothing until it has Started.
	public bool Background;
	/// Its start is over: laid out and on the GPU, it lights the scene from the next frame on (or it can't:
	/// no RenderingDevice, a shader that doesn't compile).
	public bool Started => _gpuTried;
	private volatile bool _gpuTried;
	/// Startup work done: probe layout, visibility maps, merge masks, the first full trace, and bounce
	/// light mostly settled (or 3 s). An inactive manager is ready to take over.
	public bool Warm => _layoutOk && _gpuReady && _gpuFrames >= 8 && VisibilityPending == 0 && MaskPending == 0
		&& BricksWaiting == 0 && MergesWaiting == 0 && (BricksAwake * 4 <= _bricks.Count || _gpuFrames >= 180);
	/// The layout couldn't be built (no volumes, too many rays...): nothing will ever be Warm.
	public bool Failed => !_layoutOk && _setupTask == null;
	private int _gpuFrames;
	private System.Threading.Tasks.Task _setupTask;

	private bool _frozen;

	/// Origin shift (RCGI.ShiftOrigin): stops updating and moves what the materials sample by
	/// `offset`, so the lighting stays on the moved world until a manager built at the new coordinates
	/// takes over.
	public void FreezeShifted(Vector3 offset)
	{
		JoinFrame();
		_frozen = true;
		for (int r = 0; r < Math.Min(_regions.Count, MaxRegions); r++)
			foreach (int row in new[] { 0, 4, 8 }) // min, max, level-0 origin (PackRegionTexture)
				for (int k = 0; k < 3; k++)
					_regionTable[r * 16 + row + k] += offset[k];
		if (Active && _regionTable.Length > 0)
			_scene.SetMaterialParam(RCGISN.rc_region_table, _regionTable);
	}

	/// Blocks until a background probe layout finished (it reads the scene's static data).
	public void WaitForSetup() => _setupTask?.Wait();

	public void Activate()
	{
		JoinFrame();
		Active = true;
		UpdateMaterialParams();
		_appliedTuning = TuningSignature();
		ApplyMode();
	}

	public int RegionCount => _regions.Count;
	public int ProbeCount0 { get; private set; }
	public int ActiveProbes0 { get; private set; }
	public int MovedProbes0 { get; private set; }
	public int VisibilityPending => _visQueue.Count;
	public long TotalRays { get; private set; }
	/// Rays updated this frame by the trace pass, all modes (cost-weighted, they fit RayBudget).
	public long RaysPerFrame { get; private set; }
	/// This frame's rays by update mode: full trace / relight (cached hit) / bounce only (cached hit + direct).
	public long RaysFullPerFrame { get; private set; }
	public long RaysRelitPerFrame { get; private set; }
	public long RaysBouncedPerFrame { get; private set; }
	/// Bricks that were due (or changed) but didn't fit in this frame's budget.
	public int BricksWaiting { get; private set; }
	/// Bricks that are changed or have bounce generations pending (all bricks when not sleeping).
	public int BricksAwake { get; private set; }
	/// Probe directions re-merged this frame without re-tracing.
	public long RaysMergedPerFrame { get; private set; }
	/// Bricks waiting for a re-merge that didn't fit in MergeBudget.
	public int MergesWaiting { get; private set; }
	public int MaskPending
	{
		get
		{
			int n = _movingMaskQueue.Count;
			foreach (Queue<int> q in _maskQueue)
				if (q != null)
					n += q.Count;
			return n;
		}
	}
	public float GpuPrepMs => _gpuPrepMs;
	public float GpuTraceMs => _gpuTraceMs;
	public float GpuMergeMs => _gpuMergeMs;
	public float GpuIrradianceMs => _gpuIrrMs;
	public float GpuTotalMs => _gpuPrepMs + _gpuTraceMs + _gpuMergeMs + _gpuIrrMs;
	/// The GI's per-frame update on its worker thread (RCGIManager.Frame.cs).
	public float CpuMs { get; private set; }
	/// Main-thread time per frame: reading the scene (CaptureInputs), waiting for the worker, submitting.
	public float CpuMainMs { get; private set; }
	/// CpuMs split: change detection (+ visibility / mask queues), work-list scheduling (incl. merges and
	/// bounce wake-ups), packing (lights, boxes, params). Smoothed like CpuMs.
	public float CpuDetectMs { get; private set; }
	public float CpuScheduleMs { get; private set; }
	public float CpuPackMs { get; private set; }

	private volatile float _gpuPrepMs, _gpuTraceMs, _gpuMergeMs, _gpuIrrMs;
	private ulong _lastFramesDrawn = ulong.MaxValue;
	private const float TimingSmoothing = 0.1f;

	private sealed class RegionInfo
	{
		public RCGIVolume Node;
		public string Name; // copies: the layout may be built on a worker thread
		public int Priority;
		public Vector3 Min, Max;
		public float Spacing;
		public float Blend;
		public int FirstEntry; // level-0 entry; level l is FirstEntry + l
		public bool Scrolls; // follows the camera (RCGIVolume.FollowCamera): ScrollRegions moves it in place
		public Aabb Box; // the box it was built for (Layout): a different wanted box replaces the region
	}

	/// One cascade level of one region.
	private struct Entry
	{
		public Vector3 Origin;
		public float Spacing;
		public Vector3I Counts;
		public int DirRes;
		public float TStart, TEnd;
		public int BrickOffset; // first entry of its bricks in the brick ray table (AllocateRays)
		public int LinkOffset;
		public int ProbeCount;
		public int Level, Region, Upper; // Upper = next coarser entry of the region, -1 at the top
		public int PdOffset; // first global level-0 probe (level 0 only)
		// Camera-following regions (RCGIVolume.FollowCamera) scroll: Origin moves in whole bricks and
		// probe data stays where it is, at storage = (logical + Wrap) mod Counts (rc_common c_probe_index).
		public Vector3I Wrap;
		public Vector3I Base; // world grid coords (in this level's spacing) of logical probe (0,0,0)
		public int ScrollEpoch; // counts layout changes of this entry slot (region added / removed): older placement jobs are stale
		public int Dirs => DirRes * DirRes;
		public Vector3I BrickCounts => new((Counts.X + BrickSize - 1) / BrickSize, (Counts.Y + BrickSize - 1) / BrickSize,
			(Counts.Z + BrickSize - 1) / BrickSize);
		public bool IsTop => Upper < 0;

		/// Logical (position) coords of storage probe index i.
		public Vector3I Logical(int i) => PosMod(new Vector3I(i % Counts.X, i / Counts.X % Counts.Y, i / (Counts.X * Counts.Y)) - Wrap, Counts);
		/// Storage probe index of logical coords p (0 <= p < Counts).
		public int Index(Vector3I p)
		{
			Vector3I sc = PosMod(p + Wrap, Counts);
			return sc.X + Counts.X * (sc.Y + Counts.Y * sc.Z);
		}
		/// Logical brick coords of storage brick coords (and back: StorageBrick).
		public Vector3I LogicalBrick(Vector3I storage) => PosMod(storage - Wrap / BrickSize, BrickCounts);
		public Vector3I StorageBrick(Vector3I logical) => PosMod(logical + Wrap / BrickSize, BrickCounts);
	}

	private static Vector3I PosMod(Vector3I a, Vector3I n) =>
		new(((a.X % n.X) + n.X) % n.X, ((a.Y % n.Y) + n.Y) % n.Y, ((a.Z % n.Z) + n.Z) % n.Z);

	private sealed class Brick
	{
		public int Entry;
		public Vector3I Coord; // position in its entry's brick grid
		public ulong RelitFrame = ulong.MaxValue; // last frame traced in ModeFull / ModeRelight (emitter light redone)
		public bool EmitterDirty; // level 0: emitter light to recompute at its next merge (MarkEmitterChanged)
		public int MergeWait; // frames a flagged re-merge has been waiting for MergeBudget (ScheduleMerges)
		public int[] Probes;
		public long Cost; // rays
		public Aabb Bounds;
		public ulong LastUpdate;
		public ulong MergedFrame; // last frame its merge (and at level 0 its irradiance update) ran
		public Brick[] Neighbours; // the 3x3x3 bricks around it by position (null = rebuild; NeighbourIndex)
		public bool Added; // added while running (AddBrick), not at load
		// Moving work (things that move: skeleton meshes, moving objects, moving lights; paced by
		// MovingUpdateRate): OtherWork = something else asked this brick for its next update (load, static
		// changes, wakes and merges from such updates; cleared when that update runs); MovingSource = its
		// last update was moving work only, so the wakes and merges it causes are too. MoverWork /
		// MoverSource: the same for moving objects and lights - moving work without them is skeleton meshes'
		// alone, which also stays within SkeletonMeshRayBudget / SkeletonMeshMergeBudget.
		// LightWork / LightSource: a moving light is part of it (not held to MovingObjectRayBudget).
		public bool OtherWork = true, MovingSource, MoverWork, MoverSource, LightWork, LightSource;
		public bool MovingChanged; // Changed by something moving (settles in MovingSettleUpdates unless also StaticChange)
		public ulong MovingFrame; // last frame a moving thing's change reached it (marked, merged from, woken by): ReadBrickChanges
		public bool Changed; // something near it changed: update first
		public int Pending; // bounce generations still to run (0 = asleep, when SleepWhenSettled)
		public int Level0Slot = -1; // level 0: index in _level0Bricks / the brick change buffer
		public int Mode = ModeBounce; // cheapest trace mode that covers what changed (ModeFull/Relight/Bounce)
		public int MergeGen; // > 0: re-merge needed (an upper level or its merge masks changed); generation
		public int UpdateGen; // generation of this frame's trace
		public ulong TracedFrame = ulong.MaxValue;
		public Brick[] Below = []; // next-lower level's bricks that merge from this one
		public Brick[] Wakes; // level 0: bricks a bounce change here wakes (built lazily, see WakeForBounce)
		public float CamDist;
		public int Stamp; // de-duplication in hash queries
		public bool StaticChange; // changed by something static (door, lamp, setting): full SettleUpdates
		// New ground of a camera-following region (ScrollEntry): its light is filled in, the world didn't
		// change. For 2 s (ScrollSettleTicks; from scrolling in, or its probes coming on) its bounce wakes reach
		// only other new ground (IsScrollNew); a real change here (MarkBrick) ends it.
		public bool ScrollNew;
		public long ScrollTicks; // when it last became new ground (Stopwatch)
		// RealChain: its last trace was part of a real change's bounce (StaticChange, or woken by such a trace -
		// RealWoken): while a camera volume scrolls, only those keep settling past SettleUpdates (ReadBrickChanges).
		public bool RealChain, RealWoken;
	}


	// rc_trace.comp update modes (push constant w): what a brick's rays recompute.
	private const int ModeFull = 0; // geometry moved: BVH traversal + direct + bounce
	private const int ModeRelight = 1; // lights / emission changed: cached hit + direct + bounce
	private const int ModeBounce = 2; // only bounce changed: cached hit + cached direct + bounce
	private const int ModeCount = 3;

	private RCGI _scene;
	private readonly List<RegionInfo> _regions = [];
	private Entry[] _entries = [];
	private int _tilesPerRow = 1, _rows = 1; // irradiance / visibility atlas layout (active probes only)
	private int _linkCount;
	private bool _layoutOk = true;
	private float[] _probeData = []; // per global level-0 probe: offset.xyz, slot + 1

	// Visibility-map refresh queue (global level-0 probes) + box change tracking.
	private readonly Queue<int> _visQueue = new();
	private bool[] _visPending = [];
	private Transform3D[] _prevBoxTransform;
	private bool[] _prevBoxVisible;

	// Merge-mask (links + parallax) refresh queues, one per non-top entry (null for top entries).
	private Queue<int>[] _maskQueue = [];
	private readonly Queue<(int Entry, int Probe)> _movingMaskQueue = new(); // MaskQueuedMoving ones; stale if _maskPending says otherwise
	private byte[][] _maskPending = []; // per probe: MaskQueued / MaskQueuedMoving, 0 = not queued
	private ulong _frame;

	// Update bricks (4x4x4 probe blocks per entry, listing only active probes).
	private readonly List<Brick> _bricks = [];
	private List<Brick>[] _bricksByEntry = [];
	private float[] _prevLightSig;
	private float[] _prevSunSig;
	private float[] _prevSettingsSig;
	private int _workListCapacity;
	private int _uploadedGeometryVersion = -1, _uploadedBlasVersion = -1;
	private Color[] _prevBoxAlbedo, _prevBoxEmission;
	private float _levelExtent = 100f; // diagonal of all regions (sun-shadow sweep length)
	private Brick[][] _brickOfProbe = []; // per entry: probe -> brick (null = inactive)
	private readonly BrickHash _brickHash = new();

	/// Spatial lookup of bricks: each brick size (spacing x 4 of some region level) has its own grid with
	/// cells that size, so a brick sits in at most 8 cells and a query visits each grid at its own
	/// resolution. (One grid of 4 m cells put a coarse camera volume's 96 m bricks into thousands of cells:
	/// every lookup near them waded through long lists, tens of ms per scroll.) Queries may report a brick
	/// more than once. Thread-safe for concurrent queries (no writes meanwhile).
	private sealed class BrickHash
	{
		private readonly List<float> _sizes = [];
		private readonly Dictionary<(int Grid, Vector3I Cell), List<Brick>> _cells = [];

		public void Clear()
		{
			_sizes.Clear();
			_cells.Clear();
		}

		private int GridOf(float size)
		{
			for (int g = 0; g < _sizes.Count; g++)
				if (Mathf.IsEqualApprox(_sizes[g], size))
					return g;
			_sizes.Add(size);
			return _sizes.Count - 1;
		}

		private static void Cells(Aabb box, float size, Action<Vector3I> action)
		{
			Vector3I lo = (Vector3I)(box.Position / size).Floor(), hi = (Vector3I)(box.End / size).Floor();
			for (int z = lo.Z; z <= hi.Z; z++)
			for (int y = lo.Y; y <= hi.Y; y++)
			for (int x = lo.X; x <= hi.X; x++)
				action(new Vector3I(x, y, z));
		}

		/// Cells are the brick's size but at least MinCell: small bricks share one grid, and a query of
		/// a few tens of metres visits a few dozen cells, not hundreds.
		private const float MinCell = 8f;

		public void Add(Brick b)
		{
			int g = GridOf(Mathf.Max(b.Bounds.Size.X, MinCell));
			Cells(b.Bounds, _sizes[g], cell =>
			{
				if (!_cells.TryGetValue((g, cell), out List<Brick> list))
					_cells[(g, cell)] = list = [];
				list.Add(b);
			});
		}

		public void Remove(Brick b)
		{
			int g = GridOf(Mathf.Max(b.Bounds.Size.X, MinCell));
			Cells(b.Bounds, _sizes[g], cell =>
			{
				if (_cells.TryGetValue((g, cell), out List<Brick> list))
					list.Remove(b);
			});
		}

		/// Every brick whose cells overlap `area` (some more than once).
		public void Query(Aabb area, Action<Brick> action)
		{
			for (int g = 0; g < _sizes.Count; g++)
			{
				int grid = g;
				Cells(area, _sizes[g], cell =>
				{
					if (_cells.TryGetValue((grid, cell), out List<Brick> list))
						foreach (Brick b in list)
							action(b);
				});
			}
		}
	}
	private int _stamp;
	private float _wakeListDistance = -1f; // BounceWakeDistance the wake lists were built for

	private readonly Texture2Drd _irradianceTexture = new();
	private readonly Texture2Drd _irradianceBlurTexture = new(); // RCGI.Blur: what the materials sample (rc_blur)
	private readonly Texture2Drd _visibilityTexture = new();
	private readonly Texture2Drd _probeDataTexture = new(); // _probeTex: probe data for the materials
	private Rid _probeTex;
	private float[] _probeDataSent = []; // what the GPU has (UploadProbeData sends the rows that differ)
	private float[] _regionTable = []; // vec4 array uniform, sent as a PackedFloat32Array (a PackedColorArray gets colour-converted)
	/// Regions the material shader can read (rc_region_table: 4 vec4 each, a uniform array).
	public const int MaxRegions = 16;

	// Render-thread resources (freed in dependency order in _ExitTree)
	private RenderingDevice _rd;
	private Rid _paramsBuffer, _cascadeBuffer, _regionBuffer, _boxBuffer, _bvhBuffer, _bvhPrimBuffer, _lightBuffer, _rawBuffer, _mergedBuffer, _probeDataBuffer;
	private Rid _instanceBuffer, _blasBuffer, _triBuffer, _hitPageBuffer, _terrainBuffer, _terrainHeightBuffer, _emitterBuffer, _tbvhBuffer, _tbvhPrimBuffer, _rayTransBuffer, _blurCacheBuffer;
	// Settling (ReadBrickChanges): per global level-0 probe its brick slot, per level-0 brick its change.
	private Rid _brickOfProbeBuffer, _brickChangeBuffer;
	private readonly List<Brick> _level0Bricks = [];
	private volatile int _level0BrickCount; // _level0Bricks.Count for the render thread (readback size)
	private uint[] _brickOfSlots = []; // CPU copy of _brickOfProbeBuffer (bricks added later update it)
	// Growable pool (AddBrick, GrowAtlas): rays the GPU buffers hold (TotalRays = used), and the atlas
	// size in tiles as the render thread last made it (SetBlurAtlases sizes its atlases from it).
	private long _rayCapacity;
	private int _gpuTilesX, _gpuTilesY;
	private BrickChangeData _brickChanges; // latest readback (render thread -> main thread, Interlocked)
	private int _brickChangeReading; // 1 while a readback is in flight (render thread only)
	private ulong _brickChangeFrom; // render thread: _frame the current collection window started at
	private sealed record BrickChangeData(byte[] Data, ulong From, ulong To); // window [From, To) in _frame
	private const int GeoBuffers = 13;
	private uint[] _geoCaps = new uint[GeoBuffers];
	private byte[] _sentLights;
	private int _seenHitIdEpoch;
	private uint _workListCap;
	private int _uploadedTerrainVersion = -1, _uploadedTerrainHeightsVersion = -1, _seenTerrainCount = -1;
	private Rid _brickRayBuffer;
	private uint[] _brickTable = [];
	private Rid _hitBuffer, _directBuffer;
	private Rid _linkBuffer, _parallaxBuffer, _visListBuffer, _maskListBuffer, _workListBuffer;
	private Rid _irrTex, _visTex, _emitTex;
	private Rid _linearSampler; // trace pass: hardware bilinear lookups into the irradiance atlas
	/// Traced meshes' albedo textures (RCGI.TracedTextures, rcgi_geometry binding 37): a texture array, one
	/// white texel while there are none; filtered, mipmapped, repeating.
	private Rid _texAtlas, _texSampler;
	private long _uploadedAtlasVersion = -1;

	/// New contents for the texture array (RCGI.TextureAtlasLayers), handed to the render thread.
	private sealed record TextureAtlasUpload(byte[][] Layers, int Size, int Mips);
	private Rid _nearestSampler; // trace pass: textureGather on the visibility atlas
	private Rid _traceShader, _mergeShader, _irrShader, _linksShader, _parallaxShader, _visShader, _blurShader;
	private Rid _blurPipeline, _blurSetX, _blurSetY, _blurSetZ, _irrBlurTex, _blurTmpA, _blurTmpB;
	private Rid _tracePipeline, _mergePipeline, _irrPipeline, _linksPipeline, _parallaxPipeline, _visPipeline;
	private Rid _traceSet, _mergeSet, _irrSet, _linksSet, _parallaxSet, _visSet;
	private bool _gpuReady;

	/// Also used before _Ready (the HUD may read the forwarded settings first).
	private RCGI Scene => _scene;
	private bool _started;

	/// Called by RCGI once it has collected the scene (before or after this node's _Ready).
	public void Attach(RCGI scene)
	{
		_scene = scene;
		if (IsInsideTree() && IsNodeReady())
			Start();
	}

	// ---------------------------------------------------------------- setup

	private bool _preDrawHooked;

	/// UploadMoverBoxes runs before every frame is drawn while this is in the tree.
	private void HookPreDraw(bool on)
	{
		if (on == _preDrawHooked)
			return;
		_preDrawHooked = on;
		if (on)
			RenderingServer.FramePreDraw += UploadMoverBoxes;
		else
			RenderingServer.FramePreDraw -= UploadMoverBoxes;
	}

	public override void _EnterTree()
	{
		if (_started)
			HookPreDraw(true); // back in the tree after leaving it
	}

	public override void _Ready()
	{
		if (_scene != null)
			Start();
	}

	private void Start()
	{
		if (_started)
			return;
		_started = true;
		HookPreDraw(true);
		Cascades = _scene.Cascades;
		DirectionResolution = _scene.DirectionResolution;
		IntervalFactor = _scene.IntervalFactor;
		IntervalScale = _scene.IntervalScale;
		VisibilityResolution = _scene.VisibilityResolution;
		Clearance = _scene.Clearance;
		MaxRelocation = _scene.MaxRelocation;
		ProbesInGeometry = _scene.ProbesInGeometry;
		FarFromSurface = _scene.FarFromSurface;
		KeepAboveFloor = _scene.KeepAboveFloor;
		EmissiveClearance = _scene.EmissiveClearance;
		_seenHitIdEpoch = _scene.HitIdEpoch;
		CollectRegions();
		if (_regions.Count == 0)
		{
			if (Layout == null)
				GD.PushWarning("RC: no RCGIVolume in the scene, so no GI: place volumes (\"Generate RCGI volumes\" in the 3D " +
					"toolbar makes one per room), or tick Camera Volume or Level Volume.");
			_layoutOk = false;
			ApplyMode(); // the materials use the engine's ambient light
			return;
		}
		if (_regions.Count > MaxRegions)
		{
			GD.PushError($"RC: {_regions.Count} RcVolumes, at most {MaxRegions} are supported; the lowest-priority ones are ignored.");
			_regions.RemoveRange(MaxRegions, _regions.Count - MaxRegions);
		}
		// A streaming rebuild lays out probes on a worker thread (the active manager keeps lighting
		// meanwhile); it only reads this manager's own data and the scene's static geometry.
		_staticSignature = RCGIDiskCache.Enabled ? _scene.StaticSignature : null; // main thread
		if (Active && Background)
		{
			_setupTask = System.Threading.Tasks.Task.Run(() =>
			{
				// (built on first use: here, not by many threads at once)
				_scene.SceneDistance(Vector3.Zero, 0f);
				_scene.EmissiveDistance(Vector3.Zero, 0f);
				BuildLayout();
			});
		}
		else if (Active)
		{
			BuildLayout();
			FinishStart();
		}
		else
		{
			// The scene's distance lookups build their grids on first use: here, not on the worker.
			_scene.SceneDistance(Vector3.Zero, 0f);
			_scene.EmissiveDistance(Vector3.Zero, 0f);
			_setupTask = System.Threading.Tasks.Task.Run(BuildLayout);
		}
	}

	private void BuildLayout()
	{
		BuildEntries();

		ulong t0 = Time.GetTicksMsec();
		PlaceProbes();
		RCGILog.Info($"RC: level 0 {ActiveProbes0}/{ProbeCount0} probes active, {MovedProbes0} moved out of geometry " +
			$"(placement {Time.GetTicksMsec() - t0} ms)");
		ComputeAtlasLayout();

		// As long as the probe data (whole rows): a volume that streams into the rest of the last row grows nothing.
		_visPending = new bool[_probeData.Length / 4];
		for (int gp = 0; gp < ProbeCount0; gp++)
			if (_probeData[gp * 4 + 3] > 0.5f)
				EnqueueVisibility(gp);

		_brickOfProbe = null; // a previous start's bricks; the new ones come from BuildBricks
		_maskQueue = new Queue<int>[_entries.Length];
		_movingMaskQueue.Clear();
		_maskPending = new byte[_entries.Length][];
		for (int e = 0; e < _entries.Length; e++)
		{
			if (_entries[e].IsTop)
				continue;
			_maskQueue[e] = new Queue<int>();
			_maskPending[e] = new byte[_entries[e].ProbeCount];
			for (int i = 0; i < _entries[e].ProbeCount; i++)
				EnqueueMask(e, i);
		}
		BuildBricks();
	}

	private void FinishStart()
	{
		_probeDataSent = (float[])_probeData.Clone(); // InitGpu's first upload
		if (_layoutOk)
			InitAllocators();
		float[] regionTexels = PackRegionTexture();
		_regionTable = new float[MaxRegions * 16];
		Array.Copy(regionTexels, _regionTable, Math.Min(regionTexels.Length, _regionTable.Length));

		if (Active)
		{
			UpdateMaterialParams();
			ApplyMode();
		}
		if (_layoutOk)
			RenderingServer.CallOnRenderThread(Callable.From(() =>
			{
				try
				{
					InitGpu();
				}
				finally
				{
					_gpuTried = true;
				}
			}));
	}

	private void CollectRegions()
	{
		var nodes = new List<RCGIVolume>();
		foreach (Node n in GetTree().GetNodesInGroup(RCGISN.rcgi_volumes))
			if (n is RCGIVolume v && v.IsVisibleInTree() && _scene.Uses(v) && (Layout == null || Layout.ContainsKey(v)))
				nodes.Add(v);
		// Highest priority first; ties: denser region first, then the smaller one. Shaders walk regions in this order.
		nodes.Sort((a, b) =>
		{
			int p = b.Priority.CompareTo(a.Priority);
			if (p == 0)
				p = a.ProbeSpacing.CompareTo(b.ProbeSpacing);
			return p != 0 ? p : (a.Size.X * a.Size.Y * a.Size.Z).CompareTo(b.Size.X * b.Size.Y * b.Size.Z);
		});
		foreach (RCGIVolume v in nodes)
		{
			Aabb box = Layout != null && Layout.TryGetValue(v, out Aabb b) ? b : new Aabb(v.Min, v.Max - v.Min);
			_regions.Add(new RegionInfo { Node = v, Name = v.Name, Priority = v.Priority, Min = box.Position, Max = box.End,
				Spacing = v.ProbeSpacing, Blend = v.BlendDistance, Scrolls = v.FollowCamera, Box = box });
			BuiltVolumes.Add(v);
		}
	}

	private void BuildEntries()
	{
		var entries = new List<Entry>();
		int linkOffset = 0, pdOffset = 0;
		for (int r = 0; r < _regions.Count; r++)
		{
			RegionInfo region = _regions[r];
			region.FirstEntry = entries.Count;
			foreach (Entry made in MakeEntries(region))
			{
				Entry e = made;
				e.Region = r;
				e.Upper = e.Upper < 0 ? -1 : entries.Count + 1;
				e.LinkOffset = e.IsTop ? 0 : linkOffset;
				e.PdOffset = e.Level == 0 ? pdOffset : 0;
				entries.Add(e);
				if (!e.IsTop)
					linkOffset += e.ProbeCount;
				if (e.Level == 0)
					pdOffset += e.ProbeCount;
			}
		}
		_entries = entries.ToArray();
		_linkCount = Mathf.Max(linkOffset, 1);
		ProbeCount0 = pdOffset;
		foreach (RegionInfo region in _regions)
			if (region.Scrolls)
			{
				SetScrollBounds(region);
				_hasScrolling = true;
			}
	}

	/// A region's cascade levels (Cascades entries, level 0 first): grid, rays, intervals. Upper is 0 below
	/// the top and -1 at it; Upper, PdOffset, LinkOffset and BrickOffset are the caller's to fill in.
	private Entry[] MakeEntries(RegionInfo region)
	{
		var entries = new Entry[Cascades];
		float scale = IntervalScale;
		bool linear = Mathf.IsEqualApprox(scale, 1f);
		Vector3 size = region.Max - region.Min;
		float interval0 = Mathf.Max(IntervalFactor, 0.01f) * region.Spacing;
		for (int l = 0; l < Cascades; l++)
		{
			float s = region.Spacing * (1 << l);
			var counts = new Vector3I(
				Mathf.Max(2, Mathf.CeilToInt(size.X / s)),
				Mathf.Max(2, Mathf.CeilToInt(size.Y / s)),
				Mathf.Max(2, Mathf.CeilToInt(size.Z / s)));
			Vector3 origin = region.Min + Vector3.One * (0.5f * s);
			Vector3I gridBase = Vector3I.Zero, wrap = Vector3I.Zero;
			if (region.Scrolls)
			{
				// Scrolling: whole bricks (the wrap moves by bricks), and coarser levels one brick more so
				// they still cover the level below as each snaps to its own brick grid.
				counts = (counts + Vector3I.One * (BrickSize - 1)) / BrickSize * BrickSize + (l > 0 ? Vector3I.One * BrickSize : Vector3I.Zero);
				gridBase = ScrollBase(region.Min + size * 0.5f, s, counts);
				origin = (Vector3)gridBase * s;
				wrap = PosMod(gridBase, counts);
			}
			bool top = l == Cascades - 1;
			entries[l] = new Entry
			{
				Origin = origin,
				Base = gridBase,
				Wrap = wrap,
				Spacing = s,
				Counts = counts,
				DirRes = DirectionResolution << l,
				TStart = linear ? interval0 * l : interval0 * (Mathf.Pow(scale, l) - 1f) / (scale - 1f),
				// The top level traces to infinity: a miss there really is sky. (A finite top interval
				// made small regions treat everything beyond their reach as sky, so they came out brighter.)
				TEnd = top ? TopRayLength : linear ? interval0 * (l + 1) : interval0 * (Mathf.Pow(scale, l + 1) - 1f) / (scale - 1f),
				ProbeCount = counts.X * counts.Y * counts.Z,
				Level = l,
				Upper = top ? -1 : 0,
			};
		}
		return entries;
	}

	/// Ray storage, sparse: only bricks that are traced get rays, one slot per grid probe of the brick (a
	/// probe's rays at the brick's first ray + local slot * dirs). Level-0 bricks need an active probe (BuildBricks), coarser ones a kept
	/// brick below that merges from them (LinkBricks). Dense storage reserved rays for every grid probe,
	/// mostly inside walls or in empty air. The brick table maps (entry, brick grid cell) to the brick's first ray.
	/// Probes in a brick: 4x4x4, fewer at the far edges of the grid (rc_common ray_base).
	private static int BrickProbeSlots(Entry e, Vector3I coord)
	{
		Vector3I d = (e.Counts - coord * BrickSize).Min(new Vector3I(BrickSize, BrickSize, BrickSize));
		return d.X * d.Y * d.Z;
	}

	private void AllocateRays()
	{
		int tableSize = 0;
		for (int ei = 0; ei < _entries.Length; ei++)
		{
			_entries[ei].BrickOffset = tableSize;
			Vector3I nb = _entries[ei].BrickCounts;
			tableSize += nb.X * nb.Y * nb.Z;
		}
		_brickTable = new uint[Math.Max(tableSize, 1)];
		long rays = 0, dense = 0;
		for (int ei = 0; ei < _entries.Length; ei++)
		{
			Entry e = _entries[ei];
			dense += (long)e.ProbeCount * e.Dirs;
			Vector3I nb = e.BrickCounts;
			foreach (Brick b in _bricksByEntry[ei])
			{
				_brickTable[e.BrickOffset + b.Coord.X + nb.X * (b.Coord.Y + nb.Y * b.Coord.Z)] = (uint)Math.Min(rays, uint.MaxValue);
				rays += (long)BrickProbeSlots(e, b.Coord) * e.Dirs;
			}
		}
		TotalRays = Math.Max(rays, 1);

		RCGILog.Info($"RC: {_regions.Count} regions, {Cascades} levels each, {TotalRays} rays ({TotalRays * 17 / (1024 * 1024)} MB; " +
			$"{dense} if every grid probe had rays)");
		foreach (RegionInfo region in _regions)
		{
			Entry e0 = _entries[region.FirstEntry];
			Entry belowTop = _entries[region.FirstEntry + Cascades - 2];
			long regionRays = 0;
			for (int l = 0; l < Cascades; l++)
				foreach (Brick b in _bricksByEntry[region.FirstEntry + l])
					regionRays += (long)BrickProbeSlots(_entries[region.FirstEntry + l], b.Coord) * _entries[region.FirstEntry + l].Dirs;
			RCGILog.Info($"  {region.Name}: level 0 {e0.Counts.X}x{e0.Counts.Y}x{e0.Counts.Z} @ {e0.Spacing:0.##} m, " +
				$"levels reach {belowTop.TEnd:0} m (top level: unlimited), {regionRays} rays, priority {region.Priority}");
		}
		foreach (Entry e in _entries)
			if (e.ProbeCount >= 1 << 23) // work-list items keep 23 bits for the probe (rc_irradiance flags)
			{
				_layoutOk = false;
				GD.PushError($"RC: a volume has {e.ProbeCount} probes on one level (max 8M); use a coarser ProbeSpacing. RC is disabled.");
			}
		long rayMb = TotalRays * 4 * 4 / (1024 * 1024); // raw, merged, hit and direct caches
		if (TotalRays >= 1L << 30)
		{
			_layoutOk = false;
			GD.PushError($"RC: {TotalRays} rays is too many (max ~1 billion); use coarser or smaller volumes. RC is disabled.");
		}
		else if (rayMb > 256)
		{
			GD.PushWarning($"RC: the volumes need {rayMb} MB of GPU memory for rays. A big volume covering open " +
				"ground needs far fewer probes: give it a coarse ProbeSpacing (2-4 m) and keep fine spacing for rooms.");
		}
	}

	/// Move level-0 probes out of geometry; disable those still inside or far from every surface.
	/// Active probes are numbered (atlas slot); only they get irradiance / visibility tiles.
	private string _staticSignature;

	/// One region's placement settings (PlaceProbes, RePlace).
	private readonly struct PlacementParams
	{
		public readonly float Spacing, Clearance, FarLimit, QueryRange, Step, EmClear, KeepAboveFloor;
		public readonly bool Push; // RCGI.ProbesInGeometry
		public readonly Aabb[] Zones; // skeleton mesh zones: probes in them stay on (UpdateSkeletonMeshZones)

		public PlacementParams(RCGIManager m, Entry e0)
		{
			Spacing = e0.Spacing;
			Clearance = Mathf.Min(m.Clearance * Spacing, 0.5f);
			FarLimit = m.FarFromSurface * Spacing * Mathf.Sqrt(3f);
			// Distances are only compared with the clearance and farLimit: no need to look farther.
			QueryRange = Mathf.Max(FarLimit, Clearance) + 0.01f;
			Step = Spacing * m.MaxRelocation / 2f;
			EmClear = Mathf.Min(m.EmissiveClearance * Spacing, 1f);
			KeepAboveFloor = m.KeepAboveFloor;
			Push = m.ProbesInGeometry == RCGI.ProbesInGeometryMode.Push;
			Zones = m._skeletonMeshZoneSnapshot;
		}

		/// How far a geometry change can affect placement (relocation search + clearances).
		public float Reach => 2f * Step * Mathf.Sqrt(3f) + Mathf.Max(QueryRange, Mathf.Max(EmClear, KeepAboveFloor)) + Spacing;
	}

	/// PlaceOne's relocation offsets (in steps): the 5x5x5 cube without its centre, nearest first (ties in
	/// z, y, x order).
	private static readonly Vector3I[] RelocationCandidates = MakeRelocationCandidates();

	private static Vector3I[] MakeRelocationCandidates()
	{
		var list = new List<Vector3I>();
		for (int z = -2; z <= 2; z++)
		for (int y = -2; y <= 2; y++)
		for (int x = -2; x <= 2; x++)
			if (x != 0 || y != 0 || z != 0)
				list.Add(new Vector3I(x, y, z));
		return [.. list.OrderBy(c => c.X * c.X + c.Y * c.Y + c.Z * c.Z)]; // stable: ties keep the loop order
	}

	/// Level-0 probe i of e0: moved out of geometry (offset) and kept or disabled. Thread-safe.
	private void PlaceOne(Entry e0, int i, in PlacementParams pp, out Vector3 offset, out bool keep)
	{
		float clearance = pp.Clearance, emClear = pp.EmClear, queryRange = pp.QueryRange, step = pp.Step;
		Vector3 basePos = e0.Origin + (Vector3)e0.Logical(i) * e0.Spacing;
		offset = Vector3.Zero;
		float d = _scene.SceneDistance(basePos, queryRange);
		// Clear = far enough from every surface, and farther still from glowing ones (EmissiveClearance).
		// Score: how clear the worse of the two is, relative to what's wanted (>= 1 = clear).
		float Score(Vector3 at, float dist) => emClear <= 0f ? dist / MathF.Max(clearance, 1e-4f)
			: MathF.Min(dist / MathF.Max(clearance, 1e-4f), _scene.EmissiveDistance(at, emClear) / emClear);

		if (Score(basePos, d) < 1f)
		{
			if (!pp.Push)
			{
				keep = false; // Turn Off: too close to (or inside) geometry - leave it on its grid point, disabled
				return;
			}
			// Deeper inside than the farthest candidate (distances change at most as fast as the point
			// moves): every candidate is inside too, so it stays off. Walls and floors at coarse spacings.
			if (-d >= 2f * step * MathF.Sqrt(3f))
			{
				keep = false;
				return;
			}
			// Closest candidate (5x5x5 within MaxRelocation) that is clear, else the clearest one. Nearest
			// first, so the first clear one is it; distances only matter up to the clearance (a score >= 1 is
			// clear, below it they're exact), which keeps the searches short (most of placement's time).
			float searchRange = MathF.Min(queryRange, clearance + 0.01f);
			float fallbackScore = Score(basePos, MathF.Max(d, -searchRange)); // as the candidates see it
			Vector3 fallbackOff = Vector3.Zero;
			bool found = false;
			foreach (Vector3I c in RelocationCandidates)
			{
				var off = (Vector3)c * step;
				float score = Score(basePos + off, _scene.SceneDistance(basePos + off, searchRange));
				if (score >= 1f)
				{
					found = true;
					offset = off;
					break;
				}
				if (score > fallbackScore)
				{
					fallbackScore = score;
					fallbackOff = off;
				}
			}
			if (!found)
				offset = fallbackOff;
			d = _scene.SceneDistance(basePos + offset, queryRange);
		}
		keep = d > 0.02f && (d <= pp.FarLimit
			|| _scene.TransparentDistance(basePos + offset, pp.FarLimit) < pp.FarLimit // near glass
			|| (pp.KeepAboveFloor > 0f && _scene.DistanceBelow(basePos + offset, pp.KeepAboveFloor) <= pp.KeepAboveFloor)
			|| InZones(basePos + offset, pp.Zones)); // around a skeleton mesh

		static bool InZones(Vector3 p, Aabb[] zones)
		{
			foreach (Aabb z in zones)
				if (z.HasPoint(p))
					return true;
			return false;
		}
	}

	private void PlaceProbes()
	{
		int dataRows = (ProbeCount0 + ProbeDataWidth - 1) / ProbeDataWidth;
		_probeData = new float[Math.Max(dataRows, 1) * ProbeDataWidth * 4];
		int moved = 0;

		foreach (RegionInfo region in _regions)
		{
			Entry e0 = _entries[region.FirstEntry];
			float s = e0.Spacing;
			float clearance = Mathf.Min(Clearance * s, 0.5f);
			float farLimit = FarFromSurface * s * Mathf.Sqrt(3f);
			// Distances are only compared with the clearance and farLimit: no need to look farther.
			float queryRange = Mathf.Max(farLimit, clearance) + 0.01f;
			float step = s * MaxRelocation / 2f;
			float emClear = Mathf.Min(EmissiveClearance * s, 1f);

			// Disk cache: the same grid over the same static level with the same settings places the
			// same way (offsets + keep flags; atlas slots are numbered below).
			string key = null;
			if (_staticSignature != null && !region.Scrolls) // scrolling: placed where the camera is
			{
				using var kb = new RCGIDiskCache.KeyBuilder("place");
				key = kb.Add(_staticSignature).Add(e0.Origin).Add(s).Add(e0.Counts.X).Add(e0.Counts.Y).Add(e0.Counts.Z)
					.Add(clearance).Add(farLimit).Add(step).Add(emClear).Add(KeepAboveFloor)
					.Add((int)ProbesInGeometry).Finish();
				byte[] cached = RCGIDiskCache.Load("place", key);
				if (cached != null && cached.Length == 4 + e0.ProbeCount * 16)
				{
					moved += BitConverter.ToInt32(cached, 0);
					Buffer.BlockCopy(cached, 4, _probeData, e0.PdOffset * 16, e0.ProbeCount * 16);
					continue;
				}
			}
			int movedHere = 0;
			_scene.EmissiveDistance(Vector3.Zero, 0f); // builds its lookup grid here, before the parallel loop

			var pp = new PlacementParams(this, e0);
			Parallel.For(0, e0.ProbeCount, LayoutParallelism, i =>
			{
				PlaceOne(e0, i, pp, out Vector3 offset, out bool keep);
				if (offset != Vector3.Zero)
					System.Threading.Interlocked.Increment(ref movedHere);
				int gp = e0.PdOffset + i;
				_probeData[gp * 4 + 0] = offset.X;
				_probeData[gp * 4 + 1] = offset.Y;
				_probeData[gp * 4 + 2] = offset.Z;
				_probeData[gp * 4 + 3] = keep ? 1f : 0f;
			});
			moved += movedHere;
			if (key != null)
			{
				var data = new byte[4 + e0.ProbeCount * 16];
				BitConverter.TryWriteBytes(data, movedHere);
				Buffer.BlockCopy(_probeData, e0.PdOffset * 16, data, 4, e0.ProbeCount * 16);
				RCGIDiskCache.Save("place", key, data);
			}
		}

		// Active probes get consecutive atlas slots, region by region in 3D Morton order of their grid
		// position; w = slot + 1 (0 = disabled). The shaders place slots on the atlas in 2D Morton order
		// (rc_slot_tile), so neighbouring probes' tiles sit close together: shading reads the 8 probes
		// around a point, and with the plain row-by-row order their tiles were rows apart.
		int slot = 0;
		foreach (RegionInfo region in _regions)
		{
			Entry e0 = _entries[region.FirstEntry];
			var order = new List<(ulong Key, int Gp)>();
			for (int i = 0; i < e0.ProbeCount; i++)
			{
				int gp = e0.PdOffset + i;
				if (_probeData[gp * 4 + 3] > 0.5f)
					order.Add((Morton3(i % e0.Counts.X, (i / e0.Counts.X) % e0.Counts.Y, i / (e0.Counts.X * e0.Counts.Y)), gp));
			}
			order.Sort((a, b) => a.Key.CompareTo(b.Key));
			foreach (var (_, gp) in order)
				_probeData[gp * 4 + 3] = ++slot;
		}
		ActiveProbes0 = slot;
		MovedProbes0 = moved;
	}

	/// Roughly square atlas holding one tile per ACTIVE level-0 probe.
	private static ulong Spread3(int v)
	{
		ulong x = (ulong)v & 0x1FFFFF;
		x = (x | (x << 32)) & 0x1F00000000FFFF;
		x = (x | (x << 16)) & 0x1F0000FF0000FF;
		x = (x | (x << 8)) & 0x100F00F00F00F00F;
		x = (x | (x << 4)) & 0x10C30C30C30C30C3;
		x = (x | (x << 2)) & 0x1249249249249249;
		return x;
	}

	private static ulong Morton3(int x, int y, int z) => Spread3(x) | (Spread3(y) << 1) | (Spread3(z) << 2);

	private void ComputeAtlasLayout()
	{
		int tile = Mathf.Max(VisibilityResolution, IrradianceResolution);
		// Spare tiles for probes that come on later (RePlace: something moved and freed space).
		int n = Mathf.Max(ActiveProbes0 + Math.Max(256, ActiveProbes0 / 8), 1);
		// 2D Morton layout (rc_slot_tile): slots below 2^(2k) fill a 2^k x 2^k square, below 2^(2k-1) its
		// upper half (x bits are the even ones).
		int bits = 0;
		while ((1L << bits) < n)
			bits++;
		_tilesPerRow = 1 << ((bits + 1) / 2);
		_rows = 1 << (bits / 2);
		if (_tilesPerRow * tile > MaxTextureSize || _rows * tile > MaxTextureSize)
		{
			_layoutOk = false;
			GD.PushError($"RC: {ActiveProbes0} active level-0 probes don't fit in a {MaxTextureSize}px atlas at " +
				$"VisibilityResolution {VisibilityResolution}; use coarser or smaller regions. RC is disabled.");
			return;
		}
		_freeSlots.Clear();
		for (int slot = _tilesPerRow * _rows - 1; slot >= ActiveProbes0; slot--)
			_freeSlots.Push(slot);
		long visMb = (long)_tilesPerRow * VisibilityResolution * _rows * VisibilityResolution * 2 / (1024 * 1024);
		RCGILog.Info($"RC: atlas {_tilesPerRow}x{_rows} tiles, visibility map {visMb} MB");
	}

	private void BuildBricks()
	{
		_bricksByEntry = new List<Brick>[_entries.Length];
		_workListCapacity = 0;
		for (int ei = 0; ei < _entries.Length; ei++)
		{
			Entry e = _entries[ei];
			_bricksByEntry[ei] = [];
			for (int bz = 0; bz < e.Counts.Z; bz += BrickSize)
			for (int by = 0; by < e.Counts.Y; by += BrickSize)
			for (int bx = 0; bx < e.Counts.X; bx += BrickSize)
			{
				var probes = new List<int>();
				for (int z = bz; z < Math.Min(bz + BrickSize, e.Counts.Z); z++)
				for (int y = by; y < Math.Min(by + BrickSize, e.Counts.Y); y++)
				for (int x = bx; x < Math.Min(bx + BrickSize, e.Counts.X); x++)
				{
					int i = x + e.Counts.X * (y + e.Counts.Y * z);
					if (e.Level != 0 || _probeData[(e.PdOffset + i) * 4 + 3] > 0.5f)
						probes.Add(i);
				}
				if (probes.Count == 0)
					continue;
				var coord = new Vector3I(bx / BrickSize, by / BrickSize, bz / BrickSize);
				var brick = new Brick
				{
					Entry = ei,
					Coord = coord,
					Probes = probes.ToArray(),
					Cost = (long)probes.Count * e.Dirs,
					Bounds = BrickBounds(e, coord),
					Changed = true, // everything is traced once at start
					Mode = ModeFull,
				};
				_bricks.Add(brick);
				_bricksByEntry[ei].Add(brick);
			}
		}
		LinkBricks();
		_brickAt = new Dictionary<Vector3I, Brick>[_entries.Length];
		for (int ei = 0; ei < _entries.Length; ei++)
		{
			_brickAt[ei] = [];
			foreach (Brick b in _bricksByEntry[ei])
				_brickAt[ei][b.Coord] = b;
		}
		_workListCapacity = 0;
		foreach (Brick b in _bricks)
			_workListCapacity += b.Probes.Length;
		AllocateRays();
		// Probes of dropped bricks have no rays: no merge masks for them either.
		for (int e = 0; e < _entries.Length; e++)
		{
			if (_maskQueue[e] == null)
				continue;
			var kept = new Queue<int>();
			foreach (int p in _maskQueue[e])
				if (_brickOfProbe[e][p] != null)
					kept.Enqueue(p);
				else
					_maskPending[e][p] = 0;
			_maskQueue[e] = kept;
		}
		// Every level-0 brick's bounce wake list now, in parallel: built on first use they cost a few ms
		// on the first frame something changed (a door opening).
		ulong tw = Time.GetTicksMsec();
		float wakeReach = Mathf.Max(BounceWakeDistance, 0f);
		Brick[] level0 = _bricks.Where(b => _entries[b.Entry].Level == 0).ToArray();
		Parallel.ForEach(level0, LayoutParallelism, b => b.Wakes = BuildWakeList(b, wakeReach));
		_wakeListDistance = wakeReach;
		RCGILog.Info($"RC: bounce wake lists for {level0.Length} bricks in {Time.GetTicksMsec() - tw} ms");
		if (_regions.Count > 0)
		{
			var all = new Aabb(_regions[0].Min, _regions[0].Max - _regions[0].Min);
			foreach (RegionInfo r in _regions)
				all = all.Merge(new Aabb(r.Min, r.Max - r.Min));
			_levelExtent = all.Size.Length();
		}
		RCGILog.Info($"RC: {_bricks.Count} update bricks, ray budget {RayBudget}/frame");
	}

	/// Probe -> brick maps, each brick's lower-level dependents, and the spatial hash for bounce wake-ups.
	private void LinkBricks()
	{
		// A lower probe merges from the upper probes within one upper spacing of it (level-0 probes are
		// relocated by less than half a level-0 spacing), so growing by the upper spacing is conservative.
		// Level by level upwards, an upper brick is kept only if a kept brick below merges from it: the
		// rest (above empty air, inside solid ground) would be traced and stored for nothing.
		int dropped = 0;
		for (int ei = 0; ei < _entries.Length; ei++)
		{
			Entry e = _entries[ei];
			if (e.Level == 0)
				continue;
			int lower = ei - 1; // a region's levels are consecutive entries
			var kept = new List<Brick>();
			foreach (Brick b in _bricksByEntry[ei])
			{
				Aabb reach = b.Bounds.Grow(e.Spacing);
				b.Below = _bricksByEntry[lower].Where(l => l.Bounds.Intersects(reach)).ToArray();
				if (b.Below.Length > 0)
					kept.Add(b);
				else
					dropped++;
			}
			_bricksByEntry[ei] = kept;
		}
		if (dropped > 0)
		{
			var live = new HashSet<Brick>();
			foreach (List<Brick> list in _bricksByEntry)
				live.UnionWith(list);
			_bricks.RemoveAll(b => !live.Contains(b));
		}

		_brickOfProbe = new Brick[_entries.Length][];
		for (int ei = 0; ei < _entries.Length; ei++)
		{
			_brickOfProbe[ei] = new Brick[_entries[ei].ProbeCount];
			foreach (Brick b in _bricksByEntry[ei])
				foreach (int p in b.Probes)
					_brickOfProbe[ei][p] = b;
		}

		_brickHash.Clear();
		foreach (Brick b in _bricks)
			_brickHash.Add(b);
	}

	/// World box of the brick at storage brick coords `coord` (where its logical position puts it now).
	private static Aabb BrickBounds(Entry e, Vector3I coord) =>
		new(e.Origin + (Vector3)(e.LogicalBrick(coord) * BrickSize) * e.Spacing - Vector3.One * (0.5f * e.Spacing), Vector3.One * (BrickSize * e.Spacing));

	// ---------------------------------------------------------------- growable brick pool

	/// A brick that was dropped at load (no active probe, or nothing below merging from it) added now:
	/// its rays are appended to the ray pool, and the coarser bricks it merges from are added too
	/// (LinkUp). Level-0 bricks start without probes (the caller adds them); coarser ones hold all their
	/// grid probes. Everything starts as changed (full trace). Null when the ray pool is at its limit.
	private Brick AddBrick(int ei, Vector3I coord, List<Brick> created)
	{
		Entry e = _entries[ei];
		long rays = (long)BrickProbeSlots(e, coord) * e.Dirs;
		long rayStart = AllocRays(rays); // a removed region's block, else appended
		if (rayStart < 0)
			return null;
		var probes = new List<int>();
		if (e.Level != 0)
		{
			Vector3I p0 = coord * BrickSize, p1 = (p0 + Vector3I.One * BrickSize).Min(e.Counts);
			for (int z = p0.Z; z < p1.Z; z++)
			for (int y = p0.Y; y < p1.Y; y++)
			for (int x = p0.X; x < p1.X; x++)
				probes.Add(x + e.Counts.X * (y + e.Counts.Y * z));
		}
		var b = new Brick
		{
			Entry = ei,
			Coord = coord,
			Probes = probes.ToArray(),
			Cost = (long)probes.Count * e.Dirs,
			Bounds = BrickBounds(e, coord),
			Changed = true,
			Mode = ModeFull,
			Added = true,
		};
		// In a camera-following region it's new ground the scroll reached (Brick.ScrollNew); a geometry
		// change placed here marks it as one (ApplyRePlace).
		if (_regions.Exists(r => r.Scrolls && ei >= r.FirstEntry && ei < r.FirstEntry + Cascades))
		{
			b.ScrollNew = true;
			b.ScrollTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		}
		Vector3I nb = e.BrickCounts;
		_brickTable[e.BrickOffset + coord.X + nb.X * (coord.Y + nb.Y * coord.Z)] = (uint)rayStart;
		_bricks.Add(b);
		_bricksByEntry[ei].Add(b);
		_brickAt[ei][coord] = b;
		foreach (Brick n in Neighbours(b))
			if (n != null)
				n.Neighbours = null; // they gain a neighbour
		foreach (int p in b.Probes)
			_brickOfProbe[ei][p] = b;
		_brickHash.Add(b);
		if (e.Level == 0)
			b.Level0Slot = AllocLevel0Slot(b);
		created.Add(b);
		if (!e.IsTop)
			LinkUp(b, created);
		return b;
	}

	/// The next coarser level's bricks that `lower` merges from (same rule as LinkBricks), added where
	/// missing, with `lower` in their Below lists.
	private void LinkUp(Brick lower, List<Brick> created)
	{
		int ui = _entries[lower.Entry].Upper;
		Entry u = _entries[ui];
		Aabb reach = lower.Bounds.Grow(u.Spacing);
		Vector3 o = u.Origin - Vector3.One * (0.5f * u.Spacing);
		float size = BrickSize * u.Spacing;
		Vector3I last = u.BrickCounts - Vector3I.One;
		Vector3I lo = ((Vector3I)((reach.Position - o) / size).Floor()).Clamp(Vector3I.Zero, last);
		Vector3I hi = ((Vector3I)((reach.End - o) / size).Floor()).Clamp(Vector3I.Zero, last);
		for (int z = lo.Z; z <= hi.Z; z++)
		for (int y = lo.Y; y <= hi.Y; y++)
		for (int x = lo.X; x <= hi.X; x++)
		{
			var c = u.StorageBrick(new Vector3I(x, y, z));
			if (!BrickBounds(u, c).Intersects(reach))
				continue;
			if (!_brickAt[ui].TryGetValue(c, out Brick up))
				up = AddBrick(ui, c, created);
			if (up != null && Array.IndexOf(up.Below, lower) < 0)
				up.Below = [.. up.Below, lower];
		}
	}

	/// Bricks just added (AddBrick): merge masks for their coarser probes, bounce wake lists around them
	/// rebuilt, the brick table and probe -> brick map uploaded, the ray pool grown if they outgrew it.
	private void FinishNewBricks(List<Brick> created)
	{
		float reach = Mathf.Max(BounceWakeDistance, 0f);
		foreach (Brick b in created)
		{
			Entry e = _entries[b.Entry];
			if (e.Level > 0)
				foreach (int p in b.Probes)
					EnqueueMask(b.Entry, p);
			else
			{
				// Level-0 probes of this cell (the ones coming on now and any later) report to this brick.
				Vector3I p0 = b.Coord * BrickSize, p1 = (p0 + Vector3I.One * BrickSize).Min(e.Counts);
				for (int z = p0.Z; z < p1.Z; z++)
				for (int y = p0.Y; y < p1.Y; y++)
				for (int x = p0.X; x < p1.X; x++)
					_brickOfSlots[e.PdOffset + x + e.Counts.X * (y + e.Counts.Y * z)] = (uint)b.Level0Slot;
			}
			// Bricks whose bounce light it may now see (and that see it) rebuild their wake lists on demand.
			_brickHash.Query(b.Bounds.Grow(reach + e.Spacing), n => n.Wakes = null);
		}
		_level0BrickCount = _level0Bricks.Count;
		_workListCapacity = 0;
		foreach (Brick b in _bricks)
			_workListCapacity += b.Probes.Length;
		byte[] table = UintBytes(_brickTable), brickOf = UintBytes(_brickOfSlots);
		long oldCap = _rayCapacity, newCap = oldCap;
		if (TotalRays > oldCap)
			newCap = _rayCapacity = Math.Min(Math.Max(TotalRays + (1L << 18), oldCap * 3 / 2), (1L << 30) - 1);
		RenderThread(() =>
		{
			if (_rd == null || !_brickRayBuffer.IsValid)
				return;
			if (newCap > oldCap)
				GrowRayPool(oldCap, newCap);
			_rd.BufferUpdate(_brickRayBuffer, 0, (uint)table.Length, table);
			_rd.BufferUpdate(_brickOfProbeBuffer, 0, (uint)brickOf.Length, brickOf);
		});
		RCGILog.Info($"RC: {created.Count} bricks added ({TotalRays} of {_rayCapacity} rays in use)");
	}

	/// Render thread: the per-ray buffers replaced by bigger ones, contents kept, new rays cleared
	/// (parallax masks: all visible until computed).
	private void GrowRayPool(long oldCap, long newCap)
	{
		void Grow4(ref Rid buffer, long oldBytes, long newBytes, byte fill)
		{
			Rid nb = fill == 0 ? _rd.StorageBufferCreate((uint)newBytes) : _rd.StorageBufferCreate((uint)newBytes, Filled((int)newBytes, fill));
			if (fill == 0)
				_rd.BufferClear(nb, 0, (uint)newBytes);
			_rd.BufferCopy(buffer, nb, 0, 0, (uint)oldBytes);
			_rd.FreeRid(buffer);
			buffer = nb;
		}
		Grow4(ref _hitBuffer, oldCap * 4, newCap * 4, 0);
		Grow4(ref _directBuffer, oldCap * 4, newCap * 4, 0);
		Grow4(ref _rawBuffer, oldCap * 4, newCap * 4, 0);
		Grow4(ref _mergedBuffer, oldCap * 4, newCap * 4, 0);
		Grow4(ref _rayTransBuffer, oldCap * 4, newCap * 4, 0);
		Grow4(ref _parallaxBuffer, (oldCap + 3) / 4 * 4, (newCap + 3) / 4 * 4, 0xFF);
		CreateUniformSets();
		RCGILog.Info($"RC: ray storage grown to {newCap} rays");
	}

	/// No free atlas slot left: the atlases double (2D Morton layout: a slot's tile doesn't depend on the
	/// atlas size, so the old tiles are copied as they are). False at the texture size limit.
	private bool GrowAtlas()
	{
		int tile = Mathf.Max(VisibilityResolution, IrradianceResolution);
		int oldX = _tilesPerRow, oldY = _rows;
		// Morton: 2^(2k) slots fill a 2^k square, 2^(2k+1) add the square to its right.
		int newX = oldX == oldY ? oldX * 2 : oldX, newY = oldX == oldY ? oldY : oldY * 2;
		if (newX * tile > MaxTextureSize || newY * tile > MaxTextureSize)
			return false;
		_tilesPerRow = newX;
		_rows = newY;
		for (int slot = newX * newY - 1; slot >= oldX * oldY; slot--)
			_freeSlots.Push(slot);
		RenderThread(() =>
		{
			if (_rd == null || !_irrTex.IsValid)
				return;
			int irr = IrradianceResolution, vis = VisibilityResolution;
			var half = RenderingDevice.DataFormat.R16G16B16A16Sfloat;
			Rid Regrow(Rid old, int res, RenderingDevice.DataFormat fmt, Color fill)
			{
				if (!old.IsValid)
					return old;
				Rid t = CreateAtlas(newX * res, newY * res, fmt, fill);
				_rd.TextureCopy(old, t, Vector3.Zero, Vector3.Zero, new Vector3(oldX * res, oldY * res, 1), 0, 0, 0, 0);
				return t;
			}
			Rid[] old = [_irrTex, _visTex, _emitTex, _irrBlurTex, _blurTmpA, _blurTmpB];
			_irrTex = Regrow(_irrTex, irr, half, new Color(0, 0, 0, 0));
			_visTex = Regrow(_visTex, vis, RenderingDevice.DataFormat.R16Sfloat, new Color(1e4f, 0, 0, 0));
			_emitTex = Regrow(_emitTex, irr, half, new Color(0, 0, 0, 0));
			_irrBlurTex = Regrow(_irrBlurTex, irr, half, new Color(0, 0, 0, 0));
			_blurTmpA = Regrow(_blurTmpA, irr, half, new Color(0, 0, 0, 0));
			_blurTmpB = Regrow(_blurTmpB, irr, half, new Color(0, 0, 0, 0));
			_gpuTilesX = newX;
			_gpuTilesY = newY;
			_irradianceTexture.TextureRdRid = _irrTex;
			_visibilityTexture.TextureRdRid = _visTex;
			if (_irrBlurTex.IsValid)
				_irradianceBlurTexture.TextureRdRid = _irrBlurTex;
			CreateUniformSets();
			foreach (Rid t in old)
				if (t.IsValid)
					_rd.FreeRid(t);
			RCGILog.Info($"RC: atlas grown to {newX}x{newY} tiles");
		});
		return true;
	}

	private void ApplyMode()
	{
		if (_scene == null || !Active)
			return;
		if (_enabled && _layoutOk)
			_scene.Mode = RCGI.ModeRc;
		else if (_scene.Mode == RCGI.ModeRc)
			_scene.Mode = RCGI.ModeOff;
	}

	/// 4 texels per region for the materials: [min, blend], [max, 0], [level-0 origin, spacing],
	/// [level-0 counts, first global level-0 probe].
	private float[] PackRegionTexture()
	{
		var f = new float[Math.Max(_regions.Count, 1) * 16];
		for (int r = 0; r < _regions.Count; r++)
		{
			RegionInfo region = _regions[r];
			Entry e0 = _entries[region.FirstEntry];
			int o = r * 16;
			RCGI.PutVec4(f, o + 0, region.Min, region.Blend);
			Vector3I wb = e0.Wrap / BrickSize; // whole bricks, 8 bits each (rc_sample)
			RCGI.PutVec4(f, o + 4, region.Max, wb.X + 256 * wb.Y + 65536 * wb.Z);
			RCGI.PutVec4(f, o + 8, e0.Origin, e0.Spacing);
			RCGI.PutVec4(f, o + 12, new Vector3(e0.Counts.X, e0.Counts.Y, e0.Counts.Z), e0.PdOffset);
		}
		return f;
	}

	/// 2 vec4 per region for the compute passes: [min, blend], [max, level-0 entry].
	private float[] PackRegionBuffer()
	{
		var f = new float[Math.Max(_regions.Count, 1) * 8];
		for (int r = 0; r < _regions.Count; r++)
		{
			RCGI.PutVec4(f, r * 8 + 0, _regions[r].Min, _regions[r].Blend);
			RCGI.PutVec4(f, r * 8 + 4, _regions[r].Max, _regions[r].FirstEntry);
		}
		return f;
	}

	private void UpdateMaterialParams()
	{
		if (!Active)
			return;
		_scene.SetMaterialParam(RCGISN.rc_energy, Energy);
		_scene.SetMaterialParam(RCGISN.rc_gamma, Mathf.Max(Gamma, 0.01f));
		_scene.SetMaterialParam(RCGISN.rc_irradiance, _scene.Blur > 0f && BlurAtlasReady ? _irradianceBlurTexture : _irradianceTexture);
		_scene.SetMaterialParam(RCGISN.rc_visibility, _visibilityTexture);
		_scene.SetMaterialParam(RCGISN.rc_probe_data, _probeDataTexture);
		_scene.SetMaterialParam(RCGISN.rc_region_table, _regionTable);
		_scene.SetMaterialParam(RCGISN.rc_region_count, _regions.Count);
		_scene.SetMaterialParam(RCGISN.rc_vis_res, VisibilityResolution);
		_scene.SetMaterialParam(RCGISN.rc_vis_range, VisibilityRange);
		_scene.SetMaterialParam(RCGISN.rc_tile, IrradianceResolution);
		_scene.SetMaterialParam(RCGISN.rc_normal_bias, NormalBias);
		_scene.SetMaterialParam(RCGISN.rc_view_bias, ViewBias);
		_scene.SetMaterialParam(RCGISN.rc_use_visibility, UseVisibility);
		_scene.SetMaterialParam(RCGISN.rc_smooth_visibility, SmoothVisibility);
	}

	/// Applies Energy / biases / the visibility toggle to the materials now. Optional: _Process applies
	/// them whenever they change (RCGI inspector, HUD, code).
	public void ApplyTuning()
	{
		JoinFrame();
		UpdateMaterialParams();
		_appliedTuning = TuningSignature();
	}

	private (float, float, float, float, bool, float, bool, float) _appliedTuning;
	private (float, float, float, float, bool, float, bool, float) TuningSignature() =>
		(Energy, Gamma, NormalBias, ViewBias, UseVisibility, VisibilityRange, SmoothVisibility, _scene.Blur > 0f && BlurAtlasReady ? _scene.Blur : 0f);

	// ---------------------------------------------------------------- visibility maps

	private void EnqueueVisibility(int gp)
	{
		if (_visPending[gp])
			return;
		_visPending[gp] = true;
		_visQueue.Enqueue(gp);
	}

	/// Re-queue visibility maps of level-0 probes (any region) within their visibility range of `changed`.
	private void EnqueueVisibilityRegion(Aabb changed)
	{
		foreach (RegionInfo region in _regions)
		{
			Entry e0 = _entries[region.FirstEntry];
			Aabb reach = changed.Grow(VisibilityRange * e0.Spacing);
			GridRange(e0, reach, (i) =>
			{
				int gp = e0.PdOffset + i;
				if (_probeData[gp * 4 + 3] > 0.5f)
					EnqueueVisibility(gp);
			});
		}
	}

	private int[] TakeVisibilityBatch()
	{
		int n = Math.Min(_visQueue.Count, Math.Max(VisibilityProbesPerFrame, 0));
		var batch = new int[n];
		for (int k = 0; k < n; k++)
		{
			int gp = _visQueue.Dequeue();
			_visPending[gp] = false;
			batch[k] = gp < _probeData.Length / 4 && _probeData[gp * 4 + 3] > 0.5f ? gp : -1;
		}
		return batch;
	}

	/// Calls action(probeIndex) for every probe of entry e whose grid cell overlaps `region` (+1 cell).
	private static void GridRange(Entry e, Aabb region, Action<int> action)
	{
		Vector3 lo = (region.Position - e.Origin) / e.Spacing;
		Vector3 hi = (region.End - e.Origin) / e.Spacing;
		int x0 = Mathf.Max(0, Mathf.FloorToInt(lo.X) - 1), x1 = Mathf.Min(e.Counts.X - 1, Mathf.CeilToInt(hi.X) + 1);
		int y0 = Mathf.Max(0, Mathf.FloorToInt(lo.Y) - 1), y1 = Mathf.Min(e.Counts.Y - 1, Mathf.CeilToInt(hi.Y) + 1);
		int z0 = Mathf.Max(0, Mathf.FloorToInt(lo.Z) - 1), z1 = Mathf.Min(e.Counts.Z - 1, Mathf.CeilToInt(hi.Z) + 1);
		for (int z = z0; z <= z1; z++)
		for (int y = y0; y <= y1; y++)
		for (int x = x0; x <= x1; x++)
			action(e.Index(new Vector3I(x, y, z)));
	}

	// ---------------------------------------------------------------- merge masks

	private const byte MaskQueued = 1, MaskQueuedMoving = 2; // _maskPending

	/// moving: only for something still moving (its brick's re-merge is moving work, MovingUpdateRate).
	private void EnqueueMask(int e, int probe, bool moving = false)
	{
		Entry entry = _entries[e];
		if (entry.IsTop)
			return;
		if (_brickOfProbe != null && _brickOfProbe[e][probe] == null)
			return; // its brick was dropped (no rays)
		if (entry.Level == 0 && _probeData[(entry.PdOffset + probe) * 4 + 3] < 0.5f)
			return; // disabled level-0 probe: never merged
		if (_maskPending[e][probe] != 0)
		{
			if (!moving && _maskPending[e][probe] == MaskQueuedMoving)
			{
				_maskPending[e][probe] = MaskQueued; // something static wants it too: not paced any more
				_maskQueue[e].Enqueue(probe);
			}
			return;
		}
		_maskPending[e][probe] = moving ? MaskQueuedMoving : MaskQueued;
		if (moving)
			_movingMaskQueue.Enqueue((e, probe));
		else
			_maskQueue[e].Enqueue(probe);
	}

	/// Re-queue merge masks whose segments could cross `changed`: probe-to-upper-probe segments reach
	/// ~1.75 upper spacings, parallax segments sit at the entry's interval end (t_end) from the probe.
	private void EnqueueMaskRegion(Aabb changed, bool moving = false)
	{
		for (int ei = 0; ei < _entries.Length; ei++)
		{
			Entry e = _entries[ei];
			if (e.IsTop)
				continue;
			// While it moves, only the fine levels: a coarse level's masks reach its whole ray interval (many
			// metres) around the object - ~16k probes per hand-over for one spinning block - for a small
			// leak-guard change far away. All levels are redone where it stops (moving: false).
			if (moving && e.Level >= MovingMaskLevels)
				continue;
			float margin = e.TEnd + _entries[e.Upper].Spacing * 1.75f + (e.Level == 0 ? e.Spacing * MaxRelocation : 0f);
			int entryIndex = ei;
			GridRange(e, changed.Grow(margin), i => EnqueueMask(entryIndex, i, moving));
		}
	}

	/// Share of MaskRaysPerFrame for masks around things still moving, on MovingUpdateRate's updates only: they
	/// are leak guards tracing long rays, and with a door moving their queue took the whole of it every frame
	/// (~1.8 ms of GPU). Where it stops they are all redone at once.
	private const int MovingMaskShare = 4;
	private List<int>[] _movingMasks = []; // per entry

	private long TakeMovingMasks(long budget)
	{
		if (_movingMasks.Length != _entries.Length)
		{
			_movingMasks = new List<int>[_entries.Length];
			for (int e = 0; e < _movingMasks.Length; e++)
				_movingMasks[e] = [];
		}
		foreach (List<int> l in _movingMasks)
			l.Clear();
		long spent = 0;
		while (_movingTurn && _movingMaskQueue.Count > 0 && spent < budget)
		{
			(int e, int probe) = _movingMaskQueue.Dequeue();
			if (e >= _entries.Length || _maskPending[e] == null || probe >= _maskPending[e].Length || _maskPending[e][probe] != MaskQueuedMoving)
				continue; // gone, or in the other queue by now
			_maskPending[e][probe] = 0;
			if (_brickOfProbe[e][probe] is Brick owner)
			{
				owner.MergeGen = Math.Max(owner.MergeGen, 1);
				owner.MovingFrame = _frame;
				owner.MoverWork = true;
			}
			_mergePending = true;
			_movingMasks[e].Add(probe);
			spent += _entries[e].Dirs;
		}
		return spent;
	}

	/// Takes up to MaskRaysPerFrame probe directions of mask work. Returns the concatenated probe list;
	/// offsets/counts per entry.
	private int[] TakeMaskBatch(out int[] offsets, out int[] counts)
	{
		offsets = new int[_entries.Length];
		counts = new int[_entries.Length];
		var list = new List<int>();
		long budget = Math.Max(MaskRaysPerFrame, 1);
		budget -= TakeMovingMasks(budget / MovingMaskShare);
		for (int e = 0; e < _entries.Length; e++)
		{
			offsets[e] = list.Count;
			list.AddRange(_movingMasks[e]);
			counts[e] = _movingMasks[e].Count;
			if (_maskQueue[e] == null)
				continue;
			int dirs = _entries[e].Dirs;
			while (_maskQueue[e].Count > 0 && budget >= dirs)
			{
				int probe = _maskQueue[e].Dequeue();
				if (_maskPending[e][probe] == 0)
					continue; // done already
				_maskPending[e][probe] = 0;
				// New masks change this probe's merge: re-merge its brick this frame (masks run first).
				Brick owner = _brickOfProbe[e][probe];
				if (owner != null)
				{
					owner.MergeGen = Math.Max(owner.MergeGen, 1);
					owner.OtherWork = true;
				}
				_mergePending = true;
				list.Add(probe);
				budget -= dirs;
			}
			counts[e] = list.Count - offsets[e];
		}
		return list.ToArray();
	}

	// ---------------------------------------------------------------- change detection

	/// Boxes that moved or were shown/hidden: re-queue visibility maps and merge masks nearby and mark the
	/// bricks whose rays could see them.
	/// Box and mesh slots that moved, were shown/hidden, changed colour, or were added / removed
	/// (spawned or freed nodes). Tracked per slot - box slot i at i, mesh slot m at MaxBoxes + m - so
	/// slot numbers stay valid as things come and go. Changes are merged per node first: an animated
	/// skinned mesh moves dozens of bone pieces at once, and marking each separately would repeat the
	/// region work dozens of times.
	private void DetectGeometryChanges()
	{
		_movedByNode.Clear();
		_recolouredByNode.Clear();
		_slidingByNode.Clear();
		_slidingNow.Clear();
		_moverBoxesNow.Clear();
		_dynamicNow.Clear();
		_moverLocalsNow.Clear();
		_slidingPlace.Clear();
		_skinnedByNode.Clear();
		IReadOnlyList<RCGI.BoxSource> boxes = _scene.Boxes;
		IReadOnlyList<RCGI.MeshSource> meshes = _scene.Meshes;
		bool first = _prevBoxTransform == null;
		long clock = _scene.GeometryClock;
		// Per-primitive state, boxes at even and mesh pieces at odd indices (both grow without limit).
		int need = 2 * Math.Max(boxes.Count, meshes.Count) + 2;
		if (first || _prevAlive.Length < need)
		{
			int n = Math.Max(need, (_prevAlive?.Length ?? 0) * 3 / 2);
			Array.Resize(ref _prevBoxTransform, n);
			Array.Resize(ref _prevBoxVisible, n);
			Array.Resize(ref _prevBoxAlbedo, n);
			Array.Resize(ref _prevBoxEmission, n);
			Array.Resize(ref _prevAlive, n);
			Array.Resize(ref _prevBounds, n);
			Array.Resize(ref _prevNode, n);
			Array.Resize(ref _prevTransparent, n);
		}
		for (int slot = 0; slot < boxes.Count + meshes.Count; slot++)
		{
			bool isBox = slot < boxes.Count;
			int m = slot - boxes.Count;
			int k = isBox ? 2 * slot : 2 * m + 1;
			// Only what the scene saw change since our last look (it stamps added / removed / moved /
			// shown / recoloured primitives): the cost follows the changes, not the world size.
			if (!first && _scene.PrimStamp(slot) <= _seenGeometryClock)
				continue;
			MeshInstance3D node = isBox ? boxes[slot].Node : meshes[m].Node;
			// Reflection-only meshes (hair cards, deformed skeleton meshes) don't touch the probes: as gone. So
			// do moving objects the GI leaves out while they move (RCGI.MovingObjectsAffectGi off): going
			// dynamic is their removal (its old area re-traced once), settling is their coming back.
			bool present = isBox ? boxes[slot].Alive && IsInstanceValid(node) : _scene.MeshTraced(m) && !meshes[m].ReflectOnly;
			bool dynamic = present && _scene.PrimDynamic(slot);
			bool alive = present && !dynamic;
			if (dynamic && !_scene.PrimLoose(slot)) // (small loose objects: nothing at all, moving or not)
				TrackDynamic(slot, isBox, m, node);
			if (!alive)
			{
				if (_prevAlive[k] && !first)
					AddToRegion(_movedByNode, _prevNode[k], _prevBounds[k]); // removed: its area changes
				if (_prevAlive[k] && !first && Glows(_prevBoxEmission[k]))
					_emitterChanges.Add(_prevBounds[k]);
				if (_prevAlive[k] && !first && (isBox || meshes[m].Skeleton == null))
				{
					AddPlacementDirty(_prevBounds[k]);
				}
				_prevAlive[k] = false;
				continue;
			}
			// Changes are grouped per node, and a skeleton mesh's skinned meshes (body, clothes, hair...) per
			// skeleton: one mark for the whole skeleton mesh instead of one per mesh, each with every lamp shadow.
			Node key = !isBox && meshes[m].Skeleton != null && IsInstanceValid(meshes[m].Skeleton) ? meshes[m].Skeleton : node;
			if (!isBox)
				_skinnedByNode[key] = meshes[m].Skeleton != null;
			Transform3D xf = isBox ? _scene.BoxTransform(slot) : _scene.MeshTransform(m);
			bool visible = _scene.PrimVisible(slot);
			bool transparent = isBox ? boxes[slot].Transparent : meshes[m].Transparent;
			Color albedo, emission;
			if (isBox)
				_scene.BoxColors(slot, out albedo, out emission);
			else
				_scene.MeshColors(m, out albedo, out emission);
			// Bounds only when the transform changed (most of the level is static).
			Aabb bounds = !first && _prevAlive[k] && _prevNode[k] == node && xf == _prevBoxTransform[k] ? _prevBounds[k]
				: isBox ? xf * new Aabb(-boxes[slot].Size * 0.5f, boxes[slot].Size)
				: _scene.MeshBounds(m, xf);
			bool slid = false;
			if (!first)
			{
				if (!_prevAlive[k] || _prevNode[k] != node)
					AddToRegion(_movedByNode, key, bounds); // added (or the slot was reused)
				else if (visible != _prevBoxVisible[k])
					AddToRegion(_movedByNode, key, _prevBounds[k].Merge(bounds)); // shown / hidden: at once
				else if (xf != _prevBoxTransform[k] && !xf.IsEqualApprox(_prevBoxTransform[k]))
				{
					if (!isBox && meshes[m].Skeleton != null)
					{
						AddToRegion(_movedByNode, key, _prevBounds[k].Merge(bounds)); // skeleton meshes: paced already
					}
					else
					{
						slid = true;
						AddToRegion(_slidingByNode, key, _prevBounds[k].Merge(bounds)); // see UpdateMoving
						AddToRegion(_slidingNow, key, bounds);
						AddMoverBox(key, xf, isBox ? new Transform3D(Basis.FromScale(boxes[slot].Size * 0.5f), Vector3.Zero) : MeshBox(m));
					}
				}
				else if ((albedo != _prevBoxAlbedo[k] && !albedo.IsEqualApprox(_prevBoxAlbedo[k]))
					|| (emission != _prevBoxEmission[k] && !emission.IsEqualApprox(_prevBoxEmission[k]))
					|| transparent != _prevTransparent[k])
				{
					// Same geometry, new colour: new direct light. Glass (now or before): what rays pass
					// through changed, which only a full trace redoes (cached per-ray transmittance).
					if (transparent || _prevTransparent[k])
						AddToRegion(_movedByNode, key, bounds);
					else
						AddToRegion(_recolouredByNode, key, bounds);
				}
				// Static geometry moved / came / went / changed glow: probe placement around it is stale.
				if (isBox || meshes[m].Skeleton == null)
				{
					bool placementChange = !_prevAlive[k] || _prevNode[k] != node
						|| (xf != _prevBoxTransform[k] && !xf.IsEqualApprox(_prevBoxTransform[k]))
						|| Glows(emission) != Glows(_prevBoxEmission[k]) || transparent != _prevTransparent[k];
					if (placementChange)
					{
						Aabb area = _prevAlive[k] ? _prevBounds[k].Merge(bounds) : bounds;
						// Only moved (same glow, same glass): placed again where it stops (UpdateMoving).
						// Following it re-placed probes around it every ProbeUpdateInterval, and each probe
						// moved or switched re-queued its visibility map and merge masks: ~0.25 ms of GPU a
						// frame for one spinning block. Meanwhile MovingProbeMargin keeps the probes around
						// it on and the surface shader leaves out those it is inside (rc_mover_boxes).
						bool onlyMoved = slid && Glows(emission) == Glows(_prevBoxEmission[k]) && transparent == _prevTransparent[k];
						if (onlyMoved)
							AddToRegion(_slidingPlace, key, area);
						else
							AddPlacementDirty(area);
					}
				}
				// A glowing object that changed in any way (the scene stamped it): its light at every probe
				// it reaches, old and new place.
				if (Glows(emission) || (_prevAlive[k] && Glows(_prevBoxEmission[k])))
					_emitterChanges.Add(_prevAlive[k] ? _prevBounds[k].Merge(bounds) : bounds);
			}
			_prevAlive[k] = true;
			_prevNode[k] = node;
			_prevBounds[k] = bounds;
			_prevBoxTransform[k] = xf;
			_prevBoxVisible[k] = visible;
			_prevBoxAlbedo[k] = albedo;
			_prevBoxEmission[k] = emission;
			_prevTransparent[k] = transparent;
		}
		_seenGeometryClock = clock;
		UpdateMoving();
		UpdateSkeletonMeshZones();
		foreach (var (node, changed) in _movedByNode)
		{
			// Skeleton meshes don't affect merge masks / visibility maps (the GPU passes skip them too).
			if (!_skinnedByNode.GetValueOrDefault(node))
			{
				EnqueueVisibilityRegion(changed);
				EnqueueMaskRegion(changed);
			}
			bool skinned = _skinnedByNode.GetValueOrDefault(node);
			float reach = skinned ? Mathf.Max(SkeletonMeshReach, 0.5f) : ChangeReach(changed);
			_markingSkeletonMesh = skinned;
			MarkChanged(changed, ModeFull, reach);
			MarkShadowsChanged(changed, reach);
			_markingSkeletonMesh = false;
		}
		foreach (Aabb changed in _recolouredByNode.Values)
			MarkChanged(changed, ModeRelight, ChangeReach(changed));
		foreach (Aabb changed in _emitterChanges)
			MarkEmitterChanged(changed);
		_emitterChanges.Clear();
		if (_replaceTask != null)
		{
			// Chunks the task finished (nearest the camera first) come on now; the rest as they finish.
			bool done = _replaceTask.IsCompleted;
			var (zoneChanged, jobs) = (_replaceChanged, _replaceJobs);
			if (done)
				_replaceTask = null;
			ApplyRePlace(zoneChanged, jobs, final: done);
			if (done && _replaceCancel)
				foreach (var (area, geometry) in zoneChanged)
					AddPlacementDirty(area, geometry); // cancelled: what it didn't finish is placed again
			if (done)
				_replaceCancel = false;
		}
		// While geometry keeps moving, re-place at most every ProbeUpdateInterval (the first change after a
		// quiet spell goes right away); whatever moved since is picked up by the next one. Placement for
		// new ground (scrolling, volumes streaming in) isn't held back.
		if (_replaceTask == null && _placementDirty.Count > 0
			&& (Time.GetTicksMsec() - _lastRePlaceMs >= (ulong)(Mathf.Max(_scene.ProbeUpdateInterval, 0f) * 1000f)
				|| !_placementDirty.Any(c => c.Geometry)))
		{
			// Static geometry changed: placement's view of the level is read from the nodes on the main
			// thread first (CaptureInputs, before the next frame's work), then the re-place starts.
			if (!_placementGeometryFresh && _placementDirty.Any(c => c.Geometry))
			{
				_wantPlacementGeometry = true;
				return;
			}
			_placementGeometryFresh = false;
			_lastRePlaceMs = Time.GetTicksMsec();
			var dirty = new List<(Aabb, bool)>(_placementDirty);
			_placementDirty.Clear();
			StartRePlace(dirty);
		}
	}

	private sealed class RePlaceJob
	{
		public int Entry;
		public Entry E0; // the entry as it was at the start (the task places from it)
		public int[] Probes; // storage indices at the start
		public Vector3I[] World; // their world grid coords (E0.Base + logical): where results apply after a scroll
		public (Vector3 Offset, bool Keep)[] Results;
		public PlacementParams Params; // made on the main thread (skeleton mesh zones snapshot)
		public int Epoch; // the entry's ScrollEpoch (layout: region added / removed) when started
		public volatile int Done; // probes [0, Done) are placed (the task publishes after each chunk)
		public int Applied; // probes [0, Applied) were applied (ApplyRePlace)
	}

	private System.Threading.Tasks.Task _replaceTask;
	private List<(Aabb Box, bool Geometry)> _replaceChanged;
	private List<RePlaceJob> _replaceJobs;
	private volatile bool _replaceCancel; // the camera left most of what the running task places
	private const int RePlaceChunk = 2048;

	/// Probe placement around static geometry that moved (at most every RCGI.ProbeUpdateInterval while it moves),
	/// new ground a camera volume scrolled onto and volumes streaming in. Computed on a background task,
	/// nearest the camera first and in chunks: ApplyRePlace turns each chunk on as soon as it's done.
	private void StartRePlace(List<(Aabb Box, bool Geometry)> changed)
	{
		// The placement geometry was read from the nodes (main thread) only if static geometry changed (see
		// DetectGeometryChanges): a scrolled region or a skeleton mesh zone re-places probes in an unchanged
		// world. Its distance field is then built on the task below, before placing.
		bool buildSdf = _placementSdfStale;
		_placementSdfStale = false;
		Vector3 cam = _inCam ?? Vector3.Zero;
		var jobs = new List<RePlaceJob>();
		foreach (RegionInfo region in _regions)
		{
			Entry e0 = _entries[region.FirstEntry];
			var pp = new PlacementParams(this, e0);
			var probes = new HashSet<int>();
			foreach (var (area, geometry) in changed)
			{
				Aabb zone = geometry ? area.Grow(pp.Reach) : area;
				if (zone.Intersects(new Aabb(region.Min, region.Max - region.Min)))
					GridRange(e0, zone, i => probes.Add(i));
			}
			if (probes.Count == 0)
				continue;
			int[] list = [.. probes];
			var dist = new float[list.Length];
			for (int k = 0; k < list.Length; k++)
				dist[k] = (e0.Origin + (Vector3)e0.Logical(list[k]) * e0.Spacing).DistanceSquaredTo(cam);
			Array.Sort(dist, list); // nearest the camera first
			var world = new Vector3I[list.Length];
			for (int k = 0; k < list.Length; k++)
				world[k] = e0.Base + e0.Logical(list[k]);
			jobs.Add(new RePlaceJob { Entry = region.FirstEntry, E0 = e0, Probes = list, World = world,
				Results = new (Vector3, bool)[list.Length], Params = pp, Epoch = e0.ScrollEpoch });
		}
		_replaceChanged = changed;
		_replaceJobs = jobs;
		_replaceCancel = false;
		var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, System.Environment.ProcessorCount / 2) };
		_replaceTask = System.Threading.Tasks.Task.Run(() =>
		{
			if (buildSdf)
				_scene.BuildPlacementSdf();
			_scene.SceneDistance(Vector3.Zero, 0f); // lookup grids built here, before the parallel loop
			_scene.EmissiveDistance(Vector3.Zero, 0f);
			foreach (RePlaceJob job in jobs)
			{
				Entry e0 = job.E0;
				PlacementParams pp = job.Params;
				for (int from = 0; from < job.Probes.Length && !_replaceCancel; from += RePlaceChunk)
				{
					int to = Math.Min(from + RePlaceChunk, job.Probes.Length);
					Parallel.For(from, to, options, k =>
					{
						PlaceOne(e0, job.Probes[k], pp, out Vector3 off, out bool keep);
						job.Results[k] = (off, keep);
					});
					job.Done = to;
				}
			}
		});
	}

	/// After a level-0 entry scrolled: a running placement whose unfinished probes are now mostly outside
	/// the region (the camera jumped away) is cancelled, so placement for where the camera is starts now.
	private void CheckRePlaceRelevance(int ei)
	{
		if (_replaceTask == null || _replaceCancel || _replaceJobs == null)
			return;
		Entry e = _entries[ei];
		int inside = 0, left = 0;
		foreach (RePlaceJob job in _replaceJobs)
		{
			if (job.Entry != ei)
				continue;
			for (int k = job.Done; k < job.Probes.Length; k++)
			{
				Vector3I l = job.World[k] - e.Base;
				if (l.X >= 0 && l.Y >= 0 && l.Z >= 0 && l.X < e.Counts.X && l.Y < e.Counts.Y && l.Z < e.Counts.Z)
					inside++;
				else
					left++;
			}
		}
		if (left > inside)
			_replaceCancel = true;
	}

	/// The re-placed probes (StartRePlace) applied: moved probes are re-traced
	/// with new visibility maps and merge masks; probes coming on take a spare atlas slot (the atlas grows
	/// when none is left) and, in a brick that was empty, get the brick added (AddBrick); probes going off
	/// free theirs. Only past the hard limits (atlas texture size, ray count) is the GI rebuilt instead.
	private static (List<int> On, HashSet<int> Off) ProbeEdits(Dictionary<Brick, (List<int> On, HashSet<int> Off)> edits, Brick b)
	{
		if (!edits.TryGetValue(b, out var e))
			edits[b] = e = ([], []);
		return e;
	}

	private void ApplyRePlace(List<(Aabb Box, bool Geometry)> changed, List<RePlaceJob> jobs, bool final)
	{
		bool rebuild = false;
		int movedCount = 0, onCount = 0, offCount = 0;
		var created = new List<Brick>();
		var touched = new HashSet<Brick>(); // bricks whose probes moved, came on or went off
		var probeEdits = new Dictionary<Brick, (List<int> On, HashSet<int> Off)>();
		var changedProbes = new List<(int Entry, int Probe)>();
		foreach (RePlaceJob job in jobs)
		{
			int e = job.Entry;
			Entry e0 = _entries[e];
			int done = job.Done, from = job.Applied;
			job.Applied = done;
			if (job.Epoch != e0.ScrollEpoch)
				continue; // its region was removed (or another took its place) meanwhile
			var results = job.Results;
			for (int k = from; k < done; k++)
			{
				// Results belong to world grid cells: after a scroll, to the storage slot that holds the
				// cell now (none if it left the region).
				Vector3I l = job.World[k] - e0.Base;
				if (l.X < 0 || l.Y < 0 || l.Z < 0 || l.X >= e0.Counts.X || l.Y >= e0.Counts.Y || l.Z >= e0.Counts.Z)
					continue;
				int i = e0.Index(l), gp = e0.PdOffset + i;
				var (off, keep) = results[k];
				bool wasOn = _probeData[gp * 4 + 3] > 0.5f;
				var oldOff = new Vector3(_probeData[gp * 4], _probeData[gp * 4 + 1], _probeData[gp * 4 + 2]);
				bool moved = keep && wasOn && !off.IsEqualApprox(oldOff);
				if (keep == wasOn && !moved)
					continue;
				Vector3I coord = new(i % e0.Counts.X / BrickSize, i / e0.Counts.X % e0.Counts.Y / BrickSize,
					i / (e0.Counts.X * e0.Counts.Y) / BrickSize);
				if (keep && !wasOn)
				{
					// Coming on: needs ray storage (its brick, added if it was empty) and an atlas slot.
					if (!_brickAt[e].TryGetValue(coord, out Brick b))
						b = AddBrick(e, coord, created);
					if (b == null || (_freeSlots.Count == 0 && !GrowAtlas()))
					{
						rebuild = true;
						continue;
					}
					int slot = _freeSlots.Pop();
					_probeData[gp * 4 + 3] = slot + 1 + ProbePending; // until it has light (UpdatePendingProbes)
					_pendingProbes[gp] = _frame;
					ProbeEdits(probeEdits, b).On.Add(i); // b.Probes rebuilt once per brick below
					_brickOfProbe[e][i] = b;
					touched.Add(b);
					onCount++;
				}
				else if (!keep && wasOn)
				{
					_freeSlots.Push(SlotOf(gp));
					_probeData[gp * 4 + 3] = 0f;
					_pendingProbes.Remove(gp);
					Brick b = _brickOfProbe[e][i];
					if (b != null)
					{
						ProbeEdits(probeEdits, b).Off.Add(i);
						touched.Add(b);
					}
					_brickOfProbe[e][i] = null;
					offCount++;
				}
				else
				{
					movedCount++;
					touched.Add(_brickOfProbe[e][i]);
				}
				_probeData[gp * 4] = off.X;
				_probeData[gp * 4 + 1] = off.Y;
				_probeData[gp * 4 + 2] = off.Z;
				changedProbes.Add((e, i));
			}
		}
		foreach (var (b, (on, off)) in probeEdits)
		{
			var probes = new List<int>(b.Probes.Length + on.Count);
			foreach (int p in b.Probes)
				if (!off.Contains(p))
					probes.Add(p);
			probes.AddRange(on);
			probes.Sort();
			b.Probes = probes.ToArray();
			b.Cost = (long)b.Probes.Length * _entries[b.Entry].Dirs;
		}
		// Bricks that gained probes merge from the level above: make sure those bricks exist (in a
		// scrolled region the level above may have moved past them).
		foreach (Brick b in touched)
			if (b != null && b.Probes.Length > 0 && !_entries[b.Entry].IsTop)
				LinkUp(b, created);
		if (created.Count > 0)
			FinishNewBricks(created);
		if (changedProbes.Count > 0)
		{
			ActiveProbes0 += onCount - offCount;
			MovedProbes0 += movedCount;
			_workListCapacity = 0;
			foreach (Brick b in _bricks)
				_workListCapacity += b.Probes.Length;
			UploadProbeData();
			foreach (var (e, i) in changedProbes)
			{
				int gp = _entries[e].PdOffset + i;
				if (_probeData[gp * 4 + 3] > 0.5f)
					EnqueueVisibility(gp);
				EnqueueMask(e, i);
			}
			// Their rays start somewhere else now: the bricks whose probes changed (all a skeleton mesh zone
			// changes), and around a geometry change everything that sees it (below, once). Around something
			// still moving that's moving work (paced; it's placed again as it goes, and once it stops).
			bool moving = MovingRePlace(changed);
			foreach (Brick b in touched)
				if (b != null)
				{
					bool near = moving || NearMoving(b.Bounds);
					long now = System.Diagnostics.Stopwatch.GetTimestamp();
					_markingScroll = IsScrollNew(b, now) && !near; // new ground's probes coming on
					if (_markingScroll)
						b.ScrollTicks = now;
					// Probes moved only because a skeleton mesh zone moved or ground scrolled in: the world
					// didn't change. Paced and settling like a skeleton mesh change - as a static change its
					// SettleUpdates bounce generations spread over the whole scene every time the player walked.
					_markingSkeletonMesh = !near && !_markingScroll && !GeometryChangeAt(changed, b.Bounds);
					MarkBrick(b, ModeFull, near);
					_markingScroll = _markingSkeletonMesh = false;
				}
			_rpMoved += movedCount;
			_rpOn += onCount;
			_rpOff += offCount;
			_rpBricks += created.Count;
		}
		if (final)
		{
			foreach (var (area, geometry) in changed)
				if (geometry)
				{
					bool moving = NearMoving(area);
					MarkChanged(area, ModeFull, moving ? ChangeReach(area) : float.PositiveInfinity, moving);
				}
			if (_rpMoved + _rpOn + _rpOff > 0)
				RCGILog.Info($"RC: probes re-placed around a change: {_rpMoved} moved, {_rpOn} on, {_rpOff} off" +
					(_rpBricks > 0 ? $", {_rpBricks} bricks added" : "") + (_replaceCancel ? " (cancelled: the camera left)" : ""));
			_rpMoved = _rpOn = _rpOff = _rpBricks = 0;
		}
		if (rebuild)
		{
			RCGILog.Info("RC: probes must come on past the GI's limits (atlas or ray storage): rebuilding the GI");
			OnMain(_scene.RequestRebuild);
		}
	}

	private int _rpMoved, _rpOn, _rpOff, _rpBricks; // a running placement's applied chunks, for its log line

	private static int NeighbourIndex(int x, int y, int z) => (x + 1) + 3 * (y + 1) + 9 * (z + 1);

	/// The bricks around b (itself in the middle; null where there is none), by logical position - in a
	/// scrolled region the storage grid wraps around. Cached: cleared when the level scrolls
	/// (ScrollEntry) or a brick is added next to it (AddBrick).
	private Brick[] Neighbours(Brick b)
	{
		if (b.Neighbours != null)
			return b.Neighbours;
		Entry en = _entries[b.Entry];
		Dictionary<Vector3I, Brick> at = _brickAt[b.Entry];
		Vector3I nb = en.BrickCounts, l = en.LogicalBrick(b.Coord);
		var arr = new Brick[27];
		for (int z = -1; z <= 1; z++)
		for (int y = -1; y <= 1; y++)
		for (int x = -1; x <= 1; x++)
		{
			Vector3I q = l + new Vector3I(x, y, z);
			if (q.X >= 0 && q.Y >= 0 && q.Z >= 0 && q.X < nb.X && q.Y < nb.Y && q.Z < nb.Z)
				at.TryGetValue(en.StorageBrick(q), out arr[NeighbourIndex(x, y, z)]);
		}
		return b.Neighbours = arr;
	}

	/// probe_data w of a probe that is on but not lit yet (rc_common PROBE_PENDING): its atlas tiles still
	/// hold whatever probe used the slot before, so sampling skips it until UpdatePendingProbes clears it.
	private const float ProbePending = 4194304f;
	private readonly Dictionary<int, ulong> _pendingProbes = []; // global level-0 probe -> frame it came on

	/// Atlas slot of global level-0 probe gp (on: pending or not).
	private int SlotOf(int gp)
	{
		float w = _probeData[gp * 4 + 3];
		return (int)((w >= ProbePending ? w - ProbePending : w) + 0.5f) - 1;
	}

	/// Pending probes whose brick has been merged since they came on (its irradiance pass wrote their
	/// light) and whose visibility map has been traced: ready to be sampled.
	private void UpdatePendingProbes()
	{
		if (_pendingProbes.Count == 0)
			return;
		List<int> ready = null;
		foreach (var (gp, since) in _pendingProbes)
		{
			int e = EntryOfGlobalProbe(gp);
			Brick b = e >= 0 ? _brickOfProbe[e][gp - _entries[e].PdOffset] : null;
			if (b != null && b.MergedFrame > since && b.MergedFrame <= _frame && !_visPending[gp])
				(ready ??= []).Add(gp);
		}
		if (ready == null)
			return;
		bool fade = _scene.FadeInTime > 0f;
		long now = System.Diagnostics.Stopwatch.GetTimestamp();
		_dirtyProbeRows.Clear();
		foreach (int gp in ready)
		{
			_dirtyProbeRows.Add(gp / ProbeDataWidth);
			_pendingProbes.Remove(gp);
			if (_probeData[gp * 4 + 3] >= ProbePending)
				_probeData[gp * 4 + 3] -= ProbePending;
			if (fade)
			{
				_probeData[gp * 4 + 3] = SlotOf(gp) + 1 - FadeSpan; // fully out; UpdateFading brings it in
				_fading[gp] = now;
			}
		}
		UploadProbeRows(_dirtyProbeRows);
	}

	/// Probes fading in (RCGI.FadeInTime) -> when they started. Their slot value sits up to FadeSpan below
	/// slot + 1 (rc_probe_fade: rounding still gives the slot, every "on" test still holds).
	private readonly Dictionary<int, long> _fading = [];
	private const float FadeSpan = 0.45f;
	private readonly List<int> _fadeDone = [];

	/// Every frame: each fading probe's weight moved on with the time since it got its light.
	private void UpdateFading()
	{
		if (_fading.Count == 0)
			return;
		double time = Mathf.Max(_scene.FadeInTime, 1e-3f);
		long now = System.Diagnostics.Stopwatch.GetTimestamp();
		_fadeDone.Clear();
		_dirtyProbeRows.Clear();
		foreach (var (gp, start) in _fading)
		{
			_dirtyProbeRows.Add(gp / ProbeDataWidth);
			float w = _probeData[gp * 4 + 3];
			if (w <= 0.5f || w >= ProbePending)
			{
				_fadeDone.Add(gp); // went off (or is waiting for light again) meanwhile
				continue;
			}
			float f = (float)((now - start) / (double)System.Diagnostics.Stopwatch.Frequency / time);
			float whole = MathF.Floor(w + 0.5f);
			_probeData[gp * 4 + 3] = f >= 1f ? whole : whole - FadeSpan * (1f - f);
			if (f >= 1f)
				_fadeDone.Add(gp);
		}
		foreach (int gp in _fadeDone)
			_fading.Remove(gp);
		UploadProbeRows(_dirtyProbeRows);
	}

	private readonly HashSet<int> _dirtyProbeRows = [];
	private readonly List<int> _dirtyRowList = [];

	/// UploadProbeData for a few known rows (probes getting their light, fading in): only those are
	/// compared and sent. The whole table compared every frame cost several ms on the GI worker while
	/// anything moved (probes coming on around it fade in all the time).
	private void UploadProbeRows(HashSet<int> rows)
	{
		if (rows.Count == 0)
			return;
		int rowFloats = ProbeDataWidth * 4;
		_dirtyRowList.Clear();
		foreach (int r in rows)
			if (!_probeData.AsSpan(r * rowFloats, rowFloats).SequenceEqual(_probeDataSent.AsSpan(r * rowFloats, rowFloats)))
				_dirtyRowList.Add(r);
		if (_dirtyRowList.Count == 0)
			return;
		_dirtyRowList.Sort();
		var ranges = new List<(int Row, byte[] Bytes)>();
		for (int i = 0; i < _dirtyRowList.Count;)
		{
			int r = _dirtyRowList[i], end = r + 1;
			i++;
			while (i < _dirtyRowList.Count && _dirtyRowList[i] == end)
			{
				end++;
				i++;
			}
			var bytes = new byte[(end - r) * rowFloats * 4];
			Buffer.BlockCopy(_probeData, r * rowFloats * 4, bytes, 0, bytes.Length);
			Array.Copy(_probeData, r * rowFloats, _probeDataSent, r * rowFloats, (end - r) * rowFloats);
			ranges.Add((r, bytes));
		}
		SendProbeRanges(ranges);
	}

	private int EntryOfGlobalProbe(int gp)
	{
		foreach (RegionInfo r in _regions)
		{
			Entry e0 = _entries[r.FirstEntry];
			if (gp >= e0.PdOffset && gp < e0.PdOffset + e0.ProbeCount)
				return r.FirstEntry;
		}
		return -1;
	}

	/// Probe data changed (RePlace, scrolling, probes coming on): the rows of ProbeDataWidth probes that
	/// differ from what the GPU has go to the buffer and the materials' texture (a staging texture copied
	/// in place); the rest isn't sent. Compared here, on the caller's thread (the GI worker).
	private void UploadProbeData()
	{
		int rowFloats = ProbeDataWidth * 4, rows = _probeData.Length / rowFloats;
		var ranges = new List<(int Row, byte[] Bytes)>();
		ReadOnlySpan<float> now = _probeData, sent = _probeDataSent;
		for (int r = 0; r < rows;)
		{
			if (now.Slice(r * rowFloats, rowFloats).SequenceEqual(sent.Slice(r * rowFloats, rowFloats)))
			{
				r++;
				continue;
			}
			// A run of changed rows, bridging short unchanged gaps (fewer, larger copies).
			int end = r + 1;
			for (int gap = 0; end < rows && gap <= 4; end++)
				gap = now.Slice(end * rowFloats, rowFloats).SequenceEqual(sent.Slice(end * rowFloats, rowFloats)) ? gap + 1 : 0;
			while (end > r + 1 && now.Slice((end - 1) * rowFloats, rowFloats).SequenceEqual(sent.Slice((end - 1) * rowFloats, rowFloats)))
				end--;
			var bytes = new byte[(end - r) * rowFloats * 4];
			Buffer.BlockCopy(_probeData, r * rowFloats * 4, bytes, 0, bytes.Length);
			ranges.Add((r, bytes));
			r = end;
		}
		if (ranges.Count == 0)
			return;
		Array.Copy(_probeData, _probeDataSent, _probeData.Length);
		SendProbeRanges(ranges);
	}

	private void SendProbeRanges(List<(int Row, byte[] Bytes)> ranges)
	{
		int rowFloats = ProbeDataWidth * 4;
		RenderThread(() =>
		{
			if (_rd == null || !_probeDataBuffer.IsValid || !_probeTex.IsValid)
				return;
			foreach (var (row, bytes) in ranges)
			{
				int n = bytes.Length / (rowFloats * 4);
				_rd.BufferUpdate(_probeDataBuffer, (uint)(row * rowFloats * 4), (uint)bytes.Length, bytes);
				Rid staging = _rd.TextureCreate(ProbeTextureFormat(n, staging: true), new RDTextureView(), [bytes]);
				_rd.TextureCopy(staging, _probeTex, Vector3.Zero, new Vector3(0, row, 0), new Vector3(ProbeDataWidth, n, 1), 0, 0, 0, 0);
				_rd.FreeRid(staging);
			}
		});
	}

	private static RDTextureFormat ProbeTextureFormat(int rows, bool staging) => new()
	{
		Format = RenderingDevice.DataFormat.R32G32B32A32Sfloat,
		TextureType = RenderingDevice.TextureType.Type2D,
		Width = ProbeDataWidth,
		Height = (uint)rows,
		UsageBits = staging
			? RenderingDevice.TextureUsageBits.CanCopyFromBit | RenderingDevice.TextureUsageBits.CanUpdateBit
			: RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.CanCopyToBit
				| RenderingDevice.TextureUsageBits.CanCopyFromBit | RenderingDevice.TextureUsageBits.CanUpdateBit,
	};

	private readonly List<Aabb> _emitterChanges = [];
	private readonly Stack<int> _freeSlots = new(); // unused irradiance / visibility atlas slots
	private Dictionary<Vector3I, Brick>[] _brickAt = []; // per entry: brick grid cell -> brick
	/// Placement is stale here since the last RePlace. Geometry: static geometry changed (re-placed with
	/// the placement reach around it, and everything that sees it re-traced). Otherwise a skeleton mesh zone
	/// moved: only the probes inside it can change, and only their bricks are re-traced.
	private readonly List<(Aabb Box, bool Geometry)> _placementDirty = [];

	/// Queues an area for probe placement, merged with any queued area of its kind it touches (separate
	/// things far apart - a door and a skeleton mesh - stay separate instead of one box spanning both).
	private void AddPlacementDirty(Aabb area, bool geometry = true)
	{
		for (int i = _placementDirty.Count - 1; i >= 0; i--)
		{
			if (_placementDirty[i].Geometry != geometry || !_placementDirty[i].Box.Grow(0.5f).Intersects(area))
				continue;
			area = area.Merge(_placementDirty[i].Box);
			_placementDirty.RemoveAt(i);
		}
		_placementDirty.Add((area, geometry));
	}

	// Skeleton mesh zones (RCGI.SkeletonMeshProbeMargin): probes stay on in a box around each skeleton mesh,
	// wherever it is. The box is grown by twice the margin and only moves (re-placing probes around the
	// old and new box) once the skeleton mesh comes within the margin of its edge.
	private readonly Dictionary<Node, Aabb> _skeletonMeshNow = []; // this frame's skeleton mesh bounds (per skeleton)
	private readonly HashSet<Node> _skeletonMeshNodes = [];
	private readonly List<int> _skeletonMeshSlots = [];
	private int _skeletonMeshScanCount = -1;
	private readonly Dictionary<Node, Aabb> _skeletonMeshZones = [];
	private Aabb[] _skeletonMeshZoneSnapshot = []; // immutable: read by the placement worker (and moving object zones, RebuildProbeZones)
	private readonly List<Node> _goneSkeletonMeshes = [];

	private void UpdateSkeletonMeshZones()
	{
		float margin = Mathf.Max(_scene.SkeletonMeshProbeMargin, 0f);
		bool changed = false;
		if (margin > 0f)
			foreach (var (key, now) in _skeletonMeshNow)
			{
				Aabb need = now.Grow(margin);
				bool had = _skeletonMeshZones.TryGetValue(key, out Aabb zone);
				if (had && zone.Encloses(need))
					continue;
				Aabb box = now.Grow(2f * margin);
				if (had)
					AddPlacementDirty(zone, geometry: false);
				AddPlacementDirty(box, geometry: false);
				_skeletonMeshZones[key] = box;
				changed = true;
			}
		_goneSkeletonMeshes.Clear();
		foreach (var (key, zone) in _skeletonMeshZones)
			if (margin <= 0f || _skeletonMeshGone.Contains(key))
			{
				_goneSkeletonMeshes.Add(key);
				AddPlacementDirty(zone, geometry: false);
			}
		foreach (Node key in _goneSkeletonMeshes)
			_skeletonMeshZones.Remove(key);
		if (changed || _goneSkeletonMeshes.Count > 0 || _movingZonesChanged)
		{
			_movingZonesChanged = false;
			RebuildProbeZones();
		}
	}
	private ulong _lastRePlaceMs; // when the last RePlace started (RCGI.ProbeUpdateInterval counts from here)
	private static bool Glows(Color emission) => emission.R + emission.G + emission.B > 0f;

	/// A glowing object moved / changed / came / went: the emitter light the irradiance pass caches per
	/// probe (rc_irradiance, emitter atlas) is stale wherever it shines, far beyond the bricks a geometry
	/// change re-traces. Level-0 bricks within its reach are flagged for a re-merge that recomputes it
	/// (no re-trace; paced by MergeBudget, nearest first). Reach: where it still covers 0.005 sr.
	private void MarkEmitterChanged(Aabb box)
	{
		Vector3 s = box.Size;
		float area = s.X * s.Y + s.Y * s.Z + s.Z * s.X; // ~ its largest projected area
		float reach = Mathf.Min(Mathf.Sqrt(area / 0.005f), 32f);
		Aabb zone = box.Grow(reach);
		foreach (RegionInfo region in _regions)
			foreach (Brick b in _bricksByEntry[region.FirstEntry])
				if (b.Bounds.Intersects(zone))
				{
					b.EmitterDirty = true;
					b.MergeGen = Math.Max(b.MergeGen, 1);
					_mergePending = true;
				}
		// What it lights bounces on: rays that see the lit area take the new bounce light (cheapest mode).
		MarkChanged(zone, ModeBounce, reach);
	}

	/// Something that keeps moving (a sliding door, a lift): its area changes every frame, but redoing the
	/// change work every frame cost more than the rest of RC together (a door: ~1 ms GPU of merge-mask and
	/// visibility-map updates, 500k re-merges). The swept area is collected instead and handed on once the
	/// object has moved GiStep since the last time (bricks re-trace: the GI follows within a few cm) and
	/// MaskStep for the merge masks / visibility maps (the expensive part, only leak guards), plus at once
	/// when it starts and when it stops.
	private sealed class Moving
	{
		public Aabb Gi, Masks; // swept since the last hand-over
		public bool GiPending, MasksPending;
		public Aabb GiAt, MasksAt; // its bounds at the last hand-over
		public bool Seen;
		public long SeenTicks; // Stopwatch time it was last seen moving
		public Aabb Now, TurnAt; // its bounds now, and at the last MovingUpdateRate update (MovingTurn)
		public bool Started; // began moving this frame
		public Aabb Place; // where it went since it started (placement redone there when it stops)
		public bool PlacePending;
		public long MasksTicks; // Stopwatch time of the last mask hand-over
		public List<Transform3D> Boxes = []; // its oriented boxes where it last moved (PushMoverBoxes)
		public List<Transform3D> Locals = []; // the same relative to its node (AddMoverBox)
		public readonly List<(long Ticks, List<Transform3D> Boxes)> Trail = []; // where it was lately, oldest first
		public bool Dynamic; // left out of the GI while it moves (RCGI.PrimDynamic): only its boxes count
	}

	private const float GiStep = 0.05f, MaskStep = 0.25f; // m
	/// A moving object that has gone this far (m) since the last MovingUpdateRate update gets one now,
	/// whatever the rate: fast things (a spinning block, 12 m/s at its ends) went ~0.4 m between 30 Hz
	/// updates - most of a probe spacing - and left stale light behind them in dark streaks.
	private const float MovingTurnStep = 0.15f;
	private bool _moverOwesTurn;
	private bool _movingTurnDecided;
	private double _movingTurnShare = 1.0; // of RayBudget / MergeBudget this turn's moving work may use
	private const double MinTurnShare = 0.1; // UpdateMoving took this frame's MovingTurn (BuildWorkList uses it)
	private const int MaskRequeueBelow = 2048; // probes waiting for masks
	/// Most mask / visibility-map hand-overs per second for one moving object (besides MaskStep): they are
	/// leak guards tracing long rays (~0.25 ms of GPU a frame with a fast spinner handing over ~50 a
	/// second); where it stops is still done at once.
	private const double MovingMaskRate = 10.0;
	private const int MovingMaskLevels = 2; // cascade levels whose masks follow a moving object
	private const double StopTime = 0.1; // s
	private const double DynamicHandOver = 0.25; // s: occluder overlap after a dynamic object settles
	private readonly Dictionary<Node, Moving> _moving = [];
	private readonly Dictionary<Node, Aabb> _slidingByNode = [], _slidingNow = [], _slidingPlace = [];
	private readonly List<Node> _stopped = [];

	private void UpdateMoving()
	{
		foreach (var (node, swept) in _slidingByNode)
		{
			Aabb now = _slidingNow[node];
			bool started = !_moving.TryGetValue(node, out Moving mv);
			if (started)
				_moving[node] = mv = new Moving { TurnAt = now };
			mv.Seen = true;
			mv.Now = now;
			mv.Dynamic = _dynamicNow.Contains(node);
			if (mv.Dynamic)
			{
				// Left out of the GI: nothing to hand over, nothing left behind (no trail).
				if (_moverBoxesNow.TryGetValue(node, out List<Transform3D> dynBoxes))
				{
					mv.Boxes = dynBoxes;
					mv.Locals = _moverLocalsNow[node];
				}
				mv.Trail.Clear();
				mv.Started = false;
				continue;
			}
			if (_slidingPlace.TryGetValue(node, out Aabb place))
			{
				mv.Place = mv.PlacePending ? mv.Place.Merge(place) : place;
				mv.PlacePending = true;
			}
			if (_moverBoxesNow.TryGetValue(node, out List<Transform3D> moverBoxes))
			{
				if (mv.Boxes.Count > 0)
					mv.Trail.Add((System.Diagnostics.Stopwatch.GetTimestamp(), mv.Boxes));
				mv.Boxes = moverBoxes;
				mv.Locals = _moverLocalsNow[node];
			}
			if (Shift(mv.TurnAt, now) >= MovingTurnStep)
				_moverOwesTurn = true;
			mv.Gi = mv.GiPending ? mv.Gi.Merge(swept) : swept;
			mv.Masks = mv.MasksPending ? mv.Masks.Merge(swept) : swept;
			mv.GiPending = mv.MasksPending = true;
			mv.Started = started;
		}
		// Whether this frame runs moving work, decided before the hand-overs: the bricks a hand-over marks
		// only run on such a frame, so marking between them (every GiStep, up to every frame) was redone
		// for nothing - with a fast object most of the GI worker's time.
		_movingTurn = MovingTurn();
		_movingTurnDecided = true;
		// Merge masks are queued again only once the queue has nearly drained: with something fast it never
		// did, and every MaskStep walked tens of thousands of probes (a coarse level's whole ray reach around
		// it) to queue ones already waiting. The swept area keeps growing meanwhile, so nothing is missed.
		bool masksDrained = MaskPending < MaskRequeueBelow;
		long maskTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		long maskGap = (long)(System.Diagnostics.Stopwatch.Frequency / MovingMaskRate);
		foreach (Node node in _slidingByNode.Keys)
		{
			Moving mv = _moving[node];
			if (mv.Dynamic)
				continue;
			Aabb now = mv.Now;
			if (mv.Started || (_movingTurn && Shift(mv.GiAt, now) >= GiStep))
			{
				FlushGi(mv, moving: true);
				mv.GiAt = now;
			}
			if (mv.Started || (masksDrained && Shift(mv.MasksAt, now) >= MaskStep && maskTicks - mv.MasksTicks >= maskGap))
			{
				FlushMasks(mv, moving: true);
				mv.MasksAt = now;
				mv.MasksTicks = maskTicks;
			}
		}
		_stopped.Clear();
		long ticks = System.Diagnostics.Stopwatch.GetTimestamp();
		foreach (var (node, mv) in _moving)
		{
			if (mv.Seen)
			{
				mv.Seen = false;
				mv.SeenTicks = ticks;
				continue;
			}
			// Stopped only after StopTime unmoved: GI frames can outpace the game's (two of them between
			// two moves), and a false stop did the whole catch-up, at full reach, every time.
			// A dynamic one stays (its occluder box) until it is traced again: it settles after
			// MovingObjectSettleTime still, and its re-trace takes a moment more.
			double stopAfter = mv.Dynamic ? Math.Max(StopTime, _scene.MovingObjectSettleTime + DynamicHandOver) : StopTime;
			if (ticks - mv.SeenTicks < stopAfter * System.Diagnostics.Stopwatch.Frequency)
				continue;
			FlushGi(mv, moving: false); // stopped: catch up with where it ended, at once
			FlushMasks(mv, moving: false);
			if (mv.PlacePending)
				AddPlacementDirty(mv.Place);
			_stopped.Add(node);
		}
		foreach (Node node in _stopped)
			_moving.Remove(node);
		UpdateMovingZones(ticks);
		PushMoverBoxes();
	}

	// Moving objects' oriented boxes for the surface shader (rc_sample rc_mover_boxes): probes inside one
	// are left out right away. A probe the object moved onto keeps the light it had from before until it
	// re-traces (and then turns itself off, rc_irradiance): with a fast object that is a few frames of dark
	// or wrong light on the object's own faces.
	// The boxes go in a texture: a material param changing every frame has to be set on every material of
	// the level (~0.1 ms of main thread a frame per param in a big level); the texture is set once.
	private const int MaxMoverBoxes = 16; // rc_mover_boxes is 48 x 1 texels
	private readonly Dictionary<Node, List<Transform3D>> _moverBoxesNow = [], _moverLocalsNow = [];
	private readonly float[] _moverBoxData = new float[12 * MaxMoverBoxes], _moverBoxSent = new float[12 * MaxMoverBoxes];
	private ImageTexture _moverBoxTexture;
	private int _moverBoxCount, _moverBoxCurrent;

	/// Box (unit cube |x|,|y|,|z| <= 1 mapped by xf * local) of a moving primitive this frame, per node;
	/// xf is the node's transform in this frame's snapshot.
	private void AddMoverBox(Node node, Transform3D xf, Transform3D local)
	{
		if (!_moverBoxesNow.TryGetValue(node, out List<Transform3D> list))
		{
			_moverBoxesNow[node] = list = [];
			_moverLocalsNow[node] = [];
		}
		list.Add(xf * local);
		_moverLocalsNow[node].Add(local);
	}

	/// A moving object the GI leaves out (RCGI.PrimDynamic): no GI work, only where it is - its box for the
	/// materials' occlusion (UploadMoverBoxes) and probes kept on around it (moving zones).
	private void TrackDynamic(int slot, bool isBox, int m, MeshInstance3D node)
	{
		IReadOnlyList<RCGI.BoxSource> boxes = _scene.Boxes;
		Transform3D xf = isBox ? _scene.BoxTransform(slot) : _scene.MeshTransform(m);
		Aabb bounds = isBox ? xf * new Aabb(-boxes[slot].Size * 0.5f, boxes[slot].Size) : _scene.MeshBounds(m, xf);
		AddToRegion(_slidingByNode, node, bounds);
		AddToRegion(_slidingNow, node, bounds);
		_dynamicNow.Add(node);
		AddMoverBox(node, xf, isBox ? new Transform3D(Basis.FromScale(boxes[slot].Size * 0.5f), Vector3.Zero) : MeshBox(m));
	}

	private readonly HashSet<Node> _dynamicNow = [];

	/// A mesh's local bounds as a unit-cube transform (see AddMoverBox).
	private Transform3D MeshBox(int m)
	{
		RCGIMeshBlas b = _scene.Meshes[m].Blas;
		Vector3 half = (b.Hi - b.Lo) * 0.5f;
		return new Transform3D(Basis.FromScale(half), b.Lo + half);
	}

	// Where moving objects were in the last MoverTrailTime: probes there were traced with the object over
	// or around them and keep that dark light for a few frames after it has gone - a dark smudge on its
	// trailing faces. The shaders leave them out too (but only the current boxes are its surface).
	private const double MoverTrailTime = 0.1; // s
	private const int MoverTrailBoxes = 3; // per object, spread over MoverTrailTime

	/// What PushMoverBoxes hands the main thread (UploadMoverBoxes): the moving objects' boxes relative
	/// to their nodes, nearest the camera first, and where they were lately (world space).
	private sealed class MoverSnapshot
	{
		public readonly List<(Node3D Node, Transform3D Local, Transform3D World)> Current = [];
		public readonly List<Transform3D> Trail = [];
		/// Moving objects the GI leaves out (RCGI.PrimDynamic): occluder boxes, nearest the camera first.
		public readonly List<(Node3D Node, Transform3D Local)> Occluders = [];
	}

	private volatile MoverSnapshot _moverSnapshot;
	private readonly List<Transform3D> _moverBoxesOut = [];

	/// GI worker: this frame's moving objects for UploadMoverBoxes.
	private void PushMoverBoxes()
	{
		Vector3 cam = _inCam ?? Vector3.Zero;
		long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		long keep = (long)(MoverTrailTime * System.Diagnostics.Stopwatch.Frequency);
		var current = new List<(float Dist, Node3D Node, Transform3D Local, Transform3D World)>();
		var trail = new List<(float Dist, Transform3D Box)>();
		var occluders = new List<(float Dist, Node3D Node, Transform3D Local)>();
		foreach (var (node, mv) in _moving)
		{
			if (mv.Dynamic)
			{
				for (int i = 0; i < mv.Boxes.Count && i < mv.Locals.Count; i++)
					occluders.Add((mv.Boxes[i].Origin.DistanceSquaredTo(cam), node as Node3D, mv.Locals[i]));
				continue;
			}
			for (int i = 0; i < mv.Boxes.Count; i++)
			{
				float dist = mv.Boxes[i].Origin.DistanceSquaredTo(cam);
				current.Add((dist, node as Node3D, i < mv.Locals.Count ? mv.Locals[i] : Transform3D.Identity, mv.Boxes[i]));
			}
			int old = 0;
			while (old < mv.Trail.Count && nowTicks - mv.Trail[old].Ticks > keep)
				old++;
			mv.Trail.RemoveRange(0, old);
			// The newest of each MoverTrailTime / MoverTrailBoxes slice of the trail.
			int lastSlice = -1;
			for (int t = mv.Trail.Count - 1; t >= 0; t--)
			{
				int slice = (int)((nowTicks - mv.Trail[t].Ticks) * MoverTrailBoxes / Math.Max(keep, 1));
				if (slice == lastSlice || slice >= MoverTrailBoxes)
					continue;
				lastSlice = slice;
				foreach (Transform3D box in mv.Trail[t].Boxes)
					trail.Add((box.Origin.DistanceSquaredTo(cam) + (slice + 1) * 1e-3f, box));
			}
		}
		if (current.Count == 0 && occluders.Count == 0 && _moverSnapshot == null)
			return;
		current.Sort((a, b) => a.Dist.CompareTo(b.Dist)); // nearest the camera first
		trail.Sort((a, b) => a.Dist.CompareTo(b.Dist));
		occluders.Sort((a, b) => a.Dist.CompareTo(b.Dist));
		var snap = new MoverSnapshot();
		foreach (var o in occluders)
			if (snap.Occluders.Count < MaxOccluders)
				snap.Occluders.Add((o.Node, o.Local));
		foreach (var c in current)
			if (snap.Current.Count * 2 < MaxMoverBoxes)
				snap.Current.Add((c.Node, c.Local, c.World)); // two boxes each (UploadMoverBoxes)
		foreach (var t in trail)
			if (snap.Current.Count * 2 + snap.Trail.Count < MaxMoverBoxes)
				snap.Trail.Add(t.Box);
		_moverSnapshot = current.Count > 0 || occluders.Count > 0 ? snap : null;
	}

	/// Main thread, just before the frame is drawn (RenderingServer.FramePreDraw): the boxes where the
	/// objects are drawn now - the GI worker's snapshot is a frame or two old, and a fast object (12 m/s)
	/// was 20-40 cm past it: its leading faces weren't seen as moving.
	private void UploadMoverBoxes()
	{
		if (_scene == null)
			return;
		MoverSnapshot snap = _moverSnapshot;
		UploadOccluders(snap);
		// Where each object is drawn now, and where the snapshot had it (its surface is taken in either:
		// what the frame shows may be a frame behind the node's transform), then the trail.
		List<Transform3D> boxes = _moverBoxesOut;
		boxes.Clear();
		if (snap != null)
		{
			foreach (var (node, local, world) in snap.Current)
				if (node != null && IsInstanceValid(node) && node.IsInsideTree() && boxes.Count < MaxMoverBoxes)
					boxes.Add(node.GlobalTransform * local);
			foreach (var (_, _, world) in snap.Current)
				if (boxes.Count < MaxMoverBoxes)
					boxes.Add(world);
		}
		int current = boxes.Count;
		if (snap != null)
			foreach (Transform3D box in snap.Trail)
				if (boxes.Count < MaxMoverBoxes)
					boxes.Add(box);
		int count = boxes.Count;
		if (count == 0 && _moverBoxCount == 0)
			return;
		float[] d = _moverBoxData;
		for (int i = 0; i < count; i++)
		{
			Transform3D inv = boxes[i].AffineInverse();
			int o = 12 * i;
			d[o] = inv.Basis.Row0.X; d[o + 1] = inv.Basis.Row0.Y; d[o + 2] = inv.Basis.Row0.Z; d[o + 3] = inv.Origin.X;
			d[o + 4] = inv.Basis.Row1.X; d[o + 5] = inv.Basis.Row1.Y; d[o + 6] = inv.Basis.Row1.Z; d[o + 7] = inv.Origin.Y;
			d[o + 8] = inv.Basis.Row2.X; d[o + 9] = inv.Basis.Row2.Y; d[o + 10] = inv.Basis.Row2.Z; d[o + 11] = inv.Origin.Z;
		}
		bool changed = count != _moverBoxCount || current != _moverBoxCurrent
			|| !d.AsSpan(0, 12 * count).SequenceEqual(_moverBoxSent.AsSpan(0, 12 * count));
		if (!changed)
			return;
		Array.Copy(d, _moverBoxSent, 12 * count);
		_scene.SetMoverBoxes(d[..(12 * count)], current); // the screen GI (opaque materials)
		if (count > 0)
		{
			var bytes = new byte[d.Length * 4];
			Buffer.BlockCopy(d, 0, bytes, 0, bytes.Length);
			Image img = Image.CreateFromData(3 * MaxMoverBoxes, 1, false, Image.Format.Rgbaf, bytes);
			if (_moverBoxTexture == null)
			{
				_moverBoxTexture = ImageTexture.CreateFromImage(img);
				_scene.SetMaterialParam(RCGISN.rc_mover_boxes, _moverBoxTexture);
			}
			else
			{
				_moverBoxTexture.Update(img);
			}
		}
		if (count != _moverBoxCount)
			_scene.SetMaterialParam(RCGISN.rc_mover_count, count);
		if (current != _moverBoxCurrent)
			_scene.SetMaterialParam(RCGISN.rc_mover_current, current);
		_moverBoxCount = count;
		_moverBoxCurrent = current;
	}

	// Occluder boxes (rcgi_gi.gdshaderinc rcgi_occluders): the moving objects the GI leaves out, where they are
	// drawn now. 4 texels per box (centre, then its 3 half-axes), then the bounding sphere of all of them.
	private const int MaxOccluders = 32;
	private readonly float[] _occluderData = new float[16 * MaxOccluders + 4], _occluderSent = new float[16 * MaxOccluders + 4];
	private ImageTexture _occluderTexture;
	private int _occluderCount;
	private float _occluderStrength = -1f;

	private void UploadOccluders(MoverSnapshot snap)
	{
		float[] d = _occluderData;
		int n = 0;
		Vector3 lo = Vector3.Inf, hi = -Vector3.Inf;
		if (snap != null)
			foreach (var (node, local) in snap.Occluders)
			{
				if (n >= MaxOccluders || node == null || !IsInstanceValid(node) || !node.IsInsideTree())
					continue;
				Transform3D box = node.GlobalTransform * local;
				Vector3 c = box.Origin, ax = box.Basis.Column0, ay = box.Basis.Column1, az = box.Basis.Column2;
				int o = 16 * n;
				d[o] = c.X; d[o + 1] = c.Y; d[o + 2] = c.Z; d[o + 3] = 0f;
				d[o + 4] = ax.X; d[o + 5] = ax.Y; d[o + 6] = ax.Z; d[o + 7] = 0f;
				d[o + 8] = ay.X; d[o + 9] = ay.Y; d[o + 10] = ay.Z; d[o + 11] = 0f;
				d[o + 12] = az.X; d[o + 13] = az.Y; d[o + 14] = az.Z; d[o + 15] = 0f;
				Vector3 ext = ax.Abs() + ay.Abs() + az.Abs();
				lo = lo.Min(c - ext);
				hi = hi.Max(c + ext);
				n++;
			}
		float strength = _scene.MovingObjectOcclusion;
		if (strength != _occluderStrength)
		{
			_occluderStrength = strength;
			_scene.SetMaterialParam(RCGISN.rcgi_occluder_strength, strength);
		}
		if (n == 0 || strength <= 0f)
		{
			if (_occluderCount != 0)
				_scene.SetMaterialParam(RCGISN.rcgi_occluder_count, 0);
			_occluderCount = 0;
			return;
		}
		// Shading skips points outside this sphere (the occlusion is small a few box sizes away).
		int bo = 16 * MaxOccluders;
		Vector3 centre = (lo + hi) * 0.5f;
		d[bo] = centre.X; d[bo + 1] = centre.Y; d[bo + 2] = centre.Z; d[bo + 3] = (hi - lo).Length() * 1.5f + 1f;
		if (n == _occluderCount && _occluderTexture != null && d.AsSpan(0, 16 * n).SequenceEqual(_occluderSent.AsSpan(0, 16 * n))
			&& d.AsSpan(bo, 4).SequenceEqual(_occluderSent.AsSpan(bo, 4)))
			return;
		Array.Copy(d, _occluderSent, d.Length);
		var bytes = new byte[d.Length * 4];
		Buffer.BlockCopy(d, 0, bytes, 0, bytes.Length);
		Image img = Image.CreateFromData(4 * MaxOccluders + 1, 1, false, Image.Format.Rgbaf, bytes);
		if (_occluderTexture == null)
		{
			_occluderTexture = ImageTexture.CreateFromImage(img);
			_scene.SetMaterialParam(RCGISN.rcgi_occluders, _occluderTexture);
		}
		else
		{
			_occluderTexture.Update(img);
		}
		if (n != _occluderCount)
			_scene.SetMaterialParam(RCGISN.rcgi_occluder_count, n);
		_occluderCount = n;
	}

	// Moving object zones (RCGI.MovingProbeMargin): probes stay on around static geometry while it moves.
	// Placement turns off probes far from every surface, from a snapshot of where things were (re-placed
	// at most every ProbeUpdateInterval): open-air probes where a moving object is now were off, and its
	// surfaces there fell back to a coarser volume - dark patches on a spinning block, up its sides.
	// Each object leaves a trail of boxes (its bounds grown by twice the margin, a new one once it comes
	// within the margin of every box it has); a box goes MovingZoneKeep after the object last touched it,
	// so something that keeps coming back (a spinner, a lift) keeps its probes on.
	private readonly Dictionary<Node, List<MovingZone>> _movingZones = [];
	private readonly List<Node> _goneMovers = [];
	private const double MovingZoneKeep = 3.0; // s
	private const int MovingZonesMax = 48; // per object: past this the oldest goes

	private sealed class MovingZone
	{
		public Aabb Box;
		public long Ticks; // Stopwatch time the object last touched it
	}

	private void UpdateMovingZones(long ticks)
	{
		float margin = Mathf.Max(_scene.MovingProbeMargin, 0f);
		bool changed = false;
		if (margin > 0f)
			foreach (var (node, now) in _slidingNow)
			{
				if (!_movingZones.TryGetValue(node, out List<MovingZone> zones))
					_movingZones[node] = zones = [];
				Aabb need = now.Grow(margin);
				bool covered = false;
				foreach (MovingZone z in zones)
				{
					if (z.Box.Intersects(now))
						z.Ticks = ticks;
					covered |= z.Box.Encloses(need);
				}
				if (covered)
					continue;
				var box = new MovingZone { Box = now.Grow(2f * margin), Ticks = ticks };
				zones.Add(box);
				AddPlacementDirty(box.Box, geometry: false);
				if (zones.Count > MovingZonesMax)
				{
					int oldest = 0;
					for (int i = 1; i < zones.Count; i++)
						if (zones[i].Ticks < zones[oldest].Ticks)
							oldest = i;
					AddPlacementDirty(zones[oldest].Box, geometry: false);
					zones.RemoveAt(oldest);
				}
				changed = true;
			}
		long keep = (long)(MovingZoneKeep * System.Diagnostics.Stopwatch.Frequency);
		_goneMovers.Clear();
		foreach (var (node, zones) in _movingZones)
		{
			bool gone = margin <= 0f || !IsInstanceValid(node);
			for (int i = zones.Count - 1; i >= 0; i--)
				if (gone || ticks - zones[i].Ticks > keep)
				{
					AddPlacementDirty(zones[i].Box, geometry: false);
					zones.RemoveAt(i);
					changed = true;
				}
			if (zones.Count == 0)
				_goneMovers.Add(node);
		}
		foreach (Node node in _goneMovers)
			_movingZones.Remove(node);
		if (changed)
			_movingZonesChanged = true;
	}

	private bool _movingZonesChanged;

	/// Where placement keeps probes on whatever their distance to a surface: skeleton mesh zones and
	/// moving object zones. A new array each time (the placement worker reads the one it was given).
	private void RebuildProbeZones()
	{
		var all = new List<Aabb>(_skeletonMeshZones.Values);
		foreach (List<MovingZone> zones in _movingZones.Values)
			foreach (MovingZone z in zones)
				all.Add(z.Box);
		_skeletonMeshZoneSnapshot = [.. all];
	}

	/// moving: it's still on its way (moving work, paced); false: where it ended (static, at once).
	private void FlushGi(Moving mv, bool moving)
	{
		if (!mv.GiPending)
			return;
		mv.GiPending = false;
		float reach = ChangeReach(mv.Gi);
		MarkChanged(mv.Gi, ModeFull, reach, moving);
		MarkShadowsChanged(mv.Gi, reach, moving);
	}

	/// Whether a re-place only follows things still moving (every geometry change it covers touches one).
	/// Whether a re-placement's geometry change (not a skeleton mesh zone or scrolled ground) covers area.
	private static bool GeometryChangeAt(List<(Aabb Box, bool Geometry)> changed, Aabb area)
	{
		foreach (var (box, geometry) in changed)
			if (geometry && box.Intersects(area))
				return true;
		return false;
	}

	private bool MovingRePlace(List<(Aabb Box, bool Geometry)> changed)
	{
		if (_moving.Count == 0)
			return false;
		bool any = false;
		foreach (var (area, geometry) in changed)
		{
			if (!geometry)
				continue;
			if (!NearMoving(area))
				return false;
			any = true;
		}
		return any;
	}

	/// Whether `area` touches something still moving (UpdateMoving): work there is redone as it moves on.
	private bool NearMoving(Aabb area)
	{
		foreach (Moving mv in _moving.Values)
			if (mv.GiAt.Grow(MaskStep).Intersects(area))
				return true;
		return false;
	}

	/// moving: as FlushGi.
	private void FlushMasks(Moving mv, bool moving)
	{
		if (!mv.MasksPending)
			return;
		mv.MasksPending = false;
		EnqueueVisibilityRegion(mv.Masks);
		EnqueueMaskRegion(mv.Masks, moving);
	}

	/// How far a box moved: the largest change of any face.
	private static float Shift(Aabb a, Aabb b)
	{
		Vector3 d0 = (a.Position - b.Position).Abs(), d1 = (a.End - b.End).Abs();
		return Mathf.Max(Mathf.Max(Mathf.Max(d0.X, d0.Y), d0.Z), Mathf.Max(Mathf.Max(d1.X, d1.Y), d1.Z));
	}

	private bool[] _prevAlive;
	private long _seenGeometryClock;
	private bool[] _prevTransparent;
	private Aabb[] _prevBounds;
	private Node[] _prevNode;
	private readonly Dictionary<Node, bool> _skinnedByNode = [];

	/// How far a change can matter: unlimited, or SmallObjectReach x size for small objects.
	private float ChangeReach(Aabb changed)
	{
		Vector3 s = changed.Size;
		float size = Mathf.Max(s.X, Mathf.Max(s.Y, s.Z));
		return size < SmallObjectSize ? Mathf.Max(SmallObjectReach * size, 1f) : float.PositiveInfinity;
	}

	private readonly Dictionary<Node, Aabb> _movedByNode = [], _recolouredByNode = [];

	private static void AddToRegion(Dictionary<Node, Aabb> regions, Node node, Aabb box)
	{
		regions[node] = regions.TryGetValue(node, out Aabb r) ? r.Merge(box) : box;
	}

	/// Geometry inside `changed` moved: direct light changes wherever its shadows fall too, not just where
	/// rays see it. Relight (cheap, no re-trace) the sun's shadow sweep and the range of every lamp that
	/// reaches it.
	private void MarkShadowsChanged(Aabb changed, float maxReach, bool moving = false)
	{
		if (_inSunOn) // shadows fall away from the sun
			MarkSwept(changed, -_inSunDir, Mathf.Min(_levelExtent, maxReach), ModeRelight, maxReach, moving);
		if (_prevLightSig == null)
			return;
		for (int o = 0; o + RCGI.LightFloats <= _prevLightSig.Length; o += RCGI.LightFloats)
		{
			if (_prevLightSig[o + 15] < 0.5f)
				continue; // not contributing
			float r = _prevLightSig[o + 3];
			var p = new Vector3(_prevLightSig[o], _prevLightSig[o + 1], _prevLightSig[o + 2]);
			Aabb range = LightRegion(_prevLightSig, o); // spot lights: just their cone
			if (!range.Intersects(changed))
				continue;
			// The lamp's shadow of `changed`: the box plus its corners pushed out to the lamp's range.
			Aabb shadow = changed;
			for (int k = 0; k < 8; k++)
			{
				Vector3 q = changed.GetEndpoint(k);
				Vector3 d = q - p;
				float len = d.Length();
				if (len > 1e-4f && len < r)
					shadow = shadow.Expand(p + d / len * r);
			}
			if (shadow.Intersects(range))
				MarkChanged(shadow.Intersection(range), ModeRelight, maxReach, moving);
		}
	}

	/// Like MarkChanged for the region swept by moving `box` along unit `dir` for `length` (a sun shadow):
	/// a brick (grown by its rays' reach) is hit if the segment from the box centre meets it grown by the
	/// box's half size. Exact for the prism, unlike the bounding box of the sweep.
	private void MarkSwept(Aabb box, Vector3 dir, float length, int mode, float maxReach, bool moving = false)
	{
		Vector3 centre = box.GetCenter(), half = box.Size * 0.5f;
		for (int ei = 0; ei < _entries.Length; ei++)
		{
			float reach = Mathf.Min(_entries[ei].TEnd, maxReach);
			if (_entries[ei].TStart > reach)
				continue; // its rays start beyond the reach (see MarkChanged)
			foreach (Brick b in _bricksByEntry[ei])
			{
				Aabb target = b.Bounds.Grow(reach);
				target = new Aabb(target.Position - half, target.Size + half * 2f);
				if (SegmentHitsAabb(centre, dir, length, target))
					MarkBrick(b, mode, moving);
			}
		}
	}

	private static bool SegmentHitsAabb(Vector3 o, Vector3 dir, float length, Aabb box)
	{
		float t0 = 0f, t1 = length;
		for (int a = 0; a < 3; a++)
		{
			float lo = box.Position[a], hi = box.End[a];
			if (Mathf.Abs(dir[a]) < 1e-8f)
			{
				if (o[a] < lo || o[a] > hi)
					return false;
				continue;
			}
			float ta = (lo - o[a]) / dir[a], tb = (hi - o[a]) / dir[a];
			t0 = Mathf.Max(t0, Mathf.Min(ta, tb));
			t1 = Mathf.Min(t1, Mathf.Max(ta, tb));
			if (t0 > t1)
				return false;
		}
		return true;
	}

	/// Settings that change what the trace / merge / irradiance passes compute (HUD sliders, toggles,
	/// the sky). Sleeping bricks would keep the old result, so a change re-runs every brick in bounce
	/// mode: it re-samples bounce light and the sky at the cached hits, re-merges and rebuilds the
	/// irradiance, and starts new bounce generations so multi-bounce reconverges. Settings that only
	/// affect the final material (Energy, debug views) or scheduling (budgets) apply without this.
	private void DetectSettingChanges()
	{
		_scene.GetSky(out Color top, out Color horizon, out Color ground);
		float[] sig =
		[
			top.R, top.G, top.B, horizon.R, horizon.G, horizon.B, ground.R, ground.G, ground.B,
			NormalBias, ViewBias, BounceEnergy, BackfaceThreshold, VisibilityRange,
			UseVisibility ? 1 : 0, UseMergeLinks ? 1 : 0, UseMergeParallax ? MergeParallaxCascades : 0,
			BounceFromBaseRegion ? 1 : 0, _scene.SkyMapVersion,
		];
		const int visibilityRangeIndex = 13;
		if (_prevSettingsSig != null && !SameFloats(sig, _prevSettingsSig))
		{
			MarkAllChanged(ModeBounce);
			// The visibility maps are traced out to VisibilityRange: retrace them too.
			if (!Mathf.IsEqualApprox(sig[visibilityRangeIndex], _prevSettingsSig[visibilityRangeIndex]))
				for (int gp = 0; gp < ProbeCount0; gp++)
					if (_probeData[gp * 4 + 3] > 0.5f)
						EnqueueVisibility(gp);
		}
		_prevSettingsSig = sig;
		// Which hits count changes (cached hits are stale): full re-trace.
		if (_prevClearance >= 0f && !Mathf.IsEqualApprox(SkeletonMeshClearance, _prevClearance))
			MarkAllChanged(ModeFull);
		_prevClearance = SkeletonMeshClearance;
		// Blur's neighbour masks are cached per probe and redone when its light changes (rc_irradiance),
		// and the blurred light only when probes update: relight everything so a new setting reaches all.
		var blur = new Vector3(_scene.Blur, _scene.BlurRadius, _scene.BlurMaxDifference);
		if (_prevBlur is Vector3 pb && !pb.IsEqualApprox(blur))
			MarkAllChanged(ModeRelight);
		_prevBlur = blur;
		// Both are in the direct light cached at the hits.
		var bounce = new Vector2(ColorBleed, BounceIntensity);
		if (_prevBounce is Vector2 pc && !pc.IsEqualApprox(bounce))
			MarkAllChanged(ModeRelight);
		_prevBounce = bounce;
	}

	private float _prevClearance = -1f;
	private Vector3? _prevBlur;
	private Vector2? _prevBounce;

	/// Lamps and the sun: a change relights the bricks that can see the affected area.
	private void DetectLightChanges()
	{
		float[] sun = _inSunSig;
		if (_prevSunSig != null && !SameFloats(sun, _prevSunSig))
			MarkAllChanged(ModeRelight); // hits are unchanged, only direct light
		_prevSunSig = sun;

		IReadOnlyList<Light3D> lights = _scene.LocalLights;
		float[] sig = _scene.LightSignature; // fresh each frame, safe to keep as _prevLightSig
		if (_prevLightSig != null && _prevLightSig.Length == sig.Length)
		{
			for (int i = 0; i < lights.Count; i++)
			{
				int o = i * RCGI.LightFloats;
				bool moved = false, switched = false;
				for (int k = 0; k < RCGI.LightFloats; k++)
				{
					if (Mathf.IsEqualApprox(sig[o + k], _prevLightSig[o + k]))
						continue;
					// Position (0-2), direction + cone (8-11) = it moved / turned; anything else (colour,
					// energy, range, on/off) = switched.
					if (k <= 2 || (k >= 8 && k <= 11))
						moved = true;
					else
						switched = true;
				}
				if (!moved && !switched)
					continue;
				// Dynamic lights (flashlights...) that only moved: nearby bricks only, smoothed. Switching
				// one on / off or changing its colour stays an instant, full-reach update.
				bool dynamic = !switched && i < _inLightDynamic.Length && _inLightDynamic[i];
				float maxReach = dynamic ? Mathf.Max(DynamicLightReach, 0.5f) : float.PositiveInfinity;
				bool moving = dynamic;
				foreach (float[] f in new[] { _prevLightSig, sig })
				{
					if (f[o + 15] < 0.5f)
						continue; // light was/is not contributing
					_markingLight = true;
					MarkChanged(LightRegion(f, o), ModeRelight, maxReach, moving);
					_markingLight = false;
				}
			}
		}
		else if (_prevLightSig != null)
		{
			// Lights were added to or removed from the scene (RCGI follows the tree): the list's order
			// shifted, so match by signature - only lights found in just one of the two lists relight.
			foreach ((float[] f, float[] other) in new[] { (_prevLightSig, sig), (sig, _prevLightSig) })
				for (int o = 0; o + RCGI.LightFloats <= f.Length; o += RCGI.LightFloats)
					if (f[o + 15] >= 0.5f && !HasLightSignature(other, f.AsSpan(o, RCGI.LightFloats)))
						MarkChanged(LightRegion(f, o), ModeRelight);
		}
		_prevLightSig = sig;
	}

	private static bool HasLightSignature(float[] sigs, ReadOnlySpan<float> light)
	{
		for (int o = 0; o + RCGI.LightFloats <= sigs.Length; o += RCGI.LightFloats)
			if (sigs.AsSpan(o, RCGI.LightFloats).SequenceEqual(light))
				return true;
		return false;
	}

	/// Marks bricks whose rays could be affected by a change inside `region` (an entry's rays reach t_end,
	/// capped at maxReach). `mode` = the trace mode that change needs (ModeFull for geometry, ModeRelight
	/// for lighting).
	private void MarkChanged(Aabb region, int mode, float maxReach = float.PositiveInfinity, bool moving = false)
	{
		if (float.IsFinite(maxReach))
		{
			// Reach-limited (skeleton meshes, small objects, moving lights): only the bricks in the hash cells
			// around it, instead of every brick for every change and lamp shadow.
			Aabb area = region.Grow(maxReach);
			Vector3 size = area.Size;
			if (size.X * size.Y * size.Z <= HashQueryMaxVolume)
			{
				int stamp = ++_stamp;
				_brickHash.Query(area, b =>
				{
					if (b.Stamp == stamp)
						return;
					b.Stamp = stamp;
					MarkIfReached(b, region, mode, maxReach, moving);
				});
				return;
			}
		}
		for (int ei = 0; ei < _entries.Length; ei++)
		{
			if (_entries[ei].TStart > Mathf.Min(_entries[ei].TEnd, maxReach))
				continue;
			foreach (Brick b in _bricksByEntry[ei])
				MarkIfReached(b, region, mode, maxReach, moving);
		}
	}

	/// Bigger reach-limited queries scan all bricks instead (m^3; the hash has 4 m cells).
	private const float HashQueryMaxVolume = 40f * 40f * 40f;

	/// Marks b if a change inside `region` can reach its rays. A probe sees the change only at distances
	/// inside its ray interval [TStart, TEnd] (and within maxReach): coarse levels start far out, so nearby
	/// changes often can't reach them at all. Plain floats: this runs for many bricks per change.
	private void MarkIfReached(Brick b, Aabb region, int mode, float maxReach, bool moving)
	{
		ref readonly Entry e = ref _entries[b.Entry];
		float tStart = e.TStart, far = MathF.Min(e.TEnd, maxReach);
		if (tStart > far)
			return;
		Vector3 rlo = region.Position, rsz = region.Size, p = b.Bounds.Position, sz = b.Bounds.Size;
		if (p.X >= rlo.X + rsz.X + far || p.Y >= rlo.Y + rsz.Y + far || p.Z >= rlo.Z + rsz.Z + far
			|| p.X + sz.X <= rlo.X - far || p.Y + sz.Y <= rlo.Y - far || p.Z + sz.Z <= rlo.Z - far)
			return;
		if (tStart <= 0f || MaxDistance(b.Bounds, region) >= tStart)
			MarkBrick(b, mode, moving);
	}

	/// Largest distance between a point of a and a point of b.
	private static float MaxDistance(Aabb a, Aabb b)
	{
		Vector3 alo = a.Position, ahi = a.End, blo = b.Position, bhi = b.End;
		float dx = MathF.Max(ahi.X - blo.X, bhi.X - alo.X);
		float dy = MathF.Max(ahi.Y - blo.Y, bhi.Y - alo.Y);
		float dz = MathF.Max(ahi.Z - blo.Z, bhi.Z - alo.Z);
		return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
	}

	/// A light flagged as moving: metadata rcgi_dynamic = true, or in the "rcgi_dynamic" group.
	internal static bool IsDynamicLight(Light3D light)
	{
		return IsInstanceValid(light) && (light.IsInGroup(RCGISN.rcgi_dynamic)
			|| (light.HasMeta(RCGISN.rcgi_dynamic) && light.GetMeta(RCGISN.rcgi_dynamic).AsBool()));
	}

	/// The space a packed light (RCGI.WriteLight layout at f[o]) can light: its range cube, or for a
	/// spot light the bounding box of its cone (apex, the cap's rim, and the range sphere wherever a
	/// world axis points into the cone).
	private static Aabb LightRegion(float[] f, int o)
	{
		float r = f[o + 3];
		var p = new Vector3(f[o], f[o + 1], f[o + 2]);
		var cube = new Aabb(p - Vector3.One * r, Vector3.One * (2 * r));
		float cosA = f[o + 11];
		var d = new Vector3(f[o + 8], f[o + 9], f[o + 10]);
		if (cosA <= 0f || d.LengthSquared() < 1e-8f)
			return cube; // omni (cos = -2) or a cone of 90 degrees or more
		d = d.Normalized();
		float sinA = Mathf.Sqrt(Mathf.Max(1f - cosA * cosA, 0f));
		Vector3 rim = p + d * (r * cosA);
		float rho = r * sinA;
		var e = new Vector3(rho * Mathf.Sqrt(Mathf.Max(1f - d.X * d.X, 0f)), rho * Mathf.Sqrt(Mathf.Max(1f - d.Y * d.Y, 0f)),
			rho * Mathf.Sqrt(Mathf.Max(1f - d.Z * d.Z, 0f)));
		Aabb box = new Aabb(rim - e, e * 2f).Expand(p).Expand(p + d * r);
		for (int a = 0; a < 3; a++)
			for (int s = -1; s <= 1; s += 2)
			{
				var axis = new Vector3(a == 0 ? s : 0, a == 1 ? s : 0, a == 2 ? s : 0);
				if (axis.Dot(d) >= cosA)
					box = box.Expand(p + axis * r); // the sphere's extreme point on this axis is lit
			}
		return box;
	}

	private void MarkAllChanged(int mode)
	{
		foreach (Brick b in _bricks)
			MarkBrick(b, mode);
	}

	/// What changed it decides how its update is paced and how far its bounce settles: something moving
	/// (a skeleton mesh - _markingSkeletonMesh -, a moving object or light - `moving`) is moving work
	/// (MovingUpdateRate) settling in MovingSettleUpdates, anything else (static) SettleUpdates.
	private void MarkBrick(Brick b, int mode, bool moving = false)
	{
		if (_markingScroll)
			b.OtherWork = true; // static-paced, but not a change anyone else sees (Brick.ScrollNew)
		else if (_markingSkeletonMesh || moving)
		{
			b.MovingChanged = true;
			b.MovingFrame = _frame;
			b.MoverWork |= moving;
			b.LightWork |= moving && _markingLight;
		}
		else
		{
			b.OtherWork = true;
			b.StaticChange = true;
			b.ScrollNew = false;
		}
		b.Changed = true;
		b.Mode = Math.Min(b.Mode, mode); // lower mode = more work, covers the cheaper ones
	}

	private bool _markingSkeletonMesh; // MarkBrick calls come from a skeleton mesh (DetectGeometryChanges)
	private bool _markingLight; // MarkBrick calls come from a moving light (DetectLightChanges)
	private bool _markingScroll; // MarkBrick calls fill in a scrolled region's new ground (Brick.ScrollNew)

	/// b's pending work only comes from things that move (nothing static mixed in): it runs on
	/// MovingUpdateRate's updates (and if only skeleton meshes asked for it, !MoverWork, within
	/// SkeletonMeshRayBudget / SkeletonMeshMergeBudget).
	private static bool MovingWork(Brick b) => !b.StaticChange && !b.EmitterDirty
		// A changed brick: what changed it decides (bounce work also pending rides along, the same trace
		// refreshes it). Otherwise (bounce wake / re-merge only): where that came from.
		&& (b.Changed ? b.MovingChanged : !b.OtherWork);

	// MovingUpdateRate: whether this frame runs moving work (MovingTurn), and the updates owed so far.
	private bool _movingTurn = true;
	private double _movingDue = 1;
	private long _movingTicks;

	/// Whether this frame is one of MovingUpdateRate's updates: owed updates accumulate with time (at most
	/// one in reserve, so a hitch doesn't make a burst), and a frame with one owed takes it.
	private bool MovingTurn()
	{
		long now = System.Diagnostics.Stopwatch.GetTimestamp();
		double dt = _movingTicks == 0 ? 0 : (now - _movingTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
		_movingTicks = now;
		float rate = MovingUpdateRate;
		bool turn;
		_movingTurnShare = 1.0;
		if (rate <= 0f)
			turn = true;
		else
		{
			_movingDue = Math.Min(_movingDue + dt * rate, 2.0);
			turn = _movingDue >= 1.0 || _moverOwesTurn; // a fast mover's step (MovingTurnStep) doesn't wait
			if (turn)
			{
				// What's owed so far: 1 for a regular update, less for an early one (a step turn).
				_movingTurnShare = Math.Clamp(_movingDue, MinTurnShare, 1.0);
				_movingDue = Math.Max(_movingDue - 1.0, 0.0);
			}
		}
		if (turn)
		{
			_moverOwesTurn = false;
			foreach (Moving mv in _moving.Values)
				mv.TurnAt = mv.Now;
		}
		return turn;
	}

	private static float AabbDistance(Aabb a, Aabb b)
	{
		Vector3 gap = (a.Position - b.End).Max(b.Position - a.End).Max(Vector3.Zero);
		return gap.Length();
	}

	/// A level-0 brick's irradiance changed: bricks whose rays can reach the surfaces that sample it get
	/// `gen` more bounce generations (nearby only, see BounceWakeDistance). Bricks never move, so each
	/// level-0 brick's list is built once (the per-call hash query cost ~15 ms/frame with a door moving).
	private void WakeForBounce(Brick source, int gen)
	{
		float reach = Mathf.Max(BounceWakeDistance, 0f);
		if (reach != _wakeListDistance)
		{
			foreach (Brick b in _bricks)
				b.Wakes = null; // setting changed: rebuild on demand
			_wakeListDistance = reach;
		}
		source.Wakes ??= BuildWakeList(source, reach);
		long now = System.Diagnostics.Stopwatch.GetTimestamp();
		bool fromNew = IsScrollNew(source, now);
		foreach (Brick b in source.Wakes)
		{
			// New ground converging wakes only new ground: the light it fills in was there before (coarser),
			// and waking everything around every scroll step kept the whole camera volume re-tracing.
			if (fromNew && !IsScrollNew(b, now))
				continue;
			if (!source.MovingSource)
				b.OtherWork = true;
			else
				b.MovingFrame = _frame;
			b.MoverWork |= source.MoverSource;
			b.LightWork |= source.LightSource;
			b.RealWoken |= source.RealChain;
			b.Pending = Math.Max(b.Pending, gen);
		}
	}

	private readonly List<Brick> _needWakes = [];

	/// How long new ground of a scrolled camera volume counts as filling in (Brick.ScrollNew).
	private static readonly long ScrollSettleTicks = System.Diagnostics.Stopwatch.Frequency * 2;
	private static bool IsScrollNew(Brick b, long now) => b.ScrollNew && now - b.ScrollTicks < ScrollSettleTicks;

	/// Wake lists the bounce wake-ups after this frame's traces will need, built together in parallel
	/// (after a scroll dozens are missing at once; one by one they cost ~0.1 ms each on the main thread).
	private void PrepareWakeLists()
	{
		float reach = Mathf.Max(BounceWakeDistance, 0f);
		if (reach != _wakeListDistance)
			return; // WakeForBounce rebuilds them all for the new distance
		_needWakes.Clear();
		foreach (Brick b in _bricks)
			if (b.Wakes == null && b.TracedFrame == _frame && _entries[b.Entry].Level == 0)
				_needWakes.Add(b);
		if (_needWakes.Count > 1)
			Parallel.ForEach(_needWakes, b => b.Wakes = BuildWakeList(b, reach));
	}

	private Brick[] BuildWakeList(Brick source, float reach)
	{
		// Surfaces within about a spacing of a probe sample it.
		Aabb area = source.Bounds.Grow(_entries[source.Entry].Spacing);
		var list = new List<Brick>();
		var seen = new HashSet<Brick>(); // not Brick.Stamp: this runs on several threads at load
		_brickHash.Query(area.Grow(reach), b =>
		{
			if (seen.Add(b) && AabbDistance(b.Bounds, area) <= Mathf.Min(_entries[b.Entry].TEnd, reach))
				list.Add(b);
		});
		return list.ToArray();
	}

	/// After brick b was traced or re-merged with generation g: the level below must re-merge, and a
	/// re-traced level-0 brick changes bounce light for whoever sees it. A level-0 re-merge only means
	/// far (coarse, low-frequency) light changed: not worth waking another bounce generation, and waking
	/// on it turned every top-level update into a scene-wide bounce wave.
	private void Propagate(Brick b, int gen, bool traced)
	{
		if (_entries[b.Entry].Level > 0)
		{
			foreach (Brick lower in b.Below)
			{
				if (!b.MovingSource)
					lower.OtherWork = true;
				else
					lower.MovingFrame = _frame;
				lower.MoverWork |= b.MoverSource;
				lower.LightWork |= b.LightSource;
				lower.MergeGen = Math.Max(lower.MergeGen, Math.Max(gen, 1));
				_mergePending = true;
			}
		}
		else if (traced && gen > 1 && !SingleBounce) // (single bounce: no brick's light depends on another's)
		{
			WakeForBounce(b, gen - 1);
		}
	}

	private static bool SameFloats(float[] a, float[] b)
	{
		if (a.Length != b.Length)
			return false;
		for (int i = 0; i < a.Length; i++)
			if (!Mathf.IsEqualApprox(a[i], b[i]))
				return false;
		return true;
	}

	// ---------------------------------------------------------------- work list

	private int UpdateInterval(int level)
	{
		int interval = 1;
		for (int i = 0; i <= level; i++)
			interval = i < UpdateIntervals.Length ? UpdateIntervals[i] : interval * 2;
		return Math.Max(interval, 1);
	}

	private static float DistanceToAabb(Vector3 p, Aabb box)
	{
		// Plain floats: Godot's Vector3 / Aabb helpers cost ~150 ns here, which added up over every brick.
		Vector3 lo = box.Position, size = box.Size;
		float dx = MathF.Max(MathF.Max(lo.X - p.X, p.X - lo.X - size.X), 0f);
		float dy = MathF.Max(MathF.Max(lo.Y - p.Y, p.Y - lo.Y - size.Y), 0f);
		float dz = MathF.Max(MathF.Max(lo.Z - p.Z, p.Z - lo.Z - size.Z), 0f);
		return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
	}

	/// How much slower a brick refreshes for being out of view (OffViewSlowdown): 1 within `near` metres
	/// or where any of it is inside the view cone (`half`: centre to corner), easing to `slowdown` 30
	/// degrees past it.
	private static float OffViewFactor(Brick b, Vector3 cam, Vector3 fwd, float half, float near, float slowdown)
	{
		if (b.CamDist <= near)
			return 1f;
		Vector3 d = b.Bounds.GetCenter() - cam;
		float len = d.Length();
		if (len < 1e-3f)
			return 1f;
		float radius = b.Bounds.Size.Length() * 0.5f;
		float angle = Mathf.Acos(Mathf.Clamp(d.Dot(fwd) / len, -1f, 1f)) - Mathf.Asin(Mathf.Min(radius / len, 1f));
		float t = Mathf.Clamp((angle - half) / Mathf.DegToRad(30f), 0f, 1f);
		return 1f + (slowdown - 1f) * t * t * (3f - 2f * t);
	}

	/// Picks this frame's bricks within RayBudget: changed bricks first (nearest first), then the most
	/// overdue relative to their target period (level interval stretched with camera distance); asleep
	/// bricks (SleepWhenSettled, nothing pending) are skipped. Then picks re-merges top-down within
	/// MergeBudget. Returns one list: trace probes per entry, then merge probes per entry (traced +
	/// re-merged; the irradiance pass uses the level-0 merge lists). Trace lists are per mode and entry:
	/// index mode * entries + entry.
	/// The list is a pooled byte buffer of `length` ints; Dispatch returns it to ArrayPool<byte>.Shared.
	private byte[] BuildWorkList(out int length, out int[] traceOffsets, out int[] traceCounts, out int[] mergeOffsets, out int[] mergeCounts,
		out int[][] blurOffsets, out int[][] blurCounts)
	{
		Vector3 cam = _inCam ?? Vector3.Zero;
		bool sleep = SleepWhenSettled;
		List<(float Score, Brick B)> candidates = _candidates;
		candidates.Clear();
		int awake = 0;
		_cam = cam;
		float falloff = Mathf.Max(DistanceFalloff, 0.01f);
		float slowdown = Mathf.Max(OffViewSlowdown, 1f);
		Vector3? fwd = slowdown > 1f ? _inCamFwd : null;
		float viewNear = Mathf.Max(ViewNear, 0f), viewHalf = _inCamHalfAngle;
		if (_levelInterval.Length != Cascades)
			_levelInterval = new int[Cascades];
		for (int l = 0; l < Cascades; l++)
			_levelInterval[l] = UpdateInterval(l);
		foreach (Brick b in _bricks)
		{
			if (!b.Changed && sleep && b.Pending <= 0)
				continue; // asleep (ScheduleMerges measures CamDist for the ones it needs)
			if (b.Below.Length == 0 && _entries[b.Entry].Level > 0)
				continue; // nothing merges from it (a scrolled region left it behind)
			awake++;
			b.CamDist = DistanceToAabb(cam, b.Bounds);
			float view = fwd is Vector3 f ? OffViewFactor(b, cam, f, viewHalf, viewNear, slowdown) : 1f;
			float period = _levelInterval[_entries[b.Entry].Level] * (1f + b.CamDist / falloff) * view;
			float age = _frame - b.LastUpdate;
			bool everTraced = b.TracedFrame != ulong.MaxValue;
			if (b.Changed)
			{
				// Changed bricks go first, but no more often than their level's period: under a change
				// that lasts (a door sliding), coarse levels - whose rays reach everything - would
				// otherwise re-trace every frame and re-merge their whole region below.
				// A moving object's change isn't slowed further by camera distance: probes it passes keep
				// light from where it was until they re-trace, and a fast one (a spinning block) left dark
				// streaks across its own faces when those 10 m from the camera waited twice as long.
				// Off view (OffViewSlowdown): slower, and queued as if that much further away.
				float changedPeriod = b.MoverWork ? _levelInterval[_entries[b.Entry].Level] * view : period;
				if (!everTraced || age >= changedPeriod)
					candidates.Add((1e9f - b.CamDist * view + (MovingWork(b) ? age * MergeAgeing : 0f), b));
				continue;
			}
			if (age >= period)
				candidates.Add((age / period, b));
		}
		candidates.Sort((x, y) => y.Score.CompareTo(x.Score));
		BricksAwake = awake;

		int n = _entries.Length;
		if (_tracedBricks.Length != ModeCount * n)
		{
			_tracedBricks = new List<Brick>[ModeCount * n];
			for (int k = 0; k < _tracedBricks.Length; k++)
				_tracedBricks[k] = [];
			_mergedBricks = new List<Brick>[n];
			for (int e = 0; e < n; e++)
				_mergedBricks[e] = [];
		}
		List<Brick>[] traced = _tracedBricks, merged = _mergedBricks;
		foreach (List<Brick> l in traced)
			l.Clear();
		foreach (List<Brick> l in merged)
			l.Clear();
		float[] modeCost = [1f, Mathf.Clamp(RelightCost, 0.05f, 1f), Mathf.Clamp(BounceCost, 0.05f, 1f)];
		var modeRays = new long[ModeCount];
		double budget = Math.Max(RayBudget, 1), spent = 0;
		if (!_movingTurnDecided)
			_movingTurn = MovingTurn();
		_movingTurnDecided = false;
		double movingSpent = 0;
		double skelBudget = Math.Max(SkeletonMeshRayBudget, 1), skelSpent = 0;
		double objectBudget = Math.Max(MovingObjectRayBudget, 1) * _movingTurnShare, objectSpent = 0;
		int waiting = 0;
		foreach (var (_, b) in candidates)
		{
			// Unchanged bricks (bounce generations / periodic refresh) only need the bounce lookup.
			int mode = b.Changed ? b.Mode : ModeBounce;
			double cost = b.Cost * modeCost[mode];
			bool moving = MovingWork(b), skelMesh = moving && !b.MoverWork;
			// Moving work waits for MovingUpdateRate's next update; skeleton meshes' also for the next one
			// once this one's SkeletonMeshRayBudget is spent. Not counted in BricksWaiting: it never empties
			// while things move.
			if (moving && !_movingTurn)
				continue;
			if (skelMesh && skelSpent + cost > skelBudget && skelSpent > 0)
				continue;
			bool objectWork = moving && b.MoverWork && !b.LightWork;
			if (objectWork && objectSpent + cost > objectBudget && objectSpent > 0)
				continue; // MovingObjectRayBudget: the next update's
			// A step turn (MovingTurnStep) gets its share of the budget only: moving work costs as much per
			// second as at MovingUpdateRate, however often a fast object asks.
			if (moving && movingSpent + cost > budget * _movingTurnShare && movingSpent > 0)
				continue;
			if (moving)
				movingSpent += cost;
			if (spent + cost > budget && spent > 0)
			{
				waiting++;
				continue; // doesn't fit this frame; a smaller brick further down still might
			}
			if (skelMesh)
				skelSpent += cost;
			if (objectWork)
				objectSpent += cost;
			traced[mode * n + b.Entry].Add(b);
			spent += cost;
			modeRays[mode] += b.Cost;
			b.MovingSource = moving;
			b.MoverSource = moving && b.MoverWork;
			b.LightSource = moving && b.LightWork;
			b.OtherWork = b.MoverWork = b.LightWork = false; // its pending work is consumed by this update (traced bricks also merge now)
			// The change's own source decides how far its bounce settles, whatever else was pending here: one
			// that only came from moving things settles in fewer generations.
			int settle = !b.StaticChange && b.MovingChanged ? MovingSettleUpdates : SettleUpdates;
			// A coarse level's new ground (marked by nothing but the scroll): its generations would pass down
			// as the finer levels' MergeGen and start bounce waves wherever one is traced; it changed nothing.
			if (b.ScrollNew && b.Changed && !b.StaticChange && !b.MovingChanged && _entries[b.Entry].Level > 0)
				settle = 1;
			b.MovingChanged = false;
			b.UpdateGen = b.Changed ? Math.Max(settle, b.Pending) : b.Pending;
			b.StaticChange = false;
			b.Pending = 0;
			b.Changed = false;
			b.Mode = ModeBounce;
			b.LastUpdate = _frame;
			b.TracedFrame = _frame;
			b.RealChain = b.StaticChange || b.RealWoken;
			b.RealWoken = false;
			if (mode != ModeBounce)
				b.RelitFrame = _frame;
		}
		RaysFullPerFrame = modeRays[ModeFull];
		RaysRelitPerFrame = modeRays[ModeRelight];
		RaysBouncedPerFrame = modeRays[ModeBounce];
		RaysPerFrame = modeRays[0] + modeRays[1] + modeRays[2];
		BricksWaiting = waiting;

		if (sleep && candidates.Count == 0 && !_mergePending)
		{
			RaysMergedPerFrame = 0; // nothing traced, nothing flagged: skip the walk over every brick
			MergesWaiting = 0;
		}
		else if (sleep)
		{
			_mergePending = false; // set again by whatever flags a re-merge from here on
			PrepareWakeLists();
			ScheduleMerges(merged);
			if (MergesWaiting > 0 || _movingMergesWaiting > 0)
				_mergePending = true;
		}
		else
		{
			for (int e = 0; e < n; e++)
				for (int mode = 0; mode < ModeCount; mode++)
					merged[e].AddRange(traced[mode * n + e]);
			foreach (Brick b in _bricks)
				if (b.TracedFrame == _frame)
			RaysMergedPerFrame = 0;
			MergesWaiting = 0;
		}

		foreach (List<Brick> list in merged)
			foreach (Brick b in list)
				b.MergedFrame = _frame;
		traceOffsets = new int[ModeCount * n];
		traceCounts = new int[ModeCount * n];
		mergeOffsets = new int[n];
		mergeCounts = new int[n];
		// Overall blur (rc_blur, passes x, y, z): the last (z) pass covers the bricks within BlurRadius of
		// the level-0 bricks updated this frame (their blurred light changed); y must also cover what z
		// reads along z, and x what y reads along y.
		blurOffsets = new int[3][];
		blurCounts = new int[3][];
		List<Brick>[][] blurred = _blurBricks;
		if (blurred.Length != 3 || blurred[0].Length != n)
			blurred = _blurBricks = [new List<Brick>[n], new List<Brick>[n], new List<Brick>[n]];
		bool blurOn = _scene.Blur > 0f;
		for (int pass = 0; pass < 3; pass++)
		{
			blurOffsets[pass] = new int[n];
			blurCounts[pass] = new int[n];
		}
		for (int e = 0; e < n; e++)
		{
			foreach (List<Brick>[] lists in blurred)
				(lists[e] ??= []).Clear();
			if (!blurOn || _entries[e].Level != 0 || merged[e].Count == 0)
				continue;
			// Blur reaches at most one brick (BlurRadius <= 4 probes): the 3x3x3 bricks around (Neighbours).
			void Add(List<Brick> list, int stamp, Brick nb)
			{
				if (nb != null && nb.Stamp != stamp)
				{
					nb.Stamp = stamp;
					list.Add(nb);
				}
			}
			int sz = ++_stamp;
			foreach (Brick b in merged[e])
				foreach (Brick nb in Neighbours(b))
					Add(blurred[2][e], sz, nb);
			int sy = ++_stamp;
			foreach (Brick b in blurred[2][e])
			{
				Brick[] around = Neighbours(b);
				Add(blurred[1][e], sy, around[NeighbourIndex(0, 0, -1)]);
				Add(blurred[1][e], sy, b);
				Add(blurred[1][e], sy, around[NeighbourIndex(0, 0, 1)]);
			}
			int sx = ++_stamp;
			foreach (Brick b in blurred[1][e])
			{
				Brick[] around = Neighbours(b);
				Add(blurred[0][e], sx, around[NeighbourIndex(0, -1, 0)]);
				Add(blurred[0][e], sx, b);
				Add(blurred[0][e], sx, around[NeighbourIndex(0, 1, 0)]);
			}
		}
		int total = 0;
		foreach (List<Brick> l in traced)
			foreach (Brick b in l)
				total += b.Probes.Length;
		foreach (List<Brick> l in merged)
			foreach (Brick b in l)
				total += b.Probes.Length;
		foreach (List<Brick>[] lists in blurred)
			foreach (List<Brick> l in lists)
				foreach (Brick b in l)
					total += b.Probes.Length;
		byte[] bytes = ArrayPool<byte>.Shared.Rent(Math.Max(total, 1) * 4);
		Span<int> dst = MemoryMarshal.Cast<byte, int>(bytes.AsSpan(0, total * 4));
		int pos = 0;
		for (int k = 0; k < traced.Length; k++)
		{
			traceOffsets[k] = pos;
			foreach (Brick b in traced[k])
			{
				b.Probes.CopyTo(dst.Slice(pos));
				pos += b.Probes.Length;
			}
			traceCounts[k] = pos - traceOffsets[k];
		}
		for (int e = 0; e < n; e++)
		{
			mergeOffsets[e] = pos;
			bool level0 = _entries[e].Level == 0;
			foreach (Brick b in merged[e])
			{
				if (level0)
				{
					// Level-0 merge lists feed the irradiance pass: bit 23 = direct light changed (its emitter
					// light is recomputed, else read from the emitter atlas).
					int q = b.RelitFrame == _frame || b.EmitterDirty ? 1 << 23 : 0;
					b.EmitterDirty = false;
					foreach (int p in b.Probes)
						dst[pos++] = p | q;
				}
				else
				{
					b.Probes.CopyTo(dst.Slice(pos));
					pos += b.Probes.Length;
				}
			}
			mergeCounts[e] = pos - mergeOffsets[e];
		}
		for (int pass = 0; pass < 3; pass++)
			for (int e = 0; e < n; e++)
			{
				blurOffsets[pass][e] = pos;
				foreach (Brick b in blurred[pass][e])
				{
					b.Probes.CopyTo(dst.Slice(pos));
					pos += b.Probes.Length;
				}
				blurCounts[pass][e] = pos - blurOffsets[pass][e];
			}
		length = total;
		return bytes;
	}

	private readonly List<(float Score, Brick B)> _candidates = [];
	private bool _mergePending = true; // some brick may have MergeGen > 0
	private int _movingMergesWaiting; // re-merges held back for MovingUpdateRate / SkeletonMeshMergeBudget
	private int[] _levelInterval = [];
	private Vector3 _cam;
	private List<Brick>[] _tracedBricks = [], _mergedBricks = [];
	private List<Brick>[][] _blurBricks = []; // per blur pass (x, y, z), per entry

	/// Top level down (the GPU merges in the same order, so a whole chain resolves in one frame): traced
	/// bricks are merged anyway; others flagged for a re-merge are added nearest-first within MergeBudget.
	/// Each merged brick flags the level below and, at level 0, wakes the next bounce generation.
	private const float MergeAgeing = 0.5f; // metres per frame waited

	private void ScheduleMerges(List<Brick>[] merged)
	{
		long budget = Math.Max(MergeBudget, 0), merges = 0;
		long skelBudget = Math.Max(SkeletonMeshMergeBudget, 1), skelMerges = 0, movingMerges = 0;
		double objectBudget = Math.Max(MovingObjectMergeBudget, 1) * _movingTurnShare, objectMerges = 0;
		int waiting = 0, movingWaiting = 0;
		var due = new List<Brick>();
		for (int level = Cascades - 1; level >= 0; level--)
		{
			due.Clear();
			foreach (RegionInfo region in _regions)
			{
				foreach (Brick b in _bricksByEntry[region.FirstEntry + level])
				{
					if (b.TracedFrame == _frame)
					{
						// Level 0: its own trace's generation only. A MergeGen handed down from above in the same
						// frame is far light changing (no bounce wake when merged alone, see Propagate); taking it
						// here started scene-wide bounce waves whenever a scroll's upper-level traces met level-0
						// traces of a moving light.
						int gen = level == 0 ? b.UpdateGen : Math.Max(b.UpdateGen, b.MergeGen);
						b.MergeGen = 0;
						b.MergeWait = 0;
						merged[b.Entry].Add(b);
						Propagate(b, gen, traced: true);
					}
					else if (b.MergeGen > 0)
					{
						due.Add(b);
					}
				}
			}
			// Nearest first, but a waiting brick moves up MergeAgeing metres per frame waited: bricks near
			// the camera are flagged again every frame (skeleton meshes, bounces), and with strict nearest-first
			// the far ones never got their turn - with many directions (costly merges) whole areas kept the
			// dark result of merging before their upper levels were traced.
			foreach (Brick b in due)
				b.CamDist = DistanceToAabb(_cam, b.Bounds) - b.MergeWait * MergeAgeing;
			due.Sort((x, y) => x.CamDist.CompareTo(y.CamDist));
			bool any = false;
			foreach (Brick b in due)
			{
				// Moving things' re-merges (mostly easing their light in) run on MovingUpdateRate's updates,
				// skeleton meshes' within their own budget. Not in MergesWaiting (Warm): it never empties while
				// they move.
				bool moving = MovingWork(b), skelMesh = moving && !b.MoverWork;
				bool objectWork = moving && b.MoverWork && !b.LightWork;
				if (moving && (!_movingTurn || (objectWork && objectMerges > 0 && objectMerges + b.Cost > objectBudget) || (skelMesh && skelMerges > 0 && skelMerges + b.Cost > skelBudget)
					|| (movingMerges > 0 && movingMerges + b.Cost > budget * _movingTurnShare)))
				{
					if (_movingTurn)
						b.MergeWait++;
					movingWaiting++;
					continue;
				}
				// At least one per level each frame, even a brick costing more than the whole budget.
				if (any && merges + b.Cost > budget)
				{
					b.MergeWait++;
					waiting++;
					continue;
				}
				if (skelMesh)
					skelMerges += b.Cost;
				if (moving)
					movingMerges += b.Cost;
				if (objectWork)
					objectMerges += b.Cost;
				any = true;
				b.MergeWait = 0;
				merges += b.Cost;
				int gen = b.MergeGen;
				b.MergeGen = 0;
				b.MovingSource = moving;
				b.MoverSource = moving && b.MoverWork;
				b.LightSource = moving && b.LightWork;
				b.OtherWork = b.MoverWork = b.LightWork = false; // consumed by this re-merge
				merged[b.Entry].Add(b);
				Propagate(b, gen, traced: false);
			}
		}
		RaysMergedPerFrame = merges;
		MergesWaiting = waiting;
		_movingMergesWaiting = movingWaiting;
	}

	// ---------------------------------------------------------------- GPU (render thread)

	/// (Re)creates the passes' uniform sets: at start, and when a growing buffer was replaced by a bigger
	/// one (RD frees the sets that used the old buffer with it).
	private void CreateUniformSets()
	{
		foreach (Rid set in new[] { _linksSet, _parallaxSet, _visSet, _traceSet, _mergeSet, _irrSet, _blurSetX, _blurSetY, _blurSetZ })
			if (set.IsValid && _rd.UniformSetIsValid(set))
				_rd.FreeRid(set);
		RDUniform U(RenderingDevice.UniformType type, int binding, Rid rid)
		{
			var u = new RDUniform { UniformType = type, Binding = binding };
			u.AddId(rid);
			return u;
		}
		RDUniform Sampled(int binding, Rid sampler, Rid texture)
		{
			var u = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = binding };
			u.AddId(sampler);
			u.AddId(texture);
			return u;
		}
		const RenderingDevice.UniformType Ubo = RenderingDevice.UniformType.UniformBuffer;
		const RenderingDevice.UniformType Ssbo = RenderingDevice.UniformType.StorageBuffer;
		const RenderingDevice.UniformType Img = RenderingDevice.UniformType.Image;

		_linksSet = _rd.UniformSetCreate(
        [
            U(Ubo, 0, _paramsBuffer), U(Ssbo, 1, _boxBuffer), U(Ssbo, 15, _bvhBuffer), U(Ssbo, 16, _bvhPrimBuffer), U(Ssbo, 19, _instanceBuffer), U(Ssbo, 20, _blasBuffer), U(Ssbo, 21, _triBuffer), U(Ssbo, 23, _hitPageBuffer), U(Ssbo, 25, _terrainBuffer), U(Ssbo, 26, _terrainHeightBuffer), U(Ssbo, 29, _tbvhBuffer), U(Ssbo, 30, _tbvhPrimBuffer), Sampled(37, _texSampler, _texAtlas), U(Ssbo, 5, _cascadeBuffer), U(Ssbo, 6, _probeDataBuffer),
			U(Ssbo, 7, _linkBuffer), U(Ssbo, 12, _maskListBuffer),
		], _linksShader, 0);
		_parallaxSet = _rd.UniformSetCreate(
        [
            U(Ubo, 0, _paramsBuffer), U(Ssbo, 1, _boxBuffer), U(Ssbo, 15, _bvhBuffer), U(Ssbo, 16, _bvhPrimBuffer), U(Ssbo, 19, _instanceBuffer), U(Ssbo, 20, _blasBuffer), U(Ssbo, 21, _triBuffer), U(Ssbo, 23, _hitPageBuffer), U(Ssbo, 25, _terrainBuffer), U(Ssbo, 26, _terrainHeightBuffer), U(Ssbo, 29, _tbvhBuffer), U(Ssbo, 30, _tbvhPrimBuffer), Sampled(37, _texSampler, _texAtlas), U(Ssbo, 5, _cascadeBuffer), U(Ssbo, 6, _probeDataBuffer),
			U(Ssbo, 11, _parallaxBuffer), U(Ssbo, 12, _maskListBuffer), U(Ssbo, 22, _brickRayBuffer),
		], _parallaxShader, 0);
		_visSet = _rd.UniformSetCreate(
        [
            U(Ubo, 0, _paramsBuffer), U(Ssbo, 1, _boxBuffer), U(Ssbo, 15, _bvhBuffer), U(Ssbo, 16, _bvhPrimBuffer), U(Ssbo, 19, _instanceBuffer), U(Ssbo, 20, _blasBuffer), U(Ssbo, 21, _triBuffer), U(Ssbo, 23, _hitPageBuffer), U(Ssbo, 25, _terrainBuffer), U(Ssbo, 26, _terrainHeightBuffer), U(Ssbo, 29, _tbvhBuffer), U(Ssbo, 30, _tbvhPrimBuffer), Sampled(37, _texSampler, _texAtlas), U(Img, 4, _visTex), U(Ssbo, 5, _cascadeBuffer),
			U(Ssbo, 6, _probeDataBuffer), U(Ssbo, 9, _visListBuffer), U(Ssbo, 14, _regionBuffer),
		], _visShader, 0);
		_traceSet = _rd.UniformSetCreate(
        [
            U(Ubo, 0, _paramsBuffer), U(Ssbo, 1, _boxBuffer), U(Ssbo, 15, _bvhBuffer), U(Ssbo, 16, _bvhPrimBuffer), U(Ssbo, 19, _instanceBuffer), U(Ssbo, 20, _blasBuffer), U(Ssbo, 21, _triBuffer), U(Ssbo, 23, _hitPageBuffer), U(Ssbo, 25, _terrainBuffer), U(Ssbo, 26, _terrainHeightBuffer), U(Ssbo, 29, _tbvhBuffer), U(Ssbo, 30, _tbvhPrimBuffer), Sampled(37, _texSampler, _texAtlas), U(Ssbo, 2, _rawBuffer), Sampled(3, _linearSampler, _irrTex),
			Sampled(4, _nearestSampler, _visTex), U(Ssbo, 5, _cascadeBuffer), U(Ssbo, 6, _probeDataBuffer), U(Ssbo, 8, _lightBuffer),
			U(Ssbo, 13, _workListBuffer), U(Ssbo, 14, _regionBuffer), U(Ssbo, 17, _hitBuffer), U(Ssbo, 18, _directBuffer), U(Ssbo, 22, _brickRayBuffer), U(Ssbo, 31, _rayTransBuffer),
		], _traceShader, 0);
		_mergeSet = _rd.UniformSetCreate(
        [
            U(Ubo, 0, _paramsBuffer), U(Ssbo, 2, _rawBuffer), U(Ssbo, 5, _cascadeBuffer), U(Ssbo, 6, _probeDataBuffer),
			U(Ssbo, 7, _linkBuffer), U(Ssbo, 10, _mergedBuffer), U(Ssbo, 11, _parallaxBuffer), U(Ssbo, 13, _workListBuffer), U(Ssbo, 22, _brickRayBuffer),
			U(Ssbo, 31, _rayTransBuffer),
		], _mergeShader, 0);
		_irrSet = _rd.UniformSetCreate(
        [
            U(Ubo, 0, _paramsBuffer), U(Ssbo, 2, _rawBuffer), U(Img, 3, _irrTex), U(Ssbo, 5, _cascadeBuffer),
			U(Ssbo, 6, _probeDataBuffer), U(Ssbo, 10, _mergedBuffer), U(Ssbo, 13, _workListBuffer), U(Ssbo, 22, _brickRayBuffer),
			U(Ssbo, 1, _boxBuffer), U(Ssbo, 15, _bvhBuffer), U(Ssbo, 16, _bvhPrimBuffer), U(Ssbo, 19, _instanceBuffer), U(Ssbo, 20, _blasBuffer),
			U(Ssbo, 21, _triBuffer), U(Ssbo, 23, _hitPageBuffer), U(Ssbo, 25, _terrainBuffer), U(Ssbo, 26, _terrainHeightBuffer), U(Ssbo, 29, _tbvhBuffer), U(Ssbo, 30, _tbvhPrimBuffer), Sampled(37, _texSampler, _texAtlas),
			U(Ssbo, 27, _emitterBuffer), U(Img, 28, _emitTex), U(Ssbo, 32, _blurCacheBuffer),
			U(Ssbo, 33, _brickOfProbeBuffer), U(Ssbo, 34, _brickChangeBuffer),
		], _irrShader, 0);
		Rid BlurSet(Rid src, Rid dst) => _rd.UniformSetCreate(
		[
			U(Ubo, 0, _paramsBuffer), U(Ssbo, 5, _cascadeBuffer), U(Ssbo, 6, _probeDataBuffer), U(Ssbo, 13, _workListBuffer),
			U(Img, 3, _irrTex), U(Img, 36, src), U(Img, 35, dst), U(Ssbo, 32, _blurCacheBuffer),
		], _blurShader, 0);
		bool blurAtlases = _irrBlurTex.IsValid;
		_blurSetX = blurAtlases ? BlurSet(_irrTex, _blurTmpA) : new Rid();
		_blurSetY = blurAtlases ? BlurSet(_blurTmpA, _blurTmpB) : new Rid();
		_blurSetZ = blurAtlases ? BlurSet(_blurTmpB, _irrBlurTex) : new Rid();
	}

	/// Growing buffers (scene geometry, lights): replaced by a bigger one when `bytes` doesn't fit. The
	/// caller uploads the whole content right after. Returns true when replaced (uniform sets are stale).
	private bool Grow(ref Rid buffer, ref uint capacity, int bytes)
	{
		if (bytes <= capacity && buffer.IsValid)
			return false;
		uint size = (uint)Math.Max(Math.Max(bytes, 64), (long)capacity * 3 / 2);
		if (buffer.IsValid)
			_rd.FreeRid(buffer);
		buffer = _rd.StorageBufferCreate(size);
		capacity = size;
		return true;
	}

	private void InitGpu()
	{
		_rd = RenderingServer.GetRenderingDevice();
		if (_rd == null)
		{
			GD.PushError("RC: no RenderingDevice (needs the Forward+ or Mobile renderer).");
			return;
		}

		_traceShader = CompileShader("rc_trace", "rc_common", "rc_regions", "core/rcgi_geometry", "rc_scene", "rc_trace");
		_mergeShader = CompileShader("rc_merge", "rc_common", "rc_merge");
		_irrShader = CompileShader("rc_irradiance", "rc_common", "rc_static_geometry", "core/rcgi_geometry", "rc_emitters", "rc_irradiance");
		_blurShader = CompileShader("rc_blur", "rc_common", "rc_blur");
		_linksShader = CompileShader("rc_links", "rc_common", "rc_static_geometry", "core/rcgi_geometry", "rc_links");
		_parallaxShader = CompileShader("rc_parallax", "rc_common", "rc_static_geometry", "core/rcgi_geometry", "rc_parallax");
		_visShader = CompileShader("rc_visibility", "rc_common", "rc_regions", "rc_static_geometry", "core/rcgi_geometry", "rc_visibility");
		if (!_traceShader.IsValid || !_mergeShader.IsValid || !_irrShader.IsValid || !_linksShader.IsValid
			|| !_parallaxShader.IsValid || !_visShader.IsValid)
			return;

		_tracePipeline = _rd.ComputePipelineCreate(_traceShader);
		_mergePipeline = _rd.ComputePipelineCreate(_mergeShader);
		_irrPipeline = _rd.ComputePipelineCreate(_irrShader);
		_blurPipeline = _rd.ComputePipelineCreate(_blurShader);
		_linksPipeline = _rd.ComputePipelineCreate(_linksShader);
		_parallaxPipeline = _rd.ComputePipelineCreate(_parallaxShader);
		_visPipeline = _rd.ComputePipelineCreate(_visShader);

		_paramsBuffer = _rd.UniformBufferCreate(ParamsFloats * 4);
		byte[] cascadeBytes = RCGI.ToBytes(PackEntries());
		// Room for MaxRegions regions: streaming adds and removes them in place (RCGIManager.Regions).
		_cascadeBuffer = _rd.StorageBufferCreate((uint)Math.Max(cascadeBytes.Length, MaxRegions * Cascades * EntryFloats * 4));
		_rd.BufferUpdate(_cascadeBuffer, 0, (uint)cascadeBytes.Length, cascadeBytes);
		byte[] regionBytes = RCGI.ToBytes(PackRegionBuffer());
		_regionBuffer = _rd.StorageBufferCreate((uint)(MaxRegions * 8 * 4));
		_rd.BufferUpdate(_regionBuffer, 0, (uint)regionBytes.Length, regionBytes);
		byte[] probeBytes = RCGI.ToBytes(_probeDataSent);
		_probeDataBuffer = _rd.StorageBufferCreate((uint)probeBytes.Length, probeBytes);
		_probeTex = _rd.TextureCreate(ProbeTextureFormat(_probeDataSent.Length / 4 / ProbeDataWidth, staging: false),
			new RDTextureView(), [probeBytes]);
		_probeDataTexture.TextureRdRid = _probeTex;
		// Scene geometry and lights: sized by their data, grown by Dispatch when it outgrows them (Grow).
		// The first upload is complete: the scene's versions start ahead of ours.
		_geoCaps = new uint[GeoBuffers];
		Grow(ref _boxBuffer, ref _geoCaps[0], RCGI.BoxStride * 64);
		Grow(ref _bvhBuffer, ref _geoCaps[1], RCGIBoxBvh.NodeStride * 128);
		Grow(ref _bvhPrimBuffer, ref _geoCaps[2], 4 * 128);
		Grow(ref _instanceBuffer, ref _geoCaps[3], RCGI.InstanceStride * 64);
		Grow(ref _blasBuffer, ref _geoCaps[4], RCGIBoxBvh.NodeStride * 1024);
		Grow(ref _triBuffer, ref _geoCaps[5], RCGIMeshBlas.TriangleStride * 1024);
		Grow(ref _lightBuffer, ref _geoCaps[6], RCGI.LightFloats * 4 * 16);
		Grow(ref _hitPageBuffer, ref _geoCaps[7], 1024);
		Grow(ref _terrainBuffer, ref _geoCaps[8], RCGITerrain.InfoStride * 4);
		Grow(ref _terrainHeightBuffer, ref _geoCaps[9], 1024);
		Grow(ref _emitterBuffer, ref _geoCaps[10], RCGI.EmitterStride * 16);
		Grow(ref _tbvhBuffer, ref _geoCaps[11], RCGIBoxBvh.NodeStride * 16);
		Grow(ref _tbvhPrimBuffer, ref _geoCaps[12], 4 * 16);
		// Ray storage is a growable pool: bricks that appear later (probes coming on where none were at load,
		// e.g. around something moved into open air) append their rays (AddBrick); room for some up front.
		long rayCap = _rayCapacity = Math.Min(TotalRays + Math.Max(TotalRays / 8, 1L << 18), (1L << 30) - 1);
		// Per-ray caches for the cheap trace modes (hit box + 1, direct light); filled by the start-up full trace.
		_hitBuffer = _rd.StorageBufferCreate((uint)(rayCap * 4));
		_directBuffer = _rd.StorageBufferCreate((uint)(rayCap * 4));
		// Raw traced rays and merged results, one uint each per ray (shared-exponent rgb + state, rc_common).
		_rawBuffer = _rd.StorageBufferCreate((uint)(rayCap * 4));
		_mergedBuffer = _rd.StorageBufferCreate((uint)(rayCap * 4));
		// New GPU buffers aren't zeroed: in the editor one often reuses the memory a previous preview just
		// freed, and before every probe is traced once, merges would read that as radiance (with another
		// probe layout it's garbage: a scene flooded with light). Zero = no light, a miss.
		// Per level-0 probe: light blur weight + neighbour mask (rc_irradiance), recomputed with emitter light.
		// Per-probe buffers hold the probe data's capacity (whole rows): streaming grows them from there.
		int probeCap = Math.Max(_probeData.Length / 4, 1);
		_blurCacheBuffer = _rd.StorageBufferCreate((uint)(probeCap * 4));
		_rd.BufferClear(_blurCacheBuffer, 0, (uint)(probeCap * 4));
		// Settling: level-0 probe -> its brick's slot in _level0Bricks (by grid cell: probes that come on
		// later belong to the same bricks), and the bricks' change maxima the irradiance pass writes.
		_level0Bricks.Clear();
		var level0 = _level0Bricks;
		var brickOf = new uint[probeCap];
		Array.Fill(brickOf, 0xFFFFFFFFu);
		for (int e = 0; e < _entries.Length; e++)
		{
			if (_entries[e].Level != 0)
				continue;
			Entry en = _entries[e];
			for (int i = 0; i < en.ProbeCount; i++)
			{
				var c = new Vector3I(i % en.Counts.X, i / en.Counts.X % en.Counts.Y, i / (en.Counts.X * en.Counts.Y));
				if (!_brickAt[e].TryGetValue(c / BrickSize, out Brick b))
					continue;
				if (b.Level0Slot < 0)
				{
					b.Level0Slot = level0.Count;
					level0.Add(b);
				}
				brickOf[en.PdOffset + i] = (uint)b.Level0Slot;
			}
		}
		_level0BrickCount = _level0Bricks.Count;
		_brickOfSlots = brickOf;
		_brickOfProbeBuffer = _rd.StorageBufferCreate((uint)(brickOf.Length * 4), UintBytes(brickOf));
		// One change slot per level-0 brick cell (InitAllocators): grown when regions are added (AllocLevel0Slot).
		int level0Cells = Math.Max(_brickChangeCap, 1);
		_brickChangeBuffer = _rd.StorageBufferCreate((uint)(level0Cells * 4));
		_rd.BufferClear(_brickChangeBuffer, 0, (uint)(level0Cells * 4));
		// Per ray: transmittance of transparent objects on its interval (rc_trace); written by full traces.
		_rayTransBuffer = _rd.StorageBufferCreate((uint)(rayCap * 4));
		foreach (Rid b in new[] { _hitBuffer, _directBuffer, _rawBuffer, _mergedBuffer, _rayTransBuffer })
			_rd.BufferClear(b, 0, (uint)(rayCap * 4));
		_brickRayBuffer = _rd.StorageBufferCreate((uint)(_brickTable.Length * 4), UintBytes(_brickTable));
		// Merge masks start as "all visible" until computed (a few frames at start).
		_linkBuffer = _rd.StorageBufferCreate((uint)(_linkCount * 4), Filled(_linkCount * 4, 0xFF));
		// Parallax masks: one byte per ray, packed 4 per uint.
		int parallaxBytes = (int)((rayCap + 3) / 4 * 4);
		_parallaxBuffer = _rd.StorageBufferCreate((uint)parallaxBytes, Filled(parallaxBytes, 0xFF));
		_maskListBuffer = _rd.StorageBufferCreate((uint)(Math.Max(MaskRaysPerFrame, 1) * 4));
		_workListCap = (uint)(Math.Max(_workListCapacity, 1) * 2 * 4);
		_workListBuffer = _rd.StorageBufferCreate(_workListCap); // trace + merge lists
		_visListBuffer = _rd.StorageBufferCreate((uint)(Math.Max(VisibilityProbesPerFrame, 1) * 4));

		_emitTex = CreateAtlas(_tilesPerRow * IrradianceResolution, _rows * IrradianceResolution,
			RenderingDevice.DataFormat.R16G16B16A16Sfloat, new Color(0, 0, 0, 0));
		_irrTex = CreateAtlas(_tilesPerRow * IrradianceResolution, _rows * IrradianceResolution,
			RenderingDevice.DataFormat.R16G16B16A16Sfloat, new Color(0, 0, 0, 0));
		// Visibility starts as "nothing within range" until each probe's map is traced.
		_visTex = CreateAtlas(_tilesPerRow * VisibilityResolution, _rows * VisibilityResolution,
			RenderingDevice.DataFormat.R16Sfloat, new Color(1e4f, 0, 0, 0));
		_gpuTilesX = _tilesPerRow;
		_gpuTilesY = _rows;

		_linearSampler = _rd.SamplerCreate(new RDSamplerState
		{
			MagFilter = RenderingDevice.SamplerFilter.Linear,
			MinFilter = RenderingDevice.SamplerFilter.Linear,
			RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
			RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
		});

		_nearestSampler = _rd.SamplerCreate(new RDSamplerState
		{
			MagFilter = RenderingDevice.SamplerFilter.Nearest,
			MinFilter = RenderingDevice.SamplerFilter.Nearest,
			RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
			RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
		});

		_texSampler = _rd.SamplerCreate(new RDSamplerState
		{
			MagFilter = RenderingDevice.SamplerFilter.Linear,
			MinFilter = RenderingDevice.SamplerFilter.Linear,
			MipFilter = RenderingDevice.SamplerFilter.Linear,
			RepeatU = RenderingDevice.SamplerRepeatMode.Repeat,
			RepeatV = RenderingDevice.SamplerRepeatMode.Repeat,
		});
		_texAtlas = CreateTextureAtlas(null);

		CreateUniformSets();

		_irradianceTexture.TextureRdRid = _irrTex;
		_visibilityTexture.TextureRdRid = _visTex;
		if (_scene.RaytracedAudio && !Engine.IsEditorHint())
			_soundFailed = !InitSound(SoundSizesFor(_scene.AudioRayQuality)); // now, not in the middle of the game with the first sound
		_gpuReady = true;
	}

	/// An integer stored exactly in a float slot of the cascade table: its bits, with bit 30 set so the GPU
	/// sees an ordinary (not denormal) float. rc_common.comp's c_exact() undoes it. Up to 2^30.
	private static float ExactInt(long v) => BitConverter.Int32BitsToSingle((int)(0x40000000L | v));

	/// 5 vec4 per entry; layout documented in rc_common.comp.
	private const int EntryFloats = 20;
	private float[] PackEntries()
	{
		var f = new float[_entries.Length * EntryFloats];
		for (int i = 0; i < _entries.Length; i++)
		{
			Entry e = _entries[i];
			int o = i * EntryFloats;
			RCGI.PutVec4(f, o + 16, new Vector3(e.Wrap.X, e.Wrap.Y, e.Wrap.Z), 0);
			RCGI.PutVec4(f, o + 0, e.Origin, e.Spacing);
			RCGI.PutVec4(f, o + 4, new Vector3(e.Counts.X, e.Counts.Y, e.Counts.Z), e.DirRes);
			f[o + 8] = e.TStart;
			f[o + 9] = e.TEnd;
			f[o + 10] = ExactInt(e.BrickOffset); // first brick in the brick ray table
			f[o + 11] = e.ProbeCount;
			f[o + 12] = ExactInt(e.LinkOffset);
			f[o + 13] = e.Level;
			f[o + 14] = e.Upper;
			f[o + 15] = ExactInt(e.PdOffset);
		}
		return f;
	}

	private static readonly Dictionary<string, RDShaderSpirV> SpirvCache = [];

	/// A streaming rebuild (inactive) leaves half the cores to the game's main and render threads: with
	/// all of them busy laying out probes, frames stalled.
	private ParallelOptions LayoutParallelism => new()
	{
		MaxDegreeOfParallelism = Active && Background ? Math.Max(1, System.Environment.ProcessorCount - 2) : Active ? -1 : Math.Max(1, System.Environment.ProcessorCount / 2),
	};

	private Rid CompileShader(string name, params string[] parts)
	{
		var src = new System.Text.StringBuilder("#version 450\n");
		src.Append($"#define RC_N0 {DirectionResolution}\n");
		src.Append($"#define RC_VIS {VisibilityResolution}\n");
		src.Append($"#define RC_IRR {IrradianceResolution}\n");
		src.Append($"#define RC_IRR_PROBES {IrrProbesPerGroup}\n");
		if (name is "rc_trace" or "rc_merge" or "rc_irradiance" or "rc_parallax")
			src.Append("#define RC_BRICK_RAYS\n");
		foreach (string part in parts)
			if (part.Length == 0 || part.StartsWith('#'))
				src.Append(part).Append('\n'); // a preprocessor line ("#define MSAA"), or none
			else
				src.Append(RCGIPaths.ReadShader(part.Contains('/') ? $"{RCGIPaths.Root}/{part}.comp" : $"{RCGIPaths.Rc}/{part}.comp")).Append('\n');

		// GLSL -> SPIR-V is most of the start-up cost here: streaming starts a manager whenever the loaded
		// volumes change, so compiled code is kept for the session (keyed by the full source).
		string text = src.ToString();
		if (!SpirvCache.TryGetValue(text, out RDShaderSpirV spirv))
		{
			var source = new RDShaderSource { Language = RenderingDevice.ShaderLanguage.Glsl, SourceCompute = text };
			spirv = _rd.ShaderCompileSpirVFromSource(source);
			if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
			{
				GD.PushError($"RC: {name} failed to compile:\n{spirv.CompileErrorCompute}");
				return new Rid();
			}
			SpirvCache[text] = spirv;
		}
		return _rd.ShaderCreateFromSpirV(spirv, name);
	}

	/// Creates a sampled + storage 2D texture with every texel set to `texel` (raw bytes of one texel).
	private Rid CreateAtlas(int width, int height, RenderingDevice.DataFormat dataFormat, Color fill)
	{
		var format = new RDTextureFormat
		{
			Format = dataFormat,
			TextureType = RenderingDevice.TextureType.Type2D,
			Width = (uint)width,
			Height = (uint)height,
			UsageBits = RenderingDevice.TextureUsageBits.SamplingBit
				| RenderingDevice.TextureUsageBits.StorageBit
				| RenderingDevice.TextureUsageBits.CanUpdateBit
				| RenderingDevice.TextureUsageBits.CanCopyFromBit
				| RenderingDevice.TextureUsageBits.CanCopyToBit, // TextureClear
		};
		// Filled on the GPU: building the initial data on the CPU took tens of ms for big atlases (on the
		// main thread, a hitch whenever streaming swaps in a new manager).
		Rid tex = _rd.TextureCreate(format, new RDTextureView());
		_rd.TextureClear(tex, fill, 0, 1, 0, 1);
		return tex;
	}

	private int _gpuBlasVersion = -1; // render thread: the RCGI.BlasVersion in the buffers
	private TextureAtlasUpload _gpuAtlas; // render thread: the layers in the texture array
	private const int SpareTextureLayers = 32, MostTextureLayers = 2048;

	/// As many layers as the array for these is made with: room for the textures of meshes that come later.
	private static int RoomForLayers(int layers) =>
		Math.Max(layers, Math.Min((layers * 5 / 4 / SpareTextureLayers + 1) * SpareTextureLayers, MostTextureLayers));

	/// The new layers alone, when the rest is in the array already and there is room.
	private bool AddTextureLayers(TextureAtlasUpload atlas)
	{
		TextureAtlasUpload had = _gpuAtlas;
		if (had == null || had.Layers.Length == 0 || atlas.Layers.Length < had.Layers.Length || had.Size != atlas.Size || had.Mips != atlas.Mips
			|| atlas.Layers.Length > RoomForLayers(_atlasMadeFor))
			return false;
		for (int i = 0; i < had.Layers.Length; i++)
			if (!ReferenceEquals(had.Layers[i], atlas.Layers[i]))
				return false;
		for (int i = had.Layers.Length; i < atlas.Layers.Length; i++)
			if (_rd.TextureUpdate(_texAtlas, (uint)i, atlas.Layers[i]) != Error.Ok)
				return false;
		return true;
	}

	private int _atlasMadeFor;

	/// The texture array for binding 37: the given layers, or one white texel.
	private Rid CreateTextureAtlas(TextureAtlasUpload atlas)
	{
		bool empty = atlas == null || atlas.Layers.Length == 0;
		var format = new RDTextureFormat
		{
			Format = RenderingDevice.DataFormat.R8G8B8A8Srgb,
			Width = empty ? 1u : (uint)atlas.Size,
			Height = empty ? 1u : (uint)atlas.Size,
			Depth = 1,
			ArrayLayers = empty ? 1u : (uint)RoomForLayers(atlas.Layers.Length),
			Mipmaps = empty ? 1u : (uint)atlas.Mips,
			TextureType = RenderingDevice.TextureType.Type2DArray,
			UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.CanUpdateBit,
		};
		var data = new Godot.Collections.Array<byte[]>();
		if (empty)
			data.Add([255, 255, 255, 255]);
		else
			foreach (byte[] layer in atlas.Layers)
				data.Add(layer);
		if (!empty)
		{
			var none = new byte[atlas.Layers[0].Length];
			while (data.Count < RoomForLayers(atlas.Layers.Length))
				data.Add(none);
			_atlasMadeFor = atlas.Layers.Length;
		}
		return _rd.TextureCreate(format, new RDTextureView(), data);
	}

	private static byte[] UintBytes(uint[] values)
	{
		var bytes = new byte[Math.Max(values.Length, 1) * 4];
		Buffer.BlockCopy(values, 0, bytes, 0, values.Length * 4);
		return bytes;
	}

	private static byte[] Filled(int length, byte value)
	{
		var b = new byte[length];
		Array.Fill(b, value);
		return b;
	}

	/// Render thread: the traced scene as of a frame (PackGeometry).
	private void UploadGeometry(GeometryUpload g)
	{
		if (!_gpuReady)
		{
			if (g.DeformStatic != null)
				_deformStaticPending = g.DeformStatic;
			return;
		}
		_rd.BufferUpdate(_paramsBuffer, 0, (uint)g.Params.Length, g.Params);
		bool grown = false;
		// kept: the first bytes are on the GPU already, unless the buffer has to grow (with room to spare for the next)
		void Upload(ref Rid buffer, int cap, byte[] data, int kept = -1)
		{
			if (data.Length == 0)
				return;
			bool grew = data.Length > _geoCaps[cap] && Grow(ref buffer, ref _geoCaps[cap], kept >= 0 ? data.Length + data.Length / 4 : data.Length)
				|| Grow(ref buffer, ref _geoCaps[cap], data.Length);
			grown |= grew;
			int from = grew ? 0 : Math.Max(kept, 0) & ~3;
			if (from < data.Length)
				_rd.BufferUpdate(buffer, (uint)from, (uint)(data.Length - from), data.AsSpan(from));
		}
		Upload(ref _boxBuffer, 0, g.Boxes);
		Upload(ref _bvhBuffer, 1, g.Bvh);
		Upload(ref _bvhPrimBuffer, 2, g.BvhPrims);
		Upload(ref _instanceBuffer, 3, g.Instances);
		if (g.Blas.Length > 0)
		{
			bool next = _gpuBlasVersion >= 0 && g.BlasVersion == _gpuBlasVersion + 1;
			_gpuBlasVersion = g.BlasVersion;
			Upload(ref _blasBuffer, 4, g.Blas, next ? g.BlasKept : 0);
			Upload(ref _triBuffer, 5, g.Triangles, next ? g.TrianglesKept : 0);
		}
		Upload(ref _lightBuffer, 6, g.Lights);
		Upload(ref _hitPageBuffer, 7, g.HitPages);
		Upload(ref _terrainBuffer, 8, g.Terrains);
		Upload(ref _terrainHeightBuffer, 9, g.TerrainHeights);
		Upload(ref _emitterBuffer, 10, g.Emitters);
		Upload(ref _tbvhBuffer, 11, g.TransparentBvh);
		Upload(ref _tbvhPrimBuffer, 12, g.TransparentBvhPrims);
		if (g.Atlas != null)
		{
			if (!AddTextureLayers(g.Atlas))
			{
				// Freeing the old array frees the uniform sets using it (the reflection sets are remade on use).
				Rid old = _texAtlas;
				_texAtlas = CreateTextureAtlas(g.Atlas);
				if (old.IsValid)
					_rd.FreeRid(old);
				grown = true;
			}
			_gpuAtlas = g.Atlas;
		}
		if (grown)
			CreateUniformSets();
		RunDeform(g.DeformStatic, g.DeformFrame);
	}

	private void Dispatch(ulong frame, GeometryUpload geometry, int[] visBatch,
		int[] maskList, int[] maskOffsets, int[] maskCounts, byte[] workList, int workLength, int[] traceOffsets, int[] traceCounts,
		int[] mergeOffsets, int[] mergeCounts, int[][] blurOffsets, int[][] blurCounts, bool blurOn)
	{
		if (!_gpuReady)
		{
			ArrayPool<byte>.Shared.Return(workList);
			UploadGeometry(geometry);
			return;
		}
		if (blurOn != _irrBlurTex.IsValid)
			SetBlurAtlases(blurOn);

		UploadGeometry(geometry);

		ReadTimestamps();
		ReadSoundTimestamps(); // (also here: the sound runs only every few frames)
		_rd.CaptureTimestamp("rc_begin");
		if (visBatch.Length > 0)
		{
			UploadInts(_visListBuffer, visBatch);
			RunPass(_visPipeline, _visSet, visBatch.Length, visBatch.Length);
		}
		if (maskList.Length > 0)
		{
			UploadInts(_maskListBuffer, maskList);
			// One list per pass, every entry's dispatch in it: each entry writes its own probes' links /
			// masks, so they need no barriers between them. A list per entry and pass (two dozen with a few
			// volumes) cost ~0.25 ms of GPU time in list overhead alone, every frame something moved.
			long maskList0 = BeginList(_linksPipeline, _linksSet);
			for (int e = 0; e < maskCounts.Length; e++)
				if (maskCounts[e] > 0)
					DispatchIn(maskList0, GroupsFor(maskCounts[e], 64), e, maskOffsets[e], maskCounts[e]);
			_rd.ComputeListEnd();
			long maskList1 = BeginList(_parallaxPipeline, _parallaxSet);
			for (int e = 0; e < maskCounts.Length; e++)
				if (maskCounts[e] > 0)
					DispatchIn(maskList1, GroupsFor((long)maskCounts[e] * _entries[e].Dirs, 64), e, maskOffsets[e], maskCounts[e]);
			_rd.ComputeListEnd();
		}
		if (workLength > 0)
		{
			// Probes that came on (RePlace) can outgrow the list.
			if (workLength * 4 > _workListCap)
			{
				_rd.FreeRid(_workListBuffer);
				_workListCap = (uint)(workLength * 4 * 3 / 2);
				_workListBuffer = _rd.StorageBufferCreate(_workListCap);
				CreateUniformSets();
			}
			_rd.BufferUpdate(_workListBuffer, 0, (uint)(workLength * 4), workList);
		}
		ArrayPool<byte>.Shared.Return(workList);
		_rd.CaptureTimestamp("rc_prep");

		// One compute list per stage. Dispatches inside a list get no barriers between them, so the many
		// small ones overlap on the GPU; separate lists were serialised (they all write the same buffers).
		// Trace: every dispatch writes its own rays.
		long list = BeginList(_tracePipeline, _traceSet);
		for (int mode = 0; mode < ModeCount; mode++)
			for (int e = 0; e < _entries.Length; e++)
			{
				int k = mode * _entries.Length + e;
				if (traceCounts[k] > 0)
					DispatchIn(list, GroupsFor((long)traceCounts[k] * _entries[e].Dirs, 64), e, traceOffsets[k], traceCounts[k], mode);
			}
		_rd.ComputeListEnd();
		_rd.CaptureTimestamp("rc_trace");

		// Each region from its top level down: lower levels merge against the freshest upper results, so
		// a barrier between levels; a level's regions are independent.
		list = BeginList(_mergePipeline, _mergeSet);
		bool pending = false;
		for (int level = Cascades - 1; level >= 0; level--)
		{
			if (pending)
			{
				_rd.ComputeListAddBarrier(list);
				pending = false;
			}
			foreach (RegionInfo region in _regions)
			{
				int e = region.FirstEntry + level;
				if (mergeCounts[e] == 0)
					continue;
				DispatchIn(list, GroupsFor((long)mergeCounts[e] * _entries[e].Dirs, 64), e, mergeOffsets[e], mergeCounts[e]);
				pending = true;
			}
		}
		_rd.ComputeListEnd();
		_rd.CaptureTimestamp("rc_merge");

		list = BeginList(_irrPipeline, _irrSet);
		foreach (RegionInfo region in _regions)
		{
			int e = region.FirstEntry;
			if (mergeCounts[e] > 0)
				DispatchIn(list, GroupsFor(mergeCounts[e], IrrProbesPerGroup), e, mergeOffsets[e], mergeCounts[e]);
		}
		_rd.ComputeListEnd();
		// Blur: x, y, z passes, each its own list (the next reads what it wrote).
		Rid[] blurSets = [_blurSetX, _blurSetY, _blurSetZ];
		for (int pass = 0; pass < 3 && blurOn; pass++)
		{
			bool any = false;
			foreach (int count in blurCounts[pass])
				any |= count > 0;
			if (!any)
				continue;
			list = BeginList(_blurPipeline, blurSets[pass]);
			foreach (RegionInfo region in _regions)
			{
				int e = region.FirstEntry;
				if (blurCounts[pass][e] > 0)
					DispatchIn(list, blurCounts[pass][e], e, blurOffsets[pass][e], blurCounts[pass][e], pass | (pass == 2 ? 4 : 0));
			}
			_rd.ComputeListEnd();
		}
		_rd.CaptureTimestamp("rc_irradiance");
		// Settling: hand this frame's brick changes to the main thread (a few KB, no stall), then start
		// collecting the next frames'. While one readback is in flight the maxima keep accumulating.
		if (_brickChangeReading == 0 && _level0BrickCount > 0)
		{
			_brickChangeReading = 1;
			uint size = (uint)(_level0BrickCount * 4);
			ulong from = _brickChangeFrom, to = frame + 1;
			_brickChangeFrom = to;
			_rd.BufferGetDataAsync(_brickChangeBuffer, Callable.From<byte[]>(data =>
			{
				Interlocked.Exchange(ref _brickChanges, new BrickChangeData(data, from, to));
				_brickChangeReading = 0;
			}), 0, size);
			_rd.BufferClear(_brickChangeBuffer, 0, size);
		}
	}

	/// Settling past SettleUpdates: a level-0 brick whose light still moved by more than SettleThreshold
	/// in an update (read back from rc_irradiance, a few frames late) is still converging - its bounce
	/// light - so it and the bricks that see it get SettleGenerations more
	/// bounce generations. All still-moving bricks advance together, one batch per readback: a brick
	/// kept updating on its own just followed its neighbours' stale light, looked settled and stopped
	/// early. Bricks skeleton meshes or moving lights changed are left alone (MovingFrame).
	private void ReadBrickChanges()
	{
		BrickChangeData read = Interlocked.Exchange(ref _brickChanges, null);
		float threshold = _scene.SettleThreshold;
		if (read == null || !SleepWhenSettled || threshold <= 0f || SingleBounce)
			return;
		uint limit = (uint)Mathf.Clamp(threshold * 65535f, 1f, 65535f);
		int n = Math.Min(_level0Bricks.Count, read.Data.Length / 4);
		bool scrolling = System.Diagnostics.Stopwatch.GetTimestamp() - _lastScrollTicks < ScrollSettleTicks;
		_settling.Clear();
		for (int i = 0; i < n; i++)
		{
			Brick b = _level0Bricks[i];
			if (b == null)
				continue; // its region was removed
			// Skeleton meshes' (and smoothed) changes are left to their own settling: an animating one keeps
			// its light changing, and waking around it would keep the whole neighbourhood re-tracing.
			bool moved = BinaryPrimitives.ReadUInt32LittleEndian(read.Data.AsSpan(i * 4)) > limit;
			// While a camera volume scrolls, light everywhere shifts a little (finer / coarser levels take over
			// where it samples): only a real change's bounce, traced in the window, keeps settling - otherwise
			// every brick looked unsettled and woke everything around it for as long as the camera moved.
			if (moved && scrolling && (!b.RealChain || b.TracedFrame == ulong.MaxValue || b.TracedFrame < read.From))
				continue;
			if (moved && b.MovingFrame + MovingSettleFrames < read.From)
				_settling.Add(b);
		}
		// Their wake lists first, in parallel (after a scroll hundreds are missing at once).
		float reach = Mathf.Max(BounceWakeDistance, 0f);
		if (reach == _wakeListDistance)
		{
			_needWakes.Clear();
			foreach (Brick b in _settling)
				if (b.Wakes == null)
					_needWakes.Add(b);
			if (_needWakes.Count > 1)
				Parallel.ForEach(_needWakes, b => b.Wakes = BuildWakeList(b, reach));
		}
		foreach (Brick b in _settling)
			WakeForBounce(b, SettleGenerations);
	}

	private readonly List<Brick> _settling = [];

	/// Bounce generations per readback for a brick still converging. 1: more (2, or keeping it awake
	/// until settled) let bricks run ahead of their neighbours and stop early with part of the old light.
	private const int SettleGenerations = 1;
	/// A brick a skeleton mesh's change reached this many frames before a readback window (or during it) is
	/// left alone by it: its light changing is the skeleton mesh's doing (readbacks arrive a few frames late).
	private const ulong MovingSettleFrames = 8;

	/// Blur's three atlases (blurred + two pass results, ~3x the irradiance atlas in GPU memory) exist only
	/// while Blur > 0. Created, the blurred one starts as a copy of the unblurred light (no black frames
	/// while the re-light that a Blur change starts reaches every probe); the materials switch to it once
	/// BlurAtlasReady. Render thread.
	private void SetBlurAtlases(bool on)
	{
		if (on)
		{
			int w = _gpuTilesX * IrradianceResolution, h = _gpuTilesY * IrradianceResolution;
			var fmt = RenderingDevice.DataFormat.R16G16B16A16Sfloat;
			_irrBlurTex = CreateAtlas(w, h, fmt, new Color(0, 0, 0, 0));
			_blurTmpA = CreateAtlas(w, h, fmt, new Color(0, 0, 0, 0));
			_blurTmpB = CreateAtlas(w, h, fmt, new Color(0, 0, 0, 0));
			_rd.TextureCopy(_irrTex, _irrBlurTex, Vector3.Zero, Vector3.Zero, new Vector3(w, h, 1), 0, 0, 0, 0);
			_irradianceBlurTexture.TextureRdRid = _irrBlurTex;
			CreateUniformSets();
			BlurAtlasReady = true;
			RCGILog.Info($"RC: blur on ({3L * w * h * 8 / (1024 * 1024)} MB of atlases)");
		}
		else
		{
			BlurAtlasReady = false;
			_irradianceBlurTexture.TextureRdRid = new Rid();
			foreach (Rid set in new[] { _blurSetX, _blurSetY, _blurSetZ })
				if (set.IsValid && _rd.UniformSetIsValid(set))
					_rd.FreeRid(set);
			foreach (Rid tex in new[] { _irrBlurTex, _blurTmpA, _blurTmpB })
				if (tex.IsValid)
					_rd.FreeRid(tex);
			_irrBlurTex = _blurTmpA = _blurTmpB = _blurSetX = _blurSetY = _blurSetZ = new Rid();
			RCGILog.Info("RC: blur off (atlases freed)");
		}
	}

	/// Blur's atlases exist (render thread sets it): the materials may sample the blurred one.
	private volatile bool BlurAtlasReady;

	private void UploadInts(Rid buffer, int[] values)
	{
		var bytes = new byte[values.Length * 4];
		Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
		_rd.BufferUpdate(buffer, 0, (uint)bytes.Length, bytes);
	}

	private static long GroupsFor(long items, int perGroup) => (items + perGroup - 1) / perGroup;

	/// Level-0 probes per rc_irradiance workgroup (must match IRR_PROBES in rc_irradiance.comp).
	// Probes per irradiance workgroup (rc_irradiance RC_IRR_PROBES): threads per probe = max(inputs, outputs).
	private int IrrProbesPerGroup
	{
		get
		{
			int t = Math.Max(DirectionResolution * DirectionResolution, IrradianceResolution * IrradianceResolution);
			return t >= 256 ? 1 : t >= 128 ? 2 : 4;
		}
	}

	private long BeginList(Rid pipeline, Rid set)
	{
		long list = _rd.ComputeListBegin();
		_rd.ComputeListBindComputePipeline(list, pipeline);
		_rd.ComputeListBindUniformSet(list, set, 0);
		return list;
	}

	private readonly byte[] _push = new byte[16];

	/// One dispatch inside a list from BeginList; push = the pass's ivec4 push constant (up to 4 ints).
	private void DispatchIn(long list, long groups, params int[] push)
	{
		Array.Clear(_push);
		Buffer.BlockCopy(push, 0, _push, 0, Math.Min(push.Length, 4) * 4);
		_rd.ComputeListSetPushConstant(list, _push, 16);
		_rd.ComputeListDispatch(list, (uint)Math.Min(groups, MaxGroupsX), (uint)((groups + MaxGroupsX - 1) / MaxGroupsX), 1);
	}

	/// push: up to 4 ints for the pass's ivec4 push constant; none = the pass has no push constant.
	private void RunPass(Rid pipeline, Rid set, long groups, params int[] push)
	{
		uint x = (uint)Math.Min(groups, MaxGroupsX);
		uint y = (uint)((groups + MaxGroupsX - 1) / MaxGroupsX);
		long list = _rd.ComputeListBegin();
		_rd.ComputeListBindComputePipeline(list, pipeline);
		_rd.ComputeListBindUniformSet(list, set, 0);
		if (push.Length > 0)
		{
			var bytes = new byte[16];
			Buffer.BlockCopy(push, 0, bytes, 0, Math.Min(push.Length, 4) * 4);
			_rd.ComputeListSetPushConstant(list, bytes, 16);
		}
		_rd.ComputeListDispatch(list, x, y, 1);
		_rd.ComputeListEnd();
	}

	private void ReadTimestamps()
	{
		// Timestamps are in nanoseconds.
		ulong begin = 0, prep = 0, trace = 0, merge = 0, irr = 0;
		uint count = _rd.GetCapturedTimestampsCount();
		for (uint i = 0; i < count; i++)
		{
			switch (_rd.GetCapturedTimestampName(i))
			{
				case "rc_begin": begin = _rd.GetCapturedTimestampGpuTime(i); break;
				case "rc_prep": prep = _rd.GetCapturedTimestampGpuTime(i); break;
				case "rc_trace": trace = _rd.GetCapturedTimestampGpuTime(i); break;
				case "rc_merge": merge = _rd.GetCapturedTimestampGpuTime(i); break;
				case "rc_irradiance": irr = _rd.GetCapturedTimestampGpuTime(i); break;
			}
		}
		if (begin == 0 || prep < begin || trace < prep || merge < trace || irr < merge)
			return;
		_gpuPrepMs = Mathf.Lerp(_gpuPrepMs, (prep - begin) / 1e6f, TimingSmoothing);
		_gpuTraceMs = Mathf.Lerp(_gpuTraceMs, (trace - prep) / 1e6f, TimingSmoothing);
		_gpuMergeMs = Mathf.Lerp(_gpuMergeMs, (merge - trace) / 1e6f, TimingSmoothing);
		_gpuIrrMs = Mathf.Lerp(_gpuIrrMs, (irr - merge) / 1e6f, TimingSmoothing);
	}

	// ---------------------------------------------------------------- per frame

	// ---------------------------------------------------------------- debug view (RCGI.ShowBricks)

	private MultiMeshInstance3D _brickDebug;
	private float[] _brickDebugBuffer = [];

	/// Every probe of the bricks with storage as a small solid cube in its brick's state colour (one
	/// MultiMesh, rebuilt every few frames). Level-0 probes sit where they were placed (relocation
	/// included); coarser levels' probes are bigger cubes.
	private void UpdateBrickDebug()
	{
		RCGI.ShowBricksMode mode = Active ? _scene.ShowBricks : RCGI.ShowBricksMode.Off;
		if (mode == RCGI.ShowBricksMode.Off)
		{
			if (_brickDebug != null)
				_brickDebug.Visible = false;
			return;
		}
		if (_brickDebug == null)
		{
			_brickDebug = new MultiMeshInstance3D
			{
				Name = "BrickDebug",
				CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
				Multimesh = new MultiMesh
				{
					TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
					UseColors = true,
					Mesh = new BoxMesh
					{
						Size = Vector3.One,
						Material = new StandardMaterial3D
						{
							ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
							VertexColorUseAsAlbedo = true,
							VertexColorIsSrgb = true, // the state colours are picked as seen on screen
						},
					},
				},
			};
			AddChild(_brickDebug);
		}
		_brickDebug.Visible = true;
		MultiMesh mm = _brickDebug.Multimesh;
		if (_frame % 4 != 0 && mm.InstanceCount > 0)
			return;
		int count = 0;
		foreach (Brick b in _bricks)
			if (mode == RCGI.ShowBricksMode.AllLevels || _entries[b.Entry].Level == 0)
				count += b.Probes.Length;
		const int Stride = 16; // 3x4 transform + colour
		if (_brickDebugBuffer.Length != count * Stride)
			_brickDebugBuffer = new float[count * Stride];
		float[] buf = _brickDebugBuffer;
		int k = 0;
		foreach (Brick b in _bricks)
		{
			Entry e = _entries[b.Entry];
			if (mode != RCGI.ShowBricksMode.AllLevels && e.Level != 0)
				continue;
			Color c;
			if (e.Level > 0)
				c = new Color(0.25f, 0.45f, 1f).Darkened(0.2f * (e.Level - 1));
			else if (_frame - b.LastUpdate <= 4 && b.LastUpdate != 0)
				c = new Color(1f, 1f, 1f);
			else if (b.Changed || b.Pending > 0 || b.MergeGen > 0)
				c = new Color(1f, 0.55f, 0.1f);
			else if (b.Added)
				c = new Color(1f, 0.2f, 0.9f);
			else
				c = new Color(0.2f, 0.85f, 0.3f);
			// Sized by the region's level-0 spacing: coarser levels a little bigger, not by their own spacing.
			float size = _entries[b.Entry - e.Level].Spacing * 0.12f * (1f + 0.25f * e.Level);
			foreach (int i in b.Probes)
			{
				var p = e.Origin + (Vector3)e.Logical(i) * e.Spacing;
				if (e.Level == 0)
				{
					int gp = (e.PdOffset + i) * 4;
					p += new Vector3(_probeData[gp], _probeData[gp + 1], _probeData[gp + 2]);
				}
				int o = k++ * Stride;
				buf[o] = size; buf[o + 1] = 0f; buf[o + 2] = 0f; buf[o + 3] = p.X;
				buf[o + 4] = 0f; buf[o + 5] = size; buf[o + 6] = 0f; buf[o + 7] = p.Y;
				buf[o + 8] = 0f; buf[o + 9] = 0f; buf[o + 10] = size; buf[o + 11] = p.Z;
				buf[o + 12] = c.R; buf[o + 13] = c.G; buf[o + 14] = c.B; buf[o + 15] = 1f;
			}
		}
		if (mm.InstanceCount != count)
			mm.InstanceCount = count;
		if (count > 0)
			mm.Buffer = buf;
	}

	/// Params UBO; layout documented in rc_common.comp.
	private byte[] PackParams(int lightCount)
	{
		var f = new float[ParamsFloats];
		f[0] = _scene.Boxes.Count;
		f[1] = lightCount;
		f[2] = _entries.Length;
		f[3] = _tilesPerRow;
		RCGI.PutVec4(f, 4, _inSunDir, _inSunOn ? 1 : 0);
		RCGI.PutColor(f, 8, _inSunColor, 1);
		_scene.GetSky(out Color top, out Color horizon, out Color ground);
		RCGI.PutColor(f, 12, top, 1);
		RCGI.PutColor(f, 16, horizon, 1);
		RCGI.PutColor(f, 20, ground, 1);
		float[] skyMap = _scene.SkyMap;
		f[23] = skyMap != null ? 1 : 0;
		skyMap?.CopyTo(f, 44);
		f[24] = NormalBias;
		f[25] = ViewBias;
		f[26] = BounceEnergy;
		f[27] = ColorBleed;
		f[28] = BackfaceThreshold;
		f[29] = VisibilityRange;
		f[30] = UseVisibility ? 1 : 0;
		f[31] = UseMergeLinks ? 1 : 0;
		f[32] = _regions.Count;
		f[33] = UseMergeParallax ? MergeParallaxCascades : 0;
		f[34] = BounceFromBaseRegion ? 1 : 0;
		f[35] = SkeletonMeshClearance;
		f[36] = _scene.PrimitiveCount;
		f[37] = _scene.TerrainCount;
		f[38] = _scene.EmitterCount;
		f[39] = _scene.TransparentCount;
		f[40] = Mathf.Clamp(_scene.BlurMaxDifference, 0.01f, 1f);
		f[41] = BounceIntensity;
		f[42] = Mathf.Clamp(_scene.Blur, 0f, 1f);
		f[43] = Mathf.Clamp(_scene.BlurRadius, 1, 4);
		return RCGI.ToBytes(f);
	}

	// ---------------------------------------------------------------- teardown

	/// The camera bricks are prioritised around: the game's, or in the editor the main 3D viewport's.
	private Camera3D ViewCamera()
	{
#if TOOLS
		if (Engine.IsEditorHint())
			return EditorInterface.Singleton.GetEditorViewport3D(0)?.GetCamera3D();
#endif
		return GetViewport()?.GetCamera3D();
	}

	/// Frees the GPU resources right now (editor: before a C# assembly reload, when no deferred call may
	/// be left behind). _ExitTree then has nothing left to do.
	public void ShutdownNow()
	{
		JoinFrame();
		_setupTask?.Wait(); // not across a C# reload
		_replaceTask?.Wait();
		_gpuReady = false;
		_irradianceTexture.TextureRdRid = new Rid();
		_irradianceBlurTexture.TextureRdRid = new Rid();
		_visibilityTexture.TextureRdRid = new Rid();
		_probeDataTexture.TextureRdRid = new Rid();
		if (_rd == null)
			return;
		foreach (Rid rid in AllRids())
			if (rid.IsValid)
				_rd.FreeRid(rid);
		_rd = null;
	}

	private Rid[] AllRids() =>
	[
		.. ReflectRids(),
		.. LightQueryRids(),
		.. DeformRids(),
		.. SoundRids(),
		_traceSet, _mergeSet, _irrSet, _linksSet, _parallaxSet, _visSet, _blurSetX, _blurSetY, _blurSetZ,
		_tracePipeline, _mergePipeline, _irrPipeline, _linksPipeline, _parallaxPipeline, _visPipeline, _blurPipeline,
		_traceShader, _mergeShader, _irrShader, _linksShader, _parallaxShader, _visShader, _blurShader,
		_paramsBuffer, _cascadeBuffer, _regionBuffer, _boxBuffer, _bvhBuffer, _bvhPrimBuffer, _lightBuffer, _rawBuffer, _mergedBuffer, _probeDataBuffer,
		_instanceBuffer, _blasBuffer, _triBuffer, _hitPageBuffer, _terrainBuffer, _terrainHeightBuffer, _emitterBuffer, _tbvhBuffer, _tbvhPrimBuffer, _rayTransBuffer, _blurCacheBuffer,
		_brickOfProbeBuffer, _brickChangeBuffer,
		_hitBuffer, _directBuffer,
		_linkBuffer, _parallaxBuffer, _visListBuffer, _maskListBuffer, _workListBuffer, _brickRayBuffer,
		_irrTex, _irrBlurTex, _blurTmpA, _blurTmpB, _visTex, _emitTex, _probeTex, _linearSampler, _nearestSampler, _texAtlas, _texSampler,
	];

	public override void _ExitTree()
	{
		HookPreDraw(false);
		JoinFrame();
		_setupTask?.Wait();
		_replaceTask?.Wait();
		_gpuReady = false;
		_irradianceTexture.TextureRdRid = new Rid();
		_irradianceBlurTexture.TextureRdRid = new Rid();
		_visibilityTexture.TextureRdRid = new Rid();
		_probeDataTexture.TextureRdRid = new Rid();
		RenderingDevice rd = _rd;
		_rd = null;
		if (rd == null)
			return;
		Rid[] rids = AllRids();
		RenderingServer.CallOnRenderThread(Callable.From(() =>
		{
			foreach (Rid rid in rids)
				if (rid.IsValid)
					rd.FreeRid(rid);
		}));
	}
}
