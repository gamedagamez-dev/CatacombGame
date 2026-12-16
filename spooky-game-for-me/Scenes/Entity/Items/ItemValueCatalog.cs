using Godot;
using System;

// Shared item classification and AI value evaluation so any existing or future item can report
// how valuable it is to survival-driven NPCs (preventing hoarding and guiding equipment upgrades).
public enum AiItemCategory
{
	Unknown = 0,
	LightSource = 1,
	Food = 2,
	Water = 3,
	Battery = 4,
	Oil = 5,
	Junk = 6,
	Weapon = 7,
	Medical = 8,
	Utility = 9
}

public interface IAiValuableItem
{
	AiItemCategory ItemCategory { get; }
	int BaseAiValue { get; }
	float GetEffectiveAiValue();
}

public static class ItemValueCatalog
{
	public const int DefaultKnifeValue = 95;
	public const int DefaultFlashlightValue = 85;
	public const int DefaultOilLanternValue = 65;
	public const int DefaultOilCanisterValue = 60;
	public const int DefaultBatteryValue = 55;
	public const int DefaultBandageValue = 52;
	public const int DefaultWaterValue = 45;
	public const int DefaultFoodValue = 40;
	public const int DefaultJunkValue = 0;

	public static AiItemCategory GetCategory(RigidBody3D body)
	{
		if (body == null || !GodotObject.IsInstanceValid(body))
			return AiItemCategory.Unknown;

		if (body is IAiValuableItem valuable)
			return valuable.ItemCategory;

		if (body is Flashlight || body is OilLantern)
			return AiItemCategory.LightSource;

		if (body is ConsumableItem consumable)
		{
			return consumable.Kind switch
			{
				ConsumableItem.ConsumableType.Water => AiItemCategory.Water,
				ConsumableItem.ConsumableType.Bandage => AiItemCategory.Medical,
				_ => AiItemCategory.Food
			};
		}

		if (body is FuelSupplyItem fuel)
			return fuel.Kind == FuelSupplyItem.FuelKind.Battery
				? AiItemCategory.Battery
				: AiItemCategory.Oil;

		if (body.Name.ToString().Contains("TinCan", StringComparison.OrdinalIgnoreCase))
			return AiItemCategory.Junk;

		return AiItemCategory.Unknown;
	}

	public static int GetBaseValue(RigidBody3D body)
	{
		if (body == null || !GodotObject.IsInstanceValid(body))
			return 0;

		if (body is IAiValuableItem valuable)
			return valuable.BaseAiValue;

		return GetCategory(body) switch
		{
			AiItemCategory.Weapon => DefaultKnifeValue,
			AiItemCategory.LightSource => body is Flashlight ? DefaultFlashlightValue : DefaultOilLanternValue,
			AiItemCategory.Oil => DefaultOilCanisterValue,
			AiItemCategory.Battery => DefaultBatteryValue,
			AiItemCategory.Medical => DefaultBandageValue,
			AiItemCategory.Water => DefaultWaterValue,
			AiItemCategory.Food => DefaultFoodValue,
			_ => DefaultJunkValue
		};
	}

	// Returns an item's practical value accounting for remaining fuel/battery/uses.
	public static float GetEffectiveValue(RigidBody3D body)
	{
		if (body == null || !GodotObject.IsInstanceValid(body))
			return 0.0f;

		if (body is IAiValuableItem valuable)
			return valuable.GetEffectiveAiValue();

		return GetBaseValue(body);
	}

	// Scores a light source for actively carrying out on patrol or scavenging:
	// prefers higher base value (Flashlight > OilLantern) while heavily penalizing empty lights
	// unless matching fuel is available.
	public static float EvaluateLightCarryScore(RigidBody3D lightBody, bool hasMatchingFuel)
	{
		if (lightBody == null || !GodotObject.IsInstanceValid(lightBody))
			return -1.0f;

		float charge = GetLightChargeNormalized(lightBody);
		float baseVal = GetBaseValue(lightBody);

		if (charge <= 0.01f)
			return hasMatchingFuel ? baseVal * 0.55f : 5.0f;

		// Healthy charge preserves full hierarchy (Flashlight 85 > OilLantern 65)
		return baseVal * Mathf.Lerp(0.72f, 1.0f, charge);
	}

	public static float GetLightChargeNormalized(RigidBody3D lightBody)
	{
		if (lightBody is Flashlight flashlight)
			return flashlight.BatteryNormalized;
		if (lightBody is OilLantern lantern)
			return lantern.InfiniteFuel ? 1.0f : lantern.FuelNormalized;
		return 0.0f;
	}

	public static bool IsLightUsable(RigidBody3D lightBody)
	{
		return GetLightChargeNormalized(lightBody) > 0.01f;
	}
}
