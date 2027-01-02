using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Latest authoritative flight anchor for a remote hull. The server writes it after the
    /// motor and the deterministic tick. Clients integrate
    /// <see cref="ShipPhysicsDriveLogic"/> forward from this pose. Every field is
    /// <see cref="SmoothingAction.Clamp"/> so interpolation cannot blend the anchor.
    /// Position and velocity repeat <see cref="LocalTransform"/> and
    /// <see cref="ShipKinematics"/> on purpose: those transforms are still interpolated
    /// on a remote ghost.
    /// </summary>
    public struct ShipRemoteFlightSample : IComponentData
    {
        /// <summary>False until the server has stored one tick.</summary>
        [GhostField(Smoothing = SmoothingAction.Clamp)]
        public bool HasSample;

        /// <summary>Server tick index this pose was simulated on.</summary>
        [GhostField(Smoothing = SmoothingAction.Clamp)]
        public uint Tick;

        /// <summary>Canonical X at <see cref="Tick"/>.</summary>
        [GhostField(Quantization = 1000, Smoothing = SmoothingAction.Clamp)]
        public float PositionX;

        /// <summary>Canonical Z at <see cref="Tick"/>.</summary>
        [GhostField(Quantization = 1000, Smoothing = SmoothingAction.Clamp)]
        public float PositionZ;

        /// <summary>Planar yaw in radians. 0 faces +Z.</summary>
        [GhostField(Quantization = 1000, Smoothing = SmoothingAction.Clamp)]
        public float Yaw;

        /// <summary>Planar velocity X at <see cref="Tick"/>.</summary>
        [GhostField(Quantization = 1000, Smoothing = SmoothingAction.Clamp)]
        public float VelocityX;

        /// <summary>Planar velocity Z at <see cref="Tick"/>.</summary>
        [GhostField(Quantization = 1000, Smoothing = SmoothingAction.Clamp)]
        public float VelocityZ;

        /// <summary><see cref="ShipKinematics.HitPush"/> X at <see cref="Tick"/>. Already in the velocity.</summary>
        [GhostField(Quantization = 1000, Smoothing = SmoothingAction.Clamp)]
        public float HitPushX;

        /// <summary><see cref="ShipKinematics.HitPush"/> Z at <see cref="Tick"/>.</summary>
        [GhostField(Quantization = 1000, Smoothing = SmoothingAction.Clamp)]
        public float HitPushZ;

        /// <summary>Aim direction X copied from <see cref="ShipInput.AimPlanarDir"/>.</summary>
        [GhostField(Quantization = 1000, Smoothing = SmoothingAction.Clamp)]
        public float AimX;

        /// <summary>Aim direction Y copied from <see cref="ShipInput.AimPlanarDir"/>.</summary>
        [GhostField(Quantization = 1000, Smoothing = SmoothingAction.Clamp)]
        public float AimY;

        /// <summary>
        /// Distance along <see cref="AimX"/> / <see cref="AimY"/> to the aim point,
        /// copied from <see cref="ShipInput.AimDistance"/>. Point-mode barrels need
        /// this to meet on the target. Zero means the sample has a heading only.
        /// </summary>
        [GhostField(Quantization = 100, Smoothing = SmoothingAction.Clamp)]
        public float AimDistance;

        /// <summary>
        /// Flight heading X copied from <see cref="ShipInput.MovePlanarDir"/>. An AI hull in a
        /// fight flies this way while its guns stay on the aim. Without it the client turned
        /// the hull toward the guns and flew it off the server path. Zero for a human pilot.
        /// </summary>
        [GhostField(Quantization = 1000, Smoothing = SmoothingAction.Clamp)]
        public float MoveX;

        /// <summary>Flight heading Y copied from <see cref="ShipInput.MovePlanarDir"/>.</summary>
        [GhostField(Quantization = 1000, Smoothing = SmoothingAction.Clamp)]
        public float MoveY;

        /// <summary>Forward thrust held on this tick.</summary>
        [GhostField(Smoothing = SmoothingAction.Clamp)]
        public bool Thrust;

        /// <summary>Shift held on this tick (overdrive intent, or MEGA heading lock).</summary>
        [GhostField(Smoothing = SmoothingAction.Clamp)]
        public bool Overdrive;

        /// <summary>Space brakes disabled (frictionless coast).</summary>
        [GhostField(Smoothing = SmoothingAction.Clamp)]
        public bool DisableSpaceBrakes;

        /// <summary><see cref="ShipKinematics.ShipHits"/> at <see cref="Tick"/>.</summary>
        [GhostField(Smoothing = SmoothingAction.Clamp)]
        public byte ShipHits;

        /// <summary>Planar position. Y is always 0.</summary>
        public float3 Position => new float3(PositionX, 0f, PositionZ);

        /// <summary>Planar velocity. Y is always 0.</summary>
        public float3 Velocity => new float3(VelocityX, 0f, VelocityZ);

        /// <summary>Part of <see cref="Velocity"/> that came from bullet hits.</summary>
        public float3 HitPush => new float3(HitPushX, 0f, HitPushZ);

        /// <summary>Yaw as a rotation around world up.</summary>
        public quaternion Rotation => quaternion.RotateY(Yaw);

        /// <summary>
        /// Flight inputs only. Fire, rockets, and mines stay on the owner command stream.
        /// <see cref="ShipInput.AimDistance"/> is included so point-mode guns converge
        /// on the same point the server brain aimed at.
        /// </summary>
        public ShipInput ToFlightInput()
        {
            return new ShipInput
            {
                AimPlanarDir = new float2(AimX, AimY),
                MovePlanarDir = new float2(MoveX, MoveY),
                AimDistance = AimDistance,
                Thrust = Thrust,
                Overdrive = Overdrive,
                DisableSpaceBrakes = DisableSpaceBrakes,
            };
        }

        /// <summary>Stores one finished server tick. Call after kinematics are committed.</summary>
        public void Capture(uint tick, in LocalTransform transform, in ShipKinematics kinematics, in ShipInput input)
        {
            HasSample = true;
            Tick = tick;
            PositionX = transform.Position.x;
            PositionZ = transform.Position.z;
            Yaw = YawFromRotation(transform.Rotation);
            VelocityX = kinematics.Velocity.x;
            VelocityZ = kinematics.Velocity.z;
            HitPushX = kinematics.HitPush.x;
            HitPushZ = kinematics.HitPush.z;
            AimX = input.AimPlanarDir.x;
            AimY = input.AimPlanarDir.y;
            AimDistance = input.AimDistance;
            MoveX = input.MovePlanarDir.x;
            MoveY = input.MovePlanarDir.y;
            Thrust = input.Thrust;
            Overdrive = input.Overdrive;
            DisableSpaceBrakes = input.DisableSpaceBrakes;
            ShipHits = kinematics.ShipHits;
        }

        /// <summary>Yaw of a hull whose forward is local +Z, matching the motor's aim turn.</summary>
        public static float YawFromRotation(quaternion rotation)
        {
            float3 forward = math.mul(rotation, new float3(0f, 0f, 1f));
            return math.atan2(forward.x, forward.z);
        }
    }
}
