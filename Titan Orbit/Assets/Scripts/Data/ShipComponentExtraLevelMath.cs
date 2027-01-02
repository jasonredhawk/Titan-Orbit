using System;
using System.Collections.Generic;
using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// Plain ability-purchase counts for Extra Level evaluation (no ECS dependency).
    /// Mirrors <c>ShipAttributeUpgradeState</c> field order used by the bottom HUD.
    /// </summary>
    public struct ShipAbilityLevelCounts
    {
        /// <summary>Fire Power ability purchases.</summary>
        public int FirePower;
        /// <summary>Bullet Speed ability purchases.</summary>
        public int BulletSpeed;
        /// <summary>Health Cap ability purchases.</summary>
        public int MaxHealth;
        /// <summary>Health Regen ability purchases.</summary>
        public int HealthRegen;
        /// <summary>Energy Capacity ability purchases.</summary>
        public int EnergyCapacity;
        /// <summary>Energy Regen ability purchases.</summary>
        public int EnergyRegen;
        /// <summary>Move Speed ability purchases (engine Move + thruster Accel + OVERDRIVE drain).</summary>
        public int MovementSpeed;
        /// <summary>Turn / Rotation Speed ability purchases.</summary>
        public int RotationSpeed;
        /// <summary>Gem Cap ability purchases.</summary>
        public int GemCapacity;
        /// <summary>Troop Cap ability purchases.</summary>
        public int PeopleCapacity;

        /// <summary>All abilities maxed to <paramref name="shipLevel"/> (preview / power-score ceiling).</summary>
        public static ShipAbilityLevelCounts Maxed(int shipLevel)
        {
            int n = Mathf.Max(0, shipLevel);
            return new ShipAbilityLevelCounts
            {
                FirePower = n,
                BulletSpeed = n,
                MaxHealth = n,
                HealthRegen = n,
                EnergyCapacity = n,
                EnergyRegen = n,
                MovementSpeed = n,
                RotationSpeed = n,
                GemCapacity = n,
                PeopleCapacity = n,
            };
        }
    }

    /// <summary>
    /// Unified Extra Level ship-stat formula for Titan Orbit.
    /// <para>
    /// [TITAN-ORBIT] Replaces Extra Stack Weight, family <c>shipLevelStatGrowthFraction</c> % tier growth,
    /// and bottom-HUD ×1.1 ability multipliers.
    /// </para>
    /// <para>
    /// Each part uses <b>its own</b> PerExtraLevel — an engine’s move PerExtra is not
    /// reused for a thruster. Only the <b>primary</b> part in a non-weapon pool contributes
    /// Base. Extra parts add <c>their PerExtra × levels</c> (no extra Bases).
    /// </para>
    /// <para>
    /// Non-weapons:
    /// <c>PrimaryBase + Σ (part.PerExtra × (shipLevel + abilityLevel))</c>
    /// Buying a second cockpit / engine / wing raises the total by that part’s PerExtra
    /// steps, not by copying another Base into the hull. A second engine adds Move
    /// PerExtra; a second thruster adds Accel PerExtra.
    /// </para>
    /// <para>
    /// Turn is one hull-wide Base, not one Base per pool. With no purchased part
    /// that authors turn, the hull part with the highest <c>turnSpeed</c> keeps
    /// that Base. A purchase that authors turn takes the Base even when it is
    /// lower than the hull, and the best purchase wins when several were bought.
    /// Every other part adds only its <c>turnSpeedPerExtraLevel</c> × levels.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Callers pass Base / PerExtra already multiplied by prefab starting
    /// <c>localScale</c> (<see cref="ShipComponentAbilityStatsMath.ScaleStatsByTransform"/>).
    /// A Cockpit at scale 3 is <c>3 ×</c> catalog Health, Gems, Troops, and Ramming.
    /// An engine or thruster at scale 2 is <c>2 ×</c> Move and Acceleration. Turn
    /// uses that same average. Weapon bullet speed and bullet range stay the
    /// catalog values at every barrel size. A weapon at uniform scale 2 is
    /// <c>4 ×</c> fire power and <c>¼ ×</c> fire rate (XY average raised to itself,
    /// and 1/Z raised to that same average).
    /// Ability details cards show that multiply as its own formula step. Moon-store extras stay at ×1.
    /// </para>
    /// <para>
    /// Weapons (each barrel, same Extra Level — no component-count term):
    /// <c>Base + PerExtraLevel × (shipLevel + abilityLevel)</c>
    /// Live mounts each use their own Base / PerExtra.
    /// </para>
    /// <para>
    /// Weapon bullet speed is ability-only (no ship level, no N):
    /// <c>Base + PerExtraLevel × abilityLevel</c>
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Ramming has no own bottom-HUD slot. Fire Power purchases are the
    /// stand-in (same mapping as cockpit mesh grow in <c>ShipComponentAttributeScaleLogic</c>):
    /// <c>Base + PerExtraLevel × (shipLevel + FirePower)</c>.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Store-bought parts do not grow. A row marked with
    /// <see cref="ShipComponentAbilityStats.LockedAt"/> uses the level it was bought at in
    /// place of <c>shipLevel + abilityLevel</c>, so it keeps the stats its card showed.
    /// </para>
    /// </summary>
    public static class ShipComponentExtraLevelMath
    {
        /// <summary>
        /// Evaluates one scalar with the Extra Level formula.
        /// </summary>
        /// <param name="baseValue">This part’s Base for the field (already × prefab start scale when scanned from a chassis).</param>
        /// <param name="perExtraLevel">This part’s own Per Extra Level step (same start-scale multiply as <paramref name="baseValue"/>). Engines and thrusters must pass different values.</param>
        /// <param name="shipLevel">Chassis tier (1-based).</param>
        /// <param name="abilityLevel">Bottom-HUD purchases for the matching ability (0 if none).</param>
        /// <param name="componentCount">Unused for Extra Level steps (each part is evaluated alone). Pass 0 to force a zero result.</param>
        /// <param name="includeExtraComponentLevels">
        /// Kept for older call sites. Extra parts are separate Evaluate calls with
        /// <paramref name="includeBase"/> false.
        /// </param>
        /// <param name="includeBase">
        /// True for the pool primary (and every weapon barrel). False for stacked extras —
        /// they contribute PerExtra × levels only.
        /// </param>
        public static float Evaluate(
            float baseValue,
            float perExtraLevel,
            int shipLevel,
            int abilityLevel,
            int componentCount,
            bool includeExtraComponentLevels,
            bool includeBase = true)
        {
            _ = includeExtraComponentLevels;

            // Empty pool / missing part — do not invent a Base from nowhere.
            if (componentCount <= 0)
                return 0f;

            // --- Full ship tier + ability purchases (level 1 still applies 1× PerExtra) ---
            int levels = Mathf.Max(0, shipLevel) + Mathf.Max(0, abilityLevel);
            float usedBase = includeBase ? baseValue : 0f;
            return usedBase + perExtraLevel * levels;
        }

        /// <summary>
        /// Extra Level multiplier steps for one non-weapon part:
        /// <c>shipLevel + abilityLevel</c>.
        /// <paramref name="componentCount"/> is ignored (kept so older call sites compile).
        /// Each extra part is evaluated on its own PerExtra instead of adding <c>(N−1)</c>
        /// of the primary’s PerExtra.
        /// </summary>
        public static int CountExtraLevels(int shipLevel, int abilityLevel, int componentCount)
        {
            _ = componentCount;
            return Mathf.Max(0, shipLevel) + Mathf.Max(0, abilityLevel);
        }

        /// <summary>
        /// Weapon Extra Level steps (no component stack): <c>shipLevel + abilityLevel</c>.
        /// </summary>
        public static int CountWeaponExtraLevels(int shipLevel, int abilityLevel) =>
            Mathf.Max(0, shipLevel) + Mathf.Max(0, abilityLevel);

        /// <summary>
        /// Weapon bullet speed steps — ability purchases only (no ship level, no N).
        /// </summary>
        public static int CountWeaponBulletSpeedExtraLevels(int abilityLevel) =>
            Mathf.Max(0, abilityLevel);

        /// <summary>
        /// The single part whose turn Base is allowed on the ship.
        /// With no purchased part that authors turn, the highest hull <c>turnSpeed</c> wins.
        /// Hull and purchased parts compete together. The highest turn Base wins.
        /// A tie goes to the higher <c>turnSpeedPerExtraLevel</c>, then the earlier
        /// list index. A purchase wins only when its base is actually higher.
        /// Parts with no turn Base (only PerExtra) are never chosen. Everyone else
        /// still adds turn PerExtra.
        /// </summary>
        /// <param name="storeExtraStartIndex">
        /// Kept so callers can still pass the hull/extra split. Turn ownership no longer depends on it.
        /// </param>
        /// <returns>Index into <paramref name="perComponentStats"/>, or -1 when no part authored a turn Base.</returns>
        public static int PickBestTurnBaseIndex(
            IReadOnlyList<string> componentIds,
            IReadOnlyList<ShipComponentAbilityStats> perComponentStats,
            int storeExtraStartIndex = int.MaxValue)
        {
            if (componentIds == null || perComponentStats == null)
                return -1;

            // The hull/extra split no longer gates who may own turn Base.
            _ = storeExtraStartIndex;
            int count = Mathf.Min(componentIds.Count, perComponentStats.Count);
            int best = -1;
            float bestBase = 0f;
            float bestPer = float.NegativeInfinity;
            for (int i = 0; i < count; i++)
            {
                string id = componentIds[i];
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                if (ShipFamilyPartCalcProfileSet.IsCosmeticPartName(id))
                    continue;

                float b = perComponentStats[i].turnSpeed;
                if (b <= 0.0001f)
                    continue;

                float per = perComponentStats[i].turnSpeedPerExtraLevel;
                bool higherBase = best < 0 || b > bestBase + 0.0001f;
                bool sameBaseBetterPer = best >= 0
                    && Mathf.Abs(b - bestBase) <= 0.0001f
                    && per > bestPer;
                if (higherBase || sameBaseBetterPer)
                {
                    best = i;
                    bestBase = b;
                    bestPer = per;
                }
            }

            return best;
        }

        /// <summary>
        /// Highest fleet-adjusted turn Base across hull and gear.
        /// A tie keeps the earlier part.
        /// </summary>
        public static int PickBestTurnBaseIndex(
            IReadOnlyList<string> componentIds,
            IReadOnlyList<ShipComponentAbilityStats> perComponentStats,
            int storeExtraStartIndex,
            IReadOnlyList<ShipFamilySpecialBonuses> perComponentFleet)
        {
            int unbuffed = PickBestTurnBaseIndex(
                componentIds, perComponentStats, storeExtraStartIndex);
            if (perComponentFleet == null || unbuffed < 0 || perComponentStats == null
                || componentIds == null)
                return unbuffed;
            if (unbuffed >= perComponentStats.Count)
                return unbuffed;

            _ = storeExtraStartIndex;
            int best = unbuffed;
            float bestValue = TurnBaseWithFleet(unbuffed, perComponentStats, perComponentFleet);
            int count = Mathf.Min(componentIds.Count, perComponentStats.Count);
            for (int i = 0; i < count; i++)
            {
                string id = componentIds[i];
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                if (ShipFamilyPartCalcProfileSet.IsCosmeticPartName(id))
                    continue;
                if (perComponentStats[i].turnSpeed <= 0.0001f)
                    continue;

                float buffed = TurnBaseWithFleet(i, perComponentStats, perComponentFleet);
                if (buffed > bestValue + 0.0001f)
                {
                    bestValue = buffed;
                    best = i;
                }
            }

            return best;
        }

        /// <summary>Authored turn Base after this row's fleet roll.</summary>
        static float TurnBaseWithFleet(
            int index,
            IReadOnlyList<ShipComponentAbilityStats> perComponentStats,
            IReadOnlyList<ShipFamilySpecialBonuses> perComponentFleet)
        {
            if (perComponentFleet != null
                && index >= 0
                && index < perComponentFleet.Count
                && !perComponentFleet[index].IsIdentity)
            {
                return perComponentFleet[index].Apply(perComponentStats[index]).turnSpeed;
            }

            return perComponentStats[index].turnSpeed;
        }

        /// <summary>
        /// Weapon bullet speed: <c>Base + PerExtraLevel × abilityLevel</c>.
        /// </summary>
        public static float EvaluateWeaponBulletSpeed(
            float baseValue,
            float perExtraLevel,
            int abilityLevel) =>
            baseValue + perExtraLevel * Mathf.Max(0, abilityLevel);

        /// <summary>
        /// Evaluates every field on one part (or a leftover single-block fallback).
        /// Pass <paramref name="includeBase"/> false for stacked extras — PerExtra still scales,
        /// Base stays 0 so a second engine does not double Move Base.
        /// <c>*PerExtraLevel</c> fields are copied through unchanged (tooltips / next-buy steps).
        /// A bought part ignores <paramref name="shipLevel"/> and <paramref name="attrs"/>, uses
        /// its purchase level, and returns 0 steps because the next upgrade adds nothing to it.
        /// </summary>
        public static ShipComponentAbilityStats EvaluatePool(
            in ShipComponentAbilityStats primary,
            int componentCount,
            int shipLevel,
            in ShipAbilityLevelCounts attrs,
            bool isWeaponPool,
            bool includeBase = true)
        {
            if (primary.IsLocked)
            {
                ShipComponentAbilityStats atPurchase = primary;
                atPurchase.lockedLevel = 0;
                var noAbilities = default(ShipAbilityLevelCounts);
                return EvaluatePool(
                    in atPurchase, componentCount, primary.lockedLevel, in noAbilities,
                    isWeaponPool, includeBase).WithoutExtraLevelSteps();
            }

            int n = Mathf.Max(0, componentCount);
            // [TITAN-ORBIT] Weapons ignore N — each barrel uses ship+ability only on its own Base.
            bool stackExtras = !isWeaponPool;
            float usedBase(float v) => includeBase ? v : 0f;

            // --- Bullet speed ---
            // [TITAN-ORBIT] Weapon bullet speed grows only with Bullet Speed ability purchases.
            float bulletSpeedValue = isWeaponPool
                ? EvaluateWeaponBulletSpeed(
                    usedBase(primary.bulletSpeed), primary.bulletSpeedPerExtraLevel, attrs.BulletSpeed)
                : Evaluate(
                    usedBase(primary.bulletSpeed), primary.bulletSpeedPerExtraLevel,
                    shipLevel, attrs.BulletSpeed, n, includeExtraComponentLevels: stackExtras,
                    includeBase: true);

            return new ShipComponentAbilityStats
            {
                firePower = Evaluate(
                    usedBase(primary.firePower), primary.firePowerPerExtraLevel,
                    shipLevel, attrs.FirePower, n, includeExtraComponentLevels: stackExtras),
                firePowerPerExtraLevel = primary.firePowerPerExtraLevel,

                bulletSpeed = bulletSpeedValue,
                bulletSpeedPerExtraLevel = primary.bulletSpeedPerExtraLevel,

                // [TITAN-ORBIT] No bottom-HUD Bullet Range ability — abilityLevel stays 0.
                bulletRange = Evaluate(
                    usedBase(primary.bulletRange), primary.bulletRangePerExtraLevel,
                    shipLevel, 0, n, includeExtraComponentLevels: stackExtras),
                bulletRangePerExtraLevel = primary.bulletRangePerExtraLevel,

                // [TITAN-ORBIT] No Fire Rate ability — ship/component levels only.
                fireRate = Evaluate(
                    usedBase(primary.fireRate), primary.fireRatePerExtraLevel,
                    shipLevel, 0, n, includeExtraComponentLevels: stackExtras),
                fireRatePerExtraLevel = primary.fireRatePerExtraLevel,

                // [TITAN-ORBIT] No Ramming chip — Fire Power ability is the stand-in.
                // Buying Fire Power must raise hull ram the same way it raises gun damage.
                rammingPower = Evaluate(
                    usedBase(primary.rammingPower), primary.rammingPowerPerExtraLevel,
                    shipLevel, attrs.FirePower, n, includeExtraComponentLevels: stackExtras),
                rammingPowerPerExtraLevel = primary.rammingPowerPerExtraLevel,

                healthCap = Evaluate(
                    usedBase(primary.healthCap), primary.healthCapPerExtraLevel,
                    shipLevel, attrs.MaxHealth, n, includeExtraComponentLevels: stackExtras),
                healthCapPerExtraLevel = primary.healthCapPerExtraLevel,

                healthRegen = Evaluate(
                    usedBase(primary.healthRegen), primary.healthRegenPerExtraLevel,
                    shipLevel, attrs.HealthRegen, n, includeExtraComponentLevels: stackExtras),
                healthRegenPerExtraLevel = primary.healthRegenPerExtraLevel,

                energyCap = Evaluate(
                    usedBase(primary.energyCap), primary.energyCapPerExtraLevel,
                    shipLevel, attrs.EnergyCapacity, n, includeExtraComponentLevels: stackExtras),
                energyCapPerExtraLevel = primary.energyCapPerExtraLevel,

                energyRegen = Evaluate(
                    usedBase(primary.energyRegen), primary.energyRegenPerExtraLevel,
                    shipLevel, attrs.EnergyRegen, n, includeExtraComponentLevels: stackExtras),
                energyRegenPerExtraLevel = primary.energyRegenPerExtraLevel,

                moveSpeed = Evaluate(
                    usedBase(primary.moveSpeed), primary.moveSpeedPerExtraLevel,
                    shipLevel, attrs.MovementSpeed, n, includeExtraComponentLevels: stackExtras),
                moveSpeedPerExtraLevel = primary.moveSpeedPerExtraLevel,

                accelerationCap = Evaluate(
                    usedBase(primary.accelerationCap), primary.accelerationCapPerExtraLevel,
                    shipLevel, attrs.MovementSpeed, n, includeExtraComponentLevels: stackExtras),
                accelerationCapPerExtraLevel = primary.accelerationCapPerExtraLevel,

                extraSpeedPercent = Evaluate(
                    usedBase(primary.extraSpeedPercent), primary.extraSpeedPercentPerExtraLevel,
                    shipLevel, attrs.MovementSpeed, n, includeExtraComponentLevels: stackExtras),
                extraSpeedPercentPerExtraLevel = primary.extraSpeedPercentPerExtraLevel,

                extraSpeedEnergyDrain = Evaluate(
                    usedBase(primary.extraSpeedEnergyDrain), primary.extraSpeedEnergyDrainPerExtraLevel,
                    shipLevel, attrs.MovementSpeed, n, includeExtraComponentLevels: stackExtras),
                extraSpeedEnergyDrainPerExtraLevel = primary.extraSpeedEnergyDrainPerExtraLevel,

                turnSpeed = Evaluate(
                    usedBase(primary.turnSpeed), primary.turnSpeedPerExtraLevel,
                    shipLevel, attrs.RotationSpeed, n, includeExtraComponentLevels: stackExtras),
                turnSpeedPerExtraLevel = primary.turnSpeedPerExtraLevel,

                maxGems = Evaluate(
                    usedBase(primary.maxGems), primary.maxGemsPerExtraLevel,
                    shipLevel, attrs.GemCapacity, n, includeExtraComponentLevels: stackExtras),
                maxGemsPerExtraLevel = primary.maxGemsPerExtraLevel,

                tractorBeamDistance = Evaluate(
                    usedBase(primary.tractorBeamDistance), primary.tractorBeamDistancePerExtraLevel,
                    shipLevel, 0, n, includeExtraComponentLevels: stackExtras),
                tractorBeamDistancePerExtraLevel = primary.tractorBeamDistancePerExtraLevel,

                tractorBeamPower = Evaluate(
                    usedBase(primary.tractorBeamPower), primary.tractorBeamPowerPerExtraLevel,
                    shipLevel, 0, n, includeExtraComponentLevels: stackExtras),
                tractorBeamPowerPerExtraLevel = primary.tractorBeamPowerPerExtraLevel,

                maxPeople = Evaluate(
                    usedBase(primary.maxPeople), primary.maxPeoplePerExtraLevel,
                    shipLevel, attrs.PeopleCapacity, n, includeExtraComponentLevels: stackExtras),
                maxPeoplePerExtraLevel = primary.maxPeoplePerExtraLevel,
            };
        }

        /// <summary>
        /// Extra-Levels every matched part with <b>that part’s</b> PerExtra, then sums.
        /// Non-weapon pools keep <b>only the primary Base</b>. The hull part owns it
        /// until the player buys that type; the best purchase then owns it even when
        /// the number is lower. Extras add PerExtra × levels.
        /// Turn ignores pool primaries: only <see cref="PickBestTurnBaseIndex"/> keeps a Base.
        /// A purchase that authors turn owns that Base even when it is lower than the hull.
        /// Among purchases the highest turn wins. Weaker turn parts add PerExtra only.
        /// Chassis weapons keep each barrel’s Base (they fire on their own).
        /// A moon-store weapon adds its whole fire power (Base + PerExtra × levels) to the
        /// hull total but no cadence: it is not another barrel. The live guns share that
        /// fire power (<see cref="ShipWeaponDpsMath.GearShareMultiplier"/>).
        /// <para>
        /// [TITAN-ORBIT] Move Speed is engines only (primary Engine Move Base + each
        /// engine’s PerExtra × levels). Acceleration is thrusters only. A CosmicShark
        /// thruster does not inherit an AstroEagle engine’s Move PerExtra. Thruster-only
        /// hulls fall back so thrusters still own Move; engine-only hulls fall back so
        /// engines still own Accel.
        /// </para>
        /// Weapon projectile speed / range stay <b>max</b> across barrels (one travel speed,
        /// not N× guns). OVERDRIVE percent is also max (AddInPlace already does this).
        /// Live shot damage still comes from per-mount apply after this hull block.
        /// </summary>
        /// <param name="storeExtraStartIndex">
        /// First moon-store extra index. A purchase of a non-weapon type owns that
        /// pool’s Base even when it is lower than the hull. <see cref="int.MaxValue"/>
        /// when the hull has no store gear.
        /// </param>
        /// <param name="perComponentFleet">
        /// One fleet roll per part, parallel to <paramref name="perComponentStats"/>.
        /// Null keeps every part unscaled (callers that still multiply the sum).
        /// Among the parts allowed to own Base, the highest fleet-adjusted score wins.
        /// A weaker purchase still beats the hull. Weapon barrels ignore this for
        /// Base — each chassis gun keeps its own.
        /// </param>
        public static ShipComponentAbilityStats AggregateAndEvaluate(
            IReadOnlyList<string> componentIds,
            IReadOnlyList<ShipComponentAbilityStats> perComponentStats,
            int shipLevel,
            in ShipAbilityLevelCounts attrs,
            int storeExtraStartIndex = int.MaxValue,
            IReadOnlyList<ShipFamilySpecialBonuses> perComponentFleet = null)
        {
            var total = default(ShipComponentAbilityStats);
            if (componentIds == null || perComponentStats == null)
                return total;

            int count = Mathf.Min(componentIds.Count, perComponentStats.Count);
            if (count <= 0)
                return total;

            // --- Role split: engines own Move, thrusters own Accel (with single-role fallbacks) ---
            ShipPropulsionAggregation.ClassifyPropulsionRoles(
                componentIds, out bool hasEngines, out bool hasThrusters);

            // --- Group by stack pool so we know which part owns Base ---
            var groups = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                string id = componentIds[i];
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                if (ShipFamilyPartCalcProfileSet.IsCosmeticPartName(id))
                    continue;

                string key = ShipComponentStackAggregation.ResolveStackPoolKey(id);
                if (!groups.TryGetValue(key, out List<int> list))
                {
                    list = new List<int>(4);
                    groups[key] = list;
                }

                list.Add(i);
            }

            // One turn Base. A purchase that authors turn owns it, even below the hull.
            int bestTurnIndex = PickBestTurnBaseIndex(
                componentIds, perComponentStats, storeExtraStartIndex, perComponentFleet);

            // Weapon travel is one hull value (fastest barrel), not a sum of every gun.
            float maxWeaponBulletSpeed = 0f;
            float maxWeaponBulletSpeedPer = 0f;
            float maxWeaponBulletRange = 0f;
            float maxWeaponBulletRangePer = 0f;
            bool anyWeapon = false;

            foreach (KeyValuePair<string, List<int>> pair in groups)
            {
                bool weapon = ShipComponentStackAggregation.IsWeaponPoolKey(pair.Key);
                // Guns keep every barrel's Base. Fleet does not reshuffle firepower primaries.
                int primaryLocal = weapon
                    ? ShipComponentStackAggregation.PickPrimaryLocalIndex(
                        pair.Key, pair.Value, perComponentStats, storeExtraStartIndex)
                    : ShipComponentStackAggregation.PickPrimaryLocalIndex(
                        pair.Key, pair.Value, perComponentStats, storeExtraStartIndex, perComponentFleet);

                for (int m = 0; m < pair.Value.Count; m++)
                {
                    int gi = pair.Value[m];
                    // Weapons keep every barrel’s Base. Stacked extras do not.
                    bool includeBase = weapon || m == primaryLocal;
                    ShipComponentAbilityStats evaluated = EvaluatePool(
                        perComponentStats[gi],
                        componentCount: 1,
                        shipLevel,
                        in attrs,
                        isWeaponPool: weapon,
                        includeBase: includeBase);
                    evaluated = ShipPropulsionAggregation.MaskAbilityStatsForRole(
                        componentIds[gi], evaluated, hasEngines, hasThrusters);

                    // Pool primaries each kept their own turn Base. Replace that with
                    // the one best part's Base; everyone else keeps PerExtra × levels.
                    ShipComponentAbilityStats rawTurn = perComponentStats[gi];
                    evaluated.turnSpeed = Evaluate(
                        rawTurn.turnSpeed,
                        rawTurn.turnSpeedPerExtraLevel,
                        rawTurn.ResolveShipLevel(shipLevel),
                        rawTurn.ResolveAbilityLevel(attrs.RotationSpeed),
                        componentCount: 1,
                        includeExtraComponentLevels: true,
                        includeBase: gi == bestTurnIndex);
                    evaluated.turnSpeedPerExtraLevel = rawTurn.IsLocked ? 0f : rawTurn.turnSpeedPerExtraLevel;

                    // This part's fleet only. Chassis rows carry the hull roll.
                    // Store rows carry the moon they were bought at.
                    if (perComponentFleet != null && gi < perComponentFleet.Count)
                    {
                        ShipFamilySpecialBonuses partFleet = perComponentFleet[gi];
                        if (!partFleet.IsIdentity)
                            evaluated = partFleet.Apply(evaluated);
                    }

                    if (weapon)
                    {
                        anyWeapon = true;
                        maxWeaponBulletSpeed = Mathf.Max(maxWeaponBulletSpeed, evaluated.bulletSpeed);
                        maxWeaponBulletSpeedPer = Mathf.Max(
                            maxWeaponBulletSpeedPer, evaluated.bulletSpeedPerExtraLevel);
                        maxWeaponBulletRange = Mathf.Max(maxWeaponBulletRange, evaluated.bulletRange);
                        maxWeaponBulletRangePer = Mathf.Max(
                            maxWeaponBulletRangePer, evaluated.bulletRangePerExtraLevel);
                        evaluated.bulletSpeed = 0f;
                        evaluated.bulletSpeedPerExtraLevel = 0f;
                        evaluated.bulletRange = 0f;
                        evaluated.bulletRangePerExtraLevel = 0f;

                        // A bought gun never fires, so it adds no cadence. Its fire power
                        // stays in the hull total: the chassis barrels share it.
                        if (gi >= storeExtraStartIndex)
                        {
                            evaluated.fireRate = 0f;
                            evaluated.fireRatePerExtraLevel = 0f;
                        }
                    }

                    total.AddInPlace(evaluated);
                }
            }

            if (anyWeapon)
            {
                total.bulletSpeed += maxWeaponBulletSpeed;
                total.bulletSpeedPerExtraLevel += maxWeaponBulletSpeedPer;
                total.bulletRange += maxWeaponBulletRange;
                total.bulletRangePerExtraLevel += maxWeaponBulletRangePer;
            }

            return total;
        }

        /// <summary>
        /// Same as <see cref="AggregateAndEvaluate"/> with all ability purchases at zero.
        /// </summary>
        public static ShipComponentAbilityStats AggregateAndEvaluate(
            IReadOnlyList<string> componentIds,
            IReadOnlyList<ShipComponentAbilityStats> perComponentStats,
            int shipLevel,
            int storeExtraStartIndex = int.MaxValue)
        {
            var attrs = default(ShipAbilityLevelCounts);
            return AggregateAndEvaluate(
                componentIds, perComponentStats, shipLevel, in attrs, storeExtraStartIndex);
        }

        /// <summary>
        /// Stats below this do not count as something the part already had, so they
        /// cannot turn a small gain into a huge percentage.
        /// </summary>
        const float AddedFractionMinBaseline = 0.0001f;

        /// <summary>
        /// How much a set of purchased parts adds to one part type, as a fraction
        /// (0.25 = 25% more). Each stat the type already has gives its own percentage,
        /// and those percentages are averaged, so a 100-point health stat does not
        /// drown out a 3-point ramming stat.
        /// <para>
        /// [TITAN-ORBIT] A purchase whose mesh replaced the hull part is the new starting
        /// point, not growth: the ship already shows that part at its own size. Only the
        /// purchases stacked on top of it add to the fraction.
        /// </para>
        /// <para>
        /// Both sides use the live stacking rules: the best part owns Base and every
        /// other part adds PerExtra × level (ship level for hull parts, purchase level for
        /// bought ones). Bottom-HUD ability purchases are left
        /// out so upgrading an ability does not change the size gear gave the part.
        /// </para>
        /// </summary>
        /// <param name="componentIds">Whole hull part list, store rows last.</param>
        /// <param name="perComponentStats">Parallel raw stats.</param>
        /// <param name="shipLevel">Live ship level.</param>
        /// <param name="storeExtraStartIndex">First store row. Rows before it are the hull.</param>
        /// <param name="perComponentFleet">Parallel fleet rolls, or null for 1×.</param>
        /// <param name="isMember">True for each index that belongs to the part type being measured.</param>
        /// <param name="isSwappedIn">True for a store row whose mesh took the hull part's place.</param>
        /// <returns>
        /// Average added fraction. 0 when the hull has no part of this type, or when nothing
        /// was bought beyond the swapped-in part.
        /// </returns>
        public static float AverageAddedFraction(
            IReadOnlyList<string> componentIds,
            IReadOnlyList<ShipComponentAbilityStats> perComponentStats,
            int shipLevel,
            int storeExtraStartIndex,
            IReadOnlyList<ShipFamilySpecialBonuses> perComponentFleet,
            Func<int, bool> isMember,
            Func<int, bool> isSwappedIn)
        {
            if (componentIds == null || perComponentStats == null || isMember == null || isSwappedIn == null)
                return 0f;

            int count = Mathf.Min(componentIds.Count, perComponentStats.Count);
            if (storeExtraStartIndex >= count)
                return 0f;

            // Move / Accel ownership depends on the whole hull. Decide it here, because an
            // engine measured on its own would otherwise also be credited with Accel.
            ShipPropulsionAggregation.ClassifyPropulsionRoles(
                componentIds, out bool hasEngines, out bool hasThrusters);

            var ids = new List<string>(8);
            var stats = new List<ShipComponentAbilityStats>(8);
            var fleets = new List<ShipFamilySpecialBonuses>(8);
            void AddRow(int i)
            {
                ids.Add(componentIds[i]);
                stats.Add(ShipPropulsionAggregation.MaskAbilityStatsForRole(
                    componentIds[i], perComponentStats[i], hasEngines, hasThrusters));
                fleets.Add(perComponentFleet != null && i < perComponentFleet.Count
                    ? perComponentFleet[i]
                    : ShipFamilySpecialBonuses.Identity);
            }

            // --- What counts as 1x: the hull parts, plus a purchase that replaced their mesh ---
            for (int i = 0; i < storeExtraStartIndex; i++)
            {
                if (isMember(i))
                    AddRow(i);
            }

            int hullCount = ids.Count;
            for (int i = storeExtraStartIndex; i < count; i++)
            {
                if (isMember(i) && isSwappedIn(i))
                    AddRow(i);
            }

            // --- What makes it grow: every other purchase of this type ---
            int startCount = ids.Count;
            for (int i = storeExtraStartIndex; i < count; i++)
            {
                if (isMember(i) && !isSwappedIn(i))
                    AddRow(i);
            }

            if (hullCount == 0 || startCount == ids.Count)
                return 0f;

            var noAbilities = default(ShipAbilityLevelCounts);
            ShipComponentAbilityStats before = AggregateAndEvaluate(
                ids.GetRange(0, startCount),
                stats.GetRange(0, startCount),
                shipLevel,
                in noAbilities,
                hullCount,
                fleets.GetRange(0, startCount));
            ShipComponentAbilityStats after = AggregateAndEvaluate(
                ids, stats, shipLevel, in noAbilities, hullCount, fleets);
            return AverageAddedFraction(in before, in after);
        }

        /// <summary>
        /// Average of <c>(after − before) / before</c> over every stat present in
        /// <paramref name="before"/>. OVERDRIVE energy drain is a cost, not value, so it is skipped.
        /// </summary>
        public static float AverageAddedFraction(
            in ShipComponentAbilityStats before,
            in ShipComponentAbilityStats after)
        {
            float sum = 0f;
            int n = 0;
            AccumulateAdded(before.firePower, after.firePower, ref sum, ref n);
            AccumulateAdded(before.fireRate, after.fireRate, ref sum, ref n);
            AccumulateAdded(before.bulletSpeed, after.bulletSpeed, ref sum, ref n);
            AccumulateAdded(before.bulletRange, after.bulletRange, ref sum, ref n);
            AccumulateAdded(before.rammingPower, after.rammingPower, ref sum, ref n);
            AccumulateAdded(before.healthCap, after.healthCap, ref sum, ref n);
            AccumulateAdded(before.healthRegen, after.healthRegen, ref sum, ref n);
            AccumulateAdded(before.energyCap, after.energyCap, ref sum, ref n);
            AccumulateAdded(before.energyRegen, after.energyRegen, ref sum, ref n);
            AccumulateAdded(before.moveSpeed, after.moveSpeed, ref sum, ref n);
            AccumulateAdded(before.accelerationCap, after.accelerationCap, ref sum, ref n);
            AccumulateAdded(before.extraSpeedPercent, after.extraSpeedPercent, ref sum, ref n);
            AccumulateAdded(before.turnSpeed, after.turnSpeed, ref sum, ref n);
            AccumulateAdded(before.maxGems, after.maxGems, ref sum, ref n);
            AccumulateAdded(before.maxPeople, after.maxPeople, ref sum, ref n);
            AccumulateAdded(before.tractorBeamDistance, after.tractorBeamDistance, ref sum, ref n);
            AccumulateAdded(before.tractorBeamPower, after.tractorBeamPower, ref sum, ref n);
            return n > 0 ? sum / n : 0f;
        }

        static void AccumulateAdded(float before, float after, ref float sum, ref int n)
        {
            if (before <= AddedFractionMinBaseline)
                return;
            sum += (after - before) / before;
            n++;
        }

        /// <summary>
        /// Applies cargo mobility penalties after Extra Level evaluation (move / accel / turn only).
        /// </summary>
        public static ShipComponentAbilityStats ApplyMobilityPenalties(
            in ShipComponentAbilityStats stats,
            int shipLevel)
        {
            int perLvl = Mathf.Max(0, shipLevel - 1);
            ShipCargoMobilitySettings mobility = ShipCargoMobilitySettingsCache.ResolveOrDefault();
            var result = stats;
            result.moveSpeed = ShipPropulsionAggregation.ApplyShipLevelMobilityScale(
                stats.moveSpeed, perLvl, mobility.levelMaxSpeedPenaltyFractionPerLevel);
            result.accelerationCap = ShipPropulsionAggregation.ApplyShipLevelMobilityScale(
                stats.accelerationCap, perLvl, mobility.levelAccelPenaltyFractionPerLevel);
            result.turnSpeed = ShipPropulsionAggregation.ApplyShipLevelMobilityScale(
                stats.turnSpeed, perLvl, mobility.levelTurnPenaltyFractionPerLevel);
            return result;
        }
    }
}
