using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>How long a client has been quiet, on the clock NetCode stamps received packets with.</summary>
    public static class ConnectionSilence
    {
        /// <summary>Seconds since this connection last sent anything. 0 before the first packet.</summary>
        public static float Seconds(in NetworkSnapshotAck ack)
        {
            if (ack.LastReceiveTimestamp == 0)
                return 0f;
            // Unsigned subtraction survives the clock wrapping. A stamp from later this same
            // tick reads as a huge number, so go through int and treat it as "just now".
            int ms = unchecked((int)(NetworkTimeSystem.TimestampMS - ack.LastReceiveTimestamp));
            return ms > 0 ? ms / 1000f : 0f;
        }
    }

    /// <summary>
    /// Server: notices a client that has stopped talking before the transport's 30-second timer
    /// does. A flying client sends a command every tick, so a few quiet seconds is a dead link.
    /// <para>
    /// The ship lets go of the stick after <see cref="ReleaseStickSeconds"/>. When the same player
    /// is already back on a second connection, the quiet one is closed at once, so
    /// <see cref="OrphanPlayerShipCleanupSystem"/> can hold the hull for them. A connection that
    /// is still talking is never closed here: player ids are not secret, and otherwise anyone
    /// who knew one could take a ship from its pilot.
    /// </para>
    /// World: ServerSimulation. Group: SimulationSystemGroup, before the disconnect cleanup.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(OrphanPlayerShipCleanupSystem))]
    public partial struct SilentConnectionServerSystem : ISystem
    {
        /// <summary>
        /// Longer than an ordinary stall. Inside it the server keeps repeating the last command,
        /// which is what the client is predicting too, so a short hiccup does not pull the ship.
        /// </summary>
        const float ReleaseStickSeconds = 3f;

        /// <summary>Quiet time before a newer connection from the same player replaces this one.</summary>
        const float SupersedeSeconds = 1.5f;

        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<NetworkStreamInGame>();
        }

        public void OnUpdate(ref SystemState state)
        {
            NativeList<Entity> quiet = default;
            NativeList<int> quietIds = default;
            NativeList<Entity> release = default;
            foreach (var (ack, netId, connection) in SystemAPI
                         .Query<RefRO<NetworkSnapshotAck>, RefRO<NetworkId>>()
                         .WithAll<NetworkStreamConnection, NetworkStreamInGame>()
                         .WithNone<NetworkStreamRequestDisconnect>()
                         .WithEntityAccess())
            {
                float seconds = ConnectionSilence.Seconds(ack.ValueRO);
                if (seconds < SupersedeSeconds)
                    continue;

                if (!quiet.IsCreated)
                {
                    quiet = new NativeList<Entity>(4, Allocator.Temp);
                    quietIds = new NativeList<int>(4, Allocator.Temp);
                    release = new NativeList<Entity>(4, Allocator.Temp);
                }

                quiet.Add(connection);
                quietIds.Add(netId.ValueRO.Value);
                if (seconds >= ReleaseStickSeconds)
                    release.Add(connection);
            }

            // Everyone is talking. This is almost every tick.
            if (!quiet.IsCreated)
                return;

            var em = state.EntityManager;
            for (int i = 0; i < release.Length; i++)
            {
                if (!em.HasComponent<CommandTarget>(release[i]))
                    continue;
                Entity ship = em.GetComponentData<CommandTarget>(release[i]).targetEntity;
                if (ship != Entity.Null)
                    PlayerShipHold.StopRepeatedInput(em, ship);
            }

            var replaced = new NativeList<Entity>(2, Allocator.Temp);
            foreach (var netId in SystemAPI.Query<RefRO<NetworkId>>()
                         .WithAll<NetworkStreamConnection, NetworkStreamInGame>()
                         .WithNone<NetworkStreamRequestDisconnect>())
            {
                int liveId = netId.ValueRO.Value;
                if (quietIds.Contains(liveId) || !MatchPlayerShipStore.TryGetPlayerId(liveId, out string player))
                    continue;

                for (int i = 0; i < quietIds.Length; i++)
                {
                    if (MatchPlayerShipStore.TryGetPlayerId(quietIds[i], out string other) && other == player)
                        replaced.Add(quiet[i]);
                }
            }

            for (int i = 0; i < replaced.Length; i++)
            {
                if (!em.HasComponent<NetworkStreamRequestDisconnect>(replaced[i]))
                {
                    em.AddComponentData(replaced[i], new NetworkStreamRequestDisconnect
                    {
                        Reason = NetworkStreamDisconnectReason.ConnectionClose,
                    });
                }
            }

            replaced.Dispose();
            release.Dispose();
            quietIds.Dispose();
            quiet.Dispose();
        }
    }
}
