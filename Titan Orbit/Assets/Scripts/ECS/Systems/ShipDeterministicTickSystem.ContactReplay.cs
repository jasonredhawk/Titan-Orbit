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
    /// Client-only contact replay for other players' ships and AI ships.
    /// <para>
    /// A server sample is always a few ticks old. When a remote hull has touched another ship
    /// since that sample, its poses after the sample are the client's guess at the bounce, so
    /// the difference is not a small error to fly out. Here the hull is put on the sample and
    /// stepped forward to the current tick with the same motor and the same contact solve as
    /// live play. Every touching hull is stepped together, so a pileup pushes on itself the way
    /// it did on the server.
    /// </para>
    /// <para>
    /// The local ship takes part with the poses it was predicted at, and is not written:
    /// NetCode's own rollback corrects it. Nothing here runs on the server.
    /// </para>
    /// </summary>
    public partial struct ShipDeterministicTickSystem
    {
        /// <summary>
        /// Fastest two hulls are assumed to close (world units / second) when deciding which
        /// ships could reach a replayed hull inside the replay window.
        /// </summary>
        const float ReplayMaxClosingSpeed = 80f;

        /// <summary>Hulls being replayed this tick.</summary>
        NativeList<ReplayHull> _replayHulls;

        /// <summary>Shapes of every remote hull near the replay. Poses are filled in per tick.</summary>
        NativeList<ShipTickBody> _replayShapes;

        /// <summary>Rocks near the replay. Its own list, so a replay leaves the live rocks cached.</summary>
        RockField _replayRocks;

        /// <summary>The local ship as each recent tick's solve first saw it. Slot is <c>Tick % Length</c>.</summary>
        NativeArray<LocalPastBody> _localPast;

        struct ReplayHull
        {
            public Entity Entity;
            public ShipRemoteMotorState Motor;
            public ShipRemoteMotorHull Hull;
            public ShipInput Input;
            public uint SampleTick;
            /// <summary>Where the hull was drawn before the replay moved it.</summary>
            public float3 DrawnPosition;
            public float DrawnYaw;
            public uint TrustTick;
            public uint ShipContactTick;
        }

        struct LocalPastBody
        {
            public byte Valid;
            public uint Tick;
            public ShipTickBody Body;
        }

        void CreateReplayScratch()
        {
            _replayHulls = new NativeList<ReplayHull>(16, Allocator.Persistent);
            _replayShapes = new NativeList<ShipTickBody>(32, Allocator.Persistent);
            _replayRocks = RockField.Create(32);
            _localPast = new NativeArray<LocalPastBody>(
                ShipRemoteMotorHistoryElement.Capacity, Allocator.Persistent);
        }

        void DisposeReplayScratch()
        {
            if (_replayHulls.IsCreated)
                _replayHulls.Dispose();
            if (_replayShapes.IsCreated)
                _replayShapes.Dispose();
            _replayRocks.Dispose();
            if (_localPast.IsCreated)
                _localPast.Dispose();
        }

        /// <summary>
        /// Keeps the local ship's pose from before this tick's bounce. Rollback ticks call this
        /// too, so a corrected local path replaces the old guess before the replay reads it.
        /// </summary>
        void RememberLocalBody(uint tick, in ShipTickBody body)
        {
            _localPast[(int)(tick % (uint)_localPast.Length)] = new LocalPastBody
            {
                Valid = 1,
                Tick = tick,
                Body = body,
            };
        }

        /// <summary>
        /// Replays every hull <see cref="ShipRemoteMotorSystem"/> flagged this tick from its
        /// server sample to <paramref name="tick"/>. The last step is motor only: the live
        /// solve that follows does that tick's bounce. Map size is the caller's resolved torus.
        /// </summary>
        void ReplayTouchedRemotes(
            ref SystemState state,
            uint tick,
            float dt,
            float mapW,
            float mapH,
            ShipCargoMobilitySettings mobility)
        {
            if (!SystemAPI.TryGetSingleton(out NetworkTime networkTime) || !networkTime.ServerTick.IsValid)
                return;

            CollectReplayHulls(ref state, tick);
            if (_replayHulls.Length == 0)
                return;

            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double elapsed = PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false);

            var now = new NetworkTick(tick);
            int longest = 0;
            for (int h = 0; h < _replayHulls.Length; h++)
                longest = math.max(longest, now.TicksSince(new NetworkTick(_replayHulls[h].SampleTick)));

            CollectReplayShapes(ref state, longest, dt, mapW, mapH, mobility);
            CollectReplayRocks(ref state, longest, dt, mapW, mapH);

            var histories = SystemAPI.GetBufferLookup<ShipRemoteMotorHistoryElement>(false);
            var rockContacts = SystemAPI.GetComponentLookup<ShipAsteroidContactState>(false);
            var ships = SystemAPI.GetComponentLookup<ShipState>(true);
            var megas = SystemAPI.GetComponentLookup<MegaShipState>(true);
            var motorConfigs = SystemAPI.GetComponentLookup<ShipMotorConfig>(true);
            var loadouts = SystemAPI.GetComponentLookup<ShipLoadoutState>(true);
            var territory = SystemAPI.GetComponentLookup<ShipTerritoryBoostLatch>(true);
            var rockSettings = AsteroidSettingsCache.ResolveOrDefault();
            rockSettings.ClampValues();

            for (int h = 0; h < _replayHulls.Length; h++)
            {
                ReplayHull hull = _replayHulls[h];
                // The contact flags belong to the guess being replaced.
                if (rockContacts.HasComponent(hull.Entity))
                    rockContacts[hull.Entity] = default;
                ShipRemoteMotorSystem.RecordHistory(histories[hull.Entity], in hull.Motor, writeApplied: true);
            }

            var step = ShipRemoteMotorStepContext.Create(ref state, dt, mapW, mapH, elapsed);
            for (int back = longest - 1; back >= 0; back--)
            {
                NetworkTick replayTick = now;
                replayTick.Subtract((uint)back);
                uint q = replayTick.TickIndexForValidTick;
                double at = elapsed - back * (double)dt;

                for (int h = 0; h < _replayHulls.Length; h++)
                {
                    ReplayHull hull = _replayHulls[h];
                    if (replayTick.TicksSince(new NetworkTick(hull.SampleTick)) <= 0)
                        continue;
                    ShipAsteroidContactState rock = rockContacts.HasComponent(hull.Entity)
                        ? rockContacts[hull.Entity]
                        : default;
                    if (rock.PunchThrough != 0)
                        rock.InContact = 0;
                    ShipRemoteMotorSystem.AddRecordedPush(ref hull.Motor, histories[hull.Entity], q);
                    ShipRemoteMotorSystem.Advance(ref hull.Motor, in hull.Input, in hull.Hull, in step, at, in rock);
                    hull.Motor.IntegratedTick = q;
                    ShipRemoteMotorSystem.RecordHistory(histories[hull.Entity], in hull.Motor, writeApplied: true);
                    _replayHulls[h] = hull;
                }

                if (back == 0)
                    break;

                _simTick = q;
                GatherReplayBodies(histories, replayTick, dt, mapW, mapH);
                ResetSolveScratch();
                SolveNearbyPairs(mapW, mapH, dt);
                SolveNearbyAsteroids(
                    ref _replayRocks,
                    mapW, mapH, dt, rockSettings.BounceRestitution, rockSettings.CollisionMassPerSize,
                    megas, motorConfigs, ships, loadouts, territory, rockContacts);
                SolveRemoteWorldWalls(ref state, mapW, mapH, rockSettings.BounceRestitution, at, ships);

                for (int i = 0; i < _bodies.Length; i++)
                {
                    int h = _bodies[i].Replay - 1;
                    if (h < 0)
                        continue;
                    if (ReadSolvedPose(i, dt, mapW, mapH, out float3 pos, out float3 vel, out float yaw))
                    {
                        ReplayHull hull = _replayHulls[h];
                        ApplyRemoteHit(ref hull.Motor, i, pos, vel, yaw, mapW, mapH);
                        PatchRemoteHistory(histories[hull.Entity], in hull.Motor);
                        _replayHulls[h] = hull;
                    }

                    PublishRemoteAsteroidContact(i, _bodies[i].Entity, rockContacts);
                }

                // Hits from an earlier tick were already reported when they happened.
                _overlaps.Clear();
                _asteroidContacts.Clear();
            }

            step.Dispose();
            _simTick = tick;
            WriteReplayHulls(ref state, mapW, mapH);
        }

        /// <summary>Puts each flagged hull on its server sample.</summary>
        void CollectReplayHulls(ref SystemState state, uint tick)
        {
            _replayHulls.Clear();
            var ships = SystemAPI.GetComponentLookup<ShipState>(true);
            var moons = SystemAPI.GetComponentLookup<ShipMoonDockState>(true);
            var orbits = SystemAPI.GetComponentLookup<ShipOrbitState>(true);
            var shocks = SystemAPI.GetComponentLookup<ShipElectricShockState>(true);
            var turrets = SystemAPI.GetComponentLookup<ShipTurretControlState>(true);
            var motorConfigs = SystemAPI.GetComponentLookup<ShipMotorConfig>(true);
            var megas = SystemAPI.GetComponentLookup<MegaShipState>(true);
            var colliders = SystemAPI.GetComponentLookup<PhysicsCollider>(true);

            // A predicted hull has PhysicsVelocity. The local ship can still carry a motor from
            // the idle cinematic, and that one must not be replayed.
            foreach (var (motorState, sample, transform, entity) in SystemAPI
                         .Query<RefRO<ShipRemoteMotorState>, RefRO<ShipRemoteFlightSample>, RefRO<LocalTransform>>()
                         .WithAll<ShipTag, ShipState, ShipRemoteMotorHistoryElement>()
                         .WithNone<PhysicsVelocity, Prefab>()
                         .WithEntityAccess())
            {
                ShipRemoteMotorState motor = motorState.ValueRO;
                if (motor.Valid == 0 || motor.ReplayContact == 0)
                    continue;
                ShipRemoteFlightSample flight = sample.ValueRO;
                int gap = new NetworkTick(tick).TicksSince(new NetworkTick(flight.Tick));
                if (gap <= 0 || gap >= ShipRemoteMotorHistoryElement.Capacity)
                    continue;

                var hull = new ReplayHull
                {
                    Entity = entity,
                    SampleTick = flight.Tick,
                    Input = flight.ToFlightInput(),
                    DrawnPosition = motor.DisplayPosition,
                    DrawnYaw = ShipRemoteFlightSample.YawFromRotation(motor.DisplayRotation),
                    TrustTick = motor.CorrectionTrustTick,
                    ShipContactTick = motor.ShipContactTick,
                    Hull = new ShipRemoteMotorHull
                    {
                        Config = motorConfigs.HasComponent(entity) ? motorConfigs[entity] : default,
                        Shock = shocks.HasComponent(entity) ? shocks[entity] : default,
                        Turret = turrets.HasComponent(entity) ? turrets[entity] : default,
                        Scale = transform.ValueRO.Scale,
                        Radius = colliders.HasComponent(entity)
                            ? ShipPhysicsDriveLogic.MeasurePhysicsHullRadiusXZ(colliders[entity], transform.ValueRO)
                            : -1f,
                        IsMega = megas.HasComponent(entity) && megas[entity].IsMega,
                    },
                };
                ShipRemoteMotorSystem.AssignSamplePose(
                    ref motor, in flight, ships[entity],
                    moons.HasComponent(entity) ? moons[entity] : default,
                    orbits.HasComponent(entity) ? orbits[entity] : default);
                hull.Motor = motor;
                _replayHulls.Add(hull);
            }
        }

        /// <summary>
        /// Shape and mass of every remote hull that could reach a replayed one, read once.
        /// Stays in network-id order, which is the order the server solves contacts in.
        /// </summary>
        void CollectReplayShapes(
            ref SystemState state,
            int longest,
            float dt,
            float mapW,
            float mapH,
            ShipCargoMobilitySettings mobility)
        {
            var kinematics = SystemAPI.GetComponentLookup<ShipKinematics>(true);
            var motorConfigs = SystemAPI.GetComponentLookup<ShipMotorConfig>(true);
            var ships = SystemAPI.GetComponentLookup<ShipState>(true);
            var owners = SystemAPI.GetComponentLookup<GhostOwner>(true);
            var radii = SystemAPI.GetComponentLookup<ShipPlanarHullRadius>(true);
            var colliders = SystemAPI.GetComponentLookup<PhysicsCollider>(true);
            var hulls = SystemAPI.GetComponentLookup<ShipHullColliderState>(true);

            float window = longest * dt * ReplayMaxClosingSpeed;
            _bodies.Clear();
            foreach (var (motorState, transform, shipState, entity) in SystemAPI
                         .Query<RefRO<ShipRemoteMotorState>, RefRO<LocalTransform>, RefRO<ShipState>>()
                         .WithAll<ShipTag, ShipRemoteMotorHistoryElement>()
                         .WithNone<PhysicsVelocity, Prefab>()
                         .WithEntityAccess())
            {
                if (motorState.ValueRO.Valid == 0
                    || shipState.ValueRO.IsDead
                    || shipState.ValueRO.AwaitingTeamSelection)
                    continue;

                int replay = 0;
                for (int h = 0; h < _replayHulls.Length && replay == 0; h++)
                {
                    if (_replayHulls[h].Entity == entity)
                        replay = h + 1;
                }

                AddBody(
                    ref _bodies, entity, transform.ValueRO, kinematics, motorConfigs,
                    ships, radii, colliders, hulls,
                    owners.HasComponent(entity) ? owners[entity].NetworkId : entity.Index,
                    mobility, write: replay != 0, integrate: false, dt, mapW, mapH,
                    remote: true, usePose: true, posePosition: motorState.ValueRO.Position);
                int last = _bodies.Length - 1;
                ShipTickBody shape = _bodies[last];
                shape.Replay = replay;
                _bodies[last] = shape;
                if (replay == 0 && !NearReplay(shape.Position, shape.Radius + window, mapW, mapH))
                    _bodies.RemoveAt(last);
            }

            SortByNetworkId(_bodies);
            _replayShapes.Clear();
            _replayShapes.AddRange(_bodies.AsArray());
        }

        /// <summary>Rocks a replayed hull could reach. A short list keeps each replayed tick cheap.</summary>
        void CollectReplayRocks(ref SystemState state, int longest, float dt, float mapW, float mapH)
        {
            float window = longest * dt * ReplayMaxClosingSpeed;
            int count = 0;
            foreach (var (rockState, rockTransform, rockEntity) in SystemAPI
                         .Query<RefRO<AsteroidState>, RefRO<LocalTransform>>()
                         .WithAll<AsteroidTag>()
                         .WithNone<Prefab>()
                         .WithEntityAccess())
            {
                if (rockState.ValueRO.IsDestroyed || rockState.ValueRO.Health <= 0.01f)
                    continue;
                float radius = BodyCollisionMath.GetAsteroidBodyRadiusWorld(rockTransform.ValueRO.Scale);
                if (!NearReplay(rockTransform.ValueRO.Position, radius + window, mapW, mapH))
                    continue;
                _replayRocks.Set(count++, new AsteroidTickBody
                {
                    Entity = rockEntity,
                    Position = rockTransform.ValueRO.Position,
                    Radius = radius,
                    Health = rockState.ValueRO.Health,
                    Size = rockState.ValueRO.Size,
                });
            }

            _replayRocks.Trim(count);
        }

        /// <summary>True when <paramref name="position"/> is within reach of any replayed hull's sample.</summary>
        bool NearReplay(float3 position, float reach, float mapW, float mapH)
        {
            for (int h = 0; h < _replayHulls.Length; h++)
            {
                float3 offset = ToroidalMapEcs.ShortestOffsetXZ(
                    _replayHulls[h].Motor.Position, position, mapW, mapH);
                offset.y = 0f;
                float hullReach = reach + math.max(0f, _replayHulls[h].Hull.Radius);
                if (math.lengthsq(offset) < hullReach * hullReach)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Bodies for one replayed tick. Replayed hulls use the pose just stepped. Other remotes
        /// and the local ship use the pose they had, and are not written.
        /// </summary>
        void GatherReplayBodies(
            BufferLookup<ShipRemoteMotorHistoryElement> histories,
            NetworkTick tick,
            float dt,
            float mapW,
            float mapH)
        {
            uint q = tick.TickIndexForValidTick;
            _bodies.Clear();
            for (int i = 0; i < _replayShapes.Length; i++)
            {
                ShipTickBody body = _replayShapes[i];
                int h = body.Replay - 1;
                if (h >= 0 && tick.TicksSince(new NetworkTick(_replayHulls[h].SampleTick)) > 0)
                {
                    ShipRemoteMotorState motor = _replayHulls[h].Motor;
                    body.Position = motor.Position;
                    body.Velocity = motor.Velocity;
                    body.Rotation = motor.Rotation;
                }
                else
                {
                    if (!TryReplayRemotePose(
                            histories, body.Entity, q, dt, mapW, mapH,
                            ref body.Position, ref body.Velocity, ref body.Rotation))
                        continue;
                    body.Write = 0;
                    body.Replay = 0;
                }

                body.PrePosition = ToroidalMapEcs.Wrap(body.Position - body.Velocity * dt, mapW, mapH);
                _bodies.Add(body);
            }

            LocalPastBody local = _localPast[(int)(q % (uint)_localPast.Length)];
            if (local.Valid != 0 && local.Tick == q)
            {
                local.Body.Write = 0;
                _bodies.Add(local.Body);
                SortByNetworkId(_bodies);
            }
        }

        /// <summary>Publishes the replayed hulls. The drawn pose stays put and eases over.</summary>
        void WriteReplayHulls(ref SystemState state, float mapW, float mapH)
        {
            var motors = SystemAPI.GetComponentLookup<ShipRemoteMotorState>(false);
            var transforms = SystemAPI.GetComponentLookup<LocalTransform>(false);
            var kinematics = SystemAPI.GetComponentLookup<ShipKinematics>(false);
            for (int h = 0; h < _replayHulls.Length; h++)
            {
                ReplayHull hull = _replayHulls[h];
                ShipRemoteMotorState motor = hull.Motor;
                motor.ReplayContact = 0;
                // Keep the later contact, live or replayed. Samples up to it still need a replay.
                if (motor.CorrectionTrustTick == 0
                    || ShipRemoteMotorSystem.IsBefore(motor.CorrectionTrustTick, hull.TrustTick))
                    motor.CorrectionTrustTick = hull.TrustTick;
                if (motor.ShipContactTick == 0
                    || ShipRemoteMotorSystem.IsBefore(motor.ShipContactTick, hull.ShipContactTick))
                    motor.ShipContactTick = hull.ShipContactTick;
                ShipRemoteMotorSystem.KeepDrawnPose(ref motor, hull.DrawnPosition, hull.DrawnYaw, mapW, mapH);
                ShipRemoteMotorSystem.PublishDisplay(ref motor, mapW, mapH);

                LocalTransform transform = transforms[hull.Entity];
                ShipRemoteMotorSystem.ApplyPose(ref transform, ref motor, ref kinematics, hull.Entity);
                transforms[hull.Entity] = transform;
                motors[hull.Entity] = motor;
            }
        }
    }
}
