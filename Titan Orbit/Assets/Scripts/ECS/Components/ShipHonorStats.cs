using Unity.Entities;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Match-long recognition totals on a ship. Server only — not a ghost field.
    /// Damage and healing change many times a tick; replicating them would dirty
    /// every ship replica for the whole match. The congrats card reads a one-shot
    /// roster RPC instead. Death and respawn leave this component in place.
    /// </summary>
    public struct ShipHonorStats : IComponentData
    {
        /// <summary>Rocks this ship destroyed (most health removed, or the miner who emptied it).</summary>
        public int AsteroidsDestroyed;

        /// <summary>Planets this ship was the siege top contributor for.</summary>
        public int PlanetsCaptured;

        /// <summary>Gem value a teammate scooped from this ship's voluntary cargo dump.</summary>
        public float GemsGifted;

        /// <summary>Hull health this ship actually lost.</summary>
        public float DamageTaken;

        /// <summary>Deaths, including rocks and rams.</summary>
        public int Deaths;

        /// <summary>Hull health removed from enemy ships.</summary>
        public float DamageDealt;

        /// <summary>Health restored on a teammate's hull. Self-heals are not counted.</summary>
        public float HealingDone;

        /// <summary>Gem value mined out of rocks. Separate from gems deposited.</summary>
        public float GemsMined;

        /// <summary>Largest single deposit beat this match.</summary>
        public int LargestDeposit;

        /// <summary>Enemy troops drained on unloads that did not capture the planet.</summary>
        public int TroopsStolen;

        /// <summary>Hull health removed from enemy ships by ramming.</summary>
        public float RamDamage;
    }
}
