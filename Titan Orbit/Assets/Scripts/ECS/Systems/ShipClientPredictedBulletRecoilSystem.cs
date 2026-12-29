using TitanOrbit;
using TitanOrbit.Core;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Client owner prediction of bullet recoil. Server fire lives in
    /// <see cref="BulletSimulationSystem"/> after the predicted tick; without this
    /// system the local hull would wait a round-trip before the kick arrived.
    /// Plans the same hybrid shots the server will spawn, then adds opposite-muzzle
    /// delta-v on <see cref="ShipKinematics"/>. Does not spawn bullets.
    /// <para>
    /// [NETCODE] Local predicted ship only. Remotes interpolate ghost velocity.
    /// Barrel delays are copied from ghosted <see cref="ShipWeaponReadyElement"/>
    /// at the start of each predicted tick so rollback restores the fire clock.
    /// After a predicted shot the ready buffer is written locally; the next
    /// snapshot replaces it with the server timers.
    /// </para>
    /// Paired with server recoil inside <see cref="BulletSimulationSystem"/>.
    /// Map size from <see cref="MapStateSingleton"/> / <see cref="ToroidalMapEcs"/>.
    /// </summary>
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderLast = true)]
    [UpdateAfter(typeof(ShipKinematicsSyncSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    public partial struct ShipClientPredictedBulletRecoilSystem : ISystem
    {
        /// <summary>Reused shot plan — avoids a per-tick alloc on the predicting client.</summary>
        static readonly ShipWeaponFireLogic.MountShot[] s_ShotScratch =
            new ShipWeaponFireLogic.MountShot[ShipWeaponFireLogic.MaxShotsPerTick];

        /// <summary>Need weapon mounts before predicting a kick.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipWeaponConfig>();
        }

        /// <summary>
        /// Ticks predicted barrel delays, plans shots for the owner, and applies recoil.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            // --- Join / TeamChoice: do not touch predicted ship weapons ---
            if (ClientJoinSettleCache.ShouldSkipShipSimulation)
                return;

            if (!ShipBulletRecoilLogic.TryResolveTuning(out _, out _))
                return;

            float dt = SystemAPI.Time.DeltaTime;
            if (dt <= 0f)
                return;

            // --- Map size for Point / MEGA cursor aim (toroidal shortest path) ---
            float preferredW = 0f;
            float preferredH = 0f;
            if (SystemAPI.TryGetSingleton(out MapStateSingleton mapState) &&
                ToroidalMapEcs.IsValidMapSize(mapState.MapWidth, mapState.MapHeight))
            {
                preferredW = mapState.MapWidth;
                preferredH = mapState.MapHeight;
            }

            if (!ToroidalMapEcs.ResolveMapSize(preferredW, preferredH, out float mapW, out float mapH))
                return;

            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double elapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                : SystemAPI.Time.ElapsedTime;

            var em = state.EntityManager;
            bool haveRoles = SystemAPI.TryGetSingleton<ShipCommandRoleSnapshot>(out var roles);

            // --- Local owner (GhostOwnerIsLocal) ---
            foreach (var (input, weaponCfg, weaponState, shipState, transform, ghostOwner, entity) in SystemAPI
                         .Query<RefRO<ShipInput>, RefRO<ShipWeaponConfig>, RefRW<ShipWeaponState>,
                             RefRW<ShipState>, RefRO<LocalTransform>, RefRO<GhostOwner>>()
                         .WithAll<ShipTag, GhostOwnerIsLocal, Simulate>()
                         .WithEntityAccess())
            {
                bool topKiller = haveRoles && roles.IsKiller(
                    shipState.ValueRO.Team, ghostOwner.ValueRO.NetworkId);
                PredictShip(
                    em, entity, in input.ValueRO, in weaponCfg.ValueRO,
                    ref weaponState.ValueRW, ref shipState.ValueRW, in transform.ValueRO,
                    topKiller, dt, mapW, mapH, elapsed);
            }

            // --- Hybrid host fallback when GhostOwnerIsLocal lags ---
            foreach (var (input, weaponCfg, weaponState, shipState, transform, ghostOwner, entity) in SystemAPI
                         .Query<RefRO<ShipInput>, RefRO<ShipWeaponConfig>, RefRW<ShipWeaponState>,
                             RefRW<ShipState>, RefRO<LocalTransform>, RefRO<GhostOwner>>()
                         .WithAll<ShipTag, LocalPlayerShipTag, Simulate>()
                         .WithNone<GhostOwnerIsLocal>()
                         .WithEntityAccess())
            {
                bool topKiller = haveRoles && roles.IsKiller(
                    shipState.ValueRO.Team, ghostOwner.ValueRO.NetworkId);
                PredictShip(
                    em, entity, in input.ValueRO, in weaponCfg.ValueRO,
                    ref weaponState.ValueRW, ref shipState.ValueRW, in transform.ValueRO,
                    topKiller, dt, mapW, mapH, elapsed);
            }
        }

        /// <summary>
        /// One predicted hull: restore delays from the ghost ready buffer, tick, plan, kick.
        /// </summary>
        static void PredictShip(
            EntityManager em,
            Entity entity,
            in ShipInput input,
            in ShipWeaponConfig weaponCfg,
            ref ShipWeaponState weaponState,
            ref ShipState shipState,
            in LocalTransform transform,
            bool topKiller,
            float dt,
            float mapW,
            float mapH,
            double elapsed)
        {
            if (shipState.IsDead)
                return;

            // Turret possession fires the pad, not hull guns.
            if (em.HasComponent<ShipTurretControlState>(entity) &&
                em.GetComponentData<ShipTurretControlState>(entity).IsControlling)
                return;

            if (!em.HasBuffer<ShipWeaponMountElement>(entity))
                return;

            var mounts = em.GetBuffer<ShipWeaponMountElement>(entity);
            if (mounts.Length == 0)
                return;

            // --- Ghosted ready timers are the rollback source of truth ---
            // Mount FireCooldown is not a GhostField. Copying the ready buffer
            // at tick start lets NetCode restore the fire clock on resim.
            CopyReadyToMounts(em, entity, mounts);
            ShipWeaponFireLogic.TickMountCooldowns(mounts, dt);

            bool isMega = em.HasComponent<MegaShipState>(entity) &&
                          em.GetComponentData<MegaShipState>(entity).IsMega;
            bool ownerShocked = em.HasComponent<ShipElectricShockState>(entity) &&
                                em.GetComponentData<ShipElectricShockState>(entity).IsActive(elapsed);
            bool ownerInOrbit = em.HasComponent<ShipOrbitState>(entity) &&
                                em.GetComponentData<ShipOrbitState>(entity).InOrbitRing;
            bool ownerLandedOnMoon = em.HasComponent<ShipMoonDockState>(entity) &&
                                     em.GetComponentData<ShipMoonDockState>(entity).IsFullyLanded;
            // Same trigger test as BulletSimulationSystem, or the kick drifts from the server.
            bool fireDown = input.IsFireDown();
            bool ownerMayFire = fireDown && !ownerShocked && !ownerInOrbit && !ownerLandedOnMoon;

            if (!isMega && !fireDown)
            {
                if (weaponState.LastFiredMountIndex >= 0)
                    weaponState.LastFiredMountIndex = -1;
            }

            if (ownerMayFire)
            {
                int bankIndex = 0;
                if (em.HasComponent<ShipLoadoutState>(entity))
                    bankIndex = BulletBankFireResolve.ResolveFireBankIndex(
                        em.GetComponentData<ShipLoadoutState>(entity));

                int firePowerAbilityLv = 0;
                if (em.HasComponent<ShipAttributeUpgradeState>(entity))
                    firePowerAbilityLv = em.GetComponentData<ShipAttributeUpgradeState>(entity).FirePower;
                int firePowerExtras = isMega
                    ? 0
                    : BulletBankCombatLogic.CountFirePowerExtraLevels(
                        shipState.ShipLevel, firePowerAbilityLv);
                float abilityEnergy = isMega
                    ? 0f
                    : BulletBankCombatLogic.GetAbilityEnergyDrain(bankIndex, firePowerExtras);
                if (!isMega && shipState.MaxEnergy > 1.05f)
                    abilityEnergy = math.min(abilityEnergy, shipState.MaxEnergy - 1.05f);

                if (isMega)
                {
                    PredictMega(
                        em, entity, mounts, in input, in weaponCfg, ref weaponState, ref shipState,
                        in transform, bankIndex, topKiller, mapW, mapH);
                }
                else
                {
                    PredictRegular(
                        em, entity, mounts, in input, in weaponCfg, ref weaponState, ref shipState,
                        in transform, bankIndex, firePowerExtras, abilityEnergy, topKiller, mapW, mapH);
                }
            }

            PublishReady(em, entity, mounts);
        }

        /// <summary>Regular hull: hybrid plan, Point-mode aim, then one kick per bolt.</summary>
        static void PredictRegular(
            EntityManager em,
            Entity entity,
            DynamicBuffer<ShipWeaponMountElement> mounts,
            in ShipInput input,
            in ShipWeaponConfig weaponCfg,
            ref ShipWeaponState weaponState,
            ref ShipState shipState,
            in LocalTransform transform,
            int bankIndex,
            int firePowerExtras,
            float abilityEnergy,
            bool topKiller,
            float mapW,
            float mapH)
        {
            var arm = ShipWeaponArmState.Resolve(em, entity);
            float pooledEnergy = shipState.CurrentEnergy;
            float bankRateMul = BulletBankCombatLogic.SingularFireRateMultiplier(bankIndex);
            bool fired = ShipWeaponFireLogic.TryPlanHybridShots(
                ref pooledEnergy,
                mounts,
                in arm,
                isMega: false,
                weaponCfg.BulletDamage,
                weaponCfg.FireRate,
                abilityEnergy,
                weaponState.NextMountIndex,
                s_ShotScratch,
                out int shotCount,
                out int nextMountIndex,
                bankRateMul);
            weaponState.NextMountIndex = nextMountIndex;
            shipState.CurrentEnergy = pooledEnergy;
            if (!fired)
                return;

            bool pointGuns = TitanOrbitDebugFlags.RegularShipGunsPoint;
            for (int shot = 0; shot < shotCount; shot++)
            {
                var planned = s_ShotScratch[shot];
                planned.Damage = TeamCommandRoleRules.ScaleFirePower(planned.Damage, topKiller);
                int mountIdx = planned.MountIndex;
                if (mountIdx < 0 || mountIdx >= mounts.Length)
                    continue;

                var mount = mounts[mountIdx];
                ShipBulletFireAim.ResolveRegular(
                    in transform, in input, in mount, pointGuns, mapW, mapH,
                    out _, out _, out float3 fireForward);

                float liveDamage = ShipBulletRecoilApply.ResolveLiveDamage(
                    planned.Damage, bankIndex, firePowerExtras,
                    weaponCfg.BulletSpeed, weaponCfg.BulletMaxDistance,
                    weaponCfg.BulletLifetime, weaponCfg.FireRate);
                ShipBulletRecoilApply.ApplyShot(em, entity, fireForward, liveDamage);
            }

            weaponState.LastFiredMountIndex = s_ShotScratch[shotCount - 1].MountIndex;
        }

        /// <summary>
        /// MEGA hull: same projectile walk as server Phase B, skipping cannon lasers
        /// (beams are not bullets). Mouse-aim uses a spawn copy so recoil follows the bolt.
        /// </summary>
        static void PredictMega(
            EntityManager em,
            Entity mega,
            DynamicBuffer<ShipWeaponMountElement> mounts,
            in ShipInput input,
            in ShipWeaponConfig weaponCfg,
            ref ShipWeaponState weaponState,
            ref ShipState shipState,
            in LocalTransform transform,
            int fallbackBankIndex,
            bool topKiller,
            float mapW,
            float mapH)
        {
            var gunners = em.HasBuffer<MegaShipGunnerSlotElement>(mega)
                ? em.GetBuffer<MegaShipGunnerSlotElement>(mega)
                : default;
            ShipWeaponKind.RestoreMountKindsFromGhostedSlots(mounts, gunners);

            var arm = ShipWeaponArmState.Resolve(em, mega);
            System.Span<int> order = stackalloc int[ShipWeaponFireLogic.MaxShotsPerTick];
            int orderCount = ShipWeaponFireLogic.BuildArmedStripOrder(
                mounts, in arm, order, skipCannonLasers: false);

            var gate = ShipWeaponFireLogic.EvaluateHybridEnergy(
                shipState.CurrentEnergy, mounts, in arm, isMega: true,
                fallbackDamage: 0f, weaponCfg.FireRate, abilityEnergy: 0f,
                weaponState.NextMountIndex);
            bool cursorFired = false;

            float walk = math.max(0f, shipState.CurrentEnergy);
            float spend = walk;
            int shotCount = 0;
            bool titanFamilyGun = MegaShipStatApplyLogic.TryResolveTitanFamilyWeaponFirepower(
                em, mega, fallbackBankIndex,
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
                    // Reserve the laser square so later projectile costs match the server walk.
                    ShipWeaponFireLogic.TryTakeSequentialSlot(ref walk, cost);
                    continue;
                }

                if (!gate.PoolCoversProjectiles
                    && (!gate.HasProjectile || i != gate.CursorMountIndex))
                    continue;

                if (!ShipWeaponFireLogic.TryTakeSequentialSlot(ref walk, cost))
                    continue;

                if (mount.FireCooldown > 0.001f)
                    continue;

                bool familyGunBarrel = titanFamilyGun && ShipWeaponKind.UsesCycledBulletBank(mount);
                float shotRate = mount.FireRate;
                if (familyGunBarrel && titanFamilyFireRate > 0.01f)
                    shotRate = titanFamilyFireRate;
                int shotBank = BulletBankFireResolve.ResolveMegaMountFireBank(
                    in mount, fallbackBankIndex);
                float interval = ShipWeaponFireLogic.SingularProjectileInterval(
                    shotRate, weaponCfg.FireRate,
                    BulletBankCombatLogic.SingularFireRateMultiplier(shotBank));
                mount.FireCooldown = interval;
                mounts[i] = mount;
                spend -= cost;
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
            if (shotCount <= 0)
                return;

            bool shiftAutoAim = MegaShipWeaponAim.IsShiftAutoAim(in input);
            bool idleMouseAim = MegaShipWeaponAim.TryGetIdleMouseAimPoint(
                in transform, in input, mapW, mapH, out _);
            bool mouseAimShots = MegaShipWeaponAim.IsBrainPointAim(in input) || idleMouseAim;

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
                var fireMount = mount;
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

                // Auto-aim turns the mounts on the server only. Without the ghosted
                // heading the predicted kick pushed opposite the nose instead of
                // opposite the bolt, and every snapshot pulled the hull back.
                if (shiftAutoAim && gunners.IsCreated && m < gunners.Length)
                {
                    var slot = gunners[m];
                    MegaShipWeaponAim.ApplyGhostedHeading(in transform, in slot, ref fireMount);
                }

                ShipBulletFireAim.ResolveMega(
                    in transform, in input, in fireMount, mouseAimShots, idleMouseAim,
                    mapW, mapH, out fireMount, out _, out float3 fireForward);

                float hullSpeed = fireMount.BulletSpeed > 0.01f
                    ? fireMount.BulletSpeed
                    : weaponCfg.BulletSpeed;
                float liveDamage = ShipBulletRecoilApply.ResolveLiveDamage(
                    planned.Damage, mountBank, 0,
                    hullSpeed, weaponCfg.BulletMaxDistance,
                    weaponCfg.BulletLifetime, weaponCfg.FireRate);
                ShipBulletRecoilApply.ApplyShot(em, mega, fireForward, liveDamage);
            }

            weaponState.LastFiredMountIndex = s_ShotScratch[shotCount - 1].MountIndex;
        }

        /// <summary>
        /// Copies ghosted ready timers onto the local mount buffer before the tick.
        /// </summary>
        static void CopyReadyToMounts(
            EntityManager em,
            Entity ship,
            DynamicBuffer<ShipWeaponMountElement> mounts)
        {
            if (!em.HasBuffer<ShipWeaponReadyElement>(ship))
                return;

            var ready = em.GetBuffer<ShipWeaponReadyElement>(ship);
            int n = math.min(mounts.Length, ready.Length);
            for (int i = 0; i < n; i++)
            {
                float ghost = ready[i].FireCooldown;
                if (!math.isfinite(ghost) || ghost < 0f)
                    ghost = 0f;
                var mount = mounts[i];
                mount.FireCooldown = ghost;
                mounts[i] = mount;
            }
        }

        /// <summary>
        /// Writes predicted barrel delays back to the ghosted ready buffer so the
        /// next predicted tick (and the arsenal HUD) see the local fire clock.
        /// </summary>
        static void PublishReady(
            EntityManager em,
            Entity ship,
            DynamicBuffer<ShipWeaponMountElement> mounts)
        {
            if (!em.HasBuffer<ShipWeaponReadyElement>(ship))
                return;

            var ready = em.GetBuffer<ShipWeaponReadyElement>(ship);
            ShipWeaponFireLogic.PublishReadyTimers(mounts, ready);
        }
    }
}
