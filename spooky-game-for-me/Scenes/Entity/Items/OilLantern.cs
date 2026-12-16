using Godot;
using System;

// Long-lasting physical oil lantern built around LanternGreybox.glb.
// Emits a warm, gently flickering 360-degree glow that lasts far longer than the flashlight
// (15 minutes default) and can be refilled using multi-use Oil Canisters.
public partial class OilLantern : RigidBody3D, IAiValuableItem
{
	[ExportGroup("Light & Fuel")]
	[Export] public bool StartOn = true;
	[Export] public bool InfiniteFuel = false;
	[Export] public float MaxFuelSeconds = 1800.0f; // 30 minutes of warm light
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float InitialFuelFraction = 1.0f;
	[Export] public float FullLightEnergy = 1.65f;
	[Export] public float FullLightRange = 10.5f;
	[Export] public float BaseVolumetricFogEnergy = 0.32f;
	[Export] public float LowFuelThreshold = 0.20f;
	[Export] public float CriticalFuelThreshold = 0.07f;

	[ExportGroup("AI Valuation")]
	[Export] public int AiItemValue = ItemValueCatalog.DefaultOilLanternValue;

	public bool IsOn { get; private set; }
	public float FuelNormalized => MaxFuelSeconds > 0.0f ? _fuel / MaxFuelSeconds : 0.0f;
	public OmniLight3D LanternLight => _lanternLight;
	public AiItemCategory ItemCategory => AiItemCategory.LightSource;
	public int BaseAiValue => AiItemValue;
	public float GetEffectiveAiValue() => AiItemValue * Mathf.Lerp(0.45f, 1.0f, InfiniteFuel ? 1.0f : FuelNormalized);

	// Allows NoiseInvestigator to tint the lantern slightly warmer/redder when hunting
	// and fade volumetric fog behind walls without fighting the flame flicker.
	public Color ColorTintOverride { get; set; } = new Color(1.0f, 0.72f, 0.36f);
	public float VolumetricFogEnergyScale { get; set; } = 1.0f;

	private OmniLight3D _lanternLight;
	private MeshInstance3D _flameMesh;
	private StandardMaterial3D _flameMaterial;

	private float _fuel;
	private float _flameClock;
	private float _sputterTimer;
	private float _sputterMultiplier = 1.0f;
	private readonly RandomNumberGenerator _rng = new();

	public override void _Ready()
	{
		_rng.Randomize();
		ContinuousCd = true;

		_lanternLight = GetNodeOrNull<OmniLight3D>("LanternLight");
		_flameMesh = GetNodeOrNull<MeshInstance3D>("FlameCore");

		if (_flameMesh != null)
		{
			_flameMaterial = new StandardMaterial3D
			{
				AlbedoColor = new Color(1.0f, 0.85f, 0.55f),
				EmissionEnabled = true,
				Emission = new Color(1.0f, 0.68f, 0.28f),
				EmissionEnergyMultiplier = 3.0f,
				Roughness = 0.2f
			};
			_flameMesh.MaterialOverride = _flameMaterial;
		}

		_fuel = MaxFuelSeconds * Mathf.Clamp(InitialFuelFraction, 0.0f, 1.0f);
		IsOn = StartOn && (InfiniteFuel || _fuel > 0.0f);
		ApplyLightVisuals(IsOn ? FullLightEnergy : 0.0f);
	}

	public override void _PhysicsProcess(double delta)
	{
		float dt = (float)delta;
		_flameClock += dt;

		if (!IsOn || (!InfiniteFuel && _fuel <= 0.0f))
		{
			ApplyLightVisuals(0.0f);
			return;
		}

		if (!InfiniteFuel)
		{
			_fuel = Mathf.Max(0.0f, _fuel - dt);
			if (_fuel <= 0.0f)
			{
				IsOn = false;
				ApplyLightVisuals(0.0f);
				return;
			}
		}

		float ratio = InfiniteFuel ? 1.0f : FuelNormalized;

		// Natural organic oil-wick flame dance even at full fuel
		float organicFlicker = 1.0f
			+ Mathf.Sin(_flameClock * 7.3f) * 0.035f
			+ Mathf.Cos(_flameClock * 13.7f) * 0.025f
			+ Mathf.Sin(_flameClock * 21.1f) * 0.015f;

		float baseEnergy = FullLightEnergy * organicFlicker;

		if (ratio < LowFuelThreshold)
		{
			float lowT = ratio / LowFuelThreshold;
			baseEnergy *= Mathf.Lerp(0.32f, 1.0f, lowT);

			_sputterTimer -= dt;
			if (_sputterTimer <= 0.0f)
			{
				bool critical = ratio < CriticalFuelThreshold;
				if (_rng.Randf() < (critical ? 0.48f : 0.20f))
				{
					_sputterMultiplier = critical ? _rng.RandfRange(0.08f, 0.45f) : _rng.RandfRange(0.50f, 0.85f);
					_sputterTimer = _rng.RandfRange(0.04f, 0.14f);
				}
				else
				{
					_sputterMultiplier = 1.0f;
					_sputterTimer = critical ? _rng.RandfRange(0.10f, 0.35f) : _rng.RandfRange(0.30f, 1.15f);
				}
			}
		}
		else
		{
			_sputterMultiplier = 1.0f;
		}

		ApplyLightVisuals(baseEnergy * _sputterMultiplier);
	}

	public void Toggle()
	{
		SetLightEnabled(!IsOn);
	}

	public void SetLightEnabled(bool enabled)
	{
		if (enabled && !InfiniteFuel && _fuel <= 0.0f)
			return;

		IsOn = enabled;
		ApplyLightVisuals(IsOn ? FullLightEnergy : 0.0f);
	}

	public void Refill(float seconds)
	{
		_fuel = Mathf.Clamp(_fuel + seconds, 0.0f, MaxFuelSeconds);
	}

	public void ConfigureForNpcCarry(bool infiniteFuel = true)
	{
		InfiniteFuel = infiniteFuel;
		StartOn = true;
		if (infiniteFuel)
			_fuel = MaxFuelSeconds;
		IsOn = InfiniteFuel || _fuel > 0.0f;
		// Collide with world geometry (layer 1) so the lantern bounces off corridor walls,
		// without colliding with the NPC (layer 4) or blocking player movement unexpectedly.
		CollisionLayer = 0;
		CollisionMask = 1;
		LinearDamp = 2.6f;
		AngularDamp = 3.2f;
		Freeze = false;
		ApplyLightVisuals(IsOn ? FullLightEnergy : 0.0f);
	}

	public void RestoreWorldPhysics(uint collisionLayer, uint collisionMask, float linearDamp, float angularDamp)
	{
		CollisionLayer = collisionLayer;
		CollisionMask = collisionMask;
		LinearDamp = linearDamp;
		AngularDamp = angularDamp;
		Freeze = false;
		ColorTintOverride = new Color(1.0f, 0.72f, 0.36f);
		VolumetricFogEnergyScale = 1.0f;
	}

	private void ApplyLightVisuals(float energy)
	{
		float normalized = energy / Mathf.Max(0.01f, FullLightEnergy);
		bool lit = energy > 0.01f;

		if (_lanternLight != null)
		{
			_lanternLight.Visible = lit;
			_lanternLight.LightEnergy = energy;
			_lanternLight.OmniRange = FullLightRange * Mathf.Lerp(0.65f, 1.0f, Mathf.Clamp(normalized, 0.0f, 1.0f));
			_lanternLight.LightColor = ColorTintOverride;
			_lanternLight.LightVolumetricFogEnergy = lit ? BaseVolumetricFogEnergy * VolumetricFogEnergyScale : 0.0f;
		}

		if (_flameMesh != null)
		{
			_flameMesh.Visible = lit;
		}

		if (_flameMaterial != null)
		{
			_flameMaterial.EmissionEnabled = lit;
			_flameMaterial.Emission = ColorTintOverride;
			_flameMaterial.EmissionEnergyMultiplier = normalized * 3.2f;
		}
	}
}
