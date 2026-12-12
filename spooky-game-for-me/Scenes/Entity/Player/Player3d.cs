using Godot;
using System;

public partial class Player3d : RigidBody3D
{
	[ExportGroup("Movement")]
	[Export] public float WalkSpeed = 3.6f;
	[Export] public float SprintSpeed = 5.8f;
	[Export] public float CrouchSpeed = 2.0f;
	[Export] public float GroundAcceleration = 28.0f;
	[Export] public float GroundDeceleration = 24.0f;
	[Export] public float AirAcceleration = 6.0f;
	[Export] public float JumpVelocity = 4.6f;
	[Export] public float MaxSlopeAngleDeg = 46.0f;

	[ExportGroup("Stamina")]
	[Export] public float MaxStamina = 100.0f;
	[Export] public float SprintDrainPerSecond = 22.0f;
	[Export] public float StaminaRegenPerSecond = 14.0f;
	[Export] public float StaminaRegenDelay = 1.25f;

	[ExportGroup("Crouch")]
	[Export] public float StandingHeight = 1.8f;
	[Export] public float CrouchHeight = 1.1f;
	[Export] public float StandingHeadOffset = 0.65f;
	[Export] public float CrouchHeadOffset = 0.25f;
	[Export] public float CrouchLerpSpeed = 10.0f;

	[ExportGroup("Camera & Feel")]
	[Export] public float MouseSensitivity = 0.0022f;
	[Export] public float MaxPitchDeg = 85.0f;
	[Export] public bool HeadbobEnabled = true;
	[Export] public float HeadbobFrequency = 2.1f;
	[Export] public float HeadbobAmplitude = 0.045f;

	[ExportGroup("Physics Grab")]
	[Export] public float GrabStiffness = 140.0f;
	[Export] public float GrabDamping = 18.0f;
	[Export] public float MaxGrabForce = 220.0f;
	[Export] public float ThrowImpulse = 6.5f;
	[Export] public float MinGrabDistance = 1.0f;
	[Export] public float MaxGrabDistance = 2.5f;

	// Expose normalized stamina for diegetic audio/visual systems (breathing, heartbeat, etc.)
	public float StaminaNormalized => MaxStamina > 0.0f ? _stamina / MaxStamina : 0.0f;
	public bool IsGrounded => _isGrounded;
	public bool IsSprinting => _isSprinting;
	public bool IsCrouching => _isCrouching;
	public RigidBody3D HeldBody => _heldBody;

	private Node3D _head;
	private Camera3D _camera;
	private CollisionShape3D _collisionShape;
	private CapsuleShape3D _capsuleShape;
	private ShapeCast3D _groundCast;
	private ShapeCast3D _headroomCast;
	private RayCast3D _grabRay;
	private Marker3D _grabTarget;

	private float _yaw;
	private float _pitch;
	private float _stamina;
	private float _staminaRegenTimer;
	private float _coyoteTimer;
	private float _jumpBufferTimer;
	private float _headbobPhase;

	private bool _isGrounded;
	private bool _isSprinting;
	private bool _isCrouching;
	private bool _exhausted;
	private Vector3 _groundNormal = Vector3.Up;

	private RigidBody3D _heldBody;
	private float _heldDistance = 1.6f;

	public override void _Ready()
	{
		EnsureDefaultInputActions();

		LockRotation = true;
		ContinuousCd = true;

		_head = GetNode<Node3D>("Head");
		_camera = GetNode<Camera3D>("Head/Camera3D");
		_collisionShape = GetNode<CollisionShape3D>("CollisionShape3D");
		_capsuleShape = _collisionShape.Shape as CapsuleShape3D;
		_groundCast = GetNode<ShapeCast3D>("GroundCast");
		_headroomCast = GetNode<ShapeCast3D>("HeadroomCast");
		_grabRay = GetNode<RayCast3D>("Head/Camera3D/GrabRay");
		_grabTarget = GetNode<Marker3D>("Head/Camera3D/GrabTarget");

		_stamina = MaxStamina;
		_yaw = Rotation.Y;
		Input.MouseMode = Input.MouseModeEnum.Captured;
	}

	public override void _UnhandledInput(InputEvent @event)
	{
		if (@event is InputEventMouseMotion motion && Input.MouseMode == Input.MouseModeEnum.Captured)
		{
			_yaw -= motion.Relative.X * MouseSensitivity;
			_pitch = Mathf.Clamp(
				_pitch - motion.Relative.Y * MouseSensitivity,
				Mathf.DegToRad(-MaxPitchDeg),
				Mathf.DegToRad(MaxPitchDeg)
			);

			_head.Rotation = new Vector3(0.0f, _yaw, 0.0f);
			_camera.Rotation = new Vector3(_pitch, 0.0f, 0.0f);
		}
		else if (@event.IsActionPressed("ui_cancel"))
		{
			Input.MouseMode = Input.MouseMode == Input.MouseModeEnum.Captured
				? Input.MouseModeEnum.Visible
				: Input.MouseModeEnum.Captured;
		}
		else if (@event is InputEventMouseButton click && click.Pressed && Input.MouseMode != Input.MouseModeEnum.Captured)
		{
			Input.MouseMode = Input.MouseModeEnum.Captured;
			return;
		}

		if (@event.IsActionPressed("interact"))
		{
			if (_heldBody != null)
				ReleaseGrabbedBody();
			else
				TryGrabBody();
		}
		else if (@event.IsActionPressed("throw") && _heldBody != null)
		{
			ThrowGrabbedBody();
		}
		else if (_heldBody != null && @event is InputEventMouseButton wheel && wheel.Pressed)
		{
			if (wheel.ButtonIndex == MouseButton.WheelUp)
				_heldDistance = Mathf.Clamp(_heldDistance + 0.15f, MinGrabDistance, MaxGrabDistance);
			else if (wheel.ButtonIndex == MouseButton.WheelDown)
				_heldDistance = Mathf.Clamp(_heldDistance - 0.15f, MinGrabDistance, MaxGrabDistance);

			_grabTarget.Position = new Vector3(0.0f, 0.0f, -_heldDistance);
		}
	}

	public override void _PhysicsProcess(double delta)
	{
		float dt = (float)delta;

		UpdateGroundState();
		UpdateTimers(dt);
		UpdateCrouch(dt);
		UpdateStamina(dt);
		UpdateHeadbob(dt);
		UpdateGrabbedBody();
	}

	public override void _IntegrateForces(PhysicsDirectBodyState3D state)
	{
		float dt = state.Step;

		Vector2 inputDir = Input.GetVector("move_left", "move_right", "move_forward", "move_backward");
		Vector3 wishDir = _head.GlobalTransform.Basis * new Vector3(inputDir.X, 0.0f, inputDir.Y);
		wishDir.Y = 0.0f;
		if (wishDir.LengthSquared() > 0.0001f)
			wishDir = wishDir.Normalized();

		float targetSpeed = WalkSpeed;
		if (_isCrouching)
			targetSpeed = CrouchSpeed;
		else if (_isSprinting)
			targetSpeed = SprintSpeed;

		Vector3 currentVel = state.LinearVelocity;
		Vector3 horizontalVel = new Vector3(currentVel.X, 0.0f, currentVel.Z);
		Vector3 desiredHorizontalVel = wishDir * targetSpeed;

		if (_isGrounded && _groundNormal != Vector3.Up)
		{
			// Project desired velocity onto slope plane for smooth ramp traversal
			Vector3 slopeDir = desiredHorizontalVel.Slide(_groundNormal);
			if (wishDir.LengthSquared() > 0.0001f)
				desiredHorizontalVel = slopeDir.Normalized() * targetSpeed;
		}

		float accel = _isGrounded
			? (wishDir.LengthSquared() > 0.0001f ? GroundAcceleration : GroundDeceleration)
			: AirAcceleration;

		Vector3 velDelta = desiredHorizontalVel - horizontalVel;
		float maxDelta = accel * dt;
		if (velDelta.Length() > maxDelta)
			velDelta = velDelta.Normalized() * maxDelta;

		// Preserve vertical velocity unless jumping
		state.ApplyCentralImpulse(new Vector3(velDelta.X, 0.0f, velDelta.Z) * Mass);

		if (_jumpBufferTimer > 0.0f && _coyoteTimer > 0.0f && !_isCrouching)
		{
			float jumpDeltaY = JumpVelocity - currentVel.Y;
			state.ApplyCentralImpulse(new Vector3(0.0f, jumpDeltaY * Mass, 0.0f));
			_jumpBufferTimer = 0.0f;
			_coyoteTimer = 0.0f;
			_isGrounded = false;
		}
	}

	private void UpdateGroundState()
	{
		_groundCast.ForceShapecastUpdate();
		_isGrounded = false;
		_groundNormal = Vector3.Up;

		if (!_groundCast.IsColliding())
			return;

		float maxSlopeRad = Mathf.DegToRad(MaxSlopeAngleDeg);
		for (int i = 0; i < _groundCast.GetCollisionCount(); i++)
		{
			Vector3 normal = _groundCast.GetCollisionNormal(i);
			if (normal.AngleTo(Vector3.Up) <= maxSlopeRad)
			{
				_isGrounded = true;
				_groundNormal = normal;
				break;
			}
		}
	}

	private void UpdateTimers(float dt)
	{
		if (_isGrounded)
			_coyoteTimer = 0.12f;
		else
			_coyoteTimer = Mathf.Max(0.0f, _coyoteTimer - dt);

		if (Input.IsActionJustPressed("jump"))
			_jumpBufferTimer = 0.12f;
		else
			_jumpBufferTimer = Mathf.Max(0.0f, _jumpBufferTimer - dt);
	}

	private void UpdateCrouch(float dt)
	{
		bool wantsCrouch = Input.IsActionPressed("crouch");
		if (!wantsCrouch && _isCrouching)
		{
			_headroomCast.ForceShapecastUpdate();
			if (_headroomCast.IsColliding())
				wantsCrouch = true;
		}

		_isCrouching = wantsCrouch;

		if (_capsuleShape != null)
		{
			float targetHeight = _isCrouching ? CrouchHeight : StandingHeight;
			_capsuleShape.Height = Mathf.Lerp(_capsuleShape.Height, targetHeight, CrouchLerpSpeed * dt);
			_groundCast.Position = new Vector3(0.0f, -_capsuleShape.Height * 0.5f + 0.34f, 0.0f);
		}
	}

	private void UpdateStamina(float dt)
	{
		Vector2 inputDir = Input.GetVector("move_left", "move_right", "move_forward", "move_backward");
		bool moving = inputDir.LengthSquared() > 0.01f;
		bool wantsSprint = Input.IsActionPressed("sprint") && moving && !_isCrouching && _isGrounded;

		if (_exhausted && _stamina >= MaxStamina * 0.25f)
			_exhausted = false;

		_isSprinting = wantsSprint && !_exhausted && _stamina > 0.0f;

		if (_isSprinting)
		{
			_stamina = Mathf.Max(0.0f, _stamina - SprintDrainPerSecond * dt);
			_staminaRegenTimer = StaminaRegenDelay;
			if (_stamina <= 0.01f)
				_exhausted = true;
		}
		else
		{
			if (_staminaRegenTimer > 0.0f)
				_staminaRegenTimer -= dt;
			else
				_stamina = Mathf.Min(MaxStamina, _stamina + StaminaRegenPerSecond * dt);
		}
	}

	private void UpdateHeadbob(float dt)
	{
		float targetBaseY = _isCrouching ? CrouchHeadOffset : StandingHeadOffset;
		Vector3 headPos = _head.Position;

		if (HeadbobEnabled && _isGrounded)
		{
			float horizSpeed = new Vector2(LinearVelocity.X, LinearVelocity.Z).Length();
			if (horizSpeed > 0.35f)
			{
				_headbobPhase += dt * horizSpeed * HeadbobFrequency;
				float bobY = Mathf.Sin(_headbobPhase) * HeadbobAmplitude;
				float bobX = Mathf.Cos(_headbobPhase * 0.5f) * HeadbobAmplitude * 0.5f;
				headPos.Y = Mathf.Lerp(headPos.Y, targetBaseY + bobY, 12.0f * dt);
				headPos.X = Mathf.Lerp(headPos.X, bobX, 12.0f * dt);
				_head.Position = headPos;
				return;
			}
		}

		headPos.Y = Mathf.Lerp(headPos.Y, targetBaseY, CrouchLerpSpeed * dt);
		headPos.X = Mathf.Lerp(headPos.X, 0.0f, 10.0f * dt);
		_head.Position = headPos;
	}

	private void TryGrabBody()
	{
		_grabRay.ForceRaycastUpdate();
		if (!_grabRay.IsColliding())
			return;

		if (_grabRay.GetCollider() is RigidBody3D body && body != this)
		{
			_heldBody = body;
			_heldDistance = Mathf.Clamp(
				GlobalPosition.DistanceTo(_grabRay.GetCollisionPoint()),
				MinGrabDistance,
				MaxGrabDistance
			);
			_grabTarget.Position = new Vector3(0.0f, 0.0f, -_heldDistance);
		}
	}

	private void UpdateGrabbedBody()
	{
		if (_heldBody == null)
			return;

		if (!IsInstanceValid(_heldBody) || _heldBody.GlobalPosition.DistanceTo(_grabTarget.GlobalPosition) > 3.2f)
		{
			ReleaseGrabbedBody();
			return;
		}

		Vector3 toTarget = _grabTarget.GlobalPosition - _heldBody.GlobalPosition;
		Vector3 force = toTarget * GrabStiffness - _heldBody.LinearVelocity * GrabDamping;
		if (force.Length() > MaxGrabForce)
			force = force.Normalized() * MaxGrabForce;

		_heldBody.ApplyCentralForce(force);
		// Gently damp angular spin while holding so objects stay manageable
		_heldBody.AngularVelocity *= 0.85f;
	}

	private void ReleaseGrabbedBody()
	{
		_heldBody = null;
	}

	private void ThrowGrabbedBody()
	{
		if (_heldBody == null)
			return;

		Vector3 forward = -_camera.GlobalTransform.Basis.Z;
		_heldBody.ApplyCentralImpulse(forward * ThrowImpulse);
		ReleaseGrabbedBody();
	}

	private static void EnsureDefaultInputActions()
	{
		AddActionIfMissing("move_forward", Key.W);
		AddActionIfMissing("move_backward", Key.S);
		AddActionIfMissing("move_left", Key.A);
		AddActionIfMissing("move_right", Key.D);
		AddActionIfMissing("jump", Key.Space);
		AddActionIfMissing("sprint", Key.Shift);
		AddActionIfMissing("crouch", Key.Ctrl);
		AddActionIfMissing("interact", Key.E);
		AddActionIfMissing("throw", MouseButton.Right);
	}

	private static void AddActionIfMissing(string action, Key key)
	{
		if (InputMap.HasAction(action))
			return;

		InputMap.AddAction(action);
		InputMap.ActionAddEvent(action, new InputEventKey { PhysicalKeycode = key });
	}

	private static void AddActionIfMissing(string action, MouseButton button)
	{
		if (InputMap.HasAction(action))
			return;

		InputMap.AddAction(action);
		InputMap.ActionAddEvent(action, new InputEventMouseButton { ButtonIndex = button });
	}
}
