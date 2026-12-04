using Godot;
using System;
using System.Collections.Generic;

/// Streaming without rebuilds: regions (RCGIVolume) come and go in the running GI (ChangeLayout).
///
/// A region added gets free cascade entries, a range of global level-0 probes, merge-link and brick-table
/// space, all from allocators that reuse what removed regions gave back (the GPU buffers grow when they
/// run out). It starts with every probe off and is queued for probe placement like any changed area: the
/// re-place (StartRePlace / ApplyRePlace, on a background task) turns its probes on, which adds their
/// bricks and the coarser bricks they merge from, atlas slots, visibility maps and merge masks. Probes
/// come on pending (not sampled until merged), so the region fades in brick by brick while the rest of
/// the GI keeps lighting. A region removed gives everything back; materials fall back to the regions
/// still covering its area, and bricks whose rays reached it re-sample their bounce light.
public partial class RCGIManager
{
	/// First-fit allocator over [0, End): ranges handed back are reused, End grows when none fits.
	private sealed class RangeAlloc
	{
		public int End;
		private readonly List<(int Start, int Length)> _free = [];

		public RangeAlloc(int used) => End = used;

		public int Alloc(int n)
		{
			for (int k = 0; k < _free.Count; k++)
			{
				var (start, length) = _free[k];
				if (length < n)
					continue;
				if (length == n)
					_free.RemoveAt(k);
				else
					_free[k] = (start + n, length - n);
				return start;
			}
			int at = End;
			End += n;
			return at;
		}

		public void Free(int start, int n)
		{
			if (n <= 0)
				return;
			int k = 0;
			while (k < _free.Count && _free[k].Start < start)
				k++;
			_free.Insert(k, (start, n));
			// Merge with the neighbours, and give the tail back to End.
			if (k + 1 < _free.Count && _free[k].Start + _free[k].Length == _free[k + 1].Start)
			{
				_free[k] = (_free[k].Start, _free[k].Length + _free[k + 1].Length);
				_free.RemoveAt(k + 1);
			}
			if (k > 0 && _free[k - 1].Start + _free[k - 1].Length == _free[k].Start)
			{
				_free[k - 1] = (_free[k - 1].Start, _free[k - 1].Length + _free[k].Length);
				_free.RemoveAt(k);
				k--;
			}
			if (_free[k].Start + _free[k].Length == End)
			{
				End = _free[k].Start;
				_free.RemoveAt(k);
			}
		}
	}

	private RangeAlloc _pdAlloc, _linkAlloc, _tableAlloc;
	private readonly Stack<int> _freeEntryBlocks = new(); // first entries of removed regions' Cascades entries
	private readonly Stack<int> _freeLevel0Slots = new(); // _level0Bricks / brick change slots
	private readonly Dictionary<long, Stack<long>> _freeRays = []; // ray blocks of removed bricks, by length
	private int _brickChangeCap; // level-0 brick slots the brick change buffer holds
	private readonly List<List<RegionInfo>> _layoutRequests = [];

	/// After the start-up layout: the allocators start with everything it used.
	private void InitAllocators()
	{
		_pdAlloc = new RangeAlloc(ProbeCount0);
		int links = 0, table = 0;
		foreach (Entry e in _entries)
		{
			if (!e.IsTop)
				links += e.ProbeCount;
			Vector3I nb = e.BrickCounts;
			table += nb.X * nb.Y * nb.Z;
		}
		_linkAlloc = new RangeAlloc(links);
		_tableAlloc = new RangeAlloc(table);
		_brickChangeCap = 1;
		foreach (Entry e in _entries)
			if (e.Level == 0)
				_brickChangeCap += e.BrickCounts.X * e.BrickCounts.Y * e.BrickCounts.Z;
	}

	/// Whether layout changes can be applied in place (else RCGI rebuilds, as before).
	public bool CanChangeLayout => _gpuReady && _layoutOk && !_frozen && Layout != null && _pdAlloc != null;

	/// Streaming (main thread): the volumes to have and their boxes. Volumes no longer wanted (or whose box
	/// changed) are removed and new ones added, on the GI's next frame.
	public void ChangeLayout(Dictionary<RCGIVolume, Aabb> wanted)
	{
		// Described here (node properties are read on the main thread), applied by the worker.
		var regions = new List<RegionInfo>();
		foreach (var (v, box) in wanted)
			if (IsInstanceValid(v))
				regions.Add(new RegionInfo { Node = v, Name = v.Name, Priority = v.Priority, Min = box.Position, Max = box.End,
					Spacing = v.ProbeSpacing, Blend = v.BlendDistance, Scrolls = v.FollowCamera, Box = box });
		lock (_layoutRequests)
			_layoutRequests.Add(regions);
		Layout = wanted;
		BuiltVolumes.Clear();
		BuiltVolumes.UnionWith(wanted.Keys);
	}

	/// Worker: the latest requested layout, applied (removals first: their space is reused).
	private void ApplyLayoutRequests()
	{
		var wanted = new Dictionary<RCGIVolume, RegionInfo>();
		lock (_layoutRequests)
		{
			if (_layoutRequests.Count == 0)
				return;
			foreach (RegionInfo r in _layoutRequests[^1])
				wanted[r.Node] = r;
			_layoutRequests.Clear();
		}
		var have = new Dictionary<RCGIVolume, RegionInfo>();
		foreach (RegionInfo r in _regions)
			have[r.Node] = r;
		int removed = 0, added = 0;
		foreach (var (v, r) in have)
			if (!wanted.TryGetValue(v, out RegionInfo w) || !r.Box.Position.IsEqualApprox(w.Box.Position) || !r.Box.Size.IsEqualApprox(w.Box.Size))
			{
				if (r.Scrolls && wanted.ContainsKey(v))
					continue; // a camera volume's box is where it scrolled to
				RemoveRegion(r);
				removed++;
			}
		foreach (var (v, w) in wanted)
		{
			if (have.TryGetValue(v, out RegionInfo r) && _regions.Contains(r))
				continue;
			if (_regions.Count >= MaxRegions)
			{
				GD.PushWarning($"RC: at most {MaxRegions} volumes can be loaded at once; {w.Name} is left out.");
				continue;
			}
			AddRegion(w);
			added++;
		}
		if (removed + added == 0)
			return;
		UploadLayout();
		RCGILog.Info($"RC: streaming: {added} volumes added, {removed} removed in place ({_regions.Count} loaded: " +
			$"{string.Join(", ", _regions.ConvertAll(r => r.Name))})");
	}

	private void AddRegion(RegionInfo region)
	{
		Entry[] made = MakeEntries(region);
		int first = AllocEntryBlock();
		region.FirstEntry = first;
		int pd = _pdAlloc.Alloc(made[0].ProbeCount);
		EnsureProbeCapacity(_pdAlloc.End);
		for (int l = 0; l < Cascades; l++)
		{
			Entry e = made[l];
			int ei = first + l;
			e.Region = -1;
			e.Upper = e.IsTop ? -1 : ei + 1;
			e.PdOffset = l == 0 ? pd : 0;
			e.LinkOffset = e.IsTop ? 0 : _linkAlloc.Alloc(e.ProbeCount);
			Vector3I nb = e.BrickCounts;
			e.BrickOffset = _tableAlloc.Alloc(nb.X * nb.Y * nb.Z);
			e.ScrollEpoch = _entries[ei].ScrollEpoch + 1; // placement started for the slot's last region is stale
			_entries[ei] = e;
			_bricksByEntry[ei] = [];
			_brickAt[ei] = [];
			_brickOfProbe[ei] = new Brick[e.ProbeCount];
			_maskQueue[ei] = e.IsTop ? null : new Queue<int>();
			_maskPending[ei] = e.IsTop ? null : new byte[e.ProbeCount];
		}
		EnsureLinkCapacity(_linkAlloc.End);
		EnsureTableCapacity(_tableAlloc.End);
		for (int l = 0; l < Cascades; l++)
		{
			Entry e = _entries[first + l];
			Vector3I nb = e.BrickCounts;
			Array.Clear(_brickTable, e.BrickOffset, nb.X * nb.Y * nb.Z);
			if (!e.IsTop)
				FillLinks(e.LinkOffset, e.ProbeCount); // "all visible" until its masks are computed
		}
		Array.Clear(_probeData, pd * 4, made[0].ProbeCount * 4);
		Array.Fill(_brickOfSlots, 0xFFFFFFFFu, pd, made[0].ProbeCount);
		int at = 0;
		while (at < _regions.Count && (_regions[at].Priority > region.Priority
			|| (_regions[at].Priority == region.Priority && _regions[at].Spacing <= region.Spacing)))
			at++;
		_regions.Insert(at, region);
		if (region.Scrolls)
		{
			SetScrollBounds(region);
			_hasScrolling = true;
		}
		UpdateLevelExtent();
		// Its probes are placed (and come on) like probes around a change: on the re-place task.
		AddPlacementDirty(new Aabb(region.Min, region.Max - region.Min), geometry: false);
	}

	private void RemoveRegion(RegionInfo region)
	{
		int first = region.FirstEntry;
		Entry e0 = _entries[first];
		var gone = new HashSet<Brick>();
		for (int l = 0; l < Cascades; l++)
		{
			int ei = first + l;
			foreach (Brick b in _bricksByEntry[ei])
			{
				FreeBrick(b);
				gone.Add(b);
			}
		}
		_bricks.RemoveAll(gone.Contains);
		for (int i = 0; i < e0.ProbeCount; i++)
		{
			int gp = e0.PdOffset + i;
			if (_probeData[gp * 4 + 3] > 0.5f)
			{
				_freeSlots.Push(SlotOf(gp));
				ActiveProbes0--;
			}
			_pendingProbes.Remove(gp);
			_visPending[gp] = false;
		}
		Array.Clear(_probeData, e0.PdOffset * 4, e0.ProbeCount * 4);
		Array.Fill(_brickOfSlots, 0xFFFFFFFFu, e0.PdOffset, e0.ProbeCount);
		_pdAlloc.Free(e0.PdOffset, e0.ProbeCount);
		for (int l = 0; l < Cascades; l++)
		{
			int ei = first + l;
			Entry e = _entries[ei];
			if (!e.IsTop)
				_linkAlloc.Free(e.LinkOffset, e.ProbeCount);
			Vector3I nb = e.BrickCounts;
			Array.Clear(_brickTable, e.BrickOffset, nb.X * nb.Y * nb.Z);
			_tableAlloc.Free(e.BrickOffset, nb.X * nb.Y * nb.Z);
			// Dead until reused: no probes, no level above (every loop over entries skips it).
			_entries[ei] = new Entry { Upper = -1, ScrollEpoch = e.ScrollEpoch + 1, Level = l };
			_bricksByEntry[ei] = [];
			_brickAt[ei] = [];
			_brickOfProbe[ei] = [];
			_maskQueue[ei] = null;
			_maskPending[ei] = null;
		}
		_freeEntryBlocks.Push(first);
		_regions.Remove(region);
		_hasScrolling = _regions.Exists(r => r.Scrolls);
		UpdateLevelExtent();
		var box = new Aabb(region.Min, region.Max - region.Min);
		// Bounce wake lists that may name its bricks are rebuilt; rays that hit inside it looked up its light.
		float reach = Mathf.Max(BounceWakeDistance, 0f);
		_brickHash.Query(box.Grow(reach + 2f * e0.Spacing), n => n.Wakes = null);
		MarkChanged(box, ModeBounce);
		_workListCapacity = 0;
		foreach (Brick b in _bricks)
			_workListCapacity += b.Probes.Length;
		UploadProbeData();
		UploadBrickTables();
	}

	/// A removed region's brick: its rays, level-0 slot and spatial-hash place given back.
	private void FreeBrick(Brick b)
	{
		Entry e = _entries[b.Entry];
		Vector3I nb = e.BrickCounts;
		long rays = (long)BrickProbeSlots(e, b.Coord) * e.Dirs;
		long start = _brickTable[e.BrickOffset + b.Coord.X + nb.X * (b.Coord.Y + nb.Y * b.Coord.Z)];
		if (!_freeRays.TryGetValue(rays, out Stack<long> stack))
			_freeRays[rays] = stack = new Stack<long>();
		stack.Push(start);
		_brickHash.Remove(b);
		if (b.Level0Slot >= 0)
		{
			_level0Bricks[b.Level0Slot] = null;
			_freeLevel0Slots.Push(b.Level0Slot);
			b.Level0Slot = -1;
		}
		b.Pending = 0;
		b.Changed = false;
	}

	/// Ray storage for a new brick: a removed brick's block of the same length, else the end of the pool.
	/// -1 past the pool's limit.
	private long AllocRays(long rays)
	{
		if (_freeRays.TryGetValue(rays, out Stack<long> stack) && stack.Count > 0)
			return stack.Pop();
		if (TotalRays + rays >= (1L << 30) - 1)
			return -1;
		long at = TotalRays;
		TotalRays += rays;
		return at;
	}

	/// A level-0 brick's slot in _level0Bricks and the brick change buffer (grown when full).
	private int AllocLevel0Slot(Brick b)
	{
		int slot;
		if (_freeLevel0Slots.Count > 0)
		{
			slot = _freeLevel0Slots.Pop();
			_level0Bricks[slot] = b;
		}
		else
		{
			slot = _level0Bricks.Count;
			_level0Bricks.Add(b);
		}
		if (_level0Bricks.Count > _brickChangeCap)
		{
			int oldCap = _brickChangeCap, newCap = _brickChangeCap = Math.Max(_level0Bricks.Count, oldCap * 3 / 2);
			RenderThread(() =>
			{
				if (_rd == null || !_brickChangeBuffer.IsValid)
					return;
				ResizeBuffer(ref _brickChangeBuffer, oldCap * 4L, newCap * 4L, 0);
				CreateUniformSets();
			});
		}
		return slot;
	}

	private int AllocEntryBlock()
	{
		if (_freeEntryBlocks.Count > 0)
			return _freeEntryBlocks.Pop();
		int first = _entries.Length, n = first + Cascades;
		Array.Resize(ref _entries, n);
		for (int ei = first; ei < n; ei++)
			_entries[ei] = new Entry { Upper = -1, Level = ei - first };
		Array.Resize(ref _bricksByEntry, n);
		Array.Resize(ref _brickAt, n);
		Array.Resize(ref _brickOfProbe, n);
		Array.Resize(ref _maskQueue, n);
		Array.Resize(ref _maskPending, n);
		return first;
	}

	private void UpdateLevelExtent()
	{
		if (_regions.Count == 0)
			return;
		var all = new Aabb(_regions[0].Min, _regions[0].Max - _regions[0].Min);
		foreach (RegionInfo r in _regions)
			all = all.Merge(new Aabb(r.Min, r.Max - r.Min));
		_levelExtent = all.Size.Length();
	}

	// ---------------------------------------------------------------- growing the per-probe storage

	/// Global level-0 probes [0, needed) fit: the CPU arrays and the GPU buffers / texture indexed by them
	/// grow (contents kept, the rest zero / no brick).
	private void EnsureProbeCapacity(int needed)
	{
		int cap = _probeData.Length / 4;
		ProbeCount0 = Math.Max(ProbeCount0, needed);
		if (needed <= cap)
			return;
		int rows = (Math.Max(needed, cap * 3 / 2) + ProbeDataWidth - 1) / ProbeDataWidth;
		int newCap = rows * ProbeDataWidth, oldCap = cap;
		Array.Resize(ref _probeData, newCap * 4);
		Array.Resize(ref _probeDataSent, newCap * 4);
		Array.Resize(ref _visPending, newCap);
		int oldSlots = _brickOfSlots.Length;
		Array.Resize(ref _brickOfSlots, newCap);
		Array.Fill(_brickOfSlots, 0xFFFFFFFFu, oldSlots, newCap - oldSlots);
		RenderThread(() =>
		{
			if (_rd == null || !_probeDataBuffer.IsValid)
				return;
			ResizeBuffer(ref _probeDataBuffer, oldCap * 16L, newCap * 16L, 0);
			ResizeBuffer(ref _blurCacheBuffer, oldCap * 4L, newCap * 4L, 0);
			ResizeBuffer(ref _brickOfProbeBuffer, oldCap * 4L, newCap * 4L, 0xFF);
			Rid tex = _rd.TextureCreate(ProbeTextureFormat(newCap / ProbeDataWidth, staging: false), new RDTextureView(),
				[new byte[newCap * 16]]);
			_rd.TextureCopy(_probeTex, tex, Vector3.Zero, Vector3.Zero, new Vector3(ProbeDataWidth, oldCap / ProbeDataWidth, 1), 0, 0, 0, 0);
			_probeDataTexture.TextureRdRid = tex;
			_rd.FreeRid(_probeTex);
			_probeTex = tex;
			CreateUniformSets();
		});
	}

	private void EnsureLinkCapacity(int needed)
	{
		if (needed <= _linkCount)
			return;
		int oldCap = _linkCount, newCap = _linkCount = Math.Max(needed, oldCap * 3 / 2);
		RenderThread(() =>
		{
			if (_rd == null || !_linkBuffer.IsValid)
				return;
			ResizeBuffer(ref _linkBuffer, oldCap * 4L, newCap * 4L, 0xFF);
			CreateUniformSets();
		});
	}

	private void EnsureTableCapacity(int needed)
	{
		if (needed <= _brickTable.Length)
			return;
		int oldCap = _brickTable.Length, newCap = Math.Max(needed, oldCap * 3 / 2);
		Array.Resize(ref _brickTable, newCap);
		RenderThread(() =>
		{
			if (_rd == null || !_brickRayBuffer.IsValid)
				return;
			ResizeBuffer(ref _brickRayBuffer, oldCap * 4L, newCap * 4L, 0);
			CreateUniformSets();
		});
	}

	/// Merge links [offset, offset + count) set to "all visible" (until the probes' masks are computed).
	private void FillLinks(int offset, int count)
	{
		RenderThread(() =>
		{
			if (_rd != null && _linkBuffer.IsValid)
				_rd.BufferUpdate(_linkBuffer, (uint)(offset * 4), (uint)(count * 4), Filled(count * 4, 0xFF));
		});
	}

	/// Render thread: `buffer` replaced by one of newBytes, the first oldBytes copied, the rest `fill`.
	private void ResizeBuffer(ref Rid buffer, long oldBytes, long newBytes, byte fill)
	{
		Rid nb = fill == 0 ? _rd.StorageBufferCreate((uint)newBytes) : _rd.StorageBufferCreate((uint)newBytes, Filled((int)newBytes, fill));
		if (fill == 0)
			_rd.BufferClear(nb, 0, (uint)newBytes);
		if (buffer.IsValid)
		{
			_rd.BufferCopy(buffer, nb, 0, 0, (uint)Math.Min(oldBytes, newBytes));
			_rd.FreeRid(buffer);
		}
		buffer = nb;
	}

	/// The brick ray table and level-0 probe -> brick map, whole, to the GPU.
	private void UploadBrickTables()
	{
		byte[] table = UintBytes(_brickTable), brickOf = UintBytes(_brickOfSlots);
		RenderThread(() =>
		{
			if (_rd == null || !_brickRayBuffer.IsValid)
				return;
			_rd.BufferUpdate(_brickRayBuffer, 0, (uint)table.Length, table);
			_rd.BufferUpdate(_brickOfProbeBuffer, 0, (uint)brickOf.Length, brickOf);
		});
	}

	/// Cascade and region tables (compute passes: sized for MaxRegions at start) and the materials' region
	/// table and count, after regions came or went.
	private void UploadLayout()
	{
		UploadBrickTables();
		UploadProbeData();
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
		int count = _regions.Count;
		if (Active)
			OnMain(() =>
			{
				_scene.SetMaterialParam(RCGISN.rc_region_table, table);
				_scene.SetMaterialParam(RCGISN.rc_region_count, count);
			});
	}
}
