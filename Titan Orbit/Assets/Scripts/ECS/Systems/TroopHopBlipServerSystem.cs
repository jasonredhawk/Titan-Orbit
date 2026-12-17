using TitanOrbit.Generation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [NETCODE] Sends minimap dots for troop spheres that are loading or unloading.
    /// Every team is included. The expanded map gets the whole list. A closed map
    /// gets hops near that player's camera, because the world-mesh spawn is culled
    /// to the camera and would otherwise show only the fights you are already watching
    /// (usually your own team).
    /// A few times a second, not every tick. No world meshes are created from this packet.
    /// World: ServerSimulation. Runs after the transport sim so positions are this tick's.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(PeopleTransportSimulationSystem))]
    public partial struct TroopHopBlipServerSystem : ISystem
    {
        struct HopRow
        {
            public TroopHopWire Wire;
        }

        /// <summary>
        /// Builds one hop table when any connection is due, then fans a per-viewer subset.
        /// Ticks with nothing due do not touch transport entities.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            double now = SystemAPI.Time.ElapsedTime;
            bool anyDue = false;
            foreach (var view in SystemAPI.Query<RefRO<ConnectionViewInterest>>().WithAll<NetworkStreamInGame>())
            {
                if (now - view.ValueRO.LastTroopHopSendTime >= ViewInterestTuning.BlipInterval)
                {
                    anyDue = true;
                    break;
                }
            }

            if (!anyDue)
                return;

            // Missing map size: wait. Do not invent a rectangle, and do not stamp the
            // send clock, so the next tick tries again.
            if (!SystemAPI.TryGetSingleton<MapStateSingleton>(out var map) ||
                !ToroidalMapEcs.IsValidMapSize(map.MapWidth, map.MapHeight))
                return;

            float mapW = map.MapWidth;
            float mapH = map.MapHeight;
            var hops = new NativeList<HopRow>(64, Allocator.Temp);
            foreach (var (transport, transform) in SystemAPI
                         .Query<RefRO<PeopleTransportState>, RefRO<LocalTransform>>()
                         .WithAll<PeopleTransportTag>())
            {
                PeopleTransportState hop = transport.ValueRO;
                // Space drops are not a planet load or unload.
                if (hop.Sequence == 0 || hop.TargetPlanetId < 0)
                    continue;
                if (hops.Length >= TroopHopBlipClientCache.Capacity)
                    break;

                float3 pos = transform.ValueRO.Position;
                hops.Add(new HopRow
                {
                    Wire = new TroopHopWire
                    {
                        Sequence = hop.Sequence,
                        X = pos.x,
                        Z = pos.z,
                        Team = hop.Team,
                    },
                });
            }

            var subset = new NativeList<HopRow>(math.max(1, hops.Length), Allocator.Temp);
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            foreach (var (view, entity) in SystemAPI
                         .Query<RefRW<ConnectionViewInterest>>()
                         .WithAll<NetworkStreamInGame>()
                         .WithEntityAccess())
            {
                ref ConnectionViewInterest v = ref view.ValueRW;
                if (now - v.LastTroopHopSendTime < ViewInterestTuning.BlipInterval)
                    continue;

                // --- Who this viewer is allowed to see ---
                // Full map: every hop on the torus. Corner map: hops inside the
                // camera rectangle plus a pad, so the wider radar still has other teams.
                subset.Clear();
                bool fullMap = v.FullMap != 0;
                for (int i = 0; i < hops.Length; i++)
                {
                    if (!fullMap &&
                        !ViewInterestMath.PointInView(
                            v.CenterX, v.CenterZ, v.HalfW, v.HalfH,
                            new float3(hops[i].Wire.X, 0f, hops[i].Wire.Z),
                            mapW, mapH, ViewInterestTuning.TroopHopRadarMargin))
                        continue;
                    subset.Add(hops[i]);
                }

                v.TroopHopGeneration++;
                Emit(ref ecb, entity, subset, v.TroopHopGeneration);
                v.LastTroopHopSendTime = now;
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
            subset.Dispose();
            hops.Dispose();
        }

        /// <summary>
        /// One or more position packets for <paramref name="connection"/>.
        /// An empty subset still sends a clear packet so ended hops leave the map.
        /// </summary>
        static void Emit(ref EntityCommandBuffer ecb, Entity connection, NativeList<HopRow> hops, byte generation)
        {
            int per = ViewInterestTuning.TroopHopsPerPacket;
            int packetCount = math.max(1, (hops.Length + per - 1) / per);
            if (packetCount > 255)
                packetCount = 255;

            for (int p = 0; p < packetCount; p++)
            {
                var rpc = new TroopHopBlipRpc
                {
                    Generation = generation,
                    PacketIndex = (byte)p,
                    PacketCount = (byte)packetCount,
                };
                int start = p * per;
                int n = math.min(per, hops.Length - start);
                if (n < 0)
                    n = 0;
                rpc.Count = (byte)n;
                for (int i = 0; i < n; i++)
                    TroopHopBlipCodec.Write(ref rpc, i, hops[start + i].Wire);

                Entity rpcEntity = ecb.CreateEntity();
                ecb.AddComponent(rpcEntity, rpc);
                ecb.AddComponent(rpcEntity, new SendRpcCommandRequest { TargetConnection = connection });
            }
        }
    }

    /// <summary>
    /// [NETCODE] Client: copies <see cref="TroopHopBlipRpc"/> into
    /// <see cref="TroopHopBlipClientCache"/> and destroys the RPC entities.
    /// Does not spawn meshes. The minimap reads the cache.
    /// World: ClientSimulation.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial struct TroopHopBlipClientSystem : ISystem
    {
        EntityQuery _query;

        /// <summary>Caches the RPC query so an idle frame does not build a command buffer.</summary>
        public void OnCreate(ref SystemState state)
        {
            _query = state.GetEntityQuery(ComponentType.ReadOnly<TroopHopBlipRpc>());
        }

        /// <summary>Drains hop packets. Entities are destroyed after the query so the iterator stays valid.</summary>
        public void OnUpdate(ref SystemState state)
        {
            if (_query.IsEmptyIgnoreFilter)
                return;

            var ecb = new EntityCommandBuffer(Allocator.Temp);
            foreach (var (rpc, entity) in SystemAPI.Query<RefRO<TroopHopBlipRpc>>().WithEntityAccess())
            {
                TroopHopBlipClientCache.PushPacket(rpc.ValueRO);
                ecb.DestroyEntity(entity);
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }
    }
}
