using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: MEGA cannon barrels burn a continuous hitscan at
    /// firePower × fireRate DPS, ramped 50%→500% on the same burn subject.
    /// Energy stays at half that authored rate
    /// (<see cref="CannonLaserMath.EnergyPerDamage"/>) for the whole burn.
    /// After the pool is empty, lasers stay off until it rises
    /// strictly above 10%. <see cref="BulletSimulationSystem"/> calls
    /// <see cref="TryContinuousBurn"/> in strip order after the guns.
    /// World: ServerSimulation. Map size from <see cref="MapStateSingleton"/>.
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(BulletSimulationSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    public partial class CannonLaserCombatSystem : SystemBase
    {
        EntityQuery _megaQuery;

        /// <summary>Leftover cargo spill too small to spawn this tick (per victim).</summary>
        readonly Dictionary<Entity, float> _gemCarry = new Dictionary<Entity, float>(16);

        /// <summary>
        /// Last burn subject per cannon. A different ship, asteroid, pad, or moon
        /// restarts the DPS ramp at 50%. The same subject keeps charge through
        /// hide, Fire release, and lockout. Pads on one planet are different subjects.
        /// </summary>
        readonly Dictionary<LaserRampKey, LaserLockId> _lastLaserLock = new Dictionary<LaserRampKey, LaserLockId>(16);

        /// <summary>MEGAs whose lasers were walked by the bullet strip this tick.</summary>
        readonly HashSet<Entity> _handledShips = new HashSet<Entity>(8);

        bool _passLockout;
        bool _passWantedBurn;

        /// <summary>Laser mounts whose sequential energy slot was full this tick.</summary>
        readonly HashSet<int> _reservedMounts = new HashSet<int>(8);

        struct LaserRampKey : System.IEquatable<LaserRampKey>
        {
            public Entity Ship;
            public int Mount;

            public bool Equals(LaserRampKey other) => Ship == other.Ship && Mount == other.Mount;
            public override bool Equals(object obj) => obj is LaserRampKey other && Equals(other);
            public override int GetHashCode() => unchecked(Ship.GetHashCode() * 397 ^ Mount);
        }

        /// <summary>
        /// Ship / asteroid identity is the entity. A planet lock also stores which
        /// pad (<c>slot + 1</c>) or moon (<see cref="CannonLaserHitApply.FocusMoon"/>)
        /// is burning, so the next turret on that world restarts the ramp.
        /// </summary>
        struct LaserLockId : System.IEquatable<LaserLockId>
        {
            public Entity Target;
            public int Focus;

            public bool Equals(LaserLockId other) => Target == other.Target && Focus == other.Focus;
            public override bool Equals(object obj) => obj is LaserLockId other && Equals(other);
            public override int GetHashCode() => unchecked(Target.GetHashCode() * 397 ^ Focus);
        }

        /// <summary>Cache the MEGA query.</summary>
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
        }

        /// <summary>
        /// Hides beams on MEGAs the bullet strip did not walk (not firing, dead,
        /// or missing from that pass). Burns themselves run from
        /// <see cref="TryContinuousBurn"/> so they share strip order with the guns.
        /// </summary>
        protected override void OnUpdate()
        {
            using var megas = _megaQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < megas.Length; i++)
            {
                Entity mega = megas[i];
                if (!EntityManager.HasComponent<MegaShipState>(mega)
                    || !EntityManager.GetComponentData<MegaShipState>(mega).IsMega)
                    continue;
                if (_handledShips.Contains(mega))
                    continue;
                if (!HasCannonMount(mega))
                    continue;
                Quench(mega);
            }

            _handledShips.Clear();
        }

        /// <summary>True when this hull has at least one cannon-laser barrel.</summary>
        bool HasCannonMount(Entity mega)
        {
            if (!EntityManager.HasBuffer<ShipWeaponMountElement>(mega))
                return false;
            var mounts = EntityManager.GetBuffer<ShipWeaponMountElement>(mega);
            var gunners = EntityManager.HasBuffer<MegaShipGunnerSlotElement>(mega)
                ? EntityManager.GetBuffer<MegaShipGunnerSlotElement>(mega)
                : default;
            ShipWeaponKind.RestoreMountKindsFromGhostedSlots(mounts, gunners);
            for (int m = 0; m < mounts.Length; m++)
            {
                if (ShipWeaponKind.IsCannonLaser(mounts[m], gunners, m))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Marks this MEGA as handled by the bullet strip. Lockout clears only
        /// when the pool is strictly above 10% of max. Muted lasers are turned
        /// off so a silenced barrel cannot keep a beam.
        /// </summary>
        public void BeginLaserTick(Entity mega, float energy, float maxEnergy)
        {
            _handledShips.Add(mega);
            _passWantedBurn = false;
            _reservedMounts.Clear();
            var megaState = EntityManager.GetComponentData<MegaShipState>(mega);
            _passLockout = megaState.CannonLaserLockout;
            if (_passLockout && CannonLaserMath.IsLaserPoolReady(energy, maxEnergy))
                _passLockout = false;

            if (!EntityManager.HasBuffer<ShipWeaponMountElement>(mega))
                return;

            var mounts = EntityManager.GetBuffer<ShipWeaponMountElement>(mega);
            var gunners = EntityManager.HasBuffer<MegaShipGunnerSlotElement>(mega)
                ? EntityManager.GetBuffer<MegaShipGunnerSlotElement>(mega)
                : default;
            ShipWeaponKind.RestoreMountKindsFromGhostedSlots(mounts, gunners);
            var arm = ShipWeaponArmState.Resolve(EntityManager, mega);
            for (int m = 0; m < mounts.Length; m++)
            {
                if (!ShipWeaponKind.IsCannonLaser(mounts[m], gunners, m))
                    continue;
                if (!ShipWeaponArmState.IsArmed(in arm, m))
                    WriteLaserOff(gunners, m, mounts[m]);
            }
        }

        /// <summary>
        /// Marks this laser's energy square as full this tick so the beam
        /// may stay during its fire-rate wait. A skipped square is turned
        /// off in <see cref="EndLaserTick"/>.
        /// </summary>
        public void NoteReservedLaser(int mountIndex)
        {
            _reservedMounts.Add(mountIndex);
        }

        /// <summary>
        /// Writes lockout and the pulse flag after every laser in the strip
        /// has had its chance. Lockout latches only when the pool is empty.
        /// Energy itself is written by the bullet walk.
        /// </summary>
        public void EndLaserTick(Entity mega, float energy)
        {
            if (!math.isfinite(energy))
                energy = 0f;
            if (CannonLaserMath.IsLaserPoolEmpty(energy))
                _passLockout = true;

            if (EntityManager.HasBuffer<ShipWeaponMountElement>(mega))
            {
                var mounts = EntityManager.GetBuffer<ShipWeaponMountElement>(mega);
                var gunners = EntityManager.HasBuffer<MegaShipGunnerSlotElement>(mega)
                    ? EntityManager.GetBuffer<MegaShipGunnerSlotElement>(mega)
                    : default;
                ShipWeaponKind.RestoreMountKindsFromGhostedSlots(mounts, gunners);
                for (int m = 0; m < mounts.Length; m++)
                {
                    if (!ShipWeaponKind.IsCannonLaser(mounts[m], gunners, m))
                        continue;
                    if (_reservedMounts.Contains(m))
                        continue;
                    // Hide the beam for this tick. Do not forget the lock or
                    // wipe ramp seconds — a skipped square / one-tick miss
                    // used to restart 50% DPS on the same target.
                    WriteLaserOff(gunners, m, mounts[m]);
                }
            }

            var megaState = EntityManager.GetComponentData<MegaShipState>(mega);
            megaState.CannonLaserLockout = _passLockout;
            megaState.CannonLaserPulseOn = _passWantedBurn;
            EntityManager.SetComponentData(mega, megaState);
            _reservedMounts.Clear();
        }

        /// <summary>
        /// One laser barrel. While unlocked and armed on the arsenal HUD, drains
        /// half the authored DPS this tick and applies the full authored slice ×
        /// the lock ramp. A muted
        /// barrel is turned off and does not spend energy. No fire-rate wait — the
        /// beam is continuous. An empty pool latches lockout until energy is above 10%.
        /// </summary>
        public void TryContinuousBurn(
            Entity mega,
            int mountIndex,
            in ShipWeaponMountElement mount,
            ref float energy,
            float dt,
            float mapW,
            float mapH,
            double moonElapsed,
            double serverElapsed,
            Entity gemPrefab,
            float gemSpawnServerTime,
            bool topKiller,
            ref EntityCommandBuffer ecb)
        {
            var gunners = EntityManager.HasBuffer<MegaShipGunnerSlotElement>(mega)
                ? EntityManager.GetBuffer<MegaShipGunnerSlotElement>(mega)
                : default;
            if (!ShipWeaponKind.IsCannonLaser(mount, gunners, mountIndex) || mount.FirePower <= 0.01f)
            {
                WriteLaserOff(gunners, mountIndex, in mount);
                return;
            }

            // Arsenal mute. The strip walk already skips these, but a silenced
            // barrel must not spend energy or apply hitscan if it is passed in.
            var arm = ShipWeaponArmState.Resolve(EntityManager, mega);
            if (!ShipWeaponArmState.IsArmed(in arm, mountIndex))
            {
                WriteLaserOff(gunners, mountIndex, in mount);
                return;
            }

            var ship = EntityManager.GetComponentData<ShipState>(mega);
            if (_passLockout)
            {
                WriteLaserOff(gunners, mountIndex, in mount);
                return;
            }

            if (CannonLaserMath.IsLaserPoolEmpty(energy))
            {
                WriteLaserOff(gunners, mountIndex, in mount);
                _passLockout = true;
                return;
            }
            var xf = EntityManager.GetComponentData<LocalTransform>(mega);
            var weapon = EntityManager.HasComponent<ShipWeaponConfig>(mega)
                ? EntityManager.GetComponentData<ShipWeaponConfig>(mega)
                : default;
            var input = EntityManager.HasComponent<ShipInput>(mega)
                ? EntityManager.GetComponentData<ShipInput>(mega)
                : default;
            bool heal = EntityManager.HasComponent<ShipLoadoutState>(mega)
                        && EntityManager.GetComponentData<ShipLoadoutState>(mega).HealingBulletsActive;
            int attackerNet = EntityManager.HasComponent<GhostOwner>(mega)
                ? EntityManager.GetComponentData<GhostOwner>(mega).NetworkId
                : 0;

            float3 muzzle = ResolveMuzzle(xf, mount);
            float3 barrelFwd = MegaShipWeaponAim.GetBarrelForward(in xf, in mount);
            float acquireRange = ResolveRange(in mount, in weapon);
            var aims = EntityManager.HasBuffer<MegaShipAutoAimSlotElement>(mega)
                ? EntityManager.GetBuffer<MegaShipAutoAimSlotElement>(mega)
                : default;
            Entity target = Entity.Null;
            float3 aimPoint = muzzle;
            int focusHint = CannonLaserHitApply.FocusWholeEntity;
            if (aims.IsCreated && mountIndex < aims.Length && aims[mountIndex].Target != Entity.Null
                && aims[mountIndex].Target != mega)
            {
                target = aims[mountIndex].Target;
                aimPoint = aims[mountIndex].AimPoint;
                focusHint = aims[mountIndex].Focus;
            }

            // Burning past this barrel's max range used to keep a moon under fire
            // after it left acquire range. Out of range turns the beam off. The
            // charge does not survive that gap: coming back starts thin again.
            float3 preferredAim = aimPoint;
            bool haveLock = target != Entity.Null
                            && TryValidateLock(
                                mega, target, ship.Team, heal, muzzle, acquireRange,
                                mapW, mapH, moonElapsed, focusHint, preferredAim, out aimPoint);
            // With Shift up a laser needs a lock. Point aim (a player's Shift, or an AI
            // titan) keeps the beam on along the aim line without one.
            bool canBurn = haveLock;
            bool mouseStream = MegaShipWeaponAim.IsPointAim(in input);
            if (!canBurn && !mouseStream)
            {
                WriteLaserOff(gunners, mountIndex, in mount);
                ResetLaserRamp(mega, mountIndex, gunners);
                return;
            }

            int burnFocus = CannonLaserHitApply.FocusWholeEntity;
            float rampSeconds = 0f;
            bool restarted = false;
            if (canBurn)
            {
                burnFocus = focusHint;
                if (EntityManager.HasComponent<PlanetState>(target) && burnFocus == CannonLaserHitApply.FocusWholeEntity)
                {
                    burnFocus = CannonLaserHitApply.ResolvePlanetFocus(
                        EntityManager, target, ship.Team, aimPoint, mapW, mapH, moonElapsed);
                }

                rampSeconds = ResolveLockRampSeconds(
                    mega, mountIndex, target, aimPoint, burnFocus,
                    canBurn: true, cycleActive: true, gunners, out restarted);
            }

            // Energy is half of firePower × fireRate per second for the whole
            // burn. Damage still ramps 50%→500% of the full rate on a locked
            // subject (a retarget is thin again). Point aim with no lock
            // spends the same flat rate and deals no hitscan. A partial last
            // tick scales damage by the fraction of the energy slice the pool
            // could pay.
            float energyPerSec = CannonLaserMath.ComputeEnergyPerSecond(mount.FirePower, mount.FireRate);
            float energySlice = energyPerSec * math.max(0f, dt);
            float paid = energySlice;
            if (energy + 0.001f < energySlice)
            {
                if (energy > 0.0001f)
                {
                    paid = energy;
                    energy = 0f;
                }
                else
                {
                    WriteLaserOff(gunners, mountIndex, in mount);
                    if (restarted)
                        WriteLaserRamp(gunners, mountIndex, 0f);
                    _passLockout = true;
                    return;
                }
            }
            else
            {
                energy = math.max(0f, energy - energySlice);
            }

            float damageMul = canBurn ? CannonLaserMath.ComputeRampMultiplier(rampSeconds) : 1f;
            // Paid energy back to authored damage, so the cheaper drain does not
            // cut the damage with it.
            float slice = paid / CannonLaserMath.EnergyPerDamage * damageMul;

            _passWantedBurn = true;
            _reservedMounts.Add(mountIndex);
            if (CannonLaserMath.IsLaserPoolEmpty(energy))
                _passLockout = true;

            if (!canBurn)
            {
                WriteMouseAim(gunners, mountIndex, in xf, in mount, in input, barrelFwd, acquireRange, mapW, mapH);
                ResetLaserRamp(mega, mountIndex, gunners);
                return;
            }

            // Land the thin ramp before Apply. A structural change in the hit
            // used to drop the reset write and leave the next tick at full charge.
            if (restarted)
                WriteLaserRamp(gunners, mountIndex, 0f);

            if (!_gemCarry.TryGetValue(target, out float carry))
                carry = 0f;

            // Cannon barrels keep their catalog bank (they do not follow the B-key).
            // Mega guns stamp 0 extra levels; the laser uses that same rung so a
            // vs-asteroid / vs-ship / vs-moon row matches a projectile of this bank.
            int hullBank = 0;
            if (EntityManager.HasComponent<ShipLoadoutState>(mega))
                hullBank = BulletBankFireResolve.ResolveFireBankIndex(
                    EntityManager.GetComponentData<ShipLoadoutState>(mega));
            int laserBank = BulletBankFireResolve.ResolveMegaMountFireBank(in mount, hullBank);

            var hit = CannonLaserHitApply.Apply(
                EntityManager, ecb, target, ship.Team, attackerNet,
                muzzle, TeamCommandRoleRules.ScaleFirePower(slice, topKiller),
                heal, acquireRange, mapW, mapH, moonElapsed, serverElapsed,
                gemPrefab, gemSpawnServerTime, ref carry, mega, laserBank, 0, burnFocus);
            _gemCarry[target] = carry;

            // Apply can AddComponent (first ship hit stamps attribution, a pad
            // ensures its regen buffer). That structural change invalidates
            // every DynamicBuffer handle. Writing the reset through the
            // pre-hit gunners buffer dropped it, while _lastLaserLock already
            // named the new subject — the next tick treated the stale max as
            // charge on that new target and never returned to 50%.
            if (EntityManager.HasBuffer<MegaShipGunnerSlotElement>(mega))
                gunners = EntityManager.GetBuffer<MegaShipGunnerSlotElement>(mega);
            if (EntityManager.HasBuffer<MegaShipAutoAimSlotElement>(mega))
                aims = EntityManager.GetBuffer<MegaShipAutoAimSlotElement>(mega);

            // Count this slice even when it is the one that empties the target.
            // The kill check below parks the beam; the sequence must already
            // include the killing tick so the client float ends with the pop.
            BumpBurnSequence(gunners, mountIndex);

            // A dead pad leaves its planet alive, so check the pad itself. Keeping the
            // aim for one more snapshot drew the beam onto the next pad over.
            bool subjectLost = !IsLiveLockTarget(target)
                || (burnFocus != CannonLaserHitApply.FocusWholeEntity
                    && !CannonLaserHitApply.TryGetSubjectAim(
                        EntityManager, target, ship.Team, muzzle, burnFocus,
                        mapW, mapH, moonElapsed, out _));
            if (subjectLost)
            {
                // Free the slot. MegaShipAutoFireSystem picks the next target on the
                // following tick, on the same Fire press.
                if (aims.IsCreated && mountIndex < aims.Length)
                    aims[mountIndex] = default;
                WriteLaserOff(gunners, mountIndex, in mount);
                ResetLaserRamp(mega, mountIndex, gunners);
                return;
            }

            float3 ghostAim = math.lengthsq(hit.HitPoint) > 0.0001f ? hit.HitPoint : aimPoint;
            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(muzzle, ghostAim, mapW, mapH);
            offset.y = 0f;
            float dist = math.length(offset);
            float3 fireDir = dist > 0.05f ? offset / dist : barrelFwd;
            int ghostId = MegaShipWeaponAim.ReadGhostId(EntityManager, target);
            MegaShipWeaponAim.WriteGhostedYaw(
                gunners, mountIndex, in mount, ghostAim, dist, fireDir, ghostId);
            WriteLaserRamp(
                gunners,
                mountIndex,
                CannonLaserMath.StepRampSeconds(rampSeconds, dt, reset: restarted, charging: true));
        }

        /// <summary>
        /// Hides every cannon beam when Fire is up. Charge stays on the last
        /// lock entity so the same target does not restart at 50%. Lockout
        /// stays until the pool is above 10% of max. A player holding Shift keeps
        /// the published lock (no burn) so the target reticles can show it.
        /// </summary>
        void Quench(Entity mega)
        {
            bool showLocks = IsShowingLocksWithoutFire(mega);
            if (EntityManager.HasBuffer<ShipWeaponMountElement>(mega))
            {
                var mounts = EntityManager.GetBuffer<ShipWeaponMountElement>(mega);
                var gunners = EntityManager.HasBuffer<MegaShipGunnerSlotElement>(mega)
                    ? EntityManager.GetBuffer<MegaShipGunnerSlotElement>(mega)
                    : default;
                var aims = EntityManager.HasBuffer<MegaShipAutoAimSlotElement>(mega)
                    ? EntityManager.GetBuffer<MegaShipAutoAimSlotElement>(mega)
                    : default;
                ShipWeaponKind.RestoreMountKindsFromGhostedSlots(mounts, gunners);
                for (int m = 0; m < mounts.Length; m++)
                {
                    if (!ShipWeaponKind.IsCannonLaser(mounts[m], gunners, m))
                        continue;
                    // MegaShipAutoFireSystem wrote this slot earlier in the tick.
                    if (showLocks && aims.IsCreated && m < aims.Length
                        && aims[m].Target != Entity.Null && aims[m].Target != mega)
                        continue;
                    WriteLaserOff(gunners, m, mounts[m]);
                }
            }

            if (!EntityManager.HasComponent<MegaShipState>(mega))
                return;

            var megaState = EntityManager.GetComponentData<MegaShipState>(mega);
            if (EntityManager.HasComponent<ShipState>(mega)
                && CannonLaserMath.IsLaserPoolEmpty(
                    EntityManager.GetComponentData<ShipState>(mega).CurrentEnergy))
                megaState.CannonLaserLockout = true;

            megaState.CannonLaserPulseOn = false;
            EntityManager.SetComponentData(mega, megaState);
        }

        /// <summary>True while a living player holds Shift on this MEGA without firing.</summary>
        bool IsShowingLocksWithoutFire(Entity mega)
        {
            if (!EntityManager.HasComponent<ShipInput>(mega)
                || !EntityManager.HasComponent<ShipState>(mega)
                || EntityManager.GetComponentData<ShipState>(mega).IsDead)
                return false;
            var input = EntityManager.GetComponentData<ShipInput>(mega);
            return !input.IsFireDown() && MegaShipWeaponAim.IsShiftAutoAim(in input);
        }

        /// <summary>
        /// Sticky lock still exists and is a valid team. True only while the
        /// current aim point is inside <paramref name="range"/> (barrel max,
        /// not sticky keep-range).
        /// </summary>
        bool TryValidateLock(
            Entity self,
            Entity target,
            TeamId ownerTeam,
            bool heal,
            float3 muzzle,
            float range,
            float mapW,
            float mapH,
            double moonElapsed,
            int focusHint,
            float3 preferredAim,
            out float3 aimPoint)
        {
            aimPoint = muzzle;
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
                // A truce that starts mid-beam lets go of the target.
                if (TeamTruces.ShipsAtPeace(EntityManager, self, ownerTeam, target, other.Team))
                    return false;

                var xf = EntityManager.GetComponentData<LocalTransform>(target);
                aimPoint = MegaShipCombatAim.GetAimPoint(EntityManager, target, xf);
                // Range only. The barrel slews onto this lock; a cone test dropped
                // the beam whenever the muzzle had not finished the turn.
                return CannonLaserMath.IsInRange(
                    muzzle, aimPoint, range, mapW, mapH, out _);
            }

            if (!heal
                && EntityManager.HasComponent<PlanetState>(target)
                && EntityManager.HasComponent<LocalTransform>(target))
            {
                int focus = focusHint;
                if (focus == CannonLaserHitApply.FocusWholeEntity)
                {
                    focus = CannonLaserHitApply.ResolvePlanetFocus(
                        EntityManager, target, ownerTeam, preferredAim, mapW, mapH, moonElapsed);
                }

                if (focus == CannonLaserHitApply.FocusWholeEntity
                    || !CannonLaserHitApply.TryGetSubjectAim(
                        EntityManager, target, ownerTeam, muzzle, focus, mapW, mapH, moonElapsed,
                        out CannonLaserHitApply.PlanetSubjectAim subject))
                    return false;

                aimPoint = subject.Aim;
                return CannonLaserMath.IsInRange(
                    muzzle, aimPoint, range, mapW, mapH, out _);
            }

            if (!heal
                && EntityManager.HasComponent<AsteroidState>(target)
                && EntityManager.HasComponent<LocalTransform>(target))
            {
                var rock = EntityManager.GetComponentData<AsteroidState>(target);
                if (!rock.IsAliveForCombat)
                    return false;
                aimPoint = EntityManager.GetComponentData<LocalTransform>(target).Position;
                return CannonLaserMath.IsInRange(
                    muzzle, aimPoint, range, mapW, mapH, out _);
            }

            return false;
        }

        static float3 ResolveMuzzle(in LocalTransform xf, in ShipWeaponMountElement mount)
        {
            if (ShipWeaponPose.TryResolve(xf, mount, out float3 muzzle, out _))
                return muzzle;
            return xf.Position;
        }

        static float ResolveRange(in ShipWeaponMountElement mount, in ShipWeaponConfig weapon)
        {
            if (mount.BulletRange > 0.5f)
                return mount.BulletRange;
            if (weapon.BulletMaxDistance > 0.5f)
                return weapon.BulletMaxDistance;
            return MegaShipCatalog.DefaultCannonAcquireRange;
        }

        /// <summary>True when the lock can still take damage this tick.</summary>
        bool IsLiveLockTarget(Entity target)
        {
            if (target == Entity.Null || !EntityManager.Exists(target))
                return false;
            if (EntityManager.HasComponent<ShipState>(target))
                return !EntityManager.GetComponentData<ShipState>(target).IsDead;
            if (EntityManager.HasComponent<AsteroidState>(target))
                return EntityManager.GetComponentData<AsteroidState>(target).IsAliveForCombat;
            return true;
        }

        /// <summary>Publishes a live lock without applying another damage slice.</summary>
        void WriteLockAim(
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            int mountIndex,
            in LocalTransform xf,
            in ShipWeaponMountElement mount,
            Entity target,
            float3 aimPoint,
            float3 barrelFwd,
            float mapW,
            float mapH)
        {
            if (!gunners.IsCreated || mountIndex < 0 || mountIndex >= gunners.Length)
                return;

            float3 muzzle = ResolveMuzzle(in xf, in mount);
            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(muzzle, aimPoint, mapW, mapH);
            offset.y = 0f;
            float dist = math.length(offset);
            float3 fireDir = dist > 0.05f ? offset / dist : barrelFwd;
            int ghostId = MegaShipWeaponAim.ReadGhostId(EntityManager, target);
            MegaShipWeaponAim.WriteGhostedYaw(
                gunners, mountIndex, in mount, aimPoint, dist, fireDir, ghostId);
        }

        /// <summary>
        /// Point aim with no lock: keep the beam on along the aim ray
        /// (clamped to weapon range) so it matches the projectile guns.
        /// </summary>
        static void WriteMouseAim(
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            int mountIndex,
            in LocalTransform xf,
            in ShipWeaponMountElement mount,
            in ShipInput input,
            float3 barrelFwd,
            float range,
            float mapW,
            float mapH)
        {
            if (!gunners.IsCreated || mountIndex < 0 || mountIndex >= gunners.Length)
                return;

            float3 muzzle = ResolveMuzzle(in xf, in mount);
            float3 fireDir = barrelFwd;
            float dist = math.max(0.05f, range);
            float3 ghostAim = muzzle + fireDir * dist;
            if (MegaShipWeaponAim.TryGetOwnerMouseAimPoint(in xf, in input, out float3 mouse)
                && ToroidalMapEcs.IsValidMapSize(mapW, mapH))
            {
                float3 offset = ToroidalMapEcs.ShortestOffsetXZ(muzzle, mouse, mapW, mapH);
                offset.y = 0f;
                float mouseDist = math.length(offset);
                if (mouseDist > 0.05f)
                {
                    fireDir = offset / mouseDist;
                    dist = math.min(mouseDist, range);
                    ghostAim = muzzle + fireDir * dist;
                }
            }

            MegaShipWeaponAim.WriteGhostedYaw(
                gunners, mountIndex, in mount, ghostAim, dist, fireDir);
        }

        static void WriteLaserOff(
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            int mountIndex,
            in ShipWeaponMountElement mount)
        {
            if (!gunners.IsCreated || mountIndex < 0 || mountIndex >= gunners.Length)
                return;

            MegaShipWeaponAim.WriteGhostedYaw(gunners, mountIndex, in mount);
        }

        /// <summary>
        /// Current barrel ramp. A different burn subject restarts at 0 (50% DPS):
        /// another entity, or another pad / moon on the same planet. Leaving
        /// acquire range also clears it in <see cref="TryContinuousBurn"/>. The
        /// same subject keeps charge through Fire release or lockout.
        /// </summary>
        float ResolveLockRampSeconds(
            Entity mega,
            int mountIndex,
            Entity target,
            float3 aimPoint,
            int focus,
            bool canBurn,
            bool cycleActive,
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            out bool restarted)
        {
            restarted = false;
            _ = aimPoint;
            float current = 0f;
            if (gunners.IsCreated && mountIndex >= 0 && mountIndex < gunners.Length)
                current = math.max(0f, gunners[mountIndex].CannonLaserRampSeconds);

            if (!cycleActive)
            {
                ForgetLaserLock(mega, mountIndex);
                restarted = true;
                return 0f;
            }

            if (!canBurn || target == Entity.Null)
                return current;

            if (!EntityManager.HasComponent<PlanetState>(target))
                focus = CannonLaserHitApply.FocusWholeEntity;
            else if (focus == CannonLaserHitApply.FocusWholeEntity)
            {
                // No living pad or moon. Do not keep a fat ramp on a vague world lock.
                ForgetLaserLock(mega, mountIndex);
                restarted = true;
                return 0f;
            }

            var key = new LaserRampKey { Ship = mega, Mount = mountIndex };
            var id = new LaserLockId { Target = target, Focus = focus };
            if (!_lastLaserLock.TryGetValue(key, out LaserLockId previous) || !previous.Equals(id))
            {
                _lastLaserLock[key] = id;
                restarted = true;
                return 0f;
            }

            return current;
        }

        static void WriteLaserRamp(
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            int mountIndex,
            float rampSeconds)
        {
            if (!gunners.IsCreated || mountIndex < 0 || mountIndex >= gunners.Length)
                return;

            var slot = gunners[mountIndex];
            slot.CannonLaserRampSeconds = math.max(0f, rampSeconds);
            gunners[mountIndex] = slot;
        }

        /// <summary>
        /// One applied slice. Later aim / ramp writes copy the whole slot, so
        /// this stays set when the killing tick parks the beam.
        /// </summary>
        static void BumpBurnSequence(
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            int mountIndex)
        {
            if (!gunners.IsCreated || mountIndex < 0 || mountIndex >= gunners.Length)
                return;

            var slot = gunners[mountIndex];
            slot.CannonLaserBurnSequence++;
            gunners[mountIndex] = slot;
        }

        void ForgetLaserLock(Entity mega, int mountIndex)
        {
            _lastLaserLock.Remove(new LaserRampKey { Ship = mega, Mount = mountIndex });
        }

        /// <summary>
        /// The lock died or left acquire range. The next burn starts thin.
        /// </summary>
        void ResetLaserRamp(
            Entity mega,
            int mountIndex,
            DynamicBuffer<MegaShipGunnerSlotElement> gunners)
        {
            ForgetLaserLock(mega, mountIndex);
            WriteLaserRamp(gunners, mountIndex, 0f);
        }
    }
}
