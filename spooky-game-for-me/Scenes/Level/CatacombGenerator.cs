using Godot;
using System;
using System.Collections.Generic;

// Seeded procedural catacomb builder. Carves a connected grid of corridors, dead ends, loops,
// and a guaranteed 2x2 landmark chamber, then drops the player and starter props into SpawnCell.
public partial class CatacombGenerator : Node3D
{
	// Bitmask tracking which sides of a grid cell have an open doorway
	[Flags]
	private enum DirMask
	{
		None = 0,
		North = 1 << 0, // -Z
		East = 1 << 1,  // +X
		South = 1 << 2, // +Z
		West = 1 << 3   // -X
	}

	private readonly struct PieceEntry
	{
		public readonly PackedScene Scene;
		public readonly DirMask BaseMask;

		public PieceEntry(PackedScene scene, DirMask baseMask)
		{
			Scene = scene;
			BaseMask = baseMask;
		}
	}

	// Tracks where one of the 2x2 landmark's doors connects into the surrounding 1x1 tunnel grid
	private readonly struct LandmarkEntrance
	{
		public readonly Vector2I InsideCell;
		public readonly Vector2I OutsideCell;
		public readonly DirMask DirFromInside;
		public readonly DirMask DirFromOutside;

		public LandmarkEntrance(Vector2I insideCell, Vector2I outsideCell, DirMask dirFromInside, DirMask dirFromOutside)
		{
			InsideCell = insideCell;
			OutsideCell = outsideCell;
			DirFromInside = dirFromInside;
			DirFromOutside = dirFromOutside;
		}
	}

	private sealed class PlacedLandmark
	{
		public readonly Vector2I Origin;
		public readonly int RotSteps;
		public readonly bool IsSurvivalRoom;
		public Node3D Pivot;

		public PlacedLandmark(Vector2I origin, int rotSteps, bool isSurvivalRoom)
		{
			Origin = origin;
			RotSteps = rotSteps;
			IsSurvivalRoom = isSurvivalRoom;
		}
	}

	private sealed class PendingPropPlacement
	{
		public readonly Node3D Item;
		public readonly Vector3 AnchorLocalPos;
		public readonly Vector3 DesiredLocalPos;
		public readonly float HalfHeight;
		public readonly float WallClearanceRadius;
		public readonly bool SnapToFloorAndClearWalls;

		public PendingPropPlacement(
			Node3D item,
			Vector3 anchorLocalPos,
			Vector3 desiredLocalPos,
			float halfHeight,
			float wallClearanceRadius,
			bool snapToFloorAndClearWalls)
		{
			Item = item;
			AnchorLocalPos = anchorLocalPos;
			DesiredLocalPos = desiredLocalPos;
			HalfHeight = halfHeight;
			WallClearanceRadius = wallClearanceRadius;
			SnapToFloorAndClearWalls = snapToFloorAndClearWalls;
		}
	}

	private static readonly (Vector2I Offset, DirMask Dir, DirMask Opposite)[] Directions =
	{
		(new Vector2I(0, -1), DirMask.North, DirMask.South),
		(new Vector2I(1, 0),  DirMask.East,  DirMask.West),
		(new Vector2I(0, 1),  DirMask.South, DirMask.North),
		(new Vector2I(-1, 0), DirMask.West,  DirMask.East)
	};

	[ExportGroup("Seed & Layout")]
	[Export] public int Seed = 1337;
	[Export] public bool UseRandomSeed = false;
	[Export] public int GridWidth = 11;
	[Export] public int GridHeight = 11;
	[Export] public int TargetCellCount = 48;
	[Export] public float TileSize = 3.25f;
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float LoopChance = 0.22f;
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float RoomVariantChance = 0.35f;
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float BlockedAlcoveChance = 0.25f;
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float CrawlspaceChance = 0.18f;
	[Export] public bool EnableOcclusionCulling = true;

	[ExportGroup("Performance & Chunks")]
	[Export] public bool EnableSpatialChunks = true;
	[Export] public int ChunkSizeInTiles = 4;               // 4x4 tiles (~13m x 13m) per chunk
	[Export] public int ChunkLoadDistance = 3;              // Chebyshev chunk radius around player (7x7 chunks)
	[Export] public float ChunkPropRefreshInterval = 0.45f; // Periodic CCD/visibility refresh for loose world props

	[ExportGroup("Landmarks")]
	[Export] public bool SpawnBigLandmarkRoom = true;
	[Export] public PackedScene BigLandmarkRoomPiece;
	[Export] public bool SpawnSurvivalLandmarkRoom = true;
	[Export] public PackedScene BigLandmarkSurvivalRoomPiece;
	[Export] public int ExtraLandmarkTileIntervalMin = 80;
	[Export] public int ExtraLandmarkTileIntervalMax = 120;
	[Export] public bool SpawnLandmarkNpc = true;
	[Export] public bool UseSurvivalNpc = true;
	[Export] public PackedScene LandmarkNpcScene;
	[Export] public PackedScene SurvivalNpcScene;

	[ExportGroup("Player Placement")]
	[Export] public NodePath PlayerPath;
	[Export] public float PlayerSpawnHeight = 1.05f;
	[Export] public bool SpawnStarterFlashlight = true;
	[Export] public PackedScene FlashlightScene;
	[Export] public bool SpawnStarterBattery = true;
	[Export] public bool SpawnStarterChalk = true;
	[Export] public bool SpawnStarterTinCans = true;
	[Export] public PackedScene TinCanScene;
	[Export] public bool SpawnStarterConsumables = true;

	[ExportGroup("World Props")]
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float WorldTinCanChance = 0.24f;
	[Export] public int MaxTinCansPerTile = 2;
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float WorldConsumableChance = 0.008f;
	[Export] public PackedScene FoodConsumableScene;
	[Export] public PackedScene WaterConsumableScene;
	[Export] public PackedScene BandageScene;
	[Export] public PackedScene OilLanternScene;
	[Export] public PackedScene BatteryScene;
	[Export] public PackedScene OilCanisterScene;
	[Export] public PackedScene KnifeScene;
	[Export] public PackedScene ChalkScene;
	[Export] public PackedScene SprayPaintScene;
	[Export] public PackedScene CompassScene;
	[Export(PropertyHint.Range, "0.0,1.0,0.005")] public float DeadendBatteryChance = 0.085f;
	[Export(PropertyHint.Range, "0.0,1.0,0.005")] public float DeadendOilCanisterChance = 0.02f;
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float LandmarkBatteryChance = 0.70f;
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float LandmarkOilCanisterChance = 0.25f;
	[Export(PropertyHint.Range, "0.0,1.0,0.001")] public float DeadendKnifeChance = 0.004f;
	[Export(PropertyHint.Range, "0.0,1.0,0.005")] public float LandmarkKnifeChance = 0.015f;
	[Export(PropertyHint.Range, "0.0,1.0,0.005")] public float WorldChalkChance = 0.045f;
	[Export(PropertyHint.Range, "0.0,1.0,0.005")] public float WorldSprayPaintChance = 0.022f;
	[Export(PropertyHint.Range, "0.0,1.0,0.05")] public float LandmarkSprayPaintChance = 0.35f;
	[Export(PropertyHint.Range, "0.0,1.0,0.002")] public float DeadendCompassChance = 0.012f;
	[Export(PropertyHint.Range, "0.0,1.0,0.01")] public float LandmarkCompassChance = 0.08f;

	[ExportGroup("Modular Pieces")]
	[Export] public PackedScene StraightPiece;
	[Export] public PackedScene StraightCrawlspacePiece;
	[Export] public PackedScene LPiece;
	[Export] public PackedScene LRoomPiece;
	[Export] public PackedScene LCrawlspacePiece;
	[Export] public PackedScene TPiece;
	[Export] public PackedScene TRoomPiece;
	[Export] public PackedScene TCrawlspacePiece;
	[Export] public PackedScene XPiece;
	[Export] public PackedScene BigRoomPiece;

	[ExportGroup("Deadend Variants")]
	[Export] public PackedScene LeftLDeadendPiece;
	[Export] public PackedScene LeftLRoomDeadendPiece;
	[Export] public PackedScene RightLDeadendPiece;
	[Export] public PackedScene RightLRoomDeadendPiece;
	[Export] public PackedScene TDeadend1Piece; // Straight (N, S) with a caved-in side alcove
	[Export] public PackedScene TDeadend2Piece; // Corner (S, W) with a caved-in side alcove
	[Export] public PackedScene TDeadend3Piece; // Corner (N, W) with a caved-in side alcove
	[Export] public PackedScene TDeadend4Piece; // Single-opening deadend (N)
	[Export] public PackedScene TDeadend5Piece; // Single-opening deadend (S)

	public Vector2I SpawnCell { get; private set; }
	public Vector2I LandmarkOrigin { get; private set; }
	public bool HasLandmark { get; private set; }
	public Vector2I SurvivalLandmarkOrigin { get; private set; }
	public bool HasSurvivalLandmark { get; private set; }
	public int TotalLandmarkCount => _placedLandmarks.Count;
	public int ActiveSeed { get; private set; }

	private Node3D _tilesRoot;
	private StandardMaterial3D _plugMaterial;
	private readonly List<PieceEntry> _oneWayDeadends = new();
	private readonly List<PieceEntry> _cornerBlockedVariants = new();
	private readonly List<PlacedLandmark> _placedLandmarks = new();
	// Full walkable cell graph (corridors + 2x2 landmark interiors) used by NPCs for corridor pathfinding
	private readonly Dictionary<Vector2I, DirMask> _walkableGraph = new();
	// Low-ceiling crawlspace tiles so standing NPCs route around them when a full-height path exists
	private readonly HashSet<Vector2I> _crawlspaceCells = new();
	// Cached lightweight closed-wall quad ArrayOccluder3D per doorway mask (at most 16 entries)
	private readonly Dictionary<DirMask, ArrayOccluder3D> _tileWallOccluderCache = new();
	private ArrayOccluder3D _landmarkWallOccluder;
	// Spatial chunk containers (Chunk_X_Y) and currently loaded chunk coords around the player
	private readonly Dictionary<Vector2I, Node3D> _chunkRoots = new();
	private readonly HashSet<Vector2I> _loadedChunks = new();
	// Spawned world RigidBody3D props managed for chunk-based ContinuousCd and sleep/visibility
	private readonly List<RigidBody3D> _trackedWorldProps = new();
	private readonly HashSet<RigidBody3D> _chunkFrozenProps = new();
	private Node3D _cachedPlayer;
	private Vector2I _lastPlayerChunk;
	private bool _hasPlayerChunk;
	private float _chunkPropRefreshTimer;
	// Props held frozen until Jolt finishes registering newly spawned static GLB floor/wall colliders
	private readonly List<PendingPropPlacement> _pendingProps = new();
	private int _pendingPropPhysicsFrames;

	public override void _Ready()
	{
		LoadDefaultPiecesIfUnset();
		BuildVariantPools();
		Generate();
	}

	public override void _PhysicsProcess(double delta)
	{
		if (_pendingPropPhysicsFrames > 0)
		{
			_pendingPropPhysicsFrames--;
			if (_pendingPropPhysicsFrames == 0)
			{
				FinalizeSpawnedProps();
			}
			return;
		}

		if (EnableSpatialChunks && _chunkRoots.Count > 0)
		{
			UpdateSpatialChunks((float)delta);
		}
	}

	public void Generate()
	{
		// Clear out any previous run if we regenerate at runtime
		if (_tilesRoot != null && IsInstanceValid(_tilesRoot))
		{
			_tilesRoot.QueueFree();
		}

		NpcFactionCoordinator.ClearAll();
		WallMarkCanvas.ClearAll();
		_pendingProps.Clear();
		_pendingPropPhysicsFrames = 0;
		_chunkRoots.Clear();
		_loadedChunks.Clear();
		_trackedWorldProps.Clear();
		_chunkFrozenProps.Clear();
		_tileWallOccluderCache.Clear();
		_landmarkWallOccluder = null;
		_hasPlayerChunk = false;
		_chunkPropRefreshTimer = 0.0f;
		_tilesRoot = new Node3D { Name = "GeneratedTiles" };
		AddChild(_tilesRoot);

		var rng = new RandomNumberGenerator();
		if (UseRandomSeed)
		{
			rng.Randomize();
			ActiveSeed = (int)rng.Randi();
		}
		else
		{
			ActiveSeed = Seed;
		}
		rng.Seed = (ulong)(uint)ActiveSeed;

		int width = Mathf.Max(5, GridWidth);
		int height = Mathf.Max(5, GridHeight);
		int targetCells = Mathf.Clamp(TargetCellCount, 6, width * height);

		var cells = new Dictionary<Vector2I, DirMask>();
		var reservedCells = new HashSet<Vector2I>();
		var landmarkEntrances = new List<LandmarkEntrance>();
		_placedLandmarks.Clear();
		_crawlspaceCells.Clear();

		SpawnCell = new Vector2I(width / 2, height / 2);
		HasLandmark = false;
		HasSurvivalLandmark = false;

		bool canSpawnBig = SpawnBigLandmarkRoom && BigLandmarkRoomPiece != null;
		bool canSpawnSurvival = SpawnSurvivalLandmarkRoom && BigLandmarkSurvivalRoomPiece != null;

		// 1. Reserve 2x2 footprints for the base Big Landmark Room, Survival Room, and extra landmarks
		if (canSpawnBig && TryPickLandmarkPlacement(width, height, reservedCells, rng, out Vector2I origin, out int rotSteps))
		{
			HasLandmark = true;
			LandmarkOrigin = origin;
			_placedLandmarks.Add(new PlacedLandmark(origin, rotSteps, isSurvivalRoom: false));
			Reserve2x2Cells(origin, reservedCells);
			landmarkEntrances.AddRange(GetBigLandmarkEntrances(origin, rotSteps));
		}

		if (canSpawnSurvival && TryPickLandmarkPlacement(width, height, reservedCells, rng, out Vector2I survivalOrigin, out int survRotSteps))
		{
			HasSurvivalLandmark = true;
			SurvivalLandmarkOrigin = survivalOrigin;
			_placedLandmarks.Add(new PlacedLandmark(survivalOrigin, survRotSteps, isSurvivalRoom: true));
			Reserve2x2Cells(survivalOrigin, reservedCells);
			landmarkEntrances.AddRange(GetBigLandmarkEntrances(survivalOrigin, survRotSteps));
		}

		// Add an extra landmark for every 80-120 tiles in the generated map
		if (canSpawnBig || canSpawnSurvival)
		{
			int minInterval = Mathf.Max(1, ExtraLandmarkTileIntervalMin);
			int maxInterval = Mathf.Max(minInterval, ExtraLandmarkTileIntervalMax);
			int nextThreshold = rng.RandiRange(minInterval, maxInterval);
			while (targetCells >= nextThreshold)
			{
				if (!TryPickLandmarkPlacement(width, height, reservedCells, rng, out Vector2I extraOrigin, out int extraRotSteps))
					break;

				bool isSurvival = canSpawnSurvival && (!canSpawnBig || rng.Randf() < 0.5f);
				_placedLandmarks.Add(new PlacedLandmark(extraOrigin, extraRotSteps, isSurvival));
				if (isSurvival && !HasSurvivalLandmark)
				{
					HasSurvivalLandmark = true;
					SurvivalLandmarkOrigin = extraOrigin;
				}
				else if (!isSurvival && !HasLandmark)
				{
					HasLandmark = true;
					LandmarkOrigin = extraOrigin;
				}

				Reserve2x2Cells(extraOrigin, reservedCells);
				landmarkEntrances.AddRange(GetBigLandmarkEntrances(extraOrigin, extraRotSteps));
				nextThreshold += rng.RandiRange(minInterval, maxInterval);
			}
		}

		cells[SpawnCell] = DirMask.None;

		// 2. Guarantee a walkable path from spawn to every doorway of each 2x2 landmark room
		foreach (var entrance in landmarkEntrances)
		{
			CarvePathToTarget(SpawnCell, entrance.OutsideCell, width, height, cells, reservedCells, rng);
			if (cells.ContainsKey(entrance.OutsideCell))
			{
				cells[entrance.OutsideCell] |= entrance.DirFromOutside;
			}
		}

		// 3. Grow the rest of the catacomb using a slightly corridor-biased growing tree
		var frontier = new List<(Vector2I Cell, Vector2I LastDir)>();
		foreach (var existing in cells.Keys)
		{
			frontier.Add((existing, Vector2I.Zero));
		}

		while (cells.Count + reservedCells.Count < targetCells && frontier.Count > 0)
		{
			// Prefer the newest cell most of the time to create long winding tunnels, with occasional branches
			int pickIdx = rng.Randf() < 0.72f ? frontier.Count - 1 : rng.RandiRange(0, frontier.Count - 1);
			var (current, lastDir) = frontier[pickIdx];

			var candidates = new List<(Vector2I Next, Vector2I Offset, DirMask Dir, DirMask Opp)>();
			foreach (var d in Directions)
			{
				Vector2I next = current + d.Offset;
				if (!IsInBounds(next, width, height))
					continue;
				if (cells.ContainsKey(next) || reservedCells.Contains(next))
					continue;
				candidates.Add((next, d.Offset, d.Dir, d.Opposite));
			}

			if (candidates.Count == 0)
			{
				frontier.RemoveAt(pickIdx);
				continue;
			}

			// Bias slightly toward continuing straight so corridors don't zig-zag every single tile
			var chosen = candidates[rng.RandiRange(0, candidates.Count - 1)];
			if (lastDir != Vector2I.Zero && rng.Randf() < 0.55f)
			{
				foreach (var c in candidates)
				{
					if (c.Offset == lastDir)
					{
						chosen = c;
						break;
					}
				}
			}

			cells[current] |= chosen.Dir;
			cells[chosen.Next] = chosen.Opp;
			frontier.Add((chosen.Next, chosen.Offset));
		}

		// 4. Punch a few extra connections to create flanking loops without wiping out all dead ends
		var placedKeys = new List<Vector2I>(cells.Keys);
		foreach (Vector2I cell in placedKeys)
		{
			int degree = CountBits(cells[cell]);
			foreach (var d in Directions)
			{
				if ((cells[cell] & d.Dir) != 0)
					continue;

				Vector2I neighbor = cell + d.Offset;
				if (!cells.ContainsKey(neighbor))
					continue;

				float chance = degree == 1 ? Mathf.Min(0.35f, LoopChance + 0.08f) : LoopChance;
				if (rng.Randf() < chance)
				{
					cells[cell] |= d.Dir;
					cells[neighbor] |= d.Opposite;
					degree++;
				}
			}
		}

		// 5. Spawn the actual 3D modular GLB meshes for every cell and all placed landmarks
		foreach (var kvp in cells)
		{
			SpawnTile(kvp.Key, kvp.Value, rng);
		}

		BuildWalkableGraph(cells, landmarkEntrances);

		// Shuffle the 3 factions so multi-landmark maps get varied faction presence
		NpcFaction[] factionOrder = { NpcFaction.Cultist, NpcFaction.Cataphile, NpcFaction.Police };
		for (int i = factionOrder.Length - 1; i > 0; i--)
		{
			int j = rng.RandiRange(0, i);
			(factionOrder[i], factionOrder[j]) = (factionOrder[j], factionOrder[i]);
		}

		int bigRoomCount = 0;
		int survivalRoomCount = 0;
		foreach (var lm in _placedLandmarks)
		{
			if (lm.IsSurvivalRoom)
			{
				survivalRoomCount++;
				string prefix = survivalRoomCount == 1 ? "Landmark_SurvivalRoom" : $"Landmark_SurvivalRoom_{survivalRoomCount}";
				lm.Pivot = SpawnLandmark(BigLandmarkSurvivalRoomPiece, prefix, lm.Origin, lm.RotSteps);
				AttachSurvivalRoomBed(lm.Pivot);
				SpawnSurvivalRoomConsumables(lm.Pivot, survivalRoomCount);
			}
			else
			{
				bigRoomCount++;
				string prefix = bigRoomCount == 1 ? "Landmark_BigRoom" : $"Landmark_BigRoom_{bigRoomCount}";
				lm.Pivot = SpawnLandmark(BigLandmarkRoomPiece, prefix, lm.Origin, lm.RotSteps);
				if (SpawnLandmarkNpc && (SurvivalNpcScene != null || LandmarkNpcScene != null))
				{
					NpcFaction assignedFaction = factionOrder[(bigRoomCount - 1) % factionOrder.Length];
					SpawnLandmarkNpcEntity(lm.Origin, rng, bigRoomCount, assignedFaction);
				}
			}
		}

		// Spawn a roaming Cataphile group in a distant corridor so Cataphile squads can encounter each other
		if (SpawnLandmarkNpc && (SurvivalNpcScene != null || LandmarkNpcScene != null) && cells.Count >= 18)
		{
			SpawnRoamingCataphileGroup(cells, rng);
		}

		GD.Print($"[CatacombGenerator] Generated {cells.Count} corridor tiles ({_crawlspaceCells.Count} crawlspaces)" +
			(bigRoomCount > 0 ? $" + {bigRoomCount}x BigLandmarkRoom" : "") +
			(survivalRoomCount > 0 ? $" + {survivalRoomCount}x SurvivalRoom" : "") +
			$" with seed {ActiveSeed}.");

		// 6. Drop starter items on the floor in the spawn room and scatter world props/supplies
		if (SpawnStarterFlashlight && FlashlightScene != null)
		{
			SpawnStarterFlashlightItem();
		}
		if (SpawnStarterBattery && BatteryScene != null)
		{
			SpawnStarterBatteryItem();
		}
		if (SpawnStarterChalk && ChalkScene != null)
		{
			SpawnStarterChalkItem();
		}
		if (SpawnStarterTinCans && TinCanScene != null)
		{
			SpawnStarterTinCanItems();
		}
		if (SpawnStarterConsumables)
		{
			SpawnStarterConsumableItems();
		}
		if (TinCanScene != null && WorldTinCanChance > 0.0f && MaxTinCansPerTile > 0)
		{
			SpawnWorldTinCans(cells, rng);
		}
		if (WorldConsumableChance > 0.0f && (FoodConsumableScene != null || WaterConsumableScene != null || BandageScene != null))
		{
			SpawnWorldConsumables(cells, rng);
		}
		if (BatteryScene != null || OilCanisterScene != null)
		{
			SpawnWorldFuelSupplies(cells, rng);
		}
		if (KnifeScene != null && (DeadendKnifeChance > 0.0f || LandmarkKnifeChance > 0.0f))
		{
			SpawnWorldKnives(cells, rng);
		}
		if (ChalkScene != null || SprayPaintScene != null || CompassScene != null)
		{
			SpawnWorldMarkersAndCompass(cells, rng);
		}

		// 7. Wait two physics frames so Jolt finishes registering all static GLB floor/wall colliders before settling props
		if (_pendingProps.Count > 0)
		{
			_pendingPropPhysicsFrames = 2;
		}

		// Defer player teleport by one frame so Jolt has finished registering all static floor colliders
		CallDeferred(nameof(PlacePlayerAtSpawn));
	}

	// Groups the dead-end GLBs along with the doorway orientation they were modeled in
	private void BuildVariantPools()
	{
		_oneWayDeadends.Clear();
		if (LeftLDeadendPiece != null) _oneWayDeadends.Add(new PieceEntry(LeftLDeadendPiece, DirMask.North));
		if (LeftLRoomDeadendPiece != null) _oneWayDeadends.Add(new PieceEntry(LeftLRoomDeadendPiece, DirMask.North));
		if (RightLDeadendPiece != null) _oneWayDeadends.Add(new PieceEntry(RightLDeadendPiece, DirMask.East));
		if (RightLRoomDeadendPiece != null) _oneWayDeadends.Add(new PieceEntry(RightLRoomDeadendPiece, DirMask.East));
		if (TDeadend4Piece != null) _oneWayDeadends.Add(new PieceEntry(TDeadend4Piece, DirMask.North));
		if (TDeadend5Piece != null) _oneWayDeadends.Add(new PieceEntry(TDeadend5Piece, DirMask.South));

		_cornerBlockedVariants.Clear();
		if (TDeadend2Piece != null) _cornerBlockedVariants.Add(new PieceEntry(TDeadend2Piece, DirMask.South | DirMask.West));
		if (TDeadend3Piece != null) _cornerBlockedVariants.Add(new PieceEntry(TDeadend3Piece, DirMask.North | DirMask.West));
	}

	private static void Reserve2x2Cells(Vector2I origin, HashSet<Vector2I> reservedCells)
	{
		for (int dx = 0; dx < 2; dx++)
		{
			for (int dy = 0; dy < 2; dy++)
			{
				reservedCells.Add(new Vector2I(origin.X + dx, origin.Y + dy));
			}
		}
	}

	// Keeps a 1-cell border around the grid edges and a 1-cell corridor buffer between landmarks
	// so exterior doors always have room to connect, while avoiding SpawnCell overlap.
	private bool TryPickLandmarkPlacement(int width, int height, HashSet<Vector2I> reservedCells, RandomNumberGenerator rng, out Vector2I chosenOrigin, out int chosenRotSteps)
	{
		var validOrigins = new List<Vector2I>();
		for (int x = 1; x <= width - 3; x++)
		{
			for (int y = 1; y <= height - 3; y++)
			{
				bool overlaps = false;
				for (int dx = -1; dx <= 2 && !overlaps; dx++)
				{
					for (int dy = -1; dy <= 2; dy++)
					{
						Vector2I c = new Vector2I(x + dx, y + dy);
						bool insideFootprint = dx >= 0 && dx < 2 && dy >= 0 && dy < 2;
						if ((insideFootprint && c == SpawnCell) || reservedCells.Contains(c))
						{
							overlaps = true;
							break;
						}
					}
				}

				if (!overlaps)
				{
					validOrigins.Add(new Vector2I(x, y));
				}
			}
		}

		if (validOrigins.Count == 0)
		{
			chosenOrigin = Vector2I.Zero;
			chosenRotSteps = 0;
			return false;
		}

		chosenOrigin = validOrigins[rng.RandiRange(0, validOrigins.Count - 1)];
		chosenRotSteps = rng.RandiRange(0, 3);
		return true;
	}

	// Base CatacombBigLandmarkRoom.glb (rot = 0) spans 2x2 cells: (0,0)=NW, (1,0)=NE, (0,1)=SW, (1,1)=SE.
	// Its two doorways open North from NE (1,0) and West from NW (0,0); we rotate both with the room.
	private static List<LandmarkEntrance> GetBigLandmarkEntrances(Vector2I origin, int rotSteps)
	{
		var list = new List<LandmarkEntrance>(2);
		(Vector2I LocalCell, DirMask LocalDir)[] baseEntrances =
		{
			(new Vector2I(1, 0), DirMask.North),
			(new Vector2I(0, 0), DirMask.West)
		};

		foreach (var e in baseEntrances)
		{
			Vector2I rotatedLocal = RotateSubCell2x2Ccw(e.LocalCell, rotSteps);
			DirMask rotatedDir = RotateMaskCcw(e.LocalDir, rotSteps);
			Vector2I inside = origin + rotatedLocal;
			Vector2I outside = inside + DirToOffset(rotatedDir);
			list.Add(new LandmarkEntrance(inside, outside, rotatedDir, GetOpposite(rotatedDir)));
		}

		return list;
	}

	private static Vector2I RotateSubCell2x2Ccw(Vector2I cell, int steps)
	{
		Vector2I c = cell;
		for (int i = 0; i < (steps & 3); i++)
		{
			c = new Vector2I(c.Y, 1 - c.X);
		}
		return c;
	}

	// Randomized BFS from the existing tunnel network to a target cell, avoiding reserved landmark tiles
	private static void CarvePathToTarget(
		Vector2I start,
		Vector2I target,
		int width,
		int height,
		Dictionary<Vector2I, DirMask> cells,
		HashSet<Vector2I> reservedCells,
		RandomNumberGenerator rng)
	{
		if (!IsInBounds(target, width, height) || reservedCells.Contains(target))
			return;

		var queue = new Queue<Vector2I>();
		var cameFrom = new Dictionary<Vector2I, (Vector2I Prev, DirMask DirFromPrev, DirMask OppToPrev)>();
		var visited = new HashSet<Vector2I>();

		foreach (var existing in cells.Keys)
		{
			queue.Enqueue(existing);
			visited.Add(existing);
		}

		if (visited.Contains(target))
			return;

		bool found = false;
		var dirOrder = new List<int> { 0, 1, 2, 3 };

		while (queue.Count > 0)
		{
			Vector2I curr = queue.Dequeue();
			if (curr == target)
			{
				found = true;
				break;
			}

			// Shuffle neighbor order so paths don't always hug the same compass edges
			for (int i = dirOrder.Count - 1; i > 0; i--)
			{
				int j = rng.RandiRange(0, i);
				(dirOrder[i], dirOrder[j]) = (dirOrder[j], dirOrder[i]);
			}

			foreach (int idx in dirOrder)
			{
				var d = Directions[idx];
				Vector2I next = curr + d.Offset;
				if (!IsInBounds(next, width, height) || visited.Contains(next) || reservedCells.Contains(next))
					continue;

				visited.Add(next);
				cameFrom[next] = (curr, d.Dir, d.Opposite);
				queue.Enqueue(next);
			}
		}

		if (!found)
			return;

		// Walk back from target to the existing network and open doorways along the way
		Vector2I step = target;
		while (cameFrom.TryGetValue(step, out var link))
		{
			if (!cells.ContainsKey(step))
				cells[step] = DirMask.None;
			if (!cells.ContainsKey(link.Prev))
				cells[link.Prev] = DirMask.None;

			cells[link.Prev] |= link.DirFromPrev;
			cells[step] |= link.OppToPrev;
			step = link.Prev;
		}
	}

	private Node3D SpawnLandmark(PackedScene piece, string namePrefix, Vector2I origin, int rotSteps)
	{
		// Pivot sits at the exact center of the 2x2 footprint so 90-degree rotations stay grid-aligned
		var pivot = new Node3D
		{
			Name = $"{namePrefix}_{origin.X}_{origin.Y}",
			Position = GridToWorld(origin) + new Vector3(TileSize * 0.5f, 0.0f, TileSize * 0.5f),
			Rotation = new Vector3(0.0f, rotSteps * Mathf.Pi * 0.5f, 0.0f)
		};

		Node3D instance = piece.Instantiate<Node3D>();
		// Compensates for the Blockbench export pivot offset shared by both 2x2 landmark GLBs
		instance.Position = new Vector3(1.5625f, 0.0f, 1.5625f);
		EnableDoubleSidedShadows(instance);
		pivot.AddChild(instance);
		AttachLandmarkOccluder(pivot);
		GetOrCreateChunkRoot(GridToChunk(origin)).AddChild(pivot);
		return pivot;
	}

	// Picks a modular piece matching the cell's doorway count and rotates it until its openings line up
	private void SpawnTile(Vector2I gridPos, DirMask mask, RandomNumberGenerator rng)
	{
		Vector3 worldPos = GridToWorld(gridPos);
		DirMask effectiveOpenMask = mask;
		int openings = CountBits(mask);
		bool allowCrawlspace = gridPos != SpawnCell && CrawlspaceChance > 0.0f;

		PackedScene scene = null;
		DirMask baseMask = DirMask.None;
		DirMask capDirection = DirMask.None;
		bool isCrawlspace = false;

		switch (openings)
		{
			case 4:
				scene = (gridPos == SpawnCell || rng.Randf() < RoomVariantChance) && BigRoomPiece != null
					? BigRoomPiece
					: XPiece;
				baseMask = DirMask.North | DirMask.East | DirMask.South | DirMask.West;
				break;

			case 3:
				if (allowCrawlspace && TCrawlspacePiece != null && rng.Randf() < CrawlspaceChance)
				{
					scene = TCrawlspacePiece;
					isCrawlspace = true;
				}
				else
				{
					scene = rng.Randf() < RoomVariantChance && TRoomPiece != null ? TRoomPiece : TPiece;
				}
				baseMask = DirMask.North | DirMask.South | DirMask.West;
				break;

			case 2:
				bool isStraight = mask == (DirMask.North | DirMask.South) || mask == (DirMask.East | DirMask.West);
				if (isStraight)
				{
					if (allowCrawlspace && StraightCrawlspacePiece != null && rng.Randf() < CrawlspaceChance)
					{
						scene = StraightCrawlspacePiece;
						baseMask = DirMask.East | DirMask.West;
						isCrawlspace = true;
					}
					else if (TDeadend1Piece != null && rng.Randf() < BlockedAlcoveChance)
					{
						scene = TDeadend1Piece;
						baseMask = DirMask.North | DirMask.South;
					}
					else
					{
						scene = StraightPiece;
						baseMask = DirMask.East | DirMask.West;
					}
				}
				else
				{
					if (allowCrawlspace && LCrawlspacePiece != null && rng.Randf() < CrawlspaceChance)
					{
						scene = LCrawlspacePiece;
						baseMask = DirMask.North | DirMask.East;
						isCrawlspace = true;
					}
					else if (_cornerBlockedVariants.Count > 0 && rng.Randf() < BlockedAlcoveChance)
					{
						var pick = _cornerBlockedVariants[rng.RandiRange(0, _cornerBlockedVariants.Count - 1)];
						scene = pick.Scene;
						baseMask = pick.BaseMask;
					}
					else
					{
						scene = rng.Randf() < RoomVariantChance && LRoomPiece != null ? LRoomPiece : LPiece;
						baseMask = DirMask.North | DirMask.East;
					}
				}
				break;

			case 1:
				if (_oneWayDeadends.Count > 0)
				{
					var pick = _oneWayDeadends[rng.RandiRange(0, _oneWayDeadends.Count - 1)];
					scene = pick.Scene;
					baseMask = pick.BaseMask;
				}
				else
				{
					// Safety fallback if the deadend GLBs aren't assigned: use a straight hall and plug the back
					scene = StraightPiece;
					baseMask = DirMask.East | DirMask.West;
					DirMask opposite = GetOpposite(mask);
					capDirection = opposite;
					mask |= opposite;
				}
				break;

			default:
				scene = BigRoomPiece ?? XPiece;
				baseMask = DirMask.North | DirMask.East | DirMask.South | DirMask.West;
				break;
		}

		if (scene == null)
			return;

		if (isCrawlspace)
		{
			_crawlspaceCells.Add(gridPos);
		}

		int rotSteps = FindRotationSteps(baseMask, mask);
		Node3D instance = scene.Instantiate<Node3D>();
		instance.Name = isCrawlspace ? $"Crawlspace_{gridPos.X}_{gridPos.Y}" : $"Tile_{gridPos.X}_{gridPos.Y}";
		instance.Position = worldPos;
		instance.Rotation = new Vector3(0.0f, rotSteps * Mathf.Pi * 0.5f, 0.0f);
		EnableDoubleSidedShadows(instance);
		AttachTileWallOccluder(instance, effectiveOpenMask, rotSteps);
		Node3D chunkRoot = GetOrCreateChunkRoot(GridToChunk(gridPos));
		chunkRoot.AddChild(instance);

		if (capDirection != DirMask.None)
		{
			SpawnDeadEndPlug(chunkRoot, worldPos, capDirection);
		}
	}

	private void SpawnDeadEndPlug(Node3D chunkRoot, Vector3 tileWorldPos, DirMask dir)
	{
		_plugMaterial ??= new StandardMaterial3D
		{
			AlbedoColor = new Color(0.28f, 0.26f, 0.24f),
			Roughness = 0.95f
		};

		var body = new StaticBody3D { Name = "DeadEndPlug" };
		var meshInstance = new MeshInstance3D
		{
			Mesh = new BoxMesh { Size = new Vector3(1.25f, 2.0f, 0.16f) },
			MaterialOverride = _plugMaterial,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.DoubleSided
		};
		var collider = new CollisionShape3D
		{
			Shape = new BoxShape3D { Size = new Vector3(1.25f, 2.0f, 0.16f) }
		};

		body.AddChild(meshInstance);
		body.AddChild(collider);
		if (EnableOcclusionCulling)
		{
			body.AddChild(new OccluderInstance3D
			{
				Name = "PlugOccluder",
				Occluder = new BoxOccluder3D { Size = new Vector3(1.25f, 2.0f, 0.16f) }
			});
		}

		float half = TileSize * 0.5f - 0.08f;
		Vector3 offset = Vector3.Zero;
		float rotY = 0.0f;

		switch (dir)
		{
			case DirMask.North:
				offset = new Vector3(0.0f, 1.0625f, -half);
				rotY = 0.0f;
				break;
			case DirMask.South:
				offset = new Vector3(0.0f, 1.0625f, half);
				rotY = 0.0f;
				break;
			case DirMask.East:
				offset = new Vector3(half, 1.0625f, 0.0f);
				rotY = Mathf.Pi * 0.5f;
				break;
			case DirMask.West:
				offset = new Vector3(-half, 1.0625f, 0.0f);
				rotY = Mathf.Pi * 0.5f;
				break;
		}

		body.Position = tileWorldPos + offset;
		body.Rotation = new Vector3(0.0f, rotY, 0.0f);
		chunkRoot.AddChild(body);
	}

	private void SpawnStarterFlashlightItem()
	{
		Vector3 spawnCenter = GridToWorld(SpawnCell);
		Vector3 desiredPos = spawnCenter + new Vector3(0.26f, 0.16f, -0.42f);
		Node3D flashlight = FlashlightScene.Instantiate<Node3D>();
		flashlight.Name = "StarterFlashlight";
		flashlight.Position = desiredPos;
		flashlight.Rotation = new Vector3(0.0f, Mathf.DegToRad(22.0f), 0.0f);
		RegisterSpawnedProp(flashlight, spawnCenter, desiredPos, halfHeight: 0.055f, wallClearanceRadius: 0.14f, snapToFloorAndClearWalls: true);
	}

	private void SpawnStarterBatteryItem()
	{
		Vector3 spawnCenter = GridToWorld(SpawnCell);
		Vector3 desiredPos = spawnCenter + new Vector3(0.36f, 0.14f, -0.30f);
		Node3D battery = BatteryScene.Instantiate<Node3D>();
		battery.Name = "StarterBattery";
		battery.Position = desiredPos;
		battery.Rotation = new Vector3(0.0f, Mathf.DegToRad(35.0f), Mathf.DegToRad(90.0f));
		RegisterSpawnedProp(battery, spawnCenter, desiredPos, halfHeight: 0.036f, wallClearanceRadius: 0.09f, snapToFloorAndClearWalls: true);
	}

	private void SpawnStarterChalkItem()
	{
		Vector3 spawnCenter = GridToWorld(SpawnCell);
		Vector3 desiredPos = spawnCenter + new Vector3(0.12f, 0.14f, -0.38f);
		Node3D chalk = ChalkScene.Instantiate<Node3D>();
		chalk.Name = "StarterChalk";
		chalk.Position = desiredPos;
		chalk.Rotation = new Vector3(0.0f, Mathf.DegToRad(-28.0f), Mathf.DegToRad(90.0f));
		RegisterSpawnedProp(chalk, spawnCenter, desiredPos, halfHeight: 0.016f, wallClearanceRadius: 0.08f, snapToFloorAndClearWalls: true);
	}

	private void SpawnStarterTinCanItems()
	{
		Vector3 spawnCenter = GridToWorld(SpawnCell);
		Vector3[] offsets =
		{
			new Vector3(-0.34f, 0.16f, -0.36f),
			new Vector3(-0.18f, 0.16f, -0.46f)
		};

		for (int i = 0; i < offsets.Length; i++)
		{
			Vector3 desiredPos = spawnCenter + offsets[i];
			Node3D can = TinCanScene.Instantiate<Node3D>();
			can.Name = $"StarterTinCan_{i + 1}";
			can.Position = desiredPos;
			// Lay the second can on its side so they look naturally tossed on the floor
			can.Rotation = new Vector3(0.0f, Mathf.DegToRad(i * 45.0f), i == 1 ? Mathf.DegToRad(90.0f) : 0.0f);
			RegisterSpawnedProp(can, spawnCenter, desiredPos, halfHeight: i == 1 ? 0.045f : 0.065f, wallClearanceRadius: 0.09f, snapToFloorAndClearWalls: true);
		}
	}

	// Scatters seeded-random tin cans across corridors and the landmark room so players can kick or
	// grab noise makers anywhere in the catacombs without triggering a giant clatter on map load.
	private void SpawnWorldTinCans(Dictionary<Vector2I, DirMask> cells, RandomNumberGenerator rng)
	{
		int spawnedCount = 0;

		foreach (var kvp in cells)
		{
			Vector2I cell = kvp.Key;
			if (cell == SpawnCell)
				continue;

			if (rng.Randf() >= WorldTinCanChance)
				continue;

			// Occasional pair of cans in the same tile feels more organic than strictly one per cell
			int canCount = (MaxTinCansPerTile >= 2 && rng.Randf() < 0.30f)
				? rng.RandiRange(2, MaxTinCansPerTile)
				: 1;

			// Keep cans tighter to the center in narrow halls so they never clip into corridor walls
			float spread = CountBits(kvp.Value) >= 3 ? 0.65f : 0.42f;
			Vector3 tileCenter = GridToWorld(cell);

			for (int i = 0; i < canCount; i++)
			{
				float ox = rng.RandfRange(-spread, spread);
				float oz = rng.RandfRange(-spread, spread);
				SpawnLooseTinCan(tileCenter, tileCenter + new Vector3(ox, 0.0f, oz), rng, ++spawnedCount);
			}
		}

		// Drop a couple cans around the perimeter of each 2x2 big landmark room, well clear of the NPC center
		foreach (var lm in _placedLandmarks)
		{
			if (lm.IsSurvivalRoom)
				continue;

			Vector3 landmarkLocalCenter = GridToWorld(lm.Origin) + new Vector3(TileSize * 0.5f, 0.0f, TileSize * 0.5f);
			int landmarkCans = rng.RandiRange(2, 3);
			for (int i = 0; i < landmarkCans; i++)
			{
				float angle = rng.RandfRange(0.0f, Mathf.Tau);
				float radius = rng.RandfRange(1.25f, 1.95f);
				Vector3 offset = new Vector3(Mathf.Cos(angle) * radius, 0.0f, Mathf.Sin(angle) * radius);
				SpawnLooseTinCan(landmarkLocalCenter, landmarkLocalCenter + offset, rng, ++spawnedCount);
			}
		}
	}

	private void SpawnLooseTinCan(Vector3 anchorLocalPos, Vector3 floorLocalPos, RandomNumberGenerator rng, int index)
	{
		bool onSide = rng.Randf() < 0.55f;
		float halfHeight = onSide ? 0.045f : 0.065f;
		Vector3 desiredPos = new Vector3(floorLocalPos.X, halfHeight + 0.09f, floorLocalPos.Z);

		Node3D can = TinCanScene.Instantiate<Node3D>();
		can.Name = $"WorldTinCan_{index}";
		can.Position = desiredPos;
		can.Rotation = new Vector3(0.0f, rng.RandfRange(0.0f, Mathf.Tau), onSide ? Mathf.DegToRad(90.0f) : 0.0f);
		RegisterSpawnedProp(can, anchorLocalPos, desiredPos, halfHeight, wallClearanceRadius: 0.09f, snapToFloorAndClearWalls: true);
	}

	// Drops a starter ration and water bottle in the spawn room so the player can test them right away.
	private void SpawnStarterConsumableItems()
	{
		Vector3 spawnCenter = GridToWorld(SpawnCell);

		if (FoodConsumableScene != null)
		{
			Vector3 desiredPos = spawnCenter + new Vector3(0.28f, 0.14f, -0.14f);
			Node3D food = FoodConsumableScene.Instantiate<Node3D>();
			food.Name = "StarterFoodRation";
			food.Position = desiredPos;
			food.Rotation = new Vector3(0.0f, Mathf.DegToRad(-18.0f), 0.0f);
			RegisterSpawnedProp(food, spawnCenter, desiredPos, halfHeight: 0.036f, wallClearanceRadius: 0.12f, snapToFloorAndClearWalls: true);
		}

		if (WaterConsumableScene != null)
		{
			Vector3 desiredPos = spawnCenter + new Vector3(0.40f, 0.20f, -0.18f);
			Node3D water = WaterConsumableScene.Instantiate<Node3D>();
			water.Name = "StarterWaterBottle";
			water.Position = desiredPos;
			water.Rotation = new Vector3(0.0f, Mathf.DegToRad(14.0f), 0.0f);
			RegisterSpawnedProp(water, spawnCenter, desiredPos, halfHeight: 0.11f, wallClearanceRadius: 0.09f, snapToFloorAndClearWalls: true);
		}
	}

	// Attaches an interactable SurvivalBed Area3D over the shelf/bed in CatacombsBigLandmarkSurvivalroom.glb.
	// Uses an Area3D so it never interferes with the static GLB collider or consumables resting on top.
	private static void AttachSurvivalRoomBed(Node3D survivalPivot)
	{
		if (survivalPivot == null)
			return;

		var bed = new SurvivalBed
		{
			Name = "SurvivalBed",
			Position = new Vector3(2.06f, 0.31f, 2.62f),
			Monitoring = false,
			Monitorable = true
		};
		var shape = new CollisionShape3D
		{
			Name = "BedInteractShape",
			Shape = new BoxShape3D { Size = new Vector3(2.16f, 0.56f, 1.04f) }
		};
		bed.AddChild(shape);
		survivalPivot.AddChild(bed);
	}

	// Places guaranteed food + water on top of the shelf/bed inside CatacombsBigLandmarkSurvivalroom.glb.
	// In pivot-local space the shelf top surface spans x=1.00..3.12, y=0.56, z=2.12..3.12.
	private void SpawnSurvivalRoomConsumables(Node3D survivalPivot, int roomIndex = 1)
	{
		if (survivalPivot == null)
			return;

		string namePrefix = roomIndex == 1 ? "SurvivalRoom" : $"SurvivalRoom_{roomIndex}";
		Transform3D pivotXform = survivalPivot.Transform;
		float yaw = survivalPivot.Rotation.Y;

		if (FoodConsumableScene != null)
		{
			Vector3 pos = pivotXform * new Vector3(1.78f, 0.64f, 2.58f);
			Node3D food = FoodConsumableScene.Instantiate<Node3D>();
			food.Name = $"{namePrefix}_FoodRation";
			food.Position = pos;
			food.Rotation = new Vector3(0.0f, yaw + Mathf.DegToRad(12.0f), 0.0f);
			RegisterSpawnedProp(food, pos, pos, halfHeight: 0.036f, wallClearanceRadius: 0.12f, snapToFloorAndClearWalls: false);
		}

		if (WaterConsumableScene != null)
		{
			Vector3 pos = pivotXform * new Vector3(2.26f, 0.70f, 2.60f);
			Node3D water = WaterConsumableScene.Instantiate<Node3D>();
			water.Name = $"{namePrefix}_WaterBottle";
			water.Position = pos;
			water.Rotation = new Vector3(0.0f, yaw - Mathf.DegToRad(20.0f), 0.0f);
			RegisterSpawnedProp(water, pos, pos, halfHeight: 0.11f, wallClearanceRadius: 0.09f, snapToFloorAndClearWalls: false);
		}

		// Guaranteed bandage sitting on the survival room shelf
		if (BandageScene != null)
		{
			Vector3 pos = pivotXform * new Vector3(2.58f, 0.64f, 2.74f);
			Node3D bandage = BandageScene.Instantiate<Node3D>();
			bandage.Name = $"{namePrefix}_Bandage";
			bandage.Position = pos;
			bandage.Rotation = new Vector3(0.0f, yaw + Mathf.DegToRad(26.0f), 0.0f);
			RegisterSpawnedProp(bandage, pos, pos, halfHeight: 0.045f, wallClearanceRadius: 0.09f, snapToFloorAndClearWalls: false);
		}

		// Guaranteed oil lantern sitting on the survival room shelf
		if (OilLanternScene != null)
		{
			Vector3 pos = pivotXform * new Vector3(1.36f, 0.72f, 2.54f);
			Node3D lantern = OilLanternScene.Instantiate<Node3D>();
			lantern.Name = $"{namePrefix}_OilLantern";
			lantern.Position = pos;
			lantern.Rotation = new Vector3(0.0f, yaw + Mathf.DegToRad(18.0f), 0.0f);
			RegisterSpawnedProp(lantern, pos, pos, halfHeight: 0.13f, wallClearanceRadius: 0.12f, snapToFloorAndClearWalls: false);
		}
	}

	// Spawns single-use batteries (rare in deadends, more common in landmarks) and
	// 3-use oil canisters (rarer in both deadends and landmarks).
	private void SpawnWorldFuelSupplies(Dictionary<Vector2I, DirMask> cells, RandomNumberGenerator rng)
	{
		int batteryCount = 0;
		int canisterCount = 0;

		// 1. Deadends only: batteries and rarer oil canisters
		foreach (var kvp in cells)
		{
			Vector2I cell = kvp.Key;
			if (cell == SpawnCell || CountBits(kvp.Value) != 1)
				continue;

			Vector3 tileCenter = GridToWorld(cell);
			float ox = rng.RandfRange(-0.34f, 0.34f);
			float oz = rng.RandfRange(-0.34f, 0.34f);

			if (OilCanisterScene != null && rng.Randf() < DeadendOilCanisterChance)
			{
				Vector3 desiredPos = new Vector3(tileCenter.X + ox, 0.20f, tileCenter.Z + oz);
				Node3D canister = OilCanisterScene.Instantiate<Node3D>();
				canister.Name = $"DeadendOilCanister_{++canisterCount}";
				canister.Position = desiredPos;
				canister.Rotation = new Vector3(0.0f, rng.RandfRange(0.0f, Mathf.Tau), 0.0f);
				RegisterSpawnedProp(canister, tileCenter, desiredPos, halfHeight: 0.105f, wallClearanceRadius: 0.11f, snapToFloorAndClearWalls: true);
			}
			else if (BatteryScene != null && rng.Randf() < DeadendBatteryChance)
			{
				Vector3 desiredPos = new Vector3(tileCenter.X + ox, 0.14f, tileCenter.Z + oz);
				Node3D battery = BatteryScene.Instantiate<Node3D>();
				battery.Name = $"DeadendBattery_{++batteryCount}";
				battery.Position = desiredPos;
				battery.Rotation = new Vector3(0.0f, rng.RandfRange(0.0f, Mathf.Tau), Mathf.DegToRad(90.0f));
				RegisterSpawnedProp(battery, tileCenter, desiredPos, halfHeight: 0.036f, wallClearanceRadius: 0.09f, snapToFloorAndClearWalls: true);
			}
		}

		// 2. Placed landmark rooms: higher chance for a battery, rarer chance for an oil canister
		foreach (var lm in _placedLandmarks)
		{
			if (!lm.IsSurvivalRoom)
			{
				Vector3 landmarkCenter = GridToWorld(lm.Origin) + new Vector3(TileSize * 0.5f, 0.0f, TileSize * 0.5f);
				if (BatteryScene != null && rng.Randf() < LandmarkBatteryChance)
				{
					float angle = rng.RandfRange(0.0f, Mathf.Tau);
					float radius = rng.RandfRange(1.1f, 1.85f);
					Vector3 desiredPos = landmarkCenter + new Vector3(Mathf.Cos(angle) * radius, 0.14f, Mathf.Sin(angle) * radius);
					Node3D battery = BatteryScene.Instantiate<Node3D>();
					battery.Name = $"LandmarkBattery_{++batteryCount}";
					battery.Position = desiredPos;
					battery.Rotation = new Vector3(0.0f, rng.RandfRange(0.0f, Mathf.Tau), Mathf.DegToRad(90.0f));
					RegisterSpawnedProp(battery, landmarkCenter, desiredPos, halfHeight: 0.036f, wallClearanceRadius: 0.09f, snapToFloorAndClearWalls: true);
				}
				if (OilCanisterScene != null && rng.Randf() < LandmarkOilCanisterChance)
				{
					float angle = rng.RandfRange(0.0f, Mathf.Tau);
					float radius = rng.RandfRange(1.25f, 1.9f);
					Vector3 desiredPos = landmarkCenter + new Vector3(Mathf.Cos(angle) * radius, 0.20f, Mathf.Sin(angle) * radius);
					Node3D canister = OilCanisterScene.Instantiate<Node3D>();
					canister.Name = $"LandmarkOilCanister_{++canisterCount}";
					canister.Position = desiredPos;
					canister.Rotation = new Vector3(0.0f, rng.RandfRange(0.0f, Mathf.Tau), 0.0f);
					RegisterSpawnedProp(canister, landmarkCenter, desiredPos, halfHeight: 0.105f, wallClearanceRadius: 0.11f, snapToFloorAndClearWalls: true);
				}
			}
			else if (lm.Pivot != null)
			{
				Transform3D pivotXform = lm.Pivot.Transform;
				float yaw = lm.Pivot.Rotation.Y;
				if (BatteryScene != null && rng.Randf() < LandmarkBatteryChance)
				{
					Vector3 pos = pivotXform * new Vector3(2.68f, 0.64f, 2.48f);
					Node3D battery = BatteryScene.Instantiate<Node3D>();
					battery.Name = $"SurvivalRoomBattery_{++batteryCount}";
					battery.Position = pos;
					battery.Rotation = new Vector3(0.0f, yaw + Mathf.DegToRad(35.0f), Mathf.DegToRad(90.0f));
					RegisterSpawnedProp(battery, pos, pos, halfHeight: 0.036f, wallClearanceRadius: 0.09f, snapToFloorAndClearWalls: false);
				}
				if (OilCanisterScene != null && rng.Randf() < LandmarkOilCanisterChance)
				{
					Vector3 pos = pivotXform * new Vector3(2.82f, 0.20f, 1.82f);
					Node3D canister = OilCanisterScene.Instantiate<Node3D>();
					canister.Name = $"SurvivalRoomOilCanister_{++canisterCount}";
					canister.Position = pos;
					canister.Rotation = new Vector3(0.0f, yaw - Mathf.DegToRad(15.0f), 0.0f);
					RegisterSpawnedProp(canister, pos, pos, halfHeight: 0.105f, wallClearanceRadius: 0.11f, snapToFloorAndClearWalls: false);
				}
			}
		}
	}

	// Super-rare probabilistic knife spawns with zero guaranteed spawns anywhere in the catacombs.
	private void SpawnWorldKnives(Dictionary<Vector2I, DirMask> cells, RandomNumberGenerator rng)
	{
		int spawnedCount = 0;

		// 1. Deadends: ultra-rare chance per deadend cell
		if (DeadendKnifeChance > 0.0f)
		{
			foreach (var kvp in cells)
			{
				Vector2I cell = kvp.Key;
				if (cell == SpawnCell || CountBits(kvp.Value) != 1)
					continue;

				if (rng.Randf() >= DeadendKnifeChance)
					continue;

				Vector3 tileCenter = GridToWorld(cell);
				float ox = rng.RandfRange(-0.34f, 0.34f);
				float oz = rng.RandfRange(-0.34f, 0.34f);
				SpawnLooseKnife(tileCenter, new Vector3(tileCenter.X + ox, 0.14f, tileCenter.Z + oz), rng, ++spawnedCount);
			}
		}

		// 2. Landmark rooms: still super rare, never guaranteed
		if (LandmarkKnifeChance > 0.0f)
		{
			foreach (var lm in _placedLandmarks)
			{
				if (rng.Randf() >= LandmarkKnifeChance)
					continue;

				Vector3 landmarkCenter = GridToWorld(lm.Origin) + new Vector3(TileSize * 0.5f, 0.0f, TileSize * 0.5f);
				float angle = rng.RandfRange(0.0f, Mathf.Tau);
				float radius = lm.IsSurvivalRoom ? rng.RandfRange(1.0f, 1.75f) : rng.RandfRange(1.15f, 1.85f);
				SpawnLooseKnife(landmarkCenter, landmarkCenter + new Vector3(Mathf.Cos(angle) * radius, 0.14f, Mathf.Sin(angle) * radius), rng, ++spawnedCount);
			}
		}
	}

	private void SpawnLooseKnife(Vector3 anchorLocalPos, Vector3 localPos, RandomNumberGenerator rng, int index)
	{
		Node3D knife = KnifeScene.Instantiate<Node3D>();
		knife.Name = $"WorldKnife_{index}";
		knife.Position = localPos;
		knife.Rotation = new Vector3(0.0f, rng.RandfRange(0.0f, Mathf.Tau), Mathf.DegToRad(90.0f));
		RegisterSpawnedProp(knife, anchorLocalPos, localPos, halfHeight: 0.032f, wallClearanceRadius: 0.15f, snapToFloorAndClearWalls: true);
	}

	// Scatters chalk sticks, randomized-color spray paint cans, and rare pocket compasses (+Z North).
	private void SpawnWorldMarkersAndCompass(Dictionary<Vector2I, DirMask> cells, RandomNumberGenerator rng)
	{
		Color[] sprayPalette =
		{
			new Color(0.92f, 0.22f, 0.16f, 1.0f), // Crimson graffiti red
			new Color(0.96f, 0.56f, 0.12f, 1.0f), // Safety orange
			new Color(0.95f, 0.86f, 0.22f, 1.0f), // Street yellow
			new Color(0.24f, 0.84f, 0.78f, 1.0f), // Cataphile teal
			new Color(0.92f, 0.92f, 0.94f, 1.0f)  // Stark white
		};

		int chalkCount = 0;
		int sprayCount = 0;
		int compassCount = 0;

		foreach (var kvp in cells)
		{
			Vector2I cell = kvp.Key;
			if (cell == SpawnCell)
				continue;

			bool isDeadend = CountBits(kvp.Value) == 1;
			Vector3 tileCenter = GridToWorld(cell);
			float spread = isDeadend ? 0.32f : 0.40f;
			float ox = rng.RandfRange(-spread, spread);
			float oz = rng.RandfRange(-spread, spread);

			if (isDeadend && CompassScene != null && rng.Randf() < DeadendCompassChance)
			{
				Vector3 desiredPos = new Vector3(tileCenter.X + ox, 0.14f, tileCenter.Z + oz);
				Node3D compass = CompassScene.Instantiate<Node3D>();
				compass.Name = $"DeadendCompass_{++compassCount}";
				compass.Position = desiredPos;
				compass.Rotation = new Vector3(0.0f, rng.RandfRange(0.0f, Mathf.Tau), 0.0f);
				RegisterSpawnedProp(compass, tileCenter, desiredPos, halfHeight: 0.015f, wallClearanceRadius: 0.08f, snapToFloorAndClearWalls: true);
				continue;
			}

			float sprayChance = isDeadend ? WorldSprayPaintChance * 1.8f : WorldSprayPaintChance;
			if (SprayPaintScene != null && rng.Randf() < sprayChance)
			{
				Vector3 desiredPos = new Vector3(tileCenter.X + ox, 0.18f, tileCenter.Z + oz);
				Node3D spray = SprayPaintScene.Instantiate<Node3D>();
				spray.Name = $"WorldSprayPaint_{++sprayCount}";
				spray.Position = desiredPos;
				bool onSide = rng.Randf() < 0.45f;
				spray.Rotation = new Vector3(0.0f, rng.RandfRange(0.0f, Mathf.Tau), onSide ? Mathf.DegToRad(90.0f) : 0.0f);
				if (spray is WallMarkerItem marker)
					marker.PaintColor = sprayPalette[rng.RandiRange(0, sprayPalette.Length - 1)];
				RegisterSpawnedProp(spray, tileCenter, desiredPos, halfHeight: onSide ? 0.036f : 0.10f, wallClearanceRadius: 0.10f, snapToFloorAndClearWalls: true);
				continue;
			}

			float chalkChance = isDeadend ? WorldChalkChance * 1.5f : WorldChalkChance;
			if (ChalkScene != null && rng.Randf() < chalkChance)
			{
				Vector3 desiredPos = new Vector3(tileCenter.X + ox, 0.14f, tileCenter.Z + oz);
				Node3D chalk = ChalkScene.Instantiate<Node3D>();
				chalk.Name = $"WorldChalk_{++chalkCount}";
				chalk.Position = desiredPos;
				chalk.Rotation = new Vector3(0.0f, rng.RandfRange(0.0f, Mathf.Tau), Mathf.DegToRad(90.0f));
				RegisterSpawnedProp(chalk, tileCenter, desiredPos, halfHeight: 0.016f, wallClearanceRadius: 0.08f, snapToFloorAndClearWalls: true);
			}
		}

		// Landmark rooms: occasional spray paint can and rare compass
		foreach (var lm in _placedLandmarks)
		{
			Vector3 landmarkCenter = GridToWorld(lm.Origin) + new Vector3(TileSize * 0.5f, 0.0f, TileSize * 0.5f);

			if (SprayPaintScene != null && rng.Randf() < LandmarkSprayPaintChance)
			{
				float angle = rng.RandfRange(0.0f, Mathf.Tau);
				float radius = rng.RandfRange(1.1f, 1.85f);
				Vector3 desiredPos = landmarkCenter + new Vector3(Mathf.Cos(angle) * radius, 0.18f, Mathf.Sin(angle) * radius);
				Node3D spray = SprayPaintScene.Instantiate<Node3D>();
				spray.Name = $"LandmarkSprayPaint_{++sprayCount}";
				spray.Position = desiredPos;
				spray.Rotation = new Vector3(0.0f, rng.RandfRange(0.0f, Mathf.Tau), 0.0f);
				if (spray is WallMarkerItem marker)
					marker.PaintColor = sprayPalette[rng.RandiRange(0, sprayPalette.Length - 1)];
				RegisterSpawnedProp(spray, landmarkCenter, desiredPos, halfHeight: 0.10f, wallClearanceRadius: 0.10f, snapToFloorAndClearWalls: true);
			}

			if (CompassScene != null && rng.Randf() < LandmarkCompassChance)
			{
				float angle = rng.RandfRange(0.0f, Mathf.Tau);
				float radius = rng.RandfRange(1.0f, 1.75f);
				Vector3 desiredPos = landmarkCenter + new Vector3(Mathf.Cos(angle) * radius, 0.14f, Mathf.Sin(angle) * radius);
				Node3D compass = CompassScene.Instantiate<Node3D>();
				compass.Name = $"LandmarkCompass_{++compassCount}";
				compass.Position = desiredPos;
				compass.Rotation = new Vector3(0.0f, rng.RandfRange(0.0f, Mathf.Tau), 0.0f);
				RegisterSpawnedProp(compass, landmarkCenter, desiredPos, halfHeight: 0.015f, wallClearanceRadius: 0.08f, snapToFloorAndClearWalls: true);
			}
		}
	}

	// Scatters occasional food rations and water bottles through corridors, dead-ends, and crawlspaces.
	private void SpawnWorldConsumables(Dictionary<Vector2I, DirMask> cells, RandomNumberGenerator rng)
	{
		int spawnedCount = 0;

		foreach (var kvp in cells)
		{
			Vector2I cell = kvp.Key;
			if (cell == SpawnCell)
				continue;

			// Dead ends and crawlspaces have a slightly higher supply chance to reward exploring tight spots
			float chance = WorldConsumableChance;
			if (CountBits(kvp.Value) == 1 || _crawlspaceCells.Contains(cell))
			{
				chance = Mathf.Min(0.45f, chance * 1.45f);
			}

			if (rng.Randf() >= chance)
				continue;

			float roll = rng.Randf();
			PackedScene scene;
			string prefix;
			float halfHeight;
			float wallClearance;
			if (BandageScene != null && (roll < 0.24f || (FoodConsumableScene == null && WaterConsumableScene == null)))
			{
				scene = BandageScene;
				prefix = "WorldBandage";
				halfHeight = 0.045f;
				wallClearance = 0.09f;
			}
			else if (WaterConsumableScene != null && (FoodConsumableScene == null || roll < 0.62f))
			{
				scene = WaterConsumableScene;
				prefix = "WorldWater";
				halfHeight = 0.11f;
				wallClearance = 0.09f;
			}
			else
			{
				scene = FoodConsumableScene;
				prefix = "WorldFood";
				halfHeight = 0.036f;
				wallClearance = 0.12f;
			}
			if (scene == null)
				continue;

			float spread = _crawlspaceCells.Contains(cell) ? 0.28f : (CountBits(kvp.Value) >= 3 ? 0.60f : 0.36f);
			Vector3 tileCenter = GridToWorld(cell);
			float ox = rng.RandfRange(-spread, spread);
			float oz = rng.RandfRange(-spread, spread);
			Vector3 desiredPos = new Vector3(tileCenter.X + ox, halfHeight + 0.12f, tileCenter.Z + oz);

			Node3D item = scene.Instantiate<Node3D>();
			item.Name = $"{prefix}_{++spawnedCount}";
			item.Position = desiredPos;
			item.Rotation = new Vector3(0.0f, rng.RandfRange(0.0f, Mathf.Tau), 0.0f);
			RegisterSpawnedProp(item, tileCenter, desiredPos, halfHeight, wallClearance, snapToFloorAndClearWalls: true);
		}
	}

	// Freezes newly spawned physics props until Jolt registers static GLB colliders, then snaps them
	// cleanly onto the floor and clear of corridor walls.
	private void RegisterSpawnedProp(
		Node3D item,
		Vector3 anchorLocalPos,
		Vector3 desiredLocalPos,
		float halfHeight,
		float wallClearanceRadius,
		bool snapToFloorAndClearWalls)
	{
		if (item is RigidBody3D rb)
		{
			rb.Freeze = true;
			rb.ContinuousCd = false;
			rb.LinearVelocity = Vector3.Zero;
			rb.AngularVelocity = Vector3.Zero;
			_trackedWorldProps.Add(rb);
		}

		_tilesRoot.AddChild(item);
		_pendingProps.Add(new PendingPropPlacement(
			item,
			anchorLocalPos,
			desiredLocalPos,
			halfHeight,
			wallClearanceRadius,
			snapToFloorAndClearWalls));
	}

	private void FinalizeSpawnedProps()
	{
		if (_pendingProps.Count == 0)
			return;

		PhysicsDirectSpaceState3D spaceState = GetWorld3D()?.DirectSpaceState;
		var excludeRids = new Godot.Collections.Array<Rid>();
		foreach (var prop in _pendingProps)
		{
			if (prop.Item is CollisionObject3D colObj && IsInstanceValid(colObj))
			{
				excludeRids.Add(colObj.GetRid());
			}
		}

		Node3D player = null;
		if (PlayerPath != null && !PlayerPath.IsEmpty)
		{
			player = GetNodeOrNull<Node3D>(PlayerPath);
		}
		player ??= GetParent()?.GetNodeOrNull<Node3D>("Player3d");
		if (player is CollisionObject3D playerCol && IsInstanceValid(playerCol))
		{
			excludeRids.Add(playerCol.GetRid());
		}

		foreach (var prop in _pendingProps)
		{
			if (prop.Item == null || !IsInstanceValid(prop.Item))
				continue;

			if (spaceState != null)
			{
				if (prop.SnapToFloorAndClearWalls)
				{
					Vector3 anchorWorld = GlobalPosition + prop.AnchorLocalPos;
					Vector3 desiredWorld = GlobalPosition + prop.DesiredLocalPos;
					if (TryFindSafeFloorPosition(
						spaceState,
						excludeRids,
						anchorWorld,
						desiredWorld,
						prop.HalfHeight,
						prop.WallClearanceRadius,
						out Vector3 safeWorld))
					{
						prop.Item.GlobalPosition = safeWorld;
					}
				}
				else
				{
					// Shelf/bed items: snap onto the exact top surface below them so they never clip through
					Vector3 curWorld = prop.Item.GlobalPosition;
					var downQuery = PhysicsRayQueryParameters3D.Create(
						curWorld + new Vector3(0.0f, 0.25f, 0.0f),
						curWorld + new Vector3(0.0f, -0.35f, 0.0f),
						1u,
						excludeRids);
					downQuery.CollideWithAreas = false;
					downQuery.CollideWithBodies = true;
					downQuery.HitFromInside = true;
					var downHit = spaceState.IntersectRay(downQuery);
					if (downHit.Count > 0)
					{
						Vector3 hitPos = (Vector3)downHit["position"];
						Vector3 hitNormal = (Vector3)downHit["normal"];
						if (hitNormal.Y >= 0.70f)
						{
							prop.Item.GlobalPosition = new Vector3(curWorld.X, hitPos.Y + prop.HalfHeight + 0.02f, curWorld.Z);
						}
					}
				}
			}

			if (prop.Item is RigidBody3D rb)
			{
				PhysicsServer3D.BodySetState(rb.GetRid(), PhysicsServer3D.BodyState.Transform, rb.GlobalTransform);
				rb.LinearVelocity = Vector3.Zero;
				rb.AngularVelocity = Vector3.Zero;
				rb.Freeze = false;
			}
		}

		_pendingProps.Clear();
		if (EnableSpatialChunks)
			RefreshChunksAndPropsImmediate();
		else
			UpdateChunkProps();
	}

	// Probes the desired XZ point, then tighter fallback offsets toward the guaranteed-walkable tile anchor,
	// verifying line-of-sight from the anchor, a flat static floor hit, and radial wall clearance.
	private static bool TryFindSafeFloorPosition(
		PhysicsDirectSpaceState3D spaceState,
		Godot.Collections.Array<Rid> excludeRids,
		Vector3 anchorWorld,
		Vector3 desiredWorld,
		float halfHeight,
		float wallClearanceRadius,
		out Vector3 safeWorldPos)
	{
		float anchorFloorY = anchorWorld.Y + 0.0625f;
		var anchorFloorQuery = PhysicsRayQueryParameters3D.Create(
			new Vector3(anchorWorld.X, anchorWorld.Y + 0.75f, anchorWorld.Z),
			new Vector3(anchorWorld.X, anchorWorld.Y - 0.50f, anchorWorld.Z),
			1u,
			excludeRids);
		anchorFloorQuery.CollideWithAreas = false;
		anchorFloorQuery.CollideWithBodies = true;
		anchorFloorQuery.HitFromInside = true;
		var anchorHit = spaceState.IntersectRay(anchorFloorQuery);
		if (anchorHit.Count > 0)
		{
			anchorFloorY = ((Vector3)anchorHit["position"]).Y;
		}

		Vector2 anchorXz = new Vector2(anchorWorld.X, anchorWorld.Z);
		Vector2 desiredXz = new Vector2(desiredWorld.X, desiredWorld.Z);
		Vector2 deltaXz = desiredXz - anchorXz;

		Vector2[] candidates =
		{
			desiredXz,
			anchorXz + deltaXz * 0.60f,
			anchorXz + deltaXz * 0.30f,
			anchorXz + new Vector2(0.22f, 0.0f),
			anchorXz + new Vector2(-0.22f, 0.0f),
			anchorXz + new Vector2(0.0f, 0.22f),
			anchorXz + new Vector2(0.0f, -0.22f),
			anchorXz
		};

		float losProbeY = anchorFloorY + Mathf.Max(0.18f, halfHeight + 0.12f);
		float wallClearance = wallClearanceRadius + 0.10f;

		for (int i = 0; i < candidates.Length; i++)
		{
			Vector2 cand = candidates[i];
			Vector2 toCand = cand - anchorXz;
			float dist = toCand.Length();

			// 1. Ensure the candidate is on the walkable side of walls (clear path from tile center)
			if (dist > 0.03f)
			{
				Vector2 dir = toCand / dist;
				Vector2 extended = cand + dir * (wallClearanceRadius + 0.08f);
				var losQuery = PhysicsRayQueryParameters3D.Create(
					new Vector3(anchorXz.X, losProbeY, anchorXz.Y),
					new Vector3(extended.X, losProbeY, extended.Y),
					1u,
					excludeRids);
				losQuery.CollideWithAreas = false;
				losQuery.CollideWithBodies = true;
				losQuery.HitFromInside = true;
				if (spaceState.IntersectRay(losQuery).Count > 0)
					continue;
			}

			// 2. Confirm a solid, flat floor directly underneath the candidate
			var floorQuery = PhysicsRayQueryParameters3D.Create(
				new Vector3(cand.X, anchorFloorY + 0.65f, cand.Y),
				new Vector3(cand.X, anchorFloorY - 0.55f, cand.Y),
				1u,
				excludeRids);
			floorQuery.CollideWithAreas = false;
			floorQuery.CollideWithBodies = true;
			floorQuery.HitFromInside = true;
			var floorHit = spaceState.IntersectRay(floorQuery);
			if (floorHit.Count == 0)
				continue;

			Vector3 hitPos = (Vector3)floorHit["position"];
			Vector3 hitNormal = (Vector3)floorHit["normal"];
			if (hitNormal.Y < 0.65f || Mathf.Abs(hitPos.Y - anchorFloorY) > 0.35f)
				continue;

			// 3. Check radial clearance around the item so it never clips into corridor walls or rubble
			float clearanceY = hitPos.Y + Mathf.Max(0.12f, halfHeight + 0.06f);
			if (i < candidates.Length - 1 && !HasWallClearance(spaceState, excludeRids, new Vector3(cand.X, clearanceY, cand.Y), wallClearance))
				continue;

			safeWorldPos = new Vector3(cand.X, hitPos.Y + halfHeight + 0.025f, cand.Y);
			return true;
		}

		safeWorldPos = new Vector3(anchorWorld.X, anchorFloorY + halfHeight + 0.025f, anchorWorld.Z);
		return true;
	}

	private static bool HasWallClearance(
		PhysicsDirectSpaceState3D spaceState,
		Godot.Collections.Array<Rid> excludeRids,
		Vector3 origin,
		float radius)
	{
		const float diag = 0.70710678f;
		Vector3[] dirs =
		{
			new Vector3(1.0f, 0.0f, 0.0f),
			new Vector3(-1.0f, 0.0f, 0.0f),
			new Vector3(0.0f, 0.0f, 1.0f),
			new Vector3(0.0f, 0.0f, -1.0f),
			new Vector3(diag, 0.0f, diag),
			new Vector3(-diag, 0.0f, diag),
			new Vector3(diag, 0.0f, -diag),
			new Vector3(-diag, 0.0f, -diag)
		};

		for (int i = 0; i < dirs.Length; i++)
		{
			var query = PhysicsRayQueryParameters3D.Create(origin, origin + dirs[i] * radius, 1u, excludeRids);
			query.CollideWithAreas = false;
			query.CollideWithBodies = true;
			query.HitFromInside = true;
			if (spaceState.IntersectRay(query).Count > 0)
				return false;
		}

		return true;
	}

	private void PlacePlayerAtSpawn()
	{
		Node3D player = null;
		if (PlayerPath != null && !PlayerPath.IsEmpty)
		{
			player = GetNodeOrNull<Node3D>(PlayerPath);
		}

		player ??= GetParent()?.GetNodeOrNull<Node3D>("Player3d");

		if (player == null)
		{
			GD.PushWarning("[CatacombGenerator] Could not find Player3d node to place inside catacomb.");
			return;
		}

		_cachedPlayer = player;
		Vector3 spawnWorldPos = GlobalPosition + GridToWorld(SpawnCell) + new Vector3(0.0f, PlayerSpawnHeight, 0.0f);
		if (player is Player3d playerController)
		{
			playerController.TeleportTo(spawnWorldPos);
		}
		else
		{
			player.GlobalPosition = spawnWorldPos;
		}

		RefreshChunksAndPropsImmediate();
	}

	private void BuildWalkableGraph(Dictionary<Vector2I, DirMask> cells, List<LandmarkEntrance> landmarkEntrances)
	{
		_walkableGraph.Clear();
		foreach (var kvp in cells)
		{
			_walkableGraph[kvp.Key] = kvp.Value;
		}

		foreach (var lm in _placedLandmarks)
		{
			Connect2x2LandmarkInterior(lm.Origin);
		}

		// Stitch every 2x2 landmark's exterior doorways into the corridor graph
		foreach (var entrance in landmarkEntrances)
		{
			if (_walkableGraph.ContainsKey(entrance.InsideCell) && _walkableGraph.ContainsKey(entrance.OutsideCell))
			{
				_walkableGraph[entrance.InsideCell] |= entrance.DirFromInside;
				_walkableGraph[entrance.OutsideCell] |= entrance.DirFromOutside;
			}
		}
	}

	private void Connect2x2LandmarkInterior(Vector2I origin)
	{
		Vector2I nw = origin;
		Vector2I ne = origin + new Vector2I(1, 0);
		Vector2I sw = origin + new Vector2I(0, 1);
		Vector2I se = origin + new Vector2I(1, 1);

		_walkableGraph[nw] = DirMask.East | DirMask.South;
		_walkableGraph[ne] = DirMask.West | DirMask.South;
		_walkableGraph[sw] = DirMask.East | DirMask.North;
		_walkableGraph[se] = DirMask.West | DirMask.North;
	}

	private void SpawnLandmarkNpcEntity(Vector2I landmarkOrigin, RandomNumberGenerator rng, int index = 1, NpcFaction faction = NpcFaction.None)
	{
		PackedScene sceneToSpawn = SurvivalNpcScene ?? LandmarkNpcScene;
		if (sceneToSpawn == null)
			return;

		if (faction == NpcFaction.None)
		{
			NpcFaction[] factions = { NpcFaction.Cultist, NpcFaction.Cataphile, NpcFaction.Police };
			faction = factions[rng.RandiRange(0, factions.Length - 1)];
		}

		Vector3 homePos = GetLandmarkCenterWorld(landmarkOrigin) + new Vector3(0.0f, 0.1f, 0.0f);
		int squadSize = faction switch
		{
			NpcFaction.Cultist => rng.RandiRange(2, 3),
			NpcFaction.Cataphile => rng.RandiRange(2, 3),
			NpcFaction.Police => 2,
			_ => 1
		};

		SpawnFactionSquad(sceneToSpawn, faction, homePos, squadSize, rng, $"Landmark_{index}_{faction}");
	}

	private void SpawnRoamingCataphileGroup(Dictionary<Vector2I, DirMask> cells, RandomNumberGenerator rng)
	{
		PackedScene sceneToSpawn = SurvivalNpcScene ?? LandmarkNpcScene;
		if (sceneToSpawn == null)
			return;

		Vector3 spawnWorld = GlobalPosition + GridToWorld(SpawnCell);
		var candidates = new List<Vector2I>();
		foreach (var kvp in cells)
		{
			Vector2I cell = kvp.Key;
			if (cell == SpawnCell || _crawlspaceCells.Contains(cell))
				continue;
			if (CountBits(kvp.Value) < 2)
				continue;

			Vector3 cellWorld = GlobalPosition + GridToWorld(cell);
			if (cellWorld.DistanceTo(spawnWorld) >= TileSize * 3.0f)
			{
				candidates.Add(cell);
			}
		}

		if (candidates.Count == 0)
			return;

		Vector2I chosenCell = candidates[rng.RandiRange(0, candidates.Count - 1)];
		Vector3 homePos = GlobalPosition + GridToWorld(chosenCell) + new Vector3(0.0f, 0.1f, 0.0f);
		SpawnFactionSquad(sceneToSpawn, NpcFaction.Cataphile, homePos, squadSize: 2, rng, "Roaming_Cataphile");
	}

	private void SpawnFactionSquad(PackedScene sceneToSpawn, NpcFaction faction, Vector3 homePos, int squadSize, RandomNumberGenerator rng, string namePrefix)
	{
		NpcSquad squad = NpcFactionCoordinator.CreateSquad(faction, homePos);
		NoiseInvestigator.NpcArchetype[] allArchetypes =
		{
			NoiseInvestigator.NpcArchetype.Stalker,
			NoiseInvestigator.NpcArchetype.Scavenger,
			NoiseInvestigator.NpcArchetype.Timid,
			NoiseInvestigator.NpcArchetype.Hunter
		};

		float spawnRadius = squadSize > 1 ? 0.85f : 0.0f;
		for (int i = 0; i < squadSize; i++)
		{
			NoiseInvestigator.NpcArchetype chosenArchetype = allArchetypes[rng.RandiRange(0, allArchetypes.Length - 1)];
			Node3D npc = sceneToSpawn.Instantiate<Node3D>();
			npc.Name = $"{namePrefix}_{chosenArchetype}_{i + 1}";

			float angle = (Mathf.Tau / Mathf.Max(1, squadSize)) * i;
			Vector3 memberOffset = new Vector3(Mathf.Cos(angle) * spawnRadius, 0.0f, Mathf.Sin(angle) * spawnRadius);
			Vector3 memberPos = homePos + memberOffset;
			npc.Position = memberPos - GlobalPosition;

			if (npc is NoiseInvestigator investigator)
			{
				// Set Faction, SquadId, and EnemyType before AddChild so _Ready() layers archetype on top of faction
				investigator.Faction = faction;
				investigator.SquadId = squad.SquadId;
				investigator.EnemyType = chosenArchetype;
				investigator.Initialize(this, homePos);
			}

			_tilesRoot.AddChild(npc);
		}
	}

	// Picks a random walkable tile in the catacombs for AI patrol and scavenging routes.
	// When includeCrawlspaces is true, low crawlspace tunnels are included so crouching/prone AI can forage them.
	public Vector3 GetRandomWalkablePoint(Vector3 avoidNear, float minDistance = 0.0f, bool includeCrawlspaces = false)
	{
		if (_walkableGraph.Count == 0)
			return avoidNear;

		var preferred = new List<Vector3>();
		var fallback = new List<Vector3>();
		float minDistSq = minDistance * minDistance;

		foreach (Vector2I cell in _walkableGraph.Keys)
		{
			if (!includeCrawlspaces && _crawlspaceCells.Contains(cell))
				continue;

			Vector3 worldPos = GlobalPosition + GridToWorld(cell);
			fallback.Add(worldPos);
			if (worldPos.DistanceSquaredTo(avoidNear) >= minDistSq)
			{
				preferred.Add(worldPos);
			}
		}

		var pool = preferred.Count > 0 ? preferred : fallback;
		if (pool.Count == 0)
			return avoidNear;

		var rng = new RandomNumberGenerator();
		rng.Randomize();
		return pool[rng.RandiRange(0, pool.Count - 1)];
	}

	// Picks a walkable corridor cell far away from threatWorld for fleeing NPCs.
	public Vector3 GetFleePointAwayFrom(Vector3 fromWorld, Vector3 threatWorld, float minDistance = 10.0f, bool includeCrawlspaces = true)
	{
		if (_walkableGraph.Count == 0)
			return fromWorld;

		Vector3 awayDir = fromWorld - threatWorld;
		awayDir.Y = 0.0f;
		if (awayDir.LengthSquared() > 0.001f)
			awayDir = awayDir.Normalized();

		var scored = new List<(Vector3 Pos, float Score)>();
		foreach (Vector2I cell in _walkableGraph.Keys)
		{
			if (!includeCrawlspaces && _crawlspaceCells.Contains(cell))
				continue;

			Vector3 worldPos = GlobalPosition + GridToWorld(cell);
			float distThreat = worldPos.DistanceTo(threatWorld);
			float distSelf = worldPos.DistanceTo(fromWorld);
			if (distSelf < 2.5f)
				continue;

			Vector3 toCell = worldPos - fromWorld;
			toCell.Y = 0.0f;
			float dirBonus = (awayDir.LengthSquared() > 0.001f && toCell.LengthSquared() > 0.001f)
				? toCell.Normalized().Dot(awayDir) * 6.0f
				: 0.0f;
			float score = distThreat + dirBonus + (distThreat >= minDistance ? 4.0f : 0.0f);
			scored.Add((worldPos, score));
		}

		if (scored.Count == 0)
			return fromWorld;

		scored.Sort((a, b) => b.Score.CompareTo(a.Score));
		int topCount = Mathf.Min(4, scored.Count);
		var rng = new RandomNumberGenerator();
		rng.Randomize();
		return scored[rng.RandiRange(0, topCount - 1)].Pos;
	}

	// Picks a sheltered hiding spot (crawlspaces, dead-ends, or dark L-corners) away from threatWorld
	// and tucks the target point into a closed-wall corner inside that tile.
	public Vector3 GetHidingSpotAwayFrom(Vector3 fromWorld, Vector3 threatWorld, float minThreatDistance = 4.5f, float maxSearchDistance = 22.0f)
	{
		if (_walkableGraph.Count == 0)
			return fromWorld;

		Vector3 awayDir = fromWorld - threatWorld;
		awayDir.Y = 0.0f;
		if (awayDir.LengthSquared() > 0.001f)
			awayDir = awayDir.Normalized();

		var scored = new List<(Vector3 Pos, float Score)>();
		foreach (var kvp in _walkableGraph)
		{
			Vector2I cell = kvp.Key;
			DirMask mask = kvp.Value;
			Vector3 cellCenter = GlobalPosition + GridToWorld(cell);

			float distThreat = cellCenter.DistanceTo(threatWorld);
			float distSelf = cellCenter.DistanceTo(fromWorld);
			if (distThreat < 2.5f || distSelf > maxSearchDistance)
				continue;

			bool isCrawlspace = _crawlspaceCells.Contains(cell);
			int openings = CountBits(mask);
			bool isDeadEnd = openings == 1;
			bool isStraight = mask == (DirMask.North | DirMask.South) || mask == (DirMask.East | DirMask.West);
			bool isCorner = openings == 2 && !isStraight;

			float shelterBonus = 0.0f;
			if (isCrawlspace)
				shelterBonus += 14.0f;
			if (isDeadEnd)
				shelterBonus += 11.0f;
			else if (isCorner)
				shelterBonus += 6.5f;
			else if (openings == 2)
				shelterBonus += 1.5f;
			else if (openings >= 3)
				shelterBonus -= 2.0f;

			Vector3 toCell = cellCenter - fromWorld;
			toCell.Y = 0.0f;
			float dirBonus = (awayDir.LengthSquared() > 0.001f && toCell.LengthSquared() > 0.001f)
				? toCell.Normalized().Dot(awayDir) * 3.5f
				: 0.0f;

			float distanceScore = Mathf.Min(distThreat, 18.0f) * 0.9f
				+ (distThreat >= minThreatDistance ? 4.5f : -5.0f)
				- distSelf * 0.45f;

			Vector3 tuckedPos = ComputeDarkCornerOffset(cellCenter, mask, threatWorld, isCrawlspace);
			scored.Add((tuckedPos, shelterBonus + distanceScore + dirBonus));
		}

		if (scored.Count == 0)
			return GetFleePointAwayFrom(fromWorld, threatWorld, minThreatDistance, includeCrawlspaces: true);

		scored.Sort((a, b) => b.Score.CompareTo(a.Score));
		int topCount = Mathf.Min(3, scored.Count);
		var rng = new RandomNumberGenerator();
		rng.Randomize();
		return scored[rng.RandiRange(0, topCount - 1)].Pos;
	}

	private Vector3 ComputeDarkCornerOffset(Vector3 cellCenter, DirMask openMask, Vector3 threatWorld, bool isCrawlspace)
	{
		bool northClosed = (openMask & DirMask.North) == 0;
		bool southClosed = (openMask & DirMask.South) == 0;
		bool eastClosed = (openMask & DirMask.East) == 0;
		bool westClosed = (openMask & DirMask.West) == 0;

		float ox = 0.0f;
		if (westClosed && !eastClosed)
			ox = -1.0f;
		else if (eastClosed && !westClosed)
			ox = 1.0f;
		else if (westClosed && eastClosed)
			ox = threatWorld.X > cellCenter.X ? -1.0f : 1.0f;

		float oz = 0.0f;
		if (northClosed && !southClosed)
			oz = -1.0f;
		else if (southClosed && !northClosed)
			oz = 1.0f;
		else if (northClosed && southClosed)
			oz = threatWorld.Z > cellCenter.Z ? -1.0f : 1.0f;

		float tuckDist = isCrawlspace ? TileSize * 0.14f : TileSize * 0.27f;
		return cellCenter + new Vector3(ox * tuckDist, 0.0f, oz * tuckDist);
	}

	public Vector3 GetLandmarkCenterWorld()
	{
		return GetLandmarkCenterWorld(LandmarkOrigin);
	}

	public Vector3 GetLandmarkCenterWorld(Vector2I origin)
	{
		return GlobalPosition + GridToWorld(origin) + new Vector3(TileSize * 0.5f, 0.0f, TileSize * 0.5f);
	}

	public Vector2I WorldToGrid(Vector3 worldPos)
	{
		Vector3 local = worldPos - GlobalPosition;
		int gx = Mathf.RoundToInt(local.X / TileSize) + SpawnCell.X;
		int gy = Mathf.RoundToInt(local.Z / TileSize) + SpawnCell.Y;
		return new Vector2I(gx, gy);
	}

	public Vector3 GetCellCenterWorld(Vector3 worldPos)
	{
		Vector2I cell = FindNearestWalkableCell(WorldToGrid(worldPos));
		return GlobalPosition + GridToWorld(cell);
	}

	// Picks up to maxPoints nearby walkable corridor cells within maxTileSteps of centerWorld
	// so the NPC can actively sweep adjacent hallways after reaching a disturbance.
	// When preferredDir is non-zero, cells lying forward along that travel direction are prioritized first.
	public List<Vector3> GetNearbySearchPoints(Vector3 centerWorld, int maxPoints, int maxTileSteps = 2, Vector3 preferredDir = default, bool includeCrawlspaces = false)
	{
		var results = new List<Vector3>();
		if (_walkableGraph.Count == 0 || maxPoints <= 0)
			return results;

		Vector2I originCell = FindNearestWalkableCell(WorldToGrid(centerWorld));
		var queue = new Queue<(Vector2I Cell, int Depth)>();
		var visited = new HashSet<Vector2I> { originCell };
		var candidates = new List<(Vector2I Cell, int Depth)>();
		queue.Enqueue((originCell, 0));

		while (queue.Count > 0)
		{
			var (curr, depth) = queue.Dequeue();
			if (depth >= maxTileSteps)
				continue;

			DirMask mask = _walkableGraph[curr];
			foreach (var d in Directions)
			{
				if ((mask & d.Dir) == 0)
					continue;

				Vector2I next = curr + d.Offset;
				if (!_walkableGraph.ContainsKey(next) || visited.Contains(next) || (!includeCrawlspaces && _crawlspaceCells.Contains(next)))
					continue;

				visited.Add(next);
				candidates.Add((next, depth + 1));
				queue.Enqueue((next, depth + 1));
			}
		}

		if (candidates.Count == 0)
			return results;

		var rng = new RandomNumberGenerator();
		rng.Randomize();

		Vector2 pref2D = new Vector2(preferredDir.X, preferredDir.Z);
		if (pref2D.LengthSquared() > 0.0025f)
		{
			pref2D = pref2D.Normalized();
			Vector3 originWorld = GlobalPosition + GridToWorld(originCell);
			var scored = new List<(Vector2I Cell, float Score)>(candidates.Count);

			for (int i = 0; i < candidates.Count; i++)
			{
				Vector3 cellWorld = GlobalPosition + GridToWorld(candidates[i].Cell);
				Vector2 toCell = new Vector2(cellWorld.X - originWorld.X, cellWorld.Z - originWorld.Z);
				float alignment = toCell.LengthSquared() > 0.0001f ? toCell.Normalized().Dot(pref2D) : 0.0f;
				// Favor cells in the player's escape direction first; slight jitter breaks symmetric ties naturally
				float jitter = rng.RandfRange(-0.12f, 0.12f);
				float score = alignment + jitter;
				scored.Add((candidates[i].Cell, score));
			}

			scored.Sort((a, b) => b.Score.CompareTo(a.Score));

			int count = Mathf.Min(maxPoints, scored.Count);
			for (int i = 0; i < count; i++)
			{
				results.Add(GlobalPosition + GridToWorld(scored[i].Cell));
			}
			return results;
		}

		for (int i = candidates.Count - 1; i > 0; i--)
		{
			int j = rng.RandiRange(0, i);
			(candidates[i], candidates[j]) = (candidates[j], candidates[i]);
		}

		int randomCount = Mathf.Min(maxPoints, candidates.Count);
		for (int i = 0; i < randomCount; i++)
		{
			results.Add(GlobalPosition + GridToWorld(candidates[i].Cell));
		}
		return results;
	}

	public bool IsCrawlspaceCell(Vector2I cell) => _crawlspaceCells.Contains(cell);

	public bool IsCrawlspaceWorldPos(Vector3 worldPos) => _crawlspaceCells.Contains(WorldToGrid(worldPos));

	// Shortest corridor waypoint path between two world positions using BFS over the generated tile graph.
	// When allowCrawlspaces is true, routes straight through crawlspaces for faster chases/scavenging;
	// otherwise prefers standing-height corridors and falls back to crawlspaces if no standing route exists.
	public List<Vector3> FindCorridorPath(Vector3 fromWorld, Vector3 toWorld, bool allowCrawlspaces = false)
	{
		var waypoints = new List<Vector3>();
		if (_walkableGraph.Count == 0)
			return waypoints;

		Vector2I startCell = FindNearestWalkableCell(WorldToGrid(fromWorld));
		Vector2I goalCell = FindNearestWalkableCell(WorldToGrid(toWorld));

		// Pull the final target slightly inward from tile edges so wall-adjacent sounds/light splashes stay reachable
		Vector3 goalCenter = GlobalPosition + GridToWorld(goalCell);
		Vector3 clampedGoal = ClampPointInsideCell(new Vector3(toWorld.X, GlobalPosition.Y, toWorld.Z), goalCenter);

		if (startCell == goalCell)
		{
			waypoints.Add(clampedGoal);
			return waypoints;
		}

		Dictionary<Vector2I, Vector2I> cameFrom;
		if (allowCrawlspaces)
		{
			if (!RunCorridorBfs(startCell, goalCell, avoidCrawlspaces: false, out cameFrom))
				return waypoints;
		}
		else if (!RunCorridorBfs(startCell, goalCell, avoidCrawlspaces: true, out cameFrom) &&
			!RunCorridorBfs(startCell, goalCell, avoidCrawlspaces: false, out cameFrom))
		{
			return waypoints;
		}

		// Full cell sequence from startCell -> ... -> goalCell
		var cellPath = new List<Vector2I>();
		Vector2I step = goalCell;
		while (step != startCell)
		{
			cellPath.Add(step);
			step = cameFrom[step];
		}
		cellPath.Add(startCell);
		cellPath.Reverse();

		// If the NPC is off-axis inside startCell (e.g. near a wall or inside the 2x2 landmark room),
		// align to startCell's center first so it enters the first doorway straight instead of clipping the jamb.
		Vector3 startCenter = GlobalPosition + GridToWorld(cellPath[0]);
		Vector3 nextCenter = GlobalPosition + GridToWorld(cellPath[1]);
		Vector2 segDir = new Vector2(nextCenter.X - startCenter.X, nextCenter.Z - startCenter.Z).Normalized();
		Vector2 fromOffset = new Vector2(fromWorld.X - startCenter.X, fromWorld.Z - startCenter.Z);
		float alongAxis = fromOffset.Dot(segDir);
		float perpDist = Mathf.Abs(fromOffset.X * segDir.Y - fromOffset.Y * segDir.X);
		if (perpDist > 0.26f || alongAxis < -0.25f)
		{
			waypoints.Add(startCenter);
		}

		// Keep every turn-cell center (where corridor direction changes) plus goalCell's center.
		// Straight runs collapse into a single clean segment while every 90-degree corner stays centered.
		for (int i = 1; i < cellPath.Count - 1; i++)
		{
			Vector2I prevDir = cellPath[i] - cellPath[i - 1];
			Vector2I nextDir = cellPath[i + 1] - cellPath[i];
			if (prevDir != nextDir)
			{
				waypoints.Add(GlobalPosition + GridToWorld(cellPath[i]));
			}
		}

		// Always pass through goalCell's center before angling toward an off-center final target
		waypoints.Add(goalCenter);
		if (goalCenter.DistanceTo(clampedGoal) > 0.35f)
		{
			waypoints.Add(clampedGoal);
		}

		return waypoints;
	}

	private bool RunCorridorBfs(Vector2I startCell, Vector2I goalCell, bool avoidCrawlspaces, out Dictionary<Vector2I, Vector2I> cameFrom)
	{
		var queue = new Queue<Vector2I>();
		cameFrom = new Dictionary<Vector2I, Vector2I>();
		var visited = new HashSet<Vector2I> { startCell };
		queue.Enqueue(startCell);

		while (queue.Count > 0)
		{
			Vector2I curr = queue.Dequeue();
			if (curr == goalCell)
				return true;

			DirMask mask = _walkableGraph[curr];
			foreach (var d in Directions)
			{
				if ((mask & d.Dir) == 0)
					continue;

				Vector2I next = curr + d.Offset;
				if (!_walkableGraph.ContainsKey(next) || visited.Contains(next))
					continue;
				if (avoidCrawlspaces && next != goalCell && _crawlspaceCells.Contains(next))
					continue;

				visited.Add(next);
				cameFrom[next] = curr;
				queue.Enqueue(next);
			}
		}

		return false;
	}

	private Vector3 ClampPointInsideCell(Vector3 worldPoint, Vector3 cellCenter)
	{
		float maxOffset = TileSize * 0.34f;
		float dx = Mathf.Clamp(worldPoint.X - cellCenter.X, -maxOffset, maxOffset);
		float dz = Mathf.Clamp(worldPoint.Z - cellCenter.Z, -maxOffset, maxOffset);
		return new Vector3(cellCenter.X + dx, cellCenter.Y, cellCenter.Z + dz);
	}

	private Vector2I FindNearestWalkableCell(Vector2I desired)
	{
		if (_walkableGraph.ContainsKey(desired))
			return desired;

		Vector2I best = SpawnCell;
		int bestDistSq = int.MaxValue;
		foreach (Vector2I cell in _walkableGraph.Keys)
		{
			int dx = cell.X - desired.X;
			int dy = cell.Y - desired.Y;
			int distSq = dx * dx + dy * dy;
			if (distSq < bestDistSq)
			{
				bestDistSq = distSq;
				best = cell;
			}
		}
		return best;
	}

	// Keeps SpawnCell centered at world (0, 0, 0) so coordinates stay small and float-precise
	public Vector3 GridToWorld(Vector2I gridPos)
	{
		float x = (gridPos.X - SpawnCell.X) * TileSize;
		float z = (gridPos.Y - SpawnCell.Y) * TileSize;
		return new Vector3(x, 0.0f, z);
	}

	private void LoadDefaultPiecesIfUnset()
	{
		StraightPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombStraight.glb");
		StraightCrawlspacePiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombStraightCrawlspace.glb");
		LPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombL.glb");
		LRoomPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombLRoom.glb");
		LCrawlspacePiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombLCrawlspace.glb");
		TPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombTCenter.glb");
		TRoomPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombTRoom.glb");
		TCrawlspacePiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombTCrawlspace.glb");
		XPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombX.glb");
		BigRoomPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombBigroom.glb");
		BigLandmarkRoomPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombBigLandmarkRoom.glb");
		BigLandmarkSurvivalRoomPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombsBigLandmarkSurvivalroom.glb");

		LeftLDeadendPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombLeftLDeadend.glb");
		LeftLRoomDeadendPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombLeftLRoomDeadend.glb");
		RightLDeadendPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombsRightLDeadend.glb");
		RightLRoomDeadendPiece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombsRightLRoomDeadend.glb");
		TDeadend1Piece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombTDeadend1.glb");
		TDeadend2Piece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombTDeadend2.glb");
		TDeadend3Piece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombTDeadend3.glb");
		TDeadend4Piece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombTDeadend4.glb");
		TDeadend5Piece ??= GD.Load<PackedScene>("res://Assets/3d/ProceduralPieces/CatacombsTDeadend5.glb");

		FlashlightScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/flashlight.tscn");
		TinCanScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/tin_can.tscn");
		FoodConsumableScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/food_ration.tscn");
		WaterConsumableScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/water_bottle.tscn");
		BandageScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/bandage.tscn");
		OilLanternScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/oil_lantern.tscn");
		BatteryScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/battery.tscn");
		OilCanisterScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/oil_canister.tscn");
		KnifeScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/knife.tscn");
		ChalkScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/chalk.tscn");
		SprayPaintScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/spray_paint.tscn");
		CompassScene ??= GD.Load<PackedScene>("res://Scenes/Entity/Items/compass.tscn");
		LandmarkNpcScene ??= GD.Load<PackedScene>("res://Scenes/Entity/NPC/noise_investigator.tscn");
		SurvivalNpcScene ??= GD.Load<PackedScene>("res://Scenes/Entity/NPC/survival_investigator.tscn");
	}

	// Modular GLB corridors are hollow single-sided shells, so force double-sided shadow casting
	// on every wall mesh to stop NPC and player spotlights from bleeding through adjacent walls.
	private static void EnableDoubleSidedShadows(Node root)
	{
		if (root is GeometryInstance3D geom)
		{
			geom.CastShadow = GeometryInstance3D.ShadowCastingSetting.DoubleSided;
		}

		int childCount = root.GetChildCount();
		for (int i = 0; i < childCount; i++)
		{
			EnableDoubleSidedShadows(root.GetChild(i));
		}
	}

	// Attaches a lightweight cached closed-wall quad occluder (4-12 triangles per tile) instead of
	// rasterizing thousands of raw GLB triangles on the CPU occlusion buffer.
	private void AttachTileWallOccluder(Node3D tileInstance, DirMask openMask, int rotSteps)
	{
		if (!EnableOcclusionCulling || tileInstance == null)
			return;

		if (!_tileWallOccluderCache.TryGetValue(openMask, out ArrayOccluder3D occluder))
		{
			occluder = BuildClosedWallOccluder(openMask);
			_tileWallOccluderCache[openMask] = occluder;
		}

		if (occluder == null)
			return;

		// Counter-rotate by the tile's Y rotation so world-aligned openMask walls stay exact
		tileInstance.AddChild(new OccluderInstance3D
		{
			Name = "TileWallOccluder",
			Occluder = occluder,
			Rotation = new Vector3(0.0f, -rotSteps * Mathf.Pi * 0.5f, 0.0f)
		});
	}

	private void AttachLandmarkOccluder(Node3D landmarkPivot)
	{
		if (!EnableOcclusionCulling || landmarkPivot == null)
			return;

		_landmarkWallOccluder ??= BuildLandmarkWallOccluder();
		if (_landmarkWallOccluder == null)
			return;

		landmarkPivot.AddChild(new OccluderInstance3D
		{
			Name = "LandmarkWallOccluder",
			Occluder = _landmarkWallOccluder
		});
	}

	private ArrayOccluder3D BuildClosedWallOccluder(DirMask openMask)
	{
		var vertices = new List<Vector3>(16);
		var indices = new List<int>(48);

		float halfW = TileSize * 0.5f - 0.14f;
		float wallPos = TileSize * 0.5f - 0.10f;
		const float yMin = 0.05f;
		const float yMax = 2.25f;

		if ((openMask & DirMask.North) == 0)
			AddDoubleSidedWallQuad(vertices, indices, new Vector3(-halfW, yMin, -wallPos), new Vector3(halfW, yMin, -wallPos), yMax);
		if ((openMask & DirMask.South) == 0)
			AddDoubleSidedWallQuad(vertices, indices, new Vector3(-halfW, yMin, wallPos), new Vector3(halfW, yMin, wallPos), yMax);
		if ((openMask & DirMask.East) == 0)
			AddDoubleSidedWallQuad(vertices, indices, new Vector3(wallPos, yMin, -halfW), new Vector3(wallPos, yMin, halfW), yMax);
		if ((openMask & DirMask.West) == 0)
			AddDoubleSidedWallQuad(vertices, indices, new Vector3(-wallPos, yMin, -halfW), new Vector3(-wallPos, yMin, halfW), yMax);

		if (vertices.Count == 0)
			return null;

		var occluder = new ArrayOccluder3D();
		occluder.SetArrays(vertices.ToArray(), indices.ToArray());
		return occluder;
	}

	// 2x2 landmark exterior walls in pivot-local space (rot=0): open at NW West and NE North, closed on all 6 other edges.
	private ArrayOccluder3D BuildLandmarkWallOccluder()
	{
		var vertices = new List<Vector3>(24);
		var indices = new List<int>(72);

		float halfTile = TileSize * 0.5f;
		float outer = TileSize - 0.10f;
		float halfSeg = TileSize * 0.5f - 0.14f;
		const float yMin = 0.05f;
		const float yMax = 2.35f;

		// NW (0,0) North wall
		AddDoubleSidedWallQuad(vertices, indices, new Vector3(-halfTile - halfSeg, yMin, -outer), new Vector3(-halfTile + halfSeg, yMin, -outer), yMax);
		// NE (1,0) East wall
		AddDoubleSidedWallQuad(vertices, indices, new Vector3(outer, yMin, -halfTile - halfSeg), new Vector3(outer, yMin, -halfTile + halfSeg), yMax);
		// SE (1,1) East wall
		AddDoubleSidedWallQuad(vertices, indices, new Vector3(outer, yMin, halfTile - halfSeg), new Vector3(outer, yMin, halfTile + halfSeg), yMax);
		// SE (1,1) South wall
		AddDoubleSidedWallQuad(vertices, indices, new Vector3(halfTile - halfSeg, yMin, outer), new Vector3(halfTile + halfSeg, yMin, outer), yMax);
		// SW (0,1) South wall
		AddDoubleSidedWallQuad(vertices, indices, new Vector3(-halfTile - halfSeg, yMin, outer), new Vector3(-halfTile + halfSeg, yMin, outer), yMax);
		// SW (0,1) West wall
		AddDoubleSidedWallQuad(vertices, indices, new Vector3(-outer, yMin, halfTile - halfSeg), new Vector3(-outer, yMin, halfTile + halfSeg), yMax);

		var occluder = new ArrayOccluder3D();
		occluder.SetArrays(vertices.ToArray(), indices.ToArray());
		return occluder;
	}

	private static void AddDoubleSidedWallQuad(List<Vector3> vertices, List<int> indices, Vector3 bottomA, Vector3 bottomB, float yMax)
	{
		int b = vertices.Count;
		vertices.Add(bottomA);
		vertices.Add(bottomB);
		vertices.Add(new Vector3(bottomB.X, yMax, bottomB.Z));
		vertices.Add(new Vector3(bottomA.X, yMax, bottomA.Z));

		// Front face
		indices.Add(b);
		indices.Add(b + 1);
		indices.Add(b + 2);
		indices.Add(b);
		indices.Add(b + 2);
		indices.Add(b + 3);
		// Back face so occlusion works from both sides of the corridor wall
		indices.Add(b);
		indices.Add(b + 2);
		indices.Add(b + 1);
		indices.Add(b);
		indices.Add(b + 3);
		indices.Add(b + 2);
	}

	public Vector2I GridToChunk(Vector2I gridPos)
	{
		int size = Mathf.Max(1, ChunkSizeInTiles);
		int cx = Mathf.FloorToInt((float)gridPos.X / size);
		int cy = Mathf.FloorToInt((float)gridPos.Y / size);
		return new Vector2I(cx, cy);
	}

	public bool IsChunkLoaded(Vector2I chunkCoord) => !EnableSpatialChunks || _loadedChunks.Contains(chunkCoord);

	public bool IsWorldPosInLoadedChunk(Vector3 worldPos) => IsChunkLoaded(GridToChunk(WorldToGrid(worldPos)));

	public int GetChunkDistanceFromPlayer(Vector3 worldPos)
	{
		Node3D player = ResolvePlayerNode();
		if (player == null)
			return 0;

		Vector2I playerChunk = _hasPlayerChunk
			? _lastPlayerChunk
			: GridToChunk(WorldToGrid(player.GlobalPosition));
		Vector2I posChunk = GridToChunk(WorldToGrid(worldPos));
		return Mathf.Max(Mathf.Abs(posChunk.X - playerChunk.X), Mathf.Abs(posChunk.Y - playerChunk.Y));
	}

	private Node3D GetOrCreateChunkRoot(Vector2I chunkCoord)
	{
		if (!_chunkRoots.TryGetValue(chunkCoord, out Node3D chunkRoot) || !IsInstanceValid(chunkRoot))
		{
			chunkRoot = new Node3D { Name = $"Chunk_{chunkCoord.X}_{chunkCoord.Y}" };
			_tilesRoot.AddChild(chunkRoot);
			_chunkRoots[chunkCoord] = chunkRoot;
		}
		return chunkRoot;
	}

	private Node3D ResolvePlayerNode()
	{
		if (_cachedPlayer != null && IsInstanceValid(_cachedPlayer))
			return _cachedPlayer;

		if (PlayerPath != null && !PlayerPath.IsEmpty)
			_cachedPlayer = GetNodeOrNull<Node3D>(PlayerPath);

		_cachedPlayer ??= GetParent()?.GetNodeOrNull<Node3D>("Player3d");
		return _cachedPlayer;
	}

	private void RefreshChunksAndPropsImmediate()
	{
		if (!EnableSpatialChunks || _chunkRoots.Count == 0)
			return;

		Node3D player = ResolvePlayerNode();
		Vector2I centerChunk = player != null
			? GridToChunk(WorldToGrid(player.GlobalPosition))
			: GridToChunk(SpawnCell);

		_lastPlayerChunk = centerChunk;
		_hasPlayerChunk = true;
		_chunkPropRefreshTimer = ChunkPropRefreshInterval;
		UpdateLoadedChunks(centerChunk);
		if (_pendingPropPhysicsFrames <= 0)
		{
			UpdateChunkProps();
		}
	}

	private void UpdateSpatialChunks(float dt)
	{
		Node3D player = ResolvePlayerNode();
		if (player == null)
			return;

		Vector2I playerChunk = GridToChunk(WorldToGrid(player.GlobalPosition));
		if (!_hasPlayerChunk || playerChunk != _lastPlayerChunk)
		{
			_lastPlayerChunk = playerChunk;
			_hasPlayerChunk = true;
			_chunkPropRefreshTimer = ChunkPropRefreshInterval;
			UpdateLoadedChunks(playerChunk);
			UpdateChunkProps();
			return;
		}

		_chunkPropRefreshTimer -= dt;
		if (_chunkPropRefreshTimer <= 0.0f)
		{
			_chunkPropRefreshTimer = ChunkPropRefreshInterval;
			UpdateChunkProps();
		}
	}

	private void UpdateLoadedChunks(Vector2I centerChunk)
	{
		_loadedChunks.Clear();
		int radius = Mathf.Max(1, ChunkLoadDistance);

		foreach (var kvp in _chunkRoots)
		{
			Vector2I coord = kvp.Key;
			Node3D chunkRoot = kvp.Value;
			bool loaded = Mathf.Abs(coord.X - centerChunk.X) <= radius && Mathf.Abs(coord.Y - centerChunk.Y) <= radius;
			if (loaded)
				_loadedChunks.Add(coord);

			if (IsInstanceValid(chunkRoot) && chunkRoot.Visible != loaded)
			{
				// Toggling visibility culls distant meshes, lights, and occluders while keeping static colliders
				// active so distant patrolling NPCs never fall through unloaded floors.
				chunkRoot.Visible = loaded;
			}
		}
	}

	// Enables Continuous CD (and active simulation/visibility) only on loose world props inside loaded chunks,
	// skipping player-held, chest-slot, satchel-stowed, or NPC-carried items.
	private void UpdateChunkProps()
	{
		if (_trackedWorldProps.Count == 0)
			return;

		Player3d player3d = ResolvePlayerNode() as Player3d;
		RigidBody3D heldBody = player3d?.HeldBody;
		RigidBody3D chestItem = player3d?.ChestItem;

		for (int i = _trackedWorldProps.Count - 1; i >= 0; i--)
		{
			RigidBody3D rb = _trackedWorldProps[i];
			if (rb == null || !IsInstanceValid(rb))
			{
				_trackedWorldProps.RemoveAt(i);
				_chunkFrozenProps.Remove(rb);
				continue;
			}

			if (rb == heldBody || rb == chestItem)
			{
				if (!rb.ContinuousCd)
					rb.ContinuousCd = true;
				_chunkFrozenProps.Remove(rb);
				continue;
			}

			// Skip stowed (satchel) or NPC-carried items that are no longer loose under _tilesRoot
			if (rb.GetParent() != _tilesRoot || rb.CollisionLayer == 0)
			{
				_chunkFrozenProps.Remove(rb);
				continue;
			}

			bool inLoadedChunk = IsChunkLoaded(GridToChunk(WorldToGrid(rb.GlobalPosition)));
			if (inLoadedChunk)
			{
				if (!rb.ContinuousCd)
					rb.ContinuousCd = true;
				if (!rb.Visible)
					rb.Visible = true;
				if (_chunkFrozenProps.Remove(rb))
				{
					rb.LinearVelocity = Vector3.Zero;
					rb.AngularVelocity = Vector3.Zero;
					rb.Freeze = false;
				}
			}
			else
			{
				if (rb.ContinuousCd)
					rb.ContinuousCd = false;
				if (rb.Visible)
					rb.Visible = false;
				if (!rb.Freeze)
				{
					rb.LinearVelocity = Vector3.Zero;
					rb.AngularVelocity = Vector3.Zero;
					rb.Freeze = true;
					_chunkFrozenProps.Add(rb);
				}
			}
		}
	}

	private static bool IsInBounds(Vector2I p, int width, int height)
		=> p.X >= 0 && p.X < width && p.Y >= 0 && p.Y < height;

	private static Vector2I DirToOffset(DirMask dir) => dir switch
	{
		DirMask.North => new Vector2I(0, -1),
		DirMask.East => new Vector2I(1, 0),
		DirMask.South => new Vector2I(0, 1),
		DirMask.West => new Vector2I(-1, 0),
		_ => Vector2I.Zero
	};

	private static int FindRotationSteps(DirMask baseMask, DirMask targetMask)
	{
		for (int steps = 0; steps < 4; steps++)
		{
			if (RotateMaskCcw(baseMask, steps) == targetMask)
				return steps;
		}
		return 0;
	}

	// Rotating +90 deg around Godot's +Y axis maps North(-Z) -> West(-X) -> South(+Z) -> East(+X)
	private static DirMask RotateMaskCcw(DirMask mask, int steps)
	{
		DirMask current = mask;
		for (int i = 0; i < (steps & 3); i++)
		{
			DirMask next = DirMask.None;
			if ((current & DirMask.North) != 0) next |= DirMask.West;
			if ((current & DirMask.West) != 0)  next |= DirMask.South;
			if ((current & DirMask.South) != 0) next |= DirMask.East;
			if ((current & DirMask.East) != 0)  next |= DirMask.North;
			current = next;
		}
		return current;
	}

	private static DirMask GetOpposite(DirMask dir) => dir switch
	{
		DirMask.North => DirMask.South,
		DirMask.South => DirMask.North,
		DirMask.East => DirMask.West,
		DirMask.West => DirMask.East,
		_ => DirMask.None
	};

	private static int CountBits(DirMask mask)
	{
		int v = (int)mask;
		int count = 0;
		while (v != 0)
		{
			count += v & 1;
			v >>= 1;
		}
		return count;
	}
}
