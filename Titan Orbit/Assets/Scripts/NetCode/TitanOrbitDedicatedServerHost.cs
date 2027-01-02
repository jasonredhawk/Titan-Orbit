using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TitanOrbit.Diagnostics;
using TitanOrbit.ECS;
using Unity.Services.Lobbies;
using Unity.Services.Lobbies.Models;
using UnityEngine;
using Process = System.Diagnostics.Process;
using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;

namespace TitanOrbit.NetCode
{
    /// <summary>
    /// Keeps dedicated NetCode matches available: heartbeats, rotation, empty-lobby recreate, match requests,
    /// and self-heal when no joinable latest lobby exists in UGS.
    /// Started by <see cref="TitanOrbitSessionManager"/> after the first Relay lobby is live.
    ///
    /// Lifecycle policy (do not break):
    /// - While any NetCode player is connected, this match must keep running and stay joinable
    ///   (IsOpen=1). Age rotation may spawn a successor and demote IsLatest, but must not close
    ///   or wipe an occupied conquest map.
    /// - Idle teardown starts only when player count hits zero; the empty countdown starts at that
    ///   moment (last player left). After one hour empty, roll a new map on this process.
    ///   A stale listing refresh does not reset that clock or the map age. Until players leave, keep the sim alive.
    /// - A real game end (one team left) closes this lobby for new joiners immediately. If this
    ///   process is still the latest game, it spawns a fresh IsLatest process. If first-team
    ///   elimination already published that successor and the successor is still joinable, it
    ///   does not spawn another. If that successor lobby is gone, this match spawns again.
    ///   This process exits once the end-screen players leave. The next Join Game is that new
    ///   match — never the finished map. The systemd unit must be Restart=on-failure and
    ///   KillMode=process so that exit does not kill the successor or boot a duplicate.
    /// - When the last player leaves, orphan ship ghosts are wiped immediately so a new joiner
    ///   cannot be offered a previous player's ship via NetworkId reuse.
    /// - After N successful 1-hour idle recreates only (default 6 ≈ 6h empty), exit so
    ///   systemd/Edgegap starts a fresh binary. Stale/self-heal/heartbeat/match-request must
    ///   NOT exit — that made Join Game empty more often (2026-07-25 regression).
    /// - Do not open a second game while this one still has room and every team still owns a
    ///   world. A successor starts when every team slot is taken, or when the latest match
    ///   loses its first team (that team owns zero planets while two or more teams still hold
    ///   worlds). The current match stays up; only IsLatest moves to the new process.
    ///   Before creating that new game, query live lobbies. A valid game is one where every
    ///   team still owns a world. If another valid game already exists, do not create another.
    ///   Never exit just because another lobby is listed — systemd will not restart an exit 0,
    ///   and Join Game goes empty.
    /// - Empty process recycle: spawn a new IsLatest sibling FIRST, wait until its lobby is
    ///   browseable, then close this lobby and exit 0 (no Join Game gap; no duplicate Unity
    ///   under systemd Restart=on-failure). Hang / crash still exit 1 for restart.
    /// - Hang watchdog hard-exits if Update stops ticking; paused during Relay/lobby recreate.
    /// - Periodic memory/entity logs correlate RSS with recreate count vs load spikes.
    /// </summary>
    public class TitanOrbitDedicatedServerHost : MonoBehaviour
    {
        const int SuccessorWaitSecondsPerSpawnAttempt = 120;
        const int MaxSpawnAttemptsPerHandoff = 5;
        const float SpawnRetryDelaySeconds = 10f;
        const float SuccessorPollIntervalSeconds = 3f;
        /// <summary>
        /// How often to notice a closed or heartbeat-dead listing and refresh it.
        /// Same cadence as <see cref="TitanOrbitServerCommandLine.DefaultStaleLobbyRecreateSeconds"/>.
        /// </summary>
        const float SelfHealPollIntervalSeconds = 10f;
        /// <summary>How often we evaluate RSS / struggling empty-recycle (seconds).</summary>
        const float MemoryHealthPollSeconds = 15f;
        /// <summary>After a full handoff fails, wait before starting another (avoids spawn spam every 3s).</summary>
        const float HandoffFailureCooldownSeconds = 300f;
        /// <summary>Ignore a missing successor until UGS has had time to list the lobby we just confirmed.</summary>
        const int SuccessorReviveGraceSeconds = 90;
        /// <summary>Self-heal polls (10s) with no joinable IsLatest lobby before spawning a replacement.</summary>
        const int SuccessorMissingPollsBeforeRevive = 3;

        /// <summary>
        /// [TITAN-ORBIT] How often the background hang thread samples the main-thread stamp.
        /// Shorter than <see cref="TitanOrbitServerCommandLine.MainThreadHangQuitSeconds"/>.
        /// </summary>
        const int HangWatchdogPollSeconds = 15;

        /// <summary>
        /// [TITAN-ORBIT] Ignore hang checks until the main thread has stamped at least once and
        /// this many seconds have passed since hosting started (boot / Relay allocate is slow).
        /// </summary>
        const int HangWatchdogBootGraceSeconds = 120;

        static TitanOrbitDedicatedServerHost s_Instance;

        readonly HashSet<string> _processedMatchRequestLobbyIds = new HashSet<string>(StringComparer.Ordinal);

        TitanOrbitServerCommandLine _config;
        string _activeLobbyId;
        /// <summary>Unix seconds when this process's current map was rolled. Join Game age uses this, not lobby-object age.</summary>
        long _gameStartedAtEpochSeconds;
        /// <summary>Set when a new map roll is queued, committed when the replacement lobby is published.</summary>
        long _pendingFreshMapEpoch;
        long _createdAtEpochSeconds;
        bool _matchIsLatest;
        bool _spawnedFromAge;
        bool _spawnedFromFull;
        /// <summary>1 after a first-team-elimination handoff confirmed its IsLatest successor.</summary>
        bool _spawnedFromFirstElimination;
        /// <summary>When the elimination successor lobby was confirmed. Revive waits out UGS index lag.</summary>
        DateTime? _successorConfirmedUtc;
        /// <summary>Back-to-back self-heal polls that found no joinable IsLatest lobby after a handoff.</summary>
        int _successorMissingPolls;
        bool _handoffInProgress;
        DateTime? _rotationHandoffRetryAfterUtc;
        DateTime? _emptySinceUtc;
        DateTime? _localLobbyUnjoinableSinceUtc;
        Coroutine _rotationCoroutine;
        Coroutine _presenceCoroutine;
        Coroutine _matchRequestCoroutine;
        Coroutine _netcodeHealthCoroutine;
        Coroutine _selfHealCoroutine;
        Coroutine _handoffCoroutine;
        Coroutine _memoryHealthCoroutine;
        Coroutine _relayWatchCoroutine;

        /// <summary>Consecutive failed Relay rebinds. Three failures exit so systemd can republish.</summary>
        int _relayRebindFailures;

        /// <summary>Samples in a row with a full UDP receive queue. Three means the transport stopped reading.</summary>
        int _udpRxHighStreak;

        /// <summary>Rebinds triggered by a stuck UDP queue. A third detection exits; a healthy sample resets this.</summary>
        int _udpWedgedRebinds;

        /// <summary>Realtime seconds to ignore the UDP queue after a rebind so the new socket can settle.</summary>
        float _udpWatchQuietUntil;

        const int UdpRxHighSamplesBeforeRebind = 3;
        const int UdpRebindsBeforeProcessExit = 2;
        const float UdpWatchQuietSeconds = 45f;

        /// <summary>Unix seconds of last periodic memory log (throttles MemoryLogIntervalSeconds).</summary>
        int _lastMemoryLogUnixSeconds;

        /// <summary>
        /// Successful empty in-process recreates this process lifetime. When it reaches
        /// <see cref="TitanOrbitServerCommandLine.MaxInProcessEmptyRecreates"/>, the next empty
        /// idle triggers process exit instead of another Relay/lobby swap.
        /// </summary>
        int _successfulEmptyInProcessRecreates;

        /// <summary>
        /// [STANDARD] Unix seconds of last Unity main-thread Update. Written from Update;
        /// read from the hang watchdog background thread. 0 = not stamped yet.
        /// </summary>
        int _mainThreadHeartbeatUnixSeconds;

        /// <summary>Unix seconds when <see cref="StartHosting"/> ran (hang boot grace).</summary>
        int _hostingStartedUnixSeconds;

        /// <summary>Background hang-watchdog thread (null when disabled).</summary>
        Thread _hangWatchdogThread;

        /// <summary>Set when we intentionally exit so the hang thread does not race another Exit.</summary>
        volatile bool _processExitRequested;

        /// <summary>1 after a match win has started lobby close + fresh-process spawn.</summary>
        bool _matchEndCloseStarted;

        /// <summary>1 after a successor lobby for the next game is browseable.</summary>
        bool _matchEndSuccessorReady;

        /// <summary>
        /// [TITAN-ORBIT] 1 while Relay/lobby recreate is in flight — hang watchdog must not kill
        /// a healthy process blocked on UGS/Relay awaits (false "no game" exits).
        /// </summary>
        int _hangWatchdogPausedFlag;

        /// <summary>Called from <see cref="TitanOrbitSessionManager"/> after heartbeat-driven recreate.</summary>
        public static void NotifyLobbyReplacedFromSession(
            string newLobbyId,
            long createdAtEpochSeconds,
            bool isLatest,
            bool freshMap)
        {
            if (s_Instance != null)
                s_Instance.NotifyLobbyReplaced(newLobbyId, createdAtEpochSeconds, isLatest, freshMap);
        }

        /// <summary>True after a new map roll is queued and before its lobby publish commits.</summary>
        public static bool HasPendingFreshMap =>
            s_Instance != null && s_Instance._pendingFreshMapEpoch > 0;

        /// <summary>
        /// CreatedAt written onto the next lobby. A fresh map uses the queued roll time.
        /// A listing refresh keeps the map's original start so Join Game age does not reset.
        /// </summary>
        /// <param name="freshMap">True only for the empty-hour map roll.</param>
        public static long ResolveLobbyCreatedAtEpoch(bool freshMap)
        {
            // --- ResolveLobbyCreatedAtEpoch ---
            if (s_Instance == null)
                return DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            // A roll already queued keeps that stamp, including heartbeats before the new lobby commits.
            if (s_Instance._pendingFreshMapEpoch > 0)
                return s_Instance._pendingFreshMapEpoch;

            if (freshMap)
            {
                s_Instance._pendingFreshMapEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                return s_Instance._pendingFreshMapEpoch;
            }

            if (s_Instance._gameStartedAtEpochSeconds > 0)
                return s_Instance._gameStartedAtEpochSeconds;
            if (s_Instance._createdAtEpochSeconds > 0)
                return s_Instance._createdAtEpochSeconds;
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        /// <summary>
        /// UTC unix seconds when the current empty-idle recreate will fire, for UGS lobby heartbeat /
        /// Join Game countdown. Returns false while players are connected or hosting has not started.
        /// </summary>
        /// <param name="killAtEpochSeconds">Deadline epoch when true; otherwise 0.</param>
        /// <returns>True when the match is empty and an idle kill deadline is known.</returns>
        public static bool TryGetEmptyIdleKillAtEpochSeconds(out long killAtEpochSeconds)
        {
            // --- TryGetEmptyIdleKillAtEpochSeconds ---
            killAtEpochSeconds = 0;
            if (s_Instance == null || s_Instance._config == null || !s_Instance._emptySinceUtc.HasValue)
                return false;

            // [TITAN-ORBIT] _emptySinceUtc is cleared whenever playerCount > 0 (TrackEmptyMatchTime).
            DateTime emptyUtc = DateTime.SpecifyKind(s_Instance._emptySinceUtc.Value, DateTimeKind.Utc);
            long emptySinceEpoch = new DateTimeOffset(emptyUtc).ToUnixTimeSeconds();
            int idleSeconds = Mathf.Max(60, s_Instance._config.EmptyMatchRecreateSeconds);
            killAtEpochSeconds = emptySinceEpoch + idleSeconds;
            return killAtEpochSeconds > 0;
        }

        public static void Begin(TitanOrbitServerCommandLine config, string lobbyId, long createdAtEpochSeconds, bool isLatest)
        {
            // --- Begin ---
            if (s_Instance == null)
            {
                var session = TitanOrbitSessionManager.Instance;
                if (session == null)
                {
                    Debug.LogError("[TitanOrbitDedicatedServerHost] Session manager missing.");
                    return;
                }

                s_Instance = session.gameObject.GetComponent<TitanOrbitDedicatedServerHost>();
                if (s_Instance == null)
                    s_Instance = session.gameObject.AddComponent<TitanOrbitDedicatedServerHost>();
            }

            s_Instance.StartHosting(config, lobbyId, createdAtEpochSeconds, isLatest);
        }

        void StartHosting(TitanOrbitServerCommandLine config, string lobbyId, long createdAtEpochSeconds, bool isLatest)
        {
            // --- Unity lifecycle ---
            _config = config ?? TitanOrbitServerCommandLine.Parse();
            _activeLobbyId = lobbyId;
            _createdAtEpochSeconds = createdAtEpochSeconds;
            _gameStartedAtEpochSeconds = createdAtEpochSeconds;
            _pendingFreshMapEpoch = 0;
            _matchIsLatest = isLatest;
            _spawnedFromFirstElimination = false;
            _successorConfirmedUtc = null;
            _successorMissingPolls = 0;
            _emptySinceUtc = DateTime.UtcNow;
            _localLobbyUnjoinableSinceUtc = null;
            _successfulEmptyInProcessRecreates = 0;
            _processExitRequested = false;
            _hostingStartedUnixSeconds = CurrentUnixSeconds();
            StampMainThreadHeartbeat();

            if (_rotationCoroutine != null) StopCoroutine(_rotationCoroutine);
            if (_presenceCoroutine != null) StopCoroutine(_presenceCoroutine);
            if (_matchRequestCoroutine != null) StopCoroutine(_matchRequestCoroutine);
            if (_netcodeHealthCoroutine != null) StopCoroutine(_netcodeHealthCoroutine);
            if (_selfHealCoroutine != null) StopCoroutine(_selfHealCoroutine);
            if (_memoryHealthCoroutine != null) StopCoroutine(_memoryHealthCoroutine);
            if (_relayWatchCoroutine != null) StopCoroutine(_relayWatchCoroutine);

            _rotationCoroutine = StartCoroutine(RotationLoop());
            _presenceCoroutine = StartCoroutine(LobbyPresenceWatchdogLoop());
            _matchRequestCoroutine = StartCoroutine(MatchRequestWatchdogLoop());
            _netcodeHealthCoroutine = StartCoroutine(NetcodeHealthLoop());
            _selfHealCoroutine = StartCoroutine(JoinableLobbySelfHealLoop());
            _memoryHealthCoroutine = StartCoroutine(MemoryHealthLoop());
            _relayWatchCoroutine = StartCoroutine(RelayAllocationWatchLoop());
            EnsureHangWatchdogStarted();

            DedicatedServerFileLog.Append(
                "lobby",
                "Dedicated host loops started lobbyId=" + lobbyId +
                " isLatest=" + isLatest +
                " maxInProcessEmptyRecreates=" + _config.MaxInProcessEmptyRecreates +
                " mainThreadHangQuitSeconds=" + _config.MainThreadHangQuitSeconds +
                " rssRecycleMb=" + _config.RssRecycleMb +
                " strugglingSamplesBeforeRecycle=" + _config.StrugglingSamplesBeforeRecycle +
                " memoryLogIntervalSeconds=" + _config.MemoryLogIntervalSeconds);
            Debug.Log("[TitanOrbitDedicatedServerHost] Hosting loops started for lobby " + lobbyId);

            // [TITAN-ORBIT] Boot baseline — compare later logs for recreate-linked RSS climb.
            DedicatedServerMemoryTelemetry.LogSnapshot(
                "host_start",
                emptyInProcessRecreates: 0,
                playerCount: 0);
            _lastMemoryLogUnixSeconds = CurrentUnixSeconds();
        }

        /// <summary>
        /// [UNITY] Main-thread tick stamp for the hang watchdog. Must stay cheap — no ECS queries.
        /// Match-end close only reads <see cref="MatchEndServerSignal"/> (a bool the sim already set).
        /// </summary>
        void Update()
        {
            StampMainThreadHeartbeat();
            TryBeginMatchEndClose();
            TryBeginFirstTeamEliminationHandoff();
        }

        public void NotifyLobbyReplaced(string newLobbyId, long createdAtEpochSeconds, bool isLatest, bool freshMap)
        {
            // --- NotifyLobbyReplaced ---
            _activeLobbyId = newLobbyId;
            _matchIsLatest = isLatest;
            _spawnedFromAge = false;
            _spawnedFromFull = false;
            _spawnedFromFirstElimination = false;
            _successorConfirmedUtc = null;
            _successorMissingPolls = 0;
            _localLobbyUnjoinableSinceUtc = null;
            if (createdAtEpochSeconds > 0)
            {
                _createdAtEpochSeconds = createdAtEpochSeconds;
                _gameStartedAtEpochSeconds = createdAtEpochSeconds;
            }

            // A new map starts its empty-hour clock over. A listing refresh must not,
            // or a stale lobby would keep the same conquest world alive forever.
            if (freshMap)
            {
                _emptySinceUtc = DateTime.UtcNow;
                _pendingFreshMapEpoch = 0;
            }

            DedicatedServerFileLog.Append(
                "lobby",
                "Lobby replaced id=" + newLobbyId + " isLatest=" + isLatest +
                " freshMap=" + freshMap +
                " gameStartedAt=" + _gameStartedAtEpochSeconds +
                " emptyInProcessRecreates=" + _successfulEmptyInProcessRecreates);
        }

        /// <summary>
        /// Pauses or resumes the main-thread hang watchdog. Session manager sets this around
        /// <c>RecreateDedicatedMatchAsync</c> so long UGS/Relay awaits are not treated as a hang.
        /// </summary>
        /// <param name="paused">True while recreate is in progress.</param>
        public static void SetHangWatchdogPaused(bool paused)
        {
            if (s_Instance == null)
                return;
            Volatile.Write(ref s_Instance._hangWatchdogPausedFlag, paused ? 1 : 0);
            if (!paused)
                s_Instance.StampMainThreadHeartbeat();
        }

        /// <summary>
        /// Starts lobby close + a fresh server process the first time this match is won.
        /// Players already connected stay so they can leave from the congrats card.
        /// </summary>
        void TryBeginMatchEndClose()
        {
            if (_matchEndCloseStarted || _processExitRequested || _config == null)
                return;
            if (!MatchEndServerSignal.IsMatchWon)
                return;
            // Age, full, or first-team handoff in flight — retry next tick rather than spawning twice.
            if (_handoffInProgress)
                return;

            _matchEndCloseStarted = true;
            _handoffInProgress = true;
            if (_handoffCoroutine != null)
                StopCoroutine(_handoffCoroutine);
            _handoffCoroutine = StartCoroutine(RunMatchEndClose());
        }

        /// <summary>
        /// Opens the next IsLatest game the first time this latest match loses a team while
        /// the conquest is still going. <see cref="FirstTeamEliminatedServerSignal"/> is set
        /// on the capture tick, so this does not wait for the 3-second rotation poll.
        /// </summary>
        void TryBeginFirstTeamEliminationHandoff()
        {
            if (_spawnedFromFirstElimination || _matchEndCloseStarted || _processExitRequested)
                return;
            if (!_matchIsLatest || _handoffInProgress || _config == null)
                return;
            if (!FirstTeamEliminatedServerSignal.IsSignaled)
                return;

            string lobbyId = _activeLobbyId;
            if (string.IsNullOrWhiteSpace(lobbyId))
                return;

            Debug.Log("[TitanOrbitDedicatedServerHost] First team eliminated: starting handoff for " + lobbyId);
            BeginRotationHandoff(lobbyId, "first_team_eliminated", nextIsLatest: true);
        }

        /// <summary>
        /// Closes this lobby so Join Game cannot re-enter the finished map, then spawns a
        /// new IsLatest process. Skips the spawn when first-team elimination already published
        /// that successor. Exits immediately if nobody is left on the end screen.
        /// </summary>
        IEnumerator RunMatchEndClose()
        {
            string lobbyId = _activeLobbyId;
            // First-team elimination already opened the next IsLatest game. Closing again
            // must not publish a second one.
            bool successorAlreadyLive = _spawnedFromFirstElimination;
            DedicatedServerFileLog.Append(
                "match",
                successorAlreadyLive
                    ? "Match won — closing this game; successor already live from first team elimination lobby=" + lobbyId
                    : "Match won — closing this game and spawning a fresh one lobby=" + lobbyId);
            Debug.Log(successorAlreadyLive
                ? "[TitanOrbitDedicatedServerHost] Match won — closing lobby " + lobbyId +
                  ". Next game was already opened when the first team was eliminated."
                : "[TitanOrbitDedicatedServerHost] Match won — closing lobby " + lobbyId +
                  " and starting a new game.");

            if (TitanOrbitSessionManager.Instance != null && !string.IsNullOrWhiteSpace(lobbyId))
            {
                Task closeTask = TitanOrbitSessionManager.Instance.CloseLobbyForNewJoinersAsync(lobbyId, "match_won");
                while (!closeTask.IsCompleted)
                    yield return null;
            }

            _matchIsLatest = false;

            // The congrats card waits on this RPC. Send it as soon as the lobby is closed.
            // Successor spawn can take minutes; players must not sit on CLOSING MATCH for that.
            SignalMatchClosedToClients();
            for (int flush = 0; flush < 8; flush++)
                yield return null;

            bool successorReady = successorAlreadyLive;
            if (!successorReady)
            {
                bool queryOk = false;
                bool otherValid = false;
                yield return QueryOtherValidDedicatedGameCoroutine(
                    lobbyId,
                    (ok, exists) =>
                    {
                        queryOk = ok;
                        otherValid = exists;
                    });
                if (queryOk && otherValid)
                {
                    successorReady = true;
                    DedicatedServerFileLog.Append(
                        "match",
                        "Match won — skip spawn; another valid game already listed lobby=" + lobbyId);
                    Debug.Log("[TitanOrbitDedicatedServerHost] Match won — another valid game is already live; not creating another.");
                }
            }

            for (int attempt = 1; attempt <= MaxSpawnAttemptsPerHandoff && !successorReady; attempt++)
            {
                if (!TrySpawnNextMatch(nextIsLatest: true))
                {
                    DedicatedServerFileLog.Append(
                        "match",
                        "Match-end SpawnNextMatch failed attempt=" + attempt + "/" + MaxSpawnAttemptsPerHandoff);
                    yield return new WaitForSeconds(SpawnRetryDelaySeconds);
                    continue;
                }

                Task<bool> waitTask = WaitForSuccessorLobbyAsync(
                    lobbyId,
                    requireLatest: true,
                    TimeSpan.FromSeconds(SuccessorWaitSecondsPerSpawnAttempt));
                while (!waitTask.IsCompleted)
                    yield return null;

                successorReady = !waitTask.IsFaulted && waitTask.Result;
                if (!successorReady)
                {
                    DedicatedServerFileLog.Append(
                        "match",
                        "Match-end successor wait failed attempt=" + attempt + "/" + MaxSpawnAttemptsPerHandoff);
                    yield return new WaitForSeconds(SpawnRetryDelaySeconds);
                }
            }

            _matchEndSuccessorReady = successorReady;
            _handoffInProgress = false;
            _handoffCoroutine = null;

            // Second send: a client who missed the first reliable RPC (sent before this
            // connection was ready to receive) can still leave without the timeout.
            SignalMatchClosedToClients();

            int players = TitanOrbitSessionManager.Instance != null
                ? TitanOrbitSessionManager.Instance.GetServerConnectedPlayerCount()
                : 0;
            DedicatedServerFileLog.Append(
                "match",
                "Match-end handoff successorReady=" + successorReady + " playersOnEndScreen=" + players);

            if (players == 0)
                ExitFinishedMatchProcess(successorReady);
        }

        /// <summary>
        /// Tells clients still on the congrats card that this game is closed and they can
        /// return to the menu. Safe to call more than once.
        /// </summary>
        static void SignalMatchClosedToClients()
        {
            if (!MatchCloseNetNotify.BroadcastCompleted())
            {
                DedicatedServerFileLog.Append("match", "Match-close signal skipped — ServerWorld missing");
                Debug.LogWarning("[TitanOrbitDedicatedServerHost] Could not tell clients the match is closed — no ServerWorld.");
                return;
            }

            DedicatedServerFileLog.Append("match", "Match-close signal sent to clients still on the end screen");
            Debug.Log("[TitanOrbitDedicatedServerHost] Told end-screen clients this match is closed.");
        }

        /// <summary>
        /// Leaves this finished process. Exit 0 when a fresh game is already browseable so
        /// systemd does not start a duplicate. Exit 1 when the spawn failed so a cold
        /// restart becomes the next game.
        /// </summary>
        /// <param name="successorReady">True when a new IsLatest lobby was confirmed.</param>
        void ExitFinishedMatchProcess(bool successorReady)
        {
            if (_processExitRequested)
                return;

            _processExitRequested = true;
            if (successorReady)
            {
                DedicatedServerFileLog.Append(
                    "match",
                    "Finished match empty — exit 0 (the next game is the successor process)");
                Debug.Log("[TitanOrbitDedicatedServerHost] Finished match empty — exiting. Next game is live.");
                Application.Quit(0);
                return;
            }

            DedicatedServerFileLog.Append(
                "match",
                "Finished match empty — successor missing, exit 1 so a fresh process becomes the next game");
            Debug.LogWarning("[TitanOrbitDedicatedServerHost] Finished match empty — no successor, exiting for a fresh process.");
            Application.Quit(1);
        }

        IEnumerator RotationLoop()
        {
            // --- RotationLoop ---
            var wait = new WaitForSeconds(3f);
            while (true)
            {
                if (_processExitRequested)
                {
                    yield return wait;
                    continue;
                }

                bool pendingEmptyRecreate = false;
                bool pendingStaleRecreate = false;
                try
                {
                        TryBeginMatchEndClose();
                        int playerCount = TitanOrbitSessionManager.Instance != null
                            ? TitanOrbitSessionManager.Instance.GetServerConnectedPlayerCount()
                            : 0;

                        // Finished match: do not republish this map. Exit once end-screen players are gone.
                        if (_matchEndCloseStarted)
                        {
                            if (playerCount == 0 && !_handoffInProgress && !_processExitRequested)
                                ExitFinishedMatchProcess(_matchEndSuccessorReady);
                        }
                        else if (!_handoffInProgress)
                        {
                            string lobbyId = _activeLobbyId;
                            TrackEmptyMatchTime(playerCount);

                        bool isFull = TitanOrbitSessionManager.Instance != null &&
                                      TitanOrbitSessionManager.Instance.IsServerMatchRosterFull(playerCount);
                        long nowEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        long ageSeconds = nowEpoch - _createdAtEpochSeconds;

                        if (!IsRecreateInProgress() && playerCount == 0 && _emptySinceUtc.HasValue &&
                            !string.IsNullOrWhiteSpace(lobbyId))
                        {
                            double emptySeconds = (DateTime.UtcNow - _emptySinceUtc.Value).TotalSeconds;
                            if (emptySeconds >= _config.EmptyMatchRecreateSeconds)
                                pendingEmptyRecreate = true;
                        }

                        // [TITAN-ORBIT] Fast path when our lobby was closed or heartbeat-stale (tracked by self-heal).
                        if (!IsRecreateInProgress() && playerCount == 0 && _localLobbyUnjoinableSinceUtc.HasValue)
                        {
                            double unjoinableSeconds =
                                (DateTime.UtcNow - _localLobbyUnjoinableSinceUtc.Value).TotalSeconds;
                            if (unjoinableSeconds >= _config.StaleLobbyRecreateSeconds)
                                pendingStaleRecreate = true;
                        }

                        // [TITAN-ORBIT] Age rotation is off in production (AgeThresholdSeconds == 0).
                        // Opening a second lobby at 30 minutes left two games in Join Game while
                        // the first still had seats. A full roster still opens a successor here.
                        // First team elimination is handled from the capture signal in Update.
                        if (_config.AgeThresholdSeconds > 0 &&
                            _matchIsLatest && !_spawnedFromAge && playerCount > 0 &&
                            ageSeconds >= _config.AgeThresholdSeconds && !isFull)
                        {
                            Debug.Log("[TitanOrbitDedicatedServerHost] Age rotation: starting handoff for " + lobbyId);
                            BeginRotationHandoff(lobbyId, "age_rotation", nextIsLatest: true);
                        }
                        else if (!_spawnedFromFull && isFull)
                        {
                            // Full = no room for more players; close listing and spawn capacity elsewhere.
                            bool nextIsLatest = _matchIsLatest;
                            Debug.Log("[TitanOrbitDedicatedServerHost] Full rotation: starting handoff for " + lobbyId);
                            BeginRotationHandoff(lobbyId, "full_rotation", nextIsLatest);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[TitanOrbitDedicatedServerHost] Rotation error: " + ex.Message);
                }

                // In-process recreate — skip while a process handoff is in flight (Relay churn).
                // [TITAN-ORBIT] Only when playerCount==0 (gated above). Process recycle counts ONLY
                // empty_match_recreate (1-hour idle) — never stale/self-heal (those must repair
                // without exiting, or Join Game goes empty more often).
                if ((pendingEmptyRecreate || pendingStaleRecreate) && !_handoffInProgress &&
                    TitanOrbitSessionManager.Instance != null)
                {
                    // Empty-hour wins when both are due — that path rolls a new map.
                    string reason = pendingEmptyRecreate ? "empty_match_recreate" : "stale_lobby_recreate";
                    bool isIdleEmptyRecreate = reason == "empty_match_recreate";

                    // [TITAN-ORBIT] Prefer process recycle over another Relay swap when already thrashing
                    // or over RSS budget (2026-07-26: recreate during STRUGGLING did not save the VM).
                    if (isIdleEmptyRecreate && TryGetEmptyPressureRecycleReason(out string pressureReason))
                    {
                        DedicatedServerMemoryTelemetry.LogSnapshot(
                            "before_recycle_" + pressureReason,
                            _successfulEmptyInProcessRecreates,
                            playerCount: 0);
                        yield return ExitForProcessRecycleCoroutine(pressureReason);
                        yield break;
                    }

                    if (isIdleEmptyRecreate && ShouldRecycleProcessInsteadOfInProcessEmptyRecreate())
                    {
                        DedicatedServerMemoryTelemetry.LogSnapshot(
                            "before_recycle_idle_count",
                            _successfulEmptyInProcessRecreates,
                            playerCount: 0);
                        yield return ExitForProcessRecycleCoroutine(reason + "_process_recycle");
                        yield break;
                    }

                    if (isIdleEmptyRecreate)
                    {
                        bool queryOk = false;
                        bool otherValid = false;
                        yield return QueryOtherValidDedicatedGameCoroutine(
                            _activeLobbyId,
                            (ok, exists) =>
                            {
                                queryOk = ok;
                                otherValid = exists;
                            });
                        if (queryOk && otherValid)
                        {
                            DedicatedServerFileLog.Append(
                                "self_heal",
                                "Skip empty map roll; another valid game already listed lobby=" + _activeLobbyId);
                            Debug.Log("[TitanOrbitDedicatedServerHost] Empty map roll skipped — another valid game is already live.");
                            yield return wait;
                            continue;
                        }
                    }

                    yield return RunInProcessRecreateCoroutine(
                        reason,
                        forceIsLatest: true,
                        countAsEmptyRecycle: isIdleEmptyRecreate,
                        rollNewMap: isIdleEmptyRecreate);
                }

                yield return wait;
            }
        }

        /// <summary>
        /// [TITAN-ORBIT] Ensures at least one joinable IsLatest dedicated lobby exists; recreates when this server is idle.
        /// </summary>
        IEnumerator JoinableLobbySelfHealLoop()
        {
            // --- JoinableLobbySelfHealLoop ---
            var wait = new WaitForSeconds(SelfHealPollIntervalSeconds);
            while (true)
            {
                yield return wait;

                if (IsRecreateInProgress() || _handoffInProgress)
                    continue;

                Task selfHealTask = EvaluateJoinableLobbySelfHealAsync();
                while (!selfHealTask.IsCompleted)
                    yield return null;
            }
        }

        async Task EvaluateJoinableLobbySelfHealAsync()
        {
            // --- EvaluateJoinableLobbySelfHealAsync ---
            try
            {
                if (TitanOrbitSessionManager.Instance == null)
                    return;

                int playerCount = TitanOrbitSessionManager.Instance.GetServerConnectedPlayerCount();
                if (await TryReviveEliminationSuccessorAsync())
                    return;

                if (playerCount > 0)
                {
                    _localLobbyUnjoinableSinceUtc = null;
                    return;
                }

                // This loop keeps a latest game listed, so an older match does not count.
                bool ourLobbyJoinable = await TitanOrbitLobbyService.TryIsLobbyJoinableByIdAsync(
                    _activeLobbyId, requireLatest: true);
                if (ourLobbyJoinable)
                {
                    _localLobbyUnjoinableSinceUtc = null;
                    return;
                }

                bool anyJoinableLatest = await TitanOrbitLobbyService.QueryAnyJoinableLatestDedicatedLobbyExistsAsync();
                if (anyJoinableLatest)
                {
                    // Another process already publishes a fresh IsLatest lobby (e.g. after handoff).
                    _localLobbyUnjoinableSinceUtc = null;
                    return;
                }

                if (!_localLobbyUnjoinableSinceUtc.HasValue)
                {
                    // One bad read must not delete the match a disconnected player is about to rejoin.
                    // Rotation recreates after StaleLobbyRecreateSeconds if it is still unjoinable.
                    _localLobbyUnjoinableSinceUtc = DateTime.UtcNow;
                    DedicatedServerFileLog.Append(
                        "self_heal",
                        "Lobby unjoinable; waiting before recreate lobby=" + _activeLobbyId);
                    Debug.LogWarning("[TitanOrbitDedicatedServerHost] Self-heal: lobby " + _activeLobbyId +
                                     " looks unjoinable. Keeping it until the stale window elapses.");
                    return;
                }

                int waitSeconds = _config != null ? _config.StaleLobbyRecreateSeconds : 10;
                double unjoinableSeconds = (DateTime.UtcNow - _localLobbyUnjoinableSinceUtc.Value).TotalSeconds;
                if (unjoinableSeconds < waitSeconds)
                    return;

                // [TITAN-ORBIT] Self-heal must recreate in-process — never exit here.
                // Exiting when there is already no joinable lobby made Join Game empty more often.
                Debug.LogWarning("[TitanOrbitDedicatedServerHost] Self-heal: no joinable latest lobby in UGS; recreating.");
                DedicatedServerFileLog.Append("self_heal", "self_heal_no_joinable_latest lobby=" + _activeLobbyId);

                var result = await TitanOrbitSessionManager.Instance.RecreateDedicatedMatchAsync(_config, forceIsLatest: true);
                if (result != null)
                    NotifyLobbyReplaced(result.LobbyId, result.CreatedAtEpochSeconds, result.IsLatest, freshMap: false);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[TitanOrbitDedicatedServerHost] Self-heal error: " + e.Message);
            }
        }

        /// <summary>
        /// The elimination handoff already published a successor, then that lobby disappeared
        /// (systemd cgroup kill, crash). Spawn another IsLatest game. A live successor is left alone.
        /// </summary>
        /// <returns>True when a replacement handoff was started.</returns>
        async Task<bool> TryReviveEliminationSuccessorAsync()
        {
            if (!_spawnedFromFirstElimination || _matchIsLatest || _matchEndCloseStarted || _processExitRequested)
                return false;
            if (_handoffInProgress || string.IsNullOrWhiteSpace(_activeLobbyId))
                return false;
            if (_rotationHandoffRetryAfterUtc.HasValue && DateTime.UtcNow < _rotationHandoffRetryAfterUtc.Value)
                return false;
            if (!_successorConfirmedUtc.HasValue ||
                (DateTime.UtcNow - _successorConfirmedUtc.Value).TotalSeconds < SuccessorReviveGraceSeconds)
                return false;

            bool anyJoinableLatest;
            try
            {
                anyJoinableLatest = await TitanOrbitLobbyService.QueryAnyJoinableLatestDedicatedLobbyExistsAsync();
            }
            catch (Exception e)
            {
                DedicatedServerFileLog.Append("rotation", "Successor revive query failed", e);
                return false;
            }

            if (_handoffInProgress || _matchEndCloseStarted || _processExitRequested || _matchIsLatest)
                return false;

            if (anyJoinableLatest)
            {
                _successorMissingPolls = 0;
                return false;
            }

            _successorMissingPolls++;
            DedicatedServerFileLog.Append(
                "rotation",
                "Elimination successor not joinable poll=" + _successorMissingPolls + "/" +
                SuccessorMissingPollsBeforeRevive + " lobby=" + _activeLobbyId);
            if (_successorMissingPolls < SuccessorMissingPollsBeforeRevive)
                return false;

            _successorMissingPolls = 0;
            _spawnedFromFirstElimination = false;
            Debug.LogWarning("[TitanOrbitDedicatedServerHost] Elimination successor is gone — starting another game.");
            DedicatedServerFileLog.Append(
                "rotation",
                "Successor missing — spawning a replacement for " + _activeLobbyId);
            BeginRotationHandoff(_activeLobbyId, "successor_missing", nextIsLatest: true);
            return true;
        }

        /// <summary>Starts a single handoff coroutine; keeps <c>_matchIsLatest</c> until successor is confirmed.</summary>
        void BeginRotationHandoff(string closingLobbyId, string reason, bool nextIsLatest)
        {
            // --- BeginRotationHandoff ---
            if (_handoffInProgress || string.IsNullOrWhiteSpace(closingLobbyId))
                return;

            if (_rotationHandoffRetryAfterUtc.HasValue && DateTime.UtcNow < _rotationHandoffRetryAfterUtc.Value)
                return;

            if (_handoffCoroutine != null)
                StopCoroutine(_handoffCoroutine);

            _handoffCoroutine = StartCoroutine(RunRotationHandoff(closingLobbyId, reason, nextIsLatest));
        }

        /// <summary>
        /// Spawn successor with retries, wait for its UGS lobby, then hand off listing state.
        /// The previous match is demoted from IsLatest but stays IsOpen, so Join Game lists
        /// it next to the new server. A match that has already been won is closed. On failure
        /// the old lobby stays open and heartbeating so browse never goes empty.
        /// </summary>
        IEnumerator RunRotationHandoff(string closingLobbyId, string reason, bool nextIsLatest)
        {
            // --- RunRotationHandoff ---
            _handoffInProgress = true;
            DedicatedServerFileLog.Append("rotation", "Handoff started reason=" + reason + " closing=" + closingLobbyId +
                                                  " nextIsLatest=" + nextIsLatest);

            bool queryOk = false;
            bool otherValid = false;
            yield return QueryOtherValidDedicatedGameCoroutine(
                closingLobbyId,
                (ok, exists) =>
                {
                    queryOk = ok;
                    otherValid = exists;
                });
            if (queryOk && otherValid)
            {
                DedicatedServerFileLog.Append(
                    "rotation",
                    "Skip spawn reason=" + reason + " — another valid game already listed closing=" + closingLobbyId);
                Debug.Log("[TitanOrbitDedicatedServerHost] Not creating a new game (" + reason +
                          ") — another valid game is already live.");

                int playersStillConnected = TitanOrbitSessionManager.Instance != null
                    ? TitanOrbitSessionManager.Instance.GetServerConnectedPlayerCount()
                    : 0;
                bool hardCloseListing = MatchEndServerSignal.IsMatchWon;
                if (TitanOrbitSessionManager.Instance != null)
                {
                    Task listingTask = hardCloseListing
                        ? TitanOrbitSessionManager.Instance.CloseLobbyForNewJoinersAsync(closingLobbyId, reason)
                        : TitanOrbitSessionManager.Instance.DemoteFromLatestKeepOpenAsync(closingLobbyId, reason);
                    while (!listingTask.IsCompleted)
                        yield return null;
                }

                if (string.Equals(reason, "age_rotation", StringComparison.Ordinal))
                    _spawnedFromAge = true;
                else if (string.Equals(reason, "full_rotation", StringComparison.Ordinal))
                    _spawnedFromFull = true;
                else if (string.Equals(reason, "first_team_eliminated", StringComparison.Ordinal) ||
                         string.Equals(reason, "successor_missing", StringComparison.Ordinal))
                {
                    _spawnedFromFirstElimination = true;
                    _successorConfirmedUtc = DateTime.UtcNow;
                    _successorMissingPolls = 0;
                }

                _matchIsLatest = false;
                _rotationHandoffRetryAfterUtc = null;
                _handoffInProgress = false;
                _handoffCoroutine = null;
                DedicatedServerFileLog.Append(
                    "rotation",
                    "Handoff skipped — used existing valid game reason=" + reason +
                    " lobby=" + closingLobbyId + " players=" + playersStillConnected);
                yield break;
            }

            bool handoffComplete = false;
            for (int attempt = 1; attempt <= MaxSpawnAttemptsPerHandoff && !handoffComplete; attempt++)
            {
                if (!TrySpawnNextMatch(nextIsLatest))
                {
                    Debug.LogWarning("[TitanOrbitDedicatedServerHost] SpawnNextMatch failed (attempt " + attempt + "/" +
                                     MaxSpawnAttemptsPerHandoff + ") for " + reason + ".");
                    DedicatedServerFileLog.Append("rotation", "SpawnNextMatch failed attempt=" + attempt + " " + reason);
                    yield return new WaitForSeconds(SpawnRetryDelaySeconds);
                    continue;
                }

                Task<bool> waitTask = WaitForSuccessorLobbyAsync(
                    closingLobbyId,
                    requireLatest: nextIsLatest,
                    TimeSpan.FromSeconds(SuccessorWaitSecondsPerSpawnAttempt));
                while (!waitTask.IsCompleted)
                    yield return null;

                bool successorReady = !waitTask.IsFaulted && waitTask.Result;
                if (!successorReady)
                {
                    Debug.LogWarning("[TitanOrbitDedicatedServerHost] Successor not detected (attempt " + attempt + "/" +
                                     MaxSpawnAttemptsPerHandoff + ") for " + reason + "; will retry spawn.");
                    DedicatedServerFileLog.Append("rotation", "Successor wait failed attempt=" + attempt + " " + reason);
                    yield return new WaitForSeconds(SpawnRetryDelaySeconds);
                    continue;
                }

                // --- Listing handoff (after successor is live) ---
                // A new server does not unlist this match. Full, in-progress, and just-opened
                // games stay IsOpen so Join Game shows all of them. Only a match that has
                // already been won leaves the list.
                int playersStillConnected = TitanOrbitSessionManager.Instance != null
                    ? TitanOrbitSessionManager.Instance.GetServerConnectedPlayerCount()
                    : 0;
                bool hardCloseListing = MatchEndServerSignal.IsMatchWon;

                Task listingTask = hardCloseListing
                    ? TitanOrbitSessionManager.Instance.CloseLobbyForNewJoinersAsync(closingLobbyId, reason)
                    : TitanOrbitSessionManager.Instance.DemoteFromLatestKeepOpenAsync(closingLobbyId, reason);
                while (!listingTask.IsCompleted)
                    yield return null;

                if (string.Equals(reason, "age_rotation", StringComparison.Ordinal))
                    _spawnedFromAge = true;
                else if (string.Equals(reason, "full_rotation", StringComparison.Ordinal))
                    _spawnedFromFull = true;
                else if (string.Equals(reason, "first_team_eliminated", StringComparison.Ordinal) ||
                         string.Equals(reason, "successor_missing", StringComparison.Ordinal))
                {
                    _spawnedFromFirstElimination = true;
                    _successorConfirmedUtc = DateTime.UtcNow;
                    _successorMissingPolls = 0;
                }

                _matchIsLatest = false;
                _rotationHandoffRetryAfterUtc = null;
                handoffComplete = true;
                string listingAction = hardCloseListing ? "closed" : "demoted_keep_open";
                DedicatedServerFileLog.Append("rotation", "Handoff complete reason=" + reason + " " + listingAction +
                                                      "=" + closingLobbyId + " players=" + playersStillConnected);
                Debug.Log("[TitanOrbitDedicatedServerHost] Handoff complete (" + reason + "); " + listingAction +
                          " lobby " + closingLobbyId + " players=" + playersStillConnected);
            }

            if (!handoffComplete)
            {
                _rotationHandoffRetryAfterUtc = DateTime.UtcNow.AddSeconds(HandoffFailureCooldownSeconds);
                Debug.LogError("[TitanOrbitDedicatedServerHost] Handoff failed after " + MaxSpawnAttemptsPerHandoff +
                               " attempts; keeping lobby open so browse stays populated. reason=" + reason +
                               " lobby=" + closingLobbyId + " nextRetryAfter=" +
                               HandoffFailureCooldownSeconds + "s");
                DedicatedServerFileLog.Append("rotation", "Handoff aborted — lobby kept open reason=" + reason +
                                                      " lobby=" + closingLobbyId);

                int playerCount = TitanOrbitSessionManager.Instance != null
                    ? TitanOrbitSessionManager.Instance.GetServerConnectedPlayerCount()
                    : 0;
                if (playerCount == 0)
                    yield return RunInProcessRecreateCoroutine("handoff_spawn_fallback", forceIsLatest: true);
            }

            _handoffInProgress = false;
            _handoffCoroutine = null;
        }

        /// <summary>
        /// Runs <see cref="TitanOrbitSessionManager.RecreateDedicatedMatchAsync"/> on the main thread
        /// (coroutine). Caller must already have verified the match is empty when
        /// <paramref name="countAsEmptyRecycle"/> is true.
        /// </summary>
        /// <param name="reason">Logged recreate reason.</param>
        /// <param name="forceIsLatest">Force new lobby IsLatest=1.</param>
        /// <param name="countAsEmptyRecycle">
        /// When true, increments the empty-recreate counter used for process recycle.
        /// </param>
        IEnumerator RunInProcessRecreateCoroutine(
            string reason,
            bool forceIsLatest,
            bool countAsEmptyRecycle = false,
            bool rollNewMap = false)
        {
            // --- RunInProcessRecreateCoroutine ---
            if (IsRecreateInProgress() || TitanOrbitSessionManager.Instance == null)
                yield break;

            DedicatedServerFileLog.Append(
                "self_heal",
                "In-process recreate reason=" + reason +
                " forceLatest=" + forceIsLatest +
                " emptyRecreateCount=" + _successfulEmptyInProcessRecreates);
            Task<TitanOrbitSessionManager.DedicatedMatchRecreateResult> recreateTask =
                TitanOrbitSessionManager.Instance.RecreateDedicatedMatchAsync(_config, forceIsLatest, rollNewMap);
            while (!recreateTask.IsCompleted)
                yield return null;

            if (recreateTask.IsFaulted)
            {
                DedicatedServerFileLog.Append(
                    "self_heal",
                    "In-process recreate FAULT reason=" + reason,
                    recreateTask.Exception);
                yield break;
            }

            if (recreateTask.Result != null)
            {
                var result = recreateTask.Result;
                NotifyLobbyReplaced(result.LobbyId, result.CreatedAtEpochSeconds, result.IsLatest, result.FreshMap);
                _spawnedFromAge = false;
                if (countAsEmptyRecycle && result.FreshMap)
                    NoteSuccessfulEmptyInProcessRecreate(reason);
            }
            else
            {
                DedicatedServerFileLog.Append("self_heal", "In-process recreate returned null reason=" + reason);
            }
        }

        /// <summary>
        /// Polls UGS that our lobby still exists. Only quits the process when the lobby is
        /// unreachable AND the match is empty — never kill an occupied conquest map on a UGS blip.
        /// </summary>
        IEnumerator LobbyPresenceWatchdogLoop()
        {
            // --- LobbyPresenceWatchdogLoop ---
            int consecutiveFailures = 0;
            const int threshold = 4;
            var wait = new WaitForSeconds(45f);
            while (true)
            {
                yield return wait;

                string lobbyId = _activeLobbyId;
                Task<Lobby> task = null;
                if (!string.IsNullOrWhiteSpace(lobbyId))
                    task = LobbyService.Instance.GetLobbyAsync(lobbyId);

                if (task != null)
                {
                    while (!task.IsCompleted)
                        yield return null;
                }

                try
                {
                    if (task == null)
                        continue;
                    if (task.Exception != null)
                        throw task.Exception;
                    consecutiveFailures = 0;
                }
                catch (Exception e)
                {
                    consecutiveFailures++;
                    Debug.LogWarning("[TitanOrbitDedicatedServerHost] Lobby presence check failed (" +
                                     consecutiveFailures + "/" + threshold + "): " + e.Message);
                    if (consecutiveFailures < threshold)
                        continue;

                    // [TITAN-ORBIT] Players still in sim → keep process alive; UGS can recover on next heartbeat.
                    int playerCount = TitanOrbitSessionManager.Instance != null
                        ? TitanOrbitSessionManager.Instance.GetServerConnectedPlayerCount()
                        : 0;
                    if (playerCount > 0)
                    {
                        DedicatedServerFileLog.Append("watchdog",
                            "Lobby unreachable but players=" + playerCount + "; keeping process alive.");
                        Debug.LogWarning("[TitanOrbitDedicatedServerHost] Lobby unreachable with " +
                                         playerCount + " player(s) connected — not exiting.");
                        consecutiveFailures = 0;
                        continue;
                    }

                    DedicatedServerFileLog.Append("watchdog", "Lobby unreachable; exiting empty process.");
                    Application.Quit(1);
                    yield break;
                }
            }
        }

        IEnumerator MatchRequestWatchdogLoop()
        {
            // --- MatchRequestWatchdogLoop ---
            var wait = new WaitForSeconds(60f);
            while (true)
            {
                yield return wait;
                if (IsRecreateInProgress())
                    continue;

                bool shouldProcess = _matchIsLatest;
                if (!shouldProcess)
                {
                    Task<bool> existsTask = TitanOrbitLobbyService.QueryAnyJoinableLatestDedicatedLobbyExistsAsync();
                    while (!existsTask.IsCompleted)
                        yield return null;
                    shouldProcess = !existsTask.IsFaulted && !existsTask.Result;
                }

                if (!shouldProcess)
                    continue;

                Task checkTask = ProcessMatchRequestsAsync();
                while (!checkTask.IsCompleted)
                    yield return null;
            }
        }

        async Task ProcessMatchRequestsAsync()
        {
            // --- ProcessMatchRequestsAsync ---
            try
            {
                QueryResponse response = await LobbyService.Instance.QueryLobbiesAsync(new QueryLobbiesOptions
                {
                    Count = 10,
                    Filters = new List<QueryFilter>
                    {
                        new QueryFilter(
                            QueryFilter.FieldOptions.S1,
                            TitanOrbitLobbyService.LobbyMatchRequestGameName,
                            QueryFilter.OpOptions.EQ),
                    },
                    Order = new List<QueryOrder>
                    {
                        new QueryOrder(asc: false, field: QueryOrder.FieldOptions.Created)
                    }
                });

                if (response?.Results == null || response.Results.Count == 0)
                    return;

                bool foundNew = false;
                foreach (Lobby requestLobby in response.Results)
                {
                    if (requestLobby == null || string.IsNullOrWhiteSpace(requestLobby.Id))
                        continue;
                    if (!_processedMatchRequestLobbyIds.Add(requestLobby.Id))
                        continue;
                    foundNew = true;
                }

                if (!foundNew)
                    return;

                int playerCount = TitanOrbitSessionManager.Instance.GetServerConnectedPlayerCount();
                if (playerCount > 0)
                    return;

                // A Join Game screen that queried an empty list posts one of these requests.
                // That happens after a disconnect even when this lobby is still the live match
                // (UGS lag, a stale read). Replacing it publishes a new game and the in-flight
                // rejoin is holding the old Relay code. Only recreate when this lobby is actually
                // gone or closed. A rate limit or timeout counts as still joinable.
                bool ourLobbyJoinable = await TitanOrbitLobbyService.TryIsLobbyJoinableByIdAsync(_activeLobbyId);
                if (ourLobbyJoinable)
                {
                    DedicatedServerFileLog.Append(
                        "lobby",
                        "Match request ignored; current lobby is still joinable id=" + _activeLobbyId);
                    Debug.Log("[TitanOrbitDedicatedServerHost] Match request ignored — lobby " +
                              _activeLobbyId + " is still joinable.");
                    return;
                }

                // [TITAN-ORBIT] Match request must recreate in-process — never exit (would empty Join Game).
                var result = await TitanOrbitSessionManager.Instance.RecreateDedicatedMatchAsync(_config, forceIsLatest: true);
                if (result != null)
                    NotifyLobbyReplaced(result.LobbyId, result.CreatedAtEpochSeconds, result.IsLatest, freshMap: false);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[TitanOrbitDedicatedServerHost] Match request watchdog: " + e.Message);
            }
        }

        /// <summary>
        /// When Relay invalidates the host allocation, or the UDP socket stops being read,
        /// the lobby heartbeat can still look fresh and Join Game lists a match whose join
        /// code never loads the map. Replace the allocation and keep this conquest map.
        /// </summary>
        IEnumerator RelayAllocationWatchLoop()
        {
            var wait = new WaitForSeconds(5f);
            while (true)
            {
                yield return wait;
                if (_processExitRequested || IsRecreateInProgress() || _handoffInProgress)
                    continue;
                if (TitanOrbitSessionManager.Instance == null)
                    continue;

                bool allocationInvalid = TitanOrbitRelayAllocationSignal.ConsumeServerInvalid();
                int rxBytes = 0;
                bool exitForUdp = false;
                bool udpWedged = !allocationInvalid &&
                                 TryNoteWedgedUdpListen(out rxBytes, out exitForUdp);
                if (exitForUdp)
                {
                    Debug.LogError("[TitanOrbitDedicatedServerHost] UDP receive queue stayed full after rebind; exiting.");
                    DedicatedServerFileLog.Append(
                        "netcode",
                        "UDP recv queue still stuck rxBytes=" + rxBytes + " — exiting for a fresh process");
                    _ = CloseLobbyAndExitAsync(_activeLobbyId, "udp_recv_wedged");
                    yield break;
                }

                if (!allocationInvalid && !udpWedged)
                    continue;

                string reason = allocationInvalid
                    ? "Relay allocation invalid — rebinding join code without wiping the match"
                    : "UDP recv queue stuck rxBytes=" + rxBytes +
                      " rebind=" + _udpWedgedRebinds + "/" + UdpRebindsBeforeProcessExit +
                      " — rebinding join code without wiping the match";
                DedicatedServerFileLog.Append("netcode", reason);
                Debug.LogWarning("[TitanOrbitDedicatedServerHost] " + reason);

                Task<bool> rebind = TitanOrbitSessionManager.Instance.RebindDedicatedRelayKeepMatchAsync();
                while (!rebind.IsCompleted)
                    yield return null;

                if (rebind.IsFaulted || !rebind.Result)
                {
                    _relayRebindFailures++;
                    DedicatedServerFileLog.Append(
                        "netcode",
                        "Relay rebind failed " + _relayRebindFailures + "/3");
                    if (_relayRebindFailures >= 3)
                    {
                        Debug.LogError("[TitanOrbitDedicatedServerHost] Relay rebind failed 3 times; exiting.");
                        _ = CloseLobbyAndExitAsync(_activeLobbyId, "relay_rebind_failed");
                        yield break;
                    }
                }
                else
                {
                    _relayRebindFailures = 0;
                }
            }
        }

        /// <summary>
        /// True when <c>/proc/self/net/udp</c> shows a receive queue that stayed large across
        /// several polls. The sim can keep ticking at 60 Hz while that socket is never read,
        /// so new joins never become connections and the loading bar stops at the local warmup.
        /// </summary>
        bool TryNoteWedgedUdpListen(out int rxBytes, out bool exitProcess)
        {
            rxBytes = 0;
            exitProcess = false;
            if (!LinuxDedicatedHostNative.IsLinuxHost)
                return false;
            if (Time.realtimeSinceStartup < _udpWatchQuietUntil)
                return false;
            if (!LinuxDedicatedHostNative.TryReadMaxUdpRxQueue(out rxBytes))
                return false;

            if (rxBytes < LinuxDedicatedHostNative.WedgedRxBytes)
            {
                _udpRxHighStreak = 0;
                _udpWedgedRebinds = 0;
                return false;
            }

            _udpRxHighStreak++;
            if (_udpRxHighStreak < UdpRxHighSamplesBeforeRebind)
                return false;

            _udpRxHighStreak = 0;
            _udpWedgedRebinds++;
            _udpWatchQuietUntil = Time.realtimeSinceStartup + UdpWatchQuietSeconds;
            if (_udpWedgedRebinds > UdpRebindsBeforeProcessExit)
            {
                exitProcess = true;
                return false;
            }

            return true;
        }

        IEnumerator NetcodeHealthLoop()
        {
            // --- NetcodeHealthLoop ---
            var wait = new WaitForSeconds(30f);
            while (true)
            {
                yield return wait;
                if (IsRecreateInProgress() || _handoffInProgress)
                    continue;

                if (!TitanOrbitSessionManager.Instance.IsServerListening())
                {
                    Debug.LogError("[TitanOrbitDedicatedServerHost] Server stopped listening; exiting.");
                    _ = CloseLobbyAndExitAsync(_activeLobbyId, "netcode_not_listening");
                    yield break;
                }
            }
        }

        /// <summary>
        /// Periodic RSS/entity telemetry plus empty-process recycle on RSS budget or sustained
        /// STRUGGLING. Never exits while players are connected.
        /// </summary>
        IEnumerator MemoryHealthLoop()
        {
            // --- MemoryHealthLoop ---
            var wait = new WaitForSeconds(MemoryHealthPollSeconds);
            while (true)
            {
                yield return wait;
                if (_processExitRequested || IsRecreateInProgress() || _handoffInProgress)
                    continue;
                if (TitanOrbitSessionManager.Instance == null || _config == null)
                    continue;

                int playerCount = TitanOrbitSessionManager.Instance.GetServerConnectedPlayerCount();

                // --- Periodic telemetry (occupied or empty) ---
                int logInterval = _config.MemoryLogIntervalSeconds;
                int now = CurrentUnixSeconds();
                if (logInterval > 0 && now - _lastMemoryLogUnixSeconds >= logInterval)
                {
                    DedicatedServerMemoryTelemetry.LogSnapshot(
                        "periodic",
                        _successfulEmptyInProcessRecreates,
                        playerCount);
                    _lastMemoryLogUnixSeconds = now;
                }

                // --- Empty-only pressure recycle ---
                if (playerCount > 0)
                    continue;

                if (TryGetEmptyPressureRecycleReason(out string reason))
                {
                    DedicatedServerMemoryTelemetry.LogSnapshot(
                        "before_recycle_" + reason,
                        _successfulEmptyInProcessRecreates,
                        playerCount: 0);
                    yield return ExitForProcessRecycleCoroutine(reason);
                    yield break;
                }
            }
        }

        /// <summary>
        /// Evaluates RSS / struggling empty-recycle (not idle-recreate count — that path is in RotationLoop).
        /// </summary>
        /// <param name="reason">Exit reason for the file log when true.</param>
        /// <returns>True when this empty process should exit now.</returns>
        bool TryGetEmptyPressureRecycleReason(out string reason)
        {
            // --- TryGetEmptyPressureRecycleReason ---
            reason = null;
            if (_config == null)
                return false;

            if (DedicatedServerMemoryTelemetry.ShouldRecycleEmptyDueToRss(_config.RssRecycleMb))
            {
                DedicatedServerMemoryTelemetry.TryReadProcessMemoryMb(out int rssMb, out _);
                reason = "rss_recycle_" + rssMb + "mb_ge_" + _config.RssRecycleMb;
                return true;
            }

            if (DedicatedServerMemoryTelemetry.ShouldRecycleEmptyDueToStruggling(
                    _config.StrugglingSamplesBeforeRecycle))
            {
                reason = "struggling_recycle_streak_" +
                         DedicatedServerMemoryTelemetry.ConsecutiveStrugglingSamples;
                return true;
            }

            return false;
        }

        static bool IsRecreateInProgress()
        {
            return TitanOrbitSessionManager.Instance != null &&
                   TitanOrbitSessionManager.Instance.IsRecreateDedicatedMatchInProgress;
        }

        /// <summary>
        /// Asks UGS whether another live game still has every team. Query failure is reported
        /// as not-ok so the caller can still create a game rather than leave Join Game empty.
        /// </summary>
        IEnumerator QueryOtherValidDedicatedGameCoroutine(string excludeLobbyId, Action<bool, bool> onDone)
        {
            Task<bool> queryTask = TitanOrbitLobbyService.QueryAnyOtherValidDedicatedGameExistsAsync(excludeLobbyId);
            while (!queryTask.IsCompleted)
                yield return null;

            if (queryTask.IsFaulted)
            {
                Exception error = queryTask.Exception != null
                    ? queryTask.Exception.GetBaseException()
                    : null;
                DedicatedServerFileLog.Append(
                    "lobby",
                    "Valid-game query failed; allowing create. " + (error != null ? error.Message : "unknown"));
                Debug.LogWarning("[TitanOrbitDedicatedServerHost] Valid-game query failed: " +
                                 (error != null ? error.Message : "unknown"));
                onDone?.Invoke(false, false);
                yield break;
            }

            onDone?.Invoke(true, queryTask.Result);
        }

        /// <summary>
        /// Tracks when the match became empty. Countdown for idle recreate starts (or resets) at the
        /// moment the last player leaves — never while anyone is still connected.
        /// </summary>
        /// <param name="playerCount">Live NetCode <c>NetworkStreamConnection</c> count on ServerWorld.</param>
        void TrackEmptyMatchTime(int playerCount)
        {
            // --- TrackEmptyMatchTime ---
            // Anyone still playing → clear idle clock (occupied matches must not age into teardown).
            if (playerCount > 0)
            {
                _emptySinceUtc = null;
                return;
            }

            // First sample at zero players: start EmptyMatchRecreateSeconds countdown from now.
            // [TITAN-ORBIT] Also wipe orphan ships immediately so a mid-idle joiner is not offered
            // the previous player's hull via NetworkId reuse. Map planets stay.
            if (!_emptySinceUtc.HasValue)
            {
                _emptySinceUtc = DateTime.UtcNow;
                DedicatedServerFileLog.Append("idle",
                    "Empty match countdown started (last player left) lobby=" + _activeLobbyId +
                    " recreateAfterSeconds=" + (_config != null ? _config.EmptyMatchRecreateSeconds : -1));
                Debug.Log("[TitanOrbitDedicatedServerHost] Last player left — empty-idle countdown started (" +
                          (_config != null ? _config.EmptyMatchRecreateSeconds : -1) + "s).");
                if (TitanOrbitSessionManager.Instance != null)
                    TitanOrbitSessionManager.Instance.WipeOrphanPlayerShipsAndResetRosters();
            }
        }

        /// <summary>
        /// Launches a sibling headless process for rotation. On Linux this uses
        /// <c>posix_spawn</c> because IL2CPP <see cref="Process.Start"/> throws
        /// <c>Win32Exception</c> "Native error= Success" and does not create the child.
        /// Returns false when the executable cannot be resolved or spawn fails.
        /// </summary>
        bool TrySpawnNextMatch(bool nextIsLatest)
        {
            // --- Attempt resolution ---
            try
            {
                if (!TryResolveServerExecutable(out string exePath))
                {
                    Debug.LogError("[TitanOrbitDedicatedServerHost] Cannot determine server executable path.");
                    DedicatedServerFileLog.Append("rotation", "SpawnNextMatch failed: executable not resolved");
                    return false;
                }

                int pid = Process.GetCurrentProcess().Id;
                int derivedPort = _config.ServerPort + (pid % 2000) + UnityEngine.Random.Range(0, 2000);
                if (derivedPort > 65000)
                    derivedPort = 65000;

                string args =
#if !UNITY_SERVER
                    "-batchmode -nographics " +
#endif
                    "--titanOrbitDedicated=1 " +
                    $"--maxPlayers={_config.MaxPlayers} " +
                    $"--serverPort={derivedPort} " +
                    $"--relayProtocol={_config.RelayProtocol} " +
                    $"--serverListenAddress={_config.ServerListenAddress} " +
                    $"--emptyMatchRecreateSeconds={_config.EmptyMatchRecreateSeconds} " +
                    $"--ageThresholdSeconds={_config.AgeThresholdSeconds} " +
                    $"--staleLobbyRecreateSeconds={_config.StaleLobbyRecreateSeconds} " +
                    $"--maxInProcessEmptyRecreates={_config.MaxInProcessEmptyRecreates} " +
                    $"--mainThreadHangQuitSeconds={_config.MainThreadHangQuitSeconds} " +
                    $"--rssRecycleMb={_config.RssRecycleMb} " +
                    $"--strugglingSamplesBeforeRecycle={_config.StrugglingSamplesBeforeRecycle} " +
                    $"--memoryLogIntervalSeconds={_config.MemoryLogIntervalSeconds} " +
                    $"--waitNetworkManagerSeconds={_config.WaitNetworkManagerSeconds} " +
                    $"--isLatest={(nextIsLatest ? 1 : 0)} " +
                    "--spawnedSuccessor=1";

                if (!string.IsNullOrWhiteSpace(_config.ServerExecutablePath))
                    args += $" --serverExecutablePath={_config.ServerExecutablePath}";

                string logLine = "SpawnNextMatch exe=\"" + exePath + "\" args=\"" + args + "\"";
                DedicatedServerFileLog.Append("rotation", logLine);
                Debug.Log("[TitanOrbitDedicatedServerHost] " + logLine);

                string workDir = Environment.CurrentDirectory;
                if (LinuxDedicatedHostNative.IsLinuxHost)
                {
                    if (!LinuxDedicatedHostNative.TryPosixSpawn(exePath, workDir, args, out int childPid, out string spawnError))
                    {
                        DedicatedServerFileLog.Append(
                            "rotation",
                            "posix_spawn failed: " + spawnError + " — trying Process.Start");
                        Debug.LogWarning("[TitanOrbitDedicatedServerHost] posix_spawn failed: " + spawnError);
                    }
                    else
                    {
                        DedicatedServerFileLog.Append(
                            "rotation",
                            "SpawnNextMatch posix_spawn pid=" + childPid + " isLatest=" + nextIsLatest +
                            " port=" + derivedPort);
                        Debug.Log("[TitanOrbitDedicatedServerHost] SpawnNextMatch posix_spawn pid=" + childPid +
                                  " isLatest=" + nextIsLatest + " port=" + derivedPort);
                        return true;
                    }
                }

                Process.Start(new ProcessStartInfo(exePath, args)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WorkingDirectory = workDir
                });

                Debug.Log("[TitanOrbitDedicatedServerHost] SpawnNextMatch started isLatest=" + nextIsLatest +
                          " port=" + derivedPort);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[TitanOrbitDedicatedServerHost] SpawnNextMatch failed: " + e.Message);
                DedicatedServerFileLog.Append("rotation", "SpawnNextMatch exception", e);
                return false;
            }
        }

        /// <summary>
        /// Resolves the player binary for rotation spawns. On Linux GCE, <c>MainModule</c> can be empty;
        /// fall back to siblings of <c>Application.dataPath</c> (deploy root) or <see cref="TitanOrbitServerCommandLine.ServerExecutablePath"/>.
        /// </summary>
        bool TryResolveServerExecutable(out string exePath)
        {
            // --- CLI override ---
            if (!string.IsNullOrWhiteSpace(_config?.ServerExecutablePath))
            {
                exePath = _config.ServerExecutablePath.Trim();
                if (File.Exists(exePath))
                    return true;

                Debug.LogWarning("[TitanOrbitDedicatedServerHost] serverExecutablePath not found: " + exePath);
            }

            // --- MainModule ---
            exePath = null;
            try
            {
                exePath = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                    return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[TitanOrbitDedicatedServerHost] MainModule lookup failed: " + e.Message);
            }

            string baseDir = Application.dataPath != null ? Path.GetDirectoryName(Application.dataPath) : null;
            if (string.IsNullOrEmpty(baseDir))
                return false;

            string[] candidates = { "TitanOrbitServer.x86_64", "TitanOrbitServer" };
            for (int i = 0; i < candidates.Length; i++)
            {
                string candidate = Path.Combine(baseDir, candidates[i]);
                if (File.Exists(candidate))
                {
                    exePath = candidate;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Polls UGS until a joinable dedicated successor lobby appears (optionally <c>IsLatest=1</c>).
        /// </summary>
        static async Task<bool> WaitForSuccessorLobbyAsync(string excludeLobbyId, bool requireLatest, TimeSpan timeout)
        {
            // --- WaitForSuccessorLobbyAsync ---
            DateTime deadline = DateTime.UtcNow.Add(timeout);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    var filters = new List<QueryFilter>
                    {
                        new QueryFilter(QueryFilter.FieldOptions.S1, TitanOrbitLobbyService.LobbyGameNameValue,
                            QueryFilter.OpOptions.EQ),
                        new QueryFilter(QueryFilter.FieldOptions.N1, "1", QueryFilter.OpOptions.EQ),
                    };
                    if (requireLatest)
                    {
                        filters.Add(new QueryFilter(QueryFilter.FieldOptions.N2, "1", QueryFilter.OpOptions.EQ));
                    }

                    QueryResponse response = await LobbyService.Instance.QueryLobbiesAsync(new QueryLobbiesOptions
                    {
                        Count = 10,
                        Filters = filters
                    });

                    if (response?.Results != null)
                    {
                        foreach (Lobby candidate in response.Results)
                        {
                            if (candidate == null || string.IsNullOrWhiteSpace(candidate.Id))
                                continue;
                            if (string.Equals(candidate.Id, excludeLobbyId, StringComparison.Ordinal))
                                continue;
                            if (candidate.Data != null &&
                                candidate.Data.ContainsKey(TitanOrbitLobbyService.LobbyServerListenAddressKey))
                                return true;
                        }
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[TitanOrbitDedicatedServerHost] WaitForSuccessor query failed: " + e.Message);
                }

                await Task.Delay(TimeSpan.FromSeconds(SuccessorPollIntervalSeconds));
            }

            return false;
        }

        /// <summary>
        /// True when this empty host has already done enough <c>empty_match_recreate</c> cycles
        /// and should exit for a fresh binary. Only consulted on the 1-hour idle path.
        /// </summary>
        bool ShouldRecycleProcessInsteadOfInProcessEmptyRecreate()
        {
            // --- ShouldRecycleProcessInsteadOfInProcessEmptyRecreate ---
            // [TITAN-ORBIT] 0 = unlimited in-process (legacy / debug).
            if (_config == null || _config.MaxInProcessEmptyRecreates <= 0)
                return false;
            return _successfulEmptyInProcessRecreates >= _config.MaxInProcessEmptyRecreates;
        }

        /// <summary>
        /// Increments the idle-empty recreate counter (only call for <c>empty_match_recreate</c>).
        /// </summary>
        /// <param name="reason">Why this recreate ran (should be empty_match_recreate).</param>
        void NoteSuccessfulEmptyInProcessRecreate(string reason)
        {
            // --- NoteSuccessfulEmptyInProcessRecreate ---
            // [TITAN-ORBIT] Guard: never let stale/self-heal reasons inflate the recycle counter.
            if (!string.Equals(reason, "empty_match_recreate", StringComparison.Ordinal))
            {
                DedicatedServerFileLog.Append(
                    "self_heal",
                    "Ignoring non-idle recreate for process-recycle counter reason=" + reason);
                return;
            }

            _successfulEmptyInProcessRecreates++;
            int max = _config != null ? _config.MaxInProcessEmptyRecreates : 0;
            DedicatedServerFileLog.Append(
                "self_heal",
                "Idle empty_match_recreate ok count=" + _successfulEmptyInProcessRecreates +
                (max > 0 ? ("/" + max + " then process recycle") : " (unlimited)"));

            // [TITAN-ORBIT] Correlate RSS with recreate count (climb per recreate vs sudden spike).
            DedicatedServerMemoryTelemetry.LogSnapshot(
                "after_idle_recreate",
                _successfulEmptyInProcessRecreates,
                playerCount: 0);
            _lastMemoryLogUnixSeconds = CurrentUnixSeconds();
        }

        /// <summary>
        /// Empty-process recycle with zero Join Game gap: spawn a fresh IsLatest successor first,
        /// wait until its UGS lobby is browseable, then close this lobby and exit.
        /// Exit code 0 on success so systemd <c>Restart=on-failure</c> does not start a duplicate
        /// Unity (the sibling is now the live server). On handoff failure, demote-keep-open and
        /// exit 1 so systemd cold-restarts while the old listing still bridges briefly.
        /// </summary>
        /// <param name="reason">Logged recycle reason (rss / struggling / idle count).</param>
        IEnumerator ExitForProcessRecycleCoroutine(string reason)
        {
            // --- ExitForProcessRecycleCoroutine ---
            DedicatedServerFileLog.Append(
                "watchdog",
                "Empty recycle handoff starting reason=" + reason +
                " emptyRecreates=" + _successfulEmptyInProcessRecreates +
                " — spawn successor BEFORE closing lobby (no Join Game gap)");
            Debug.LogWarning("[TitanOrbitDedicatedServerHost] " + reason +
                             " — spawning successor before process recycle.");

            DedicatedServerMemoryTelemetry.LogSnapshot(
                "before_recycle_handoff",
                _successfulEmptyInProcessRecreates,
                playerCount: 0);

            string closingLobbyId = _activeLobbyId;
            bool handoffComplete = false;

            bool queryOk = false;
            bool otherValid = false;
            yield return QueryOtherValidDedicatedGameCoroutine(
                closingLobbyId,
                (ok, exists) =>
                {
                    queryOk = ok;
                    otherValid = exists;
                });
            if (queryOk && otherValid)
            {
                DedicatedServerFileLog.Append(
                    "watchdog",
                    "Empty recycle skip spawn; another valid game already listed lobby=" + closingLobbyId);
                if (TitanOrbitSessionManager.Instance != null && !string.IsNullOrWhiteSpace(closingLobbyId))
                {
                    Task closeTask = TitanOrbitSessionManager.Instance.CloseLobbyForNewJoinersAsync(
                        closingLobbyId,
                        reason + "_existing_valid_game");
                    while (!closeTask.IsCompleted)
                        yield return null;
                }

                _processExitRequested = true;
                Application.Quit(0);
                yield break;
            }

            // --- Spawn → wait → close (same pattern as age rotation, empty-only) ---
            for (int attempt = 1; attempt <= MaxSpawnAttemptsPerHandoff && !handoffComplete; attempt++)
            {
                if (!TrySpawnNextMatch(nextIsLatest: true))
                {
                    DedicatedServerFileLog.Append(
                        "watchdog",
                        "Recycle SpawnNextMatch failed attempt=" + attempt + "/" + MaxSpawnAttemptsPerHandoff);
                    yield return new WaitForSeconds(SpawnRetryDelaySeconds);
                    continue;
                }

                Task<bool> waitTask = WaitForSuccessorLobbyAsync(
                    closingLobbyId,
                    requireLatest: true,
                    TimeSpan.FromSeconds(SuccessorWaitSecondsPerSpawnAttempt));
                while (!waitTask.IsCompleted)
                    yield return null;

                if (waitTask.IsFaulted || !waitTask.Result)
                {
                    DedicatedServerFileLog.Append(
                        "watchdog",
                        "Recycle successor wait failed attempt=" + attempt + "/" + MaxSpawnAttemptsPerHandoff);
                    yield return new WaitForSeconds(SpawnRetryDelaySeconds);
                    continue;
                }

                // Successor is browseable — safe to close ours (Join Game still has the new lobby).
                if (TitanOrbitSessionManager.Instance != null && !string.IsNullOrWhiteSpace(closingLobbyId))
                {
                    Task closeTask = TitanOrbitSessionManager.Instance.CloseLobbyForNewJoinersAsync(
                        closingLobbyId,
                        reason + "_handoff_complete");
                    while (!closeTask.IsCompleted)
                        yield return null;
                }

                handoffComplete = true;
                DedicatedServerFileLog.Append(
                    "watchdog",
                    "Recycle handoff complete reason=" + reason +
                    " closedOld=" + closingLobbyId +
                    " — exiting 0 (sibling is live; systemd must be Restart=on-failure)");
            }

            _processExitRequested = true;

            if (handoffComplete)
            {
                // [TITAN-ORBIT] Exit 0 → with Restart=on-failure systemd does NOT start a second Unity.
                Application.Quit(0);
                yield break;
            }

            // --- Fallback: bridge with demoted open lobby, then cold restart (exit 1) ---
            DedicatedServerFileLog.Append(
                "watchdog",
                "Recycle handoff FAILED reason=" + reason +
                " — demote_keep_open then exit 1 for systemd cold restart");
            if (TitanOrbitSessionManager.Instance != null && !string.IsNullOrWhiteSpace(closingLobbyId))
            {
                Task demoteTask = TitanOrbitSessionManager.Instance.DemoteFromLatestKeepOpenAsync(
                    closingLobbyId,
                    reason + "_handoff_fallback_overlap");
                while (!demoteTask.IsCompleted)
                    yield return null;
            }

            Application.Quit(1);
        }

        /// <summary>
        /// Starts a background thread that hard-exits if Unity's main thread stops ticking.
        /// Coroutines cannot detect a deadlocked main thread; this can.
        /// </summary>
        void EnsureHangWatchdogStarted()
        {
            // --- EnsureHangWatchdogStarted ---
            if (_config == null || _config.MainThreadHangQuitSeconds <= 0)
                return;
            if (_hangWatchdogThread != null && _hangWatchdogThread.IsAlive)
                return;

            int hangSeconds = _config.MainThreadHangQuitSeconds;
            int bootGrace = HangWatchdogBootGraceSeconds;
            int pollSeconds = HangWatchdogPollSeconds;

            _hangWatchdogThread = new Thread(() => HangWatchdogThreadMain(hangSeconds, bootGrace, pollSeconds))
            {
                IsBackground = true,
                Name = "TitanOrbitMainThreadHangWatchdog"
            };
            _hangWatchdogThread.Start();
            DedicatedServerFileLog.Append(
                "watchdog",
                "Main-thread hang watchdog started hangQuitSeconds=" + hangSeconds +
                " bootGraceSeconds=" + bootGrace);
        }

        /// <summary>
        /// Background loop: if main-thread Update stamps go stale, <see cref="Environment.Exit"/>.
        /// </summary>
        void HangWatchdogThreadMain(int hangSeconds, int bootGraceSeconds, int pollSeconds)
        {
            // --- HangWatchdogThreadMain ---
            try
            {
                Thread.Sleep(Math.Max(1000, bootGraceSeconds * 1000));
                while (!_processExitRequested)
                {
                    Thread.Sleep(Math.Max(1000, pollSeconds * 1000));
                    if (_processExitRequested)
                        break;

                    // [TITAN-ORBIT] Recreate / UGS awaits — do not treat as hang.
                    if (Volatile.Read(ref _hangWatchdogPausedFlag) != 0)
                        continue;

                    int started = _hostingStartedUnixSeconds;
                    int last = Volatile.Read(ref _mainThreadHeartbeatUnixSeconds);
                    int now = CurrentUnixSeconds();
                    if (started <= 0 || last <= 0)
                        continue;
                    if (now - started < bootGraceSeconds)
                        continue;

                    int age = now - last;
                    if (age < hangSeconds)
                        continue;

                    // [TITAN-ORBIT] Main thread wedged — Application.Quit may never run. Hard exit.
                    try
                    {
                        DedicatedServerFileLog.Append(
                            "watchdog",
                            "Main-thread hang detected ageSeconds=" + age +
                            " limit=" + hangSeconds + "; Environment.Exit(1)");
                    }
                    catch
                    {
                        // [STANDARD] Best-effort log — exit even if file IO fails.
                    }

                    _processExitRequested = true;
                    Environment.Exit(1);
                }
            }
            catch (ThreadAbortException)
            {
                // [STANDARD] Process teardown.
            }
            catch (Exception e)
            {
                try
                {
                    DedicatedServerFileLog.Append("watchdog", "Hang watchdog thread error: " + e.Message);
                }
                catch
                {
                    // ignore
                }
            }
        }

        /// <summary>Stamps unix seconds for the hang watchdog (main thread only).</summary>
        void StampMainThreadHeartbeat()
        {
            Volatile.Write(ref _mainThreadHeartbeatUnixSeconds, CurrentUnixSeconds());
        }

        /// <summary>UTC unix seconds as int (watchdog-friendly, no DateTime on hot path).</summary>
        static int CurrentUnixSeconds()
        {
            return (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        static async Task CloseLobbyAndExitAsync(string lobbyId, string reason)
        {
            // --- CloseLobbyAndExitAsync ---
            if (s_Instance != null)
                s_Instance._processExitRequested = true;

            if (TitanOrbitSessionManager.Instance != null)
                await TitanOrbitSessionManager.Instance.CloseLobbyForNewJoinersAsync(lobbyId, reason);
            DedicatedServerFileLog.Append("watchdog", reason + "; exiting process.");
            Application.Quit(1);
        }

        void OnApplicationQuit()
        {
            _processExitRequested = true;
            if (!string.IsNullOrWhiteSpace(_activeLobbyId) && TitanOrbitSessionManager.Instance != null)
                _ = TitanOrbitSessionManager.Instance.CloseLobbyForNewJoinersAsync(_activeLobbyId, "process_exit");
        }
    }
}
