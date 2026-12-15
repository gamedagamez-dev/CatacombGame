using Godot;
using System;

// Tracks the player's three core survival needs (Hunger, Thirst, Fatigue), automatic exertion-scaled
// need drain, bed rest recovery, time-since timers, passive sensory cues (stomach rumbles, dry
// swallows, heavy eyelids, subtle tremor/sway), and the active hold-V "check yourself" overlay.
public partial class PlayerNeeds : Node
{
	public enum NeedStage
	{
		Fine = 0,
		Mild = 1,
		High = 2,
		Critical = 3
	}

	[ExportGroup("Needs (0 = Fine, 1 = Critical)")]
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float Hunger = 0.0f;
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float Thirst = 0.0f;
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float Fatigue = 0.0f;

	[ExportGroup("Need Drain Rates")]
	[Export] public bool EnableNeedsDrain = true;
	[Export] public float HungerDrainPerMinute = 0.045f;
	[Export] public float ThirstDrainPerMinute = 0.065f;
	[Export] public float FatigueDrainPerMinute = 0.040f;
	[Export] public float SprintHungerMultiplier = 1.6f;
	[Export] public float SprintThirstMultiplier = 2.4f;
	[Export] public float SprintFatigueMultiplier = 2.6f;
	[Export] public float CrouchOrProneFatigueMultiplier = 1.35f;
	[Export] public float IdleDrainMultiplier = 0.65f;
	[Export] public float RestingHungerThirstMultiplier = 0.45f;

	[ExportGroup("Time-Since Tracking")]
	[Export] public float TimeSinceLastAteSeconds = 0.0f;
	[Export] public float TimeSinceLastDrankSeconds = 0.0f;
	[Export] public float TimeSinceLastRestedSeconds = 0.0f;
	[Export] public float ElapsedTimeScale = 1.0f; // 1.0 = real-time seconds; raise later for accelerated game time

	[ExportGroup("Check Yourself (Hold V)")]
	[Export] public float CheckSelfFadeInSpeed = 3.2f;
	[Export] public float CheckSelfFadeOutSpeed = 5.5f;

	[ExportGroup("Passive Sensory Cues")]
	[Export] public bool EnablePassiveCues = true;
	[Export] public bool EmitCriticalStomachNoiseToAi = true;
	[Export] public bool EmitCriticalBreathingNoiseToAi = true;

	[ExportGroup("Maxed-Out Consequences")]
	[Export] public float MicroSleepDurationSeconds = 5.5f;
	[Export] public float MicroSleepCooldownSeconds = 18.0f;
	[Export] public float MicroSleepFatigueRelief = 0.08f;
	[Export] public float StarvationGraceSeconds = 12.0f;

	[ExportGroup("Optional Custom Audio Overrides")]
	[Export] public AudioStream StomachRumbleAudio;
	[Export] public AudioStream DrySwallowAudio;
	[Export] public AudioStream TiredExhaleAudio;
	[Export] public AudioStream CheckBreathAudio;

	public NeedStage HungerStage => EvaluateStage(Hunger);
	public NeedStage ThirstStage => EvaluateStage(Thirst);
	public NeedStage FatigueStage => EvaluateStage(Fatigue);

	public bool IsCheckingSelf => _isHoldingCheckSelf;
	public float CheckSelfFocus => _checkSelfFocus;
	public bool IsResting => _isResting;
	public bool IsBlackedOut => _microSleepTimer > 0.0f;
	public bool IsCollapsed => _isCollapsed;
	public bool CanSprint => !IsCollapsed && !IsBlackedOut && Fatigue < 0.90f;

	private Player3d _player;
	private AudioStreamPlayer _cueAudioPlayer;
	private AudioStreamPlayer _focusAudioPlayer;

	// Lightweight diegetic overlay (eyelid blinks + hold-V inward focus + bed rest + collapse readout)
	private CanvasLayer _overlayLayer;
	private ColorRect _topEyelid;
	private ColorRect _bottomEyelid;
	private ColorRect _focusVignette;
	private Control _checkSelfPanel;
	private Label _hungerThoughtLabel;
	private Label _thirstThoughtLabel;
	private Label _fatigueThoughtLabel;
	private Label _checkHintLabel;
	private Control _restingPanel;
	private Label _restingStatusLabel;
	private Label _restingHintLabel;
	private Control _collapsePanel;
	private Label _collapseTitleLabel;
	private Label _collapseHintLabel;

	private bool _isHoldingCheckSelf;
	private bool _wasHoldingCheckSelf;
	private float _checkSelfFocus;
	private bool _isResting;
	private float _restFatigueRecoveryRate = 0.09f;
	private float _restEyelidAmount;

	// Maxed-out consequence state (fatigue micro-sleep & starvation/dehydration collapse)
	private float _microSleepTimer;
	private float _microSleepCooldown;
	private float _blackoutEyelidAmount;
	private float _starvationGraceTimer;
	private bool _isCollapsed;
	private string _collapseCause = string.Empty;
	private float _collapseFade;

	// Passive cue timers
	private float _hungerCueTimer = 14.0f;
	private float _thirstCueTimer = 18.0f;
	private float _fatigueCueTimer = 20.0f;
	private float _blinkTimer = 10.0f;
	private float _blinkProgress = -1.0f;
	private float _blinkDuration = 0.7f;
	private float _blinkDepth;
	private float _cueClock;
	private readonly RandomNumberGenerator _rng = new();

	public override void _Ready()
	{
		_rng.Randomize();
		_player = GetParentOrNull<Player3d>();

		// Synthesize subtle procedural placeholder sounds if no custom .ogg/.wav clips are assigned yet
		StomachRumbleAudio ??= BuildStomachRumbleWav();
		DrySwallowAudio ??= BuildDrySwallowWav();
		TiredExhaleAudio ??= BuildTiredExhaleWav();
		CheckBreathAudio ??= BuildCheckBreathWav();

		_cueAudioPlayer = new AudioStreamPlayer { Name = "NeedsCueAudio" };
		AddChild(_cueAudioPlayer);

		_focusAudioPlayer = new AudioStreamPlayer { Name = "CheckSelfAudio" };
		AddChild(_focusAudioPlayer);

		BuildDiegeticOverlay();
	}

	public override void _UnhandledInput(InputEvent @event)
	{
		if (!_isCollapsed || _collapseFade < 0.65f)
			return;

		bool restartPressed = @event.IsActionPressed("reload")
			|| (@event is InputEventKey key && key.Pressed && !key.Echo && (key.Keycode == Key.Enter || key.Keycode == Key.KpEnter));
		if (restartPressed)
		{
			GetViewport().SetInputAsHandled();
			GetTree().ReloadCurrentScene();
		}
	}

	public override void _Process(double delta)
	{
		float dt = (float)delta;
		if (GetTree().Paused)
			return;

		_cueClock += dt;

		if (_isCollapsed)
		{
			_collapseFade = Mathf.MoveToward(_collapseFade, 1.0f, dt * 0.75f);
			UpdateOverlayVisuals(dt);
			return;
		}

		// Track elapsed time since last meal, drink, and rest
		float scaledDt = dt * Mathf.Max(0.0f, ElapsedTimeScale);
		TimeSinceLastAteSeconds += scaledDt;
		TimeSinceLastDrankSeconds += scaledDt;
		if (_isResting)
			TimeSinceLastRestedSeconds = 0.0f;
		else
			TimeSinceLastRestedSeconds += scaledDt;

		UpdateNeedsDrainAndRest(scaledDt);
		UpdateMaxedOutConsequences(dt);
		if (_isCollapsed)
		{
			UpdateOverlayVisuals(dt);
			return;
		}

		UpdateCheckSelfInput(dt);
		if (EnablePassiveCues && !_isResting && !IsBlackedOut)
		{
			UpdatePassiveSensoryCues(dt);
		}
		UpdateOverlayVisuals(dt);
	}

	public static NeedStage EvaluateStage(float value)
	{
		float v = Mathf.Clamp(value, 0.0f, 1.0f);
		if (v < 0.25f) return NeedStage.Fine;
		if (v < 0.55f) return NeedStage.Mild;
		if (v < 0.80f) return NeedStage.High;
		return NeedStage.Critical;
	}

	public static string GetStageName(string needType, NeedStage stage)
	{
		return needType switch
		{
			"Hunger" => stage switch
			{
				NeedStage.Fine => "Sated",
				NeedStage.Mild => "Peckish",
				NeedStage.High => "Hungry",
				_ => "Starving"
			},
			"Thirst" => stage switch
			{
				NeedStage.Fine => "Hydrated",
				NeedStage.Mild => "Dry",
				NeedStage.High => "Parched",
				_ => "Dehydrated"
			},
			_ => stage switch
			{
				NeedStage.Fine => "Rested",
				NeedStage.Mild => "Weary",
				NeedStage.High => "Tired",
				_ => "Exhausted"
			}
		};
	}


	public static string FormatTimeSince(float seconds)
	{
		if (seconds < 30.0f)
			return "just now";

		int totalMinutes = Mathf.FloorToInt(seconds / 60.0f);
		if (totalMinutes < 1)
			return "<1m ago";

		int hours = totalMinutes / 60;
		int mins = totalMinutes % 60;
		return hours > 0 ? $"{hours}h {mins:00}m ago" : $"{mins}m ago";
	}

	public void RecordAte(float hungerRelief = 0.0f)
	{
		TimeSinceLastAteSeconds = 0.0f;
		if (hungerRelief > 0.0f)
			Hunger = Mathf.Clamp(Hunger - hungerRelief, 0.0f, 1.0f);
	}

	public void RecordDrank(float thirstRelief = 0.0f)
	{
		TimeSinceLastDrankSeconds = 0.0f;
		if (thirstRelief > 0.0f)
			Thirst = Mathf.Clamp(Thirst - thirstRelief, 0.0f, 1.0f);
	}

	public void RecordRested(float fatigueRelief = 0.0f)
	{
		TimeSinceLastRestedSeconds = 0.0f;
		if (fatigueRelief > 0.0f)
			Fatigue = Mathf.Clamp(Fatigue - fatigueRelief, 0.0f, 1.0f);
	}

	public void SetResting(bool resting, float fatigueRecoveryPerSecond = 0.09f)
	{
		_isResting = resting;
		if (resting)
		{
			_restFatigueRecoveryRate = Mathf.Max(0.01f, fatigueRecoveryPerSecond);
			TimeSinceLastRestedSeconds = 0.0f;
			_blinkProgress = -1.0f;
			PlayTiredExhale(FatigueStage);
		}
		else
		{
			TimeSinceLastRestedSeconds = 0.0f;
		}
	}

	private void UpdateNeedsDrainAndRest(float scaledDt)
	{
		if (_player != null && _player.IsNoclip)
			return;

		float perMinToPerSec = scaledDt / 60.0f;

		if (_isResting)
		{
			Fatigue = Mathf.Clamp(Fatigue - _restFatigueRecoveryRate * scaledDt, 0.0f, 1.0f);
			if (EnableNeedsDrain)
			{
				Hunger = Mathf.Clamp(Hunger + HungerDrainPerMinute * RestingHungerThirstMultiplier * perMinToPerSec, 0.0f, 1.0f);
				Thirst = Mathf.Clamp(Thirst + ThirstDrainPerMinute * RestingHungerThirstMultiplier * perMinToPerSec, 0.0f, 1.0f);
			}
			return;
		}

		if (!EnableNeedsDrain)
			return;

		bool sprinting = _player != null && _player.IsSprinting;
		bool crouchedOrProne = _player != null && (_player.IsCrouching || _player.IsProne);
		float horizSpeed = _player != null ? new Vector2(_player.LinearVelocity.X, _player.LinearVelocity.Z).Length() : 0.0f;
		bool isIdle = !sprinting && horizSpeed < 0.25f;

		float hungerMult = sprinting ? SprintHungerMultiplier : (isIdle ? IdleDrainMultiplier : 1.0f);
		float thirstMult = sprinting ? SprintThirstMultiplier : (isIdle ? IdleDrainMultiplier : 1.0f);
		float fatigueMult = sprinting
			? SprintFatigueMultiplier
			: (crouchedOrProne ? CrouchOrProneFatigueMultiplier : (isIdle ? IdleDrainMultiplier : 1.0f));

		Hunger = Mathf.Clamp(Hunger + HungerDrainPerMinute * hungerMult * perMinToPerSec, 0.0f, 1.0f);
		Thirst = Mathf.Clamp(Thirst + ThirstDrainPerMinute * thirstMult * perMinToPerSec, 0.0f, 1.0f);
		Fatigue = Mathf.Clamp(Fatigue + FatigueDrainPerMinute * fatigueMult * perMinToPerSec, 0.0f, 1.0f);
	}

	// Mechanical penalty multipliers consumed by Player3d for stamina, movement, throwing, and aim sway.
	public float GetEffectiveMaxStaminaFactor()
	{
		float factor = 1.0f;
		if (ThirstStage == NeedStage.Critical) factor -= 0.35f;
		else if (ThirstStage == NeedStage.High) factor -= 0.18f;

		if (FatigueStage == NeedStage.Critical) factor -= 0.30f;
		else if (FatigueStage == NeedStage.High) factor -= 0.15f;

		if (HungerStage == NeedStage.Critical) factor -= 0.12f;
		return Mathf.Clamp(factor, 0.35f, 1.0f);
	}

	public float GetStaminaRegenMultiplier()
	{
		float mult = 1.0f;
		mult *= ThirstStage switch
		{
			NeedStage.Critical => 0.38f,
			NeedStage.High => 0.62f,
			NeedStage.Mild => 0.85f,
			_ => 1.0f
		};
		mult *= FatigueStage switch
		{
			NeedStage.Critical => 0.50f,
			NeedStage.High => 0.75f,
			_ => 1.0f
		};
		mult *= HungerStage switch
		{
			NeedStage.Critical => 0.70f,
			NeedStage.High => 0.85f,
			_ => 1.0f
		};
		return Mathf.Clamp(mult, 0.22f, 1.0f);
	}

	public float GetMoveSpeedMultiplier()
	{
		if (_isCollapsed || IsBlackedOut)
			return 0.0f;

		float mult = 1.0f;
		if (FatigueStage == NeedStage.Critical) mult *= 0.72f;
		else if (FatigueStage == NeedStage.High) mult *= 0.88f;

		if (HungerStage == NeedStage.Critical) mult *= 0.86f;
		if (ThirstStage == NeedStage.Critical) mult *= 0.88f;
		return Mathf.Clamp(mult, 0.55f, 1.0f);
	}

	public float GetThrowImpulseMultiplier()
	{
		float mult = 1.0f;
		if (HungerStage == NeedStage.Critical) mult *= 0.62f;
		else if (HungerStage == NeedStage.High) mult *= 0.82f;

		if (FatigueStage == NeedStage.Critical) mult *= 0.72f;
		else if (FatigueStage == NeedStage.High) mult *= 0.88f;
		return Mathf.Clamp(mult, 0.45f, 1.0f);
	}

	public void GetHandTremorAngles(out float pitchRad, out float yawRad)
	{
		pitchRad = 0.0f;
		yawRad = 0.0f;
		if (!EnablePassiveCues)
			return;

		float hungerAmp = HungerStage == NeedStage.Critical ? 1.0f : (HungerStage == NeedStage.High ? 0.45f : 0.0f);
		float fatigueAmp = FatigueStage == NeedStage.Critical ? 0.55f : 0.0f;
		float amp = Mathf.Min(1.25f, hungerAmp + fatigueAmp);
		if (amp <= 0.001f)
			return;

		float jitterP = Mathf.Sin(_cueClock * 21.7f) * 0.58f + Mathf.Cos(_cueClock * 35.3f) * 0.42f;
		float jitterY = Mathf.Cos(_cueClock * 18.9f) * 0.55f + Mathf.Sin(_cueClock * 31.1f) * 0.45f;
		pitchRad = jitterP * Mathf.DegToRad(1.35f) * amp;
		yawRad = jitterY * Mathf.DegToRad(1.55f) * amp;
	}

	private void UpdateMaxedOutConsequences(float dt)
	{
		if (_player != null && _player.IsNoclip)
		{
			_starvationGraceTimer = 0.0f;
			_microSleepTimer = 0.0f;
			return;
		}

		// 1. Fatigue at 1.0 forces a brief vulnerable micro-sleep blackout (unless resting on a bed)
		if (_microSleepCooldown > 0.0f)
			_microSleepCooldown = Mathf.Max(0.0f, _microSleepCooldown - dt);

		if (_microSleepTimer > 0.0f)
		{
			_microSleepTimer -= dt;
			if (_microSleepTimer <= 0.0f)
			{
				_microSleepTimer = 0.0f;
				_microSleepCooldown = MicroSleepCooldownSeconds;
				Fatigue = Mathf.Clamp(Fatigue - MicroSleepFatigueRelief, 0.0f, 1.0f);
				PlayTiredExhale(NeedStage.Critical);
			}
		}
		else if (!_isResting && Fatigue >= 0.999f && _microSleepCooldown <= 0.0f)
		{
			_microSleepTimer = MicroSleepDurationSeconds;
			_blinkProgress = -1.0f;
			PlayTiredExhale(NeedStage.Critical);
			_player?.OnNeedBlackoutStarted(isFatalCollapse: false);
		}

		// 2. Hunger or Thirst at 1.0 starts a brief tunnel-vision grace window before fatal collapse
		bool fatalNeedMaxed = Hunger >= 0.999f || Thirst >= 0.999f;
		if (fatalNeedMaxed)
		{
			_starvationGraceTimer += dt;
			if (_starvationGraceTimer >= StarvationGraceSeconds)
			{
				_isCollapsed = true;
				_microSleepTimer = 0.0f;
				_collapseCause = Thirst >= Hunger ? "dehydration" : "starvation";
				_player?.OnNeedBlackoutStarted(isFatalCollapse: true);
			}
		}
		else
		{
			_starvationGraceTimer = Mathf.Max(0.0f, _starvationGraceTimer - dt * 2.0f);
		}
	}

	// Returns subtle pitch/roll offsets (radians) for Player3d's camera:
	// hunger adds faint tremor at High/Critical, fatigue adds slow heavy drift, holding V tilts slightly inward.
	public void GetPassiveCameraOffsets(out float pitchOffsetRad, out float rollOffsetRad)
	{
		pitchOffsetRad = 0.0f;
		rollOffsetRad = 0.0f;

		if (EnablePassiveCues)
		{
			// Hunger hand/head tremor when badly hungry or starving
			if (HungerStage >= NeedStage.High)
			{
				float strength = HungerStage == NeedStage.Critical ? 1.0f : 0.45f;
				float jitterA = Mathf.Sin(_cueClock * 19.3f) * 0.6f + Mathf.Cos(_cueClock * 31.7f) * 0.4f;
				float jitterB = Mathf.Cos(_cueClock * 23.1f) * 0.55f + Mathf.Sin(_cueClock * 37.9f) * 0.45f;
				pitchOffsetRad += jitterA * Mathf.DegToRad(0.28f) * strength;
				rollOffsetRad += jitterB * Mathf.DegToRad(0.32f) * strength;
			}

			// Fatigue slow drowsy head-sway
			if (FatigueStage >= NeedStage.Mild)
			{
				float strength = FatigueStage switch
				{
					NeedStage.Critical => 1.0f,
					NeedStage.High => 0.60f,
					_ => 0.25f
				};
				pitchOffsetRad += (Mathf.Sin(_cueClock * 0.85f) - 0.35f) * Mathf.DegToRad(0.75f) * strength;
				rollOffsetRad += Mathf.Cos(_cueClock * 0.62f) * Mathf.DegToRad(0.95f) * strength;
			}
		}

		// Heavy head droop as starvation/dehydration closes in or during micro-sleep/collapse
		float graceFrac = StarvationGraceSeconds > 0.01f ? Mathf.Clamp(_starvationGraceTimer / StarvationGraceSeconds, 0.0f, 1.0f) : 0.0f;
		if (graceFrac > 0.01f)
		{
			pitchOffsetRad -= graceFrac * Mathf.DegToRad(9.0f);
			rollOffsetRad += Mathf.Sin(_cueClock * 1.1f) * graceFrac * Mathf.DegToRad(5.5f);
		}
		if (IsBlackedOut || _isCollapsed)
		{
			pitchOffsetRad -= Mathf.DegToRad(14.0f);
			rollOffsetRad += Mathf.DegToRad(12.0f);
		}

		// Slight downward inward tilt when holding V to check your body
		if (_checkSelfFocus > 0.01f)
		{
			pitchOffsetRad -= _checkSelfFocus * Mathf.DegToRad(2.2f);
		}
	}

	private void UpdateCheckSelfInput(float dt)
	{
		bool blocked = _player != null && (_player.IsNoclip || _player.IsSatchelOpen || _player.IsNotebookOpen || _isResting || IsBlackedOut || _isCollapsed);
		_isHoldingCheckSelf = !blocked && Input.IsActionPressed("check_self");

		if (_isHoldingCheckSelf && !_wasHoldingCheckSelf)
		{
			OnBeginCheckSelf();
		}

		float target = _isHoldingCheckSelf ? 1.0f : 0.0f;
		float speed = _isHoldingCheckSelf ? CheckSelfFadeInSpeed : CheckSelfFadeOutSpeed;
		_checkSelfFocus = Mathf.Lerp(_checkSelfFocus, target, Mathf.Clamp(speed * dt, 0.0f, 1.0f));
		if (!_isHoldingCheckSelf && _checkSelfFocus < 0.005f)
			_checkSelfFocus = 0.0f;

		_wasHoldingCheckSelf = _isHoldingCheckSelf;
	}

	private void OnBeginCheckSelf()
	{
		// Play quiet inward breath so checking yourself feels physical
		if (CheckBreathAudio != null)
		{
			_focusAudioPlayer.Stream = CheckBreathAudio;
			_focusAudioPlayer.VolumeDb = -13.0f;
			_focusAudioPlayer.PitchScale = _rng.RandfRange(0.94f, 1.04f);
			_focusAudioPlayer.Play();
		}

		// Also trigger the sensory cue for the most pressing need if any need is above Fine
		NeedStage worst = (NeedStage)Mathf.Max((int)HungerStage, Mathf.Max((int)ThirstStage, (int)FatigueStage));
		if (worst >= NeedStage.Mild)
		{
			if (Hunger >= Thirst && Hunger >= Fatigue)
			{
				PlayStomachRumble(HungerStage, allowAiAlert: false);
			}
			else if (Thirst >= Fatigue)
			{
				PlayDrySwallow(ThirstStage);
			}
			else
			{
				PlayTiredExhale(FatigueStage);
				TriggerHeavyBlink(FatigueStage == NeedStage.Critical ? 0.62f : 0.36f, 0.85f);
			}
		}

		RefreshCheckSelfText();
	}

	private void RefreshCheckSelfText()
	{
		if (_hungerThoughtLabel == null)
			return;

		_hungerThoughtLabel.Text = GetHungerThought(HungerStage);
		_thirstThoughtLabel.Text = GetThirstThought(ThirstStage);
		_fatigueThoughtLabel.Text = GetFatigueThought(FatigueStage);

		_hungerThoughtLabel.Modulate = GetStageTextColor(HungerStage);
		_thirstThoughtLabel.Modulate = GetStageTextColor(ThirstStage);
		_fatigueThoughtLabel.Modulate = GetStageTextColor(FatigueStage);
	}

	private void UpdatePassiveSensoryCues(float dt)
	{
		// 1. Hunger: occasional stomach rumbles (and faint AI-audible growl at Critical)
		if (HungerStage >= NeedStage.Mild)
		{
			_hungerCueTimer -= dt;
			if (_hungerCueTimer <= 0.0f)
			{
				PlayStomachRumble(HungerStage, allowAiAlert: EmitCriticalStomachNoiseToAi && HungerStage == NeedStage.Critical);
				_hungerCueTimer = HungerStage switch
				{
					NeedStage.Critical => _rng.RandfRange(12.0f, 20.0f),
					NeedStage.High => _rng.RandfRange(20.0f, 34.0f),
					_ => _rng.RandfRange(34.0f, 52.0f)
				};
			}
		}

		// 2. Thirst: occasional dry swallow / raspy breath (ticks faster while sprinting)
		if (ThirstStage >= NeedStage.Mild)
		{
			float sprintBoost = (_player != null && _player.IsSprinting) ? 2.2f : 1.0f;
			_thirstCueTimer -= dt * sprintBoost;
			if (_thirstCueTimer <= 0.0f)
			{
				PlayDrySwallow(ThirstStage, allowAiAlert: EmitCriticalBreathingNoiseToAi && ThirstStage == NeedStage.Critical);
				_thirstCueTimer = ThirstStage switch
				{
					NeedStage.Critical => _rng.RandfRange(10.0f, 18.0f),
					NeedStage.High => _rng.RandfRange(18.0f, 30.0f),
					_ => _rng.RandfRange(30.0f, 48.0f)
				};
			}
		}

		// 3. Fatigue: tired exhales + heavy eyelid blinks
		if (FatigueStage >= NeedStage.Mild)
		{
			_fatigueCueTimer -= dt;
			if (_fatigueCueTimer <= 0.0f)
			{
				PlayTiredExhale(FatigueStage, allowAiAlert: EmitCriticalBreathingNoiseToAi && FatigueStage == NeedStage.Critical);
				_fatigueCueTimer = FatigueStage switch
				{
					NeedStage.Critical => _rng.RandfRange(14.0f, 22.0f),
					NeedStage.High => _rng.RandfRange(22.0f, 36.0f),
					_ => _rng.RandfRange(36.0f, 54.0f)
				};
			}

			if (FatigueStage >= NeedStage.High)
			{
				_blinkTimer -= dt;
				if (_blinkTimer <= 0.0f && _blinkProgress < 0.0f)
				{
					float depth = FatigueStage == NeedStage.Critical ? _rng.RandfRange(0.58f, 0.85f) : _rng.RandfRange(0.28f, 0.48f);
					float duration = FatigueStage == NeedStage.Critical ? _rng.RandfRange(0.95f, 1.45f) : _rng.RandfRange(0.55f, 0.85f);
					TriggerHeavyBlink(depth, duration);
					_blinkTimer = FatigueStage == NeedStage.Critical ? _rng.RandfRange(6.0f, 11.0f) : _rng.RandfRange(12.0f, 20.0f);
				}
			}
		}

		if (_blinkProgress >= 0.0f)
		{
			_blinkProgress += dt / Mathf.Max(0.15f, _blinkDuration);
			if (_blinkProgress >= 1.0f)
				_blinkProgress = -1.0f;
		}
	}

	private void TriggerHeavyBlink(float depth, float duration)
	{
		_blinkDepth = Mathf.Clamp(depth, 0.1f, 0.92f);
		_blinkDuration = duration;
		_blinkProgress = 0.0f;
	}

	private void PlayStomachRumble(NeedStage stage, bool allowAiAlert)
	{
		if (StomachRumbleAudio == null)
			return;

		float db = stage switch
		{
			NeedStage.Critical => -7.5f,
			NeedStage.High => -11.5f,
			_ => -16.0f
		};

		_cueAudioPlayer.Stream = StomachRumbleAudio;
		_cueAudioPlayer.VolumeDb = db;
		_cueAudioPlayer.PitchScale = _rng.RandfRange(0.88f, 1.08f);
		_cueAudioPlayer.Play();

		if (allowAiAlert && _player != null && AcousticSystem.Instance != null)
		{
			AcousticSystem.Instance.EmitSound(
				_player.GlobalPosition,
				0.26f,
				7.5f,
				AcousticSoundType.VoiceOrChatter,
				_player,
				null
			);
		}
	}

	private void PlayDrySwallow(NeedStage stage, bool allowAiAlert = false)
	{
		if (DrySwallowAudio == null)
			return;

		float db = stage switch
		{
			NeedStage.Critical => -9.5f,
			NeedStage.High => -13.0f,
			_ => -17.5f
		};

		_cueAudioPlayer.Stream = DrySwallowAudio;
		_cueAudioPlayer.VolumeDb = db;
		_cueAudioPlayer.PitchScale = _rng.RandfRange(0.92f, 1.10f);
		_cueAudioPlayer.Play();

		if (allowAiAlert && _player != null && AcousticSystem.Instance != null)
		{
			AcousticSystem.Instance.EmitSound(
				_player.GlobalPosition,
				0.24f,
				7.0f,
				AcousticSoundType.VoiceOrChatter,
				_player,
				null
			);
		}
	}

	private void PlayTiredExhale(NeedStage stage, bool allowAiAlert = false)
	{
		if (TiredExhaleAudio == null)
			return;

		float db = stage switch
		{
			NeedStage.Critical => -9.5f,
			NeedStage.High => -13.5f,
			_ => -17.5f
		};

		_cueAudioPlayer.Stream = TiredExhaleAudio;
		_cueAudioPlayer.VolumeDb = db;
		_cueAudioPlayer.PitchScale = _rng.RandfRange(0.86f, 1.02f);
		_cueAudioPlayer.Play();

		if (allowAiAlert && _player != null && AcousticSystem.Instance != null)
		{
			AcousticSystem.Instance.EmitSound(
				_player.GlobalPosition,
				0.28f,
				8.5f,
				AcousticSoundType.VoiceOrChatter,
				_player,
				null
			);
		}
	}

	private void BuildDiegeticOverlay()
	{
		_overlayLayer = new CanvasLayer { Name = "NeedsOverlay", Layer = 5 };
		AddChild(_overlayLayer);

		// Soft eyelid bars for fatigue heavy-blinks
		_topEyelid = new ColorRect
		{
			Color = new Color(0.01f, 0.01f, 0.015f, 0.96f),
			MouseFilter = Control.MouseFilterEnum.Ignore,
			AnchorLeft = 0.0f,
			AnchorRight = 1.0f,
			AnchorTop = 0.0f,
			AnchorBottom = 0.0f
		};
		_bottomEyelid = new ColorRect
		{
			Color = new Color(0.01f, 0.01f, 0.015f, 0.96f),
			MouseFilter = Control.MouseFilterEnum.Ignore,
			AnchorLeft = 0.0f,
			AnchorRight = 1.0f,
			AnchorTop = 1.0f,
			AnchorBottom = 1.0f
		};
		_overlayLayer.AddChild(_topEyelid);
		_overlayLayer.AddChild(_bottomEyelid);

		// Subtle darkening wash while holding V to focus inward
		_focusVignette = new ColorRect
		{
			Color = new Color(0.02f, 0.018f, 0.016f, 0.0f),
			MouseFilter = Control.MouseFilterEnum.Ignore,
			AnchorLeft = 0.0f,
			AnchorTop = 0.0f,
			AnchorRight = 1.0f,
			AnchorBottom = 1.0f
		};
		_overlayLayer.AddChild(_focusVignette);

		// Minimal bottom-center inward thought readout (only visible while holding V)
		_checkSelfPanel = new Control
		{
			MouseFilter = Control.MouseFilterEnum.Ignore,
			AnchorLeft = 0.5f,
			AnchorRight = 0.5f,
			AnchorTop = 1.0f,
			AnchorBottom = 1.0f,
			OffsetLeft = -280.0f,
			OffsetRight = 280.0f,
			OffsetTop = -165.0f,
			OffsetBottom = -36.0f,
			Modulate = new Color(1.0f, 1.0f, 1.0f, 0.0f)
		};
		_overlayLayer.AddChild(_checkSelfPanel);

		var vbox = new VBoxContainer
		{
			MouseFilter = Control.MouseFilterEnum.Ignore,
			AnchorLeft = 0.0f,
			AnchorTop = 0.0f,
			AnchorRight = 1.0f,
			AnchorBottom = 1.0f
		};
		vbox.AddThemeConstantOverride("separation", 6);
		_checkSelfPanel.AddChild(vbox);

		_hungerThoughtLabel = CreateThoughtLabel();
		_thirstThoughtLabel = CreateThoughtLabel();
		_fatigueThoughtLabel = CreateThoughtLabel();
		_checkHintLabel = CreateThoughtLabel(12);
		_checkHintLabel.Text = "release [V]   •   open field log [L]";
		_checkHintLabel.Modulate = new Color(0.62f, 0.58f, 0.50f, 0.78f);

		vbox.AddChild(_hungerThoughtLabel);
		vbox.AddChild(_thirstThoughtLabel);
		vbox.AddChild(_fatigueThoughtLabel);
		vbox.AddChild(_checkHintLabel);

		// Minimal bottom-center rest readout while lying on the survival room bed
		_restingPanel = new Control
		{
			MouseFilter = Control.MouseFilterEnum.Ignore,
			AnchorLeft = 0.5f,
			AnchorRight = 0.5f,
			AnchorTop = 1.0f,
			AnchorBottom = 1.0f,
			OffsetLeft = -280.0f,
			OffsetRight = 280.0f,
			OffsetTop = -112.0f,
			OffsetBottom = -36.0f,
			Visible = false,
			Modulate = new Color(1.0f, 1.0f, 1.0f, 0.0f)
		};
		_overlayLayer.AddChild(_restingPanel);

		var restVbox = new VBoxContainer
		{
			MouseFilter = Control.MouseFilterEnum.Ignore,
			AnchorLeft = 0.0f,
			AnchorTop = 0.0f,
			AnchorRight = 1.0f,
			AnchorBottom = 1.0f
		};
		restVbox.AddThemeConstantOverride("separation", 6);
		_restingPanel.AddChild(restVbox);

		_restingStatusLabel = CreateThoughtLabel(15);
		_restingHintLabel = CreateThoughtLabel(12);
		_restingHintLabel.Text = "move or press [F] to get up";
		_restingHintLabel.Modulate = new Color(0.62f, 0.58f, 0.50f, 0.78f);
		restVbox.AddChild(_restingStatusLabel);
		restVbox.AddChild(_restingHintLabel);

		// Minimal centered collapse message when starvation or dehydration finishes the run
		_collapsePanel = new Control
		{
			MouseFilter = Control.MouseFilterEnum.Ignore,
			AnchorLeft = 0.5f,
			AnchorRight = 0.5f,
			AnchorTop = 0.5f,
			AnchorBottom = 0.5f,
			OffsetLeft = -280.0f,
			OffsetRight = 280.0f,
			OffsetTop = -44.0f,
			OffsetBottom = 44.0f,
			Visible = false,
			Modulate = new Color(1.0f, 1.0f, 1.0f, 0.0f)
		};
		_overlayLayer.AddChild(_collapsePanel);

		var collapseVbox = new VBoxContainer
		{
			MouseFilter = Control.MouseFilterEnum.Ignore,
			AnchorLeft = 0.0f,
			AnchorTop = 0.0f,
			AnchorRight = 1.0f,
			AnchorBottom = 1.0f
		};
		collapseVbox.AddThemeConstantOverride("separation", 10);
		_collapsePanel.AddChild(collapseVbox);

		_collapseTitleLabel = CreateThoughtLabel(20);
		_collapseTitleLabel.Modulate = new Color(0.86f, 0.80f, 0.74f, 1.0f);
		_collapseHintLabel = CreateThoughtLabel(13);
		_collapseHintLabel.Text = "press [R] or [Enter] to try again";
		_collapseHintLabel.Modulate = new Color(0.62f, 0.58f, 0.52f, 0.85f);
		collapseVbox.AddChild(_collapseTitleLabel);
		collapseVbox.AddChild(_collapseHintLabel);
	}

	private static Label CreateThoughtLabel(int fontSize = 15)
	{
		var label = new Label
		{
			HorizontalAlignment = HorizontalAlignment.Center,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		label.AddThemeFontSizeOverride("font_size", fontSize);
		label.AddThemeColorOverride("font_shadow_color", new Color(0.0f, 0.0f, 0.0f, 0.85f));
		label.AddThemeConstantOverride("shadow_offset_x", 1);
		label.AddThemeConstantOverride("shadow_offset_y", 1);
		return label;
	}

	private void UpdateOverlayVisuals(float dt)
	{
		// 1. Smooth eyelid closure while resting or blacking out
		float restTarget = _isResting ? 1.0f : 0.0f;
		float restSpeed = _isResting ? 2.2f : 4.5f;
		_restEyelidAmount = Mathf.Lerp(_restEyelidAmount, restTarget, Mathf.Clamp(restSpeed * dt, 0.0f, 1.0f));
		if (!_isResting && _restEyelidAmount < 0.005f)
			_restEyelidAmount = 0.0f;

		bool blackoutActive = IsBlackedOut || _isCollapsed;
		float blackoutTarget = blackoutActive ? 1.0f : 0.0f;
		float blackoutSpeed = blackoutActive ? 2.8f : 3.6f;
		_blackoutEyelidAmount = Mathf.Lerp(_blackoutEyelidAmount, blackoutTarget, Mathf.Clamp(blackoutSpeed * dt, 0.0f, 1.0f));
		if (!blackoutActive && _blackoutEyelidAmount < 0.005f)
			_blackoutEyelidAmount = 0.0f;

		float graceFrac = StarvationGraceSeconds > 0.01f ? Mathf.Clamp(_starvationGraceTimer / StarvationGraceSeconds, 0.0f, 1.0f) : 0.0f;

		// Eyelid closure from passive fatigue blinks (plus permanent droop, rest slit, grace darkening, or full blackout)
		float passiveDroop = FatigueStage == NeedStage.Critical ? 0.055f : (FatigueStage == NeedStage.High ? 0.02f : 0.0f);
		float blinkAmt = 0.0f;
		if (_blinkProgress >= 0.0f)
		{
			// Smooth slow close, slightly quicker open
			blinkAmt = Mathf.Sin(_blinkProgress * Mathf.Pi) * _blinkDepth;
		}
		float passiveLidFrac = Mathf.Clamp((passiveDroop + blinkAmt) * 0.52f, 0.0f, 0.48f);
		float eyelidFrac = Mathf.Max(
			Mathf.Max(passiveLidFrac, _restEyelidAmount * 0.41f),
			Mathf.Max(_blackoutEyelidAmount * 0.505f, graceFrac * 0.30f)
		);

		_topEyelid.AnchorBottom = eyelidFrac;
		_bottomEyelid.AnchorTop = 1.0f - eyelidFrac;
		_topEyelid.Visible = eyelidFrac > 0.002f;
		_bottomEyelid.Visible = eyelidFrac > 0.002f;

		// 2. Dimming wash (shared by hold-V focus, resting, grace tunnel-vision, micro-sleep, and fatal collapse)
		float vignetteAlpha = Mathf.Max(
			Mathf.Max(_checkSelfFocus * 0.34f, _restEyelidAmount * 0.45f),
			Mathf.Max(_blackoutEyelidAmount * 0.96f, Mathf.Max(graceFrac * 0.72f, _collapseFade))
		);
		_focusVignette.Color = new Color(0.02f, 0.018f, 0.015f, vignetteAlpha);

		// 3. Hold-V inward focus text
		if (_checkSelfFocus > 0.005f && !blackoutActive)
		{
			RefreshCheckSelfText();
			_checkSelfPanel.Visible = true;
			_checkSelfPanel.Modulate = new Color(1.0f, 1.0f, 1.0f, _checkSelfFocus);
		}
		else
		{
			_checkSelfPanel.Visible = false;
		}

		// 4. Minimal diegetic rest status
		if (_restingPanel != null)
		{
			if (_restEyelidAmount > 0.05f && !blackoutActive)
			{
				_restingStatusLabel.Text = Fatigue <= 0.01f
					? "Back on your feet."
					: "Catching your breath...";
				_restingStatusLabel.Modulate = GetStageTextColor(FatigueStage);
				_restingPanel.Visible = true;
				_restingPanel.Modulate = new Color(1.0f, 1.0f, 1.0f, _restEyelidAmount);
			}
			else
			{
				_restingPanel.Visible = false;
			}
		}

		// 5. Fatal collapse screen
		if (_collapsePanel != null)
		{
			if (_isCollapsed && _collapseFade > 0.25f)
			{
				_collapseTitleLabel.Text = $"You collapsed from {_collapseCause}.";
				float textAlpha = Mathf.Clamp((_collapseFade - 0.25f) / 0.55f, 0.0f, 1.0f);
				_collapsePanel.Visible = true;
				_collapsePanel.Modulate = new Color(1.0f, 1.0f, 1.0f, textAlpha);
			}
			else
			{
				_collapsePanel.Visible = false;
			}
		}
	}

	private static Color GetStageTextColor(NeedStage stage) => stage switch
	{
		NeedStage.Fine => new Color(0.84f, 0.82f, 0.76f),
		NeedStage.Mild => new Color(0.92f, 0.84f, 0.64f),
		NeedStage.High => new Color(0.94f, 0.66f, 0.42f),
		_ => new Color(0.94f, 0.42f, 0.36f)
	};

	private static string GetHungerThought(NeedStage stage) => stage switch
	{
		NeedStage.Fine => "Stomach is steady.",
		NeedStage.Mild => "Could use a bite soon.",
		NeedStage.High => "Hollow ache in my gut.",
		_ => "Starving. Hands won't stay steady."
	};

	private static string GetThirstThought(NeedStage stage) => stage switch
	{
		NeedStage.Fine => "Throat feels fine.",
		NeedStage.Mild => "Mouth is getting dry.",
		NeedStage.High => "Parched. Hard to swallow.",
		_ => "Throat's raw. Need water."
	};

	private static string GetFatigueThought(NeedStage stage) => stage switch
	{
		NeedStage.Fine => "Head is clear.",
		NeedStage.Mild => "Starting to feel heavy.",
		NeedStage.High => "Eyelids are dragging. Need rest.",
		_ => "Barely keeping my eyes open."
	};

	// --- Lightweight procedural placeholder WAV cues so audio works out-of-the-box ---

	private static AudioStreamWav BuildStomachRumbleWav()
	{
		const int sampleRate = 22050;
		const float duration = 0.85f;
		int count = (int)(sampleRate * duration);
		byte[] pcm = new byte[count * 2];
		float lp = 0.0f;
		var rng = new RandomNumberGenerator { Seed = 101 };

		for (int i = 0; i < count; i++)
		{
			float t = (float)i / sampleRate;
			float env = Mathf.Sin((t / duration) * Mathf.Pi);
			float gurgle = 0.55f + 0.45f * Mathf.Sin(t * 21.0f + Mathf.Sin(t * 7.5f) * 2.2f);
			float freq = 56.0f + 18.0f * Mathf.Sin(t * 9.0f);
			float rumble = Mathf.Sin(Mathf.Tau * freq * t) * 0.65f + Mathf.Sin(Mathf.Tau * (freq * 1.48f) * t) * 0.35f;
			float noise = rng.RandfRange(-1.0f, 1.0f);
			lp = Mathf.Lerp(lp, noise, 0.04f);
			float sample = Mathf.Clamp((rumble * 0.55f + lp * 1.8f) * env * gurgle * 0.42f, -1.0f, 1.0f);
			short s = (short)(sample * short.MaxValue);
			pcm[i * 2] = (byte)(s & 0xFF);
			pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
		}

		return MakeMono16Wav(pcm, sampleRate);
	}

	private static AudioStreamWav BuildDrySwallowWav()
	{
		const int sampleRate = 22050;
		const float duration = 0.38f;
		int count = (int)(sampleRate * duration);
		byte[] pcm = new byte[count * 2];
		float lp = 0.0f;
		var rng = new RandomNumberGenerator { Seed = 202 };

		for (int i = 0; i < count; i++)
		{
			float t = (float)i / sampleRate;
			float p = t / duration;
			float env = Mathf.Sin(p * Mathf.Pi) * (0.4f + 0.6f * Mathf.Sin(p * Mathf.Pi * 2.0f) * Mathf.Sin(p * Mathf.Pi * 2.0f));
			float noise = rng.RandfRange(-1.0f, 1.0f);
			lp = Mathf.Lerp(lp, noise, 0.16f);
			float click = Mathf.Sin(Mathf.Tau * (160.0f - p * 65.0f) * t) * Mathf.Exp(-Mathf.Abs(p - 0.52f) * 18.0f);
			float sample = Mathf.Clamp(((noise - lp) * 0.38f + click * 0.45f) * env * 0.50f, -1.0f, 1.0f);
			short s = (short)(sample * short.MaxValue);
			pcm[i * 2] = (byte)(s & 0xFF);
			pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
		}

		return MakeMono16Wav(pcm, sampleRate);
	}

	private static AudioStreamWav BuildTiredExhaleWav()
	{
		const int sampleRate = 22050;
		const float duration = 0.95f;
		int count = (int)(sampleRate * duration);
		byte[] pcm = new byte[count * 2];
		float lp = 0.0f;
		var rng = new RandomNumberGenerator { Seed = 303 };

		for (int i = 0; i < count; i++)
		{
			float t = (float)i / sampleRate;
			float p = t / duration;
			float env = Mathf.Pow(Mathf.Sin(p * Mathf.Pi), 0.75f) * (1.0f - p * 0.35f);
			float noise = rng.RandfRange(-1.0f, 1.0f);
			lp = Mathf.Lerp(lp, noise, 0.09f);
			float sample = Mathf.Clamp(lp * env * 0.55f, -1.0f, 1.0f);
			short s = (short)(sample * short.MaxValue);
			pcm[i * 2] = (byte)(s & 0xFF);
			pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
		}

		return MakeMono16Wav(pcm, sampleRate);
	}

	private static AudioStreamWav BuildCheckBreathWav()
	{
		const int sampleRate = 22050;
		const float duration = 0.50f;
		int count = (int)(sampleRate * duration);
		byte[] pcm = new byte[count * 2];
		float lp = 0.0f;
		var rng = new RandomNumberGenerator { Seed = 404 };

		for (int i = 0; i < count; i++)
		{
			float t = (float)i / sampleRate;
			float p = t / duration;
			float env = Mathf.Sin(p * Mathf.Pi);
			float noise = rng.RandfRange(-1.0f, 1.0f);
			lp = Mathf.Lerp(lp, noise, 0.07f);
			float thump = Mathf.Sin(Mathf.Tau * 52.0f * t) * Mathf.Exp(-p * 7.0f) * 0.35f;
			float sample = Mathf.Clamp((lp * 0.45f + thump) * env * 0.48f, -1.0f, 1.0f);
			short s = (short)(sample * short.MaxValue);
			pcm[i * 2] = (byte)(s & 0xFF);
			pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
		}

		return MakeMono16Wav(pcm, sampleRate);
	}

	private static AudioStreamWav MakeMono16Wav(byte[] pcm, int sampleRate)
	{
		return new AudioStreamWav
		{
			Format = AudioStreamWav.FormatEnum.Format16Bits,
			MixRate = sampleRate,
			Stereo = false,
			Data = pcm
		};
	}
}
