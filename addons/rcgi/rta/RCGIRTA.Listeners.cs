using Godot;
using System.Collections.Generic;

/// The AudioListener3DRTA nodes: every frame, by distance alone, which players they listen for are playing within hearing; each
/// such pair is traced when it starts (the player starting, or coming near) and again every RecheckInterval while it
/// is too quiet, and the listener is told once it is loud enough.
public partial class RCGIRTA
{
	private static readonly HashSet<AudioListener3DRTA> _listeners = [];

	internal static void Register(AudioListener3DRTA listener) => _listeners.Add(listener);

	internal static void Unregister(AudioListener3DRTA listener) => _listeners.Remove(listener);

	internal static IReadOnlyCollection<AudioListener3DRTA> Listeners => _listeners;

	private sealed class Pair
	{
		public uint Start;     // the player's AudioStreamPlayer3DRTA.Starts when it came near
		public bool Told;      // told already
		public bool Asking;    // a trace on the way
		public double Next;    // when to trace again, too quiet so far
		public bool Checked;   // traced once already (and too quiet)
		public long Seen;      // the last frame it was near
	}

	private readonly Dictionary<(AudioListener3DRTA, AudioStreamPlayer3DRTA), Pair> _pairs = [];
	private readonly List<(AudioListener3DRTA, AudioStreamPlayer3DRTA)> _gone = [];
	private long _frame;

	private void Listen()
	{
		_frame++;
		if (_listeners.Count > 0)
			foreach (AudioStreamPlayer3DRTA p in _players)
			{
				if (!IsInstanceValid(p) || !p.Active || !p.IsInsideTree())
					continue;
				Vector3 from = p.GlobalPosition;
				foreach (AudioListener3DRTA l in _listeners)
				{
					if (!l.Listening || !l.Wanted || !l.IsInsideTree() || !l.Takes(p))
						continue;
					float far = from.DistanceTo(l.GlobalPosition);
					// (quieter than it wants even with nothing in the way: not near)
					if (!p.Audible(far) || p.HeardDb(far) < l.MinLevelDb)
						continue;
					var key = (l, p);
					if (!_pairs.TryGetValue(key, out Pair pair) || pair.Start != p.Starts)
						_pairs[key] = pair = new Pair { Start = p.Starts, Next = _now };
					pair.Seen = _frame;
					if (!pair.Told && !pair.Asking && _now >= pair.Next)
						Check(l, p, pair, key);
				}
			}
		// out of hearing, stopped, gone: forgotten (heard again when it comes back)
		foreach (var (key, pair) in _pairs)
			if (pair.Seen != _frame)
				_gone.Add(key);
		foreach (var key in _gone)
			_pairs.Remove(key);
		_gone.Clear();
	}

	private void Check(AudioListener3DRTA l, AudioStreamPlayer3DRTA p, Pair pair, (AudioListener3DRTA, AudioStreamPlayer3DRTA) key)
	{
		pair.Asking = true;
		Ask(new Query { From = p.GlobalPosition, To = l.GlobalPosition, FromOwner = p.Owner3D, ToOwner = l.Owner3D, Player = p, Recheck = pair.Checked, Done = h =>
		{
			pair.Asking = false;
			if (!_pairs.TryGetValue(key, out Pair now) || now != pair || !IsInstanceValid(l))
				return; // went out of hearing, stopped or started again meanwhile
			if (h.LevelDb >= l.MinLevelDb)
			{
				pair.Told = true;
				l.Tell(h);
			}
			else
			{
				pair.Checked = true;
				pair.Next = _now + l.RecheckInterval;
			}
		} });
	}
}
