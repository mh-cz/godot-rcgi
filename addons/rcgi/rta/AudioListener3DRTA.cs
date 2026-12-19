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
[GlobalClass]
public partial class AudioListener3DRTA : Node3D
{
	public enum FilterMode
	{
		/// Every player.
		All,
		/// The players in the node group Match.
		Group,
		/// The players with the metadata Match.
		Meta,
		/// The players whose stream is the file Match: "door.ogg", "door" or "res://sfx/door.ogg" (a randomizer or
		/// playlist when it or a stream in it is).
		StreamName,
		/// Only Player.
		Player,
	}

	/// Which players it listens for.
	[Export] public FilterMode Filter = FilterMode.All;
	/// The group, metadata or stream name, with Filter.
	[Export] public string Match = "";
	/// The player, with Filter Player.
	[Export] public AudioStreamPlayer3DRTA Player;
	/// How loud a player must be here to be heard, dB (RTAHeardData.LevelDb: its volume, its fall-off with
	/// distance and what is in the way).
	[Export(PropertyHint.Range, "-66,0,1,suffix:dB")] public float MinLevelDb = -50f;
	/// A player near but too quiet here (behind a wall) is traced again this often while it plays, seconds.
	[Export(PropertyHint.Range, "0.1,5,0.05,or_greater,suffix:s")] public float RecheckInterval = 0.5f;
	/// Off: hears nothing (and forgets what it heard: a player still playing is heard again when it is back on).
	[Export] public bool Listening = true;
	/// 0 = off. 0.1 to 1: a player heard is traced again this often while it plays, seconds, and AudioTracedDataUpdated says
	/// how it is heard now (a door opened or closed, either of them moving); AudioLost when it is no longer loud
	/// enough. Each costs a trace, as a hearing query does.
	[Export(PropertyHint.Range, "0,1,0.05,suffix:s")]
	public float TracedDataUpdateInterval
	{
		get => _tracedDataUpdateInterval;
		set => _tracedDataUpdateInterval = value <= 0f ? 0f : Mathf.Clamp(value, 0.1f, 1f);
	}

	private float _tracedDataUpdateInterval;

	/// The game's sound is heard from here: the engine's (through an AudioListener3D of its own, made current) and
	/// the raytraced audio's (what is in the way, the echo of the room), in place of the camera. One at a time, as
	/// with the engine's listeners: on takes it from the others, off gives it back to the camera. AudioDetected goes on as
	/// before. Moving it far at once traces its paths anew: right a moment later.
	[Export]
	public bool Output
	{
		get => IsNodeReady() ? _output != null && IsInsideTree() && GetViewport().GetAudioListener3D() == _output : _wantOutput;
		set
		{
			_wantOutput = value;
			if (IsNodeReady())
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
		Owner3D = 0;
		for (Node n = GetParent(); n != null && Owner3D == 0; n = n.GetParent())
			if (n is PhysicsBody3D body) Owner3D = RCGI.SoundOwner(body);
		RCGIRTA.Register(this);
	}

	public override void _Ready()
	{
		if (_wantOutput)
			SetOutput(true);
	}

	public override void _ExitTree() => RCGIRTA.Unregister(this);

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

	internal bool Takes(AudioStreamPlayer3DRTA p) => Filter switch
	{
		FilterMode.Group => !string.IsNullOrEmpty(Match) && p.IsInGroup(Match),
		FilterMode.Meta => !string.IsNullOrEmpty(Match) && p.HasMeta(Match),
		FilterMode.StreamName => RCGIRTA.StreamNamed(p.Stream, Match),
		FilterMode.Player => p == Player,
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
