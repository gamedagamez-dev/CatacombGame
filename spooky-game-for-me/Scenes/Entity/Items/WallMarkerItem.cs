using Godot;
using System;

// Physical chalk stick or aerosol spray paint can the player can hold and use to draw
// pixelated trail marks, arrows, and symbols directly onto catacomb walls.
// Chalk is quiet and subtle; spray paint is bold and longer-range but emits an audible hiss.
public partial class WallMarkerItem : RigidBody3D, IAiValuableItem
{
	public enum MarkerKind
	{
		Chalk,
		SprayPaint
	}

	[ExportGroup("Marker Settings")]
	[Export] public MarkerKind Kind = MarkerKind.Chalk;
	[Export] public Color PaintColor = new(0.08f, 0.08f, 0.09f, 1.0f);
	[Export] public float MaxCapacity = 100.0f;
	[Export] public float DrawRange = 1.75f;
	[Export] public float BrushRadiusMeters = 0.032f;
	[Export] public float DrainPerMeter = 4.2f;
	[Export] public float DrainPerSecondWhileHeldOnWall = 2.5f;

	[ExportGroup("Acoustics")]
	[Export] public float SoundLoudness = 0.08f;
	[Export] public float SoundRange = 3.2f;
	[Export] public float SoundIntervalSeconds = 0.28f;

	[ExportGroup("AI Valuation")]
	[Export] public int AiItemValue = 0;

	public float CapacityNormalized => MaxCapacity > 0.0f ? _remainingCapacity / MaxCapacity : 0.0f;
	public bool IsEmpty => _remainingCapacity <= 0.05f;
	public bool IsActivelyDrawing => _isDrawingThisFrame;
	public AiItemCategory ItemCategory => AiItemCategory.Utility;
	public int BaseAiValue => AiItemValue;
	public float GetEffectiveAiValue() => AiItemValue;

	private float _remainingCapacity;
	private bool _hasLastHit;
	private Vector3 _lastHitPos;
	private Vector3 _lastHitNormal;
	private bool _isDrawingThisFrame;
	private float _soundCooldown;

	private MeshInstance3D _bodyMesh;
	private MeshInstance3D _capMesh;
	private Vector3 _initialBodyScale = Vector3.One;

	// Procedurally synthesized short PCM clips shared across all chalk/spray instances
	private static AudioStreamWav _chalkScrapeWav;
	private static AudioStreamWav _sprayHissWav;

	public override void _Ready()
	{
		ContinuousCd = true;
		_remainingCapacity = MaxCapacity;

		_bodyMesh = GetNodeOrNull<MeshInstance3D>("BodyMesh");
		_capMesh = GetNodeOrNull<MeshInstance3D>("CapMesh");
		if (_bodyMesh != null)
			_initialBodyScale = _bodyMesh.Scale;

		ApplyPaintColor(PaintColor);
		EnsureProceduralSounds();
	}

	public void ApplyPaintColor(Color color)
	{
		PaintColor = color;
		if (Kind == MarkerKind.Chalk && _bodyMesh != null)
		{
			var mat = new StandardMaterial3D
			{
				AlbedoColor = color,
				Roughness = 0.96f,
				Metallic = 0.0f
			};
			_bodyMesh.MaterialOverride = mat;
		}
		else if (Kind == MarkerKind.SprayPaint && _capMesh != null)
		{
			var mat = new StandardMaterial3D
			{
				AlbedoColor = color,
				Roughness = 0.48f,
				Metallic = 0.05f
			};
			_capMesh.MaterialOverride = mat;
		}
	}

	// Called every physics frame by Player3d while this marker is held in main hand or offhand.
	public void UpdateDrawing(Player3d player, Camera3D camera, float dt, bool wantDraw)
	{
		if (_soundCooldown > 0.0f)
			_soundCooldown = Mathf.Max(0.0f, _soundCooldown - dt);

		if (!wantDraw || IsEmpty || player == null || camera == null || !IsInsideTree())
		{
			_hasLastHit = false;
			_isDrawingThisFrame = false;
			return;
		}

		// Raycast from camera center against static world geometry (layer 1)
		Vector3 origin = camera.GlobalPosition;
		Vector3 forward = -camera.GlobalTransform.Basis.Z;
		Vector3 end = origin + forward * DrawRange;

		var spaceState = GetWorld3D()?.DirectSpaceState;
		if (spaceState == null)
		{
			_hasLastHit = false;
			_isDrawingThisFrame = false;
			return;
		}

		var exclude = new Godot.Collections.Array<Rid> { GetRid(), player.GetRid() };
		if (player.HeldBody != null && IsInstanceValid(player.HeldBody))
			exclude.Add(player.HeldBody.GetRid());
		if (player.ChestItem != null && IsInstanceValid(player.ChestItem))
			exclude.Add(player.ChestItem.GetRid());

		var query = PhysicsRayQueryParameters3D.Create(origin, end, collisionMask: 1u, exclude: exclude);
		query.CollideWithAreas = false;
		query.CollideWithBodies = true;

		var hit = spaceState.IntersectRay(query);
		if (hit.Count == 0)
		{
			_hasLastHit = false;
			_isDrawingThisFrame = false;
			return;
		}

		// Only draw on static architecture (walls, floors, ceilings), not loose props
		if (hit.TryGetValue("collider", out Variant colVar) && colVar.AsGodotObject() is not StaticBody3D)
		{
			_hasLastHit = false;
			_isDrawingThisFrame = false;
			return;
		}

		Vector3 hitPos = (Vector3)hit["position"];
		Vector3 hitNormal = ((Vector3)hit["normal"]).Normalized();

		WallMarkCanvas canvas = WallMarkCanvas.EnsureInstance(this);
		if (canvas == null)
			return;

		// Continue the previous stroke if still on the same surface and reasonably close
		bool continueStroke = _hasLastHit
			&& _lastHitNormal.Dot(hitNormal) > 0.88f
			&& _lastHitPos.DistanceTo(hitPos) < 0.45f;

		Vector3 strokeStart = continueStroke ? _lastHitPos : hitPos;
		float strokeDist = strokeStart.DistanceTo(hitPos);

		// Avoid wasting paint when holding still on the exact same pixel, while still allowing spray buildup
		bool shouldPaint = !continueStroke || strokeDist >= 0.008f || (Kind == MarkerKind.SprayPaint && _soundCooldown <= 0.01f);
		if (shouldPaint)
		{
			canvas.PaintStrokeSegment(
				strokeStart,
				hitPos,
				hitNormal,
				PaintColor,
				isSprayPaint: Kind == MarkerKind.SprayPaint,
				brushRadiusMeters: BrushRadiusMeters
			);

			float drain = strokeDist * DrainPerMeter + DrainPerSecondWhileHeldOnWall * dt;
			_remainingCapacity = Mathf.Max(0.0f, _remainingCapacity - drain);
			UpdateWearVisual();
		}

		_lastHitPos = hitPos;
		_lastHitNormal = hitNormal;
		_hasLastHit = true;
		_isDrawingThisFrame = true;

		if (_soundCooldown <= 0.0f && (strokeDist >= 0.005f || Kind == MarkerKind.SprayPaint))
		{
			_soundCooldown = SoundIntervalSeconds;
			EmitDrawingSound(hitPos, player);
		}
	}

	public void ResetStroke()
	{
		_hasLastHit = false;
		_isDrawingThisFrame = false;
	}

	private void UpdateWearVisual()
	{
		// Visually wears down the chalk stick as you use it
		if (Kind == MarkerKind.Chalk && _bodyMesh != null)
		{
			float ratio = Mathf.Lerp(0.28f, 1.0f, CapacityNormalized);
			_bodyMesh.Scale = new Vector3(_initialBodyScale.X, _initialBodyScale.Y * ratio, _initialBodyScale.Z);
		}
	}

	private void EmitDrawingSound(Vector3 worldPos, Player3d player)
	{
		if (AcousticSystem.Instance == null)
			return;

		AudioStream clip = Kind == MarkerKind.SprayPaint ? _sprayHissWav : _chalkScrapeWav;
		float pitchMin = Kind == MarkerKind.SprayPaint ? 0.94f : 0.88f;
		float pitchMax = Kind == MarkerKind.SprayPaint ? 1.08f : 1.14f;
		float dbOffset = Kind == MarkerKind.SprayPaint ? -7.5f : -14.0f;

		AcousticSystem.Instance.EmitSound(
			worldPos,
			SoundLoudness,
			SoundRange,
			AcousticSoundType.ItemUse,
			player,
			clip,
			pitchMin,
			pitchMax,
			dbOffset
		);
	}

	private static void EnsureProceduralSounds()
	{
		if (_chalkScrapeWav == null)
			_chalkScrapeWav = BuildNoiseWav(durationSec: 0.16f, sampleRate: 16000, highPassAlpha: 0.72f, gain: 0.30f, seed: 4123);

		if (_sprayHissWav == null)
			_sprayHissWav = BuildNoiseWav(durationSec: 0.28f, sampleRate: 16000, highPassAlpha: 0.86f, gain: 0.55f, seed: 9817);
	}

	// Builds a short mono 16-bit PCM filtered-noise WAV in memory (dry scrape for chalk, crisp hiss for spray paint)
	private static AudioStreamWav BuildNoiseWav(float durationSec, int sampleRate, float highPassAlpha, float gain, ulong seed)
	{
		int sampleCount = Mathf.Max(256, Mathf.RoundToInt(durationSec * sampleRate));
		byte[] pcm = new byte[sampleCount * 2];
		var rng = new RandomNumberGenerator { Seed = seed };

		float prevIn = 0.0f;
		float prevOut = 0.0f;
		int fadeSamples = Mathf.Min(sampleCount / 5, 480);

		for (int i = 0; i < sampleCount; i++)
		{
			float white = rng.RandfRange(-1.0f, 1.0f);
			// Simple 1-pole high-pass filter for airy hiss / chalky grit
			float hp = highPassAlpha * (prevOut + white - prevIn);
			prevIn = white;
			prevOut = hp;

			float env = 1.0f;
			if (i < fadeSamples)
				env = (float)i / fadeSamples;
			else if (i > sampleCount - fadeSamples)
				env = (float)(sampleCount - i) / fadeSamples;

			float sample = Mathf.Clamp(hp * gain * env, -0.95f, 0.95f);
			short s16 = (short)Mathf.RoundToInt(sample * 32767.0f);
			pcm[i * 2] = (byte)(s16 & 0xFF);
			pcm[i * 2 + 1] = (byte)((s16 >> 8) & 0xFF);
		}

		return new AudioStreamWav
		{
			Data = pcm,
			Format = AudioStreamWav.FormatEnum.Format16Bits,
			MixRate = sampleRate,
			Stereo = false
		};
	}
}
