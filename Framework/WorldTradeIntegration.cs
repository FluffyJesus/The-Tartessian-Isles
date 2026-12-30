using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TheTartessianIsles.CustomGoods;
using UnityEngine;

namespace TheTartessianIsles.Framework
{
    /// <summary>
    /// Connects The Tartessian Isles archipelago seamlessly into Sailwind's world economy:
    /// <list type="bullet">
    ///   <item><b>Bidirectional Missions:</b> links every active Tartessian port bidirectionally with 11 key vanilla
    ///         trade ports across Aestrin, Al'Ankh, and Emerald Archipelago (both <see cref="Port.destinationPorts"/>
    ///         and <see cref="IslandMissionOffice"/>).</item>
    ///   <item><b>Exact Ocean Map Pins:</b> solves a 2D affine least-squares projection from live vanilla
    ///         <c>oceanMapLocation</c> pins so mission route lines point accurately to Tartessian coordinates.</item>
    ///   <item><b>5th EconomyUI Tab ("Tartessian"):</b> adds a dedicated 5th region bookmark tab inside
    ///         <see cref="EconomyUI"/> so Tartessian prices are visible from any port in the world.</item>
    ///   <item><b>Inter-Archipelago TraderBoats &amp; Shuttle:</b> connects Tartessian markets to vanilla
    ///         <c>TraderBoat(long)</c> ocean traders and spawns an autonomous save-safe
    ///         <c>TraderBoat(tartessian_shuttle)</c> serving Tartessia &harr; nearby hubs for live price reports and tavern rumors.</item>
    /// </list>
    /// </summary>
    public static class WorldTradeIntegration
    {
        private static int tartessianBookmarkIndex = -1;
        public static int TartessianBookmarkIndex => tartessianBookmarkIndex >= 0 ? tartessianBookmarkIndex : 4;

        // 11 key vanilla trade hubs & regional ports across all 3 archipelagos (verified against the ocean.unity):
        //   Aestrin/Medi: 15 Fort Aestrin, 16 Sunspire, 17 Mount Malefic, 18 Siren Song, 20 Happy Bay
        //   Al'Ankh:      0 Gold Rock City, 2 Neverdin, 3 Albacore Town, 6 Oasis
        //   Emerald:      9 Dragon Cliffs, 11 Crab Beach
        public static readonly int[] KeyVanillaTradePortIndices =
        {
            15, 16, 17, 18, 20,
            0, 2, 3, 6,
            9, 11
        };

        // Nearby hubs served by our dedicated Tartessian shuttle boat (plus all active Tartessian ports)
        private static readonly int[] ShuttleHubPortIndices = { 15, 20, 6, 0 };

        private static readonly FieldInfo PortDestinationPortsField = AccessTools.Field(typeof(Port), "destinationPorts");
        private static readonly FieldInfo MissionOfficeDestPortsField = AccessTools.Field(typeof(IslandMissionOffice), "destinationPorts");
        private static readonly MethodInfo MarketUpdateSelfPriceReportMethod = AccessTools.Method(typeof(IslandMarket), "UpdateSelfPriceReport");

        private static readonly FieldInfo EconomyBookmarkIslandsField = AccessTools.Field(typeof(EconomyUI), "bookmarkIslands");
        private static readonly FieldInfo EconomyRegionButtonsField = AccessTools.Field(typeof(EconomyUI), "regionButtons");
        private static readonly FieldInfo EconomyCurrentBookmarkField = AccessTools.Field(typeof(EconomyUI), "currentBookmark");
        private static readonly MethodInfo EconomyRefreshRegionButtonsMethod = AccessTools.Method(typeof(EconomyUI), "RefreshRegionButtons");
        private static readonly MethodInfo EconomyShowGoodPageMethod = AccessTools.Method(typeof(EconomyUI), "ShowGoodPage");
        private static readonly FieldInfo EconomyButtonTextField = AccessTools.Field(typeof(EconomyUIButton), "text");

        private static TraderBoat tartessianShuttle;
        private static bool shuttleSpawned;
        private static bool fifthTabCreated;

        /// <summary>
        /// Main entry point invoked right after <see cref="TartessianIslandManager.SpawnAll"/> finishes spawning islands.
        /// </summary>
        public static void InitializeAllWorldLinks(IReadOnlyList<PortContext> spawnedIslands)
        {
            if (spawnedIslands == null || spawnedIslands.Count == 0)
                return;

            try
            {
                List<Port> tartessianPorts = spawnedIslands
                    .Where(c => c != null && c.Port != null)
                    .Select(c => c.Port)
                    .ToList();

                if (tartessianPorts.Count == 0)
                    return;

                ConfigureOceanMapLocations(tartessianPorts);
                WireBidirectionalMissionRoutes(tartessianPorts);
                ConnectLongRangeTraderBoats(spawnedIslands);
                EnsureTartessianShuttle(spawnedIslands);

                if (EconomyUI.instance != null)
                    EnsureEconomyUIBookmarkTab(EconomyUI.instance);

                if (Plugin.Instance != null)
                    Plugin.Instance.StartCoroutine(DelayedSeedWorldPricesRoutine(tartessianPorts));
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"[WorldTrade] Failed during InitializeAllWorldLinks:\n{ex}");
            }
        }

        /// <summary>
        /// Re-synchronizes routes, EconomyUI bookmark tab, and missing price reports right after a save game is loaded.
        /// </summary>
        public static void SyncAfterSaveLoad()
        {
            try
            {
                IReadOnlyList<PortContext> spawned = TartessianIslandManager.SpawnedIslands;
                if (spawned == null || spawned.Count == 0)
                    return;

                List<Port> tartessianPorts = spawned
                    .Where(c => c != null && c.Port != null)
                    .Select(c => c.Port)
                    .ToList();

                if (tartessianPorts.Count == 0)
                    return;

                ConfigureOceanMapLocations(tartessianPorts);
                WireBidirectionalMissionRoutes(tartessianPorts);
                SeedBidirectionalPriceReports(tartessianPorts);

                if (EconomyUI.instance != null)
                    EnsureEconomyUIBookmarkTab(EconomyUI.instance);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[WorldTrade] Error during SyncAfterSaveLoad: {ex.Message}");
            }
        }

        private static IEnumerator DelayedSeedWorldPricesRoutine(List<Port> tartessianPorts)
        {
            // Wait 4 frames so every vanilla & Tartessian IslandMarket.DoPreheat() completes first
            yield return new WaitForEndOfFrame();
            yield return new WaitForEndOfFrame();
            yield return new WaitForEndOfFrame();
            yield return new WaitForEndOfFrame();

            try
            {
                WireBidirectionalMissionRoutes(tartessianPorts);
                SeedBidirectionalPriceReports(tartessianPorts);
                if (EconomyUI.instance != null)
                    EnsureEconomyUIBookmarkTab(EconomyUI.instance);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[WorldTrade] Error in DelayedSeedWorldPricesRoutine: {ex.Message}");
            }
        }

        // =====================================================================
        // 1. Bidirectional Cargo & Mail Mission Routes (Tartessia <-> 11 Key Vanilla Ports)
        // =====================================================================
        private static void WireBidirectionalMissionRoutes(List<Port> tartessianPorts)
        {
            if (Port.ports == null || PortDestinationPortsField == null)
                return;

            var partnerVanillaPorts = new List<Port>();
            for (int i = 0; i < KeyVanillaTradePortIndices.Length; i++)
            {
                int idx = KeyVanillaTradePortIndices[i];
                if (idx >= 0 && idx < Port.ports.Length && Port.ports[idx] != null)
                    partnerVanillaPorts.Add(Port.ports[idx]);
            }

            int outgoingAdded = 0;
            int incomingAdded = 0;

            // Outgoing: every Tartessian port -> all 11 partner vanilla ports + sibling Tartessian ports
            foreach (Port tPort in tartessianPorts)
            {
                var targets = new List<Port>(partnerVanillaPorts.Count + tartessianPorts.Count);
                targets.AddRange(partnerVanillaPorts);
                foreach (Port sibling in tartessianPorts)
                {
                    if (sibling != tPort)
                        targets.Add(sibling);
                }

                outgoingAdded += MergeDestinationPorts(tPort, targets);
            }

            // Incoming: every one of the 11 partner vanilla ports -> all active Tartessian ports
            foreach (Port vPort in partnerVanillaPorts)
            {
                incomingAdded += MergeDestinationPorts(vPort, tartessianPorts);
            }

            if (outgoingAdded > 0 || incomingAdded > 0)
            {
                Plugin.Log?.LogInfo(
                    $"[WorldTrade] Wired bidirectional mission routes across {tartessianPorts.Count} Tartessian port(s) & " +
                    $"{partnerVanillaPorts.Count} key vanilla ports (+{outgoingAdded} outgoing, +{incomingAdded} incoming links).");
            }
        }

        private static int MergeDestinationPorts(Port sourcePort, List<Port> additions)
        {
            if (!sourcePort || additions == null || additions.Count == 0)
                return 0;

            Port[] existing = PortDestinationPortsField.GetValue(sourcePort) as Port[] ?? Array.Empty<Port>();
            var merged = new List<Port>(existing.Length + additions.Count);
            for (int i = 0; i < existing.Length; i++)
            {
                if (existing[i] != null && existing[i] != sourcePort && !merged.Contains(existing[i]))
                    merged.Add(existing[i]);
            }

            int added = 0;
            for (int i = 0; i < additions.Count; i++)
            {
                Port target = additions[i];
                if (target != null && target != sourcePort && !merged.Contains(target))
                {
                    merged.Add(target);
                    added++;
                }
            }

            Port[] finalArray = merged.ToArray();
            if (added > 0)
                PortDestinationPortsField.SetValue(sourcePort, finalArray);

            // Keep IslandMissionOffice's cached destinationPorts synchronized even if Awake() already ran
            var office = sourcePort.GetComponent<IslandMissionOffice>();
            if (office != null && MissionOfficeDestPortsField != null)
            {
                Port[] officeExisting = MissionOfficeDestPortsField.GetValue(office) as Port[];
                if (added > 0 || officeExisting == null || officeExisting.Length != finalArray.Length)
                    MissionOfficeDestPortsField.SetValue(office, finalArray);
            }

            return added;
        }

        private static void SeedBidirectionalPriceReports(List<Port> tartessianPorts)
        {
            if (Port.ports == null || DebugMarketTracker.instance == null || PrefabsDirectory.instance == null)
                return;

            var partnerMarkets = new List<IslandMarket>();
            for (int i = 0; i < KeyVanillaTradePortIndices.Length; i++)
            {
                int idx = KeyVanillaTradePortIndices[i];
                if (idx >= 0 && idx < Port.ports.Length && Port.ports[idx] != null)
                {
                    var m = Port.ports[idx].GetComponent<IslandMarket>();
                    if (m != null)
                    {
                        PortRegistryPatches.EnsureMarketArrays(m);
                        CustomGoodsSavePatches.EnsureMarketGoodCapacity(m);
                        MarketUpdateSelfPriceReportMethod?.Invoke(m, null);
                        partnerMarkets.Add(m);
                    }
                }
            }

            var tartessianMarkets = new List<IslandMarket>();
            foreach (Port tPort in tartessianPorts)
            {
                var tm = tPort.GetComponent<IslandMarket>();
                if (tm != null)
                {
                    PortRegistryPatches.EnsureMarketArrays(tm);
                    CustomGoodsSavePatches.EnsureMarketGoodCapacity(tm);
                    MarketUpdateSelfPriceReportMethod?.Invoke(tm, null);
                    tartessianMarkets.Add(tm);
                }
            }

            int seededCount = 0;

            // Cross-seed Tartessian <-> 11 partner vanilla markets + Tartessian <-> Tartessian
            foreach (IslandMarket tm in tartessianMarkets)
            {
                PriceReport tSelf = tm.GetSelfPriceReport();
                int tIdx = tm.GetPortIndex();

                foreach (IslandMarket vm in partnerMarkets)
                {
                    int vIdx = vm.GetPortIndex();
                    PriceReport vSelf = vm.GetSelfPriceReport();

                    if (SeedReportIfMissing(tm, vIdx, vSelf)) seededCount++;
                    if (SeedReportIfMissing(vm, tIdx, tSelf)) seededCount++;
                }

                foreach (IslandMarket sibling in tartessianMarkets)
                {
                    if (sibling == tm) continue;
                    if (SeedReportIfMissing(tm, sibling.GetPortIndex(), sibling.GetSelfPriceReport()))
                        seededCount++;
                }
            }

            if (seededCount > 0)
            {
                Plugin.Log?.LogInfo($"[WorldTrade] Seeded {seededCount} bidirectional initial PriceReport(s) for immediate world missions & EconomyUI visibility.");
            }
        }

        private static bool SeedReportIfMissing(IslandMarket targetMarket, int sourcePortIndex, PriceReport sourceReport)
        {
            if (!targetMarket || sourceReport == null || !sourceReport.approved)
                return false;
            if (targetMarket.knownPrices == null || sourcePortIndex < 0 || sourcePortIndex >= targetMarket.knownPrices.Length)
                return false;

            PriceReport existing = targetMarket.knownPrices[sourcePortIndex];
            if (existing != null && existing.approved)
                return false;

            var copy = new PriceReport(sourceReport);
            CustomGoodsSavePatches.EnsurePriceReportGoodCapacity(copy);
            targetMarket.knownPrices[sourcePortIndex] = copy;
            return true;
        }

        // =====================================================================
        // 2. Exact Ocean Map Pin Projection (2D Affine Least-Squares from Vanilla Pins)
        // =====================================================================
        private static void ConfigureOceanMapLocations(List<Port> tartessianPorts)
        {
            if (Port.ports == null || FloatingOriginManager.instance == null)
                return;

            Transform mapParent = null;
            var samples = new List<(float lon, float lat, Vector3 localPos)>();

            for (int i = 0; i < Math.Min(Port.ports.Length, PortRegistryPatches.FirstCustomPortIndex); i++)
            {
                Port p = Port.ports[i];
                if (!p || !p.oceanMapLocation || p.oceanMapLocation == p.transform)
                    continue;

                if (mapParent == null)
                    mapParent = p.oceanMapLocation.parent;
                else if (p.oceanMapLocation.parent != mapParent)
                    continue;

                Vector3 globe = FloatingOriginManager.instance.GetGlobeCoords(p.transform);
                samples.Add((globe.x, globe.z, p.oceanMapLocation.localPosition));
            }

            if (mapParent == null || samples.Count < 3)
            {
                Plugin.Log?.LogWarning($"[WorldTrade] Could not calibrate Ocean Map pins (found {samples.Count} vanilla reference pins).");
                return;
            }

            if (!TrySolveAffine2D(samples, out double ax, out double bx, out double cx, out double ay, out double by, out double cy, out float avgZ))
            {
                Plugin.Log?.LogWarning("[WorldTrade] Ocean Map affine calibration matrix was singular — skipping pin placement.");
                return;
            }

            foreach (Port tPort in tartessianPorts)
            {
                if (!tPort) continue;

                Vector3 globe = FloatingOriginManager.instance.GetGlobeCoords(tPort.transform);
                float mapX = (float)(ax * globe.x + bx * globe.z + cx);
                float mapY = (float)(ay * globe.x + by * globe.z + cy);
                Vector3 pinLocalPos = new Vector3(mapX, mapY, avgZ);

                string pinName = $"tartessian_ocean_pin_{tPort.portIndex}";
                Transform existingPin = mapParent.Find(pinName);
                if (!existingPin)
                {
                    var pinObj = new GameObject(pinName);
                    pinObj.transform.SetParent(mapParent, false);
                    existingPin = pinObj.transform;
                }

                existingPin.localPosition = pinLocalPos;
                existingPin.localRotation = Quaternion.identity;
                existingPin.localScale = Vector3.one;
                tPort.oceanMapLocation = existingPin;

                Plugin.Log?.LogInfo(
                    $"[WorldTrade] Calibrated Ocean Map pin for '{tPort.GetPortName()}' ({globe.z:F2}N, {globe.x:F2}E) -> " +
                    $"localPos ({mapX:F4}, {mapY:F4}, {avgZ:F4}) using {samples.Count} vanilla anchors.");
            }
        }

        private static bool TrySolveAffine2D(
            List<(float lon, float lat, Vector3 localPos)> pts,
            out double ax, out double bx, out double cx,
            out double ay, out double by, out double cy,
            out float avgZ)
        {
            ax = bx = cx = ay = by = cy = 0.0;
            avgZ = 0f;

            // Build normal equations M * [a, b, c]^T = rhs for X and Y
            double sLL = 0, sLB = 0, sL = 0, sBB = 0, sB = 0, n = pts.Count;
            double rLx = 0, rBx = 0, rx = 0;
            double rLy = 0, rBy = 0, ry = 0;
            double sumZ = 0;

            for (int i = 0; i < pts.Count; i++)
            {
                double L = pts[i].lon;
                double B = pts[i].lat;
                double x = pts[i].localPos.x;
                double y = pts[i].localPos.y;
                sumZ += pts[i].localPos.z;

                sLL += L * L;
                sLB += L * B;
                sL += L;
                sBB += B * B;
                sB += B;

                rLx += L * x;
                rBx += B * x;
                rx += x;

                rLy += L * y;
                rBy += B * y;
                ry += y;
            }

            avgZ = (float)(sumZ / n);

            double det = Det3(
                sLL, sLB, sL,
                sLB, sBB, sB,
                sL, sB, n);

            if (Math.Abs(det) < 1e-9)
                return false;

            ax = Det3(rLx, sLB, sL, rBx, sBB, sB, rx, sB, n) / det;
            bx = Det3(sLL, rLx, sL, sLB, rBx, sB, sL, rx, n) / det;
            cx = Det3(sLL, sLB, rLx, sLB, sBB, rBx, sL, sB, rx) / det;

            ay = Det3(rLy, sLB, sL, rBy, sBB, sB, ry, sB, n) / det;
            by = Det3(sLL, rLy, sL, sLB, rBy, sB, sL, ry, n) / det;
            cy = Det3(sLL, sLB, rLy, sLB, sBB, rBy, sL, sB, ry) / det;

            return true;
        }

        private static double Det3(
            double a, double b, double c,
            double d, double e, double f,
            double g, double h, double i)
        {
            return a * (e * i - f * h)
                 - b * (d * i - f * g)
                 + c * (d * h - e * g);
        }

        // =====================================================================
        // 3. Inter-Archipelago TraderBoat(long) Integration + Autonomous Shuttle
        // =====================================================================
        private static void ConnectLongRangeTraderBoats(IReadOnlyList<PortContext> spawnedIslands)
        {
            TraderBoat[] longBoats = UnityEngine.Object.FindObjectsOfType<TraderBoat>()
                .Where(b => b != null && !string.IsNullOrEmpty(b.name) &&
                            b.name.IndexOf("(long)", StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(b => b.name, StringComparer.Ordinal)
                .ToArray();

            if (longBoats.Length == 0)
            {
                Plugin.Log?.LogInfo("[WorldTrade] No vanilla TraderBoat(long) instances found in scene.");
                return;
            }

            foreach (PortContext ctx in spawnedIslands)
            {
                if (ctx == null || !ctx.Market) continue;

                // Hub port (Puerto Monteblanco) connects to half of all ocean traders (6/13);
                // secondary Tartessian ports connect to ~3/13 for balanced world traffic without economy flooding.
                int stride = ctx.Def.IsHubPort ? 2 : 4;
                int offset = ctx.Def.IsHubPort ? 0 : 1;
                int attached = 0;

                for (int i = 0; i < longBoats.Length; i++)
                {
                    if ((i + offset) % stride != 0) continue;

                    TraderBoat boat = longBoats[i];
                    IslandMarket[] dests = boat.destinations ?? Array.Empty<IslandMarket>();
                    if (!dests.Contains(ctx.Market))
                    {
                        Array.Resize(ref dests, dests.Length + 1);
                        dests[dests.Length - 1] = ctx.Market;
                        boat.destinations = dests;
                        attached++;
                    }

                    if (boat.carriedPriceReports == null || boat.carriedPriceReports.Length <= ctx.PortIndex)
                    {
                        boat.carriedPriceReports = PortRegistryPatches.ResizePriceReports(
                            boat.carriedPriceReports, Math.Max(PortRegistryPatches.PortCapacity, ctx.PortIndex + 1));
                    }
                    CustomGoodsSavePatches.EnsurePriceReportsGoodCapacity(boat.carriedPriceReports);
                }

                Plugin.Log?.LogInfo(
                    $"[WorldTrade] Connected '{ctx.Def.DisplayName}' to {attached} inter-archipelago TraderBoat(long) vessel(s).");
            }
        }

        private static void EnsureTartessianShuttle(IReadOnlyList<PortContext> spawnedIslands)
        {
            var route = new List<IslandMarket>();

            foreach (PortContext ctx in spawnedIslands)
            {
                if (ctx != null && ctx.Market != null && !route.Contains(ctx.Market))
                    route.Add(ctx.Market);
            }

            if (Port.ports != null)
            {
                for (int i = 0; i < ShuttleHubPortIndices.Length; i++)
                {
                    int idx = ShuttleHubPortIndices[i];
                    if (idx >= 0 && idx < Port.ports.Length && Port.ports[idx] != null)
                    {
                        var m = Port.ports[idx].GetComponent<IslandMarket>();
                        if (m != null && !route.Contains(m))
                            route.Add(m);
                    }
                }
            }

            if (route.Count < 2)
                return;

            if (shuttleSpawned && tartessianShuttle != null)
            {
                tartessianShuttle.destinations = route.ToArray();
                return;
            }

            // Intentionally NOT added to SaveLoadManager.traderBoats so old/new saves stay 100% safe
            // even if the mod is added or removed later. Registers in TraderBoat.traderBoats for live tavern rumors!
            var shuttleObj = new GameObject("TraderBoat(tartessian_shuttle)");
            shuttleObj.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(shuttleObj);

            var boat = shuttleObj.AddComponent<TraderBoat>();
            boat.goodsCapacity = 18; // TraderBoat.Start divides by 3 -> 6 goods per leg
            boat.weightCapacity = 2500;
            boat.islandWaitTime = 1.2f;
            boat.debugTravelTime = 1.0f;
            boat.destinations = route.ToArray();

            shuttleObj.SetActive(true);

            if (boat.carriedPriceReports == null || boat.carriedPriceReports.Length < PortRegistryPatches.PortCapacity)
                boat.carriedPriceReports = PortRegistryPatches.ResizePriceReports(boat.carriedPriceReports, PortRegistryPatches.PortCapacity);
            CustomGoodsSavePatches.EnsurePriceReportsGoodCapacity(boat.carriedPriceReports);

            tartessianShuttle = boat;
            shuttleSpawned = true;

            string routeNames = string.Join(" <-> ", route.Select(m => m.GetPortName()));
            Plugin.Log?.LogInfo($"[WorldTrade] Launched autonomous TraderBoat(tartessian_shuttle) on route: {routeNames}.");
        }

        // =====================================================================
        // 4. 5th+ EconomyUI Region Bookmark Tab ("Tartessian") — safe with Age of Exploration & vanilla null text field
        // =====================================================================
        public static void EnsureEconomyUIBookmarkTab(EconomyUI ui)
        {
            if (!ui || EconomyBookmarkIslandsField == null || EconomyRegionButtonsField == null)
                return;

            try
            {
                int[] tartessianPortIndices = GetActiveTartessianPortIndices();

                // 1. Allocate a dynamic bookmark slot (4 on vanilla, or next free if another mod like Age of Exploration added one)
                int[][] bookmarks = EconomyBookmarkIslandsField.GetValue(ui) as int[][];
                if (bookmarks == null)
                    return;

                if (tartessianBookmarkIndex < 0)
                    tartessianBookmarkIndex = Math.Max(4, bookmarks.Length);

                if (bookmarks.Length <= tartessianBookmarkIndex)
                    Array.Resize(ref bookmarks, tartessianBookmarkIndex + 1);

                bookmarks[tartessianBookmarkIndex] = tartessianPortIndices;
                EconomyBookmarkIslandsField.SetValue(ui, bookmarks);

                // 2. Clone the 4th region button ("Lagoon") into a clean tab ("Tartessian") on row 2
                if (fifthTabCreated)
                    return;

                EconomyUIButton[] buttons = EconomyRegionButtonsField.GetValue(ui) as EconomyUIButton[];
                if (buttons == null || buttons.Length < 4)
                    return;

                EconomyUIButton template = buttons[3];
                if (!template)
                    return;

                // Verified from the ocean.unity:
                //   buttons[0..2] (Al'Ankh, Emerald, Aestrin) sit on row 1 (y ~ 0.458, X step ~ -0.082).
                //   buttons[3] (Lagoon) sits on row 2 above them (x ~ -0.446, y ~ 0.483).
                // Place Lagoon and our new tab "Tartessian" symmetrically side-by-side on row 2!
                Vector3 row2Center = template.transform.localPosition;
                float row1StepX = Mathf.Abs(buttons[1].transform.localPosition.x - buttons[0].transform.localPosition.x);
                float halfSpacingX = Mathf.Clamp(row1StepX * 0.56f, 0.038f, 0.055f);

                GameObject cloneObj = UnityEngine.Object.Instantiate(template.gameObject, template.transform.parent);
                cloneObj.name = "region_button_tartessian";
                cloneObj.SetActive(true);

                var newBtn = cloneObj.GetComponent<EconomyUIButton>();
                if (!newBtn)
                {
                    UnityEngine.Object.Destroy(cloneObj);
                    return;
                }

                newBtn.index = tartessianBookmarkIndex;

                // CRITICAL: Vanilla bookmark buttons leave EconomyUIButton.text == null (their label is a child TextMesh!).
                // Never call SetButtonText() unconditionally — wire and update the child TextMesh directly.
                TextMesh newTm = EconomyButtonTextField?.GetValue(newBtn) as TextMesh ?? newBtn.GetComponentInChildren<TextMesh>(true);
                if (newTm)
                {
                    EconomyButtonTextField?.SetValue(newBtn, newTm);
                    newTm.text = "Tartessian\nIsles";
                    newTm.characterSize *= 0.90f;
                }

                // Keep buttons[0..2] completely untouched; shift Lagoon slightly right (+X) and Tartessian left (-X) on row 2
                template.transform.localPosition = new Vector3(row2Center.x + halfSpacingX, row2Center.y, row2Center.z);
                newBtn.transform.localPosition = new Vector3(row2Center.x - halfSpacingX, row2Center.y, row2Center.z);
                newBtn.transform.localRotation = template.transform.localRotation;
                newBtn.transform.localScale = template.transform.localScale;

                var updated = new EconomyUIButton[buttons.Length + 1];
                for (int i = 0; i < buttons.Length; i++)
                    updated[i] = buttons[i];
                updated[buttons.Length] = newBtn;

                EconomyRegionButtonsField.SetValue(ui, updated);
                fifthTabCreated = true;

                Plugin.Log?.LogInfo(
                    $"[WorldTrade] Installed EconomyUI bookmark tab 'Tartessian' (index={tartessianBookmarkIndex}, activePorts={tartessianPortIndices.Length}).");
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[WorldTrade] Could not install EconomyUI 'Tartessian' tab safely: {ex.Message}");
            }
        }

        private static int[] GetActiveTartessianPortIndices()
        {
            IReadOnlyList<PortContext> spawned = TartessianIslandManager.SpawnedIslands;
            if (spawned == null || spawned.Count == 0)
                return Array.Empty<int>();

            var indices = new List<int>(spawned.Count);
            for (int i = 0; i < spawned.Count; i++)
            {
                PortContext ctx = spawned[i];
                if (ctx != null && ctx.Port != null && Port.ports != null &&
                    ctx.PortIndex >= 0 && ctx.PortIndex < Port.ports.Length && Port.ports[ctx.PortIndex] != null)
                {
                    indices.Add(ctx.PortIndex);
                }
            }
            return indices.ToArray();
        }

        // =====================================================================
        // Harmony Patches for EconomyUI "Tartessian" Tab (intentionally NOT patching Awake/InitializeRegionIslands!)
        // =====================================================================
        [HarmonyPatch(typeof(EconomyUI))]
        internal static class EconomyUIBookmarkPatches
        {
            [HarmonyPostfix]
            [HarmonyPatch("OpenUI")]
            private static void OpenUIPostfix(EconomyUI __instance, IslandMarket islandMarket)
            {
                if (!__instance || !islandMarket)
                    return;

                EnsureEconomyUIBookmarkTab(__instance);

                if (PortRegistryPatches.IsTartessianPortIndex(islandMarket.GetPortIndex()) && tartessianBookmarkIndex >= 0)
                {
                    int[][] bookmarks = EconomyBookmarkIslandsField?.GetValue(__instance) as int[][];
                    if (bookmarks != null && bookmarks.Length > tartessianBookmarkIndex &&
                        bookmarks[tartessianBookmarkIndex] != null && bookmarks[tartessianBookmarkIndex].Length > 0)
                    {
                        EconomyCurrentBookmarkField?.SetValue(__instance, tartessianBookmarkIndex);
                        EconomyRefreshRegionButtonsMethod?.Invoke(__instance, null);
                        EconomyShowGoodPageMethod?.Invoke(__instance, new object[] { __instance.currentSelectedGood });
                    }
                }
            }

            [HarmonyPrefix]
            [HarmonyPatch("ChangeRegionBookmark")]
            private static void ChangeRegionBookmarkPrefix(EconomyUI __instance, ref int newRegion)
            {
                EnsureEconomyUIBookmarkTab(__instance);

                int[][] bookmarks = EconomyBookmarkIslandsField?.GetValue(__instance) as int[][];
                if (bookmarks == null || newRegion < 0 || newRegion >= bookmarks.Length ||
                    bookmarks[newRegion] == null || bookmarks[newRegion].Length == 0)
                {
                    newRegion = 0;
                }
            }

            [HarmonyPrefix]
            [HarmonyPatch("ShowGoodPage")]
            private static void ShowGoodPagePrefix(EconomyUI __instance, ref int ___currentBookmark, int[][] ___bookmarkIslands)
            {
                if (___bookmarkIslands == null || ___bookmarkIslands.Length == 0)
                    return;

                if (___currentBookmark < 0 || ___currentBookmark >= ___bookmarkIslands.Length ||
                    ___bookmarkIslands[___currentBookmark] == null)
                {
                    ___currentBookmark = 0;
                }
            }
        }
    }
}
