namespace TheTartessianIsles.Framework
{
    /// <summary>
    /// Recommended execution order tiers for <see cref="IPortSystemBuilder"/> implementations in src/PortSystems/.
    /// Builders with lower <see cref="IPortSystemBuilder.Order"/> execute first.
    /// </summary>
    public static class PortBuildOrder
    {
        /// <summary>Core Port, IslandEconomy, IslandMarket, IslandMissionOffice, PortRumors, PortDude.</summary>
        public const int CorePort = 100;

        /// <summary>Dock mooring bollards (GPButtonDockMooring) and RecoveryPort setup.</summary>
        public const int Mooring = 200;

        /// <summary>Streetlights, glowing night windows, and lighthouse beacon.</summary>
        public const int Lighting = 300;

        /// <summary>Retail item shops (ShopArea, Shopkeeper, ShopItemSpawner) and currency exchange UI button.</summary>
        public const int Shops = 400;

        /// <summary>Tavern sleep and tavern rumors NPC.</summary>
        public const int Tavern = 450;

        /// <summary>Shipyard zone, edit/release anchors, documents, and shipwright keeper.</summary>
        public const int Shipyard = 500;

        /// <summary>Player house door, interior trigger, and embarker.</summary>
        public const int House = 550;

        /// <summary>Ambient sounds, seagulls, static/breathing town NPCs, and windmill blades.</summary>
        public const int Atmosphere = 600;
    }

    /// <summary>
    /// Pluggable port gameplay builder discovered automatically via reflection by <see cref="TartessianIslandManager"/>.
    /// Drop any non-abstract class implementing this interface into <c>src/PortSystems/</c> and it will run for all spawned islands.
    /// </summary>
    public interface IPortSystemBuilder
    {
        /// <summary>Human-readable builder name for BepInEx logs.</summary>
        string Name { get; }

        /// <summary>Execution priority (ascending: lower values run earlier; see <see cref="PortBuildOrder"/>).</summary>
        int Order { get; }

        /// <summary>Attaches runtime Sailwind gameplay components to the spawned island described by <paramref name="ctx"/>.</summary>
        void Build(PortContext ctx);
    }
}
