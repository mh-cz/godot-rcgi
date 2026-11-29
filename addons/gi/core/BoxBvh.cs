using Godot;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;

/// Binned-SAH BVH builder over AABBs for core/gi_geometry.comp. Used for the top level over boxes + mesh
/// instances (rebuilt when primitives come or go, refitted when they only move) and for
/// each mesh surface's triangles (MeshBlas, once at load).
///
/// Nodes are written depth-first: an inner node's first child is the next node and Skip is the node
/// after its subtree, so the GPU walks it without a stack. Leaves reference a contiguous range of the
/// item order this returns (bvh_prims for the top level; triangles are stored in that order).
public static class BoxBvh
{
	public const int NodeStride = 32; // bytes: vec3 lo, uint skip, vec3 hi, uint leaf
	public const int MaxNodes = 2 * GiScene.MaxPrimitives; // top level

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

	private sealed class Builder
	{
		public readonly List<Node> Nodes = [];
		private readonly Vector3[] _lo, _hi, _centre;
		private readonly int[] _idx;
		private readonly int[] _order;
		private int _ordered;

		public Builder(Vector3[] lo, Vector3[] hi, int[] order)
		{
			_lo = lo;
			_hi = hi;
			_order = order;
			_centre = new Vector3[lo.Length];
			_idx = new int[lo.Length];
			for (int i = 0; i < lo.Length; i++)
			{
				_centre[i] = (lo[i] + hi[i]) * 0.5f;
				_idx[i] = i;
			}
		}

		public void BuildRange(int start, int count)
		{
			int me = Nodes.Count;
			Nodes.Add(default);

			Vector3 lo = _lo[_idx[start]], hi = _hi[_idx[start]];
			Vector3 clo = _centre[_idx[start]], chi = clo;
			for (int i = start + 1; i < start + count; i++)
			{
				int b = _idx[i];
				lo = lo.Min(_lo[b]);
				hi = hi.Max(_hi[b]);
				clo = clo.Min(_centre[b]);
				chi = chi.Max(_centre[b]);
			}

			int split = count > 1 ? FindSplit(start, count, lo, hi, clo, chi) : 0;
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
		private int FindSplit(int start, int count, Vector3 lo, Vector3 hi, Vector3 clo, Vector3 chi)
		{
			float parentArea = Mathf.Max(Area(lo, hi), 1e-12f);
			float bestCost = float.PositiveInfinity;
			int bestAxis = -1, bestBin = 0;

			Span<int> binCount = stackalloc int[Bins];
			Span<Vector3> binLo = stackalloc Vector3[Bins];
			Span<Vector3> binHi = stackalloc Vector3[Bins];
			Span<float> rightArea = stackalloc float[Bins];
			Span<int> rightCount = stackalloc int[Bins];
			for (int axis = 0; axis < 3; axis++)
			{
				float extent = chi[axis] - clo[axis];
				if (extent < 1e-6f)
					continue;
				binCount.Clear();
				for (int i = start; i < start + count; i++)
				{
					int b = _idx[i];
					int bin = BinOf(_centre[b][axis], clo[axis], extent);
					if (binCount[bin]++ == 0)
					{
						binLo[bin] = _lo[b];
						binHi[bin] = _hi[b];
					}
					else
					{
						binLo[bin] = binLo[bin].Min(_lo[b]);
						binHi[bin] = binHi[bin].Max(_hi[b]);
					}
				}
				// Sweep from the right: area/count of bins [k..Bins).
				Vector3 rlo = default, rhi = default;
				int rc = 0;
				for (int k = Bins - 1; k >= 1; k--)
				{
					if (binCount[k] > 0)
					{
						rlo = rc == 0 ? binLo[k] : rlo.Min(binLo[k]);
						rhi = rc == 0 ? binHi[k] : rhi.Max(binHi[k]);
						rc += binCount[k];
					}
					rightCount[k] = rc;
					rightArea[k] = rc > 0 ? Area(rlo, rhi) : 0;
				}
				// Sweep from the left: split before bin k.
				Vector3 llo = default, lhi = default;
				int lc = 0;
				for (int k = 1; k < Bins; k++)
				{
					int prev = k - 1;
					if (binCount[prev] > 0)
					{
						llo = lc == 0 ? binLo[prev] : llo.Min(binLo[prev]);
						lhi = lc == 0 ? binHi[prev] : lhi.Max(binHi[prev]);
						lc += binCount[prev];
					}
					if (lc == 0 || rightCount[k] == 0)
						continue;
					float cost = 1f + (Area(llo, lhi) * lc + rightArea[k] * rightCount[k]) / parentArea;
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

			float ext = chi[bestAxis] - clo[bestAxis];
			int left = start, right = start + count - 1;
			while (left <= right)
			{
				if (BinOf(_centre[_idx[left]][bestAxis], clo[bestAxis], ext) < bestBin)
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

		private static float Area(Vector3 lo, Vector3 hi)
		{
			Vector3 d = hi - lo;
			return 2f * (d.X * d.Y + d.Y * d.Z + d.Z * d.X);
		}
	}
}
