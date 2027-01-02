using TitanOrbit.Core;
using TitanOrbit.Data;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: runs truces between teams, from the offer to the ten second goodbye.
    /// <para>
    /// A truce starts when both teams ask for it. One commander says "Red Ally" (or presses OFFER
    /// TRUCE on a Red planet), and Red answers the same way. It ends ten seconds after either side
    /// says so, after one side keeps shooting the other's turrets or moons, or when only two teams are
    /// left, because only one team can win. Until it is over, neither side can land troops on the
    /// other's planets (see <see cref="PeopleTransportDispatchSystem"/>).
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Two rules keep this fair in a match with five teams. Only commanders can offer,
    /// accept and end a truce. And a team has <b>one truce at a time</b>, so at most two teams can work
    /// together and nobody has to fight four at once. A team may ask several others. The first one that
    /// says yes gets it, and the other offers close. A commander who asks while either team already has
    /// a truce is told so. Truces between two players have no such limit.
    /// See <see cref="PlayerTruceSystem"/>.
    /// </para>
    /// <para>
    /// AI-only teams answer by one simple rule: never help the team that is already ahead.
    /// </para>
    /// World: ServerSimulation. Looks four times a second and is idle work when nobody uses truces.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(ShipCommsServerSystem))]
    public partial class TeamTruceSystem : SystemBase
    {
        const double LookEverySeconds = 0.25d;

        /// <summary>How long an unanswered offer stays open.</summary>
        const double OfferSeconds = 60d;

        /// <summary>Warning time before ships and turrets can hurt each other again.</summary>
        const double GoodbyeSeconds = 10d;

        /// <summary>AI teams wait this long, so an answer reads as a decision.</summary>
        const double AiAnswerSeconds = 3d;

        /// <summary>Active truces are repeated this often, for players who just joined.</summary>
        const double RepeatSeconds = 5d;

        /// <summary>
        /// Hits on a partner's planets that end the truce, counted over <see cref="HitWindowSeconds"/>.
        /// High enough that a few stray shots in a brawl do not.
        /// </summary>
        const int HitsToEnd = 8;
        const double HitWindowSeconds = 5d;

        /// <summary>Everything about one pair of teams.</summary>
        sealed class Pair
        {
            public TeamId A;
            public TeamId B;
            public TrucePhase Phase;

            /// <summary>Team that made the open offer.</summary>
            public TeamId OfferedBy;

            /// <summary>When the offer closes, or when an ending truce is over.</summary>
            public double Until;

            /// <summary>When an AI team answers the offer. 0 = no AI answer is due.</summary>
            public double AiAnswerAt;

            public double NextRepeat;
            public double HitWindowEnds;
            public int Hits;
        }

        readonly Pair[] _pairs = new Pair[10];
        readonly int[] _planetCounts = new int[6];
        readonly bool[] _hasPlayers = new bool[6];
        EntityQuery _ships;
        EntityQuery _planets;
        EntityQuery _commands;
        double _nextLook;

        /// <summary>Lists the ten possible pairs of five teams and starts with a clean slate.</summary>
        protected override void OnCreate()
        {
            int n = 0;
            for (int a = 1; a <= 5; a++)
            {
                for (int b = a + 1; b <= 5; b++)
                    _pairs[n++] = new Pair { A = (TeamId)a, B = (TeamId)b };
            }

            TeamTruces.ClearServer();
            _ships = GetEntityQuery(
                ComponentType.ReadOnly<ShipTag>(), ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<ShipState>());
            _planets = GetEntityQuery(ComponentType.ReadOnly<PlanetTag>(), ComponentType.ReadOnly<PlanetState>());
            _commands = GetEntityQuery(
                ComponentType.ReadOnly<TruceCommand>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>());
            RequireForUpdate<TeamStateSingleton>();
        }

        /// <summary>The next match must not inherit this one's truces.</summary>
        protected override void OnDestroy() => TeamTruces.ClearServer();

        /// <summary>Takes button presses, then reviews every pair.</summary>
        protected override void OnUpdate()
        {
            if (!_commands.IsEmptyIgnoreFilter)
                TakeCommands();

            double now = SystemAPI.Time.ElapsedTime;
            if (now < _nextLook)
                return;
            _nextLook = now + LookEverySeconds;

            var teams = SystemAPI.GetSingleton<TeamStateSingleton>();
            CountTeams();
            // Once the match is won every truce closes, so none can leak into the next one.
            bool matchOver = SystemAPI.TryGetSingleton<MatchStateSingleton>(out var match)
                             && match.WinningTeam != TeamId.None;
            int standing = 0;
            for (int t = 1; t <= 5; t++)
            {
                if (!matchOver && _planetCounts[t] > 0 && !TeamElimination.IsOut(teams.EliminatedTeamsMask, (TeamId)t))
                    standing++;
                else
                    _planetCounts[t] = 0;
            }

            // --- New requests ---
            for (int i = 0; i < TeamTruces.Requests.Count; i++)
                Handle(TeamTruces.Requests[i], standing, now);
            TeamTruces.Requests.Clear();

            for (int i = 0; i < _pairs.Length; i++)
                Review(_pairs[i], standing, now);
        }

        /// <summary>
        /// Reads a chat sentence for truce words: a team color with "Ally" offers or accepts, a team
        /// color with "Enemy" ends one. <see cref="ShipCommsMeaning"/> decides which sentences count,
        /// so the card and the server always agree.
        /// </summary>
        /// <param name="team">Speaker's team.</param>
        /// <param name="speaker">Network id of the speaker, who hears it when the offer is not possible.</param>
        /// <param name="meaning">What the sentence means.</param>
        public static void ReadSentence(TeamId team, int speaker, in ShipCommsMeaning meaning)
        {
            if (!meaning.OffersTruce && !meaning.EndsTruce)
                return;
            TeamTruces.Requests.Add(new TeamTruces.Request
            {
                From = team,
                To = meaning.OtherTeam,
                End = meaning.EndsTruce,
                Asker = speaker,
            });
        }

        /// <summary>Applies one offer, answer or ending.</summary>
        void Handle(in TeamTruces.Request request, int standing, double now)
        {
            Pair pair = Find(request.From, request.To);
            if (pair == null || _planetCounts[(int)request.From] == 0 || _planetCounts[(int)request.To] == 0)
                return;

            if (request.End)
            {
                if (pair.Phase == TrucePhase.Active)
                    StartGoodbye(pair, request.From, now);
                else if (pair.Phase == TrucePhase.Offered)
                    Close(pair, request.From);
                return;
            }

            // With two teams left there is nobody to stand against, and only one can win.
            if (standing < 3 || pair.Phase == TrucePhase.Active || pair.Phase == TrucePhase.Ending)
                return;

            // One truce per team. The old one has to be over first, including its goodbye.
            TeamId allied = AlreadyAllied(request.From, request.To);
            if (allied != TeamId.None)
            {
                TellAsker(request, allied);
                return;
            }

            if (pair.Phase == TrucePhase.Offered && pair.OfferedBy == request.To)
            {
                Begin(pair, now);
                return;
            }

            if (pair.Phase == TrucePhase.Offered)
                return;
            pair.Phase = TrucePhase.Offered;
            pair.OfferedBy = request.From;
            pair.Until = now + OfferSeconds;
            pair.AiAnswerAt = _hasPlayers[(int)request.To] ? 0d : now + AiAnswerSeconds;
            Send(pair, TrucePhase.Offered, request.From, (float)OfferSeconds, quiet: false);
        }

        /// <summary>Moves one pair along: AI answers, timeouts, broken promises and reminders.</summary>
        void Review(Pair pair, int standing, double now)
        {
            if (pair.Phase == TrucePhase.None)
                return;

            bool bothStand = _planetCounts[(int)pair.A] > 0 && _planetCounts[(int)pair.B] > 0;
            if (!bothStand)
            {
                Close(pair, TeamId.None);
                return;
            }

            switch (pair.Phase)
            {
                case TrucePhase.Offered:
                    if (now >= pair.Until)
                    {
                        Close(pair, TeamId.None);
                    }
                    else if (pair.AiAnswerAt > 0d && now >= pair.AiAnswerAt)
                    {
                        if (IsAhead(pair.OfferedBy))
                            Close(pair, pair.OfferedBy == pair.A ? pair.B : pair.A);
                        else
                            Begin(pair, now);
                    }

                    break;

                case TrucePhase.Active:
                    CountHits(pair, now);
                    if (standing < 3 || pair.Hits >= HitsToEnd)
                        StartGoodbye(pair, TeamId.None, now);
                    else if (now >= pair.NextRepeat)
                    {
                        // An AI team also leaves a truce once its partner has pulled ahead of everyone.
                        TeamId quitter = AiQuitter(pair);
                        if (quitter != TeamId.None)
                        {
                            StartGoodbye(pair, quitter, now);
                            break;
                        }

                        pair.NextRepeat = now + RepeatSeconds;
                        Send(pair, TrucePhase.Active, TeamId.None, 0f, quiet: true);
                    }

                    break;

                case TrucePhase.Ending:
                    if (now >= pair.Until)
                        Close(pair, TeamId.None);
                    break;
            }
        }

        void Begin(Pair pair, double now)
        {
            pair.Phase = TrucePhase.Active;
            pair.NextRepeat = now + RepeatSeconds;
            pair.Hits = 0;
            pair.HitWindowEnds = 0d;
            TeamTruces.TakeHits(pair.A, pair.B);
            TeamTruces.Set(pair.A, pair.B, PlanetConnectionGraphSide.Server, true);
            Send(pair, TrucePhase.Active, pair.OfferedBy, 0f, quiet: false);

            // --- Both teams are taken now ---
            // Their other offers cannot be accepted any more, so close them.
            for (int i = 0; i < _pairs.Length; i++)
            {
                Pair other = _pairs[i];
                if (other != pair && other.Phase == TrucePhase.Offered
                    && (Has(other, pair.A) || Has(other, pair.B)))
                    Close(other, TeamId.None);
            }
        }

        /// <summary>True when the team is one of the two.</summary>
        static bool Has(Pair pair, TeamId team) => pair.A == team || pair.B == team;

        /// <summary>
        /// The team that makes an offer impossible because it already has a truce, or None. The asking
        /// team comes first, because that is the part its commander can change.
        /// </summary>
        TeamId AlreadyAllied(TeamId from, TeamId to) =>
            HasTruce(from) ? from : HasTruce(to) ? to : TeamId.None;

        /// <summary>True while a team has a truce with anyone. One that is ending still counts.</summary>
        bool HasTruce(TeamId team)
        {
            for (int i = 0; i < _pairs.Length; i++)
            {
                if ((_pairs[i].Phase == TrucePhase.Active || _pairs[i].Phase == TrucePhase.Ending) && Has(_pairs[i], team))
                    return true;
            }

            return false;
        }

        void StartGoodbye(Pair pair, TeamId by, double now)
        {
            pair.Phase = TrucePhase.Ending;
            pair.Until = now + GoodbyeSeconds;
            Send(pair, TrucePhase.Ending, by, (float)GoodbyeSeconds, quiet: false);
        }

        /// <summary>
        /// Ends an offer or a truce. A closed offer is reported as declined, which only the two teams
        /// hear. Reporting it as "over" would tell everyone that the two had been talking.
        /// </summary>
        void Close(Pair pair, TeamId by)
        {
            TrucePhase how = pair.Phase == TrucePhase.Offered ? TrucePhase.Declined : TrucePhase.Over;
            pair.Phase = TrucePhase.None;
            pair.AiAnswerAt = 0d;
            TeamTruces.Set(pair.A, pair.B, PlanetConnectionGraphSide.Server, false);
            Send(pair, how, by, 0f, quiet: false);
        }

        /// <summary>Adds up hits on a partner's planets inside a short window.</summary>
        static void CountHits(Pair pair, double now)
        {
            int fresh = TeamTruces.TakeHits(pair.A, pair.B);
            if (now >= pair.HitWindowEnds)
                pair.Hits = 0;
            if (fresh > 0 && pair.Hits == 0)
                pair.HitWindowEnds = now + HitWindowSeconds;
            pair.Hits += fresh;
        }

        /// <summary>True when a team holds more planets than every other team.</summary>
        bool IsAhead(TeamId team)
        {
            for (int t = 1; t <= 5; t++)
            {
                if (t != (int)team && _planetCounts[t] >= _planetCounts[(int)team])
                    return false;
            }

            return true;
        }

        /// <summary>The AI-only team that should leave this truce, or None.</summary>
        TeamId AiQuitter(Pair pair)
        {
            if (!_hasPlayers[(int)pair.A] && IsAhead(pair.B) && _planetCounts[(int)pair.B] >= _planetCounts[(int)pair.A] + 2)
                return pair.A;
            if (!_hasPlayers[(int)pair.B] && IsAhead(pair.A) && _planetCounts[(int)pair.A] >= _planetCounts[(int)pair.B] + 2)
                return pair.B;
            return TeamId.None;
        }

        Pair Find(TeamId a, TeamId b)
        {
            for (int i = 0; i < _pairs.Length; i++)
            {
                if ((_pairs[i].A == a && _pairs[i].B == b) || (_pairs[i].A == b && _pairs[i].B == a))
                    return _pairs[i];
            }

            return null;
        }

        /// <summary>Planets per team, and which teams have a real player.</summary>
        void CountTeams()
        {
            System.Array.Clear(_planetCounts, 0, _planetCounts.Length);
            System.Array.Clear(_hasPlayers, 0, _hasPlayers.Length);
            using var planets = _planets.ToComponentDataArray<PlanetState>(Allocator.Temp);
            for (int i = 0; i < planets.Length; i++)
            {
                int t = (int)planets[i].Ownership;
                if (t >= 1 && t <= 5)
                    _planetCounts[t]++;
            }

            using var ships = _ships.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var owners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            for (int i = 0; i < ships.Length; i++)
            {
                int t = (int)ships[i].Team;
                if (t >= 1 && t <= 5 && !ships[i].AwaitingTeamSelection && !BotShipIds.IsBot(owners[i].NetworkId))
                    _hasPlayers[t] = true;
            }
        }

        /// <summary>
        /// Button presses from the menus. Only a commander can offer, accept, refuse or end a truce for
        /// the team. Presses from anyone else are dropped.
        /// </summary>
        void TakeCommands()
        {
            using var requests = _commands.ToEntityArray(Allocator.Temp);
            using var commands = _commands.ToComponentDataArray<TruceCommand>(Allocator.Temp);
            using var sources = _commands.ToComponentDataArray<ReceiveRpcCommandRequest>(Allocator.Temp);
            using var owners = _ships.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var ships = _ships.ToComponentDataArray<ShipState>(Allocator.Temp);
            bool haveRoles = SystemAPI.TryGetSingleton<ShipCommandRoleSnapshot>(out var roles);

            for (int i = 0; i < requests.Length; i++)
            {
                Entity connection = sources[i].SourceConnection;
                if (!EntityManager.Exists(connection) || !EntityManager.HasComponent<NetworkId>(connection))
                    continue;
                int id = EntityManager.GetComponentData<NetworkId>(connection).Value;
                for (int s = 0; s < owners.Length; s++)
                {
                    if (owners[s].NetworkId != id || ships[s].AwaitingTeamSelection)
                        continue;
                    TeamId team = ships[s].Team;
                    if (!haveRoles || !roles.HoldsCommandSeat(team, id))
                        break;
                    TeamTruces.Requests.Add(new TeamTruces.Request
                    {
                        From = team,
                        To = (TeamId)commands[i].OtherTeam,
                        End = commands[i].End != 0,
                        Asker = id,
                    });
                    break;
                }
            }

            EntityManager.DestroyEntity(requests);
        }

        /// <summary>
        /// Tells the commander who asked that <paramref name="allied"/> already has a truce. Nobody else
        /// hears it: no offer was made, so there is no news for the teams.
        /// </summary>
        void TellAsker(in TeamTruces.Request request, TeamId allied)
        {
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            foreach (var (id, connection) in SystemAPI.Query<RefRO<NetworkId>>()
                         .WithAll<NetworkStreamInGame>().WithEntityAccess())
            {
                if (id.ValueRO.Value != request.Asker)
                    continue;
                Entity message = ecb.CreateEntity();
                ecb.AddComponent(message, new TruceRpc
                {
                    TeamA = (byte)request.From,
                    TeamB = (byte)request.To,
                    Phase = (byte)TrucePhase.AlreadyAllied,
                    By = (byte)allied,
                });
                ecb.AddComponent(message, new SendRpcCommandRequest { TargetConnection = connection });
                break;
            }

            ecb.Playback(EntityManager);
            ecb.Dispose();
        }

        /// <summary>
        /// Tells players. Offers and refusals stay between the two teams, so the team they are
        /// planning against does not hear about it. A real truce is public.
        /// </summary>
        void Send(Pair pair, TrucePhase phase, TeamId by, float seconds, bool quiet)
        {
            var rpc = new TruceRpc
            {
                TeamA = (byte)pair.A,
                TeamB = (byte)pair.B,
                Phase = (byte)phase,
                By = (byte)by,
                Seconds = seconds,
                Quiet = quiet ? (byte)1 : (byte)0,
            };
            bool isPrivate = phase == TrucePhase.Offered || phase == TrucePhase.Declined;
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            if (isPrivate)
            {
                TeamRpc.SendToTeam(ecb, EntityManager, pair.A, rpc);
                TeamRpc.SendToTeam(ecb, EntityManager, pair.B, rpc);
            }
            else
            {
                // [NETCODE] A null target broadcasts to every connected client.
                Entity message = ecb.CreateEntity();
                ecb.AddComponent(message, rpc);
                ecb.AddComponent(message, new SendRpcCommandRequest { TargetConnection = Entity.Null });
            }

            ecb.Playback(EntityManager);
            ecb.Dispose();
        }
    }

    /// <summary>
    /// Client: keeps the local truce table current and passes news to <see cref="TruceFeed"/>.
    /// No visuals here; <c>TruceCard</c> draws them. World: ClientSimulation.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial struct TeamTruceClientSystem : ISystem
    {
        /// <summary>Drains the messages. They are rare, so most frames this query is empty.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            foreach (var (rpc, entity) in SystemAPI
                         .Query<RefRO<TruceRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>()
                         .WithEntityAccess())
            {
                TruceFeed.Receive(rpc.ValueRO);
                ecb.DestroyEntity(entity);
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }
    }
}
