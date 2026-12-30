using System.Collections;
using HarmonyLib;
using UnityEngine;

namespace TheTartessianIsles
{
    /// <summary>
    /// Sailwind's IslandDistanceTracker.UpdateDistance walks its island list with a foreach + yield.
    /// Registering our custom island(s) at runtime via IslandHorizon.Start can modify that list
    /// mid-iteration, killing the coroutine with updating = true and leaving GameState.distanceToLand
    /// stuck at 999999 (no calm-water wave attenuation inside harbors).
    /// This patch iterates over a safe snapshot array in a single frame and guarantees updating resets to false.
    /// </summary>
    [HarmonyPatch(typeof(IslandDistanceTracker), "UpdateDistance")]
    internal static class DistanceTrackerFix
    {
        private static bool Prefix(IslandDistanceTracker __instance, ref IEnumerator __result)
        {
            __result = Measure(__instance);
            return false;
        }

        private static IEnumerator Measure(IslandDistanceTracker tracker)
        {
            yield return null;
            float closest = 100000000f;
            try
            {
                var me = Refs.observerMirror ? Refs.observerMirror.transform.position : (Vector3?)null;
                if (me.HasValue)
                {
                    foreach (var island in tracker.islands.ToArray())
                    {
                        if (!island) continue;
                        float d = Vector3.Distance(island.GetPosition(), me.Value);
                        if (d < closest) closest = d;
                    }
                    GameState.distanceToLand = closest;
                }
            }
            finally
            {
                Traverse.Create(tracker).Field("updating").SetValue(false);
            }
        }
    }
}
