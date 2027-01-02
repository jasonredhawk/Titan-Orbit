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
    /// Tunable constants for gem mining, pickup, deposit, and asteroid hit radii.
    /// Shared by <see cref="MiningSystem"/>, <see cref="GemPickupSystem"/>, and bullet collision.
    /// </summary>
    public static class GemEconomyConstants
    {
        /// <summary>
        /// Legacy aura (retired). Live mining uses hull + rock radius so a fly-by does
        /// not empty SizeSmallBias pebbles. Kept so older docs / callers still compile.
        /// </summary>
        public const float MiningRange = 6f;

        /// <summary>Float slack on hull+rock contact. Not a gameplay aura.</summary>
        public const float MiningContactPad = 0.05f;

        /// <summary>Gem value mined per second while in range.</summary>
        public const float MiningRate = 5f;

        /// <summary>
        /// Legacy hull-center radius. Live auto-collect uses the covering collider footprint
        /// (<see cref="GemCollectMath.HullReachesGem"/>), not this constant.
        /// </summary>
        public const float GemPickupRange = 2.5f;

        /// <summary>
        /// Collect gems near the wing tip when tractor-pulled or when a tip flies over a gem.
        /// Effective radius = WingCollectRadius + gem size pad (see TractorBeamSettings).
        /// Runtime override: <see cref="TractorBeamSettings.WingCollectRadius"/> /
        /// <see cref="TractorBeamSettings.GemSizeCollectFactor"/>.
        /// </summary>
        public const float GemWingCollectRadius = 0.65f;

        /// <summary>Legacy planet interaction radius (deposit uses moon dock instead).</summary>
        public const float PlanetInteractionRange = 20f;

        /// <summary>Multiplier on moon dock zone relative to moon visual size.</summary>
        public const float MoonDockRangeMultiplier = 2.2f;

        /// <summary>Landing progress threshold — 1.0 means fully docked on the gem moon.</summary>
        public const float MoonLandingCompleteThreshold = 0.999f;

        /// <summary>
        /// Ghost latch written when a moon landing cinematic starts. Clients treat a delay
        /// at this value as approach-finished so the shrink-to-surface animation can play.
        /// Entering a friendly moon orbit zone sets this immediately — it is not a wait.
        /// </summary>
        public const float MoonLandingApproachDelaySeconds = 0.5f;

        /// <summary>
        /// Seconds to force a departing hull from the moon's space-side surface to outside
        /// the drawn orbit zone. Matches the client takeoff cinematic.
        /// </summary>
        public const float MoonTakeoffDurationSeconds = 1f;

        /// <summary>
        /// Extra world units past the moon orbit shell so takeoff ends in open space
        /// (not on the planet-facing rim where orbit motor / moon body can recapture).
        /// </summary>
        public const float MoonTakeoffExitPadWorld = 1.15f;

        /// <summary>
        /// Small gap past moon-body contact at takeoff start so the first tick is not
        /// sitting inside the moon collider.
        /// </summary>
        public const float MoonTakeoffSurfaceStandoffWorld = 0.2f;

        /// <summary>
        /// Server + client deposit metronome period in seconds (one beat per second).
        /// [TITAN-ORBIT] Each beat moves <c>ShipLevel × PlanetLevel</c> gems (or leftover cargo).
        /// Ship 2 on planet 4 → 8 gems/sec. Deposit-speed cards still shorten this interval.
        /// </summary>
        public const float GemDepositBeatIntervalSeconds = 1f;

        /// <summary>
        /// Gems transferred on one deposit beat.
        /// Full loads use <c>shipLevel × planetLevel</c>; leftover cargo uses what remains so
        /// pitch / floating counts / Bank UI show the true amount — never a fake full chunk.
        /// </summary>
        /// <param name="shipLevel">Depositing ship level.</param>
        /// <param name="planetLevel">Planet receiving the gems (moon treasury or turret-pad owner).</param>
        /// <param name="currentGems">Cargo remaining on the ship right now.</param>
        /// <returns>Chunk size to move this beat (0 when empty).</returns>
        public static float GetDepositChunkAmount(float shipLevel, float planetLevel, float currentGems)
        {
            // --- One metronome load ---
            // [TITAN-ORBIT] Ship 2 × planet 4 → 8. Same ship with 3 cargo left → 3 (leftover pitch).
            float fullChunk = math.max(1f, shipLevel) * math.max(1f, planetLevel);
            return math.min(fullChunk, math.max(0f, currentGems));
        }

        /// <summary>
        /// Hold-V dump period: one cargo gem every half second while the key stays down.
        /// First eligible tick fires immediately (same prime as deposit).
        /// </summary>
        public const float VoluntaryGemExpelIntervalSeconds = 0.5f;

        /// <summary>
        /// Kills the random asteroid-burst shove on a cargo dump. The throw is the ship's
        /// velocity plus <see cref="GemExplosionSettings.VoluntaryExpelPower"/> along the nose.
        /// </summary>
        public const float VoluntaryGemExpelBurstSuppress = 0.01f;

        /// <summary>
        /// Cargo dumped on one V-key pulse: the square of the ship's level,
        /// or leftover hold if smaller. Level 1 → 1, level 2 → 4, level 3 → 9,
        /// level 4 → 16, level 5 → 25, level 6 → 36.
        /// </summary>
        /// <param name="shipLevel">Current hull level (1 = starter).</param>
        /// <param name="currentGems">Cargo remaining on the ship right now.</param>
        public static float GetVoluntaryExpelAmount(int shipLevel, float currentGems)
        {
            int level = math.max(1, shipLevel);
            float fullChunk = level * level;
            return math.min(fullChunk, math.max(0f, currentGems));
        }

        /// <summary>Smallest gem chunk worth spawning as an entity.</summary>
        public const float MinGemSpawnValue = 0.25f;

        /// <summary>
        /// Fallback explosion speed when <see cref="GemExplosionSettings"/> is missing.
        /// Prefer the ScriptableObject (Assets/Resources/GemExplosionSettings.asset).
        /// </summary>
        public const float AsteroidExplosionSpeed = GemExplosionMath.DefaultExplosionSpeed;

        /// <summary>Legacy fallback radius. Burst gems spawn at the origin; this is not a placement offset.</summary>
        public const float AsteroidExplosionRadius = GemExplosionMath.DefaultExplosionRadius;

        /// <summary>
        /// Fallback linear damping — prefer GemExplosionSettings.LinearDamping (original 0.5).
        /// </summary>
        public const float GemDragPerSecond = GemExplosionMath.DefaultLinearDamping;

        /// <summary>SgtPlanet base radius on <c>Asteroid.prefab</c>.</summary>
        public const float AsteroidMeshBaseRadius = 0.5f;

        /// <summary>Padding over mesh radius for displacement and slight aim forgiveness.</summary>
        public const float AsteroidHitRadiusScale = 1.1f;

        /// <summary>Floor for bullet segment tests against small asteroids.</summary>
        public const float MinAsteroidHitRadius = 0.15f;
    }

    /// <summary>
    /// Server: ships <b>touching</b> asteroids mine gems over time, spawning gem entities
    /// when chunks break off. Destroys asteroids when RemainingGems reaches zero.
    /// Range is hull + rock radius (map size from <see cref="MapStateSingleton"/>) —
    /// a 6u aura used to pop small-bias rocks as the ship flew past.
    /// Titans mine on hull contact the same way other ships do. Stowed turret hulls skip it.
    /// Each ship tests only asteroids in nearby map cells, not the whole field.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(AsteroidTerritorySystem))]
    public partial struct MiningSystem : ISystem
    {
        NativeList<MineRock> _rocks;
        NativeList<MineShip> _ships;
        NativeParallelMultiHashMap<int, int> _bins;
        int _binCapacity;

        struct MineRock
        {
            public Entity Entity;
            public float3 Position;
            public float Radius;
        }

        struct MineShip
        {
            public Entity Entity;
            public float3 Position;
            public float Radius;
            public ShipState State;
        }

        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<GamePrefabs>();
            _rocks = new NativeList<MineRock>(256, Allocator.Persistent);
            _ships = new NativeList<MineShip>(32, Allocator.Persistent);
            _bins = new NativeParallelMultiHashMap<int, int>(256, Allocator.Persistent);
            _binCapacity = 256;
        }

        public void OnDestroy(ref SystemState state)
        {
            if (_rocks.IsCreated)
                _rocks.Dispose();
            if (_ships.IsCreated)
                _ships.Dispose();
            if (_bins.IsCreated)
                _bins.Dispose();
        }

        public void OnUpdate(ref SystemState state)
        {
            if (!SystemAPI.TryGetSingleton<GamePrefabs>(out var prefabs) || prefabs.Gem == Entity.Null)
                return;

            float dt = SystemAPI.Time.DeltaTime;
            // [NETCODE] ServerTick seconds — matches client shrink / despawn (not World.Time).
            float spawnServerTime = PlanetGemMoonOrbitClock.GetElapsedSecondsOrFallback(
                state.EntityManager, SystemAPI.Time.ElapsedTime);
            // --- Map period (seam mining) ---
            // [TITAN-ORBIT] Prefer MapStateSingleton; skip tick if size is missing (never invent 1000).
            float preferredW = 0f;
            float preferredH = 0f;
            if (SystemAPI.TryGetSingleton<MapStateSingleton>(out var mapState) &&
                ToroidalMapEcs.IsValidMapSize(mapState.MapWidth, mapState.MapHeight))
            {
                preferredW = mapState.MapWidth;
                preferredH = mapState.MapHeight;
            }

            if (!ToroidalMapEcs.ResolveMapSize(preferredW, preferredH, out float mapW, out float mapH))
                return;
            if (ToroidalMapEcs.IsValidMapSize(preferredW, preferredH))
                ToroidalMapEcs.SetMapSize(mapW, mapH);

            var ecb = new EntityCommandBuffer(Allocator.Temp);
            bool haveRoles = SystemAPI.TryGetSingleton<ShipCommandRoleSnapshot>(out var roles);

            // --- Home planet levels for territory gem bonus (GemBonusSettings percent × homeLevel) ---
            // [TITAN-ORBIT] Same formula as NGO MiningSystem when ship's team is in TerritoryTeamsMask.
            var homeLevels = new NativeArray<int>(6, Allocator.Temp);
            foreach (var planet in SystemAPI.Query<RefRO<PlanetState>>().WithAll<PlanetTag, HomePlanetTag>())
            {
                if (planet.ValueRO.Ownership == TeamId.None || !planet.ValueRO.IsHomePlanet)
                    continue;
                int idx = (int)planet.ValueRO.Ownership;
                if (idx >= 0 && idx < homeLevels.Length)
                    homeLevels[idx] = math.max(1, planet.ValueRO.PlanetLevel);
            }

            var asteroidLookup = SystemAPI.GetComponentLookup<AsteroidState>(false);
            var turretLookup = SystemAPI.GetComponentLookup<ShipTurretControlState>(true);
            var ghostLookup = SystemAPI.GetComponentLookup<GhostOwner>(true);

            // --- One pass over rocks, then only ships in neighboring cells ---
            // [TITAN-ORBIT] The old loop tested every ship against every asteroid.
            // Cell size is the widest hull+rock reach this frame, so a pair that can
            // mine always shares a cell or an edge. Map size is mapW/mapH above.
            _rocks.Clear();
            foreach (var (asteroidState, asteroidTransform, asteroidEntity) in SystemAPI
                         .Query<RefRO<AsteroidState>, RefRO<LocalTransform>>()
                         .WithAll<AsteroidTag>()
                         .WithEntityAccess())
            {
                if (asteroidState.ValueRO.IsDestroyed)
                    continue;
                _rocks.Add(new MineRock
                {
                    Entity = asteroidEntity,
                    Position = asteroidTransform.ValueRO.Position,
                    Radius = BodyCollisionMath.GetAsteroidBodyRadiusWorld(asteroidTransform.ValueRO.Scale),
                });
            }

            _ships.Clear();
            float maxShipRadius = 0.5f;
            foreach (var (shipTransform, shipState, shipEntity) in SystemAPI
                         .Query<RefRO<LocalTransform>, RefRO<ShipState>>()
                         .WithAll<ShipTag>()
                         .WithEntityAccess())
            {
                if (shipState.ValueRO.IsDead || shipState.ValueRO.AwaitingTeamSelection)
                    continue;
                // Titans mine on hull contact the same way other ships do. A full hold
                // stops the take later, when capacityLeft is computed.
                if (turretLookup.HasComponent(shipEntity) && turretLookup[shipEntity].IsControlling)
                    continue;

                float shipRadius = BodyCollisionMath.GetShipHullRadiusWorld(shipTransform.ValueRO.Scale);
                maxShipRadius = math.max(maxShipRadius, shipRadius);
                _ships.Add(new MineShip
                {
                    Entity = shipEntity,
                    Position = shipTransform.ValueRO.Position,
                    Radius = shipRadius,
                    State = shipState.ValueRO,
                });
            }

            if (_ships.Length > 0 && _rocks.Length > 0)
            {
                float maxRockRadius = 0.5f;
                for (int r = 0; r < _rocks.Length; r++)
                    maxRockRadius = math.max(maxRockRadius, _rocks[r].Radius);
                float reach = maxShipRadius + maxRockRadius + GemEconomyConstants.MiningContactPad;
                float cell = math.max(8f, reach + 0.25f);
                int cellsX = math.max(1, (int)math.ceil(mapW / cell));
                int cellsZ = math.max(1, (int)math.ceil(mapH / cell));
                if (_rocks.Length > _binCapacity)
                {
                    _bins.Dispose();
                    _binCapacity = _rocks.Length * 2;
                    _bins = new NativeParallelMultiHashMap<int, int>(_binCapacity, Allocator.Persistent);
                }

                _bins.Clear();
                for (int r = 0; r < _rocks.Length; r++)
                {
                    MineCell(_rocks[r].Position, cell, cellsX, cellsZ, mapW, mapH, out int cx, out int cz);
                    _bins.Add(cz * cellsX + cx, r);
                }

                for (int s = 0; s < _ships.Length; s++)
                {
                    MineShip ship = _ships[s];
                    MineCell(ship.Position, cell, cellsX, cellsZ, mapW, mapH, out int cx, out int cz);
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        int nz = MineMod(cz + dz, cellsZ);
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int key = nz * cellsX + MineMod(cx + dx, cellsX);
                            if (!_bins.TryGetFirstValue(key, out int rockIndex, out var it))
                                continue;
                            do
                            {
                                MineOne(ref state, ref asteroidLookup, ghostLookup, ecb, prefabs.Gem,
                                    ship, _rocks[rockIndex], homeLevels, haveRoles, roles,
                                    dt, spawnServerTime, mapW, mapH);
                            }
                            while (_bins.TryGetNextValue(out rockIndex, ref it));
                        }
                    }
                }
            }

            homeLevels.Dispose();

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }

        static void MineOne(
            ref SystemState state,
            ref ComponentLookup<AsteroidState> asteroids,
            ComponentLookup<GhostOwner> ghosts,
            EntityCommandBuffer ecb,
            Entity gemPrefab,
            in MineShip ship,
            in MineRock rock,
            NativeArray<int> homeLevels,
            bool haveRoles,
            in ShipCommandRoleSnapshot roles,
            float dt,
            float spawnServerTime,
            float mapW,
            float mapH)
        {
            if (!asteroids.HasComponent(rock.Entity))
                return;

            AsteroidState a = asteroids[rock.Entity];
            if (a.IsDestroyed)
                return;

            float mineRange = ship.Radius + rock.Radius + GemEconomyConstants.MiningContactPad;
            if (ToroidalMapEcs.ToroidalDistance(ship.Position, rock.Position, mapW, mapH) > mineRange)
                return;

            float mineMul = CardEffectQuery.GetMul(state.EntityManager, ship.Entity, CardEffectKind.MiningRateMul);
            float yieldMul = CardEffectQuery.GetMul(state.EntityManager, ship.Entity, CardEffectKind.AsteroidGemYieldMul);
            float minedTick = GemEconomyConstants.MiningRate * dt * mineMul;
            minedTick = math.min(minedTick, a.RemainingGems);
            if (minedTick <= 0f)
                return;

            // Sub-threshold chips drain the rock now and spawn about once per second.
            a.RemainingGems -= minedTick;
            a.MiningYieldRemainder += minedTick;
            bool emptied = a.RemainingGems <= 0f;
            if (!emptied && a.MiningYieldRemainder < GemEconomyConstants.MiningRate)
            {
                a.LastInteractTeam = ship.State.Team;
                if (ghosts.HasComponent(ship.Entity))
                    a.LastInteractNetworkId = ghosts[ship.Entity].NetworkId;
                asteroids[rock.Entity] = a;
                return;
            }

            float mined = a.MiningYieldRemainder;
            a.MiningYieldRemainder = 0f;
            if (mined <= 0f)
            {
                asteroids[rock.Entity] = a;
                return;
            }

            byte territoryMask = PlanetConnectionGraphCache.ResolveAsteroidTerritoryMask(
                a.TerritoryTeamsMask,
                a.TerritoryTeam,
                rock.Position,
                mapW,
                mapH);
            a.TerritoryTeamsMask = territoryMask;
            if (a.TerritoryTeam != TeamId.None &&
                !PlanetConnectionGraphLogic.TeamMaskContains(territoryMask, a.TerritoryTeam))
                a.TerritoryTeam = TeamId.None;
            int homeLevel = PlanetConnectionGraphLogic.GetHomePlanetLevel(ship.State.Team, homeLevels);
            // Designer percentages for both extras (Assets/Resources/GemBonusSettings.asset).
            GemBonusSettings gemBonuses = GemBonusSettings.Load();
            float gemMult = PlanetConnectionGraphLogic.FriendlyTerritoryGemMultiplier(
                ship.State.Team, territoryMask, homeLevel, gemBonuses.TriangleFractionPerHomeLevel);
            float bonusValue = mined * (gemMult - 1f);

            int minerNetId = 0;
            if (ghosts.HasComponent(ship.Entity))
                minerNetId = ghosts[ship.Entity].NetworkId;
            bool isTopMiner = haveRoles && roles.IsMiner(ship.State.Team, minerNetId);
            float minerBonus = TeamCommandRoleRules.GemBonusValue(
                mined, isTopMiner, roles.GetMinerLevel(ship.State.Team),
                gemBonuses.BestMinerFractionPerShipLevel);
            a.LastInteractTeam = ship.State.Team;
            a.LastInteractNetworkId = minerNetId;
            if (a.RemainingGems <= 0f)
            {
                a.RemainingGems = 0f;
                a.IsDestroyed = true;
                AsteroidDeathPhysics.QueueStripColliders(ecb, state.EntityManager, rock.Entity);
            }

            asteroids[rock.Entity] = a;
            GemSpawning.Spawn(
                ecb,
                gemPrefab,
                rock.Position,
                mined * yieldMul,
                (uint)rock.Entity.Index,
                burst: false,
                spawnServerTime,
                tint: GemVisualTint.Standard);
            if (bonusValue > 0f)
            {
                GemSpawning.Spawn(
                    ecb,
                    gemPrefab,
                    rock.Position,
                    bonusValue,
                    (uint)rock.Entity.Index + 7919u,
                    burst: false,
                    spawnServerTime,
                    tint: GemVisualTint.TerritoryBonus);
            }

            if (minerBonus > 0f)
            {
                GemSpawning.Spawn(
                    ecb,
                    gemPrefab,
                    rock.Position,
                    minerBonus,
                    (uint)rock.Entity.Index + 4813u,
                    burst: false,
                    spawnServerTime,
                    tint: GemVisualTint.MinerCommander);
            }

            float minedValue = mined * yieldMul;
            if (minedValue > 0.0001f)
                ShipHonorStatsLogic.AddGemsMined(state.EntityManager, ship.Entity, minedValue);
        }

        static void MineCell(
            float3 position,
            float cell,
            int cellsX,
            int cellsZ,
            float mapW,
            float mapH,
            out int cx,
            out int cz)
        {
            cx = MineMod((int)math.floor((position.x + mapW * 0.5f) / cell), cellsX);
            cz = MineMod((int)math.floor((position.z + mapH * 0.5f) / cell), cellsZ);
        }

        static int MineMod(int value, int modulus)
        {
            int remainder = value % modulus;
            return remainder < 0 ? remainder + modulus : remainder;
        }
    }

    /// <summary>
    /// Server: applies original-style linear/angular damping and integrates gem pose from
    /// <see cref="GemKinematics"/>. Gems are scripted movers — not Unity Physics bodies.
    /// Runs <b>after</b> <see cref="GemTractorBeamSystem"/> so tractor velocity and pose stay
    /// same-tick coherent. Skips linear damping only while a live tractor lock is active
    /// (<see cref="GemMotionState.PhaseTractor"/> and non-zero <see cref="GemMotionState.TractorShipId"/>).
    /// Tunables: <see cref="GemExplosionSettings"/> (Editor).
    /// <para>
    /// Steps whole ServerTicks at 1/Hz, matching <see cref="GemClientMotionSystem"/>.
    /// Host <c>SimulationSystemGroup</c> runs every render frame with frame <c>DeltaTime</c>
    /// while the client coasts on ServerTick — that parked spilled gems off the scoop pose
    /// once the burst finished damping.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(GemTractorBeamSystem))]
    [UpdateAfter(typeof(MiningSystem))]
    public partial struct GemMotionSystem : ISystem
    {
        /// <summary>Last ServerTick this system already integrated. 0 = not sampled yet.</summary>
        uint _committedTick;

        /// <summary>Integrates velocity + tumble with PhysX-like damping, then wraps XZ.</summary>
        public void OnUpdate(ref SystemState state)
        {
            if (!PlanetGemMoonOrbitClock.TryGetServerTick(state.EntityManager, out uint tick, out int hz))
                return;

            float dt = hz > 0 ? 1f / hz : GemMotionLogic.CatchUpStepSeconds;
            if (_committedTick == 0 || tick < _committedTick)
            {
                _committedTick = tick;
                return;
            }

            if (tick == _committedTick)
                return;

            // Dedicated catch-up can jump many ticks in one frame; host editor stays at 1–2.
            int steps = (int)math.min(tick - _committedTick, 64);
            _committedTick = tick;

            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            float linearDamping = settings.LinearDamping;
            float angularDamping = settings.AngularDamping;
            float stopSpeed = settings.StopSpeedThreshold;

            var motionLookup = SystemAPI.GetComponentLookup<GemMotionState>(false);
            foreach (var (kinematics, transform, entity) in SystemAPI
                         .Query<RefRW<GemKinematics>, RefRW<LocalTransform>>()
                         .WithAll<GemTag>()
                         .WithEntityAccess())
            {
                var kin = kinematics.ValueRO;
                bool underTractor = false;
                bool hasMotion = motionLookup.HasComponent(entity);
                GemMotionState motionRo = default;
                if (hasMotion)
                {
                    motionRo = motionLookup[entity];
                    // [TITAN-ORBIT] Skip damping only for a live lock (phase + ship id).
                    // PhaseTractor alone with ShipId 0 was a stuck state: constant velocity forever.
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
                bool haveMap = ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH);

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
                        linearDamping,
                        angularDamping,
                        stopSpeed,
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

                if (motionRo.Phase != phase)
                {
                    motionRo.Phase = phase;
                    motionLookup[entity] = motionRo;
                }
            }
        }
    }

    /// <summary>
    /// Server: despawns loose gems after their lifetime (original Gem.lifetimeSeconds = 20).
    /// Runs after motion so expired gems are removed before pickup that same tick is irrelevant.
    /// Shrink is presentation-only on clients via <see cref="GemState.SpawnServerTime"/>.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(GemMotionSystem))]
    [UpdateAfter(typeof(AsteroidDestructionSystem))]
    public partial struct GemLifetimeDespawnSystem : ISystem
    {
        /// <summary>Destroys gems whose elapsed life exceeds <see cref="GemExplosionSettings.GemLifetimeSeconds"/>.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            settings.ClampCounts();
            float lifetime = settings.GemLifetimeSeconds;
            // [NETCODE] Same ServerTick timeline stamped at spawn (late-join safe).
            float now = PlanetGemMoonOrbitClock.GetElapsedSecondsOrFallback(
                state.EntityManager, SystemAPI.Time.ElapsedTime);

            var ecb = new EntityCommandBuffer(Allocator.Temp);

            // --- Expire uncollected gems ---
            // [TITAN-ORBIT] Matches NGO Gem.FixedUpdate: elapsed >= lifetimeSeconds → Despawn.
            foreach (var (gemState, xf, gemEntity) in SystemAPI
                         .Query<RefRO<GemState>, RefRO<LocalTransform>>()
                         .WithAll<GemTag>()
                         .WithEntityAccess())
            {
                float spawnTime = gemState.ValueRO.SpawnServerTime;
                if (spawnTime <= 0f || gemState.ValueRO.SpawnId == 0)
                {
                    // Prefab default leaked — stamp now so lifetime and self-pickup can run.
                    // Leaving 0 made gems immortal and unblocked forever. SpawnId 0 also
                    // swallowed GemConsumedRpc, so clients kept a crystal they could not scoop.
                    var stamped = gemState.ValueRO;
                    if (spawnTime <= 0f)
                        stamped.SpawnServerTime = now;
                    if (stamped.SpawnId == 0)
                    {
                        int hashed = (int)math.hash(new uint2((uint)gemEntity.Index, math.asuint(now)));
                        stamped.SpawnId = hashed == 0 ? 1 : hashed;
                    }

                    ecb.SetComponent(gemEntity, stamped);
                    continue;
                }

                float elapsed = now - spawnTime;
                if (gemState.ValueRO.IsConsumed)
                    continue;

                if (elapsed < lifetime)
                    continue;

                GemNetNotify.SendConsumed(ref ecb, gemState.ValueRO.SpawnId, xf.ValueRO.Position);
                ecb.DestroyEntity(gemEntity);
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }
    }

    /// <summary>
    /// Server: collects gems into ship cargo when a gem center is inside a wing-tip sphere
    /// or the hull covering collider. A tractor lock already consumed its gem in
    /// <see cref="GemTractorBeamSystem"/>.
    /// No tractor lock is required — flying a wing tip or the hull over a gem is enough.
    /// Wing radius comes from <see cref="TractorBeamSettings"/>. Hull scoop is the covering
    /// collider (long / oval), not a fixed radius from the ship center.
    /// While <see cref="ShipDamageQuietPeriod"/> is closed (3 seconds after the last
    /// hull or cargo hit, including asteroid ram and grind), wing-tip
    /// zones are skipped and only the covering collider collects.
    /// Candidates come from <see cref="GemSpatialHash"/> around the hull, each wing, and gems
    /// already pinned to this ship's tractor (a lock on an outer wing sits outside a hull-only
    /// gather). Colour / <c>IsBonusGem</c> is ignored — yellow extra-yield gems scoop like red.
    /// A scoop always destroys the whole crystal. Cargo only gains
    /// <c>min(gem value, capacity left)</c>; the rest is wasted. Crystals are never split.
    /// Runs after <see cref="GemMotionSystem"/>. Tractor commits are already destroyed by then.
    /// Skips only <c>IsDead</c> / team-select ships. A living 0-HP hull with cargo still aboard
    /// may scoop — dual-resource death is hull AND gems empty, not hull alone.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(AsteroidDestructionSystem))]
    [UpdateAfter(typeof(GemLifetimeDespawnSystem))]
    [UpdateAfter(typeof(GemMotionSystem))]
    public partial struct GemPickupSystem : ISystem
    {
        /// <summary>
        /// Query radius around the hull <b>and each wing tip</b> when gathering pickup candidates.
        /// Tractor search is ~3–4.5u from the wing; high-level hulls put those tips well outside a
        /// hull-only 12u ball. Distance filter in <see cref="IsWithinPickupRange"/> is the real
        /// consume test — this radius only builds the candidate set. Long colliders raise the
        /// hull gather to the footprint radius plus <see cref="HullGatherGemPad"/>.
        /// </summary>
        const float PickupSpatialQueryRadius = 16f;

        /// <summary>
        /// Extra gather past the collider so a large crystal just outside the oval still
        /// reaches the footprint test. The test itself applies the gem's visual radius.
        /// </summary>
        const float HullGatherGemPad = 6f;

        /// <summary>
        /// [ECS/DOTS] Cached gem query so we snapshot once per tick instead of nesting
        /// <c>SystemAPI.Query</c> inside the ship loop (nested foreach queries are unsupported).
        /// Server-only. Nearby cells come from <see cref="GemSpatialHash"/> — not every gem.
        /// </summary>
        EntityQuery _gemQuery;

        /// <summary>
        /// [ECS/DOTS] Builds the gem snapshot query before the first pickup tick.
        /// </summary>
        public void OnCreate(ref SystemState state)
        {
            // --- Gem snapshot query ---
            // [ECS/DOTS] Read-only: we write cargo on the ship and destroy/update gems via ECB.
            _gemQuery = state.GetEntityQuery(
                ComponentType.ReadOnly<GemTag>(),
                ComponentType.ReadOnly<GemState>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<GemMotionState>());
        }

        /// <summary>
        /// Each server tick: snapshot gems, then for every living ship with cargo space absorb
        /// any gem inside a wing-tip sphere or the hull covering collider (toroidal XZ).
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            // --- Map period for wing / hull collect radius ---
            // [TITAN-ORBIT] Same prefer pattern as MiningSystem / GemTractorBeamSystem — missing
            // size → skip (never invent 1000; wrong period breaks wrap-seam pickup).
            // Resolve map size BEFORE the EntityCommandBuffer so a missing map does not leak an ECB.
            float preferredW = 0f;
            float preferredH = 0f;
            if (SystemAPI.TryGetSingleton<MapStateSingleton>(out var mapState) &&
                ToroidalMapEcs.IsValidMapSize(mapState.MapWidth, mapState.MapHeight))
            {
                preferredW = mapState.MapWidth;
                preferredH = mapState.MapHeight;
            }

            if (!ToroidalMapEcs.ResolveMapSize(preferredW, preferredH, out float mapW, out float mapH))
                return;
            if (ToroidalMapEcs.IsValidMapSize(preferredW, preferredH))
                ToroidalMapEcs.SetMapSize(mapW, mapH);

            // --- Same timeline as GemState.SpawnServerTime / self-pickup block stamps ---
            float nowServerTime = PlanetGemMoonOrbitClock.GetElapsedSecondsOrFallback(
                state.EntityManager, SystemAPI.Time.ElapsedTime);

            // --- Snapshot gems once (no nested SystemAPI.Query) ---
            // [ECS/DOTS] Copies stay valid while we iterate ships. Destroy goes through ECB
            // so the arrays are not invalidated mid-tick. Consumed slots are flagged in
            // these copies (not `using var` — C# forbids mutating a using variable's indexer)
            // so a later ship in the same tick cannot scoop a crystal already taken.
            int gemCount = _gemQuery.CalculateEntityCount();
            if (gemCount <= 0)
                return;

            float dt = SystemAPI.Time.DeltaTime;
            // Same clock ShipHullRegenSystem stamps onto ShipVitalsState.LastHullDamageTime.
            double quietNow = SystemAPI.Time.ElapsedTime;
            var pickupSettings = TractorBeamSettingsCache.ResolveOrDefault();
            var gemEntities = _gemQuery.ToEntityArray(Allocator.Temp);
            var gemStates = _gemQuery.ToComponentDataArray<GemState>(Allocator.Temp);
            var gemTransforms = _gemQuery.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            var gemMotions = _gemQuery.ToComponentDataArray<GemMotionState>(Allocator.Temp);
            var gemConsumed = new NativeArray<bool>(gemCount, Allocator.Temp);
            var entityToGi = new NativeHashMap<Entity, int>(gemCount, Allocator.Temp);
            for (int i = 0; i < gemCount; i++)
                entityToGi.TryAdd(gemEntities[i], i);

            // --- Hash includes tractor pins ---
            // [TITAN-ORBIT] A gem locked on an outer wing can sit outside a hull-only gather.
            // Pin + per-wing cells so beam-connected crystals still enter the consume test.
            // Red and yellow use this same path — tint is not a scoop filter.
            var hash = GemSpatialHash.Build(
                gemEntities, gemTransforms, default, gemMotions, mapW, mapH, Allocator.Temp);
            var nearby = new NativeList<int>(32, Allocator.Temp);
            var seenScratch = new NativeHashSet<int>(32, Allocator.Temp);
            var candidateGi = new NativeHashSet<int>(32, Allocator.Temp);

            var ecb = new EntityCommandBuffer(Allocator.Temp);

            foreach (var (shipTransform, shipState, shipEntity) in SystemAPI
                         .Query<RefRO<LocalTransform>, RefRW<ShipState>>()
                         .WithAll<ShipTag>()
                         .WithEntityAccess())
            {
                // [TITAN-ORBIT] Dual-resource: only a dead ship is barred from scoop.
                // 0-HP + remaining cargo is still alive (regen can restore hull). Blocking
                // pickup here left grinding ships staring at gems they could never consume.
                if (shipState.ValueRO.IsDead || shipState.ValueRO.AwaitingTeamSelection)
                    continue;

                float capacityLeft = shipState.ValueRO.GemCapacity - shipState.ValueRO.CurrentGems;
                if (capacityLeft <= 0.001f)
                    continue;

                int shipNetworkId = 0;
                if (state.EntityManager.HasComponent<GhostOwner>(shipEntity))
                    shipNetworkId = state.EntityManager.GetComponentData<GhostOwner>(shipEntity).NetworkId;

                bool hasWings = false;
                DynamicBuffer<ShipWingTractorBeamElement> wings = default;
                if (state.EntityManager.HasBuffer<ShipWingTractorBeamElement>(shipEntity))
                {
                    wings = state.EntityManager.GetBuffer<ShipWingTractorBeamElement>(shipEntity);
                    hasWings = wings.Length > 0;
                }

                // Combat wait: tractor and wing-tip spheres are off. The hull collider still scoops.
                bool wingPickup = hasWings;
                if (wingPickup && state.EntityManager.HasComponent<ShipVitalsState>(shipEntity))
                {
                    double lastHit = state.EntityManager.GetComponentData<ShipVitalsState>(shipEntity).LastHullDamageTime;
                    wingPickup = ShipDamageQuietPeriod.AllowsTractorBeams(quietNow, lastHit);
                }

                var hullFootprint = ShipHullColliderLogic.ResolveCollectFootprint(
                    state.EntityManager, shipEntity, shipTransform.ValueRO.Scale);
                float hullGather = math.max(
                    PickupSpatialQueryRadius,
                    hullFootprint.BroadphaseRadius() + HullGatherGemPad);
                hash.GatherNearby(
                    shipTransform.ValueRO.Position, hullGather, nearby, seenScratch);
                if (wingPickup)
                {
                    for (int wi = 0; wi < wings.Length; wi++)
                    {
                        float3 wingPos = ShipWingTractorBeamPose.GetWorldPosition(
                            shipTransform.ValueRO, wings[wi]);
                        hash.GatherNearby(
                            wingPos, PickupSpatialQueryRadius, nearby, seenScratch, clearDst: false);
                    }
                }

                // --- Candidate set: spatial nearby UNION gems this ship is already tractoring ---
                // [TITAN-ORBIT] A lock at a far wing is the absorb destination. Hash cells can miss
                // it; the motion array cannot. Every TractorShipId match is tested for scoop.
                candidateGi.Clear();
                for (int n = 0; n < nearby.Length; n++)
                {
                    Entity spatialGem = hash.Entries[nearby[n]].Entity;
                    if (entityToGi.TryGetValue(spatialGem, out int spatialGi))
                        candidateGi.Add(spatialGi);
                }

                if (shipNetworkId != 0)
                {
                    for (int i = 0; i < gemCount; i++)
                    {
                        if (gemConsumed[i])
                            continue;
                        if (gemMotions[i].TractorShipId == shipNetworkId)
                            candidateGi.Add(i);
                    }
                }

                foreach (int gi in candidateGi)
                {
                    if (gemConsumed[gi] || gemStates[gi].IsConsumed)
                        continue;

                    Entity gemEntity = gemEntities[gi];

                    var gemState = gemStates[gi];
                    var gemTransform = gemTransforms[gi];

                    // [TITAN-ORBIT] Damage-spill penalty — source ship cannot reclaim yet.
                    bool pickupBlocked = GemSelfPickupBlock.IsPickupBlockedForShip(
                        gemState, shipNetworkId, nowServerTime);
                    float3 shipMove = float3.zero;
                    if (state.EntityManager.HasComponent<ShipKinematics>(shipEntity))
                        shipMove = state.EntityManager.GetComponentData<ShipKinematics>(shipEntity).Velocity * dt;
                    bool inRange = IsWithinPickupRange(
                            state.EntityManager,
                            shipEntity,
                            shipTransform.ValueRO,
                            gemTransform,
                            gemState,
                            wingPickup,
                            pickupSettings,
                            hullFootprint,
                            mapW,
                            mapH,
                            shipMove);
                    if (!inRange)
                        continue;

                    if (pickupBlocked)
                        continue;

                    float take = math.min(gemState.Value, capacityLeft);
                    if (take <= 0.001f)
                        continue;

                    // --- Whole crystal, even when cargo cannot hold it ---
                    // [TITAN-ORBIT] A 20-gem crystal into 10 free cargo adds 10 and destroys
                    // the gem. The other 10 is wasted. Leaving a shrunk remainder made the
                    // client mesh stay large (missed value RPC, or cargo-full orphan hide)
                    // while the server hit radius collapsed, so the crystal looked solid
                    // and could not be scooped.
                    var ship = shipState.ValueRO;
                    // Remembers whose gift this was, so the giver scores when it is used.
                    ShipGiftLogic.OnPickup(
                        state.EntityManager, shipEntity, shipNetworkId, ship.Team,
                        gemState, ship.CurrentGems, take);
                    ship.CurrentGems = math.min(ship.GemCapacity, ship.CurrentGems + take);
                    shipState.ValueRW = ship;
                    capacityLeft = ship.GemCapacity - ship.CurrentGems;


                    gemConsumed[gi] = true;
                    gemState.IsConsumed = true;
                    gemStates[gi] = gemState;
                    GemNetNotify.SendConsumed(
                        ref ecb,
                        gemState.SpawnId,
                        gemTransform.Position,
                        shipNetworkId,
                        gemState.Tint,
                        take);
                    ecb.DestroyEntity(gemEntity);

                    if (capacityLeft <= 0.001f)
                        break;
                }
            }

            gemConsumed.Dispose();
            entityToGi.Dispose();
            nearby.Dispose();
            seenScratch.Dispose();
            candidateGi.Dispose();
            hash.Dispose();
            gemEntities.Dispose();
            gemStates.Dispose();
            gemTransforms.Dispose();
            gemMotions.Dispose();
            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }

        /// <summary>
        /// True when the gem is inside a cargo absorb zone for this ship.
        /// Wing tips use <see cref="TractorBeamSettings"/> when <paramref name="hasWings"/> is true.
        /// Callers pass false during the post-damage quiet period so only the covering collider
        /// collects — including when <see cref="TractorBeamSettings.AlsoUseHullPickupWithWings"/> is off.
        /// The hull uses the covering collider footprint (oval / long hulls), not a fixed radius
        /// from the center. No tractor lock is required — overlap alone consumes.
        /// </summary>
        static bool IsWithinPickupRange(
            EntityManager em,
            Entity shipEntity,
            in LocalTransform shipTransform,
            in LocalTransform gemTransform,
            in GemState gemState,
            bool hasWings,
            TractorBeamSettings pickupSettings,
            in GemCollectMath.HullCollectFootprint hullFootprint,
            float mapW,
            float mapH,
            float3 shipMove)
        {
            float3 gemPos = gemTransform.Position;

            // --- Wing-tip collect (tractor destination + tip fly-over) ---
            // [TITAN-ORBIT] Effective radius = WingCollectRadius + gem size pad.
            // Tractor beams pull gems into this zone; flying a tip over a gem also absorbs.
            if (hasWings)
            {
                var wings = em.GetBuffer<ShipWingTractorBeamElement>(shipEntity);
                // [TITAN-ORBIT] Floor at the visible crystal so overlapping the mesh consumes.
                float collectRadius = GemCollectMath.ResolveWingCollectRadius(
                    pickupSettings, gemState.Value, gemState.Size)
                    + CardEffectQuery.GetValue(em, shipEntity, CardEffectKind.GemPickupRadiusAdd);
                for (int wi = 0; wi < wings.Length; wi++)
                {
                    float3 wingPos = ShipWingTractorBeamPose.GetWorldPosition(shipTransform, wings[wi]);
                    float3 prevWing = ToroidalMapEcs.Wrap(wingPos - shipMove, mapW, mapH);
                    if (GemCollectMath.SegmentReachesPoint(
                            gemPos, prevWing, wingPos, collectRadius, mapW, mapH))
                        return true;
                }

                // --- Optional hull scoop while wings exist ---
                // [TITAN-ORBIT] When ON, flying the body over gem piles absorbs without waiting
                // for a wing tip / tractor lock. When OFF, only tip zones collect (tight old feel).
                if (pickupSettings.AlsoUseHullPickupWithWings)
                    return IsWithinHullPickupRange(
                        em, shipEntity, shipTransform, gemPos, gemState, pickupSettings,
                        hullFootprint, mapW, mapH, shipMove);

                return false;
            }

            // --- No wings: covering collider only ---
            return IsWithinHullPickupRange(
                em, shipEntity, shipTransform, gemPos, gemState, pickupSettings,
                hullFootprint, mapW, mapH, shipMove);
        }

        /// <summary>
        /// Hull absorb test against the covering collider (rounded box on XZ).
        /// Surface pad is the visible crystal plus any scoop-halo card — overlapping
        /// the mesh the player sees counts. Map size is the caller's <c>MapStateSingleton</c>.
        /// </summary>
        static bool IsWithinHullPickupRange(
            EntityManager em,
            Entity shipEntity,
            in LocalTransform shipTransform,
            float3 gemPos,
            in GemState gemState,
            TractorBeamSettings pickupSettings,
            in GemCollectMath.HullCollectFootprint hullFootprint,
            float mapW,
            float mapH,
            float3 shipMove)
        {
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
    /// [LEGACY] Consume used to hold the ghost two GhostSend ticks so <c>IsConsumed</c> replicated.
    /// Event-hydrate gems destroy immediately and notify with <see cref="GemConsumedRpc"/>.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderLast = true)]
    public partial struct GemConsumedDestroySystem : ISystem
    {
        /// <summary>No-op — leftover <see cref="GemConsumedPendingDestroy"/> entities are destroyed.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            foreach (var (_, gemEntity) in SystemAPI
                         .Query<RefRO<GemConsumedPendingDestroy>>()
                         .WithAll<GemTag>()
                         .WithEntityAccess())
            {
                ecb.DestroyEntity(gemEntity);
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }
    }

    /// <summary>
    /// Server: deposits ship cargo gems into friendly planets while docked at the gem moon.
    /// Transfers happen on a <b>discrete metronome</b> (one <c>ShipLevel × PlanetLevel</c>
    /// chunk every <see cref="GemEconomyConstants.GemDepositBeatIntervalSeconds"/>), matching client deposit SFX.
    /// Planet treasury levels up via <see cref="PlanetEconomyMath"/>; the player's spendable
    /// Bank is one match total on <see cref="PlayerContributedGemsLedger"/>, so a deposit
    /// at any friendly moon — including a captured home — adds to the same number.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(GemPickupSystem))]
    public partial struct GemDepositSystem : ISystem
    {
        /// <summary>
        /// Fixed-step deposit pass: for each docked ship with deposit intent and cargo gems,
        /// transfer one metronome chunk into the docked planet and credit the player's gem total.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            // --- Fixed timestep ---
            // [UNITY] Same dt as other sim systems — we accumulate it into ShipDepositBeatTimer.
            float dt = SystemAPI.Time.DeltaTime;
            float baseBeatInterval = GemEconomyConstants.GemDepositBeatIntervalSeconds;
            // The gem curve is 1× at whatever size homes actually spawned. Config is only
            // a fallback before the first home exists.
            float referenceHomeScale = 0f;
            foreach (var homeTransform in SystemAPI.Query<RefRO<LocalTransform>>().WithAll<HomePlanetTag>())
            {
                referenceHomeScale = homeTransform.ValueRO.Scale;
                break;
            }

            if (referenceHomeScale <= 0.01f)
                referenceHomeScale = MapGenerationConfigUtility.ResolveReferenceHomePlanetScale();

            // One ledger for every player. Resolved before the ship loop so the
            // first deposit of the match does not CreateEntity while that query runs.
            Entity gemLedger = ContributedGemsLogic.GetOrCreateLedger(state.EntityManager);

            foreach (var (shipState, shipInput, moonDock, shipEntity) in SystemAPI
                         .Query<RefRW<ShipState>, RefRO<ShipInput>, RefRO<ShipMoonDockState>>()
                         .WithAll<ShipTag>()
                         .WithEntityAccess())
            {
                // --- Skip ships that cannot deposit ---
                // A death, a team clear, or an empty hold also ends an open haul so
                // the next landing starts from zero instead of inheriting this one.
                if (shipState.ValueRO.IsDead || shipState.ValueRO.AwaitingTeamSelection)
                {
                    ShipHonorStatsLogic.CloseDepositHaul(state.EntityManager, shipEntity);
                    continue;
                }

                if (shipState.ValueRO.Team == TeamId.None || shipState.ValueRO.CurrentGems <= 0f)
                {
                    ShipHonorStatsLogic.CloseDepositHaul(state.EntityManager, shipEntity);
                    continue;
                }

                // --- Deposit intent: prefer ShipDepositIntent (survives prediction rollback) ---
                bool wantDeposit = shipInput.ValueRO.WantDepositGems;
                if (state.EntityManager.HasComponent<ShipDepositIntent>(shipEntity))
                    wantDeposit = state.EntityManager.GetComponentData<ShipDepositIntent>(shipEntity).WantDepositGems;

                // --- Server metronome timer (separate from ghosted intent — StarshipGhost hash safe) ---
                bool hasTimer = state.EntityManager.HasComponent<ShipDepositBeatTimer>(shipEntity);
                ShipDepositBeatTimer timer = hasTimer
                    ? state.EntityManager.GetComponentData<ShipDepositBeatTimer>(shipEntity)
                    : default;

                // --- GhostOwner.NetworkId keys the contributed-gems Bank row ---
                int ownerNetworkId = 0;
                if (state.EntityManager.HasComponent<GhostOwner>(shipEntity))
                    ownerNetworkId = state.EntityManager.GetComponentData<GhostOwner>(shipEntity).NetworkId;

                // True while this ship is still in one continuous moon unload.
                // Stays true between beats (about one chunk a second) so the haul
                // is the whole cargo drop, not a single ship-level × planet-level beat.
                bool holdingHaul = false;

                foreach (var (planetState, planetTransform) in SystemAPI
                             .Query<RefRW<PlanetState>, RefRO<LocalTransform>>()
                             .WithAll<PlanetTag>())
                {
                    if (planetState.ValueRO.Ownership != shipState.ValueRO.Team)
                        continue;

                    if (!CanDepositAtPlanet(
                            shipInput.ValueRO,
                            wantDeposit,
                            moonDock.ValueRO,
                            planetState.ValueRO))
                        continue;

                    // Docked, not thrusting, deposit still on. This sit-down continues
                    // even on ticks where the metronome does not fire a chunk.
                    holdingHaul = true;

                    // --- Metronome accumulator (first eligible tick deposits immediately) ---
                    // [TITAN-ORBIT] Priming Accum to beatInterval matches the client metronome, which
                    // fires on the first frame WantDepositGems is true (no half-second silence).
                    float beatInterval = baseBeatInterval;
                    float depositMul = CardEffectQuery.GetMul(state.EntityManager, shipEntity, CardEffectKind.GemDepositSpeedMul);
                    if (depositMul > 0.0001f && math.abs(depositMul - 1f) > 0.0001f)
                        beatInterval = math.max(0.08f, baseBeatInterval / depositMul);

                    if (timer.Accum <= 0f)
                        timer.Accum = beatInterval;

                    timer.Accum += dt;

                    // Catch-up while: usually 0–1 beat per fixed step; rare hitch may run 2+.
                    while (timer.Accum >= beatInterval &&
                           shipState.ValueRO.CurrentGems > 0.001f)
                    {
                        timer.Accum -= beatInterval;

                        // --- One gem-value chunk (or leftover cargo) ---
                        float amount = GemEconomyConstants.GetDepositChunkAmount(
                            shipState.ValueRO.ShipLevel,
                            planetState.ValueRO.PlanetLevel,
                            shipState.ValueRO.CurrentGems);
                        amount = BotGemReserve.ClampSpend(
                            state.EntityManager, shipEntity, shipState.ValueRO, amount);
                        if (amount <= 0.001f)
                            break;

                        // --- Ship cargo ↓ ---
                        var ship = shipState.ValueRO;
                        // A teammate's gems are banked first, and that teammate gets their points.
                        float gifted = ShipGiftLogic.OnUsed(
                            state.EntityManager, shipEntity, ship.CurrentGems, amount);
                        ship.CurrentGems -= amount;
                        // [TITAN-ORBIT] Depositing the last gems while hull is already 0 is lethal.
                        float h = ship.Health;
                        float g = ship.CurrentGems;
                        bool dead = ship.IsDead;
                        ShipDamageLogic.TryMarkDeadIfHullAndGemsDepleted(ref h, ref g, ref dead);
                        ship.Health = h;
                        ship.CurrentGems = g;
                        ship.IsDead = dead;
                        shipState.ValueRW = ship;

                        // --- Planet treasury ↑ (level-up math) ---
                        // Cap scales with this body's size. Home scale keeps 200 / 400 / 800…
                        var planet = planetState.ValueRO;
                        int level = planet.PlanetLevel;
                        float gems = planet.CurrentGems;
                        float planetScale = math.max(0.25f, planetTransform.ValueRO.Scale);
                        PlanetEconomyMath.DepositGems(
                            ref level, ref gems, amount, planetScale, referenceHomeScale);
                        planet.PlanetLevel = level;
                        planet.CurrentGems = gems;
                        planetState.ValueRW = planet;

                        // --- Personal Bank ↑ (one total per player, not per planet) ---
                        // [TITAN-ORBIT] Crediting the docked world when it was a home (including a
                        // captured capital) wrote an empty ledger. The menu then read the old home
                        // and the total snapped to 0. The planet treasury above still levels the
                        // moon they are standing on; the spendable total does not follow it.
                        if (ownerNetworkId > 0)
                            ContributedGemsLogic.Add(state.EntityManager, gemLedger, ownerNetworkId, amount);

                        // --- Match-long miner score (minimap top miner badge) ---
                        // [TITAN-ORBIT] Cumulative gems deposited this match — not live cargo hold.
                        // Integer floor matches the "score" feel; fractional leftovers round down.
                        int gemsScore = (int)amount;
                        if (gemsScore > 0)
                        {
                            ShipMatchStatsLogic.TryAddOnShip(
                                state.EntityManager,
                                shipEntity,
                                kills: 0,
                                gemsDeposited: gemsScore,
                                peopleDelivered: 0,
                                giftedGems: math.min(gemsScore, (int)math.round(gifted)));
                        }

                        // Whole unload, not this beat. 40 beats of 30 gems is a 1200 haul.
                        ShipHonorStatsLogic.AddDepositHaul(
                            state.EntityManager, shipEntity, amount);
                        if (shipState.ValueRO.CurrentGems <= 0.001f)
                            holdingHaul = false;

                        // --- Ghosted presentation beat (clients SFX / Ship↓ / Bank↑ from this) ---
                        // [NETCODE] BeatSequence++ tells every client a real chunk transferred.
                        ShipDepositFeedback.RecordBeat(state.EntityManager, shipEntity, amount);
                    }

                    // Only one friendly docked moon can accept deposits for this ship.
                    break;
                }

                // Thrust, toggle off, or undock ends the sit-down. An empty hold
                // does too — holdingHaul was cleared on the beat that finished it.
                if (!holdingHaul)
                    ShipHonorStatsLogic.CloseDepositHaul(state.EntityManager, shipEntity);

                // --- Persist beat timer / clear when deposit stopped ---
                if (hasTimer)
                {
                    if (!wantDeposit || shipState.ValueRO.CurrentGems <= 0.001f)
                        timer.Accum = 0f;

                    state.EntityManager.SetComponentData(shipEntity, timer);
                }
            }
        }

        /// <summary>
        /// True when the ship is fully landed on this planet's moon, wants to deposit, and is not thrusting.
        /// </summary>
        static bool CanDepositAtPlanet(
            in ShipInput input,
            bool wantDepositGems,
            in ShipMoonDockState moonDock,
            in PlanetState planet)
        {
            if (input.Thrust || !wantDepositGems)
                return false;

            if (moonDock.MoonPlanetId != planet.PlanetId || moonDock.MoonPlanetId == 0)
                return false;

            return moonDock.LandingProgress >= GemEconomyConstants.MoonLandingCompleteThreshold;
        }
    }

    /// <summary>
    /// Server: when an asteroid is destroyed, spawns N gem entities (Editor min–max on
    /// <see cref="GemExplosionSettings"/>) that sum to leftover <see cref="AsteroidState.RemainingGems"/>,
    /// with original NGO explosion speed, damping, and tumble. Schedules a timed respawn
    /// (<see cref="AsteroidSpawning.ScheduleRespawn"/>) then destroys the entity.
    /// Clients hydrate the burst from <see cref="GemBurstRpc"/> (same seed / chord split).
    /// <para>
    /// [TITAN-ORBIT] Despawn triggers on <see cref="AsteroidState.IsDestroyed"/> <b>or</b>
    /// <c>Health &lt;= 0</c> (belt-and-suspenders for bullet kills). Missing Gem prefab must not
    /// leave 0-HP zombies — we still destroy the entity and only skip the gem burst.
    /// Runs after predicted ram damage and bullet sim so a same-tick kill is despawned
    /// before the next physics step.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(PredictedFixedStepSimulationSystemGroup))]
    [UpdateAfter(typeof(BulletSimulationSystem))]
    [UpdateAfter(typeof(CannonLaserCombatSystem))]
    [UpdateAfter(typeof(MiningSystem))]
    public partial struct AsteroidDestructionSystem : ISystem
    {
        /// <summary>
        /// One dead rock copied out of the query so we can strip ghost identity (structural)
        /// after the foreach, then destroy via ECB.
        /// </summary>
        struct PendingDestroy
        {
            public Entity Entity;
            public float3 Position;
            public float Scale;
            public float RemainingGems;
            public float MaxGems;
            public float Health;
            public float MaxHealth;
            public float Size;
            public TeamId LastInteractTeam;
            public int LastInteractNetworkId;
            public byte TerritoryTeamsMask;
            public TeamId TerritoryTeam;
            public float MiningYieldRemainder;
            public int LayoutSlot;
        }

        /// <summary>Ensures the respawn queue exists. Gem prefab is optional for despawn.</summary>
        public void OnCreate(ref SystemState state)
        {
            AsteroidSpawning.EnsureRespawnQueue(state.EntityManager);
            state.RequireForUpdate<AsteroidRespawnQueueTag>();
        }

        /// <summary>
        /// For each destroyed asteroid: burst leftover gems, enqueue respawn, strip collision,
        /// strip leftover ghost identity, destroy entity.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            // [TITAN-ORBIT] Gem prefab is optional for despawn — never skip DestroyEntity when
            // GamePrefabs / Gem is missing (that left Health=0 rocks alive forever).
            Entity gemPrefab = Entity.Null;
            if (SystemAPI.TryGetSingleton<GamePrefabs>(out var prefabs))
                gemPrefab = prefabs.Gem;
            bool canSpawnGems = gemPrefab != Entity.Null;
            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            settings.ClampCounts();
            var asteroidSettings = AsteroidSettingsCache.ResolveOrDefault();
            asteroidSettings.ClampValues();
            // Designer percentages for the yellow and blue extras (GemBonusSettings.asset).
            GemBonusSettings gemBonuses = GemBonusSettings.Load();
            float spawnTime = PlanetGemMoonOrbitClock.GetElapsedSecondsOrFallback(
                state.EntityManager, SystemAPI.Time.ElapsedTime);
            // Respawn queue is server-only — World.Time is fine (not replicated to clients).
            double now = SystemAPI.Time.ElapsedTime;
            var respawnBuffer = SystemAPI.GetSingletonBuffer<PendingAsteroidRespawnElement>();
            var em = state.EntityManager;

            // Map period for live triangle PIT (destroy yellow extras). Skip inventing 1000.
            float mapW = 0f;
            float mapH = 0f;
            if (SystemAPI.TryGetSingleton<MapStateSingleton>(out var mapState) &&
                ToroidalMapEcs.IsValidMapSize(mapState.MapWidth, mapState.MapHeight))
            {
                mapW = mapState.MapWidth;
                mapH = mapState.MapHeight;
            }
            else
                ToroidalMapEcs.TryGetMapSize(out mapW, out mapH);

            // --- Phase 1: copy dead rocks (no structural changes inside the query) ---
            var pending = new NativeList<PendingDestroy>(8, Allocator.Temp);
            foreach (var (asteroidState, asteroidTransform, entity) in SystemAPI
                         .Query<RefRO<AsteroidState>, RefRO<LocalTransform>>()
                         .WithAll<AsteroidTag>()
                         .WithEntityAccess())
            {
                var a = asteroidState.ValueRO;
                // Bullet path sets IsDestroyed with Health=0; also accept Health<=0 / NaN alone.
                // 0-HP zombies that skip this destroy still raise PhysX ram contacts.
                bool shouldDestroy = a.IsDestroyed || !(a.Health > 0.01f);
                if (!shouldDestroy)
                    continue;

                var lt = asteroidTransform.ValueRO;
                pending.Add(new PendingDestroy
                {
                    Entity = entity,
                    Position = lt.Position,
                    Scale = lt.Scale,
                    RemainingGems = a.RemainingGems,
                    MaxGems = a.MaxGems,
                    Health = a.Health,
                    MaxHealth = a.MaxHealth,
                    Size = a.Size,
                    LastInteractTeam = a.LastInteractTeam,
                    LastInteractNetworkId = a.LastInteractNetworkId,
                    TerritoryTeamsMask = a.TerritoryTeamsMask,
                    TerritoryTeam = a.TerritoryTeam,
                    MiningYieldRemainder = a.MiningYieldRemainder,
                    LayoutSlot = AsteroidLayoutSlot.Read(em, entity),
                });
            }

            if (pending.Length == 0)
            {
                pending.Dispose();
                return;
            }

            var ecb = new EntityCommandBuffer(Allocator.Temp);

            for (int i = 0; i < pending.Length; i++)
            {
                PendingDestroy dead = pending[i];
                Entity entity = dead.Entity;
                if (!em.Exists(entity))
                    continue;

                float3 pos = dead.Position;
                pos.y = 0f;
                float remaining = dead.RemainingGems + math.max(0f, dead.MiningYieldRemainder);
                float rpcScale = dead.Scale;
                if (rpcScale <= AsteroidDeathPhysics.CulledTransformScale + 0.001f)
                    rpcScale = 1f;

                float bonusExtra = 0f;
                // --- Territory gem bonus on destroy burst (extra yield, not exclusive loot colour) ---
                // [TITAN-ORBIT] Extra yellow crystals Instantiates only when the last miner/shooter
                // owns this rock (mask bit). Enemy-tinted asteroids must not dump bonus yield on
                // kill. Red, yellow, and blue bursts share one first-dibs window: the ship that
                // removed the most health (running total, not the first or last hit) may pull
                // them immediately; everyone else waits.
                byte territoryMask = PlanetConnectionGraphCache.ResolveAsteroidTerritoryMask(
                    dead.TerritoryTeamsMask, dead.TerritoryTeam, pos, mapW, mapH);
                if (dead.LastInteractTeam != TeamId.None &&
                    remaining > 0f)
                {
                    int homeLevel = PlanetConnectionGraphCache.GetHomePlanetLevel(dead.LastInteractTeam);
                    float mult = PlanetConnectionGraphLogic.FriendlyTerritoryGemMultiplier(
                        dead.LastInteractTeam, territoryMask, homeLevel,
                        gemBonuses.TriangleFractionPerHomeLevel);
                    bonusExtra = remaining * (mult - 1f);
                }

                // --- Top-miner command bonus (blue, its own burst) ---
                // [TITAN-ORBIT] A share of the red leftover that grows with the miner's ship level.
                // Not added into yellow — players see
                // two extra colours when a titled miner pops a triangle rock.
                float minerExtra = 0f;
                if (dead.LastInteractNetworkId > 0
                    && remaining > 0f
                    && SystemAPI.TryGetSingleton<ShipCommandRoleSnapshot>(out var roles)
                    && roles.IsMiner(dead.LastInteractTeam, dead.LastInteractNetworkId))
                {
                    minerExtra = TeamCommandRoleRules.GemBonusValue(
                        remaining, true, roles.GetMinerLevel(dead.LastInteractTeam),
                        gemBonuses.BestMinerFractionPerShipLevel);
                }

                // Sum of health actually removed, not the first or last hit.
                // 0 when the rock was only mined (no credited shots / rams / burns).
                // Ledger, not the asteroid component — combat writes were keeping only
                // the first ship's opening hit. Always drop the row, even with no burst.
                int topDamager = AsteroidDamageCredit.ResolveTop(em, entity);
                AsteroidDamageCredit.Forget(em, entity);
                int exclusiveClaimNetworkId = topDamager;
                if (settings.DestroyClaimExclusiveSeconds <= 0f)
                    exclusiveClaimNetworkId = 0;

                int rockbreakerId = topDamager > 0 ? topDamager : dead.LastInteractNetworkId;
                if (rockbreakerId > 0)
                    ShipHonorStatsLogic.AddAsteroidDestroyed(em, rockbreakerId);

                if (canSpawnGems && remaining >= GemEconomyConstants.MinGemSpawnValue)
                {
                    // Deterministic seed so client immediate burst can match count/feel closely.
                    uint seed = math.hash(new uint2((uint)entity.Index, math.hash(pos)));
                    SpawnAsteroidDestructionGems(
                        ecb, gemPrefab, pos, remaining, seed, settings, spawnTime,
                        GemVisualTint.Standard, exclusiveClaimNetworkId);
                    if (bonusExtra > 0f)
                    {
                        SpawnAsteroidDestructionGems(
                            ecb, gemPrefab, pos, bonusExtra, seed + 1337u, settings, spawnTime,
                            GemVisualTint.TerritoryBonus, exclusiveClaimNetworkId);
                    }

                    if (minerExtra > 0f)
                    {
                        SpawnAsteroidDestructionGems(
                            ecb, gemPrefab, pos, minerExtra, seed + 2741u, settings, spawnTime,
                            GemVisualTint.MinerCommander, exclusiveClaimNetworkId);
                    }
                }

                // --- Schedule respawn (original AsteroidRespawnManager.ScheduleRespawn) ---
                // Prefer MaxGems / MaxHealth. Fallbacks cover older rocks that only had HP=gems.
                float restoreGems = dead.MaxGems;
                if (restoreGems < GemEconomyConstants.MinGemSpawnValue)
                    restoreGems = math.max(dead.Health, remaining);
                if (restoreGems < GemEconomyConstants.MinGemSpawnValue)
                    restoreGems = 1f;

                float restoreHealth = dead.MaxHealth;
                if (restoreHealth < 1f)
                    restoreHealth = math.max(dead.Health, restoreGems);
                if (restoreHealth < 1f)
                    restoreHealth = 1f;

                AsteroidSpawning.ScheduleRespawn(
                    respawnBuffer,
                    pos,
                    rpcScale,
                    restoreGems,
                    restoreHealth,
                    dead.Size,
                    now,
                    asteroidSettings.RespawnDelaySeconds,
                    dead.LayoutSlot);

                // --- Clients: destroy seed-hydrated local rock now ---
                // [NETCODE] Asteroids are not ghost-relevant. HitRpc alone misses mining/ram kills
                // and can miss large rocks (surface hit far from center). Broadcast pose+scale.
                Entity destroyRpc = ecb.CreateEntity();
                ecb.AddComponent(destroyRpc, new AsteroidDestroyedRpc
                {
                    Position = pos,
                    Scale = rpcScale,
                });
                ecb.AddComponent(destroyRpc, new SendRpcCommandRequest());

                // --- Drop the hull before DestroyEntity ---
                // [PHYSICS] GhostCleanup zombies / stale static worlds kept colliding after
                // DestroyEntity. Strip first; then strip leftover GhostInstance so destroy is real.
                AsteroidDeathPhysics.QueueStripAndDisable(ecb, em, entity);
                ClientLocalMapBodySpawn.StripGhostNetworking(em, entity);
                ecb.DestroyEntity(entity);
            }

            pending.Dispose();
            ecb.Playback(em);
            ecb.Dispose();
        }

        /// <summary>
        /// Spawns gems whose values sum to <paramref name="remaining"/>.
        /// Count starts from designer min–max, then rises when needed so each piece stays at or
        /// below <see cref="GemExplosionSettings.MaxGemUnitValue"/> (musical piano-width cap).
        /// Multi-gem bursts use <see cref="GemChordValues"/> so pickups form a C-major chord
        /// (dyad / triad / maj7) instead of N copies of the same pitch.
        /// </summary>
        static void SpawnAsteroidDestructionGems(
            EntityCommandBuffer ecb,
            Entity gemPrefab,
            float3 pos,
            float remaining,
            uint seed,
            GemExplosionSettings settings,
            float spawnServerTime,
            GemVisualTint tint,
            int exclusiveClaimNetworkId)
        {
            var recipes = new GemSpawnRecipe[GemExplosionMath.AbsoluteMaxGemCount];
            int count = GemBurstExpansion.FillRecipes(
                pos, remaining, seed, spawnServerTime, tint, settings, recipes);
            for (int i = 0; i < count; i++)
            {
                var recipe = recipes[i];
                recipe.ExclusiveClaimNetworkId = exclusiveClaimNetworkId;
                GemSpawning.SpawnFromRecipe(
                    ecb, gemPrefab, recipe, settings, emitNetwork: false);
            }

            if (count > 0)
            {
                GemNetNotify.SendBurst(
                    ref ecb, pos, remaining, seed, spawnServerTime, tint, exclusiveClaimNetworkId);
            }
        }
    }

    /// <summary>Shared gem entity spawn helper for mining and asteroid destruction bursts.</summary>
    public static class GemSpawning
    {
        /// <summary>
        /// Instantiates a server-local gem (not a NetCode ghost) and optionally broadcasts
        /// <see cref="GemSpawnRpc"/> so clients hydrate the same recipe.
        /// </summary>
        /// <param name="spawnServerTime">ServerTick seconds — drives lifetime despawn and client shrink.</param>
        /// <param name="burstIndex">
        /// Asteroid-burst slot (0..N-1) for client VFX handoff. Mining nuggets leave 0.
        /// </param>
        /// <param name="burstIntensity">
        /// 0..1 launch hardness for damage expulsion (1 = asteroid-burst default). Ignored when
        /// <paramref name="burst"/> is false.
        /// </param>
        /// <param name="excludePickupNetworkId">
        /// Damage-spill source ship NetworkId, or 0 for free gems (mining / asteroid burst).
        /// </param>
        /// <param name="excludePickupUntilServerTime">
        /// ServerTick-timeline seconds when that ship may collect again (0 = no exclusion).
        /// </param>
        /// <param name="launchDir">
        /// When XZ length &gt; 0, offset and velocity stay on this heading (V-key dump).
        /// Default 0 keeps the random burst used by mining / damage spills.
        /// </param>
        /// <param name="addVelocity">
        /// Extra world velocity added after launch. Cargo dumps pass the ship's velocity
        /// plus <see cref="GemExplosionSettings.VoluntaryExpelPower"/> along the nose.
        /// </param>
        /// <param name="launchSpeedMul">
        /// Multiplies burst / nudge speed only (not <paramref name="addVelocity"/>).
        /// V-key dumps pass <see cref="GemEconomyConstants.VoluntaryGemExpelBurstSuppress"/>
        /// so the random asteroid roll does not fight that throw. Damage spills pass the
        /// hull-size ratio from <see cref="GemExplosionMath.DamageExpelHullSizeMul"/>.
        /// </param>
        public static void Spawn(
            EntityCommandBuffer ecb,
            Entity gemPrefab,
            float3 position,
            float value,
            uint salt,
            bool burst,
            float spawnServerTime,
            GemExplosionSettings settings = null,
            byte burstIndex = 0,
            GemVisualTint tint = GemVisualTint.Standard,
            float burstIntensity = 1f,
            int excludePickupNetworkId = 0,
            float excludePickupUntilServerTime = 0f,
            float3 launchDir = default,
            float3 addVelocity = default,
            float launchSpeedMul = 1f,
            bool emitNetwork = true,
            int giftSourceNetworkId = 0,
            TeamId giftSourceTeam = TeamId.None,
            bool damageExpelPower = false)
        {
            if (value <= 0f)
                return;

            var recipe = GemSpawnMath.Create(
                position,
                value,
                salt,
                burst,
                spawnServerTime,
                burstIndex,
                tint,
                burstIntensity,
                excludePickupNetworkId,
                excludePickupUntilServerTime,
                launchDir,
                addVelocity,
                launchSpeedMul,
                damageExpelPower);
            SpawnFromRecipe(
                ecb,
                gemPrefab,
                recipe,
                settings,
                emitNetwork,
                giftSourceNetworkId,
                giftSourceTeam);
        }

        /// <summary>
        /// Instantiates from a resolved recipe. <paramref name="emitNetwork"/> is false for
        /// asteroid bursts (one <see cref="GemBurstRpc"/> covers the set).
        /// </summary>
        public static void SpawnFromRecipe(
            EntityCommandBuffer ecb,
            Entity gemPrefab,
            in GemSpawnRecipe recipe,
            GemExplosionSettings settings = null,
            bool emitNetwork = true,
            int giftSourceNetworkId = 0,
            TeamId giftSourceTeam = TeamId.None)
        {
            settings ??= GemExplosionSettingsCache.ResolveOrDefault();
            if (!GemSpawnMath.TryResolve(recipe, settings, out var resolved))
                return;

            Entity gem = ecb.Instantiate(gemPrefab);
            ecb.AddComponent<MatchBody>(gem);
            ecb.SetComponent(gem, LocalTransform.FromPositionRotationScale(
                resolved.Position, quaternion.identity, resolved.Scale));
            ecb.SetComponent(gem, new GemState
            {
                SpawnId = resolved.SpawnId,
                Value = resolved.Value,
                Size = resolved.Scale,
                DepositTeam = TeamId.None,
                SpawnServerTime = resolved.SpawnServerTime,
                Tint = resolved.Tint,
                ExcludePickupNetworkId = resolved.ExcludePickupNetworkId,
                ExcludePickupUntilServerTime = resolved.ExcludePickupUntilServerTime,
                ExclusiveClaimNetworkId = resolved.ExclusiveClaimNetworkId,
                GiftSourceNetworkId = giftSourceNetworkId,
                GiftSourceTeam = giftSourceNetworkId > 0 ? giftSourceTeam : TeamId.None,
            });
            ecb.SetComponent(gem, new GemMotionState
            {
                Phase = GemMotionState.PhaseCoast,
                BurstIndex = resolved.BurstIndex,
                TractorShipId = 0,
                TractorWingIndex = 0,
                TractorLockTick = 0,
                TractorExtendDuration = 0f,
            });
            ecb.SetComponent(gem, new GemKinematics
            {
                Velocity = resolved.Velocity,
                AngularVelocity = resolved.AngularVelocity,
            });

            if (emitNetwork)
                GemNetNotify.SendSpawn(ref ecb, recipe);
        }
    }

    /// <summary>
    /// Server helper: spawn one world gem from ship cargo after <see cref="ShipDamageLogic"/>
    /// deducted the value. Legacy NGO spawned a single gem sized to the hit's expelled value
    /// (larger damage → larger gem via sqrt(value) scale in <see cref="GemSpawning"/>).
    /// </summary>
    public static class ShipGemExpulsion
    {
        /// <summary>
        /// Instantiates a burst gem at the ship position. No-op when value or prefab is invalid.
        /// Cargo must already be deducted by the damage/deposit caller.
        /// </summary>
        /// <param name="ecb">Structural changes for this sim tick.</param>
        /// <param name="gemPrefab">From <see cref="GamePrefabs.Gem"/>.</param>
        /// <param name="shipPosition">Ship sim center (logical / unbounded).</param>
        /// <param name="gemValue">Expelled cargo value (&gt; MinGemSpawnValue).</param>
        /// <param name="intensity">0..1 launch hardness (ram impact high, grind / bullets softer).</param>
        /// <param name="salt">Deterministic RNG salt (entity index + tick).</param>
        /// <param name="spawnServerTime">Server elapsed seconds for lifetime.</param>
        /// <param name="sourceShipNetworkId">
        /// <see cref="GhostOwner.NetworkId"/> of the spilling ship — blocked from reclaim until
        /// <see cref="GemExplosionSettings.SelfPickupBlockSeconds"/> elapses.
        /// </param>
        /// <param name="hullRadius">
        /// Hull radius from <see cref="ResolveSpillHullRadius"/>. Spill distance is
        /// proportional to it. 0 = the source is not a ship (moon), authored power as is.
        /// </param>
        public static void SpawnFromDamage(
            EntityCommandBuffer ecb,
            Entity gemPrefab,
            float3 shipPosition,
            float gemValue,
            float intensity,
            uint salt,
            float spawnServerTime,
            int sourceShipNetworkId,
            float hullRadius)
        {
            if (gemPrefab == Entity.Null || gemValue < GemEconomyConstants.MinGemSpawnValue)
                return;

            // --- Self-pickup penalty stamp ---
            // [TITAN-ORBIT] Other ships may take the gem immediately; the source cannot until delay.
            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            settings.ClampCounts();
            float blockUntil = 0f;
            int excludeId = 0;
            if (sourceShipNetworkId > 0 && settings.SelfPickupBlockSeconds > 0f)
            {
                excludeId = sourceShipNetworkId;
                blockUntil = spawnServerTime + settings.SelfPickupBlockSeconds;
            }

            // [TITAN-ORBIT] One gem per hit — value drives size (sqrt) and musical pitch.
            GemSpawning.Spawn(
                ecb,
                gemPrefab,
                shipPosition,
                gemValue,
                salt,
                burst: true,
                spawnServerTime,
                settings: settings,
                burstIndex: 0,
                tint: GemVisualTint.Standard,
                burstIntensity: math.saturate(intensity),
                excludePickupNetworkId: excludeId,
                excludePickupUntilServerTime: blockUntil,
                launchSpeedMul: GemExplosionMath.DamageExpelHullSizeMul(
                    hullRadius, settings.DamageExpelReferenceHullRadius),
                damageExpelPower: true);
        }

        /// <summary>
        /// Hull radius that sizes a ship's damage spill. Ladder ships (levels 1 to 6) use the
        /// world XZ radius of the live covering collider (chassis, hull scale, and attribute
        /// grow included). 0 when the entity has no transform.
        /// <para>
        /// [TITAN-ORBIT] Titans use the authored
        /// <see cref="GemExplosionSettings.DamageExpelTitanHullRadius"/> (a level-7 step). Their
        /// real colliders run up to three times a level-6 hull and threw cargo across the screen.
        /// </para>
        /// </summary>
        public static float ResolveSpillHullRadius(EntityManager em, Entity ship)
        {
            if (em.HasComponent<MegaShipState>(ship) && em.GetComponentData<MegaShipState>(ship).IsMega)
            {
                var settings = GemExplosionSettingsCache.ResolveOrDefault();
                settings.ClampCounts();
                return settings.DamageExpelTitanHullRadius;
            }

            if (!em.HasComponent<LocalTransform>(ship))
                return 0f;

            var transform = em.GetComponentData<LocalTransform>(ship);
            var collider = em.HasComponent<PhysicsCollider>(ship)
                ? em.GetComponentData<PhysicsCollider>(ship)
                : default;
            return ShipPhysicsDriveLogic.MeasurePhysicsHullRadiusXZ(collider, transform);
        }

        /// <summary>
        /// World point on the live hull collider's forward face (local AABB max Z).
        /// Same box as <see cref="ShipPhysicsDriveLogic.TryGetHullOrbitBox"/> — compound
        /// envelopes included. Fallback is the sphere hull radius when the blob is missing.
        /// </summary>
        public static float3 ResolveNoseTipWorld(
            in LocalTransform transform,
            in PhysicsCollider collider)
        {
            float3 forward = math.forward(transform.Rotation);
            forward.y = 0f;
            if (math.lengthsq(forward) < 0.01f)
                forward = new float3(0f, 0f, 1f);
            else
                forward = math.normalize(forward);

            if (ShipPhysicsDriveLogic.TryGetHullOrbitBox(
                    collider, transform, out float3 worldCenter, out float2 halfExtents, out _))
            {
                float3 nose = worldCenter + forward * halfExtents.y;
                nose.y = 0f;
                return nose;
            }

            float fallback = BodyCollisionMath.GetShipHullRadiusWorld(transform.Scale);
            float3 world = transform.Position + forward * fallback;
            world.y = 0f;
            return world;
        }

        /// <summary>
        /// Cargo dump: one gem at the ship center. It keeps the hull's velocity and
        /// gains <see cref="GemExplosionSettings.VoluntaryExpelPower"/> along the nose,
        /// stopped or moving. Cargo must already be deducted.
        /// </summary>
        /// <param name="noseWorld">Live hull front face. The gem spawns at the ship center; this is the facing reference passed by the caller.</param>
        /// <param name="shipCenter">Ship sim position. Spawn origin.</param>
        /// <param name="shipForward">Ship facing on XZ (will be normalized).</param>
        /// <param name="shipVelocity">Hull velocity copied onto the gem, then the nose kick is added.</param>
        /// <param name="giftTeam">Team that may receive quartermaster credit when a teammate scoops the dump.</param>
        public static void SpawnVoluntaryForward(
            EntityCommandBuffer ecb,
            Entity gemPrefab,
            float3 noseWorld,
            float3 shipCenter,
            float3 shipForward,
            float3 shipVelocity,
            float gemValue,
            uint salt,
            float spawnServerTime,
            int sourceShipNetworkId,
            TeamId giftTeam)
        {
            if (gemPrefab == Entity.Null || gemValue < GemEconomyConstants.MinGemSpawnValue)
                return;

            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            settings.ClampCounts();
            float blockUntil = 0f;
            int excludeId = 0;
            if (sourceShipNetworkId > 0 && settings.SelfPickupBlockSeconds > 0f)
            {
                excludeId = sourceShipNetworkId;
                blockUntil = spawnServerTime + settings.SelfPickupBlockSeconds;
            }

            float3 forward = new float3(shipForward.x, 0f, shipForward.z);
            if (math.lengthsq(forward) < 0.01f)
                forward = new float3(0f, 0f, 1f);
            else
                forward = math.normalize(forward);

            // Same kick along the nose whether the hull is stopped or flying.
            // The gem keeps the ship's velocity, then VoluntaryExpelPower is added forward.
            float power = math.max(0f, settings.VoluntaryExpelPower);
            float3 shipPlanar = new float3(shipVelocity.x, 0f, shipVelocity.z);
            float3 addVel = shipPlanar + forward * power;
            float3 spawnPos = new float3(shipCenter.x, 0f, shipCenter.z);

            GemSpawning.Spawn(
                ecb,
                gemPrefab,
                spawnPos,
                gemValue,
                salt,
                burst: true,
                spawnServerTime,
                settings: settings,
                burstIndex: 0,
                tint: GemVisualTint.Standard,
                burstIntensity: 0.25f,
                excludePickupNetworkId: excludeId,
                excludePickupUntilServerTime: blockUntil,
                launchDir: forward,
                addVelocity: addVel,
                launchSpeedMul: GemEconomyConstants.VoluntaryGemExpelBurstSuppress,
                giftSourceNetworkId: sourceShipNetworkId,
                giftSourceTeam: giftTeam);
        }
    }

    /// <summary>
    /// Shared check: damage-spilled gems block the source ship from tractor / pickup.
    /// Window is <c>SpawnServerTime + duration</c> on the ServerTick clock — not the ghosted
    /// <see cref="GemState.ExcludePickupUntilServerTime"/> float (quantization could stick
    /// the block on forever). A spawn stamp far ahead of that clock fails open so the
    /// spilling ship is not locked out for the rest of the match.
    /// </summary>
    public static class GemSelfPickupBlock
    {
        /// <summary>
        /// True when this ship expelled the gem and <paramref name="blockSeconds"/> has not
        /// elapsed since <see cref="GemState.SpawnServerTime"/>.
        /// </summary>
        public static bool IsBlockedForShip(
            in GemState gem,
            int shipNetworkId,
            float nowServerTime,
            float blockSeconds)
        {
            if (shipNetworkId <= 0 || gem.ExcludePickupNetworkId <= 0)
                return false;
            if (shipNetworkId != gem.ExcludePickupNetworkId)
                return false;
            if (blockSeconds <= 0f)
                return false;
            float spawn = gem.SpawnServerTime;
            if (spawn <= 0f)
                return false;
            float age = nowServerTime - spawn;
            // Spawn stamped on World.Time while this check uses ServerTick (or the reverse)
            // leaves age largely negative. Treating that as "still in the window" locked the
            // spilling ship out until the slow clock caught up — often the rest of the match.
            if (age < -0.25f)
                return false;
            return age < blockSeconds;
        }

        /// <summary>Tractor window — self-pickup penalty, or someone else's destroy first dibs.</summary>
        public static bool IsTractorBlockedForShip(
            in GemState gem,
            int shipNetworkId,
            float nowServerTime)
        {
            if (GemExclusiveClaim.IsBlockedForShip(gem, shipNetworkId, nowServerTime))
                return true;

            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            return IsBlockedForShip(
                gem, shipNetworkId, nowServerTime, settings.SelfPickupBlockSeconds);
        }

        /// <summary>
        /// Absorb-zone window — same delays as tractor. The spilling hull cannot scoop
        /// its own explosion, and other hulls cannot scoop a reserved destroy burst.
        /// </summary>
        public static bool IsPickupBlockedForShip(
            in GemState gem,
            int shipNetworkId,
            float nowServerTime)
        {
            if (GemExclusiveClaim.IsBlockedForShip(gem, shipNetworkId, nowServerTime))
                return true;

            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            return IsBlockedForShip(
                gem, shipNetworkId, nowServerTime, settings.SelfPickupBlockSeconds);
        }
    }

    /// <summary>
    /// Asteroid-destroy gems are reserved for the ship that dealt the most health
    /// damage to that rock. Other ships cannot tractor or absorb until the window
    /// ends; the owner can pull immediately. Checked from
    /// <see cref="GemState.SpawnServerTime"/> plus
    /// <see cref="GemExplosionSettings.DestroyClaimExclusiveSeconds"/> on the
    /// ServerTick clock — the same fail-open age rule as <see cref="GemSelfPickupBlock"/>.
    /// </summary>
    public static class GemExclusiveClaim
    {
        /// <summary>Used when a legacy settings asset still deserializes 0.</summary>
        public const float DefaultWindowSeconds = 4f;

        /// <summary>
        /// True when <paramref name="shipNetworkId"/> is not the reserved ship and the
        /// first-dibs window is still open. The reserved ship always returns false.
        /// Unknown ids (≤ 0) stay blocked so a ship cannot scoop before its id exists.
        /// A spawn stamp far ahead of this clock fails open.
        /// </summary>
        public static bool IsBlockedForShip(in GemState gem, int shipNetworkId, float nowServerTime)
        {
            int owner = gem.ExclusiveClaimNetworkId;
            if (owner <= 0)
                return false;
            if (shipNetworkId == owner)
                return false;

            float window = WindowSeconds();
            if (window <= 0f)
                return false;

            float spawn = gem.SpawnServerTime;
            if (spawn <= 0f)
                return false;

            float age = nowServerTime - spawn;
            if (age < -0.25f)
                return false;

            return age < window;
        }

        /// <summary>Designer window, or <see cref="DefaultWindowSeconds"/> when unset.</summary>
        public static float WindowSeconds()
        {
            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            float window = settings.DestroyClaimExclusiveSeconds;
            return window > 0f ? window : DefaultWindowSeconds;
        }
    }
}
