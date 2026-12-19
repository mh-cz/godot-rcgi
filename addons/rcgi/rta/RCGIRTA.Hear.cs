using Godot;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

/// Hearing queries (Hear, HearByGroup... and the AudioListener3DRTA nodes): how a player is heard at a place, traced
/// like the listener's sounds but with an ear of its own (RCGIManager.RTA), so the listener's is left alone. Those heard
/// at the same place are traced together, next to the listener's sounds.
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
		public Action<RTAHeardData> Done;
		public AudioStreamPlayer3DRTA Player;
		public bool Recheck; // AudioListener3DRTA tracing one again that was too quiet: after the rest
		public double Asked;
		public bool Answered;
	}

	private readonly List<Query> _toTrace = [], _rechecks = [];
	private readonly List<Query> _unanswered = [];
	private int _hearSet;

	/// The AudioStreamPlayer3DRTA nodes playing now that can be heard at `at`, each traced the way the listener's sounds are, but
	/// with an ear of its own (the listener's is left alone): `done` gets them all at once as an RTAGroup (in no order: sort or pick from it), main thread, a few frames
	/// later (never right inside this call). None: an empty group. Only the ones that could be heard from that far in
	/// the open are traced. `atBody`: what the one hearing sits on. One player is traced a frame, so many at once take
	/// as many frames.
	public static void Hear(Vector3 at, Action<RTAGroup> done, PhysicsBody3D atBody = null) =>
		Gather(at, null, done, atBody);

	/// Hear, of the players in this group (Node.AddToGroup, or Groups in the editor).
	public static void HearByGroup(Vector3 at, StringName group, Action<RTAGroup> done, PhysicsBody3D atBody = null) =>
		Gather(at, p => p.IsInGroup(group), done, atBody);

	/// Hear, of the players with this metadata.
	public static void HearByMeta(Vector3 at, StringName meta, Action<RTAGroup> done, PhysicsBody3D atBody = null) =>
		Gather(at, p => p.HasMeta(meta), done, atBody);

	/// Hear, of the players whose stream is this file: its name ("door.ogg"), its name without the extension ("door")
	/// or its path ("res://sfx/door.ogg"). A randomizer or playlist counts when it or a stream in it is.
	public static void HearByName(Vector3 at, string stream_name, Action<RTAGroup> done, PhysicsBody3D atBody = null) =>
		Gather(at, p => StreamNamed(p.Stream, stream_name), done, atBody);

	/// Hear, of this one player: a group of it, or empty when it isn't playing or can't be heard from that far.
	public static void HearByPlayer(Vector3 at, AudioStreamPlayer3DRTA player, Action<RTAGroup> done, PhysicsBody3D atBody = null) =>
		Gather(at, p => p == player, done, atBody);

	private static void Gather(Vector3 at, Func<AudioStreamPlayer3DRTA, bool> takes, Action<RTAGroup> done, PhysicsBody3D atBody)
	{
		ArgumentNullException.ThrowIfNull(done);
		var found = new List<AudioStreamPlayer3DRTA>();
		foreach (AudioStreamPlayer3DRTA p in _players)
			if (IsInstanceValid(p) && p.IsInsideTree() && p.Active && p.Audible(p.GlobalPosition.DistanceTo(at)) && (takes == null || takes(p)))
				found.Add(p);
		if (found.Count == 0)
		{
			Callable.From(() => Give(done, new RTAGroup([]))).CallDeferred();
			return;
		}
		var heard = new RTAHeardData[found.Count];
		int left = found.Count;
		uint atOwner = RCGI.SoundOwner(atBody);
		for (int i = 0; i < found.Count; i++)
		{
			int k = i;
			AudioStreamPlayer3DRTA p = found[i];
			Ask(new Query { From = p.GlobalPosition, To = at, FromOwner = p.Owner3D, ToOwner = atOwner, Player = p, Done = h =>
			{
				heard[k] = h;
				if (--left == 0)
					Give(done, new RTAGroup(heard));
			} });
		}
	}

	private static void Give(Action<RTAGroup> done, RTAGroup group)
	{
		try
		{
			done(group);
		}
		catch (Exception e)
		{
			GD.PushError($"RCGIRTA.Hear: {e}");
		}
	}

	internal static bool StreamNamed(AudioStream stream, string name)
	{
		if (stream == null || string.IsNullOrEmpty(name))
			return false;
		string path = stream.ResourcePath;
		if (!string.IsNullOrEmpty(path) && (path == name || path.GetFile() == name || path.GetFile().GetBaseName() == name))
			return true;
		switch (stream)
		{
			case AudioStreamRandomizer r:
				for (int i = 0; i < r.StreamsCount; i++)
					if (StreamNamed(r.GetStream(i), name))
						return true;
				break;
			case AudioStreamPlaylist l:
				for (int i = 0; i < l.StreamCount; i++)
					if (StreamNamed(l.GetListStream(i), name))
						return true;
				break;
		}
		return false;
	}

	private static void Ask(Query q)
	{
		RCGI scene = IsInstanceValid(RCGI.SoundScene) ? RCGI.SoundScene : null;
		if (scene is not { SoundPossible: true })
		{
			Callable.From(() => { q.Answered = true; Call(q, Guessed(q)); }).CallDeferred();
			return;
		}
		RCGIRTA sound = Of(scene);
		q.Asked = sound._now;
		(q.Recheck ? sound._rechecks : sound._toTrace).Add(q);
		sound._unanswered.Add(q);
	}

	/// Main thread, with NextBatch: the next queries, all heard at the same place (the first waiting, and the others
	/// heard where it is: an AudioListener3DRTA's, or Hear's), in as many sets of directions (of `sets`) as `budget` rays have
	/// room for, and as many of them as are left room for. Rechecks after the rest. Null: none waiting.
	public Batch NextQuery(int budget, int earRays, int raysPerSound, int sets)
	{
		Query q = First(_toTrace) ?? First(_rechecks);
		if (q == null)
			return null;
		// all sets, as many paths as the listener's mean of them has, unless RCGI.AudioRayBudget hasn't room
		int n = Math.Clamp(budget / (earRays + raysPerSound), 1, Math.Min(sets, RCGIManager.SoundsPerFrame));
		int room = Math.Clamp((budget - n * earRays) / (n * raysPerSound), 1, RCGIManager.SoundsPerFrame / n);
		var group = new List<Query>(room) { q };
		Gather(_toTrace, q, group, room);
		Gather(_rechecks, q, group, room);
		// the next sets every time: two queries from the same place don't find the same
		int first = _hearSet;
		_hearSet = (_hearSet + n) % sets;
		var batch = new Batch { Queries = [.. group], Sounds = [], Ear = q.To, Sets = sets, EarSets = n, Points = new byte[(group.Count * n + 1) * RCGIManager.SoundPointStride] };
		Span<float> points = MemoryMarshal.Cast<byte, float>(batch.Points.AsSpan());
		Put(points, q.To, q.ToOwner, first);
		for (int j = 0; j < group.Count; j++)
			for (int k = 0; k < n; k++)
				Put(points.Slice((j * n + k + 1) * RCGIManager.SoundPointStride / 4), group[j].From, group[j].FromOwner, (first + k) % sets);
		return batch;
	}

	// The first not answered yet (taken out), the answered ones before it dropped.
	private static Query First(List<Query> queue)
	{
		int i = 0;
		while (i < queue.Count && queue[i].Answered)
			i++;
		Query q = i < queue.Count ? queue[i] : null;
		queue.RemoveRange(0, Math.Min(i + 1, queue.Count));
		return q;
	}

	// The others heard where `q` is, taken out, up to `room` in all.
	private static void Gather(List<Query> queue, Query q, List<Query> group, int room)
	{
		for (int i = 0; i < queue.Count && group.Count < room; i++)
		{
			Query o = queue[i];
			if (o.Answered || o.To != q.To || o.ToOwner != q.ToOwner)
				continue;
			group.Add(o);
			queue.RemoveAt(i--);
		}
	}

	/// The query's answers in all its sets.
	private void Reply(Query q, ReadOnlySpan<Answer> answers)
	{
		if (q.Answered)
			return;
		Answer a = Mean(answers, out _);
		// which way it comes from: by the first of it in each set (an echo off a wall beside the ear would turn it
		// to the wall), the louder sets counting more
		Vector3 from = Vector3.Zero;
		foreach (ref readonly Answer s in answers)
			from += s.RouteDir * ((s.Low * s.Low) + (s.High * s.High) + 1e-9f);
		Vector3 straight = q.From - q.To;
		float far = straight.Length();
		straight = far > 0.01f ? straight / far : Vector3.Forward;
		float apart = 1f - Mathf.SmoothStep(SoundPath.Apart0, SoundPath.Together, a.Together);
		Finish(q, new RTAHeardData(a.Low, a.High, a.Clear > 0.5f, apart, from.LengthSquared() > 1e-12f ? from.Normalized() : straight, far, true));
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

	private void Finish(Query q, in RTAHeardData h)
	{
		q.Answered = true;
		_unanswered.Remove(q);
		Call(q, h);
	}

	private static void Call(Query q, RTAHeardData h)
	{
		try
		{
			q.Done(q.Player != null ? h.Of(q.Player) : h);
		}
		catch (Exception e)
		{
			GD.PushError($"RCGIRTA.Hear: {e}");
		}
	}

	/// By a straight line only: clear or a wall.
	private static RTAHeardData Guessed(Query q)
	{
		RCGI scene = IsInstanceValid(RCGI.SoundScene) ? RCGI.SoundScene : null;
		bool clear = scene == null || scene.SoundLineClear(q.To, q.From);
		Vector3 straight = q.From - q.To;
		float far = straight.Length();
		return new RTAHeardData(clear ? 1f : GuessLow, clear ? 1f : GuessHigh, clear, clear ? 0f : 1f,
			far > 0.01f ? straight / far : Vector3.Forward, far, false);
	}
}
