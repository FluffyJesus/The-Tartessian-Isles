using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using TheTartessianIsles.CustomGoods;
using UnityEngine;

namespace TheTartessianIsles.Framework
{
    /// <summary>
    /// Central orchestrator of <c>TartessianPortFramework</c>:
    /// 1. Loads the <c>tartessian_isles</c> AssetBundle safely.
    /// 2. Spawns all available islands from <see cref="TartessianIslandsCatalog.All"/> (gracefully skipping any island
    ///    prefab not yet built into the bundle with <c>LogInfo</c>).
    /// 3. Configures shaders, terrain layers, colliders, Crest <see cref="Crest.OceanDepthCache"/> + <see cref="DepthCacheFixer"/>,
    ///    editor helper visibility (<c>editor_water_ref</c>, <c>zone_markers</c>), and safe <see cref="IslandHorizon"/> registration.
    /// 4. Auto-discovers all <see cref="IPortSystemBuilder"/> classes in the assembly via reflection, sorts them by
    ///    <see cref="IPortSystemBuilder.Order"/>, and runs each inside an isolated <c>try/catch</c>.
    /// 5. Finalizes <see cref="Port.ports"/>, <see cref="TraderBoat"/>, and <see cref="CargoCarrier"/> wiring.
    /// </summary>
    public static class TartessianIslandManager
    {
        public const string BundleFileName = "tartessian_isles";
        public const string DepthLayerName = "TerrainDepth";

        private static readonly List<PortContext> SpawnedContexts = new List<PortContext>();
        private static List<IPortSystemBuilder> cachedBuilders;
        private static AssetBundle bundle;
        private static bool spawningStarted;

        public static bool IsSpawned { get; private set; }
        public static IReadOnlyList<PortContext> SpawnedIslands => SpawnedContexts;

        /// <summary>Starts the async world-ready spawn coroutine once <see cref="FloatingOriginManager"/> initializes.</summary>
        public static void BeginSpawn(FloatingOriginManager origin)
        {
            if (IsSpawned || spawningStarted || !Plugin.Instance || !origin)
                return;

            spawningStarted = true;
            Plugin.Instance.StartCoroutine(SpawnRoutine(origin));
        }

        private static IEnumerator SpawnRoutine(FloatingOriginManager origin)
        {
            // Wait for vanilla Port.Start and IslandHorizon.Start to populate Port.ports and Refs.islands
            yield return null;
            yield return null;
            while (Port.ports == null || Refs.islands == null)
                yield return null;

            if (!IsSpawned)
                SpawnAll(origin);
        }

        /// <summary>
        /// Spawns all available Tartessian Isles synchronously once the world is ready
        /// (can also be triggered early by <see cref="PortRegistryPatches"/> if a quick-load mod calls LoadGame immediately).
        /// </summary>
        public static void SpawnAll(FloatingOriginManager origin)
        {
            if (IsSpawned) return;
            if (!origin)
            {
                Plugin.Log?.LogError("[TartessianFramework] Cannot spawn islands: FloatingOriginManager is null.");
                return;
            }

            IsSpawned = true;
            spawningStarted = true;
            SpawnedContexts.Clear();

            PortRegistryPatches.EnsureRegistryCapacity();
            if (PrefabsDirectory.instance != null && !CustomGoodsRegistry.IsRegistered)
                CustomGoodsRegistry.EnsureRegistered(PrefabsDirectory.instance);
            PortRegistryPatches.SyncAllLiveMarketArrays();

            AssetBundle loadedBundle = LoadBundle();
            if (!loadedBundle)
                return;

            List<IPortSystemBuilder> builders = GetOrDiscoverBuilders();
            float latOffset = Plugin.LatitudeOffset != null ? Plugin.LatitudeOffset.Value : 0f;
            float lonOffset = Plugin.LongitudeOffset != null ? Plugin.LongitudeOffset.Value : 0f;

            int spawnedCount = 0;
            int skippedCount = 0;

            for (int i = 0; i < TartessianIslandsCatalog.All.Count; i++)
            {
                IslandDefinition def = TartessianIslandsCatalog.All[i];
                try
                {
                    var prefab = loadedBundle.LoadAsset<GameObject>(def.BundlePrefabName);
                    if (!prefab)
                    {
                        skippedCount++;
                        Plugin.Log?.LogInfo(
                            $"[TartessianFramework] Prefab '{def.BundlePrefabName}' ({def.DisplayName}) is not present in bundle '{BundleFileName}' yet — skipping gracefully.");
                        continue;
                    }

                    PortContext ctx = SpawnSingleIsland(origin, def, prefab, latOffset, lonOffset, builders);
                    if (ctx != null)
                    {
                        SpawnedContexts.Add(ctx);
                        spawnedCount++;
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogError($"[TartessianFramework] Unexpected error while spawning '{def.DisplayName}' ('{def.BundlePrefabName}'):\n{ex}");
                }
            }

            // Cross-wire destinationPorts between all active Tartessian ports, connect world trade routes,
            // EconomyUI 5th bookmark tab, Ocean Map pins, inter-archipelago TraderBoats, and sync live arrays
            WireInterIslandDestinations();
            PortRegistryPatches.SyncAllLiveMarketArrays();
            WorldTradeIntegration.InitializeAllWorldLinks(SpawnedContexts);

            Plugin.Log?.LogInfo(
                $"[TartessianFramework] Initialization complete: {spawnedCount} island(s) spawned, {skippedCount} not yet in bundle, {builders.Count} port builder(s) active.");
        }

        private static PortContext SpawnSingleIsland(
            FloatingOriginManager origin,
            IslandDefinition def,
            GameObject prefab,
            float latOffset,
            float lonOffset,
            List<IPortSystemBuilder> builders)
        {
            int islandIndex = PortRegistryPatches.AllocateIslandIndex(def);
            int portIndex = PortRegistryPatches.AllocatePortIndex(def);

            Transform world = Refs.shiftingWorld ? Refs.shiftingWorld : origin.transform;
            GameObject go = UnityEngine.Object.Instantiate(prefab, world);
            go.name = $"tartessian {def.BundlePrefabName}";

            float lat = def.Latitude + latOffset;
            float lon = def.Longitude + lonOffset;
            float realX = lon * 9000f;
            float realZ = (lat - 36f) * 9000f;
            Vector3 shifted = origin.RealPosToShiftingPos(new Vector3(realX, 0f, realZ));
            go.transform.localPosition = new Vector3(shifted.x, 0f, shifted.z);
            go.transform.localRotation = Quaternion.identity;

            FixShaders(go.transform);
            SetupMarkers(go.transform);
            SetupGround(go);
            SetupDepthCache(go);
            IslandHorizon horizon = SetupHorizon(go, islandIndex);

            var ctx = new PortContext(go, def, horizon, islandIndex, portIndex, Plugin.Log)
            {
                Port = go.GetComponentInChildren<Port>(true),
                Market = go.GetComponentInChildren<IslandMarket>(true)
            };

            RunBuildersForIsland(ctx, builders);
            FinalizePortRegistration(ctx);

            // Convenient teleport ~450 m south of island center for in-game testing
            float tpLat = (realZ - 450f) / 9000f + 36f;
            float tpLon = realX / 9000f;
            Plugin.Log?.LogInfo(
                $"[TartessianFramework] Spawned '{def.DisplayName}' ({go.name}) | islandIndex={islandIndex}, portIndex={portIndex}, region={def.Region} | " +
                $"({lat:F3} N, {lon:F3} E) -> real ({realX:F0}, {realZ:F0}) | Console: moveBoat {tpLat:F4} {tpLon:F4}");

            return ctx;
        }

        // =====================================================================
        // Reflection Auto-Discovery & Isolated Execution of IPortSystemBuilder
        // =====================================================================
        private static List<IPortSystemBuilder> GetOrDiscoverBuilders()
        {
            if (cachedBuilders != null)
                return cachedBuilders;

            var discovered = new List<IPortSystemBuilder>();
            Assembly asm = Assembly.GetExecutingAssembly();

            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t != null).ToArray();
                Plugin.Log?.LogWarning($"[TartessianFramework] Partial type load while scanning builders ({types.Length} types available).");
            }

            foreach (Type type in types)
            {
                if (type == null || !type.IsClass || type.IsAbstract)
                    continue;
                if (!typeof(IPortSystemBuilder).IsAssignableFrom(type))
                    continue;

                try
                {
                    if (Activator.CreateInstance(type) is IPortSystemBuilder builder)
                        discovered.Add(builder);
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogError($"[TartessianFramework] Failed to instantiate builder '{type.FullName}':\n{ex}");
                }
            }

            discovered = discovered
                .OrderBy(b => b.Order)
                .ThenBy(b => b.Name ?? string.Empty, StringComparer.Ordinal)
                .ToList();

            cachedBuilders = discovered;

            if (discovered.Count == 0)
            {
                Plugin.Log?.LogInfo("[TartessianFramework] Discovered 0 IPortSystemBuilder modules (ready for src/PortSystems/ builders).");
            }
            else
            {
                string summary = string.Join(", ", discovered.Select(b => $"[{b.Order}] {b.Name}"));
                Plugin.Log?.LogInfo($"[TartessianFramework] Discovered {discovered.Count} IPortSystemBuilder module(s): {summary}");
            }

            return cachedBuilders;
        }

        private static void RunBuildersForIsland(PortContext ctx, List<IPortSystemBuilder> builders)
        {
            if (builders == null || builders.Count == 0)
                return;

            for (int i = 0; i < builders.Count; i++)
            {
                IPortSystemBuilder builder = builders[i];
                try
                {
                    builder.Build(ctx);

                    // Keep ctx.Port and ctx.Market automatically populated for downstream builders
                    if (!ctx.Port) ctx.Port = ctx.Root.GetComponentInChildren<Port>(true);
                    if (!ctx.Market) ctx.Market = ctx.Root.GetComponentInChildren<IslandMarket>(true);
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogError(
                        $"[TartessianFramework] [{ctx.Def.DisplayName}] Builder '{builder.Name}' (Order={builder.Order}) threw an exception — isolating failure and continuing:\n{ex}");
                }
            }
        }

        // =====================================================================
        // Post-Build Port, Market, TraderBoat & CargoCarrier Registration
        // =====================================================================
        private static void FinalizePortRegistration(PortContext ctx)
        {
            if (!ctx.Port) ctx.Port = ctx.Root.GetComponentInChildren<Port>(true);
            if (!ctx.Market) ctx.Market = ctx.Root.GetComponentInChildren<IslandMarket>(true);

            if (ctx.Port)
            {
                PortRegistryPatches.EnsureRegistryCapacity(minPortCapacity: ctx.PortIndex + 1);
                ctx.Port.portIndex = ctx.PortIndex;
                Port.ports[ctx.PortIndex] = ctx.Port;

                if (ctx.Horizon && !ctx.Horizon.economy && ctx.Port.island)
                    ctx.Horizon.economy = ctx.Port.island;

                EnsureCargoCarrier(ctx.PortIndex, ctx.Def.Currency);
            }

            if (ctx.Market)
            {
                PortRegistryPatches.EnsureMarketArrays(ctx.Market);
                RegisterMarketWithTraderBoats(ctx.Def.Region, ctx.Market);
            }
        }

        private static void EnsureCargoCarrier(int portIndex, Currency currency)
        {
            try
            {
                if (CargoCarrier.carriers != null && portIndex < CargoCarrier.carriers.Length && CargoCarrier.carriers[portIndex] != null)
                    return;

                GameObject carriersRoot = GameObject.Find(
                    "_shifting world/OVRPlayerController (observer)/head (cam)/OVRCameraRig/TrackingSpace/LeftHandAnchor/LeftControllerAnchor/touch grabber (left)/Go Pointer/cargo carriers");
                if (!carriersRoot)
                {
                    var existing = UnityEngine.Object.FindObjectOfType<CargoCarrier>();
                    if (existing) carriersRoot = existing.gameObject;
                }

                if (!carriersRoot) return;

                var carrier = carriersRoot.AddComponent<CargoCarrier>();
                carrier.portIndex = portIndex;
                carrier.currency = currency;
                carrier.transportPriceMult = 2f;
                carrier.storagePriceMult = 1f;

                if (CargoCarrier.carriers == null || CargoCarrier.carriers.Length <= portIndex)
                    PortRegistryPatches.EnsureRegistryCapacity(minPortCapacity: portIndex + 1);
                if (CargoCarrier.carriers != null && CargoCarrier.carriers[portIndex] == null)
                {
                    MethodInfo awake = AccessTools.Method(typeof(CargoCarrier), "Awake");
                    awake?.Invoke(carrier, null);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[TartessianFramework] Could not attach CargoCarrier for portIndex={portIndex}: {ex.Message}");
            }
        }

        private static void RegisterMarketWithTraderBoats(PortRegion region, IslandMarket market)
        {
            if (!market) return;

            string regionTag = region switch
            {
                PortRegion.alankh => "(A)",
                PortRegion.emerald => "(E)",
                PortRegion.medi => "(M)",
                _ => null
            };
            if (regionTag == null) return;

            int attached = 0;
            foreach (TraderBoat boat in UnityEngine.Object.FindObjectsOfType<TraderBoat>())
            {
                if (!boat || string.IsNullOrEmpty(boat.name)) continue;
                if (boat.name.IndexOf(regionTag, StringComparison.OrdinalIgnoreCase) < 0) continue;

                IslandMarket[] dests = boat.destinations ?? Array.Empty<IslandMarket>();
                if (dests.Contains(market)) continue;

                Array.Resize(ref dests, dests.Length + 1);
                dests[dests.Length - 1] = market;
                boat.destinations = dests;

                if (boat.carriedPriceReports == null || boat.carriedPriceReports.Length <= market.GetPortIndex())
                    boat.carriedPriceReports = PortRegistryPatches.ResizePriceReports(
                        boat.carriedPriceReports, Math.Max(PortRegistryPatches.PortCapacity, market.GetPortIndex() + 1));

                attached++;
            }

            if (attached > 0)
                Plugin.Log?.LogInfo($"[TartessianFramework] Connected '{market.GetPortName()}' market to {attached} '{regionTag}' TraderBoat(s).");
        }

        private static void WireInterIslandDestinations()
        {
            FieldInfo destField = AccessTools.Field(typeof(Port), "destinationPorts");
            if (destField == null) return;

            var activePorts = SpawnedContexts.Where(c => c.Port != null).Select(c => c.Port).ToList();
            if (activePorts.Count <= 1) return;

            foreach (Port port in activePorts)
            {
                var current = (destField.GetValue(port) as Port[] ?? Array.Empty<Port>())
                    .Where(p => p != null && p != port)
                    .ToList();

                bool changed = false;
                foreach (Port sibling in activePorts)
                {
                    if (sibling != port && !current.Contains(sibling))
                    {
                        current.Add(sibling);
                        changed = true;
                    }
                }

                if (changed)
                    destField.SetValue(port, current.ToArray());
            }
        }

        // =====================================================================
        // Bundle, Shaders, Markers, Terrain, Crest Depth Cache & IslandHorizon
        // (100% preserved from working Plugin.cs + marker collider protection)
        // =====================================================================
        /// <summary>Returns the cached <c>tartessian_isles</c> AssetBundle, loading it once if needed.</summary>
        public static AssetBundle GetOrLoadBundle() => LoadBundle();

        private static AssetBundle LoadBundle()
        {
            if (bundle) return bundle;

            string pluginDir = Path.GetDirectoryName(Plugin.Instance.Info.Location) ?? Paths.PluginPath;
            string bundlePath = Path.Combine(pluginDir, BundleFileName);
            if (File.Exists(bundlePath))
                bundle = AssetBundle.LoadFromFile(bundlePath);

            if (!bundle)
            {
                Plugin.Log?.LogWarning(
                    $"[TartessianFramework] AssetBundle not found at '{bundlePath}'. Build it in Unity: Tools > Tartessian Isles > Puerto Monteblanco Generator.");
            }
            return bundle;
        }

        private static void SetupMarkers(Transform root)
        {
            Transform waterRef = root.Find("editor_water_ref");
            if (waterRef) waterRef.gameObject.SetActive(false);

            bool showMarkers = Plugin.ShowZoneMarkers != null && Plugin.ShowZoneMarkers.Value;
            Transform zoneMarkers = root.Find("zone_markers");
            if (zoneMarkers)
            {
                zoneMarkers.gameObject.SetActive(showMarkers);
                if (showMarkers)
                    RepairMissingMarkerMaterials(zoneMarkers);
            }

            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (!t || t == root || string.IsNullOrEmpty(t.name)) continue;

                bool isWindow = t.name.StartsWith("marker_window_", StringComparison.OrdinalIgnoreCase);
                bool isFallbackGizmo =
                    string.Equals(t.name, "mooring_fallback", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t.name, "npc_capsule_fallback", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t.name, "prop_fallback", StringComparison.OrdinalIgnoreCase);

                if ((IsGameplayMarkerName(t.name) && !isWindow) || isFallbackGizmo)
                {
                    var mr = t.GetComponent<MeshRenderer>();
                    if (!mr) continue;

                    if (!showMarkers)
                    {
                        mr.enabled = false;
                    }
                    else
                    {
                        RepairMissingMarkerMaterial(mr);
                    }
                }
            }
        }

        private static void RepairMissingMarkerMaterials(Transform parent)
        {
            foreach (MeshRenderer mr in parent.GetComponentsInChildren<MeshRenderer>(true))
                RepairMissingMarkerMaterial(mr);
        }

        private static Material cachedDebugZoneMat;

        private static void RepairMissingMarkerMaterial(MeshRenderer mr)
        {
            if (!mr) return;
            Material m = mr.sharedMaterial;
            if (m != null && m.shader != null && m.shader.name != "Hidden/InternalErrorShader")
                return;

            if (!cachedDebugZoneMat)
            {
                Shader sh = Shader.Find("Standard") ?? Shader.Find("Diffuse");
                if (!sh) return;
                cachedDebugZoneMat = new Material(sh)
                {
                    name = "tartessian_debug_marker_fallback",
                    color = new Color(0.25f, 0.75f, 0.95f, 0.25f)
                };
                if (cachedDebugZoneMat.HasProperty("_Mode"))
                {
                    cachedDebugZoneMat.SetFloat("_Mode", 2f);
                    cachedDebugZoneMat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                    cachedDebugZoneMat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    cachedDebugZoneMat.SetInt("_ZWrite", 0);
                    cachedDebugZoneMat.DisableKeyword("_ALPHATEST_ON");
                    cachedDebugZoneMat.EnableKeyword("_ALPHABLEND_ON");
                    cachedDebugZoneMat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
                    cachedDebugZoneMat.renderQueue = 3000;
                }
            }
            mr.sharedMaterial = cachedDebugZoneMat;
        }

        private static void SetupGround(GameObject go)
        {
            int depthLayer = LayerMask.NameToLayer(DepthLayerName);
            PhysicMaterial wood = Resources.FindObjectsOfTypeAll<PhysicMaterial>().FirstOrDefault(m => m.name == "Wood");
            Dictionary<string, TerrainLayer> gameLayers = Resources.FindObjectsOfTypeAll<TerrainLayer>()
                .Where(l => l != null)
                .GroupBy(l => l.name)
                .ToDictionary(g => g.Key, g => g.First());

            float pixelError = Plugin.TerrainPixelError != null ? Plugin.TerrainPixelError.Value : 4f;

            foreach (Terrain t in go.GetComponentsInChildren<Terrain>(true))
            {
                if (!t.terrainData)
                {
                    t.enabled = false;
                    continue;
                }

                t.gameObject.layer = depthLayer;
                t.gameObject.tag = "Terrain";
                if (!t.GetComponent<TerrainLayerFix>()) t.gameObject.AddComponent<TerrainLayerFix>();
                t.heightmapPixelError = pixelError;
                // CRITICAL: Sailwind's Unity 2019.1 build does not include instanced terrain shader variants;
                // drawInstanced = true makes the entire Terrain invisible in-game!
                t.drawInstanced = false;

                var col = t.GetComponent<TerrainCollider>();
                if (col && wood) col.sharedMaterial = wood;

                TerrainData td = t.terrainData;
                if (td && td.terrainLayers != null)
                {
                    string[] missing = td.terrainLayers
                        .Where(l => l && !gameLayers.ContainsKey(l.name))
                        .Select(l => l.name)
                        .ToArray();

                    td.terrainLayers = td.terrainLayers
                        .Select(l => l && gameLayers.TryGetValue(l.name, out TerrainLayer gl) ? gl : l)
                        .ToArray();

                    if (missing.Length > 0)
                        Plugin.Log?.LogWarning($"[TartessianFramework] {go.name}: custom/non-vanilla TerrainLayers kept from bundle: {string.Join(", ", missing)}");
                }
            }

            foreach (MeshCollider mc in go.GetComponentsInChildren<MeshCollider>(true))
            {
                if (!mc || IsInsideGameplayMarker(mc.transform, go.transform))
                    continue;

                mc.gameObject.tag = "Stone";

                // Only coastal/large geometry needs the Crest TerrainDepth layer;
                // keep trees, fences, barrels, crates & small props off TerrainDepth.
                if (!IsNonDepthProp(mc.transform, go.transform))
                    mc.gameObject.layer = depthLayer;
            }
        }

        private static bool IsNonDepthProp(Transform t, Transform root)
        {
            for (Transform cur = t; cur && cur != root; cur = cur.parent)
            {
                string n = cur.name;
                if (string.IsNullOrEmpty(n)) continue;
                string l = n.ToLowerInvariant();
                if (l.Contains("tree") || l.Contains("trunk") || l.Contains("bush") ||
                    l.Contains("cypress") || l.Contains("pine") || l.Contains("spruce") ||
                    l.Contains("olive") || l.Contains("barrel") || l.Contains("crate") ||
                    l.Contains("fence") || l.Contains("amphora") || l.Contains("sack") ||
                    l.Contains("planter") || l.Contains("street_lamp") || l.Contains("lantern") ||
                    l.Contains("vineyard"))
                    return true;
            }
            return false;
        }

        private static bool IsGameplayMarkerName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.StartsWith("marker_", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("item_slot_", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "keeper_pos", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "keeper_home_pos", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsInsideGameplayMarker(Transform t, Transform root)
        {
            for (Transform cur = t; cur && cur != root; cur = cur.parent)
            {
                if (IsGameplayMarkerName(cur.name) ||
                    string.Equals(cur.name, "windmill_blades", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cur.name, "windmill_sails", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static void SetupDepthCache(GameObject go)
        {
            if (go.transform.Find("depth")) return;

            var bounds = new Bounds(go.transform.position, Vector3.zero);
            float terrainSize = 0f;
            foreach (Terrain t in go.GetComponentsInChildren<Terrain>(true))
            {
                if (!t || !t.terrainData) continue;
                var tb = new Bounds(t.GetPosition() + t.terrainData.size * 0.5f, t.terrainData.size);
                bounds.Encapsulate(tb);
                terrainSize = Mathf.Max(terrainSize, t.terrainData.size.x, t.terrainData.size.z);
            }

            float footprint = Mathf.Min(Mathf.Max(terrainSize * 1.6f, 600f), 3000f);

            var depth = new GameObject("depth");
            depth.transform.SetParent(go.transform, false);
            depth.transform.position = new Vector3(bounds.center.x, go.transform.position.y, bounds.center.z);
            Vector3 ls = go.transform.lossyScale;
            depth.transform.localScale = new Vector3(
                ls.x != 0f ? footprint / ls.x : footprint,
                1f,
                ls.z != 0f ? footprint / ls.z : footprint);

            var cache = depth.AddComponent<Crest.OceanDepthCache>();
            cache._layerNames = new[] { DepthLayerName };
            cache._resolution = 512;
            depth.AddComponent<DepthCacheFixer>();
        }

        private static IslandHorizon SetupHorizon(GameObject go, int islandIndex)
        {
            var h = go.GetComponent<IslandHorizon>();
            if (!h) h = go.AddComponent<IslandHorizon>();

            h.islandIndex = islandIndex;
            h.attenuateWaves = true;

            PortRegistryPatches.EnsureRegistryCapacity(minIslandCapacity: islandIndex + 1);
            Refs.islands[islandIndex] = go.transform;
            RegisterSimpleTidesOffsetIfPresent(islandIndex);
            return h;
        }

        /// <summary>
        /// Soft compatibility with SimpleTides (if installed): registers a safe negative tide offset (-0.55 m)
        /// in <c>SimpleTides.Dictionaries.islandOffsets</c> (same mechanism SimpleTides uses for vanilla low-dock
        /// islands 8, 20, 26) so high tide in Region Medi does not flood Puerto Monteblanco's ~1.0 m quay.
        /// </summary>
        private static void RegisterSimpleTidesOffsetIfPresent(int islandIndex)
        {
            try
            {
                Type dictType = AccessTools.TypeByName("SimpleTides.Dictionaries");
                if (dictType == null) return;

                FieldInfo field = AccessTools.Field(dictType, "islandOffsets");
                if (field?.GetValue(null) is Dictionary<int, float> offsets && !offsets.ContainsKey(islandIndex))
                {
                    offsets[islandIndex] = -0.95f;
                    Plugin.Log?.LogInfo(
                        $"[TartessianFramework] SimpleTides detected: registered pier tide offset -0.95m (raises island +0.95m) for islandIndex={islandIndex}.");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[TartessianFramework] SimpleTides compatibility hook skipped: {ex.Message}");
            }
        }

        public static void FixShaders(Transform root)
        {
            if (!root) return;

            foreach (Renderer r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!r || r.sharedMaterials == null) continue;
                foreach (Material m in r.sharedMaterials)
                {
                    if (m && m.shader && Shader.Find(m.shader.name) is Shader s)
                        m.shader = s;
                }
            }

            foreach (Terrain t in root.GetComponentsInChildren<Terrain>(true))
            {
                if (t && t.materialTemplate && t.materialTemplate.shader && Shader.Find(t.materialTemplate.shader.name) is Shader s)
                    t.materialTemplate.shader = s;
            }
        }
    }
}
