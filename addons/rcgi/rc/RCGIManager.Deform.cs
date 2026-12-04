using Godot;
using System;

/// Deforming skeleton meshes for reflections (core/rcgi_deform.comp): every frame, before anything traces,
/// each deformed instance's triangles in this manager's shared triangle buffer are skinned to the current
/// pose and its BVH refitted. The scene (RCGI.DeformStatic / DeformFrame) packs what it needs.
public partial class RCGIManager
{
	private Rid _deformSkinShader, _deformSkinPipeline, _deformRefitShader, _deformRefitPipeline, _deformSkinSet, _deformRefitSet;
	private Rid _deformVertBuffer, _deformTriBuffer, _deformRefitBuffer, _deformJobBuffer, _deformBoneBuffer;
	private readonly uint[] _deformCaps = new uint[5];
	private bool _deformFailed;
	private int _uploadedDeformVersion = -1;
	private RCGI.DeformStaticData _deformStaticPending; // render thread

	/// Render thread, after this frame's geometry uploads (a re-upload of the triangles puts the deformed
	/// ones back at the bind pose: they are deformed again right after).
	private void RunDeform(RCGI.DeformStaticData staticData, RCGI.DeformFrameData frame)
	{
		if (staticData != null)
			_deformStaticPending = staticData; // uploaded with the next frame that deforms anything
		if (_deformFailed || frame == null || frame.Count == 0)
			return;
		if (!_deformSkinShader.IsValid)
		{
			_deformSkinShader = CompileShader("rcgi_deform_skin", "#define DEFORM_SKIN", "core/rcgi_deform");
			_deformRefitShader = CompileShader("rcgi_deform_refit", "#define DEFORM_REFIT", "core/rcgi_deform");
			if (!_deformSkinShader.IsValid || !_deformRefitShader.IsValid)
			{
				_deformFailed = true;
				return;
			}
			_deformSkinPipeline = _rd.ComputePipelineCreate(_deformSkinShader);
			_deformRefitPipeline = _rd.ComputePipelineCreate(_deformRefitShader);
		}
		bool replaced = false;
		void Upload(ref Rid buffer, int cap, byte[] data)
		{
			if (data == null || data.Length == 0)
				return;
			replaced |= Grow(ref buffer, ref _deformCaps[cap], data.Length);
			_rd.BufferUpdate(buffer, 0, (uint)data.Length, data);
		}
		if (_deformStaticPending is RCGI.DeformStaticData st)
		{
			_deformStaticPending = null;
			Upload(ref _deformVertBuffer, 0, st.Verts);
			Upload(ref _deformTriBuffer, 1, st.Tris);
			Upload(ref _deformRefitBuffer, 2, st.Refit);
		}
		if (!_deformVertBuffer.IsValid || !_deformTriBuffer.IsValid || !_deformRefitBuffer.IsValid)
			return; // no static data yet (it comes with the first frame that has deformed instances)
		Upload(ref _deformJobBuffer, 3, frame.Jobs);
		Upload(ref _deformBoneBuffer, 4, frame.Bones);

		// Remade when a buffer was replaced (freeing one frees the sets using it: the shared ones too).
		if (replaced || !_deformSkinSet.IsValid || !_rd.UniformSetIsValid(_deformSkinSet)
			|| !_deformRefitSet.IsValid || !_rd.UniformSetIsValid(_deformRefitSet))
		{
			if (_deformSkinSet.IsValid && _rd.UniformSetIsValid(_deformSkinSet))
				_rd.FreeRid(_deformSkinSet);
			if (_deformRefitSet.IsValid && _rd.UniformSetIsValid(_deformRefitSet))
				_rd.FreeRid(_deformRefitSet);
			Godot.Collections.Array<RDUniform> Uniforms() =>
			[
				Ssbo(0, _blasBuffer), Ssbo(1, _triBuffer), Ssbo(2, _deformVertBuffer), Ssbo(3, _deformTriBuffer),
				Ssbo(4, _deformRefitBuffer), Ssbo(5, _deformJobBuffer), Ssbo(6, _deformBoneBuffer),
			];
			_deformSkinSet = _rd.UniformSetCreate(Uniforms(), _deformSkinShader, 0);
			_deformRefitSet = _rd.UniformSetCreate(Uniforms(), _deformRefitShader, 0);
		}

		long list = _rd.ComputeListBegin();
		_rd.ComputeListBindComputePipeline(list, _deformSkinPipeline);
		_rd.ComputeListBindUniformSet(list, _deformSkinSet, 0);
		_rd.ComputeListDispatch(list, (uint)Math.Max((frame.MaxTris + 63) / 64, 1), (uint)frame.Count, 1);
		_rd.ComputeListAddBarrier(list);
		_rd.ComputeListBindComputePipeline(list, _deformRefitPipeline);
		_rd.ComputeListBindUniformSet(list, _deformRefitSet, 0);
		_rd.ComputeListDispatch(list, (uint)frame.Count, 1, 1);
		_rd.ComputeListEnd();
	}

	private static RDUniform Ssbo(int binding, Rid rid)
	{
		var u = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = binding };
		u.AddId(rid);
		return u;
	}

	/// Sets first, then pipelines, shaders and buffers (AllRids frees in this order).
	private Rid[] DeformRids() =>
	[
		_deformSkinSet, _deformRefitSet, _deformSkinPipeline, _deformRefitPipeline, _deformSkinShader, _deformRefitShader,
		_deformVertBuffer, _deformTriBuffer, _deformRefitBuffer, _deformJobBuffer, _deformBoneBuffer,
	];
}
