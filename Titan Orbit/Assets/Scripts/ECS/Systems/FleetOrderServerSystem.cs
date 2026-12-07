using TitanOrbit.Core;
using TitanOrbit.Generation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: accepts <see cref="FleetOrderRpc"/> and writes a <see cref="BotStandingOrder"/>
    /// on each listed hull. The sender must be alive and in AI mode
    /// (<see cref="TheatricalAutopilotTag"/>). A later one-human match can pass that same
    /// gate with a match flag. Listed ships must be that team's AI, or the sender.
    /// All means every AI ship on the team plus the sender. Two humans in AI mode can
    /// both send; the later write on a given hull wins.
    /// <para>
    /// World: ServerSimulation. Group: PredictedFixedStepSimulationSystemGroup, before
    /// <see cref="BotShipBrainSystem"/>, so the task lands the same tick. Not Burst —
    /// the ship scan is a short RPC, not a tick loop.
    /// </para>
    /// <para>
    /// [NETCODE] Owner comes from <see cref="ReceiveRpcCommandRequest.SourceConnection"/> →
    /// <see cref="NetworkId"/>. The command has no client-supplied sender id.
    /// Map size is <see cref="MapStateSingleton"/> when a waypoint needs wrapping.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(TheatricalAutopilotServerSystem))]
    [UpdateBefore(typeof(BotShipBrainSystem))]
    public partial struct FleetOrderServerSystem : ISystem
    {
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipInput>();
        }

        /// <summary>Drains fleet orders and writes standing tasks after the RPC query ends.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            float mapW = 0f;
            float mapH = 0f;
            if (SystemAPI.TryGetSingleton<MapStateSingleton>(out var map) &&
                ToroidalMapEcs.IsValidMapSize(map.MapWidth, map.MapHeight))
            {
                mapW = map.MapWidth;
                mapH = map.MapHeight;
            }

            var ecb = new EntityCommandBuffer(Allocator.Temp);
            var pending = new NativeList<FleetOrderRpc>(4, Allocator.Temp);
            var speakers = new NativeList<int>(4, Allocator.Temp);

            foreach (var (cmd, req, rpcEntity) in SystemAPI
                         .Query<RefRO<FleetOrderRpc>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                ecb.DestroyEntity(rpcEntity);

                Entity connection = req.ValueRO.SourceConnection;
                if (!em.HasComponent<NetworkId>(connection))
                    continue;

                int networkId = em.GetComponentData<NetworkId>(connection).Value;
                if (networkId <= 0)
                    continue;

                pending.Add(cmd.ValueRO);
                speakers.Add(networkId);
            }

            ecb.Playback(em);
            ecb.Dispose();

            for (int i = 0; i < pending.Length; i++)
                Apply(em, speakers[i], pending[i], mapW, mapH);

            pending.Dispose();
            speakers.Dispose();
        }

        /// <summary>
        /// Validates the sender and writes one standing order per accepted hull.
        /// Hold uses each hull's own position. Clear stores <see cref="BotTaskKind.None"/>.
        /// </summary>
        static void Apply(EntityManager em, int speakerId, in FleetOrderRpc cmd, float mapW, float mapH)
        {
            if (!TryFindShip(em, speakerId, out Entity speaker, out ShipState speakerState, out _))
                return;
            if (speakerState.IsDead || speakerState.AwaitingTeamSelection || speakerState.Team == TeamId.None)
                return;
            // Idle AI mode today. A one-human match flag would pass this same check.
            if (!em.HasComponent<TheatricalAutopilotTag>(speaker))
                return;

            var task = (BotTaskKind)cmd.Task;
            if (!IsFleetTask(task))
                return;

            bool hasTarget = cmd.HasWaypoint != 0 || cmd.PlanetId != 0 || cmd.SubjectNetworkId != 0;
            if (task != BotTaskKind.None && task != BotTaskKind.Hold && !hasTarget)
                return;

            float wx = cmd.WaypointX;
            float wz = cmd.WaypointZ;
            byte hasWaypoint = cmd.HasWaypoint;
            if (hasWaypoint != 0 && mapW > 0f && mapH > 0f)
            {
                float3 wrapped = ToroidalMapEcs.Wrap(new float3(wx, 0f, wz), mapW, mapH);
                wx = wrapped.x;
                wz = wrapped.z;
            }

            if (cmd.All != 0)
            {
                using var query = em.CreateEntityQuery(
                    ComponentType.ReadOnly<ShipTag>(),
                    ComponentType.ReadOnly<GhostOwner>(),
                    ComponentType.ReadOnly<ShipState>(),
                    ComponentType.ReadOnly<LocalTransform>());
                using var ships = query.ToEntityArray(Allocator.Temp);
                for (int i = 0; i < ships.Length; i++)
                {
                    if (!em.HasComponent<GhostOwner>(ships[i]))
                        continue;
                    int id = em.GetComponentData<GhostOwner>(ships[i]).NetworkId;
                    if (id != speakerId && !BotShipIds.IsBot(id))
                        continue;
                    TryWrite(em, ships[i], speakerState.Team, task, cmd, wx, wz, hasWaypoint, mapW, mapH);
                }

                return;
            }

            int count = cmd.Count;
            if (count < 1)
                return;
            if (count > FleetOrderRpc.MaxIds)
                count = FleetOrderRpc.MaxIds;

            for (int i = 0; i < count; i++)
            {
                int id = cmd.IdAt(i);
                if (id <= 0)
                    continue;
                if (id != speakerId && !BotShipIds.IsBot(id))
                    continue;
                if (!TryFindShip(em, id, out Entity ship, out _, out _))
                    continue;
                TryWrite(em, ship, speakerState.Team, task, cmd, wx, wz, hasWaypoint, mapW, mapH);
            }
        }

        /// <summary>
        /// True for the six fleet buttons. Other brain tasks stay internal.
        /// </summary>
        static bool IsFleetTask(BotTaskKind task)
        {
            return task == BotTaskKind.None
                   || task == BotTaskKind.Mine
                   || task == BotTaskKind.Attack
                   || task == BotTaskKind.Defend
                   || task == BotTaskKind.Transport
                   || task == BotTaskKind.Hold;
        }

        /// <summary>
        /// Writes the order when <paramref name="ship"/> is on <paramref name="team"/>.
        /// Hold stamps that hull's current spot so the group does not stack on one ping.
        /// </summary>
        static void TryWrite(
            EntityManager em,
            Entity ship,
            TeamId team,
            BotTaskKind task,
            in FleetOrderRpc cmd,
            float wx,
            float wz,
            byte hasWaypoint,
            float mapW,
            float mapH)
        {
            if (!em.Exists(ship) || !em.HasComponent<ShipState>(ship))
                return;

            ShipState state = em.GetComponentData<ShipState>(ship);
            if (state.Team != team || state.Team == TeamId.None)
                return;

            var order = new BotStandingOrder
            {
                Task = task,
                PlanetId = cmd.PlanetId,
                WaypointX = wx,
                WaypointZ = wz,
                HasWaypoint = hasWaypoint,
                SubjectNetworkId = task == BotTaskKind.Attack || task == BotTaskKind.Defend
                    ? cmd.SubjectNetworkId
                    : 0,
            };

            if (task == BotTaskKind.Hold && em.HasComponent<LocalTransform>(ship))
            {
                float3 pos = em.GetComponentData<LocalTransform>(ship).Position;
                if (mapW > 0f && mapH > 0f)
                    pos = ToroidalMapEcs.Wrap(pos, mapW, mapH);
                order.WaypointX = pos.x;
                order.WaypointZ = pos.z;
                order.HasWaypoint = 1;
                order.PlanetId = 0;
                order.SubjectNetworkId = 0;
            }

            if (task == BotTaskKind.None)
                order = default;

            BotStandingOrders.Write(em, ship, order);
        }

        /// <summary>Linear ship scan. Fleet orders are clicks, and ships are few.</summary>
        static bool TryFindShip(
            EntityManager em,
            int networkId,
            out Entity ship,
            out ShipState state,
            out LocalTransform transform)
        {
            ship = Entity.Null;
            state = default;
            transform = default;
            if (networkId <= 0)
                return false;

            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<LocalTransform>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                if (em.GetComponentData<GhostOwner>(entities[i]).NetworkId != networkId)
                    continue;
                ship = entities[i];
                state = em.GetComponentData<ShipState>(ship);
                transform = em.GetComponentData<LocalTransform>(ship);
                return true;
            }

            return false;
        }
    }


/// <summary>
    /// Server: accepts <see cref="FleetFocusRpc"/> and pins each hull's AI program on
    /// <see cref="BotShipAim.Focus"/>. The sender must be alive, on a team, and holding
    /// an earned command seat (living top killer, miner, or troop mover). Rank on the
    /// leaderboard is not enough. Listed ships must be that team's AI, or the sender's
    /// own hull. A later click on the same hull wins.
    /// <para>
    /// The pin also clears a standing fleet task on that hull, so the five toggles are
    /// what the ship does next instead of a leftover mine-here order.
    /// </para>
    /// <para>
    /// World: ServerSimulation. Group: PredictedFixedStepSimulationSystemGroup, before
    /// <see cref="BotShipBrainSystem"/>, so the mask lands the same tick. Not Burst —
    /// the ship scan is a click, not a tick loop.
    /// </para>
    /// <para>
    /// [NETCODE] Owner comes from <see cref="ReceiveRpcCommandRequest.SourceConnection"/> →
    /// <see cref="NetworkId"/>. The command has no client-supplied sender id.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(TheatricalAutopilotServerSystem))]
    [UpdateBefore(typeof(BotShipBrainSystem))]
    public partial struct FleetFocusServerSystem : ISystem
    {
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipInput>();
        }

        /// <summary>Drains program clicks and writes the pins after the RPC query ends.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            var pending = new NativeList<FleetFocusRpc>(4, Allocator.Temp);
            var speakers = new NativeList<int>(4, Allocator.Temp);

            foreach (var (cmd, req, rpcEntity) in SystemAPI
                         .Query<RefRO<FleetFocusRpc>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                ecb.DestroyEntity(rpcEntity);

                Entity connection = req.ValueRO.SourceConnection;
                if (!em.HasComponent<NetworkId>(connection))
                    continue;

                int networkId = em.GetComponentData<NetworkId>(connection).Value;
                if (networkId <= 0)
                    continue;

                pending.Add(cmd.ValueRO);
                speakers.Add(networkId);
            }

            ecb.Playback(em);
            ecb.Dispose();

            // The seat snapshot is only needed when someone actually clicked.
            // Building that query every tick would be wasted work on an idle server.
            ShipCommandRoleSnapshot roles = default;
            bool haveRoles = false;
            if (pending.Length > 0)
            {
                using var roleQuery = em.CreateEntityQuery(typeof(ShipCommandRoleSnapshot));
                if (!roleQuery.IsEmptyIgnoreFilter)
                {
                    roles = roleQuery.GetSingleton<ShipCommandRoleSnapshot>();
                    haveRoles = true;
                }
            }

            for (int i = 0; i < pending.Length; i++)
                Apply(em, speakers[i], pending[i], haveRoles, roles);

            pending.Dispose();
            speakers.Dispose();
        }

        /// <summary>
        /// Rejects anyone who does not currently hold a command seat, then pins each
        /// accepted hull. The wire byte always gets the explicit flag so an all-off
        /// grid is not read back as "every job".
        /// </summary>
        static void Apply(
            EntityManager em,
            int speakerId,
            in FleetFocusRpc cmd,
            bool haveRoles,
            ShipCommandRoleSnapshot roles)
        {
            if (!haveRoles)
                return;
            if (!TryFindShip(em, speakerId, out _, out ShipState speakerState))
                return;
            if (speakerState.IsDead || speakerState.AwaitingTeamSelection || speakerState.Team == TeamId.None)
                return;
            if (!roles.HoldsCommandSeat(speakerState.Team, speakerId))
                return;

            int count = cmd.Count;
            if (count < 1)
                return;
            if (count > FleetFocusRpc.MaxIds)
                count = FleetFocusRpc.MaxIds;

            for (int i = 0; i < count; i++)
            {
                int id = cmd.IdAt(i);
                if (id <= 0)
                    continue;
                if (id != speakerId && !BotShipIds.IsBot(id))
                    continue;
                if (!TryFindShip(em, id, out Entity ship, out ShipState state))
                    continue;
                if (state.Team != speakerState.Team || state.Team == TeamId.None)
                    continue;

                byte wire = TheatricalAiFocusRules.ToWire((TheatricalAiFocus)cmd.MaskAt(i));
                BotShipAimLogic.WriteFocus(em, ship, wire);
                // A leftover "mine this rock" would hide the toggles. The grid is the program.
                BotStandingOrders.Clear(em, ship);
                if (!em.HasComponent<BotShipBrain>(ship))
                    continue;

                BotShipBrain brain = em.GetComponentData<BotShipBrain>(ship);
                brain.NextDecisionTime = 0f;
                em.SetComponentData(ship, brain);
            }
        }

        /// <summary>Linear ship scan. These RPCs are clicks, and ships are few.</summary>
        static bool TryFindShip(EntityManager em, int networkId, out Entity ship, out ShipState state)
        {
            ship = Entity.Null;
            state = default;
            if (networkId <= 0)
                return false;

            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                if (em.GetComponentData<GhostOwner>(entities[i]).NetworkId != networkId)
                    continue;
                ship = entities[i];
                state = em.GetComponentData<ShipState>(ship);
                return true;
            }

            return false;
        }
    }
}
