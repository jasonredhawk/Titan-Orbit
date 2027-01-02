using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;
using Material = Unity.Physics.Material;
using PhysicsColliderBlob = Unity.Physics.Collider;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Tracks which chassis visual prefab last built the ship's <see cref="PhysicsCollider"/>.
    /// Compared each frame by <see cref="ShipHullColliderSyncSystem"/> so chassis,
    /// bottom-bar attribute upgrades, and moon-store component grow rebuild hull shape.
    /// </summary>
    public struct ShipHullColliderState : IComponentData
    {
        /// <summary>Last chassis id whose prefab was baked into PhysicsCollider.</summary>
        public FixedString64Bytes ChassisId;
        /// <summary>Last <see cref="ShipState.ShipLevel"/> used for chassis resolve.</summary>
        public int AppliedShipLevel;
        /// <summary>Last upgrade-tree branch index used for chassis resolve.</summary>
        public int AppliedBranchIndex;
        /// <summary>
        /// Sum of the growth steps at last bake
        /// (<see cref="ShipComponentAttributeScaleLogic.ReadGrowthSteps"/>: upgrades plus ship levels).
        /// When this changes, part meshes and collider children must grow together.
        /// </summary>
        public int AppliedAttributeSum;
        /// <summary>
        /// Hash of moon-store ship components, ship level and fleet rolls at last bake
        /// (<see cref="ShipComponentStoreVisualScaleLogic.ComputeEquipmentScaleKey"/>).
        /// 0 = no extras. Purchase / discard must rebuild covering colliders with the new grow.
        /// </summary>
        public int AppliedEquipmentScaleKey;
        /// <summary>
        /// Last B-key <see cref="ShipLoadoutState.RuntimeBulletIndex"/> baked into covering hull
        /// (weapon mesh remaps). -1 = unset.
        /// </summary>
        public int AppliedRuntimeBulletIndex;
        /// <summary>
        /// Last <see cref="MegaShipCatalog.HullColliderRevision"/> baked for a MEGA.
        /// 0 on older hulls so the next catalog pass rebuilds from each part's authored colliders.
        /// </summary>
        public int AppliedMegaColliderRevision;
        /// <summary>
        /// Last <see cref="ShipHullColliderLogic.HullMaterialRevision"/> baked into this hull.
        /// Bump the constant when restitution/friction changes so live ships rebuild.
        /// </summary>
        public int AppliedHullMaterialRevision;

        /// <summary>
        /// Last <see cref="ShipState.Team"/> written into the sphere <see cref="CollisionFilter"/>.
        /// Friendly moon shields are excluded for this team.
        /// </summary>
        public byte AppliedTeam;

        /// <summary>
        /// Max of the cached covering ellipsoid extents (presentation space).
        /// World size is this × <c>LocalTransform.Scale</c>. 0 = not computed yet.
        /// </summary>
        public float AppliedCoveringRadius;

        /// <summary>Cached covering ellipsoid radius on X (presentation space).</summary>
        public float AppliedCoveringExtentX;

        /// <summary>Cached covering ellipsoid radius on Y (presentation space).</summary>
        public float AppliedCoveringExtentY;

        /// <summary>Cached covering ellipsoid radius on Z (presentation space).</summary>
        public float AppliedCoveringExtentZ;

        /// <summary>Cached covering ellipsoid center X. Presentation space.</summary>
        public float AppliedCoveringCenterX;

        /// <summary>Cached covering ellipsoid center Y. Presentation space.</summary>
        public float AppliedCoveringCenterY;

        /// <summary>Cached covering ellipsoid center Z. Presentation space.</summary>
        public float AppliedCoveringCenterZ;

        /// <summary>
        /// 1 after the covering box XZ center was baked to the entity origin.
        /// 0 on hulls that still rotate around an off-mesh prefab pivot.
        /// </summary>
        public byte PivotRecentered;

        /// <summary>
        /// Presentation-space XZ offset that was removed from the covering box
        /// (and from weapon / wing locals) so yaw spins around the hull center.
        /// The hybrid mesh applies the same shift on the bank prefab container.
        /// </summary>
        public float AppliedPivotShiftX;

        /// <summary>Presentation-space Z partner of <see cref="AppliedPivotShiftX"/>.</summary>
        public float AppliedPivotShiftZ;
    }

    /// <summary>
    /// Tracks a runtime-built hull collider blob on this ship so we never dispose baked SubScene
    /// colliders when chassis upgrades replace <see cref="PhysicsCollider"/>.
    /// </summary>
    public struct ShipRuntimeHullColliderBlob : ICleanupComponentData
    {
        public BlobAssetReference<PhysicsColliderBlob> Value;
    }

    /// <summary>
    /// Single Unity Physics covering box per ship (X/Y/Z independent, max bevel so it reads as
    /// a stretched / flattened circle) that fits every chassis collider after attribute grow.
    /// Measurements are cached per prefab + attributes so choosing ships does not Instantiate
    /// again. Rebuilt only when chassis or upgrades change. World size then grows with
    /// <c>LocalTransform.Scale</c> (tier / MEGA catalog scale).
    /// </summary>
    public static class ShipHullColliderLogic
    {
        static readonly Material HullMaterial = CreateHullMaterial();

        /// <summary>
        /// Bump when hull material or covering-sphere bake changes so live ships rebuild once.
        /// </summary>
        public const int HullMaterialRevision = 10;

        /// <summary>
        /// Fraction of the shortest covering half-extent used as <see cref="BoxGeometry.BevelRadius"/>.
        /// 0.9 rounds a long hull into the oval the physics box actually collides with.
        /// Gem auto-collect uses the same fraction so the scoop matches that collider.
        /// </summary>
        public const float CoveringBoxBevelFraction = 0.9f;

        struct CoveringBakeKey : System.IEquatable<CoveringBakeKey>
        {
            public int PrefabId;
            public int AttrHash;
            public int EquipmentHash;
            public int BankIndex;
            public byte Mega;

            public bool Equals(CoveringBakeKey other) =>
                PrefabId == other.PrefabId
                && AttrHash == other.AttrHash
                && EquipmentHash == other.EquipmentHash
                && BankIndex == other.BankIndex
                && Mega == other.Mega;

            public override bool Equals(object obj) => obj is CoveringBakeKey other && Equals(other);

            public override int GetHashCode() =>
                PrefabId * 397 ^ AttrHash * 17 ^ EquipmentHash * 13 ^ BankIndex * 7 ^ Mega;
        }

        struct CoveringBakeValue
        {
            public float3 Center;
            public float3 Extents;
        }

        /// <summary>
        /// Measurement cache — same chassis + attributes is never Instantiated again this session.
        /// Browsing ship types used to clone MEGA hulls repeatedly and hitch worse each pick.
        /// </summary>
        static readonly Dictionary<CoveringBakeKey, CoveringBakeValue> CoveringBakeCache =
            new Dictionary<CoveringBakeKey, CoveringBakeValue>(32);

        /// <summary>
        /// Replaces the ship's physics collider with a compound built from the chassis prefab.
        /// Falls back to the existing collider when the prefab has no usable collider sources.
        /// <para>
        /// [TITAN-ORBIT] Bake uses <see cref="BodyCollisionMath.ShipPresentationScale"/> only for the
        /// whole-hull presentation shrink. A Titan's catalog size lives on <c>LocalTransform.Scale</c>;
        /// regular ships keep that at 1.
        /// Ship-level, bottom-bar and purchased-GEAR grow are applied to the
        /// temporary prefab hierarchy first
        /// (<see cref="ShipComponentAttributeScaleLogic.ApplyToHierarchy"/>) so child collider
        /// sizes/poses match the grown proxy meshes on server and client.
        /// </para>
        /// </summary>
        /// <param name="em">World EntityManager (server or client).</param>
        /// <param name="shipEntity">Ship ghost that owns PhysicsCollider.</param>
        /// <param name="chassisPrefab">Upgrade-tree hull prefab for this chassis id.</param>
        /// <param name="motorMass">Ship motor mass for PhysicsMass rebuild after collider swap.</param>
        /// <param name="attrs">
        /// Bottom-bar upgrade levels. Default (all zeros) = authored prefab size only.
        /// </param>
        /// <param name="familyPrefix">
        /// USC family token for part classification (e.g. AstroEagle). Empty → parsed from prefab name.
        /// </param>
        /// <summary>Overload without attribute grow — authored prefab size only.</summary>
        public static bool TryApplyChassisCollider(
            EntityManager em,
            Entity shipEntity,
            GameObject chassisPrefab,
            float motorMass)
        {
            var zeroAttrs = default(ShipAttributeUpgradeState);
            return TryApplyChassisCollider(
                em, shipEntity, chassisPrefab, motorMass, zeroAttrs, familyPrefix: null);
        }

        /// <summary>
        /// Rebuilds the hull collider with bottom-bar attribute part grow applied to the bake hierarchy.
        /// </summary>
        public static bool TryApplyChassisCollider(
            EntityManager em,
            Entity shipEntity,
            GameObject chassisPrefab,
            float motorMass,
            in ShipAttributeUpgradeState attrs,
            string familyPrefix)
        {
            return TryApplyCoveringHull(
                em, shipEntity, chassisPrefab, motorMass, attrs, familyPrefix,
                megaParts: false, cachedExtents: new float3(-1f), cachedCenter: float3.zero,
                out _, out _, out _, default);
        }

        /// <summary>
        /// Fallback uniform covering sphere (level-1 hull radius). Prefer
        /// <see cref="EnsureCoveringCollider"/> when extents are known.
        /// </summary>
        public static bool EnsureSingleSphereCollider(
            EntityManager em,
            Entity shipEntity,
            float motorMass)
        {
            float radius = BodyCollisionMath.GetShipHullRadiusWorld(1f);
            return EnsureCoveringCollider(
                em, shipEntity, motorMass, new float3(radius), float3.zero);
        }

        /// <summary>
        /// Writes the covering box (X/Y/Z independent, rounded). Extents and center
        /// are presentation-space. Titan catalog size stays on <c>LocalTransform.Scale</c>.
        /// </summary>
        public static bool EnsureCoveringCollider(
            EntityManager em,
            Entity shipEntity,
            float motorMass,
            float3 localExtents,
            float3 localCenter)
        {
            if (!em.Exists(shipEntity))
                return false;

            localExtents = math.max(localExtents, new float3(0.02f));
            var team = TeamId.None;
            if (em.HasComponent<ShipState>(shipEntity))
                team = em.GetComponentData<ShipState>(shipEntity).Team;
            var wantFilter = TitanOrbitPhysicsLayers.ShipForTeam(team);

            if (em.HasComponent<PhysicsCollider>(shipEntity))
            {
                var existing = em.GetComponentData<PhysicsCollider>(shipEntity);
                if (existing.Value.IsCreated
                    && CoveringMatches(existing, localCenter, localExtents)
                    && TitanOrbitPhysicsLayers.FiltersEqual(
                        existing.Value.Value.GetCollisionFilter(), wantFilter))
                    return true;

                // Team or geometry change: replace the blob. In-place SetCollisionFilter
                // plus SynchronizeCollisionWorld = 0 left a stale solver pair that still
                // depen'd friendlies out of the concentric moon-shield sphere.
            }

            float mass = motorMass;
            if (mass <= 0f && em.HasComponent<ShipMotorConfig>(shipEntity))
                mass = em.GetComponentData<ShipMotorConfig>(shipEntity).Mass;

            var blob = CreateCoveringBox(localCenter, localExtents, wantFilter);
            if (!blob.IsCreated)
                return false;

            ReplacePhysicsCollider(em, shipEntity, blob, mass);
            return true;
        }

        /// <summary>
        /// Measures chassis part colliders after attribute and purchased-GEAR grow, caches a
        /// covering ellipsoid, and applies it. Uses <paramref name="cachedExtents"/>
        /// when the prefab walk fails so a prior bake is not lost.
        /// </summary>
        /// <param name="storeFactors">
        /// Growth from purchased GEAR (<see cref="ShipComponentStoreVisualScaleLogic.ComputeForShip"/>).
        /// </param>
        public static bool TryApplyCoveringHull(
            EntityManager em,
            Entity shipEntity,
            GameObject chassisPrefab,
            float motorMass,
            in ShipAttributeUpgradeState attrs,
            string familyPrefix,
            bool megaParts,
            float3 cachedExtents,
            float3 cachedCenter,
            out float3 usedCenter,
            out float3 usedExtents,
            out float3 pivotShift,
            ShipComponentStoreVisualScaleLogic.StoreVisualScaleFactors storeFactors = default)
        {
            usedCenter = cachedCenter;
            usedExtents = cachedExtents;
            bool remeasured = false;

            if (chassisPrefab != null
                && TryComputeCoveringHull(
                    chassisPrefab, attrs, familyPrefix, megaParts, storeFactors,
                    em, shipEntity,
                    out float3 measuredCenter, out float3 measuredExtents)
                && math.cmax(measuredExtents) > 0.01f)
            {
                usedCenter = measuredCenter;
                usedExtents = measuredExtents;
                remeasured = true;
            }
            else if (math.cmax(cachedExtents) <= 0.01f)
            {
                usedCenter = float3.zero;
                float fallback = BodyCollisionMath.GetShipHullRadiusWorld(1f);
                usedExtents = new float3(fallback);
            }

            // Prefab bounds are often not on the authoring origin. The covering box
            // XZ center is baked to 0 and the same shift is removed from barrels and
            // the hybrid mesh, so yaw spins around the hull center. LocalTransform
            // stays put — a one-shot origin slide fights prediction and display smoothing.
            // Y stays on the box so the flight-plane expand still reaches y = 0.

            float3 storedShift = float3.zero;
            byte recentered = 0;
            if (shipEntity != Entity.Null && em.Exists(shipEntity)
                && em.HasComponent<ShipHullColliderState>(shipEntity))
            {
                var prev = em.GetComponentData<ShipHullColliderState>(shipEntity);
                storedShift = new float3(prev.AppliedPivotShiftX, 0f, prev.AppliedPivotShiftZ);
                recentered = prev.PivotRecentered;
            }

            pivotShift = remeasured
                ? new float3(usedCenter.x, 0f, usedCenter.z)
                : (recentered != 0
                    ? storedShift
                    : new float3(usedCenter.x, 0f, usedCenter.z));

            usedCenter = new float3(0f, usedCenter.y, 0f);
            return EnsureCoveringCollider(em, shipEntity, motorMass, usedExtents, usedCenter);
        }

        static readonly List<float3> GrownPositionScratch = new List<float3>(8);

        /// <summary>
        /// Puts weapon and tractor beam locals on the grown parts, relative to the centered pivot,
        /// so the server fires and pulls from what the player sees. Call after every hull bake.
        /// Titans, and hulls whose buffers do not match the prefab, only follow the pivot.
        /// </summary>
        /// <param name="chassisPrefab">Null when the hull was not re-measured (parts did not change).</param>
        /// <param name="attrs">Growth steps from <see cref="ShipComponentAttributeScaleLogic.ReadGrowthSteps"/>.</param>
        /// <param name="bufferShift">Pivot shift already in the buffers. Zero right after a prefab bake.</param>
        /// <param name="pivotShift">Pivot shift of the current hull bake.</param>
        public static void PlaceAttachments(
            EntityManager em,
            Entity ship,
            GameObject chassisPrefab,
            string familyPrefix,
            in ShipAttributeUpgradeState attrs,
            ShipComponentStoreVisualScaleLogic.StoreVisualScaleFactors storeFactors,
            bool isMega,
            float3 bufferShift,
            float3 pivotShift,
            bool weapons = true,
            bool wings = true)
        {
            if (!em.Exists(ship))
                return;

            if (chassisPrefab != null && !isMega)
            {
                string prefix = ResolveFamilyPrefix(chassisPrefab, familyPrefix);
                float3 pivot = new float3(pivotShift.x, 0f, pivotShift.z)
                    / math.max(1e-4f, BodyCollisionMath.ShipPresentationScale);

                if (weapons && em.HasBuffer<ShipWeaponMountElement>(ship)
                    && ShipChassisPrefabBakeUtility.TryGetGrownWeaponPositions(
                        chassisPrefab, prefix, attrs, storeFactors, GrownPositionScratch))
                {
                    var mounts = em.GetBuffer<ShipWeaponMountElement>(ship);
                    if (mounts.Length == GrownPositionScratch.Count)
                    {
                        for (int i = 0; i < mounts.Length; i++)
                        {
                            var mount = mounts[i];
                            mount.LocalPosition = GrownPositionScratch[i] - pivot;
                            mounts[i] = mount;
                        }

                        weapons = false;
                    }
                }

                if (wings && em.HasBuffer<ShipWingTractorBeamElement>(ship)
                    && ShipChassisPrefabBakeUtility.TryGetGrownWingPositions(
                        chassisPrefab, prefix, attrs, storeFactors, GrownPositionScratch))
                {
                    var wingBuffer = em.GetBuffer<ShipWingTractorBeamElement>(ship);
                    if (wingBuffer.Length == GrownPositionScratch.Count)
                    {
                        for (int i = 0; i < wingBuffer.Length; i++)
                        {
                            var wing = wingBuffer[i];
                            wing.LocalPosition = GrownPositionScratch[i] - pivot;
                            wingBuffer[i] = wing;
                        }

                        wings = false;
                    }
                }
            }

            OffsetAttachmentPlanar(em, ship, bufferShift - pivotShift, weapons, wings);
        }

        /// <summary>
        /// Adds a presentation-space planar delta to weapon and wing locals.
        /// Pass the full new shift (negated) after a fresh prefab bake, or the
        /// change in shift when the buffers were already centered.
        /// </summary>
        static void OffsetAttachmentPlanar(
            EntityManager em,
            Entity ship,
            float3 deltaPresentation,
            bool weapons,
            bool wings)
        {
            if (!em.Exists(ship) || math.lengthsq(deltaPresentation) < 1e-10f)
                return;

            float inv = 1f / math.max(1e-4f, BodyCollisionMath.ShipPresentationScale);
            float3 delta = deltaPresentation * inv;
            delta.y = 0f;
            if (math.lengthsq(delta) < 1e-10f)
                return;

            if (weapons && em.HasBuffer<ShipWeaponMountElement>(ship))
            {
                var mounts = em.GetBuffer<ShipWeaponMountElement>(ship);
                for (int i = 0; i < mounts.Length; i++)
                {
                    var mount = mounts[i];
                    mount.LocalPosition += delta;
                    mounts[i] = mount;
                }
            }

            if (wings && em.HasBuffer<ShipWingTractorBeamElement>(ship))
            {
                var wingBuffer = em.GetBuffer<ShipWingTractorBeamElement>(ship);
                for (int i = 0; i < wingBuffer.Length; i++)
                {
                    var wing = wingBuffer[i];
                    wing.LocalPosition += delta;
                    wingBuffer[i] = wing;
                }
            }
        }

        /// <summary>
        /// Presentation-space ellipsoid that fits every enabled non-trigger collider on the
        /// chassis after <see cref="ShipComponentAttributeScaleLogic.ApplyToHierarchy"/>.
        /// Instantiates once (nested MEGA modules + attribute grow). Call only when
        /// <see cref="NeedsCoveringRecompute"/> is true.
        /// </summary>
        public static bool TryComputeCoveringHull(
            GameObject chassisPrefab,
            in ShipAttributeUpgradeState attrs,
            string familyPrefix,
            bool megaParts,
            out float3 localCenter,
            out float3 localExtents)
        {
            return TryComputeCoveringHull(
                chassisPrefab, attrs, familyPrefix, megaParts, default,
                default, Entity.Null,
                out localCenter, out localExtents);
        }

        /// <summary>
        /// Same as <see cref="TryComputeCoveringHull(GameObject, in ShipAttributeUpgradeState, string, bool, out float3, out float3)"/>
        /// plus cross-family part remaps so covering colliders match
        /// the hybrid proxy silhouette.
        /// </summary>
        public static bool TryComputeCoveringHull(
            GameObject chassisPrefab,
            in ShipAttributeUpgradeState attrs,
            string familyPrefix,
            bool megaParts,
            ShipComponentStoreVisualScaleLogic.StoreVisualScaleFactors storeFactors,
            EntityManager em,
            Entity shipEntity,
            out float3 localCenter,
            out float3 localExtents)
        {
            localCenter = float3.zero;
            localExtents = float3.zero;
            if (chassisPrefab == null)
                return false;

            var store = ShipComponentStoreVisualScaleLogic.Resolve(storeFactors);
            int bankIndex = 0;
            bool healing = false;
            bool canRemap = !megaParts && shipEntity != Entity.Null && em != default && em.Exists(shipEntity);
            if (canRemap && em.HasComponent<ShipLoadoutState>(shipEntity))
            {
                var loadout = em.GetComponentData<ShipLoadoutState>(shipEntity);
                bankIndex = loadout.RuntimeBulletIndex;
                healing = loadout.HealingBulletsActive;
            }

            ShipFamilyDefinition hostFamily = null;
            string prefix = ResolveFamilyPrefix(chassisPrefab, familyPrefix);
            if (canRemap
                && em.HasComponent<ShipState>(shipEntity)
                && ShipStatApplyLogic.TryResolveChassisId(
                    em, shipEntity,
                    em.GetComponentData<ShipState>(shipEntity).Team,
                    em.GetComponentData<ShipState>(shipEntity).ShipLevel,
                    em.GetComponentData<ShipState>(shipEntity).BranchIndex,
                    out string chassisId,
                    allowFallback: true)
                && !string.IsNullOrEmpty(chassisId))
            {
                ShipStatApplyLogic.TryResolveFamilyForChassisId(chassisId, out hostFamily);
            }

            bool remap = false;
            if (canRemap)
            {
                ShipComponentStoreVisualScaleLogic.CollectExtraComponents(
                    em, shipEntity, out var extras, out var extraFamilies, out _);
                remap = ShipComponentVisualSwapLogic.WouldRemap(
                    hostFamily, extras, bankIndex, healing, em, shipEntity, extraFamilies);
            }

            var key = new CoveringBakeKey
            {
                PrefabId = chassisPrefab.GetInstanceID(),
                AttrHash = megaParts ? 0 : HashAttributes(attrs),
                EquipmentHash = megaParts ? 0 : HashStoreFactors(store),
                BankIndex = megaParts ? 0 : bankIndex,
                Mega = megaParts ? (byte)1 : (byte)0,
            };
            if (CoveringBakeCache.TryGetValue(key, out var cached))
            {
                localCenter = cached.Center;
                localExtents = cached.Extents;
                return math.cmax(localExtents) > 0.01f;
            }

            float presentationScale = BodyCollisionMath.ShipPresentationScale;
            GameObject instance = null;
            try
            {
                // Walk the prefab asset unless we must mutate it (attribute / store grow)
                // or MEGA nested module colliders are stripped until Instantiate.
                bool needClone = megaParts
                    || ShipStatApplyLogic.SumAttributeLevels(attrs) > 0
                    || store.HasAnyGrow
                    || remap;
                Transform root;
                if (needClone)
                {
                    instance = Object.Instantiate(chassisPrefab);
                    instance.SetActive(false);
                    instance.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                    instance.transform.localScale = Vector3.one;
                    root = instance.transform;
                    if (!megaParts)
                    {
                        if (canRemap)
                        {
                            ShipComponentVisualSwapLogic.ApplyFromShip(
                                root, em, shipEntity, prefix, hostFamily, TeamId.None,
                                originalStash: null, stripColliders: false);
                        }

                        ShipComponentAttributeScaleLogic.ApplyToHierarchy(
                            root, prefix, attrs, territoryMovementMult: 1f, store);
                    }
                }
                else
                {
                    root = chassisPrefab.transform;
                }

                var hull = Aabb.Empty;
                bool any = false;
                var colliders = root.GetComponentsInChildren<UnityEngine.Collider>(true);
                for (int i = 0; i < colliders.Length; i++)
                {
                    var collider = colliders[i];
                    if (collider == null || !collider.enabled || collider.isTrigger)
                        continue;
                    if (!TryIncludeColliderAabb(
                            collider, root, presentationScale, scaleSizeByPresentation: false, ref hull))
                        continue;
                    any = true;
                }

                // MEGA nested modules can lose Colliders after Dedicated Server Optimizations.
                // Renderer bounds still give a fitted covering box (same as regular ships).
                if (!any || !hull.IsValid)
                    any = TryIncludeRendererAabb(root, presentationScale, ref hull);

                if (!any || !hull.IsValid)
                    return false;

                localCenter = hull.Center;
                localExtents = hull.Extents * 0.5f + 0.04f;
                // Planet / moon / asteroid spheres sit on y=0. A tall Titan AABB that
                // lives entirely above the deck misses those worlds and tunnels.
                IncludeFlightPlane(ref localCenter, ref localExtents);
                if (math.cmax(localExtents) <= 0.01f)
                    return false;

                CoveringBakeCache[key] = new CoveringBakeValue
                {
                    Center = localCenter,
                    Extents = localExtents,
                };
                return true;
            }
            finally
            {
                DestroyCoveringInstance(instance);
            }
        }

        static int HashAttributes(in ShipAttributeUpgradeState attrs)
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + attrs.FirePower;
                hash = hash * 31 + attrs.BulletSpeed;
                hash = hash * 31 + attrs.MaxHealth;
                hash = hash * 31 + attrs.HealthRegen;
                hash = hash * 31 + attrs.EnergyCapacity;
                hash = hash * 31 + attrs.EnergyRegen;
                hash = hash * 31 + attrs.MovementSpeed;
                hash = hash * 31 + attrs.RotationSpeed;
                hash = hash * 31 + attrs.GemCapacity;
                hash = hash * 31 + attrs.PeopleCapacity;
                return hash;
            }
        }

        /// <summary>
        /// Quantizes store factors so the covering-bake cache keys match across tiny float noise.
        /// </summary>
        static int HashStoreFactors(in ShipComponentStoreVisualScaleLogic.StoreVisualScaleFactors store)
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + QuantizeScale(store.Cockpit);
                hash = hash * 31 + QuantizeScale(store.Wing);
                hash = hash * 31 + QuantizeScale(store.Weapon);
                hash = hash * 31 + QuantizeScale(store.Engine);
                hash = hash * 31 + QuantizeScale(store.Thruster);
                hash = hash * 31 + QuantizeScale(store.Tail);
                hash = hash * 31 + QuantizeScale(store.Part);
                return hash;
            }
        }

        static int QuantizeScale(float value) =>
            (int)math.round(math.max(1f, value) * 1000f);

        static void DestroyCoveringInstance(GameObject instance)
        {
            if (instance == null)
                return;
#if UNITY_EDITOR
            if (!Application.isPlaying)
            {
                Object.DestroyImmediate(instance);
                return;
            }
#endif
            // Play Mode: destroy now so browsing ships cannot pile deferred clones.
            Object.DestroyImmediate(instance);
        }

        /// <summary>
        /// Expands the covering box on Y so it always intersects the flight plane.
        /// World spheres (planet, moon, asteroid) are centered at y=0; a Titan whose
        /// measured AABB sits entirely above the deck would miss them and tunnel.
        /// </summary>
        static void IncludeFlightPlane(ref float3 center, ref float3 extents)
        {
            float top = center.y + extents.y;
            float bottom = center.y - extents.y;
            bottom = math.min(bottom, 0f);
            top = math.max(top, 0f);
            center.y = (top + bottom) * 0.5f;
            extents.y = math.max(0.04f, (top - bottom) * 0.5f);
        }

        /// <summary>
        /// When prefab Colliders are stripped, approximate the covering AABB from renderers
        /// (same fallback regular ships used on the old compound bake).
        /// </summary>
        static bool TryIncludeRendererAabb(Transform root, float presentationScale, ref Aabb hull)
        {
            bool any = false;
            var renderers = root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                var renderer = renderers[i];
                if (renderer == null || renderer is ParticleSystemRenderer)
                    continue;

                Bounds bounds = renderer.bounds;
                if (bounds.size.sqrMagnitude < 1e-6f)
                    continue;

                float3 center = (float3)root.InverseTransformPoint(bounds.center) * presentationScale;
                float3 half = math.abs((float3)bounds.extents) * presentationScale;
                if (math.cmax(half) < 0.005f)
                    continue;

                hull.Include(center - half);
                hull.Include(center + half);
                any = true;
            }

            return any && hull.IsValid;
        }

        static bool CoveringMatches(in PhysicsCollider existing, float3 center, float3 extents)
        {
            if (!existing.Value.IsCreated)
                return false;

            if (existing.Value.Value.Type == ColliderType.Box)
            {
                unsafe
                {
                    var box = (Unity.Physics.BoxCollider*)existing.Value.GetUnsafePtr();
                    BoxGeometry g = box->Geometry;
                    float3 size = extents * 2f;
                    return math.lengthsq(g.Center - center) < 1e-6f
                        && math.lengthsq(g.Size - size) < 1e-6f;
                }
            }

            Aabb aabb = existing.Value.Value.CalculateAabb();
            float3 half = aabb.Extents * 0.5f;
            return math.lengthsq(aabb.Center - center) < 1e-5f
                && math.lengthsq(half - extents) < 1e-5f;
        }

        /// <summary>
        /// Native box scaled independently on X/Y/Z (flat disk / long oval). Max bevel rounds
        /// it toward a stretched circle without ConvexCollider.Create.
        /// </summary>
        static BlobAssetReference<PhysicsColliderBlob> CreateCoveringBox(
            float3 center,
            float3 extents,
            CollisionFilter filter)
        {
            float3 size = extents * 2f;
            float bevel = math.max(0f, math.cmin(extents) * CoveringBoxBevelFraction);
            return Unity.Physics.BoxCollider.Create(
                new BoxGeometry
                {
                    Center = center,
                    Size = size,
                    Orientation = quaternion.identity,
                    BevelRadius = bevel,
                },
                filter,
                HullMaterial);
        }

        static bool TryIncludeColliderAabb(
            UnityEngine.Collider unityCollider,
            Transform root,
            float presentationScale,
            bool scaleSizeByPresentation,
            ref Aabb hull)
        {
            Matrix4x4 relative = root.worldToLocalMatrix * unityCollider.transform.localToWorldMatrix;
            DecomposeMatrix(relative, presentationScale, out float3 position, out quaternion orientation, out float3 lossyScale);
            float sizeScale = scaleSizeByPresentation ? presentationScale : 1f;

            switch (unityCollider)
            {
                case UnityEngine.BoxCollider box:
                {
                    float3 size = math.abs((float3)box.size * lossyScale) * sizeScale;
                    if (math.any(size < 0.001f))
                        return false;
                    float3 center = position + math.mul(orientation, (float3)box.center * lossyScale * sizeScale);
                    IncludeOrientedBox(ref hull, center, size * 0.5f, orientation);
                    return true;
                }
                case UnityEngine.SphereCollider sphere:
                {
                    float radius = math.max(0.001f, sphere.radius * math.cmax(lossyScale) * sizeScale);
                    float3 center = position + math.mul(orientation, (float3)sphere.center * lossyScale * sizeScale);
                    float3 e = new float3(radius, radius, radius);
                    hull.Include(center - e);
                    hull.Include(center + e);
                    return true;
                }
                case UnityEngine.CapsuleCollider capsule:
                {
                    float radius = math.max(0.001f, capsule.radius * math.max(lossyScale.x, lossyScale.z) * sizeScale);
                    float height = math.max(radius * 2f, capsule.height * lossyScale.y * sizeScale);
                    float3 center = position + math.mul(orientation, (float3)capsule.center * lossyScale * sizeScale);
                    float3 half = new float3(radius, height * 0.5f, radius);
                    quaternion capRot = capsule.direction switch
                    {
                        0 => math.mul(orientation, quaternion.Euler(0f, 0f, math.radians(90f))),
                        2 => math.mul(orientation, quaternion.Euler(math.radians(90f), 0f, 0f)),
                        _ => orientation,
                    };
                    IncludeOrientedBox(ref hull, center, half, capRot);
                    return true;
                }
                case UnityEngine.MeshCollider meshCollider:
                {
                    if (meshCollider.sharedMesh == null)
                        return false;
                    Bounds b = meshCollider.sharedMesh.bounds;
                    float3 center = position + math.mul(orientation, (float3)b.center * lossyScale * sizeScale);
                    float3 half = math.abs((float3)b.extents * lossyScale) * sizeScale;
                    IncludeOrientedBox(ref hull, center, half, orientation);
                    return true;
                }
                default:
                    return false;
            }
        }

        static void IncludeOrientedBox(ref Aabb hull, float3 center, float3 halfExtents, quaternion rotation)
        {
            for (int i = 0; i < 8; i++)
            {
                float3 local = new float3(
                    (i & 1) == 0 ? -halfExtents.x : halfExtents.x,
                    (i & 2) == 0 ? -halfExtents.y : halfExtents.y,
                    (i & 4) == 0 ? -halfExtents.z : halfExtents.z);
                hull.Include(center + math.mul(rotation, local));
            }
        }

        /// <summary>
        /// MEGA hulls are nested StarSparrow module prefabs. Instantiate once so nested
        /// colliders (or renderer bounds) are visible, then bake one covering box — the
        /// same path as regular ships. Do not keep a multi-part compound.
        /// </summary>
        public static bool TryApplyMegaPartColliders(
            EntityManager em,
            Entity shipEntity,
            GameObject chassisPrefab,
            float motorMass)
        {
            var zeroAttrs = default(ShipAttributeUpgradeState);
            return TryApplyCoveringHull(
                em, shipEntity, chassisPrefab, motorMass, zeroAttrs, familyPrefix: null,
                megaParts: true, cachedExtents: new float3(-1f), cachedCenter: float3.zero,
                out _, out _, out _, default);
        }

        /// <summary>
        /// True when chassis, ship level, branch, attribute grow, store extras, or bake revision
        /// changed — walk the prefab again. Team-only filter updates reuse the cache.
        /// </summary>
        /// <param name="shipLevel">
        /// Checked on its own as well: a new hull can add levels and drop the same number of
        /// upgrades, which leaves <paramref name="attributeSum"/> unchanged.
        /// </param>
        /// <param name="equipmentScaleKey">
        /// Current <see cref="ShipComponentStoreVisualScaleLogic.ComputeEquipmentScaleKey"/> (0 = none).
        /// </param>
        public static bool NeedsCoveringRecompute(
            in ShipHullColliderState applied,
            in FixedString64Bytes chassisKey,
            int shipLevel,
            int branchIndex,
            int attributeSum,
            bool isMega,
            int equipmentScaleKey = 0,
            int runtimeBulletIndex = 0)
        {
            // Off-center prefab pivots yaw the mesh around a corner. One rebuild
            // bakes that XZ center onto the entity origin.
            if (applied.PivotRecentered == 0)
                return true;
            if (math.cmax(GetCachedCoveringExtents(applied)) <= 0.01f)
                return true;
            if (!applied.ChassisId.Equals(chassisKey))
                return true;
            if (applied.AppliedShipLevel != shipLevel || applied.AppliedBranchIndex != branchIndex)
                return true;
            if (applied.AppliedAttributeSum != attributeSum)
                return true;
            if (applied.AppliedEquipmentScaleKey != equipmentScaleKey)
                return true;
            // B-key bank is presentation (weapon mesh). Rebuilding the covering
            // collider every cycle physics-ejected ships into planet orbit rings
            // and locked every gun (InOrbitRing). Collision stays host + store extras.
            _ = runtimeBulletIndex;
            if (applied.AppliedHullMaterialRevision != HullMaterialRevision)
                return true;
            if (isMega && applied.AppliedMegaColliderRevision != MegaShipCatalog.HullColliderRevision)
                return true;
            return false;
        }

        /// <summary>Cached covering ellipsoid center from the last bake.</summary>
        public static float3 GetCachedCoveringCenter(in ShipHullColliderState applied) =>
            new float3(applied.AppliedCoveringCenterX, applied.AppliedCoveringCenterY, applied.AppliedCoveringCenterZ);

        /// <summary>
        /// World XZ scoop matching the covering collider (presentation extents ×
        /// <c>LocalTransform.Scale</c>, same bevel as <see cref="CreateCoveringBox"/>).
        /// Until extents are baked, falls back to the uniform hull sphere.
        /// Callers pass map width/height from <c>MapStateSingleton</c> into
        /// <see cref="GemCollectMath.HullReachesGem"/>.
        /// </summary>
        public static GemCollectMath.HullCollectFootprint ResolveCollectFootprint(
            EntityManager em,
            Entity ship,
            float transformScale)
        {
            if (em.Exists(ship) && em.HasComponent<ShipHullColliderState>(ship))
            {
                var hull = em.GetComponentData<ShipHullColliderState>(ship);
                if (GemCollectMath.TryMakeHullFootprint(
                        hull.AppliedCoveringExtentX,
                        hull.AppliedCoveringExtentY,
                        hull.AppliedCoveringExtentZ,
                        hull.AppliedCoveringCenterX,
                        hull.AppliedCoveringCenterZ,
                        transformScale,
                        CoveringBoxBevelFraction,
                        out var footprint))
                    return footprint;
            }

            return GemCollectMath.CircleHullFootprint(transformScale);
        }

        /// <summary>Cached covering ellipsoid radii (X/Y/Z). Falls back to uniform radius.</summary>
        public static float3 GetCachedCoveringExtents(in ShipHullColliderState applied)
        {
            var extents = new float3(
                applied.AppliedCoveringExtentX,
                applied.AppliedCoveringExtentY,
                applied.AppliedCoveringExtentZ);
            if (math.cmax(extents) > 0.01f)
                return extents;
            return new float3(applied.AppliedCoveringRadius);
        }

        /// <summary>
        /// Instantiates the MEGA chassis so nested PrefabInstance colliders exist, then
        /// converts each enabled non-trigger UnityEngine collider. Presentation scale is
        /// applied once (DecomposeMatrix) so part boxes match the drawn hull.
        /// </summary>
        static bool TryBuildMegaPartCompound(
            GameObject chassisPrefab,
            float presentationScale,
            out BlobAssetReference<PhysicsColliderBlob> compound)
        {
            compound = default;
            var instances = new List<CompoundCollider.ColliderBlobInstance>(64);
            GameObject instance = null;

            try
            {
                // Nested module colliders are stripped on the prefab asset until Instantiate.
                instance = Object.Instantiate(chassisPrefab);
                instance.SetActive(false);
                instance.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                instance.transform.localScale = Vector3.one;
                Transform root = instance.transform;

                var colliders = root.GetComponentsInChildren<UnityEngine.Collider>(true);
                for (int i = 0; i < colliders.Length; i++)
                {
                    var collider = colliders[i];
                    if (collider == null || !collider.enabled || collider.isTrigger)
                        continue;

                    if (!TryCreateChildCollider(
                            collider, root, presentationScale,
                            out var childBlob, out var childPose,
                            scaleSizeByPresentation: false))
                        continue;

                    instances.Add(new CompoundCollider.ColliderBlobInstance
                    {
                        Collider = childBlob,
                        CompoundFromChild = childPose,
                    });
                }

                if (instances.Count == 0)
                    return false;

                AppendSolidHullEnvelope(instances);

                if (instances.Count == 1)
                {
                    compound = instances[0].Collider;
                    return compound.IsCreated;
                }

                var native = new NativeArray<CompoundCollider.ColliderBlobInstance>(instances.Count, Allocator.Temp);
                for (int i = 0; i < instances.Count; i++)
                    native[i] = instances[i];

                compound = CompoundCollider.Create(native);
                native.Dispose();
                return compound.IsCreated;
            }
            finally
            {
                if (instance != null)
                    Object.Destroy(instance);
            }
        }

        /// <summary>
        /// Unity Physics hull material. Collision events still fire for ramming damage.
        /// Restitution is 0. Ship-vs-ship bounce is the shared tick. Rocks, planets,
        /// moons, and shields rebound in <c>ShipCollisionBounceSystem</c>.
        /// </summary>
        public static Material CreateHullMaterial()
        {
            var material = Material.Default;
            material.CollisionResponse = CollisionResponsePolicy.CollideRaiseCollisionEvents;
            material.Restitution = 0f;
            material.Friction = 0.45f;
            material.RestitutionCombinePolicy = Material.CombinePolicy.GeometricMean;
            material.FrictionCombinePolicy = Material.CombinePolicy.Maximum;
            return material;
        }

        /// <summary>
        /// Instantiates the chassis, grows attribute-scale parts, then converts UnityEngine colliders
        /// into a Unity Physics compound blob at presentation scale.
        /// </summary>
        static bool TryBuildCompoundCollider(
            GameObject chassisPrefab,
            float presentationScale,
            in ShipAttributeUpgradeState attrs,
            string familyPrefix,
            out BlobAssetReference<PhysicsColliderBlob> compound)
        {
            compound = default;
            var instances = new List<CompoundCollider.ColliderBlobInstance>(16);
            GameObject instance = null;

            try
            {
#if UNITY_SERVER && !UNITY_EDITOR
                // Dedicated: walk the prefab asset only. Instantiates are 80–200ms and
                // Dedicated Server Optimizations strip the clone's meshes/colliders.
                Transform root = chassisPrefab.transform;
#else
                // Nested StarSparrow Collider / Collider2 boxes are stripped on the prefab
                // asset until Instantiate — same reason MEGA always clones. Walking the
                // asset left regular ships on the tiny ghost sphere.
                instance = Object.Instantiate(chassisPrefab);
                instance.SetActive(false);
                instance.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                instance.transform.localScale = Vector3.one;
                Transform root = instance.transform;
#endif

#if !UNITY_SERVER || UNITY_EDITOR
                if (instance != null && ShipStatApplyLogic.SumAttributeLevels(attrs) > 0)
                {
                    string prefix = ResolveFamilyPrefix(chassisPrefab, familyPrefix);
                    ShipComponentAttributeScaleLogic.ApplyToHierarchy(
                        root,
                        prefix,
                        attrs,
                        territoryMovementMult: 1f);
                }
#endif

                foreach (var collider in root.GetComponentsInChildren<UnityEngine.Collider>(true))
                {
                    if (collider == null || !collider.enabled || collider.isTrigger)
                        continue;

                    if (TryCreateChildCollider(collider, root, presentationScale, out var childBlob, out var childPose))
                    {
                        instances.Add(new CompoundCollider.ColliderBlobInstance
                        {
                            Collider = childBlob,
                            CompoundFromChild = childPose,
                        });
                    }
                }

                if (instances.Count == 0)
                    AppendRendererFallbackBoxes(root, presentationScale, instances);

                if (instances.Count == 0)
                    return false;

                AppendSolidHullEnvelope(instances);

                if (instances.Count == 1)
                {
                    compound = instances[0].Collider;
                    return compound.IsCreated;
                }

                var native = new NativeArray<CompoundCollider.ColliderBlobInstance>(instances.Count, Allocator.Temp);
                for (int i = 0; i < instances.Count; i++)
                    native[i] = instances[i];

                compound = CompoundCollider.Create(native);
                native.Dispose();
                return compound.IsCreated;
            }
            finally
            {
                if (instance != null)
                    Object.Destroy(instance);
            }
        }

        /// <summary>
        /// Heuristic component mass from BoxCollider extents after attribute mesh grow.
        /// Instantiates a temporary prefab hierarchy (destroyed before return). Falls back to 0 when
        /// the prefab has no usable boxes (caller may use legacy transform-scale mass).
        /// </summary>
        /// <param name="chassisPrefab">Upgrade-tree hull prefab.</param>
        /// <param name="attrs">Bottom-bar levels used by <see cref="ShipComponentAttributeScaleLogic"/>.</param>
        /// <param name="familyPrefix">USC family token (e.g. AstroEagle); empty → parse from prefab name.</param>
        /// <param name="applyAttributeScale">
        /// When false, skips attribute grow (level-1 / zero-ability reference mass).
        /// </param>
        public static float ComputeLiveHullComponentMass(
            GameObject chassisPrefab,
            in ShipAttributeUpgradeState attrs,
            string familyPrefix,
            bool applyAttributeScale)
        {
            if (chassisPrefab == null)
                return 0f;

            GameObject instance = null;
            try
            {
                Transform root;
#if UNITY_SERVER && !UNITY_EDITOR
                // Dedicated: authored boxes on the prefab asset — no Instantiates.
                root = chassisPrefab.transform;
                applyAttributeScale = false;
#else
                // --- Temp hierarchy (destroyed in finally) ---
                // [UNITY] Instantiate so we can mutate localScale without dirtying the asset prefab.
                instance = Object.Instantiate(chassisPrefab);
                instance.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                instance.transform.localScale = Vector3.one;
                root = instance.transform;

                // --- Bottom-bar attribute grow (same math as proxy meshes / collider bake) ---
                if (applyAttributeScale)
                {
                    string prefix = ResolveFamilyPrefix(chassisPrefab, familyPrefix);
                    ShipComponentAttributeScaleLogic.ApplyToHierarchy(
                        root,
                        prefix,
                        attrs,
                        territoryMovementMult: 1f);
                }
#endif

                // --- Sum box volumes (world extents after grow) ---
                // [UNITY] Qualify UnityEngine.BoxCollider — this file also imports Unity.Physics
                // which has its own BoxCollider type (ambiguous otherwise).
                float volumeSum = 0f;
                var boxes = root.GetComponentsInChildren<UnityEngine.BoxCollider>(true);
                for (int i = 0; i < boxes.Length; i++)
                {
                    UnityEngine.BoxCollider box = boxes[i];
                    if (box == null || !box.enabled || box.isTrigger)
                        continue;

                    // [UNITY] lossyScale folds parent scales so grown parts count correctly.
                    Vector3 lossy = box.transform.lossyScale;
                    Vector3 size = box.size;
                    float sx = Mathf.Abs(size.x * lossy.x);
                    float sy = Mathf.Abs(size.y * lossy.y);
                    float sz = Mathf.Abs(size.z * lossy.z);
                    volumeSum += sx * sy * sz;
                }

                if (volumeSum <= 0.0001f)
                    return 0f;

                return volumeSum;
            }
            finally
            {
                if (instance != null)
                    Object.Destroy(instance);
            }
        }

        /// <summary>
        /// USC family token before the first underscore (AstroEagle_Wing_2 → AstroEagle).
        /// Falls back to the prefab name, then AstroEagle.
        /// </summary>
        static string ResolveFamilyPrefix(GameObject chassisPrefab, string familyPrefix)
        {
            if (!string.IsNullOrWhiteSpace(familyPrefix))
                return familyPrefix.Trim();

            string name = chassisPrefab != null ? chassisPrefab.name : null;
            if (string.IsNullOrEmpty(name))
                return "AstroEagle";

            // [UNITY] Prefab instances may be named "Hull (Clone)" — strip the clone suffix.
            const string cloneSuffix = "(Clone)";
            if (name.EndsWith(cloneSuffix))
                name = name.Substring(0, name.Length - cloneSuffix.Length).TrimEnd();

            int underscore = name.IndexOf('_');
            if (underscore > 0)
                return name.Substring(0, underscore);
            return name;
        }

        /// <summary>
        /// When designers have not added colliders yet, approximate each renderer with a box.
        /// </summary>
        static void AppendRendererFallbackBoxes(
            Transform root,
            float presentationScale,
            List<CompoundCollider.ColliderBlobInstance> instances)
        {
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null || renderer is ParticleSystemRenderer)
                    continue;

                Bounds bounds = renderer.bounds;
                if (bounds.size.sqrMagnitude < 1e-6f)
                    continue;

                Vector3 localCenter = root.InverseTransformPoint(bounds.center) * presentationScale;
                Vector3 localSize = bounds.size * presentationScale;
                if (localSize.x < 0.01f || localSize.y < 0.01f || localSize.z < 0.01f)
                    continue;

                var geometry = new BoxGeometry
                {
                    Center = (float3)localCenter,
                    Size = (float3)localSize,
                    Orientation = quaternion.identity,
                };

                var blob = Unity.Physics.BoxCollider.Create(geometry, TitanOrbitPhysicsLayers.Ship, HullMaterial);
                if (!blob.IsCreated)
                    continue;

                instances.Add(new CompoundCollider.ColliderBlobInstance
                {
                    Collider = blob,
                    CompoundFromChild = RigidTransform.identity,
                });
            }
        }

        /// <summary>
        /// One padded AABB box covering every authored part. StarSparrow hulls are many
        /// small boxes with gaps; discrete physics tunnels through those holes. This
        /// envelope is the gameplay solid — part boxes stay for visual-fit contacts.
        /// Pad is a few centimeters so it is not a proximity field.
        /// </summary>
        static void AppendSolidHullEnvelope(List<CompoundCollider.ColliderBlobInstance> instances)
        {
            if (instances == null || instances.Count == 0)
                return;

            const float envelopePadXz = 0.04f;
            Aabb hull = Aabb.Empty;
            bool any = false;
            for (int i = 0; i < instances.Count; i++)
            {
                var inst = instances[i];
                if (!inst.Collider.IsCreated)
                    continue;

                hull.Include(inst.Collider.Value.CalculateAabb(inst.CompoundFromChild));
                any = true;
            }

            if (!any || !hull.IsValid)
                return;

            float3 size = hull.Extents;
            size.x = math.max(size.x + envelopePadXz, 0.15f);
            size.z = math.max(size.z + envelopePadXz, 0.15f);
            size.y = math.max(size.y, 0.1f);

            var blob = Unity.Physics.BoxCollider.Create(
                new BoxGeometry
                {
                    Center = hull.Center,
                    Size = size,
                    Orientation = quaternion.identity,
                },
                TitanOrbitPhysicsLayers.Ship,
                HullMaterial);
            if (!blob.IsCreated)
                return;

            instances.Add(new CompoundCollider.ColliderBlobInstance
            {
                Collider = blob,
                CompoundFromChild = RigidTransform.identity,
            });
        }

        static bool TryCreateChildCollider(
            UnityEngine.Collider unityCollider,
            Transform root,
            float presentationScale,
            out BlobAssetReference<PhysicsColliderBlob> blob,
            out RigidTransform childPose,
            bool scaleSizeByPresentation = true)
        {
            blob = default;
            childPose = RigidTransform.identity;

            Matrix4x4 relative = root.worldToLocalMatrix * unityCollider.transform.localToWorldMatrix;
            DecomposeMatrix(relative, presentationScale, out float3 position, out quaternion orientation, out float3 lossyScale);
            // DecomposeMatrix already folds presentationScale into position + lossyScale.
            // Regular ships keep a second size multiply (legacy bake). MEGA part boxes
            // skip it so the compound AABB matches the drawn hull.
            float sizeScale = scaleSizeByPresentation ? presentationScale : 1f;

            switch (unityCollider)
            {
                case UnityEngine.BoxCollider box:
                {
                    float3 size = math.abs((float3)box.size * lossyScale) * sizeScale;
                    if (math.any(size < 0.001f))
                        return false;

                    blob = Unity.Physics.BoxCollider.Create(
                        new BoxGeometry
                        {
                            Center = float3.zero,
                            Size = size,
                            Orientation = quaternion.identity,
                        },
                        TitanOrbitPhysicsLayers.Ship,
                        HullMaterial);
                    childPose = new RigidTransform(orientation, position + math.mul(orientation, (float3)box.center * lossyScale * sizeScale));
                    break;
                }
                case UnityEngine.SphereCollider sphere:
                {
                    float radius = math.max(0.001f, sphere.radius * math.cmax(lossyScale) * sizeScale);
                    blob = Unity.Physics.SphereCollider.Create(
                        new SphereGeometry { Center = float3.zero, Radius = radius },
                        TitanOrbitPhysicsLayers.Ship,
                        HullMaterial);
                    childPose = new RigidTransform(orientation, position + math.mul(orientation, (float3)sphere.center * lossyScale * sizeScale));
                    break;
                }
                case UnityEngine.CapsuleCollider capsule:
                {
                    float radius = math.max(0.001f, capsule.radius * math.max(lossyScale.x, lossyScale.z) * sizeScale);
                    float height = math.max(radius * 2f, capsule.height * lossyScale.y * sizeScale);
                    int direction = math.clamp(capsule.direction, 0, 2);
                    quaternion capsuleOrientation = direction switch
                    {
                        0 => math.mul(orientation, quaternion.Euler(math.radians(0f), 0f, math.radians(90f))),
                        2 => math.mul(orientation, quaternion.Euler(math.radians(90f), 0f, 0f)),
                        _ => orientation,
                    };
                    blob = Unity.Physics.CapsuleCollider.Create(
                        new CapsuleGeometry
                        {
                            Vertex0 = new float3(0f, height * 0.5f - radius, 0f),
                            Vertex1 = new float3(0f, -height * 0.5f + radius, 0f),
                            Radius = radius,
                        },
                        TitanOrbitPhysicsLayers.Ship,
                        HullMaterial);
                    childPose = new RigidTransform(capsuleOrientation, position + math.mul(orientation, (float3)capsule.center * lossyScale * sizeScale));
                    break;
                }
                case UnityEngine.MeshCollider meshCollider:
                {
                    // Convex only — non-convex MeshCollider cannot become a Unity Physics collider blob.
                    if (meshCollider.sharedMesh == null || !meshCollider.convex)
                        return false;

                    // --- Scale mesh verts to match grown part hierarchy ---
                    // [PHYSICS] MeshCollider.Create(Mesh) ignores Transform lossyScale. Attribute
                    // grow (and presentation bake) live in lossyScale — bake scaled verts so the
                    // hull matches Box/Sphere/Capsule paths.
                    if (!TryCreateScaledConvexMesh(
                            meshCollider.sharedMesh,
                            lossyScale * sizeScale,
                            out blob))
                        return false;

                    childPose = new RigidTransform(orientation, position);
                    break;
                }
                default:
                    return false;
            }

            return blob.IsCreated;
        }

        /// <summary>
        /// Builds a convex Unity Physics mesh collider from <paramref name="mesh"/> with
        /// per-axis <paramref name="scale"/> applied to every vertex (attribute grow + presentation).
        /// </summary>
        static bool TryCreateScaledConvexMesh(
            Mesh mesh,
            float3 scale,
            out BlobAssetReference<PhysicsColliderBlob> blob)
        {
            blob = default;
            if (mesh == null)
                return false;

            Vector3[] verts = mesh.vertices;
            int[] tris = mesh.triangles;
            if (verts == null || tris == null || verts.Length < 3 || tris.Length < 3)
                return false;

            // --- Copy + scale verts (Temp alloc — bake is infrequent: chassis / ability buy) ---
            var nativeVerts = new NativeArray<float3>(verts.Length, Allocator.Temp);
            for (int i = 0; i < verts.Length; i++)
            {
                Vector3 v = verts[i];
                nativeVerts[i] = new float3(v.x * scale.x, v.y * scale.y, v.z * scale.z);
            }

            var nativeTris = new NativeArray<int3>(tris.Length / 3, Allocator.Temp);
            for (int t = 0, i = 0; t < nativeTris.Length; t++, i += 3)
                nativeTris[t] = new int3(tris[i], tris[i + 1], tris[i + 2]);

            blob = Unity.Physics.MeshCollider.Create(
                nativeVerts,
                nativeTris,
                TitanOrbitPhysicsLayers.Ship,
                HullMaterial);

            nativeVerts.Dispose();
            nativeTris.Dispose();
            return blob.IsCreated;
        }

        static void DecomposeMatrix(
            Matrix4x4 matrix,
            float presentationScale,
            out float3 position,
            out quaternion orientation,
            out float3 lossyScale)
        {
            float3x3 rotScale = new float3x3((float4x4)matrix);
            lossyScale = new float3(
                math.length(rotScale.c0),
                math.length(rotScale.c1),
                math.length(rotScale.c2));
            lossyScale = math.max(lossyScale, new float3(1e-6f));

            rotScale.c0 /= lossyScale.x;
            rotScale.c1 /= lossyScale.y;
            rotScale.c2 /= lossyScale.z;

            orientation = new quaternion(rotScale);
            position = (float3)matrix.GetPosition() * presentationScale;
            lossyScale *= presentationScale;
        }

        static void ReplacePhysicsCollider(EntityManager em, Entity entity, BlobAssetReference<PhysicsColliderBlob> newCollider, float motorMass)
        {
            // --- Release previous runtime hull only ---
            // [UNITY PHYSICS] Baked ghost colliders are deserialized/shared — never call Dispose on them.
            if (em.HasComponent<ShipRuntimeHullColliderBlob>(entity))
            {
                var owned = em.GetComponentData<ShipRuntimeHullColliderBlob>(entity);
                if (owned.Value.IsCreated && owned.Value != newCollider)
                    owned.Value.Dispose();
            }

            if (em.HasComponent<PhysicsCollider>(entity))
                em.SetComponentData(entity, new PhysicsCollider { Value = newCollider });
            else
                em.AddComponentData(entity, new PhysicsCollider { Value = newCollider });

            var runtimeBlob = new ShipRuntimeHullColliderBlob { Value = newCollider };
            if (em.HasComponent<ShipRuntimeHullColliderBlob>(entity))
                em.SetComponentData(entity, runtimeBlob);
            else
                em.AddComponentData(entity, runtimeBlob);

            if (!em.HasComponent<PhysicsMass>(entity))
                return;

            float mass = math.max(0.5f, motorMass);
            var physicsMass = PhysicsMass.CreateDynamic(newCollider.Value.MassProperties, mass);
            em.SetComponentData(entity, physicsMass);
        }
    }

    /// <summary>
    /// Disposes runtime ship hull collider blobs when the physics collider is removed or the world shuts down.
    /// Paired with <see cref="ShipHullColliderLogic.ReplacePhysicsCollider"/>.
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation)]
    public partial struct ShipRuntimeHullColliderCleanupSystem : ISystem
    {
        public void OnUpdate(ref SystemState state)
        {
            var ecb = new EntityCommandBuffer(Allocator.Temp);

            foreach (var (blob, entity) in SystemAPI
                         .Query<RefRW<ShipRuntimeHullColliderBlob>>()
                         .WithNone<PhysicsCollider>()
                         .WithEntityAccess())
            {
                if (blob.ValueRO.Value.IsCreated)
                    blob.ValueRW.Value.Dispose();

                ecb.RemoveComponent<ShipRuntimeHullColliderBlob>(entity);
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }

        public void OnDestroy(ref SystemState state)
        {
            foreach (var blob in SystemAPI.Query<RefRW<ShipRuntimeHullColliderBlob>>())
            {
                if (blob.ValueRO.Value.IsCreated)
                    blob.ValueRW.Value.Dispose();
            }
        }
    }
}
