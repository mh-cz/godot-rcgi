using Godot;
using System;
using System.Collections.Generic;

/// Camera-following regions (RCGIVolume.FollowCamera) scroll in place: each cascade level keeps itself
/// centred on the camera by moving in whole bricks. Probe data never moves - storage is wrapped
/// (Entry.Wrap; rc_common c_probe_index) - so only the bricks that now cover new ground are redone:
/// level-0 probes there are placed again (and traced once they come on), coarser bricks re-traced.
/// Everything else keeps its light. Cost follows how far the camera moves, not the volume's size.
public partial class RCGIManager
{
	private bool _hasScrolling;
	private bool _scrollTablesDirty;
	private long _lastScrollTicks = long.MinValue / 2; // last time a level scrolled (Stopwatch; ReadBrickChanges)

	/// Logical probe (0,0,0)'s world grid coords (this level's spacing) for a level of `counts` probes
	/// centred on `center`: whole bricks, so the wrap moves by whole bricks.
	private static Vector3I ScrollBase(Vector3 center, float s, Vector3I counts)
	{
		Vector3 b = center / s - (Vector3)counts * 0.5f;
		return new Vector3I(Mathf.RoundToInt(b.X / BrickSize), Mathf.RoundToInt(b.Y / BrickSize),
			Mathf.RoundToInt(b.Z / BrickSize)) * BrickSize;
	}

	/// Main thread (RCGI.ShowCameraVolumes): the camera-following regions' boxes where they are now, with
	/// their probe spacing - as of the last frame's work (copied before the next one starts).
	public void CameraVolumeBoxes(List<(Aabb Box, float Spacing)> into)
	{
		into.Clear();
		lock (_cameraBoxes)
			into.AddRange(_cameraBoxes);
	}

	private readonly List<(Aabb Box, float Spacing)> _cameraBoxes = [];

	/// Main thread, while the worker is idle (CaptureInputs).
	private void CopyCameraBoxes()
	{
		lock (_cameraBoxes)
		{
			_cameraBoxes.Clear();
			foreach (RegionInfo r in _regions)
				if (r.Scrolls)
					_cameraBoxes.Add((new Aabb(r.Min, r.Max - r.Min), r.Spacing));
		}
	}

	/// A scrolling region's box: its level-0 probes' cells.
	private void SetScrollBounds(RegionInfo r)
	{
		Entry e0 = _entries[r.FirstEntry];
		r.Min = e0.Origin - Vector3.One * (0.5f * e0.Spacing);
		r.Max = r.Min + (Vector3)e0.Counts * e0.Spacing;
	}

	/// Every frame, before change detection: each level of a camera-following region whose centre is
	/// more than 3/4 of a brick from the camera (on some axis) moves to the camera; the wider margin keeps
	/// it from stepping back and forth at a brick boundary.
	private void ScrollRegions()
	{
		if (!_hasScrolling || _inCam is not Vector3 p)
			return;
		foreach (RegionInfo r in _regions)
		{
			if (!r.Scrolls)
				continue;
			bool moved = false;
			for (int l = 0; l < Cascades; l++)
			{
				int ei = r.FirstEntry + l;
				Entry e = _entries[ei];
				Vector3 centre = ((Vector3)e.Base + (Vector3)e.Counts * 0.5f) * e.Spacing;
				Vector3 off = (p - centre).Abs();
				float limit = 0.75f * BrickSize * e.Spacing;
				if (off.X <= limit && off.Y <= limit && off.Z <= limit)
					continue;
				Vector3I target = ScrollBase(p, e.Spacing, e.Counts);
				if (target == e.Base)
					continue;
				ScrollEntry(ei, target);
				moved = true;
			}
			if (!moved)
				continue;
			_lastScrollTicks = System.Diagnostics.Stopwatch.GetTimestamp();
			SetScrollBounds(r);
			RelinkRegion(r);
			_scrollTablesDirty = true;
		}
		if (_scrollTablesDirty)
		{
			_scrollTablesDirty = false;
			UploadScrollTables();
		}
	}

	/// Moves entry ei so logical probe (0,0,0) is at world grid coords newBase. Returns the new ground
	/// its moved bricks now cover (null if none moved).
	private Aabb? ScrollEntry(int ei, Vector3I newBase)
	{
		Entry e = _entries[ei];
		Vector3I nb = e.BrickCounts;
		Vector3I oldB = e.Base / BrickSize, newB = newBase / BrickSize;
		e.Base = newBase;
		e.Wrap = PosMod(newBase, e.Counts);
		e.Origin = (Vector3)newBase * e.Spacing;
		_entries[ei] = e;
		foreach (Brick b in _bricksByEntry[ei])
			b.Neighbours = null; // neighbours by position change at the wrap seam

		Aabb? area = null;
		bool probesOff = false;
		for (int z = 0; z < nb.Z; z++)
		for (int y = 0; y < nb.Y; y++)
		for (int x = 0; x < nb.X; x++)
		{
			var sb = new Vector3I(x, y, z);
			// The world brick this storage brick holds: the one in [B, B + nb) that wraps onto it.
			Vector3I before = oldB + PosMod(sb - oldB, nb), after = newB + PosMod(sb - newB, nb);
			if (before == after)
				continue;
			Aabb box = BrickBounds(e, sb);
			area = area?.Merge(box) ?? box;
			if (!_brickAt[ei].TryGetValue(sb, out Brick b))
				continue;
			MoveInHash(b, box);
			b.ScrollNew = true;
			b.ScrollTicks = System.Diagnostics.Stopwatch.GetTimestamp();
			// Its bounce wake list is rebuilt where it is now. Other bricks' lists are left as they are
			// (rebuilding every list near the move cost tens of ms per scroll): one near where it left may
			// wake it needlessly, one near where it arrived doesn't wake it for bounce changes until that
			// list is rebuilt - it was just traced in full, and in a static world those are rare.
			b.Wakes = null;
			if (e.Level == 0)
			{
				// New ground: its probes are placed again (queued below) and come on from there.
				foreach (int i in b.Probes)
				{
					int gp = e.PdOffset + i;
					_freeSlots.Push(SlotOf(gp));
					_pendingProbes.Remove(gp);
					for (int k = 0; k < 4; k++)
						_probeData[gp * 4 + k] = 0f;
					_brickOfProbe[ei][i] = null;
					ActiveProbes0--;
				}
				probesOff |= b.Probes.Length > 0;
				b.Probes = [];
				b.Cost = 0;
			}
			else
			{
				_markingScroll = true;
				MarkBrick(b, ModeFull);
				_markingScroll = false;
				if (!e.IsTop)
					foreach (int i in b.Probes)
						EnqueueMask(ei, i); // its own merge masks, at the new place
			}
		}
		if (area is not Aabb changed)
			return null;
		if (e.Level == 0)
		{
			AddPlacementDirty(changed, geometry: false); // placed (and lit) like probes coming on (masks too)
			CheckRePlaceRelevance(ei);
		}
		else
		{
			// The level below merges from these probes: masks of its probes that can reach them. (Not
			// EnqueueMaskRegion: no geometry changed, so nothing else needs them - and its margin, the
			// coarse levels' ray reach, re-queued most of the region every scroll.)
			int li = ei - 1;
			GridRange(_entries[li], changed.Grow(e.Spacing * 1.75f), i => EnqueueMask(li, i));
		}
		if (probesOff)
		{
			_workListCapacity = 0;
			foreach (Brick b in _bricks)
				_workListCapacity += b.Probes.Length;
			UploadProbeData();
		}
		return changed;
	}

	private void MoveInHash(Brick b, Aabb box)
	{
		_brickHash.Remove(b);
		b.Bounds = box;
		_brickHash.Add(b);
	}

	/// After a scroll: which lower bricks merge from each coarser brick (LinkBricks' rule) - the levels
	/// moved independently. A coarse brick nothing merges from any more isn't updated (BuildWorkList).
	private void RelinkRegion(RegionInfo r)
	{
		var below = new List<Brick>();
		for (int l = 1; l < Cascades; l++)
		{
			int ui = r.FirstEntry + l, li = ui - 1;
			Entry u = _entries[ui], lo = _entries[li];
			Vector3 o = lo.Origin - Vector3.One * (0.5f * lo.Spacing);
			float size = BrickSize * lo.Spacing;
			Vector3I last = lo.BrickCounts - Vector3I.One;
			foreach (Brick ub in _bricksByEntry[ui])
			{
				Aabb reach = ub.Bounds.Grow(u.Spacing);
				Vector3I a = ((Vector3I)((reach.Position - o) / size).Floor()).Clamp(Vector3I.Zero, last);
				Vector3I c = ((Vector3I)((reach.End - o) / size).Floor()).Clamp(Vector3I.Zero, last);
				below.Clear();
				for (int z = a.Z; z <= c.Z; z++)
				for (int y = a.Y; y <= c.Y; y++)
				for (int x = a.X; x <= c.X; x++)
					if (_brickAt[li].TryGetValue(lo.StorageBrick(new Vector3I(x, y, z)), out Brick lb) && lb.Bounds.Intersects(reach))
						below.Add(lb);
				ub.Below = below.ToArray();
			}
		}
	}

	/// The cascade table (origins, wraps) and region tables (boxes, level-0 wraps) after a scroll: to the
	/// compute passes and the materials, in this frame.
	private void UploadScrollTables()
	{
		byte[] cascades = RCGI.ToBytes(PackEntries()), regions = RCGI.ToBytes(PackRegionBuffer());
		RenderThread(() =>
		{
			if (_rd == null || !_cascadeBuffer.IsValid)
				return;
			_rd.BufferUpdate(_cascadeBuffer, 0, (uint)cascades.Length, cascades);
			_rd.BufferUpdate(_regionBuffer, 0, (uint)regions.Length, regions);
		});
		float[] texels = PackRegionTexture();
		Array.Clear(_regionTable);
		Array.Copy(texels, _regionTable, Math.Min(texels.Length, _regionTable.Length));
		float[] table = (float[])_regionTable.Clone();
		if (Active)
			OnMain(() => _scene.SetMaterialParam(RCGISN.rc_region_table, table));
	}
}
