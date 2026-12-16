using Godot;
using System;

// Grabbable physics consumable (food, water, or bandage) that integrates with Player3d,
// PlayerSatchel, PlayerNeeds, PlayerHealth, and AcousticSystem. Press LMB (use_item) while holding to use.
public partial class ConsumableItem : RigidBody3D, IAiValuableItem
{
	public enum ConsumableType
	{
		Food,
		Water,
		Bandage
	}

	[ExportGroup("Consumable")]
	[Export] public ConsumableType Kind = ConsumableType.Food;
	[Export] public string DisplayName = "Ration Tin";
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float RestoreAmount = 0.45f;
	[Export] public int UsesRemaining = 1;

	[ExportGroup("AI Valuation")]
	[Export] public int AiItemValue = -1; // -1 uses category default (Food=40, Water=45, Bandage=52)

	[ExportGroup("Acoustics")]
	[Export] public float ConsumeNoiseLoudness = 0.22f;
	[Export] public float ConsumeNoiseRange = 6.5f;
	[Export] public AudioStream ConsumeAudio;

	public AiItemCategory ItemCategory => Kind switch
	{
		ConsumableType.Water => AiItemCategory.Water,
		ConsumableType.Bandage => AiItemCategory.Medical,
		_ => AiItemCategory.Food
	};

	public int BaseAiValue => AiItemValue >= 0
		? AiItemValue
		: Kind switch
		{
			ConsumableType.Water => ItemValueCatalog.DefaultWaterValue,
			ConsumableType.Bandage => ItemValueCatalog.DefaultBandageValue,
			_ => ItemValueCatalog.DefaultFoodValue
		};

	public float GetEffectiveAiValue() => UsesRemaining <= 0 ? 0.0f : BaseAiValue * (1.0f + Mathf.Max(0, UsesRemaining - 1) * 0.35f);

	private static AudioStreamWav _defaultEatWav;
	private static AudioStreamWav _defaultDrinkWav;
	private static AudioStreamWav _defaultBandageWav;

	public bool Consume(Player3d player)
	{
		if (player == null || UsesRemaining <= 0)
			return false;

		if (Kind == ConsumableType.Bandage)
		{
			if (player.Health == null || player.Health.IsDead || player.Health.CurrentHealth >= player.Health.MaxHealth - 0.01f)
				return false;

			player.Health.Heal(player.Health.MaxHealth * RestoreAmount);
		}
		else
		{
			if (player.Needs == null)
				return false;

			if (Kind == ConsumableType.Food)
				player.Needs.RecordAte(RestoreAmount);
			else
				player.Needs.RecordDrank(RestoreAmount);
		}

		PlayConsumeAudio(player);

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

	// Allows survival NPCs to consume this item and emit the same diegetic sound
	public bool ConsumeByNpc(Node3D consumer, out float restoredAmount)
	{
		restoredAmount = 0.0f;
		if (consumer == null || UsesRemaining <= 0)
			return false;

		restoredAmount = RestoreAmount;
		PlayConsumeAudio(consumer);

		UsesRemaining--;
		if (UsesRemaining <= 0)
		{
			QueueFree();
		}

		return true;
	}

	private void PlayConsumeAudio(Node3D consumer)
	{
		AudioStream stream = ConsumeAudio ?? Kind switch
		{
			ConsumableType.Water => _defaultDrinkWav ??= BuildDrinkWav(),
			ConsumableType.Bandage => _defaultBandageWav ??= BuildBandageWav(),
			_ => _defaultEatWav ??= BuildEatWav()
		};

		if (AcousticSystem.Instance != null)
		{
			AcousticSystem.Instance.EmitSound(
				consumer.GlobalPosition,
				ConsumeNoiseLoudness,
				ConsumeNoiseRange,
				AcousticSoundType.ItemUse,
				consumer,
				stream,
				0.94f,
				1.06f,
				-7.0f
			);
		}
		else if (stream != null)
		{
			var oneShot = new AudioStreamPlayer { Stream = stream, VolumeDb = -8.0f };
			GetTree().CurrentScene?.AddChild(oneShot);
			oneShot.Finished += () => oneShot.QueueFree();
			oneShot.Play();
		}
	}

	private static AudioStreamWav BuildEatWav()
	{
		const int sampleRate = 22050;
		const float duration = 0.55f;
		int count = (int)(sampleRate * duration);
		byte[] pcm = new byte[count * 2];
		float lp = 0.0f;
		var rng = new RandomNumberGenerator { Seed = 611 };

		for (int i = 0; i < count; i++)
		{
			float t = (float)i / sampleRate;
			float p = t / duration;
			// Two crisp chew bursts
			float burst = Mathf.Pow(Mathf.Max(0.0f, Mathf.Sin(p * Mathf.Pi * 2.0f)), 1.6f);
			float env = Mathf.Sin(p * Mathf.Pi) * (0.25f + 0.75f * burst);
			float noise = rng.RandfRange(-1.0f, 1.0f);
			lp = Mathf.Lerp(lp, noise, 0.24f);
			float crunch = (noise - lp) * 0.75f + lp * 0.35f;
			float sample = Mathf.Clamp(crunch * env * 0.52f, -1.0f, 1.0f);
			short s = (short)(sample * short.MaxValue);
			pcm[i * 2] = (byte)(s & 0xFF);
			pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
		}

		return MakeMono16Wav(pcm, sampleRate);
	}

	private static AudioStreamWav BuildDrinkWav()
	{
		const int sampleRate = 22050;
		const float duration = 0.62f;
		int count = (int)(sampleRate * duration);
		byte[] pcm = new byte[count * 2];
		float lp = 0.0f;
		var rng = new RandomNumberGenerator { Seed = 712 };

		for (int i = 0; i < count; i++)
		{
			float t = (float)i / sampleRate;
			float p = t / duration;
			// Two soft glug/swallow pulses
			float gulp = Mathf.Pow(Mathf.Max(0.0f, Mathf.Sin(p * Mathf.Pi * 2.0f)), 2.0f);
			float freq = 140.0f + 95.0f * Mathf.Sin(p * Mathf.Pi * 4.0f);
			float tone = Mathf.Sin(Mathf.Tau * freq * t) * 0.45f;
			float noise = rng.RandfRange(-1.0f, 1.0f);
			lp = Mathf.Lerp(lp, noise, 0.12f);
			float sample = Mathf.Clamp((tone + lp * 0.65f) * gulp * 0.48f, -1.0f, 1.0f);
			short s = (short)(sample * short.MaxValue);
			pcm[i * 2] = (byte)(s & 0xFF);
			pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
		}

		return MakeMono16Wav(pcm, sampleRate);
	}

	private static AudioStreamWav BuildBandageWav()
	{
		const int sampleRate = 22050;
		const float duration = 0.68f;
		int count = (int)(sampleRate * duration);
		byte[] pcm = new byte[count * 2];
		float lp = 0.0f;
		var rng = new RandomNumberGenerator { Seed = 823 };

		for (int i = 0; i < count; i++)
		{
			float t = (float)i / sampleRate;
			float p = t / duration;
			// Soft rhythmic cloth-wrapping swishes
			float wrap = 0.35f + 0.65f * Mathf.Pow(Mathf.Max(0.0f, Mathf.Sin(p * Mathf.Pi * 3.0f)), 1.5f);
			float env = Mathf.Sin(p * Mathf.Pi) * wrap;
			float noise = rng.RandfRange(-1.0f, 1.0f);
			lp = Mathf.Lerp(lp, noise, 0.16f);
			float rustle = (noise - lp) * 0.45f + lp * 0.55f;
			float sample = Mathf.Clamp(rustle * env * 0.38f, -1.0f, 1.0f);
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
