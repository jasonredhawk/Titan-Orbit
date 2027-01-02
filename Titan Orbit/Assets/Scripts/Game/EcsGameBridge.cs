using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Generation;
using TitanOrbit.NetCode;
using TitanOrbit.Shared;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// MonoBehaviour-safe read API for UI, camera, and bridges. Resolves the correct
    /// NetCode world (client vs host server) and exposes match/map/planet state.
    /// <para>
    /// Map-load static latches are cleared on play-mode / assembly reload and whenever
    /// NetworkStreamInGame drops — otherwise a second Play (especially with Domain Reload
    /// disabled) can skip the loading screen and jump to Join Team with no map GOs.
    /// </para>
    /// </summary>
    public static class EcsGameBridge
    {
        /// <summary>NetCode client simulation world — prediction and local input run here.</summary>
        public static World ClientWorld => ClientServerBootstrap.ClientWorld;

        /// <summary>NetCode server simulation world — authoritative on dedicated server and local host.</summary>
        public static World ServerWorld => ClientServerBootstrap.ServerWorld;

        /// <summary>
        /// [UNITY] Clears map-load statics when entering Play Mode without Domain Reload
        /// (Enter Play Mode Options). Without this, <c>s_MapLoadingLatchedComplete</c> from the
        /// previous Play stays true and Join Team appears before the new map builds.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStaticsForPlayMode()
        {
            ResetRemoteMapLoadTracking();
            s_WasNetworkInGame = false;
            s_NotInGameFrames = 0;
            s_SeenLeaveGeneration = 0;
            ClientJoinSettleCache.Clear();
            GemClientEntityRegistry.Clear();
            ClientLocalGemSpawn.Clear();
            PlanetClientEntityRegistry.Clear();
            AsteroidClientEntityRegistry.Clear();
            ClientLocalAsteroidCombatSync.ClearPendingQueues();
            PlanetaryDefenseClientHealthSync.Clear();
            PlanetConnectionGraphCache.Clear();
            MatchAlertFeed.Clear();
            TeamObjectiveFeed.Clear();
            TruceFeed.Clear();
            ShipCommsHistory.ForgetPlaces();
            PlanetConnectionPresentationTriangles.Clear();
            s_PlanetStateByIdCache.Clear();
            s_PlanetPoseByIdCache.Clear();
            s_PlanetStateCacheFrame = -1;
            InvalidateLocalPlayerShipFrameCache();
            s_NewestShipFrame = -1;
            s_NewestShipWorld = null;
            s_NewestShipById.Clear();
            s_PeopleLoadSnapById.Clear();
            PlayerNameRosterCache.Clear();
            CommsMuteList.Clear();
            PlayerNameRpcClient.ResetSession();
            SessionPlayerIdRpcClient.ResetSession();
            SessionShipOfferCache.Clear();
            ShipAccentColorsRpcClient.ResetSession();
        }

        // --- Per-frame local ship cache (avoids N× CreateEntityQuery in HUD / dock / deposit) ---

        /// <summary>Frame stamp for <see cref="s_LocalPlayerShipEntity"/>.</summary>
        static int s_LocalPlayerShipCacheFrame = -1;

        /// <summary>Cached local ship entity for this frame (ClientWorld / prediction world).</summary>
        static Entity s_LocalPlayerShipEntity;

        /// <summary>World used when <see cref="s_LocalPlayerShipEntity"/> was resolved.</summary>
        static World s_LocalPlayerShipCacheWorld;

        /// <summary>Clears the per-frame local-ship entity cache (Play Mode / leave in-game).</summary>
        static void InvalidateLocalPlayerShipFrameCache()
        {
            s_LocalPlayerShipCacheFrame = -1;
            s_LocalPlayerShipEntity = Entity.Null;
            s_LocalPlayerShipCacheWorld = null;
        }

        /// <summary>
        /// Resolves the local player ship entity once per frame via <see cref="LocalPlayerShipTag"/>.
        /// Callers then <c>GetComponentData</c> — avoids CreateEntityQuery per HUD/dock/deposit read
        /// (MoonOrbitStationController + presenter were allocating several queries every Update).
        /// </summary>
        static bool TryGetCachedLocalPlayerShipEntity(out EntityManager em, out Entity shipEntity)
        {
            em = default;
            shipEntity = Entity.Null;

            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            em = world.EntityManager;

            // --- Instantiates / post–TeamChoice hold: no ship archetype gather ---
            // [TITAN-ORBIT] CalculateEntityCount / GetSingletonEntity still walk ship chunks.
            // Player.log 2026-07-30: Confirm flush unlocked suppress → HUD/cache paths hit this
            // while GhostSpawn Instantiates → Crash!!!. Prefer Instantiates-hook seed only.
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
            {
                if (LocalShipEntitySeed.TryGetSeededShip(em, out var seeded) &&
                    seeded != Entity.Null &&
                    em.Exists(seeded) &&
                    em.HasComponent<ShipTag>(seeded) &&
                    em.HasComponent<LocalPlayerShipTag>(seeded))
                {
                    shipEntity = seeded;
                    s_LocalPlayerShipCacheFrame = Time.frameCount;
                    s_LocalPlayerShipCacheWorld = world;
                    s_LocalPlayerShipEntity = seeded;
                    return true;
                }

                return false;
            }

            if (s_LocalPlayerShipCacheFrame == Time.frameCount &&
                s_LocalPlayerShipCacheWorld == world &&
                s_LocalPlayerShipEntity != Entity.Null &&
                em.Exists(s_LocalPlayerShipEntity) &&
                em.HasComponent<LocalPlayerShipTag>(s_LocalPlayerShipEntity) &&
                LocalShipEntitySeed.EntityMatchesLocalOwner(em, s_LocalPlayerShipEntity))
            {
                shipEntity = s_LocalPlayerShipEntity;
                return true;
            }

            s_LocalPlayerShipCacheFrame = Time.frameCount;
            s_LocalPlayerShipCacheWorld = world;
            s_LocalPlayerShipEntity = Entity.Null;

            using (var tagged = em.CreateEntityQuery(typeof(LocalPlayerShipTag), typeof(ShipTag)))
            {
                if (tagged.CalculateEntityCount() != 1)
                    return false;
                s_LocalPlayerShipEntity = tagged.GetSingletonEntity();
            }

            shipEntity = s_LocalPlayerShipEntity;
            return shipEntity != Entity.Null;
        }

        // --- World selection ---

        /// <summary>
        /// ECS world used for rendering, camera follow, and GameObject proxy sync.
        /// Host and dedicated clients both read ClientWorld so proxies use NetCode presentation
        /// (owner prediction + remote interpolation), not raw ServerWorld simulation ticks.
        /// </summary>
        public static World GetVisualizationWorld()
        {
            // --- Preferred: client presentation world once NetCode is in-game ---
            // [NETCODE] ClientWorld owns ghost presentation — interpolation for remotes, prediction for local owner.
            if (ClientWorld != null && ClientWorld.IsCreated &&
                TitanOrbitSessionManager.IsClientGameplayReady(ClientWorld))
                return ClientWorld;

            // --- Headless dedicated: no GameObject presentation ---
            // [TITAN-ORBIT] Headless dedicated — never drive GameObject proxies from ServerWorld.
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return null;

            // --- Dual-world Local Host before client is in-game ---
            // [TITAN-ORBIT] basics15 (H27/H28): while ClientWorld existed but was not gameplay-ready,
            // the old ServerWorld fallback spawned ~454 asteroid proxies, then ClientWorld rebuild
            // tore them down (102ms + 78ms DrawAsteroids spikes). Wait for ClientWorld instead.
            // IsLocalHost() cannot be used here — it itself requires gameplay-ready.
            bool dualWorldPresent =
                !TitanOrbitSessionManager.IsDedicatedOnlineClient &&
                ClientWorld != null && ClientWorld.IsCreated &&
                ServerWorld != null && ServerWorld.IsCreated;
            if (dualWorldPresent)
                return null;

            // --- Client-only join / single-world edge cases ---
            // [NETCODE] No dual-world wait: allow ServerWorld only when there is no ClientWorld
            // (legacy host tools). Prefer ClientWorld when it exists even before in-game.
            if (ClientWorld != null && ClientWorld.IsCreated)
                return ClientWorld;

            if (ServerWorld != null && ServerWorld.IsCreated)
                return ServerWorld;

            return null;
        }

        /// <summary>
        /// World that owns the local player's ship ghost tags and predicted pose.
        /// ClientWorld for host + dedicated clients; visualization world otherwise.
        /// </summary>
        public static World GetLocalPlayerShipWorld()
        {
            if (ClientWorld != null && ClientWorld.IsCreated &&
                (IsLocalHost() || TitanOrbitSessionManager.IsDedicatedOnlineClient))
                return ClientWorld;

            return GetVisualizationWorld();
        }

        // --- Local ship queries ---

        /// <summary>
        /// World position of the local ship for UI/aim — moon-dock cinematic, then client-world ECS pose.
        /// </summary>
        public static bool TryGetLocalShipPosition(out Vector3 position)
        {
            if (ShipMoonDockVisualApplier.TryGetLocalFollowPosition(out position))
                return true;

            // [TITAN-ORBIT] Prefer presentation pose when ship ECS queries are gated (GhostSpawnBacklog).
            // Otherwise HasLocalPlayerShip / HUD flicker during gem Instantiates after asteroid destroy.
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries && ShipDisplayPose.HasLocalPose)
            {
                position = ShipDisplayPose.LocalPosition;
                return true;
            }

            if (TryGetLocalShipTransform(out var lt))
            {
                position = lt.Position;
                return true;
            }

            if (ShipDisplayPose.HasLocalPose)
            {
                position = ShipDisplayPose.LocalPosition;
                return true;
            }

            position = default;
            return false;
        }

        /// <summary>
        /// Visual proxy pose when available (onBeforeRender sync); otherwise same ECS pose as <see cref="TryGetLocalShipPosition"/>.
        /// </summary>
        public static bool TryGetLocalShipPresentationPosition(out Vector3 position)
        {
            if (ShipDisplayPose.HasLocalPose)
            {
                position = ShipDisplayPose.LocalPosition;
                return true;
            }

            return TryGetLocalShipPosition(out position);
        }

        /// <summary>Local ship <see cref="LocalTransform"/> from <see cref="GetLocalPlayerShipWorld"/>.</summary>
        public static bool TryGetLocalShipTransform(out LocalTransform transform) =>
            TryGetLocalShipTransformFromWorld(GetLocalPlayerShipWorld(), out transform);

        /// <summary>
        /// Live ship <see cref="LocalTransform"/> looked up by <see cref="GhostOwner.NetworkId"/>.
        /// <para>
        /// [HYBRID] People-transport VFX magnet uses this every frame so load floats chase the
        /// current hull instead of the spawn-time baked <c>TargetPosition</c>. Ships are few —
        /// safe to scan (unlike asteroid/planet <c>ToEntityArray</c>, which Crash!!! on Windows).
        /// Prefers <see cref="GetLocalPlayerShipWorld"/> (predicted local / interpolated remotes).
        /// </para>
        /// </summary>
        /// <param name="networkId">Ghost owner network id (same id server puts on load transports).</param>
        /// <param name="transform">Ship pose when found.</param>
        /// <returns>True when a ship ghost with that owner exists in the client ship world.</returns>
        public static bool TryGetShipSimTransformByNetworkId(int networkId, out LocalTransform transform)
        {
            transform = default;
            if (networkId <= 0)
                return false;

            // --- Prefer client ship world (prediction for local owner) ---
            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                world = ClientWorld;
            if (world == null || !world.IsCreated)
                return false;

            return TryGetShipTransformByNetworkId(world.EntityManager, networkId, out transform);
        }

        /// <summary>
        /// True when <paramref name="networkId"/> is this player's ship and idle theatrical has
        /// the server flying it, so it is drawn like a remote hull instead of a predicted one.
        /// </summary>
        public static bool IsServerFlownLocalShip(int networkId)
        {
            if (networkId <= 0 || networkId != GetLocalNetworkId())
                return false;
            return TryGetCachedLocalPlayerShipEntity(out var em, out var ship) &&
                   ShipRemoteMotorSystem.IsFlyingOwnHull(em, ship);
        }

        /// <summary>
        /// One ship lookup for troop-slot flight: sim pose, lagged formation heading, and
        /// covering-hull extents. The newest-hull index is shared for the frame so each
        /// in-flight sphere does not scan every ship again.
        /// </summary>
        public static bool TryGetShipEscortFrame(
            int networkId,
            out LocalTransform transform,
            out float3 velocity,
            out float3 formationHeading,
            out float3 formationOrigin,
            out byte formationCenterSeeded,
            out float extentX,
            out float extentZ)
        {
            transform = default;
            velocity = float3.zero;
            formationHeading = float3.zero;
            formationOrigin = float3.zero;
            formationCenterSeeded = 0;
            extentX = 1f;
            extentZ = 1f;
            if (networkId <= 0 || ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                world = ClientWorld;
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            if (!TryGetNewestShipThisFrame(em, networkId, out Entity ship) ||
                !em.HasComponent<LocalTransform>(ship))
                return false;

            transform = em.GetComponentData<LocalTransform>(ship);
            if (em.HasComponent<ShipKinematics>(ship))
            {
                var kin = em.GetComponentData<ShipKinematics>(ship);
                velocity = kin.Velocity;
                formationHeading = kin.FormationHeading;
                formationOrigin = kin.FormationOrigin;
                formationCenterSeeded = kin.FormationCenterSeeded;
            }

            PeopleTransportEscortLogic.GetEscortHullExtents(em, ship, transform.Scale, out extentX, out extentZ);
            return true;
        }

        /// <summary>
        /// Resolves local ship pose from a specific ECS world using tag, ownership, CommandTarget, and NetworkId fallbacks.
        /// </summary>
        public static bool TryGetLocalShipTransformFromWorld(World world, out LocalTransform transform)
        {
            transform = default;

            // [TITAN-ORBIT] Team picker / rejoin screens hide ship control until player commits to a team.
            if (ClientTeamFlowState.ShouldSuppressLocalPlayerControl())
                return false;

            // [TITAN-ORBIT] Ship ToEntityArray during post–Join Team Instantiates Crash!!!
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            // [TITAN-ORBIT] No local ship camera/control until the galaxy build finishes.
            if (IsNetworkInGame() && !IsMapLoadingComplete())
                return false;

            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;

            // --- Hot path: frame-cached local ship entity (avoid CreateEntityQuery every aim sample) ---
            // Profiler: ShipInputBridge.Update self ~4ms was dominated by repeated ship queries.
            if (TryGetCachedLocalPlayerShipEntity(out var cachedEm, out var cachedShip) &&
                cachedEm == em &&
                em.Exists(cachedShip) &&
                em.HasComponent<LocalTransform>(cachedShip))
            {
                transform = em.GetComponentData<LocalTransform>(cachedShip);
                return true;
            }

            // --- Fallback chain: explicit tag → NetCode local owner → command target → network id ---
            if (TryGetShipTransform(em, ComponentType.ReadOnly<LocalPlayerShipTag>(), out transform))
                return true;

            if (TryGetShipTransform(em, ComponentType.ReadOnly<GhostOwnerIsLocal>(), out transform))
                return true;

            if (TryGetShipFromCommandTarget(em, out transform))
                return true;

            int localId = GetLocalNetworkId(ClientWorld);
            if (localId > 0 && TryGetShipTransformByNetworkId(em, localId, out transform))
                return true;

            return false;
        }

        /// <summary>Gameplay velocity mirror from <see cref="ShipKinematics"/> on the local ship entity.</summary>
        public static bool TryGetLocalShipVelocity(out Vector3 velocity)
        {
            velocity = default;

            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            if (!TryGetLocalShipEntity(em, out var shipEntity) ||
                !em.HasComponent<ShipKinematics>(shipEntity))
                return false;

            velocity = em.GetComponentData<ShipKinematics>(shipEntity).Velocity;
            return true;
        }

        /// <summary>
        /// True when this client has a playable local hull (presentation pose, seed, or ECS lookup).
        /// Used by <c>NceGameFlowController</c> to dismiss the semi-transparent
        /// "Spawning your ship..." lobby overlay after Join Team.
        /// Returns false while team suppress is on (Join Team / deferred Confirm still pending).
        /// </summary>
        public static bool HasLocalPlayerShip()
        {
            // --- Suppress until Join Team / resume Confirm ---
            if (ClientTeamFlowState.ShouldSuppressLocalPlayerControl())
                return false;

            // --- Map latch only before team confirm ---
            // [TITAN-ORBIT] After TeamChoiceConfirmed, do not require IsMapLoadingComplete.
            // A brief NetworkStreamInGame gap used to TearDown + clear the latch and soft-lock
            // the lobby on "Spawning your ship..." even when the hull already Instantiated.
            if (!ClientTeamFlowState.TeamChoiceConfirmed && !IsMapLoadingComplete())
                return false;

            // [TITAN-ORBIT] During GhostSpawnBacklog (e.g. gem Instantiates after asteroid destroy),
            // ship ECS queries are skipped to avoid Crash!!!. Presentation pose still means we have
            // a ship — without this, NceGameFlow hides gameplay HUD and flashes the lobby overlay.
            if (ShipDisplayPose.HasLocalPose)
                return true;

            var client = ClientWorld;
            if (client != null && client.IsCreated)
            {
                var em = client.EntityManager;

                // --- Live seed (pending under suppress, promoted after Confirm) ---
                // [TITAN-ORBIT] Predicted Instantiates stores PendingOwnedShip while suppress is on.
                // After Confirm, HasLiveOwnedShipSeed is enough for spawn-wait UI even if
                // TryGetSeededShip races one frame — do not let the 8s watchdog bounce Join Team.
                if (LocalShipEntitySeed.HasLiveOwnedShipSeed(em))
                {
                    if (LocalShipEntitySeed.TryGetSeededShip(em, out _))
                        return true;
                    // Pending/seed handle still live after Confirm — treat as have-ship.
                    if (ClientTeamFlowState.TeamChoiceConfirmed)
                        return true;
                }

                // --- Recover if Instantiates-hook seed was missed (idle Instantiates only) ---
                // [TITAN-ORBIT] Old gate TeamChoiceConfirmed&&!seed made ShouldSkip forever when the
                // hook missed — lobby stuck on semi-transparent "Spawning your ship...".
                if (LocalShipEntitySeed.TryRecoverOwnedShip(em) &&
                    LocalShipEntitySeed.TryGetSeededShip(em, out _))
                    return true;
            }

            return TryGetLocalShipPosition(out _);
        }

        /// <summary>
        /// True when the server still has this player's ship from a prior session on the same match.
        /// </summary>
        public static bool TryGetRejoinableShipForLocalPlayer(out ShipState shipState)
        {
            shipState = default;
            var world = ClientWorld;
            if (world == null || !world.IsCreated)
                return false;

            int localId = GetLocalNetworkId(world);
            if (localId <= 0)
                return false;

            if (!TryGetShipStateByNetworkId(world.EntityManager, localId, out shipState))
                return false;

            return shipState.Team != TeamId.None && !shipState.AwaitingTeamSelection;
        }

        /// <summary>
        /// Full <see cref="ShipState"/> for HUD and UI — tries LocalPlayerShipTag, ownership, CommandTarget, NetworkId.
        /// <para>
        /// [TITAN-ORBIT] Tiny <see cref="LocalPlayerShipTag"/> singleton read stays allowed during
        /// <see cref="ClientJoinSettleCache.GhostSpawnBacklog"/> (gem Instantiates on Windows).
        /// Broad ship gathers stay gated — without the tagged path, deposit metronome / orbit menu
        /// could not seed cargo and deposit SFX went silent on the Windows client.
        /// </para>
        /// </summary>
        public static bool TryGetLocalShipState(out ShipState state)
        {
            state = default;

            // --- One tagged entity resolve per frame, then component read ---
            if (TryGetCachedLocalPlayerShipEntity(out var em, out var shipEntity) &&
                em.HasComponent<ShipState>(shipEntity))
            {
                state = em.GetComponentData<ShipState>(shipEntity);
                return true;
            }

            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            em = world.EntityManager;

            // [TITAN-ORBIT] Broader ownership / NetworkId gathers Crash!!! during Instantiates.
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            if (TryGetLocalOwnedShipEntity(em, out var ownedShip) &&
                em.HasComponent<ShipState>(ownedShip))
            {
                state = em.GetComponentData<ShipState>(ownedShip);
                return true;
            }

            if (TryGetShipStateFromCommandTarget(em, out state))
                return true;

            int localId = GetLocalNetworkId(ClientWorld);
            if (localId > 0 && TryGetShipStateByNetworkId(em, localId, out state))
                return true;

            return false;
        }

        /// <summary>
        /// Ghosted MEGA identity for the local ship. False when the hull is a normal family chassis.
        /// Uses the cached local-player entity — no extra ship gather.
        /// </summary>
        public static bool TryGetLocalMegaShipState(out MegaShipState mega)
        {
            mega = default;
            if (!TryGetCachedLocalPlayerShipEntity(out var em, out var shipEntity))
                return false;
            if (!em.HasComponent<MegaShipState>(shipEntity))
                return false;
            mega = em.GetComponentData<MegaShipState>(shipEntity);
            return mega.IsMega;
        }

        /// <summary>
        /// Bottom-bar attribute upgrade levels for the local ship (zeros when component missing).
        /// Prefers a tiny <see cref="LocalPlayerShipTag"/> lookup so combat gem Instantiates
        /// (<see cref="ClientJoinSettleCache.GhostSpawnBacklog"/>) do not blank the upgrade HUD.
        /// </summary>
        public static bool TryGetLocalShipAttributeUpgrades(out ShipAttributeUpgradeState attributes)
        {
            attributes = default;

            // --- Cached / seeded local hull (no extra CreateEntityQuery) ---
            // [TITAN-ORBIT] ShipAttributeUpgradeHUD called this every Update + LateUpdate.
            // A fresh tagged query here was ~dozens of KB GC on top of the frame-cached
            // LocalPlayerShipTag resolve already used by TryGetLocalShipState.
            if (TryGetCachedLocalPlayerShipEntity(out var em, out var shipEntity))
            {
                if (!em.HasComponent<ShipAttributeUpgradeState>(shipEntity))
                    return true;
                attributes = em.GetComponentData<ShipAttributeUpgradeState>(shipEntity);
                return true;
            }

            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            em = world.EntityManager;
            if (!TryGetLocalShipEntity(em, out var resolvedShip))
                return false;

            if (!em.HasComponent<ShipAttributeUpgradeState>(resolvedShip))
                return true;

            attributes = em.GetComponentData<ShipAttributeUpgradeState>(resolvedShip);
            return true;
        }

        static World s_MatchQueryWorld;
        static EntityQuery s_MatchStateQuery;
        static bool s_MatchQueryValid;

        static World s_ServerMatchQueryWorld;
        static EntityQuery s_ServerMatchStateQuery;
        static bool s_ServerMatchQueryValid;

        /// <summary>
        /// Match timer and win flag. A local host keeps the real
        /// <see cref="MatchStateSingleton"/> on the server world — the client world
        /// often has no copy — so a server winner wins over an empty client read.
        /// If neither world has recorded a winner yet, a complete planet list that
        /// shows only one team color (neutrals ignored) still counts. That is the
        /// board the player is already looking at.
        /// </summary>
        public static bool TryGetMatchState(out MatchStateSingleton match)
        {
            match = default;
            bool haveServer = TryReadMatchSingleton(ServerWorld, server: true, out var serverMatch);
            bool haveClient = TryReadMatchSingleton(ClientWorld, server: false, out var clientMatch);

            // --- Authoritative win ---
            // [TITAN-ORBIT] CaptureSystem writes the server singleton. Reading ClientWorld
            // first hid the congrats card on a local host after the last enemy planet fell.
            if (haveServer && serverMatch.WinningTeam != TeamId.None)
            {
                match = serverMatch;
                return true;
            }

            if (haveClient && clientMatch.WinningTeam != TeamId.None)
            {
                match = clientMatch;
                return true;
            }

            if (TryInferSolePlanetOwner(out TeamId inferred))
            {
                match = haveServer ? serverMatch : (haveClient ? clientMatch : default);
                match.WinningTeam = inferred;
                match.GameState = 2;
                match.MatchStarted = true;
                return true;
            }

            if (haveClient)
            {
                match = clientMatch;
                return true;
            }

            if (haveServer)
            {
                match = serverMatch;
                return true;
            }

            return false;
        }

        /// <summary>
        /// True when this frame's planet cache covers the whole map recipe and every
        /// owned world belongs to one team. Neutral worlds do not count as a second color.
        /// </summary>
        /// <param name="owner">The only team that still holds a planet.</param>
        static bool TryInferSolePlanetOwner(out TeamId owner)
        {
            owner = TeamId.None;

            // Incomplete cache (join, or meta not in yet) must not declare a win.
            int expected = MapSessionMetaCache.LivePlanetCount;
            if (expected <= 0)
                return false;

            EnsurePlanetStateCacheForFrame();
            if (s_PlanetStateByIdCache.Count < expected)
                return false;

            bool anyOwned = false;
            foreach (var pair in s_PlanetStateByIdCache)
            {
                TeamId team = pair.Value.Ownership;
                if (team == TeamId.None)
                    continue;

                if (!anyOwned)
                {
                    owner = team;
                    anyOwned = true;
                    continue;
                }

                if (team != owner)
                {
                    owner = TeamId.None;
                    return false;
                }
            }

            return anyOwned;
        }

        /// <summary>Reads <see cref="MatchStateSingleton"/> from one world. Cached query, no alloc per frame.</summary>
        static bool TryReadMatchSingleton(World world, bool server, out MatchStateSingleton match)
        {
            match = default;
            if (world == null || !world.IsCreated)
                return false;
            if (!TryGetCachedMatchQuery(world, server, out var query))
                return false;
            return query.TryGetSingleton(out match);
        }

        static bool TryGetCachedMatchQuery(World world, bool server, out EntityQuery query)
        {
            query = default;
            if (world == null || !world.IsCreated)
                return false;

            if (server)
            {
                if (s_ServerMatchQueryValid && s_ServerMatchQueryWorld == world)
                {
                    query = s_ServerMatchStateQuery;
                    return true;
                }

                DisposeServerMatchQuery();
                s_ServerMatchQueryWorld = world;
                s_ServerMatchStateQuery = world.EntityManager.CreateEntityQuery(typeof(MatchStateSingleton));
                s_ServerMatchQueryValid = true;
                query = s_ServerMatchStateQuery;
                return true;
            }

            if (s_MatchQueryValid && s_MatchQueryWorld == world)
            {
                query = s_MatchStateQuery;
                return true;
            }

            DisposeMatchQuery();
            s_MatchQueryWorld = world;
            s_MatchStateQuery = world.EntityManager.CreateEntityQuery(typeof(MatchStateSingleton));
            s_MatchQueryValid = true;
            query = s_MatchStateQuery;
            return true;
        }

        static void DisposeMatchQuery()
        {
            if (s_MatchQueryValid && s_MatchQueryWorld != null && s_MatchQueryWorld.IsCreated)
                s_MatchStateQuery.Dispose();

            s_MatchQueryValid = false;
            s_MatchQueryWorld = null;
        }

        static void DisposeServerMatchQuery()
        {
            if (s_ServerMatchQueryValid && s_ServerMatchQueryWorld != null && s_ServerMatchQueryWorld.IsCreated)
                s_ServerMatchStateQuery.Dispose();

            s_ServerMatchQueryValid = false;
            s_ServerMatchQueryWorld = null;
        }

        /// <summary>Death / respawn timer state for the local ship — drives death screen UI.</summary>
        public static bool TryGetLocalShipDeathState(out ShipDeathState death)
        {
            death = default;
            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            if (TryGetLocalShipEntity(em, out var shipEntity) &&
                em.HasComponent<ShipDeathState>(shipEntity))
            {
                death = em.GetComponentData<ShipDeathState>(shipEntity);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Planet orbit slot on the local ship (ring id, thrust-orbit, troop-transfer lock).
        /// Moon-orbit UI, the camera, and the orbit-ring troop prompt read this every frame.
        /// Prefers the cached <see cref="LocalPlayerShipTag"/> entity so those readers do not
        /// allocate an entity query, and so a gem-spawn backlog does not blank the prompt.
        /// </summary>
        public static bool TryGetLocalShipOrbitState(out ShipOrbitState orbitState)
        {
            orbitState = default;

            // --- Cached local hull (no CreateEntityQuery) ---
            // [TITAN-ORBIT] Same first step as ship input and moon-dock reads. A fresh query
            // here ran every LateUpdate from the orbit prompt and walked ship chunks.
            if (TryGetCachedLocalPlayerShipEntity(out var em, out var shipEntity) &&
                em.HasComponent<ShipOrbitState>(shipEntity))
            {
                orbitState = em.GetComponentData<ShipOrbitState>(shipEntity);
                return true;
            }

            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            em = world.EntityManager;

            // --- Instantiates / post–TeamChoice hold: no tagged CalculateEntityCount ---
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            using var tagged = em.CreateEntityQuery(typeof(LocalPlayerShipTag), typeof(ShipOrbitState));
            if (tagged.CalculateEntityCount() > 0)
            {
                orbitState = tagged.GetSingleton<ShipOrbitState>();
                return true;
            }

            if (TryGetLocalOwnedShipEntity(em, out var ownedShip) &&
                em.HasComponent<ShipOrbitState>(ownedShip))
            {
                orbitState = em.GetComponentData<ShipOrbitState>(ownedShip);
                return true;
            }

            int localId = GetLocalNetworkId(ClientWorld);
            if (localId > 0 && TryGetShipOrbitStateByNetworkId(em, localId, out orbitState))
                return true;

            return false;
        }

        /// <summary>
        /// Moon landing cinematic progress — used by dock visual applier and camera follow.
        /// Prefers a tiny <see cref="LocalPlayerShipTag"/> read so Windows gem Instantiates
        /// (<see cref="ClientJoinSettleCache.GhostSpawnBacklog"/>) do not blank dock / deposit.
        /// </summary>
        public static bool TryGetLocalShipMoonDockState(out ShipMoonDockState moonDock)
        {
            moonDock = default;

            if (TryGetCachedLocalPlayerShipEntity(out var em, out var shipEntity) &&
                em.HasComponent<ShipMoonDockState>(shipEntity))
            {
                moonDock = em.GetComponentData<ShipMoonDockState>(shipEntity);
                return true;
            }

            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            em = world.EntityManager;
            if (TryGetLocalShipEntity(em, out shipEntity) &&
                em.HasComponent<ShipMoonDockState>(shipEntity))
            {
                moonDock = em.GetComponentData<ShipMoonDockState>(shipEntity);
                return true;
            }

            return false;
        }

        /// <summary>Resolves local ship <see cref="Entity"/> in an arbitrary world (host diagnostics).</summary>
        public static bool TryGetLocalShipEntityOnWorld(World world, out Entity shipEntity)
        {
            shipEntity = Entity.Null;
            if (world == null || !world.IsCreated)
                return false;

            return TryGetLocalShipEntity(world.EntityManager, out shipEntity);
        }

        /// <summary>
        /// Last applied <see cref="ShipInput"/> on the local ship ghost (client prediction world).
        /// Prefers <see cref="LocalPlayerShipTag"/> so thrust-to-undock still works during gem Instantiates.
        /// </summary>
        public static bool TryGetLocalShipInput(out ShipInput input)
        {
            input = default;

            if (TryGetCachedLocalPlayerShipEntity(out var em, out var shipEntity) &&
                em.HasComponent<ShipInput>(shipEntity))
            {
                input = em.GetComponentData<ShipInput>(shipEntity);
                return true;
            }

            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            em = world.EntityManager;
            if (TryGetLocalShipEntity(em, out shipEntity) &&
                em.HasComponent<ShipInput>(shipEntity))
            {
                input = em.GetComponentData<ShipInput>(shipEntity);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Client mirror of server load eligibility: orbit ring + idle + same source planet.
        /// Used by <see cref="PeopleTransportVfxDriver"/> to retarget load spheres home when the
        /// ship leaves the friendly orbit ring, then chase the ship again when it returns.
        /// Ships-only query (safe under TransformQuarantine).
        /// </summary>
        /// <param name="shipNetworkId">Destination ship from the load spawn RPC.</param>
        /// <param name="sourcePlanetId">Planet the transport left.</param>
        /// <param name="eligible">True when the sphere should keep magnet-steering to the ship.</param>
        /// <returns>False when ship/planet data is missing (caller should keep last target).</returns>
        public static bool TryIsShipEligibleForPeopleLoad(int shipNetworkId, int sourcePlanetId, out bool eligible)
        {
            eligible = false;
            if (shipNetworkId <= 0 || sourcePlanetId == 0)
                return false;

            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                world = ClientWorld;
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            if (!TryGetShipPeopleLoadContext(em, shipNetworkId, out var shipState, out var shipInput,
                    out var shipOrbit, out var moonDock, out var shipTransform))
                return false;

            if (!TryGetPlanetPoseByPlanetId(sourcePlanetId, out float3 planetPos, out float planetScale, out var planetState))
                return false;

            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return false;
            float planetSize = math.max(0.5f, planetScale);
            eligible = PeopleTransportSimulationSystem.IsShipEligibleForLoad(
                shipState, shipInput, shipOrbit, moonDock, shipTransform.Position, planetPos,
                planetSize, planetState.PlanetLevel, sourcePlanetId, mapW, mapH);
            return true;
        }

        /// <summary>Whether the player is holding deposit — gem economy HUD indicator.</summary>
        public static bool TryGetLocalShipDepositIntent(out bool wantDepositGems)
        {
            wantDepositGems = false;

            if (TryGetCachedLocalPlayerShipEntity(out var em, out var shipEntity) &&
                em.HasComponent<ShipDepositIntent>(shipEntity))
            {
                wantDepositGems = em.GetComponentData<ShipDepositIntent>(shipEntity).WantDepositGems;
                return true;
            }

            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            em = world.EntityManager;
            if (TryGetLocalShipEntity(em, out shipEntity) &&
                em.HasComponent<ShipDepositIntent>(shipEntity))
            {
                wantDepositGems = em.GetComponentData<ShipDepositIntent>(shipEntity).WantDepositGems;
                return true;
            }

            return false;
        }

        /// <summary>
        /// This match's totals for the local ship: kills, gems, troops, gifts and score.
        /// Reads the cached ship first, so it costs one component copy in normal play.
        /// </summary>
        /// <returns>False before the ship exists or while the join is still settling.</returns>
        public static bool TryGetLocalShipMatchStats(out ShipMatchStats stats)
        {
            stats = default;
            if (!TryGetCachedLocalPlayerShipEntity(out var em, out var shipEntity) ||
                !em.HasComponent<ShipMatchStats>(shipEntity))
                return false;

            stats = em.GetComponentData<ShipMatchStats>(shipEntity);
            return true;
        }

        /// <summary>
        /// Ghosted deposit metronome feedback for the local ship (server BeatSequence / chunk).
        /// Prefers cached <see cref="LocalPlayerShipTag"/> entity so Instantiates do not blank SFX.
        /// </summary>
        public static bool TryGetLocalShipDepositFeedback(out ShipDepositFeedback feedback)
        {
            feedback = default;

            if (TryGetCachedLocalPlayerShipEntity(out var em, out var shipEntity) &&
                em.HasComponent<ShipDepositFeedback>(shipEntity))
            {
                feedback = em.GetComponentData<ShipDepositFeedback>(shipEntity);
                return true;
            }

            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            em = world.EntityManager;
            if (TryGetLocalShipEntity(em, out shipEntity) &&
                em.HasComponent<ShipDepositFeedback>(shipEntity))
            {
                feedback = em.GetComponentData<ShipDepositFeedback>(shipEntity);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Resolves the local ship entity for deposit intent writes.
        /// Client: prefers <see cref="LocalPlayerShipTag"/> (safe during GhostSpawnBacklog).
        /// Server (Local Host): matches <see cref="GhostOwner.NetworkId"/> — server ships never
        /// get <see cref="LocalPlayerShipTag"/> (that tag is client-only).
        /// </summary>
        public static bool TryGetLocalShipEntityTagged(World world, out Entity shipEntity)
        {
            shipEntity = Entity.Null;
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;

            // --- Client prediction world: tiny tagged lookup ---
            if (world.IsClient())
            {
                // [TITAN-ORBIT] CalculateEntityCount during Instantiates Crash!!! (Player.log 2026-07-30).
                if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                {
                    if (LocalShipEntitySeed.TryGetSeededShip(em, out shipEntity))
                        return shipEntity != Entity.Null;
                    return false;
                }

                using (var tagged = em.CreateEntityQuery(typeof(LocalPlayerShipTag), typeof(ShipTag)))
                {
                    if (tagged.CalculateEntityCount() == 1)
                    {
                        shipEntity = tagged.GetSingletonEntity();
                        return true;
                    }
                }

                return TryGetLocalShipEntity(em, out shipEntity);
            }

            // --- Server world (Local Host): NetworkId match — no LocalPlayerShipTag here ---
            int localId = GetLocalNetworkId(ClientWorld);
            if (localId <= 0)
                localId = GetLocalNetworkId(world);
            if (localId <= 0)
                return false;

            using var query = em.CreateEntityQuery(typeof(ShipTag), typeof(GhostOwner));
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var entities = query.ToEntityArray(Allocator.Temp);
            int newest = ShipGhostAge.IndexOfNewest(em, entities, owners, localId);
            if (newest >= 0)
            {
                shipEntity = entities[newest];
                return true;
            }

            return false;
        }

        /// <summary>Equipped component slots for orbit-station and upgrade UI.</summary>
        public static bool TryGetLocalShipLoadout(out ShipLoadoutState loadout)
        {
            loadout = default;
            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            if (TryGetLocalShipEntity(em, out var shipEntity) &&
                em.HasComponent<ShipLoadoutState>(shipEntity))
            {
                loadout = em.GetComponentData<ShipLoadoutState>(shipEntity);
                return true;
            }

            return false;
        }

        /// <summary>
        /// How many upgrade cards + equipment items the local ship currently holds.
        /// Death UI uses this to skip the keep-loadout ad when there is nothing to keep.
        /// </summary>
        public static bool TryGetLocalLoadoutUsedCount(out int used)
        {
            used = 0;
            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            if (!TryGetLocalShipEntity(em, out var shipEntity))
                return false;

            // [NETCODE] After a death clear the predicted equipment buffer can still
            // list the old gear. The server publishes the real filled-slot count on
            // the loadout ghost; the death card and the store both need that number.
            if (em.HasComponent<ShipLoadoutState>(shipEntity))
            {
                var loadoutState = em.GetComponentData<ShipLoadoutState>(shipEntity);
                if (loadoutState.OccupancyValid != 0)
                {
                    used = loadoutState.OccupiedSlotCount;
                    return true;
                }
            }

            if (em.HasBuffer<EquippedCardElement>(shipEntity))
            {
                var cards = em.GetBuffer<EquippedCardElement>(shipEntity);
                for (int i = 0; i < cards.Length; i++)
                {
                    if (!cards[i].CardId.IsEmpty)
                        used++;
                }
            }

            if (em.HasBuffer<EquippedEquipmentElement>(shipEntity))
            {
                var gear = em.GetBuffer<EquippedEquipmentElement>(shipEntity);
                for (int i = 0; i < gear.Length; i++)
                {
                    var e = gear[i];
                    // Destroyed drones do not occupy a loadout slot (store buy uses the same rule).
                    if (StoreItemData.IsDrone((StoreItemType)e.ItemType) && e.RemainingCharges <= 0)
                        continue;
                    used++;
                }
            }

            return true;
        }

        /// <summary>
        /// Player-facing names of equipped store gear then upgrade cards.
        /// Death-choice UI paints these as a horizontal strip so the player sees what they
        /// keep or lose. <paramref name="dest"/> is cleared first. Returns how many names
        /// were added (0 if the local ship is missing).
        /// </summary>
        public static int CopyLocalLoadoutPreviewNames(List<string> dest)
        {
            if (dest == null)
                return 0;
            dest.Clear();

            var world = GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return 0;

            var em = world.EntityManager;
            if (!TryGetLocalShipEntity(em, out var shipEntity))
                return 0;

            // --- Equipment (drones, rockets, mines, ship parts) ---
            if (em.HasBuffer<EquippedEquipmentElement>(shipEntity))
            {
                var buf = em.GetBuffer<EquippedEquipmentElement>(shipEntity);
                for (int i = 0; i < buf.Length; i++)
                {
                    EquippedEquipmentElement e = buf[i];
                    var kind = (StoreItemType)e.ItemType;
                    string name;
                    if (kind == StoreItemType.ShipComponent)
                        name = ShipComponentStoreData.FormatComponentId(e.ComponentId.ToString());
                    else if (e.ItemLevel > 0)
                        name = StoreItemData.GetDisplayName(kind, e.ItemLevel);
                    else
                        name = StoreItemData.GetShortDisplayName(kind);
                    if (!string.IsNullOrWhiteSpace(name))
                        dest.Add(name);
                }
            }

            // --- Upgrade cards (same loadout pool) ---
            if (em.HasBuffer<EquippedCardElement>(shipEntity))
            {
                var cards = em.GetBuffer<EquippedCardElement>(shipEntity);
                for (int i = 0; i < cards.Length; i++)
                {
                    string cardId = cards[i].CardId.ToString();
                    CardData card = ShipStatApplyLogic.FindCardAnywhere(cardId);
                    string name = card != null
                        ? card.GetDisplayNameOrDefault()
                        : cardId;
                    if (!string.IsNullOrWhiteSpace(name))
                        dest.Add(name);
                }
            }

            return dest.Count;
        }

        // --- Session / network readiness ---

        /// <summary>
        /// True when NetCode reports gameplay-ready connection (in-game, not just connected to lobby).
        /// </summary>
        public static bool IsNetworkInGame()
        {
            if (ClientWorld != null && ClientWorld.IsCreated &&
                TitanOrbitSessionManager.IsClientGameplayReady(ClientWorld))
                return true;

#if UNITY_SERVER
            // [NETCODE] Headless dedicated server may have ServerWorld only — treat in-game when connection ready.
            if ((ClientWorld == null || !ClientWorld.IsCreated) &&
                ServerWorld != null && ServerWorld.IsCreated &&
                TitanOrbitSessionManager.IsClientConnectionReady(ServerWorld))
                return true;
#endif
            return false;
        }

        /// <summary>
        /// True when the client connection has a <see cref="NetworkId"/> (handshake finished)
        /// even if <see cref="NetworkStreamInGame"/> is not set yet. Used to keep the loading
        /// overlay up while we wait for the map recipe before GoInGame.
        /// </summary>
        public static bool HasClientNetworkId()
        {
            var world = ClientWorld;
            if (world == null || !world.IsCreated)
                return false;

            // --- Cached handshake query ---
            // [TITAN-ORBIT] CreateEntityQuery every RefreshUi allocated during loading AND after spawn
            // (showLoadingOverlay still evaluated this). Reuse one query per client world.
            if (!TryGetCachedHasNetworkIdQuery(world, out var query))
                return false;
            return !query.IsEmptyIgnoreFilter;
        }

        /// <summary>
        /// True when this machine runs both client and server worlds in one process (editor host / MPPM host).
        /// </summary>
        public static bool IsLocalHost()
        {
            if (TitanOrbitSessionManager.IsDedicatedOnlineClient)
                return false;

            // MPPM Player 2+ is always a remote client of the main Editor host.
            if (TitanOrbit.NetCode.TitanOrbitPlayModeUtility.IsMppmAdditionalEditorInstance())
                return false;

            return ClientWorld != null && ClientWorld.IsCreated && ServerWorld != null && ServerWorld.IsCreated &&
                   TitanOrbitSessionManager.IsClientGameplayReady(ClientWorld) &&
                   TitanOrbitSessionManager.IsClientConnectionReady(ServerWorld);
        }

        /// <summary>
        /// Applies a dedicated-client leave signaled by <see cref="ClientMapHydrateCache.NotifySessionLeave"/>.
        /// A dropped WebGL connection used to leave <c>s_MapLoadingLatchedComplete</c> true, so the next
        /// Join skipped the map build until a full page refresh.
        /// </summary>
        public static void ConsumeSessionLeave()
        {
            int gen = ClientMapHydrateCache.LeaveGeneration;
            if (gen == s_SeenLeaveGeneration)
                return;

            s_SeenLeaveGeneration = gen;
            ResetRemoteMapLoadTracking();
            s_WasNetworkInGame = false;
            s_NotInGameFrames = 0;
            // Proxies are gone. Delete the entities they were drawing, or the next
            // map's visualizer rebuilds the previous asteroids, planets, gems, and pads.
            if (!HasNetworkStreamInGame(ClientWorld) && ClientWorld != null && ClientWorld.IsCreated)
            {
                int removed = ClientMatchEntityReset.DestroyLeftoverMatchEntities(ClientWorld.EntityManager);
                if (removed > 0)
                    Debug.Log("[MapLoad] Session leave removed " + removed + " leftover match entit(y/ies).");
            }

            ClearMatchPresentationAfterLeave();
        }

        /// <summary>
        /// DontDestroyOnLoad drivers keep meshes when map size is cleared, because their
        /// LateUpdate returns before it can reap. Drop them with the match.
        /// </summary>
        static void ClearMatchPresentationAfterLeave()
        {
            BulletVfxDriver.ClearForSessionLeave();
            PeopleTransportVfxDriver.ClearForSessionLeave();
            MineVisualDriver.ClearForSessionLeave();
            DroneSwarmVisualDriver.ClearForSessionLeave();
            PlanetaryDefenseVisualDriver.ClearForSessionLeave();
            ShipDeathDebrisDriver.ClearForSessionLeave();
            MatchPresentationRoot.Clear();
        }

        /// <summary>NetCode <see cref="NetworkId"/> for this client's connection entity.</summary>
        public static int GetLocalNetworkId()
        {
            return GetLocalNetworkId(ClientWorld);
        }

        /// <summary>
        /// Map generation finished — host reads <see cref="MapStateSingleton"/>; remote clients infer from ghost stream.
        /// Once true for a session, stays true until disconnect so late ghost arrivals do not flash loading UI.
        /// </summary>
        public static bool IsMapLoadingComplete()
        {
            // --- Session edge tracking ---
            // [TITAN-ORBIT] Statics survive "Play twice" when Domain Reload is off. Also, if nothing
            // called this while on the menu, the previous session's latch could still be true when
            // the next NetworkStreamInGame arrives — Join Team with no map.
            // --- Edge detect on NetworkStreamInGame (same signal as the join-gate system) ---
            // [TITAN-ORBIT] Do NOT use IsClientGameplayReady here. That can briefly disagree with
            // NetworkStreamInGame and fire a false "left session" → TearDownHybridProxies +
            // ClientJoinSettleCache.Clear → Active starved → ships/moons frozen mid-match.
            bool inGame = HasNetworkStreamInGame(ClientWorld);
            if (!inGame)
            {
                // --- Debounced falling edge ---
                // [TITAN-ORBIT] A 1-frame NetworkStreamInGame gap used to TearDownHybridProxies,
                // Clear settle/registries, and drop the loading latch. Instantiates do not re-fire
                // → loading stuck at 0/N or spawn-wait hang after Join Team. Require sustained leave.
                if (s_WasNetworkInGame)
                {
                    s_NotInGameFrames++;
                    if (s_NotInGameFrames >= LeaveSessionDebounceFrames)
                    {
                        Debug.Log(
                            "[MapLoad] Session leave confirmed after " + s_NotInGameFrames +
                            " frames without NetworkStreamInGame — resetting load tracking.");
                        ResetRemoteMapLoadTracking();
                        s_WasNetworkInGame = false;
                        s_NotInGameFrames = 0;
                    }
                }
                else
                    s_NotInGameFrames = 0;

                InvalidateLocalPlayerShipFrameCache();
                return false;
            }

            s_NotInGameFrames = 0;

            // Rising edge of in-game: drop complete-latch / settle-ish load flags for the new join.
            // Do NOT clear MapSessionMetaCache here — GoInGame meta RPC may already have applied.
            if (!s_WasNetworkInGame)
            {
                s_MapLoadingLatchedComplete = false;
                ResetMapTail();
                s_JoinLoadSmoothStart = -1f;
                s_ProxyPlateauCount = -1;
                s_ProxyPlateauSince = -1f;
                s_LatchedLoadingTotalSteps = 0;
                s_LatchedActiveTeamCount = 0;
                s_WasNetworkInGame = true;
            }

            // [TITAN-ORBIT] Latch — replicated asteroid/planet counts can tick upward after the first "complete".
            if (s_MapLoadingLatchedComplete)
                return true;

            bool complete = EvaluateMapLoadingComplete();
            if (complete)
                s_MapLoadingLatchedComplete = true;
            return complete;
        }

        /// <summary>
        /// True when the map has stopped growing, not just when it is good enough to dismiss.
        /// <para>
        /// [TITAN-ORBIT] <see cref="IsMapLoadingComplete"/> opens at 92% of planets and rocks,
        /// because the last few can fail to arrive and used to hang loading at 314/315. The
        /// remaining 8% then popped in after Join Team. The join warmups wait on this instead:
        /// every body is in, or no new one has appeared for a short while.
        /// </para>
        /// </summary>
        /// <returns>True once per session, then stays true until the session ends.</returns>
        public static bool IsMapFullyBuilt()
        {
            // --- Read the latch only ---
            // Calling IsMapLoadingComplete here would also advance its leave-session counter,
            // which counts calls. NceGameFlowController already runs it every frame.
            if (!s_MapLoadingLatchedComplete)
            {
                ResetMapTail();
                return false;
            }

            if (s_MapFullyBuilt)
                return true;

            // --- Watch the highest count, not the current one ---
            // Bots mine rocks while we load, so the live count goes up and down forever.
            // The highest count can only rise until the map total, so this always finishes.
            int proxies = EcsWorldVisualizer.MapLoadingProxyCount;
            float now = Time.realtimeSinceStartup;
            if (proxies > s_MapTailPeak)
            {
                s_MapTailPeak = proxies;
                s_MapTailSince = now;
                s_MapTailFrame = Time.frameCount;
            }

            int total = ResolveMapLoadingDenominator();
            bool everyBodyIn = total > 0 && proxies >= total;

            // Need both: one slow frame can use up the seconds without giving a body the
            // chance to appear, and a fast PC can run through the frames in no time.
            bool stoppedGrowing =
                now - s_MapTailSince >= MapTailQuietSeconds &&
                Time.frameCount - s_MapTailFrame >= MapTailQuietFrames;

            s_MapFullyBuilt = everyBodyIn || stoppedGrowing;
            return s_MapFullyBuilt;
        }

        /// <summary>Forgets the map-tail watch so the next session measures its own map.</summary>
        static void ResetMapTail()
        {
            s_MapFullyBuilt = false;
            s_MapTailPeak = -1;
            s_MapTailSince = 0f;
            s_MapTailFrame = 0;
        }

        /// <summary>
        /// Computes map-ready (no latch). Complete means the local GameObject map build is far
        /// enough along that Join Team will not hitch on a burst of proxy Instantiates.
        /// </summary>
        static bool EvaluateMapLoadingComplete()
        {
            ClientJoinSettleCache.SetMapProxyBuildReady(
                IsMapProxyCountReady(out _, out _, out _));
            JoinWorldReadyCache.SetMoonProxyCount(PlanetGemMoonVisualRegistry.BuiltCount);

            // --- Seed-hydrate live-join contract ---
            // [TITAN-ORBIT] JoinWorldReadyCache is the only dismiss gate: hydrate, occupancy,
            // InGame, planet/ship Instantiates, GhostCount, hybrid proxies.
            if (ClientMapHydrateCache.HasFullRecipe)
            {
                if (!ClientMapHydrateCache.IsComplete)
                    return false;

                if (!IsNetworkInGame())
                    return false;

                return JoinWorldReadyCache.IsComplete;
            }

            // --- Local host: server must finish generation, then wait for local GO proxies ---
            if (IsLocalHost() &&
                ServerWorld != null && ServerWorld.IsCreated &&
                TryGetMapLoadingComplete(ServerWorld, out var serverComplete) &&
                serverComplete)
                return TryGetMapProxyBuildComplete();

            // --- Remote / dedicated Windows client (legacy counts-only meta) ---
            if (IsRemoteMapObserverClient() && ClientWorld != null && ClientWorld.IsCreated)
                return TryGetReplicatedMapLoadComplete(ClientWorld);

            if (ClientWorld != null && ClientWorld.IsCreated &&
                TryGetMapLoadingComplete(ClientWorld, out var clientComplete) &&
                clientComplete)
                return TryGetMapProxyBuildComplete();

            return false;
        }

        /// <summary>
        /// Overall loading-bar fill (0–1). Prefer the split APIs
        /// <see cref="TryGetNetworkJoinLoadProgress"/> + <see cref="TryGetProxyJoinLoadProgress"/>
        /// for the two-bar loading screen. This aggregate is the min of both phases so a single
        /// consumer never reports 100% while GameObject proxies are still Instantiating.
        /// Never gathers asteroid entities.
        /// </summary>
        public static bool TryGetJoinLoadProgress(out float progress)
        {
            progress = 0f;

            // --- Publish real GO readiness (do not treat hydrate-complete as proxy-ready) ---
            // [TITAN-ORBIT] Older code ORed hydrate IsComplete into MapProxyBuildReady, which
            // dismissed Join Team before rocks had GameObjects.
            ClientJoinSettleCache.SetMapProxyBuildReady(
                IsMapProxyCountReady(out _, out _, out _));
            JoinWorldReadyCache.SetMoonProxyCount(PlanetGemMoonVisualRegistry.BuiltCount);

            if (IsMapLoadingComplete())
            {
                progress = 1f;
                return true;
            }

            bool hasNetwork = TryGetNetworkJoinLoadProgress(out float networkProgress);
            bool hasProxy = TryGetProxyJoinLoadProgress(out float proxyProgress);
            if (!hasNetwork && !hasProxy)
                return false;

            // --- Combined fill ---
            // Until proxy meta exists, show network/hydrate only; once GO counts exist, require both.
            if (hasNetwork && hasProxy)
                progress = Mathf.Min(networkProgress, proxyProgress);
            else if (hasNetwork)
                progress = networkProgress;
            else
                progress = proxyProgress;

            return true;
        }

        /// <summary>
        /// Bar 1 (0–1): seed hydrate + occupancy + GhostCount Instantiates.
        /// This is the “sync world / build ECS bodies” phase — not hybrid GameObject Instantiates.
        /// </summary>
        public static bool TryGetNetworkJoinLoadProgress(out float progress)
        {
            progress = 0f;

            // --- Only snap to 100% when this session actually finished loading ---
            // Do not use a fake 1/1 InGame fallback — that flashed World at 100% before the recipe.
            if (IsMapLoadingComplete())
            {
                progress = 1f;
                return true;
            }

            // --- Phase: building map from seed (local asteroid Instantiates) ---
            // Honest fill: 0 until hydrate actually Instantiates. No exponential crawl —
            // that looked like loading while the client was idle (recipe / prefabs wait).
            if (ClientMapHydrateCache.HasFullRecipe || ClientMapHydrateCache.HydrateStarted)
            {
                if (ClientMapHydrateCache.ExpectedBodies > 0)
                    s_LatchedLoadingTotalSteps = ClientMapHydrateCache.ExpectedBodies;

                float hydrate = ClientMapHydrateCache.Progress01;
                if (!IsNetworkInGame())
                {
                    progress = Mathf.Clamp01(hydrate * 0.85f);
                    return true;
                }

                if (JoinWorldReadyCache.IsComplete)
                {
                    progress = 1f;
                    return true;
                }

                float occ = JoinWorldReadyCache.OccupancyApplied ? 1f : 0.5f;
                float ghosts = JoinWorldReadyCache.GhostCountOnServer > 0
                    ? Mathf.Clamp01(
                        (float)JoinWorldReadyCache.GhostCountInstantiated /
                        JoinWorldReadyCache.GhostCountOnServer)
                    : 0.5f;
                progress = Mathf.Clamp01(0.70f * hydrate + 0.15f * occ + 0.15f * ghosts);
                return true;
            }

            progress = 0f;
            return true;
        }

        /// <summary>
        /// Bar 2 (0–1): hybrid planet/asteroid GameObject proxies vs server meta N.
        /// Covers the Instantiates drain in <see cref="EcsWorldVisualizer"/> — what the player
        /// actually sees on the map. Safe — Dictionary count only, no ECS asteroid gathers.
        /// </summary>
        public static bool TryGetProxyJoinLoadProgress(out float progress)
        {
            progress = 0f;

            if (IsMapLoadingComplete())
            {
                progress = 1f;
                return true;
            }

            int total = ResolveMapLoadingDenominator();
            if (total <= 0)
            {
                if (ClientMapHydrateCache.HasFullRecipe || ClientMapHydrateCache.HydrateStarted)
                {
                    progress = Mathf.Clamp01(ClientMapHydrateCache.Progress01 * 0.35f);
                    return true;
                }

                progress = 0f;
                return true;
            }

            s_LatchedLoadingTotalSteps = total;
            int proxies = EcsWorldVisualizer.MapLoadingProxyCount;
            progress = Mathf.Clamp01((float)proxies / total);
            return true;
        }

        /// <summary>0–1 loading bar — prefers <see cref="TryGetJoinLoadProgress"/>.</summary>
        public static bool TryGetMapLoadingProgress(out float progress)
        {
            return TryGetJoinLoadProgress(out progress);
        }

        /// <summary>
        /// Legacy single status counts — prefers network/hydrate steps when seed-hydrate is active,
        /// else planet/asteroid GO counts. Prefer
        /// <see cref="TryGetNetworkJoinLoadStepCounts"/> /
        /// <see cref="TryGetProxyJoinLoadStepCounts"/> for the two-bar UI.
        /// </summary>
        public static bool TryGetMapLoadingStepCounts(out int completedSteps, out int totalSteps)
        {
            if (ClientMapHydrateCache.HasFullRecipe || ClientMapHydrateCache.HydrateStarted)
                return TryGetNetworkJoinLoadStepCounts(out completedSteps, out totalSteps);

            return TryGetProxyJoinLoadStepCounts(out completedSteps, out totalSteps);
        }

        /// <summary>
        /// Bar 1 status counts: local seed-hydrate bodies (asteroids) vs expected.
        /// Returns false until the recipe exposes a real denominator (avoids a fake 1/1 flash).
        /// </summary>
        public static bool TryGetNetworkJoinLoadStepCounts(out int completedSteps, out int totalSteps)
        {
            completedSteps = 0;
            totalSteps = 0;

            // --- No fake 1/1 before recipe ---
            // [TITAN-ORBIT] Legacy path used totalSteps=1 / completedSteps=1 once InGame, which
            // painted "1 / 1" + 100% on the World bar for a frame before ExpectedBodies arrived.
            if (!ClientMapHydrateCache.HasFullRecipe && !ClientMapHydrateCache.HydrateStarted)
                return false;

            if (ClientMapHydrateCache.ExpectedBodies <= 0)
                return false;

            totalSteps = ClientMapHydrateCache.ExpectedBodies;
            completedSteps = Mathf.Clamp(ClientMapHydrateCache.BuiltBodies, 0, totalSteps);

            // After hydrate + InGame settle, bar 1 is done even if GOs still Instantiates.
            if (ClientMapHydrateCache.IsComplete &&
                IsNetworkInGame() &&
                (ClientJoinSettleCache.JoinSettleCompleted ||
                 ClientJoinSettleCache.InGameFrames >=
                 TitanOrbitClientJoinTransformGateSystem.MinInGameFramesBeforeExit))
            {
                completedSteps = totalSteps;
            }

            return true;
        }

        /// <summary>
        /// Bar 2 status counts: planet/asteroid GameObject proxies vs server meta total (e.g. 120/678).
        /// Safe — does not scan ECS asteroids.
        /// </summary>
        public static bool TryGetProxyJoinLoadStepCounts(out int completedSteps, out int totalSteps)
        {
            completedSteps = 0;
            totalSteps = 0;

            totalSteps = ResolveMapLoadingDenominator();
            if (totalSteps <= 0)
                return false;

            completedSteps = Mathf.Clamp(EcsWorldVisualizer.MapLoadingProxyCount, 0, totalSteps);
            if (IsMapLoadingComplete())
                completedSteps = totalSteps;
            return true;
        }

        /// <summary>
        /// Server meta total for the loading bar denominator. Prefers
        /// <see cref="MapSessionMetaCache.LoadingTotalSteps"/>, else team+neutral+asteroid sum,
        /// else host <see cref="MapStateSingleton.LoadingTotalSteps"/>.
        /// </summary>
        static int ResolveMapLoadingDenominator()
        {
            if (MapSessionMetaCache.LoadingTotalSteps > 0)
            {
                s_LatchedLoadingTotalSteps = MapSessionMetaCache.LoadingTotalSteps;
                return MapSessionMetaCache.LoadingTotalSteps;
            }

            if (MapSessionMetaCache.HasMeta)
            {
                int sum = MapSessionMetaCache.TeamCount +
                          MapSessionMetaCache.NeutralPlanetCount +
                          MapSessionMetaCache.AsteroidCount;
                if (sum > 0)
                {
                    s_LatchedLoadingTotalSteps = sum;
                    return sum;
                }
            }

            // --- Local host: meta RPC may not have latched yet — read ServerWorld singleton ---
            // [TITAN-ORBIT] Only use LoadingTotalSteps after LoadingComplete so mid-gen / claim
            // inflated N (e.g. 255 then 315) cannot latch a denominator proxies never reach.
            if (IsLocalHost() &&
                ServerWorld != null && ServerWorld.IsCreated &&
                ServerWorld.EntityManager.CreateEntityQuery(typeof(MapStateSingleton))
                    .TryGetSingleton<MapStateSingleton>(out var map) &&
                map.LoadingComplete &&
                map.LoadingTotalSteps > 0)
            {
                s_LatchedLoadingTotalSteps = map.LoadingTotalSteps;
                return map.LoadingTotalSteps;
            }

            return s_LatchedLoadingTotalSteps > 0 ? s_LatchedLoadingTotalSteps : 0;
        }

        // --- Map loading helpers (private) ---

        /// <summary>Counts server-side home planets for remote loading denominator refinement.</summary>
        static int CountServerHomePlanets(World server)
        {
            if (server == null || !server.IsCreated)
                return 0;

            using var homes = server.EntityManager.CreateEntityQuery(typeof(HomePlanetTag));
            return homes.CalculateEntityCount();
        }

        /// <summary>
        /// Legacy aggregate loader — prefer <see cref="TryGetJoinLoadProgress"/> /
        /// <see cref="IsMapLoadingComplete"/>. Kept for host singleton diagnostics.
        /// </summary>
        static bool TryGetMapLoadingState(
            out int completedSteps,
            out int totalSteps,
            out bool loadingComplete,
            out float progress)
        {
            completedSteps = 0;
            totalSteps = 0;
            loadingComplete = false;
            progress = 0f;

            if (IsLocalHost() &&
                ServerWorld != null && ServerWorld.IsCreated &&
                TryReadMapLoadingState(ServerWorld, out completedSteps, out totalSteps, out loadingComplete, out progress))
                return true;

            if (ClientWorld != null && ClientWorld.IsCreated &&
                TryReadMapLoadingState(ClientWorld, out completedSteps, out totalSteps, out loadingComplete, out progress))
                return true;

            return false;
        }

        /// <summary>Reads authoritative <see cref="MapStateSingleton"/> progress fields from a world.</summary>
        static bool TryReadMapLoadingState(
            World world,
            out int completedSteps,
            out int totalSteps,
            out bool loadingComplete,
            out float progress)
        {
            completedSteps = 0;
            totalSteps = 0;
            loadingComplete = false;
            progress = 0f;

            if (world == null || !world.IsCreated)
                return false;

            if (!world.EntityManager.CreateEntityQuery(typeof(MapStateSingleton))
                    .TryGetSingleton<MapStateSingleton>(out var map))
                return false;

            completedSteps = map.LoadingCompletedSteps;
            totalSteps = map.LoadingTotalSteps;
            loadingComplete = map.LoadingComplete;
            progress = loadingComplete
                ? 1f
                : totalSteps > 0
                    ? Mathf.Clamp01((float)completedSteps / totalSteps)
                    : Mathf.Clamp01(map.LoadingProgress);
            return totalSteps > 0 || map.LoadingProgress > 0f || loadingComplete;
        }

        /// <summary>Fallback progress when singleton exists but ghosts are the visible numerator.</summary>
        static bool TryReadSpawnedBodyProgress(
            World world,
            out int completedSteps,
            out int totalSteps,
            out bool loadingComplete,
            out float progress)
        {
            completedSteps = 0;
            totalSteps = 0;
            loadingComplete = false;
            progress = 0f;

            var em = world.EntityManager;
            using var planets = em.CreateEntityQuery(typeof(PlanetState));
            using var asteroids = em.CreateEntityQuery(typeof(AsteroidState));
            completedSteps = planets.CalculateEntityCount() + asteroids.CalculateEntityCount();
            if (completedSteps <= 0)
                return false;

            if (em.CreateEntityQuery(typeof(MapStateSingleton)).TryGetSingleton<MapStateSingleton>(out var map) &&
                map.LoadingTotalSteps > 0)
            {
                totalSteps = map.LoadingTotalSteps;
                loadingComplete = map.LoadingComplete;
            }
            else
            {
                return false;
            }

            progress = loadingComplete ? 1f : Mathf.Clamp01((float)completedSteps / totalSteps);
            return true;
        }

        /// <summary>Client-side map progress estimate when singleton is missing or incomplete.</summary>
        static float EstimateClientMapLoadProgress(World client, out int completedSteps, out int totalSteps)
        {
            completedSteps = 0;
            totalSteps = 0;

            var em = client.EntityManager;
            bool hasMapState = em.CreateEntityQuery(typeof(MapStateSingleton))
                .TryGetSingleton<MapStateSingleton>(out var map);

            if (hasMapState)
            {
                completedSteps = map.LoadingCompletedSteps;
                totalSteps = map.LoadingTotalSteps;
                if (map.LoadingComplete)
                    return 1f;
                if (totalSteps > 0)
                    return Mathf.Clamp01((float)completedSteps / totalSteps);
                if (map.LoadingProgress > 0f)
                    return Mathf.Clamp01(map.LoadingProgress);
            }

            using var planets = em.CreateEntityQuery(typeof(PlanetState));
            using var asteroids = em.CreateEntityQuery(typeof(AsteroidState));
            completedSteps = planets.CalculateEntityCount() + asteroids.CalculateEntityCount();

            if (hasMapState && map.LoadingTotalSteps > 0)
            {
                totalSteps = map.LoadingTotalSteps;
                return Mathf.Clamp01((float)math.min(completedSteps, totalSteps) / totalSteps);
            }

            if (em.CreateEntityQuery(typeof(MapLayoutEntryElement)).TryGetSingletonBuffer<MapLayoutEntryElement>(out var layout) &&
                layout.Length > 0)
            {
                totalSteps = layout.Length;
                return Mathf.Clamp01((float)completedSteps / totalSteps);
            }

            int homeCount = CountReplicatedHomePlanets(em);
            totalSteps = ResolveRemoteMapExpectedTotal(homeCount);
            if (completedSteps <= 0)
                return 0f;

            return Mathf.Clamp01((float)completedSteps / totalSteps);
        }

        // --- Local ship entity resolution (private) ---

        /// <summary>Finds ship transform via NetCode <see cref="CommandTarget"/> on in-game connections.</summary>
        static bool TryGetShipFromCommandTarget(EntityManager em, out LocalTransform transform)
        {
            transform = default;
            using var connections = em.CreateEntityQuery(
                typeof(NetworkStreamConnection), typeof(NetworkStreamInGame), typeof(CommandTarget));
            using var targets = connections.ToComponentDataArray<CommandTarget>(Allocator.Temp);
            for (int i = 0; i < targets.Length; i++)
            {
                var target = targets[i].targetEntity;
                if (target == Entity.Null || !em.Exists(target))
                    continue;
                if (!em.HasComponent<ShipTag>(target) || !em.HasComponent<LocalTransform>(target))
                    continue;
                transform = em.GetComponentData<LocalTransform>(target);
                return true;
            }

            return false;
        }

        /// <summary>First ship with <see cref="GhostOwnerIsLocal"/> enableable flag set.</summary>
        static bool TryGetLocalOwnedShipEntity(EntityManager em, out Entity shipEntity)
        {
            shipEntity = Entity.Null;
            // [TITAN-ORBIT] Callers may omit the gate — never gather ships during Instantiates /
            // TeamChoice pre-seed (see ShouldSkipShipEntityQueries).
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            using var query = em.CreateEntityQuery(typeof(GhostOwnerIsLocal), typeof(ShipTag));
            using var entities = query.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                if (!em.IsComponentEnabled<GhostOwnerIsLocal>(entities[i]))
                    continue;
                shipEntity = entities[i];
                return true;
            }

            return false;
        }

        /// <summary>
        /// Central local-ship lookup: NetworkId match, GhostOwnerIsLocal, LocalPlayerShipTag, then CommandTarget.
        /// Returns false while team/rejoin flow suppresses control so presentation cannot latch onto an
        /// orphan GhostOwner ship during map load.
        /// </summary>
        static bool TryGetLocalShipEntity(EntityManager em, out Entity shipEntity)
        {
            shipEntity = Entity.Null;

            // [TITAN-ORBIT] Same gate as TryGetLocalShipTransformFromWorld — ShipVisualSyncSystem and
            // camera follow this path; without it, a rejoin orphan drove presentation before Join Team.
            if (ClientTeamFlowState.ShouldSuppressLocalPlayerControl())
                return false;

            // [TITAN-ORBIT] Ship ToEntityArray during post–Join Team Instantiates Crash!!!
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            int localId = GetLocalNetworkId(ClientWorld);
            if (localId > 0)
            {
                using var query = em.CreateEntityQuery(typeof(ShipTag), typeof(GhostOwner));
                using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
                using var entities = query.ToEntityArray(Allocator.Temp);
                int newest = ShipGhostAge.IndexOfNewest(em, entities, owners, localId);
                if (newest >= 0)
                {
                    shipEntity = entities[newest];
                    return true;
                }
            }

            if (TryGetLocalOwnedShipEntity(em, out shipEntity) &&
                LocalShipEntitySeed.EntityMatchesLocalOwner(em, shipEntity))
                return true;

            using var tagged = em.CreateEntityQuery(typeof(LocalPlayerShipTag), typeof(ShipTag));
            if (tagged.CalculateEntityCount() == 1)
            {
                Entity taggedShip = tagged.GetSingletonEntity();
                if (LocalShipEntitySeed.EntityMatchesLocalOwner(em, taggedShip))
                {
                    shipEntity = taggedShip;
                    return true;
                }
            }

            using var connections = em.CreateEntityQuery(
                typeof(NetworkStreamConnection), typeof(NetworkStreamInGame), typeof(CommandTarget));
            using var targets = connections.ToComponentDataArray<CommandTarget>(Allocator.Temp);
            for (int i = 0; i < targets.Length; i++)
            {
                var target = targets[i].targetEntity;
                if (target == Entity.Null || !em.Exists(target) || !em.HasComponent<ShipTag>(target))
                    continue;
                if (!LocalShipEntitySeed.EntityMatchesLocalOwner(em, target))
                    continue;
                shipEntity = target;
                return true;
            }

            return false;
        }

        /// <summary>Reads <see cref="ShipState"/> from the ship pointed at by <see cref="CommandTarget"/>.</summary>
        static bool TryGetShipStateFromCommandTarget(EntityManager em, out ShipState state)
        {
            state = default;
            using var connections = em.CreateEntityQuery(
                typeof(NetworkStreamConnection), typeof(NetworkStreamInGame), typeof(CommandTarget));
            using var targets = connections.ToComponentDataArray<CommandTarget>(Allocator.Temp);
            for (int i = 0; i < targets.Length; i++)
            {
                var target = targets[i].targetEntity;
                if (target == Entity.Null || !em.Exists(target))
                    continue;
                if (!em.HasComponent<ShipTag>(target) || !em.HasComponent<ShipState>(target))
                    continue;
                state = em.GetComponentData<ShipState>(target);
                return true;
            }

            return false;
        }

        /// <summary>First ship matching marker component (tag or GhostOwnerIsLocal).</summary>
        static bool TryGetShipTransform(EntityManager em, ComponentType marker, out LocalTransform transform)
        {
            transform = default;
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;
            using var query = em.CreateEntityQuery(marker, typeof(ShipTag), typeof(LocalTransform));
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                if (marker == ComponentType.ReadOnly<GhostOwnerIsLocal>() &&
                    !em.IsComponentEnabled<GhostOwnerIsLocal>(entities[i]))
                    continue;

                transform = transforms[i];
                return true;
            }

            return false;
        }

        /// <summary>Ship pose lookup by replicated <see cref="GhostOwner.NetworkId"/>.</summary>
        static bool TryGetShipTransformByNetworkId(EntityManager em, int networkId, out LocalTransform transform)
        {
            transform = default;
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;
            using var query = em.CreateEntityQuery(typeof(ShipTag), typeof(GhostOwner), typeof(LocalTransform));
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using var entities = query.ToEntityArray(Allocator.Temp);
            int newest = ShipGhostAge.IndexOfNewest(em, entities, owners, networkId);
            if (newest >= 0)
            {
                transform = transforms[newest];
                return true;
            }

            return false;
        }

        /// <summary><see cref="ShipState"/> lookup by <see cref="GhostOwner.NetworkId"/>.</summary>
        static bool TryGetShipStateByNetworkId(EntityManager em, int networkId, out ShipState state)
        {
            state = default;
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;
            using var query = em.CreateEntityQuery(typeof(ShipTag), typeof(GhostOwner), typeof(ShipState));
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var states = query.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var entities = query.ToEntityArray(Allocator.Temp);
            int newest = ShipGhostAge.IndexOfNewest(em, entities, owners, networkId);
            if (newest >= 0)
            {
                state = states[newest];
                return true;
            }

            return false;
        }

        /// <summary><see cref="ShipOrbitState"/> lookup by <see cref="GhostOwner.NetworkId"/>.</summary>
        static bool TryGetShipOrbitStateByNetworkId(EntityManager em, int networkId, out ShipOrbitState orbitState)
        {
            orbitState = default;
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;
            using var query = em.CreateEntityQuery(typeof(ShipTag), typeof(GhostOwner), typeof(ShipOrbitState));
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var states = query.ToComponentDataArray<ShipOrbitState>(Allocator.Temp);
            using var entities = query.ToEntityArray(Allocator.Temp);
            int newest = ShipGhostAge.IndexOfNewest(em, entities, owners, networkId);
            if (newest >= 0)
            {
                orbitState = states[newest];
                return true;
            }

            return false;
        }

        /// <summary>Components a load sphere needs to decide ship-vs-planet. Filled once per hull per frame.</summary>
        struct PeopleLoadSnap
        {
            public ShipState State;
            public ShipInput Input;
            public ShipOrbitState Orbit;
            public ShipMoonDockState Dock;
            public LocalTransform Transform;
        }

        /// <summary>Frame the newest-hull index was built. -1 until the first troop flight asks.</summary>
        static int s_NewestShipFrame = -1;

        /// <summary>World the index belongs to. A host can read client and server worlds in one frame.</summary>
        static World s_NewestShipWorld;

        /// <summary>Newest ghost per <see cref="GhostOwner.NetworkId"/> for this frame.</summary>
        static readonly Dictionary<int, Entity> s_NewestShipById = new Dictionary<int, Entity>(16);

        /// <summary>Load-eligibility components already read this frame, keyed by network id.</summary>
        static readonly Dictionary<int, PeopleLoadSnap> s_PeopleLoadSnapById = new Dictionary<int, PeopleLoadSnap>(16);

        /// <summary>
        /// One ships-only scan per frame. Each in-flight load sphere used to call
        /// <c>CreateEntityQuery</c> and copy every hull (twice: steer, then return popup).
        /// That hitch starts as soon as orbit-ring loads spawn spheres.
        /// </summary>
        static void EnsureNewestShipIndex(EntityManager em)
        {
            World world = em.World;
            if (s_NewestShipFrame == Time.frameCount && s_NewestShipWorld == world)
                return;

            s_NewestShipFrame = Time.frameCount;
            s_NewestShipWorld = world;
            s_NewestShipById.Clear();
            s_PeopleLoadSnapById.Clear();

            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return;
            if (world == null || !world.IsCreated)
                return;

            using var query = em.CreateEntityQuery(typeof(ShipTag), typeof(GhostOwner));
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var entities = query.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < owners.Length; i++)
            {
                int id = owners[i].NetworkId;
                if (id == 0)
                    continue;
                if (s_NewestShipById.TryGetValue(id, out Entity incumbent) &&
                    !ShipGhostAge.IsNewerThan(em, entities[i], incumbent))
                    continue;
                s_NewestShipById[id] = entities[i];
            }
        }

        /// <summary>Newest hull for <paramref name="networkId"/> from this frame's one ship scan.</summary>
        static bool TryGetNewestShipThisFrame(EntityManager em, int networkId, out Entity ship)
        {
            ship = Entity.Null;
            if (networkId <= 0 || ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            EnsureNewestShipIndex(em);
            return s_NewestShipById.TryGetValue(networkId, out ship) && em.Exists(ship);
        }

        /// <summary>
        /// Bundles ship components needed for people-load eligibility. The hull list is
        /// scanned once per frame; each ship is read once and reused by every sphere.
        /// </summary>
        static bool TryGetShipPeopleLoadContext(
            EntityManager em,
            int networkId,
            out ShipState shipState,
            out ShipInput shipInput,
            out ShipOrbitState shipOrbit,
            out ShipMoonDockState moonDock,
            out LocalTransform shipTransform)
        {
            shipState = default;
            shipInput = default;
            shipOrbit = default;
            moonDock = default;
            shipTransform = default;

            if (!TryGetNewestShipThisFrame(em, networkId, out Entity ship))
                return false;

            if (s_PeopleLoadSnapById.TryGetValue(networkId, out PeopleLoadSnap cached))
            {
                shipState = cached.State;
                shipInput = cached.Input;
                shipOrbit = cached.Orbit;
                moonDock = cached.Dock;
                shipTransform = cached.Transform;
                return true;
            }

            if (!em.HasComponent<ShipState>(ship) ||
                !em.HasComponent<ShipInput>(ship) ||
                !em.HasComponent<ShipOrbitState>(ship) ||
                !em.HasComponent<ShipMoonDockState>(ship) ||
                !em.HasComponent<LocalTransform>(ship))
                return false;

            var snap = new PeopleLoadSnap
            {
                State = em.GetComponentData<ShipState>(ship),
                Input = em.GetComponentData<ShipInput>(ship),
                Orbit = em.GetComponentData<ShipOrbitState>(ship),
                Dock = em.GetComponentData<ShipMoonDockState>(ship),
                Transform = em.GetComponentData<LocalTransform>(ship),
            };
            s_PeopleLoadSnapById[networkId] = snap;
            shipState = snap.State;
            shipInput = snap.Input;
            shipOrbit = snap.Orbit;
            moonDock = snap.Dock;
            shipTransform = snap.Transform;
            return true;
        }

        static int s_LocalNetworkIdFrame = -1;
        static int s_LocalNetworkId = -1;
        static World s_LocalNetworkIdWorld;

        static World s_NetQueryWorld;
        static EntityQuery s_LocalNetworkIdQuery;
        static EntityQuery s_InGameQuery;
        static bool s_NetQueriesValid;

        static World s_HasNetworkIdQueryWorld;
        static EntityQuery s_HasNetworkIdQuery;
        static bool s_HasNetworkIdQueryValid;

        static bool TryGetCachedHasNetworkIdQuery(World world, out EntityQuery query)
        {
            query = default;
            if (world == null || !world.IsCreated)
                return false;

            if (s_HasNetworkIdQueryValid && s_HasNetworkIdQueryWorld == world && world.IsCreated)
            {
                query = s_HasNetworkIdQuery;
                return true;
            }

            DisposeHasNetworkIdQuery();
            s_HasNetworkIdQueryWorld = world;
            s_HasNetworkIdQuery = world.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<NetworkStreamConnection>(),
                ComponentType.ReadOnly<NetworkId>());
            s_HasNetworkIdQueryValid = true;
            query = s_HasNetworkIdQuery;
            return true;
        }

        static void DisposeHasNetworkIdQuery()
        {
            if (s_HasNetworkIdQueryValid && s_HasNetworkIdQueryWorld != null && s_HasNetworkIdQueryWorld.IsCreated)
                s_HasNetworkIdQuery.Dispose();

            s_HasNetworkIdQueryValid = false;
            s_HasNetworkIdQueryWorld = null;
        }

        /// <summary>First in-game connection's <see cref="NetworkId"/> on the client world.</summary>
        static int GetLocalNetworkId(World clientWorld)
        {
            if (clientWorld == null || !clientWorld.IsCreated)
                return -1;

            int frame = Time.frameCount;
            if (frame == s_LocalNetworkIdFrame && s_LocalNetworkIdWorld == clientWorld)
                return s_LocalNetworkId;

            s_LocalNetworkIdFrame = frame;
            s_LocalNetworkIdWorld = clientWorld;
            s_LocalNetworkId = -1;

            if (!TryGetCachedNetQueries(clientWorld, out var idQuery, out _))
                return -1;

            if (idQuery.IsEmptyIgnoreFilter)
                return -1;

            using var ids = idQuery.ToComponentDataArray<NetworkId>(Allocator.Temp);
            s_LocalNetworkId = ids.Length > 0 ? ids[0].Value : -1;
            return s_LocalNetworkId;
        }

        /// <summary>Whether any connection entity has <see cref="NetworkStreamInGame"/>.</summary>
        static bool HasNetworkStreamInGame(World world)
        {
            if (world == null || !world.IsCreated)
                return false;
            if (!TryGetCachedNetQueries(world, out _, out var inGameQuery))
                return false;
            return !inGameQuery.IsEmptyIgnoreFilter;
        }

        static bool TryGetCachedNetQueries(World world, out EntityQuery idQuery, out EntityQuery inGameQuery)
        {
            idQuery = default;
            inGameQuery = default;
            if (world == null || !world.IsCreated)
                return false;

            if (s_NetQueriesValid && s_NetQueryWorld == world && world.IsCreated)
            {
                idQuery = s_LocalNetworkIdQuery;
                inGameQuery = s_InGameQuery;
                return true;
            }

            DisposeNetQueries();
            s_NetQueryWorld = world;
            s_LocalNetworkIdQuery = world.EntityManager.CreateEntityQuery(
                typeof(NetworkStreamConnection), typeof(NetworkStreamInGame), typeof(NetworkId));
            s_InGameQuery = world.EntityManager.CreateEntityQuery(typeof(NetworkStreamInGame));
            s_NetQueriesValid = true;
            idQuery = s_LocalNetworkIdQuery;
            inGameQuery = s_InGameQuery;
            return true;
        }

        static void DisposeNetQueries()
        {
            if (s_NetQueriesValid && s_NetQueryWorld != null && s_NetQueryWorld.IsCreated)
            {
                s_LocalNetworkIdQuery.Dispose();
                s_InGameQuery.Dispose();
            }

            s_NetQueriesValid = false;
            s_NetQueryWorld = null;
        }

        /// <summary>Reads <see cref="MapStateSingleton.LoadingComplete"/> from a world.</summary>
        static bool TryGetMapLoadingComplete(World world, out bool loadingComplete)
        {
            loadingComplete = false;
            if (world == null || !world.IsCreated) return false;
            if (!world.EntityManager.CreateEntityQuery(typeof(MapStateSingleton)).TryGetSingleton<MapStateSingleton>(out var map))
                return false;
            loadingComplete = map.LoadingComplete;
            return true;
        }

        /// <summary>Remote LAN/MPPM/dedicated clients have no ServerWorld map singleton.</summary>
        static bool IsRemoteMapObserverClient()
        {
            if (IsLocalHost())
                return false;

            if (TitanOrbitSessionManager.IsDedicatedOnlineClient)
                return true;

            if (TitanOrbit.NetCode.TitanOrbitPlayModeUtility.IsMppmAdditionalEditorInstance())
                return true;

            // LAN client in main editor may still have a suspended ServerWorld from menu bootstrap.
            return ClientWorld != null && ClientWorld.IsCreated && IsNetworkInGame();
        }

        const float RemoteMapStableSeconds = 0.5f;
        const int RemoteMapMinAsteroids = 32;

        /// <summary>Cached expected spawn total for remote loading bar denominator.</summary>
        static int s_RemoteMapExpectedTotal = -1;
        /// <summary>Last observed replicated planet count — stability detection.</summary>
        static int s_RemoteMapPlanetCount = -1;
        /// <summary>Last observed replicated asteroid count — stability detection.</summary>
        static int s_RemoteMapAsteroidCount = -1;
        /// <summary>realtimeSinceStartup when body counts last changed — settle window before "complete".</summary>
        static float s_RemoteMapStableSince = -1f;
        /// <summary>Stays true after first successful <see cref="IsMapLoadingComplete"/> until session reset.</summary>
        static bool s_MapLoadingLatchedComplete;

        /// <summary>Seconds without a new planet or rock before <see cref="IsMapFullyBuilt"/> is true.</summary>
        const float MapTailQuietSeconds = 0.5f;

        /// <summary>Frames without a new planet or rock, checked together with the seconds.</summary>
        const int MapTailQuietFrames = 15;

        /// <summary>Latched answer of <see cref="IsMapFullyBuilt"/> for this session.</summary>
        static bool s_MapFullyBuilt;

        /// <summary>Highest planet + rock GameObject count seen since the map became ready.</summary>
        static int s_MapTailPeak = -1;

        /// <summary>Realtime when <see cref="s_MapTailPeak"/> last rose.</summary>
        static float s_MapTailSince;

        /// <summary>Unity frame when <see cref="s_MapTailPeak"/> last rose.</summary>
        static int s_MapTailFrame;

        /// <summary>
        /// Previous <see cref="IsNetworkInGame"/> sample — detects leave/enter so latches cannot
        /// survive a second Play or a reconnect without Domain Reload.
        /// </summary>
        static bool s_WasNetworkInGame;

        /// <summary>Last <see cref="ClientMapHydrateCache.LeaveGeneration"/> applied by <see cref="ConsumeSessionLeave"/>.</summary>
        static int s_SeenLeaveGeneration;

        /// <summary>
        /// Frames observed without <c>NetworkStreamInGame</c> while we still thought we were in-game.
        /// TearDown only after this many consecutive frames (debounce false gaps).
        /// </summary>
        static int s_NotInGameFrames;

        /// <summary>~0.5s at 60 FPS — long enough to ignore 1-frame connection query hiccups.</summary>
        const int LeaveSessionDebounceFrames = 30;

        /// <summary>Last known team count for lobby UI — avoids flicker when home ghosts briefly desync.</summary>
        static int s_LatchedActiveTeamCount;
        /// <summary>
        /// Loading-screen meta latch (team / diagnostics). Not used as a body-count bar numerator.
        /// </summary>
        static int s_LatchedLoadingTotalSteps;

        /// <summary>
        /// realtimeSinceStartup when the soft pre-meta crawl started for this in-game session.
        /// </summary>
        static float s_JoinLoadSmoothStart = -1f;

        /// <summary>Last proxy count while watching for a starve plateau (Pending bake missing).</summary>
        static int s_ProxyPlateauCount = -1;

        /// <summary>When proxy count last changed during the starve watch.</summary>
        static float s_ProxyPlateauSince = -1f;

        /// <summary>
        /// Seconds for the soft crawl before meta arrives (caps at ~12% so real proxy progress owns the bar).
        /// </summary>
        const float JoinLoadSmoothSeconds = 12f;

        /// <summary>Fraction of meta N that must exist as GameObject proxies before Join Team.</summary>
        const float MapProxyReadyRatio = 0.92f;

        /// <summary>
        /// If Instantiates finished but proxies never reach ready ratio (no Pending bake), dismiss after this.
        /// </summary>
        const float MapProxyStarveEscapeSeconds = 12f;

        /// <summary>
        /// Clears remote map heuristics when disconnecting, leaving in-game, or entering Play Mode.
        /// Also clears join-settle managed cache so <c>JoinSettleCompleted</c> cannot stick across Plays.
        /// </summary>
        static void ResetRemoteMapLoadTracking()
        {
            s_RemoteMapExpectedTotal = -1;
            s_RemoteMapPlanetCount = -1;
            s_RemoteMapAsteroidCount = -1;
            s_RemoteMapStableSince = -1f;
            s_MapLoadingLatchedComplete = false;
            ResetMapTail();
            s_LatchedActiveTeamCount = 0;
            s_LatchedLoadingTotalSteps = 0;
            s_JoinLoadSmoothStart = -1f;
            s_ProxyPlateauCount = -1;
            s_ProxyPlateauSince = -1f;
            // [TITAN-ORBIT] Drop latched MapSessionMetaRpc so the next join does not reuse old totals.
            MapSessionMetaCache.Clear();
            JoinWorldReadyCache.Clear();
            ClientJoinSettleCache.Clear();
            LocalShipEntitySeed.Clear();
            // Tear down hybrid GOs only on true leave-session — not a soft count reset.
            EcsWorldVisualizer.TearDownHybridProxiesForSessionEnd();
            GemClientEntityRegistry.Clear();
            ClientLocalGemSpawn.Clear();
            PlanetClientEntityRegistry.Clear();
            AsteroidClientEntityRegistry.Clear();
            ClientLocalAsteroidCombatSync.ClearPendingQueues();
            PlanetaryDefenseClientHealthSync.Clear();
            PlanetConnectionGraphCache.Clear();
            MatchAlertFeed.Clear();
            TeamObjectiveFeed.Clear();
            TruceFeed.Clear();
            ShipCommsHistory.ForgetPlaces();
            PlanetConnectionPresentationTriangles.Clear();
            s_PlanetStateByIdCache.Clear();
            s_PlanetPoseByIdCache.Clear();
            s_PlanetStateCacheFrame = -1;
            GemTractorBeamVisibilityTracker.Clear();
            PlayerNameRosterCache.Clear();
            CommsMuteList.Clear();
            PlayerNameRpcClient.ResetSession();
            SessionPlayerIdRpcClient.ResetSession();
            SessionShipOfferCache.Clear();
            ShipAccentColorsRpcClient.ResetSession();
        }

        /// <summary>
        /// Remote clients never learn the true spawn queue length; keep a fixed denominator for the loading bar.
        /// Refines once replicated home planets reveal team count.
        /// </summary>
        static int ResolveRemoteMapExpectedTotal(int homeCount)
        {
            if (homeCount > 0)
            {
                s_RemoteMapExpectedTotal = EstimateExpectedRemoteMapBodies(homeCount);
                return s_RemoteMapExpectedTotal;
            }

            return s_RemoteMapExpectedTotal > 0 ? s_RemoteMapExpectedTotal : EstimateMapSpawnStepsFromSettings(0);
        }

        /// <summary>Reads neutral + asteroid midpoint from <see cref="MapGenerationSettingsCache"/>.</summary>
        static int EstimateMapSpawnStepsFromSettings(int homeCount)
        {
            if (MapGenerationSettingsCache.Settings != null)
            {
                var s = MapGenerationSettingsCache.Settings;
                int neutrals = (s.minNeutralPlanets + s.maxNeutralPlanets + 1) / 2;
                int asteroids = (s.asteroidsAtMinMapSize + s.asteroidsAtMaxMapSize + 1) / 2;
                if (homeCount > 0)
                    return homeCount + neutrals + asteroids;

                int teams = (s.minTeamsPerMatch + s.maxTeamsPerMatch + 1) / 2;
                return teams + neutrals + asteroids;
            }

            return homeCount > 0 ? homeCount + 12 + 666 : 678;
        }

        /// <summary>Counts replicated home/planet/asteroid ghosts on the client world.</summary>
        static bool TryGetReplicatedMapBodyCounts(World client, out int homeCount, out int planetCount, out int asteroidCount)
        {
            homeCount = 0;
            planetCount = 0;
            asteroidCount = 0;
            if (client == null || !client.IsCreated)
                return false;

            var em = client.EntityManager;
            homeCount = CountReplicatedHomePlanets(em);
            // --- Instantiated ghosts only ---
            // [NETCODE] Exclude PendingSpawnPlaceholder so the loading bar tracks real Instantiates
            // (1/frame), not CreateEntity placeholders that have no hull / visuals yet.
            using var planets = em.CreateEntityQuery(
                ComponentType.ReadOnly<PlanetState>(),
                ComponentType.ReadOnly<PlanetTag>(),
                ComponentType.Exclude<PendingSpawnPlaceholder>());
            using var asteroids = em.CreateEntityQuery(
                ComponentType.ReadOnly<AsteroidState>(),
                ComponentType.Exclude<PendingSpawnPlaceholder>());
            planetCount = planets.CalculateEntityCount();
            asteroidCount = asteroids.CalculateEntityCount();
            return homeCount > 0 || planetCount > 0 || asteroidCount > 0;
        }

        /// <summary>Expected total bodies from layout buffer or map settings given home planet count.</summary>
        static int EstimateExpectedRemoteMapBodies(int homeCount)
        {
            if (homeCount <= 0)
                return 0;

            if (ClientWorld != null && ClientWorld.IsCreated &&
                ClientWorld.EntityManager.CreateEntityQuery(typeof(MapLayoutEntryElement))
                    .TryGetSingletonBuffer<MapLayoutEntryElement>(out var layout) &&
                layout.Length > 0)
                return layout.Length;

            return EstimateMapSpawnStepsFromSettings(homeCount);
        }

        /// <summary>
        /// [LEGACY] Ghost body-count progress — not used by the loading UI.
        /// Prefer <see cref="TryGetJoinLoadProgress"/>. Do not call from join UI on Windows
        /// (asteroid <c>CalculateEntityCount</c> gathers are crash-adjacent).
        /// </summary>
        static bool TryReadReplicatedMapLoadProgress(
            World client,
            out int completedSteps,
            out int totalSteps,
            out bool loadingComplete,
            out float progress)
        {
            completedSteps = 0;
            totalSteps = 0;
            loadingComplete = false;
            progress = 0f;

            if (!TryGetReplicatedMapBodyCounts(client, out int homes, out int planets, out int asteroids))
                return false;

            completedSteps = planets + asteroids;
            totalSteps = ResolveRemoteMapExpectedTotal(homes);

            progress = Mathf.Clamp01((float)completedSteps / totalSteps);
            loadingComplete = TryGetReplicatedMapLoadComplete(client);
            return true;
        }

        /// <summary>
        /// Remote clients: dismiss loading when enough planet/asteroid GameObject proxies exist
        /// (meta N). Settling idle is <b>not</b> required — distance-importance Instantiates can
        /// trickle forever and used to leave Join Team unreachable at 314/315.
        /// </summary>
        static bool TryGetReplicatedMapLoadComplete(World _)
        {
            // --- GO map build (safe Dictionary count — no asteroid ToEntityArray) ---
            // [TITAN-ORBIT] Proxy-ready alone unlocks Join Team; Settling exit is paired via
            // ClientJoinSettleCache.MapProxyBuildReady in the join gate.
            return TryGetMapProxyBuildComplete();
        }

        /// <summary>
        /// True when hybrid planet/asteroid proxies are near the server meta total.
        /// Uses <see cref="EcsWorldVisualizer.MapLoadingProxyCount"/> only — never scans ECS bodies.
        /// <para>
        /// [TITAN-ORBIT] Does <b>not</b> require Settling OFF. GhostSpawn can keep Instantiates
        /// trickling after the GO map is ready; blocking on Settling hung Local Host / Relay at
        /// N-1/N. Still never completes at 0 proxies (Crash!!! 2026-07-19).
        /// </para>
        /// </summary>
        static bool TryGetMapProxyBuildComplete()
        {
            bool proxyReady = IsMapProxyCountReady(out int proxies, out int total, out int readyAt);
            // --- Mirror for ECS join gate (cannot reference this Game assembly) ---
            ClientJoinSettleCache.SetMapProxyBuildReady(proxyReady);
            JoinWorldReadyCache.SetMoonProxyCount(PlanetGemMoonVisualRegistry.BuiltCount);

            if (proxyReady)
            {
                s_ProxyPlateauSince = -1f;
                return true;
            }

            // --- Do NOT starve-escape to Join Team at 0 proxies ---
            // Player.log 2026-07-19: plateau 0/768 → dismiss → TeamChoice → Crash!!!.
            // MapBodyHybridVisualInstantiateHook queues SpawnRequest per Instantiates so proxies
            // should climb. If they stay at 0, keep the loading screen (safer than crashing).
            if (total > 0 &&
                ClientJoinSettleCache.JoinSettleCompleted &&
                TitanOrbitJoinLoadCounters.InstantiatesSession >= readyAt &&
                proxies == 0 &&
                s_ProxyPlateauSince < 0f)
            {
                s_ProxyPlateauSince = Time.realtimeSinceStartup;
                Debug.LogWarning(
                    "[MapLoad] Proxy count still 0/" + total +
                    " after Instantiates settle — keeping loading screen. " +
                    "Check TO_GhostSpawn_v16 hook + MapBodyHybridVisualSpawnRequest drain.");
            }

            return false;
        }

        /// <summary>
        /// Proxy / meta gate for Join Team (and Settling exit). Independent of Settling idle.
        /// </summary>
        /// <param name="proxies">Current planet+asteroid GameObject proxy count.</param>
        /// <param name="total">Latched meta denominator (0 if unknown).</param>
        /// <param name="readyAt">ceil(total * 0.92), or 0 when total is unknown.</param>
        /// <returns>True when proxies &gt;= readyAt and min in-game frames have elapsed.</returns>
        public static bool IsMapProxyCountReady(out int proxies, out int total, out int readyAt)
        {
            proxies = EcsWorldVisualizer.MapLoadingProxyCount;
            total = ResolveMapLoadingDenominator();
            readyAt = total > 0 ? Mathf.Max(1, Mathf.CeilToInt(total * MapProxyReadyRatio)) : 0;

            if (total <= 0 || readyAt <= 0 || proxies < readyAt)
                return false;

            // --- Guard Local Host early complete before GhostSpawn has run ---
            // [TITAN-ORBIT] Min frames blocks "meta N + stale static proxies" false complete.
            // InstantiatesSession/proxies climbing already imply GhostSpawn started; min frames
            // still required so Join Team does not flash before the settle window opens.
            if (ClientJoinSettleCache.InGameFrames <
                TitanOrbitClientJoinTransformGateSystem.MinInGameFramesBeforeExit)
                return false;

            return true;
        }

        /// <summary>
        /// In-bar join status: a few words for the current phase, plus counts when we have them.
        /// Honest — never “looks busy” while waiting. No ECS asteroid gathers.
        /// </summary>
        public static string GetJoinLoadStatusLabel()
        {
            if (IsMapLoadingComplete())
                return "Ready";

            if (!ClientMapHydrateCache.HasFullRecipe)
                return "Syncing with server";
            if (ClientMapHydrateCache.WaitingForPrefabs)
                return "Loading map prefabs";
            if (!ClientMapHydrateCache.HydrateStarted)
                return "Preparing map";
            if (!ClientMapHydrateCache.IsComplete)
            {
                if (ClientMapHydrateCache.ExpectedBodies > 0)
                    return "Loading asteroids  " + ClientMapHydrateCache.BuiltBodies +
                           " / " + ClientMapHydrateCache.ExpectedBodies;
                return "Loading asteroids";
            }

            if (!JoinWorldReadyCache.OccupancyApplied)
                return JoinWorldReadyCache.OccupancyReceived
                    ? "Applying occupancy"
                    : "Syncing with server";
            if (JoinWorldReadyCache.InGameRealtime < 0f)
                return "Syncing with server";

            if (!JoinWorldReadyCache.PlanetsReady)
            {
                int expect = Mathf.Max(JoinWorldReadyCache.ExpectedPlanets, 0);
                if (expect > 0)
                    return "Loading planets  " + JoinWorldReadyCache.ReceivedPlanets + " / " + expect;
                return "Loading planets";
            }

            if (!JoinWorldReadyCache.MoonsReady)
            {
                int moonTarget = JoinWorldReadyCache.MoonReadyTarget;
                if (moonTarget > 0)
                    return "Loading moons  " + JoinWorldReadyCache.ReceivedMoonProxies +
                           " / " + moonTarget;
                return "Loading moons";
            }

            // ShipsReady stays true: off-screen AI hulls are not in the join snapshot.
            if (!JoinWorldReadyCache.ShipsReady)
            {
                if (JoinWorldReadyCache.ExpectedShips > 0)
                    return "Loading ships  " + JoinWorldReadyCache.ReceivedShips +
                           " / " + JoinWorldReadyCache.ExpectedShips;
                return "Loading ships";
            }

            if (!JoinWorldReadyCache.GhostCatchUpReady)
                return "Syncing with server";

            int total = ResolveMapLoadingDenominator();
            int proxies = EcsWorldVisualizer.MapLoadingProxyCount;
            if (total > 0)
                return "Loading map visuals  " + proxies + " / " + total;
            return "Loading map visuals";
        }

        /// <summary>
        /// Short stuck-load hint for the loading status line (no ECS asteroid gathers).
        /// Honest labels — empty fill plus this text means we are waiting, not secretly loading.
        /// </summary>
        public static string GetMapLoadStuckHint()
        {
            if (IsMapLoadingComplete())
                return string.Empty;

            // --- Recipe / hydrate (pre-InGame is the 8% crawl) ---
            if (!ClientMapHydrateCache.HasFullRecipe)
                return ClientMapHydrateCache.GetWorldBarStatusLabel();

            if (!ClientMapHydrateCache.IsComplete)
                return ClientMapHydrateCache.GetWorldBarStatusLabel();

            return JoinWorldReadyCache.GetStatusLabel();
        }

        /// <summary>Length of ghost-replicated map layout buffer on the client (0 until finalize).</summary>
        static bool TryGetReplicatedLayoutEntryCount(World client, out int count)
        {
            count = 0;
            if (client == null || !client.IsCreated)
                return false;

            if (!client.EntityManager.CreateEntityQuery(typeof(MapLayoutEntryElement))
                    .TryGetSingletonBuffer<MapLayoutEntryElement>(out var layout))
                return false;

            count = layout.Length;
            return count > 0;
        }

        /// <summary>True when replicated planet/ship ghosts indicate the client has enough world state for lobby UI.</summary>
        public static bool HasClientReplicatedMapContent()
        {
            return ClientWorld != null && ClientWorld.IsCreated && HasReplicatedMapWorldContent(ClientWorld);
        }

        /// <summary>True when enough planet/asteroid ghosts have streamed and counts stabilized.</summary>
        static bool HasReplicatedMapWorldContent(World client)
        {
            var em = client.EntityManager;
            using var planets = em.CreateEntityQuery(typeof(PlanetState));
            if (planets.CalculateEntityCount() >= 3)
                return true;

            // Host picked a team — at least one ship ghost means the match is live.
            using var ships = em.CreateEntityQuery(typeof(ShipTag));
            return ships.CalculateEntityCount() > 0;
        }

        // --- Team / match queries ---

        /// <summary>
        /// One Join Team panel's live numbers: roster, worlds, gem banks, crew, and team score.
        /// Filled by <see cref="FillJoinTeamSlotStats"/> for <see cref="JoinTeamPanelStatsBinder"/>.
        /// Client UI only — these fields are a snapshot of ghosts, not a second sim.
        /// </summary>
        public struct JoinTeamSlotStats
        {
            /// <summary>Players currently assigned to this team (ships / TeamStateSingleton).</summary>
            public int PlayerCount;

            /// <summary>Per-team cap from bootstrap (typically 20).</summary>
            public int MaxPlayers;

            /// <summary>Home planet level (0 if that home ghost has not been read yet).</summary>
            public int HomeLevel;

            /// <summary>
            /// Home planet gem bar (<see cref="PlanetState.CurrentGems"/>). Kept so callers can
            /// still show the spawn world alone; the panel sums <see cref="TeamGems"/> instead.
            /// </summary>
            public float HomeGems;

            /// <summary>Home planet gem capacity at <see cref="HomeLevel"/>.</summary>
            public float HomeMaxGems;

            /// <summary>Worlds this team owns right now (home + captured). Neutrals are not included.</summary>
            public int PlanetCount;

            /// <summary>
            /// Worlds that can be owned this match (homes + neutrals). Same number on every slot
            /// so each card can show "4/18" instead of a bare owned count.
            /// </summary>
            public int CapturableWorldCount;

            /// <summary>
            /// Sum of <see cref="PlanetState.CurrentGems"/> on worlds this team owns.
            /// This is the live gem bars on the map, not lifetime deposits (those are inside
            /// <see cref="TeamScore"/>).
            /// </summary>
            public float TeamGems;

            /// <summary>Sum of gem-bar caps for the same owned worlds.</summary>
            public float TeamMaxGems;

            /// <summary>Sum of <see cref="PlanetState.Population"/> on worlds this team owns.</summary>
            public int TeamPopulation;

            /// <summary>
            /// Sum of every member's match score (gems×2 + troops×5, plus half a victim's score on each kill).
            /// Dead hulls still count. Meaningful only when <see cref="TeamScoreKnown"/> is true.
            /// </summary>
            public int TeamScore;

            /// <summary>
            /// True after this refresh actually read ship ghosts. False while the join-settle
            /// ship-query gate is closed — the card should show a dash, not a fake zero.
            /// </summary>
            public bool TeamScoreKnown;

            /// <summary>Multi-line player list for the panel, or "No players".</summary>
            public string PlayersLabel;
        }

        /// <summary>
        /// [TITAN-ORBIT] Bootstrap default when <see cref="TeamStateSingleton.MaxPlayersPerTeam"/>
        /// is missing on the client (that field is not a GhostField). Prefer the live
        /// <see cref="MapGenerationSettings"/> asset so Join Team matches the server cap.
        /// </summary>
        static int ResolveDefaultMaxPlayersPerTeam()
        {
            var settings = MapGenerationSettingsCache.Settings;
            if (settings != null && settings.maxPlayersPerTeam > 0)
                return settings.maxPlayersPerTeam;
            return MapGenerationSettings.DefaultMaxPlayersPerTeam;
        }

        /// <summary>Per-slot StringBuilders reused across Join Team refreshes (TeamA…E).</summary>
        static readonly System.Text.StringBuilder[] s_JoinTeamLabelBuilders =
        {
            new System.Text.StringBuilder(32),
            new System.Text.StringBuilder(32),
            new System.Text.StringBuilder(32),
            new System.Text.StringBuilder(32),
            new System.Text.StringBuilder(32),
        };

        /// <summary>Per-slot ship counts for the current Join Team ship pass.</summary>
        static readonly int[] s_JoinTeamShipCounts = new int[5];

        /// <summary>
        /// Per-slot combined scores for the current Join Team ship pass.
        /// Ghosted <see cref="ShipMatchStats.Score"/>, same total the in-game leaderboard shows.
        /// </summary>
        static readonly int[] s_JoinTeamScores = new int[5];

        /// <summary>Team roster singleton — prefers ServerWorld on host, else ClientWorld.</summary>
        public static TeamStateSingleton GetTeamState()
        {
            if (ServerWorld != null && ServerWorld.IsCreated)
            {
                var serverQuery = ServerWorld.EntityManager.CreateEntityQuery(typeof(TeamStateSingleton));
                if (serverQuery.TryGetSingleton<TeamStateSingleton>(out var serverTeam))
                    return serverTeam;
            }

            if (ClientWorld != null && ClientWorld.IsCreated)
            {
                var clientQuery = ClientWorld.EntityManager.CreateEntityQuery(typeof(TeamStateSingleton));
                if (clientQuery.TryGetSingleton<TeamStateSingleton>(out var clientTeam))
                    return clientTeam;
            }

            return default;
        }

        /// <summary>
        /// Fills Join Team panel stats for active slots A… (one planet-cache pass + one ship pass).
        /// Planet reads use the per-frame planet cache (registry while a ghost-spawn backlog is
        /// open — never an extra map-body gather). Ship listing skips while
        /// <see cref="ClientJoinSettleCache.ShouldSkipShipEntityQueries"/> is true.
        /// </summary>
        /// <param name="into">Length ≥ active team count; index 0 = TeamA.</param>
        /// <param name="activeTeamCount">How many team panels are live this match (2–5).</param>
        public static void FillJoinTeamSlotStats(JoinTeamSlotStats[] into, int activeTeamCount)
        {
            // --- Guard ---
            if (into == null || activeTeamCount <= 0)
                return;

            int slots = math.min(activeTeamCount, into.Length);
            slots = math.min(slots, 5);

            // --- Roster cap + singleton counts ---
            // [NETCODE] TeamACount… are GhostFields when the singleton replicates; MaxPlayersPerTeam
            // is server-local — Local Host reads it; dedicated clients use MapGenerationSettings.
            var teamState = GetTeamState();
            int maxPlayers = teamState.MaxPlayersPerTeam > 0
                ? teamState.MaxPlayersPerTeam
                : ResolveDefaultMaxPlayersPerTeam();

            for (int i = 0; i < slots; i++)
            {
                TeamId team = (TeamId)(i + 1);
                into[i] = new JoinTeamSlotStats
                {
                    MaxPlayers = maxPlayers,
                    PlayerCount = GetTeamRosterCountFromSingleton(teamState, team),
                    PlayersLabel = "No players",
                };
            }

            // --- Worlds, gem bars, and crew from the planet cache ---
            // [TITAN-ORBIT] One pass over every replicated world. Ownership uses the capture
            // RPC override on dedicated clients so a planet ghost that is still rate-limited
            // does not keep the card on the old owner. Local Host reads the server world,
            // which is already authoritative — do not apply the client override there.
            EnsurePlanetStateCacheForFrame();
            bool applyClientOwnershipOverride = !IsLocalHost();
            int seenWorlds = 0;
            foreach (var pair in s_PlanetStateByIdCache)
            {
                PlanetState planet = pair.Value;
                if (planet.PlanetId == 0)
                    continue;

                seenWorlds++;
                TeamId owner = ResolveJoinTeamPlanetOwner(planet, applyClientOwnershipOverride);
                int index = (int)owner - 1; // TeamA → 0. None (−1) stays in the unowned remainder.
                if (index < 0 || index >= slots)
                    continue;

                // --- This team's live slice of the map ---
                into[index].PlanetCount++;
                into[index].TeamGems += math.max(0f, planet.CurrentGems);
                into[index].TeamMaxGems += GetPlanetLevelGemCap(planet.PlanetId, planet.PlanetLevel);
                int crew = planet.Population;
                if (!IsLocalHost())
                {
                    PlanetConnectionGraphCache.ResolveDisplayedLinkCrew(
                        planet.PlanetId, crew, 0f, out crew, out _);
                }

                into[index].TeamPopulation += math.max(0, crew);

                if (!planet.IsHomePlanet)
                    continue;

                // [TITAN-ORBIT] Homes start at level ≥ 1; show 0 only when no home was found.
                into[index].HomeLevel = math.max(1, planet.PlanetLevel);
                into[index].HomeGems = math.max(0f, planet.CurrentGems);
                into[index].HomeMaxGems = GetPlanetLevelGemCap(planet.PlanetId, planet.PlanetLevel);
            }

            // Same denominator on every card: "4/18 WORLDS".
            int capturable = ResolveCapturableWorldCount(seenWorlds);
            for (int i = 0; i < slots; i++)
                into[i].CapturableWorldCount = capturable;

            // --- One ship pass for all slots (names, roster fallback, team score) ---
            TryEnrichAllJoinTeamStatsFromShips(into, slots);

            for (int i = 0; i < slots; i++)
            {
                if (into[i].PlayerCount <= 0)
                {
                    into[i].PlayersLabel = "No players";
                    continue;
                }

                if (string.IsNullOrEmpty(into[i].PlayersLabel) || into[i].PlayersLabel == "No players")
                {
                    into[i].PlayersLabel = into[i].PlayerCount == 1
                        ? "1 player"
                        : into[i].PlayerCount + " players";
                }
            }
        }

        /// <summary>
        /// Who owns this world for the Join Team card.
        /// Dedicated clients prefer <see cref="PlanetConnectionGraphCache.ResolveClientOwnership"/>
        /// so a capture RPC paints the card before the rate-limited planet ghost catches up.
        /// </summary>
        static TeamId ResolveJoinTeamPlanetOwner(in PlanetState planet, bool applyClientOwnershipOverride)
        {
            if (!applyClientOwnershipOverride || planet.PlanetId == 0)
                return planet.Ownership;

            return PlanetConnectionGraphCache.ResolveClientOwnership(planet.PlanetId, planet.Ownership);
        }

        /// <summary>
        /// How many worlds can be owned this match. Prefers the live ghost count we just walked,
        /// then the session recipe (homes + neutrals) so the "4/18" denominator stays full
        /// before every planet ghost has arrived.
        /// </summary>
        static int ResolveCapturableWorldCount(int seenWorlds)
        {
            int metaTotal = 0;
            if (MapSessionMetaCache.LivePlanetCount > 0)
                metaTotal = MapSessionMetaCache.LivePlanetCount;
            else if (MapSessionMetaCache.TeamCount > 0 || MapSessionMetaCache.NeutralPlanetCount > 0)
            {
                metaTotal = math.max(0, MapSessionMetaCache.TeamCount)
                            + math.max(0, MapSessionMetaCache.NeutralPlanetCount);
            }

            return math.max(seenWorlds, metaTotal);
        }

        /// <summary>Reads TeamACount…TeamECount from the roster singleton.</summary>
        static int GetTeamRosterCountFromSingleton(in TeamStateSingleton teamState, TeamId team)
        {
            switch (team)
            {
                case TeamId.TeamA: return math.max(0, teamState.TeamACount);
                case TeamId.TeamB: return math.max(0, teamState.TeamBCount);
                case TeamId.TeamC: return math.max(0, teamState.TeamCCount);
                case TeamId.TeamD: return math.max(0, teamState.TeamDCount);
                case TeamId.TeamE: return math.max(0, teamState.TeamECount);
                default: return 0;
            }
        }

        /// <summary>
        /// One ship query for all Join Team slots: builds name lists, bumps PlayerCount when
        /// live ships outnumber <see cref="TeamStateSingleton"/>, and sums team score.
        /// Skips during Settling / GhostSpawnBacklog / TeamChoice hold — a ship
        /// <c>ToComponentDataArray</c> in that window is the Join Team Crash!!!.
        /// </summary>
        static void TryEnrichAllJoinTeamStatsFromShips(JoinTeamSlotStats[] into, int slots)
        {
            // [TITAN-ORBIT] Join Team Crash!!! — never ship WithEntityAccess / ToEntityArray while backlog.
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return;

            // Prefer ServerWorld on Local Host (authoritative roster); else ClientWorld ghosts.
            World world = null;
            if (IsLocalHost() && ServerWorld != null && ServerWorld.IsCreated)
                world = ServerWorld;
            else if (ClientWorld != null && ClientWorld.IsCreated)
                world = ClientWorld;
            if (world == null || !world.IsCreated)
                return;

            var em = world.EntityManager;
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<ShipMatchStats>(),
                ComponentType.ReadOnly<GhostOwner>());
            if (query.IsEmptyIgnoreFilter)
            {
                // No hulls in the match yet — score really is zero, not "still syncing".
                for (int i = 0; i < slots; i++)
                    into[i].TeamScoreKnown = true;
                return;
            }

            using var ships = query.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var matchStats = query.ToComponentDataArray<ShipMatchStats>(Allocator.Temp);
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);

            // --- Name lookup once per refresh ---
            // [TITAN-ORBIT] Merge the server/client name buffer into PlayerNameRosterCache, then
            // overlay the local Main Menu name so Join Team lists never wait on the RPC round-trip.
            MergePlayerNamesFromWorld(em);
            OverlayLocalPlayerDisplayName();

            for (int i = 0; i < slots; i++)
            {
                s_JoinTeamLabelBuilders[i].Clear();
                s_JoinTeamShipCounts[i] = 0;
                s_JoinTeamScores[i] = 0;
            }

            for (int i = 0; i < ships.Length; i++)
            {
                // Still choosing a team — not on a roster and not in the score.
                if (ships[i].AwaitingTeamSelection)
                    continue;

                int index = (int)ships[i].Team - 1;
                if (index < 0 || index >= slots)
                    continue;

                // Dead hulls stay in the sum — same rule as the in-game leaderboard.
                s_JoinTeamScores[index] += math.max(0, matchStats[i].Score);

                string label = ResolveJoinTeamPlayerLabel(owners[i].NetworkId);
                if (string.IsNullOrEmpty(label))
                    continue;

                if (s_JoinTeamShipCounts[index] > 0)
                    s_JoinTeamLabelBuilders[index].Append('\n');
                s_JoinTeamLabelBuilders[index].Append(label);
                s_JoinTeamShipCounts[index]++;
            }

            for (int i = 0; i < slots; i++)
            {
                into[i].TeamScore = s_JoinTeamScores[i];
                into[i].TeamScoreKnown = true;
                if (s_JoinTeamShipCounts[i] > into[i].PlayerCount)
                    into[i].PlayerCount = s_JoinTeamShipCounts[i];
                if (s_JoinTeamShipCounts[i] > 0)
                    into[i].PlayersLabel = s_JoinTeamLabelBuilders[i].ToString();
            }
        }

        /// <summary>
        /// Copies <see cref="PlayerNameElement"/> rows from a world into <see cref="PlayerNameRosterCache"/>.
        /// Does not clear existing cache entries — late announce RPCs stay until session reset.
        /// </summary>
        /// <param name="em">ServerWorld (Local Host) or ClientWorld EntityManager.</param>
        static void MergePlayerNamesFromWorld(EntityManager em)
        {
            // --- Singleton buffer only (no ship gather) ---
            // [NETCODE] PlayerNameElement lives on the match singleton. Dedicated ClientWorld
            // usually has no copy — then this no-ops and the announce RPC cache is the source.
            using var nameQuery = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerNameElement>());
            if (nameQuery.IsEmptyIgnoreFilter)
                return;

            var entity = nameQuery.GetSingletonEntity();
            if (!em.HasBuffer<PlayerNameElement>(entity))
                return;

            var buffer = em.GetBuffer<PlayerNameElement>(entity);
            for (int i = 0; i < buffer.Length; i++)
            {
                string name = buffer[i].DisplayName.ToString();
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                PlayerNameRosterCache.Upsert(buffer[i].NetworkId, name, buffer[i].BadgeId);
            }
        }

        /// <summary>
        /// Forces the local Main Menu name onto this client's NetworkId so the owner plate
        /// never shows "Player {id}" while the SetPlayerName RPC is in flight.
        /// </summary>
        static void OverlayLocalPlayerDisplayName()
        {
            int localId = GetLocalNetworkId();
            if (localId <= 0)
                return;
            PlayerNameRosterCache.Upsert(localId, LocalPlayerDisplayName.Get(), LocalPlayerBadge.Get());
        }

        /// <summary>
        /// Resolves a display name from the roster cache; otherwise "Player {networkId}".
        /// </summary>
        static string ResolveJoinTeamPlayerLabel(int networkId) =>
            GetCachedPlayerDisplayName(networkId);

        /// <summary>
        /// Reloads names into <see cref="PlayerNameRosterCache"/> for scoreboards / HUD.
        /// Safe on the client — reads a singleton buffer only; never walks ship or map-body entities.
        /// Call once at the start of a leaderboard refresh, then use <see cref="GetCachedPlayerDisplayName"/>.
        /// </summary>
        public static void RefreshPlayerDisplayNameCache()
        {
            // --- Prefer ServerWorld on Local Host (authoritative roster); else ClientWorld ---
            // [NETCODE] PlayerNameElement is not ghosted. Dedicated clients fill the cache from
            // PlayerNameAnnounceRpc; Local Host can read the server buffer directly.
            World world = null;
            if (IsLocalHost() && ServerWorld != null && ServerWorld.IsCreated)
                world = ServerWorld;
            else if (ClientWorld != null && ClientWorld.IsCreated)
                world = ClientWorld;
            else if (ServerWorld != null && ServerWorld.IsCreated)
                world = ServerWorld;

            if (world != null && world.IsCreated)
                MergePlayerNamesFromWorld(world.EntityManager);

            OverlayLocalPlayerDisplayName();
        }

        /// <summary>
        /// Display name from <see cref="PlayerNameRosterCache"/> (announce RPC + local overlay).
        /// Falls back to "Player {networkId}" when this id has not published a name yet.
        /// </summary>
        /// <param name="networkId">GhostOwner.NetworkId for the ship / connection.</param>
        /// <returns>Cached custom name, or a stable fallback label.</returns>
        public static string GetCachedPlayerDisplayName(int networkId)
        {
            if (networkId <= 0)
                return "Player";

            // Synthetic bot ids are not in the player-name roster.
            if (BotShipIds.IsBot(networkId))
                return GameNames.GetNameForAI((ulong)networkId);

            if (PlayerNameRosterCache.TryGet(networkId, out string name))
                return name;

            // --- Last-chance local overlay ---
            // Refresh may not have run this frame (first nameplate paint after Join Team).
            if (networkId == GetLocalNetworkId())
                return LocalPlayerDisplayName.Get();

            return "Player " + networkId;
        }

        /// <summary>
        /// Profile badge id from <see cref="PlayerNameRosterCache"/> (announce RPC + local overlay).
        /// Falls back to the Main Menu pick for the local player, or 0 (none) for remotes.
        /// </summary>
        public static int GetCachedPlayerBadgeId(int networkId)
        {
            if (networkId <= 0)
                return PlayerBadgeIdUtil.None;

            if (PlayerNameRosterCache.TryGetBadgeId(networkId, out int badgeId))
                return badgeId;

            if (networkId == GetLocalNetworkId())
                return LocalPlayerBadge.Get();

            return PlayerBadgeIdUtil.None;
        }

        /// <summary>Number of teams in this match (from home planets, then server team state).</summary>
        public static bool TryGetActiveTeamCount(out int activeTeamCount)
        {
            activeTeamCount = 0;

            // [TITAN-ORBIT] Latch team count once discovered so Join Team UI does not bounce to "Preparing teams...".
            if (s_LatchedActiveTeamCount > 0)
            {
                activeTeamCount = s_LatchedActiveTeamCount;
                return true;
            }

            // --- MapSessionMetaRpc (dedicated clients — no ServerWorld, no gather) ---
            // [TITAN-ORBIT] Prefer this before home-planet queries (those ToComponentDataArray paths
            // are unsafe under TransformQuarantine and often return 0 while meta already has TeamCount).
            if (MapSessionMetaCache.HasMeta && MapSessionMetaCache.TeamCount > 0)
            {
                activeTeamCount = MapSessionMetaCache.TeamCount;
                return LatchActiveTeamCount(activeTeamCount);
            }

            if (ServerWorld != null && ServerWorld.IsCreated)
            {
                using var homes = ServerWorld.EntityManager.CreateEntityQuery(typeof(HomePlanetTag));
                int homeCount = homes.CalculateEntityCount();
                if (homeCount > 0)
                {
                    activeTeamCount = homeCount;
                    return LatchActiveTeamCount(activeTeamCount);
                }

                if (ServerWorld.EntityManager.CreateEntityQuery(typeof(TeamStateSingleton))
                        .TryGetSingleton<TeamStateSingleton>(out var serverTeam) &&
                    serverTeam.ActiveTeamCount > 0)
                {
                    activeTeamCount = serverTeam.ActiveTeamCount;
                    return LatchActiveTeamCount(activeTeamCount);
                }
            }

            var world = GetLocalPlayerShipWorld();
            if (world != null && world.IsCreated)
            {
                int replicatedHomeCount = CountReplicatedHomePlanets(world.EntityManager);
                if (replicatedHomeCount > 0)
                {
                    activeTeamCount = replicatedHomeCount;
                    return LatchActiveTeamCount(activeTeamCount);
                }
            }

            if (!IsMapLoadingComplete())
                return false;

            var teamState = GetTeamState();
            if (teamState.ActiveTeamCount > 0)
            {
                activeTeamCount = teamState.ActiveTeamCount;
                return LatchActiveTeamCount(activeTeamCount);
            }

            return false;
        }

        /// <summary>Stores the first non-zero team count for the current in-game session.</summary>
        static bool LatchActiveTeamCount(int count)
        {
            if (count > 0)
                s_LatchedActiveTeamCount = count;
            return count > 0;
        }

        /// <summary>Counts home planets with <see cref="PlanetState.IsHomePlanet"/> in replicated state.</summary>
        static int CountReplicatedHomePlanets(EntityManager em)
        {
            // [TITAN-ORBIT] Prefer meta / quarantine-safe proxy walk — full planet gather Crash!!! on Windows.
            if (MapSessionMetaCache.HasMeta && MapSessionMetaCache.TeamCount > 0)
                return MapSessionMetaCache.TeamCount;

            if (ClientJoinSettleCache.TransformQuarantine ||
                ClientJoinSettleCache.Settling ||
                ClientJoinSettleCache.GhostSpawnBacklog)
            {
                int count = 0;
                foreach (var entity in GetScratchProxyEntities())
                {
                    if (!em.Exists(entity) || !em.HasComponent<PlanetState>(entity))
                        continue;
                    if (em.GetComponentData<PlanetState>(entity).IsHomePlanet)
                        count++;
                }

                return count;
            }

            using var query = em.CreateEntityQuery(typeof(PlanetState), typeof(PlanetTag));
            using var states = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
            int fullCount = 0;
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i].IsHomePlanet)
                    fullCount++;
            }

            return fullCount;
        }

        // --- Planet queries ---

        /// <summary>
        /// Finds the team's home planet <see cref="PlanetState.PlanetId"/> for orbit-store Bank UI.
        /// Uses replicated <see cref="PlanetState.IsHomePlanet"/> — not server-only <see cref="HomePlanetTag"/>
        /// (that tag never appears on client ghosts, so Bank RPCs were stuck with home id 0).
        /// </summary>
        /// <param name="team">Local ship's team.</param>
        /// <param name="planetId">Stable planet id of that team's home, or 0 on failure.</param>
        /// <returns>True when a matching home planet was found.</returns>
        public static bool TryGetHomePlanetIdForTeam(TeamId team, out int planetId)
        {
            // --- Resolve home planet id for orbit Bank / store RPCs ---
            planetId = 0;
            if (team == TeamId.None)
                return false;

            // Local host: authoritative server world has HomePlanetTag + full PlanetState.
            if (IsLocalHost() &&
                TryFindHomePlanetIdInWorld(ServerWorld, team, preferHomePlanetTag: true, out planetId))
                return true;

            // Client / visualization: HomePlanetTag is not replicated — filter on IsHomePlanet.
            if (TryFindHomePlanetIdInWorld(GetVisualizationWorld(), team, preferHomePlanetTag: false, out planetId))
                return true;

            if (TryFindHomePlanetIdInWorld(ClientWorld, team, preferHomePlanetTag: false, out planetId))
                return true;

            return false;
        }

        /// <summary>
        /// Scans one world for the team's home planet id. Under TransformQuarantine / Settling /
        /// GhostSpawnBacklog walks hybrid proxies only — never a full planet <c>ToComponentDataArray</c>.
        /// </summary>
        static bool TryFindHomePlanetIdInWorld(
            World world,
            TeamId team,
            bool preferHomePlanetTag,
            out int planetId)
        {
            planetId = 0;
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;

            // [TITAN-ORBIT] Windows late-join: Settling OFF is NOT safe for map gathers.
            // TransformQuarantine stays true for the whole in-game session.
            bool useProxyWalk =
                ClientJoinSettleCache.TransformQuarantine ||
                ClientJoinSettleCache.Settling ||
                ClientJoinSettleCache.GhostSpawnBacklog;

            if (useProxyWalk)
            {
                // Same rule as the server bank: spawn capital, then any owned home.
                // Returning the first proxy made a captured capital the Bank id.
                bool found = false;
                PlanetState foundState = default;
                foreach (var entity in GetScratchProxyEntities())
                {
                    if (!em.Exists(entity) || !em.HasComponent<PlanetState>(entity))
                        continue;

                    var state = em.GetComponentData<PlanetState>(entity);
                    if (!state.IsHomePlanet)
                        continue;
                    if (!PlanetStoreUnlock.PreferAsTeamBank(state, found, foundState, team))
                        continue;

                    foundState = state;
                    planetId = state.PlanetId;
                    found = true;
                    if (PlanetStoreUnlock.IsTeamSpawnHome(foundState, team))
                        break;
                }

                return found;
            }

            // Server / non-quarantined path: HomePlanetTag is a tiny set (one per team,
            // plus a captured enemy capital that still carries the tag).
            if (preferHomePlanetTag)
            {
                using var homeQuery = em.CreateEntityQuery(typeof(HomePlanetTag), typeof(PlanetState));
                if (!homeQuery.IsEmptyIgnoreFilter)
                {
                    using var homeStates = homeQuery.ToComponentDataArray<PlanetState>(Allocator.Temp);
                    bool foundHome = false;
                    PlanetState foundHomeState = default;
                    for (int i = 0; i < homeStates.Length; i++)
                    {
                        PlanetState candidate = homeStates[i];
                        if (!PlanetStoreUnlock.PreferAsTeamBank(candidate, foundHome, foundHomeState, team))
                            continue;
                        foundHomeState = candidate;
                        planetId = foundHomeState.PlanetId;
                        foundHome = true;
                        if (PlanetStoreUnlock.IsTeamSpawnHome(foundHomeState, team))
                            break;
                    }

                    if (foundHome)
                        return true;
                }
            }

            // Client ghosts: IsHomePlanet is the replicated flag (HomePlanetTag is server-only).
            using var query = em.CreateEntityQuery(typeof(PlanetTag), typeof(PlanetState));
            using var states = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
            bool foundGhost = false;
            PlanetState foundGhostState = default;
            for (int i = 0; i < states.Length; i++)
            {
                PlanetState candidate = states[i];
                if (!candidate.IsHomePlanet)
                    continue;
                if (!PlanetStoreUnlock.PreferAsTeamBank(candidate, foundGhost, foundGhostState, team))
                    continue;
                foundGhostState = candidate;
                planetId = foundGhostState.PlanetId;
                foundGhost = true;
                if (PlanetStoreUnlock.IsTeamSpawnHome(foundGhostState, team))
                    break;
            }

            return foundGhost;
        }

        /// <summary>
        /// Copies planet ids from this frame's planet-state cache into <paramref name="dest"/>.
        /// Used by the Orbit Menu idle cache so every moon's family store can be prebuilt
        /// while the player is flying — not during landing.
        /// </summary>
        /// <param name="dest">Caller-owned list. Cleared then filled. Must not be null.</param>
        /// <returns>Number of ids written (same as <paramref name="dest"/>.Count).</returns>
        public static int CopyKnownPlanetIds(List<int> dest)
        {
            // --- Read this frame's planet map ---
            // [TITAN-ORBIT] EnsurePlanetStateCacheForFrame already respects join-settle
            // (no extra map-body gather). Orbit Menu warmup must use this, not a new query.
            dest.Clear();
            EnsurePlanetStateCacheForFrame();
            foreach (var pair in s_PlanetStateByIdCache)
            {
                if (pair.Key > 0)
                    dest.Add(pair.Key);
            }

            return dest.Count;
        }

        /// <summary>
        /// True when this frame's planet cache has at least one world owned by <paramref name="team"/>.
        /// Used by death / elimination UI so we do not open the respawn picker when there is
        /// nowhere to land. Empty cache (join settle) returns false — callers should wait.
        /// </summary>
        /// <param name="team">Local ship team. <see cref="TeamId.None"/> never owns planets.</param>
        public static bool TeamOwnsAnyPlanet(TeamId team)
        {
            if (team == TeamId.None)
                return false;

            EnsurePlanetStateCacheForFrame();
            foreach (var pair in s_PlanetStateByIdCache)
            {
                if (pair.Value.Ownership == team)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// How many planets are in this frame's cache. Zero means the list is not ready yet
        /// (join settle / quarantine) — do not treat that as "team owns nothing."
        /// </summary>
        public static int GetCachedPlanetCount()
        {
            EnsurePlanetStateCacheForFrame();
            return s_PlanetStateByIdCache.Count;
        }

        /// <summary>
        /// Closest world this team can take (neutral or enemy, never a truce partner's). Capture coaching
        /// uses it so a full troop ship can point at the next planet. Walks the frame planet cache —
        /// no new entity query. Distance is toroidal.
        /// </summary>
        /// <param name="team">Ship team. <see cref="TeamId.None"/> never matches.</param>
        /// <param name="from">Ship position in the same space as planet poses.</param>
        /// <param name="planetId">Nearest capturable <see cref="PlanetState.PlanetId"/>.</param>
        /// <param name="position">That planet's pose.</param>
        /// <param name="radius">Planet scale, used as the body radius the path stops at.</param>
        /// <returns>False when there is no world left to take, or the cache is empty.</returns>
        public static bool TryGetNearestCapturablePlanet(
            TeamId team,
            Vector3 from,
            out int planetId,
            out Vector3 position,
            out float radius)
        {
            planetId = 0;
            position = default;
            radius = 0f;
            if (team == TeamId.None)
                return false;

            EnsurePlanetStateCacheForFrame();
            float best = float.MaxValue;
            bool found = false;
            foreach (var kv in s_PlanetStateByIdCache)
            {
                PlanetState planet = kv.Value;
                if (planet.PlanetId == 0 || planet.Ownership == team)
                    continue;
                if (TeamTruces.AtPeace(team, planet.Ownership, PlanetConnectionGraphSide.Client))
                    continue;
                if (!s_PlanetPoseByIdCache.TryGetValue(planet.PlanetId, out PlanetPoseCacheEntry pose) ||
                    !pose.HasPose)
                    continue;

                Vector3 pos = new Vector3(pose.Position.x, pose.Position.y, pose.Position.z);
                float dist = ToroidalMap.ToroidalDistance(from, pos);
                if (dist >= best)
                    continue;

                best = dist;
                found = true;
                planetId = planet.PlanetId;
                position = pos;
                radius = pose.Scale;
            }

            return found;
        }

        /// <summary><see cref="PlanetState"/> by stable <see cref="PlanetState.PlanetId"/> across host/client worlds.</summary>
        public static bool TryGetPlanetStateByPlanetId(int planetId, out PlanetState state)
        {
            state = default;
            if (planetId == 0)
                return false;

            // --- One planet map per frame for all labels/UI ---
            // [TITAN-ORBIT] Avoid N× CreateEntityQuery (one per PlanetWorldStatsLabel LateUpdate).
            EnsurePlanetStateCacheForFrame();
            if (s_PlanetStateByIdCache.TryGetValue(planetId, out state))
                return true;

            // Fallback if cache empty mid-join (registry not ready yet).
            if (IsLocalHost() && TryFindPlanetState(ServerWorld, planetId, out state))
                return true;

            return TryFindPlanetState(ClientWorld, planetId, out state);
        }

        /// <summary>
        /// Live gun for the family sold at this planet. Homes are Laserbolt; neutrals
        /// use the rolled <c>PlanetState.BulletBankIndex</c>. −1 when the planet is unknown
        /// so callers can fall back to the family asset default.
        /// </summary>
        public static int ResolvePlanetFamilyBulletBankIndex(int planetId)
        {
            if (planetId <= 0 || !TryGetPlanetStateByPlanetId(planetId, out PlanetState planet))
                return -1;
            if (planet.IsHomePlanet)
                return PlanetShipFamilyAssignment.DefaultBulletBankIndex;
            return PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(planet.BulletBankIndex);
        }

        /// <summary>
        /// One world name for the family that won a gear lane.
        /// Planets that share a family share that family's stat roll, so they tie.
        /// The rank line names a single place (lowest planet id) instead of every host.
        /// Empty before the map has replicated.
        /// Hover only — uses the per-frame planet cache, not a new query.
        /// </summary>
        public static string FormatTopPlanetNameForFamilyConfigIndex(int familyConfigIndex)
        {
            if (familyConfigIndex < 0)
                return string.Empty;

            EnsurePlanetStateCacheForFrame();
            int bestPlanetId = int.MaxValue;
            bool found = false;
            foreach (var kv in s_PlanetStateByIdCache)
            {
                PlanetState planet = kv.Value;
                int planetFamily = planet.IsHomePlanet
                    ? PlanetShipFamilyAssignment.HomeFamilyConfigIndex
                    : planet.ShipFamilyConfigIndex;
                if (planetFamily != familyConfigIndex)
                    continue;
                if (planet.PlanetId >= bestPlanetId)
                    continue;
                bestPlanetId = planet.PlanetId;
                found = true;
            }

            if (!found || !s_PlanetStateByIdCache.TryGetValue(bestPlanetId, out PlanetState winner))
                return string.Empty;

            int winnerFamily = winner.IsHomePlanet
                ? PlanetShipFamilyAssignment.HomeFamilyConfigIndex
                : winner.ShipFamilyConfigIndex;
            PlanetShipFamilyConfig config = PlanetShipFamilyConfig.LoadDefault();
            if (config != null)
                return config.GetPlanetDisplayName(winner.PlanetId, winner.IsHomePlanet, winnerFamily);
            return PlanetDisplayNames.Resolve(winner.PlanetId, winner.IsHomePlanet);
        }

        /// <summary>
        /// Rolled gun on the planet that owns this family this match. Home family is
        /// Laserbolt. −1 when no planet has that config index yet (join settle).
        /// </summary>
        public static int ResolvePlanetBulletBankForFamilyConfigIndex(int familyConfigIndex)
        {
            if (familyConfigIndex <= PlanetShipFamilyAssignment.HomeFamilyConfigIndex)
                return PlanetShipFamilyAssignment.DefaultBulletBankIndex;

            EnsurePlanetStateCacheForFrame();
            foreach (var kv in s_PlanetStateByIdCache)
            {
                PlanetState planet = kv.Value;
                if (planet.IsHomePlanet)
                    continue;
                if (planet.ShipFamilyConfigIndex != familyConfigIndex)
                    continue;
                return PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(planet.BulletBankIndex);
            }

            return -1;
        }

        /// <summary>
        /// Planet that currently sells <paramref name="familyConfigIndex"/> with
        /// <paramref name="bulletBankIndex"/>. True only when exactly one cached world matches.
        /// Two sibling planets that rolled the same gun must not be labeled as each other —
        /// the purchase stamp (<c>SourcePlanetId</c>) is the real answer; this is the
        /// fallback for gear bought before that field existed.
        /// Uses the per-frame planet cache (no extra entity query).
        /// </summary>
        /// <param name="familyConfigIndex">PlanetShipFamilyConfig list index.</param>
        /// <param name="bulletBankIndex">Damage-bank index that planet rolled (homes are Laserbolt).</param>
        /// <param name="planetId">Matching <c>PlanetState.PlanetId</c> when the match is unique.</param>
        /// <returns>False when zero or more than one cached planet fits.</returns>
        public static bool TryFindUniquePlanetForFamilyAndBank(
            int familyConfigIndex,
            int bulletBankIndex,
            out int planetId)
        {
            planetId = 0;
            if (familyConfigIndex < 0 || bulletBankIndex < 0)
                return false;

            // --- Walk this frame's planet map once ---
            EnsurePlanetStateCacheForFrame();
            int wantBank = PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(bulletBankIndex);
            int found = 0;
            foreach (var kv in s_PlanetStateByIdCache)
            {
                PlanetState planet = kv.Value;
                int planetFamily = planet.IsHomePlanet
                    ? PlanetShipFamilyAssignment.HomeFamilyConfigIndex
                    : planet.ShipFamilyConfigIndex;
                if (planetFamily != familyConfigIndex)
                    continue;

                int planetBank = planet.IsHomePlanet
                    ? PlanetShipFamilyAssignment.DefaultBulletBankIndex
                    : PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(planet.BulletBankIndex);
                if (planetBank != wantBank)
                    continue;

                found++;
                planetId = planet.PlanetId;
                // A second hit means the family+gun pair is not a place name.
                if (found > 1)
                {
                    planetId = 0;
                    return false;
                }
            }

            return found == 1;
        }

        /// <summary>
        /// MEGA L7 slot on a planet (catalog index + occupancy). Used by the Orbit Menu tree.
        /// Skips during late-join settle so we do not scan planet buffers while ghosts hydrate.
        /// </summary>
        public static bool TryGetPlanetMegaSlot(
            int planetId,
            int branchIndex,
            out ushort catalogIndex,
            out int occupiedByNetworkId)
        {
            catalogIndex = 0;
            occupiedByNetworkId = 0;
            if (planetId <= 0 || branchIndex < 0 || branchIndex >= MegaShipPlanetLogic.SlotCount)
                return false;
            if (ClientJoinSettleCache.ShouldSkipMapBodyQueries)
                return false;

            if (IsLocalHost() && TryFindPlanetMegaSlot(ServerWorld, planetId, branchIndex, out catalogIndex, out occupiedByNetworkId))
                return true;
            return TryFindPlanetMegaSlot(ClientWorld, planetId, branchIndex, out catalogIndex, out occupiedByNetworkId);
        }

        /// <summary>
        /// True when this unique MEGA catalog hull is already flown by someone in the match.
        /// Orbit Menu uses this so a duplicate rolled card on another planet stays disabled
        /// and can show the owner's name.
        /// </summary>
        /// <param name="catalogIndex">Index into <c>MegaShipCatalog.entries</c>.</param>
        /// <param name="occupiedByNetworkId">GhostOwner NetworkId of the living owner.</param>
        /// <returns>True when an owner was found.</returns>
        public static bool TryGetMegaCatalogOccupant(ushort catalogIndex, out int occupiedByNetworkId)
        {
            occupiedByNetworkId = 0;
            if (ClientJoinSettleCache.ShouldSkipMapBodyQueries)
                return false;

            // --- Prefer ServerWorld on Local Host (authoritative occupancy) ---
            // [NETCODE] PlanetMegaShipSlotElement is ghosted; dedicated clients read ClientWorld.
            if (IsLocalHost() && TryFindMegaCatalogOccupant(ServerWorld, catalogIndex, out occupiedByNetworkId))
                return true;
            return TryFindMegaCatalogOccupant(ClientWorld, catalogIndex, out occupiedByNetworkId);
        }

        /// <summary>
        /// Walks planet MEGA slot buffers in one ECS world for a catalog-index owner.
        /// </summary>
        static bool TryFindMegaCatalogOccupant(World world, ushort catalogIndex, out int occupiedByNetworkId)
        {
            occupiedByNetworkId = 0;
            if (world == null || !world.IsCreated)
                return false;
            return MegaShipPlanetLogic.TryFindCatalogOccupant(
                world.EntityManager, catalogIndex, out occupiedByNetworkId);
        }

        static bool TryFindPlanetMegaSlot(
            World world,
            int planetId,
            int branchIndex,
            out ushort catalogIndex,
            out int occupiedByNetworkId)
        {
            catalogIndex = 0;
            occupiedByNetworkId = 0;
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            using var query = em.CreateEntityQuery(typeof(PlanetTag), typeof(PlanetState));
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var states = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                if (states[i].PlanetId != planetId)
                    continue;
                if (!em.HasBuffer<PlanetMegaShipSlotElement>(entities[i]))
                    return false;
                var buffer = em.GetBuffer<PlanetMegaShipSlotElement>(entities[i]);
                if (branchIndex >= buffer.Length)
                    return false;
                catalogIndex = buffer[branchIndex].CatalogIndex;
                occupiedByNetworkId = buffer[branchIndex].OccupiedByNetworkId;
                return true;
            }

            return false;
        }

        /// <summary>Gem-moon combat state for a planet — shield, orbit zone, contributed gems UI.</summary>
        public static bool TryGetPlanetGemMoonStateByPlanetId(int planetId, out PlanetGemMoonState moonState)
        {
            moonState = default;
            if (planetId == 0)
                return false;

            EnsurePlanetStateCacheForFrame();
            if (s_PlanetPoseByIdCache.TryGetValue(planetId, out var pose) && pose.HasMoon)
            {
                moonState = pose.Moon;
                return true;
            }

            // Cache already rebuilt this frame — missing moon means none (skip N× proxy walks).
            if (s_PlanetStateCacheFrame == Time.frameCount)
                return false;

            if (IsLocalHost() && TryFindPlanetGemMoonState(ServerWorld, planetId, out moonState))
                return true;

            if (TryFindPlanetGemMoonState(ClientWorld, planetId, out moonState))
                return true;

            return false;
        }

        /// <summary>
        /// Reads this player's contributed gem total from the server ledger (local host only).
        /// <paramref name="homePlanetId"/> is ignored — the total is not stored on a planet.
        /// </summary>
        public static bool TryGetContributedGems(int homePlanetId, out float amount)
        {
            amount = 0f;
            _ = homePlanetId;
            if (!IsLocalHost())
                return false;

            var server = ServerWorld;
            if (server == null || !server.IsCreated)
                return false;

            int networkId = GetLocalNetworkId();
            if (networkId <= 0)
                return false;

            return ContributedGemsLogic.TryReadForPlayer(server.EntityManager, networkId, out amount);
        }

        /// <summary>One PlanetState snapshot per planet id — rebuilt once per frame for labels/UI.</summary>
        static readonly Dictionary<int, PlanetState> s_PlanetStateByIdCache = new Dictionary<int, PlanetState>(32);

        /// <summary>
        /// Pose + optional gem-moon combat snapshot per planet id — same frame stamp as state cache.
        /// [TITAN-ORBIT] PlanetWorldStatsLabel used to call TryGetPlanetPoseByPlanetId per planet
        /// every LateUpdate; on Local Host that re-walked all hybrid proxies (or CreateEntityQuery)
        /// once per label (~11×) → ~4ms + GC (Profiler frame 41220).
        /// </summary>
        struct PlanetPoseCacheEntry
        {
            public float3 Position;
            public float Scale;
            public PlanetGemMoonState Moon;
            public bool HasMoon;
            public bool HasPose;

            /// <summary>The planet itself, for data that is only needed now and then, like its turrets.</summary>
            public Entity Entity;
        }

        static readonly Dictionary<int, PlanetPoseCacheEntry> s_PlanetPoseByIdCache =
            new Dictionary<int, PlanetPoseCacheEntry>(32);

        /// <summary>Frame stamp for <see cref="s_PlanetStateByIdCache"/> (avoids N× CreateEntityQuery).</summary>
        static int s_PlanetStateCacheFrame = -1;

        /// <summary>Home body scale captured while the planet cache was rebuilt this frame.</summary>
        static float s_CachedHomePlanetScale;

        /// <summary>True when <see cref="s_CachedHomePlanetScale"/> came from a live home world.</summary>
        static bool s_HasCachedHomePlanetScale;

        /// <summary>Scratch for <see cref="TryFindPlanetStateFromClientRegistry"/> — no per-call List alloc.</summary>
        static readonly List<Entity> s_PlanetRegistryScratch = new List<Entity>(32);

        /// <summary>
        /// Rebuilds the per-frame planet-id → PlanetState map once, then serves lookups.
        /// Labels call this every LateUpdate — without the cache, Local Host ran a full planet
        /// CreateEntityQuery per planet per frame (major Scripts hitch).
        /// </summary>
        static void EnsurePlanetStateCacheForFrame()
        {
            if (s_PlanetStateCacheFrame == Time.frameCount)
                return;

            s_PlanetStateCacheFrame = Time.frameCount;
            s_PlanetStateByIdCache.Clear();
            s_PlanetPoseByIdCache.Clear();
            s_HasCachedHomePlanetScale = false;
            s_CachedHomePlanetScale = 0f;

            // Prefer authoritative server on Local Host; else client visualization world.
            if (IsLocalHost() && ServerWorld != null && ServerWorld.IsCreated)
                FillPlanetStateCacheFromWorld(ServerWorld, allowFullQuery: true);
            else if (ClientWorld != null && ClientWorld.IsCreated)
                FillPlanetStateCacheFromWorld(ClientWorld, allowFullQuery: false);

            // One home body's scale is the 1× gem curve for every label this frame.
            CacheHomePlanetScaleFromPlanetCache();
        }

        /// <summary>
        /// Remembers one home world's body scale from the cache just filled.
        /// Every home is spawned at the same size, so the first one is enough.
        /// </summary>
        static void CacheHomePlanetScaleFromPlanetCache()
        {
            foreach (var pair in s_PlanetStateByIdCache)
            {
                if (!pair.Value.IsHomePlanet)
                    continue;
                if (!s_PlanetPoseByIdCache.TryGetValue(pair.Key, out var pose) ||
                    !pose.HasPose ||
                    pose.Scale <= 0.01f)
                    continue;

                s_CachedHomePlanetScale = pose.Scale;
                s_HasCachedHomePlanetScale = true;
                return;
            }
        }

        /// <summary>
        /// Body scale that keeps the unscaled gem curve. Prefers a live home world
        /// (the size that was actually spawned) and falls back to map-generation
        /// settings before any home has replicated.
        /// </summary>
        public static float ResolveLiveHomePlanetScale()
        {
            EnsurePlanetStateCacheForFrame();
            if (s_HasCachedHomePlanetScale)
                return s_CachedHomePlanetScale;

            return MapGenerationConfigUtility.ResolveReferenceHomePlanetScale();
        }

        /// <summary>
        /// Fills state + pose (+ gem-moon) caches from one world.
        /// One query/walk per frame — not one per PlanetWorldStatsLabel.
        /// </summary>
        static void FillPlanetStateCacheFromWorld(World world, bool allowFullQuery)
        {
            s_PlanetCacheWorld = world;
            var em = world.EntityManager;

            if (allowFullQuery ||
                (!ClientJoinSettleCache.Settling &&
                 !ClientJoinSettleCache.TransformQuarantine &&
                 !ClientJoinSettleCache.GhostSpawnBacklog))
            {
                using var query = em.CreateEntityQuery(
                    typeof(PlanetTag), typeof(PlanetState), typeof(LocalTransform));
                using var states = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
                using var transforms = query.ToComponentDataArray<LocalTransform>(Allocator.Temp);
                using var entities = query.ToEntityArray(Allocator.Temp);
                for (int i = 0; i < states.Length; i++)
                {
                    var s = states[i];
                    if (s.PlanetId == 0)
                        continue;
                    s_PlanetStateByIdCache[s.PlanetId] = s;
                    var entry = new PlanetPoseCacheEntry
                    {
                        Position = transforms[i].Position,
                        Scale = math.max(0.25f, transforms[i].Scale),
                        HasPose = true,
                        Entity = entities[i],
                    };
                    if (em.HasComponent<PlanetGemMoonState>(entities[i]))
                    {
                        entry.Moon = em.GetComponentData<PlanetGemMoonState>(entities[i]);
                        entry.HasMoon = true;
                    }
                    s_PlanetPoseByIdCache[s.PlanetId] = entry;
                }

                return;
            }

            // Client join Instantiates / quarantine — Instantiates planet registry only (no archetype gather).
            if (ClientJoinSettleCache.Settling)
                return;

            PlanetClientEntityRegistry.CopyLive(s_PlanetRegistryScratch);
            for (int i = 0; i < s_PlanetRegistryScratch.Count; i++)
            {
                Entity entity = s_PlanetRegistryScratch[i];
                if (entity == Entity.Null ||
                    !em.Exists(entity) ||
                    !em.HasComponent<PlanetState>(entity))
                    continue;
                var s = em.GetComponentData<PlanetState>(entity);
                if (s.PlanetId == 0)
                    continue;
                s_PlanetStateByIdCache[s.PlanetId] = s;
                var entry = new PlanetPoseCacheEntry { HasPose = false, Entity = entity };
                if (em.HasComponent<LocalTransform>(entity))
                {
                    var lt = em.GetComponentData<LocalTransform>(entity);
                    entry.Position = lt.Position;
                    entry.Scale = math.max(0.25f, lt.Scale);
                    entry.HasPose = true;
                }
                if (em.HasComponent<PlanetGemMoonState>(entity))
                {
                    entry.Moon = em.GetComponentData<PlanetGemMoonState>(entity);
                    entry.HasMoon = true;
                }
                s_PlanetPoseByIdCache[s.PlanetId] = entry;
            }
        }

        /// <summary>World the planets in this frame's cache came from.</summary>
        static World s_PlanetCacheWorld;

        /// <summary>
        /// True when none of a planet's defense turrets can be built or raised any further right now.
        /// The Comms Matrix asks this to pick a planet for "Upgrade Turret". Not known counts as false.
        /// </summary>
        /// <param name="planetId">Planet to look at.</param>
        public static bool AreTurretsAtCap(int planetId)
        {
            EnsurePlanetStateCacheForFrame();
            if (s_PlanetCacheWorld == null || !s_PlanetCacheWorld.IsCreated
                || !s_PlanetPoseByIdCache.TryGetValue(planetId, out PlanetPoseCacheEntry pose)
                || !s_PlanetStateByIdCache.TryGetValue(planetId, out PlanetState planet))
                return false;
            return PlanetTurrets.AllAtCap(
                s_PlanetCacheWorld.EntityManager, pose.Entity, planet.PlanetLevel, planet.CurrentGems,
                GetPlanetBodyScaleOrHome(planetId), ResolveLiveHomePlanetScale());
        }

        /// <summary>Linear search for <see cref="PlanetState"/> by planet id in a world.</summary>
        static bool TryFindPlanetState(World world, int planetId, out PlanetState state)
        {
            state = default;
            if (world == null || !world.IsCreated || planetId == 0)
                return false;

            // Frame cache is filled from the preferred world; still accept caller world as fallback.
            EnsurePlanetStateCacheForFrame();
            if (s_PlanetStateByIdCache.TryGetValue(planetId, out state))
                return true;

            // Rare: cache empty / different world — quarantine-safe single lookup.
            if (world.IsClient())
            {
                if (ClientJoinSettleCache.Settling)
                    return false;

                var em = world.EntityManager;
                if (EcsWorldVisualizer.Active != null &&
                    EcsWorldVisualizer.Active.TryGetPlanetPoseByPlanetId(em, planetId, out _, out _, out state))
                    return true;

                return TryFindPlanetStateFromClientRegistry(em, planetId, out state);
            }

            return false;
        }

        /// <summary>
        /// Quarantine-safe PlanetState lookup via <see cref="PlanetClientEntityRegistry"/>.
        /// </summary>
        static bool TryFindPlanetStateFromClientRegistry(EntityManager em, int planetId, out PlanetState state)
        {
            state = default;
            PlanetClientEntityRegistry.CopyLive(s_PlanetRegistryScratch);
            for (int i = 0; i < s_PlanetRegistryScratch.Count; i++)
            {
                Entity entity = s_PlanetRegistryScratch[i];
                if (entity == Entity.Null ||
                    !em.Exists(entity) ||
                    !em.HasComponent<PlanetState>(entity))
                    continue;
                var s = em.GetComponentData<PlanetState>(entity);
                if (s.PlanetId != planetId)
                    continue;
                state = s;
                return true;
            }

            return false;
        }

        /// <summary>Linear search for <see cref="PlanetGemMoonState"/> by parent planet id.</summary>
        static bool TryFindPlanetGemMoonState(World world, int planetId, out PlanetGemMoonState moonState)
        {
            moonState = default;
            if (world == null || !world.IsCreated)
                return false;

            if (ClientJoinSettleCache.Settling ||
                ClientJoinSettleCache.GhostSpawnBacklog ||
                ClientJoinSettleCache.TransformQuarantine)
            {
                // Quarantine: walk hybrid proxies only (no planet archetype gather).
                var em = world.EntityManager;
                foreach (var entity in GetScratchProxyEntities())
                {
                    if (!em.Exists(entity) ||
                        !em.HasComponent<PlanetState>(entity) ||
                        !em.HasComponent<PlanetGemMoonState>(entity))
                        continue;
                    if (em.GetComponentData<PlanetState>(entity).PlanetId != planetId)
                        continue;
                    moonState = em.GetComponentData<PlanetGemMoonState>(entity);
                    return true;
                }

                return false;
            }

            var emFull = world.EntityManager;
            using var query = emFull.CreateEntityQuery(typeof(PlanetTag), typeof(PlanetState), typeof(PlanetGemMoonState));
            using var states = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
            using var moonStates = query.ToComponentDataArray<PlanetGemMoonState>(Allocator.Temp);
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i].PlanetId != planetId)
                    continue;
                moonState = moonStates[i];
                return true;
            }

            return false;
        }

        /// <summary>
        /// Body scale for gem-cap math. Uses the replicated planet scale when the pose
        /// cache has it. Until then, returns home-planet size so the bar shows the
        /// full curve instead of a one-gem placeholder.
        /// </summary>
        public static float GetPlanetBodyScaleOrHome(int planetId)
        {
            if (planetId > 0 &&
                TryGetPlanetPoseByPlanetId(planetId, out _, out float scale, out _) &&
                scale > 0.01f)
                return scale;

            return ResolveLiveHomePlanetScale();
        }

        /// <summary>
        /// Gems this world must store to leave <paramref name="planetLevel"/>.
        /// Home size keeps 200 at level 1 (doubling each level). Smaller worlds
        /// scale that cost by their body size divided by home size.
        /// </summary>
        public static float GetPlanetLevelGemCap(int planetId, int planetLevel)
        {
            // Live home scale, not the asset alone, so the label matches the server
            // deposit check even if a baked config and the designer asset disagree.
            return PlanetEconomyMath.GetMaxGemsForLevel(
                planetLevel,
                GetPlanetBodyScaleOrHome(planetId),
                ResolveLiveHomePlanetScale());
        }

        /// <summary>
        /// True when this world's level-6 gem bank is full enough to sell a Titan.
        /// Uses the same size-scaled cap deposits use.
        /// </summary>
        public static bool IsPlanetMegaGemBankUnlocked(int planetId, int planetLevel, float currentGems)
        {
            return MegaShipPlanetLogic.IsMegaPurchaseUnlocked(
                planetLevel,
                currentGems,
                GetPlanetBodyScaleOrHome(planetId),
                ResolveLiveHomePlanetScale());
        }

        /// <summary>Planet world position, scale, and state by <see cref="PlanetState.PlanetId"/>.</summary>
        public static bool TryGetPlanetPoseByPlanetId(int planetId, out float3 position, out float scale, out PlanetState state)
        {
            position = default;
            scale = 1f;
            state = default;
            if (planetId == 0)
                return false;

            // --- Once-per-frame cache (labels / HUD) ---
            // After Ensure runs, never fall through to TryFindPlanetPose (full proxy walk /
            // CreateEntityQuery) per label — that made Local Host worse when cache missed a pose.
            EnsurePlanetStateCacheForFrame();
            if (s_PlanetPoseByIdCache.TryGetValue(planetId, out var pose) && pose.HasPose)
            {
                position = pose.Position;
                scale = pose.Scale;
                if (!s_PlanetStateByIdCache.TryGetValue(planetId, out state))
                    state = default;
                return true;
            }

            if (s_PlanetStateCacheFrame == Time.frameCount)
                return false;

            if (IsLocalHost() && TryFindPlanetPose(ServerWorld, planetId, out position, out scale, out state))
                return true;

            if (TryFindPlanetPose(ClientWorld, planetId, out position, out scale, out state))
                return true;

            return false;
        }

        /// <summary>Planet visual spin rotation for minimap and world labels.</summary>
        public static bool TryGetPlanetRotationByPlanetId(int planetId, out quaternion rotation)
        {
            rotation = quaternion.identity;
            if (planetId == 0)
                return false;

            if (IsLocalHost() && TryFindPlanetRotation(ServerWorld, planetId, out rotation))
                return true;

            return TryFindPlanetRotation(ClientWorld, planetId, out rotation);
        }

        /// <summary>Planet pose (position, scale, state) — quarantine-safe via hybrid proxies on Windows.</summary>
        static bool TryFindPlanetPose(World world, int planetId, out float3 position, out float scale, out PlanetState state)
        {
            position = default;
            scale = 1f;
            state = default;
            if (world == null || !world.IsCreated)
                return false;

            // [TITAN-ORBIT] Settling OFF alone is NOT safe — TransformQuarantine stays on all in-game.
            // Player.log 2026-07-19 10:29: Settling OFF → planet gather → Crash!!!
            if (ClientJoinSettleCache.Settling || ClientJoinSettleCache.GhostSpawnBacklog)
                return false;

            var em = world.EntityManager;
            if (ClientJoinSettleCache.TransformQuarantine)
            {
                return EcsWorldVisualizer.Active != null &&
                       EcsWorldVisualizer.Active.TryGetPlanetPoseByPlanetId(
                           em, planetId, out position, out scale, out state);
            }

            using var query = em.CreateEntityQuery(typeof(PlanetTag), typeof(PlanetState), typeof(LocalTransform));
            using var states = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i].PlanetId != planetId)
                    continue;
                state = states[i];
                position = transforms[i].Position;
                scale = math.max(0.25f, transforms[i].Scale);
                return true;
            }

            return false;
        }

        /// <summary>Planet <see cref="LocalTransform.Rotation"/> — quarantine-safe via hybrid proxies.</summary>
        static bool TryFindPlanetRotation(World world, int planetId, out quaternion rotation)
        {
            rotation = quaternion.identity;
            if (world == null || !world.IsCreated)
                return false;

            if (ClientJoinSettleCache.Settling || ClientJoinSettleCache.GhostSpawnBacklog)
                return false;

            var em = world.EntityManager;
            if (ClientJoinSettleCache.TransformQuarantine)
            {
                if (EcsWorldVisualizer.Active == null ||
                    !EcsWorldVisualizer.Active.TryGetPlanetPoseByPlanetId(
                        em, planetId, out _, out _, out _))
                    return false;

                // Re-walk for rotation only (pose helper does not return rot — read entity again).
                foreach (var entity in GetScratchProxyEntities())
                {
                    if (!em.Exists(entity) ||
                        !em.HasComponent<PlanetState>(entity) ||
                        !em.HasComponent<LocalTransform>(entity))
                        continue;
                    if (em.GetComponentData<PlanetState>(entity).PlanetId != planetId)
                        continue;
                    rotation = em.GetComponentData<LocalTransform>(entity).Rotation;
                    return true;
                }

                return false;
            }

            using var query = em.CreateEntityQuery(typeof(PlanetTag), typeof(PlanetState), typeof(LocalTransform));
            using var states = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i].PlanetId != planetId)
                    continue;
                rotation = transforms[i].Rotation;
                return true;
            }

            return false;
        }

        static readonly List<Entity> s_ProxyEntityScratch = new List<Entity>(256);

        /// <summary>Fills scratch from <see cref="EcsWorldVisualizer"/> hybrid registry (no ECS gather).</summary>
        static List<Entity> GetScratchProxyEntities()
        {
            s_ProxyEntityScratch.Clear();
            if (EcsWorldVisualizer.Active != null)
                EcsWorldVisualizer.Active.CopyLiveProxyEntities(s_ProxyEntityScratch);
            return s_ProxyEntityScratch;
        }
    }
}
