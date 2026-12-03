using Godot;
using System;

/// Texture sizing for a screen effect drawn by several cameras into the same textures (RCGIScreenGi,
/// RCGIContactShadows): the textures must hold the biggest view. The render thread reports each view's
/// sizes (Need), the main thread decides once per frame (Take): grow at once when a view didn't fit,
/// shrink only after every view has been smaller for a while (a big view went away, or the window shrank).
/// Two sizes per effect: A and B (e.g. low-res and full-res).
public sealed class RCGIViewSizes
{
	private readonly object _lock = new();
	private Vector2I _a, _b; // biggest needed since the last Take
	private Vector2I _winA, _winB; // biggest needed in the current shrink window
	private bool _tooSmall;
	private int _smallerFrames;
	private const int ShrinkAfter = 120;

	/// Render thread: a view of these sizes is drawn; fits = the current textures hold it.
	public void Need(Vector2I a, Vector2I b, bool fits)
	{
		lock (_lock)
		{
			_a = Max(_a, a);
			_b = Max(_b, b);
			_tooSmall |= !fits;
		}
	}

	/// Main thread, once per frame: the sizes to make the textures now, or null to keep them.
	public (Vector2I A, Vector2I B)? Take(Vector2I curA, Vector2I curB, bool exist)
	{
		Vector2I a, b;
		bool grow;
		lock (_lock)
		{
			(a, b, grow) = (_a, _b, _tooSmall);
			_a = _b = Vector2I.Zero;
			_tooSmall = false;
		}
		if (b == Vector2I.Zero && a == Vector2I.Zero)
			return null; // nothing drawn since the last call
		_winA = Max(_winA, a);
		_winB = Max(_winB, b);
		if (!exist || grow)
		{
			_smallerFrames = 0;
			var want = exist ? (Max(_winA, curA), Max(_winB, curB)) : (_winA, _winB);
			_winA = _winB = Vector2I.Zero;
			return want;
		}
		if (_winA == curA && _winB == curB)
		{
			_smallerFrames = 0;
			_winA = _winB = Vector2I.Zero;
			return null;
		}
		if (++_smallerFrames < ShrinkAfter)
			return null;
		_smallerFrames = 0;
		var shrink = (_winA, _winB);
		_winA = _winB = Vector2I.Zero;
		return shrink;
	}

	public static Vector2I Max(Vector2I a, Vector2I b) => new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
}
