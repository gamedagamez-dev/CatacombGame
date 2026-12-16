using Godot;
using System;

// Physical flashlight prop the player can pick up, drop, and toggle.
// There's no battery bar on the HUD, so low power is communicated purely through
// the beam dimming and sputtering as it gets close to dying.
public partial class Flashlight : RigidBody3D, IAiValuableItem
{
	[ExportGroup("Light & Battery")]
	[Export] public bool StartOn = true;
	[Export] public float MaxBatterySeconds = 480.0f;
	[Export] public float FullLightEnergy = 2.9f;
	[Export] public float FullAmbientFillEnergy = 0.008f;
	[Export] public float LowBatteryThreshold = 0.25f;
	[Export] public float CriticalBatteryThreshold = 0.08f;

	[ExportGroup("AI Valuation")]
	[Export] public int AiItemValue = ItemValueCatalog.DefaultFlashlightValue;

	public bool IsOn { get; private set; }
	public float BatteryNormalized => MaxBatterySeconds > 0.0f ? _battery / MaxBatterySeconds : 0.0f;
	public SpotLight3D SpotLight => _spotLight;
	public AiItemCategory ItemCategory => AiItemCategory.LightSource;
	public int BaseAiValue => AiItemValue;
	public float GetEffectiveAiValue() => AiItemValue * Mathf.Lerp(0.45f, 1.0f, BatteryNormalized);

	private SpotLight3D _spotLight;
	private OmniLight3D _ambientFillLight;
	private MeshInstance3D _lensMesh;
	private StandardMaterial3D _lensMaterial;

	private float _battery;
	private float _flickerTimer;
	private float _flickerMultiplier = 1.0f;
	private readonly RandomNumberGenerator _rng = new();

	public override void _Ready()
	{
		_rng.Randomize();
		// Stops the flashlight from tunneling through thin corridor walls when tossed
		ContinuousCd = true;

		_spotLight = GetNode<SpotLight3D>("SpotLight3D");
		_ambientFillLight = GetNodeOrNull<OmniLight3D>("AmbientFillLight");
		_lensMesh = GetNodeOrNull<MeshInstance3D>("LensMesh");

		// Give the lens its own emissive material so you can still spot it on the floor when dropped
		if (_lensMesh != null)
		{
			_lensMaterial = new StandardMaterial3D
			{
				AlbedoColor = new Color(0.95f, 0.92f, 0.82f),
				EmissionEnabled = true,
				Emission = new Color(1.0f, 0.94f, 0.8f),
				EmissionEnergyMultiplier = 2.0f,
				Roughness = 0.2f
			};
			_lensMesh.MaterialOverride = _lensMaterial;
		}

		_battery = MaxBatterySeconds;
		IsOn = StartOn;
		ApplyLightVisuals(IsOn && _battery > 0.0f ? FullLightEnergy : 0.0f);
	}

	public override void _PhysicsProcess(double delta)
	{
		float dt = (float)delta;

		if (!IsOn || _battery <= 0.0f)
		{
			ApplyLightVisuals(0.0f);
			return;
		}

		_battery = Mathf.Max(0.0f, _battery - dt);
		float ratio = BatteryNormalized;

		if (_battery <= 0.0f)
		{
			IsOn = false;
			ApplyLightVisuals(0.0f);
			return;
		}

		// Below 25% battery the beam starts to lose strength and occasionally sputter;
		// below 8% it flickers hard and almost cuts out so the player knows it's nearly dead.
		float baseEnergy = FullLightEnergy;
		if (ratio < LowBatteryThreshold)
		{
			float lowT = ratio / LowBatteryThreshold;
			baseEnergy = FullLightEnergy * Mathf.Lerp(0.35f, 1.0f, lowT);

			_flickerTimer -= dt;
			if (_flickerTimer <= 0.0f)
			{
				bool critical = ratio < CriticalBatteryThreshold;
				if (_rng.Randf() < (critical ? 0.45f : 0.22f))
				{
					// Quick dip in brightness
					_flickerMultiplier = critical ? _rng.RandfRange(0.05f, 0.4f) : _rng.RandfRange(0.45f, 0.85f);
					_flickerTimer = _rng.RandfRange(0.03f, 0.11f);
				}
				else
				{
					// Recover back to steady (dimmed) output for a brief stretch
					_flickerMultiplier = 1.0f;
					_flickerTimer = critical ? _rng.RandfRange(0.08f, 0.35f) : _rng.RandfRange(0.25f, 1.1f);
				}
			}
		}
		else
		{
			_flickerMultiplier = 1.0f;
		}

		ApplyLightVisuals(baseEnergy * _flickerMultiplier);
	}

	public void Toggle()
	{
		SetLightEnabled(!IsOn);
	}

	public void SetLightEnabled(bool enabled)
	{
		if (enabled && _battery <= 0.0f)
			return;

		IsOn = enabled;
		ApplyLightVisuals(IsOn ? FullLightEnergy : 0.0f);
	}

	public void Recharge(float seconds)
	{
		_battery = Mathf.Clamp(_battery + seconds, 0.0f, MaxBatterySeconds);
	}

	public void ConfigureForNpcCarry()
	{
		CollisionLayer = 0;
		CollisionMask = 1;
		LinearDamp = 2.6f;
		AngularDamp = 3.2f;
		Freeze = false;
	}

	public void RestoreWorldPhysics(uint collisionLayer, uint collisionMask, float linearDamp, float angularDamp)
	{
		CollisionLayer = collisionLayer;
		CollisionMask = collisionMask;
		LinearDamp = linearDamp;
		AngularDamp = angularDamp;
		Freeze = false;
	}

	private void ApplyLightVisuals(float energy)
	{
		float normalized = energy / Mathf.Max(0.01f, FullLightEnergy);
		bool lit = energy > 0.01f;

		if (_spotLight != null)
		{
			_spotLight.Visible = lit;
			_spotLight.LightEnergy = energy;
		}

		// Keep the tiny peripheral bounce light in sync with the main beam and flicker
		if (_ambientFillLight != null)
		{
			_ambientFillLight.Visible = lit;
			_ambientFillLight.LightEnergy = normalized * FullAmbientFillEnergy;
		}

		if (_lensMaterial != null)
		{
			_lensMaterial.EmissionEnabled = lit;
			_lensMaterial.EmissionEnergyMultiplier = normalized * 2.5f;
		}
	}
}
