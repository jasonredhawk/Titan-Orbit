using System.Collections.Generic;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.ECS.Authoring;
using TitanOrbit.Generation;
using TitanOrbit.Shared;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Local muzzle resolve for cosmetic bullet VFX.
    /// <para>
    /// Prefers the live weapon component: <c>origin = weapon.position</c>, aim = <b>unbanked</b>
    /// planar <c>weapon.forward</c> (BankPivot roll stripped) + authored
    /// <see cref="ShipWeaponMountAuthoring.DirectionAngleDeg"/>. That keeps sequential fire aligned
    /// with each barrel mesh. MEGA hulls skip the live GO and aim each mount at the Shift
    /// mouse <b>point</b> (or ghosted fire heading) so mixed Gun / Cannon / Missile /
    /// Sniper prefabs cannot overwrite the server ray with a parent that still faces
    /// hull-forward. Falls back to ECS <see cref="ShipWeaponPose"/> when no live GO.
    /// Velocity is <c>aim * BulletSpeed + shipVel</c> (planar). Damage is server-side.
    /// </para>
    /// </summary>
    public static class BulletMuzzlePresentation
    {
        /// <summary>[UNITY] Created by <see cref="ShipBankVisualApplier"/> under the hull root.</summary>
        const string BankPivotName = "BankPivot";

        /// <summary>
        /// If presentation lags predicted sim by more than this × one-tick travel, use predicted pose
        /// for the ECS fallback path only (live GO path uses drawn weapon transforms).
        /// </summary>
        const float PresentationLagTicks = 1.25f;

        /// <summary>Minimum |vel| treated as real kinematics (not noise).</summary>
        const float MinKinematicsSpeed = 0.05f;

        /// <summary>Last hull position for pose-delta velocity fallback.</summary>
        static float3 s_LastHullPos;

        /// <summary>True after <see cref="s_LastHullPos"/> has been written once.</summary>
        static bool s_HasLastHullPos;

        /// <summary>Realtime of last hull sample (for delta dt).</summary>
        static float s_LastHullSampleTime;

        /// <summary>Scratch list for live weapon discovery (main thread only).</summary>
        static readonly List<LiveWeaponMount> s_LiveMountScratch = new List<LiveWeaponMount>(8);

        /// <summary>Scratch for <see cref="MegaShipPartClassifier.CollectWeaponAssemblies"/> (main thread only).</summary>
        static readonly List<Transform> s_AssemblyScratch = new List<Transform>(8);

        /// <summary>
        /// Last ghosted / AimWorld / Shift world yaw per MEGA mount. Owner-predicted
        /// <c>TargetDistance</c> flickers to 0 between snapshots — hold the fire heading
        /// so anticipation does not fall back to hull forward.
        /// </summary>
        const int MaxHeldMegaMounts = 32;
        const float MegaAimHoldSeconds = 0.4f;
        static readonly float[] s_HeldMegaWorldYawDeg = new float[MaxHeldMegaMounts];
        static readonly float[] s_HeldMegaWorldYawTime = new float[MaxHeldMegaMounts];

        /// <summary>One offensive barrel on the drawn hull (authoring + live Transform).</summary>
        struct LiveWeaponMount
        {
            public Transform Weapon;
            public float DirectionAngleDeg;
        }

        /// <summary>
        /// World Y of the drawn cannon for a visual tracer. Does not write components,
        /// spawn positions, or velocities. Server bullets and hit tests stay on Y = 0;
        /// the caller adds this only to the rendered shell.
        /// </summary>
        /// <remarks>
        /// Titans: live cannon-mesh tip (the mesh corner furthest along the barrel),
        /// so a tall turret does not fire from the yaw pivot.
        /// Every other hull: the live weapon transform's world Y, including BankPivot lift.
        /// If the drawn hull is missing, the baked mount height is used the same way.
        /// </remarks>
        public static bool TryGetVisualCannonHeight(
            EntityManager em,
            Entity shipEntity,
            int mountIndex,
            out float worldY)
        {
            worldY = 0f;
            if (!em.Exists(shipEntity) || mountIndex < 0)
                return false;

            // Titans — mesh tip on the turning barrel, not the play plane.
            if (IsMegaHull(em, shipEntity))
            {
                if (!TryResolveMuzzle(em, shipEntity, mountIndex, out float3 titanOrigin, out _, out _, out _))
                    return false;
                worldY = titanOrigin.y;
                return true;
            }

            // Every other ship — the same live barrel the muzzle flash uses.
            if (TryResolveLiveWeaponMuzzle(
                    em, shipEntity, mountIndex, out float3 liveOrigin, out _, out _))
            {
                worldY = liveOrigin.y;
                return true;
            }

            if (!TryResolveMuzzle(em, shipEntity, mountIndex, out float3 origin, out _, out _, out _))
                return false;
            worldY = origin.y;
            return true;
        }

        /// <summary>
        /// Resolves world muzzle origin/forward for one mount index on the local ship.
        /// Live GO path: tip position + unbanked planar forward of that weapon component.
        /// </summary>
        public static bool TryResolveMuzzle(
            EntityManager em,
            Entity shipEntity,
            int mountIndex,
            out float3 fireOrigin,
            out float3 fireForward,
            out bool isDisplaySpace,
            out float3 shipVel)
        {
            fireOrigin = default;
            fireForward = new float3(0f, 0f, 1f);
            isDisplaySpace = false;
            shipVel = float3.zero;

            if (!em.Exists(shipEntity))
                return false;

            // --- MEGA: ghosted turret yaw, not the drawn mesh ---
            // [TITAN-ORBIT] Live GO forward is wrong on mixed MEGA loadouts. Turret-style
            // guns rotate a child named Turret / TurretBase; the tagged prefab root (and
            // any ShipWeaponMountAuthoring on it) stays at bake facing — usually hull
            // forward. Anticipation + TryReprojectSpawn then overwrite the server ray
            // with that parent forward, so tracers look like they only fire ahead while
            // hits still land on the aimed target. Use the same yaw the server wrote
            // onto MegaShipGunnerSlotElement.CurrentYawDeg (world heading while tracking).
            if (IsMegaHull(em, shipEntity)
                && TryResolveMegaMuzzle(
                    em, shipEntity, mountIndex,
                    out fireOrigin, out fireForward, out isDisplaySpace, out shipVel))
                return true;

            // --- Preferred: live weapon component (position + unbanked aim) ---
            // Pair by mount buffer index. CannonIndex on the authoring is often 0 on every
            // barrel after a B-key mesh swap, and a unique-index match then sends both shots
            // through the first gun.
            if (TryResolveLiveWeaponMuzzle(em, shipEntity, mountIndex,
                    out fireOrigin, out fireForward, out float3 hullPosForVel))
            {
                // Live GO is display-tiled on remotes. Flight is always logical.
                if (em.HasComponent<LocalTransform>(shipEntity))
                {
                    float3 shipLogical = em.GetComponentData<LocalTransform>(shipEntity).Position;
                    fireOrigin = ToLogicalMuzzle(fireOrigin, shipLogical, hullPosForVel);
                }

                isDisplaySpace = false;
                shipVel = GetLocalShipVelocity(em, shipEntity, hullPosForVel);
                return true;
            }

            // --- Fallback: catalog/bake buffer + yaw-only ShipWeaponPose ---
            if (!TryGetLocalHullTransform(em, shipEntity, out LocalTransform shipTransform, out isDisplaySpace))
                return false;

            if (!TryGetMountElementFromBuffer(em, shipEntity, mountIndex, out ShipWeaponMountElement mount))
                return false;

            if (!ShipWeaponPose.TryResolve(shipTransform, mount, out fireOrigin, out fireForward))
                return false;

            if (isDisplaySpace && em.HasComponent<LocalTransform>(shipEntity))
            {
                float3 shipLogical = em.GetComponentData<LocalTransform>(shipEntity).Position;
                fireOrigin = ToLogicalMuzzle(fireOrigin, shipLogical, shipTransform.Position);
                isDisplaySpace = false;
            }

            shipVel = GetLocalShipVelocity(em, shipEntity, shipTransform.Position);
            fireForward.y = 0f;
            if (math.lengthsq(fireForward) < 0.0001f)
                fireForward = new float3(0f, 0f, 1f);
            else
                fireForward = math.normalize(fireForward);

            return true;
        }

        /// <summary>
        /// Count of live weapon barrels on the local hull (GO path). 0 when none / no hull.
        /// Used by anticipation volleys so index matches <see cref="TryResolveMuzzle"/>.
        /// </summary>
        public static int GetLiveWeaponMountCount(EntityManager em, Entity shipEntity)
        {
            if (!TryCollectLiveWeaponMounts(em, shipEntity, s_LiveMountScratch))
                return 0;
            return s_LiveMountScratch.Count;
        }

        /// <summary>
        /// Builds Starblast world velocity: <c>aim * BulletSpeed + shipVel</c> (planar).
        /// Matches <see cref="BulletSimulationSystem"/> server spawn math.
        /// </summary>
        public static float3 BuildBulletWorldVelocity(float3 fireForward, float bulletSpeed, float3 shipVel)
        {
            float3 aim = fireForward;
            aim.y = 0f;
            if (math.lengthsq(aim) < 0.0001f)
                aim = new float3(0f, 0f, 1f);
            else
                aim = math.normalize(aim);

            float3 v = shipVel;
            v.y = 0f;
            return aim * math.max(1f, bulletSpeed) + v;
        }

        /// <summary>
        /// Rewrites a spawn onto the shooter's drawn barrel (local MEGA or remote hull).
        /// Returns false when the hull/mount cannot be resolved — caller keeps server pose.
        /// Flight origin is always logical; display unwrap is render-only.
        /// </summary>
        public static bool TryReprojectSpawn(ref BulletVfxBridge.SpawnRequest req)
        {
            var world = EcsGameBridge.ClientWorld;
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;

            // [TITAN-ORBIT] MountIndex < 0 = world spawn (drone swarm) — keep server pose/velocity.
            if (req.MountIndex < 0)
                return false;

            if (!TryResolveShooterHull(
                    em, req.OwnerNetworkId, req.MountIndex,
                    out Entity hullEntity, out int mountIndex))
                return false;

            if (!em.HasComponent<ShipWeaponConfig>(hullEntity))
                return false;

            if (!TryResolveMuzzle(em, hullEntity, mountIndex, out float3 origin, out float3 forward,
                    out _, out float3 shipVel))
                return false;

            var weaponCfg = em.GetComponentData<ShipWeaponConfig>(hullEntity);
            req.SpawnPosition = origin;
            req.IsDisplaySpace = false;

            // MEGA auto-aim lives on the server. When the owner-predicted gunner slot is
            // parked (hull-forward), keep the SpawnRpc velocity — that is the ray that
            // already hit the planetary defense turret.
            if (IsMegaHull(em, hullEntity)
                && !MegaMountHasClientFireHeading(em, hullEntity, mountIndex))
                return true;

            // Idle theatrical clears the owner's command aim, so unaimed barrels are
            // hull-forward. Keep the server ray — it already converges on the bot
            // target — until the meshes track the ghosted aim point.
            if (em.HasComponent<ShipInput>(hullEntity)
                && em.GetComponentData<ShipInput>(hullEntity).TheatricalAutopilot
                && !ShipWeaponManualAimVisual.IsMouseTracking(em, hullEntity))
                return true;

            // Keep bank-modified speed from the server / anticipation plan. Only rebuild
            // direction from the drawn barrel + current ship vel.
            float3 oldPlanar = req.Velocity;
            oldPlanar.y = 0f;
            float3 shipPlanar = shipVel;
            shipPlanar.y = 0f;
            float bulletSpeed = math.length(oldPlanar - shipPlanar);
            if (bulletSpeed < 0.5f)
                bulletSpeed = math.length(oldPlanar);
            if (bulletSpeed < 0.5f)
                bulletSpeed = weaponCfg.BulletSpeed;
            req.Velocity = BuildBulletWorldVelocity(forward, bulletSpeed, shipVel);
            return true;
        }

        /// <summary>
        /// Local-owner wrapper — same as <see cref="TryReprojectSpawn"/>.
        /// </summary>
        public static bool TryReprojectLocalOwnerSpawn(ref BulletVfxBridge.SpawnRequest req) =>
            TryReprojectSpawn(ref req);

        /// <summary>
        /// Display-space barrel tip → logical / unbounded muzzle.
        /// Local hulls are identity (<c>shipDisplay == shipLogical</c>); remotes are hysteresis-tiled.
        /// </summary>
        public static float3 ToLogicalMuzzle(float3 visualMuzzle, float3 shipLogical, float3 shipDisplay)
        {
            float3 offset = visualMuzzle - shipDisplay;
            return new float3(shipLogical.x + offset.x, visualMuzzle.y, shipLogical.z + offset.z);
        }

        /// <summary>
        /// Hull that actually fired: the owner's ship. Walks hybrid proxies only —
        /// no ship <c>ToEntityArray</c>.
        /// </summary>
        public static bool TryResolveShooterHull(
            EntityManager em,
            int ownerNetworkId,
            int requestedMount,
            out Entity hullEntity,
            out int mountIndex)
        {
            hullEntity = Entity.Null;
            mountIndex = requestedMount;
            if (!TryFindShipProxyByNetworkId(em, ownerNetworkId, out Entity ownerShip))
                return false;

            hullEntity = ownerShip;
            return true;
        }

        static readonly List<Entity> s_ProxyShipScratch = new List<Entity>(64);

        /// <summary>
        /// Finds a ship ghost by NetworkId from hybrid proxy keys (join-safe).
        /// </summary>
        public static bool TryFindShipProxyByNetworkId(EntityManager em, int networkId, out Entity shipEntity)
        {
            shipEntity = Entity.Null;
            if (networkId <= 0 || ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            var visualizer = EcsWorldVisualizer.Active;
            if (visualizer == null)
                return false;

            visualizer.CopyLiveProxyEntities(s_ProxyShipScratch);
            for (int i = 0; i < s_ProxyShipScratch.Count; i++)
            {
                Entity entity = s_ProxyShipScratch[i];
                if (!em.Exists(entity) || !em.HasComponent<ShipTag>(entity))
                    continue;
                if (!em.HasComponent<GhostOwner>(entity))
                    continue;
                if (em.GetComponentData<GhostOwner>(entity).NetworkId != networkId)
                    continue;
                shipEntity = entity;
                return true;
            }

            return false;
        }

        /// <summary>
        /// True when <paramref name="ownerNetworkId"/> is the local player's GhostOwner id.
        /// </summary>
        public static bool IsLocalOwner(int ownerNetworkId)
        {
            if (ownerNetworkId <= 0)
                return false;

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (localId > 0)
                return ownerNetworkId == localId;

            var world = EcsGameBridge.ClientWorld;
            if (world == null || !world.IsCreated)
                return false;
            var em = world.EntityManager;
            if (!TryGetLocalShipEntity(em, out Entity shipEntity) ||
                !em.HasComponent<GhostOwner>(shipEntity))
                return false;
            return em.GetComponentData<GhostOwner>(shipEntity).NetworkId == ownerNetworkId;
        }

        /// <summary>
        /// Local ship via tag / GhostOwnerIsLocal first (works even when NetworkId lookup fails).
        /// </summary>
        public static bool TryGetLocalShipEntity(EntityManager em, out Entity shipEntity)
        {
            if (EcsGameBridge.TryGetLocalShipEntityOnWorld(EcsGameBridge.ClientWorld, out shipEntity) &&
                em.Exists(shipEntity))
                return true;

            shipEntity = Entity.Null;
            return false;
        }

        /// <summary>
        /// True when this ship is a live MEGA hull (catalog turret loadout).
        /// </summary>
        static bool IsMegaHull(EntityManager em, Entity shipEntity)
        {
            return em.HasComponent<MegaShipState>(shipEntity)
                && em.GetComponentData<MegaShipState>(shipEntity).IsMega;
        }

        /// <summary>
        /// MEGA muzzle from hull pose + ghosted world fire heading (same ray Phase B used).
        /// Do not LookAt a lagged aim point from the predicted muzzle — that over-rotates
        /// while the hull moves.
        /// </summary>
        static bool TryResolveMegaMuzzle(
            EntityManager em,
            Entity shipEntity,
            int mountIndex,
            out float3 fireOrigin,
            out float3 fireForward,
            out bool isDisplaySpace,
            out float3 shipVel)
        {
            fireOrigin = default;
            fireForward = new float3(0f, 0f, 1f);
            isDisplaySpace = false;
            shipVel = float3.zero;

            if (!TryGetLocalHullTransform(em, shipEntity, out LocalTransform shipTransform, out isDisplaySpace))
                return false;
            if (!TryGetMountElementFromBuffer(em, shipEntity, mountIndex, out ShipWeaponMountElement mount))
                return false;

            OverlayMegaMountAim(em, shipEntity, mountIndex, in shipTransform, ref mount);

            if (!ShipWeaponPose.TryResolve(shipTransform, mount, out fireOrigin, out fireForward))
                return false;

            if (isDisplaySpace && em.HasComponent<LocalTransform>(shipEntity))
            {
                float3 shipLogical = em.GetComponentData<LocalTransform>(shipEntity).Position;
                fireOrigin = ToLogicalMuzzle(fireOrigin, shipLogical, shipTransform.Position);
                isDisplaySpace = false;
            }

            // Drawn cannon tip. The baked mount is the yaw pivot, which stays put while the
            // barrel turns, so the flash and the tracer were leaving from the turret base.
            if (BulletVfxDriver.TryGetLiveFiringTip(
                    em, shipEntity, mountIndex, fireForward, out float3 visualTip, out float3 proxyHull)
                && em.HasComponent<LocalTransform>(shipEntity))
            {
                float3 shipLogical = em.GetComponentData<LocalTransform>(shipEntity).Position;
                fireOrigin = ToLogicalMuzzle(visualTip, shipLogical, proxyHull);
            }

            shipVel = GetLocalShipVelocity(em, shipEntity, shipTransform.Position);
            fireForward.y = 0f;
            if (math.lengthsq(fireForward) < 0.0001f)
                fireForward = new float3(0f, 0f, 1f);
            else
                fireForward = math.normalize(fireForward);
            return true;
        }

        /// <summary>
        /// True when this MEGA mount has Shift mouse-aim, a ghosted lock, AimWorld
        /// (planets / defense pads — <c>TargetGhostId</c> is 0), or a short Fire-held
        /// yaw hold. False means bake/park heading (usually hull forward).
        /// </summary>
        public static bool MegaMountHasClientFireHeading(
            EntityManager em,
            Entity shipEntity,
            int mountIndex)
        {
            if (!IsMegaHull(em, shipEntity))
                return false;
            if (!TryGetLocalHullTransform(em, shipEntity, out LocalTransform shipTransform, out _))
                return false;
            if (!TryGetMountElementFromBuffer(em, shipEntity, mountIndex, out ShipWeaponMountElement mount))
                return false;
            return OverlayMegaMountAim(em, shipEntity, mountIndex, in shipTransform, ref mount);
        }

        /// <summary>
        /// Overlay live Shift mouse-point aim (per muzzle) or the ghosted world fire heading.
        /// Returns true when the mount is pointing at a real fire target (not hull-park).
        /// </summary>
        static bool OverlayMegaMountAim(
            EntityManager em,
            Entity shipEntity,
            int mountIndex,
            in LocalTransform shipTransform,
            ref ShipWeaponMountElement mount)
        {
            MegaShipGunnerSlotElement slot = default;
            bool haveSlot = false;
            if (em.HasBuffer<MegaShipGunnerSlotElement>(shipEntity))
            {
                var gunners = em.GetBuffer<MegaShipGunnerSlotElement>(shipEntity);
                if (mountIndex >= 0 && mountIndex < gunners.Length)
                {
                    slot = gunners[mountIndex];
                    haveSlot = true;
                }
            }

            bool ownerFiring = em.HasComponent<LocalPlayerShipTag>(shipEntity)
                && em.HasComponent<ShipInput>(shipEntity)
                && em.GetComponentData<ShipInput>(shipEntity).Fire.IsSet;

            if (em.HasComponent<LocalPlayerShipTag>(shipEntity)
                && em.HasComponent<ShipInput>(shipEntity))
            {
                var input = em.GetComponentData<ShipInput>(shipEntity);
                if (input.Overdrive
                    && ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH)
                    && MegaShipWeaponAim.TryGetMuzzleDirToMousePoint(
                        in shipTransform, in mount, in input, mapW, mapH, out float3 toCursor))
                {
                    MegaShipWeaponAim.RotateMountTowardWorldDir(
                        in shipTransform, ref mount, toCursor, 0f);
                    RememberMegaWorldYaw(mountIndex, MegaShipWeaponAim.GetWorldYawDeg(toCursor));
                    return true;
                }
            }

            if (haveSlot && MegaShipWeaponAim.IsTrackingAim(in slot))
            {
                float3 trackDir = MegaShipWeaponAim.WorldDirFromYawDeg(slot.CurrentYawDeg);
                MegaShipWeaponAim.RotateMountTowardWorldDir(
                    in shipTransform, ref mount, trackDir, 0f);
                RememberMegaWorldYaw(mountIndex, slot.CurrentYawDeg);
                return true;
            }

            // Planetary defense pads / moons sit on stripped map bodies (ghostId 0).
            // AimWorldX/Z is the lock's current point — same fallback hybrid LookAt uses.
            if (haveSlot
                && TryGetMegaAimWorldDir(
                    in shipTransform, in mount, in slot, out float3 aimWorldDir))
            {
                MegaShipWeaponAim.RotateMountTowardWorldDir(
                    in shipTransform, ref mount, aimWorldDir, 0f);
                RememberMegaWorldYaw(mountIndex, MegaShipWeaponAim.GetWorldYawDeg(aimWorldDir));
                return true;
            }

            if (TryGetHeldMegaWorldYaw(mountIndex, ownerFiring, out float heldYaw))
            {
                MegaShipWeaponAim.RotateMountTowardWorldDir(
                    in shipTransform, ref mount,
                    MegaShipWeaponAim.WorldDirFromYawDeg(heldYaw), 0f);
                return true;
            }

            if (haveSlot)
            {
                mount.LocalRotation = quaternion.AxisAngle(
                    math.up(), math.radians(slot.CurrentYawDeg));
            }

            return false;
        }

        /// <summary>
        /// Toroidal muzzle → <see cref="MegaShipGunnerSlotElement.AimWorldX"/> when the
        /// slot stored a current lock point (defense turret / moon) even if TargetDistance
        /// flickered to 0 on the predicted ghost.
        /// </summary>
        static bool TryGetMegaAimWorldDir(
            in LocalTransform shipTransform,
            in ShipWeaponMountElement mount,
            in MegaShipGunnerSlotElement slot,
            out float3 worldDir)
        {
            worldDir = default;
            if (math.abs(slot.AimWorldX) + math.abs(slot.AimWorldZ) < 0.05f)
                return false;
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return false;
            if (!ShipWeaponPose.TryResolve(shipTransform, mount, out float3 muzzle, out _))
                muzzle = shipTransform.Position;
            float3 aim = new float3(slot.AimWorldX, muzzle.y, slot.AimWorldZ);
            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(muzzle, aim, mapW, mapH);
            offset.y = 0f;
            float len = math.length(offset);
            if (len < 0.05f)
                return false;
            worldDir = offset / len;
            return true;
        }

        static void RememberMegaWorldYaw(int mountIndex, float worldYawDeg)
        {
            if (mountIndex < 0 || mountIndex >= MaxHeldMegaMounts)
                return;
            s_HeldMegaWorldYawDeg[mountIndex] = worldYawDeg;
            s_HeldMegaWorldYawTime[mountIndex] = Time.unscaledTime;
        }

        static bool TryGetHeldMegaWorldYaw(int mountIndex, bool ownerFiring, out float worldYawDeg)
        {
            worldYawDeg = 0f;
            if (mountIndex < 0 || mountIndex >= MaxHeldMegaMounts)
                return false;
            if (s_HeldMegaWorldYawTime[mountIndex] <= 0f)
                return false;
            if (!ownerFiring)
            {
                s_HeldMegaWorldYawTime[mountIndex] = 0f;
                return false;
            }
            if (Time.unscaledTime - s_HeldMegaWorldYawTime[mountIndex] > MegaAimHoldSeconds)
                return false;
            worldYawDeg = s_HeldMegaWorldYawDeg[mountIndex];
            return true;
        }

        /// <summary>
        /// Live barrel tip + aim along that weapon component. BankPivot roll is stripped so aim
        /// matches the barrel’s hull-relative facing (not a banked wild XZ spray).
        /// </summary>
        static bool TryResolveLiveWeaponMuzzle(
            EntityManager em,
            Entity shipEntity,
            int mountIndex,
            out float3 fireOrigin,
            out float3 fireForward,
            out float3 hullPosForVel)
        {
            fireOrigin = default;
            fireForward = new float3(0f, 0f, 1f);
            hullPosForVel = float3.zero;

            if (!TryCollectLiveWeaponMounts(em, shipEntity, s_LiveMountScratch))
                return false;

            int count = s_LiveMountScratch.Count;
            if (count <= 0)
                return false;

            // Buffer slot i is the i-th live barrel (same order as the chassis bake).
            int idx = mountIndex % count;
            if (idx < 0)
                idx = 0;

            LiveWeaponMount live = s_LiveMountScratch[idx];
            if (live.Weapon == null)
                return false;

            // Exact component tip — BankPivot may lift Y; that is intentional for the flash.
            fireOrigin = live.Weapon.position;

            // --- Unbanked planar aim (strip BankPivot roll + pitch, keep weapon local yaw/pitch facing) ---
            // Mouse tracking already points the mesh at the cursor, so the authored
            // extra yaw would walk the tracer off that barrel.
            Vector3 unbankedFwd = GetUnbankedWorldForward(live.Weapon);
            float directionAngle = ShipWeaponManualAimVisual.IsMouseTracking(em, shipEntity)
                ? 0f
                : live.DirectionAngleDeg;
            if (!TryBuildPlanarAimFromWeaponForward(unbankedFwd, directionAngle, out fireForward))
                return false;

            if (TryGetLocalHullRoot(em, shipEntity, out Transform hullRoot) && hullRoot != null)
                hullPosForVel = hullRoot.position;
            else
                hullPosForVel = fireOrigin;

            return true;
        }

        /// <summary>
        /// World forward of <paramref name="weapon"/> with <c>BankPivot</c> roll and pitch removed
        /// so aim matches the hull-relative weapon component (same facing the player sees on the mesh).
        /// </summary>
        static Vector3 GetUnbankedWorldForward(Transform weapon)
        {
            if (weapon == null)
                return Vector3.forward;

            Transform bank = FindBankPivotAncestor(weapon);
            if (bank == null || bank.parent == null)
                return weapon.forward;

            // World → BankPivot local (includes roll) → world via hull parent (yaw only).
            Vector3 inBank = bank.InverseTransformDirection(weapon.forward);
            return bank.parent.TransformDirection(inBank);
        }

        /// <summary>Walks parents for the BankPivot created by <see cref="ShipBankVisualApplier"/>.</summary>
        static Transform FindBankPivotAncestor(Transform start)
        {
            Transform t = start;
            while (t != null)
            {
                if (t.name == BankPivotName)
                    return t;
                t = t.parent;
            }

            return null;
        }

        /// <summary>
        /// Planar XZ aim from a world forward, then optional yaw offset (legacy Starship).
        /// </summary>
        static bool TryBuildPlanarAimFromWeaponForward(
            Vector3 weaponForward,
            float directionAngleDeg,
            out float3 fireForward)
        {
            float3 fwd = weaponForward;
            fwd.y = 0f;
            if (math.lengthsq(fwd) < 0.0001f)
                fwd = new float3(0f, 0f, 1f);
            else
                fwd = math.normalize(fwd);

            float angleRad = math.radians(directionAngleDeg);
            float3 right = math.normalize(math.cross(new float3(0f, 1f, 0f), fwd));
            fireForward = math.normalize(fwd * math.cos(angleRad) + right * math.sin(angleRad));
            fireForward.y = 0f;
            if (math.lengthsq(fireForward) < 0.0001f)
                return false;
            fireForward = math.normalize(fireForward);
            return true;
        }

        /// <summary>
        /// One live barrel per weapon assembly, in the same walk order as the chassis bake.
        /// Skips the hidden original-part stash and inactive copies. Those duplicates share a
        /// side with the first gun; binding mount 1 to them draws both bullets from one barrel
        /// while the server still hits from both baked muzzles.
        /// </summary>
        static bool TryCollectLiveWeaponMounts(
            EntityManager em,
            Entity shipEntity,
            List<LiveWeaponMount> into)
        {
            into.Clear();
            if (!TryGetLocalHullRoot(em, shipEntity, out Transform hullRoot) || hullRoot == null)
                return false;

            MegaShipPartClassifier.CollectWeaponAssemblies(hullRoot, s_AssemblyScratch);
            var assemblies = s_AssemblyScratch;
            for (int i = 0; i < assemblies.Count; i++)
            {
                Transform t = assemblies[i];
                if (!IsLiveBarrelTransform(t, hullRoot))
                    continue;

                float directionAngleDeg = 0f;
                var auth = t.GetComponent<ShipWeaponMountAuthoring>();
                if (auth != null)
                    directionAngleDeg = auth.DirectionAngleDeg;

                into.Add(new LiveWeaponMount
                {
                    Weapon = t,
                    DirectionAngleDeg = directionAngleDeg,
                });
            }

            return into.Count > 0;
        }

        /// <summary>
        /// Drawn barrel only. Hidden stash copies and inactive leftovers are not muzzles.
        /// </summary>
        static bool IsLiveBarrelTransform(Transform t, Transform hullRoot)
        {
            if (t == null || t == hullRoot)
                return false;
            if (!t.gameObject.activeInHierarchy)
                return false;

            Transform walk = t;
            while (walk != null)
            {
                if (walk.name == ShipFamilyPartMatch.OriginalStashName)
                    return false;
                walk = walk.parent;
            }

            return true;
        }

        /// <summary>ECS mount buffer only (no GO recomposition).</summary>
        static bool TryGetMountElementFromBuffer(
            EntityManager em,
            Entity shipEntity,
            int mountIndex,
            out ShipWeaponMountElement mount)
        {
            mount = default;
            if (!em.HasBuffer<ShipWeaponMountElement>(shipEntity))
                return false;

            var mounts = em.GetBuffer<ShipWeaponMountElement>(shipEntity);
            if (mounts.Length <= 0)
                return false;

            int idx = mountIndex % mounts.Length;
            if (idx < 0)
                idx = 0;
            mount = mounts[idx];
            return true;
        }

        /// <summary>
        /// Hull GO for mount authorings. Registry first (local + remotes). Local visual root
        /// is only for the owner ship — never reuse it for a remote MEGA.
        /// </summary>
        static bool TryGetLocalHullRoot(EntityManager em, Entity shipEntity, out Transform hullRoot)
        {
            hullRoot = null;
            int networkId = 0;
            if (em.HasComponent<GhostOwner>(shipEntity))
                networkId = em.GetComponentData<GhostOwner>(shipEntity).NetworkId;

            if (networkId > 0 && ShipWeaponProxyRegistry.TryGetHull(networkId, out hullRoot) && hullRoot != null)
                return true;

            bool isLocal = TryGetLocalShipEntity(em, out Entity local) && local == shipEntity;
            if (!isLocal)
                return false;

            hullRoot = EcsWorldVisualizer.LocalPlayerShipVisualRoot;
            return hullRoot != null;
        }

        /// <summary>
        /// Hull transform for ECS fallback path: predicted when soft-track lags; else presentation.
        /// </summary>
        static bool TryGetLocalHullTransform(
            EntityManager em,
            Entity shipEntity,
            out LocalTransform shipTransform,
            out bool isDisplaySpace)
        {
            shipTransform = default;
            isDisplaySpace = false;

            bool hasPredicted = em.HasComponent<LocalTransform>(shipEntity);
            LocalTransform predicted = hasPredicted
                ? em.GetComponentData<LocalTransform>(shipEntity)
                : default;

            bool isLocal = TryGetLocalShipEntity(em, out Entity local) && local == shipEntity;
            bool hasPresentation = false;
            LocalTransform presentation = default;
            float scale = hasPredicted ? predicted.Scale : 1f;

            if (isLocal)
            {
                Transform visualRoot = EcsWorldVisualizer.LocalPlayerShipVisualRoot;
                if (visualRoot != null)
                {
                    presentation = LocalTransform.FromPositionRotationScale(
                        visualRoot.position, visualRoot.rotation, scale);
                    hasPresentation = true;
                }
                else if (ShipDisplayPose.HasLocalPose)
                {
                    presentation = LocalTransform.FromPositionRotationScale(
                        ShipDisplayPose.LocalPosition, ShipDisplayPose.LocalRotation, scale);
                    hasPresentation = true;
                }
            }
            else
            {
                int networkId = 0;
                if (em.HasComponent<GhostOwner>(shipEntity))
                    networkId = em.GetComponentData<GhostOwner>(shipEntity).NetworkId;
                if (networkId > 0 &&
                    ShipWeaponProxyRegistry.TryGetHull(networkId, out Transform remoteHull) &&
                    remoteHull != null)
                {
                    presentation = LocalTransform.FromPositionRotationScale(
                        remoteHull.position, remoteHull.rotation, scale);
                    hasPresentation = true;
                }
            }

            if (hasPredicted && hasPresentation)
            {
                float3 shipVel = ReadKinematicsOrZero(em, shipEntity);
                float tickTravel = math.max(math.length(shipVel) * (1f / 60f), 0.05f);
                float gap = math.distance(predicted.Position, presentation.Position);
                if (gap > tickTravel * PresentationLagTicks)
                {
                    shipTransform = predicted;
                    isDisplaySpace = false;
                    return true;
                }

                shipTransform = presentation;
                isDisplaySpace = true;
                return true;
            }

            if (hasPresentation)
            {
                shipTransform = presentation;
                isDisplaySpace = true;
                return true;
            }

            if (hasPredicted)
            {
                shipTransform = predicted;
                isDisplaySpace = false;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Ship planar velocity: kinematics if strong enough, else pose-delta of the hull.
        /// </summary>
        public static float3 GetLocalShipVelocity(EntityManager em, Entity shipEntity, float3 currentHullPos)
        {
            float3 kin = ReadKinematicsOrZero(em, shipEntity);
            if (math.lengthsq(kin) >= MinKinematicsSpeed * MinKinematicsSpeed)
            {
                if (TryGetLocalShipEntity(em, out Entity local) && local == shipEntity)
                    UpdateHullSample(currentHullPos);
                return kin;
            }

            // Pose-delta is a single-ship sample — remotes must not overwrite the local hull.
            if (!TryGetLocalShipEntity(em, out Entity owner) || owner != shipEntity)
                return kin;

            float now = Time.realtimeSinceStartup;
            float3 deltaVel = float3.zero;
            if (s_HasLastHullPos)
            {
                float dt = now - s_LastHullSampleTime;
                if (dt > 1e-4f && dt < 0.25f)
                {
                    float3 delta = currentHullPos - s_LastHullPos;
                    delta.y = 0f;
                    if (math.lengthsq(delta) > 1e-6f)
                        deltaVel = delta / dt;
                }
            }

            UpdateHullSample(currentHullPos);
            deltaVel.y = 0f;
            return deltaVel;
        }

        static float3 ReadKinematicsOrZero(EntityManager em, Entity shipEntity)
        {
            if (!em.HasComponent<ShipKinematics>(shipEntity))
                return float3.zero;
            float3 v = em.GetComponentData<ShipKinematics>(shipEntity).Velocity;
            v.y = 0f;
            return v;
        }

        static void UpdateHullSample(float3 currentHullPos)
        {
            s_LastHullPos = currentHullPos;
            s_LastHullPos.y = 0f;
            s_LastHullSampleTime = Time.realtimeSinceStartup;
            s_HasLastHullPos = true;
        }
    }
}
