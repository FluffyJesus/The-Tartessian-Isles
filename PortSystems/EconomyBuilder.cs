using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TheTartessianIsles.CustomGoods;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Universal wholesale economy, port core, mission office, port clerk, and currency exchange builder.
    /// Operates on any Tartessian Isles island strictly from markers defined in <c>PORT_MARKERS_SPEC.md</c>:
    /// <list type="bullet">
    ///   <item><c>marker_port_center</c> — <see cref="Port"/>, <see cref="IslandEconomy"/>, <see cref="IslandMarket"/>,
    ///         <see cref="IslandMarketWarehouseArea"/>, <see cref="IslandMissionOffice"/></item>
    ///   <item><c>marker_port_warehouse</c> — trigger collider volume for player wholesale cargo selling</item>
    ///   <item><c>marker_port_dude</c> — <see cref="PortDude"/> + <c>"Good"</c> delivery trigger collider</item>
    ///   <item><c>marker_port_trade</c> — <see cref="GPButtonPortMissions"/> (<c>openEconomyUI = true</c>)</item>
    ///   <item><c>marker_port_missions</c> — <see cref="GPButtonPortMissions"/> (<c>openEconomyUI = false</c>)</item>
    ///   <item><c>marker_port_currency</c> — <see cref="CurrencyExchangeUIButton"/> (<c>ButtonFunction.openUI</c>)</item>
    /// </list>
    /// </summary>
    public sealed class EconomyBuilder : IPortSystemBuilder
    {
        public string Name => "EconomyBuilder";
        public int Order => 10;

        private const int DefaultLayer = 0;
        private const int IgnoreRaycastLayer = 2;

        // Vanilla production tuning (verified against Sailwind the ocean.unity + IslandMarket.EconCycle):
        // With supplyPurchaseLimit = 1f and goodsSoftCapOverride = 50..60 (effective soft cap = * 0.33 = 16.5..19.8):
        // - Regular exports (+1.6f) preheat to ~12..16 crates in stock at export discount.
        // - Rare exports (+0.22f, capped by TartessianRareSupplyLimiter) preheat to ~2..4 crates (scarce & pricey).
        // - Imports (-1.6f) preheat to ~-12..-16 (high local sell price, never sold by port).
        // - Neutral goods (-0.25f) mirror vanilla mild baseline consumption.
        private const float RegularExportProduction = 1.6f;
        private const float ModerateExportProduction = 0.65f;
        private const float RareExportProduction = 0.22f;
        private const float ImportProduction = -1.6f;
        private const float ModerateImportProduction = -0.85f;
        private const float NeutralProduction = -0.25f;

        private const float RareMinInitialSupply = 2.15f;
        private const float RareMaxSupplyCap = 4.25f;

        private const int MailGoodIndex = 51;
        private const int VanillaMarketRequiredRepLevel = 1;

        private static readonly Vector3 DefaultWarehouseSize = new Vector3(12f, 4f, 12f);
        private static readonly Vector3 DefaultPortDudeTriggerSize = new Vector3(3.5f, 3f, 3.5f);

        private static readonly FieldInfo PortNameField = AccessTools.Field(typeof(Port), "portName");
        private static readonly FieldInfo ProducedGoodPrefabsField = AccessTools.Field(typeof(Port), "producedGoodPrefabs");
        private static readonly FieldInfo DestinationPortsField = AccessTools.Field(typeof(Port), "destinationPorts");

        private static readonly FieldInfo PortDudePortField = AccessTools.Field(typeof(PortDude), "port");
        private static readonly FieldInfo PortDudeMissionTableField = AccessTools.Field(typeof(PortDude), "missionTable");

        private static readonly FieldInfo GPButtonPortDudeField = AccessTools.Field(typeof(GPButtonPortMissions), "portDude");
        private static readonly FieldInfo GPButtonOpenEconomyField = AccessTools.Field(typeof(GPButtonPortMissions), "openEconomyUI");

        private static readonly FieldInfo CurrencyFunctionField = AccessTools.Field(typeof(CurrencyExchangeUIButton), "function");
        private static readonly FieldInfo MissionOfficeDestPortsField = AccessTools.Field(typeof(IslandMissionOffice), "destinationPorts");
        private static readonly MethodInfo MarketUpdateSelfPriceReportMethod = AccessTools.Method(typeof(IslandMarket), "UpdateSelfPriceReport");

        public void Build(PortContext ctx)
        {
            if (ctx == null || !ctx.Root || ctx.Def == null)
                return;

            // Currency exchange is independent of Port/PortDude and works even if marker_port_center is not placed yet.
            SetupCurrencyExchange(ctx);

            GameObject centerMarker = ctx.FindMarker("marker_port_center");
            if (!centerMarker)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Marker 'marker_port_center' not found — skipping wholesale port economy setup.");
                return;
            }

            ctx.HideMarkerVisuals(centerMarker);

            GameObject warehouseMarker = ctx.FindMarker("marker_port_warehouse");
            if (warehouseMarker)
            {
                ctx.HideMarkerVisuals(warehouseMarker);
            }
            else
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Marker 'marker_port_warehouse' not found — wholesale selling trigger will be skipped until placed.");
            }

            // Build the core port host as a DIRECT child of ctx.Root so IslandEconomy.Start()
            // (`transform.parent.GetComponent<IslandHorizon>().economy = this`) always resolves ctx.Horizon cleanly,
            // while inheriting marker_port_center's exact world position & forward (+Z crate spawn axis).
            GameObject portHost = CreatePortCoreHost(ctx, centerMarker, warehouseMarker);
            if (!portHost)
                return;

            Port port = portHost.GetComponent<Port>();
            IslandMarket market = portHost.GetComponent<IslandMarket>();
            IslandMissionOffice missionOffice = portHost.GetComponent<IslandMissionOffice>();

            ctx.Port = port;
            ctx.Market = market;

            // Attach PortDude and interactive market/mission buttons
            GameObject missionsMarker = ctx.FindMarker("marker_port_missions");
            GameObject tradeMarker = ctx.FindMarker("marker_port_trade");
            PortDude portDude = SetupPortDude(ctx, port, missionsMarker ? missionsMarker.transform : portHost.transform);

            if (portDude)
            {
                SetupPortButton(ctx, tradeMarker, "marker_port_trade", portDude, openEconomyUI: true,
                    lookText: "Trade market", propColor: new Color(0.45f, 0.24f, 0.14f), propScale: new Vector3(0.45f, 0.08f, 0.35f));

                SetupPortButton(ctx, missionsMarker, "marker_port_missions", portDude, openEconomyUI: false,
                    lookText: "Missions", propColor: new Color(0.62f, 0.50f, 0.32f), propScale: new Vector3(0.48f, 0.07f, 0.36f));
            }
            else
            {
                if (tradeMarker)
                {
                    ctx.HideMarkerVisuals(tradeMarker);
                    ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Skipping 'marker_port_trade' because 'marker_port_dude' is missing.");
                }
                if (missionsMarker)
                {
                    ctx.HideMarkerVisuals(missionsMarker);
                    ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Skipping 'marker_port_missions' because 'marker_port_dude' is missing.");
                }
            }

            // Schedule a post-spawn sync (after all islands finish spawning and IslandMarket.DoPreheat completes)
            // to refresh IslandMissionOffice.destinationPorts and seed knownPrices so missions are available right away.
            var postInit = portHost.AddComponent<TartessianEconomyPostInit>();
            postInit.Initialize(port, market, missionOffice, ctx.Def.GetRareExportGoodIndices(), RareMinInitialSupply, RareMaxSupplyCap);

            LogReputationGateDetails(ctx, port);
        }

        private GameObject CreatePortCoreHost(PortContext ctx, GameObject centerMarker, GameObject warehouseMarker)
        {
            PortRegistryPatches.EnsureRegistryCapacity(minPortCapacity: ctx.PortIndex + 1);

            var portHost = new GameObject($"port_{ctx.Def.Id}");
            portHost.SetActive(false);
            portHost.layer = IgnoreRaycastLayer;
            portHost.transform.SetParent(ctx.Root.transform, false);
            portHost.transform.position = centerMarker.transform.position;
            portHost.transform.rotation = centerMarker.transform.rotation;
            portHost.transform.localScale = Vector3.one;

            // 1. Port component
            var port = portHost.AddComponent<Port>();
            port.portIndex = ctx.PortIndex;
            port.hubPort = ctx.Def.IsHubPort;
            // Use Ocean Map for inter-archipelago routes (like Oasis & Happy Bay) while keeping intra-archipelago
            // distances (< 140) in Local Missions; exact oceanMapLocation is computed by WorldTradeIntegration.
            port.alwaysUseWorldMap = true;
            port.region = ctx.Def.Region;
            port.localMap = LocalMap.none;
            port.localMapLocation = null;
            port.oceanMapLocation = null;

            PortNameField?.SetValue(port, ctx.Def.DisplayName);

            int[] exportIndices = ctx.Def.GetExportGoodIndices();
            int[] moderateExportIndices = ctx.Def.GetModerateExportGoodIndices();
            int[] rareExportIndices = ctx.Def.GetRareExportGoodIndices();
            int[] importIndices = ctx.Def.GetImportGoodIndices();
            int[] moderateImportIndices = ctx.Def.GetModerateImportGoodIndices();

            ProducedGoodPrefabsField?.SetValue(port, BuildProducedGoodPrefabs(exportIndices, moderateExportIndices, rareExportIndices));
            DestinationPortsField?.SetValue(port, BuildInitialDestinationPorts(port, ctx.Def.Region));

            // 2. IslandEconomy component (required by Port.island and Shopkeeper)
            var economy = portHost.AddComponent<IslandEconomy>();
            economy.baseDemand = BuildBaseDemandArray(importIndices, moderateImportIndices);
            port.island = economy;
            if (ctx.Horizon)
                ctx.Horizon.economy = economy;

            // 3. IslandMarketWarehouseArea (always attached so EconomyUI.OpenUI -> GetWarehouseArea().ValidateList() never NREs)
            portHost.AddComponent<IslandMarketWarehouseArea>();
            if (warehouseMarker)
            {
                AttachWarehouseTriggerCollider(portHost, warehouseMarker);
            }

            // 4. IslandMarket component (production, limits, soft cap, DoPreheat in Start)
            var market = portHost.AddComponent<IslandMarket>();
            market.production = BuildProductionArray(exportIndices, moderateExportIndices, rareExportIndices, importIndices, moderateImportIndices);
            market.supplyPurchaseLimit = 1f;
            market.pricePerGoodMult = 1f;
            market.goodsSoftCapOverride = ctx.Def.IsHubPort ? 60f : 50f;
            market.allowCurrencyConversion = false;
            market.wealthMult = 0.001f;
            market.econCycleDuration = 1f;

            // 5. IslandMissionOffice component (reads Port.destinationPorts and IslandMarket in Awake)
            portHost.AddComponent<IslandMissionOffice>();

            // Activate host so all Awake() methods execute cleanly with every sibling component & field already populated.
            portHost.SetActive(true);

            // Register in Port.ports immediately so downstream builders (e.g. TavernBuilder) and other islands can resolve it.
            Port.ports[ctx.PortIndex] = port;

            // Ensure self price report has valid values even before Start()/DoPreheat() finishes next frame.
            if (DebugMarketTracker.instance != null && PrefabsDirectory.instance != null)
                MarketUpdateSelfPriceReportMethod?.Invoke(market, null);

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Core economy created (portIndex={ctx.PortIndex}, region={ctx.Def.Region}, hub={ctx.Def.IsHubPort}) | " +
                $"exports={exportIndices.Length}, modExports={moderateExportIndices.Length}, rareExports={rareExportIndices.Length} (cap={RareMaxSupplyCap:F1}), " +
                $"imports={importIndices.Length}, moderateImports={moderateImportIndices.Length}, " +
                $"warehouseTrigger={(warehouseMarker ? "attached" : "missing")}.");

            return portHost;
        }

        private static void AttachWarehouseTriggerCollider(GameObject portHost, GameObject warehouseMarker)
        {
            // Kinematic Rigidbody on portHost enables compound trigger routing from an oriented child BoxCollider
            // that matches marker_port_warehouse's exact world transform and dimensions.
            var rb = portHost.GetComponent<Rigidbody>();
            if (!rb) rb = portHost.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;

            Vector3 worldCenter;
            Vector3 worldSize;
            Quaternion worldRot;
            ExtractTriggerBounds(warehouseMarker, DefaultWarehouseSize, out worldCenter, out worldSize, out worldRot);

            var triggerObj = new GameObject("warehouse_trigger");
            triggerObj.layer = IgnoreRaycastLayer;
            triggerObj.transform.SetParent(portHost.transform, false);
            triggerObj.transform.position = worldCenter;
            triggerObj.transform.rotation = worldRot;
            triggerObj.transform.localScale = Vector3.one;

            var col = triggerObj.AddComponent<BoxCollider>();
            col.isTrigger = true;
            col.center = Vector3.zero;
            col.size = worldSize;
        }

        private PortDude SetupPortDude(PortContext ctx, Port port, Transform missionTable)
        {
            GameObject dudeMarker = ctx.FindMarker("marker_port_dude");
            if (!dudeMarker)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Marker 'marker_port_dude' not found — skipping PortDude delivery clerk.");
                return null;
            }

            ctx.HideMarkerVisuals(dudeMarker);
            AtmosphereAndNpcBuilder.AttachAnimationsToMarkerIfAuthored(dudeMarker, seedIndex: 101);

            // Create PortDude on an inactive child at marker_port_dude so PortDude.Awake() runs AFTER port & missionTable are set.
            var dudeObj = new GameObject("port_dude");
            dudeObj.SetActive(false);
            dudeObj.layer = IgnoreRaycastLayer;
            dudeObj.transform.SetParent(dudeMarker.transform, false);
            dudeObj.transform.localPosition = Vector3.zero;
            dudeObj.transform.localRotation = Quaternion.identity;
            dudeObj.transform.localScale = Vector3.one;

            var trigger = dudeObj.AddComponent<BoxCollider>();
            trigger.isTrigger = true;
            trigger.center = new Vector3(0f, DefaultPortDudeTriggerSize.y * 0.5f, 0f);
            trigger.size = DefaultPortDudeTriggerSize;

            var dude = dudeObj.AddComponent<PortDude>();
            PortDudePortField?.SetValue(dude, port);
            PortDudeMissionTableField?.SetValue(dude, missionTable);

            dudeObj.SetActive(true);
            port.RegisterDude(dude);

            ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] PortDude registered with mission delivery trigger ({DefaultPortDudeTriggerSize.x}x{DefaultPortDudeTriggerSize.y}x{DefaultPortDudeTriggerSize.z}m).");
            return dude;
        }

        private void SetupPortButton(
            PortContext ctx,
            GameObject marker,
            string markerName,
            PortDude portDude,
            bool openEconomyUI,
            string lookText,
            Color propColor,
            Vector3 propScale)
        {
            if (!marker)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Marker '{markerName}' not found — skipping.");
                return;
            }

            ctx.HideMarkerVisuals(marker);

            GameObject target = ResolveOrCreateInteractiveButtonTarget(marker, markerName + "_btn", propColor, propScale);
            target.layer = DefaultLayer;

            var btn = target.GetComponent<GPButtonPortMissions>();
            if (!btn) btn = target.AddComponent<GPButtonPortMissions>();

            btn.lookText = lookText;
            GPButtonPortDudeField?.SetValue(btn, portDude);
            GPButtonOpenEconomyField?.SetValue(btn, openEconomyUI);

            ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Attached GPButtonPortMissions on '{markerName}' (openEconomyUI={openEconomyUI}, lookText='{lookText}').");
        }

        private void SetupCurrencyExchange(PortContext ctx)
        {
            GameObject marker = ctx.FindMarker("marker_port_currency");
            if (!marker)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Marker 'marker_port_currency' not found — skipping currency exchange desk.");
                return;
            }

            ctx.HideMarkerVisuals(marker);

            GameObject target = ResolveOrCreateInteractiveButtonTarget(
                marker,
                "currency_exchange_btn",
                new Color(0.72f, 0.56f, 0.22f),
                new Vector3(0.40f, 0.22f, 0.30f));
            target.layer = DefaultLayer;

            var btn = target.GetComponent<CurrencyExchangeUIButton>();
            if (!btn) btn = target.AddComponent<CurrencyExchangeUIButton>();

            btn.lookText = "Exchange currency";
            SetCurrencyButtonOpenUI(btn);

            ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Attached CurrencyExchangeUIButton (openUI) on 'marker_port_currency'.");
        }

        private static void SetCurrencyButtonOpenUI(CurrencyExchangeUIButton btn)
        {
            if (!btn || CurrencyFunctionField == null) return;
            try
            {
                Type enumType = CurrencyFunctionField.FieldType;
                object openUiValue = Enum.Parse(enumType, "openUI", ignoreCase: true);
                CurrencyFunctionField.SetValue(btn, openUiValue);
            }
            catch
            {
                // Fallback to verified ordinal 6 (ButtonFunction.openUI)
                CurrencyFunctionField.SetValue(btn, Enum.ToObject(CurrencyFunctionField.FieldType, 6));
            }
        }

        /// <summary>
        /// Uses an existing visible child mesh under <paramref name="marker"/> if present, otherwise creates a neat
        /// stylized interactive prop child on layer 0 with <see cref="MeshRenderer"/> + solid <see cref="BoxCollider"/>
        /// so <see cref="GoPointer"/> raycasts and <c>cakeslice.Outline</c> work reliably.
        /// </summary>
        private static GameObject ResolveOrCreateInteractiveButtonTarget(
            GameObject marker,
            string fallbackChildName,
            Color propColor,
            Vector3 propScale)
        {
            // Prefer an existing visible child renderer authored in the Unity prefab (e.g. ledger book or strongbox mesh).
            foreach (Renderer r in marker.GetComponentsInChildren<Renderer>(true))
            {
                if (!r || r.gameObject == marker) continue;
                GameObject childGo = r.gameObject;
                EnsureNonTriggerCollider(childGo, propScale);
                return childGo;
            }

            // Otherwise create a clean visible interactive prop at the marker's position.
            GameObject prop = GameObject.CreatePrimitive(PrimitiveType.Cube);
            prop.name = fallbackChildName;
            prop.layer = DefaultLayer;
            prop.transform.SetParent(marker.transform, false);
            prop.transform.localPosition = new Vector3(0f, propScale.y * 0.5f, 0f);
            prop.transform.localRotation = Quaternion.identity;
            prop.transform.localScale = propScale;

            var mr = prop.GetComponent<MeshRenderer>();
            if (mr)
            {
                Shader shader = Shader.Find("Standard") ?? Shader.Find("Diffuse");
                if (shader)
                {
                    var mat = new Material(shader) { color = propColor };
                    mr.sharedMaterial = mat;
                }
            }

            var col = prop.GetComponent<BoxCollider>();
            if (col) col.isTrigger = false;

            return prop;
        }

        private static void EnsureNonTriggerCollider(GameObject go, Vector3 fallbackSize)
        {
            var col = go.GetComponent<Collider>();
            if (!col)
            {
                var box = go.AddComponent<BoxCollider>();
                box.isTrigger = false;
                if (box.size == Vector3.zero)
                    box.size = fallbackSize;
            }
            else
            {
                col.isTrigger = false;
            }
        }

        private static float[] BuildProductionArray(
            int[] exportIndices,
            int[] moderateExportIndices,
            int[] rareExportIndices,
            int[] importIndices,
            int[] moderateImportIndices)
        {
            int count = Mathf.Max(Refs.goodCount, CustomGoodsRegistry.TotalGoodCount);
            var prod = new float[count];

            // Gentle baseline consumption across valid goods (matches vanilla the ocean.unity -0.25 pattern)
            for (int i = 1; i < count; i++)
            {
                if (i == MailGoodIndex) continue;
                if (PrefabsDirectory.instance != null && PrefabsDirectory.instance.GetGood(i) == null)
                    continue;
                prod[i] = NeutralProduction;
            }

            // Moderate imports: steady demand (e.g. Copper, Cheese)
            for (int i = 0; i < moderateImportIndices.Length; i++)
            {
                int idx = moderateImportIndices[i];
                if (idx > 0 && idx < count)
                    prod[idx] = ModerateImportProduction;
            }

            // Strong imports: strong negative production -> high local sell price & profitable incoming missions
            for (int i = 0; i < importIndices.Length; i++)
            {
                int idx = importIndices[i];
                if (idx > 0 && idx < count)
                    prod[idx] = ImportProduction;
            }

            // Moderate exports: mid supply / average local buy price (e.g. Pork, Tuna, Seafood, Trout)
            for (int i = 0; i < moderateExportIndices.Length; i++)
            {
                int idx = moderateExportIndices[i];
                if (idx > 0 && idx < count)
                    prod[idx] = ModerateExportProduction;
            }

            // Regular exports: strong positive production -> abundant stock & export discount
            for (int i = 0; i < exportIndices.Length; i++)
            {
                int idx = exportIndices[i];
                if (idx > 0 && idx < count)
                    prod[idx] = RegularExportProduction;
            }

            // Rare exports (Silver / Olive oil / Saffron / Marble / Sculptures): low positive production + soft-capped supply
            for (int i = 0; i < rareExportIndices.Length; i++)
            {
                int idx = rareExportIndices[i];
                if (idx > 0 && idx < count)
                    prod[idx] = RareExportProduction;
            }

            return prod;
        }

        private static int[] BuildBaseDemandArray(int[] importIndices, int[] moderateImportIndices)
        {
            int count = Mathf.Max(Refs.goodCount, CustomGoodsRegistry.TotalGoodCount);
            var demand = new int[count];
            for (int i = 0; i < moderateImportIndices.Length; i++)
            {
                int idx = moderateImportIndices[i];
                if (idx > 0 && idx < count)
                    demand[idx] = 2;
            }
            for (int i = 0; i < importIndices.Length; i++)
            {
                int idx = importIndices[i];
                if (idx > 0 && idx < count)
                    demand[idx] = 3;
            }
            return demand;
        }

        private static GameObject[] BuildProducedGoodPrefabs(int[] exportIndices, int[] moderateExportIndices, int[] rareExportIndices)
        {
            var list = new List<GameObject>();
            if (PrefabsDirectory.instance == null)
                return list.ToArray();

            void AddFrom(int[] indices)
            {
                for (int i = 0; i < indices.Length; i++)
                {
                    ShipItem good = PrefabsDirectory.instance.GetGood(indices[i]);
                    if (good && !list.Contains(good.gameObject))
                        list.Add(good.gameObject);
                }
            }

            AddFrom(exportIndices);
            AddFrom(moderateExportIndices);
            AddFrom(rareExportIndices);
            return list.ToArray();
        }

        /// <summary>
        /// Connects this port to regional vanilla ports and cross-region hub ports (plus any already-spawned Tartessian ports)
        /// so local and world cargo/mail missions work immediately.
        /// </summary>
        private static Port[] BuildInitialDestinationPorts(Port self, PortRegion region)
        {
            var dests = new List<Port>();
            if (Port.ports == null)
                return dests.ToArray();

            for (int i = 0; i < Port.ports.Length; i++)
            {
                Port other = Port.ports[i];
                if (!other || other == self) continue;
                if (!other.GetComponent<IslandMarket>()) continue;

                // Connect all ports in the same region, hub ports of other regions (for ocean contracts),
                // and all sibling Tartessian Isles ports.
                bool sameRegion = other.region == region;
                bool isOtherRegionHub = other.hubPort;
                bool isTartessian = PortRegistryPatches.IsTartessianPortIndex(other.portIndex);

                if (sameRegion || isOtherRegionHub || isTartessian)
                {
                    if (!dests.Contains(other))
                        dests.Add(other);
                }
            }

            return dests.ToArray();
        }

        private static LocalMap ResolveLocalMap(PortRegion region)
        {
            return region switch
            {
                PortRegion.alankh => LocalMap.alankh,
                PortRegion.emerald => LocalMap.emerald,
                PortRegion.medi => LocalMap.medi,
                _ => LocalMap.medi
            };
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
                Mathf.Max(worldSize.x, 0.5f),
                Mathf.Max(worldSize.y, 0.5f),
                Mathf.Max(worldSize.z, 0.5f));
        }

        private void LogReputationGateDetails(PortContext ctx, Port port)
        {
            int currentRep = -1;
            int currentLevel = -1;
            int reqRep = PlayerReputation.GetRequiredRep(VanillaMarketRequiredRepLevel);
            try
            {
                currentRep = PlayerReputation.GetRep(port.region);
                currentLevel = PlayerReputation.GetRepLevel(port.region);
            }
            catch
            {
                // PlayerReputation.Init() may not have executed yet before game start.
            }

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Reputation gate verified -> port.region={port.region} (currency={ctx.Def.Currency}): " +
                $"wholesale market requires PlayerReputation.GetRepLevel({port.region}) >= {VanillaMarketRequiredRepLevel} (rep >= {reqRep}; " +
                $"current rep={(currentRep >= 0 ? currentRep.ToString() : "uninit")}, level={(currentLevel >= 0 ? currentLevel.ToString() : "uninit")}).");
        }

        /// <summary>
        /// Post-initialization helper attached to the port host:
        /// 1. Synchronizes <see cref="IslandMissionOffice"/>'s cached <c>destinationPorts</c> after all islands finish spawning.
        /// 2. Seeds initial <see cref="IslandMarket.knownPrices"/> from destination markets so cargo/mail missions appear immediately.
        /// 3. Enforces a low supply ceiling on <see cref="IslandDefinition.RareExportGoods"/> (Silver, Saffron, Marble, Sculptures).
        /// </summary>
        private sealed class TartessianEconomyPostInit : MonoBehaviour
        {
            private Port port;
            private IslandMarket market;
            private IslandMissionOffice missionOffice;
            private int[] rareGoodIndices;
            private float minInitialSupply;
            private float maxSupplyCap;
            private float clampTimer;

            public void Initialize(
                Port p,
                IslandMarket m,
                IslandMissionOffice office,
                int[] rareIndices,
                float minInitial,
                float maxCap)
            {
                port = p;
                market = m;
                missionOffice = office;
                rareGoodIndices = rareIndices ?? Array.Empty<int>();
                minInitialSupply = minInitial;
                maxSupplyCap = maxCap;
            }

            private IEnumerator Start()
            {
                // Wait 3 end-of-frames so TartessianIslandManager.WireInterIslandDestinations() and IslandMarket.DoPreheat() have run.
                yield return new WaitForEndOfFrame();
                yield return new WaitForEndOfFrame();
                yield return new WaitForEndOfFrame();

                SyncDestinationPortsAndPrices();
                ClampRareSupply(enforceMinimum: true);
                MarketUpdateSelfPriceReportMethod?.Invoke(market, null);
            }

            private void Update()
            {
                if (rareGoodIndices == null || rareGoodIndices.Length == 0 || !market || market.currentSupply == null)
                    return;

                clampTimer -= Time.deltaTime;
                if (clampTimer > 0f) return;
                clampTimer = 2f;

                ClampRareSupply(enforceMinimum: false);
            }

            private void SyncDestinationPortsAndPrices()
            {
                if (!port || !market) return;

                Port[] dests = port.GetDestinationPorts();
                if (missionOffice && MissionOfficeDestPortsField != null && dests != null)
                {
                    MissionOfficeDestPortsField.SetValue(missionOffice, dests);
                }

                if (dests == null || market.knownPrices == null)
                    return;

                for (int i = 0; i < dests.Length; i++)
                {
                    Port dest = dests[i];
                    if (!dest) continue;

                    var destMarket = dest.GetComponent<IslandMarket>();
                    if (!destMarket) continue;

                    int destIdx = dest.portIndex;
                    if (destIdx < 0 || destIdx >= market.knownPrices.Length) continue;

                    if (market.knownPrices[destIdx] != null && market.knownPrices[destIdx].approved)
                        continue;

                    PriceReport report = destMarket.GetSelfPriceReport();
                    if (report != null && report.approved)
                    {
                        market.knownPrices[destIdx] = new PriceReport(report);
                    }
                }
            }

            private void ClampRareSupply(bool enforceMinimum)
            {
                if (!market || market.currentSupply == null || rareGoodIndices == null)
                    return;

                for (int i = 0; i < rareGoodIndices.Length; i++)
                {
                    int idx = rareGoodIndices[i];
                    if (idx <= 0 || idx >= market.currentSupply.Length) continue;

                    if (enforceMinimum && market.currentSupply[idx] < minInitialSupply)
                    {
                        market.currentSupply[idx] = minInitialSupply;
                    }
                    else if (market.currentSupply[idx] > maxSupplyCap)
                    {
                        market.currentSupply[idx] = maxSupplyCap;
                    }
                }
            }
        }
    }
}
