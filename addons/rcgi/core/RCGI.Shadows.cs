using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

/// The Shadows group (see OverrideShadows): Godot's own shadow atlas, filter quality and per-lamp
/// overrides, applied every frame on the GI node itself - never on its hidden editor preview copy.
public partial class RCGI
{
	/// Read-only: how many lamps currently cast shadows, of how many shadow-casting lamps.
	public int ShadowedLamps { get; private set; }
	public int ShadowCapableLamps { get; private set; }

	private struct LampShadowState
	{
		public bool Shadow;
		public float Blur, Bias, NormalBias, Opacity;
		public int Omni;

		public readonly Godot.Collections.Array Pack() => [Shadow, Blur, Bias, NormalBias, Opacity, Omni];
		public static LampShadowState Unpack(Godot.Collections.Array a) => new()
		{
			Shadow = a[0].AsBool(), Blur = a[1].AsSingle(), Bias = a[2].AsSingle(),
			NormalBias = a[3].AsSingle(), Opacity = a[4].AsSingle(), Omni = a[5].AsInt32(),
		};
	}

	/// Per lamp (instance id): its own values and the ones last set here. Kept as metadata on the main
	/// loop, which survives C# reloads in the editor (fields don't): after a reload the lamps still hold
	/// overridden values, and without this those would be taken for (and saved as) their own.
	private static Godot.Collections.Dictionary LampShadowStates()
	{
		MainLoop loop = Engine.GetMainLoop();
		if (!loop.HasMeta(RCGISN.shadow_tuner_lamps))
			loop.SetMeta(RCGISN.shadow_tuner_lamps, new Godot.Collections.Dictionary());
		return loop.GetMeta(RCGISN.shadow_tuner_lamps).AsGodotDictionary();
	}

	private readonly HashSet<Light3D> _shadowedLamps = [];
	private int _shadowSignature;
	private List<Light3D> _shadowLamps = [];
	private int _shadowVisibility;
	private bool _shadowsApplied;
	private double _sinceShadowUpdate = double.MaxValue;

	// What is restored: the project settings (what the game's and the editor's viewports start with; kept
	// in no field, so a C# reload in the editor can't lose it).
	private static Variant ShadowSetting(string key, Variant fallback) =>
		ProjectSettings.GetSetting("rendering/lights_and_shadows/" + key, fallback);

	/// The viewports to configure: the game's, or in the editor the four 3D editor viewports.
	private List<Viewport> ShadowViewports()
	{
		var list = new List<Viewport>();
#if TOOLS
		if (Engine.IsEditorHint())
		{
			for (int i = 0; i < 4; i++)
				if (EditorInterface.Singleton.GetEditorViewport3D(i) is Viewport v)
					list.Add(v);
			return list;
		}
#endif
		if (GetViewport() is Viewport vp)
			list.Add(vp);
		return list;
	}

	private Camera3D ShadowCamera()
	{
#if TOOLS
		if (Engine.IsEditorHint())
			return EditorInterface.Singleton.GetEditorViewport3D(0)?.GetCamera3D();
#endif
		return GetViewport()?.GetCamera3D();
	}

	/// Every frame, from _Process (the GI node itself, in the game and the editor).
	private void UpdateShadows(double delta)
	{
		_sinceShadowUpdate += delta;
		int sig = ShadowSignature();
		bool changed = sig != _shadowSignature;
		_shadowSignature = sig;
		if (!OverrideShadows)
		{
			if (OverridingShadows)
				RestoreShadows();
			return;
		}
		// A lamp switched on or off: re-rank now. Waiting for the next interval could leave a lamp that just
		// became visible without its shadow slot for a few frames (MaxShadowedLamps), lighting through walls.
		int visibility = LampVisibilitySignature();
		if (visibility != _shadowVisibility)
		{
			_shadowVisibility = visibility;
			changed = true;
		}
		// Editor: the viewports re-read the project settings when those change; keep ours applied.
		if (Engine.IsEditorHint() && _sinceShadowUpdate >= ShadowUpdateInterval)
			changed |= ShadowViewports().Any(v => v.PositionalShadowAtlasSize != ShadowAtlasSize);
		if (changed)
			ApplyShadowSettings();
		if (changed || _sinceShadowUpdate >= ShadowUpdateInterval)
		{
			_sinceShadowUpdate = 0;
			ApplyLampShadows();
		}
		_shadowsApplied = true;
	}

	// After a C# reload _shadowsApplied is back to false while the lamps still hold overrides: ask the states.
	private bool OverridingShadows => _shadowsApplied || LampShadowStates().Count > 0;

	/// The node leaves the tree (or the scene is saved): everything back to the scene's / project's values.
	private void ReleaseShadows()
	{
		if (OverridingShadows)
			RestoreShadows();
	}

	private int LampVisibilitySignature()
	{
		var h = new HashCode();
		foreach (Light3D l in _shadowLamps)
			h.Add(IsInstanceValid(l) && l.IsVisibleInTree());
		return h.ToHashCode();
	}

	private int ShadowSignature()
	{
		var h = new HashCode();
		h.Add(OverrideShadows);
		h.Add(ShadowAtlasSize);
		h.Add(ShadowAtlas16Bits);
		h.Add(ShadowAtlasQuadrant0);
		h.Add(ShadowAtlasQuadrant1);
		h.Add(ShadowAtlasQuadrant2);
		h.Add(ShadowAtlasQuadrant3);
		h.Add(LampShadowFilter);
		h.Add(SunShadowSize);
		h.Add(SunShadowFilter);
		h.Add(ShadowLampsPath);
		h.Add(LampShadows);
		h.Add(MaxShadowedLamps);
		h.Add(ShadowBlur);
		h.Add(ShadowBias);
		h.Add(ShadowNormalBias);
		h.Add(ShadowOpacity);
		h.Add(OmniShadowMode);
		return h.ToHashCode();
	}

	private void ApplyShadowSettings()
	{
		foreach (Viewport vp in ShadowViewports())
		{
			vp.PositionalShadowAtlasSize = ShadowAtlasSize;
			vp.PositionalShadowAtlas16Bits = ShadowAtlas16Bits;
			vp.SetPositionalShadowAtlasQuadrantSubdiv(0, (Viewport.PositionalShadowAtlasQuadrantSubdiv)ShadowAtlasQuadrant0);
			vp.SetPositionalShadowAtlasQuadrantSubdiv(1, (Viewport.PositionalShadowAtlasQuadrantSubdiv)ShadowAtlasQuadrant1);
			vp.SetPositionalShadowAtlasQuadrantSubdiv(2, (Viewport.PositionalShadowAtlasQuadrantSubdiv)ShadowAtlasQuadrant2);
			vp.SetPositionalShadowAtlasQuadrantSubdiv(3, (Viewport.PositionalShadowAtlasQuadrantSubdiv)ShadowAtlasQuadrant3);
		}
		RenderingServer.PositionalSoftShadowFilterSetQuality((RenderingServer.ShadowQuality)LampShadowFilter);
		RenderingServer.DirectionalSoftShadowFilterSetQuality((RenderingServer.ShadowQuality)SunShadowFilter);
		RenderingServer.DirectionalShadowAtlasSetSize(SunShadowSize, ShadowSetting("directional_shadow/16_bits", true).AsBool());
	}

	private void ApplyLampShadows()
	{
		List<Light3D> lamps = _shadowLamps = CollectShadowLamps();
		// Lamps that may cast shadows: those that did in the scene.
		var candidates = new List<(float Score, Light3D L)>();
		Vector3 cam = ShadowCamera()?.GlobalPosition ?? Vector3.Zero;
		Godot.Collections.Dictionary states = LampShadowStates();
		var own = new Dictionary<Light3D, LampShadowState>();
		foreach (Light3D l in lamps)
		{
			own[l] = OwnLampShadowState(states, l);
			if (own[l].Shadow && l.IsVisibleInTree())
			{
				float dist = cam.DistanceTo(l.GlobalPosition);
				float reach = l is OmniLight3D o ? o.OmniRange : l is SpotLight3D s ? s.SpotRange : 0f;
				// Lamps whose light reaches the camera first (all score <= 0), nearest first; then by gap.
				candidates.Add((Mathf.Max(dist - reach, 0f) * 1000f + dist, l));
			}
		}
		candidates.Sort((a, b) => a.Score.CompareTo(b.Score));
		int limit = !LampShadows ? 0 : MaxShadowedLamps > 0 ? MaxShadowedLamps : int.MaxValue;
		_shadowedLamps.Clear();
		for (int i = 0; i < candidates.Count && i < limit; i++)
			_shadowedLamps.Add(candidates[i].L);
		ShadowCapableLamps = candidates.Count;
		ShadowedLamps = _shadowedLamps.Count;

		foreach (Light3D l in lamps)
		{
			LampShadowState orig = own[l];
			var set = new LampShadowState
			{
				// Hidden lamps keep their shadows (a hidden light renders none): one that is switched back on
				// must not light through walls for even a frame before the next re-rank.
				Shadow = orig.Shadow && (_shadowedLamps.Contains(l) || !l.IsVisibleInTree()),
				Blur = ShadowBlur >= 0f ? ShadowBlur : orig.Blur,
				Bias = ShadowBias >= 0f ? ShadowBias : orig.Bias,
				NormalBias = ShadowNormalBias >= 0f ? ShadowNormalBias : orig.NormalBias,
				Opacity = ShadowOpacity >= 0f ? ShadowOpacity : orig.Opacity,
				Omni = OmniShadowMode switch
				{
					OmniShadowProjection.Cube => (int)OmniLight3D.ShadowMode.Cube,
					OmniShadowProjection.DualParaboloid => (int)OmniLight3D.ShadowMode.DualParaboloid,
					_ => orig.Omni,
				},
			};
			WriteLampShadow(l, set);
			states[l.GetInstanceId()] = new Godot.Collections.Array { orig.Pack(), ReadLampShadow(l).Pack() };
		}
	}

	/// A lamp's own values: remembered from when it was first overridden, except properties that no longer
	/// hold what was set here (edited in the inspector or by game code since): those are its own again.
	private static LampShadowState OwnLampShadowState(Godot.Collections.Dictionary states, Light3D l)
	{
		LampShadowState now = ReadLampShadow(l);
		if (!states.TryGetValue(l.GetInstanceId(), out Variant v))
			return now;
		var pair = v.AsGodotArray();
		LampShadowState orig = LampShadowState.Unpack(pair[0].AsGodotArray()), set = LampShadowState.Unpack(pair[1].AsGodotArray());
		return new LampShadowState
		{
			Shadow = now.Shadow == set.Shadow ? orig.Shadow : now.Shadow,
			Blur = now.Blur == set.Blur ? orig.Blur : now.Blur,
			Bias = now.Bias == set.Bias ? orig.Bias : now.Bias,
			NormalBias = now.NormalBias == set.NormalBias ? orig.NormalBias : now.NormalBias,
			Opacity = now.Opacity == set.Opacity ? orig.Opacity : now.Opacity,
			Omni = now.Omni == set.Omni ? orig.Omni : now.Omni,
		};
	}

	private static LampShadowState ReadLampShadow(Light3D l) => new()
	{
		Shadow = l.ShadowEnabled,
		Blur = l.ShadowBlur,
		Bias = l.ShadowBias,
		NormalBias = l.ShadowNormalBias,
		Opacity = l.ShadowOpacity,
		Omni = l is OmniLight3D o ? (int)o.OmniShadowMode : 0,
	};

	private static void WriteLampShadow(Light3D l, LampShadowState st)
	{
		// Only on change: a set notifies the editor (inspector refresh, gizmo redraw).
		if (l.ShadowEnabled != st.Shadow) l.ShadowEnabled = st.Shadow;
		if (l.ShadowBlur != st.Blur) l.ShadowBlur = st.Blur;
		if (l.ShadowBias != st.Bias) l.ShadowBias = st.Bias;
		if (l.ShadowNormalBias != st.NormalBias) l.ShadowNormalBias = st.NormalBias;
		if (l.ShadowOpacity != st.Opacity) l.ShadowOpacity = st.Opacity;
		if (l is OmniLight3D omni && (int)omni.OmniShadowMode != st.Omni)
			omni.OmniShadowMode = (OmniLight3D.ShadowMode)st.Omni;
	}

	/// Put the lamps' own values back.
	private static void RestoreLampShadows()
	{
		Godot.Collections.Dictionary states = LampShadowStates();
		foreach (Variant key in states.Keys)
			if (InstanceFromId(key.AsUInt64()) is Light3D l && IsInstanceValid(l))
				WriteLampShadow(l, OwnLampShadowState(states, l));
		states.Clear();
	}

	public override void _Notification(int what)
	{
		// Editor: the scene is about to be saved. Save the lamps' own values; the overrides come back on
		// the next frame. (Not the preview copy: it never applies any.)
		if (what == NotificationEditorPreSave && !_isPreview)
			ReleaseShadows();
	}

	// The last scan: its root and the tree's node count then. Rescanned only when either changes (lights
	// added / removed, rooms streamed in), not on every re-rank: a whole-scene search isn't free.
	private Node _lampScanRoot;
	private int _lampScanNodes = -1;
	private List<Light3D> _lampScan = [];

	/// Omni and spot lights under ShadowLampsPath, or anywhere in the scene when it is empty.
	private List<Light3D> CollectShadowLamps()
	{
		Node scene = SearchRoot;
#if TOOLS
		if (Engine.IsEditorHint())
			scene = EditorInterface.Singleton.GetEditedSceneRoot();
#endif
		Node root = ShadowLampsPath.IsEmpty ? scene : PathBase.GetNodeOrNull(ShadowLampsPath);
		int nodes = GetTree().GetNodeCount();
		if (root == _lampScanRoot && nodes == _lampScanNodes && _lampScan.TrueForAll(IsInstanceValid))
			return _lampScan;
		_lampScanRoot = root;
		_lampScanNodes = nodes;
		var lamps = new List<Light3D>();
		var roots = new List<Node> { root };
		if (ShadowLampsPath.IsEmpty)
			roots.AddRange(SharedNodes());
		foreach (Node from in roots)
		{
			if (from == null)
				continue;
			if (from is OmniLight3D or SpotLight3D)
				lamps.Add((Light3D)from);
			foreach (Node n in from.FindChildren("*", "Light3D", true, false))
				if (n is OmniLight3D or SpotLight3D)
					lamps.Add((Light3D)n);
		}
		return _lampScan = lamps;
	}

	private void RestoreShadows()
	{
		_shadowsApplied = false;
		var subdiv = new[] { 1, 2, 3, 4 };
		foreach (Viewport vp in ShadowViewports())
		{
			vp.PositionalShadowAtlasSize = ShadowSetting("positional_shadow/atlas_size", 4096).AsInt32();
			vp.PositionalShadowAtlas16Bits = ShadowSetting("positional_shadow/atlas_16_bits", true).AsBool();
			for (int q = 0; q < 4; q++)
				vp.SetPositionalShadowAtlasQuadrantSubdiv(q, (Viewport.PositionalShadowAtlasQuadrantSubdiv)
					ShadowSetting($"positional_shadow/atlas_quadrant_{q}_subdiv", subdiv[q]).AsInt32());
		}
		RenderingServer.PositionalSoftShadowFilterSetQuality((RenderingServer.ShadowQuality)
			ShadowSetting("positional_shadow/soft_shadow_filter_quality", 2).AsInt32());
		RenderingServer.DirectionalSoftShadowFilterSetQuality((RenderingServer.ShadowQuality)
			ShadowSetting("directional_shadow/soft_shadow_filter_quality", 2).AsInt32());
		RenderingServer.DirectionalShadowAtlasSetSize(ShadowSetting("directional_shadow/size", 4096).AsInt32(),
			ShadowSetting("directional_shadow/16_bits", true).AsBool());
		RestoreLampShadows();
		_shadowSignature = 0;
	}
}
