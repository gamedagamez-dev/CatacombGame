using Godot;
using System;

// Grabbable physics consumable (food or water) that integrates with Player3d, PlayerSatchel,
// PlayerNeeds, and AcousticSystem. Press LMB (use_item) while holding to eat or drink.
public partial class ConsumableItem : RigidBody3D
{
	public enum ConsumableType
	{
		Food,
		Water
	}

	[ExportGroup("Consumable")]
	[Export] public ConsumableType Kind = ConsumableType.Food;
	[Export] public string DisplayName = "Ration Tin";
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float RestoreAmount = 0.45f;
	[Export] public int UsesRemaining = 1;

	[ExportGroup("Acoustics")]
	[Export] public float ConsumeNoiseLoudness = 0.22f;
	[Export] public float ConsumeNoiseRange = 6.5f;
	[Export] public AudioStream ConsumeAudio;

	private static AudioStreamWav _defaultEatWav;
	private static AudioStreamWav _defaultDrinkWav;

	public bool Consume(Player3d player)
	{
		if (player == null || player.Needs == null || UsesRemaining <= 0)
			return false;

		if (Kind == ConsumableType.Food)
			player.Needs.RecordAte(RestoreAmount);
		else
			player.Needs.RecordDrank(RestoreAmount);

		PlayConsumeAudio(player);

		UsesRemaining--;
		if (UsesRemaining <= 0)
		{
			if (player.HeldBody == this)
				player.DetachHeldBodyForStow();
			QueueFree();
		}

		return true;
	}

	private void PlayConsumeAudio(Player3d player)
	{
		AudioStream stream = ConsumeAudio ?? (Kind == ConsumableType.Food
			? (_defaultEatWav ??= BuildEatWav())
			: (_defaultDrinkWav ??= BuildDrinkWav()));

		if (AcousticSystem.Instance != null)
		{
			AcousticSystem.Instance.EmitSound(
				player.GlobalPosition,
				ConsumeNoiseLoudness,
				ConsumeNoiseRange,
				AcousticSoundType.ItemUse,
				player,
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
