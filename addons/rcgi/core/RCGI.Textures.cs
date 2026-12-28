using Godot;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;

/// TracedTextures: the albedo textures traced rays see on meshes (rcgi_geometry hit_albedo). Each texture
/// used by a traced mesh gets a layer of one texture array (TracedTextureSize, mipmapped), and each mesh
/// instance records its layer, UV scale / offset and untextured albedo colour (PackTexture).
public partial class RCGI
{
	public enum TracedTextureMode { Average, PerTriangle, Texture }

	/// Layers the texture array can hold (Vulkan guarantees 256; desktop GPUs 2048). Textures past it are
	/// traced with their average colour.
	private const int MaxTextureLayers = 2048;

	/// A mesh piece's albedo texture as traced (MeshSource.Tex).
	public struct TracedTexture
	{
		public Texture2D Texture; // null: untextured, or texture coordinates it can't use (triplanar)
		public Color Tint; // linear albedo colour, without the texture
		public Vector2 Scale, Offset; // UV1 scale / offset
		public int Layer; // 0 = not assigned yet, -1 = none (no room / unreadable), else layer + 1
	}

	private static TracedTexture TracedTextureOf(BaseMaterial3D src)
	{
		if (src?.AlbedoTexture == null || src.Uv1Triplanar)
			return new TracedTexture { Layer = -1 };
		return new TracedTexture
		{
			Texture = src.AlbedoTexture,
			Tint = src.AlbedoColor.SrgbToLinear(),
			Scale = new Vector2(src.Uv1Scale.X, src.Uv1Scale.Y),
			Offset = new Vector2(src.Uv1Offset.X, src.Uv1Offset.Y),
		};
	}

	private TracedTextureMode _texMode = TracedTextureMode.Average; // as packed into the instances
	private bool _packedSmooth;
	private float _packedBlur;
	private int _texSize; // layer size the layers were built at
	private readonly List<byte[]> _texLayers = []; // per layer: RGBA8 sRGB pixels with all mips
	private readonly Dictionary<Texture2D, int> _texLayerOf = [];
	private int _texMips = 1;
	private byte[][] _texAtlas = [];
	private long _texAtlasVersion;
	private double _texMs;
	private readonly Dictionary<Texture2D, Image> _texImages = []; // read for the average colour, for the layer to use
	private int _texAdded; // layers read, not published yet
	private bool _texAtlasDirty;

	/// The texture array (RCGIManager binding 37): layers (each its mips one after another, RGBA8 sRGB),
	/// their size and mip count; empty with TracedTextures = Average. Changes with TextureAtlasVersion.
	public byte[][] TextureAtlasLayers => _texAtlas;
	public int TextureAtlasSize => Math.Max(_texSize, 1);
	public int TextureAtlasMips => _texMips;
	public long TextureAtlasVersion => _texAtlasVersion;

	private static int PowerOfTwoSize(int size) => 1 << (int)Math.Round(Math.Log2(Math.Clamp(size, 32, 2048)));

	/// Main thread, while the GI isn't reading the scene (_Process): follows TracedTextures /
	/// TracedTextureSize, gives each newly traced texture its layer and republishes the texture array.
	/// Reading the textures stops at `until` (a Stopwatch time; one at least is read): false, and the ones read so far are
	/// not shown until the rest is there too.
	private bool UpdateTracedTextures(long until)
	{
		TracedTextureMode mode = TracedTextures;
		bool smooth = SmoothTracedNormals;
		float blur = Mathf.Clamp(TracedTextureBlur, 0f, 15.9f);
		if (smooth != _packedSmooth || blur != _packedBlur)
		{
			_packedSmooth = smooth;
			_packedBlur = blur;
			_structureChanged = true; // repack every instance (SurfaceFlags)
			_snapFrame = ulong.MaxValue;
		}
		int size = PowerOfTwoSize(TracedTextureSize);
		bool on = mode != TracedTextureMode.Average;
		if (on != (_texMode != TracedTextureMode.Average))
			RetraceTexturedBoxes(); // textured boxes: meshes while textures show, else boxes
		if (mode != _texMode || size != _texSize)
		{
			// Average: free the textures (alpha-tested meshes' come back); other size: rebuild every layer.
			bool drop = (!on && _texMode != TracedTextureMode.Average) || size != _texSize;
			_texMode = mode;
			if (drop)
			{
				_texLayers.Clear();
				_texLayerOf.Clear();
				_texSize = size;
				_texAtlasDirty = true;
				for (int i = 0; i < _meshes.Count; i++)
					if (_meshes[i].Tex.Layer > 0)
					{
						MeshSource m = _meshes[i];
						m.Tex.Layer = 0;
						_meshes[i] = m;
					}
			}
			_structureChanged = true; // repack every instance with the new mode
			_snapFrame = ulong.MaxValue;
		}
		long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
		for (int i = 0; i < _meshes.Count; i++)
		{
			MeshSource m = _meshes[i];
			if (!m.Alive || m.Tex.Layer != 0 || !(on || m.AlphaTest) || m.Tex.Texture == null || _texLayerOf.ContainsKey(m.Tex.Texture))
				continue;
			TextureLayer(m.Tex.Texture, ref _texAdded);
			if (System.Diagnostics.Stopwatch.GetTimestamp() < until)
				continue;
			_texMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			return false;
		}
		for (int i = 0; i < _meshes.Count; i++)
		{
			MeshSource m = _meshes[i];
			// Average: only alpha-tested meshes need their texture (its holes).
			if (!m.Alive || m.Tex.Layer != 0 || !(on || m.AlphaTest))
				continue;
			m.Tex.Layer = m.Tex.Texture == null ? -1 : TextureLayer(m.Tex.Texture, ref _texAdded) + 1;
			if (m.Tex.Layer == 0)
				m.Tex.Layer = -1;
			_meshes[i] = m;
			_structureChanged = true;
			if (m.AlphaTest)
				_snapFrame = ulong.MaxValue; // from glass to cut-out: other colours, other BVH
		}
		if (_texAdded > 0)
		{
			_texAtlasDirty = true;
			_texMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			RCGILog.Info($"GI: traced textures: {_texLayers.Count} at {_texSize} px (+{_texAdded} in {_texMs:0} ms), " +
				$"{_texLayers.Count * (long)_texLayers[0].Length / (1024 * 1024.0):0.0} MB");
			_texAdded = 0;
			_texImages.Clear();
			_texMs = 0;
		}
		if (_texAtlasDirty)
			PublishTextureAtlas();
		return true;
	}

	private void PublishTextureAtlas()
	{
		_texAtlas = _texLayers.ToArray();
		_texAtlasVersion++;
		_texAtlasDirty = false;
	}

	/// The texture's layer, building it if new; -1 if there's no room or it can't be read.
	private int TextureLayer(Texture2D tex, ref int added)
	{
		if (_texLayerOf.TryGetValue(tex, out int layer))
			return layer;
		layer = -1;
		if (_texLayers.Count < MaxTextureLayers)
		{
			byte[] pixels = BuildTextureLayer(tex, _texSize, out int mips);
			if (pixels != null)
			{
				layer = _texLayers.Count;
				_texLayers.Add(pixels);
				_texMips = mips;
				added++;
			}
		}
		_texLayerOf[tex] = layer;
		return layer;
	}

	/// The texture at size x size (RGBA8, sRGB) with all its mipmaps. See-through texels' colour is blended
	/// towards the texture's average colour (alpha-weighted, as TextureAverage), so cut-out cards and their
	/// mips don't pick up the colour hidden under alpha 0; alpha is kept (MESH_ALPHA_TEST).
	private byte[] BuildTextureLayer(Texture2D tex, int size, out int mips)
	{
		mips = 1;
		Image img = _texImages.Remove(tex, out Image kept) && kept != null && Math.Min(kept.GetWidth(), kept.GetHeight()) >= size
			? kept : SmallMip(tex.GetImage(), size);
		if (img == null || img.IsEmpty() || (img.IsCompressed() && img.Decompress() != Error.Ok))
		{
			GD.PushWarning($"GI: couldn't read {tex.ResourcePath} for traced textures; traced with its average colour.");
			return null;
		}
		if (img.HasMipmaps())
			img.ClearMipmaps();
		if (img.GetFormat() != Image.Format.Rgba8)
			img.Convert(Image.Format.Rgba8);
		if (img.GetWidth() != size || img.GetHeight() != size)
			img.Resize(size, size, Image.Interpolation.Bilinear);
		Color avg = TextureAverage(tex);
		Color fill = new Color(avg.R, avg.G, avg.B).LinearToSrgb();
		byte[] d = img.GetData();
		for (int i = 0; i + 3 < d.Length; i += 4)
		{
			float a = d[i + 3] / 255f;
			if (a < 1f)
			{
				d[i] = (byte)Mathf.RoundToInt(Mathf.Lerp(fill.R * 255f, d[i], a));
				d[i + 1] = (byte)Mathf.RoundToInt(Mathf.Lerp(fill.G * 255f, d[i + 1], a));
				d[i + 2] = (byte)Mathf.RoundToInt(Mathf.Lerp(fill.B * 255f, d[i + 2], a));
			}
		}
		img = Image.CreateFromData(size, size, false, Image.Format.Rgba8, d);
		img.GenerateMipmaps();
		mips = img.GetMipmapCount() + 1;
		return img.GetData();
	}

	/// An instance's colors.w (rcgi_geometry MeshInstance): bit 0 smooth normals, bits 8-15 texture mip bias x 16
	/// (bits 1-7: alpha, AlphaBits; 16-31: SurfaceSpec).
	private uint SurfaceFlags() => (_packedSmooth ? 1u : 0u) | ((uint)Mathf.RoundToInt(_packedBlur * 16f) & 0xFFu) << 8;

	/// An instance's texture fields (rcgi_geometry MeshInstance.tex), 16 bytes.
	private void PackTexture(Span<byte> dst, in TracedTexture t)
	{
		uint mode = _texMode == TracedTextureMode.Average || t.Layer <= 0 ? 0u : (uint)_texMode;
		BinaryPrimitives.WriteHalfLittleEndian(dst, (Half)t.Scale.X);
		BinaryPrimitives.WriteHalfLittleEndian(dst.Slice(2), (Half)t.Scale.Y);
		BinaryPrimitives.WriteHalfLittleEndian(dst.Slice(4), (Half)t.Offset.X);
		BinaryPrimitives.WriteHalfLittleEndian(dst.Slice(6), (Half)t.Offset.Y);
		BinaryPrimitives.WriteHalfLittleEndian(dst.Slice(8), (Half)t.Tint.R);
		BinaryPrimitives.WriteHalfLittleEndian(dst.Slice(10), (Half)t.Tint.G);
		BinaryPrimitives.WriteHalfLittleEndian(dst.Slice(12), (Half)t.Tint.B);
		// The layer even with TEX_AVERAGE: alpha-tested meshes read their holes from it.
		uint high = (t.Layer > 0 ? (uint)(t.Layer - 1) & 0x3FFFu : 0u) | (mode << 14);
		BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(14), (ushort)high);
	}
}
