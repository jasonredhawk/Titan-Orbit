using TitanOrbit;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: MEGA mounts auto-aim like planetary turrets, but only fire when the MEGA
    /// owner's <see cref="ShipInput.Fire"/> is held. Only the ship owner aims these guns —
    /// there is no remote Take Control path. Cannon barrels stay parked and lock anyone
    /// Cannon lasers use the same in-range auto-aim, then the turret slews onto
    /// that lock; <see cref="CannonLaserCombatSystem"/> burns once the barrel faces it.
    /// Damage mode: enemy ships, turrets, and other hostile targets (moon shields)
    /// are one class — the closest in range wins. Unowned worlds are skipped.
    /// Asteroids are strictly second, and only when that muzzle has no enemy in
    /// range. A closer rock never wins, and a rock the barrel already locked is
    /// dropped as soon as any enemy enters range. Heal mode aims at the nearest
    /// friendly ship. Cannon lasers also acquire asteroids (lowest priority) so a
    /// destroyed rock does not leave the beam stuck. Projectile guns track the
    /// cursor in front of the nose while thrusting and while gliding, and park
    /// forward when that point is behind. While a player holds Shift every gun and
    /// laser is on the mouse instead, or picks targets if
    /// <see cref="TitanOrbitDebugFlags.MegaShipProjectileAutoAim"/>
    /// is on. Projectile asteroid locks still require
    /// <see cref="TitanOrbitDebugFlags.MegaShipsAutoFireAsteroids"/>. That flag is
    /// published on the dedicated server (WebGL does not aim locally).
    /// Gun, cannon, missile, and sniper mounts on every Titan hull share this order.
    /// <para>
    /// Each gun searches from its own muzzle when Fire is pressed, or as soon as a
    /// player holds Shift so the client can show the targets before the first shot
    /// (<c>MegaShipTargetReticles</c>). A projectile
    /// enemy lock sticks — a closer ship will not steal it. A gun's asteroid lock
    /// does not stick against an enemy. If a gun's target dies or leaves range, it
    /// grabs the next closest enemy, then a rock. Releasing Fire (and Shift) clears
    /// locks so the next press re-acquires (to switch off a still-valid target).
    /// </para>
    /// <para>
    /// A player's cannon laser stays on its target while Fire is held, ship, pad, moon
    /// or rock. Nothing closer replaces it. Out of range the beam is off and comes back
    /// when the same target does. When that target dies the barrel picks the next
    /// closest one, still on the same press. Letting go of Fire and pressing again
    /// switches off a living target
    /// (<see cref="MegaShipAutoAimSlotElement.LaserPress"/>). Holding Shift to aim by
    /// mouse drops that rule: the lasers burn what is near the mouse line. AI titans never let go
    /// on purpose, so their lasers also retarget when another ship, pad, or moon is
    /// closer by <see cref="CannonLaserMath.CombatRetargetHysteresis"/>.
    /// </para>
    /// <para>
    /// If a gun finds nothing, it fires along hull forward until someone enters range.
    /// Aim points are lead intercepts from <see cref="MegaShipLeadAim"/> — target velocity
    /// minus this hull's velocity — so inherited <c>shipVel</c> on the bullet does not
    /// undershoot. Turrets slew toward that lock (or hull forward) before
    /// Phase B so shots leave along the barrel — the same ray regular ships use.
    /// <see cref="BulletSimulationSystem"/> Phase B fires ready mounts along
    /// <see cref="ShipWeaponPose"/> barrel forward.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] MEGAs have no overdrive. <see cref="ShipInput.Overdrive"/> (Shift)
    /// locks hull heading and, with the GameManager checkbox on, hands every gun
    /// to the auto-aim above (<see cref="MegaShipWeaponAim.IsShiftAutoAim"/>).
    /// With the checkbox off it puts every barrel, lasers included, on the mouse world
    /// point (<see cref="ShipInput.AimPlanarDir"/> × <see cref="ShipInput.AimDistance"/>)
    /// through a full circle (<see cref="MegaShipWeaponAim.IsPointAim"/>).
    /// With Shift up projectile guns use the regular-ship point rule: they track that
    /// point while it is in front of the nose, thrusting or gliding, and park forward
    /// when it is behind, and cannon lasers auto-aim. Fire is always required to shoot.
    /// An AI titan sets the same bit with a flight heading in
    /// <see cref="ShipInput.MovePlanarDir"/>, and is on the point its brain chose
    /// whatever the checkbox says.
    /// </para>
    /// Map size comes from <see cref="MapStateSingleton"/>. Distances use
    /// <see cref="ToroidalMapEcs.ToroidalDistance"/>.
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(PredictedFixedStepSimulationSystemGroup))]
    [UpdateBefore(typeof(BulletSimulationSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    public partial class MegaShipAutoFireSystem : SystemBase
    {

        EntityQuery _megaQuery;
        EntityQuery _shipQuery;
        EntityQuery _planetQuery;
        EntityQuery _asteroidQuery;

        static bool s_LoggedDisable;

        /// <summary>Cache queries used every tick.</summary>
        protected override void OnCreate()
        {
            RequireForUpdate<MapStateSingleton>();
            RequireForUpdate<ShipTag>();
            _megaQuery = GetEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<MegaShipState>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadWrite<ShipWeaponMountElement>());
            _shipQuery = GetEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<LocalTransform>());
            _planetQuery = GetEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(),
                ComponentType.ReadOnly<PlanetState>(),
                ComponentType.ReadOnly<LocalTransform>());
            _asteroidQuery = GetEntityQuery(
                ComponentType.ReadOnly<AsteroidTag>(),
                ComponentType.ReadOnly<AsteroidState>(),
                ComponentType.ReadOnly<LocalTransform>());
        }

        /// <summary>Refresh sticky auto-aim while the owner holds Fire or Shift. Does not spawn bullets.</summary>
        protected override void OnUpdate()
        {
            if (TitanOrbitDebugFlags.DisableMegaShipAutoFire)
            {
                if (!s_LoggedDisable)
                {
                    s_LoggedDisable = true;
                    Debug.Log("[MegaShipAutoFire] disabled (GameManager Debug — Disable MEGA Auto-Fire).");
                }

                return;
            }

            if (!SystemAPI.TryGetSingleton<MapStateSingleton>(out var map) ||
                !ToroidalMapEcs.IsValidMapSize(map.MapWidth, map.MapHeight))
                return;

            using var megas = _megaQuery.ToEntityArray(Allocator.Temp);
            bool anyLive = false;
            for (int i = 0; i < megas.Length; i++)
            {
                if (EntityManager.GetComponentData<MegaShipState>(megas[i]).IsMega)
                {
                    anyLive = true;
                    break;
                }
            }

            if (!anyLive)
                return;

            bool anyActive = false;
            for (int i = 0; i < megas.Length; i++)
            {
                if (!EntityManager.GetComponentData<MegaShipState>(megas[i]).IsMega)
                    continue;

                // Player Shift = heading lock with every barrel on the mouse, or on
                // auto-aim when the GameManager checkbox is on. With Shift up, projectile
                // guns track the cursor in front of the nose while moving and while
                // stopped, and cannon lasers auto-aim while Fire is held.
                bool pointAim = IsPointAim(megas[i]);
                bool wantsLocks = OwnerWantsLocks(megas[i]);
                bool idleMouseAim = IsIdleMouseAim(megas[i]);
                if (!wantsLocks && !pointAim && !idleMouseAim)
                {
                    ClearAimSlots(megas[i], IsLaserPressHeld(megas[i]));
                    continue;
                }

                anyActive = true;
            }

            if (!anyActive)
                return;

            float dt = SystemAPI.Time.DeltaTime;
            float mapW = map.MapWidth;
            float mapH = map.MapHeight;

            NativeArray<Entity> ships = default;
            NativeArray<ShipState> shipStates = default;
            NativeArray<LocalTransform> shipXfs = default;
            bool shipsLoaded = false;
            NativeArray<Entity> planets = default;
            bool planetsLoaded = false;

            bool debugAsteroids = TitanOrbitDebugFlags.MegaShipsAutoFireAsteroids;
            NativeArray<Entity> asteroidEntities = default;
            NativeArray<AsteroidState> asteroidStates = default;
            NativeArray<LocalTransform> asteroidXfs = default;
            bool asteroidsLoaded = false;

            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double moonElapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                : (float)SystemAPI.Time.ElapsedTime;

            for (int i = 0; i < megas.Length; i++)
            {
                Entity mega = megas[i];
                var megaState = EntityManager.GetComponentData<MegaShipState>(mega);
                if (!megaState.IsMega)
                    continue;

                var ship = EntityManager.GetComponentData<ShipState>(mega);
                if (ship.IsDead || ship.Team == TeamId.None)
                    continue;

                var xf = EntityManager.GetComponentData<LocalTransform>(mega);
                var mounts = EntityManager.GetBuffer<ShipWeaponMountElement>(mega);
                var gunners = EntityManager.HasBuffer<MegaShipGunnerSlotElement>(mega)
                    ? EntityManager.GetBuffer<MegaShipGunnerSlotElement>(mega)
                    : default;
                ShipWeaponKind.RestoreMountKindsFromGhostedSlots(mounts, gunners);
                // Arsenal HUD mute. Silenced barrels must not acquire or slew.
                var arm = ShipWeaponArmState.Resolve(EntityManager, mega);

                bool heal = EntityManager.HasComponent<ShipLoadoutState>(mega) &&
                            EntityManager.GetComponentData<ShipLoadoutState>(mega).HealingBulletsActive;

                var weapon = EntityManager.HasComponent<ShipWeaponConfig>(mega)
                    ? EntityManager.GetComponentData<ShipWeaponConfig>(mega)
                    : default;

                int bankIndex = 0;
                if (EntityManager.HasComponent<ShipLoadoutState>(mega))
                {
                    bankIndex = BulletBankFireResolve.ResolveFireBankIndex(
                        EntityManager.GetComponentData<ShipLoadoutState>(mega));
                }

                float3 shooterVel = ReadPlanarVelocity(mega);
                int shipLevel = math.max(1, ship.ShipLevel);
                // Selected family or gear bullet. Lead must use this muzzle speed,
                // not the catalog gun left on the mount. 0 keeps the mount speed.
                // Fire rate changes cadence at the shot, not the intercept.
                bool familyGun = MegaShipStatApplyLogic.TryResolveTitanFamilyWeaponFirepower(
                    EntityManager, mega, bankIndex,
                    out _, out _, out _,
                    out _, out float familyBulletSpeed, out float familyBulletRange);

                bool pointAim = IsPointAim(mega);
                bool ownerWantsLocks = OwnerWantsLocks(mega);
                // A player's lasers keep a living target while Fire is held.
                bool laserPressHeld = IsLaserPressHeld(mega);
                bool idleProjectiles = false;
                // [TITAN-ORBIT] Player Shift hands the projectile guns to auto-aim
                // when the GameManager checkbox allows it.
                bool autoProjectiles = IsShiftAutoAim(mega);

                // --- Shift or AI titan: every barrel looks at one aim point ---
                // Projectile auto-locks clear so leaving this mode re-acquires.
                // Cannon lasers keep a sticky cone lock — wiping it every tick
                // re-focused the beam and restarted the hum.
                if (pointAim)
                {
                    ClearProjectileAimSlots(mega);
                    AimUnoccupiedMountsAtMouse(mega, xf, mounts, gunners, in arm, mapW, mapH, dt);
                }
                else if (IsIdleMouseAim(mega))
                {
                    // Projectile guns track the cursor in front of the nose, moving or
                    // stopped. Cannon lasers are left for the auto-aim pass below
                    // (or cleared when Fire is up).
                    idleProjectiles = true;
                    ClearProjectileAimSlots(mega);
                    mounts = EntityManager.GetBuffer<ShipWeaponMountElement>(mega);
                    gunners = EntityManager.HasBuffer<MegaShipGunnerSlotElement>(mega)
                        ? EntityManager.GetBuffer<MegaShipGunnerSlotElement>(mega)
                        : default;
                    if (EntityManager.HasComponent<ShipInput>(mega)
                        && MegaShipWeaponAim.TryGetIdleMouseAimPoint(
                            in xf,
                            EntityManager.GetComponentData<ShipInput>(mega),
                            mapW,
                            mapH,
                            out _))
                    {
                        AimUnoccupiedMountsAtMouse(
                            mega, xf, mounts, gunners, in arm, mapW, mapH, dt, skipCannons: true);
                    }
                    else
                    {
                        ParkMountsHullForward(xf, mounts, gunners, dt, skipCannons: true);
                    }

                    if (!ownerWantsLocks)
                    {
                        ClearCannonAimSlots(mega, laserPressHeld);
                        continue;
                    }
                }

                if (!ownerWantsLocks)
                {
                    // Next Fire press must search again — do not keep a lock across a release.
                    ClearAutoAimTargetSlots(mega, laserPressHeld);
                    continue;
                }

                if (!EntityManager.HasBuffer<MegaShipAutoAimSlotElement>(mega))
                    continue;

                var aims = EntityManager.GetBuffer<MegaShipAutoAimSlotElement>(mega);
                int mountCount = mounts.Length;
                ResizeAimSlots(aims, mountCount);

                if (!shipsLoaded)
                {
                    ships = _shipQuery.ToEntityArray(Allocator.Temp);
                    shipStates = _shipQuery.ToComponentDataArray<ShipState>(Allocator.Temp);
                    shipXfs = _shipQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);
                    shipsLoaded = true;
                }

                if (!heal && !planetsLoaded)
                {
                    planets = _planetQuery.ToEntityArray(Allocator.Temp);
                    planetsLoaded = true;
                }

                bool cannonsWantAsteroids = false;
                if (!heal)
                {
                    for (int m = 0; m < mounts.Length; m++)
                    {
                        if (!ShipWeaponKind.IsCannonLaser(mounts[m], gunners, m))
                            continue;
                        if (!ShipWeaponArmState.IsArmed(in arm, m))
                            continue;
                        cannonsWantAsteroids = true;
                        break;
                    }
                }

                if (!heal && ((debugAsteroids && autoProjectiles) || cannonsWantAsteroids) && !asteroidsLoaded)
                {
                    asteroidEntities = _asteroidQuery.ToEntityArray(Allocator.Temp);
                    asteroidStates = _asteroidQuery.ToComponentDataArray<AsteroidState>(Allocator.Temp);
                    asteroidXfs = _asteroidQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);
                    asteroidsLoaded = true;
                }

                if (pointAim)
                {
                    // The barrels are already on the aim point. Cannon locks inside
                    // the cone retarget with the same hysteresis as free aim.
                    for (int m = 0; m < mountCount; m++)
                    {
                        if (!ShipWeaponKind.IsCannonLaser(mounts[m], gunners, m))
                            continue;
                        if (!ShipWeaponArmState.IsArmed(in arm, m))
                        {
                            // Drop the cone lock so a later unmute does not resume a stale burn.
                            aims[m] = new MegaShipAutoAimSlotElement
                            {
                                Target = mega,
                                AimPoint = default,
                            };
                            continue;
                        }

                        var mount = mounts[m];
                        float3 muzzle = ResolveMuzzle(xf, mount);
                        float3 barrelFwd = MegaShipWeaponAim.GetBarrelForward(in xf, in mount);
                        // Cone follows the aim point. The barrel slews, so its forward
                        // lags the point that is actually being aimed at.
                        float3 coneFwd = barrelFwd;
                        if (EntityManager.HasComponent<ShipInput>(mega)
                            && MegaShipWeaponAim.TryGetMuzzleDirToMousePoint(
                                in xf, in mount, EntityManager.GetComponentData<ShipInput>(mega),
                                mapW, mapH, out float3 toCursor))
                            coneFwd = toCursor;
                        float acquireRange = ResolveMountRange(mount, in weapon);
                        if (!TryUpdateCannonAim(
                                mega, ship.Team, heal, muzzle, coneFwd, acquireRange,
                                mapW, mapH, moonElapsed, coneLock: true, aims[m],
                                ships, shipStates, shipXfs, planets,
                                asteroidEntities, asteroidStates, asteroidXfs,
                                out MegaShipAutoAimSlotElement coneAim))
                        {
                            // Empty cone parks. Do not keep cooking a target the barrel no longer faces.
                            aims[m] = new MegaShipAutoAimSlotElement
                            {
                                Target = mega,
                                AimPoint = default,
                            };
                            continue;
                        }

                        aims[m] = coneAim;
                    }

                    continue;
                }

                for (int m = 0; m < mountCount; m++)
                {
                    bool isCannon = ShipWeaponKind.IsCannonLaser(mounts[m], gunners, m);
                    // Projectile guns already point at the cursor, moving or stopped.
                    // Do not replace that with an auto-lock. Lasers still acquire.
                    if (idleProjectiles && !isCannon)
                        continue;

                    if (!ShipWeaponArmState.IsArmed(in arm, m))
                    {
                        aims[m] = new MegaShipAutoAimSlotElement
                        {
                            Target = mega,
                            AimPoint = default,
                        };
                        continue;
                    }

                    var slot = aims[m];
                    var mount = mounts[m];
                    float3 muzzle = ResolveMuzzle(xf, mount);
                    float3 barrelFwd = MegaShipWeaponAim.GetBarrelForward(in xf, in mount);
                    bool cycledGun = familyGun && ShipWeaponKind.UsesCycledBulletBank(mount);
                    float acquireRange = ResolveMountRange(mount, in weapon);
                    if (cycledGun && familyBulletRange > 0.5f)
                        acquireRange = familyBulletRange;

                    if (isCannon)
                    {
                        // This press holds a living target. Do not search again.
                        if (laserPressHeld
                            && TryHoldLaserPress(
                                mega, ship.Team, heal, muzzle, mapW, mapH, moonElapsed, ref slot))
                        {
                            aims[m] = slot;
                            continue;
                        }

                        if (!TryUpdateCannonAim(
                                mega, ship.Team, heal, muzzle, barrelFwd, acquireRange,
                                mapW, mapH, moonElapsed, coneLock: false, in slot,
                                ships, shipStates, shipXfs, planets,
                                asteroidEntities, asteroidStates, asteroidXfs,
                                out MegaShipAutoAimSlotElement cannonAim))
                        {
                            aims[m] = new MegaShipAutoAimSlotElement
                            {
                                Target = mega,
                                AimPoint = default,
                            };
                        }
                        else
                        {
                            // Fire commits the target. A Shift preview stays free to change.
                            if (laserPressHeld)
                                cannonAim.LaserPress = MegaShipAutoAimSlotElement.LaserPressLocked;
                            aims[m] = cannonAim;
                        }

                        continue;
                    }

                    // Projectile guns search only while the player holds Shift. Otherwise
                    // the barrel parks on the nose (Target = this hull) so the slew below
                    // snaps it forward. Lasers already continued above.
                    if (!autoProjectiles)
                    {
                        aims[m] = new MegaShipAutoAimSlotElement
                        {
                            Target = mega,
                            AimPoint = default,
                        };
                        continue;
                    }

                    // Projectiles must acquire inside travel range. A +8 pad here
                    // locked rocks the sniper could not reach — no hit, no float.
                    float keepRange = acquireRange;
                    int mountBank = BulletBankFireResolve.ResolveMegaMountFireBank(
                        in mount, bankIndex);
                    float leadBulletSpeed = ResolveLeadBulletSpeed(
                            in weapon, in mount, mountBank, shipLevel,
                            cycledGun ? familyBulletSpeed : 0f);
                    // Enemy locks stick (a closer ship does not steal). Asteroid
                    // locks do not: any hostile in range replaces the rock, even
                    // when the rock is closer. Dead / out of keep-range falls
                    // through to a fresh closest-target search.
                    bool hadLock = slot.Target != Entity.Null && slot.Target != mega;
                    if (hadLock && IsAsteroidLock(slot.Target)
                        && TryAcquireClosestTarget(
                            mega, ship.Team, heal, muzzle, shooterVel, leadBulletSpeed, acquireRange,
                            mapW, mapH, moonElapsed, MegaShipAutoAimClass.Asteroid,
                            ships, shipStates, shipXfs, planets,
                            false, asteroidEntities, asteroidStates, asteroidXfs,
                            out Entity enemyTarget, out float3 enemyAim, out float enemyDist,
                            coneLock: false, barrelFwd))
                    {
                        aims[m] = new MegaShipAutoAimSlotElement
                        {
                            Target = enemyTarget,
                            AimPoint = enemyAim,
                            InterceptDistance = enemyDist,
                        };
                        continue;
                    }

                    bool kept = hadLock && TryKeepStickyTarget(
                        mega, ship.Team, heal, muzzle, shooterVel, leadBulletSpeed, keepRange,
                        mapW, mapH, moonElapsed, ref slot,
                        coneLock: false, barrelFwd);
                    if (kept)
                    {
                        aims[m] = slot;
                        continue;
                    }

                    if (TryAcquireClosestTarget(
                        mega, ship.Team, heal, muzzle, shooterVel, leadBulletSpeed, acquireRange,
                        mapW, mapH, moonElapsed, MegaShipAutoAimClass.None,
                        ships, shipStates, shipXfs, planets,
                        debugAsteroids, asteroidEntities, asteroidStates, asteroidXfs,
                        out Entity target, out float3 aimPoint, out float interceptDistance,
                        coneLock: false, barrelFwd))
                    {
                        aims[m] = new MegaShipAutoAimSlotElement
                        {
                            Target = target,
                            AimPoint = aimPoint,
                            InterceptDistance = interceptDistance,
                        };
                    }
                    else
                    {
                        aims[m] = new MegaShipAutoAimSlotElement
                        {
                            Target = mega,
                            AimPoint = default,
                        };
                    }
                }

                // Aim the gun, then Phase B fires along the barrel (regular-ship ray).
                RotateUnoccupiedMountsTowardAim(
                    EntityManager, mega, xf, mounts, aims, gunners, mapW, mapH, moonElapsed, dt);
            }

            if (ships.IsCreated)
                ships.Dispose();
            if (shipStates.IsCreated)
                shipStates.Dispose();
            if (shipXfs.IsCreated)
                shipXfs.Dispose();
            if (planets.IsCreated)
                planets.Dispose();
            if (asteroidEntities.IsCreated)
                asteroidEntities.Dispose();
            if (asteroidStates.IsCreated)
                asteroidStates.Dispose();
            if (asteroidXfs.IsCreated)
                asteroidXfs.Dispose();
        }

        /// <summary>Per-barrel acquire range from catalog component stats; short fallback if unset.</summary>
        static float ResolveMountRange(in ShipWeaponMountElement mount, in ShipWeaponConfig weapon)
        {
            if (mount.BulletRange > 0.5f)
                return mount.BulletRange;
            if (weapon.BulletMaxDistance > 0.5f && weapon.BulletMaxDistance <= MegaShipCatalog.DefaultCannonAcquireRange + 0.01f)
                return weapon.BulletMaxDistance;
            return MegaShipCatalog.DefaultBulletAcquireRange;
        }

        /// <summary>World muzzle for this mount (unbounded hull + bake local). Falls back to hull origin.</summary>
        static float3 ResolveMuzzle(in LocalTransform xf, in ShipWeaponMountElement mount)
        {
            if (ShipWeaponPose.TryResolve(xf, mount, out float3 muzzle, out _))
                return muzzle;
            return xf.Position;
        }

        /// <summary>
        /// Slews each mount toward its sticky lock (toroidal muzzle→AimPoint)
        /// or hull forward when the slot is parked.
        /// </summary>
        void RotateUnoccupiedMountsTowardAim(
            EntityManager em,
            Entity mega,
            in LocalTransform xf,
            DynamicBuffer<ShipWeaponMountElement> mounts,
            DynamicBuffer<MegaShipAutoAimSlotElement> aims,
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            float mapW,
            float mapH,
            double moonElapsed,
            float dt)
        {
            float3 hullForward = math.rotate(xf.Rotation, new float3(0f, 0f, 1f));
            hullForward.y = 0f;
            if (math.lengthsq(hullForward) < 0.0001f)
                hullForward = new float3(0f, 0f, 1f);
            else
                hullForward = math.normalize(hullForward);

            var ship = em.HasComponent<ShipState>(mega)
                ? em.GetComponentData<ShipState>(mega)
                : default;
            bool heal = em.HasComponent<ShipLoadoutState>(mega)
                && em.GetComponentData<ShipLoadoutState>(mega).HealingBulletsActive;
            var weapon = em.HasComponent<ShipWeaponConfig>(mega)
                ? em.GetComponentData<ShipWeaponConfig>(mega)
                : default;

            int mountCount = mounts.Length;
            for (int m = 0; m < mountCount; m++)
            {
                if (m >= aims.Length || aims[m].Target == Entity.Null)
                    continue;

                var mount = mounts[m];
                float3 desired = hullForward;
                float targetDist = 0f;
                float3 ghostAim = xf.Position;
                if (aims[m].Target != mega)
                {
                    if (!ShipWeaponPose.TryResolve(xf, mount, out float3 muzzle, out _))
                        muzzle = xf.Position;

                    float3 offset = ToroidalMapEcs.ShortestOffsetXZ(muzzle, aims[m].AimPoint, mapW, mapH);
                    offset.y = 0f;
                    float dist = math.length(offset);
                    if (dist >= 0.05f)
                    {
                        desired = offset / dist;
                        targetDist = dist;
                    }
                    else
                    {
                        targetDist = CannonLaserMath.MinTrackingDistance;
                    }

                    // Mesh LookAt uses the target's current point, not the lead intercept.
                    // Lead stays on AimPoint / LocalRotation so bullets do not change.
                    float mountRange = ResolveMountRange(mount, in weapon) + 8f;
                    if (!TryGetCurrentTargetPos(
                            em, aims[m].Target, ship.Team, heal, muzzle, mountRange,
                            mapW, mapH, moonElapsed, aims[m].Focus, out ghostAim))
                    {
                        if (!em.Exists(aims[m].Target))
                        {
                            ghostAim = xf.Position;
                            targetDist = 0f;
                            desired = hullForward;
                        }
                        else
                        {
                            // Live lock, aim helper missed this tick — keep the last
                            // point so a close / pad flicker does not park the barrel.
                            ghostAim = aims[m].AimPoint;
                            if (targetDist < 0.05f)
                                targetDist = CannonLaserMath.MinTrackingDistance;
                        }
                    }
                }

                bool cannon = gunners.IsCreated
                    && ShipWeaponKind.IsCannonLaser(mount, gunners, m);
                MegaShipWeaponAim.RotateMountTowardWorldDir(
                    in xf, ref mount, desired, dt,
                    cannon ? CannonLaserMath.SlewDegPerSec : 0f);
                mounts[m] = mount;
                int targetGhost = targetDist > 0.05f
                    ? MegaShipWeaponAim.ReadGhostId(em, aims[m].Target)
                    : 0;
                MegaShipWeaponAim.WriteGhostedYaw(
                    gunners, m, in mount, ghostAim, targetDist, desired, targetGhost);
            }
        }

        /// <summary>
        /// Current (not lead) aim point for hybrid turret LookAt. Ships use combat aim,
        /// planets use the locked pad/moon, asteroids use the rock center.
        /// </summary>
        bool TryGetCurrentTargetPos(
            EntityManager em,
            Entity target,
            TeamId ownerTeam,
            bool heal,
            float3 from,
            float range,
            float mapW,
            float mapH,
            double moonElapsed,
            int focus,
            out float3 pos)
        {
            pos = default;
            if (target == Entity.Null || !em.Exists(target))
                return false;

            if (em.HasComponent<ShipState>(target) && em.HasComponent<LocalTransform>(target))
            {
                pos = MegaShipCombatAim.GetAimPoint(
                    em, target, em.GetComponentData<LocalTransform>(target));
                return true;
            }

            if (!heal
                && em.HasComponent<PlanetState>(target)
                && em.HasComponent<LocalTransform>(target))
            {
                if (focus != CannonLaserHitApply.FocusWholeEntity
                    && CannonLaserHitApply.TryGetSubjectAim(
                        em, target, ownerTeam, from, focus, mapW, mapH, moonElapsed,
                        out CannonLaserHitApply.PlanetSubjectAim subject))
                {
                    pos = subject.Aim;
                    return subject.Distance <= range;
                }

                return TryResolvePlanetAim(
                    target, ownerTeam, from, range, mapW, mapH, moonElapsed,
                    out pos, out _);
            }

            if (!heal
                && em.HasComponent<AsteroidState>(target)
                && em.HasComponent<LocalTransform>(target))
            {
                if (!em.GetComponentData<AsteroidState>(target).IsAliveForCombat)
                    return false;
                pos = em.GetComponentData<LocalTransform>(target).Position;
                return true;
            }

            return false;
        }

        static void ResizeAimSlots(DynamicBuffer<MegaShipAutoAimSlotElement> aims, int mountCount)
        {
            while (aims.Length < mountCount)
                aims.Add(default);
            while (aims.Length > mountCount)
                aims.RemoveAt(aims.Length - 1);
        }

        /// <summary>
        /// Drop projectile auto-locks only. Cannon laser slots stay so aiming the
        /// guns at a point does not wipe a live laser lock every tick.
        /// </summary>
        void ClearProjectileAimSlots(Entity mega)
        {
            var mounts = EntityManager.HasBuffer<ShipWeaponMountElement>(mega)
                ? EntityManager.GetBuffer<ShipWeaponMountElement>(mega)
                : default;
            var gunners = EntityManager.HasBuffer<MegaShipGunnerSlotElement>(mega)
                ? EntityManager.GetBuffer<MegaShipGunnerSlotElement>(mega)
                : default;
            if (mounts.IsCreated)
                ShipWeaponKind.RestoreMountKindsFromGhostedSlots(mounts, gunners);

            if (EntityManager.HasBuffer<MegaShipAutoAimSlotElement>(mega))
            {
                var aims = EntityManager.GetBuffer<MegaShipAutoAimSlotElement>(mega);
                for (int i = 0; i < aims.Length; i++)
                {
                    if (mounts.IsCreated && i < mounts.Length
                        && ShipWeaponKind.IsCannonLaser(mounts[i], gunners, i))
                        continue;
                    aims[i] = default;
                }
            }

            if (!gunners.IsCreated)
                return;

            for (int i = 0; i < gunners.Length; i++)
            {
                if (mounts.IsCreated && i < mounts.Length
                    && ShipWeaponKind.IsCannonLaser(mounts[i], gunners, i))
                    continue;
                var slot = gunners[i];
                slot.TargetDistance = 0f;
                slot.AimWorldX = 0f;
                slot.AimWorldZ = 0f;
                slot.TargetGhostId = 0;
                if (mounts.IsCreated && i < mounts.Length)
                    slot.CurrentYawDeg = MegaShipWeaponAim.GetLocalYawDeg(mounts[i].LocalRotation);
                gunners[i] = slot;
            }
        }

        /// <summary>
        /// Drop sticky target entities only. Gunner yaw is left alone (point aim still
        /// writes those slots). Next Fire press searches again.
        /// <paramref name="keepLaserPress"/> leaves the laser targets of a Fire press
        /// that is still down.
        /// </summary>
        void ClearAutoAimTargetSlots(Entity mega, bool keepLaserPress)
        {
            if (!EntityManager.HasBuffer<MegaShipAutoAimSlotElement>(mega))
                return;

            var aims = EntityManager.GetBuffer<MegaShipAutoAimSlotElement>(mega);
            for (int i = 0; i < aims.Length; i++)
            {
                if (keepLaserPress && aims[i].LaserPress != MegaShipAutoAimSlotElement.LaserPressFree)
                    continue;
                aims[i] = default;
            }
        }

        /// <summary>
        /// Drop all sticky locks and clear ghosted aim so clients park barrels on the hull.
        /// Next Fire press runs a fresh per-muzzle search.
        /// <paramref name="keepLaserPress"/> leaves the laser targets of a Fire press
        /// that is still down.
        /// </summary>
        void ClearAimSlots(Entity mega, bool keepLaserPress)
        {
            ClearAutoAimTargetSlots(mega, keepLaserPress);

            if (!EntityManager.HasBuffer<MegaShipGunnerSlotElement>(mega))
                return;

            var gunners = EntityManager.GetBuffer<MegaShipGunnerSlotElement>(mega);
            var mounts = EntityManager.HasBuffer<ShipWeaponMountElement>(mega)
                ? EntityManager.GetBuffer<ShipWeaponMountElement>(mega)
                : default;
            MegaShipWeaponAim.ClearUnoccupiedTracking(gunners, mounts);
        }

        /// <summary>True when the sticky slot is a rock, not a ship, turret, or moon.</summary>
        bool IsAsteroidLock(Entity target)
        {
            return target != Entity.Null
                && EntityManager.Exists(target)
                && EntityManager.HasComponent<AsteroidTag>(target);
        }

        /// <summary>
        /// Keep the last lock if it still exists, is a valid team, and is inside range
        /// from this gun's muzzle. mapW/mapH from <see cref="MapStateSingleton"/>.
        /// Range uses the target's current position; <see cref="MegaShipAutoAimSlotElement.AimPoint"/>
        /// is rewritten to the lead intercept each tick.
        /// </summary>
        bool TryKeepStickyTarget(
            Entity self,
            TeamId ownerTeam,
            bool heal,
            float3 from,
            float3 shooterVel,
            float bulletSpeed,
            float range,
            float mapW,
            float mapH,
            double moonElapsed,
            ref MegaShipAutoAimSlotElement aim,
            bool coneLock = false,
            float3 coneFwd = default)
        {
            Entity target = aim.Target;
            if (target == Entity.Null || target == self || !EntityManager.Exists(target))
            {
                aim = default;
                return false;
            }

            if (EntityManager.HasComponent<ShipState>(target)
                && EntityManager.HasComponent<LocalTransform>(target))
            {
                var other = EntityManager.GetComponentData<ShipState>(target);
                if (other.IsDead || other.Team == TeamId.None
                    || (heal ? other.Team != ownerTeam : other.Team == ownerTeam)
                    || TeamTruces.ShipsAtPeace(EntityManager, self, ownerTeam, target, other.Team))
                {
                    aim = default;
                    return false;
                }

                var xf = EntityManager.GetComponentData<LocalTransform>(target);
                float3 pos = MegaShipCombatAim.GetAimPoint(EntityManager, target, xf);
                if (!PassesRangeAndCone(from, coneFwd, pos, range, mapW, mapH, coneLock))
                    return false;

                if (coneLock)
                {
                    WriteHitscanAim(pos, from, mapW, mapH, ref aim);
                    return true;
                }

                WriteLeadAim(from, shooterVel, pos, ReadPlanarVelocity(target), bulletSpeed,
                    range, mapW, mapH, ref aim);
                return true;
            }

            if (!heal
                && EntityManager.HasComponent<PlanetState>(target)
                && EntityManager.HasComponent<LocalTransform>(target))
            {
                if (!TryResolvePlanetAim(
                        target, ownerTeam, from, range, mapW, mapH, moonElapsed,
                        out float3 planetAim, out float3 planetVel))
                {
                    aim = default;
                    return false;
                }

                if (!PassesRangeAndCone(from, coneFwd, planetAim, range, mapW, mapH, coneLock))
                    return false;

                if (coneLock)
                {
                    WriteHitscanAim(planetAim, from, mapW, mapH, ref aim);
                    return true;
                }

                WriteLeadAim(from, shooterVel, planetAim, planetVel, bulletSpeed,
                    range, mapW, mapH, ref aim);
                return true;
            }

            if (!heal
                && EntityManager.HasComponent<AsteroidState>(target)
                && EntityManager.HasComponent<LocalTransform>(target))
            {
                var rock = EntityManager.GetComponentData<AsteroidState>(target);
                if (!rock.IsAliveForCombat)
                {
                    aim = default;
                    return false;
                }

                float3 pos = EntityManager.GetComponentData<LocalTransform>(target).Position;
                if (!PassesRangeAndCone(from, coneFwd, pos, range, mapW, mapH, coneLock))
                    return false;

                if (coneLock)
                {
                    WriteHitscanAim(pos, from, mapW, mapH, ref aim);
                    return true;
                }

                WriteLeadAim(from, shooterVel, pos, ReadPlanarVelocity(target), bulletSpeed,
                    range, mapW, mapH, ref aim);
                return true;
            }

            aim = default;
            return false;
        }

        /// <summary>
        /// Auto-aim class order. Combat (ships, turrets, moon shields, other
        /// hostile targets) always beats asteroids, even when the rock is closer
        /// and even when the barrel is already locked on that rock.
        /// </summary>
        enum MegaShipAutoAimClass : byte
        {
            None = 0,
            Asteroid = 1,
            Combat = 2,
        }

        /// <summary>
        /// Closest in-range target from this muzzle. Enemy ships, enemy pads, and enemy
        /// moon shields compete by toroidal distance; asteroids are only used when
        /// none of those are in range and <paramref name="debugAsteroids"/> is set
        /// (projectile guns) or this caller is a cannon laser. A closer asteroid is
        /// never chosen while any enemy is inside <paramref name="range"/>. Two guns
        /// may lock the same entity.
        /// Used when a barrel has no live enemy lock (first press, rock lock that must
        /// yield, or the last target died / left range).
        /// Pass <see cref="MegaShipAutoAimClass.Asteroid"/> as <paramref name="betterThan"/>
        /// to search enemies only and leave the rock lock in place when none are in range.
        /// mapW/mapH from <see cref="MapStateSingleton"/>.
        /// </summary>
        bool TryAcquireClosestTarget(
            Entity self,
            TeamId ownerTeam,
            bool heal,
            float3 from,
            float3 shooterVel,
            float bulletSpeed,
            float range,
            float mapW,
            float mapH,
            double moonElapsed,
            MegaShipAutoAimClass betterThan,
            NativeArray<Entity> ships,
            NativeArray<ShipState> shipStates,
            NativeArray<LocalTransform> shipXfs,
            NativeArray<Entity> planets,
            bool debugAsteroids,
            NativeArray<Entity> asteroidEntities,
            NativeArray<AsteroidState> asteroidStates,
            NativeArray<LocalTransform> asteroidXfs,
            out Entity target,
            out float3 aimPoint,
            out float interceptDistance,
            bool coneLock = false,
            float3 coneFwd = default)
        {
            target = Entity.Null;
            aimPoint = default;
            interceptDistance = 0f;
            float3 nowPos = default;
            float3 nowVel = float3.zero;

            if (MegaShipAutoAimClass.Combat > betterThan)
            {
                float best = range;
                if (ships.IsCreated)
                {
                    int shipCount = math.min(ships.Length, math.min(shipStates.Length, shipXfs.Length));
                    for (int i = 0; i < shipCount; i++)
                    {
                        if (ships[i] == self)
                            continue;
                        var other = shipStates[i];
                        if (other.IsDead || other.Team == TeamId.None)
                            continue;
                        if (heal)
                        {
                            if (other.Team != ownerTeam)
                                continue;
                        }
                        else if (other.Team == ownerTeam
                                 || TeamTruces.ShipsAtPeace(EntityManager, self, ownerTeam, ships[i], other.Team))
                            continue;

                        // Acquire on current position (who is closest now). Lead is applied after.
                        float3 pos = MegaShipCombatAim.GetAimPoint(EntityManager, ships[i], shipXfs[i]);
                        float d = ToroidalMapEcs.ToroidalDistance(from, pos, mapW, mapH);
                        if (d >= best)
                            continue;
                        if (!PassesRangeAndCone(from, coneFwd, pos, range, mapW, mapH, coneLock))
                            continue;
                        best = d;
                        target = ships[i];
                        nowPos = pos;
                        nowVel = ReadPlanarVelocity(ships[i]);
                    }
                }

                if (heal)
                {
                    if (target == Entity.Null)
                        return false;
                    if (coneLock)
                    {
                        WriteHitscanAimValues(nowPos, from, mapW, mapH, out aimPoint, out interceptDistance);
                        return true;
                    }
                    WriteLeadAimValues(from, shooterVel, nowPos, nowVel, bulletSpeed, range,
                        mapW, mapH, out aimPoint, out interceptDistance);
                    return true;
                }

                if (planets.IsCreated)
                {
                    for (int p = 0; p < planets.Length; p++)
                    {
                        Entity planet = planets[p];
                        if (!TryResolvePlanetAim(
                                planet, ownerTeam, from, best, mapW, mapH, moonElapsed,
                                out float3 planetAim, out float3 planetVel))
                            continue;

                        float d = ToroidalMapEcs.ToroidalDistance(from, planetAim, mapW, mapH);
                        if (d >= best)
                            continue;
                        if (!PassesRangeAndCone(from, coneFwd, planetAim, range, mapW, mapH, coneLock))
                            continue;
                        best = d;
                        target = planet;
                        nowPos = planetAim;
                        nowVel = planetVel;
                    }
                }

                if (target != Entity.Null)
                {
                    if (coneLock)
                    {
                        WriteHitscanAimValues(nowPos, from, mapW, mapH, out aimPoint, out interceptDistance);
                        return true;
                    }
                    WriteLeadAimValues(from, shooterVel, nowPos, nowVel, bulletSpeed, range,
                        mapW, mapH, out aimPoint, out interceptDistance);
                    return true;
                }
            }

            if (heal)
                return false;

            if (debugAsteroids
                && MegaShipAutoAimClass.Asteroid > betterThan
                && asteroidEntities.IsCreated
                && asteroidStates.IsCreated
                && asteroidXfs.IsCreated)
            {
                float best = range;
                int rockCount = math.min(
                    asteroidEntities.Length, math.min(asteroidStates.Length, asteroidXfs.Length));
                for (int a = 0; a < rockCount; a++)
                {
                    var rock = asteroidStates[a];
                    if (!rock.IsAliveForCombat)
                        continue;

                    float3 rockPos = asteroidXfs[a].Position;
                    float d = ToroidalMapEcs.ToroidalDistance(from, rockPos, mapW, mapH);
                    if (d >= best)
                        continue;
                    if (!PassesRangeAndCone(from, coneFwd, rockPos, range, mapW, mapH, coneLock))
                        continue;
                    best = d;
                    target = asteroidEntities[a];
                    nowPos = rockPos;
                    nowVel = ReadPlanarVelocity(asteroidEntities[a]);
                }
            }

            if (target == Entity.Null)
                return false;

            if (coneLock)
            {
                WriteHitscanAimValues(nowPos, from, mapW, mapH, out aimPoint, out interceptDistance);
                return true;
            }

            WriteLeadAimValues(from, shooterVel, nowPos, nowVel, bulletSpeed, range,
                mapW, mapH, out aimPoint, out interceptDistance);
            return true;
        }

        /// <summary>
        /// Best enemy pad or moon shield on one planet — they compete
        /// by distance to the pad or the near side of the shield (body when the
        /// barrier is down). Returns false when the planet is friendly, empty,
        /// or out of range. Unowned moons lock.
        /// </summary>
        bool TryResolvePlanetAim(
            Entity planet,
            TeamId ownerTeam,
            float3 from,
            float range,
            float mapW,
            float mapH,
            double moonElapsed,
            out float3 aim,
            out float3 aimVel)
        {
            aim = default;
            aimVel = float3.zero;
            if (!CannonLaserHitApply.TryPickClosestSubject(
                    EntityManager, planet, ownerTeam, from, range, mapW, mapH, moonElapsed,
                    out CannonLaserHitApply.PlanetSubjectAim subject))
                return false;

            aim = subject.Aim;
            aimVel = subject.Velocity;
            return true;
        }

        /// <summary>
        /// True while a player's Fire press is still down on this titan, so its lasers
        /// may not leave a living target. False for AI titans.
        /// </summary>
        bool IsLaserPressHeld(Entity mega)
        {
            return EntityManager.HasComponent<ShipInput>(mega)
                && !EntityManager.HasComponent<BotShipBrain>(mega)
                && EntityManager.GetComponentData<ShipInput>(mega).IsFireDown();
        }

        /// <summary>
        /// Keeps the target this Fire press already chose. Range is not checked: the
        /// burn stops outside acquire range and resumes on the same target.
        /// False when this press holds no target: none found yet, or the last one is
        /// dead, captured or gone. The slot is then empty and the caller searches.
        /// Map size from <see cref="MapStateSingleton"/>.
        /// </summary>
        bool TryHoldLaserPress(
            Entity self,
            TeamId ownerTeam,
            bool heal,
            float3 from,
            float mapW,
            float mapH,
            double moonElapsed,
            ref MegaShipAutoAimSlotElement slot)
        {
            if (slot.LaserPress == MegaShipAutoAimSlotElement.LaserPressFree)
                return false;

            if (slot.LaserPress == MegaShipAutoAimSlotElement.LaserPressLocked
                && TryGetLaserSubjectAim(
                    self, ownerTeam, heal, from, mapW, mapH, moonElapsed, in slot, out float3 aim))
            {
                WriteHitscanAim(aim, from, mapW, mapH, ref slot);
                return true;
            }

            // Target gone. Search again this tick, with no new Fire press needed.
            slot = default;
            return false;
        }

        /// <summary>
        /// Current point of a laser target that can still be burned, at any distance:
        /// a living ship, the same pad or moon, or an unmined rock.
        /// </summary>
        bool TryGetLaserSubjectAim(
            Entity self,
            TeamId ownerTeam,
            bool heal,
            float3 from,
            float mapW,
            float mapH,
            double moonElapsed,
            in MegaShipAutoAimSlotElement slot,
            out float3 aim)
        {
            if (TryMeasureCannonCombat(
                    self, ownerTeam, heal, from, default, float.MaxValue, mapW, mapH, moonElapsed,
                    coneLock: false, in slot, out _, out aim, out _))
                return true;

            Entity target = slot.Target;
            if (heal
                || !IsAsteroidLock(target)
                || !EntityManager.HasComponent<AsteroidState>(target)
                || !EntityManager.HasComponent<LocalTransform>(target)
                || !EntityManager.GetComponentData<AsteroidState>(target).IsAliveForCombat)
                return false;

            aim = EntityManager.GetComponentData<LocalTransform>(target).Position;
            return true;
        }

        /// <summary>
        /// Cannon lock for this tick. Enemy ships, pads, and the moon compete by
        /// distance. The current combat subject is kept until another is closer
        /// by <see cref="CannonLaserMath.CombatRetargetHysteresis"/>, or it leaves
        /// acquire range. Asteroids are used only when no combat subject is in range.
        /// A player holding Fire only gets here while the press holds no living
        /// target (<see cref="TryHoldLaserPress"/>).
        /// </summary>
        bool TryUpdateCannonAim(
            Entity self,
            TeamId ownerTeam,
            bool heal,
            float3 from,
            float3 barrelFwd,
            float acquireRange,
            float mapW,
            float mapH,
            double moonElapsed,
            bool coneLock,
            in MegaShipAutoAimSlotElement current,
            NativeArray<Entity> ships,
            NativeArray<ShipState> shipStates,
            NativeArray<LocalTransform> shipXfs,
            NativeArray<Entity> planets,
            NativeArray<Entity> asteroidEntities,
            NativeArray<AsteroidState> asteroidStates,
            NativeArray<LocalTransform> asteroidXfs,
            out MegaShipAutoAimSlotElement aim)
        {
            aim = default;
            bool haveCurrent = TryMeasureCannonCombat(
                self, ownerTeam, heal, from, barrelFwd, acquireRange, mapW, mapH, moonElapsed,
                coneLock, in current, out float currentDist, out float3 currentAim, out int currentFocus);

            float bestDist = float.MaxValue;
            Entity bestTarget = Entity.Null;
            int bestFocus = CannonLaserHitApply.FocusWholeEntity;
            float3 bestAim = default;

            if (!heal && ships.IsCreated)
            {
                int shipCount = math.min(ships.Length, math.min(shipStates.Length, shipXfs.Length));
                for (int i = 0; i < shipCount; i++)
                {
                    if (ships[i] == self)
                        continue;
                    var other = shipStates[i];
                    if (other.IsDead || other.Team == TeamId.None || other.Team == ownerTeam
                        || TeamTruces.ShipsAtPeace(EntityManager, self, ownerTeam, ships[i], other.Team))
                        continue;
                    float3 pos = MegaShipCombatAim.GetAimPoint(EntityManager, ships[i], shipXfs[i]);
                    if (!PassesRangeAndCone(from, barrelFwd, pos, acquireRange, mapW, mapH, coneLock))
                        continue;
                    float d = ToroidalMapEcs.ToroidalDistance(from, pos, mapW, mapH);
                    if (d >= bestDist)
                        continue;
                    bestDist = d;
                    bestTarget = ships[i];
                    bestFocus = CannonLaserHitApply.FocusWholeEntity;
                    bestAim = pos;
                }
            }
            else if (heal && ships.IsCreated)
            {
                int shipCount = math.min(ships.Length, math.min(shipStates.Length, shipXfs.Length));
                for (int i = 0; i < shipCount; i++)
                {
                    if (ships[i] == self)
                        continue;
                    var other = shipStates[i];
                    if (other.IsDead || other.Team == TeamId.None || other.Team != ownerTeam)
                        continue;
                    float3 pos = MegaShipCombatAim.GetAimPoint(EntityManager, ships[i], shipXfs[i]);
                    if (!PassesRangeAndCone(from, barrelFwd, pos, acquireRange, mapW, mapH, coneLock))
                        continue;
                    float d = ToroidalMapEcs.ToroidalDistance(from, pos, mapW, mapH);
                    if (d >= bestDist)
                        continue;
                    bestDist = d;
                    bestTarget = ships[i];
                    bestFocus = CannonLaserHitApply.FocusWholeEntity;
                    bestAim = pos;
                }
            }

            if (!heal && planets.IsCreated)
            {
                for (int p = 0; p < planets.Length; p++)
                {
                    if (!CannonLaserHitApply.TryPickClosestSubject(
                            EntityManager, planets[p], ownerTeam, from, acquireRange, mapW, mapH, moonElapsed,
                            out CannonLaserHitApply.PlanetSubjectAim subject, coneLock, barrelFwd))
                        continue;
                    if (subject.Distance >= bestDist)
                        continue;
                    bestDist = subject.Distance;
                    bestTarget = planets[p];
                    bestFocus = subject.Focus;
                    bestAim = subject.Aim;
                }
            }

            bool same = haveCurrent
                        && bestTarget == current.Target
                        && bestFocus == currentFocus;
            if (haveCurrent
                && bestTarget != Entity.Null
                && !same
                && bestDist + CannonLaserMath.CombatRetargetHysteresis >= currentDist)
            {
                WriteHitscanAimValues(currentAim, from, mapW, mapH, out float3 keptPoint, out float keptDist);
                aim = new MegaShipAutoAimSlotElement
                {
                    Target = current.Target,
                    AimPoint = keptPoint,
                    InterceptDistance = keptDist,
                    Focus = currentFocus,
                };
                return true;
            }

            if (bestTarget != Entity.Null)
            {
                WriteHitscanAimValues(bestAim, from, mapW, mapH, out float3 point, out float dist);
                aim = new MegaShipAutoAimSlotElement
                {
                    Target = bestTarget,
                    AimPoint = point,
                    InterceptDistance = dist,
                    Focus = bestFocus,
                };
                return true;
            }

            if (haveCurrent)
            {
                WriteHitscanAimValues(currentAim, from, mapW, mapH, out float3 keptPoint, out float keptDist);
                aim = new MegaShipAutoAimSlotElement
                {
                    Target = current.Target,
                    AimPoint = keptPoint,
                    InterceptDistance = keptDist,
                    Focus = currentFocus,
                };
                return true;
            }

            if (heal
                || !asteroidEntities.IsCreated
                || !asteroidStates.IsCreated
                || !asteroidXfs.IsCreated)
                return false;

            float rockBest = acquireRange;
            Entity rock = Entity.Null;
            float3 rockPos = default;
            int rockCount = math.min(
                asteroidEntities.Length, math.min(asteroidStates.Length, asteroidXfs.Length));
            for (int a = 0; a < rockCount; a++)
            {
                if (!asteroidStates[a].IsAliveForCombat)
                    continue;
                float3 pos = asteroidXfs[a].Position;
                if (!PassesRangeAndCone(from, barrelFwd, pos, acquireRange, mapW, mapH, coneLock))
                    continue;
                float d = ToroidalMapEcs.ToroidalDistance(from, pos, mapW, mapH);
                if (d >= rockBest)
                    continue;
                rockBest = d;
                rock = asteroidEntities[a];
                rockPos = pos;
            }

            if (rock == Entity.Null)
                return false;

            WriteHitscanAimValues(rockPos, from, mapW, mapH, out float3 rockAim, out float rockDist);
            aim = new MegaShipAutoAimSlotElement
            {
                Target = rock,
                AimPoint = rockAim,
                InterceptDistance = rockDist,
                Focus = CannonLaserHitApply.FocusWholeEntity,
            };
            return true;
        }

        /// <summary>
        /// True when <paramref name="current"/> is still a living combat subject
        /// inside acquire range (and the cone, during point aim).
        /// </summary>
        bool TryMeasureCannonCombat(
            Entity self,
            TeamId ownerTeam,
            bool heal,
            float3 from,
            float3 barrelFwd,
            float acquireRange,
            float mapW,
            float mapH,
            double moonElapsed,
            bool coneLock,
            in MegaShipAutoAimSlotElement current,
            out float distance,
            out float3 aimPoint,
            out int focus)
        {
            distance = 0f;
            aimPoint = default;
            focus = CannonLaserHitApply.FocusWholeEntity;
            Entity target = current.Target;
            if (target == Entity.Null || target == self || !EntityManager.Exists(target))
                return false;

            if (EntityManager.HasComponent<ShipState>(target)
                && EntityManager.HasComponent<LocalTransform>(target))
            {
                var other = EntityManager.GetComponentData<ShipState>(target);
                if (other.IsDead || other.Team == TeamId.None)
                    return false;
                if (heal ? other.Team != ownerTeam : other.Team == ownerTeam)
                    return false;
                if (TeamTruces.ShipsAtPeace(EntityManager, self, ownerTeam, target, other.Team))
                    return false;
                float3 pos = MegaShipCombatAim.GetAimPoint(
                    EntityManager, target, EntityManager.GetComponentData<LocalTransform>(target));
                if (!PassesRangeAndCone(from, barrelFwd, pos, acquireRange, mapW, mapH, coneLock))
                    return false;
                distance = ToroidalMapEcs.ToroidalDistance(from, pos, mapW, mapH);
                aimPoint = pos;
                focus = CannonLaserHitApply.FocusWholeEntity;
                return true;
            }

            if (heal || current.Focus == CannonLaserHitApply.FocusWholeEntity)
                return false;
            if (!EntityManager.HasComponent<PlanetState>(target))
                return false;
            if (!CannonLaserHitApply.TryGetSubjectAim(
                    EntityManager, target, ownerTeam, from, current.Focus, mapW, mapH, moonElapsed,
                    out CannonLaserHitApply.PlanetSubjectAim subject))
                return false;
            if (!PassesRangeAndCone(from, barrelFwd, subject.Aim, acquireRange, mapW, mapH, coneLock))
                return false;
            distance = subject.Distance;
            aimPoint = subject.Aim;
            focus = subject.Focus;
            return true;
        }

        /// <summary>
        /// Owner Fire, or a player's Shift, ignoring both while the hull is in a planet
        /// orbit ring or fully landed on a gem moon (weapons stay locked — same gate as
        /// Phase B). Shift alone only aims. Phase B still waits for Fire.
        /// </summary>
        bool OwnerWantsLocks(Entity mega)
        {
            if (!EntityManager.HasComponent<ShipInput>(mega))
                return false;
            var input = EntityManager.GetComponentData<ShipInput>(mega);
            if (!input.IsFireDown() && !MegaShipWeaponAim.IsShiftAutoAim(in input))
                return false;
            if (EntityManager.HasComponent<ShipOrbitState>(mega)
                && EntityManager.GetComponentData<ShipOrbitState>(mega).InOrbitRing)
                return false;
            if (ShipMoonDockState.IsFullyLandedOnMoon(EntityManager, mega))
                return false;
            return true;
        }

        /// <summary>
        /// True while a player holds Shift on this MEGA and the GameManager checkbox
        /// lets that auto-target. Reuses <see cref="ShipInput.Overdrive"/>
        /// as the heading-lock / auto-aim flag — MEGAs never apply overdrive burst.
        /// </summary>
        bool IsShiftAutoAim(Entity mega)
        {
            return EntityManager.HasComponent<ShipInput>(mega)
                && MegaShipWeaponAim.IsShiftAutoAim(EntityManager.GetComponentData<ShipInput>(mega));
        }

        /// <summary>True while Shift or an AI brain holds every barrel on one aim point.</summary>
        bool IsPointAim(Entity mega)
        {
            return EntityManager.HasComponent<ShipInput>(mega)
                && MegaShipWeaponAim.IsPointAim(EntityManager.GetComponentData<ShipInput>(mega));
        }

        /// <summary>
        /// True while Shift is up. Projectile guns may track the cursor while the
        /// hull is thrusting or gliding. The cursor may still be behind the nose —
        /// callers park in that case. Cannon lasers are not part of this.
        /// </summary>
        bool IsIdleMouseAim(Entity mega)
        {
            if (!EntityManager.HasComponent<ShipInput>(mega))
                return false;
            return MegaShipWeaponAim.IsCursorAim(EntityManager.GetComponentData<ShipInput>(mega));
        }

        /// <summary>
        /// Drops cannon locks and ghosted aim when Fire is up while the hull is
        /// stopped. Projectile mouse-aim written earlier this tick is left alone.
        /// <paramref name="keepLaserPress"/> hides the beams but leaves the targets of
        /// a Fire press that is still down (weapons are locked in orbit).
        /// </summary>
        void ClearCannonAimSlots(Entity mega, bool keepLaserPress)
        {
            var mounts = EntityManager.HasBuffer<ShipWeaponMountElement>(mega)
                ? EntityManager.GetBuffer<ShipWeaponMountElement>(mega)
                : default;
            var gunners = EntityManager.HasBuffer<MegaShipGunnerSlotElement>(mega)
                ? EntityManager.GetBuffer<MegaShipGunnerSlotElement>(mega)
                : default;
            if (mounts.IsCreated)
                ShipWeaponKind.RestoreMountKindsFromGhostedSlots(mounts, gunners);

            if (EntityManager.HasBuffer<MegaShipAutoAimSlotElement>(mega))
            {
                var aims = EntityManager.GetBuffer<MegaShipAutoAimSlotElement>(mega);
                for (int i = 0; i < aims.Length; i++)
                {
                    if (!mounts.IsCreated || i >= mounts.Length
                        || !ShipWeaponKind.IsCannonLaser(mounts[i], gunners, i))
                        continue;
                    if (keepLaserPress && aims[i].LaserPress != MegaShipAutoAimSlotElement.LaserPressFree)
                        continue;
                    aims[i] = default;
                }
            }

            if (!gunners.IsCreated)
                return;

            for (int i = 0; i < gunners.Length; i++)
            {
                if (!mounts.IsCreated || i >= mounts.Length
                    || !ShipWeaponKind.IsCannonLaser(mounts[i], gunners, i))
                    continue;
                var slot = gunners[i];
                slot.TargetDistance = 0f;
                slot.AimWorldX = 0f;
                slot.AimWorldZ = 0f;
                slot.TargetGhostId = 0;
                slot.CurrentYawDeg = MegaShipWeaponAim.GetLocalYawDeg(mounts[i].LocalRotation);
                gunners[i] = slot;
            }
        }

        /// <summary>
        /// Snaps projectile mounts back onto hull forward. Cannon lasers are
        /// skipped when <paramref name="skipCannons"/> is set so a stopped hull
        /// can still auto-aim them. Used when the cursor is behind the nose.
        /// </summary>
        static void ParkMountsHullForward(
            in LocalTransform xf,
            DynamicBuffer<ShipWeaponMountElement> mounts,
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            float dt,
            bool skipCannons = false)
        {
            float3 hullForward = math.rotate(xf.Rotation, new float3(0f, 0f, 1f));
            hullForward.y = 0f;
            hullForward = math.normalizesafe(hullForward, new float3(0f, 0f, 1f));
            for (int m = 0; m < mounts.Length; m++)
            {
                var mount = mounts[m];
                bool cannon = ShipWeaponKind.IsCannonLaser(mount, gunners, m);
                if (skipCannons && cannon)
                    continue;
                MegaShipWeaponAim.RotateMountTowardWorldDir(
                    in xf, ref mount, hullForward, dt,
                    cannon ? CannonLaserMath.SlewDegPerSec : 0f);
                mounts[m] = mount;
                MegaShipWeaponAim.WriteGhostedYaw(gunners, m, in mount);
            }
        }

        /// <summary>
        /// Snap each MEGA gun toward the owner's mouse <b>point</b>, not a
        /// shared world direction. Barrels muted on the arsenal HUD park on
        /// hull forward instead of following the cursor.
        /// <para>
        /// [TITAN-ORBIT] A single hull-center direction makes every barrel fire
        /// parallel — fine on a tiny fighter, wrong on a wide MEGA. Reconstruct the
        /// cursor as <c>hull + AimPlanarDir × AimDistance</c> (same space as the
        /// unbounded hull), then aim each muzzle along the toroidal shortest path
        /// to that point so streams converge on the cursor.
        /// </para>
        /// </summary>
        void AimUnoccupiedMountsAtMouse(
            Entity mega,
            in LocalTransform xf,
            DynamicBuffer<ShipWeaponMountElement> mounts,
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            in ShipWeaponArmState arm,
            float mapW,
            float mapH,
            float dt,
            bool skipCannons = false)
        {
            float3 hullForward = math.rotate(xf.Rotation, new float3(0f, 0f, 1f));
            hullForward.y = 0f;
            hullForward = math.normalizesafe(hullForward, new float3(0f, 0f, 1f));

            bool haveInput = EntityManager.HasComponent<ShipInput>(mega);
            var input = haveInput
                ? EntityManager.GetComponentData<ShipInput>(mega)
                : default;
            float3 aimPoint = xf.Position;
            bool haveMousePoint = haveInput
                && MegaShipWeaponAim.TryGetOwnerMouseAimPoint(in xf, in input, out aimPoint);
            if (!haveMousePoint)
                aimPoint = xf.Position;

            int mountCount = mounts.Length;
            for (int m = 0; m < mountCount; m++)
            {
                var mount = mounts[m];
                if (skipCannons && ShipWeaponKind.IsCannonLaser(mount, gunners, m))
                    continue;
                // Muted barrels return to hull forward instead of tracking the cursor.
                if (!ShipWeaponArmState.IsArmed(in arm, m))
                {
                    bool mutedCannon = ShipWeaponKind.IsCannonLaser(mount, gunners, m);
                    MegaShipWeaponAim.RotateMountTowardWorldDir(
                        in xf, ref mount, hullForward, dt,
                        mutedCannon ? CannonLaserMath.SlewDegPerSec : 0f);
                    mounts[m] = mount;
                    MegaShipWeaponAim.WriteGhostedYaw(gunners, m, in mount);
                    continue;
                }

                float3 desired = hullForward;
                float targetDist = 0f;
                if (haveInput
                    && MegaShipWeaponAim.TryGetMuzzleDirToMousePoint(
                        in xf, in mount, in input, mapW, mapH, out float3 toCursor))
                {
                    desired = toCursor;
                    if (haveMousePoint)
                    {
                        float3 muzzle = ResolveMuzzle(xf, mount);
                        targetDist = math.length(
                            ToroidalMapEcs.ShortestOffsetXZ(muzzle, aimPoint, mapW, mapH));
                    }
                }

                bool mouseCannon = ShipWeaponKind.IsCannonLaser(mount, gunners, m);
                MegaShipWeaponAim.RotateMountTowardWorldDir(
                    in xf, ref mount, desired, dt,
                    mouseCannon ? CannonLaserMath.SlewDegPerSec : 0f);
                mounts[m] = mount;
                float3 ghostAim = haveMousePoint ? aimPoint : xf.Position;
                MegaShipWeaponAim.WriteGhostedYaw(gunners, m, in mount, ghostAim, targetDist, desired);
            }
        }

        /// <summary>
        /// Planar world velocity from <see cref="ShipKinematics"/>, or Physics when that
        /// ghost is missing (asteroids). Y is forced to 0.
        /// </summary>
        float3 ReadPlanarVelocity(Entity entity)
        {
            if (EntityManager.HasComponent<ShipKinematics>(entity))
            {
                float3 vel = EntityManager.GetComponentData<ShipKinematics>(entity).Velocity;
                vel.y = 0f;
                return vel;
            }

            if (EntityManager.HasComponent<PhysicsVelocity>(entity))
            {
                float3 vel = EntityManager.GetComponentData<PhysicsVelocity>(entity).Linear;
                vel.y = 0f;
                return vel;
            }

            return float3.zero;
        }

        /// <summary>
        /// Muzzle-relative bullet speed after the same bank modifiers Phase B applies.
        /// Lead must use this value or the intercept systematically under- or over-leads.
        /// A cycled Titan gun on a family or gear bank passes that weapon's level-7
        /// speed in <paramref name="selectedBulletSpeed"/>; 0 keeps the mount's catalog speed.
        /// Titan missiles use the mount's catalog Weapon Missile <c>bulletSpeed</c>
        /// (same as <see cref="RocketHomingFire"/>).
        /// </summary>
        static float ResolveLeadBulletSpeed(
            in ShipWeaponConfig weapon,
            in ShipWeaponMountElement mount,
            int bankIndex,
            int shipLevel,
            float selectedBulletSpeed)
        {
            if (RocketHomingFire.IsRocketBank(bankIndex))
            {
                return math.max(
                    PlanetaryDefenseAimMath.MinBulletSpeed,
                    RocketHomingFire.ResolveFlightSpeed(shipLevel, mount.BulletSpeed));
            }

            float mountSpeed = mount.BulletSpeed;
            if (selectedBulletSpeed > 0.01f)
                mountSpeed = selectedBulletSpeed;

            float speed = math.max(
                PlanetaryDefenseAimMath.MinBulletSpeed,
                BulletShotMath.ResolveMuzzleSpeed(mountSpeed, weapon.BulletSpeed));
            float damage = 1f;
            float maxDistance = 1f;
            float lifetime = 0f;
            float fireRate = 1f;
            BulletBankCombatLogic.ApplyFireModifiers(
                bankIndex, ref damage, ref speed, ref maxDistance, ref lifetime, ref fireRate);
            return math.max(PlanetaryDefenseAimMath.MinBulletSpeed, speed);
        }

        /// <summary>
        /// Range plus optional 33° barrel cone. Projectile guns ignore the cone.
        /// </summary>
        static bool PassesRangeAndCone(
            float3 from,
            float3 coneFwd,
            float3 targetPos,
            float range,
            float mapW,
            float mapH,
            bool coneLock)
        {
            if (coneLock)
                return CannonLaserMath.IsInRangeAndCone(
                    from, coneFwd, targetPos, range, mapW, mapH, out _);

            return ToroidalMapEcs.ToroidalDistance(from, targetPos, mapW, mapH) <= range;
        }

        /// <summary>Hitscan lock — current point, no projectile lead.</summary>
        static void WriteHitscanAim(
            float3 targetPos,
            float3 muzzle,
            float mapW,
            float mapH,
            ref MegaShipAutoAimSlotElement aim)
        {
            WriteHitscanAimValues(targetPos, muzzle, mapW, mapH, out float3 aimPoint, out float dist);
            aim.AimPoint = aimPoint;
            aim.InterceptDistance = dist;
        }

        /// <summary>Current target point and toroidal muzzle distance.</summary>
        static void WriteHitscanAimValues(
            float3 targetPos,
            float3 muzzle,
            float mapW,
            float mapH,
            out float3 aimPoint,
            out float interceptDistance)
        {
            aimPoint = targetPos;
            interceptDistance = ToroidalMapEcs.ToroidalDistance(muzzle, targetPos, mapW, mapH);
        }

        /// <summary>Writes lead intercept onto a sticky slot (keeps <see cref="MegaShipAutoAimSlotElement.Target"/>).</summary>
        static void WriteLeadAim(
            float3 muzzle,
            float3 shooterVel,
            float3 targetPos,
            float3 targetVel,
            float bulletSpeed,
            float engageRange,
            float mapW,
            float mapH,
            ref MegaShipAutoAimSlotElement aim)
        {
            WriteLeadAimValues(
                muzzle, shooterVel, targetPos, targetVel, bulletSpeed, engageRange,
                mapW, mapH, out float3 aimPoint, out float interceptDistance);
            aim.AimPoint = aimPoint;
            aim.InterceptDistance = interceptDistance;
        }

        /// <summary>
        /// Lead intercept for a known current position / velocity. Falls back to the
        /// current point when the quadratic has no solution (coincident muzzle).
        /// </summary>
        static void WriteLeadAimValues(
            float3 muzzle,
            float3 shooterVel,
            float3 targetPos,
            float3 targetVel,
            float bulletSpeed,
            float engageRange,
            float mapW,
            float mapH,
            out float3 aimPoint,
            out float interceptDistance)
        {
            // Hitscan weapons (cannon lasers pass 0). A 0-speed lead solve is a
            // hull-rendezvous point — while the Titan moves that sits well off
            // the target and the 33° burn cone fails every tick.
            if (bulletSpeed <= 0.01f)
            {
                WriteHitscanAimValues(targetPos, muzzle, mapW, mapH, out aimPoint, out interceptDistance);
                return;
            }

            if (MegaShipLeadAim.TryComputeFireSolution(
                    muzzle, shooterVel, targetPos, targetVel, bulletSpeed,
                    mapW, mapH, engageRange,
                    out _, out _, out interceptDistance, out aimPoint))
                return;

            aimPoint = targetPos;
            interceptDistance = 0f;
        }
    }
}
