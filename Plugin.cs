using System;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using TheTartessianIsles.CustomGoods;
using TheTartessianIsles.Framework;

namespace TheTartessianIsles
{
    [BepInPlugin(Guid, Name, Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.tartessianisles";
        public const string Name = "The Tartessian Isles";
        public const string Version = "0.2.0";

        public static Plugin Instance { get; private set; }
        public static ManualLogSource Log { get; private set; }

        public static ConfigEntry<float> LatitudeOffset { get; private set; }
        public static ConfigEntry<float> LongitudeOffset { get; private set; }
        public static ConfigEntry<float> TerrainPixelError { get; private set; }
        public static ConfigEntry<bool> EnableTerrainGrass { get; private set; }
        public static ConfigEntry<float> GrassDensity { get; private set; }
        public static ConfigEntry<float> WheatFieldDensity { get; private set; }
        public static ConfigEntry<float> GrassDetailDistance { get; private set; }
        public static ConfigEntry<bool> ShowZoneMarkers { get; private set; }

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            LatitudeOffset = Config.Bind("Placement", "LatitudeOffset", 0f,
                "Latitude offset (degrees) applied to the entire Tartessian Isles archipelago.");
            LongitudeOffset = Config.Bind("Placement", "LongitudeOffset", 0f,
                "Longitude offset (degrees) applied to the entire Tartessian Isles archipelago.");
            TerrainPixelError = Config.Bind("Rendering", "TerrainPixelError", 4f,
                "Terrain LOD pixel error (lower = sharper cliffs, higher = better FPS; vanilla default is 5).");
            EnableTerrainGrass = Config.Bind("Vegetation", "EnableTerrainGrass", true,
                "Automatically plant northern-style terrain grass on Grass Leaves layers and golden wheat stalks on Field layers.");
            GrassDensity = Config.Bind("Vegetation", "GrassDensity", 1.15f,
                "Terrain grass density multiplier on Grass Leaves / Grass Leaves Med layers.");
            WheatFieldDensity = Config.Bind("Vegetation", "WheatFieldDensity", 2.4f,
                "Golden wheat/grain stalk density on Field / Field 1 / Field 2 terrain layers.");
            GrassDetailDistance = Config.Bind("Vegetation", "GrassDetailDistance", 75f,
                "Draw distance (metres) for terrain grass and wheat field stalks (vanilla is 80).");
            ShowZoneMarkers = Config.Bind("Debug", "ShowZoneMarkers", false,
                "Show colored EditorOnly zone_markers and gameplay marker_* gizmo meshes in-game for debugging.");

            try
            {
                new Harmony(Guid).PatchAll(Assembly.GetExecutingAssembly());
                gameObject.AddComponent<PerfDiagnostics>();
                SpicedSherryDrinkBehaviour.EnsureRunnerAttached();
                Log.LogInfo($"{Name} {Version} loaded (TartessianPortFramework + CustomGoods initialized).");
            }
            catch (Exception ex)
            {
                Log.LogError($"[{Name}] Critical error while applying Harmony patches:\n{ex}");
            }
        }
    }

    [HarmonyPatch(typeof(FloatingOriginManager), "Start")]
    internal static class FloatingOriginStartPatch
    {
        private static void Postfix(FloatingOriginManager __instance)
        {
            TartessianIslandManager.BeginSpawn(__instance);
        }
    }
}
