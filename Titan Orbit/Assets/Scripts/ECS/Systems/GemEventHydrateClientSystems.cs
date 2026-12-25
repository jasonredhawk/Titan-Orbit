using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Client: consume gem event RPCs and hydrate local crystals (no gem ghosts).
    /// Copies payloads out of the receive query, destroys the RPC entities, then Instantiates.
    /// World: ClientSimulation.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation | WorldSystemFilterFlags.ThinClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial struct GemEventRpcClientSystem : ISystem
    {
        struct PendingSpawn
        {
            public GemSpawnRecipe Recipe;
        }

        struct PendingBurst
        {
            public float3 Origin;
            public float Remaining;
            public uint Seed;
            public float SpawnServerTime;
            public GemVisualTint Tint;
            public int ExclusiveClaimNetworkId;
        }

        struct PendingConsume
        {
            public int SpawnId;
            public int CollectorNetworkId;
            public byte Tint;
            public float Amount;
        }

        /// <summary>Consumes inbound gem RPCs every client tick.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            var destroyEcb = new EntityCommandBuffer(Allocator.Temp);
            var spawns = new NativeList<PendingSpawn>(8, Allocator.Temp);
            var bursts = new NativeList<PendingBurst>(4, Allocator.Temp);
            var consumed = new NativeList<PendingConsume>(8, Allocator.Temp);
            var values = new NativeList<int2>(4, Allocator.Temp);
            var valueAmounts = new NativeList<float>(4, Allocator.Temp);
            var locks = new NativeList<GemTractorLockRpc>(4, Allocator.Temp);
            var catchUps = new NativeList<GemCatchUpRpc>(8, Allocator.Temp);

            foreach (var (rpc, reqEntity) in SystemAPI.Query<RefRO<GemSpawnRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>().WithEntityAccess())
            {
                var r = rpc.ValueRO;
                r.Position.y = 0f;
                spawns.Add(new PendingSpawn { Recipe = GemNetNotify.ToRecipe(r) });
                destroyEcb.DestroyEntity(reqEntity);
            }

            foreach (var (rpc, reqEntity) in SystemAPI.Query<RefRO<GemBurstRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>().WithEntityAccess())
            {
                var r = rpc.ValueRO;
                r.Origin.y = 0f;
                bursts.Add(new PendingBurst
                {
                    Origin = r.Origin,
                    Remaining = r.RemainingValue,
                    Seed = r.Seed,
                    SpawnServerTime = r.SpawnServerTime,
                    Tint = (GemVisualTint)r.IsBonus,
                    ExclusiveClaimNetworkId = r.ExclusiveClaimNetworkId,
                });
                destroyEcb.DestroyEntity(reqEntity);
            }

            foreach (var (rpc, reqEntity) in SystemAPI.Query<RefRO<GemConsumedRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>().WithEntityAccess())
            {
                var r = rpc.ValueRO;
                consumed.Add(new PendingConsume
                {
                    SpawnId = r.SpawnId,
                    CollectorNetworkId = r.CollectorNetworkId,
                    Tint = r.Tint,
                    Amount = r.Amount,
                });
                destroyEcb.DestroyEntity(reqEntity);
            }

            foreach (var (rpc, reqEntity) in SystemAPI.Query<RefRO<GemValueChangedRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>().WithEntityAccess())
            {
                values.Add(new int2(rpc.ValueRO.SpawnId, 0));
                valueAmounts.Add(rpc.ValueRO.RemainingValue);
                destroyEcb.DestroyEntity(reqEntity);
            }

            foreach (var (rpc, reqEntity) in SystemAPI.Query<RefRO<GemTractorLockRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>().WithEntityAccess())
            {
                locks.Add(rpc.ValueRO);
                destroyEcb.DestroyEntity(reqEntity);
            }

            foreach (var (rpc, reqEntity) in SystemAPI.Query<RefRO<GemCatchUpRpc>>()
                         .WithAll<ReceiveRpcCommandRequest>().WithEntityAccess())
            {
                catchUps.Add(rpc.ValueRO);
                destroyEcb.DestroyEntity(reqEntity);
            }

            destroyEcb.Playback(em);
            destroyEcb.Dispose();

            Entity gemPrefab = Entity.Null;
            if (SystemAPI.TryGetSingleton<GamePrefabs>(out var prefabs))
                gemPrefab = prefabs.Gem;

            bool haveNetworkClock = PlanetGemMoonOrbitClock.TryGetElapsedSeconds(em, out float now);
            if (gemPrefab != Entity.Null && haveNetworkClock)
            {
                ClientLocalGemSpawn.FlushDeferred(em, gemPrefab, now);

                for (int i = 0; i < catchUps.Length; i++)
                    ClientLocalGemSpawn.SpawnFromCatchUp(em, gemPrefab, catchUps[i]);

                for (int i = 0; i < bursts.Length; i++)
                {
                    var b = bursts[i];
                    float elapsed = GemClientSimStepper.CoastElapsedSeconds(em, now, b.SpawnServerTime);
                    ClientLocalGemSpawn.SpawnBurst(
                        em, gemPrefab, b.Origin, b.Remaining, b.Seed, b.SpawnServerTime, b.Tint, elapsed,
                        b.ExclusiveClaimNetworkId);
                }

                for (int i = 0; i < spawns.Length; i++)
                {
                    var recipe = spawns[i].Recipe;
                    float elapsed = GemClientSimStepper.CoastElapsedSeconds(em, now, recipe.SpawnServerTime);
                    ClientLocalGemSpawn.SpawnFromRecipe(em, gemPrefab, recipe, elapsed);
                }
            }
            else if (gemPrefab != Entity.Null)
            {
                // Clock is not ready — do not IntegrateElapsed against World.Time.
                for (int i = 0; i < catchUps.Length; i++)
                    ClientLocalGemSpawn.DeferCatchUp(catchUps[i]);
                for (int i = 0; i < bursts.Length; i++)
                {
                    var b = bursts[i];
                    ClientLocalGemSpawn.DeferBurst(
                        b.Origin, b.Remaining, b.Seed, b.SpawnServerTime, b.Tint, b.ExclusiveClaimNetworkId);
                }

                for (int i = 0; i < spawns.Length; i++)
                    ClientLocalGemSpawn.DeferSpawn(spawns[i].Recipe);
            }

            for (int i = 0; i < valueAmounts.Length; i++)
                ClientLocalGemSpawn.ApplyValueChanged(em, values[i].x, valueAmounts[i]);

            // Lock first so a same-tick consume can keep the crystal for the suck-in.
            for (int i = 0; i < locks.Length; i++)
                ClientLocalGemSpawn.ApplyTractorLock(em, locks[i]);

            bool playCollectSfx = !state.WorldUnmanaged.IsThinClient();
            for (int i = 0; i < consumed.Length; i++)
            {
                var c = consumed[i];
                // Tractor lock already started a wing suck-in. Hull / wing-tip scoops
                // have only this consume RPC — pull those crystals to ship center.
                if (c.CollectorNetworkId != 0)
                    ClientLocalGemSpawn.TryBeginHullScoopPresentation(
                        em, c.SpawnId, c.CollectorNetworkId);
                ClientLocalGemSpawn.Consume(em, c.SpawnId);
                if (playCollectSfx)
                    GemCollectSfxBuffer.Push(c.CollectorNetworkId, c.Tint, c.Amount);
            }

            spawns.Dispose();
            bursts.Dispose();
            consumed.Dispose();
            values.Dispose();
            valueAmounts.Dispose();
            locks.Dispose();
            catchUps.Dispose();
        }
    }

    /// <summary>
    /// Client: legacy primary-wing velocity chase for an in-flight <see cref="GemMotionState.PhaseTractor"/>
    /// snapshot. Committed locks (<see cref="GemMotionState.PhaseCommitted"/>) and
    /// <see cref="GemCapturePresentation"/> gems are a no-op — the server already captured them.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(GemEventRpcClientSystem))]
    [UpdateBefore(typeof(GemClientMotionSystem))]
    public partial struct GemClientTractorPullSystem : ISystem
    {
        /// <summary>Overwrites velocity toward the locked wing after deploy is ready.</summary>
        public void OnUpdate(ref SystemState state)
        {
            if (!GemClientSimStepper.TryGetSteps(state.EntityManager, out _, out _))
                return;

            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH) &&
                SystemAPI.TryGetSingleton<MapStateSingleton>(out var mapState) &&
                ToroidalMapEcs.IsValidMapSize(mapState.MapWidth, mapState.MapHeight))
            {
                mapW = mapState.MapWidth;
                mapH = mapState.MapHeight;
                ToroidalMapEcs.SetMapSize(mapW, mapH);
            }

            if (!ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                return;

            float nowServerTime = PlanetGemMoonOrbitClock.GetElapsedSecondsOrFallback(
                state.EntityManager, SystemAPI.Time.ElapsedTime);
            int simHz = PlanetGemMoonOrbitClock.FallbackSimulationHz;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate) &&
                tickRate.SimulationTickRate > 0)
                simHz = tickRate.SimulationTickRate;

            var em = state.EntityManager;
            var shipByNetId = new NativeHashMap<int, Entity>(8, Allocator.Temp);
            foreach (var (owner, shipEntity) in SystemAPI
                         .Query<RefRO<GhostOwner>>()
                         .WithAll<ShipTag, ShipState, LocalTransform>()
                         .WithEntityAccess())
            {
                int id = owner.ValueRO.NetworkId;
                if (id > 0)
                    shipByNetId.TryAdd(id, shipEntity);
            }

            foreach (var (motion, gemState, transform, kinematics) in SystemAPI
                         .Query<RefRW<GemMotionState>, RefRO<GemState>, RefRO<LocalTransform>, RefRW<GemKinematics>>()
                         .WithAll<GemTag, ClientSeedHydratedGem>()
                         .WithNone<GemCapturePresentation>())
            {
                int shipId = motion.ValueRO.TractorShipId;
                if (shipId == 0)
                    continue;
                if (motion.ValueRO.Phase == GemMotionState.PhaseCommitted)
                    continue;
                if (gemState.ValueRO.IsConsumed)
                    continue;
                if (!GemTractorBeamMath.IsDeployPullReady(
                        motion.ValueRO.TractorLockTick,
                        motion.ValueRO.TractorExtendDuration,
                        nowServerTime,
                        simHz))
                    continue;
                if (!shipByNetId.TryGetValue(shipId, out Entity shipEntity) || !em.Exists(shipEntity))
                    continue;

                var shipTransform = em.GetComponentData<LocalTransform>(shipEntity);
                var ship = em.GetComponentData<ShipState>(shipEntity);
                int shipLevel = math.max(1, ship.ShipLevel);
                bool inOrbit = em.HasComponent<ShipOrbitState>(shipEntity) &&
                               em.GetComponentData<ShipOrbitState>(shipEntity).InOrbitRing;

                int wingIndex = motion.ValueRO.TractorWingIndex;
                float3 pullTarget = shipTransform.Position;
                float pullSpeed = GemTractorBeamMath.MinGameplayPullSpeed;
                if (em.HasBuffer<ShipWingTractorBeamElement>(shipEntity))
                {
                    var wings = em.GetBuffer<ShipWingTractorBeamElement>(shipEntity);
                    if (wingIndex >= 0 && wingIndex < wings.Length)
                    {
                        pullTarget = ShipWingTractorBeamPose.GetWorldPosition(shipTransform, wings[wingIndex]);
                        ShipWingTractorBeamPose.GetTractorParams(
                            wings[wingIndex], shipLevel, inOrbit, out _, out pullSpeed);
                    }
                }

                float3 toWing = GemTractorBeamMath.ToroidalDirection(
                    transform.ValueRO.Position, pullTarget, mapW, mapH);
                if (math.lengthsq(toWing) < 0.0001f)
                    continue;

                var kin = kinematics.ValueRO;
                kin.Velocity = toWing * math.max(pullSpeed, GemTractorBeamMath.MinGameplayPullSpeed);
                kinematics.ValueRW = kin;
                if (motion.ValueRO.Phase != GemMotionState.PhaseTractor)
                {
                    var m = motion.ValueRO;
                    m.Phase = GemMotionState.PhaseTractor;
                    motion.ValueRW = m;
                }
            }

            shipByNetId.Dispose();
        }
    }

    /// <summary>
    /// Client: same coast integrator as the server so hydrated gems keep moving without snapshots.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(GemEventRpcClientSystem))]
    public partial struct GemClientMotionSystem : ISystem
    {
        /// <summary>Integrates velocity + tumble, then wraps XZ.</summary>
        public void OnUpdate(ref SystemState state)
        {
            if (!GemClientSimStepper.TryGetSteps(state.EntityManager, out int steps, out float dt))
                return;

            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            bool haveMap = ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH);
            if (!haveMap &&
                SystemAPI.TryGetSingleton<MapStateSingleton>(out var mapState) &&
                ToroidalMapEcs.IsValidMapSize(mapState.MapWidth, mapState.MapHeight))
            {
                mapW = mapState.MapWidth;
                mapH = mapState.MapHeight;
                haveMap = true;
                ToroidalMapEcs.SetMapSize(mapW, mapH);
            }

            var motionLookup = SystemAPI.GetComponentLookup<GemMotionState>(false);
            foreach (var (kinematics, transform, entity) in SystemAPI
                         .Query<RefRW<GemKinematics>, RefRW<LocalTransform>>()
                         .WithAll<GemTag, ClientSeedHydratedGem>()
                         .WithNone<GemCapturePresentation>()
                         .WithEntityAccess())
            {
                var kin = kinematics.ValueRO;
                bool underTractor = false;
                bool hasMotion = motionLookup.HasComponent(entity);
                GemMotionState motionRo = default;
                if (hasMotion)
                {
                    motionRo = motionLookup[entity];
                    if (motionRo.Phase == GemMotionState.PhaseCommitted)
                        continue;
                    underTractor = motionRo.Phase == GemMotionState.PhaseTractor &&
                                   motionRo.TractorShipId != 0;
                    if (motionRo.Phase == GemMotionState.PhaseTractor && motionRo.TractorShipId == 0)
                    {
                        motionRo.Phase = GemMotionState.PhaseCoast;
                        motionLookup[entity] = motionRo;
                    }
                }

                var lt = transform.ValueRO;
                float3 pos = lt.Position;
                quaternion rot = lt.Rotation;
                float3 vel = kin.Velocity;
                float3 ang = kin.AngularVelocity;
                byte phase = hasMotion ? motionRo.Phase : GemMotionState.PhaseCoast;

                for (int s = 0; s < steps; s++)
                {
                    GemMotionLogic.IntegrateStep(
                        ref pos,
                        ref rot,
                        ref vel,
                        ref ang,
                        ref phase,
                        underTractor,
                        dt,
                        settings.LinearDamping,
                        settings.AngularDamping,
                        settings.StopSpeedThreshold,
                        mapW,
                        mapH,
                        haveMap);
                }

                lt.Position = pos;
                lt.Rotation = rot;
                transform.ValueRW = lt;
                kinematics.ValueRW = new GemKinematics { Velocity = vel, AngularVelocity = ang };

                if (!hasMotion || underTractor)
                    continue;
                if (motionRo.Phase == phase)
                    continue;
                motionRo.Phase = phase;
                motionLookup[entity] = motionRo;
            }

            GemClientSimStepper.Commit(state.EntityManager);
        }
    }

    /// <summary>
    /// Client: slide a committed gem along the shortest toroidal offset to the locking wing
    /// or hull center, then hide it. Cargo was already credited. No per-tick pose from the server.
    /// Map size comes from <see cref="MapStateSingleton"/> / <see cref="ToroidalMapEcs"/>.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(GemClientMotionSystem))]
    [UpdateBefore(typeof(GemClientLifetimeSystem))]
    public partial struct GemCapturePresentationSystem : ISystem
    {
        NativeList<int> _finish;
        NativeList<Entity> _finishWithoutId;
        NativeHashMap<int, Entity> _ships;

        /// <summary>Allocates the ship lookup and the finish lists once.</summary>
        public void OnCreate(ref SystemState state)
        {
            _finish = new NativeList<int>(8, Allocator.Persistent);
            _finishWithoutId = new NativeList<Entity>(4, Allocator.Persistent);
            _ships = new NativeHashMap<int, Entity>(16, Allocator.Persistent);
            state.RequireForUpdate<GemCapturePresentation>();
        }

        /// <summary>Releases the persistent lists.</summary>
        public void OnDestroy(ref SystemState state)
        {
            if (_finish.IsCreated)
                _finish.Dispose();
            if (_finishWithoutId.IsCreated)
                _finishWithoutId.Dispose();
            if (_ships.IsCreated)
                _ships.Dispose();
        }

        /// <summary>
        /// Tractor captures hold through beam extend and cone widen, then slide to the wing.
        /// Hull scoops skip that hold and ease to ship center. Tractor timing uses the same
        /// ServerTick clock as <see cref="GemTractorBeamMath.ComputeDeployElapsedSeconds"/>.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            _finish.Clear();
            _finishWithoutId.Clear();
            _ships.Clear();

            foreach (var (owner, shipEntity) in SystemAPI
                         .Query<RefRO<GhostOwner>>()
                         .WithAll<ShipTag, LocalTransform>()
                         .WithEntityAccess())
            {
                int id = owner.ValueRO.NetworkId;
                if (id > 0)
                    _ships.TryAdd(id, shipEntity);
            }

            bool haveMap = ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH);
            if (!haveMap &&
                SystemAPI.TryGetSingleton<MapStateSingleton>(out var mapState) &&
                ToroidalMapEcs.IsValidMapSize(mapState.MapWidth, mapState.MapHeight))
            {
                mapW = mapState.MapWidth;
                mapH = mapState.MapHeight;
                haveMap = true;
                ToroidalMapEcs.SetMapSize(mapW, mapH);
            }

            float dt = SystemAPI.Time.DeltaTime;
            var em = state.EntityManager;
            int simHz = PlanetGemMoonOrbitClock.FallbackSimulationHz;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate) &&
                tickRate.SimulationTickRate > 0)
                simHz = tickRate.SimulationTickRate;
            bool haveClock = PlanetGemMoonOrbitClock.TryGetElapsedSeconds(
                em, out float nowServer, includeTickFraction: true);

            foreach (var (presentation, transform, gemState, entity) in SystemAPI
                         .Query<RefRW<GemCapturePresentation>, RefRW<LocalTransform>, RefRO<GemState>>()
                         .WithAll<GemTag, ClientSeedHydratedGem>()
                         .WithEntityAccess())
            {
                int spawnId = gemState.ValueRO.SpawnId;
                var present = presentation.ValueRO;

                if (!haveMap ||
                    !_ships.TryGetValue(present.ShipNetworkId, out Entity shipEntity) ||
                    !em.Exists(shipEntity))
                {
                    QueueFinish(spawnId, entity);
                    continue;
                }

                var shipTransform = em.GetComponentData<LocalTransform>(shipEntity);
                float elapsed;
                float travel;
                float finishAt;
                float3 target;

                if (present.ToHullCenter != 0)
                {
                    // Close-range scoop: pull immediately to the hull origin.
                    present.Elapsed += dt;
                    elapsed = present.Elapsed;
                    float duration = present.Duration > 0.0001f
                        ? present.Duration
                        : ClientLocalGemSpawn.HullScoopSuckSeconds;
                    travel = math.saturate(elapsed / duration);
                    travel = travel * travel * (3f - 2f * travel);
                    finishAt = duration;
                    target = shipTransform.Position;
                }
                else
                {
                    float extend = present.Duration > 0.0001f
                        ? present.Duration
                        : GemTractorBeamMath.MinExtendDuration;
                    uint lockTick = 0;
                    if (em.HasComponent<GemMotionState>(entity))
                    {
                        var motion = em.GetComponentData<GemMotionState>(entity);
                        lockTick = motion.TractorLockTick;
                        if (motion.TractorExtendDuration > 0.0001f)
                            extend = motion.TractorExtendDuration;
                    }

                    // Beam line + cone use this same elapsed. Gem stays put until that animation finishes.
                    if (haveClock && lockTick != 0)
                        elapsed = GemTractorBeamMath.ComputeDeployElapsedSeconds(lockTick, nowServer, simHz);
                    else
                    {
                        present.Elapsed += dt;
                        elapsed = present.Elapsed;
                    }

                    float deployEnd = GemTractorBeamMath.ComputeDeployTotalDuration(extend);
                    finishAt = GemTractorBeamMath.ComputeCaptureHoldSeconds(extend);
                    float suck = math.max(0.0001f, finishAt - deployEnd);
                    travel = elapsed <= deployEnd
                        ? 0f
                        : math.saturate((elapsed - deployEnd) / suck);

                    target = shipTransform.Position;
                    if (em.HasBuffer<ShipWingTractorBeamElement>(shipEntity))
                    {
                        var wings = em.GetBuffer<ShipWingTractorBeamElement>(shipEntity);
                        int wingIndex = present.WingIndex;
                        if (wingIndex >= 0 && wingIndex < wings.Length)
                            target = ShipWingTractorBeamPose.GetWorldPosition(shipTransform, wings[wingIndex]);
                    }
                }

                float3 offset = ToroidalMapEcs.ShortestOffsetXZ(
                    present.StartPosition, target, mapW, mapH);
                float3 pos = present.StartPosition + offset * travel;
                pos.y = present.StartPosition.y;
                pos = ToroidalMapEcs.Wrap(pos, mapW, mapH);

                var lt = transform.ValueRO;
                lt.Position = pos;
                transform.ValueRW = lt;
                present.Elapsed = elapsed;
                presentation.ValueRW = present;

                if (elapsed >= finishAt - 0.0001f)
                    QueueFinish(spawnId, entity);
            }

            for (int i = 0; i < _finish.Length; i++)
                ClientLocalGemSpawn.FinishCapture(em, _finish[i]);
            for (int i = 0; i < _finishWithoutId.Length; i++)
            {
                Entity entity = _finishWithoutId[i];
                if (em.Exists(entity))
                    em.DestroyEntity(entity);
            }
        }

        void QueueFinish(int spawnId, Entity entity)
        {
            if (spawnId != 0)
                _finish.Add(spawnId);
            else
                _finishWithoutId.Add(entity);
        }
    }

    /// <summary>
    /// Client: expire hydrated gems after the same lifetime the server uses.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(GemCapturePresentationSystem))]
    public partial struct GemClientLifetimeSystem : ISystem
    {
        /// <summary>Destroys local gems whose elapsed life exceeds settings.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            settings.ClampCounts();
            float lifetime = settings.GemLifetimeSeconds;
            float now = PlanetGemMoonOrbitClock.GetElapsedSecondsOrFallback(
                state.EntityManager, SystemAPI.Time.ElapsedTime);
            var em = state.EntityManager;
            var expire = new NativeList<int>(8, Allocator.Temp);

            foreach (var gemState in SystemAPI
                         .Query<RefRO<GemState>>()
                         .WithAll<GemTag, ClientSeedHydratedGem>()
                         .WithNone<GemCapturePresentation>())
            {
                if (gemState.ValueRO.IsConsumed)
                    continue;
                float spawnTime = gemState.ValueRO.SpawnServerTime;
                if (spawnTime <= 0f)
                    continue;
                if (now - spawnTime < lifetime)
                    continue;
                expire.Add(gemState.ValueRO.SpawnId);
            }

            for (int i = 0; i < expire.Length; i++)
                ClientLocalGemSpawn.Consume(em, expire[i]);
            expire.Dispose();
        }
    }

    /// <summary>
    /// Client: hide crystals the local hull has been overlapping long enough that a real
    /// server scoop would already have sent <see cref="GemConsumedRpc"/>. Leftover visuals
    /// (lost consume, burst-settings extra, clock-parked pose) stay on screen otherwise.
    /// Cargo-full ships leave live gems alone — a full hold does not scoop, so those
    /// crystals are still on the server. Pickup never splits a gem into a leftover.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(GemClientLifetimeSystem))]
    public partial struct GemClientOrphanHideSystem : ISystem
    {
        const float OrphanOverlapSeconds = 0.5f;
        const float MinGemAgeSeconds = 0.6f;

        NativeHashMap<int, float> _overlap;
        EntityQuery _localShipQuery;

        /// <summary>Allocates the overlap accumulator and caches the local-ship query.</summary>
        public void OnCreate(ref SystemState state)
        {
            _overlap = new NativeHashMap<int, float>(16, Allocator.Persistent);
            _localShipQuery = state.GetEntityQuery(
                ComponentType.ReadOnly<LocalPlayerShipTag>(),
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<LocalTransform>());
        }

        /// <summary>Releases the overlap accumulator.</summary>
        public void OnDestroy(ref SystemState state)
        {
            if (_overlap.IsCreated)
                _overlap.Dispose();
        }

        /// <summary>Consumes local leftovers after a sustained absorb-zone overlap.</summary>
        public void OnUpdate(ref SystemState state)
        {
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
            {
                if (_overlap.IsCreated)
                    _overlap.Clear();
                return;
            }

            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH) &&
                SystemAPI.TryGetSingleton<MapStateSingleton>(out var mapState) &&
                ToroidalMapEcs.IsValidMapSize(mapState.MapWidth, mapState.MapHeight))
            {
                mapW = mapState.MapWidth;
                mapH = mapState.MapHeight;
                ToroidalMapEcs.SetMapSize(mapW, mapH);
            }

            if (!ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                return;

            var em = state.EntityManager;
            if (!TryGetLocalShip(
                    em, _localShipQuery, out Entity shipEntity, out var shipState, out var shipTransform))
            {
                _overlap.Clear();
                return;
            }

            if (shipState.IsDead || shipState.AwaitingTeamSelection)
            {
                _overlap.Clear();
                return;
            }

            if (shipState.GemCapacity - shipState.CurrentGems <= 0.001f)
            {
                _overlap.Clear();
                return;
            }

            int shipNetworkId = 0;
            if (em.HasComponent<GhostOwner>(shipEntity))
                shipNetworkId = em.GetComponentData<GhostOwner>(shipEntity).NetworkId;

            float now = PlanetGemMoonOrbitClock.GetElapsedSecondsOrFallback(
                em, SystemAPI.Time.ElapsedTime);
            float dt = SystemAPI.Time.DeltaTime;
            var pickupSettings = TractorBeamSettingsCache.ResolveOrDefault();
            bool hasWings = em.HasBuffer<ShipWingTractorBeamElement>(shipEntity);
            DynamicBuffer<ShipWingTractorBeamElement> wings = default;
            if (hasWings)
                wings = em.GetBuffer<ShipWingTractorBeamElement>(shipEntity);
            float3 shipMove = float3.zero;
            if (em.HasComponent<ShipKinematics>(shipEntity))
                shipMove = em.GetComponentData<ShipKinematics>(shipEntity).Velocity * dt;
            var hullFootprint = ShipHullColliderLogic.ResolveCollectFootprint(
                em, shipEntity, shipTransform.Scale);

            // Match the server: for 3 seconds after the last hit, only the hull collider counts.
            // The stamp is this world's clock (ShipClientHullDamageClockSystem), not the server's.
            bool wingZones = hasWings;
            if (wingZones && em.HasComponent<ShipVitalsState>(shipEntity))
            {
                double lastHit = em.GetComponentData<ShipVitalsState>(shipEntity).LastHullDamageTime;
                wingZones = ShipDamageQuietPeriod.AllowsTractorBeams(SystemAPI.Time.ElapsedTime, lastHit);
            }

            var hide = new NativeList<int>(4, Allocator.Temp);
            var seen = new NativeHashSet<int>(16, Allocator.Temp);

            foreach (var (gemState, gemTransform) in SystemAPI
                         .Query<RefRO<GemState>, RefRO<LocalTransform>>()
                         .WithAll<GemTag, ClientSeedHydratedGem>()
                         .WithNone<GemCapturePresentation>())
            {
                int spawnId = gemState.ValueRO.SpawnId;
                if (spawnId == 0 || gemState.ValueRO.IsConsumed)
                    continue;

                seen.Add(spawnId);
                if (now - gemState.ValueRO.SpawnServerTime < MinGemAgeSeconds)
                    continue;
                if (GemSelfPickupBlock.IsPickupBlockedForShip(gemState.ValueRO, shipNetworkId, now))
                {
                    _overlap.Remove(spawnId);
                    continue;
                }

                if (!IsInsideAbsorbZone(
                        em,
                        shipEntity,
                        shipTransform,
                        gemTransform.ValueRO.Position,
                        gemState.ValueRO,
                        wingZones,
                        wings,
                        pickupSettings,
                        hullFootprint,
                        shipMove,
                        mapW,
                        mapH))
                {
                    _overlap.Remove(spawnId);
                    continue;
                }

                float accum = 0f;
                if (_overlap.TryGetValue(spawnId, out float prev))
                    accum = prev;
                accum += dt;
                _overlap[spawnId] = accum;
                if (accum >= OrphanOverlapSeconds)
                    hide.Add(spawnId);
            }

            if (_overlap.Count > seen.Count)
            {
                var stale = new NativeList<int>(4, Allocator.Temp);
                foreach (var kv in _overlap)
                {
                    if (!seen.Contains(kv.Key))
                        stale.Add(kv.Key);
                }

                for (int i = 0; i < stale.Length; i++)
                    _overlap.Remove(stale[i]);
                stale.Dispose();
            }

            for (int i = 0; i < hide.Length; i++)
            {
                _overlap.Remove(hide[i]);
                if (shipNetworkId != 0)
                    ClientLocalGemSpawn.TryBeginHullScoopPresentation(em, hide[i], shipNetworkId);
                ClientLocalGemSpawn.Consume(em, hide[i]);
            }

            hide.Dispose();
            seen.Dispose();
        }

        static bool TryGetLocalShip(
            EntityManager em,
            EntityQuery localShipQuery,
            out Entity shipEntity,
            out ShipState shipState,
            out LocalTransform shipTransform)
        {
            shipEntity = Entity.Null;
            shipState = default;
            shipTransform = default;
            if (localShipQuery.IsEmptyIgnoreFilter)
                return false;

            shipEntity = localShipQuery.GetSingletonEntity();
            shipState = em.GetComponentData<ShipState>(shipEntity);
            shipTransform = em.GetComponentData<LocalTransform>(shipEntity);
            return true;
        }

        static bool IsInsideAbsorbZone(
            EntityManager em,
            Entity shipEntity,
            in LocalTransform shipTransform,
            float3 gemPos,
            in GemState gemState,
            bool hasWings,
            DynamicBuffer<ShipWingTractorBeamElement> wings,
            TractorBeamSettings pickupSettings,
            in GemCollectMath.HullCollectFootprint hullFootprint,
            float3 shipMove,
            float mapW,
            float mapH)
        {
            if (hasWings)
            {
                float collectRadius = GemCollectMath.ResolveWingCollectRadius(
                    pickupSettings, gemState.Value, gemState.Size)
                    + CardEffectQuery.GetValue(em, shipEntity, CardEffectKind.GemPickupRadiusAdd);
                for (int wi = 0; wi < wings.Length; wi++)
                {
                    float3 wingPos = ShipWingTractorBeamPose.GetWorldPosition(shipTransform, wings[wi]);
                    if (GemTractorBeamMath.ToroidalDistance(gemPos, wingPos, mapW, mapH) <= collectRadius)
                        return true;
                }

                if (!pickupSettings.AlsoUseHullPickupWithWings)
                    return false;
            }

            float pad = GemCollectMath.ResolveHullSurfacePad(
                    pickupSettings, gemState.Value, gemState.Size)
                + CardEffectQuery.GetValue(em, shipEntity, CardEffectKind.GemPickupRadiusAdd);
            float3 hullPos = shipTransform.Position;
            float3 prevHull = ToroidalMapEcs.Wrap(hullPos - shipMove, mapW, mapH);
            return GemCollectMath.HullReachesGem(
                gemPos, hullPos, prevHull, shipTransform.Rotation,
                hullFootprint, pad, mapW, mapH);
        }
    }

    /// <summary>
    /// Client: destroy leftover ghost-prefab gems that never went through
    /// <see cref="ClientLocalGemSpawn"/>. Those crystals render but have no server pickup.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(GemEventRpcClientSystem))]
    public partial struct GemClientGhostLeftoverPurgeSystem : ISystem
    {
        /// <summary>Destroys non-hydrated gem Instantiates (keeps the baked prefab).</summary>
        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            var purge = new NativeList<int>(4, Allocator.Temp);
            var purgeEntities = new NativeList<Entity>(4, Allocator.Temp);

            foreach (var (gemState, gemEntity) in SystemAPI
                         .Query<RefRO<GemState>>()
                         .WithAll<GemTag>()
                         .WithNone<ClientSeedHydratedGem, Prefab>()
                         .WithEntityAccess())
            {
                int spawnId = gemState.ValueRO.SpawnId;
                if (spawnId != 0)
                    purge.Add(spawnId);
                else
                    purgeEntities.Add(gemEntity);
            }

            for (int i = 0; i < purge.Length; i++)
                ClientLocalGemSpawn.Consume(em, purge[i]);
            for (int i = 0; i < purgeEntities.Length; i++)
            {
                if (em.Exists(purgeEntities[i]))
                    em.DestroyEntity(purgeEntities[i]);
            }

            purge.Dispose();
            purgeEntities.Dispose();
        }
    }

    /// <summary>
    /// Server + client: strip leftover NetCode ghost identity from Instantiated gem prefabs
    /// so GhostSend / GhostUpdate never own event-hydrated crystals.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(GhostSendSystem))]
    public partial struct GemLocalGhostStripSystem : ISystem
    {
        EntityQuery _ghostedGems;

        /// <summary>Caches gems that still carry <see cref="GhostInstance"/>.</summary>
        public void OnCreate(ref SystemState state)
        {
            _ghostedGems = state.GetEntityQuery(
                ComponentType.ReadOnly<GemTag>(),
                ComponentType.ReadOnly<GhostInstance>());
        }

        /// <summary>Strips ghost identity from any Instantiated gem prefab leftovers.</summary>
        public void OnUpdate(ref SystemState state)
        {
            if (_ghostedGems.IsEmptyIgnoreFilter)
                return;

            var em = state.EntityManager;
            var entities = _ghostedGems.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
                ClientLocalMapBodySpawn.StripGhostNetworking(em, entities[i]);
            entities.Dispose();
        }
    }
}
