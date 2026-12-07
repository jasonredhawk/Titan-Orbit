using TitanOrbit.ECS;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Client glue that sends one <see cref="FleetOrderRpc"/> to the server.
    /// <para>
    /// [NETCODE] Dedicated / Relay clients send from ClientWorld. Local Host injects
    /// the same command onto ServerWorld with <see cref="ReceiveRpcCommandRequest"/>
    /// already set — the same Instantiates-safe pattern as <see cref="ShipCommsRpcClient"/>.
    /// The server re-reads the sender's team and AI-mode tag. This returns true when
    /// an RPC entity was created, not when the server has accepted it.
    /// </para>
    /// </summary>
    public static class FleetOrderRpcClient
    {
        /// <summary>
        /// Enqueues the order. <paramref name="ids"/> is ignored when <paramref name="all"/> is set.
        /// Count is clamped to <see cref="FleetOrderRpc.MaxIds"/>.
        /// </summary>
        public static bool TrySend(
            BotTaskKind task,
            bool all,
            int[] ids,
            int idCount,
            byte hasWaypoint,
            float waypointX,
            float waypointZ,
            int planetId,
            int subjectNetworkId)
        {
            var command = new FleetOrderRpc
            {
                Task = (byte)task,
                All = all ? (byte)1 : (byte)0,
                HasWaypoint = hasWaypoint,
                PlanetId = planetId,
                SubjectNetworkId = subjectNetworkId,
                WaypointX = waypointX,
                WaypointZ = waypointZ,
            };

            if (!all && ids != null)
            {
                int count = idCount;
                if (count > FleetOrderRpc.MaxIds)
                    count = FleetOrderRpc.MaxIds;
                if (count < 0)
                    count = 0;
                command.Count = (byte)count;
                for (int i = 0; i < count; i++)
                    command.SetId(i, ids[i]);
            }

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (TryEnqueueLocalHost(command, localId))
                return true;

            return TrySendDedicatedRpc(command);
        }

        /// <summary>
        /// [TITAN-ORBIT] Local Host: create the RPC entity on ServerWorld so
        /// <see cref="FleetOrderServerSystem"/> sees it next tick without IPC.
        /// </summary>
        static bool TryEnqueueLocalHost(in FleetOrderRpc command, int networkId)
        {
            if (!EcsGameBridge.IsLocalHost())
                return false;
            if (networkId <= 0)
                return false;

            var server = EcsGameBridge.ServerWorld;
            if (server == null || !server.IsCreated)
                return false;

            var em = server.EntityManager;
            Entity connection = FindServerConnection(em, networkId);
            if (connection == Entity.Null)
                return false;

            var rpcEntity = em.CreateEntity();
            em.AddComponentData(rpcEntity, command);
            em.AddComponentData(rpcEntity, new ReceiveRpcCommandRequest { SourceConnection = connection });
            return true;
        }

        /// <summary>
        /// [NETCODE] Dedicated / Relay: SendRpc from ClientWorld. TargetConnection Null
        /// means the server that owns this client connection.
        /// </summary>
        static bool TrySendDedicatedRpc(in FleetOrderRpc command)
        {
            var world = EcsGameBridge.ClientWorld;
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            var entity = em.CreateEntity();
            em.AddComponentData(entity, command);
            em.AddComponentData(entity, new SendRpcCommandRequest { TargetConnection = Entity.Null });
            return true;
        }

        /// <summary>
        /// Finds the server connection entity whose <see cref="NetworkId"/> matches the local player.
        /// Local Host is one in-game connection.
        /// </summary>
        static Entity FindServerConnection(EntityManager em, int networkId)
        {
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<NetworkId>(),
                ComponentType.ReadOnly<NetworkStreamInGame>());
            if (query.IsEmptyIgnoreFilter)
                return Entity.Null;

            using var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                if (em.GetComponentData<NetworkId>(entities[i]).Value == networkId)
                    return entities[i];
            }

            return Entity.Null;
        }
    }


/// <summary>
    /// Client glue that sends one <see cref="FleetFocusRpc"/> to the server.
    /// <para>
    /// [NETCODE] Dedicated / Relay clients send from ClientWorld. Local Host injects
    /// the same command onto ServerWorld with <see cref="ReceiveRpcCommandRequest"/>
    /// already set — the same Instantiates-safe pattern as <see cref="FleetOrderRpcClient"/>.
    /// The server re-reads the sender's team and command seat. This returns true when
    /// an RPC entity was created, not when the server has accepted it.
    /// </para>
    /// </summary>
    public static class FleetFocusRpcClient
    {
        /// <summary>
        /// Enqueues one program per hull. Count is clamped to <see cref="FleetFocusRpc.MaxIds"/>.
        /// <paramref name="wires"/> entries are the focus bytes (explicit flag included).
        /// </summary>
        public static bool TrySend(int[] ids, byte[] wires, int count)
        {
            if (ids == null || wires == null || count < 1)
                return false;

            var command = new FleetFocusRpc();
            if (count > FleetFocusRpc.MaxIds)
                count = FleetFocusRpc.MaxIds;
            command.Count = (byte)count;
            for (int i = 0; i < count; i++)
                command.Set(i, ids[i], wires[i]);

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (TryEnqueueLocalHost(command, localId))
                return true;

            return TrySendDedicatedRpc(command);
        }

        /// <summary>
        /// [TITAN-ORBIT] Local Host: create the RPC entity on ServerWorld so
        /// <see cref="FleetFocusServerSystem"/> sees it next tick without IPC.
        /// </summary>
        static bool TryEnqueueLocalHost(in FleetFocusRpc command, int networkId)
        {
            if (!EcsGameBridge.IsLocalHost())
                return false;
            if (networkId <= 0)
                return false;

            var server = EcsGameBridge.ServerWorld;
            if (server == null || !server.IsCreated)
                return false;

            var em = server.EntityManager;
            Entity connection = FindServerConnection(em, networkId);
            if (connection == Entity.Null)
                return false;

            var rpcEntity = em.CreateEntity();
            em.AddComponentData(rpcEntity, command);
            em.AddComponentData(rpcEntity, new ReceiveRpcCommandRequest { SourceConnection = connection });
            return true;
        }

        /// <summary>
        /// [NETCODE] Dedicated / Relay: SendRpc from ClientWorld. TargetConnection Null
        /// means the server that owns this client connection.
        /// </summary>
        static bool TrySendDedicatedRpc(in FleetFocusRpc command)
        {
            var world = EcsGameBridge.ClientWorld;
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            var entity = em.CreateEntity();
            em.AddComponentData(entity, command);
            em.AddComponentData(entity, new SendRpcCommandRequest { TargetConnection = Entity.Null });
            return true;
        }

        /// <summary>
        /// Finds the server connection entity whose <see cref="NetworkId"/> matches the local player.
        /// </summary>
        static Entity FindServerConnection(EntityManager em, int networkId)
        {
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<NetworkId>(),
                ComponentType.ReadOnly<NetworkStreamInGame>());
            if (query.IsEmptyIgnoreFilter)
                return Entity.Null;

            using var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                if (em.GetComponentData<NetworkId>(entities[i]).Value == networkId)
                    return entities[i];
            }

            return Entity.Null;
        }
    }
}
