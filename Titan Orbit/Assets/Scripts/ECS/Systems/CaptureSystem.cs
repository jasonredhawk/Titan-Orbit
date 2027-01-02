using TitanOrbit.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [ECS/DOTS] Server referee: the last capital standing wins.
    /// <para>
    /// A team is out the moment its <b>original</b> home planet belongs to someone else. In the same
    /// tick all of its ships explode (<see cref="EliminatedTeamShipSystem"/>) and every other planet it
    /// owned turns neutral, and the teams left race to claim them. A
    /// captured capital is a regular planet from then on (see <see cref="TeamElimination"/>). When one
    /// team is left, it wins.
    /// </para>
    /// <para>
    /// Runs after people transport sim, so a capital that fell to a troop landing is judged the same
    /// tick. Writes <see cref="TeamStateSingleton.EliminatedTeamsMask"/> and
    /// <see cref="MatchStateSingleton.WinningTeam"/>. The match singleton lives on the server world and
    /// is not a ghost, so <see cref="MatchWinBroadcastSystem"/> mirrors the win onto the host client and
    /// sends <see cref="MatchWonRpc"/> for everyone else. World: ServerSimulation. Group:
    /// SimulationSystemGroup, after PeopleTransportSimulationSystem.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(PeopleTransportSimulationSystem))]
    public partial struct CaptureSystem : ISystem
    {
        /// <summary>
        /// Each server tick: find capitals that changed hands, retire those teams, then check whether
        /// one team is left. The scan reads about 12 planets, and the rest only runs on the tick a
        /// capital falls.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            // --- Singleton guards ---
            if (!SystemAPI.TryGetSingleton<MatchStateSingleton>(out var match))
                return;
            // [STANDARD] Early exit — winner already decided this match.
            if (match.WinningTeam != TeamId.None)
                return;

            // Map not ready: homes have not been assigned to teams yet. Homes spawn across the first
            // generation ticks, so until LoadingComplete a "missing" capital only means "not built yet".
            var teams = SystemAPI.GetSingleton<TeamStateSingleton>();
            int activeTeams = teams.ActiveTeamCount;
            if (activeTeams <= 0)
                return;
            if (!SystemAPI.TryGetSingleton<MapStateSingleton>(out var map) || !map.LoadingComplete)
                return;

            // --- Which capitals still stand, and which fell ---
            int standing = 0;
            int fallen = 0;
            foreach (var planet in SystemAPI.Query<RefRO<PlanetState>>().WithAll<PlanetTag>())
            {
                TeamId original = TeamElimination.CapitalOf(planet.ValueRO);
                if (original == TeamId.None || (int)original > activeTeams)
                    continue;
                if (TeamElimination.IsOut(teams.EliminatedTeamsMask, original))
                    continue;

                if (planet.ValueRO.Ownership == original)
                    standing |= TeamElimination.Bit(original);
                else
                    fallen |= TeamElimination.Bit(original);
            }

            // --- Retire the fallen teams ---
            if (fallen != 0)
            {
                // Two teams can take each other's capital in the same tick. Somebody has to win, so
                // when nobody is left standing the lowest team letter keeps its place.
                if (standing == 0)
                {
                    int survivor = fallen & -fallen;
                    fallen &= ~survivor;
                    standing = survivor;
                }

                var em = state.EntityManager;
                for (int bit = 1; bit <= activeTeams; bit++)
                {
                    var team = (TeamId)bit;
                    if ((fallen & TeamElimination.Bit(team)) == 0)
                        continue;

                    // Mark the team first. From here on it cannot land troops anywhere, so a troop
                    // sphere that is still in flight cannot claim a planet and bring the team back.
                    // EliminatedTeamShipSystem reads the mark next and blows up every ship it has.
                    teams.EliminatedTeamsMask |= TeamElimination.Bit(team);
                    SystemAPI.SetSingleton(teams);

                    TeamId captor = OwnerOfPlanet(em, (int)team);
                    int released = ReleasePlanets(em, team);
                    AnnounceTeamOut(em, team, captor, released);
                    MatchEventLog.TeamOut(match.MatchTimer, team, released);
                    LogTeamOut(team, released);
                }
            }

            // --- Two or more teams left: keep playing ---
            int alive = Unity.Mathematics.math.countbits(standing);
            if (alive >= 2)
            {
                // First team out, match still going: the dedicated host opens the next IsLatest game,
                // so the players who are out have somewhere to go. A 2-team map skips this, because
                // losing that team is the win below.
                if (teams.EliminatedTeamsMask != 0)
                    FirstTeamEliminatedServerSignal.Mark();
                return;
            }

            if (alive != 1)
                return;

            // --- One capital left: that team wins ---
            var winner = (TeamId)Unity.Mathematics.math.tzcnt(standing);
            match.WinningTeam = winner;
            match.GameState = 2;
            SystemAPI.SetSingleton(match);
            MatchEventLog.MatchWon(match.MatchTimer, winner);
            LogMatchWon(winner);
        }

        /// <summary>
        /// Turns every planet <paramref name="team"/> still owns neutral. The worlds keep their level,
        /// their troops and their gems, so they are worth racing for. They lose their turrets, the same
        /// as any planet that changes hands.
        /// </summary>
        /// <returns>How many planets were released.</returns>
        static int ReleasePlanets(EntityManager em, TeamId team)
        {
            // --- Gather first, change after ---
            // [ECS/DOTS] Wiping turrets can add buffers to the planet, and adding components while a
            // query is being walked is not allowed. So copy the entity list out before touching anything.
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(), ComponentType.ReadOnly<PlanetState>());
            using var planets = query.ToEntityArray(Allocator.Temp);
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            int released = 0;

            for (int i = 0; i < planets.Length; i++)
            {
                var planet = em.GetComponentData<PlanetState>(planets[i]);
                if (planet.Ownership != team)
                    continue;

                planet.Ownership = TeamId.None;
                // The old "Captured by" credit belongs to a team that no longer exists.
                planet.TopContributorNetworkId = 0;
                em.SetComponentData(planets[i], planet);
                released++;

                PlanetaryDefenseSlotSyncSystem.WipeSlotsForOwnershipChange(
                    em, planets[i], TeamId.None, planet.PlanetLevel);

                // Planet ghosts update slowly, so tell every client now. Their lines, triangles and
                // minimap colors change this frame instead of seconds later.
                PlanetOwnershipNetNotify.Send(
                    ref ecb, planet.PlanetId, TeamId.None, planet.Population, planet.PlanetLevel);
            }

            ecb.Playback(em);
            ecb.Dispose();
            return released;
        }

        /// <summary>Who owns planet <paramref name="planetId"/> right now. Used once, to name the captor.</summary>
        static TeamId OwnerOfPlanet(EntityManager em, int planetId)
        {
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(), ComponentType.ReadOnly<PlanetState>());
            using var planets = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
            for (int i = 0; i < planets.Length; i++)
            {
                if (planets[i].PlanetId == planetId)
                    return planets[i].Ownership;
            }

            return TeamId.None;
        }

        /// <summary>
        /// Tells every player that a team is out, so the banner and sound arrive with the map change.
        /// </summary>
        static void AnnounceTeamOut(EntityManager em, TeamId team, TeamId captor, int released)
        {
            Entity message = em.CreateEntity();
            em.AddComponentData(message, new TeamOutRpc
            {
                Team = (byte)team,
                CapturedBy = (byte)captor,
                PlanetsReleased = (byte)Unity.Mathematics.math.clamp(released, 0, 255),
            });
            em.AddComponentData(message, new SendRpcCommandRequest { TargetConnection = Entity.Null });
        }

        [Unity.Burst.BurstDiscard]
        static void LogTeamOut(TeamId team, int released)
        {
            UnityEngine.Debug.Log(
                $"[CaptureSystem] {team} lost its capital and is out — {released} planets turned neutral.");
        }

        [Unity.Burst.BurstDiscard]
        static void LogMatchWon(TeamId team)
        {
            UnityEngine.Debug.Log($"[CaptureSystem] Match won by {team} — last capital standing.");
        }
    }

    /// <summary>
    /// Sends the win to clients the moment <see cref="CaptureSystem"/> sets it.
    /// One shot per server world. Local host also writes the client world immediately
    /// so the congrats card does not wait on an RPC round-trip.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(CaptureSystem))]
    public partial struct MatchWinBroadcastSystem : ISystem
    {
        /// <summary>1 after this server world has announced the current win.</summary>
        byte _announced;

        /// <summary>Watches the match singleton and broadcasts the first time a winner appears.</summary>
        public void OnUpdate(ref SystemState state)
        {
            if (_announced != 0)
                return;
            if (!SystemAPI.TryGetSingleton<MatchStateSingleton>(out var match))
                return;
            if (match.WinningTeam == TeamId.None)
                return;

            // Honor totals are server-only. Ship them with the win, before the
            // store closes and drops disconnect snapshots.
            MatchHonorNet.Broadcast(state.EntityManager);
            MatchWinNetNotify.Broadcast(match.WinningTeam, match.MatchTimer);
            // Dedicated host reads this and closes the lobby. Local host disposes
            // ServerWorld when the player returns to the menu. A new play is a new map.
            MatchEndServerSignal.MarkWon();
            _announced = 1;
        }
    }

    /// <summary>
    /// Set once when a team loses its capital and at least two teams are still in the match.
    /// The dedicated host reads this and spawns the next IsLatest game. Cleared when a new
    /// map starts rolling on this process. A match win does not set this — that path already
    /// opens the next game.
    /// </summary>
    public static class FirstTeamEliminatedServerSignal
    {
        /// <summary>True after the first team on this map has lost its capital.</summary>
        public static bool IsSignaled { get; private set; }

        /// <summary>Latches the first elimination. Later ticks with the same map are no-ops.</summary>
        public static void Mark()
        {
            if (IsSignaled)
                return;
            IsSignaled = true;
            UnityEngine.Debug.Log(
                "[CaptureSystem] First team eliminated — opening the next dedicated game.");
        }

        /// <summary>New map roll. The previous match's elimination must not spawn a game for the next one.</summary>
        public static void Clear()
        {
            IsSignaled = false;
        }
    }

    /// <summary>
    /// Set once when <see cref="CaptureSystem"/> declares a winner. The dedicated host
    /// and the menu leave path read it. Cleared only when a local host tears the
    /// finished server world down; a dedicated process exits instead of clearing it.
    /// </summary>
    public static class MatchEndServerSignal
    {
        /// <summary>True after this process's server has declared a winner.</summary>
        public static bool IsMatchWon { get; private set; }

        /// <summary>Latches the win for lobby close / local world dispose.</summary>
        public static void MarkWon()
        {
            IsMatchWon = true;
            // Win ends the match. Disconnects after this must not write a new saved ship.
            MatchPlayerShipStore.CloseMatch();
        }

        /// <summary>Drops the latch after a local host destroys the finished server world.</summary>
        public static void Clear() => IsMatchWon = false;
    }

    /// <summary>
    /// Client gate for the post-win leave. The main menu stays hidden while
    /// <see cref="SuppressMainMenu"/> is set. Dedicated clients also wait until
    /// <see cref="ServerCloseCompleted"/> (the server finished closing this game).
    /// </summary>
    public static class MatchCloseGate
    {
        /// <summary>True from the return click until disconnect and world close have finished.</summary>
        public static bool SuppressMainMenu { get; private set; }

        /// <summary>True after the dedicated server reports the finished match is closed.</summary>
        public static bool ServerCloseCompleted { get; private set; }

        /// <summary>Hides the main menu for the rest of this leave.</summary>
        public static void BeginClientWait() => SuppressMainMenu = true;

        /// <summary>Dedicated close finished (RPC or in-process broadcast).</summary>
        public static void MarkServerCloseCompleted() => ServerCloseCompleted = true;

        /// <summary>Allows the main menu. Called once the leave has finished.</summary>
        public static void Release()
        {
            SuppressMainMenu = false;
            ServerCloseCompleted = false;
        }
    }

    /// <summary>
    /// Client: copies <see cref="MatchWonRpc"/> onto a local <see cref="MatchStateSingleton"/>
    /// so the congrats card can read <c>WinningTeam</c> without a ghost.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial struct MatchWonRpcClientSystem : ISystem
    {
        /// <summary>Requires the incoming RPC queue.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ReceiveRpcCommandRequest>();
        }

        /// <summary>Applies each win RPC, then destroys the request so it cannot replay.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var ecb = new EntityCommandBuffer(Unity.Collections.Allocator.Temp);
            foreach (var (rpc, rpcEntity) in SystemAPI
                         .Query<RefRO<MatchWonRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>()
                         .WithEntityAccess())
            {
                var cmd = rpc.ValueRO;
                if (cmd.WinningTeam != 0)
                    MatchWinNetNotify.Apply(state.EntityManager, (TeamId)cmd.WinningTeam, cmd.MatchTimer);

                ecb.DestroyEntity(rpcEntity);
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }
    }

    /// <summary>
    /// Client: the dedicated server finished closing the won match. The congrats card
    /// waits on <see cref="MatchCloseGate.ServerCloseCompleted"/> before it disconnects.
    /// A short timeout still leaves if this RPC never arrives.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial struct MatchCloseCompletedRpcClientSystem : ISystem
    {
        /// <summary>Requires the incoming RPC queue.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ReceiveRpcCommandRequest>();
        }

        /// <summary>Latches close-complete, then destroys the request so it cannot replay.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var ecb = new EntityCommandBuffer(Unity.Collections.Allocator.Temp);
            foreach (var (_, rpcEntity) in SystemAPI
                         .Query<RefRO<MatchCloseCompletedRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>()
                         .WithEntityAccess())
            {
                MatchCloseGate.MarkServerCloseCompleted();
                ecb.DestroyEntity(rpcEntity);
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }
    }

    /// <summary>
    /// Host mirror + RPC send for a match win. Same shape as
    /// <see cref="PlanetOwnershipNetNotify"/>: the in-process client sees it this tick,
    /// remote clients see the RPC.
    /// </summary>
    public static class MatchWinNetNotify
    {
        /// <summary>
        /// Writes the win onto the host client world and queues <see cref="MatchWonRpc"/>
        /// for every connection.
        /// </summary>
        /// <param name="team">Team that is the only color left.</param>
        /// <param name="matchTimer">Server clock in seconds, painted on the congrats card.</param>
        public static void Broadcast(TeamId team, float matchTimer)
        {
            if (team == TeamId.None)
                return;

            // --- Host in-process (Editor / listen-server) ---
            // The congrats card reads ClientWorld first. The win component was only
            // created on the server, so without this mirror the card never opens.
            if (ClientServerBootstrap.ClientWorld != null && ClientServerBootstrap.ClientWorld.IsCreated)
                Apply(ClientServerBootstrap.ClientWorld.EntityManager, team, matchTimer);

            var server = ClientServerBootstrap.ServerWorld;
            if (server == null || !server.IsCreated)
                return;

            var em = server.EntityManager;
            Entity rpcEntity = em.CreateEntity();
            em.AddComponentData(rpcEntity, new MatchWonRpc
            {
                WinningTeam = (byte)team,
                MatchTimer = matchTimer,
            });
            em.AddComponentData(rpcEntity, new SendRpcCommandRequest { TargetConnection = Entity.Null });
        }

        /// <summary>
        /// Stores the winner on <paramref name="em"/>. Creates the singleton if this
        /// world does not have one yet (normal for a client).
        /// </summary>
        /// <param name="em">Client world, or the host's client world.</param>
        /// <param name="team">Winning team.</param>
        /// <param name="matchTimer">Clock to show. Does not rewind a timer that is already ahead.</param>
        public static void Apply(EntityManager em, TeamId team, float matchTimer)
        {
            if (team == TeamId.None)
                return;

            using var query = em.CreateEntityQuery(typeof(MatchStateSingleton));
            if (query.CalculateEntityCount() == 1)
            {
                Entity existing = query.GetSingletonEntity();
                var match = em.GetComponentData<MatchStateSingleton>(existing);
                match.WinningTeam = team;
                match.GameState = 2;
                match.MatchStarted = true;
                if (matchTimer > match.MatchTimer)
                    match.MatchTimer = matchTimer;
                em.SetComponentData(existing, match);
                return;
            }

            // More than one would make TryGetSingleton fail. Leave that alone.
            if (query.CalculateEntityCount() > 1)
                return;

            Entity created = em.CreateEntity(typeof(MatchStateSingleton));
            em.SetComponentData(created, new MatchStateSingleton
            {
                MatchStarted = true,
                MatchTimer = matchTimer,
                WinningTeam = team,
                GameState = 2,
            });
        }
    }

    /// <summary>
    /// Tells every still-connected client that this won match is closed and the next
    /// game is the one to join. Sent when the lobby closes, before the next process spawns.
    /// </summary>
    public static class MatchCloseNetNotify
    {
        /// <summary>Queues <see cref="MatchCloseCompletedRpc"/> for every server connection.</summary>
        /// <returns>False when this process has no server world to send from.</returns>
        public static bool BroadcastCompleted()
        {
            var server = Unity.NetCode.ClientServerBootstrap.ServerWorld;
            if (server == null || !server.IsCreated)
                return false;

            var em = server.EntityManager;
            Entity rpcEntity = em.CreateEntity();
            em.AddComponentData(rpcEntity, new MatchCloseCompletedRpc());
            em.AddComponentData(rpcEntity, new Unity.NetCode.SendRpcCommandRequest
            {
                TargetConnection = Entity.Null,
            });
            return true;
        }
    }
}
