using System;
using TitanOrbit.Generation;
using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Client-only latch so owner prediction smoothing can tell a respawn from a ram.
    /// Not a ghost field. Prediction rollback restores serialized ghost fields only,
    /// so <see cref="WasDead"/> still means "dead on the last full tick" when the
    /// respawn snapshot is replayed.
    /// </summary>
    public struct ShipPredictionSmoothGate : IComponentData
    {
        /// <summary>1 when the last full prediction tick had <see cref="ShipState.IsDead"/> set.</summary>
        public byte WasDead;

        /// <summary>
        /// 1 on the respawn frame. Pose and velocity smoothing leave the resim result
        /// in place so the hull cuts to the spawn instead of walking there.
        /// </summary>
        public byte SnapRespawn;
    }

    /// <summary>
    /// Burst smoothing for owner-predicted ship <see cref="LocalTransform"/> reconciliation.
    /// Online clients roll the hull back onto the server snapshot after a bounce, then
    /// resimulate. With no smoother that resim result replaces the pose on screen in one
    /// tick — the ship and the camera snap backward. This keeps the pose the player
    /// already saw and walks toward the server result along the toroidal offset.
    /// A small gap takes a short step. A large gap takes a longer step on that same
    /// direction. A map wrap, a gap past <see cref="TeleportDistance"/>, and a respawn
    /// (<see cref="ShipPredictionSmoothGate.SnapRespawn"/>) take the corrected pose in one tick.
    /// Respawn is any distance. Dying on the orbit ring is closer than
    /// <see cref="TeleportDistance"/> and must still cut.
    /// Bullets and other predicted ghosts pass a null user pointer and are left alone.
    /// </summary>
    public static class ShipLocalTransformPredictionSmoothing
    {
        /// <summary>Gaps smaller than this are quantization. Take the corrected pose.</summary>
        const float QuietDistance = 0.04f;

        /// <summary>
        /// Largest XZ step toward a small reconciled pose in one snapshot, in world units.
        /// About one slow-cruise tick, so a small server gap does not pop.
        /// </summary>
        const float MaxPositionStep = 0.15f;

        /// <summary>Gaps at or under this stay on <see cref="MaxPositionStep"/>.</summary>
        const float CruiseDistance = 4f;

        /// <summary>
        /// Largest XZ step toward a large reconciled pose in one snapshot, in world units.
        /// Faster than cruise, still a move toward the server point.
        /// </summary>
        const float MaxFastPositionStep = 0.37f;

        /// <summary>Gap that reaches <see cref="MaxFastPositionStep"/>. Larger live gaps stay at that step.</summary>
        const float FastDistance = 24f;

        /// <summary>Gaps this large are a respawn or abandon, not a ram. Take them whole.</summary>
        const float TeleportDistance = 80f;

        /// <summary>Yaw errors smaller than this (radians) take the corrected facing.</summary>
        const float QuietAngle = 0.01f;

        /// <summary>Largest facing step toward the reconciled pose in one snapshot, in radians.</summary>
        const float MaxAngleStep = 0.12f;

        /// <summary>Pointer for <see cref="GhostPredictionSmoothing.RegisterSmoothingAction{T}"/>.</summary>
        public static readonly PortableFunctionPointer<GhostPredictionSmoothing.SmoothingActionDelegate> Action =
            new PortableFunctionPointer<GhostPredictionSmoothing.SmoothingActionDelegate>(SmoothingAction);

        /// <summary>
        /// NetCode reconciliation callback. <paramref name="currentData"/> is the pose after
        /// resim. <paramref name="previousData"/> is the pose that was on screen.
        /// <paramref name="userData"/> is <see cref="ShipPredictionSmoothGate"/> for hulls and null otherwise.
        /// </summary>
        [BurstCompile(DisableDirectCall = true)]
        [AOT.MonoPInvokeCallback(typeof(GhostPredictionSmoothing.SmoothingActionDelegate))]
        static unsafe void SmoothingAction(IntPtr currentData, IntPtr previousData, IntPtr userData)
        {
            if (userData == IntPtr.Zero)
                return;

            // Death hold to the spawn pose. Any distance, including a same-ring respawn.
            if (UnsafeUtility.AsRef<ShipPredictionSmoothGate>(userData.ToPointer()).SnapRespawn != 0)
                return;

            ref var current = ref UnsafeUtility.AsRef<LocalTransform>(currentData.ToPointer());
            ref var previous = ref UnsafeUtility.AsRef<LocalTransform>(previousData.ToPointer());

            // A wrap is the same hull on the other edge. Lerping it crosses the map.
            if (ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH) &&
                ToroidalMapEcs.IsWrapJump(previous.Position, current.Position, mapW, mapH))
                return;

            float3 offset = ToroidalMapEcs.TryGetMapSize(out mapW, out mapH)
                ? ToroidalMapEcs.ShortestOffsetXZ(previous.Position, current.Position, mapW, mapH)
                : current.Position - previous.Position;
            offset.y = 0f;
            float dist = math.length(offset);

            // Respawn and abandon still cut. A ram-sized miss steps along the offset.
            if (dist < TeleportDistance && dist > QuietDistance)
            {
                float step = PositionStep(dist);
                float accept = math.min(1f, step / dist);
                float3 blended = previous.Position + offset * accept;
                blended.y = math.lerp(previous.Position.y, current.Position.y, accept);
                current.Position = ToroidalMapEcs.TryGetMapSize(out mapW, out mapH)
                    ? ToroidalMapEcs.Wrap(blended, mapW, mapH)
                    : blended;
            }

            float angle = math.angle(previous.Rotation, current.Rotation);
            if (angle > QuietAngle && angle < math.PI)
            {
                float rotAccept = math.min(1f, MaxAngleStep / angle);
                current.Rotation = math.slerp(previous.Rotation, current.Rotation, rotAccept);
            }
        }

        /// <summary>
        /// Step length along the server offset. Small gaps stay short.
        /// Larger gaps take a longer step and do not jump the rest of the way.
        /// </summary>
        static float PositionStep(float dist)
        {
            if (dist <= CruiseDistance)
                return MaxPositionStep;
            float span = math.max(1e-4f, FastDistance - CruiseDistance);
            float t = math.saturate((dist - CruiseDistance) / span);
            return math.lerp(MaxPositionStep, MaxFastPositionStep, t);
        }
    }

    /// <summary>
    /// Same reconcile gate for <see cref="ShipKinematics.Velocity"/>. Position smoothing
    /// alone still lets the next motor tick integrate the server velocity and drag the
    /// hull back through the bounce. A small speed miss takes a short step. A large
    /// miss takes a longer step toward the server velocity. Formation fields stay on
    /// the resim result.
    /// </summary>
    public static class ShipKinematicsPredictionSmoothing
    {
        /// <summary>Speed errors smaller than this (m/s) take the corrected velocity.</summary>
        const float QuietSpeed = 0.35f;

        /// <summary>Largest step for a small speed error in one snapshot, in m/s.</summary>
        const float MaxSpeedStep = 2.5f;

        /// <summary>Speed errors at or under this stay on <see cref="MaxSpeedStep"/>.</summary>
        const float CruiseSpeed = 8f;

        /// <summary>Largest step for a large speed error in one snapshot, in m/s.</summary>
        const float MaxFastSpeedStep = 8f;

        /// <summary>Speed error that reaches <see cref="MaxFastSpeedStep"/>.</summary>
        const float FastSpeed = 24f;

        /// <summary>A respawn zeros a fast hull. Take that whole change.</summary>
        const float TeleportSpeed = 45f;

        /// <summary>Pointer for <see cref="GhostPredictionSmoothing.RegisterSmoothingAction{T}"/>.</summary>
        public static readonly PortableFunctionPointer<GhostPredictionSmoothing.SmoothingActionDelegate> Action =
            new PortableFunctionPointer<GhostPredictionSmoothing.SmoothingActionDelegate>(SmoothingAction);

        /// <summary>
        /// Blends planar velocity toward the resim result. Null user data is not a ship.
        /// </summary>
        [BurstCompile(DisableDirectCall = true)]
        [AOT.MonoPInvokeCallback(typeof(GhostPredictionSmoothing.SmoothingActionDelegate))]
        static unsafe void SmoothingAction(IntPtr currentData, IntPtr previousData, IntPtr userData)
        {
            if (userData == IntPtr.Zero)
                return;

            // Same respawn frame as the pose smoother. Keep the stopped resim velocity.
            if (UnsafeUtility.AsRef<ShipPredictionSmoothGate>(userData.ToPointer()).SnapRespawn != 0)
                return;

            ref var current = ref UnsafeUtility.AsRef<ShipKinematics>(currentData.ToPointer());
            ref var previous = ref UnsafeUtility.AsRef<ShipKinematics>(previousData.ToPointer());

            // A ship hit this client had not shown yet. Easing a bounce in is what makes it feel soft.
            if (ShipDeterministicTickSystem.IsNewerHit(current.ShipHits, previous.ShipHits))
                return;

            float3 delta = current.Velocity - previous.Velocity;
            delta.y = 0f;
            float speed = math.length(delta);
            // A stop from speed (respawn) still takes the corrected velocity.
            // A ram-sized change steps toward it.
            bool serverStopped = math.length(current.Velocity) < 0.5f
                                 && math.length(previous.Velocity) > CruiseSpeed;
            if (speed <= QuietSpeed || speed >= TeleportSpeed || serverStopped)
                return;

            float step = SpeedStep(speed);
            float accept = math.min(1f, step / speed);
            float3 velocity = previous.Velocity + delta * accept;
            velocity.y = 0f;
            current.Velocity = velocity;
        }

        /// <summary>Speed-error step. Large misses catch the server velocity sooner.</summary>
        static float SpeedStep(float speed)
        {
            if (speed <= CruiseSpeed)
                return MaxSpeedStep;
            float span = math.max(1e-4f, FastSpeed - CruiseSpeed);
            float t = math.saturate((speed - CruiseSpeed) / span);
            return math.lerp(MaxSpeedStep, MaxFastSpeedStep, t);
        }
    }

    /// <summary>
    /// Sets <see cref="ShipPredictionSmoothGate.SnapRespawn"/> on the tick a dead hull
    /// is alive again. Runs before <see cref="GhostPredictionSmoothingSystem"/>, which
    /// replays the backed-up tick earlier in the same prediction loop than the final tick.
    /// <see cref="WasDead"/> is updated only by <see cref="ShipRespawnSmoothGateCommitSystem"/>
    /// so the replay still sees the death latch.
    /// World: ClientSimulation. Group: PredictedSimulationSystemGroup.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(PredictedSimulationSystemGroup))]
    [UpdateBefore(typeof(GhostPredictionSmoothingSystem))]
    public partial struct ShipRespawnSmoothGateSystem : ISystem
    {
        /// <summary>Host worlds do not reconcile a snapshot. This latch would never be read.</summary>
        public void OnUpdate(ref SystemState state)
        {
            if (state.WorldUnmanaged.IsHost())
            {
                state.Enabled = false;
                return;
            }

            foreach (var (ship, gate) in SystemAPI
                         .Query<RefRO<ShipState>, RefRW<ShipPredictionSmoothGate>>()
                         .WithAll<ShipTag>())
            {
                if (gate.ValueRO.WasDead != 0 && !ship.ValueRO.IsDead)
                    gate.ValueRW.SnapRespawn = 1;
            }
        }
    }

    /// <summary>
    /// After smoothing has read <see cref="ShipPredictionSmoothGate.SnapRespawn"/>,
    /// stores this tick's death bit and clears the snap. Clearing before the
    /// smoother ran would ease the respawn again.
    /// World: ClientSimulation. Group: PredictedSimulationSystemGroup (last).
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(PredictedSimulationSystemGroup), OrderLast = true)]
    [UpdateAfter(typeof(GhostPredictionSmoothingSystem))]
    [UpdateBefore(typeof(GhostPredictionHistorySystem))]
    public partial struct ShipRespawnSmoothGateCommitSystem : ISystem
    {
        /// <summary>Host worlds do not reconcile a snapshot.</summary>
        public void OnUpdate(ref SystemState state)
        {
            if (state.WorldUnmanaged.IsHost())
            {
                state.Enabled = false;
                return;
            }

            if (!SystemAPI.TryGetSingleton(out NetworkTime networkTime) || !networkTime.IsFinalFullPredictionTick)
                return;

            foreach (var (ship, gate) in SystemAPI
                         .Query<RefRO<ShipState>, RefRW<ShipPredictionSmoothGate>>()
                         .WithAll<ShipTag>())
            {
                gate.ValueRW.WasDead = (byte)(ship.ValueRO.IsDead ? 1 : 0);
                gate.ValueRW.SnapRespawn = 0;
            }
        }
    }
}
