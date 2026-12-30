using System.Globalization;
using TitanOrbit.Core;
using TitanOrbit.Diagnostics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-side handler for reconnect / rejoin ship RPCs. When a player reconnects mid-match,
    /// they can resume their existing ship (<see cref="ResumeExistingShipCommand"/>) or abandon
    /// it and pick a fresh team (<see cref="AbandonShipForRejoinCommand"/>). Updates CommandTarget
    /// so NetCode routes input to the correct ghost. On resume, the ship is teleported to a
    /// random point inside the team's home planet rings (same helper as new spawn / death
    /// respawn, outside the moon dock disc) with cleared velocity so reconnect never continues
    /// from the disconnect location. Gem cargo and surrounding troops are cleared. Gear stays.
    /// Eliminated ships cannot resume. Runs after TeamManagementSystem.
    /// <para>
    /// An automatic reconnect (<see cref="ReconnectShipCommand"/>) is the exception to the trip
    /// home. That hull never left the world, so the player gets it back in place.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(TeamManagementSystem))]
    public partial struct RejoinShipManagementSystem : ISystem
    {
        public void OnCreate(ref SystemState state)
        {
            // [ECS/DOTS] Team counts must exist before abandon can decrement roster slots.
            state.RequireForUpdate<TeamStateSingleton>();
        }

        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            // [ECS/DOTS] ECB — RPC entities are destroyed; CommandTarget updates are deferred safely.
            var ecb = new EntityCommandBuffer(Allocator.Temp);

            // Resume/abandon call PlayerShipSpawn, which Instantiates and AddComponent.
            // Those structural changes throw while this query enumerator is still open, so
            // copy the connections out and handle them after both foreach loops end.
            // Lists are created only when an RPC arrives — this system ticks every frame.
            NativeList<Entity> resumes = default;
            NativeList<Entity> abandons = default;
            NativeList<Entity> reconnects = default;
            NativeList<ReconnectShipCommand> reports = default;

            // --- Resume existing ship RPC ---
            // [NETCODE] ReceiveRpcCommandRequest — incoming RPC entity; destroy after handling.
            foreach (var (req, entity) in SystemAPI.Query<RefRO<ReceiveRpcCommandRequest>>()
                         .WithAll<ResumeExistingShipCommand>().WithEntityAccess())
            {
                if (!resumes.IsCreated)
                    resumes = new NativeList<Entity>(2, Allocator.Temp);
                resumes.Add(req.ValueRO.SourceConnection);
                ecb.DestroyEntity(entity);
            }

            // --- Abandon ship and re-pick team RPC ---
            foreach (var (req, entity) in SystemAPI.Query<RefRO<ReceiveRpcCommandRequest>>()
                         .WithAll<AbandonShipForRejoinCommand>().WithEntityAccess())
            {
                if (!abandons.IsCreated)
                    abandons = new NativeList<Entity>(2, Allocator.Temp);
                abandons.Add(req.ValueRO.SourceConnection);
                ecb.DestroyEntity(entity);
            }

            // --- Automatic reconnect RPC ---
            foreach (var (cmd, req, entity) in SystemAPI
                         .Query<RefRO<ReconnectShipCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                if (!reconnects.IsCreated)
                {
                    reconnects = new NativeList<Entity>(2, Allocator.Temp);
                    reports = new NativeList<ReconnectShipCommand>(2, Allocator.Temp);
                }

                reconnects.Add(req.ValueRO.SourceConnection);
                reports.Add(cmd.ValueRO);
                ecb.DestroyEntity(entity);
            }

            if (reconnects.IsCreated)
            {
                for (int i = 0; i < reconnects.Length; i++)
                    HandleReconnect(ref state, em, ecb, reconnects[i], reports[i]);
                reconnects.Dispose();
                reports.Dispose();
            }

            if (resumes.IsCreated)
            {
                for (int i = 0; i < resumes.Length; i++)
                    HandleResume(ref state, em, ecb, resumes[i]);
                resumes.Dispose();
            }

            if (abandons.IsCreated)
            {
                for (int i = 0; i < abandons.Length; i++)
                    HandleAbandon(ref state, em, ecb, abandons[i]);
                abandons.Dispose();
            }

            ecb.Playback(em);
            ecb.Dispose();
        }

        /// <summary>
        /// Puts a player who dropped a moment ago back in their hull, in place and with cargo.
        /// Stays quiet while there is nothing to answer yet: the client asks again every second.
        /// </summary>
        void HandleReconnect(
            ref SystemState state,
            EntityManager em,
            EntityCommandBuffer ecb,
            Entity connection,
            in ReconnectShipCommand report)
        {
            // The player id travels in its own RPC. Until it lands we do not know who this is.
            if (!TryGetNetworkId(em, connection, out int networkId) ||
                !MatchPlayerShipStore.TryGetPlayerId(networkId, out _))
                return;

            // A resend after we already answered, or the same id came straight back.
            if (TryFindShipForNetworkId(ref state, networkId, out Entity own, out ShipState ownState))
            {
                float3 ownPos = em.HasComponent<LocalTransform>(own)
                    ? em.GetComponentData<LocalTransform>(own).Position
                    : float3.zero;
                var target = new CommandTarget { targetEntity = own };
                if (em.HasComponent<CommandTarget>(connection))
                    ecb.SetComponent(connection, target);
                else
                    ecb.AddComponent(connection, target);
                SendResult(ecb, connection, networkId, success: true, choice: 1, team: ownState.Team, default, ownPos, true);
                return;
            }

            if (PlayerShipHold.TryFindForPlayer(em, networkId, out Entity held, out int heldId))
            {
                int hz = 0;
                if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                    hz = tickRate.SimulationTickRate;
                double orbitElapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                    ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                    : SystemAPI.Time.ElapsedTime;
                if (PlayerShipHold.TryHandOver(
                        em, connection, networkId, held, heldId, orbitElapsed,
                        out _, out ShipState shipState, out float3 position))
                {
                    LogReconnect(networkId, "back in place", report);
                    SendResult(ecb, connection, networkId, success: true, choice: 1, team: shipState.Team, default, position, true);
                    return;
                }
            }

            // The old connection has not gone quiet for long enough yet. The next ask finds it held.
            if (OtherConnectionStillFlying(ref state, networkId))
                return;

            LogReconnect(networkId, "too late to hold, resuming at home", report);
            HandleResume(ref state, em, ecb, connection);
        }

        /// <summary>
        /// Re-links the connection's CommandTarget to their saved ship, teleports that ship to the
        /// team home planet, clears motion, and confirms team assignment.
        /// </summary>
        void HandleResume(ref SystemState state, EntityManager em, EntityCommandBuffer ecb, Entity connection)
        {
            // --- Resolve sender and saved ship ---
            if (!TryGetNetworkId(em, connection, out int networkId))
            {
                SendResult(ecb, connection, networkId, success: false, choice: 1, team: TeamId.None, "Missing network id.", default, false);
                return;
            }

            if (!TryFindShipForNetworkId(ref state, networkId, out Entity ship, out ShipState shipState))
            {
                // A hull still waiting for this player is saved first. Continue sends it home empty.
                PlayerShipHold.ReleaseForPlayer(em, networkId);
                if (!TrySpawnSavedShip(ref state, em, connection, networkId, out ship, out shipState, out string fail))
                {
                    SendResult(ecb, connection, networkId, success: false, choice: 1, team: TeamId.None, fail, default, false);
                    return;
                }
            }
            else
                MatchPlayerShipStore.RemoveForNetworkId(networkId);

            if (shipState.Team == TeamId.None || shipState.AwaitingTeamSelection)
            {
                SendResult(ecb, connection, networkId, success: false, choice: 1, team: TeamId.None, "Saved ship is not active.", default, false);
                return;
            }

            // Eliminated players have no friendly worlds — resume would dump them into a dead match.
            if (shipState.IsEliminated)
            {
                SendResult(ecb, connection, networkId, success: false, choice: 1, team: shipState.Team, "No worlds remaining.", default, false);
                return;
            }

            // --- Teleport inside home planet rings (never resume at last disconnect position) ---
            // [TITAN-ORBIT] Same interior spawn as TeamManagementSystem / death respawn,
            // excluding the gem-moon dock disc so reconnect does not open the Orbit Menu.
            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double orbitElapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                : SystemAPI.Time.ElapsedTime;
            float3 homePos = ShipHomeSpawnLogic.FindHomeSpawnPosition(em, shipState.Team, orbitElapsed);
            if (em.HasComponent<LocalTransform>(ship))
            {
                var transform = em.GetComponentData<LocalTransform>(ship);
                transform.Position = homePos;
                transform.Rotation = quaternion.identity;
                ecb.SetComponent(ship, transform);
            }

            // [PHYSICS] Zero hull velocity so prediction does not coast from stale motion.
            if (em.HasComponent<PhysicsVelocity>(ship))
                ecb.SetComponent(ship, PhysicsVelocity.Zero);

            // [TITAN-ORBIT] Clear gameplay kinematics + leave any orbit ring from before disconnect.
            if (em.HasComponent<ShipKinematics>(ship))
            {
                var kinematics = em.GetComponentData<ShipKinematics>(ship);
                kinematics.Velocity = float3.zero;
                kinematics.HitPush = float3.zero;
                ecb.SetComponent(ship, kinematics);
            }

            if (em.HasComponent<ShipOrbitState>(ship))
            {
                var orbit = em.GetComponentData<ShipOrbitState>(ship);
                orbit.OrbitPlanetId = 0;
                orbit.InOrbitRing = false;
                orbit.UsingOrbitMotor = false;
                orbit.OrbitLocked = false;
                orbit.IsTransferringPeople = false;
                ecb.SetComponent(ship, orbit);
            }

            // Live hulls still carry the pre-disconnect hold and escort orbs. The snapshot
            // path already writes zeros; this covers a hull that was still in the world.
            ClearDisconnectCargo(em, ship);

            // [NETCODE] CommandTarget tells NetCode which ghost receives this connection's input.
            var commandTarget = new CommandTarget { targetEntity = ship };
            if (em.HasComponent<CommandTarget>(connection))
                ecb.SetComponent(connection, commandTarget);
            else
                ecb.AddComponent(connection, commandTarget);

            SendResult(ecb, connection, networkId, success: true, choice: 1, team: shipState.Team, default, homePos, true);
            LogResume(networkId, shipState.Team, homePos);
        }

        /// <summary>
        /// Spawns a home-ring hull from the match snapshot and writes gear and upgrades onto it.
        /// </summary>
        bool TrySpawnSavedShip(
            ref SystemState state,
            EntityManager em,
            Entity connection,
            int networkId,
            out Entity ship,
            out ShipState shipState,
            out string fail)
        {
            ship = Entity.Null;
            shipState = default;
            fail = "No saved ship found.";
            if (OtherConnectionStillFlying(ref state, networkId))
            {
                fail = "Your other connection is still in this match.";
                return false;
            }

            if (!MatchPlayerShipStore.TryTake(networkId, out MatchPlayerShipSnapshot snapshot, out string playerId))
                return false;

            if (snapshot.Ship.Team == TeamId.None || snapshot.Ship.AwaitingTeamSelection || snapshot.Ship.IsEliminated)
            {
                MatchPlayerShipStore.ReturnSnapshot(playerId, snapshot);
                fail = snapshot.Ship.IsEliminated ? "No worlds remaining." : "Saved ship is not active.";
                return false;
            }

            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double orbitElapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                : SystemAPI.Time.ElapsedTime;

            if (!PlayerShipSpawn.TrySpawn(
                    em, connection, networkId, snapshot.Ship.Team, orbitElapsed, out ship, out _))
            {
                MatchPlayerShipStore.ReturnSnapshot(playerId, snapshot);
                fail = "Could not spawn your saved ship.";
                return false;
            }

            MatchPlayerShipStore.ApplyToSpawnedShip(em, ship, snapshot, networkId);
            MatchPlayerShipStore.IncrementTeamCount(em, snapshot.Ship.Team);
            shipState = em.GetComponentData<ShipState>(ship);
            return true;
        }

        /// <summary>
        /// True when this player id still has a live hull on a different connection.
        /// </summary>
        bool OtherConnectionStillFlying(ref SystemState state, int networkId)
        {
            var liveOwners = new NativeHashSet<int>(8, Allocator.Temp);
            foreach (var owner in SystemAPI.Query<RefRO<GhostOwner>>().WithAll<ShipTag>())
            {
                int id = owner.ValueRO.NetworkId;
                if (id > 0)
                    liveOwners.Add(id);
            }

            bool flying = MatchPlayerShipStore.OtherConnectionFlying(networkId, liveOwners);
            liveOwners.Dispose();
            return flying;
        }

        /// <summary>
        /// Destroys the saved ship, decrements team count, and clears CommandTarget for fresh team pick.
        /// </summary>
        void HandleAbandon(ref SystemState state, EntityManager em, EntityCommandBuffer ecb, Entity connection)
        {
            // --- Resolve sender; no ship is still a successful abandon (fresh team pick) ---
            if (!TryGetNetworkId(em, connection, out int networkId))
            {
                SendResult(ecb, connection, networkId, success: false, choice: 2, team: TeamId.None, "Missing network id.", default, false);
                return;
            }

            // Releasing a waiting hull saves it, so forget the save after that.
            PlayerShipHold.ReleaseForPlayer(em, networkId);
            MatchPlayerShipStore.RemoveForNetworkId(networkId);

            if (!TryFindShipForNetworkId(ref state, networkId, out Entity ship, out ShipState shipState))
            {
                ClearCommandTarget(em, ecb, connection);
                SendResult(ecb, connection, networkId, success: true, choice: 2, team: TeamId.None, default, default, false);
                return;
            }

            if (shipState.Team != TeamId.None)
            {
                var teamState = SystemAPI.GetSingletonRW<TeamStateSingleton>();
                DecrementTeamCount(ref teamState.ValueRW, shipState.Team);
            }

            // [TITAN-ORBIT] Abandoned MEGA returns to the planet store immediately.
            MegaShipPlanetLogic.FreeSlotsOccupiedBy(em, networkId);

            ecb.DestroyEntity(ship);
            ClearCommandTarget(em, ecb, connection);
            SendResult(ecb, connection, networkId, success: true, choice: 2, team: TeamId.None, default, default, false);
            LogAbandon(networkId, shipState.Team);
        }

        /// <summary>
        /// Gem hold and surrounding troops do not survive a resume. Gear, hull, and energy stay.
        /// Closing the client just before death must not put that cargo back on the ship.
        /// </summary>
        static void ClearDisconnectCargo(EntityManager em, Entity ship)
        {
            if (!em.Exists(ship))
                return;

            if (em.HasComponent<ShipState>(ship))
            {
                var shipState = em.GetComponentData<ShipState>(ship);
                shipState.CurrentGems = 0f;
                shipState.CurrentPeople = 0;
                em.SetComponentData(ship, shipState);
            }

            if (em.HasComponent<ShipPeopleTransferState>(ship))
            {
                var transfer = em.GetComponentData<ShipPeopleTransferState>(ship);
                transfer.PeopleInTransit = 0f;
                transfer.LoadAccumulator = 0f;
                transfer.TransferDirection = PeopleTransferDirection.None;
                em.SetComponentData(ship, transfer);
            }

            PeopleTransportEscortLogic.ClearAll(em, ship);
        }

        /// <summary>Reads <see cref="NetworkId"/> from the NetCode connection entity that sent the RPC.</summary>
        static bool TryGetNetworkId(EntityManager em, Entity connection, out int networkId)
        {
            networkId = 0;
            if (connection == Entity.Null || !em.Exists(connection) || !em.HasComponent<NetworkId>(connection))
                return false;
            networkId = em.GetComponentData<NetworkId>(connection).Value;
            return networkId > 0;
        }

        /// <summary>Finds the ship ghost owned by this network id (GhostOwner.NetworkId).</summary>
        bool TryFindShipForNetworkId(ref SystemState state, int networkId, out Entity ship, out ShipState shipState)
        {
            ship = Entity.Null;
            shipState = default;
            foreach (var (owner, stateComp, entity) in SystemAPI.Query<RefRO<GhostOwner>, RefRO<ShipState>>()
                         .WithAll<ShipTag>().WithEntityAccess())
            {
                if (owner.ValueRO.NetworkId != networkId)
                    continue;
                ship = entity;
                shipState = stateComp.ValueRO;
                return true;
            }

            return false;
        }

        /// <summary>Clears <see cref="CommandTarget"/> so team-pick UI can assign a new ship ghost later.</summary>
        static void ClearCommandTarget(EntityManager em, EntityCommandBuffer ecb, Entity connection)
        {
            if (connection == Entity.Null || !em.Exists(connection) || !em.HasComponent<CommandTarget>(connection))
                return;
            ecb.SetComponent(connection, new CommandTarget { targetEntity = Entity.Null });
        }

        /// <summary>Decrements one roster slot when a player abandons their ship mid-match.</summary>
        static void DecrementTeamCount(ref TeamStateSingleton team, TeamId teamId)
        {
            // [TITAN-ORBIT] Clamp at zero — avoids negative counts if state was already adjusted.
            switch (teamId)
            {
                case TeamId.TeamA: team.TeamACount = Unity.Mathematics.math.max(0, team.TeamACount - 1); break;
                case TeamId.TeamB: team.TeamBCount = Unity.Mathematics.math.max(0, team.TeamBCount - 1); break;
                case TeamId.TeamC: team.TeamCCount = Unity.Mathematics.math.max(0, team.TeamCCount - 1); break;
                case TeamId.TeamD: team.TeamDCount = Unity.Mathematics.math.max(0, team.TeamDCount - 1); break;
                case TeamId.TeamE: team.TeamECount = Unity.Mathematics.math.max(0, team.TeamECount - 1); break;
            }
        }

        /// <summary>Sends RejoinShipResultRpc back to the requesting client connection.</summary>
        static void SendResult(
            EntityCommandBuffer ecb,
            Entity connection,
            int networkId,
            bool success,
            byte choice,
            TeamId team,
            FixedString128Bytes message,
            float3 homePos,
            bool hasHome)
        {
            if (TryApplyLocalHostRejoinResult(networkId, success, choice, team, message, homePos, hasHome))
                return;

            var resultEntity = ecb.CreateEntity();
            ecb.AddComponent(resultEntity, new RejoinShipResultRpc
            {
                Success = (byte)(success ? 1 : 0),
                Choice = choice,
                AssignedTeam = (byte)team,
                Message = message,
            });
            ecb.AddComponent(resultEntity, new SendRpcCommandRequest { TargetConnection = connection });
        }

        /// <summary>
        /// Local Host applies the rejoin result on the client flow state directly. SendRpc
        /// can drop under join load, which left Continue stuck on "Resuming your ship...".
        /// Remote clients still get the RPC.
        /// </summary>
        static bool TryApplyLocalHostRejoinResult(
            int networkId,
            bool success,
            byte choice,
            TeamId team,
            FixedString128Bytes message,
            float3 homePos,
            bool hasHome)
        {
            var client = ClientServerBootstrap.ClientWorld;
            var server = ClientServerBootstrap.ServerWorld;
            if (client == null || !client.IsCreated || server == null || !server.IsCreated)
                return false;

            var clientEm = client.EntityManager;
            using var ids = clientEm.CreateEntityQuery(
                    ComponentType.ReadOnly<NetworkStreamConnection>(),
                    ComponentType.ReadOnly<NetworkStreamInGame>(),
                    ComponentType.ReadOnly<NetworkId>())
                .ToComponentDataArray<NetworkId>(Allocator.Temp);
            if (ids.Length == 0 || ids[0].Value != networkId)
                return false;

            SessionShipOfferCache.Clear();
            if (choice == 1)
                ClientReconnectFlow.NotifyShipResult(success);
            if (!success)
            {
                if (choice == 1)
                    ClientTeamFlowState.ResetRejoinChoiceToPending();
                UnityEngine.Debug.LogWarning("[RejoinShipManagement] Local Host rejoin failed: " + message);
                return true;
            }

            if (choice == 1)
            {
                LocalShipEntitySeed.PrepareForTeamChoiceShip();
                ClientTeamFlowState.LatchTeamChoiceSuccess(team, homePos, hasHome);
                ClientTeamFlowState.ChooseUseExistingShip();
                ClientJoinSettleCache.ArmPostTeamChoiceHold();
                ClientTeamFlowState.RequestDeferredConfirmTeamChoice();
                return true;
            }

            if (choice == 2)
                ClientTeamFlowState.ChooseStartFreshShip();
            return true;
        }

        /// <summary>Server file log line that says why a player dropped, from their side.</summary>
        [Unity.Burst.BurstDiscard]
        static void LogReconnect(int networkId, string outcome, in ReconnectShipCommand report)
        {
            DedicatedServerFileLog.Append(
                "drop",
                "Player reconnected networkId=" + networkId +
                " result=" + outcome +
                " cause=" + (ClientReconnectFlow.DropCause)report.Cause +
                " silentSeconds=" + report.SilentSeconds.ToString("0.0", CultureInfo.InvariantCulture) +
                " hiddenSeconds=" + report.HiddenSeconds.ToString("0.0", CultureInfo.InvariantCulture) +
                " outageSeconds=" + report.OutageSeconds.ToString("0.0", CultureInfo.InvariantCulture) +
                " attempts=" + report.Attempts);
        }

        [Unity.Burst.BurstDiscard]
        static void LogResume(int networkId, TeamId team, float3 homePos)
        {
            UnityEngine.Debug.Log(
                $"[RejoinShipManagement] Resumed ship for networkId={networkId} team={team} at home {homePos}.");
        }

        [Unity.Burst.BurstDiscard]
        static void LogAbandon(int networkId, TeamId team)
        {
            UnityEngine.Debug.Log($"[RejoinShipManagement] Abandoned ship for networkId={networkId} team={team}.");
        }
    }
}
