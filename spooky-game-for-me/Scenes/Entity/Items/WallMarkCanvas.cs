using Godot;
using System;
using System.Collections.Generic;

// Manages crisp, pixelated wall drawings (chalk and spray paint) across the catacombs.
// Surfaces are partitioned into world-aligned planar patches backed by low-resolution ImageTextures
// with Nearest filtering so every stroke stays sharp, chunky, and dynamically lit by flashlights/lanterns.
public partial class WallMarkCanvas : Node3D
{
	public static WallMarkCanvas Instance { get; private set; }

	// 0.80m patch at 32x32 px => 2.5cm per pixel (distinctly pixelated yet readable for arrows/words)
	public const float PatchWorldSize = 0.80f;
	public const int PatchResolution = 32;
	private const float SurfaceOffset = 0.012f;

	private readonly struct PatchKey : IEquatable<PatchKey>
	{
		public readonly int NormalBucket;
		public readonly int PlaneIndex;
		public readonly int CellU;
		public readonly int CellV;

		public PatchKey(int normalBucket, int planeIndex, int cellU, int cellV)
		{
			NormalBucket = normalBucket;
			PlaneIndex = planeIndex;
			CellU = cellU;
			CellV = cellV;
		}

		public bool Equals(PatchKey other)
			=> NormalBucket == other.NormalBucket
			&& PlaneIndex == other.PlaneIndex
			&& CellU == other.CellU
			&& CellV == other.CellV;

		public override bool Equals(object obj) => obj is PatchKey other && Equals(other);
		public override int GetHashCode() => HashCode.Combine(NormalBucket, PlaneIndex, CellU, CellV);
	}

	private sealed class WallPatch
	{
		public MeshInstance3D MeshNode;
		public Image Image;
		public ImageTexture Texture;
		public Vector3 Origin;
		public Vector3 AxisU;
		public Vector3 AxisV;
		public Vector3 Normal;
		public bool Dirty;
	}

	private readonly Dictionary<PatchKey, WallPatch> _patches = new();
	private readonly List<WallPatch> _dirtyPatches = new();
	private readonly RandomNumberGenerator _rng = new();

	public static WallMarkCanvas EnsureInstance(Node treeAnchor)
	{
		if (Instance != null && IsInstanceValid(Instance))
			return Instance;

		if (treeAnchor == null || !treeAnchor.IsInsideTree())
			return null;

		Node root = treeAnchor.GetTree().CurrentScene ?? treeAnchor.GetTree().Root;
		var canvas = new WallMarkCanvas { Name = "WallMarkCanvas" };
		root.AddChild(canvas);
		Instance = canvas;
		return canvas;
	}

	public static void ClearAll()
	{
		if (Instance == null || !IsInstanceValid(Instance))
			return;

		foreach (var patch in Instance._patches.Values)
		{
			if (patch.MeshNode != null && IsInstanceValid(patch.MeshNode))
				patch.MeshNode.QueueFree();
		}
		Instance._patches.Clear();
		Instance._dirtyPatches.Clear();
	}

	public override void _EnterTree()
	{
		Instance = this;
		_rng.Randomize();
	}

	public override void _ExitTree()
	{
		if (Instance == this)
			Instance = null;
	}

	// Draws a continuous pixelated stroke segment between two hit points on a wall/surface.
	public void PaintStrokeSegment(
		Vector3 fromWorld,
		Vector3 toWorld,
		Vector3 surfaceNormal,
		Color color,
		bool isSprayPaint,
		float brushRadiusMeters)
	{
		if (surfaceNormal.LengthSquared() < 0.001f)
			return;

		Vector3 normal = surfaceNormal.Normalized();
		GetSurfaceBasis(normal, out int normalBucket, out Vector3 axisU, out Vector3 axisV);

		float segmentLen = fromWorld.DistanceTo(toWorld);
		float stepSize = (PatchWorldSize / PatchResolution) * 0.65f;
		int steps = Mathf.Clamp(Mathf.CeilToInt(segmentLen / Mathf.Max(stepSize, 0.005f)), 1, 28);

		for (int i = 0; i <= steps; i++)
		{
			float t = steps == 0 ? 1.0f : (float)i / steps;
			Vector3 samplePos = fromWorld.Lerp(toWorld, t);
			PaintDabAt(samplePos, normal, normalBucket, axisU, axisV, color, isSprayPaint, brushRadiusMeters);
		}

		FlushDirtyPatches();
	}

	private void PaintDabAt(
		Vector3 worldPos,
		Vector3 normal,
		int normalBucket,
		Vector3 axisU,
		Vector3 axisV,
		Color color,
		bool isSprayPaint,
		float brushRadiusMeters)
	{
		// Quantize plane depth so strokes on the same wall face share patches seamlessly
		float planeCoord = worldPos.Dot(normal);
		int planeIndex = Mathf.RoundToInt(planeCoord / 0.10f);
		float uCoord = worldPos.Dot(axisU);
		float vCoord = worldPos.Dot(axisV);

		float pixelSize = PatchWorldSize / PatchResolution;
		int pixelRadius = Mathf.Clamp(Mathf.CeilToInt(brushRadiusMeters / pixelSize), 1, 5);
		int extraMargin = isSprayPaint ? 2 : 1;
		float worldRadius = (pixelRadius + extraMargin) * pixelSize;

		int minCellU = Mathf.FloorToInt((uCoord - worldRadius) / PatchWorldSize);
		int maxCellU = Mathf.FloorToInt((uCoord + worldRadius) / PatchWorldSize);
		int minCellV = Mathf.FloorToInt((vCoord - worldRadius) / PatchWorldSize);
		int maxCellV = Mathf.FloorToInt((vCoord + worldRadius) / PatchWorldSize);

		for (int cu = minCellU; cu <= maxCellU; cu++)
		{
			for (int cv = minCellV; cv <= maxCellV; cv++)
			{
				var key = new PatchKey(normalBucket, planeIndex, cu, cv);
				WallPatch patch = GetOrCreatePatch(key, worldPos, normal, axisU, axisV, cu, cv);
				StampOnPatch(patch, uCoord, vCoord, color, isSprayPaint, pixelRadius);
			}
		}
	}

	private WallPatch GetOrCreatePatch(
		PatchKey key,
		Vector3 sampleWorldPos,
		Vector3 normal,
		Vector3 axisU,
		Vector3 axisV,
		int cellU,
		int cellV)
	{
		if (_patches.TryGetValue(key, out WallPatch existing))
			return existing;

		float centerU = (cellU + 0.5f) * PatchWorldSize;
		float centerV = (cellV + 0.5f) * PatchWorldSize;
		float planeDepth = sampleWorldPos.Dot(normal);
		Vector3 patchOrigin = axisU * centerU + axisV * centerV + normal * (planeDepth + SurfaceOffset);

		Image img = Image.CreateEmpty(PatchResolution, PatchResolution, false, Image.Format.Rgba8);
		img.Fill(new Color(0.0f, 0.0f, 0.0f, 0.0f));
		ImageTexture tex = ImageTexture.CreateFromImage(img);

		var mat = new StandardMaterial3D
		{
			AlbedoTexture = tex,
			TextureFilter = BaseMaterial3D.TextureFilterEnum.Nearest,
			Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
			Roughness = 1.0f,
			Metallic = 0.0f,
			MetallicSpecular = 0.0f,
			CullMode = BaseMaterial3D.CullModeEnum.Back,
			ShadingMode = BaseMaterial3D.ShadingModeEnum.PerPixel
		};

		var quad = new QuadMesh
		{
			Size = new Vector2(PatchWorldSize, PatchWorldSize)
		};

		// QuadMesh faces +Z with +X right and +Y up; map X->axisU, Y->axisV, Z->normal
		Basis basis = new Basis(axisU, axisV, normal).Orthonormalized();
		var meshInstance = new MeshInstance3D
		{
			Name = $"WallPatch_{key.NormalBucket}_{key.PlaneIndex}_{cellU}_{cellV}",
			Mesh = quad,
			MaterialOverride = mat,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			GlobalTransform = new Transform3D(basis, patchOrigin)
		};

		AddChild(meshInstance);

		var patch = new WallPatch
		{
			MeshNode = meshInstance,
			Image = img,
			Texture = tex,
			Origin = patchOrigin,
			AxisU = axisU,
			AxisV = axisV,
			Normal = normal,
			Dirty = false
		};

		_patches[key] = patch;
		return patch;
	}

	private void StampOnPatch(
		WallPatch patch,
		float worldU,
		float worldV,
		Color baseColor,
		bool isSprayPaint,
		int pixelRadius)
	{
		float localU = worldU - patch.Origin.Dot(patch.AxisU);
		float localV = worldV - patch.Origin.Dot(patch.AxisV);

		// Map [-PatchWorldSize/2, +PatchWorldSize/2] -> [0, PatchResolution)
		// Image Y=0 is top (+V), Y=PatchResolution-1 is bottom (-V)
		float normU = (localU / PatchWorldSize) + 0.5f;
		float normV = 0.5f - (localV / PatchWorldSize);

		int centerPx = Mathf.FloorToInt(normU * PatchResolution);
		int centerPy = Mathf.FloorToInt(normV * PatchResolution);

		int outerRadius = isSprayPaint ? pixelRadius + 2 : pixelRadius;
		bool modified = false;

		for (int dy = -outerRadius; dy <= outerRadius; dy++)
		{
			int py = centerPy + dy;
			if (py < 0 || py >= PatchResolution)
				continue;

			for (int dx = -outerRadius; dx <= outerRadius; dx++)
			{
				int px = centerPx + dx;
				if (px < 0 || px >= PatchResolution)
					continue;

				float dist = Mathf.Sqrt(dx * dx + dy * dy);
				float alpha;

				if (isSprayPaint)
				{
					if (dist <= pixelRadius * 0.75f)
					{
						// Dense pixelated aerosol core
						alpha = _rng.RandfRange(0.72f, 0.96f);
					}
					else if (dist <= pixelRadius + 0.45f)
					{
						// Chunky mid-ring with slight dither
						if (_rng.Randf() > 0.68f)
							continue;
						alpha = _rng.RandfRange(0.42f, 0.78f);
					}
					else if (dist <= outerRadius)
					{
						// Pixelated overspray speckles around the edge
						if (_rng.Randf() > 0.22f)
							continue;
						alpha = _rng.RandfRange(0.24f, 0.52f);
					}
					else
					{
						continue;
					}
				}
				else
				{
					// Chalk: tight, dry, slightly dusty pixelated mark
					if (dist > pixelRadius - 0.15f)
						continue;

					if (dist > 0.65f && _rng.Randf() > 0.62f)
						continue;

					alpha = dist <= 0.55f
						? _rng.RandfRange(0.76f, 0.95f)
						: _rng.RandfRange(0.38f, 0.68f);
				}

				// Subtle per-pixel tonal grit so marks look hand-drawn on rough stone
				float shadeJitter = _rng.RandfRange(0.92f, 1.06f);
				Color src = new Color(
					Mathf.Clamp(baseColor.R * shadeJitter, 0.0f, 1.0f),
					Mathf.Clamp(baseColor.G * shadeJitter, 0.0f, 1.0f),
					Mathf.Clamp(baseColor.B * shadeJitter, 0.0f, 1.0f),
					alpha
				);

				Color dst = patch.Image.GetPixel(px, py);
				Color blended = BlendPixel(dst, src);
				patch.Image.SetPixel(px, py, blended);
				modified = true;
			}
		}

		// Occasional 1-pixel vertical paint drip for spray paint on vertical walls
		if (isSprayPaint && Mathf.Abs(patch.Normal.Y) < 0.35f && _rng.Randf() < 0.12f)
		{
			int dripX = Mathf.Clamp(centerPx + _rng.RandiRange(-1, 1), 0, PatchResolution - 1);
			int dripLen = _rng.RandiRange(1, 3);
			for (int d = 1; d <= dripLen; d++)
			{
				int dripY = centerPy + pixelRadius + d;
				if (dripY < 0 || dripY >= PatchResolution)
					break;
				Color dst = patch.Image.GetPixel(dripX, dripY);
				Color dripColor = new Color(baseColor.R * 0.90f, baseColor.G * 0.90f, baseColor.B * 0.90f, Mathf.Lerp(0.68f, 0.32f, (float)d / dripLen));
				patch.Image.SetPixel(dripX, dripY, BlendPixel(dst, dripColor));
				modified = true;
			}
		}

		if (modified && !patch.Dirty)
		{
			patch.Dirty = true;
			_dirtyPatches.Add(patch);
		}
	}

	private static Color BlendPixel(Color dst, Color src)
	{
		float outA = src.A + dst.A * (1.0f - src.A);
		if (outA <= 0.001f)
			return new Color(0.0f, 0.0f, 0.0f, 0.0f);

		float r = (src.R * src.A + dst.R * dst.A * (1.0f - src.A)) / outA;
		float g = (src.G * src.A + dst.G * dst.A * (1.0f - src.A)) / outA;
		float b = (src.B * src.A + dst.B * dst.A * (1.0f - src.A)) / outA;
		return new Color(r, g, b, Mathf.Clamp(outA, 0.0f, 1.0f));
	}

	private void FlushDirtyPatches()
	{
		for (int i = 0; i < _dirtyPatches.Count; i++)
		{
			WallPatch p = _dirtyPatches[i];
			p.Texture.Update(p.Image);
			p.Dirty = false;
		}
		_dirtyPatches.Clear();
	}

	// Quantizes any wall/floor/ceiling normal into 6 canonical cardinal buckets (plus diagonal fallback)
	// so adjacent modular tiles share a single consistent tangent grid.
	private static void GetSurfaceBasis(Vector3 normal, out int bucket, out Vector3 axisU, out Vector3 axisV)
	{
		float ax = Mathf.Abs(normal.X);
		float ay = Mathf.Abs(normal.Y);
		float az = Mathf.Abs(normal.Z);

		if (ay >= ax && ay >= az)
		{
			// Floor or ceiling
			bucket = normal.Y >= 0.0f ? 0 : 1;
			axisU = Vector3.Right;
			axisV = normal.Cross(axisU).Normalized();
			axisU = axisV.Cross(normal).Normalized();
		}
		else if (ax >= az)
		{
			bucket = normal.X >= 0.0f ? 2 : 3;
			axisV = Vector3.Up;
			axisU = axisV.Cross(normal).Normalized();
			axisV = normal.Cross(axisU).Normalized();
		}
		else
		{
			bucket = normal.Z >= 0.0f ? 4 : 5;
			axisV = Vector3.Up;
			axisU = axisV.Cross(normal).Normalized();
			axisV = normal.Cross(axisU).Normalized();
		}
	}
}
