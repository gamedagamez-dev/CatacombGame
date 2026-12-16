using Godot;
using System;
using System.Collections.Generic;

// Survival-driven catacomb stalker extending NoiseInvestigator with full needs depletion,
// dynamic scavenging, a satchel inventory, a physical home stash, and value-based gear evaluation.
// Keeps the exact acoustic, stealth-vision, and light-detection senses of NoiseInvestigator while
// patrolling, resting at home, foraging for food/water/fuel, and upgrading its carried light source.
public partial class SurvivalInvestigator : NoiseInvestigator
{
	public enum SurvivalRoutine
	{
		AtHome,
		Resting,
		Patrolling,
		Scavenging,
		MovingToItem,
		ReturningHomeToStash,
		FollowSquadLeader
	}

	private sealed class ItemPhysicsSnapshot
	{
		public uint CollisionLayer;
		public uint CollisionMask;
		public float LinearDamp;
		public float AngularDamp;
		public Node OriginalWorldParent;
	}

	[ExportGroup("Survival Needs Depletion")]
	[Export] public float HungerDrainPerSecond = 0.0018f;
	[Export] public float ThirstDrainPerSecond = 0.0024f;
	[Export] public float FatigueDrainPerSecond = 0.0020f;
	[Export] public float ActiveDrainMultiplier = 1.45f;     // Moving/patrolling/scavenging drains faster
	[Export] public float ChaseDrainMultiplier = 2.10f;      // Chasing/investigating burns energy fastest
	[Export] public float RestFatigueRecoveryPerSecond = 0.028f;
	[Export] public float HungerConsumeThreshold = 0.55f;
	[Export] public float ThirstConsumeThreshold = 0.50f;
	[Export] public float FatigueRestThreshold = 0.72f;
	[Export] public float FatigueRestDoneThreshold = 0.16f;
	[Export] public float InjuryHealThreshold = 0.25f;
	[Export] public float LightRefuelThreshold = 0.35f;

	[ExportGroup("Routines & Timers")]
	[Export] public float HomeIdleMinSeconds = 5.0f;
	[Export] public float HomeIdleMaxSeconds = 11.0f;
	[Export] public float PatrolPauseDuration = 2.4f;
	[Export] public int MinPatrolLegs = 2;
	[Export] public int MaxPatrolLegs = 4;
	[Export] public int MaxScavengeLegs = 5;
	[Export] public float PatrolChanceWhenSupplied = 0.65f;
	[Export] public float HomeRadius = 2.6f;

	[ExportGroup("Inventory, Stash & Item Values")]
	[Export] public int SatchelCapacity = 6;
	[Export] public int MaxPatrolCarryItems = 2;             // Anti-hoarding cap while out on patrol
	[Export] public int PatrolOpportunisticMinValue = 55;    // Only grab high-value items while patrolling
	[Export] public int MaxStashPerSupplyCategory = 3;       // Prevents hoarding endless duplicates at home
	[Export] public float ItemScanInterval = 0.45f;
	[Export] public float ItemVisionRange = 9.5f;
	[Export] public float ItemPickupRange = 1.45f;
	[Export] public float StashRingRadius = 1.15f;
	[Export] public bool DebugPrintSurvival = false;

	[ExportGroup("Carried Flashlight Physics")]
	[Export] public float FlashlightPositionStiffness = 140.0f;
	[Export] public float FlashlightPositionDamping = 18.0f;
	[Export] public float FlashlightRotationStiffness = 48.0f;
	[Export] public float FlashlightRotationDamping = 10.0f;

	[ExportGroup("Faction Gear")]
	[Export] public PackedScene CarriedFlashlightScene;
	[Export] public PackedScene StarterKnifeScene;

	public SurvivalRoutine CurrentRoutine { get; private set; } = SurvivalRoutine.AtHome;
	public int SatchelCount => _satchel.Count;
	public int HomeStashCount => _homeStash.Count;
	public RigidBody3D ActiveLightBody => (RigidBody3D)_carriedFlashlight ?? _carriedLantern;

	private Node3D _satchelRoot;
	private readonly List<RigidBody3D> _satchel = new();
	private readonly List<RigidBody3D> _homeStash = new();
	private readonly Dictionary<ulong, ItemPhysicsSnapshot> _physicsSnapshots = new();
	private readonly Dictionary<ulong, float> _ignoredWorldItemsUntil = new();
	private readonly RandomNumberGenerator _rng = new();

	private Flashlight _carriedFlashlight;
	private SpotLight3D _flashlightSpot;
	private uint _savedFlashlightLayer;
	private uint _savedFlashlightMask;
	private bool _hasSavedFlashlightCollision;

	private float _homeDecisionTimer;
	private float _patrolPauseTimer;
	private float _itemScanTimer;
	private float _needsActionTimer;
	private float _followRepathTimer;
	private int _remainingLegs;
	private RigidBody3D _targetPickupItem;
	private SurvivalRoutine _routineBeforePickup = SurvivalRoutine.Patrolling;
	private int _stashSlotCursor;

	public SurvivalInvestigator()
	{
		EnemyType = NpcArchetype.Scavenger;
	}

	public override void _Ready()
	{
		_rng.Randomize();
		_satchelRoot = new Node3D { Name = "NpcSatchel" };
		AddChild(_satchelRoot);

		ApplyFactionProfile();
		ApplyArchetypeModifiers();

		base._Ready();

		if (Faction == NpcFaction.Police)
		{
			SpawnStarterFactionKnife();
		}

		_homeDecisionTimer = _rng.RandfRange(HomeIdleMinSeconds * 0.45f, HomeIdleMaxSeconds);
		CurrentRoutine = SurvivalRoutine.AtHome;
		SetActivity(NpcActivity.Idle);
	}

	private void ApplyFactionProfile()
	{
		switch (Faction)
		{
			case NpcFaction.Cultist:
				HasDarkVision = true;
				PreferLightsOff = true;
				PreferAmbushApproach = true;
				AmbushTriggerDistance = 3.4f;
				BaseAwareness = 1.15f;
				MinPatrolLegs = 1;
				MaxPatrolLegs = 2;
				MaxScavengeLegs = 3;
				PatrolChanceWhenSupplied = 0.28f;
				HomeIdleMinSeconds = 9.0f;
				HomeIdleMaxSeconds = 18.0f;
				break;

			case NpcFaction.Cataphile:
				HasDarkVision = false;
				PreferLightsOff = false;
				PreferAmbushApproach = false;
				BaseAwareness = 0.85f;
				MinPatrolLegs = 3;
				MaxPatrolLegs = 6;
				MaxScavengeLegs = 6;
				PatrolChanceWhenSupplied = 0.65f;
				HomeIdleMinSeconds = 3.0f;
				HomeIdleMaxSeconds = 7.0f;
				break;

			case NpcFaction.Police:
				HasDarkVision = false;
				PreferLightsOff = false;
				PreferAmbushApproach = false;
				BaseAwareness = 1.38f;
				WalkSpeed = 3.9f;
				AlertSpeed = 5.0f;
				ChaseSpeed = 6.2f;
				LosMemorySeconds = 2.6f;
				PostLosSearchPriorityDuration = 16.0f;
				SearchSpotCount = 5;
				SearchRadiusSteps = 3;
				MinPatrolLegs = 5;
				MaxPatrolLegs = 9;
				MaxScavengeLegs = 4;
				PatrolChanceWhenSupplied = 0.88f;
				HomeIdleMinSeconds = 2.5f;
				HomeIdleMaxSeconds = 5.5f;
				break;
		}
	}

	// Layers the NPC's individual sub-archetype (Stalker, Scavenger, Timid, Hunter) on top of
	// its faction profile so members of the same faction have distinct personalities and strengths.
	private void ApplyArchetypeModifiers()
	{
		switch (EnemyType)
		{
			case NpcArchetype.Stalker:
				BaseAwareness = Mathf.Clamp(BaseAwareness * 1.08f, MinAwareness, MaxAwareness);
				LosMemorySeconds += 0.6f;
				SearchSpotCount += 1;
				CrouchSpeed *= 1.12f;
				AmbushTriggerDistance = Mathf.Max(AmbushTriggerDistance, 3.6f);
				break;

			case NpcArchetype.Scavenger:
				ItemVisionRange *= 1.25f;
				MaxPatrolCarryItems += 2;
				PatrolOpportunisticMinValue = Mathf.Max(20, PatrolOpportunisticMinValue - 20);
				MaxScavengeLegs += 2;
				PatrolChanceWhenSupplied = Mathf.Clamp(PatrolChanceWhenSupplied * 0.65f, 0.15f, 0.95f);
				break;

			case NpcArchetype.Timid:
				BaseAwareness = Mathf.Clamp(BaseAwareness * 0.92f, MinAwareness, MaxAwareness);
				FleeSpeed *= 1.12f;
				HideCalmDuration += 3.5f;
				HidePanicDistance += 0.8f;
				PatrolChanceWhenSupplied = Mathf.Clamp(PatrolChanceWhenSupplied * 0.75f, 0.15f, 0.95f);
				break;

			case NpcArchetype.Hunter:
				BaseAwareness = Mathf.Clamp(BaseAwareness * 1.12f, MinAwareness, MaxAwareness);
				AlertSpeed *= 1.06f;
				ChaseSpeed *= 1.08f;
				MeleeDamage *= 1.15f;
				SearchSpotCount += 1;
				PostLosSearchPriorityDuration += 4.0f;
				PatrolChanceWhenSupplied = Mathf.Clamp(PatrolChanceWhenSupplied + 0.15f, 0.15f, 0.95f);
				break;
		}
	}

	private void SpawnStarterFactionKnife()
	{
		StarterKnifeScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/knife.tscn");
		if (StarterKnifeScene == null)
			return;

		if (StarterKnifeScene.Instantiate() is not Knife knife)
			return;

		knife.Name = "PoliceStarterKnife";
		RecordDefaultSnapshot(knife);
		StowInSatchel(knife);
	}

	// Spawns a faction-appropriate starter light: Police & Cataphiles start with Flashlights,
	// while Cultists strictly use OilLanterns (kept off whenever possible).
	protected override void SpawnCarriedLantern()
	{
		if (Faction == NpcFaction.Police || Faction == NpcFaction.Cataphile)
		{
			CarriedFlashlightScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/flashlight.tscn");
			if (CarriedFlashlightScene != null && CarriedFlashlightScene.Instantiate() is Flashlight flashlight)
			{
				flashlight.Name = "CarriedFlashlight";
				RecordDefaultSnapshot(flashlight);
				EquipLightSource(flashlight);
				return;
			}
		}

		CarriedLanternScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/oil_lantern.tscn");
		if (CarriedLanternScene == null)
			return;

		if (CarriedLanternScene.Instantiate() is not OilLantern lantern)
			return;

		lantern.Name = "CarriedOilLantern";
		RecordDefaultSnapshot(lantern);
		EquipLightSource(lantern);
	}

	protected override void OnDisturbanceStarted()
	{
		// Immediately wake up from rest or break off an item detour when investigating, chasing, or hiding
		_targetPickupItem = null;
		if (CurrentRoutine == SurvivalRoutine.Resting)
		{
			CurrentRoutine = SurvivalRoutine.AtHome;
		}

		if (CurrentState == NpcState.Hiding)
		{
			SetCarriedLightEnabled(false);
			SetActivity(NpcActivity.Idle);
			return;
		}

		SetCarriedLightEnabled(!ShouldKeepLightOff());
		SetActivity(CurrentState == NpcState.Chasing ? NpcActivity.Hunting : NpcActivity.Patrolling);
	}

	protected override void OnSearchComplete()
	{
		// Cataphile followers rejoin their traveling group after hiding or checking a sound
		if (Faction == NpcFaction.Cataphile && NpcFactionCoordinator.GetSquadLeader(SquadId) != this)
		{
			CurrentState = NpcState.Idle;
			BeginFollowingSquadLeader();
			return;
		}

		// If carrying loot or tired/low on needs, head home; otherwise resume patrolling/scavenging naturally
		if (ShouldReturnHomeNow())
		{
			CurrentState = NpcState.Idle;
			BeginReturningHomeToStash();
		}
		else
		{
			CurrentState = NpcState.Idle;
			if (CurrentRoutine == SurvivalRoutine.Patrolling || CurrentRoutine == SurvivalRoutine.Scavenging)
			{
				PickNextRoamWaypoint();
			}
			else
			{
				BeginReturningHomeToStash();
			}
		}
	}

	protected override void OnReturnedHome()
	{
		CurrentState = NpcState.Idle;
		ArriveAtHome();
	}

	protected override bool IsRoutineMoving()
	{
		return CurrentRoutine == SurvivalRoutine.Patrolling
			|| CurrentRoutine == SurvivalRoutine.Scavenging
			|| CurrentRoutine == SurvivalRoutine.MovingToItem
			|| CurrentRoutine == SurvivalRoutine.ReturningHomeToStash
			|| CurrentRoutine == SurvivalRoutine.FollowSquadLeader;
	}

	protected override bool ShouldAllowCrawlspacesInPath()
	{
		return CurrentRoutine == SurvivalRoutine.Scavenging
			|| CurrentRoutine == SurvivalRoutine.MovingToItem
			|| base.ShouldAllowCrawlspacesInPath();
	}

	protected override NpcStance GetRoutineDesiredStance()
	{
		if (CurrentRoutine == SurvivalRoutine.Resting)
			return NpcStance.Crouching;

		if (CurrentRoutine == SurvivalRoutine.MovingToItem && _targetPickupItem != null && IsInstanceValid(_targetPickupItem))
		{
			if (GlobalPosition.DistanceTo(_targetPickupItem.GlobalPosition) <= 2.2f)
				return NpcStance.Crouching;
		}

		if (CurrentRoutine == SurvivalRoutine.Scavenging && _patrolPauseTimer > 0.0f)
			return NpcStance.Crouching;

		return NpcStance.Standing;
	}

	protected override void OnRoutineStuck()
	{
		if (CurrentRoutine == SurvivalRoutine.MovingToItem)
		{
			if (_targetPickupItem != null && IsInstanceValid(_targetPickupItem))
			{
				_ignoredWorldItemsUntil[_targetPickupItem.GetInstanceId()] = _elapsedTime + 45.0f;
			}
			_targetPickupItem = null;
			ResumeRoutineAfterPickup();
		}
		else if (CurrentRoutine == SurvivalRoutine.Patrolling || CurrentRoutine == SurvivalRoutine.Scavenging)
		{
			if (_remainingLegs > 0)
				PickNextRoamWaypoint();
			else
				BeginReturningHomeToStash();
		}
		else if (CurrentRoutine == SurvivalRoutine.FollowSquadLeader)
		{
			_followRepathTimer = 0.25f;
		}
		else if (CurrentRoutine == SurvivalRoutine.ReturningHomeToStash)
		{
			// If home is somehow blocked, settle cleanly at home state so it doesn't stall
			ArriveAtHome();
		}
	}

	protected override void HandleIdleState(float dt, ref Vector3 vel, float sweepScale)
	{
		switch (CurrentRoutine)
		{
			case SurvivalRoutine.AtHome:
				vel.X = Mathf.Lerp(vel.X, 0.0f, 8.0f * dt);
				vel.Z = Mathf.Lerp(vel.Z, 0.0f, 8.0f * dt);
				SweepHead(dt, speed: 0.65f * sweepScale, maxAngleDeg: Mathf.Clamp(32.0f * sweepScale, 22.0f, 50.0f));
				UpdateAtHomeDecision(dt);
				break;

			case SurvivalRoutine.Resting:
				vel.X = Mathf.Lerp(vel.X, 0.0f, 10.0f * dt);
				vel.Z = Mathf.Lerp(vel.Z, 0.0f, 10.0f * dt);
				CenterHead(dt);
				UpdateResting(dt);
				break;

			case SurvivalRoutine.Patrolling:
			case SurvivalRoutine.Scavenging:
				UpdateRoaming(dt, ref vel, sweepScale);
				break;

			case SurvivalRoutine.FollowSquadLeader:
				UpdateFollowSquadLeader(dt, ref vel, sweepScale);
				break;

			case SurvivalRoutine.MovingToItem:
				UpdateMovingToItem(dt, ref vel);
				break;

			case SurvivalRoutine.ReturningHomeToStash:
				FollowPath(dt, ref vel, onArrived: ArriveAtHome);
				CenterHead(dt);
				break;
		}
	}

	protected override void OnAfterPhysicsTick(float dt)
	{
		UpdateNeeds(dt);

		// Periodically consume food/water or refuel active light when thresholds are reached
		_needsActionTimer -= dt;
		if (_needsActionTimer <= 0.0f)
		{
			_needsActionTimer = 1.25f;
			if (CurrentState != NpcState.Chasing && CurrentState != NpcState.Fleeing && CurrentState != NpcState.Hiding)
			{
				TrySatisfyNeedsFromInventory();
			}
		}

		// Periodically scan for valuable world items while patrolling, scavenging, or traveling with squad
		if (CurrentState == NpcState.Idle &&
			(CurrentRoutine == SurvivalRoutine.Patrolling || CurrentRoutine == SurvivalRoutine.Scavenging || CurrentRoutine == SurvivalRoutine.FollowSquadLeader))
		{
			_itemScanTimer -= dt;
			if (_itemScanTimer <= 0.0f)
			{
				_itemScanTimer = ItemScanInterval;
				ScanForWorldItems();
			}
		}
	}

	protected override void OnEnterSimplifiedSimulation()
	{
		_targetPickupItem = null;
		if (CurrentRoutine == SurvivalRoutine.MovingToItem)
		{
			CurrentRoutine = _routineBeforePickup == SurvivalRoutine.Scavenging
				? SurvivalRoutine.Scavenging
				: SurvivalRoutine.Patrolling;
		}
		CurrentState = NpcState.Idle;
	}

	protected override void OnSetCarriedLightSimplified(bool simplified)
	{
		if (_carriedFlashlight != null && IsInstanceValid(_carriedFlashlight))
		{
			if (simplified)
			{
				if (!_hasSavedFlashlightCollision)
				{
					_savedFlashlightLayer = _carriedFlashlight.CollisionLayer;
					_savedFlashlightMask = _carriedFlashlight.CollisionMask;
					_hasSavedFlashlightCollision = true;
				}
				_carriedFlashlight.SetLightEnabled(false);
				_carriedFlashlight.Visible = false;
				_carriedFlashlight.Freeze = true;
				_carriedFlashlight.LinearVelocity = Vector3.Zero;
				_carriedFlashlight.AngularVelocity = Vector3.Zero;
				_carriedFlashlight.CollisionLayer = 0;
				_carriedFlashlight.CollisionMask = 0;
			}
			else
			{
				if (_hasSavedFlashlightCollision)
				{
					_carriedFlashlight.CollisionLayer = _savedFlashlightLayer;
					_carriedFlashlight.CollisionMask = _savedFlashlightMask;
				}
				Vector3 targetPos = GetLanternAnchorWorldPos();
				Transform3D xform = new Transform3D(Basis.LookingAt(GetEyeForward(), Vector3.Up), targetPos);
				_carriedFlashlight.GlobalTransform = xform;
				PhysicsServer3D.BodySetState(_carriedFlashlight.GetRid(), PhysicsServer3D.BodyState.Transform, xform);
				PhysicsServer3D.BodySetState(_carriedFlashlight.GetRid(), PhysicsServer3D.BodyState.LinearVelocity, Vector3.Zero);
				PhysicsServer3D.BodySetState(_carriedFlashlight.GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
				_carriedFlashlight.Visible = true;
				_carriedFlashlight.Freeze = false;
				bool lightShouldBeOn = CurrentRoutine != SurvivalRoutine.Resting && CurrentState != NpcState.Hiding && !ShouldKeepLightOff();
				_carriedFlashlight.SetLightEnabled(lightShouldBeOn);
			}
		}

		base.OnSetCarriedLightSimplified(simplified);
		if (!simplified && CurrentRoutine == SurvivalRoutine.Resting)
		{
			SetCarriedLightEnabled(false);
		}
	}

	// Lightweight survival & patrol simulation when > SimplifiedAiChunkDistance chunks away:
	// keeps needs depletion, inventory self-care, and corridor patrol positions moving without
	// world-item scene-tree scanning, raycasts, or MoveAndSlide physics.
	protected override void StepSimplifiedBehavior(float simDt)
	{
		UpdateNeeds(simDt);

		_needsActionTimer -= simDt;
		if (_needsActionTimer <= 0.0f)
		{
			_needsActionTimer = 2.0f;
			TrySatisfyNeedsFromInventory();
		}

		switch (CurrentRoutine)
		{
			case SurvivalRoutine.AtHome:
				UpdateAtHomeDecision(simDt);
				break;

			case SurvivalRoutine.Resting:
				UpdateResting(simDt);
				break;

			case SurvivalRoutine.Patrolling:
			case SurvivalRoutine.Scavenging:
				if (ShouldReturnHomeNow())
				{
					BeginReturningHomeToStash();
					break;
				}
				if (_patrolPauseTimer > 0.0f)
				{
					_patrolPauseTimer -= simDt;
					if (_patrolPauseTimer <= 0.0f)
					{
						if (_remainingLegs > 0)
							PickNextRoamWaypoint();
						else
							BeginReturningHomeToStash();
					}
					break;
				}
				AdvanceAlongPathSimplified(simDt, WalkSpeed, onArrived: () =>
				{
					_remainingLegs--;
					_patrolPauseTimer = PatrolPauseDuration;
				});
				break;

			case SurvivalRoutine.FollowSquadLeader:
				NoiseInvestigator leader = NpcFactionCoordinator.GetSquadLeader(SquadId);
				if (leader == null || !IsInstanceValid(leader) || leader.IsDead || leader == this)
				{
					if (NeedsScavengingRun())
						BeginScavenging();
					else
						BeginPatrolling();
					break;
				}
				float distToLeader = GlobalPosition.DistanceTo(leader.GlobalPosition);
				if (leader is SurvivalInvestigator leaderSurv && leaderSurv.CurrentRoutine == SurvivalRoutine.Resting && distToLeader <= 3.2f)
				{
					if (Fatigue > 0.30f)
						BeginResting();
					break;
				}
				if (distToLeader > 2.5f)
				{
					_followRepathTimer -= simDt;
					if (_followRepathTimer <= 0.0f || _pathIndex >= _path.Count)
					{
						_followRepathTimer = 1.5f;
						SetPathTo(leader.GlobalPosition);
					}
					AdvanceAlongPathSimplified(simDt, distToLeader > 6.0f ? AlertSpeed : WalkSpeed, onArrived: null);
				}
				break;

			case SurvivalRoutine.ReturningHomeToStash:
				AdvanceAlongPathSimplified(simDt, WalkSpeed, ArriveAtHome);
				break;

			case SurvivalRoutine.MovingToItem:
				_targetPickupItem = null;
				ResumeRoutineAfterPickup();
				break;
		}
	}

	// =========================================================================
	// Needs Depletion & Self-Care (Consume Food/Water, Refuel Light)
	// =========================================================================

	private void UpdateNeeds(float dt)
	{
		if (CurrentRoutine == SurvivalRoutine.Resting && CurrentState == NpcState.Idle)
		{
			// Resting recovers fatigue while hunger and thirst still creep slowly
			Fatigue = Mathf.Clamp(Fatigue - RestFatigueRecoveryPerSecond * dt, 0.0f, 1.0f);
			Hunger = Mathf.Clamp(Hunger + HungerDrainPerSecond * 0.55f * dt, 0.0f, 1.0f);
			Thirst = Mathf.Clamp(Thirst + ThirstDrainPerSecond * 0.55f * dt, 0.0f, 1.0f);
			return;
		}

		float mult = 1.0f;
		if (CurrentState == NpcState.Chasing || CurrentState == NpcState.Fleeing || CurrentState == NpcState.InvestigatingMove)
		{
			mult = ChaseDrainMultiplier;
		}
		else if (IsRoutineMoving() || CurrentState == NpcState.SearchingMove || CurrentState == NpcState.Returning)
		{
			mult = ActiveDrainMultiplier;
		}

		Hunger = Mathf.Clamp(Hunger + HungerDrainPerSecond * mult * dt, 0.0f, 1.0f);
		Thirst = Mathf.Clamp(Thirst + ThirstDrainPerSecond * mult * dt, 0.0f, 1.0f);
		Fatigue = Mathf.Clamp(Fatigue + FatigueDrainPerSecond * mult * dt, 0.0f, 1.0f);
	}

	private void TrySatisfyNeedsFromInventory()
	{
		bool atHome = IsNearHome();
		PruneInvalidEntries();

		// 1. Bandage wounds if injured or hurt
		if (Injury >= InjuryHealThreshold || HealthNormalized < 0.75f)
		{
			if (TryConsumeCategory(AiItemCategory.Medical, allowHomeStash: atHome))
				return;
		}

		// 2. Drink water if thirsty
		if (Thirst >= ThirstConsumeThreshold)
		{
			if (TryConsumeCategory(AiItemCategory.Water, allowHomeStash: atHome))
				return;
		}

		// 3. Eat food if hungry
		if (Hunger >= HungerConsumeThreshold)
		{
			if (TryConsumeCategory(AiItemCategory.Food, allowHomeStash: atHome))
				return;
		}

		// 4. Refuel active light if running low (or swap to a better charged light from satchel/stash)
		RigidBody3D activeLight = ActiveLightBody;
		if (activeLight != null && ItemValueCatalog.GetLightChargeNormalized(activeLight) <= LightRefuelThreshold)
		{
			if (TryRefuelLight(activeLight, allowHomeStash: atHome))
				return;

			// If we couldn't refuel the active light and it's dead, try switching to another usable light we carry
			if (!ItemValueCatalog.IsLightUsable(activeLight))
			{
				TryEquipBestAvailableLight(includeHomeStash: atHome);
			}
		}
	}

	private bool TryConsumeCategory(AiItemCategory category, bool allowHomeStash)
	{
		RigidBody3D item = TakeItemFromCollection(_satchel, category);
		bool fromStash = false;
		if (item == null && allowHomeStash)
		{
			item = TakeItemFromCollection(_homeStash, category);
			fromStash = item != null;
		}

		if (item is not ConsumableItem consumable)
			return false;

		if (!consumable.ConsumeByNpc(this, out float restored))
		{
			// Put back if somehow already consumed
			if (!fromStash) _satchel.Add(item);
			return false;
		}

		if (category == AiItemCategory.Medical)
			HealInjury(restored, restored);
		else if (category == AiItemCategory.Water)
			Thirst = Mathf.Clamp(Thirst - restored, 0.0f, 1.0f);
		else
			Hunger = Mathf.Clamp(Hunger - restored, 0.0f, 1.0f);

		if (DebugPrintSurvival)
		{
			GD.Print($"[SurvivalInvestigator] Consumed {consumable.Name} ({(fromStash ? "stash" : "satchel")}). Hunger={Hunger:F2}, Thirst={Thirst:F2}");
		}
		return true;
	}

	private bool TryRefuelLight(RigidBody3D lightBody, bool allowHomeStash)
	{
		AiItemCategory neededFuel = lightBody is Flashlight
			? AiItemCategory.Battery
			: (lightBody is OilLantern ? AiItemCategory.Oil : AiItemCategory.Unknown);

		if (neededFuel == AiItemCategory.Unknown)
			return false;

		FuelSupplyItem supply = FindFuelSupply(_satchel, neededFuel);
		bool fromStash = false;
		if (supply == null && allowHomeStash)
		{
			supply = FindFuelSupply(_homeStash, neededFuel);
			fromStash = supply != null;
		}

		if (supply == null)
			return false;

		if (!supply.TryApplyForNpc(this, lightBody))
			return false;

		// Remove from tracking list if the supply was fully depleted (QueueFree'd by TryApplyForNpc)
		if (supply.UsesRemaining <= 0)
		{
			_satchel.Remove(supply);
			_homeStash.Remove(supply);
		}

		if (DebugPrintSurvival)
		{
			GD.Print($"[SurvivalInvestigator] Refueled {lightBody.Name} with {supply.Name} ({(fromStash ? "stash" : "satchel")}).");
		}
		return true;
	}

	// =========================================================================
	// Home Area, Resting, Patrolling & Scavenging Routines
	// =========================================================================

	private void ArriveAtHome()
	{
		CurrentRoutine = SurvivalRoutine.AtHome;
		SetActivity(NpcActivity.Idle);
		_targetPickupItem = null;

		PruneInvalidEntries();
		DepositSurplusToHomeStash();
		TrySatisfyNeedsFromInventory();
		TryEquipBestAvailableLight(includeHomeStash: true);

		if (Fatigue >= FatigueRestThreshold)
		{
			BeginResting();
		}
		else
		{
			_homeDecisionTimer = _rng.RandfRange(HomeIdleMinSeconds, HomeIdleMaxSeconds);
		}
	}

	private void UpdateAtHomeDecision(float dt)
	{
		_homeDecisionTimer -= dt;
		if (_homeDecisionTimer > 0.0f)
			return;

		PruneInvalidEntries();
		TrySatisfyNeedsFromInventory();

		bool needsRest = Fatigue >= FatigueRestThreshold;
		if (needsRest)
		{
			BeginResting();
			return;
		}

		if (Faction != NpcFaction.None && SquadId > 0)
		{
			SquadRole role = NpcFactionCoordinator.RequestNextRoutineRole(this, NeedsScavengingRun(), needsRest);
			switch (role)
			{
				case SquadRole.Resting:
					BeginResting();
					return;
				case SquadRole.GuardHome:
					_homeDecisionTimer = _rng.RandfRange(HomeIdleMinSeconds, HomeIdleMaxSeconds);
					return;
				case SquadRole.FollowLeader:
					PrepareOutingLoadout();
					BeginFollowingSquadLeader();
					return;
				case SquadRole.Scavenge:
					PrepareOutingLoadout();
					BeginScavenging();
					return;
				case SquadRole.Patrol:
					PrepareOutingLoadout();
					BeginPatrolling();
					return;
			}
		}

		// Before heading out, always equip the highest-value usable light (e.g. Flashlight over OilLantern)
		// and pack only a lean travel loadout so the AI doesn't lug its whole stash around.
		PrepareOutingLoadout();

		if (NeedsScavengingRun())
		{
			BeginScavenging();
		}
		else if (_rng.Randf() < PatrolChanceWhenSupplied)
		{
			BeginPatrolling();
		}
		else
		{
			BeginScavenging();
		}
	}

	private void BeginResting()
	{
		CurrentRoutine = SurvivalRoutine.Resting;
		SetActivity(NpcActivity.Resting);
		SetCarriedLightEnabled(false); // Save oil/battery while resting at home

		if (DebugPrintSurvival)
		{
			GD.Print($"[SurvivalInvestigator] Resting at home (Fatigue={Fatigue:F2}).");
		}
	}

	private void UpdateResting(float dt)
	{
		if (Fatigue <= FatigueRestDoneThreshold)
		{
			SetCarriedLightEnabled(!ShouldKeepLightOff());
			CurrentRoutine = SurvivalRoutine.AtHome;
			SetActivity(NpcActivity.Idle);
			_homeDecisionTimer = _rng.RandfRange(2.5f, 5.5f);

			if (DebugPrintSurvival)
			{
				GD.Print($"[SurvivalInvestigator] Finished resting (Fatigue={Fatigue:F2}).");
			}
		}
	}

	private void BeginPatrolling()
	{
		CurrentRoutine = SurvivalRoutine.Patrolling;
		SetActivity(NpcActivity.Patrolling);
		SetCarriedLightEnabled(!ShouldKeepLightOff());
		_remainingLegs = _rng.RandiRange(MinPatrolLegs, MaxPatrolLegs);
		_patrolPauseTimer = 0.0f;
		PickNextRoamWaypoint();

		if (DebugPrintSurvival)
		{
			GD.Print($"[SurvivalInvestigator] Starting patrol ({_remainingLegs} legs, light={ActiveLightBody?.Name}, satchel={_satchel.Count}, stash={_homeStash.Count}).");
		}
	}

	private void BeginScavenging()
	{
		CurrentRoutine = SurvivalRoutine.Scavenging;
		SetActivity(NpcActivity.SearchingForSupplies);
		SetCarriedLightEnabled(!ShouldKeepLightOff());
		_remainingLegs = _rng.RandiRange(3, MaxScavengeLegs);
		_patrolPauseTimer = 0.0f;
		PickNextRoamWaypoint();

		if (DebugPrintSurvival)
		{
			GD.Print($"[SurvivalInvestigator] Starting supply scavenge ({_remainingLegs} legs, Hunger={Hunger:F2}, Thirst={Thirst:F2}).");
		}
	}

	private void BeginFollowingSquadLeader()
	{
		CurrentRoutine = SurvivalRoutine.FollowSquadLeader;
		SetActivity(NpcActivity.Patrolling);
		SetCarriedLightEnabled(!ShouldKeepLightOff());
		_followRepathTimer = 0.0f;
	}

	private void UpdateFollowSquadLeader(float dt, ref Vector3 vel, float sweepScale)
	{
		NoiseInvestigator leader = NpcFactionCoordinator.GetSquadLeader(SquadId);
		if (leader == null || !IsInstanceValid(leader) || leader.IsDead || leader == this)
		{
			if (NeedsScavengingRun())
				BeginScavenging();
			else
				BeginPatrolling();
			return;
		}

		float distToLeader = GlobalPosition.DistanceTo(leader.GlobalPosition);
		if (leader is SurvivalInvestigator leaderSurv && leaderSurv.CurrentRoutine == SurvivalRoutine.Resting && distToLeader <= 3.2f)
		{
			if (Fatigue > 0.30f)
				BeginResting();
			else
			{
				vel.X = Mathf.Lerp(vel.X, 0.0f, 8.0f * dt);
				vel.Z = Mathf.Lerp(vel.Z, 0.0f, 8.0f * dt);
				SweepHead(dt, speed: 0.75f * sweepScale, maxAngleDeg: 35.0f);
			}
			return;
		}

		if (distToLeader <= 2.35f)
		{
			vel.X = Mathf.Lerp(vel.X, 0.0f, 8.0f * dt);
			vel.Z = Mathf.Lerp(vel.Z, 0.0f, 8.0f * dt);
			SweepHead(dt, speed: 0.9f * sweepScale, maxAngleDeg: 36.0f);
			return;
		}

		_followRepathTimer -= dt;
		if (_followRepathTimer <= 0.0f)
		{
			_followRepathTimer = 0.65f;
			_activeMoveSpeed = distToLeader > 6.0f ? AlertSpeed : WalkSpeed;
			SetPathTo(leader.GlobalPosition);
		}

		FollowPath(dt, ref vel, onArrived: null);
		SweepHead(dt, speed: 0.9f * sweepScale, maxAngleDeg: 28.0f);
	}

	private void BeginReturningHomeToStash()
	{
		CurrentRoutine = SurvivalRoutine.ReturningHomeToStash;
		SetActivity(NpcActivity.Idle);
		SetCarriedLightEnabled(!ShouldKeepLightOff());
		_activeMoveSpeed = WalkSpeed;
		SetPathTo(_homePosition);

		if (DebugPrintSurvival)
		{
			GD.Print($"[SurvivalInvestigator] Returning home to stash (satchel={_satchel.Count}, Fatigue={Fatigue:F2}).");
		}
	}

	private void UpdateRoaming(float dt, ref Vector3 vel, float sweepScale)
	{
		if (ShouldReturnHomeNow())
		{
			BeginReturningHomeToStash();
			return;
		}

		if (_patrolPauseTimer > 0.0f)
		{
			vel.X = Mathf.Lerp(vel.X, 0.0f, 8.0f * dt);
			vel.Z = Mathf.Lerp(vel.Z, 0.0f, 8.0f * dt);
			SweepHead(dt, speed: 1.2f * sweepScale, maxAngleDeg: Mathf.Clamp(46.0f * sweepScale, 32.0f, 64.0f));

			_patrolPauseTimer -= dt;
			if (_patrolPauseTimer <= 0.0f)
			{
				if (_remainingLegs > 0)
					PickNextRoamWaypoint();
				else
					BeginReturningHomeToStash();
			}
			return;
		}

		_activeMoveSpeed = WalkSpeed;
		FollowPath(dt, ref vel, onArrived: () =>
		{
			_remainingLegs--;
			_patrolPauseTimer = PatrolPauseDuration;
		});
		SweepHead(dt, speed: 0.95f * sweepScale, maxAngleDeg: Mathf.Clamp(26.0f * sweepScale, 18.0f, 40.0f));
	}

	private void PickNextRoamWaypoint()
	{
		if (_generator == null)
		{
			BeginReturningHomeToStash();
			return;
		}

		bool includeCrawlspaces = CurrentRoutine == SurvivalRoutine.Scavenging;
		Vector3 nextPoint;

		if (Faction == NpcFaction.Cultist)
		{
			// Cultists prefer staying near their home tile/area with their friends
			List<Vector3> localPoints = _generator.GetNearbySearchPoints(_homePosition, maxPoints: 4, maxTileSteps: 2, includeCrawlspaces: includeCrawlspaces);
			nextPoint = localPoints.Count > 0
				? localPoints[_rng.RandiRange(0, localPoints.Count - 1)]
				: _homePosition;
		}
		else
		{
			float minDist = Faction == NpcFaction.Police ? _generator.TileSize * 3.5f : _generator.TileSize * 2.0f;
			nextPoint = _generator.GetRandomWalkablePoint(GlobalPosition, minDistance: minDist, includeCrawlspaces: includeCrawlspaces);
		}

		_activeMoveSpeed = WalkSpeed;
		SetPathTo(nextPoint);
	}

	private bool ShouldReturnHomeNow()
	{
		if (Fatigue >= FatigueRestThreshold)
			return true;

		if (_satchel.Count >= SatchelCapacity)
			return true;

		// If we picked up a spare light source (e.g. stowed our lantern after finding a flashlight),
		// bring it back home to stash instead of carrying it around forever.
		if (CountInCollection(_satchel, AiItemCategory.LightSource) > 0)
			return true;

		// When patrolling, head back to deposit if satchel hits the anti-hoarding travel cap
		if (CurrentRoutine == SurvivalRoutine.Patrolling && _satchel.Count > MaxPatrolCarryItems)
			return true;

		// If hungry/thirsty and we have supplies stored at home (but none on us), head home to eat/drink
		if (Hunger >= HungerConsumeThreshold && CountInCollection(_satchel, AiItemCategory.Food) == 0 && CountInCollection(_homeStash, AiItemCategory.Food) > 0)
			return true;

		if (Thirst >= ThirstConsumeThreshold && CountInCollection(_satchel, AiItemCategory.Water) == 0 && CountInCollection(_homeStash, AiItemCategory.Water) > 0)
			return true;

		return false;
	}

	private bool NeedsScavengingRun()
	{
		int totalFood = CountInCollection(_satchel, AiItemCategory.Food) + CountInCollection(_homeStash, AiItemCategory.Food);
		int totalWater = CountInCollection(_satchel, AiItemCategory.Water) + CountInCollection(_homeStash, AiItemCategory.Water);
		int totalMedical = CountInCollection(_satchel, AiItemCategory.Medical) + CountInCollection(_homeStash, AiItemCategory.Medical);

		if ((Injury >= InjuryHealThreshold || HealthNormalized < 0.70f) && totalMedical == 0)
			return true;
		if (Hunger >= 0.45f && totalFood == 0)
			return true;
		if (Thirst >= 0.45f && totalWater == 0)
			return true;
		if (totalFood < 1 || totalWater < 1)
			return true;

		RigidBody3D activeLight = ActiveLightBody;
		if (activeLight == null || ItemValueCatalog.GetLightChargeNormalized(activeLight) < 0.45f)
		{
			AiItemCategory neededFuel = activeLight is Flashlight ? AiItemCategory.Battery : AiItemCategory.Oil;
			int fuelCount = CountInCollection(_satchel, neededFuel) + CountInCollection(_homeStash, neededFuel);
			if (fuelCount == 0)
				return true;
		}

		return false;
	}

	// =========================================================================
	// World Item Perception, Value Evaluation & Dynamic Pickup
	// =========================================================================

	private void ScanForWorldItems()
	{
		Node root = GetTree()?.CurrentScene;
		if (root == null)
			return;

		PruneInvalidEntries();
		Vector3 eyePos = GetEyePosition();
		Vector3 eyeForward = GetEyeForward();

		RigidBody3D bestItem = null;
		float bestScore = 0.0f;

		EvaluateWorldItemsRecursive(root, eyePos, eyeForward, ref bestItem, ref bestScore);

		if (bestItem != null)
		{
			_targetPickupItem = bestItem;
			_routineBeforePickup = CurrentRoutine;
			CurrentRoutine = SurvivalRoutine.MovingToItem;
			_activeMoveSpeed = WalkSpeed;
			SetPathTo(bestItem.GlobalPosition);

			if (DebugPrintSurvival)
			{
				GD.Print($"[SurvivalInvestigator] Spotted {bestItem.Name} (val={ItemValueCatalog.GetEffectiveValue(bestItem):F0}, score={bestScore:F1}).");
			}
		}
	}

	private void EvaluateWorldItemsRecursive(Node node, Vector3 eyePos, Vector3 eyeForward, ref RigidBody3D bestItem, ref float bestScore)
	{
		// Skip this NPC, the player, and other NPCs so we never steal directly out of someone's hand/satchel
		if (node == this || node == _player || node is NoiseInvestigator)
			return;

		if (node is RigidBody3D body && IsCandidateWorldItem(body))
		{
			float dist = eyePos.DistanceTo(body.GlobalPosition);
			if (dist <= ItemVisionRange)
			{
				float score = EvaluatePickupDesirability(body, dist);
				if (score > bestScore &&
					CanSeePoint(eyePos, eyeForward, body.GlobalPosition + Vector3.Up * 0.08f, ItemVisionRange, VisionHalfAngleDeg + 12.0f, allowClosePeripheral: true, extraExclude: body))
				{
					bestScore = score;
					bestItem = body;
				}
			}
		}

		int childCount = node.GetChildCount();
		for (int i = 0; i < childCount; i++)
		{
			EvaluateWorldItemsRecursive(node.GetChild(i), eyePos, eyeForward, ref bestItem, ref bestScore);
		}
	}

	private bool IsCandidateWorldItem(RigidBody3D body)
	{
		if (body == null || !IsInstanceValid(body) || !body.IsVisibleInTree())
			return false;

		// Ignore frozen, disabled, or stowed items
		if (body.Freeze || body.CollisionLayer == 0)
			return false;

		// Ignore items held or chest-slotted by the player
		if (_player != null && IsInstanceValid(_player) && (body == _player.HeldBody || body == _player.ChestItem))
			return false;

		// Ignore items already owned by this NPC (active light, satchel, or home stash)
		if (body == ActiveLightBody || _satchel.Contains(body) || _homeStash.Contains(body))
			return false;

		// Ignore items recently marked unreachable
		if (_ignoredWorldItemsUntil.TryGetValue(body.GetInstanceId(), out float ignoreUntil) && _elapsedTime < ignoreUntil)
			return false;

		// Ignore items sitting right inside our own home stash radius unless we want to absorb them
		if (body.GlobalPosition.DistanceTo(_homePosition) <= HomeRadius * 0.9f && CurrentRoutine != SurvivalRoutine.AtHome)
			return false;

		// Only consider items that have positive AI value (skips TinCan/junk automatically)
		return ItemValueCatalog.GetBaseValue(body) > 0;
	}

	// Computes whether and how strongly the AI wants to pick up an item based on value levels,
	// current mode (patrol vs scavenge), needs urgency, light upgrade potential, and anti-hoarding caps.
	private float EvaluatePickupDesirability(RigidBody3D item, float distance)
	{
		AiItemCategory category = ItemValueCatalog.GetCategory(item);
		// Cultists will only use lanterns and ignore flashlights & batteries
		if (Faction == NpcFaction.Cultist && (item is Flashlight || category == AiItemCategory.Battery))
			return 0.0f;

		float effectiveValue = ItemValueCatalog.GetEffectiveValue(item);
		if (effectiveValue <= 0.0f)
			return 0.0f;

		bool isPatrolling = CurrentRoutine == SurvivalRoutine.Patrolling;
		int ownedCount = CountInCollection(_satchel, category) + CountInCollection(_homeStash, category);

		// Case 1: Light sources — always evaluate upgrade potential (e.g. Flashlight 85 > OilLantern 65)
		if (category == AiItemCategory.LightSource)
		{
			if (IsBetterLightThanActive(item))
				return effectiveValue + 60.0f - distance * 2.0f;

			// Don't hoard extra lower-value lights while patrolling or if we already have a backup stashed
			if (isPatrolling || ownedCount >= 1 || _satchel.Count >= SatchelCapacity)
				return 0.0f;

			return effectiveValue * 0.6f - distance * 2.0f;
		}

		// No room in satchel -> only allow if it's a higher-value upgrade than the weakest item in our satchel
		if (_satchel.Count >= SatchelCapacity)
		{
			RigidBody3D weakest = FindLowestValueSatchelItem();
			if (weakest == null || effectiveValue <= ItemValueCatalog.GetEffectiveValue(weakest) + 12.0f)
				return 0.0f;
		}

		// Anti-hoarding cap across satchel + home stash
		if (ownedCount >= MaxStashPerSupplyCategory)
			return 0.0f;

		// Urgency bonus when a need or active light fuel is genuinely low
		float urgencyBonus = 0.0f;
		if (category == AiItemCategory.Medical && (Injury >= InjuryHealThreshold || HealthNormalized < 0.75f)) urgencyBonus = Mathf.Max(Injury, 1.0f - HealthNormalized) * 70.0f;
		else if (category == AiItemCategory.Food && Hunger >= 0.45f) urgencyBonus = Hunger * 55.0f;
		else if (category == AiItemCategory.Water && Thirst >= 0.45f) urgencyBonus = Thirst * 60.0f;
		else if (category == AiItemCategory.Battery && ActiveLightBody is Flashlight f && f.BatteryNormalized < 0.55f) urgencyBonus = 50.0f;
		else if (category == AiItemCategory.Oil && ActiveLightBody is OilLantern l && l.FuelNormalized < 0.55f) urgencyBonus = 50.0f;

		// While patrolling, keep inventory light: only grab urgent needs or high-value items if we have patrol room
		if (isPatrolling)
		{
			if (urgencyBonus <= 0.0f)
			{
				if (_satchel.Count >= MaxPatrolCarryItems)
					return 0.0f;
				if (ItemValueCatalog.GetBaseValue(item) < PatrolOpportunisticMinValue)
					return 0.0f;
			}
		}

		return effectiveValue + urgencyBonus - distance * 2.5f;
	}

	private void UpdateMovingToItem(float dt, ref Vector3 vel)
	{
		if (_targetPickupItem == null || !IsCandidateWorldItem(_targetPickupItem))
		{
			_targetPickupItem = null;
			ResumeRoutineAfterPickup();
			return;
		}

		Vector3 flatToItem = _targetPickupItem.GlobalPosition - GlobalPosition;
		flatToItem.Y = 0.0f;
		if (flatToItem.Length() <= ItemPickupRange)
		{
			PickUpWorldItem(_targetPickupItem);
			_targetPickupItem = null;
			ResumeRoutineAfterPickup();
			return;
		}

		_activeMoveSpeed = WalkSpeed;
		FollowPath(dt, ref vel, onArrived: () =>
		{
			if (_targetPickupItem != null && IsCandidateWorldItem(_targetPickupItem) &&
				GlobalPosition.DistanceTo(_targetPickupItem.GlobalPosition) <= ItemPickupRange + 0.65f)
			{
				PickUpWorldItem(_targetPickupItem);
			}
			else if (_targetPickupItem != null && IsInstanceValid(_targetPickupItem))
			{
				_ignoredWorldItemsUntil[_targetPickupItem.GetInstanceId()] = _elapsedTime + 35.0f;
			}
			_targetPickupItem = null;
			ResumeRoutineAfterPickup();
		});
		CenterHead(dt);
	}

	private void ResumeRoutineAfterPickup()
	{
		if (_routineBeforePickup == SurvivalRoutine.FollowSquadLeader)
		{
			BeginFollowingSquadLeader();
			return;
		}

		if (ShouldReturnHomeNow())
		{
			BeginReturningHomeToStash();
			return;
		}

		CurrentRoutine = _routineBeforePickup == SurvivalRoutine.Scavenging
			? SurvivalRoutine.Scavenging
			: SurvivalRoutine.Patrolling;
		SetActivity(CurrentRoutine == SurvivalRoutine.Scavenging ? NpcActivity.SearchingForSupplies : NpcActivity.Patrolling);
		PickNextRoamWaypoint();
	}

	private void PickUpWorldItem(RigidBody3D item)
	{
		if (item == null || !IsInstanceValid(item))
			return;

		RecordSnapshotIfMissing(item);

		// If this is a better light source than what we're currently carrying (e.g. found a Flashlight while
		// carrying an OilLantern), equip the Flashlight immediately and stow the OilLantern to bring home!
		if (ItemValueCatalog.GetCategory(item) == AiItemCategory.LightSource && IsBetterLightThanActive(item))
		{
			RigidBody3D previousLight = ActiveLightBody;
			UnequipActiveLight();
			if (previousLight != null && IsInstanceValid(previousLight))
			{
				if (_satchel.Count >= SatchelCapacity)
				{
					DropLowestValueSatchelItemAt(GlobalPosition + GlobalTransform.Basis.Z * -0.45f);
				}
				StowInSatchel(previousLight);
			}

			EquipLightSource(item);

			if (DebugPrintSurvival)
			{
				GD.Print($"[SurvivalInvestigator] Upgraded active light to {item.Name}, stowed {previousLight?.Name} to take home.");
			}
			return;
		}

		// If satchel is full, drop the lowest-value item if this new item is worth more
		if (_satchel.Count >= SatchelCapacity)
		{
			RigidBody3D weakest = FindLowestValueSatchelItem();
			if (weakest != null && ItemValueCatalog.GetEffectiveValue(item) > ItemValueCatalog.GetEffectiveValue(weakest))
			{
				DropItemIntoWorld(weakest, GlobalPosition + GlobalTransform.Basis.Z * -0.45f + Vector3.Up * 0.25f);
				_satchel.Remove(weakest);
			}
			else
			{
				return;
			}
		}

		StowInSatchel(item);

		if (DebugPrintSurvival)
		{
			GD.Print($"[SurvivalInvestigator] Picked up {item.Name} into satchel ({_satchel.Count}/{SatchelCapacity}).");
		}
	}

	// =========================================================================
	// Satchel & Physical Home Stash Management
	// =========================================================================

	private void StowInSatchel(RigidBody3D item)
	{
		if (item == null || !IsInstanceValid(item))
			return;

		RecordSnapshotIfMissing(item);
		_homeStash.Remove(item);

		if (item is Flashlight f) f.SetLightEnabled(false);
		else if (item is OilLantern l) l.SetLightEnabled(false);

		item.TopLevel = false;
		item.Freeze = true;
		item.LinearVelocity = Vector3.Zero;
		item.AngularVelocity = Vector3.Zero;
		item.CollisionLayer = 0;
		item.CollisionMask = 0;
		item.Visible = false;

		if (item.GetParent() != _satchelRoot)
		{
			item.GetParent()?.RemoveChild(item);
			_satchelRoot.AddChild(item);
		}
		item.Position = Vector3.Zero;

		if (!_satchel.Contains(item))
			_satchel.Add(item);
	}

	// Places an item back into the physical world (at the home stash or dropped on the floor)
	// with full physics restored so the player can see and pick it up too.
	private void DropItemIntoWorld(RigidBody3D item, Vector3 worldPos)
	{
		if (item == null || !IsInstanceValid(item))
			return;

		ItemPhysicsSnapshot snap = GetOrCreateSnapshot(item);
		Node targetParent = (snap.OriginalWorldParent != null && IsInstanceValid(snap.OriginalWorldParent))
			? snap.OriginalWorldParent
			: (GetParent() ?? GetTree()?.CurrentScene);

		if (item is Flashlight f)
		{
			f.SetLightEnabled(false);
			f.RestoreWorldPhysics(snap.CollisionLayer, snap.CollisionMask, snap.LinearDamp, snap.AngularDamp);
			f.RemoveCollisionExceptionWith(this);
		}
		else if (item is OilLantern l)
		{
			l.SetLightEnabled(false);
			l.RestoreWorldPhysics(snap.CollisionLayer, snap.CollisionMask, snap.LinearDamp, snap.AngularDamp);
			l.RemoveCollisionExceptionWith(this);
		}
		else
		{
			item.CollisionLayer = snap.CollisionLayer;
			item.CollisionMask = snap.CollisionMask;
			item.LinearDamp = snap.LinearDamp;
			item.AngularDamp = snap.AngularDamp;
		}

		item.TopLevel = false;
		if (targetParent != null && item.GetParent() != targetParent)
		{
			item.GetParent()?.RemoveChild(item);
			targetParent.AddChild(item);
		}

		item.Visible = true;
		item.Freeze = false;

		Transform3D xform = new Transform3D(Basis.Identity, worldPos);
		item.GlobalTransform = xform;
		PhysicsServer3D.BodySetState(item.GetRid(), PhysicsServer3D.BodyState.Transform, xform);
		PhysicsServer3D.BodySetState(item.GetRid(), PhysicsServer3D.BodyState.LinearVelocity, Vector3.Zero);
		PhysicsServer3D.BodySetState(item.GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
	}

	private void DepositItemToHomeStash(RigidBody3D item)
	{
		if (item == null || !IsInstanceValid(item))
			return;

		_satchel.Remove(item);

		// Arrange stashed items neatly in a small ring around the home chamber floor
		float angle = (_stashSlotCursor++ % 10) * (Mathf.Tau / 10.0f);
		float radius = StashRingRadius + ((_stashSlotCursor / 10) % 2) * 0.35f;
		Vector3 stashPos = _homePosition + new Vector3(Mathf.Cos(angle) * radius, 0.16f, Mathf.Sin(angle) * radius);

		DropItemIntoWorld(item, stashPos);

		if (!_homeStash.Contains(item))
			_homeStash.Add(item);
	}

	private void DepositSurplusToHomeStash()
	{
		// Deposit everything from the satchel into the home stash on arrival so the AI never hoards in its pack.
		// Police keep their service knife on hand at all times.
		for (int i = _satchel.Count - 1; i >= 0; i--)
		{
			RigidBody3D item = _satchel[i];
			if (item != null && IsInstanceValid(item))
			{
				if (Faction == NpcFaction.Police && item is Knife)
					continue;
				DepositItemToHomeStash(item);
			}
			else
			{
				_satchel.RemoveAt(i);
			}
		}
	}

	// Prepares a lean outing loadout before patrolling or scavenging:
	// 1. Evaluates all owned light sources (carried + stashed) and equips the highest-value usable one
	//    (e.g. brings Flashlight out and leaves OilLantern stored at home).
	// 2. Brings at most 1 matching spare fuel item (if available) instead of carrying the entire stash.
	private void PrepareOutingLoadout()
	{
		DepositSurplusToHomeStash();
		TryEquipBestAvailableLight(includeHomeStash: true);

		RigidBody3D activeLight = ActiveLightBody;
		if (activeLight != null)
		{
			AiItemCategory neededFuel = activeLight is Flashlight ? AiItemCategory.Battery : AiItemCategory.Oil;
			RigidBody3D spareFuel = TakeItemFromCollection(_homeStash, neededFuel);
			if (spareFuel != null)
			{
				StowInSatchel(spareFuel);
			}
		}

		// Bring a knife along for self-defense if one is stored in the home stash
		RigidBody3D weapon = TakeItemFromCollection(_homeStash, AiItemCategory.Weapon);
		if (weapon != null)
		{
			StowInSatchel(weapon);
		}
	}

	protected override RigidBody3D GetRightHandHeldItem() => ActiveLightBody;

	protected override Knife GetEquippedKnife()
	{
		for (int i = 0; i < _satchel.Count; i++)
		{
			if (_satchel[i] is Knife k && IsInstanceValid(k))
				return k;
		}
		return null;
	}

	protected override void OnDefeated()
	{
		// Drop carried flashlight or lantern and any satchel contents onto the floor
		if (_carriedFlashlight != null && IsInstanceValid(_carriedFlashlight))
		{
			RigidBody3D light = _carriedFlashlight;
			UnequipActiveLight();
			DropItemIntoWorld(light, GlobalPosition + new Vector3(0.25f, 0.2f, 0.0f));
		}
		else if (_carriedLantern != null && IsInstanceValid(_carriedLantern))
		{
			RigidBody3D light = _carriedLantern;
			UnequipActiveLight();
			DropItemIntoWorld(light, GlobalPosition + new Vector3(0.25f, 0.2f, 0.0f));
		}

		for (int i = _satchel.Count - 1; i >= 0; i--)
		{
			RigidBody3D item = _satchel[i];
			_satchel.RemoveAt(i);
			if (item != null && IsInstanceValid(item))
			{
				float angle = i * 1.4f;
				Vector3 dropPos = GlobalPosition + new Vector3(Mathf.Cos(angle) * 0.45f, 0.22f, Mathf.Sin(angle) * 0.45f);
				DropItemIntoWorld(item, dropPos);
			}
		}

		base.OnDefeated();
	}

	// =========================================================================
	// Light Source Evaluation & Dual Physics Carry (OilLantern + Flashlight)
	// =========================================================================

	private bool IsBetterLightThanActive(RigidBody3D candidate)
	{
		RigidBody3D current = ActiveLightBody;
		if (current == null || !IsInstanceValid(current))
			return true;

		float currentScore = EvaluateLightScoreForNpc(current, includeHomeStash: IsNearHome());
		float candidateScore = EvaluateLightScoreForNpc(candidate, includeHomeStash: IsNearHome());
		return candidateScore > currentScore + 2.0f;
	}

	private float EvaluateLightScoreForNpc(RigidBody3D lightBody, bool includeHomeStash)
	{
		// Cultists strictly refuse flashlights and only use lanterns
		if (Faction == NpcFaction.Cultist && lightBody is Flashlight)
			return -100.0f;

		AiItemCategory fuelCat = lightBody is Flashlight ? AiItemCategory.Battery : AiItemCategory.Oil;
		bool hasFuel = CountInCollection(_satchel, fuelCat) > 0
			|| (includeHomeStash && CountInCollection(_homeStash, fuelCat) > 0);
		float score = ItemValueCatalog.EvaluateLightCarryScore(lightBody, hasFuel);
		if (Faction == NpcFaction.Police && lightBody is Flashlight && ItemValueCatalog.IsLightUsable(lightBody))
			score += 15.0f;
		return score;
	}

	private void TryEquipBestAvailableLight(bool includeHomeStash)
	{
		RigidBody3D best = ActiveLightBody;
		float bestScore = best != null && IsInstanceValid(best)
			? EvaluateLightScoreForNpc(best, includeHomeStash)
			: -1.0f;

		// Check satchel lights
		for (int i = 0; i < _satchel.Count; i++)
		{
			RigidBody3D candidate = _satchel[i];
			if (ItemValueCatalog.GetCategory(candidate) != AiItemCategory.LightSource)
				continue;

			float score = EvaluateLightScoreForNpc(candidate, includeHomeStash);
			if (score > bestScore + 2.0f)
			{
				best = candidate;
				bestScore = score;
			}
		}

		// Check home stash lights when at home
		if (includeHomeStash)
		{
			for (int i = 0; i < _homeStash.Count; i++)
			{
				RigidBody3D candidate = _homeStash[i];
				if (ItemValueCatalog.GetCategory(candidate) != AiItemCategory.LightSource)
					continue;

				float score = EvaluateLightScoreForNpc(candidate, includeHomeStash: true);
				if (score > bestScore + 2.0f)
				{
					best = candidate;
					bestScore = score;
				}
			}
		}

		if (best == null || best == ActiveLightBody)
			return;

		RigidBody3D oldLight = ActiveLightBody;
		UnequipActiveLight();

		_satchel.Remove(best);
		_homeStash.Remove(best);
		EquipLightSource(best);

		if (oldLight != null && IsInstanceValid(oldLight))
		{
			if (includeHomeStash)
				DepositItemToHomeStash(oldLight);
			else
				StowInSatchel(oldLight);
		}

		if (DebugPrintSurvival)
		{
			GD.Print($"[SurvivalInvestigator] Equipped best light {best.Name} (score={bestScore:F1}), stored {oldLight?.Name}.");
		}
	}

	private void EquipLightSource(RigidBody3D lightBody)
	{
		if (lightBody == null || !IsInstanceValid(lightBody))
			return;

		RecordSnapshotIfMissing(lightBody);
		_satchel.Remove(lightBody);
		_homeStash.Remove(lightBody);

		if (lightBody.GetParent() != this)
		{
			lightBody.GetParent()?.RemoveChild(lightBody);
			AddChild(lightBody);
		}

		lightBody.TopLevel = true;
		lightBody.Visible = true;
		lightBody.Freeze = false;
		lightBody.AddCollisionExceptionWith(this);

		bool lightShouldBeOn = CurrentRoutine != SurvivalRoutine.Resting && CurrentState != NpcState.Hiding && !ShouldKeepLightOff();
		if (lightBody is Flashlight flashlight)
		{
			flashlight.ConfigureForNpcCarry();
			flashlight.SetLightEnabled(lightShouldBeOn);

			Vector3 spawnPos = GetLanternAnchorWorldPos();
			Transform3D xform = new Transform3D(Basis.LookingAt(GetEyeForward(), Vector3.Up), spawnPos);
			flashlight.GlobalTransform = xform;
			PhysicsServer3D.BodySetState(flashlight.GetRid(), PhysicsServer3D.BodyState.Transform, xform);

			_carriedFlashlight = flashlight;
			_flashlightSpot = flashlight.SpotLight;
			_carriedLantern = null;
			_lanternLight = null;
		}
		else if (lightBody is OilLantern lantern)
		{
			lantern.ConfigureForNpcCarry(infiniteFuel: false);
			lantern.SetLightEnabled(lightShouldBeOn);

			Vector3 spawnPos = GetLanternAnchorWorldPos() - Vector3.Up * 0.125f;
			Transform3D xform = new Transform3D(Basis.Identity, spawnPos);
			lantern.GlobalTransform = xform;
			PhysicsServer3D.BodySetState(lantern.GetRid(), PhysicsServer3D.BodyState.Transform, xform);

			_carriedLantern = lantern;
			_lanternLight = lantern.LanternLight;
			_carriedFlashlight = null;
			_flashlightSpot = null;
		}
	}

	private void UnequipActiveLight()
	{
		_carriedFlashlight = null;
		_flashlightSpot = null;
		_carriedLantern = null;
		_lanternLight = null;
	}

	protected override void SetCarriedLightEnabled(bool enabled)
	{
		if (IsSimplifiedSimulation || (enabled && ShouldKeepLightOff()))
			enabled = false;

		if (_carriedFlashlight != null && IsInstanceValid(_carriedFlashlight))
			_carriedFlashlight.SetLightEnabled(enabled);
		if (_carriedLantern != null && IsInstanceValid(_carriedLantern))
			_carriedLantern.SetLightEnabled(enabled);
	}

	protected override float ComputeOwnLightIllumination(Vector3 samplePos)
	{
		if (_carriedFlashlight != null && IsInstanceValid(_carriedFlashlight) &&
			_flashlightSpot != null && IsInstanceValid(_flashlightSpot) &&
			_flashlightSpot.IsVisibleInTree() && _flashlightSpot.LightEnergy > 0.05f)
		{
			return EvaluateSpotContribution(_flashlightSpot, samplePos, _carriedFlashlight);
		}

		return base.ComputeOwnLightIllumination(samplePos);
	}

	protected override void UpdateLanternVisibilityToPlayer()
	{
		if (_carriedFlashlight != null && IsInstanceValid(_carriedFlashlight))
		{
			_isLanternVisibleToPlayer = false;
			return;
		}
		base.UpdateLanternVisibilityToPlayer();
	}

	protected override void UpdateCarriedLantern(float dt)
	{
		if (_carriedFlashlight != null && IsInstanceValid(_carriedFlashlight))
		{
			UpdateCarriedFlashlight(dt);
			return;
		}

		base.UpdateCarriedLantern(dt);
	}

	// Physics-driven carry for an equipped Flashlight: springs toward the hand anchor and aligns
	// its beam along the NPC's eye/head forward vector so the spotlight sweeps naturally.
	private void UpdateCarriedFlashlight(float dt)
	{
		float horizSpeed = new Vector2(Velocity.X, Velocity.Z).Length();
		if (_lanternHandAnchor != null)
		{
			_lanternBobPhase += dt * (horizSpeed > 0.2f ? horizSpeed * 2.4f : 1.4f);
			float bobY = horizSpeed > 0.2f ? Mathf.Sin(_lanternBobPhase) * 0.03f : Mathf.Sin(_lanternBobPhase) * 0.006f;
			_lanternHandAnchor.Position = _lanternAnchorBaseLocalPos + new Vector3(0.0f, bobY, 0.0f);
		}

		Vector3 targetPos = GetLanternAnchorWorldPos();
		Vector3 aimForward = GetEyeForward();
		Basis targetBasis = Basis.LookingAt(aimForward, Vector3.Up);

		if (_carriedFlashlight.GlobalPosition.DistanceTo(targetPos) > LanternMaxSnapDistance)
		{
			Transform3D recovered = new Transform3D(targetBasis, targetPos);
			_carriedFlashlight.GlobalTransform = recovered;
			PhysicsServer3D.BodySetState(_carriedFlashlight.GetRid(), PhysicsServer3D.BodyState.Transform, recovered);
			PhysicsServer3D.BodySetState(_carriedFlashlight.GetRid(), PhysicsServer3D.BodyState.LinearVelocity, Velocity);
			PhysicsServer3D.BodySetState(_carriedFlashlight.GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
			return;
		}

		float mass = Mathf.Max(_carriedFlashlight.Mass, 0.1f);
		Vector3 toAnchor = targetPos - _carriedFlashlight.GlobalPosition;
		Vector3 relVel = _carriedFlashlight.LinearVelocity - Velocity;
		Vector3 force = (toAnchor * FlashlightPositionStiffness - relVel * FlashlightPositionDamping + Vector3.Up * 9.8f) * mass;
		if (force.Length() > 140.0f)
			force = force.Normalized() * 140.0f;
		_carriedFlashlight.ApplyCentralForce(force);

		// Shortest-arc quaternion torque alignment so the beam tracks head sweeps smoothly
		Quaternion currentQ = _carriedFlashlight.GlobalTransform.Basis.GetRotationQuaternion();
		Quaternion targetQ = targetBasis.GetRotationQuaternion();
		Quaternion deltaQ = targetQ * currentQ.Inverse();
		if (deltaQ.W < 0.0f)
			deltaQ = new Quaternion(-deltaQ.X, -deltaQ.Y, -deltaQ.Z, -deltaQ.W);

		float angle = 2.0f * Mathf.Acos(Mathf.Clamp(deltaQ.W, -1.0f, 1.0f));
		Vector3 torque = -_carriedFlashlight.AngularVelocity * FlashlightRotationDamping;
		if (angle > 0.002f)
		{
			float sinHalf = Mathf.Sqrt(Mathf.Max(1.0f - deltaQ.W * deltaQ.W, 0.00001f));
			Vector3 axis = new Vector3(deltaQ.X, deltaQ.Y, deltaQ.Z) / sinHalf;
			torque += axis * (angle * FlashlightRotationStiffness);
		}
		_carriedFlashlight.ApplyTorque(torque * mass);
	}

	// =========================================================================
	// Helpers
	// =========================================================================

	private bool IsNearHome() => GlobalPosition.DistanceTo(_homePosition) <= HomeRadius;

	private void PruneInvalidEntries()
	{
		for (int i = _satchel.Count - 1; i >= 0; i--)
		{
			if (_satchel[i] == null || !IsInstanceValid(_satchel[i]))
				_satchel.RemoveAt(i);
		}

		for (int i = _homeStash.Count - 1; i >= 0; i--)
		{
			RigidBody3D item = _homeStash[i];
			bool takenByPlayer = _player != null && IsInstanceValid(_player) && (item == _player.HeldBody || item == _player.ChestItem);
			if (item == null || !IsInstanceValid(item) || !item.IsVisibleInTree() || takenByPlayer ||
				item.GlobalPosition.DistanceTo(_homePosition) > HomeRadius * 1.85f)
			{
				_homeStash.RemoveAt(i);
			}
		}
	}

	private static int CountInCollection(List<RigidBody3D> list, AiItemCategory category)
	{
		int count = 0;
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i] != null && IsInstanceValid(list[i]) && ItemValueCatalog.GetCategory(list[i]) == category)
				count++;
		}
		return count;
	}

	private static RigidBody3D TakeItemFromCollection(List<RigidBody3D> list, AiItemCategory category)
	{
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i] != null && IsInstanceValid(list[i]) && ItemValueCatalog.GetCategory(list[i]) == category)
			{
				RigidBody3D item = list[i];
				list.RemoveAt(i);
				return item;
			}
		}
		return null;
	}

	private static FuelSupplyItem FindFuelSupply(List<RigidBody3D> list, AiItemCategory fuelCategory)
	{
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i] is FuelSupplyItem fuel && IsInstanceValid(fuel) &&
				fuel.UsesRemaining > 0 && ItemValueCatalog.GetCategory(fuel) == fuelCategory)
			{
				return fuel;
			}
		}
		return null;
	}

	private RigidBody3D FindLowestValueSatchelItem()
	{
		RigidBody3D weakest = null;
		float weakestVal = float.MaxValue;
		for (int i = 0; i < _satchel.Count; i++)
		{
			RigidBody3D item = _satchel[i];
			if (item == null || !IsInstanceValid(item))
				continue;

			float val = ItemValueCatalog.GetEffectiveValue(item);
			if (val < weakestVal)
			{
				weakestVal = val;
				weakest = item;
			}
		}
		return weakest;
	}

	private void DropLowestValueSatchelItemAt(Vector3 worldPos)
	{
		RigidBody3D weakest = FindLowestValueSatchelItem();
		if (weakest != null)
		{
			_satchel.Remove(weakest);
			DropItemIntoWorld(weakest, worldPos + Vector3.Up * 0.25f);
		}
	}

	private void RecordSnapshotIfMissing(RigidBody3D body)
	{
		ulong id = body.GetInstanceId();
		if (_physicsSnapshots.ContainsKey(id))
			return;

		_physicsSnapshots[id] = new ItemPhysicsSnapshot
		{
			CollisionLayer = body.CollisionLayer != 0 ? body.CollisionLayer : 1u,
			CollisionMask = body.CollisionMask != 0 ? body.CollisionMask : 1u,
			LinearDamp = body.LinearDamp,
			AngularDamp = body.AngularDamp,
			OriginalWorldParent = body.GetParent()
		};
	}

	private void RecordDefaultSnapshot(RigidBody3D body)
	{
		ulong id = body.GetInstanceId();
		_physicsSnapshots[id] = new ItemPhysicsSnapshot
		{
			CollisionLayer = body.CollisionLayer != 0 ? body.CollisionLayer : 1u,
			CollisionMask = body.CollisionMask != 0 ? body.CollisionMask : 1u,
			LinearDamp = body.LinearDamp,
			AngularDamp = body.AngularDamp,
			OriginalWorldParent = GetParent()
		};
	}

	private ItemPhysicsSnapshot GetOrCreateSnapshot(RigidBody3D body)
	{
		ulong id = body.GetInstanceId();
		if (_physicsSnapshots.TryGetValue(id, out ItemPhysicsSnapshot snap))
			return snap;

		return new ItemPhysicsSnapshot
		{
			CollisionLayer = 1u,
			CollisionMask = 1u,
			LinearDamp = 0.0f,
			AngularDamp = 0.0f,
			OriginalWorldParent = GetParent()
		};
	}
}
