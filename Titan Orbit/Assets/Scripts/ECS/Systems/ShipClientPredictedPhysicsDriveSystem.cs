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

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Client owner prediction — runs the same <see cref="ShipPhysicsDriveJob"/> as the server
    /// before physics so local input feels instant (Starblast pillar 1). Does not wait for RTT.
    /// [NETCODE] Only entities with <see cref="Simulate"/> participate; remotes interpolate.
    /// Input is already on the ghost from <see cref="ShipInputApplySystem"/> in GhostInputSystemGroup.
    /// Under session-long <see cref="ClientJoinSettleCache.TransformQuarantine"/> planet snapshots
    /// come from <see cref="PlanetMotorSnapshotCollection.CollectFromClientRegistry"/> (Instantiates
    /// registry — no ToEntityArray Crash!!!). Territory triangles come from
    /// <see cref="PlanetConnectionGraphCache"/> rebuilt by <see cref="PlanetConnectionGraphClientSystem"/>.
    /// Server <see cref="ShipPhysicsDriveSystem"/> keeps full archetype Collect.
    /// </summary>
    // OrderFirst + after MassSync: runs before default-slot PhysicsSystemGroup without UpdateBefore
    // (ClientWorld often lacks PhysicsSystemGroup as a PredictedFixedStep sibling → sorter spam).
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(ShipPhysicsMassSyncSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    public partial struct ShipClientPredictedPhysicsDriveSystem : ISystem
    {
        /// <summary>Require at least one ship motor config before scheduling the drive job.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipMotorConfig>();
        }

        /// <summary>
        /// Collects shared orbit/territory context, then schedules the Burst drive job for predicted local ships.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            // --- Skip ship Burst drive during TeamChoice / ship Instantiates holds only ---
            // [TITAN-ORBIT] ScheduleParallel over fresh ship archetypes Crash!!!'d during TeamChoice
            // Instantiates (Player.log 2026-07-22). That window is ShouldSkipShipSimulation
            // (Settling / TeamChoice hold / deferred Confirm / post-ship hold).
            // Do NOT gate on ShouldSkipShipEntityQueries — map Instantiates keep GhostSpawnBacklog
            // true after proxy-ready Join Team and froze the local ship forever.
            if (ClientJoinSettleCache.ShouldSkipShipSimulation)
                return;

            // --- Map size for toroidal orbit / shield math (same source as server) ---
            // [TITAN-ORBIT] Prefer ToroidalMapEcs (MapSessionMeta on dedicated clients —
            // MapStateSingleton often missing). Missing size → skip this tick (never invent 1000).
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

            // --- Planet snapshots (orbit ring + moon shield) ---
            // [ECS/DOTS] TempJob list — disposed after the parallel job completes.
            // [TITAN-ORBIT] TransformQuarantine is session-long after join. Full Collect
            // (ToEntityArray) Crash!!! on Windows — use Instantiates registry Collect instead so
            // passive orbit / moon shield match server prediction. Settling: ship queries already
            // returned above via ShouldSkipShipEntityQueries; registry Collect is still safe if
            // that gate ever narrows. Do NOT pass an empty planet list here — that caused choppy
            // orbit-ring coast (predict coast, authority orbit → reconcile steps).
            NativeList<PlanetMotorSnapshot> planets =
                ClientJoinSettleCache.TransformQuarantine || ClientJoinSettleCache.Settling
                    ? PlanetMotorSnapshotCollection.CollectFromClientRegistry(ref state, Allocator.TempJob)
                    : PlanetMotorSnapshotCollection.Collect(ref state, Allocator.TempJob);

            // --- Moon orbit clock for predicted dock attach / takeoff + territory moon vertices ---
            // [TITAN-ORBIT] Must match server / collider sync — World.ElapsedTime diverges on late-join.
            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double moonElapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                : SystemAPI.Time.ElapsedTime;

            // --- Territory triangles (Persistent native — do not Dispose) ---
            // [TITAN-ORBIT] Dual cache: client publish never overwrites server TerritoryTeam inputs.
            var territory = PlanetConnectionGraphCache.GetRuntimeTrianglesNative(
                PlanetConnectionGraphSide.Client,
                planets.AsArray(),
                moonElapsed);
            var homeLevels = new NativeArray<int>(6, Allocator.TempJob);
            PlanetConnectionGraphCache.CopyHomeLevels(PlanetConnectionGraphSide.Client, ref homeLevels);

            // --- Presentation thruster / HUD mult: first predicting tick only + sticky hold ---
            // [NETCODE] Rollback/resim re-runs this system; writing LocalOwnerTerritoryMult every
            // resim tick made engine/thruster meshes blink while inside a triangle.
            // [TITAN-ORBIT] Only publish when the local ship was found. A missing query used to
            // push rawMult=1 every tick and start sticky exit — engine scale / speedometer max
            // blinked while still inside a friendly fill.
            bool publishPresentationMult = !SystemAPI.TryGetSingleton<NetworkTime>(out var nt) ||
                                           nt.IsFirstTimeFullyPredictingTick;
            if (publishPresentationMult)
            {
                float localMult = 1f;
                bool foundLocalShip = false;
                foreach (var (lt, ship) in SystemAPI
                             .Query<RefRO<LocalTransform>, RefRO<ShipState>>()
                             .WithAll<ShipTag, GhostOwnerIsLocal, Simulate>())
                {
                    localMult = PlanetConnectionGraphLogic.FriendlyTerritoryMovementMultiplier(
                        lt.ValueRO.Position,
                        ship.ValueRO.Team,
                        territory,
                        homeLevels,
                        mapW,
                        mapH);
                    foundLocalShip = true;
                    break;
                }

                if (foundLocalShip)
                    PlanetConnectionGraphCache.UpdateLocalOwnerTerritoryMult(localMult, moonElapsed);
            }

            // --- Mass tax weights (must match server job) ---
            ShipCargoMobilitySettings mobility = ShipCargoMobilitySettingsCache.ResolveOrDefault();
            // Live space-brake asset — same main-thread copy as the server job.
            float brakeDeceleration = ShipMassLogic.ResolveBrakeDeceleration();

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
                // Bots, and the owner while TheatricalAutopilot is set, are flown from
                // the server flight sample. Running this motor on the owner's stick
                // would hold the hull still and then snap it to the AI pose.
                SkipBots = 1,
                PointGuns = TitanOrbitDebugFlags.RegularShipGunsPoint ? (byte)1 : (byte)0,
            };
            state.Dependency = job.ScheduleParallel(state.Dependency);
            state.Dependency = planets.Dispose(state.Dependency);
            // territory is Persistent cache — never Dispose here.
            state.Dependency = homeLevels.Dispose(state.Dependency);
        }
    }
}
