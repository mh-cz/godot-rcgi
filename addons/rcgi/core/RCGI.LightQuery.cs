using Godot;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

/// Light at a point (QueryLight): asked now, answered a frame or two later on the main thread. The GPU
/// traces every query of a frame together (core/rcgi_light_query.comp), so many cost about as much as one.
public partial class RCGI
{
	/// How much light reaches a point: how bright a white matte surface there would look (linear, in Godot's
	/// light units: a white light of energy 1 straight at it at close range gives about 1).
	public readonly struct LightSample
	{
		/// Sun and omni / spot lights, shadowed as Godot shadows them (skeleton meshes too while
		/// SkeletonMeshesAffectGi is on).
		public readonly Color Direct;
		/// The GI's light there (bounced light, sky, glowing materials), as the materials get it.
		public readonly Color Indirect;

		public LightSample(Color direct, Color indirect)
		{
			Direct = direct;
			Indirect = indirect;
		}

		public Color Total => new(Direct.R + Indirect.R, Direct.G + Indirect.G, Direct.B + Indirect.B);
		/// Brightness (luminance of Total): 0 = dark.
		public float Energy => Luminance(Total);
		/// The light's colour at full brightness (its brightest channel 1); black when there is none.
		public Color Color
		{
			get
			{
				Color t = Total;
				float m = Mathf.Max(t.R, Mathf.Max(t.G, t.B));
				return m > 1e-4f ? new Color(t.R / m, t.G / m, t.B / m) : new Color(0, 0, 0);
			}
		}

		private static float Luminance(Color c) => 0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B;
	}

	internal sealed class LightRequest
	{
		public Vector3 Position, Normal;
		public bool Facing;
		public MeshInstance3D[] Ignore;
		public Node IgnoreTree;
		public bool SkeletonsBlock;
		public Action<LightSample> Done;
	}

	private readonly List<LightRequest> _lightRequests = [];
	private readonly ConcurrentQueue<(LightRequest Request, LightSample Sample)> _lightAnswers = new();

	/// Queries the light at `position`, all round (the average over every facing: how lit a small ball
	/// there is). `done` runs on the main thread a frame or two later. Nothing is answered while the GI
	/// isn't running (the queries wait). Skeleton meshes block the light while SkeletonMeshesAffectGi is
	/// on. `ignore`: meshes that don't block it, e.g. the box the player holds - just these, not their
	/// children (about 32 in all: a character's whole tree usually fits).
	public void QueryLight(Vector3 position, Action<LightSample> done, params MeshInstance3D[] ignore) =>
		Enqueue(position, Vector3.Zero, false, null, ignore, true, done);

	/// Queries the light reaching a surface at `position` that faces `normal`.
	public void QueryLight(Vector3 position, Vector3 normal, Action<LightSample> done, params MeshInstance3D[] ignore) =>
		Enqueue(position, FacingNormal(normal), true, null, ignore, true, done);

	/// As above, with `ignoreTree` and every mesh below it (itself too, if it is one) not blocking the
	/// light, e.g. the player; `ignore` adds more meshes.
	public void QueryLight(Vector3 position, Node ignoreTree, Action<LightSample> done, params MeshInstance3D[] ignore) =>
		Enqueue(position, Vector3.Zero, false, ignoreTree, ignore, true, done);

	/// Queries the light reaching a surface at `position` that faces `normal`, ignoring `ignoreTree` and
	/// every mesh below it, and the `ignore` meshes.
	public void QueryLight(Vector3 position, Vector3 normal, Node ignoreTree, Action<LightSample> done, params MeshInstance3D[] ignore) =>
		Enqueue(position, FacingNormal(normal), true, ignoreTree, ignore, true, done);

	/// LightDetector's: `skeletonsBlock` false = skeleton meshes never block the light.
	internal void QueryLight(Vector3 position, bool facing, Vector3 normal, Node ignoreTree, MeshInstance3D[] ignore,
		bool skeletonsBlock, Action<LightSample> done) =>
		Enqueue(position, facing ? FacingNormal(normal) : Vector3.Zero, facing, ignoreTree, ignore, skeletonsBlock, done);

	private static Vector3 FacingNormal(Vector3 n) => n.LengthSquared() > 1e-12f ? n.Normalized() : Vector3.Up;

	/// Queries asked and not yet answered.
	public int LightQueriesPending => _lightRequests.Count;

	private void Enqueue(Vector3 position, Vector3 normal, bool facing, Node tree, MeshInstance3D[] ignore,
		bool skeletonsBlock, Action<LightSample> done)
	{
		ArgumentNullException.ThrowIfNull(done);
		_lightRequests.Add(new LightRequest
		{
			Position = position, Normal = normal, Facing = facing, Ignore = ignore, IgnoreTree = tree,
			SkeletonsBlock = skeletonsBlock, Done = done,
		});
	}

	private const int LightQuerySkipMax = 32; // rcgi_geometry GEO_SKIP_MAX (ranges)
	private readonly Dictionary<(Node, MeshInstance3D[], bool), (int First, int Count)> _skipOf = [];
	private readonly List<uint> _skipIds = []; // ranges: first, last

	/// The GI primitives of `tree` and every mesh below it plus the `ignore` meshes (just those) - box
	/// slots; mesh slots | GEO_MESH_BIT - into _skipIds as ranges of consecutive ids, once per request kind
	/// per batch. Only those the query would see count (rcgi_geometry GEO_LIGHT_QUERY): not reflection-only
	/// copies, and skeleton meshes' bone pieces only while `skeletons` (they block).
	private int SkipEntry(Node tree, MeshInstance3D[] ignore, bool skeletons)
	{
		if (tree != null && !IsInstanceValid(tree))
			tree = null;
		if (ignore is { Length: 0 })
			ignore = null;
		if (tree == null && ignore == null)
			return 0;
		if (!_skipOf.TryGetValue((tree, ignore, skeletons), out var e))
		{
			int first = _skipIds.Count;
			bool Ignored(MeshInstance3D n) =>
				IsInstanceValid(n) && ((ignore != null && Array.IndexOf(ignore, n) >= 0) || (tree != null && (n == tree || tree.IsAncestorOf(n))));
			// Ranges of ignored ids; ids the query never sees anyway (free slots, reflection-only copies,
			// pieces of skeleton meshes that don't block) may lie inside one, so they don't split it.
			long open = -1, last = -1;
			void Close()
			{
				if (open >= 0 && (_skipIds.Count - first) / 2 < LightQuerySkipMax)
				{
					_skipIds.Add((uint)open);
					_skipIds.Add((uint)last);
				}
				open = -1;
			}
			void Visit(uint id, bool seen, bool ignored)
			{
				if (!seen)
					return;
				if (!ignored)
					Close();
				else
				{
					if (open < 0)
						open = id;
					last = id;
				}
			}
			for (int i = 0; i < _boxes.Count; i++)
				Visit((uint)i, _boxes[i].Alive, _boxes[i].Alive && Ignored(_boxes[i].Node));
			Close();
			for (int i = 0; i < _meshes.Count; i++)
			{
				MeshSource m = _meshes[i];
				bool seen = m.Alive && !m.ReflectOnly && (skeletons || m.Skeleton == null);
				Visit((uint)i | 0x80000000u, seen, seen && Ignored(m.Node));
			}
			Close();
			e = (first / 2, (_skipIds.Count - first) / 2);
			_skipOf[(tree, ignore, skeletons)] = e;
		}
		return e.First * 64 + e.Count;
	}

	/// Main thread (RCGIManager): up to `max` of the waiting queries and the GPU input for them
	/// (rcgi_light_query.comp LqIn), or null when none wait.
	internal LightRequest[] TakeLightRequests(int max, out byte[] input, out byte[] skip, out int points)
	{
		input = null;
		skip = null;
		points = Math.Min(_lightRequests.Count, max);
		if (points == 0)
			return null;
		LightRequest[] taken = _lightRequests.GetRange(0, points).ToArray();
		_lightRequests.RemoveRange(0, points);

		var lights = new List<Light3D>();
		foreach (Light3D l in _localLights)
			if (IsInstanceValid(l) && l.IsVisibleInTree() && l.LightEnergy > 0f && l is OmniLight3D or SpotLight3D)
				lights.Add(l);
		var f = new float[16 + points * 8 + lights.Count * 16];
		DirectionalLight3D sun = Sun;
		if (sun != null && IsInstanceValid(sun) && sun.IsVisibleInTree() && sun.LightEnergy > 0f)
		{
			Vector3 d = sun.GlobalBasis.Z.Normalized();
			Color c = sun.LightColor.SrgbToLinear() * sun.LightEnergy;
			PutVec4(f, 4, d, sun.ShadowEnabled ? 1f : 2f);
			PutVec4(f, 8, new Vector3(c.R, c.G, c.B), Energy);
		}
		else
			f[11] = Energy;
		for (int i = 0; i < points; i++)
		{
			bool skeletons = taken[i].SkeletonsBlock && _skeletonMeshesAffectGi;
			PutVec4(f, 16 + i * 8, taken[i].Position, (taken[i].Facing ? 1f : 0f) + (skeletons ? 2f : 0f));
			PutVec4(f, 16 + i * 8 + 4, taken[i].Normal, SkipEntry(taken[i].IgnoreTree, taken[i].Ignore, skeletons)); // (exact in a float: < 2^24)
		}
		skip = new byte[Math.Max(_skipIds.Count, 2) * 4];
		for (int i = 0; i < _skipIds.Count; i++)
			BitConverter.TryWriteBytes(skip.AsSpan(i * 4, 4), _skipIds[i]);
		_skipOf.Clear();
		_skipIds.Clear();
		int o = 16 + points * 8;
		foreach (Light3D light in lights)
		{
			Transform3D xf = light.GlobalTransform;
			float range, decay, cosCone = -2f, coneExp = 1f;
			Vector3 dir = Vector3.Zero;
			if (light is SpotLight3D spot)
			{
				range = spot.SpotRange;
				decay = spot.SpotAttenuation;
				cosCone = Mathf.Cos(Mathf.DegToRad(spot.SpotAngle));
				coneExp = 1f / Mathf.Max(spot.SpotAngleAttenuation, 1e-4f);
				dir = -xf.Basis.Z.Normalized();
			}
			else
			{
				var omni = (OmniLight3D)light;
				range = omni.OmniRange;
				decay = omni.OmniAttenuation;
			}
			Color c = light.LightColor.SrgbToLinear() * light.LightEnergy; // (no PI: Godot's, as on screen)
			PutVec4(f, o, xf.Origin, range);
			PutVec4(f, o + 4, new Vector3(c.R, c.G, c.B), decay);
			PutVec4(f, o + 8, dir, cosCone);
			f[o + 12] = coneExp;
			f[o + 13] = light.ShadowCasterMask & CasterLayers;
			f[o + 14] = light.ShadowEnabled ? 0f : 1f;
			o += 16;
		}
		input = ToBytes(f);
		BitConverter.TryWriteBytes(input.AsSpan(0, 4), points);
		BitConverter.TryWriteBytes(input.AsSpan(4, 4), lights.Count);
		return taken;
	}

	/// Any thread: the GPU's answers for `requests` (rcgi_light_query.comp LqOut), delivered next _Process.
	internal void LightAnswered(LightRequest[] requests, byte[] output)
	{
		for (int i = 0; i < requests.Length; i++)
		{
			int at = i * 32;
			Color direct = new(), indirect = new();
			if (output != null && output.Length >= at + 32)
			{
				direct = new Color(BitConverter.ToSingle(output, at), BitConverter.ToSingle(output, at + 4), BitConverter.ToSingle(output, at + 8));
				indirect = new Color(BitConverter.ToSingle(output, at + 16), BitConverter.ToSingle(output, at + 20), BitConverter.ToSingle(output, at + 24));
			}
			_lightAnswers.Enqueue((requests[i], new LightSample(direct, indirect)));
		}
	}

	/// Main thread: puts queries the GPU couldn't take (it stopped) back at the front.
	internal void ReturnLightRequests(LightRequest[] requests) => _lightRequests.InsertRange(0, requests);

	private void DeliverLightAnswers()
	{
		while (_lightAnswers.TryDequeue(out var a))
		{
			try
			{
				a.Request.Done(a.Sample);
			}
			catch (Exception e)
			{
				GD.PushError($"GI: QueryLight callback failed: {e}");
			}
		}
	}
}
