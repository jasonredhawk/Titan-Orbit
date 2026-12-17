using TitanOrbit.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: accepts <see cref="SetBotAiFocusCommand"/> from a living commander and
    /// writes one <see cref="BotAiFocus"/> onto every spawned bot of that team. The
    /// ghost byte is what the leaderboard paints and what <see cref="BotShipBrainSystem"/>
    /// flies. The same mask is stored on <see cref="TeamBotAiFocusRoster"/> so a bot
    /// that spawns later joins the team focus instead of Classic.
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
            if (!SystemAPI.HasSingleton<TeamBotAiFocusRoster>())
            {
                Entity roster = state.EntityManager.CreateEntity();
                state.EntityManager.AddComponentData(roster, new TeamBotAiFocusRoster());
            }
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
            bool haveRoster = SystemAPI.TryGetSingletonRW<TeamBotAiFocusRoster>(out RefRW<TeamBotAiFocusRoster> roster);

            foreach (var (cmd, req, rpcEntity) in SystemAPI
                         .Query<RefRO<SetBotAiFocusCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                ecb.DestroyEntity(rpcEntity);

                SetBotAiFocusCommand order = cmd.ValueRO;
                byte bit = order.Bit;
                // One flag only. A packed mask or a zero bit is not a column click.
                // Per-ship clicks are rejected. The bar is one mask for the whole team.
                if (order.ApplyAll == 0)
                    continue;
                if (bit == 0 || (bit & (bit - 1)) != 0)
                    continue;
                if ((bit & (byte)TheatricalAiFocus.All) == 0)
                    continue;
                if (!haveRoster)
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
                ref TeamBotAiFocusRoster rosterData = ref roster.ValueRW;
                ApplyToTeam(em, speakerTeam, (TheatricalAiFocus)bit, turnOn, ref rosterData);
            }

            ecb.Playback(em);
            ecb.Dispose();
        }

        /// <summary>
        /// Sets one shared mask on every spawned bot of <paramref name="team"/>.
        /// The bit flips on the saved team mask, or on the first live bot when a
        /// commander has not clicked yet. Every hull then stores that same byte.
        /// Ships are few — this runs once per click, not once per tick.
        /// A mask that clears the last job stores zero. The fleet then idles.
        /// </summary>
        static void ApplyToTeam(
            EntityManager em,
            TeamId team,
            TheatricalAiFocus bit,
            bool turnOn,
            ref TeamBotAiFocusRoster roster)
        {
            byte current;
            if (!TeamBotAiFocusRosterMath.TryRead(roster, team, out current))
                current = FirstBotMask(em, team);

            TheatricalAiFocus mask = TheatricalAiFocusRules.ResolveSpawned(current);
            if (!TheatricalAiFocusRules.TrySetBit(mask, bit, turnOn, out TheatricalAiFocus next))
                next = mask;

            TeamBotAiFocusRosterMath.Write(ref roster, team, (byte)next);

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
                Stamp(em, entities[i], (byte)next);
            }
        }

        /// <summary>
        /// Mask on the first spawned bot of <paramref name="team"/>, or Classic when
        /// that team has no bot yet. Used once, before the roster has been written.
        /// </summary>
        static byte FirstBotMask(EntityManager em, TeamId team)
        {
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<BotShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<BotAiFocus>());
            using var states = query.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var focuses = query.ToComponentDataArray<BotAiFocus>(Allocator.Temp);
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i].Team != team)
                    continue;
                return focuses[i].Mask;
            }

            return (byte)TheatricalAiFocusRules.Classic;
        }

        /// <summary>
        /// Writes the team mask onto the baked <see cref="BotAiFocus"/>. Does not add
        /// the component at runtime — a late add would not replicate to clients.
        /// </summary>
        static void Stamp(EntityManager em, Entity ship, byte mask)
        {
            if (!em.HasComponent<BotAiFocus>(ship))
                return;

            BotAiFocus focus = em.GetComponentData<BotAiFocus>(ship);
            if (focus.Mask == mask)
                return;

            focus.Mask = mask;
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
