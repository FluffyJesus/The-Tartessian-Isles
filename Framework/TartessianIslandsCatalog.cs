using System;
using System.Collections.Generic;
using TheTartessianIsles.CustomGoods;

namespace TheTartessianIsles.Framework
{
    /// <summary>
    /// Static catalog of all three islands of The Tartessian Isles archipelago,
    /// plus verified mapping between good names in project.md and vanilla Sailwind good indices (1..64).
    /// </summary>
    public static class TartessianIslandsCatalog
    {
        public static readonly IslandDefinition PuertoMonteblanco = new IslandDefinition
        {
            Id = "puerto_monteblanco",
            DisplayName = "Puerto Monteblanco",
            BundlePrefabName = "puerto_monteblanco",
            Latitude = 36.3f,
            Longitude = -6.2f,
            // Spanish/Andalusian hub on the northern shore of the strait -> Mediterranean / Aestrin Crowns
            Region = PortRegion.medi,
            HasShipyard = true,
            IsHubPort = true,
            PreferredIslandIndex = 74,
            PreferredPortIndex = 74,
            ExportGoods = new[]
            {
                "Wine",
                "Spiced Sherry",
                "Cork",
                "Oranges",
                "Iron",
                "Tools",
                "Wool",
                "Books"
            },
            ModerateExportGoods = new[]
            {
                "Pork",
                "Tuna",
                "Seafood",
                "Trout"
            },
            RareExportGoods = new[]
            {
                "Silver",
                "Olive oil"
            },
            ImportGoods = new[]
            {
                "Spices",
                "Silk",
                "Dyes",
                "Saffron",
                "Tea",
                "Lumber",
                "Mead",
                "Marble"
            },
            ModerateImportGoods = new[]
            {
                "Copper",
                "Cheese"
            },
            SpecialRumors = new[]
            {
                "The pale twin peaks of Monte Blanco shine miles out to sea. Keep the mole lighthouse to starboard when entering.",
                "Marsa El-Qamar lies scarce half a degree due south across the strait, hidden behind red cliffs and a chain of reefs.",
                "The harbour magistrate watches silver bullion closely, yet a few quiet crates always slip onto outbound ships.",
                "Sail a degree and a half east-southeast for Ormos Petras. They pay handsomely for iron tools and barrels of wine.",
                "Our master shipwrights on the west quay can rig anything from a swift felucca to a three-masted polacre xebec."
            }
        };

        public static readonly IslandDefinition MarsaElQamar = new IslandDefinition
        {
            Id = "marsa_el_qamar",
            DisplayName = "Marsa El-Qamar",
            BundlePrefabName = "marsa_el_qamar",
            Latitude = 35.8f,
            Longitude = -6.2f,
            // Maghreb / Berber corsair lagoon on the southern shore (2.8 deg north of Oasis) -> Al'Ankh Lions
            Region = PortRegion.alankh,
            HasShipyard = false,
            IsHubPort = false,
            PreferredIslandIndex = 75,
            PreferredPortIndex = 75,
            ExportGoods = new[]
            {
                "Spices",
                "Silk",
                "Dyes",
                "Salt",
                "Dates",
                "Leather"
            },
            RareExportGoods = new[]
            {
                "Saffron"
            },
            ImportGoods = new[]
            {
                "Olive oil",
                "Iron",
                "Tools",
                "Lumber",
                "Logs",
                "Wine",
                "Silver"
            },
            ModerateImportGoods = new[]
            {
                "Copper",
                "Tea"
            },
            SpecialRumors = new[]
            {
                "Watch the low reefs off our lagoon mouth! Line up the white watchtower on the kasbah cliff before turning inside.",
                "Merchants from Oasis bring desert saffron and spices here by the pack-load. Silver and timber fetch top Lions.",
                "Puerto Monteblanco sits half a degree due north—you can spot Monte Blanco's white ridge on any clear morning.",
                "The fishermen east in Ormos Petras are always short of salt for their catch, and their olive oil sells dear here.",
                "They call this lagoon the Moon Harbor—home berth of the great xebec Harun al-Rashid when she rests from the sea."
            }
        };

        public static readonly IslandDefinition OrmosPetras = new IslandDefinition
        {
            Id = "ormos_petras",
            DisplayName = "Ormos Petras",
            BundlePrefabName = "ormos_petras",
            Latitude = 35.8f,
            Longitude = -4.7f,
            // Aegean-style Greek cliff cove 1.5 deg east of the strait -> Mediterranean / Aestrin Crowns
            Region = PortRegion.medi,
            HasShipyard = false,
            IsHubPort = false,
            PreferredIslandIndex = 76,
            PreferredPortIndex = 76,
            ExportGoods = new[]
            {
                "Olive oil",
                "Seafood",
                "Tuna",
                "Goat cheese",
                "Wool"
            },
            RareExportGoods = new[]
            {
                "Marble",
                "Sculptures"
            },
            ImportGoods = new[]
            {
                "Salt",
                "Tools",
                "Nails",
                "Grain",
                "Spices",
                "Cork"
            },
            ModerateImportGoods = new[]
            {
                "Copper",
                "Mead"
            },
            SpecialRumors = new[]
            {
                "Never approach Ormos Petras from the north or east—nothing there but sheer grey cliffs. Slip into the southwest cleft.",
                "Look for the old stone windmill turning above the olive plateau; when its sails face you, the cove mouth lies below.",
                "Our boats haul tuna all week, yet without salt from Marsa El-Qamar half the catch would spoil before market.",
                "Masons up on the ridge cut fine white marble and carved stone. Puerto Monteblanco's builders buy every crate we ship.",
                "Shorten sail before you enter our narrow gorge—there is deep water at the quay, but little room for a careless turn."
            }
        };

        /// <summary>All three islands of The Tartessian Isles in canonical spawn order.</summary>
        public static readonly IReadOnlyList<IslandDefinition> All = new[]
        {
            PuertoMonteblanco,
            MarsaElQamar,
            OrmosPetras
        };

        // Verified against SailwindAssets/ExportedProject/Assets/GameObject/*.prefab and PrefabsDirectory.GoodToItemIndex:
        // itemIndex = (goodIndex > 30) ? goodIndex + 170 : goodIndex.
        private static readonly Dictionary<string, int> KnownVanillaGoodIndices =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["Dates"] = 2,          // prefab 2:   "2 crate dates (good)"
                ["Tea"] = 5,            // prefab 5:   "5 crate tea (good)"
                ["Tuna"] = 6,           // prefab 6:   "6 crate tuna (A)"
                ["Cheese"] = 7,         // prefab 7:   "7 crate cheese (good)"
                ["Goat cheese"] = 8,    // prefab 8:   "8 crate goat cheese (good)"
                ["Wine"] = 13,          // prefab 13:  "13 barrel wine"
                ["Pork"] = 16,          // prefab 16:  "16 crate pork"
                ["Trout"] = 18,         // prefab 18:  "18 crate trout (M)"
                ["Iron"] = 21,          // prefab 21:  "21 crate iron"
                ["Copper"] = 23,        // prefab 23:  "23 crate copper"
                ["Spices"] = 24,        // prefab 24:  "24 barrel spices"
                ["Grain"] = 25,         // prefab 25:  "25 crate grain"
                ["Seafood"] = 27,       // prefab 27:  "27 crate seafood"
                ["Silk"] = 28,          // prefab 28:  "28 crate silk"
                ["Books"] = 30,         // prefab 30:  "30 crate books"
                ["Tools"] = 33,         // prefab 203: "203 (33) tools"
                ["Sculptures"] = 34,    // prefab 204: "204 (34) crate sculptures"
                ["Logs"] = 35,          // prefab 205: "205 (35) logs"
                ["Mead"] = 36,          // prefab 206: "206 (36) barrel mead"
                ["Oranges"] = 43,       // prefab 213: "213 (43) crate oranges"
                ["Lumber"] = 47,        // prefab 217: "217 (47) lumber"
                ["Nails"] = 48,         // prefab 218: "218 (48) nails"
                ["Leather"] = 49,       // prefab 219: "219 (49) leather"
                ["Wool"] = 52,          // prefab 222: "222 (52) wool"
                ["Olive oil"] = 53,     // prefab 223: "223 (53) olive oil"
                ["Marble"] = 55,        // prefab 225: "225 (55) marble"
                ["Silver"] = 56,        // prefab 226: "226 (56) silver"
                ["Dyes"] = 60,          // prefab 230: "230 (60) dyes"
                ["Salt"] = 63,          // prefab 233: "233 (63) salt"
                ["Saffron"] = 64,       // prefab 234: "234 (64) saffron" (note: uniqueOriginPort=33 unlocked by PortRegistryPatches)
                // Custom Tartessian Isles wholesale goods (CustomGoodsRegistry)
                ["Spiced Sherry"] = CustomGoodsRegistry.SpicedSherryGoodIndex, // prefab 235: "235 (65) barrel spiced sherry"
                ["Cork"] = CustomGoodsRegistry.CorkGoodIndex                   // prefab 236: "236 (66) bale cork"
            };

        /// <summary>Finds an island definition by its <see cref="IslandDefinition.Id"/> or <see cref="IslandDefinition.BundlePrefabName"/>.</summary>
        public static IslandDefinition FindById(string idOrPrefabName)
        {
            if (string.IsNullOrWhiteSpace(idOrPrefabName)) return null;
            string key = idOrPrefabName.Trim();
            for (int i = 0; i < All.Count; i++)
            {
                var def = All[i];
                if (string.Equals(def.Id, key, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(def.BundlePrefabName, key, StringComparison.OrdinalIgnoreCase))
                {
                    return def;
                }
            }
            return null;
        }

        /// <summary>
        /// Resolves a good name (e.g. "Olive oil", "Wine", "Saffron") into Sailwind's goodIndex (1..64).
        /// Uses verified static lookup first, falling back to <see cref="PrefabsDirectory.instance"/> at runtime.
        /// </summary>
        public static bool TryResolveGoodIndex(string goodName, out int goodIndex)
        {
            goodIndex = 0;
            if (string.IsNullOrWhiteSpace(goodName)) return false;

            string clean = goodName.Trim();
            if (KnownVanillaGoodIndices.TryGetValue(clean, out goodIndex))
                return true;

            if (PrefabsDirectory.instance != null)
            {
                int goodLimit = Math.Max(Refs.goodCount, CustomGoodsRegistry.TotalGoodCount);
                for (int i = 1; i < goodLimit; i++)
                {
                    var item = PrefabsDirectory.instance.GetGood(i);
                    if (item != null && string.Equals(item.name, clean, StringComparison.OrdinalIgnoreCase))
                    {
                        goodIndex = i;
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Resolves a good name into Sailwind's <see cref="PrefabsDirectory.directory"/> prefabIndex.
        /// </summary>
        public static bool TryResolvePrefabIndex(string goodName, out int prefabIndex)
        {
            if (TryResolveGoodIndex(goodName, out int goodIndex))
            {
                prefabIndex = PrefabsDirectory.GoodToItemIndex(goodIndex);
                return true;
            }
            prefabIndex = 0;
            return false;
        }

        /// <summary> Resolves an array of good names into unique valid Sailwind good indices (1..64). </summary>
        public static int[] ResolveGoodIndices(string[] goodNames)
        {
            if (goodNames == null || goodNames.Length == 0)
                return Array.Empty<int>();

            var result = new List<int>(goodNames.Length);
            for (int i = 0; i < goodNames.Length; i++)
            {
                if (TryResolveGoodIndex(goodNames[i], out int idx) && !result.Contains(idx))
                    result.Add(idx);
                else if (!string.IsNullOrWhiteSpace(goodNames[i]))
                    Plugin.Log?.LogWarning($"[TartessianCatalog] Could not resolve vanilla good name '{goodNames[i]}'.");
            }
            return result.ToArray();
        }
    }
}
