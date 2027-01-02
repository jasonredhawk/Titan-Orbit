using TitanOrbit.Data;
using TitanOrbit.Simulation;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;
using RuntimeTriangle = TitanOrbit.Simulation.PlanetConnectionGraphLogic.RuntimeTriangle;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Burst parallel job — applies shared <see cref="ShipPhysicsDriveLogic"/> for each predicted
    /// ship before the Unity Physics solver. [NETCODE] <see cref="Simulate"/> limits client work to
    /// owner-predicted ghosts; server runs all simulated ships.
    /// Planet snapshots + map size + territory triangles are collected once on the main thread so
    /// every ship shares the same toroidal orbit / shield / territory inputs this tick.
    /// Mass-tax weights are copied from <see cref="ShipCargoMobilitySettings"/> on the main thread
    /// (Burst cannot read ScriptableObjects). Space-brake deceleration is copied the same way.
    /// </summary>
    [BurstCompile]
    [WithAll(typeof(ShipTag), typeof(Simulate))]
    public partial struct ShipPhysicsDriveJob : IJobEntity
    {
        /// <summary>Fixed delta time for this prediction step.</summary>
        public float Dt;

        /// <summary>Elapsed simulation seconds — moon orbit phase and dock attach / takeoff.</summary>
        public double Elapsed;

        /// <summary>Toroidal map width from <see cref="MapStateSingleton"/>.</summary>
        public float MapW;

        /// <summary>Toroidal map height from <see cref="MapStateSingleton"/>.</summary>
        public float MapH;

        /// <summary>Read-only planet snapshots collected before ScheduleParallel.</summary>
        [ReadOnly] public NativeArray<PlanetMotorSnapshot> Planets;

        /// <summary>Baked planet-center territory triangles (may be empty).</summary>
        [ReadOnly] public NativeArray<RuntimeTriangle> TerritoryTriangles;

        /// <summary>Home planet level per TeamId byte index (length ≥ 6).</summary>
        [ReadOnly] public NativeArray<int> HomeLevelByTeam;

        // --- Mass tax (from ShipCargoMobilitySettings, main-thread copy) ---
        public float MassPerGem;
        public float MassPerPerson;
        public float MassPerComponentSize;
        public float SpeedWeightPerMass;
        public float AccelSlowdownPerMass;
        public float TurnWeightPerMass;
        public float MinSpeed;
        public float MinAccel;
        public float MinTurn;

        /// <summary>
        /// Authored space-brake deceleration from <see cref="ShipMassLogic.ResolveBrakeDeceleration()"/>,
        /// copied on the main thread — Burst cannot read ScriptableObjects.
        /// </summary>
        public float BrakeDeceleration;

        /// <summary>How much each ship's mass weakens those brakes.</summary>
        public float BrakeSlowdownPerMass;

        /// <summary>Fraction of a hit's push left after this step. Same main-thread copy.</summary>
        public float HitPushKeep;

        [ReadOnly] public ComponentLookup<PhysicsCollider> PhysicsColliders;

        /// <summary>
        /// 1 on clients so unowned AI hulls, and the owner's hull while
        /// <see cref="ShipInput.TheatricalAutopilot"/> is set, stay on the flight sample.
        /// The server leaves this 0 and drives every hull, including that autopilot.
        /// </summary>
        public byte SkipBots;

        /// <summary>
        /// 1 when Game Manager regular-ship guns are Point. Barrels may then
        /// converge on the aim point while thrusting and while gliding, as long
        /// as that point is in front of the nose. 0 keeps barrels on the nose.
        /// Copied on the main thread — this Burst job cannot read GameManager.
        /// </summary>
        public byte PointGuns;

        /// <summary>
        /// Per-ship motor tick. Writes velocity and yaw. Position is integrated by
        /// <see cref="ShipDeterministicTickSystem"/> except while moon-docked or taking off,
        /// where this motor already pinned the hull.
        /// </summary>
        void Execute(
            RefRO<ShipInput> input,
            RefRO<ShipMotorConfig> motor,
            RefRW<ShipMoonDockState> moonDock,
            RefRO<ShipTurretControlState> turretControl,
            RefRW<ShipState> shipState,
            RefRW<PhysicsVelocity> physicsVelocity,
            RefRW<ShipKinematics> kinematics,
            RefRW<PhysicsDamping> physicsDamping,
            RefRW<LocalTransform> transform,
            RefRW<ShipOrbitState> orbitState,
            RefRW<ShipTerritoryBoostLatch> territoryLatch,
            RefRO<ShipElectricShockState> electricShock,
            RefRO<MegaShipState> megaState,
            RefRO<GhostOwner> ghostOwner,
            Entity entity)
        {
            if (SkipBots != 0 &&
                (BotShipIds.IsBot(ghostOwner.ValueRO.NetworkId) || input.ValueRO.TheatricalAutopilot))
            {
                // Leave the ghost velocity alone. Zero only the solver body so Unity Physics
                // cannot walk an interpolated bot, or a theatrical owner, off the snapshot.
                // The remote motor is the pose the camera follows.
                physicsVelocity.ValueRW = PhysicsVelocity.Zero;
                return;
            }

            // Flight speed lives on the ghosted kinematics. The solver body is zeroed
            // after the tick so ExportPhysicsWorld cannot wipe the accumulated speed.
            var seeded = physicsVelocity.ValueRO;
            seeded.Linear = kinematics.ValueRO.Velocity;
            seeded.Linear.y = 0f;
            seeded.Angular = float3.zero;
            physicsVelocity.ValueRW = seeded;

            // --- Stowed in planetary defense turret: freeze hull (server + predicted client) ---
            // [TITAN-ORBIT] Aim/Fire still flow through ShipInput for the pad; thrust = exit on server.
            if (turretControl.ValueRO.IsControlling)
            {
                CommitFlight(ref physicsVelocity, ref kinematics, float3.zero, float3.zero, 0f);
                physicsDamping.ValueRW = default;
                shipState.ValueRW.OverdriveBurstActive = false;
                ShipPhysicsDriveLogic.ClearManualAim(ref shipState.ValueRW);
                return;
            }

            // --- Electric shock: lock thrust and turn, and drop the ship's own speed ---
            // The push of the shots that shocked it still slides the dead hull.
            float3 hitPush = kinematics.ValueRO.HitPush;
            if (electricShock.ValueRO.IsActive(Elapsed))
            {
                hitPush = ShipPhysicsDriveLogic.FadeHitPush(hitPush, HitPushKeep);
                CommitFlight(ref physicsVelocity, ref kinematics, hitPush, hitPush, 0f);
                physicsDamping.ValueRW = default;
                shipState.ValueRW.OverdriveBurstActive = false;
                ShipPhysicsDriveLogic.ClearManualAim(ref shipState.ValueRW);
                return;
            }

            ShipPhysicsDriveLogic.Step(
                input.ValueRO,
                motor.ValueRO,
                ref moonDock.ValueRW,
                ref shipState.ValueRW,
                ref physicsVelocity.ValueRW,
                ref hitPush,
                ref physicsDamping.ValueRW,
                ref transform.ValueRW,
                ref orbitState.ValueRW,
                ref territoryLatch.ValueRW,
                out float turnStep,
                in Planets,
                Dt,
                MapW,
                MapH,
                Elapsed,
                in TerritoryTriangles,
                in HomeLevelByTeam,
                MassPerGem,
                MassPerPerson,
                MassPerComponentSize,
                SpeedWeightPerMass,
                AccelSlowdownPerMass,
                TurnWeightPerMass,
                MinSpeed,
                MinAccel,
                MinTurn,
                BrakeDeceleration,
                BrakeSlowdownPerMass,
                HitPushKeep,
                skipMassTax: motor.ValueRO.SkipMassTax != 0,
                isMegaShip: megaState.ValueRO.IsMega,
                shipPhysicsRadius: PhysicsColliders.HasComponent(entity)
                    ? ShipPhysicsDriveLogic.MeasurePhysicsHullRadiusXZ(
                        PhysicsColliders[entity], transform.ValueRO)
                    : -1f,
                pointGuns: PointGuns != 0,
                shipHullHalfExtents: PhysicsColliders.HasComponent(entity)
                    ? ShipPhysicsDriveLogic.MeasurePhysicsHullHalfExtentsXZ(
                        PhysicsColliders[entity], transform.ValueRO)
                    : float2.zero);

            CommitFlight(ref physicsVelocity, ref kinematics, physicsVelocity.ValueRO.Linear, hitPush, turnStep);
        }

        /// <summary>
        /// Stores the motor result on <see cref="ShipKinematics"/>. That is the value the next
        /// tick integrates. <see cref="PhysicsVelocity"/> is kept in step until the tick zeros it.
        /// </summary>
        static void CommitFlight(
            ref RefRW<PhysicsVelocity> physicsVelocity,
            ref RefRW<ShipKinematics> kinematics,
            float3 linear,
            float3 hitPush,
            float turnStep)
        {
            linear.y = 0f;
            var kin = kinematics.ValueRO;
            kin.Velocity = linear;
            kin.HitPush = hitPush;
            kin.TurnStep = turnStep;
            kinematics.ValueRW = kin;
            var pv = physicsVelocity.ValueRO;
            pv.Linear = linear;
            pv.Angular = float3.zero;
            physicsVelocity.ValueRW = pv;
        }
    }
}
