using Godot;
using System;

// Lives on the player as a CanvasLayer with ProcessMode.Always so it keeps working while
// the rest of the scene tree is paused. Handles the pause menu, persistent video/audio/mouse
// settings, and the tiny center reticle dot when unpaused.
public partial class PauseMenu : CanvasLayer
{
	private const string SettingsPath = "user://settings.cfg";
	private const float BaseMouseSensitivity = 0.0022f;

	private static readonly Vector2I[] PresetResolutions =
	{
		new Vector2I(1280, 720),
		new Vector2I(1600, 900),
		new Vector2I(1920, 1080),
		new Vector2I(2560, 1440),
		new Vector2I(3840, 2160)
	};

	private Control _root;
	private Control _crosshair;
	private Control _crosshairDot;
	private OptionButton _windowModeOption;
	private OptionButton _resolutionOption;
	private HSlider _sensitivitySlider;
	private Label _sensitivityValueLabel;
	private HSlider _volumeSlider;
	private Label _volumeValueLabel;
	private Button _resumeButton;
	private Button _quitButton;

	private Player3d _player;
	// Guard flag so populating initial UI values doesn't immediately overwrite saved settings
	private bool _isInitializing = true;

	public bool IsPaused => GetTree().Paused;

	public override void _Ready()
	{
		ProcessMode = ProcessModeEnum.Always;

		_root = GetNode<Control>("Root");
		_crosshair = GetNode<Control>("Crosshair");
		_crosshairDot = GetNode<Control>("Crosshair/Dot");
		_windowModeOption = GetNode<OptionButton>("Root/CenterContainer/PanelContainer/MarginContainer/VBoxContainer/SettingsGrid/WindowModeOption");
		_resolutionOption = GetNode<OptionButton>("Root/CenterContainer/PanelContainer/MarginContainer/VBoxContainer/SettingsGrid/ResolutionOption");
		_sensitivitySlider = GetNode<HSlider>("Root/CenterContainer/PanelContainer/MarginContainer/VBoxContainer/SettingsGrid/SensitivityRow/SensitivitySlider");
		_sensitivityValueLabel = GetNode<Label>("Root/CenterContainer/PanelContainer/MarginContainer/VBoxContainer/SettingsGrid/SensitivityRow/SensitivityValue");
		_volumeSlider = GetNode<HSlider>("Root/CenterContainer/PanelContainer/MarginContainer/VBoxContainer/SettingsGrid/VolumeRow/VolumeSlider");
		_volumeValueLabel = GetNode<Label>("Root/CenterContainer/PanelContainer/MarginContainer/VBoxContainer/SettingsGrid/VolumeRow/VolumeValue");
		_resumeButton = GetNode<Button>("Root/CenterContainer/PanelContainer/MarginContainer/VBoxContainer/ButtonRow/ResumeButton");
		_quitButton = GetNode<Button>("Root/CenterContainer/PanelContainer/MarginContainer/VBoxContainer/ButtonRow/QuitButton");

		_player = GetParentOrNull<Player3d>();

		PopulateOptions();
		ConnectSignals();
		LoadAndApplySettings();

		_isInitializing = false;
		SetPaused(false);
	}

	public override void _Process(double delta)
	{
		if (_crosshair == null || _crosshairDot == null)
			return;

		// Hide the center dot while the satchel/console is open, resting on a bed, or paused
		bool hideCrosshair = _player != null && (_player.IsSatchelOpen || _player.IsResting || _player.IsConsoleOpen);
		_crosshair.Visible = !GetTree().Paused && !hideCrosshair;
		if (!_crosshair.Visible)
			return;

		// Keep the center dot barely noticeable until you're looking at something you can grab
		bool canGrab = _player != null && _player.CanGrabTarget;
		float targetAlpha = canGrab ? 0.85f : 0.32f;
		Color c = _crosshairDot.Modulate;
		c.A = Mathf.Lerp(c.A, targetAlpha, Mathf.Clamp((float)delta * 16.0f, 0.0f, 1.0f));
		_crosshairDot.Modulate = c;
	}

	public override void _UnhandledInput(InputEvent @event)
	{
		if (@event.IsActionPressed("ui_cancel"))
		{
			// Pressing Esc while resting gets you off the bed first instead of opening the pause menu
			if (!GetTree().Paused && _player != null && _player.IsResting)
			{
				_player.StopResting();
				GetViewport().SetInputAsHandled();
				return;
			}

			// Pressing Esc while the dev console is open closes it first instead of opening the pause menu
			if (!GetTree().Paused && _player != null && _player.IsConsoleOpen)
			{
				_player.CloseConsole();
				GetViewport().SetInputAsHandled();
				return;
			}

			// Pressing Esc while rummaging in the satchel closes the bag first instead of opening the pause menu
			if (!GetTree().Paused && _player != null && _player.IsSatchelOpen)
			{
				_player.CloseSatchel();
				GetViewport().SetInputAsHandled();
				return;
			}

			SetPaused(!GetTree().Paused);
			GetViewport().SetInputAsHandled();
		}
	}

	public void SetPaused(bool paused)
	{
		if (paused && _player != null && _player.IsSatchelOpen)
			_player.CloseSatchel();

		GetTree().Paused = paused;
		_root.Visible = paused;
		if (_crosshair != null)
			_crosshair.Visible = !paused;
		Input.MouseMode = paused ? Input.MouseModeEnum.Visible : Input.MouseModeEnum.Captured;
	}

	private void PopulateOptions()
	{
		_windowModeOption.Clear();
		_windowModeOption.AddItem("Windowed", 0);
		_windowModeOption.AddItem("Borderless Fullscreen", 1);
		_windowModeOption.AddItem("Exclusive Fullscreen", 2);

		_resolutionOption.Clear();
		for (int i = 0; i < PresetResolutions.Length; i++)
		{
			Vector2I res = PresetResolutions[i];
			_resolutionOption.AddItem($"{res.X} x {res.Y}", i);
		}
	}

	private void ConnectSignals()
	{
		_windowModeOption.ItemSelected += OnWindowModeSelected;
		_resolutionOption.ItemSelected += OnResolutionSelected;
		_sensitivitySlider.ValueChanged += OnSensitivityChanged;
		_volumeSlider.ValueChanged += OnVolumeChanged;
		_resumeButton.Pressed += OnResumePressed;
		_quitButton.Pressed += OnQuitPressed;
	}

	private void OnWindowModeSelected(long index)
	{
		ApplyWindowMode((int)index);
		if (!_isInitializing)
			SaveSettings();
	}

	private void OnResolutionSelected(long index)
	{
		ApplyResolution((int)index);
		if (!_isInitializing)
			SaveSettings();
	}

	private void OnSensitivityChanged(double value)
	{
		ApplySensitivity((float)value);
		if (!_isInitializing)
			SaveSettings();
	}

	private void OnVolumeChanged(double value)
	{
		ApplyMasterVolume((float)value);
		if (!_isInitializing)
			SaveSettings();
	}

	private void OnResumePressed()
	{
		SetPaused(false);
	}

	private void OnQuitPressed()
	{
		SaveSettings();
		GetTree().Quit();
	}

	private void ApplyWindowMode(int modeIndex)
	{
		switch (modeIndex)
		{
			case 1:
				// Borderless fullscreen always fills the native monitor, so lock the resolution picker
				DisplayServer.WindowSetMode(DisplayServer.WindowMode.Fullscreen);
				_resolutionOption.Disabled = true;
				break;
			case 2:
				DisplayServer.WindowSetMode(DisplayServer.WindowMode.ExclusiveFullscreen);
				_resolutionOption.Disabled = false;
				break;
			default:
				DisplayServer.WindowSetMode(DisplayServer.WindowMode.Windowed);
				DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.Borderless, false);
				_resolutionOption.Disabled = false;
				ApplyResolution(_resolutionOption.Selected);
				break;
		}
	}

	private void ApplyResolution(int resolutionIndex)
	{
		if (resolutionIndex < 0 || resolutionIndex >= PresetResolutions.Length)
			return;

		Vector2I targetSize = PresetResolutions[resolutionIndex];
		DisplayServer.WindowMode currentMode = DisplayServer.WindowGetMode();

		if (currentMode == DisplayServer.WindowMode.Windowed)
		{
			// Clamp to the current display and re-center so the title bar never gets pushed off-screen
			int screen = DisplayServer.WindowGetCurrentScreen();
			Vector2I screenPos = DisplayServer.ScreenGetPosition(screen);
			Vector2I screenSize = DisplayServer.ScreenGetSize(screen);

			Vector2I clampedSize = new Vector2I(
				Mathf.Min(targetSize.X, screenSize.X),
				Mathf.Min(targetSize.Y, screenSize.Y)
			);

			DisplayServer.WindowSetSize(clampedSize);
			Vector2I centeredPos = screenPos + (screenSize - clampedSize) / 2;
			DisplayServer.WindowSetPosition(centeredPos);
		}
		else if (currentMode == DisplayServer.WindowMode.ExclusiveFullscreen)
		{
			DisplayServer.WindowSetSize(targetSize);
		}
	}

	private void ApplySensitivity(float multiplier)
	{
		_sensitivityValueLabel.Text = $"{multiplier:F2}x";
		if (_player != null)
		{
			_player.MouseSensitivity = BaseMouseSensitivity * multiplier;
		}
	}

	private void ApplyMasterVolume(float percent)
	{
		_volumeValueLabel.Text = $"{Mathf.RoundToInt(percent)}%";
		int masterIdx = AudioServer.GetBusIndex("Master");
		if (masterIdx == -1)
			return;

		// LinearToDb(0) returns -inf, so mute the bus cleanly at the bottom of the slider
		float linear = Mathf.Clamp(percent / 100.0f, 0.0f, 1.0f);
		AudioServer.SetBusMute(masterIdx, linear <= 0.001f);
		if (linear > 0.001f)
		{
			AudioServer.SetBusVolumeDb(masterIdx, Mathf.LinearToDb(linear));
		}
	}

	private void LoadAndApplySettings()
	{
		var config = new ConfigFile();
		Error err = config.Load(SettingsPath);

		int windowModeIndex = 0;
		int resolutionIndex = FindClosestResolutionIndex(DisplayServer.WindowGetSize());
		float sensitivityMultiplier = 1.0f;
		float masterVolumePercent = 100.0f;

		if (err == Error.Ok)
		{
			windowModeIndex = Mathf.Clamp((int)config.GetValue("video", "window_mode", windowModeIndex), 0, 2);
			resolutionIndex = Mathf.Clamp((int)config.GetValue("video", "resolution_index", resolutionIndex), 0, PresetResolutions.Length - 1);
			sensitivityMultiplier = Mathf.Clamp((float)config.GetValue("controls", "sensitivity", sensitivityMultiplier), 0.2f, 3.0f);
			masterVolumePercent = Mathf.Clamp((float)config.GetValue("audio", "master_volume", masterVolumePercent), 0.0f, 100.0f);
		}

		_resolutionOption.Selected = resolutionIndex;
		_windowModeOption.Selected = windowModeIndex;
		_sensitivitySlider.Value = sensitivityMultiplier;
		_volumeSlider.Value = masterVolumePercent;

		// Only resize/switch window mode if a saved config exists, so first-time editor launches stay put
		if (err == Error.Ok)
		{
			ApplyWindowMode(windowModeIndex);
			if (windowModeIndex != 1)
				ApplyResolution(resolutionIndex);
		}
		else
		{
			_resolutionOption.Disabled = DisplayServer.WindowGetMode() == DisplayServer.WindowMode.Fullscreen;
		}

		ApplySensitivity(sensitivityMultiplier);
		ApplyMasterVolume(masterVolumePercent);
	}

	private void SaveSettings()
	{
		var config = new ConfigFile();
		config.SetValue("video", "window_mode", _windowModeOption.Selected);
		config.SetValue("video", "resolution_index", _resolutionOption.Selected);
		config.SetValue("controls", "sensitivity", (float)_sensitivitySlider.Value);
		config.SetValue("audio", "master_volume", (float)_volumeSlider.Value);
		config.Save(SettingsPath);
	}

	private static int FindClosestResolutionIndex(Vector2I currentSize)
	{
		int bestIdx = 0;
		int bestDist = int.MaxValue;
		for (int i = 0; i < PresetResolutions.Length; i++)
		{
			int dist = Mathf.Abs(PresetResolutions[i].X - currentSize.X) + Mathf.Abs(PresetResolutions[i].Y - currentSize.Y);
			if (dist < bestDist)
			{
				bestDist = dist;
				bestIdx = i;
			}
		}
		return bestIdx;
	}
}
