using TitanOrbit.ECS;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Client glue that sends <see cref="SetBotAiFocusCommand"/> when a commander
    /// clicks a leaderboard job. The server writes the ghost; this class does not
    /// fly the ship.
    /// <para>
    /// Local Host injects the RPC onto ServerWorld the same way comms does.
    /// SendRpc on the server world never becomes a received command, so an Editor
    /// host click would otherwise do nothing. Dedicated clients SendRpc from
    /// ClientWorld. TargetConnection null means "the server that owns this client".
    /// </para>
    /// </summary>
    public static class BotAiFocusRpcClient
    {
        /// <summary>
        /// Sends one bit change for the whole team. <paramref name="applyAll"/> must
        /// be true — the server rejects a single-bot click. Returns false when no
        /// world can take the message.
        /// </summary>
        public static bool TrySend(int targetNetworkId, byte bit, bool on, bool applyAll)
        {
            if (bit == 0 || (bit & (bit - 1)) != 0)
                return false;

            var command = new SetBotAiFocusCommand
            {
                TargetNetworkId = targetNetworkId,
                Bit = bit,
                On = (byte)(on ? 1 : 0),
                ApplyAll = (byte)(applyAll ? 1 : 0),
            };

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (TryEnqueueLocalHost(command, localId))
                return true;

            return TrySendDedicatedRpc(command);
        }

        /// <summary>
        /// [TITAN-ORBIT] Local Host: create the RPC entity on ServerWorld so
        /// <see cref="BotAiFocusServerSystem"/> sees it next tick without IPC.
        /// </summary>
        static bool TryEnqueueLocalHost(in SetBotAiFocusCommand command, int networkId)
        {
            if (!EcsGameBridge.IsLocalHost())
                return false;
            if (networkId <= 0)
                return false;

            World server = EcsGameBridge.ServerWorld;
            if (server == null || !server.IsCreated)
                return false;

            EntityManager em = server.EntityManager;
            Entity connection = FindServerConnection(em, networkId);
            if (connection == Entity.Null)
                return false;

            Entity rpcEntity = em.CreateEntity();
            em.AddComponentData(rpcEntity, command);
            em.AddComponentData(rpcEntity, new ReceiveRpcCommandRequest { SourceConnection = connection });
            return true;
        }

        /// <summary>
        /// [NETCODE] Dedicated / Relay: SendRpc from ClientWorld.
        /// </summary>
        static bool TrySendDedicatedRpc(in SetBotAiFocusCommand command)
        {
            World world = EcsGameBridge.ClientWorld;
            if (world == null || !world.IsCreated)
                return false;

            EntityManager em = world.EntityManager;
            Entity entity = em.CreateEntity();
            em.AddComponentData(entity, command);
            em.AddComponentData(entity, new SendRpcCommandRequest { TargetConnection = Entity.Null });
            return true;
        }

        /// <summary>
        /// Finds the server connection whose <see cref="NetworkId"/> is the local player.
        /// Local Host has one in-game connection, so this uses GetSingletonEntity.
        /// </summary>
        static Entity FindServerConnection(EntityManager em, int networkId)
        {
            using EntityQuery query = em.CreateEntityQuery(
                ComponentType.ReadOnly<NetworkId>(),
                ComponentType.ReadOnly<NetworkStreamInGame>());
            if (query.IsEmptyIgnoreFilter || query.CalculateEntityCount() != 1)
                return Entity.Null;

            Entity connection = query.GetSingletonEntity();
            if (em.GetComponentData<NetworkId>(connection).Value != networkId)
                return Entity.Null;
            return connection;
        }
    }
}
