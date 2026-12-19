using Godot;
using System;
using System.Collections;
using System.Collections.Generic;

/// What RCGIRTA.Hear, HearByGroup, HearByMeta, HearByName and HearByPlayer found: the players heard, each as
/// an RCGIRTAHearing (its Player, how loud it is there, LevelDb, how muffled, which way it comes from...). Sorting and
/// filtering give a new group and leave this one as it is. foreach goes through it.
public readonly struct RTAGroup : IReadOnlyList<RCGIRTAHearing>
{
	private readonly RCGIRTAHearing[] _heard;

	public RTAGroup(RCGIRTAHearing[] heard) => _heard = heard ?? [];

	private RCGIRTAHearing[] All => _heard ?? [];

	public int Count => All.Length;
	public bool IsEmpty => All.Length == 0;
	public RCGIRTAHearing this[int index] => All[index];

	/// The players, in the group's order.
	public AudioStreamPlayer3DRTA[] Players => Array.ConvertAll(All, h => h.Player);

	// ---------------------------------------------------------------- one of them (null: the group is empty)

	/// The one heard loudest (LevelDb).
	public RCGIRTAHearing? GetLoudest() => Best((a, b) => a.LevelDb > b.LevelDb);
	public RCGIRTAHearing? GetQuietest() => Best((a, b) => a.LevelDb < b.LevelDb);
	public RCGIRTAHearing? GetNearest() => Best((a, b) => a.Distance < b.Distance);
	public RCGIRTAHearing? GetFarthest() => Best((a, b) => a.Distance > b.Distance);
	/// The least muffled (Muffled), the loudest of those as muffled.
	public RCGIRTAHearing? GetClearest() => Best((a, b) => a.Muffled < b.Muffled || (a.Muffled == b.Muffled && a.LevelDb > b.LevelDb));

	// ---------------------------------------------------------------- sorted

	/// Loudest first.
	public RTAGroup SortByLoudness() => Sorted((a, b) => b.LevelDb.CompareTo(a.LevelDb));
	/// Nearest first.
	public RTAGroup SortByDistance() => Sorted((a, b) => a.Distance.CompareTo(b.Distance));
	/// Least muffled first.
	public RTAGroup SortByMuffled() => Sorted((a, b) => a.Muffled.CompareTo(b.Muffled));
	public RTAGroup Sort(Comparison<RCGIRTAHearing> by) => Sorted(by);

	// ---------------------------------------------------------------- filtered

	/// Heard louder than this (LevelDb, dB).
	public RTAGroup LouderThan(float db) => Where(h => h.LevelDb > db);
	/// No farther than this, metres.
	public RTAGroup Within(float metres) => Where(h => h.Distance <= metres);
	/// Nothing in between (Clear).
	public RTAGroup ClearOnly() => Where(h => h.Clear);
	/// In the same room as the one hearing (Apart below a half).
	public RTAGroup SameRoom() => Where(h => h.Apart < 0.5f);
	/// In another room.
	public RTAGroup OtherRooms() => Where(h => h.Apart >= 0.5f);
	/// At most this muffled (Muffled, 0..1).
	public RTAGroup MuffledAtMost(float muffled) => Where(h => h.Muffled <= muffled);
	public RTAGroup InGroup(StringName group) => Where(h => GodotObject.IsInstanceValid(h.Player) && h.Player.IsInGroup(group));
	public RTAGroup WithMeta(StringName meta) => Where(h => GodotObject.IsInstanceValid(h.Player) && h.Player.HasMeta(meta));
	/// The first `count` (after a sort: the loudest, the nearest...).
	public RTAGroup Take(int count) => new(All[..Math.Clamp(count, 0, All.Length)]);
	public RTAGroup Where(Func<RCGIRTAHearing, bool> keep) => new(Array.FindAll(All, h => keep(h)));

	public IEnumerator<RCGIRTAHearing> GetEnumerator() => ((IEnumerable<RCGIRTAHearing>)All).GetEnumerator();
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

	private RCGIRTAHearing? Best(Func<RCGIRTAHearing, RCGIRTAHearing, bool> better)
	{
		if (All.Length == 0)
			return null;
		RCGIRTAHearing best = All[0];
		for (int i = 1; i < All.Length; i++)
			if (better(All[i], best))
				best = All[i];
		return best;
	}

	private RTAGroup Sorted(Comparison<RCGIRTAHearing> by)
	{
		var copy = (RCGIRTAHearing[])All.Clone();
		Array.Sort(copy, by);
		return new(copy);
	}
}
