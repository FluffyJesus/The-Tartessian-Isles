using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Universal Sailwind player house builder driven strictly by <c>PORT_MARKERS_SPEC.md</c> markers:
    /// <list type="bullet">
    ///   <item><c>marker_house_door</c> — hinge pivot with <see cref="GPButtonHouseDoor"/>, synced <c>walkCol</c>,
    ///         <see cref="InteriorEffectsTrigger"/> links, and vanilla-safe <see cref="SaveableObject"/> (<c>extraSetting</c>)</item>
    ///   <item><c>marker_house_trigger</c> — interior volume (<see cref="HouseTrigger"/> + <see cref="InteriorEffectsTrigger"/>,
    ///         <c>Tag = "House"</c>)</item>
    ///   <item><c>marker_house_embarker</c> — threshold/embark trigger (<c>Tag = "House"</c>, binds vanilla
    ///         <see cref="PlayerHouseEmbarker"/> on the player to <see cref="GameState.currentHouse"/>)</item>
    /// </list>
    /// Ownership state (<see cref="SaveableObject.extraSetting"/>) is persisted via <see cref="TartessianHouseSaveStore"/>
    /// into an isolated sidecar file next to Sailwind's save files, never touching <see cref="SaveLoadManager"/>'s
    /// fixed 255-slot <c>currentObjects[]</c> array.
    /// </summary>
    public sealed class PlayerHouseBuilder : IPortSystemBuilder
    {
        public string Name => "PlayerHouseBuilder";
        public int Order => 50;

        private const int DefaultLayer = 0;
        private const int IgnoreRaycastLayer = 2;

        // Default interior trigger size from PORT_MARKERS_SPEC.md (6 x 3.5 x 6 m)
        private static readonly Vector3 DefaultHouseVolumeSize = new Vector3(6f, 3.5f, 6f);

        // Default wooden door panel dimensions when marker_house_door has no child 3D mesh (hinge at local X = 0)
        private static readonly Vector3 DefaultDoorSize = new Vector3(0.95f, 2.05f, 0.10f);
        private static readonly Vector3 DefaultDoorCenter = new Vector3(0.475f, 1.025f, 0f);

        private const float DefaultDoorRotationAngle = 90f;
        private const float DefaultDoorRotationTime = 0.5f;

        public void Build(PortContext ctx)
        {
            if (ctx == null || !ctx.Root || ctx.Def == null)
                return;

            GameObject doorMarker = ctx.FindMarker("marker_house_door");
            GameObject triggerMarker = ctx.FindMarker("marker_house_trigger");
            GameObject embarkerMarker = ctx.FindMarker("marker_house_embarker");

            if (!doorMarker && !triggerMarker && !embarkerMarker)
            {
                ctx.Log?.LogInfo(
                    $"[{Name}] [{ctx.Def.DisplayName}] No 'marker_house_*' markers found — skipping player house setup.");
                return;
            }

            string houseId = ctx.Def.Id;
            var interiorAudios = new List<InteriorEffectsTrigger>();

            // 1. Build interior trigger (HouseTrigger + InteriorEffectsTrigger + non-registered SaveableObject for ShipItem.EnterHouse)
            InteriorEffectsTrigger mainInteriorAudio = null;
            if (triggerMarker)
            {
                mainInteriorAudio = BuildHouseVolume(
                    ctx,
                    triggerMarker,
                    houseId,
                    volumeName: $"house_trigger_{houseId}",
                    attachInteriorAudio: true);

                if (mainInteriorAudio)
                    interiorAudios.Add(mainInteriorAudio);
            }
            else
            {
                ctx.Log?.LogInfo(
                    $"[{Name}] [{ctx.Def.DisplayName}] Marker 'marker_house_trigger' not found — interior acoustics/volume skipped.");
            }

            // 2. Build embarker trigger (Tag = "House" so vanilla PlayerHouseEmbarker sets GameState.currentHouse cleanly)
            bool embarkerBuilt = false;
            if (embarkerMarker)
            {
                BuildHouseVolume(
                    ctx,
                    embarkerMarker,
                    houseId,
                    volumeName: $"house_embarker_{houseId}",
                    attachInteriorAudio: false);
                embarkerBuilt = true;
            }
            else
            {
                ctx.Log?.LogInfo(
                    $"[{Name}] [{ctx.Def.DisplayName}] Marker 'marker_house_embarker' not found — relying on 'marker_house_trigger' for PlayerHouseEmbarker.");
            }

            // 3. Build interactive house door on marker_house_door (hinge pivot)
            GPButtonHouseDoor houseDoor = null;
            TartessianHouseController controller = null;
            if (doorMarker)
            {
                houseDoor = BuildHouseDoor(ctx, doorMarker, houseId, interiorAudios.ToArray(), out controller);
            }
            else
            {
                ctx.Log?.LogInfo(
                    $"[{Name}] [{ctx.Def.DisplayName}] Marker 'marker_house_door' not found — skipping GPButtonHouseDoor.");
            }

            // 4. Cross-wire InteriorEffectsTrigger -> GPButtonHouseDoor so opening/closing the door updates indoor audio snapshot
            if (houseDoor)
            {
                for (int i = 0; i < interiorAudios.Count; i++)
                {
                    InteriorEffectsTrigger audio = interiorAudios[i];
                    if (!audio) continue;
                    audio.houseDoor = houseDoor;
                    audio.houseDoors = new[] { houseDoor };
                }
            }

            // 5. Register with isolated sidecar save store (applies loaded state immediately if SaveLoadManager already loaded)
            if (controller)
            {
                TartessianHouseSaveStore.RegisterHouse(houseId, controller);
            }

            ctx.Log?.LogInfo(
                $"[{Name}] [{ctx.Def.DisplayName}] Player house configured (id='{houseId}', door={(houseDoor ? "ready" : "missing")}, " +
                $"interiorTrigger={(mainInteriorAudio ? "ready" : "missing")}, embarker={(embarkerBuilt ? "ready" : "via trigger")}, " +
                $"owned={(controller && controller.IsOwned)}).");
        }

        private InteriorEffectsTrigger BuildHouseVolume(
            PortContext ctx,
            GameObject marker,
            string houseId,
            string volumeName,
            bool attachInteriorAudio)
        {
            ctx.HideMarkerVisuals(marker);

            ExtractTriggerBounds(marker, DefaultHouseVolumeSize, out Vector3 worldCenter, out Vector3 worldSize, out Quaternion worldRot);

            // Create inactive so TartessianCustomHouseSaveable is attached before SaveableObject.Awake() would run.
            var volumeObj = new GameObject(volumeName);
            volumeObj.SetActive(false);
            volumeObj.layer = IgnoreRaycastLayer;
            volumeObj.tag = "House";
            volumeObj.transform.SetParent(ctx.Root.transform, false);
            volumeObj.transform.position = worldCenter;
            volumeObj.transform.rotation = worldRot;
            volumeObj.transform.localScale = Vector3.one;

            var col = volumeObj.AddComponent<BoxCollider>();
            col.isTrigger = true;
            col.center = Vector3.zero;
            col.size = worldSize;

            volumeObj.AddComponent<HouseTrigger>();

            // Assign deterministic community-registry-safe sceneIndex (286..288, immediately after HarunShip 280..285
            // and well before Swan 300) + BoatLocalItems + BoatHorizon (matching vanilla house trigger (203)) so items
            // placed inside the house get parentObject = 286..288 (> 0), cache cleanly when sailing away, and never
            // throw NullReferenceException in BoatLocalItems.Update()!
            int houseSceneIndex = ResolveHouseSceneIndex(houseId);
            var saveable = volumeObj.AddComponent<SaveableObject>();
            saveable.sceneIndex = houseSceneIndex;
            saveable.dontLoadPosition = true;
            saveable.extraSetting = false;

            if (attachInteriorAudio)
            {
                var localItems = volumeObj.AddComponent<BoatLocalItems>();
                localItems.houseParentIsland = -1;
                saveable.localItems = localItems;

                var horizon = volumeObj.AddComponent<BoatHorizon>();
                horizon.sails = Array.Empty<HingeJoint>();
                horizon.fullyEmergedDistance = 1000f;
                horizon.fullySunkDistance = 300f;
                horizon.closeToPlayer = true;
                localItems.RegisterHorizon(horizon);

                if (SaveLoadManager.instance != null && houseSceneIndex > 0)
                {
                    EnsureSaveLoadObjectsCapacity(houseSceneIndex + 1);
                    SaveLoadManager.instance.AddObject(saveable);
                }
            }

            InteriorEffectsTrigger interiorAudio = null;
            if (attachInteriorAudio)
            {
                interiorAudio = volumeObj.AddComponent<InteriorEffectsTrigger>();
                interiorAudio.doors = Array.Empty<GPButtonTrapdoor>();
                interiorAudio.houseDoors = Array.Empty<GPButtonHouseDoor>();
                interiorAudio.houseDoor = null;
            }

            volumeObj.SetActive(true);
            return interiorAudio;
        }

        private GPButtonHouseDoor BuildHouseDoor(
            PortContext ctx,
            GameObject doorMarker,
            string houseId,
            InteriorEffectsTrigger[] interiorAudios,
            out TartessianHouseController controller)
        {
            ctx.HideMarkerVisuals(doorMarker);

            // Detect authored child door leaf mesh so GPButtonHouseDoor attaches directly to the visible
            // MeshRenderer/MeshFilter (required by Sailwind's GoPointerButton Outline hover highlight!).
            GameObject doorTarget = doorMarker;
            Vector3 rotAxis = Vector3.up;
            Vector3 localCenter;
            Vector3 localSize;

            MeshFilter singleLeaf = FindSingleHingeDoorLeaf(doorMarker);
            if (singleLeaf != null && singleLeaf.sharedMesh != null)
            {
                doorTarget = singleLeaf.gameObject;
                // Convert doorMarker's upright Y axis into doorTarget's local space (e.g. (0,0,1) for Z-up ita_building_moving_door)
                rotAxis = doorTarget.transform.InverseTransformDirection(doorMarker.transform.up).normalized;
                Bounds mb = singleLeaf.sharedMesh.bounds;
                localCenter = mb.center;
                localSize = new Vector3(
                    Mathf.Max(mb.size.x, 0.12f),
                    Mathf.Max(mb.size.y, 0.12f),
                    Mathf.Max(mb.size.z, 0.12f));

                // Remove any existing MeshCollider on the door leaf so our clean BoxCollider handles GoPointer raycasts
                foreach (Collider c in doorMarker.GetComponentsInChildren<Collider>(true))
                {
                    if (c && !(c is BoxCollider && c.gameObject == doorTarget))
                        c.enabled = false;
                }
            }
            else if (HasChildRenderer(doorMarker))
            {
                ComputeChildMeshLocalBounds(doorMarker, out localCenter, out localSize);

                foreach (Collider childCol in doorMarker.GetComponentsInChildren<Collider>(true))
                {
                    if (childCol && childCol.gameObject != doorMarker)
                        childCol.enabled = false;
                }
            }
            else
            {
                // Normalize marker gizmo scale before attaching the default-sized wooden door leaf
                doorMarker.transform.localScale = Vector3.one;
                CreateFallbackDoorLeaf(doorMarker.transform);
                localCenter = DefaultDoorCenter;
                localSize = DefaultDoorSize;
            }

            // Build synced walkCol sibling at the exact same hinge pose on Layer 2 (Ignore Raycast):
            // blocks player CharacterController cleanly without intercepting GoPointer raycasts, and rotates via GPButtonHouseDoor.
            Transform walkColTransform = CreateWalkColliderSibling(doorTarget, localCenter, localSize);

            // Deactivate doorTarget briefly so GPButtonHouseDoor.Awake() reads rotationAxis & rotationAngle cleanly
            // AND SaveableObject.Awake() sees TartessianCustomHouseSaveable before running.
            doorTarget.SetActive(false);
            doorTarget.layer = DefaultLayer;

            // Ensure a Renderer exists directly on doorTarget (required by [RequireComponent(typeof(Renderer))] on GoPointerButton / Outline)
            EnsureDoorPivotRenderer(doorTarget);

            // Configure solid BoxCollider on doorTarget matching the door leaf
            var doorBox = doorTarget.GetComponent<BoxCollider>();
            if (!doorBox) doorBox = doorTarget.AddComponent<BoxCollider>();
            doorBox.enabled = true;
            doorBox.isTrigger = false;
            doorBox.center = localCenter;
            doorBox.size = localSize;

            // Attach non-registered SaveableObject holding the house ownership flag (extraSetting)
            var houseSaveMarker = doorTarget.GetComponent<TartessianCustomHouseSaveable>();
            if (!houseSaveMarker) houseSaveMarker = doorTarget.AddComponent<TartessianCustomHouseSaveable>();
            houseSaveMarker.HouseId = houseId;

            var saveable = doorTarget.GetComponent<SaveableObject>();
            if (!saveable) saveable = doorTarget.AddComponent<SaveableObject>();
            saveable.sceneIndex = -1;
            saveable.dontLoadPosition = true;
            saveable.extraSetting = false;

            // Attach and configure GPButtonHouseDoor BEFORE activation so Awake() calculates openRot cleanly
            var door = doorTarget.GetComponent<GPButtonHouseDoor>();
            if (!door) door = doorTarget.AddComponent<GPButtonHouseDoor>();

            door.saveable = saveable;
            door.walkCol = walkColTransform;
            door.interiorAudios = interiorAudios ?? Array.Empty<InteriorEffectsTrigger>();
            door.rotationAxis = rotAxis;
            door.rotationAngle = DefaultDoorRotationAngle;
            door.rotationTime = DefaultDoorRotationTime;
            door.lookText = "";

            // Attach TartessianHouseController for purchase flow + dynamic lookText
            controller = doorTarget.GetComponent<TartessianHouseController>();
            if (!controller) controller = doorTarget.AddComponent<TartessianHouseController>();

            controller.HouseId = houseId;
            controller.IslandDisplayName = ctx.Def.DisplayName;
            controller.Region = ctx.Def.Region;
            controller.BasePriceGold = ResolveHouseBasePrice(ctx.Def);
            controller.Saveable = saveable;
            controller.Door = door;

            // 4. Floating vanilla parchment buy scroll right in front of the unowned house door
            controller.BuyScrollUI = BuildHouseBuyScrollUI(doorMarker, controller);

            doorTarget.SetActive(true);
            controller.RefreshLookText(force: true);
            return door;
        }

        private static GameObject BuildHouseBuyScrollUI(GameObject doorMarker, TartessianHouseController controller)
        {
            Font uiFont = TavernBuilder.ResolveVanillaFont();
            int price = controller.GetRegionalPrice();
            string currencyName = PlayerGold.GetCurrencyName(controller.GetCurrencyIndex());

            // Attached to doorMarker (fixed hinge parent, never rotates when door swings)
            // In doorMarker local space: X = -0.64 is center of the 1.27m door leaf, Y = +0.05 is eye height (~1.65m),
            // Z = -0.32 is 32cm outside the door facing the approaching player (-Z is TextMesh front).
            var scrollRoot = new GameObject("house_buy_ui");
            scrollRoot.transform.SetParent(doorMarker.transform, false);
            scrollRoot.transform.localPosition = new Vector3(-0.64f, 0.05f, -0.32f);
            scrollRoot.transform.localRotation = Quaternion.identity;
            scrollRoot.transform.localScale = Vector3.one;

            TavernBuilder.CreateParchmentScrollPlate(scrollRoot.transform, "panel_bg", new Vector3(0f, 0.02f, 0.03f), width: 0.84f, height: 0.56f);

            TavernBuilder.CreateWorldText(
                scrollRoot.transform,
                "header_text",
                $"Buy {controller.IslandDisplayName}\nhouse for",
                new Vector3(0f, 0.16f, -0.008f),
                uiFont,
                fontSize: 42,
                characterSize: 0.0110f,
                TavernBuilder.InkColor);

            TavernBuilder.CreateWorldText(
                scrollRoot.transform,
                "price_text",
                $"{price} {currencyName}?",
                new Vector3(0f, 0.01f, -0.008f),
                uiFont,
                fontSize: 46,
                characterSize: 0.0120f,
                TavernBuilder.InkColor);

            GameObject buyBtnObj = TavernBuilder.CreateInteractiveButtonPlate(
                scrollRoot.transform,
                "buy_house_button",
                new Vector3(0f, -0.15f, -0.012f),
                new Vector3(0.46f, 0.13f, 0.025f),
                TavernBuilder.ButtonColor,
                uiFont,
                "Buy house");

            var buyBtn = buyBtnObj.AddComponent<TartessianHouseBuyButton>();
            buyBtn.Controller = controller;
            buyBtn.lookText = "";

            scrollRoot.SetActive(false);
            return scrollRoot;
        }

        private static MeshFilter FindSingleHingeDoorLeaf(GameObject doorMarker)
        {
            if (!doorMarker) return null;
            MeshFilter found = null;
            foreach (MeshFilter mf in doorMarker.GetComponentsInChildren<MeshFilter>(true))
            {
                if (!mf || mf.gameObject == doorMarker || !mf.sharedMesh)
                    continue;
                if (!mf.GetComponent<MeshRenderer>())
                    continue;
                if (found != null)
                    return null; // Multiple meshes — keep parent pivot
                found = mf;
            }
            if (found != null && found.transform.localPosition.sqrMagnitude <= 0.09f)
                return found;
            return null;
        }

        private static int ResolveHouseBasePrice(IslandDefinition def)
        {
            // Priced directly in Gold (4th currency, index 3), matching vanilla Sailwind houses
            return def != null && def.IsHubPort ? 350 : 250;
        }

        private static int ResolveHouseSceneIndex(string houseId)
        {
            // Community registry slots right after HarunShip (280..285), before Swan (300)
            if (string.IsNullOrEmpty(houseId)) return 286;
            string l = houseId.ToLowerInvariant();
            if (l.Contains("monteblanco")) return 286;
            if (l.Contains("marsa") || l.Contains("qamar")) return 287;
            if (l.Contains("ormos") || l.Contains("petras")) return 288;
            return 289;
        }

        private static readonly FieldInfo CurrentObjectsField = AccessTools.Field(typeof(SaveLoadManager), "currentObjects");

        private static void EnsureSaveLoadObjectsCapacity(int minLength)
        {
            if (SaveLoadManager.instance == null || CurrentObjectsField == null)
                return;

            var arr = CurrentObjectsField.GetValue(SaveLoadManager.instance) as SaveableObject[];
            if (arr != null && arr.Length >= minLength)
                return;

            int newSize = Math.Max(minLength, 320);
            var resized = new SaveableObject[newSize];
            if (arr != null)
                Array.Copy(arr, resized, arr.Length);
            CurrentObjectsField.SetValue(SaveLoadManager.instance, resized);
        }

        private static Transform CreateWalkColliderSibling(GameObject doorMarker, Vector3 localCenter, Vector3 localSize)
        {
            var walkObj = new GameObject($"{doorMarker.name}_walkcol");
            walkObj.layer = IgnoreRaycastLayer;
            walkObj.transform.SetParent(doorMarker.transform.parent, false);
            walkObj.transform.localPosition = doorMarker.transform.localPosition;
            walkObj.transform.localRotation = doorMarker.transform.localRotation;
            walkObj.transform.localScale = doorMarker.transform.localScale;

            var box = walkObj.AddComponent<BoxCollider>();
            box.isTrigger = false;
            box.center = localCenter;
            box.size = localSize;

            return walkObj.transform;
        }

        private static void EnsureDoorPivotRenderer(GameObject doorMarker)
        {
            if (doorMarker.GetComponent<Renderer>())
                return;

            doorMarker.AddComponent<MeshFilter>();
            var mr = doorMarker.AddComponent<MeshRenderer>();
            mr.enabled = false;
        }

        private static bool HasChildRenderer(GameObject root)
        {
            foreach (Renderer r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r && r.gameObject != root)
                    return true;
            }
            return false;
        }

        private static void ComputeChildMeshLocalBounds(GameObject doorMarker, out Vector3 localCenter, out Vector3 localSize)
        {
            bool initialized = false;
            Bounds combined = default;
            Matrix4x4 worldToLocal = doorMarker.transform.worldToLocalMatrix;

            foreach (MeshFilter mf in doorMarker.GetComponentsInChildren<MeshFilter>(true))
            {
                if (!mf || mf.gameObject == doorMarker || !mf.sharedMesh)
                    continue;

                Bounds meshBounds = mf.sharedMesh.bounds;
                Matrix4x4 toDoorLocal = worldToLocal * mf.transform.localToWorldMatrix;

                Vector3 min = meshBounds.min;
                Vector3 max = meshBounds.max;

                for (int ix = 0; ix < 2; ix++)
                {
                    for (int iy = 0; iy < 2; iy++)
                    {
                        for (int iz = 0; iz < 2; iz++)
                        {
                            Vector3 corner = new Vector3(
                                ix == 0 ? min.x : max.x,
                                iy == 0 ? min.y : max.y,
                                iz == 0 ? min.z : max.z);

                            Vector3 localPt = toDoorLocal.MultiplyPoint3x4(corner);
                            if (!initialized)
                            {
                                combined = new Bounds(localPt, Vector3.zero);
                                initialized = true;
                            }
                            else
                            {
                                combined.Encapsulate(localPt);
                            }
                        }
                    }
                }
            }

            if (!initialized || combined.size.sqrMagnitude < 0.01f)
            {
                localCenter = DefaultDoorCenter;
                localSize = DefaultDoorSize;
                return;
            }

            localCenter = combined.center;
            localSize = new Vector3(
                Mathf.Max(combined.size.x, 0.12f),
                Mathf.Max(combined.size.y, 0.50f),
                Mathf.Max(combined.size.z, 0.12f));
        }

        private static void CreateFallbackDoorLeaf(Transform doorHinge)
        {
            GameObject leaf = GameObject.CreatePrimitive(PrimitiveType.Cube);
            leaf.name = "house_door_leaf";
            leaf.layer = IgnoreRaycastLayer;
            leaf.transform.SetParent(doorHinge, false);
            leaf.transform.localPosition = DefaultDoorCenter;
            leaf.transform.localRotation = Quaternion.identity;
            leaf.transform.localScale = DefaultDoorSize;

            var col = leaf.GetComponent<Collider>();
            if (col) UnityEngine.Object.Destroy(col);

            var mr = leaf.GetComponent<MeshRenderer>();
            if (mr)
            {
                Shader shader = Shader.Find("Standard") ?? Shader.Find("Diffuse");
                if (shader)
                    mr.sharedMaterial = new Material(shader) { color = new Color(0.38f, 0.24f, 0.14f) };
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

            // Guard against an unscaled default 1x1x1 Cube primitive left on the marker
            if (worldSize.x < 1.5f && worldSize.y < 1.5f && worldSize.z < 1.5f)
            {
                worldSize = defaultSize;
            }
            else
            {
                worldSize = new Vector3(
                    Mathf.Max(worldSize.x, 1.5f),
                    Mathf.Max(worldSize.y, 2.0f),
                    Mathf.Max(worldSize.z, 1.5f));
            }
        }
    }
}
