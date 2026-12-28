using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

/// The per-frame update runs on a worker thread. The main thread only reads the scene (CaptureInputs:
/// node transforms, lights, the camera - the engine's scene tree is not thread-safe) and hands the
/// finished work to the GPU. Frame N's work runs while the engine draws frame N and runs frame N+1's
/// physics and scripts; frame N+1 joins it and submits its dispatch before drawing - the GI is one
/// frame later than when it ran on the main thread, the main thread is free of it.
///
/// While the worker runs, nothing else may touch the manager's state or the scene data it reads:
/// RCGI joins it (JoinFrame) before changing either, and its snapshot stays locked
/// (RCGI.CaptureFrame) until then. Godot calls the worker needs (render thread, materials, textures)
/// go through OnMain / RenderThread and run, in order, when it is joined.
public partial class RCGIManager
{
	private Task _frameTask;
	private Action _readyDispatch; // the joined frame's GPU work, submitted once the last one was drawn
	private ulong _submittedDrawn = ulong.MaxValue;
	private readonly List<Action> _mainActions = [];
	[ThreadStatic] private static bool t_onWorker;

	// This frame's inputs from the scene tree (CaptureInputs, main thread).
	private Vector3? _inCam;
	private Vector3? _inCamFwd; // view direction, and the half-angle (rad) from it to the view's corners
	private float _inCamHalfAngle;
	private bool _inSunOn;
	private Vector3 _inSunDir = Vector3.Up;
	private Color _inSunColor;
	private float[] _inSunSig = new float[7];
	private bool[] _inLightDynamic = [];
	private byte[] _inLightData = [];
	private int _inLightCount;
	private readonly HashSet<Node> _skeletonMeshGone = [];
	private bool _wantPlacementGeometry, _placementGeometryFresh, _placementSdfStale;

	/// Runs `action` on the main thread: now, or when the worker's frame is joined (in call order).
	private void OnMain(Action action)
	{
		if (!t_onWorker)
		{
			action();
			return;
		}
		lock (_mainActions)
			_mainActions.Add(action);
	}

	/// RenderingServer.CallOnRenderThread, from the main thread (see OnMain).
	private void RenderThread(Action action) => OnMain(() => RenderingServer.CallOnRenderThread(Callable.From(action)));

	/// Waits for the worker's frame (if one runs) and runs what it left for the main thread. Called before
	/// anything else touches the manager or the scene data it reads.
	public void JoinFrame()
	{
		if (_frameTask == null)
			return;
		long t0 = Stopwatch.GetTimestamp();
		Task task = _frameTask;
		_frameTask = null;
		try
		{
			task.Wait();
		}
		catch (AggregateException ex)
		{
			GD.PushError($"RC: frame update failed: {ex.InnerException}");
			_readyDispatch = null;
		}
		Action[] actions;
		lock (_mainActions)
		{
			actions = [.. _mainActions];
			_mainActions.Clear();
		}
		foreach (Action a in actions)
			a();
		_mainWaitTicks += Stopwatch.GetTimestamp() - t0;
	}

	private long _mainWaitTicks;

	/// After the last frame's scheduling: some relight for moving objects / lights is still waiting (budget,
	/// MovingUpdateRate). Read on the main thread between frames (RCGI.DynamicLightStep).
	public bool MoverWorkPending { get; private set; }

	private bool AnyMoverWork()
	{
		foreach (Brick b in _bricks)
			if (b.Changed && b.MoverWork)
				return true;
		return false;
	}

	/// Its frame is still running on the worker.
	public bool Busy => _frameTask != null && !_frameTask.IsCompleted;

	public override void _Process(double delta)
	{
		// Not attached: a manager saved in a scene, seen by the editor (GI runs in the preview's own there).
		if (_scene == null || !IsInstanceValid(_scene))
			return;
		// Not waited for: a frame that runs long (scrolling, re-placing) delays the GI by a frame or
		// two instead of stalling the game. Its inputs stay as captured (RCGI keeps its snapshot).
		SubmitLightQueries(); // (whenever the last batch is back: through the geometry the GPU has)
		if (Busy)
		{
			SubmitSound(false); // the sounds don't wait for it: through the geometry the GPU has
			return;
		}
		long t0 = Stopwatch.GetTimestamp();
		_mainWaitTicks = 0;
		JoinFrame();
		if (_setupTask != null && _setupTask.IsCompleted)
		{
			Task task = _setupTask;
			_setupTask = null;
			if (task.Exception != null)
			{
				GD.PushError($"RC: probe layout failed: {task.Exception.InnerException}");
				_layoutOk = false;
			}
			else
				FinishStart();
		}
		bool gi = _enabled && _scene.GiEnabled;
		if (_frozen || !_gpuReady || (!gi && !SoundWanted)) // (sound is traced with the GI off too)
		{
			// Turned off: the work already scheduled still goes (it took queued visibility maps / masks).
			_readyDispatch?.Invoke();
			_readyDispatch = null;
			return;
		}
		// Submit GI work at most once per drawn frame. When nothing is drawn (window minimised or hidden),
		// _Process keeps running but the GPU frame doesn't advance, so the work would pile up on one frame
		// (and overflow its timestamp queries).
		ulong drawn = (ulong)Engine.GetFramesDrawn();
		if (_readyDispatch != null)
		{
			if (drawn == _submittedDrawn)
				return;
			_submittedDrawn = drawn;
			_readyDispatch();
			_readyDispatch = null;
			SubmitSound(true); // through the geometry just submitted
			UpdateBrickDebug();
		}
		SubmitSound(false); // (once a drawn frame: not if the line above did)
		if (drawn == _lastFramesDrawn)
			return;
		_lastFramesDrawn = drawn;
		_gpuFrames++;

		if (gi && TuningSignature() != _appliedTuning)
			ApplyTuning();
		CaptureInputs();
		long ticks = Stopwatch.GetTimestamp() - t0 + _mainWaitTicks;
		CpuMainMs = Mathf.Lerp(CpuMainMs, (float)(ticks * 1000.0 / Stopwatch.Frequency), TimingSmoothing);
		_frameTask = Task.Run(() =>
		{
			t_onWorker = true;
			try
			{
				if (gi)
					FrameWork();
				else
					GeometryWork();
			}
			finally
			{
				t_onWorker = false;
			}
		});
	}

	/// Main thread: everything the frame's work reads from the scene tree.
	private void CaptureInputs()
	{
		_scene.CaptureFrame(); // boxes, meshes, lights, sky: read now, locked until joined
		_inSoundPrims = SoundWanted ? _scene.PackSoundPrims() : null;
		_inSoundPrimsVersion = _scene.SoundVersionNow.Prims;
		Camera3D viewCam = ViewCamera();
		_inCam = viewCam?.GlobalPosition;
		_inCamFwd = null;
		if (viewCam != null && viewCam.Projection == Camera3D.ProjectionType.Perspective)
		{
			_inCamFwd = -viewCam.GlobalBasis.Z.Normalized();
			Vector2 size = viewCam.GetViewport()?.GetVisibleRect().Size ?? new Vector2(16, 9);
			float aspect = size.Y > 0f ? size.X / size.Y : 16f / 9f;
			float tan = Mathf.Tan(Mathf.DegToRad(viewCam.Fov) * 0.5f); // (vertical: KeepHeight)
			_inCamHalfAngle = Mathf.Atan(tan * Mathf.Sqrt(1f + aspect * aspect));
		}
		_inSunOn = _scene.SunOn;
		_inSunDir = _scene.SunDirection;
		_inSunColor = _scene.SunColor;
		_inSunSig = _scene.SunSignature();
		_inLightData = _scene.PackLights(out _inLightCount);
		// Lights whose signature changed: whether they are flagged dynamic (DetectLightChanges).
		float[] sig = _scene.LightSignature;
		IReadOnlyList<Light3D> lights = _scene.LocalLights;
		if (_inLightDynamic.Length != lights.Count)
			_inLightDynamic = new bool[lights.Count];
		bool comparable = _prevLightSig != null && _prevLightSig.Length == sig.Length;
		for (int i = 0; i < lights.Count; i++)
		{
			int o = i * RCGI.LightFloats;
			_inLightDynamic[i] = comparable && !sig.AsSpan(o, RCGI.LightFloats).SequenceEqual(_prevLightSig.AsSpan(o, RCGI.LightFloats))
				&& IsDynamicLight(lights[i]);
		}
		CaptureSkeletonMeshes();
		CopyCameraBoxes(); // for RCGI.ShowCameraVolumes
		if (_wantPlacementGeometry)
		{
			_wantPlacementGeometry = false;
			_scene.RefreshPlacementGeometry(buildSdf: false); // node transforms; its distance field on the re-place task
			_placementGeometryFresh = true;
			_placementSdfStale = true;
		}
	}

	/// Skeleton meshes' bounds this frame (per skeleton), and which zones' skeletons are gone, for
	/// UpdateSkeletonMeshZones. Read from the nodes, not from the traced geometry: with
	/// SkeletonMeshesAffectGi off skeleton meshes aren't traced, but they still need probes around them.
	/// A skinned mesh's AABB is its rest pose, which the margin covers.
	private void CaptureSkeletonMeshes()
	{
		_skeletonMeshNow.Clear();
		_skeletonMeshNodes.Clear();
		_skeletonMeshGone.Clear();
		float margin = Mathf.Max(_scene.SkeletonMeshProbeMargin, 0f);
		if (margin > 0f)
		{
			IReadOnlyList<RCGI.MeshSource> meshes = _scene.Meshes;
			// Which mesh slots are skeleton meshes: rescanned when the list changes and once a second (respawns
			// reuse slots), not every frame - a level can have thousands of static meshes.
			if (meshes.Count != _skeletonMeshScanCount || _frame % 60 == 0)
			{
				_skeletonMeshScanCount = meshes.Count;
				_skeletonMeshSlots.Clear();
				for (int i = 0; i < meshes.Count; i++)
					if (meshes[i].Skeleton != null)
						_skeletonMeshSlots.Add(i);
			}
			foreach (int i in _skeletonMeshSlots)
			{
				if (i >= meshes.Count)
					continue;
				RCGI.MeshSource ms = meshes[i];
				if (ms.Skeleton == null || !ms.Alive || !IsInstanceValid(ms.Node) || !IsInstanceValid(ms.Skeleton)
					|| !_skeletonMeshNodes.Add(ms.Node) || !ms.Node.IsVisibleInTree())
					continue;
				Aabb b = ms.Node.GlobalTransform * ms.Node.GetAabb();
				_skeletonMeshNow[ms.Skeleton] = _skeletonMeshNow.TryGetValue(ms.Skeleton, out Aabb cb) ? cb.Merge(b) : b;
			}
		}
		foreach (Node key in _skeletonMeshZones.Keys)
			if (!IsInstanceValid(key) || !key.IsInsideTree())
				_skeletonMeshGone.Add(key);
	}

	/// The traced scene's data that changed since its last upload (empty: unchanged).
	private sealed class GeometryUpload
	{
		public byte[] Params;
		public byte[] Boxes = [], Instances = [], HitPages = [], Emitters = [], TransparentBvh = [], TransparentBvhPrims = [];
		public byte[] Bvh = [], BvhPrims = [], Terrains = [], TerrainHeights = [], Blas = [], Triangles = [], Lights = [];
		public int BlasVersion, BlasKept, TrianglesKept; // (RCGI.BlasNodesKept)
		public TextureAtlasUpload Atlas;
		public RCGI.DeformStaticData DeformStatic;
		public RCGI.DeformFrameData DeformFrame;
	}

	private GeometryUpload PackGeometry()
	{
		var g = new GeometryUpload();
		// Lights: repacked by the scene only when one changed (CaptureInputs).
		if (!ReferenceEquals(_inLightData, _sentLights))
			g.Lights = _sentLights = _inLightData;
		// Boxes, mesh instances + top-level BVH only when they changed since our last upload.
		if (_scene.GeometryVersion != _uploadedGeometryVersion)
		{
			_uploadedGeometryVersion = _scene.GeometryVersion;
			g.Boxes = _scene.BoxData;
			g.Instances = _scene.InstanceData;
			g.HitPages = _scene.HitPageData;
			g.Emitters = _scene.EmitterData;
			g.TransparentBvh = _scene.TransparentBvhNodes;
			g.TransparentBvhPrims = _scene.TransparentBvhPrims;
			g.Bvh = _scene.BvhNodes;
			g.BvhPrims = _scene.BvhPrims;
		}
		if (_scene.TerrainVersion != _uploadedTerrainVersion)
		{
			_uploadedTerrainVersion = _scene.TerrainVersion;
			g.Terrains = _scene.TerrainInfo;
		}
		if (_scene.TerrainHeightsVersion != _uploadedTerrainHeightsVersion)
		{
			_uploadedTerrainHeightsVersion = _scene.TerrainHeightsVersion;
			g.TerrainHeights = _scene.TerrainHeights;
		}
		if (_scene.BlasVersion != _uploadedBlasVersion)
		{
			_uploadedBlasVersion = _scene.BlasVersion;
			g.Blas = _scene.BlasNodeData;
			g.Triangles = _scene.TriangleData;
			g.BlasVersion = _uploadedBlasVersion;
			g.BlasKept = _scene.BlasNodesKept;
			g.TrianglesKept = _scene.TrianglesKept;
		}
		// Deformed skeleton meshes (reflections): their vertices etc. when they changed, this frame's bones always.
		if (_scene.DeformStaticVersion != _uploadedDeformVersion)
		{
			_uploadedDeformVersion = _scene.DeformStaticVersion;
			g.DeformStatic = _scene.DeformStatic;
		}
		g.DeformFrame = _scene.DeformFrame;
		if (_scene.TextureAtlasVersion != _uploadedAtlasVersion)
		{
			_uploadedAtlasVersion = _scene.TextureAtlasVersion;
			g.Atlas = new TextureAtlasUpload(_scene.TextureAtlasLayers, _scene.TextureAtlasSize, _scene.TextureAtlasMips);
		}
		g.Params = PackParams(_inLightCount);
		_packedSoundVersion = _scene.SoundVersionNow; // (worker: what was just packed, for the sound)
		return g;
	}

	/// Worker thread, in place of FrameWork while the GI is off and only sound is traced: the scene as it is
	/// now. The GI's own change detection catches up when it is switched back on.
	private void GeometryWork()
	{
		GeometryUpload g = PackGeometry();
		_readyDispatch = () => RenderingServer.CallOnRenderThread(Callable.From(() => UploadGeometry(g)));
	}

	/// Worker thread: change detection, scheduling, packing. Leaves the GPU work in _readyDispatch.
	private void FrameWork()
	{
		long cpuStart = Stopwatch.GetTimestamp();
		if (_seenTerrainCount >= 0 && _scene.TerrainCount != _seenTerrainCount)
		{
			// A terrain came or went (rare: terrains are static ground): everything may see it.
			MarkAllChanged(ModeFull);
			for (int gp = 0; gp < ProbeCount0; gp++)
				if (_probeData[gp * 4 + 3] > 0.5f)
					EnqueueVisibility(gp);
		}
		_seenTerrainCount = _scene.TerrainCount;
		if (_scene.HitIdEpoch != _seenHitIdEpoch)
		{
			// The scene handed out mesh hit ids again: every cached hit may name another triangle.
			_seenHitIdEpoch = _scene.HitIdEpoch;
			MarkAllChanged(ModeFull);
		}
		ApplyLayoutRequests(); // streaming: volumes added / removed in place (RCGIManager.Regions)
		ScrollRegions();
		DetectGeometryChanges();
		DetectLightChanges();
		DetectSettingChanges();
		ReadBrickChanges();
		UpdatePendingProbes(); // before the visibility batch: a map traced this frame is in use next frame
		UpdateFading();
		int[] visBatch = TakeVisibilityBatch();
		int[] maskList = TakeMaskBatch(out int[] maskOffsets, out int[] maskCounts);
		long tDetect = Stopwatch.GetTimestamp();
		_frame++;
		byte[] workList = BuildWorkList(out int workLength, out int[] traceOffsets, out int[] traceCounts, out int[] mergeOffsets, out int[] mergeCounts,
			out int[][] blurOffsets, out int[][] blurCounts);
		long tSchedule = Stopwatch.GetTimestamp();
		MoverWorkPending = AnyMoverWork();
		GeometryUpload geometry = PackGeometry();
		double toMs = 1000.0 / Stopwatch.Frequency;
		long tEnd = Stopwatch.GetTimestamp();
		CpuDetectMs = Mathf.Lerp(CpuDetectMs, (float)((tDetect - cpuStart) * toMs), TimingSmoothing);
		CpuScheduleMs = Mathf.Lerp(CpuScheduleMs, (float)((tSchedule - tDetect) * toMs), TimingSmoothing);
		CpuPackMs = Mathf.Lerp(CpuPackMs, (float)((tEnd - tSchedule) * toMs), TimingSmoothing);
		CpuMs = Mathf.Lerp(CpuMs, (float)((tEnd - cpuStart) * toMs), TimingSmoothing);
		ulong frame = _frame;
		bool blurOn = _scene.Blur > 0f;
		_readyDispatch = () => RenderingServer.CallOnRenderThread(Callable.From(() => Dispatch(frame, geometry, visBatch,
			maskList, maskOffsets, maskCounts, workList, workLength, traceOffsets, traceCounts, mergeOffsets, mergeCounts, blurOffsets, blurCounts, blurOn)));
	}
}
