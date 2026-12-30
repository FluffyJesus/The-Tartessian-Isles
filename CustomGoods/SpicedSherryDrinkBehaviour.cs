using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace TheTartessianIsles.CustomGoods
{
    /// <summary>
    /// Unique gameplay mechanics for <b>Spiced Sherry</b> (the "night-watch drink"), applying cleanly whether drunk
    /// from the retail <c>Spiced Sherry Bottle</c>, poured into a mug, or drunk directly from a wholesale cask:
    /// <list type="bullet">
    ///   <item><b>Hydration:</b> <c>+4</c> (~67% of vanilla wine's +6; refreshing without replacing water).</item>
    ///   <item><b>Alcohol:</b> <c>+15</c> (stronger than wine's +12, softer than rum's +18).</item>
    ///   <item><b>Immediate Wakefulness:</b> <c>+4</c> (~40% of vanilla coffee's +10).</item>
    ///   <item><b>Delayed Tobacco-Style Crash:</b> after <c>1.0</c> in-game hour (tracked via monotonic
    ///         <c>Sun.sun.timescale</c> so midnight wraparound &amp; sleep timeskip work seamlessly), smoothly drains
    ///         <c>5.5</c> wakefulness/stamina (<see cref="PlayerNeeds.sleep"/>), capped safely for multi-sip stacking
    ///         and persisted across Save/Load via <see cref="GameState.modData"/>.</item>
    ///   <item><b>Mass &amp; Tavern Integration:</b> enforces exact <c>2.50 lbs</c> full / <c>0.75 lbs</c> empty mass on
    ///         the retail bottle and grants high-tier (<c>level = 2</c>) rumors when gifted to <see cref="TavernRumorsDude"/>.</item>
    /// </list>
    /// </summary>
    public static class SpicedSherryDrinkBehaviour
    {
        public const int HydrationPerSip = 4;       // ~67% of vanilla wine (+6)
        public const int AlcoholPerSip = 15;        // Between wine (+12) and rum (+18)
        public const int ImmediateEnergyPerSip = 4; // 40% of vanilla coffee (+10)

        public const float CrashDelayInGameHours = 1.0f;
        public const float CrashSleepDrainPerSip = 5.5f;
        public const float CrashDrainDurationHours = 0.35f;
        public const float MaxTotalQueuedCrashDrain = 30.0f;

        private const string ModDataCrashKey = "tartessian_sherry_crashes";

        private static bool givingSpicedSherryToRumorsDude;

        private struct PendingCrash
        {
            public float DelayHoursLeft;
            public float DrainLeft;
            public bool StartedLogging;
        }

        private static readonly List<PendingCrash> ActiveCrashes = new List<PendingCrash>();
        private static SpicedSherryCrashRunner runner;

        public static void EnsureRunnerAttached()
        {
            if (runner || !Plugin.Instance)
                return;

            runner = Plugin.Instance.GetComponent<SpicedSherryCrashRunner>()
                  ?? Plugin.Instance.gameObject.AddComponent<SpicedSherryCrashRunner>();
        }

        public static void RecordSip()
        {
            EnsureRunnerAttached();

            float currentTotal = GetTotalQueuedDrain();
            float room = Mathf.Max(0f, MaxTotalQueuedCrashDrain - currentTotal);
            float queuedDrain = Mathf.Min(CrashSleepDrainPerSip, room);

            if (queuedDrain > 0.05f)
            {
                ActiveCrashes.Add(new PendingCrash
                {
                    DelayHoursLeft = CrashDelayInGameHours,
                    DrainLeft = queuedDrain,
                    StartedLogging = false
                });
            }

            float localHour = Sun.sun ? Sun.sun.localTime : 0f;
            float targetHour = (localHour + CrashDelayInGameHours) % 24f;
            Plugin.Log?.LogInfo(
                $"[SpicedSherry] Sip consumed at {localHour:F2}h -> hydration +{HydrationPerSip}, alcohol +{AlcoholPerSip} " +
                $"(now {PlayerNeeds.alcohol:F1}), wakefulness +{ImmediateEnergyPerSip} (now {PlayerNeeds.sleep:F1}); " +
                $"delayed crash (-{queuedDrain:F1} sleep) scheduled for ~{targetHour:F2}h (active stack={ActiveCrashes.Count}, totalQueued={GetTotalQueuedDrain():F1}/{MaxTotalQueuedCrashDrain:F0}).");
        }

        internal static void TickCrashes()
        {
            if (ActiveCrashes.Count == 0)
                return;

            if (!GameState.playing || GameState.recovering || Sun.sun == null || Sun.SunPaused())
                return;

            // Sleeping in a tavern inn fully restores the player — clear any lingering sherry crash cleanly.
            if (GameState.sleepingInTavern)
            {
                ActiveCrashes.Clear();
                return;
            }

            // Monotonic delta in in-game hours: immune to midnight rollover, longitude jumps, and scales 9x during sleep.
            float dtHours = Time.deltaTime * Sun.sun.timescale;
            if (dtHours <= 0f || float.IsNaN(dtHours) || float.IsInfinity(dtHours))
                return;

            float drainRatePerHour = CrashSleepDrainPerSip / CrashDrainDurationHours;

            for (int i = ActiveCrashes.Count - 1; i >= 0; i--)
            {
                PendingCrash entry = ActiveCrashes[i];
                float remainingStepHours = dtHours;

                if (entry.DelayHoursLeft > 0f)
                {
                    entry.DelayHoursLeft -= remainingStepHours;
                    if (entry.DelayHoursLeft > 0f)
                    {
                        ActiveCrashes[i] = entry;
                        continue;
                    }

                    remainingStepHours = -entry.DelayHoursLeft;
                    entry.DelayHoursLeft = 0f;
                }

                if (!entry.StartedLogging)
                {
                    entry.StartedLogging = true;
                    Plugin.Log?.LogInfo(
                        $"[SpicedSherry] Delayed fatigue crash triggered at {(Sun.sun ? Sun.sun.localTime : 0f):F2}h " +
                        $"(draining -{entry.DrainLeft:F1} sleep over ~{CrashDrainDurationHours:F2} in-game h; current sleep={PlayerNeeds.sleep:F1}).");
                }

                float drainStep = Mathf.Min(entry.DrainLeft, drainRatePerHour * Mathf.Max(remainingStepHours, 0f));
                if (drainStep > 0f)
                {
                    // While sleeping in a hammock/bed, the crash still burns off gently without waking/locking the player.
                    float appliedDrain = GameState.sleeping ? drainStep * 0.35f : drainStep;
                    if (!float.IsNaN(PlayerNeeds.sleep))
                    {
                        PlayerNeeds.sleep = Mathf.Max(0f, PlayerNeeds.sleep - appliedDrain);
                    }
                    entry.DrainLeft -= drainStep;
                }

                if (entry.DrainLeft <= 0.01f)
                {
                    ActiveCrashes.RemoveAt(i);
                    if (ActiveCrashes.Count == 0)
                    {
                        Plugin.Log?.LogInfo($"[SpicedSherry] Delayed fatigue crash finished (sleep={PlayerNeeds.sleep:F1}).");
                    }
                }
                else
                {
                    ActiveCrashes[i] = entry;
                }
            }
        }

        internal static void SaveToModData()
        {
            if (GameState.modData == null)
                return;

            if (ActiveCrashes.Count == 0)
            {
                GameState.modData.Remove(ModDataCrashKey);
                return;
            }

            var sb = new StringBuilder();
            for (int i = 0; i < ActiveCrashes.Count; i++)
            {
                if (i > 0) sb.Append(';');
                sb.Append(ActiveCrashes[i].DelayHoursLeft.ToString("R", CultureInfo.InvariantCulture));
                sb.Append(':');
                sb.Append(ActiveCrashes[i].DrainLeft.ToString("R", CultureInfo.InvariantCulture));
            }
            GameState.modData[ModDataCrashKey] = sb.ToString();
        }

        internal static void LoadFromModData()
        {
            ActiveCrashes.Clear();
            EnsureRunnerAttached();

            if (GameState.modData == null || !GameState.modData.TryGetValue(ModDataCrashKey, out string raw) || string.IsNullOrWhiteSpace(raw))
                return;

            try
            {
                string[] parts = raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                float total = 0f;
                for (int i = 0; i < parts.Length; i++)
                {
                    string[] pair = parts[i].Split(':');
                    if (pair.Length != 2) continue;

                    if (float.TryParse(pair[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float delay) &&
                        float.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float drain) &&
                        drain > 0.01f)
                    {
                        float clampedDrain = Mathf.Min(drain, Mathf.Max(0f, MaxTotalQueuedCrashDrain - total));
                        if (clampedDrain <= 0.01f) break;

                        ActiveCrashes.Add(new PendingCrash
                        {
                            DelayHoursLeft = Mathf.Clamp(delay, 0f, CrashDelayInGameHours * 2f),
                            DrainLeft = clampedDrain,
                            StartedLogging = delay <= 0f
                        });
                        total += clampedDrain;
                    }
                }

                if (ActiveCrashes.Count > 0)
                {
                    Plugin.Log?.LogInfo($"[SpicedSherry] Restored {ActiveCrashes.Count} pending crash timer(s) from save (total drain={total:F1}).");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[SpicedSherry] Failed to parse saved crash timers (clearing safely): {ex.Message}");
                ActiveCrashes.Clear();
            }
        }

        private static float GetTotalQueuedDrain()
        {
            float sum = 0f;
            for (int i = 0; i < ActiveCrashes.Count; i++)
                sum += ActiveCrashes[i].DrainLeft;
            return sum;
        }

        private sealed class SpicedSherryCrashRunner : MonoBehaviour
        {
            private void Update()
            {
                TickCrashes();
            }
        }

        // =====================================================================
        // Harmony Patches: Liquids, ShipItemBottle.Drink, ItemRigidbody.UpdateMass, TavernRumorsDude
        // =====================================================================
        [HarmonyPatch(typeof(Liquids))]
        internal static class LiquidsPatches
        {
            [HarmonyPostfix]
            [HarmonyPatch("GetLiquidName")]
            private static void GetLiquidNamePostfix(float liquidIndexAsAmount, ref string __result)
            {
                if (Mathf.RoundToInt(liquidIndexAsAmount) == CustomGoodsRegistry.SpicedSherryLiquidId)
                    __result = "spiced sherry";
            }

            [HarmonyPostfix]
            [HarmonyPatch("GetLiquidHydration")]
            private static void GetLiquidHydrationPostfix(float liquidIndexAsAmount, ref int __result)
            {
                if (Mathf.RoundToInt(liquidIndexAsAmount) == CustomGoodsRegistry.SpicedSherryLiquidId)
                    __result = HydrationPerSip;
            }

            [HarmonyPostfix]
            [HarmonyPatch("GetLiquidAlcohol")]
            private static void GetLiquidAlcoholPostfix(float liquidIndexAsAmount, ref int __result)
            {
                if (Mathf.RoundToInt(liquidIndexAsAmount) == CustomGoodsRegistry.SpicedSherryLiquidId)
                    __result = AlcoholPerSip;
            }

            [HarmonyPostfix]
            [HarmonyPatch("GetLiquidEnergy")]
            private static void GetLiquidEnergyPostfix(float liquidIndexAsAmount, ref int __result)
            {
                if (Mathf.RoundToInt(liquidIndexAsAmount) == CustomGoodsRegistry.SpicedSherryLiquidId)
                    __result = ImmediateEnergyPerSip;
            }
        }

        [HarmonyPatch(typeof(ShipItemBottle), "Drink")]
        internal static class ShipItemBottleDrinkPatch
        {
            private static void Prefix(ShipItemBottle __instance, out bool __state)
            {
                // Capture BEFORE Drink() decrements health and possibly calls EmptyBottle() (which zeroes amount on the final sip!)
                __state = __instance != null &&
                          __instance.health > 0f &&
                          Mathf.RoundToInt(__instance.amount) == CustomGoodsRegistry.SpicedSherryLiquidId;
            }

            private static void Postfix(bool __state)
            {
                if (__state)
                    RecordSip();
            }
        }

        [HarmonyPatch(typeof(ItemRigidbody), "UpdateMass")]
        internal static class RetailBottleMassPatch
        {
            private static void Postfix(ItemRigidbody __instance, ShipItem ___item, Rigidbody ___rigidbody)
            {
                if (!__instance || !___item || !___rigidbody)
                    return;

                var saveable = ___item.GetComponent<SaveablePrefab>();
                if (!saveable || saveable.prefabIndex != CustomGoodsRegistry.SpicedSherryBottlePrefabIndex)
                    return;

                var bottle = ___item.GetComponent<ShipItemBottle>();
                float cap = bottle ? Mathf.Max(1f, bottle.GetCapacity()) : CustomGoodsRegistry.BottleCapacity;
                float fillRatio = Mathf.Clamp01(___item.health / cap);

                // Exact 2.50 lbs when full (7/7), 0.75 lbs when empty (0/7), decreasing smoothly per sip
                ___rigidbody.mass = CustomGoodsRegistry.BottleEmptyMass + fillRatio * CustomGoodsRegistry.BottleLiquidFullMass;
            }
        }

        [HarmonyPatch(typeof(TavernRumorsDude), "ClickDrinkButton")]
        internal static class TavernRumorsSherryQualityPatch
        {
            private static void Prefix(ShipItemBottle ___currentDrink)
            {
                givingSpicedSherryToRumorsDude =
                    ___currentDrink != null &&
                    Mathf.RoundToInt(___currentDrink.amount) == CustomGoodsRegistry.SpicedSherryLiquidId;
            }

            private static void Finalizer()
            {
                givingSpicedSherryToRumorsDude = false;
            }
        }

        [HarmonyPatch(typeof(PortRumors), "GenerateRumorText")]
        internal static class PortRumorsSherryTierPatch
        {
            private static void Prefix(ref int level)
            {
                // Vanilla only sets level=2 for liquidIndex < 5 (wine/rum/coco wine); give Spiced Sherry the same premium tier!
                if (givingSpicedSherryToRumorsDude && level < 2)
                    level = 2;
            }
        }
    }
}
