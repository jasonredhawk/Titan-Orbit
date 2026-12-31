using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: runs truces between two players, from the offer to the ten second goodbye.
    /// <para>
    /// [TITAN-ORBIT] Anyone may offer one to a player of another team: "You Ally" while pointing at
    /// their ship. It is only between those two. Their ships cannot hurt each other, but teammates,
    /// turrets, AI ships and jamming go on as before. Only a team truce
    /// (<see cref="TeamTruceSystem"/>) covers those.
    /// </para>
    /// <para>
    /// It ends ten seconds after either player says so, so nobody can shoot from inside a truce. It
    /// also ends when one of them leaves, when they land on the same team, or when the match is won.
    /// </para>
    /// AI ships make no deals of their own. If they did, one player could buy off a whole AI team.
    /// World: ServerSimulation. Does nothing until someone makes an offer.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(TeamTruceSystem))]
    public partial class PlayerTruceSystem : SystemBase
    {
        const double LookEverySeconds = 0.25d;

        /// <summary>How long an unanswered offer stays open.</summary>
        public const double OfferSeconds = 30d;

        /// <summary>Warning time before the two can hurt each other again.</summary>
        public const double GoodbyeSeconds = 10d;

        /// <summary>After a "no", the same player cannot ask again for this long.</summary>
        const double AskAgainSeconds = 30d;

        /// <summary>Everything about one pair of players.</summary>
        sealed class Deal
        {
            /// <summary>Player who made the offer.</summary>
            public int Asker;

            /// <summary>Player who was asked.</summary>
            public int Asked;

            public TrucePhase Phase;

            /// <summary>When the offer closes, or when an ending truce is over.</summary>
            public double Until;

            public bool IsBetween(int a, int b) => (Asker == a && Asked == b) || (Asker == b && Asked == a);
        }

        readonly List<Deal> _deals = new List<Deal>(8);

        /// <summary>When a refused player may ask again. Key: asker in the high half, asked in the low half.</summary>
        readonly Dictionary<long, double> _askAgainAt = new Dictionary<long, double>(8);

        /// <summary>Team of every player in the match. Filled only while there is something to do.</summary>
        readonly Dictionary<int, TeamId> _teams = new Dictionary<int, TeamId>(64);

        EntityQuery _ships;
        EntityQuery _commands;
        double _nextLook;

        /// <summary>Builds the queries and starts with a clean slate.</summary>
        protected override void OnCreate()
        {
            TeamTruces.ClearServerPlayers();
            _ships = GetEntityQuery(
                ComponentType.ReadOnly<ShipTag>(), ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>());
            _commands = GetEntityQuery(
                ComponentType.ReadOnly<PlayerTruceCommand>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>());
        }

        /// <summary>The next match must not inherit this one's truces.</summary>
        protected override void OnDestroy() => TeamTruces.ClearServerPlayers();

        /// <summary>Takes button presses, then applies requests and countdowns four times a second.</summary>
        protected override void OnUpdate()
        {
            if (!_commands.IsEmptyIgnoreFilter)
                TakeCommands();
            if (_deals.Count == 0 && TeamTruces.PlayerRequests.Count == 0)
                return;

            double now = SystemAPI.Time.ElapsedTime;
            if (now < _nextLook)
                return;
            _nextLook = now + LookEverySeconds;

            bool matchOver = SystemAPI.TryGetSingleton<MatchStateSingleton>(out var match)
                             && match.WinningTeam != TeamId.None;
            ReadTeams();

            // --- New requests ---
            for (int i = 0; i < TeamTruces.PlayerRequests.Count && !matchOver; i++)
                Handle(TeamTruces.PlayerRequests[i], now);
            TeamTruces.PlayerRequests.Clear();

            // --- Running deals --- Backwards, because closed ones are taken out.
            for (int i = _deals.Count - 1; i >= 0; i--)
            {
                Deal deal = _deals[i];
                bool timeIsUp = deal.Phase != TrucePhase.Active && now >= deal.Until;
                if (matchOver || timeIsUp || !MayDeal(deal.Asker, deal.Asked))
                    Close(deal, by: 0);
            }
        }

        /// <summary>
        /// Reads a chat sentence for a player truce: "You Ally" offers or accepts, "You Enemy" refuses or
        /// ends. <see cref="ShipCommsMeaning"/> decides which sentences count.
        /// </summary>
        /// <param name="speaker">Network id of the player who said it.</param>
        /// <param name="meaning">What the sentence means.</param>
        /// <param name="chosen">Ship the speaker picked with "You". 0 = nobody.</param>
        public static void ReadSentence(int speaker, in ShipCommsMeaning meaning, int chosen)
        {
            if (chosen > 0 && (meaning.OffersPlayerTruce || meaning.EndsPlayerTruce))
                TeamTruces.PlayerRequests.Add(new TeamTruces.PlayerRequest
                {
                    From = speaker, To = chosen, End = meaning.EndsPlayerTruce,
                });
        }

        /// <summary>Applies one offer, answer or ending.</summary>
        void Handle(in TeamTruces.PlayerRequest request, double now)
        {
            int from = request.From;
            int to = request.To;
            if (!MayDeal(from, to))
                return;
            Deal deal = Find(from, to);

            // --- Refuse, take back or end ---
            if (request.End)
            {
                if (deal == null || deal.Phase == TrucePhase.Ending)
                    return;
                if (deal.Phase == TrucePhase.Active)
                {
                    deal.Phase = TrucePhase.Ending;
                    deal.Until = now + GoodbyeSeconds;
                    Tell(deal, TrucePhase.Ending, from, (float)GoodbyeSeconds);
                    return;
                }

                if (deal.Asked == from)
                    _askAgainAt[AskKey(to, from)] = now + AskAgainSeconds;
                Close(deal, by: from);
                return;
            }

            // --- Accept ---
            if (deal != null)
            {
                if (deal.Phase != TrucePhase.Offered || deal.Asked != from)
                    return;
                deal.Phase = TrucePhase.Active;
                TeamTruces.SetPlayers(deal.Asker, deal.Asked, true);
                Tell(deal, TrucePhase.Active, from, 0f);
                return;
            }

            // --- Offer ---
            if (_askAgainAt.TryGetValue(AskKey(from, to), out double again) && now < again)
                return;
            // One open offer per player, so nobody can put a question on every screen at once.
            for (int i = _deals.Count - 1; i >= 0; i--)
            {
                if (_deals[i].Asker == from && _deals[i].Phase == TrucePhase.Offered)
                    Close(_deals[i], by: from);
            }

            deal = new Deal { Asker = from, Asked = to, Phase = TrucePhase.Offered, Until = now + OfferSeconds };
            _deals.Add(deal);
            Tell(deal, TrucePhase.Offered, from, (float)OfferSeconds);
        }

        /// <summary>Two people on different teams, both still in the match.</summary>
        bool MayDeal(int a, int b) =>
            a != b && !BotShipIds.IsBot(a) && !BotShipIds.IsBot(b)
            && _teams.TryGetValue(a, out TeamId teamA) && _teams.TryGetValue(b, out TeamId teamB)
            && teamA != teamB;

        /// <summary>Ends an offer or a truce and tells both players.</summary>
        void Close(Deal deal, int by)
        {
            TrucePhase how = deal.Phase == TrucePhase.Offered ? TrucePhase.Declined : TrucePhase.Over;
            TeamTruces.SetPlayers(deal.Asker, deal.Asked, false);
            _deals.Remove(deal);
            Tell(deal, how, by, 0f);
        }

        Deal Find(int a, int b)
        {
            for (int i = 0; i < _deals.Count; i++)
            {
                if (_deals[i].IsBetween(a, b))
                    return _deals[i];
            }

            return null;
        }

        static long AskKey(int asker, int asked) => ((long)asker << 32) | (uint)asked;

        /// <summary>Notes which team every ship is on. A player who left is simply missing.</summary>
        void ReadTeams()
        {
            _teams.Clear();
            using var owners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var ships = _ships.ToComponentDataArray<ShipState>(Allocator.Temp);
            for (int i = 0; i < ships.Length; i++)
            {
                if (!ships[i].AwaitingTeamSelection && ships[i].Team != TeamId.None)
                    _teams[owners[i].NetworkId] = ships[i].Team;
            }
        }

        /// <summary>
        /// Button presses. The sender is whoever owns the connection, so nobody can answer for someone
        /// else.
        /// </summary>
        void TakeCommands()
        {
            using var requests = _commands.ToEntityArray(Allocator.Temp);
            using var commands = _commands.ToComponentDataArray<PlayerTruceCommand>(Allocator.Temp);
            using var sources = _commands.ToComponentDataArray<ReceiveRpcCommandRequest>(Allocator.Temp);
            for (int i = 0; i < requests.Length; i++)
            {
                Entity connection = sources[i].SourceConnection;
                if (!EntityManager.Exists(connection) || !EntityManager.HasComponent<NetworkId>(connection))
                    continue;
                TeamTruces.PlayerRequests.Add(new TeamTruces.PlayerRequest
                {
                    From = EntityManager.GetComponentData<NetworkId>(connection).Value,
                    To = commands[i].OtherNetworkId,
                    End = commands[i].End != 0,
                });
            }

            EntityManager.DestroyEntity(requests);
        }

        /// <summary>Tells the two players, and nobody else: this is their own business.</summary>
        void Tell(Deal deal, TrucePhase phase, int by, float seconds)
        {
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            Send(ecb, deal.Asker, deal.Asked, phase, by, seconds);
            Send(ecb, deal.Asked, deal.Asker, phase, by, seconds);
            ecb.Playback(EntityManager);
            ecb.Dispose();
        }

        /// <summary>Sends the news to one player. Does nothing when that player has left.</summary>
        void Send(EntityCommandBuffer ecb, int to, int other, TrucePhase phase, int by, float seconds)
        {
            foreach (var (id, connection) in SystemAPI.Query<RefRO<NetworkId>>()
                         .WithAll<NetworkStreamInGame>().WithEntityAccess())
            {
                if (id.ValueRO.Value != to)
                    continue;
                Entity message = ecb.CreateEntity();
                ecb.AddComponent(message, new PlayerTruceRpc
                {
                    OtherNetworkId = other,
                    Phase = (byte)phase,
                    By = by == 0 ? (byte)0 : by == to ? (byte)1 : (byte)2,
                    Seconds = seconds,
                });
                ecb.AddComponent(message, new SendRpcCommandRequest { TargetConnection = connection });
                return;
            }
        }
    }

    /// <summary>
    /// Client: passes news about the player's own truces to <see cref="TruceFeed"/>. No visuals here.
    /// World: ClientSimulation.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial struct PlayerTruceClientSystem : ISystem
    {
        EntityQuery _news;

        /// <summary>[ECS/DOTS] The system sleeps until a message arrives.</summary>
        public void OnCreate(ref SystemState state)
        {
            _news = state.GetEntityQuery(
                ComponentType.ReadOnly<PlayerTruceRpc>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>());
            state.RequireForUpdate(_news);
        }

        /// <summary>Hands every message over and removes it.</summary>
        public void OnUpdate(ref SystemState state)
        {
            using var news = _news.ToComponentDataArray<PlayerTruceRpc>(Allocator.Temp);
            for (int i = 0; i < news.Length; i++)
                TruceFeed.Receive(news[i]);
            state.EntityManager.DestroyEntity(_news);
        }
    }
}
