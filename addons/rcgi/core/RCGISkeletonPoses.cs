using Godot;

/// One skeleton's bone poses as drawn (RCGI.BonePose): read in its skeleton_updated signal, while
/// SkeletonModifier3D results are still in place. A script of its own (not a lambda or a nested class)
/// so its connection stays valid over a C# reload in the editor; RCGI disconnects it before one anyway.
public partial class RCGISkeletonPoses : RefCounted
{
	public Skeleton3D Skeleton;
	public Transform3D[] Poses = [];
	public bool Fresh; // updated at least once (else read directly)

	public Callable Hook => new(this, MethodName.OnUpdated);

	public void OnUpdated()
	{
		if (!IsInstanceValid(Skeleton))
			return;
		int n = Skeleton.GetBoneCount();
		if (Poses == null || Poses.Length != n)
			Poses = new Transform3D[n];
		for (int i = 0; i < n; i++)
			Poses[i] = Skeleton.GetBoneGlobalPose(i);
		Fresh = true;
	}
}
