using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Universal Sailwind shipyard builder driven strictly by <c>PORT_MARKERS_SPEC.md</c> markers:
    /// <list type="bullet">
    ///   <item><c>marker_shipyard_zone</c> — water trigger volume (<see cref="Shipyard"/>, sized for 27m <em>Harun al-Rashid</em>)</item>
    ///   <item><c>marker_shipyard_edit_pos</c> — <see cref="Shipyard.editedShipPosition"/> (<c>Y = 0</c>, <c>+Z</c> = ship bow)</item>
    ///   <item><c>marker_shipyard_release_pos</c> — <see cref="Shipyard.shipReleasePosition"/> (<c>Y = 0</c>, <c>+Z</c> = harbor exit)</item>
    ///   <item><c>marker_shipyard_docs</c> — interactive drafting table/scroll (<see cref="ShipyardDocuments"/>)</item>
    ///   <item><c>marker_shipyard_keeper</c> — shipwright master NPC (<see cref="ShipyardDocuments.keeper"/>, active 07:00–18:00)</item>
    /// </list>
    /// Copies sail prefabs and sail color palettes safely from a vanilla donor <see cref="Shipyard"/> (found strictly by type)
    /// with a complete fallback to <see cref="PrefabsDirectory"/> if no vanilla shipyard scene is loaded in memory yet,
    /// and instantiates dedicated <see cref="ShipyardSailInstaller"/>, <see cref="ShipyardPartsInstaller"/>, and
    /// <see cref="ShipyardCameraRotator"/> components so vanilla donor shipyards are never modified or broken.
    /// </summary>
    public sealed class ShipyardBuilder : IPortSystemBuilder
    {
        public string Name => "ShipyardBuilder";
        public int Order => 40;

        private const int DefaultLayer = 0;
        private const int IgnoreRaycastLayer = 2;

        // Generous default trigger volume for the 27-meter Harun al-Rashid xebec (spec: 38 x 14 x 26 m)
        private static readonly Vector3 DefaultShipyardZoneSize = new Vector3(38f, 14f, 26f);

        private static readonly FieldInfo ShipyardBoatsInTriggerField = AccessTools.Field(typeof(Shipyard), "boatsInTrigger");
        private static readonly FieldInfo CameraRotatorBoatPosField = AccessTools.Field(typeof(ShipyardCameraRotator), "boatPos");
        private static readonly FieldInfo ShipyardUISailColorButtonsField = AccessTools.Field(typeof(ShipyardUI), "sailColorButtons");

        public void Build(PortContext ctx)
        {
            if (ctx == null || !ctx.Root || ctx.Def == null)
                return;

            if (!ctx.Def.HasShipyard)
                return;

            GameObject zoneMarker = ctx.FindMarker("marker_shipyard_zone");
            if (!zoneMarker)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Marker 'marker_shipyard_zone' not found — skipping shipyard setup.");
                return;
            }

            ctx.HideMarkerVisuals(zoneMarker);

            // 1. Resolve edit & release transforms (Y = 0 sea level, +Z = bow / exit direction)
            Transform editPos = ResolveAnchorTransform(
                ctx,
                "marker_shipyard_edit_pos",
                fallbackSource: zoneMarker.transform,
                anchorName: "shipyard_edit_pos",
                forceSeaLevelOnFallback: true);

            Transform releasePos = ResolveAnchorTransform(
                ctx,
                "marker_shipyard_release_pos",
                fallbackSource: editPos,
                anchorName: "shipyard_release_pos",
                forceSeaLevelOnFallback: false);

            // 2. Extract trigger bounds for the water admission zone (protecting against accidental 1x1x1 cube primitives)
            ExtractZoneBounds(zoneMarker, DefaultShipyardZoneSize, out Vector3 zoneCenter, out Vector3 zoneSize, out Quaternion zoneRot);

            // 3. Create Shipyard host inactive so all sibling components & serialized fields are wired before Awake()
            var shipyardHost = new GameObject($"shipyard_{ctx.Def.Id}");
            shipyardHost.SetActive(false);
            shipyardHost.layer = IgnoreRaycastLayer;
            shipyardHost.tag = "Untagged";
            shipyardHost.transform.SetParent(ctx.Root.transform, false);
            shipyardHost.transform.position = zoneCenter;
            shipyardHost.transform.rotation = zoneRot;
            shipyardHost.transform.localScale = Vector3.one;

            var rb = shipyardHost.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;

            var trigger = shipyardHost.AddComponent<BoxCollider>();
            trigger.isTrigger = true;
            trigger.center = Vector3.zero;
            trigger.size = zoneSize;

            // Dedicated installers + camera rotator on the same GameObject (NEVER reuse donor references!)
            var sailInstaller = shipyardHost.AddComponent<ShipyardSailInstaller>();
            var partsInstaller = shipyardHost.AddComponent<ShipyardPartsInstaller>();
            var cameraRotator = shipyardHost.AddComponent<ShipyardCameraRotator>();
            cameraRotator.enabled = false;
            CameraRotatorBoatPosField?.SetValue(cameraRotator, editPos);

            var shipyard = shipyardHost.AddComponent<Shipyard>();
            shipyard.region = (int)ctx.Def.Region;
            shipyard.editedShipPosition = editPos;
            shipyard.shipReleasePosition = releasePos;
            shipyard.sailInstaller = sailInstaller;
            shipyard.partsInstaller = partsInstaller;

            // Critical: vanilla Shipyard.boatsInTrigger is a serialized private list NOT allocated in Awake()!
            ShipyardBoatsInTriggerField?.SetValue(shipyard, new List<GameObject>());

            // Copy sail prefabs & color indices from a vanilla donor Shipyard (by type), or fall back to PrefabsDirectory
            string catalogSource = PopulateSailCatalog(shipyard, ctx.Def.Region);

            shipyardHost.SetActive(true);

            // Ensure installer links remain firmly bound to this shipyard's own components
            shipyard.sailInstaller = sailInstaller;
            shipyard.partsInstaller = partsInstaller;

            // 4. Configure shipwright keeper (07:00–18:00) and interactive ShipyardDocuments table/scroll
            GameObject keeperGo = SetupShipyardKeeper(ctx, shipyardHost.transform);
            bool docsAttached = SetupShipyardDocuments(ctx, shipyard, keeperGo);

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Shipyard ready | region={ctx.Def.Region} ({shipyard.region}), " +
                $"zone={zoneSize.x:F1}x{zoneSize.y:F1}x{zoneSize.z:F1}m, " +
                $"sails={shipyard.sailPrefabs?.Length ?? 0}, colors={shipyard.availableSailColors?.Length ?? 0} ({catalogSource}), " +
                $"docs={(docsAttached ? "attached" : "missing")}.");
        }

        private Transform ResolveAnchorTransform(
            PortContext ctx,
            string markerName,
            Transform fallbackSource,
            string anchorName,
            bool forceSeaLevelOnFallback)
        {
            GameObject marker = ctx.FindMarker(markerName);
            if (marker)
            {
                ctx.HideMarkerVisuals(marker);

                var anchor = new GameObject(anchorName);
                anchor.transform.SetParent(ctx.Root.transform, false);
                anchor.transform.position = marker.transform.position;
                anchor.transform.rotation = marker.transform.rotation;
                anchor.transform.localScale = Vector3.one;
                return anchor.transform;
            }

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Marker '{markerName}' not found — using fallback anchor from '{fallbackSource.name}'.");

            var fallback = new GameObject(anchorName);
            fallback.transform.SetParent(ctx.Root.transform, false);
            fallback.transform.position = fallbackSource.position;
            fallback.transform.rotation = fallbackSource.rotation;
            fallback.transform.localScale = Vector3.one;

            if (forceSeaLevelOnFallback)
            {
                Vector3 lp = fallback.transform.localPosition;
                fallback.transform.localPosition = new Vector3(lp.x, 0f, lp.z);
            }

            return fallback.transform;
        }

        /// <summary>
        /// Populates <see cref="Shipyard.sailPrefabs"/> and <see cref="Shipyard.availableSailColors"/> by cloning arrays
        /// from a loaded vanilla donor <see cref="Shipyard"/> (searched strictly by type, preferring matching region),
        /// falling back cleanly to <see cref="PrefabsDirectory.instance"/> if no vanilla shipyard is loaded yet.
        /// </summary>
        private static string PopulateSailCatalog(Shipyard target, PortRegion region)
        {
            int targetRegion = (int)region;
            Shipyard donor = FindDonorShipyard(target, targetRegion);

            int maxColorButtons = ResolveMaxSailColorButtons();
            int totalDirectoryColors = PrefabsDirectory.instance != null && PrefabsDirectory.instance.sailColors != null
                ? PrefabsDirectory.instance.sailColors.Length
                : 0;

            if (donor != null)
            {
                target.sailPrefabs = SanitizeSailPrefabs(donor.sailPrefabs);
                target.availableSailColors = SanitizeSailColors(donor.availableSailColors, totalDirectoryColors, maxColorButtons);

                if (target.sailPrefabs.Length > 0 && target.availableSailColors.Length > 0)
                {
                    return donor.region == targetRegion
                        ? $"donor Shipyard (region {donor.region} match)"
                        : $"donor Shipyard (region {donor.region} fallback)";
                }
            }

            // Self-sufficient fallback from PrefabsDirectory (works even if no vanilla shipyard scene is loaded!)
            if (PrefabsDirectory.instance != null)
            {
                if (target.sailPrefabs == null || target.sailPrefabs.Length == 0)
                    target.sailPrefabs = BuildSailsFromPrefabsDirectory();

                if (target.availableSailColors == null || target.availableSailColors.Length == 0)
                    target.availableSailColors = BuildColorsFromPrefabsDirectory(totalDirectoryColors, maxColorButtons);
            }
            else
            {
                if (target.sailPrefabs == null) target.sailPrefabs = Array.Empty<GameObject>();
                if (target.availableSailColors == null) target.availableSailColors = new[] { 0 };
            }

            return "PrefabsDirectory fallback";
        }

        private static Shipyard FindDonorShipyard(Shipyard exclude, int preferredRegion)
        {
            Shipyard bestAny = null;

            // Pass 1: active scene shipyards via FindObjectsOfType<Shipyard>()
            Shipyard[] active = UnityEngine.Object.FindObjectsOfType<Shipyard>();
            if (ScanDonorCandidates(active, exclude, preferredRegion, ref bestAny, out Shipyard exactMatch))
                return exactMatch;

            // Pass 2: inactive/loaded resources via Resources.FindObjectsOfTypeAll<Shipyard>()
            Shipyard[] all = Resources.FindObjectsOfTypeAll<Shipyard>();
            if (ScanDonorCandidates(all, exclude, preferredRegion, ref bestAny, out exactMatch))
                return exactMatch;

            return bestAny;
        }

        private static bool ScanDonorCandidates(
            Shipyard[] candidates,
            Shipyard exclude,
            int preferredRegion,
            ref Shipyard bestAny,
            out Shipyard exactMatch)
        {
            exactMatch = null;
            if (candidates == null) return false;

            for (int i = 0; i < candidates.Length; i++)
            {
                Shipyard s = candidates[i];
                if (!s || s == exclude) continue;
                if (s.sailPrefabs == null || s.sailPrefabs.Length == 0) continue;
                if (s.availableSailColors == null || s.availableSailColors.Length == 0) continue;

                if (s.region == preferredRegion)
                {
                    exactMatch = s;
                    return true;
                }

                if (bestAny == null)
                    bestAny = s;
            }

            return false;
        }

        private static GameObject[] SanitizeSailPrefabs(GameObject[] source)
        {
            if (source == null || source.Length == 0)
                return Array.Empty<GameObject>();

            var valid = new List<GameObject>(source.Length);
            for (int i = 0; i < source.Length; i++)
            {
                GameObject go = source[i];
                if (!go) continue;
                Sail sail = go.GetComponent<Sail>();
                if (sail && !sail.obsolete && !valid.Contains(go))
                    valid.Add(go);
            }
            return valid.ToArray();
        }

        private static GameObject[] BuildSailsFromPrefabsDirectory()
        {
            if (PrefabsDirectory.instance == null || PrefabsDirectory.instance.sails == null)
                return Array.Empty<GameObject>();

            var valid = new List<GameObject>();
            GameObject[] dirSails = PrefabsDirectory.instance.sails;
            for (int i = 0; i < dirSails.Length; i++)
            {
                GameObject go = dirSails[i];
                if (!go) continue;
                Sail sail = go.GetComponent<Sail>();
                if (sail && !sail.obsolete && !valid.Contains(go))
                    valid.Add(go);
            }
            return valid.ToArray();
        }

        private static int[] SanitizeSailColors(int[] source, int totalDirectoryColors, int maxColorButtons)
        {
            int limit = totalDirectoryColors > 0 ? Mathf.Min(totalDirectoryColors, maxColorButtons) : maxColorButtons;
            if (limit <= 0)
                return new[] { 0 };

            var valid = new List<int>(limit);
            if (source != null)
            {
                for (int i = 0; i < source.Length && valid.Count < limit; i++)
                {
                    int idx = source[i];
                    if (idx >= 0 && (totalDirectoryColors <= 0 || idx < totalDirectoryColors) && !valid.Contains(idx))
                        valid.Add(idx);
                }
            }

            if (valid.Count == 0)
                valid.Add(0);

            return valid.ToArray();
        }

        private static int[] BuildColorsFromPrefabsDirectory(int totalDirectoryColors, int maxColorButtons)
        {
            int count = totalDirectoryColors > 0 ? Mathf.Min(totalDirectoryColors, maxColorButtons) : 1;
            if (count <= 0) return new[] { 0 };

            var colors = new int[count];
            for (int i = 0; i < count; i++)
                colors[i] = i;
            return colors;
        }

        private static int ResolveMaxSailColorButtons()
        {
            if (ShipyardUI.instance != null && ShipyardUISailColorButtonsField != null)
            {
                if (ShipyardUISailColorButtonsField.GetValue(ShipyardUI.instance) is ShipyardButton[] buttons && buttons.Length > 0)
                    return buttons.Length;
            }
            return 8;
        }

        private GameObject SetupShipyardKeeper(PortContext ctx, Transform fallbackParent)
        {
            GameObject keeperMarker = ctx.FindMarker("marker_shipyard_keeper");
            if (!keeperMarker)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Marker 'marker_shipyard_keeper' not found — attaching invisible fallback keeper.");
                var fallback = new GameObject("shipyard_keeper_fallback");
                fallback.transform.SetParent(fallbackParent, false);
                return fallback;
            }

            ctx.HideMarkerVisuals(keeperMarker);

            // If the prefab already includes an authored 3D shipwright NPC inside marker_shipyard_keeper,
            // wrap/toggle that hierarchy cleanly so ShipyardDocuments.Update() shows/hides it between 07:00 and 18:00.
            bool hasAuthoredVisual = false;
            foreach (Renderer r in keeperMarker.GetComponentsInChildren<Renderer>(true))
            {
                if (r && r.gameObject != keeperMarker)
                {
                    hasAuthoredVisual = true;
                    break;
                }
            }

            if (hasAuthoredVisual)
            {
                var visualContainer = new GameObject("shipyard_keeper");
                visualContainer.transform.SetParent(keeperMarker.transform, false);
                visualContainer.transform.localPosition = Vector3.zero;
                visualContainer.transform.localRotation = Quaternion.identity;
                visualContainer.transform.localScale = Vector3.one;

                var directChildren = new List<Transform>();
                for (int i = 0; i < keeperMarker.transform.childCount; i++)
                {
                    Transform child = keeperMarker.transform.GetChild(i);
                    if (child && child != visualContainer.transform)
                        directChildren.Add(child);
                }

                for (int i = 0; i < directChildren.Count; i++)
                    directChildren[i].SetParent(visualContainer.transform, worldPositionStays: true);

                AtmosphereAndNpcBuilder.AttachAnimationsToMarkerIfAuthored(visualContainer, seedIndex: 303);
                return visualContainer;
            }

            // Otherwise create a clean keeper root and try to clone ONLY the visual mesh hierarchy from a donor ShipyardDocuments.keeper
            var keeperGo = new GameObject("shipyard_keeper");
            keeperGo.transform.SetParent(keeperMarker.transform, false);
            keeperGo.transform.localPosition = Vector3.zero;
            keeperGo.transform.localRotation = Quaternion.identity;
            keeperGo.transform.localScale = Vector3.one;

            TryCloneDonorKeeperVisual(keeperGo);
            return keeperGo;
        }

        private static void TryCloneDonorKeeperVisual(GameObject targetKeeper)
        {
            GameObject donorKeeper = null;

            foreach (ShipyardDocuments docs in UnityEngine.Object.FindObjectsOfType<ShipyardDocuments>())
            {
                if (docs && docs.keeper && docs.keeper != targetKeeper && docs.keeper.GetComponentInChildren<Renderer>(true) != null)
                {
                    donorKeeper = docs.keeper;
                    break;
                }
            }

            if (!donorKeeper)
                return;

            try
            {
                GameObject clone = UnityEngine.Object.Instantiate(donorKeeper, targetKeeper.transform, false);
                clone.name = "shipyard_keeper_visual";
                clone.transform.localPosition = Vector3.zero;
                clone.transform.localRotation = Quaternion.identity;
                clone.transform.localScale = Vector3.one;
                clone.SetActive(true);

                // Strip any interactive/scene-bound scripts and colliders so the cloned visual never interferes with gameplay
                foreach (MonoBehaviour mb in clone.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (!mb) continue;
                    if (mb is NPCAnimations) continue; // Keep safe procedural breathing/head-look if intact
                    UnityEngine.Object.Destroy(mb);
                }

                foreach (Collider col in clone.GetComponentsInChildren<Collider>(true))
                {
                    if (col) UnityEngine.Object.Destroy(col);
                }
            }
            catch
            {
                // Non-fatal: keep empty keeper object so working hours 07:00-18:00 still function cleanly
            }
        }

        private bool SetupShipyardDocuments(PortContext ctx, Shipyard shipyard, GameObject keeperGo)
        {
            GameObject docsMarker = ctx.FindMarker("marker_shipyard_docs");
            if (!docsMarker)
            {
                ctx.Log?.LogInfo($"[{Name}] [{ctx.Def.DisplayName}] Marker 'marker_shipyard_docs' not found — skipping ShipyardDocuments desk.");
                return false;
            }

            ctx.HideMarkerVisuals(docsMarker);

            // IMPORTANT: docs target must NEVER be a child of keeperGo, otherwise disabling keeper at 18:00
            // would stop ShipyardDocuments.Update() and prevent keeper from ever reappearing at 07:00!
            GameObject target = ResolveOrCreateInteractiveDocsTarget(docsMarker);
            bool wasActive = target.activeSelf;
            target.SetActive(false);
            target.layer = DefaultLayer;

            var docs = target.GetComponent<ShipyardDocuments>();
            if (!docs) docs = target.AddComponent<ShipyardDocuments>();

            docs.shipyard = shipyard;
            docs.keeper = keeperGo;
            docs.lookText = "(no boat in the shipyard area)";

            target.SetActive(wasActive || true);
            return true;
        }

        private static GameObject ResolveOrCreateInteractiveDocsTarget(GameObject marker)
        {
            Vector3 propScale = new Vector3(0.55f, 0.06f, 0.42f);

            // Reuse an existing visible authored child mesh (e.g. drafting parchment or blueprints table top) if present
            foreach (Renderer r in marker.GetComponentsInChildren<Renderer>(true))
            {
                if (!r || r.gameObject == marker) continue;
                GameObject childGo = r.gameObject;
                var col = childGo.GetComponent<Collider>();
                if (!col)
                {
                    var box = childGo.AddComponent<BoxCollider>();
                    box.isTrigger = false;
                    if (box.size == Vector3.zero)
                        box.size = propScale;
                }
                else
                {
                    col.isTrigger = false;
                }
                return childGo;
            }

            // Otherwise create a neat parchment drafting ledger on Layer 0 with Renderer + non-trigger BoxCollider
            GameObject prop = GameObject.CreatePrimitive(PrimitiveType.Cube);
            prop.name = "shipyard_documents_prop";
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
                    mr.sharedMaterial = new Material(shader) { color = new Color(0.84f, 0.77f, 0.60f) };
            }

            var boxCol = prop.GetComponent<BoxCollider>();
            if (boxCol) boxCol.isTrigger = false;

            return prop;
        }

        private static void ExtractZoneBounds(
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

            // Guard against an unscaled default 1x1x1 Cube primitive left on marker_shipyard_zone:
            // ensure enough clearance for the 27-meter Harun al-Rashid.
            if (worldSize.x < 4f && worldSize.y < 4f && worldSize.z < 4f)
            {
                worldSize = defaultSize;
            }
            else
            {
                worldSize = new Vector3(
                    Mathf.Max(worldSize.x, 6f),
                    Mathf.Max(worldSize.y, 6f),
                    Mathf.Max(worldSize.z, 6f));
            }
        }
    }
}
