using Godot;

/// <summary>
/// Interactable bed / shelf area in the survival landmark room.
/// Uses an Area3D so it never interferes with the static GLB collider or
/// physical consumables resting on top of the surface.
/// </summary>
public partial class SurvivalBed : Area3D
{
	[Export] public float FatigueRecoveryPerSecond { get; set; } = 0.09f;
	[Export] public float RestEyeHeightAboveSurface { get; set; } = 0.36f;
	[Export] public float SurfaceHalfHeight { get; set; } = 0.28f;

	/// <summary>
	/// Returns the world-space camera position and gentle look direction
	/// while the player lies down on this bed.
	/// </summary>
	public void GetRestWorldPose(out Vector3 eyeWorldPos, out Vector3 lookDirWorld)
	{
		// Place the player's head near the pillow end of the shelf (-X in local bed space)
		// and look slightly upward and toward the open room (-Z in local bed space).
		Vector3 localEye = new Vector3(-0.62f, SurfaceHalfHeight + RestEyeHeightAboveSurface, -0.05f);
		Vector3 localLook = new Vector3(0.45f, 0.32f, -0.84f).Normalized();

		eyeWorldPos = GlobalTransform * localEye;
		lookDirWorld = (GlobalTransform.Basis * localLook).Normalized();
	}
}
