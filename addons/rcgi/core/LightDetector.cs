using Godot;
using System;

/// Measures how lit its position is, again and again (RCGI.QueryLight): for an NPC that reacts to light,
/// a stealth meter, a plant that grows towards it. Put it where the light should be measured (a
/// character's chest) and read Energy / LightColor / Sample, or listen to Measured. Works with the RCGI
/// of its level (the one whose parent it is below, else the game's one); in the game only.
[GlobalClass]
public partial class LightDetector : Node3D
{
	public string _get_property_warning(StringName property) => RCGIEditorDocs.Describe(this, property);

	/// Measures when on.
	[Export] public bool Enabled = true;

	/// Seconds between measurements (0 = as often as they can be answered: every few frames).
	[Export(PropertyHint.Range, "0,2,0.01,or_greater,suffix:s")] public float Interval = 0.1f;

	/// On: the light all round (how lit a small ball here is). Off: the light on a surface facing the
	/// node's forward (-Z), e.g. a solar panel or a face.
	[Export] public bool AllRound = true;

	/// This node and every mesh below it don't block the light, e.g. the character it measures for.
	[Export] public Node IgnoreTree;

	/// These meshes don't block the light either (just them, not their children). About 32 meshes can be
	/// ignored in all; a character's whole tree usually fits.
	[Export] public MeshInstance3D[] IgnoreMeshes = [];

	/// Skeleton meshes (characters) block the light while RCGI's Skeleton Meshes Affect GI is on - put the
	/// character this measures for in Ignore Tree. Off: they never do.
	[Export] public bool SkeletonMeshesBlock = true;

	/// Each new measurement (main thread): its Energy and LightColor.
	[Signal] public delegate void MeasuredEventHandler(float energy, Color color);

	/// The same, with the whole sample.
	public event Action<RCGI.LightSample> SampleMeasured;

	/// The last measurement (all zero before the first one: see HasSample).
	public RCGI.LightSample Sample { get; private set; }
	/// A measurement has come in.
	public bool HasSample { get; private set; }
	/// Brightness of the last measurement (0 = dark; a white light of energy 1 at close range gives about 1).
	public float Energy => Sample.Energy;
	/// The colour of the light at full brightness (black when there is none).
	public Color LightColor => Sample.Color;
	/// When the last measurement was asked for (Time.GetTicksMsec).
	public ulong SampleTime { get; private set; }

	private RCGI _rcgi;
	private bool _waiting;
	private double _sinceAsked = double.MaxValue;
	private ulong _askedAt;

	/// Asks for a measurement now (unless one is on its way), whatever Interval says.
	public void MeasureNow() => _sinceAsked = double.MaxValue;

	public override void _Process(double delta)
	{
		if (Engine.IsEditorHint() || !Enabled)
			return;
		_sinceAsked += delta;
		if (_waiting && !IsInstanceValid(_rcgi))
			_waiting = false; // its RCGI went away with the question
		if (_waiting || _sinceAsked < Interval)
			return;
		RCGI rcgi = Rcgi();
		if (rcgi == null)
			return;
		_waiting = true;
		_sinceAsked = 0;
		_askedAt = Time.GetTicksMsec();
		Node tree = IsInstanceValid(IgnoreTree) ? IgnoreTree : null;
		MeshInstance3D[] meshes = IgnoreMeshes ?? [];
		rcgi.QueryLight(GlobalPosition, !AllRound, -GlobalBasis.Z, tree, meshes, SkeletonMeshesBlock, Answered);
	}

	private void Answered(RCGI.LightSample s)
	{
		_waiting = false;
		if (!IsInstanceValid(this))
			return;
		Sample = s;
		HasSample = true;
		SampleTime = _askedAt;
		SampleMeasured?.Invoke(s);
		EmitSignal(SignalName.Measured, s.Energy, s.Color);
	}

	/// The RCGI next to one of its ancestors (its level), else the game's one.
	private RCGI Rcgi()
	{
		if (IsInstanceValid(_rcgi) && _rcgi.IsInsideTree() && IsInsideTree())
			return _rcgi;
		_rcgi = null;
		for (Node n = GetParent(); n != null && _rcgi == null; n = n.GetParent())
			foreach (Node c in n.GetChildren())
				if (c is RCGI r)
				{
					_rcgi = r;
					break;
				}
		_rcgi ??= IsInstanceValid(RCGI.SoundScene) ? RCGI.SoundScene : null;
		return _rcgi;
	}
}
