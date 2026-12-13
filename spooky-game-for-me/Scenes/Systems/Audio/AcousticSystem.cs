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
	public readonly float PerceivedLoudness; // Combined loudest perceived signal (0.0 = inaudible)
	public readonly float DirectLoudness;    // Signal passing straight through air or stone walls
	public readonly float BounceLoudness;    // Signal bouncing through corridors around corners
	public readonly float Distance;
	public readonly int WallCount;
	public readonly float WallThickness;     // Estimated meters of solid stone along direct ray
	public readonly int BounceCount;         // Number of wall reflections on best corridor path (0 if none)
	public readonly float ReflectedPathLength;
	public readonly Vector3 ApparentPosition; // Corner bounce point when reflecting, else true source
	public readonly bool IsMuffled;

	public bool HasCorridorPath => BounceCount > 0 && BounceLoudness > 0.005f;

	public AcousticPerception(
		float perceivedLoudness,
		float directLoudness,
		float bounceLoudness,
		float distance,
		int wallCount,
		float wallThickness,
		int bounceCount,
		float reflectedPathLength,
		Vector3 apparentPosition,
		bool isMuffled)
	{
		PerceivedLoudness = perceivedLoudness;
		DirectLoudness = directLoudness;
		BounceLoudness = bounceLoudness;
		Distance = distance;
		WallCount = wallCount;
		WallThickness = wallThickness;
		BounceCount = bounceCount;
		ReflectedPathLength = reflectedPathLength;
		ApparentPosition = apparentPosition;
		IsMuffled = isMuffled;
	}
}

public partial class AcousticSystem : Node
{
	public static AcousticSystem Instance { get; private set; }

	// Future AI/NPC listeners subscribe here to react to sound events with tunnel-occluded loudness
	public event Action<AcousticEvent> SoundEmitted;

	[ExportGroup("Wall Thickness & Muffling")]
	[Export] public float WallEntryTransmission = 0.56f;   // Initial energy kept upon entering stone
	[Export] public float StoneAbsorptionPerMeter = 1.05f; // Exponential decay per meter of solid stone
	[Export] public float MinWallThickness = 0.20f;        // Fallback thickness for thin single-sided planes
	[Export] public float MaxPenetrableThickness = 4.2f;   // Beyond this thickness, direct sound is inaudible
	[Export] public int MaxWallRaySteps = 12;

	[ExportGroup("Corridor Bounce & Reverb")]
	[Export] public int BounceRayCount = 12;               // Horizontal bounce probes around the sound source
	[Export] public int MaxBounces = 2;                    // Wall bounces per probe (handles L, T, and Z corners)
	[Export] public float MaxBounceLegDistance = 14.0f;    // Max distance of a single reflection leg
	[Export] public float BounceEnergyRetention = 0.78f;   // Loudness retained per stone corridor bounce
	[Export] public float BounceRangeMultiplier = 1.2f;    // Reflected corridor echoes carry slightly farther

	[ExportGroup("Collision & Debug")]
	[Export] public uint OcclusionCollisionMask = 1;       // World geometry layer
	[Export] public bool DebugPrintEvents = false;

	private const string DirectBusName = "CatacombDirect";
	private const string ReverbBusName = "CatacombReverb";
	private const string ThinWallBusName = "CatacombThinWall";
	private const string ThickWallBusName = "CatacombThickWall";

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
	/// and player-audible 3D playback with corridor bounce reverb and wall-thickness muffling.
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

		SoundEmitted?.Invoke(acousticEvent);
	}

	/// <summary>
	/// Evaluates how loud an AcousticEvent sounds at listenerPosition using both:
	/// 1) Direct path transmission attenuated dynamically by solid stone wall thickness, and
	/// 2) Multi-bounce corridor reflection rays so sounds reverberate clearly around corners.
	/// </summary>
	public AcousticPerception EvaluatePerception(AcousticEvent soundEvent, Vector3 listenerPosition, Rid? excludeBody = null)
	{
		float dist = soundEvent.Position.DistanceTo(listenerPosition);
		float maxCheckRange = soundEvent.MaxRange * BounceRangeMultiplier;
		if (dist >= maxCheckRange || soundEvent.MaxRange <= 0.01f)
		{
			return new AcousticPerception(0.0f, 0.0f, 0.0f, dist, 0, 0.0f, 0, 0.0f, soundEvent.Position, false);
		}

		float directDistFactor = ComputeDistanceFactor(dist, soundEvent.MaxRange);

		// Very close sounds (e.g., player's own feet) don't need wall occlusion or bounce probes
		if (dist < 1.15f)
		{
			float closeLoudness = soundEvent.BaseLoudness * directDistFactor;
			return new AcousticPerception(closeLoudness, closeLoudness, 0.0f, dist, 0, 0.0f, 0, 0.0f, soundEvent.Position, false);
		}

		World3D world = GetViewport()?.World3D;
		if (world == null)
		{
			float fallbackLoudness = soundEvent.BaseLoudness * directDistFactor;
			return new AcousticPerception(fallbackLoudness, fallbackLoudness, 0.0f, dist, 0, 0.0f, 0, 0.0f, soundEvent.Position, false);
		}

		var exclude = new Godot.Collections.Array<Rid>();
		if (excludeBody.HasValue)
			exclude.Add(excludeBody.Value);
		if (soundEvent.Source is CollisionObject3D srcCol)
			exclude.Add(srcCol.GetRid());

		PhysicsDirectSpaceState3D spaceState = world.DirectSpaceState;

		// Lift ray slightly off the floor so footsteps and dropped floor props don't immediately clip floor geometry
		Vector3 rayStart = soundEvent.Position + Vector3.Up * 0.25f;

		// 1) Measure direct path wall count and dynamic solid stone thickness
		MeasureWallOcclusion(spaceState, rayStart, listenerPosition, exclude, out int wallCount, out float wallThickness);

		if (wallCount == 0)
		{
			float openLoudness = soundEvent.BaseLoudness * directDistFactor;
			return new AcousticPerception(openLoudness, openLoudness, 0.0f, dist, 0, 0.0f, 0, 0.0f, soundEvent.Position, false);
		}

		// Compute dynamic through-wall transmission based on measured stone thickness
		float directLoudness = 0.0f;
		if (dist < soundEvent.MaxRange && wallThickness < MaxPenetrableThickness)
		{
			float thicknessTransmission = WallEntryTransmission * Mathf.Exp(-wallThickness * StoneAbsorptionPerMeter);
			directLoudness = soundEvent.BaseLoudness * directDistFactor * thicknessTransmission;
		}

		// 2) Cast multi-bounce corridor rays to detect sound reverberating around corners
		FindBestCorridorBounce(
			spaceState,
			rayStart,
			listenerPosition,
			soundEvent.BaseLoudness,
			soundEvent.MaxRange * BounceRangeMultiplier,
			exclude,
			out float bounceLoudness,
			out int bestBounces,
			out float bestPathLength,
			out Vector3 bestBouncePoint
		);

		float perceived = Mathf.Max(directLoudness, bounceLoudness);
		bool hasCorridor = bestBounces > 0 && bounceLoudness > 0.005f;
		Vector3 apparentPos = hasCorridor
			? bestBouncePoint.Lerp(soundEvent.Position, 0.22f)
			: soundEvent.Position;

		bool isMuffled = !hasCorridor || directLoudness > bounceLoudness;

		return new AcousticPerception(
			perceived,
			directLoudness,
			bounceLoudness,
			dist,
			wallCount,
			wallThickness,
			bestBounces,
			bestPathLength,
			apparentPos,
			isMuffled
		);
	}

	private void MeasureWallOcclusion(
		PhysicsDirectSpaceState3D spaceState,
		Vector3 from,
		Vector3 to,
		Godot.Collections.Array<Rid> exclude,
		out int wallCount,
		out float totalThickness)
	{
		wallCount = 0;
		totalThickness = 0.0f;

		Vector3 delta = to - from;
		float totalLen = delta.Length();
		if (totalLen < 0.05f)
			return;

		Vector3 dir = delta / totalLen;
		var hitPoints = new List<Vector3>(MaxWallRaySteps);
		Vector3 cursor = from;

		for (int i = 0; i < MaxWallRaySteps; i++)
		{
			if (cursor.DistanceTo(to) < 0.08f)
				break;

			var query = PhysicsRayQueryParameters3D.Create(cursor, to, OcclusionCollisionMask, exclude);
			query.HitBackFaces = true;
			var result = spaceState.IntersectRay(query);
			if (result.Count == 0)
				break;

			Vector3 hitPos = (Vector3)result["position"];
			hitPoints.Add(hitPos);
			cursor = hitPos + dir * 0.04f;
		}

		if (hitPoints.Count == 0)
			return;

		// Estimate solid rock thickness across consecutive hit segments:
		// - Thin segments (<= 0.65m) are wall slabs or back-to-back room walls.
		// - Wider gaps (> 0.65m) are checked vertically: if no floor+ceiling exists, it's solid uncarved rock.
		int idx = 0;
		while (idx < hitPoints.Count)
		{
			if (idx + 1 < hitPoints.Count)
			{
				Vector3 p0 = hitPoints[idx];
				Vector3 p1 = hitPoints[idx + 1];
				float segLen = p0.DistanceTo(p1);

				if (segLen <= 0.65f)
				{
					wallCount++;
					totalThickness += Mathf.Max(segLen, MinWallThickness);
					idx += 2;
					continue;
				}

				Vector3 mid = (p0 + p1) * 0.5f;
				if (!IsInsideHollowCorridor(spaceState, mid, exclude))
				{
					// Uncarved solid subterranean rock between non-adjacent rooms
					wallCount++;
					totalThickness += segLen;
					idx += 2;
					continue;
				}
			}

			// Single-sided wall hit or entry before an open intermediate room
			wallCount++;
			totalThickness += MinWallThickness;
			idx++;
		}
	}

	private bool IsInsideHollowCorridor(PhysicsDirectSpaceState3D spaceState, Vector3 point, Godot.Collections.Array<Rid> exclude)
	{
		var downQuery = PhysicsRayQueryParameters3D.Create(point, point - Vector3.Up * 2.6f, OcclusionCollisionMask, exclude);
		if (spaceState.IntersectRay(downQuery).Count == 0)
			return false;

		var upQuery = PhysicsRayQueryParameters3D.Create(point, point + Vector3.Up * 2.6f, OcclusionCollisionMask, exclude);
		return spaceState.IntersectRay(upQuery).Count > 0;
	}

	private void FindBestCorridorBounce(
		PhysicsDirectSpaceState3D spaceState,
		Vector3 sourcePos,
		Vector3 listenerPos,
		float baseLoudness,
		float maxBounceRange,
		Godot.Collections.Array<Rid> exclude,
		out float bestLoudness,
		out int bestBounces,
		out float bestPathLength,
		out Vector3 bestBouncePoint)
	{
		bestLoudness = 0.0f;
		bestBounces = 0;
		bestPathLength = 0.0f;
		bestBouncePoint = sourcePos;

		int rayCount = Mathf.Max(4, BounceRayCount);
		float angleStep = Mathf.Tau / rayCount;

		// Bias ring orientation toward listener so cardinal corridor directions are always sampled cleanly
		Vector3 toListenerFlat = listenerPos - sourcePos;
		toListenerFlat.Y = 0.0f;
		float baseAngle = toListenerFlat.LengthSquared() > 0.001f
			? Mathf.Atan2(toListenerFlat.X, toListenerFlat.Z)
			: 0.0f;

		for (int i = 0; i < rayCount; i++)
		{
			float angle = baseAngle + i * angleStep;
			Vector3 rayDir = new Vector3(Mathf.Sin(angle), 0.0f, Mathf.Cos(angle));

			TraceBounceRay(
				spaceState,
				sourcePos,
				rayDir,
				listenerPos,
				baseLoudness,
				maxBounceRange,
				exclude,
				ref bestLoudness,
				ref bestBounces,
				ref bestPathLength,
				ref bestBouncePoint
			);
		}

		// Also probe two angled ceiling bounces (helpful in arched tunnels or over low obstacles)
		if (toListenerFlat.LengthSquared() > 0.001f)
		{
			Vector3 forwardFlat = toListenerFlat.Normalized();
			Vector3 rightFlat = forwardFlat.Cross(Vector3.Up).Normalized();
			Vector3[] ceilingDirs =
			{
				(forwardFlat + Vector3.Up * 0.55f).Normalized(),
				(forwardFlat * 0.7f + rightFlat * 0.5f + Vector3.Up * 0.45f).Normalized(),
				(forwardFlat * 0.7f - rightFlat * 0.5f + Vector3.Up * 0.45f).Normalized()
			};

			foreach (Vector3 dir in ceilingDirs)
			{
				TraceBounceRay(
					spaceState,
					sourcePos,
					dir,
					listenerPos,
					baseLoudness,
					maxBounceRange,
					exclude,
					ref bestLoudness,
					ref bestBounces,
					ref bestPathLength,
					ref bestBouncePoint
				);
			}
		}
	}

	private void TraceBounceRay(
		PhysicsDirectSpaceState3D spaceState,
		Vector3 startPos,
		Vector3 startDir,
		Vector3 listenerPos,
		float baseLoudness,
		float maxBounceRange,
		Godot.Collections.Array<Rid> exclude,
		ref float bestLoudness,
		ref int bestBounces,
		ref float bestPathLength,
		ref Vector3 bestBouncePoint)
	{
		Vector3 origin = startPos;
		Vector3 dir = startDir;
		float traveled = 0.0f;

		for (int bounce = 1; bounce <= MaxBounces; bounce++)
		{
			float remaining = maxBounceRange - traveled;
			if (remaining < 0.5f)
				break;

			float legCap = Mathf.Min(MaxBounceLegDistance, remaining);
			var query = PhysicsRayQueryParameters3D.Create(origin, origin + dir * legCap, OcclusionCollisionMask, exclude);
			var hit = spaceState.IntersectRay(query);
			if (hit.Count == 0)
				break;

			Vector3 hitPos = (Vector3)hit["position"];
			Vector3 hitNormal = (Vector3)hit["normal"];
			float legDist = origin.DistanceTo(hitPos);
			traveled += legDist;

			// Pull slightly off the wall surface along the normal to avoid self-hits
			Vector3 bouncePoint = hitPos + hitNormal * 0.14f;

			// Check if this bounce point has a clear line-of-sight into the listener's corridor
			float distToListener = bouncePoint.DistanceTo(listenerPos);
			float totalPath = traveled + distToListener;
			if (totalPath < maxBounceRange)
			{
				var losQuery = PhysicsRayQueryParameters3D.Create(bouncePoint, listenerPos, OcclusionCollisionMask, exclude);
				if (spaceState.IntersectRay(losQuery).Count == 0)
				{
					float distFactor = ComputeDistanceFactor(totalPath, maxBounceRange);
					float bounceFactor = Mathf.Pow(BounceEnergyRetention, bounce);
					float candidateLoudness = baseLoudness * distFactor * bounceFactor;

					if (candidateLoudness > bestLoudness)
					{
						bestLoudness = candidateLoudness;
						bestBounces = bounce;
						bestPathLength = totalPath;
						bestBouncePoint = bouncePoint;
					}
				}
			}

			// Reflect ray off the corridor wall for the next bounce
			dir = dir.Bounce(hitNormal).Normalized();
			origin = bouncePoint;
		}
	}

	private static float ComputeDistanceFactor(float distance, float maxRange)
	{
		if (distance >= maxRange || maxRange <= 0.01f)
			return 0.0f;

		float t = 1.0f - (distance / maxRange);
		return t * t;
	}

	private void PlaySpatialAudio(AcousticEvent soundEvent, AudioStream stream, float pitchMin, float pitchMax, float volumeDbOffset)
	{
		Camera3D listenerCam = GetViewport()?.GetCamera3D();
		Vector3 listenerPos = listenerCam != null ? listenerCam.GlobalPosition : soundEvent.Position;

		AcousticPerception p = EvaluatePerception(soundEvent, listenerPos);

		if (DebugPrintEvents)
		{
			GD.Print($"[Acoustic] {soundEvent.SoundType} dist={p.Distance:F1}m walls={p.WallCount} thick={p.WallThickness:F2}m bounces={p.BounceCount} path={p.ReflectedPathLength:F1}m direct={p.DirectLoudness:F2} bounce={p.BounceLoudness:F2}");
		}

		if (p.PerceivedLoudness <= 0.012f)
			return;

		// Case 1: Clear direct line-of-sight
		if (p.WallCount == 0)
		{
			SpawnAudioPlayer(
				soundEvent.Position,
				stream,
				DirectBusName,
				soundEvent.MaxRange,
				p.DirectLoudness,
				_rng.RandfRange(pitchMin, pitchMax),
				volumeDbOffset
			);
			return;
		}

		// Case 2: Around a corner — clear corridor reverberation from the bounce point
		if (p.HasCorridorPath)
		{
			float bouncePitchMul = p.BounceCount >= 2 ? 0.96f : 0.99f;
			SpawnAudioPlayer(
				p.ApparentPosition,
				stream,
				ReverbBusName,
				soundEvent.MaxRange * BounceRangeMultiplier,
				p.BounceLoudness,
				_rng.RandfRange(pitchMin, pitchMax) * bouncePitchMul,
				volumeDbOffset + 1.0f // Let corridor reflections read clearly around bends
			);

			// If the player is also right on the other side of a thin wall, layer a subtle muffled thud through the stone
			if (p.DirectLoudness > 0.09f && p.WallThickness <= 1.15f)
			{
				SpawnAudioPlayer(
					soundEvent.Position,
					stream,
					ThinWallBusName,
					soundEvent.MaxRange,
					p.DirectLoudness * 0.55f,
					_rng.RandfRange(pitchMin, pitchMax) * 0.88f,
					volumeDbOffset - 4.0f
				);
			}
			return;
		}

		// Case 3: Purely through-wall (no corridor reflection path) — muffle dynamically by stone thickness
		if (p.DirectLoudness <= 0.015f)
			return;

		bool isThinWall = p.WallThickness <= 1.25f;
		string wallBus = isThinWall ? ThinWallBusName : ThickWallBusName;
		float wallPitchMul = isThinWall ? 0.90f : 0.80f;
		float extraWallDb = Mathf.Clamp(-p.WallThickness * 3.8f, -18.0f, 0.0f);

		SpawnAudioPlayer(
			soundEvent.Position,
			stream,
			wallBus,
			soundEvent.MaxRange,
			p.DirectLoudness,
			_rng.RandfRange(pitchMin, pitchMax) * wallPitchMul,
			volumeDbOffset + extraWallDb
		);
	}

	private void SpawnAudioPlayer(
		Vector3 worldPos,
		AudioStream stream,
		string busName,
		float maxDistance,
		float perceivedLoudness,
		float pitchScale,
		float volumeDbOffset)
	{
		var player = new AudioStreamPlayer3D
		{
			Stream = stream,
			Bus = busName,
			MaxDistance = maxDistance,
			UnitSize = Mathf.Clamp(maxDistance * 0.32f, 1.8f, 9.0f),
			AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance,
			PitchScale = Mathf.Clamp(pitchScale, 0.5f, 2.0f)
		};

		float loudnessDb = Mathf.LinearToDb(Mathf.Clamp(perceivedLoudness, 0.02f, 2.0f));
		player.VolumeDb = Mathf.Clamp(loudnessDb + volumeDbOffset, -36.0f, 6.0f);

		Node sceneRoot = GetTree().CurrentScene ?? this;
		sceneRoot.AddChild(player);
		player.GlobalPosition = worldPos;
		player.Finished += () => player.QueueFree();
		player.Play();
	}

	private static void EnsureAcousticAudioBuses()
	{
		// 1. Direct line-of-sight: crisp sound with natural limestone tunnel ambience
		if (AudioServer.GetBusIndex(DirectBusName) == -1)
		{
			int idx = AudioServer.BusCount;
			AudioServer.AddBus(idx);
			AudioServer.SetBusName(idx, DirectBusName);
			AudioServer.SetBusSend(idx, "Master");

			var tunnelReverb = new AudioEffectReverb
			{
				RoomSize = 0.42f,
				Damping = 0.46f,
				Spread = 0.78f,
				PredelayMsec = 14.0f,
				PredelayFeedback = 0.15f,
				Wet = 0.24f,
				Dry = 0.94f
			};
			AudioServer.AddBusEffect(idx, tunnelReverb);
		}

		// 2. Around-the-corner corridor bounce: clear, reverberant echo wrapping down stone passages
		if (AudioServer.GetBusIndex(ReverbBusName) == -1)
		{
			int idx = AudioServer.BusCount;
			AudioServer.AddBus(idx);
			AudioServer.SetBusName(idx, ReverbBusName);
			AudioServer.SetBusSend(idx, "Master");

			var gentleRollOff = new AudioEffectLowPassFilter
			{
				CutoffHz = 3400.0f,
				Resonance = 0.5f
			};
			var corridorReverb = new AudioEffectReverb
			{
				RoomSize = 0.64f,
				Damping = 0.36f,
				Spread = 0.90f,
				PredelayMsec = 26.0f,
				PredelayFeedback = 0.28f,
				Wet = 0.54f,
				Dry = 0.78f
			};
			AudioServer.AddBusEffect(idx, gentleRollOff);
			AudioServer.AddBusEffect(idx, corridorReverb);
		}

		// 3. Thin wall occlusion: vaguely audible muffled sound from the other side of a wall
		if (AudioServer.GetBusIndex(ThinWallBusName) == -1)
		{
			int idx = AudioServer.BusCount;
			AudioServer.AddBus(idx);
			AudioServer.SetBusName(idx, ThinWallBusName);
			AudioServer.SetBusSend(idx, "Master");

			var lowPass = new AudioEffectLowPassFilter
			{
				CutoffHz = 900.0f,
				Resonance = 0.52f
			};
			var wallReverb = new AudioEffectReverb
			{
				RoomSize = 0.54f,
				Damping = 0.68f,
				Spread = 0.85f,
				Wet = 0.34f,
				Dry = 0.72f
			};
			AudioServer.AddBusEffect(idx, lowPass);
			AudioServer.AddBusEffect(idx, wallReverb);
		}

		// 4. Thick stone occlusion: deep, barely-audible low rumble only
		if (AudioServer.GetBusIndex(ThickWallBusName) == -1)
		{
			int idx = AudioServer.BusCount;
			AudioServer.AddBus(idx);
			AudioServer.SetBusName(idx, ThickWallBusName);
			AudioServer.SetBusSend(idx, "Master");

			var deepLowPass = new AudioEffectLowPassFilter
			{
				CutoffHz = 320.0f,
				Resonance = 0.45f
			};
			var deepReverb = new AudioEffectReverb
			{
				RoomSize = 0.62f,
				Damping = 0.82f,
				Spread = 0.90f,
				Wet = 0.42f,
				Dry = 0.55f
			};
			AudioServer.AddBusEffect(idx, deepLowPass);
			AudioServer.AddBusEffect(idx, deepReverb);
		}
	}
}
