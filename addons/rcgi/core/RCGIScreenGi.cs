using Godot;
using System;
using System.Collections.Generic;

/// Screen GI (RCGI.GiResolution): a compositor effect that runs after Godot's depth prepass, before the
/// opaque pass (rcgi_screen_gi.comp). A low-res pass does the GI lookup once per low-res pixel; a full-res
/// pass upsamples it from samples on each pixel's own surface (depth and normal match) and does the lookup
/// itself only where none matches (edges, thin things) - or for every pixel at GiResolution 1. The opaque
/// level materials just read the result (rcgi_surface): the lookup's code in the material made every
/// level pixel slower to shade, even though it rarely ran.
///
/// Several cameras (the main view, SubViewport cameras such as mirrors): the materials are shared, so
/// they all read the same texture. Each camera's pass writes its view into the top-left corner of it just
/// before that viewport's opaque pass reads it, the textures are sized for the biggest view, and every
/// texel carries the view depth it was made for, so a material only uses texels of its own view
/// (rcgi_surface). Per view: its own params buffer and uniform sets.
/// RCGI attaches it to the cameras like the contact shadows and hands it the materials' GI inputs.
///
/// Also the traced reflections (RCGI.Reflections, rcgi_reflect.comp): a third pass per view, compiled and
/// bound by the RC manager (it traces the manager's scene), into a full-res texture shared the same way.
[Tool]
public partial class RCGIScreenGi : CompositorEffect
{
	/// What the materials read: full-res irradiance, a = view depth (negative: no GI there; RID set on the
	/// render thread).
	public readonly Texture2Drd Gi = new();
	/// The reflections the materials read: rgb = radiance along the mirror direction, a = view depth
	/// (negative: none here).
	public readonly Texture2Drd Reflection = new();
	public bool Ready => _fullTex.IsValid;

	/// The materials' GI inputs (RCGI, main thread): a new object each time something changes.
	public sealed class Inputs
	{
		// The materials' Texture2Drd objects, not their RIDs: RCGIManager replaces and frees the atlases on the
		// render thread (atlas growth, Blur off), and a RID copied on the main thread was then bound after
		// being freed ("Texture (binding: 5) is not a valid texture"). Read when the effect draws.
		public Texture2Drd ProbeData, Irradiance, Visibility;
		public float[] RegionTable = new float[64 * 4];
		public int RegionCount, VisRes = 12, Tile = 8, Scale = 2;
		public float VisRange = 2f, NormalBias = 0.25f, ViewBias = 0.25f;
		public bool UseVisibility = true, SmoothVisibility = true;
		// Reflections: traced by this manager (null or Reflections off: none).
		public RCGIManager Rc;
		public bool Reflections;
		public float ReflectRoughness = 0.4f, ReflectDistance = 100f, Energy = 1f;
		public int ReflectScale = 1; // full-res pixels per reflection texel
		public int ReflectShadowed = 4; // lamps shadowed per reflection hit
		public float ReflectBlur = 1f; // glossy blur strength (0 = none)
		public bool ReflectTemporal = true; // a 1 / ReflectSpread² of the rays per frame, the rest from earlier frames
		public int ReflectSpread = 2;
		public int ReflectBounces = 2; // surfaces along a reflection's path (mirrors in mirrors)
	}

	private volatile Inputs _in;

	/// Objects moving now (RCGIManager.PushMoverBoxes, main thread): 12 floats per box, the rows of world ->
	/// box space (|x|, |y|, |z| < 1 inside), at most MaxMovers. Packed after the params (rcgi_screen_gi.comp).
	public volatile float[] Movers = [];
	public volatile int MoversCurrent; // the first ones, where they are now; the rest where they were lately
	public const int MaxMovers = 16;

	/// Moving lights for their bounce (RCGI.DynamicLightsInProbes off; main thread, RCGI.PackDynamicLights):
	/// 20 floats each (layout in core/rcgi_vpl.comp), at most MaxDynLights; DynRays rays each.
	public volatile float[] DynLights = [];
	public volatile int DynRays = 256;
	/// The bounce's brightness (vpl flux scale) and the screen pass's factor to the probes' units.
	public volatile float DynStrength = 1f;
	/// How far each pixel's bounce goes from last frame's towards this frame's (RCGI.DynamicLightBounceBlend;
	/// 1 = at once). Per view, in the low-res pass (rcgi_screen_gi.comp rcgi_vpl_eased): needs GiResolution 2+.
	public volatile float DynBlend = 1f;
	private long _vplTick = -1; // the vpls are traced once per frame, whatever the number of views
	private long _vplTracedTick = -100;
	private (int, int, float) _vplSig;
	public const int MaxDynLights = 4, MaxDynRays = 256;
	private const int VplBytes = 48;
	private Rid _vplParams, _vplBuf, _vplSet1Shader;
	private Godot.Collections.Array<RDUniform> _vplUniforms;

	private RenderingDevice _rd;
	private Rid _giTex, _nTex, _fullTex, _reflTex, _nearest, _linear;
	// Glossy reflections: each texel's blur radius, and the horizontal pass's output (rcgi_reflect_blur.comp).
	private Rid _reflRadius, _reflTmp;
	private Rid _blurShaderH, _blurPipelineH, _blurShaderV, _blurPipelineV;
	private Vector2I _lowSize, _fullSize; // the textures' sizes: at least every view's
	private bool _failed, _released;

	// Compute shaders and pipelines per MSAA mode (viewports may differ): [0] without, [1] with.
	private readonly Rid[] _shader = new Rid[2], _pipeline = new Rid[2], _resolveShader = new Rid[2], _resolvePipeline = new Rid[2];
	// Temporal reflections (rcgi_reflect_temporal.comp), likewise per MSAA mode.
	private readonly Rid[] _temporalShader = new Rid[2], _temporalPipeline = new Rid[2];
	private bool _temporalFailed;

	/// One camera's view (keyed by its viewport's render buffers).
	private sealed class View
	{
		public Rid Params;
		public Godot.Collections.Array<RDUniform> Uniforms, ResolveUniforms, ReflectUniforms, BlurUniformsH, BlurUniformsV;
		public Rid[] Bound = [];
		public long LastTick;
		// Temporal reflections: this view's own history (ping-pong, reflection-texel size), last frame's
		// camera, and the frame count that picks which texels are traced.
		public readonly Rid[] Hist = new Rid[2], HistRadius = new Rid[2];
		// The moving lights' bounce of the last frame and this one (low-res, ping-pong on Frame).
		public readonly Rid[] VplHist = new Rid[2];
		public Vector2I VplHistSize;
		public bool VplHasPrev;
		public readonly Godot.Collections.Array<RDUniform>[] LowUniforms = new Godot.Collections.Array<RDUniform>[2],
			ResolveVplUniforms = new Godot.Collections.Array<RDUniform>[2];
		public Vector2I HistSize;
		public Projection PrevWorldToClip;
		public Vector3 PrevCamPos;
		public bool HasPrev;
		public int Frame;
		public Godot.Collections.Array<RDUniform> ReflectUniformsTemporal;
		public readonly Godot.Collections.Array<RDUniform>[] TemporalUniforms = new Godot.Collections.Array<RDUniform>[2],
			BlurUniformsTH = new Godot.Collections.Array<RDUniform>[2], BlurUniformsTV = new Godot.Collections.Array<RDUniform>[2];
	}

	private readonly Dictionary<ulong, View> _views = [];

	public RCGIScreenGi()
	{
		EffectCallbackType = EffectCallbackTypeEnum.PreOpaque;
		AccessResolvedDepth = true;
		NeedsNormalRoughness = true;
	}

	public void SetInputs(Inputs inputs) => _in = inputs;

	private readonly RCGIViewSizes _sizes = new();
	private long _tick; // frames (UpdateTextures calls, main thread)

	/// Main thread, once per frame: textures big enough for every view are made now - on the render
	/// thread before the next frame draws - and the materials pointed at them (sizes: RCGIViewSizes).
	public void UpdateTextures()
	{
		if (_released)
			return;
		_tick++;
		if (_sizes.Take(_lowSize, _fullSize, _fullTex.IsValid) is not var (wantLow, wantFull))
			return;
		RenderingServer.CallOnRenderThread(Callable.From(() =>
		{
			if (_released || _rd == null || (wantLow == _lowSize && wantFull == _fullSize && _fullTex.IsValid))
				return;
			Rid oldGi = _giTex, oldN = _nTex, oldFull = _fullTex, oldRefl = _reflTex, oldRadius = _reflRadius, oldTmp = _reflTmp;
			_giTex = Create(wantLow, RenderingDevice.DataFormat.R16G16B16A16Sfloat);
			_nTex = Create(wantLow, RenderingDevice.DataFormat.R8G8B8A8Unorm);
			_fullTex = Create(wantFull, RenderingDevice.DataFormat.R16G16B16A16Sfloat);
			_reflTex = Create(wantFull, RenderingDevice.DataFormat.R16G16B16A16Sfloat);
			_reflRadius = Create(wantFull, RenderingDevice.DataFormat.R16Sfloat);
			_reflTmp = Create(wantFull, RenderingDevice.DataFormat.R16G16B16A16Sfloat);
			_lowSize = wantLow;
			_fullSize = wantFull;
			Gi.TextureRdRid = _fullTex;
			Reflection.TextureRdRid = _reflTex;
			RetireLater(oldGi);
			RetireLater(oldN);
			RetireLater(oldFull);
			RetireLater(oldRefl);
			RetireLater(oldRadius);
			RetireLater(oldTmp);
		}));
	}

	public override void _RenderCallback(int effectCallbackType, RenderData renderData)
	{
		if (effectCallbackType != (int)EffectCallbackTypeEnum.PreOpaque || _failed || _released || _in is not Inputs inp)
			return;
		if (renderData.GetRenderSceneBuffers() is not RenderSceneBuffersRD buffers || renderData.GetRenderSceneData() is not RenderSceneData data)
			return;
		_rd ??= RenderingServer.GetRenderingDevice();
		FreeRetired();
		Rid probeData = Live(inp.ProbeData), irradiance = Live(inp.Irradiance), visibility = Live(inp.Visibility);
		if (!probeData.IsValid || !irradiance.IsValid || !visibility.IsValid)
			return;
		// MSAA: the shaders read the multisampled depth / normals (see rcgi_screen_gi.comp); both variants
		// are kept, as viewports may differ.
		bool msaa = buffers.GetMsaa3D() != RenderingServer.ViewportMsaa.Disabled;
		int m = msaa ? 1 : 0;
		if (!_shader[m].IsValid && !Compile(msaa))
			return;
		Vector2I size = buffers.GetInternalSize();
		if (size.X <= 0 || size.Y <= 0)
			return;
		int scale = Math.Max(inp.Scale, 1);
		// At scale 1 there is no low-res pass: 1x1 placeholders keep the bindings valid.
		var low = scale > 1 ? new Vector2I((size.X + scale - 1) / scale, (size.Y + scale - 1) / scale) : Vector2I.One;
		bool fits = _fullTex.IsValid && size.X <= _fullSize.X && size.Y <= _fullSize.Y && low.X <= _lowSize.X && low.Y <= _lowSize.Y;
		_sizes.Need(low, size, fits);
		// Made at the start of the next frame (UpdateTextures), not here in the middle of drawing one:
		// replaced while a frame draws, the materials' bindings to them broke for good (editor). Until then
		// this view has no GI (its materials see no texel of their own depth).
		if (!fits)
			return;
		StringName normalName = msaa ? RCGISN.normal_roughness_msaa : RCGISN.normal_roughness;
		Rid normal = buffers.HasTexture(RCGISN.forward_clustered, normalName)
			? buffers.GetTexture(RCGISN.forward_clustered, normalName) : new Rid();
		if (!normal.IsValid)
			return;

		ulong key = buffers.GetInstanceId();
		if (!_views.TryGetValue(key, out View view))
		{
			PruneViews();
			_views[key] = view = new View();
		}
		view.LastTick = _tick;

		// Temporal reflections: this view's history at its reflection-texel size.
		int rs = Math.Max(inp.ReflectScale, 1);
		var rsize = new Vector2I((size.X + rs - 1) / rs, (size.Y + rs - 1) / rs);
		bool temporal = inp.Reflections && inp.ReflectTemporal;
		if (temporal && (view.HistSize != rsize || !view.Hist[0].IsValid))
		{
			for (int k = 0; k < 2; k++)
			{
				RetireLater(view.Hist[k]);
				RetireLater(view.HistRadius[k]);
				view.Hist[k] = Create(rsize, RenderingDevice.DataFormat.R16G16B16A16Sfloat);
				view.HistRadius[k] = Create(rsize, RenderingDevice.DataFormat.R16Sfloat);
			}
			view.HistSize = rsize;
			view.HasPrev = false;
		}
		if (!temporal)
			view.HasPrev = false;
		Transform3D cam = data.GetCamTransform();
		Projection proj = data.GetViewProjection(0);
		Projection worldToClip = proj * new Projection(cam.AffineInverse());

		// Params UBO (layout in rcgi_screen_gi.comp and rcgi_reflect.comp), one per view.
		float[] movers = Movers;
		int moverCount = Math.Min(movers.Length / 12, MaxMovers);
		var f = new float[16 + 16 + 256 + 4 + 4 + 4 + 4 + 4 + 16 + 4 + 4 + MaxMovers * 12 + 4];
		Array.Copy(movers, 0, f, f.Length - 4 - MaxMovers * 12, moverCount * 12); // movers[], after misc6

		// Moving lights' bounce: this view's vpls, traced below before the GI passes.
		float[] dyn = DynLights;
		int dynCount = Math.Min(dyn.Length / 20, MaxDynLights);
		int dynRays = Math.Clamp(DynRays, 1, MaxDynRays);
		int groups = DynStrength > 0f ? dynCount : 0; // no bounce: nothing traced or summed per pixel
		bool vplOn = groups > 0 && inp.Rc is RCGIManager vrc && IsInstanceValid(vrc)
			&& vrc.VplBindings(out _, out _, out _);
		// Eased per pixel against this view's last frame (low-res pass only).
		if (view.VplHistSize != low || !view.VplHist[0].IsValid) // (at scale 1: 1x1, for the bindings)
		{
			for (int k = 0; k < 2; k++)
			{
				RetireLater(view.VplHist[k]);
				view.VplHist[k] = Create(low, RenderingDevice.DataFormat.R16G16B16A16Sfloat);
			}
			view.VplHistSize = low;
			view.VplHasPrev = false;
		}
		f[^4] = vplOn ? groups * dynRays : 0; // vpl_info
		f[^3] = 1.4f / Mathf.Pi; // irradiance from radiance x area in the probes' units, x1.4 for the further bounces the probes add (measured)
		f[^2] = Math.Clamp(DynBlend, 0.001f, 1f);
		f[^1] = view.VplHasPrev ? 1f : 0f;
		for (int c = 0; c < 4; c++)
		{
			Vector4 col = c switch { 0 => proj.X, 1 => proj.Y, 2 => proj.Z, _ => proj.W };
			f[c * 4] = col.X; f[c * 4 + 1] = col.Y; f[c * 4 + 2] = col.Z; f[c * 4 + 3] = col.W;
		}
		Vector3[] cols = [cam.Basis.Column0, cam.Basis.Column1, cam.Basis.Column2, cam.Origin];
		for (int c = 0; c < 4; c++)
		{
			f[16 + c * 4] = cols[c].X; f[16 + c * 4 + 1] = cols[c].Y; f[16 + c * 4 + 2] = cols[c].Z;
			f[16 + c * 4 + 3] = c == 3 ? 1f : 0f;
		}
		Array.Copy(inp.RegionTable, 0, f, 32, Math.Min(inp.RegionTable.Length, 256));
		byte[] bytes = new byte[f.Length * 4];
		Buffer.BlockCopy(f, 0, bytes, 0, bytes.Length);
		int o = (32 + 256) * 4; // ivec4 info
		BitConverter.TryWriteBytes(bytes.AsSpan(o), inp.RegionCount);
		BitConverter.TryWriteBytes(bytes.AsSpan(o + 4), inp.VisRes);
		BitConverter.TryWriteBytes(bytes.AsSpan(o + 8), inp.Tile);
		BitConverter.TryWriteBytes(bytes.AsSpan(o + 12), scale);
		float[] tail = [inp.VisRange, inp.NormalBias, inp.ViewBias, inp.UseVisibility ? 1f : 0f, inp.SmoothVisibility ? 1f : 0f, size.X, size.Y, moverCount,
			inp.ReflectRoughness, inp.Energy, inp.ReflectDistance, Math.Max(inp.ReflectScale, 1), // misc3, misc4: rcgi_reflect.comp
			inp.ReflectShadowed, inp.ReflectBlur, Math.Clamp(inp.ReflectBounces, 1, 4), 0f];
		Buffer.BlockCopy(tail, 0, bytes, o + 16, tail.Length * 4);
		// prev_world_to_clip, misc5 (rcgi_reflect.comp, rcgi_reflect_temporal.comp).
		int pm = o + 16 + tail.Length * 4;
		Projection prev = view.Frame > 0 ? view.PrevWorldToClip : worldToClip; // (also for the vpl easing: always last frame's)
		float[] prevF = new float[24];
		for (int c = 0; c < 4; c++)
		{
			Vector4 col = c switch { 0 => prev.X, 1 => prev.Y, 2 => prev.Z, _ => prev.W };
			prevF[c * 4] = col.X; prevF[c * 4 + 1] = col.Y; prevF[c * 4 + 2] = col.Z; prevF[c * 4 + 3] = col.W;
		}
		prevF[16] = view.Frame % 144; // a multiple of 4, 9 and 16: every spread's cycle stays whole
		prevF[17] = temporal ? 1f : 0f;
		prevF[18] = view.HasPrev ? 1f : 0f;
		prevF[19] = Math.Clamp(inp.ReflectSpread, 2, 4);
		Vector3 prevPos = view.HasPrev ? view.PrevCamPos : cam.Origin; // misc6
		prevF[20] = prevPos.X; prevF[21] = prevPos.Y; prevF[22] = prevPos.Z;
		prevF[23] = Math.Min(MoversCurrent, moverCount); // misc6.w (rcgi_screen_gi.comp)
		Buffer.BlockCopy(prevF, 0, bytes, pm, prevF.Length * 4);
		if (!view.Params.IsValid)
			view.Params = _rd.UniformBufferCreate((uint)bytes.Length, bytes);
		else
			_rd.BufferUpdate(view.Params, 0, (uint)bytes.Length, bytes);

		// Uniform descriptions rebuilt only when a texture changes (see RCGIContactShadows), per view.
		Rid depth = buffers.GetDepthLayer(0, msaa);
		EnsureVplBuffers();
		Rid[] now = [_vplBuf, view.VplHist[0], view.VplHist[1], depth, normal, _giTex, _nTex, _fullTex, _reflTex, _reflRadius, _reflTmp, probeData, irradiance, visibility, view.Params,
			view.Hist[0], view.Hist[1], view.HistRadius[0], view.HistRadius[1]];
		if (view.Uniforms == null || !now.AsSpan().SequenceEqual(view.Bound))
		{
			view.Bound = now;
			RDUniform Tex(int binding, Rid sampler, Rid tex)
			{
				var u = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = binding };
				u.AddId(sampler);
				u.AddId(tex);
				return u;
			}
			RDUniform Img(int binding, Rid tex)
			{
				var u = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = binding };
				u.AddId(tex);
				return u;
			}
			var paramsU = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 7 };
			paramsU.AddId(view.Params);
			var vplU = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 9 };
			vplU.AddId(_vplBuf);
			view.Uniforms = [Tex(0, _nearest, depth), Tex(1, _nearest, normal), Img(2, _giTex), Img(3, _nTex),
				Tex(4, _nearest, probeData), Tex(5, _linear, irradiance), Tex(6, _nearest, visibility), paramsU, vplU];
			view.ResolveUniforms = [.. view.Uniforms, Img(8, _fullTex)];
			for (int k = 0; k < 2; k++) // the low-res pass: last frame's vpl light in, this frame's out; the resolve reads this frame's
			{
				view.LowUniforms[k] = view.VplHist[0].IsValid ? [.. view.Uniforms, Img(10, view.VplHist[1 - k]), Img(11, view.VplHist[k])] : null;
				view.ResolveVplUniforms[k] = view.VplHist[0].IsValid ? [.. view.ResolveUniforms, Img(10, view.VplHist[k])] : null;
			}
			var reflParams = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 3 };
			reflParams.AddId(view.Params);
			view.ReflectUniforms = [Tex(0, _nearest, depth), Tex(1, _nearest, normal), Img(2, _reflTex), reflParams, Img(4, _reflRadius)];
			view.BlurUniformsH = [Img(0, _reflTex), Img(1, _reflRadius), Img(2, _reflTmp), reflParams];
			view.BlurUniformsV = [Img(0, _reflTmp), Img(1, _reflRadius), Img(2, _reflTex), reflParams];
			if (view.Hist[0].IsValid)
			{
				// Temporal: the reflection pass writes this frame's traced texels to _reflTmp; the temporal
				// pass turns them and the history into the materials' texture.
				view.ReflectUniformsTemporal = [Tex(0, _nearest, depth), Tex(1, _nearest, normal), Img(2, _reflTmp), reflParams, Img(4, _reflRadius)];
				for (int k = 0; k < 2; k++)
				{
					view.TemporalUniforms[k] = [Tex(0, _nearest, depth), Tex(1, _nearest, normal), Img(2, _reflTmp), reflParams,
						Img(4, view.Hist[1 - k]), Img(5, view.Hist[k]), Img(6, _reflTex),
						Img(7, _reflRadius), Img(8, view.HistRadius[1 - k]), Img(9, view.HistRadius[k])];
					// The blur after it: every texel's radius is in this frame's radius history.
					view.BlurUniformsTH[k] = [Img(0, _reflTex), Img(1, view.HistRadius[k]), Img(2, _reflTmp), reflParams];
					view.BlurUniformsTV[k] = [Img(0, _reflTmp), Img(1, view.HistRadius[k]), Img(2, _reflTex), reflParams];
				}
			}
		}

		Rid vplShader = default, vplPipeline = default, vplSet0 = default;
		vplOn = vplOn && inp.Rc.VplBindings(out vplShader, out vplPipeline, out vplSet0);
		// Traced every other frame (the pixels sum them at half rate too, rcgi_vpl_eased): a frame late at
		// worst, against the light as it was. At once when the lights or their rays change.
		var vplSig = (dynCount, dynRays, DynStrength);
		bool vplTrace = vplOn && _vplTick != _tick // other views this frame reuse it
			&& (_tick - _vplTracedTick >= 2 || vplSig != _vplSig);
		if (vplTrace)
		{
			_vplTick = _tick;
			_vplTracedTick = _tick;
			_vplSig = vplSig;
			// Params: info, then the lights (core/rcgi_vpl.comp). (Not inside the compute list: RD forbids it.)
			var vf = new float[4 + MaxDynLights * 20];
			vf[0] = dynCount; vf[1] = dynRays; vf[2] = Math.Max(DynStrength, 0f);
			Array.Copy(dyn, 0, vf, 4, dynCount * 20);
			byte[] vb = new byte[vf.Length * 4];
			Buffer.BlockCopy(vf, 0, vb, 0, vb.Length);
			_rd.BufferUpdate(_vplParams, 0, (uint)vb.Length, vb);
		}
		long list = _rd.ComputeListBegin();
		if (vplTrace)
		{
			if (_vplUniforms == null || _vplSet1Shader != vplShader)
			{
				_vplSet1Shader = vplShader;
				var pu = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
				pu.AddId(_vplParams);
				var bu = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
				bu.AddId(_vplBuf);
				_vplUniforms = [pu, bu];
			}
			_rd.ComputeListBindComputePipeline(list, vplPipeline);
			_rd.ComputeListBindUniformSet(list, vplSet0, 0);
			_rd.ComputeListBindUniformSet(list, UniformSetCacheRD.GetCache(vplShader, 1, _vplUniforms), 1);
			_rd.ComputeListDispatch(list, (uint)groups, (uint)((dynRays + 63) / 64), 1);
			_rd.ComputeListAddBarrier(list);
		}
		if (scale > 1)
		{
			_rd.ComputeListBindComputePipeline(list, _pipeline[m]);
			_rd.ComputeListBindUniformSet(list, UniformSetCacheRD.GetCache(_shader[m], 0, view.LowUniforms[view.Frame & 1]), 0);
			_rd.ComputeListDispatch(list, (uint)((low.X + 7) / 8), (uint)((low.Y + 7) / 8), 1);
			_rd.ComputeListAddBarrier(list);
		}
		_rd.ComputeListBindComputePipeline(list, _resolvePipeline[m]);
		_rd.ComputeListBindUniformSet(list, UniformSetCacheRD.GetCache(_resolveShader[m], 0, view.ResolveVplUniforms[view.Frame & 1]), 0);
		_rd.ComputeListDispatch(list, (uint)((size.X + 7) / 8), (uint)((size.Y + 7) / 8), 1);
		// Reflections: independent of the passes above (no barrier).
		bool reflected = false;
		if (inp.Reflections && inp.Rc is RCGIManager rc && IsInstanceValid(rc)
			&& rc.ReflectBindings(msaa, out Rid reflShader, out Rid reflPipeline, out Rid reflSet0))
		{
			bool useTemporal = temporal && view.TemporalUniforms[0] != null && (_temporalShader[m].IsValid || CompileTemporal(msaa));
			_rd.ComputeListBindComputePipeline(list, reflPipeline);
			_rd.ComputeListBindUniformSet(list, reflSet0, 0);
			_rd.ComputeListBindUniformSet(list, UniformSetCacheRD.GetCache(reflShader, 1,
				useTemporal ? view.ReflectUniformsTemporal : view.ReflectUniforms), 1);
			int rw = rsize.X, rh = rsize.Y;
			_rd.ComputeListDispatch(list, (uint)((rw + 7) / 8), (uint)((rh + 7) / 8), 1);
			reflected = true;
			if (useTemporal)
			{
				// This frame's traced texels + this view's history -> history and the materials' texture.
				_rd.ComputeListAddBarrier(list);
				_rd.ComputeListBindComputePipeline(list, _temporalPipeline[m]);
				_rd.ComputeListBindUniformSet(list, UniformSetCacheRD.GetCache(_temporalShader[m], 0, view.TemporalUniforms[view.Frame & 1]), 0);
				_rd.ComputeListDispatch(list, (uint)((rw + 7) / 8), (uint)((rh + 7) / 8), 1);
			}
			// Glossy blur, x then y (back into the reflection texture; temporal: not into the history).
			if (inp.ReflectBlur > 0f && (_blurShaderH.IsValid || CompileBlur()))
			{
				var blurH = useTemporal ? view.BlurUniformsTH[view.Frame & 1] : view.BlurUniformsH;
				var blurV = useTemporal ? view.BlurUniformsTV[view.Frame & 1] : view.BlurUniformsV;
				_rd.ComputeListAddBarrier(list);
				_rd.ComputeListBindComputePipeline(list, _blurPipelineH);
				_rd.ComputeListBindUniformSet(list, UniformSetCacheRD.GetCache(_blurShaderH, 0, blurH), 0);
				_rd.ComputeListDispatch(list, (uint)((rw + 7) / 8), (uint)((rh + 7) / 8), 1);
				_rd.ComputeListAddBarrier(list);
				_rd.ComputeListBindComputePipeline(list, _blurPipelineV);
				_rd.ComputeListBindUniformSet(list, UniformSetCacheRD.GetCache(_blurShaderV, 0, blurV), 0);
				_rd.ComputeListDispatch(list, (uint)((rw + 7) / 8), (uint)((rh + 7) / 8), 1);
			}
		}
		_rd.ComputeListEnd();
		view.HasPrev = reflected && temporal;
		view.PrevWorldToClip = worldToClip;
		view.PrevCamPos = cam.Origin;
		view.VplHasPrev = scale > 1;
		view.Frame++;
	}

	// The vpl buffers (render thread), made once at their largest.
	private void EnsureVplBuffers()
	{
		if (_vplBuf.IsValid)
			return;
		_vplBuf = _rd.StorageBufferCreate((uint)(MaxDynLights * MaxDynRays * VplBytes), new byte[MaxDynLights * MaxDynRays * VplBytes]);
		_vplParams = _rd.UniformBufferCreate((uint)((4 + MaxDynLights * 20) * 4), new byte[(4 + MaxDynLights * 20) * 4]);
	}

	/// Views not drawn for a while (their viewport went away) lose their params buffers (render thread;
	/// checked when a new view appears).
	private void PruneViews()
	{
		var stale = new List<ulong>();
		foreach (var (key, view) in _views)
			if (_tick - view.LastTick > 300)
				stale.Add(key);
		foreach (ulong key in stale)
		{
			RetireLater(_views[key].Params);
			foreach (Rid r in (Rid[])[.. _views[key].Hist, .. _views[key].HistRadius, .. _views[key].VplHist])
				RetireLater(r);
			_views.Remove(key);
		}
	}

	/// The texture's current RID if it is alive on the RenderingDevice (render thread), else an empty one.
	private Rid Live(Texture2Drd t)
	{
		Rid r = t?.TextureRdRid ?? new Rid();
		return r.IsValid && _rd.TextureIsValid(r) ? r : new Rid();
	}

	private Rid Create(Vector2I size, RenderingDevice.DataFormat format) => _rd.TextureCreate(new RDTextureFormat
	{
		Format = format,
		Width = (uint)size.X,
		Height = (uint)size.Y,
		UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
			| RenderingDevice.TextureUsageBits.CanUpdateBit,
	}, new RDTextureView());

	// Textures replaced (new size) are freed a few frames later, not at once: the materials' bindings for
	// the frame being drawn still use them, and freeing a texture kills every binding that uses it -
	// materials then failed to draw ("uniforms were never supplied for set 3") until rebound. Counted in
	// frames (_tick), not render callbacks: with several cameras there are several callbacks per frame.
	private readonly List<(Rid Tex, long FreeAt)> _retired = [];

	private void RetireLater(Rid tex)
	{
		if (tex.IsValid)
			_retired.Add((tex, _tick + 4));
	}

	private void FreeRetired()
	{
		for (int i = _retired.Count - 1; i >= 0; i--)
			if (_tick >= _retired[i].FreeAt)
			{
				_rd.FreeRid(_retired[i].Tex);
				_retired.RemoveAt(i);
			}
	}

	private bool CompileBlur()
	{
		if (_blurFailed)
			return false;
		string src = RCGIPaths.ReadShader(RCGIPaths.Core + "/rcgi_reflect_blur.comp");
		Rid Build(string defines, string name)
		{
			RDShaderSpirV spirv = _rd.ShaderCompileSpirVFromSource(new RDShaderSource
			{
				Language = RenderingDevice.ShaderLanguage.Glsl,
				SourceCompute = "#version 450\n" + defines + src,
			});
			if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
			{
				GD.PushError($"GI: reflection blur shader ({name}) failed to compile:\n{spirv.CompileErrorCompute}");
				return new Rid();
			}
			return _rd.ShaderCreateFromSpirV(spirv, name);
		}
		_blurShaderH = Build("", "rcgi_reflect_blur_x");
		_blurShaderV = Build("#define VERTICAL\n", "rcgi_reflect_blur_y");
		if (!_blurShaderH.IsValid || !_blurShaderV.IsValid)
		{
			_blurFailed = true;
			return false;
		}
		_blurPipelineH = _rd.ComputePipelineCreate(_blurShaderH);
		_blurPipelineV = _rd.ComputePipelineCreate(_blurShaderV);
		return true;
	}

	private bool _blurFailed;

	private bool CompileTemporal(bool msaa)
	{
		if (_temporalFailed)
			return false;
		RDShaderSpirV spirv = _rd.ShaderCompileSpirVFromSource(new RDShaderSource
		{
			Language = RenderingDevice.ShaderLanguage.Glsl,
			SourceCompute = "#version 450\n" + (msaa ? "#define MSAA\n" : "") + RCGIPaths.ReadShader(RCGIPaths.Core + "/rcgi_reflect_temporal.comp"),
		});
		if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
		{
			GD.PushError($"GI: temporal reflection shader failed to compile:\n{spirv.CompileErrorCompute}");
			_temporalFailed = true;
			return false;
		}
		int m = msaa ? 1 : 0;
		_temporalShader[m] = _rd.ShaderCreateFromSpirV(spirv, "rcgi_reflect_temporal");
		_temporalPipeline[m] = _rd.ComputePipelineCreate(_temporalShader[m]);
		return true;
	}

	private bool Compile(bool msaa)
	{
		string src = RCGIPaths.ExpandIncludes(RCGIPaths.ReadShader(RCGIPaths.Core + "/rcgi_screen_gi.comp"));
		Rid Build(string defines, string name)
		{
			RDShaderSpirV spirv = _rd.ShaderCompileSpirVFromSource(new RDShaderSource
			{
				Language = RenderingDevice.ShaderLanguage.Glsl,
				SourceCompute = "#version 450\n" + defines + src,
			});
			if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
			{
				GD.PushError($"GI: screen GI shader ({name}) failed to compile:\n{spirv.CompileErrorCompute}");
				return new Rid();
			}
			return _rd.ShaderCreateFromSpirV(spirv, name);
		}
		int m = msaa ? 1 : 0;
		string ms = msaa ? "#define MSAA\n" : "";
		_shader[m] = Build(ms, "rcgi_screen_gi");
		_resolveShader[m] = Build(ms + "#define RESOLVE\n", "rcgi_screen_gi_resolve");
		if (!_shader[m].IsValid || !_resolveShader[m].IsValid)
		{
			_failed = true;
			return false;
		}
		_pipeline[m] = _rd.ComputePipelineCreate(_shader[m]);
		_resolvePipeline[m] = _rd.ComputePipelineCreate(_resolveShader[m]);
		if (_nearest.IsValid)
			return true; // the other MSAA mode's shaders made the samplers
		_nearest = _rd.SamplerCreate(new RDSamplerState
		{
			MagFilter = RenderingDevice.SamplerFilter.Nearest,
			MinFilter = RenderingDevice.SamplerFilter.Nearest,
		});
		_linear = _rd.SamplerCreate(new RDSamplerState
		{
			MagFilter = RenderingDevice.SamplerFilter.Linear,
			MinFilter = RenderingDevice.SamplerFilter.Linear,
			RepeatU = RenderingDevice.SamplerRepeatMode.ClampToEdge,
			RepeatV = RenderingDevice.SamplerRepeatMode.ClampToEdge,
		});
		return true;
	}

	/// Frees the GPU resources on the render thread (see RCGIContactShadows.Release).
	public void Release()
	{
		if (_released)
			return;
		_released = true;
		Gi.TextureRdRid = new Rid();
		Reflection.TextureRdRid = new Rid();
		RenderingDevice rd = _rd;
		var rids = new List<Rid> { _giTex, _nTex, _fullTex, _reflTex, _reflRadius, _reflTmp, _nearest, _linear,
			_blurPipelineH, _blurPipelineV, _blurShaderH, _blurShaderV, _vplBuf, _vplParams };
		rids.AddRange(_resolvePipeline);
		rids.AddRange(_pipeline);
		rids.AddRange(_resolveShader);
		rids.AddRange(_shader);
		foreach (View view in _views.Values)
			rids.AddRange([view.Params, .. view.Hist, .. view.HistRadius, .. view.VplHist]);
		rids.AddRange(_temporalPipeline);
		rids.AddRange(_temporalShader);
		rids.AddRange(_retired.ConvertAll(r => r.Tex));
		_retired.Clear();
		_views.Clear();
		_giTex = _nTex = _fullTex = _reflTex = _reflRadius = _reflTmp = _nearest = _linear = new Rid();
		_blurPipelineH = _blurPipelineV = _blurShaderH = _blurShaderV = _vplBuf = _vplParams = new Rid();
		Array.Clear(_shader);
		Array.Clear(_pipeline);
		Array.Clear(_resolveShader);
		Array.Clear(_resolvePipeline);
		Array.Clear(_temporalShader);
		Array.Clear(_temporalPipeline);
		if (rd == null)
			return;
		RenderingServer.CallOnRenderThread(Callable.From(() =>
		{
			foreach (Rid r in rids)
				if (r.IsValid)
					rd.FreeRid(r);
		}));
	}

	public override void _Notification(int what)
	{
		if (what == NotificationPredelete)
			Release();
	}
}
