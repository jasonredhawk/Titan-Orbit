using TitanOrbit.Core;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server bootstrap pass that adds <see cref="PlanetGrowthState"/> to any planet ghost missing it.
    /// Runs before population growth and gem deposit so fractional population math has storage.
    /// World: ServerSimulation. Group: SimulationSystemGroup, before PlanetPopulationGrowthSystem.
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(PlanetPopulationGrowthSystem))]
    [UpdateBefore(typeof(GemDepositSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    public partial struct PlanetEnsureComponentsSystem : ISystem
    {
        public void OnUpdate(ref SystemState state)
        {
            // [ECS/DOTS] ECB defers structural changes until after the query loop.
            var ecb = new EntityCommandBuffer(Unity.Collections.Allocator.Temp);

            foreach (var (planet, entity) in SystemAPI.Query<RefRO<PlanetState>>()
                         .WithAll<PlanetTag>()
                         .WithNone<PlanetGrowthState>()
                         .WithEntityAccess())
            {
                ecb.AddComponent(entity, new PlanetGrowthState
                {
                    FractionalPopulation = math.max(0f, planet.ValueRO.Population),
                });
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }
    }

    /// <summary>
    /// Server-authoritative passive population growth on planets toward level-based caps.
    /// Rate is a fixed fraction of the effective max (empty → full in
    /// <see cref="PlanetPopulationMath.FullRefillSeconds"/>). Uses fractional accumulator in
    /// <see cref="PlanetGrowthState"/> for smooth growth; replicates integer
    /// <see cref="PlanetState.Population"/> to clients. Stops while an enemy ship is in the orbit
    /// ring, and for <see cref="PlanetPopulationMath.PopulationGrowthPauseAfterAttackSeconds"/> after
    /// the last enemy leaves or the last hostile troops land. Runs after people transport sim updates
    /// orbit counts.
    /// World: ServerSimulation.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(PeopleTransportSimulationSystem))]
    [UpdateAfter(typeof(PlanetConnectionGraphSystem))]
    public partial struct PlanetPopulationGrowthSystem : ISystem
    {
        public void OnUpdate(ref SystemState state)
        {
            // --- Timestep ---
            float dt = SystemAPI.Time.DeltaTime;
            float now = (float)SystemAPI.Time.ElapsedTime;

            // --- Who is in orbit where ---
            // Planet id → one bit per team with a living ship in that ring.
            var teamsInOrbit = new NativeHashMap<int, int>(16, Allocator.Temp);
            foreach (var (ship, orbit) in SystemAPI
                         .Query<RefRO<ShipState>, RefRO<ShipOrbitState>>()
                         .WithAll<ShipTag>())
            {
                int planetId = orbit.ValueRO.OrbitPlanetId;
                if (!orbit.ValueRO.InOrbitRing || planetId == 0 ||
                    ship.ValueRO.IsDead || ship.ValueRO.AwaitingTeamSelection)
                    continue;
                teamsInOrbit.TryGetValue(planetId, out int teams);
                teamsInOrbit[planetId] = teams | TeamElimination.Bit(ship.ValueRO.Team);
            }

            foreach (var (planetState, growthState, transform) in SystemAPI
                         .Query<RefRW<PlanetState>, RefRW<PlanetGrowthState>, RefRO<LocalTransform>>()
                         .WithAll<PlanetTag>())
            {
                ref var planet = ref planetState.ValueRW;
                ref var growth = ref growthState.ValueRW;

                // [TITAN-ORBIT] Max population scales with planet visual size and upgrade level.
                // ConnectionBonusFraction is 20% of base per incident link, including lone edges.
                // Shared helper keeps server growth and planet world labels on the same formula.
                float planetSize = math.max(0.5f, transform.ValueRO.Scale);
                int maxPop = PlanetPopulationMath.GetEffectiveMaxPopulation(
                    planetSize, planet.PlanetLevel, growth.ConnectionBonusFraction);
                float maxPopF = maxPop;

                SyncFractionalPopulation(ref planet, ref growth);

                // --- At cap — snap and skip growth ---
                if (growth.FractionalPopulation >= maxPopF - 0.0001f)
                {
                    growth.FractionalPopulation = maxPopF;
                    planet.Population = maxPop;
                    continue;
                }

                // [TITAN-ORBIT] No growth while an enemy is in orbit. The cooldown restarts every tick
                // they stay, so it only counts down once the ring is clear.
                if (teamsInOrbit.TryGetValue(planet.PlanetId, out int teamsHere) &&
                    HasEnemy(teamsHere, planet.Ownership))
                {
                    growth.LastEnemyInOrbitServerTime = now;
                    continue;
                }

                float quietSince = math.max(
                    growth.LastHostilePopulationImpactServerTime, growth.LastEnemyInOrbitServerTime);
                if (now < quietSince + PlanetPopulationMath.PopulationGrowthPauseAfterAttackSeconds)
                    continue;

                // [TITAN-ORBIT] Rate from effective max (bonus already baked into maxPop) — do not
                // multiply by (1+bonus) again, or territory planets would refill faster than FullRefillSeconds.
                float rate = PlanetPopulationMath.GetGrowthRatePerSecond(maxPop);
                if (rate <= 0f)
                    continue;

                growth.FractionalPopulation = math.min(maxPopF, growth.FractionalPopulation + rate * dt);
                planet.Population = PlanetPopulationMath.FractionalToDisplayPopulation(growth.FractionalPopulation, maxPop);
            }

            teamsInOrbit.Dispose();
        }

        /// <summary>
        /// True when any team in <paramref name="teams"/> is an enemy of the planet's owner. Every
        /// team is an enemy of an unowned planet. A team with a truce is not an enemy, because it
        /// cannot land troops there.
        /// </summary>
        /// <param name="teams">One <see cref="TeamElimination.Bit"/> per team in the orbit ring.</param>
        /// <param name="owner">Team that owns the planet, or None.</param>
        static bool HasEnemy(int teams, TeamId owner)
        {
            int others = teams & ~TeamElimination.Bit(owner);
            if (others == 0)
                return false;
            for (TeamId team = TeamId.TeamA; team <= TeamId.TeamE; team++)
            {
                if ((others & TeamElimination.Bit(team)) != 0 && !TeamTruces.AtPeaceOnServer(team, owner))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Reconciles fractional accumulator when replicated integer Population was changed externally.
        /// </summary>
        static void SyncFractionalPopulation(ref PlanetState planet, ref PlanetGrowthState growth)
        {
            int rounded = PlanetPopulationMath.FractionalToDisplayPopulation(growth.FractionalPopulation, int.MaxValue);
            if (planet.Population != rounded)
                growth.FractionalPopulation = math.max(0f, planet.Population);
        }
    }
}
