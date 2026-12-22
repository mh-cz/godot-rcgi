using Godot;
using System;

/// Light at points (RCGI.QueryLight, core/rcgi_light_query.comp): each frame the waiting queries are
/// traced together through the GI's scene and read back without waiting (one batch in flight at a time).
/// Compiled like the reflection pass: set 0 is this manager's scene, set 1 the queries.
public partial class RCGIManager
{
	private const int LightQueriesPerBatch = 1024;
	private Rid _lqShader, _lqPipeline, _lqSet, _lqIn, _lqOut, _lqSkip;
	private uint _lqInCap, _lqOutCap, _lqSkipCap;
	private bool _lqFailed;
	private volatile bool _lqInFlight;

	/// Main thread, every _Process: hands the waiting queries to the GPU (when the last batch came back).
	private void SubmitLightQueries()
	{
		if (!_gpuReady || _lqFailed || _lqInFlight || _scene == null || !IsInstanceValid(_scene))
			return;
		RCGI.LightRequest[] requests = _scene.TakeLightRequests(LightQueriesPerBatch, out byte[] input, out byte[] skip, out int points);
		if (requests == null)
			return;
		_lqInFlight = true;
		RenderThread(() => TraceLightQueries(requests, input, skip, points));
	}

	private void TraceLightQueries(RCGI.LightRequest[] requests, byte[] input, byte[] skip, int points)
	{
		if (!_gpuReady || _rd == null || !LightQueryBindings())
		{
			// Stopped (or the shader failed): back to the queue, on the main thread.
			Callable.From(() =>
			{
				if (IsInstanceValid(_scene))
					_scene.ReturnLightRequests(requests);
				_lqInFlight = false;
			}).CallDeferred();
			return;
		}
		int outBytes = points * 32;
		Grow(ref _lqIn, ref _lqInCap, input.Length);
		Grow(ref _lqOut, ref _lqOutCap, outBytes);
		Grow(ref _lqSkip, ref _lqSkipCap, skip.Length);
		_rd.BufferUpdate(_lqIn, 0, (uint)input.Length, input);
		_rd.BufferUpdate(_lqSkip, 0, (uint)skip.Length, skip);
		var uIn = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 0 };
		uIn.AddId(_lqIn);
		var uOut = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 1 };
		uOut.AddId(_lqOut);
		var uSkip = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = 2 };
		uSkip.AddId(_lqSkip);
		long list = _rd.ComputeListBegin();
		_rd.ComputeListBindComputePipeline(list, _lqPipeline);
		_rd.ComputeListBindUniformSet(list, _lqSet, 0);
		_rd.ComputeListBindUniformSet(list, UniformSetCacheRD.GetCache(_lqShader, 1, [uIn, uOut, uSkip]), 1);
		_rd.ComputeListDispatch(list, (uint)GroupsFor(points, 64), 1, 1);
		_rd.ComputeListEnd();
		RCGI scene = _scene;
		_rd.BufferGetDataAsync(_lqOut, Callable.From<byte[]>(data =>
		{
			if (IsInstanceValid(scene))
				scene.LightAnswered(requests, data);
			_lqInFlight = false;
		}), 0, (uint)outBytes);
	}

	/// Render thread: the pass's shader, pipeline and set 0, made on first use (set 0 anew when the buffers
	/// it reads were replaced).
	private bool LightQueryBindings()
	{
		if (_lqFailed)
			return false;
		if (!_lqShader.IsValid)
		{
			_lqShader = CompileShader("rcgi_light_query", "#define GEO_REFLECTIONS\n#define GEO_SKIP_LIST", "rc_common", "rc_regions", "core/rcgi_geometry", "rc_scene", "core/rcgi_light_query");
			if (!_lqShader.IsValid)
			{
				_lqFailed = true;
				return false;
			}
			_lqPipeline = _rd.ComputePipelineCreate(_lqShader);
		}
		if (!_lqSet.IsValid || !_rd.UniformSetIsValid(_lqSet))
			_lqSet = SceneSet(_lqShader);
		return _lqSet.IsValid;
	}

	private Rid[] LightQueryRids() => [_lqSet, _lqPipeline, _lqShader, _lqIn, _lqOut, _lqSkip];
}
