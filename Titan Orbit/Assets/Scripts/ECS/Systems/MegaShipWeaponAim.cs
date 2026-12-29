using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Shared MEGA turret math: yaw a mount toward a world-planar aim and read the barrel
    /// forward used for bullets. Server combat writes hull-local
    /// <see cref="ShipWeaponMountElement.LocalRotation"/> and ghosts the lock's
    /// <b>current</b> point on <see cref="MegaShipGunnerSlotElement.AimWorldX"/> so hybrid
    /// meshes LookAt the target. <see cref="MegaShipGunnerSlotElement.CurrentYawDeg"/> is
    /// the world fire heading (lead) while tracking — bullets use that ray, not the mesh.
    /// Idle guns park with ghosted local yaw × live hull heading.
    /// <para>
    /// [TITAN-ORBIT] Desired aim must be a toroidal shortest-path direction
    /// (<see cref="TitanOrbit.Generation.ToroidalMapEcs.ShortestOffsetXZ"/>), never a raw
    /// world subtract across a seam. The ship hull transform is never wrapped.
    /// </para>
    /// Paired with <see cref="MegaShipAutoFireSystem"/>.
    /// Mounts snap to the aim heading — no traverse delay.
    /// </summary>
    public static class MegaShipWeaponAim
    {
        /// <summary>Squared length below which a planar direction cannot be normalized.</summary>
        const float MinDirectionSq = 0.0001f;

        /// <summary>
        /// Hull-local planar yaw in degrees from a mount's local rotation (0 = hull +Z).
        /// </summary>
        /// <param name="localRotation">Mount rotation relative to the hull.</param>
        /// <returns>Signed degrees, atan2(x, z) of the flattened local forward.</returns>
        public static float GetLocalYawDeg(in quaternion localRotation)
        {
            float3 fwd = math.mul(localRotation, new float3(0f, 0f, 1f));
            fwd.y = 0f;
            if (math.lengthsq(fwd) < MinDirectionSq)
                return 0f;
            return math.degrees(math.atan2(fwd.x, fwd.z));
        }

        /// <summary>
        /// World-planar barrel forward from hull pose + current mount yaw.
        /// Same contract as <see cref="ShipWeaponPose"/> fire direction (no presentation scale).
        /// </summary>
        /// <param name="hull">MEGA <see cref="LocalTransform"/> (unbounded, not wrapped).</param>
        /// <param name="mount">Mount whose <see cref="ShipWeaponMountElement.LocalRotation"/> is live.</param>
        /// <returns>Normalized XZ forward. Degenerate pose falls back to hull +Z.</returns>
        public static float3 GetBarrelForward(in LocalTransform hull, in ShipWeaponMountElement mount)
        {
            float3 localFwd = math.mul(mount.LocalRotation, new float3(0f, 0f, 1f));
            localFwd.y = 0f;
            if (math.lengthsq(localFwd) < MinDirectionSq)
                localFwd = new float3(0f, 0f, 1f);
            else
                localFwd = math.normalize(localFwd);

            float3 worldFwd = math.rotate(hull.Rotation, localFwd);
            worldFwd.y = 0f;
            if (math.lengthsq(worldFwd) < MinDirectionSq)
                worldFwd = math.rotate(hull.Rotation, new float3(0f, 0f, 1f));
            worldFwd.y = 0f;
            if (math.lengthsq(worldFwd) < MinDirectionSq)
                return new float3(0f, 0f, 1f);
            return math.normalize(worldFwd);
        }

        /// <summary>
        /// Snaps <paramref name="mount"/>.LocalRotation to a world-planar aim direction.
        /// Heading is the signed yaw from the MEGA hull's forward to the aim — not a full
        /// quaternion LookAt that can fight baked pitch on the mount.
        /// </summary>
        /// <param name="hull">MEGA hull transform (yaw-only sim, unbounded).</param>
        /// <param name="mount">Mount to rotate (written back by the caller).</param>
        /// <param name="desiredWorldDir">World XZ aim (already toroidal-shortest if from a target).</param>
        /// <param name="dt">Tick step. Used only when <paramref name="maxDegPerSec"/> is set.</param>
        /// <param name="maxDegPerSec">
        /// Turn cap. 0 snaps (projectile guns). Cannon lasers pass
        /// <see cref="CannonLaserMath.SlewDegPerSec"/>.
        /// </param>
        public static void RotateMountTowardWorldDir(
            in LocalTransform hull,
            ref ShipWeaponMountElement mount,
            float3 desiredWorldDir,
            float dt,
            float maxDegPerSec = 0f)
        {
            desiredWorldDir.y = 0f;
            if (!math.isfinite(desiredWorldDir.x) || !math.isfinite(desiredWorldDir.z)
                || math.lengthsq(desiredWorldDir) < MinDirectionSq)
                return;

            desiredWorldDir = math.normalize(desiredWorldDir);

            // --- Hull forward on XZ (ship heading) ---
            // [TITAN-ORBIT] Turret local yaw is an offset from this forward. The hull itself
            // is never wrapped; aim must already be a toroidal shortest-path direction.
            float3 hullFwd = math.rotate(hull.Rotation, new float3(0f, 0f, 1f));
            hullFwd.y = 0f;
            if (!math.isfinite(hullFwd.x) || !math.isfinite(hullFwd.z)
                || math.lengthsq(hullFwd) < MinDirectionSq)
                return;
            hullFwd = math.normalize(hullFwd);

            float desiredLocalYaw = SignedPlanarYawDeg(hullFwd, desiredWorldDir);
            float yaw = desiredLocalYaw;
            if (maxDegPerSec > 0f)
            {
                float current = GetLocalYawDeg(mount.LocalRotation);
                float delta = DeltaAngleDeg(current, desiredLocalYaw);
                float step = maxDegPerSec * math.max(0f, dt);
                if (math.abs(delta) > step)
                    delta = math.sign(delta) * step;
                yaw = current + delta;
            }

            mount.LocalRotation = quaternion.AxisAngle(math.up(), math.radians(yaw));
        }

        /// <summary>Signed yaw degrees from planar <paramref name="fromFwd"/> to <paramref name="toFwd"/> (Unity +Y, +Z forward).</summary>
        public static float SignedPlanarYawDeg(float3 fromFwd, float3 toFwd)
        {
            fromFwd.y = 0f;
            toFwd.y = 0f;
            if (math.lengthsq(fromFwd) < MinDirectionSq || math.lengthsq(toFwd) < MinDirectionSq)
                return 0f;
            fromFwd = math.normalize(fromFwd);
            toFwd = math.normalize(toFwd);
            float fromDeg = math.degrees(math.atan2(fromFwd.x, fromFwd.z));
            float toDeg = math.degrees(math.atan2(toFwd.x, toFwd.z));
            return DeltaAngleDeg(fromDeg, toDeg);
        }

        /// <summary>Shortest signed delta from <paramref name="current"/> to <paramref name="target"/> in degrees.</summary>
        public static float DeltaAngleDeg(float current, float target)
        {
            float diff = target - current;
            diff -= math.floor((diff + 180f) / 360f) * 360f;
            return diff;
        }

        /// <summary>
        /// True when this slot is tracking — <see cref="MegaShipGunnerSlotElement.CurrentYawDeg"/>
        /// is a world fire heading, not a hull-local park yaw. GhostId stays set
        /// on a sticky lock even when quantized <c>TargetDistance</c> interpolates
        /// through 0 between snapshots. Asteroids and defense pads have GhostId 0,
        /// so AimWorld also counts (otherwise the client never sees a rock lock).
        /// </summary>
        public static bool IsTrackingAim(in MegaShipGunnerSlotElement slot)
        {
            return slot.TargetDistance > 0.05f
                   || slot.TargetGhostId != 0
                   || math.abs(slot.AimWorldX) > 0.05f
                   || math.abs(slot.AimWorldZ) > 0.05f;
        }

        /// <summary>World-planar yaw in degrees from a flattened XZ direction (0 = world +Z).</summary>
        public static float GetWorldYawDeg(float3 worldDir)
        {
            worldDir.y = 0f;
            if (math.lengthsq(worldDir) < MinDirectionSq)
                return 0f;
            worldDir = math.normalize(worldDir);
            return math.degrees(math.atan2(worldDir.x, worldDir.z));
        }

        /// <summary>Unit XZ direction from a world-planar yaw in degrees.</summary>
        public static float3 WorldDirFromYawDeg(float worldYawDeg)
        {
            float r = math.radians(worldYawDeg);
            return new float3(math.sin(r), 0f, math.cos(r));
        }

        /// <summary>
        /// World aim point from a tracking slot (Y supplied by the caller — muzzle or hull).
        /// Reticles only; turret meshes must use <see cref="GetWorldYawDeg"/> / CurrentYawDeg.
        /// </summary>
        public static bool TryGetTrackingAimPoint(
            in MegaShipGunnerSlotElement slot,
            float y,
            out float3 aimPoint)
        {
            aimPoint = new float3(slot.AimWorldX, y, slot.AimWorldZ);
            return IsTrackingAim(in slot);
        }

        /// <summary>
        /// Squared <see cref="ShipInput.MovePlanarDir"/> length above which the hull
        /// has its own flight heading. Same cutoff as <see cref="ShipPhysicsDriveLogic"/>.
        /// </summary>
        const float FlightHeadingMinSq = 0.01f;

        /// <summary>
        /// A player is holding Shift on a titan and the GameManager checkbox
        /// (<see cref="TitanOrbitDebugFlags.MegaShipProjectileAutoAim"/>) is on: every
        /// gun picks its own target. With the checkbox off Shift only locks the hull
        /// heading and the guns stay on <see cref="IsCursorAim"/>. Players never write
        /// <see cref="ShipInput.MovePlanarDir"/>, which is what separates this from
        /// <see cref="IsBrainPointAim"/>. Callers check that the hull is a MEGA.
        /// </summary>
        public static bool IsShiftAutoAim(in ShipInput input) =>
            TitanOrbitDebugFlags.MegaShipProjectileAutoAim
            && input.Overdrive && math.lengthsq(input.MovePlanarDir) <= FlightHeadingMinSq;

        /// <summary>
        /// Projectile guns are on the player's cursor: neither auto-targeting nor
        /// following an AI titan's point. True with Shift held while the checkbox is off.
        /// </summary>
        public static bool IsCursorAim(in ShipInput input) =>
            !IsShiftAutoAim(in input) && !IsBrainPointAim(in input);

        /// <summary>
        /// An AI titan is aiming its turrets at the point its brain chose
        /// (<see cref="ShipInput.AimPlanarDir"/> × <see cref="ShipInput.AimDistance"/>),
        /// through a full circle, while the hull flies
        /// <see cref="ShipInput.MovePlanarDir"/>. Shares the Shift bit with players.
        /// </summary>
        public static bool IsBrainPointAim(in ShipInput input) =>
            input.Overdrive && math.lengthsq(input.MovePlanarDir) > FlightHeadingMinSq;

        /// <summary>
        /// Points a client copy of a mount along the heading the server last ghosted
        /// for it: world yaw while tracking a lock, hull-local yaw while parked.
        /// The client has no <see cref="MegaShipAutoFireSystem"/>, so its own
        /// <see cref="ShipWeaponMountElement.LocalRotation"/> never follows an auto-lock.
        /// </summary>
        public static void ApplyGhostedHeading(
            in LocalTransform hull,
            in MegaShipGunnerSlotElement slot,
            ref ShipWeaponMountElement mount)
        {
            if (!math.isfinite(slot.CurrentYawDeg))
                return;
            if (IsTrackingAim(in slot))
            {
                RotateMountTowardWorldDir(
                    in hull, ref mount, WorldDirFromYawDeg(slot.CurrentYawDeg), 0f);
                return;
            }

            mount.LocalRotation = quaternion.AxisAngle(
                math.up(), math.radians(slot.CurrentYawDeg));
        }

        /// <summary>
        /// Titan projectile guns aim at the cursor under <see cref="IsCursorAim"/>
        /// when the cursor sample is usable and that point sits in front of the nose,
        /// while thrusting and while gliding. Cannon lasers do not use this — they
        /// always auto-aim. A point behind the nose stays forward.
        /// Returns false while the guns pick their own targets.
        /// </summary>
        public static bool TryGetIdleMouseAimPoint(
            in LocalTransform hull,
            in ShipInput input,
            float mapW,
            float mapH,
            out float3 aimPoint)
        {
            aimPoint = default;
            if (!IsCursorAim(in input))
                return false;
            if (!TryGetOwnerMouseAimPoint(in hull, in input, out aimPoint))
                return false;
            return IsInFrontOfHull(in hull, aimPoint, mapW, mapH);
        }

        /// <summary>
        /// True when <paramref name="aimPoint"/> is in the forward half-plane of the hull.
        /// Dot of hull forward and the toroidal offset is at least 0, so a barrel can
        /// aim up to straight off the beam and no further. A missing map size uses a
        /// raw offset (callers skip toroidal math until the map exists).
        /// </summary>
        public static bool IsInFrontOfHull(
            in LocalTransform hull,
            float3 aimPoint,
            float mapW,
            float mapH)
        {
            float3 hullFwd = math.mul(hull.Rotation, new float3(0f, 0f, 1f));
            hullFwd.y = 0f;
            if (math.lengthsq(hullFwd) < MinDirectionSq)
                return false;
            hullFwd = math.normalize(hullFwd);

            float3 offset = ToroidalMapEcs.IsValidMapSize(mapW, mapH)
                ? ToroidalMapEcs.ShortestOffsetXZ(hull.Position, aimPoint, mapW, mapH)
                : aimPoint - hull.Position;
            offset.y = 0f;
            if (math.lengthsq(offset) < MinDirectionSq)
                return true;
            return math.dot(hullFwd, offset) >= 0f;
        }

        /// <summary>
        /// Owner aim point (cursor, or an AI ship's target) in the same unbounded space as the hull
        /// (<c>hull + AimPlanarDir × AimDistance</c>).
        /// </summary>
        public static bool TryGetOwnerMouseAimPoint(
            in LocalTransform hull,
            in ShipInput input,
            out float3 aimPoint)
        {
            aimPoint = hull.Position;
            float3 mouseDir = new float3(input.AimPlanarDir.x, 0f, input.AimPlanarDir.y);
            float dist = input.AimDistance;
            if (!math.isfinite(dist) || !math.isfinite(mouseDir.x) || !math.isfinite(mouseDir.z)
                || math.lengthsq(mouseDir) < 0.01f || dist <= 0.05f)
                return false;

            mouseDir = math.normalize(mouseDir);
            aimPoint = hull.Position + mouseDir * dist;
            aimPoint.y = hull.Position.y;
            return true;
        }

        /// <summary>
        /// World XZ from this muzzle to the owner's mouse point (streams converge).
        /// Falls back to a shared mouse direction only when <see cref="ShipInput.AimDistance"/>
        /// is missing (old command layout).
        /// </summary>
        public static bool TryGetMuzzleDirToMousePoint(
            in LocalTransform hull,
            in ShipWeaponMountElement mount,
            in ShipInput input,
            float mapW,
            float mapH,
            out float3 worldDir)
        {
            worldDir = default;
            if (TryGetOwnerMouseAimPoint(in hull, in input, out float3 aimPoint))
            {
                if (!ShipWeaponPose.TryResolve(hull, mount, out float3 muzzle, out _))
                    muzzle = hull.Position;
                float3 offset = ToroidalMapEcs.ShortestOffsetXZ(muzzle, aimPoint, mapW, mapH);
                offset.y = 0f;
                float len = math.length(offset);
                if (len < 0.05f)
                    return false;
                worldDir = offset / len;
                return true;
            }

            float3 mouseDir = new float3(input.AimPlanarDir.x, 0f, input.AimPlanarDir.y);
            if (math.lengthsq(mouseDir) < 0.01f)
                return false;
            worldDir = math.normalize(mouseDir);
            return true;
        }

        /// <summary>
        /// Writes ghosted yaw, world aim point, and acquire distance.
        /// While tracking, <c>CurrentYawDeg</c> is the world fire heading (same as
        /// <paramref name="desiredWorldDir"/>). Idle writes hull-local park yaw.
        /// </summary>
        /// <param name="gunners">1:1 MEGA aim-slot buffer (may be uncreated).</param>
        /// <param name="mountIndex">Index into both mounts and gunners.</param>
        /// <param name="mount">Mount after this tick's rotate.</param>
        /// <param name="aimPoint">Current lock point (ship / pad / moon) for turret LookAt.</param>
        /// <param name="targetDistance">Toroidal muzzle→aim range, or 0 when not tracking.</param>
        /// <param name="desiredWorldDir">World XZ fire heading written while tracking.</param>
        public static void WriteGhostedYaw(
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            int mountIndex,
            in ShipWeaponMountElement mount,
            float3 aimPoint = default,
            float targetDistance = 0f,
            float3 desiredWorldDir = default,
            int targetGhostId = 0)
        {
            if (!gunners.IsCreated || mountIndex < 0 || mountIndex >= gunners.Length)
                return;

            var slot = gunners[mountIndex];
            bool tracking = targetDistance > 0.05f || targetGhostId != 0;
            slot.CurrentYawDeg = tracking
                ? GetWorldYawDeg(desiredWorldDir)
                : GetLocalYawDeg(mount.LocalRotation);
            // Floor so a near-muzzle surface hit cannot publish 0 and hide the beam.
            slot.TargetDistance = tracking
                ? math.max(CannonLaserMath.MinTrackingDistance, targetDistance)
                : 0f;
            // Parked slots must publish 0. Writing hull XZ made IsTrackingAim stay
            // true (and client AimWorld interpolate toward the ship) after a lock died.
            slot.AimWorldX = tracking ? aimPoint.x : 0f;
            slot.AimWorldZ = tracking ? aimPoint.z : 0f;
            slot.TargetGhostId = tracking ? targetGhostId : 0;
            // Combat owns CannonLaserRampSeconds. Parking / one-tick hide
            // used to zero it here and restart the 50%→500% lock ramp
            // even when the next tick locked the same entity.
            if (mount.WeaponKind != 0)
                slot.WeaponKind = mount.WeaponKind;
            gunners[mountIndex] = slot;
        }

        /// <summary><c>GhostInstance.ghostId</c> when the entity is a live ghost; otherwise 0.</summary>
        public static int ReadGhostId(EntityManager em, Entity entity)
        {
            if (entity == Entity.Null || !em.Exists(entity)
                || !em.HasComponent<GhostInstance>(entity))
                return 0;
            return em.GetComponentData<GhostInstance>(entity).ghostId;
        }

        /// <summary>
        /// Drops tracking so clients park MEGA barrels on the hull when Fire is released.
        /// </summary>
        public static void ClearUnoccupiedTracking(
            DynamicBuffer<MegaShipGunnerSlotElement> gunners,
            DynamicBuffer<ShipWeaponMountElement> mounts)
        {
            if (!gunners.IsCreated)
                return;

            for (int i = 0; i < gunners.Length; i++)
            {
                var slot = gunners[i];
                slot.TargetDistance = 0f;
                slot.AimWorldX = 0f;
                slot.AimWorldZ = 0f;
                slot.TargetGhostId = 0;
                // Keep CannonLaserRampSeconds. Same lock entity must not
                // restart at 50% just because Fire was released for a moment.
                if (mounts.IsCreated && i < mounts.Length)
                    slot.CurrentYawDeg = GetLocalYawDeg(mounts[i].LocalRotation);
                gunners[i] = slot;
            }
        }
    }
}
