using System;
using System.Collections.Generic;
using TitanOrbit;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Entities;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-authoritative bullet simulation and ship firing. Runs after
    /// <see cref="PredictedFixedStepSimulationSystemGroup"/> (which contains
    /// <see cref="ShipPhysicsDriveSystem"/>) so muzzle positions use current transforms.
    /// <para>
    /// Multi-cannon fire uses <see cref="ShipWeaponFireLogic"/>. A full energy
    /// pool fires every ready barrel together. Each barrel waits
    /// <c>1 / fireRate</c>, times that bullet type's flat rate. Extra barrels
    /// add muzzles on that same rate; they do not speed the rate up, and ship
    /// level does not shorten the wait. A short energy pool pays only the
    /// cursor barrel, then steps. Empty mount buffer = unarmed.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Ships cannot fire while <see cref="ShipOrbitState.InOrbitRing"/> is true —
    /// orbit rings are movement / people-transport / tractor zones only. The same lock applies
    /// while <see cref="ShipMoonDockState.IsFullyLanded"/>: a muzzle inside the moon body
    /// would spawn a bolt that dies on the first segment and only show the impact flash.
    /// </para>
    /// <para>
    /// Starblast-style hardening vs asteroid tunneling:
    /// (1) same-frame spawn collide on the first <c>vel*dt</c> segment (not a bare point test —
    /// wing muzzles inside side rocks must not count); (2) substep advance when travel is large
    /// vs <see cref="GemEconomyConstants.MinAsteroidHitRadius"/>; (3) collide before lifetime cull.
    /// MEGA hulls use this same Phase B spawn + collide along barrel forward after
    /// <see cref="MegaShipAutoFireSystem"/> slews the mount. Do not spawn MEGA rounds
    /// in another system.
    /// </para>
    /// Broadcasts <see cref="BulletSpawnRpc"/> / <see cref="BulletHitRpc"/> via
    /// <see cref="BulletNetNotify"/>. Damage is server-only. Not Burst-compiled — managed notify.
    /// Each spawned projectile also shoves the firing hull opposite that bolt's
    /// muzzle via <see cref="ShipBulletRecoilApply"/> (damage / movement mass), and any
    /// bullet that hits a ship pushes that hull along the bullet's travel.
    /// </summary>
    // [ECS/DOTS] ShipPhysicsDriveSystem lives in PredictedFixedStepSimulationSystemGroup — cannot
    // UpdateAfter that sibling type from SimulationSystemGroup (Unity warns and ignores the attribute).
    // Ordering after the whole predicted fixed-step group keeps fire/hits after the drive tick.
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(PredictedFixedStepSimulationSystemGroup))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    public partial struct BulletSimulationSystem : ISystem
    {
        /// <summary>
        /// Reused per-tick shot plan — avoids allocating a new array for every armed ship.
        /// </summary>
        static readonly ShipWeaponFireLogic.MountShot[] s_ShotScratch =
            new ShipWeaponFireLogic.MountShot[ShipWeaponFireLogic.MaxShotsPerTick];

        /// <summary>
        /// Derived drone hit spheres for this tick (no drone ghosts — pose from equipment + ship).
        /// </summary>
        static readonly List<DroneHitTarget> s_DroneHitTargets = new List<DroneHitTarget>(64);

        /// <summary>
        /// Parked troop-transport spheres this tick. Rebuilt every tick from hull pose + seat id
        /// so a bolt that crosses a seat stops even when it has not reached the hull yet.
        /// </summary>
        static readonly List<EscortHitTarget> s_EscortHitTargets = new List<EscortHitTarget>(64);

        static readonly List<int> s_DroneRearScratch = new List<int>(8);
        static readonly List<int> s_DroneShieldScratch = new List<int>(8);
        static readonly List<int> s_DroneEnemyIdsScratch = new List<int>(16);
        static readonly Dictionary<int, float3> s_DroneEnemyPos = new Dictionary<int, float3>(16);
        static readonly Dictionary<int, DroneSwarmPositioning.ShieldAssignment> s_DroneShieldAssign =
            new Dictionary<int, DroneSwarmPositioning.ShieldAssignment>(8);

        /// <summary>Equipment slot of the winning drone hit (−1 when not a drone).</summary>
        static int s_BestDroneSlot = -1;

        static int s_TroopShipNetworkId;
        static byte s_TroopSeatId;
        static float s_TroopHealthAfter = -1f;
        static uint s_TroopSequence;

        /// <summary>Hull the last resolved hit pushed (0 = none), for the hit packet.</summary>
        static int s_ShipPushNetworkId;
        /// <summary>Velocity that push added.</summary>
        static float3 s_ShipPush;
        /// <summary>
        /// First tick that flies with a push made this tick. Bullets run after the flight
        /// step, so that is the next one.
        /// </summary>
        static uint s_ShipPushTick;

        /// <summary>Throttles expensive shield-sphere rebuilds.</summary>
        static int s_DroneHitRebuildCounter;

        /// <summary>
        /// Planetary defense hit spheres this tick (no turret ghosts — pose from planet + slot).
        /// </summary>
        static readonly List<PlanetaryDefenseHitTarget> s_DefenseHitTargets =
            new List<PlanetaryDefenseHitTarget>(64);

        /// <summary>Winning defense slot index (−1 when not a turret).</summary>
        static int s_BestDefenseSlot = -1;

        static PlanetShipFamilyConfig s_DefenseFamilyConfig;
        static PlanetaryDefenseConfig s_DefenseDefaultConfig;
        static bool s_DefenseConfigWarmed;

        EntityQuery _droneShipQuery;
        EntityQuery _allShipQuery;
        EntityQuery _asteroidHashQuery;
        EntityQuery _transportHashQuery;
        EntityQuery _defensePlanetQuery;
        EntityQuery _planetSweepQuery;

        /// <summary>Broadphase built once per tick — used by <see cref="TryResolveBulletHit"/>.</summary>
        BulletObstacleSpatialHash _obstacleHash;
        NativeList<int> _nearbyObstacles;
        NativeHashSet<int> _nearbySeen;

        /// <summary>Resources.Load once — Phase B used to call LoadDefault every tick.</summary>
        static BulletVfxBank s_CachedVfxBank;

        /// <summary>Require bullet singleton before ticking.</summary>
        public void OnCreate(ref SystemState state)
        {
            // [ECS/DOTS] RequireForUpdate — system skips OnUpdate until a bullet singleton exists.
            state.RequireForUpdate<ActiveBulletsTag>();

            _droneShipQuery = state.GetEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<GhostOwner>(),
                ComponentType.ReadOnly<EquippedEquipmentElement>());
            _allShipQuery = state.GetEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<GhostOwner>());
            _asteroidHashQuery = state.GetEntityQuery(
                ComponentType.ReadOnly<AsteroidTag>(),
                ComponentType.ReadOnly<AsteroidState>(),
                ComponentType.ReadOnly<LocalTransform>());
            _transportHashQuery = state.GetEntityQuery(
                ComponentType.ReadOnly<PeopleTransportTag>(),
                ComponentType.ReadOnly<PeopleTransportState>(),
                ComponentType.ReadOnly<LocalTransform>());
            _nearbyObstacles = new NativeList<int>(64, Allocator.Persistent);
            _nearbySeen = new NativeHashSet<int>(64, Allocator.Persistent);
            _defensePlanetQuery = state.GetEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(),
                ComponentType.ReadOnly<PlanetState>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<PlanetaryDefenseSlotElement>());
            _planetSweepQuery = state.GetEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(),
                ComponentType.ReadOnly<PlanetState>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<PlanetGemMoonState>());

            // [TITAN-ORBIT] Pull Upgrade Visual Scale Multiplier from the single Resources bank
            // so ScaleMultiplier on spawns matches designer Inspector values (client + server).
            var vfxBank = BulletVfxBank.LoadDefault();
            s_CachedVfxBank = vfxBank;
            if (vfxBank != null)
                BulletVisualScale.ActiveUpgradeVisualScaleMultiplier = vfxBank.UpgradeVisualScaleMultiplier;
        }

        /// <summary>Releases persistent broadphase scratch.</summary>
        public void OnDestroy(ref SystemState state)
        {
            if (_nearbyObstacles.IsCreated)
                _nearbyObstacles.Dispose();
            if (_nearbySeen.IsCreated)
                _nearbySeen.Dispose();
            if (_obstacleHash.IsCreated)
                _obstacleHash.Dispose();
        }

        /// <summary>
        /// Advance live bullets (hits + expiry), then spawn from Fire input on armed ships.
        /// New spawns run same-frame collide before entering the live buffer.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            // --- Singleton bullet buffers ---
            if (!SystemAPI.TryGetSingletonEntity<ActiveBulletsTag>(out var bulletEntity))
                return;

            if (!state.EntityManager.HasBuffer<BulletElement>(bulletEntity) ||
                !state.EntityManager.HasBuffer<BulletSpawnEventElement>(bulletEntity))
                return;

            var bullets = state.EntityManager.GetBuffer<BulletElement>(bulletEntity);
            var spawnEvents = state.EntityManager.GetBuffer<BulletSpawnEventElement>(bulletEntity);
            float dt = SystemAPI.Time.DeltaTime;
            // [UNITY] World elapsed — shield hit timestamps / regen cooldowns (not moon orbit phase).
            double serverElapsed = SystemAPI.Time.ElapsedTime;

            // [NETCODE] ECB for spawn/hit RPCs, gem expulsion, and first-hit burn buffers.
            // Playback after BulletElement mutations — never AddBuffer on EntityManager mid-loop.
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            BulletBankHitEffects.ClearPendingBurns();

            // --- Shared orbit clock for moon hit tests ---
            // [TITAN-ORBIT] Bullet vs moon must use ServerTick seconds (same as collider / visuals).
            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double moonElapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                : serverElapsed;
            s_ShipPushTick = 0;
            if (networkTime.ServerTick.IsValid)
            {
                NetworkTick pushTick = networkTime.ServerTick;
                pushTick.Increment();
                s_ShipPushTick = pushTick.TickIndexForValidTick;
            }

            // [TITAN-ORBIT] Map size for toroidal unwrap during swept collision tests.
            // Missing size = skip this tick (do not invent 1000×1000).
            if (!SystemAPI.TryGetSingleton<MapStateSingleton>(out var mapState) ||
                !ToroidalMapEcs.IsValidMapSize(mapState.MapWidth, mapState.MapHeight))
            {
                ecb.Dispose();
                return;
            }

            float mapW = mapState.MapWidth;
            float mapH = mapState.MapHeight;

            // Empty lobby: no live rounds and no hulls that can fire. Skip the 333-asteroid
            // hash (main never paid this). Phase B same-frame collide builds it lazily.
            if (bullets.Length == 0 && _allShipQuery.IsEmptyIgnoreFilter)
            {
                ecb.Dispose();
                return;
            }

            try
            {
            // --- Broadphase for ship / asteroid / transport sweeps ---
            // [TITAN-ORBIT] Built from MapStateSingleton size only when something can hit.
            // TryResolveBulletHit queries nearby cells instead of walking every rock.
            // TempJob: IJob.Run() cannot touch Allocator.Temp containers.
            if (bullets.Length > 0)
                EnsureObstacleHash(state.EntityManager, mapW, mapH);

            // Gem prefab for cargo spill after hull breaks (optional — damage still applies).
            Entity gemPrefab = Entity.Null;
            if (SystemAPI.TryGetSingleton<GamePrefabs>(out var gamePrefabs))
                gemPrefab = gamePrefabs.Gem;

            float gemSpawnServerTime = PlanetGemMoonOrbitClock.GetElapsedSecondsOrFallback(
                state.EntityManager, serverElapsed);

            // --- Planetary defense hit spheres ---
            // [TITAN-ORBIT] Rebuild every tick while bullets fly — few owned planets, and stale
            // spheres make “I shot the turret” feel random. Do not share the drone %3 throttle.
            // Built before shield drones so block walls can assign to enemy pads this tick.
            double droneTime = moonElapsed;
            DroneSwarmSimTime.Publish(droneTime);
            s_DroneHitRebuildCounter++;
            bool needDroneHits = bullets.Length > 0;
            EnsureDefenseConfigWarmed();
            if (needDroneHits)
            {
                using var defensePlanets = _defensePlanetQuery.ToEntityArray(Allocator.Temp);
                PlanetaryDefenseHitScan.RebuildTargets(
                    state.EntityManager, defensePlanets, mapW, mapH,
                    s_DefenseFamilyConfig, s_DefenseDefaultConfig, s_DefenseHitTargets);
            }
            else
            {
                s_DefenseHitTargets.Clear();
            }

            // --- Derived shield drone spheres (throttle — full rebuild is expensive) ---
            // [TITAN-ORBIT] Only needed when live bullets exist; rebuild every N ticks and reuse.
            if (needDroneHits && (s_DroneHitTargets.Count == 0 || (s_DroneHitRebuildCounter % 3) == 0))
            {
                using var droneShips = _droneShipQuery.ToEntityArray(Allocator.Temp);
                using var allShips = _allShipQuery.ToEntityArray(Allocator.Temp);
                DroneSwarmHitScan.RebuildTargets(
                    state.EntityManager, droneShips, allShips, droneTime, mapW, mapH,
                    s_DroneHitTargets, s_DroneRearScratch, s_DroneShieldScratch,
                    s_DroneEnemyIdsScratch, s_DroneEnemyPos, s_DroneShieldAssign,
                    s_DefenseHitTargets);
            }
            else if (!needDroneHits)
            {
                s_DroneHitTargets.Clear();
            }

            // --- Parked troop seats (every tick — they ride the hull) ---
            // [TITAN-ORBIT] In-flight hops are hash entries. Seated orbs are not: they sit
            // outside the hull, and BulletAdvanceJob used to fly through them until the
            // hull sphere scored. Pose is EvaluateEscortSwarmPose, same as the meshes.
            // Built even with an empty magazine so a same-frame spawn can clip a seat.
            {
                using var escortShips = _allShipQuery.ToEntityArray(Allocator.Temp);
                PeopleTransportEscortHitScan.RebuildSeatedTargets(
                    state.EntityManager, escortShips, droneTime, mapW, mapH, s_EscortHitTargets);
            }

            // --- Phase A: homing steer (managed), then Burst sweep ---
            for (int i = 0; i < bullets.Length; i++)
            {
                var b = bullets[i];
                if (b.Homing == 0 || b.TurnSpeedDeg <= 0.01f)
                    continue;

                bool hadLock = b.HomingHasLock != 0;
                if (RocketHomingTargeting.TryFindClosestTarget(
                        state.EntityManager, b.Position, b.OwnerTeam, b.OwnerNetworkId,
                        b.AcquireRange, mapW, mapH,
                        b.HomingLockPos, hadLock, out float3 lockPos,
                        includeOwner: TitanOrbitDebugFlags.IsSelfHarmArmed(b.Age)))
                {
                    b.HomingLockPos = lockPos;
                    b.HomingHasLock = 1;
                    float3 vel = b.Velocity;
                    RocketHomingLogic.TrySteerToward(
                        b.Position, ref vel, lockPos, b.TurnSpeedDeg, dt, mapW, mapH);
                    b.Velocity = vel;
                }
                else
                {
                    b.HomingHasLock = 0;
                }

                bullets[i] = b;
            }

            AdvanceLiveBulletsBurst(
                ref state, ref ecb, bulletEntity, bullets,
                gemPrefab, gemSpawnServerTime, dt, mapW, mapH, moonElapsed, serverElapsed);

            // Hit resolution may have destroyed entities — refresh before fire mutates the same buffers.
            bullets = state.EntityManager.GetBuffer<BulletElement>(bulletEntity);
            spawnEvents = state.EntityManager.GetBuffer<BulletSpawnEventElement>(bulletEntity);

            // --- Phase B: ship firing + same-frame spawn collide ---
            // [TITAN-ORBIT] Category Upgrade Visual Scale from the cached Resources bank.
            var vfxBankForScale = s_CachedVfxBank;

            foreach (var (input, weaponCfg, weaponState, shipState, kinematics, transform, ghostOwner, entity) in SystemAPI
                         .Query<RefRO<ShipInput>, RefRO<ShipWeaponConfig>, RefRW<ShipWeaponState>, RefRW<ShipState>, RefRO<ShipKinematics>, RefRO<LocalTransform>, RefRO<GhostOwner>>()
                         .WithAll<ShipTag>()
                         .WithEntityAccess())
            {
                if (shipState.ValueRO.IsDead)
                    continue;

                // --- Turret possession: Fire drives the pad, not ship mounts ---
                if (SystemAPI.HasComponent<ShipTurretControlState>(entity) &&
                    SystemAPI.GetComponentRO<ShipTurretControlState>(entity).ValueRO.IsControlling)
                    continue;

                // [TITAN-ORBIT] Empty mounts = intentional unarmed — no fire, no default muzzle.
                if (!SystemAPI.HasBuffer<ShipWeaponMountElement>(entity))
                    continue;

                var mounts = SystemAPI.GetBuffer<ShipWeaponMountElement>(entity);
                if (mounts.Length == 0)
                    continue;

                // --- Per-barrel ready delay (each barrel counts down its own shot) ---
                // [TITAN-ORBIT] The delay keeps ticking in orbit, while shocked, and while
                // Fire is up, so a square can be full before the next legal shot.
                // It does not spend hull energy. A shot spends energy only when it fires.
                ShipWeaponFireLogic.TickMountCooldowns(mounts, dt);

                bool isMega = SystemAPI.HasComponent<MegaShipState>(entity) &&
                              SystemAPI.GetComponentRO<MegaShipState>(entity).ValueRO.IsMega;
                bool ownerShocked = SystemAPI.HasComponent<ShipElectricShockState>(entity) &&
                                    SystemAPI.GetComponentRO<ShipElectricShockState>(entity).ValueRO
                                        .IsActive(serverElapsed);
                bool ownerInOrbit = SystemAPI.HasComponent<ShipOrbitState>(entity) &&
                                    SystemAPI.GetComponentRO<ShipOrbitState>(entity).ValueRO.InOrbitRing;
                // Fully landed hulls sit on the moon body. A shot from there dies at the
                // muzzle and only the impact flash shows. Takeoff clears IsFullyLanded.
                bool ownerLandedOnMoon = SystemAPI.HasComponent<ShipMoonDockState>(entity) &&
                                         SystemAPI.GetComponentRO<ShipMoonDockState>(entity).ValueRO.IsFullyLanded;
                // Held, not "pressed this tick": a client under 60 FPS skips commands.
                bool fireDown = input.ValueRO.IsFireDown();
                bool ownerMayFire = fireDown && !ownerShocked && !ownerInOrbit && !ownerLandedOnMoon;

                // The square fills on its own timer even when Fire is up, in orbit, or shocked.
                // Only the shot is blocked.
                if (!isMega && !fireDown)
                {
                    if (weaponState.ValueRO.LastFiredMountIndex >= 0)
                        weaponState.ValueRW.LastFiredMountIndex = -1;
                }

                // [TITAN-ORBIT] Family bank from ghosted loadout (ShipStatApplyLogic writes it).
                int bankIndex = 0;
                if (SystemAPI.HasComponent<ShipLoadoutState>(entity))
                    bankIndex = BulletBankFireResolve.ResolveFireBankIndex(
                        SystemAPI.GetComponentRO<ShipLoadoutState>(entity).ValueRO);

                int firePowerAbilityLv = 0;
                if (SystemAPI.HasComponent<ShipAttributeUpgradeState>(entity))
                    firePowerAbilityLv = SystemAPI.GetComponentRO<ShipAttributeUpgradeState>(entity).ValueRO.FirePower;
                int firePowerExtras = isMega
                    ? 0
                    : BulletBankCombatLogic.CountFirePowerExtraLevels(
                        shipState.ValueRO.ShipLevel, firePowerAbilityLv);
                float abilityEnergy = isMega
                    ? 0f
                    : BulletBankCombatLogic.GetAbilityEnergyDrain(bankIndex, firePowerExtras);
                // Keep one shot payable from a full clip. Heal / shock drain scales with
                // Extra Level and can exceed MaxEnergy — TryPlanFire then returns false
                // for every owned gun until the player dies and respawns.
                if (!isMega && shipState.ValueRO.MaxEnergy > 1.05f)
                    abilityEnergy = math.min(abilityEnergy, shipState.ValueRO.MaxEnergy - 1.05f);

                float energyRegen = 0f;
                if (SystemAPI.HasComponent<ShipVitalsConfig>(entity))
                    energyRegen = SystemAPI.GetComponentRO<ShipVitalsConfig>(entity).ValueRO
                        .EnergyRegenPerSecond;

                // Per-category Upgrade Visual Scale (default 1). Global category scale is applied
                // later in BulletVisualFactory — ScaleMultiplier is fire-power upgrade only.
                float categoryUpgradeScale = vfxBankForScale != null
                    ? vfxBankForScale.GetCategoryUpgradeVisualScaleMultiplier(bankIndex)
                    : 1f;

                float3 shipVel = kinematics.ValueRO.Velocity;
                shipVel.y = 0f;

                // Ready delay already ticked. A full pool fires every ready barrel
                // together; a short pool pays the cursor square and steps NextMountIndex.
                var arm = ShipWeaponArmState.Resolve(state.EntityManager, entity);
                if (isMega)
                {
                    bool megaKiller = SystemAPI.TryGetSingleton<ShipCommandRoleSnapshot>(out var megaRoles)
                                      && megaRoles.IsKiller(
                                          shipState.ValueRO.Team, ghostOwner.ValueRO.NetworkId);
                    var laser = state.World.GetExistingSystemManaged<CannonLaserCombatSystem>();
                    FireMegaReadyMountsAlongBarrel(
                        ref state, ref ecb, bulletEntity, entity,
                        mounts, ownerMayFire, input.ValueRO, weaponCfg.ValueRO,
                        ref weaponState.ValueRW, ref shipState.ValueRW,
                        transform.ValueRO, ghostOwner.ValueRO,
                        bankIndex, vfxBankForScale, shipVel,
                        dt, mapW, mapH, moonElapsed, serverElapsed,
                        gemPrefab, gemSpawnServerTime, energyRegen,
                        megaKiller, laser);
                    PublishShipReady(ref state, entity);
                    continue;
                }

                if (!ownerMayFire)
                {
                    PublishShipReady(ref state, entity);
                    continue;
                }

                float pooledEnergy = shipState.ValueRO.CurrentEnergy;
                // One bullet-type bonus for this hull. Not multiplied by barrel count.
                float bankRateMul = BulletBankCombatLogic.SingularFireRateMultiplier(bankIndex);
                bool fired = ShipWeaponFireLogic.TryPlanHybridShots(
                    ref pooledEnergy,
                    mounts,
                    in arm,
                    isMega: false,
                    weaponCfg.ValueRO.BulletDamage,
                    weaponCfg.ValueRO.FireRate,
                    abilityEnergy,
                    weaponState.ValueRO.NextMountIndex,
                    s_ShotScratch,
                    out int shotCount,
                    out int nextMountIndex,
                    bankRateMul);
                weaponState.ValueRW.NextMountIndex = nextMountIndex;
                shipState.ValueRW.CurrentEnergy = pooledEnergy;
                if (!fired)
                {
                    PublishShipReady(ref state, entity);
                    continue;
                }

                // [TITAN-ORBIT] Top killer: +5% damage, same energy. Snapshot rebuilt this tick.
                bool topKiller = SystemAPI.TryGetSingleton<ShipCommandRoleSnapshot>(out var killerRoles)
                                 && killerRoles.IsKiller(
                                     shipState.ValueRO.Team, ghostOwner.ValueRO.NetworkId);

                // --- Spawn each planned barrel with that mount’s own damage ---
                // Point mode yaws a spawn copy at the aim point (cursor, or the bot
                // target) while thrusting and while gliding, and only while that
                // point and the barrel sit in front of the nose. Forward mode
                // leaves the baked nose pose. The mount buffer keeps its rest pose either way.
                bool pointGuns = TitanOrbitDebugFlags.RegularShipGunsPoint;
                // Bot (and theatrical) lead is solved for inherited velocity. A moving
                // hull's world path is longer than the authored range, so the round
                // has to be allowed to finish that intercept. A player's cursor aim
                // stays on the short-gun cap.
                bool botLead = state.EntityManager.HasComponent<BotShipBrain>(entity);
                for (int shot = 0; shot < shotCount; shot++)
                {
                    var planned = s_ShotScratch[shot];
                    planned.Damage = TeamCommandRoleRules.ScaleFirePower(planned.Damage, topKiller);
                    int mountIdx = planned.MountIndex;
                    var mount = mounts[mountIdx];
                    float interceptDistance = 0f;
                    float3 mousePoint = default;
                    // Shared aim: Point-mode cursor yaw lives in ShipBulletFireAim so
                    // server bullets and client recoil prediction use the same ray.
                    ShipBulletFireAim.ResolveRegular(
                        in transform.ValueRO, in input.ValueRO, in mount, pointGuns, mapW, mapH,
                        out var fireMount, out float3 fireOrigin, out float3 fireForward);

                    bool aimedAtCursor = pointGuns
                        && MegaShipWeaponAim.TryGetOwnerMouseAimPoint(
                            in transform.ValueRO, in input.ValueRO, out mousePoint)
                        && MegaShipWeaponAim.IsInFrontOfHull(
                            in transform.ValueRO, mousePoint, mapW, mapH)
                        && MegaShipWeaponAim.TryGetMuzzleDirToMousePoint(
                            in transform.ValueRO, in mount, in input.ValueRO, mapW, mapH, out _)
                        && ShipBulletFireAim.ShotLeavesForward(in transform.ValueRO, fireForward);
                    if (aimedAtCursor)
                    {
                        float3 toMouse = ToroidalMapEcs.ShortestOffsetXZ(
                            fireOrigin, mousePoint, mapW, mapH);
                        toMouse.y = 0f;
                        interceptDistance = math.length(toMouse);
                        if (!math.isfinite(interceptDistance))
                            interceptDistance = 0f;
                    }

                    float fireRateMul = SpawnAndCollideShipBullet(
                        ref state, ref ecb, bulletEntity, entity, mountIdx,
                        fireOrigin, fireForward, planned.Damage,
                        weaponCfg.ValueRO, in fireMount, bankIndex, firePowerExtras,
                        categoryUpgradeScale, shipVel,
                        ghostOwner.ValueRO.NetworkId, (byte)shipState.ValueRO.Team,
                        shipState.ValueRO.ShipLevel,
                        dt, gemPrefab, gemSpawnServerTime, mapW, mapH,
                        moonElapsed, serverElapsed,
                        interceptDistance,
                        extendLeadForInheritedVelocity: botLead);

                    // The planner already spent the shot and restarted this barrel's delay.
                    _ = fireRateMul;
                }

                weaponState.ValueRW.LastFiredMountIndex = s_ShotScratch[shotCount - 1].MountIndex;
                PublishShipReady(ref state, entity);
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
            BulletBankHitEffects.FlushPendingBurns(state.EntityManager);
            }
            finally
            {
                if (_obstacleHash.IsCreated)
                    _obstacleHash.Dispose();
                _obstacleHash = default;
            }
        }

        /// <summary>
        /// MEGA Phase B: same <see cref="ResolveFirePose"/> + <see cref="SpawnAndCollideShipBullet"/>
        /// as regular hulls (barrel origin + barrel forward). Only the MEGA owner may fire.
        /// With Shift up, each projectile muzzle is aimed at the mouse point here —
        /// not only in <see cref="MegaShipAutoFireSystem"/> — so tracers and damage
        /// stay on the same ray when auto-aim is isolated. That holds while thrusting
        /// and while gliding when the cursor is in front of the nose; a shot that
        /// would leave backward falls back to the mount. While a player holds Shift,
        /// shots go to the mouse point, behind the nose included, or leave along the
        /// barrel auto-aim already turned when the GameManager checkbox is on. An AI
        /// titan's shots go to the point its brain chose, behind the nose included.
        /// Cannon lasers are not retargeted here. The mouse yaw
        /// is applied to a spawn copy only (mount pose stays independent). A full pool walks gun,
        /// laser, missile, sniper and fires every ready projectile on its own
        /// rate. A short pool still burns lasers, but only the cursor
        /// projectile may shoot, then the cursor steps.
        /// Lead intercept distance from <see cref="MegaShipAutoAimSlotElement"/> (or
        /// muzzle→aim point when a point is steering) grows <c>MaxDistance</c> so shots are
        /// not culled early.
        /// </summary>
        void FireMegaReadyMountsAlongBarrel(
            ref SystemState state,
            ref EntityCommandBuffer ecb,
            Entity bulletEntity,
            Entity mega,
            DynamicBuffer<ShipWeaponMountElement> mounts,
            bool ownerMayFire,
            in ShipInput input,
            in ShipWeaponConfig weaponCfg,
            ref ShipWeaponState weaponState,
            ref ShipState shipState,
            in LocalTransform transform,
            in GhostOwner ghostOwner,
            int fallbackBankIndex,
            BulletVfxBank vfxBankForScale,
            float3 shipVel,
            float dt,
            float mapW,
            float mapH,
            double moonElapsed,
            double serverElapsed,
            Entity gemPrefab,
            float gemSpawnServerTime,
            float energyRegen,
            bool topKiller,
            CannonLaserCombatSystem laser)
        {
            if (!ownerMayFire)
            {
                if (weaponState.LastFiredMountIndex >= 0)
                    weaponState.LastFiredMountIndex = -1;
                return;
            }

            var gunners = state.EntityManager.HasBuffer<MegaShipGunnerSlotElement>(mega)
                ? state.EntityManager.GetBuffer<MegaShipGunnerSlotElement>(mega)
                : default;
            ShipWeaponKind.RestoreMountKindsFromGhostedSlots(mounts, gunners);

            var arm = ShipWeaponArmState.Resolve(state.EntityManager, mega);
            _ = energyRegen;

            Span<int> order = stackalloc int[ShipWeaponFireLogic.MaxShotsPerTick];
            int orderCount = ShipWeaponFireLogic.BuildArmedStripOrder(
                mounts, in arm, order, skipCannonLasers: false);
            float energy = shipState.CurrentEnergy;
            bool anyLaser = false;
            for (int n = 0; n < orderCount; n++)
            {
                if (ShipWeaponKind.IsCannonLaser(mounts[order[n]], gunners, order[n]))
                {
                    anyLaser = true;
                    break;
                }
            }

            if (anyLaser && laser != null)
                laser.BeginLaserTick(mega, energy, shipState.MaxEnergy);

            var gate = ShipWeaponFireLogic.EvaluateHybridEnergy(
                energy, mounts, in arm, isMega: true,
                fallbackDamage: 0f, weaponCfg.FireRate, abilityEnergy: 0f,
                weaponState.NextMountIndex);
            bool cursorFired = false;

            float walk = math.max(0f, energy);
            float spend = walk;
            int shotCount = 0;
            // Default Titan gun keeps the firepower already stamped from its asset.
            // A family or gear-slot bank uses that weapon's base and per-extra at
            // a maxed level-7 ship: base + perExtra × 14. Regular ships never enter.
            bool titanFamilyGun = MegaShipStatApplyLogic.TryResolveTitanFamilyWeaponFirepower(
                state.EntityManager, mega, fallbackBankIndex,
                out float titanFamilyFirePower, out float titanFamilyBase, out float titanFamilyPer,
                out float titanFamilyFireRate, out float titanFamilyBulletSpeed, out float titanFamilyBulletRange);
            for (int n = 0; n < orderCount && shotCount < s_ShotScratch.Length; n++)
            {
                int i = order[n];
                var mount = mounts[i];
                float cost = ShipWeaponFireLogic.GetShotCost(
                    mount, isMega: true, 0f, weaponCfg.FireRate, 0f);
                if (ShipWeaponKind.IsCannonLaser(mount, gunners, i))
                {
                    ShipWeaponFireLogic.TryTakeSequentialSlot(ref walk, cost);
                    if (laser != null)
                    {
                        laser.TryContinuousBurn(
                            mega, i, in mount, ref spend, dt, mapW, mapH,
                            moonElapsed, serverElapsed, gemPrefab, gemSpawnServerTime,
                            topKiller, ref ecb);
                    }

                    continue;
                }

                // Short pool: only the cursor projectile may shoot.
                // A full pool fires every ready barrel on its own cadence.
                if (!gate.PoolCoversProjectiles
                    && (!gate.HasProjectile || i != gate.CursorMountIndex))
                    continue;

                if (!ShipWeaponFireLogic.TryTakeSequentialSlot(ref walk, cost))
                {
                    // A dry gun must not skip later cannons. Breaking here hid
                    // those beams and restarted the lock ramp on the same target.
                    continue;
                }

                if (mount.FireCooldown > 0.001f)
                    continue;

                int shotBank = ShotBankIndex(mount, fallbackBankIndex);
                bool familyGunBarrel = titanFamilyGun && ShipWeaponKind.UsesCycledBulletBank(mount);
                float shotRate = mount.FireRate;
                if (familyGunBarrel && titanFamilyFireRate > 0.01f)
                    shotRate = titanFamilyFireRate;
                float interval = ShipWeaponFireLogic.SingularProjectileInterval(
                    shotRate, weaponCfg.FireRate,
                    BulletBankCombatLogic.SingularFireRateMultiplier(shotBank));
                mount.FireCooldown = interval;
                mounts[i] = mount;
                spend -= cost;
                // Guns follow the B-key bank. Cannons, missiles, and snipers keep
                // the catalog numbers written on the mount.
                float shotDamage = mount.FirePower;
                if (familyGunBarrel)
                    shotDamage = titanFamilyFirePower;
                s_ShotScratch[shotCount++] = new ShipWeaponFireLogic.MountShot
                {
                    MountIndex = i,
                    Damage = shotDamage,
                    EnergyCost = cost,
                    CooldownSeconds = interval,
                };
                if (!gate.PoolCoversProjectiles && i == gate.CursorMountIndex)
                    cursorFired = true;
            }

            if (gate.HasProjectile)
            {
                if (gate.PoolCoversProjectiles)
                    weaponState.NextMountIndex = gate.FirstProjectileMount;
                else if (cursorFired)
                    weaponState.NextMountIndex = gate.NextMountAfterShot;
                else
                    weaponState.NextMountIndex = gate.CursorMountIndex;
            }

            shipState.CurrentEnergy = math.max(0f, spend);
            if (anyLaser && laser != null)
                laser.EndLaserTick(mega, shipState.CurrentEnergy);

            if (shotCount <= 0)
                return;

            int megaOwnerNet = ghostOwner.NetworkId;
            // Shift auto-targeting leaves both false: auto-aim already turned the mounts.
            bool pointAim = MegaShipWeaponAim.IsPointAim(in input);
            bool idleMouseAim = MegaShipWeaponAim.TryGetIdleMouseAimPoint(
                in transform, in input, mapW, mapH, out _);
            bool mouseAimShots = pointAim || idleMouseAim;

            var aims = state.EntityManager.HasBuffer<MegaShipAutoAimSlotElement>(mega)
                ? state.EntityManager.GetBuffer<MegaShipAutoAimSlotElement>(mega)
                : default;

            for (int shot = 0; shot < shotCount; shot++)
            {
                var planned = s_ShotScratch[shot];
                planned.Damage = TeamCommandRoleRules.ScaleFirePower(planned.Damage, topKiller);
                int m = planned.MountIndex;
                if (m < 0 || m >= mounts.Length)
                    continue;

                var mount = mounts[m];
                if (ShipWeaponKind.IsCannonLaser(mount, gunners, m))
                    continue;
                int mountBank = BulletBankFireResolve.ResolveMegaMountFireBank(
                    in mount, fallbackBankIndex);
                float categoryUpgradeScale = vfxBankForScale != null
                    ? vfxBankForScale.GetCategoryUpgradeVisualScaleMultiplier(mountBank)
                    : 1f;

                // [TITAN-ORBIT] Presentation overlays mouse-aim on a local copy.
                // AutoFire may be isolated (DisableMegaShipAutoFire) and then bake
                // LocalRotation stays hull-forward — tracers hit the cursor, sim does not.
                // Aim on a spawn copy only — do not persist that yaw onto the mount or a
                // NaN/degenerate mouse sample can stick FireCooldown + pose and mute the guns.
                var fireMount = mount;
                // Spawn copy only. The mount buffer keeps the asset firepower, so swapping
                // back to the default Titan gun uses that asset value again.
                if (titanFamilyGun && ShipWeaponKind.UsesCycledBulletBank(mount))
                {
                    fireMount.FirePower = titanFamilyFirePower;
                    fireMount.ReferenceFirePower = math.max(0.1f, titanFamilyBase);
                    fireMount.FirePowerPerExtraLevel = math.max(0f, titanFamilyPer);
                    if (titanFamilyFireRate > 0.01f)
                    {
                        fireMount.FireRate = titanFamilyFireRate;
                        fireMount.ReferenceFireRate = titanFamilyFireRate;
                    }
                    if (titanFamilyBulletSpeed > 0.01f)
                        fireMount.BulletSpeed = titanFamilyBulletSpeed;
                    if (titanFamilyBulletRange > 0.5f)
                        fireMount.BulletRange = titanFamilyBulletRange;
                }
                // Shared aim: mouse yaw lives in ShipBulletFireAim so recoil kicks
                // opposite the same barrel ray the bolt actually leaves on.
                ShipBulletFireAim.ResolveMega(
                    in transform, in input, in fireMount, mouseAimShots, idleMouseAim,
                    mapW, mapH, out fireMount, out float3 fireOrigin, out float3 fireForward);
                bool aimedAtCursor = mouseAimShots
                    && MegaShipWeaponAim.TryGetMuzzleDirToMousePoint(
                        in transform, in mount, in input, mapW, mapH, out _)
                    && (!idleMouseAim
                        || ShipBulletFireAim.ShotLeavesForward(in transform, fireForward));

                float interceptDistance = 0f;
                if ((pointAim || aimedAtCursor)
                    && MegaShipWeaponAim.TryGetOwnerMouseAimPoint(
                        in transform, in input, out float3 mousePoint))
                {
                    float3 toMouse = ToroidalMapEcs.ShortestOffsetXZ(
                        fireOrigin, mousePoint, mapW, mapH);
                    toMouse.y = 0f;
                    interceptDistance = math.length(toMouse);
                    if (!math.isfinite(interceptDistance))
                        interceptDistance = 0f;
                }
                else if (aims.IsCreated && m < aims.Length)
                {
                    interceptDistance = aims[m].InterceptDistance;
                    if (!math.isfinite(interceptDistance))
                        interceptDistance = 0f;
                }

                float fireRateMul = SpawnAndCollideShipBullet(
                    ref state, ref ecb, bulletEntity, mega, m,
                    fireOrigin, fireForward, planned.Damage,
                    weaponCfg, in fireMount, mountBank, firePowerExtras: 0,
                    categoryUpgradeScale, shipVel,
                    megaOwnerNet, (byte)shipState.Team,
                    shipState.ShipLevel,
                    dt, gemPrefab, gemSpawnServerTime, mapW, mapH,
                    moonElapsed, serverElapsed,
                    interceptDistance,
                    RocketHomingFire.IsRocketBank(mountBank) ? fireMount.BulletSpeed : 0f);
                if (!math.isfinite(fireRateMul) || fireRateMul < 0.05f)
                    fireRateMul = 0.05f;

                _ = fireRateMul;
            }

            weaponState.LastFiredMountIndex = s_ShotScratch[shotCount - 1].MountIndex;
        }

        /// <summary>
        /// True when a shot direction is not behind the hull nose.
        /// Straight off the beam still counts as forward.
        /// </summary>
        static bool ShotLeavesForward(in LocalTransform hull, float3 fireForward) =>
            ShipBulletFireAim.ShotLeavesForward(in hull, fireForward);

        /// <summary>
        /// Writes the server ready timers into the ghost buffer the arsenal HUD reads.
        /// Re-reads the mount buffer so a laser pulse written earlier this tick is included.
        /// </summary>
        static void PublishShipReady(ref SystemState state, Entity ship)
        {
            if (!state.EntityManager.HasBuffer<ShipWeaponMountElement>(ship)
                || !state.EntityManager.HasBuffer<ShipWeaponReadyElement>(ship))
                return;

            var mounts = state.EntityManager.GetBuffer<ShipWeaponMountElement>(ship);
            var ready = state.EntityManager.GetBuffer<ShipWeaponReadyElement>(ship);
            ShipWeaponFireLogic.PublishReadyTimers(mounts, ready);
        }

        /// <summary>
        /// Bullet type for this barrel's fire-rate nudge. Guns follow the hull
        /// B-key bank. Missiles and snipers keep the bank stamped on the mount.
        /// </summary>
        static int ShotBankIndex(in ShipWeaponMountElement mount, int hullBankIndex)
        {
            if (ShipWeaponKind.UsesCycledBulletBank(mount))
                return hullBankIndex;
            return mount.BulletBankIndex >= 0 ? mount.BulletBankIndex : hullBankIndex;
        }

        /// <summary>
        /// Shared muzzle resolve — same fallback as the old Phase B inline block.
        /// </summary>
        static void ResolveFirePose(
            in LocalTransform transform,
            in ShipWeaponMountElement mount,
            out float3 fireOrigin,
            out float3 fireForward)
        {
            ShipBulletFireAim.ResolveFirePose(
                in transform, in mount, out fireOrigin, out fireForward);
        }

        /// <summary>
        /// One ship/MEGA shot: modifiers, spawn RPC, same-frame <see cref="TryResolveBulletHit"/>.
        /// Misses stay in the live buffer for Phase A next tick — never advance twice this tick.
        /// After the live damage is known, shoves <paramref name="shipEntity"/> opposite
        /// <paramref name="fireForward"/> via <see cref="ShipBulletRecoilApply"/>.
        /// </summary>
        /// <param name="shipEntity">Hull that fired — receives the recoil kick.</param>
        float SpawnAndCollideShipBullet(
            ref SystemState state,
            ref EntityCommandBuffer ecb,
            Entity bulletEntity,
            Entity shipEntity,
            int mountIdx,
            float3 fireOrigin,
            float3 fireForward,
            float damage,
            in ShipWeaponConfig weaponCfg,
            in ShipWeaponMountElement mount,
            int bankIndex,
            int firePowerExtras,
            float categoryUpgradeScale,
            float3 shipVel,
            int ownerNetworkId,
            byte ownerTeam,
            int shipLevel,
            float dt,
            Entity gemPrefab,
            float gemSpawnServerTime,
            float mapW,
            float mapH,
            double moonElapsed,
            double serverElapsed,
            float interceptDistance = 0f,
            float homingFlightSpeedOverride = 0f,
            bool extendLeadForInheritedVelocity = false)
        {
            float fallbackRefDamage = weaponCfg.ReferenceBulletDamage > 0f
                ? weaponCfg.ReferenceBulletDamage
                : BulletVisualScale.DefaultReferenceBulletDamage;
            float refSpeed = weaponCfg.ReferenceBulletSpeed > 0f
                ? weaponCfg.ReferenceBulletSpeed
                : BulletVisualScale.DefaultReferenceBulletSpeed;
            float refDamage = mount.ReferenceFirePower > 0.01f
                ? mount.ReferenceFirePower
                : fallbackRefDamage;
            float muzzleSpeed = BulletShotMath.ResolveMuzzleSpeed(mount.BulletSpeed, weaponCfg.BulletSpeed);
            float refMuzzleSpeed = mount.BulletSpeed > 0.01f ? mount.BulletSpeed : refSpeed;
            float maxDistanceForLife = BulletShotMath.ResolveMaxDistance(
                mount.BulletRange, weaponCfg.BulletMaxDistance);
            float lifetime = mount.BulletSpeed > 0.01f
                ? math.max(0.25f, maxDistanceForLife / math.max(1f, muzzleSpeed))
                : weaponCfg.BulletLifetime;

            // Guns and snipers: fire power ÷ the Bullet VFX Bank reference.
            // Snipers then multiply by the catalog Weapon Sniper bank scale.
            // Missiles use the store-rocket size for this shot's fire power
            // (40 → 1, 60 → 1.2). Damage is unchanged.
            bool missileVisual = mount.WeaponKind == ShipWeaponKind.Missile;
            bool sniperVisual = mount.WeaponKind == ShipWeaponKind.Sniper;
            float authoredScale = missileVisual || sniperVisual
                ? ShipWeaponMountElement.ResolveAuthoredScale(in mount, weaponCfg.BulletScale)
                : 1f;
            var plan = BulletShotMath.Build(
                fireOrigin,
                fireForward,
                shipVel,
                damage,
                muzzleSpeed,
                weaponCfg.BulletMaxDistance,
                lifetime,
                weaponCfg.FireRate,
                mount.BulletRange,
                authoredScale,
                refDamage,
                refMuzzleSpeed,
                bankIndex,
                firePowerExtras,
                categoryUpgradeScale,
                missileVisual,
                sniperVisual);

            // --- Recoil: shove the hull opposite this bolt, scaled by live damage / mass ---
            // [TITAN-ORBIT] plan.Damage already includes killer bonus + bullet-bank type mul.
            ShipBulletRecoilApply.ApplyShot(
                state.EntityManager, shipEntity, fireForward, plan.Damage);

            byte homing = 0;
            float turnSpeedDeg = 0f;
            float acquireRange = 0f;
            if (RocketHomingFire.TryApply(
                    bankIndex, shipLevel, fireForward, ref plan,
                    out turnSpeedDeg, out acquireRange,
                    homingFlightSpeedOverride))
            {
                homing = 1;
            }

            // --- Lead flight budget (MEGA auto-aim) ---
            // [TITAN-ORBIT] Same bug planetary turrets had: intercept for a fleeing /
            // crossing target sits past current range. Without this, the sim culls the
            // round before it arrives and it looks like undershoot.
            // Rockets use catalog lifetime / unlimited travel — do not clamp them to
            // MaxBulletTravelDistance or they cannot chase.
            if (homing == 0 && interceptDistance > 0.5f)
            {
                float engage = plan.MaxDistance;
                float lead = PlanetaryDefenseAimMath.ComputeBulletMaxDistance(
                    engage, interceptDistance);
                if (extendLeadForInheritedVelocity)
                {
                    // Relative aim distance is muzzleSpeed × time. The spawned velocity
                    // is longer by the hull's own speed, and Traveled counts world units.
                    // Capping at the authored range retired the round on the way to a
                    // target the lead had already accepted — a miss only while moving.
                    float muzzlePlanar = math.length(plan.Velocity - shipVel);
                    float worldFlight = PlanetaryDefenseAimMath.ComputeInheritedVelocityTravel(
                        interceptDistance, muzzlePlanar, math.length(plan.Velocity));
                    lead = PlanetaryDefenseAimMath.ComputeBulletMaxDistance(engage, worldFlight);
                    // Three times the barrel, or the barrel plus a short chase. Not a
                    // map-wide tracer if the aim point is garbage.
                    float ceiling = math.max(engage * 3f, engage + 24f);
                    plan.MaxDistance = math.min(math.max(engage, lead), ceiling);
                }
                else
                {
                    // MEGA volleys were flying to the lead point with no cap (48u+).
                    // Cap extra lead on short guns; never cut a longer barrel (sniper 40)
                    // or the shot dies short of a lock the auto-aim already accepted.
                    plan.MaxDistance = MegaShipCatalog.ClampInterceptTravel(engage, lead);
                }

                if (plan.MaxDistance > engage + 0.01f)
                {
                    float planarMuzzleSpeed = math.length(plan.Velocity - shipVel);
                    if (planarMuzzleSpeed < 1f)
                        planarMuzzleSpeed = 1f;
                    plan.Lifetime = math.max(plan.Lifetime, plan.MaxDistance / planarMuzzleSpeed);
                }
            }

            uint sequence = BulletVfxBridge.NextSequence();
            var spawn = new BulletElement
            {
                Position = plan.Origin,
                Velocity = plan.Velocity,
                MaxDistance = plan.MaxDistance,
                Lifetime = plan.Lifetime,
                Damage = plan.Damage,
                OwnerNetworkId = ownerNetworkId,
                OwnerTeam = ownerTeam,
                Sequence = sequence,
                BankIndex = bankIndex,
                ScaleMultiplier = plan.VisualScale,
                FirePowerExtraLevels = firePowerExtras,
                Homing = homing,
                TurnSpeedDeg = turnSpeedDeg,
                AcquireRange = acquireRange,
            };

            var spawnEvents = state.EntityManager.GetBuffer<BulletSpawnEventElement>(bulletEntity);
            spawnEvents.Add(new BulletSpawnEventElement
            {
                SpawnPosition = spawn.Position,
                Velocity = spawn.Velocity,
                Lifetime = spawn.Lifetime,
                MaxDistance = spawn.MaxDistance,
                Damage = spawn.Damage,
                OwnerTeam = spawn.OwnerTeam,
                Sequence = spawn.Sequence,
                BankIndex = bankIndex,
                ScaleMultiplier = plan.VisualScale,
            });

            BulletNetNotify.SendSpawn(
                ref ecb,
                spawn,
                mountIdx,
                mount.FirePower,
                mount.ReferenceFirePower,
                mount.FirePowerPerExtraLevel);

            // --- Same-frame spawn collide (substepped — MEGA sniper + shipVel can skip a rock) ---
            EnsureObstacleHash(state.EntityManager, mapW, mapH);
            BulletFlight.GetStep(
                plan.Origin, plan.Velocity, dt, plan.MaxDistance, out float3 firstEnd, out int spawnSteps);
            float3 cursor = plan.Origin;
            bool spawnHit = false;
            float3 spawnHitPoint = firstEnd;
            float spawnAsteroidHealthAfter = -1f;
            int spawnAsteroidLayoutSlot = -1;
            int spawnPdPlanetId = 0;
            byte spawnPdSlotIndex = 0;
            float spawnPdHealthAfter = -1f;
            // Resolved hit damage (bullet-type bonus included). The spawn packet stays the raw shot.
            float spawnAppliedDamage = spawn.Damage;
            GatherHashedObstaclesForSegment(plan.Origin, firstEnd);
            for (int s = 0; s < spawnSteps; s++)
            {
                float3 next = BulletFlight.SubstepEnd(plan.Origin, firstEnd, s, spawnSteps);
                if (TryResolveBulletHit(
                        ref state, ecb, gemPrefab, gemSpawnServerTime,
                        in spawn, cursor, next, mapW, mapH, moonElapsed, serverElapsed,
                        out spawnHitPoint, out spawnAsteroidHealthAfter,
                        out spawnAsteroidLayoutSlot,
                        out spawnPdPlanetId, out spawnPdSlotIndex,
                        out spawnPdHealthAfter,
                        out spawnAppliedDamage,
                        hashedObstaclesAlreadyGathered: true))
                {
                    spawnHit = true;
                    break;
                }

                cursor = next;
            }

            var bullets = state.EntityManager.GetBuffer<BulletElement>(bulletEntity);
            if (spawnHit)
            {
                // Hit floats and VFX must show the bonus. The in-flight tracer already
                // left with the unscaled shot via SendSpawn.
                var hitReport = spawn;
                hitReport.Damage = spawnAppliedDamage;
                BulletNetNotify.SendHit(
                    ref ecb, hitReport, spawnHitPoint, spawnAsteroidHealthAfter,
                    spawnPdPlanetId, spawnPdSlotIndex, spawnPdHealthAfter,
                    mountIdx, spawnAsteroidLayoutSlot,
                    s_TroopShipNetworkId, s_TroopSeatId, s_TroopHealthAfter, s_TroopSequence,
                    s_ShipPushNetworkId, s_ShipPush, s_ShipPushTick);
            }
            else
            {
                bullets.Add(spawn);
            }

            return plan.FireRateMul;
        }

        /// <summary>
        /// Which body category won the nearest-hit scan for one bullet segment.
        /// Planet blocks without damage; the rest apply server-authoritative damage.
        /// </summary>
        enum BulletHitKind : byte
        {
            /// <summary>No intersection this segment.</summary>
            None = 0,
            /// <summary>Planet body — absorbs the bullet, no HP write.</summary>
            Planet = 1,
            /// <summary>Enemy gem-moon shield on a planet entity.</summary>
            Moon = 2,
            /// <summary>Enemy ship hull.</summary>
            Ship = 3,
            /// <summary>Asteroid rock (sets <see cref="AsteroidState.IsDestroyed"/> at 0 HP).</summary>
            Asteroid = 4,
            /// <summary>Enemy people transport.</summary>
            Transport = 5,
            /// <summary>
            /// Derived drone body (shield / fighter / mining). Damages equipment RemainingCharges.
            /// </summary>
            Drone = 6,
            /// <summary>
            /// Planetary defense turret on an owned planet (ghosted slot buffer HP).
            /// </summary>
            PlanetaryDefense = 7,
        }

        /// <summary>
        /// Burst-advances every live bullet, then applies managed hit Pass 2 + RPCs.
        /// </summary>
        void AdvanceLiveBulletsBurst(
            ref SystemState state,
            ref EntityCommandBuffer ecb,
            Entity bulletEntity,
            DynamicBuffer<BulletElement> bullets,
            Entity gemPrefab,
            float gemSpawnServerTime,
            float dt,
            float mapW,
            float mapH,
            double moonElapsed,
            double serverElapsed)
        {
            int n = bullets.Length;
            if (n <= 0)
                return;

            var jobBullets = new NativeArray<BulletElement>(n, Allocator.TempJob);
            var outcomes = new NativeArray<byte>(n, Allocator.TempJob);
            var hitPoints = new NativeArray<float3>(n, Allocator.TempJob);
            var stepFrom = new NativeArray<float3>(n, Allocator.TempJob);
            var stepTo = new NativeArray<float3>(n, Allocator.TempJob);
            var planets = new NativeList<BulletJobPlanet>(16, Allocator.TempJob);
            NativeArray<PlanetaryDefenseHitTarget> defense = default;
            NativeArray<DroneHitTarget> drones = default;
            NativeArray<EscortHitTarget> escorts = default;
            try
            {
                for (int i = 0; i < n; i++)
                    jobBullets[i] = bullets[i];

                using var planetStates = _planetSweepQuery.ToComponentDataArray<PlanetState>(Allocator.Temp);
                using var planetXfs = _planetSweepQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);
                using var moonStates = _planetSweepQuery.ToComponentDataArray<PlanetGemMoonState>(Allocator.Temp);
                for (int p = 0; p < planetStates.Length; p++)
                {
                    float scale = math.max(0.25f, planetXfs[p].Scale);
                    bool home = planetStates[p].IsHomePlanet;
                    planets.Add(new BulletJobPlanet
                    {
                        Position = planetXfs[p].Position,
                        Scale = scale,
                        MoonBodyRadius = PlanetGemMoonMath.GetMoonBodyRadiusWorld(scale, home),
                        MoonShieldRadius = PlanetGemMoonMath.GetMoonBulletHitRadiusWorld(
                            scale, home, moonStates[p].CurrentShield, attackerFriendlyToMoon: false),
                        PlanetLevel = planetStates[p].PlanetLevel,
                        PlanetId = planetStates[p].PlanetId,
                        Ownership = (byte)planetStates[p].Ownership,
                        IsHome = home,
                        HasMoon = true,
                    });
                }

                defense = new NativeArray<PlanetaryDefenseHitTarget>(
                    s_DefenseHitTargets.Count, Allocator.TempJob);
                for (int i = 0; i < s_DefenseHitTargets.Count; i++)
                    defense[i] = s_DefenseHitTargets[i];

                drones = new NativeArray<DroneHitTarget>(s_DroneHitTargets.Count, Allocator.TempJob);
                for (int i = 0; i < s_DroneHitTargets.Count; i++)
                    drones[i] = s_DroneHitTargets[i];

                escorts = new NativeArray<EscortHitTarget>(s_EscortHitTargets.Count, Allocator.TempJob);
                for (int i = 0; i < s_EscortHitTargets.Count; i++)
                    escorts[i] = s_EscortHitTargets[i];

                var job = new BulletAdvanceJob
                {
                    Dt = dt,
                    MapW = mapW,
                    MapH = mapH,
                    MoonElapsed = moonElapsed,
                    Bullets = jobBullets,
                    Outcomes = outcomes,
                    HitPoints = hitPoints,
                    StepFrom = stepFrom,
                    StepTo = stepTo,
                    Hash = _obstacleHash,
                    Nearby = _nearbyObstacles,
                    Seen = _nearbySeen,
                    Planets = planets.AsArray(),
                    Defense = defense,
                    Drones = drones,
                    Escorts = escorts,
                    AllowSelfHarmHits = TitanOrbitDebugFlags.SelfHarmRocketsAndMines ? (byte)1 : (byte)0,
                    SelfHarmArmDelay = TitanOrbitDebugFlags.SelfHarmArmDelaySeconds,
                };
                job.Run();

                for (int i = n - 1; i >= 0; i--)
                {
                    byte outcome = outcomes[i];
                    if (outcome == BulletAdvanceJob.OutcomeExpire)
                    {
                        bullets = state.EntityManager.GetBuffer<BulletElement>(bulletEntity);
                        bullets.RemoveAtSwapBack(i);
                        continue;
                    }

                    if (outcome == BulletAdvanceJob.OutcomeFly)
                    {
                        bullets = state.EntityManager.GetBuffer<BulletElement>(bulletEntity);
                        bullets[i] = jobBullets[i];
                        continue;
                    }

                    var b = jobBullets[i];
                    GatherHashedObstaclesForSegment(stepFrom[i], stepTo[i]);
                    if (TryResolveBulletHit(
                            ref state, ecb, gemPrefab, gemSpawnServerTime,
                            in b, stepFrom[i], stepTo[i], mapW, mapH, moonElapsed, serverElapsed,
                            out float3 hitPoint, out float asteroidHealthAfter,
                            out int asteroidLayoutSlot,
                            out int pdPlanetId, out byte pdSlotIndex, out float pdHealthAfter,
                            out float appliedDamage,
                            hashedObstaclesAlreadyGathered: true))
                    {
                        // Same packet the hull actually lost. Raw b.Damage skips the
                        // vs-asteroid / vs-ship / vs-moon row, so the float looked flat.
                        b.Damage = appliedDamage;
                        BulletNetNotify.SendHit(
                            ref ecb, b, hitPoint, asteroidHealthAfter,
                            pdPlanetId, pdSlotIndex, pdHealthAfter,
                            asteroidLayoutSlot: asteroidLayoutSlot,
                            troopShipNetworkId: s_TroopShipNetworkId,
                            troopSeatId: s_TroopSeatId,
                            troopHealthAfter: s_TroopHealthAfter,
                            troopSequence: s_TroopSequence,
                            shipPushNetworkId: s_ShipPushNetworkId,
                            shipPush: s_ShipPush,
                            shipPushTick: s_ShipPushTick);
                        bullets = state.EntityManager.GetBuffer<BulletElement>(bulletEntity);
                        bullets.RemoveAtSwapBack(i);
                    }
                    else
                    {
                        b.Position = stepTo[i];
                        b.Age += dt;
                        b.Traveled += math.distance(stepFrom[i], stepTo[i]);
                        bullets = state.EntityManager.GetBuffer<BulletElement>(bulletEntity);
                        bullets[i] = b;
                    }
                }
            }
            finally
            {
                if (jobBullets.IsCreated)
                    jobBullets.Dispose();
                if (outcomes.IsCreated)
                    outcomes.Dispose();
                if (hitPoints.IsCreated)
                    hitPoints.Dispose();
                if (stepFrom.IsCreated)
                    stepFrom.Dispose();
                if (stepTo.IsCreated)
                    stepTo.Dispose();
                if (planets.IsCreated)
                    planets.Dispose();
                if (defense.IsCreated)
                    defense.Dispose();
                if (drones.IsCreated)
                    drones.Dispose();
                if (escorts.IsCreated)
                    escorts.Dispose();
            }
        }

        /// <summary>
        /// Builds the asteroid/ship/transport hash once per tick, on first use.
        /// Empty ticks (no live bullets, no fire) never pay this — that is the
        /// mega-ships Docker cost <c>main</c> did not have.
        /// </summary>
        void EnsureObstacleHash(EntityManager em, float mapW, float mapH)
        {
            if (_obstacleHash.IsCreated)
                return;
            _obstacleHash = BulletObstacleSpatialHash.Build(
                em,
                _allShipQuery,
                _asteroidHashQuery,
                _transportHashQuery,
                mapW,
                mapH,
                Allocator.TempJob);
        }

        /// <summary>
        /// One hash gather for the whole [from, to] step. Substeps reuse this list.
        /// </summary>
        void GatherHashedObstaclesForSegment(float3 from, float3 to)
        {
            if (_obstacleHash.IsCreated && _nearbyObstacles.IsCreated && _nearbySeen.IsCreated)
                _obstacleHash.GatherAlongSegment(from, to, _nearbyObstacles, _nearbySeen);
        }

        /// <summary>
        /// Swept segment hit test + damage for planets, moons, ships, asteroids, transports.
        /// Shared by advance substeps and same-frame spawn collide.
        /// <para>
        /// [TITAN-ORBIT] Nearest contact along the segment wins (smallest t), matching
        /// <c>BulletCosmeticHitQuery.TryHitSegment</c>. Older code returned the first ECS-query
        /// intersection — that damaged rocks behind the aim target while client floats showed
        /// 0 HP on the front rock that never received server damage.
        /// </para>
        /// </summary>
        /// <param name="state">Server system state (vitals write / transport destroy).</param>
        /// <param name="ecb">Structural buffer for RPCs and ship gem expulsion spawns.</param>
        /// <param name="gemPrefab"><see cref="GamePrefabs.Gem"/> or Null when unavailable.</param>
        /// <param name="gemSpawnServerTime">Server elapsed for gem lifetime stamps.</param>
        /// <param name="b">Bullet dealing damage (OwnerTeam / Damage).</param>
        /// <param name="from">Segment start (unbounded XZ).</param>
        /// <param name="to">Segment end (unbounded XZ). Equal to <paramref name="from"/> = point test.</param>
        /// <param name="mapW">Toroidal map width.</param>
        /// <param name="mapH">Toroidal map height.</param>
        /// <param name="moonElapsed">ServerTick seconds for gem-moon orbit phase.</param>
        /// <param name="serverElapsed">World elapsed for shield hit timestamps.</param>
        /// <param name="hitPoint">Nearest contact along the segment when true.</param>
        /// <param name="asteroidHealthAfter">
        /// Asteroid Health after this hit, or &lt; 0 when the winner was not an asteroid.
        /// </param>
        /// <param name="planetaryDefensePlanetId">
        /// Stable planet id when a PD turret was damaged; 0 otherwise.
        /// </param>
        /// <param name="planetaryDefenseSlotIndex">Slot index when PlanetId &gt; 0.</param>
        /// <param name="planetaryDefenseHealthAfter">
        /// Turret Health after damage (0 = destroyed); &lt; 0 / unused when PlanetId is 0.
        /// </param>
        /// <param name="appliedDamage">
        /// Damage after the bullet type's vs-asteroid / vs-ship / vs-moon row.
        /// This is what HP lost. The hit float must print it, not the raw shot.
        /// </param>
        /// <returns>True when this segment scored a hit and applied damage (or planet block).</returns>
        bool TryResolveBulletHit(
            ref SystemState state,
            EntityCommandBuffer ecb,
            Entity gemPrefab,
            float gemSpawnServerTime,
            in BulletElement b,
            float3 from,
            float3 to,
            float mapW,
            float mapH,
            double moonElapsed,
            double serverElapsed,
            out float3 hitPoint,
            out float asteroidHealthAfter,
            out int asteroidLayoutSlot,
            out int planetaryDefensePlanetId,
            out byte planetaryDefenseSlotIndex,
            out float planetaryDefenseHealthAfter,
            out float appliedDamage,
            bool hashedObstaclesAlreadyGathered = false)
        {
            hitPoint = to;
            asteroidHealthAfter = -1f;
            // Until a real impact, report the shot as fired. Callers only read this on a hit.
            appliedDamage = b.Damage;
            asteroidLayoutSlot = -1;
            planetaryDefensePlanetId = 0;
            planetaryDefenseSlotIndex = 0;
            planetaryDefenseHealthAfter = -1f;

            BulletBankCombatLogic.TryGetProfile(b.BankIndex, out BulletBankProfile profile);
            bool healFriendly = BulletBankCombatLogic.HasHealFriendly(profile);

            // --- Pass 1: scan every obstacle, keep nearest contact (smallest segment t) ---
            // [TITAN-ORBIT] Do not apply damage inside the scan — a farther body must not win
            // just because its category or entity index appears earlier in the query.
            float bestT = float.MaxValue;
            float3 bestHit = to;
            var bestKind = BulletHitKind.None;
            Entity bestEntity = Entity.Null;
            s_BestDroneSlot = -1;
            s_BestDefenseSlot = -1;
            s_TroopShipNetworkId = 0;
            s_TroopSeatId = 0;
            s_TroopHealthAfter = -1f;
            s_TroopSequence = 0;
            s_ShipPushNetworkId = 0;
            s_ShipPush = float3.zero;

            // --- Planets + gem-moon shields ---
            foreach (var (planetState, planetTransform, moonState, planetEntity) in SystemAPI
                         .Query<RefRO<PlanetState>, RefRO<LocalTransform>, RefRO<PlanetGemMoonState>>()
                         .WithAll<PlanetTag>()
                         .WithEntityAccess())
            {
                float planetSize = math.max(0.25f, planetTransform.ValueRO.Scale);
                float3 planetPos = planetTransform.ValueRO.Position;

                // Planet body blocks the shot (no HP on planets — still stops the bullet).
                if (BulletCollision.SegmentHitsPlanetToroidal(
                        from, to, planetPos, planetSize, mapW, mapH, out float3 planetHit) &&
                    TryKeepNearestHit(from, to, planetHit, ref bestT, ref bestHit))
                {
                    bestKind = BulletHitKind.Planet;
                    bestEntity = planetEntity;
                }

                // --- Gem moon: body always blocks; friendly shields are pass-through ---
                // [TITAN-ORBIT] Allied shots fly through the shield bubble and only stop on the
                // solid moon (like a small asteroid). Enemy/neutral still collide with the shield
                // shell when it is up. Damage in Pass 2 early-outs on friendlies.
                var attackerTeam = (TeamId)b.OwnerTeam;
                bool friendlyMoon = PlanetGemMoonCombatLogic.IsTeamFriendlyToMoon(
                    planetState.ValueRO.Ownership, attackerTeam);
                float hitRadius = PlanetGemMoonMath.GetMoonBulletHitRadiusWorld(
                    planetSize,
                    planetState.ValueRO.IsHomePlanet,
                    moonState.ValueRO.CurrentShield,
                    attackerFriendlyToMoon: friendlyMoon);

                if (BulletCollision.SegmentHitsMoonNear(
                        from, to, planetPos, planetSize,
                        planetState.ValueRO.PlanetLevel, planetState.ValueRO.PlanetId, moonElapsed,
                        planetState.ValueRO.IsHomePlanet, hitRadius, mapW, mapH, out float3 moonHit) &&
                    TryKeepNearestHit(from, to, moonHit, ref bestT, ref bestHit))
                {
                    bestKind = BulletHitKind.Moon;
                    bestEntity = planetEntity;
                }
            }

            // --- Ships / asteroids / transports (spatial hash) ---
            // [TITAN-ORBIT] Map size from MapStateSingleton at hash build. Exact tests
            // are unchanged — only the candidate set is nearby cells, not the whole belt.
            if (_obstacleHash.IsCreated && _nearbyObstacles.IsCreated && _nearbySeen.IsCreated)
            {
                if (!hashedObstaclesAlreadyGathered)
                    _obstacleHash.GatherAlongSegment(from, to, _nearbyObstacles, _nearbySeen);
                bool wantShip = AllowsHitKind(b.DamageFilter, BulletHitKind.Ship);
                bool wantAsteroid = AllowsHitKind(b.DamageFilter, BulletHitKind.Asteroid);
                bool wantTransport = AllowsHitKind(b.DamageFilter, BulletHitKind.Transport);
                var em = state.EntityManager;
                for (int n = 0; n < _nearbyObstacles.Length; n++)
                {
                    var entry = _obstacleHash.Entries[_nearbyObstacles[n]];
                    switch (entry.Kind)
                    {
                        case BulletObstacleKind.Ship:
                            if (HasAlreadyConsideredHashedShip(n, entry.Entity))
                                break;
                            if (wantShip)
                                ConsiderHashedShip(
                                    em, in b, from, to, mapW, mapH, healFriendly, entry.Entity,
                                    ref bestT, ref bestHit, ref bestKind, ref bestEntity);
                            if (wantTransport &&
                                PeopleTransportEscortHitScan.TryKeepNearestEscortHitOnShip(
                                    em, entry.Entity, in b, from, to, mapW, mapH, moonElapsed,
                                    ref bestT, ref bestHit, out byte escortSeat, out float escortHp))
                            {
                                bestKind = BulletHitKind.Transport;
                                bestEntity = entry.Entity;
                                s_TroopShipNetworkId = em.HasComponent<GhostOwner>(entry.Entity)
                                    ? em.GetComponentData<GhostOwner>(entry.Entity).NetworkId
                                    : 0;
                                s_TroopSeatId = escortSeat;
                                s_TroopHealthAfter = escortHp;
                                s_TroopSequence = 0;
                            }
                            break;
                        case BulletObstacleKind.Asteroid:
                            if (wantAsteroid)
                                ConsiderHashedAsteroid(
                                    em, in b, from, to, mapW, mapH, entry.Entity,
                                    ref bestT, ref bestHit, ref bestKind, ref bestEntity);
                            break;
                        case BulletObstacleKind.Transport:
                            if (wantTransport)
                                ConsiderHashedTransport(
                                    em, in b, from, to, mapW, mapH, entry.Entity,
                                    ref bestT, ref bestHit, ref bestKind, ref bestEntity);
                            break;
                    }
                }
            }

            // --- Parked troop transports (deterministic seat on the hull) ---
            // [TITAN-ORBIT] Not gated on the ship hash. A seat outside the hull must win
            // when the segment crosses it before the hull, asteroid, or another body.
            if (AllowsHitKind(b.DamageFilter, BulletHitKind.Transport) &&
                PeopleTransportEscortHitScan.TryKeepNearestSeatedHit(
                    in b, from, to, mapW, mapH, s_EscortHitTargets,
                    ref bestT, ref bestHit, out int escortIdx))
            {
                EscortHitTarget hitEscort = s_EscortHitTargets[escortIdx];
                bestKind = BulletHitKind.Transport;
                bestEntity = hitEscort.ShipEntity;
                s_TroopShipNetworkId = hitEscort.OwnerNetworkId;
                s_TroopSeatId = hitEscort.SeatId;
                s_TroopHealthAfter = -1f;
                s_TroopSequence = 0;
            }

            // --- Derived drones (shield wall / escort bodies) ---
            // [TITAN-ORBIT] No PhysX — sphere tests vs EvaluateSlotPose centers rebuilt this tick.
            // Mining bolts pass through enemy drones; fighters can still clip escort HP.
            if (AllowsHitKind(b.DamageFilter, BulletHitKind.Drone) &&
                DroneSwarmHitScan.TryKeepNearestDroneHit(
                    in b, from, to, mapW, mapH, s_DroneHitTargets,
                    ref bestT, ref bestHit, out int droneIdx))
            {
                DroneHitTarget hitDrone = s_DroneHitTargets[droneIdx];
                bestKind = BulletHitKind.Drone;
                bestEntity = hitDrone.ShipEntity;
                s_BestDroneSlot = hitDrone.SlotIndex;
            }

            // --- Planetary defense turrets (derived spheres on owned planets) ---
            // Scan even when a nearer planet-body hit already won — PreferDefenseOverPlanetBody
            // below lets pad shots land instead of dying on the hull behind the turret.
            float defenseBestT = float.MaxValue;
            float3 defenseBestHit = to;
            int defenseIdx = -1;
            if (AllowsHitKind(b.DamageFilter, BulletHitKind.PlanetaryDefense) &&
                PlanetaryDefenseHitScan.TryKeepNearestTurretHit(
                    in b, from, to, mapW, mapH, s_DefenseHitTargets,
                    ref defenseBestT, ref defenseBestHit, out defenseIdx) &&
                defenseIdx >= 0)
            {
                bool takeDefense = defenseBestT <= bestT;
                if (!takeDefense &&
                    bestKind == BulletHitKind.Planet &&
                    bestEntity == s_DefenseHitTargets[defenseIdx].PlanetEntity)
                {
                    // Same planet: planet chord was slightly nearer than the pad sphere, but the
                    // shot was clearly meant for the turret (common when aiming at the mesh).
                    takeDefense = PlanetaryDefenseHitScan.PreferDefenseOverPlanetBody(
                        defenseBestT, bestT);
                }

                if (takeDefense)
                {
                    bestT = defenseBestT;
                    bestHit = defenseBestHit;
                    bestKind = BulletHitKind.PlanetaryDefense;
                    bestEntity = s_DefenseHitTargets[defenseIdx].PlanetEntity;
                    s_BestDefenseSlot = s_DefenseHitTargets[defenseIdx].SlotIndex;
                }
            }

            // --- No intersection ---
            if (bestKind == BulletHitKind.None || bestEntity == Entity.Null)
                return false;

            // A troop seat can win the scan and then lose to something nearer. Its ids would
            // still fill the hit packet, and a ship hit has no other slot for its push.
            if (bestKind != BulletHitKind.Transport)
            {
                s_TroopShipNetworkId = 0;
                s_TroopSeatId = 0;
                s_TroopHealthAfter = -1f;
                s_TroopSequence = 0;
            }

            // --- Pass 2: apply damage (or planet block) only to the nearest winner ---
            hitPoint = bestHit;
            // --- Target bonus ---
            // Fire time only applies the flat fire-power row (every target). The
            // vs-asteroid / vs-ship / vs-moon ability waits until we know what we hit.
            // appliedDamage is what HP loses and what the hit float must print.
            float hitDamage = BulletBankCombatLogic.ResolveHitDamage(
                profile, BulletBankAbilityTargeting.FromHitKind((byte)bestKind), b.Damage,
                b.FirePowerExtraLevels);
            appliedDamage = hitDamage;

            // Heal mode: allies gain HP; enemy ships / drones / PD / moons / transports take
            // no damage and no on-hit status. Asteroids still take full damage.
            if (healFriendly && bestKind != BulletHitKind.Asteroid)
            {
                if (bestKind == BulletHitKind.Ship &&
                    state.EntityManager.HasComponent<ShipState>(bestEntity))
                {
                    var writable = SystemAPI.GetComponentRW<ShipState>(bestEntity);
                    ref var ship = ref writable.ValueRW;
                    if (ship.Team == (TeamId)b.OwnerTeam && !ship.IsDead)
                    {
                        float heal = BulletBankCombatLogic.GetHealFriendlyAmount(
                            profile, b.FirePowerExtraLevels)
                            * BulletBankHitEffects.ResolveStrengthScale(b.StrengthScale);
                        if (heal > 0f)
                        {
                            float before = ship.Health;
                            ship.Health = math.min(ship.MaxHealth, before + heal);
                            int targetNet = 0;
                            if (state.EntityManager.HasComponent<GhostOwner>(bestEntity))
                                targetNet = state.EntityManager.GetComponentData<GhostOwner>(bestEntity).NetworkId;
                            ShipHonorStatsLogic.RecordHeal(
                                state.EntityManager, b.OwnerNetworkId, targetNet, ship.Health - before);
                        }
                    }
                }

                return true;
            }

            switch (bestKind)
            {
                case BulletHitKind.Planet:
                    // Body absorbs the round — no component write.
                    TrySpawnWell(ref state, hitPoint, profile, serverElapsed, mapW, mapH, in b, ecb, gemPrefab, hitDamage, bestEntity);
                    return true;

                case BulletHitKind.Moon:
                {
                    // Gem-moon shield lives on the planet entity (same as bake / orbit systems).
                    // Bullet always stops here (friendly or not). ApplyBulletDamage no-ops on
                    // same-team moons so home moons block without taking HP.
                    if (!state.EntityManager.HasComponent<PlanetGemMoonState>(bestEntity) ||
                        !state.EntityManager.HasComponent<PlanetState>(bestEntity))
                    {
                        TrySpawnWell(ref state, hitPoint, profile, serverElapsed, mapW, mapH, in b, ecb, gemPrefab, hitDamage, bestEntity);
                        return true;
                    }

                    var moon = state.EntityManager.GetComponentData<PlanetGemMoonState>(bestEntity);
                    var planet = state.EntityManager.GetComponentData<PlanetState>(bestEntity);
                    // Body hits (shield already spent) knock the planet's stored gems out.
                    float planetGems = planet.CurrentGems;
                    PlanetGemMoonCombatLogic.ApplyBulletDamage(
                        ref moon,
                        ref planetGems,
                        hitDamage,
                        (TeamId)b.OwnerTeam,
                        planet.Ownership,
                        serverElapsed,
                        ecb,
                        gemPrefab,
                        hitPoint,
                        b.Sequence ^ (uint)bestEntity.Index,
                        gemSpawnServerTime);
                    planet.CurrentGems = planetGems;
                    state.EntityManager.SetComponentData(bestEntity, planet);
                    state.EntityManager.SetComponentData(bestEntity, moon);
                    TrySpawnWell(ref state, hitPoint, profile, serverElapsed, mapW, mapH, in b, ecb, gemPrefab, hitDamage, bestEntity);
                    return true;
                }

                case BulletHitKind.Ship:
                {
                    // [TITAN-ORBIT] Hull first, leftover damage spills gems 1:1; death only when both empty.
                    var writable = SystemAPI.GetComponentRW<ShipState>(bestEntity);
                    ref var ship = ref writable.ValueRW;

                    // Fully moon-docked ships are immune (same as legacy Starship).
                    bool moonImmune = false;
                    if (state.EntityManager.HasComponent<ShipMoonDockState>(bestEntity))
                    {
                        var moonDock = state.EntityManager.GetComponentData<ShipMoonDockState>(bestEntity);
                        moonImmune = moonDock.MoonPlanetId != 0 &&
                                     moonDock.LandingProgress >= GemEconomyConstants.MoonLandingCompleteThreshold;
                    }

                    // --- HealFriendly: ally hulls gain HP instead of taking damage ---
                    if (healFriendly && ship.Team == (TeamId)b.OwnerTeam)
                    {
                        float heal = BulletBankCombatLogic.GetHealFriendlyAmount(profile, b.FirePowerExtraLevels)
                            * BulletBankHitEffects.ResolveStrengthScale(b.StrengthScale);
                        if (heal > 0f && !ship.IsDead)
                        {
                            float before = ship.Health;
                            ship.Health = math.min(ship.MaxHealth, before + heal);
                            int targetNet = 0;
                            if (state.EntityManager.HasComponent<GhostOwner>(bestEntity))
                                targetNet = state.EntityManager.GetComponentData<GhostOwner>(bestEntity).NetworkId;
                            ShipHonorStatsLogic.RecordHeal(
                                state.EntityManager, b.OwnerNetworkId, targetNet, ship.Health - before);
                        }
                        TrySpawnWell(ref state, hitPoint, profile, serverElapsed, mapW, mapH, in b, ecb, gemPrefab, hitDamage, bestEntity);
                        return true;
                    }

                    float health = ship.Health;
                    float gems = ship.CurrentGems;
                    bool isDead = ship.IsDead;
                    bool selfHarmHit = TitanOrbitDebugFlags.IsHomingSelfHarmArmed(b.Homing, b.Age);
                    var damageTeam = selfHarmHit && ship.Team == (TeamId)b.OwnerTeam
                        ? TeamId.None
                        : (TeamId)b.OwnerTeam;
                    var result = ShipDamageLogic.ApplyHullAndGemDamage(
                        ref health,
                        ref gems,
                        ref isDead,
                        CardEffectQuery.ScaleIncomingDamage(state.EntityManager, bestEntity, hitDamage),
                        ship.Team,
                        damageTeam,
                        gemExpulsionPerHullDamage: ShipDamageLogic.ExcessDamageGemExpulsionPerHullDamage,
                        isImmune: moonImmune);

                    ship.Health = health;
                    ship.CurrentGems = gems;
                    ship.IsDead = isDead;

                    float hullLost = -result.HealthDelta;
                    if (hullLost > 0.0001f)
                    {
                        ShipHonorStatsLogic.RecordHullLoss(
                            state.EntityManager,
                            bestEntity,
                            b.OwnerNetworkId,
                            ship.Team,
                            damageTeam,
                            hullLost,
                            ram: false);
                    }

                    // Cargo spilled after the hull is already empty is still a hit.
                    if ((result.AppliedHullDamage || result.GemsToExpel > 0.0001f) &&
                        state.EntityManager.HasComponent<ShipVitalsState>(bestEntity))
                    {
                        var vitals = state.EntityManager.GetComponentData<ShipVitalsState>(bestEntity);
                        vitals.LastHullDamageTime = serverElapsed;
                        state.EntityManager.SetComponentData(bestEntity, vitals);
                    }

                    // --- Kill attribution (last damager for ShipMatchStats.Kills) ---
                    // [TITAN-ORBIT] Stamp whenever real damage landed so ShipDeathRecordingSystem
                    // can credit the bullet owner even if death happens on a later gem-spill hit.
                    if (result.AppliedHullDamage || result.GemsToExpel > 0.0001f || result.BecameDead)
                    {
                        float2 impulse = new float2(b.Velocity.x, b.Velocity.z);
                        ShipMatchStatsLogic.ClassifyBulletSource(in b, out byte sourceKind, out int sourceGhost);
                        float2 sourcePos = new float2(b.Position.x, b.Position.z);
                        if (sourceKind == (byte)DeathVfxSourceKind.Turret &&
                            math.lengthsq(b.SourceOriginXZ) > 1e-6f)
                            sourcePos = b.SourceOriginXZ;
                        ShipMatchStatsLogic.SetLastDamager(
                            state.EntityManager,
                            bestEntity,
                            b.OwnerNetworkId,
                            (float)serverElapsed,
                            impulse,
                            hitDamage,
                            sourceEntity: default,
                            sourceKind: sourceKind,
                            sourceGhostId: sourceGhost,
                            sourcePosXZ: sourcePos,
                            hasSourcePos: true);
                    }

                    if (result.GemsToExpel > 0.0001f &&
                        state.EntityManager.HasComponent<LocalTransform>(bestEntity))
                    {
                        float3 shipPos = state.EntityManager.GetComponentData<LocalTransform>(bestEntity).Position;
                        // [TITAN-ORBIT] Stamp GhostOwner.NetworkId so the hit ship cannot reclaim
                        // spilled gems until GemExplosionSettings.SelfPickupBlockSeconds elapses.
                        int sourceNetworkId = 0;
                        if (state.EntityManager.HasComponent<GhostOwner>(bestEntity))
                            sourceNetworkId = state.EntityManager.GetComponentData<GhostOwner>(bestEntity).NetworkId;

                        // Legacy bullet expulsion intensity default was 0.5.
                        ShipGemExpulsion.SpawnFromDamage(
                            ecb,
                            gemPrefab,
                            shipPos,
                            result.GemsToExpel,
                            intensity: 0.5f,
                            salt: (uint)(bestEntity.Index * 19349663) ^ (uint)(serverElapsed * 1000.0),
                            gemSpawnServerTime,
                            sourceNetworkId,
                            ShipGemExpulsion.ResolveSpillHullRadius(state.EntityManager, bestEntity));
                    }

                    if (!moonImmune && !ship.IsDead)
                    {
                        // --- Impact: push the hit hull along the bullet's travel ---
                        // [TITAN-ORBIT] b.Damage is the number the shooter's recoil used, so
                        // ImpactImpulseMultiplier is exactly "times the recoil". The vs-ship
                        // bonus in hitDamage changes HP only.
                        s_ShipPush = ShipBulletRecoilApply.ApplyImpact(
                            state.EntityManager, bestEntity, b.Velocity, b.Damage);
                        if (state.EntityManager.HasComponent<GhostOwner>(bestEntity))
                            s_ShipPushNetworkId =
                                state.EntityManager.GetComponentData<GhostOwner>(bestEntity).NetworkId;

                        float3 shipPosForFx = state.EntityManager.HasComponent<LocalTransform>(bestEntity)
                            ? state.EntityManager.GetComponentData<LocalTransform>(bestEntity).Position
                            : hitPoint;
                        s_ShipPush += BulletBankHitEffects.ApplyShipOnHit(
                            state.EntityManager, ecb, bestEntity, in b, hitPoint, shipPosForFx,
                            profile, serverElapsed, mapW, mapH);
                    }

                    TrySpawnWell(ref state, hitPoint, profile, serverElapsed, mapW, mapH, in b, ecb, gemPrefab, hitDamage, bestEntity);
                    return true;
                }

                case BulletHitKind.Asteroid:
                {
                    // [TITAN-ORBIT] Health → 0 sets IsDestroyed; AsteroidDestructionSystem despawns
                    // (also accepts Health<=0 alone so a missed flag cannot leave zombies).
                    var asteroid = state.EntityManager.GetComponentData<AsteroidState>(bestEntity);
                    if (asteroid.IsDestroyed || asteroid.Health <= 0f)
                    {
                        // Still report 0 so clients can hide a lingering proxy.
                        asteroidHealthAfter = 0f;
                        asteroidLayoutSlot = AsteroidLayoutSlot.Read(state.EntityManager, bestEntity);
                        // [PHYSICS] A 0-HP zombie that missed DestroyEntity still blocks the hull.
                        AsteroidDeathPhysics.QueueStripColliders(ecb, state.EntityManager, bestEntity);
                        return true;
                    }

                    float healthBefore = asteroid.Health;
                    asteroid.Health -= hitDamage;
                    // [TITAN-ORBIT] Destroy yellow / blue extras use last interactor ∩ mask / title.
                    asteroid.LastInteractTeam = (TeamId)b.OwnerTeam;
                    asteroid.LastInteractNetworkId = b.OwnerNetworkId;
                    if (asteroid.Health <= 0f)
                    {
                        asteroid.Health = 0f;
                        asteroid.IsDestroyed = true;
                    }

                    // Publish post-hit HP on BulletHitRpc — ghost snapshots lag MaxSendRate.
                    asteroidHealthAfter = asteroid.Health;
                    asteroidLayoutSlot = AsteroidLayoutSlot.Read(state.EntityManager, bestEntity);
                    state.EntityManager.SetComponentData(bestEntity, asteroid);
                    AsteroidDamageCredit.Record(
                        state.EntityManager, bestEntity, b.OwnerNetworkId, healthBefore - asteroid.Health);

                    // [PHYSICS] Lethal hits drop the hull immediately. Waiting for
                    // AsteroidDestructionSystem left a server PhysX sphere after the client hid
                    // the mesh — the predicted ship then reconciled into empty space.
                    if (asteroid.IsDestroyed || asteroid.Health <= 0.01f)
                        AsteroidDeathPhysics.QueueStripColliders(ecb, state.EntityManager, bestEntity);
                    else if (profile != null &&
                             profile.TryGetResolvedAbility(
                                 BulletBankAbilityType.BurnOverTime, b.FirePowerExtraLevels,
                                 out BulletBankAbility asteroidBurn) &&
                             asteroidBurn != null)
                        BulletBankHitEffects.ApplyAsteroidBurn(
                            state.EntityManager, ecb, bestEntity, asteroidBurn, in b, hitPoint,
                            state.EntityManager.HasComponent<LocalTransform>(bestEntity)
                                ? state.EntityManager.GetComponentData<LocalTransform>(bestEntity).Position
                                : hitPoint,
                            serverElapsed, mapW, mapH);

                    TrySpawnWell(ref state, hitPoint, profile, serverElapsed, mapW, mapH, in b, ecb, gemPrefab, hitDamage, bestEntity);
                    return true;
                }

                case BulletHitKind.Transport:
                {
                    if (state.EntityManager.HasComponent<PeopleTransportState>(bestEntity))
                    {
                        var t = state.EntityManager.GetComponentData<PeopleTransportState>(bestEntity);
                        t.Health -= hitDamage;
                        s_TroopSequence = t.Sequence;
                        s_TroopShipNetworkId = 0;
                        s_TroopSeatId = 0;
                        if (t.Health <= 0f)
                        {
                            s_TroopHealthAfter = 0f;
                            PeopleTransportSimulationSystem.DestroyFromBulletDamage(ref state, bestEntity, t);
                        }
                        else
                        {
                            s_TroopHealthAfter = t.Health;
                            state.EntityManager.SetComponentData(bestEntity, t);
                        }
                    }
                    else
                    {
                        // Seated seat on the owning ship. Seat id 0 is a real slot.
                        float after = PeopleTransportEscortLogic.ApplyDamage(
                            state.EntityManager, bestEntity, s_TroopSeatId, hitDamage);
                        s_TroopHealthAfter = after;
                        s_TroopSequence = 0;
                        if (after <= 0.01f)
                            PeopleTransportEscortHitScan.DisableSeatedTarget(
                                s_EscortHitTargets, bestEntity, s_TroopSeatId);
                    }

                    TrySpawnWell(ref state, hitPoint, profile, serverElapsed, mapW, mapH, in b, ecb, gemPrefab, hitDamage, bestEntity);
                    return true;
                }

                case BulletHitKind.Drone:
                {
                    // RemainingCharges is ghosted drone HP (store GetDroneMaxHp). 0 HP
                    // RemoveAt the equipment row so the LOADOUT / gear slot is free.
                    // s_DroneHitTargets is patched so later bullets this tick keep valid indices.
                    DroneSwarmHitScan.ApplyDamageToDroneSlot(
                        state.EntityManager, bestEntity, s_BestDroneSlot, hitDamage, s_DroneHitTargets);
                    TrySpawnWell(ref state, hitPoint, profile, serverElapsed, mapW, mapH, in b, ecb, gemPrefab, hitDamage, bestEntity);
                    return true;
                }

                case BulletHitKind.PlanetaryDefense:
                {
                    // [TITAN-ORBIT] Slot HP → 0 resets to empty placeholder (rebuild with gems).
                    // Occupied pads copy the same hit onto the piloting ship — the hull is
                    // stowed, so it is not a separate bullet target.
                    ShipMatchStatsLogic.ClassifyBulletSource(in b, out byte pdSourceKind, out int pdSourceGhost);
                    float2 pdSourcePos = new float2(b.Position.x, b.Position.z);
                    if (pdSourceKind == (byte)DeathVfxSourceKind.Turret &&
                        math.lengthsq(b.SourceOriginXZ) > 1e-6f)
                        pdSourcePos = b.SourceOriginXZ;
                    Entity pilot = PlanetaryDefenseHitScan.ApplyDamage(
                        state.EntityManager, bestEntity, s_BestDefenseSlot, hitDamage, serverElapsed, ecb,
                        new PlanetaryDefenseHitCredit
                        {
                            AttackerTeam = (TeamId)b.OwnerTeam,
                            AttackerNetworkId = b.OwnerNetworkId,
                            GemPrefab = gemPrefab,
                            GemSpawnServerTime = gemSpawnServerTime,
                            ImpulseXZ = new float2(b.Velocity.x, b.Velocity.z),
                            ImpulsePower = hitDamage,
                            SourceKind = pdSourceKind,
                            SourceGhostId = pdSourceGhost,
                            SourcePosXZ = pdSourcePos,
                            HasSourcePos = true,
                        });
                    if (pilot != Entity.Null &&
                        state.EntityManager.HasComponent<LocalTransform>(pilot))
                    {
                        float3 pilotPos = state.EntityManager.GetComponentData<LocalTransform>(pilot).Position;
                        BulletBankHitEffects.ApplyShipOnHit(
                            state.EntityManager, ecb, pilot, in b, hitPoint, pilotPos,
                            profile, serverElapsed, mapW, mapH);
                    }

                    // Publish post-hit HP on BulletHitRpc — planet ghost MaxSendRate lags the bar.
                    if (state.EntityManager.HasComponent<PlanetState>(bestEntity))
                    {
                        planetaryDefensePlanetId =
                            state.EntityManager.GetComponentData<PlanetState>(bestEntity).PlanetId;
                        planetaryDefenseSlotIndex = (byte)math.clamp(s_BestDefenseSlot, 0, 255);
                        planetaryDefenseHealthAfter = 0f;
                        if (state.EntityManager.HasBuffer<PlanetaryDefenseSlotElement>(bestEntity))
                        {
                            var buf = state.EntityManager.GetBuffer<PlanetaryDefenseSlotElement>(bestEntity);
                            if (s_BestDefenseSlot >= 0 && s_BestDefenseSlot < buf.Length)
                            {
                                var slot = buf[s_BestDefenseSlot];
                                // Destroyed → CreateEmptySlot (TurretLevel 0, Health 0).
                                planetaryDefenseHealthAfter =
                                    slot.TurretLevel > 0 ? math.max(0f, slot.Health) : 0f;
                            }
                        }
                    }

                    TrySpawnWell(
                        ref state, hitPoint, profile, serverElapsed, mapW, mapH, in b, ecb, gemPrefab,
                        hitDamage, bestEntity, s_BestDefenseSlot);
                    return true;
                }

                default:
                    return false;
            }
        }

        void TrySpawnWell(
            ref SystemState state,
            float3 hitPoint,
            BulletBankProfile profile,
            double serverElapsed,
            float mapW,
            float mapH,
            in BulletElement bullet,
            EntityCommandBuffer ecb,
            Entity gemPrefab,
            float hitDamage = 0f,
            Entity skipEntity = default,
            int skipDefenseSlot = -1)
        {
            if (profile == null)
                return;

            if (SystemAPI.TryGetSingletonEntity<ActiveBulletsTag>(out var bulletEntity) &&
                state.EntityManager.HasBuffer<GravityWellElement>(bulletEntity))
            {
                var wells = state.EntityManager.GetBuffer<GravityWellElement>(bulletEntity);
                BulletBankHitEffects.TrySpawnGravityWell(
                    wells, hitPoint, profile, serverElapsed, bullet.OwnerNetworkId, bullet.OwnerTeam,
                    bullet.FirePowerExtraLevels, bullet.StrengthScale);
            }

            BulletBankHitEffects.TryApplyConcussiveGemBlast(
                state.EntityManager, hitPoint, profile, mapW, mapH, bullet.FirePowerExtraLevels,
                bullet.StrengthScale);

            // --- Splash damage ---
            // Each body in the blast uses its own target row (a rocket that is
            // stronger vs rocks does not also bonus ships). The primary hit already
            // took full damage, so the blast skips that entity.
            if (hitDamage > 0.01f)
            {
                BulletBankHitEffects.TryApplyConcussiveBlastDamage(
                    state.EntityManager, hitPoint, profile, mapW, mapH,
                    in bullet, skipEntity, serverElapsed,
                    s_DefenseHitTargets, s_DroneHitTargets,
                    ecb, gemPrefab, ShipDamageLogic.ExcessDamageGemExpulsionPerHullDamage,
                    skipDefenseSlot);
            }
        }

        /// <summary>Warm family/default defense configs once for hit-sphere rebuilds.</summary>
        static void EnsureDefenseConfigWarmed()
        {
            if (s_DefenseConfigWarmed)
                return;
            s_DefenseFamilyConfig =
                UnityEngine.Resources.Load<PlanetShipFamilyConfig>("PlanetShipFamilyConfig");
            s_DefenseDefaultConfig = PlanetaryDefenseConfig.LoadDefault();
            s_DefenseConfigWarmed = true;
        }

        /// <summary>
        /// Exact ship test for one hashed candidate. Same filters as the old
        /// all-ships foreach (dead / stowed / friendly / self / MEGA parts).
        /// </summary>
        static void ConsiderHashedShip(
            EntityManager em,
            in BulletElement b,
            float3 from,
            float3 to,
            float mapW,
            float mapH,
            bool healFriendly,
            Entity shipEntity,
            ref float bestT,
            ref float3 bestHit,
            ref BulletHitKind bestKind,
            ref Entity bestEntity)
        {
            if (!em.Exists(shipEntity) || !em.HasComponent<ShipState>(shipEntity) ||
                !em.HasComponent<LocalTransform>(shipEntity))
                return;

            var shipState = em.GetComponentData<ShipState>(shipEntity);
            if (shipState.IsDead)
                return;
            // Stowed hull is not a second body. The pad sphere wins, then
            // PlanetaryDefenseHitScan copies that hit onto this ship.
            if (em.HasComponent<ShipTurretControlState>(shipEntity) &&
                em.GetComponentData<ShipTurretControlState>(shipEntity).IsControlling)
                return;

            bool selfHarm = TitanOrbitDebugFlags.IsHomingSelfHarmArmed(b.Homing, b.Age);
            if (shipState.Team == (TeamId)b.OwnerTeam && !healFriendly && !selfHarm)
                return;
            // Truce partners: the shot flies on, like it does past a teammate.
            if (TeamTruces.ShipsAtPeace(b.OwnerNetworkId, (TeamId)b.OwnerTeam, em, shipEntity, shipState.Team))
                return;
            if (!selfHarm &&
                b.OwnerNetworkId > 0 &&
                em.HasComponent<GhostOwner>(shipEntity) &&
                em.GetComponentData<GhostOwner>(shipEntity).NetworkId == b.OwnerNetworkId)
                return;

            var shipTransform = em.GetComponentData<LocalTransform>(shipEntity);
            float bulletPad = math.clamp(b.ScaleMultiplier * 0.18f, 0f, 0.85f);
            float3 shipHit;
            bool isMega = em.HasComponent<MegaShipState>(shipEntity)
                          && em.GetComponentData<MegaShipState>(shipEntity).IsMega;
            if (isMega)
            {
                if (!MegaShipCombatAim.TryHitBulletSegment(
                        em, shipEntity, shipTransform,
                        from, to, bulletPad, mapW, mapH, out shipHit, out _))
                    return;
            }
            else
            {
                float shipRadius;
                if (em.HasComponent<PhysicsCollider>(shipEntity))
                {
                    var physicsCollider = em.GetComponentData<PhysicsCollider>(shipEntity);
                    shipRadius = MegaShipCombatAim.GetHitRadiusWorld(
                        em, shipEntity, physicsCollider, shipTransform.Scale);
                }
                else
                {
                    shipRadius = BodyCollisionMath.GetShipHullRadiusWorld(shipTransform.Scale);
                }

                shipRadius += bulletPad;
                float3 shipCenter = MegaShipCombatAim.GetAimPoint(em, shipEntity, shipTransform);
                if (!BulletCollision.SegmentHitsSphereToroidal(
                        from, to, shipCenter, shipRadius, mapW, mapH, out shipHit))
                    return;
            }

            if (!TryKeepNearestHit(from, to, shipHit, ref bestT, ref bestHit))
                return;

            bestKind = BulletHitKind.Ship;
            bestEntity = shipEntity;
        }

        /// <summary>Exact asteroid test for one hashed candidate.</summary>
        static void ConsiderHashedAsteroid(
            EntityManager em,
            in BulletElement b,
            float3 from,
            float3 to,
            float mapW,
            float mapH,
            Entity asteroidEntity,
            ref float bestT,
            ref float3 bestHit,
            ref BulletHitKind bestKind,
            ref Entity bestEntity)
        {
            if (!em.Exists(asteroidEntity) || !em.HasComponent<AsteroidState>(asteroidEntity) ||
                !em.HasComponent<LocalTransform>(asteroidEntity))
                return;

            var asteroidState = em.GetComponentData<AsteroidState>(asteroidEntity);
            if (!asteroidState.IsAliveForCombat)
                return;

            var asteroidTransform = em.GetComponentData<LocalTransform>(asteroidEntity);
            float hitRadius = BulletCollision.AsteroidHitRadiusForSweep(
                asteroidTransform.Scale, b.ScaleMultiplier);
            if (!BulletCollision.SegmentHitsSphereToroidal(
                    from, to, asteroidTransform.Position, hitRadius, mapW, mapH, out float3 rockHit))
                return;

            if (!TryKeepNearestHit(from, to, rockHit, ref bestT, ref bestHit))
                return;

            bestKind = BulletHitKind.Asteroid;
            bestEntity = asteroidEntity;
        }

        /// <summary>Exact transport test for one hashed candidate.</summary>
        static void ConsiderHashedTransport(
            EntityManager em,
            in BulletElement b,
            float3 from,
            float3 to,
            float mapW,
            float mapH,
            Entity transportEntity,
            ref float bestT,
            ref float3 bestHit,
            ref BulletHitKind bestKind,
            ref Entity bestEntity)
        {
            if (!em.Exists(transportEntity) ||
                !em.HasComponent<PeopleTransportState>(transportEntity) ||
                !em.HasComponent<LocalTransform>(transportEntity))
                return;

            var t = em.GetComponentData<PeopleTransportState>(transportEntity);
            if (t.Amount <= 0f || t.Health <= 0f)
                return;

            var sourceTeam = (TeamId)t.Team;
            var ownerTeam = (TeamId)b.OwnerTeam;
            if (sourceTeam == TeamId.None || sourceTeam == ownerTeam)
                return;

            var transform = em.GetComponentData<LocalTransform>(transportEntity);
            float hitRadius = PeopleTransportMath.GetBulletHitRadius(transform.Scale);
            if (!BulletCollision.SegmentHitsSphereToroidal(
                    from, to, transform.Position, hitRadius, mapW, mapH, out float3 transportHit))
                return;

            if (!TryKeepNearestHit(from, to, transportHit, ref bestT, ref bestHit))
                return;

            bestKind = BulletHitKind.Transport;
            bestEntity = transportEntity;
        }

        /// <summary>
        /// Keeps the contact closest to segment start (parameter t in [0,1]).
        /// Same rule as client <c>BulletCosmeticHitQuery</c> so floats/VFX target the damaged body.
        /// </summary>
        /// <param name="from">Segment start.</param>
        /// <param name="to">Segment end.</param>
        /// <param name="candidateHit">New intersection point to consider.</param>
        /// <param name="bestT">Best t so far (updated when candidate is nearer).</param>
        /// <param name="bestHit">Best hit point so far (updated with candidate).</param>
        /// <returns>True when <paramref name="candidateHit"/> is the new nearest contact.</returns>
        static bool TryKeepNearestHit(
            float3 from,
            float3 to,
            float3 candidateHit,
            ref float bestT,
            ref float3 bestHit)
        {
            float t = BulletCollision.GetSegmentHitParameter(from, to, candidateHit);
            if (t > bestT)
                return false;

            bestT = t;
            bestHit = candidateHit;
            return true;
        }

        /// <summary>
        /// Escort seats share the parent ship entity in the hash. Skip hull/escort
        /// tests already done for an earlier entry of the same hull.
        /// </summary>
        bool HasAlreadyConsideredHashedShip(int current, Entity ship)
        {
            for (int i = 0; i < current; i++)
            {
                var prev = _obstacleHash.Entries[_nearbyObstacles[i]];
                if (prev.Kind == BulletObstacleKind.Ship && prev.Entity == ship)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Whether this bullet's <see cref="BulletDamageFilter"/> may collide with / damage
        /// the given hit kind. Planets and gem moons always block (solid world). Mining drones
        /// skip ships; fighters skip asteroids — Starblast-style pass-through. Planetary defense
        /// hits ships, transports, asteroids, and drones in the beam (turrets do not aim at drones).
        /// </summary>
        /// <param name="filter">Per-bullet mask from spawn (ship / drone / PD).</param>
        /// <param name="kind">Candidate obstacle class from the swept test.</param>
        /// <returns>True when this bullet should stop on / damage that kind.</returns>
        static bool AllowsHitKind(BulletDamageFilter filter, BulletHitKind kind)
        {
            // --- Planet + moon bodies always block ---
            // [TITAN-ORBIT] Solid world geometry for every filter — even mining bolts stop here.
            // Moon HP still only applies to enemy/neutral moons in Pass 2.
            if (kind == BulletHitKind.Planet || kind == BulletHitKind.Moon)
                return true;

            switch (filter)
            {
                case BulletDamageFilter.Everything:
                    // Ship guns: full collision set (planets/moons already handled above).
                    return true;

                case BulletDamageFilter.AsteroidsOnly:
                    // Mining: rocks + drones in the beam. Pass through ships / transports.
                    return kind == BulletHitKind.Asteroid ||
                           kind == BulletHitKind.Drone;

                case BulletDamageFilter.ShipsOnly:
                    // Fighter: enemy ships + their drones + enemy planetary turrets.
                    // Pass through asteroids / transports.
                    return kind == BulletHitKind.Ship ||
                           kind == BulletHitKind.Drone ||
                           kind == BulletHitKind.PlanetaryDefense;

                case BulletDamageFilter.ShipsAndTransports:
                    // Planetary defense: aims at ships / transports; rocks and drones in the
                    // beam still stop the bolt (cross-fire). Turrets do not acquire drones.
                    return kind == BulletHitKind.Ship ||
                           kind == BulletHitKind.Transport ||
                           kind == BulletHitKind.Asteroid ||
                           kind == BulletHitKind.Drone;

                default:
                    return true;
            }
        }
    }
}
