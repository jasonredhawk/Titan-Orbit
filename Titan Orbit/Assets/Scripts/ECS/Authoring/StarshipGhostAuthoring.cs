using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using UnityEngine;

namespace TitanOrbit.ECS.Authoring
{
    /// <summary>
    /// MonoBehaviour authoring component on ship ghost prefabs. The Baker converts this GameObject
    /// hierarchy into an ECS entity with ShipTag, motor/weapon/vitals components, weapon mount buffers,
    /// wing tractor beam buffers, and a placeholder Unity Physics sphere collider replaced at runtime
    /// by <see cref="ShipHullColliderLogic"/> from the chassis visual prefab. Baked into SubScenes
    /// for NetCode ghost replication. Paired with StarshipGhost prefab variants under Assets/Prefabs/Ships/.
    /// </summary>
    public class StarshipGhostAuthoring : MonoBehaviour
    {
        [Header("Motor (level-1 defaults — ShipStatApplyLogic overwrites from chassis)")]
        public float EngineThrust = 40f;
        public float MaxSpeed = 35f;
        public float RotationSpeed = 180f;
        /// <summary>
        /// Bake default only. Live flight reads <c>ShipSpaceBrakeSettings</c>;
        /// <c>ShipStatApplyLogic</c> overwrites this after spawn.
        /// </summary>
        public float BrakeDeceleration = 7f;
        public float Mass = 1f;
        public float RecoilDecayPerSecond = 6f;

        [Header("Weapon (level-1 cannon defaults)")]
        public float FireRate = 2f;
        public float BulletSpeed = 20f;
        public float BulletDamage = 8f;
        public float BulletLifetime = 2f;
        public float BulletMaxDistance = 30f;
        public float MuzzleOffset = 2f;
        public float BulletScale = 1f;

        class Baker : Baker<StarshipGhostAuthoring>
        {
            public override void Bake(StarshipGhostAuthoring authoring)
            {
                // [ECS/DOTS] GetEntity registers this GameObject as a baked entity in the SubScene.
                var entity = GetEntity(TransformUsageFlags.Dynamic);

                // --- Core ship components ---
                AddComponent(entity, new ShipTag());
                AddComponent(entity, new ShipState
                {
                    Health = 100f,
                    MaxHealth = 100f,
                    ShipLevel = 1,
                    BranchIndex = 0,
                    // [TITAN-ORBIT] The starter card is already owned, so the orbit menu can offer it for free later.
                    OwnedLadderMask = OwnedShipLadder.StarterMask,
                    // [TITAN-ORBIT] Starters use home family (AstroEagle). Moon-store purchases on
                    // captured neutrals overwrite this with that planet's ShipFamilyConfigIndex.
                    ShipFamilyConfigIndex = 0,
                    HullBulletBankIndex = 0,
                    GemCapacity = 50f,
                    CurrentEnergy = 50f,
                    MaxEnergy = 50f,
                    PeopleCapacity = 10,
                    // [TITAN-ORBIT] New ships wait for RequestTeamCommand before movement is enabled.
                    AwaitingTeamSelection = true,
                });
                // [NETCODE] ShipLoadoutState MUST be baked — GhostFields (incl. RuntimeBulletIndex)
                // do not replicate when the component is only added at runtime by
                // ShipEnsureComponentsSystem. B-key bullet cycle depends on this ghosting.
                AddComponent(entity, new ShipLoadoutState
                {
                    RocketCount = 0,
                    MineCount = 0,
                    RuntimeBulletIndex = 0,
                    BranchIndex = 0,
                    ChassisIndex = 0,
                    LoadoutBonusSlots = 0,
                });
                // [NETCODE] Loadout buffers must be baked so GhostFields replicate. Runtime-only
                // AddBuffer from ShipEnsureComponentsSystem does not register them on the ghost.
                AddBuffer<EquippedEquipmentElement>(entity);
                AddBuffer<EquippedCardElement>(entity);
                // [NETCODE] Deployed mines must bake so GhostFields replicate. Runtime-only
                // AddBuffer from ShipEnsureComponentsSystem does not register them on the ghost.
                AddBuffer<DeployedMineElement>(entity);
                // Runtime hull bookkeeping — bake so predicted ghosts are not AddComponent'd
                // every chassis pick (structural change + covering bake).
                AddComponent(entity, new ShipHullColliderState());
                // [PHYSICS] Death parks the solid hull blob here and swaps PhysicsCollider
                // to the shared no-collide sphere. Bake so that swap is not a structural add.
                AddComponent(entity, new ShipDeathHeldHullCollider());
                AddComponent(entity, new ShipMotorConfig
                {
                    EngineThrust = authoring.EngineThrust,
                    MaxSpeed = authoring.MaxSpeed,
                    // Bake matches MaxSpeed until ShipStatApplyLogic writes the pre-ability cruise.
                    BaseMaxSpeed = authoring.MaxSpeed,
                    RotationSpeed = authoring.RotationSpeed,
                    BrakeDeceleration = authoring.BrakeDeceleration,
                    Mass = authoring.Mass,
                    RecoilDecayPerSecond = authoring.RecoilDecayPerSecond,
                    ThrustEnergyDrainPerSecond = 0f,
                    OverdriveSpeedMultiplier = ShipOverdriveTuning.SpeedMultiplier,
                    OverdriveThrustMultiplier = ShipOverdriveTuning.ThrustMultiplier,
                    OverdriveEnergyDrainMultiplier = 1f,
                });
                // [TITAN-ORBIT] Pre-physics velocity snapshot for mass-aware bounce (not ghosted —
                // local predicted / server sim only; rewritten every fixed step).
                AddComponent(entity, new ShipPreCollisionVelocity());
                // [TITAN-ORBIT] One positional trim per ship↔ship overlap (not ghosted).
                AddComponent(entity, new ShipShipSlideLatch());
                // [TITAN-ORBIT] Previous-tick asteroid contact normal for motor inward-reject (not ghosted).
                AddComponent(entity, new ShipAsteroidContactState());
                AddComponent(entity, new ShipWeaponConfig
                {
                    FireRate = authoring.FireRate,
                    BulletSpeed = authoring.BulletSpeed,
                    BulletDamage = authoring.BulletDamage,
                    EnergyCostPerShot = authoring.BulletDamage,
                    BulletLifetime = authoring.BulletLifetime,
                    BulletMaxDistance = authoring.BulletMaxDistance,
                    MuzzleOffset = authoring.MuzzleOffset,
                    BulletScale = authoring.BulletScale,
                    ReferenceBulletDamage = authoring.BulletDamage,
                    ReferenceBulletSpeed = authoring.BulletSpeed,
                    // [TITAN-ORBIT] Bake default; ShipStatApplyLogic overwrites from family.weaponFireMode.
                    FireMode = ShipWeaponFireMode.EnergyHybrid,
                });
                AddComponent(entity, new ShipVitalsConfig
                {
                    HealthRegenPerSecond = 6f,
                    EnergyRegenPerSecond = 5f,
                    HealthRegenDelayAfterDamage = ShipVitalsSettingsCache.HealthRegenDelayAfterDamage,
                });
                AddComponent(entity, new ShipVitalsState());
                AddComponent(entity, new ShipAttributeUpgradeState());
                // [NETCODE] NextMountIndex is the only GhostField. Bake the component
                // so the arsenal can see which square is charging on a short pool.
                AddComponent(entity, new ShipWeaponState { LastFiredMountIndex = -1 });
                // [NETCODE] Arsenal mute mask MUST bake — GhostFields do not replicate
                // when ShipEnsureComponentsSystem adds this only at runtime.
                AddComponent(entity, ShipWeaponArmState.AllOn);
                AddComponent(entity, new ShipOrbitState());
                // [TITAN-ORBIT] Sticky friendly-triangle thrust latch — not a MovementSpeed attribute.
                AddComponent(entity, new ShipTerritoryBoostLatch
                {
                    LatchedMult = 1f,
                    HoldUntilElapsed = -1.0,
                    LastAppliedMaxSpeed = 0f,
                });
                AddComponent(entity, new ShipMoonDockState());
                // [NETCODE] Turret possession mode — must bake so IsControlling / PlanetId replicate.
                AddComponent(entity, new ShipTurretControlState());
                // [NETCODE] MEGA identity + per-mount aim slots — must bake so GhostFields replicate.
                AddComponent(entity, new MegaShipState());
                // [NETCODE] Colorize accents + player thruster style — must bake so remotes see both.
                AddComponent(entity, new ShipAccentColors());
                // [NETCODE] AI hull skin copy. Inactive on player ships. Must bake so WebGL
                // clients rebuild the mesh when a commander retasks a bot.
                AddComponent(entity, new BotShipLook());
                // [NETCODE] Commander AI focus mask. Must bake so the leaderboard
                // sees the same bits the server brain is flying. Zero reads as classic.
                AddComponent(entity, new BotAiFocus
                {
                    Mask = (byte)TheatricalAiFocusRules.Classic,
                });
                // [NETCODE] AI aim-line target. Must bake so GhostFields replicate.
                // Player hulls stay empty. The server writes only when the target changes.
                AddComponent(entity, new BotShipAim());
                AddBuffer<MegaShipGunnerSlotElement>(entity);
                AddComponent(entity, new ShipDepositIntent());
                // [NETCODE] Server bumps BeatSequence each deposit chunk; clients play SFX/UI from it.
                AddComponent(entity, new ShipDepositFeedback());
                // [NETCODE] Match-long kill/mine/transport scores — must be baked so GhostFields replicate.
                // Runtime-only AddComponent would leave clients stuck at zero (same trap as ShipLoadoutState).
                AddComponent(entity, new ShipMatchStats());
                // [NETCODE] Escort HP / amount / in-flight flag — must bake to replicate.
                AddBuffer<PeopleEscortVitalElement>(entity);
                // [TITAN-ORBIT] Server-only last-damager for kill credit — not ghosted.
                AddComponent(entity, new ShipCombatAttribution());
                // [NETCODE] Death-explosion seed + impulse — must bake so GhostField replicates.
                AddComponent(entity, new ShipDeathVfxState());
                // [NETCODE] ShipInput is IInputComponentData — replicated from owner client each tick.
                AddComponent(entity, new ShipInput { DisableSpaceBrakes = false });
                AddComponent(entity, new ShipKinematics());
                // Client respawn latch. Not a GhostField — rollback must not restore it.
                // Older subscenes get the same component from ShipEnsureComponentsSystem.
                AddComponent(entity, new ShipPredictionSmoothGate());
                // [NETCODE] Clamped flight anchor for remote motor prediction. Runtime
                // AddComponent does not register GhostFields, so remotes would never see it.
                AddComponent(entity, new ShipRemoteFlightSample());
                // [NETCODE] Shock expiry must bake so GhostField replicates to owner prediction.
                AddComponent(entity, new ShipElectricShockState());
                AddComponent(entity, new ShipBurnOverTimeState());
                BakeWeaponMounts(authoring, entity);
                BakeWingTractorBeams(authoring, entity);
                BakeShipPhysicsBody(entity, authoring.Mass);
            }

            /// <summary>
            /// Bakes a fully dynamic Unity Physics sphere collider. Thrust and brakes are applied by
            /// <see cref="ShipPhysicsDriveSystem"/> via impulses and <see cref="PhysicsDamping"/>.
            /// </summary>
            void BakeShipPhysicsBody(Entity shipEntity, float mass)
            {
                float radius = BodyCollisionMath.GetShipHullRadiusWorld(1f);
                // [PHYSICS] Raise collision events so server ramming can see real hull contacts
                // (not proximity). Combined with world materials via flag OR.
                var material = ShipHullColliderLogic.CreateHullMaterial();

                var collider = Unity.Physics.SphereCollider.Create(
                    new SphereGeometry { Center = float3.zero, Radius = radius },
                    TitanOrbitPhysicsLayers.Ship,
                    material);
                AddBlobAsset(ref collider, out _);
                AddComponent(shipEntity, new PhysicsCollider { Value = collider });
                AddSharedComponent(shipEntity, new PhysicsWorldIndex(0));
                AddComponent(shipEntity, PhysicsVelocity.Zero);

                var physicsMass = PhysicsMass.CreateDynamic(collider.Value.MassProperties, math.max(0.5f, mass));
                AddComponent(shipEntity, physicsMass);
                AddComponent(shipEntity, new PhysicsGravityFactor { Value = 0f });
                AddComponent(shipEntity, new PhysicsDamping { Linear = 0f, Angular = 0f });
                // Solver must not integrate or depenetrate the hull. Flight and ship-vs-ship
                // are the shared tick. A dynamic body bounces the local ship off a remote
                // that has no physics velocity, then the server pull fights that bounce.
                AddComponent(shipEntity, new PhysicsMassOverride
                {
                    IsKinematic = 1,
                    SetVelocityToZero = 1,
                });
            }

            /// <summary>
            /// Collects child ShipWeaponMountAuthoring transforms into a DynamicBuffer for
            /// multi-cannon ships. Falls back to "Weapon" named children. Empty buffer = unarmed
            /// (no synthetic centerline muzzle).
            /// </summary>
            void BakeWeaponMounts(StarshipGhostAuthoring authoring, Entity shipEntity)
            {
                var mounts = AddBuffer<ShipWeaponMountElement>(shipEntity);
                Transform hullRoot = authoring.transform;
                var mountAuthorings = authoring.GetComponentsInChildren<ShipWeaponMountAuthoring>(true);
                for (int i = 0; i < mountAuthorings.Length; i++)
                {
                    var mount = mountAuthorings[i];
                    if (mount == null || mount.transform == hullRoot)
                        continue;

                    ShipChassisPrefabBakeUtility.GetHullRootLocalPose(
                        hullRoot, mount.transform, out float3 localPos, out quaternion localRot);
                    quaternion planarRot = ShipChassisPrefabBakeUtility.ToPlanarYawLocalRotation(localRot);
                    mounts.Add(new ShipWeaponMountElement
                    {
                        LocalPosition = localPos,
                        MuzzleTipLocal = ShipChassisPrefabBakeUtility.MeasureMuzzleTipLocal(
                            hullRoot, mount.transform, planarRot),
                        LocalRotation = planarRot,
                        DirectionAngleDeg = mount.DirectionAngleDeg,
                        CannonIndex = mount.CannonIndex,
                    });
                }

                if (mounts.Length == 0)
                {
                    var assemblies = new System.Collections.Generic.List<Transform>(16);
                    MegaShipPartClassifier.CollectWeaponAssemblies(hullRoot, assemblies);
                    for (int i = 0; i < assemblies.Count; i++)
                    {
                        Transform t = assemblies[i];
                        if (t == null || t == hullRoot)
                            continue;

                        ShipChassisPrefabBakeUtility.GetHullRootLocalPose(
                            hullRoot, t, out float3 localPos, out quaternion localRot);
                        quaternion planarRot = ShipChassisPrefabBakeUtility.ToPlanarYawLocalRotation(localRot);
                        mounts.Add(new ShipWeaponMountElement
                        {
                            LocalPosition = localPos,
                            MuzzleTipLocal = ShipChassisPrefabBakeUtility.MeasureMuzzleTipLocal(
                                hullRoot, t, planarRot),
                            LocalRotation = planarRot,
                            DirectionAngleDeg = 0f,
                            CannonIndex = mounts.Length,
                        });
                    }
                }
                else
                {
                    // [TITAN-ORBIT] Prefabs often leave every CannonIndex at 0 — uniquify so
                    // round-robin slots stay paired with the same live barrel.
                    EnsureUniqueBakedCannonIndices(mounts);
                }
                // [TITAN-ORBIT] Intentionally no MuzzleOffset fallback — unarmed ships stay empty.

                // [NETCODE] Ready timers must bake or the arsenal squares never see
                // the server delay. Same length as the mount buffer; runtime chassis
                // swaps resize it in PublishReadyTimers.
                var ready = AddBuffer<ShipWeaponReadyElement>(shipEntity);
                for (int i = 0; i < mounts.Length; i++)
                    ready.Add(default);
            }

            /// <summary>
            /// Rewrites all-equal CannonIndex values to 0..N-1 in buffer order.
            /// </summary>
            static void EnsureUniqueBakedCannonIndices(DynamicBuffer<ShipWeaponMountElement> mounts)
            {
                if (mounts.Length <= 1)
                    return;

                bool allSame = true;
                int first = mounts[0].CannonIndex;
                for (int i = 1; i < mounts.Length; i++)
                {
                    if (mounts[i].CannonIndex != first)
                    {
                        allSame = false;
                        break;
                    }
                }

                if (!allSame)
                    return;

                for (int i = 0; i < mounts.Length; i++)
                {
                    var m = mounts[i];
                    m.CannonIndex = i;
                    mounts[i] = m;
                }
            }

            /// <summary>
            /// Collects wing tractor beam child authorings for gem collection gameplay.
            /// Stores hull-root-local unscaled offsets (not immediate-parent localPosition).
            /// </summary>
            void BakeWingTractorBeams(StarshipGhostAuthoring authoring, Entity shipEntity)
            {
                var wings = AddBuffer<ShipWingTractorBeamElement>(shipEntity);
                Transform hullRoot = authoring.transform;
                var wingAuthorings = authoring.GetComponentsInChildren<ShipWingTractorBeamAuthoring>(true);
                for (int i = 0; i < wingAuthorings.Length; i++)
                {
                    var wing = wingAuthorings[i];
                    if (wing == null || wing.transform == hullRoot)
                        continue;

                    // [TITAN-ORBIT] Same hull-root rule as BakeWeaponMounts — nested wings on upgrade
                    // chassis were baking parent-local offsets and drawing beams outside the hull.
                    ShipChassisPrefabBakeUtility.GetHullRootLocalPose(
                        hullRoot, wing.transform, out float3 localPos, out _);
                    wings.Add(new ShipWingTractorBeamElement
                    {
                        LocalPosition = localPos,
                        TractorBeamDistance = wing.tractorBeamDistance,
                        TractorBeamDistancePerLevel = wing.tractorBeamDistancePerExtraLevel,
                        TractorBeamPower = wing.tractorBeamPower,
                        TractorBeamPowerPerLevel = wing.tractorBeamPowerPerExtraLevel,
                        MaxGems = wing.maxGems,
                        MaxGemsPerLevel = wing.maxGemsPerExtraLevel,
                    });
                }

                if (wings.Length == 0)
                {
                    foreach (var t in authoring.GetComponentsInChildren<Transform>(true))
                    {
                        if (t == hullRoot || !t.name.Contains("Wing"))
                            continue;
                        if (t.name.Contains("Weapon"))
                            continue;

                        ShipChassisPrefabBakeUtility.GetHullRootLocalPose(
                            hullRoot, t, out float3 localPos, out _);
                        wings.Add(new ShipWingTractorBeamElement
                        {
                            LocalPosition = localPos,
                            TractorBeamDistance = 3f,
                            TractorBeamDistancePerLevel = 0.75f,
                            TractorBeamPower = 4f,
                            TractorBeamPowerPerLevel = 1f,
                            MaxGems = 8f,
                            MaxGemsPerLevel = 2f,
                        });
                    }

                    // No Wing child (including titan / MEGA hulls) — still one beam on the hull.
                    if (wings.Length == 0)
                        wings.Add(ShipWingTractorBeamElement.CreateDefaultHullBeam());
                }
            }
        }
    }
}
