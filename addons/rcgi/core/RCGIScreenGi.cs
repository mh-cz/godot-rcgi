using Godot;
using System;

/// Screen GI (RCGI.GiResolution): a compositor effect that runs after Godot's depth prepass, before the
/// opaque pass (rcgi_screen_gi.comp). A low-res pass does the GI lookup once per low-res pixel; a full-res
/// pass upsamples it from samples on each pixel's own surface (depth and normal match) and does the lookup
/// itself only where none matches (edges, thin things) - or for every pixel at GiResolution 1. The opaque
/// level materials just read the result (rcgi_surface): the lookup's code in the material made every
/// level pixel slower to shade, even though it rarely ran.
/// RCGI attaches it to the camera(s) like the contact shadows and hands it the materials' GI inputs.
[Tool]
public partial class RCGIScreenGi : CompositorEffect
{
	/// What the materials read: full-res irradiance, a = 1 where GI covers the pixel (RID set on the render
	/// thread).
	public readonly Texture2Drd Gi = new();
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
	}

	private volatile Inputs _in;

	private RenderingDevice _rd;
	private Rid _shader, _pipeline, _resolveShader, _resolvePipeline, _giTex, _nTex, _fullTex, _params, _nearest, _linear;
	private Vector2I _lowSize, _fullSize;
	private bool _failed, _released;
	private Godot.Collections.Array<RDUniform> _uniforms, _resolveUniforms;
	private Rid[] _bound = [];

	public RCGIScreenGi()
	{
		EffectCallbackType = EffectCallbackTypeEnum.PreOpaque;
		AccessResolvedDepth = true;
		NeedsNormalRoughness = true;
	}

	public void SetInputs(Inputs inputs) => _in = inputs;

	// What the last frame needed (render thread; low-res and full-res size), made by UpdateTextures.
	private (Vector2I Low, Vector2I Full) _wanted;

	private bool HasTextures((Vector2I Low, Vector2I Full) want) =>
		want.Low == _lowSize && want.Full == _fullSize && _fullTex.IsValid;

	/// Main thread, once per frame: if a frame needed textures of another size, they are made now - on the
	/// render thread before the next frame draws - and the materials are pointed at them.
	public void UpdateTextures()
	{
		var want = _wanted;
		if (_released || want.Full == Vector2I.Zero || HasTextures(want))
			return;
		RenderingServer.CallOnRenderThread(Callable.From(() =>
		{
			if (_released || _rd == null || HasTextures(want))
				return;
			Rid oldGi = _giTex, oldN = _nTex, oldFull = _fullTex;
			_giTex = Create(want.Low, RenderingDevice.DataFormat.R16G16B16A16Sfloat);
			_nTex = Create(want.Low, RenderingDevice.DataFormat.R8G8B8A8Unorm);
			_fullTex = Create(want.Full, RenderingDevice.DataFormat.R16G16B16A16Sfloat);
			_lowSize = want.Low;
			_fullSize = want.Full;
			Gi.TextureRdRid = _fullTex;
			RetireLater(oldGi);
			RetireLater(oldN);
			RetireLater(oldFull);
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
		// MSAA: the shaders read the multisampled depth / normals (see rcgi_screen_gi.comp), so they are
		// rebuilt when the viewport's MSAA is switched on or off.
		bool msaa = buffers.GetMsaa3D() != RenderingServer.ViewportMsaa.Disabled;
		if (_shader.IsValid && msaa != _compiledMsaa)
			FreeShaders();
		if (!_shader.IsValid && !Compile(msaa))
			return;
		Vector2I size = buffers.GetInternalSize();
		if (size.X <= 0 || size.Y <= 0)
			return;
		int scale = Math.Max(inp.Scale, 1);
		// At scale 1 there is no low-res pass: 1x1 placeholders keep the bindings valid.
		var low = scale > 1 ? new Vector2I((size.X + scale - 1) / scale, (size.Y + scale - 1) / scale) : Vector2I.One;
		if (!HasTextures((low, size)))
		{
			// Made at the start of the next frame (UpdateTextures), not here in the middle of drawing one:
			// replaced while a frame draws, the materials' bindings to them broke for good (editor).
			_wanted = (low, size);
			return;
		}
		StringName normalName = msaa ? RCGISN.normal_roughness_msaa : RCGISN.normal_roughness;
		Rid normal = buffers.HasTexture(RCGISN.forward_clustered, normalName)
			? buffers.GetTexture(RCGISN.forward_clustered, normalName) : new Rid();
		if (!normal.IsValid)
			return;

		// Params UBO (layout in rcgi_screen_gi.comp).
		var f = new float[16 + 16 + 256 + 4 + 4 + 4];
		Projection proj = data.GetViewProjection(0);
		for (int c = 0; c < 4; c++)
		{
			Vector4 col = c switch { 0 => proj.X, 1 => proj.Y, 2 => proj.Z, _ => proj.W };
			f[c * 4] = col.X; f[c * 4 + 1] = col.Y; f[c * 4 + 2] = col.Z; f[c * 4 + 3] = col.W;
		}
		Transform3D cam = data.GetCamTransform();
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
		float[] tail = [inp.VisRange, inp.NormalBias, inp.ViewBias, inp.UseVisibility ? 1f : 0f, inp.SmoothVisibility ? 1f : 0f, size.X, size.Y, 0f];
		Buffer.BlockCopy(tail, 0, bytes, o + 16, tail.Length * 4);
		if (!_params.IsValid)
			_params = _rd.UniformBufferCreate((uint)bytes.Length, bytes);
		else
			_rd.BufferUpdate(_params, 0, (uint)bytes.Length, bytes);

		// Uniform descriptions rebuilt only when a texture changes (see RCGIContactShadows).
		Rid depth = buffers.GetDepthLayer(0, msaa);
		Rid[] now = [depth, normal, _giTex, _nTex, _fullTex, probeData, irradiance, visibility, _params];
		if (_uniforms == null || !now.AsSpan().SequenceEqual(_bound))
		{
			_bound = now;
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
			paramsU.AddId(_params);
			_uniforms = [Tex(0, _nearest, depth), Tex(1, _nearest, normal), Img(2, _giTex), Img(3, _nTex),
				Tex(4, _nearest, probeData), Tex(5, _linear, irradiance), Tex(6, _nearest, visibility), paramsU];
			_resolveUniforms = [.. _uniforms, Img(8, _fullTex)];
		}

		long list = _rd.ComputeListBegin();
		if (scale > 1)
		{
			_rd.ComputeListBindComputePipeline(list, _pipeline);
			_rd.ComputeListBindUniformSet(list, UniformSetCacheRD.GetCache(_shader, 0, _uniforms), 0);
			_rd.ComputeListDispatch(list, (uint)((low.X + 7) / 8), (uint)((low.Y + 7) / 8), 1);
			_rd.ComputeListAddBarrier(list);
		}
		_rd.ComputeListBindComputePipeline(list, _resolvePipeline);
		_rd.ComputeListBindUniformSet(list, UniformSetCacheRD.GetCache(_resolveShader, 0, _resolveUniforms), 0);
		_rd.ComputeListDispatch(list, (uint)((size.X + 7) / 8), (uint)((size.Y + 7) / 8), 1);
		_rd.ComputeListEnd();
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
	// materials then failed to draw ("uniforms were never supplied for set 3") until rebound.
	private readonly System.Collections.Generic.List<(Rid Tex, int Frames)> _retired = [];

	private void RetireLater(Rid tex)
	{
		if (tex.IsValid)
			_retired.Add((tex, 3));
	}

	private void FreeRetired()
	{
		for (int i = _retired.Count - 1; i >= 0; i--)
		{
			var (tex, frames) = _retired[i];
			if (frames > 0)
			{
				_retired[i] = (tex, frames - 1);
				continue;
			}
			if (tex.IsValid)
				_rd.FreeRid(tex);
			_retired.RemoveAt(i);
		}
	}

	private bool _compiledMsaa;

	private void FreeShaders()
	{
		foreach (Rid r in new[] { _resolvePipeline, _pipeline, _resolveShader, _shader })
			if (r.IsValid)
				_rd.FreeRid(r);
		_resolvePipeline = _pipeline = _resolveShader = _shader = new Rid();
	}

	private bool Compile(bool msaa)
	{
		string src = RCGIPaths.ReadShader(RCGIPaths.Core + "/rcgi_screen_gi.comp");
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
		string ms = msaa ? "#define MSAA\n" : "";
		_shader = Build(ms, "rcgi_screen_gi");
		_resolveShader = Build(ms + "#define RESOLVE\n", "rcgi_screen_gi_resolve");
		_compiledMsaa = msaa;
		if (!_shader.IsValid || !_resolveShader.IsValid)
		{
			_failed = true;
			return false;
		}
		_pipeline = _rd.ComputePipelineCreate(_shader);
		_resolvePipeline = _rd.ComputePipelineCreate(_resolveShader);
		if (_nearest.IsValid)
			return true; // a rebuild (MSAA switched): the samplers stay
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
		RenderingDevice rd = _rd;
		Rid[] rids = [_giTex, _nTex, _fullTex, _params, _resolvePipeline, _pipeline, _resolveShader, _shader, _nearest, _linear,
			.. _retired.ConvertAll(r => r.Tex)];
		_retired.Clear();
		_giTex = _nTex = _fullTex = _params = _pipeline = _shader = _resolvePipeline = _resolveShader = _nearest = _linear = new Rid();
		_uniforms = _resolveUniforms = null;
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
