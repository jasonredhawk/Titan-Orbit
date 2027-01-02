using TitanOrbit.Data;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Safety net that adds missing runtime ship components at load time. Authoring should bake
    /// everything via <see cref="Authoring.StarshipGhostAuthoring"/>, but this system ensures
    /// older prefabs and runtime-spawned ships never hit null-component errors in motor hot paths.
    /// Runs in <see cref="SimulationSystemGroup"/> (variable step) before the predicted fixed-step motor.
    /// Uses EntityCommandBuffer so structural changes don't invalidate parallel queries mid-frame.
    /// <para>
    /// [ECS/DOTS] Do not UpdateBefore systems in <see cref="PredictedFixedStepSimulationSystemGroup"/> —
    /// those are a different group instance and Unity logs invalid-attribute warnings every world create.
    /// </para>
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation)]
    public partial struct ShipEnsureComponentsSystem : ISystem
    {
        public void OnUpdate(ref SystemState state)
        {
            // [TITAN-ORBIT] Client: ship WithEntityAccess during GhostSpawn Instantiates Crash!!!
            // (TeamChoiceResult — Settling OFF, backlog ON). Server always runs. Local Host shares
            // ClientJoinSettleCache statics — must gate with IsClient(), not the flag alone.
            if (state.World.IsClient() && ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return;

            var ecb = new EntityCommandBuffer(Allocator.Temp);

            // --- Kinematics mirror (velocity for gameplay reads) ---
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipKinematics>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipKinematics());

            // Respawn snap latch for owner prediction smoothing. Not ghosted.
            // Baked on current ship ghosts; this covers older subscenes.
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipPredictionSmoothGate>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipPredictionSmoothGate());

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<PhysicsDamping>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new PhysicsDamping { Linear = 0.15f, Angular = 2f });

            // --- Weapon defaults (overwritten by ShipStatApplyLogic when chassis applies) ---
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipWeaponConfig>()
                         .WithEntityAccess())
            {
                ecb.AddComponent(entity, new ShipWeaponConfig
                {
                    FireRate = 2f,
                    BulletSpeed = 20f,
                    BulletDamage = 8f,
                    EnergyCostPerShot = 8f,
                    BulletLifetime = 2f,
                    BulletMaxDistance = ShipWeaponConfig.DefaultBulletMaxDistance,
                    MuzzleOffset = 2f,
                    BulletScale = 1f,
                    ReferenceBulletDamage = 8f,
                    ReferenceBulletSpeed = 20f,
                    // [TITAN-ORBIT] Overwritten by ShipStatApplyLogic from family.weaponFireMode.
                    FireMode = ShipWeaponFireMode.EnergyHybrid,
                });
            }

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipVitalsConfig>()
                         .WithEntityAccess())
            {
                ecb.AddComponent(entity, new ShipVitalsConfig
                {
                    HealthRegenPerSecond = 6f,
                    EnergyRegenPerSecond = 5f,
                    HealthRegenDelayAfterDamage = ShipVitalsSettingsCache.HealthRegenDelayAfterDamage,
                });
            }

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipVitalsState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipVitalsState());

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipWeaponState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipWeaponState { LastFiredMountIndex = -1 });

            // [NETCODE] Prefer baking ShipWeaponArmState. Runtime add covers older
            // SubScenes; GhostFields will not replicate until the ship ghost is rebaked.
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipWeaponArmState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, ShipWeaponArmState.AllOn);

            // --- Weapon mounts and wing tractor beams (DynamicBuffer for multi-mount ships) ---
            // [TITAN-ORBIT] Empty mount buffer = intentional unarmed ship — never inject a fake muzzle.
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>().WithEntityAccess())
            {
                if (!state.EntityManager.HasBuffer<ShipWeaponMountElement>(entity))
                    ecb.AddBuffer<ShipWeaponMountElement>(entity);

                if (!state.EntityManager.HasBuffer<ShipWeaponReadyElement>(entity))
                    ecb.AddBuffer<ShipWeaponReadyElement>(entity);

                if (!state.EntityManager.HasBuffer<ShipWingTractorBeamElement>(entity))
                    ecb.AddBuffer<ShipWingTractorBeamElement>(entity);
            }

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipOrbitState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipOrbitState());

            // --- Friendly-triangle speed sticky latch (not ghosted; motor recomputes each tick) ---
            // [TITAN-ORBIT] Without this, IJobEntity ShipPhysicsDriveJob skips ships missing the
            // component and territory boost never applies on older prefabs.
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipTerritoryBoostLatch>()
                         .WithEntityAccess())
            {
                ecb.AddComponent(entity, new ShipTerritoryBoostLatch
                {
                    LatchedMult = 1f,
                    HoldUntilElapsed = -1.0,
                    LastAppliedMaxSpeed = 0f,
                });
            }

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipMoonDockState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipMoonDockState());

            // --- Ghosted planetary-defense turret possession (prefer bake on ship ghost) ---
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipTurretControlState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipTurretControlState());

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<MegaShipState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new MegaShipState());

            // [NETCODE] Prefer baking ShipAccentColors. Runtime add covers older SubScenes;
            // GhostFields will not replicate until the ship ghost is rebaked.
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipAccentColors>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipAccentColors());

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<MegaShipGunnerSlotElement>()
                         .WithEntityAccess())
                ecb.AddBuffer<MegaShipGunnerSlotElement>(entity);

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipDepositIntent>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipDepositIntent());

            // --- Ghosted deposit beat feedback (SFX / Orbit Menu follow BeatSequence) ---
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipDepositFeedback>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipDepositFeedback());

            // --- Server-only deposit metronome timer (not ghosted) ---
            // [TITAN-ORBIT] Clients present from ShipDepositFeedback; only the server sim needs Accum.
            if (state.World.IsServer())
            {
                foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                             .WithNone<ShipDepositBeatTimer>()
                             .WithEntityAccess())
                    ecb.AddComponent(entity, new ShipDepositBeatTimer());

                foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                             .WithNone<ShipGemExpelTimer>()
                             .WithEntityAccess())
                    ecb.AddComponent(entity, new ShipGemExpelTimer());

                foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                             .WithNone<ShipTroopDropTimer>()
                             .WithEntityAccess())
                    ecb.AddComponent(entity, new ShipTroopDropTimer());

                // Server-only quiet-period clock for escort HP. Not a ghost field.
                foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                             .WithNone<PeopleEscortRegenSample>()
                             .WithEntityAccess())
                    ecb.AddBuffer<PeopleEscortRegenSample>(entity);

                foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                             .WithNone<MegaShipAutoAimSlotElement>()
                             .WithEntityAccess())
                    ecb.AddBuffer<MegaShipAutoAimSlotElement>(entity);

                // --- Server-only ramming contact sticky bookkeeping ---
                foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>().WithEntityAccess())
                {
                    if (!state.EntityManager.HasBuffer<ShipRamContactElement>(entity))
                        ecb.AddBuffer<ShipRamContactElement>(entity);
                }
            }

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipLoadoutState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipLoadoutState());

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>().WithEntityAccess())
            {
                if (!state.EntityManager.HasBuffer<EquippedEquipmentElement>(entity))
                    ecb.AddBuffer<EquippedEquipmentElement>(entity);
                if (!state.EntityManager.HasBuffer<EquippedCardElement>(entity))
                    ecb.AddBuffer<EquippedCardElement>(entity);
                if (!state.EntityManager.HasBuffer<DeployedMineElement>(entity))
                    ecb.AddBuffer<DeployedMineElement>(entity);
                // [NETCODE] Prefer bake on StarshipGhost — runtime-only AddBuffer does not replicate.
                if (!state.EntityManager.HasBuffer<PeopleEscortVitalElement>(entity))
                    ecb.AddBuffer<PeopleEscortVitalElement>(entity);
            }

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipPeopleTransferState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipPeopleTransferState());

            // --- Pre-physics velocity snapshot for mass-aware bounce ---
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipPreCollisionVelocity>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipPreCollisionVelocity());

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipShipSlideLatch>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipShipSlideLatch());

            // --- Asteroid contact cache for motor inward-reject while grinding ---
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipAsteroidContactState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipAsteroidContactState());

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<PhysicsMassOverride>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new PhysicsMassOverride
                {
                    IsKinematic = 1,
                    SetVelocityToZero = 1,
                });

            // --- Match stats (ghosted) + combat attribution (server-only) ---
            // [NETCODE] Prefer baking ShipMatchStats on the ghost prefab. This ensure path covers
            // older SubScenes; if the component was never registered as a ghost field on the prefab,
            // clients may still see zeros until the ship ghost is rebaked.
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipMatchStats>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipMatchStats());

            if (state.World.IsServer())
            {
                foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                             .WithNone<ShipCombatAttribution>()
                             .WithEntityAccess())
                    ecb.AddComponent(entity, new ShipCombatAttribution());

                // Server-only. Not baked onto the ghost — a ghost field would replicate
                // every damage tick. The win RPC is the only time clients see it.
                foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                             .WithNone<ShipHonorStats>()
                             .WithEntityAccess())
                    ecb.AddComponent(entity, new ShipHonorStats());

                // Server-only list of whose gems are in this hold. See ShipGiftLogic.
                foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                             .WithNone<ShipGiftCredit>()
                             .WithEntityAccess())
                    ecb.AddBuffer<ShipGiftCredit>(entity);
            }

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipElectricShockState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipElectricShockState());

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipBurnOverTimeState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipBurnOverTimeState());

            // [NETCODE] Prefer baking ShipDeathVfxState. Runtime add covers older SubScenes;
            // GhostField Packed will not replicate until the ship ghost is rebaked.
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<ShipDeathVfxState>()
                         .WithEntityAccess())
                ecb.AddComponent(entity, new ShipDeathVfxState());

            foreach (var (_, entity) in SystemAPI.Query<RefRO<ShipTag>>()
                         .WithNone<BurnOverTimeElement>()
                         .WithEntityAccess())
                ecb.AddBuffer<BurnOverTimeElement>(entity);

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }
    }
}
