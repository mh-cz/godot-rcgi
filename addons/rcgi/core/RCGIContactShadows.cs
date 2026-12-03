using Godot;
using System;
using System.Collections.Generic;

/// Contact shadows (RCGI.ContactShadows): a compositor effect that runs after Godot's depth prepass,
/// before the opaque pass, and ray-marches each pixel a short way towards up to 4 lights through the
/// depth buffer (rcgi_contact.comp). The result is a screen mask, one channel per light, that the level
/// materials multiply each light's direct light with (rcgi_surface light()).
///
/// Done here and not in the materials: a material that reads the depth texture is moved out of the
/// opaque pass by the engine, and then the depth buffer it reads doesn't contain the level.
/// RCGI attaches it to the camera(s) and feeds it the lights each frame. Several cameras: like the screen
/// GI (RCGIScreenGi), one mask sized for the biggest view, each view in its top-left corner, the materials
/// using only samples of their own depth (MaskDepth); per view its own params buffer and uniforms.
[Tool]
public partial class RCGIContactShadows : CompositorEffect
{
	/// What the materials sample (its RID is set on the render thread once the mask exists).
	public readonly Texture2Drd Mask = new();
	/// View depth of each mask sample (reduced resolution: the materials upsample by it).
	public readonly Texture2Drd MaskDepth = new();
	/// The mask exists: the materials may be given Mask (with no texture behind it they fail to draw).
	public bool Ready => _maskTex.IsValid;

	// Set by RCGI on the main thread: world-space lights (xyz position or direction to the light,
	// w = 1 point / spot, 2 directional, 0 unused), march lengths, strength, thickness.
	private volatile float[] _lights = new float[16];
	private volatile float[] _ranges = new float[4];
	private volatile float[] _reach = new float[4];
	private volatile float _strength, _thickness = 0.3f;
	private volatile int _scale = 1, _steps = 8;

	private RenderingDevice _rd;
	private Rid _maskTex, _depthTex, _sampler;
	private Vector2I _maskSize;
	private bool _failed, _released;
	// Per MSAA mode (viewports may differ): [0] without, [1] with.
	private readonly Rid[] _shader = new Rid[2], _pipeline = new Rid[2];

	/// One camera's view (keyed by its viewport's render buffers).
	private sealed class View
	{
		public Rid Params;
		public Godot.Collections.Array<RDUniform> Uniforms;
		public Rid[] Bound = [];
		public long LastTick;
	}

	private readonly Dictionary<ulong, View> _views = [];
	private readonly RCGIViewSizes _sizes = new();
	private long _tick; // frames (UpdateTextures calls, main thread)

	public RCGIContactShadows()
	{
		EffectCallbackType = EffectCallbackTypeEnum.PreOpaque;
		AccessResolvedDepth = true;
	}

	/// Main thread, once per frame: a mask big enough for every view, made before the next frame draws
	/// (sizes: RCGIViewSizes).
	public void UpdateTextures()
	{
		if (_released)
			return;
		_tick++;
		if (_sizes.Take(_maskSize, Vector2I.Zero, _maskTex.IsValid) is not var (want, _))
			return;
		RenderingServer.CallOnRenderThread(Callable.From(() =>
		{
			if (_released || _rd == null || (want == _maskSize && _maskTex.IsValid))
				return;
			Rid old = _maskTex, oldDepth = _depthTex;
			_maskTex = Create(want, RenderingDevice.DataFormat.R8G8B8A8Unorm);
			_depthTex = Create(want, RenderingDevice.DataFormat.R16Sfloat);
			_maskSize = want;
			Mask.TextureRdRid = _maskTex;
			MaskDepth.TextureRdRid = _depthTex;
			RetireLater(old);
			RetireLater(oldDepth);
		}));
	}

	private Rid Create(Vector2I size, RenderingDevice.DataFormat format) => _rd.TextureCreate(new RDTextureFormat
	{
		Format = format,
		Width = (uint)size.X,
		Height = (uint)size.Y,
		UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
			| RenderingDevice.TextureUsageBits.CanUpdateBit,
	}, new RDTextureView());

	/// Mask resolution (full-res pixels per mask pixel, 1-4) and march steps per light.
	public void SetQuality(int scale, int steps)
	{
		_scale = Math.Clamp(scale, 1, 4);
		_steps = Math.Clamp(steps, 1, 64);
	}

	/// reach: each light's range (m; directional lights: any), beyond which it isn't marched towards.
	public void SetLights(float[] worldLights, float[] ranges, float[] reach, float strength, float thickness)
	{
		_reach = reach;
		_lights = worldLights;
		_ranges = ranges;
		_strength = strength;
		_thickness = thickness;
	}

	public override void _RenderCallback(int effectCallbackType, RenderData renderData)
	{
		if (effectCallbackType != (int)EffectCallbackTypeEnum.PreOpaque || _failed || _released)
			return;
		if (renderData.GetRenderSceneBuffers() is not RenderSceneBuffersRD buffers || renderData.GetRenderSceneData() is not RenderSceneData data)
			return;
		_rd ??= RenderingServer.GetRenderingDevice();
		FreeRetired();
		bool msaa = buffers.GetMsaa3D() != RenderingServer.ViewportMsaa.Disabled;
		int m = msaa ? 1 : 0;
		if (!_shader[m].IsValid && !Compile(msaa))
			return;
		Vector2I size = buffers.GetInternalSize();
		if (size.X <= 0 || size.Y <= 0)
			return;
		int scale = _scale;
		var low = new Vector2I((size.X + scale - 1) / scale, (size.Y + scale - 1) / scale);
		bool fits = _maskTex.IsValid && low.X <= _maskSize.X && low.Y <= _maskSize.Y;
		_sizes.Need(low, Vector2I.Zero, fits);
		if (!fits)
			return; // made before the next frame (UpdateTextures; see RCGIScreenGi)

		ulong key = buffers.GetInstanceId();
		if (!_views.TryGetValue(key, out View view))
		{
			PruneViews();
			_views[key] = view = new View();
		}
		view.LastTick = _tick;

		// Lights to view space.
		Transform3D toView = data.GetCamTransform().AffineInverse();
		float[] world = _lights, ranges = _ranges, reach = _reach;
		var f = new float[16 + 16 + 4 + 4 + 4 + 4];
		Projection proj = data.GetViewProjection(0);
		for (int c = 0; c < 4; c++)
		{
			Vector4 col = c switch { 0 => proj.X, 1 => proj.Y, 2 => proj.Z, _ => proj.W };
			f[c * 4] = col.X; f[c * 4 + 1] = col.Y; f[c * 4 + 2] = col.Z; f[c * 4 + 3] = col.W;
		}
		for (int k = 0; k < 4; k++)
		{
			float w = world[k * 4 + 3];
			var v = new Vector3(world[k * 4], world[k * 4 + 1], world[k * 4 + 2]);
			Vector3 vl = w == 1f ? toView * v : w == 2f ? (toView.Basis * v).Normalized() : Vector3.Zero;
			f[16 + k * 4] = vl.X; f[16 + k * 4 + 1] = vl.Y; f[16 + k * 4 + 2] = vl.Z; f[16 + k * 4 + 3] = w;
			f[32 + k] = ranges[k];
			f[36 + k] = reach[k];
		}
		f[40] = _strength;
		f[41] = _thickness;
		f[42] = size.X;
		f[43] = size.Y;
		byte[] bytes = new byte[f.Length * 4];
		Buffer.BlockCopy(f, 0, bytes, 0, bytes.Length);
		BitConverter.TryWriteBytes(bytes.AsSpan(44 * 4), scale); // ivec4 info
		BitConverter.TryWriteBytes(bytes.AsSpan(45 * 4), _steps);
		if (!view.Params.IsValid)
			view.Params = _rd.UniformBufferCreate((uint)bytes.Length, bytes);
		else
			_rd.BufferUpdate(view.Params, 0, (uint)bytes.Length, bytes);

		// The uniform descriptions are built once per view and only re-pointed when a texture changes: new
		// RDUniform objects every frame piled up as C# wrappers until a GC (thousands reported leaked at exit).
		Rid depth = buffers.GetDepthLayer(0, msaa);
		Rid[] now = [depth, _maskTex, _depthTex, view.Params];
		if (view.Uniforms == null || !now.AsSpan().SequenceEqual(view.Bound))
		{
			view.Bound = now;
			var depthU = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 0 };
			depthU.AddId(_sampler);
			depthU.AddId(depth);
			var maskU = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 1 };
			maskU.AddId(_maskTex);
			var paramsU = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 2 };
			paramsU.AddId(view.Params);
			var maskDepthU = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 3 };
			maskDepthU.AddId(_depthTex);
			view.Uniforms = [depthU, maskU, paramsU, maskDepthU];
		}
		Rid set = UniformSetCacheRD.GetCache(_shader[m], 0, view.Uniforms);

		long list = _rd.ComputeListBegin();
		_rd.ComputeListBindComputePipeline(list, _pipeline[m]);
		_rd.ComputeListBindUniformSet(list, set, 0);
		_rd.ComputeListDispatch(list, (uint)((low.X + 7) / 8), (uint)((low.Y + 7) / 8), 1);
		_rd.ComputeListEnd();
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
			_views.Remove(key);
		}
	}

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

	private bool Compile(bool msaa)
	{
		string src = "#version 450\n" + (msaa ? "#define MSAA\n" : "") + RCGIPaths.ReadShader(RCGIPaths.Core + "/rcgi_contact.comp");
		RDShaderSpirV spirv = _rd.ShaderCompileSpirVFromSource(new RDShaderSource
		{
			Language = RenderingDevice.ShaderLanguage.Glsl,
			SourceCompute = src,
		});
		if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
		{
			GD.PushError($"GI: contact shadow shader failed to compile:\n{spirv.CompileErrorCompute}");
			_failed = true;
			return false;
		}
		int m = msaa ? 1 : 0;
		_shader[m] = _rd.ShaderCreateFromSpirV(spirv, "rcgi_contact");
		_pipeline[m] = _rd.ComputePipelineCreate(_shader[m]);
		if (_sampler.IsValid)
			return true; // the other MSAA mode's shader made it
		_sampler = _rd.SamplerCreate(new RDSamplerState
		{
			MagFilter = RenderingDevice.SamplerFilter.Nearest,
			MinFilter = RenderingDevice.SamplerFilter.Nearest,
		});
		return true;
	}

	/// Frees the GPU resources on the render thread (queued after any frame still using them). Called when
	/// RCGI detaches it, while the renderer still runs: left to the object's finalizer, at quit that came
	/// after the renderer shut down (a fatal "free outside the render thread"). Not usable afterwards.
	public void Release()
	{
		if (_released)
			return;
		_released = true;
		Mask.TextureRdRid = new Rid();
		MaskDepth.TextureRdRid = new Rid();
		RenderingDevice rd = _rd;
		var rids = new List<Rid> { _maskTex, _depthTex, _sampler };
		rids.AddRange(_pipeline);
		rids.AddRange(_shader);
		foreach (View view in _views.Values)
			rids.Add(view.Params);
		rids.AddRange(_retired.ConvertAll(r => r.Tex));
		_retired.Clear();
		_views.Clear();
		_maskTex = _depthTex = _sampler = new Rid();
		Array.Clear(_shader);
		Array.Clear(_pipeline);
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
