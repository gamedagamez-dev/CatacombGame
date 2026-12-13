using Godot;
using System;
using System.Collections.Generic;

public enum AcousticSoundType
{
	Footstep,
	Landing,
	PropImpact,
	DoorOrBarricade,
	VoiceOrChatter,
	Gunshot,
	ItemUse
}

public readonly struct AcousticEvent
{
	public readonly Vector3 Position;
	public readonly float BaseLoudness; // 0.0 - 1.5+ (1.0 = sprint footstep, 2.0+ = gunshot)
	public readonly float MaxRange;     // Open-air hearing radius in meters
	public readonly AcousticSoundType SoundType;
	public readonly Node3D Source;

	public AcousticEvent(Vector3 position, float baseLoudness, float maxRange, AcousticSoundType soundType, Node3D source)
	{
		Position = position;
		BaseLoudness = baseLoudness;
		MaxRange = maxRange;
		SoundType = soundType;
		Source = source;
	}
}

public readonly struct AcousticPerception
{
	public readonly float PerceivedLoudness; // 0.0 = inaudible
	public readonly float Distance;
	public readonly int WallCount;
	public readonly bool IsMuffled;

	public AcousticPerception(float perceivedLoudness, float distance, int wallCount, bool isMuffled)
	{
		PerceivedLoudness = perceivedLoudness;
		Distance = distance;
		WallCount = wallCount;
		IsMuffled = isMuffled;
	}
}

public partial class AcousticSystem : Node
{
	public static AcousticSystem Instance { get; private set; }

	// Future AI/NPC listeners subscribe here to react to sound events with tunnel-occluded loudness
	public event Action<AcousticEvent> SoundEmitted;

	[ExportGroup("Propagation Tuning")]
	[Export] public float WallAttenuationMultiplier = 0.42f; // Loudness kept per stone wall penetrated
	[Export] public float CornerWrapMultiplier = 0.72f;      // Loudness kept when wrapping around an open corner
	[Export] public int MaxWallPenetrations = 3;
	[Export] public uint OcclusionCollisionMask = 1;         // World geometry layer
	[Export] public bool DebugPrintEvents = false;

	private const string DryBusName = "CatacombDry";
	private const string MuffledBusName = "CatacombMuffled";

	private readonly RandomNumberGenerator _rng = new();

	public override void _EnterTree()
	{
		Instance = this;
	}

	public override void _Ready()
	{
		_rng.Randomize();
		EnsureAcousticAudioBuses();
	}

	/// <summary>
	/// Emits a physics-based sound event for both AI detection (via SoundEmitted)
	/// and player-audible 3D playback with wall-occlusion muffling and tunnel reverb.
	/// </summary>
	public void EmitSound(
		Vector3 position,
		float baseLoudness,
		float maxRange,
		AcousticSoundType soundType,
		Node3D source = null,
		AudioStream audioStream = null,
		float pitchMin = 0.95f,
		float pitchMax = 1.05f,
		float volumeDbOffset = 0.0f)
	{
		var acousticEvent = new AcousticEvent(position, baseLoudness, maxRange, soundType, source);

		if (audioStream != null)
		{
			PlaySpatialAudio(acousticEvent, audioStream, pitchMin, pitchMax, volumeDbOffset);
		}

		if (DebugPrintEvents)
		{
			GD.Print($"[Acoustic] {soundType} loud={baseLoudness:F2} range={maxRange:F1}m @ {position}");
		}

		SoundEmitted?.Invoke(acousticEvent);
	}

	/// <summary>
	/// Evaluates how loud an AcousticEvent sounds at listenerPosition after distance falloff,
	/// stone wall occlusion, and simplified open-corner diffraction.
	/// Used by both AI hearing and player audio muffling.
	/// </summary>
	public AcousticPerception EvaluatePerception(AcousticEvent soundEvent, Vector3 listenerPosition, Rid? excludeBody = null)
	{
		float dist = soundEvent.Position.DistanceTo(listenerPosition);
		if (dist >= soundEvent.MaxRange || soundEvent.MaxRange <= 0.01f)
		{
			return new AcousticPerception(0.0f, dist, 0, false);
		}

		float distanceFactor = 1.0f - (dist / soundEvent.MaxRange);
		distanceFactor *= distanceFactor; // Quadratic inverse-like falloff feels natural in stone tunnels

		// Very close sounds (e.g., player's own feet) don't need wall occlusion checks
		if (dist < 1.15f)
		{
			return new AcousticPerception(soundEvent.BaseLoudness * distanceFactor, dist, 0, false);
		}

		World3D world = GetViewport()?.World3D;
		if (world == null)
		{
			return new AcousticPerception(soundEvent.BaseLoudness * distanceFactor, dist, 0, false);
		}

		var exclude = new Godot.Collections.Array<Rid>();
		if (excludeBody.HasValue)
			exclude.Add(excludeBody.Value);
		if (soundEvent.Source is CollisionObject3D srcCol)
			exclude.Add(srcCol.GetRid());

		int directWalls = CountWallIntersections(world.DirectSpaceState, soundEvent.Position, listenerPosition, exclude);

		if (directWalls == 0)
		{
			return new AcousticPerception(soundEvent.BaseLoudness * distanceFactor, dist, 0, false);
		}

		// Simplified corner diffraction: if blocked by 1 wall, probe open corridor space around a corner
		float occlusionFactor = Mathf.Pow(WallAttenuationMultiplier, directWalls);
		bool muffled = true;

		if (directWalls == 1 && HasOpenCornerPath(world.DirectSpaceState, soundEvent.Position, listenerPosition, exclude))
		{
			occlusionFactor = Mathf.Max(occlusionFactor, CornerWrapMultiplier);
		}

		float perceived = soundEvent.BaseLoudness * distanceFactor * occlusionFactor;
		return new AcousticPerception(perceived, dist, directWalls, muffled);
	}

	private int CountWallIntersections(PhysicsDirectSpaceState3D spaceState, Vector3 from, Vector3 to, Godot.Collections.Array<Rid> exclude)
	{
		int hits = 0;
		Vector3 dir = to - from;
		float totalLen = dir.Length();
		if (totalLen < 0.05f)
			return 0;

		Vector3 dirNorm = dir / totalLen;
		Vector3 cursor = from;

		for (int i = 0; i < MaxWallPenetrations; i++)
		{
			if (cursor.DistanceTo(to) < 0.12f)
				break;

			var query = PhysicsRayQueryParameters3D.Create(cursor, to, OcclusionCollisionMask, exclude);
			var result = spaceState.IntersectRay(query);
			if (result.Count == 0)
				break;

			hits++;
			Vector3 hitPos = (Vector3)result["position"];
			// Step past the thin wall surface (0.22m clears 0.125m Blockbench walls)
			cursor = hitPos + dirNorm * 0.22f;
		}

		return hits;
	}

	private bool HasOpenCornerPath(PhysicsDirectSpaceState3D spaceState, Vector3 from, Vector3 to, Godot.Collections.Array<Rid> exclude)
	{
		Vector3 mid = (from + to) * 0.5f;
		Vector3 side = (to - from).Cross(Vector3.Up);
		if (side.LengthSquared() < 0.0001f)
			return false;
		side = side.Normalized() * 1.4f;

		Vector3[] probes = { mid + side, mid - side };
		foreach (Vector3 probe in probes)
		{
			var q1 = PhysicsRayQueryParameters3D.Create(from, probe, OcclusionCollisionMask, exclude);
			if (spaceState.IntersectRay(q1).Count > 0)
				continue;

			var q2 = PhysicsRayQueryParameters3D.Create(probe, to, OcclusionCollisionMask, exclude);
			if (spaceState.IntersectRay(q2).Count == 0)
				return true;
		}

		return false;
	}

	private void PlaySpatialAudio(AcousticEvent soundEvent, AudioStream stream, float pitchMin, float pitchMax, float volumeDbOffset)
	{
		Camera3D listenerCam = GetViewport()?.GetCamera3D();
		Vector3 listenerPos = listenerCam != null ? listenerCam.GlobalPosition : soundEvent.Position;

		AcousticPerception perception = EvaluatePerception(soundEvent, listenerPos);
		if (perception.PerceivedLoudness <= 0.005f)
			return;

		var player = new AudioStreamPlayer3D
		{
			Stream = stream,
			Bus = perception.IsMuffled ? MuffledBusName : DryBusName,
			MaxDistance = soundEvent.MaxRange,
			UnitSize = Mathf.Clamp(soundEvent.MaxRange * 0.28f, 1.5f, 8.0f),
			AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance,
			PitchScale = _rng.RandfRange(pitchMin, pitchMax) * (perception.IsMuffled ? 0.92f : 1.0f)
		};

		// Map baseLoudness and wall occlusion into dB
		float wallDbPenalty = perception.IsMuffled ? -6.5f * perception.WallCount : 0.0f;
		float loudnessDb = Mathf.LinearToDb(Mathf.Clamp(soundEvent.BaseLoudness, 0.08f, 2.0f));
		player.VolumeDb = Mathf.Clamp(loudnessDb + wallDbPenalty + volumeDbOffset, -32.0f, 6.0f);

		Node sceneRoot = GetTree().CurrentScene ?? this;
		sceneRoot.AddChild(player);
		player.GlobalPosition = soundEvent.Position;
		player.Finished += () => player.QueueFree();
		player.Play();
	}

	private static void EnsureAcousticAudioBuses()
	{
		if (AudioServer.GetBusIndex(DryBusName) == -1)
		{
			int idx = AudioServer.BusCount;
			AudioServer.AddBus(idx);
			AudioServer.SetBusName(idx, DryBusName);
			AudioServer.SetBusSend(idx, "Master");

			var tunnelReverb = new AudioEffectReverb
			{
				RoomSize = 0.42f,
				Damping = 0.48f,
				Spread = 0.75f,
				Wet = 0.24f,
				Dry = 0.92f
			};
			AudioServer.AddBusEffect(idx, tunnelReverb);
		}

		if (AudioServer.GetBusIndex(MuffledBusName) == -1)
		{
			int idx = AudioServer.BusCount;
			AudioServer.AddBus(idx);
			AudioServer.SetBusName(idx, MuffledBusName);
			AudioServer.SetBusSend(idx, "Master");

			var lowPass = new AudioEffectLowPassFilter
			{
				CutoffHz = 650.0f,
				Resonance = 0.55f
			};
			var muffledReverb = new AudioEffectReverb
			{
				RoomSize = 0.56f,
				Damping = 0.65f,
				Spread = 0.85f,
				Wet = 0.36f,
				Dry = 0.75f
			};
			AudioServer.AddBusEffect(idx, lowPass);
			AudioServer.AddBusEffect(idx, muffledReverb);
		}
	}
}
