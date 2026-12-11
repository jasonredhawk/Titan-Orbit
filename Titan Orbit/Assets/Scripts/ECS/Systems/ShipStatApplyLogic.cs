using System.Collections.Generic;
using TitanOrbit;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Tracks which chassis stats were last written to a ship entity. ShipStatApplySystem compares
    /// AppliedShipLevel / AppliedBranchIndex / AppliedAttributeSum against live state to decide when to re-apply.
    /// Local-only bookkeeping (not ghosted) — both server and client keep their own copy after ApplyToShip.
    /// </summary>
    public struct ShipChassisState : IComponentData
    {
        public FixedString64Bytes ChassisId;
        public int AppliedShipLevel;
        public int AppliedBranchIndex;
        /// <summary>
        /// [TITAN-ORBIT] Last applied <see cref="ShipState.ShipFamilyConfigIndex"/> so switching
        /// from AstroEagle to a captured-neutral family re-runs ApplyToShip at the same level/branch.
        /// </summary>
        public byte AppliedShipFamilyConfigIndex;

        /// <summary>
        /// [TITAN-ORBIT] Last applied <see cref="ShipState.HullBulletBankIndex"/> so buying the
        /// same family at a different planet (Fireballs → Rift) re-runs apply and adopts the new gun.
        /// </summary>
        public byte AppliedHullBulletBankIndex;
        /// <summary>
        /// Sum of ghosted <see cref="ShipAttributeUpgradeState"/> levels at last apply.
        /// Client re-applies motor when attribute RPCs land without a level change.
        /// </summary>
        public int AppliedAttributeSum;

        /// <summary>
        /// Fingerprint of equipped store components + cards at last apply.
        /// Orbit purchases / removes change loadout without level/branch change — this forces re-apply.
        /// </summary>
        public int AppliedEquipmentFingerprint;

        /// <summary>
        /// Match seed whose family roll was written into this hull.
        /// Zero until map generation publishes a seed. A later seed (client
        /// recipe arrived after the first apply) forces one more apply.
        /// </summary>
        public uint AppliedMatchBonusSeed;

        /// <summary>
        /// Last applied <see cref="ShipState.UpgradeTreePlanetId"/>. The same family
        /// slot on two worlds is a different prefab. A mismatch forces one re-apply
        /// so the client mesh catches the ghosted planet stamp.
        /// </summary>
        public int AppliedUpgradeTreePlanetId;

        /// <summary>
        /// Which hull-mass formula wrote <see cref="ShipMotorConfig.HullMassReference"/>.
        /// Older ships stored a client-only box volume. A mismatch forces one re-apply
        /// so client and server share the prefab-scale mass.
        /// </summary>
        public byte AppliedHullMassFormula;
    }

    /// <summary>
    /// Shared stat-application pipeline: resolves a chassis id from team + level + branch, sums
    /// ship-family component stats, applies attribute upgrades (×10% for most; additive Move Speed
    /// PerExtraLevel), and writes untaxed MaxSpeed / EngineThrust (= accel) / RotationSpeed onto
    /// ShipMotorConfig. Live subtractive mass tax
    /// (<see cref="ShipMobilityResolution"/> / <see cref="ShipCargoMobilitySettings"/>) runs each
    /// drive tick from current gems/people + ComponentSize. Also writes ShipState, ShipWeaponConfig,
    /// and ShipVitalsConfig. Called by ShipStatApplySystem (server + client prediction),
    /// ShipAttributeUpgradeLogic (purchase), and respawn/rejoin flows.
    /// <para>
    /// [NETCODE] <see cref="ShipMotorConfig"/> is not ghost-serialized. The client must run the same
    /// ApplyToShip path (motor/weapon/vitals only) or owner prediction keeps bake defaults
    /// (MaxSpeed=35) while the server uses chassis ~13 — HUD lies and prediction fights reconcile.
    /// </para>
    /// </summary>
    public static class ShipStatApplyLogic
    {
        /// <summary>Scratch for "is this B-key bank still owned?" after a gear discard.</summary>
        static readonly int[] s_OwnedBankScratch = new int[16];

        /// <summary>
        /// Bumped when <see cref="ResolveSharedHullComponentSize"/> changes.
        /// Ships still stamped with an older formula re-apply once.
        /// </summary>
        public const byte HullMassFormulaVersion = 1;

        static PlanetShipFamilyConfig s_config;

        /// <summary>Lazily loads PlanetShipFamilyConfig from Resources (cached until InvalidateConfigCache).</summary>
        public static PlanetShipFamilyConfig Config
        {
            get
            {
                if (s_config == null)
                    s_config = LoadConfig();
                return s_config;
            }
        }

        /// <summary>
        /// [UNITY] Sole load path — <c>Assets/Resources/PlanetShipFamilyConfig.asset</c>.
        /// </summary>
        static PlanetShipFamilyConfig LoadConfig()
        {
            return PlanetShipFamilyConfig.LoadDefault();
        }

        /// <summary>Clears cached config — call after hot-reload or editor asset changes.</summary>
        public static void InvalidateConfigCache() => s_config = null;

        /// <summary>
        /// Maps ship family + level + branch to a chassis id from <see cref="PlanetShipFamilyConfig"/>.
        /// Home family index 0 is AstroEagle; captured-neutral purchases write a non-zero index onto
        /// <see cref="ShipState.ShipFamilyConfigIndex"/> so this resolves Cosmic Shark / etc.
        /// When <paramref name="allowFallback"/> is true and the slot is empty, falls back to that
        /// family's starter chassis (linear index 0). Purchase validation should pass false so missing
        /// L7/MEGA slots do not silently become the starter hull.
        /// </summary>
        /// <param name="team">Ship team (unused for ladder pick; kept for call-site compatibility).</param>
        /// <param name="shipLevel">Upgrade ladder level 1–7.</param>
        /// <param name="branchIndex">Branch within that level (0-based).</param>
        /// <param name="chassisId">Resolved chassis string (e.g. CosmicShark_01), or null on failure.</param>
        /// <param name="allowFallback">When true, empty ladder slots fall back to family starter.</param>
        /// <param name="shipFamilyConfigIndex">
        /// Index into PlanetShipFamilyConfig.families. Prefer the ghosted value on <see cref="ShipState"/>.
        /// </param>
        /// <param name="upgradeTreePlanetId">
        /// Planet whose folder subset fills this ladder. Pass the store planet when
        /// painting or buying that world's tree. Pass <see cref="ShipState.UpgradeTreePlanetId"/>
        /// when resolving the hull already in flight. 0 keeps the authored tree.
        /// </param>
        public static bool TryResolveChassisId(
            TeamId team,
            int shipLevel,
            int branchIndex,
            out string chassisId,
            bool allowFallback = true,
            int shipFamilyConfigIndex = -1,
            int upgradeTreePlanetId = 0)
        {
            chassisId = null;
            var config = Config;
            if (config == null)
                return false;

            // --- Resolve family slot ---
            // [TITAN-ORBIT] Negative / unset → home AstroEagle (legacy callers + fresh spawns).
            int familyIndex = shipFamilyConfigIndex >= 0
                ? shipFamilyConfigIndex
                : PlanetShipFamilyAssignment.HomeFamilyConfigIndex;
            bool isHomeFamily = familyIndex == PlanetShipFamilyAssignment.HomeFamilyConfigIndex;

            // A real planet id selects that world's folder subset. Zero keeps the
            // authored lineup. Do not substitute planet 100 — neutrals start at 100,
            // and a missing stamp must not borrow the first neutral's ships.
            if (upgradeTreePlanetId > 0)
            {
                chassisId = config.GetChassisIdForLadderSlot(
                    upgradeTreePlanetId,
                    shipLevel,
                    branchIndex,
                    isHomePlanet: isHomeFamily,
                    shipFamilyConfigIndex: familyIndex);
            }
            else
            {
                chassisId = AuthoredChassisId(config, familyIndex, shipLevel, branchIndex);
            }

            // [STANDARD] Starter hull only — never map a missing MEGA/L7 click onto the wrong ship.
            if (string.IsNullOrEmpty(chassisId) && allowFallback)
            {
                chassisId = upgradeTreePlanetId > 0
                    ? config.GetChassisIdForPlanetAndIndex(
                        upgradeTreePlanetId, 0, isHomePlanet: isHomeFamily, shipFamilyConfigIndex: familyIndex)
                    : AuthoredChassisId(config, familyIndex, shipLevel: 1, branchIndex: 0);
            }

            return !string.IsNullOrEmpty(chassisId);
        }

        /// <summary>
        /// Authored grade for a family, ignoring every planet roll. Used when the
        /// hull has no <see cref="ShipState.UpgradeTreePlanetId"/> yet.
        /// </summary>
        static string AuthoredChassisId(
            PlanetShipFamilyConfig config,
            int familyIndex,
            int shipLevel,
            int branchIndex)
        {
            if (config == null)
                return null;

            int index = PlanetShipFamilyConfig.GetLadderLinearIndex(shipLevel, branchIndex);
            if (index < 0)
                return null;

            ShipFamilyDefinition family = config.GetFamilyByConfigIndex(familyIndex)?.shipFamilyDefinition;
            if (family?.upgradeTree == null || index >= family.upgradeTree.Count)
                return null;

            return family.upgradeTree[index]?.chassisId;
        }

        /// <summary>
        /// Overload that reads <see cref="ShipState.ShipFamilyConfigIndex"/> from the ship entity.
        /// Prefer this from systems that already hold the ship entity.
        /// </summary>
        public static bool TryResolveChassisId(
            EntityManager em,
            Entity shipEntity,
            TeamId team,
            int shipLevel,
            int branchIndex,
            out string chassisId,
            bool allowFallback = true)
        {
            int familyIndex = PlanetShipFamilyAssignment.HomeFamilyConfigIndex;
            int treePlanetId = 0;
            if (em.Exists(shipEntity) && em.HasComponent<ShipState>(shipEntity))
            {
                ShipState live = em.GetComponentData<ShipState>(shipEntity);
                familyIndex = live.ShipFamilyConfigIndex;
                // The ghosted stamp is the world this hull was bought on.
                // Browsing another moon must not retint the ship already in flight.
                treePlanetId = live.UpgradeTreePlanetId;
            }

            if (em.Exists(shipEntity)
                && em.HasComponent<MegaShipState>(shipEntity)
                && em.GetComponentData<MegaShipState>(shipEntity).IsMega)
            {
                chassisId = MegaShipCatalog.FormatChassisId(
                    em.GetComponentData<MegaShipState>(shipEntity).CatalogIndex);
                return true;
            }

            return TryResolveChassisId(
                team, shipLevel, branchIndex, out chassisId, allowFallback, familyIndex, treePlanetId);
        }

        /// <summary>
        /// Resolves <see cref="ShipFamilyDefinition"/> from chassis id prefix
        /// (e.g. <c>AstroEagle_T2</c> → familyId <c>AstroEagle</c>).
        /// </summary>
        public static bool TryResolveFamilyForChassisId(string chassisId, out ShipFamilyDefinition family)
        {
            family = null;
            var config = Config;
            if (config?.families == null || string.IsNullOrEmpty(chassisId))
                return false;

            int underscore = chassisId.IndexOf('_');
            if (underscore <= 0)
                return false;

            string prefix = chassisId.Substring(0, underscore);
            for (int i = 0; i < config.families.Count; i++)
            {
                var entry = config.families[i];
                if (entry?.shipFamilyDefinition != null &&
                    string.Equals(entry.shipFamilyDefinition.familyId, prefix, System.StringComparison.OrdinalIgnoreCase))
                {
                    family = entry.shipFamilyDefinition;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Sums component stats from the chassis prefab (or tier breakdown / family fallback)
        /// at <b>level 1</b>. Callers must apply
        /// <see cref="ShipComponentStoreData.GetEffectiveStatsAtShipLevel"/> for the live ship level.
        /// <paramref name="shipLevel"/> is kept for API stability; scaling is intentionally not
        /// applied here (double-apply bug: level 6 Weapon 3+1×5 became 13 instead of 8).
        /// </summary>
        public static bool TryGetBaseStatsForChassis(string chassisId, int shipLevel, out ShipComponentAbilityStats baseStats)
        {
            baseStats = default;
            _ = shipLevel;
            if (MegaShipCatalog.IsMegaChassisId(chassisId))
            {
                var megaCatalog = MegaShipCatalog.Load();
                if (megaCatalog != null
                    && MegaShipCatalog.TryParseCatalogIndex(chassisId, out ushort megaIndex)
                    && megaCatalog.TryGetEntry(megaIndex, out MegaShipCatalogEntry megaEntry)
                    && megaEntry != null)
                {
                    return MegaShipStatsCalculator.SumFromEntry(megaEntry, megaCatalog, out baseStats);
                }

                return false;
            }

            var config = Config;
            if (config == null || string.IsNullOrEmpty(chassisId))
                return false;

            var tier = config.GetTierEntryForChassisId(chassisId);
            if (tier == null)
                return false;

            // --- Resolve ship family from chassis id prefix (e.g. "AstroEagle_T2" → AstroEagle) ---
            TryResolveFamilyForChassisId(chassisId, out ShipFamilyDefinition family);

            // [TITAN-ORBIT] Prefer summing stats from the baked chassis prefab hierarchy.
            // Always sum at level 1 here — ApplyToShip / HUD call GetEffectiveStatsAtShipLevel
            // once. Passing shipLevel into TrySumFromPrefab used to double-apply per-level growth
            // (e.g. level 6 AstroEagle Weapon 3+1×5 became 13 instead of 8).
            if (tier.prefab != null && family != null &&
                ShipFamilyStatsCalculator.TrySumFromPrefab(tier.prefab, family, shipLevel: 1, out baseStats))
                return true;

            // Fallback: use tier power-score breakdown or family default stats.
            if (tier.powerScoreBreakdown.HasDisplayStats)
            {
                baseStats = ShipFamilyStatsCalculator.BreakdownToBaseStats(tier.powerScoreBreakdown);
                if (family != null)
                {
                    // [TITAN-ORBIT] Older baked breakdowns summed bulletSpeed across every Weapon
                    // child (e.g. 4×12 speed). Prefab sum now uses max speed; until the catalog is
                    // re-baked, force bullet speed (and leave firePower/fireRate as authored
                    // breakdown totals — live shots use per-mount combat, not this hull block).
                    // Same for bulletRange: display breakdown never stored range; use family defaults.
                    var familyDefaults = family.GetEffectiveDefaultFallbackStats();
                    if (familyDefaults.bulletSpeed > 0.01f)
                        baseStats.bulletSpeed = familyDefaults.bulletSpeed;
                    if (familyDefaults.bulletRange > 0.01f)
                        baseStats.bulletRange = familyDefaults.bulletRange;
                    if (familyDefaults.bulletRangePerExtraLevel > 0.01f)
                        baseStats.bulletRangePerExtraLevel = familyDefaults.bulletRangePerExtraLevel;
                    baseStats = family.ApplyStatFallbacks(baseStats);
                }
                return true;
            }

            if (family != null)
            {
                baseStats = family.GetEffectiveDefaultFallbackStats();
                return true;
            }

            return false;
        }

        /// <summary>Convenience overload without EntityCommandBuffer (no structural changes queued).</summary>
        public static void ApplyToShip(EntityManager em, Entity shipEntity, TeamId team, int shipLevel, int branchIndex)
        {
            ApplyToShip(em, shipEntity, team, shipLevel, branchIndex, default, queueStructuralChanges: false, writeGhostedShipState: true);
        }

        /// <summary>
        /// Full stat apply: resolve chassis → sum stats → attribute multipliers → write ship components.
        /// When queueStructuralChanges is true, missing vitals/chassis components are added via ECB
        /// (safe during iteration in ShipStatApplySystem).
        /// </summary>
        /// <param name="writeGhostedShipState">
        /// Server: true — write Health/MaxHealth/caps on <see cref="ShipState"/>.
        /// Client: false — those fields are [GhostField]; only motor/weapon/vitals/chassis bookkeeping.
        /// </param>
        public static void ApplyToShip(
            EntityManager em,
            Entity shipEntity,
            TeamId team,
            int shipLevel,
            int branchIndex,
            EntityCommandBuffer ecb,
            bool queueStructuralChanges,
            bool writeGhostedShipState = true)
        {
            // Map seed → family rolls. Home index stays 1×; other planets use the roll.
            ShipFamilyMatchBonusSync.PublishFromMap(em);

            // --- Family from ship ghost ---
            // [TITAN-ORBIT] Captured-neutral moon purchases stamp ShipFamilyConfigIndex; resolve with it
            // so Cosmic Shark / etc. stats apply instead of always AstroEagle.
            int familyIndex = PlanetShipFamilyAssignment.HomeFamilyConfigIndex;
            int treePlanetId = 0;
            if (em.Exists(shipEntity) && em.HasComponent<ShipState>(shipEntity))
            {
                ShipState liveShip = em.GetComponentData<ShipState>(shipEntity);
                familyIndex = liveShip.ShipFamilyConfigIndex;
                treePlanetId = liveShip.UpgradeTreePlanetId;
            }

            // --- MEGA hulls: frozen catalog + PerExtra-only moon-store gear ---
            // [TITAN-ORBIT] Unique-component totals stay static. LOADOUT ShipComponent
            // rows add PerExtra × shipLevel only (no second Base). The family index
            // above is the fleet-bonus roll MegaShipStatApplyLogic multiplies in.
            if (em.Exists(shipEntity)
                && em.HasComponent<MegaShipState>(shipEntity)
                && em.GetComponentData<MegaShipState>(shipEntity).IsMega)
            {
                MegaShipStatApplyLogic.ApplyToShip(
                    em,
                    shipEntity,
                    em.GetComponentData<MegaShipState>(shipEntity),
                    familyIndex,
                    writeGhostedShipState);
                return;
            }

            if (!TryResolveChassisId(
                    team, shipLevel, branchIndex, out string chassisId, allowFallback: true, familyIndex, treePlanetId))
                return;

            // --- Chassis parts (plus moon-store extras) then Extra Level ---
            // [TITAN-ORBIT] Primary Base + each part’s own PerExtra × (shipLevel + ability).
            // Extras do not add a second Base. Engine PerExtra ≠ thruster PerExtra.
            if (!TryGetChassisPartSum(em, shipEntity, chassisId, out ShipFamilyStatsCalculator.SumResult partSum))
            {
                // Fallback: baked breakdown / family defaults when prefab parts are unavailable.
                if (!TryGetBaseStatsForChassis(chassisId, shipLevel, out ShipComponentAbilityStats summedFallback))
                    return;
                partSum = new ShipFamilyStatsCalculator.SumResult
                {
                    TotalStats = summedFallback,
                    MatchedComponentIds = new System.Collections.Generic.List<string>(),
                    PerComponentStats = new System.Collections.Generic.List<ShipComponentAbilityStats>(),
                    StoreExtraStartIndex = int.MaxValue,
                };
                Debug.LogWarning(
                    "[ShipStatApply] chassis=" + chassisId +
                    " used fallback stats (0 prefab parts). move=" +
                    summedFallback.moveSpeed.ToString("F1") +
                    " hp=" + summedFallback.healthCap.ToString("F1") +
                    " gems=" + summedFallback.maxGems.ToString("F1") +
                    " — expected familyId_* children on the chassis prefab.");
            }

            ShipComponentAbilityStats summed = partSum.TotalStats;

            int attributeSum = 0;
            ShipAttributeUpgradeState attrs = default;
            bool hasAttrs = false;
            if (em.HasComponent<ShipAttributeUpgradeState>(shipEntity))
            {
                attrs = em.GetComponentData<ShipAttributeUpgradeState>(shipEntity);
                hasAttrs = true;
                attributeSum = SumAttributeLevels(attrs);
            }

            ShipAbilityLevelCounts abilityCounts = hasAttrs
                ? ShipAttributeUpgradeLogic.ToAbilityLevelCounts(in attrs)
                : default;

            ShipComponentAbilityStats chassisBaseline;
            if (partSum.MatchedComponentIds != null && partSum.MatchedComponentIds.Count > 0)
            {
                // Each part already includes its fleet. Do not ApplySpecialBonuses
                // on this sum — that would roll the hull bonus over a purchased part.
                ShipFamilyDefinition evalFamily = null;
                TryResolveFamilyForChassisId(chassisId, out evalFamily);
                chassisBaseline = EvaluatePartsWithGearFleet(
                    partSum.MatchedComponentIds,
                    partSum.PerComponentStats,
                    shipLevel,
                    in abilityCounts,
                    partSum.StoreExtraStartIndex,
                    evalFamily,
                    partSum.ComponentFleetFamilyIndex);
            }
            else
            {
                // No part list — treat fallback block as a single pool (count 1).
                chassisBaseline = ShipComponentExtraLevelMath.EvaluatePool(
                    summed, 1, shipLevel, in abilityCounts, isWeaponPool: false);
                chassisBaseline = ShipComponentExtraLevelMath.ApplyMobilityPenalties(chassisBaseline, shipLevel);
            }

            // --- Equipped upgrade cards (flat / multiplier modifiers on top of chassis+store) ---
            TryAddEquippedCardStatModifiers(em, shipEntity, chassisId, ref chassisBaseline);

            ShipComponentAbilityStats effective = chassisBaseline;

            // --- Detect chassis identity change (level / branch / id) before we overwrite bookkeeping ---
            // [TITAN-ORBIT] Upgrade-tree purchases jump firePower while sticky ReferenceBulletDamage
            // stayed at starter 8 → BulletVisualScale upgradeMul exploded. Reset references only
            // when the hull changes; attribute-only applies keep sticky refs so size still grows.
            bool chassisIdentityChanged = true;
            if (em.HasComponent<ShipChassisState>(shipEntity))
            {
                var prevChassis = em.GetComponentData<ShipChassisState>(shipEntity);
                var chassisKey = new FixedString64Bytes(chassisId);
                chassisIdentityChanged = !prevChassis.ChassisId.Equals(chassisKey)
                    || prevChassis.AppliedShipLevel != shipLevel
                    || prevChassis.AppliedBranchIndex != branchIndex;
            }

            int equipmentFingerprint = ComputeEquippedLoadoutFingerprint(em, shipEntity);

            // --- ShipState caps (health, gems, energy, people) — server / authoritative only ---
            // [NETCODE] Client must not overwrite ghosted ShipState; snapshot owns Health/caps.
            if (writeGhostedShipState && em.HasComponent<ShipState>(shipEntity))
            {
                var ship = em.GetComponentData<ShipState>(shipEntity);
                // [STANDARD] Preserve health ratio on re-apply unless dead or awaiting team pick.
                float prevHealthRatio = ship.MaxHealth > 0.01f ? ship.Health / ship.MaxHealth : 1f;

                ship.MaxHealth = Mathf.Max(1f, effective.healthCap);
                ship.GemCapacity = Mathf.Max(0f, effective.maxGems);
                ship.MaxEnergy = Mathf.Max(1f, effective.energyCap);
                ship.PeopleCapacity = Mathf.Max(0, Mathf.RoundToInt(effective.maxPeople));
                ship.ShipLevel = shipLevel;
                ship.BranchIndex = branchIndex;
                ship.Health = Mathf.Clamp(ship.Health, 0f, ship.MaxHealth);
                if (ship.Health <= 0.01f || ship.AwaitingTeamSelection)
                    ship.Health = ship.MaxHealth;
                else
                    ship.Health = Mathf.Clamp(ship.MaxHealth * prevHealthRatio, 1f, ship.MaxHealth);

                ship.CurrentEnergy = Mathf.Min(ship.CurrentEnergy, ship.MaxEnergy);
                // [TITAN-ORBIT] Seed full energy only at team-select / spawn — never refill when
                // OVERDRIVE (or combat) emptied the pool to ~0, or re-engage hysteresis breaks.
                if (ship.AwaitingTeamSelection)
                    ship.CurrentEnergy = ship.MaxEnergy;

                ship.CurrentGems = Mathf.Min(ship.CurrentGems, ship.GemCapacity);
                ship.CurrentPeople = Mathf.Min(ship.CurrentPeople, ship.PeopleCapacity);
                em.SetComponentData(shipEntity, ship);
            }

            // --- Weapon tuning (server-authoritative bullet sim reads these) ---
            // Hull BulletDamage / FireRate are averages for HUD + fallback; live shots use
            // per-mount FirePower / FireRate from ShipWeaponMountCombatLogic after this block.
            if (em.HasComponent<ShipWeaponConfig>(shipEntity))
            {
                float firePower = Mathf.Max(0.1f, effective.firePower);
                float fireRate = Mathf.Max(0.1f, effective.fireRate);
                float bulletSpeed = Mathf.Max(0.1f, effective.bulletSpeed);
                // Chassis baseline (no attribute mul) — visual "level 1 for this hull".
                float baselineDamage = Mathf.Max(0.1f, chassisBaseline.firePower);
                float baselineSpeed = Mathf.Max(0.1f, chassisBaseline.bulletSpeed);
                var weapon = em.GetComponentData<ShipWeaponConfig>(shipEntity);
                weapon.FireRate = fireRate;
                weapon.BulletSpeed = bulletSpeed;
                weapon.BulletDamage = firePower;
                weapon.EnergyCostPerShot = firePower
                    * CardEffectQuery.GetMul(em, shipEntity, CardEffectKind.WeaponEnergyCostMul);
                // [TITAN-ORBIT] Bullet travel range from family stats (ship-level scaled).
                // Fallback to DefaultBulletMaxDistance when authored range is zero/missing.
                // Lifetime is derived so MaxDistance wins before the timer for normal bullet speeds.
                weapon.BulletMaxDistance = Mathf.Max(
                    1f,
                    effective.bulletRange > 0.01f
                        ? effective.bulletRange
                        : ShipWeaponConfig.DefaultBulletMaxDistance);
                weapon.BulletLifetime = Mathf.Max(0.25f, weapon.BulletMaxDistance / Mathf.Max(1f, bulletSpeed));
                // [TITAN-ORBIT] Reset VFX baselines on hull swap so upgradeMul ≈ 1 until attributes climb.
                if (chassisIdentityChanged || weapon.ReferenceBulletDamage <= 0.01f)
                    weapon.ReferenceBulletDamage = baselineDamage;
                if (chassisIdentityChanged || weapon.ReferenceBulletSpeed <= 0.01f)
                    weapon.ReferenceBulletSpeed = baselineSpeed;
                // [TITAN-ORBIT] Hull-wide volley vs round-robin policy from the family asset.
                // Default EnergyHybrid when family resolve fails so older paths keep legacy feel.
                weapon.FireMode = ShipWeaponFireMode.EnergyHybrid;
                if (TryResolveFamilyForChassisId(chassisId, out ShipFamilyDefinition fireModeFamily) &&
                    fireModeFamily != null)
                    weapon.FireMode = fireModeFamily.weaponFireMode;
                em.SetComponentData(shipEntity, weapon);
            }

            // --- Per-barrel combat (own firePower / fireRate — not hull average) ---
            // [TITAN-ORBIT] Must run after ShipWeaponConfig write; overwrites BulletDamage/FireRate
            // with averages of the mounts for HUD while each mount keeps its own shot strength.
            TryApplyPerMountWeaponCombat(em, shipEntity, chassisId, shipLevel);

            // --- Bullet VFX bank from the planet-stamped hull default ---
            // [NETCODE] RuntimeBulletIndex is ghosted — server writes; clients read replica / predict.
            // [TITAN-ORBIT] Family assets default to Laserbolt. The live gun is
            // ShipState.HullBulletBankIndex (copied from the planet at spawn / moon purchase).
            // Reset ONLY when hull family identity changes (ChassisId / branch), not on ship
            // level or attribute re-applies — otherwise B-key cycle is wiped every level tick.
            // ShipCycleBulletSystem owns mid-flight index changes.
            bool bulletBankIdentityChanged = true;
            bool adoptPlanetHullGun = true;
            if (em.HasComponent<ShipChassisState>(shipEntity))
            {
                var prevForBank = em.GetComponentData<ShipChassisState>(shipEntity);
                var chassisKeyForBank = new FixedString64Bytes(chassisId);
                byte liveFamily = 0;
                byte liveHullBank = PlanetShipFamilyAssignment.DefaultBulletBankIndex;
                if (em.HasComponent<ShipState>(shipEntity))
                {
                    var liveShip = em.GetComponentData<ShipState>(shipEntity);
                    liveFamily = liveShip.ShipFamilyConfigIndex;
                    liveHullBank = liveShip.HullBulletBankIndex;
                }

                bool chassisChanged = !prevForBank.ChassisId.Equals(chassisKeyForBank)
                    || prevForBank.AppliedBranchIndex != branchIndex;
                bool familyOrPlanetGunChanged =
                    prevForBank.AppliedShipFamilyConfigIndex != liveFamily
                    || prevForBank.AppliedHullBulletBankIndex != liveHullBank;
                bulletBankIdentityChanged = chassisChanged || familyOrPlanetGunChanged;
                // [TITAN-ORBIT] Family / planet-gun swap must adopt the planet's type
                // (Cosmic Shark at a Rift world fires Rift). Same-family level-up keeps B-key
                // if that bank is still owned.
                adoptPlanetHullGun = familyOrPlanetGunChanged;
            }

            if (writeGhostedShipState &&
                bulletBankIdentityChanged &&
                em.HasComponent<ShipLoadoutState>(shipEntity))
            {
                var loadout = em.GetComponentData<ShipLoadoutState>(shipEntity);
                int hullBank = PlanetShipFamilyAssignment.DefaultBulletBankIndex;
                if (em.HasComponent<ShipState>(shipEntity))
                    hullBank = PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(
                        em.GetComponentData<ShipState>(shipEntity).HullBulletBankIndex);
                else if (TryResolveFamilyForChassisId(chassisId, out ShipFamilyDefinition bankFamily))
                    hullBank = BulletBankProfileUtility.ResolveBankIndexForFamily(bankFamily);

                if (adoptPlanetHullGun)
                {
                    // Family / planet stamp changed → take that gun. Missing
                    // chassis state (first apply) must not wipe a live B-key.
                    if (em.HasComponent<ShipChassisState>(shipEntity))
                    {
                        loadout.RuntimeBulletIndex = hullBank;
                    }
                    else
                    {
                        int[] ownedFirst = new int[16];
                        int ownedFirstCount = BulletBankOwnership.CollectOwnedDamageBanks(
                            em, shipEntity, ownedFirst);
                        bool firstOwned = false;
                        for (int i = 0; i < ownedFirstCount; i++)
                        {
                            if (ownedFirst[i] == loadout.RuntimeBulletIndex)
                            {
                                firstOwned = true;
                                break;
                            }
                        }

                        if (!firstOwned)
                            loadout.RuntimeBulletIndex = hullBank;
                    }
                }
                else
                {
                    int[] owned = new int[16];
                    int ownedCount = BulletBankOwnership.CollectOwnedDamageBanks(em, shipEntity, owned);
                    bool stillOwned = false;
                    for (int i = 0; i < ownedCount; i++)
                    {
                        if (owned[i] == loadout.RuntimeBulletIndex)
                        {
                            stillOwned = true;
                            break;
                        }
                    }

                    if (!stillOwned)
                        loadout.RuntimeBulletIndex = hullBank;
                }

                em.SetComponentData(shipEntity, loadout);
            }

            // Discarding the weapon that owned the live bank must return the hull gun.
            // Otherwise the mesh swap keeps the bought barrels and the next gear buy
            // eats whatever is left under them.
            if (writeGhostedShipState)
                SnapRuntimeBankIfUnowned(em, shipEntity, chassisId);

            // --- Physics tuning (ShipPhysicsDriveSystem reads these) ---
            if (em.HasComponent<ShipMotorConfig>(shipEntity))
            {
                // --- Untaxed motor baselines (drive applies live subtractive mass tax each tick) ---
                // [TITAN-ORBIT] No ×10 EngineThrustVisibility — EngineThrust stores acceleration.
                // No bake-time capacity tax — collecting gems/people updates Speed/Accel/Turn live.
                float moveVal = Mathf.Max(0.1f, effective.moveSpeed);
                // --- Stock cruise: same hull with Move Speed purchases removed ---
                // [TITAN-ORBIT] Ram divides live closing by this. At stock max the hit is 2× the
                // chip. Buying Move Speed raises MaxSpeed above this and the ram grows with it.
                // Ship level, family bonuses, and cards stay in both numbers.
                float baseMoveVal = moveVal;
                if (abilityCounts.MovementSpeed > 0)
                {
                    ShipAbilityLevelCounts stockCounts = abilityCounts;
                    stockCounts.MovementSpeed = 0;
                    ShipComponentAbilityStats stock;
                    if (partSum.MatchedComponentIds != null && partSum.MatchedComponentIds.Count > 0)
                    {
                        ShipFamilyDefinition stockFamily = null;
                        TryResolveFamilyForChassisId(chassisId, out stockFamily);
                        stock = EvaluatePartsWithGearFleet(
                            partSum.MatchedComponentIds,
                            partSum.PerComponentStats,
                            shipLevel,
                            in stockCounts,
                            partSum.StoreExtraStartIndex,
                            stockFamily,
                            partSum.ComponentFleetFamilyIndex);
                    }
                    else
                    {
                        stock = ShipComponentExtraLevelMath.EvaluatePool(
                            summed, 1, shipLevel, in stockCounts, isWeaponPool: false);
                        stock = ShipComponentExtraLevelMath.ApplyMobilityPenalties(stock, shipLevel);
                    }

                    TryAddEquippedCardStatModifiers(em, shipEntity, chassisId, ref stock);
                    baseMoveVal = Mathf.Max(0.1f, stock.moveSpeed);
                }
                // [TITAN-ORBIT] turnSpeed is already degrees per second. Mass tax subtracts
                // in the same unit — no hidden scale between the chassis number and yaw.
                float turnVal = Mathf.Max(0f, effective.turnSpeed);
                float accel = Mathf.Max(0.1f, effective.accelerationCap > 0f
                    ? effective.accelerationCap
                    : moveVal);

                // --- ComponentSize (prefab module scales × attribute grow × tier) ---
                // [TITAN-ORBIT] One formula on the dedicated server and the client.
                // Box-volume mass Instantiates and sees colliders the server build
                // strips. The client then taxed cruise down to minSpeed (the chip
                // showed 1) while the authoritative hull kept the light prefab mass
                // and flew faster. Module scales exist on the prefab asset either way.
                float liveComponentSize = ResolveSharedHullComponentSize(
                    chassisId, hasAttrs ? attrs : default, shipLevel);
                if (liveComponentSize <= 0.0001f)
                    liveComponentSize = TryGetChassisComponentMass(chassisId);

                float liveHullSize = ShipMassLogic.ComputeHullMassReference(
                    liveComponentSize, ShipMassLogic.DefaultBaseMass);

                // [TITAN-ORBIT] Mass reference uses level-1 Extra Level health (ability 0).
                ShipComponentAbilityStats levelOneStats =
                    partSum.MatchedComponentIds != null && partSum.MatchedComponentIds.Count > 0
                        ? ShipComponentExtraLevelMath.AggregateAndEvaluate(
                            partSum.MatchedComponentIds,
                            partSum.PerComponentStats,
                            shipLevel: 1,
                            storeExtraStartIndex: partSum.StoreExtraStartIndex)
                        : ShipComponentStoreData.GetEffectiveStatsAtShipLevel(summed, 1);
                float referenceHealth = Mathf.Max(1f, levelOneStats.healthCap);

                var motor = em.GetComponentData<ShipMotorConfig>(shipEntity);
                motor.MaxSpeed = moveVal;
                motor.BaseMaxSpeed = baseMoveVal;
                motor.EngineThrust = accel;
                motor.RotationSpeed = turnVal;
                motor.BrakeDeceleration = ShipMassLogic.DefaultBrakeDeceleration;
                // Regular hulls stay at bake mass (1). MEGA apply writes 220; leaving that
                // after RestorePreviousHull made PhysicsMass / bounce still feel like a Titan.
                motor.Mass = ShipMassLogic.DefaultBaseMass;
                motor.HullMassReference = liveHullSize;
                motor.ChassisReferenceHealth = referenceHealth;
                // [TITAN-ORBIT] Ram/grind rating — Extra Level family sum (ship level +
                // Fire Power purchases). Must overwrite MEGA leftovers: Titan apply stamps
                // summed-part ram here, and a missing write left that rating on the L6 hull
                // so one asteroid scrape deleted the ship.
                motor.RammingPower = Mathf.Max(0f, effective.rammingPower);

                // [TITAN-ORBIT] OVERDRIVE: ExtraSpeedPercent (speed mul) from engines; absolute OD drain
                // from effective.extraSpeedEnergyDrain (ship-tier + Move Speed ability steps).
                TryResolveFamilyForChassisId(chassisId, out ShipFamilyDefinition drainFamily);
                // Home family resolves to 1×. Other planets use this match's roll.
                var bonuses = drainFamily != null
                    ? drainFamily.ResolveSpecialBonuses()
                    : ShipFamilySpecialBonuses.Identity;
                ShipPropulsionAggregation.ResolveOverdriveFromEngines(
                    drainFamily,
                    shipLevel,
                    bonuses,
                    out float odSpeed,
                    out float odThrust,
                    out float _);
                motor.ThrustEnergyDrainPerSecond = Mathf.Max(0f, effective.extraSpeedEnergyDrain);
                motor.OverdriveSpeedMultiplier = odSpeed;
                motor.OverdriveThrustMultiplier = odThrust;
                // Absolute rate already baked into ThrustEnergyDrainPerSecond — mul stays 1.
                motor.OverdriveEnergyDrainMultiplier = 1f;
                motor.SkipMassTax = 0;

                em.SetComponentData(shipEntity, motor);
            }

            // --- Regen rates (ShipVitalsRegenSystem consumes these) ---
            var vitals = new ShipVitalsConfig
            {
                HealthRegenPerSecond = Mathf.Max(0f, effective.healthRegen),
                EnergyRegenPerSecond = Mathf.Max(0f, effective.energyRegen),
                HealthRegenDelayAfterDamage = ShipVitalsSettingsCache.HealthRegenDelayAfterDamage,
            };
            if (em.HasComponent<ShipVitalsConfig>(shipEntity))
                em.SetComponentData(shipEntity, vitals);
            else if (queueStructuralChanges)
                ecb.AddComponent(shipEntity, vitals);
            else
                em.AddComponentData(shipEntity, vitals);

            if (!em.HasComponent<ShipVitalsState>(shipEntity))
            {
                if (queueStructuralChanges)
                    ecb.AddComponent(shipEntity, new ShipVitalsState());
                else
                    em.AddComponentData(shipEntity, new ShipVitalsState());
            }

            // --- Whole-hull tier size (+10% per ship level above 1) ---
            // [TITAN-ORBIT] Uniform LocalTransform.Scale — not per-component mesh grow.
            // Visual proxies use Scale × ShipPresentationScale; muzzles / hit radii read Scale too.
            // Fire power is unchanged by this (family catalog stats + attrs).
            if (em.HasComponent<LocalTransform>(shipEntity))
            {
                var lt = em.GetComponentData<LocalTransform>(shipEntity);
                float tierScale = BodyCollisionMath.GetShipTierScale(shipLevel);
                if (!Mathf.Approximately(lt.Scale, tierScale))
                {
                    lt.Scale = tierScale;
                    em.SetComponentData(shipEntity, lt);
                }
            }

            // --- Arsenal: a different hull starts with every barrel armed ---
            // [TITAN-ORBIT] The mute mask is ghosted on this same entity. Level, branch,
            // chassis id, or family changes are a new ship (upgrade tree or moon purchase).
            // Attribute buys and extra parts keep the hull, so those mutes stay.
            // [NETCODE] Server owns the ghost field. The client copy arrives in the snapshot.
            bool resetArsenalArms = chassisIdentityChanged;
            if (!resetArsenalArms && em.HasComponent<ShipChassisState>(shipEntity))
            {
                resetArsenalArms = em.GetComponentData<ShipChassisState>(shipEntity)
                    .AppliedShipFamilyConfigIndex != (byte)familyIndex;
            }

            if (writeGhostedShipState && resetArsenalArms)
                ShipWeaponArmState.ResetToAllOn(em, shipEntity);

            // --- Bookkeeping so ShipStatApplySystem skips unchanged ships ---
            var chassisState = new ShipChassisState
            {
                ChassisId = chassisId,
                AppliedShipLevel = shipLevel,
                AppliedBranchIndex = branchIndex,
                AppliedShipFamilyConfigIndex = (byte)familyIndex,
                AppliedHullBulletBankIndex = em.HasComponent<ShipState>(shipEntity)
                    ? em.GetComponentData<ShipState>(shipEntity).HullBulletBankIndex
                    : PlanetShipFamilyAssignment.DefaultBulletBankIndex,
                AppliedAttributeSum = attributeSum,
                AppliedEquipmentFingerprint = equipmentFingerprint,
                AppliedMatchBonusSeed = ShipFamilyMatchBonuses.ActiveMatchSeed,
                AppliedHullMassFormula = HullMassFormulaVersion,
                AppliedUpgradeTreePlanetId = treePlanetId,
            };
            if (em.HasComponent<ShipChassisState>(shipEntity))
                em.SetComponentData(shipEntity, chassisState);
            else if (queueStructuralChanges)
                ecb.AddComponent(shipEntity, chassisState);
            else
                em.AddComponentData(shipEntity, chassisState);
        }

        /// <summary>
        /// Hash of equipped store components + cards. Orbit purchases call ApplyToShip immediately;
        /// ShipStatApplySystem does <b>not</b> poll this every frame (that ToString/buffer walk lagged).
        /// Kept for diagnostics and future dirty-bit hooks.
        /// </summary>
        public static int ComputeEquippedLoadoutFingerprint(EntityManager em, Entity shipEntity)
        {
            // --- Fingerprint equipment + cards ---
            unchecked
            {
                int hash = 17;
                if (em.HasBuffer<EquippedEquipmentElement>(shipEntity))
                {
                    var buf = em.GetBuffer<EquippedEquipmentElement>(shipEntity);
                    hash = hash * 31 + buf.Length;
                    for (int i = 0; i < buf.Length; i++)
                    {
                        var e = buf[i];
                        hash = hash * 31 + e.ItemType;
                        hash = hash * 31 + e.RemainingCharges;
                        hash = hash * 31 + e.ItemLevel;
                        hash = hash * 31 + e.StampedBulletBankPlusOne;
                        // Origin planet changes the loadout caption even when stats do not.
                        hash = hash * 31 + e.SourcePlanetId;
                        // Purchase-family fleet changes this part's contribution.
                        hash = hash * 31 + e.SourceFamilyConfigIndex;
                        hash = hash * 31 + e.ComponentId.GetHashCode();
                    }
                }

                if (em.HasBuffer<EquippedCardElement>(shipEntity))
                {
                    var cards = em.GetBuffer<EquippedCardElement>(shipEntity);
                    hash = hash * 31 + cards.Length;
                    for (int i = 0; i < cards.Length; i++)
                        hash = hash * 31 + cards[i].CardId.GetHashCode();
                }

                // Bonus slot is not an item, but orbit UI must rebuild when it flips 0→1.
                if (em.HasComponent<ShipLoadoutState>(shipEntity))
                    hash = hash * 31 + em.GetComponentData<ShipLoadoutState>(shipEntity).LoadoutBonusSlots;

                return hash;
            }
        }

        /// <summary>
        /// B-key stays put while the bank is still on the hull or a purchased weapon.
        /// Deleting that weapon drops it from the owned set — snap back to the hull gun
        /// so presentation restores the original barrels.
        /// </summary>
        static void SnapRuntimeBankIfUnowned(EntityManager em, Entity shipEntity, string chassisId)
        {
            if (!em.HasComponent<ShipLoadoutState>(shipEntity))
                return;

            // Debug "cycle all banks" is allowed to sit on a type the hull does not own.
            if (TitanOrbitDebugFlags.CycleAllBulletBanks)
                return;

            var loadout = em.GetComponentData<ShipLoadoutState>(shipEntity);

            int count = BulletBankOwnership.CollectOwnedDamageBanks(em, shipEntity, s_OwnedBankScratch);
            for (int i = 0; i < count; i++)
            {
                if (s_OwnedBankScratch[i] == loadout.RuntimeBulletIndex)
                    return;
            }

            int hullBank = PlanetShipFamilyAssignment.DefaultBulletBankIndex;
            if (em.HasComponent<ShipState>(shipEntity))
            {
                hullBank = PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(
                    em.GetComponentData<ShipState>(shipEntity).HullBulletBankIndex);
            }
            else if (TryResolveFamilyForChassisId(chassisId, out ShipFamilyDefinition bankFamily))
            {
                hullBank = BulletBankProfileUtility.ResolveBankIndexForFamily(bankFamily);
            }

            if (loadout.RuntimeBulletIndex == hullBank)
                return;

            loadout.RuntimeBulletIndex = hullBank;
            em.SetComponentData(shipEntity, loadout);
        }

        /// <summary>
        /// Collects chassis prefab parts (plus moon-store ship components when equipped) as a
        /// raw <see cref="ShipFamilyStatsCalculator.SumResult"/> for Extra Level evaluation.
        /// Store extras resolve from any family catalog so a foreign engine keeps its PerExtra.
        /// Ship/ability scaling happens in ApplyToShip via AggregateAndEvaluate.
        /// </summary>
        static bool TryGetChassisPartSum(
            EntityManager em,
            Entity shipEntity,
            string chassisId,
            out ShipFamilyStatsCalculator.SumResult sum)
        {
            sum = default;
            var config = Config;
            if (config == null || string.IsNullOrEmpty(chassisId))
                return false;

            var tier = config.GetTierEntryForChassisId(chassisId);
            if (tier?.prefab == null)
                return false;
            if (!TryResolveFamilyForChassisId(chassisId, out ShipFamilyDefinition family) || family == null)
                return false;

            // --- Raw prefab children (no Extra Level yet) ---
            var raw = ShipFamilyStatsCalculator.SumFromPrefabHierarchy(
                tier.prefab, family, shipLevel: 1, applyPropulsionAndWeaponRules: false);

            // --- Optional moon-store equipment appended into the same part lists ---
            // Pre-resolved so a missing catalog id cannot shift the fleet stamp.
            ShipComponentStoreVisualScaleLogic.CollectExtraComponents(
                em, shipEntity, out List<string> extraIds, out List<int> extraFamilies);

            if (extraIds.Count > 0)
            {
                sum = ShipFamilyStatsCalculator.AppendExtraComponentsAndAggregate(
                    raw, family, extraIds, shipLevel: 1);
            }
            else
            {
                sum = raw;
                ShipFamilyStatsCalculator.ApplySharedAggregationRules(ref sum, family, shipLevel: 1);
            }

            StampComponentFleetFamilies(ref sum, extraFamilies);

            return sum.MatchedComponentIds != null && sum.MatchedComponentIds.Count > 0;
        }

        /// <summary>
        /// Writes <see cref="ShipFamilyStatsCalculator.SumResult.ComponentFleetFamilyIndex"/>.
        /// Chassis rows are −1 (hull roll). Store rows copy the purchase stamp in order.
        /// </summary>
        static void StampComponentFleetFamilies(
            ref ShipFamilyStatsCalculator.SumResult sum,
            List<int> extraFamilies)
        {
            int count = sum.PerComponentStats != null ? sum.PerComponentStats.Count : 0;
            if (sum.ComponentFleetFamilyIndex == null)
                sum.ComponentFleetFamilyIndex = new System.Collections.Generic.List<int>(count);
            else
                sum.ComponentFleetFamilyIndex.Clear();

            int extraStart = sum.StoreExtraStartIndex;
            int extraI = 0;
            for (int i = 0; i < count; i++)
            {
                if (extraStart != int.MaxValue && i >= extraStart
                    && extraFamilies != null && extraI < extraFamilies.Count)
                {
                    sum.ComponentFleetFamilyIndex.Add(extraFamilies[extraI]);
                    extraI++;
                }
                else
                {
                    sum.ComponentFleetFamilyIndex.Add(-1);
                }
            }
        }

        /// <summary>
        /// Extra-Level the part list, then scale each part by its own fleet roll.
        /// Hull rows use <paramref name="hullFamily"/>. A purchased part uses the
        /// family slot in <paramref name="componentFleetFamilyIndex"/> (0 = home, 1×).
        /// −1 on a row means the hull roll. The sum is not multiplied again.
        /// </summary>
        public static ShipComponentAbilityStats EvaluatePartsWithGearFleet(
            System.Collections.Generic.IReadOnlyList<string> ids,
            System.Collections.Generic.IReadOnlyList<ShipComponentAbilityStats> stats,
            int shipLevel,
            in ShipAbilityLevelCounts abilities,
            int storeExtraStartIndex,
            ShipFamilyDefinition hullFamily,
            System.Collections.Generic.IReadOnlyList<int> componentFleetFamilyIndex)
        {
            int count = stats != null ? stats.Count : 0;
            var fleets = new System.Collections.Generic.List<ShipFamilySpecialBonuses>(count);
            ShipFamilySpecialBonuses hullFleet = hullFamily != null
                ? hullFamily.ResolveSpecialBonuses()
                : ShipFamilySpecialBonuses.Identity;
            for (int i = 0; i < count; i++)
            {
                int familyIndex = -1;
                if (componentFleetFamilyIndex != null && i < componentFleetFamilyIndex.Count)
                    familyIndex = componentFleetFamilyIndex[i];
                // −1: this row is chassis. 0+: the moon the part was bought at.
                fleets.Add(familyIndex >= 0
                    ? MegaShipStatsCalculator.ResolveFleetBonuses(familyIndex)
                    : hullFleet);
            }

            ShipComponentAbilityStats evaluated = ShipComponentExtraLevelMath.AggregateAndEvaluate(
                ids, stats, shipLevel, in abilities, storeExtraStartIndex, fleets);
            evaluated = ShipComponentExtraLevelMath.ApplyMobilityPenalties(evaluated, shipLevel);
            if (hullFamily != null)
                evaluated = ApplyHullFallbacksWithFleet(evaluated, hullFamily);
            return evaluated;
        }

        /// <summary>
        /// Fills stats that no part authored, then scales only those fills by the
        /// hull fleet. Parts already carry their own roll, so this does not
        /// multiply a purchased engine a second time.
        /// </summary>
        public static ShipComponentAbilityStats ApplyHullFallbacksWithFleet(
            ShipComponentAbilityStats stats,
            ShipFamilyDefinition family)
        {
            if (family == null)
                return stats;

            ShipComponentAbilityStats fallback = family.GetEffectiveDefaultFallbackStats();
            ShipFamilySpecialBonuses fleet = family.ResolveSpecialBonuses();
            if (!fleet.IsIdentity)
                fallback = fleet.Apply(fallback);
            return ShipComponentAbilityStatsMath.WithZeroStatFallbacks(stats, fallback);
        }

        /// <summary>
        /// Adds flat CardData stat modifiers from equipped upgrade cards onto the chassis baseline.
        /// The motor writes this result onto <see cref="ShipMotorConfig.MaxSpeed"/>. HUD cruise
        /// must call the same method or the chip stays at the pre-card number while the ship flies faster.
        /// </summary>
        public static void ApplyEquippedCardStatModifiers(
            EntityManager em,
            Entity shipEntity,
            string chassisId,
            ref ShipComponentAbilityStats baseline) =>
            TryAddEquippedCardStatModifiers(em, shipEntity, chassisId, ref baseline);

        /// <summary>
        /// Adds flat CardData stat modifiers from equipped upgrade cards onto the chassis baseline.
        /// </summary>
        static void TryAddEquippedCardStatModifiers(
            EntityManager em,
            Entity shipEntity,
            string chassisId,
            ref ShipComponentAbilityStats baseline)
        {
            // --- Equipped upgrade cards ---
            if (!em.HasBuffer<EquippedCardElement>(shipEntity))
                return;
            if (!TryResolveFamilyForChassisId(chassisId, out ShipFamilyDefinition family) || family == null)
                return;

            var cards = em.GetBuffer<EquippedCardElement>(shipEntity);
            for (int i = 0; i < cards.Length; i++)
            {
                string cardId = cards[i].CardId.ToString();
                if (string.IsNullOrWhiteSpace(cardId))
                    continue;

                CardData card = FindCardInFamily(family, cardId);
                if (card == null)
                    card = FindCardAnywhere(cardId);
                if (card == null)
                    continue;

                // [TITAN-ORBIT] CardData flat adds + combat multipliers (pre-ECS card cache parity).
                baseline.moveSpeed += card.movementSpeedAdd;
                baseline.turnSpeed += card.rotationSpeedAdd;
                baseline.healthCap += card.maxHealthAdd;
                baseline.healthRegen += card.healthRegenAdd;
                baseline.energyCap += card.energyCapacityAdd;
                baseline.energyRegen += card.energyRegenAdd;
                baseline.maxGems += card.gemCapacityAdd;
                baseline.maxPeople += card.peopleCapacityAdd;

                if (card.damageMultiplier > 0.01f && !Mathf.Approximately(card.damageMultiplier, 1f))
                    baseline.firePower *= card.damageMultiplier;
                if (card.fireRateMultiplier > 0.01f && !Mathf.Approximately(card.fireRateMultiplier, 1f))
                    baseline.fireRate *= card.fireRateMultiplier;
                if (card.bulletSpeedMultiplier > 0.01f && !Mathf.Approximately(card.bulletSpeedMultiplier, 1f))
                    baseline.bulletSpeed *= card.bulletSpeedMultiplier;

                // Family-style overlay (only ≠1 fields change the hull). Stacks after family specialBonuses.
                if (!card.familyBonusOverlay.IsIdentity)
                    baseline = card.familyBonusOverlay.Apply(baseline);
            }

            // Named CardEffect rows that map onto chassis stats (range, ram, tractor, overdrive).
            baseline.bulletRange *= CardEffectQuery.GetMul(em, shipEntity, CardEffectKind.BulletRangeMul);
            baseline.fireRate *= CardEffectQuery.GetMul(em, shipEntity, CardEffectKind.FireRateMul);
            baseline.rammingPower *= CardEffectQuery.GetMul(em, shipEntity, CardEffectKind.RammingMul);
            baseline.tractorBeamDistance *= CardEffectQuery.GetMul(em, shipEntity, CardEffectKind.TractorRangeMul);
            baseline.tractorBeamPower *= CardEffectQuery.GetMul(em, shipEntity, CardEffectKind.TractorPowerMul);
            baseline.extraSpeedPercent *= CardEffectQuery.GetMul(em, shipEntity, CardEffectKind.OverdriveSpeedMul);
            baseline.extraSpeedEnergyDrain *= CardEffectQuery.GetMul(em, shipEntity, CardEffectKind.OverdriveDrainMul);
        }

        /// <summary>Looks up a CardData by stable id inside one ship family's upgrade deck.</summary>
        public static CardData FindCardInFamily(ShipFamilyDefinition family, string cardId)
        {
            if (family == null || string.IsNullOrEmpty(cardId))
                return null;

            foreach (var card in family.GetUpgradeCards())
            {
                if (card == null)
                    continue;
                if (string.Equals(card.GetStableCardId(), cardId, System.StringComparison.OrdinalIgnoreCase))
                    return card;
                if (string.Equals(card.cardId, cardId, System.StringComparison.OrdinalIgnoreCase))
                    return card;
                if (string.Equals(card.name, cardId, System.StringComparison.OrdinalIgnoreCase))
                    return card;
            }

            return null;
        }

        /// <summary>Looks up a CardData across all families in PlanetShipFamilyConfig (fallback).</summary>
        public static CardData FindCardAnywhere(string cardId)
        {
            if (string.IsNullOrEmpty(cardId))
                return null;

            var config = Config;
            if (config?.families == null)
                return null;

            for (int i = 0; i < config.families.Count; i++)
            {
                var def = config.families[i]?.shipFamilyDefinition;
                if (def == null)
                    continue;
                var card = FindCardInFamily(def, cardId);
                if (card != null)
                    return card;
            }

            return null;
        }

        /// <summary>
        /// Fingerprint of attribute upgrade levels so client/server re-apply when HUD purchases land.
        /// </summary>
        public static int SumAttributeLevels(in ShipAttributeUpgradeState attrs)
        {
            return attrs.FirePower
                   + attrs.BulletSpeed
                   + attrs.MaxHealth
                   + attrs.HealthRegen
                   + attrs.EnergyCapacity
                   + attrs.EnergyRegen
                   + attrs.MovementSpeed
                   + attrs.RotationSpeed
                   + attrs.GemCapacity
                   + attrs.PeopleCapacity;
        }

        /// <summary>
        /// Writes each weapon mount’s own firePower / fireRate from the chassis prefab Weapon
        /// children (scale × ship level × Fire Power attributes). No-ops when mounts are missing —
        /// <see cref="ShipChassisCatalogApplySystem"/> rebuilds poses after this system, then
        /// refreshes combat again.
        /// </summary>
        public static void TryApplyPerMountWeaponCombat(
            EntityManager em,
            Entity shipEntity,
            string chassisId,
            int shipLevel)
        {
            if (string.IsNullOrEmpty(chassisId) || !em.HasBuffer<ShipWeaponMountElement>(shipEntity))
                return;

            var config = Config;
            if (config == null)
                return;

            var tier = config.GetTierEntryForChassisId(chassisId);
            if (tier?.prefab == null)
                return;

            if (!TryResolveFamilyForChassisId(chassisId, out ShipFamilyDefinition family) || family == null)
                return;

            ShipAttributeUpgradeState attrs = default;
            if (em.HasComponent<ShipAttributeUpgradeState>(shipEntity))
                attrs = em.GetComponentData<ShipAttributeUpgradeState>(shipEntity);

            float fallbackDamage = 3f;
            float fallbackRate = 3f;
            if (em.HasComponent<ShipWeaponConfig>(shipEntity))
            {
                var weapon = em.GetComponentData<ShipWeaponConfig>(shipEntity);
                fallbackDamage = Mathf.Max(0.1f, weapon.BulletDamage);
                fallbackRate = Mathf.Max(0.1f, weapon.FireRate);
            }

            ShipWeaponMountCombatLogic.TryApplyCombatStatsToMounts(
                em,
                shipEntity,
                tier.prefab,
                family,
                shipLevel,
                in attrs,
                fallbackDamage,
                fallbackRate);
        }

        /// <summary>
        /// Prefab module-scale mass with no attribute or tier grow.
        /// Used when <see cref="ResolveSharedHullComponentSize"/> cannot see the chassis.
        /// </summary>
        static float TryGetChassisComponentMass(string chassisId)
        {
            var config = Config;
            if (config == null || string.IsNullOrEmpty(chassisId))
                return 0f;

            var tier = config.GetTierEntryForChassisId(chassisId);
            if (tier?.prefab == null)
                return 0f;

            string familyPrefix = "AstroEagle";
            int underscore = chassisId.IndexOf('_');
            if (underscore > 0)
                familyPrefix = chassisId.Substring(0, underscore);

            return ChassisComponentStats.ComputeComponentMassFromTransform(tier.prefab.transform, familyPrefix);
        }

        /// <summary>
        /// Hull bulk for mass tax. Prefab module scales, times each part group's
        /// attribute-grow factor, times ship-tier scale. No Instantiate, so the
        /// dedicated server and the client write the same
        /// <see cref="ShipMotorConfig.HullMassReference"/>.
        /// </summary>
        static float ResolveSharedHullComponentSize(
            string chassisId,
            in ShipAttributeUpgradeState attrs,
            int shipLevel)
        {
            var config = Config;
            if (config == null || string.IsNullOrEmpty(chassisId))
                return 0f;

            var tier = config.GetTierEntryForChassisId(chassisId);
            if (tier?.prefab == null)
                return 0f;

            string familyPrefix = "AstroEagle";
            int underscore = chassisId.IndexOf('_');
            if (underscore > 0)
                familyPrefix = chassisId.Substring(0, underscore);

            ChassisComponentStats stats = ChassisComponentStats.FromTransform(
                tier.prefab.transform, familyPrefix);
            ShipComponentAttributeScaleLogic.ProfileScaleRates rates =
                ShipComponentAttributeScaleLogic.BuildRatesFromProfileSet(
                    ShipFamilyPartCalcProfileSet.LoadShared());
            ShipComponentAttributeScaleLogic.ComputeScaleFactors(
                attrs,
                rates,
                out float cockpitScale,
                out float wingScale,
                out float weaponScale,
                out float engineScale,
                out float thrusterScale,
                out float tailScale,
                out float partScale);

            float tierScale = BodyCollisionMath.GetShipTierScale(shipLevel);
            return stats.ComputeComponentMassWithUpgradeScale(
                cockpitScale,
                wingScale,
                weaponScale,
                engineScale,
                thrusterScale,
                tailScale,
                partScale,
                tierScale);
        }
    }
}
