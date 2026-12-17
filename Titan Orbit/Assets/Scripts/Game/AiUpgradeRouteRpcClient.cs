using TitanOrbit.ECS;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Sends the orbit-menu auto-purchase marks. Local Host injects the RPC onto
    /// ServerWorld. Dedicated clients SendRpc from ClientWorld. A repeat of the
    /// same marks for the same hull is skipped.
    /// </summary>
    public static class AiUpgradeRouteRpcClient
    {
        static int _sentNetworkId;
        static int _sentHash;

        /// <summary>Sends <see cref="AiUpgradeRouteState.Current"/> when it changed.</summary>
        public static void EnsureSent()
        {
            int networkId = EcsGameBridge.GetLocalNetworkId();
            if (networkId <= 0)
                return;

            AiUpgradeRoute route = AiUpgradeRouteState.Current;
            int hash = route.B2
                       | (route.B3 << 8)
                       | (route.B4 << 16)
                       | (route.B5 << 24);
            hash = hash * 397 ^ route.B6;
            hash = hash * 397 ^ route.B7;
            hash = hash * 397 ^ route.StorePlanetId;
            if (networkId == _sentNetworkId && hash == _sentHash)
                return;
            if (!TrySend(route))
                return;

            _sentNetworkId = networkId;
            _sentHash = hash;
        }

        /// <summary>Sends the current marks now. Pin clicks use this.</summary>
        public static bool TrySend()
        {
            _sentHash = int.MinValue;
            return EnsureSentOk();
        }

        static bool EnsureSentOk()
        {
            int networkId = EcsGameBridge.GetLocalNetworkId();
            AiUpgradeRoute route = AiUpgradeRouteState.Current;
            if (!TrySend(route))
                return false;

            int hash = route.B2
                       | (route.B3 << 8)
                       | (route.B4 << 16)
                       | (route.B5 << 24);
            hash = hash * 397 ^ route.B6;
            hash = hash * 397 ^ route.B7;
            hash = hash * 397 ^ route.StorePlanetId;
            _sentNetworkId = networkId;
            _sentHash = hash;
            return true;
        }

        /// <summary>The next <see cref="EnsureSent"/> sends again, even if the marks match the last packet.</summary>
        public static void Invalidate()
        {
            _sentNetworkId = 0;
            _sentHash = int.MinValue;
        }

        static bool TrySend(AiUpgradeRoute route)
        {
            var command = new SetAiUpgradeRouteCommand
            {
                B2 = route.B2,
                B3 = route.B3,
                B4 = route.B4,
                B5 = route.B5,
                B6 = route.B6,
                B7 = route.B7,
                StorePlanetId = route.StorePlanetId,
            };

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (TryEnqueueLocalHost(command, localId))
                return true;
            return TrySendDedicatedRpc(command);
        }

        static bool TryEnqueueLocalHost(in SetAiUpgradeRouteCommand command, int networkId)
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

        static bool TrySendDedicatedRpc(in SetAiUpgradeRouteCommand command)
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
