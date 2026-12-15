using Godot;
using System;
using System.Collections.Generic;

// Diegetic 3D canvas satchel carried by the player.
// Pressing Tab swings the bag up in front of the camera in real time (no pause), opens the flap,
// and frees the mouse cursor so you can click directly on physical 3D slots to stow, draw, or swap items.
public partial class PlayerSatchel : Node3D
{
	// Collision layer 4 (bit value 8) is dedicated to satchel slot hitboxes so they never
	// block walls, player movement, or the normal world GrabRay.
	public const uint SlotCollisionLayerMask = 8;

	private sealed class StowedItemRecord
	{
		public RigidBody3D Body;
		public Node OriginalParent;
		public Vector3 OriginalScale;
		public uint OriginalCollisionLayer;
		public uint OriginalCollisionMask;
		public bool OriginalFreeze;
		public bool IsMetalProp;
	}

	[ExportGroup("Satchel Animation")]
	[Export] public Vector3 ClosedLocalPos = new(0.0f, -0.78f, -0.34f);
	[Export] public Vector3 OpenLocalPos = new(0.0f, -0.20f, -0.56f);
	[Export] public Vector3 ClosedLocalRotDeg = new(12.0f, 0.0f, 0.0f);
	[Export] public Vector3 OpenLocalRotDeg = new(46.0f, 0.0f, 0.0f);
	[Export] public float OpenLerpSpeed = 10.5f;
	[Export] public float FlapOpenAngleDeg = -118.0f;

	[ExportGroup("Acoustics")]
	[Export] public float OpenNoiseLoudness = 0.24f;
	[Export] public float OpenNoiseRange = 7.0f;
	[Export] public float ItemTransferLoudness = 0.28f;
	[Export] public float ItemTransferRange = 8.0f;

	public bool IsOpen { get; private set; }
	public int StoredItemCount { get; private set; }
	public int StoredMetalCount { get; private set; }
	public int SlotCount => _slotAreas.Count;

	private Player3d _player;
	private Camera3D _camera;
	private Node3D _flapPivot;
	private readonly List<Area3D> _slotAreas = new();
	private readonly List<Marker3D> _slotAnchors = new();
	private readonly List<MeshInstance3D> _slotPads = new();
	private readonly List<StandardMaterial3D> _slotPadMaterials = new();
	private readonly List<StowedItemRecord> _slots = new();
	private Area3D _chestPocketArea;
	private StandardMaterial3D _chestPocketMat;

	private float _openAmount;
	private int _hoveredSlot = -1;
	private bool _hoveringChestPocket;
	private float _rattleCooldown;
	private AudioStream _rattleSound;

	private static readonly Color PadIdleColor = new(0.16f, 0.14f, 0.11f);
	private static readonly Color PadHoverColor = new(0.36f, 0.31f, 0.22f);
	private static readonly Color PadOccupiedHoverColor = new(0.46f, 0.37f, 0.24f);

	public override void _Ready()
	{
		_camera = GetParentOrNull<Camera3D>();
		_player = _camera?.GetParentOrNull<Node3D>()?.GetParentOrNull<Player3d>();
		_flapPivot = GetNodeOrNull<Node3D>("BagVisual/FlapPivot");

		if (ResourceLoader.Exists("res://Assets/SoundAssets/TinCanFalling.ogg"))
		{
			_rattleSound = ResourceLoader.Load<AudioStream>("res://Assets/SoundAssets/TinCanFalling.ogg");
		}

		// Discover all Slot1..SlotN compartments under Slots
		Node slotsRoot = GetNodeOrNull<Node>("Slots");
		if (slotsRoot != null)
		{
			int childCount = slotsRoot.GetChildCount();
			for (int i = 0; i < childCount; i++)
			{
				if (slotsRoot.GetChild(i) is Area3D area)
				{
					area.CollisionLayer = SlotCollisionLayerMask;
					area.CollisionMask = 0;
					_slotAreas.Add(area);
					_slotAnchors.Add(area.GetNodeOrNull<Marker3D>("Anchor"));

					MeshInstance3D pad = area.GetNodeOrNull<MeshInstance3D>("Pad");
					_slotPads.Add(pad);
					StandardMaterial3D mat = new StandardMaterial3D
					{
						AlbedoColor = PadIdleColor,
						Roughness = 0.92f
					};
					if (pad != null)
						pad.MaterialOverride = mat;
					_slotPadMaterials.Add(mat);
					_slots.Add(null);
				}
			}
		}

		_chestPocketArea = GetNodeOrNull<Area3D>("ChestPocketSlot");
		if (_chestPocketArea != null)
		{
			_chestPocketArea.CollisionLayer = SlotCollisionLayerMask;
			_chestPocketArea.CollisionMask = 0;
			MeshInstance3D chestPad = _chestPocketArea.GetNodeOrNull<MeshInstance3D>("Pad");
			_chestPocketMat = new StandardMaterial3D
			{
				AlbedoColor = PadIdleColor,
				Roughness = 0.85f
			};
			if (chestPad != null)
				chestPad.MaterialOverride = _chestPocketMat;
		}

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
		_hoveredSlot = -1;

		if (IsOpen)
		{
			Visible = true;
			Input.MouseMode = Input.MouseModeEnum.Visible;
			EmitSatchelNoise(OpenNoiseLoudness, OpenNoiseRange, 0.72f, 0.88f, -9.0f);
		}
		else
		{
			if (!GetTree().Paused)
				Input.MouseMode = Input.MouseModeEnum.Captured;
			EmitSatchelNoise(OpenNoiseLoudness * 0.85f, OpenNoiseRange * 0.85f, 0.65f, 0.78f, -10.5f);
		}
	}

	public override void _Process(double delta)
	{
		float dt = (float)delta;
		if (_rattleCooldown > 0.0f)
			_rattleCooldown = Mathf.Max(0.0f, _rattleCooldown - dt);

		float targetOpen = IsOpen ? 1.0f : 0.0f;
		_openAmount = Mathf.Lerp(_openAmount, targetOpen, Mathf.Clamp(OpenLerpSpeed * dt, 0.0f, 1.0f));

		if (!IsOpen && _openAmount < 0.01f)
		{
			_openAmount = 0.0f;
			Visible = false;
			return;
		}

		// Smoothly swing the bag up into view and hinge the canvas flap open
		Position = ClosedLocalPos.Lerp(OpenLocalPos, _openAmount);
		RotationDegrees = ClosedLocalRotDeg.Lerp(OpenLocalRotDeg, _openAmount);

		if (_flapPivot != null)
		{
			Vector3 flapRot = _flapPivot.RotationDegrees;
			flapRot.X = Mathf.Lerp(0.0f, FlapOpenAngleDeg, _openAmount);
			_flapPivot.RotationDegrees = flapRot;
		}

		UpdateSlotHover(dt);
	}

	public override void _UnhandledInput(InputEvent @event)
	{
		if (!IsOpen || GetTree().Paused)
			return;

		if (@event is InputEventMouseButton click && click.Pressed && click.ButtonIndex == MouseButton.Left)
		{
			Area3D hitArea = RaycastAreaUnderMouse();
			if (hitArea != null && hitArea == _chestPocketArea)
			{
				InteractWithChestPocket();
				GetViewport().SetInputAsHandled();
				return;
			}

			int slotIdx = hitArea != null ? _slotAreas.IndexOf(hitArea) : -1;
			if (slotIdx >= 0)
			{
				InteractWithSlot(slotIdx);
				GetViewport().SetInputAsHandled();
			}
		}
		else if (@event.IsActionPressed("interact"))
		{
			if (_hoveringChestPocket)
			{
				InteractWithChestPocket();
				GetViewport().SetInputAsHandled();
				return;
			}

			int slotIdx = _hoveredSlot >= 0 ? _hoveredSlot : FindFirstEmptySlot();
			if (slotIdx >= 0)
			{
				InteractWithSlot(slotIdx);
				GetViewport().SetInputAsHandled();
			}
		}
	}

	// Called by Player3d when sprinting or landing hard while carrying multiple metal props
	public void NotifyHeavyMovement(Vector3 worldPos, float intensity)
	{
		if (StoredMetalCount < 2 || _rattleCooldown > 0.0f || AcousticSystem.Instance == null)
			return;

		_rattleCooldown = 1.15f;
		float loudness = Mathf.Clamp(0.26f + StoredMetalCount * 0.08f * intensity, 0.25f, 0.65f);
		AcousticSystem.Instance.EmitSound(
			worldPos,
			loudness,
			Mathf.Lerp(8.5f, 13.5f, Mathf.Clamp(intensity, 0.0f, 1.0f)),
			AcousticSoundType.PropImpact,
			_player,
			_rattleSound,
			1.28f,
			1.52f,
			-13.5f
		);
	}

	private void UpdateSlotHover(float dt)
	{
		Area3D hitArea = IsOpen ? RaycastAreaUnderMouse() : null;
		_hoveringChestPocket = hitArea != null && hitArea == _chestPocketArea;
		_hoveredSlot = (hitArea != null && !_hoveringChestPocket) ? _slotAreas.IndexOf(hitArea) : -1;

		for (int i = 0; i < _slotPadMaterials.Count; i++)
		{
			bool hovered = i == _hoveredSlot;
			bool occupied = _slots[i] != null;

			Color targetColor = !hovered
				? PadIdleColor
				: (occupied ? PadOccupiedHoverColor : PadHoverColor);
			_slotPadMaterials[i].AlbedoColor = _slotPadMaterials[i].AlbedoColor.Lerp(targetColor, Mathf.Clamp(dt * 16.0f, 0.0f, 1.0f));

			// Gently lift a hovered stowed item a couple centimeters so selection feels physical without UI text
			if (occupied && IsInstanceValid(_slots[i].Body) && _slotAnchors[i] != null)
			{
				Vector3 targetLocal = hovered ? new Vector3(0.0f, 0.025f, 0.0f) : Vector3.Zero;
				_slots[i].Body.Position = _slots[i].Body.Position.Lerp(targetLocal, Mathf.Clamp(dt * 14.0f, 0.0f, 1.0f));
			}
		}

		if (_chestPocketMat != null)
		{
			bool hasChestItem = _player != null && _player.HasChestItem;
			Color baseColor = hasChestItem ? new Color(0.28f, 0.24f, 0.16f) : PadIdleColor;
			Color targetColor = _hoveringChestPocket
				? (hasChestItem ? PadOccupiedHoverColor : PadHoverColor)
				: baseColor;
			_chestPocketMat.AlbedoColor = _chestPocketMat.AlbedoColor.Lerp(targetColor, Mathf.Clamp(dt * 16.0f, 0.0f, 1.0f));
		}
	}

	public T FindStoredItem<T>() where T : RigidBody3D
	{
		for (int i = 0; i < _slots.Count; i++)
		{
			if (_slots[i] != null && IsInstanceValid(_slots[i].Body) && _slots[i].Body is T match)
				return match;
		}
		return null;
	}

	public bool TryGetChestPocketAnchorWorld(out Vector3 worldPos, out Basis worldBasis)
	{
		if (_chestPocketArea != null && IsInstanceValid(_chestPocketArea))
		{
			Transform3D xform = _chestPocketArea.GlobalTransform;
			worldPos = xform.Origin + xform.Basis.Y * 0.03f;
			worldBasis = xform.Basis;
			return true;
		}
		worldPos = GlobalPosition;
		worldBasis = Basis.Identity;
		return false;
	}

	private void InteractWithChestPocket()
	{
		if (_player == null)
			return;

		bool hadEmptyHand = _player.HeldBody == null;
		if (_player.InteractWithChestPocketQuick())
		{
			EmitSatchelNoise(ItemTransferLoudness * 0.7f, ItemTransferRange * 0.75f, 0.85f, 1.0f, -12.5f);
			if (hadEmptyHand)
				SetOpen(false);
		}
	}

	private Area3D RaycastAreaUnderMouse()
	{
		if (_camera == null || !IsOpen)
			return null;

		var spaceState = GetWorld3D()?.DirectSpaceState;
		if (spaceState == null)
			return null;

		Vector2 mousePos = GetViewport().GetMousePosition();
		Vector3 rayOrigin = _camera.ProjectRayOrigin(mousePos);
		Vector3 rayDir = _camera.ProjectRayNormal(mousePos);

		var query = PhysicsRayQueryParameters3D.Create(rayOrigin, rayOrigin + rayDir * 2.0f, SlotCollisionLayerMask);
		query.CollideWithAreas = true;
		query.CollideWithBodies = false;

		var result = spaceState.IntersectRay(query);
		if (result.Count == 0 || !result.TryGetValue("collider", out Variant colliderVar))
			return null;

		return colliderVar.AsGodotObject() as Area3D;
	}

	private void InteractWithSlot(int slotIndex)
	{
		if (_player == null || slotIndex < 0 || slotIndex >= _slots.Count)
			return;

		StowedItemRecord existing = _slots[slotIndex];
		RigidBody3D held = _player.HeldBody;

		// Case 1: Empty slot + holding an item -> stow it in the satchel
		if (existing == null && held != null)
		{
			RigidBody3D detached = _player.DetachHeldBodyForStow();
			if (detached != null)
			{
				StowBodyInSlot(detached, slotIndex);
				EmitTransferNoise(detached);
			}
			return;
		}

		// Case 2: Occupied slot + empty hand -> draw it straight into the player's hand and close the bag
		if (existing != null && held == null)
		{
			RigidBody3D drawn = RemoveBodyFromSlot(slotIndex);
			if (drawn != null)
			{
				_player.GrabBodyDirect(drawn);
				EmitTransferNoise(drawn);
				SetOpen(false);
			}
			return;
		}

		// Case 3: Occupied slot + holding an item -> swap them in one click
		if (existing != null && held != null)
		{
			RigidBody3D toStow = _player.DetachHeldBodyForStow();
			RigidBody3D drawn = RemoveBodyFromSlot(slotIndex);
			if (toStow != null)
			{
				StowBodyInSlot(toStow, slotIndex);
			}
			if (drawn != null)
			{
				_player.GrabBodyDirect(drawn);
				EmitTransferNoise(drawn);
			}
		}
	}

	private void StowBodyInSlot(RigidBody3D body, int slotIndex)
	{
		Marker3D anchor = _slotAnchors[slotIndex];
		if (anchor == null)
			return;

		var record = new StowedItemRecord
		{
			Body = body,
			OriginalParent = body.GetParent(),
			OriginalScale = body.Scale,
			OriginalCollisionLayer = body.CollisionLayer,
			OriginalCollisionMask = body.CollisionMask,
			OriginalFreeze = body.Freeze,
			IsMetalProp = body.Name.ToString().Contains("TinCan", StringComparison.OrdinalIgnoreCase)
		};

		// Freeze physics and disable collisions while stowed so the prop sits calmly inside the bag
		body.LinearVelocity = Vector3.Zero;
		body.AngularVelocity = Vector3.Zero;
		body.Freeze = true;
		body.CollisionLayer = 0;
		body.CollisionMask = 0;

		body.GetParent()?.RemoveChild(body);
		anchor.AddChild(body);

		body.Position = Vector3.Zero;
		// Seat flashlights and oil lanterns upright; tilt other small props naturally
		if (body is Flashlight)
		{
			body.RotationDegrees = new Vector3(72.0f, 0.0f, 0.0f);
			body.Scale = record.OriginalScale * 0.72f;
		}
		else if (body is OilLantern)
		{
			body.RotationDegrees = Vector3.Zero;
			body.Scale = record.OriginalScale * 0.62f;
		}
		else
		{
			body.RotationDegrees = new Vector3(12.0f, slotIndex * 35.0f, 0.0f);
			body.Scale = record.OriginalScale * 0.78f;
		}

		_slots[slotIndex] = record;
		RecountStoredItems();
	}

	private RigidBody3D RemoveBodyFromSlot(int slotIndex)
	{
		StowedItemRecord record = _slots[slotIndex];
		if (record == null || !IsInstanceValid(record.Body))
		{
			_slots[slotIndex] = null;
			RecountStoredItems();
			return null;
		}

		RigidBody3D body = record.Body;
		_slots[slotIndex] = null;
		RecountStoredItems();

		Node restoreParent = IsInstanceValid(record.OriginalParent)
			? record.OriginalParent
			: GetTree().CurrentScene;

		Vector3 spawnWorldPos = _camera != null
			? _camera.GlobalPosition + (-_camera.GlobalTransform.Basis.Z * 0.55f) + new Vector3(0.0f, -0.10f, 0.0f)
			: GlobalPosition;

		body.GetParent()?.RemoveChild(body);
		restoreParent?.AddChild(body);

		// Restore original scale, physics state, and collision masks cleanly before handing to Player3d
		body.Scale = record.OriginalScale;
		body.CollisionLayer = record.OriginalCollisionLayer;
		body.CollisionMask = record.OriginalCollisionMask;
		body.Freeze = record.OriginalFreeze;

		Transform3D worldXform = new Transform3D(_camera != null ? _camera.GlobalTransform.Basis : Basis.Identity, spawnWorldPos);
		body.GlobalTransform = worldXform;
		PhysicsServer3D.BodySetState(body.GetRid(), PhysicsServer3D.BodyState.Transform, worldXform);
		PhysicsServer3D.BodySetState(body.GetRid(), PhysicsServer3D.BodyState.LinearVelocity, _player != null ? _player.LinearVelocity : Vector3.Zero);
		PhysicsServer3D.BodySetState(body.GetRid(), PhysicsServer3D.BodyState.AngularVelocity, Vector3.Zero);

		return body;
	}

	private int FindFirstEmptySlot()
	{
		for (int i = 0; i < _slots.Count; i++)
		{
			if (_slots[i] == null)
				return i;
		}
		return -1;
	}

	private void RecountStoredItems()
	{
		int total = 0;
		int metal = 0;
		for (int i = 0; i < _slots.Count; i++)
		{
			if (_slots[i] != null && IsInstanceValid(_slots[i].Body))
			{
				total++;
				if (_slots[i].IsMetalProp)
					metal++;
			}
		}
		StoredItemCount = total;
		StoredMetalCount = metal;
	}

	private void EmitTransferNoise(RigidBody3D body)
	{
		bool isCan = body.Name.ToString().Contains("TinCan", StringComparison.OrdinalIgnoreCase);
		EmitSatchelNoise(
			isCan ? ItemTransferLoudness : ItemTransferLoudness * 0.7f,
			isCan ? ItemTransferRange : ItemTransferRange * 0.75f,
			isCan ? 1.25f : 0.78f,
			isCan ? 1.45f : 0.92f,
			isCan ? -11.5f : -13.0f,
			isCan ? _rattleSound : null
		);
	}

	private void EmitSatchelNoise(float loudness, float range, float pitchMin, float pitchMax, float dbOffset, AudioStream customStream = null)
	{
		if (AcousticSystem.Instance == null || _player == null)
			return;

		AudioStream stream = customStream ?? _player.FootstepSound;
		AcousticSystem.Instance.EmitSound(
			_player.GlobalPosition,
			loudness,
			range,
			AcousticSoundType.ItemUse,
			_player,
			stream,
			pitchMin,
			pitchMax,
			dbOffset
		);
	}
}
