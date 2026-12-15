using Godot;
using System;

// Physics-driven first-person player controller built on RigidBody3D (Jolt Physics).
// Handles standing/crouching/prone movement, diagonal wall sliding, stamina, physical camera
// bob/stance shake, stance-scaled acoustic footsteps, physics prop grabbing, and noclip/fullbright debug tools.
public partial class Player3d : RigidBody3D
{
	public enum PlayerStance
	{
		Standing,
		Crouching,
		Prone
	}

	[ExportGroup("Movement")]
	[Export] public float WalkSpeed = 3.6f;
	[Export] public float SprintSpeed = 5.8f;
	[Export] public float CrouchSpeed = 1.45f;
	[Export] public float ProneSpeed = 0.72f;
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

	[ExportGroup("Stances (Crouch & Prone)")]
	[Export] public float StandingHeight = 1.8f;
	[Export] public float StandingRadius = 0.38f;
	[Export] public float StandingHeadOffset = 0.65f;
	[Export] public float CrouchHeight = 1.1f;
	[Export] public float CrouchHeadOffset = 0.22f;
	[Export] public float CrouchLerpSpeed = 4.6f;
	[Export] public float ProneHeight = 0.68f;
	[Export] public float ProneRadius = 0.30f;
	[Export] public float ProneHeadOffset = -0.06f;
	[Export] public float ProneLerpSpeed = 2.9f;

	[ExportGroup("Corner Peeking")]
	[Export] public float PeekDistance = 0.44f;
	[Export] public float CrouchPeekDistance = 0.36f;
	[Export] public float PeekRollDeg = 11.0f;
	[Export] public float PeekDropY = 0.06f;
	[Export] public float PeekLerpSpeed = 9.5f;
	[Export] public float PeekWallMargin = 0.22f;

	[ExportGroup("Camera & Headbob")]
	[Export] public float MouseSensitivity = 0.0022f;
	[Export] public float MaxPitchDeg = 85.0f;
	[Export] public bool HeadbobEnabled = true;
	[Export] public float WalkBobFrequency = 2.1f;
	[Export] public float WalkBobAmplitude = 0.042f;
	[Export] public float SprintBobFrequency = 2.45f;
	[Export] public float SprintBobAmplitude = 0.034f;
	[Export] public float SprintShakeIntensity = 1.0f;
	[Export] public float CrouchBobFrequency = 2.4f;
	[Export] public float CrouchBobAmplitude = 0.068f;
	[Export] public float CrouchShakeIntensity = 1.0f;
	[Export] public float ProneBobFrequency = 3.2f;
	[Export] public float ProneBobAmplitude = 0.055f;

	[ExportGroup("Physics Grab")]
	[Export] public float GrabStiffness = 140.0f;
	[Export] public float GrabDamping = 18.0f;
	[Export] public float MaxGrabForce = 220.0f;
	[Export] public float ThrowImpulse = 6.5f;
	[Export] public float MinGrabDistance = 0.65f;
	[Export] public float MaxGrabDistance = 2.5f;
	[Export] public float HeldItemAlignSpeed = 14.0f;

	[ExportGroup("Footstep Acoustics")]
	[Export] public AudioStream FootstepSound;
	[Export] public float WalkStrideDistance = 1.65f;
	[Export] public float SprintStrideDistance = 2.05f;
	[Export] public float CrouchStrideDistance = 1.05f;
	[Export] public float ProneStrideDistance = 0.75f;

	[ExportGroup("Debug / Noclip")]
	[Export] public float NoclipSpeed = 7.5f;
	[Export] public float NoclipFastMultiplier = 2.5f;

	// Read-only state exposed for diegetic audio/UI (reticle hover, breathing, heartbeat, etc.)
	public float StaminaNormalized => MaxStamina > 0.0f ? _stamina / MaxStamina : 0.0f;
	public bool IsGrounded => _isGrounded;
	public bool IsSprinting => _isSprinting;
	public bool IsCrouching => _stance == PlayerStance.Crouching;
	public bool IsProne => _stance == PlayerStance.Prone;
	public PlayerStance CurrentStance => _stance;
	public bool IsNoclip => _isNoclip;
	public bool IsFullbright => _isFullbright;
	public bool IsSatchelOpen => _satchel != null && _satchel.IsOpen;
	public bool IsNotebookOpen => _notebook != null && _notebook.IsOpen;
	public bool IsCheckingSelf => _needs != null && _needs.IsCheckingSelf;
	public PlayerNeeds Needs => _needs;
	public bool HasChestItem => _chestItem != null && IsInstanceValid(_chestItem);
	public bool HasChestFlashlight => _chestItem is Flashlight && IsInstanceValid(_chestItem);
	public RigidBody3D ChestItem => HasChestItem ? _chestItem : null;
	public RigidBody3D HeldBody => _heldBody;
	public bool CanGrabTarget => _heldBody == null && !_isNoclip && !IsSatchelOpen && !IsNotebookOpen && _grabRay != null && _grabRay.IsColliding() && _grabRay.GetCollider() is RigidBody3D body && body != this;

	private Node3D _head;
	private Camera3D _camera;
	private CollisionShape3D _collisionShape;
	private CapsuleShape3D _capsuleShape;
	private ShapeCast3D _groundCast;
	private ShapeCast3D _headroomCast;
	private RayCast3D _grabRay;
	private Marker3D _grabTarget;
	private PlayerSatchel _satchel;
	private PlayerNotebook _notebook;
	private PlayerNeeds _needs;

	private float _yaw;
	private float _pitch;
	private float _stamina;
	private float _staminaRegenTimer;
	private float _coyoteTimer;
	private float _jumpBufferTimer;
	private float _headbobPhase;
	private float _shakeClock;

	// Drives the brief lurch/shudder when dropping into or climbing out of crouch/prone
	private PlayerStance _stance = PlayerStance.Standing;
	private bool _proneToggled;
	private float _stanceTrauma;
	private float _stanceTransitionTimer;
	private float _stanceTransitionDuration = 0.45f;
	private float _stanceRollImpulse;
	private float _stancePitchImpulse;
	private float _stanceDropImpulse;
	private float _stanceShakeSign = 1.0f;

	private float _camPitchOffset;
	private float _camRollOffset;
	private float _peekFactor; // -1 (left) to +1 (right)
	private float _peekOffsetX;
	private float _peekDropY;

	private bool _isGrounded;
	private bool _wasGrounded = true;
	private float _prevVerticalVelocity;
	private float _footstepDistanceAccum;
	private bool _isSprinting;
	private bool _isNoclip;
	private bool _isFullbright;
	private bool _exhausted;

	// Snapshot of the scene's original dark atmosphere so fullbright can restore it cleanly
	private WorldEnvironment _cachedWorldEnv;
	private DirectionalLight3D _cachedDirLight;
	private bool _hasSavedLightingState;
	private float _savedAmbientEnergy;
	private Color _savedAmbientColor;
	private Color _savedBgColor;
	private bool _savedFogEnabled;
	private bool _savedGlowEnabled;
	private bool _savedSsilEnabled;
	private bool _savedAutoExposure;
	private bool _savedDirVisible;
	private float _savedDirEnergy;
	private bool _savedDirShadows;
	private Vector3 _groundNormal = Vector3.Up;

	private RigidBody3D _heldBody;
	private float _heldDistance = 1.6f;
	private float _heldStuckTimer;

	// Dedicated chest pocket mount for holstering any grabbable item (flashlights gain hands-free aim + satchel light)
	private Node3D _chestPocketMount;
	private RigidBody3D _chestItem;
	private Node _chestOriginalParent;
	private Vector3 _chestOriginalScale;
	private uint _chestOriginalLayer;
	private uint _chestOriginalMask;
	private bool _chestOriginalFreeze;

	public override void _Ready()
	{
		// Lock rotation so the physics capsule stays upright; keep contacts active for wall-sliding
		LockRotation = true;
		ContinuousCd = true;
		CanSleep = false;
		ContactMonitor = true;
		MaxContactsReported = 8;

		_head = GetNode<Node3D>("Head");
		_camera = GetNode<Camera3D>("Head/Camera3D");
		_collisionShape = GetNode<CollisionShape3D>("CollisionShape3D");
		_capsuleShape = _collisionShape.Shape as CapsuleShape3D;
		_groundCast = GetNode<ShapeCast3D>("GroundCast");
		_headroomCast = GetNode<ShapeCast3D>("HeadroomCast");
		_grabRay = GetNode<RayCast3D>("Head/Camera3D/GrabRay");
		_grabTarget = GetNode<Marker3D>("Head/Camera3D/GrabTarget");
		_satchel = GetNodeOrNull<PlayerSatchel>("Head/Camera3D/PlayerSatchel");
		_notebook = GetNodeOrNull<PlayerNotebook>("Head/Camera3D/PlayerNotebook");
		_needs = GetNodeOrNull<PlayerNeeds>("PlayerNeeds");

		_chestPocketMount = new Node3D
		{
			Name = "ChestPocketMount",
			Position = new Vector3(-0.17f, -0.28f, -0.24f)
		};
		_head.AddChild(_chestPocketMount);

		if (FootstepSound == null && ResourceLoader.Exists("res://Assets/SoundAssets/Footstep.ogg"))
		{
			FootstepSound = ResourceLoader.Load<AudioStream>("res://Assets/SoundAssets/Footstep.ogg");
		}

		_stamina = MaxStamina;
		_yaw = Rotation.Y;
		Input.MouseMode = Input.MouseModeEnum.Captured;
	}

	// Safely moves a RigidBody3D by syncing both the scene transform and the underlying Jolt physics state
	public void TeleportTo(Vector3 worldPosition)
	{
		LinearVelocity = Vector3.Zero;
		AngularVelocity = Vector3.Zero;
		_wasGrounded = true;
		_prevVerticalVelocity = 0.0f;
		_footstepDistanceAccum = 0.0f;
		Transform3D targetTransform = GlobalTransform;
		targetTransform.Origin = worldPosition;
		GlobalTransform = targetTransform;
		PhysicsServer3D.BodySetState(GetRid(), PhysicsServer3D.BodyState.Transform, targetTransform);
		PhysicsServer3D.BodySetState(GetRid(), PhysicsServer3D.BodyState.LinearVelocity, Vector3.Zero);
		PhysicsServer3D.BodySetState(GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
	}

	// Debug free-cam flight (N key) for inspecting generated catacomb layouts
	public void ToggleNoclip()
	{
		_isNoclip = !_isNoclip;

		if (_isNoclip)
		{
			CloseSatchel();
			CloseNotebook();
			ReleaseGrabbedBody();
			Freeze = true;
			_collisionShape.Disabled = true;
			LinearVelocity = Vector3.Zero;
			AngularVelocity = Vector3.Zero;
			_isGrounded = false;
			_isSprinting = false;
			_proneToggled = false;
			_stance = PlayerStance.Standing;
			_camPitchOffset = 0.0f;
			_camRollOffset = 0.0f;
			_peekFactor = 0.0f;
			_peekOffsetX = 0.0f;
			_peekDropY = 0.0f;
			_camera.Position = Vector3.Zero;
			_camera.Rotation = new Vector3(_pitch, 0.0f, 0.0f);
		}
		else
		{
			_collisionShape.Disabled = false;
			Freeze = false;
			LinearVelocity = Vector3.Zero;
			AngularVelocity = Vector3.Zero;
		}
	}

	// Debug lighting override (B key) so dark tunnels are easy to inspect while noclipping.
	// Keeps SSAO on for corner depth, kills glow/fog/auto-exposure, and restores everything on toggle-off.
	public void ToggleFullbright()
	{
		Node sceneRoot = GetTree().CurrentScene;
		if (sceneRoot == null)
			return;

		_cachedWorldEnv ??= sceneRoot.FindChild("WorldEnvironment", true, false) as WorldEnvironment;
		_cachedDirLight ??= sceneRoot.FindChild("DirectionalLight3D", true, false) as DirectionalLight3D;

		Godot.Environment env = _cachedWorldEnv?.Environment;
		if (env == null)
			return;

		_isFullbright = !_isFullbright;

		if (_isFullbright)
		{
			if (!_hasSavedLightingState)
			{
				_savedAmbientEnergy = env.AmbientLightEnergy;
				_savedAmbientColor = env.AmbientLightColor;
				_savedBgColor = env.BackgroundColor;
				_savedFogEnabled = env.VolumetricFogEnabled;
				_savedGlowEnabled = env.GlowEnabled;
				_savedSsilEnabled = env.SsilEnabled;
				if (_cachedWorldEnv.CameraAttributes is CameraAttributesPractical capSave)
					_savedAutoExposure = capSave.AutoExposureEnabled;
				if (_cachedDirLight != null)
				{
					_savedDirVisible = _cachedDirLight.Visible;
					_savedDirEnergy = _cachedDirLight.LightEnergy;
					_savedDirShadows = _cachedDirLight.ShadowEnabled;
				}
				_hasSavedLightingState = true;
			}

			env.AmbientLightEnergy = 0.38f;
			env.AmbientLightColor = new Color(0.85f, 0.88f, 0.92f);
			env.BackgroundColor = new Color(0.14f, 0.16f, 0.2f);
			env.VolumetricFogEnabled = false;
			env.GlowEnabled = false;
			env.SsilEnabled = false;
			if (_cachedWorldEnv.CameraAttributes is CameraAttributesPractical capOn)
				capOn.AutoExposureEnabled = false;

			if (_cachedDirLight != null)
			{
				_cachedDirLight.Visible = true;
				_cachedDirLight.LightEnergy = 0.32f;
				_cachedDirLight.ShadowEnabled = false;
			}
		}
		else if (_hasSavedLightingState)
		{
			env.AmbientLightEnergy = _savedAmbientEnergy;
			env.AmbientLightColor = _savedAmbientColor;
			env.BackgroundColor = _savedBgColor;
			env.VolumetricFogEnabled = _savedFogEnabled;
			env.GlowEnabled = _savedGlowEnabled;
			env.SsilEnabled = _savedSsilEnabled;
			if (_cachedWorldEnv.CameraAttributes is CameraAttributesPractical capOff)
				capOff.AutoExposureEnabled = _savedAutoExposure;

			if (_cachedDirLight != null)
			{
				_cachedDirLight.Visible = _savedDirVisible;
				_cachedDirLight.LightEnergy = _savedDirEnergy;
				_cachedDirLight.ShadowEnabled = _savedDirShadows;
			}
		}
	}

	public override void _UnhandledInput(InputEvent @event)
	{
		// Yaw rotates the Head node; pitch rotates Camera3D so movement stays flat on the XZ plane
		if (@event is InputEventMouseMotion motion && Input.MouseMode == Input.MouseModeEnum.Captured)
		{
			_yaw -= motion.Relative.X * MouseSensitivity;
			_pitch = Mathf.Clamp(
				_pitch - motion.Relative.Y * MouseSensitivity,
				Mathf.DegToRad(-MaxPitchDeg),
				Mathf.DegToRad(MaxPitchDeg)
			);

			_head.Rotation = new Vector3(0.0f, _yaw, 0.0f);
			ApplyCameraRotation();
		}
		else if (@event is InputEventMouseButton click && click.Pressed && !GetTree().Paused && !IsSatchelOpen && Input.MouseMode != Input.MouseModeEnum.Captured)
		{
			Input.MouseMode = Input.MouseModeEnum.Captured;
			return;
		}

		if (@event.IsActionPressed("noclip"))
		{
			ToggleNoclip();
			return;
		}

		if (@event.IsActionPressed("fullbright"))
		{
			ToggleFullbright();
			return;
		}

		if (_isNoclip)
			return;

		if (@event.IsActionPressed("toggle_satchel") && _satchel != null)
		{
			if (!_satchel.IsOpen)
				CloseNotebook();
			_satchel.Toggle();
			GetViewport().SetInputAsHandled();
			return;
		}

		if (@event.IsActionPressed("toggle_notebook") && _notebook != null)
		{
			if (!_notebook.IsOpen)
				CloseSatchel();
			_notebook.Toggle();
			GetViewport().SetInputAsHandled();
			return;
		}

		if (@event.IsActionPressed("holster_flashlight"))
		{
			InteractWithChestPocketQuick();
			return;
		}

		if (IsSatchelOpen)
			return;

		if (@event.IsActionPressed("prone"))
		{
			_proneToggled = !_proneToggled;
		}
		else if (@event.IsActionPressed("jump") && _proneToggled)
		{
			// Pressing jump while prone gets you back up instead of bunny-hopping from your belly
			_proneToggled = false;
		}
		else if (@event.IsActionPressed("crouch") && _proneToggled)
		{
			// Pressing crouch while prone bumps you up into a crouch
			_proneToggled = false;
		}

		if (@event.IsActionPressed("interact"))
		{
			if (_heldBody != null)
				ReleaseGrabbedBody();
			else
				TryGrabBody();
		}
		else if (@event.IsActionPressed("use_item"))
		{
			if (_heldBody is Flashlight heldFlashlight)
				heldFlashlight.Toggle();
			else if (_chestItem is Flashlight chestFlashlight && IsInstanceValid(chestFlashlight))
				chestFlashlight.Toggle();
		}
		else if (@event.IsActionPressed("throw") && _heldBody != null)
		{
			ThrowGrabbedBody();
		}
		else if (_heldBody != null && @event.IsActionPressed("grab_push"))
		{
			_heldDistance = Mathf.Clamp(_heldDistance + 0.15f, MinGrabDistance, MaxGrabDistance);
			Vector3 pos = _grabTarget.Position;
			_grabTarget.Position = new Vector3(pos.X, pos.Y, -_heldDistance);
		}
		else if (_heldBody != null && @event.IsActionPressed("grab_pull"))
		{
			_heldDistance = Mathf.Clamp(_heldDistance - 0.15f, MinGrabDistance, MaxGrabDistance);
			Vector3 pos = _grabTarget.Position;
			_grabTarget.Position = new Vector3(pos.X, pos.Y, -_heldDistance);
		}
	}

	public override void _PhysicsProcess(double delta)
	{
		float dt = (float)delta;

		if (_isNoclip)
		{
			UpdateNoclip(dt);
			return;
		}

		_shakeClock += dt;
		UpdateGroundState();
		UpdateTimers(dt);
		UpdateStance(dt);
		UpdatePeek(dt);
		UpdateStamina(dt);
		UpdateHeadbobAndCameraShake(dt);
		UpdateFootstepAcoustics(dt);
		UpdateGrabbedBody(dt);
		UpdateChestItem(dt);
	}

	private void UpdateNoclip(float dt)
	{
		Vector2 inputDir = Input.GetVector("move_left", "move_right", "move_forward", "move_backward");
		Basis camBasis = _camera.GlobalTransform.Basis;

		Vector3 moveDir = camBasis * new Vector3(inputDir.X, 0.0f, inputDir.Y);
		if (Input.IsActionPressed("jump"))
			moveDir.Y += 1.0f;
		if (Input.IsActionPressed("crouch"))
			moveDir.Y -= 1.0f;

		if (moveDir.LengthSquared() > 0.0001f)
			moveDir = moveDir.Normalized();

		float speed = Input.IsActionPressed("sprint") ? NoclipSpeed * NoclipFastMultiplier : NoclipSpeed;
		GlobalPosition += moveDir * speed * dt;
	}

	// All horizontal acceleration, slope projection, wall-sliding, and jumping happen here
	// inside Jolt's physics step so movement never fights the physics solver
	public override void _IntegrateForces(PhysicsDirectBodyState3D state)
	{
		if (_isNoclip)
			return;

		float dt = state.Step;

		Vector2 inputDir = Input.GetVector("move_left", "move_right", "move_forward", "move_backward");
		Vector3 wishDir = _head.GlobalTransform.Basis * new Vector3(inputDir.X, 0.0f, inputDir.Y);
		wishDir.Y = 0.0f;
		if (wishDir.LengthSquared() > 0.0001f)
			wishDir = wishDir.Normalized();

		float targetSpeed = _stance switch
		{
			PlayerStance.Prone => ProneSpeed,
			PlayerStance.Crouching => CrouchSpeed,
			_ => _isSprinting ? SprintSpeed : WalkSpeed
		};

		// Brief slowdown while physically dropping onto or pushing up from your stomach
		if (_stanceTransitionTimer > 0.0f && _stance == PlayerStance.Prone)
			targetSpeed *= 0.65f;

		// Keep movement deliberate while leaning out around a corner, checking yourself, or reading/rummaging
		if (Mathf.Abs(_peekFactor) > 0.1f)
			targetSpeed *= 0.72f;
		if (IsSatchelOpen)
			targetSpeed *= 0.55f;
		if (IsNotebookOpen || IsCheckingSelf)
			targetSpeed *= 0.65f;

		Vector3 currentVel = state.LinearVelocity;
		Vector3 horizontalVel = new Vector3(currentVel.X, 0.0f, currentVel.Z);
		Vector3 desiredHorizontalVel = wishDir * targetSpeed;

		if (_isGrounded && _groundNormal != Vector3.Up)
		{
			// Tilt desired velocity along the floor slope so ramps don't feel sluggish
			Vector3 slopeDir = desiredHorizontalVel.Slide(_groundNormal);
			if (wishDir.LengthSquared() > 0.0001f)
				desiredHorizontalVel = slopeDir.Normalized() * targetSpeed;
		}

		// Project desired movement along any steep wall contacts so brushing a wall at an angle
		// glides smoothly instead of sticking or jittering
		float maxSlopeRad = Mathf.DegToRad(MaxSlopeAngleDeg);
		int contactCount = state.GetContactCount();
		for (int i = 0; i < contactCount; i++)
		{
			Vector3 normal = state.GetContactLocalNormal(i);
			if (normal.AngleTo(Vector3.Up) > maxSlopeRad && Mathf.Abs(normal.Y) < 0.5f)
			{
				Vector3 wallNormal = new Vector3(normal.X, 0.0f, normal.Z);
				if (wallNormal.LengthSquared() > 0.0001f)
				{
					wallNormal = wallNormal.Normalized();
					if (desiredHorizontalVel.Dot(wallNormal) < 0.0f)
					{
						desiredHorizontalVel = desiredHorizontalVel.Slide(wallNormal);
					}
				}
			}
		}

		float accel = _isGrounded
			? (wishDir.LengthSquared() > 0.0001f ? GroundAcceleration : GroundDeceleration)
			: AirAcceleration;

		Vector3 velDelta = desiredHorizontalVel - horizontalVel;
		float maxDelta = accel * dt;
		if (velDelta.Length() > maxDelta)
			velDelta = velDelta.Normalized() * maxDelta;

		// Apply only horizontal impulse so gravity and vertical momentum stay untouched
		state.ApplyCentralImpulse(new Vector3(velDelta.X, 0.0f, velDelta.Z) * Mass);

		if (_jumpBufferTimer > 0.0f && _coyoteTimer > 0.0f && _stance == PlayerStance.Standing)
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

	// Short coyote-time and jump-buffer windows keep jumping responsive without feeling floaty
	private void UpdateTimers(float dt)
	{
		if (_isGrounded)
			_coyoteTimer = 0.12f;
		else
			_coyoteTimer = Mathf.Max(0.0f, _coyoteTimer - dt);

		if (Input.IsActionJustPressed("jump") && _stance == PlayerStance.Standing)
			_jumpBufferTimer = 0.12f;
		else
			_jumpBufferTimer = Mathf.Max(0.0f, _jumpBufferTimer - dt);
	}

	private void UpdateStance(float dt)
	{
		PlayerStance desiredStance = PlayerStance.Standing;
		if (_proneToggled)
			desiredStance = PlayerStance.Prone;
		else if (Input.IsActionPressed("crouch"))
			desiredStance = PlayerStance.Crouching;

		// Don't let the player stand up through a low ceiling or crawlspace arch
		PlayerStance resolvedStance = desiredStance;
		if (desiredStance == PlayerStance.Standing && _stance != PlayerStance.Standing)
		{
			if (!HasHeadroomForHeight(StandingHeight))
			{
				resolvedStance = (_stance == PlayerStance.Prone && !HasHeadroomForHeight(CrouchHeight))
					? PlayerStance.Prone
					: PlayerStance.Crouching;
			}
		}
		else if (desiredStance == PlayerStance.Crouching && _stance == PlayerStance.Prone)
		{
			if (!HasHeadroomForHeight(CrouchHeight))
			{
				resolvedStance = PlayerStance.Prone;
			}
		}

		if (resolvedStance != _stance)
		{
			TriggerStanceTransition(_stance, resolvedStance);
			_stance = resolvedStance;
		}

		if (_capsuleShape != null)
		{
			float targetHeight = _stance switch
			{
				PlayerStance.Prone => ProneHeight,
				PlayerStance.Crouching => CrouchHeight,
				_ => StandingHeight
			};
			float targetRadius = _stance == PlayerStance.Prone ? ProneRadius : StandingRadius;
			float lerpSpeed = (_stance == PlayerStance.Prone || _capsuleShape.Height < CrouchHeight - 0.05f)
				? ProneLerpSpeed
				: CrouchLerpSpeed;

			_capsuleShape.Radius = Mathf.Lerp(_capsuleShape.Radius, targetRadius, lerpSpeed * dt);
			// Godot capsules require Height >= Radius * 2, so clamp to avoid physics warnings
			float minAllowedHeight = _capsuleShape.Radius * 2.0f + 0.02f;
			_capsuleShape.Height = Mathf.Max(
				minAllowedHeight,
				Mathf.Lerp(_capsuleShape.Height, targetHeight, lerpSpeed * dt)
			);

			// Keep the ground-check sphere anchored near the bottom of the shrinking/growing capsule
			float groundSphereRadius = 0.32f;
			_groundCast.Position = new Vector3(0.0f, -_capsuleShape.Height * 0.5f + groundSphereRadius + 0.02f, 0.0f);
		}
	}

	private bool HasHeadroomForHeight(float targetHeight)
	{
		if (_capsuleShape == null)
			return true;

		float currentHalfH = _capsuleShape.Height * 0.5f;
		float extraNeeded = targetHeight - _capsuleShape.Height;
		if (extraNeeded <= 0.02f)
			return true;

		_headroomCast.Position = new Vector3(0.0f, currentHalfH - 0.25f, 0.0f);
		_headroomCast.TargetPosition = new Vector3(0.0f, extraNeeded + 0.05f, 0.0f);
		_headroomCast.ForceShapecastUpdate();
		return !_headroomCast.IsColliding();
	}

	private void TriggerStanceTransition(PlayerStance from, PlayerStance to)
	{
		// Flip the shoulder weight-shift side each time so repeated crouching doesn't feel identical
		_stanceShakeSign = -_stanceShakeSign;

		bool goingDown = (int)to > (int)from;
		bool involvesProne = from == PlayerStance.Prone || to == PlayerStance.Prone;

		if (involvesProne)
		{
			_stanceTransitionDuration = goingDown ? 0.65f : 0.72f;
			_stanceTransitionTimer = _stanceTransitionDuration;
			_stanceTrauma = goingDown ? 1.0f : 0.85f;
			// Dropping onto knees/stomach pitches forward and rolls sideways; pushing back up braces a hand
			_stancePitchImpulse = goingDown ? Mathf.DegToRad(-7.5f) : Mathf.DegToRad(-5.5f);
			_stanceRollImpulse = _stanceShakeSign * Mathf.DegToRad(goingDown ? 6.2f : 5.2f);
			_stanceDropImpulse = goingDown ? -0.14f : -0.08f;
		}
		else
		{
			_stanceTransitionDuration = goingDown ? 0.42f : 0.46f;
			_stanceTransitionTimer = _stanceTransitionDuration;
			_stanceTrauma = goingDown ? 0.62f : 0.52f;
			_stancePitchImpulse = goingDown ? Mathf.DegToRad(-4.2f) : Mathf.DegToRad(-2.8f);
			_stanceRollImpulse = _stanceShakeSign * Mathf.DegToRad(goingDown ? 3.6f : 3.0f);
			_stanceDropImpulse = goingDown ? -0.075f : -0.045f;
		}
	}

	// Wall-safe Q/E corner leaning while standing or crouching. Automatically centers when prone.
	private void UpdatePeek(float dt)
	{
		float rawInput = 0.0f;
		if (_stance != PlayerStance.Prone)
		{
			if (Input.IsActionPressed("peek_left")) rawInput -= 1.0f;
			if (Input.IsActionPressed("peek_right")) rawInput += 1.0f;
		}

		float maxDist = _stance == PlayerStance.Crouching ? CrouchPeekDistance : PeekDistance;
		float targetOffsetX = 0.0f;
		float targetFactor = 0.0f;

		if (Mathf.Abs(rawInput) > 0.01f && maxDist > 0.01f)
		{
			// Raycast along Head's right vector so leaning into a wall stops cleanly instead of clipping through stone
			Vector3 origin = _head.GlobalPosition;
			Vector3 sideDir = _head.GlobalTransform.Basis.X * rawInput;
			float allowedDist = maxDist;

			var spaceState = GetWorld3D().DirectSpaceState;
			var exclude = new Godot.Collections.Array<Rid> { GetRid() };
			if (_heldBody != null && IsInstanceValid(_heldBody))
				exclude.Add(_heldBody.GetRid());

			var query = PhysicsRayQueryParameters3D.Create(origin, origin + sideDir * (maxDist + PeekWallMargin));
			query.Exclude = exclude;
			var hit = spaceState.IntersectRay(query);
			if (hit.Count > 0)
			{
				Vector3 hitPos = (Vector3)hit["position"];
				allowedDist = Mathf.Clamp(origin.DistanceTo(hitPos) - PeekWallMargin, 0.0f, maxDist);
			}

			targetOffsetX = rawInput * allowedDist;
			targetFactor = targetOffsetX / maxDist;
		}

		float t = Mathf.Clamp(PeekLerpSpeed * dt, 0.0f, 1.0f);
		_peekOffsetX = Mathf.Lerp(_peekOffsetX, targetOffsetX, t);
		_peekFactor = Mathf.Lerp(_peekFactor, targetFactor, t);
		_peekDropY = Mathf.Abs(_peekFactor) * PeekDropY;
	}

	private void UpdateStamina(float dt)
	{
		Vector2 inputDir = Input.GetVector("move_left", "move_right", "move_forward", "move_backward");
		bool moving = inputDir.LengthSquared() > 0.01f;
		bool wantsSprint = Input.IsActionPressed("sprint") && moving && _stance == PlayerStance.Standing && _isGrounded && Mathf.Abs(_peekFactor) < 0.15f && !IsSatchelOpen && !IsNotebookOpen && !IsCheckingSelf;

		// Once fully winded, force a short recovery to 25% before sprinting is allowed again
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

	// Layers stride-driven headbob with physical stance-transition shudders so movement feels weighty
	private void UpdateHeadbobAndCameraShake(float dt)
	{
		float targetBaseY = _stance switch
		{
			PlayerStance.Prone => ProneHeadOffset,
			PlayerStance.Crouching => CrouchHeadOffset,
			_ => StandingHeadOffset
		};

		float heightLerpSpeed = _stance == PlayerStance.Prone ? ProneLerpSpeed : CrouchLerpSpeed;
		float bobOffsetX = 0.0f;
		float bobOffsetY = 0.0f;
		float targetPitchShake = 0.0f;
		float targetRollShake = 0.0f;

		float horizSpeed = new Vector2(LinearVelocity.X, LinearVelocity.Z).Length();
		if (HeadbobEnabled && _isGrounded && horizSpeed > 0.2f)
		{
			if (_isSprinting)
			{
				// Heavy, tense sprint stride with controlled roll and subtle high-frequency grit
				_headbobPhase += dt * horizSpeed * SprintBobFrequency;
				float stepSin = Mathf.Sin(_headbobPhase);
				float halfCos = Mathf.Cos(_headbobPhase * 0.5f);
				float grit = Mathf.Sin(_shakeClock * 23.0f) * 0.5f + Mathf.Cos(_shakeClock * 37.0f) * 0.5f;
				float s = SprintShakeIntensity;

				bobOffsetY = (stepSin * SprintBobAmplitude + Mathf.Abs(stepSin) * -0.010f) * s;
				bobOffsetX = (halfCos * SprintBobAmplitude * 0.72f + grit * 0.006f) * s;
				targetRollShake = (halfCos * Mathf.DegToRad(1.75f) + grit * Mathf.DegToRad(0.45f)) * s;
				targetPitchShake = (Mathf.Sin(_headbobPhase - 0.55f) * Mathf.DegToRad(1.1f) + grit * Mathf.DegToRad(0.32f)) * s;
			}
			else if (_stance == PlayerStance.Crouching)
			{
				// Shaky, off-balance duck-walk through tight tunnels
				_headbobPhase += dt * Mathf.Max(horizSpeed, 0.9f) * CrouchBobFrequency * 1.45f;
				float stepSin = Mathf.Sin(_headbobPhase);
				float halfCos = Mathf.Cos(_headbobPhase * 0.5f);
				float tremor = Mathf.Sin(_shakeClock * 17.5f) * 0.6f + Mathf.Cos(_shakeClock * 29.0f) * 0.4f;
				float c = CrouchShakeIntensity;

				bobOffsetY = (stepSin * CrouchBobAmplitude + tremor * 0.012f) * c;
				bobOffsetX = (halfCos * CrouchBobAmplitude * 1.1f + tremor * 0.016f) * c;
				targetRollShake = (halfCos * Mathf.DegToRad(2.8f) + tremor * Mathf.DegToRad(1.1f)) * c;
				targetPitchShake = (Mathf.Cos(_headbobPhase) * Mathf.DegToRad(1.4f) + tremor * Mathf.DegToRad(0.7f)) * c;
			}
			else if (_stance == PlayerStance.Prone)
			{
				// Heavy elbow-crawl rocking with gritty floor-scrape jitter
				_headbobPhase += dt * Mathf.Max(horizSpeed, 0.55f) * ProneBobFrequency * 2.0f;
				float crawlPull = Mathf.Sin(_headbobPhase);
				float sideRock = Mathf.Cos(_headbobPhase * 0.5f);
				float scrape = Mathf.Sin(_shakeClock * 19.0f) * 0.55f + Mathf.Cos(_shakeClock * 31.0f) * 0.45f;

				bobOffsetY = crawlPull * ProneBobAmplitude * 0.75f + scrape * 0.008f;
				bobOffsetX = sideRock * ProneBobAmplitude * 1.25f + scrape * 0.012f;
				targetRollShake = sideRock * Mathf.DegToRad(4.8f) + scrape * Mathf.DegToRad(1.2f);
				targetPitchShake = crawlPull * Mathf.DegToRad(1.9f) + scrape * Mathf.DegToRad(0.65f);
			}
			else
			{
				// Standard grounded walk bob
				_headbobPhase += dt * horizSpeed * WalkBobFrequency;
				bobOffsetY = Mathf.Sin(_headbobPhase) * WalkBobAmplitude;
				bobOffsetX = Mathf.Cos(_headbobPhase * 0.5f) * WalkBobAmplitude * 0.55f;
				targetRollShake = Mathf.Cos(_headbobPhase * 0.5f) * Mathf.DegToRad(0.65f);
			}
		}

		// Layer the physical drop/push-off shudder on top while changing stance
		float transitionOffsetY = 0.0f;
		float transitionOffsetX = 0.0f;
		if (_stanceTransitionTimer > 0.0f)
		{
			_stanceTransitionTimer = Mathf.Max(0.0f, _stanceTransitionTimer - dt);
			float progress = 1.0f - (_stanceTransitionTimer / Mathf.Max(0.01f, _stanceTransitionDuration));
			float envelope = Mathf.Sin(progress * Mathf.Pi) * _stanceTrauma;

			float multiBeat = Mathf.Sin(progress * Mathf.Pi * 3.0f);
			float jitter = Mathf.Sin(_shakeClock * 26.0f) * 0.55f + Mathf.Cos(_shakeClock * 41.0f) * 0.45f;

			transitionOffsetY = _stanceDropImpulse * envelope + jitter * 0.018f * envelope;
			transitionOffsetX = _stanceShakeSign * 0.045f * envelope * (0.6f + 0.4f * multiBeat) + jitter * 0.014f * envelope;

			targetPitchShake += _stancePitchImpulse * envelope + jitter * Mathf.DegToRad(1.6f) * envelope;
			targetRollShake += _stanceRollImpulse * envelope * (0.7f + 0.3f * multiBeat) + jitter * Mathf.DegToRad(1.9f) * envelope;
		}
		else
		{
			_stanceTrauma = Mathf.Max(0.0f, _stanceTrauma - dt * 2.5f);
		}

		// Apply sideways peek offset on Camera3D (already yaw-rotated under Head) so leaning always
		// moves perpendicular to your facing direction and carries the held flashlight around the corner
		_camera.Position = new Vector3(_peekOffsetX, -_peekDropY, 0.0f);
		targetRollShake += -_peekFactor * Mathf.DegToRad(PeekRollDeg);

		Vector3 headPos = _head.Position;
		headPos.Y = Mathf.Lerp(headPos.Y, targetBaseY + bobOffsetY + transitionOffsetY, heightLerpSpeed * 1.45f * dt);
		headPos.X = Mathf.Lerp(headPos.X, bobOffsetX + transitionOffsetX, 12.0f * dt);
		_head.Position = headPos;

		if (_needs != null)
		{
			_needs.GetPassiveCameraOffsets(out float needsPitch, out float needsRoll);
			targetPitchShake += needsPitch;
			targetRollShake += needsRoll;
		}

		_camPitchOffset = Mathf.Lerp(_camPitchOffset, targetPitchShake, 14.0f * dt);
		_camRollOffset = Mathf.Lerp(_camRollOffset, targetRollShake, 14.0f * dt);
		ApplyCameraRotation();
	}

	private void ApplyCameraRotation()
	{
		float totalPitch = Mathf.Clamp(_pitch + _camPitchOffset, Mathf.DegToRad(-89.0f), Mathf.DegToRad(89.0f));
		_camera.Rotation = new Vector3(totalPitch, 0.0f, _camRollOffset);
	}

	// Fires footstep and landing events through AcousticSystem based on actual distance walked and fall speed
	private void UpdateFootstepAcoustics(float dt)
	{
		float halfHeight = _capsuleShape != null ? _capsuleShape.Height * 0.5f : 0.9f;
		Vector3 feetPos = GlobalPosition - Vector3.Up * halfHeight;

		// Landing thud when touching down after a meaningful drop
		if (!_wasGrounded && _isGrounded && _prevVerticalVelocity < -2.2f)
		{
			float impactStrength = Mathf.Clamp((-_prevVerticalVelocity - 2.0f) / 6.0f, 0.25f, 1.0f);
			AcousticSystem.Instance?.EmitSound(
				feetPos,
				Mathf.Lerp(0.45f, 1.25f, impactStrength),
				Mathf.Lerp(10.0f, 24.0f, impactStrength),
				AcousticSoundType.Landing,
				this,
				FootstepSound,
				0.72f,
				0.85f,
				Mathf.Lerp(-6.0f, -2.0f, impactStrength)
			);
			_satchel?.NotifyHeavyMovement(GlobalPosition, impactStrength);
			_footstepDistanceAccum = 0.0f;
		}

		// Accumulate ground distance so footsteps match real speed instead of a fixed timer
		if (_isGrounded)
		{
			float horizSpeed = new Vector2(LinearVelocity.X, LinearVelocity.Z).Length();
			if (horizSpeed > 0.25f)
			{
				_footstepDistanceAccum += horizSpeed * dt;
				float strideDist = _stance switch
				{
					PlayerStance.Prone => ProneStrideDistance,
					PlayerStance.Crouching => CrouchStrideDistance,
					_ => _isSprinting ? SprintStrideDistance : WalkStrideDistance
				};

				if (_footstepDistanceAccum >= strideDist)
				{
					_footstepDistanceAccum = 0.0f;
					EmitFootstep(feetPos);
				}
			}
			else
			{
				// Keep a little leftover distance primed so the first step after stopping feels responsive
				_footstepDistanceAccum = Mathf.Min(_footstepDistanceAccum, WalkStrideDistance * 0.5f);
			}
		}

		_wasGrounded = _isGrounded;
		_prevVerticalVelocity = LinearVelocity.Y;
	}

	// Loudness/maxRange drive AI detection; volumeDbOffset keeps the player's own footsteps comfortable
	private void EmitFootstep(Vector3 feetPos)
	{
		float loudness;
		float maxRange;
		float pitchMin;
		float pitchMax;
		float volumeDbOffset;

		if (_stance == PlayerStance.Prone)
		{
			loudness = 0.14f;
			maxRange = 4.5f;
			pitchMin = 0.72f;
			pitchMax = 0.82f;
			volumeDbOffset = -10.5f;
		}
		else if (_stance == PlayerStance.Crouching)
		{
			loudness = 0.22f;
			maxRange = 6.0f;
			pitchMin = 0.84f;
			pitchMax = 0.94f;
			volumeDbOffset = -8.5f;
		}
		else if (_isSprinting)
		{
			loudness = 1.0f;
			maxRange = 22.0f;
			pitchMin = 1.04f;
			pitchMax = 1.18f;
			volumeDbOffset = -4.5f;
			_satchel?.NotifyHeavyMovement(GlobalPosition, 0.75f);
		}
		else
		{
			loudness = 0.55f;
			maxRange = 13.0f;
			pitchMin = 0.94f;
			pitchMax = 1.06f;
			volumeDbOffset = -6.0f;
		}

		AcousticSystem.Instance?.EmitSound(
			feetPos,
			loudness,
			maxRange,
			AcousticSoundType.Footstep,
			this,
			FootstepSound,
			pitchMin,
			pitchMax,
			volumeDbOffset
		);
	}

	public void CloseSatchel()
	{
		_satchel?.SetOpen(false);
	}

	public void CloseNotebook()
	{
		_notebook?.SetOpen(false);
	}

	// Single-button chest pocket action (R key or clicking the chest pad beside the open satchel):
	// holsters the held item, draws the chest item, or swaps them if both are occupied.
	public bool InteractWithChestPocketQuick()
	{
		bool holding = _heldBody != null && IsInstanceValid(_heldBody);
		bool hasChest = HasChestItem;

		if (holding && !hasChest)
			return TryHolsterHeldItemToChest();

		if (!holding && hasChest)
			return TryEquipChestItem();

		if (holding && hasChest)
		{
			RigidBody3D incoming = DetachHeldBodyForStow();
			if (incoming == null)
				return false;

			RigidBody3D outgoing = RestoreChestItemToWorld();
			HolsterBodyToChest(incoming);
			if (outgoing != null)
				GrabBodyDirect(outgoing);
			return true;
		}

		return false;
	}

	// Clips any currently held grabbable item into the player's chest pocket so hands stay free
	public bool TryHolsterHeldItemToChest()
	{
		if (_chestPocketMount == null || HasChestItem || _heldBody == null || !IsInstanceValid(_heldBody))
			return false;

		RigidBody3D item = DetachHeldBodyForStow();
		if (item == null)
			return false;

		HolsterBodyToChest(item);
		return true;
	}

	private void HolsterBodyToChest(RigidBody3D item)
	{
		_chestItem = item;
		_chestOriginalParent = item.GetParent();
		_chestOriginalScale = item.Scale;
		_chestOriginalLayer = item.CollisionLayer;
		_chestOriginalMask = item.CollisionMask;
		_chestOriginalFreeze = item.Freeze;

		item.LinearVelocity = Vector3.Zero;
		item.AngularVelocity = Vector3.Zero;
		item.Freeze = true;
		item.CollisionLayer = 0;
		item.CollisionMask = 0;

		item.GetParent()?.RemoveChild(item);
		_chestPocketMount.AddChild(item);
		item.Position = Vector3.Zero;
		item.Rotation = Vector3.Zero;
		// Keep flashlights full-size for accurate beam placement; slightly tuck generic props
		item.Scale = item is Flashlight ? _chestOriginalScale : _chestOriginalScale * 0.80f;
	}

	// Unclips the chest-pocket item straight back into the player's hand
	public bool TryEquipChestItem()
	{
		if (!HasChestItem || _heldBody != null)
			return false;

		RigidBody3D item = RestoreChestItemToWorld();
		if (item == null)
			return false;

		GrabBodyDirect(item);
		return true;
	}

	private RigidBody3D RestoreChestItemToWorld()
	{
		if (!HasChestItem)
			return null;

		RigidBody3D item = _chestItem;
		_chestItem = null;

		Node restoreParent = IsInstanceValid(_chestOriginalParent)
			? _chestOriginalParent
			: GetTree().CurrentScene;

		Vector3 localSpawn = item is Flashlight
			? new Vector3(0.18f, -0.16f, -0.58f)
			: new Vector3(0.0f, -0.06f, -0.82f);
		Vector3 worldPos = _camera.ToGlobal(localSpawn);

		item.GetParent()?.RemoveChild(item);
		restoreParent?.AddChild(item);

		item.Scale = _chestOriginalScale;
		item.CollisionLayer = _chestOriginalLayer;
		item.CollisionMask = _chestOriginalMask;
		item.Freeze = _chestOriginalFreeze;

		Transform3D xform = new Transform3D(_camera.GlobalTransform.Basis, worldPos);
		item.GlobalTransform = xform;
		PhysicsServer3D.BodySetState(item.GetRid(), PhysicsServer3D.BodyState.Transform, xform);
		PhysicsServer3D.BodySetState(item.GetRid(), PhysicsServer3D.BodyState.LinearVelocity, LinearVelocity);
		PhysicsServer3D.BodySetState(item.GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
		return item;
	}

	// Positions the holstered chest item: flashlights shine down the corridor and tilt into the open
	// satchel; other items rest visibly on the chest-pocket pad while the bag is open and tuck away while walking.
	private void UpdateChestItem(float dt)
	{
		if (_chestPocketMount == null || !HasChestItem)
			return;

		float lerpT = Mathf.Clamp(dt * 12.0f, 0.0f, 1.0f);

		if (_chestItem is Flashlight)
		{
			if (IsSatchelOpen && _satchel != null)
			{
				// Position slightly above-left of the open satchel and aim straight into its 5 compartments
				Vector3 targetWorldPos = _camera.ToGlobal(new Vector3(-0.22f, 0.12f, -0.32f));
				Vector3 satchelCenter = _satchel.GlobalPosition + (-_camera.GlobalTransform.Basis.Y * 0.02f);
				Vector3 toSatchel = (satchelCenter - targetWorldPos).Normalized();

				_chestPocketMount.GlobalPosition = _chestPocketMount.GlobalPosition.Lerp(targetWorldPos, lerpT);
				if (toSatchel.LengthSquared() > 0.001f)
				{
					Basis lookBasis = Basis.LookingAt(toSatchel, _camera.GlobalTransform.Basis.Y);
					Quaternion currQ = _chestPocketMount.GlobalTransform.Basis.GetRotationQuaternion();
					Quaternion targetQ = lookBasis.GetRotationQuaternion();
					_chestPocketMount.GlobalBasis = new Basis(currQ.Slerp(targetQ, lerpT));
				}
			}
			else if (IsNotebookOpen && _notebook != null)
			{
				// Pull the chest flashlight back and aim slightly past the notebook so the softer edge
				// of the beam lights the pages without blowing out the paper text
				Vector3 targetWorldPos = _camera.ToGlobal(new Vector3(-0.34f, 0.10f, 0.04f));
				Vector3 softAimPoint = _notebook.GlobalPosition
					+ _camera.GlobalTransform.Basis.X * 0.14f
					- _camera.GlobalTransform.Basis.Y * 0.16f;
				Vector3 toPages = (softAimPoint - targetWorldPos).Normalized();
				_chestPocketMount.GlobalPosition = _chestPocketMount.GlobalPosition.Lerp(targetWorldPos, lerpT);
				if (toPages.LengthSquared() > 0.001f)
				{
					Basis lookBasis = Basis.LookingAt(toPages, _camera.GlobalTransform.Basis.Y);
					Quaternion currQ = _chestPocketMount.GlobalTransform.Basis.GetRotationQuaternion();
					Quaternion targetQ = lookBasis.GetRotationQuaternion();
					_chestPocketMount.GlobalBasis = new Basis(currQ.Slerp(targetQ, lerpT));
				}
			}
			else
			{
				// Normal chest-pocket carry: follows torso yaw and a gentle portion of vertical pitch
				Vector3 chestLocalPos = new Vector3(-0.17f, -0.28f, -0.24f);
				float chestPitch = Mathf.Clamp(_pitch * 0.45f, Mathf.DegToRad(-24.0f), Mathf.DegToRad(18.0f)) - Mathf.DegToRad(4.0f);
				Quaternion targetLocalQ = Basis.FromEuler(new Vector3(chestPitch, 0.0f, 0.0f)).GetRotationQuaternion();
				Quaternion currLocalQ = _chestPocketMount.Basis.GetRotationQuaternion();

				_chestPocketMount.Position = _chestPocketMount.Position.Lerp(chestLocalPos, lerpT);
				_chestPocketMount.Basis = new Basis(currLocalQ.Slerp(targetLocalQ, lerpT));
			}
			return;
		}

		// Non-flashlight items: display on the chest pocket pad while inspecting the satchel,
		// and tuck quietly below camera view while moving around.
		if (IsSatchelOpen && _satchel != null && _satchel.TryGetChestPocketAnchorWorld(out Vector3 anchorPos, out Basis anchorBasis))
		{
			Vector3 targetWorldPos = anchorPos + anchorBasis.Y * 0.03f;
			_chestPocketMount.GlobalPosition = _chestPocketMount.GlobalPosition.Lerp(targetWorldPos, lerpT);
			Quaternion currQ = _chestPocketMount.GlobalTransform.Basis.GetRotationQuaternion();
			Quaternion targetQ = anchorBasis.GetRotationQuaternion();
			_chestPocketMount.GlobalBasis = new Basis(currQ.Slerp(targetQ, lerpT));
		}
		else
		{
			Vector3 tuckedLocalPos = new Vector3(-0.17f, -0.46f, -0.14f);
			Quaternion currLocalQ = _chestPocketMount.Basis.GetRotationQuaternion();
			_chestPocketMount.Position = _chestPocketMount.Position.Lerp(tuckedLocalPos, lerpT);
			_chestPocketMount.Basis = new Basis(currLocalQ.Slerp(Quaternion.Identity, lerpT));
		}
	}

	// Hands the currently held body over to the satchel without dropping it on the floor
	public RigidBody3D DetachHeldBodyForStow()
	{
		if (_heldBody == null || !IsInstanceValid(_heldBody))
			return null;

		RigidBody3D body = _heldBody;
		ReleaseGrabbedBody();
		return body;
	}

	// Directly equips a RigidBody3D drawn from the satchel into the player's hand
	public void GrabBodyDirect(RigidBody3D body)
	{
		if (body == null || !IsInstanceValid(body) || body == this)
			return;

		if (_heldBody != null)
			ReleaseGrabbedBody();

		_heldBody = body;
		_heldStuckTimer = 0.0f;
		AddCollisionExceptionWith(_heldBody);

		if (body is Flashlight)
		{
			_heldDistance = 0.58f;
			_grabTarget.Position = new Vector3(0.18f, -0.16f, -_heldDistance);
		}
		else
		{
			_heldDistance = 0.95f;
			_grabTarget.Position = new Vector3(0.0f, -0.06f, -_heldDistance);
		}
	}

	private void TryGrabBody()
	{
		_grabRay.ForceRaycastUpdate();
		if (!_grabRay.IsColliding())
			return;

		if (_grabRay.GetCollider() is RigidBody3D body && body != this)
		{
			_heldBody = body;
			_heldStuckTimer = 0.0f;
			// Ignore collisions between the player capsule and whatever we're carrying so it can't push us around
			AddCollisionExceptionWith(_heldBody);
			if (body is Flashlight)
			{
				// Hold the flashlight down and to the right like a real hand position
				_heldDistance = 0.58f;
				_grabTarget.Position = new Vector3(0.18f, -0.16f, -_heldDistance);
			}
			else
			{
				_heldDistance = Mathf.Clamp(
					GlobalPosition.DistanceTo(_grabRay.GetCollisionPoint()),
					MinGrabDistance,
					MaxGrabDistance
				);
				_grabTarget.Position = new Vector3(0.0f, 0.0f, -_heldDistance);
			}
		}
	}

	private void UpdateGrabbedBody(float dt)
	{
		if (_heldBody == null)
			return;

		if (!IsInstanceValid(_heldBody))
		{
			ReleaseGrabbedBody();
			return;
		}

		if (_heldBody is Flashlight)
		{
			UpdateHeldFlashlight(dt);
			return;
		}

		Vector3 safeTarget = GetSafeHoldPosition(_camera.GlobalPosition, _grabTarget.GlobalPosition, 0.14f);
		if (_heldBody.GlobalPosition.DistanceTo(safeTarget) > 3.2f)
		{
			ReleaseGrabbedBody();
			return;
		}

		// Mass-scaled critically damped steering: prevents lightweight props (like tin cans) from
		// overshooting and exploding while heavy props still feel limited by MaxGrabForce
		Vector3 toTarget = safeTarget - _heldBody.GlobalPosition;
		Vector3 desiredVel = LinearVelocity + toTarget * 14.0f;
		Vector3 velError = desiredVel - _heldBody.LinearVelocity;
		Vector3 accel = velError * (0.35f / Mathf.Max(dt, 0.008f));
		if (accel.Length() > 55.0f)
			accel = accel.Normalized() * 55.0f;

		float bodyMass = Mathf.Max(_heldBody.Mass, 0.02f);
		Vector3 force = (accel + Vector3.Up * 9.8f) * bodyMass;
		if (force.Length() > MaxGrabForce)
			force = force.Normalized() * MaxGrabForce;

		_heldBody.ApplyCentralForce(force);
		_heldBody.AngularVelocity *= 0.82f;
	}

	// Dedicated hold logic for the flashlight so it aims where you look and slips cleanly around tight corners
	private void UpdateHeldFlashlight(float dt)
	{
		Vector3 camPos = _camera.GlobalPosition;
		// When rummaging in the satchel, hold the flashlight slightly off to the right and angle it
		// inward so its beam illuminates the open bag's contents.
		Vector3 idealHoldWorld = IsSatchelOpen
			? _camera.ToGlobal(new Vector3(0.32f, 0.06f, -0.42f))
			: (IsNotebookOpen ? _camera.ToGlobal(new Vector3(0.26f, 0.08f, -0.26f)) : _grabTarget.GlobalPosition);
		Vector3 safeTarget = GetSafeHoldPosition(camPos, idealHoldWorld, 0.18f);
		float distToTarget = _heldBody.GlobalPosition.DistanceTo(safeTarget);
		bool blockedByWall = IsLineBlocked(camPos, _heldBody.GlobalPosition);

		if (blockedByWall || distToTarget > 0.65f)
		{
			_heldStuckTimer += dt;
		}
		else
		{
			_heldStuckTimer = 0.0f;
		}

		// If the flashlight snags behind a doorframe or wall corner, snap it cleanly back into your hand
		if ((blockedByWall && _heldStuckTimer >= 0.16f) || distToTarget > 1.35f || _heldStuckTimer >= 0.45f)
		{
			Transform3D recovered = new Transform3D(_camera.GlobalTransform.Basis, safeTarget);
			_heldBody.GlobalTransform = recovered;
			PhysicsServer3D.BodySetState(_heldBody.GetRid(), PhysicsServer3D.BodyState.Transform, recovered);
			PhysicsServer3D.BodySetState(_heldBody.GetRid(), PhysicsServer3D.BodyState.LinearVelocity, LinearVelocity);
			PhysicsServer3D.BodySetState(_heldBody.GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
			_heldStuckTimer = 0.0f;
			return;
		}

		// When scraping a corner, tug slightly toward the player's chest so it slides around the edge
		Vector3 pullTarget = blockedByWall
			? safeTarget.Lerp(camPos + new Vector3(0.0f, -0.14f, 0.0f), 0.55f)
			: safeTarget;

		Vector3 toTarget = pullTarget - _heldBody.GlobalPosition;
		Vector3 relativeVel = _heldBody.LinearVelocity - LinearVelocity;
		Vector3 force = toTarget * (GrabStiffness * 1.75f) - relativeVel * (GrabDamping * 1.1f);
		if (force.Length() > MaxGrabForce)
			force = force.Normalized() * MaxGrabForce;

		_heldBody.ApplyCentralForce(force);

		// Shortest-arc quaternion steering so the beam tracks the camera (or tilts onto the open satchel/notebook)
		Basis aimBasis = _camera.GlobalTransform.Basis;
		if (IsSatchelOpen)
		{
			aimBasis = aimBasis * Basis.FromEuler(new Vector3(Mathf.DegToRad(-28.0f), Mathf.DegToRad(34.0f), 0.0f));
		}
		else if (IsNotebookOpen)
		{
			aimBasis = aimBasis * Basis.FromEuler(new Vector3(Mathf.DegToRad(-24.0f), Mathf.DegToRad(36.0f), 0.0f));
		}
		Quaternion targetRot = aimBasis.GetRotationQuaternion();
		Quaternion currentRot = _heldBody.GlobalTransform.Basis.GetRotationQuaternion();
		Quaternion deltaRot = targetRot * currentRot.Inverse();
		if (deltaRot.W < 0.0f)
			deltaRot = -deltaRot;

		float angle = deltaRot.GetAngle();
		if (angle > 0.001f)
		{
			Vector3 axis = deltaRot.GetAxis();
			_heldBody.AngularVelocity = axis * (angle * HeldItemAlignSpeed);
		}
		else
		{
			_heldBody.AngularVelocity = Vector3.Zero;
		}
	}

	// Pulls the hold target back from any wall in front of the camera so held props don't jam into stone
	private Vector3 GetSafeHoldPosition(Vector3 from, Vector3 idealTarget, float wallMargin)
	{
		var spaceState = GetWorld3D().DirectSpaceState;
		var query = PhysicsRayQueryParameters3D.Create(from, idealTarget);
		query.Exclude = new Godot.Collections.Array<Rid> { GetRid(), _heldBody.GetRid() };
		var hit = spaceState.IntersectRay(query);
		if (hit.Count > 0)
		{
			Vector3 hitPos = (Vector3)hit["position"];
			Vector3 dir = (idealTarget - from).Normalized();
			float safeDist = Mathf.Max(0.18f, from.DistanceTo(hitPos) - wallMargin);
			return from + dir * safeDist;
		}
		return idealTarget;
	}

	private bool IsLineBlocked(Vector3 from, Vector3 to)
	{
		var spaceState = GetWorld3D().DirectSpaceState;
		var query = PhysicsRayQueryParameters3D.Create(from, to);
		query.Exclude = new Godot.Collections.Array<Rid> { GetRid(), _heldBody.GetRid() };
		return spaceState.IntersectRay(query).Count > 0;
	}

	private void ReleaseGrabbedBody()
	{
		if (_heldBody != null && IsInstanceValid(_heldBody))
		{
			RemoveCollisionExceptionWith(_heldBody);
		}
		_heldBody = null;
		_heldStuckTimer = 0.0f;
	}

	// Scales throw speed by mass so light items arc cleanly down hallways while heavy props feel weighty
	private void ThrowGrabbedBody()
	{
		if (_heldBody == null)
			return;

		Vector3 forward = -_camera.GlobalTransform.Basis.Z;
		float bodyMass = Mathf.Max(_heldBody.Mass, 0.05f);
		float throwSpeed = Mathf.Clamp(ThrowImpulse / Mathf.Sqrt(bodyMass), 4.5f, 11.5f);
		_heldBody.ApplyCentralImpulse(forward * throwSpeed * bodyMass);
		ReleaseGrabbedBody();
	}
}
