using Godot;

// A 3D sound that the level muffles and gives an echo: use it like an AudioStreamPlayer3D. Walls, doors and
// distance are traced by the scene's RCGI node (RCGIRTA, RCGIManager.RTA); without one it plays plainly.
//
// This node only says what should play and where it really is. What is heard is another player inside it (`voice`)
// with the volume that is left, placed where the sound seems to come from: the doorway, when it is in another room.
// The distance filter is its own, and areas with an audio bus or reverb don't count for it.
//
// The node's own playback stays silent: `Playing` and Play()/Stop() here are this class's, which play the voice.
[Tool] // (only for the inspector tooltips: it does nothing in the editor)
[GlobalClass]
public partial class AudioStreamPlayer3DRTA : AudioStreamPlayer3D
{
#if TOOLS
	/// Inspector tooltips: how the raytraced audio treats the AudioStreamPlayer3D settings (see RCGIEditorDocs).
	public string _get_property_warning(StringName property) => RCGIEditorDocs.Describe(this, property, Notes);

	private const string AtStart = " Changes while it plays take effect the next time it starts.";

	private static readonly System.Collections.Generic.Dictionary<string, string> Notes = new()
	{
		["stream"] = "Raytraced audio: the sound to play." + AtStart,
		["volume_db"] = "Raytraced audio: its volume before distance and what is in the way. Walls, doors and distance make it quieter; changes apply at once.",
		["unit_size"] = "Raytraced audio: also decides how far off it can be heard at all, and farther than that it isn't traced (costs nothing)." + AtStart,
		["max_db"] = "Raytraced audio: the loudest it plays; a muffled sound is held a little below 0 dB, or the engine's filter would do nothing." + AtStart,
		["pitch_scale"] = "Raytraced audio: changes apply at once.",
		["playing"] = "Raytraced audio: works as usual. It starts a frame or two later, once it is known what is in the way (no moment at full volume through a wall). In C#, Play(), Stop() and Playing of AudioStreamPlayer3DRTA do the same.",
		["autoplay"] = "Raytraced audio: works as usual (it starts once it is known what is in the way).",
		["stream_paused"] = "Raytraced audio: changes apply at once.",
		["max_distance"] = "Raytraced audio: farther than this it isn't heard and isn't traced (costs nothing). 0 = no limit, but then quiet far-off sounds are still traced until they drop below -66 dB." + AtStart,
		["max_polyphony"] = "Raytraced audio:" + AtStart,
		["panning_strength"] = "Raytraced audio: lowered when the sound comes from all around (a big echoing room); changes apply at once.",
		["bus"] = "Raytraced audio: on Master it gets the room's echo (through buses of its own). On any other bus it stays on that bus, without the echo. Read when it starts.",
		["area_mask"] = "Raytraced audio: ignored. Area3D audio bus and reverb overrides don't apply to it; the echo comes from the traced rooms instead.",
		["emission_angle_enabled"] = "Raytraced audio: works; it turns along with where the sound seems to come from (the doorway)." + AtStart,
		["emission_angle_degrees"] = "Raytraced audio:" + AtStart,
		["emission_angle_filter_attenuation_db"] = "Raytraced audio:" + AtStart,
		["attenuation_model"] = "Raytraced audio: also decides how far off it can be heard at all (and is traced)." + AtStart,
		["attenuation_filter_cutoff_hz"] = "Raytraced audio: ignored. The muffling by walls and doors, and the air over distance, set this filter instead.",
		["attenuation_filter_db"] = "Raytraced audio: ignored. The muffling by walls and doors, and the air over distance, set this filter instead.",
		["doppler_tracking"] = "Raytraced audio:" + AtStart,
		["playback_type"] = "Raytraced audio:" + AtStart,
	};
#endif

	// The muffling turns down the high frequencies from this one up: the more muffled, the lower it starts.
	const float CUTOFF_CLEAR = 5000f;
	const float CUTOFF_MUFFLED = 900f;
	internal const float FULLY_MUFFLED_DB = -24f;
	// a muffled sound is at most this loud: the engine's filter does nothing at full volume
	const float MUFFLED_MAX_DB = -1f;
	// a treble loss of this many dB already holds it to that (less does in part, or the volume would jump)
	const float HELD_FROM_DB = 3f;
	// The air swallows treble, dB per metre. In place of the engine's own distance filter, which is far
	// stronger: everything a few metres off would sound as if behind a wall.
	const float AIR_DB = 0.15f;
	// quieter than this is silence
	const float SILENT = 0.0001f;
	// Quieter than this where it is, with nothing in the way, dB: not heard (the engine stops at -60), so not
	// traced either.
	const float INAUDIBLE_DB = -66f;
	static readonly StringName MASTER = "Master";

	public readonly RCGIRTA.SoundPath Path = new();
	// the body it sits on (RCGI.SoundOwner), which doesn't muffle it
	public uint Owner3D { get; private set; }
	// which of the other rooms' echoes it has (RCGIRTAEchoes), -1: only the listener's
	public int Room = -1;

	readonly AudioStreamPlayer3D voice = new()
	{
		Name = "Voice", TopLevel = true, AreaMask = 0, PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off,
	};
	// the buses of this node and the voice (asking the engine makes garbage every time)
	StringName own_bus, voice_bus;
	// What the voice was last given: set again only when it changes (each is a call into the engine, and a moved
	// transform tells everything under it).
	float set_volume = float.NaN, set_filter_db = float.NaN, set_cutoff = float.NaN, set_pitch = float.NaN, set_panning = float.NaN;
	bool set_paused;
	Transform3D set_xf;
	bool set_xf_known;
	float start_from;
	bool waiting;
	// how long it has waited to start, seconds, and whether with the tracing already running
	internal double Waited;
	// how many times it has been started (AudioListener3DRTA: each start is heard anew)
	internal uint Starts;
	internal bool WaitedRunning;

	public AudioStreamPlayer3DRTA()
	{
		if (!Engine.IsEditorHint())
			RCGIRTA.Register(this);
	}

	public override void _Notification(int what)
	{
		if (what == NotificationPredelete)
			RCGIRTA.Unregister(this);
	}

	public override void _Ready()
	{
		if (Engine.IsEditorHint())
			return;
		for (Node n = GetParent(); n != null && Owner3D == 0; n = n.GetParent())
			if (n is PhysicsBody3D body) Owner3D = RCGI.SoundOwner(body);

		AddChild(voice, false, InternalMode.Back);
		voice.Finished += () => EmitSignal(AudioStreamPlayer3D.SignalName.Finished);
		RCGIRTA.Of(this).Add(this);
		// (Autoplay has started it already)
		TakeOver();
	}

	public override void _ExitTree()
	{
		if (Engine.IsEditorHint())
			return;
		if (IsInstanceValid(RCGIRTA.inst))
			RCGIRTA.inst.Forget(this); // AudioLost while it is still whole
		RCGIRTA.inst?.Remove(this);
		RCGIRTA.Unregister(this);
	}

	public override void _EnterTree()
	{
		if (Engine.IsEditorHint())
			return;
		RCGIRTA.Register(this);
		// back in the tree after being taken out (_Ready only runs once)
		if (IsNodeReady())
			RCGIRTA.Of(this).Add(this);
	}

	// Starts with the next frame when it is known what is in the way or plain to see that nothing is, else as soon as
	// it has been traced, a few frames later (a first moment at full volume would be heard).
	public new void Play(float from_position = 0f)
	{
		Starts++;
		start_from = from_position;
		// (known already when it is still playing)
		if (!voice.Playing && RCGIRTA.inst?.Knows(this) != true) Path.Measured = false;
		waiting = true;
		Waited = 0;
		WaitedRunning = false;
	}

	public new void Stop()
	{
		waiting = false;
		voice.Stop();
	}

	// Started by something that doesn't know this class (Autoplay, an animation): the voice plays instead.
	void TakeOver()
	{
		if (!base.Playing) return;
		float at = base.GetPlaybackPosition();
		base.Stop();
		Play(at);
	}

	public new bool Playing
	{
		get => Active;
		set { if (value) Play(); else Stop(); }
	}


	public new float GetPlaybackPosition() => voice.GetPlaybackPosition();

	public bool Active => waiting || voice.Playing;
	internal bool Waiting => waiting;

	// Plays a sound once at a place and cleans up after itself.
	public static AudioStreamPlayer3DRTA PlayAt(Node parent, AudioStream stream, Vector3 pos, float pitch = 1f, float volume_db = 0f)
	{
		var sound = new AudioStreamPlayer3DRTA { Stream = stream, PitchScale = pitch, VolumeDb = volume_db };
		parent.AddChild(sound);
		sound.GlobalPosition = pos;
		sound.Finished += sound.QueueFree;
		sound.Play();
		return sound;
	}

	// Every frame, first thing. False: there is nothing to play.
	public bool Sync()
	{
		TakeOver();
		return Active;
	}

	// Every frame, after `Path` is up to date: plays it as loud, as muffled and from where it gets to the ear.
	public void Apply(Vector3 ear, RCGIRTAEchoes echoes)
	{
		float low = Mathf.Max(Path.Low, SILENT);
		float walls_db = Mathf.LinearToDb(Mathf.Max(Path.High, SILENT) / low);
		float volume = VolumeDb + Mathf.LinearToDb(low);

		// How loud the engine will play it (as in its own code): it scales its filter by how far that is below
		// full volume, which is undone here.
		Vector3 pos = GlobalPosition;
		float far = ear.DistanceTo(pos);
		float total = Mathf.Min(volume + DistanceDb(far), MaxDb);
		float most = Mathf.Lerp(MaxDb, MUFFLED_MAX_DB, Mathf.Clamp(-walls_db / HELD_FROM_DB, 0f, 1f));
		if (total > most)
		{
			// (from what it plays at: more volume than MaxDb lets through is no use)
			volume = most - DistanceDb(far);
			total = most;
		}
		float gain = Mathf.DbToLinear(total);
		if (MaxDistance > 0f) gain *= Mathf.Max(0f, 1f - (far / MaxDistance));

		if (volume != set_volume)
			voice.VolumeDb = set_volume = volume;
		float filter_db = (walls_db - (AIR_DB * far)) / Mathf.Max(1f - gain, 0.1f);
		if (filter_db != set_filter_db)
			voice.AttenuationFilterDb = set_filter_db = filter_db;
		// by octaves: evenly to the ear
		float cutoff = CUTOFF_CLEAR * Mathf.Pow(CUTOFF_MUFFLED / CUTOFF_CLEAR, Mathf.Clamp(walls_db / FULLY_MUFFLED_DB, 0f, 1f));
		if (cutoff != set_cutoff)
			voice.AttenuationFilterCutoffHz = set_cutoff = cutoff;

		Place(ear, pos, far);
		float pitch = PitchScale;
		if (pitch != set_pitch)
			voice.PitchScale = set_pitch = pitch;
		bool paused = StreamPaused;
		if (paused != set_paused)
			voice.StreamPaused = set_paused = paused;
		// sound from all around isn't left or right
		float panning = PanningStrength * Path.Focus;
		if (panning != set_panning)
			voice.PanningStrength = set_panning = panning;

		// (a sound on a bus of its own choosing stays there, without the echo)
		if (waiting) own_bus = Bus;
		StringName bus = own_bus;
		if (bus == MASTER)
		{
			RCGIRoomEcho echo = Path.Room;
			echo.Wet *= Path.Apart;
			bus = echoes.BusFor(echo, ref Room);
		}
		if (bus != voice_bus) voice.Bus = voice_bus = bus;

		if (waiting)
		{
			waiting = false;
			voice.Stream = Stream;
			voice.UnitSize = UnitSize;
			voice.MaxDb = MaxDb;
			voice.MaxDistance = MaxDistance;
			voice.AttenuationModel = AttenuationModel;
			voice.MaxPolyphony = MaxPolyphony;
			voice.PlaybackType = PlaybackType;
			voice.DopplerTracking = DopplerTracking;
			voice.EmissionAngleEnabled = EmissionAngleEnabled;
			voice.EmissionAngleDegrees = EmissionAngleDegrees;
			voice.EmissionAngleFilterAttenuationDb = EmissionAngleFilterAttenuationDb;
			voice.Play(start_from);
		}
	}

	// As far from the ear as it is, where it seems to come from.
	void Place(Vector3 ear, Vector3 pos, float far)
	{
		if (far < 0.01f || Path.Shift.LengthSquared() < 1e-6f)
		{
			SetPlace(GlobalTransform);
			return;
		}

		Vector3 straight = (pos - ear) / far;
		Vector3 from = straight + Path.Shift;
		from = from.LengthSquared() > 1e-6f ? from.Normalized() : straight;
		// turned along with it: it faces the ear as much as it did
		Basis facing = EmissionAngleEnabled ? new Basis(new Quaternion(straight, from)) * GlobalBasis : Basis.Identity;
		SetPlace(new Transform3D(facing, ear + (from * far)));
	}

	void SetPlace(in Transform3D xf)
	{
		if (set_xf_known && xf == set_xf)
			return;
		voice.GlobalTransform = set_xf = xf;
		set_xf_known = true;
	}

	// for the readout and tests: where it seems to be
	public Vector3 HeardAt => voice.GlobalPosition;
	public AudioStreamPlayer3D Voice => voice;

	// Whether it can be heard at all from this far (metres), with nothing in the way.
	/// As loud as it would be heard this far off in the open (dB).
	internal float HeardDb(float far) => Mathf.Min(VolumeDb + DistanceDb(far), MaxDb);

	public bool Audible(float far) =>
		(MaxDistance <= 0f || far <= MaxDistance) && Mathf.Min(VolumeDb + DistanceDb(far), MaxDb) > INAUDIBLE_DB;

	float DistanceDb(float far)
	{
		float d = (far / UnitSize) + 0.00001f;
		return AttenuationModel switch
		{
			AttenuationModelEnum.InverseDistance => Mathf.LinearToDb(1f / d),
			AttenuationModelEnum.InverseSquareDistance => Mathf.LinearToDb(1f / (d * d)),
			AttenuationModelEnum.Logarithmic => -20f * Mathf.Log(d),
			_ => 0f,
		};
	}
}
