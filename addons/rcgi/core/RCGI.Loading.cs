using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

/// Spread-out loading (LoadBudget): instead of doing everything in _Ready, the scene is collected a few
/// milliseconds a frame - meshes and materials, their BVHs, the traced textures - and then the probes are
/// laid out on background threads. Until LoadingScene is null again there is no GI: keep something over the picture.
public partial class RCGI
{
	/// The RCGI that is still loading (LoadBudget), null when none is.
	public static RCGI LoadingScene { get; private set; }

	/// How far it is, 0..1.
	public float LoadProgress { get; private set; }

	private IEnumerator<bool> _loadSteps;
	private ProcessModeEnum _modeBeforeLoading;
	private long _loadStart, _loadWorkTicks, _loadLongestTicks;

	private static long Ticks(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

	/// When this frame's share of work is used up (a Stopwatch time); never with a budget of 0.
	private static long Until(float budgetMs) => budgetMs > 0f ? Stopwatch.GetTimestamp() + Ticks(budgetMs) : long.MaxValue;

	private void BeginLoading()
	{
		LoadingScene = this;
		LoadProgress = 0f;
		_loadStart = Stopwatch.GetTimestamp();
		// goes on while the game is paused for it
		_modeBeforeLoading = ProcessMode;
		ProcessMode = ProcessModeEnum.Always;
		_loadSteps = LoadSteps();
	}

	private void EndLoading()
	{
		if (_loadSteps == null)
			return;
		_loadSteps = null;
		LoadProgress = 1f;
		ProcessMode = _modeBeforeLoading;
		if (LoadingScene == this)
			LoadingScene = null;
	}

	/// One frame's share of the loading.
	private void LoadSome()
	{
		long start = Stopwatch.GetTimestamp(), until = Until(LoadBudget);
		bool more;
		do
			more = _loadSteps.MoveNext();
		while (more && _loadSteps.Current && Stopwatch.GetTimestamp() < until);
		long took = Stopwatch.GetTimestamp() - start;
		_loadWorkTicks += took;
		_loadLongestTicks = Math.Max(_loadLongestTicks, took);
		if (more)
			return;
		EndLoading();
		double ms = 1000.0 / Stopwatch.Frequency;
		RCGILog.Info($"GI: loaded in {(Stopwatch.GetTimestamp() - _loadStart) * ms:0} ms, {_loadWorkTicks * ms:0} ms of it on the main thread, " +
			$"at most {_loadLongestTicks * ms:0} ms in a frame");
	}

	/// The loading in small steps. Yields true when the next step may follow at once, false to wait for the next frame.
	private IEnumerator<bool> LoadSteps()
	{
		foreach ((MeshInstance3D mi, bool grouped) in MeshesToTrace())
			_loadMeshes.Add((mi, grouped));
		yield return true;
		for (int i = 0; i < _loadMeshes.Count; i++)
		{
			(MeshInstance3D mi, bool grouped) = _loadMeshes[i];
			// (it may have left while the others were loading)
			if (!IsInstanceValid(mi) || !mi.IsInsideTree() || !(grouped || ShouldTrack(mi)))
				continue;
			_initialCollect = true;
			Register(mi);
			_initialCollect = false;
			LoadProgress = 0.5f * (i + 1) / _loadMeshes.Count;
			yield return true;
		}
		_loadMeshes.Clear();
		foreach (GeometryInstance3D g in LitOnlyToTrack())
		{
			if (IsInstanceValid(g) && g.IsInsideTree())
				RegisterLitOnly(g);
			yield return true;
		}
		// In the order they were started: the meshes' slots, and so the cached probe placement, stay the same every time.
		while (_blasJobs.Count > 0)
		{
			bool done = _blasJobs[0].Job.IsCompleted;
			if (done)
				FinishBlasJob(0);
			yield return done;
		}
		LoadProgress = 0.55f;
		while (!UpdateTracedTextures(0))
		{
			LoadProgress = Mathf.Min(LoadProgress + 0.001f, 0.75f);
			yield return true;
		}
		LoadProgress = 0.75f;
		yield return true;
		Task copy = Task.Run(SyncSdfMeshData); // (100 MB in a big level)
		while (!copy.IsCompleted)
			yield return false;
		RefreshPlacementGeometry(buildSdf: false);
		yield return true;
		Task sdf = Task.Run(BuildPlacementSdf);
		while (!sdf.IsCompleted)
			yield return false;
		if (sdf.Exception != null)
			GD.PushError($"GI: no distance field for probe placement: {sdf.Exception.InnerException}");
		LoadProgress = 0.8f;
		StartGi();
		while (IsInstanceValid(Rc) && !Rc.Started && !Rc.Failed)
		{
			LoadProgress = Mathf.Min(LoadProgress + 0.002f, 0.99f);
			yield return false;
		}
	}

	// ---------------------------------------------------------------- while the game runs (AddBudget)

	private readonly Queue<Texture2D> _texWaiting = []; // of the meshes that came lately
	private double _gatherTime;
	/// Meshes that keep coming don't hold up the ones before them for longer than this, seconds.
	private const double GatherMost = 1.0;

	/// Whether meshes added lately are still being read, or their BVHs built: they join the traced scene together, as every
	/// change of it has the whole scene repacked. Reads some of their textures meanwhile.
	private bool Gathering(double delta)
	{
		if (AddBudget <= 0f)
			return false;
		long until = Until(AddBudget);
		while (_texWaiting.Count > 0 && Stopwatch.GetTimestamp() < until)
		{
			Texture2D tex = _texWaiting.Dequeue();
			if (_texMode != TracedTextureMode.Average && IsInstanceValid(tex))
				TextureLayer(tex, ref _texAdded);
		}
		bool waits = _pendingAdd.Count > 0 || _texWaiting.Count > 0;
		foreach (BlasJob j in _blasJobs)
			waits |= !j.Job.IsCompleted;
		_gatherTime = waits ? _gatherTime + delta : 0.0;
		if (waits && _gatherTime < GatherMost)
			return true;
		_gatherTime = 0.0;
		return false;
	}

	private readonly List<(MeshInstance3D, bool)> _loadMeshes = [];

	/// Every mesh present, in the order they are registered. Grouped: through the "rcgi" group, traced whatever its layers.
	private IEnumerable<(MeshInstance3D, bool Grouped)> MeshesToTrace()
	{
		if (_level != null)
			foreach (Node n in _level.FindChildren("*", "MeshInstance3D", true, false))
				yield return ((MeshInstance3D)n, false);
		foreach (Node shared in SharedNodes())
		{
			if (shared is MeshInstance3D sharedMesh)
				yield return (sharedMesh, false);
			foreach (Node n in shared.FindChildren("*", "MeshInstance3D", true, false))
				yield return ((MeshInstance3D)n, false);
		}
		foreach (Node root in GetTree().GetNodesInGroup(RCGISN.rcgi))
		{
			if (root is MeshInstance3D rootMesh)
				yield return (rootMesh, true);
			foreach (Node n in root.FindChildren("*", "MeshInstance3D", true, false))
				yield return ((MeshInstance3D)n, true);
		}
	}

	private List<GeometryInstance3D> LitOnlyToTrack()
	{
		var found = new List<GeometryInstance3D>();
		var roots = new List<Node> { _level };
		roots.AddRange(SharedNodes());
		roots.AddRange(GetTree().GetNodesInGroup(RCGISN.rcgi));
		foreach (Node root in roots)
		{
			if (root == null)
				continue;
			if (IsLitOnlyKind(root) && ShouldTrack((Node3D)root))
				found.Add((GeometryInstance3D)root);
			foreach (Node n in root.FindChildren("*", "GeometryInstance3D", true, false))
				if (IsLitOnlyKind(n) && ShouldTrack((Node3D)n))
					found.Add((GeometryInstance3D)n);
		}
		return found;
	}
}
