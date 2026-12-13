using Godot;
using System;

public partial class PhysicsSoundEmitter : Node
{
	[Export] public AudioStream ImpactSound;
	[Export] public float MinImpactSpeed = 0.95f;
	[Export] public float MaxImpactSpeed = 9.0f;
	[Export] public float LoudnessMultiplier = 0.85f;
	[Export] public float MaxSoundRange = 16.0f;
	[Export] public float CooldownSeconds = 0.14f;
	[Export] public float PitchMin = 1.15f;
	[Export] public float PitchMax = 1.45f;
	[Export] public float VolumeDbOffset = -2.0f;

	private RigidBody3D _body;
	private Vector3 _prevVelocity;
	private float _cooldownTimer;

	public override void _Ready()
	{
		_body = GetParent<RigidBody3D>();
		if (_body == null)
			return;

		ImpactSound ??= GD.Load<AudioStream>("res://Assets/SoundAssets/Footstep.ogg");

		_body.ContactMonitor = true;
		if (_body.MaxContactsReported < 4)
			_body.MaxContactsReported = 4;

		_body.BodyEntered += OnBodyEntered;
	}

	public override void _PhysicsProcess(double delta)
	{
		if (_body == null)
			return;

		if (_cooldownTimer > 0.0f)
			_cooldownTimer -= (float)delta;

		_prevVelocity = _body.LinearVelocity;
	}

	private void OnBodyEntered(Node other)
	{
		if (_body == null || _cooldownTimer > 0.0f)
			return;

		float impactSpeed = (_prevVelocity - _body.LinearVelocity).Length();
		if (impactSpeed < MinImpactSpeed)
			impactSpeed = _prevVelocity.Length();

		if (impactSpeed < MinImpactSpeed)
			return;

		_cooldownTimer = CooldownSeconds;

		float speedT = Mathf.Clamp((impactSpeed - MinImpactSpeed) / Mathf.Max(0.1f, MaxImpactSpeed - MinImpactSpeed), 0.0f, 1.0f);
		float massFactor = Mathf.Clamp(Mathf.Sqrt(_body.Mass), 0.55f, 2.0f);
		float loudness = Mathf.Clamp((0.25f + speedT * 0.85f) * massFactor * LoudnessMultiplier, 0.12f, 1.8f);
		float range = Mathf.Lerp(MaxSoundRange * 0.4f, MaxSoundRange, speedT);

		AcousticSystem.Instance?.EmitSound(
			_body.GlobalPosition,
			loudness,
			range,
			AcousticSoundType.PropImpact,
			_body,
			ImpactSound,
			PitchMin,
			PitchMax,
			volumeDbOffset: VolumeDbOffset
		);
	}
}
