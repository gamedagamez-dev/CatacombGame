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
		SearchingMove,
		InvestigatingLook,
		Chasing,
		Fleeing,
		Hiding,
		Returning
	}

	public enum NpcArchetype
	{
		Stalker,
		Scavenger,
		Timid,
		Hunter
	}

	// Current background routine affecting baseline alertness (e.g. patrolling vs. scavenging)
	public enum NpcActivity
	{
		Idle,
		Patrolling,
		SearchingForSupplies,
		Resting,
		Hunting
	}

	public enum NpcStance
	{
		Standing,
		Crouching,
		Prone
	}

	private sealed class LightMemory
	{
		public Vector3 LastPos;
		public bool WasLit;
		public float IgnoredUntil;
		public float AttentionStartTime = -1.0f;
	}

	[ExportGroup("Awareness & Needs")]
	[Export(PropertyHint.Range, "0.4,2.0,0.05")] public float BaseAwareness = 1.0f; // Per-NPC trait (e.g. Cop ~1.4, Cataphile ~0.75)
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float Hunger = 0.0f;        // 0 = fed, 1 = starving (lowers awareness)
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float Thirst = 0.0f;        // 0 = hydrated, 1 = dehydrated (lowers awareness)
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float Fatigue = 0.25f;      // 0 = well-rested bonus, 1 = exhausted penalty
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float Injury = 0.0f;        // 0 = unharmed, 1 = hurt (adrenaline raises awareness)
	[Export] public float MinAwareness = 0.35f;
	[Export] public float MaxAwareness = 1.85f;

	[ExportGroup("Alertness")]
	[Export] public NpcActivity CurrentActivity = NpcActivity.Idle;
	[Export] public float MinAlertness = 0.50f;
	[Export] public float MaxAlertness = 1.65f;
	[Export] public float AlertnessDecayRate = 0.025f;      // Drift rate back toward activity baseline
	[Export] public float AlertnessHoldDuration = 12.0f;    // Seconds alertness stays elevated after a disturbance
	[Export] public float AlertnessGainOnSound = 0.22f;
	[Export] public float AlertnessGainOnLight = 0.26f;
	[Export] public float AlertnessGainOnSightGlimpse = 0.20f;
	[Export] public float AlertnessGainOnSearchComplete = 0.10f;

	[ExportGroup("Hearing & Reaction")]
	[Export] public float HearingThreshold = 0.10f;       // Minimum perceived loudness needed to grab attention
	[Export] public float UrgentLoudnessThreshold = 0.48f; // Loud noises (tin cans, sprinting) make it move faster
	[Export] public float InvestigateLookDuration = 4.5f;
	[Export] public float RetargetCooldown = 0.55f;
	[Export] public bool DebugPrintSenses = false;

	[ExportGroup("Vision & Stealth Detection")]
	[Export] public float VisionRange = 13.5f;              // Full sight distance when player is well-lit
	[Export] public bool HasDarkVision = false;             // Only Cultists (or explicitly flagged NPCs) can see in pitch black
	[Export] public float DarkVisionRange = 4.2f;           // Reduced sight distance in pitch darkness when HasDarkVision is enabled
	[Export] public float VisionHalfAngleDeg = 48.0f;
	[Export] public float CloseAwarenessRange = 1.25f;      // Tight peripheral range so the player can't brush right past in the dark
	[Export] public float AmbientVisibilityFloor = 0.10f;   // Baseline light level in pitch black for darkvision-capable NPCs
	[Export] public float DetectionGainRate = 1.65f;        // Speed at which detection fills (1.0 = full chase)
	[Export] public float DetectionDecayRate = 0.45f;       // Speed at which suspicion fades when hidden
	[Export] public float SuspicionInvestigateThreshold = 0.40f;
	[Export] public float CrouchVisibilityMultiplier = 0.62f;
	[Export] public float ProneVisibilityMultiplier = 0.34f;
	[Export] public float StillVisibilityMultiplier = 0.55f;
	[Export] public float SprintVisibilityMultiplier = 1.75f;
	[Export] public float LosMemorySeconds = 1.15f;         // Brief grace period before switching from chase to search
	[Export] public float SenseCheckInterval = 0.12f;

	[ExportGroup("Light Detection")]
	[Export] public float LightDetectionRange = 18.0f;
	[Export] public float MinDetectableLightEnergy = 0.15f; // Ignores tiny ambient fill lights
	[Export] public float LightRetargetMoveThreshold = 1.15f;
	[Export] public float LightInterestDuration = 10.0f;    // Loses interest in a stationary light after this long
	[Export] public float LightIgnoreCooldown = 35.0f;      // Ignores a checked stationary light unless it moves or toggles
	[Export] public float LightMoveResetDistance = 1.25f;   // Picking up or tossing a light resets interest immediately

	[ExportGroup("Local Area Search")]
	[Export] public int SearchSpotCount = 3;
	[Export] public int SearchRadiusSteps = 2;
	[Export] public float SearchSpotPauseDuration = 2.1f;
	[Export] public float PostLosSearchPriorityDuration = 8.0f; // Commits to player's escape direction over sounds/lights

	[ExportGroup("Movement")]
	[Export] public float WalkSpeed = 3.6f;
	[Export] public float AlertSpeed = 4.6f;
	[Export] public float ChaseSpeed = 5.8f;
	[Export] public float StopDistanceFromPlayer = 1.35f;
	[Export] public float TurnSpeed = 6.5f;
	[Export] public float WaypointReachRadius = 0.22f;      // Tight radius at intermediate turn waypoints so corners aren't cut
	[Export] public float FinalWaypointReachRadius = 0.55f; // Generous radius at final sound/light spots near walls
	[Export] public float Gravity = 18.0f;

	[ExportGroup("Stances (Crouch & Prone)")]
	[Export] public float StandingHeight = 1.85f;
	[Export] public float StandingRadius = 0.26f;
	[Export] public float StandingHeadY = 1.56f;
	[Export] public float StandingHandY = 1.18f;
	[Export] public float CrouchHeight = 1.10f;
	[Export] public float CrouchHeadY = 0.90f;
	[Export] public float CrouchHandY = 0.68f;
	[Export] public float CrouchSpeed = 1.45f;
	[Export] public float ProneHeight = 0.62f;
	[Export] public float ProneRadius = 0.22f;
	[Export] public float ProneHeadY = 0.42f;
	[Export] public float ProneHandY = 0.36f;
	[Export] public float ProneSpeed = 0.72f;
	[Export] public float StanceLerpSpeed = 7.5f;

	[ExportGroup("Carried Lantern")]
	[Export] public PackedScene CarriedLanternScene;
	[Export] public float LanternHandleStiffness = 115.0f;
	[Export] public float LanternHandleDamping = 14.0f;
	[Export] public float LanternMaxSnapDistance = 1.25f;

	[ExportGroup("Health, Combat & Fear")]
	[Export] public NpcArchetype EnemyType = NpcArchetype.Stalker;
	[Export] public float MaxHealth = 100.0f;
	[Export] public float MeleeDamage = 24.0f;
	[Export] public float MeleeAttackRange = 1.65f;
	[Export] public float MeleeAttackCooldown = 1.15f;
	[Export] public float FleeSpeed = 5.8f;
	[Export(PropertyHint.Range, "0.0,1.0,0.02")] public float FearHideThreshold = 0.40f;
	[Export(PropertyHint.Range, "0.0,1.0,0.02")] public float FearFleeThreshold = 0.55f;
	[Export(PropertyHint.Range, "0.0,1.0,0.02")] public float FearAvoidInvestigateThreshold = 0.72f;
	[Export] public float FearCalmDuration = 6.5f;
	[Export] public float HideCalmDuration = 10.5f;
	[Export] public float HidePanicDistance = 3.2f;
	[Export] public float NpcThreatDetectRange = 9.0f;
	[Export] public float FearTraumaDecayRate = 0.045f;
	[Export] public float DesperationDetectRange = 3.2f;
	[Export] public float DesperationCornerWallDist = 1.15f;
	[Export] public float DesperationDuration = 3.2f;
	[Export] public float DesperationCooldownScale = 0.78f;

	[ExportGroup("Faction")]
	[Export] public NpcFaction Faction = NpcFaction.None;
	public int SquadId { get; set; } = -1;
	public bool PreferLightsOff { get; protected set; }
	public bool PreferAmbushApproach { get; protected set; }
	public float AmbushTriggerDistance { get; protected set; } = 3.2f;
	public bool CanSeeInPitchBlack => HasDarkVision || Faction == NpcFaction.Cultist;

	[ExportGroup("Footstep Acoustics")]
	[Export] public AudioStream FootstepSound;
	[Export] public float StrideDistance = 1.45f;

	[ExportGroup("AI LOD & Distant Simulation")]
	[Export] public bool EnableDistantSimulation = true;
	[Export] public int SimplifiedAiChunkDistance = 5;           // Over this many chunks away, reduce to simplified position/behavior simulation
	[Export] public float SimplifiedAiTickInterval = 0.75f;      // Coarse simulation step while distant (seconds)
	[Export] public float DistantInteractionRadius = 4.5f;       // Proximity radius for simplified distant NPC-to-NPC encounters

	public NpcState CurrentState { get; protected set; } = NpcState.Idle;
	public NpcStance CurrentStance { get; protected set; } = NpcStance.Standing;
	public bool HasLineOfSightToPlayer { get; protected set; }
	public float CurrentHealth { get; protected set; }
	public float HealthNormalized => MaxHealth > 0.0f ? Mathf.Clamp(CurrentHealth / MaxHealth, 0.0f, 1.0f) : 0.0f;
	public bool IsDead { get; protected set; }
	public bool IsSimplifiedSimulation { get; private set; }
	public float Fear { get; protected set; }
	public bool IsSqueamishOrAfraid => EnemyType == NpcArchetype.Timid || Fear >= FearHideThreshold || NpcFactionCoordinator.IsAvoidantFaction(Faction);
	public bool IsHiding => CurrentState == NpcState.Hiding;
	public bool IsAmbushStalking => PreferAmbushApproach && !_ambushSprung && (CurrentState == NpcState.Chasing || CurrentState == NpcState.InvestigatingMove || CurrentState == NpcState.SearchingMove);
	public bool ShouldFleeFromThreats => Fear >= FearFleeThreshold;
	public bool ShouldAvoidInvestigating => Fear >= FearAvoidInvestigateThreshold;
	public bool IsDesperate => _desperationTimer > 0.0f;
	public float DetectionLevel => _detectionLevel;
	public float Awareness => ComputeEffectiveAwareness();
	public float Alertness => _alertness;
	public float CombinedSenseMultiplier => Mathf.Clamp(Awareness * _alertness, 0.35f, 2.5f);

	protected static readonly Color LanternIdleColor = new(1.0f, 0.72f, 0.36f);
	protected static readonly Color LanternAlertColor = new(1.0f, 0.38f, 0.20f);

	protected CatacombGenerator _generator;
	protected Node3D _head;
	protected Node3D _lanternHandAnchor;
	protected Vector3 _lanternAnchorBaseLocalPos;
	private CollisionShape3D _collisionShape;
	private CapsuleShape3D _capsuleShape;
	private MeshInstance3D _torsoMesh;
	private Vector3 _torsoBasePos = new(0.0f, 0.72f, 0.0f);
	private Vector3 _headBaseLocalPos = new(0.0f, 1.56f, 0.0f);
	private Vector3 _handStandingLocalPos = new(0.34f, 1.18f, -0.34f);
	protected float _currentCapsuleHeight = 1.85f;
	protected OilLantern _carriedLantern;
	protected OmniLight3D _lanternLight;
	protected Player3d _player;
	protected Vector3 _homePosition;

	protected readonly List<Vector3> _path = new();
	private readonly List<Light3D> _externalLights = new();
	private readonly Queue<Vector3> _searchPoints = new();
	private readonly Dictionary<ulong, LightMemory> _lightMemories = new();
	protected int _pathIndex;
	protected float _activeMoveSpeed;
	protected float _elapsedTime;
	protected float _lookTimer;
	protected float _lookClock;
	private float _retargetTimer;
	private float _senseTimer;
	private float _lightScanTimer;
	private float _losMemoryTimer;
	private float _currentTargetLoudness;
	private Vector3 _lastKnownPlayerPos;
	private Vector3 _lastKnownPlayerMoveDir;
	private bool _isPostLosSearch;
	private float _postLosPriorityTimer;
	private Vector3 _currentInvestigatePos;
	private ulong _investigatingLightId;
	private float _stepDistanceAccum;
	protected bool _isLanternVisibleToPlayer;
	protected float _lanternBobPhase;
	private float _chaseRepathTimer;
	private float _stuckTimer;
	private int _stuckRecoveryAttempts;
	private Vector3 _lastProgressPos;
	protected Vector3 _activePathGoal;
	protected float _detectionLevel;
	protected float _alertness = 1.0f;
	private float _alertnessHoldTimer;
	private float _meleeCooldownTimer;
	private float _attackAnimTimer;
	private bool _attackStrikeApplied;
	private Node3D _pendingAttackTarget;
	private PhysicsHand _rightHand;
	private PhysicsHand _leftHand;
	private float _fearTrauma;
	private float _fleeCalmTimer;
	private float _fleeRepathTimer;
	private Node3D _fleeThreat;
	private Vector3 _lastThreatPos;
	private float _desperationTimer;
	private float _corneredAccum;
	private Vector3 _hideSpot;
	private bool _hideArrived;
	private float _hideCalmTimer;
	private Node3D _hideThreat;
	private Vector3 _lastHideThreatPos;
	private float _hideRelocateCooldown;
	protected Node3D _combatTarget;
	protected bool _ambushSprung;
	private float _lastSquadBroadcastTime = -99.0f;
	private float _lodCheckTimer;
	private float _simplifiedTickAccum;
	private float _simplifiedInteractionCooldown;
	private float _simplifiedRetreatTimer;
	private uint _savedCollisionLayer;
	private uint _savedCollisionMask;
	private bool _hasSavedCollision;
	private uint _savedLanternLayer;
	private uint _savedLanternMask;
	private bool _hasSavedLanternCollision;
	private readonly RandomNumberGenerator _simRng = new();

	public void Initialize(CatacombGenerator generator, Vector3 homePosition)
	{
		_generator = generator;
		_homePosition = homePosition;
	}

	public void SetNeeds(float hunger, float thirst, float fatigue, float injury)
	{
		Hunger = Mathf.Clamp(hunger, 0.0f, 1.0f);
		Thirst = Mathf.Clamp(thirst, 0.0f, 1.0f);
		Fatigue = Mathf.Clamp(fatigue, 0.0f, 1.0f);
		Injury = Mathf.Clamp(injury, 0.0f, 1.0f);
	}

	public void SetActivity(NpcActivity activity)
	{
		CurrentActivity = activity;
	}

	public void AddAlertness(float delta, bool resetHold = true)
	{
		_alertness = Mathf.Clamp(_alertness + delta, MinAlertness, MaxAlertness);
		if (resetHold && delta > 0.0f)
		{
			_alertnessHoldTimer = Mathf.Max(_alertnessHoldTimer, AlertnessHoldDuration);
		}
	}

	public override void _Ready()
	{
		_head = GetNodeOrNull<Node3D>("Head");
		if (_head != null)
			_headBaseLocalPos = _head.Position;

		_torsoMesh = GetNodeOrNull<MeshInstance3D>("TorsoMesh");
		if (_torsoMesh != null)
			_torsoBasePos = _torsoMesh.Position;

		_collisionShape = GetNodeOrNull<CollisionShape3D>("CollisionShape3D");
		if (_collisionShape?.Shape is CapsuleShape3D sharedCapsule)
		{
			// Duplicate per instance so crouching/going prone never mutates other NPCs
			_capsuleShape = (CapsuleShape3D)sharedCapsule.Duplicate();
			_collisionShape.Shape = _capsuleShape;
			_currentCapsuleHeight = _capsuleShape.Height;
		}

		_lanternHandAnchor = GetNodeOrNull<Node3D>("LanternHandAnchor");
		if (_lanternHandAnchor != null)
		{
			_handStandingLocalPos = _lanternHandAnchor.Position;
			_lanternAnchorBaseLocalPos = _lanternHandAnchor.Position;
		}

		_homePosition = _homePosition == Vector3.Zero ? GlobalPosition : _homePosition;
		CurrentHealth = MaxHealth;
		Fear = ComputeFear();
		_activeMoveSpeed = WalkSpeed;
		_lastProgressPos = GlobalPosition;
		_alertness = Mathf.Clamp(GetActivityBaseAlertness(), MinAlertness, MaxAlertness);

		if (FootstepSound == null && ResourceLoader.Exists("res://Assets/SoundAssets/Footstep.ogg"))
		{
			FootstepSound = ResourceLoader.Load<AudioStream>("res://Assets/SoundAssets/Footstep.ogg");
		}

		_simRng.Randomize();
		_lodCheckTimer = _simRng.RandfRange(0.05f, 0.45f);
		_simplifiedTickAccum = _simRng.RandfRange(0.0f, SimplifiedAiTickInterval);

		SpawnCarriedLantern();
		BuildHandSpheres();
		ApplyFactionVisuals();

		NpcFactionCoordinator.RegisterNpc(this);
		if (SquadId > 0)
		{
			NpcFactionCoordinator.RegisterMember(SquadId, this);
		}
		if (ShouldKeepLightOff())
		{
			SetCarriedLightEnabled(false);
		}

		if (AcousticSystem.Instance != null)
		{
			AcousticSystem.Instance.SoundEmitted += OnSoundEmitted;
		}
	}

	public override void _ExitTree()
	{
		NpcFactionCoordinator.UnregisterNpc(this);
		if (SquadId > 0)
		{
			NpcFactionCoordinator.UnregisterMember(SquadId, this);
		}
		if (AcousticSystem.Instance != null)
		{
			AcousticSystem.Instance.SoundEmitted -= OnSoundEmitted;
		}
	}

	private void OnSoundEmitted(AcousticEvent soundEvent)
	{
		// Don't react to our own footsteps, friendly allies, active chases/fleeing, post-LOS search, or while in distant simplified AI
		if (IsDead || IsSimplifiedSimulation || soundEvent.Source == this || AcousticSystem.Instance == null || CurrentState == NpcState.Chasing || CurrentState == NpcState.Fleeing || IsInPostLosPriorityWindow())
			return;

		if (soundEvent.Source is NoiseInvestigator soundNpc && NpcFactionCoordinator.IsFriendly(this, soundNpc))
			return;

		bool squeamishOrAfraid = IsSqueamishOrAfraid;
		if (!squeamishOrAfraid && ShouldAvoidInvestigating)
			return;

		// Evaluate from ear height using the cheaper AI acoustic profile (fewer bounce rays, no ceiling probes)
		Vector3 earPos = GlobalPosition + Vector3.Up * 1.45f;
		AcousticPerception perception = AcousticSystem.Instance.EvaluatePerception(soundEvent, earPos, GetRid(), isAiListener: true);

		float senseMult = CombinedSenseMultiplier;
		float effectiveThreshold = HearingThreshold / Mathf.Clamp(Mathf.Pow(senseMult, 0.65f), 0.50f, 1.85f);
		if (perception.PerceivedLoudness < effectiveThreshold)
			return;

		AddAlertness(AlertnessGainOnSound * Mathf.Clamp(perception.PerceivedLoudness * 1.5f, 0.5f, 1.5f));

		// Squeamish or afraid NPCs turn off their light and duck into a dark corner/crawlspace on hearing sounds
		if (squeamishOrAfraid)
		{
			Node3D soundSource = soundEvent.Source as Node3D;
			if (DebugPrintSenses)
			{
				GD.Print($"[{Name}] Heard {soundEvent.SoundType} while fearful (fear={Fear:F2}); hiding.");
			}
			bool forceRelocate = CurrentState == NpcState.Hiding && _hideArrived
				&& _hideRelocateCooldown <= 0.0f
				&& soundEvent.Position.DistanceTo(GlobalPosition) <= HidePanicDistance;
			StartHidingFrom(soundEvent.Position, soundSource, forceNewSpot: forceRelocate);
			return;
		}

		// If we're already heading to a sound, only switch targets if the cooldown is up or this one is louder
		bool alreadyChasing = CurrentState == NpcState.InvestigatingMove;
		if (alreadyChasing && _retargetTimer > 0.0f && perception.PerceivedLoudness <= _currentTargetLoudness * 1.1f)
			return;

		float effectiveUrgentThreshold = UrgentLoudnessThreshold / Mathf.Clamp(Mathf.Pow(senseMult, 0.35f), 0.70f, 1.40f);
		float effectiveRetargetCooldown = RetargetCooldown / Mathf.Clamp(senseMult, 0.55f, 1.85f);

		if (DebugPrintSenses)
		{
			GD.Print($"[NoiseInvestigator] Heard {soundEvent.SoundType} (perceived={perception.PerceivedLoudness:F2}, thresh={effectiveThreshold:F2}, aware={Awareness:F2}, alert={_alertness:F2})");
		}

		_currentTargetLoudness = perception.PerceivedLoudness;
		_retargetTimer = effectiveRetargetCooldown;
		_activeMoveSpeed = perception.PerceivedLoudness >= effectiveUrgentThreshold ? AlertSpeed : WalkSpeed;

		StartInvestigating(soundEvent.Position, _activeMoveSpeed);
	}

	public override void _PhysicsProcess(double delta)
	{
		if (IsDead)
			return;

		float dt = (float)delta;
		_elapsedTime += dt;
		_lookClock += dt;

		if (EnableDistantSimulation && _generator != null)
		{
			if (IsSimplifiedSimulation)
			{
				_simplifiedTickAccum += dt;
				if (_simplifiedTickAccum < SimplifiedAiTickInterval)
					return;

				float simDt = _simplifiedTickAccum;
				_simplifiedTickAccum = 0.0f;

				if (_generator.GetChunkDistanceFromPlayer(GlobalPosition) <= SimplifiedAiChunkDistance)
				{
					ExitSimplifiedSimulation();
				}
				else
				{
					StepSimplifiedSimulation(simDt);
					return;
				}
			}
			else
			{
				_lodCheckTimer -= dt;
				if (_lodCheckTimer <= 0.0f)
				{
					_lodCheckTimer = 0.40f;
					if (_generator.GetChunkDistanceFromPlayer(GlobalPosition) > SimplifiedAiChunkDistance)
					{
						EnterSimplifiedSimulation();
						return;
					}
				}
			}
		}

		if (_retargetTimer > 0.0f)
			_retargetTimer = Mathf.Max(0.0f, _retargetTimer - dt);

		if (_meleeCooldownTimer > 0.0f)
			_meleeCooldownTimer = Mathf.Max(0.0f, _meleeCooldownTimer - dt);

		if (_losMemoryTimer > 0.0f)
			_losMemoryTimer = Mathf.Max(0.0f, _losMemoryTimer - dt);

		if (_postLosPriorityTimer > 0.0f)
			_postLosPriorityTimer = Mathf.Max(0.0f, _postLosPriorityTimer - dt);

		UpdateFear(dt);
		UpdateAlertness(dt);

		// If fear rises above the investigation avoidance threshold, abort active investigations
		if (ShouldAvoidInvestigating && (CurrentState == NpcState.InvestigatingMove || CurrentState == NpcState.SearchingMove || CurrentState == NpcState.InvestigatingLook))
		{
			_searchPoints.Clear();
			_isPostLosSearch = false;
			_postLosPriorityTimer = 0.0f;
			OnSearchComplete();
		}

		// Periodically run vision and external-light checks rather than raycasting every physics tick
		_senseTimer -= dt;
		if (_senseTimer <= 0.0f)
		{
			_senseTimer = SenseCheckInterval;
			UpdateVisionAndLightSenses();
		}

		UpdateStance(dt);

		Vector3 vel = Velocity;
		if (!IsOnFloor())
			vel.Y -= Gravity * dt;
		else
			vel.Y = 0.0f;

		float sweepScale = Mathf.Clamp(Mathf.Sqrt(CombinedSenseMultiplier), 0.75f, 1.35f);

		switch (CurrentState)
		{
			case NpcState.Idle:
				HandleIdleState(dt, ref vel, sweepScale);
				break;

			case NpcState.Chasing:
				UpdateChaseMovement(dt, ref vel);
				break;

			case NpcState.Fleeing:
				UpdateFleeMovement(dt, ref vel);
				break;

			case NpcState.Hiding:
				UpdateHidingMovement(dt, ref vel);
				break;

			case NpcState.InvestigatingMove:
				FollowPath(dt, ref vel, onArrived: BeginLocalAreaSearch);
				CenterHead(dt);
				break;

			case NpcState.SearchingMove:
				FollowPath(dt, ref vel, onArrived: () =>
				{
					CurrentState = NpcState.InvestigatingLook;
					_lookTimer = GetEffectiveSearchPauseDuration();
				});
				// Gently sweep head while patrolling nearby corridors so it checks alcoves
				SweepHead(dt, speed: 1.15f * sweepScale, maxAngleDeg: Mathf.Clamp(28.0f * sweepScale, 20.0f, 44.0f));
				break;

			case NpcState.InvestigatingLook:
				vel.X = Mathf.Lerp(vel.X, 0.0f, 8.0f * dt);
				vel.Z = Mathf.Lerp(vel.Z, 0.0f, 8.0f * dt);
				SweepHead(dt, speed: 1.55f * sweepScale, maxAngleDeg: Mathf.Clamp(52.0f * sweepScale, 36.0f, 70.0f));

				_lookTimer -= dt;
				if (_lookTimer <= 0.0f)
				{
					if (_searchPoints.Count > 0)
					{
						Vector3 nextSpot = _searchPoints.Dequeue();
						_activeMoveSpeed = _isPostLosSearch ? AlertSpeed : WalkSpeed;
						SetPathTo(nextSpot);
						CurrentState = NpcState.SearchingMove;
					}
					else
					{
						_isPostLosSearch = false;
						_postLosPriorityTimer = 0.0f;
						OnSearchComplete();
					}
				}
				break;

			case NpcState.Returning:
				FollowPath(dt, ref vel, onArrived: OnReturnedHome);
				CenterHead(dt);
				break;
		}

		if (vel.Y > 0.0f && (CurrentStance != NpcStance.Standing || (_generator != null && _generator.IsCrawlspaceWorldPos(GlobalPosition))))
			vel.Y = 0.0f;

		Velocity = vel;
		MoveAndSlide();
		EnforceFloorBoundsSafety();

		UpdateCarriedLantern(dt);
		UpdateHandSpheresAndAttack(dt);

		UpdateStuckRecovery(dt);
		UpdateFootsteps(dt);
		OnAfterPhysicsTick(dt);
	}

	protected virtual void HandleIdleState(float dt, ref Vector3 vel, float sweepScale)
	{
		vel.X = Mathf.Lerp(vel.X, 0.0f, 8.0f * dt);
		vel.Z = Mathf.Lerp(vel.Z, 0.0f, 8.0f * dt);
		SweepHead(dt, speed: 0.7f * sweepScale, maxAngleDeg: Mathf.Clamp(34.0f * sweepScale, 24.0f, 54.0f));
	}

	protected virtual void OnSearchComplete()
	{
		_combatTarget = null;
		_ambushSprung = false;
		SetCarriedLightEnabled(!ShouldKeepLightOff());
		_activeMoveSpeed = WalkSpeed;
		SetPathTo(_homePosition);
		CurrentState = NpcState.Returning;
	}

	protected virtual void OnReturnedHome()
	{
		CurrentState = NpcState.Idle;
	}

	protected virtual void OnDisturbanceStarted() { }

	protected virtual void OnAfterPhysicsTick(float dt) { }

	protected virtual bool IsRoutineMoving() => false;

	protected virtual void OnRoutineStuck() { }

	private void UpdateVisionAndLightSenses()
	{
		EnsurePlayerReference();
		UpdateLanternVisibilityToPlayer();

		// Keep the cached external light list fresh for both player-illumination and light-spotting checks
		_lightScanTimer -= SenseCheckInterval;
		if (_lightScanTimer <= 0.0f)
		{
			RefreshExternalLights();
			_lightScanTimer = 1.5f;
		}

		// 1. Stealth-weighted vision check: darkness, body exposure, stance, movement, awareness, and alertness
		bool squeamishOrAfraid = IsSqueamishOrAfraid;
		float senseMult = CombinedSenseMultiplier;
		float visibilityScore = EvaluatePlayerVisibility(out float exposure, out float illumination);
		if (visibilityScore > 0.0f && _player != null)
		{
			UpdateLastKnownPlayerDirection(_player.GlobalPosition);
			_lastKnownPlayerPos = _player.GlobalPosition;
			_detectionLevel = Mathf.Min(1.0f, _detectionLevel + visibilityScore * DetectionGainRate * senseMult * SenseCheckInterval);

			bool sustainChase = CurrentState == NpcState.Chasing && visibilityScore >= 0.12f;
			if (_detectionLevel >= 1.0f || sustainChase)
			{
				_detectionLevel = 1.0f;
				HasLineOfSightToPlayer = true;
				_losMemoryTimer = LosMemorySeconds;
				_isPostLosSearch = false;
				_postLosPriorityTimer = 0.0f;
				_alertness = MaxAlertness;
				_alertnessHoldTimer = AlertnessHoldDuration;

				if (squeamishOrAfraid || ShouldFleeFromThreats || !NpcFactionCoordinator.IsHostileToPlayer(Faction))
				{
					float distToPlayer = GlobalPosition.DistanceTo(_player.GlobalPosition);
					BroadcastThreatWithCooldown(_player, _player.GlobalPosition);
					if (squeamishOrAfraid && distToPlayer > HidePanicDistance * 1.35f)
						StartHidingFrom(_player.GlobalPosition, _player);
					else
						StartFleeingFrom(_player);
					return;
				}

				if (CurrentState != NpcState.Chasing && DebugPrintSenses)
				{
					GD.Print($"[{Name}] Spotted player (faction={Faction}, exposure={exposure:F2}, light={illumination:F2}, vis={visibilityScore:F2}, aware={Awareness:F2}, alert={_alertness:F2}, fear={Fear:F2}).");
				}

				if (CurrentState != NpcState.Chasing || _combatTarget != _player)
				{
					_ambushSprung = !PreferAmbushApproach || GlobalPosition.DistanceTo(_player.GlobalPosition) <= AmbushTriggerDistance;
				}
				_combatTarget = _player;
				_searchPoints.Clear();
				_investigatingLightId = 0;
				CurrentState = NpcState.Chasing;
				_activeMoveSpeed = IsAmbushStalking ? WalkSpeed : ChaseSpeed;
				BroadcastThreatWithCooldown(_player, _player.GlobalPosition);
				OnDisturbanceStarted();
				return;
			}

			HasLineOfSightToPlayer = false;

			// Partial glimpse in the dark: hide/flee if squeamish/avoidant, otherwise investigate or ambush-stalk
			if (_detectionLevel >= SuspicionInvestigateThreshold && CurrentState != NpcState.Chasing && CurrentState != NpcState.Fleeing && _retargetTimer <= 0.0f && !IsInPostLosPriorityWindow())
			{
				if (squeamishOrAfraid || !NpcFactionCoordinator.IsHostileToPlayer(Faction))
				{
					BroadcastThreatWithCooldown(_player, _lastKnownPlayerPos);
					if (GlobalPosition.DistanceTo(_player.GlobalPosition) <= HidePanicDistance)
						StartFleeingFrom(_player);
					else
						StartHidingFrom(_lastKnownPlayerPos, _player);
					return;
				}
				if (ShouldFleeFromThreats)
				{
					StartFleeingFrom(_player);
					return;
				}
				if (!ShouldAvoidInvestigating)
				{
					AddAlertness(AlertnessGainOnSightGlimpse);
					if (DebugPrintSenses)
					{
						GD.Print($"[{Name}] Suspicious glimpse of player (detect={_detectionLevel:F2}, exposure={exposure:F2}, light={illumination:F2}, aware={Awareness:F2}, alert={_alertness:F2}).");
					}
					_retargetTimer = RetargetCooldown / Mathf.Clamp(senseMult, 0.55f, 1.85f);
					StartInvestigating(_lastKnownPlayerPos, WalkSpeed);
				}
			}
		}
		else
		{
			HasLineOfSightToPlayer = false;
			float effectiveDecay = DetectionDecayRate / Mathf.Sqrt(senseMult);
			_detectionLevel = Mathf.Max(0.0f, _detectionLevel - effectiveDecay * SenseCheckInterval);
		}

		// Check for other visible NPCs: avoidant/squeamish NPCs hide or flee; hostile factions (Cultist/Police) engage
		if (squeamishOrAfraid || ShouldFleeFromThreats)
		{
			NoiseInvestigator nearbyNpc = FindNearestVisibleNpcThreat();
			if (nearbyNpc != null)
			{
				BroadcastThreatWithCooldown(nearbyNpc, nearbyNpc.GlobalPosition);
				float npcDist = GlobalPosition.DistanceTo(nearbyNpc.GlobalPosition);
				if (squeamishOrAfraid && npcDist > HidePanicDistance)
					StartHidingFrom(nearbyNpc.GlobalPosition, nearbyNpc);
				else
					StartFleeingFrom(nearbyNpc);
				return;
			}
		}
		else if (Faction == NpcFaction.Cultist || Faction == NpcFaction.Police)
		{
			NoiseInvestigator hostileNpc = FindNearestVisibleHostileNpc();
			if (hostileNpc != null)
			{
				_lastKnownPlayerPos = hostileNpc.GlobalPosition;
				_losMemoryTimer = LosMemorySeconds;
				_alertness = MaxAlertness;
				_alertnessHoldTimer = AlertnessHoldDuration;
				if (CurrentState != NpcState.Chasing || _combatTarget != hostileNpc)
				{
					_ambushSprung = !PreferAmbushApproach || GlobalPosition.DistanceTo(hostileNpc.GlobalPosition) <= AmbushTriggerDistance;
				}
				_combatTarget = hostileNpc;
				_searchPoints.Clear();
				_investigatingLightId = 0;
				CurrentState = NpcState.Chasing;
				_activeMoveSpeed = IsAmbushStalking ? WalkSpeed : ChaseSpeed;
				BroadcastThreatWithCooldown(hostileNpc, hostileNpc.GlobalPosition);
				OnDisturbanceStarted();
				return;
			}
		}

		// If we were chasing and lost sight of the target, prioritize searching unless fear suppresses investigating
		if (CurrentState == NpcState.Chasing && _losMemoryTimer <= 0.0f)
		{
			if (ShouldAvoidInvestigating)
			{
				_detectionLevel = Mathf.Min(_detectionLevel, 0.35f);
				OnSearchComplete();
				return;
			}

			if (_lastKnownPlayerMoveDir.LengthSquared() < 0.01f)
			{
				Vector3 fallbackDir = _lastKnownPlayerPos - GlobalPosition;
				fallbackDir.Y = 0.0f;
				if (fallbackDir.LengthSquared() > 0.01f)
					_lastKnownPlayerMoveDir = fallbackDir.Normalized();
			}

			if (DebugPrintSenses)
			{
				GD.Print($"[{Name}] Lost sight of target; prioritizing search along dir {_lastKnownPlayerMoveDir}.");
			}

			_detectionLevel = Mathf.Min(_detectionLevel, 0.55f);
			StartInvestigating(_lastKnownPlayerPos, AlertSpeed, lightId: 0, isPostLosPursuit: true);
			return;
		}

		// 2. Scan for external lights (squeamish/afraid NPCs still notice lights so they can turn off theirs and hide)
		if (CurrentState != NpcState.Chasing && CurrentState != NpcState.Fleeing && (!ShouldAvoidInvestigating || squeamishOrAfraid) && !IsInPostLosPriorityWindow())
		{
			CheckExternalLights();
		}
	}

	private void UpdateChaseMovement(float dt, ref Vector3 vel)
	{
		Node3D activeTarget = (_combatTarget != null && IsInstanceValid(_combatTarget)) ? _combatTarget : _player;
		bool targetDead = activeTarget == null || !IsInstanceValid(activeTarget)
			|| (activeTarget is Player3d tp && tp.Health != null && tp.Health.IsDead)
			|| (activeTarget is NoiseInvestigator tn && tn.IsDead);
		if (targetDead)
		{
			HasLineOfSightToPlayer = false;
			_combatTarget = null;
			_detectionLevel = 0.0f;
			OnSearchComplete();
			return;
		}

		if (ShouldFleeFromThreats)
		{
			StartFleeingFrom(activeTarget);
			return;
		}

		bool hasLosToTarget = activeTarget == _player
			? HasLineOfSightToPlayer
			: HasClearSightRay(GetEyePosition(), activeTarget.GlobalPosition + Vector3.Up * 0.9f, activeTarget);
		if (hasLosToTarget)
		{
			_lastKnownPlayerPos = activeTarget.GlobalPosition;
			_losMemoryTimer = LosMemorySeconds;
		}

		Vector3 targetPos = hasLosToTarget ? activeTarget.GlobalPosition : _lastKnownPlayerPos;
		Vector3 toTarget = targetPos - GlobalPosition;
		toTarget.Y = 0.0f;
		float dist = toTarget.Length();

		// Cultist ambush logic: sneak up quietly with lights off until close enough to spring the attack
		if (PreferAmbushApproach && !_ambushSprung)
		{
			SetCarriedLightEnabled(false);
			if (dist <= AmbushTriggerDistance)
			{
				_ambushSprung = true;
			}
		}

		if (dist <= MeleeAttackRange && hasLosToTarget)
		{
			_ambushSprung = true;
			TryMeleeAttack(activeTarget);
		}

		if (dist <= StopDistanceFromPlayer)
		{
			vel.X = Mathf.Lerp(vel.X, 0.0f, 10.0f * dt);
			vel.Z = Mathf.Lerp(vel.Z, 0.0f, 10.0f * dt);
			if (dist > 0.05f)
			{
				Vector3 faceDir = toTarget / dist;
				float targetYaw = Mathf.Atan2(-faceDir.X, -faceDir.Z);
				Rotation = new Vector3(0.0f, Mathf.LerpAngle(Rotation.Y, targetYaw, TurnSpeed * 1.4f * dt), 0.0f);
			}
			CenterHead(dt);
			return;
		}

		float desiredSpeed = IsAmbushStalking ? WalkSpeed : ChaseSpeed;

		// If a corner blocks a body-width straight line (e.g. target ducked around a corner during memory grace),
		// follow corridor waypoints instead of ramming straight into the wall.
		if (HasClearBodyPathTo(targetPos))
		{
			Vector3 desiredDir = toTarget / dist;
			Vector3 steeredDir = ComputeSteeredMoveDir(desiredDir);
			float effectiveChaseSpeed = GetEffectiveMoveSpeed(desiredSpeed);
			vel.X = Mathf.Lerp(vel.X, steeredDir.X * effectiveChaseSpeed, 10.0f * dt);
			vel.Z = Mathf.Lerp(vel.Z, steeredDir.Z * effectiveChaseSpeed, 10.0f * dt);

			float targetYaw = Mathf.Atan2(-steeredDir.X, -steeredDir.Z);
			Rotation = new Vector3(0.0f, Mathf.LerpAngle(Rotation.Y, targetYaw, TurnSpeed * 1.4f * dt), 0.0f);
		}
		else
		{
			_chaseRepathTimer -= dt;
			if (_chaseRepathTimer <= 0.0f || _path.Count == 0 || _pathIndex >= _path.Count || _activePathGoal.DistanceTo(targetPos) > 1.1f)
			{
				_chaseRepathTimer = 0.35f;
				SetPathTo(targetPos);
			}
			_activeMoveSpeed = desiredSpeed;
			FollowPath(dt, ref vel, onArrived: null);
		}

		CenterHead(dt);
	}

	// Computes an overall visibility score (0 = unseen, 1+ = clearly visible) combining:
	// 1. How lit the player's position is (NPC searchlight + external lights vs. dark shadow)
	// 2. How much of the player's body is exposed (5-point head/torso/shoulders/legs sampling)
	// 3. Player stance (standing, crouching, prone)
	// 4. Player movement speed (holding still vs. sneaking vs. walking vs. sprinting)
	private float EvaluatePlayerVisibility(out float exposure, out float illumination)
	{
		exposure = 0.0f;
		bool hasDarkVision = CanSeeInPitchBlack;
		illumination = hasDarkVision ? AmbientVisibilityFloor : 0.0f;

		if (_player == null || !IsInstanceValid(_player) || _player.IsNoclip || (_player.Health != null && _player.Health.IsDead))
			return 0.0f;

		float rangeScale = Mathf.Clamp(Mathf.Pow(CombinedSenseMultiplier, 0.30f), 0.72f, 1.30f);
		float maxVisionRange = VisionRange * rangeScale;
		float scaledDarkRange = hasDarkVision ? DarkVisionRange * rangeScale : 0.0f;

		Vector3 eyePos = GetEyePosition();
		Vector3 eyeForward = GetEyeForward();
		float dist = eyePos.DistanceTo(_player.GlobalPosition);
		if (dist > maxVisionRange)
			return 0.0f;

		// Illumination governs how far into the darkness the NPC can actually make out a silhouette.
		// Without darkvision, enemies are completely blind in pitch black outside CloseAwarenessRange.
		illumination = ComputePlayerIllumination(_player.GlobalPosition + Vector3.Up * 0.25f);
		bool inCloseRange = dist <= CloseAwarenessRange;
		float effectiveRange = Mathf.Lerp(scaledDarkRange, maxVisionRange, illumination);
		if (!inCloseRange && (effectiveRange <= 0.01f || dist > effectiveRange))
			return 0.0f;

		float exposureRange = Mathf.Max(effectiveRange, CloseAwarenessRange);
		exposure = ComputePlayerExposure(eyePos, eyeForward, exposureRange);
		if (exposure <= 0.01f)
			return 0.0f;

		float visibility = 0.0f;
		if ((hasDarkVision || illumination > 0.001f) && dist <= effectiveRange && effectiveRange > 0.01f)
		{
			float distFactor = Mathf.Clamp(1.0f - (dist / Mathf.Max(effectiveRange, 0.5f)) * 0.72f, 0.22f, 1.0f);
			float lightFactor = Mathf.Lerp(hasDarkVision ? 0.32f : 0.0f, 1.35f, illumination);
			float stanceFactor = GetStanceVisibilityMultiplier();
			float moveFactor = GetMovementVisibilityMultiplier();
			visibility = exposure * lightFactor * stanceFactor * moveFactor * distFactor;
		}

		// Up-close proximity awareness so the player can't brush right past the enemy in pitch black
		if (inCloseRange)
		{
			float closeT = 1.0f - (dist / Mathf.Max(CloseAwarenessRange, 0.05f));
			visibility += exposure * (0.45f + closeT * 0.95f);
		}

		return visibility;
	}

	private float ComputePlayerExposure(Vector3 eyePos, Vector3 eyeForward, float maxRange)
	{
		Node3D playerCam = _player.GetNodeOrNull<Node3D>("Head/Camera3D");
		Vector3 bodyCenter = _player.GlobalPosition;
		float stanceHeight = _player.CurrentStance switch
		{
			Player3d.PlayerStance.Prone => _player.ProneHeight,
			Player3d.PlayerStance.Crouching => _player.CrouchHeight,
			_ => _player.StandingHeight
		};
		float halfH = stanceHeight * 0.5f;

		Vector3 toPlayer = bodyCenter - eyePos;
		toPlayer.Y = 0.0f;
		Vector3 right = toPlayer.LengthSquared() > 0.001f
			? toPlayer.Normalized().Cross(Vector3.Up).Normalized()
			: Vector3.Right;

		Vector3 headSample = playerCam != null ? playerCam.GlobalPosition : bodyCenter + Vector3.Up * (halfH * 0.72f);
		Vector3 chestSample = bodyCenter + Vector3.Up * (halfH * 0.18f);
		Vector3 leftShoulder = chestSample - right * 0.24f;
		Vector3 rightShoulder = chestSample + right * 0.24f;
		Vector3 lowerSample = bodyCenter - Vector3.Up * (halfH * 0.42f);

		float exposed = 0.0f;
		if (CanSeePoint(eyePos, eyeForward, headSample, maxRange, VisionHalfAngleDeg, allowClosePeripheral: true, targetBody: _player)) exposed += 0.28f;
		if (CanSeePoint(eyePos, eyeForward, chestSample, maxRange, VisionHalfAngleDeg, allowClosePeripheral: true, targetBody: _player)) exposed += 0.24f;
		if (CanSeePoint(eyePos, eyeForward, leftShoulder, maxRange, VisionHalfAngleDeg, allowClosePeripheral: true, targetBody: _player)) exposed += 0.16f;
		if (CanSeePoint(eyePos, eyeForward, rightShoulder, maxRange, VisionHalfAngleDeg, allowClosePeripheral: true, targetBody: _player)) exposed += 0.16f;
		if (CanSeePoint(eyePos, eyeForward, lowerSample, maxRange, VisionHalfAngleDeg, allowClosePeripheral: true, targetBody: _player)) exposed += 0.16f;

		return Mathf.Clamp(exposed, 0.0f, 1.0f);
	}

	protected virtual float ComputeOwnLightIllumination(Vector3 samplePos)
	{
		if (_lanternLight != null && IsInstanceValid(_lanternLight) && _lanternLight.IsVisibleInTree() && _lanternLight.LightEnergy > 0.05f)
		{
			float lanternDist = _lanternLight.GlobalPosition.DistanceTo(samplePos);
			if (lanternDist <= _lanternLight.OmniRange && HasClearWorldRay(_lanternLight.GlobalPosition, samplePos, _carriedLantern))
			{
				float falloff = 1.0f - (lanternDist / Mathf.Max(_lanternLight.OmniRange, 0.1f));
				return falloff * falloff * Mathf.Clamp(_lanternLight.LightEnergy * 0.72f, 0.1f, 1.0f);
			}
		}
		return 0.0f;
	}

	private float ComputePlayerIllumination(Vector3 samplePos)
	{
		float ambientFloor = CanSeeInPitchBlack ? AmbientVisibilityFloor : 0.0f;
		float lightLevel = ambientFloor;

		// 1. Check if the NPC's own carried light illuminates the player
		lightLevel += ComputeOwnLightIllumination(samplePos);

		// 2. Check all external lights (player's flashlight, dropped flashlights, ambient lamps)
		for (int i = 0; i < _externalLights.Count; i++)
		{
			Light3D light = _externalLights[i];
			if (!IsInstanceValid(light) || !light.IsVisibleInTree() || light.LightEnergy < MinDetectableLightEnergy)
				continue;

			CollisionObject3D lightOwnerBody = light.GetParent() as CollisionObject3D;
			float dist = light.GlobalPosition.DistanceTo(samplePos);

			if (light is SpotLight3D spot)
			{
				// If the player is actively carrying a lit flashlight (hand or chest), lens glare & bounce light expose them
				if (dist <= 0.95f)
				{
					lightLevel += 0.45f * Mathf.Clamp(spot.LightEnergy / 1.5f, 0.35f, 1.0f);
				}
				else
				{
					lightLevel += EvaluateSpotContribution(spot, samplePos, lightOwnerBody);
				}
			}
			else if (light is OmniLight3D omni && dist <= omni.OmniRange)
			{
				if (HasClearWorldRay(omni.GlobalPosition, samplePos, lightOwnerBody))
				{
					float falloff = 1.0f - (dist / Mathf.Max(omni.OmniRange, 0.1f));
					lightLevel += falloff * falloff * Mathf.Clamp(omni.LightEnergy * 0.7f, 0.1f, 1.0f);
				}
			}
		}

		return Mathf.Clamp(lightLevel, ambientFloor, 1.0f);
	}

	protected float EvaluateSpotContribution(SpotLight3D spot, Vector3 point, CollisionObject3D lightOwnerBody)
	{
		Vector3 lightPos = spot.GlobalPosition;
		Vector3 toPoint = point - lightPos;
		float dist = toPoint.Length();
		if (dist < 0.05f || dist > spot.SpotRange)
			return 0.0f;

		Vector3 spotForward = -spot.GlobalTransform.Basis.Z.Normalized();
		float angleDeg = Mathf.RadToDeg(spotForward.AngleTo(toPoint / dist));
		if (angleDeg > spot.SpotAngle)
			return 0.0f;

		if (!HasClearWorldRay(lightPos, point, lightOwnerBody))
			return 0.0f;

		float distFalloff = 1.0f - (dist / Mathf.Max(spot.SpotRange, 0.1f));
		float coneFalloff = 1.0f - (angleDeg / Mathf.Max(spot.SpotAngle, 1.0f));
		float energyScale = Mathf.Clamp(spot.LightEnergy / 1.5f, 0.25f, 1.25f);
		return distFalloff * Mathf.Sqrt(coneFalloff) * energyScale;
	}

	private float GetStanceVisibilityMultiplier()
	{
		return _player.CurrentStance switch
		{
			Player3d.PlayerStance.Prone => ProneVisibilityMultiplier,
			Player3d.PlayerStance.Crouching => CrouchVisibilityMultiplier,
			_ => 1.0f
		};
	}

	private float GetMovementVisibilityMultiplier()
	{
		if (_player.IsSprinting)
			return SprintVisibilityMultiplier;

		float horizSpeed = new Vector2(_player.LinearVelocity.X, _player.LinearVelocity.Z).Length();
		if (horizSpeed < 0.15f)
			return StillVisibilityMultiplier;

		float moveT = Mathf.Clamp((horizSpeed - 0.15f) / Mathf.Max(_player.WalkSpeed - 0.15f, 0.5f), 0.0f, 1.0f);
		return Mathf.Lerp(StillVisibilityMultiplier, 1.25f, moveT);
	}

	private void CheckExternalLights()
	{
		bool squeamishOrAfraid = IsSqueamishOrAfraid;
		if (_externalLights.Count == 0 || (ShouldAvoidInvestigating && !squeamishOrAfraid))
			return;

		Vector3 eyePos = GetEyePosition();
		Vector3 eyeForward = GetEyeForward();
		Vector3 bodyCenter = GlobalPosition + Vector3.Up * 1.0f;

		bool foundLight = false;
		bool directBeamOnSelf = false;
		ulong bestLightId = 0;
		Vector3 bestInvestigatePos = Vector3.Zero;
		Node3D bestLightOwner = null;
		float bestScore = 0.0f;

		for (int i = _externalLights.Count - 1; i >= 0; i--)
		{
			Light3D light = _externalLights[i];
			if (!IsInstanceValid(light))
			{
				_externalLights.RemoveAt(i);
				continue;
			}

			// Ignore lights carried by friendly same-squad / same-faction allies
			NoiseInvestigator lightNpcOwner = FindNpcOwnerForNode(light);
			if (lightNpcOwner != null && NpcFactionCoordinator.IsFriendly(this, lightNpcOwner))
				continue;

			ulong lightId = light.GetInstanceId();
			if (!_lightMemories.TryGetValue(lightId, out LightMemory mem))
			{
				mem = new LightMemory { LastPos = light.GlobalPosition };
				_lightMemories[lightId] = mem;
			}

			// Skip turned-off, hidden, or dim ambient-fill lights; turning a light off and back on resets interest
			bool isLit = light.IsVisibleInTree() && light.LightEnergy >= MinDetectableLightEnergy;
			if (!isLit)
			{
				mem.WasLit = false;
				mem.AttentionStartTime = -1.0f;
				continue;
			}

			Vector3 lightPos = light.GlobalPosition;
			if (!mem.WasLit || mem.LastPos.DistanceTo(lightPos) >= LightMoveResetDistance)
			{
				// Light just switched on or moved (e.g. player picked it up / threw it): fresh interest
				mem.WasLit = true;
				mem.LastPos = lightPos;
				mem.IgnoredUntil = 0.0f;
				mem.AttentionStartTime = -1.0f;
			}

			// Lose interest in a stationary light that has already been checked or held attention too long
			if (!squeamishOrAfraid && _elapsedTime < mem.IgnoredUntil)
				continue;

			float senseMult = CombinedSenseMultiplier;
			float effectiveInterestDuration = LightInterestDuration * Mathf.Clamp(senseMult, 0.65f, 1.35f);
			if (!squeamishOrAfraid && mem.AttentionStartTime >= 0.0f && (_elapsedTime - mem.AttentionStartTime) >= effectiveInterestDuration)
			{
				MarkLightIgnored(lightId);
				continue;
			}

			// Ignore the light's own parent physics body (e.g. Flashlight RigidBody3D) so it doesn't self-occlude rays
			CollisionObject3D lightOwnerBody = light.GetParent() as CollisionObject3D;
			float distToSource = eyePos.DistanceTo(lightPos);
			float effectiveLightDetectRange = LightDetectionRange * Mathf.Clamp(Mathf.Pow(senseMult, 0.30f), 0.72f, 1.30f);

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
						bestLightId = lightId;
						bestLightOwner = lightOwnerBody;
						directBeamOnSelf = true;
						foundLight = true;
					}
					continue;
				}
			}

			// Case B: The NPC directly sees the glowing light source inside its vision cone
			float effectiveRange = GetEffectiveLightRange(light);
			if (distToSource <= Mathf.Min(effectiveLightDetectRange, effectiveRange) &&
				CanSeePoint(eyePos, eyeForward, lightPos, effectiveLightDetectRange, VisionHalfAngleDeg + 8.0f, allowClosePeripheral: true, extraExclude: lightOwnerBody))
			{
				float score = 1.5f / Mathf.Max(1.0f, distToSource * 0.25f);
				if (score > bestScore)
				{
					bestScore = score;
					bestInvestigatePos = lightPos;
					bestLightId = lightId;
					bestLightOwner = lightOwnerBody;
					directBeamOnSelf = false;
					foundLight = true;
				}
				continue;
			}

			// Case C: The NPC sees a flashlight beam's bright splash on a corridor wall or floor around a corner
			if (light is SpotLight3D spotBeam && TryGetSpotBeamHit(spotBeam, lightOwnerBody, out Vector3 beamSplashPos))
			{
				float distToSplash = eyePos.DistanceTo(beamSplashPos);
				if (distToSplash <= effectiveLightDetectRange &&
					CanSeePoint(eyePos, eyeForward, beamSplashPos, effectiveLightDetectRange, VisionHalfAngleDeg + 6.0f, allowClosePeripheral: false))
				{
					float score = 1.0f / Mathf.Max(1.0f, distToSplash * 0.25f);
					if (score > bestScore)
					{
						bestScore = score;
						// Walk toward the lit patch so the NPC rounds the corner to see what's shining the light
						bestInvestigatePos = beamSplashPos;
						bestLightId = lightId;
						bestLightOwner = lightOwnerBody;
						directBeamOnSelf = false;
						foundLight = true;
					}
				}
			}
		}

		if (!foundLight)
			return;

		if (squeamishOrAfraid)
		{
			AddAlertness(AlertnessGainOnLight);
			if (DebugPrintSenses)
			{
				GD.Print($"[{Name}] Spotted external light while fearful (direct={directBeamOnSelf}, fear={Fear:F2}); hiding.");
			}

			if (CurrentState == NpcState.Hiding)
			{
				_hideCalmTimer = Mathf.Max(_hideCalmTimer, HideCalmDuration);
				_lastHideThreatPos = bestInvestigatePos;
				if (directBeamOnSelf)
				{
					float lightDist = bestInvestigatePos.DistanceTo(GlobalPosition);
					if (lightDist <= HidePanicDistance * 1.45f && _player != null && IsInstanceValid(_player))
						StartFleeingFrom(_player);
					else if (_hideRelocateCooldown <= 0.0f)
						StartHidingFrom(bestInvestigatePos, bestLightOwner, forceNewSpot: true);
				}
				return;
			}

			StartHidingFrom(bestInvestigatePos, bestLightOwner);
			return;
		}

		// Don't keep restarting investigation on the same stationary light while already checking it or sweeping nearby
		bool busyWithSameLight = _investigatingLightId == bestLightId
			&& (CurrentState == NpcState.InvestigatingMove || CurrentState == NpcState.SearchingMove || CurrentState == NpcState.InvestigatingLook);
		if (busyWithSameLight && _currentInvestigatePos.DistanceTo(bestInvestigatePos) < LightRetargetMoveThreshold)
		{
			return;
		}

		if (CurrentState == NpcState.InvestigatingMove && _retargetTimer > 0.0f &&
			_currentInvestigatePos.DistanceTo(bestInvestigatePos) < LightRetargetMoveThreshold)
		{
			return;
		}

		AddAlertness(AlertnessGainOnLight);

		if (DebugPrintSenses)
		{
			GD.Print($"[NoiseInvestigator] Noticed external light at {bestInvestigatePos} (aware={Awareness:F2}, alert={_alertness:F2}).");
		}

		if (_lightMemories.TryGetValue(bestLightId, out LightMemory activeMem) && activeMem.AttentionStartTime < 0.0f)
		{
			activeMem.AttentionStartTime = _elapsedTime;
		}

		_retargetTimer = RetargetCooldown / Mathf.Clamp(CombinedSenseMultiplier, 0.55f, 1.85f);
		StartInvestigating(bestInvestigatePos, AlertSpeed, bestLightId);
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

	protected bool CanSeePoint(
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

	protected bool HasClearWorldRay(Vector3 from, Vector3 to, CollisionObject3D extraExclude = null)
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

	protected Vector3 GetEyePosition()
	{
		return _head != null ? _head.GlobalPosition : GlobalPosition + Vector3.Up * 1.56f;
	}

	protected Vector3 GetEyeForward()
	{
		return _head != null
			? -_head.GlobalTransform.Basis.Z.Normalized()
			: -GlobalTransform.Basis.Z.Normalized();
	}

	private bool IsInPostLosPriorityWindow()
	{
		return _isPostLosSearch && _postLosPriorityTimer > 0.0f;
	}

	private void UpdateLastKnownPlayerDirection(Vector3 currentPlayerPos)
	{
		if (_player != null && IsInstanceValid(_player))
		{
			Vector3 horizVel = new Vector3(_player.LinearVelocity.X, 0.0f, _player.LinearVelocity.Z);
			if (horizVel.LengthSquared() > 0.1225f) // > 0.35 m/s
			{
				_lastKnownPlayerMoveDir = horizVel.Normalized();
				return;
			}
		}

		if (_lastKnownPlayerPos != Vector3.Zero)
		{
			Vector3 delta = currentPlayerPos - _lastKnownPlayerPos;
			delta.Y = 0.0f;
			if (delta.LengthSquared() > 0.0225f) // > 0.15 m
			{
				_lastKnownPlayerMoveDir = delta.Normalized();
				return;
			}
		}

		if (_lastKnownPlayerMoveDir.LengthSquared() < 0.01f)
		{
			Vector3 away = currentPlayerPos - GlobalPosition;
			away.Y = 0.0f;
			if (away.LengthSquared() > 0.01f)
				_lastKnownPlayerMoveDir = away.Normalized();
		}
	}

	private void StartInvestigating(Vector3 worldPos, float speed, ulong lightId = 0, bool isPostLosPursuit = false)
	{
		_activeMoveSpeed = speed;
		_currentInvestigatePos = worldPos;
		_investigatingLightId = lightId;
		_isPostLosSearch = isPostLosPursuit;
		_postLosPriorityTimer = isPostLosPursuit ? PostLosSearchPriorityDuration : 0.0f;
		_searchPoints.Clear();
		SetPathTo(worldPos);
		CurrentState = NpcState.InvestigatingMove;
		OnDisturbanceStarted();
	}

	protected virtual Knife GetEquippedKnife() => null;

	public virtual void HealInjury(float injuryRecovery, float healthFraction)
	{
		if (IsDead)
			return;

		if (injuryRecovery > 0.0f)
			Injury = Mathf.Clamp(Injury - injuryRecovery, 0.0f, 1.0f);

		if (healthFraction > 0.0f)
			CurrentHealth = Mathf.Min(MaxHealth, CurrentHealth + MaxHealth * healthFraction);

		Fear = ComputeFear();
	}

	public virtual void TakeDamage(float amount, Node3D attacker = null, bool isKnifeAttack = false, float injuryDelta = 0.2f)
	{
		if (IsDead || amount <= 0.0f)
			return;

		CurrentHealth = Mathf.Max(0.0f, CurrentHealth - amount);
		float healthInjury = (1.0f - HealthNormalized) * 0.45f;
		Injury = Mathf.Clamp(Mathf.Max(Injury + injuryDelta, healthInjury), 0.0f, 1.0f);
		_fearTrauma = Mathf.Clamp(_fearTrauma + (isKnifeAttack ? 0.34f : 0.20f), 0.0f, 0.85f);
		Fear = ComputeFear();
		AddAlertness(0.45f);

		if (DebugPrintSenses)
		{
			GD.Print($"[{Name}] Took {amount:F1} dmg (hp={CurrentHealth:F1}/{MaxHealth:F1}, injury={Injury:F2}, fear={Fear:F2}, knife={isKnifeAttack}).");
		}

		if (CurrentHealth <= 0.0f)
		{
			IsDead = true;
			OnDefeated();
			return;
		}

		if (attacker != null && IsInstanceValid(attacker))
		{
			_ambushSprung = true;
			BroadcastThreatWithCooldown(attacker, attacker.GlobalPosition);

			if (ShouldFleeFromThreats)
			{
				StartFleeingFrom(attacker);
			}
			else if (attacker is Player3d playerAttacker && CurrentState != NpcState.Chasing)
			{
				_combatTarget = playerAttacker;
				_lastKnownPlayerPos = playerAttacker.GlobalPosition;
				_losMemoryTimer = LosMemorySeconds;
				_searchPoints.Clear();
				CurrentState = NpcState.Chasing;
				_activeMoveSpeed = ChaseSpeed;
				SetCarriedLightEnabled(!ShouldKeepLightOff());
				OnDisturbanceStarted();
			}
			else if (attacker is NoiseInvestigator npcAttacker && !npcAttacker.IsDead && !NpcFactionCoordinator.IsFriendly(this, npcAttacker))
			{
				_combatTarget = npcAttacker;
				_lastKnownPlayerPos = npcAttacker.GlobalPosition;
				_losMemoryTimer = LosMemorySeconds;
				_searchPoints.Clear();
				CurrentState = NpcState.Chasing;
				_activeMoveSpeed = ChaseSpeed;
				OnDisturbanceStarted();
				if (GlobalPosition.DistanceTo(npcAttacker.GlobalPosition) <= MeleeAttackRange + 0.35f)
				{
					TryMeleeAttack(npcAttacker);
				}
			}
		}
	}

	protected virtual void OnDefeated()
	{
		NpcFactionCoordinator.UnregisterNpc(this);
		if (SquadId > 0)
		{
			NpcFactionCoordinator.UnregisterMember(SquadId, this);
		}
		if (_carriedLantern != null && IsInstanceValid(_carriedLantern))
		{
			Node worldRoot = GetTree()?.CurrentScene;
			if (worldRoot != null && _carriedLantern.GetParent() == this)
			{
				if (_hasSavedLanternCollision)
				{
					_carriedLantern.CollisionLayer = _savedLanternLayer;
					_carriedLantern.CollisionMask = _savedLanternMask;
				}
				_carriedLantern.Visible = true;
				_carriedLantern.Freeze = false;
				Transform3D worldXform = IsSimplifiedSimulation
					? new Transform3D(Basis.Identity, GlobalPosition + new Vector3(0.25f, 0.2f, 0.0f))
					: _carriedLantern.GlobalTransform;
				RemoveChild(_carriedLantern);
				_carriedLantern.TopLevel = false;
				worldRoot.AddChild(_carriedLantern);
				_carriedLantern.GlobalTransform = worldXform;
				_carriedLantern.RemoveCollisionExceptionWith(this);
			}
			_carriedLantern = null;
			_lanternLight = null;
		}

		SetPhysicsProcess(false);
		Visible = false;
		QueueFree();
	}

	private void BuildHandSpheres()
	{
		Color handColor = new Color(0.62f, 0.59f, 0.54f);

		_rightHand = new PhysicsHand { Name = "RightPhysicsHand" };
		AddChild(_rightHand);
		_rightHand.Configure(this, this, 0.072f, 2.0f, handColor, castShadow: true, canHitNpcs: true, canHitPlayer: true, impactSound: FootstepSound);

		_leftHand = new PhysicsHand { Name = "LeftPhysicsHand" };
		AddChild(_leftHand);
		_leftHand.Configure(this, this, 0.072f, 2.0f, handColor, castShadow: true, canHitNpcs: true, canHitPlayer: true, impactSound: FootstepSound);

		_rightHand.AddCollisionExceptionWith(_leftHand);
		if (_carriedLantern != null && IsInstanceValid(_carriedLantern))
			_rightHand.SetIgnoredItem(_carriedLantern);

		Vector3 leftRestLocal = new Vector3(-_handStandingLocalPos.X, _handStandingLocalPos.Y - 0.04f, _handStandingLocalPos.Z + 0.06f);
		_rightHand.TeleportTo(ToGlobal(_handStandingLocalPos), Vector3.Zero);
		_leftHand.TeleportTo(ToGlobal(leftRestLocal), Vector3.Zero);
	}

	protected virtual RigidBody3D GetRightHandHeldItem() => _carriedLantern;

	private void UpdateHandSpheresAndAttack(float dt)
	{
		const float attackDuration = 0.44f;
		const float strikeTime = 0.18f;

		if (_rightHand != null && IsInstanceValid(_rightHand))
		{
			RigidBody3D rightItem = GetRightHandHeldItem();
			bool hasRightItem = rightItem != null && IsInstanceValid(rightItem);
			_rightHand.SetIgnoredItem(hasRightItem ? rightItem : null);

			if (hasRightItem)
			{
				Vector3 localGrip = rightItem is OilLantern
					? new Vector3(0.0f, 0.145f, 0.0f)
					: (rightItem is Flashlight ? new Vector3(0.0f, -0.01f, 0.04f) : Vector3.Zero);
				_rightHand.AttachToHeldItem(rightItem, localGrip);
			}
			else
			{
				Vector3 rightLocal = _lanternHandAnchor != null ? _lanternHandAnchor.Position : _lanternAnchorBaseLocalPos;
				_rightHand.DriveToward(ToGlobal(rightLocal), Velocity, dt, stiffness: 185.0f, damping: 20.0f, maxAccel: 145.0f, maxSnapDist: 1.5f);
			}
		}

		Vector3 leftRestLocal = new Vector3(-_lanternAnchorBaseLocalPos.X, _lanternAnchorBaseLocalPos.Y - 0.04f, _lanternAnchorBaseLocalPos.Z + 0.06f);
		Vector3 leftTargetWorld = ToGlobal(leftRestLocal);
		bool isPunching = false;
		Vector3 knifeAimDir = -GlobalTransform.Basis.Z;
		float knifePitchDeg = 12.0f;
		float knifeRollDeg = -10.0f;

		if (_attackAnimTimer > 0.0f)
		{
			_attackAnimTimer = Mathf.Max(0.0f, _attackAnimTimer - dt);
			float elapsed = attackDuration - _attackAnimTimer;
			isPunching = true;

			if (elapsed < strikeTime)
			{
				// Clear wind-up pulling the physics fist back & up so the player can read and dodge the punch/stab
				float w = elapsed / strikeTime;
				leftTargetWorld = ToGlobal(leftRestLocal + new Vector3(-0.08f * w, 0.14f * w, 0.26f * w));
				knifePitchDeg = Mathf.Lerp(12.0f, 38.0f, w);
			}
			else
			{
				Vector3 aimTargetPos = (_pendingAttackTarget != null && IsInstanceValid(_pendingAttackTarget))
					? _pendingAttackTarget.GlobalPosition + Vector3.Up * (_pendingAttackTarget is Player3d ? 0.15f : 1.0f)
					: ToGlobal(leftRestLocal + new Vector3(0.22f, 0.05f, -0.78f));

				if (!_attackStrikeApplied)
				{
					_attackStrikeApplied = true;
					LaunchPendingMeleeStrike(aimTargetPos);
				}

				float strikePhase = (elapsed - strikeTime) / Mathf.Max(0.01f, attackDuration - strikeTime);
				float punchCurve = strikePhase < 0.45f
					? Mathf.Sin((strikePhase / 0.45f) * Mathf.Pi * 0.5f)
					: Mathf.Cos(((strikePhase - 0.45f) / 0.55f) * Mathf.Pi * 0.5f);
				Vector3 shoulderWorld = ToGlobal(leftRestLocal);
				Vector3 punchDir = (aimTargetPos - shoulderWorld).Normalized();
				if (punchDir.LengthSquared() < 0.001f)
					punchDir = -GlobalTransform.Basis.Z;
				leftTargetWorld = shoulderWorld + punchDir * (0.95f * punchCurve);
				knifeAimDir = punchDir;
				knifePitchDeg = 0.0f;
				knifeRollDeg = 0.0f;
			}

			if (_attackAnimTimer <= 0.0f)
			{
				_pendingAttackTarget = null;
				_attackStrikeApplied = false;
			}
		}

		if (_leftHand != null && IsInstanceValid(_leftHand))
		{
			_leftHand.DriveToward(
				leftTargetWorld,
				Velocity,
				dt,
				stiffness: isPunching ? 320.0f : 165.0f,
				damping: 22.0f,
				maxAccel: isPunching ? 240.0f : 125.0f,
				maxSnapDist: 1.55f
			);

			Knife equippedKnife = GetEquippedKnife();
			if (equippedKnife != null && IsInstanceValid(equippedKnife))
			{
				_leftHand.SetIgnoredItem(equippedKnife);
				UpdateHeldKnifeVisual(equippedKnife, _leftHand.GlobalPosition, knifeAimDir, knifePitchDeg, knifeRollDeg);
			}
		}
	}

	private static void UpdateHeldKnifeVisual(Knife knife, Vector3 handWorldPos, Vector3 aimDir, float pitchDeg, float rollDeg)
	{
		if (!knife.TopLevel)
			knife.TopLevel = true;
		if (!knife.Visible)
			knife.Visible = true;
		if (!knife.Freeze)
			knife.Freeze = true;
		knife.CollisionLayer = 0;
		knife.CollisionMask = 0;

		Vector3 forward = aimDir.LengthSquared() > 0.001f ? aimDir.Normalized() : Vector3.Forward;
		Vector3 up = Mathf.Abs(forward.Dot(Vector3.Up)) > 0.98f ? Vector3.Right : Vector3.Up;
		Basis knifeBasis = Basis.LookingAt(forward, up);
		if (Mathf.Abs(pitchDeg) > 0.01f)
			knifeBasis = knifeBasis.Rotated(knifeBasis.X.Normalized(), Mathf.DegToRad(pitchDeg));
		if (Mathf.Abs(rollDeg) > 0.01f)
			knifeBasis = knifeBasis.Rotated(knifeBasis.Z.Normalized(), Mathf.DegToRad(rollDeg));

		// HandleMesh sits at local (0, 0, +0.085), so offsetting along -knifeBasis.Z places the grip inside the left hand.
		Vector3 knifeOrigin = handWorldPos - knifeBasis.Z * 0.085f;
		knife.GlobalTransform = new Transform3D(knifeBasis, knifeOrigin);
	}

	protected bool TryMeleeAttack(Node3D target, bool desperate = false)
	{
		if (IsDead || _meleeCooldownTimer > 0.0f || _attackAnimTimer > 0.0f || target == null || !IsInstanceValid(target))
			return false;

		Knife knife = GetEquippedKnife();
		_pendingAttackTarget = target;
		_attackAnimTimer = 0.44f;
		_attackStrikeApplied = false;
		float baseCooldown = (knife != null && IsInstanceValid(knife))
			? Mathf.Max(MeleeAttackCooldown * 0.85f, knife.AttackCooldown)
			: MeleeAttackCooldown;
		_meleeCooldownTimer = desperate ? baseCooldown * DesperationCooldownScale : baseCooldown;
		return true;
	}

	private void LaunchPendingMeleeStrike(Vector3 aimTargetPos)
	{
		Node3D target = _pendingAttackTarget;
		if (IsDead)
			return;

		Knife knife = GetEquippedKnife();
		if (knife != null && IsInstanceValid(knife) && target != null && IsInstanceValid(target))
		{
			Vector3 toTarget = target.GlobalPosition - GlobalPosition;
			toTarget.Y = 0.0f;
			if (toTarget.Length() <= MeleeAttackRange + 0.30f && HasClearWorldRay(GetEyePosition(), target.GlobalPosition + Vector3.Up * 0.5f, target as CollisionObject3D))
			{
				knife.ApplyAttackByNpc(this, target);
			}
			return;
		}

		if (_leftHand != null && IsInstanceValid(_leftHand))
		{
			Vector3 dir = aimTargetPos - _leftHand.GlobalPosition;
			dir = dir.LengthSquared() > 0.001f ? dir.Normalized() : -GlobalTransform.Basis.Z;
			_leftHand.ArmPunch(MeleeDamage, baseInjury: 0.16f, windowSeconds: 0.26f, minImpactSpeed: 1.5f);
			_leftHand.LaunchPunchImpulse(dir, speed: 8.8f);
		}
	}

	private float GetArchetypeBaseFear()
	{
		float factionBase = Faction switch
		{
			NpcFaction.Police => 0.04f,
			NpcFaction.Cultist => 0.08f,
			NpcFaction.Cataphile => 0.28f,
			_ => 0.15f
		};

		float archetypeDelta = EnemyType switch
		{
			NpcArchetype.Timid => 0.22f,
			NpcArchetype.Scavenger => 0.08f,
			NpcArchetype.Hunter => -0.08f,
			_ => -0.02f // Stalker
		};

		return Mathf.Clamp(factionBase + archetypeDelta, 0.0f, 0.75f);
	}

	protected float ComputeFear()
	{
		float archetypeBase = GetArchetypeBaseFear();
		float missingHealthFear = (1.0f - HealthNormalized) * 0.45f;
		float injuryFear = Mathf.Clamp(Injury, 0.0f, 1.0f) * 0.30f;
		float needsFear = Mathf.Clamp(Hunger, 0.0f, 1.0f) * 0.14f
			+ Mathf.Clamp(Thirst, 0.0f, 1.0f) * 0.14f
			+ Mathf.Clamp(Fatigue, 0.0f, 1.0f) * 0.16f;
		return Mathf.Clamp(archetypeBase + missingHealthFear + injuryFear + needsFear + _fearTrauma, 0.0f, 1.0f);
	}

	private void UpdateFear(float dt)
	{
		if (_fearTrauma > 0.0f)
		{
			_fearTrauma = Mathf.Max(0.0f, _fearTrauma - FearTraumaDecayRate * dt);
		}
		Fear = ComputeFear();
	}

	protected void StartFleeingFrom(Node3D threat)
	{
		if (threat == null || !IsInstanceValid(threat))
			return;

		if (CurrentState == NpcState.Fleeing && _fleeThreat == threat)
		{
			_lastThreatPos = threat.GlobalPosition;
			_fleeCalmTimer = FearCalmDuration;
			return;
		}

		_fleeThreat = threat;
		_lastThreatPos = threat.GlobalPosition;
		_fleeCalmTimer = FearCalmDuration;
		_fleeRepathTimer = 1.25f;
		_desperationTimer = 0.0f;
		_corneredAccum = 0.0f;
		_searchPoints.Clear();
		_investigatingLightId = 0;
		_isPostLosSearch = false;
		_postLosPriorityTimer = 0.0f;

		CurrentState = NpcState.Fleeing;
		_activeMoveSpeed = FleeSpeed;
		PickFleeDestination();
		OnDisturbanceStarted();
	}

	private void PickFleeDestination()
	{
		Vector3 threatPos = _fleeThreat != null && IsInstanceValid(_fleeThreat)
			? _fleeThreat.GlobalPosition
			: _lastThreatPos;

		Vector3 fleeGoal;
		if (_generator != null)
		{
			fleeGoal = _generator.GetFleePointAwayFrom(GlobalPosition, threatPos);
		}
		else
		{
			Vector3 away = GlobalPosition - threatPos;
			away.Y = 0.0f;
			away = away.LengthSquared() > 0.01f ? away.Normalized() : -GlobalTransform.Basis.Z;
			fleeGoal = GlobalPosition + away * 10.0f;
		}

		_activeMoveSpeed = FleeSpeed;
		SetPathTo(fleeGoal);
	}

	private void UpdateFleeMovement(float dt, ref Vector3 vel)
	{
		bool threatValid = _fleeThreat != null && IsInstanceValid(_fleeThreat)
			&& !(_fleeThreat is Player3d fp && fp.Health != null && fp.Health.IsDead)
			&& !(_fleeThreat is NoiseInvestigator fn && fn.IsDead);
		if (threatValid)
		{
			_lastThreatPos = _fleeThreat.GlobalPosition;
		}

		float distToThreat = GlobalPosition.DistanceTo(_lastThreatPos);
		bool threatStillClose = threatValid && distToThreat < NpcThreatDetectRange * 1.35f;

		if (threatStillClose)
		{
			_fleeCalmTimer = FearCalmDuration;
		}
		else
		{
			_fleeCalmTimer -= dt;
			if (IsSqueamishOrAfraid && _fleeCalmTimer <= FearCalmDuration * 0.55f)
			{
				Node3D lastThreat = _fleeThreat;
				_fleeThreat = null;
				_desperationTimer = 0.0f;
				_corneredAccum = 0.0f;
				StartHidingFrom(_lastThreatPos, lastThreat, forceNewSpot: true);
				return;
			}
			if (_fleeCalmTimer <= 0.0f || !ShouldFleeFromThreats)
			{
				_fleeThreat = null;
				_desperationTimer = 0.0f;
				_corneredAccum = 0.0f;
				OnSearchComplete();
				return;
			}
		}

		// Desperation mechanic: if backed into a corner while fleeing from a close threat, snap and fight back
		if (_desperationTimer > 0.0f)
		{
			_desperationTimer = Mathf.Max(0.0f, _desperationTimer - dt);
			if (!threatValid || distToThreat > DesperationDetectRange + 1.2f)
			{
				_desperationTimer = 0.0f;
				_corneredAccum = 0.0f;
				if (threatStillClose)
					PickFleeDestination();
			}
			else
			{
				UpdateDesperateFightBack(dt, ref vel, distToThreat);
				if (_desperationTimer <= 0.0f)
				{
					if (distToThreat <= DesperationDetectRange && IsBackedIntoCorner(_lastThreatPos))
					{
						_desperationTimer = DesperationDuration * 0.65f;
					}
					else
					{
						PickFleeDestination();
					}
				}
				CenterHead(dt);
				return;
			}
		}
		else if (threatValid && distToThreat <= DesperationDetectRange && IsBackedIntoCorner(_lastThreatPos))
		{
			_corneredAccum += dt;
			if (_corneredAccum >= 0.35f || distToThreat <= MeleeAttackRange + 0.35f)
			{
				_desperationTimer = DesperationDuration;
				_corneredAccum = 0.0f;
				if (DebugPrintSenses)
				{
					GD.Print($"[{Name}] Backed into a corner! Fighting back in desperation.");
				}
				UpdateDesperateFightBack(dt, ref vel, distToThreat);
				CenterHead(dt);
				return;
			}
		}
		else
		{
			_corneredAccum = Mathf.Max(0.0f, _corneredAccum - dt * 1.5f);
		}

		_fleeRepathTimer -= dt;
		if (_fleeRepathTimer <= 0.0f && threatStillClose)
		{
			_fleeRepathTimer = 1.25f;
			PickFleeDestination();
		}

		_activeMoveSpeed = FleeSpeed;
		FollowPath(dt, ref vel, onArrived: () =>
		{
			if (threatStillClose)
				PickFleeDestination();
			else if (IsSqueamishOrAfraid)
				StartHidingFrom(_lastThreatPos, _fleeThreat, forceNewSpot: true);
		});
		CenterHead(dt);
	}

	protected void StartHidingFrom(Vector3 threatPos, Node3D threat = null, bool forceNewSpot = false)
	{
		if (CurrentState == NpcState.Hiding && !forceNewSpot)
		{
			_lastHideThreatPos = threatPos;
			if (threat != null && IsInstanceValid(threat))
				_hideThreat = threat;
			_hideCalmTimer = Mathf.Max(_hideCalmTimer, HideCalmDuration);
			SetCarriedLightEnabled(false);
			return;
		}

		_hideThreat = (threat != null && IsInstanceValid(threat)) ? threat : null;
		_lastHideThreatPos = threatPos;
		_hideCalmTimer = HideCalmDuration;
		_hideArrived = false;
		_hideRelocateCooldown = 2.0f;
		_searchPoints.Clear();
		_investigatingLightId = 0;
		_isPostLosSearch = false;
		_postLosPriorityTimer = 0.0f;

		if (_generator != null)
		{
			_hideSpot = _generator.GetHidingSpotAwayFrom(GlobalPosition, threatPos);
		}
		else
		{
			Vector3 away = GlobalPosition - threatPos;
			away.Y = 0.0f;
			away = away.LengthSquared() > 0.01f ? away.Normalized() : -GlobalTransform.Basis.Z;
			_hideSpot = GlobalPosition + away * 6.0f;
		}

		CurrentState = NpcState.Hiding;
		float distToThreat = GlobalPosition.DistanceTo(threatPos);
		_activeMoveSpeed = distToThreat < HidePanicDistance * 2.0f ? FleeSpeed : AlertSpeed;
		SetCarriedLightEnabled(false);
		SetPathTo(_hideSpot);
		OnDisturbanceStarted();
		SetCarriedLightEnabled(false);
	}

	private void UpdateHidingMovement(float dt, ref Vector3 vel)
	{
		SetCarriedLightEnabled(false);
		if (_hideRelocateCooldown > 0.0f)
			_hideRelocateCooldown = Mathf.Max(0.0f, _hideRelocateCooldown - dt);

		bool threatValid = _hideThreat != null && IsInstanceValid(_hideThreat)
			&& !(_hideThreat is Player3d hp && hp.Health != null && hp.Health.IsDead)
			&& !(_hideThreat is NoiseInvestigator hn && hn.IsDead);

		if (!_hideArrived)
		{
			FollowPath(dt, ref vel, onArrived: () =>
			{
				_hideArrived = true;
				_hideCalmTimer = HideCalmDuration;
			});
			CenterHead(dt);
			return;
		}

		// Tucked into the dark corner or crawlspace: stay still, face outward toward the threat direction, and listen
		vel.X = Mathf.Lerp(vel.X, 0.0f, 10.0f * dt);
		vel.Z = Mathf.Lerp(vel.Z, 0.0f, 10.0f * dt);

		Vector3 toThreat = _lastHideThreatPos - GlobalPosition;
		toThreat.Y = 0.0f;
		if (toThreat.LengthSquared() > 0.04f)
		{
			Vector3 faceDir = toThreat.Normalized();
			float targetYaw = Mathf.Atan2(-faceDir.X, -faceDir.Z);
			Rotation = new Vector3(0.0f, Mathf.LerpAngle(Rotation.Y, targetYaw, TurnSpeed * 0.65f * dt), 0.0f);
		}
		SweepHead(dt, speed: 0.55f, maxAngleDeg: 22.0f);

		// If the threat gets dangerously close with line-of-sight while hiding, bolt!
		if (threatValid)
		{
			float dist = GlobalPosition.DistanceTo(_hideThreat.GlobalPosition);
			if (dist <= HidePanicDistance && HasClearSightRay(GetEyePosition(), _hideThreat.GlobalPosition + Vector3.Up * 0.6f, _hideThreat))
			{
				StartFleeingFrom(_hideThreat);
				return;
			}
		}

		_hideCalmTimer -= dt;
		if (_hideCalmTimer <= 0.0f)
		{
			_hideThreat = null;
			_hideArrived = false;
			SetCarriedLightEnabled(true);
			OnSearchComplete();
		}
	}

	private void UpdateDesperateFightBack(float dt, ref Vector3 vel, float distToThreat)
	{
		if (_fleeThreat == null || !IsInstanceValid(_fleeThreat))
			return;

		Vector3 toThreat = _lastThreatPos - GlobalPosition;
		toThreat.Y = 0.0f;
		float flatDist = toThreat.Length();
		Vector3 faceDir = flatDist > 0.05f ? toThreat / flatDist : -GlobalTransform.Basis.Z;

		float targetYaw = Mathf.Atan2(-faceDir.X, -faceDir.Z);
		Rotation = new Vector3(0.0f, Mathf.LerpAngle(Rotation.Y, targetYaw, TurnSpeed * 1.6f * dt), 0.0f);

		Vector3 targetAim = _lastThreatPos + Vector3.Up * (_fleeThreat is Player3d ? 0.35f : 1.0f);
		if (distToThreat <= MeleeAttackRange && HasClearSightRay(GetEyePosition(), targetAim, _fleeThreat))
		{
			TryMeleeAttack(_fleeThreat, desperate: true);
		}

		if (flatDist > StopDistanceFromPlayer)
		{
			Vector3 steeredDir = ComputeSteeredMoveDir(faceDir);
			float effectiveSpeed = GetEffectiveMoveSpeed(ChaseSpeed);
			vel.X = Mathf.Lerp(vel.X, steeredDir.X * effectiveSpeed, 11.0f * dt);
			vel.Z = Mathf.Lerp(vel.Z, steeredDir.Z * effectiveSpeed, 11.0f * dt);
		}
		else
		{
			vel.X = Mathf.Lerp(vel.X, 0.0f, 10.0f * dt);
			vel.Z = Mathf.Lerp(vel.Z, 0.0f, 10.0f * dt);
		}
	}

	private bool IsBackedIntoCorner(Vector3 threatPos)
	{
		var spaceState = GetWorld3D()?.DirectSpaceState;
		if (spaceState == null)
			return false;

		Vector3 away = GlobalPosition - threatPos;
		away.Y = 0.0f;
		if (away.LengthSquared() < 0.001f)
			away = GlobalTransform.Basis.Z;
		else
			away = away.Normalized();

		Vector3 right = new Vector3(-away.Z, 0.0f, away.X);
		Vector3 origin = GlobalPosition + Vector3.Up * GetStanceProbeHeight();
		var exclude = new Godot.Collections.Array<Rid> { GetRid() };
		if (_fleeThreat is CollisionObject3D threatBody && IsInstanceValid(threatBody))
			exclude.Add(threatBody.GetRid());

		Vector3 leftBack = (away * 0.78f - right * 0.62f).Normalized();
		Vector3 rightBack = (away * 0.78f + right * 0.62f).Normalized();

		float backFrac = ProbeWallFraction(spaceState, origin, away, DesperationCornerWallDist, exclude);
		float leftBackFrac = ProbeWallFraction(spaceState, origin, leftBack, DesperationCornerWallDist, exclude);
		float rightBackFrac = ProbeWallFraction(spaceState, origin, rightBack, DesperationCornerWallDist, exclude);

		// Hemmed in against a wall or corner with no room behind or to the rear-diagonals
		bool rearBlocked = backFrac < 0.85f && leftBackFrac < 0.92f && rightBackFrac < 0.92f;
		if (rearBlocked)
			return true;

		// Or the only path out leads straight back toward the threat while a wall is directly behind us
		if (backFrac < 0.95f)
		{
			if (_path.Count == 0 || _pathIndex >= _path.Count)
				return true;

			Vector3 toNextWp = _path[_pathIndex] - GlobalPosition;
			toNextWp.Y = 0.0f;
			if (toNextWp.LengthSquared() > 0.04f && toNextWp.Normalized().Dot(-away) > 0.35f)
				return true;
		}

		return false;
	}

	private NoiseInvestigator FindNearestVisibleNpcThreat()
	{
		Node root = GetTree()?.CurrentScene;
		if (root == null)
			return null;

		Vector3 eyePos = GetEyePosition();
		Vector3 eyeForward = GetEyeForward();
		NoiseInvestigator closest = null;
		float closestDistSq = NpcThreatDetectRange * NpcThreatDetectRange;

		FindNpcByRelationRecursive(root, eyePos, eyeForward, requireHostile: false, ref closest, ref closestDistSq);
		return closest;
	}

	private NoiseInvestigator FindNearestVisibleHostileNpc()
	{
		Node root = GetTree()?.CurrentScene;
		if (root == null)
			return null;

		Vector3 eyePos = GetEyePosition();
		Vector3 eyeForward = GetEyeForward();
		NoiseInvestigator closest = null;
		float range = Mathf.Max(NpcThreatDetectRange, VisionRange * 0.85f);
		float closestDistSq = range * range;

		FindNpcByRelationRecursive(root, eyePos, eyeForward, requireHostile: true, ref closest, ref closestDistSq);
		return closest;
	}

	private void FindNpcByRelationRecursive(Node node, Vector3 eyePos, Vector3 eyeForward, bool requireHostile, ref NoiseInvestigator closest, ref float closestDistSq)
	{
		if (node is NoiseInvestigator other && other != this && !other.IsDead)
		{
			bool matches = requireHostile
				? NpcFactionCoordinator.IsHostileToNpc(this, other)
				: NpcFactionCoordinator.ShouldAvoidNpc(this, other);
			if (matches)
			{
				float distSq = GlobalPosition.DistanceSquaredTo(other.GlobalPosition);
				if (distSq < closestDistSq)
				{
					float maxRange = Mathf.Sqrt(closestDistSq);
					Vector3 targetPos = other.GlobalPosition + Vector3.Up * 1.0f;
					float targetIllum = ComputePlayerIllumination(targetPos);
					float effectiveNpcRange = CanSeeInPitchBlack
						? Mathf.Lerp(DarkVisionRange, maxRange, targetIllum)
						: Mathf.Lerp(0.0f, maxRange, targetIllum);
					float allowedRange = Mathf.Max(effectiveNpcRange, CloseAwarenessRange);
					if (CanSeePoint(eyePos, eyeForward, targetPos, allowedRange, VisionHalfAngleDeg + 20.0f, allowClosePeripheral: true, targetBody: other))
					{
						closestDistSq = distSq;
						closest = other;
					}
				}
			}
		}

		int count = node.GetChildCount();
		for (int i = 0; i < count; i++)
		{
			FindNpcByRelationRecursive(node.GetChild(i), eyePos, eyeForward, requireHostile, ref closest, ref closestDistSq);
		}
	}

	protected void BroadcastThreatWithCooldown(Node3D threat, Vector3 threatPos)
	{
		if (Faction == NpcFaction.None || _elapsedTime - _lastSquadBroadcastTime < 2.2f)
			return;

		_lastSquadBroadcastTime = _elapsedTime;
		float assistRange = Faction == NpcFaction.Police ? 28.0f : (Faction == NpcFaction.Cultist ? 18.0f : 14.0f);
		NpcFactionCoordinator.BroadcastThreatToSquad(this, threat, threatPos, assistRange);
	}

	public virtual void ReceiveFactionThreatAlert(NoiseInvestigator caller, Node3D threat, Vector3 threatPos)
	{
		if (IsDead || threat == this)
			return;

		if (IsSimplifiedSimulation)
		{
			AddAlertness(0.25f);
			if (IsSqueamishOrAfraid || ShouldFleeFromThreats)
			{
				BeginSimplifiedRetreatFrom(threatPos);
			}
			return;
		}

		AddAlertness(0.35f);

		if (IsSqueamishOrAfraid || ShouldFleeFromThreats)
		{
			if (CurrentState != NpcState.Fleeing)
			{
				StartHidingFrom(threatPos, threat);
			}
			return;
		}

		if (CurrentState == NpcState.Chasing)
			return;

		if (threat != null && IsInstanceValid(threat))
		{
			_combatTarget = threat;
			_lastKnownPlayerPos = threatPos;
			_losMemoryTimer = LosMemorySeconds;
			_ambushSprung = !PreferAmbushApproach || GlobalPosition.DistanceTo(threatPos) <= AmbushTriggerDistance;
			_searchPoints.Clear();
			CurrentState = NpcState.Chasing;
			_activeMoveSpeed = IsAmbushStalking ? WalkSpeed : ChaseSpeed;
			OnDisturbanceStarted();
		}
		else
		{
			StartInvestigating(threatPos, AlertSpeed);
		}
	}

	protected virtual bool ShouldKeepLightOff() => PreferLightsOff;

	private static NoiseInvestigator FindNpcOwnerForNode(Node node)
	{
		Node curr = node;
		while (curr != null)
		{
			if (curr is NoiseInvestigator npc)
				return npc;
			curr = curr.GetParent();
		}
		return null;
	}

	protected void ApplyFactionVisuals()
	{
		if (Faction == NpcFaction.None || _torsoMesh == null)
			return;

		Color bodyColor = Faction switch
		{
			NpcFaction.Cultist => new Color(0.24f, 0.08f, 0.09f),   // Dark crimson robes
			NpcFaction.Cataphile => new Color(0.20f, 0.24f, 0.18f), // Worn olive/explorer jacket
			NpcFaction.Police => new Color(0.08f, 0.12f, 0.24f),    // Dark navy uniform
			_ => new Color(0.14f, 0.16f, 0.13f)
		};

		StandardMaterial3D bodyMat = _torsoMesh.MaterialOverride is StandardMaterial3D existing
			? (StandardMaterial3D)existing.Duplicate()
			: new StandardMaterial3D { Roughness = 0.9f };
		bodyMat.AlbedoColor = bodyColor;
		_torsoMesh.MaterialOverride = bodyMat;

		if (_head != null)
		{
			Color eyeColor = Faction switch
			{
				NpcFaction.Cultist => new Color(0.95f, 0.22f, 0.18f),
				NpcFaction.Cataphile => new Color(0.65f, 0.85f, 0.55f),
				NpcFaction.Police => new Color(0.42f, 0.72f, 1.0f),
				_ => new Color(0.95f, 0.72f, 0.28f)
			};

			string[] eyeNames = { "LeftEye", "RightEye" };
			foreach (string eyeName in eyeNames)
			{
				if (_head.GetNodeOrNull<MeshInstance3D>(eyeName) is MeshInstance3D eyeMesh)
				{
					StandardMaterial3D eyeMat = eyeMesh.MaterialOverride is StandardMaterial3D existingEye
						? (StandardMaterial3D)existingEye.Duplicate()
						: new StandardMaterial3D { EmissionEnabled = true, EmissionEnergyMultiplier = 2.0f };
					eyeMat.AlbedoColor = eyeColor;
					eyeMat.Emission = eyeColor;
					eyeMesh.MaterialOverride = eyeMat;
				}
			}
		}
	}

	// Awareness combines an NPC's innate training/baseline with its current physical needs:
	// hunger, thirst, and fatigue dull perception, whereas being well-rested or hurt sharpens it.
	private float ComputeEffectiveAwareness()
	{
		float hungerPenalty = Mathf.Clamp(Hunger, 0.0f, 1.0f) * 0.22f;
		float thirstPenalty = Mathf.Clamp(Thirst, 0.0f, 1.0f) * 0.22f;

		float clampedFatigue = Mathf.Clamp(Fatigue, 0.0f, 1.0f);
		float restModifier = clampedFatigue <= 0.25f
			? Mathf.Lerp(0.15f, 0.0f, clampedFatigue / 0.25f)
			: -Mathf.Lerp(0.0f, 0.28f, (clampedFatigue - 0.25f) / 0.75f);

		float injuryBonus = Mathf.Clamp(Injury, 0.0f, 1.0f) * 0.25f;
		float needsMultiplier = Mathf.Clamp(1.0f - hungerPenalty - thirstPenalty + restModifier + injuryBonus, 0.45f, 1.45f);
		return Mathf.Clamp(BaseAwareness * needsMultiplier, MinAwareness, MaxAwareness);
	}

	private float GetActivityBaseAlertness()
	{
		return CurrentActivity switch
		{
			NpcActivity.Resting => 0.60f,
			NpcActivity.SearchingForSupplies => 0.78f,
			NpcActivity.Patrolling => 1.12f,
			NpcActivity.Hunting => 1.38f,
			_ => 0.95f
		};
	}

	private void UpdateAlertness(float dt)
	{
		if (CurrentState == NpcState.Chasing)
		{
			_alertness = Mathf.MoveToward(_alertness, MaxAlertness, 0.60f * dt);
			_alertnessHoldTimer = AlertnessHoldDuration;
			return;
		}

		// Keep alertness from decaying while actively investigating, sweeping corridors, or hiding
		if (CurrentState == NpcState.InvestigatingMove || CurrentState == NpcState.SearchingMove || CurrentState == NpcState.InvestigatingLook || CurrentState == NpcState.Hiding)
		{
			_alertnessHoldTimer = Mathf.Max(_alertnessHoldTimer, 2.5f);
			return;
		}

		float baseline = Mathf.Clamp(GetActivityBaseAlertness(), MinAlertness, MaxAlertness);
		if (_alertness > baseline && _alertnessHoldTimer > 0.0f)
		{
			_alertnessHoldTimer = Mathf.Max(0.0f, _alertnessHoldTimer - dt);
			return;
		}

		float rate = _alertness < baseline ? AlertnessDecayRate * 2.0f : AlertnessDecayRate;
		_alertness = Mathf.MoveToward(_alertness, baseline, rate * dt);
	}

	private float GetEffectiveSearchPauseDuration()
	{
		float thoroughness = CombinedSenseMultiplier;
		float scale = Mathf.Clamp(Mathf.Lerp(0.75f, 1.35f, (thoroughness - 0.5f) / 1.5f), 0.70f, 1.40f);
		return SearchSpotPauseDuration * scale;
	}

	// Called once the NPC reaches a disturbance: marks any stationary light as checked so it won't
	// obsess over a dropped flashlight, then queues nearby corridor spots scaled by awareness/alertness.
	// After losing LOS on the player, biases those spots forward in the player's last travel direction.
	private void BeginLocalAreaSearch()
	{
		if (_investigatingLightId != 0)
		{
			MarkLightIgnored(_investigatingLightId);
		}

		AddAlertness(AlertnessGainOnSearchComplete);

		float thoroughness = CombinedSenseMultiplier;
		_searchPoints.Clear();
		if (_generator != null && SearchSpotCount > 0)
		{
			int effectiveSpots = Mathf.Clamp(Mathf.RoundToInt(SearchSpotCount * thoroughness), 1, SearchSpotCount + 3);
			int effectiveSteps = thoroughness >= 1.25f
				? SearchRadiusSteps + 1
				: (thoroughness <= 0.65f ? Mathf.Max(1, SearchRadiusSteps - 1) : SearchRadiusSteps);
			Vector3 preferredDir = _isPostLosSearch ? _lastKnownPlayerMoveDir : Vector3.Zero;
			List<Vector3> nearby = _generator.GetNearbySearchPoints(_currentInvestigatePos, effectiveSpots, effectiveSteps, preferredDir, includeCrawlspaces: true);
			for (int i = 0; i < nearby.Count; i++)
			{
				_searchPoints.Enqueue(nearby[i]);
			}
		}

		float spotPause = GetEffectiveSearchPauseDuration();
		CurrentState = NpcState.InvestigatingLook;
		_lookTimer = _searchPoints.Count > 0
			? (_isPostLosSearch ? spotPause * 0.55f : spotPause)
			: InvestigateLookDuration * Mathf.Clamp(thoroughness, 0.70f, 1.40f);
		_currentTargetLoudness = 0.0f;
	}

	private void MarkLightIgnored(ulong lightId)
	{
		if (_lightMemories.TryGetValue(lightId, out LightMemory mem))
		{
			mem.IgnoredUntil = _elapsedTime + LightIgnoreCooldown;
			mem.AttentionStartTime = -1.0f;
		}
		if (_investigatingLightId == lightId)
			_investigatingLightId = 0;
	}

	protected void SetPathTo(Vector3 targetWorldPos, bool prependCellCenter = false)
	{
		_path.Clear();
		_pathIndex = 0;
		_activePathGoal = targetWorldPos;
		_stuckTimer = 0.0f;
		_lastProgressPos = GlobalPosition;

		if (!prependCellCenter)
			_stuckRecoveryAttempts = 0;

		if (_generator != null)
		{
			List<Vector3> corridorPath = _generator.FindCorridorPath(GlobalPosition, targetWorldPos, allowCrawlspaces: ShouldAllowCrawlspacesInPath());
			if (prependCellCenter)
			{
				Vector3 cellCenter = _generator.GetCellCenterWorld(GlobalPosition);
				if (corridorPath.Count == 0 || corridorPath[0].DistanceTo(cellCenter) > 0.25f)
					_path.Add(cellCenter);
			}

			if (corridorPath.Count > 0)
			{
				_path.AddRange(corridorPath);
				return;
			}
		}

		// Fallback if no generator reference was supplied
		_path.Add(targetWorldPos);
	}

	protected void FollowPath(float dt, ref Vector3 vel, Action onArrived)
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

		bool isFinalWaypoint = _pathIndex >= _path.Count - 1;
		float reachRadius = isFinalWaypoint ? FinalWaypointReachRadius : WaypointReachRadius;

		if (toTarget.Length() <= reachRadius)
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
			Vector3 desiredDir = toTarget.Normalized();
			Vector3 steeredDir = ComputeSteeredMoveDir(desiredDir);
			float effectiveSpeed = GetEffectiveMoveSpeed(_activeMoveSpeed);
			vel.X = Mathf.Lerp(vel.X, steeredDir.X * effectiveSpeed, 11.0f * dt);
			vel.Z = Mathf.Lerp(vel.Z, steeredDir.Z * effectiveSpeed, 11.0f * dt);

			// Rotate smoothly to face our travel direction (-Z forward)
			float targetYaw = Mathf.Atan2(-steeredDir.X, -steeredDir.Z);
			Rotation = new Vector3(0.0f, Mathf.LerpAngle(Rotation.Y, targetYaw, TurnSpeed * dt), 0.0f);
		}
	}

	protected virtual bool ShouldAllowCrawlspacesInPath()
	{
		return CurrentState == NpcState.Chasing
			|| CurrentState == NpcState.Fleeing
			|| CurrentState == NpcState.Hiding
			|| CurrentState == NpcState.InvestigatingMove
			|| CurrentState == NpcState.SearchingMove
			|| CurrentState == NpcState.InvestigatingLook;
	}

	protected virtual NpcStance GetRoutineDesiredStance() => NpcStance.Standing;

	protected float GetEffectiveMoveSpeed(float standingSpeed) => CurrentStance switch
	{
		NpcStance.Prone => ProneSpeed,
		NpcStance.Crouching => CrouchSpeed,
		_ => standingSpeed
	};

	private float GetStanceProbeHeight() => Mathf.Clamp(_currentCapsuleHeight * 0.50f, 0.26f, 0.85f);

	// Dynamically transitions between Standing, Crouching, and Prone based on physical ceiling clearance,
	// upcoming crawlspace tiles, tactical chasing (following a crouching/prone player), and searching.
	private void UpdateStance(float dt)
	{
		NpcStance desired = DetermineDesiredStance();
		float overheadClearance = ProbeCeilingClearance(GlobalPosition, checkPerimeter: true);
		CurrentStance = ResolveStanceForClearance(desired, overheadClearance);
		ApplyStanceGeometry(dt, immediate: false, overheadClearance);
	}

	private void ApplyImmediateStanceForCurrentClearance()
	{
		float overheadClearance = ProbeCeilingClearance(GlobalPosition, checkPerimeter: true);
		NpcStance desired = GetRoutineDesiredStance();
		CurrentStance = ResolveStanceForClearance(desired, overheadClearance);
		ApplyStanceGeometry(0.0f, immediate: true, overheadClearance);
	}

	private NpcStance ResolveStanceForClearance(NpcStance desired, float overheadClearance)
	{
		bool inCrawlspace = _generator != null && _generator.IsCrawlspaceWorldPos(GlobalPosition);
		NpcStance resolved = desired;

		// Never rise into a low ceiling, crawlspace arch, or crawlspace tile
		if (resolved == NpcStance.Standing && (inCrawlspace || overheadClearance < StandingHeight + 0.12f))
		{
			resolved = overheadClearance < CrouchHeight + 0.12f ? NpcStance.Prone : NpcStance.Crouching;
		}
		else if (resolved == NpcStance.Crouching && overheadClearance < CrouchHeight + 0.12f)
		{
			resolved = NpcStance.Prone;
		}

		return resolved;
	}

	private void ApplyStanceGeometry(float dt, bool immediate, float overheadClearance)
	{
		float targetHeight = CurrentStance switch
		{
			NpcStance.Prone => ProneHeight,
			NpcStance.Crouching => CrouchHeight,
			_ => StandingHeight
		};
		float targetRadius = CurrentStance == NpcStance.Prone ? ProneRadius : StandingRadius;
		float t = immediate ? 1.0f : Mathf.Clamp(StanceLerpSpeed * dt, 0.0f, 1.0f);

		if (_capsuleShape != null && _collisionShape != null)
		{
			// Shrink faster when ducking into crawlspaces so fast chases don't wedge under low arches
			float heightLerp = immediate
				? 1.0f
				: Mathf.Clamp((targetHeight < _capsuleShape.Height ? StanceLerpSpeed * 2.4f : StanceLerpSpeed) * dt, 0.0f, 1.0f);

			_capsuleShape.Radius = immediate ? targetRadius : Mathf.Lerp(_capsuleShape.Radius, targetRadius, heightLerp);
			float minAllowedHeight = _capsuleShape.Radius * 2.0f + 0.02f;
			float desiredHeight = immediate ? targetHeight : Mathf.Lerp(_capsuleShape.Height, targetHeight, heightLerp);

			// Hard-clamp capsule height below overhead geometry so Jolt never depenetrates the NPC upward through a ceiling
			float maxSafeHeight = Mathf.Max(minAllowedHeight, overheadClearance - 0.08f);
			_capsuleShape.Height = Mathf.Clamp(desiredHeight, minAllowedHeight, maxSafeHeight);
			_currentCapsuleHeight = _capsuleShape.Height;
			_collisionShape.Position = new Vector3(0.0f, _capsuleShape.Height * 0.5f, 0.0f);
		}
		else
		{
			_currentCapsuleHeight = immediate ? targetHeight : Mathf.Lerp(_currentCapsuleHeight, targetHeight, t);
		}

		if (_torsoMesh != null)
		{
			Vector3 targetTorsoPos = CurrentStance switch
			{
				NpcStance.Prone => new Vector3(0.0f, 0.24f, 0.24f),
				NpcStance.Crouching => new Vector3(0.0f, _torsoBasePos.Y * 0.64f, 0.04f),
				_ => _torsoBasePos
			};
			Vector3 targetTorsoScale = CurrentStance switch
			{
				NpcStance.Prone => new Vector3(0.88f, 0.78f, 0.88f),
				NpcStance.Crouching => new Vector3(1.0f, 0.66f, 1.0f),
				_ => Vector3.One
			};
			float targetTorsoPitch = CurrentStance switch
			{
				NpcStance.Prone => -1.35f,
				NpcStance.Crouching => -0.28f,
				_ => 0.0f
			};
			_torsoMesh.Position = immediate ? targetTorsoPos : _torsoMesh.Position.Lerp(targetTorsoPos, t);
			_torsoMesh.Scale = immediate ? targetTorsoScale : _torsoMesh.Scale.Lerp(targetTorsoScale, t);
			Vector3 torsoRot = _torsoMesh.Rotation;
			torsoRot.X = immediate ? targetTorsoPitch : Mathf.Lerp(torsoRot.X, targetTorsoPitch, t);
			_torsoMesh.Rotation = torsoRot;
		}

		if (_head != null)
		{
			Vector3 targetHeadPos = CurrentStance switch
			{
				NpcStance.Prone => new Vector3(0.0f, ProneHeadY, -0.34f),
				NpcStance.Crouching => new Vector3(0.0f, CrouchHeadY, -0.10f),
				_ => _headBaseLocalPos
			};
			_head.Position = immediate ? targetHeadPos : _head.Position.Lerp(targetHeadPos, t);
		}

		if (_lanternHandAnchor != null)
		{
			Vector3 targetHandPos = CurrentStance switch
			{
				NpcStance.Prone => new Vector3(_handStandingLocalPos.X * 0.82f, ProneHandY, _handStandingLocalPos.Z - 0.24f),
				NpcStance.Crouching => new Vector3(_handStandingLocalPos.X * 0.92f, CrouchHandY, _handStandingLocalPos.Z - 0.08f),
				_ => _handStandingLocalPos
			};
			_lanternAnchorBaseLocalPos = immediate ? targetHandPos : _lanternAnchorBaseLocalPos.Lerp(targetHandPos, t);
		}
	}

	private NpcStance DetermineDesiredStance()
	{
		NpcStance desired = GetRoutineDesiredStance();

		// Probe ceiling clearance ahead along our heading (and travel direction) so the NPC ducks before hitting a low arch
		Vector3 forward = -GlobalTransform.Basis.Z;
		forward.Y = 0.0f;
		if (forward.LengthSquared() > 0.001f)
			forward = forward.Normalized();

		float nearAheadClearance = ProbeCeilingClearance(GlobalPosition + forward * 0.45f, checkPerimeter: false);
		float midAheadClearance = ProbeCeilingClearance(GlobalPosition + forward * 0.95f, checkPerimeter: false);
		float farAheadClearance = ProbeCeilingClearance(GlobalPosition + forward * 1.55f, checkPerimeter: false);
		float minAheadClearance = Mathf.Min(nearAheadClearance, Mathf.Min(midAheadClearance, farAheadClearance));

		Vector3 moveDir = new Vector3(Velocity.X, 0.0f, Velocity.Z);
		if (moveDir.LengthSquared() > 0.25f)
		{
			moveDir = moveDir.Normalized();
			if (moveDir.Dot(forward) < 0.85f)
			{
				minAheadClearance = Mathf.Min(minAheadClearance, ProbeCeilingClearance(GlobalPosition + moveDir * 0.70f, checkPerimeter: false));
			}
		}

		if (minAheadClearance < CrouchHeight + 0.12f)
			return NpcStance.Prone;
		if (minAheadClearance < StandingHeight + 0.12f && desired == NpcStance.Standing)
			desired = NpcStance.Crouching;

		// Proactively crouch when inside or about to enter a crawlspace tile
		bool inOrEnteringCrawlspace = false;
		if (_generator != null)
		{
			if (_generator.IsCrawlspaceWorldPos(GlobalPosition))
				inOrEnteringCrawlspace = true;
			else if (_pathIndex < _path.Count && _generator.IsCrawlspaceWorldPos(_path[_pathIndex]) && GlobalPosition.DistanceTo(_path[_pathIndex]) < _generator.TileSize * 1.15f)
				inOrEnteringCrawlspace = true;
		}
		if (inOrEnteringCrawlspace && desired == NpcStance.Standing)
			desired = NpcStance.Crouching;

		// Cultist ambush stalking: stay crouched and quiet while sneaking up on a target or disturbance
		if (IsAmbushStalking && desired == NpcStance.Standing)
		{
			desired = NpcStance.Crouching;
		}

		// Tactical chase stance: crouch to peer/pursue when the player drops low or dives into a crawlspace
		if (CurrentState == NpcState.Chasing && _player != null && IsInstanceValid(_player) && (_combatTarget == null || _combatTarget == _player))
		{
			float distToPlayer = GlobalPosition.DistanceTo(_player.GlobalPosition);
			bool playerInCrawlspace = _generator != null && _generator.IsCrawlspaceWorldPos(_player.GlobalPosition);
			if (_player.IsProne && (distToPlayer <= 4.2f || playerInCrawlspace))
			{
				// Drop prone if the player is right inside a tight crawlspace, otherwise crouch for fast pursuit
				desired = playerInCrawlspace && distToPlayer <= 3.5f ? NpcStance.Prone : NpcStance.Crouching;
			}
			else if (_player.IsCrouching && distToPlayer <= 4.0f && desired == NpcStance.Standing)
			{
				desired = NpcStance.Crouching;
			}
		}
		// Hiding stance: curl low into dark corners (crouch, or prone inside crawlspaces / high fear)
		else if (CurrentState == NpcState.Hiding && _hideArrived)
		{
			if (inOrEnteringCrawlspace || Fear >= FearFleeThreshold)
				return NpcStance.Prone;
			desired = NpcStance.Crouching;
		}
		// Tactical search stance: crouch when pausing to scan near a low tunnel or crawlspace
		else if ((CurrentState == NpcState.InvestigatingLook || CurrentState == NpcState.SearchingMove) && inOrEnteringCrawlspace && desired == NpcStance.Standing)
		{
			desired = NpcStance.Crouching;
		}

		return desired;
	}

	private float ProbeCeilingClearance(Vector3 floorWorldPos, bool checkPerimeter = true)
	{
		var spaceState = GetWorld3D()?.DirectSpaceState;
		if (spaceState == null)
			return StandingHeight + 1.0f;

		float baseY = GlobalPosition.Y;
		float maxProbe = StandingHeight + 0.28f;
		var exclude = new Godot.Collections.Array<Rid> { GetRid() };
		float minClearance = ProbeCeilingClearanceSingle(spaceState, floorWorldPos.X, floorWorldPos.Z, baseY, maxProbe, exclude);

		if (checkPerimeter)
		{
			float r = StandingRadius + 0.04f;
			minClearance = Mathf.Min(minClearance, ProbeCeilingClearanceSingle(spaceState, floorWorldPos.X + r, floorWorldPos.Z, baseY, maxProbe, exclude));
			minClearance = Mathf.Min(minClearance, ProbeCeilingClearanceSingle(spaceState, floorWorldPos.X - r, floorWorldPos.Z, baseY, maxProbe, exclude));
			minClearance = Mathf.Min(minClearance, ProbeCeilingClearanceSingle(spaceState, floorWorldPos.X, floorWorldPos.Z + r, baseY, maxProbe, exclude));
			minClearance = Mathf.Min(minClearance, ProbeCeilingClearanceSingle(spaceState, floorWorldPos.X, floorWorldPos.Z - r, baseY, maxProbe, exclude));
		}

		return minClearance;
	}

	private static float ProbeCeilingClearanceSingle(PhysicsDirectSpaceState3D spaceState, float worldX, float worldZ, float baseY, float maxProbe, Godot.Collections.Array<Rid> exclude)
	{
		Vector3 from = new Vector3(worldX, baseY + 0.14f, worldZ);
		Vector3 to = new Vector3(worldX, baseY + maxProbe, worldZ);
		var query = PhysicsRayQueryParameters3D.Create(from, to, 1);
		query.CollideWithAreas = false;
		query.HitFromInside = true;
		query.Exclude = exclude;

		var hit = spaceState.IntersectRay(query);
		if (hit.Count == 0)
			return maxProbe;

		Vector3 hitPos = (Vector3)hit["position"];
		return Mathf.Max(0.0f, hitPos.Y - baseY);
	}

	// Safety net: all catacomb floors lie on a single level at _generator.GlobalPosition.Y.
	// If Jolt depenetration ever ejects an NPC onto a crawlspace roof or below the floor, snap it back down.
	private void EnforceFloorBoundsSafety()
	{
		if (_generator == null)
			return;

		float floorBaseY = _generator.GlobalPosition.Y;
		if (GlobalPosition.Y <= floorBaseY + 0.65f && GlobalPosition.Y >= floorBaseY - 1.0f)
			return;

		Vector3 safePos = ResolveSafeFloorPosition(GlobalPosition, floorBaseY);
		GlobalPosition = safePos;
		Velocity = new Vector3(Velocity.X, 0.0f, Velocity.Z);
		ApplyImmediateStanceForCurrentClearance();
		_lastProgressPos = GlobalPosition;
		_stuckTimer = 0.0f;
	}

	// Probes downward from below crawlspace ceiling height so we always hit the true corridor floor, never the roof.
	private Vector3 ResolveSafeFloorPosition(Vector3 pos, float floorBaseY)
	{
		var spaceState = GetWorld3D()?.DirectSpaceState;
		if (spaceState != null)
		{
			Vector3 from = new Vector3(pos.X, floorBaseY + 0.45f, pos.Z);
			Vector3 to = new Vector3(pos.X, floorBaseY - 1.0f, pos.Z);
			var query = PhysicsRayQueryParameters3D.Create(from, to, 1);
			query.CollideWithAreas = false;
			query.HitFromInside = false;
			query.Exclude = new Godot.Collections.Array<Rid> { GetRid() };
			var hit = spaceState.IntersectRay(query);
			if (hit.Count > 0)
			{
				Vector3 hitPos = (Vector3)hit["position"];
				Vector3 hitNormal = (Vector3)hit["normal"];
				if (hitNormal.Y >= 0.65f && hitPos.Y <= floorBaseY + 0.40f)
				{
					return new Vector3(pos.X, hitPos.Y + 0.02f, pos.Z);
				}
			}
		}

		if (_generator != null)
		{
			Vector3 cellCenter = _generator.GetCellCenterWorld(pos);
			return new Vector3(cellCenter.X, floorBaseY + 0.08f, cellCenter.Z);
		}

		return new Vector3(pos.X, floorBaseY + 0.08f, pos.Z);
	}

	// Checks both left and right shoulder rays so the NPC doesn't try to sprint straight across a corner
	// when only a hairline eye-height ray can see the player.
	private bool HasClearBodyPathTo(Vector3 targetWorldPos)
	{
		Vector3 origin = GlobalPosition + Vector3.Up * GetStanceProbeHeight();
		Vector3 target = new Vector3(targetWorldPos.X, origin.Y, targetWorldPos.Z);
		Vector3 flat = target - origin;
		if (flat.LengthSquared() < 0.04f)
			return true;

		Vector3 right = flat.Normalized().Cross(Vector3.Up).Normalized();
		const float shoulderHalfWidth = 0.24f;
		return HasClearWorldRay(origin + right * shoulderHalfWidth, target + right * shoulderHalfWidth, _player)
			&& HasClearWorldRay(origin - right * shoulderHalfWidth, target - right * shoulderHalfWidth, _player);
	}

	// Lightweight whisker avoidance that nudges the NPC away from doorway jambs and corner walls
	// so its capsule slides cleanly around turns instead of catching on edges.
	private Vector3 ComputeSteeredMoveDir(Vector3 desiredDir)
	{
		var spaceState = GetWorld3D()?.DirectSpaceState;
		if (spaceState == null)
			return desiredDir;

		Vector3 origin = GlobalPosition + Vector3.Up * GetStanceProbeHeight();
		Vector3 right = new Vector3(-desiredDir.Z, 0.0f, desiredDir.X);
		var exclude = new Godot.Collections.Array<Rid> { GetRid() };
		if (_player != null && IsInstanceValid(_player))
			exclude.Add(_player.GetRid());

		float steerBias = 0.0f;
		const float diagDist = 0.65f;
		const float sideDist = 0.42f;

		Vector3 leftDiag = (desiredDir * 0.84f - right * 0.54f).Normalized();
		Vector3 rightDiag = (desiredDir * 0.84f + right * 0.54f).Normalized();
		Vector3 leftSide = (desiredDir * 0.34f - right * 0.94f).Normalized();
		Vector3 rightSide = (desiredDir * 0.34f + right * 0.94f).Normalized();

		float leftDiagFrac = ProbeWallFraction(spaceState, origin, leftDiag, diagDist, exclude);
		float rightDiagFrac = ProbeWallFraction(spaceState, origin, rightDiag, diagDist, exclude);
		float leftSideFrac = ProbeWallFraction(spaceState, origin, leftSide, sideDist, exclude);
		float rightSideFrac = ProbeWallFraction(spaceState, origin, rightSide, sideDist, exclude);

		if (leftDiagFrac < 1.0f) steerBias += (1.0f - leftDiagFrac) * 0.85f;
		if (rightDiagFrac < 1.0f) steerBias -= (1.0f - rightDiagFrac) * 0.85f;
		if (leftSideFrac < 1.0f) steerBias += (1.0f - leftSideFrac) * 0.55f;
		if (rightSideFrac < 1.0f) steerBias -= (1.0f - rightSideFrac) * 0.55f;

		// If a wall slide collision occurred on the previous physics step, also nudge along its tangent
		if (GetSlideCollisionCount() > 0)
		{
			for (int i = 0; i < GetSlideCollisionCount(); i++)
			{
				Vector3 normal = GetSlideCollision(i).GetNormal();
				normal.Y = 0.0f;
				if (normal.LengthSquared() > 0.25f)
				{
					steerBias += normal.Normalized().Dot(right) * 0.65f;
				}
			}
		}

		if (Mathf.Abs(steerBias) < 0.02f)
			return desiredDir;

		Vector3 combined = desiredDir + right * Mathf.Clamp(steerBias, -1.1f, 1.1f);
		combined.Y = 0.0f;
		return combined.LengthSquared() > 0.0001f ? combined.Normalized() : desiredDir;
	}

	private static float ProbeWallFraction(PhysicsDirectSpaceState3D spaceState, Vector3 origin, Vector3 dir, float dist, Godot.Collections.Array<Rid> exclude)
	{
		var query = PhysicsRayQueryParameters3D.Create(origin, origin + dir * dist, 1);
		query.CollideWithAreas = false;
		query.Exclude = exclude;
		var hit = spaceState.IntersectRay(query);
		if (hit.Count == 0)
			return 1.0f;

		Vector3 hitPos = (Vector3)hit["position"];
		return Mathf.Clamp(origin.DistanceTo(hitPos) / dist, 0.0f, 1.0f);
	}

	// Detects if the NPC snagged on a corner or physics prop and pulls it back to the current cell center
	private void UpdateStuckRecovery(float dt)
	{
		bool routineMoving = CurrentState == NpcState.Idle && IsRoutineMoving();
		bool shouldBeMoving = routineMoving
			|| CurrentState == NpcState.InvestigatingMove
			|| CurrentState == NpcState.SearchingMove
			|| (CurrentState == NpcState.Fleeing && !IsDesperate)
			|| (CurrentState == NpcState.Hiding && !_hideArrived)
			|| CurrentState == NpcState.Returning
			|| (CurrentState == NpcState.Chasing && GlobalPosition.DistanceTo(_lastKnownPlayerPos) > StopDistanceFromPlayer + 0.35f);

		if (!shouldBeMoving)
		{
			_stuckTimer = 0.0f;
			_stuckRecoveryAttempts = 0;
			_lastProgressPos = GlobalPosition;
			return;
		}

		Vector3 delta = GlobalPosition - _lastProgressPos;
		delta.Y = 0.0f;
		if (delta.Length() >= 0.16f)
		{
			_lastProgressPos = GlobalPosition;
			_stuckTimer = 0.0f;
			_stuckRecoveryAttempts = 0;
			return;
		}

		_stuckTimer += dt;
		if (_stuckTimer < 0.55f)
			return;

		_stuckTimer = 0.0f;
		_stuckRecoveryAttempts++;

		if (_stuckRecoveryAttempts <= 2)
		{
			Vector3 goal = CurrentState switch
			{
				NpcState.Idle => _activePathGoal,
				NpcState.Returning => _homePosition,
				NpcState.Chasing => _lastKnownPlayerPos,
				NpcState.Fleeing => _activePathGoal,
				NpcState.Hiding => _hideSpot,
				NpcState.SearchingMove => _activePathGoal,
				_ => _currentInvestigatePos
			};
			SetPathTo(goal, prependCellCenter: true);
			return;
		}

		// If a target spot is genuinely unreachable (e.g. wedged behind debris), wrap up cleanly instead of freezing
		_stuckRecoveryAttempts = 0;
		if (CurrentState == NpcState.Idle && routineMoving)
		{
			OnRoutineStuck();
		}
		else if (CurrentState == NpcState.InvestigatingMove)
		{
			BeginLocalAreaSearch();
		}
		else if (CurrentState == NpcState.SearchingMove)
		{
			CurrentState = NpcState.InvestigatingLook;
			_lookTimer = SearchSpotPauseDuration * 0.6f;
		}
		else if (CurrentState == NpcState.Fleeing)
		{
			PickFleeDestination();
		}
		else if (CurrentState == NpcState.Hiding)
		{
			_hideArrived = true;
			_hideCalmTimer = HideCalmDuration;
		}
		else if (CurrentState == NpcState.Returning)
		{
			OnReturnedHome();
		}
	}

	protected void SweepHead(float dt, float speed, float maxAngleDeg)
	{
		if (_head == null)
			return;

		float targetYaw = Mathf.Sin(_lookClock * speed) * Mathf.DegToRad(maxAngleDeg);
		Vector3 rot = _head.Rotation;
		rot.Y = Mathf.Lerp(rot.Y, targetYaw, 4.5f * dt);
		_head.Rotation = rot;
	}

	protected void CenterHead(float dt)
	{
		if (_head == null)
			return;

		Vector3 rot = _head.Rotation;
		rot.Y = Mathf.Lerp(rot.Y, 0.0f, 6.0f * dt);
		_head.Rotation = rot;
	}

	// Spawns a real physics RigidBody3D OilLantern inside the NPC's subtree (with TopLevel = true)
	// so it swings naturally from the NPC's hand while CollectExternalLights automatically skips it.
	protected virtual void SpawnCarriedLantern()
	{
		CarriedLanternScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/oil_lantern.tscn");
		if (CarriedLanternScene == null)
			return;

		if (CarriedLanternScene.Instantiate() is not OilLantern lantern)
			return;

		lantern.Name = "CarriedOilLantern";
		lantern.TopLevel = true;
		AddChild(lantern);
		lantern.ConfigureForNpcCarry();
		lantern.AddCollisionExceptionWith(this);

		Vector3 spawnPos = GetLanternAnchorWorldPos() - Vector3.Up * 0.125f;
		Transform3D xform = new Transform3D(Basis.Identity, spawnPos);
		lantern.GlobalTransform = xform;
		PhysicsServer3D.BodySetState(lantern.GetRid(), PhysicsServer3D.BodyState.Transform, xform);

		_carriedLantern = lantern;
		_lanternLight = lantern.LanternLight;
	}

	protected virtual void SetCarriedLightEnabled(bool enabled)
	{
		if (IsSimplifiedSimulation || (enabled && ShouldKeepLightOff()))
			enabled = false;
		if (_carriedLantern != null && IsInstanceValid(_carriedLantern))
			_carriedLantern.SetLightEnabled(enabled);
	}

	protected Vector3 GetLanternAnchorWorldPos()
	{
		return _lanternHandAnchor != null
			? _lanternHandAnchor.GlobalPosition
			: GlobalPosition + GlobalTransform.Basis * new Vector3(0.34f, 1.18f, -0.34f);
	}

	// Checks whether the player can see the NPC's carried lantern so volumetric fog froxels
	// don't bleed a warm glow through solid catacomb walls when fully occluded.
	protected virtual void UpdateLanternVisibilityToPlayer()
	{
		if (_lanternLight == null || !IsInstanceValid(_lanternLight) || _player == null || !IsInstanceValid(_player))
		{
			_isLanternVisibleToPlayer = false;
			return;
		}

		Node3D playerCam = _player.GetNodeOrNull<Node3D>("Head/Camera3D");
		Vector3 camPos = playerCam != null ? playerCam.GlobalPosition : _player.GlobalPosition + Vector3.Up * 0.55f;
		Vector3 lightPos = _lanternLight.GlobalPosition;

		if (camPos.DistanceTo(lightPos) > _lanternLight.OmniRange + 10.0f)
		{
			_isLanternVisibleToPlayer = false;
			return;
		}

		_isLanternVisibleToPlayer = HasClearWorldRay(camPos, lightPos, _player);
	}

	// Drives the physics-based lantern from its top handle so it swings like a pendulum as the NPC
	// walks, turns corners, and chases, while tinting slightly hotter as alertness builds.
	protected virtual void UpdateCarriedLantern(float dt)
	{
		if (_carriedLantern == null || !IsInstanceValid(_carriedLantern))
			return;

		float horizSpeed = new Vector2(Velocity.X, Velocity.Z).Length();
		if (_lanternHandAnchor != null)
		{
			// Natural arm stride bob so the hanging lantern sways rhythmically while stalking
			_lanternBobPhase += dt * (horizSpeed > 0.2f ? horizSpeed * 2.4f : 1.4f);
			float bobY = horizSpeed > 0.2f ? Mathf.Sin(_lanternBobPhase) * 0.045f : Mathf.Sin(_lanternBobPhase) * 0.008f;
			float bobZ = horizSpeed > 0.2f ? Mathf.Cos(_lanternBobPhase * 0.5f) * 0.055f : 0.0f;
			_lanternHandAnchor.Position = _lanternAnchorBaseLocalPos + new Vector3(0.0f, bobY, bobZ);
		}

		Vector3 targetHandlePos = GetLanternAnchorWorldPos();
		targetHandlePos.Y = Mathf.Max(targetHandlePos.Y, GlobalPosition.Y + 0.30f);
		Vector3 handleOffset = _carriedLantern.GlobalTransform.Basis.Y * 0.125f;
		Vector3 currentHandlePos = _carriedLantern.GlobalPosition + handleOffset;

		// Safety snap if the lantern ever snags behind a tight doorway jamb
		if (currentHandlePos.DistanceTo(targetHandlePos) > LanternMaxSnapDistance)
		{
			Transform3D recovered = new Transform3D(Basis.Identity, targetHandlePos - Vector3.Up * 0.125f);
			_carriedLantern.GlobalTransform = recovered;
			PhysicsServer3D.BodySetState(_carriedLantern.GetRid(), PhysicsServer3D.BodyState.Transform, recovered);
			PhysicsServer3D.BodySetState(_carriedLantern.GetRid(), PhysicsServer3D.BodyState.LinearVelocity, Velocity);
			PhysicsServer3D.BodySetState(_carriedLantern.GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
		}
		else
		{
			Vector3 toAnchor = targetHandlePos - currentHandlePos;
			Vector3 relVel = _carriedLantern.LinearVelocity - Velocity;
			float mass = Mathf.Max(_carriedLantern.Mass, 0.1f);
			Vector3 force = (toAnchor * LanternHandleStiffness - relVel * LanternHandleDamping + Vector3.Up * 9.8f) * mass;
			if (force.Length() > 140.0f)
				force = force.Normalized() * 140.0f;
			_carriedLantern.ApplyForce(force, handleOffset);
		}

		float alertnessTint = Mathf.Clamp((_alertness - 1.0f) * 0.45f, 0.0f, 0.35f);
		float alertT = (CurrentState == NpcState.Chasing || IsDesperate) ? 1.0f : Mathf.Clamp(Mathf.Max(_detectionLevel, alertnessTint), 0.0f, 0.85f);
		Color targetColor = LanternIdleColor.Lerp(LanternAlertColor, alertT);
		_carriedLantern.ColorTintOverride = _carriedLantern.ColorTintOverride.Lerp(targetColor, 6.0f * dt);

		float targetFogScale = _isLanternVisibleToPlayer ? 1.0f : 0.0f;
		_carriedLantern.VolumetricFogEnergyScale = Mathf.Lerp(_carriedLantern.VolumetricFogEnergyScale, targetFogScale, 10.0f * dt);
	}

	// Emits heavier, lower-pitched footsteps through AcousticSystem so the player can hear
	// the NPC approaching around corners or muffled behind stone walls
	private void UpdateFootsteps(float dt)
	{
		if (!IsOnFloor() || FootstepSound == null)
			return;

		float horizSpeed = new Vector2(Velocity.X, Velocity.Z).Length();
		if (horizSpeed < 0.2f)
			return;

		float effectiveStride = CurrentStance switch
		{
			NpcStance.Prone => StrideDistance * 0.52f,
			NpcStance.Crouching => StrideDistance * 0.72f,
			_ => StrideDistance
		};

		_stepDistanceAccum += horizSpeed * dt;
		if (_stepDistanceAccum < effectiveStride)
			return;

		_stepDistanceAccum = 0.0f;
		bool urgent = _activeMoveSpeed >= AlertSpeed - 0.1f;

		float hideScale = CurrentState == NpcState.Hiding ? 0.72f : 1.0f;
		float loudness = (CurrentStance switch
		{
			NpcStance.Prone => 0.24f,
			NpcStance.Crouching => urgent ? 0.45f : 0.32f,
			_ => urgent ? 0.85f : 0.55f
		}) * hideScale;
		float range = (CurrentStance switch
		{
			NpcStance.Prone => 8.5f,
			NpcStance.Crouching => urgent ? 13.0f : 10.5f,
			_ => urgent ? 20.0f : 15.0f
		}) * hideScale;
		float dbOffset = CurrentStance switch
		{
			NpcStance.Prone => -8.5f,
			NpcStance.Crouching => -6.0f,
			_ => urgent ? -1.5f : -3.5f
		};

		AcousticSystem.Instance?.EmitSound(
			GlobalPosition,
			loudness,
			range,
			AcousticSoundType.Footstep,
			this,
			FootstepSound,
			CurrentStance == NpcStance.Prone ? 0.64f : 0.74f,
			CurrentStance == NpcStance.Prone ? 0.74f : 0.86f,
			dbOffset
		);
	}

	// =========================================================================
	// Distant Simplified AI Simulation (> SimplifiedAiChunkDistance chunks)
	// =========================================================================

	private void EnterSimplifiedSimulation()
	{
		if (IsSimplifiedSimulation)
			return;

		IsSimplifiedSimulation = true;
		_simplifiedTickAccum = _simRng.RandfRange(0.0f, SimplifiedAiTickInterval);
		_simplifiedInteractionCooldown = _simRng.RandfRange(0.5f, 2.0f);
		_simplifiedRetreatTimer = 0.0f;

		if (!_hasSavedCollision)
		{
			_savedCollisionLayer = CollisionLayer;
			_savedCollisionMask = CollisionMask;
			_hasSavedCollision = true;
		}

		CollisionLayer = 0;
		CollisionMask = 0;
		Velocity = Vector3.Zero;
		Visible = false;

		// Clear transient close-range combat/sense state
		_combatTarget = null;
		_fleeThreat = null;
		_hideThreat = null;
		_pendingAttackTarget = null;
		_attackAnimTimer = 0.0f;
		_attackStrikeApplied = false;
		_searchPoints.Clear();
		_isPostLosSearch = false;
		_postLosPriorityTimer = 0.0f;
		HasLineOfSightToPlayer = false;
		_detectionLevel = 0.0f;
		_ambushSprung = false;

		if (CurrentState != NpcState.Idle && CurrentState != NpcState.Returning)
		{
			CurrentState = NpcState.Idle;
		}

		if (_rightHand != null && IsInstanceValid(_rightHand))
			_rightHand.SetActive(false);
		if (_leftHand != null && IsInstanceValid(_leftHand))
			_leftHand.SetActive(false);

		Knife equippedKnife = GetEquippedKnife();
		if (equippedKnife != null && IsInstanceValid(equippedKnife))
			equippedKnife.Visible = false;

		OnSetCarriedLightSimplified(true);
		OnEnterSimplifiedSimulation();
	}

	private void ExitSimplifiedSimulation()
	{
		if (!IsSimplifiedSimulation)
			return;

		IsSimplifiedSimulation = false;
		_simplifiedRetreatTimer = 0.0f;
		_lodCheckTimer = 0.40f;

		// Snap cleanly to the true floor (probing from below crawlspace ceiling height) and fit capsule
		// to overhead clearance BEFORE re-enabling CharacterBody3D collisions.
		float floorBaseY = _generator != null ? _generator.GlobalPosition.Y : GlobalPosition.Y;
		GlobalPosition = ResolveSafeFloorPosition(GlobalPosition, floorBaseY);
		ApplyImmediateStanceForCurrentClearance();

		if (_hasSavedCollision)
		{
			CollisionLayer = _savedCollisionLayer;
			CollisionMask = _savedCollisionMask;
		}

		Velocity = Vector3.Zero;
		Visible = true;
		_lastProgressPos = GlobalPosition;
		_stuckTimer = 0.0f;
		_stuckRecoveryAttempts = 0;

		OnSetCarriedLightSimplified(false);

		if (_rightHand != null && IsInstanceValid(_rightHand))
		{
			_rightHand.SetActive(true);
			_rightHand.TeleportTo(GetLanternAnchorWorldPos(), Vector3.Zero);
		}
		if (_leftHand != null && IsInstanceValid(_leftHand))
		{
			_leftHand.SetActive(true);
			Vector3 leftRestLocal = new Vector3(-_lanternAnchorBaseLocalPos.X, _lanternAnchorBaseLocalPos.Y - 0.04f, _lanternAnchorBaseLocalPos.Z + 0.06f);
			_leftHand.TeleportTo(ToGlobal(leftRestLocal), Vector3.Zero);
		}

		Knife equippedKnife = GetEquippedKnife();
		if (equippedKnife != null && IsInstanceValid(equippedKnife))
			equippedKnife.Visible = true;

		OnExitSimplifiedSimulation();
	}

	protected virtual void OnEnterSimplifiedSimulation() { }

	protected virtual void OnExitSimplifiedSimulation() { }

	protected virtual void OnSetCarriedLightSimplified(bool simplified)
	{
		if (_carriedLantern == null || !IsInstanceValid(_carriedLantern))
			return;

		if (simplified)
		{
			if (!_hasSavedLanternCollision)
			{
				_savedLanternLayer = _carriedLantern.CollisionLayer;
				_savedLanternMask = _carriedLantern.CollisionMask;
				_hasSavedLanternCollision = true;
			}
			_carriedLantern.SetLightEnabled(false);
			_carriedLantern.Visible = false;
			_carriedLantern.Freeze = true;
			_carriedLantern.LinearVelocity = Vector3.Zero;
			_carriedLantern.AngularVelocity = Vector3.Zero;
			_carriedLantern.CollisionLayer = 0;
			_carriedLantern.CollisionMask = 0;
		}
		else
		{
			if (_hasSavedLanternCollision)
			{
				_carriedLantern.CollisionLayer = _savedLanternLayer;
				_carriedLantern.CollisionMask = _savedLanternMask;
			}
			Vector3 spawnPos = GetLanternAnchorWorldPos() - Vector3.Up * 0.125f;
			Transform3D xform = new Transform3D(Basis.Identity, spawnPos);
			_carriedLantern.GlobalTransform = xform;
			PhysicsServer3D.BodySetState(_carriedLantern.GetRid(), PhysicsServer3D.BodyState.Transform, xform);
			PhysicsServer3D.BodySetState(_carriedLantern.GetRid(), PhysicsServer3D.BodyState.LinearVelocity, Vector3.Zero);
			PhysicsServer3D.BodySetState(_carriedLantern.GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
			_carriedLantern.Visible = true;
			_carriedLantern.Freeze = false;
			_carriedLantern.SetLightEnabled(!ShouldKeepLightOff() && CurrentState != NpcState.Hiding);
		}
	}

	private void StepSimplifiedSimulation(float simDt)
	{
		if (IsDead)
			return;

		if (_retargetTimer > 0.0f)
			_retargetTimer = Mathf.Max(0.0f, _retargetTimer - simDt);
		if (_meleeCooldownTimer > 0.0f)
			_meleeCooldownTimer = Mathf.Max(0.0f, _meleeCooldownTimer - simDt);

		UpdateFear(simDt);
		UpdateAlertness(simDt);

		if (_simplifiedRetreatTimer > 0.0f)
		{
			_simplifiedRetreatTimer = Mathf.Max(0.0f, _simplifiedRetreatTimer - simDt);
			AdvanceAlongPathSimplified(simDt, FleeSpeed, onArrived: () =>
			{
				_simplifiedRetreatTimer = 0.0f;
				CurrentState = NpcState.Idle;
			});
			if (_simplifiedRetreatTimer <= 0.0f)
			{
				CurrentState = NpcState.Idle;
			}
		}
		else
		{
			StepSimplifiedBehavior(simDt);
		}

		if (IsDead)
			return;

		_simplifiedInteractionCooldown -= simDt;
		if (_simplifiedInteractionCooldown <= 0.0f)
		{
			_simplifiedInteractionCooldown = 1.5f;
			StepSimplifiedNpcInteractions();
		}
	}

	protected virtual void StepSimplifiedBehavior(float simDt)
	{
		if (CurrentState == NpcState.Returning)
		{
			AdvanceAlongPathSimplified(simDt, WalkSpeed, OnReturnedHome);
		}
	}

	// Pure kinematic corridor-waypoint advancement with zero physics queries or MoveAndSlide.
	protected void AdvanceAlongPathSimplified(float simDt, float speed, Action onArrived)
	{
		if (_pathIndex >= _path.Count)
		{
			onArrived?.Invoke();
			return;
		}

		float remainingDist = Mathf.Max(0.2f, speed) * simDt;
		Vector3 pos = GlobalPosition;
		Vector3 lastMoveDir = Vector3.Zero;

		while (remainingDist > 0.001f && _pathIndex < _path.Count)
		{
			Vector3 target = _path[_pathIndex];
			Vector3 delta = target - pos;
			delta.Y = 0.0f;
			float dist = delta.Length();

			if (dist <= remainingDist)
			{
				if (dist > 0.001f)
					lastMoveDir = delta / dist;
				pos = new Vector3(target.X, pos.Y, target.Z);
				remainingDist -= dist;
				_pathIndex++;
			}
			else
			{
				Vector3 dir = delta / dist;
				pos += dir * remainingDist;
				lastMoveDir = dir;
				remainingDist = 0.0f;
			}
		}

		GlobalPosition = pos;
		if (lastMoveDir.LengthSquared() > 0.001f)
		{
			Rotation = new Vector3(0.0f, Mathf.Atan2(-lastMoveDir.X, -lastMoveDir.Z), 0.0f);
		}

		if (_pathIndex >= _path.Count)
		{
			onArrived?.Invoke();
		}
	}

	protected void BeginSimplifiedRetreatFrom(Vector3 threatPos)
	{
		_simplifiedRetreatTimer = Mathf.Max(_simplifiedRetreatTimer, 5.5f);
		CurrentState = NpcState.Fleeing;
		Vector3 fleeGoal = _generator != null
			? _generator.GetFleePointAwayFrom(GlobalPosition, threatPos)
			: GlobalPosition + (GlobalPosition - threatPos).Normalized() * 10.0f;
		_activeMoveSpeed = FleeSpeed;
		SetPathTo(fleeGoal);
	}

	private void ApplySimplifiedDamage(float amount, NoiseInvestigator attacker)
	{
		if (IsDead || amount <= 0.0f)
			return;

		CurrentHealth = Mathf.Max(0.0f, CurrentHealth - amount);
		float healthInjury = (1.0f - HealthNormalized) * 0.45f;
		Injury = Mathf.Clamp(Mathf.Max(Injury + 0.14f, healthInjury), 0.0f, 1.0f);
		_fearTrauma = Mathf.Clamp(_fearTrauma + 0.22f, 0.0f, 0.85f);
		Fear = ComputeFear();
		AddAlertness(0.35f);

		if (CurrentHealth <= 0.0f)
		{
			IsDead = true;
			OnDefeated();
			return;
		}

		if (ShouldFleeFromThreats && attacker != null && IsInstanceValid(attacker))
		{
			BeginSimplifiedRetreatFrom(attacker.GlobalPosition);
		}
	}

	// Resolves nearby distant NPC-to-NPC encounters using lightweight proximity & faction rules
	// instead of scene-tree traversal, vision raycasts, or physics melee strikes.
	private void StepSimplifiedNpcInteractions()
	{
		IReadOnlyList<NoiseInvestigator> allNpcs = NpcFactionCoordinator.GetAllLiveNpcs();
		float radiusSq = DistantInteractionRadius * DistantInteractionRadius;

		for (int i = allNpcs.Count - 1; i >= 0; i--)
		{
			if (i >= allNpcs.Count)
				continue;
			NoiseInvestigator other = allNpcs[i];
			if (other == null || other == this || !IsInstanceValid(other) || other.IsDead || !other.IsSimplifiedSimulation)
				continue;

			if (GlobalPosition.DistanceSquaredTo(other.GlobalPosition) > radiusSq)
				continue;

			if (NpcFactionCoordinator.IsFriendly(this, other))
				continue;

			if (!NpcFactionCoordinator.CanResolveDistantPairEncounter(this, other, cooldownSeconds: 4.0))
				continue;

			bool selfHostile = NpcFactionCoordinator.IsHostileToNpc(this, other);
			bool otherHostile = NpcFactionCoordinator.IsHostileToNpc(other, this);
			bool selfAvoids = NpcFactionCoordinator.ShouldAvoidNpc(this, other);
			bool otherAvoids = NpcFactionCoordinator.ShouldAvoidNpc(other, this);

			// Two non-hostile groups (e.g. separate Cataphile squads): either pass by quietly or both peel off
			if (!selfHostile && !otherHostile)
			{
				if (selfAvoids)
					BeginSimplifiedRetreatFrom(other.GlobalPosition);
				if (otherAvoids)
					other.BeginSimplifiedRetreatFrom(GlobalPosition);
				continue;
			}

			// One hostile vs. one avoidant (e.g. Police/Cultist crossing paths with a Cataphile)
			if (selfHostile && otherAvoids)
			{
				AddAlertness(0.25f);
				other.BeginSimplifiedRetreatFrom(GlobalPosition);
				if (_simRng.Randf() < 0.35f)
					other.ApplySimplifiedDamage(MeleeDamage * 0.55f, this);
				continue;
			}

			if (otherHostile && selfAvoids)
			{
				other.AddAlertness(0.25f);
				BeginSimplifiedRetreatFrom(other.GlobalPosition);
				if (_simRng.Randf() < 0.35f)
					ApplySimplifiedDamage(other.MeleeDamage * 0.55f, other);
				continue;
			}

			// Hostile-vs-hostile abstract skirmish (e.g. Police vs. Cultist)
			if (selfHostile && otherHostile)
			{
				float selfKnifeMult = GetEquippedKnife() != null ? 1.25f : 1.0f;
				float otherKnifeMult = other.GetEquippedKnife() != null ? 1.25f : 1.0f;
				float dmgToOther = MeleeDamage * selfKnifeMult * _simRng.RandfRange(0.45f, 0.85f);
				float dmgToSelf = other.MeleeDamage * otherKnifeMult * _simRng.RandfRange(0.45f, 0.85f);

				other.ApplySimplifiedDamage(dmgToOther, this);
				if (!other.IsDead)
					ApplySimplifiedDamage(dmgToSelf, other);
				if (IsDead)
					return;
			}
		}
	}
}
