using System;
using System.Collections.Generic;
using HarmonyLib;
using TheTartessianIsles.Framework;
using UnityEngine;

namespace TheTartessianIsles.CustomGoods
{
    /// <summary>
    /// Configures world-wide vanilla port demand (<see cref="IslandMarket.production"/> and
    /// <see cref="IslandEconomy.baseDemand"/>) for <b>Spiced Sherry</b> (good 65) and <b>Cork</b> (good 66)
    /// BEFORE <see cref="IslandMarket"/> preheat executes.
    /// <para>
    /// Calibrated directly against Sailwind's verified <c>DebugMarketTracker</c> (<c>goodsAmountSoftCap=100</c>,
    /// <c>positivePriceMult=0.38</c>, <c>negativePriceMult=1.68</c>) and <c>CurrencyMarket</c> rates
    /// (Al'Ankh 0.22, Emerald 1.90, Medi 0.50).
    /// </para>
    /// </summary>
    public static class WorldDemandPatcher
    {
        private struct PortGoodDemand
        {
            public readonly float SpicedSherryProduction;
            public readonly float CorkProduction;
            public readonly int SpicedSherryBaseDemand;
            public readonly int CorkBaseDemand;

            public PortGoodDemand(float sherryProd, float corkProd, int sherryDemand, int corkDemand)
            {
                SpicedSherryProduction = sherryProd;
                CorkProduction = corkProd;
                SpicedSherryBaseDemand = sherryDemand;
                CorkBaseDemand = corkDemand;
            }
        }

        // Verified vanilla Port.portIndex values from the ocean.unity:
        //   Al'Ankh: 0=Gold Rock City (hub, cap 100), 1=Al'Nilem (50), 2=Neverdin (50), 3=Albacore Town (50)
        //   Emerald: 9=Dragon Cliffs (hub, cap 100), 11=Crab Beach (50)
        //   Medi:    15=Fort Aestrin (hub, cap 100), 16=Sunspire (50), 17=Mount Malefic (50), 18=Siren Song (50), 20=Happy Bay (50)
        private static readonly Dictionary<int, PortGoodDemand> VanillaPortOverrides = new Dictionary<int, PortGoodDemand>
        {
            // --- Aestrin (Medi) ---
            // Fort Aestrin (hub, cap=33): Spiced Sherry +65..80% (~670-760 Cr), Cork +80..100% (~880-1000 Cr)
            [15] = new PortGoodDemand(sherryProd: -0.68f, corkProd: -0.95f, sherryDemand: 2, corkDemand: 3),
            // Sunspire (std, cap=16.5): Spiced Sherry +65..80% (~670-760 Cr), Cork neutral
            [16] = new PortGoodDemand(sherryProd: -1.15f, corkProd: -0.25f, sherryDemand: 2, corkDemand: 1),
            // Mount Malefic (std, cap=16.5): wineries/breweries -> Cork +75..95% (~860-960 Cr)
            [17] = new PortGoodDemand(sherryProd: -0.30f, corkProd: -1.70f, sherryDemand: 1, corkDemand: 3),
            // Siren Song (std, cap=16.5): wineries/breweries -> Cork +80..100% (~880-1000 Cr)
            [18] = new PortGoodDemand(sherryProd: -0.30f, corkProd: -1.90f, sherryDemand: 1, corkDemand: 3),
            // Happy Bay (std, cap=16.5): Spiced Sherry +40..50% (~560-620 Cr)
            [20] = new PortGoodDemand(sherryProd: -0.48f, corkProd: -0.25f, sherryDemand: 2, corkDemand: 1),

            // --- Emerald Archipelago ---
            // Dragon Cliffs (hub, cap=33): Spiced Sherry max +80..110% (~750-900 Cr equiv), Cork +45..60%
            [9]  = new PortGoodDemand(sherryProd: -1.15f, corkProd: -0.50f, sherryDemand: 3, corkDemand: 2),
            // Crab Beach (std, cap=16.5): fishing region -> Cork +45..60%
            [11] = new PortGoodDemand(sherryProd: -0.30f, corkProd: -0.68f, sherryDemand: 1, corkDemand: 2),

            // --- Al'Ankh ---
            // Gold Rock City (hub, cap=33): Spiced Sherry low demand (0..+10% after currency fee), Cork mild
            [0]  = new PortGoodDemand(sherryProd: -0.02f, corkProd: -0.20f, sherryDemand: 0, corkDemand: 1),
            // Al'Nilem (std, cap=16.5): Spiced Sherry low demand (0..+10%), Cork mild
            [1]  = new PortGoodDemand(sherryProd: -0.02f, corkProd: -0.20f, sherryDemand: 0, corkDemand: 1),
            // Neverdin (std, cap=16.5): rum barrels & fishing nets -> Cork +55..70% (~300-350 Lions / ~720-860 Cr)
            [2]  = new PortGoodDemand(sherryProd: -0.08f, corkProd: -0.95f, sherryDemand: 0, corkDemand: 2),
            // Albacore Town (std, cap=16.5): fishing nets & barrels -> Cork +50..70% (~290-350 Lions / ~700-840 Cr)
            [3]  = new PortGoodDemand(sherryProd: -0.08f, corkProd: -0.90f, sherryDemand: 0, corkDemand: 2),
        };

        /// <summary>Applies demand settings to every live vanilla <see cref="IslandMarket"/> in the scene.</summary>
        public static void ApplyWorldDemandToAllMarkets()
        {
            IslandMarket[] markets = UnityEngine.Object.FindObjectsOfType<IslandMarket>();
            int updated = 0;

            for (int i = 0; i < markets.Length; i++)
            {
                if (ApplyToMarket(markets[i]))
                    updated++;
            }

            if (updated > 0)
            {
                Plugin.Log?.LogInfo(
                    $"[WorldDemand] Applied Spiced Sherry (good {CustomGoodsRegistry.SpicedSherryGoodIndex}) & " +
                    $"Cork (good {CustomGoodsRegistry.CorkGoodIndex}) demand profiles across {updated} vanilla market(s).");
            }
        }

        /// <summary>
        /// Ensures <paramref name="market"/> has expanded good arrays and writes vanilla demand values into
        /// <c>production[65]</c> and <c>production[66]</c> (leaving Tartessian Isles ports to their own catalog).
        /// </summary>
        public static bool ApplyToMarket(IslandMarket market)
        {
            if (!market) return false;

            CustomGoodsSavePatches.EnsureMarketGoodCapacity(market);

            Port port = market.GetComponent<Port>();
            if (!port) return false;

            // Leave Tartessian Isles ports (and any other mod's custom ports >= 34) to their own builders
            if (port.portIndex < 0 || port.portIndex >= PortRegistryPatches.FirstCustomPortIndex)
                return false;

            PortGoodDemand demand = ResolveDemandForVanillaPort(port);

            market.production[CustomGoodsRegistry.SpicedSherryGoodIndex] = demand.SpicedSherryProduction;
            market.production[CustomGoodsRegistry.CorkGoodIndex] = demand.CorkProduction;

            var econ = market.GetComponent<IslandEconomy>() ?? port.island;
            if (econ)
            {
                CustomGoodsSavePatches.EnsureEconomyGoodCapacity(econ);
                if (econ.baseDemand != null && econ.baseDemand.Length >= CustomGoodsRegistry.TotalGoodCount)
                {
                    econ.baseDemand[CustomGoodsRegistry.SpicedSherryGoodIndex] = demand.SpicedSherryBaseDemand;
                    econ.baseDemand[CustomGoodsRegistry.CorkGoodIndex] = demand.CorkBaseDemand;
                }
            }

            return true;
        }

        private static PortGoodDemand ResolveDemandForVanillaPort(Port port)
        {
            if (VanillaPortOverrides.TryGetValue(port.portIndex, out PortGoodDemand specific))
                return specific;

            // Fallback by region for other vanilla ports (Sanctuary, New Port, Sage Hills, Eastwind, etc.)
            return port.region switch
            {
                PortRegion.alankh => new PortGoodDemand(sherryProd: -0.06f, corkProd: -0.22f, sherryDemand: 0, corkDemand: 1),
                PortRegion.emerald => new PortGoodDemand(sherryProd: -0.35f, corkProd: -0.28f, sherryDemand: 1, corkDemand: 1),
                PortRegion.medi => new PortGoodDemand(sherryProd: -0.30f, corkProd: -0.28f, sherryDemand: 1, corkDemand: 1),
                _ => new PortGoodDemand(sherryProd: -0.25f, corkProd: -0.25f, sherryDemand: 1, corkDemand: 1)
            };
        }

        // =====================================================================
        // Harmony Guard: Ensure arrays & world demand are applied BEFORE IslandMarket.DoPreheat runs!
        // =====================================================================
        [HarmonyPatch(typeof(IslandMarket), "DoPreheat")]
        internal static class IslandMarketDoPreheatPrefixPatch
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            private static void Prefix(IslandMarket __instance)
            {
                if (!__instance) return;
                if (PrefabsDirectory.instance != null && !CustomGoodsRegistry.IsRegistered)
                    CustomGoodsRegistry.EnsureRegistered(PrefabsDirectory.instance);

                CustomGoodsSavePatches.EnsureMarketGoodCapacity(__instance);
                ApplyToMarket(__instance);
            }
        }
    }
}
