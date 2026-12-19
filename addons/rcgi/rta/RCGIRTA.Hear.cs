using Godot;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

/// What one place hears of a sound at another (RCGIRTA.Hear): for an NPC that reacts to how muffled a sound is.
public readonly struct RCGIRTAHearing
{
	/// How much of the sound gets there, amplitude 0..1, low and high frequencies apart: against how it would be at
	/// the same distance in the open (the distance itself isn't in it).
	public readonly float Low, High;
	/// Nothing between the two.
	public readonly bool Clear;
	/// 0: in the same room, 1: in another.
	public readonly float Apart;
	/// Which way it seems to come from, seen from where it is heard (unit): the doorway, when it is in another room.
	public readonly Vector3 From;
	/// Metres between the two.
	public readonly float Distance;
	/// False: a rough guess by a straight line (no RCGI node, raytraced audio off, no GPU, or no answer in time).
	public readonly bool Traced;

	public RCGIRTAHearing(float low, float high, bool clear, float apart, Vector3 from, float distance, bool traced)
	{
		Low = low;
		High = high;
		Clear = clear;
		Apart = apart;
		From = from;
		Distance = distance;
		Traced = traced;
	}

	private const float Silent = 0.0001f;

	/// How much quieter it is than in the open, dB (0 or less).
	public float LossDb => Mathf.LinearToDb(Mathf.Max(Low, Silent));
	/// How much more of the high frequencies is lost than of the low, dB (0 or less): what makes it sound muffled.
	public float MuffleDb => Mathf.LinearToDb(Mathf.Max(High, Silent) / Mathf.Max(Low, Silent));
	/// 0: as clear as in the open, 1: as muffled as an AudioStreamPlayer3DRTA gets.
	public float Muffled => Mathf.Clamp(MuffleDb / AudioStreamPlayer3DRTA.FULLY_MUFFLED_DB, 0f, 1f) + 0f; // (not -0)

	/// For GDScript (RCGI.hear).
	public Godot.Collections.Dictionary ToDictionary() => new()
	{
		["low"] = Low, ["high"] = High, ["clear"] = Clear, ["apart"] = Apart, ["from"] = From, ["distance"] = Distance,
		["traced"] = Traced, ["loss_db"] = LossDb, ["muffle_db"] = MuffleDb, ["muffled"] = Muffled,
	};
}

/// Hearing queries: how a sound at one place is heard at another, traced like the AudioStreamPlayer3DRTA nodes are but with an ear
/// of its own (RCGIManager.RTA), so the listener's is left alone. One a frame, next to the AudioStreamPlayer3DRTA nodes.
public partial class RCGIRTA
{
	/// A query without an answer after this long gets a rough one, seconds: the GI isn't running (yet).
	private const double HearWaitMost = 1.0;
	/// For a rough answer: what a wall does, amplitude left, low and high.
	private const float GuessLow = 0.25f, GuessHigh = 0.06f;

	internal sealed class Query
	{
		public Vector3 From, To;
		public uint FromOwner, ToOwner;
		public Action<RCGIRTAHearing> Done;
		public double Asked;
		public bool Answered;
	}

	private readonly Queue<Query> _toTrace = new();
	private readonly List<Query> _unanswered = [];
	private int _hearSet;

	/// Traces how a sound at `from` is heard at `to` and calls `done` with it, main thread, a few frames later (never
	/// right inside this call). `fromBody` / `toBody`: what the sound and who hears it sit on, which isn't in the way.
	/// Characters never are. Without tracing the answer is a rough guess (RCGIRTAHearing.Traced).
	public static void Hear(Vector3 from, Vector3 to, Action<RCGIRTAHearing> done, PhysicsBody3D fromBody = null, PhysicsBody3D toBody = null)
	{
		ArgumentNullException.ThrowIfNull(done);
		var q = new Query { From = from, To = to, FromOwner = RCGI.SoundOwner(fromBody), ToOwner = RCGI.SoundOwner(toBody), Done = done };
		RCGI scene = IsInstanceValid(RCGI.SoundScene) ? RCGI.SoundScene : null;
		if (scene is not { SoundPossible: true })
		{
			Callable.From(() => { q.Answered = true; Call(q, Guessed(q)); }).CallDeferred();
			return;
		}
		RCGIRTA sound = Of(scene);
		q.Asked = sound._now;
		sound._toTrace.Enqueue(q);
		sound._unanswered.Add(q);
	}

	/// Main thread, with NextBatch: the next query, in `most` sets of directions (of `sets`) at most. Null: none
	/// waiting.
	public Batch NextQuery(int most, int sets)
	{
		while (_toTrace.TryDequeue(out Query q))
		{
			if (q.Answered)
				continue;
			// all sets, as many paths as the listener's mean of them has, unless RCGI.AudioRayBudget hasn't room
			int n = Math.Clamp(most, 1, Math.Min(sets, RCGIManager.SoundsPerFrame));
			// the next sets every time: two queries from the same place don't find the same
			int first = _hearSet;
			_hearSet = (_hearSet + n) % sets;
			var batch = new Batch { Query = q, Sounds = [], Ear = q.To, Sets = sets, EarSets = n, Points = new byte[(n + 1) * RCGIManager.SoundPointStride] };
			Span<float> points = MemoryMarshal.Cast<byte, float>(batch.Points.AsSpan());
			Put(points, q.To, q.ToOwner, first);
			for (int k = 0; k < n; k++)
				Put(points.Slice((k + 1) * RCGIManager.SoundPointStride / 4), q.From, q.FromOwner, (first + k) % sets);
			return batch;
		}
		return null;
	}

	/// The query's answers in all its sets.
	private void Reply(Query q, ReadOnlySpan<Answer> answers)
	{
		if (q.Answered)
			return;
		Answer a = Mean(answers, out Vector3 from);
		Vector3 straight = q.From - q.To;
		float far = straight.Length();
		straight = far > 0.01f ? straight / far : Vector3.Forward;
		float apart = 1f - Mathf.SmoothStep(SoundPath.Apart0, SoundPath.Together, a.Together);
		Finish(q, new RCGIRTAHearing(a.Low, a.High, a.Clear > 0.5f, apart, from.LengthSquared() > 1e-12f ? from.Normalized() : straight, far, true));
	}

	/// Every frame: queries that can't be traced, or have waited too long, get a rough answer.
	private void HearLate(bool possible)
	{
		for (int i = _unanswered.Count - 1; i >= 0; i--)
		{
			Query q = _unanswered[i];
			if (!possible || _now - q.Asked > HearWaitMost)
				Finish(q, Guessed(q));
		}
	}

	private void Finish(Query q, in RCGIRTAHearing h)
	{
		q.Answered = true;
		_unanswered.Remove(q);
		Call(q, h);
	}

	private static void Call(Query q, RCGIRTAHearing h)
	{
		try
		{
			q.Done(h);
		}
		catch (Exception e)
		{
			GD.PushError($"RCGIRTA.Hear: {e}");
		}
	}

	/// By a straight line only: clear or a wall.
	private static RCGIRTAHearing Guessed(Query q)
	{
		RCGI scene = IsInstanceValid(RCGI.SoundScene) ? RCGI.SoundScene : null;
		bool clear = scene == null || scene.SoundLineClear(q.To, q.From);
		Vector3 straight = q.From - q.To;
		float far = straight.Length();
		return new RCGIRTAHearing(clear ? 1f : GuessLow, clear ? 1f : GuessHigh, clear, clear ? 0f : 1f,
			far > 0.01f ? straight / far : Vector3.Forward, far, false);
	}
}
