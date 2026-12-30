using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TheTartessianIsles.CustomGoods;
using UnityEngine;

namespace TheTartessianIsles.Framework
{
    /// <summary>
    /// Safe dynamic registry and Harmony guards for <see cref="Refs.islands"/>, <see cref="Port.ports"/>,
    /// <see cref="CargoCarrier.carriers"/>, <see cref="IslandHorizon"/>, <see cref="IslandMarket"/>,
    /// <see cref="SaveLoadManager"/>, <see cref="TraderBoat"/>, <see cref="PortRumors"/>, <see cref="TavernRumorsDude"/>,
    /// and <see cref="Mission"/>.
    ///
    /// Designed to work seamlessly BOTH standalone (vanilla 34-port / 43-island arrays) AND alongside CustomIslandAPI
    /// (100-element arrays) without save corruption or IndexOutOfRangeException / NullReferenceException.
    /// </summary>
    public static class PortRegistryPatches
    {
        /// <summary>Vanilla Refs.islands length is 43 (indices 1..42 are additive scenery build indices; 0 is reserved).</summary>
        public const int FirstCustomIslandIndex = 43;

        /// <summary>Vanilla Port.ports length is 34 (indices 0..33).</summary>
        public const int FirstCustomPortIndex = 34;

        /// <summary>Matches CustomIslandAPI's 100-slot array convention while allowing growth beyond 100 if needed.</summary>
        public const int DefaultRegistryCapacity = 100;

        private static readonly HashSet<int> TartessianIslandIndices = new HashSet<int>();
        private static readonly HashSet<int> TartessianPortIndices = new HashSet<int>();
        private static readonly List<int> OrphanedMissionSlots = new List<int>();

        public static int IslandCapacity { get; private set; } = DefaultRegistryCapacity;
        public static int PortCapacity { get; private set; } = DefaultRegistryCapacity;

        public static bool IsTartessianIslandIndex(int islandIndex) => TartessianIslandIndices.Contains(islandIndex);
        public static bool IsTartessianPortIndex(int portIndex) => TartessianPortIndices.Contains(portIndex);

        /// <summary>
        /// Ensures <see cref="Refs.islands"/>, <see cref="Port.ports"/>, <see cref="CargoCarrier.carriers"/>,
        /// <see cref="GameState.playerKnownPrices"/>, all <see cref="IslandMarket.knownPrices"/>, and all
        /// <see cref="TraderBoat.carriedPriceReports"/> have sufficient capacity.
        /// </summary>
        public static void EnsureRegistryCapacity(int minIslandCapacity = DefaultRegistryCapacity, int minPortCapacity = DefaultRegistryCapacity)
        {
            IslandCapacity = Math.Max(IslandCapacity, Math.Max(DefaultRegistryCapacity, minIslandCapacity));
            PortCapacity = Math.Max(PortCapacity, Math.Max(DefaultRegistryCapacity, minPortCapacity));

            if (Refs.islands == null)
            {
                Refs.islands = new Transform[IslandCapacity];
            }
            else if (Refs.islands.Length < IslandCapacity)
            {
                var arr = Refs.islands;
                Array.Resize(ref arr, IslandCapacity);
                Refs.islands = arr;
            }
            else
            {
                IslandCapacity = Refs.islands.Length;
            }

            if (Port.ports == null)
            {
                Port.ports = new Port[PortCapacity];
            }
            else if (Port.ports.Length < PortCapacity)
            {
                var arr = Port.ports;
                Array.Resize(ref arr, PortCapacity);
                Port.ports = arr;
            }
            else
            {
                PortCapacity = Port.ports.Length;
            }

            if (CargoCarrier.carriers != null && CargoCarrier.carriers.Length < PortCapacity)
            {
                var arr = CargoCarrier.carriers;
                Array.Resize(ref arr, PortCapacity);
                CargoCarrier.carriers = arr;
            }

            if (GameState.playerKnownPrices != null && GameState.playerKnownPrices.Length < PortCapacity)
            {
                GameState.playerKnownPrices = ResizePriceReports(GameState.playerKnownPrices, PortCapacity);
            }
        }

        /// <summary>
        /// Allocates a collision-free <c>islandIndex</c> (&gt;= 43) for <paramref name="def"/>.
        /// Uses <see cref="IslandDefinition.PreferredIslandIndex"/> whenever free for deterministic save compatibility.
        /// </summary>
        public static int AllocateIslandIndex(IslandDefinition def)
        {
            int preferred = Math.Max(FirstCustomIslandIndex, def.PreferredIslandIndex);
            EnsureRegistryCapacity(minIslandCapacity: preferred + 1);

            if (IsIslandSlotFree(preferred))
            {
                TartessianIslandIndices.Add(preferred);
                return preferred;
            }

            // Scan free slots in 45..IslandCapacity-1 first (keeps < 100 for CustomIslandAPI compatibility)
            for (int idx = 45; idx < IslandCapacity; idx++)
            {
                if (IsIslandSlotFree(idx))
                {
                    Plugin.Log?.LogWarning(
                        $"[TartessianRegistry] Preferred islandIndex {preferred} for '{def.DisplayName}' was occupied by another mod; allocated free islandIndex {idx}.");
                    TartessianIslandIndices.Add(idx);
                    return idx;
                }
            }

            // Expand if all slots < IslandCapacity are exhausted
            int expanded = IslandCapacity;
            EnsureRegistryCapacity(minIslandCapacity: expanded + 16);
            TartessianIslandIndices.Add(expanded);
            Plugin.Log?.LogWarning($"[TartessianRegistry] Expanded Refs.islands to {IslandCapacity}; allocated islandIndex {expanded} for '{def.DisplayName}'.");
            return expanded;
        }

        /// <summary>
        /// Allocates a collision-free <c>portIndex</c> (&gt;= 34) for <paramref name="def"/>.
        /// Uses <see cref="IslandDefinition.PreferredPortIndex"/> whenever free for deterministic save compatibility.
        /// </summary>
        public static int AllocatePortIndex(IslandDefinition def)
        {
            int preferred = Math.Max(FirstCustomPortIndex, def.PreferredPortIndex);
            EnsureRegistryCapacity(minPortCapacity: preferred + 1);

            if (IsPortSlotFree(preferred))
            {
                TartessianPortIndices.Add(preferred);
                return preferred;
            }

            for (int idx = 45; idx < PortCapacity; idx++)
            {
                if (IsPortSlotFree(idx))
                {
                    Plugin.Log?.LogWarning(
                        $"[TartessianRegistry] Preferred portIndex {preferred} for '{def.DisplayName}' was occupied by another mod; allocated free portIndex {idx}.");
                    TartessianPortIndices.Add(idx);
                    return idx;
                }
            }

            int expanded = PortCapacity;
            EnsureRegistryCapacity(minPortCapacity: expanded + 16);
            TartessianPortIndices.Add(expanded);
            Plugin.Log?.LogWarning($"[TartessianRegistry] Expanded Port.ports to {PortCapacity}; allocated portIndex {expanded} for '{def.DisplayName}'.");
            return expanded;
        }

        /// <summary>Upgrades all live markets and trader boats in the scene to at least <see cref="PortCapacity"/> price report slots.</summary>
        public static void SyncAllLiveMarketArrays()
        {
            EnsureRegistryCapacity();

            foreach (var market in UnityEngine.Object.FindObjectsOfType<IslandMarket>())
            {
                if (!market) continue;
                EnsureMarketArrays(market);
            }

            foreach (var boat in UnityEngine.Object.FindObjectsOfType<TraderBoat>())
            {
                if (!boat) continue;
                if (boat.carriedPriceReports == null || boat.carriedPriceReports.Length < PortCapacity)
                    boat.carriedPriceReports = ResizePriceReports(boat.carriedPriceReports, PortCapacity);
            }
        }

        internal static void EnsureMarketArrays(IslandMarket market)
        {
            if (!market) return;

            int goodCount = Math.Max(Refs.goodCount, CustomGoodsRegistry.TotalGoodCount);

            if (market.production == null || market.production.Length < goodCount)
            {
                var prod = market.production ?? Array.Empty<float>();
                Array.Resize(ref prod, goodCount);
                market.production = prod;
            }

            if (market.currentSupply == null || market.currentSupply.Length < market.production.Length)
            {
                var sup = market.currentSupply ?? (float[])market.production.Clone();
                if (sup.Length < market.production.Length)
                    Array.Resize(ref sup, market.production.Length);
                market.currentSupply = sup;
            }

            if (market.currentPlayerGoods == null || market.currentPlayerGoods.Length < market.production.Length)
            {
                var pg = market.currentPlayerGoods ?? Array.Empty<int>();
                Array.Resize(ref pg, market.production.Length);
                market.currentPlayerGoods = pg;
            }

            var port = market.GetComponent<Port>();
            int needed = port != null ? Math.Max(PortCapacity, port.portIndex + 1) : PortCapacity;
            if (market.knownPrices == null || market.knownPrices.Length < needed)
            {
                market.knownPrices = ResizePriceReports(market.knownPrices, needed);
            }

            if (port != null && port.portIndex >= 0 && port.portIndex < market.knownPrices.Length && market.knownPrices[port.portIndex] == null)
            {
                market.knownPrices[port.portIndex] = new PriceReport();
            }
        }

        internal static PriceReport[] ResizePriceReports(PriceReport[] source, int newSize)
        {
            var result = new PriceReport[newSize];
            if (source != null)
            {
                int copyLen = Math.Min(source.Length, newSize);
                for (int i = 0; i < copyLen; i++)
                    result[i] = source[i];
            }
            return result;
        }

        private static bool IsIslandSlotFree(int idx)
        {
            if (idx < FirstCustomIslandIndex) return false;
            if (TartessianIslandIndices.Contains(idx)) return false;
            if (Refs.islands != null && idx < Refs.islands.Length && Refs.islands[idx] != null) return false;
            if (IsTakenInCustomIslandApi(idx)) return false;
            return true;
        }

        private static bool IsPortSlotFree(int idx)
        {
            if (idx < FirstCustomPortIndex) return false;
            if (TartessianPortIndices.Contains(idx)) return false;
            if (Port.ports != null && idx < Port.ports.Length && Port.ports[idx] != null) return false;
            if (CargoCarrier.carriers != null && idx < CargoCarrier.carriers.Length && CargoCarrier.carriers[idx] != null) return false;
            if (IsTakenInCustomIslandApi(idx)) return false;
            return true;
        }

        /// <summary>Soft reflection check against CustomIslandAPI.IslandManager.sceneIndexes (no hard DLL dependency).</summary>
        private static bool IsTakenInCustomIslandApi(int idx)
        {
            try
            {
                Type apiType = Type.GetType("CustomIslandAPI.IslandManager, CustomIslandAPI");
                if (apiType == null) return false;
                FieldInfo field = apiType.GetField("sceneIndexes", BindingFlags.Public | BindingFlags.Static);
                if (field?.GetValue(null) is IDictionary dict && dict.Contains(idx))
                    return true;
            }
            catch
            {
                // Ignore soft-probe errors
            }
            return false;
        }

        // =====================================================================
        // 1. IslandHorizon patches (safe Refs.islands size + skip additive scene load for prefab islands)
        // =====================================================================
        [HarmonyPatch(typeof(IslandHorizon))]
        internal static class IslandHorizonPatches
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("RegisterIsland")]
            private static void RegisterIslandPrefix(IslandHorizon __instance)
            {
                if (__instance != null && __instance.islandIndex >= 0)
                    EnsureRegistryCapacity(minIslandCapacity: __instance.islandIndex + 1);
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("LoadIslandScene")]
            private static bool LoadIslandScenePrefix(
                IslandHorizon __instance,
                ref float ___loadUnloadCoolown,
                ref bool ___sceneLoaded)
            {
                // Tartessian islands carry all buildings/props inside their AssetBundle prefab (no additive .unity build index).
                // Intercepting LoadIslandScene prevents SceneManager.LoadSceneAsync(islandIndex) errors and GameState.loadingScenes deadlocks!
                if (__instance != null && IsTartessianIslandIndex(__instance.islandIndex))
                {
                    ___loadUnloadCoolown = 12f;
                    ___sceneLoaded = true;
                    return false;
                }
                return true;
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("UnloadIslandScene")]
            private static bool UnloadIslandScenePrefix(
                IslandHorizon __instance,
                ref float ___loadUnloadCoolown,
                ref bool ___sceneLoaded,
                ref bool ___unloading)
            {
                if (__instance != null && IsTartessianIslandIndex(__instance.islandIndex))
                {
                    ___loadUnloadCoolown = 12f;
                    ___sceneLoaded = false;
                    ___unloading = false;
                    return false;
                }
                return true;
            }
        }

        // =====================================================================
        // 2. Port patches (safe Port.ports capacity + null-safe GetMissions / GetDestinationPorts)
        // =====================================================================
        [HarmonyPatch(typeof(Port))]
        internal static class PortPatches
        {
            private static readonly FieldInfo DestinationPortsField = AccessTools.Field(typeof(Port), "destinationPorts");

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("Start")]
            private static void StartPrefix(Port __instance)
            {
                if (__instance == null) return;
                EnsureRegistryCapacity(minPortCapacity: Math.Max(DefaultRegistryCapacity, __instance.portIndex + 1));

                if (DestinationPortsField != null && DestinationPortsField.GetValue(__instance) == null)
                    DestinationPortsField.SetValue(__instance, Array.Empty<Port>());
            }

            [HarmonyPrefix]
            [HarmonyPatch("GetMissions")]
            private static bool GetMissionsPrefix(Port __instance, ref Mission[] __result)
            {
                if (__instance == null || __instance.GetComponent<IslandMissionOffice>() == null)
                {
                    __result = new Mission[5];
                    return false;
                }
                return true;
            }
        }

        // =====================================================================
        // 3. IslandMarket patches (safe knownPrices size + Saffron/uniqueOriginPort unlock for Tartessian ports)
        // =====================================================================
        [HarmonyPatch(typeof(IslandMarket))]
        internal static class IslandMarketPatches
        {
            private static readonly FieldInfo PortField = AccessTools.Field(typeof(IslandMarket), "port");
            private static readonly FieldInfo WarehouseField = AccessTools.Field(typeof(IslandMarket), "warehouseArea");
            private static readonly FieldInfo EconTimerField = AccessTools.Field(typeof(IslandMarket), "econTimer");

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("Awake")]
            private static bool AwakePrefix(IslandMarket __instance)
            {
                if (__instance == null) return true;

                int goodCount = Math.Max(Refs.goodCount, CustomGoodsRegistry.TotalGoodCount);
                if (__instance.production == null || __instance.production.Length < goodCount)
                {
                    var prod = __instance.production ?? Array.Empty<float>();
                    Array.Resize(ref prod, goodCount);
                    __instance.production = prod;
                }

                var port = __instance.GetComponent<Port>();
                if (port != null && port.portIndex >= FirstCustomPortIndex)
                {
                    // Standalone safety when CustomIslandAPI is NOT installed (vanilla Awake hardcodes new PriceReport[34])
                    EnsureRegistryCapacity(minPortCapacity: port.portIndex + 1);
                    PortField?.SetValue(__instance, port);
                    WarehouseField?.SetValue(__instance, __instance.GetComponent<IslandMarketWarehouseArea>());
                    __instance.currentSupply = __instance.production.Clone() as float[];
                    __instance.currentPlayerGoods = new int[__instance.production.Length];
                    EconTimerField?.SetValue(__instance, 1f);
                    __instance.knownPrices = new PriceReport[PortCapacity];
                    __instance.knownPrices[port.portIndex] = new PriceReport();
                    return false;
                }

                return true;
            }

            [HarmonyPostfix]
            [HarmonyPatch("Awake")]
            private static void AwakePostfix(IslandMarket __instance)
            {
                EnsureMarketArrays(__instance);
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("ReceivePriceReports")]
            private static bool ReceivePriceReportsPrefix(IslandMarket __instance, PriceReport[] reports)
            {
                if (__instance == null || reports == null)
                    return false;

                int needed = Math.Max(PortCapacity, reports.Length);
                if (__instance.knownPrices == null || __instance.knownPrices.Length < needed)
                    __instance.knownPrices = ResizePriceReports(__instance.knownPrices, needed);

                return true;
            }

            [HarmonyPostfix]
            [HarmonyPatch("HasGood")]
            private static void HasGoodPostfix(IslandMarket __instance, int goodIndex, ref bool __result)
            {
                if (__result || __instance == null) return;

                var port = __instance.GetPort();
                if (port == null || !IsTartessianPortIndex(port.portIndex))
                    return;

                // Vanilla Saffron (goodIndex 64) has uniqueOriginPort = 33 on its prefab, which blocks HasGood() on custom ports.
                // Allow Tartessian ports to sell any valid good they explicitly produce when supply >= supplyPurchaseLimit.
                if (goodIndex <= 0 || __instance.currentSupply == null || goodIndex >= __instance.currentSupply.Length)
                    return;
                if (__instance.production == null || goodIndex >= __instance.production.Length || __instance.production[goodIndex] <= 0f)
                    return;
                if (PrefabsDirectory.instance == null || PrefabsDirectory.instance.GetGood(goodIndex) == null)
                    return;

                if (__instance.currentSupply[goodIndex] >= __instance.supplyPurchaseLimit)
                    __result = true;
            }
        }

        // =====================================================================
        // 4. TraderBoat patches (safe carriedPriceReports + resilient LoadData if a custom port is absent)
        // =====================================================================
        [HarmonyPatch(typeof(TraderBoat))]
        internal static class TraderBoatPatches
        {
            [HarmonyPostfix]
            [HarmonyPatch("Awake")]
            private static void AwakePostfix(TraderBoat __instance)
            {
                if (__instance == null) return;
                EnsureRegistryCapacity();
                if (__instance.carriedPriceReports == null || __instance.carriedPriceReports.Length < PortCapacity)
                    __instance.carriedPriceReports = ResizePriceReports(__instance.carriedPriceReports, PortCapacity);
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("UpdateCarriedPriceReports")]
            private static void UpdateCarriedPriceReportsPrefix(TraderBoat __instance, IslandMarket ___currentIslandMarket)
            {
                if (__instance == null || ___currentIslandMarket == null) return;

                int needed = Math.Max(PortCapacity,
                    Math.Max(__instance.carriedPriceReports?.Length ?? 0, ___currentIslandMarket.knownPrices?.Length ?? 0));

                if (__instance.carriedPriceReports == null || __instance.carriedPriceReports.Length < needed)
                    __instance.carriedPriceReports = ResizePriceReports(__instance.carriedPriceReports, needed);

                if (___currentIslandMarket.knownPrices == null || ___currentIslandMarket.knownPrices.Length < needed)
                    ___currentIslandMarket.knownPrices = ResizePriceReports(___currentIslandMarket.knownPrices, needed);
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("LoadData")]
            private static void LoadDataPrefix(TraderBoat __instance, ref TraderBoatData data)
            {
                EnsureRegistryCapacity();

                if (data.carriedPriceReports == null || data.carriedPriceReports.Length < PortCapacity)
                    data.carriedPriceReports = ResizePriceReports(data.carriedPriceReports, PortCapacity);

                int fallbackPort = ResolveFallbackPortIndex(__instance);

                if (!IsValidMarketPortIndex(data.lastIslandMarket))
                {
                    Plugin.Log?.LogWarning(
                        $"[TartessianRegistry] TraderBoat '{__instance?.name}' had missing lastIslandMarket portIndex={data.lastIslandMarket}; redirecting safely to port {fallbackPort}.");
                    data.lastIslandMarket = fallbackPort;
                }

                if (data.currentDestination > -1 && !IsValidMarketPortIndex(data.currentDestination))
                {
                    Plugin.Log?.LogWarning(
                        $"[TartessianRegistry] TraderBoat '{__instance?.name}' had missing currentDestination portIndex={data.currentDestination}; redirecting safely to port {fallbackPort}.");
                    data.currentDestination = fallbackPort;
                }

                if (data.currentIslandMarket > -1 && !IsValidMarketPortIndex(data.currentIslandMarket))
                {
                    Plugin.Log?.LogWarning(
                        $"[TartessianRegistry] TraderBoat '{__instance?.name}' had missing currentIslandMarket portIndex={data.currentIslandMarket}; clearing to in-transit state.");
                    data.currentIslandMarket = -1;
                    if (data.currentDestination < 0)
                        data.currentDestination = fallbackPort;
                }
            }

            private static bool IsValidMarketPortIndex(int idx)
            {
                return idx >= 0 && Port.ports != null && idx < Port.ports.Length &&
                       Port.ports[idx] != null && Port.ports[idx].GetComponent<IslandMarket>() != null;
            }

            private static int ResolveFallbackPortIndex(TraderBoat boat)
            {
                if (boat != null && boat.destinations != null)
                {
                    for (int i = 0; i < boat.destinations.Length; i++)
                    {
                        var m = boat.destinations[i];
                        if (m != null && m.GetPort() != null && IsValidMarketPortIndex(m.GetPortIndex()))
                            return m.GetPortIndex();
                    }
                }

                if (Port.ports != null)
                {
                    for (int i = 0; i < Port.ports.Length; i++)
                    {
                        if (IsValidMarketPortIndex(i))
                            return i;
                    }
                }

                return 0;
            }
        }

        // =====================================================================
        // 5. CargoCarrier patch (safe carriers[] array capacity)
        // =====================================================================
        [HarmonyPatch(typeof(CargoCarrier))]
        internal static class CargoCarrierPatches
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("Awake")]
            private static void AwakePrefix(CargoCarrier __instance)
            {
                if (__instance == null) return;
                int needed = Math.Max(PortCapacity, __instance.portIndex + 1);
                if (CargoCarrier.carriers == null)
                {
                    CargoCarrier.carriers = new CargoCarrier[needed];
                }
                else if (CargoCarrier.carriers.Length < needed)
                {
                    var arr = CargoCarrier.carriers;
                    Array.Resize(ref arr, needed);
                    CargoCarrier.carriers = arr;
                }
            }
        }

        // =====================================================================
        // 6. SaveLoadManager & Mission patches (fix vanilla 34-port overwrite on load + protect orphaned missions)
        // =====================================================================
        [HarmonyPatch(typeof(SaveLoadManager))]
        internal static class SaveLoadManagerPatches
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch("LoadGame")]
            private static void LoadGamePrefix()
            {
                OrphanedMissionSlots.Clear();

                // If a quick-load mod (e.g. MenuShortcuts) triggers LoadGame on frame 1 before the spawn coroutine finishes,
                // force-spawn all available Tartessian islands immediately so terrain colliders and Port.ports exist before deserialization!
                if (!TartessianIslandManager.IsSpawned && FloatingOriginManager.instance != null)
                {
                    Plugin.Log?.LogInfo("[TartessianRegistry] LoadGame triggered before async spawn completed — spawning Tartessian Isles synchronously.");
                    TartessianIslandManager.SpawnAll(FloatingOriginManager.instance);
                }

                EnsureRegistryCapacity();
            }

            [HarmonyPostfix]
            [HarmonyPatch("LoadGame")]
            private static void LoadGamePostfix()
            {
                // Vanilla SaveLoadManager.LoadGame overwrites IslandMarket.knownPrices with 34-length arrays from older saves
                // and forgets to assign the return value of ResizeArray(GameState.playerKnownPrices, 34).
                SyncAllLiveMarketArrays();

                if (OrphanedMissionSlots.Count > 0 && PlayerMissions.missions != null)
                {
                    for (int i = 0; i < OrphanedMissionSlots.Count; i++)
                    {
                        int slot = OrphanedMissionSlots[i];
                        if (slot >= 0 && slot < PlayerMissions.missions.Length)
                            PlayerMissions.missions[slot] = null;
                    }
                    OrphanedMissionSlots.Clear();
                }
            }
        }

        [HarmonyPatch(typeof(Mission), MethodType.Constructor, new[] { typeof(SaveMissionData) })]
        internal static class MissionLoadConstructorPatch
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            private static void Prefix(SaveMissionData data)
            {
                if (data == null) return;
                EnsureRegistryCapacity(minPortCapacity: Math.Max(data.originPort, data.destinationPort) + 1);

                bool validOrigin = data.originPort >= 0 && data.originPort < Port.ports.Length && Port.ports[data.originPort] != null;
                bool validDest = data.destinationPort >= 0 && data.destinationPort < Port.ports.Length && Port.ports[data.destinationPort] != null;
                if (validOrigin && validDest)
                    return;

                int fallback = 0;
                for (int i = 0; i < Port.ports.Length; i++)
                {
                    if (Port.ports[i] != null) { fallback = i; break; }
                }

                Plugin.Log?.LogWarning(
                    $"[TartessianRegistry] Saved mission #{data.missionIndex} referenced missing port(s) ({data.originPort} -> {data.destinationPort}); dropping orphaned mission safely instead of crashing LoadGame.");

                if (!validOrigin) data.originPort = fallback;
                if (!validDest) data.destinationPort = fallback;
                if (data.missionIndex >= 0)
                    OrphanedMissionSlots.Add(data.missionIndex);
            }
        }

        // =====================================================================
        // 7. PortRumors & TavernRumorsDude patches (null-safe traderBoats / port lookup)
        // =====================================================================
        [HarmonyPatch(typeof(PortRumors))]
        internal static class PortRumorsPatches
        {
            [HarmonyPrefix]
            [HarmonyPatch("GenerateRumor")]
            private static bool GenerateRumorPrefix(PortRumors __instance, ref Rumor __result)
            {
                if (TraderBoat.traderBoats == null)
                    TraderBoat.traderBoats = new List<TraderBoat>();

                int goodCount = Math.Max(Refs.goodCount, CustomGoodsRegistry.TotalGoodCount);
                var market = __instance != null ? __instance.GetComponent<IslandMarket>() : null;
                if (market == null || market.currentSupply == null || market.currentSupply.Length < goodCount)
                {
                    if (market != null) EnsureMarketArrays(market);
                    else
                    {
                        __result = default;
                        return false;
                    }
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(TavernRumorsDude))]
        internal static class TavernRumorsDudePatches
        {
            [HarmonyPrefix]
            [HarmonyPatch("OnTriggerEnter")]
            private static bool OnTriggerEnterPrefix(TavernRumorsDude __instance, Collider other)
            {
                if (__instance == null || other == null) return false;
                if (other.CompareTag("Player"))
                {
                    if (Port.ports == null || __instance.portIndex < 0 || __instance.portIndex >= Port.ports.Length || Port.ports[__instance.portIndex] == null)
                    {
                        if (__instance.speechUI) __instance.speechUI.SetActive(true);
                        return false;
                    }
                }
                return true;
            }

            [HarmonyPrefix]
            [HarmonyPatch("ClickDrinkButton")]
            private static bool ClickDrinkButtonPrefix(TavernRumorsDude __instance, ref ShipItemBottle ___currentDrink)
            {
                if (__instance == null || !___currentDrink) return true;
                if (___currentDrink.health < ___currentDrink.GetCapacity() || !___currentDrink.sold) return true;

                bool hasPortRumors = Port.ports != null &&
                                     __instance.portIndex >= 0 &&
                                     __instance.portIndex < Port.ports.Length &&
                                     Port.ports[__instance.portIndex] != null &&
                                     Port.ports[__instance.portIndex].GetComponent<PortRumors>() != null;

                if (hasPortRumors) return true;

                // Graceful fallback if TavernRumorsDude is activated on an island whose PortRumors isn't attached yet
                UISoundPlayer.instance?.PlayUISound(UISounds.smallPop, 0.75f, 1f);
                if (__instance.speechUI && Juicebox.juice != null)
                    Juicebox.juice.TweenScale(__instance.speechUI, Vector3.one * 0.9f, 0.1f, JuiceboxTween.bounceInOut, returnToOrigin: true);

                string line = (__instance.specialRumors != null && __instance.specialRumors.Length > 0)
                    ? __instance.specialRumors[UnityEngine.Random.Range(0, __instance.specialRumors.Length)]
                    : "The harbour has been quiet lately.";

                if (__instance.text) __instance.text.text = WrapSpeech(line, 33);
                ___currentDrink.DestroyItem();
                ___currentDrink = null;
                if (__instance.drinkButton) __instance.drinkButton.SetActive(false);
                return false;
            }

            private static string WrapSpeech(string v, int size)
            {
                if (string.IsNullOrEmpty(v)) return "";
                v = v.TrimStart();
                if (v.Length <= size) return v;
                int split = v.LastIndexOf(' ', size);
                if (split == -1) split = Math.Min(v.Length, size);
                return v.Substring(0, split) + (split >= v.Length ? "" : "\n" + WrapSpeech(v.Substring(split), size));
            }
        }
    }
}
