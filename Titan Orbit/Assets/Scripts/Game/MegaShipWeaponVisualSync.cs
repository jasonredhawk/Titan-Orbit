using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

// EcsGameBridge lives in TitanOrbit (parent of this namespace).

namespace TitanOrbit.Game
{
    /// <summary>
    /// Live display poses for MEGA turret LookAt. Filled from hybrid proxies each frame
    /// so barrels track the <b>target</b>, not the lagged lead intercept.
    /// </summary>
    public static class MegaShipWeaponVisualTargets
    {
        struct Entry
        {
            public int GhostId;
            public Entity Entity;
            public Vector3 DisplayPos;
        }

        static readonly List<Entry> Entries = new List<Entry>(64);

        /// <summary>Rebuild from current hybrid proxies (no new ECS gather query).</summary>
        public static void RebuildFromProxies(EntityManager em, Dictionary<Entity, GameObject> proxies)
        {
            Entries.Clear();
            if (proxies == null)
                return;

            foreach (var kv in proxies)
            {
                if (kv.Value == null || !em.Exists(kv.Key))
                    continue;

                int ghostId = MegaShipWeaponAim.ReadGhostId(em, kv.Key);
                if (ghostId == 0)
                    continue;

                Entries.Add(new Entry
                {
                    GhostId = ghostId,
                    Entity = kv.Key,
                    DisplayPos = kv.Value.transform.position,
                });
            }
        }

        /// <summary>Ghost entity for a live hybrid proxy, if this id was rebuilt this frame.</summary>
        public static bool TryGetEntity(int ghostId, out Entity entity)
        {
            entity = Entity.Null;
            if (ghostId == 0)
                return false;

            for (int i = 0; i < Entries.Count; i++)
            {
                if (Entries[i].GhostId != ghostId)
                    continue;
                entity = Entries[i].Entity;
                return entity != Entity.Null;
            }

            return false;
        }

        /// <summary>Display position of a ghost id, tiled near <paramref name="reference"/>.</summary>
        public static bool TryGetDisplayPos(int ghostId, Vector3 reference, out Vector3 displayPos)
        {
            displayPos = reference;
            if (ghostId == 0)
                return false;

            for (int i = 0; i < Entries.Count; i++)
            {
                if (Entries[i].GhostId != ghostId)
                    continue;

                displayPos = TileNear(Entries[i].DisplayPos, reference);
                return true;
            }

            return false;
        }

        /// <summary>Tiles a ghosted XZ point next to <paramref name="reference"/> (toroidal map).</summary>
        public static bool TryGetTiledPoint(float worldX, float worldZ, Vector3 reference, out Vector3 displayPos)
        {
            displayPos = reference;
            if (math.abs(worldX) + math.abs(worldZ) < 0.05f)
                return false;
            displayPos = TileNear(new Vector3(worldX, reference.y, worldZ), reference);
            return true;
        }

        /// <summary>
        /// True when this ghost / world point still has a live ship, rock, pad, or
        /// moon. Closest obstacle wins — a corpse at the last AimWorld must not
        /// stay locked just because a neighbor sits inside a wide reach. That
        /// pinned parked Titan beams on dead rocks until the hull moved.
        /// </summary>
        public static bool IsLiveLock(EntityManager em, int ghostId, float aimX, float aimZ)
        {
            if (ghostId != 0)
            {
                if (TryGetEntity(ghostId, out Entity ghost) && !IsLiveVisualTarget(em, ghost))
                    return false;
                return true;
            }

            return TryGetAimWorldLockEntity(em, aimX, aimZ, out _);
        }

        /// <summary>
        /// Server lock entity for ramp identity. Ghost id when the target is a
        /// ship; otherwise the obstacle sitting on AimWorld (asteroid / pad / moon).
        /// Do not use a clipped contact in front of that lock — that is not a retarget.
        /// </summary>
        public static bool TryGetLockEntity(
            EntityManager em,
            int ghostId,
            float aimX,
            float aimZ,
            out Entity entity)
        {
            entity = Entity.Null;
            if (ghostId != 0)
            {
                if (TryGetEntity(ghostId, out entity) && IsLiveVisualTarget(em, entity))
                    return true;
                entity = Entity.Null;
                return false;
            }

            return TryGetAimWorldLockEntity(em, aimX, aimZ, out entity);
        }

        static bool TryGetAimWorldLockEntity(
            EntityManager em,
            float aimX,
            float aimZ,
            out Entity entity)
        {
            entity = Entity.Null;
            if (math.abs(aimX) <= 0.05f && math.abs(aimZ) <= 0.05f)
                return false;

            var obstacles = BulletCosmeticHitQuery.CurrentObstacles;
            if (obstacles == null || obstacles.Count == 0)
                return false;
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return false;

            float3 aim = new float3(aimX, 0f, aimZ);
            double moonElapsed = 0d;
            PlanetGemMoonOrbitClock.TryGetElapsedSeconds(out moonElapsed, includeTickFraction: true);
            float bestDist = float.MaxValue;
            float bestFit = 0f;
            int best = -1;
            for (int i = 0; i < obstacles.Count; i++)
            {
                var o = obstacles[i];
                if (o.Kind != BulletCosmeticHitQuery.ObstacleKind.Asteroid
                    && o.Kind != BulletCosmeticHitQuery.ObstacleKind.Ship
                    && o.Kind != BulletCosmeticHitQuery.ObstacleKind.PlanetaryDefense
                    && o.Kind != BulletCosmeticHitQuery.ObstacleKind.Moon)
                    continue;

                LockFit(in o, moonElapsed, out float3 center, out float fitRadius);
                float d = ToroidalMapEcs.ToroidalDistance(aim, center, mapW, mapH);
                if (d >= bestDist)
                    continue;
                bestDist = d;
                bestFit = fitRadius;
                best = i;
            }

            if (best < 0)
                return false;

            var closest = obstacles[best];
            if (closest.SourceEntity != Entity.Null && !IsLiveVisualTarget(em, closest.SourceEntity))
                return false;

            // Tight body fit — leftover AimWorld after a kill sits on the corpse
            // center, not on a neighbor. A wide radius+1.5 swallow kept the beam
            // on empty space while Fire was held and the ship was parked.
            // Moons must use the orbiting shield/body, not the planet center with
            // the small body radius — that rejected every normal-range moon aim.
            if (bestDist > bestFit + 0.75f)
                return false;

            entity = closest.SourceEntity;
            return entity != Entity.Null;
        }

        /// <summary>
        /// Point and radius the live-lock test fits an aim against.
        /// A moon obstacle stores the planet center and the body radius; the
        /// shield sits on the orbit, so the fit uses that shell instead.
        /// </summary>
        static void LockFit(
            in BulletCosmeticHitQuery.Obstacle o,
            double moonElapsed,
            out float3 center,
            out float fitRadius)
        {
            center = o.LogicalCenter;
            fitRadius = math.max(0.05f, o.Radius);
            if (o.Kind != BulletCosmeticHitQuery.ObstacleKind.Moon)
                return;

            center = PlanetOrbitMath.GetMoonWorldPosition(
                o.LogicalCenter,
                math.max(0.25f, o.Scale),
                o.PlanetLevel,
                o.PlanetId,
                moonElapsed,
                o.IsHomePlanet);
            fitRadius = PlanetGemMoonMath.GetMoonBulletHitRadiusWorld(
                o.Scale, o.IsHomePlanet, o.CurrentShield);
        }

        /// <summary>
        /// Dead ships, mined-out rocks, and client-culled asteroids are not locks.
        /// Seed-hydrated <see cref="AsteroidState.Health"/> stays full until
        /// <c>AsteroidDestroyedRpc</c>, so a client laser HP estimate of 0 is not
        /// a corpse — treating it as one dropped the beam and paused damage floats
        /// until the 1.25s optimistic hold snapped spawn HP back.
        /// </summary>
        public static bool IsLiveVisualTarget(EntityManager em, Entity target)
        {
            if (target == Entity.Null || !em.Exists(target))
                return false;
            if (em.HasComponent<ShipState>(target))
                return !em.GetComponentData<ShipState>(target).IsDead;
            if (em.HasComponent<AsteroidState>(target))
            {
                if (em.HasComponent<AsteroidClientCulledTag>(target))
                    return false;
                return em.GetComponentData<AsteroidState>(target).IsAliveForCombat;
            }

            return true;
        }

        static Vector3 TileNear(Vector3 logical, Vector3 reference)
        {
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return logical;

            float3 tiled = ToroidalMapEcs.GetDisplayPosition(
                (float3)logical, (float3)reference, mapW, mapH);
            return new Vector3(tiled.x, logical.y, tiled.z);
        }
    }

    /// <summary>
    /// Hybrid presentation: while a MEGA gun is tracking, LookAt the lock's <b>live</b>
    /// display pose from the current muzzle. Do not yaw to the lead intercept — that
    /// heading swings away from the target while the hull accelerates or turns.
    /// Idle guns park at ship-forward + hull-local yaw. Barrels muted in the arsenal
    /// HUD park on the hull and do not follow the cursor or a lock.
    /// </summary>
    public static class MegaShipWeaponVisualSync
    {
        /// <summary>
        /// Rotates cached turret joints on <paramref name="proxy"/> to the live MEGA aim.
        /// Barrels the arsenal HUD muted stay on the hull instead of tracking a lock or the cursor.
        /// </summary>
        public static void Apply(EntityManager em, Entity shipEntity, GameObject proxy)
        {
            if (proxy == null || shipEntity == Entity.Null || !em.Exists(shipEntity))
                return;
            if (!em.HasComponent<MegaShipState>(shipEntity)
                || !em.GetComponentData<MegaShipState>(shipEntity).IsMega)
                return;

            var binding = MegaShipWeaponVisualBinding.Ensure(proxy, shipEntity);
            if (binding == null || binding.YawRoots == null || binding.YawRoots.Length == 0)
                return;

            bool hasGunners = em.HasBuffer<MegaShipGunnerSlotElement>(shipEntity);
            var gunners = hasGunners
                ? em.GetBuffer<MegaShipGunnerSlotElement>(shipEntity)
                : default;
            bool hasMounts = em.HasBuffer<ShipWeaponMountElement>(shipEntity);
            var mounts = hasMounts
                ? em.GetBuffer<ShipWeaponMountElement>(shipEntity)
                : default;
            if (hasMounts && hasGunners)
                ShipWeaponKind.RestoreMountKindsFromGhostedSlots(mounts, gunners);

            Vector3 hullFwd = Flatten(proxy.transform.forward);
            Quaternion shipHeading = Quaternion.LookRotation(hullFwd, Vector3.up);
            // Fully landed and the Game Manager checkbox is on: barrels stay on
            // the nose. Mouse and combat locks would spin the guns in the portrait.
            bool landed = ShipWeaponManualAimVisual.ShouldParkLandedWeapons(em, shipEntity);
            bool localOwner = em.HasComponent<LocalPlayerShipTag>(shipEntity);
            bool ownerFiring = false;
            bool localIdle = false;
            if (localOwner && em.HasComponent<ShipInput>(shipEntity))
            {
                var localInput = em.GetComponentData<ShipInput>(shipEntity);
                ownerFiring = localInput.IsFireDown();
                localIdle = MegaShipWeaponAim.IsCursorAim(in localInput);
            }
            var arm = ShipWeaponArmState.Resolve(em, shipEntity);
            if (localOwner && hasMounts)
                arm = WeaponArmSelection.Overlay(in arm, mounts);

            int count = binding.YawRoots.Length;
            for (int i = 0; i < count; i++)
            {
                Transform yawRoot = binding.YawRoots[i];
                if (yawRoot == null)
                    continue;

                Quaternion desiredBarrelWorld;
                float yawDeg = 0f;
                if (landed)
                {
                    Vector3 landedRest = binding.RestBarrelLocalFwd != null && i < binding.RestBarrelLocalFwd.Length
                        ? binding.RestBarrelLocalFwd[i]
                        : Vector3.forward;
                    if (landedRest.sqrMagnitude < 1e-6f)
                        landedRest = Vector3.forward;
                    Quaternion landedRestLook = Quaternion.LookRotation(landedRest.normalized, Vector3.up);
                    yawRoot.rotation = shipHeading * Quaternion.Inverse(landedRestLook);
                    continue;
                }

                bool ghostTracking = hasGunners && i < gunners.Length
                    && MegaShipWeaponAim.IsTrackingAim(gunners[i]);
                bool liveTracking = ghostTracking
                    && MegaShipWeaponVisualTargets.IsLiveLock(
                        em,
                        gunners[i].TargetGhostId,
                        gunners[i].AimWorldX,
                        gunners[i].AimWorldZ);
                bool isCannon = hasMounts && hasGunners && i < mounts.Length
                    && ShipWeaponKind.IsCannonLaser(mounts[i], gunners, i);
                // Arsenal mute. Park on the hull — a silenced barrel must not
                // keep a world-yaw lock or swing onto the cursor.
                bool userOff = hasMounts && i < mounts.Length && !ShipWeaponArmState.IsArmed(in arm, i);
                if (userOff)
                {
                    desiredBarrelWorld = shipHeading;
                }
                else if (TryGetLocalOwnerMouseWorldDir(
                        em, shipEntity, yawRoot.position, out Vector3 ownerMouseDir)
                    && (!isCannon || !localIdle))
                {
                    // Projectile guns track the cursor while moving and while stopped.
                    // Shift auto-targeting never gets here: those barrels follow the
                    // server's locks below. Lasers do that without it as well.
                    desiredBarrelWorld = Quaternion.LookRotation(ownerMouseDir, Vector3.up);
                    binding.RememberWorldYaw(i, PlanarYaw(ownerMouseDir));
                }
                else if (localIdle && !isCannon)
                {
                    // Cursor behind the nose, or no aim sample: projectile guns
                    // stay on the hull. Lasers fall through to their auto-lock.
                    desiredBarrelWorld = shipHeading;
                }
                else if (isCannon
                    && TryGetCannonPlanetDir(
                        em, shipEntity, hasGunners, gunners, i, yawRoot.position, out Vector3 planetDir))
                {
                    desiredBarrelWorld = Quaternion.LookRotation(planetDir, Vector3.up);
                }
                else if (TryGetLiveTargetDir(
                    em, hasGunners, gunners, i, yawRoot.position, out Vector3 toTarget))
                {
                    desiredBarrelWorld = Quaternion.LookRotation(toTarget, Vector3.up);
                    binding.RememberWorldYaw(i, PlanarYaw(toTarget));
                }
                else
                {
                    bool haveYaw = false;
                    if (hasGunners && i < gunners.Length)
                    {
                        yawDeg = gunners[i].CurrentYawDeg;
                        haveYaw = true;
                    }
                    else if (hasMounts && i < mounts.Length)
                    {
                        yawDeg = MegaShipWeaponAim.GetLocalYawDeg(mounts[i].LocalRotation);
                        haveYaw = true;
                    }

                    if (!haveYaw)
                        continue;

                    // Client predicted TargetDistance often drops to 0 between snapshots.
                    // Hold the last LookAt / world yaw while Fire is still down —
                    // except cannon lasers whose lock is gone: park so they can
                    // pick up the next in-range target instead of staring at a corpse.
                    // Mouse aim ghosts a world heading and a cursor point, not an
                    // entity. Asteroid locks that are still alive already took the
                    // LookAt branch above.
                    bool mouseWorldYaw = ghostTracking
                        && !liveTracking
                        && gunners[i].TargetGhostId == 0
                        && (math.abs(gunners[i].AimWorldX) > 0.05f
                            || math.abs(gunners[i].AimWorldZ) > 0.05f);
                    if (liveTracking || mouseWorldYaw)
                    {
                        desiredBarrelWorld = Quaternion.AngleAxis(yawDeg, Vector3.up);
                        binding.RememberWorldYaw(i, yawDeg);
                    }
                    else if (!isCannon
                        && binding.TryGetHeldWorldYaw(i, ownerFiring, out float heldYaw))
                    {
                        desiredBarrelWorld = Quaternion.AngleAxis(heldYaw, Vector3.up);
                    }
                    else
                    {
                        desiredBarrelWorld = shipHeading * Quaternion.AngleAxis(yawDeg, Vector3.up);
                    }
                }

                if (isCannon)
                    desiredBarrelWorld = SlewCannonBarrel(yawRoot, desiredBarrelWorld);

                Vector3 restLocalFwd = binding.RestBarrelLocalFwd != null && i < binding.RestBarrelLocalFwd.Length
                    ? binding.RestBarrelLocalFwd[i]
                    : Vector3.forward;
                if (restLocalFwd.sqrMagnitude < 1e-6f)
                    restLocalFwd = Vector3.forward;
                Quaternion restLook = Quaternion.LookRotation(restLocalFwd.normalized, Vector3.up);
                yawRoot.rotation = desiredBarrelWorld * Quaternion.Inverse(restLook);
            }
        }

        /// <summary>
        /// Cannon planet lock: look at the committed pad or the moon's near-side
        /// surface, not the planet ghost center. That center left moon beams
        /// hitting the shield while the barrel pointed at the world.
        /// </summary>
        static bool TryGetCannonPlanetDir(
            EntityManager em,
            Entity shipEntity,
            bool hasGunners,
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            int mountIndex,
            Vector3 muzzleDisplay,
            out Vector3 worldDir)
        {
            worldDir = Vector3.forward;
            if (!hasGunners || mountIndex < 0 || mountIndex >= gunners.Length)
                return false;
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return false;

            var slot = gunners[mountIndex];
            if (!MegaShipWeaponVisualTargets.TryGetLockEntity(
                    em, slot.TargetGhostId, slot.AimWorldX, slot.AimWorldZ, out Entity planet)
                || planet == Entity.Null
                || !em.Exists(planet)
                || !em.HasComponent<PlanetState>(planet))
                return false;

            TeamId team = em.HasComponent<ShipState>(shipEntity)
                ? em.GetComponentData<ShipState>(shipEntity).Team
                : TeamId.None;
            double moonElapsed = 0d;
            PlanetGemMoonOrbitClock.TryGetElapsedSeconds(out moonElapsed, includeTickFraction: true);
            float3 from = (float3)muzzleDisplay;
            float3 hint = new float3(slot.AimWorldX, 0f, slot.AimWorldZ);
            int focus = CannonLaserHitApply.ResolvePlanetFocus(
                em, planet, team, hint, mapW, mapH, moonElapsed);
            if (focus == CannonLaserHitApply.FocusWholeEntity
                || !CannonLaserHitApply.TryGetSubjectAim(
                    em, planet, team, from, focus, mapW, mapH, moonElapsed,
                    out CannonLaserHitApply.PlanetSubjectAim subject))
                return false;

            float3 tiled = ToroidalMapEcs.GetDisplayPosition(subject.Aim, from, mapW, mapH);
            Vector3 toAim = Flatten((Vector3)tiled - muzzleDisplay);
            if (toAim.sqrMagnitude < 1e-6f)
                return false;
            worldDir = toAim.normalized;
            return true;
        }

        /// <summary>
        /// Cannon barrels sweep toward the aim. Projectile guns keep the snap LookAt.
        /// </summary>
        static Quaternion SlewCannonBarrel(Transform yawRoot, Quaternion desired)
        {
            float desiredYaw = PlanarYaw(desired * Vector3.forward);
            float currentYaw = yawRoot != null ? PlanarYaw(yawRoot.forward) : desiredYaw;
            float delta = Mathf.DeltaAngle(currentYaw, desiredYaw);
            float step = CannonLaserMath.SlewDegPerSec * Time.deltaTime;
            float yaw = currentYaw + Mathf.Clamp(delta, -step, step);
            return Quaternion.AngleAxis(yaw, Vector3.up);
        }

        /// <summary>
        /// World-planar direction from this muzzle to the sticky lock (live ghost, or
        /// tiled current target point — not the lead intercept).
        /// </summary>
        static bool TryGetLiveTargetDir(
            EntityManager em,
            bool hasGunners,
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            int mountIndex,
            Vector3 muzzleDisplay,
            out Vector3 worldDir)
        {
            worldDir = Vector3.forward;
            if (!hasGunners || mountIndex < 0 || mountIndex >= gunners.Length)
                return false;

            var slot = gunners[mountIndex];
            int ghostId = slot.TargetGhostId;
            if (ghostId != 0
                && MegaShipWeaponVisualTargets.IsLiveLock(em, ghostId, slot.AimWorldX, slot.AimWorldZ)
                && MegaShipWeaponVisualTargets.TryGetDisplayPos(
                    ghostId, muzzleDisplay, out Vector3 lockPos))
            {
                Vector3 toLock = Flatten(lockPos - muzzleDisplay);
                if (toLock.sqrMagnitude > 1e-6f)
                {
                    worldDir = toLock;
                    return true;
                }
            }

            // AimWorldX/Z is the target's current point. Planets / asteroids have
            // ghostId 0, so this is the usual LookAt path — only while something
            // live is still at that point (interpolated leftover after a kill is not).
            if (MegaShipWeaponVisualTargets.IsLiveLock(em, ghostId, slot.AimWorldX, slot.AimWorldZ)
                && MegaShipWeaponVisualTargets.TryGetTiledPoint(
                    slot.AimWorldX, slot.AimWorldZ, muzzleDisplay, out Vector3 aimPos))
            {
                Vector3 toAim = Flatten(aimPos - muzzleDisplay);
                if (toAim.sqrMagnitude > 1e-6f)
                {
                    worldDir = toAim;
                    return true;
                }
            }

            return false;
        }

        static float PlanarYaw(Vector3 v)
        {
            v = Flatten(v);
            return Mathf.Atan2(v.x, v.z) * Mathf.Rad2Deg;
        }

        /// <summary>
        /// Local MEGA owner: direction from this muzzle to the mouse world point
        /// so barrels converge. Projectile guns use this while thrusting and while
        /// gliding, when the point is in front. False while Shift is auto-targeting
        /// — the guns pick their own targets. Point aim (Shift)
        /// works behind the nose too, including lasers, and falls back to a shared
        /// hull-center dir when distance is missing.
        /// </summary>
        static bool TryGetLocalOwnerMouseWorldDir(
            EntityManager em,
            Entity shipEntity,
            Vector3 muzzleDisplay,
            out Vector3 worldDir)
        {
            worldDir = Vector3.forward;
            if (!em.HasComponent<LocalPlayerShipTag>(shipEntity)
                || !em.HasComponent<ShipInput>(shipEntity)
                || !em.HasComponent<LocalTransform>(shipEntity))
                return false;

            var input = em.GetComponentData<ShipInput>(shipEntity);
            if (MegaShipWeaponAim.IsShiftAutoAim(in input))
                return false;
            bool pointAim = MegaShipWeaponAim.IsPointAim(in input);

            var hull = em.GetComponentData<LocalTransform>(shipEntity);
            float mapW = 0f;
            float mapH = 0f;
            ToroidalMapEcs.TryGetMapSize(out mapW, out mapH);
            if (MegaShipWeaponAim.TryGetOwnerMouseAimPoint(in hull, in input, out float3 aimPoint)
                && MegaShipWeaponVisualTargets.TryGetTiledPoint(
                    aimPoint.x, aimPoint.z, muzzleDisplay, out Vector3 tiled))
            {
                if (!pointAim && !MegaShipWeaponAim.IsInFrontOfHull(in hull, aimPoint, mapW, mapH))
                    return false;

                Vector3 toPoint = Flatten(tiled - muzzleDisplay);
                if (toPoint.sqrMagnitude > 1e-6f)
                {
                    worldDir = toPoint;
                    return true;
                }
            }

            if (!pointAim)
                return false;

            Vector3 dir = Flatten(new Vector3(input.AimPlanarDir.x, 0f, input.AimPlanarDir.y));
            if (dir.sqrMagnitude < 1e-4f)
                return false;

            worldDir = dir;
            return true;
        }

        /// <summary>XZ unit vector; degenerate → +Z.</summary>
        public static Vector3 Flatten(Vector3 v)
        {
            v.y = 0f;
            return v.sqrMagnitude > 1e-8f ? v.normalized : Vector3.forward;
        }
    }

    /// <summary>
    /// One yaw joint per MEGA turret assembly, found anywhere under the hull.
    /// </summary>
    [DefaultExecutionOrder(67020)]
    public sealed class MegaShipWeaponVisualBinding : MonoBehaviour
    {
        /// <summary>Live hybrid MEGA turret bindings for cannon-laser beams.</summary>
        public static readonly List<MegaShipWeaponVisualBinding> Live =
            new List<MegaShipWeaponVisualBinding>(8);

        public Transform[] YawRoots;
        public Transform[] Barrels;
        public Vector3[] RestBarrelLocalFwd;
        public Entity ShipEntity;
        float[] _heldWorldYawDeg;
        float[] _heldWorldYawTime;

        void OnEnable()
        {
            if (!Live.Contains(this))
                Live.Add(this);
        }

        void OnDisable()
        {
            Live.Remove(this);
        }

        static readonly List<Transform> JointScratch = new List<Transform>(16);

        public static MegaShipWeaponVisualBinding Ensure(GameObject root, Entity shipEntity, int expectedMountCount = 0)
        {
            if (root == null)
                return null;

            var binding = root.GetComponent<MegaShipWeaponVisualBinding>();
            if (binding != null
                && binding.YawRoots != null
                && binding.RestBarrelLocalFwd != null
                && binding.Barrels != null
                && (expectedMountCount <= 0 || binding.YawRoots.Length == expectedMountCount))
            {
                binding.ShipEntity = shipEntity;
                return binding;
            }

            if (binding == null)
                binding = root.AddComponent<MegaShipWeaponVisualBinding>();

            binding.ShipEntity = shipEntity;
            CollectUniqueYawJoints(root.transform, JointScratch);
            int count = JointScratch.Count;
            binding.YawRoots = new Transform[count];
            binding.Barrels = new Transform[count];
            binding.RestBarrelLocalFwd = new Vector3[count];
            binding._heldWorldYawDeg = new float[count];
            binding._heldWorldYawTime = new float[count];
            for (int i = 0; i < count; i++)
            {
                Transform joint = JointScratch[i];
                binding.YawRoots[i] = joint;
                Transform barrel = FindBarrelUnder(joint);
                binding.Barrels[i] = barrel != null ? barrel : joint;
                if (joint != null)
                {
                    Vector3 barrelFwd = MegaShipWeaponVisualSync.Flatten(binding.Barrels[i].forward);
                    binding.RestBarrelLocalFwd[i] = joint.InverseTransformDirection(barrelFwd);
                    if (binding.RestBarrelLocalFwd[i].sqrMagnitude < 1e-6f)
                        binding.RestBarrelLocalFwd[i] = Vector3.forward;
                }
                else
                {
                    binding.RestBarrelLocalFwd[i] = Vector3.forward;
                }
            }

            return binding;
        }

        /// <summary>Store the last ghosted world fire heading for this mount.</summary>
        public void RememberWorldYaw(int mountIndex, float worldYawDeg)
        {
            EnsureHoldSlots();
            if (mountIndex < 0 || mountIndex >= _heldWorldYawDeg.Length)
                return;
            _heldWorldYawDeg[mountIndex] = worldYawDeg;
            _heldWorldYawTime[mountIndex] = Time.unscaledTime;
        }

        /// <summary>
        /// True when we should keep the last tracking world yaw (Fire held, or the
        /// ClientWorld TargetDistance flicker within 0.4s of a real lock).
        /// </summary>
        public bool TryGetHeldWorldYaw(int mountIndex, bool ownerFiring, out float worldYawDeg)
        {
            worldYawDeg = 0f;
            EnsureHoldSlots();
            if (mountIndex < 0 || mountIndex >= _heldWorldYawDeg.Length)
                return false;
            if (_heldWorldYawTime[mountIndex] <= 0f)
                return false;
            // Drop the hold on Fire release so a new press does not snap to the old lock.
            if (!ownerFiring)
            {
                _heldWorldYawTime[mountIndex] = 0f;
                return false;
            }
            if (Time.unscaledTime - _heldWorldYawTime[mountIndex] > 0.4f)
                return false;
            worldYawDeg = _heldWorldYawDeg[mountIndex];
            return true;
        }

        void EnsureHoldSlots()
        {
            int n = YawRoots != null ? YawRoots.Length : 0;
            if (_heldWorldYawDeg != null && _heldWorldYawDeg.Length == n)
                return;
            _heldWorldYawDeg = new float[n];
            _heldWorldYawTime = new float[n];
        }

        /// <summary>
        /// Walks the whole hull (including nested prefab instances) and keeps one yaw joint
        /// per turret: a child named <c>Turret</c> / <c>TurretBase</c>, not the rolled socket.
        /// </summary>
        public static void CollectUniqueYawJoints(Transform hull, List<Transform> into)
        {
            into.Clear();
            if (hull == null)
                return;

            MegaShipPartClassifier.CollectWeaponAssemblies(hull, into);
            var seen = new HashSet<int>();
            int write = 0;
            for (int i = 0; i < into.Count; i++)
            {
                Transform assembly = into[i];
                Transform joint = ResolveYawRoot(assembly, hull);
                if (joint == null)
                    joint = assembly;
                if (!seen.Add(joint.GetInstanceID()))
                    continue;
                into[write++] = joint;
            }

            if (write < into.Count)
                into.RemoveRange(write, into.Count - write);
        }

        /// <summary>Turret / TurretBase joint, walking up and down through nested parents.</summary>
        public static Transform ResolveYawRoot(Transform weapon, Transform hull)
        {
            if (weapon == null)
                return null;

            Transform down = FindYawJointUnder(weapon);
            if (down != null)
                return down;

            Transform t = weapon;
            while (t != null && t != hull)
            {
                if (IsYawJointName(t.name))
                    return t;
                t = t.parent;
            }

            return IsSocketOrFolderName(weapon.name) ? weapon : weapon;
        }

        static Transform FindYawJointUnder(Transform root)
        {
            if (root == null)
                return null;

            var all = root.GetComponentsInChildren<Transform>(true);
            Transform best = null;
            int bestDepth = int.MaxValue;
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null || t == root || !IsYawJointName(t.name))
                    continue;
                int depth = 0;
                Transform w = t;
                while (w != null && w != root)
                {
                    depth++;
                    w = w.parent;
                }

                if (w != root)
                    continue;
                if (depth < bestDepth)
                {
                    bestDepth = depth;
                    best = t;
                }
            }

            return best;
        }

        static Transform FindBarrelUnder(Transform joint)
        {
            if (joint == null)
                return null;

            var all = joint.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null || t == joint)
                    continue;
                if (MegaShipPartClassifier.IsWeaponMountTransform(t) && !IsYawJointName(t.name))
                    return t;
            }

            return joint;
        }

        /// <summary>The rotating piece inside a StarSparrow turret prefab.</summary>
        public static bool IsYawJointName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            if (name.IndexOf("TurretBase", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return string.Equals(name, "Turret", System.StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Placed hull socket or folder — must not be yawed (often rolled 90°).</summary>
        public static bool IsSocketOrFolderName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            if (string.Equals(name, "Turrets", System.StringComparison.OrdinalIgnoreCase))
                return true;
            if (name.IndexOf("Turret_Single", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (name.IndexOf("Parts_Turret", System.StringComparison.OrdinalIgnoreCase) >= 0
                && !string.Equals(name, "Turret", System.StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }
    }
}
