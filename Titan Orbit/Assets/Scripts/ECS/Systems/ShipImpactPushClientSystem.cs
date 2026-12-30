using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Client: moves another player's or AI ship the moment a bullet hits it.
    /// <para>
    /// The tracer on this screen starts when the spawn packet arrives, so its impact and the
    /// server's <see cref="BulletHitRpc"/> land together. Waiting for the flight sample instead
    /// blends the new speed in over about a third of a second, which reads as a late push.
    /// The packet carries the exact velocity the server added and the tick it added it on;
    /// <see cref="ShipRemoteMotorSystem.ReceiveServerPush"/> puts it on that tick.
    /// </para>
    /// Only the server decides hits, so a shot that just looked like a hit never pushes.
    /// World: ClientSimulation. Runs before prediction so the push flies this frame, and before
    /// <see cref="BulletHitRpcClientSystem"/> destroys the packet.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(BeginSimulationEntityCommandBufferSystem))]
    [UpdateBefore(typeof(PredictedSimulationSystemGroup))]
    public partial struct ShipImpactPushClientSystem : ISystem
    {
        struct Push
        {
            public int NetworkId;
            public float3 Velocity;
            public byte TickLow;
        }

        /// <summary>Only runs on frames that received a hit packet.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate(SystemAPI.QueryBuilder()
                .WithAll<BulletHitRpc, ReceiveRpcCommandRequest>()
                .Build());
        }

        /// <summary>Reads this frame's pushes and hands each one to the hull it names.</summary>
        public void OnUpdate(ref SystemState state)
        {
            if (ClientJoinSettleCache.ShouldSkipShipSimulation)
                return;

            var pushes = new NativeList<Push>(8, Allocator.Temp);
            foreach (var rpc in SystemAPI
                         .Query<RefRO<BulletHitRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>())
            {
                BulletHitRpc hit = rpc.ValueRO;
                if (hit.TryUnpackShipPush(out int networkId, out float3 velocity, out byte tickLow))
                    pushes.Add(new Push { NetworkId = networkId, Velocity = velocity, TickLow = tickLow });
            }

            if (pushes.Length > 0)
            {
                int hz = SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate)
                    ? tickRate.SimulationTickRate
                    : 0;
                float keep = ShipBulletRecoilLogic.ResolveHitPushKeep(
                    1f / (hz > 0 ? hz : PlanetGemMoonOrbitClock.FallbackSimulationHz));
                foreach (var (motor, history, owner) in SystemAPI
                             .Query<RefRW<ShipRemoteMotorState>, DynamicBuffer<ShipRemoteMotorHistoryElement>, RefRO<GhostOwner>>()
                             .WithAll<ShipTag>()
                             .WithNone<Prefab>())
                {
                    for (int i = 0; i < pushes.Length; i++)
                    {
                        if (pushes[i].NetworkId != owner.ValueRO.NetworkId || motor.ValueRO.Valid == 0)
                            continue;
                        ShipRemoteMotorSystem.ReceiveServerPush(
                            ref motor.ValueRW, history,
                            NearestTick(motor.ValueRO.IntegratedTick, pushes[i].TickLow),
                            pushes[i].Velocity, keep);
                    }
                }
            }

            pushes.Dispose();
        }

        /// <summary>The tick closest to <paramref name="around"/> whose low byte is <paramref name="low"/>.</summary>
        static uint NearestTick(uint around, byte low)
        {
            int offset = (sbyte)(byte)(low - (byte)around);
            var tick = new NetworkTick(around);
            if (offset >= 0)
                tick.Add((uint)offset);
            else
                tick.Subtract((uint)-offset);
            return tick.TickIndexForValidTick;
        }
    }
}
