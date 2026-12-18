using TitanOrbit.Generation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: while a troop hop is in the air, send <see cref="PeopleTransportSpawnRpc"/>
    /// to any connection whose camera overlaps that sphere and has not been told about it yet.
    /// Launch fan-out is one shot, and <see cref="PeopleTransportLateJoinCatchUpSystem"/> runs
    /// once per join, so a player who flies in after the landing started never got a mesh.
    /// The server entity stays shootable either way — this only creates the missing visual.
    /// Spawn XZ is the live position so the mesh appears on the hop, not back at the ship.
    /// Map width and height come from <see cref="MapStateSingleton"/> (no invented size).
    /// World: ServerSimulation. Runs after <see cref="PeopleTransportSimulationSystem"/>.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(PeopleTransportSimulationSystem))]
    public partial struct PeopleTransportViewCatchUpSystem : ISystem
    {
        EntityQuery _viewQuery;
        EntityQuery _transportQuery;

        /// <summary>Caches in-game cameras and living troop hops.</summary>
        public void OnCreate(ref SystemState state)
        {
            _viewQuery = state.GetEntityQuery(
                ComponentType.ReadOnly<NetworkStreamInGame>(),
                ComponentType.ReadOnly<ConnectionViewInterest>());
            _transportQuery = state.GetEntityQuery(
                ComponentType.ReadOnly<PeopleTransportTag>(),
                ComponentType.ReadOnly<PeopleTransportState>(),
                ComponentType.ReadOnly<LocalTransform>());
            state.RequireForUpdate(_viewQuery);
        }

        /// <summary>
        /// One spawn packet per hop that overlaps this camera and was not already
        /// sent a catch-up. Launch fan-out does not record the sequence, so the first
        /// overlap also sends one packet; the client drops it when that mesh already exists.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            if (!SystemAPI.TryGetSingleton<MapStateSingleton>(out var map) ||
                !ToroidalMapEcs.IsValidMapSize(map.MapWidth, map.MapHeight))
                return;

            float mapW = map.MapWidth;
            float mapH = map.MapHeight;
            var em = state.EntityManager;
            var connections = _viewQuery.ToEntityArray(Allocator.Temp);

            if (_transportQuery.IsEmptyIgnoreFilter)
            {
                ClearNotified(em, connections);
                connections.Dispose();
                return;
            }

            var states = _transportQuery.ToComponentDataArray<PeopleTransportState>(Allocator.Temp);
            var xf = _transportQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            float margin = ViewInterestTuning.TroopEnterViewMargin;

            for (int c = 0; c < connections.Length; c++)
            {
                Entity connection = connections[c];
                if (!em.Exists(connection) || !em.HasComponent<ConnectionViewInterest>(connection))
                    continue;

                ConnectionViewInterest view = em.GetComponentData<ConnectionViewInterest>(connection);
                PruneNotified(em, connection, states);

                for (int t = 0; t < states.Length; t++)
                {
                    PeopleTransportState hop = states[t];
                    if (hop.Sequence == 0)
                        continue;

                    float3 pos = xf[t].Position;
                    pos.y = 0f;
                    if (!ViewInterestMath.PointInView(
                            view.CenterX, view.CenterZ, view.HalfW, view.HalfH, pos, mapW, mapH, margin))
                        continue;

                    PeopleTransportNetNotify.SendSpawnCatchUp(ref ecb, em, connection, in hop, xf[t].Position);
                }
            }

            ecb.Playback(em);
            ecb.Dispose();
            states.Dispose();
            xf.Dispose();
            connections.Dispose();
        }

        /// <summary>Drops sequence ids whose hop has already landed or been destroyed.</summary>
        static void PruneNotified(EntityManager em, Entity connection, NativeArray<PeopleTransportState> live)
        {
            if (!em.HasBuffer<PeopleTransportNotifiedSequence>(connection))
                return;

            DynamicBuffer<PeopleTransportNotifiedSequence> notified =
                em.GetBuffer<PeopleTransportNotifiedSequence>(connection);
            for (int i = notified.Length - 1; i >= 0; i--)
            {
                uint sequence = notified[i].Sequence;
                bool stillAlive = false;
                for (int t = 0; t < live.Length; t++)
                {
                    if (live[t].Sequence != sequence)
                        continue;
                    stillAlive = true;
                    break;
                }

                if (!stillAlive)
                    notified.RemoveAt(i);
            }
        }

        /// <summary>No hops in the air — forget every connection's sent list.</summary>
        static void ClearNotified(EntityManager em, NativeArray<Entity> connections)
        {
            for (int c = 0; c < connections.Length; c++)
            {
                Entity connection = connections[c];
                if (!em.HasBuffer<PeopleTransportNotifiedSequence>(connection))
                    continue;
                em.GetBuffer<PeopleTransportNotifiedSequence>(connection).Clear();
            }
        }
    }
}
