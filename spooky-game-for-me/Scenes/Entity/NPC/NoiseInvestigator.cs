using Godot;
using System;
using System.Collections.Generic;

// Catacomb stalker NPC that spawns in the 2x2 landmark chamber.
// Combines three senses:
// 1. Acoustics: hears footsteps, tin cans, and impacts through AcousticSystem (walls + bounces).
// 2. Line-of-sight: spots the player inside its vision cone (which sweeps with its head).
// 3. External lights: notices other light sources (like a flashlight beam hitting a wall or
//    shining onto the NPC) while ignoring its own SearchLight.
public partial class NoiseInvestigator : CharacterBody3D
{
	public enum NpcState
	{
		Idle,
		InvestigatingMove,
		InvestigatingLook,
		Chasing,
		Returning
	}

	[ExportGroup("Hearing & Reaction")]
	[Export] public float HearingThreshold = 0.10f;       // Minimum perceived loudness needed to grab attention
	[Export] public float UrgentLoudnessThreshold = 0.48f; // Loud noises (tin cans, sprinting) make it move faster
	[Export] public float InvestigateLookDuration = 4.5f;
	[Export] public float RetargetCooldown = 0.55f;
	[Export] public bool DebugPrintSenses = false;

	[ExportGroup("Vision & Line of Sight")]
	[Export] public float VisionRange = 13.5f;
	[Export] public float VisionHalfAngleDeg = 48.0f;
	[Export] public float CloseAwarenessRange = 1.85f;    // Peripheral range so the player can't brush past its shoulder
	[Export] public float LosMemorySeconds = 1.15f;       // Brief grace period before switching from chase to search
	[Export] public float SenseCheckInterval = 0.12f;

	[ExportGroup("Light Detection")]
	[Export] public float LightDetectionRange = 18.0f;
	[Export] public float MinDetectableLightEnergy = 0.15f; // Ignores tiny ambient fill lights
	[Export] public float LightRetargetMoveThreshold = 1.15f;

	[ExportGroup("Movement")]
	[Export] public float WalkSpeed = 2.05f;
	[Export] public float AlertSpeed = 3.15f;
	[Export] public float ChaseSpeed = 3.55f;
	[Export] public float StopDistanceFromPlayer = 1.35f;
	[Export] public float TurnSpeed = 5.5f;
	[Export] public float WaypointReachRadius = 0.42f;
	[Export] public float Gravity = 18.0f;

	[ExportGroup("Footstep Acoustics")]
	[Export] public AudioStream FootstepSound;
	[Export] public float StrideDistance = 1.45f;

	public NpcState CurrentState { get; private set; } = NpcState.Idle;
	public bool HasLineOfSightToPlayer { get; private set; }

	private static readonly Color SearchLightIdleColor = new(0.98f, 0.78f, 0.48f);
	private static readonly Color SearchLightAlertColor = new(1.0f, 0.36f, 0.22f);
	private const float SearchLightVisibleFogEnergy = 0.45f;

	private CatacombGenerator _generator;
	private Node3D _head;
	private SpotLight3D _searchLight;
	private Player3d _player;
	private Vector3 _homePosition;

	private readonly List<Vector3> _path = new();
	private readonly List<Light3D> _externalLights = new();
	private int _pathIndex;
	private float _activeMoveSpeed;
	private float _lookTimer;
	private float _lookClock;
	private float _retargetTimer;
	private float _senseTimer;
	private float _lightScanTimer;
	private float _losMemoryTimer;
	private float _currentTargetLoudness;
	private Vector3 _lastKnownPlayerPos;
	private Vector3 _currentInvestigatePos;
	private float _stepDistanceAccum;
	private bool _isSearchLightVisibleToPlayer;

	public void Initialize(CatacombGenerator generator, Vector3 homePosition)
	{
		_generator = generator;
		_homePosition = homePosition;
	}

	public override void _Ready()
	{
		_head = GetNodeOrNull<Node3D>("Head");
		_searchLight = GetNodeOrNull<SpotLight3D>("Head/SearchLight");
		_homePosition = _homePosition == Vector3.Zero ? GlobalPosition : _homePosition;
		_activeMoveSpeed = WalkSpeed;

		if (FootstepSound == null && ResourceLoader.Exists("res://Assets/SoundAssets/Footstep.ogg"))
		{
			FootstepSound = ResourceLoader.Load<AudioStream>("res://Assets/SoundAssets/Footstep.ogg");
		}

		if (AcousticSystem.Instance != null)
		{
			AcousticSystem.Instance.SoundEmitted += OnSoundEmitted;
		}
	}

	public override void _ExitTree()
	{
		if (AcousticSystem.Instance != null)
		{
			AcousticSystem.Instance.SoundEmitted -= OnSoundEmitted;
		}
	}

	private void OnSoundEmitted(AcousticEvent soundEvent)
	{
		// Don't react to our own footsteps, and don't get distracted while staring directly at the player
		if (soundEvent.Source == this || AcousticSystem.Instance == null || CurrentState == NpcState.Chasing)
			return;

		// Evaluate from ear height using the same wall-thickness and corridor-bounce rules
		Vector3 earPos = GlobalPosition + Vector3.Up * 1.45f;
		AcousticPerception perception = AcousticSystem.Instance.EvaluatePerception(soundEvent, earPos, GetRid());

		if (perception.PerceivedLoudness < HearingThreshold)
			return;

		// If we're already heading to a sound, only switch targets if the cooldown is up or this one is louder
		bool alreadyChasing = CurrentState == NpcState.InvestigatingMove;
		if (alreadyChasing && _retargetTimer > 0.0f && perception.PerceivedLoudness <= _currentTargetLoudness * 1.1f)
			return;

		if (DebugPrintSenses)
		{
			GD.Print($"[NoiseInvestigator] Heard {soundEvent.SoundType} (perceived={perception.PerceivedLoudness:F2}, walls={perception.WallCount}, bounces={perception.BounceCount})");
		}

		_currentTargetLoudness = perception.PerceivedLoudness;
		_retargetTimer = RetargetCooldown;
		_activeMoveSpeed = perception.PerceivedLoudness >= UrgentLoudnessThreshold ? AlertSpeed : WalkSpeed;

		StartInvestigating(soundEvent.Position, _activeMoveSpeed);
	}

	public override void _PhysicsProcess(double delta)
	{
		float dt = (float)delta;
		_lookClock += dt;

		if (_retargetTimer > 0.0f)
			_retargetTimer = Mathf.Max(0.0f, _retargetTimer - dt);

		if (_losMemoryTimer > 0.0f)
			_losMemoryTimer = Mathf.Max(0.0f, _losMemoryTimer - dt);

		// Periodically run vision and external-light checks rather than raycasting every physics tick
		_senseTimer -= dt;
		if (_senseTimer <= 0.0f)
		{
			_senseTimer = SenseCheckInterval;
			UpdateVisionAndLightSenses();
		}

		Vector3 vel = Velocity;
		if (!IsOnFloor())
			vel.Y -= Gravity * dt;
		else
			vel.Y = 0.0f;

		switch (CurrentState)
		{
			case NpcState.Idle:
				vel.X = Mathf.Lerp(vel.X, 0.0f, 8.0f * dt);
				vel.Z = Mathf.Lerp(vel.Z, 0.0f, 8.0f * dt);
				SweepHead(dt, speed: 0.7f, maxAngleDeg: 34.0f);
				break;

			case NpcState.Chasing:
				UpdateChaseMovement(dt, ref vel);
				break;

			case NpcState.InvestigatingMove:
				FollowPath(dt, ref vel, onArrived: () =>
				{
					CurrentState = NpcState.InvestigatingLook;
					_lookTimer = InvestigateLookDuration;
					_currentTargetLoudness = 0.0f;
				});
				CenterHead(dt);
				break;

			case NpcState.InvestigatingLook:
				vel.X = Mathf.Lerp(vel.X, 0.0f, 8.0f * dt);
				vel.Z = Mathf.Lerp(vel.Z, 0.0f, 8.0f * dt);
				SweepHead(dt, speed: 1.55f, maxAngleDeg: 52.0f);

				_lookTimer -= dt;
				if (_lookTimer <= 0.0f)
				{
					_activeMoveSpeed = WalkSpeed;
					SetPathTo(_homePosition);
					CurrentState = NpcState.Returning;
				}
				break;

			case NpcState.Returning:
				FollowPath(dt, ref vel, onArrived: () =>
				{
					CurrentState = NpcState.Idle;
				});
				CenterHead(dt);
				break;
		}

		UpdateSearchLight(dt);

		Velocity = vel;
		MoveAndSlide();

		UpdateFootsteps(dt);
	}

	private void UpdateVisionAndLightSenses()
	{
		EnsurePlayerReference();
		UpdateSearchLightVisibilityToPlayer();

		// 1. Direct line-of-sight check against the player takes highest priority
		HasLineOfSightToPlayer = CanSeePlayer();
		if (HasLineOfSightToPlayer && _player != null)
		{
			_lastKnownPlayerPos = _player.GlobalPosition;
			_losMemoryTimer = LosMemorySeconds;

			if (CurrentState != NpcState.Chasing && DebugPrintSenses)
			{
				GD.Print("[NoiseInvestigator] Spotted player in line of sight.");
			}

			CurrentState = NpcState.Chasing;
			_activeMoveSpeed = ChaseSpeed;
			return;
		}

		// If we were chasing and lost sight of the player, switch to investigating their last seen spot
		if (CurrentState == NpcState.Chasing && _losMemoryTimer <= 0.0f)
		{
			if (DebugPrintSenses)
			{
				GD.Print("[NoiseInvestigator] Lost sight of player; investigating last known position.");
			}

			StartInvestigating(_lastKnownPlayerPos, AlertSpeed);
			return;
		}

		// 2. If we don't currently see the player, scan for external light sources (e.g. player flashlight)
		if (CurrentState != NpcState.Chasing)
		{
			CheckExternalLights();
		}
	}

	private void UpdateChaseMovement(float dt, ref Vector3 vel)
	{
		Vector3 targetPos = HasLineOfSightToPlayer && _player != null && IsInstanceValid(_player)
			? _player.GlobalPosition
			: _lastKnownPlayerPos;

		Vector3 toTarget = targetPos - GlobalPosition;
		toTarget.Y = 0.0f;
		float dist = toTarget.Length();

		if (dist > 0.05f)
		{
			Vector3 dir = toTarget / dist;
			float targetYaw = Mathf.Atan2(-dir.X, -dir.Z);
			Rotation = new Vector3(0.0f, Mathf.LerpAngle(Rotation.Y, targetYaw, TurnSpeed * 1.4f * dt), 0.0f);

			if (dist > StopDistanceFromPlayer)
			{
				vel.X = Mathf.Lerp(vel.X, dir.X * ChaseSpeed, 10.0f * dt);
				vel.Z = Mathf.Lerp(vel.Z, dir.Z * ChaseSpeed, 10.0f * dt);
			}
			else
			{
				vel.X = Mathf.Lerp(vel.X, 0.0f, 10.0f * dt);
				vel.Z = Mathf.Lerp(vel.Z, 0.0f, 10.0f * dt);
			}
		}

		CenterHead(dt);
	}

	private bool CanSeePlayer()
	{
		if (_player == null || !IsInstanceValid(_player))
			return false;

		Vector3 eyePos = GetEyePosition();
		Vector3 eyeForward = GetEyeForward();

		// Sample both the player's camera/head and torso so peeking around a corner or crouching still registers fairly
		Node3D playerCam = _player.GetNodeOrNull<Node3D>("Head/Camera3D");
		Vector3 headSample = playerCam != null ? playerCam.GlobalPosition : _player.GlobalPosition + Vector3.Up * 0.55f;
		Vector3 torsoSample = _player.GlobalPosition;

		return CanSeePoint(eyePos, eyeForward, headSample, VisionRange, VisionHalfAngleDeg, allowClosePeripheral: true, targetBody: _player)
			|| CanSeePoint(eyePos, eyeForward, torsoSample, VisionRange, VisionHalfAngleDeg, allowClosePeripheral: true, targetBody: _player);
	}

	private void CheckExternalLights()
	{
		_lightScanTimer -= SenseCheckInterval;
		if (_lightScanTimer <= 0.0f)
		{
			RefreshExternalLights();
			_lightScanTimer = 1.5f;
		}

		if (_externalLights.Count == 0)
			return;

		Vector3 eyePos = GetEyePosition();
		Vector3 eyeForward = GetEyeForward();
		Vector3 bodyCenter = GlobalPosition + Vector3.Up * 1.0f;

		bool foundLight = false;
		Vector3 bestInvestigatePos = Vector3.Zero;
		float bestScore = 0.0f;

		for (int i = _externalLights.Count - 1; i >= 0; i--)
		{
			Light3D light = _externalLights[i];
			if (!IsInstanceValid(light))
			{
				_externalLights.RemoveAt(i);
				continue;
			}

			// Skip turned-off, hidden, or dim ambient-fill lights
			if (!light.IsVisibleInTree() || light.LightEnergy < MinDetectableLightEnergy)
				continue;

			// Ignore the light's own parent physics body (e.g. Flashlight RigidBody3D) so it doesn't self-occlude rays
			CollisionObject3D lightOwnerBody = light.GetParent() as CollisionObject3D;
			Vector3 lightPos = light.GlobalPosition;
			float distToSource = eyePos.DistanceTo(lightPos);

			// Case A: A SpotLight3D (like the player's flashlight) is shining directly onto the NPC,
			// which the NPC notices even if the beam hits it from behind or the side.
			if (light is SpotLight3D spot)
			{
				if (IsSpotLightIlluminatingPoint(spot, bodyCenter, lightOwnerBody))
				{
					float score = 2.0f / Mathf.Max(1.0f, distToSource * 0.25f);
					if (score > bestScore)
					{
						bestScore = score;
						bestInvestigatePos = lightPos;
						foundLight = true;
					}
					continue;
				}
			}

			// Case B: The NPC directly sees the glowing light source inside its vision cone
			float effectiveRange = GetEffectiveLightRange(light);
			if (distToSource <= Mathf.Min(LightDetectionRange, effectiveRange) &&
				CanSeePoint(eyePos, eyeForward, lightPos, LightDetectionRange, VisionHalfAngleDeg + 8.0f, allowClosePeripheral: true, extraExclude: lightOwnerBody))
			{
				float score = 1.5f / Mathf.Max(1.0f, distToSource * 0.25f);
				if (score > bestScore)
				{
					bestScore = score;
					bestInvestigatePos = lightPos;
					foundLight = true;
				}
				continue;
			}

			// Case C: The NPC sees a flashlight beam's bright splash on a corridor wall or floor around a corner
			if (light is SpotLight3D spotBeam && TryGetSpotBeamHit(spotBeam, lightOwnerBody, out Vector3 beamSplashPos))
			{
				float distToSplash = eyePos.DistanceTo(beamSplashPos);
				if (distToSplash <= LightDetectionRange &&
					CanSeePoint(eyePos, eyeForward, beamSplashPos, LightDetectionRange, VisionHalfAngleDeg + 6.0f, allowClosePeripheral: false))
				{
					float score = 1.0f / Mathf.Max(1.0f, distToSplash * 0.25f);
					if (score > bestScore)
					{
						bestScore = score;
						// Walk toward the lit patch so the NPC rounds the corner to see what's shining the light
						bestInvestigatePos = beamSplashPos;
						foundLight = true;
					}
				}
			}
		}

		if (!foundLight)
			return;

		// Avoid recalculating paths every 0.12s if we're already heading to roughly the same lit spot
		bool alreadyInvestigating = CurrentState == NpcState.InvestigatingMove;
		if (alreadyInvestigating && _retargetTimer > 0.0f &&
			_currentInvestigatePos.DistanceTo(bestInvestigatePos) < LightRetargetMoveThreshold)
		{
			return;
		}

		if (DebugPrintSenses)
		{
			GD.Print($"[NoiseInvestigator] Noticed external light at {bestInvestigatePos}.");
		}

		_retargetTimer = RetargetCooldown;
		StartInvestigating(bestInvestigatePos, AlertSpeed);
	}

	private bool IsSpotLightIlluminatingPoint(SpotLight3D spot, Vector3 point, CollisionObject3D lightOwnerBody = null)
	{
		Vector3 lightPos = spot.GlobalPosition;
		Vector3 toPoint = point - lightPos;
		float dist = toPoint.Length();
		if (dist < 0.05f || dist > spot.SpotRange)
			return false;

		Vector3 spotForward = -spot.GlobalTransform.Basis.Z.Normalized();
		float angleDeg = Mathf.RadToDeg(spotForward.AngleTo(toPoint / dist));
		if (angleDeg > spot.SpotAngle)
			return false;

		// Make sure a stone wall isn't blocking the beam from actually reaching the NPC
		return HasClearWorldRay(lightPos, point, lightOwnerBody);
	}

	private bool TryGetSpotBeamHit(SpotLight3D spot, CollisionObject3D lightOwnerBody, out Vector3 splashPoint)
	{
		splashPoint = Vector3.Zero;
		var spaceState = GetWorld3D()?.DirectSpaceState;
		if (spaceState == null)
			return false;

		Vector3 origin = spot.GlobalPosition;
		Vector3 forward = -spot.GlobalTransform.Basis.Z.Normalized();
		Vector3 end = origin + forward * spot.SpotRange;

		var exclude = new Godot.Collections.Array<Rid> { GetRid() };
		if (lightOwnerBody != null)
			exclude.Add(lightOwnerBody.GetRid());

		var query = PhysicsRayQueryParameters3D.Create(origin, end, 1);
		query.CollideWithAreas = false;
		query.Exclude = exclude;

		var result = spaceState.IntersectRay(query);
		if (result.Count == 0)
			return false;

		Vector3 hitPos = (Vector3)result["position"];
		Vector3 hitNormal = (Vector3)result["normal"];
		// Pull slightly off the stone surface so the visibility ray doesn't self-intersect the wall
		splashPoint = hitPos + hitNormal * 0.18f;
		return true;
	}

	private bool CanSeePoint(
		Vector3 eyePos,
		Vector3 eyeForward,
		Vector3 targetPoint,
		float maxRange,
		float halfFovDeg,
		bool allowClosePeripheral,
		Node3D targetBody = null,
		CollisionObject3D extraExclude = null)
	{
		Vector3 toTarget = targetPoint - eyePos;
		float dist = toTarget.Length();
		if (dist > maxRange)
			return false;

		if (dist > 0.05f)
		{
			bool inPeripheral = allowClosePeripheral && dist <= CloseAwarenessRange;
			if (!inPeripheral)
			{
				float angleDeg = Mathf.RadToDeg(eyeForward.AngleTo(toTarget / dist));
				if (angleDeg > halfFovDeg)
					return false;
			}
		}

		return HasClearSightRay(eyePos, targetPoint, targetBody, extraExclude);
	}

	// Checks if any solid world geometry blocks the ray between from and to.
	// When targetBody is provided (the player), hitting targetBody itself counts as a clear hit.
	private bool HasClearSightRay(Vector3 from, Vector3 to, Node3D targetBody = null, CollisionObject3D extraExclude = null)
	{
		var spaceState = GetWorld3D()?.DirectSpaceState;
		if (spaceState == null)
			return false;

		var exclude = new Godot.Collections.Array<Rid> { GetRid() };
		if (extraExclude != null)
			exclude.Add(extraExclude.GetRid());

		uint mask = targetBody != null ? (uint)(1 | 2) : 1u;
		var query = PhysicsRayQueryParameters3D.Create(from, to, mask);
		query.CollideWithAreas = false;
		query.Exclude = exclude;

		var result = spaceState.IntersectRay(query);
		if (result.Count == 0)
			return true;

		if (targetBody != null && result.TryGetValue("collider", out Variant colliderVar))
		{
			Node hitNode = colliderVar.AsGodotObject() as Node;
			if (hitNode == targetBody || (hitNode != null && targetBody.IsAncestorOf(hitNode)))
				return true;
		}

		return false;
	}

	private bool HasClearWorldRay(Vector3 from, Vector3 to, CollisionObject3D extraExclude = null)
	{
		var spaceState = GetWorld3D()?.DirectSpaceState;
		if (spaceState == null)
			return false;

		var exclude = new Godot.Collections.Array<Rid> { GetRid() };
		if (extraExclude != null)
			exclude.Add(extraExclude.GetRid());

		var query = PhysicsRayQueryParameters3D.Create(from, to, 1);
		query.CollideWithAreas = false;
		query.Exclude = exclude;
		return spaceState.IntersectRay(query).Count == 0;
	}

	private float GetEffectiveLightRange(Light3D light)
	{
		if (light is SpotLight3D spot)
			return Mathf.Max(spot.SpotRange, LightDetectionRange);
		if (light is OmniLight3D omni)
			return Mathf.Max(omni.OmniRange * 2.0f, 6.0f);
		return LightDetectionRange;
	}

	private void RefreshExternalLights()
	{
		_externalLights.Clear();
		Node root = GetTree()?.CurrentScene;
		if (root == null)
			return;

		CollectExternalLights(root);
	}

	private void CollectExternalLights(Node node)
	{
		// Skip everything inside this NPC's own subtree so it never investigates its own SearchLight
		if (node == this)
			return;

		if (node is SpotLight3D || node is OmniLight3D)
		{
			_externalLights.Add((Light3D)node);
		}

		int childCount = node.GetChildCount();
		for (int i = 0; i < childCount; i++)
		{
			CollectExternalLights(node.GetChild(i));
		}
	}

	private void EnsurePlayerReference()
	{
		if (_player != null && IsInstanceValid(_player))
			return;

		Node root = GetTree()?.CurrentScene;
		if (root == null)
			return;

		_player = FindPlayerRecursive(root);
	}

	private static Player3d FindPlayerRecursive(Node node)
	{
		if (node is Player3d p)
			return p;

		int childCount = node.GetChildCount();
		for (int i = 0; i < childCount; i++)
		{
			Player3d found = FindPlayerRecursive(node.GetChild(i));
			if (found != null)
				return found;
		}
		return null;
	}

	private Vector3 GetEyePosition()
	{
		return _head != null ? _head.GlobalPosition : GlobalPosition + Vector3.Up * 1.56f;
	}

	private Vector3 GetEyeForward()
	{
		return _head != null
			? -_head.GlobalTransform.Basis.Z.Normalized()
			: -GlobalTransform.Basis.Z.Normalized();
	}

	private void StartInvestigating(Vector3 worldPos, float speed)
	{
		_activeMoveSpeed = speed;
		_currentInvestigatePos = worldPos;
		SetPathTo(worldPos);
		CurrentState = NpcState.InvestigatingMove;
	}

	private void SetPathTo(Vector3 targetWorldPos)
	{
		_path.Clear();
		_pathIndex = 0;

		if (_generator != null)
		{
			List<Vector3> corridorPath = _generator.FindCorridorPath(GlobalPosition, targetWorldPos);
			if (corridorPath.Count > 0)
			{
				_path.AddRange(corridorPath);
				return;
			}
		}

		// Fallback if no generator reference was supplied
		_path.Add(targetWorldPos);
	}

	private void FollowPath(float dt, ref Vector3 vel, Action onArrived)
	{
		if (_pathIndex >= _path.Count)
		{
			vel.X = 0.0f;
			vel.Z = 0.0f;
			onArrived?.Invoke();
			return;
		}

		Vector3 target = _path[_pathIndex];
		Vector3 toTarget = target - GlobalPosition;
		toTarget.Y = 0.0f;

		if (toTarget.Length() <= WaypointReachRadius)
		{
			_pathIndex++;
			if (_pathIndex >= _path.Count)
			{
				vel.X = 0.0f;
				vel.Z = 0.0f;
				onArrived?.Invoke();
				return;
			}

			target = _path[_pathIndex];
			toTarget = target - GlobalPosition;
			toTarget.Y = 0.0f;
		}

		if (toTarget.LengthSquared() > 0.0001f)
		{
			Vector3 dir = toTarget.Normalized();
			vel.X = Mathf.Lerp(vel.X, dir.X * _activeMoveSpeed, 10.0f * dt);
			vel.Z = Mathf.Lerp(vel.Z, dir.Z * _activeMoveSpeed, 10.0f * dt);

			// Rotate smoothly to face the corridor direction (-Z forward)
			float targetYaw = Mathf.Atan2(-dir.X, -dir.Z);
			Rotation = new Vector3(0.0f, Mathf.LerpAngle(Rotation.Y, targetYaw, TurnSpeed * dt), 0.0f);
		}
	}

	private void SweepHead(float dt, float speed, float maxAngleDeg)
	{
		if (_head == null)
			return;

		float targetYaw = Mathf.Sin(_lookClock * speed) * Mathf.DegToRad(maxAngleDeg);
		Vector3 rot = _head.Rotation;
		rot.Y = Mathf.Lerp(rot.Y, targetYaw, 4.5f * dt);
		_head.Rotation = rot;
	}

	private void CenterHead(float dt)
	{
		if (_head == null)
			return;

		Vector3 rot = _head.Rotation;
		rot.Y = Mathf.Lerp(rot.Y, 0.0f, 6.0f * dt);
		_head.Rotation = rot;
	}

	// Checks whether the player can see either the NPC's searchlight or its beam hitting a nearby wall,
	// so volumetric fog froxels don't bleed a faint glow through solid catacomb walls when fully occluded.
	private void UpdateSearchLightVisibilityToPlayer()
	{
		if (_searchLight == null || _player == null || !IsInstanceValid(_player))
		{
			_isSearchLightVisibleToPlayer = false;
			return;
		}

		Node3D playerCam = _player.GetNodeOrNull<Node3D>("Head/Camera3D");
		Vector3 camPos = playerCam != null ? playerCam.GlobalPosition : _player.GlobalPosition + Vector3.Up * 0.55f;
		Vector3 lightPos = _searchLight.GlobalPosition;

		if (camPos.DistanceTo(lightPos) > _searchLight.SpotRange + 10.0f)
		{
			_isSearchLightVisibleToPlayer = false;
			return;
		}

		if (HasClearWorldRay(camPos, lightPos, _player))
		{
			_isSearchLightVisibleToPlayer = true;
			return;
		}

		// Still allow the volumetric cone if the beam itself is sweeping into a corridor the player can see
		if (TryGetSpotBeamHit(_searchLight, null, out Vector3 beamSplash) &&
			HasClearWorldRay(camPos, beamSplash, _player))
		{
			_isSearchLightVisibleToPlayer = true;
			return;
		}

		_isSearchLightVisibleToPlayer = false;
	}

	// Shifts the NPC's searchlight to red-orange while chasing and fades volumetric fog energy to 0 behind walls
	private void UpdateSearchLight(float dt)
	{
		if (_searchLight == null)
			return;

		Color targetColor = CurrentState == NpcState.Chasing ? SearchLightAlertColor : SearchLightIdleColor;
		_searchLight.LightColor = _searchLight.LightColor.Lerp(targetColor, 6.0f * dt);

		float targetFogEnergy = _isSearchLightVisibleToPlayer ? SearchLightVisibleFogEnergy : 0.0f;
		_searchLight.LightVolumetricFogEnergy = Mathf.Lerp(_searchLight.LightVolumetricFogEnergy, targetFogEnergy, 10.0f * dt);
	}

	// Emits heavier, lower-pitched footsteps through AcousticSystem so the player can hear
	// the NPC approaching around corners or muffled behind stone walls
	private void UpdateFootsteps(float dt)
	{
		if (!IsOnFloor() || FootstepSound == null)
			return;

		float horizSpeed = new Vector2(Velocity.X, Velocity.Z).Length();
		if (horizSpeed < 0.3f)
			return;

		_stepDistanceAccum += horizSpeed * dt;
		if (_stepDistanceAccum < StrideDistance)
			return;

		_stepDistanceAccum = 0.0f;
		bool urgent = _activeMoveSpeed >= AlertSpeed - 0.1f;

		AcousticSystem.Instance?.EmitSound(
			GlobalPosition,
			urgent ? 0.85f : 0.55f,
			urgent ? 20.0f : 15.0f,
			AcousticSoundType.Footstep,
			this,
			FootstepSound,
			0.74f,
			0.86f,
			urgent ? -1.5f : -3.5f
		);
	}
}
