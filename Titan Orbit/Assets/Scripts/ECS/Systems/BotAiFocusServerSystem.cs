using TitanOrbit.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: accepts <see cref="SetBotAiFocusCommand"/> from a living commander and
    /// writes <see cref="BotAiFocus"/> on spawned bots. The ghost byte is what the
    /// leaderboard paints and what <see cref="BotShipBrainSystem"/> flies.
    /// <para>
    /// World: ServerSimulation. Group: SimulationSystemGroup. Runs on an RPC, not
    /// every ship every tick. A column click walks that team's bots once.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Only a living command seat may change an AI ship. A team
    /// with no commander yet cannot be ordered by the rest of the crew. Bots
    /// never hold that seat.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial struct BotAiFocusServerSystem : ISystem
    {
        /// <summary>Needs a match so an empty server world does not sit on the RPC query.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<TeamStateSingleton>();
        }

        /// <summary>
        /// Drains focus clicks. A rejected command is still destroyed so it cannot
        /// sit on the connection forever.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            bool haveRoles = SystemAPI.TryGetSingleton<ShipCommandRoleSnapshot>(out var roles);

            foreach (var (cmd, req, rpcEntity) in SystemAPI
                         .Query<RefRO<SetBotAiFocusCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                ecb.DestroyEntity(rpcEntity);

                SetBotAiFocusCommand order = cmd.ValueRO;
                byte bit = order.Bit;
                // One flag only. A packed mask or a zero bit is not a column click.
                if (bit == 0 || (bit & (bit - 1)) != 0)
                    continue;
                if ((bit & (byte)TheatricalAiFocus.All) == 0)
                    continue;

                Entity connection = req.ValueRO.SourceConnection;
                if (!em.HasComponent<NetworkId>(connection))
                    continue;

                int networkId = em.GetComponentData<NetworkId>(connection).Value;
                if (networkId <= 0 || BotShipIds.IsBot(networkId))
                    continue;

                if (!TryGetLivingSpeaker(em, networkId, out TeamId speakerTeam))
                    continue;

                if (!haveRoles || !roles.HoldsCommandSeat(speakerTeam, networkId))
                    continue;

                bool turnOn = order.On != 0;
                if (order.ApplyAll != 0)
                    ApplyToTeam(em, speakerTeam, (TheatricalAiFocus)bit, turnOn);
                else
                    ApplyToOne(em, speakerTeam, order.TargetNetworkId, (TheatricalAiFocus)bit, turnOn);
            }

            ecb.Playback(em);
            ecb.Dispose();
        }

        /// <summary>
        /// Sets one bit on every spawned bot of <paramref name="team"/>. Ships are
        /// few — this runs once per click, not once per tick.
        /// </summary>
        static void ApplyToTeam(EntityManager em, TeamId team, TheatricalAiFocus bit, bool turnOn)
        {
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<BotShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<GhostOwner>());
            using var states = query.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var entities = query.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                if (states[i].Team != team)
                    continue;
                if (!BotShipIds.IsBot(owners[i].NetworkId))
                    continue;
                WriteBit(em, entities[i], bit, turnOn);
            }
        }

        /// <summary>Sets one bit on one bot when it belongs to the speaker's team.</summary>
        static void ApplyToOne(
            EntityManager em,
            TeamId team,
            int targetNetworkId,
            TheatricalAiFocus bit,
            bool turnOn)
        {
            if (!BotShipIds.IsBot(targetNetworkId))
                return;

            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<BotShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<GhostOwner>());
            using var states = query.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var entities = query.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                if (owners[i].NetworkId != targetNetworkId)
                    continue;
                if (states[i].Team != team)
                    return;
                WriteBit(em, entities[i], bit, turnOn);
                return;
            }
        }

        /// <summary>
        /// Writes the bit onto the baked <see cref="BotAiFocus"/>. Does not add the
        /// component at runtime — a late add would not replicate to clients.
        /// A write that clears the last job stores zero. The brain then idles.
        /// </summary>
        static void WriteBit(EntityManager em, Entity ship, TheatricalAiFocus bit, bool turnOn)
        {
            if (!em.HasComponent<BotAiFocus>(ship))
                return;

            BotAiFocus focus = em.GetComponentData<BotAiFocus>(ship);
            TheatricalAiFocus mask = TheatricalAiFocusRules.ResolveSpawned(focus.Mask);
            if (!TheatricalAiFocusRules.TrySetBit(mask, bit, turnOn, out TheatricalAiFocus next))
                return;

            focus.Mask = (byte)next;
            em.SetComponentData(ship, focus);
        }

        /// <summary>
        /// True when this connection owns a living hull that has already joined a team.
        /// The team on that hull is the only team the click may order.
        /// </summary>
        static bool TryGetLivingSpeaker(EntityManager em, int networkId, out TeamId team)
        {
            team = TeamId.None;
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>());
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var states = query.ToComponentDataArray<ShipState>(Allocator.Temp);
            for (int i = 0; i < owners.Length; i++)
            {
                if (owners[i].NetworkId != networkId)
                    continue;
                ShipState ship = states[i];
                if (ship.IsDead || ship.AwaitingTeamSelection || ship.Team == TeamId.None)
                    return false;
                team = ship.Team;
                return true;
            }

            return false;
        }
    }
}
