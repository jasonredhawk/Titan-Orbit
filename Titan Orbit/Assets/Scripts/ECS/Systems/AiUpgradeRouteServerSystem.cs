using TitanOrbit.Core;
using TitanOrbit.Data;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: copies <see cref="SetAiUpgradeRouteCommand"/> onto the speaker's hull
    /// only. Spawned AI ships keep the ladder rolled at spawn. The brain reads
    /// <see cref="AiUpgradeRoute"/> when Upgrade buys the next hull.
    /// <para>
    /// World: ServerSimulation. Group: SimulationSystemGroup. Runs on an RPC, not
    /// every ship every tick.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial struct AiUpgradeRouteServerSystem : ISystem
    {
        /// <summary>Needs a match so an empty server world does not sit on the RPC query.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<TeamStateSingleton>();
        }

        /// <summary>Drains route updates. A rejected command is still destroyed.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            var ecb = new EntityCommandBuffer(Allocator.Temp);

            foreach (var (cmd, req, rpcEntity) in SystemAPI
                         .Query<RefRO<SetAiUpgradeRouteCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                ecb.DestroyEntity(rpcEntity);

                Entity connection = req.ValueRO.SourceConnection;
                if (!em.HasComponent<NetworkId>(connection))
                    continue;

                int networkId = em.GetComponentData<NetworkId>(connection).Value;
                if (networkId <= 0 || BotShipIds.IsBot(networkId))
                    continue;
                if (!TryGetLivingSpeaker(em, networkId, out Entity speaker))
                    continue;

                AiUpgradeRoute route = Sanitize(cmd.ValueRO);
                // The RPC query is still iterating. AddComponent here throws.
                // Bots are not updated. Each of them already has its own ladder.
                Write(ecb, em, speaker, route);
            }

            ecb.Playback(em);
            ecb.Dispose();
        }

        /// <summary>Drops a branch index the tree does not have at that level.</summary>
        static AiUpgradeRoute Sanitize(SetAiUpgradeRouteCommand cmd)
        {
            return new AiUpgradeRoute
            {
                B2 = Clean(2, cmd.B2),
                B3 = Clean(3, cmd.B3),
                B4 = Clean(4, cmd.B4),
                B5 = Clean(5, cmd.B5),
                B6 = Clean(6, cmd.B6),
                B7 = Clean(7, cmd.B7),
                StorePlanetId = cmd.StorePlanetId > 0 ? cmd.StorePlanetId : 0,
            };
        }

        static byte Clean(int level, byte branch)
        {
            if (branch == AiUpgradeRoute.Unset)
                return AiUpgradeRoute.Unset;
            int count = UpgradeTree.GetShipCountForLevel(level);
            if (branch >= count)
                return AiUpgradeRoute.Unset;
            return branch;
        }

        /// <summary>
        /// Adds the route the first time. Later clicks replace it.
        /// Both go through the buffer so this can run inside the RPC foreach.
        /// </summary>
        static void Write(EntityCommandBuffer ecb, EntityManager em, Entity ship, AiUpgradeRoute route)
        {
            if (!em.Exists(ship))
                return;
            if (em.HasComponent<AiUpgradeRoute>(ship))
                ecb.SetComponent(ship, route);
            else
                ecb.AddComponent(ship, route);
        }

        /// <summary>Living speaker hull. Bots are not a source of this command.</summary>
        static bool TryGetLivingSpeaker(EntityManager em, int networkId, out Entity speaker)
        {
            speaker = Entity.Null;
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>());
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var states = query.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var entities = query.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < owners.Length; i++)
            {
                if (owners[i].NetworkId != networkId)
                    continue;
                ShipState ship = states[i];
                if (ship.IsDead || ship.AwaitingTeamSelection || ship.Team == TeamId.None)
                    return false;
                speaker = entities[i];
                return true;
            }

            return false;
        }
    }
}
