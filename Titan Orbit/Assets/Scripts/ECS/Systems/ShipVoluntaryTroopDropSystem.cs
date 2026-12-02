using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-authoritative hold-X troop drop. While <see cref="ShipInput.WantDropTroops"/>
    /// is set, peels one parked escort every <see cref="PeopleTransportConstants.TroopDropIntervalSeconds"/>
    /// and leaves that sphere in space behind the hull.
    /// <para>
    /// People debit on the peel, so movement mass falls before the pod finishes drifting.
    /// The first eligible tick fires immediately (same Accum prime as the gem dump).
    /// A friendly ship can scoop the pod for
    /// <see cref="PeopleTransportConstants.TroopDropLifetimeSeconds"/>. The pod stays
    /// team-bound for <see cref="PeopleTransportConstants.TroopDropTeamBoundSeconds"/>;
    /// after that an enemy hull in range takes the people as its own troops. Unscooped
    /// pods are then destroyed. The dropper waits
    /// <see cref="PeopleTransportConstants.TroopDropSelfScoopBlockSeconds"/> so it does not
    /// pick its own drop back up by flying through it.
    /// </para>
    /// World: ServerSimulation. Runs after orbit dispatch (seats exist) and before
    /// transport sim (the new sphere drifts on the same tick).
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(PredictedFixedStepSimulationSystemGroup))]
    [UpdateAfter(typeof(PeopleTransportDispatchSystem))]
    [UpdateBefore(typeof(PeopleTransportSimulationSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    public partial struct ShipVoluntaryTroopDropSystem : ISystem
    {
        /// <summary>Needs a living ship and a known map before any drop is legal.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<NetworkStreamInGame>();
            state.RequireForUpdate<ShipTag>();
            state.RequireForUpdate<MapStateSingleton>();
        }

        /// <summary>
        /// One pulse per interval per ship that is holding X with people aboard.
        /// Skips the tick when the map size is missing rather than inventing a rectangle.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            if (!SystemAPI.TryGetSingleton<MapStateSingleton>(out var map) ||
                !ToroidalMapEcs.IsValidMapSize(map.MapWidth, map.MapHeight))
                return;

            float mapW = map.MapWidth;
            float mapH = map.MapHeight;
            float dt = SystemAPI.Time.DeltaTime;
            if (dt <= 0f)
                dt = 1f / 60f;

            float now = (float)SystemAPI.Time.ElapsedTime;
            int hz = PlanetGemMoonOrbitClock.FallbackSimulationHz;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = math.max(1, tickRate.SimulationTickRate);
            NetworkTime networkTime = default;
            bool hasNetworkTime = SystemAPI.TryGetSingleton<NetworkTime>(out networkTime);
            float hopClock = PeopleTransportEscortLogic.ReadHopClockSeconds(
                now, hasNetworkTime ? networkTime : default, hz);

            float interval = PeopleTransportConstants.TroopDropIntervalSeconds;
            var ecb = new EntityCommandBuffer(Unity.Collections.Allocator.Temp);

            foreach (var (input, shipState, transform, timer, entity) in SystemAPI
                         .Query<RefRO<ShipInput>, RefRW<ShipState>, RefRO<LocalTransform>,
                             RefRW<ShipTroopDropTimer>>()
                         .WithAll<ShipTag>()
                         .WithEntityAccess())
            {
                bool canDrop = input.ValueRO.WantDropTroops
                    && !shipState.ValueRO.IsDead
                    && !shipState.ValueRO.AwaitingTeamSelection
                    && shipState.ValueRO.CurrentPeople > 0;

                if (canDrop &&
                    SystemAPI.HasComponent<ShipTurretControlState>(entity) &&
                    SystemAPI.GetComponentRO<ShipTurretControlState>(entity).ValueRO.IsControlling)
                    canDrop = false;

                if (!canDrop)
                {
                    timer.ValueRW.Accum = 0f;
                    continue;
                }

                // First hold tick drops immediately (no half-second of silence).
                if (timer.ValueRO.Accum <= 0f)
                    timer.ValueRW.Accum = interval;

                timer.ValueRW.Accum += dt;

                int shipNetworkId = 0;
                if (SystemAPI.HasComponent<GhostOwner>(entity))
                    shipNetworkId = SystemAPI.GetComponentRO<GhostOwner>(entity).ValueRO.NetworkId;
                if (shipNetworkId == 0)
                {
                    timer.ValueRW.Accum = 0f;
                    continue;
                }

                float3 forward = math.forward(transform.ValueRO.Rotation);
                forward.y = 0f;
                if (math.lengthsq(forward) < 0.01f)
                    forward = new float3(0f, 0f, 1f);
                else
                    forward = math.normalize(forward);

                float hull = PeopleTransportMath.GetShipHullRadius(transform.ValueRO.Scale);
                float astern = math.max(
                    PeopleTransportConstants.TroopDropAsternDistance,
                    hull * PeopleTransportConstants.TroopDropAsternHullMul);

                while (timer.ValueRO.Accum >= interval && shipState.ValueRO.CurrentPeople > 0)
                {
                    timer.ValueRW.Accum -= interval;

                    float3 hold = transform.ValueRO.Position - forward * astern;
                    hold.y = 0f;
                    hold = ToroidalMapEcs.Wrap(hold, mapW, mapH);

                    if (!PeopleTransportDispatchSystem.TryDispatchSpaceDrop(
                            ref ecb, ref state, entity, ref shipState.ValueRW, shipNetworkId,
                            transform.ValueRO, hold, mapW, mapH, hopClock))
                    {
                        timer.ValueRW.Accum = 0f;
                        break;
                    }
                }
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }
    }
}
