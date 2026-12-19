using Godot;
using System;

/// An ear for an NPC: put it where it hears (its head) and it tells, through AudioDetected, when an AudioStreamPlayer3DRTA it
/// listens for is heard here: when one starts playing within hearing, or comes within hearing while it plays (either
/// of them moving), and is traced to be at least MinLevelDb loud here. Nothing is traced while nothing is near: the
/// players are checked against it by distance alone, and a sound is traced only when it starts or comes near. One too
/// quiet behind a wall is traced again every RecheckInterval while it stays near and plays, so an opened door is
/// heard. Each player is told once a time it starts or comes near; again only after it stops or goes out of
/// hearing. With TracedDataUpdateInterval set, a player told is traced again that often while it plays: AudioTracedDataUpdated while
/// it is loud enough, AudioLost once it isn't (or stops, or goes out of hearing).
[Tool] // (only for the inspector tooltips: it does nothing in the editor)
[GlobalClass]
public partial class AudioListener3DRTA : Node3D
{
#if TOOLS
	/// Inspector tooltips from the /// comments above each setting (see RCGIEditorDocs).
	public string _get_property_warning(StringName property) => RCGIEditorDocs.Describe(this, property);
#endif

	public enum FilterMode
	{
		/// Every player.
		All,
		/// The players in the node group GroupName.
		Group,
		/// The players with the metadata MetaName.
		Meta,
		/// The players whose stream is the file Match: "door.ogg", "door" or "res://sfx/door.ogg" (a randomizer or
		/// playlist when it or a stream in it is).
		StreamName,
		/// Only the ones in SpecificStreamPlayers.
		SpecificStreamPlayers,
	}

	/// Which AudioStreamPlayer3DRTA nodes it listens for.
	/// All: every one. Group: the ones in the node group Group Name. Meta: the ones with the metadata Meta Name.
	/// Stream Name: the ones playing the sound file in Match ("door.ogg", "door" or "res://sfx/door.ogg"; a
	/// randomizer or playlist counts when it holds that file). Specific Stream Players: only the ones listed in
	/// Specific Stream Players. The inspector shows only the setting the chosen filter uses.
	[Export]
	public FilterMode Filter
	{
		get => _filter;
		set
		{
			_filter = value;
			NotifyPropertyListChanged();
		}
	}

	private FilterMode _filter = FilterMode.All;

	/// With Filter Group: the node group the AudioStreamPlayer3DRTA nodes it listens for are in.
	[Export] public StringName GroupName = "";
	/// With Filter Meta: the metadata the AudioStreamPlayer3DRTA nodes it listens for have (any value).
	[Export] public StringName MetaName = "";
	/// With Filter Stream Name: the sound file the AudioStreamPlayer3DRTA nodes it listens for play: "door.ogg",
	/// "door" or "res://sfx/door.ogg" (a randomizer or playlist counts when it holds that file).
	[Export] public string Match = "";
	/// With Filter Specific Stream Players: the AudioStreamPlayer3DRTA nodes it listens for.
	[Export] public AudioStreamPlayer3DRTA[] SpecificStreamPlayers = [];
	/// How loud a sound must be here to count as heard, in dB: its volume, minus its fall-off with distance and
	/// what is in the way (RTAHeardData.LevelDb). Quieter sounds are ignored.
	[Export(PropertyHint.Range, "-66,0,1,suffix:dB")] public float MinLevelDb = -50f;
	/// A sound that is near but too quiet here (behind a closed door) is checked again this often while it plays,
	/// in seconds, so the listener notices when the door opens.
	[Export(PropertyHint.Range, "0.1,5,0.05,or_greater,suffix:s")] public float RecheckInterval = 0.5f;
	/// Off: hears nothing. Sounds it had heard are lost (AudioLost), and ones still playing are heard again when it is
	/// turned back on.
	[Export] public bool Listening = true;
	/// 0 = off (default): each sound is told once (AudioDetected), and its data isn't refreshed while it plays.
	/// 0.1 to 1: a sound it heard is checked again this often while it plays, in seconds: AudioTracedDataUpdated with
	/// how it is heard now (a door opened or closed, the sound or the listener moved), and AudioLost once it is too
	/// quiet. Each check costs a trace, like a hearing query.
	[Export(PropertyHint.Range, "0,1,0.05,suffix:s")]
	public float TracedDataUpdateInterval
	{
		get => _tracedDataUpdateInterval;
		set => _tracedDataUpdateInterval = value <= 0f ? 0f : Mathf.Clamp(value, 0.1f, 1f);
	}

	private float _tracedDataUpdateInterval;

	/// The game's sound is heard from here instead of from the camera: both the engine's 3D audio and the raytraced
	/// audio (what is in the way, the room's echo). For example, to listen through an NPC or a security camera.
	/// Only one listener at a time: turning it on takes it from the others, turning it off gives it back to the
	/// camera. Its events keep working either way.
	[Export]
	public bool Output
	{
		// (in the editor: only the setting, nothing is made current there)
		get => !Engine.IsEditorHint() && IsNodeReady() ? _output != null && IsInsideTree() && GetViewport().GetAudioListener3D() == _output : _wantOutput;
		set
		{
			_wantOutput = value;
			if (IsNodeReady() && !Engine.IsEditorHint())
				SetOutput(value);
		}
	}

	private bool _wantOutput;
	private AudioListener3D _output;

	/// A player it listens for was heard here, loud enough. Main thread. With nothing subscribed it traces nothing.
	public event Action<RTAHeardData> AudioDetected;
	/// TracedDataUpdateInterval: a player told by AudioDetected is still heard, loud enough; how, now. Every TracedDataUpdateInterval while
	/// it plays.
	public event Action<RTAHeardData> AudioTracedDataUpdated;
	/// A player told by AudioDetected is heard no more: it stopped, went out of hearing, left the tree (told right
	/// then, from its _ExitTree: Player is still whole, also when it is being freed) or this stopped listening; with
	/// TracedDataUpdateInterval also when it became too quiet here (a door shut). Once; AudioDetected again when it is heard
	/// again. Only Player is set: the rest is zero.
	public event Action<RTAHeardData> AudioLost;

	// anyone to tell: else nothing is traced for it
	internal bool Wanted => AudioDetected != null || AudioTracedDataUpdated != null || AudioLost != null;

	// traced again while heard
	internal bool UpdatesTracedData => _tracedDataUpdateInterval > 0f && (AudioTracedDataUpdated != null || AudioLost != null);

	// the body it sits on (RCGI.SoundOwner), which isn't in the way
	internal uint Owner3D { get; private set; }

	public override void _EnterTree()
	{
		if (Engine.IsEditorHint())
			return;
		Owner3D = 0;
		for (Node n = GetParent(); n != null && Owner3D == 0; n = n.GetParent())
			if (n is PhysicsBody3D body) Owner3D = RCGI.SoundOwner(body);
		RCGIRTA.Register(this);
	}

	public override void _Ready()
	{
		if (_wantOutput && !Engine.IsEditorHint())
			SetOutput(true);
	}

	public override void _ExitTree()
	{
		if (!Engine.IsEditorHint())
			RCGIRTA.Unregister(this);
	}

	private void SetOutput(bool on)
	{
		if (on)
		{
			foreach (AudioListener3DRTA other in RCGIRTA.Listeners)
				if (other != this)
				{
					other._wantOutput = false;
					other.DropOutput();
				}
			if (_output == null)
			{
				_output = new AudioListener3D { Name = "Output" };
				AddChild(_output, false, InternalMode.Back);
			}
			_output.MakeCurrent();
		}
		else
			DropOutput();
	}

	// Its AudioListener3D gone, not only not current: the engine goes on to any other one in the tree, not to the
	// camera.
	private void DropOutput()
	{
		if (_output == null)
			return;
		_output.Free();
		_output = null;
	}

	/// Inspector: only the setting the chosen Filter uses.
	public override void _ValidateProperty(Godot.Collections.Dictionary property)
	{
		string name = property["name"].AsString();
		bool hide = name switch
		{
			nameof(GroupName) => _filter != FilterMode.Group,
			nameof(MetaName) => _filter != FilterMode.Meta,
			nameof(Match) => _filter != FilterMode.StreamName,
			nameof(SpecificStreamPlayers) => _filter != FilterMode.SpecificStreamPlayers,
			_ => false,
		};
		if (hide)
			property["usage"] = (int)PropertyUsageFlags.NoEditor; // still saved
	}

	internal bool Takes(AudioStreamPlayer3DRTA p) => Filter switch
	{
		FilterMode.Group => GroupName is { IsEmpty: false } && p.IsInGroup(GroupName),
		FilterMode.Meta => MetaName is { IsEmpty: false } && p.HasMeta(MetaName),
		FilterMode.StreamName => RCGIRTA.StreamNamed(p.Stream, Match),
		FilterMode.SpecificStreamPlayers => SpecificStreamPlayers != null && Array.IndexOf(SpecificStreamPlayers, p) >= 0,
		_ => true,
	};

	internal void Tell(in RTAHeardData h)
	{
		try
		{
			AudioDetected?.Invoke(h);
		}
		catch (Exception e)
		{
			GD.PushError($"AudioListener3DRTA.AudioDetected: {e}");
		}
	}

	internal void TellStill(in RTAHeardData h)
	{
		try
		{
			AudioTracedDataUpdated?.Invoke(h);
		}
		catch (Exception e)
		{
			GD.PushError($"AudioListener3DRTA.AudioTracedDataUpdated: {e}");
		}
	}

	internal void TellLost(AudioStreamPlayer3DRTA p)
	{
		try
		{
			AudioLost?.Invoke(RTAHeardData.Lost(p));
		}
		catch (Exception e)
		{
			GD.PushError($"AudioListener3DRTA.AudioLost: {e}");
		}
	}
}
