using Godot;
using System.Collections.Generic;

// Reusable physics-collision damage component attached to any RigidBody3D when thrown or swung.
// Computes dynamic damage from actual impact speed and object mass (kinetic energy), enabling
// NPC collisions while armed and restoring the prop's original collision mask once it settles.
public partial class ThrownImpactDamage : Node
{
	private const float MinThrownSpeed = 2.4f;
	private const float MinSwingSpeed = 1.4f;
	private const float DamageScale = 1.65f;
	private const float MinDamage = 4.0f;
	private const float MaxDamage = 55.0f;

	private RigidBody3D _body;
	private Node3D _attacker;
	private bool _isMeleeSwing;
	private float _activeTimer;
	private uint _savedCollisionMask;
	private bool _hasSavedMask;
	private readonly HashSet<ulong> _hitTargets = new();

	private static AudioStream _defaultImpactSound;

	public static ThrownImpactDamage Arm(RigidBody3D body, Node3D attacker, bool isMeleeSwing, float windowSeconds = 2.2f)
	{
		if (body == null || !IsInstanceValid(body))
			return null;

		ThrownImpactDamage tracker = body.GetNodeOrNull<ThrownImpactDamage>("ThrownImpactDamage");
		if (tracker == null)
		{
			tracker = new ThrownImpactDamage { Name = "ThrownImpactDamage" };
			body.AddChild(tracker);
		}

		tracker.Activate(body, attacker, isMeleeSwing, windowSeconds);
		return tracker;
	}

	private void Activate(RigidBody3D body, Node3D attacker, bool isMeleeSwing, float windowSeconds)
	{
		if (_body != body)
		{
			if (_body != null && IsInstanceValid(_body))
				_body.BodyEntered -= OnBodyEntered;

			_body = body;
			_body.BodyEntered += OnBodyEntered;
		}

		if (!_hasSavedMask)
		{
			_savedCollisionMask = _body.CollisionMask;
			_hasSavedMask = true;
		}

		_body.ContactMonitor = true;
		if (_body.MaxContactsReported < 6)
			_body.MaxContactsReported = 6;
		_body.ContinuousCd = true;

		// Ensure the prop physically collides with NPCs (layer 4) and Player (layer 2) while armed
		_body.CollisionMask = _savedCollisionMask | 4u | 2u;

		_attacker = attacker;
		_isMeleeSwing = isMeleeSwing;
		_activeTimer = windowSeconds;
		_hitTargets.Clear();

		if (_defaultImpactSound == null && ResourceLoader.Exists("res://Assets/SoundAssets/TinCanFalling.ogg"))
		{
			_defaultImpactSound = ResourceLoader.Load<AudioStream>("res://Assets/SoundAssets/TinCanFalling.ogg");
		}
	}

	public override void _ExitTree()
	{
		if (_body != null && IsInstanceValid(_body))
		{
			_body.BodyEntered -= OnBodyEntered;
			RestoreMask();
		}
	}

	public override void _PhysicsProcess(double delta)
	{
		if (_activeTimer <= 0.0f || _body == null || !IsInstanceValid(_body))
			return;

		_activeTimer -= (float)delta;

		if (_isMeleeSwing)
		{
			var contacts = _body.GetCollidingBodies();
			for (int i = 0; i < contacts.Count; i++)
			{
				TryApplyImpact(contacts[i]);
			}
		}

		if (_activeTimer <= 0.0f)
		{
			RestoreMask();
			_hitTargets.Clear();
			_attacker = null;
			_isMeleeSwing = false;
		}
	}

	private void RestoreMask()
	{
		if (_hasSavedMask && _body != null && IsInstanceValid(_body))
		{
			_body.CollisionMask = _savedCollisionMask;
			_hasSavedMask = false;
		}
	}

	private void OnBodyEntered(Node other)
	{
		if (_activeTimer <= 0.0f)
			return;

		TryApplyImpact(other);
	}

	private void TryApplyImpact(Node other)
	{
		if (other == null || !IsInstanceValid(other) || _body == null || !IsInstanceValid(_body))
			return;

		Node3D attacker = (_attacker != null && IsInstanceValid(_attacker)) ? _attacker : null;
		float minSpeed = _isMeleeSwing ? MinSwingSpeed : MinThrownSpeed;
		float mass = Mathf.Max(_body.Mass, 0.08f);

		NoiseInvestigator npc = FindNpcOwner(other);
		if (npc != null && !npc.IsDead && npc != attacker)
		{
			ulong targetId = npc.GetInstanceId();
			if (_hitTargets.Contains(targetId))
				return;

			float relSpeed = (_body.LinearVelocity - npc.Velocity).Length();
			// During a held melee swing, enforce a minimum swing momentum even if the prop was already close
			float effectiveSpeed = _isMeleeSwing ? Mathf.Max(relSpeed, 3.8f) : relSpeed;
			if (!_isMeleeSwing && relSpeed < minSpeed)
				return;

			float kinetic = 0.5f * mass * effectiveSpeed * effectiveSpeed;
			float damage = Mathf.Clamp(kinetic * DamageScale, MinDamage, MaxDamage);
			float injuryDelta = Mathf.Clamp(damage / 115.0f, 0.04f, 0.36f);

			_hitTargets.Add(targetId);
			npc.TakeDamage(damage, attacker, isKnifeAttack: false, injuryDelta: injuryDelta);

			// Physical rebound on impact
			_body.LinearVelocity *= -0.25f;

			AcousticSystem.Instance?.EmitSound(
				_body.GlobalPosition,
				Mathf.Clamp(0.32f + damage * 0.015f, 0.35f, 0.90f),
				Mathf.Clamp(10.0f + damage * 0.22f, 10.0f, 20.0f),
				AcousticSoundType.PropImpact,
				attacker ?? (Node3D)_body,
				_defaultImpactSound,
				0.72f,
				0.96f,
				-4.0f
			);
			return;
		}

		// Allow fast thrown objects from another source to injure the player
		if (!_isMeleeSwing && other is Player3d player && player != attacker && (player.Health == null || !player.Health.IsDead))
		{
			ulong targetId = player.GetInstanceId();
			if (_hitTargets.Contains(targetId))
				return;

			float relSpeed = (_body.LinearVelocity - player.LinearVelocity).Length();
			if (relSpeed < minSpeed)
				return;

			float kinetic = 0.5f * mass * relSpeed * relSpeed;
			float damage = Mathf.Clamp(kinetic * DamageScale, MinDamage, MaxDamage);

			_hitTargets.Add(targetId);
			player.Health?.TakeDamage(damage, attacker ?? (Node3D)_body, _body.Name);
			_body.LinearVelocity *= -0.25f;

			AcousticSystem.Instance?.EmitSound(
				_body.GlobalPosition,
				0.55f,
				14.0f,
				AcousticSoundType.PropImpact,
				attacker ?? (Node3D)_body,
				_defaultImpactSound,
				0.72f,
				0.96f,
				-4.0f
			);
		}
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
