using TitanOrbit.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [ECS/DOTS] Server win-condition check: if only one team color still owns planets, declare
    /// the match won. Uncaptured (neutral) worlds do not block that. Runs after people transport
    /// sim so a capture from population transfer is visible the same tick. Writes
    /// <see cref="MatchStateSingleton.WinningTeam"/>. That singleton lives on the server world
    /// and is not a ghost, so <see cref="MatchWinBroadcastSystem"/> mirrors the win onto the
    /// host client and sends <see cref="MatchWonRpc"/> for everyone else. The congrats card
    /// reads that. World: ServerSimulation. Group: SimulationSystemGroup, after
    /// PeopleTransportSimulationSystem.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(PeopleTransportSimulationSystem))]
    public partial struct CaptureSystem : ISystem
    {
        /// <summary>
        /// [ECS/DOTS] Each server tick: count which teams still own a planet. One owner sets
        /// WinningTeam and GameState = 2. Two or more owners, with a rolled team at zero
        /// worlds, latches <see cref="FirstTeamEliminatedServerSignal"/> once the map has
        /// finished generating. Neutral worlds are skipped. No owned planets is not a win.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            // --- Singleton guards ---
            if (!SystemAPI.TryGetSingletonRW<MatchStateSingleton>(out var match))
                return;
            // [STANDARD] Early exit — winner already decided this match.
            if (match.ValueRO.WinningTeam != TeamId.None)
                return;

            // Map not ready: homes have not been assigned to teams yet.
            int activeTeams = SystemAPI.GetSingleton<TeamStateSingleton>().ActiveTeamCount;
            if (activeTeams <= 0)
                return;

            // Homes spawn across the first generation ticks. LoadingComplete means every
            // team already owns its home, so a missing owner is a real elimination.
            bool mapReady = SystemAPI.TryGetSingleton<MapStateSingleton>(out var map) && map.LoadingComplete;

            // --- Which rolled teams still own a world ---
            // Neutral (TeamId.None) is uncaptured, not an opposing faction. Those worlds
            // stay in play and do not stop the win. A second owning color does.
            int ownedMask = 0;
            foreach (var planet in SystemAPI.Query<RefRO<PlanetState>>().WithAll<PlanetTag>())
            {
                int bit = (int)planet.ValueRO.Ownership;
                if (bit < 1 || bit > activeTeams)
                    continue;
                ownedMask |= 1 << bit;
            }

            int teamsOwning = 0;
            TeamId soleOwner = TeamId.None;
            for (int bit = 1; bit <= activeTeams; bit++)
            {
                if ((ownedMask & (1 << bit)) == 0)
                    continue;
                teamsOwning++;
                soleOwner = (TeamId)bit;
            }

            // First team out, match still going: the dedicated host opens the next IsLatest game.
            // A 2-team map skips this — losing that team is the win below.
            if (mapReady && teamsOwning >= 2 && teamsOwning < activeTeams)
                FirstTeamEliminatedServerSignal.Mark();

            if (teamsOwning != 1)
                return;

            match.ValueRW.WinningTeam = soleOwner;
            match.ValueRW.GameState = 2;
            LogMatchWon(soleOwner);
        }

        [Unity.Burst.BurstDiscard]
        static void LogMatchWon(TeamId team)
        {
            UnityEngine.Debug.Log($"[CaptureSystem] Match won by {team} — no other team still holds a planet.");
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
    /// Set once when a team owns zero planets and at least two teams still hold worlds.
    /// The dedicated host reads this and spawns the next IsLatest game. Cleared when a new
    /// map starts rolling on this process. A match win does not set this — that path already
    /// opens the next game.
    /// </summary>
    public static class FirstTeamEliminatedServerSignal
    {
        /// <summary>True after the first team on this map has lost every planet.</summary>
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
