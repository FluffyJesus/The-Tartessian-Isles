using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TheTartessianIsles.CustomGoods;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Universal retail shop builder supporting any <c>marker_shop_&lt;shopType&gt;_*</c> marker hierarchy defined in
    /// <c>PORT_MARKERS_SPEC.md</c>.
    /// <para>
    /// Uses vanilla <see cref="ShopArea"/>, <see cref="Shopkeeper"/>, and <see cref="ShopItemSpawner"/> so every displayed
    /// <see cref="ShipItem"/> stays cleanly unsold (<c>!sold</c>, never registered in <see cref="SaveLoadManager"/> until
    /// bought), hides outside 07:00–18:00 (unless <c>drinks</c>/<c>tavern</c>), and respawns naturally after purchase.
    /// </para>
    /// </summary>
    public sealed class ShopBuilder : IPortSystemBuilder
    {
        public string Name => "ShopBuilder";
        public int Order => 20;

        private const int IgnoreRaycastLayer = 2;
        private static readonly Vector3 DefaultShopAreaSize = new Vector3(5f, 3f, 4f);

        private static readonly FieldInfo ShopAreaKeeperField = AccessTools.Field(typeof(ShopArea), "keeper");
        private static readonly FieldInfo ShopkeeperParentRegionField = AccessTools.Field(typeof(Shopkeeper), "parentRegion");
        private static readonly FieldInfo ShopkeeperShopField = AccessTools.Field(typeof(Shopkeeper), "shop");
        private static readonly FieldInfo ShopkeeperEconomyField = AccessTools.Field(typeof(Shopkeeper), "economy");
        private static readonly FieldInfo ShopkeeperHomePosField = AccessTools.Field(typeof(Shopkeeper), "homePos");

        public void Build(PortContext ctx)
        {
            if (ctx == null || !ctx.Root || ctx.Def == null)
                return;

            List<GameObject> shopMarkers = ctx.FindMarkersByPrefix("marker_shop_");
            if (shopMarkers.Count == 0)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] No 'marker_shop_*' markers found — skipping retail shops.");
                return;
            }

            if (PrefabsDirectory.instance == null || PrefabsDirectory.instance.directory == null)
            {
                ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] PrefabsDirectory.instance is not ready — cannot populate retail shops.");
                return;
            }

            // Ensure ctx.Horizon.economy exists (required by Shopkeeper.Start())
            IslandEconomy economy = EnsureIslandEconomy(ctx);
            Region regionComponent = ResolveOrCreateRegion(ctx);

            // Vanilla Shopkeeper.Start() executes:
            //   Refs.islands[transform.parent.GetComponent<IslandSceneryScene>().parentIslandIndex].GetComponent<IslandHorizon>().economy
            // A single IslandSceneryScene container parented at ctx.Root (localPosition = zero) satisfies that lookup
            // cleanly with zero drift and zero NREs.
            GameObject sceneryHost = EnsureShopSceneryHost(ctx);

            int builtShops = 0;
            int totalSlots = 0;

            for (int i = 0; i < shopMarkers.Count; i++)
            {
                GameObject marker = shopMarkers[i];
                if (!marker) continue;

                try
                {
                    int slots = BuildSingleShop(ctx, marker, sceneryHost, economy, regionComponent);
                    builtShops++;
                    totalSlots += slots;
                }
                catch (Exception ex)
                {
                    ctx.Log?.LogError($"[{Name}] [{ctx.Def.DisplayName}] Failed to build shop '{marker.name}':\n{ex}");
                }
            }

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Built {builtShops} retail shop(s) with {totalSlots} active ShopItemSpawner slot(s) (region={ctx.Def.Region}).");
        }

        private int BuildSingleShop(
            PortContext ctx,
            GameObject shopMarker,
            GameObject sceneryHost,
            IslandEconomy economy,
            Region regionComponent)
        {
            ctx.HideMarkerVisuals(shopMarker);

            string shopType = ParseShopType(shopMarker.name);
            bool openAtNight = IsNightShop(shopType);

            Vector3 areaCenter;
            Vector3 areaSize;
            Quaternion areaRot;
            ExtractTriggerBounds(shopMarker, DefaultShopAreaSize, out areaCenter, out areaSize, out areaRot);

            // 1. Create ShopArea (layer = 2, kinematic Rigidbody, BoxCollider trigger, initialized itemsForSale list)
            var shopAreaObj = new GameObject($"shop_area_{shopMarker.name}");
            shopAreaObj.SetActive(false);
            shopAreaObj.layer = IgnoreRaycastLayer;
            shopAreaObj.transform.SetParent(shopMarker.transform, false);
            shopAreaObj.transform.position = areaCenter;
            shopAreaObj.transform.rotation = areaRot;
            shopAreaObj.transform.localScale = Vector3.one;

            var areaRb = shopAreaObj.AddComponent<Rigidbody>();
            areaRb.isKinematic = true;
            areaRb.useGravity = false;

            var areaCol = shopAreaObj.AddComponent<BoxCollider>();
            areaCol.isTrigger = true;
            areaCol.center = Vector3.zero;
            areaCol.size = areaSize;

            var shopArea = shopAreaObj.AddComponent<ShopArea>();
            shopArea.openAtNight = openAtNight;
            shopArea.itemsForSale = new List<ShipItem>();

            // 2. Create Shopkeeper (child of sceneryHost so transform.parent.GetComponent<IslandSceneryScene>() works!)
            Shopkeeper keeper = BuildShopkeeper(ctx, shopMarker, sceneryHost, shopArea, economy, regionComponent);
            if (keeper)
            {
                ShopAreaKeeperField?.SetValue(shopArea, keeper);
            }

            // Activate ShopArea first so it is ready when ShopItemSpawners instantiate ShipItems inside its trigger.
            shopAreaObj.SetActive(true);
            if (keeper)
            {
                keeper.gameObject.SetActive(true);
                keeper.RegisterShop(shopArea);
            }

            // 3. Populate item slots (from explicit item_slot_* children, or an automatic fallback grid inside ShopArea)
            List<GameObject> slotMarkers = ctx.FindChildMarkersByPrefix(shopMarker, "item_slot_");
            int[] pool = GetItemPoolForShop(shopType, ctx.Def.Region);
            int spawnedSlots = 0;

            if (slotMarkers.Count > 0)
            {
                for (int i = 0; i < slotMarkers.Count; i++)
                {
                    GameObject slotMarker = slotMarkers[i];
                    if (!slotMarker) continue;
                    ctx.HideMarkerVisuals(slotMarker);

                    // Unconditionally disable any static 3D item preview MeshRenderer on item_slot_* (from turnkey vanilla stalls)
                    // even when ShowZoneMarkers == true, so it never overlaps the live spawned ShipItem Rigidbody.
                    var previewMr = slotMarker.GetComponent<MeshRenderer>();
                    if (previewMr) previewMr.enabled = false;

                    int prefabIndex = ResolveSlotPrefabIndex(slotMarker.name, pool, i, ctx.Def.Region);
                    if (AttachShopItemSpawner(slotMarker.transform, shopAreaObj.transform, prefabIndex, openAtNight, ctx))
                        spawnedSlots++;
                }
            }
            else
            {
                ctx.Log?.LogInfo(
                    $"[{Name}] [{ctx.Def.DisplayName}] Shop '{shopMarker.name}' has no 'item_slot_*' children — generating fallback grid inside ShopArea.");
                spawnedSlots = BuildFallbackGridSpawners(shopAreaObj.transform, areaSize, pool, openAtNight, ctx);
            }

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Shop '{shopMarker.name}' (type='{shopType}', openAtNight={openAtNight}) -> {spawnedSlots} item slot(s).");

            return spawnedSlots;
        }

        private Shopkeeper BuildShopkeeper(
            PortContext ctx,
            GameObject shopMarker,
            GameObject sceneryHost,
            ShopArea shopArea,
            IslandEconomy economy,
            Region regionComponent)
        {
            GameObject keeperMarker = ctx.FindChildMarker(shopMarker, "keeper_pos");
            GameObject homeMarker = ctx.FindChildMarker(shopMarker, "keeper_home_pos");

            if (keeperMarker)
            {
                ctx.HideMarkerVisuals(keeperMarker);
            }
            else
            {
                ctx.Log?.LogInfo(
                    $"[{Name}] [{ctx.Def.DisplayName}] Shop '{shopMarker.name}' missing 'keeper_pos' — placing Shopkeeper at shop center.");
            }

            if (homeMarker)
                ctx.HideMarkerVisuals(homeMarker);

            Vector3 keeperPos = keeperMarker ? keeperMarker.transform.position : shopArea.transform.position;
            Quaternion keeperRot = keeperMarker ? keeperMarker.transform.rotation : shopMarker.transform.rotation;

            var keeperObj = new GameObject($"shopkeeper_{shopMarker.name}");
            keeperObj.SetActive(false);
            keeperObj.layer = IgnoreRaycastLayer;
            keeperObj.transform.SetParent(sceneryHost.transform, false);
            keeperObj.transform.position = keeperPos;
            keeperObj.transform.rotation = keeperRot;
            keeperObj.transform.localScale = Vector3.one;

            // CRITICAL: ShopArea.Update() calls `keeper.GetComponent<Renderer>().isVisible` directly on keeper.gameObject
            // AND toggles `keeper.gameObject.SetActive(false/true)` between 18:00 and 07:00!
            // If keeper_pos contains an authored 3D NPC visual child (from PortMarkersPaletteWindow), reparent it under
            // keeperObj so day/night working hours hide/show the actual 3D shopkeeper and animate breathing/head-look.
            bool movedAuthoredNpc = MoveAuthoredNpcIntoKeeper(keeperMarker, keeperObj);
            EnsureKeeperRenderer(keeperObj, ctx.Def.Region, hasAuthoredChildVisual: movedAuthoredNpc);
            if (movedAuthoredNpc)
            {
                AtmosphereAndNpcBuilder.AttachAnimationsToMarkerIfAuthored(keeperObj, shopMarker.name.GetHashCode() & 0x7FFF);
            }

            // Trigger collider so players holding sold items can sell them to this Shopkeeper via OnTriggerEnter.
            var sellTrigger = keeperObj.AddComponent<SphereCollider>();
            sellTrigger.isTrigger = true;
            sellTrigger.center = new Vector3(0f, 1.0f, 0f);
            sellTrigger.radius = 1.6f;

            // Home position transform (used by Shopkeeper.Start(): `transform.parent.InverseTransformPoint(homePos.position)`)
            Transform homeTransform;
            if (homeMarker)
            {
                homeTransform = homeMarker.transform;
            }
            else
            {
                var homeObj = new GameObject($"home_{shopMarker.name}");
                homeObj.transform.SetParent(sceneryHost.transform, false);
                homeObj.transform.position = keeperPos;
                homeObj.transform.rotation = keeperRot;
                homeTransform = homeObj.transform;
            }

            var keeper = keeperObj.AddComponent<Shopkeeper>();
            ShopkeeperParentRegionField?.SetValue(keeper, regionComponent);
            ShopkeeperShopField?.SetValue(keeper, shopArea);
            ShopkeeperEconomyField?.SetValue(keeper, economy);
            ShopkeeperHomePosField?.SetValue(keeper, homeTransform);

            return keeper;
        }

        private static bool MoveAuthoredNpcIntoKeeper(GameObject keeperMarker, GameObject keeperObj)
        {
            if (!keeperMarker || !keeperObj)
                return false;

            var visualChildren = new List<Transform>();
            for (int i = 0; i < keeperMarker.transform.childCount; i++)
            {
                Transform child = keeperMarker.transform.GetChild(i);
                if (child && child.GetComponentInChildren<Renderer>(true) != null)
                    visualChildren.Add(child);
            }

            if (visualChildren.Count == 0)
                return false;

            for (int i = 0; i < visualChildren.Count; i++)
            {
                Transform child = visualChildren[i];
                Vector3 localPos = child.localPosition;
                Quaternion localRot = child.localRotation;
                Vector3 localScale = child.localScale;
                child.SetParent(keeperObj.transform, false);
                child.localPosition = localPos;
                child.localRotation = localRot;
                child.localScale = localScale;
                child.gameObject.SetActive(true);
            }

            return true;
        }

        /// <summary>
        /// Ensures a <see cref="MeshRenderer"/> exists directly on <paramref name="keeperObj"/> so
        /// <see cref="ShopArea.Update"/>'s <c>keeper.GetComponent&lt;Renderer&gt;().isVisible</c> is always valid.
        /// Renders a lightweight placeholder silhouette only if no custom NPC mesh is already present and debug markers are on.
        /// </summary>
        private static void EnsureKeeperRenderer(GameObject keeperObj, PortRegion region, bool hasAuthoredChildVisual = false)
        {
            if (keeperObj.GetComponent<Renderer>())
                return;

            var mf = keeperObj.AddComponent<MeshFilter>();
            var mr = keeperObj.AddComponent<MeshRenderer>();

            if (!hasAuthoredChildVisual)
            {
                GameObject temp = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                mf.sharedMesh = temp.GetComponent<MeshFilter>().sharedMesh;
                UnityEngine.Object.DestroyImmediate(temp);

                Shader shader = Shader.Find("Standard") ?? Shader.Find("Diffuse");
                if (shader)
                {
                    Color tunicColor = region == PortRegion.alankh
                        ? new Color(0.68f, 0.24f, 0.16f)
                        : new Color(0.24f, 0.36f, 0.50f);
                    mr.sharedMaterial = new Material(shader) { color = tunicColor };
                }
            }

            bool showPlaceholder = !hasAuthoredChildVisual && Plugin.ShowZoneMarkers != null && Plugin.ShowZoneMarkers.Value;
            mr.enabled = showPlaceholder;
        }

        private int BuildFallbackGridSpawners(
            Transform shopAreaTransform,
            Vector3 areaSize,
            int[] pool,
            bool openAtNight,
            PortContext ctx)
        {
            if (pool == null || pool.Length == 0)
                return 0;

            int count = Mathf.Min(pool.Length, 6);
            int cols = Mathf.Min(3, count);
            int rows = Mathf.CeilToInt((float)count / cols);

            float spanX = Mathf.Min(areaSize.x * 0.6f, 2.2f);
            float spanZ = Mathf.Min(areaSize.z * 0.5f, 1.4f);
            float baseY = -areaSize.y * 0.5f + 0.9f;

            int created = 0;
            for (int i = 0; i < count; i++)
            {
                int col = i % cols;
                int row = i / cols;

                float x = cols > 1 ? Mathf.Lerp(-spanX * 0.5f, spanX * 0.5f, (float)col / (cols - 1)) : 0f;
                float z = rows > 1 ? Mathf.Lerp(-spanZ * 0.5f, spanZ * 0.5f, (float)row / (rows - 1)) : 0f;

                Vector3 worldPos = shopAreaTransform.TransformPoint(new Vector3(x, baseY, z));
                if (AttachShopItemSpawner($"auto_slot_{i:D2}", worldPos, shopAreaTransform.rotation, shopAreaTransform, pool[i], openAtNight, ctx))
                    created++;
            }

            return created;
        }

        private bool AttachShopItemSpawner(
            Transform slotTransform,
            Transform spawnerParent,
            int prefabIndex,
            bool availableAtNight,
            PortContext ctx)
        {
            return AttachShopItemSpawner(
                slotTransform.name,
                slotTransform.position,
                slotTransform.rotation,
                spawnerParent,
                prefabIndex,
                availableAtNight,
                ctx);
        }

        /// <summary>
        /// Creates a dedicated child-less <see cref="ShopItemSpawner"/> host at the requested world pose.
        /// Using vanilla <see cref="ShopItemSpawner"/> guarantees:
        /// <list type="bullet">
        ///   <item>Child count is strictly 0 at <c>Start()</c>.</item>
        ///   <item>Spawned <see cref="ShipItem"/> stays <c>sold == false</c> and unregistered in <see cref="SaveLoadManager"/>.</item>
        ///   <item><see cref="Shopkeeper.GetPrice"/> finds <c>item.transform.parent.GetComponent&lt;ShopItemSpawner&gt;()</c>.</item>
        ///   <item>Buying calls <see cref="ShipItem.Sell"/> which reparents to world and calls <c>RegisterToSave()</c>.</item>
        /// </list>
        /// </summary>
        private bool AttachShopItemSpawner(
            string slotName,
            Vector3 worldPosition,
            Quaternion worldRotation,
            Transform spawnerParent,
            int prefabIndex,
            bool availableAtNight,
            PortContext ctx)
        {
            GameObject itemPrefab = ResolveValidShipItemPrefab(prefabIndex);
            if (!itemPrefab)
            {
                ctx.Log?.LogWarning($"[{Name}] [{ctx.Def.DisplayName}] Prefab index {prefabIndex} is not a valid ShipItem in PrefabsDirectory — skipping slot '{slotName}'.");
                return false;
            }

            var spawnerObj = new GameObject($"spawner_{slotName}_{prefabIndex}");
            spawnerObj.SetActive(false);
            spawnerObj.layer = IgnoreRaycastLayer;
            spawnerObj.transform.SetParent(spawnerParent, false);
            spawnerObj.transform.position = worldPosition;
            spawnerObj.transform.rotation = worldRotation;
            spawnerObj.transform.localScale = Vector3.one;

            // ShopItemSpawner has [RequireComponent(typeof(MeshRenderer)), RequireComponent(typeof(MeshFilter))]
            spawnerObj.AddComponent<MeshFilter>();
            var mr = spawnerObj.AddComponent<MeshRenderer>();
            mr.enabled = false;

            var spawner = spawnerObj.AddComponent<ShopItemSpawner>();
            spawner.itemPrefab = itemPrefab;
            spawner.availableAtNight = availableAtNight;
            spawner.priceMult = 1f;

            spawnerObj.SetActive(true);
            return true;
        }

        private static GameObject ResolveValidShipItemPrefab(int prefabIndex)
        {
            if (PrefabsDirectory.instance == null || PrefabsDirectory.instance.directory == null)
                return null;
            if (prefabIndex <= 0 || prefabIndex >= PrefabsDirectory.instance.directory.Length)
                return null;

            GameObject prefab = PrefabsDirectory.instance.directory[prefabIndex];
            if (!prefab) return null;

            var shipItem = prefab.GetComponent<ShipItem>();
            var saveable = prefab.GetComponent<SaveablePrefab>();
            return (shipItem && saveable) ? prefab : null;
        }

        private static GameObject EnsureShopSceneryHost(PortContext ctx)
        {
            Transform existing = ctx.Root.transform.Find("tartessian_shop_scenery_host");
            if (existing)
            {
                var existingScenery = existing.GetComponent<IslandSceneryScene>();
                if (existingScenery) existingScenery.parentIslandIndex = ctx.IslandIndex;
                return existing.gameObject;
            }

            var host = new GameObject("tartessian_shop_scenery_host");
            host.transform.SetParent(ctx.Root.transform, false);
            host.transform.localPosition = Vector3.zero;
            host.transform.localRotation = Quaternion.identity;
            host.transform.localScale = Vector3.one;

            var scenery = host.AddComponent<IslandSceneryScene>();
            scenery.parentIslandIndex = ctx.IslandIndex;
            return host;
        }

        private static IslandEconomy EnsureIslandEconomy(PortContext ctx)
        {
            if (ctx.Horizon && ctx.Horizon.economy)
                return ctx.Horizon.economy;

            if (ctx.Port && ctx.Port.island)
            {
                if (ctx.Horizon) ctx.Horizon.economy = ctx.Port.island;
                return ctx.Port.island;
            }

            // Fallback minimal IslandEconomy on a direct child of ctx.Root if EconomyBuilder had no marker_port_center.
            var fallbackObj = new GameObject($"shop_fallback_economy_{ctx.Def.Id}");
            fallbackObj.SetActive(false);
            fallbackObj.transform.SetParent(ctx.Root.transform, false);

            var econ = fallbackObj.AddComponent<IslandEconomy>();
            econ.baseDemand = new int[Mathf.Max(Refs.goodCount, CustomGoodsRegistry.TotalGoodCount)];
            fallbackObj.SetActive(true);

            if (ctx.Horizon) ctx.Horizon.economy = econ;
            return econ;
        }

        private static Region ResolveOrCreateRegion(PortContext ctx)
        {
            foreach (Region r in UnityEngine.Object.FindObjectsOfType<Region>())
            {
                if (r && r.portRegion == ctx.Def.Region)
                    return r;
            }

            var helper = new GameObject($"tartessian_region_{ctx.Def.Region}");
            helper.transform.SetParent(ctx.Root.transform, false);
            var reg = helper.AddComponent<Region>();
            reg.portRegion = ctx.Def.Region;
            return reg;
        }

        private static string ParseShopType(string markerName)
        {
            // Expected pattern: marker_shop_<shopType>_* (e.g. marker_shop_food_01, marker_shop_tavern_01, marker_shop_general)
            const string prefix = "marker_shop_";
            if (string.IsNullOrEmpty(markerName))
                return "general";

            string trimmed = markerName.Trim();
            if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return "general";

            string rest = trimmed.Substring(prefix.Length);
            int sep = rest.IndexOf('_');
            string typeToken = (sep > 0 ? rest.Substring(0, sep) : rest).Trim().ToLowerInvariant();
            return string.IsNullOrEmpty(typeToken) ? "general" : typeToken;
        }

        private static bool IsNightShop(string shopType)
        {
            return string.Equals(shopType, "drinks", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(shopType, "tavern", StringComparison.OrdinalIgnoreCase);
        }

        private static int ResolveSlotPrefabIndex(string slotName, int[] pool, int slotIndex, PortRegion region)
        {
            // Optional suffix hint:
            // - Exact PrefabsDirectory ID from turnkey vanilla shops: item_slot_01_id152, item_slot_02_id39
            // - Human-readable item hint: item_slot_01_wine, item_slot_02_water, item_slot_03_oil
            if (!string.IsNullOrEmpty(slotName))
            {
                string lower = slotName.Trim().ToLowerInvariant();
                if (lower.StartsWith("item_slot_"))
                {
                    string[] parts = lower.Substring("item_slot_".Length).Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int p = 0; p < parts.Length; p++)
                    {
                        if (TryParseExplicitPrefabIdToken(parts[p], out int explicitId) &&
                            ResolveValidShipItemPrefab(explicitId) != null)
                        {
                            return explicitId;
                        }
                    }

                    if (parts.Length >= 2)
                    {
                        string hint = string.Join("_", parts, 1, parts.Length - 1);
                        if (TryResolveHintPrefabIndex(hint, region, out int hintedIndex))
                            return hintedIndex;
                    }
                    else if (parts.Length == 1 && !int.TryParse(parts[0], out _))
                    {
                        if (TryResolveHintPrefabIndex(parts[0], region, out int hintedIndex))
                            return hintedIndex;
                    }
                }
            }

            if (pool != null && pool.Length > 0)
                return pool[slotIndex % pool.Length];

            return 43; // bread fallback
        }

        private static bool TryParseExplicitPrefabIdToken(string token, out int prefabId)
        {
            prefabId = 0;
            if (string.IsNullOrEmpty(token) || token.Length < 3)
                return false;
            if (!token.StartsWith("id", StringComparison.OrdinalIgnoreCase))
                return false;

            return int.TryParse(token.Substring(2), out prefabId) && prefabId > 0;
        }

        // All indices verified directly against SailwindAssets/ExportedProject/Assets/GameObject/*.prefab
        private static int[] GetItemPoolForShop(string shopType, PortRegion region)
        {
            bool alankh = region == PortRegion.alankh;

            switch (shopType)
            {
                case "food":
                    return alankh
                        ? new[] { 42, 53, 46, 54, 43, 50, 147, 31, 32, 49 }       // date, goat cheese, tuna, lamb chop, bread, bun, orange, templefish, sunspot, coconut
                        : new[] { 147, 52, 53, 155, 43, 41, 36, 149, 150, 154 };  // orange, cheese, goat cheese, baguette, bread, sausage, trout, apple, carrot, chicken

                case "drinks":
                case "tavern":
                    // Includes small full bottles (59 wine, 57 honey beer, 56 coco wine) compatible with TavernRumorsDude!
                    return alankh
                        ? new[] { 56, 59, 55, 57, 10, 11, 13, 12 }                // coco wine, wine, water bottle, honey beer, barrel water, barrel rum, barrel wine, barrel beer
                        : new[] { 59, 57, 55, 56, 10, 13, 11, 12 };               // wine, honey beer, water bottle, coco wine, barrel water, barrel wine, barrel rum, barrel beer

                case "tools":
                    return new[] { 132, 131, 108, 166, 159, 158, 95, 104, 94, 70 }; // lantern oil, candle crate, firewood crate, oakum, hammer, axe, fishing rod, hooks crate, broom, bucket

                case "navigation":
                    return alankh
                        ? new[] { 80, 86, 90, 83, 92, 161, 167, 116, 115 }        // compass A, sun compass A, quadrant, chronometer A, chip log M, spyglass small, ink set, map A, map ocean
                        : new[] { 82, 90, 85, 92, 161, 160, 167, 118, 115 };      // compass M, quadrant, chronometer M, chip log M, spyglass small, spyglass big, ink set, map M, map ocean

                case "lamps":
                    return alankh
                        ? new[] { 110, 114, 130, 131, 132, 79 }                   // lantern A, lantern M, candle, candle crate, oil bottle, lamp hanger
                        : new[] { 114, 133, 130, 131, 132, 79 };                  // lantern M, lantern M big, candle, candle crate, oil bottle, lamp hanger

                case "fishing":
                    return alankh
                        ? new[] { 95, 104, 99, 385, 370, 381, 70 }                // rod, hooks crate, hook, salt barrel, slicing knife A, brining jar, bucket
                        : new[] { 95, 104, 99, 385, 372, 381, 70 };               // rod, hooks crate, hook, salt barrel, slicing knife M, brining jar, bucket

                case "furniture":
                    return alankh
                        ? new[] { 60, 107, 156, 382, 101, 102, 300, 323, 66, 78 } // bed A, stove A, pot, kettle A, mug clay, mug metal, pipe A, tobacco brown pack, table A, chair A
                        : new[] { 62, 105, 156, 384, 100, 101, 302, 320, 64, 74 }; // bed M, stove M, pot, kettle M, mug wood, mug clay, pipe M, tobacco white pack, table M, chair M

                case "luxury":
                    return new[] { 96, 97, 387, 388, 389, 373, 310, 316, 103, 135 }; // energy elixir, sleep elixir, tea boxes, coffee box, tobacco, gold mug, wind chimes

                case "general":
                default:
                    return alankh
                        ? new[] { 42, 53, 55, 56, 132, 110, 104, 95, 108, 166, 159, 90 }
                        : new[] { 53, 43, 55, 59, 132, 114, 104, 95, 108, 166, 159, 90 };
            }
        }

        private static bool TryResolveHintPrefabIndex(string hint, PortRegion region, out int prefabIndex)
        {
            bool alankh = region == PortRegion.alankh;
            switch (hint)
            {
                case "sherry": case "spiced_sherry": case "jerez": case "spiced_jerez":
                    prefabIndex = CustomGoodsRegistry.SpicedSherryBottlePrefabIndex; return true;
                case "barrel_sherry": case "barrel_spiced_sherry":
                    prefabIndex = CustomGoodsRegistry.SpicedSherryBarrelPrefabIndex; return true;
                case "cork": case "bale_cork":
                    prefabIndex = CustomGoodsRegistry.CorkBalePrefabIndex; return true;
                case "wine": prefabIndex = 59; return true;
                case "coco_wine": case "cocowine": prefabIndex = 56; return true;
                case "beer": case "ale": prefabIndex = 57; return true;
                case "rum": case "barrel_rum": prefabIndex = 11; return true;
                case "barrel_wine": prefabIndex = 13; return true;
                case "barrel_water": prefabIndex = 10; return true;
                case "water": case "water_bottle": prefabIndex = 55; return true;
                case "oil": case "lantern_oil": prefabIndex = 132; return true;
                case "candle": prefabIndex = 130; return true;
                case "candles": case "candle_crate": prefabIndex = 131; return true;
                case "lantern": case "lamp": prefabIndex = alankh ? 110 : 114; return true;
                case "big_lantern": prefabIndex = 133; return true;
                case "hanger": case "lamp_hanger": prefabIndex = 79; return true;
                case "quadrant": prefabIndex = 90; return true;
                case "compass": prefabIndex = alankh ? 80 : 82; return true;
                case "sun_compass": prefabIndex = 86; return true;
                case "chronometer": case "clock": prefabIndex = alankh ? 83 : 85; return true;
                case "chiplog": case "chip_log": case "log": prefabIndex = 92; return true;
                case "spyglass": prefabIndex = 161; return true;
                case "ink": case "ink_set": prefabIndex = 167; return true;
                case "map": prefabIndex = alankh ? 116 : 118; return true;
                case "ocean_map": prefabIndex = 115; return true;
                case "hooks": case "fishing_hooks": prefabIndex = 104; return true;
                case "hook": prefabIndex = 99; return true;
                case "rod": case "fishing_rod": prefabIndex = 95; return true;
                case "oakum": prefabIndex = 166; return true;
                case "hammer": prefabIndex = 159; return true;
                case "axe": prefabIndex = 158; return true;
                case "broom": prefabIndex = 94; return true;
                case "bucket": prefabIndex = 70; return true;
                case "firewood": case "wood": prefabIndex = 108; return true;
                case "cheese": prefabIndex = 52; return true;
                case "goat_cheese": case "goatcheese": prefabIndex = 53; return true;
                case "bread": prefabIndex = 43; return true;
                case "baguette": prefabIndex = 155; return true;
                case "orange": case "oranges": prefabIndex = 147; return true;
                case "crate_oranges": case "orange_bale": prefabIndex = 213; return true;
                case "apple": case "apples": prefabIndex = 149; return true;
                case "date": case "dates": prefabIndex = 42; return true;
                case "sausage": prefabIndex = 41; return true;
                case "fish": case "trout": prefabIndex = alankh ? 46 : 36; return true;
                case "tuna": prefabIndex = 46; return true;
                case "salt": prefabIndex = 385; return true;
                case "pot": prefabIndex = 156; return true;
                case "kettle": prefabIndex = alankh ? 382 : 384; return true;
                case "stove": prefabIndex = alankh ? 107 : 105; return true;
                case "bed": prefabIndex = alankh ? 60 : 62; return true;
                case "mug": prefabIndex = alankh ? 101 : 100; return true;
                case "pipe": prefabIndex = alankh ? 300 : 302; return true;
                case "tobacco": prefabIndex = alankh ? 323 : 320; return true;
                case "tea": prefabIndex = 387; return true;
                case "coffee": prefabIndex = 373; return true;
                case "elixir": prefabIndex = 96; return true;
                default:
                    prefabIndex = 0;
                    return false;
            }
        }

        private static void ExtractTriggerBounds(
            GameObject marker,
            Vector3 defaultSize,
            out Vector3 worldCenter,
            out Vector3 worldSize,
            out Quaternion worldRot)
        {
            worldRot = marker.transform.rotation;
            Vector3 lossy = marker.transform.lossyScale;
            Vector3 absScale = new Vector3(Mathf.Abs(lossy.x), Mathf.Abs(lossy.y), Mathf.Abs(lossy.z));

            var existingBox = marker.GetComponent<BoxCollider>();
            if (existingBox)
            {
                existingBox.enabled = false;
                worldCenter = marker.transform.TransformPoint(existingBox.center);
                worldSize = Vector3.Scale(existingBox.size, absScale);
            }
            else
            {
                bool isUnitScale =
                    Mathf.Approximately(absScale.x, 1f) &&
                    Mathf.Approximately(absScale.y, 1f) &&
                    Mathf.Approximately(absScale.z, 1f);

                worldSize = isUnitScale ? defaultSize : absScale;
                worldCenter = marker.transform.position;
            }

            worldSize = new Vector3(
                Mathf.Max(worldSize.x, 1.0f),
                Mathf.Max(worldSize.y, 1.0f),
                Mathf.Max(worldSize.z, 1.0f));
        }
    }
}
