using Godot;
using System;

// Diegetic 3D pocket field notebook held up in front of the camera when pressing L.
// Displays the player's time-since tracking (last ate, drank, rested) on the left page
// and the 4-stage survival condition readout (Hunger, Thirst, Fatigue) on the right page.
public partial class PlayerNotebook : Node3D
{
	[ExportGroup("Notebook Animation")]
	[Export] public Vector3 ClosedLocalPos = new(-0.16f, -0.58f, -0.26f);
	[Export] public Vector3 OpenLocalPos = new(0.0f, -0.07f, -0.34f);
	[Export] public Vector3 ClosedLocalRotDeg = new(34.0f, 22.0f, 8.0f);
	[Export] public Vector3 OpenLocalRotDeg = new(-14.0f, 0.0f, 0.0f);
	[Export] public float OpenLerpSpeed = 11.5f;

	[ExportGroup("Acoustics")]
	[Export] public float RustleLoudness = 0.14f;
	[Export] public float RustleRange = 4.5f;

	[ExportGroup("Optional Custom Audio")]
	[Export] public AudioStream PageRustleAudio;

	public bool IsOpen { get; private set; }

	private Player3d _player;
	private PlayerNeeds _needs;
	private Node3D _leftPagePivot;
	private Node3D _rightPagePivot;
	private Label3D _leftPageText;
	private Label3D _rightPageText;
	private AudioStreamPlayer _rustlePlayer;

	private float _openAmount;
	private float _refreshTimer;

	public override void _Ready()
	{
		Camera3D cam = GetParentOrNull<Camera3D>();
		_player = cam?.GetParentOrNull<Node3D>()?.GetParentOrNull<Player3d>();
		_needs = _player?.GetNodeOrNull<PlayerNeeds>("PlayerNeeds");

		PageRustleAudio ??= BuildPaperRustleWav();
		_rustlePlayer = new AudioStreamPlayer { Name = "NotebookRustleAudio" };
		AddChild(_rustlePlayer);

		BuildNotebookVisuals();

		Position = ClosedLocalPos;
		RotationDegrees = ClosedLocalRotDeg;
		Visible = false;
	}

	public void Toggle()
	{
		SetOpen(!IsOpen);
	}

	public void SetOpen(bool open)
	{
		if (IsOpen == open)
			return;

		IsOpen = open;
		if (IsOpen)
		{
			Visible = true;
			RefreshPages();
		}

		PlayPaperRustle(IsOpen ? 1.04f : 0.88f);
	}

	public override void _Process(double delta)
	{
		float dt = (float)delta;
		float target = IsOpen ? 1.0f : 0.0f;
		_openAmount = Mathf.Lerp(_openAmount, target, Mathf.Clamp(OpenLerpSpeed * dt, 0.0f, 1.0f));

		if (!IsOpen && _openAmount < 0.01f)
		{
			_openAmount = 0.0f;
			Visible = false;
			return;
		}

		Position = ClosedLocalPos.Lerp(OpenLocalPos, _openAmount);
		RotationDegrees = ClosedLocalRotDeg.Lerp(OpenLocalRotDeg, _openAmount);

		// Fold pages open like a real pocket journal
		if (_leftPagePivot != null && _rightPagePivot != null)
		{
			float leftAngle = Mathf.Lerp(78.0f, 10.0f, _openAmount);
			float rightAngle = Mathf.Lerp(-78.0f, -10.0f, _openAmount);
			_leftPagePivot.RotationDegrees = new Vector3(0.0f, leftAngle, 0.0f);
			_rightPagePivot.RotationDegrees = new Vector3(0.0f, rightAngle, 0.0f);
		}

		if (IsOpen)
		{
			_refreshTimer -= dt;
			if (_refreshTimer <= 0.0f)
			{
				_refreshTimer = 0.25f;
				RefreshPages();
			}
		}
	}

	public void RefreshPages()
	{
		_needs ??= _player?.GetNodeOrNull<PlayerNeeds>("PlayerNeeds");
		if (_needs == null || _leftPageText == null || _rightPageText == null)
			return;

		string ateStr = PlayerNeeds.FormatTimeSince(_needs.TimeSinceLastAteSeconds);
		string drankStr = PlayerNeeds.FormatTimeSince(_needs.TimeSinceLastDrankSeconds);
		string restStr = PlayerNeeds.FormatTimeSince(_needs.TimeSinceLastRestedSeconds);

		_leftPageText.Text =
			"FIELD LOG\n" +
			"----------------\n\n" +
			$"LAST ATE\n  {ateStr}\n\n" +
			$"LAST DRANK\n  {drankStr}\n\n" +
			$"LAST REST\n  {restStr}\n\n" +
			"----------------\n" +
			"[L] close\n" +
			"[V] check body";

		var hStage = _needs.HungerStage;
		var tStage = _needs.ThirstStage;
		var fStage = _needs.FatigueStage;

		_rightPageText.Text =
			"CONDITION\n" +
			"----------------\n\n" +
			$"HUNGER\n  {PlayerNeeds.GetStagePips(hStage)}\n  {PlayerNeeds.GetStageName("Hunger", hStage)}\n\n" +
			$"THIRST\n  {PlayerNeeds.GetStagePips(tStage)}\n  {PlayerNeeds.GetStageName("Thirst", tStage)}\n\n" +
			$"FATIGUE\n  {PlayerNeeds.GetStagePips(fStage)}\n  {PlayerNeeds.GetStageName("Fatigue", fStage)}";
	}

	private void BuildNotebookVisuals()
	{
		var leatherMat = new StandardMaterial3D
		{
			AlbedoColor = new Color(0.18f, 0.13f, 0.10f),
			Roughness = 0.88f
		};
		// Matte aged paper with zero specular prevents close flashlight beams from blowing out the text
		var paperMat = new StandardMaterial3D
		{
			AlbedoColor = new Color(0.58f, 0.53f, 0.44f),
			Roughness = 1.0f,
			MetallicSpecular = 0.0f,
			EmissionEnabled = true,
			Emission = new Color(0.58f, 0.53f, 0.44f),
			EmissionEnergyMultiplier = 0.06f
		};

		// Spine at center
		var spine = new MeshInstance3D
		{
			Name = "Spine",
			Mesh = new BoxMesh { Size = new Vector3(0.014f, 0.178f, 0.012f) },
			MaterialOverride = leatherMat,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
		};
		AddChild(spine);

		// Left cover + page
		_leftPagePivot = new Node3D { Name = "LeftPivot", Position = new Vector3(-0.005f, 0.0f, 0.0f) };
		AddChild(_leftPagePivot);

		var leftCover = new MeshInstance3D
		{
			Mesh = new BoxMesh { Size = new Vector3(0.128f, 0.178f, 0.004f) },
			Position = new Vector3(-0.064f, 0.0f, -0.003f),
			MaterialOverride = leatherMat,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
		};
		var leftPaper = new MeshInstance3D
		{
			Mesh = new BoxMesh { Size = new Vector3(0.118f, 0.168f, 0.005f) },
			Position = new Vector3(-0.061f, 0.0f, 0.002f),
			MaterialOverride = paperMat,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
		};
		_leftPagePivot.AddChild(leftCover);
		_leftPagePivot.AddChild(leftPaper);

		_leftPageText = CreatePageLabel();
		_leftPageText.Position = new Vector3(-0.112f, 0.072f, 0.0052f);
		_leftPagePivot.AddChild(_leftPageText);

		// Right cover + page
		_rightPagePivot = new Node3D { Name = "RightPivot", Position = new Vector3(0.005f, 0.0f, 0.0f) };
		AddChild(_rightPagePivot);

		var rightCover = new MeshInstance3D
		{
			Mesh = new BoxMesh { Size = new Vector3(0.128f, 0.178f, 0.004f) },
			Position = new Vector3(0.064f, 0.0f, -0.003f),
			MaterialOverride = leatherMat,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
		};
		var rightPaper = new MeshInstance3D
		{
			Mesh = new BoxMesh { Size = new Vector3(0.118f, 0.168f, 0.005f) },
			Position = new Vector3(0.061f, 0.0f, 0.002f),
			MaterialOverride = paperMat,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
		};
		_rightPagePivot.AddChild(rightCover);
		_rightPagePivot.AddChild(rightPaper);

		_rightPageText = CreatePageLabel();
		_rightPageText.Position = new Vector3(0.011f, 0.072f, 0.0052f);
		_rightPagePivot.AddChild(_rightPageText);
	}

	private static Label3D CreatePageLabel()
	{
		return new Label3D
		{
			PixelSize = 0.00052f,
			FontSize = 18,
			OutlineSize = 0,
			Modulate = new Color(0.08f, 0.06f, 0.05f, 0.98f),
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Top,
			Shaded = false,
			DoubleSided = false,
			LineSpacing = 2.0f
		};
	}

	private void PlayPaperRustle(float pitch)
	{
		if (PageRustleAudio != null)
		{
			_rustlePlayer.Stream = PageRustleAudio;
			_rustlePlayer.VolumeDb = -12.0f;
			_rustlePlayer.PitchScale = pitch;
			_rustlePlayer.Play();
		}

		if (AcousticSystem.Instance != null && _player != null)
		{
			AcousticSystem.Instance.EmitSound(
				_player.GlobalPosition,
				RustleLoudness,
				RustleRange,
				AcousticSoundType.ItemUse,
				_player,
				null
			);
		}
	}

	private static AudioStreamWav BuildPaperRustleWav()
	{
		const int sampleRate = 22050;
		const float duration = 0.24f;
		int count = (int)(sampleRate * duration);
		byte[] pcm = new byte[count * 2];
		float lp = 0.0f;
		var rng = new RandomNumberGenerator { Seed = 505 };

		for (int i = 0; i < count; i++)
		{
			float t = (float)i / sampleRate;
			float p = t / duration;
			float env = Mathf.Sin(p * Mathf.Pi) * (0.65f + 0.35f * Mathf.Sin(p * Mathf.Pi * 5.0f));
			float noise = rng.RandfRange(-1.0f, 1.0f);
			lp = Mathf.Lerp(lp, noise, 0.32f);
			float hp = noise - lp;
			float sample = Mathf.Clamp(hp * env * 0.42f, -1.0f, 1.0f);
			short s = (short)(sample * short.MaxValue);
			pcm[i * 2] = (byte)(s & 0xFF);
			pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
		}

		return new AudioStreamWav
		{
			Format = AudioStreamWav.FormatEnum.Format16Bits,
			MixRate = sampleRate,
			Stereo = false,
			Data = pcm
		};
	}
}
