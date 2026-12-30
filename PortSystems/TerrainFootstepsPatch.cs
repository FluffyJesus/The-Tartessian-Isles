using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace TheTartessianIsles.PortSystems
{
    /// <summary>
    /// Overrides vanilla <see cref="FootstepsAudio"/> on Unity <see cref="Terrain"/> so walking on painted
    /// cobblestone / stone terrain layers plays stone footsteps (<c>stoneSteps</c>) instead of sand.
    /// Runs only inside <c>PlayStep</c> (once per footstep, zero per-frame overhead).
    /// </summary>
    [HarmonyPatch(typeof(FootstepsAudio), "PlayStep")]
    internal static class TerrainFootstepsPatch
    {
        private static readonly AccessTools.FieldRef<FootstepsAudio, AudioClip[]> CurrentClipsRef =
            AccessTools.FieldRefAccess<FootstepsAudio, AudioClip[]>("currentClips");

        private static readonly AccessTools.FieldRef<FootstepsAudio, AudioClip[]> StoneStepsRef =
            AccessTools.FieldRefAccess<FootstepsAudio, AudioClip[]>("stoneSteps");

        private static readonly Dictionary<int, int[]> StoneLayerIndicesCache = new Dictionary<int, int[]>();

        private const float CobbleWeightThreshold = 0.35f;

        private static void Prefix(FootstepsAudio __instance)
        {
            try
            {
                if (!__instance || PlayerSwimming.inShallowWater || PlayerSwimming.swimming)
                    return;

                Collider ground = FootstepsAudio.currentGroundCol;
                if (!(ground is TerrainCollider))
                    return;

                Terrain terrain = ground.GetComponent<Terrain>();
                if (!terrain || !terrain.terrainData)
                    return;

                TerrainData td = terrain.terrainData;
                int[] stoneLayers = GetStoneLayerIndices(td);
                if (stoneLayers == null || stoneLayers.Length == 0)
                    return;

                Vector3 worldPos = __instance.transform.position;
                Vector3 terrainPos = terrain.GetPosition();
                Vector3 size = td.size;
                if (size.x <= 0.001f || size.z <= 0.001f)
                    return;

                float normX = Mathf.Clamp01((worldPos.x - terrainPos.x) / size.x);
                float normZ = Mathf.Clamp01((worldPos.z - terrainPos.z) / size.z);

                int mapX = Mathf.Clamp(Mathf.RoundToInt(normX * (td.alphamapWidth - 1)), 0, td.alphamapWidth - 1);
                int mapZ = Mathf.Clamp(Mathf.RoundToInt(normZ * (td.alphamapHeight - 1)), 0, td.alphamapHeight - 1);

                float[,,] splat = td.GetAlphamaps(mapX, mapZ, 1, 1);
                int layerCount = splat.GetLength(2);

                float stoneWeight = 0f;
                for (int i = 0; i < stoneLayers.Length; i++)
                {
                    int idx = stoneLayers[i];
                    if (idx >= 0 && idx < layerCount)
                        stoneWeight += splat[0, 0, idx];
                }

                if (stoneWeight >= CobbleWeightThreshold)
                {
                    AudioClip[] stoneClips = StoneStepsRef(__instance);
                    if (stoneClips != null && stoneClips.Length > 0)
                        CurrentClipsRef(__instance) = stoneClips;
                }
            }
            catch
            {
                // Never break footsteps audio on unexpected terrain state
            }
        }

        private static int[] GetStoneLayerIndices(TerrainData td)
        {
            int id = td.GetInstanceID();
            if (StoneLayerIndicesCache.TryGetValue(id, out int[] cached))
                return cached;

            TerrainLayer[] layers = td.terrainLayers;
            if (layers == null || layers.Length == 0)
            {
                StoneLayerIndicesCache[id] = Array.Empty<int>();
                return Array.Empty<int>();
            }

            var indices = new List<int>();
            for (int i = 0; i < layers.Length; i++)
            {
                TerrainLayer layer = layers[i];
                if (!layer || string.IsNullOrEmpty(layer.name))
                    continue;

                string lower = layer.name.ToLowerInvariant();
                if (lower.Contains("cobble") || lower.Contains("pave") || lower.Contains("brick") ||
                    lower.Contains("stone"))
                {
                    indices.Add(i);
                }
            }

            int[] result = indices.ToArray();
            StoneLayerIndicesCache[id] = result;
            return result;
        }
    }
}
