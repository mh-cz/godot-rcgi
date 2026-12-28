#if TOOLS
using Godot;

/// Registers the export plugin that puts the compute shader sources into exports (RCGIExportPlugin: required
/// for GI in an exported game), the RCGIVolume gizmo (Project Settings > Plugins > "Radiance Cascades GI") and two toggles in
/// the 3D viewport toolbar: "Show RCGI Volumes" (click volume faces to select them, or not) and "RCGI preview"
/// (run the GI in the editor viewport; see RCGI's editor preview). Left of them a button, "Generate RCGI volumes".
[Tool]
public partial class RCGIPlugin : EditorPlugin
{
	private RCGIVolumeGizmoPlugin _gizmo;
	private RCGIExportPlugin _export;
	private RCGISliderInspector _sliders;
	private Button _pickToggle, _previewToggle, _generate;

	public override void _EnterTree()
	{
		_gizmo = new RCGIVolumeGizmoPlugin { UndoRedo = GetUndoRedo() };
		AddNode3DGizmoPlugin(_gizmo);
		_export = new RCGIExportPlugin();
		AddExportPlugin(_export); // the compute shader sources, which exports would leave out
		_sliders = new RCGISliderInspector();
		AddInspectorPlugin(_sliders); // whole-number settings as sliders
		_generate = new Button
		{
			Text = "Generate RCGI volumes",
			Flat = true,
			TooltipText = "Make one RCGIVolume per room of the open level (each child of it with geometry), under its\n" +
				"RCGIVolumes node (made if there is none). Replaces the volumes there; Ctrl+Z brings them back.\n" +
				"The level needs no RCGI node.",
		};
		_generate.Connect(BaseButton.SignalName.Pressed, new Callable(this, MethodName.OnGenerate));
		AddControlToContainer(CustomControlContainer.SpatialEditorMenu, _generate);
		_pickToggle = new Button
		{
			Text = "Show RCGI Volumes",
			ToggleMode = true,
			ButtonPressed = RCGIVolume.EditorShowVolumes,
			Flat = true,
			TooltipText = "Show Radiance Cascades volumes in the 3D view (outlines, probe dots) and select them by\n" +
				"clicking their box. Off: only the selected volume is shown - select others in the scene tree.",
		};
		_pickToggle.Connect(BaseButton.SignalName.Toggled, new Callable(this, MethodName.OnPickToggled));
		AddControlToContainer(CustomControlContainer.SpatialEditorMenu, _pickToggle);
		_previewToggle = new Button
		{
			Text = "RCGI preview",
			ToggleMode = true,
			ButtonPressed = RCGI.EditorPreviewEnabled,
			Flat = true,
			TooltipText = "Run the Radiance Cascades GI in the editor viewport (live: lights, objects, volumes).\n" +
				"Nothing is saved into the scene. While on, the editor redraws continuously.",
		};
		_previewToggle.Connect(BaseButton.SignalName.Toggled, new Callable(this, MethodName.OnPreviewToggled));
		AddControlToContainer(CustomControlContainer.SpatialEditorMenu, _previewToggle);
		// Before the editor reloads C# (after every build), stop previews and free their GPU resources:
		// nothing of the old assembly may stay referenced. Static method, so no plugin instance is held.
		System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(RCGI).Assembly)!.Unloading += OnAssemblyUnloading;
		_testDir = OS.GetEnvironment("RCGI_EDITOR_TEST");
		SetProcess(true); // pauses the continuous redraw while the game runs (UpdateRedraw)
		if (OS.GetEnvironment("RCGI_EDITOR_PREVIEW") == "1") // tests: start with the preview on
			_previewToggle.ButtonPressed = true;
		else if (RCGI.EditorPreviewEnabled)
			OnPreviewToggled(true); // still on from before a reload: keep the editor redrawing
		// Selecting a volume shows its tinted faces: redraw volumes when the selection changes.
		Callable onSelection = new(this, MethodName.OnSelectionChanged);
		EditorSelection selection = EditorInterface.Singleton.GetSelection();
		if (!selection.IsConnected(EditorSelection.SignalName.SelectionChanged, onSelection))
			selection.Connect(EditorSelection.SignalName.SelectionChanged, onSelection);
		// Nodes already in the open scene only get gizmos from a newly added plugin when they ask for
		// one, so ask on their behalf (deferred: the edited scene may not be set up yet).
		Callable.From(RefreshVolumes).CallDeferred();
		// By method name, not a C# delegate: a delegate connection points into the old assembly after a C#
		// rebuild reloads it, and disconnecting / calling it then crashes the editor.
		Callable onSceneChanged = new(this, MethodName.OnSceneChanged);
		if (!IsConnected(SignalName.SceneChanged, onSceneChanged))
			Connect(SignalName.SceneChanged, onSceneChanged);
	}

	public override void _ExitTree()
	{
		Callable onSceneChanged = new(this, MethodName.OnSceneChanged);
		if (IsConnected(SignalName.SceneChanged, onSceneChanged))
			Disconnect(SignalName.SceneChanged, onSceneChanged);
		Callable onSelection = new(this, MethodName.OnSelectionChanged);
		EditorSelection selection = EditorInterface.Singleton.GetSelection();
		if (selection.IsConnected(EditorSelection.SignalName.SelectionChanged, onSelection))
			selection.Disconnect(EditorSelection.SignalName.SelectionChanged, onSelection);
		if (_pickToggle != null)
		{
			RemoveControlFromContainer(CustomControlContainer.SpatialEditorMenu, _pickToggle);
			_pickToggle.QueueFree();
			_pickToggle = null;
		}
		if (_previewToggle != null)
		{
			RemoveControlFromContainer(CustomControlContainer.SpatialEditorMenu, _previewToggle);
			_previewToggle.QueueFree();
			_previewToggle = null;
		}
		if (_generate != null)
		{
			RemoveControlFromContainer(CustomControlContainer.SpatialEditorMenu, _generate);
			_generate.QueueFree();
			_generate = null;
		}
		System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(RCGI).Assembly)!.Unloading -= OnAssemblyUnloading;
		OnPreviewToggled(false); // plugin disabled: previews stop (RCGI sees the flag)
		if (_gizmo != null)
			RemoveNode3DGizmoPlugin(_gizmo);
		_gizmo = null;
		if (_export != null)
			RemoveExportPlugin(_export);
		_export = null;
		if (_sliders != null)
			RemoveInspectorPlugin(_sliders);
		_sliders = null;
	}

	private void OnSceneChanged(Node sceneRoot) => RefreshVolumes();

	/// "Generate RCGI volumes": for the open level, with the settings of its RCGI (the hidden one of an RCGIRooms autoload too), or
	/// an RCGI's defaults if it has none.
	private void OnGenerate()
	{
		Node root = EditorInterface.Singleton.GetEditedSceneRoot();
		if (root == null)
			return;
		RCGI rcgi = root.GetNodeOrNull(RCGIRooms.EditorNode) as RCGI;
		if (rcgi == null)
			foreach (Node n in root.FindChildren("*", "Node", true, false))
				if (n is RCGI r)
				{
					rcgi = r;
					break;
				}
		RCGI made = rcgi == null ? new RCGI() : null;
		string done = (rcgi ?? made).GenerateVolumes(root);
		made?.Free();
		EditorInterface.Singleton.GetEditorToaster().PushToast(done ?? "GI: no static geometry in this scene to make volumes for.",
			done != null ? EditorToaster.Severity.Info : EditorToaster.Severity.Warning);
	}

	/// "Show RCGI Volumes": draw volumes (and take clicks on them), or only the selected one.
	private void OnPickToggled(bool on)
	{
		RCGIVolume.EditorShowVolumes = on;
		RefreshVolumes();
	}

	private void OnSelectionChanged() => UpdateVolumes(quiet: true);

	/// The editor normally redraws only on input, which would freeze the RCGI as it converges; while the
	/// preview runs it redraws continuously (like Editor Settings > Update Continuously).
	private void OnPreviewToggled(bool on)
	{
		bool was = RCGI.EditorPreviewEnabled;
		RCGI.EditorPreviewEnabled = on;
		UpdateRedraw();
		if (on != was)
			RCGILog.Info($"Radiance Cascades GI: editor preview {(on ? "on" : "off")}.");
	}

	/// Continuous redraw while the preview runs; not while the game runs (RCGI.GameRunning: the preview
	/// pauses then, and resumes when the game ends).
	private static void UpdateRedraw()
	{
		bool on = RCGI.EditorPreviewEnabled && !RCGI.GameRunning;
		if (on && !Engine.GetMainLoop().HasMeta(RCGISN.rcgi_low_processor))
		{
			Engine.GetMainLoop().SetMeta(RCGISN.rcgi_low_processor, OS.LowProcessorUsageMode);
			OS.LowProcessorUsageMode = false;
		}
		else if (!on && Engine.GetMainLoop().HasMeta(RCGISN.rcgi_low_processor))
		{
			OS.LowProcessorUsageMode = Engine.GetMainLoop().GetMeta(RCGISN.rcgi_low_processor).AsBool();
			Engine.GetMainLoop().RemoveMeta(RCGISN.rcgi_low_processor);
		}
	}

	// ---------------------------------------------------------------- the RCGI of an RCGIRooms autoload

	private ulong _roomId, _roomCheckAt;
	private ulong _roomsSavedAt;

	/// With an RCGIRooms autoload the open room has no RCGI in it. It gets a hidden one with the settings it has in the
	/// game (no owner: never saved, internal: not in the scene dock), so that shadows and the preview are as in the game.
	/// Made again when the autoload's scene is saved.
	private void UpdateRoom()
	{
		if (Time.GetTicksMsec() < _roomCheckAt)
			return;
		_roomCheckAt = Time.GetTicksMsec() + 500;
		string scene = RCGIRooms.AutoloadScene();
		Node root = EditorInterface.Singleton.GetEditedSceneRoot();
		if (root == null || scene.Length == 0 || !FileAccess.FileExists(scene))
			return;
		ulong saved = FileAccess.GetModifiedTime(scene);
		if (root.GetInstanceId() == _roomId && saved == _roomsSavedAt)
			return;
		_roomId = root.GetInstanceId();
		_roomsSavedAt = saved;
		if (root.GetNodeOrNull(RCGIRooms.EditorNode) is Node old)
		{
			root.RemoveChild(old); // (its preview stops)
			old.QueueFree();
		}
		if (root is RCGIRooms || root is RCGI)
			return;
		foreach (Node child in root.FindChildren("*", "Node", true, false))
			if (child is RCGI)
				return; // one of its own
		if (RCGIRooms.MakeForEditor(scene, root) is not RCGI rcgi)
			return;
		rcgi.Name = RCGIRooms.EditorNode;
		root.AddChild(rcgi, false, InternalMode.Back);
		RCGILog.Info($"Radiance Cascades GI: {RCGIRooms.RoomName(root)}: settings from {scene}.");
	}

	// ---------------------------------------------------------------- scripted test (RCGI_EDITOR_TEST=dir)

	private bool _pausedForGame;
	private string _testDir;
	private double _testTime;
	private int _testStep;

	/// Pauses the preview's redraw while the game runs. Only with RCGI_EDITOR_TEST set: resizes a volume (preview restart), saves the 3D viewport with the
	/// preview on, switches it off, saves again (materials restored), quits.
	public override void _Process(double delta)
	{
		bool paused = RCGI.EditorPreviewEnabled && RCGI.GameRunning;
		if (paused != _pausedForGame)
		{
			_pausedForGame = paused;
			if (_previewToggle != null)
				_previewToggle.Text = paused ? "RCGI preview (paused: game running)" : "RCGI preview";
			RCGILog.Info($"Radiance Cascades GI: editor preview {(paused ? "paused while the game runs" : "resumed")}.");
		}
		UpdateRedraw();
		UpdateRoom();
		if (string.IsNullOrEmpty(_testDir))
			return;
		_testTime += delta;
		void Shot(string name)
		{
			Image img = EditorInterface.Singleton.GetEditorViewport3D(0).GetTexture().GetImage();
			img.SavePng($"{_testDir}/{name}.png");
			RCGILog.Info($"RCGI test: saved {name}");
		}
		if (_testStep == 0 && _testTime > 15)
		{
			_testStep++;
			if (OS.GetEnvironment("RCGI_EDITOR_TEST_NORESIZE") == "1")
				return;
			Node root = EditorInterface.Singleton.GetEditedSceneRoot();
			foreach (Node n in root?.FindChildren("*", "", true, false) ?? [])
				if (n is RCGIVolume v)
				{
					v.Size += new Vector3(0.5f, 0, 0);
					RCGILog.Info($"RCGI test: resized {v.Name}");
					break;
				}
		}
		else if (_testStep == 1 && _testTime > 30)
		{
			_testStep++;
			Shot("preview_on");
			_previewToggle.ButtonPressed = false;
		}
		else if (_testStep == 2 && _testTime > 34)
		{
			_testStep++;
			Shot("preview_off");
		}
		else if (_testStep == 3 && _testTime > 36)
		{
			_testStep++;
			RCGILog.Info("RCGI test: quitting");
			GetTree().Quit();
		}
	}

	private static void OnAssemblyUnloading(System.Runtime.Loader.AssemblyLoadContext context) => RCGI.StopAllPreviews();

	private void RefreshVolumes() => UpdateVolumes(quiet: false);

	/// Redraws every RCGIVolume's gizmo in the open scene.
	private void UpdateVolumes(bool quiet)
	{
		Node root = EditorInterface.Singleton.GetEditedSceneRoot();
		int count = 0;
		if (root != null)
		{
			if (root is RCGIVolume r)
			{
				r.RefreshEditorView();
				count++;
			}
			foreach (Node n in root.FindChildren("*", "", true, false))
			{
				if (n is RCGIVolume v)
				{
					v.RefreshEditorView(); // outline, dots and gizmo follow the toggle and the selection
					count++;
				}
			}
		}
		if (!quiet)
			RCGILog.Info($"Radiance Cascades GI: volume gizmos active, {count} RCGIVolume(s) in the open scene.");
	}
}
#endif
