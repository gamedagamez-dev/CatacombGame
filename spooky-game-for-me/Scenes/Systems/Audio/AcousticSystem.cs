using Godot;
using System;
using System.Collections.Generic;

// Rough categories for every sound fired in the world so AI can eventually
// react differently to a dropped tin can vs. a gunshot vs. quiet footsteps.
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
	public readonly float BaseLoudness; // Rough scale: ~0.5 walk, 1.0 sprint, 2.0+ gunshot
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

// Result of evaluating a sound from a specific listener's position (either the player's camera
// or an AI's ears). Tracks both the direct through-wall bleed and the best corridor bounce path.
public readonly struct AcousticPerception
{
	public readonly float PerceivedLoudness; // Loudest of direct vs. bounced (0 = can't hear it)
	public readonly float DirectLoudness;    // What makes it straight through air or solid stone
	public readonly float BounceLoudness;    // What wraps around corners via corridor reflections
	public readonly float Distance;
	public readonly int WallCount;
	public readonly float WallThickness;     // Estimated meters of solid stone along the direct line
	public readonly int BounceCount;         // Reflections taken on the best corridor path (0 if none)
	public readonly float ReflectedPathLength;
	public readonly Vector3 ApparentPosition; // Shifted toward the corner bounce point when echoing around a bend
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

// Autoload singleton that drives both player spatial audio and future AI hearing.
// Instead of expensive real-time acoustic raytracing every frame, we run a handful of
// targeted raycasts only when a discrete sound actually happens (footstep, impact, etc.).
public partial class AcousticSystem : Node
{
	public static AcousticSystem Instance { get; private set; }

	// Future AI/NPC listeners hook into this so they hear the exact same occluded world the player does
	public event Action<AcousticEvent> SoundEmitted;

	[ExportGroup("Wall Thickness & Muffling")]
	[Export] public float WallEntryTransmission = 0.56f;   // Energy kept just from entering stone
	[Export] public float StoneAbsorptionPerMeter = 1.05f; // How fast stone eats sound per meter of thickness
	[Export] public float MinWallThickness = 0.20f;        // Safety floor for single-sided wall meshes
	[Export] public float MaxPenetrableThickness = 4.2f;   // Past this much rock, direct sound is completely dead
	[Export] public int MaxWallRaySteps = 12;

	[ExportGroup("Corridor Bounce & Reverb")]
	[Export] public int BounceRayCount = 12;               // Horizontal rays fanned out from the sound source
	[Export] public int MaxBounces = 2;                    // 2 bounces is enough to wrap around L, T, and Z corners
	[Export] public float MaxBounceLegDistance = 14.0f;    // Cap on how far one reflection leg can travel
	[Export] public float BounceEnergyRetention = 0.78f;   // Limestone tunnels bounce sound pretty well
	[Export] public float BounceRangeMultiplier = 1.2f;    // Echoes carry slightly farther down open halls

	[ExportGroup("AI Acoustics")]
	[Export] public int AiBounceRayCount = 6;              // Fewer horizontal bounce rays for AI listeners
	[Export] public int AiMaxWallRaySteps = 6;             // Tighter through-wall step cap for AI listeners

	[ExportGroup("Collision & Debug")]
	[Export] public uint OcclusionCollisionMask = 1;       // World geometry layer
	[Export] public bool DebugPrintEvents = false;

	// Four runtime buses give us smooth acoustic tiers without needing per-sound DSP instances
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

	// Main entry point for anything that makes noise (footsteps, dropped props, doors, etc.).
	// Plays the 3D audio for the player if a clip is provided, and broadcasts the event for AI.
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

	// Figures out how a sound reaches a listener: checks direct line-of-sight / wall thickness first,
	// then fans out bouncing rays to see if the sound can echo around an open corridor corner.
	public AcousticPerception EvaluatePerception(AcousticEvent soundEvent, Vector3 listenerPosition, Rid? excludeBody = null, bool isAiListener = false)
	{
		float dist = soundEvent.Position.DistanceTo(listenerPosition);
		float maxCheckRange = soundEvent.MaxRange * BounceRangeMultiplier;
		if (dist >= maxCheckRange || soundEvent.MaxRange <= 0.01f)
		{
			return new AcousticPerception(0.0f, 0.0f, 0.0f, dist, 0, 0.0f, 0, 0.0f, soundEvent.Position, false);
		}

		float directDistFactor = ComputeDistanceFactor(dist, soundEvent.MaxRange);

		// Skip raycasts for point-blank sounds (like the player's own footsteps)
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

		// Bump the origin up slightly so floor-level impacts (tin cans, feet) don't snag on the floor mesh
		Vector3 rayStart = soundEvent.Position + Vector3.Up * 0.25f;

		int wallStepCap = isAiListener ? Mathf.Max(2, AiMaxWallRaySteps) : Mathf.Max(2, MaxWallRaySteps);
		int bounceRayCap = isAiListener ? Mathf.Max(4, AiBounceRayCount) : Mathf.Max(4, BounceRayCount);

		// Step 1: check straight through the geometry and sum up how much solid rock is in the way
		MeasureWallOcclusion(spaceState, rayStart, listenerPosition, exclude, wallStepCap, out int wallCount, out float wallThickness);

		if (wallCount == 0)
		{
			float openLoudness = soundEvent.BaseLoudness * directDistFactor;
			return new AcousticPerception(openLoudness, openLoudness, 0.0f, dist, 0, 0.0f, 0, 0.0f, soundEvent.Position, false);
		}

		// Exponential falloff through stone: thin walls let a vague muffled thud through,
		// while several meters of solid limestone kill the direct signal completely
		float directLoudness = 0.0f;
		if (dist < soundEvent.MaxRange && wallThickness < MaxPenetrableThickness)
		{
			float thicknessTransmission = WallEntryTransmission * Mathf.Exp(-wallThickness * StoneAbsorptionPerMeter);
			directLoudness = soundEvent.BaseLoudness * directDistFactor * thicknessTransmission;
		}

		// Step 2: bounce rays off nearby walls to see if the sound can travel around an open corner
		// AI listeners use a lighter horizontal bounce fan and skip upward ceiling probes.
		FindBestCorridorBounce(
			spaceState,
			rayStart,
			listenerPosition,
			soundEvent.BaseLoudness,
			soundEvent.MaxRange * BounceRangeMultiplier,
			exclude,
			bounceRayCap,
			includeCeilingProbes: !isAiListener,
			out float bounceLoudness,
			out int bestBounces,
			out float bestPathLength,
			out Vector3 bestBouncePoint
		);

		float perceived = Mathf.Max(directLoudness, bounceLoudness);
		bool hasCorridor = bestBounces > 0 && bounceLoudness > 0.005f;

		// Shift the apparent 3D origin toward the corner it bounced off so the echo sounds like
		// it's actually coming down the hallway rather than teleporting through the wall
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

	// Steps a ray from source to listener with HitBackFaces enabled to estimate total rock thickness.
	// Because the procedural catacombs are hollow room meshes surrounded by empty void (representing
	// solid subterranean rock), we also check whether gaps between hits have a floor and ceiling.
	private void MeasureWallOcclusion(
		PhysicsDirectSpaceState3D spaceState,
		Vector3 from,
		Vector3 to,
		Godot.Collections.Array<Rid> exclude,
		int maxWallSteps,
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
		var hitPoints = new List<Vector3>(maxWallSteps);
		Vector3 cursor = from;

		for (int i = 0; i < maxWallSteps; i++)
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
			// Nudge just past the hit face so the next ray doesn't re-hit the exact same triangle
			cursor = hitPos + dir * 0.04f;
		}

		if (hitPoints.Count == 0)
			return;

		int idx = 0;
		while (idx < hitPoints.Count)
		{
			if (idx + 1 < hitPoints.Count)
			{
				Vector3 p0 = hitPoints[idx];
				Vector3 p1 = hitPoints[idx + 1];
				float segLen = p0.DistanceTo(p1);

				// Short span between hits = a normal wall slab or two adjacent room walls back-to-back
				if (segLen <= 0.65f)
				{
					wallCount++;
					totalThickness += Mathf.Max(segLen, MinWallThickness);
					idx += 2;
					continue;
				}

				// Longer span = check if the midpoint is inside another carved room or solid uncarved rock
				Vector3 mid = (p0 + p1) * 0.5f;
				if (!IsInsideHollowCorridor(spaceState, mid, exclude))
				{
					wallCount++;
					totalThickness += segLen;
					idx += 2;
					continue;
				}
			}

			// Fallback for single-sided wall hits or entering an open intermediate room
			wallCount++;
			totalThickness += MinWallThickness;
			idx++;
		}
	}

	// Quick vertical check: if there's both a floor below and ceiling above, we're in a carved corridor;
	// if not, we're outside the room meshes (which represents solid underground rock).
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
		int bounceRayCount,
		bool includeCeilingProbes,
		out float bestLoudness,
		out int bestBounces,
		out float bestPathLength,
		out Vector3 bestBouncePoint)
	{
		bestLoudness = 0.0f;
		bestBounces = 0;
		bestPathLength = 0.0f;
		bestBouncePoint = sourcePos;

		int rayCount = Mathf.Max(4, bounceRayCount);
		float angleStep = Mathf.Tau / rayCount;

		// Aim the ray ring relative to the listener so we always sample the corridor angles cleanly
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

		// Toss in a few upward-angled probes so sound can also bounce off vaulted ceilings or over low cover
		if (includeCeilingProbes && toListenerFlat.LengthSquared() > 0.001f)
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

			// Step slightly off the wall surface so the reflected ray doesn't immediately hit the same wall
			Vector3 bouncePoint = hitPos + hitNormal * 0.14f;

			// From this bounce point, can we see the listener cleanly? If so, sound can echo here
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

			// Reflect off the stone surface and continue to the next bounce
			dir = dir.Bounce(hitNormal).Normalized();
			origin = bouncePoint;
		}
	}

	// Quadratic falloff feels much more natural in dark tunnels than a linear drop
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

		// Case 1: Nothing in the way, play straight on the direct tunnel bus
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

		// Case 2: Blocked by a wall, but we found a corridor bounce path around the corner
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
				volumeDbOffset + 1.0f
			);

			// If the player is standing right on the other side of a thin wall, layer a quiet
			// muffled thud at the real origin so it feels physically grounded in the room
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

		// Case 3: No open corridor path — only muffled bleed through solid stone (if thin enough)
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

	// Spawns a fire-and-forget 3D audio player that cleans itself up as soon as the clip finishes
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

	// Builds our four acoustic buses programmatically at startup so we don't have to
	// maintain a separate default_bus_layout.tres file by hand
	private static void EnsureAcousticAudioBuses()
	{
		// Direct line-of-sight: clear audio with a touch of stone tunnel reverb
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

		// Corridor bounce: slightly rolled-off highs with a longer stone hall echo and pre-delay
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

		// Thin wall: muffled enough to tell it's behind stone, but still vaguely readable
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

		// Thick rock: only deep low-end rumble makes it through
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
