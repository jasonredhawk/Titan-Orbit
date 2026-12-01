using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [ECS/DOTS] One row of a player's contributed gem balance — orbit-store currency earned
    /// by depositing gems at moons. The live buffer sits on <see cref="PlayerContributedGemsLedger"/>,
    /// not on a planet, so a captured home or a deposit at another moon cannot zero the total.
    /// Not ghost-replicated. Clients ask via <see cref="RequestContributedGemsCommand"/>.
    /// </summary>
    public struct ContributedGemsElement : IBufferElementData
    {
        // --- Type members ---
        /// <summary>[NETCODE] NetworkId of the player who earned these gems via moon deposits.</summary>
        public int NetworkId;

        /// <summary>[TITAN-ORBIT] Contributed gem balance spendable at any friendly orbit store.</summary>
        public float Amount;
    }

    /// <summary>
    /// [ECS/DOTS] Server-only match ledger of every player's contributed gems.
    /// One entity for the match. Deposits and store purchases all use this buffer,
    /// so the total does not follow which planet the ship is docked at and does not
    /// move when the home world is captured. Planet buffers are only a leftover
    /// from before this ledger existed; <see cref="ContributedGemsLogic"/> folds them in once.
    /// </summary>
    public struct PlayerContributedGemsLedger : IComponentData
    {
        /// <summary>1 after home-planet rows have been copied onto this ledger.</summary>
        public byte Migrated;
    }

    /// <summary>
    /// [ECS/DOTS] Singleton config on a home planet linking it to ship-family ScriptableObject data
    /// for the orbit store UI. Baked or set at map generation for home planets only.
    /// </summary>
    public struct MoonOrbitStoreConfig : IComponentData
    {
        /// <summary>
        /// [ECS/DOTS] Entity holding ship family config (or reference entity from authoring bake).
        /// Orbit store UI reads upgrade branches from this entity's components.
        /// </summary>
        public Entity ShipFamilyEntity;
    }
}
