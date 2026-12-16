using Godot;

// Rare physical pocket compass whose magnetic needle smoothly aligns to world North (+Z).
// Works both while held in hand and while resting on the catacomb floor.
public partial class CompassItem : RigidBody3D, IAiValuableItem
{
	[ExportGroup("Magnetic Needle")]
	[Export] public float NeedleSpringStiffness = 38.0f;
	[Export] public float NeedleDamping = 6.2f;

	[ExportGroup("AI Valuation")]
	[Export] public int AiItemValue = 0;

	public AiItemCategory ItemCategory => AiItemCategory.Utility;
	public int BaseAiValue => AiItemValue;
	public float GetEffectiveAiValue() => AiItemValue;

	private Node3D _needlePivot;
	private float _needleAngle;
	private float _needleAngularVel;

	public override void _Ready()
	{
		ContinuousCd = true;
		_needlePivot = GetNodeOrNull<Node3D>("NeedlePivot");
	}

	public override void _Process(double delta)
	{
		if (_needlePivot == null || !IsInstanceValid(_needlePivot))
			return;

		float dt = Mathf.Min((float)delta, 0.05f);

		// World North is +Z (0, 0, 1). Transform it into the compass housing's local space
		// and project onto the dial plane (local XZ).
		Vector3 worldNorth = new Vector3(0.0f, 0.0f, 1.0f);
		Vector3 localNorth = GlobalTransform.Basis.Inverse() * worldNorth;
		localNorth.Y = 0.0f;

		if (localNorth.LengthSquared() > 0.0004f)
		{
			// NeedlePivot's red North tip points along local +Z when Rotation.Y == 0.
			// Rotating around +Y by theta maps (0, 0, 1) -> (sin(theta), 0, cos(theta)).
			float targetAngle = Mathf.Atan2(localNorth.X, localNorth.Z);
			float angleError = Mathf.Wrap(targetAngle - _needleAngle, -Mathf.Pi, Mathf.Pi);

			float accel = angleError * NeedleSpringStiffness - _needleAngularVel * NeedleDamping;
			_needleAngularVel += accel * dt;
			_needleAngle = Mathf.Wrap(_needleAngle + _needleAngularVel * dt, -Mathf.Pi, Mathf.Pi);
		}
		else
		{
			// Compass is held nearly vertical; damp residual spin
			_needleAngularVel *= Mathf.Exp(-NeedleDamping * dt);
			_needleAngle = Mathf.Wrap(_needleAngle + _needleAngularVel * dt, -Mathf.Pi, Mathf.Pi);
		}

		_needlePivot.Rotation = new Vector3(0.0f, _needleAngle, 0.0f);
	}
}
