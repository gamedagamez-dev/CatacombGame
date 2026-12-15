using Godot;
using System;

// Physical refuel supply item (single-use Battery for Flashlight, or 3-use Oil Canister for OilLantern).
// Hold the item and press LMB (use_item) while looking at a light source on the ground/table,
// or while carrying a matching flashlight/lantern in your chest pocket or satchel.
public partial class FuelSupplyItem : RigidBody3D, IAiValuableItem
{
	public enum FuelKind
	{
		Battery,
		Oil
	}

	[ExportGroup("Fuel Supply")]
	[Export] public FuelKind Kind = FuelKind.Battery;
	[Export] public string DisplayName = "Battery";
	[Export] public int UsesRemaining = 1;
	[Export] public float RefillSeconds = 240.0f;

	[ExportGroup("AI Valuation")]
	[Export] public int AiItemValue = -1; // -1 uses category default (Battery=55, Oil=60)

	[ExportGroup("Acoustics")]
	[Export] public float UseNoiseLoudness = 0.24f;
	[Export] public float UseNoiseRange = 7.0f;
	[Export] public AudioStream UseAudio;

	public AiItemCategory ItemCategory => Kind == FuelKind.Battery ? AiItemCategory.Battery : AiItemCategory.Oil;
	public int BaseAiValue => AiItemValue >= 0 ? AiItemValue : (Kind == FuelKind.Battery ? ItemValueCatalog.DefaultBatteryValue : ItemValueCatalog.DefaultOilCanisterValue);
	public float GetEffectiveAiValue() => UsesRemaining <= 0 ? 0.0f : BaseAiValue * (1.0f + Mathf.Max(0, UsesRemaining - 1) * 0.22f);

	private static AudioStreamWav _defaultBatteryWav;
	private static AudioStreamWav _defaultOilPourWav;

	public bool TryUse(Player3d player)
	{
		if (player == null || UsesRemaining <= 0)
			return false;

		RigidBody3D target = Kind == FuelKind.Battery
			? FindTargetFlashlight(player)
			: FindTargetLantern(player);

		return TryApplyToTarget(player, target);
	}

	// Reloads a specific target body if compatible (Battery -> Flashlight, Oil -> OilLantern)
	// and cleans up the supply item whether it was held in the main hand or the chest/offhand slot.
	public bool TryApplyToTarget(Player3d player, RigidBody3D target)
	{
		if (player == null || target == null || !IsInstanceValid(target) || UsesRemaining <= 0)
			return false;

		if (Kind == FuelKind.Battery)
		{
			if (target is not Flashlight flashlight || flashlight.BatteryNormalized >= 0.99f)
				return false;
			flashlight.Recharge(RefillSeconds);
		}
		else
		{
			if (target is not OilLantern lantern || lantern.InfiniteFuel || lantern.FuelNormalized >= 0.99f)
				return false;
			lantern.Refill(RefillSeconds);
		}

		PlayUseAudio(player);

		UsesRemaining--;
		if (UsesRemaining <= 0)
		{
			if (player.HeldBody == this)
				player.DetachHeldBodyForStow();
			else if (player.ChestItem == this)
				player.ClearChestItemForConsume();
			QueueFree();
		}

		return true;
	}

	// Allows survival NPCs to refuel a carried or stashed flashlight/lantern with matching supplies
	public bool TryApplyForNpc(Node3D consumer, RigidBody3D target)
	{
		if (consumer == null || target == null || !IsInstanceValid(target) || UsesRemaining <= 0)
			return false;

		if (Kind == FuelKind.Battery)
		{
			if (target is not Flashlight flashlight || flashlight.BatteryNormalized >= 0.99f)
				return false;
			flashlight.Recharge(RefillSeconds);
		}
		else
		{
			if (target is not OilLantern lantern || lantern.InfiniteFuel || lantern.FuelNormalized >= 0.99f)
				return false;
			lantern.Refill(RefillSeconds);
		}

		PlayUseAudio(consumer);

		UsesRemaining--;
		if (UsesRemaining <= 0)
		{
			QueueFree();
		}

		return true;
	}

	private static Flashlight FindTargetFlashlight(Player3d player)
	{
		if (player.GetLookedAtBody() is Flashlight lookedAt)
			return lookedAt;
		if (player.ChestItem is Flashlight chest)
			return chest;
		return player.FindSatchelItem<Flashlight>();
	}

	private static OilLantern FindTargetLantern(Player3d player)
	{
		if (player.GetLookedAtBody() is OilLantern lookedAt)
			return lookedAt;
		if (player.ChestItem is OilLantern chest)
			return chest;
		return player.FindSatchelItem<OilLantern>();
	}

	private void PlayUseAudio(Node3D consumer)
	{
		AudioStream stream = UseAudio ?? (Kind == FuelKind.Battery
			? (_defaultBatteryWav ??= BuildBatteryClickWav())
			: (_defaultOilPourWav ??= BuildOilPourWav()));

		if (AcousticSystem.Instance != null)
		{
			AcousticSystem.Instance.EmitSound(
				consumer.GlobalPosition,
				UseNoiseLoudness,
				UseNoiseRange,
				AcousticSoundType.ItemUse,
				consumer,
				stream,
				0.94f,
				1.06f,
				-6.5f
			);
		}
		else if (stream != null)
		{
			var oneShot = new AudioStreamPlayer { Stream = stream, VolumeDb = -7.0f };
			GetTree().CurrentScene?.AddChild(oneShot);
			oneShot.Finished += () => oneShot.QueueFree();
			oneShot.Play();
		}
	}

	private static AudioStreamWav BuildBatteryClickWav()
	{
		const int sampleRate = 22050;
		const float duration = 0.28f;
		int count = (int)(sampleRate * duration);
		byte[] pcm = new byte[count * 2];
		var rng = new RandomNumberGenerator { Seed = 821 };

		for (int i = 0; i < count; i++)
		{
			float t = (float)i / sampleRate;
			float p = t / duration;
			// Crisp two-stage latch click (slide in + spring snap)
			float click1 = Mathf.Exp(-Mathf.Abs(p - 0.22f) * 55.0f) * Mathf.Sin(Mathf.Tau * 680.0f * t);
			float click2 = Mathf.Exp(-Mathf.Abs(p - 0.68f) * 65.0f) * Mathf.Sin(Mathf.Tau * 920.0f * t);
			float scrape = rng.RandfRange(-1.0f, 1.0f) * Mathf.Sin(p * Mathf.Pi) * 0.12f;
			float sample = Mathf.Clamp((click1 * 0.65f + click2 * 0.80f + scrape) * 0.55f, -1.0f, 1.0f);
			short s = (short)(sample * short.MaxValue);
			pcm[i * 2] = (byte)(s & 0xFF);
			pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
		}

		return MakeMono16Wav(pcm, sampleRate);
	}

	private static AudioStreamWav BuildOilPourWav()
	{
		const int sampleRate = 22050;
		const float duration = 0.72f;
		int count = (int)(sampleRate * duration);
		byte[] pcm = new byte[count * 2];
		float lp = 0.0f;
		var rng = new RandomNumberGenerator { Seed = 931 };

		for (int i = 0; i < count; i++)
		{
			float t = (float)i / sampleRate;
			float p = t / duration;
			// Thick rhythmic oil glug into a metal reservoir
			float env = Mathf.Sin(p * Mathf.Pi);
			float glug = 0.45f + 0.55f * Mathf.Pow(Mathf.Max(0.0f, Mathf.Sin(p * Mathf.Pi * 5.0f)), 1.4f);
			float freq = 180.0f + 130.0f * p + 40.0f * Mathf.Sin(p * Mathf.Pi * 10.0f);
			float bubble = Mathf.Sin(Mathf.Tau * freq * t) * 0.38f;
			float noise = rng.RandfRange(-1.0f, 1.0f);
			lp = Mathf.Lerp(lp, noise, 0.14f);
			float sample = Mathf.Clamp((bubble + lp * 0.55f) * env * glug * 0.52f, -1.0f, 1.0f);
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
