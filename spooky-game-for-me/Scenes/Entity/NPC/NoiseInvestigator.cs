using Godot;
using System;
using System.Collections.Generic;

// Simple sound-investigating NPC that spawns in the 2x2 landmark chamber.
// Listens to AcousticSystem.SoundEmitted, evaluates each noise through the exact same
// wall-thickness + corner-bounce acoustics the player hears, and follows corridor waypoints
// from CatacombGenerator to inspect the source before returning home.
public partial class NoiseInvestigator : CharacterBody3D
{
	public enum NpcState
	{
		Idle,
		InvestigatingMove,
		InvestigatingLook,
		Returning
	}

	[ExportGroup("Hearing & Reaction")]
	[Export] public float HearingThreshold = 0.10f;       // Minimum perceived loudness needed to grab attention
	[Export] public float UrgentLoudnessThreshold = 0.48f; // Loud noises (tin cans, sprinting) make it move faster
	[Export] public float InvestigateLookDuration = 4.5f;
	[Export] public float RetargetCooldown = 0.55f;
	[Export] public bool DebugPrintHearing = false;

	[ExportGroup("Movement")]
	[Export] public float WalkSpeed = 2.05f;
	[Export] public float AlertSpeed = 3.15f;
	[Export] public float TurnSpeed = 5.5f;
	[Export] public float WaypointReachRadius = 0.42f;
	[Export] public float Gravity = 18.0f;

	[ExportGroup("Footstep Acoustics")]
	[Export] public AudioStream FootstepSound;
	[Export] public float StrideDistance = 1.45f;

	public NpcState CurrentState { get; private set; } = NpcState.Idle;

	private CatacombGenerator _generator;
	private Node3D _head;
	private Vector3 _homePosition;

	private readonly List<Vector3> _path = new();
	private int _pathIndex;
	private float _activeMoveSpeed;
	private float _lookTimer;
	private float _lookClock;
	private float _retargetTimer;
	private float _currentTargetLoudness;
	private float _stepDistanceAccum;

	public void Initialize(CatacombGenerator generator, Vector3 homePosition)
	{
		_generator = generator;
		_homePosition = homePosition;
	}

	public override void _Ready()
	{
		_head = GetNodeOrNull<Node3D>("Head");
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
		// Don't react to our own footsteps
		if (soundEvent.Source == this || AcousticSystem.Instance == null)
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

		if (DebugPrintHearing)
		{
			GD.Print($"[NoiseInvestigator] Heard {soundEvent.SoundType} (perceived={perception.PerceivedLoudness:F2}, walls={perception.WallCount}, bounces={perception.BounceCount})");
		}

		_currentTargetLoudness = perception.PerceivedLoudness;
		_retargetTimer = RetargetCooldown;
		_activeMoveSpeed = perception.PerceivedLoudness >= UrgentLoudnessThreshold ? AlertSpeed : WalkSpeed;

		SetPathTo(soundEvent.Position);
		CurrentState = NpcState.InvestigatingMove;
	}

	public override void _PhysicsProcess(double delta)
	{
		float dt = (float)delta;
		_lookClock += dt;

		if (_retargetTimer > 0.0f)
			_retargetTimer = Mathf.Max(0.0f, _retargetTimer - dt);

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

		Velocity = vel;
		MoveAndSlide();

		UpdateFootsteps(dt);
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
