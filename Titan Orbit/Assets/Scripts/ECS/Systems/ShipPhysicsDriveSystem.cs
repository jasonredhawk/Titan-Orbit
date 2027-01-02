using TitanOrbit;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-authoritative ship motor. Schedules shared <see cref="ShipPhysicsDriveJob"/> before
    /// the deterministic tick so thrust and turn write <see cref="Unity.Physics.PhysicsVelocity"/>.
    /// <see cref="ShipDeterministicTickSystem"/> integrates that velocity and resolves ship-vs-ship.
    /// Unity Physics does not integrate the hull a second time.
    /// Collects planet snapshots + territory triangles + map size once per tick for toroidal orbit
    /// and friendly territory speed.
    /// Paired with <see cref="ShipClientPredictedPhysicsDriveSystem"/> (same job, client owner).
    /// Pipeline: Input → MassSync → Drive → Physics → Planar → KinematicsSync.
    /// </summary>
    // OrderFirst + after MassSync: thrust before PhysicsSystemGroup without UpdateBefore(Physics…).
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(ShipPhysicsMassSyncSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    public partial struct ShipPhysicsDriveSystem : ISystem
    {
        /// <summary>Require at least one ship motor config before scheduling the drive job.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipMotorConfig>();
        }

        /// <summary>
        /// Collects shared orbit/territory context, then schedules the Burst drive job for all simulated ships.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            // --- Map size for toroidal orbit / shield / territory math ---
            // [TITAN-ORBIT] Prefer ToroidalMapEcs (clients get size from MapSessionMetaRpc —
            // MapStateSingleton often never ghosts). Missing size → skip this tick (never invent 1000).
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
            if (ToroidalMapEcs.IsValidMapSize(preferredW, preferredH))
                ToroidalMapEcs.SetMapSize(mapW, mapH);

            // [ECS/DOTS] TempJob planet snapshot — disposed after the parallel job completes.
            var planets = PlanetMotorSnapshotCollection.Collect(ref state, Allocator.TempJob);

            // --- Moon orbit clock for dock attach / takeoff + territory moon vertices ---
            // [TITAN-ORBIT] Same ServerTick seconds as PlanetGemMoonColliderSyncSystem (not World.ElapsedTime).
            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double moonElapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                : SystemAPI.Time.ElapsedTime;

            // --- Friendly territory triangles (Persistent native — do not Dispose) ---
            // [TITAN-ORBIT] Server side of dual cache — client must not overwrite these lists.
            var territory = PlanetConnectionGraphCache.GetRuntimeTrianglesNative(
                PlanetConnectionGraphSide.Server,
                planets.AsArray(),
                moonElapsed);
            var homeLevels = new NativeArray<int>(6, Allocator.TempJob);
            PlanetConnectionGraphCache.CopyHomeLevels(PlanetConnectionGraphSide.Server, ref homeLevels);

            // --- Mass tax weights (Burst job cannot read ScriptableObject) ---
            ShipCargoMobilitySettings mobility = ShipCargoMobilitySettingsCache.ResolveOrDefault();
            // Live space-brake asset — same main-thread copy as cargo weights.
            float brakeDeceleration = ShipMassLogic.ResolveBrakeDeceleration();

            // [NETCODE] Fixed-step dt from PredictedFixedStepSimulationSystemGroup — not frame delta.
            var job = new ShipPhysicsDriveJob
            {
                Dt = SystemAPI.Time.DeltaTime,
                Elapsed = moonElapsed,
                MapW = mapW,
                MapH = mapH,
                Planets = planets.AsArray(),
                TerritoryTriangles = territory,
                HomeLevelByTeam = homeLevels,
                MassPerGem = mobility.massPerGem,
                MassPerPerson = mobility.massPerPerson,
                MassPerComponentSize = mobility.massPerComponentSize,
                SpeedWeightPerMass = mobility.speedWeightPerMass,
                AccelSlowdownPerMass = mobility.accelSlowdownPerMass,
                TurnWeightPerMass = mobility.turnWeightPerMass,
                MinSpeed = mobility.minSpeed,
                MinAccel = mobility.minAccel,
                MinTurn = mobility.minTurn,
                BrakeDeceleration = brakeDeceleration,
                BrakeSlowdownPerMass = mobility.brakeSlowdownPerMass,
                HitPushKeep = ShipBulletRecoilLogic.ResolveHitPushKeep(SystemAPI.Time.DeltaTime),
                PhysicsColliders = SystemAPI.GetComponentLookup<PhysicsCollider>(true),
                PointGuns = TitanOrbitDebugFlags.RegularShipGunsPoint ? (byte)1 : (byte)0,
            };
            state.Dependency = job.ScheduleParallel(state.Dependency);
            state.Dependency = planets.Dispose(state.Dependency);
            // territory is Persistent cache — never Dispose here.
            state.Dependency = homeLevels.Dispose(state.Dependency);
        }
    }
}
