using Godot;
using System.Collections.Generic;

// Jolt physics-driven hand sphere (RigidBody3D) used by both the player and enemies.
// Driven toward a target pose via spring-damper forces so hands have real inertia, collide
// with walls and props, and deal speed-scaled melee damage on genuine physics impacts.
public partial class PhysicsHand : RigidBody3D
{
	private Node3D _ownerNode;
	private CollisionObject3D _ownerBody;
	private CollisionObject3D _ignoredItem;
	private CollisionShape3D _collisionShape;
	private MeshInstance3D _meshInstance;
	private RigidBody3D _attachedItem;
	private Vector3 _attachedLocalOffset;
	private bool _isActive = true;

	private bool _isArmed;
	private float _armTimer;
	private float _baseDamage = 14.0f;
	private float _baseInjury = 0.10f;
	private float _minImpactSpeed = 1.6f;
	private float _wallThudCooldown;
	private bool _canHitNpcs;
	private bool _canHitPlayer;
	private readonly HashSet<ulong> _hitTargets = new();

	private AudioStream _impactSound;

	public bool IsArmed => _isArmed && _armTimer > 0.0f;

	public void Configure(
		Node3D ownerNode,
		CollisionObject3D ownerBody,
		float radius,
		float mass,
		Color albedoColor,
		bool castShadow,
		bool canHitNpcs,
		bool canHitPlayer,
		AudioStream impactSound = null)
	{
		_ownerNode = ownerNode;
		_ownerBody = ownerBody;
		_canHitNpcs = canHitNpcs;
		_canHitPlayer = canHitPlayer;
		_impactSound = impactSound;

		TopLevel = true;
		Mass = Mathf.Max(mass, 0.25f);
		GravityScale = 0.0f;
		LockRotation = true;
		CanSleep = false;
		ContinuousCd = true;
		ContactMonitor = true;
		MaxContactsReported = 6;
		LinearDamp = 0.5f;

		// Layer 0 keeps hands out of grab raycasts; Mask hits world/props (1) plus combat targets (2/4)
		CollisionLayer = 0u;
		uint mask = 1u;
		if (canHitPlayer) mask |= 2u;
		if (canHitNpcs) mask |= 4u;
		CollisionMask = mask;

		var mat = new StandardMaterial3D
		{
			AlbedoColor = albedoColor,
			Roughness = 0.80f,
			Metallic = 0.0f
		};
		var sphereMesh = new SphereMesh
		{
			Radius = radius,
			Height = radius * 2.0f,
			RadialSegments = 14,
			Rings = 8
		};

		_meshInstance = new MeshInstance3D
		{
			Name = "HandMesh",
			Mesh = sphereMesh,
			MaterialOverride = mat,
			CastShadow = castShadow
				? GeometryInstance3D.ShadowCastingSetting.On
				: GeometryInstance3D.ShadowCastingSetting.Off
		};
		AddChild(_meshInstance);

		_collisionShape = new CollisionShape3D
		{
			Name = "HandCollider",
			Shape = new SphereShape3D { Radius = radius }
		};
		AddChild(_collisionShape);

		if (_ownerBody != null && IsInstanceValid(_ownerBody))
			AddCollisionExceptionWith(_ownerBody);

		BodyEntered += OnBodyEntered;
	}

	public override void _ExitTree()
	{
		BodyEntered -= OnBodyEntered;
	}

	public void SetIgnoredItem(CollisionObject3D item)
	{
		if (_ignoredItem == item)
			return;

		if (_ignoredItem != null && IsInstanceValid(_ignoredItem))
			RemoveCollisionExceptionWith(_ignoredItem);

		_ignoredItem = item;
		if (_ignoredItem != null && IsInstanceValid(_ignoredItem))
			AddCollisionExceptionWith(_ignoredItem);
	}

	public void SetActive(bool active)
	{
		_isActive = active;
		Visible = active;
		if (!active)
		{
			_attachedItem = null;
			Freeze = true;
			if (_collisionShape != null)
				_collisionShape.Disabled = true;
			Disarm();
			LinearVelocity = Vector3.Zero;
		}
		else if (_attachedItem == null)
		{
			Freeze = false;
			if (_collisionShape != null)
				_collisionShape.Disabled = false;
		}
	}

	// Locks the hand onto a held physics RigidBody3D's grip point so the hand and held object
	// share the exact same physics motion, sway, and inertia without double-spring lag.
	public void AttachToHeldItem(RigidBody3D item, Vector3 localGripOffset)
	{
		if (item == null || !IsInstanceValid(item))
		{
			DetachFromHeldItem();
			return;
		}

		_attachedItem = item;
		_attachedLocalOffset = localGripOffset;
		Disarm();
		Freeze = true;
		if (_collisionShape != null)
			_collisionShape.Disabled = true;

		SyncAttachedTransform();
	}

	public void DetachFromHeldItem()
	{
		if (_attachedItem == null)
			return;

		Vector3 inheritVel = IsInstanceValid(_attachedItem) ? _attachedItem.LinearVelocity : Vector3.Zero;
		Vector3 worldPos = GlobalPosition;
		_attachedItem = null;

		if (_isActive)
		{
			Freeze = false;
			if (_collisionShape != null)
				_collisionShape.Disabled = false;
			TeleportTo(worldPos, inheritVel);
		}
	}

	public override void _Process(double delta)
	{
		if (_isActive && _attachedItem != null)
			SyncAttachedTransform();
	}

	public override void _PhysicsProcess(double delta)
	{
		if (_isActive && _attachedItem != null)
			SyncAttachedTransform();
	}

	private void SyncAttachedTransform()
	{
		if (_attachedItem == null || !IsInstanceValid(_attachedItem))
		{
			DetachFromHeldItem();
			return;
		}

		GlobalPosition = _attachedItem.ToGlobal(_attachedLocalOffset);
	}

	public void TeleportTo(Vector3 worldPos, Vector3 inheritVelocity)
	{
		Transform3D xform = new Transform3D(Basis.Identity, worldPos);
		GlobalTransform = xform;
		PhysicsServer3D.BodySetState(GetRid(), PhysicsServer3D.BodyState.Transform, xform);
		PhysicsServer3D.BodySetState(GetRid(), PhysicsServer3D.BodyState.LinearVelocity, inheritVelocity);
		PhysicsServer3D.BodySetState(GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);
	}

	public void ArmPunch(float baseDamage, float baseInjury, float windowSeconds, float minImpactSpeed = 1.6f)
	{
		DetachFromHeldItem();
		_isArmed = true;
		_armTimer = windowSeconds;
		_baseDamage = baseDamage;
		_baseInjury = baseInjury;
		_minImpactSpeed = minImpactSpeed;
		_hitTargets.Clear();
	}

	public void Disarm()
	{
		_isArmed = false;
		_armTimer = 0.0f;
		_hitTargets.Clear();
	}

	public void LaunchPunchImpulse(Vector3 worldDir, float speed)
	{
		if (worldDir.LengthSquared() < 0.0001f)
			return;
		ApplyCentralImpulse(worldDir.Normalized() * speed * Mass);
	}

	// Spring-damper steering in world space so the hand tracks its desired pose with real physics inertia
	public void DriveToward(
		Vector3 targetWorldPos,
		Vector3 ownerVelocity,
		float dt,
		float stiffness = 190.0f,
		float damping = 22.0f,
		float maxAccel = 140.0f,
		float maxSnapDist = 1.35f)
	{
		if (!_isActive)
			return;

		if (_attachedItem != null)
			DetachFromHeldItem();

		if (Freeze)
			return;

		if (_wallThudCooldown > 0.0f)
			_wallThudCooldown = Mathf.Max(0.0f, _wallThudCooldown - dt);

		if (_isArmed)
		{
			_armTimer -= dt;
			var contacts = GetCollidingBodies();
			for (int i = 0; i < contacts.Count; i++)
			{
				TryResolveHit(contacts[i]);
			}
			if (_armTimer <= 0.0f)
				Disarm();
		}

		Vector3 toTarget = targetWorldPos - GlobalPosition;
		if (toTarget.Length() > maxSnapDist)
		{
			TeleportTo(targetWorldPos, ownerVelocity);
			return;
		}

		Vector3 relVel = LinearVelocity - ownerVelocity;
		Vector3 accel = toTarget * stiffness - relVel * damping;
		if (accel.Length() > maxAccel)
			accel = accel.Normalized() * maxAccel;

		ApplyCentralForce(accel * Mass);
	}

	private void OnBodyEntered(Node other)
	{
		if (!_isArmed || _armTimer <= 0.0f)
			return;

		TryResolveHit(other);
	}

	private void TryResolveHit(Node other)
	{
		if (other == null || !IsInstanceValid(other) || other == _ownerNode || other == _ownerBody || other == _ignoredItem)
			return;

		Node3D attacker = (_ownerNode != null && IsInstanceValid(_ownerNode)) ? _ownerNode : null;

		if (_canHitNpcs)
		{
			NoiseInvestigator npc = FindNpcOwner(other);
			if (npc != null && !npc.IsDead && npc != attacker)
			{
				ulong id = npc.GetInstanceId();
				if (_hitTargets.Contains(id))
					return;

				float relSpeed = (LinearVelocity - npc.Velocity).Length();
				if (relSpeed < _minImpactSpeed)
					return;

				float speedScale = Mathf.Clamp(relSpeed / 5.5f, 0.50f, 1.65f);
				float damage = _baseDamage * speedScale;
				float injury = _baseInjury * Mathf.Clamp(speedScale, 0.65f, 1.45f);

				_hitTargets.Add(id);
				npc.TakeDamage(damage, attacker, isKnifeAttack: false, injuryDelta: injury);

				// Physical rebound on the fist so punches feel solid
				LinearVelocity *= -0.30f;
				EmitImpactSound(GlobalPosition, 0.54f, 12.5f, 0.72f, 0.88f, -3.5f);
				return;
			}
		}

		if (_canHitPlayer && other is Player3d player && player != attacker && (player.Health == null || !player.Health.IsDead))
		{
			ulong id = player.GetInstanceId();
			if (_hitTargets.Contains(id))
				return;

			float relSpeed = (LinearVelocity - player.LinearVelocity).Length();
			if (relSpeed < _minImpactSpeed)
				return;

			float speedScale = Mathf.Clamp(relSpeed / 5.0f, 0.55f, 1.45f);
			float damage = _baseDamage * speedScale;

			_hitTargets.Add(id);
			player.Health?.TakeDamage(damage, attacker ?? (Node3D)this, attacker != null ? attacker.Name : "Punch");

			// Physical knockback shove on the player capsule + fist rebound
			Vector3 pushDir = LinearVelocity;
			pushDir.Y = 0.0f;
			if (pushDir.LengthSquared() > 0.01f)
				player.ApplyCentralImpulse(pushDir.Normalized() * Mathf.Clamp(relSpeed * 0.55f, 1.2f, 3.8f) * player.Mass);

			LinearVelocity *= -0.30f;
			EmitImpactSound(GlobalPosition, 0.58f, 13.0f, 0.66f, 0.82f, -3.0f);
			return;
		}

		// Punching a solid wall or heavy static surface emits a muffled physical thud
		if (_wallThudCooldown <= 0.0f && other is StaticBody3D && LinearVelocity.Length() >= 2.6f)
		{
			_wallThudCooldown = 0.25f;
			LinearVelocity *= -0.22f;
			EmitImpactSound(GlobalPosition, 0.36f, 9.5f, 0.68f, 0.84f, -6.5f);
		}
	}

	private void EmitImpactSound(Vector3 pos, float loudness, float range, float pitchMin, float pitchMax, float dbOffset)
	{
		AcousticSystem.Instance?.EmitSound(
			pos,
			loudness,
			range,
			AcousticSoundType.PropImpact,
			_ownerNode ?? this,
			_impactSound,
			pitchMin,
			pitchMax,
			dbOffset
		);
	}

	private static NoiseInvestigator FindNpcOwner(Node node)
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
}
