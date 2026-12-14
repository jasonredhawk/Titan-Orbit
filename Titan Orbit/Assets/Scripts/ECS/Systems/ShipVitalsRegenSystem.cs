using TitanOrbit.Data;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-authoritative energy regeneration from ship-family vitals config.
    /// Runs each simulation tick before <see cref="BulletSimulationSystem"/> so the
    /// pool refills before shots spend it. Hull regen is
    /// <see cref="ShipHullRegenSystem"/>, which runs after damage so a hit
    /// cannot be healed on the same tick. Skips dead ships and ships awaiting team selection.
    /// <para>
    /// [TITAN-ORBIT] Dual-resource death: if hull and cargo are both empty, mark dead
    /// <b>before</b> weapons run so a 0/0 frame cannot shoot or heal out of death.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(BulletSimulationSystem))]
    public partial struct ShipVitalsRegenSystem : ISystem
    {
        /// <summary>Energy regen pass for every living ship with vitals config.</summary>
        public void OnUpdate(ref SystemState state)
        {
            float dt = SystemAPI.Time.DeltaTime;
            if (dt <= 0f)
                return;

            foreach (var (ship, vitals, entity) in SystemAPI
                         .Query<RefRW<ShipState>, RefRO<ShipVitalsConfig>>()
                         .WithAll<ShipTag>()
                         .WithEntityAccess())
            {
                if (ship.ValueRO.IsDead || ship.ValueRO.AwaitingTeamSelection)
                    continue;

                ref var s = ref ship.ValueRW;

                // --- Death latch before weapons ---
                // Deposit / combat may leave Health=0 and Gems=0 without setting IsDead yet.
                float health = s.Health;
                float gems = s.CurrentGems;
                bool isDead = s.IsDead;
                if (ShipDamageLogic.TryMarkDeadIfHullAndGemsDepleted(ref health, ref gems, ref isDead))
                {
                    s.Health = health;
                    s.CurrentGems = gems;
                    s.IsDead = isDead;
                    continue;
                }

                var cfg = vitals.ValueRO;

                // A live cannon burn spends energy in BulletSimulationSystem this tick.
                // Regen used to replace that cost before the bar was drawn, so the
                // pool sat on full while the beams were on.
                bool laserBurning = SystemAPI.HasComponent<MegaShipState>(entity)
                    && SystemAPI.GetComponent<MegaShipState>(entity).IsMega
                    && SystemAPI.GetComponent<MegaShipState>(entity).CannonLaserPulseOn;

                // --- Energy regen (paused for the whole cannon burn) ---
                if (!laserBurning && s.CurrentEnergy < s.MaxEnergy && cfg.EnergyRegenPerSecond > 0f)
                {
                    s.CurrentEnergy = UnityEngine.Mathf.Min(
                        s.MaxEnergy,
                        s.CurrentEnergy + cfg.EnergyRegenPerSecond * dt);
                }
            }
        }
    }

    /// <summary>
    /// Server hull regeneration. Runs after bullets, burns, mines, rams, and the
    /// cannon laser so this tick's damage is already on <see cref="ShipState.Health"/>.
    /// <para>
    /// [TITAN-ORBIT] Regen stops the moment hull points fall, then stays off until
    /// <see cref="ShipVitalsSettings.healthRegenDelayAfterDamage"/> seconds (1 by default)
    /// pass with no further loss. The pause is taken from the health drop itself,
    /// on this system's clock — a hit still counts when a damage system stamped a
    /// different timer or none at all. Docked-hull card regen still heals immediately.
    /// Gem tractor beams read <see cref="ShipVitalsState.LastHullDamageTime"/> after this
    /// system and stay off for <see cref="ShipDamageQuietPeriod.TractorBeamDisableSeconds"/>
    /// (3 seconds), which is longer than this regen pause. Hull-collider scoop does not wait.
    /// Asteroid ram and grind set <see cref="ShipVitalsState.DamageQuietPending"/> in the
    /// fixed step; this system stamps the simulation clock so that hit restarts both waits,
    /// including a cargo spill after the hull is already empty.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(PredictedFixedStepSimulationSystemGroup))]
    [UpdateAfter(typeof(BulletSimulationSystem))]
    [UpdateAfter(typeof(CannonLaserCombatSystem))]
    [UpdateAfter(typeof(MineSimulationSystem))]
    [UpdateAfter(typeof(BulletBankStatusTickSystem))]
    public partial struct ShipHullRegenSystem : ISystem
    {
        /// <summary>Hull regen pass. One ship loop, no per-tick allocations.</summary>
        public void OnUpdate(ref SystemState state)
        {
            float dt = SystemAPI.Time.DeltaTime;

            // Same World.ElapsedTime the damage systems outside the fixed step use.
            // Ram/grind only set DamageQuietPending — their fixed-step ElapsedTime can
            // already be older than the 3 second tractor wait. A health drop or that
            // flag stamps THIS clock, so regen and beams both restart on the last hit.
            double now = SystemAPI.Time.ElapsedTime;
            float delay = ShipVitalsSettingsCache.HealthRegenDelayAfterDamage;

            foreach (var (ship, vitals, vitalsState, entity) in SystemAPI
                         .Query<RefRW<ShipState>, RefRO<ShipVitalsConfig>, RefRW<ShipVitalsState>>()
                         .WithAll<ShipTag>()
                         .WithEntityAccess())
            {
                ref var tracked = ref vitalsState.ValueRW;
                bool pendingHit = tracked.DamageQuietPending != 0;
                tracked.DamageQuietPending = 0;

                // A fresh life must not inherit the hit that killed the previous one.
                if (ship.ValueRO.IsDead)
                {
                    tracked.LastHullDamageTime = 0.0;
                    tracked.HasHealthSample = 0;
                    continue;
                }

                if (ship.ValueRO.AwaitingTeamSelection)
                    continue;

                ref var s = ref ship.ValueRW;

                // Laser / mine may have emptied hull and cargo after the early death latch.
                float health = s.Health;
                float gems = s.CurrentGems;
                bool isDead = s.IsDead;
                if (ShipDamageLogic.TryMarkDeadIfHullAndGemsDepleted(ref health, ref gems, ref isDead))
                {
                    s.Health = health;
                    s.CurrentGems = gems;
                    s.IsDead = isDead;
                    tracked.LastHullDamageTime = 0.0;
                    tracked.HasHealthSample = 0;
                    continue;
                }

                float healthNow = s.Health;

                // --- Any new damage restarts regen and the tractor wait ---
                // Compare against last pass, not only LastHullDamageTime. That timestamp
                // is written by each weapon, sometimes with a different clock, and a miss
                // used to let regen climb the bar while shots were still landing.
                // The first pass has no sample yet: a hull already under max (hit earlier
                // this tick) still starts the wait. DamageQuietPending covers asteroid
                // impact and grind, including cargo spilled after hull points hit 0
                // (health does not fall on those pulses, so the sample compare misses them).
                bool hullFell = tracked.HasHealthSample != 0 &&
                    healthNow < tracked.HealthAtLastRegenPass - ShipDamageLogic.DeathThreshold;
                bool firstLookAlreadyHurt = tracked.HasHealthSample == 0 &&
                    healthNow < s.MaxHealth - ShipDamageLogic.DeathThreshold;
                if (hullFell || firstLookAlreadyHurt || pendingHit)
                    tracked.LastHullDamageTime = now;

                if (dt <= 0f)
                {
                    tracked.HealthAtLastRegenPass = s.Health;
                    tracked.HasHealthSample = 1;
                    continue;
                }

                var cfg = vitals.ValueRO;
                float dockRegen = 0f;
                if (ShipMoonDockState.IsFullyLandedOnMoon(state.EntityManager, entity))
                    dockRegen = CardEffectQuery.GetValue(state.EntityManager, entity, CardEffectKind.DockedHullRegenAdd);

                // Allowed while cargo remains even if hull is briefly 0.
                // Docked-hull card add bypasses the delay (landed hulls are damage-immune).
                if (s.Health < s.MaxHealth && (cfg.HealthRegenPerSecond > 0f || dockRegen > 0f))
                {
                    float regen = 0f;
                    bool quietPeriodOver = now >= tracked.LastHullDamageTime + delay;
                    if (cfg.HealthRegenPerSecond > 0f && quietPeriodOver)
                        regen += cfg.HealthRegenPerSecond;
                    regen += dockRegen;
                    if (regen > 0f)
                    {
                        s.Health = UnityEngine.Mathf.Min(
                            s.MaxHealth,
                            s.Health + regen * dt);
                    }
                }

                // Store post-regen hull so the next tick's drop is a real hit,
                // not the healing we just applied.
                tracked.HealthAtLastRegenPass = s.Health;
                tracked.HasHealthSample = 1;
            }
        }
    }

    /// <summary>
    /// Client copy of the hull-hit clock. <see cref="ShipVitalsState"/> is not ghosted, so
    /// each client stamps <see cref="ShipVitalsState.LastHullDamageTime"/> from the replicated
    /// Health drop, on this world's <c>ElapsedTime</c>. Local gem hide uses that stamp with
    /// <see cref="ShipDamageQuietPeriod"/> (3 seconds) so wing-tip orphans are not eaten while
    /// the server is only scooping with the hull collider. Does not heal.
    /// A dead hull clears the stamp so respawn does not keep beams off.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(GemClientOrphanHideSystem))]
    public partial struct ShipClientHullDamageClockSystem : ISystem
    {
        /// <summary>One ship loop. Stores the sample after the drop test, same as server regen.</summary>
        public void OnUpdate(ref SystemState state)
        {
            double now = SystemAPI.Time.ElapsedTime;

            foreach (var (ship, vitals) in SystemAPI
                         .Query<RefRO<ShipState>, RefRW<ShipVitalsState>>()
                         .WithAll<ShipTag>())
            {
                ref var tracked = ref vitals.ValueRW;
                if (ship.ValueRO.IsDead)
                {
                    tracked.LastHullDamageTime = 0.0;
                    tracked.HasHealthSample = 0;
                    tracked.HasGemSample = 0;
                    tracked.DamageQuietPending = 0;
                    continue;
                }

                if (ship.ValueRO.AwaitingTeamSelection)
                    continue;

                float healthNow = ship.ValueRO.Health;
                float gemsNow = ship.ValueRO.CurrentGems;
                bool hullFell = tracked.HasHealthSample != 0 &&
                    healthNow < tracked.HealthAtLastRegenPass - ShipDamageLogic.DeathThreshold;
                bool firstLookAlreadyHurt = tracked.HasHealthSample == 0 &&
                    healthNow < ship.ValueRO.MaxHealth - ShipDamageLogic.DeathThreshold;
                // Hull already empty: replicated cargo loss is the grind/ram spill.
                // Health does not move on those hits, so the hull sample never restarts the wait.
                bool cargoSpill = tracked.HasGemSample != 0 &&
                    healthNow <= ShipDamageLogic.DeathThreshold &&
                    gemsNow < tracked.GemsAtLastSample - ShipDamageLogic.DeathThreshold;
                if (hullFell || firstLookAlreadyHurt || cargoSpill)
                    tracked.LastHullDamageTime = now;

                tracked.HealthAtLastRegenPass = healthNow;
                tracked.HasHealthSample = 1;
                tracked.GemsAtLastSample = gemsNow;
                tracked.HasGemSample = 1;
            }
        }
    }
}
