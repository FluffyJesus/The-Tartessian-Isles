using System;
using System.Reflection;
using HarmonyLib;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.CustomGoods
{
    /// <summary>
    /// Deterministic registration of all custom wholesale goods (<see cref="Good"/>) and retail items
    /// (<see cref="ShipItemBottle"/>) introduced by The Tartessian Isles:
    /// <list type="bullet">
    ///   <item><b>Spiced Sherry (barrel)</b>: <c>goodIndex = 65</c>, <c>prefabIndex = 235</c> (native vanilla empty slot, 68 lbs).</item>
    ///   <item><b>Cork (bale)</b>: <c>goodIndex = 66</c>, <c>prefabIndex = 236</c> (native vanilla empty slot, 18 lbs).</item>
    ///   <item><b>Spiced Sherry (bottle)</b>: retail <see cref="ShipItemBottle"/>, <c>prefabIndex = 474</c> (2.5 lbs full / 0.75 lbs empty, 7 sips).</item>
    /// </list>
    /// Registers inside <see cref="PrefabsDirectory.Start"/> Postfix BEFORE <see cref="IslandMarket"/> preheat
    /// and <see cref="SaveLoadManager.LoadGame"/> execute.
    /// </summary>
    public static class CustomGoodsRegistry
    {
        public const int VanillaGoodCount = 65; // Refs.goodCount (indices 0..64)

        // Native round-trip slots via PrefabsDirectory.GoodToItemIndex (+170 for >30) & ItemToGoodIndex (-170 for >200).
        // Vanilla PrefabsDirectory.directory[235..239] are verified empty in the ocean.unity!
        public const int SpicedSherryGoodIndex = 65;
        public const int SpicedSherryBarrelPrefabIndex = 235;

        public const int CorkGoodIndex = 66;
        public const int CorkBalePrefabIndex = 236;

        public const int TotalGoodCount = 67; // Indices 0..66

        // Deterministic retail bottle prefab index in clean high range (avoids vanilla 0..389, Kemy's Furniture 400..600+, Swan 31600+)
        public const int SpicedSherryBottlePrefabIndex = 7474;
        public const int MinDirectoryCapacity = 7500;

        // Custom liquid index (vanilla Liquids.cs uses 0..13)
        public const int SpicedSherryLiquidId = 14;

        // Asset name inside 'tartessian_isles' AssetBundle
        public const string BottleBundleAssetName = "shipitem_spiced_sherry_bottle";

        // Spiced Sherry retail bottle physical & pricing parameters
        public const float BottleEmptyMass = 0.75f;       // ~0.75 lbs empty
        public const float BottleLiquidFullMass = 1.75f;  // 0.75 + 1.75 = 2.50 lbs full
        public const float BottleCapacity = 7f;           // 7 sips (in 6-8 range)
        public const int BottleRetailRawValue = 104;      // Medi rate 0.50 -> ~52 Cr base (~42 Cr mid-rep, ~26 Cr max rep 50% off)
        public const float BottleTargetHeight = 0.485f;   // Matches stylized Sailwind bottles (vanilla wine is ~0.53m)

        // Wholesale good physical & pricing parameters
        public const float SherryBarrelEmptyMass = 8f;    // + 60 liquid = 68 lbs (vanilla alcohol barrel standard)
        public const float SherryBarrelCapacity = 60f;
        public const int SherryBarrelRawValue = 960;      // Puerto Monteblanco export ~400 Crowns (~175 Lions)

        public const float CorkBaleMass = 18f;            // Ultra-light top-deck cargo (15-20 lbs spec)
        public const int CorkBaleRawValue = 1180;         // Puerto Monteblanco export ~490 Crowns (~215 Lions)

        // Vanilla source prefab indices (verified against SailwindAssets/ExportedProject/Assets/GameObject/*.prefab)
        private const int VanillaWineBarrelIndex = 13;
        private const int VanillaTeaCrateIndex = 5;       // Plain ShipItem + Good + SaveablePrefab (NO ShipItemCrate)
        private const int VanillaOrangesCrateIndex = 213; // Visual mesh + BoxCollider source for Cork bale
        private const int VanillaWineBottleIndex = 59;
        private const int VanillaCocoWineBottleIndex = 56;

        private static readonly FieldInfo BottleCapacityField = AccessTools.Field(typeof(ShipItemBottle), "capacity");
        private static readonly FieldInfo EconomyGoodsOrderField = AccessTools.Field(typeof(EconomyUI), "goodsOrder");

        private static GameObject templatesRoot;
        private static bool economyOrderRegistered;

        public static bool IsRegistered { get; private set; }
        public static GameObject SpicedSherryBarrelPrefab { get; private set; }
        public static GameObject CorkBalePrefab { get; private set; }
        public static GameObject SpicedSherryBottlePrefab { get; private set; }

        /// <summary>Exclusive upper bound of valid entries in <see cref="EconomyUIGoodsOrder.goods"/> (vanilla is 63).</summary>
        public static int EconomyOrderValidUpperBound { get; private set; } = 63;

        public static bool IsCustomGoodIndex(int goodIndex) =>
            goodIndex == SpicedSherryGoodIndex || goodIndex == CorkGoodIndex;

        public static bool IsCustomPrefabIndex(int prefabIndex) =>
            prefabIndex == SpicedSherryBarrelPrefabIndex ||
            prefabIndex == CorkBalePrefabIndex ||
            prefabIndex == SpicedSherryBottlePrefabIndex;

        /// <summary>
        /// Registers all custom prefabs into <see cref="PrefabsDirectory"/>, wires them into
        /// <see cref="EconomyUIGoodsOrder"/>, expands all existing market/economy arrays, and applies world demand.
        /// Idempotent and safe to call multiple times.
        /// </summary>
        public static void EnsureRegistered(PrefabsDirectory dir)
        {
            if (IsRegistered || !dir || dir.directory == null)
                return;

            try
            {
                EnsureDirectoryCapacity(dir, MinDirectoryCapacity);
                EnsureTemplatesRoot();

                SpicedSherryBarrelPrefab = BuildSpicedSherryBarrelPrefab(dir);
                CorkBalePrefab = BuildCorkBalePrefab(dir);
                SpicedSherryBottlePrefab = BuildSpicedSherryBottlePrefab(dir);

                RegisterPrefabSlot(dir, SpicedSherryBarrelPrefabIndex, SpicedSherryBarrelPrefab);
                RegisterPrefabSlot(dir, CorkBalePrefabIndex, CorkBalePrefab);
                RegisterPrefabSlot(dir, SpicedSherryBottlePrefabIndex, SpicedSherryBottlePrefab);

                RegisterIntoEconomyUIGoodsOrder();
                IsRegistered = true;

                Plugin.Log?.LogInfo(
                    $"[CustomGoods] Registered 3 custom prefabs cleanly: " +
                    $"Spiced Sherry Barrel (good={SpicedSherryGoodIndex}, prefab={SpicedSherryBarrelPrefabIndex}, 68 lbs), " +
                    $"Cork Bale (good={CorkGoodIndex}, prefab={CorkBalePrefabIndex}, {CorkBaleMass:F0} lbs), " +
                    $"Spiced Sherry Bottle (prefab={SpicedSherryBottlePrefabIndex}, {BottleEmptyMass + BottleLiquidFullMass:F2} lbs full / {BottleEmptyMass:F2} lbs empty, {BottleCapacity:F0} sips).");

                // Immediately expand all live vanilla markets, economies, and trader boats & apply world demand
                // BEFORE IslandMarket.DoPreheat() runs at end-of-frame!
                CustomGoodsSavePatches.UpgradeAllLiveEconomyStructures();
                WorldDemandPatcher.ApplyWorldDemandToAllMarkets();
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"[CustomGoods] Critical error during CustomGoodsRegistry.EnsureRegistered:\n{ex}");
            }
        }

        private static void EnsureTemplatesRoot()
        {
            if (templatesRoot) return;
            templatesRoot = new GameObject("TartessianCustomPrefabTemplates");
            // Keeping the container inactive ensures Awake()/Start() NEVER execute on our prefab templates,
            // while each template keeps activeSelf == true so UnityEngine.Object.Instantiate() spawns live active items!
            templatesRoot.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(templatesRoot);
        }

        private static void EnsureDirectoryCapacity(PrefabsDirectory dir, int minCapacity)
        {
            int target = Math.Max(dir.directory.Length, minCapacity);
            if (dir.directory.Length < target)
            {
                var arr = dir.directory;
                Array.Resize(ref arr, target);
                dir.directory = arr;
            }

            bool wasNull = dir.shipItems == null || dir.shipItems.Length == 0;
            if (dir.shipItems == null || dir.shipItems.Length < target)
            {
                var items = dir.shipItems ?? Array.Empty<ShipItem>();
                Array.Resize(ref items, target);
                if (wasNull)
                {
                    for (int i = 0; i < dir.directory.Length; i++)
                    {
                        if (dir.directory[i] != null)
                            items[i] = dir.directory[i].GetComponent<ShipItem>();
                    }
                }
                dir.shipItems = items;
            }
        }

        private static void RegisterPrefabSlot(PrefabsDirectory dir, int prefabIndex, GameObject prefab)
        {
            if (!prefab)
            {
                Plugin.Log?.LogWarning($"[CustomGoods] Cannot register null prefab at index {prefabIndex}.");
                return;
            }

            if (dir.directory[prefabIndex] != null && dir.directory[prefabIndex] != prefab)
            {
                Plugin.Log?.LogWarning(
                    $"[CustomGoods] PrefabsDirectory slot {prefabIndex} was already occupied by '{dir.directory[prefabIndex].name}' — overwriting with '{prefab.name}'.");
            }

            dir.directory[prefabIndex] = prefab;
            dir.shipItems[prefabIndex] = prefab.GetComponent<ShipItem>();
        }

        // =====================================================================
        // 1. Wholesale Good #1: Spiced Sherry Barrel (68 lbs, good 65 -> prefab 235)
        // =====================================================================
        private static GameObject BuildSpicedSherryBarrelPrefab(PrefabsDirectory dir)
        {
            GameObject source = SafeGetPrefab(dir, VanillaWineBarrelIndex);
            if (!source)
            {
                Plugin.Log?.LogError($"[CustomGoods] Vanilla wine barrel prefab [{VanillaWineBarrelIndex}] not found!");
                return null;
            }

            GameObject clone = UnityEngine.Object.Instantiate(source, templatesRoot.transform);
            clone.name = $"{SpicedSherryBarrelPrefabIndex} ({SpicedSherryGoodIndex}) barrel spiced sherry";
            clone.SetActive(true);

            var saveable = clone.GetComponent<SaveablePrefab>();
            if (saveable) saveable.prefabIndex = SpicedSherryBarrelPrefabIndex;

            var bottle = clone.GetComponent<ShipItemBottle>();
            if (bottle)
            {
                bottle.name = "spiced sherry";
                bottle.mass = SherryBarrelEmptyMass;
                bottle.value = SherryBarrelRawValue;
                bottle.category = TransactionCategory.bulkAlco;
                bottle.health = SherryBarrelCapacity;
                bottle.amount = SpicedSherryLiquidId;
                BottleCapacityField?.SetValue(bottle, SherryBarrelCapacity);
            }

            var good = clone.GetComponent<Good>();
            if (good)
            {
                good.nativeRegion = PortRegion.medi;
                good.requiredRepLevel = 0;
                good.sizeDescription = "standard barrel";
                good.uniqueOriginPort = -1;
                good.priceVariationMult = 1.15f;
            }

            // Give the barrel a warm toasted mahogany-oak tint so players can spot Sherry casks on deck
            TintRendererMaterials(clone, new Color(0.92f, 0.74f, 0.58f, 1f), "mat_spiced_sherry_barrel");

            return clone;
        }

        // =====================================================================
        // 2. Wholesale Good #2: Cork Bale (18 lbs, good 66 -> prefab 236)
        // =====================================================================
        private static GameObject BuildCorkBalePrefab(PrefabsDirectory dir)
        {
            // Use vanilla Tea crate (plain ShipItem + Good + SaveablePrefab, NO ShipItemCrate!) as component skeleton,
            // then copy the Oranges crate's visual mesh & BoxCollider so Cork has the exact Oranges bale silhouette
            // without ShipItemCrate's unsealing / food-price-override / per-orange-mass side effects!
            GameObject skeletonSource = SafeGetPrefab(dir, VanillaTeaCrateIndex);
            GameObject visualSource = SafeGetPrefab(dir, VanillaOrangesCrateIndex);
            if (!skeletonSource)
            {
                Plugin.Log?.LogError($"[CustomGoods] Vanilla tea crate prefab [{VanillaTeaCrateIndex}] not found!");
                return null;
            }

            GameObject clone = UnityEngine.Object.Instantiate(skeletonSource, templatesRoot.transform);
            clone.name = $"{CorkBalePrefabIndex} ({CorkGoodIndex}) bale cork";
            clone.SetActive(true);

            var saveable = clone.GetComponent<SaveablePrefab>();
            if (saveable) saveable.prefabIndex = CorkBalePrefabIndex;

            var item = clone.GetComponent<ShipItem>();
            if (item)
            {
                item.name = "cork";
                item.mass = CorkBaleMass;
                item.value = CorkBaleRawValue;
                item.category = TransactionCategory.bulkGood;
                item.big = true;
                item.holdDistance = 1.25f;
                item.floaterHeight = 1.85f; // Cork is naturally buoyant
                item.health = 0f;
                item.amount = 0f;
            }

            var good = clone.GetComponent<Good>();
            if (good)
            {
                good.nativeRegion = PortRegion.medi;
                good.requiredRepLevel = 0;
                good.sizeDescription = "medium package";
                good.uniqueOriginPort = -1;
                good.priceVariationMult = 1.15f;
            }

            if (visualSource)
            {
                var srcMf = visualSource.GetComponent<MeshFilter>();
                var dstMf = clone.GetComponent<MeshFilter>();
                if (srcMf && dstMf && srcMf.sharedMesh)
                    dstMf.sharedMesh = srcMf.sharedMesh;

                var srcMr = visualSource.GetComponent<MeshRenderer>();
                var dstMr = clone.GetComponent<MeshRenderer>();
                if (srcMr && dstMr && srcMr.sharedMaterials != null && srcMr.sharedMaterials.Length > 0)
                    dstMr.sharedMaterials = (Material[])srcMr.sharedMaterials.Clone();

                var srcBox = visualSource.GetComponent<BoxCollider>();
                var dstBox = clone.GetComponent<BoxCollider>();
                if (srcBox && dstBox)
                {
                    dstBox.center = srcBox.center;
                    dstBox.size = srcBox.size;
                }
            }
            else
            {
                Plugin.Log?.LogWarning($"[CustomGoods] Vanilla oranges crate [{VanillaOrangesCrateIndex}] not found — Cork using default crate visual.");
            }

            // Soft natural cork-bark tan tint to differentiate visually from bright oranges crates
            TintRendererMaterials(clone, new Color(0.86f, 0.77f, 0.62f, 1f), "mat_cork_bale");

            return clone;
        }

        // =====================================================================
        // 3. Retail Consumable: Spiced Sherry Bottle (ShipItemBottle, prefab 474)
        // =====================================================================
        private static GameObject BuildSpicedSherryBottlePrefab(PrefabsDirectory dir)
        {
            GameObject source = SafeGetPrefab(dir, VanillaWineBottleIndex);
            if (!source || !source.GetComponent<ShipItemBottle>())
                source = SafeGetPrefab(dir, VanillaCocoWineBottleIndex);
            if (!source)
            {
                Plugin.Log?.LogError("[CustomGoods] Vanilla wine bottle prefab (59 / 56) not found!");
                return null;
            }

            GameObject clone = UnityEngine.Object.Instantiate(source, templatesRoot.transform);
            clone.name = $"{SpicedSherryBottlePrefabIndex} bottle spiced sherry";
            clone.SetActive(true);

            // Retail bottle is NOT a wholesale Good
            var strayGood = clone.GetComponent<Good>();
            if (strayGood) UnityEngine.Object.DestroyImmediate(strayGood);

            var saveable = clone.GetComponent<SaveablePrefab>();
            if (saveable) saveable.prefabIndex = SpicedSherryBottlePrefabIndex;

            var bottle = clone.GetComponent<ShipItemBottle>();
            if (bottle)
            {
                bottle.name = "spiced sherry";
                bottle.mass = BottleEmptyMass;
                bottle.value = BottleRetailRawValue;
                bottle.category = (TransactionCategory)2; // Retail drinks (non-bulk)
                bottle.big = false;
                bottle.health = BottleCapacity;
                bottle.amount = SpicedSherryLiquidId;
                bottle.holdDistance = 0.65f;
                bottle.inventoryScale = 1f;
                bottle.inventoryRotation = 45f;
                bottle.inventoryRotationX = 0f;
                bottle.floaterHeight = 1.6f;
                BottleCapacityField?.SetValue(bottle, BottleCapacity);
            }

            if (!clone.GetComponent<BottleDrinking>())
                clone.AddComponent<BottleDrinking>();

            // Try applying custom 3D model 'shipitem_spiced_sherry_bottle' from AssetBundle 'tartessian_isles'
            bool appliedCustomModel = TryApplyBundleBottleVisual(clone, bottle);
            if (!appliedCustomModel)
            {
                TintRendererMaterials(clone, new Color(0.76f, 0.42f, 0.22f, 1f), "mat_spiced_sherry_bottle_fallback");
                Plugin.Log?.LogWarning(
                    $"[CustomGoods] Custom bottle prefab '{BottleBundleAssetName}' not found in AssetBundle '{TartessianIslandManager.BundleFileName}' yet — " +
                    "using tinted vanilla wine bottle fallback. In Unity run: Tools -> Tartessian Isles -> Build Spiced Sherry Bottle Prefab, then Build AssetBundle.");
            }

            return clone;
        }

        private static bool TryApplyBundleBottleVisual(GameObject clone, ShipItemBottle bottle)
        {
            try
            {
                AssetBundle bundle = TartessianIslandManager.GetOrLoadBundle();
                if (!bundle) return false;

                GameObject customPrefab = bundle.LoadAsset<GameObject>(BottleBundleAssetName);
                if (!customPrefab) return false;

                MeshFilter srcMf = customPrefab.GetComponent<MeshFilter>() ?? customPrefab.GetComponentInChildren<MeshFilter>(true);
                MeshRenderer srcMr = customPrefab.GetComponent<MeshRenderer>() ?? customPrefab.GetComponentInChildren<MeshRenderer>(true);
                if (!srcMf || !srcMf.sharedMesh || !srcMr)
                {
                    Plugin.Log?.LogWarning($"[CustomGoods] Bundle prefab '{BottleBundleAssetName}' has no valid MeshFilter/MeshRenderer — falling back to vanilla bottle.");
                    return false;
                }

                // Put MeshFilter + MeshRenderer directly on clone root so Sailwind's ShipItem.AddLODGroup()
                // and GoPointer outline (cakeslice.Outline) work 100% natively!
                var dstMf = clone.GetComponent<MeshFilter>() ?? clone.AddComponent<MeshFilter>();
                var dstMr = clone.GetComponent<MeshRenderer>() ?? clone.AddComponent<MeshRenderer>();

                Mesh finalMesh = srcMf.sharedMesh;
                dstMf.sharedMesh = finalMesh;

                Material[] srcMats = srcMr.sharedMaterials;
                var clonedMats = new Material[srcMats != null ? srcMats.Length : 0];
                for (int i = 0; i < clonedMats.Length; i++)
                {
                    if (srcMats[i] != null)
                        clonedMats[i] = new Material(srcMats[i]);
                }
                dstMr.sharedMaterials = clonedMats;

                TartessianIslandManager.FixShaders(clone.transform);

                // Sync BoxCollider to the custom bottle's exact bounds (with comfortable minimum click volume for GoPointer)
                Bounds bounds = finalMesh.bounds;
                var box = clone.GetComponent<BoxCollider>();
                if (!box) box = clone.AddComponent<BoxCollider>();
                box.isTrigger = true; // ShipItem.Awake sets trigger=true and ItemRigidbody creates the solid physics collider
                box.center = bounds.center;
                box.size = new Vector3(
                    Mathf.Max(bounds.size.x, 0.16f),
                    Mathf.Max(bounds.size.y, 0.36f),
                    Mathf.Max(bounds.size.z, 0.16f));

                // Ensure Rigidbody exists cleanly on root (required by ShipItem)
                var rb = clone.GetComponent<Rigidbody>();
                if (!rb) rb = clone.AddComponent<Rigidbody>();
                rb.isKinematic = true;
                rb.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;

                // Match table placement & hand hold offset to the mesh pivot (Blender bottle has pivot at bottom Y=0)
                if (bottle)
                {
                    bottle.furniturePlaceHeight = Mathf.Max(0.01f, -bounds.min.y + 0.01f);
                    if (bounds.min.y > -0.05f)
                    {
                        bottle.holdHeight = -bounds.size.y * 0.38f;
                        bottle.height = -bounds.size.y * 0.72f;
                    }
                }

                Plugin.Log?.LogInfo(
                    $"[CustomGoods] Loaded custom 3D prefab '{BottleBundleAssetName}' from AssetBundle '{TartessianIslandManager.BundleFileName}' " +
                    $"(bounds={bounds.size.x:F2}x{bounds.size.y:F2}x{bounds.size.z:F2}m, materials={clonedMats.Length}).");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[CustomGoods] Error loading '{BottleBundleAssetName}' from bundle (using fallback): {ex.Message}");
                return false;
            }
        }

        private static void TintRendererMaterials(GameObject target, Color tint, string namePrefix)
        {
            var mr = target.GetComponent<MeshRenderer>();
            if (!mr || mr.sharedMaterials == null) return;

            Material[] src = mr.sharedMaterials;
            var dst = new Material[src.Length];
            for (int i = 0; i < src.Length; i++)
            {
                if (!src[i]) continue;
                var m = new Material(src[i]) { name = $"{namePrefix}_{i}" };
                if (m.HasProperty("_Color"))
                    m.color = m.color * tint;
                dst[i] = m;
            }
            mr.sharedMaterials = dst;
        }

        private static GameObject SafeGetPrefab(PrefabsDirectory dir, int index)
        {
            if (!dir || dir.directory == null || index <= 0 || index >= dir.directory.Length)
                return null;
            return dir.directory[index];
        }

        // =====================================================================
        // 4. EconomyUIGoodsOrder Registration (appends Spiced Sherry & Cork onto Page 6/6)
        // =====================================================================
        public static void RegisterIntoEconomyUIGoodsOrder()
        {
            if (economyOrderRegistered)
                return;

            // EconomyUI.ui is deactivated by CloseUI() in Awake, so FindObjectOfType<EconomyUIGoodsOrder>()
            // misses it in Unity 2019! Read directly from EconomyUI.instance or Resources.FindObjectsOfTypeAll.
            EconomyUIGoodsOrder order = null;
            if (EconomyUI.instance != null && EconomyGoodsOrderField != null)
                order = EconomyGoodsOrderField.GetValue(EconomyUI.instance) as EconomyUIGoodsOrder;

            if (!order)
            {
                EconomyUIGoodsOrder[] all = Resources.FindObjectsOfTypeAll<EconomyUIGoodsOrder>();
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null && all[i].gameObject.scene.IsValid())
                    {
                        order = all[i];
                        break;
                    }
                }
            }

            if (!order || order.goods == null)
            {
                Plugin.Log?.LogWarning("[CustomGoods] EconomyUIGoodsOrder not found yet — will retry on EconomyUI.OpenUI.");
                return;
            }

            ShipItem sherryItem = SpicedSherryBarrelPrefab ? SpicedSherryBarrelPrefab.GetComponent<ShipItem>() : null;
            ShipItem corkItem = CorkBalePrefab ? CorkBalePrefab.GetComponent<ShipItem>() : null;
            if (!sherryItem && !corkItem)
                return;

            int sherrySlot = AppendToGoodsOrder(order, sherryItem, preferredStartSlot: 63);
            int corkSlot = AppendToGoodsOrder(order, corkItem, preferredStartSlot: 64);

            int highest = Math.Max(62, Math.Max(sherrySlot, corkSlot));
            EconomyOrderValidUpperBound = highest + 1;
            economyOrderRegistered = true;

            if (order.debugValidation != null && order.debugValidation.Length < TotalGoodCount)
            {
                var arr = order.debugValidation;
                Array.Resize(ref arr, TotalGoodCount);
                arr[SpicedSherryGoodIndex] = true;
                arr[CorkGoodIndex] = true;
                order.debugValidation = arr;
            }

            Plugin.Log?.LogInfo(
                $"[CustomGoods] Added custom goods to EconomyUIGoodsOrder (sherrySlot={sherrySlot}, corkSlot={corkSlot}, upperBound={EconomyOrderValidUpperBound}).");
        }

        private static int AppendToGoodsOrder(EconomyUIGoodsOrder order, ShipItem item, int preferredStartSlot)
        {
            if (!item) return -1;

            for (int i = 1; i < order.goods.Length; i++)
            {
                if (order.goods[i] == item)
                    return i;
            }

            int slot = preferredStartSlot;
            while (slot < order.goods.Length && order.goods[slot] != null)
                slot++;

            if (slot >= order.goods.Length)
            {
                var arr = order.goods;
                Array.Resize(ref arr, slot + 1);
                order.goods = arr;
            }

            order.goods[slot] = item;
            return slot;
        }

        // =====================================================================
        // Harmony Hooks: PrefabsDirectory & EconomyUI
        // =====================================================================
        [HarmonyPatch(typeof(PrefabsDirectory))]
        internal static class PrefabsDirectoryPatches
        {
            [HarmonyPostfix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("Start")]
            private static void StartPostfix(PrefabsDirectory __instance)
            {
                EnsureRegistered(__instance);
            }

            [HarmonyPrefix]
            [HarmonyPatch("GetItem")]
            private static bool GetItemPrefix(PrefabsDirectory __instance, int itemIndex, ref ShipItem __result)
            {
                if (__instance == null || __instance.directory == null || __instance.shipItems == null)
                {
                    __result = null;
                    return false;
                }

                if (itemIndex <= 0 || itemIndex >= __instance.directory.Length || itemIndex >= __instance.shipItems.Length)
                {
                    __result = null;
                    return false;
                }

                return true;
            }
        }

        [HarmonyPatch(typeof(EconomyUI), "OpenUI")]
        internal static class EconomyUIOpenEnsureOrderPatch
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            private static void Prefix()
            {
                if (PrefabsDirectory.instance != null && !IsRegistered)
                    EnsureRegistered(PrefabsDirectory.instance);
                RegisterIntoEconomyUIGoodsOrder();
            }
        }

        [HarmonyPatch(typeof(EconomyUI), "RefreshGoodsList")]
        internal static class EconomyUIRefreshGoodsListPatch
        {
            private static void Postfix(
                EconomyUI __instance,
                EconomyUIButton[] ___goodsListButtons,
                Material[] ___buttonMaterials,
                EconomyUIGoodsOrder ___goodsOrder,
                IslandMarket ___currentIsland,
                int ___currentGoodsListPage)
            {
                if (!__instance || ___goodsListButtons == null || ___buttonMaterials == null ||
                    ___goodsOrder == null || ___goodsOrder.goods == null || ___currentIsland == null)
                    return;

                if (!economyOrderRegistered)
                    RegisterIntoEconomyUIGoodsOrder();

                int upper = EconomyOrderValidUpperBound;
                if (upper <= 63) return;

                int perPage = ___goodsListButtons.Length;
                for (int i = 0; i < perPage; i++)
                {
                    int orderIdx = perPage * ___currentGoodsListPage + i + 1;
                    if (orderIdx < 63 || orderIdx >= upper || orderIdx >= ___goodsOrder.goods.Length)
                        continue;

                    ShipItem goodAt = ___goodsOrder.GetGoodAt(orderIdx);
                    int goodIndex = ___goodsOrder.GetGoodIndex(orderIdx);
                    if (!goodAt || goodIndex <= 0 || goodIndex == 51)
                        continue;

                    EconomyUIButton btn = ___goodsListButtons[i];
                    if (!btn) continue;

                    btn.SetButtonText(goodAt.name);

                    bool hasPlayerCargo = ___currentIsland.currentPlayerGoods != null &&
                                          goodIndex < ___currentIsland.currentPlayerGoods.Length &&
                                          ___currentIsland.currentPlayerGoods[goodIndex] > 0;

                    if (__instance.currentSelectedGood == goodIndex)
                        btn.SetButtonMaterial(___buttonMaterials[2]);
                    else if (hasPlayerCargo)
                        btn.SetButtonMaterial(___buttonMaterials[3]);
                    else if (___currentIsland.HasGood(goodIndex))
                        btn.SetButtonMaterial(___buttonMaterials[0]);
                    else
                        btn.SetButtonMaterial(___buttonMaterials[1]);

                    btn.SetButtonIndex(goodIndex);
                }
            }
        }
    }
}
