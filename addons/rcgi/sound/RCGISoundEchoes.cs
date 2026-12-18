using Godot;

// What a room does to the sounds in it, worked out from the paths traced from a point in it. Both from room acoustics: an
// echo loses a share of its energy at every bounce, a mean path apart (Eyring's formula), and the smaller and
// harder the room, the louder it gets against the sound itself.
public struct RCGIRoomEcho
{
	// The echo at its loudest, and how much of it there is for a given room (by the share of echoed sound 2 m
	// from its source).
	const float ECHO_MAX = 0.45f;
	const float ECHO_AMOUNT = 0.09f;
	const float ECHO_AT = 2f;
	// The engine's reverb: its delay lines are about this long (s), and feed back 0.7 + 0.28 * room size. Less
	// than 0.7 it can't do, so a shorter echo rings longer than it should and is made quieter instead: by as much
	// as keeps its energy (loudness² × time) what it would have been.
	const float COMB_DELAY = 0.031f;
	const float COMB_LEAST = 0.7f;
	const float COMB_RANGE = 0.28f;

	// RCGI.AudioEchoStrength: every echo's loudness times this (at most 1), set every frame (RCGISound).
	public static float Strength = 1f;

	public float Time;   // seconds it takes to die away (by 60 dB)
	public float Wet;    // how loud it is, 0..1
	public float Damp;   // how much quicker the high frequencies go, 0..1

	public static RCGIRoomEcho Of(in RCGISound.Answer answer)
	{
		float mean_path = answer.MeanPath;
		float loss_low = Mathf.Clamp(answer.LossLow, 0.02f, 0.98f);
		float loss_high = Mathf.Clamp(answer.LossHigh, 0.02f, 0.98f);

		RCGIRoomEcho echo;
		echo.Time = 0.04f * mean_path / -Mathf.Log(1f - loss_low);
		// walls of a cube with that mean path
		float walls = 13.5f * mean_path * mean_path;
		float share = 16f * Mathf.Pi * ECHO_AT * ECHO_AT * (1f - loss_low) / (walls * loss_low);
		echo.Wet = Mathf.Min(ECHO_MAX, ECHO_AMOUNT * Mathf.Sqrt(share));
		float shortest = -3f * COMB_DELAY / (Mathf.Log(COMB_LEAST) / Mathf.Log(10f));
		float too_short = Mathf.Min(1f, echo.Time / shortest);
		echo.Wet *= Mathf.Sqrt(too_short);
		echo.Wet = Mathf.Min(1f, echo.Wet * Strength);
		echo.Damp = Mathf.Clamp(1f - (Mathf.Log(1f - loss_low) / Mathf.Log(1f - loss_high)), 0.1f, 0.9f);
		return echo;
	}

	// towards another, `k` of the way
	public void Ease(in RCGIRoomEcho to, float k)
	{
		Time += (to.Time - Time) * k;
		Wet += (to.Wet - Wet) * k;
		Damp += (to.Damp - Damp) * k;
	}

	// 0: they sound the same; 1: nobody would take one for the other
	public readonly float Unlike(in RCGIRoomEcho other)
		=> Mathf.Abs(Mathf.Log(Mathf.Max(Time, 0.05f) / Mathf.Max(other.Time, 0.05f))) + (2f * Mathf.Abs(Wet - other.Wet));

	public readonly void SetTo(AudioEffectReverb reverb)
	{
		float feedback = Mathf.Pow(10f, -3f * COMB_DELAY / Mathf.Max(Time, 0.05f));
		reverb.RoomSize = Mathf.Clamp((feedback - COMB_LEAST) / COMB_RANGE, 0f, 1f);
		reverb.Damping = Damp;
		reverb.Wet = Wet;
	}
}

// The audio buses with the echoes on them. All traced sounds end up on "Raytraced Audio", which has the echo of the
// listener's room. One in another room goes through one of a few more buses on the way there, with the echo of its
// own room: a tap in a big hall rings on also when heard from the closet next to it. Sounds in rooms that sound
// alike share one.
//
// A bus called "Raytraced Audio" in the project's bus layout is used as it is, with the reverb added.
public sealed class RCGISoundEchoes
{
	public const string BUS = "Raytraced Audio";

	// rooms other than the listener's, at once
	const int ROOMS = 4;
	// seconds an echo takes to change to another room's
	const float EASE = 0.5f;
	// an echo of its own has to be this loud to bother, and is dropped below half of that
	const float WET_LEAST = 0.03f;
	// a sound shares a bus when its room is as like its echo as this (RCGIRoomEcho.Unlike), and stays up to the second
	const float LIKE = 0.25f;
	const float UNLIKE = 0.6f;

	sealed class Room
	{
		public StringName bus;
		public readonly AudioEffectReverb reverb = new() { Dry = 1f, Wet = 0f, Hipass = 0.05f, Spread = 1f };
		public RCGIRoomEcho echo;
		public RCGIRoomEcho sum;     // of the sounds in it this frame
		public int sounds, sounds_before;
		public ulong last_used;
	}

	// the listener's, eased
	public RCGIRoomEcho Here = new() { Time = 0.3f, Damp = 0.5f };
	public readonly StringName main = BUS;
	readonly AudioEffectReverb reverb = new() { Dry = 1f, Wet = 0f, Hipass = 0.05f, Spread = 1f };
	readonly Room[] rooms = new Room[ROOMS];

	public RCGISoundEchoes()
	{
		if (AudioServer.GetBusIndex(BUS) < 0) AddBus(BUS, "Master");
		AudioServer.AddBusEffect(AudioServer.GetBusIndex(BUS), reverb);

		for (int i = 0; i < ROOMS; i++)
		{
			string name = $"{BUS} room {i + 1}";
			rooms[i] = new Room { bus = name };
			AddBus(name, BUS);
			AudioServer.AddBusEffect(AudioServer.GetBusIndex(name), rooms[i].reverb);
		}
	}

	static void AddBus(string name, string send)
	{
		int bus = AudioServer.BusCount;
		AudioServer.AddBus();
		AudioServer.SetBusName(bus, name);
		AudioServer.SetBusSend(bus, send);
	}

	public void Remove()
	{
		foreach (Room room in rooms)
			if (AudioServer.GetBusIndex(room.bus) is int i and >= 0) AudioServer.RemoveBus(i);

		int bus = AudioServer.GetBusIndex(BUS);
		for (int i = bus < 0 ? -1 : AudioServer.GetBusEffectCount(bus) - 1; i >= 0; i--)
			if (AudioServer.GetBusEffect(bus, i) == reverb) AudioServer.RemoveBusEffect(bus, i);
	}

	// The bus for a sound, every frame. `echo`: its room's, as loud as it should be; `room`: where it was, -1 for the
	// listener's.
	public StringName BusFor(in RCGIRoomEcho echo, ref int room)
	{
		if (echo.Wet < (room < 0 ? WET_LEAST : WET_LEAST / 2f))
		{
			room = -1;
			return main;
		}

		// the only one on a bus takes it along wherever it goes
		bool stays = room >= 0 && (rooms[room].sounds_before <= 1 || rooms[room].echo.Unlike(echo) < UNLIKE);
		if (!stays) room = Find(echo);

		Room r = rooms[room];
		r.sum.Time += echo.Time;
		r.sum.Wet += echo.Wet;
		r.sum.Damp += echo.Damp;
		r.sounds++;
		return r.bus;
	}

	int Find(in RCGIRoomEcho echo)
	{
		int like = -1, free = -1;
		for (int i = 0; i < ROOMS; i++)
		{
			Room r = rooms[i];
			if (r.sounds == 0 && r.sounds_before == 0)
			{
				// (the longest unused: the echo on another may still ring)
				if (free < 0 || r.last_used < rooms[free].last_used) free = i;
			}
			else if (like < 0 || r.echo.Unlike(echo) < rooms[like].echo.Unlike(echo))
				like = i;
		}

		if (free < 0 || (like >= 0 && rooms[like].echo.Unlike(echo) < LIKE)) return like;
		rooms[free].echo = echo;
		return free;
	}

	// Every frame, after the sounds. `fresh`: the listener is somewhere else than before.
	public void Update(in RCGIRoomEcho listener, bool fresh, float dt)
	{
		float k = 1f - Mathf.Exp(-dt / EASE);
		Here.Ease(listener, fresh ? 1f : k);
		Here.SetTo(reverb);

		foreach (Room r in rooms)
		{
			if (r.sounds > 0)
			{
				r.sum.Time /= r.sounds;
				r.sum.Wet /= r.sounds;
				r.sum.Damp /= r.sounds;
				r.echo.Ease(r.sum, k);
				r.echo.SetTo(r.reverb);
				r.last_used = Engine.GetProcessFrames();
			}
			r.sounds_before = r.sounds;
			r.sounds = 0;
			r.sum = default;
		}
	}

	// for the readout
	public RCGIRoomEcho EchoOf(int room) => rooms[room].echo;
}
