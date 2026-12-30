using System.Collections.Generic;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles
{
    /// <summary>
    /// Lightweight in-game FPS bottleneck isolator toggled via <c>F9</c> (zero overhead when closed).
    /// Lets the author toggle individual island subsystems on/off while staring at a low-FPS viewpoint
    /// to identify the exact millisecond culprit in seconds.
    /// </summary>
    public sealed class PerfDiagnostics : MonoBehaviour
    {
        private bool visible;
        private float smoothedDt = 0.016f;
        private Rect winRect = new Rect(20f, 80f, 340f, 305f);

        private bool showCombinedStatic = true;
        private bool showShopItems = true;
        private bool showLights = true;
        private bool showNpcs = true;
        private bool showTerrain = true;
        private bool showGrass = true;
        private bool showShadows = true;
        private ShadowQuality savedShadowQuality = ShadowQuality.All;

        private readonly List<GameObject> cachedShopItems = new List<GameObject>();
        private readonly List<Light> cachedLights = new List<Light>();
        private readonly List<NPCAnimations> cachedNpcs = new List<NPCAnimations>();

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.F9))
            {
                visible = !visible;
                if (visible)
                    RefreshIslandCaches();
            }

            if (visible)
                smoothedDt = Mathf.Lerp(smoothedDt, Time.unscaledDeltaTime, 0.1f);
        }

        private void RefreshIslandCaches()
        {
            cachedShopItems.Clear();
            cachedLights.Clear();
            cachedNpcs.Clear();

            IReadOnlyList<PortContext> islands = TartessianIslandManager.SpawnedIslands;
            for (int i = 0; i < islands.Count; i++)
            {
                GameObject root = islands[i]?.Root;
                if (!root) continue;

                foreach (Light l in root.GetComponentsInChildren<Light>(true))
                    if (l) cachedLights.Add(l);

                foreach (NPCAnimations n in root.GetComponentsInChildren<NPCAnimations>(true))
                    if (n) cachedNpcs.Add(n);

                foreach (ShopItemSpawner sp in root.GetComponentsInChildren<ShopItemSpawner>(true))
                {
                    if (!sp) continue;
                    for (int c = 0; c < sp.transform.childCount; c++)
                    {
                        Transform ch = sp.transform.GetChild(c);
                        if (ch) cachedShopItems.Add(ch.gameObject);
                    }
                }
            }
        }

        private void OnGUI()
        {
            if (!visible) return;
            winRect = GUI.Window(74749, winRect, DrawWindow, "Tartessian FPS Диагностика (F9)");
        }

        private void DrawWindow(int id)
        {
            float fps = smoothedDt > 0.0001f ? 1f / smoothedDt : 0f;
            float ms = smoothedDt * 1000f;

            GUILayout.Label($"FPS: {fps:F1}  ({ms:F1} ms)   |   Lights: {cachedLights.Count}, NPCs: {cachedNpcs.Count}, ShopItems: {cachedShopItems.Count}");
            GUILayout.Space(6f);

            bool nStatic = GUILayout.Toggle(showCombinedStatic, " 1. Статика (_CombinedStaticMeshes)");
            if (nStatic != showCombinedStatic)
            {
                showCombinedStatic = nStatic;
                SetCombinedStatic(showCombinedStatic);
            }

            bool nShops = GUILayout.Toggle(showShopItems, $" 2. Товары в лавках ({cachedShopItems.Count})");
            if (nShops != showShopItems)
            {
                showShopItems = nShops;
                for (int i = 0; i < cachedShopItems.Count; i++)
                    if (cachedShopItems[i]) cachedShopItems[i].SetActive(showShopItems);
            }

            bool nLights = GUILayout.Toggle(showLights, $" 3. Источники света ({cachedLights.Count})");
            if (nLights != showLights)
            {
                showLights = nLights;
                for (int i = 0; i < cachedLights.Count; i++)
                    if (cachedLights[i]) cachedLights[i].enabled = showLights;
            }

            bool nNpcs = GUILayout.Toggle(showNpcs, $" 4. NPC ({cachedNpcs.Count})");
            if (nNpcs != showNpcs)
            {
                showNpcs = nNpcs;
                for (int i = 0; i < cachedNpcs.Count; i++)
                    if (cachedNpcs[i]) cachedNpcs[i].gameObject.SetActive(showNpcs);
            }

            bool nTerrain = GUILayout.Toggle(showTerrain, " 5. Террейн (земля)");
            if (nTerrain != showTerrain)
            {
                showTerrain = nTerrain;
                SetTerrainVisible(showTerrain);
            }

            bool nGrass = GUILayout.Toggle(showGrass, " 6. Трава и пшеница (Terrain Details)");
            if (nGrass != showGrass)
            {
                showGrass = nGrass;
                SetGrassVisible(showGrass);
            }

            bool nShadows = GUILayout.Toggle(showShadows, " 7. Глобальные тени (Shadow Cascades)");
            if (nShadows != showShadows)
            {
                showShadows = nShadows;
                if (!showShadows)
                {
                    savedShadowQuality = QualitySettings.shadows;
                    QualitySettings.shadows = ShadowQuality.Disable;
                }
                else
                {
                    QualitySettings.shadows = savedShadowQuality == ShadowQuality.Disable ? ShadowQuality.All : savedShadowQuality;
                }
            }

            GUILayout.Space(6f);
            if (GUILayout.Button("Обновить списки"))
                RefreshIslandCaches();

            GUI.DragWindow();
        }

        private static void SetCombinedStatic(bool on)
        {
            IReadOnlyList<PortContext> islands = TartessianIslandManager.SpawnedIslands;
            for (int i = 0; i < islands.Count; i++)
            {
                GameObject root = islands[i]?.Root;
                if (!root) continue;
                Transform comb = root.transform.Find("_CombinedStaticMeshes");
                if (comb) comb.gameObject.SetActive(on);
            }
        }

        private static void SetTerrainVisible(bool on)
        {
            IReadOnlyList<PortContext> islands = TartessianIslandManager.SpawnedIslands;
            for (int i = 0; i < islands.Count; i++)
            {
                GameObject root = islands[i]?.Root;
                if (!root) continue;
                foreach (Terrain t in root.GetComponentsInChildren<Terrain>(true))
                    if (t && t.terrainData) t.drawHeightmap = on;
            }
        }

        private static void SetGrassVisible(bool on)
        {
            IReadOnlyList<PortContext> islands = TartessianIslandManager.SpawnedIslands;
            for (int i = 0; i < islands.Count; i++)
            {
                GameObject root = islands[i]?.Root;
                if (!root) continue;
                foreach (Terrain t in root.GetComponentsInChildren<Terrain>(true))
                    if (t && t.terrainData) t.drawTreesAndFoliage = on;
            }
        }
    }
}
