using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [NETCODE] Match-long cumulative scores on each ship ghost. Ghost — a networked entity
    /// replica replicated to all clients. Written only by the server; clients read these for
    /// minimap top-of-team badges (killer / miner / transporter) and future scoreboards.
    /// <para>
    /// [TITAN-ORBIT] Stats do not reset on death/respawn — they accumulate for the whole match.
    /// Baked on the ship ghost via <see cref="Authoring.StarshipGhostAuthoring"/> so GhostFields
    /// register for replication (runtime-only AddComponent would not ghost).
    /// </para>
    /// </summary>
    public struct ShipMatchStats : IComponentData
    {
        /// <summary>
        /// [TITAN-ORBIT] Ships this player destroyed (enemy deaths credited from last damager).
        /// </summary>
        [GhostField] public int Kills;

        /// <summary>
        /// [TITAN-ORBIT] Integer floor of gems successfully deposited to planets this match.
        /// Live cargo hold is <see cref="ShipState.CurrentGems"/> — this is the cumulative score.
        /// </summary>
        [GhostField] public int GemsDeposited;

        /// <summary>
        /// [TITAN-ORBIT] People successfully delivered via unload transports this match.
        /// Live hold is <see cref="ShipState.CurrentPeople"/> — this is the cumulative count.
        /// </summary>
        [GhostField] public int PeopleDelivered;

        /// <summary>
        /// [TITAN-ORBIT] Gems this player gave away that a teammate then banked or spent, minus the
        /// gifts this player used. The team's highest number above 0 holds the Quartermaster command
        /// seat. Below 0 for someone who got more than they gave, so clamp it before showing it.
        /// </summary>
        [GhostField] public int GemsShared;

        /// <summary>
        /// [TITAN-ORBIT] Authoritative match score. Each deposited gem adds 2, each delivered troop adds 5.
        /// An enemy kill pays the killer half of this value and leaves the victim with that same half
        /// (integer division; a leftover odd point is dropped). Counters above are not cut on death —
        /// top killer / miner / transporter still use kill, gem, and troop counts.
        /// </summary>
        [GhostField] public int Score;
    }
}
