using Godot;

/// How one playing AudioStreamPlayer3DRTA is heard at a place (an entry of RTAGroup, from RCGIRTA.Hear and the rest): for an
/// NPC that reacts to what it hears.
public readonly struct RTAHeardData
{
	/// How much of the sound gets there, amplitude 0..1, low and high frequencies apart: against how it would be at
	/// the same distance in the open (the distance itself isn't in it).
	public readonly float Low, High;
	/// Nothing between the two.
	public readonly bool Clear;
	/// 0: in the same room, 1: in another.
	public readonly float Apart;
	/// Which way it comes from, seen from where it is heard (unit): by the first of it to get there, so the doorway when
	/// it is in another room, not a wall beside the ear that echoes it.
	public readonly Vector3 From;
	/// Metres between the two.
	public readonly float Distance;
	/// False: a rough guess by a straight line (no RCGI node, raytraced audio off, no GPU, or no answer in time).
	public readonly bool Traced;
	/// The player heard.
	public readonly AudioStreamPlayer3DRTA Player;
	/// How loud it is where it is heard, dB: the sound's volume, its fall-off with distance and what is in the way.
	public readonly float LevelDb;

	public RTAHeardData(float low, float high, bool clear, float apart, Vector3 from, float distance, bool traced,
		AudioStreamPlayer3DRTA player = null)
	{
		Low = low;
		High = high;
		Clear = clear;
		Apart = apart;
		From = from;
		Distance = distance;
		Traced = traced;
		Player = player;
		float through = Mathf.LinearToDb(Mathf.Max(Mathf.Max(low, high), Silent));
		LevelDb = GodotObject.IsInstanceValid(player) ? player.HeardDb(distance) + through : through;
	}

	/// Only the player, everything else zero (LevelDb too): AudioListener3DRTA.AudioLost.
	internal static RTAHeardData Lost(AudioStreamPlayer3DRTA player) => new(player);

	private RTAHeardData(AudioStreamPlayer3DRTA player)
	{
		Player = player;
	}

	/// The same, of this player.
	internal RTAHeardData Of(AudioStreamPlayer3DRTA player) => new(Low, High, Clear, Apart, From, Distance, Traced, player);

	private const float Silent = 0.0001f;

	/// How much quieter it is than in the open, dB (0 or less).
	public float LossDb => Mathf.LinearToDb(Mathf.Max(Low, Silent));
	/// How much more of the high frequencies is lost than of the low, dB (0 or less): what makes it sound muffled.
	public float MuffleDb => Mathf.LinearToDb(Mathf.Max(High, Silent) / Mathf.Max(Low, Silent));
	/// 0: as clear as in the open, 1: as muffled as an AudioStreamPlayer3DRTA gets.
	public float Muffled => Mathf.Clamp(MuffleDb / AudioStreamPlayer3DRTA.FULLY_MUFFLED_DB, 0f, 1f) + 0f; // (not -0)

}
