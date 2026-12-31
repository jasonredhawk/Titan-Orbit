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
    /// <summary>Tuning for team goals and their rewards. One place, so the server and the menus agree.</summary>
    public static class TeamObjectiveRules
    {
        /// <summary>
        /// How far past a planet's surface a teammate still counts as helping, in world units.
        /// Covers the orbit ring and the space where turrets and defenders fight.
        /// </summary>
        public const float HelpRange = 45f;

        /// <summary>Seconds near the planet before a pilot has earned a share. Flying past is not helping.</summary>
        public const float HelpSecondsForShare = 4f;

        /// <summary>Gems one press of the reward button adds, taken from that player's own bank.</summary>
        public const int RewardStep = 50;

        /// <summary>Most gems one goal can hold. Keeps a rich player from draining their bank by mistake.</summary>
        public const int MaxReward = 1000;
    }

    /// <summary>
    /// Server: keeps one lasting goal per team and tells that team about it.
    /// <para>
    /// A commander's sentence already becomes a <see cref="BotTeamOrder"/> that AI ships follow. This
    /// system watches those orders, turns each new team-wide one into a goal, counts who is helping,
    /// decides when it is done, and pays any reward that players put on it.
    /// </para>
    /// <para>
    /// World: ServerSimulation. Looks twice a second, not every tick, and sends a message only when
    /// something changed (or every few seconds for players who just joined).
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Goal messages ignore enemy-territory jamming on purpose. Jamming stops new
    /// words. It must not wipe the order a pilot already had, or a team would forget its plan at the
    /// moment the attack starts. The goal card holds a brand new order back until the pilot is clear.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(ShipCommsServerSystem))]
    public partial class TeamObjectiveSystem : SystemBase
    {
        const double LookEverySeconds = 0.5d;
        const double RepeatSeconds = 5d;

        /// <summary>Gems one player added to a goal, kept so a failed goal can be refunded.</summary>
        struct Pledge
        {
            public int NetworkId;
            public int Gems;
        }

        /// <summary>One team's live goal. A class, because the lists inside it are reused all match.</summary>
        sealed class Goal
        {
            public bool Active;
            public BotTaskKind Task;
            public byte UpgradeTarget;
            public int PlanetId;
            public int SubjectNetworkId;
            public int CommanderNetworkId;
            public double EndsAt;
            public int StartLevel;
            public int Helping;
            public int TeamSize;
            public int Reward;
            public double NextRepeat;

            /// <summary>Expire time of the last order looked at. A new order always has a new one.</summary>
            public float SeenOrder;

            /// <summary>Seconds each pilot has spent near the planet. Players only, no AI ships.</summary>
            public readonly Dictionary<int, float> HelpSeconds = new Dictionary<int, float>(12);

            public readonly List<Pledge> Pledges = new List<Pledge>(4);
        }

        readonly Goal[] _goals = new Goal[6];
        readonly Dictionary<int, int> _shares = new Dictionary<int, int>(12);
        EntityQuery _ships;
        EntityQuery _planets;
        EntityQuery _rewards;
        double _nextLook;

        /// <summary>Caches the queries once.</summary>
        protected override void OnCreate()
        {
            for (int i = 0; i < _goals.Length; i++)
                _goals[i] = new Goal();
            _ships = GetEntityQuery(
                ComponentType.ReadOnly<ShipTag>(), ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>(), ComponentType.ReadOnly<LocalTransform>());
            _planets = GetEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(), ComponentType.ReadOnly<PlanetState>(),
                ComponentType.ReadOnly<LocalTransform>());
            _rewards = GetEntityQuery(
                ComponentType.ReadOnly<AddOrderRewardCommand>(),
                ComponentType.ReadOnly<ReceiveRpcCommandRequest>());
            RequireForUpdate<BotTeamOrders>();
            RequireForUpdate<MapStateSingleton>();
        }

        /// <summary>Takes in rewards at once, then reviews every team's goal twice a second.</summary>
        protected override void OnUpdate()
        {
            if (!_rewards.IsEmptyIgnoreFilter)
                TakeRewards();

            double now = SystemAPI.Time.ElapsedTime;
            if (now < _nextLook)
                return;
            _nextLook = now + LookEverySeconds;

            var orders = SystemAPI.GetSingleton<BotTeamOrders>();
            var map = SystemAPI.GetSingleton<MapStateSingleton>();
            int outMask = SystemAPI.TryGetSingleton<TeamStateSingleton>(out var teams) ? teams.EliminatedTeamsMask : 0;
            bool matchOver = SystemAPI.TryGetSingleton<MatchStateSingleton>(out var match)
                             && match.WinningTeam != TeamId.None;

            using var planets = _planets.ToComponentDataArray<PlanetState>(Allocator.Temp);
            using var planetPoses = _planets.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using var owners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var ships = _ships.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var poses = _ships.ToComponentDataArray<LocalTransform>(Allocator.Temp);

            for (int t = 1; t < _goals.Length; t++)
            {
                TeamId team = (TeamId)t;
                Goal goal = _goals[t];

                if (matchOver || TeamElimination.IsOut(outMask, team))
                {
                    if (goal.Active)
                        Finish(goal, team, TeamObjectiveStatus.Ended, now);
                    continue;
                }

                // --- A new order replaces the old goal ---
                // Orders for a few circled ships are private errands, not a team goal.
                BotTeamOrder order = orders.Get(team);
                if (order.IsActive((float)now) && order.ExpireTime != goal.SeenOrder)
                {
                    goal.SeenOrder = order.ExpireTime;
                    if (order.LimitAudience == 0)
                        Begin(goal, team, order, planets, now);
                }

                if (!goal.Active)
                    continue;

                int planetIndex = IndexOf(planets, goal.PlanetId);
                int helpingBefore = goal.Helping;
                int sizeBefore = goal.TeamSize;
                CountHelpers(goal, team, planetIndex, planets, planetPoses, owners, ships, poses, map);

                // --- Done, over, or still going ---
                TeamObjectiveStatus status = Judge(goal, team, planetIndex, planets, now);
                if (status != TeamObjectiveStatus.Active)
                    Finish(goal, team, status, now);
                else if (goal.Helping != helpingBefore || goal.TeamSize != sizeBefore || now >= goal.NextRepeat)
                    Announce(goal, team, TeamObjectiveStatus.Active, now);
            }
        }

        /// <summary>Starts a goal from a fresh order. The same order given twice keeps its reward and helpers.</summary>
        void Begin(Goal goal, TeamId team, in BotTeamOrder order, NativeArray<PlanetState> planets, double now)
        {
            bool same = goal.Active && goal.Task == order.Task && goal.PlanetId == order.PlanetId
                        && goal.UpgradeTarget == order.UpgradeTarget
                        && goal.SubjectNetworkId == order.SubjectNetworkId;
            goal.EndsAt = order.ExpireTime;
            goal.CommanderNetworkId = order.CommanderNetworkId;
            if (same)
            {
                Announce(goal, team, TeamObjectiveStatus.Active, now);
                return;
            }

            if (goal.Active)
                RefundAll(goal);

            // Ordering the capture of a planet that is already ours is done before it starts.
            int index = IndexOf(planets, order.PlanetId);
            bool ours = index >= 0 && planets[index].Ownership == team;
            bool isCapture = order.Task == BotTaskKind.Attack || order.Task == BotTaskKind.Transport;
            goal.Active = !(isCapture && ours);
            goal.Task = order.Task;
            goal.UpgradeTarget = order.UpgradeTarget;
            goal.PlanetId = index >= 0 ? order.PlanetId : 0;
            goal.SubjectNetworkId = order.SubjectNetworkId;
            goal.StartLevel = index >= 0 ? planets[index].PlanetLevel : 0;
            goal.Helping = 0;
            goal.HelpSeconds.Clear();
            Announce(goal, team, goal.Active ? TeamObjectiveStatus.Active : TeamObjectiveStatus.None, now);
        }

        /// <summary>Counts living teammates near the goal planet, and adds to each player's time there.</summary>
        static void CountHelpers(
            Goal goal, TeamId team, int planetIndex,
            NativeArray<PlanetState> planets, NativeArray<LocalTransform> planetPoses,
            NativeArray<GhostOwner> owners, NativeArray<ShipState> ships, NativeArray<LocalTransform> poses,
            in MapStateSingleton map)
        {
            goal.Helping = 0;
            goal.TeamSize = 0;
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
                goal.HelpSeconds.TryGetValue(id, out float seconds);
                goal.HelpSeconds[id] = seconds + (float)LookEverySeconds;
            }
        }

        /// <summary>Decides whether the goal is met, over, or still going.</summary>
        static TeamObjectiveStatus Judge(
            Goal goal, TeamId team, int planetIndex, NativeArray<PlanetState> planets, double now)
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
                    break;

                case BotTaskKind.Defend:
                    // Holding it to the end is the win. Losing it ends the goal at once.
                    if (!ours)
                        return TeamObjectiveStatus.Ended;
                    if (expired)
                        return TeamObjectiveStatus.Done;
                    break;

                case BotTaskKind.Upgrade:
                    if (goal.UpgradeTarget == BotUpgradeNoun.Planet
                        && planets[planetIndex].PlanetLevel > goal.StartLevel)
                        return TeamObjectiveStatus.Done;
                    break;
            }

            return expired ? TeamObjectiveStatus.Ended : TeamObjectiveStatus.Active;
        }

        /// <summary>Closes the goal: pays helpers when it was met, refunds the reward when it was not.</summary>
        void Finish(Goal goal, TeamId team, TeamObjectiveStatus status, double now)
        {
            _shares.Clear();
            if (status == TeamObjectiveStatus.Done)
                PayHelpers(goal, team);
            else
                RefundAll(goal);

            goal.Active = false;
            Announce(goal, team, status, now);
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
        /// Players may put their own banked gems on the team's current goal. The planet must match,
        /// so a click that arrives after the order changed cannot fund the wrong thing.
        /// </summary>
        void TakeRewards()
        {
            using var requests = _rewards.ToEntityArray(Allocator.Temp);
            using var commands = _rewards.ToComponentDataArray<AddOrderRewardCommand>(Allocator.Temp);
            using var sources = _rewards.ToComponentDataArray<ReceiveRpcCommandRequest>(Allocator.Temp);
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

                int t = (int)team;
                if (t < 1 || t >= _goals.Length)
                    continue;
                Goal goal = _goals[t];
                if (!goal.Active || goal.PlanetId == 0 || goal.PlanetId != commands[i].PlanetId)
                    continue;

                int gems = math.min(TeamObjectiveRules.RewardStep, TeamObjectiveRules.MaxReward - goal.Reward);
                if (gems <= 0 || !ContributedGemsLogic.TrySpendForPlayer(EntityManager, id, gems))
                    continue;

                goal.Reward += gems;
                int found = goal.Pledges.FindIndex(p => p.NetworkId == id);
                if (found >= 0)
                    goal.Pledges[found] = new Pledge { NetworkId = id, Gems = goal.Pledges[found].Gems + gems };
                else
                    goal.Pledges.Add(new Pledge { NetworkId = id, Gems = gems });
                Announce(goal, team, TeamObjectiveStatus.Active, SystemAPI.Time.ElapsedTime);
            }

            EntityManager.DestroyEntity(requests);
        }

        /// <summary>Sends the goal to each player on the team, with that player's own share filled in.</summary>
        void Announce(Goal goal, TeamId team, TeamObjectiveStatus status, double now)
        {
            goal.NextRepeat = now + RepeatSeconds;
            var rpc = new TeamObjectiveRpc
            {
                Status = (byte)status,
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
            using var links = EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<NetworkId>(), ComponentType.ReadOnly<NetworkStreamInGame>());
            using var connections = links.ToEntityArray(Allocator.Temp);
            using var ids = links.ToComponentDataArray<NetworkId>(Allocator.Temp);
            for (int c = 0; c < connections.Length; c++)
            {
                for (int s = 0; s < owners.Length; s++)
                {
                    if (owners[s].NetworkId != ids[c].Value || ships[s].Team != team)
                        continue;
                    rpc.YourShare = _shares.TryGetValue(ids[c].Value, out int share) ? share : 0;
                    Entity message = EntityManager.CreateEntity();
                    EntityManager.AddComponentData(message, rpc);
                    EntityManager.AddComponentData(
                        message, new SendRpcCommandRequest { TargetConnection = connections[c] });
                    break;
                }
            }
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
    /// No visuals here; <c>TeamObjectivePresenter</c> draws the card. World: ClientSimulation.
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
