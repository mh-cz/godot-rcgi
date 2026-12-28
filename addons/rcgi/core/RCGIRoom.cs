using Godot;

/// One room (level scene) in the list of RCGIRooms: whether the GI runs there, and what is set differently in it.
[Tool]
[GlobalClass]
public partial class RCGIRoom : Resource
{
	/// The room: the file name of its scene without ".tscn" ("facility" for res://levels/facility/facility.tscn).
	[Export] public string Room { get => _room; set { _room = value; ResourceName = value; } }
	private string _room = "";

	/// Off: no GI and no raytraced sound in this room.
	[Export] public bool On = true;

	/// Settings of the RCGI that are different in this room: their names as in its script (CameraVolumeSize), and the
	/// values. Paths are from the room's root node. Everything else is as on the RCGI node under RCGIRooms.
	[Export] public Godot.Collections.Dictionary<string, Variant> Settings = [];
}
