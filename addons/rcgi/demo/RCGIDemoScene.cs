using Godot;

/// The demo scene's controls: a fly camera, hotkeys to switch the GI and the raytraced audio, a door, a lamp, the sun,
/// and a clap (left mouse) for the ear to hear. Nothing here is needed to use RCGI: it only drives rcgi_demo.tscn.
public partial class RCGIDemoScene : Node3D
{
	/// Flying speed, m/s (Shift: 4x).
	[Export] public float MoveSpeed = 4f;
	/// Look speed, radians per pixel (right mouse held).
	[Export] public float MouseSensitivity = 0.003f;
	/// How far the door slides open, m.
	[Export] public float DoorTravel = 2.1f;

	private RCGI _rcgi;
	private Camera3D _camera;
	private DirectionalLight3D _sun;
	private OmniLight3D _lamp;
	private Node3D _door;
	private RCGIDemoSpeaker _speaker;
	private AudioStreamPlayer3DRTA _clap;
	private Label _hud;

	private float _yaw, _pitch;
	private bool _doorOpen;
	private Vector3 _doorClosed;

	public override void _Ready()
	{
		_rcgi = GetNode<RCGI>("RCGI");
		_camera = GetNode<Camera3D>("Camera");
		_sun = GetNode<DirectionalLight3D>("Sun");
		_lamp = GetNode<OmniLight3D>("BackRoom/Lamp");
		_door = GetNode<Node3D>("BackRoom/Door");
		_speaker = GetNode<RCGIDemoSpeaker>("BackRoom/Speaker");
		_hud = GetNode<Label>("HUD/Help");
		_doorClosed = _door.Position;
		_yaw = _camera.Rotation.Y;
		_pitch = _camera.Rotation.X;

		// The clap: a sound at the camera, heard by the ear like any other AudioStreamPlayer3DRTA.
		_clap = new AudioStreamPlayer3DRTA { Name = "Clap", Stream = RCGIDemoSpeaker.MakeClap() };
		_camera.AddChild(_clap);
	}

	public override void _UnhandledInput(InputEvent e)
	{
		if (e is InputEventMouseButton mb)
		{
			if (mb.ButtonIndex == MouseButton.Right)
				Input.MouseMode = mb.Pressed ? Input.MouseModeEnum.Captured : Input.MouseModeEnum.Visible;
			else if (mb.ButtonIndex == MouseButton.Left && mb.Pressed)
				_clap.Play();
		}
		else if (e is InputEventMouseMotion motion && Input.MouseMode == Input.MouseModeEnum.Captured)
		{
			_yaw -= motion.Relative.X * MouseSensitivity;
			_pitch = Mathf.Clamp(_pitch - motion.Relative.Y * MouseSensitivity, -1.5f, 1.5f);
			_camera.Rotation = new Vector3(_pitch, _yaw, 0f);
		}
		else if (e is InputEventKey { Pressed: true, Echo: false } key)
		{
			switch (key.Keycode)
			{
				case Key.G: _rcgi.GiEnabled = !_rcgi.GiEnabled; break;
				case Key.V: _rcgi.DebugView = _rcgi.DebugView == RCGI.DebugGiOnly ? RCGI.DebugOff : RCGI.DebugGiOnly; break;
				case Key.R: _rcgi.RaytracedAudio = !_rcgi.RaytracedAudio; break;
				case Key.F: _doorOpen = !_doorOpen; break;
				case Key.L: _lamp.Visible = !_lamp.Visible; break;
				case Key.M when IsInstanceValid(_speaker):
					if (_speaker.Playing) _speaker.Stop();
					else _speaker.Play();
					break;
			}
		}
	}

	public override void _Process(double delta)
	{
		float d = (float)delta;

		Vector3 dir = Vector3.Zero;
		Basis b = _camera.GlobalBasis;
		if (Input.IsKeyPressed(Key.W)) dir -= b.Z;
		if (Input.IsKeyPressed(Key.S)) dir += b.Z;
		if (Input.IsKeyPressed(Key.A)) dir -= b.X;
		if (Input.IsKeyPressed(Key.D)) dir += b.X;
		if (Input.IsKeyPressed(Key.E)) dir += Vector3.Up;
		if (Input.IsKeyPressed(Key.Q)) dir -= Vector3.Up;
		if (dir != Vector3.Zero)
			_camera.GlobalPosition += dir.Normalized() * MoveSpeed * (Input.IsKeyPressed(Key.Shift) ? 4f : 1f) * d;

		// The sun: Z / X turn it round, C / Y raise and lower it (the GI follows).
		float turn = (Input.IsKeyPressed(Key.X) ? 1f : 0f) - (Input.IsKeyPressed(Key.Z) ? 1f : 0f);
		float lift = (Input.IsKeyPressed(Key.C) ? 1f : 0f) - (Input.IsKeyPressed(Key.Y) ? 1f : 0f);
		if (turn != 0f || lift != 0f)
		{
			Vector3 r = _sun.Rotation;
			r.Y += turn * 0.8f * d;
			r.X = Mathf.Clamp(r.X - lift * 0.5f * d, -1.5f, -0.05f);
			_sun.Rotation = r;
		}

		Vector3 doorTo = _doorClosed + (_doorOpen ? new Vector3(DoorTravel, 0f, 0f) : Vector3.Zero);
		_door.Position = _door.Position.MoveToward(doorTo, 1.5f * d);

		_hud.Text =
			"WASD move, Q / E down / up, Shift faster, hold right mouse to look\n" +
			$"G  GI: {On(_rcgi.GiEnabled)}\n" +
			$"V  GI-only view: {On(_rcgi.DebugView == RCGI.DebugGiOnly)}\n" +
			$"R  raytraced audio: {On(_rcgi.RaytracedAudio)}\n" +
			$"F  door: {(_doorOpen ? "open" : "closed")}\n" +
			$"L  lamp in the back room: {On(_lamp.Visible)}\n" +
			$"M  music in the back room: {On(IsInstanceValid(_speaker) && _speaker.Playing)}\n" +
			"Z / X  turn the sun, Y / C  lower / raise it\n" +
			"Left mouse  clap (the ear in the hall hears it)\n" +
			$"{Engine.GetFramesPerSecond()} fps";
	}

	private static string On(bool on) => on ? "on" : "off";
}
