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

	[ExportGroup("Combat & Hands")]
	[Export] public float PunchDamage = 14.0f;
	[Export] public float PunchCooldown = 0.48f;
	[Export] public float PunchDuration = 0.26f;
	[Export] public float PunchReach = 0.95f;
	[Export] public float PunchHandRadius = 0.055f;
	[Export] public float ItemSwingDuration = 0.28f;
	[Export] public float ItemSwingCooldown = 0.52f;

	[ExportGroup("Footstep Acoustics")]
	[Export] public AudioStream FootstepSound;
	[Export] public float WalkStrideDistance = 1.65f;
	[Export] public float SprintStrideDistance = 2.05f;
	[Export] public float CrouchStrideDistance = 1.05f;
	[Export] public float ProneStrideDistance = 0.75f;

	[ExportGroup("Resting")]
	[Export] public float BedInteractRange = 2.6f;
	[Export] public float RestCameraLerpSpeed = 4.5f;
	[Export] public float RestLookYawLimitDeg = 32.0f;
	[Export] public float RestLookPitchLimitDeg = 22.0f;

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
	public bool IsResting => _isResting;
	public bool IsSatchelOpen => _satchel != null && _satchel.IsOpen;
	public bool IsNotebookOpen => _notebook != null && _notebook.IsOpen;
	public bool IsConsoleOpen => _console != null && _console.IsOpen;
	public bool IsCheckingSelf => _needs != null && _needs.IsCheckingSelf;
	public PlayerNeeds Needs => _needs;
	public PlayerHealth Health => _health;
	public bool IsIncapacitated => (_needs != null && (_needs.IsBlackedOut || _needs.IsCollapsed)) || (_health != null && _health.IsDead);
	public bool HasChestItem => _chestItem != null && IsInstanceValid(_chestItem);
	public bool HasChestFlashlight => _chestItem is Flashlight && IsInstanceValid(_chestItem);
	public RigidBody3D ChestItem => HasChestItem ? _chestItem : null;
	public RigidBody3D HeldBody => _heldBody;
	public bool CanGrabTarget => _heldBody == null && !_isNoclip && !_isResting && !IsIncapacitated && !IsSatchelOpen && !IsNotebookOpen && !IsConsoleOpen && ((_grabRay != null && _grabRay.IsColliding() && _grabRay.GetCollider() is RigidBody3D body && body != this && body != _chestItem) || TryFindBedTarget() != null);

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
	private DebugConsole _console;
	private PlayerNeeds _needs;
	private PlayerHealth _health;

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

	// Bed resting state (freezes capsule and smoothly lays the camera onto the survival shelf)
	private bool _isResting;
	private SurvivalBed _activeBed;
	private Vector3 _preRestPosition;
	private float _preRestYaw;
	private float _preRestPitch;
	private float _restBaseYaw;
	private float _restBasePitch;
	private float _restLookYawOffset;
	private float _restLookPitchOffset;

	// Dedicated physics-driven offhand/chest slot (fixed carry distance, cannot be scroll-pushed/pulled)
	private RigidBody3D _chestItem;
	private float _chestStuckTimer;

	// Jolt physics-driven first-person hands and melee/punch state
	private PhysicsHand _rightHand;
	private PhysicsHand _leftHand;
	private float _punchTimer;
	private float _punchCooldownTimer;
	private bool _punchUsesLeftHand;
	private bool _punchImpulseFired;
	private float _itemSwingTimer;
	private float _itemSwingCooldownTimer;
	private AudioStream _punchImpactSound;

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
		_console = GetNodeOrNull<DebugConsole>("DebugConsole");
		_needs = GetNodeOrNull<PlayerNeeds>("PlayerNeeds");
		_health = GetNodeOrNull<PlayerHealth>("PlayerHealth");
		if (_health == null)
		{
			_health = new PlayerHealth { Name = "PlayerHealth" };
			AddChild(_health);
		}


		if (FootstepSound == null && ResourceLoader.Exists("res://Assets/SoundAssets/Footstep.ogg"))
		{
			FootstepSound = ResourceLoader.Load<AudioStream>("res://Assets/SoundAssets/Footstep.ogg");
		}
		_punchImpactSound = FootstepSound;

		BuildHandSpheres();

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
		if (_camera != null)
		{
			_rightHand?.TeleportTo(_camera.ToGlobal(new Vector3(0.24f, -0.22f, -0.34f)), Vector3.Zero);
			_leftHand?.TeleportTo(_camera.ToGlobal(new Vector3(-0.24f, -0.22f, -0.34f)), Vector3.Zero);
		}
	}

	// Debug free-cam flight (N key) for inspecting generated catacomb layouts
	public void ToggleNoclip()
	{
		_isNoclip = !_isNoclip;

		if (_isNoclip)
		{
			StopResting();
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

	public void CloseConsole()
	{
		_console?.SetOpen(false);
	}

	public override void _UnhandledInput(InputEvent @event)
	{
		if (IsConsoleOpen)
			return;

		// Yaw rotates the Head node; pitch rotates Camera3D so movement stays flat on the XZ plane
		if (@event is InputEventMouseMotion motion && Input.MouseMode == Input.MouseModeEnum.Captured && !IsIncapacitated)
		{
			if (_isResting)
			{
				// Allow limited head-turning while lying down so you can still watch the doorway
				float yawLim = Mathf.DegToRad(RestLookYawLimitDeg);
				float pitchLim = Mathf.DegToRad(RestLookPitchLimitDeg);
				_restLookYawOffset = Mathf.Clamp(_restLookYawOffset - motion.Relative.X * MouseSensitivity * 0.65f, -yawLim, yawLim);
				_restLookPitchOffset = Mathf.Clamp(_restLookPitchOffset - motion.Relative.Y * MouseSensitivity * 0.65f, -pitchLim, pitchLim);
			}
			else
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
		}
		else if (@event is InputEventMouseButton click && click.Pressed && !GetTree().Paused && !IsSatchelOpen && !IsConsoleOpen && Input.MouseMode != Input.MouseModeEnum.Captured)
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

		if (_isNoclip || IsIncapacitated)
			return;

		if (_isResting)
		{
			if (@event.IsActionPressed("use_offhand"))
			{
				if (TryUseOffhandItem())
					return;
			}

			if (@event.IsActionPressed("interact") || @event.IsActionPressed("jump") ||
				@event.IsActionPressed("crouch") || @event.IsActionPressed("prone") ||
				@event.IsActionPressed("move_forward") || @event.IsActionPressed("move_backward") ||
				@event.IsActionPressed("move_left") || @event.IsActionPressed("move_right"))
			{
				StopResting();
				GetViewport().SetInputAsHandled();
			}
			return;
		}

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

		if (@event.IsActionPressed("reload"))
		{
			TryReloadBetweenHands();
			return;
		}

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
			else if (!TryGrabBody())
				TryStartResting();
		}
		else if (@event.IsActionPressed("use_offhand"))
		{
			TryUseOffhandItem();
		}
		else if (@event.IsActionPressed("use_item"))
		{
			if (_heldBody == null || !IsInstanceValid(_heldBody))
				TryPunch();
			else if (_heldBody is Knife heldKnife)
				heldKnife.TryAttackByPlayer(this);
			else if (_heldBody is Flashlight heldFlashlight)
				heldFlashlight.Toggle();
			else if (_heldBody is OilLantern heldLantern)
				heldLantern.Toggle();
			else if (_heldBody is ConsumableItem heldConsumable)
				heldConsumable.Consume(this);
			else if (_heldBody is FuelSupplyItem heldFuel)
				heldFuel.TryUse(this);
			else if (_heldBody is WallMarkerItem || _heldBody is CompassItem)
				return;
			else
				TrySwingHeldItem();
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
			SetHandSpheresVisible(false);
			UpdateNoclip(dt);
			return;
		}

		if (_isResting)
		{
			_shakeClock += dt;
			UpdateResting(dt);
			UpdateChestItem(dt);
			UpdateHandSpheres(dt);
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
		UpdateWallMarkers(dt);
		UpdateGrabbedBody(dt);
		UpdateChestItem(dt);
		UpdateCombatAndHands(dt);
	}

	private void UpdateNoclip(float dt)
	{
		if (IsConsoleOpen)
			return;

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
		if (_isNoclip || _isResting)
			return;

		float dt = state.Step;

		Vector2 inputDir = (IsIncapacitated || IsConsoleOpen)
			? Vector2.Zero
			: Input.GetVector("move_left", "move_right", "move_forward", "move_backward");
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
		if (_needs != null)
			targetSpeed *= _needs.GetMoveSpeedMultiplier();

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

		if (!IsIncapacitated && !IsConsoleOpen && Input.IsActionJustPressed("jump") && _stance == PlayerStance.Standing)
			_jumpBufferTimer = 0.12f;
		else
			_jumpBufferTimer = Mathf.Max(0.0f, _jumpBufferTimer - dt);
	}

	private void UpdateStance(float dt)
	{
		PlayerStance desiredStance = PlayerStance.Standing;
		if (_proneToggled)
			desiredStance = PlayerStance.Prone;
		else if (!IsConsoleOpen && Input.IsActionPressed("crouch"))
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
		if (_stance != PlayerStance.Prone && !IsIncapacitated && !IsConsoleOpen)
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
			if (_chestItem != null && IsInstanceValid(_chestItem))
				exclude.Add(_chestItem.GetRid());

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
		float effectiveMax = MaxStamina * (_needs != null ? _needs.GetEffectiveMaxStaminaFactor() : 1.0f);
		float regenMult = _needs != null ? _needs.GetStaminaRegenMultiplier() : 1.0f;
		bool needsAllowSprint = _needs == null || _needs.CanSprint;
		if (_stamina > effectiveMax)
			_stamina = effectiveMax;

		Vector2 inputDir = Input.GetVector("move_left", "move_right", "move_forward", "move_backward");
		bool moving = inputDir.LengthSquared() > 0.01f;
		bool wantsSprint = !IsIncapacitated && needsAllowSprint && Input.IsActionPressed("sprint") && moving && _stance == PlayerStance.Standing && _isGrounded && Mathf.Abs(_peekFactor) < 0.15f && !IsSatchelOpen && !IsNotebookOpen && !IsCheckingSelf;

		// Once fully winded, force a short recovery to 25% of current capacity before sprinting is allowed again
		if (_exhausted && _stamina >= effectiveMax * 0.25f)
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
				_stamina = Mathf.Min(effectiveMax, _stamina + StaminaRegenPerSecond * regenMult * dt);
		}
	}

	// Triggered by PlayerNeeds on fatigue micro-sleep or fatal starvation/dehydration collapse
	public void OnNeedBlackoutStarted(bool isFatalCollapse)
	{
		StopResting();
		CloseSatchel();
		CloseNotebook();
		if (isFatalCollapse)
			ReleaseGrabbedBody();
		_isSprinting = false;
		_proneToggled = true;
		_jumpBufferTimer = 0.0f;
		_peekFactor = 0.0f;
		_peekOffsetX = 0.0f;
		_peekDropY = 0.0f;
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

	// Reloads the main-hand item using a compatible offhand/chest item (or vice versa) on R.
	public bool TryReloadBetweenHands()
	{
		if (_heldBody == null || !IsInstanceValid(_heldBody) || !HasChestItem)
			return false;

		if (_chestItem is FuelSupplyItem offhandFuel && offhandFuel.TryApplyToTarget(this, _heldBody))
			return true;

		if (_heldBody is FuelSupplyItem mainHandFuel && mainHandFuel.TryApplyToTarget(this, _chestItem))
			return true;

		return false;
	}

	// Clears the chest/offhand reference when a single-use or last-use supply item is consumed directly from it.
	public void ClearChestItemForConsume()
	{
		if (_chestItem != null && IsInstanceValid(_chestItem))
		{
			RemoveCollisionExceptionWith(_chestItem);
			if (_heldBody != null && IsInstanceValid(_heldBody))
				_heldBody.RemoveCollisionExceptionWith(_chestItem);
		}
		_chestItem = null;
		_chestStuckTimer = 0.0f;
	}

	// Single-button offhand/chest slot action (T key or clicking the chest pad beside the open satchel):
	// moves the held item to the offhand, draws the offhand item, or swaps them if both are occupied.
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

	// Moves the currently held grabbable item into the physics-driven offhand/chest slot
	public bool TryHolsterHeldItemToChest()
	{
		if (HasChestItem || _heldBody == null || !IsInstanceValid(_heldBody))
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
		_chestStuckTimer = 0.0f;
		AddCollisionExceptionWith(_chestItem);
		if (_heldBody != null && IsInstanceValid(_heldBody))
			_heldBody.AddCollisionExceptionWith(_chestItem);
	}

	// Draws the offhand/chest item straight back into the player's main hand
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
		RemoveCollisionExceptionWith(item);
		if (_heldBody != null && IsInstanceValid(_heldBody))
			_heldBody.RemoveCollisionExceptionWith(item);

		_chestItem = null;
		_chestStuckTimer = 0.0f;
		return item;
	}

	// Drives the offhand/chest item with the same Jolt physics spring/pendulum/aiming behavior as
	// the main hand, but locked to a fixed offhand carry distance (no scroll push/pull).
	private void UpdateChestItem(float dt)
	{
		if (_chestItem == null)
			return;

		if (!IsInstanceValid(_chestItem))
		{
			_chestItem = null;
			_chestStuckTimer = 0.0f;
			return;
		}

		Vector3 camPos = _camera.GlobalPosition;

		if (_chestItem is Flashlight)
		{
			Vector3 idealHoldWorld;
			Basis aimBasis = _camera.GlobalTransform.Basis;

			if (IsSatchelOpen && _satchel != null)
			{
				// Hold slightly above-left of the open satchel and aim into its compartments
				idealHoldWorld = _camera.ToGlobal(new Vector3(-0.24f, 0.12f, -0.34f));
				Vector3 satchelCenter = _satchel.GlobalPosition + (-_camera.GlobalTransform.Basis.Y * 0.02f);
				Vector3 toSatchel = (satchelCenter - idealHoldWorld).Normalized();
				if (toSatchel.LengthSquared() > 0.001f)
					aimBasis = Basis.LookingAt(toSatchel, _camera.GlobalTransform.Basis.Y);
			}
			else if (IsNotebookOpen && _notebook != null)
			{
				// Pull back slightly and aim past the notebook so the soft edge lights the pages
				idealHoldWorld = _camera.ToGlobal(new Vector3(-0.34f, 0.10f, 0.04f));
				Vector3 softAimPoint = _notebook.GlobalPosition
					+ _camera.GlobalTransform.Basis.X * 0.14f
					- _camera.GlobalTransform.Basis.Y * 0.16f;
				Vector3 toPages = (softAimPoint - idealHoldWorld).Normalized();
				if (toPages.LengthSquared() > 0.001f)
					aimBasis = Basis.LookingAt(toPages, _camera.GlobalTransform.Basis.Y);
			}
			else
			{
				idealHoldWorld = _camera.ToGlobal(new Vector3(-0.22f, -0.18f, -0.46f));
			}

			Vector3 safeTarget = GetSafeHoldPosition(camPos, idealHoldWorld, 0.18f);
			float distToTarget = _chestItem.GlobalPosition.DistanceTo(safeTarget);
			bool blockedByWall = IsLineBlocked(camPos, _chestItem.GlobalPosition);

			if (blockedByWall || distToTarget > 0.65f)
				_chestStuckTimer += dt;
			else
				_chestStuckTimer = 0.0f;

			if ((blockedByWall && _chestStuckTimer >= 0.16f) || distToTarget > 1.35f || _chestStuckTimer >= 0.45f)
			{
				SnapChestItem(safeTarget, aimBasis);
				return;
			}

			Vector3 pullTarget = blockedByWall
				? safeTarget.Lerp(camPos + new Vector3(0.0f, -0.14f, 0.0f), 0.55f)
				: safeTarget;
			Vector3 toTarget = pullTarget - _chestItem.GlobalPosition;
			Vector3 relativeVel = _chestItem.LinearVelocity - LinearVelocity;
			Vector3 force = toTarget * (GrabStiffness * 1.75f) - relativeVel * (GrabDamping * 1.1f);
			if (force.Length() > MaxGrabForce)
				force = force.Normalized() * MaxGrabForce;

			_chestItem.ApplyCentralForce(force);

			if (_needs != null)
			{
				_needs.GetHandTremorAngles(out float tremorPitch, out float tremorYaw);
				if (Mathf.Abs(tremorPitch) > 0.0001f || Mathf.Abs(tremorYaw) > 0.0001f)
					aimBasis = aimBasis * Basis.FromEuler(new Vector3(tremorPitch, tremorYaw, 0.0f));
			}

			Quaternion targetRot = aimBasis.GetRotationQuaternion();
			Quaternion currentRot = _chestItem.GlobalTransform.Basis.GetRotationQuaternion();
			Quaternion deltaRot = targetRot * currentRot.Inverse();
			if (deltaRot.W < 0.0f)
				deltaRot = -deltaRot;

			float angle = deltaRot.GetAngle();
			if (angle > 0.001f)
				_chestItem.AngularVelocity = deltaRot.GetAxis() * (angle * HeldItemAlignSpeed);
			else
				_chestItem.AngularVelocity = Vector3.Zero;
			return;
		}

		if (_chestItem is OilLantern)
		{
			Vector3 idealHoldWorld = IsSatchelOpen
				? _camera.ToGlobal(new Vector3(-0.28f, 0.15f, -0.40f))
				: (IsNotebookOpen
					? _camera.ToGlobal(new Vector3(-0.26f, 0.07f, -0.26f))
					: _camera.ToGlobal(new Vector3(-0.26f, -0.18f, -0.52f)));
			Vector3 safeTarget = GetSafeHoldPosition(camPos, idealHoldWorld, 0.16f);
			float distToTarget = _chestItem.GlobalPosition.DistanceTo(safeTarget);
			bool blockedByWall = IsLineBlocked(camPos, _chestItem.GlobalPosition);

			if (blockedByWall || distToTarget > 0.70f)
				_chestStuckTimer += dt;
			else
				_chestStuckTimer = 0.0f;

			if ((blockedByWall && _chestStuckTimer >= 0.18f) || distToTarget > 1.4f || _chestStuckTimer >= 0.45f)
			{
				SnapChestItem(safeTarget, Basis.FromEuler(new Vector3(0.0f, _yaw, 0.0f)));
				return;
			}

			Vector3 handleOffset = _chestItem.GlobalTransform.Basis.Y * 0.11f;
			Vector3 handleWorldPos = _chestItem.GlobalPosition + handleOffset;
			Vector3 targetHandlePos = safeTarget + Vector3.Up * 0.11f;
			Vector3 toTarget = targetHandlePos - handleWorldPos;
			Vector3 relVel = _chestItem.LinearVelocity - LinearVelocity;
			float bodyMass = Mathf.Max(_chestItem.Mass, 0.1f);
			Vector3 force = (toTarget * 115.0f - relVel * 14.0f + Vector3.Up * 9.8f) * bodyMass;
			if (force.Length() > MaxGrabForce)
				force = force.Normalized() * MaxGrabForce;

			_chestItem.ApplyForce(force, handleOffset);
			_chestItem.AngularVelocity *= 0.88f;
			return;
		}

		if (_chestItem is CompassItem)
		{
			Vector3 idealHoldWorld = _camera.ToGlobal(new Vector3(-0.18f, -0.14f, -0.36f));
			Vector3 safeTarget = GetSafeHoldPosition(camPos, idealHoldWorld, 0.10f);
			Basis compassBasis = _camera.GlobalTransform.Basis * Basis.FromEuler(new Vector3(Mathf.DegToRad(28.0f), 0.0f, 0.0f));
			DriveAlignedChestItem(dt, safeTarget, compassBasis);
			return;
		}

		if (_chestItem is WallMarkerItem chestMarker)
		{
			float pushFwd = chestMarker.IsActivelyDrawing ? -0.12f : 0.0f;
			Vector3 idealHoldWorld = _camera.ToGlobal(new Vector3(-0.22f, -0.16f, -0.44f + pushFwd));
			Vector3 safeTarget = GetSafeHoldPosition(camPos, idealHoldWorld, 0.12f);
			Basis markerBasis = chestMarker.Kind == WallMarkerItem.MarkerKind.Chalk
				? _camera.GlobalTransform.Basis * Basis.FromEuler(new Vector3(Mathf.DegToRad(-72.0f), 0.0f, Mathf.DegToRad(14.0f)))
				: _camera.GlobalTransform.Basis * Basis.FromEuler(new Vector3(Mathf.DegToRad(-14.0f), 0.0f, Mathf.DegToRad(8.0f)));
			DriveAlignedChestItem(dt, safeTarget, markerBasis);
			return;
		}

		// Generic offhand props (batteries, oil canisters, rations, cans): fixed offhand hold distance
		Vector3 genericIdeal = (IsSatchelOpen && _satchel != null && _satchel.TryGetChestPocketAnchorWorld(out Vector3 anchorPos, out Basis anchorBasis))
			? anchorPos + anchorBasis.Y * 0.03f
			: _camera.ToGlobal(new Vector3(-0.24f, -0.16f, -0.52f));
		Vector3 genericSafe = GetSafeHoldPosition(camPos, genericIdeal, 0.14f);
		float genericDist = _chestItem.GlobalPosition.DistanceTo(genericSafe);
		bool genericBlocked = IsLineBlocked(camPos, _chestItem.GlobalPosition);

		if (genericBlocked || genericDist > 0.75f)
			_chestStuckTimer += dt;
		else
			_chestStuckTimer = 0.0f;

		if ((genericBlocked && _chestStuckTimer >= 0.20f) || genericDist > 1.5f || _chestStuckTimer >= 0.50f)
		{
			SnapChestItem(genericSafe, _camera.GlobalTransform.Basis);
			return;
		}

		Vector3 genToTarget = genericSafe - _chestItem.GlobalPosition;
		Vector3 desiredVel = LinearVelocity + genToTarget * 14.0f;
		Vector3 velError = desiredVel - _chestItem.LinearVelocity;
		Vector3 accel = velError * (0.35f / Mathf.Max(dt, 0.008f));
		if (accel.Length() > 55.0f)
			accel = accel.Normalized() * 55.0f;

		float genMass = Mathf.Max(_chestItem.Mass, 0.02f);
		Vector3 genForce = (accel + Vector3.Up * 9.8f) * genMass;
		if (genForce.Length() > MaxGrabForce)
			genForce = genForce.Normalized() * MaxGrabForce;

		_chestItem.ApplyCentralForce(genForce);
		_chestItem.AngularVelocity *= 0.82f;
	}

	private void SnapChestItem(Vector3 targetPos, Basis targetBasis)
	{
		Transform3D recovered = new Transform3D(targetBasis, targetPos);
		_chestItem.GlobalTransform = recovered;
		PhysicsServer3D.BodySetState(_chestItem.GetRid(), PhysicsServer3D.BodyState.Transform, recovered);
		PhysicsServer3D.BodySetState(_chestItem.GetRid(), PhysicsServer3D.BodyState.LinearVelocity, LinearVelocity);
		PhysicsServer3D.BodySetState(_chestItem.GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
		_chestStuckTimer = 0.0f;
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

	// Returns whichever physics prop the player is currently aiming at (used by batteries/oil canisters)
	public RigidBody3D GetLookedAtBody()
	{
		if (_grabRay == null)
			return null;
		_grabRay.ForceRaycastUpdate();
		if (_grabRay.IsColliding() && _grabRay.GetCollider() is RigidBody3D body && body != this && body != _heldBody && body != _chestItem)
			return body;
		return null;
	}

	public T FindSatchelItem<T>() where T : RigidBody3D
	{
		return _satchel?.FindStoredItem<T>();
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
		if (HasChestItem)
			_heldBody.AddCollisionExceptionWith(_chestItem);

		if (body is Flashlight)
		{
			_heldDistance = 0.58f;
			_grabTarget.Position = new Vector3(0.18f, -0.16f, -_heldDistance);
		}
		else if (body is OilLantern)
		{
			_heldDistance = 0.62f;
			_grabTarget.Position = new Vector3(0.24f, -0.14f, -_heldDistance);
		}
		else if (body is Knife)
		{
			_heldDistance = 0.52f;
			_grabTarget.Position = new Vector3(0.22f, -0.15f, -_heldDistance);
		}
		else if (body is WallMarkerItem)
		{
			_heldDistance = 0.48f;
			_grabTarget.Position = new Vector3(0.20f, -0.14f, -_heldDistance);
		}
		else if (body is CompassItem)
		{
			_heldDistance = 0.36f;
			_grabTarget.Position = new Vector3(0.15f, -0.13f, -_heldDistance);
		}
		else
		{
			_heldDistance = 0.95f;
			_grabTarget.Position = new Vector3(0.0f, -0.06f, -_heldDistance);
		}
	}

	private bool TryGrabBody()
	{
		_grabRay.ForceRaycastUpdate();
		if (!_grabRay.IsColliding())
			return false;

		if (_grabRay.GetCollider() is RigidBody3D body && body != this && body != _chestItem)
		{
			_heldBody = body;
			_heldStuckTimer = 0.0f;
			// Ignore collisions between the player capsule and whatever we're carrying so it can't push us around
			AddCollisionExceptionWith(_heldBody);
			if (HasChestItem)
				_heldBody.AddCollisionExceptionWith(_chestItem);
			if (body is Flashlight)
			{
				// Hold the flashlight down and to the right like a real hand position
				_heldDistance = 0.58f;
				_grabTarget.Position = new Vector3(0.18f, -0.16f, -_heldDistance);
			}
			else if (body is OilLantern)
			{
				// Carry the oil lantern slightly forward and right like holding a bail handle
				_heldDistance = 0.62f;
				_grabTarget.Position = new Vector3(0.24f, -0.14f, -_heldDistance);
			}
			else if (body is Knife)
			{
				// Hold the knife low and forward-right so the blade points ahead
				_heldDistance = 0.52f;
				_grabTarget.Position = new Vector3(0.22f, -0.15f, -_heldDistance);
			}
			else if (body is WallMarkerItem)
			{
				_heldDistance = 0.48f;
				_grabTarget.Position = new Vector3(0.20f, -0.14f, -_heldDistance);
			}
			else if (body is CompassItem)
			{
				_heldDistance = 0.36f;
				_grabTarget.Position = new Vector3(0.15f, -0.13f, -_heldDistance);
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
			return true;
		}
		return false;
	}

	private SurvivalBed TryFindBedTarget()
	{
		if (_camera == null || !IsInsideTree())
			return null;

		Vector3 origin = _camera.GlobalPosition;
		Vector3 end = origin + (-_camera.GlobalTransform.Basis.Z) * BedInteractRange;
		var exclude = new Godot.Collections.Array<Rid> { GetRid() };
		if (_heldBody != null && IsInstanceValid(_heldBody))
			exclude.Add(_heldBody.GetRid());
		if (_chestItem != null && IsInstanceValid(_chestItem))
			exclude.Add(_chestItem.GetRid());

		var query = PhysicsRayQueryParameters3D.Create(origin, end);
		query.CollideWithAreas = true;
		query.CollideWithBodies = true;
		query.Exclude = exclude;

		var hit = GetWorld3D().DirectSpaceState.IntersectRay(query);
		if (hit.Count > 0 && hit.TryGetValue("collider", out Variant colliderVar))
		{
			return colliderVar.AsGodotObject() as SurvivalBed;
		}
		return null;
	}

	private bool TryStartResting()
	{
		SurvivalBed bed = TryFindBedTarget();
		if (bed == null)
			return false;

		StartResting(bed);
		return true;
	}

	private void StartResting(SurvivalBed bed)
	{
		CloseSatchel();
		CloseNotebook();
		ReleaseGrabbedBody();

		_preRestPosition = GlobalPosition;
		_preRestYaw = _yaw;
		_preRestPitch = _pitch;

		_activeBed = bed;
		_isResting = true;
		_isSprinting = false;
		_peekFactor = 0.0f;
		_peekOffsetX = 0.0f;
		_peekDropY = 0.0f;
		_camera.Position = Vector3.Zero;

		// Freeze capsule while resting so the player never clips into or gets pushed by the bed collider
		Freeze = true;
		_collisionShape.Disabled = true;
		LinearVelocity = Vector3.Zero;
		AngularVelocity = Vector3.Zero;

		bed.GetRestWorldPose(out _, out Vector3 lookDir);
		_restBaseYaw = Mathf.Atan2(-lookDir.X, -lookDir.Z);
		_restBasePitch = Mathf.Asin(Mathf.Clamp(lookDir.Y, -0.95f, 0.95f));
		_restLookYawOffset = 0.0f;
		_restLookPitchOffset = 0.0f;

		_needs?.SetResting(true, bed.FatigueRecoveryPerSecond);
	}

	private void UpdateResting(float dt)
	{
		if (_activeBed == null || !IsInstanceValid(_activeBed))
		{
			StopResting();
			return;
		}

		_activeBed.GetRestWorldPose(out Vector3 eyeWorldPos, out _);
		float t = Mathf.Clamp(RestCameraLerpSpeed * dt, 0.0f, 1.0f);

		_head.GlobalPosition = _head.GlobalPosition.Lerp(eyeWorldPos, t);
		_yaw = Mathf.LerpAngle(_yaw, _restBaseYaw + _restLookYawOffset, t);
		_pitch = Mathf.Lerp(_pitch, _restBasePitch + _restLookPitchOffset, t);

		// Gentle head tilt onto the pillow plus slow breathing rise/fall
		float breathPitch = Mathf.Sin(_shakeClock * 1.15f) * Mathf.DegToRad(0.75f);
		float targetRoll = Mathf.DegToRad(8.0f) + Mathf.Cos(_shakeClock * 0.85f) * Mathf.DegToRad(0.6f);
		_camPitchOffset = Mathf.Lerp(_camPitchOffset, breathPitch, t);
		_camRollOffset = Mathf.Lerp(_camRollOffset, targetRoll, t);

		_head.Rotation = new Vector3(0.0f, _yaw, 0.0f);
		ApplyCameraRotation();
	}

	public void StopResting()
	{
		if (!_isResting)
			return;

		_isResting = false;
		_activeBed = null;
		_needs?.SetResting(false);

		_collisionShape.Disabled = false;
		Freeze = false;
		TeleportTo(_preRestPosition);

		float headY = _stance switch
		{
			PlayerStance.Prone => ProneHeadOffset,
			PlayerStance.Crouching => CrouchHeadOffset,
			_ => StandingHeadOffset
		};
		_head.Position = new Vector3(0.0f, headY, 0.0f);
		_yaw = _preRestYaw;
		_pitch = _preRestPitch;
		_camPitchOffset = 0.0f;
		_camRollOffset = 0.0f;
		_head.Rotation = new Vector3(0.0f, _yaw, 0.0f);
		ApplyCameraRotation();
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

		if (_heldBody is OilLantern)
		{
			UpdateHeldLantern(dt);
			return;
		}

		if (_heldBody is Knife)
		{
			UpdateHeldKnife(dt);
			return;
		}

		if (_heldBody is WallMarkerItem)
		{
			UpdateHeldWallMarker(dt);
			return;
		}

		if (_heldBody is CompassItem)
		{
			UpdateHeldCompass(dt);
			return;
		}

		bool swinging = _itemSwingTimer > 0.0f;
		Vector3 idealTarget = _grabTarget.GlobalPosition;
		if (swinging)
		{
			float swingProgress = 1.0f - (_itemSwingTimer / Mathf.Max(ItemSwingDuration, 0.01f));
			float swingArc = Mathf.Sin(swingProgress * Mathf.Pi);
			idealTarget += (-_camera.GlobalTransform.Basis.Z) * (swingArc * 0.68f)
				- _camera.GlobalTransform.Basis.X * (swingArc * 0.14f);
		}

		// Clamp only against world walls during a melee swing so the prop drives into NPCs on layer 4
		Vector3 safeTarget = GetSafeHoldPosition(_camera.GlobalPosition, idealTarget, 0.14f, swinging ? 1u : uint.MaxValue);
		if (_heldBody.GlobalPosition.DistanceTo(safeTarget) > 3.2f)
		{
			ReleaseGrabbedBody();
			return;
		}

		// Mass-scaled critically damped steering: prevents lightweight props (like tin cans) from
		// overshooting and exploding while heavy props still feel limited by MaxGrabForce
		Vector3 toTarget = safeTarget - _heldBody.GlobalPosition;
		Vector3 desiredVel = LinearVelocity + toTarget * (swinging ? 24.0f : 14.0f);
		Vector3 velError = desiredVel - _heldBody.LinearVelocity;
		Vector3 accel = velError * ((swinging ? 0.55f : 0.35f) / Mathf.Max(dt, 0.008f));
		float maxAccel = swinging ? 85.0f : 55.0f;
		if (accel.Length() > maxAccel)
			accel = accel.Normalized() * maxAccel;

		float bodyMass = Mathf.Max(_heldBody.Mass, 0.02f);
		Vector3 force = (accel + Vector3.Up * 9.8f) * bodyMass;
		if (force.Length() > MaxGrabForce)
			force = force.Normalized() * MaxGrabForce;

		_heldBody.ApplyCentralForce(force);
		_heldBody.AngularVelocity *= 0.82f;
	}

	// Keeps a carried oil lantern hanging upright from its top handle with subtle motion sway
	private void UpdateHeldLantern(float dt)
	{
		Vector3 camPos = _camera.GlobalPosition;
		Vector3 idealHoldWorld = IsSatchelOpen
			? _camera.ToGlobal(new Vector3(0.32f, 0.15f, -0.44f))
			: (IsNotebookOpen
				? _camera.ToGlobal(new Vector3(0.26f, 0.07f, -0.26f))
				: _grabTarget.GlobalPosition);
		Vector3 safeTarget = GetSafeHoldPosition(camPos, idealHoldWorld, 0.16f);
		float distToTarget = _heldBody.GlobalPosition.DistanceTo(safeTarget);
		bool blockedByWall = IsLineBlocked(camPos, _heldBody.GlobalPosition);

		if (blockedByWall || distToTarget > 0.70f)
			_heldStuckTimer += dt;
		else
			_heldStuckTimer = 0.0f;

		if ((blockedByWall && _heldStuckTimer >= 0.18f) || distToTarget > 1.4f || _heldStuckTimer >= 0.45f)
		{
			Transform3D recovered = new Transform3D(Basis.FromEuler(new Vector3(0.0f, _yaw, 0.0f)), safeTarget);
			_heldBody.GlobalTransform = recovered;
			PhysicsServer3D.BodySetState(_heldBody.GetRid(), PhysicsServer3D.BodyState.Transform, recovered);
			PhysicsServer3D.BodySetState(_heldBody.GetRid(), PhysicsServer3D.BodyState.LinearVelocity, LinearVelocity);
			PhysicsServer3D.BodySetState(_heldBody.GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
			_heldStuckTimer = 0.0f;
			return;
		}

		// Apply spring pull near the top handle so the lantern naturally swings like a pendulum when moving
		Vector3 handleOffset = _heldBody.GlobalTransform.Basis.Y * 0.11f;
		Vector3 handleWorldPos = _heldBody.GlobalPosition + handleOffset;
		Vector3 targetHandlePos = safeTarget + Vector3.Up * 0.11f;
		Vector3 toTarget = targetHandlePos - handleWorldPos;
		Vector3 relVel = _heldBody.LinearVelocity - LinearVelocity;

		float bodyMass = Mathf.Max(_heldBody.Mass, 0.1f);
		Vector3 force = (toTarget * 115.0f - relVel * 14.0f + Vector3.Up * 9.8f) * bodyMass;
		if (force.Length() > MaxGrabForce)
			force = force.Normalized() * MaxGrabForce;

		_heldBody.ApplyForce(force, handleOffset);
		_heldBody.AngularVelocity *= 0.88f;
	}

	// Holds the knife steady in the right hand with the blade angled forward along the camera view
	private void UpdateHeldKnife(float dt)
	{
		float swingT = _heldBody is Knife heldKnife ? heldKnife.SwingAnimProgress : 0.0f;
		Vector3 camPos = _camera.GlobalPosition;
		Vector3 idealHoldWorld = _grabTarget.GlobalPosition
			+ (-_camera.GlobalTransform.Basis.Z) * (swingT * 0.52f)
			- _camera.GlobalTransform.Basis.X * (swingT * 0.10f);
		// Only clamp against world walls (layer 1) so the physics blade can drive into NPCs on layer 4
		Vector3 safeTarget = GetSafeHoldPosition(camPos, idealHoldWorld, 0.12f, collisionMask: 1u);
		float distToTarget = _heldBody.GlobalPosition.DistanceTo(safeTarget);
		bool blockedByWall = IsLineBlocked(camPos, _heldBody.GlobalPosition, collisionMask: 1u);

		if (blockedByWall || distToTarget > 0.75f)
			_heldStuckTimer += dt;
		else
			_heldStuckTimer = 0.0f;

		Basis aimBasis = _camera.GlobalTransform.Basis * Basis.FromEuler(new Vector3(Mathf.DegToRad(-12.0f - swingT * 26.0f), Mathf.DegToRad(8.0f), Mathf.DegToRad(-14.0f)));
		if ((blockedByWall && _heldStuckTimer >= 0.16f) || distToTarget > 1.45f || _heldStuckTimer >= 0.45f)
		{
			Transform3D recovered = new Transform3D(aimBasis, safeTarget);
			_heldBody.GlobalTransform = recovered;
			PhysicsServer3D.BodySetState(_heldBody.GetRid(), PhysicsServer3D.BodyState.Transform, recovered);
			PhysicsServer3D.BodySetState(_heldBody.GetRid(), PhysicsServer3D.BodyState.LinearVelocity, LinearVelocity);
			PhysicsServer3D.BodySetState(_heldBody.GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
			_heldStuckTimer = 0.0f;
			return;
		}

		Vector3 toTarget = safeTarget - _heldBody.GlobalPosition;
		Vector3 relativeVel = _heldBody.LinearVelocity - LinearVelocity;
		float bodyMass = Mathf.Max(_heldBody.Mass, 0.08f);
		float stiffness = GrabStiffness * (swingT > 0.05f ? 2.15f : 1.65f);
		Vector3 force = (toTarget * stiffness - relativeVel * (GrabDamping * 1.1f) + Vector3.Up * 9.8f) * bodyMass;
		if (force.Length() > MaxGrabForce)
			force = force.Normalized() * MaxGrabForce;
		_heldBody.ApplyCentralForce(force);

		Quaternion targetRot = aimBasis.GetRotationQuaternion();
		Quaternion currentRot = _heldBody.GlobalTransform.Basis.GetRotationQuaternion();
		Quaternion deltaRot = targetRot * currentRot.Inverse();
		if (deltaRot.W < 0.0f)
			deltaRot = -deltaRot;

		float angle = deltaRot.GetAngle();
		_heldBody.AngularVelocity = angle > 0.001f ? deltaRot.GetAxis() * (angle * HeldItemAlignSpeed) : Vector3.Zero;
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
		if (_needs != null)
		{
			_needs.GetHandTremorAngles(out float tremorPitch, out float tremorYaw);
			if (Mathf.Abs(tremorPitch) > 0.0001f || Mathf.Abs(tremorYaw) > 0.0001f)
				aimBasis = aimBasis * Basis.FromEuler(new Vector3(tremorPitch, tremorYaw, 0.0f));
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
	private Vector3 GetSafeHoldPosition(Vector3 from, Vector3 idealTarget, float wallMargin, uint collisionMask = uint.MaxValue)
	{
		var spaceState = GetWorld3D().DirectSpaceState;
		var query = PhysicsRayQueryParameters3D.Create(from, idealTarget, collisionMask);
		var exclude = new Godot.Collections.Array<Rid> { GetRid() };
		if (_heldBody != null && IsInstanceValid(_heldBody))
			exclude.Add(_heldBody.GetRid());
		if (_chestItem != null && IsInstanceValid(_chestItem))
			exclude.Add(_chestItem.GetRid());
		query.Exclude = exclude;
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

	private bool IsLineBlocked(Vector3 from, Vector3 to, uint collisionMask = uint.MaxValue)
	{
		var spaceState = GetWorld3D().DirectSpaceState;
		var query = PhysicsRayQueryParameters3D.Create(from, to, collisionMask);
		var exclude = new Godot.Collections.Array<Rid> { GetRid() };
		if (_heldBody != null && IsInstanceValid(_heldBody))
			exclude.Add(_heldBody.GetRid());
		if (_chestItem != null && IsInstanceValid(_chestItem))
			exclude.Add(_chestItem.GetRid());
		query.Exclude = exclude;
		return spaceState.IntersectRay(query).Count > 0;
	}

	private void UpdateWallMarkers(float dt)
	{
		bool canUse = !IsSatchelOpen && !IsNotebookOpen && !IsConsoleOpen && !IsIncapacitated && !_isNoclip && !_isResting;

		if (_heldBody is WallMarkerItem heldMarker && IsInstanceValid(heldMarker))
		{
			bool wantDraw = canUse && Input.IsActionPressed("use_item");
			heldMarker.UpdateDrawing(this, _camera, dt, wantDraw);
		}

		if (_chestItem is WallMarkerItem chestMarker && IsInstanceValid(chestMarker))
		{
			bool wantDraw = canUse && Input.IsActionPressed("use_offhand");
			chestMarker.UpdateDrawing(this, _camera, dt, wantDraw);
		}
	}

	private void UpdateHeldWallMarker(float dt)
	{
		var marker = _heldBody as WallMarkerItem;
		float pushForward = (marker != null && marker.IsActivelyDrawing) ? 0.14f : 0.0f;
		Vector3 idealHoldWorld = _grabTarget.GlobalPosition + (-_camera.GlobalTransform.Basis.Z) * pushForward;
		Basis aimBasis = marker != null && marker.Kind == WallMarkerItem.MarkerKind.Chalk
			? _camera.GlobalTransform.Basis * Basis.FromEuler(new Vector3(Mathf.DegToRad(-72.0f), 0.0f, Mathf.DegToRad(-12.0f)))
			: _camera.GlobalTransform.Basis * Basis.FromEuler(new Vector3(Mathf.DegToRad(-14.0f), 0.0f, Mathf.DegToRad(-8.0f)));
		DriveAlignedHeldItem(dt, idealHoldWorld, aimBasis, wallMargin: 0.12f);
	}

	private void UpdateHeldCompass(float dt)
	{
		Vector3 idealHoldWorld = _grabTarget.GlobalPosition;
		// Tilt the compass face 28 degrees toward the player so the North (+Z) needle is effortless to read
		Basis aimBasis = _camera.GlobalTransform.Basis * Basis.FromEuler(new Vector3(Mathf.DegToRad(28.0f), 0.0f, 0.0f));
		DriveAlignedHeldItem(dt, idealHoldWorld, aimBasis, wallMargin: 0.10f);
	}

	private void DriveAlignedHeldItem(float dt, Vector3 idealHoldWorld, Basis aimBasis, float wallMargin)
	{
		Vector3 camPos = _camera.GlobalPosition;
		Vector3 safeTarget = GetSafeHoldPosition(camPos, idealHoldWorld, wallMargin);
		float distToTarget = _heldBody.GlobalPosition.DistanceTo(safeTarget);
		bool blockedByWall = IsLineBlocked(camPos, _heldBody.GlobalPosition);

		if (blockedByWall || distToTarget > 0.70f)
			_heldStuckTimer += dt;
		else
			_heldStuckTimer = 0.0f;

		if ((blockedByWall && _heldStuckTimer >= 0.16f) || distToTarget > 1.35f || _heldStuckTimer >= 0.45f)
		{
			Transform3D recovered = new Transform3D(aimBasis, safeTarget);
			_heldBody.GlobalTransform = recovered;
			PhysicsServer3D.BodySetState(_heldBody.GetRid(), PhysicsServer3D.BodyState.Transform, recovered);
			PhysicsServer3D.BodySetState(_heldBody.GetRid(), PhysicsServer3D.BodyState.LinearVelocity, LinearVelocity);
			PhysicsServer3D.BodySetState(_heldBody.GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
			_heldStuckTimer = 0.0f;
			return;
		}

		Vector3 toTarget = safeTarget - _heldBody.GlobalPosition;
		Vector3 relativeVel = _heldBody.LinearVelocity - LinearVelocity;
		float bodyMass = Mathf.Max(_heldBody.Mass, 0.04f);
		Vector3 force = (toTarget * (GrabStiffness * 1.55f) - relativeVel * (GrabDamping * 1.1f) + Vector3.Up * 9.8f) * bodyMass;
		if (force.Length() > MaxGrabForce)
			force = force.Normalized() * MaxGrabForce;
		_heldBody.ApplyCentralForce(force);

		Quaternion targetRot = aimBasis.GetRotationQuaternion();
		Quaternion currentRot = _heldBody.GlobalTransform.Basis.GetRotationQuaternion();
		Quaternion deltaRot = targetRot * currentRot.Inverse();
		if (deltaRot.W < 0.0f)
			deltaRot = -deltaRot;

		float angle = deltaRot.GetAngle();
		_heldBody.AngularVelocity = angle > 0.001f ? deltaRot.GetAxis() * (angle * HeldItemAlignSpeed) : Vector3.Zero;
	}

	private void DriveAlignedChestItem(float dt, Vector3 safeTarget, Basis aimBasis)
	{
		Vector3 camPos = _camera.GlobalPosition;
		float distToTarget = _chestItem.GlobalPosition.DistanceTo(safeTarget);
		bool blockedByWall = IsLineBlocked(camPos, _chestItem.GlobalPosition);

		if (blockedByWall || distToTarget > 0.70f)
			_chestStuckTimer += dt;
		else
			_chestStuckTimer = 0.0f;

		if ((blockedByWall && _chestStuckTimer >= 0.16f) || distToTarget > 1.35f || _chestStuckTimer >= 0.45f)
		{
			SnapChestItem(safeTarget, aimBasis);
			return;
		}

		Vector3 toTarget = safeTarget - _chestItem.GlobalPosition;
		Vector3 relativeVel = _chestItem.LinearVelocity - LinearVelocity;
		float bodyMass = Mathf.Max(_chestItem.Mass, 0.04f);
		Vector3 force = (toTarget * (GrabStiffness * 1.55f) - relativeVel * (GrabDamping * 1.1f) + Vector3.Up * 9.8f) * bodyMass;
		if (force.Length() > MaxGrabForce)
			force = force.Normalized() * MaxGrabForce;
		_chestItem.ApplyCentralForce(force);

		Quaternion targetRot = aimBasis.GetRotationQuaternion();
		Quaternion currentRot = _chestItem.GlobalTransform.Basis.GetRotationQuaternion();
		Quaternion deltaRot = targetRot * currentRot.Inverse();
		if (deltaRot.W < 0.0f)
			deltaRot = -deltaRot;

		float angle = deltaRot.GetAngle();
		_chestItem.AngularVelocity = angle > 0.001f ? deltaRot.GetAxis() * (angle * HeldItemAlignSpeed) : Vector3.Zero;
	}

	private void ReleaseGrabbedBody()
	{
		if (_heldBody != null && IsInstanceValid(_heldBody))
		{
			if (_heldBody is WallMarkerItem marker)
				marker.ResetStroke();
			RemoveCollisionExceptionWith(_heldBody);
			if (HasChestItem)
				_heldBody.RemoveCollisionExceptionWith(_chestItem);
		}
		_heldBody = null;
		_heldStuckTimer = 0.0f;
	}

	// Uses whatever item is currently carried in the offhand/chest slot (bound to H)
	private bool TryUseOffhandItem()
	{
		if (!HasChestItem)
			return false;

		if (_chestItem is Flashlight chestLight)
		{
			chestLight.Toggle();
			return true;
		}
		if (_chestItem is OilLantern chestLantern)
		{
			chestLantern.Toggle();
			return true;
		}
		if (_chestItem is ConsumableItem chestConsumable)
		{
			return chestConsumable.Consume(this);
		}
		if (_chestItem is FuelSupplyItem chestFuel)
		{
			return chestFuel.TryUse(this);
		}
		if (_chestItem is Knife chestKnife)
		{
			return chestKnife.TryAttackByPlayer(this);
		}
		return false;
	}

	private void TryPunch()
	{
		if (_punchCooldownTimer > 0.0f || IsIncapacitated)
			return;

		// Punch with the empty right hand if holding an offhand item; otherwise alternate left/right
		_punchUsesLeftHand = !HasChestItem && !_punchUsesLeftHand;
		_punchTimer = PunchDuration;
		_punchCooldownTimer = PunchCooldown;
		_punchImpulseFired = false;

		AcousticSystem.Instance?.EmitSound(
			_camera.GlobalPosition,
			0.18f,
			6.0f,
			AcousticSoundType.Footstep,
			this,
			_punchImpactSound,
			1.35f,
			1.55f,
			-13.0f
		);
	}

	private void TrySwingHeldItem()
	{
		if (_heldBody == null || !IsInstanceValid(_heldBody) || _itemSwingCooldownTimer > 0.0f || IsIncapacitated)
			return;

		_itemSwingTimer = ItemSwingDuration;
		_itemSwingCooldownTimer = ItemSwingCooldown;

		ThrownImpactDamage.Arm(_heldBody, this, isMeleeSwing: true, windowSeconds: ItemSwingDuration + 0.08f);

		// Drive an immediate forward physics pulse into the held object
		Vector3 forward = -_camera.GlobalTransform.Basis.Z;
		float mass = Mathf.Max(_heldBody.Mass, 0.08f);
		_heldBody.ApplyCentralImpulse(forward * Mathf.Clamp(5.2f / Mathf.Sqrt(mass), 3.4f, 8.5f) * mass);
	}

	private void BuildHandSpheres()
	{
		if (_camera == null)
			return;

		Color handColor = new Color(0.76f, 0.68f, 0.62f);

		_rightHand = new PhysicsHand { Name = "RightPhysicsHand" };
		AddChild(_rightHand);
		_rightHand.Configure(this, this, PunchHandRadius, 1.4f, handColor, castShadow: false, canHitNpcs: true, canHitPlayer: false, impactSound: _punchImpactSound);

		_leftHand = new PhysicsHand { Name = "LeftPhysicsHand" };
		AddChild(_leftHand);
		_leftHand.Configure(this, this, PunchHandRadius, 1.4f, handColor, castShadow: false, canHitNpcs: true, canHitPlayer: false, impactSound: _punchImpactSound);

		_rightHand.AddCollisionExceptionWith(_leftHand);
		_rightHand.TeleportTo(_camera.ToGlobal(new Vector3(0.24f, -0.22f, -0.34f)), Vector3.Zero);
		_leftHand.TeleportTo(_camera.ToGlobal(new Vector3(-0.24f, -0.22f, -0.34f)), Vector3.Zero);
	}

	private void SetHandSpheresVisible(bool visible)
	{
		if (_rightHand != null && IsInstanceValid(_rightHand))
			_rightHand.SetActive(visible);
		if (_leftHand != null && IsInstanceValid(_leftHand))
			_leftHand.SetActive(visible);
	}

	private void UpdateCombatAndHands(float dt)
	{
		if (_punchCooldownTimer > 0.0f)
			_punchCooldownTimer = Mathf.Max(0.0f, _punchCooldownTimer - dt);
		if (_itemSwingCooldownTimer > 0.0f)
			_itemSwingCooldownTimer = Mathf.Max(0.0f, _itemSwingCooldownTimer - dt);
		if (_itemSwingTimer > 0.0f)
			_itemSwingTimer = Mathf.Max(0.0f, _itemSwingTimer - dt);

		if (_punchTimer > 0.0f)
		{
			_punchTimer = Mathf.Max(0.0f, _punchTimer - dt);
			float progress = 1.0f - (_punchTimer / Mathf.Max(PunchDuration, 0.01f));
			if (progress >= 0.18f && !_punchImpulseFired)
			{
				_punchImpulseFired = true;
				PhysicsHand activeHand = _punchUsesLeftHand ? _leftHand : _rightHand;
				if (activeHand != null && IsInstanceValid(activeHand))
				{
					activeHand.ArmPunch(PunchDamage, baseInjury: 0.10f, windowSeconds: PunchDuration * 0.72f, minImpactSpeed: 1.8f);
					activeHand.LaunchPunchImpulse(-_camera.GlobalTransform.Basis.Z, speed: 9.2f);
				}
			}
		}

		UpdateHandSpheres(dt);
	}

	private void UpdateHandSpheres(float dt)
	{
		if (_rightHand == null || _leftHand == null)
			return;

		bool showHands = !_isNoclip && !IsIncapacitated;
		SetHandSpheresVisible(showHands);
		if (!showHands)
			return;

		bool hasHeld = _heldBody != null && IsInstanceValid(_heldBody);
		_rightHand.SetIgnoredItem(hasHeld ? _heldBody : null);
		_leftHand.SetIgnoredItem(HasChestItem ? _chestItem : null);

		float idleBob = Mathf.Sin(_shakeClock * 2.2f) * 0.006f;

		// Right physics hand: moves as one unit with held item's physics body, or runs free Jolt spring/punch physics
		if (hasHeld)
		{
			_rightHand.AttachToHeldItem(_heldBody, GetItemLocalGripOffset(_heldBody));
		}
		else
		{
			bool rightPunching = _punchTimer > 0.0f && !_punchUsesLeftHand;
			Vector3 rightWorldTarget = rightPunching
				? _camera.ToGlobal(EvaluatePunchHandLocalPos(isLeft: false))
				: _camera.ToGlobal(new Vector3(0.24f, -0.22f + idleBob, -0.34f));
			_rightHand.DriveToward(
				rightWorldTarget,
				LinearVelocity,
				dt,
				stiffness: rightPunching ? 340.0f : 200.0f,
				damping: 24.0f,
				maxAccel: rightPunching ? 260.0f : 140.0f,
				maxSnapDist: 1.35f
			);
		}

		// Left physics hand: moves as one unit with offhand/chest item's physics body, or runs free Jolt spring/punch physics
		if (HasChestItem)
		{
			_leftHand.AttachToHeldItem(_chestItem, GetItemLocalGripOffset(_chestItem));
		}
		else
		{
			bool leftPunching = _punchTimer > 0.0f && _punchUsesLeftHand;
			Vector3 leftWorldTarget = leftPunching
				? _camera.ToGlobal(EvaluatePunchHandLocalPos(isLeft: true))
				: _camera.ToGlobal(new Vector3(-0.24f, -0.22f - idleBob, -0.34f));
			_leftHand.DriveToward(
				leftWorldTarget,
				LinearVelocity,
				dt,
				stiffness: leftPunching ? 340.0f : 200.0f,
				damping: 24.0f,
				maxAccel: leftPunching ? 260.0f : 140.0f,
				maxSnapDist: 1.35f
			);
		}
	}

	private static Vector3 GetItemLocalGripOffset(RigidBody3D item)
	{
		if (item is OilLantern)
			return new Vector3(0.0f, 0.145f, 0.0f);
		if (item is Flashlight)
			return new Vector3(0.0f, -0.01f, 0.04f);
		if (item is Knife)
			return new Vector3(0.0f, -0.01f, 0.06f);
		if (item is CompassItem)
			return new Vector3(0.0f, -0.022f, 0.0f);
		if (item is WallMarkerItem marker)
			return marker.Kind == WallMarkerItem.MarkerKind.SprayPaint ? new Vector3(0.0f, -0.03f, 0.0f) : new Vector3(0.0f, -0.02f, 0.0f);
		return new Vector3(0.0f, -0.02f, 0.0f);
	}

	private Vector3 EvaluatePunchHandLocalPos(bool isLeft)
	{
		float sign = isLeft ? -1.0f : 1.0f;
		float progress = 1.0f - (_punchTimer / Mathf.Max(PunchDuration, 0.01f));
		Vector3 rest = new Vector3(sign * 0.24f, -0.22f, -0.34f);
		Vector3 windup = new Vector3(sign * 0.28f, -0.24f, -0.20f);
		Vector3 extended = new Vector3(sign * 0.06f, -0.10f, -PunchReach);

		if (progress < 0.18f)
			return rest.Lerp(windup, progress / 0.18f);
		if (progress < 0.52f)
			return windup.Lerp(extended, (progress - 0.18f) / 0.34f);
		return extended.Lerp(rest, (progress - 0.52f) / 0.48f);
	}

	// Scales throw speed by mass so light items arc cleanly down hallways while heavy props feel weighty
	private void ThrowGrabbedBody()
	{
		if (_heldBody == null)
			return;

		if (_heldBody is Knife thrownKnife)
			thrownKnife.NotifyThrownBy(this);
		else
			ThrownImpactDamage.Arm(_heldBody, this, isMeleeSwing: false, windowSeconds: 2.2f);

		Vector3 forward = -_camera.GlobalTransform.Basis.Z;
		float bodyMass = Mathf.Max(_heldBody.Mass, 0.05f);
		float needsMult = _needs != null ? _needs.GetThrowImpulseMultiplier() : 1.0f;
		float throwSpeed = Mathf.Clamp(ThrowImpulse / Mathf.Sqrt(bodyMass), 4.5f, 11.5f) * needsMult;
		_heldBody.ApplyCentralImpulse(forward * throwSpeed * bodyMass);
		ReleaseGrabbedBody();
	}
}
