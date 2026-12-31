using TitanOrbit.Core;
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
    /// Server: when a friendly living ship sits still in a planetary defense slot zone, automatically
    /// drains cargo gems into that slot's build/upgrade bar (metronome chunks). Each chunk writes
    /// <see cref="ShipDepositFeedback"/> so clients play the same gem-size deposit SFX as moon orbit.
    /// <para>
    /// [TITAN-ORBIT] Gems go <b>only</b> into the slot — never planet treasury / Bank
    /// (<see cref="PlanetEconomyMath.DepositGems"/> is intentionally not called).
    /// No deposit button and no moon dock required. Fully moon-docked ships skip this path so
    /// moon treasury deposit remains the docked flow. Ships must stay nearly still for
    /// <see cref="PlanetaryDefenseConfig.depositRequireStillSeconds"/> before chunks start;
    /// motion resets the still timer. Ships piloting a turret also skip deposit.
    /// </para>
    /// <para>
    /// [ECS/DOTS] <see cref="SystemBase"/> (not <c>ISystem</c>) because we keep managed
    /// <see cref="PlanetShipFamilyConfig"/> cache + a persistent NativeHashMap — same pattern as
    /// <see cref="DroneSwarmCombatSystem"/>.
    /// </para>
    /// World: ServerSimulation.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(PlanetaryDefenseSlotSyncSystem))]
    public partial class PlanetaryDefenseDepositSystem : SystemBase
    {
        /// <summary>Per-ship metronome accumulator (seconds), keyed by ship entity index.</summary>
        NativeHashMap<int, float> _beatTimers;

        /// <summary>Per-ship continuous still time in a pad zone (seconds), keyed by ship entity index.</summary>
        NativeHashMap<int, float> _stillTimers;

        PlanetShipFamilyConfig _familyConfig;
        bool _familyResolved;

        /// <summary>Allocate beat / still timers; require map + planets.</summary>
        protected override void OnCreate()
        {
            RequireForUpdate<PlanetTag>();
            RequireForUpdate<MapStateSingleton>();
            _beatTimers = new NativeHashMap<int, float>(64, Allocator.Persistent);
            _stillTimers = new NativeHashMap<int, float>(64, Allocator.Persistent);
        }

        /// <summary>Dispose persistent maps.</summary>
        protected override void OnDestroy()
        {
            if (_beatTimers.IsCreated)
                _beatTimers.Dispose();
            if (_stillTimers.IsCreated)
                _stillTimers.Dispose();
        }

        /// <summary>Drain cargo into nearby friendly defense slots.</summary>
        protected override void OnUpdate()
        {
            EnsureFamilyConfig();

            if (!SystemAPI.TryGetSingleton<MapStateSingleton>(out var map) ||
                !ToroidalMapEcs.IsValidMapSize(map.MapWidth, map.MapHeight))
                return;

            float mapW = map.MapWidth;
            float mapH = map.MapHeight;
            float dt = SystemAPI.Time.DeltaTime;
            var em = EntityManager;
            var defaultConfig = PlanetaryDefenseConfig.LoadDefault();
            // Same home size gem deposits use to fill the bank, so the crown gate matches that bar.
            float referenceHomeScale = 0f;
            foreach (var homeTransform in SystemAPI.Query<RefRO<LocalTransform>>().WithAll<HomePlanetTag>())
            {
                referenceHomeScale = homeTransform.ValueRO.Scale;
                break;
            }

            if (referenceHomeScale <= 0.01f)
                referenceHomeScale = MapGenerationConfigUtility.ResolveReferenceHomePlanetScale();

            foreach (var (shipState, shipTransform, shipEntity) in SystemAPI
                         .Query<RefRW<ShipState>, RefRO<LocalTransform>>()
                         .WithAll<ShipTag>()
                         .WithEntityAccess())
            {
                var ship = shipState.ValueRO;
                if (ship.IsDead || ship.AwaitingTeamSelection || ship.Team == TeamId.None)
                    continue;
                if (ship.CurrentGems <= 0.001f)
                    continue;

                // --- Skip ships currently piloting a defense turret ---
                if (em.HasComponent<ShipTurretControlState>(shipEntity) &&
                    em.GetComponentData<ShipTurretControlState>(shipEntity).IsControlling)
                {
                    _beatTimers[shipEntity.Index] = 0f;
                    _stillTimers[shipEntity.Index] = 0f;
                    continue;
                }

                // --- Skip fully moon-docked ships (moon treasury owns that flow) ---
                if (em.HasComponent<ShipMoonDockState>(shipEntity))
                {
                    var dock = em.GetComponentData<ShipMoonDockState>(shipEntity);
                    if (dock.MoonPlanetId != 0 &&
                        dock.LandingProgress >= GemEconomyConstants.MoonLandingCompleteThreshold)
                        continue;
                }

                float3 shipPos = shipTransform.ValueRO.Position;
                shipPos.y = PlanetaryDefenseMath.FixedY;

                // --- Find closest friendly slot zone this ship is inside ---
                if (!TryFindClosestSlotInZone(
                        em, ship.Team, shipPos, mapW, mapH, _familyConfig, defaultConfig,
                        referenceHomeScale,
                        out Entity planetEntity, out int slotIndex, out PlanetaryDefenseConfig config))
                {
                    _beatTimers[shipEntity.Index] = 0f;
                    _stillTimers[shipEntity.Index] = 0f;
                    continue;
                }

                // --- Still gate: must sit nearly still before deposit metronome runs ---
                // [TITAN-ORBIT] ShipKinematics mirrors PhysicsVelocity after physics — planar speed.
                float stillSeconds = math.max(0f, config.depositRequireStillSeconds);
                float speedEps = math.max(0.01f, config.depositStillSpeedEpsilon);
                float planarSpeed = 0f;
                if (em.HasComponent<ShipKinematics>(shipEntity))
                {
                    float3 vel = em.GetComponentData<ShipKinematics>(shipEntity).Velocity;
                    planarSpeed = math.length(new float2(vel.x, vel.z));
                }

                float still = 0f;
                _stillTimers.TryGetValue(shipEntity.Index, out still);
                if (planarSpeed > speedEps)
                    still = 0f;
                else
                    still += dt;
                _stillTimers[shipEntity.Index] = still;

                if (still < stillSeconds)
                {
                    // Not still long enough — do not advance deposit metronome.
                    _beatTimers[shipEntity.Index] = 0f;
                    continue;
                }

                float interval = math.max(0.1f, config.depositChunkIntervalSeconds);
                float timer = 0f;
                _beatTimers.TryGetValue(shipEntity.Index, out timer);
                timer += dt;
                if (timer < interval)
                {
                    _beatTimers[shipEntity.Index] = timer;
                    continue;
                }

                // Spend whole beats if frame hitch piled up (same idea as gem deposit).
                int beats = (int)math.floor(timer / interval);
                timer -= beats * interval;
                _beatTimers[shipEntity.Index] = timer;

                var buffer = em.GetBuffer<PlanetaryDefenseSlotElement>(planetEntity);
                if (slotIndex < 0 || slotIndex >= buffer.Length)
                    continue;

                var planet = em.GetComponentData<PlanetState>(planetEntity);
                // Crown Lv7 needs a full planet gem bank (same gate as Titans).
                // Re-read the bank each beat — moon hits can drop it under the cap mid-deposit.
                float planetScale = referenceHomeScale;
                if (em.HasComponent<LocalTransform>(planetEntity))
                    planetScale = math.max(0.25f, em.GetComponentData<LocalTransform>(planetEntity).Scale);

                int maxTurretLevel = PlanetaryDefenseMath.GetMaxTurretLevelForPlanet(
                    planet.PlanetLevel, planet.CurrentGems, planetScale, referenceHomeScale);

                for (int b = 0; b < beats; b++)
                {
                    // Re-read — prior beat may have upgraded; planet bank can drop under full mid-fight.
                    ship = shipState.ValueRO;
                    if (ship.CurrentGems <= 0.001f)
                        break;

                    planet = em.GetComponentData<PlanetState>(planetEntity);
                    maxTurretLevel = PlanetaryDefenseMath.GetMaxTurretLevelForPlanet(
                        planet.PlanetLevel, planet.CurrentGems, planetScale, referenceHomeScale);

                    var slot = buffer[slotIndex];
                    if (slot.TurretLevel >= maxTurretLevel)
                    {
                        // Cap: refuse gems and keep progress clear so the UI does not "loop".
                        // Also clears partial crown progress if the planet bank drops under full.
                        if (slot.BuildProgress > 0f)
                        {
                            slot.BuildProgress = 0f;
                            buffer[slotIndex] = slot;
                        }
                        break;
                    }

                    float cost = config.GetGemsToNextLevel(slot.TurretLevel);
                    if (cost <= 0.001f)
                        break;

                    float need = cost - slot.BuildProgress;
                    // Already full (or overshot from a prior hitch) — activate/upgrade first.
                    if (need <= 0.001f)
                    {
                        ApplyLevelUpsWhileFull(ref slot, maxTurretLevel, config);
                        buffer[slotIndex] = slot;
                        continue;
                    }

                    float chunk = GemEconomyConstants.GetDepositChunkAmount(
                        ship.ShipLevel, planet.PlanetLevel, ship.CurrentGems);
                    chunk = math.min(chunk, need);
                    chunk = BotGemReserve.ClampSpend(em, shipEntity, ship, chunk);
                    if (chunk <= 0.001f)
                        break;

                    // --- Cargo ↓, slot progress ↑ (no treasury / Bank) ---
                    // Funding a turret with a teammate's gems pays that teammate too.
                    ShipGiftLogic.OnUsed(em, shipEntity, ship.CurrentGems, chunk);
                    ship.CurrentGems -= chunk;
                    shipState.ValueRW = ship;

                    slot.BuildProgress += chunk;
                    ApplyLevelUpsWhileFull(ref slot, maxTurretLevel, config);
                    buffer[slotIndex] = slot;

                    // --- Ghosted presentation beat (same gem-size SFX as moon orbit) ---
                    ShipDepositFeedback.RecordBeat(em, shipEntity, chunk);
                }
            }
        }

        /// <summary>
        /// While <see cref="PlanetaryDefenseSlotElement.BuildProgress"/> covers the next rung cost,
        /// activate/upgrade and subtract that cost. Stops at the planet's max turret level
        /// (including crown Lv7 when the planet gem bank is full).
        /// Prevents the progress UI from wrapping back to 0 without a real level change.
        /// </summary>
        static void ApplyLevelUpsWhileFull(
            ref PlanetaryDefenseSlotElement slot,
            int maxTurretLevel,
            PlanetaryDefenseConfig config)
        {
            // Guard against pathological overfill — enough for empty→crown in one hitch.
            for (int guard = 0; guard < 10; guard++)
            {
                if (slot.TurretLevel >= maxTurretLevel)
                {
                    slot.BuildProgress = 0f;
                    return;
                }

                float cost = config.GetGemsToNextLevel(slot.TurretLevel);
                if (cost <= 0.001f || slot.BuildProgress + 0.0001f < cost)
                    return;

                if (!TryApplyLevelUp(ref slot, maxTurretLevel, config))
                    return;

                slot.BuildProgress = math.max(0f, slot.BuildProgress - cost);
                if (slot.TurretLevel >= maxTurretLevel)
                    slot.BuildProgress = 0f;
            }
        }

        /// <summary>
        /// Activates level 1 or upgrades by one rung; full-heals to the new max HP.
        /// </summary>
        /// <returns>True when the slot level increased.</returns>
        static bool TryApplyLevelUp(
            ref PlanetaryDefenseSlotElement slot,
            int maxTurretLevel,
            PlanetaryDefenseConfig config)
        {
            int next = slot.TurretLevel + 1;
            if (next < 1 || next > maxTurretLevel)
                return false;

            var stats = config.GetLevelStats(next);
            slot.TurretLevel = (byte)next;
            slot.MaxHealth = math.max(1f, stats.maxHealth);
            slot.Health = slot.MaxHealth; // [TITAN-ORBIT] Full heal on activate/upgrade (v1).
            return true;
        }

        /// <summary>
        /// Finds the closest defense slot zone the ship is inside among friendly owned planets.
        /// </summary>
        static bool TryFindClosestSlotInZone(
            EntityManager em,
            TeamId shipTeam,
            float3 shipPos,
            float mapW,
            float mapH,
            PlanetShipFamilyConfig familyConfig,
            PlanetaryDefenseConfig defaultConfig,
            float referenceHomeScale,
            out Entity bestPlanet,
            out int bestSlot,
            out PlanetaryDefenseConfig bestConfig)
        {
            bestPlanet = Entity.Null;
            bestSlot = -1;
            bestConfig = defaultConfig;
            float bestDistSq = float.MaxValue;

            using var planets = em.CreateEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(),
                ComponentType.ReadOnly<PlanetState>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<PlanetaryDefenseSlotElement>());

            using var entities = planets.ToEntityArray(Allocator.Temp);
            for (int p = 0; p < entities.Length; p++)
            {
                Entity planetEntity = entities[p];
                var planet = em.GetComponentData<PlanetState>(planetEntity);
                if (planet.Ownership == TeamId.None || planet.Ownership != shipTeam)
                    continue;
                if (!em.HasBuffer<PlanetaryDefenseSlotElement>(planetEntity))
                    continue;

                var buffer = em.GetBuffer<PlanetaryDefenseSlotElement>(planetEntity);
                if (buffer.Length == 0)
                    continue;

                var config = PlanetaryDefenseConfig.ResolveForFamily(
                    familyConfig, planet.ShipFamilyConfigIndex);
                float zoneR = math.max(0.25f, config.depositZoneRadius);
                float zoneRSq = zoneR * zoneR;

                var planetXf = em.GetComponentData<LocalTransform>(planetEntity);
                float3 planetPos = planetXf.Position;
                float planetSize = math.max(0.25f, planetXf.Scale);
                int slotCount = buffer.Length;

                int maxLvl = PlanetaryDefenseMath.GetMaxTurretLevelForPlanet(
                    planet.PlanetLevel, planet.CurrentGems, planetSize, referenceHomeScale);

                for (int i = 0; i < slotCount; i++)
                {
                    var slot = buffer[i];
                    if (slot.TurretLevel >= maxLvl)
                        continue;

                    float3 slotPos = PlanetaryDefenseMath.GetSlotWorldPositionNear(
                        shipPos, planetPos, planetSize, planet.PlanetLevel,
                        i, slotCount, mapW, mapH);

                    float3 delta = ToroidalMapEcs.ShortestOffsetXZ(shipPos, slotPos, mapW, mapH);
                    float distSq = math.lengthsq(new float3(delta.x, 0f, delta.z));
                    if (distSq > zoneRSq || distSq >= bestDistSq)
                        continue;

                    bestDistSq = distSq;
                    bestPlanet = planetEntity;
                    bestSlot = i;
                    bestConfig = config;
                }
            }

            return bestPlanet != Entity.Null && bestSlot >= 0;
        }

        void EnsureFamilyConfig()
        {
            if (_familyResolved)
                return;
            _familyConfig = UnityEngine.Resources.Load<PlanetShipFamilyConfig>("PlanetShipFamilyConfig");
            _familyResolved = true;
        }
    }
}
