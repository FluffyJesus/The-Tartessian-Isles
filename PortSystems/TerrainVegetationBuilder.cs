using System;
using System.Collections.Generic;
using System.Linq;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Plants GPU-batched Unity Terrain Detail vegetation at runtime (zero extra GameObjects, zero colliders):
    /// <list type="bullet">
    ///   <item>Northern-style grass/ferns/wildflowers (matching Terra Incognita's <c>Climate.North</c> palette)
    ///         wherever the terrain splatmap is painted with <c>Grass Leaves</c> / <c>Grass Leaves Med</c>.</item>
    ///   <item>Golden wheat/grain stalks (<c>tartessian_wheat_stalks</c>) wherever the terrain splatmap is painted
    ///         with <c>Field</c> / <c>Field 1</c> / <c>Field 2</c>.</item>
    /// </list>
    /// Respects sea level and cliff steepness so nothing grows underwater or on vertical rock walls.
    /// </summary>
    public sealed class TerrainVegetationBuilder : IPortSystemBuilder
    {
        public string Name => "TerrainVegetationBuilder";
        public int Order => 650;

        // Northern-island palette from Terra Incognita (Climate.North + GrassOverrides, excluding seaweed LGW_d39/d40)
        private static readonly (string Key, float Weight)[] NorthGrassPalette =
        {
            ("LGW_d46", 1.00f),   // feathery grass / ferns (main base)
            ("LGW_d21", 0.12f),   // northern meadow tuft
            ("LGW_d22", 0.088f),  // 0.25 * 0.35
            ("LGW_d42", 0.05f),   // white puff wildflower
            ("LGW_d41", 0.04f),   // 0.40 * 0.10 stalks with buds
            ("LGW_d31", 0.03f),   // warm flame tuft
            ("LGW_d35", 0.018f),  // 0.35 * 0.05 tall seed stalks
        };

        private static Dictionary<string, DetailPrototype> vanillaCatalog;
        private static TerrainData vanillaWaveRef;
        private static Texture2D cachedWheatTexture;

        public void Build(PortContext ctx)
        {
            if (ctx == null || !ctx.Root || ctx.Def == null)
                return;

            if (Plugin.EnableTerrainGrass != null && !Plugin.EnableTerrainGrass.Value)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Disabled via config (EnableTerrainGrass=false).");
                return;
            }

            EnsureVanillaCatalog(ctx);

            Terrain[] terrains = ctx.Root.GetComponentsInChildren<Terrain>(true);
            int processed = 0;

            for (int i = 0; i < terrains.Length; i++)
            {
                Terrain t = terrains[i];
                if (!t || !t.terrainData || t.terrainData.terrainLayers == null || t.terrainData.terrainLayers.Length == 0)
                    continue;

                ApplyToTerrain(ctx, t);
                processed++;
            }

            if (processed == 0)
                ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] No valid Terrain found to plant vegetation on.");
        }

        private void ApplyToTerrain(PortContext ctx, Terrain t)
        {
            TerrainData td = t.terrainData;
            TerrainLayer[] layers = td.terrainLayers;

            // Find all Grass Leaves* and Field* splatmap indices
            var grassIndices = new List<int>();
            var fieldIndices = new List<int>();

            for (int i = 0; i < layers.Length; i++)
            {
                TerrainLayer l = layers[i];
                if (!l || string.IsNullOrEmpty(l.name)) continue;

                if (l.name.StartsWith("Grass Leaves", StringComparison.OrdinalIgnoreCase))
                    grassIndices.Add(i);
                else if (l.name.StartsWith("Field", StringComparison.OrdinalIgnoreCase))
                    fieldIndices.Add(i);
            }

            if (grassIndices.Count == 0 && fieldIndices.Count == 0)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Terrain '{t.name}' has no Grass Leaves or Field layers — skipping.");
                return;
            }

            // Build DetailPrototype list: Northern grass palette + Golden Wheat prototype
            var prototypes = new List<DetailPrototype>();
            var grassProtoWeights = new List<float>();

            if (grassIndices.Count > 0)
            {
                for (int i = 0; i < NorthGrassPalette.Length; i++)
                {
                    if (vanillaCatalog.TryGetValue(NorthGrassPalette[i].Key, out DetailPrototype proto))
                    {
                        prototypes.Add(ClonePrototype(proto));
                        grassProtoWeights.Add(NorthGrassPalette[i].Weight);
                    }
                }

                // Fallback if vanilla names were missing
                if (prototypes.Count == 0 && vanillaWaveRef && vanillaWaveRef.detailPrototypes != null)
                {
                    DetailPrototype[] fallback = vanillaWaveRef.detailPrototypes;
                    for (int i = 0; i < Math.Min(fallback.Length, 4); i++)
                    {
                        prototypes.Add(ClonePrototype(fallback[i]));
                        grassProtoWeights.Add(i == 0 ? 1f : 0.25f);
                    }
                }
            }

            int wheatProtoIndex = -1;
            if (fieldIndices.Count > 0)
            {
                wheatProtoIndex = prototypes.Count;
                prototypes.Add(CreateWheatDetailPrototype());
            }

            if (prototypes.Count == 0)
            {
                ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] No detail prototypes available — skipping.");
                return;
            }

            td.detailPrototypes = prototypes.ToArray();

            // Copy vanilla wind-sway parameters so grass & wheat move naturally in the breeze
            if (vanillaWaveRef)
            {
                td.wavingGrassAmount = vanillaWaveRef.wavingGrassAmount;
                td.wavingGrassSpeed = vanillaWaveRef.wavingGrassSpeed;
                td.wavingGrassStrength = vanillaWaveRef.wavingGrassStrength;
                td.wavingGrassTint = vanillaWaveRef.wavingGrassTint;
            }
            else
            {
                td.wavingGrassAmount = 0.4f;
                td.wavingGrassSpeed = 0.45f;
                td.wavingGrassStrength = 0.45f;
                td.wavingGrassTint = new Color(0.75f, 0.72f, 0.60f, 1f);
            }

            // 1024 detail resolution with 32 per patch gives crisp road/field edges (~1.75 m cells on 1800 m island)
            // while keeping patch draw calls tiny within GrassDetailDistance (75 m).
            int detailRes = Mathf.Clamp(Mathf.RoundToInt(td.size.x / 1.75f / 32f) * 32, 256, 1024);
            td.SetDetailResolution(detailRes, 32);

            int alphaRes = td.alphamapResolution;
            float[,,] alpha = td.GetAlphamaps(0, 0, alphaRes, alphaRes);

            int heightRes = td.heightmapResolution;
            float[,] heights = td.GetHeights(0, 0, heightRes, heightRes);

            float seaLocalY = (t.transform.parent ? t.transform.parent.position.y : 0f) - t.GetPosition().y;
            float minLandY = seaLocalY + 0.65f;
            float terrainHeightScale = td.size.y;

            float grassDensityCfg = Plugin.GrassDensity != null ? Mathf.Max(0f, Plugin.GrassDensity.Value) : 1.15f;
            float wheatDensityCfg = Plugin.WheatFieldDensity != null ? Mathf.Max(0f, Plugin.WheatFieldDensity.Value) : 2.4f;
            float weightSum = Mathf.Max(0.01f, grassProtoWeights.Sum());
            float baseGrassScale = grassDensityCfg / weightSum;

            int[][,] detailMaps = new int[prototypes.Count][,];
            for (int p = 0; p < prototypes.Count; p++)
                detailMaps[p] = new int[detailRes, detailRes];

            var rng = new System.Random((ctx.Def.Id ?? "island").GetHashCode() ^ 0x51A7);
            int grassCells = 0;
            int wheatCells = 0;

            float invResMinus1 = 1f / (detailRes - 1);
            Vector3 terrainOrigin = t.GetPosition();
            float cellSizeX = td.size.x * invResMinus1;
            float cellSizeZ = td.size.z * invResMinus1;

            // Build spatial acceleration structure of buildings, docks, walls, forts, stalls & rocks
            // so grass and wheat never poke through floors, piers, or foundations.
            Physics.SyncTransforms();
            StructureMask structureMask = BuildStructureMask(ctx.Root, t, terrainOrigin, td.size.x, td.size.z);

            int blockedByStructures = 0;

            for (int z = 0; z < detailRes; z++)
            {
                int az = z * (alphaRes - 1) / (detailRes - 1);
                int hz = z * (heightRes - 1) / (detailRes - 1);
                float nz = z * invResMinus1;
                float worldZ = terrainOrigin.z + z * cellSizeZ;

                for (int x = 0; x < detailRes; x++)
                {
                    int ax = x * (alphaRes - 1) / (detailRes - 1);
                    int hx = x * (heightRes - 1) / (detailRes - 1);

                    // Skip underwater and wet beach shoreline
                    float yMeters = heights[hz, hx] * terrainHeightScale;
                    if (yMeters < minLandY)
                        continue;

                    // Sum Field* weight first: painted crop fields get golden wheat stalks cleanly without ferns
                    float fieldW = 0f;
                    for (int fi = 0; fi < fieldIndices.Count; fi++)
                        fieldW += alpha[az, ax, fieldIndices[fi]];

                    bool wantsWheat = wheatProtoIndex >= 0 && fieldW >= 0.30f;

                    float grassW = 0f;
                    if (!wantsWheat && grassProtoWeights.Count > 0)
                    {
                        for (int gi = 0; gi < grassIndices.Count; gi++)
                            grassW += alpha[az, ax, grassIndices[gi]];
                    }

                    bool wantsGrass = !wantsWheat && grassW >= 0.35f;
                    if (!wantsWheat && !wantsGrass)
                        continue;

                    float nx = x * invResMinus1;
                    float maxSlope = wantsWheat ? 38f : 40f;
                    if (td.GetSteepness(nx, nz) > maxSlope)
                        continue;

                    // Exclude any cell covered by a building, dock, pier, wall, fort, stall, or rock mesh
                    float worldX = terrainOrigin.x + x * cellSizeX;
                    float worldY = terrainOrigin.y + yMeters;
                    if (structureMask.IsCovered(worldX, worldY, worldZ))
                    {
                        blockedByStructures++;
                        continue;
                    }

                    if (wantsWheat)
                    {
                        float edge = Mathf.Clamp01((fieldW - 0.30f) / 0.55f);
                        float patchNoise = 0.72f + 0.56f * Mathf.PerlinNoise(x * 0.14f + 13.7f, z * 0.14f + 29.1f);
                        float expected = wheatDensityCfg * edge * patchNoise;
                        int count = (int)expected;
                        if (rng.NextDouble() < expected - count) count++;
                        if (count > 0)
                        {
                            detailMaps[wheatProtoIndex][z, x] = Math.Min(count, 8);
                            wheatCells++;
                        }
                        continue;
                    }

                    float k = (grassW - 0.35f) / 0.65f;
                    bool plantedHere = false;

                    for (int p = 0; p < grassProtoWeights.Count; p++)
                    {
                        float expected = grassProtoWeights[p] * baseGrassScale * k;
                        int count = (int)expected;
                        if (rng.NextDouble() < expected - count) count++;
                        if (count > 0)
                        {
                            detailMaps[p][z, x] = Math.Min(count, 6);
                            plantedHere = true;
                        }
                    }

                    if (plantedHere) grassCells++;
                }
            }

            for (int p = 0; p < prototypes.Count; p++)
                td.SetDetailLayer(0, 0, p, detailMaps[p]);

            t.drawTreesAndFoliage = true;
            t.detailObjectDistance = Plugin.GrassDetailDistance != null ? Plugin.GrassDetailDistance.Value : 75f;
            t.detailObjectDensity = 1f;

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Planted terrain vegetation on '{t.name}' (res={detailRes}, dist={t.detailObjectDistance:F0}m): " +
                $"{grassProtoWeights.Count} northern grass prototype(s) across {grassCells} cells, " +
                $"golden wheat stalks across {wheatCells} field cells, cleared {blockedByStructures} cells under buildings/docks.");
        }

        // =====================================================================
        // Building / Dock / Wall / Stall Footprint Mask (prevents grass inside meshes)
        // =====================================================================
        private sealed class StructureMask
        {
            private const int GridSize = 64;
            private readonly float originX, originZ, invCellX, invCellZ;
            private readonly List<Collider>[] buckets;

            public StructureMask(float originX, float originZ, float sizeX, float sizeZ)
            {
                this.originX = originX;
                this.originZ = originZ;
                invCellX = GridSize / Mathf.Max(1f, sizeX);
                invCellZ = GridSize / Mathf.Max(1f, sizeZ);
                buckets = new List<Collider>[GridSize * GridSize];
            }

            public void Add(Collider col, float pad)
            {
                Bounds b = col.bounds;
                int x0 = Mathf.Clamp(Mathf.FloorToInt((b.min.x - pad - originX) * invCellX), 0, GridSize - 1);
                int x1 = Mathf.Clamp(Mathf.FloorToInt((b.max.x + pad - originX) * invCellX), 0, GridSize - 1);
                int z0 = Mathf.Clamp(Mathf.FloorToInt((b.min.z - pad - originZ) * invCellZ), 0, GridSize - 1);
                int z1 = Mathf.Clamp(Mathf.FloorToInt((b.max.z + pad - originZ) * invCellZ), 0, GridSize - 1);

                for (int gz = z0; gz <= z1; gz++)
                {
                    int row = gz * GridSize;
                    for (int gx = x0; gx <= x1; gx++)
                    {
                        int idx = row + gx;
                        List<Collider> list = buckets[idx];
                        if (list == null)
                        {
                            list = new List<Collider>(4);
                            buckets[idx] = list;
                        }
                        list.Add(col);
                    }
                }
            }

            public bool IsCovered(float wx, float wy, float wz)
            {
                int gx = Mathf.FloorToInt((wx - originX) * invCellX);
                int gz = Mathf.FloorToInt((wz - originZ) * invCellZ);
                if (gx < 0 || gx >= GridSize || gz < 0 || gz >= GridSize)
                    return false;

                List<Collider> list = buckets[gz * GridSize + gx];
                if (list == null || list.Count == 0)
                    return false;

                const float pad = 0.65f;
                Ray rayCenter = new Ray(new Vector3(wx, wy + 28f, wz), Vector3.down);

                for (int i = 0; i < list.Count; i++)
                {
                    Collider col = list[i];
                    if (!col || !col.enabled) continue;

                    Bounds b = col.bounds;
                    if (wx < b.min.x - pad || wx > b.max.x + pad || wz < b.min.z - pad || wz > b.max.z + pad)
                        continue;

                    // Fast vertical raycast against the exact collider mesh (works for L-shaped forts, docks & piers)
                    if (col.Raycast(rayCenter, out RaycastHit hit, 30f))
                    {
                        if (hit.point.y >= wy - 0.6f)
                            return true;
                    }

                    // Also test slightly offset points so grass does not clip into wall/pier edges
                    if (col.Raycast(new Ray(new Vector3(wx + 0.55f, wy + 28f, wz), Vector3.down), out hit, 30f) && hit.point.y >= wy - 0.6f)
                        return true;
                    if (col.Raycast(new Ray(new Vector3(wx - 0.55f, wy + 28f, wz), Vector3.down), out hit, 30f) && hit.point.y >= wy - 0.6f)
                        return true;
                    if (col.Raycast(new Ray(new Vector3(wx, wy + 28f, wz + 0.55f), Vector3.down), out hit, 30f) && hit.point.y >= wy - 0.6f)
                        return true;
                    if (col.Raycast(new Ray(new Vector3(wx, wy + 28f, wz - 0.55f), Vector3.down), out hit, 30f) && hit.point.y >= wy - 0.6f)
                        return true;
                }

                return false;
            }
        }

        private static StructureMask BuildStructureMask(GameObject islandRoot, Terrain terrain, Vector3 origin, float sizeX, float sizeZ)
        {
            var mask = new StructureMask(origin.x, origin.z, sizeX, sizeZ);
            if (!islandRoot) return mask;

            Collider[] colliders = islandRoot.GetComponentsInChildren<Collider>(false);
            for (int i = 0; i < colliders.Length; i++)
            {
                Collider col = colliders[i];
                if (!col || !col.enabled || col.isTrigger) continue;
                if (col is TerrainCollider) continue;
                if (ShouldIgnoreForGrassMask(col.transform, islandRoot.transform)) continue;

                mask.Add(col, 0.75f);
            }

            return mask;
        }

        private static bool ShouldIgnoreForGrassMask(Transform t, Transform root)
        {
            for (Transform cur = t; cur && cur != root; cur = cur.parent)
            {
                string n = cur.name;
                if (string.IsNullOrEmpty(n)) continue;
                string l = n.ToLowerInvariant();

                // Let grass grow naturally under trees, bushes, lamp posts and NPCs
                if (l.Contains("tree") || l.Contains("bush") || l.Contains("cypress") ||
                    l.Contains("pine") || l.Contains("spruce") || l.Contains("olive") ||
                    l.Contains("trunk") || l.Contains("leaves") || l.Contains("vineyard") ||
                    l.Contains("street_lamp") || l.Contains("lantern") || l.Contains("npc") ||
                    l.StartsWith("item_slot_") || l.StartsWith("marker_npc") || l.StartsWith("marker_light"))
                    return true;
            }
            return false;
        }

        private static void EnsureVanillaCatalog(PortContext ctx)
        {
            if (vanillaCatalog != null)
                return;

            vanillaCatalog = new Dictionary<string, DetailPrototype>(StringComparer.OrdinalIgnoreCase);

            TerrainData[] allDatas = Resources.FindObjectsOfTypeAll<TerrainData>();
            for (int i = 0; i < allDatas.Length; i++)
            {
                TerrainData d = allDatas[i];
                if (!d || d.detailPrototypes == null || d.detailPrototypes.Length == 0)
                    continue;

                // Skip our own custom island TerrainData assets
                if (!string.IsNullOrEmpty(d.name) &&
                    (d.name.IndexOf("monteblanco", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     d.name.IndexOf("tartessian", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     d.name.IndexOf("qamar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     d.name.IndexOf("petras", StringComparison.OrdinalIgnoreCase) >= 0))
                    continue;

                if (!vanillaWaveRef)
                    vanillaWaveRef = d;

                for (int p = 0; p < d.detailPrototypes.Length; p++)
                {
                    DetailPrototype proto = d.detailPrototypes[p];
                    string key = GetPrototypeKey(proto);
                    if (!string.IsNullOrEmpty(key) && !vanillaCatalog.ContainsKey(key))
                        vanillaCatalog[key] = proto;
                }
            }

            ctx.Log?.LogInfo($"[TerrainVegetationBuilder] Harvested {vanillaCatalog.Count} vanilla detail prototype(s) from Sailwind terrains.");
        }

        private static string GetPrototypeKey(DetailPrototype proto)
        {
            if (proto == null) return null;
            if (proto.prototype) return proto.prototype.name;
            if (proto.prototypeTexture) return proto.prototypeTexture.name;
            return null;
        }

        private static DetailPrototype ClonePrototype(DetailPrototype src)
        {
            return new DetailPrototype
            {
                prototype = src.prototype,
                prototypeTexture = src.prototypeTexture,
                minWidth = src.minWidth,
                maxWidth = src.maxWidth,
                minHeight = src.minHeight,
                maxHeight = src.maxHeight,
                noiseSpread = src.noiseSpread,
                bendFactor = src.bendFactor,
                healthyColor = src.healthyColor,
                dryColor = src.dryColor,
                renderMode = src.renderMode,
                usePrototypeMesh = src.usePrototypeMesh
            };
        }

        private static DetailPrototype CreateWheatDetailPrototype()
        {
            return new DetailPrototype
            {
                prototypeTexture = GetOrCreateWheatTexture(),
                usePrototypeMesh = false,
                // Use crossed-quad Grass mode (not GrassBillboard) and keep texture readable for Unity's detail atlas packer
                renderMode = DetailRenderMode.Grass,
                minWidth = 1.05f,
                maxWidth = 1.45f,
                minHeight = 0.85f,
                maxHeight = 1.30f,
                noiseSpread = 0.35f,
                bendFactor = 0.45f,
                healthyColor = new Color(0.95f, 0.84f, 0.48f, 1f),
                dryColor = new Color(0.84f, 0.67f, 0.30f, 1f)
            };
        }

        /// <summary>
        /// Procedurally paints a crisp 256x256 alpha-cutout cluster of golden wheat stalks with heavy grain ears and awns.
        /// Cached once per session (~2 ms) so zero extra assets are required in the AssetBundle.
        /// </summary>
        private static Texture2D GetOrCreateWheatTexture()
        {
            if (cachedWheatTexture)
                return cachedWheatTexture;

            const int size = 256;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true)
            {
                name = "tartessian_wheat_stalks",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };

            Color32[] pixels = new Color32[size * size];

            // 9 slightly arched golden stalks across the billboard width
            float[] baseXs = { 0.14f, 0.23f, 0.32f, 0.41f, 0.50f, 0.59f, 0.68f, 0.77f, 0.86f };
            float[] leans  = { -0.11f, -0.06f, -0.03f, 0.04f, -0.02f, 0.05f, -0.04f, 0.07f, 0.11f };
            float[] heights = { 0.76f, 0.88f, 0.82f, 0.94f, 0.90f, 0.95f, 0.84f, 0.89f, 0.78f };

            for (int s = 0; s < baseXs.Length; s++)
            {
                float bx = baseXs[s];
                float lean = leans[s];
                float topY = heights[s];
                float earStart = topY - 0.26f;

                // Draw curved stalk from y=0 to earStart
                DrawWheatStalk(pixels, size, bx, lean, earStart, topY, s);

                // Draw 2 narrow side leaves near mid-lower stalk
                float leafY = 0.20f + (s % 3) * 0.07f;
                float leafDir = (s % 2 == 0) ? 1f : -1f;
                DrawWheatLeaf(pixels, size, bx + lean * (leafY * leafY), leafY, leafDir * 0.13f, 0.18f);

                // Draw segmented golden wheat ear (колос) + fine awns (усики)
                DrawWheatEar(pixels, size, bx, lean, earStart, topY, s);
            }

            tex.SetPixels32(pixels);
            // CRITICAL: keep readable = true (makeNoLongerReadable: false) so Unity's Terrain Detail atlas
            // packer can read the pixels when td.detailPrototypes is assigned!
            tex.Apply(updateMipmaps: true, makeNoLongerReadable: false);
            cachedWheatTexture = tex;
            return cachedWheatTexture;
        }

        private static void DrawWheatStalk(Color32[] px, int size, float bx, float lean, float earStart, float topY, int seed)
        {
            int steps = (int)(topY * size);
            for (int iy = 0; iy < steps; iy++)
            {
                float y = (float)iy / size;
                float t = y / topY;
                float cx = bx + lean * t * t;
                int ixCenter = Mathf.RoundToInt(cx * (size - 1));
                int halfW = (y < 0.25f) ? 3 : 2;

                // Darker straw at bottom, brighter golden higher up
                float shade = Mathf.Lerp(0.55f, 0.92f, t);
                Color32 col = new Color32(
                    (byte)(222 * shade),
                    (byte)(184 * shade),
                    (byte)(82 * shade),
                    255);

                for (int dx = -halfW; dx <= halfW; dx++)
                {
                    int ix = ixCenter + dx;
                    if (ix < 0 || ix >= size) continue;
                    px[iy * size + ix] = col;
                }
            }
        }

        private static void DrawWheatLeaf(Color32[] px, int size, float startX, float startY, float spanX, float spanY)
        {
            const int steps = 42;
            for (int i = 0; i < steps; i++)
            {
                float t = (float)i / steps;
                float x = startX + spanX * t;
                float y = startY + spanY * t - 0.09f * t * t;
                int ix = Mathf.RoundToInt(x * (size - 1));
                int iy = Mathf.RoundToInt(y * (size - 1));
                int r = t < 0.65f ? 2 : 1;

                float shade = Mathf.Lerp(0.60f, 0.85f, t);
                Color32 col = new Color32((byte)(206 * shade), (byte)(172 * shade), (byte)(76 * shade), 255);

                for (int dy = -r; dy <= r; dy++)
                {
                    int py = iy + dy;
                    if (py < 0 || py >= size) continue;
                    for (int dx = -r; dx <= r; dx++)
                    {
                        int pxIdx = ix + dx;
                        if (pxIdx < 0 || pxIdx >= size) continue;
                        px[py * size + pxIdx] = col;
                    }
                }
            }
        }

        private static void DrawWheatEar(Color32[] px, int size, float bx, float lean, float earStart, float topY, int seed)
        {
            // 7 alternating plump golden grains along the ear
            const int kernels = 7;
            for (int k = 0; k < kernels; k++)
            {
                float kt = (float)k / (kernels - 1);
                float y = Mathf.Lerp(earStart, topY, kt);
                float t = y / topY;
                float cx = bx + lean * t * t;

                float side = (k % 2 == 0) ? -1f : 1f;
                float kx = cx + side * 0.015f;
                float radX = Mathf.Lerp(0.020f, 0.013f, kt);
                float radY = 0.024f;

                int x0 = Math.Max(0, Mathf.FloorToInt((kx - radX) * (size - 1)));
                int x1 = Math.Min(size - 1, Mathf.CeilToInt((kx + radX) * (size - 1)));
                int y0 = Math.Max(0, Mathf.FloorToInt((y - radY) * (size - 1)));
                int y1 = Math.Min(size - 1, Mathf.CeilToInt((y + radY) * (size - 1)));

                float bright = Mathf.Lerp(0.86f, 1.0f, kt) * (0.94f + 0.06f * ((seed + k) % 2));
                Color32 col = new Color32(
                    (byte)Mathf.Clamp(248 * bright, 0, 255),
                    (byte)Mathf.Clamp(210 * bright, 0, 255),
                    (byte)Mathf.Clamp(98 * bright, 0, 255),
                    255);

                for (int iy = y0; iy <= y1; iy++)
                {
                    float ny = ((float)iy / (size - 1) - y) / radY;
                    for (int ix = x0; ix <= x1; ix++)
                    {
                        float nx = ((float)ix / (size - 1) - kx) / radX;
                        if (nx * nx + ny * ny <= 1f)
                            px[iy * size + ix] = col;
                    }
                }

                // Fine golden awn (усик) extending upward from each kernel
                float awnLen = 0.055f;
                int awnSteps = 16;
                Color32 awnCol = new Color32(236, 200, 104, 220);
                for (int a = 0; a < awnSteps; a++)
                {
                    float at = (float)a / awnSteps;
                    int ax = Mathf.RoundToInt((kx + side * 0.012f * at + lean * 0.15f * at) * (size - 1));
                    int ay = Mathf.RoundToInt((y + radY * 0.5f + awnLen * at) * (size - 1));
                    if (ax >= 0 && ax < size && ay >= 0 && ay < size)
                        px[ay * size + ax] = awnCol;
                }
            }
        }
    }
}
