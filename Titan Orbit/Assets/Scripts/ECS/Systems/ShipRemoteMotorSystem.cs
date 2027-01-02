using TitanOrbit;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Adds <see cref="ShipRemoteMotorState"/> before prediction so the motor never
    /// takes a structural change inside the rollback loop.
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(PredictedSimulationSystemGroup))]
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    public partial struct ShipRemoteMotorEnsureSystem : ISystem
    {
        /// <summary>Last frame the local owner asked the server to fly. A rising edge re-acquires the sample.</summary>
        bool _wasLocalAutopilot;

        /// <summary>Require a flight sample before looking for hulls.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipRemoteFlightSample>();
        }

        /// <summary>One client component per remote hull that does not have one yet.</summary>
        public void OnUpdate(ref SystemState state)
        {
            if (ClientJoinSettleCache.ShouldSkipShipSimulation)
                return;

            var em = state.EntityManager;
            var missing = new NativeList<Entity>(32, Allocator.Temp);
            foreach (var (_, entity) in SystemAPI
                         .Query<RefRO<ShipRemoteFlightSample>>()
                         .WithAll<ShipTag>()
                         .WithNone<ShipRemoteMotorState, Prefab>()
                         .WithEntityAccess())
            {
                // The owner is predicted, except while idle theatrical hands the hull
                // to the server. Then this motor is how the camera follows that sample.
                if (SkipLocalOwnerUnlessAutopilot(em, entity))
                    continue;
                missing.Add(entity);
            }

            for (int i = 0; i < missing.Length; i++)
            {
                em.AddComponentData(missing[i], new ShipRemoteMotorState
                {
                    Territory = new ShipTerritoryBoostLatch
                    {
                        LatchedMult = 1f,
                        HoldUntilElapsed = -1.0,
                    },
                });
                SeedHistory(em, missing[i]);
            }

            // Hulls that already have a motor still need the ring after a script reload.
            missing.Clear();
            foreach (var (_, entity) in SystemAPI
                         .Query<RefRO<ShipRemoteFlightSample>>()
                         .WithAll<ShipTag, ShipRemoteMotorState>()
                         .WithNone<ShipRemoteMotorHistoryElement, Prefab>()
                         .WithEntityAccess())
            {
                if (SkipLocalOwnerUnlessAutopilot(em, entity))
                    continue;
                missing.Add(entity);
            }

            for (int i = 0; i < missing.Length; i++)
                SeedHistory(em, missing[i]);

            missing.Dispose();

            // The motor is left on the owner after thrust so the next cinematic does
            // not take a structural change. Its pose is from the last time the AI
            // flew. Clear it so this entry sits on the current sample.
            bool autopilot = ShipPendingInput.HasValue && ShipPendingInput.Latest.TheatricalAutopilot;
            if (autopilot && !_wasLocalAutopilot)
                InvalidateLocalMotor(em);
            _wasLocalAutopilot = autopilot;
        }

        /// <summary>Local hull only. Remotes keep the pose they are already integrating.</summary>
        static void InvalidateLocalMotor(EntityManager em)
        {
            using var query = em.CreateEntityQuery(
                ComponentType.ReadWrite<ShipRemoteMotorState>(),
                ComponentType.ReadOnly<ShipTag>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                Entity entity = entities[i];
                bool local = em.HasComponent<LocalPlayerShipTag>(entity)
                             || (em.HasComponent<GhostOwnerIsLocal>(entity) &&
                                 em.IsComponentEnabled<GhostOwnerIsLocal>(entity));
                if (!local)
                    continue;
                ShipRemoteMotorState motor = em.GetComponentData<ShipRemoteMotorState>(entity);
                motor.Valid = 0;
                em.SetComponentData(entity, motor);
            }
        }

        /// <summary>
        /// Owner prediction stays on unless this frame's command asked the server to fly.
        /// <see cref="ShipPendingInput"/> is the bridge write from Update, before this
        /// system, so the motor exists on the first cinematic tick.
        /// </summary>
        static bool SkipLocalOwnerUnlessAutopilot(EntityManager em, Entity entity)
        {
            bool local = em.HasComponent<LocalPlayerShipTag>(entity)
                         || (em.HasComponent<GhostOwnerIsLocal>(entity) &&
                             em.IsComponentEnabled<GhostOwnerIsLocal>(entity));
            if (!local)
                return false;
            return !ShipPendingInput.HasValue || !ShipPendingInput.Latest.TheatricalAutopilot;
        }

        /// <summary>Empty ring. Sized once here so a snapshot correction does not allocate.</summary>
        static void SeedHistory(EntityManager em, Entity entity)
        {
            var history = em.AddBuffer<ShipRemoteMotorHistoryElement>(entity);
            history.ResizeUninitialized(ShipRemoteMotorHistoryElement.Capacity);
            for (int i = 0; i < history.Length; i++)
                history[i] = default;
        }
    }

    /// <summary>
    /// Client-only forward integration for remote and AI hulls. Steps
    /// <see cref="ShipPhysicsDriveLogic"/> one tick at a time from the pose it already
    /// has. A new <see cref="ShipRemoteFlightSample"/> measures how far that pose was
    /// from the server at the sample tick. Cruise-sized misses are stored as a pending
    /// error and flown out by the motor (extra velocity, a slow velocity blend, a capped
    /// yaw rate). The history ring is not pre-shifted: it keeps the pose the motor
    /// actually had, and each slot records the correction applied on the step that
    /// reached it so the next sample replaces the pending error with whatever is left.
    /// It does not rewind a cruise or bounce miss and replay the gap. Sample error,
    /// including a bounce, is stored and flown out by the same cruise correction. The
    /// motor does not adopt an extrapolated post-hit pose.
    /// <see cref="ShipDeterministicTickSystem"/> is the only collision write. A sample from
    /// before this hull last touched another ship cannot be scored that way, because the client
    /// may have guessed the hit wrong. This system only flags it. The deterministic tick then replays
    /// the hull from the sample, contacts included, and the drawn pose eases over.
    /// A miss past <see cref="SnapDistance"/> sits on the sample. That is a live hull
    /// far enough that a shot at the motor pose would miss the server pose (in front of
    /// the shooter here, behind them on the server). Leaving a dead hold sits on the
    /// sample at any distance: a respawn on the same orbit ring is closer than the snap
    /// and must not fly out from the wreck. A smaller live miss uses
    /// <see cref="MaxPositionCorrectSpeed"/>. A miss approaching the snap raises
    /// that cap toward <see cref="MaxFastPositionCorrectSpeed"/> and still moves along
    /// the offset.
    /// Does not enable <see cref="Simulate"/> or <see cref="PredictedGhost"/>. Runs once
    /// on the newest predicting tick, before the local drive. Map size comes from
    /// <see cref="MapStateSingleton"/> / <see cref="ToroidalMapEcs"/>.
    /// </summary>
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
    [UpdateBefore(typeof(ShipClientPredictedPhysicsDriveSystem))]
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    public partial struct ShipRemoteMotorSystem : ISystem
    {
        /// <summary>Do not invent more than this many 60 Hz steps past a brand-new sample (~250 ms).</summary>
        public const int MaxReplayTicks = 15;

        /// <summary>
        /// Ticks a live hull may catch up in one call. This system already runs once per
        /// predicting tick, so steady state is 1. Two absorbs a skipped tick without
        /// replaying a stale gap for every ship in the tile.
        /// </summary>
        public const int MaxCatchUpSteps = 2;

        /// <summary>
        /// Seconds of motor time used to turn a cruise position or yaw error into a rate.
        /// About a third of a second, so the hull flies onto the server path.
        /// </summary>
        public const float CorrectTime = 0.33f;

        /// <summary>Cap on the extra planar velocity that closes a small position error (world units / second).</summary>
        public const float MaxPositionCorrectSpeed = 8f;

        /// <summary>Position error at or under this stays on <see cref="MaxPositionCorrectSpeed"/>.</summary>
        public const float CruiseCorrectDistance = 4f;

        /// <summary>
        /// Cap once the miss is large (world units / second). Faster than cruise, still a fly
        /// along the server offset.
        /// </summary>
        public const float MaxFastPositionCorrectSpeed = 22f;

        /// <summary>
        /// Position error that reaches <see cref="MaxFastPositionCorrectSpeed"/>.
        /// Stays under <see cref="SnapDistance"/> so the fast fly-out is only the band
        /// still close enough to aim through.
        /// </summary>
        public const float FastCorrectDistance = 12f;

        /// <summary>
        /// How fast a small velocity error blends into the motor (1/seconds). Slow so the
        /// one-tick render lead does not pop when a sample arrives.
        /// </summary>
        public const float VelocityCorrectSharpness = 3f;

        /// <summary>Blend rate for a large velocity miss (1/seconds). The hull picks up the server direction sooner.</summary>
        public const float FastVelocityCorrectSharpness = 8f;

        /// <summary>Cap on yaw correction for a small facing error (radians / second).</summary>
        public const float MaxYawCorrectRate = 1.5f;

        /// <summary>Facing error at or under this stays on <see cref="MaxYawCorrectRate"/>.</summary>
        public const float CruiseYawError = 0.4f;

        /// <summary>Faster yaw cap for a large facing miss (radians / second).</summary>
        public const float MaxFastYawCorrectRate = 3.2f;

        /// <summary>Facing error that reaches <see cref="MaxFastYawCorrectRate"/>.</summary>
        public const float FastYawError = 1.2f;

        /// <summary>
        /// Gaps larger than this sit on the sample. About one second of stock cruise
        /// (~13 world units/s), so the motor cannot stay in front of a shot while the
        /// server hull is behind the shooter. A ram or one late snapshot stays under this
        /// and flies out.
        /// </summary>
        public const float SnapDistance = 16f;

        /// <summary>
        /// How fast the drawn hull catches up after a contact replay (1/seconds). About a
        /// quarter of a second, so a corrected bounce slides instead of popping.
        /// </summary>
        public const float DisplayEaseSharpness = 10f;

        /// <summary>
        /// Read-only view of <see cref="ShipInput"/>. Created once so this system
        /// is registered as a reader of that component. NetCode writes it from a
        /// job that is still scheduled when <see cref="OnUpdate"/> starts.
        /// </summary>
        ComponentLookup<ShipInput> _inputs;

        /// <summary>Require a flight sample, and register the ShipInput read, before scheduling.</summary>
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ShipRemoteFlightSample>();
            // [ECS/DOTS] OnCreate is what puts ShipInput on this system's read list.
            // OnUpdate then completes that list. A lookup created only inside OnUpdate
            // and refreshed with Update() does not wait for the writer.
            _inputs = state.GetComponentLookup<ShipInput>(true);
        }

        /// <summary>
        /// Steps each live remote at most <see cref="MaxCatchUpSteps"/> from its own
        /// integrated tick, then writes that motor pose onto <see cref="LocalTransform"/>
        /// and the motor velocity onto <see cref="ShipKinematics"/>.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            if (ClientJoinSettleCache.ShouldSkipShipSimulation)
                return;

            // Resim ticks must not advance remotes once per rollback step.
            if (SystemAPI.TryGetSingleton(out NetworkTime networkTime))
            {
                if (!networkTime.IsFirstTimeFullyPredictingTick || !networkTime.ServerTick.IsValid)
                    return;
            }
            else
            {
                return;
            }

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

            float dt = SystemAPI.Time.DeltaTime;
            if (dt <= 0f)
                dt = 1f / PlanetGemMoonOrbitClock.FallbackSimulationHz;

            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double elapsed = PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false);

            float now = UnityEngine.Time.unscaledTime;

            // --- Finish NetCode's ShipInput write before the job reads it ---
            // [NETCODE] ApplyCurrentInputBufferElementToInputDataSystem schedules
            // ApplyInputDataFromBufferJob (it writes ShipInput) immediately before
            // this prediction group, and it does not wait. This system is OrderFirst,
            // so it is the first reader. A lookup touch while that job is open throws
            // every frame. The entities runner then syncs every job in the world and
            // logs the full stack — that was the half-megabyte GC and a large part of
            // the 40 ms frame. Complete the readers registered in OnCreate, then
            // refresh the handle so the safety check sees the finished job.
            state.CompleteDependency();
            _inputs.Update(ref state);

            var step = ShipRemoteMotorStepContext.Create(ref state, dt, mapW, mapH, elapsed);
            try
            {
                // Run, not Schedule: the collision tick reads these poses next on this thread.
                new StepRemotesJob
                {
                    ServerTick = networkTime.ServerTick,
                    Elapsed = elapsed,
                    Now = now,
                    Step = step,
                    Inputs = _inputs,
                    Colliders = SystemAPI.GetComponentLookup<PhysicsCollider>(true),
                    Moons = SystemAPI.GetComponentLookup<ShipMoonDockState>(true),
                    Orbits = SystemAPI.GetComponentLookup<ShipOrbitState>(true),
                    Shocks = SystemAPI.GetComponentLookup<ShipElectricShockState>(true),
                    Turrets = SystemAPI.GetComponentLookup<ShipTurretControlState>(true),
                    MotorConfigs = SystemAPI.GetComponentLookup<ShipMotorConfig>(true),
                    Megas = SystemAPI.GetComponentLookup<MegaShipState>(true),
                    LocalPlayers = SystemAPI.GetComponentLookup<LocalPlayerShipTag>(true),
                    LocalOwners = SystemAPI.GetComponentLookup<GhostOwnerIsLocal>(true),
                    AsteroidContacts = SystemAPI.GetComponentLookup<ShipAsteroidContactState>(true),
                    Kinematics = SystemAPI.GetComponentLookup<ShipKinematics>(false),
                }.Run();
            }
            finally
            {
                step.Dispose();
            }
        }

        /// <summary>
        /// Scores this tick's sample and steps one remote hull. Always <c>Run</c>: scheduling
        /// jobs over fresh ship archetypes has crashed while a player was joining.
        /// </summary>
        [BurstCompile]
        [WithAll(typeof(ShipTag))]
        partial struct StepRemotesJob : IJobEntity
        {
            public NetworkTick ServerTick;
            public double Elapsed;
            /// <summary>Unscaled time of this frame.</summary>
            public float Now;
            public ShipRemoteMotorStepContext Step;
            [ReadOnly] public ComponentLookup<ShipInput> Inputs;
            [ReadOnly] public ComponentLookup<PhysicsCollider> Colliders;
            [ReadOnly] public ComponentLookup<ShipMoonDockState> Moons;
            [ReadOnly] public ComponentLookup<ShipOrbitState> Orbits;
            [ReadOnly] public ComponentLookup<ShipElectricShockState> Shocks;
            [ReadOnly] public ComponentLookup<ShipTurretControlState> Turrets;
            [ReadOnly] public ComponentLookup<ShipMotorConfig> MotorConfigs;
            [ReadOnly] public ComponentLookup<MegaShipState> Megas;
            [ReadOnly] public ComponentLookup<LocalPlayerShipTag> LocalPlayers;
            [ReadOnly] public ComponentLookup<GhostOwnerIsLocal> LocalOwners;
            [ReadOnly] public ComponentLookup<ShipAsteroidContactState> AsteroidContacts;
            public ComponentLookup<ShipKinematics> Kinematics;

            void Execute(
                in ShipRemoteFlightSample sample,
                ref LocalTransform transform,
                ref ShipRemoteMotorState motorState,
                in ShipState shipState,
                DynamicBuffer<ShipRemoteMotorHistoryElement> history,
                Entity entity)
            {
                float dt = Step.Dt;
                float mapW = Step.MapW;
                float mapH = Step.MapH;

                // Predicted owner, unless idle theatrical is letting the server fly.
                // That tick follows the flight sample the same way a bot does.
                bool theatricalAutopilot = Inputs.HasComponent(entity) && Inputs[entity].TheatricalAutopilot;
                if (IsLocalOwner(LocalPlayers, LocalOwners, entity) && !theatricalAutopilot)
                    return;
                if (!sample.HasSample)
                    return;

                var flight = sample;
                var motor = motorState;
                var moon = Moons.HasComponent(entity) ? Moons[entity] : default;
                var orbit = Orbits.HasComponent(entity) ? Orbits[entity] : default;
                var shock = Shocks.HasComponent(entity) ? Shocks[entity] : default;
                var turret = Turrets.HasComponent(entity) ? Turrets[entity] : default;
                var hull = new ShipRemoteMotorHull
                {
                    Config = MotorConfigs.HasComponent(entity) ? MotorConfigs[entity] : default,
                    Shock = shock,
                    Turret = turret,
                    Scale = transform.Scale,
                    Radius = Colliders.HasComponent(entity)
                        ? ShipPhysicsDriveLogic.MeasurePhysicsHullRadiusXZ(Colliders[entity], transform)
                        : -1f,
                    HalfExtents = Colliders.HasComponent(entity)
                        ? ShipPhysicsDriveLogic.MeasurePhysicsHullHalfExtentsXZ(Colliders[entity], transform)
                        : float2.zero,
                    IsMega = Megas.HasComponent(entity) && Megas[entity].IsMega,
                };
                motor.ReplayContact = 0;

                int gap = ServerTick.TicksSince(new NetworkTick(flight.Tick));
                bool dead = shipState.IsDead || shipState.AwaitingTeamSelection;
                bool acquire = motor.Valid == 0;
                bool newSample = acquire || motor.SampleTick != flight.Tick;
                int steps = 0;
                var asteroid = AsteroidContacts.HasComponent(entity)
                    ? AsteroidContacts[entity]
                    : default;
                // Punch-through keeps the remaining into-rock speed. Contact stick would cancel it.
                if (asteroid.PunchThrough != 0)
                    asteroid.InContact = 0;

                // Last tick was the death hold. Cruise correction would walk the hull
                // from the wreck to the spawn. Sit on the sample instead.
                bool wokeFromDeath = !dead
                    && motor.Valid != 0
                    && (motor.Holding != 0 || motor.Ship.IsDead);
                if (acquire || dead)
                {
                    // First sample, or a wreck: sit on the snapshot. A live hull must
                    // not take this path or a late sample rewinds the whole tile.
                    AssignSamplePose(ref motor, in flight, shipState, in moon, in orbit);
                    ClearHistory(history);
                    if (acquire && !dead && gap > 0)
                        steps = math.min(gap, MaxReplayTicks);
                }
                else if (wokeFromDeath)
                {
                    AssignSamplePose(ref motor, in flight, shipState, in moon, in orbit);
                    if (gap > 0)
                    {
                        motor.Position = ToroidalMapEcs.Wrap(
                            flight.Position + flight.Velocity * (gap * dt), mapW, mapH);
                        motor.IntegratedTick = ServerTick.TickIndexForValidTick;
                    }

                    ClearHistory(history);
                    steps = 0;
                }
                else
                {
                    int behind = ServerTick.TicksSince(new NetworkTick(motor.IntegratedTick));
                    if (behind < 0)
                        behind = 0;
                    steps = math.min(behind, MaxCatchUpSteps);

                    // A sample ahead of the estimated server tick is not scorable yet.
                    // Leave SampleTick alone so the correction still runs once we catch up.
                    if (newSample && gap >= 0)
                    {
                        motor.SampleTick = flight.Tick;
                        motor.Ship = shipState;
                        motor.MoonDock = moon;
                        // A sample from before the last hit does not know the ship was knocked loose.
                        bool knockedSince = motor.Orbit.KnockedLoose && IsBefore(flight.Tick, motor.ShipContactTick);
                        motor.Orbit = orbit;
                        motor.Orbit.KnockedLoose |= knockedSince;

                        bool docked = moon.IsFullyLanded || moon.IsTakingOff;
                        if (IsBefore(flight.Tick, motor.ShipContactTick) && !docked &&
                            gap > 0 && gap < ShipRemoteMotorHistoryElement.Capacity)
                        {
                            // [NETCODE] Every slot after this sample holds a guessed bounce. Throwing
                            // the sample away let a pushed ship drift until it was past the snap and
                            // jumped behind the player. The deterministic tick replays it instead.
                            motor.ReplayContact = 1;
                        }
                        else if (TryHistory(history, flight.Tick, out var hist)
                                 && hist.ShipHits != flight.ShipHits && !docked
                                 && gap > 0 && gap < ShipRemoteMotorHistoryElement.Capacity)
                        {
                            // [NETCODE] The server and this client disagree on whether a ship hit has
                            // happened yet. Read as a speed error, that would bleed the bounce away
                            // and then blend it back in. Replay from the sample instead.
                            motor.ReplayContact = 1;
                        }
                        else if (hist.Valid != 0 && hist.Tick == flight.Tick)
                        {
                            // Error at the sample tick against the pose the motor actually had.
                            // Respawn never reaches here — it sits on the sample in the death-hold wake.
                            float3 histPos = new float3(hist.X, 0f, hist.Z);
                            float3 err = ToroidalMapEcs.ShortestOffsetXZ(histPos, flight.Position, mapW, mapH);
                            err.y = 0f;
                            float yawErr = DeltaYaw(hist.Yaw, flight.Yaw);
                            float3 histVel = new float3(hist.VX, 0f, hist.VZ);
                            float3 velErr = flight.Velocity - histVel;
                            velErr.y = 0f;
                            // A miss past the snap is the wrong place to shoot. Sit on the sample,
                            // brought forward by the snapshot gap, and do not take extra motor
                            // steps. Anything smaller, including a bounce, is the same cruise
                            // residual. The deterministic tick writes the overlap.
                            if (math.length(err) > SnapDistance)
                            {
                                AssignSamplePose(ref motor, in flight, shipState, in moon, in orbit);
                                if (gap > 0)
                                {
                                    motor.Position = ToroidalMapEcs.Wrap(
                                        flight.Position + flight.Velocity * (gap * dt), mapW, mapH);
                                }

                                motor.IntegratedTick = ServerTick.TickIndexForValidTick;
                                ClearHistory(history);
                                steps = 0;
                            }
                            else
                            {
                                StoreCruiseError(ref motor, history, err, yawErr, velErr, flight.Tick, subtractApplied: true);
                            }
                        }
                        else
                        {
                            // No ring entry (sample older than the ring). Keep flying unless
                            // the constant-velocity guess is past the snap.
                            float3 expected = flight.Position;
                            if (gap > 0)
                                expected = ToroidalMapEcs.Wrap(flight.Position + flight.Velocity * (gap * dt), mapW, mapH);
                            float3 miss = ToroidalMapEcs.ShortestOffsetXZ(motor.Position, expected, mapW, mapH);
                            float missLen = math.length(miss);
                            if (missLen > SnapDistance)
                            {
                                AssignSamplePose(ref motor, in flight, shipState, in moon, in orbit);
                                motor.Position = expected;
                                motor.IntegratedTick = ServerTick.TickIndexForValidTick;
                                ClearHistory(history);
                                steps = 0;
                            }
                            else
                            {
                                float yawErr = DeltaYaw(
                                    ShipRemoteFlightSample.YawFromRotation(motor.Rotation), flight.Yaw);
                                float3 velErr = flight.Velocity - motor.Velocity;
                                velErr.y = 0f;
                                // miss is server-extrapolated versus the live pose, so it is already
                                // the residual. Do not subtract steps that moved this pose.
                                StoreCruiseError(ref motor, history, miss, yawErr, velErr, flight.Tick, subtractApplied: false);
                            }
                        }

                        // A sample from before this hull's last bounce still holds a push the bounce ended.
                        if (!IsBefore(flight.Tick, motor.CorrectionTrustTick))
                            motor.HitPush = LiveHitPush(history, in flight, motor.IntegratedTick, Step.HitPushKeep);
                    }
                }

                // The pose at IntegratedTick has to be in the ring before we step,
                // or the next sample for this tick has nothing to score against.
                // Keep the correction already recorded for this tick.
                if (!dead)
                    RecordHistory(history, in motor, writeApplied: false);

                var input = flight.ToFlightInput();
                for (int s = 0; s < steps; s++)
                {
                    var integrated = new NetworkTick(motor.IntegratedTick);
                    integrated.Add(1);
                    AddRecordedPush(ref motor, history, integrated.TickIndexForValidTick);
                    Advance(ref motor, in input, in hull, in Step, Elapsed, in asteroid);
                    motor.IntegratedTick = integrated.TickIndexForValidTick;
                    RecordHistory(history, in motor, writeApplied: true);
                }

                motor.Holding = (byte)(dead ? 1 : 0);
                motor.IntegratedUnscaledTime = Now;
                EaseDisplay(ref motor, dt);
                PublishDisplay(ref motor, mapW, mapH);
                motor.Valid = 1;
                var posed = transform;
                ApplyPose(ref posed, ref motor, ref Kinematics, entity);
                transform = posed;
                motorState = motor;
            }
        }

        /// <summary>
        /// True while idle theatrical has the server flying this client's own hull. The hull is
        /// then drawn from the motor, like any remote ship. Its ghosted formation center is not
        /// usable: each snapshot rolls it back onto an older pose while the motor does not.
        /// </summary>
        public static bool IsFlyingOwnHull(EntityManager em, Entity ship)
        {
            return em.HasComponent<ShipInput>(ship)
                   && em.GetComponentData<ShipInput>(ship).TheatricalAutopilot
                   && em.HasComponent<ShipRemoteMotorState>(ship)
                   && em.GetComponentData<ShipRemoteMotorState>(ship).Valid != 0;
        }

        /// <summary>True for the connection-owned hull. That ship is already predicted.</summary>
        static bool IsLocalOwner(
            ComponentLookup<LocalPlayerShipTag> localPlayers,
            ComponentLookup<GhostOwnerIsLocal> localOwners,
            Entity entity)
        {
            if (localPlayers.HasComponent(entity))
                return true;
            return localOwners.HasComponent(entity) && localOwners.IsComponentEnabled(entity);
        }

        /// <summary>
        /// Copies one server snapshot onto the motor. Used for acquire, death, a respawn-sized
        /// miss, and as the start of a contact replay.
        /// </summary>
        internal static void AssignSamplePose(
            ref ShipRemoteMotorState motor,
            in ShipRemoteFlightSample sample,
            in ShipState ship,
            in ShipMoonDockState moon,
            in ShipOrbitState orbit)
        {
            motor.SampleTick = sample.Tick;
            motor.Position = sample.Position;
            motor.Rotation = sample.Rotation;
            motor.Velocity = sample.Velocity;
            motor.HitPush = sample.HitPush;
            motor.IntegratedTick = sample.Tick;
            motor.Ship = ship;
            motor.MoonDock = moon;
            motor.Orbit = orbit;
            motor.ShipHits = sample.ShipHits;
            motor.TurnStep = 0f;
            ClearCruiseCorrection(ref motor);
            motor.CorrectionTrustTick = 0;
            motor.ShipContactTick = 0;
            motor.DisplayOffset = float3.zero;
            motor.DisplayYawOffset = 0f;
        }

        /// <summary>
        /// True when this client flew <paramref name="tick"/> with a different number of ship hits
        /// than the server did. The two disagree on whether a bounce has happened yet.
        /// </summary>
        internal static bool HitCountDiffers(
            DynamicBuffer<ShipRemoteMotorHistoryElement> history, uint tick, byte serverHits)
        {
            return TryHistory(history, tick, out var flown) && flown.ShipHits != serverHits;
        }

        /// <summary>True when <paramref name="tick"/> is older than a contact. A contact tick of 0 means none yet.</summary>
        internal static bool IsBefore(uint tick, uint contactTick)
        {
            return contactTick != 0
                && new NetworkTick(tick).TicksSince(new NetworkTick(contactTick)) < 0;
        }

        /// <summary>
        /// Replaces the pending cruise correction with the residual at this sample.
        /// History positions stay as the motor flew them. Correction already applied on
        /// later ticks is subtracted so this sample does not fly that distance again.
        /// A sample from before a client-side bounce is ignored here: that pose was discarded.
        /// A ship-vs-ship contact normally never gets here: the caller asks for a replay instead.
        /// </summary>
        static void StoreCruiseError(
            ref ShipRemoteMotorState motor,
            DynamicBuffer<ShipRemoteMotorHistoryElement> history,
            float3 posError,
            float yawError,
            float3 velError,
            uint sampleTick,
            bool subtractApplied)
        {
            if (IsBefore(sampleTick, motor.CorrectionTrustTick))
                return;

            float3 appliedPos = float3.zero;
            float appliedYaw = 0f;
            float3 appliedVel = float3.zero;
            if (subtractApplied)
            {
                SumAppliedAfter(
                    history, sampleTick, motor.IntegratedTick,
                    out appliedPos, out appliedYaw, out appliedVel);
            }

            float3 pendingPos = posError - appliedPos;
            pendingPos.y = 0f;
            motor.PendingPosError = pendingPos;
            motor.PendingYawError = WrapYaw(yawError - appliedYaw);
            float3 pendingVel = velError - appliedVel;
            pendingVel.y = 0f;
            motor.PendingVelError = pendingVel;
        }

        /// <summary>
        /// Takes a bullet push the server reported, on the tick the server flew it. The live
        /// hull gets the whole velocity now, and every history slot from that tick on is
        /// rewritten as if the motor had known. Samples from before the push still match the
        /// old slots and samples from after it match the new ones, so neither pulls the hull
        /// back. The short distance the server hull has already covered is left to the
        /// position correction, which respects contacts.
        /// </summary>
        /// <param name="tick">First server tick whose flight step starts with the push.</param>
        /// <param name="push">Planar velocity the server added.</param>
        /// <param name="keep">Fraction of the push each flight step leaves.</param>
        internal static void ReceiveServerPush(
            ref ShipRemoteMotorState motor,
            DynamicBuffer<ShipRemoteMotorHistoryElement> history,
            uint tick,
            float3 push,
            float keep)
        {
            push.y = 0f;
            float speed = math.length(push);
            int capacity = ShipRemoteMotorHistoryElement.Capacity;
            if (motor.Valid == 0 || motor.Holding != 0 || speed <= 1e-4f || history.Length != capacity)
                return;

            var pushTick = new NetworkTick(tick);
            int ticksFlown = new NetworkTick(motor.IntegratedTick).TicksSince(pushTick);
            // Older than the ring: the samples already carry it.
            if (ticksFlown >= capacity || ticksFlown <= -capacity)
                return;

            // Kept on its tick so a contact replay from an older sample lands it again.
            int slot = (int)(tick % (uint)capacity);
            ShipRemoteMotorHistoryElement pushed = history[slot];
            if (pushed.Tick != tick)
                pushed = new ShipRemoteMotorHistoryElement { Tick = tick };
            pushed.PushVX += push.x;
            pushed.PushVZ += push.z;
            history[slot] = pushed;

            // Not flown yet. The step that reaches this tick adds it.
            if (ticksFlown < 0)
                return;

            // The flight step cuts speed at a ceiling. Rewrite with the same cut, or a hit
            // past it reads as extra speed the server never had and gets blended back out.
            float ceiling = motor.Territory.LastAppliedMaxSpeed * ShipPhysicsDriveLogic.ExplosiveCeilingMul;
            bool sampleHasIt = !IsBefore(motor.SampleTick, tick);
            float3 inSample = float3.zero;
            NetworkTick at = pushTick;
            for (int i = 0; i <= ticksFlown; i++, at.Increment())
            {
                // Each step the server flew has already faded it a little.
                push *= keep;
                uint atTick = at.TickIndexForValidTick;
                if (sampleHasIt && atTick == motor.SampleTick)
                    inSample = push;
                int atSlot = (int)(atTick % (uint)capacity);
                ShipRemoteMotorHistoryElement entry = history[atSlot];
                if (entry.Valid == 0 || entry.Tick != atTick)
                    continue;
                push = AddUnderCeiling(new float3(entry.VX, 0f, entry.VZ), push, ceiling);
                entry.VX += push.x;
                entry.VZ += push.z;
                history[atSlot] = entry;
            }

            push = AddUnderCeiling(motor.Velocity, push, ceiling);
            motor.Velocity += push;
            // A sample from this tick on already brought the push.
            if (!sampleHasIt)
            {
                motor.HitPush += push;
                return;
            }

            push = inSample;
            speed = math.length(push);
            if (speed <= 1e-4f)
                return;

            // --- A sample with the push in it was scored first ---
            // Its velocity error already held this push and has started to blend in. Take
            // the push out of what is pending, and take back the part that was blended, or
            // the hull would fly with both.
            float3 dir = push / speed;
            motor.PendingVelError -= push;
            float blended = math.clamp(math.dot(motor.PendingVelError, dir), -speed, 0f);
            float3 takeBack = dir * blended;
            motor.PendingVelError -= takeBack;
            motor.Velocity += takeBack;

            int live = (int)(motor.IntegratedTick % (uint)capacity);
            ShipRemoteMotorHistoryElement current = history[live];
            if (current.Valid == 0 || current.Tick != motor.IntegratedTick)
                return;
            current.VX += takeBack.x;
            current.VZ += takeBack.z;
            current.AppliedVX += takeBack.x;
            current.AppliedVZ += takeBack.z;
            history[live] = current;
        }

        /// <summary>
        /// The part of <paramref name="push"/> that is left once the total speed is held to
        /// <paramref name="ceiling"/>. A ceiling of 0 (no step flown yet) leaves it whole.
        /// </summary>
        static float3 AddUnderCeiling(float3 velocity, float3 push, float ceiling)
        {
            float3 total = velocity + push;
            float speed = math.length(total);
            if (ceiling <= 0f || speed <= ceiling)
                return push;
            return total * (ceiling / speed) - velocity;
        }

        /// <summary>
        /// Adds a push stored for <paramref name="tick"/> before the motor steps to it, the
        /// way the server hull starts that tick.
        /// </summary>
        internal static void AddRecordedPush(
            ref ShipRemoteMotorState motor,
            DynamicBuffer<ShipRemoteMotorHistoryElement> history,
            uint tick)
        {
            int capacity = ShipRemoteMotorHistoryElement.Capacity;
            if (history.Length != capacity)
                return;
            ShipRemoteMotorHistoryElement entry = history[(int)(tick % (uint)capacity)];
            if (entry.Tick != tick)
                return;
            var push = new float3(entry.PushVX, 0f, entry.PushVZ);
            motor.Velocity += push;
            motor.HitPush += push;
        }

        /// <summary>
        /// How much bullet push the live hull carries: what the server had at the sample, faded up
        /// to now, plus every push recorded since. Asked again on each sample, so a push this
        /// client never got a packet for is still flown like one.
        /// </summary>
        internal static float3 LiveHitPush(
            DynamicBuffer<ShipRemoteMotorHistoryElement> history,
            in ShipRemoteFlightSample sample,
            uint liveTick,
            float keep)
        {
            float3 push = sample.HitPush;
            int capacity = ShipRemoteMotorHistoryElement.Capacity;
            int ticks = new NetworkTick(liveTick).TicksSince(new NetworkTick(sample.Tick));
            if (history.Length != capacity || ticks >= capacity)
                return ticks > 0 ? float3.zero : push;

            var at = new NetworkTick(sample.Tick);
            for (int i = 0; i < ticks; i++)
            {
                at.Increment();
                uint tick = at.TickIndexForValidTick;
                ShipRemoteMotorHistoryElement entry = history[(int)(tick % (uint)capacity)];
                if (entry.Tick == tick)
                    push += new float3(entry.PushVX, 0f, entry.PushVZ);
                push = ShipPhysicsDriveLogic.FadeHitPush(push, keep);
            }

            return push;
        }

        /// <summary>
        /// Sums correction applied on history ticks strictly after <paramref name="sampleTick"/>
        /// and not after <paramref name="integratedTick"/>. Those steps are in the live pose
        /// and not in the sample-tick position.
        /// </summary>
        static void SumAppliedAfter(
            DynamicBuffer<ShipRemoteMotorHistoryElement> history,
            uint sampleTick,
            uint integratedTick,
            out float3 pos,
            out float yaw,
            out float3 vel)
        {
            pos = float3.zero;
            yaw = 0f;
            vel = float3.zero;
            int capacity = ShipRemoteMotorHistoryElement.Capacity;
            if (history.Length != capacity)
                return;

            for (int i = 0; i < capacity; i++)
            {
                ShipRemoteMotorHistoryElement entry = history[i];
                if (entry.Valid == 0)
                    continue;
                int afterSample = new NetworkTick(entry.Tick).TicksSince(new NetworkTick(sampleTick));
                if (afterSample <= 0 || afterSample >= capacity)
                    continue;
                int untilNow = new NetworkTick(integratedTick).TicksSince(new NetworkTick(entry.Tick));
                if (untilNow < 0)
                    continue;
                pos.x += entry.AppliedX;
                pos.z += entry.AppliedZ;
                yaw += entry.AppliedYaw;
                vel.x += entry.AppliedVX;
                vel.z += entry.AppliedVZ;
            }
        }

        /// <summary>Drops a cruise correction. Used on acquire and death.</summary>
        static void ClearCruiseCorrection(ref ShipRemoteMotorState motor)
        {
            motor.PendingPosError = float3.zero;
            motor.PendingYawError = 0f;
            motor.PendingVelError = float3.zero;
            motor.CorrectionVelocity = float3.zero;
            motor.StepPosX = 0f;
            motor.StepPosZ = 0f;
            motor.StepYaw = 0f;
            motor.StepVelX = 0f;
            motor.StepVelZ = 0f;
        }

        /// <summary>Signed shortest yaw delta, radians.</summary>
        static float DeltaYaw(float from, float to)
        {
            return WrapYaw(to - from);
        }

        /// <summary>Wraps a yaw into (-pi, pi].</summary>
        internal static float WrapYaw(float yaw)
        {
            const float TwoPi = math.PI * 2f;
            yaw %= TwoPi;
            if (yaw > math.PI)
                yaw -= TwoPi;
            else if (yaw <= -math.PI)
                yaw += TwoPi;
            return yaw;
        }

        /// <summary>True when this ring slot still holds <paramref name="tick"/>.</summary>
        static bool TryHistory(
            DynamicBuffer<ShipRemoteMotorHistoryElement> history,
            uint tick,
            out ShipRemoteMotorHistoryElement entry)
        {
            entry = default;
            int capacity = ShipRemoteMotorHistoryElement.Capacity;
            if (history.Length != capacity)
                return false;
            entry = history[(int)(tick % (uint)capacity)];
            return entry.Valid != 0 && entry.Tick == tick;
        }

        /// <summary>
        /// Writes the integrated pose into the slot for its tick.
        /// <paramref name="writeApplied"/> stores the correction from the step that just
        /// arrived at this tick. A rewrite of the current tick keeps the delta already there,
        /// and the heading the bounce saw, because the motor may already hold the twist.
        /// </summary>
        internal static void RecordHistory(
            DynamicBuffer<ShipRemoteMotorHistoryElement> history,
            in ShipRemoteMotorState motor,
            bool writeApplied)
        {
            int capacity = ShipRemoteMotorHistoryElement.Capacity;
            if (history.Length != capacity)
            {
                history.ResizeUninitialized(capacity);
                for (int i = 0; i < capacity; i++)
                    history[i] = default;
            }

            int slot = (int)(motor.IntegratedTick % (uint)capacity);
            ShipRemoteMotorHistoryElement previous = history[slot];
            float appliedX = motor.StepPosX;
            float appliedZ = motor.StepPosZ;
            float appliedYaw = motor.StepYaw;
            float appliedVx = motor.StepVelX;
            float appliedVz = motor.StepVelZ;
            float yaw = ShipRemoteFlightSample.YawFromRotation(motor.Rotation);
            float contactYaw = yaw;
            float turnStep = motor.TurnStep;
            if (!writeApplied && previous.Valid != 0 && previous.Tick == motor.IntegratedTick)
            {
                contactYaw = previous.ContactYaw;
                turnStep = previous.TurnStep;
                appliedX = previous.AppliedX;
                appliedZ = previous.AppliedZ;
                appliedYaw = previous.AppliedYaw;
                appliedVx = previous.AppliedVX;
                appliedVz = previous.AppliedVZ;
            }

            // A server push belongs to its tick, not to the pose. Every rewrite keeps it.
            bool sameTick = previous.Tick == motor.IntegratedTick;
            history[slot] = new ShipRemoteMotorHistoryElement
            {
                Valid = 1,
                Tick = motor.IntegratedTick,
                X = motor.Position.x,
                Z = motor.Position.z,
                Yaw = yaw,
                ContactYaw = contactYaw,
                TurnStep = turnStep,
                VX = motor.Velocity.x,
                VZ = motor.Velocity.z,
                AppliedX = appliedX,
                AppliedZ = appliedZ,
                AppliedYaw = appliedYaw,
                AppliedVX = appliedVx,
                AppliedVZ = appliedVz,
                ShipHits = motor.ShipHits,
                PushVX = sameTick ? previous.PushVX : 0f,
                PushVZ = sameTick ? previous.PushVZ : 0f,
            };
        }

        /// <summary>Drops the ring after a snap so a stale slot cannot correct the new pose.</summary>
        static void ClearHistory(DynamicBuffer<ShipRemoteMotorHistoryElement> history)
        {
            for (int i = 0; i < history.Length; i++)
                history[i] = default;
        }

        /// <summary>One shared motor step plus planar integration. Moon dock pins its own position.</summary>
        internal static void Advance(
            ref ShipRemoteMotorState motor,
            in ShipInput input,
            in ShipRemoteMotorHull hull,
            in ShipRemoteMotorStepContext step,
            double elapsed,
            in ShipAsteroidContactState asteroidContact)
        {
            if (hull.Turret.IsControlling || hull.Shock.IsActive(elapsed))
            {
                // A shocked hull still slides on the push of the shots that hit it.
                motor.HitPush = hull.Turret.IsControlling
                    ? float3.zero
                    : ShipPhysicsDriveLogic.FadeHitPush(motor.HitPush, step.HitPushKeep);
                motor.Velocity = motor.HitPush;
                motor.Position = ToroidalMapEcs.Wrap(
                    motor.Position + motor.Velocity * step.Dt, step.MapW, step.MapH);
                motor.Ship.OverdriveBurstActive = false;
                motor.TurnStep = 0f;
                // Pinned: do not keep last tick's correction in the render lead or the history slot.
                motor.CorrectionVelocity = float3.zero;
                motor.StepPosX = 0f;
                motor.StepPosZ = 0f;
                motor.StepYaw = 0f;
                motor.StepVelX = 0f;
                motor.StepVelZ = 0f;
                return;
            }

            var transform = LocalTransform.FromPositionRotationScale(motor.Position, motor.Rotation, math.max(0.01f, hull.Scale));
            var velocity = new PhysicsVelocity { Linear = motor.Velocity };
            velocity.Linear.y = 0f;
            var damping = default(PhysicsDamping);
            var moon = motor.MoonDock;
            var orbit = motor.Orbit;
            var territoryLatch = motor.Territory;
            var ship = motor.Ship;

            NativeArray<PlanetMotorSnapshot> planets = step.Planets;
            NativeArray<PlanetConnectionGraphLogic.RuntimeTriangle> territory = step.Territory;
            NativeArray<int> homeLevels = step.HomeLevels;
            float dt = step.Dt;
            float mapW = step.MapW;
            float mapH = step.MapH;
            ShipPhysicsDriveLogic.Step(
                input,
                hull.Config,
                ref moon,
                ref ship,
                ref velocity,
                ref motor.HitPush,
                ref damping,
                ref transform,
                ref orbit,
                ref territoryLatch,
                out motor.TurnStep,
                in planets,
                dt,
                mapW,
                mapH,
                elapsed,
                in territory,
                in homeLevels,
                step.MassPerGem,
                step.MassPerPerson,
                step.MassPerComponentSize,
                step.SpeedWeightPerMass,
                step.AccelSlowdownPerMass,
                step.TurnWeightPerMass,
                step.MinSpeed,
                step.MinAccel,
                step.MinTurn,
                step.BrakeDeceleration,
                step.BrakeSlowdownPerMass,
                step.HitPushKeep,
                skipMassTax: hull.Config.SkipMassTax != 0,
                isMegaShip: hull.IsMega,
                shipPhysicsRadius: hull.Radius,
                pointGuns: step.PointGuns,
                shipHullHalfExtents: hull.HalfExtents);

            float3 linear = velocity.Linear;
            linear.y = 0f;
            motor.Velocity = linear;
            motor.Rotation = transform.Rotation;
            motor.MoonDock = moon;
            motor.Orbit = orbit;
            motor.Territory = territoryLatch;
            motor.Ship = ship;

            float3 pos = transform.Position;
            if (!moon.IsFullyLanded && !moon.IsTakingOff && !ship.IsDead && !ship.AwaitingTeamSelection)
                pos += linear * dt;
            pos.y = 0f;
            motor.Position = ToroidalMapEcs.Wrap(pos, mapW, mapH);
            ApplyCruiseCorrection(ref motor, dt, mapW, mapH, asteroidContact);
        }

        /// <summary>
        /// Flies a cruise sample error out after the shared motor step. Position error
        /// becomes extra velocity along the server offset in this same integration.
        /// A small miss stays on the cruise cap. A large miss raises that cap and still
        /// does not jump to the sample. Velocity error blends in slowly, faster when the
        /// speed miss is large. Yaw error becomes a capped yaw rate. The pending vectors shrink by
        /// exactly the amount applied, position via the toroidal shortest offset, so the
        /// next sample does not apply that distance again. Dead, team-select, and a pinned
        /// moon dock skip the bias. The extra velocity is not written into
        /// <see cref="ShipRemoteMotorState.Velocity"/> — that stays the flight model so the
        /// next velocity sample is not fighting a correction we baked in.
        /// </summary>
        static void ApplyCruiseCorrection(
            ref ShipRemoteMotorState motor,
            float dt,
            float mapW,
            float mapH,
            in ShipAsteroidContactState hullContact)
        {
            motor.StepPosX = 0f;
            motor.StepPosZ = 0f;
            motor.StepYaw = 0f;
            motor.StepVelX = 0f;
            motor.StepVelZ = 0f;
            motor.CorrectionVelocity = float3.zero;

            if (dt <= 0f)
                return;
            if (motor.Ship.IsDead || motor.Ship.AwaitingTeamSelection)
                return;
            if (motor.MoonDock.IsFullyLanded || motor.MoonDock.IsTakingOff)
                return;

            float gain = 1f / math.max(CorrectTime, 1e-4f);

            float3 posErr = motor.PendingPosError;
            posErr.y = 0f;
            float errLen = math.length(posErr);
            if (errLen > 1e-5f)
            {
                float3 target = ToroidalMapEcs.Wrap(motor.Position + posErr, mapW, mapH);
                float3 corrVel = posErr * gain;
                float corrSpeed = math.length(corrVel);
                float posCap = PositionCorrectSpeedCap(errLen);
                if (corrSpeed > posCap)
                    corrVel *= posCap / corrSpeed;
                float3 posStep = corrVel * dt;
                float stepLen = math.length(posStep);
                if (stepLen > errLen && stepLen > 1e-8f)
                    posStep *= errLen / stepLen;

                // The server sample can still sit inside the other hull for a tick.
                // Sliding along the contact is fine. Stepping through it is what
                // glued the two ships back together after the bounce.
                if (hullContact.InContactHull != 0)
                {
                    float3 n = hullContact.HullOutwardNormal;
                    n.y = 0f;
                    if (math.lengthsq(n) > 1e-8f)
                    {
                        n = math.normalize(n);
                        float into = math.dot(posStep, n);
                        if (into < 0f)
                            posStep -= n * into;
                    }
                }

                motor.Position = ToroidalMapEcs.Wrap(motor.Position + posStep, mapW, mapH);
                float3 remain = ToroidalMapEcs.ShortestOffsetXZ(motor.Position, target, mapW, mapH);
                remain.y = 0f;
                motor.PendingPosError = remain;
                motor.CorrectionVelocity = posStep / dt;
                motor.StepPosX = posStep.x;
                motor.StepPosZ = posStep.z;
            }

            float3 velErr = motor.PendingVelError;
            velErr.y = 0f;
            float vBlend = 1f - math.exp(-VelocitySharpness(math.length(velErr)) * math.max(0f, dt));
            float3 velStep = velErr * vBlend;
            motor.Velocity += velStep;
            motor.Velocity.y = 0f;
            float3 velRemain = velErr - velStep;
            velRemain.y = 0f;
            motor.PendingVelError = velRemain;
            motor.StepVelX = velStep.x;
            motor.StepVelZ = velStep.z;

            float yawErr = motor.PendingYawError;
            if (math.abs(yawErr) > 1e-6f)
            {
                float yawCap = YawCorrectRateCap(math.abs(yawErr));
                float yawRate = math.clamp(yawErr * gain, -yawCap, yawCap);
                float yawStep = yawRate * dt;
                if (math.abs(yawStep) > math.abs(yawErr))
                    yawStep = yawErr;
                float yaw = ShipRemoteFlightSample.YawFromRotation(motor.Rotation) + yawStep;
                motor.Rotation = quaternion.RotateY(WrapYaw(yaw));
                motor.PendingYawError = WrapYaw(yawErr - yawStep);
                motor.StepYaw = yawStep;
            }
        }

        /// <summary>
        /// Extra speed cap for a position miss. Small gaps stay on the cruise cap.
        /// Larger gaps rise toward the fast cap and still point at the server pose.
        /// </summary>
        static float PositionCorrectSpeedCap(float errLen)
        {
            if (errLen <= CruiseCorrectDistance)
                return MaxPositionCorrectSpeed;
            float span = math.max(1e-4f, FastCorrectDistance - CruiseCorrectDistance);
            float t = math.saturate((errLen - CruiseCorrectDistance) / span);
            return math.lerp(MaxPositionCorrectSpeed, MaxFastPositionCorrectSpeed, t);
        }

        /// <summary>Velocity blend rate. A large speed miss catches the server direction sooner.</summary>
        static float VelocitySharpness(float speedErr)
        {
            if (speedErr <= MaxPositionCorrectSpeed)
                return VelocityCorrectSharpness;
            float t = math.saturate((speedErr - MaxPositionCorrectSpeed) / FastCorrectDistance);
            return math.lerp(VelocityCorrectSharpness, FastVelocityCorrectSharpness, t);
        }

        /// <summary>Yaw rate cap. A large facing miss turns faster and still takes the short way.</summary>
        static float YawCorrectRateCap(float absYawErr)
        {
            if (absYawErr <= CruiseYawError)
                return MaxYawCorrectRate;
            float span = math.max(1e-4f, FastYawError - CruiseYawError);
            float t = math.saturate((absYawErr - CruiseYawError) / span);
            return math.lerp(MaxYawCorrectRate, MaxFastYawCorrectRate, t);
        }

        /// <summary>
        /// Drawn pose: the motor pose plus whatever is left of a contact replay's correction.
        /// </summary>
        internal static void PublishDisplay(ref ShipRemoteMotorState motor, float mapW, float mapH)
        {
            motor.DisplayPosition = ToroidalMapEcs.Wrap(motor.Position + motor.DisplayOffset, mapW, mapH);
            motor.DisplayRotation = math.mul(quaternion.RotateY(motor.DisplayYawOffset), motor.Rotation);
        }

        /// <summary>
        /// Holds the drawn hull where it was after a replay moved the motor under it.
        /// <see cref="EaseDisplay"/> then walks it over. Past <see cref="SnapDistance"/> the old
        /// place is not worth easing from, and the hull is drawn on the motor at once.
        /// </summary>
        internal static void KeepDrawnPose(
            ref ShipRemoteMotorState motor,
            float3 drawnPosition,
            float drawnYaw,
            float mapW,
            float mapH)
        {
            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(motor.Position, drawnPosition, mapW, mapH);
            offset.y = 0f;
            bool keep = math.lengthsq(offset) <= SnapDistance * SnapDistance;
            motor.DisplayOffset = keep ? offset : float3.zero;
            motor.DisplayYawOffset = keep
                ? DeltaYaw(ShipRemoteFlightSample.YawFromRotation(motor.Rotation), drawnYaw)
                : 0f;
        }

        /// <summary>One tick of easing the drawn hull onto the motor.</summary>
        static void EaseDisplay(ref ShipRemoteMotorState motor, float dt)
        {
            float keep = math.exp(-DisplayEaseSharpness * dt);
            motor.DisplayOffset *= keep;
            motor.DisplayYawOffset *= keep;
        }

        /// <summary>
        /// Writes the motor pose and the integrated velocity. Does not add PhysicsVelocity.
        /// Collision reads this, so it is not the eased pose that <c>ShipVisualSyncSystem</c> draws.
        /// Leaves <see cref="LocalTransform.Scale"/> alone — hull size comes from
        /// <c>ShipStatApplySystem</c>.
        /// </summary>
        internal static void ApplyPose(
            ref LocalTransform transform,
            ref ShipRemoteMotorState motor,
            ref ComponentLookup<ShipKinematics> kinematics,
            Entity entity)
        {
            transform.Position = motor.Position;
            transform.Rotation = motor.Rotation;

            if (!kinematics.HasComponent(entity))
                return;
            var kin = kinematics[entity];
            kin.Velocity = motor.Velocity;
            kinematics[entity] = kin;
        }
    }

    /// <summary>Per-hull constants for one remote motor step.</summary>
    internal struct ShipRemoteMotorHull
    {
        public ShipMotorConfig Config;
        public ShipElectricShockState Shock;
        public ShipTurretControlState Turret;
        public float Scale;
        /// <summary>World planar hull radius, or -1 when there is no collider yet.</summary>
        public float Radius;
        /// <summary>World XZ half-size of the covering box, or zero when there is no collider yet.</summary>
        public float2 HalfExtents;
        public bool IsMega;
    }

    /// <summary>
    /// World data every remote motor step on this tick shares. The motor and the contact
    /// replay both build it here, so a replayed step flies the same way a live one does.
    /// </summary>
    internal struct ShipRemoteMotorStepContext : System.IDisposable
    {
        [ReadOnly] public NativeArray<PlanetMotorSnapshot> Planets;
        /// <summary>Owned by <see cref="PlanetConnectionGraphCache"/>. Not disposed here.</summary>
        [ReadOnly] public NativeArray<PlanetConnectionGraphLogic.RuntimeTriangle> Territory;
        [ReadOnly] public NativeArray<int> HomeLevels;
        // --- Mass tax, copied because Burst cannot read ShipCargoMobilitySettings ---
        public float MassPerGem;
        public float MassPerPerson;
        public float MassPerComponentSize;
        public float SpeedWeightPerMass;
        public float AccelSlowdownPerMass;
        public float TurnWeightPerMass;
        public float MinSpeed;
        public float MinAccel;
        public float MinTurn;
        public float BrakeDeceleration;
        public float BrakeSlowdownPerMass;
        /// <summary>Fraction of a hit's push left after one step.</summary>
        public float HitPushKeep;
        public bool PointGuns;
        public float Dt;
        public float MapW;
        public float MapH;

        /// <summary>Gathers planets, territory, and live tuning. The caller disposes it this tick.</summary>
        public static ShipRemoteMotorStepContext Create(
            ref SystemState state,
            float dt,
            float mapW,
            float mapH,
            double elapsed)
        {
            // Same gather as owner prediction. Full ToEntityArray Crash!!! under quarantine.
            var planets = ClientJoinSettleCache.TransformQuarantine || ClientJoinSettleCache.Settling
                ? PlanetMotorSnapshotCollection.CollectFromClientRegistry(ref state, Allocator.Temp)
                : PlanetMotorSnapshotCollection.Collect(ref state, Allocator.Temp);
            var territory = PlanetConnectionGraphCache.GetRuntimeTrianglesNative(
                PlanetConnectionGraphSide.Client,
                planets.AsArray(),
                elapsed);
            // TempJob: a job cannot take Allocator.Temp containers, not even with Run.
            var homeLevels = new NativeArray<int>(6, Allocator.TempJob);
            PlanetConnectionGraphCache.CopyHomeLevels(PlanetConnectionGraphSide.Client, ref homeLevels);
            NativeArray<PlanetMotorSnapshot> planetArray = planets.ToArray(Allocator.TempJob);
            planets.Dispose();
            ShipCargoMobilitySettings mobility = ShipCargoMobilitySettingsCache.ResolveOrDefault();
            return new ShipRemoteMotorStepContext
            {
                Planets = planetArray,
                Territory = territory,
                HomeLevels = homeLevels,
                MassPerGem = mobility.massPerGem,
                MassPerPerson = mobility.massPerPerson,
                MassPerComponentSize = mobility.massPerComponentSize,
                SpeedWeightPerMass = mobility.speedWeightPerMass,
                AccelSlowdownPerMass = mobility.accelSlowdownPerMass,
                TurnWeightPerMass = mobility.turnWeightPerMass,
                MinSpeed = mobility.minSpeed,
                MinAccel = mobility.minAccel,
                MinTurn = mobility.minTurn,
                // Live space-brake asset — remotes must match owner prediction / server drive.
                BrakeDeceleration = ShipMassLogic.ResolveBrakeDeceleration(),
                BrakeSlowdownPerMass = mobility.brakeSlowdownPerMass,
                HitPushKeep = ShipBulletRecoilLogic.ResolveHitPushKeep(dt),
                PointGuns = TitanOrbitDebugFlags.RegularShipGunsPoint,
                Dt = dt,
                MapW = mapW,
                MapH = mapH,
            };
        }

        public void Dispose()
        {
            Planets.Dispose();
            HomeLevels.Dispose();
        }
    }

    /// <summary>
    /// One predicted pose in the remote motor's ring. Client-only, not ghosted.
    /// Slot is <c>Tick % Capacity</c>. <see cref="Valid"/> is 0 until that slot is written.
    /// Stored outside the chunk: a ring this long would crowd the ship archetype.
    /// </summary>
    [InternalBufferCapacity(0)]
    public struct ShipRemoteMotorHistoryElement : IBufferElementData
    {
        /// <summary>
        /// Ticks kept, about half a second at 60 Hz. A sample or a rollback older than this has
        /// no pose to compare or bounce against. 16 ran out at roughly 230 ms of delay.
        /// </summary>
        public const int Capacity = 32;

        /// <summary>1 after <see cref="Tick"/> was written.</summary>
        public byte Valid;

        /// <summary>Integrated server tick this pose belongs to.</summary>
        public uint Tick;

        /// <summary>Canonical X at <see cref="Tick"/>.</summary>
        public float X;

        /// <summary>Canonical Z at <see cref="Tick"/>.</summary>
        public float Z;

        /// <summary>
        /// Planar yaw in radians at the end of <see cref="Tick"/>, including any twist from a
        /// ship hit. Server samples are scored against this.
        /// </summary>
        public float Yaw;

        /// <summary>
        /// Planar yaw in radians that <see cref="Tick"/>'s ship contact solve used, before the
        /// twist. Rollback replays the hit with this heading so the local ship gets the same bounce.
        /// </summary>
        public float ContactYaw;

        /// <summary><see cref="ShipRemoteMotorState.TurnStep"/> on <see cref="Tick"/>. Goes with <see cref="ContactYaw"/>.</summary>
        public float TurnStep;

        /// <summary>Planar velocity X at <see cref="Tick"/>.</summary>
        public float VX;

        /// <summary>Planar velocity Z at <see cref="Tick"/>.</summary>
        public float VZ;

        /// <summary>Position correction applied on the step that arrived at <see cref="Tick"/>, X.</summary>
        public float AppliedX;

        /// <summary>Position correction applied on the step that arrived at <see cref="Tick"/>, Z.</summary>
        public float AppliedZ;

        /// <summary>Yaw correction applied on the step that arrived at <see cref="Tick"/>, radians.</summary>
        public float AppliedYaw;

        /// <summary>Velocity correction blended in on the step that arrived at <see cref="Tick"/>, X.</summary>
        public float AppliedVX;

        /// <summary>Velocity correction blended in on the step that arrived at <see cref="Tick"/>, Z.</summary>
        public float AppliedVZ;

        /// <summary>
        /// Velocity a bullet hit added on the server at the start of <see cref="Tick"/>, X.
        /// Set even when <see cref="Valid"/> is 0, for a tick the motor has not reached.
        /// </summary>
        public float PushVX;

        /// <summary>Velocity a bullet hit added on the server at the start of <see cref="Tick"/>, Z.</summary>
        public float PushVZ;

        /// <summary><see cref="ShipRemoteMotorState.ShipHits"/> at the end of <see cref="Tick"/>.</summary>
        public byte ShipHits;
    }

    /// <summary>
    /// Client-only integrated remote pose. Not ghosted. Presentation reads the display
    /// fields, which match <see cref="Position"/> except just after a contact replay, while
    /// <see cref="DisplayOffset"/> eases out. The next motor step continues
    /// from <see cref="Position"/> and <see cref="Velocity"/>.
    /// </summary>
    public struct ShipRemoteMotorState : IComponentData
    {
        /// <summary>Server tick of the last flight sample this motor has already scored.</summary>
        public uint SampleTick;

        /// <summary>Server tick the integrated pose corresponds to.</summary>
        public uint IntegratedTick;

        /// <summary>Unscaled time when this pose was written. Presentation coasts until the next tick.</summary>
        public float IntegratedUnscaledTime;

        /// <summary>Integrated planar position (motor truth).</summary>
        public float3 Position;

        /// <summary>Integrated rotation.</summary>
        public quaternion Rotation;

        /// <summary>Integrated planar velocity. Flight model only; cruise position correction is separate.</summary>
        public float3 Velocity;

        /// <summary>Part of <see cref="Velocity"/> from bullet hits, like <see cref="ShipKinematics.HitPush"/>.</summary>
        public float3 HitPush;

        /// <summary>
        /// Position error still to fly out, as a toroidal offset from <see cref="Position"/>
        /// toward the server. Replaced by each cruise sample, not stacked.
        /// </summary>
        public float3 PendingPosError;

        /// <summary>Yaw error still to fly out, radians, shortest direction.</summary>
        public float PendingYawError;

        /// <summary>Velocity error still to blend in.</summary>
        public float3 PendingVelError;

        /// <summary>
        /// Extra planar velocity applied for the position error on the last step.
        /// Presentation adds this to the one-tick lead. Not part of <see cref="Velocity"/>.
        /// </summary>
        public float3 CorrectionVelocity;

        /// <summary>
        /// Client tick of the last bounce that discarded the integrated pose. Cruise samples
        /// older than this are not stored; their history no longer matches the live hull.
        /// 0 until that happens.
        /// </summary>
        public uint CorrectionTrustTick;

        /// <summary>
        /// Client tick of the last contact with another ship. A sample older than this is
        /// replayed forward through the contact. Rocks, planets, and shields do not set it.
        /// 0 until that happens.
        /// </summary>
        public uint ShipContactTick;

        /// <summary>
        /// 1 when this tick's new sample is from before <see cref="ShipContactTick"/>.
        /// <see cref="ShipDeterministicTickSystem"/> replays the hull from it on the same tick.
        /// </summary>
        public byte ReplayContact;

        /// <summary>
        /// Ship hits this pose already holds, counted like <see cref="ShipKinematics.ShipHits"/>.
        /// Starts from the sample's count and goes up with each hit this client works out.
        /// </summary>
        public byte ShipHits;

        /// <summary>
        /// Yaw the hull's own turn added on the last step, radians, like
        /// <see cref="ShipKinematics.TurnStep"/>. A network correction is not part of it, because
        /// that must not press on another ship.
        /// </summary>
        public float TurnStep;

        /// <summary>Position correction applied by the last <see cref="ShipRemoteMotorSystem"/> step, X.</summary>
        public float StepPosX;

        /// <summary>Position correction applied by the last step, Z.</summary>
        public float StepPosZ;

        /// <summary>Yaw correction applied by the last step, radians.</summary>
        public float StepYaw;

        /// <summary>Velocity correction applied by the last step, X.</summary>
        public float StepVelX;

        /// <summary>Velocity correction applied by the last step, Z.</summary>
        public float StepVelZ;

        /// <summary>Drawn position. <see cref="Position"/> plus <see cref="DisplayOffset"/>.</summary>
        public float3 DisplayPosition;

        /// <summary>Drawn rotation. <see cref="Rotation"/> plus <see cref="DisplayYawOffset"/>.</summary>
        public quaternion DisplayRotation;

        /// <summary>What is left of the last contact replay's move, as an offset from <see cref="Position"/>. Drawing only.</summary>
        public float3 DisplayOffset;

        /// <summary>What is left of the last contact replay's turn, radians. Drawing only.</summary>
        public float DisplayYawOffset;

        /// <summary>Local copy so a replay can drain energy without writing the ghost.</summary>
        public ShipState Ship;

        /// <summary>Local moon-dock progress across steps. The ghost copy stays the snapshot.</summary>
        public ShipMoonDockState MoonDock;

        /// <summary>Local orbit flags across steps.</summary>
        public ShipOrbitState Orbit;

        /// <summary>Territory latch rebuilt by the motor. Not ghosted.</summary>
        public ShipTerritoryBoostLatch Territory;

        /// <summary>1 while the hull is dead or waiting on a team, so presentation does not coast the wreck.</summary>
        public byte Holding;

        /// <summary>1 after the first sample has been applied.</summary>
        public byte Valid;
    }
}
