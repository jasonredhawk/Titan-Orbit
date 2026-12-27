using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Physics.Systems;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// One ship-motion step shared by the server and the predicting client.
    /// The motor writes velocity. This system integrates it and resolves ship-vs-ship
    /// so both hulls take the same bounce, including a remote that has no physics body.
    /// Unity Physics does not solve those pairs: on the client the other ship is a
    /// static collider, so a solver hit bounces only the local hull and the server
    /// then pulls it back. Rocks, planets, moons, and shields still rebound in
    /// <see cref="ShipCollisionBounceSystem"/>. Map size comes from
    /// <see cref="MapStateSingleton"/> / <see cref="ToroidalMapEcs"/>.
    /// </summary>
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(ShipPhysicsDriveSystem))]
    [UpdateAfter(typeof(ShipClientPredictedPhysicsDriveSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation)]
    public partial struct ShipDeterministicTickSystem : ISystem
    {
        /// <summary>
        /// False: this tick integrates hulls and resolves ship-vs-ship on both peers.
        /// The solver path stays in the method so it can be compared, but it must
        /// stay off. Interpolated remotes are not dynamic bodies.
        /// </summary>
        internal static readonly bool PhysicsOwnsHullMotion = false;

        NativeList<ShipTickBody> _bodies;
        NativeList<float3> _deltaV;
        NativeList<float3> _deltaP;
        NativeList<float3> _solveV;
        NativeList<float> _solveYaw;
        NativeList<int> _shipContactCount;
        /// <summary>Earliest fresh-hit departure this tick. Later contacts must not rewind again.</summary>
        NativeList<float3> _freshP;
        /// <summary>Hit time of <see cref="_freshP"/>. 2 means no fresh hit yet.</summary>
        NativeList<float> _freshT;
        /// <summary>Sum of overlap slides this tick, capped before publish.</summary>
        NativeList<float3> _overlapP;
        NativeList<ShipCollisionImpulseLogic.ShipShipRigidContact> _shipContacts;
        NativeList<ShipTickHoldElement> _holds;
        NativeList<ShipTickOverlapElement> _overlaps;
        /// <summary>Every live rock. Kept between ticks, see <see cref="RefreshLiveRocks"/>.</summary>
        RockField _liveRocks;
        EntityQuery _rockQuery;
        /// <summary>Rock writes newer than this system version make <see cref="_liveRocks"/> stale.</summary>
        uint _rockVersion;
        /// <summary>Structural version of the rocks at the last gather (spawn, despawn, tag change).</summary>
        int _rockOrderVersion;
        /// <summary>False until the first gather.</summary>
        bool _rocksGathered;
        NativeList<WorldWallBody> _walls;
        NativeList<ShipTickAsteroidContactElement> _asteroidContacts;
        NativeList<ShipTickAsteroidPoseElement> _asteroidPoses;
        NativeList<byte> _touchedRock;
        NativeList<int> _asteroidOrder;
        NativeParallelMultiHashMap<int, int> _bins;
        int _binCapacity;

        /// <summary>
        /// Client-only. Tick when a killing ram already bled this rock's resistance.
        /// Later predicted ticks must not bleed it again. The server destroys the rock
        /// in the same ram, but the client rock stays until HitRpc, so without this
        /// the client keeps slowing and the snapshot yanks the hull back.
        /// Cleared when prediction rewinds so the replay can land the one blow again.
        /// </summary>
        NativeHashMap<Entity, uint> _clientBrokenRocks;

        /// <summary>Reuse list for pruning despawned rocks. No per-tick allocation.</summary>
        NativeList<Entity> _clientBrokenDrop;

        /// <summary>Last predicted tick seen. A step backward is a rollback.</summary>
        uint _lastPredictTick;

        /// <summary>False until <see cref="_lastPredictTick"/> holds a real tick.</summary>
        bool _hasPredictTick;

        /// <summary>True for this client tick when break-tracking is active.</summary>
        bool _clientBreaksActive;

        /// <summary>Server tick being simulated this call. 0 on the server.</summary>
        uint _simTick;

        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipTag>();
            _bodies = new NativeList<ShipTickBody>(32, Allocator.Persistent);
            _deltaV = new NativeList<float3>(32, Allocator.Persistent);
            _deltaP = new NativeList<float3>(32, Allocator.Persistent);
            _solveV = new NativeList<float3>(32, Allocator.Persistent);
            _solveYaw = new NativeList<float>(32, Allocator.Persistent);
            _shipContactCount = new NativeList<int>(32, Allocator.Persistent);
            _freshP = new NativeList<float3>(32, Allocator.Persistent);
            _freshT = new NativeList<float>(32, Allocator.Persistent);
            _overlapP = new NativeList<float3>(32, Allocator.Persistent);
            _shipContacts = new NativeList<ShipCollisionImpulseLogic.ShipShipRigidContact>(32, Allocator.Persistent);
            _holds = new NativeList<ShipTickHoldElement>(32, Allocator.Persistent);
            _overlaps = new NativeList<ShipTickOverlapElement>(32, Allocator.Persistent);
            _liveRocks = RockField.Create(256);
            _rockQuery = SystemAPI.QueryBuilder()
                .WithAll<AsteroidState, LocalTransform, AsteroidTag>()
                .WithNone<Prefab>()
                .Build();
            _walls = new NativeList<WorldWallBody>(32, Allocator.Persistent);
            _asteroidContacts = new NativeList<ShipTickAsteroidContactElement>(32, Allocator.Persistent);
            _asteroidPoses = new NativeList<ShipTickAsteroidPoseElement>(32, Allocator.Persistent);
            _touchedRock = new NativeList<byte>(32, Allocator.Persistent);
            _asteroidOrder = new NativeList<int>(32, Allocator.Persistent);
            _bins = new NativeParallelMultiHashMap<int, int>(128, Allocator.Persistent);
            _binCapacity = 128;
            _clientBrokenRocks = new NativeHashMap<Entity, uint>(32, Allocator.Persistent);
            _clientBrokenDrop = new NativeList<Entity>(8, Allocator.Persistent);
            CreateReplayScratch();

            Entity motion;
            if (!SystemAPI.TryGetSingletonEntity<ShipTickMotionTag>(out motion))
            {
                motion = state.EntityManager.CreateEntity();
                state.EntityManager.AddComponentData(motion, new ShipTickMotionTag());
                state.EntityManager.AddBuffer<ShipTickHoldElement>(motion);
                state.EntityManager.AddBuffer<ShipTickOverlapElement>(motion);
            }

            // A singleton left over from before asteroid contacts existed has no buffer yet.
            if (!state.EntityManager.HasBuffer<ShipTickAsteroidContactElement>(motion))
                state.EntityManager.AddBuffer<ShipTickAsteroidContactElement>(motion);
            if (!state.EntityManager.HasBuffer<ShipTickAsteroidPoseElement>(motion))
                state.EntityManager.AddBuffer<ShipTickAsteroidPoseElement>(motion);
        }

        public void OnDestroy(ref SystemState state)
        {
            if (_bodies.IsCreated)
                _bodies.Dispose();
            if (_deltaV.IsCreated)
                _deltaV.Dispose();
            if (_deltaP.IsCreated)
                _deltaP.Dispose();
            if (_solveV.IsCreated)
                _solveV.Dispose();
            if (_solveYaw.IsCreated)
                _solveYaw.Dispose();
            if (_shipContactCount.IsCreated)
                _shipContactCount.Dispose();
            if (_freshP.IsCreated)
                _freshP.Dispose();
            if (_freshT.IsCreated)
                _freshT.Dispose();
            if (_overlapP.IsCreated)
                _overlapP.Dispose();
            if (_shipContacts.IsCreated)
                _shipContacts.Dispose();
            if (_holds.IsCreated)
                _holds.Dispose();
            if (_overlaps.IsCreated)
                _overlaps.Dispose();
            _liveRocks.Dispose();
            if (_walls.IsCreated)
                _walls.Dispose();
            if (_asteroidContacts.IsCreated)
                _asteroidContacts.Dispose();
            if (_asteroidPoses.IsCreated)
                _asteroidPoses.Dispose();
            if (_touchedRock.IsCreated)
                _touchedRock.Dispose();
            if (_asteroidOrder.IsCreated)
                _asteroidOrder.Dispose();
            if (_bins.IsCreated)
                _bins.Dispose();
            if (_clientBrokenRocks.IsCreated)
                _clientBrokenRocks.Dispose();
            if (_clientBrokenDrop.IsCreated)
                _clientBrokenDrop.Dispose();
            DisposeReplayScratch();
        }

        public void OnUpdate(ref SystemState state)
        {
            _holds.Clear();
            _overlaps.Clear();
            _asteroidContacts.Clear();
            _asteroidPoses.Clear();
            FlushScratch(ref state);

            if (state.World.IsClient() && ClientJoinSettleCache.ShouldSkipShipSimulation)
                return;

            // The solver is the integrator. Clearing the hull-normal block keeps the
            // motor from deleting the bounce the physics step just applied.
            if (PhysicsOwnsHullMotion)
            {
                ClearShipHullMotorBlock(ref state);
                return;
            }

            float dt = SystemAPI.Time.DeltaTime;
            if (dt <= 0f)
                return;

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

            bool isClient = state.World.IsClient();
            // Forward tick writes remote motors. Rollback only reads them, or a resim
            // would stack the same shove onto the live remote pose.
            bool forwardTick = true;
            uint simTick = 0;
            if (isClient &&
                SystemAPI.TryGetSingleton(out NetworkTime predictTime) &&
                predictTime.ServerTick.IsValid)
            {
                forwardTick = predictTime.IsFirstTimeFullyPredictingTick;
                simTick = predictTime.ServerTick.TickIndexForValidTick;
            }

            _simTick = simTick;
            _clientBreaksActive = isClient;
            if (isClient)
                TrackClientAsteroidBreaks(state.EntityManager, simTick);

            ShipCargoMobilitySettings mobility = ShipCargoMobilitySettingsCache.ResolveOrDefault();
            var transformLookup = SystemAPI.GetComponentLookup<LocalTransform>(false);
            var velocityLookup = SystemAPI.GetComponentLookup<PhysicsVelocity>(false);
            var kinematicsLookup = SystemAPI.GetComponentLookup<ShipKinematics>(false);
            var motorLookup = SystemAPI.GetComponentLookup<ShipMotorConfig>(true);
            var shipLookup = SystemAPI.GetComponentLookup<ShipState>(true);
            var moonLookup = SystemAPI.GetComponentLookup<ShipMoonDockState>(true);
            var ownerLookup = SystemAPI.GetComponentLookup<GhostOwner>(true);
            var radiusLookup = SystemAPI.GetComponentLookup<ShipPlanarHullRadius>(true);
            var colliderLookup = SystemAPI.GetComponentLookup<PhysicsCollider>(true);
            var hullLookup = SystemAPI.GetComponentLookup<ShipHullColliderState>(true);
            var megaLookup = SystemAPI.GetComponentLookup<MegaShipState>(true);
            var loadoutLookup = SystemAPI.GetComponentLookup<ShipLoadoutState>(true);
            var territoryLookup = SystemAPI.GetComponentLookup<ShipTerritoryBoostLatch>(true);
            var asteroidContactLookup = SystemAPI.GetComponentLookup<ShipAsteroidContactState>(false);
            var remoteMotorLookup = SystemAPI.GetComponentLookup<ShipRemoteMotorState>(false);
            var remoteHistoryLookup = SystemAPI.GetBufferLookup<ShipRemoteMotorHistoryElement>(false);
            var inputLookup = SystemAPI.GetComponentLookup<ShipInput>(true);

            // Before the gather: a replayed hull's pose for this tick is the one that bounces below.
            if (isClient && forwardTick)
                ReplayTouchedRemotes(ref state, simTick, dt, mapW, mapH, mobility);

            _bodies.Clear();
            foreach (var (transform, velocity, shipState, entity) in SystemAPI
                         .Query<RefRO<LocalTransform>, RefRO<PhysicsVelocity>, RefRO<ShipState>>()
                         .WithAll<ShipTag, Simulate>()
                         .WithNone<Prefab>()
                         .WithEntityAccess())
            {
                if (shipState.ValueRO.IsDead || shipState.ValueRO.AwaitingTeamSelection)
                    continue;
                if (moonLookup.HasComponent(entity))
                {
                    var dock = moonLookup[entity];
                    if (dock.IsFullyLanded || dock.IsTakingOff)
                        continue;
                }

                int networkId = ownerLookup.HasComponent(entity)
                    ? ownerLookup[entity].NetworkId
                    : entity.Index;

                // Client bots and theatrical autopilot stay in the bounce so the local
                // ship takes a real half of the impulse. Their pose is not written:
                // the remote motor owns it, and a tick shove is what snaps back.
                bool theatricalAutopilot = inputLookup.HasComponent(entity)
                                           && inputLookup[entity].TheatricalAutopilot;
                if (isClient && (BotShipIds.IsBot(networkId) || theatricalAutopilot))
                {
                    if (!forwardTick)
                        continue;
                    bool botMotor = remoteMotorLookup.HasComponent(entity)
                                    && remoteMotorLookup[entity].Valid != 0;
                    if (botMotor)
                    {
                        ShipRemoteMotorState botPose = remoteMotorLookup[entity];
                        AddBody(
                            ref _bodies, entity, transform.ValueRO, kinematicsLookup, motorLookup,
                            shipLookup, radiusLookup, colliderLookup, hullLookup, networkId,
                            mobility, write: true, integrate: false, dt, mapW, mapH,
                            remote: true, usePose: true,
                            posePosition: botPose.Position, poseVelocity: botPose.Velocity);
                        continue;
                    }

                    float3 botFlight = kinematicsLookup.HasComponent(entity)
                        ? kinematicsLookup[entity].Velocity
                        : velocity.ValueRO.Linear;
                    AddBody(
                        ref _bodies, entity, transform.ValueRO, kinematicsLookup, motorLookup,
                        shipLookup, radiusLookup, colliderLookup, hullLookup, networkId,
                        mobility, write: true, integrate: true, dt, mapW, mapH,
                        integratedVelocity: botFlight);
                    continue;
                }

                float3 flight = kinematicsLookup.HasComponent(entity)
                    ? kinematicsLookup[entity].Velocity
                    : velocity.ValueRO.Linear;
                AddBody(
                    ref _bodies, entity, transform.ValueRO, kinematicsLookup, motorLookup,
                    shipLookup, radiusLookup, colliderLookup, hullLookup, networkId,
                    mobility, write: true, integrate: true, dt, mapW, mapH,
                    integratedVelocity: flight);
                if (isClient)
                    RememberLocalBody(simTick, _bodies[_bodies.Length - 1]);
            }

            if (isClient)
            {
                foreach (var (transform, shipState, entity) in SystemAPI
                             .Query<RefRO<LocalTransform>, RefRO<ShipState>>()
                             .WithAll<ShipTag>()
                             .WithNone<PhysicsVelocity, Prefab>()
                             .WithEntityAccess())
                {
                if (shipState.ValueRO.IsDead || shipState.ValueRO.AwaitingTeamSelection)
                    continue;
                int networkId = ownerLookup.HasComponent(entity)
                    ? ownerLookup[entity].NetworkId
                    : entity.Index;

                // Remote motor already integrated this tick. The bounce reads that pose
                // and writes the same stop the server wrote. Leaving the remote on the
                // uncorrected motor pose makes the next sample a catch-up sprint.
                // A docked hull is not shoved off the pad.
                bool useMotor = remoteMotorLookup.HasComponent(entity)
                                && remoteMotorLookup[entity].Valid != 0;
                bool docked = moonLookup.HasComponent(entity)
                              && (moonLookup[entity].IsFullyLanded || moonLookup[entity].IsTakingOff);
                float3 motorPos = default;
                float3 motorVel = default;
                LocalTransform bodyPose = transform.ValueRO;
                bool writeRemote = false;
                if (useMotor)
                {
                    ShipRemoteMotorState remoteMotor = remoteMotorLookup[entity];
                    motorPos = remoteMotor.Position;
                    motorVel = remoteMotor.Velocity;
                    writeRemote = forwardTick && !docked;
                    if (!forwardTick &&
                        !TryReplayRemotePose(
                            remoteHistoryLookup, entity, simTick, dt, mapW, mapH,
                            ref motorPos, ref motorVel, ref bodyPose.Rotation))
                    {
                        // Ticks older than the motor have no sample. The live pose is
                        // where the hull is now, so using it would bounce the past ship.
                        // Ticks at or ahead of the motor hold that pose: the local ship
                        // predicts into a remote that is not stepped again on rollback.
                        int ahead = new NetworkTick(simTick).TicksSince(
                            new NetworkTick(remoteMotor.IntegratedTick));
                        if (ahead < 0)
                            continue;
                    }
                }
                else if (!forwardTick)
                {
                    continue;
                }

                AddBody(
                    ref _bodies, entity, bodyPose, kinematicsLookup, motorLookup,
                    shipLookup, radiusLookup, colliderLookup, hullLookup, networkId,
                    mobility, write: writeRemote, integrate: false, dt, mapW, mapH,
                    remote: useMotor, usePose: useMotor, posePosition: motorPos, poseVelocity: motorVel);
            }
            }

            SortByNetworkId(_bodies);
            int count = _bodies.Length;
            ResetSolveScratch();
            SolveNearbyPairs(mapW, mapH, dt);

            RefreshLiveRocks(ref state);

            var rockSettings = AsteroidSettingsCache.ResolveOrDefault();
            rockSettings.ClampValues();
            SolveNearbyAsteroids(
                ref _liveRocks,
                mapW, mapH, dt, rockSettings.BounceRestitution, rockSettings.CollisionMassPerSize,
                megaLookup, motorLookup, shipLookup,
                loadoutLookup, territoryLookup, asteroidContactLookup);
            if (isClient)
            {
                double elapsed = SystemAPI.Time.ElapsedTime;
                if (SystemAPI.TryGetSingleton(out NetworkTime networkTime))
                {
                    int hz = 0;
                    if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                        hz = tickRate.SimulationTickRate;
                    elapsed = PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false);
                }

                SolveRemoteWorldWalls(ref state, mapW, mapH, rockSettings.BounceRestitution, elapsed, shipLookup);
            }

            for (int i = 0; i < count; i++)
            {
                ShipTickBody body = _bodies[i];
                if (body.Write == 0)
                    continue;
                if (!transformLookup.HasComponent(body.Entity) || !kinematicsLookup.HasComponent(body.Entity))
                    continue;
                // Interpolated remotes have no PhysicsVelocity. Predicted hulls still do.
                if (body.Remote == 0 && !velocityLookup.HasComponent(body.Entity))
                    continue;

                bool separated = ReadSolvedPose(
                    i, dt, mapW, mapH, out float3 pos, out float3 vel, out float yaw);
                // Free-flight remotes keep the motor pose. Only a real hit overwrites it.
                if (body.Remote != 0 && !separated)
                {
                    PublishRemoteAsteroidContact(i, body.Entity, asteroidContactLookup);
                    continue;
                }

                var lt = transformLookup[body.Entity];
                lt.Position = pos;
                if (math.abs(yaw) > 1e-5f)
                    lt.Rotation = math.mul(quaternion.RotateY(yaw), lt.Rotation);
                transformLookup[body.Entity] = lt;

                var kin = kinematicsLookup[body.Entity];
                kin.Velocity = vel;
                kinematicsLookup[body.Entity] = kin;

                if (velocityLookup.HasComponent(body.Entity))
                {
                    var pv = velocityLookup[body.Entity];
                    pv.Linear = float3.zero;
                    pv.Angular = float3.zero;
                    velocityLookup[body.Entity] = pv;
                }

                if (body.Remote != 0 && remoteMotorLookup.HasComponent(body.Entity))
                {
                    ShipRemoteMotorState remoteMotor = remoteMotorLookup[body.Entity];
                    ApplyRemoteHit(ref remoteMotor, i, pos, vel, yaw, mapW, mapH);
                    remoteMotorLookup[body.Entity] = remoteMotor;
                    if (remoteHistoryLookup.HasBuffer(body.Entity))
                        PatchRemoteHistory(remoteHistoryLookup[body.Entity], remoteMotor);
                }

                if (body.Remote != 0)
                    PublishRemoteAsteroidContact(i, body.Entity, asteroidContactLookup);

                _holds.Add(new ShipTickHoldElement
                {
                    Ship = body.Entity,
                    Linear = vel,
                });

                if (i < _touchedRock.Length && _touchedRock[i] != 0)
                {
                    _asteroidPoses.Add(new ShipTickAsteroidPoseElement
                    {
                        Ship = body.Entity,
                        Position = pos,
                        Rotation = lt.Rotation,
                    });
                }
            }

            // Forward tick only. A rollback must not wipe the live contact that the
            // remote position correction reads next tick.
            if (!isClient || forwardTick)
                CacheShipHullContacts(ref state, asteroidContactLookup);

            // Solver body stays at rest for every simulated ship, including docked hulls
            // the integrate loop skipped. Flight speed is already on ShipKinematics.
            foreach (var velocity in SystemAPI.Query<RefRW<PhysicsVelocity>>().WithAll<ShipTag, Simulate>())
                velocity.ValueRW = PhysicsVelocity.Zero;

            FlushScratch(ref state);
        }

        /// <summary>One zeroed solver slot per gathered body, starting from that body's velocity.</summary>
        void ResetSolveScratch()
        {
            int count = _bodies.Length;
            while (_deltaV.Length < count)
            {
                _deltaV.Add(float3.zero);
                _deltaP.Add(float3.zero);
                _solveV.Add(float3.zero);
                _solveYaw.Add(0f);
                _shipContactCount.Add(0);
                _freshP.Add(float3.zero);
                _freshT.Add(2f);
                _overlapP.Add(float3.zero);
            }

            for (int i = 0; i < count; i++)
            {
                _deltaV[i] = float3.zero;
                _deltaP[i] = float3.zero;
                _solveV[i] = _bodies[i].Velocity;
                _solveYaw[i] = 0f;
                _shipContactCount[i] = 0;
                _freshP[i] = float3.zero;
                _freshT[i] = 2f;
                _overlapP[i] = float3.zero;
            }
        }

        /// <summary>
        /// Pose, velocity, and twist the solve left on one body. False when nothing touched
        /// it this tick. Map size is the caller's resolved torus.
        /// </summary>
        bool ReadSolvedPose(
            int index,
            float dt,
            float mapW,
            float mapH,
            out float3 pos,
            out float3 vel,
            out float yaw)
        {
            ShipTickBody body = _bodies[index];
            float3 dp = _deltaP[index];
            dp.y = 0f;
            float dpLen = math.length(dp);
            // A fresh hit may rewind the whole step back to the surface. That rewind
            // is this tick's travel, which can exceed the planet separation cap.
            // Planet shoves still fit under the cap when the step was short.
            float3 traveled = ToroidalMapEcs.ShortestOffsetXZ(body.PrePosition, body.Position, mapW, mapH);
            traveled.y = 0f;
            float separationCap = math.length(traveled)
                + ShipCollisionImpulseLogic.ShipShipTickMaxSeparation
                + ShipCollisionImpulseLogic.ShipShipDepenetrationSkin;
            // Ship overlap uses the same small slide as planets. The bounce is the
            // velocity change. A multi-unit position shove is what snapped back.
            if (dpLen > separationCap)
                dp *= separationCap / dpLen;

            pos = body.Position + dp;
            pos.y = 0f;
            pos = ToroidalMapEcs.Wrap(pos, mapW, mapH);

            vel = body.Velocity + _deltaV[index];
            vel.y = 0f;

            // The yaw rate was clamped per contact during the solve. Apply it once
            // here. The next drive slews the nose back toward the cursor.
            yaw = 0f;
            if (_shipContactCount[index] > 0)
            {
                // One tick of yaw, even when several hulls hit at once. Scaling
                // the cap by contact count spun the nose through a pileup.
                float yawCap = math.radians(ShipCollisionImpulseLogic.ShipShipMaxYawDegrees);
                yaw = math.clamp(_solveYaw[index] * dt, -yawCap, yawCap);
            }

            return math.lengthsq(dp) > 1e-8f
                || math.lengthsq(_deltaV[index]) > 1e-6f
                || math.abs(yaw) > 1e-5f;
        }

        /// <summary>
        /// Puts a solved hit on a remote motor, so the next motor step continues from the
        /// bounce. The live tick and a contact replay both land here.
        /// </summary>
        void ApplyRemoteHit(
            ref ShipRemoteMotorState motor,
            int index,
            float3 pos,
            float3 vel,
            float yaw,
            float mapW,
            float mapH)
        {
            motor.Position = pos;
            motor.Velocity = vel;
            // The motor has to hold the twist too. Twisting only the drawn pose
            // put the nose back on the next motor step.
            if (math.abs(yaw) > 1e-5f)
                motor.Rotation = math.mul(quaternion.RotateY(yaw), motor.Rotation);
            ShipRemoteMotorSystem.PublishDisplay(ref motor, mapW, mapH);
            motor.CorrectionVelocity = float3.zero;
            motor.StepPosX = 0f;
            motor.StepPosZ = 0f;
            motor.StepYaw = 0f;
            motor.StepVelX = 0f;
            motor.StepVelZ = 0f;
            bool transferred = math.lengthsq(_deltaV[index]) > 1e-6f;
            if (transferred)
            {
                // The impulse is the motor velocity now. Drop the stale speed
                // blend so it cannot put the pre-hit velocity back. Drop the
                // cruise error too: that offset still points at the path from
                // before the hit, and flying it out is the forward catch-up.
                motor.PendingPosError = float3.zero;
                motor.PendingYawError = 0f;
            }
            else
            {
                // Overlap slide only. Keep the same server point, shifted by the slide,
                // so the cruise step does not push the hull back into the other ship.
                float3 target = ToroidalMapEcs.Wrap(
                    _bodies[index].Position + motor.PendingPosError, mapW, mapH);
                float3 remain = ToroidalMapEcs.ShortestOffsetXZ(pos, target, mapW, mapH);
                remain.y = 0f;
                motor.PendingPosError = remain;
            }

            // Velocity or slide. A pre-contact sample must not blend the old
            // direction back through the shove. A newer sample still flies a real gap.
            motor.PendingVelError = float3.zero;
            motor.CorrectionTrustTick = motor.IntegratedTick;
            if (_shipContactCount[index] > 0)
                motor.ShipContactTick = motor.IntegratedTick;
        }

        /// <summary>
        /// Clears the cached ship contact normals. A stale normal would keep blocking
        /// part of a remote's position correction after the hulls are apart.
        /// </summary>
        void ClearShipHullMotorBlock(ref SystemState state)
        {
            foreach (var hullContact in SystemAPI.Query<RefRW<ShipAsteroidContactState>>().WithAll<ShipTag>())
            {
                if (hullContact.ValueRO.InContactHull == 0
                    && math.lengthsq(hullContact.ValueRO.HullOutwardNormal) < 1e-8f)
                    continue;
                hullContact.ValueRW.InContactHull = 0;
                hullContact.ValueRW.HullOutwardNormal = float3.zero;
            }
        }

        /// <summary>
        /// Stores the ship contact normal for the next remote position correction. Both
        /// worlds write their own copy (the component is not ghosted), so the shared motor
        /// must not read it. A hull with no contact this tick is cleared.
        /// </summary>
        void CacheShipHullContacts(ref SystemState state, ComponentLookup<ShipAsteroidContactState> contacts)
        {
            foreach (var hullContact in SystemAPI.Query<RefRW<ShipAsteroidContactState>>().WithAll<ShipTag>())
            {
                hullContact.ValueRW.InContactHull = 0;
                hullContact.ValueRW.HullOutwardNormal = float3.zero;
            }

            for (int c = 0; c < _shipContacts.Length; c++)
            {
                ShipCollisionImpulseLogic.ShipShipRigidContact contact = _shipContacts[c];
                float3 n = contact.NormalAFromB;
                n.y = 0f;
                if (math.lengthsq(n) < 1e-8f)
                    continue;
                AddHullNormal(contacts, _bodies[contact.IndexA].Entity, n);
                AddHullNormal(contacts, _bodies[contact.IndexB].Entity, -n);
            }

            foreach (var hullContact in SystemAPI.Query<RefRW<ShipAsteroidContactState>>().WithAll<ShipTag>())
            {
                if (hullContact.ValueRO.InContactHull == 0)
                    continue;
                float3 n = hullContact.ValueRO.HullOutwardNormal;
                float lenSq = math.lengthsq(n);
                if (lenSq < 1e-8f)
                {
                    hullContact.ValueRW.InContactHull = 0;
                    hullContact.ValueRW.HullOutwardNormal = float3.zero;
                    continue;
                }

                hullContact.ValueRW.HullOutwardNormal = n * math.rsqrt(lenSq);
            }
        }

        static void AddHullNormal(
            ComponentLookup<ShipAsteroidContactState> contacts,
            Entity ship,
            float3 outward)
        {
            if (!contacts.HasComponent(ship))
                return;
            ShipAsteroidContactState hull = contacts[ship];
            hull.InContactHull = 1;
            hull.HullOutwardNormal += outward;
            contacts[ship] = hull;
        }

        void FlushScratch(ref SystemState state)
        {
            if (SystemAPI.TryGetSingletonBuffer<ShipTickHoldElement>(out var holds))
            {
                holds.Clear();
                for (int i = 0; i < _holds.Length; i++)
                    holds.Add(_holds[i]);
            }

            if (SystemAPI.TryGetSingletonBuffer<ShipTickOverlapElement>(out var overlaps))
            {
                overlaps.Clear();
                for (int i = 0; i < _overlaps.Length; i++)
                    overlaps.Add(_overlaps[i]);
            }

            if (SystemAPI.TryGetSingletonBuffer<ShipTickAsteroidContactElement>(out var asteroidContacts))
            {
                asteroidContacts.Clear();
                for (int i = 0; i < _asteroidContacts.Length; i++)
                    asteroidContacts.Add(_asteroidContacts[i]);
            }

            if (SystemAPI.TryGetSingletonBuffer<ShipTickAsteroidPoseElement>(out var asteroidPoses))
            {
                asteroidPoses.Clear();
                for (int i = 0; i < _asteroidPoses.Length; i++)
                    asteroidPoses.Add(_asteroidPoses[i]);
            }
        }

        /// <summary>
        /// Ship-ship shove only for hulls that can touch. Bins are one diameter wide, so a
        /// ship checks its own cell and the eight neighbors (wrapped on the torus). Far
        /// pairs never reach the impulse.
        /// </summary>
        void SolveNearbyPairs(float mapW, float mapH, float dt)
        {
            _shipContacts.Clear();
            int count = _bodies.Length;
            if (count < 2)
                return;

            float maxR = 0.5f;
            for (int i = 0; i < count; i++)
                maxR = math.max(maxR, _bodies[i].Radius);

            float cell = math.max(8f, maxR * 2f);
            int cellsX = math.max(1, (int)math.ceil(mapW / cell));
            int cellsZ = math.max(1, (int)math.ceil(mapH / cell));
            if (count > _binCapacity)
            {
                _bins.Dispose();
                _binCapacity = count * 2;
                _bins = new NativeParallelMultiHashMap<int, int>(_binCapacity, Allocator.Persistent);
            }
            _bins.Clear();

            for (int i = 0; i < count; i++)
            {
                CellCoords(_bodies[i].Position, cell, cellsX, cellsZ, mapW, mapH, out int cx, out int cz);
                _bins.Add(cz * cellsX + cx, i);
            }

            for (int i = 0; i < count; i++)
            {
                CellCoords(_bodies[i].Position, cell, cellsX, cellsZ, mapW, mapH, out int cx, out int cz);
                for (int dz = -1; dz <= 1; dz++)
                {
                    int nz = Mod(cz + dz, cellsZ);
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int key = nz * cellsX + Mod(cx + dx, cellsX);
                        if (!_bins.TryGetFirstValue(key, out int j, out var it))
                            continue;
                        do
                        {
                            if (j > i)
                                TryCollectShipContact(i, j, mapW, mapH);
                        }
                        while (_bins.TryGetNextValue(out j, ref it));
                    }
                }
            }

            SolveShipContacts(dt);
        }

        /// <summary>
        /// Record the contact. Velocity is solved afterwards so every pair sees the
        /// same approach speed, then four passes share the result. Index order is
        /// fixed after the gather so hash-bucket walk order cannot change the bounce.
        /// </summary>
        void TryCollectShipContact(int i, int j, float mapW, float mapH)
        {
            ShipTickBody a = _bodies[i];
            ShipTickBody b = _bodies[j];
            if (a.Write == 0 && b.Write == 0)
                return;

            float3 endA = a.Position + _deltaP[i];
            float3 endB = b.Position + _deltaP[j];
            endA.y = 0f;
            endB.y = 0f;
            // Rounded covering box, swept across this step. A circle of the long
            // axis put the normal through the centers, so a flank hit shoved the
            // other hull aft. The circle remains only when a box is not baked.
            if (!ShipCollisionImpulseLogic.TryShipShipTimeOfImpact(
                    a.PrePosition, endA, a.Rotation, a.HasHullFootprint != 0, FootprintOf(a), a.Radius,
                    b.PrePosition, endB, b.Rotation, b.HasHullFootprint != 0, FootprintOf(b), b.Radius,
                    mapW, mapH,
                    out float hitTime, out float3 normal, out bool startedInside, out float endPenetration,
                    out float3 contactPoint, out float3 centerA, out float3 centerB))
                return;

            float3 motionA = ToroidalMapEcs.ShortestOffsetXZ(a.PrePosition, endA, mapW, mapH);
            float3 motionB = ToroidalMapEcs.ShortestOffsetXZ(b.PrePosition, endB, mapW, mapH);
            float3 velA = _solveV[i];
            float3 velB = _solveV[j];
            velA.y = 0f;
            velB.y = 0f;
            normal.y = 0f;
            float vn = math.lengthsq(normal) > 1e-8f
                ? math.dot(velA - velB, math.normalize(normal))
                : 0f;

            _shipContacts.Add(new ShipCollisionImpulseLogic.ShipShipRigidContact
            {
                IndexA = i,
                IndexB = j,
                NormalAFromB = normal,
                ContactPoint = contactPoint,
                CenterA = centerA,
                CenterB = centerB,
                MotionA = motionA,
                MotionB = motionB,
                HitTime = hitTime,
                Penetration = endPenetration,
                InitialNormalSpeed = vn,
                AccumulatedNormal = 0f,
                AccumulatedTangent = 0f,
                StartedInside = startedInside ? (byte)1 : (byte)0,
            });
            _shipContactCount[i] += 1;
            _shipContactCount[j] += 1;

            _overlaps.Add(new ShipTickOverlapElement
            {
                Ship = a.Entity,
                Other = b.Entity,
                NormalShipFromOther = normal,
                ClosingSpeed = math.max(0f, -vn),
            });
        }

        /// <summary>
        /// Four velocity passes, then one position pass. Scratch velocity and yaw
        /// update for both hulls so a non-writable remote still takes its half of
        /// the split. Only a writable hull is published later.
        /// </summary>
        void SolveShipContacts(float dt)
        {
            int contacts = _shipContacts.Length;
            if (contacts == 0)
                return;

            SortShipContacts();
            int passes = ShipCollisionImpulseLogic.ShipShipVelocityIterations;
            for (int pass = 0; pass < passes; pass++)
            {
                for (int c = 0; c < contacts; c++)
                {
                    ShipCollisionImpulseLogic.ShipShipRigidContact contact = _shipContacts[c];
                    int ia = contact.IndexA;
                    int ib = contact.IndexB;
                    float3 vA = _solveV[ia];
                    float3 vB = _solveV[ib];
                    ShipTickBody a = _bodies[ia];
                    ShipTickBody b = _bodies[ib];
                    ShipCollisionImpulseLogic.ApplyShipShipRigidImpulse(
                        ref vA, ref vB, ref contact,
                        a.Mass, b.Mass);
                    _solveV[ia] = vA;
                    _solveV[ib] = vB;
                    _shipContacts[c] = contact;
                }
            }

            for (int i = 0; i < _bodies.Length; i++)
                _solveYaw[i] = 0f;

            for (int c = 0; c < contacts; c++)
            {
                ShipCollisionImpulseLogic.ShipShipRigidContact contact = _shipContacts[c];
                ShipTickBody a = _bodies[contact.IndexA];
                ShipTickBody b = _bodies[contact.IndexB];
                float yawA = _solveYaw[contact.IndexA];
                float yawB = _solveYaw[contact.IndexB];
                // [NETCODE] Remote pairs included. The server twists both hulls, so skipping
                // it here left the local nose wrong until the next snapshot corrected it.
                ShipCollisionImpulseLogic.AccumulateYawKick(
                    contact,
                    ShipCollisionImpulseLogic.PlanarHullInertia(a.Mass, HalfExtentX(a), HalfExtentZ(a)),
                    ShipCollisionImpulseLogic.PlanarHullInertia(b.Mass, HalfExtentX(b), HalfExtentZ(b)),
                    ref yawA, ref yawB);
                _solveYaw[contact.IndexA] = yawA;
                _solveYaw[contact.IndexB] = yawB;
            }

            for (int i = 0; i < _bodies.Length; i++)
                ClampSolveYaw(i, dt);

            for (int c = 0; c < contacts; c++)
            {
                ShipCollisionImpulseLogic.ShipShipRigidContact contact = _shipContacts[c];
                ShipTickBody a = _bodies[contact.IndexA];
                ShipTickBody b = _bodies[contact.IndexB];
                // Same mass split as the server. A remote that keeps the motor pose
                // is behind the snapshot, and the cruise correction then sprints it
                // forward to catch that point. Rollback remotes stay unwritable.
                ShipCollisionImpulseLogic.ComputeShipShipPosition(
                    _solveV[contact.IndexA], _solveV[contact.IndexB], contact,
                    a.Mass, b.Mass, dt,
                    out float3 dPa, out float3 dPb);
                bool fresh = contact.StartedInside == 0;
                if (a.Write != 0)
                    AccumulateShipCorrection(contact.IndexA, fresh, contact.HitTime, dPa);
                if (b.Write != 0)
                    AccumulateShipCorrection(contact.IndexB, fresh, contact.HitTime, dPb);
            }

            int count = _bodies.Length;
            for (int i = 0; i < count; i++)
            {
                float3 delta = _solveV[i] - _bodies[i].Velocity;
                delta.y = 0f;
                _deltaV[i] = delta;

                // One earliest departure, or one bounce coast. Summing every contact
                // rewound the same step several times and snapped the hull.
                if (_freshT[i] < 2f)
                {
                    _deltaP[i] += _freshP[i];
                    continue;
                }

                if (_shipContactCount[i] > 0
                    && math.lengthsq(delta) > 1e-4f
                    && OverlapIsSeparating(i))
                {
                    // The step was integrated on the approach speed. Swap in the bounce
                    // so this tick already leaves, instead of stalling and snapping
                    // forward on the next motor step.
                    float3 coast = delta * dt;
                    coast.y = 0f;
                    _deltaP[i] += coast;
                    continue;
                }

                float3 overlap = _overlapP[i];
                overlap.y = 0f;
                float overlapLen = math.length(overlap);
                float overlapCap = ShipCollisionImpulseLogic.RestingSeparationStep;
                if (overlapLen > overlapCap)
                    overlap *= overlapCap / overlapLen;
                _deltaP[i] += overlap;
            }
        }

        /// <summary>
        /// True when every overlap on this hull is already separating after the bounce.
        /// A resting contact still needs the small slide.
        /// </summary>
        bool OverlapIsSeparating(int index)
        {
            bool any = false;
            for (int c = 0; c < _shipContacts.Length; c++)
            {
                ShipCollisionImpulseLogic.ShipShipRigidContact contact = _shipContacts[c];
                if (contact.IndexA != index && contact.IndexB != index)
                    continue;
                if (contact.StartedInside == 0)
                    return false;
                float3 n = contact.NormalAFromB;
                n.y = 0f;
                if (math.lengthsq(n) < 1e-8f)
                    continue;
                n = math.normalize(n);
                float vn = math.dot(_solveV[contact.IndexA] - _solveV[contact.IndexB], n);
                if (vn <= ShipCollisionImpulseLogic.ShipShipTickRestEpsilon)
                    return false;
                any = true;
            }

            return any;
        }

        /// <summary>
        /// Keep the earliest fresh departure. Overlap slides add, then the solve caps the sum.
        /// </summary>
        void AccumulateShipCorrection(int index, bool fresh, float hitTime, float3 delta)
        {
            delta.y = 0f;
            if (fresh)
            {
                if (hitTime < _freshT[index])
                {
                    _freshT[index] = hitTime;
                    _freshP[index] = delta;
                }

                return;
            }

            _overlapP[index] += delta;
        }

        void ClampSolveYaw(int index, float dt)
        {
            if (_shipContactCount[index] <= 0)
            {
                _solveYaw[index] = 0f;
                return;
            }

            float maxRate = math.radians(ShipCollisionImpulseLogic.ShipShipMaxYawDegrees)
                            / math.max(dt, 1e-5f);
            _solveYaw[index] = math.clamp(_solveYaw[index], -maxRate, maxRate);
        }

        void SortShipContacts()
        {
            for (int i = 1; i < _shipContacts.Length; i++)
            {
                ShipCollisionImpulseLogic.ShipShipRigidContact key = _shipContacts[i];
                int j = i - 1;
                while (j >= 0 && CompareShipContact(_shipContacts[j], key) > 0)
                {
                    _shipContacts[j + 1] = _shipContacts[j];
                    j--;
                }

                _shipContacts[j + 1] = key;
            }
        }

        static int CompareShipContact(
            in ShipCollisionImpulseLogic.ShipShipRigidContact a,
            in ShipCollisionImpulseLogic.ShipShipRigidContact b)
        {
            if (a.IndexA != b.IndexA)
                return a.IndexA < b.IndexA ? -1 : 1;
            if (a.IndexB != b.IndexB)
                return a.IndexB < b.IndexB ? -1 : 1;
            return 0;
        }

        static float HalfExtentX(in ShipTickBody body)
        {
            return body.HasHullFootprint != 0 ? body.HullHalfExtents.x : body.Radius;
        }

        static float HalfExtentZ(in ShipTickBody body)
        {
            return body.HasHullFootprint != 0 ? body.HullHalfExtents.y : body.Radius;
        }

        /// <summary>
        /// Brings <see cref="_liveRocks"/> up to date. Rocks do not move, so most ticks (and
        /// every replayed tick inside a frame) find nothing written and keep the list. A health
        /// change refreshes the entries but keeps the bins, which depend only on place and radius.
        /// </summary>
        void RefreshLiveRocks(ref SystemState state)
        {
            // A job still writing a rock has not stamped its chunk yet.
            _rockQuery.CompleteDependency();
            int order = state.EntityManager.GetComponentOrderVersion<AsteroidTag>();
            if (_rocksGathered && order == _rockOrderVersion && !RocksWrittenSince(ref state, _rockVersion))
                return;

            _rocksGathered = true;
            _rockOrderVersion = order;
            // One behind, so a write stamped with this same version still counts next tick.
            _rockVersion = state.GlobalSystemVersion - 1;

            int count = 0;
            foreach (var (rockState, rockTransform, rockEntity) in SystemAPI
                         .Query<RefRO<AsteroidState>, RefRO<LocalTransform>>()
                         .WithAll<AsteroidTag>()
                         .WithNone<Prefab>()
                         .WithEntityAccess())
            {
                if (rockState.ValueRO.IsDestroyed || rockState.ValueRO.Health <= 0.01f)
                    continue;
                _liveRocks.Set(count++, new AsteroidTickBody
                {
                    Entity = rockEntity,
                    Position = rockTransform.ValueRO.Position,
                    Radius = BodyCollisionMath.GetAsteroidBodyRadiusWorld(rockTransform.ValueRO.Scale),
                    Health = rockState.ValueRO.Health,
                    Size = rockState.ValueRO.Size,
                });
            }

            _liveRocks.Trim(count);
        }

        /// <summary>True when any rock chunk had its state or transform written after <paramref name="version"/>.</summary>
        bool RocksWrittenSince(ref SystemState state, uint version)
        {
            var stateType = SystemAPI.GetComponentTypeHandle<AsteroidState>(true);
            var transformType = SystemAPI.GetComponentTypeHandle<LocalTransform>(true);
            using var chunks = _rockQuery.ToArchetypeChunkArray(Allocator.Temp);
            for (int i = 0; i < chunks.Length; i++)
            {
                if (chunks[i].DidChange(ref stateType, version) ||
                    chunks[i].DidChange(ref transformType, version))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Asteroid bounce on the same tick as ship-vs-ship. Rocks are binned once.
        /// A writable ship tests its cell and the eight toroidal neighbors. The rock
        /// does not move. Overlap is the yaw-aligned covering box, so a long Titan
        /// does not plow rocks that sit beside the hull. MEGA plows: no bounce, and a
        /// one-tick sweep still counts when the end pose has already cleared the rock.
        /// A killing blow reduces into-rock speed and keeps the path. A surviving rock
        /// stops on the surface and bounces with ship mass against Size × mass-per-size.
        /// Neighbor rocks are applied in canonical XZ order so a multi-rock tick matches
        /// on every peer. Hash-map walk order is not that order.
        /// </summary>
        void SolveNearbyAsteroids(
            ref RockField rocks,
            float mapW,
            float mapH,
            float dt,
            float restitution,
            float massPerSize,
            ComponentLookup<MegaShipState> megas,
            ComponentLookup<ShipMotorConfig> motors,
            ComponentLookup<ShipState> ships,
            ComponentLookup<ShipLoadoutState> loadouts,
            ComponentLookup<ShipTerritoryBoostLatch> territory,
            ComponentLookup<ShipAsteroidContactState> contacts)
        {
            int shipsN = _bodies.Length;
            int rocksN = rocks.Bodies.Length;
            _touchedRock.Clear();
            for (int i = 0; i < shipsN; i++)
                _touchedRock.Add(0);
            if (shipsN == 0 || rocksN == 0)
                return;

            float maxReach = 8f;
            for (int i = 0; i < shipsN; i++)
                maxReach = math.max(maxReach, _bodies[i].Radius);
            maxReach = math.max(maxReach, rocks.MaxRadius());
            float cell = math.max(8f, maxReach);
            int cellsX = math.max(1, (int)math.ceil(mapW / cell));
            int cellsZ = math.max(1, (int)math.ceil(mapH / cell));
            rocks.EnsureBins(cell, cellsX, cellsZ, mapW, mapH);

            for (int i = 0; i < shipsN; i++)
            {
                if (_bodies[i].Write == 0)
                    continue;
                float3 shipPos = _bodies[i].Position + _deltaP[i];
                CellCoords(shipPos, cell, cellsX, cellsZ, mapW, mapH, out int cx, out int cz);
                _asteroidOrder.Clear();
                for (int dz = -1; dz <= 1; dz++)
                {
                    int nz = Mod(cz + dz, cellsZ);
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int key = nz * cellsX + Mod(cx + dx, cellsX);
                        if (!rocks.Bins.TryGetFirstValue(key, out int rockIndex, out var it))
                            continue;
                        do
                        {
                            _asteroidOrder.Add(rockIndex);
                        }
                        while (rocks.Bins.TryGetNextValue(out rockIndex, ref it));
                    }
                }

                SortAsteroidOrder(ref _asteroidOrder, rocks.Bodies);
                for (int n = 0; n < _asteroidOrder.Length; n++)
                {
                    TryAsteroidPair(
                        i, rocks.Bodies[_asteroidOrder[n]], mapW, mapH, dt, restitution, massPerSize,
                        megas, motors, ships, loadouts, territory, contacts);
                }
            }
        }

        /// <summary>
        /// Orders this ship's neighbor rocks by canonical XZ before separation.
        /// Each rock sees the shove the previous rock already wrote, so walk order
        /// is part of the result. Position matches across server and client.
        /// </summary>
        void SortAsteroidOrder(ref NativeList<int> order, NativeList<AsteroidTickBody> rocks)
        {
            for (int i = 1; i < order.Length; i++)
            {
                int index = order[i];
                int j = i - 1;
                while (j >= 0 && AsteroidIsBefore(rocks[index], rocks[order[j]]))
                {
                    order[j + 1] = order[j];
                    j--;
                }

                order[j + 1] = index;
            }
        }

        static bool AsteroidIsBefore(in AsteroidTickBody a, in AsteroidTickBody b)
        {
            const float Epsilon = 0.001f;
            if (a.Position.x < b.Position.x - Epsilon)
                return true;
            if (a.Position.x > b.Position.x + Epsilon)
                return false;
            if (a.Position.z < b.Position.z - Epsilon)
                return true;
            if (a.Position.z > b.Position.z + Epsilon)
                return false;
            if (a.Entity.Index != b.Entity.Index)
                return a.Entity.Index < b.Entity.Index;
            return a.Entity.Version < b.Entity.Version;
        }

        void TryAsteroidPair(
            int shipIndex,
            AsteroidTickBody rock,
            float mapW,
            float mapH,
            float dt,
            float restitution,
            float massPerSize,
            ComponentLookup<MegaShipState> megas,
            ComponentLookup<ShipMotorConfig> motors,
            ComponentLookup<ShipState> ships,
            ComponentLookup<ShipLoadoutState> loadouts,
            ComponentLookup<ShipTerritoryBoostLatch> territory,
            ComponentLookup<ShipAsteroidContactState> contacts)
        {
            ShipTickBody ship = _bodies[shipIndex];
            float3 shipPos = ship.Position + _deltaP[shipIndex];
            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(rock.Position, shipPos, mapW, mapH);
            offset.y = 0f;
            // Broadphase only. The hit itself is the covering box, so a rock beside a
            // long hull (inside the nose-radius circle, outside the collider) is skipped.
            float broad = rock.Radius;
            if (ship.HasHullFootprint != 0)
                broad += math.length(ship.HullHalfExtents);
            else
                broad += ship.Radius;
            float distSq = offset.x * offset.x + offset.z * offset.z;
            bool mega = MegaShipCatalog.PlowsAsteroids
                        && megas.HasComponent(ship.Entity)
                        && megas[ship.Entity].IsMega;
            bool endNear = broad > 0f && distSq < broad * broad;
            // A fast step can clear a rock before the end pose. The sweep still counts
            // so a regular hull stops on the surface instead of tunneling.
            if (!endNear &&
                !SegmentPassesNear(ship.PrePosition, shipPos, rock.Position, broad, mapW, mapH))
                return;

            // This rock's resistance was already taken on an earlier tick. The server
            // destroys it in that ram. The client copy lives until HitRpc, so a second
            // bleed here is the jerk back onto the server velocity.
            if (_clientBreaksActive && ClientRockBrokenOnEarlierTick(rock.Entity))
                return;

            float3 vel = ship.Velocity + _deltaV[shipIndex];
            vel.y = 0f;

            if (!mega)
            {
                var footprint = new GemCollectMath.HullCollectFootprint
                {
                    HalfExtents = ship.HullHalfExtents,
                    Bevel = ship.HullBevel,
                    LocalCenter = ship.HullLocalCenter,
                };
                bool wasInContact = contacts.HasComponent(ship.Entity)
                                    && contacts[ship.Entity].InContact != 0;
                float damage = AsteroidImpactDamage(
                    ship.Entity, math.length(vel), motors, ships, loadouts, territory);
                float rockMass = ShipCollisionImpulseLogic.ComputeAsteroidCollisionMass(rock.Size, massPerSize);
                ShipCollisionImpulseLogic.AsteroidContactResult resolved =
                    ShipCollisionImpulseLogic.ResolveAsteroidContact(
                        vel, ship.PrePosition, shipPos, rock.Position, rock.Radius, ship.Radius,
                        ship.HasHullFootprint != 0, footprint, ship.Rotation,
                        ship.Mass, rockMass, restitution, damage, rock.Health,
                        !wasInContact,
                        ShipRammingCollisionDamageSystem.ImpactMinClosingSpeed,
                        mapW, mapH, dt);
                if (!resolved.Hit)
                    return;

                // A remote punch-through that has not cleared the rock yet must not reflect.
                // Predicted hulls clear this flag in the friction pass; remotes do not.
                if (ship.Remote != 0
                    && contacts.HasComponent(ship.Entity)
                    && contacts[ship.Entity].PunchThrough != 0)
                {
                    _touchedRock[shipIndex] = 1;
                    return;
                }

                _deltaV[shipIndex] += resolved.Velocity - vel;
                if (resolved.PunchThrough)
                {
                    if (contacts.HasComponent(ship.Entity))
                    {
                        ShipAsteroidContactState contact = contacts[ship.Entity];
                        contact.PunchThrough = 1;
                        contacts[ship.Entity] = contact;
                    }

                    // The server ram measures speed after this bleed. Consume the rock on the
                    // client only when that slower hit still destroys it, so the one
                    // health/damage slowdown is the whole resistance on both sides.
                    if (_clientBreaksActive
                        && TryAsteroidOverkill(
                            ship.Entity, rock.Health, math.length(resolved.Velocity),
                            motors, ships, loadouts, territory, out _))
                        NoteClientAsteroidBreak(rock.Entity, _simTick);
                }
                else
                {
                    _deltaP[shipIndex] += resolved.DeltaPosition;
                }

                _touchedRock[shipIndex] = 1;
                _asteroidContacts.Add(new ShipTickAsteroidContactElement
                {
                    Ship = ship.Entity,
                    Asteroid = rock.Entity,
                    NormalShipFromOther = resolved.NormalShipFromRock,
                    ClosingSpeed = resolved.ClosingSpeed,
                });
                return;
            }

            float3 normal;
            bool sweptOnly = false;
            if (ship.HasHullFootprint != 0)
            {
                var footprint = new GemCollectMath.HullCollectFootprint
                {
                    HalfExtents = ship.HullHalfExtents,
                    Bevel = ship.HullBevel,
                    LocalCenter = ship.HullLocalCenter,
                };
                if (!GemCollectMath.TryCircleOverlapsHull(
                        rock.Position, rock.Radius, shipPos, ship.Rotation, footprint,
                        mapW, mapH, out normal, out _))
                {
                    if (!GemCollectMath.HullReachesGem(
                            rock.Position, shipPos, ship.PrePosition, ship.Rotation, footprint,
                            rock.Radius, mapW, mapH))
                        return;
                    sweptOnly = true;
                    normal = new float3(0f, 0f, 1f);
                }
            }
            else
            {
                float dist = math.sqrt(math.max(distSq, 0f));
                float reach = ship.Radius + rock.Radius;
                if (dist >= reach)
                {
                    if (!GemCollectMath.SegmentReachesPoint(
                            rock.Position, ship.PrePosition, shipPos, reach, mapW, mapH))
                        return;
                    sweptOnly = true;
                    normal = new float3(0f, 0f, 1f);
                }
                else
                {
                    normal = dist > 1e-4f ? offset / dist : new float3(1f, 0f, 0f);
                }
            }

            if (sweptOnly)
            {
                float3 approachDir = vel;
                approachDir.y = 0f;
                if (math.lengthsq(approachDir) < 1e-8f)
                    return;
                normal = -math.normalize(approachDir);
            }

            // A remote punch-through that has not cleared the rock yet must not reflect.
            if (ship.Remote != 0
                && contacts.HasComponent(ship.Entity)
                && contacts[ship.Entity].PunchThrough != 0)
            {
                _touchedRock[shipIndex] = 1;
                return;
            }

            float closing = math.max(0f, -math.dot(vel, normal));
            // Once the center is past the rock the normal points along the velocity and
            // closing reads 0. Ram still needs the ship's own speed or the pass is a miss.
            if (closing < ShipRammingCollisionDamageSystem.ImpactMinClosingSpeed)
            {
                float speed = math.length(new float2(vel.x, vel.z));
                if (speed >= ShipRammingCollisionDamageSystem.ImpactMinClosingSpeed)
                    closing = speed;
            }

            _touchedRock[shipIndex] = 1;
            _asteroidContacts.Add(new ShipTickAsteroidContactElement
            {
                Ship = ship.Entity,
                Asteroid = rock.Entity,
                NormalShipFromOther = normal,
                ClosingSpeed = closing,
            });
        }

        /// <summary>
        /// True when <paramref name="point"/> comes within <paramref name="reach"/> of the
        /// segment from <paramref name="from"/> to <paramref name="to"/> on the torus.
        /// Used so a Titan that has already cleared a rock still counts the pass.
        /// </summary>
        static bool SegmentPassesNear(
            float3 from,
            float3 to,
            float3 point,
            float reach,
            float mapW,
            float mapH)
        {
            if (reach <= 0f)
                return false;
            float3 seg = ToroidalMapEcs.ShortestOffsetXZ(from, to, mapW, mapH);
            seg.y = 0f;
            float3 toPoint = ToroidalMapEcs.ShortestOffsetXZ(from, point, mapW, mapH);
            toPoint.y = 0f;
            float segLenSq = math.lengthsq(seg);
            float t = segLenSq > 1e-8f ? math.saturate(math.dot(toPoint, seg) / segLenSq) : 0f;
            float3 miss = toPoint - seg * t;
            return math.lengthsq(miss) < reach * reach;
        }

        /// <summary>
        /// Drops break records when prediction rewinds, and forgets rocks that despawned.
        /// A rewind must replay the killing tick; records from the discarded future would
        /// skip that blow.
        /// </summary>
        void TrackClientAsteroidBreaks(EntityManager em, uint simTick)
        {
            if (_hasPredictTick)
            {
                int since = new NetworkTick(simTick).TicksSince(new NetworkTick(_lastPredictTick));
                if (since < 0)
                    _clientBrokenRocks.Clear();
            }

            _lastPredictTick = simTick;
            _hasPredictTick = true;
            if (_clientBrokenRocks.Count == 0)
                return;

            _clientBrokenDrop.Clear();
            foreach (var kv in _clientBrokenRocks)
            {
                if (!em.Exists(kv.Key))
                    _clientBrokenDrop.Add(kv.Key);
            }

            for (int i = 0; i < _clientBrokenDrop.Length; i++)
                _clientBrokenRocks.Remove(_clientBrokenDrop[i]);
        }

        /// <summary>True when this rock's killing ram was already applied on an earlier tick.</summary>
        bool ClientRockBrokenOnEarlierTick(Entity rock)
        {
            if (!_clientBrokenRocks.TryGetValue(rock, out uint brokenTick))
                return false;
            return new NetworkTick(_simTick).TicksSince(new NetworkTick(brokenTick)) > 0;
        }

        /// <summary>Remembers the earliest tick that bled this rock. A later replay keeps that tick.</summary>
        void NoteClientAsteroidBreak(Entity rock, uint tick)
        {
            if (_clientBrokenRocks.TryGetValue(rock, out uint existing)
                && new NetworkTick(tick).TicksSince(new NetworkTick(existing)) >= 0)
                return;

            if (_clientBrokenRocks.Count + 1 > _clientBrokenRocks.Capacity)
            {
                var grown = new NativeHashMap<Entity, uint>(
                    math.max(8, _clientBrokenRocks.Capacity * 2), Allocator.Persistent);
                foreach (var kv in _clientBrokenRocks)
                    grown.TryAdd(kv.Key, kv.Value);
                _clientBrokenRocks.Dispose();
                _clientBrokenRocks = grown;
            }

            _clientBrokenRocks[rock] = tick;
        }

        /// <summary>
        /// Ram damage this hull would deal at <paramref name="currentSpeed"/>.
        /// Zero when the motor or ship state is missing. Used both to decide a
        /// punch-through and to scale how hard a surviving rock yields.
        /// </summary>
        static float AsteroidImpactDamage(
            Entity ship,
            float currentSpeed,
            ComponentLookup<ShipMotorConfig> motors,
            ComponentLookup<ShipState> ships,
            ComponentLookup<ShipLoadoutState> loadouts,
            ComponentLookup<ShipTerritoryBoostLatch> territory)
        {
            if (!motors.HasComponent(ship) || !ships.HasComponent(ship))
                return 0f;

            float bankMul = 1f;
            if (loadouts.HasComponent(ship))
            {
                int bank = BulletBankFireResolve.ResolveFireBankIndex(loadouts[ship]);
                bankMul = BulletBankCombatLogic.GetRammingPowerMultiplier(bank);
            }

            float territoryMult = 1f;
            if (territory.HasComponent(ship) && territory[ship].LatchedMult > 1f)
                territoryMult = territory[ship].LatchedMult;

            return ShipRammingCollisionDamageSystem.ComputeAsteroidImpactDamage(
                ships[ship], motors[ship], currentSpeed, territoryMult, bankMul);
        }

        /// <summary>
        /// True when this first contact's ram damage exceeds the rock's health.
        /// Later ticks of the same push bounce instead, matching the old contact-enter rule.
        /// </summary>
        static bool TryAsteroidOverkill(
            Entity ship,
            float asteroidHealth,
            float currentSpeed,
            ComponentLookup<ShipMotorConfig> motors,
            ComponentLookup<ShipState> ships,
            ComponentLookup<ShipLoadoutState> loadouts,
            ComponentLookup<ShipTerritoryBoostLatch> territory,
            out float speedReduction)
        {
            speedReduction = 0f;
            float damage = AsteroidImpactDamage(
                ship, currentSpeed, motors, ships, loadouts, territory);
            if (!(damage > 0.01f) || !(asteroidHealth < damage))
                return false;

            speedReduction = asteroidHealth / damage;
            return true;
        }

        static void CellCoords(
            float3 position,
            float cell,
            int cellsX,
            int cellsZ,
            float mapW,
            float mapH,
            out int cx,
            out int cz)
        {
            cx = Mod((int)math.floor((position.x + mapW * 0.5f) / cell), cellsX);
            cz = Mod((int)math.floor((position.z + mapH * 0.5f) / cell), cellsZ);
        }

        static int Mod(int value, int modulus)
        {
            int remainder = value % modulus;
            return remainder < 0 ? remainder + modulus : remainder;
        }

        static void AddBody(
            ref NativeList<ShipTickBody> bodies,
            Entity entity,
            in LocalTransform transform,
            ComponentLookup<ShipKinematics> kinematics,
            ComponentLookup<ShipMotorConfig> motors,
            ComponentLookup<ShipState> ships,
            ComponentLookup<ShipPlanarHullRadius> radii,
            ComponentLookup<PhysicsCollider> colliders,
            ComponentLookup<ShipHullColliderState> hulls,
            int networkId,
            ShipCargoMobilitySettings mobility,
            bool write,
            bool integrate,
            float dt,
            float mapW,
            float mapH,
            float3 integratedVelocity = default,
            bool remote = false,
            bool usePose = false,
            float3 posePosition = default,
            float3 poseVelocity = default)
        {
            float3 velocity = integratedVelocity;
            velocity.y = 0f;
            if (usePose)
            {
                velocity = poseVelocity;
                velocity.y = 0f;
            }
            else if (!integrate)
            {
                velocity = float3.zero;
                if (kinematics.HasComponent(entity))
                {
                    velocity = kinematics[entity].Velocity;
                    velocity.y = 0f;
                }
            }

            float3 start = usePose ? posePosition : transform.Position;
            start.y = 0f;
            float3 position = start;
            if (usePose)
            {
                // The remote motor already stepped this tick. The start pose is one
                // step back so a center that crossed still bounces on the way in.
                start = ToroidalMapEcs.Wrap(posePosition - velocity * dt, mapW, mapH);
                position = posePosition;
                position.y = 0f;
            }
            else if (integrate)
            {
                position += velocity * dt;
                position.y = 0f;
                position = ToroidalMapEcs.Wrap(position, mapW, mapH);
            }

            ReadHullFootprint(
                entity, transform.Scale, hulls,
                out float2 halfExtents, out float bevel, out float2 localCenter);
            bodies.Add(new ShipTickBody
            {
                Entity = entity,
                Position = position,
                PrePosition = start,
                Velocity = velocity,
                Rotation = transform.Rotation,
                Mass = CollisionMass(entity, motors, ships, mobility),
                Radius = HullRadius(entity, transform.Scale, radii, colliders),
                HullHalfExtents = halfExtents,
                HullBevel = bevel,
                HullLocalCenter = localCenter,
                NetworkId = networkId,
                Write = write ? (byte)1 : (byte)0,
                Remote = remote ? (byte)1 : (byte)0,
                HasHullFootprint = halfExtents.x > 0.05f && halfExtents.y > 0.05f ? (byte)1 : (byte)0,
            });
        }

        /// <summary>
        /// World XZ covering box from the last hull bake. Extents are presentation
        /// space × <paramref name="scale"/>, same bevel as the physics box. Empty
        /// when the bake has not run yet — callers then use the planar circle.
        /// </summary>
        static void ReadHullFootprint(
            Entity entity,
            float scale,
            ComponentLookup<ShipHullColliderState> hulls,
            out float2 halfExtents,
            out float bevel,
            out float2 localCenter)
        {
            halfExtents = float2.zero;
            bevel = 0f;
            localCenter = float2.zero;
            if (!hulls.HasComponent(entity))
                return;
            ShipHullColliderState hull = hulls[entity];
            if (!GemCollectMath.TryMakeHullFootprint(
                    hull.AppliedCoveringExtentX,
                    hull.AppliedCoveringExtentY,
                    hull.AppliedCoveringExtentZ,
                    hull.AppliedCoveringCenterX,
                    hull.AppliedCoveringCenterZ,
                    scale,
                    ShipHullColliderLogic.CoveringBoxBevelFraction,
                    out GemCollectMath.HullCollectFootprint footprint))
                return;

            halfExtents = footprint.HalfExtents;
            bevel = footprint.Bevel;
            localCenter = footprint.LocalCenter;
        }

        /// <summary>
        /// Mass for this tick's bounce. Same total the speed tax uses: hull reference
        /// times the cargo weight per component size, plus gems and people. The ramming
        /// figure (linear HP bulk and a 2.5× gem scale) made a loaded hull so heavy
        /// that it stopped bouncing off ships and smaller rocks. Titans still floor
        /// at the catalog hull mass; their cruise stays untaxed.
        /// </summary>
        static float CollisionMass(
            Entity entity,
            ComponentLookup<ShipMotorConfig> motors,
            ComponentLookup<ShipState> ships,
            ShipCargoMobilitySettings mobility)
        {
            if (!motors.HasComponent(entity) || !ships.HasComponent(entity) || mobility == null)
                return ShipCollisionImpulseLogic.MinCollisionMass;

            ShipMotorConfig motor = motors[entity];
            ShipState ship = ships[entity];
            float baseMass = motor.Mass > 0f ? motor.Mass : ShipMassLogic.DefaultBaseMass;
            float componentSize = motor.HullMassReference > 0f
                ? motor.HullMassReference
                : math.max(ShipMassLogic.MinMass, baseMass * ShipMassLogic.HullMassScale);
            float mass = ShipMobilityResolution.ComputeTotalMassBurst(
                ship.CurrentGems,
                ship.CurrentPeople,
                componentSize,
                mobility.massPerGem,
                mobility.massPerPerson,
                mobility.massPerComponentSize);
            if (motor.SkipMassTax != 0)
                mass = math.max(mass, MegaShipCatalog.MinHullCollisionMass);
            return math.max(ShipCollisionImpulseLogic.MinCollisionMass, mass);
        }

        static GemCollectMath.HullCollectFootprint FootprintOf(in ShipTickBody body)
        {
            return new GemCollectMath.HullCollectFootprint
            {
                HalfExtents = body.HullHalfExtents,
                Bevel = body.HullBevel,
                LocalCenter = body.HullLocalCenter,
            };
        }

        static float HullRadius(
            Entity entity,
            float scale,
            ComponentLookup<ShipPlanarHullRadius> radii,
            ComponentLookup<PhysicsCollider> colliders)
        {
            if (radii.HasComponent(entity) && radii[entity].Unscaled >= 0.05f)
                return radii[entity].Unscaled * math.max(0.01f, scale);
            if (colliders.HasComponent(entity))
                return ShipToroidalWorldCollisionLogic.GetShipCollisionRadiusWorld(colliders[entity], scale);
            return math.max(0.5f, scale);
        }

        static void SortByNetworkId(NativeList<ShipTickBody> bodies)
        {
            for (int i = 1; i < bodies.Length; i++)
            {
                ShipTickBody key = bodies[i];
                int j = i - 1;
                while (j >= 0 && Compare(bodies[j], key) > 0)
                {
                    bodies[j + 1] = bodies[j];
                    j--;
                }

                bodies[j + 1] = key;
            }
        }

        static int Compare(in ShipTickBody a, in ShipTickBody b)
        {
            if (a.NetworkId != b.NetworkId)
                return a.NetworkId < b.NetworkId ? -1 : 1;
            if (a.Entity.Index != b.Entity.Index)
                return a.Entity.Index < b.Entity.Index ? -1 : 1;
            return 0;
        }

        /// <summary>
        /// Planet and moon circles for remote hulls. Unity Physics does not move those
        /// kinematic ghosts, so the same wall reflect the predicted hull gets from the
        /// contact stream is applied here. Map size is the caller's resolved torus.
        /// </summary>
        /// <param name="state">Required so this helper's planet query can complete its dependency.</param>
        void SolveRemoteWorldWalls(
            ref SystemState state,
            float mapW,
            float mapH,
            float restitution,
            double elapsed,
            ComponentLookup<ShipState> ships)
        {
            _ = state.EntityManager;
            bool anyRemote = false;
            for (int i = 0; i < _bodies.Length; i++)
            {
                if (_bodies[i].Remote != 0 && _bodies[i].Write != 0)
                {
                    anyRemote = true;
                    break;
                }
            }

            if (!anyRemote)
                return;

            _walls.Clear();
            foreach (var (planet, transform, moon) in SystemAPI
                         .Query<RefRO<PlanetState>, RefRO<LocalTransform>, RefRO<PlanetGemMoonState>>()
                         .WithAll<PlanetTag>())
            {
                float planetSize = math.max(0.25f, transform.ValueRO.Scale);
                bool home = planet.ValueRO.IsHomePlanet;
                float3 planetPos = transform.ValueRO.Position;
                _walls.Add(new WorldWallBody
                {
                    Position = planetPos,
                    BodyRadius = BodyCollisionMath.GetPlanetBodyRadiusWorld(planetSize),
                    ShieldRadius = 0f,
                    Owner = TeamId.None,
                });

                float shield = moon.ValueRO.CurrentShield > 0.001f
                    ? PlanetGemMoonMath.GetMoonShieldOuterRadiusWorld(planetSize, home)
                    : 0f;
                _walls.Add(new WorldWallBody
                {
                    Position = planetPos + PlanetGemMoonMath.GetMoonOrbitOffset(
                        planetSize,
                        planet.ValueRO.PlanetLevel,
                        home,
                        planet.ValueRO.PlanetId,
                        elapsed),
                    BodyRadius = PlanetGemMoonMath.GetMoonBodyRadiusWorld(planetSize, home),
                    ShieldRadius = shield,
                    Owner = planet.ValueRO.Ownership,
                });
            }

            for (int i = 0; i < _bodies.Length; i++)
            {
                if (_bodies[i].Remote == 0 || _bodies[i].Write == 0)
                    continue;

                TeamId team = ships.HasComponent(_bodies[i].Entity)
                    ? ships[_bodies[i].Entity].Team
                    : TeamId.None;
                for (int w = 0; w < _walls.Length; w++)
                    TryWorldWall(i, _walls[w], team, mapW, mapH, restitution);
            }
        }

        void TryWorldWall(
            int shipIndex,
            in WorldWallBody wall,
            TeamId team,
            float mapW,
            float mapH,
            float restitution)
        {
            bool hostileShield = wall.ShieldRadius > wall.BodyRadius
                                 && wall.Owner != TeamId.None
                                 && wall.Owner != team;
            float radius = hostileShield ? wall.ShieldRadius : wall.BodyRadius;
            float3 shipPos = _bodies[shipIndex].Position + _deltaP[shipIndex];
            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(wall.Position, shipPos, mapW, mapH);
            offset.y = 0f;
            float reach = _bodies[shipIndex].Radius + radius;
            float distSq = offset.x * offset.x + offset.z * offset.z;
            if (distSq >= reach * reach || reach <= 0f)
                return;

            float dist = math.sqrt(distSq);
            float3 normal = dist > 1e-4f ? offset / dist : new float3(1f, 0f, 0f);
            float3 vel = _bodies[shipIndex].Velocity + _deltaV[shipIndex];
            vel.y = 0f;
            float3 bounced = vel;
            float bounceScale = ShipCollisionImpulseLogic.WallBounceScale(-math.dot(vel, normal));
            if (ShipCollisionImpulseLogic.ApplyInfiniteMassWallImpulse(
                    ref bounced, normal, restitution * bounceScale))
                _deltaV[shipIndex] += bounced - vel;
            float depth = math.max(0f, reach - dist)
                          + ShipCollisionImpulseLogic.ShipShipDepenetrationSkin * bounceScale;
            depth = math.min(depth, ShipCollisionImpulseLogic.ShipShipTickMaxSeparation);
            _deltaP[shipIndex] += normal * depth;
        }

        /// <summary>
        /// Remotes are not in the Simulate friction pass, so the next motor step would
        /// never see the rock normal. Punch-through stays clear of that stick until the
        /// hull leaves the rock.
        /// </summary>
        void PublishRemoteAsteroidContact(
            int shipIndex,
            Entity ship,
            ComponentLookup<ShipAsteroidContactState> contacts)
        {
            if (!contacts.HasComponent(ship))
                return;

            ShipAsteroidContactState contact = contacts[ship];
            bool touched = shipIndex < _touchedRock.Length && _touchedRock[shipIndex] != 0;
            if (!touched)
            {
                contacts[ship] = default;
                return;
            }

            if (contact.PunchThrough != 0)
            {
                contact.InContact = 0;
                contacts[ship] = contact;
                return;
            }

            float3 normal = new float3(0f, 0f, 1f);
            for (int c = _asteroidContacts.Length - 1; c >= 0; c--)
            {
                if (_asteroidContacts[c].Ship != ship)
                    continue;
                normal = _asteroidContacts[c].NormalShipFromOther;
                break;
            }

            normal.y = 0f;
            contact.InContact = 1;
            contact.OutwardNormal = math.lengthsq(normal) > 1e-8f ? math.normalize(normal) : new float3(0f, 0f, 1f);
            contacts[ship] = contact;
        }

        /// <summary>
        /// Pose a remote hull had at the start of <paramref name="tick"/>, before that
        /// tick's bounce. History keeps the post-bounce pose, so this steps forward one
        /// tick from the previous slot. Map size is the caller's resolved torus.
        /// The heading is the one that tick's solve used. The live heading may already
        /// hold the twist from this same hit, and replaying with it bounces the local
        /// ship off a different surface.
        /// </summary>
        static bool TryReplayRemotePose(
            BufferLookup<ShipRemoteMotorHistoryElement> historyLookup,
            Entity entity,
            uint tick,
            float dt,
            float mapW,
            float mapH,
            ref float3 position,
            ref float3 velocity,
            ref quaternion rotation)
        {
            if (tick == 0 || dt <= 0f || !historyLookup.HasBuffer(entity))
                return false;

            DynamicBuffer<ShipRemoteMotorHistoryElement> history = historyLookup[entity];
            int capacity = ShipRemoteMotorHistoryElement.Capacity;
            if (history.Length != capacity)
                return false;

            uint prev = tick - 1;
            ShipRemoteMotorHistoryElement entry = history[(int)(prev % (uint)capacity)];
            if (entry.Valid == 0 || entry.Tick != prev)
                return false;

            velocity = new float3(entry.VX, 0f, entry.VZ);
            position = new float3(entry.X, 0f, entry.Z) + velocity * dt;
            position.y = 0f;
            position = ToroidalMapEcs.Wrap(position, mapW, mapH);

            // No slot for this tick yet means the motor has not stepped it. Hold the last heading.
            ShipRemoteMotorHistoryElement current = history[(int)(tick % (uint)capacity)];
            bool hasTick = current.Valid != 0 && current.Tick == tick;
            rotation = quaternion.RotateY(hasTick ? current.ContactYaw : entry.Yaw);
            return true;
        }

        /// <summary>
        /// Rewrites the history slot for this integrated tick so the next flight sample
        /// scores the bounced pose, not the pose from before the wall.
        /// </summary>
        static void PatchRemoteHistory(DynamicBuffer<ShipRemoteMotorHistoryElement> history, in ShipRemoteMotorState motor)
        {
            int capacity = ShipRemoteMotorHistoryElement.Capacity;
            if (history.Length != capacity)
                return;

            int slot = (int)(motor.IntegratedTick % (uint)capacity);
            ShipRemoteMotorHistoryElement entry = history[slot];
            if (entry.Valid == 0 || entry.Tick != motor.IntegratedTick)
                return;

            entry.X = motor.Position.x;
            entry.Z = motor.Position.z;
            // ContactYaw stays: rollback replays the hit with the heading from before the twist.
            entry.Yaw = ShipRemoteFlightSample.YawFromRotation(motor.Rotation);
            entry.VX = motor.Velocity.x;
            entry.VZ = motor.Velocity.z;
            // This slot's pose is the bounce, not the cruise step that arrived here.
            entry.AppliedX = 0f;
            entry.AppliedZ = 0f;
            entry.AppliedYaw = 0f;
            entry.AppliedVX = 0f;
            entry.AppliedVZ = 0f;
            history[slot] = entry;
        }

        struct ShipTickBody
        {
            public Entity Entity;
            public float3 Position;
            /// <summary>Pose at the start of this tick, before <see cref="Position"/>.</summary>
            public float3 PrePosition;
            public float3 Velocity;
            /// <summary>Yaw of the covering box. Asteroid tests use this, not a circle.</summary>
            public quaternion Rotation;
            public float Mass;
            /// <summary>Planar circle used when the covering box is not baked yet.</summary>
            public float Radius;
            /// <summary>World XZ half extents of the covering collider. X is right, Y is forward.</summary>
            public float2 HullHalfExtents;
            public float HullBevel;
            public float2 HullLocalCenter;
            public int NetworkId;
            public byte Write;
            /// <summary>1 for a client remote motor hull. 0 for a predicted or server hull.</summary>
            public byte Remote;
            /// <summary>1 when <see cref="HullHalfExtents"/> is the baked covering box.</summary>
            public byte HasHullFootprint;
            /// <summary>Contact replay only: 1-based index into the replayed hulls. 0 for any other body.</summary>
            public int Replay;
        }

        struct AsteroidTickBody
        {
            public Entity Entity;
            public float3 Position;
            public float Radius;
            public float Health;
            public float Size;
        }

        /// <summary>
        /// Rocks plus the cell bins that index them. The bins are rebuilt only after a rock's
        /// place or radius changed, or the grid did.
        /// </summary>
        struct RockField
        {
            public NativeList<AsteroidTickBody> Bodies;
            public NativeParallelMultiHashMap<int, int> Bins;
            float _maxRadius;
            float _cell;
            float _mapW;
            float _mapH;
            bool _binned;
            bool _measured;

            public static RockField Create(int capacity)
            {
                return new RockField
                {
                    Bodies = new NativeList<AsteroidTickBody>(capacity, Allocator.Persistent),
                    Bins = new NativeParallelMultiHashMap<int, int>(capacity, Allocator.Persistent),
                };
            }

            public void Dispose()
            {
                if (Bodies.IsCreated)
                    Bodies.Dispose();
                if (Bins.IsCreated)
                    Bins.Dispose();
            }

            /// <summary>Writes entry <paramref name="index"/>, which is at most one past the end.</summary>
            public void Set(int index, in AsteroidTickBody rock)
            {
                if (index == Bodies.Length)
                {
                    Bodies.Add(rock);
                    MarkMoved();
                    return;
                }

                AsteroidTickBody old = Bodies[index];
                if (!old.Position.Equals(rock.Position) || old.Radius != rock.Radius)
                    MarkMoved();
                Bodies[index] = rock;
            }

            /// <summary>Drops entries left over from a longer gather.</summary>
            public void Trim(int count)
            {
                if (count == Bodies.Length)
                    return;
                Bodies.ResizeUninitialized(count);
                MarkMoved();
            }

            void MarkMoved()
            {
                _binned = false;
                _measured = false;
            }

            public float MaxRadius()
            {
                if (_measured)
                    return _maxRadius;
                _maxRadius = 0f;
                for (int i = 0; i < Bodies.Length; i++)
                    _maxRadius = math.max(_maxRadius, Bodies[i].Radius);
                _measured = true;
                return _maxRadius;
            }

            public void EnsureBins(float cell, int cellsX, int cellsZ, float mapW, float mapH)
            {
                if (_binned && _cell == cell && _mapW == mapW && _mapH == mapH)
                    return;

                int count = Bodies.Length;
                Bins.Clear();
                if (count > Bins.Capacity)
                    Bins.Capacity = count * 2;
                for (int i = 0; i < count; i++)
                {
                    CellCoords(Bodies[i].Position, cell, cellsX, cellsZ, mapW, mapH, out int cx, out int cz);
                    Bins.Add(cz * cellsX + cx, i);
                }

                _cell = cell;
                _mapW = mapW;
                _mapH = mapH;
                _binned = true;
            }
        }

        struct WorldWallBody
        {
            public float3 Position;
            public float BodyRadius;
            public float ShieldRadius;
            public TeamId Owner;
        }
    }

    /// <summary>Singleton for the per-tick hold and ship-ship overlap buffers.</summary>
    public struct ShipTickMotionTag : IComponentData
    {
    }

    /// <summary>
    /// Velocity the tick wrote. The solver step sees zero so it does not integrate
    /// the hull a second time. Restored before world bounce.
    /// </summary>
    public struct ShipTickHoldElement : IBufferElementData
    {
        public Entity Ship;
        public float3 Linear;
    }

    /// <summary>
    /// One analytic ship-vs-ship overlap this tick. The server copies these into the
    /// physics contact queue so ram damage still sees the hit after ship pairs leave the solver.
    /// </summary>
    public struct ShipTickOverlapElement : IBufferElementData
    {
        public Entity Ship;
        public Entity Other;
        public float3 NormalShipFromOther;
        public float ClosingSpeed;
    }

    /// <summary>
    /// One analytic ship-vs-asteroid overlap this tick. Replaces the PhysX asteroid
    /// event so ram, friction, and plow see the covering-box pair the kinematic tick bounced.
    /// </summary>
    public struct ShipTickAsteroidContactElement : IBufferElementData
    {
        public Entity Ship;
        public Entity Asteroid;
        public float3 NormalShipFromOther;
        public float ClosingSpeed;
    }

    /// <summary>
    /// Pose the kinematic tick wrote for a ship that touched a rock. Physics must not
    /// replace it — that replacement was the snapshot the client snapped back to.
    /// </summary>
    public struct ShipTickAsteroidPoseElement : IBufferElementData
    {
        public Entity Ship;
        public float3 Position;
        public quaternion Rotation;
    }

    /// <summary>
    /// After the pre-collision snapshot, zeroes parked ship velocity so Unity Physics
    /// does not move the hull. World contacts still generate events.
    /// </summary>
    [UpdateInGroup(typeof(PhysicsSystemGroup))]
    [UpdateAfter(typeof(ShipPreCollisionVelocitySnapshotSystem))]
    [UpdateBefore(typeof(PhysicsSimulationGroup))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation)]
    public partial struct ShipTickSolverParkSystem : ISystem
    {
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipTickMotionTag>();
        }

        public void OnUpdate(ref SystemState state)
        {
            // Velocity stays on ShipKinematics. Zeroing PhysicsVelocity here used to be
            // exported back by Unity Physics and the motor started every tick from zero.
        }
    }

    /// <summary>
    /// Puts the tick velocity back before asteroid, planet, and moon bounce read it.
    /// </summary>
    [UpdateInGroup(typeof(AfterPhysicsSystemGroup), OrderFirst = true)]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation)]
    public partial struct ShipTickSolverRestoreSystem : ISystem
    {
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipTickMotionTag>();
        }

        public void OnUpdate(ref SystemState state)
        {
            // Do not copy the hold back onto PhysicsVelocity. ExportPhysicsWorld would
            // either wipe it or leave it for the solver to integrate a second time.
        }
    }

    /// <summary>
    /// After physics, put asteroid-touching hulls back on the pose the kinematic tick wrote.
    /// A PhysX depenetration must not become the ghost snapshot.
    /// </summary>
    [UpdateInGroup(typeof(AfterPhysicsSystemGroup), OrderFirst = true)]
    [UpdateBefore(typeof(ShipCollisionBounceSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation)]
    public partial struct ShipTickAsteroidPoseLockSystem : ISystem
    {
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipTickMotionTag>();
        }

        public void OnUpdate(ref SystemState state)
        {
            if (state.World.IsClient() && ClientJoinSettleCache.ShouldSkipShipSimulation)
                return;
            if (!SystemAPI.TryGetSingletonBuffer<ShipTickAsteroidPoseElement>(out var poses) || poses.Length == 0)
                return;

            // OrderFirst in AfterPhysics, before ShipPhysicsContactCollectSystem syncs the step.
            // ExportDynamicBodiesJob is still the registered writer of LocalTransform. A live
            // match fills this buffer as soon as a hull touches a rock; reading it on the main
            // thread without completing that job aborts client prediction.
            state.Dependency.Complete();
            state.EntityManager.CompleteDependencyBeforeRW<LocalTransform>();

            var transforms = SystemAPI.GetComponentLookup<LocalTransform>(false);
            for (int i = 0; i < poses.Length; i++)
            {
                ShipTickAsteroidPoseElement pose = poses[i];
                if (!transforms.HasComponent(pose.Ship))
                    continue;
                LocalTransform lt = transforms[pose.Ship];
                lt.Position = pose.Position;
                lt.Rotation = pose.Rotation;
                transforms[pose.Ship] = lt;
            }
        }
    }

    /// <summary>
    /// While the kinematic sweep is off, physics contact events stay in the buffer
    /// so ramming and rock bounce read the solver pairs. The sweep's copies are
    /// added only when that sweep is running.
    /// </summary>
    [UpdateInGroup(typeof(AfterPhysicsSystemGroup))]
    [UpdateAfter(typeof(ShipPhysicsContactCollectSystem))]
    [UpdateBefore(typeof(ShipRamPhysicsContactCollectSystem))]
    [UpdateBefore(typeof(ShipCollisionBounceSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation)]
    public partial struct ShipTickOverlapPublishSystem : ISystem
    {
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipTickMotionTag>();
            state.RequireForUpdate<ShipPhysicsContactQueueTag>();
        }

        public void OnUpdate(ref SystemState state)
        {
            if (state.World.IsClient() && ClientJoinSettleCache.ShouldSkipShipSimulation)
                return;
            if (!SystemAPI.TryGetSingletonBuffer<ShipPhysicsContactElement>(out var pairs))
                return;

            // Physics asteroid events stay. The kinematic tick no longer replaces them.
            if (!ShipDeterministicTickSystem.PhysicsOwnsHullMotion)
            {
                for (int i = pairs.Length - 1; i >= 0; i--)
                {
                    if (pairs[i].Kind == ShipPhysicsContactKind.Asteroid)
                        pairs.RemoveAt(i);
                }
            }

            if (!state.World.IsClient()
                && SystemAPI.TryGetSingletonBuffer<ShipTickOverlapElement>(out var overlaps))
            {
                for (int i = 0; i < overlaps.Length; i++)
                {
                    ShipTickOverlapElement overlap = overlaps[i];
                    pairs.Add(new ShipPhysicsContactElement
                    {
                        Ship = overlap.Ship,
                        Other = overlap.Other,
                        NormalShipFromOther = overlap.NormalShipFromOther,
                        ClosingSpeed = overlap.ClosingSpeed,
                        Kind = ShipPhysicsContactKind.Ship,
                    });
                }
            }

            if (!SystemAPI.TryGetSingletonBuffer<ShipTickAsteroidContactElement>(out var asteroidContacts))
                return;

            for (int i = 0; i < asteroidContacts.Length; i++)
            {
                ShipTickAsteroidContactElement contact = asteroidContacts[i];
                pairs.Add(new ShipPhysicsContactElement
                {
                    Ship = contact.Ship,
                    Other = contact.Asteroid,
                    NormalShipFromOther = contact.NormalShipFromOther,
                    ClosingSpeed = contact.ClosingSpeed,
                    Kind = ShipPhysicsContactKind.Asteroid,
                });
            }
        }
    }
}
