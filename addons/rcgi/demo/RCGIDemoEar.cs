using Godot;

/// The demo's "NPC": a head with an AudioListener3DRTA. The listener tells when a sound starts within hearing
/// (AudioDetected), then how it hears it every TracedDataUpdateInterval while it plays (AudioTracedDataUpdated), and
/// when it hears it no more (AudioLost). The head looks where the loudest sound it hears clearly enough comes from (the doorway, when it
/// is in the other room), and looks away when that sound is muffled (the door shut) or stops. A short sound (a clap)
/// holds its attention for a moment.
public partial class RCGIDemoEar : Node3D
{
	/// How loud a sound must be here to be heard, dB.
	[Export] public float HearDb = -50f;
	/// The most muffled a sound may be (0..1) for the head to look at it.
	[Export] public float MaxMuffled = 0.6f;
	/// How often the listener updates what it knows of a sound it hears (its TracedDataUpdateInterval), s.
	[Export] public float TracedDataUpdateInterval = 0.25f;
	/// How long a short sound (shorter than this, a clap) holds the head's attention after it was heard, s: it is over
	/// before the head has turned. Longer sounds hold it only while they are heard clearly.
	[Export] public float Hold = 1.5f;

	private sealed class Sound
	{
		public RTAHeardData Heard;
		public bool Short, Lost;
		public double LastClear = double.NegativeInfinity;
	}

	private readonly System.Collections.Generic.Dictionary<AudioStreamPlayer3DRTA, Sound> detectedSounds = [];
	private float _restYaw;

	private AudioListener3DRTA _ear;
	private Label3D _label;
	private StandardMaterial3D _look;
	private float _yaw, _flash;

	public override void _Ready()
	{
		_yaw = _restYaw = Rotation.Y;
		_look = new StandardMaterial3D { AlbedoColor = new Color(0.9f, 0.85f, 0.75f) };
		AddChild(new MeshInstance3D { Mesh = new SphereMesh { Radius = 0.25f, Height = 0.5f }, MaterialOverride = _look });
		// a nose, to see which way it faces
		AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.08f, 0.08f, 0.2f) }, MaterialOverride = _look, Position = new Vector3(0f, 0f, -0.3f) });
		_label = new Label3D
		{
			Text = "listening", Billboard = BaseMaterial3D.BillboardModeEnum.Enabled, FontSize = 40, OutlineSize = 8,
			NoDepthTest = true, Position = new Vector3(0f, 0.55f, 0f),
		};
		AddChild(_label);
		// (The node is in the rcgi_ignore group in the scene: a marker, not part of the level the GI traces.)

		_ear = new AudioListener3DRTA { Name = "Listener", MinLevelDb = HearDb, TracedDataUpdateInterval = TracedDataUpdateInterval };
		AddChild(_ear);
		_ear.AudioDetected += OnAudioDetected;
		_ear.AudioTracedDataUpdated += OnAudioTracedDataUpdated;
		_ear.AudioLost += OnAudioLost;
	}

	private static double Now => Time.GetTicksMsec() / 1000.0;

	// A sound started (or came) within hearing.
	private void OnAudioDetected(RTAHeardData h)
	{
		var s = new Sound { Short = h.Player.Stream is AudioStream stream && stream.GetLength() < Hold };
		detectedSounds[h.Player] = s;
		Update(s, h);
		_flash = 1f;
	}

	// How it hears it now (the door opened or shut).
	private void OnAudioTracedDataUpdated(RTAHeardData h)
	{
		if (detectedSounds.TryGetValue(h.Player, out Sound s))
			Update(s, h);
	}

	// Heard no more: stopped, too quiet, gone. A short one is kept for its hold.
	private void OnAudioLost(RTAHeardData h)
	{
		if (detectedSounds.TryGetValue(h.Player, out Sound s))
			s.Lost = true;
	}

	private void Update(Sound s, RTAHeardData h)
	{
		s.Heard = h;
		if (h.Muffled <= MaxMuffled)
			s.LastClear = Now;
	}

	// What it looks at: the loudest sound heard clearly enough now (or, a short one, a moment ago).
	private Sound Attention()
	{
		double now = Now;
		Sound best = null;
		var gone = new System.Collections.Generic.List<AudioStreamPlayer3DRTA>();
		foreach (var (player, s) in detectedSounds)
		{
			bool held = s.Short && now - s.LastClear <= Hold;
			if (!IsInstanceValid(player) || (s.Lost && !held))
			{
				gone.Add(player);
				continue;
			}
			bool clearNow = !s.Lost && s.Heard.Muffled <= MaxMuffled;
			if ((clearNow || held) && (best == null || s.Heard.LevelDb > best.Heard.LevelDb))
				best = s;
		}
		foreach (var player in gone)
			detectedSounds.Remove(player);
		return best;
	}

	public override void _Process(double delta)
	{
		float d = (float)delta;
		Sound at = Attention();
		if (at == null)
		{
			_yaw = _restYaw;
			_label.Text = "listening";
		}
		else
		{
			RTAHeardData h = at.Heard;
			if (h.From.LengthSquared() > 0.0001f)
				_yaw = Mathf.Atan2(-h.From.X, -h.From.Z);
			_label.Text = $"hears {h.Player.Name}\n{h.LevelDb:0} dB, muffled {h.Muffled:0.00}\n{(h.Clear ? "in sight" : h.Apart > 0.5f ? "another room" : "something in the way")}";
		}
		Vector3 r = Rotation;
		r.Y = Mathf.LerpAngle(r.Y, _yaw, 1f - Mathf.Exp(-6f * d));
		Rotation = r;
		_flash = Mathf.Max(0f, _flash - d);
		_look.EmissionEnabled = _flash > 0f;
		_look.Emission = new Color(1f, 0.4f, 0.1f) * _flash;
		_label.Modulate = Colors.White.Lerp(Colors.Orange, _flash);
	}
}
