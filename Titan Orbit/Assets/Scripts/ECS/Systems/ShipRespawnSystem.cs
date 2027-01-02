using TitanOrbit.Core;
using TitanOrbit.Generation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-only death aftermath: eliminate ships whose team owns no planets, and respawn
    /// a dead hull only after a valid <see cref="RequestRespawnPlanetCommand"/>, unless the
    /// hull died under AI (<see cref="ShipAutoClosestRespawn"/>). Those reboot at the closest
    /// friendly planet when the timer elapses. Spawned bots are rebooted by
    /// <see cref="BotShipSpawnSystem"/> with the same closest-planet rule.
    /// When <c>KeepLoadout</c> is 0, cards and equipment are cleared (rewarded-ad death penalty).
    /// AI-flown player hulls keep their loadout — they never saw the keep/forfeit card.
    /// <para>
    /// [TITAN-ORBIT] The 10s <see cref="RespawnDelaySeconds"/> is a minimum wait. An active
    /// player does <b>not</b> auto-teleport when the timer elapses — they click a friendly
    /// planet on the expanded minimap. Spawn sits inside that planet's decorative rings,
    /// outside the gem-moon dock disc (see <see cref="ShipHomeSpawnLogic"/>).
    /// </para>
    /// Triggered by death bookkeeping in <see cref="ShipDeathRecordingSystem"/> (adds
    /// <see cref="ShipDeathState"/>). Runs after <see cref="BulletSimulationSystem"/> so
    /// death is fully processed first.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(BulletSimulationSystem))]
    public partial struct ShipRespawnSystem : ISystem
    {
        /// <summary>Seconds after death before the player may request a respawn planet.</summary>
        public const float RespawnDelaySeconds = 10f;

        /// <summary>Process elimination, then inbound respawn-planet RPCs.</summary>
        public void OnUpdate(ref SystemState state)
        {
            // --- Clocks ---
            // Death timer still uses World.Time; moon exclusion needs ServerTick orbit clock.
            float now = (float)SystemAPI.Time.ElapsedTime;
            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double orbitElapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                : SystemAPI.Time.ElapsedTime;

            var em = state.EntityManager;
            var ecb = new EntityCommandBuffer(Allocator.Temp);

            // --- Elimination: dead + zero friendly planets = out of the match ---
            // EliminatedTeamShipSystem already destroys the whole fleet when a capital falls. This
            // is the net under it, so a dead ship with nowhere to go never waits for a respawn.
            MarkEliminatedShips(ref state, em);

            // AI-flown player hulls. Bots are revived in BotShipSpawnSystem (runs after this).
            RespawnAiDrivenPlayers(ref state, em, now, orbitElapsed);

            // --- Respawn RPCs (click on expanded minimap after the 10s beat) ---
            foreach (var (cmd, req, rpcEntity) in SystemAPI
                         .Query<RefRO<RequestRespawnPlanetCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                TryRespawnFromRpc(
                    ref state,
                    em,
                    req.ValueRO.SourceConnection,
                    cmd.ValueRO.PlanetId,
                    cmd.ValueRO.KeepLoadout != 0,
                    now,
                    orbitElapsed);
                ecb.DestroyEntity(rpcEntity);
            }

            ecb.Playback(em);
            ecb.Dispose();
        }

        /// <summary>
        /// Sets <see cref="ShipState.IsEliminated"/> on every dead ship whose team owns no planets.
        /// Runs every tick so a last planet captured while they wait to click still ends the life.
        /// </summary>
        /// <param name="state">
        /// [ECS/DOTS] Required by <c>SystemAPI.Query</c> source-gen so this helper can complete
        /// query dependencies (SGSG0002).
        /// </param>
        void MarkEliminatedShips(ref SystemState state, EntityManager em)
        {
            foreach (var shipState in SystemAPI
                         .Query<RefRW<ShipState>>()
                         .WithAll<ShipTag, ShipDeathState>())
            {
                if (!shipState.ValueRO.IsDead || shipState.ValueRO.IsEliminated)
                    continue;
                if (shipState.ValueRO.Team == TeamId.None)
                    continue;
                if (ShipHomeSpawnLogic.TeamOwnsAnyPlanet(em, shipState.ValueRO.Team))
                    continue;

                shipState.ValueRW.IsEliminated = true;
            }
        }

        /// <summary>
        /// Validates the sender, timer, and planet ownership, then respawns the hull.
        /// Invalid requests are ignored so the client can click another friendly world.
        /// </summary>
        /// <param name="keepLoadout">
        /// True when the client watched a rewarded ad (or owns remove-ads).
        /// False clears cards + equipment before the hull comes back.
        /// </param>
        void TryRespawnFromRpc(
            ref SystemState state,
            EntityManager em,
            Entity connection,
            int planetId,
            bool keepLoadout,
            float now,
            double orbitElapsed)
        {
            // --- Resolve sender ---
            if (connection == Entity.Null || !em.Exists(connection) || !em.HasComponent<NetworkId>(connection))
                return;
            int networkId = em.GetComponentData<NetworkId>(connection).Value;
            if (networkId <= 0)
                return;

            if (!TryFindShipForNetworkId(ref state, networkId, out Entity ship))
                return;
            if (!em.HasComponent<ShipState>(ship) || !em.HasComponent<ShipDeathState>(ship))
                return;

            var shipState = em.GetComponentData<ShipState>(ship);
            if (!shipState.IsDead || shipState.IsEliminated)
                return;

            var death = em.GetComponentData<ShipDeathState>(ship);
            if (now < death.RespawnAtTime)
                return;

            // Died under the idle brain. The server picks the closest world; a click
            // must not override that, even if the death plaque was still up.
            if (em.HasComponent<ShipAutoClosestRespawn>(ship))
                return;

            // --- Friendly planet still owned by this team? ---
            if (!ShipHomeSpawnLogic.TryGetFriendlyPlanetPose(
                    em, planetId, shipState.Team, out _, out _, out _, out _))
                return;

            if (!ShipHomeSpawnLogic.TryFindPlanetSpawnPosition(em, planetId, orbitElapsed, out float3 spawnPos))
                return;

            FinishRespawn(em, ship, spawnPos, keepLoadout);
        }

        /// <summary>
        /// Player hulls that died while the idle brain was flying. After the same 10s
        /// wait, place them on the closest friendly planet and keep the loadout.
        /// Map width and height come from <see cref="MapStateSingleton"/>. A missing
        /// size falls back to the team home so the hull is not stuck dead.
        /// </summary>
        void RespawnAiDrivenPlayers(
            ref SystemState state,
            EntityManager em,
            float now,
            double orbitElapsed)
        {
            float mapW = 0f;
            float mapH = 0f;
            bool haveMap = SystemAPI.TryGetSingleton<MapStateSingleton>(out var map)
                && ToroidalMapEcs.IsValidMapSize(map.MapWidth, map.MapHeight);
            if (haveMap)
            {
                mapW = map.MapWidth;
                mapH = map.MapHeight;
            }

            // Timer gate first. The planet scan runs only on the reboot tick.
            var ready = new NativeList<Entity>(4, Allocator.Temp);
            foreach (var (shipState, death, entity) in SystemAPI
                         .Query<RefRO<ShipState>, RefRO<ShipDeathState>>()
                         .WithAll<ShipTag, ShipAutoClosestRespawn>()
                         .WithNone<BotShipTag>()
                         .WithEntityAccess())
            {
                if (!shipState.ValueRO.IsDead || shipState.ValueRO.IsEliminated)
                    continue;
                if (now < death.ValueRO.RespawnAtTime)
                    continue;
                ready.Add(entity);
            }

            for (int i = 0; i < ready.Length; i++)
            {
                Entity ship = ready[i];
                if (!em.Exists(ship) || !em.HasComponent<ShipState>(ship))
                    continue;

                TeamId team = em.GetComponentData<ShipState>(ship).Team;
                float3 from = em.HasComponent<LocalTransform>(ship)
                    ? em.GetComponentData<LocalTransform>(ship).Position
                    : float3.zero;

                bool placed = false;
                if (haveMap
                    && ShipHomeSpawnLogic.TryFindClosestFriendlyPlanet(
                        em, team, from, mapW, mapH, out int planetId)
                    && ShipHomeSpawnLogic.TryFindPlanetSpawnPosition(
                        em, planetId, orbitElapsed, out float3 spawnPos))
                {
                    placed = FinishRespawn(em, ship, spawnPos, keepLoadout: true);
                }

                if (!placed
                    && ShipHomeSpawnLogic.TryFindHomeSpawnPosition(em, team, orbitElapsed, out float3 homePos))
                    FinishRespawn(em, ship, homePos, keepLoadout: true);
            }

            ready.Dispose();
        }

        /// <summary>
        /// Shared reboot: optional loadout strip, MEGA restore, vitals, and death-state clear.
        /// Returns false when the hull vanished mid-pass.
        /// </summary>
        bool FinishRespawn(EntityManager em, Entity ship, float3 spawnPos, bool keepLoadout)
        {
            if (!em.Exists(ship) || !em.HasComponent<ShipState>(ship))
                return false;

            var shipState = em.GetComponentData<ShipState>(ship);

            // --- Hull gun stays with the ship ---
            // [TITAN-ORBIT] HullBulletBankIndex is the planet roll copied when this
            // family was first taken. Respawning at a different friendly world only
            // moves the pose. Do not copy that planet's BulletBankIndex here.

            // --- Death penalty: strip the whole loadout unless the player kept it ---
            // [TITAN-ORBIT] Cards + equipment share one pool. Watching a rewarded ad
            // (KeepLoadout) is the only way to keep them. Bonus slot capacity stays.
            // Clearing the buffers frees the slots. ShipLoadoutOccupancyPublishSystem
            // copies that empty count onto the ghost the same tick so the orbit menu
            // can buy again even if this owner's predicted buffer is slow to shrink.
            if (!keepLoadout)
                StripLoadoutForDeathPenalty(em, ship);

            // --- MEGA: restore L6 while still IsDead so clients do not flash the MEGA at spawn ---
            if (em.HasComponent<MegaShipState>(ship)
                && em.GetComponentData<MegaShipState>(ship).IsMega)
            {
                MegaShipStatApplyLogic.RestorePreviousHull(em, ship);
                shipState = em.GetComponentData<ShipState>(ship);
            }

            var kinematics = em.HasComponent<ShipKinematics>(ship)
                ? em.GetComponentData<ShipKinematics>(ship)
                : default;
            var orbitState = em.HasComponent<ShipOrbitState>(ship)
                ? em.GetComponentData<ShipOrbitState>(ship)
                : default;
            var territoryLatch = em.HasComponent<ShipTerritoryBoostLatch>(ship)
                ? em.GetComponentData<ShipTerritoryBoostLatch>(ship)
                : default;
            var transform = em.HasComponent<LocalTransform>(ship)
                ? em.GetComponentData<LocalTransform>(ship)
                : LocalTransform.FromPosition(spawnPos);

            RespawnShip(
                ref shipState,
                ref kinematics,
                ref orbitState,
                ref territoryLatch,
                ref transform,
                spawnPos);
            PeopleTransportEscortLogic.ClearAll(em, ship);

            em.SetComponentData(ship, shipState);
            if (em.HasComponent<ShipKinematics>(ship))
                em.SetComponentData(ship, kinematics);
            if (em.HasComponent<ShipOrbitState>(ship))
                em.SetComponentData(ship, orbitState);
            if (em.HasComponent<ShipTerritoryBoostLatch>(ship))
                em.SetComponentData(ship, territoryLatch);
            if (em.HasComponent<LocalTransform>(ship))
                em.SetComponentData(ship, transform);
            if (em.HasComponent<PhysicsVelocity>(ship))
                em.SetComponentData(ship, PhysicsVelocity.Zero);

            // --- Clear kill attribution only (match stats stay match-long) ---
            if (em.HasComponent<ShipCombatAttribution>(ship))
            {
                em.SetComponentData(ship, new ShipCombatAttribution
                {
                    LastDamagerNetworkId = 0,
                    LastDamageServerTime = 0f,
                    LastImpulseXZ = float2.zero,
                    LastImpulsePower = 0f,
                    LastSourceGhostId = 0,
                    LastSourceKind = 0,
                    LastSourcePosXZ = float2.zero,
                    LastSourceHasPos = 0,
                });
            }

            if (em.HasComponent<ShipDeathVfxState>(ship))
                em.SetComponentData(ship, new ShipDeathVfxState());

            if (em.HasComponent<ShipAutoClosestRespawn>(ship))
                em.RemoveComponent<ShipAutoClosestRespawn>(ship);
            em.RemoveComponent<ShipDeathState>(ship);
            return true;
        }

        /// <summary>
        /// Finds the ship ghost owned by this network id (<see cref="GhostOwner"/>).
        /// When a reconnect left two hulls on the same id, this is the newest one —
        /// the same hull <see cref="MoonOrbitStoreSystem"/> sells gear onto.
        /// The first query hit used to be stripped instead, so the menu kept reading
        /// a newer hull whose loadout was never cleared and every buy stayed blocked.
        /// </summary>
        bool TryFindShipForNetworkId(ref SystemState state, int networkId, out Entity ship)
        {
            ship = Entity.Null;
            if (networkId <= 0)
                return false;

            // Respawn clicks are rare (one per death), so walking the ship set here
            // is not a per-tick cost. Spawn tick, not query order, decides which hull is current.
            var em = state.EntityManager;
            foreach (var (owner, entity) in SystemAPI.Query<RefRO<GhostOwner>>()
                         .WithAll<ShipTag, ShipState>()
                         .WithEntityAccess())
            {
                if (owner.ValueRO.NetworkId != networkId)
                    continue;
                if (ship == Entity.Null || ShipGhostAge.IsNewerThan(em, entity, ship))
                    ship = entity;
            }

            return ship != Entity.Null;
        }

        /// <summary>
        /// Clears upgrade cards and store equipment, zeros rocket/mine counters, then
        /// reapplies hull stats so discarded ship-component meshes/stats drop.
        /// Does not touch <see cref="ShipLoadoutState.LoadoutBonusSlots"/>.
        /// </summary>
        static void StripLoadoutForDeathPenalty(EntityManager em, Entity ship)
        {
            // --- Empty both loadout buffers ---
            if (em.HasBuffer<EquippedCardElement>(ship))
                em.GetBuffer<EquippedCardElement>(ship).Clear();
            if (em.HasBuffer<EquippedEquipmentElement>(ship))
                em.GetBuffer<EquippedEquipmentElement>(ship).Clear();

            // --- Consumable counters live on the ghosted loadout struct ---
            if (em.HasComponent<ShipLoadoutState>(ship))
            {
                var loadout = em.GetComponentData<ShipLoadoutState>(ship);
                loadout.RocketCount = 0;
                loadout.MineCount = 0;
                em.SetComponentData(ship, loadout);
            }

            // --- Rebuild derived stats (same path as orbit-store discard) ---
            if (em.HasComponent<ShipState>(ship))
            {
                var shipState = em.GetComponentData<ShipState>(ship);
                ShipStatApplyLogic.ApplyToShip(
                    em, ship, shipState.Team, shipState.ShipLevel, shipState.BranchIndex);
            }
        }

        /// <summary>Restores ship to full vitals at spawn position with zero velocity.</summary>
        static void RespawnShip(
            ref ShipState ship,
            ref ShipKinematics kinematics,
            ref ShipOrbitState orbit,
            ref ShipTerritoryBoostLatch territoryLatch,
            ref LocalTransform transform,
            float3 spawnPos)
        {
            transform.Position = spawnPos;
            transform.Rotation = quaternion.identity;

            ship.Health = ship.MaxHealth;
            ship.CurrentGems = 0f;
            ship.CurrentPeople = 0;
            ship.CurrentEnergy = ship.MaxEnergy;
            ship.IsDead = false;
            ship.IsEliminated = false;
            ship.OverdriveLockout = false;
            ship.OverdriveBurstActive = false;
            kinematics.Velocity = float3.zero;
            kinematics.FormationHeading = float3.zero;
            float3 origin = spawnPos;
            origin.y = 0f;
            kinematics.FormationOrigin = origin;
            kinematics.FormationCenterSeeded = 1;
            orbit.OrbitPlanetId = 0;
            orbit.InOrbitRing = false;
            orbit.UsingOrbitMotor = false;
            orbit.OrbitLocked = false;
            orbit.IsTransferringPeople = false;
            // [TITAN-ORBIT] Drop sticky triangle boost so respawn does not keep a latched mult.
            ShipPhysicsDriveLogic.ClearTerritoryBoostLatch(ref territoryLatch);

            LogRespawn(ship.Team, spawnPos);
        }

        [Unity.Burst.BurstDiscard]
        static void LogRespawn(TeamId team, float3 position)
        {
            UnityEngine.Debug.Log($"[ShipRespawnSystem] Respawned {team} ship at {position}.");
        }
    }
}
