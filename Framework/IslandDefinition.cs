using System;

namespace TheTartessianIsles.Framework
{
    /// <summary>
    /// Pure declarative definition of a Tartessian Isles island and its port economy/lore.
    /// Consumed by <see cref="TartessianIslandManager"/> and all <see cref="IPortSystemBuilder"/> modules.
    /// </summary>
    public sealed class IslandDefinition
    {
        /// <summary>Stable internal identifier (snake_case, e.g. "puerto_monteblanco").</summary>
        public string Id { get; set; }

        /// <summary>In-game display name shown in port UI, ledgers, missions, and tavern rumors.</summary>
        public string DisplayName { get; set; }

        /// <summary>Root prefab asset name inside the 'tartessian_isles' AssetBundle.</summary>
        public string BundlePrefabName { get; set; }

        /// <summary>Base globe latitude in degrees North (Sailwind: Z = (lat - 36) * 9000).</summary>
        public float Latitude { get; set; }

        /// <summary>Base globe longitude in degrees East (negative = West; Sailwind: X = lon * 9000).</summary>
        public float Longitude { get; set; }

        /// <summary>
        /// Vanilla Sailwind region governing currency, reputation gating, mission pricing, and trader routes:
        /// <see cref="PortRegion.medi"/> (Aestrin Crowns) for Spain/Greece,
        /// <see cref="PortRegion.alankh"/> (Al'Ankh Lions) for Maghreb.
        /// </summary>
        public PortRegion Region { get; set; }

        /// <summary>Matching vanilla currency enum for this island's <see cref="Region"/>.</summary>
        public Currency Currency => (Currency)Region;

        /// <summary>Whether this island operates a shipwright / sail customization shipyard.</summary>
        public bool HasShipyard { get; set; }

        /// <summary>Whether this port acts as the regional hub port (Port.hubPort).</summary>
        public bool IsHubPort { get; set; }

        /// <summary>
        /// Preferred deterministic slot in <see cref="Refs.islands"/> (43..99, avoiding vanilla 0..42).
        /// If another mod already occupies this slot, the allocator falls back to the next free index.
        /// </summary>
        public int PreferredIslandIndex { get; set; }

        /// <summary>
        /// Preferred deterministic slot in <see cref="Port.ports"/> (34..99, avoiding vanilla 0..33).
        /// Keeping deterministic slots ensures save-game stability across sessions and updates.
        /// </summary>
        public int PreferredPortIndex { get; set; }

        /// <summary>Regular locally produced export goods (abundant supply / lower local buy price).</summary>
        public string[] ExportGoods { get; set; } = Array.Empty<string>();

        /// <summary>Moderate locally produced export goods (mid supply / average buy price, e.g. pork &amp; strait fish).</summary>
        public string[] ModerateExportGoods { get; set; } = Array.Empty<string>();

        /// <summary>Scarce / high-value specialty export goods (low production &amp; capped supply).</summary>
        public string[] RareExportGoods { get; set; } = Array.Empty<string>();

        /// <summary>High-demand imported goods (strong negative production / high local sell price &amp; mission demand).</summary>
        public string[] ImportGoods { get; set; } = Array.Empty<string>();

        /// <summary>Moderate-demand imported goods (mid negative production / steady return-trip trade demand).</summary>
        public string[] ModerateImportGoods { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Island-specific tavern rumors (~90-140 ASCII chars, auto-wrapped to 33 cols by TavernRumorsDude).
        /// </summary>
        public string[] SpecialRumors { get; set; } = Array.Empty<string>();

        /// <summary>Resolves <see cref="ExportGoods"/> names into verified Sailwind good indices.</summary>
        public int[] GetExportGoodIndices() => TartessianIslandsCatalog.ResolveGoodIndices(ExportGoods);

        /// <summary>Resolves <see cref="ModerateExportGoods"/> names into verified Sailwind good indices.</summary>
        public int[] GetModerateExportGoodIndices() => TartessianIslandsCatalog.ResolveGoodIndices(ModerateExportGoods);

        /// <summary>Resolves <see cref="RareExportGoods"/> names into verified Sailwind good indices.</summary>
        public int[] GetRareExportGoodIndices() => TartessianIslandsCatalog.ResolveGoodIndices(RareExportGoods);

        /// <summary>Resolves <see cref="ImportGoods"/> names into verified Sailwind good indices.</summary>
        public int[] GetImportGoodIndices() => TartessianIslandsCatalog.ResolveGoodIndices(ImportGoods);

        /// <summary>Resolves <see cref="ModerateImportGoods"/> names into verified Sailwind good indices.</summary>
        public int[] GetModerateImportGoodIndices() => TartessianIslandsCatalog.ResolveGoodIndices(ModerateImportGoods);
    }
}
