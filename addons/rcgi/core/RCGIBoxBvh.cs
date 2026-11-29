using Godot;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;

/// Binned-SAH BVH builder over AABBs for core/rcgi_geometry.comp. Used for the top level over boxes + mesh
/// instances (rebuilt when primitives come or go, refitted when they only move) and for
/// each mesh surface's triangles (RCGIMeshBlas, once at load).
///
/// Nodes are written depth-first: an inner node's first child is the next node and Skip is the node
/// after its subtree, so the GPU walks it without a stack. Leaves reference a contiguous range of the
/// item order this returns (bvh_prims for the top level; triangles are stored in that order).
public static class RCGIBoxBvh
{
	public const int NodeStride = 32; // bytes: vec3 lo, uint skip, vec3 hi, uint leaf
	public const int MaxNodes = 2 * RCGIScene.MaxPrimitives; // top level

	/// Leaves hold at most this many boxes when a split is possible (box tests are cheap next to the
	/// memory traffic of a node visit, so small leaves are fine but 1 is wasteful).
	private const int MaxLeafSize = 4;
	private const int Bins = 12;
	/// AABB padding (m) so float error in the slab test never culls a grazing hit.
	private const float Pad = 1e-3f;

	private struct Node
	{
		public Vector3 Lo, Hi;
		public uint Skip, Leaf;
	}

	/// Builds the BVH over `lo`/`hi` (one world AABB per box). Returns the node buffer bytes and fills
	/// `order` with the box index for each GPU box slot.
	public static byte[] Build(Vector3[] lo, Vector3[] hi, int[] order)
	{
		int n = lo.Length;
		if (n == 0)
			return [];

		var builder = new Builder(lo, hi, order);
		builder.BuildRange(0, n);
		List<Node> nodes = builder.Nodes;

		var bytes = new byte[nodes.Count * NodeStride];
		Span<byte> all = bytes;
		for (int i = 0; i < nodes.Count; i++)
		{
			Span<byte> s = all.Slice(i * NodeStride, NodeStride);
			Node node = nodes[i];
			BinaryPrimitives.WriteSingleLittleEndian(s, node.Lo.X);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(4), node.Lo.Y);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(8), node.Lo.Z);
			BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(12), node.Skip);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(16), node.Hi.X);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(20), node.Hi.Y);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(24), node.Hi.Z);
			BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(28), node.Leaf);
		}
		return bytes;
	}

	/// Recomputes the bounds of a BVH made by Build after its primitives moved (same primitives, same
	/// leaves): leaves from their primitives, inner nodes from their two children (both have higher
	/// indices, so one backward pass does it). `primOrder` = the int32 primitive index per leaf entry;
	/// lo / hi are indexed by primitive. Returns a new buffer (the old one may still be uploading).
	public static byte[] Refit(byte[] nodes, byte[] primOrder, Vector3[] lo, Vector3[] hi)
	{
		var bytes = (byte[])nodes.Clone();
		Span<byte> all = bytes;
		int count = bytes.Length / NodeStride;
		for (int i = count - 1; i >= 0; i--)
		{
			Span<byte> s = all.Slice(i * NodeStride, NodeStride);
			uint leaf = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(28));
			float lx = float.PositiveInfinity, ly = lx, lz = lx, hx = float.NegativeInfinity, hy = hx, hz = hx;
			if (leaf != 0)
			{
				int first = (int)(leaf >> 8), n = (int)(leaf & 0xFF);
				for (int k = first; k < first + n; k++)
				{
					int p = BinaryPrimitives.ReadInt32LittleEndian(primOrder.AsSpan(k * 4));
					Vector3 a = lo[p], b = hi[p];
					lx = MathF.Min(lx, a.X); ly = MathF.Min(ly, a.Y); lz = MathF.Min(lz, a.Z);
					hx = MathF.Max(hx, b.X); hy = MathF.Max(hy, b.Y); hz = MathF.Max(hz, b.Z);
				}
			}
			else
			{
				int c1 = i + 1;
				int c2 = (int)BinaryPrimitives.ReadUInt32LittleEndian(all.Slice(c1 * NodeStride + 12));
				for (int side = 0; side < 2; side++)
				{
					Span<byte> cs = all.Slice((side == 0 ? c1 : c2) * NodeStride, NodeStride);
					lx = MathF.Min(lx, BinaryPrimitives.ReadSingleLittleEndian(cs));
					ly = MathF.Min(ly, BinaryPrimitives.ReadSingleLittleEndian(cs.Slice(4)));
					lz = MathF.Min(lz, BinaryPrimitives.ReadSingleLittleEndian(cs.Slice(8)));
					hx = MathF.Max(hx, BinaryPrimitives.ReadSingleLittleEndian(cs.Slice(16)));
					hy = MathF.Max(hy, BinaryPrimitives.ReadSingleLittleEndian(cs.Slice(20)));
					hz = MathF.Max(hz, BinaryPrimitives.ReadSingleLittleEndian(cs.Slice(24)));
				}
			}
			BinaryPrimitives.WriteSingleLittleEndian(s, lx);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(4), ly);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(8), lz);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(16), hx);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(20), hy);
			BinaryPrimitives.WriteSingleLittleEndian(s.Slice(24), hz);
		}
		return bytes;
	}

	/// World AABB of a box whose local unit cube [-0.5, 0.5]^3 maps to world by `localToWorld`.
	public static void BoxBounds(Transform3D localToWorld, out Vector3 lo, out Vector3 hi)
	{
		Basis b = localToWorld.Basis;
		var half = 0.5f * new Vector3(
			Mathf.Abs(b.X.X) + Mathf.Abs(b.Y.X) + Mathf.Abs(b.Z.X),
			Mathf.Abs(b.X.Y) + Mathf.Abs(b.Y.Y) + Mathf.Abs(b.Z.Y),
			Mathf.Abs(b.X.Z) + Mathf.Abs(b.Y.Z) + Mathf.Abs(b.Z.Z));
		half += new Vector3(Pad, Pad, Pad);
		lo = localToWorld.Origin - half;
		hi = localToWorld.Origin + half;
	}

	/// Same binned SAH as before, on plain float arrays: Godot's Vector3 helpers (Min/Max, the axis
	/// indexer) made this ~5x slower, which at load meant ~275 ms for a 45k-triangle character.
	private sealed class Builder
	{
		public readonly List<Node> Nodes = [];
		private readonly float[] _lx, _ly, _lz, _hx, _hy, _hz, _cx, _cy, _cz;
		private readonly int[] _idx;
		private readonly int[] _order;
		private int _ordered;
		private readonly int[] _binCount = new int[Bins];
		private readonly float[] _bin = new float[Bins * 6];
		private readonly float[] _rightArea = new float[Bins];
		private readonly int[] _rightCount = new int[Bins];

		public Builder(Vector3[] lo, Vector3[] hi, int[] order)
		{
			int n = lo.Length;
			_order = order;
			_lx = new float[n]; _ly = new float[n]; _lz = new float[n];
			_hx = new float[n]; _hy = new float[n]; _hz = new float[n];
			_cx = new float[n]; _cy = new float[n]; _cz = new float[n];
			_idx = new int[n];
			for (int i = 0; i < n; i++)
			{
				_lx[i] = lo[i].X; _ly[i] = lo[i].Y; _lz[i] = lo[i].Z;
				_hx[i] = hi[i].X; _hy[i] = hi[i].Y; _hz[i] = hi[i].Z;
				_cx[i] = (lo[i].X + hi[i].X) * 0.5f;
				_cy[i] = (lo[i].Y + hi[i].Y) * 0.5f;
				_cz[i] = (lo[i].Z + hi[i].Z) * 0.5f;
				_idx[i] = i;
			}
		}

		private static float Min(float a, float b) => a < b ? a : b; // as Mathf.Min (same results as before)
		private static float Max(float a, float b) => a > b ? a : b;

		private float[] Centre(int axis) => axis == 0 ? _cx : axis == 1 ? _cy : _cz;

		public void BuildRange(int start, int count)
		{
			int me = Nodes.Count;
			Nodes.Add(default);

			int f = _idx[start];
			float lx = _lx[f], ly = _ly[f], lz = _lz[f], hx = _hx[f], hy = _hy[f], hz = _hz[f];
			float clx = _cx[f], cly = _cy[f], clz = _cz[f], chx = clx, chy = cly, chz = clz;
			for (int i = start + 1; i < start + count; i++)
			{
				int b = _idx[i];
				lx = Min(lx, _lx[b]); ly = Min(ly, _ly[b]); lz = Min(lz, _lz[b]);
				hx = Max(hx, _hx[b]); hy = Max(hy, _hy[b]); hz = Max(hz, _hz[b]);
				clx = Min(clx, _cx[b]); cly = Min(cly, _cy[b]); clz = Min(clz, _cz[b]);
				chx = Max(chx, _cx[b]); chy = Max(chy, _cy[b]); chz = Max(chz, _cz[b]);
			}
			var lo = new Vector3(lx, ly, lz);
			var hi = new Vector3(hx, hy, hz);

			int split = count > 1 ? FindSplit(start, count, Area(lx, ly, lz, hx, hy, hz), clx, cly, clz, chx, chy, chz) : 0;
			if (split <= 0)
			{
				for (int i = start; i < start + count; i++)
					_order[_ordered + i - start] = _idx[i];
				Nodes[me] = new Node { Lo = lo, Hi = hi, Skip = (uint)(me + 1), Leaf = ((uint)_ordered << 8) | (uint)count };
				_ordered += count;
				return;
			}
			BuildRange(start, split);
			BuildRange(start + split, count - split);
			Nodes[me] = new Node { Lo = lo, Hi = hi, Skip = (uint)Nodes.Count, Leaf = 0 };
		}

		/// Partitions _idx[start..start+count) and returns the left size, or 0 to make a leaf.
		private int FindSplit(int start, int count, float parentAreaRaw, float clx, float cly, float clz, float chx, float chy, float chz)
		{
			float parentArea = Mathf.Max(parentAreaRaw, 1e-12f);
			float bestCost = float.PositiveInfinity;
			int bestAxis = -1, bestBin = 0;
			float[] bin = _bin;
			int[] binCount = _binCount;
			for (int axis = 0; axis < 3; axis++)
			{
				float cmin = axis == 0 ? clx : axis == 1 ? cly : clz;
				float extent = (axis == 0 ? chx : axis == 1 ? chy : chz) - cmin;
				if (extent < 1e-6f)
					continue;
				float[] cen = Centre(axis);
				Array.Clear(binCount);
				for (int i = start; i < start + count; i++)
				{
					int b = _idx[i];
					int k = BinOf(cen[b], cmin, extent);
					int o = k * 6;
					if (binCount[k]++ == 0)
					{
						bin[o] = _lx[b]; bin[o + 1] = _ly[b]; bin[o + 2] = _lz[b];
						bin[o + 3] = _hx[b]; bin[o + 4] = _hy[b]; bin[o + 5] = _hz[b];
					}
					else
					{
						bin[o] = Min(bin[o], _lx[b]); bin[o + 1] = Min(bin[o + 1], _ly[b]); bin[o + 2] = Min(bin[o + 2], _lz[b]);
						bin[o + 3] = Max(bin[o + 3], _hx[b]); bin[o + 4] = Max(bin[o + 4], _hy[b]); bin[o + 5] = Max(bin[o + 5], _hz[b]);
					}
				}
				// Sweep from the right: area/count of bins [k..Bins).
				float rlx = 0, rly = 0, rlz = 0, rhx = 0, rhy = 0, rhz = 0;
				int rc = 0;
				for (int k = Bins - 1; k >= 1; k--)
				{
					if (binCount[k] > 0)
					{
						int o = k * 6;
						if (rc == 0)
						{
							rlx = bin[o]; rly = bin[o + 1]; rlz = bin[o + 2]; rhx = bin[o + 3]; rhy = bin[o + 4]; rhz = bin[o + 5];
						}
						else
						{
							rlx = Min(rlx, bin[o]); rly = Min(rly, bin[o + 1]); rlz = Min(rlz, bin[o + 2]);
							rhx = Max(rhx, bin[o + 3]); rhy = Max(rhy, bin[o + 4]); rhz = Max(rhz, bin[o + 5]);
						}
						rc += binCount[k];
					}
					_rightCount[k] = rc;
					_rightArea[k] = rc > 0 ? Area(rlx, rly, rlz, rhx, rhy, rhz) : 0;
				}
				// Sweep from the left: split before bin k.
				float llx = 0, lly = 0, llz = 0, lhx = 0, lhy = 0, lhz = 0;
				int lc = 0;
				for (int k = 1; k < Bins; k++)
				{
					int prev = k - 1;
					if (binCount[prev] > 0)
					{
						int o = prev * 6;
						if (lc == 0)
						{
							llx = bin[o]; lly = bin[o + 1]; llz = bin[o + 2]; lhx = bin[o + 3]; lhy = bin[o + 4]; lhz = bin[o + 5];
						}
						else
						{
							llx = Min(llx, bin[o]); lly = Min(lly, bin[o + 1]); llz = Min(llz, bin[o + 2]);
							lhx = Max(lhx, bin[o + 3]); lhy = Max(lhy, bin[o + 4]); lhz = Max(lhz, bin[o + 5]);
						}
						lc += binCount[prev];
					}
					if (lc == 0 || _rightCount[k] == 0)
						continue;
					float cost = 1f + (Area(llx, lly, llz, lhx, lhy, lhz) * lc + _rightArea[k] * _rightCount[k]) / parentArea;
					if (cost < bestCost)
					{
						bestCost = cost;
						bestAxis = axis;
						bestBin = k;
					}
				}
			}

			bool mustSplit = count > MaxLeafSize;
			if (bestAxis < 0)
			{
				// All centres coincide: SAH can't separate them. Leaves hold at most 255 boxes.
				return count > 255 ? count / 2 : 0;
			}
			if (!mustSplit && bestCost >= count)
				return 0; // a leaf is cheaper

			float bmin = bestAxis == 0 ? clx : bestAxis == 1 ? cly : clz;
			float ext = (bestAxis == 0 ? chx : bestAxis == 1 ? chy : chz) - bmin;
			float[] c = Centre(bestAxis);
			int left = start, right = start + count - 1;
			while (left <= right)
			{
				if (BinOf(c[_idx[left]], bmin, ext) < bestBin)
					left++;
				else
				{
					(_idx[left], _idx[right]) = (_idx[right], _idx[left]);
					right--;
				}
			}
			int split = left - start;
			return split > 0 && split < count ? split : count / 2;
		}

		private static int BinOf(float c, float min, float extent)
		{
			return Math.Clamp((int)((c - min) / extent * Bins), 0, Bins - 1);
		}

		private static float Area(float lx, float ly, float lz, float hx, float hy, float hz)
		{
			float dx = hx - lx, dy = hy - ly, dz = hz - lz;
			return 2f * (dx * dy + dy * dz + dz * dx);
		}
	}
}
