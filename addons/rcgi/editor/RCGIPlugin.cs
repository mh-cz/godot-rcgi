#if TOOLS
using Godot;

/// Registers the RCGIVolume gizmo (Project Settings > Plugins > "RC Tools").
[Tool]
public partial class RCGIPlugin : EditorPlugin
{
	private RCGIVolumeGizmoPlugin _gizmo;

	public override void _EnterTree()
	{
		_gizmo = new RCGIVolumeGizmoPlugin { UndoRedo = GetUndoRedo() };
		AddNode3DGizmoPlugin(_gizmo);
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
		if (_gizmo != null)
			RemoveNode3DGizmoPlugin(_gizmo);
		_gizmo = null;
	}

	private void OnSceneChanged(Node sceneRoot) => RefreshVolumes();

	private void RefreshVolumes()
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
		GD.Print($"RC Tools: gizmo active, {count} RCGIVolume region(s) in the open scene.");
	}
}
#endif
