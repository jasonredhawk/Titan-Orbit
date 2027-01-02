using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Shared;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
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
        /// <summary>Each hull's turn while the solve runs.</summary>
        NativeList<ShipCollisionImpulseLogic.TurnBody> _turns;
        /// <summary>Velocity each hull's contacts gained from turning this tick.</summary>
        NativeList<float3> _turnV;
        NativeList<TurnPoint> _turnPoints;
        NativeList<int> _shipContactCount;
        /// <summary>1 for each body another ship really hit this tick.</summary>
        NativeList<byte> _shipHit;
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
        NativeList<WallPlanet> _wallPlanets;
        NativeList<WorldWallBody> _walls;
        NativeList<ShipTickAsteroidContactElement> _asteroidContacts;
        NativeList<ShipTickAsteroidPoseElement> _asteroidPoses;
        NativeList<byte> _touchedRock;
        NativeList<int> _asteroidOrder;
        NativeParallelMultiHashMap<int, int> _bins;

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
            _turns = new NativeList<ShipCollisionImpulseLogic.TurnBody>(32, Allocator.Persistent);
            _turnV = new NativeList<float3>(32, Allocator.Persistent);
            _turnPoints = new NativeList<TurnPoint>(32, Allocator.Persistent);
            _shipContactCount = new NativeList<int>(32, Allocator.Persistent);
            _shipHit = new NativeList<byte>(32, Allocator.Persistent);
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
            _wallPlanets = new NativeList<WallPlanet>(16, Allocator.Persistent);
            _walls = new NativeList<WorldWallBody>(32, Allocator.Persistent);
            _asteroidContacts = new NativeList<ShipTickAsteroidContactElement>(32, Allocator.Persistent);
            _asteroidPoses = new NativeList<ShipTickAsteroidPoseElement>(32, Allocator.Persistent);
            _touchedRock = new NativeList<byte>(32, Allocator.Persistent);
            _asteroidOrder = new NativeList<int>(32, Allocator.Persistent);
            _bins = new NativeParallelMultiHashMap<int, int>(128, Allocator.Persistent);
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
            if (_turns.IsCreated)
                _turns.Dispose();
            if (_turnV.IsCreated)
                _turnV.Dispose();
            if (_turnPoints.IsCreated)
                _turnPoints.Dispose();
            if (_shipContactCount.IsCreated)
                _shipContactCount.Dispose();
            if (_shipHit.IsCreated)
                _shipHit.Dispose();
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
            if (_wallPlanets.IsCreated)
                _wallPlanets.Dispose();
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

            Entity localShip = Entity.Null;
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
            var orbitLookup = SystemAPI.GetComponentLookup<ShipOrbitState>(false);
            var remoteMotorLookup = SystemAPI.GetComponentLookup<ShipRemoteMotorState>(false);
            var remoteHistoryLookup = SystemAPI.GetBufferLookup<ShipRemoteMotorHistoryElement>(false);
            var inputLookup = SystemAPI.GetComponentLookup<ShipInput>(true);

            // Before the gather: a replayed hull's pose for this tick is the one that bounces below.
            if (isClient && forwardTick)
            {
                _rollingBack = false;
                ReplayTouchedRemotes(ref state, simTick, dt, mapW, mapH, mobility);
            }
            else if (isClient)
            {
                StepRollbackHulls(ref state, simTick, dt, mapW, mapH, mobility);
            }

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
                            posePosition: botPose.Position, poseVelocity: botPose.Velocity,
                            poseTurnStep: botPose.TurnStep);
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
                {
                    localShip = entity;
                    RememberLocalBody(
                        simTick, _bodies[_bodies.Length - 1],
                        kinematicsLookup.HasComponent(entity) ? kinematicsLookup[entity] : default);
                }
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
                float motorTurn = 0f;
                LocalTransform bodyPose = transform.ValueRO;
                bool writeRemote = false;
                int rollback = useMotor && !forwardTick ? RollbackSlot(entity) : 0;
                if (rollback != 0)
                {
                    // Rolling back with the local ship, so the two bounce off each other again.
                    ShipRemoteMotorState rolled = _replayHulls[rollback - 1].Motor;
                    motorPos = rolled.Position;
                    motorVel = rolled.Velocity;
                    motorTurn = rolled.TurnStep;
                    bodyPose.Rotation = rolled.Rotation;
                    writeRemote = true;
                }
                else if (useMotor)
                {
                    ShipRemoteMotorState remoteMotor = remoteMotorLookup[entity];
                    motorPos = remoteMotor.Position;
                    motorVel = remoteMotor.Velocity;
                    writeRemote = forwardTick && !docked;
                    if (writeRemote)
                        motorTurn = remoteMotor.TurnStep;
                    if (!forwardTick &&
                        !TryReplayRemotePose(
                            remoteHistoryLookup, entity, simTick, dt, mapW, mapH,
                            ref motorPos, ref motorVel, ref bodyPose.Rotation, ref motorTurn))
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
                    remote: useMotor, usePose: useMotor, posePosition: motorPos, poseVelocity: motorVel,
                    poseTurnStep: motorTurn);
                if (rollback != 0)
                {
                    ShipTickBody rolledBody = _bodies[_bodies.Length - 1];
                    rolledBody.Replay = rollback;
                    _bodies[_bodies.Length - 1] = rolledBody;
                }
            }
            }

            int count = _bodies.Length;
            bool anyRemote = false;
            for (int i = 0; i < count; i++)
            {
                ShipTickBody body = _bodies[i];
                if (body.Write == 0)
                    continue;
                ReadSolveInputs(
                    ref body, megaLookup, motorLookup, shipLookup,
                    loadoutLookup, territoryLookup, asteroidContactLookup);
                if (body.Replay != 0)
                {
                    // The stored contact is from the newest tick. This hull is back in an older one.
                    ShipAsteroidContactState rock = _replayHulls[body.Replay - 1].RockContact;
                    body.InRockContact = rock.InContact;
                    body.PunchThrough = rock.PunchThrough;
                }

                _bodies[i] = body;
                anyRemote |= body.Remote != 0;
            }

            RefreshLiveRocks(ref state);

            var rockSettings = AsteroidSettingsCache.ResolveOrDefault();
            rockSettings.ClampValues();
            double elapsed = SystemAPI.Time.ElapsedTime;
            _wallPlanets.Clear();
            if (isClient && anyRemote)
            {
                if (SystemAPI.TryGetSingleton(out NetworkTime networkTime))
                {
                    int hz = 0;
                    if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                        hz = tickRate.SimulationTickRate;
                    elapsed = PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false);
                }

                CollectWallPlanets(ref state);
            }

            // Run, not Schedule: the write-back below needs the result on this thread.
            ContactSolver solver = MakeSolver(in _liveRocks);
            new SolveContactsJob
            {
                Solver = solver,
                Dt = dt,
                MapW = mapW,
                MapH = mapH,
                Tuning = ContactTuning.From(rockSettings),
                Elapsed = elapsed,
            }.Run();
            if (localShip != Entity.Null)
                CueLocalShipHit(localShip, simTick, forwardTick);

            for (int i = 0; i < count; i++)
            {
                ShipTickBody body = _bodies[i];
                if (body.HasRockContact == 0 || body.PunchThrough == 0 || body.Replay != 0)
                    continue;
                ShipAsteroidContactState contact = asteroidContactLookup[body.Entity];
                contact.PunchThrough = 1;
                asteroidContactLookup[body.Entity] = contact;
            }

            for (int i = 0; i < count; i++)
            {
                ShipTickBody body = _bodies[i];
                if (body.Write == 0)
                    continue;
                if (body.Replay != 0)
                {
                    StoreReplayBody(solver, _replayHulls, remoteHistoryLookup, i, dt, mapW, mapH);
                    continue;
                }

                if (!transformLookup.HasComponent(body.Entity) || !kinematicsLookup.HasComponent(body.Entity))
                    continue;
                // Interpolated remotes have no PhysicsVelocity. Predicted hulls still do.
                if (body.Remote == 0 && !velocityLookup.HasComponent(body.Entity))
                    continue;

                bool separated = solver.ReadSolvedPose(
                    i, dt, mapW, mapH, out float3 pos, out float3 vel, out float yaw);
                // Free-flight remotes keep the motor pose. Only a real hit overwrites it.
                if (body.Remote != 0 && !separated)
                {
                    PublishRemoteAsteroidContact(in solver, i, body.Entity, asteroidContactLookup);
                    continue;
                }

                var lt = transformLookup[body.Entity];
                lt.Position = pos;
                if (math.abs(yaw) > 1e-5f)
                    lt.Rotation = math.mul(quaternion.RotateY(yaw), lt.Rotation);
                transformLookup[body.Entity] = lt;

                var kin = kinematicsLookup[body.Entity];
                kin.Velocity = vel;
                // A bounce owns the speed from here. Fading an old push out of it would pull the
                // hull back toward what it just hit.
                if (math.lengthsq(vel - body.Velocity) > 1e-6f)
                    kin.HitPush = float3.zero;
                // A remote's count is on its motor. This copy is whatever the ghost last sent.
                if (_shipHit[i] != 0 && body.Remote == 0)
                {
                    kin.ShipHits++;
                    kin.LastShipHitBy = HardestHitPartner(i);
                }

                kinematicsLookup[body.Entity] = kin;

                // Let go of the orbit ring, or it would delete the speed this hit just gave.
                // Remotes keep theirs on the motor (ApplyRemoteHit).
                if (_shipHit[i] != 0 && body.Remote == 0 && orbitLookup.HasComponent(body.Entity))
                {
                    ShipOrbitState orbit = orbitLookup[body.Entity];
                    orbit.KnockedLoose = true;
                    orbitLookup[body.Entity] = orbit;
                }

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
                    solver.ApplyRemoteHit(ref remoteMotor, i, pos, vel, yaw, mapW, mapH);
                    remoteMotorLookup[body.Entity] = remoteMotor;
                    if (remoteHistoryLookup.HasBuffer(body.Entity))
                        PatchRemoteHistory(remoteHistoryLookup[body.Entity], remoteMotor);
                }

                if (body.Remote != 0)
                    PublishRemoteAsteroidContact(in solver, i, body.Entity, asteroidContactLookup);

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

            if (_rollingBack)
            {
                WriteReplayHulls(ref state, mapW, mapH);
                DropOldRemoteContacts(localShip);
            }

            if (localShip != Entity.Null)
                KeepPredictedHits(ref state, localShip, simTick, forwardTick, mapW, mapH);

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

        /// <summary>This tick's scratch, handed to the Burst solve. The lists are shared, not copied.</summary>
        ContactSolver MakeSolver(in RockField rocks)
        {
            return new ContactSolver
            {
                Bodies = _bodies,
                DeltaV = _deltaV,
                DeltaP = _deltaP,
                SolveV = _solveV,
                SolveYaw = _solveYaw,
                Turns = _turns,
                TurnV = _turnV,
                TurnPoints = _turnPoints,
                ShipContactCount = _shipContactCount,
                ShipHit = _shipHit,
                FreshP = _freshP,
                FreshT = _freshT,
                OverlapP = _overlapP,
                ShipContacts = _shipContacts,
                Overlaps = _overlaps,
                Rocks = rocks,
                AsteroidContacts = _asteroidContacts,
                TouchedRock = _touchedRock,
                AsteroidOrder = _asteroidOrder,
                Bins = _bins,
                WallPlanets = _wallPlanets,
                Walls = _walls,
                BrokenRocks = _clientBrokenRocks,
                BreaksActive = _clientBreaksActive,
                SimTick = _simTick,
            };
        }

        /// <summary>
        /// Puts what the solve needs about a writable hull on its body. Ram strength comes from
        /// the weapon bank and balance assets, which Burst cannot read.
        /// </summary>
        static void ReadSolveInputs(
            ref ShipTickBody body,
            ComponentLookup<MegaShipState> megas,
            ComponentLookup<ShipMotorConfig> motors,
            ComponentLookup<ShipState> ships,
            ComponentLookup<ShipLoadoutState> loadouts,
            ComponentLookup<ShipTerritoryBoostLatch> territory,
            ComponentLookup<ShipAsteroidContactState> contacts)
        {
            Entity ship = body.Entity;
            if (contacts.HasComponent(ship))
            {
                ShipAsteroidContactState contact = contacts[ship];
                body.HasRockContact = 1;
                body.InRockContact = contact.InContact;
                body.PunchThrough = contact.PunchThrough;
            }

            body.PlowsRocks = MegaShipCatalog.PlowsAsteroids && megas.HasComponent(ship) && megas[ship].IsMega
                ? (byte)1
                : (byte)0;
            if (!ships.HasComponent(ship))
                return;
            body.Team = ships[ship].Team;
            if (body.PlowsRocks != 0 || !motors.HasComponent(ship))
                return;

            float bankMul = 1f;
            if (loadouts.HasComponent(ship))
            {
                int bank = BulletBankFireResolve.ResolveFireBankIndex(loadouts[ship]);
                bankMul = BulletBankCombatLogic.GetRammingPowerMultiplier(bank);
            }

            float territoryMult = 1f;
            if (territory.HasComponent(ship) && territory[ship].LatchedMult > 1f)
                territoryMult = territory[ship].LatchedMult;

            ShipRammingCollisionDamageSystem.ResolveAsteroidRamInputs(
                ships[ship], motors[ship], territoryMult, bankMul,
                out body.RamRating, out body.RamCruise);
            body.CanRam = 1;
        }

        /// <summary>Planets and moons a remote hull can hit. The solve places each moon for its own tick.</summary>
        /// <param name="state">Required so this helper's planet query can complete its dependency.</param>
        void CollectWallPlanets(ref SystemState state)
        {
            _ = state.EntityManager;
            _wallPlanets.Clear();
            foreach (var (planet, transform, moon) in SystemAPI
                         .Query<RefRO<PlanetState>, RefRO<LocalTransform>, RefRO<PlanetGemMoonState>>()
                         .WithAll<PlanetTag>())
            {
                float planetSize = math.max(0.25f, transform.ValueRO.Scale);
                bool home = planet.ValueRO.IsHomePlanet;
                _wallPlanets.Add(new WallPlanet
                {
                    Position = transform.ValueRO.Position,
                    Size = planetSize,
                    Level = planet.ValueRO.PlanetLevel,
                    PlanetId = planet.ValueRO.PlanetId,
                    Home = home ? (byte)1 : (byte)0,
                    Owner = planet.ValueRO.Ownership,
                    PlanetRadius = BodyCollisionMath.GetPlanetBodyRadiusWorld(planetSize),
                    MoonRadius = PlanetGemMoonMath.GetMoonBodyRadiusWorld(planetSize, home),
                    MoonShieldRadius = moon.ValueRO.CurrentShield > 0.001f
                        ? PlanetGemMoonMath.GetMoonShieldOuterRadiusWorld(planetSize, home)
                        : 0f,
                });
            }
        }

        static void PublishRemoteAsteroidContact(
            in ContactSolver solver,
            int shipIndex,
            Entity ship,
            ComponentLookup<ShipAsteroidContactState> contacts)
        {
            if (contacts.HasComponent(ship))
                contacts[ship] = solver.RemoteRockContact(shipIndex, contacts[ship]);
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

        /// <summary>Hands the local ship's hardest bounce this tick to the crash sound. Client only.</summary>
        void CueLocalShipHit(Entity localShip, uint tick, bool forwardTick)
        {
            float hardest = 0f;
            for (int c = 0; c < _shipContacts.Length; c++)
            {
                ShipCollisionImpulseLogic.ShipShipRigidContact contact = _shipContacts[c];
                if (_bodies[contact.IndexA].Entity != localShip && _bodies[contact.IndexB].Entity != localShip)
                    continue;
                if (ShipCollisionImpulseLogic.IsShipShipHit(in contact))
                    hardest = math.max(hardest, contact.HitSpeed);
            }

            if (hardest > 0f)
                ShipShipBumpCue.NoteImpact(tick, hardest, forwardTick);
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
            float3 poseVelocity = default,
            float poseTurnStep = 0f)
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
            float mass = CollisionMass(entity, motors, ships, mobility);
            float turnStep = poseTurnStep;
            if (!usePose && kinematics.HasComponent(entity))
                turnStep = kinematics[entity].TurnStep;
            bodies.Add(new ShipTickBody
            {
                Entity = entity,
                Position = position,
                PrePosition = start,
                Velocity = velocity,
                Rotation = transform.Rotation,
                Mass = mass,
                ThrustStep = ThrustStep(entity, motors, mass, mobility, dt),
                TurnStep = turnStep,
                TurnPush = TurnPush(entity, motors, mass, halfExtents, mobility, dt),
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
        /// Mass for this tick's bounce: hull mass from stats, plus gems and people. The speed
        /// tax, recoil, and orbit use the same total. Titans have no minimum here, so a light
        /// Titan gets pushed like any other light ship.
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
            return ShipMassLogic.ComputeShipMass(
                ShipMassLogic.ResolveHullMass(motor.HullMassReference, motor.Mass),
                ship.CurrentGems,
                ship.CurrentPeople,
                mobility.massPerGem,
                mobility.massPerPerson,
                mobility.massPerComponentSize);
        }

        /// <summary>
        /// Speed this ship's engine adds in one tick at its current weight. The solve uses it to
        /// tell a held push from a hit. It does not depend on whether the player is thrusting
        /// right now, so a late input cannot give client and server different bounces.
        /// </summary>
        internal static float ThrustStep(
            Entity entity,
            ComponentLookup<ShipMotorConfig> motors,
            float mass,
            ShipCargoMobilitySettings mobility,
            float dt)
        {
            if (!motors.HasComponent(entity) || mobility == null)
                return 0f;
            return math.max(0f, motors[entity].EngineThrust)
                / ShipMobilityResolution.ComputeMassSlowdown(mass, mobility.accelSlowdownPerMass)
                * dt;
        }

        /// <summary>
        /// Turn speed (radians per second) this ship's turn engine could add in one tick. Sets how
        /// hard its nose can push. Like <see cref="ThrustStep"/>, it does not depend on whether the
        /// player is turning right now.
        /// </summary>
        static float TurnPush(
            Entity entity,
            ComponentLookup<ShipMotorConfig> motors,
            float mass,
            float2 halfExtents,
            ShipCargoMobilitySettings mobility,
            float dt)
        {
            if (!motors.HasComponent(entity) || mobility == null)
                return 0f;
            ShipMotorConfig motor = motors[entity];
            float turnRate = ShipMobilityResolution.ApplyMassTax(
                motor.MaxSpeed, motor.EngineThrust, motor.RotationSpeed, mass, mobility,
                motor.SkipMassTax != 0).RotationSpeed;
            return ShipCollisionImpulseLogic.TurnAcceleration(
                math.radians(turnRate), halfExtents, ShipMassLogic.ResolveBrakeDeceleration(mass)) * dt;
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
        /// Pose a remote hull had at the start of <paramref name="tick"/>, before that
        /// tick's bounce. History keeps the post-bounce pose, so this steps forward one
        /// tick from the previous slot. Map size is the caller's resolved torus.
        /// The heading is the one that tick's solve used. The live heading may already
        /// hold the twist from this same hit, and replaying with it bounces the local
        /// ship off a different surface. <paramref name="turnStep"/> is the turn in that heading.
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
            ref quaternion rotation,
            ref float turnStep)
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
            turnStep = hasTick ? current.TurnStep : 0f;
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
            // ContactYaw and TurnStep stay: rollback replays the hit with the heading from before the twist.
            entry.Yaw = ShipRemoteFlightSample.YawFromRotation(motor.Rotation);
            entry.VX = motor.Velocity.x;
            entry.VZ = motor.Velocity.z;
            // This slot's pose is the bounce, not the cruise step that arrived here.
            entry.AppliedX = 0f;
            entry.AppliedZ = 0f;
            entry.AppliedYaw = 0f;
            entry.AppliedVX = 0f;
            entry.AppliedVZ = 0f;
            entry.ShipHits = motor.ShipHits;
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
            /// <summary>Speed the engine adds in one tick at this weight. Tells a held push from a hit.</summary>
            public float ThrustStep;
            /// <summary>Yaw the hull's own turn added this tick, radians. Already in <see cref="Rotation"/>.</summary>
            public float TurnStep;
            /// <summary>Turn speed the engine can add in one tick. Limits how hard a turn pushes.</summary>
            public float TurnPush;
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

            // --- Writable hulls only, see ReadSolveInputs ---
            public TeamId Team;
            /// <summary>1 for a MEGA, which plows rocks instead of bouncing off them.</summary>
            public byte PlowsRocks;
            /// <summary>1 when <see cref="RamRating"/> and <see cref="RamCruise"/> are filled in.</summary>
            public byte CanRam;
            public float RamRating;
            public float RamCruise;
            /// <summary>1 when the hull has a <see cref="ShipAsteroidContactState"/>.</summary>
            public byte HasRockContact;
            /// <summary>Its InContact at the start of this tick.</summary>
            public byte InRockContact;
            /// <summary>Its PunchThrough. The solve sets it, and the caller writes it back.</summary>
            public byte PunchThrough;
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
            /// <summary>Shared memory, not a plain field: a job works on a copy of this struct.</summary>
            NativeReference<RockGrid> _grid;

            public static RockField Create(int capacity)
            {
                return new RockField
                {
                    Bodies = new NativeList<AsteroidTickBody>(capacity, Allocator.Persistent),
                    Bins = new NativeParallelMultiHashMap<int, int>(capacity, Allocator.Persistent),
                    _grid = new NativeReference<RockGrid>(Allocator.Persistent),
                };
            }

            public void Dispose()
            {
                if (Bodies.IsCreated)
                    Bodies.Dispose();
                if (Bins.IsCreated)
                    Bins.Dispose();
                if (_grid.IsCreated)
                    _grid.Dispose();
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
                _grid.Value = default;
            }

            public float MaxRadius()
            {
                RockGrid grid = _grid.Value;
                if (grid.Measured != 0)
                    return grid.MaxRadius;
                grid.MaxRadius = 0f;
                for (int i = 0; i < Bodies.Length; i++)
                    grid.MaxRadius = math.max(grid.MaxRadius, Bodies[i].Radius);
                grid.Measured = 1;
                _grid.Value = grid;
                return grid.MaxRadius;
            }

            public void EnsureBins(float cell, int cellsX, int cellsZ, float mapW, float mapH)
            {
                RockGrid grid = _grid.Value;
                if (grid.Binned != 0 && grid.Cell == cell && grid.MapW == mapW && grid.MapH == mapH)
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

                grid.Cell = cell;
                grid.MapW = mapW;
                grid.MapH = mapH;
                grid.Binned = 1;
                _grid.Value = grid;
            }
        }

        /// <summary>What <see cref="RockField"/> knows about its bins. All zero means rebuild.</summary>
        struct RockGrid
        {
            public float MaxRadius;
            public float Cell;
            public float MapW;
            public float MapH;
            public byte Binned;
            public byte Measured;
        }

        struct WallPlanet
        {
            public float3 Position;
            public float Size;
            public int Level;
            public int PlanetId;
            public byte Home;
            public TeamId Owner;
            public float PlanetRadius;
            public float MoonRadius;
            /// <summary>0 while the moon's shield is down.</summary>
            public float MoonShieldRadius;
        }

        struct WorldWallBody
        {
            public float3 Position;
            public float BodyRadius;
            public float ShieldRadius;
            public TeamId Owner;
            /// <summary>Weighs against the ship to soften a heavy ship's bounce. The body itself never moves.</summary>
            public float Mass;
            /// <summary>Orbit velocity of a moon. Zero for a planet.</summary>
            public float3 Velocity;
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
