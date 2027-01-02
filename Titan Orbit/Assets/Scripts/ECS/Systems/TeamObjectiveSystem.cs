using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Generation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>Tuning for team orders and their rewards. One place, so the server and the menus agree.</summary>
    public static class TeamObjectiveRules
    {
        /// <summary>
        /// Most orders one team can have at once: one per commander, and there are at most as many
        /// commanders as command seats. Also the most rows a player ever has to read.
        /// </summary>
        public const byte MaxOrders = TeamCommanderRules.Slots;

        /// <summary>
        /// How far past a planet's surface a teammate still counts as helping, in world units.
        /// Covers the orbit ring and the space where turrets and defenders fight.
        /// </summary>
        public const float HelpRange = 45f;

        /// <summary>Seconds near the planet before a pilot has earned a share. Flying past is not helping.</summary>
        public const float HelpSecondsForShare = 4f;

        /// <summary>Gems one press of the reward button adds, taken from that player's own bank.</summary>
        public const int RewardStep = 50;

        /// <summary>Most gems one order can hold. Keeps a rich player from draining their bank by mistake.</summary>
        public const int MaxReward = 1000;
    }

    /// <summary>
    /// Server: follows every team order from start to finish and tells that team about it.
    /// <para>
    /// A commander's sentence becomes a <see cref="BotTeamOrder"/> on the order list. This system
    /// watches that list. For each order it shares out the AI ships (<see cref="BotOrderSplit"/>),
    /// counts who is helping, decides when it is done, and pays any reward that players put on it.
    /// </para>
    /// <para>
    /// World: ServerSimulation. Looks twice a second, not every tick, and sends a message only when
    /// something changed (or every few seconds for players who just joined).
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Order messages ignore enemy-territory jamming on purpose. Jamming stops new
    /// words. It must not wipe the orders a pilot already had, or a team would forget its plan at the
    /// moment the attack starts. The order list holds a brand new order back until the pilot is clear.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(ShipCommsServerSystem))]
    public partial class TeamObjectiveSystem : SystemBase
    {
        const double LookEverySeconds = 0.5d;
        const double RepeatSeconds = 5d;

        /// <summary>One more than the highest <see cref="TeamId"/>, so a team can be used as an index.</summary>
        const int TeamSlots = 6;

        /// <summary>Gems one player added to an order, kept so a failed order can be refunded.</summary>
        struct Pledge
        {
            public int NetworkId;
            public int Gems;
        }

        /// <summary>
        /// What we know about one live order. A class, because the lists inside it are reused all match.
        /// Each team has four, and an order uses the one that matches its number.
        /// </summary>
        sealed class Goal
        {
            /// <summary>Order being followed, or 0 when this one is free.</summary>
            public int OrderId;
            public byte Number;
            public BotTaskKind Task;
            public byte UpgradeTarget;
            public int PlanetId;
            public int SubjectNetworkId;
            public int CommanderNetworkId;

            /// <summary>Server time the order runs out. Moves when the order is given again.</summary>
            public float EndsAt;
            public int StartLevel;
            public int Helping;
            public int TeamSize;
            public int AiShips;
            public int Reward;
            public double NextRepeat;

            /// <summary>Everyone near the planet at the last look, so each player can be told "you count".</summary>
            public readonly HashSet<int> Near = new HashSet<int>();

            /// <summary>Seconds each pilot has spent near the planet. Players only, no AI ships.</summary>
            public readonly Dictionary<int, float> HelpSeconds = new Dictionary<int, float>(12);

            public readonly List<Pledge> Pledges = new List<Pledge>(4);
        }

        readonly Goal[,] _goals = new Goal[TeamSlots, TeamObjectiveRules.MaxOrders];
        readonly Dictionary<int, int> _shares = new Dictionary<int, int>(12);
        EntityQuery _ships;
        EntityQuery _pilots;
        EntityQuery _planets;
        EntityQuery _commands;
        EntityQuery _connections;
        double _nextLook;

        /// <summary>Caches the queries once.</summary>
        protected override void OnCreate()
        {
            for (int team = 0; team < TeamSlots; team++)
            {
                for (int slot = 0; slot < TeamObjectiveRules.MaxOrders; slot++)
                    _goals[team, slot] = new Goal();
            }

            _ships = GetEntityQuery(
                ComponentType.ReadOnly<ShipTag>(), ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>(), ComponentType.ReadOnly<LocalTransform>());
            // Every ship the AI flies: spawned bots, and a player's ship while that player is away.
            _pilots = GetEntityQuery(
                ComponentType.ReadWrite<BotShipBrain>(), ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<GhostOwner>(), ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<LocalTransform>());
            _planets = GetEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(), ComponentType.ReadOnly<PlanetState>(),
                ComponentType.ReadOnly<LocalTransform>());
            _commands = GetEntityQuery(
                ComponentType.ReadOnly<TeamOrderCommand>(),
                ComponentType.ReadOnly<ReceiveRpcCommandRequest>());
            _connections = GetEntityQuery(
                ComponentType.ReadOnly<NetworkId>(), ComponentType.ReadOnly<NetworkStreamInGame>());
            RequireForUpdate<BotTeamOrders>();
            RequireForUpdate<MapStateSingleton>();
        }

        /// <summary>Answers button presses at once, then reviews every team's orders twice a second.</summary>
        protected override void OnUpdate()
        {
            if (!_commands.IsEmptyIgnoreFilter)
                TakeCommands();

            double now = SystemAPI.Time.ElapsedTime;
            if (now < _nextLook)
                return;
            _nextLook = now + LookEverySeconds;

            var map = SystemAPI.GetSingleton<MapStateSingleton>();
            int outMask = SystemAPI.TryGetSingleton<TeamStateSingleton>(out var teams) ? teams.EliminatedTeamsMask : 0;
            bool matchOver = SystemAPI.TryGetSingleton<MatchStateSingleton>(out var match)
                             && match.WinningTeam != TeamId.None;

            // A copy: sending messages below creates entities, which would break a direct view.
            using NativeArray<BotTeamOrder> orders = BotShipOrderLogic.CopyOrders(EntityManager);
            using var planets = _planets.ToComponentDataArray<PlanetState>(Allocator.Temp);
            using var planetPoses = _planets.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using var planetEntities = _planets.ToEntityArray(Allocator.Temp);
            using var owners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var ships = _ships.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var poses = _ships.ToComponentDataArray<LocalTransform>(Allocator.Temp);

            // Errands have no goal to judge, so they only need to go when their time is up.
            for (int i = 0; i < orders.Length; i++)
            {
                if (orders[i].LimitAudience != 0 && !orders[i].IsActive((float)now))
                    BotShipOrderLogic.Remove(EntityManager, orders[i].Id);
            }

            for (int t = 1; t < TeamSlots; t++)
            {
                TeamId team = (TeamId)t;
                bool playing = !matchOver && !TeamElimination.IsOut(outMask, team);
                if (playing)
                    ShareOutAiShips(orders, team, planets, planetPoses, map, (float)now);

                for (int slot = 0; slot < TeamObjectiveRules.MaxOrders; slot++)
                {
                    Goal goal = _goals[t, slot];
                    int index = IndexOfOrder(orders, team, slot + 1);

                    // --- The order is gone, or a new one took its number ---
                    if (goal.OrderId != 0 && (index < 0 || orders[index].Id != goal.OrderId))
                        Drop(goal, team, now);
                    if (index < 0)
                        continue;

                    BotTeamOrder order = orders[index];
                    if (!playing)
                    {
                        if (goal.OrderId != 0)
                            Finish(goal, team, TeamObjectiveStatus.Ended, now);
                        BotShipOrderLogic.Remove(EntityManager, order.Id);
                        continue;
                    }

                    bool isNew = goal.OrderId == 0;
                    if (isNew)
                        Begin(goal, order, planets);

                    // Given again: the same order with more time.
                    bool changed = isNew || goal.EndsAt != order.ExpireTime;
                    goal.EndsAt = order.ExpireTime;

                    // --- Who is on it ---
                    int planetIndex = IndexOf(planets, goal.PlanetId);
                    int helpingBefore = goal.Helping;
                    int sizeBefore = goal.TeamSize;
                    int aiBefore = goal.AiShips;
                    CountHelpers(goal, team, planetIndex, planets, planetPoses, owners, ships, poses, map);
                    goal.AiShips = CountAiShips(order);
                    changed |= goal.Helping != helpingBefore || goal.TeamSize != sizeBefore || goal.AiShips != aiBefore;

                    // --- Done, over, or still going ---
                    bool turretsBuilt = planetIndex >= 0 && goal.Task == BotTaskKind.Upgrade
                                        && goal.UpgradeTarget == BotUpgradeNoun.Turret
                                        && PlanetTurrets.AllAtCap(EntityManager, planetEntities[planetIndex]);
                    TeamObjectiveStatus status = Judge(goal, team, planetIndex, planets, turretsBuilt, now);
                    if (status != TeamObjectiveStatus.Active)
                    {
                        // The AI ships on it are free again, and join the orders that are left.
                        Finish(goal, team, status, now);
                        BotShipOrderLogic.Remove(EntityManager, order.Id);
                    }
                    else if (changed || now >= goal.NextRepeat)
                    {
                        Announce(goal, team, TeamObjectiveStatus.Active, now);
                    }
                }
            }
        }

        /// <summary>
        /// Splits one team's AI ships evenly between its live orders and writes the answer into each
        /// ship's memory. Ships busy with an errand are left out.
        /// </summary>
        void ShareOutAiShips(
            NativeArray<BotTeamOrder> orders, TeamId team, NativeArray<PlanetState> planets,
            NativeArray<LocalTransform> planetPoses, in MapStateSingleton map, float now)
        {
            // --- The team's orders, oldest first ---
            var jobs = new NativeList<BotOrderSplit.Job>(TeamObjectiveRules.MaxOrders, Allocator.Temp);
            for (int i = 0; i < orders.Length; i++)
            {
                BotTeamOrder order = orders[i];
                if (order.Team != team || order.LimitAudience != 0 || !order.IsActive(now))
                    continue;
                int planet = IndexOf(planets, order.PlanetId);
                jobs.Add(new BotOrderSplit.Job
                {
                    Id = order.Id,
                    Target = planet >= 0 ? planetPoses[planet].Position : order.Waypoint,
                    HasTarget = order.Task != BotTaskKind.Mine && order.Task != BotTaskKind.Deposit
                                && (planet >= 0 || order.Task != BotTaskKind.Upgrade),
                    NeedsTroops = order.Task == BotTaskKind.Transport,
                });
            }

            if (jobs.Length == 0)
            {
                jobs.Dispose();
                return;
            }

            // --- The team's free AI ships ---
            // A destroyed ship keeps its place, so the others do not swap orders while it respawns.
            using var entities = _pilots.ToEntityArray(Allocator.Temp);
            using var brains = _pilots.ToComponentDataArray<BotShipBrain>(Allocator.Temp);
            using var owners = _pilots.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var ships = _pilots.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var poses = _pilots.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            var pilots = new NativeList<BotOrderSplit.Pilot>(entities.Length, Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                BotShipBrain brain = brains[i];
                if (ships[i].Team != team || ships[i].AwaitingTeamSelection
                    || BotOrderSplit.IsOnErrand(orders, team, owners[i].NetworkId, brain, now))
                    continue;

                BotTeamOrder current = FindOrder(orders, brain.AssignedOrderId);
                pilots.Add(new BotOrderSplit.Pilot
                {
                    Ship = entities[i],
                    Position = poses[i].Position,
                    OrderId = brain.AssignedOrderId,
                    Finished = BotOrderSplit.IsFinished(current, brain),
                    Hauling = current.Task == BotTaskKind.Transport && ships[i].CurrentPeople > 0,
                    HasTroops = ships[i].CurrentPeople > 0,
                });
            }

            BotOrderSplit.Balance(jobs.AsArray(), pilots.AsArray(), map.MapWidth, map.MapHeight);

            for (int i = 0; i < pilots.Length; i++)
            {
                var brain = EntityManager.GetComponentData<BotShipBrain>(pilots[i].Ship);
                if (brain.AssignedOrderId == pilots[i].OrderId)
                    continue;
                brain.AssignedOrderId = pilots[i].OrderId;
                EntityManager.SetComponentData(pilots[i].Ship, brain);
            }

            pilots.Dispose();
            jobs.Dispose();
        }

        /// <summary>AI ships that hold this order and still have work to do for it.</summary>
        int CountAiShips(in BotTeamOrder order)
        {
            using var brains = _pilots.ToComponentDataArray<BotShipBrain>(Allocator.Temp);
            int count = 0;
            for (int i = 0; i < brains.Length; i++)
            {
                if (brains[i].AssignedOrderId == order.Id && !BotOrderSplit.IsFinished(order, brains[i]))
                    count++;
            }

            return count;
        }

        /// <summary>Starts following a new order.</summary>
        static void Begin(Goal goal, in BotTeamOrder order, NativeArray<PlanetState> planets)
        {
            int index = IndexOf(planets, order.PlanetId);
            goal.OrderId = order.Id;
            goal.Number = order.Number;
            goal.Task = order.Task;
            goal.UpgradeTarget = order.UpgradeTarget;
            goal.PlanetId = index >= 0 ? order.PlanetId : 0;
            goal.SubjectNetworkId = order.SubjectNetworkId;
            goal.CommanderNetworkId = order.CommanderNetworkId;
            goal.StartLevel = index >= 0 ? planets[index].PlanetLevel : 0;
            goal.Helping = 0;
            goal.AiShips = 0;
            goal.Near.Clear();
            goal.HelpSeconds.Clear();
        }

        /// <summary>
        /// Counts living teammates near the order's planet, and adds to each player's time there.
        /// </summary>
        static void CountHelpers(
            Goal goal, TeamId team, int planetIndex,
            NativeArray<PlanetState> planets, NativeArray<LocalTransform> planetPoses,
            NativeArray<GhostOwner> owners, NativeArray<ShipState> ships, NativeArray<LocalTransform> poses,
            in MapStateSingleton map)
        {
            goal.Helping = 0;
            goal.TeamSize = 0;
            goal.Near.Clear();
            float reach = 0f;
            float3 center = default;
            if (planetIndex >= 0)
            {
                center = planetPoses[planetIndex].Position;
                reach = planetPoses[planetIndex].Scale * 0.5f + TeamObjectiveRules.HelpRange;
            }

            for (int i = 0; i < ships.Length; i++)
            {
                if (ships[i].Team != team || ships[i].AwaitingTeamSelection)
                    continue;
                goal.TeamSize++;
                if (planetIndex < 0 || ships[i].IsDead)
                    continue;

                // Torus distance: a planet just across the map edge is close, not far.
                if (ToroidalMapEcs.ToroidalDistance(poses[i].Position, center, map.MapWidth, map.MapHeight) > reach)
                    continue;

                goal.Helping++;
                int id = owners[i].NetworkId;
                if (BotShipIds.IsBot(id))
                    continue;
                goal.Near.Add(id);
                goal.HelpSeconds.TryGetValue(id, out float seconds);
                goal.HelpSeconds[id] = seconds + (float)LookEverySeconds;
            }
        }

        /// <summary>Decides whether the goal is met, over, or still going.</summary>
        /// <param name="turretsBuilt">True when this is a turret order and none of them can grow further.</param>
        static TeamObjectiveStatus Judge(
            Goal goal, TeamId team, int planetIndex, NativeArray<PlanetState> planets, bool turretsBuilt, double now)
        {
            bool ours = planetIndex >= 0 && planets[planetIndex].Ownership == team;
            bool expired = now >= goal.EndsAt;
            if (planetIndex < 0)
                return expired ? TeamObjectiveStatus.Ended : TeamObjectiveStatus.Active;

            switch (goal.Task)
            {
                case BotTaskKind.Attack:
                case BotTaskKind.Transport:
                    if (ours)
                        return TeamObjectiveStatus.Done;
                    // A truce started with the owner. Nobody can land troops there any more.
                    if (goal.Task == BotTaskKind.Transport &&
                        TeamTruces.AtPeaceOnServer(planets[planetIndex].Ownership, team))
                        return TeamObjectiveStatus.Ended;
                    break;

                case BotTaskKind.Defend:
                case BotTaskKind.Regroup:
                    // Holding it to the end is the win. Losing it ends the goal at once.
                    // Regroup also runs to the end, so ships that are already there wait for the rest.
                    if (!ours)
                        return TeamObjectiveStatus.Ended;
                    if (expired)
                        return TeamObjectiveStatus.Done;
                    break;

                case BotTaskKind.Upgrade:
                    // Nobody can pay gems into a planet that was lost.
                    if (!ours)
                        return TeamObjectiveStatus.Ended;
                    if (turretsBuilt || (goal.UpgradeTarget == BotUpgradeNoun.Planet
                                         && planets[planetIndex].PlanetLevel > goal.StartLevel))
                        return TeamObjectiveStatus.Done;
                    break;
            }

            return expired ? TeamObjectiveStatus.Ended : TeamObjectiveStatus.Active;
        }

        /// <summary>
        /// Forgets an order that was cancelled or replaced. The reward goes back, and the row
        /// disappears from the team's list. There is no "over" message, because a commander chose this.
        /// <para>
        /// AI ships already moved to another order when there is one. When there is none, because the
        /// commander's new order is for a single ship, the others must still stop working on this one.
        /// </para>
        /// </summary>
        void Drop(Goal goal, TeamId team, double now)
        {
            StandDown(goal);
            RefundAll(goal);
            Announce(goal, team, TeamObjectiveStatus.None, now);
            goal.OrderId = 0;
        }

        /// <summary>Closes an order: pays helpers when it was met, refunds the reward when it was not.</summary>
        void Finish(Goal goal, TeamId team, TeamObjectiveStatus status, double now)
        {
            _shares.Clear();
            if (status == TeamObjectiveStatus.Done)
                PayHelpers(goal, team);
            else
                RefundAll(goal);

            Announce(goal, team, status, now);
            goal.OrderId = 0;
            goal.Reward = 0;
            goal.Pledges.Clear();
            _shares.Clear();
        }

        /// <summary>
        /// Splits the reward evenly between players who really helped. Players who put gems in do not
        /// get their own gems back this way. Anything that cannot be split goes back to them.
        /// </summary>
        void PayHelpers(Goal goal, TeamId team)
        {
            if (goal.Reward <= 0)
                return;

            foreach (var pair in goal.HelpSeconds)
            {
                if (pair.Value < TeamObjectiveRules.HelpSecondsForShare)
                    continue;
                bool paidIn = false;
                for (int i = 0; i < goal.Pledges.Count; i++)
                    paidIn |= goal.Pledges[i].NetworkId == pair.Key;
                if (!paidIn)
                    _shares[pair.Key] = 0;
            }

            if (_shares.Count == 0)
            {
                RefundAll(goal);
                return;
            }

            int share = goal.Reward / _shares.Count;
            int left = goal.Reward - share * _shares.Count;
            foreach (var pair in goal.HelpSeconds)
            {
                if (!_shares.ContainsKey(pair.Key) || share <= 0)
                    continue;
                _shares[pair.Key] = share;
                ContributedGemsLogic.AddForPlayer(EntityManager, pair.Key, share);
            }

            if (left > 0)
                ContributedGemsLogic.RefundForPlayer(EntityManager, goal.Pledges[0].NetworkId, left);
        }

        /// <summary>Gives every pledged gem back to the player who put it in.</summary>
        void RefundAll(Goal goal)
        {
            for (int i = 0; i < goal.Pledges.Count; i++)
                ContributedGemsLogic.RefundForPlayer(EntityManager, goal.Pledges[i].NetworkId, goal.Pledges[i].Gems);
            goal.Pledges.Clear();
            goal.Reward = 0;
        }

        /// <summary>
        /// Handles the two buttons on an order row. Any teammate may put their own banked gems on an
        /// order. Only the player who gave it may cancel it. The order id must still match, so a
        /// click that arrives late cannot touch the wrong order.
        /// </summary>
        void TakeCommands()
        {
            using var requests = _commands.ToEntityArray(Allocator.Temp);
            using var commands = _commands.ToComponentDataArray<TeamOrderCommand>(Allocator.Temp);
            using var sources = _commands.ToComponentDataArray<ReceiveRpcCommandRequest>(Allocator.Temp);
            using var owners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var ships = _ships.ToComponentDataArray<ShipState>(Allocator.Temp);

            for (int i = 0; i < requests.Length; i++)
            {
                Entity connection = sources[i].SourceConnection;
                if (!EntityManager.Exists(connection) || !EntityManager.HasComponent<NetworkId>(connection))
                    continue;
                int id = EntityManager.GetComponentData<NetworkId>(connection).Value;

                TeamId team = TeamId.None;
                for (int s = 0; s < owners.Length; s++)
                {
                    if (owners[s].NetworkId == id && !ships[s].AwaitingTeamSelection)
                        team = ships[s].Team;
                }

                Goal goal = FindGoal(team, commands[i].OrderId);
                if (goal == null)
                    continue;

                if (commands[i].Cancel != 0)
                {
                    if (goal.CommanderNetworkId != id)
                        continue;
                    // The next look, right after this, sees that it is gone and refunds the reward.
                    BotShipOrderLogic.Remove(EntityManager, goal.OrderId);
                    StandDown(goal);
                    _nextLook = 0d;
                    continue;
                }

                if (goal.PlanetId != 0)
                    AddReward(goal, team, id);
            }

            EntityManager.DestroyEntity(requests);
        }

        /// <summary>
        /// Tells the AI ships on a cancelled or replaced order to stop, wherever they are with it.
        /// A ship that is busy with an errand is left alone, because that is what it works on now.
        /// </summary>
        void StandDown(Goal goal)
        {
            float now = (float)SystemAPI.Time.ElapsedTime;
            using NativeArray<BotTeamOrder> orders = BotShipOrderLogic.CopyOrders(EntityManager);
            using var entities = _pilots.ToEntityArray(Allocator.Temp);
            using var brains = _pilots.ToComponentDataArray<BotShipBrain>(Allocator.Temp);
            using var owners = _pilots.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var ships = _pilots.ToComponentDataArray<ShipState>(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                BotShipBrain brain = brains[i];
                if (brain.AssignedOrderId != goal.OrderId
                    || BotOrderSplit.IsOnErrand(orders, ships[i].Team, owners[i].NetworkId, brain, now))
                    continue;
                BotOrderSplit.StandDown(goal.Task, goal.PlanetId, ref brain, now);
                EntityManager.SetComponentData(entities[i], brain);
            }
        }

        /// <summary>Moves one step of gems from a player's bank onto an order, if they can pay.</summary>
        void AddReward(Goal goal, TeamId team, int networkId)
        {
            int gems = math.min(TeamObjectiveRules.RewardStep, TeamObjectiveRules.MaxReward - goal.Reward);
            if (gems <= 0 || !ContributedGemsLogic.TrySpendForPlayer(EntityManager, networkId, gems))
                return;

            goal.Reward += gems;
            int found = goal.Pledges.FindIndex(p => p.NetworkId == networkId);
            if (found >= 0)
                goal.Pledges[found] = new Pledge { NetworkId = networkId, Gems = goal.Pledges[found].Gems + gems };
            else
                goal.Pledges.Add(new Pledge { NetworkId = networkId, Gems = gems });
            Announce(goal, team, TeamObjectiveStatus.Active, SystemAPI.Time.ElapsedTime);
        }

        /// <summary>One of a team's live orders by id, or null when it is already over.</summary>
        Goal FindGoal(TeamId team, int orderId)
        {
            int t = (int)team;
            if (orderId == 0 || t < 1 || t >= TeamSlots)
                return null;
            for (int slot = 0; slot < TeamObjectiveRules.MaxOrders; slot++)
            {
                if (_goals[t, slot].OrderId == orderId)
                    return _goals[t, slot];
            }

            return null;
        }

        /// <summary>
        /// Sends one order to each player on the team, with that player's own share and "you are
        /// helping" filled in.
        /// </summary>
        void Announce(Goal goal, TeamId team, TeamObjectiveStatus status, double now)
        {
            goal.NextRepeat = now + RepeatSeconds;
            var rpc = new TeamObjectiveRpc
            {
                Status = (byte)status,
                OrderId = goal.OrderId,
                Number = goal.Number,
                AiShips = (byte)math.min(255, goal.AiShips),
                Task = (byte)goal.Task,
                UpgradeTarget = goal.UpgradeTarget,
                PlanetId = goal.PlanetId,
                SubjectNetworkId = goal.SubjectNetworkId,
                CommanderNetworkId = goal.CommanderNetworkId,
                SecondsLeft = (float)math.max(0d, goal.EndsAt - now),
                Helping = (byte)math.min(255, goal.Helping),
                TeamSize = (byte)math.min(255, goal.TeamSize),
                Reward = goal.Reward,
            };

            using var owners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var ships = _ships.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var connections = _connections.ToEntityArray(Allocator.Temp);
            using var ids = _connections.ToComponentDataArray<NetworkId>(Allocator.Temp);
            for (int c = 0; c < connections.Length; c++)
            {
                for (int s = 0; s < owners.Length; s++)
                {
                    if (owners[s].NetworkId != ids[c].Value || ships[s].Team != team)
                        continue;
                    rpc.YouHelp = goal.Near.Contains(ids[c].Value) ? (byte)1 : (byte)0;
                    rpc.YourShare = _shares.TryGetValue(ids[c].Value, out int share) ? share : 0;
                    Entity message = EntityManager.CreateEntity();
                    EntityManager.AddComponentData(message, rpc);
                    EntityManager.AddComponentData(
                        message, new SendRpcCommandRequest { TargetConnection = connections[c] });
                    break;
                }
            }
        }

        /// <summary>The live team order with this number, or -1.</summary>
        static int IndexOfOrder(NativeArray<BotTeamOrder> orders, TeamId team, int number)
        {
            for (int i = 0; i < orders.Length; i++)
            {
                if (orders[i].Team == team && orders[i].Number == number)
                    return i;
            }

            return -1;
        }

        /// <summary>The live order with this id, or an empty one.</summary>
        static BotTeamOrder FindOrder(NativeArray<BotTeamOrder> orders, int orderId)
        {
            for (int i = 0; i < orders.Length; i++)
            {
                if (orders[i].Id == orderId && orderId != 0)
                    return orders[i];
            }

            return default;
        }

        static int IndexOf(NativeArray<PlanetState> planets, int planetId)
        {
            if (planetId <= 0)
                return -1;
            for (int i = 0; i < planets.Length; i++)
            {
                if (planets[i].PlanetId == planetId)
                    return i;
            }

            return -1;
        }
    }

    /// <summary>
    /// Client: stores each <see cref="TeamObjectiveRpc"/> in <see cref="TeamObjectiveFeed"/>.
    /// No visuals here; <c>TeamOrderList</c> draws the rows. World: ClientSimulation.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial struct TeamObjectiveClientSystem : ISystem
    {
        /// <summary>Drains the messages. They are rare, so most frames this query is empty.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            foreach (var (rpc, entity) in SystemAPI
                         .Query<RefRO<TeamObjectiveRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>()
                         .WithEntityAccess())
            {
                TeamObjectiveFeed.Receive(rpc.ValueRO);
                ecb.DestroyEntity(entity);
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }
    }
}
