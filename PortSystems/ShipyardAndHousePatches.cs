using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Marker component placed on custom Tartessian house <see cref="SaveableObject"/> instances
    /// so <see cref="ShipyardAndHousePatches"/> excludes them from vanilla <see cref="SaveLoadManager"/>'s
    /// fixed 255-slot <c>currentObjects[]</c> array and persists ownership via an isolated sidecar file.
    /// </summary>
    public sealed class TartessianCustomHouseSaveable : MonoBehaviour
    {
        public string HouseId;
    }

    /// <summary>
    /// Attached to custom Tartessian <see cref="GPButtonHouseDoor"/> objects to handle:
    /// <list type="bullet">
    ///   <item>Dynamic <c>lookText</c> ("Buy house (...)" while unowned; "Open door" / "Close door" once owned).</item>
    ///   <item>Direct purchase in the island's regional currency (scaled via <see cref="CurrencyMarket"/>) when clicked while unowned.</item>
    ///   <item>Syncing <see cref="SaveableObject.extraSetting"/> cleanly with <see cref="TartessianHouseSaveStore"/>.</item>
    /// </list>
    /// </summary>
    public sealed class TartessianHouseController : MonoBehaviour
    {
        public string HouseId;
        public string IslandDisplayName;
        public PortRegion Region;
        public int BasePriceGold = 5000;
        public SaveableObject Saveable;
        public GPButtonHouseDoor Door;
        public GameObject BuyScrollUI;

        private bool lastOwnedState;
        private bool lastOpenState;
        private bool initializedText;
        private float nextProximityCheck;
        private const float BuyScrollShowDistSqr = 4.5f * 4.5f;

        public bool IsOwned => Saveable && Saveable.extraSetting;

        public int GetRegionalPrice()
        {
            // Vanilla Sailwind houses are priced directly in Gold (4th currency, index 3), same as ships.
            return Mathf.Max(1, BasePriceGold);
        }

        public int GetCurrencyIndex()
        {
            // 4th currency = Gold (PlayerGold.currency[3]), matching vanilla Sailwind houses & ships
            const int GoldCurrencyIndex = 3;
            if (PlayerGold.currency != null && GoldCurrencyIndex < PlayerGold.currency.Length)
                return GoldCurrencyIndex;
            return 0;
        }

        private static readonly FieldInfo DoorOpenField = AccessTools.Field(typeof(GPButtonHouseDoor), "open");
        private static readonly FieldInfo DoorClosedRotField = AccessTools.Field(typeof(GPButtonHouseDoor), "closedRot");

        public void ApplyOwnedState(bool owned)
        {
            if (Saveable)
                Saveable.extraSetting = owned;

            // If loading an older/different save where the house is unowned, snap the door shut cleanly.
            if (!owned && Door && Door.IsOpen() && DoorClosedRotField != null)
            {
                Door.StopAllCoroutines();
                Quaternion closed = (Quaternion)DoorClosedRotField.GetValue(Door);
                Door.transform.localRotation = closed;
                if (Door.walkCol)
                    Door.walkCol.localRotation = closed;
                DoorOpenField?.SetValue(Door, false);
            }

            RefreshLookText(force: true);
        }

        /// <summary>
        /// Attempts to buy this house in regional currency. Returns true if purchase succeeded.
        /// </summary>
        public bool TryPurchase()
        {
            if (!Saveable)
                return false;
            if (Saveable.extraSetting)
                return true;

            int currencyIdx = GetCurrencyIndex();
            int price = GetRegionalPrice();
            string currencyName = PlayerGold.GetCurrencyName(currencyIdx);

            if (PlayerGold.currency == null || currencyIdx >= PlayerGold.currency.Length || PlayerGold.currency[currencyIdx] < price)
            {
                UISoundPlayer.instance?.PlayUIClickSound();
                NotificationUi.instance?.ShowNotification($"Not enough {currencyName}\n({price} needed)");
                return false;
            }

            PlayerGold.currency[currencyIdx] -= price;

            if (DayLogs.instance != null &&
                DayLogs.instance.dayLogs != null &&
                currencyIdx < DayLogs.instance.dayLogs.Length &&
                DayLogs.instance.dayLogs[currencyIdx] != null)
            {
                DayLogs.instance.dayLogs[currencyIdx].LogTransaction(-price, TransactionCategory.other);
            }

            Saveable.extraSetting = true;
            TartessianHouseSaveStore.SetOwned(HouseId, true, persistImmediately: true);

            UISoundPlayer.instance?.PlayGoldSound();
            NotificationUi.instance?.ShowNotification($"Purchased {IslandDisplayName} house");

            RefreshLookText(force: true);
            Plugin.Log?.LogInfo(
                $"[PlayerHouseBuilder] Purchased house '{HouseId}' ({IslandDisplayName}) for {price} {currencyName}.");
            return true;
        }

        private void Start()
        {
            RefreshLookText(force: true);
        }

        private void Update()
        {
            if (!Door || !Saveable)
                return;

            bool owned = Saveable.extraSetting;
            bool open = Door.IsOpen();
            if (!initializedText || owned != lastOwnedState || open != lastOpenState)
            {
                RefreshLookText(force: true);
            }

            if (BuyScrollUI)
            {
                if (owned)
                {
                    if (BuyScrollUI.activeSelf)
                        BuyScrollUI.SetActive(false);
                }
                else if (Time.time >= nextProximityCheck)
                {
                    nextProximityCheck = Time.time + 0.25f;
                    Camera cam = Camera.main;
                    bool show = cam != null && (BuyScrollUI.transform.position - cam.transform.position).sqrMagnitude <= BuyScrollShowDistSqr;
                    if (BuyScrollUI.activeSelf != show)
                        BuyScrollUI.SetActive(show);
                }
            }
        }

        public void RefreshLookText(bool force = false)
        {
            if (!Door || !Saveable)
                return;

            bool owned = Saveable.extraSetting;
            bool open = Door.IsOpen();
            if (!force && initializedText && owned == lastOwnedState && open == lastOpenState)
                return;

            initializedText = true;
            lastOwnedState = owned;
            lastOpenState = open;

            // Keep lookText empty like vanilla Fort Aestrin house doors (no floating hover label on the door)
            Door.lookText = "";

            if (BuyScrollUI && owned && BuyScrollUI.activeSelf)
                BuyScrollUI.SetActive(false);
        }
    }

    public sealed class TartessianHouseBuyButton : GoPointerButton
    {
        public TartessianHouseController Controller;

        public override void OnActivate()
        {
            if (Controller != null)
                Controller.TryPurchase();
        }
    }

    /// <summary>
    /// Isolated, vanilla-safe persistence store for Tartessian Isles custom player house ownership flags
    /// (<see cref="SaveableObject.extraSetting"/>).
    /// <para>
    /// Persists to a lightweight text sidecar file (<c>slot{N}_tartessian_houses.txt</c> + backup rotation
    /// <c>slot{N}_backup{1..5}_tartessian_houses.txt</c>) inside <see cref="Application.persistentDataPath"/>
    /// right next to Sailwind's save files, with a harmless string mirror in <see cref="GameState.modData"/>.
    /// Vanilla <c>SaveLoadManager.currentObjects[]</c> is NEVER modified, guaranteeing 100% save compatibility
    /// even if this mod is later disabled or uninstalled.
    /// </para>
    /// </summary>
    public static class TartessianHouseSaveStore
    {
        private const string SidecarSuffix = "_tartessian_houses.txt";
        private const string ModDataKey = "tartessian_isles_houses";
        private const int MaxBackups = 5;

        private static readonly Dictionary<string, TartessianHouseController> RegisteredHouses =
            new Dictionary<string, TartessianHouseController>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, bool> LoadedStates =
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private static int loadedForSlot = -1;

        public static void RegisterHouse(string houseId, TartessianHouseController controller)
        {
            if (string.IsNullOrWhiteSpace(houseId) || !controller)
                return;

            RegisteredHouses[houseId] = controller;

            // If SaveLoadManager already loaded a save for the current slot before this house built, apply state now.
            if (SaveLoadManager.instance != null &&
                SaveLoadManager.instance.loaded &&
                loadedForSlot == SaveSlots.currentSlot &&
                LoadedStates.TryGetValue(houseId, out bool owned))
            {
                controller.ApplyOwnedState(owned);
            }
            else
            {
                controller.ApplyOwnedState(false);
            }
        }

        public static void SetOwned(string houseId, bool owned, bool persistImmediately = false)
        {
            if (string.IsNullOrWhiteSpace(houseId))
                return;

            LoadedStates[houseId] = owned;
            loadedForSlot = SaveSlots.currentSlot;

            if (RegisteredHouses.TryGetValue(houseId, out TartessianHouseController ctrl) && ctrl)
            {
                ctrl.ApplyOwnedState(owned);
            }

            if (persistImmediately && SaveLoadManager.instance != null && SaveLoadManager.readyToSave)
            {
                SaveCurrentSlot();
            }
        }

        public static void PushBackupsForCurrentSlot()
        {
            try
            {
                int slot = SaveSlots.currentSlot;
                string oldest = GetBackupSidecarPath(slot, MaxBackups);
                if (File.Exists(oldest))
                    File.Delete(oldest);

                for (int i = MaxBackups - 1; i > 0; i--)
                {
                    string src = GetBackupSidecarPath(slot, i);
                    string dst = GetBackupSidecarPath(slot, i + 1);
                    if (File.Exists(src))
                    {
                        if (File.Exists(dst)) File.Delete(dst);
                        File.Move(src, dst);
                    }
                }

                string current = GetSlotSidecarPath(slot);
                if (File.Exists(current))
                {
                    string backup1 = GetBackupSidecarPath(slot, 1);
                    if (File.Exists(backup1)) File.Delete(backup1);
                    File.Move(current, backup1);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[TartessianHouseSave] Failed rotating house sidecar backups: {ex.Message}");
            }
        }

        public static void SaveCurrentSlot()
        {
            try
            {
                // Snapshot live states from all registered custom houses
                var snapshot = new Dictionary<string, bool>(LoadedStates, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in RegisteredHouses)
                {
                    if (kv.Value != null)
                        snapshot[kv.Key] = kv.Value.IsOwned;
                }

                // Write benign mirror into GameState.modData (standard BCL Dictionary<string, string>)
                if (GameState.modData != null)
                {
                    var pairs = new List<string>(snapshot.Count);
                    foreach (var kv in snapshot)
                        pairs.Add($"{kv.Key}={(kv.Value ? "1" : "0")}");
                    GameState.modData[ModDataKey] = string.Join(";", pairs);
                }

                string path = GetSlotSidecarPath(SaveSlots.currentSlot);
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var lines = new List<string>(snapshot.Count + 1)
                {
                    "# The Tartessian Isles — player house ownership sidecar (vanilla-safe)"
                };
                foreach (var kv in snapshot)
                    lines.Add($"{kv.Key}={(kv.Value ? "1" : "0")}");

                string tempPath = path + ".tmp";
                File.WriteAllLines(tempPath, lines);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tempPath, path);

                loadedForSlot = SaveSlots.currentSlot;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[TartessianHouseSave] Failed writing house sidecar save: {ex.Message}");
            }
        }

        public static void LoadForCurrentSlot(int backupIndex)
        {
            LoadedStates.Clear();
            loadedForSlot = SaveSlots.currentSlot;

            try
            {
                string primaryPath = backupIndex > 0
                    ? GetBackupSidecarPath(SaveSlots.currentSlot, backupIndex)
                    : GetSlotSidecarPath(SaveSlots.currentSlot);

                bool loadedFromFile = false;
                if (File.Exists(primaryPath))
                {
                    ParseSidecarFile(primaryPath);
                    loadedFromFile = true;
                }
                else if (backupIndex > 0)
                {
                    string fallbackCurrent = GetSlotSidecarPath(SaveSlots.currentSlot);
                    if (File.Exists(fallbackCurrent))
                    {
                        ParseSidecarFile(fallbackCurrent);
                        loadedFromFile = true;
                    }
                }

                // Fallback to GameState.modData mirror if sidecar file wasn't present (e.g. save transferred alone)
                if (!loadedFromFile &&
                    GameState.modData != null &&
                    GameState.modData.TryGetValue(ModDataKey, out string serialized) &&
                    !string.IsNullOrWhiteSpace(serialized))
                {
                    string[] entries = serialized.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < entries.Length; i++)
                        ParseKeyValueLine(entries[i]);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[TartessianHouseSave] Failed loading house sidecar save: {ex.Message}");
            }

            // Apply loaded state (or default false) to every live registered house
            int ownedCount = 0;
            foreach (var kv in RegisteredHouses)
            {
                if (!kv.Value) continue;
                bool owned = LoadedStates.TryGetValue(kv.Key, out bool val) && val;
                kv.Value.ApplyOwnedState(owned);
                if (owned) ownedCount++;
            }

            if (RegisteredHouses.Count > 0)
            {
                Plugin.Log?.LogInfo(
                    $"[TartessianHouseSave] Loaded house ownership for slot {SaveSlots.currentSlot} (backup={backupIndex}): " +
                    $"{ownedCount}/{RegisteredHouses.Count} custom house(s) owned.");
            }
        }

        private static void ParseSidecarFile(string path)
        {
            string[] lines = File.ReadAllLines(path);
            for (int i = 0; i < lines.Length; i++)
                ParseKeyValueLine(lines[i]);
        }

        private static void ParseKeyValueLine(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string line = raw.Trim();
            if (line.StartsWith("#", StringComparison.Ordinal)) return;

            int eq = line.IndexOf('=');
            if (eq <= 0 || eq >= line.Length - 1) return;

            string key = line.Substring(0, eq).Trim();
            string val = line.Substring(eq + 1).Trim();
            if (string.IsNullOrEmpty(key)) return;

            bool owned = val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
            LoadedStates[key] = owned;
        }

        private static string GetSlotSidecarPath(int slot)
        {
            return Path.Combine(Application.persistentDataPath, $"slot{slot}{SidecarSuffix}");
        }

        private static string GetBackupSidecarPath(int slot, int backupIndex)
        {
            return Path.Combine(Application.persistentDataPath, $"slot{slot}_backup{backupIndex}{SidecarSuffix}");
        }
    }

    /// <summary>
    /// Defensive Harmony patches for <see cref="Shipyard"/>, <see cref="ShipyardDocuments"/>, <see cref="ShipyardUI"/>,
    /// <see cref="GPButtonHouseDoor"/>, <see cref="InteriorEffectsTrigger"/>, <see cref="SaveableObject"/>,
    /// <see cref="SaveLoadManager"/>, <see cref="SaveSlots"/>, and <see cref="ItemRigidbody"/>.
    /// Automatically discovered and applied by <c>Plugin.Awake</c> via <c>Harmony.PatchAll()</c>.
    /// </summary>
    public static class ShipyardAndHousePatches
    {
        private const float StaleBoatPruneDistanceSqr = 200f * 200f;

        // =====================================================================
        // 1. Shipyard & ShipyardDocuments defensive guards
        // =====================================================================
        [HarmonyPatch(typeof(Shipyard))]
        internal static class ShipyardPatches
        {
            [HarmonyPrefix]
            [HarmonyPatch("OnTriggerEnter")]
            private static void OnTriggerEnterPrefix(ref List<GameObject> ___boatsInTrigger)
            {
                if (___boatsInTrigger == null)
                    ___boatsInTrigger = new List<GameObject>();
            }

            [HarmonyPrefix]
            [HarmonyPatch("OnTriggerExit")]
            private static bool OnTriggerExitPrefix(ref List<GameObject> ___boatsInTrigger)
            {
                if (___boatsInTrigger == null)
                {
                    ___boatsInTrigger = new List<GameObject>();
                    return false;
                }
                return true;
            }

            [HarmonyPrefix]
            [HarmonyPatch("GetBoatsInTriggerCount")]
            private static void GetBoatsInTriggerCountPrefix(Shipyard __instance, ref List<GameObject> ___boatsInTrigger)
            {
                if (___boatsInTrigger == null)
                {
                    ___boatsInTrigger = new List<GameObject>();
                    return;
                }

                PruneStaleBoats(__instance, ___boatsInTrigger);
            }

            [HarmonyPrefix]
            [HarmonyPatch("ActivateDocuments")]
            private static void ActivateDocumentsPrefix(Shipyard __instance, ref List<GameObject> ___boatsInTrigger)
            {
                if (___boatsInTrigger == null)
                {
                    ___boatsInTrigger = new List<GameObject>();
                    return;
                }

                PruneStaleBoats(__instance, ___boatsInTrigger);
            }

            [HarmonyPrefix]
            [HarmonyPatch("GetCurrencyRate")]
            private static bool GetCurrencyRatePrefix(Shipyard __instance, ref float __result)
            {
                if (CurrencyMarket.instance == null ||
                    CurrencyMarket.instance.currentPrices == null ||
                    __instance == null ||
                    __instance.region < 0 ||
                    __instance.region >= CurrencyMarket.instance.currentPrices.Length)
                {
                    __result = 1f;
                    return false;
                }
                return true;
            }

            [HarmonyPrefix]
            [HarmonyPatch("DischargeShip")]
            private static void DischargeShipPrefix(Shipyard __instance)
            {
                // Prevent dangling DoRecheck / ColPosFix coroutines from dereferencing currentShip == null after exit.
                if (__instance != null && __instance.sailInstaller != null)
                {
                    __instance.sailInstaller.StopAllCoroutines();
                }
            }

            private static void PruneStaleBoats(Shipyard shipyard, List<GameObject> boats)
            {
                if (boats == null || boats.Count == 0)
                    return;

                bool isEditingHere = GameState.currentShipyard == shipyard;
                Vector3 center = shipyard ? shipyard.transform.position : Vector3.zero;

                for (int i = boats.Count - 1; i >= 0; i--)
                {
                    GameObject b = boats[i];
                    if (!b)
                    {
                        boats.RemoveAt(i);
                        continue;
                    }

                    // If a boat teleported away (e.g. recovery or console moveBoat) without firing OnTriggerExit, prune it.
                    if (!isEditingHere && shipyard && (b.transform.position - center).sqrMagnitude > StaleBoatPruneDistanceSqr)
                    {
                        boats.RemoveAt(i);
                    }
                }
            }
        }

        [HarmonyPatch(typeof(ShipyardDocuments))]
        internal static class ShipyardDocumentsPatches
        {
            [HarmonyPrefix]
            [HarmonyPatch("Update")]
            private static bool UpdatePrefix(ShipyardDocuments __instance)
            {
                if (__instance == null || Sun.sun == null)
                    return false;

                if (__instance.keeper == null)
                {
                    if (__instance.shipyard != null && __instance.IsLookedAt())
                    {
                        MethodInfo updateLook = AccessTools.Method(typeof(ShipyardDocuments), "UpdateLookText");
                        updateLook?.Invoke(__instance, null);
                    }
                    return false;
                }

                return true;
            }

            [HarmonyPrefix]
            [HarmonyPatch("OnActivate")]
            private static bool OnActivatePrefix(ShipyardDocuments __instance)
            {
                return __instance != null && __instance.shipyard != null;
            }

            [HarmonyPrefix]
            [HarmonyPatch("UpdateLookText")]
            private static bool UpdateLookTextPrefix(ShipyardDocuments __instance)
            {
                if (__instance == null || __instance.shipyard == null)
                {
                    if (__instance != null)
                        __instance.lookText = "(shipyard unavailable)";
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(ShipyardUI))]
        internal static class ShipyardUIPatches
        {
            [HarmonyPrefix]
            [HarmonyPatch("UpdateSailColorButtons")]
            private static void UpdateSailColorButtonsPrefix(ShipyardButton[] ___sailColorButtons)
            {
                Shipyard current = GameState.currentShipyard;
                if (!current || PrefabsDirectory.instance == null || PrefabsDirectory.instance.sailColors == null)
                    return;

                int maxColors = PrefabsDirectory.instance.sailColors.Length;
                int maxButtons = ___sailColorButtons != null ? ___sailColorButtons.Length : 0;
                int limit = Mathf.Min(maxColors, maxButtons);

                if (current.availableSailColors == null || current.availableSailColors.Length == 0)
                {
                    current.availableSailColors = limit > 0 ? new[] { 0 } : Array.Empty<int>();
                    return;
                }

                bool needsSanitize = current.availableSailColors.Length > limit;
                if (!needsSanitize)
                {
                    for (int i = 0; i < current.availableSailColors.Length; i++)
                    {
                        int idx = current.availableSailColors[i];
                        if (idx < 0 || idx >= maxColors)
                        {
                            needsSanitize = true;
                            break;
                        }
                    }
                }

                if (needsSanitize)
                {
                    var clean = new List<int>(limit);
                    for (int i = 0; i < current.availableSailColors.Length && clean.Count < limit; i++)
                    {
                        int idx = current.availableSailColors[i];
                        if (idx >= 0 && idx < maxColors && !clean.Contains(idx))
                            clean.Add(idx);
                    }
                    if (clean.Count == 0 && limit > 0)
                        clean.Add(0);
                    current.availableSailColors = clean.ToArray();
                }
            }

            [HarmonyPrefix]
            [HarmonyPatch("ShowNewSailButtons")]
            private static void ShowNewSailButtonsPrefix()
            {
                Shipyard current = GameState.currentShipyard;
                if (!current) return;

                if (current.sailPrefabs == null)
                {
                    current.sailPrefabs = Array.Empty<GameObject>();
                    return;
                }

                bool hasInvalid = false;
                for (int i = 0; i < current.sailPrefabs.Length; i++)
                {
                    GameObject go = current.sailPrefabs[i];
                    if (!go || !go.GetComponent<Sail>())
                    {
                        hasInvalid = true;
                        break;
                    }
                }

                if (hasInvalid)
                {
                    var valid = new List<GameObject>(current.sailPrefabs.Length);
                    for (int i = 0; i < current.sailPrefabs.Length; i++)
                    {
                        GameObject go = current.sailPrefabs[i];
                        if (go && go.GetComponent<Sail>())
                            valid.Add(go);
                    }
                    current.sailPrefabs = valid.ToArray();
                }
            }
        }

        // =====================================================================
        // 2. Player House, SaveableObject & Sidecar Save/Load patches
        // =====================================================================
        [HarmonyPatch(typeof(SaveableObject), "Awake")]
        internal static class SaveableObjectAwakePatch
        {
            private static bool Prefix(SaveableObject __instance)
            {
                if (__instance == null)
                    return true;

                // Never allow custom Tartessian house SaveableObjects to touch vanilla SaveLoadManager.currentObjects[0..254]!
                if (__instance.sceneIndex < 0 || __instance.GetComponent<TartessianCustomHouseSaveable>() != null)
                    return false;

                return true;
            }
        }

        [HarmonyPatch(typeof(SaveSlots), "PushBackups")]
        internal static class SaveSlotsPushBackupsPatch
        {
            private static void Prefix()
            {
                TartessianHouseSaveStore.PushBackupsForCurrentSlot();
            }
        }

        [HarmonyPatch(typeof(SaveLoadManager))]
        internal static class HouseSaveLoadPatches
        {
            [HarmonyPostfix]
            [HarmonyPatch("SaveModData")]
            private static void SaveModDataPostfix()
            {
                TartessianHouseSaveStore.SaveCurrentSlot();
            }

            [HarmonyPostfix]
            [HarmonyPatch("LoadGame")]
            private static void LoadGamePostfix(int backupIndex)
            {
                TartessianHouseSaveStore.LoadForCurrentSlot(backupIndex);
            }
        }

        [HarmonyPatch(typeof(GPButtonHouseDoor), "OnActivate")]
        internal static class GPButtonHouseDoorActivatePatch
        {
            private static bool Prefix(GPButtonHouseDoor __instance)
            {
                if (__instance == null)
                    return false;

                // Guard against null interiorAudios array on any runtime-built door
                if (__instance.interiorAudios == null)
                    __instance.interiorAudios = Array.Empty<InteriorEffectsTrigger>();

                if (__instance.saveable == null)
                    return false;

                var controller = __instance.GetComponent<TartessianHouseController>();
                if (controller != null && !__instance.saveable.extraSetting)
                {
                    controller.TryPurchase();
                    return false;
                }

                return true;
            }
        }

        [HarmonyPatch(typeof(InteriorEffectsTrigger))]
        internal static class InteriorEffectsTriggerPatches
        {
            [HarmonyPrefix]
            [HarmonyPatch("FadeToInterior")]
            private static bool FadeToInteriorPrefix(InteriorEffectsTrigger __instance)
            {
                if (__instance == null || AudioMixers.instance == null)
                    return false;

                if (__instance.doors == null)
                    __instance.doors = Array.Empty<GPButtonTrapdoor>();
                if (__instance.houseDoors == null)
                    __instance.houseDoors = Array.Empty<GPButtonHouseDoor>();

                return true;
            }

            [HarmonyPrefix]
            [HarmonyPatch("FadeToExterior")]
            private static bool FadeToExteriorPrefix()
            {
                return AudioMixers.instance != null;
            }
        }

        [HarmonyPatch(typeof(ItemRigidbody), "FixedUpdate")]
        internal static class HouseItemPersistencePatch
        {
            private static void Prefix(bool ___outOfRange, ShipItem ___item, ref int ___framesUntilDestroy)
            {
                // Preserve furniture/items stored inside a Tartessian custom house when the player sails >600 m away,
                // without registering the house in vanilla SaveLoadManager.currentObjects[].
                if (___outOfRange &&
                    ___item != null &&
                    ___item.transform.parent != null &&
                    ___item.transform.parent.GetComponent<TartessianCustomHouseSaveable>() != null)
                {
                    ___framesUntilDestroy = 0;
                }
            }
        }

        [HarmonyPatch(typeof(ShopItemSpawner), "SpawnItem")]
        internal static class ShopStoveMutePatch
        {
            private static void Postfix(ShipItem ___item)
            {
                if (!___item || ___item.sold)
                    return;

                // Vanilla ShipItemStove prefabs have a crackling fire AudioSource with playOnAwake=true that never gets
                // silenced by ExtraLateUpdate() while unsold on a shop shelf -> mute all AudioSources on unsold stoves.
                if (___item is ShipItemStove || ___item.GetComponentInChildren<ShipItemStove>(true) != null)
                {
                    foreach (AudioSource src in ___item.GetComponentsInChildren<AudioSource>(true))
                    {
                        if (!src) continue;
                        src.Stop();
                        src.volume = 0f;
                        src.enabled = false;
                    }
                }
            }
        }
    }
}
