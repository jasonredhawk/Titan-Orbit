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

        /// <summary>
        /// Gems this player gave that teammates used, minus gifts this player used themselves. Swapping
        /// gems back and forth stays at 0. Below 0 for someone who got more than they gave.
        /// </summary>
        public float GemsGifted;

        /// <summary>
        /// Part of a gem this giver has not scored yet. Gifts are used in uneven bites, and only
        /// whole gems score, so the leftover waits here for the next bite. Server only.
        /// </summary>
        public float SharedRemainder;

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

        /// <summary>
        /// Most gems unloaded in one continuous moon deposit this match.
        /// The metronome still moves one chunk per beat; this is the sum of
        /// those beats for a single sit-down (emptying the hold is one haul).
        /// </summary>
        public int LargestDeposit;

        /// <summary>
        /// Gems moved so far in the deposit that has not ended yet.
        /// Server only — not copied onto the honor roster. Reset to 0 when the
        /// ship thrusts, toggles deposit off, leaves the moon, dies, or runs dry.
        /// </summary>
        public float OpenHaulGems;

        /// <summary>Enemy troops drained on unloads that did not capture the planet.</summary>
        public int TroopsStolen;

        /// <summary>Hull health removed from enemy ships by ramming.</summary>
        public float RamDamage;
    }
}
