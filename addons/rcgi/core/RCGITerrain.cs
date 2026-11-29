using Godot;
using System;
using System.Threading;
using System.Threading.Tasks;

/// A terrain traced as a heightfield (rcgi_geometry.comp, "terrain") instead of triangles: a regular grid
/// of heights, built once by rasterising the mesh from above. Far cheaper than its triangles for large
/// ground meshes (millions of triangles would fill the triangle buffer and slow every ray), and below
/// the surface counts as solid ground. Meant for static, roughly height-map-shaped ground: overhangs
/// and caves are flattened to their top surface.
public sealed class RCGITerrain
{
	public const int Tile = 8; // cells per tile side (TERRAIN_TILE)
	public const float Hole = -1e30f; // no surface (TERRAIN_HOLE)
	public const int InfoStride = 64; // bytes per terrain in the GPU table

	public Vector2 Origin; // world xz of vertex (0, 0)
	public float Cell;
	public int Nx, Nz; // vertices per side
	public float[] Heights; // Nx * Nz, Hole where the mesh doesn't cover
	public float[] TileMax; // highest height per Tile x Tile cells
	public int TilesX, TilesZ;
	public float MinY, MaxY;
	/// Hash of the grid (RCGIDiskCache keys of probe placement that depends on it).
	public string ContentHash { get; private set; }

	private void UpdateHash()
	{
		using var kb = new RCGIDiskCache.KeyBuilder("terrain");
		kb.Add(Origin.X).Add(Origin.Y).Add(Cell).Add(Nx).Add(Nz)
			.Add(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Heights.AsSpan()));
		ContentHash = kb.Finish();
	}

	/// Rasterises the mesh's triangles (world space) onto a grid with the given cell size; the highest
	/// surface wins. cell <= 0: about the mesh's own vertex spacing. Null if it has no triangles.
	public static RCGITerrain Build(MeshInstance3D mi, float cell, out string error)
	{
		error = null;
		Transform3D xf = mi.GlobalTransform;
		var tris = new System.Collections.Generic.List<Vector3>();
		int vertexCount = 0;
		for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
		{
			if (mi.Mesh is ArrayMesh am && am.SurfaceGetPrimitiveType(s) != Mesh.PrimitiveType.Triangles)
				continue;
			Godot.Collections.Array arrays = mi.Mesh.SurfaceGetArrays(s);
			Vector3[] v = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
			int[] idx = arrays[(int)Mesh.ArrayType.Index].AsInt32Array();
			vertexCount += v.Length;
			if (idx.Length == 0)
			{
				idx = new int[v.Length];
				for (int i = 0; i < idx.Length; i++)
					idx[i] = i;
			}
			for (int i = 0; i + 2 < idx.Length; i += 3)
			{
				tris.Add(xf * v[idx[i]]);
				tris.Add(xf * v[idx[i + 1]]);
				tris.Add(xf * v[idx[i + 2]]);
			}
		}
		if (tris.Count == 0)
		{
			error = "no triangles";
			return null;
		}
		Vector3 lo = tris[0], hi = tris[0];
		foreach (Vector3 p in tris)
		{
			lo = lo.Min(p);
			hi = hi.Max(p);
		}
		Vector3 size = hi - lo;
		if (cell <= 0f)
			// About the mesh's vertex spacing: a regular grid of n x n vertices has (n - 1)^2 cells.
			cell = Mathf.Max(Mathf.Sqrt(size.X * size.Z) / Mathf.Max(Mathf.Sqrt(vertexCount) - 1f, 1f), 0.05f);
		var t = new RCGITerrain
		{
			Origin = new Vector2(lo.X, lo.Z),
			Cell = cell,
			Nx = Math.Max(2, Mathf.CeilToInt(size.X / cell) + 1),
			Nz = Math.Max(2, Mathf.CeilToInt(size.Z / cell) + 1),
		};
		if ((long)t.Nx * t.Nz > 64L * 1024 * 1024)
		{
			error = $"{t.Nx} x {t.Nz} heights at {cell} m cells (max 64M): raise rcgi_terrain_cell";
			return null;
		}
		var bits = new int[t.Nx * t.Nz];
		Array.Fill(bits, BitConverter.SingleToInt32Bits(Hole));
		Vector3[] triArray = tris.ToArray();
		Parallel.For(0, triArray.Length / 3, k => t.Rasterise(triArray[3 * k], triArray[3 * k + 1], triArray[3 * k + 2], bits));
		t.Heights = new float[bits.Length];
		for (int i = 0; i < bits.Length; i++)
			t.Heights[i] = BitConverter.Int32BitsToSingle(bits[i]);
		t.BuildTiles();
		t.UpdateHash();
		return t;
	}

	/// Highest height at the grid vertices inside triangle (a, b, c) seen from above.
	private void Rasterise(Vector3 a, Vector3 b, Vector3 c, int[] bits)
	{
		float area = (b.X - a.X) * (c.Z - a.Z) - (c.X - a.X) * (b.Z - a.Z);
		if (MathF.Abs(area) < 1e-12f)
			return; // vertical (walls, cliffs' sides): no top surface
		int x0 = Math.Max(0, (int)MathF.Ceiling((MathF.Min(a.X, MathF.Min(b.X, c.X)) - Origin.X) / Cell - 1e-4f));
		int x1 = Math.Min(Nx - 1, (int)MathF.Floor((MathF.Max(a.X, MathF.Max(b.X, c.X)) - Origin.X) / Cell + 1e-4f));
		int z0 = Math.Max(0, (int)MathF.Ceiling((MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) - Origin.Y) / Cell - 1e-4f));
		int z1 = Math.Min(Nz - 1, (int)MathF.Floor((MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) - Origin.Y) / Cell + 1e-4f));
		float inv = 1f / area;
		for (int z = z0; z <= z1; z++)
			for (int x = x0; x <= x1; x++)
			{
				float px = Origin.X + x * Cell, pz = Origin.Y + z * Cell;
				float w1 = ((px - a.X) * (c.Z - a.Z) - (c.X - a.X) * (pz - a.Z)) * inv;
				float w2 = ((b.X - a.X) * (pz - a.Z) - (px - a.X) * (b.Z - a.Z)) * inv;
				float w0 = 1f - w1 - w2;
				const float eps = -1e-4f;
				if (w0 < eps || w1 < eps || w2 < eps)
					continue;
				float h = w0 * a.Y + w1 * b.Y + w2 * c.Y;
				ref int slot = ref bits[x + Nx * z];
				int cur = Volatile.Read(ref slot);
				while (BitConverter.Int32BitsToSingle(cur) < h)
				{
					int seen = Interlocked.CompareExchange(ref slot, BitConverter.SingleToInt32Bits(h), cur);
					if (seen == cur)
						break;
					cur = seen;
				}
			}
	}

	private void BuildTiles()
	{
		TilesX = (Nx - 2) / Tile + 1;
		TilesZ = (Nz - 2) / Tile + 1;
		TileMax = new float[TilesX * TilesZ];
		Array.Fill(TileMax, Hole);
		MinY = float.MaxValue;
		MaxY = float.MinValue;
		for (int z = 0; z < Nz; z++)
			for (int x = 0; x < Nx; x++)
			{
				float h = Heights[x + Nx * z];
				if (h <= Hole)
					continue;
				MinY = MathF.Min(MinY, h);
				MaxY = MathF.Max(MaxY, h);
				// A vertex belongs to every tile whose cells touch it.
				for (int tz = Math.Max(0, (z - 1) / Tile); tz <= Math.Min(TilesZ - 1, z / Tile); tz++)
					for (int tx = Math.Max(0, (x - 1) / Tile); tx <= Math.Min(TilesX - 1, x / Tile); tx++)
						TileMax[tx + TilesX * tz] = MathF.Max(TileMax[tx + TilesX * tz], h);
			}
		if (MinY > MaxY)
			MinY = MaxY = 0f;
	}

	/// Floating origin (RCGIScene.ShiftOrigin): the terrain moved by offset with the rest of the world.
	public void Shift(Vector3 offset)
	{
		Origin += new Vector2(offset.X, offset.Z);
		for (int i = 0; i < Heights.Length; i++)
			if (Heights[i] > Hole)
				Heights[i] += offset.Y;
		for (int i = 0; i < TileMax.Length; i++)
			if (TileMax[i] > Hole)
				TileMax[i] += offset.Y;
		MinY += offset.Y;
		MaxY += offset.Y;
		UpdateHash();
	}

	public Aabb Bounds => new(new Vector3(Origin.X, MinY, Origin.Y),
		new Vector3((Nx - 1) * Cell, MaxY - MinY, (Nz - 1) * Cell));

	/// Surface height at world xz (on the cell's triangles, as the shader), Hole outside or in a hole.
	public float HeightAt(float x, float z)
	{
		float gx = (x - Origin.X) / Cell, gz = (z - Origin.Y) / Cell;
		if (gx < 0f || gz < 0f || gx > Nx - 1 || gz > Nz - 1)
			return Hole;
		int ix = Math.Min((int)gx, Nx - 2), iz = Math.Min((int)gz, Nz - 2);
		float fx = gx - ix, fz = gz - iz;
		float h00 = Heights[ix + Nx * iz], h10 = Heights[ix + 1 + Nx * iz];
		float h01 = Heights[ix + Nx * (iz + 1)], h11 = Heights[ix + 1 + Nx * (iz + 1)];
		if (MathF.Min(MathF.Min(h00, h10), MathF.Min(h01, h11)) <= Hole)
			return Hole;
		return fx >= fz ? h00 + fx * (h10 - h00) + fz * (h11 - h10) : h00 + fz * (h01 - h00) + fx * (h11 - h01);
	}

	/// Approximate signed distance to the surface (negative below it): the height difference scaled by
	/// the local slope. float.MaxValue where there is no terrain.
	public float Distance(Vector3 p)
	{
		float h = HeightAt(p.X, p.Z);
		if (h <= Hole)
			return float.MaxValue;
		float e = Cell;
		float hx = HeightAt(p.X + e, p.Z), hz = HeightAt(p.X, p.Z + e);
		float sx = hx <= Hole ? 0f : (hx - h) / e, sz = hz <= Hole ? 0f : (hz - h) / e;
		return (p.Y - h) / MathF.Sqrt(1f + sx * sx + sz * sz);
	}

	/// Distance straight down to the surface (float.PositiveInfinity if none below).
	public float DistanceBelow(Vector3 p)
	{
		float h = HeightAt(p.X, p.Z);
		return h <= Hole || h > p.Y ? float.PositiveInfinity : p.Y - h;
	}
}
