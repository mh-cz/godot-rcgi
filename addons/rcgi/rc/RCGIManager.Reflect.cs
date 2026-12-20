using Godot;

/// Traced reflections (RCGI.Reflections, drawn by RCGIScreenGi): the reflection pass traces the same scene
/// and shades its hits like the RC trace pass does (rc_scene: sun, lamps with shadow rays, emission, the
/// probes' irradiance), so it is compiled from the same parts and reads this manager's buffers through a
/// set 0 of its own. Set 1 (the view's depth, normals, output) belongs to RCGIScreenGi.
public partial class RCGIManager
{
	// Per MSAA mode of the view (the shader reads its depth / normals): [0] without, [1] with.
	private readonly Rid[] _reflectShader = new Rid[2], _reflectPipeline = new Rid[2], _reflectSet = new Rid[2];
	private bool _reflectFailed;

	/// Render thread: the reflection pass's shader, pipeline and set 0 for a view with or without MSAA, made
	/// on first use. Set 0 is remade when the buffers it uses were replaced (RD freed it with them).
	/// False while the manager has no GPU state (starting, or gone).
	public bool ReflectBindings(bool msaa, out Rid shader, out Rid pipeline, out Rid set0)
	{
		shader = pipeline = set0 = new Rid();
		if (!_gpuReady || _rd == null || _reflectFailed)
			return false;
		int m = msaa ? 1 : 0;
		if (!_reflectShader[m].IsValid)
		{
			_reflectShader[m] = CompileShader(msaa ? "rcgi_reflect_msaa" : "rcgi_reflect", msaa ? "#define MSAA\n#define GEO_REFLECTIONS" : "#define GEO_REFLECTIONS",
				"rc_common", "rc_regions", "core/rcgi_geometry", "rc_scene", "core/rcgi_reflect");
			if (!_reflectShader[m].IsValid)
			{
				_reflectFailed = true;
				return false;
			}
			_reflectPipeline[m] = _rd.ComputePipelineCreate(_reflectShader[m]);
		}
		if (!_reflectSet[m].IsValid || !_rd.UniformSetIsValid(_reflectSet[m]))
			_reflectSet[m] = SceneSet(_reflectShader[m]);
		shader = _reflectShader[m];
		pipeline = _reflectPipeline[m];
		set0 = _reflectSet[m];
		return set0.IsValid;
	}

	// The trace pass's set without its ray outputs and caches: the scene, its lights and the probes.
	private Rid SceneSet(Rid shader)
	{
		RDUniform U(RenderingDevice.UniformType type, int binding, Rid rid)
		{
			var u = new RDUniform { UniformType = type, Binding = binding };
			u.AddId(rid);
			return u;
		}
		RDUniform Sampled(int binding, Rid sampler, Rid texture)
		{
			var u = new RDUniform { UniformType = RenderingDevice.UniformType.SamplerWithTexture, Binding = binding };
			u.AddId(sampler);
			u.AddId(texture);
			return u;
		}
		const RenderingDevice.UniformType Ubo = RenderingDevice.UniformType.UniformBuffer;
		const RenderingDevice.UniformType Ssbo = RenderingDevice.UniformType.StorageBuffer;
		return _rd.UniformSetCreate(
		[
			U(Ubo, 0, _paramsBuffer), U(Ssbo, 1, _boxBuffer), U(Ssbo, 15, _bvhBuffer), U(Ssbo, 16, _bvhPrimBuffer), U(Ssbo, 19, _instanceBuffer),
			U(Ssbo, 20, _blasBuffer), U(Ssbo, 21, _triBuffer), U(Ssbo, 23, _hitPageBuffer), U(Ssbo, 25, _terrainBuffer),
			U(Ssbo, 26, _terrainHeightBuffer), U(Ssbo, 29, _tbvhBuffer), U(Ssbo, 30, _tbvhPrimBuffer), Sampled(37, _texSampler, _texAtlas),
			Sampled(3, _linearSampler, _irrTex), Sampled(4, _nearestSampler, _visTex), U(Ssbo, 5, _cascadeBuffer),
			U(Ssbo, 6, _probeDataBuffer), U(Ssbo, 8, _lightBuffer), U(Ssbo, 14, _regionBuffer),
		], shader, 0);
	}

	// Moving lights' bounce (RCGI.DynamicLightsInProbes off, core/rcgi_vpl.comp): rays from each light into
	// the scene, their hits the points the screen GI pass lights from. Compiled like the reflection pass.
	private Rid _vplShader, _vplPipeline, _vplSet;
	private bool _vplFailed;

	/// Render thread: the moving-light bounce pass's shader, pipeline and set 0 (as ReflectBindings).
	public bool VplBindings(out Rid shader, out Rid pipeline, out Rid set0)
	{
		shader = pipeline = set0 = new Rid();
		if (!_gpuReady || _rd == null || _vplFailed)
			return false;
		if (!_vplShader.IsValid)
		{
			_vplShader = CompileShader("rcgi_vpl", "#define GEO_REFLECTIONS", "rc_common", "rc_regions", "core/rcgi_geometry", "rc_scene", "core/rcgi_vpl");
			if (!_vplShader.IsValid)
			{
				_vplFailed = true;
				return false;
			}
			_vplPipeline = _rd.ComputePipelineCreate(_vplShader);
		}
		if (!_vplSet.IsValid || !_rd.UniformSetIsValid(_vplSet))
			_vplSet = SceneSet(_vplShader);
		shader = _vplShader;
		pipeline = _vplPipeline;
		set0 = _vplSet;
		return set0.IsValid;
	}

	private Rid[] ReflectRids() => [.. _reflectSet, .. _reflectPipeline, .. _reflectShader, _vplSet, _vplPipeline, _vplShader];
}
