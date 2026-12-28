using Godot;

/// One RCGI for the whole game, as an autoload: a scene with this node on top, the RCGI under it, and the list of rooms it
/// runs in. When a room (a scene directly under the tree's root, or under a main scene there) is ready the RCGI starts for it,
/// when the room leaves it is gone, before the room's own nodes are. A room that isn't listed, or not On, has none.
///
/// The RCGI under this node only holds the settings: each room gets a new one made from it, so nothing of
/// the last room is left in it. There is never more than one.
[Tool]
[GlobalClass]
public partial class RCGIRooms : Node
{
	[Export] public Godot.Collections.Array<RCGIRoom> Rooms = [];

	/// The RCGI of the room that is on, null in a room without.
	public RCGI Current { get; private set; }

	private RCGI _settings;

	/// The name a room is listed by: its scene's file name.
	public static string RoomName(Node room) => room.SceneFilePath.GetFile().GetBaseName();

	public override void _EnterTree()
	{
		if (Engine.IsEditorHint())
			return;
		TakeSettings();
		GetTree().Root.ChildEnteredTree += OnRoomEntered;
	}

	public override void _ExitTree()
	{
		if (Engine.IsEditorHint())
			return;
		GetTree().Root.ChildEnteredTree -= OnRoomEntered;
		Stop();
		_settings?.Free();
		_settings = null;
	}

	/// The RCGI under this node leaves the tree before it starts.
	private void TakeSettings()
	{
		foreach (Node child in GetChildren())
			if (child is RCGI rcgi)
			{
				RemoveChild(rcgi);
				_settings = rcgi;
				return;
			}
		GD.PushError("GI: RCGIRooms needs an RCGI under it, with the settings.");
	}

	private void OnRoomEntered(Node node)
	{
		if (node.SceneFilePath.Length == 0)
			return;
		if (Listed(RoomName(node)) is not { On: true })
		{
			// Not a room, but it may be a main scene with rooms in it, now or later. (Its children enter after this.)
			Callable entered = new(this, MethodName.OnRoomEntered);
			if (node.GetParent() == GetTree().Root && Listed(RoomName(node)) == null && !node.IsConnected(Node.SignalName.ChildEnteredTree, entered))
				node.Connect(Node.SignalName.ChildEnteredTree, entered);
			return;
		}
		if (node.IsNodeReady())
			Start(node);
		else // (once everything in it is in place)
			node.Connect(Node.SignalName.Ready, Callable.From(() => Start(node)), (uint)ConnectFlags.OneShot);
	}

	/// Whether a node is one of the listed rooms, on or off.
	public bool IsRoom(Node node) => node.SceneFilePath.Length > 0 && Listed(RoomName(node)) != null;

	private RCGIRoom Listed(string name)
	{
		foreach (RCGIRoom room in Rooms)
			if (room != null && room.Room == name)
				return room;
		return null;
	}

	private void Start(Node room)
	{
		if (RCGI.Running is RCGI other && other != Current)
		{
			GD.PushWarning($"GI: {RoomName(room)} has an RCGI of its own ({other.GetPath()}): that one is used. Remove it from the scene to use the settings in RCGIRooms.");
			return;
		}
		// The last child leaves the tree first: the RCGI goes while the room is still whole.
		var last = new Node { Name = "RCGIRoomLeaves" };
		last.TreeExiting += () => Leaves(room);
		// Next to the one that is on, in the same main scene: one RCGI for both, so that the light doesn't go out.
		if (Current != null && IsInstanceValid(Current.Room) && Current.Room != room && room.GetParent() != GetTree().Root && Current.Room.GetParent() == room.GetParent())
		{
			room.AddChild(last, false, InternalMode.Back);
			Current.Join(room);
			return;
		}
		Stop();
		if ((Current = Make(room)) == null)
		{
			last.Free();
			return;
		}
		room.AddChild(last, false, InternalMode.Back);
		AddChild(Current);
	}

	/// Takes a room out of the GI before it leaves the tree, for a game that frees its nodes a few at a time: done here in one
	/// go they cost the GI nothing more. (A room that just leaves the tree needs no call.)
	public void Leaves(Node room)
	{
		if (Current != null && Current.Covers(room) && !Current.Leave(room))
			Stop();
	}

	private void Stop()
	{
		RCGI old = Current;
		Current = null;
		if (old == null || !IsInstanceValid(old))
			return;
		RemoveChild(old);
		old.QueueFree();
	}

	/// A new RCGI with the settings of this room, not in the tree yet; null when it has none.
	private RCGI Make(Node room)
	{
		if (_settings == null || Listed(RoomName(room)) is not { On: true } listed)
			return null;
		var rcgi = (RCGI)_settings.Duplicate();
		rcgi.Name = "RCGI";
		rcgi.Room = room;
		foreach ((string name, Variant value) in listed.Settings)
			if (rcgi.Get(name).VariantType == Variant.Type.Nil)
				GD.PushWarning($"GI: RCGIRooms: {listed.Room}: RCGI has no setting \"{name}\".");
			else
				rcgi.Set(name, value);
		return rcgi;
	}

#if TOOLS
	/// The name of the hidden RCGI the editor gives the open room (RCGIPlugin).
	public const string EditorNode = "RCGIOfThisRoom";

	/// The scene of the project's RCGIRooms autoload, empty when it has none.
	public static string AutoloadScene()
	{
		string path = ProjectSettings.GetSetting("autoload/RCGIRooms", "").AsString().TrimPrefix("*");
		return path.StartsWith("uid://") ? ResourceUid.GetIdPath(ResourceUid.TextToId(path)) : path;
	}

	/// For the editor, where autoloads don't run: the RCGI a room gets in the game, as saved in `scene`.
	public static RCGI MakeForEditor(string scene, Node room)
	{
		if (ResourceLoader.Load<PackedScene>(scene, null, ResourceLoader.CacheMode.IgnoreDeep)?.Instantiate() is not Node top)
			return null;
		RCGI made = null;
		if (top is RCGIRooms rooms)
		{
			rooms.TakeSettings();
			made = rooms.Make(room);
			rooms._settings?.Free();
		}
		top.Free();
		return made;
	}
#endif
}
