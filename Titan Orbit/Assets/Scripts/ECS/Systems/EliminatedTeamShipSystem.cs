using TitanOrbit.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server only: when a team loses its capital, every ship it has explodes on the spot.
    /// <para>
    /// [TITAN-ORBIT] <see cref="CaptureSystem"/> marks the team as out, and this runs right after it, so
    /// the fleet dies in the same tick the capital changes hands. Players, AI ships and Titans all go,
    /// also a ship that is landed on a moon. Nobody gets the kill: the fallen capital did it.
    /// </para>
    /// <para>
    /// It keeps looking on later ticks. A player who dropped out before the capital fell can still come
    /// back to a saved ship, and that ship must not fly for a team that is out.
    /// </para>
    /// <para>
    /// This only marks the ships as dead and empties their holds. <see cref="ShipDeathRecordingSystem"/>
    /// runs after it and does the normal death work: troops leave as pods, a Titan frees its place in the
    /// store, and clients get the seed for the explosion. The wreckage then drifts for the rest of the
    /// match (see <c>ShipDeathDebrisDriver</c>).
    /// </para>
    /// The order is safe because death already runs after the people transports:
    /// transports → planet graph → territory → mining → deposit → death.
    /// World: ServerSimulation. Group: SimulationSystemGroup.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(CaptureSystem))]
    [UpdateBefore(typeof(ShipDeathRecordingSystem))]
    public partial struct EliminatedTeamShipSystem : ISystem
    {
        /// <summary>
        /// Most gems one ship's hold breaks into. A full hold in a single gem would be a huge crystal
        /// that only one ship can take.
        /// </summary>
        const int MaxCargoGems = 6;

        /// <summary>Launch strength of the spilled gems, 0 to 1. The ship blew up, so this is a hard throw.</summary>
        const float CargoThrow = 1f;

        /// <summary>Waits for the team roster, which holds the list of teams that are out.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<TeamStateSingleton>();
        }

        /// <summary>Does nothing until the first team is out. After that it is one short pass over the ships.</summary>
        public void OnUpdate(ref SystemState state)
        {
            int outMask = SystemAPI.GetSingleton<TeamStateSingleton>().EliminatedTeamsMask;
            if (outMask == 0)
                return;

            var em = state.EntityManager;
            Entity gemPrefab = SystemAPI.TryGetSingleton<GamePrefabs>(out var prefabs)
                ? prefabs.Gem
                : Entity.Null;
            float gemClock = PlanetGemMoonOrbitClock.GetElapsedSecondsOrFallback(
                em, SystemAPI.Time.ElapsedTime);
            var ecb = new EntityCommandBuffer(Allocator.Temp);

            foreach (var (shipRef, transform, owner, entity) in SystemAPI
                         .Query<RefRW<ShipState>, RefRO<LocalTransform>, RefRO<GhostOwner>>()
                         .WithAll<ShipTag>()
                         .WithEntityAccess())
            {
                ShipState ship = shipRef.ValueRO;
                if (ship.IsEliminated && ship.IsDead)
                    continue;
                if (!TeamElimination.IsOut(outMask, ship.Team))
                    continue;

                // Out of the match either way. A ship that was already waiting to respawn stays dead.
                bool wasAlive = !ship.IsDead;
                float cargo = ship.CurrentGems;
                ship.IsEliminated = true;
                if (wasAlive)
                {
                    ship.IsDead = true;
                    ship.Health = 0f;
                    // Death is only final with an empty hold. The gems go into space below.
                    ship.CurrentGems = 0f;
                }

                shipRef.ValueRW = ship;
                if (!wasAlive)
                    continue;

                // Whoever shot at this ship last did not destroy it. Without this, an old hit would
                // hand out a kill and half of the pilot's score.
                if (em.HasComponent<ShipCombatAttribution>(entity))
                    em.SetComponentData(entity, new ShipCombatAttribution());

                SpillCargo(em, ecb, gemPrefab, entity, transform.ValueRO.Position, cargo,
                    owner.ValueRO.NetworkId, gemClock);
            }

            ecb.Playback(em);
            ecb.Dispose();
        }

        /// <summary>
        /// Throws the hold into space as a few gems, the same way a ship that is shot down loses it. The
        /// teams that are left can race for them.
        /// </summary>
        static void SpillCargo(
            EntityManager em, EntityCommandBuffer ecb, Entity gemPrefab, Entity ship, float3 position,
            float cargo, int networkId, float gemClock)
        {
            if (gemPrefab == Entity.Null || cargo < GemEconomyConstants.MinGemSpawnValue)
                return;

            int count = math.clamp(
                (int)math.floor(cargo / GemEconomyConstants.MinGemSpawnValue), 1, MaxCargoGems);
            float each = cargo / count;
            float hullRadius = ShipGemExpulsion.ResolveSpillHullRadius(em, ship);
            for (int i = 0; i < count; i++)
            {
                // The salt picks the direction and is part of the gem's id, so each gem needs its own.
                uint salt = math.hash(new uint3((uint)ship.Index, (uint)networkId, (uint)i + 1u));
                ShipGemExpulsion.SpawnFromDamage(
                    ecb, gemPrefab, position, each, CargoThrow, salt, gemClock, networkId, hullRadius);
            }
        }
    }
}
