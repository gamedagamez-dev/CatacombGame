using Godot;
using System;
using System.Collections.Generic;

// Drop-down developer console toggled with '~' (backtick/tilde).
// Supports spawning NPCs (faction + archetype, with "null" spawning a NoiseInvestigator
// instead of a SurvivalInvestigator) and spawning any world item in front of the player.
public partial class DebugConsole : CanvasLayer
{
	private const string NoiseInvestigatorScenePath = "res://Scenes/Entity/NPC/noise_investigator.tscn";
	private const string SurvivalInvestigatorScenePath = "res://Scenes/Entity/NPC/survival_investigator.tscn";

	private static readonly Dictionary<string, string> ItemScenePaths = new(StringComparer.OrdinalIgnoreCase)
	{
		["bandage"] = "res://Scenes/Entity/Items/bandage.tscn",
		["battery"] = "res://Scenes/Entity/Items/battery.tscn",
		["chalk"] = "res://Scenes/Entity/Items/chalk.tscn",
		["compass"] = "res://Scenes/Entity/Items/compass.tscn",
		["flashlight"] = "res://Scenes/Entity/Items/flashlight.tscn",
		["food_ration"] = "res://Scenes/Entity/Items/food_ration.tscn",
		["food"] = "res://Scenes/Entity/Items/food_ration.tscn",
		["ration"] = "res://Scenes/Entity/Items/food_ration.tscn",
		["knife"] = "res://Scenes/Entity/Items/knife.tscn",
		["oil_canister"] = "res://Scenes/Entity/Items/oil_canister.tscn",
		["oil"] = "res://Scenes/Entity/Items/oil_canister.tscn",
		["canister"] = "res://Scenes/Entity/Items/oil_canister.tscn",
		["oil_lantern"] = "res://Scenes/Entity/Items/oil_lantern.tscn",
		["lantern"] = "res://Scenes/Entity/Items/oil_lantern.tscn",
		["spray_paint"] = "res://Scenes/Entity/Items/spray_paint.tscn",
		["spraypaint"] = "res://Scenes/Entity/Items/spray_paint.tscn",
		["spray"] = "res://Scenes/Entity/Items/spray_paint.tscn",
		["tin_can"] = "res://Scenes/Entity/Items/tin_can.tscn",
		["tincan"] = "res://Scenes/Entity/Items/tin_can.tscn",
		["can"] = "res://Scenes/Entity/Items/tin_can.tscn",
		["water_bottle"] = "res://Scenes/Entity/Items/water_bottle.tscn",
		["water"] = "res://Scenes/Entity/Items/water_bottle.tscn",
		["bottle"] = "res://Scenes/Entity/Items/water_bottle.tscn"
	};

	private static readonly string[] CanonicalItemNames =
	{
		"bandage",
		"battery",
		"chalk",
		"compass",
		"flashlight",
		"food_ration",
		"knife",
		"oil_canister",
		"oil_lantern",
		"spray_paint",
		"tin_can",
		"water_bottle"
	};

	private static readonly string[] CommandNames = { "spawnnpc", "spawnitem", "help", "clear" };
	private static readonly string[] FactionNames = { "null", "cultist", "cataphile", "police", "none" };
	private static readonly string[] ArchetypeNames = { "stalker", "scavenger", "timid", "hunter" };

	public bool IsOpen { get; private set; }

	private Player3d _player;
	private PanelContainer _panel;
	private RichTextLabel _outputLog;
	private LineEdit _inputLine;

	private readonly List<string> _history = new();
	private int _historyIndex = -1;
	private int _spawnCounter;

	public override void _Ready()
	{
		Layer = 100;
		ProcessMode = ProcessModeEnum.Always;
		_player = GetParentOrNull<Player3d>();

		BuildUi();
		Visible = false;
		IsOpen = false;

		AppendInfo("Console ready. Type [color=#c8e6ff]help[/color] for commands. Press [color=#c8e6ff]~[/color] or [color=#c8e6ff]Esc[/color] to close.");
	}

	public override void _Input(InputEvent @event)
	{
		if (@event is not InputEventKey key || !key.Pressed || key.Echo)
			return;

		// Toggle with tilde / backtick (~ / `)
		if (key.Keycode == Key.Quoteleft || key.Keycode == Key.Asciitilde || key.PhysicalKeycode == Key.Quoteleft)
		{
			if (!GetTree().Paused)
			{
				Toggle();
				GetViewport().SetInputAsHandled();
			}
			return;
		}

		if (!IsOpen)
			return;

		if (key.Keycode == Key.Escape)
		{
			SetOpen(false);
			GetViewport().SetInputAsHandled();
			return;
		}

		if (key.Keycode == Key.Up)
		{
			NavigateHistory(-1);
			GetViewport().SetInputAsHandled();
			return;
		}

		if (key.Keycode == Key.Down)
		{
			NavigateHistory(1);
			GetViewport().SetInputAsHandled();
			return;
		}

		if (key.Keycode == Key.Tab)
		{
			TryAutocomplete();
			GetViewport().SetInputAsHandled();
		}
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
		Visible = open;

		if (open)
		{
			Input.MouseMode = Input.MouseModeEnum.Visible;
			_inputLine.Clear();
			_historyIndex = _history.Count;
			_inputLine.CallDeferred(Control.MethodName.GrabFocus);
		}
		else
		{
			_inputLine.ReleaseFocus();
			bool keepMouseVisible = GetTree().Paused || (_player != null && _player.IsSatchelOpen);
			if (!keepMouseVisible)
			{
				Input.MouseMode = Input.MouseModeEnum.Captured;
			}
		}
	}

	private void BuildUi()
	{
		_panel = new PanelContainer
		{
			Name = "ConsolePanel",
			AnchorLeft = 0.0f,
			AnchorTop = 0.0f,
			AnchorRight = 1.0f,
			AnchorBottom = 0.42f,
			OffsetLeft = 12.0f,
			OffsetTop = 10.0f,
			OffsetRight = -12.0f,
			OffsetBottom = 0.0f
		};

		var panelStyle = new StyleBoxFlat
		{
			BorderColor = new Color(0.32f, 0.36f, 0.40f, 0.85f),
			BorderWidthLeft = 1,
			BorderWidthTop = 1,
			BorderWidthRight = 1,
			BorderWidthBottom = 2,
			CornerRadiusBottomLeft = 6,
			CornerRadiusBottomRight = 6,
			CornerRadiusTopLeft = 4,
			CornerRadiusTopRight = 4,
			ContentMarginLeft = 12,
			ContentMarginRight = 12,
			ContentMarginTop = 10,
			ContentMarginBottom = 10
		};
		_panel.AddThemeStyleboxOverride("panel", panelStyle);
		AddChild(_panel);

		var vbox = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
		vbox.AddThemeConstantOverride("separation", 8);
		_panel.AddChild(vbox);

		var header = new Label
		{
			Text = "DEV CONSOLE   [~ to toggle | Tab to autocomplete]",
			Modulate = new Color(0.70f, 0.76f, 0.82f, 0.9f)
		};
		header.AddThemeFontSizeOverride("font_size", 13);
		vbox.AddChild(header);

		_outputLog = new RichTextLabel
		{
			BbcodeEnabled = true,
			ScrollFollowing = true,
			SelectionEnabled = true,
			FitContent = false,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_outputLog.AddThemeFontSizeOverride("normal_font_size", 14);
		vbox.AddChild(_outputLog);

		var inputRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		inputRow.AddThemeConstantOverride("separation", 6);
		vbox.AddChild(inputRow);

		var promptLabel = new Label
		{
			Text = ">",
			Modulate = new Color(0.55f, 0.88f, 0.62f, 1.0f)
		};
		promptLabel.AddThemeFontSizeOverride("font_size", 15);
		inputRow.AddChild(promptLabel);

		_inputLine = new LineEdit
		{
			PlaceholderText = "spawnnpc <faction|null> <archetype>  |  spawnitem <item> [count]  |  help",
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			CaretBlink = true,
			ContextMenuEnabled = false
		};
		_inputLine.AddThemeFontSizeOverride("font_size", 14);
		_inputLine.TextSubmitted += OnCommandSubmitted;
		inputRow.AddChild(_inputLine);
	}

	private void OnCommandSubmitted(string rawText)
	{
		string trimmed = rawText.Trim();
		_inputLine.Clear();
		_inputLine.CallDeferred(Control.MethodName.GrabFocus);

		if (string.IsNullOrEmpty(trimmed))
			return;

		if (_history.Count == 0 || !string.Equals(_history[_history.Count - 1], trimmed, StringComparison.Ordinal))
		{
			_history.Add(trimmed);
		}
		_historyIndex = _history.Count;

		AppendLine($"[color=#9aa4b2]> {EscapeBbcode(trimmed)}[/color]");
		ExecuteCommand(trimmed);
	}

	private void ExecuteCommand(string input)
	{
		string[] parts = input.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
		if (parts.Length == 0)
			return;

		string cmd = parts[0].ToLowerInvariant();
		switch (cmd)
		{
			case "help":
			case "?":
				PrintHelp();
				break;

			case "clear":
			case "cls":
				_outputLog.Clear();
				break;

			case "spawnnpc":
				HandleSpawnNpc(parts);
				break;

			case "spawnitem":
				HandleSpawnItem(parts);
				break;

			default:
				AppendError($"Unknown command '{cmd}'. Type 'help' to see available commands.");
				break;
		}
	}

	private void PrintHelp()
	{
		AppendInfo("Available commands:");
		AppendInfo("  [color=#c8e6ff]spawnnpc <faction> <archetype>[/color]");
		AppendInfo("    Factions: [color=#ffe08a]null[/color] (spawns NoiseInvestigator / sound locator), [color=#ffe08a]cultist[/color], [color=#ffe08a]cataphile[/color], [color=#ffe08a]police[/color], [color=#ffe08a]none[/color]");
		AppendInfo("    Archetypes: [color=#ffe08a]stalker[/color], [color=#ffe08a]scavenger[/color], [color=#ffe08a]timid[/color], [color=#ffe08a]hunter[/color]");
		AppendInfo("  [color=#c8e6ff]spawnitem <item> [count][/color]");
		AppendInfo($"    Items: [color=#ffe08a]{string.Join(", ", CanonicalItemNames)}[/color]");
		AppendInfo("  [color=#c8e6ff]clear[/color] - Clear console output");
	}

	private void HandleSpawnNpc(string[] parts)
	{
		if (parts.Length < 3)
		{
			AppendWarn("Usage: spawnnpc <faction> <archetype>");
			AppendInfo("  Factions: null (NoiseInvestigator), cultist, cataphile, police, none");
			AppendInfo("  Archetypes: stalker, scavenger, timid, hunter");
			return;
		}

		string factionArg = parts[1].Trim().ToLowerInvariant();
		string archetypeArg = parts[2].Trim().ToLowerInvariant();

		bool spawnNoiseInvestigator = false;
		NpcFaction faction;
		switch (factionArg)
		{
			case "null":
				spawnNoiseInvestigator = true;
				faction = NpcFaction.None;
				break;
			case "none":
				faction = NpcFaction.None;
				break;
			case "cultist":
				faction = NpcFaction.Cultist;
				break;
			case "cataphile":
				faction = NpcFaction.Cataphile;
				break;
			case "police":
				faction = NpcFaction.Police;
				break;
			default:
				AppendError($"Invalid faction '{parts[1]}'. Valid factions: null, cultist, cataphile, police, none.");
				return;
		}

		if (!Enum.TryParse<NoiseInvestigator.NpcArchetype>(archetypeArg, ignoreCase: true, out var archetype))
		{
			AppendError($"Invalid archetype '{parts[2]}'. Valid archetypes: stalker, scavenger, timid, hunter.");
			return;
		}

		string scenePath = spawnNoiseInvestigator ? NoiseInvestigatorScenePath : SurvivalInvestigatorScenePath;
		PackedScene scene = GD.Load<PackedScene>(scenePath);
		if (scene == null)
		{
			AppendError($"Failed to load NPC scene at '{scenePath}'.");
			return;
		}

		Node worldRoot = GetTree()?.CurrentScene;
		if (worldRoot == null)
		{
			AppendError("No active world scene found.");
			return;
		}

		CatacombGenerator generator = FindCatacombGenerator(worldRoot);
		Vector3 spawnPos = ComputeNpcSpawnPosition(generator);

		Node3D npcNode = scene.Instantiate<Node3D>();
		_spawnCounter++;
		string typeLabel = spawnNoiseInvestigator ? "NoiseInvestigator" : "SurvivalInvestigator";
		npcNode.Name = $"Console_{typeLabel}_{faction}_{archetype}_{_spawnCounter}";

		if (npcNode is NoiseInvestigator investigator)
		{
			investigator.Faction = faction;
			investigator.EnemyType = archetype;
			if (!spawnNoiseInvestigator && faction != NpcFaction.None)
			{
				NpcSquad squad = NpcFactionCoordinator.CreateSquad(faction, spawnPos);
				investigator.SquadId = squad.SquadId;
			}
			investigator.Initialize(generator, spawnPos);
		}

		worldRoot.AddChild(npcNode);
		npcNode.GlobalPosition = spawnPos;

		if (_player != null && IsInstanceValid(_player))
		{
			Vector3 toPlayer = _player.GlobalPosition - spawnPos;
			toPlayer.Y = 0.0f;
			if (toPlayer.LengthSquared() > 0.01f)
			{
				Vector3 dir = toPlayer.Normalized();
				npcNode.Rotation = new Vector3(0.0f, Mathf.Atan2(-dir.X, -dir.Z), 0.0f);
			}
		}

		AppendSuccess($"Spawned {typeLabel} (faction={(spawnNoiseInvestigator ? "null" : faction.ToString())}, archetype={archetype}) at ({spawnPos.X:F1}, {spawnPos.Y:F2}, {spawnPos.Z:F1}).");
	}

	private void HandleSpawnItem(string[] parts)
	{
		if (parts.Length < 2)
		{
			AppendWarn("Usage: spawnitem <item> [count]");
			AppendInfo($"  Items: {string.Join(", ", CanonicalItemNames)}");
			return;
		}

		string itemKey = parts[1].Trim().ToLowerInvariant();
		if (!ItemScenePaths.TryGetValue(itemKey, out string scenePath))
		{
			AppendError($"Unknown item '{parts[1]}'. Available items: {string.Join(", ", CanonicalItemNames)}");
			return;
		}

		int count = 1;
		if (parts.Length >= 3)
		{
			if (!int.TryParse(parts[2], out count) || count < 1 || count > 20)
			{
				AppendError("Count must be an integer between 1 and 20.");
				return;
			}
		}

		PackedScene scene = GD.Load<PackedScene>(scenePath);
		if (scene == null)
		{
			AppendError($"Failed to load item scene at '{scenePath}'.");
			return;
		}

		Node worldRoot = GetTree()?.CurrentScene;
		if (worldRoot == null)
		{
			AppendError("No active world scene found.");
			return;
		}

		Vector3 basePos = ComputeItemSpawnPosition();
		for (int i = 0; i < count; i++)
		{
			Node3D itemNode = scene.Instantiate<Node3D>();
			_spawnCounter++;
			itemNode.Name = $"Console_{itemKey}_{_spawnCounter}";

			Vector3 offset = Vector3.Zero;
			if (count > 1)
			{
				float angle = (Mathf.Tau / count) * i;
				offset = new Vector3(Mathf.Cos(angle) * 0.22f, i * 0.08f, Mathf.Sin(angle) * 0.22f);
			}

			worldRoot.AddChild(itemNode);
			itemNode.GlobalPosition = basePos + offset;
		}

		AppendSuccess($"Spawned {count}x {itemKey} in front of player.");
	}

	private Vector3 ComputeNpcSpawnPosition(CatacombGenerator generator)
	{
		Vector3 fallback = _player != null && IsInstanceValid(_player)
			? _player.GlobalPosition + new Vector3(0.0f, 0.0f, -2.2f)
			: Vector3.Zero;

		Camera3D cam = GetViewport()?.GetCamera3D();
		if (cam == null)
			return fallback;

		Vector3 camPos = cam.GlobalPosition;
		Vector3 forward = -cam.GlobalTransform.Basis.Z;
		forward.Y = 0.0f;
		if (forward.LengthSquared() < 0.001f)
			forward = Vector3.Forward;
		else
			forward = forward.Normalized();

		const float desiredDist = 2.6f;
		Vector3 targetPos = camPos + forward * desiredDist;

		var spaceState = cam.GetWorld3D()?.DirectSpaceState;
		if (spaceState != null)
		{
			var exclude = new Godot.Collections.Array<Rid>();
			if (_player != null && IsInstanceValid(_player))
				exclude.Add(_player.GetRid());

			// Stop short of any wall so the NPC doesn't spawn embedded in stone
			var wallQuery = PhysicsRayQueryParameters3D.Create(camPos, targetPos, 1);
			wallQuery.CollideWithAreas = false;
			wallQuery.Exclude = exclude;
			var wallHit = spaceState.IntersectRay(wallQuery);
			if (wallHit.Count > 0)
			{
				Vector3 hitPos = (Vector3)wallHit["position"];
				float safeDist = Mathf.Max(0.85f, camPos.DistanceTo(hitPos) - 0.55f);
				targetPos = camPos + forward * safeDist;
			}

			// Probe downward from below crawlspace ceiling height so we always snap to the corridor floor, never the roof
			float floorBaseY = generator != null ? generator.GlobalPosition.Y : (_player != null ? _player.GlobalPosition.Y - 0.9f : 0.0f);
			Vector3 floorFrom = new Vector3(targetPos.X, floorBaseY + 0.45f, targetPos.Z);
			Vector3 floorTo = new Vector3(targetPos.X, floorBaseY - 1.5f, targetPos.Z);
			var floorQuery = PhysicsRayQueryParameters3D.Create(floorFrom, floorTo, 1);
			floorQuery.CollideWithAreas = false;
			floorQuery.HitFromInside = false;
			floorQuery.Exclude = exclude;
			var floorHit = spaceState.IntersectRay(floorQuery);
			if (floorHit.Count > 0)
			{
				Vector3 hitPos = (Vector3)floorHit["position"];
				Vector3 hitNormal = (Vector3)floorHit["normal"];
				if (hitNormal.Y >= 0.65f)
				{
					return new Vector3(targetPos.X, hitPos.Y + 0.04f, targetPos.Z);
				}
			}

			return new Vector3(targetPos.X, floorBaseY + 0.08f, targetPos.Z);
		}

		return targetPos;
	}

	private Vector3 ComputeItemSpawnPosition()
	{
		Camera3D cam = GetViewport()?.GetCamera3D();
		if (cam == null)
		{
			return _player != null && IsInstanceValid(_player)
				? _player.GlobalPosition + new Vector3(0.0f, 0.4f, -1.2f)
				: Vector3.Up;
		}

		Vector3 camPos = cam.GlobalPosition;
		Vector3 forward = -cam.GlobalTransform.Basis.Z.Normalized();
		const float desiredDist = 1.45f;
		Vector3 targetPos = camPos + forward * desiredDist;

		var spaceState = cam.GetWorld3D()?.DirectSpaceState;
		if (spaceState != null)
		{
			var exclude = new Godot.Collections.Array<Rid>();
			if (_player != null && IsInstanceValid(_player))
				exclude.Add(_player.GetRid());

			var wallQuery = PhysicsRayQueryParameters3D.Create(camPos, targetPos, 1);
			wallQuery.CollideWithAreas = false;
			wallQuery.Exclude = exclude;
			var hit = spaceState.IntersectRay(wallQuery);
			if (hit.Count > 0)
			{
				Vector3 hitPos = (Vector3)hit["position"];
				float safeDist = Mathf.Max(0.55f, camPos.DistanceTo(hitPos) - 0.32f);
				targetPos = camPos + forward * safeDist;
			}
		}

		return targetPos;
	}

	private static CatacombGenerator FindCatacombGenerator(Node node)
	{
		if (node is CatacombGenerator gen)
			return gen;

		int count = node.GetChildCount();
		for (int i = 0; i < count; i++)
		{
			CatacombGenerator found = FindCatacombGenerator(node.GetChild(i));
			if (found != null)
				return found;
		}
		return null;
	}

	private void NavigateHistory(int delta)
	{
		if (_history.Count == 0)
			return;

		_historyIndex = Mathf.Clamp(_historyIndex + delta, 0, _history.Count);
		if (_historyIndex >= _history.Count)
		{
			_inputLine.Text = string.Empty;
		}
		else
		{
			_inputLine.Text = _history[_historyIndex];
			_inputLine.CaretColumn = _inputLine.Text.Length;
		}
	}

	private void TryAutocomplete()
	{
		string text = _inputLine.Text;
		bool endsWithSpace = text.Length > 0 && char.IsWhiteSpace(text[text.Length - 1]);
		string[] parts = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

		string prefix = endsWithSpace ? string.Empty : (parts.Length > 0 ? parts[parts.Length - 1] : string.Empty);
		int tokenIndex = endsWithSpace ? parts.Length : Math.Max(0, parts.Length - 1);

		string[] candidates = null;
		if (tokenIndex == 0)
		{
			candidates = CommandNames;
		}
		else if (parts.Length > 0)
		{
			string cmd = parts[0].ToLowerInvariant();
			if (cmd == "spawnnpc")
			{
				candidates = tokenIndex == 1 ? FactionNames : (tokenIndex == 2 ? ArchetypeNames : null);
			}
			else if (cmd == "spawnitem" && tokenIndex == 1)
			{
				candidates = CanonicalItemNames;
			}
		}

		if (candidates == null)
			return;

		var matches = new List<string>();
		for (int i = 0; i < candidates.Length; i++)
		{
			if (candidates[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
				matches.Add(candidates[i]);
		}

		if (matches.Count == 0)
			return;

		if (matches.Count == 1)
		{
			string completed = matches[0];
			if (endsWithSpace)
			{
				_inputLine.Text = text + completed + " ";
			}
			else
			{
				parts[parts.Length - 1] = completed;
				_inputLine.Text = string.Join(" ", parts) + " ";
			}
			_inputLine.CaretColumn = _inputLine.Text.Length;
		}
		else
		{
			AppendInfo($"Matches: [color=#ffe08a]{string.Join(", ", matches)}[/color]");
		}
	}

	private void AppendInfo(string msg) => AppendLine($"[color=#d8dee9]{msg}[/color]");
	private void AppendSuccess(string msg) => AppendLine($"[color=#8ee69c]{EscapeBbcode(msg)}[/color]");
	private void AppendWarn(string msg) => AppendLine($"[color=#f2c97d]{EscapeBbcode(msg)}[/color]");
	private void AppendError(string msg) => AppendLine($"[color=#f27d7d]{EscapeBbcode(msg)}[/color]");

	private void AppendLine(string bbcode)
	{
		if (_outputLog == null)
			return;
		_outputLog.AppendText(bbcode + "\n");
	}

	private static string EscapeBbcode(string text)
	{
		return text.Replace("[", "[lb]");
	}
}
