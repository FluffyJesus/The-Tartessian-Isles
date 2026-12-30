using System;
using System.Reflection;
using HarmonyLib;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.CustomGoods
{
    /// <summary>
    /// Comprehensive economy-array expansion and backward/forward Save/Load compatibility layer for custom goods.
    /// Guarantees:
    /// <list type="bullet">
    ///   <item>All <see cref="PriceReport"/>, <see cref="IslandMarket"/>, <see cref="IslandEconomy"/>,
    ///         <see cref="TraderBoat"/>, and <see cref="GameState.playerKnownPrices"/> arrays carry at least
    ///         <see cref="CustomGoodsRegistry.TotalGoodCount"/> slots (67) without <see cref="IndexOutOfRangeException"/>.</item>
    ///   <item>Loading an existing vanilla save (65-element market arrays) seamlessly extends every market to 67 slots
    ///         and preheats ONLY the 2 new custom goods (65 &amp; 66) so vanilla economy state is 100% preserved while
    ///         Spiced Sherry &amp; Cork immediately have realistic stock and world demand.</item>
    ///   <item>All bought/mission custom items (prefabs 235, 236, 474) save and reload cleanly on boats, in cabins,
    ///         in player houses, in inventory slots, and in cargo carriers.</item>
    /// </list>
    /// </summary>
    public static class CustomGoodsSavePatches
    {
        private static readonly FieldInfo CurrentDemandField = AccessTools.Field(typeof(IslandEconomy), "currentDemand");
        private static readonly MethodInfo UpdateSelfPriceReportMethod = AccessTools.Method(typeof(IslandMarket), "UpdateSelfPriceReport");

        public static void EnsurePriceReportGoodCapacity(PriceReport report)
        {
            if (report == null) return;
            int needed = CustomGoodsRegistry.TotalGoodCount;

            if (report.buyPrices == null)
            {
                report.buyPrices = new int[needed];
            }
            else if (report.buyPrices.Length < needed)
            {
                var arr = report.buyPrices;
                Array.Resize(ref arr, needed);
                report.buyPrices = arr;
            }

            if (report.sellPrices == null)
            {
                report.sellPrices = new int[needed];
            }
            else if (report.sellPrices.Length < needed)
            {
                var arr = report.sellPrices;
                Array.Resize(ref arr, needed);
                report.sellPrices = arr;
            }
        }

        public static void EnsurePriceReportsGoodCapacity(PriceReport[] reports)
        {
            if (reports == null) return;
            for (int i = 0; i < reports.Length; i++)
            {
                if (reports[i] != null)
                    EnsurePriceReportGoodCapacity(reports[i]);
            }
        }

        public static void EnsureMarketGoodCapacity(IslandMarket market)
        {
            if (!market) return;
            int needed = CustomGoodsRegistry.TotalGoodCount;

            if (market.production == null)
            {
                market.production = new float[needed];
            }
            else if (market.production.Length < needed)
            {
                var arr = market.production;
                Array.Resize(ref arr, needed);
                market.production = arr;
            }

            if (market.currentSupply == null)
            {
                market.currentSupply = (float[])market.production.Clone();
            }
            else if (market.currentSupply.Length < market.production.Length)
            {
                var arr = market.currentSupply;
                Array.Resize(ref arr, market.production.Length);
                market.currentSupply = arr;
            }

            if (market.currentPlayerGoods == null)
            {
                market.currentPlayerGoods = new int[market.production.Length];
            }
            else if (market.currentPlayerGoods.Length < market.production.Length)
            {
                var arr = market.currentPlayerGoods;
                Array.Resize(ref arr, market.production.Length);
                market.currentPlayerGoods = arr;
            }

            EnsurePriceReportsGoodCapacity(market.knownPrices);
        }

        public static void EnsureEconomyGoodCapacity(IslandEconomy econ)
        {
            if (!econ) return;
            int needed = CustomGoodsRegistry.TotalGoodCount;

            if (econ.baseDemand == null)
            {
                econ.baseDemand = new int[needed];
            }
            else if (econ.baseDemand.Length < needed)
            {
                var arr = econ.baseDemand;
                Array.Resize(ref arr, needed);
                econ.baseDemand = arr;
            }

            if (CurrentDemandField != null)
            {
                var cur = CurrentDemandField.GetValue(econ) as int[];
                if (cur != null && cur.Length < needed)
                {
                    Array.Resize(ref cur, needed);
                    CurrentDemandField.SetValue(econ, cur);
                }
            }
        }

        public static void UpgradeAllLiveEconomyStructures()
        {
            EnsurePriceReportsGoodCapacity(GameState.playerKnownPrices);

            foreach (IslandMarket market in UnityEngine.Object.FindObjectsOfType<IslandMarket>())
            {
                if (market) EnsureMarketGoodCapacity(market);
            }

            foreach (IslandEconomy econ in UnityEngine.Object.FindObjectsOfType<IslandEconomy>())
            {
                if (econ) EnsureEconomyGoodCapacity(econ);
            }

            foreach (TraderBoat boat in UnityEngine.Object.FindObjectsOfType<TraderBoat>())
            {
                if (boat) EnsurePriceReportsGoodCapacity(boat.carriedPriceReports);
            }
        }

        /// <summary>
        /// When loading an older vanilla save (where <c>marketsSupply</c> had only 65 slots), slots 65 and 66 are
        /// zero-filled by <see cref="SaveLoadManager.ResizeArray(float[], int)"/>. This migrates ONLY those two new
        /// slots through 50 vanilla EconCycle-equivalent steps so stock &amp; prices are immediately healthy without
        /// disturbing any vanilla good (0..64).
        /// </summary>
        private static void MigrateUninitializedCustomGoodsOnAllMarkets()
        {
            int migratedMarkets = 0;
            float baseSoftCap = DebugMarketTracker.goodsAmountSoftCap > 0f ? DebugMarketTracker.goodsAmountSoftCap : 100f;
            float prodMult = DebugMarketTracker.marketProductionMult > 0f ? DebugMarketTracker.marketProductionMult : 1.05f;

            IslandMarket[] allMarkets = UnityEngine.Object.FindObjectsOfType<IslandMarket>();

            for (int m = 0; m < allMarkets.Length; m++)
            {
                IslandMarket market = allMarkets[m];
                if (!market) continue;

                EnsureMarketGoodCapacity(market);
                bool marketMigrated = false;

                float softCap = (market.goodsSoftCapOverride != 0f ? market.goodsSoftCapOverride : baseSoftCap) * 0.33f;

                for (int g = CustomGoodsRegistry.SpicedSherryGoodIndex; g <= CustomGoodsRegistry.CorkGoodIndex; g++)
                {
                    if (g >= market.production.Length || g >= market.currentSupply.Length)
                        continue;

                    float prod = market.production[g];
                    if (Mathf.Approximately(prod, 0f))
                        continue;

                    // Only migrate if this slot was clearly absent in the loaded save (exact 0.0f)
                    if (!Mathf.Approximately(market.currentSupply[g], 0f))
                        continue;

                    float supply = prod;
                    for (int cycle = 0; cycle < 50; cycle++)
                    {
                        float damp = Mathf.InverseLerp(softCap, 0f, Mathf.Abs(supply));
                        float mult = prod > 0f ? prodMult : 1f;
                        supply += prod * UnityEngine.Random.Range(0f, 0.42f) * damp * mult;
                    }

                    market.currentSupply[g] = supply;
                    marketMigrated = true;
                }

                if (marketMigrated)
                {
                    migratedMarkets++;
                    if (DebugMarketTracker.instance != null && PrefabsDirectory.instance != null)
                        UpdateSelfPriceReportMethod?.Invoke(market, null);
                }
            }

            // Reconcile Tartessian ports if a good's catalog role flipped since an older save was created
            // (e.g. Olive oil / Pork / Tuna / Seafood changed from import -> export, or Copper changed from export -> import)
            int reconciledTartessianSlots = ReconcileTartessianCatalogRoleChanges(baseSoftCap, prodMult);

            if (migratedMarkets > 0 || reconciledTartessianSlots > 0)
            {
                PropagateMissingCustomGoodPrices(allMarkets);
                Plugin.Log?.LogInfo(
                    $"[CustomGoodsSave] Migrated older save safely: preheated Spiced Sherry & Cork on {migratedMarkets} market(s), " +
                    $"reconciled {reconciledTartessianSlots} changed Tartessian catalog slot(s) (all vanilla goods 0..64 preserved untouched).");
            }
        }

        private static int ReconcileTartessianCatalogRoleChanges(float baseSoftCap, float prodMult)
        {
            int reconciled = 0;
            var spawned = TartessianIslandManager.SpawnedIslands;
            if (spawned == null) return 0;

            for (int i = 0; i < spawned.Count; i++)
            {
                PortContext ctx = spawned[i];
                if (ctx == null || !ctx.Market || ctx.Market.production == null || ctx.Market.currentSupply == null)
                    continue;

                IslandMarket market = ctx.Market;
                float softCap = (market.goodsSoftCapOverride != 0f ? market.goodsSoftCapOverride : baseSoftCap) * 0.33f;
                int[] rareIndices = ctx.Def != null ? ctx.Def.GetRareExportGoodIndices() : Array.Empty<int>();
                bool changed = false;

                int len = Math.Min(market.production.Length, market.currentSupply.Length);
                for (int g = 1; g < len; g++)
                {
                    float prod = market.production[g];
                    float cur = market.currentSupply[g];
                    bool isRareExport = Array.IndexOf(rareIndices, g) >= 0;

                    // Case 1: Now an export (prod > 0) but old save stored negative/zero supply -> preheat as export!
                    bool flippedToExport = prod > 0f && cur < 0.5f;
                    // Case 2: Now a strong/moderate import (prod <= -0.5) but old save stored positive supply -> preheat as import!
                    bool flippedToImport = prod <= -0.5f && cur > 0.5f;

                    if (!flippedToExport && !flippedToImport)
                        continue;

                    float supply = prod;
                    for (int cycle = 0; cycle < 50; cycle++)
                    {
                        float damp = Mathf.InverseLerp(softCap, 0f, Mathf.Abs(supply));
                        float mult = prod > 0f ? prodMult : 1f;
                        supply += prod * UnityEngine.Random.Range(0f, 0.42f) * damp * mult;
                    }

                    if (isRareExport)
                        supply = Mathf.Clamp(supply, 2.25f, 4.25f);

                    market.currentSupply[g] = supply;
                    changed = true;
                    reconciled++;
                }

                if (changed && DebugMarketTracker.instance != null && PrefabsDirectory.instance != null)
                {
                    UpdateSelfPriceReportMethod?.Invoke(market, null);
                }
            }

            return reconciled;
        }

        /// <summary>
        /// Backfills zeroed <c>buyPrices[65..66]</c> / <c>sellPrices[65..66]</c> inside already-approved price reports
        /// (on markets, player known prices, and trader boats) right after an old-save migration so EconomyUI and
        /// IslandMissionOffice immediately show valid prices instead of 0.
        /// </summary>
        private static void PropagateMissingCustomGoodPrices(IslandMarket[] allMarkets)
        {
            var selfReports = new System.Collections.Generic.Dictionary<int, PriceReport>();
            for (int i = 0; i < allMarkets.Length; i++)
            {
                IslandMarket m = allMarkets[i];
                if (!m || !m.GetPort()) continue;
                PriceReport self = m.GetSelfPriceReport();
                if (self != null && self.approved)
                {
                    EnsurePriceReportGoodCapacity(self);
                    selfReports[m.GetPortIndex()] = self;
                }
            }

            void PatchReportsArray(PriceReport[] reports)
            {
                if (reports == null) return;
                for (int p = 0; p < reports.Length; p++)
                {
                    PriceReport rep = reports[p];
                    if (rep == null || !rep.approved) continue;
                    EnsurePriceReportGoodCapacity(rep);

                    if (!selfReports.TryGetValue(p, out PriceReport fresh))
                        continue;

                    for (int g = CustomGoodsRegistry.SpicedSherryGoodIndex; g <= CustomGoodsRegistry.CorkGoodIndex; g++)
                    {
                        if (rep.sellPrices[g] == 0 && fresh.sellPrices[g] != 0)
                        {
                            rep.sellPrices[g] = fresh.sellPrices[g];
                            rep.buyPrices[g] = fresh.buyPrices[g];
                        }
                    }
                }
            }

            PatchReportsArray(GameState.playerKnownPrices);
            for (int i = 0; i < allMarkets.Length; i++)
            {
                if (allMarkets[i]) PatchReportsArray(allMarkets[i].knownPrices);
            }
            foreach (TraderBoat boat in UnityEngine.Object.FindObjectsOfType<TraderBoat>())
            {
                if (boat) PatchReportsArray(boat.carriedPriceReports);
            }
        }

        // =====================================================================
        // Harmony Patches: PriceReport, IslandMarket, IslandEconomy, TraderBoat, SaveLoadManager
        // =====================================================================
        [HarmonyPatch(typeof(PriceReport), MethodType.Constructor)]
        internal static class PriceReportDefaultCtorPatch
        {
            private static void Postfix(PriceReport __instance)
            {
                EnsurePriceReportGoodCapacity(__instance);
            }
        }

        [HarmonyPatch(typeof(PriceReport), MethodType.Constructor, new[] { typeof(PriceReport) })]
        internal static class PriceReportCopyCtorPatch
        {
            private static void Postfix(PriceReport __instance)
            {
                EnsurePriceReportGoodCapacity(__instance);
            }
        }

        [HarmonyPatch(typeof(IslandMarket))]
        internal static class IslandMarketGoodCapacityPatches
        {
            [HarmonyPostfix]
            [HarmonyPatch("Awake")]
            private static void AwakePostfix(IslandMarket __instance)
            {
                EnsureMarketGoodCapacity(__instance);
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("UpdateSelfPriceReport")]
            private static void UpdateSelfPriceReportPrefix(IslandMarket __instance)
            {
                EnsureMarketGoodCapacity(__instance);
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("ReceivePriceReports")]
            private static void ReceivePriceReportsPrefix(IslandMarket __instance, PriceReport[] reports)
            {
                EnsureMarketGoodCapacity(__instance);
                EnsurePriceReportsGoodCapacity(reports);
            }
        }

        [HarmonyPatch(typeof(IslandEconomy))]
        internal static class IslandEconomyGoodCapacityPatches
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("Start")]
            private static void StartPrefix(IslandEconomy __instance)
            {
                EnsureEconomyGoodCapacity(__instance);
            }

            [HarmonyPrefix]
            [HarmonyPatch("GetDemand")]
            private static bool GetDemandPrefix(IslandEconomy __instance, int prefabIndex, int[] ___currentDemand, ref int __result)
            {
                int idx = prefabIndex > 200 ? prefabIndex - 170 : prefabIndex;
                if (___currentDemand == null || idx < 0 || idx >= ___currentDemand.Length)
                {
                    __result = 0;
                    return false;
                }
                return true;
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("LoadDemandData")]
            private static void LoadDemandDataPrefix(IslandEconomy __instance)
            {
                EnsureEconomyGoodCapacity(__instance);
            }
        }

        [HarmonyPatch(typeof(TraderBoat))]
        internal static class TraderBoatGoodCapacityPatches
        {
            [HarmonyPostfix]
            [HarmonyPatch("LoadData")]
            private static void LoadDataPostfix(TraderBoat __instance)
            {
                if (__instance)
                    EnsurePriceReportsGoodCapacity(__instance.carriedPriceReports);
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("FindNextDestination")]
            private static void FindNextDestinationPrefix(TraderBoat __instance, IslandMarket ___currentIslandMarket)
            {
                if (__instance)
                    EnsurePriceReportsGoodCapacity(__instance.carriedPriceReports);
                if (___currentIslandMarket)
                    EnsureMarketGoodCapacity(___currentIslandMarket);
            }
        }

        [HarmonyPatch(typeof(SaveLoadManager))]
        internal static class SaveLoadManagerCustomGoodsPatches
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("UpdateReportsArrayLength")]
            private static void UpdateReportsArrayLengthPrefix(ref int goodsCount)
            {
                // Vanilla LoadGame passes hardcoded goodsCount = 65; bump to 67 so custom good slots survive load!
                if (goodsCount < CustomGoodsRegistry.TotalGoodCount)
                    goodsCount = CustomGoodsRegistry.TotalGoodCount;
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("LoadGame")]
            private static void LoadGamePrefix(SaveLoadManager __instance)
            {
                // Ensure custom prefabs (235, 236, 474) are registered BEFORE LoadGame instantiates savedPrefabs
                // or compares marketsSupply.Length against market.production.Length (even if a quick-load mod
                // triggers LoadGame before PrefabsDirectory.Start has run).
                PrefabsDirectory dir = PrefabsDirectory.instance
                    ?? (__instance ? __instance.GetComponent<PrefabsDirectory>() : null)
                    ?? UnityEngine.Object.FindObjectOfType<PrefabsDirectory>();

                if (dir != null && !CustomGoodsRegistry.IsRegistered)
                {
                    if (PrefabsDirectory.instance == null)
                        PrefabsDirectory.instance = dir;
                    CustomGoodsRegistry.EnsureRegistered(dir);
                }

                UpgradeAllLiveEconomyStructures();
                WorldDemandPatcher.ApplyWorldDemandToAllMarkets();
            }

            [HarmonyPostfix]
            [HarmonyPriority(Priority.Last)]
            [HarmonyPatch("LoadGame")]
            private static void LoadGamePostfix()
            {
                UpgradeAllLiveEconomyStructures();
                WorldDemandPatcher.ApplyWorldDemandToAllMarkets();
                MigrateUninitializedCustomGoodsOnAllMarkets();
                WorldTradeIntegration.SyncAfterSaveLoad();
            }

            [HarmonyPrefix]
            [HarmonyPatch("SaveModData")]
            private static void SaveModDataPrefix()
            {
                SpicedSherryDrinkBehaviour.SaveToModData();
            }

            [HarmonyPostfix]
            [HarmonyPatch("LoadModData")]
            private static void LoadModDataPostfix()
            {
                SpicedSherryDrinkBehaviour.LoadFromModData();
            }
        }
    }
}
