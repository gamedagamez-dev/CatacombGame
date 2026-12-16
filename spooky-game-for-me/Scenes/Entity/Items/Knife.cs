using Godot;
using System.Collections.Generic;

// Rare physics-based melee knife. Player stabs and thrown knives deal damage through real Jolt
// RigidBody3D collisions (no instant raycast hitscan), while NPCs carrying a knife can also inflict
// knife injury and damage.
public partial class Knife : RigidBody3D, IAiValuableItem
{
	[Export] public float Damage = 36.0f;
	[Export] public float InjuryAmount = 0.42f;
	[Export] public float AttackCooldown = 0.65f;
	[Export] public float ActiveSwingWindow = 0.26f;
	[Export] public float StabImpulseSpeed = 11.5f;
	[Export] public float MinThrownHitSpeed = 3.0f;
	[Export] public AudioStream SwingSound;
	[Export] public AudioStream HitSound;

	[ExportGroup("AI Evaluation")]
	[Export] public int AiItemValue = ItemValueCatalog.DefaultKnifeValue;

	public AiItemCategory ItemCategory => AiItemCategory.Weapon;
	public int BaseAiValue => AiItemValue;
	public float GetEffectiveAiValue() => BaseAiValue;

	public float SwingAnimProgress { get; private set; }
	public bool IsSwinging => _activeSwingTimer > 0.0f;

	private readonly HashSet<ulong> _hitTargetsThisSwing = new();
	private Node3D _activeAttacker;
	private float _cooldownTimer;
	private float _activeSwingTimer;
	private float _thrownWindowTimer;
	private float _looseHitCooldown;

	public override void _Ready()
	{
		ContactMonitor = true;
		if (MaxContactsReported < 8)
			MaxContactsReported = 8;
		ContinuousCd = true;

		if (SwingSound == null && ResourceLoader.Exists("res://Assets/SoundAssets/Footstep.ogg"))
		{
			SwingSound = ResourceLoader.Load<AudioStream>("res://Assets/SoundAssets/Footstep.ogg");
		}
		if (HitSound == null && ResourceLoader.Exists("res://Assets/SoundAssets/TinCanFalling.ogg"))
		{
			HitSound = ResourceLoader.Load<AudioStream>("res://Assets/SoundAssets/TinCanFalling.ogg");
		}

		BodyEntered += OnBodyEntered;
	}

	public override void _ExitTree()
	{
		BodyEntered -= OnBodyEntered;
	}

	public override void _PhysicsProcess(double delta)
	{
		float dt = (float)delta;
		if (_cooldownTimer > 0.0f)
			_cooldownTimer = Mathf.Max(0.0f, _cooldownTimer - dt);

		if (_looseHitCooldown > 0.0f)
			_looseHitCooldown = Mathf.Max(0.0f, _looseHitCooldown - dt);

		if (SwingAnimProgress > 0.0f)
			SwingAnimProgress = Mathf.Max(0.0f, SwingAnimProgress - dt * 4.2f);

		if (_activeSwingTimer > 0.0f)
		{
			_activeSwingTimer = Mathf.Max(0.0f, _activeSwingTimer - dt);

			// Also poll ongoing contacts so a stab started while already brushing against an enemy still registers
			var contacts = GetCollidingBodies();
			for (int i = 0; i < contacts.Count; i++)
			{
				TryApplyPhysicsHit(contacts[i]);
			}

			if (_activeSwingTimer <= 0.0f)
			{
				_hitTargetsThisSwing.Clear();
				if (_thrownWindowTimer <= 0.0f)
					_activeAttacker = null;
			}
		}

		if (_thrownWindowTimer > 0.0f)
		{
			_thrownWindowTimer = Mathf.Max(0.0f, _thrownWindowTimer - dt);
			if (_thrownWindowTimer <= 0.0f && _activeSwingTimer <= 0.0f)
			{
				_activeAttacker = null;
				_hitTargetsThisSwing.Clear();
			}
		}
	}

	// Starts a physics-driven forward stab when the player presses use_item while holding this knife.
	// Actual hit detection happens when the knife RigidBody3D physically collides with an enemy.
	public bool TryAttackByPlayer(Player3d player)
	{
		if (player == null || !IsInstanceValid(player) || _cooldownTimer > 0.0f)
			return false;

		Camera3D cam = player.GetNodeOrNull<Camera3D>("Head/Camera3D");
		if (cam == null)
			return false;

		_cooldownTimer = AttackCooldown;
		SwingAnimProgress = 1.0f;
		_activeSwingTimer = ActiveSwingWindow;
		_activeAttacker = player;
		_hitTargetsThisSwing.Clear();

		Vector3 forward = -cam.GlobalTransform.Basis.Z.Normalized();
		ApplyCentralImpulse(forward * Mathf.Max(Mass, 0.15f) * StabImpulseSpeed);

		AcousticSystem.Instance?.EmitSound(
			GlobalPosition,
			0.26f,
			7.5f,
			AcousticSoundType.ItemUse,
			player,
			SwingSound,
			1.45f,
			1.70f,
			-7.5f
		);

		return true;
	}

	// Marks the knife as thrown so a physical impact mid-flight credits the thrower and injures enemies.
	public void NotifyThrownBy(Node3D thrower)
	{
		_activeAttacker = thrower;
		_thrownWindowTimer = 1.6f;
		_hitTargetsThisSwing.Clear();
	}

	private void OnBodyEntered(Node body)
	{
		TryApplyPhysicsHit(body);
	}

	private void TryApplyPhysicsHit(Node body)
	{
		if (body == null || !IsInstanceValid(body))
			return;

		bool inActiveSwing = _activeSwingTimer > 0.0f && SwingAnimProgress > 0.12f;
		Node3D attacker = (_activeAttacker != null && IsInstanceValid(_activeAttacker)) ? _activeAttacker : null;

		NoiseInvestigator npc = FindNpcOwner(body);
		if (npc != null && !npc.IsDead && npc != attacker)
		{
			ulong targetId = npc.GetInstanceId();
			if (_hitTargetsThisSwing.Contains(targetId))
				return;

			float relSpeed = (LinearVelocity - npc.Velocity).Length();
			if (!inActiveSwing && (relSpeed < MinThrownHitSpeed || _looseHitCooldown > 0.0f))
				return;

			_hitTargetsThisSwing.Add(targetId);
			_looseHitCooldown = 0.25f;

			// Scale thrown hits slightly with impact speed while keeping held stabs full damage
			float damageScale = inActiveSwing ? 1.0f : Mathf.Clamp(relSpeed / 7.5f, 0.55f, 1.15f);
			npc.TakeDamage(Damage * damageScale, attacker, isKnifeAttack: true, injuryDelta: InjuryAmount * damageScale);

			// Physical impact recoil so the blade feels like it struck solid resistance
			LinearVelocity *= -0.22f;

			AcousticSystem.Instance?.EmitSound(
				GlobalPosition,
				0.62f,
				15.0f,
				AcousticSoundType.PropImpact,
				attacker ?? (Node3D)this,
				HitSound,
				0.58f,
				0.74f,
				-3.5f
			);
			return;
		}

		// Allow a fast-moving knife thrown/launched by someone else to injure the player physically
		if (body is Player3d player && player != attacker && !inActiveSwing && _looseHitCooldown <= 0.0f)
		{
			float relSpeed = (LinearVelocity - player.LinearVelocity).Length();
			if (relSpeed < MinThrownHitSpeed)
				return;

			ulong targetId = player.GetInstanceId();
			if (_hitTargetsThisSwing.Contains(targetId))
				return;

			_hitTargetsThisSwing.Add(targetId);
			_looseHitCooldown = 0.35f;

			float damageScale = Mathf.Clamp(relSpeed / 7.5f, 0.55f, 1.15f);
			player.Health?.TakeDamage(Damage * damageScale, attacker ?? (Node3D)this, "Knife");
			LinearVelocity *= -0.22f;

			AcousticSystem.Instance?.EmitSound(
				GlobalPosition,
				0.62f,
				15.0f,
				AcousticSoundType.PropImpact,
				attacker ?? (Node3D)this,
				HitSound,
				0.58f,
				0.74f,
				-3.5f
			);
		}
	}

	// Allows an NPC carrying this knife to inflict knife injury/damage on the player or another NPC.
	public void ApplyAttackByNpc(NoiseInvestigator attacker, Node3D target)
	{
		if (attacker == null || target == null || !IsInstanceValid(target))
			return;

		if (target is NoiseInvestigator otherNpc && !otherNpc.IsDead)
		{
			otherNpc.TakeDamage(Damage, attacker, isKnifeAttack: true, injuryDelta: InjuryAmount);
		}
		else if (target is Player3d player)
		{
			player.Health?.TakeDamage(Damage, attacker, "Knife");
		}

		AcousticSystem.Instance?.EmitSound(
			target.GlobalPosition + Vector3.Up * 0.9f,
			0.65f,
			16.0f,
			AcousticSoundType.PropImpact,
			attacker,
			HitSound,
			0.62f,
			0.78f,
			-3.0f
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
