#if TOOLS
using Godot;

/// Registers the RCGIVolume gizmo (Project Settings > Plugins > "Radiance Cascades GI") and the
/// "RC volumes" toggle in the 3D viewport toolbar (click volume faces to select them, or not).
[Tool]
public partial class RCGIPlugin : EditorPlugin
{
	private RCGIVolumeGizmoPlugin _gizmo;
	private Button _pickToggle;

	public override void _EnterTree()
	{
		_gizmo = new RCGIVolumeGizmoPlugin { UndoRedo = GetUndoRedo() };
		AddNode3DGizmoPlugin(_gizmo);
		_pickToggle = new Button
		{
			Text = "RC volumes",
			ToggleMode = true,
			ButtonPressed = RCGIVolumeGizmoPlugin.FacesPickable,
			Flat = true,
			TooltipText = "Click a Radiance Cascades volume's box to select it.\nTurn off when volumes are in the way of " +
				"clicking level geometry (their outlines and dots still work).",
		};
		_pickToggle.Connect(BaseButton.SignalName.Toggled, new Callable(this, MethodName.OnPickToggled));
		AddControlToContainer(CustomControlContainer.SpatialEditorMenu, _pickToggle);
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
		if (_gizmo != null)
			RemoveNode3DGizmoPlugin(_gizmo);
		_gizmo = null;
	}

	private void OnSceneChanged(Node sceneRoot) => RefreshVolumes();

	private void OnPickToggled(bool on)
	{
		RCGIVolumeGizmoPlugin.FacesPickable = on;
		RefreshVolumes();
	}

	private void OnSelectionChanged() => UpdateVolumes(quiet: true);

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
				r.UpdateGizmos();
				count++;
			}
			foreach (Node n in root.FindChildren("*", "", true, false))
			{
				if (n is RCGIVolume v)
				{
					v.UpdateGizmos();
					count++;
				}
			}
		}
		if (!quiet)
			GD.Print($"Radiance Cascades GI: volume gizmos active, {count} RCGIVolume(s) in the open scene.");
	}
}
#endif
