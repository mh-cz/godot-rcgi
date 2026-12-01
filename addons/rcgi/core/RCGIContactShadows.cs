using Godot;
using System;

/// Contact shadows (RCGIScene.ContactShadows): a compositor effect that runs after Godot's depth prepass,
/// before the opaque pass, and ray-marches each pixel a short way towards up to 4 lights through the
/// depth buffer (rcgi_contact.comp). The result is a screen mask, one channel per light, that the level
/// materials multiply each light's direct light with (rcgi_surface light()).
///
/// Done here and not in the materials: a material that reads the depth texture is moved out of the
/// opaque pass by the engine, and then the depth buffer it reads doesn't contain the level.
/// RCGIScene attaches it to the camera(s) and feeds it the lights each frame.
[Tool]
public partial class RCGIContactShadows : CompositorEffect
{
	/// What the materials sample (its RID is set on the render thread once the mask exists).
	public readonly Texture2Drd Mask = new();
	/// The mask exists: the materials may be given Mask (with no texture behind it they fail to draw).
	public bool Ready => _maskTex.IsValid;

	// Set by RCGIScene on the main thread: world-space lights (xyz position or direction to the light,
	// w = 1 point / spot, 2 directional, 0 unused), march lengths, strength, thickness.
	private volatile float[] _lights = new float[16];
	private volatile float[] _ranges = new float[4];
	private volatile float _strength, _thickness = 0.3f, _softness;

	private RenderingDevice _rd;
	private Rid _shader, _pipeline, _maskTex, _params, _sampler;
	private Rid _blurShader, _blurPipeline, _rawTex, _tmpTex; // softening: march -> raw, x -> tmp, y -> mask
	private Vector2I _maskSize;
	private bool _failed;

	public RCGIContactShadows()
	{
		EffectCallbackType = EffectCallbackTypeEnum.PreOpaque;
		AccessResolvedDepth = true;
	}

	public void SetLights(float[] worldLights, float[] ranges, float strength, float thickness, float softness)
	{
		_softness = softness;
		_lights = worldLights;
		_ranges = ranges;
		_strength = strength;
		_thickness = thickness;
	}

	public override void _RenderCallback(int effectCallbackType, RenderData renderData)
	{
		if (effectCallbackType != (int)EffectCallbackTypeEnum.PreOpaque || _failed)
			return;
		if (renderData.GetRenderSceneBuffers() is not RenderSceneBuffersRD buffers || renderData.GetRenderSceneData() is not RenderSceneData data)
			return;
		_rd ??= RenderingServer.GetRenderingDevice();
		if (!_shader.IsValid && !Compile())
			return;
		Vector2I size = buffers.GetInternalSize();
		if (size.X <= 0 || size.Y <= 0)
			return;
		if (size != _maskSize || !_maskTex.IsValid)
		{
			Rid old = _maskTex; // freed after the materials point at the new one (never at nothing)
			_maskTex = CreateMaskTexture(size);
			_maskSize = size;
			Mask.TextureRdRid = _maskTex;
			foreach (Rid r in new[] { old, _rawTex, _tmpTex })
				if (r.IsValid)
					_rd.FreeRid(r);
			_rawTex = _tmpTex = new Rid();
		}
		bool soft = _softness > 0f;
		if (soft && !_rawTex.IsValid)
		{
			_rawTex = CreateMaskTexture(size);
			_tmpTex = CreateMaskTexture(size);
		}

		// Lights to view space.
		Transform3D toView = data.GetCamTransform().AffineInverse();
		float[] world = _lights, ranges = _ranges;
		var f = new float[16 + 16 + 4 + 4];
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
			Vector3 view = w == 1f ? toView * v : w == 2f ? (toView.Basis * v).Normalized() : Vector3.Zero;
			f[16 + k * 4] = view.X; f[16 + k * 4 + 1] = view.Y; f[16 + k * 4 + 2] = view.Z; f[16 + k * 4 + 3] = w;
			f[32 + k] = ranges[k];
		}
		f[36] = _strength;
		f[37] = _thickness;
		f[38] = size.X;
		f[39] = size.Y;
		byte[] bytes = new byte[f.Length * 4];
		Buffer.BlockCopy(f, 0, bytes, 0, bytes.Length);
		if (!_params.IsValid)
			_params = _rd.UniformBufferCreate((uint)bytes.Length, bytes);
		else
			_rd.BufferUpdate(_params, 0, (uint)bytes.Length, bytes);

		Rid depth = buffers.GetDepthLayer(0);
		var depthU = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = 0 };
		depthU.AddId(_sampler);
		depthU.AddId(depth);
		var paramsU = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 2 };
		paramsU.AddId(_params);
		RDUniform Img(int binding, Rid tex)
		{
			var u = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = binding };
			u.AddId(tex);
			return u;
		}
		uint gx = (uint)((size.X + 7) / 8), gy = (uint)((size.Y + 7) / 8);
		long list = _rd.ComputeListBegin();
		_rd.ComputeListBindComputePipeline(list, _pipeline);
		_rd.ComputeListBindUniformSet(list, UniformSetCacheRD.GetCache(_shader, 0, [depthU, Img(1, soft ? _rawTex : _maskTex), paramsU]), 0);
		_rd.ComputeListDispatch(list, gx, gy, 1);
		if (soft)
		{
			// Two passes, x then y: raw -> tmp -> mask.
			_rd.ComputeListBindComputePipeline(list, _blurPipeline);
			Rid[] from = [_rawTex, _tmpTex], to = [_tmpTex, _maskTex];
			for (int axis = 0; axis < 2; axis++)
			{
				_rd.ComputeListAddBarrier(list);
				_rd.ComputeListBindUniformSet(list, UniformSetCacheRD.GetCache(_blurShader, 0,
					[depthU, Img(1, to[axis]), paramsU, Img(3, from[axis])]), 0);
				byte[] push = new byte[16];
				Buffer.BlockCopy(new float[] { axis == 0 ? 1f : 0f, axis == 1 ? 1f : 0f, _softness, 0f }, 0, push, 0, 16);
				_rd.ComputeListSetPushConstant(list, push, 16);
				_rd.ComputeListDispatch(list, gx, gy, 1);
			}
		}
		_rd.ComputeListEnd();
	}

	private Rid CreateMaskTexture(Vector2I size) => _rd.TextureCreate(new RDTextureFormat
	{
		Format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
		Width = (uint)size.X,
		Height = (uint)size.Y,
		UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit
			| RenderingDevice.TextureUsageBits.CanUpdateBit,
	}, new RDTextureView());

	private bool Compile()
	{
		string src = FileAccess.GetFileAsString(RCGIPaths.Core + "/rcgi_contact.comp");
		Rid Build(string defines, string name)
		{
			RDShaderSpirV spirv = _rd.ShaderCompileSpirVFromSource(new RDShaderSource
			{
				Language = RenderingDevice.ShaderLanguage.Glsl,
				SourceCompute = "#version 450\n" + defines + src,
			});
			if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
			{
				GD.PushError($"GI: contact shadow shader ({name}) failed to compile:\n{spirv.CompileErrorCompute}");
				return new Rid();
			}
			return _rd.ShaderCreateFromSpirV(spirv, name);
		}
		_shader = Build("", "rcgi_contact");
		_blurShader = Build("#define BLUR\n", "rcgi_contact_blur");
		if (!_shader.IsValid || !_blurShader.IsValid)
		{
			_failed = true;
			return false;
		}
		_pipeline = _rd.ComputePipelineCreate(_shader);
		_blurPipeline = _rd.ComputePipelineCreate(_blurShader);
		_sampler = _rd.SamplerCreate(new RDSamplerState
		{
			MagFilter = RenderingDevice.SamplerFilter.Nearest,
			MinFilter = RenderingDevice.SamplerFilter.Nearest,
		});
		return true;
	}

	/// Frees the GPU resources (render thread).
	public void ReleaseGpu()
	{
		if (_rd == null)
			return;
		Mask.TextureRdRid = new Rid();
		foreach (Rid r in new[] { _maskTex, _rawTex, _tmpTex, _params, _blurPipeline, _blurShader, _pipeline, _shader, _sampler })
			if (r.IsValid)
				_rd.FreeRid(r);
		_maskTex = _rawTex = _tmpTex = _params = _blurPipeline = _blurShader = _pipeline = _shader = _sampler = new Rid();
		_maskSize = Vector2I.Zero;
	}

	public override void _Notification(int what)
	{
		if (what == NotificationPredelete && _rd != null)
		{
			RenderingDevice rd = _rd;
			Rid[] rids = [_maskTex, _rawTex, _tmpTex, _params, _blurPipeline, _blurShader, _pipeline, _shader, _sampler];
			Mask.TextureRdRid = new Rid();
			RenderingServer.CallOnRenderThread(Callable.From(() =>
			{
				foreach (Rid r in rids)
					if (r.IsValid)
						rd.FreeRid(r);
			}));
		}
	}
}
