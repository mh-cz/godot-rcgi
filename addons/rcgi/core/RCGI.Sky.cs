using System;
using System.Runtime.InteropServices;
using Godot;

public partial class RCGI
{
	// The sky picture (PanoramaSkyMaterial) as light rays see it: SkyMapWidth x SkyMapHeight colours by world
	// direction, row 0 up, laid out as the picture (rc_scene.comp sky()).
	public const int SkyMapWidth = 16, SkyMapHeight = 8, SkyMapFloats = SkyMapWidth * SkyMapHeight * 4;

	// The picture at this size, unrotated, linear, without its energy: as it is, and without its sun.
	private const int SkyPictureWidth = 64, SkyPictureHeight = 32;
	private const int SkyRetryFrames = 60;
	private Texture2D _skyTexture;
	private Vector3[] _skyPicture, _skyPictureNoSun;
	private ulong _skyRetryFrame;
	private (Texture2D, bool, Basis, float) _skyMapKey;

	/// The sky picture's light by direction (linear, energy included, 4 floats each), null when the sky isn't a
	/// picture. Replaced, never changed in place; SkyMapVersion counts the changes.
	public float[] SkyMap { get; private set; }
	public int SkyMapVersion { get; private set; }

	private void UpdateSkyMap()
	{
		Godot.Environment env = Environment;
		Texture2D tex = env?.BackgroundMode == Godot.Environment.BGMode.Sky && env.Sky?.SkyMaterial is PanoramaSkyMaterial p ? p.Panorama : null;
		if (tex != _skyTexture || (tex != null && _skyPicture == null && Engine.GetProcessFrames() >= _skyRetryFrame))
		{
			_skyTexture = tex;
			_skyPicture = _skyPictureNoSun = null;
			if (tex != null && !ReadSkyPicture(tex))
				_skyRetryFrame = Engine.GetProcessFrames() + SkyRetryFrames; // still being made (noise, gradient)
		}
		if (_skyPicture == null)
		{
			if (SkyMap != null)
				SkyMapVersion++;
			SkyMap = null;
			_skyMapKey = default;
			return;
		}
		float energy = ((PanoramaSkyMaterial)env.Sky.SkyMaterial).EnergyMultiplier * env.BackgroundEnergyMultiplier;
		var key = (tex, SunOn, Basis.FromEuler(env.SkyRotation), energy);
		if (SkyMap != null && key.Equals(_skyMapKey))
			return;
		_skyMapKey = key;
		SkyMap = TurnSkyPicture(key.Item2 ? _skyPictureNoSun : _skyPicture, key.Item3.Inverse(), energy);
		SkyMapVersion++;
	}

	private bool ReadSkyPicture(Texture2D tex)
	{
		long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
		Image img = SmallMip(tex.GetImage(), 256);
		if (img == null || img.IsEmpty() || (img.IsCompressed() && img.Decompress() != Error.Ok))
			return false;
		bool srgb = img.GetFormat() <= Image.Format.Rgb565; // 8 bits or less a channel; the others are linear
		img.Convert(Image.Format.Rgbf);
		int w = img.GetWidth(), h = img.GetHeight();
		byte[] data = img.GetData();
		ReadOnlySpan<Vector3> px = MemoryMarshal.Cast<byte, Vector3>(data.AsSpan(0, w * h * 12));

		// The picture's sun, thousands of times brighter than its sky, is already in the level as the
		// DirectionalLight3D: cut down to the brightest a cloud gets.
		var bright = new float[w * Math.Max(h / 2, 1)];
		for (int i = 0; i < bright.Length; i++)
			bright[i] = SkyBrightness(srgb ? SkyLinear(px[i]) : px[i]);
		Array.Sort(bright);
		float limit = Mathf.Max(8f * bright[bright.Length / 2], 1f);

		var all = new Vector3[SkyPictureWidth * SkyPictureHeight];
		var noSun = new Vector3[all.Length];
		var count = new int[all.Length];
		for (int y = 0; y < h; y++)
		{
			for (int x = 0; x < w; x++)
			{
				Vector3 c = px[y * w + x];
				if (!c.IsFinite())
					continue;
				if (srgb)
					c = SkyLinear(c);
				int o = y * SkyPictureHeight / h * SkyPictureWidth + x * SkyPictureWidth / w;
				all[o] += c;
				noSun[o] += c * Mathf.Min(1f, limit / Mathf.Max(SkyBrightness(c), 1e-9f));
				count[o]++;
			}
		}
		if (Array.IndexOf(count, 0) >= 0 && (w < SkyPictureWidth || h < SkyPictureHeight))
		{
			// A picture smaller than the table: the nearest pixel.
			for (int o = 0; o < all.Length; o++)
			{
				Vector3 c = px[o / SkyPictureWidth * h / SkyPictureHeight * w + o % SkyPictureWidth * w / SkyPictureWidth];
				all[o] = srgb ? SkyLinear(c) : c;
				noSun[o] = all[o] * Mathf.Min(1f, limit / Mathf.Max(SkyBrightness(all[o]), 1e-9f));
				count[o] = 1;
			}
		}
		for (int o = 0; o < all.Length; o++)
		{
			all[o] /= Math.Max(count[o], 1);
			noSun[o] /= Math.Max(count[o], 1);
		}
		_skyPicture = all;
		_skyPictureNoSun = noSun;
		_textureMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
		return true;
	}

	private static float SkyBrightness(Vector3 c) => c.Dot(new Vector3(0.2126f, 0.7152f, 0.0722f));

	private static Vector3 SkyLinear(Vector3 c)
	{
		Color l = new Color(c.X, c.Y, c.Z).SrgbToLinear();
		return new Vector3(l.R, l.G, l.B);
	}

	/// The picture averaged into the map's cells. toPicture: world direction -> the picture's (SkyRotation undone).
	private static float[] TurnSkyPicture(Vector3[] picture, Basis toPicture, float energy)
	{
		const int sub = 8; // directions per cell side
		var map = new float[SkyMapFloats];
		for (int i = 0; i < SkyMapWidth * SkyMapHeight; i++)
		{
			Vector3 sum = Vector3.Zero;
			float weight = 0f;
			for (int s = 0; s < sub * sub; s++)
			{
				float u = (i % SkyMapWidth + (s % sub + 0.5f) / sub) / SkyMapWidth;
				float v = (i / SkyMapWidth + (s / sub + 0.5f) / sub) / SkyMapHeight;
				// As Godot's sky shader: u = atan(x, -z) / 2 pi, v = acos(y) / pi.
				float around = u * Mathf.Tau, down = v * Mathf.Pi, ring = Mathf.Sin(down);
				Vector3 d = toPicture * new Vector3(Mathf.Sin(around) * ring, Mathf.Cos(down), -Mathf.Cos(around) * ring);
				float pu = Mathf.PosMod(Mathf.Atan2(d.X, -d.Z) / Mathf.Tau, 1f), pv = Mathf.Acos(Mathf.Clamp(d.Y, -1f, 1f)) / Mathf.Pi;
				int px = Math.Min((int)(pu * SkyPictureWidth), SkyPictureWidth - 1), py = Math.Min((int)(pv * SkyPictureHeight), SkyPictureHeight - 1);
				sum += picture[py * SkyPictureWidth + px] * ring;
				weight += ring;
			}
			sum *= energy / weight;
			map[i * 4] = sum.X; map[i * 4 + 1] = sum.Y; map[i * 4 + 2] = sum.Z;
		}
		return map;
	}
}
