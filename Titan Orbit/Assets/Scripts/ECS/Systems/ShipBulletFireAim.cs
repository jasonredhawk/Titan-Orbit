using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Mathematics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Shared muzzle pose for a live shot. Server <see cref="BulletSimulationSystem"/>
    /// and client recoil prediction both call this so the bullet ray and the
    /// opposite kick stay on the same barrel heading.
    /// Point-mode regular guns and MEGA mouse-aim yaw a spawn copy only — the
    /// mount buffer keeps its rest pose.
    /// </summary>
    public static class ShipBulletFireAim
    {
        /// <summary>
        /// Regular-hull fire origin and direction, including Point-mode cursor yaw.
        /// </summary>
        /// <param name="hull">Ship transform at fire time.</param>
        /// <param name="input">Owner aim / fire sample.</param>
        /// <param name="mount">Rest-pose barrel from the weapon buffer.</param>
        /// <param name="pointGuns">True when Game Manager regular-ship guns are Point.</param>
        /// <param name="mapW">Toroidal map width from MapStateSingleton / ToroidalMapEcs.</param>
        /// <param name="mapH">Toroidal map height.</param>
        /// <param name="fireMount">Spawn copy after optional cursor yaw.</param>
        /// <param name="fireOrigin">World muzzle.</param>
        /// <param name="fireForward">Normalized XZ bullet direction.</param>
        public static void ResolveRegular(
            in LocalTransform hull,
            in ShipInput input,
            in ShipWeaponMountElement mount,
            bool pointGuns,
            float mapW,
            float mapH,
            out ShipWeaponMountElement fireMount,
            out float3 fireOrigin,
            out float3 fireForward)
        {
            fireMount = mount;
            bool aimedAtCursor = false;
            float3 mousePoint = default;

            // --- Point mode: yaw a spawn copy at the cursor when it sits in front ---
            if (pointGuns
                && MegaShipWeaponAim.TryGetOwnerMouseAimPoint(
                    in hull, in input, out mousePoint)
                && MegaShipWeaponAim.IsInFrontOfHull(
                    in hull, mousePoint, mapW, mapH)
                && MegaShipWeaponAim.TryGetMuzzleDirToMousePoint(
                    in hull, in fireMount, in input, mapW, mapH,
                    out float3 toCursor))
            {
                MegaShipWeaponAim.RotateMountTowardWorldDir(
                    in hull, ref fireMount, toCursor, 0f);
                fireMount.DirectionAngleDeg = 0f;
                aimedAtCursor = true;
            }

            ResolveFirePose(in hull, in fireMount, out fireOrigin, out fireForward);

            // A cursor yaw that would leave behind the nose falls back to the rest pose.
            if (aimedAtCursor && !ShotLeavesForward(in hull, fireForward))
            {
                fireMount = mount;
                ResolveFirePose(in hull, in fireMount, out fireOrigin, out fireForward);
            }
        }

        /// <summary>
        /// MEGA fire origin and direction. Point aim (Shift, or an AI titan) may shoot
        /// behind the nose; idle point-aim that would leave backward stays on the mount.
        /// With neither (Shift auto-targeting), the shot leaves along the mount as passed in.
        /// </summary>
        public static void ResolveMega(
            in LocalTransform hull,
            in ShipInput input,
            in ShipWeaponMountElement mount,
            bool mouseAimShots,
            bool idleMouseAim,
            float mapW,
            float mapH,
            out ShipWeaponMountElement fireMount,
            out float3 fireOrigin,
            out float3 fireForward)
        {
            fireMount = mount;
            var noseMount = fireMount;
            bool aimedAtCursor = false;

            // --- Mouse aim on a spawn copy (do not persist yaw onto the buffer) ---
            if (mouseAimShots
                && MegaShipWeaponAim.TryGetMuzzleDirToMousePoint(
                    in hull, in fireMount, in input, mapW, mapH, out float3 toCursor))
            {
                MegaShipWeaponAim.RotateMountTowardWorldDir(
                    in hull, ref fireMount, toCursor, 0f);
                aimedAtCursor = true;
            }

            ResolveFirePose(in hull, in fireMount, out fireOrigin, out fireForward);

            // Idle point-aim matches regular ships: a backward barrel stays on the mount.
            if (aimedAtCursor && idleMouseAim && !ShotLeavesForward(in hull, fireForward))
            {
                fireMount = noseMount;
                ResolveFirePose(in hull, in fireMount, out fireOrigin, out fireForward);
            }
        }

        /// <summary>
        /// Muzzle origin + barrel forward. Falls back to hull-rotated local +Z when
        /// <see cref="ShipWeaponPose.TryResolve"/> degenerates.
        /// </summary>
        public static void ResolveFirePose(
            in LocalTransform transform,
            in ShipWeaponMountElement mount,
            out float3 fireOrigin,
            out float3 fireForward)
        {
            if (ShipWeaponPose.TryResolve(transform, mount, out fireOrigin, out fireForward))
                return;

            float3 localFwd = math.mul(mount.LocalRotation, new float3(0f, 0f, 1f));
            localFwd.y = 0f;
            if (math.lengthsq(localFwd) < 0.0001f)
                localFwd = new float3(0f, 0f, 1f);
            else
                localFwd = math.normalize(localFwd);
            fireForward = math.rotate(transform.Rotation, localFwd);
            fireForward.y = 0f;
            if (math.lengthsq(fireForward) < 0.0001f)
                fireForward = new float3(0f, 0f, 1f);
            else
                fireForward = math.normalize(fireForward);
            float ecsScale = math.max(0.25f, transform.Scale);
            float3 presentationLocal = mount.LocalPosition
                * (BodyCollisionMath.ShipPresentationScale * ecsScale);
            fireOrigin = transform.Position + math.rotate(transform.Rotation, presentationLocal);
        }

        /// <summary>
        /// True when a shot direction is not behind the hull nose.
        /// Straight off the beam still counts as forward.
        /// </summary>
        public static bool ShotLeavesForward(in LocalTransform hull, float3 fireForward)
        {
            float3 hullFwd = math.mul(hull.Rotation, new float3(0f, 0f, 1f));
            hullFwd.y = 0f;
            fireForward.y = 0f;
            if (math.lengthsq(hullFwd) < 0.0001f || math.lengthsq(fireForward) < 0.0001f)
                return true;
            return math.dot(math.normalize(hullFwd), math.normalize(fireForward)) >= 0f;
        }
    }
}
