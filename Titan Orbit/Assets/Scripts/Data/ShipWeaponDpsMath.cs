using System.Collections.Generic;
using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// All-gun sustained DPS and energy-sustain scoring for Titan Orbit.
    /// <para>
    /// Extra Level pools keep only the <b>primary</b> weapon for hull averages (HUD
    /// /hit, Extra Level <c>(N−1)</c> does not apply to guns). Combat still fires
    /// every chassis mount. Power bars, STATS chips, and upgrade-tree sort need the
    /// <b>sum of those barrels</b>: each one Extra-Levels on its own Base, then
    /// <c>firePower × fireRate</c>, then add. A 4-gun hull is four products, not
    /// one primary product.
    /// </para>
    /// <para>
    /// A moon-store weapon is not a fifth barrel. It unlocks a bullet type, and its
    /// fire power is shared out over the barrels already on the hull in proportion to
    /// how hard each one hits. +8 on guns of 8, 8, and 16 makes 10, 10, and 20. In
    /// other words every barrel is multiplied by the same
    /// <see cref="GearShareMultiplier"/>. Its fire rate is not added. Live barrels and
    /// every HUD number use these helpers, so they cannot drift apart.
    /// </para>
    /// <para>
    /// Combat spends <c>firePower</c> energy per shot, so all-gun DPS is also
    /// energy drain per second. A fat battery or fast regen lets a ship hold
    /// that output longer — upgrade-tree power score uses that sustain, not
    /// peak DPS alone. Paired with <see cref="ShipFamilyPowerScoreBreakdown"/>
    /// and <see cref="ShipComponentExtraLevelMath"/>.
    /// </para>
    /// </summary>
    public static class ShipWeaponDpsMath
    {
        /// <summary>
        /// Reference fight length for sustain scoring (seconds). Long enough to
        /// empty a typical weapon battery, short enough that burst still matters.
        /// </summary>
        public const float PowerScoreReferenceFightSeconds = 8f;

        /// <summary>
        /// Sum of every chassis barrel's Extra-Leveled <c>firePower × fireRate</c>.
        /// Non-weapons and cosmetic names are skipped. Each gun uses ship + Fire
        /// Power ability only (no component-count term).
        /// Moon-store rows at or after <paramref name="storeExtraStartIndex"/> are not
        /// barrels. Their fire power is shared over the chassis guns, which raises every
        /// gun by the same <see cref="GearShareMultiplier"/>.
        /// </summary>
        /// <param name="componentIds">Scale-adjusted part ids (prefab scan order, then store extras).</param>
        /// <param name="perComponentStats">Matching Base / PerExtra at starting scale.</param>
        /// <param name="shipLevel">Chassis tier (1-based).</param>
        /// <param name="attrs">HUD ability purchases (Fire Power steps each gun).</param>
        /// <param name="storeExtraStartIndex">
        /// First moon-store row. <see cref="int.MaxValue"/> when the list is chassis-only.
        /// </param>
        /// <param name="perComponentFleet">
        /// One fleet roll per row: the hull's roll for chassis guns, the purchase moon's
        /// for bought ones. When this is given the result is final — do not also call
        /// <see cref="ApplyFamilyOffenseMuls"/>. Null leaves every row at 1×.
        /// </param>
        /// <returns>All-gun DPS. 0 when the hull is unarmed.</returns>
        public static float SumAllGunDps(
            IReadOnlyList<string> componentIds,
            IReadOnlyList<ShipComponentAbilityStats> perComponentStats,
            int shipLevel,
            in ShipAbilityLevelCounts attrs,
            int storeExtraStartIndex = int.MaxValue,
            IReadOnlyList<ShipFamilySpecialBonuses> perComponentFleet = null)
        {
            if (componentIds == null || perComponentStats == null)
                return 0f;

            // Store extras are appended after chassis parts. They never fire, so only
            // the chassis rows are summed here and the share is multiplied on after.
            int chassisCount = Mathf.Min(
                Mathf.Min(componentIds.Count, perComponentStats.Count), storeExtraStartIndex);
            float dps = 0f;
            for (int i = 0; i < chassisCount; i++)
            {
                if (!TryEvaluateGun(componentIds[i], perComponentStats[i], shipLevel, in attrs,
                        out float firePower, out float fireRate))
                    continue;
                ShipFamilySpecialBonuses fleet = FleetForRow(perComponentFleet, i);
                dps += ShipFamilyPowerScoreBreakdown.ComputeSustainedDps(
                    firePower * FleetMul(fleet.firePowerMul),
                    fireRate * FleetMul(fleet.fireRateMul));
            }

            return dps * ResolveGearShareMultiplier(
                componentIds, perComponentStats, shipLevel, in attrs,
                storeExtraStartIndex, perComponentFleet, out _);
        }

        /// <summary>
        /// <see cref="GearShareMultiplier"/> for a regular hull's whole part list: chassis
        /// guns first, then store rows from <paramref name="storeExtraStartIndex"/>.
        /// Parameters match <see cref="SumAllGunDps"/>.
        /// </summary>
        /// <param name="gearFirePower">Fire power every purchased weapon brings, added up.</param>
        /// <returns>What each chassis gun's fire power is multiplied by. 1 with no bought weapon.</returns>
        public static float ResolveGearShareMultiplier(
            IReadOnlyList<string> componentIds,
            IReadOnlyList<ShipComponentAbilityStats> perComponentStats,
            int shipLevel,
            in ShipAbilityLevelCounts attrs,
            int storeExtraStartIndex,
            IReadOnlyList<ShipFamilySpecialBonuses> perComponentFleet,
            out float gearFirePower)
        {
            gearFirePower = 0f;
            if (componentIds == null || perComponentStats == null)
                return 1f;

            float hullFirePower = 0f;
            int n = Mathf.Min(componentIds.Count, perComponentStats.Count);
            for (int i = 0; i < n; i++)
            {
                // Same per-gun number for both sides. Only which total it joins differs.
                ShipFamilySpecialBonuses fleet = FleetForRow(perComponentFleet, i);
                float firePower = EvaluateGearFirePower(
                    componentIds[i], perComponentStats[i], shipLevel, in attrs, in fleet);
                if (i >= storeExtraStartIndex)
                    gearFirePower += firePower;
                else
                    hullFirePower += firePower;
            }

            return GearShareMultiplier(hullFirePower, gearFirePower);
        }

        /// <summary>This row's fleet roll, or 1× when the caller passed no rolls.</summary>
        static ShipFamilySpecialBonuses FleetForRow(
            IReadOnlyList<ShipFamilySpecialBonuses> perComponentFleet, int index)
        {
            return perComponentFleet != null && index < perComponentFleet.Count
                ? perComponentFleet[index]
                : ShipFamilySpecialBonuses.Identity;
        }

        /// <summary>
        /// Fire power of one gun: <c>(Base + PerExtra × (ship level + Fire Power upgrades)) × roll</c>.
        /// A purchased weapon must be marked with <see cref="ShipComponentAbilityStats.LockedAt"/>.
        /// It then uses its purchase level and no upgrades, which is the store card's number
        /// before that gun's bullet type changes it. Titans use
        /// <see cref="MegaShipStatsCalculator.SumGearFirePower"/> instead.
        /// </summary>
        /// <param name="componentId">Component id. Anything but a weapon returns 0.</param>
        /// <param name="stats">Base / PerExtra of that component.</param>
        /// <param name="shipLevel">Live ship level (1-based). A bought gun ignores it.</param>
        /// <param name="attrs">HUD ability purchases (only Fire Power is read). A bought gun ignores them.</param>
        /// <param name="purchaseFleet">Fleet roll of the moon the part was bought at.</param>
        public static float EvaluateGearFirePower(
            string componentId,
            in ShipComponentAbilityStats stats,
            int shipLevel,
            in ShipAbilityLevelCounts attrs,
            in ShipFamilySpecialBonuses purchaseFleet)
        {
            return TryEvaluateGun(componentId, in stats, shipLevel, in attrs, out float firePower, out _)
                ? firePower * FleetMul(purchaseFleet.firePowerMul)
                : 0f;
        }

        /// <summary>
        /// What every barrel's fire power is multiplied by after sharing purchased weapon
        /// fire power across the hull. A proportional split gives each barrel
        /// <c>gear × (barrel ÷ all barrels)</c>, which is the same percent for all of them.
        /// </summary>
        /// <param name="hullFirePower">Fire power of every barrel on the hull, added up.</param>
        /// <param name="gearFirePower">Fire power of every purchased weapon, added up.</param>
        /// <returns>1 when nothing was bought, or the hull has no gun to share it with.</returns>
        public static float GearShareMultiplier(float hullFirePower, float gearFirePower)
        {
            return hullFirePower > 0.0001f && gearFirePower > 0f
                ? 1f + gearFirePower / hullFirePower
                : 1f;
        }

        /// <summary>An unset (zero) fleet roll counts as 1×.</summary>
        static float FleetMul(float value) => value > 0.0001f ? value : 1f;

        /// <summary>
        /// All-gun DPS after one more Fire Power purchase. Rate of Fire does not
        /// grow with that ability — only each hull gun's Fire Power PerExtra steps. Bought
        /// guns keep the fire power they were bought with.
        /// </summary>
        public static float SumAllGunDpsAtNextFirePower(
            IReadOnlyList<string> componentIds,
            IReadOnlyList<ShipComponentAbilityStats> perComponentStats,
            int shipLevel,
            in ShipAbilityLevelCounts attrs,
            int storeExtraStartIndex = int.MaxValue,
            IReadOnlyList<ShipFamilySpecialBonuses> perComponentFleet = null)
        {
            ShipAbilityLevelCounts next = attrs;
            next.FirePower = attrs.FirePower + 1;
            return SumAllGunDps(
                componentIds, perComponentStats, shipLevel, in next, storeExtraStartIndex,
                perComponentFleet);
        }

        /// <summary>
        /// Family offense multipliers apply after the per-gun Extra Level sum
        /// (same as <see cref="ShipFamilySpecialBonuses.Apply"/> on the hull total).
        /// Chassis-only lists. A list with bought gear passes one roll per row to
        /// <see cref="SumAllGunDps"/> instead, because gear keeps its own moon's roll.
        /// </summary>
        public static float ApplyFamilyOffenseMuls(float allGunDps, ShipFamilyDefinition family)
        {
            if (family == null)
                return Mathf.Max(0f, allGunDps);

            // Home planets are 1×. Other planets use the match roll (0 / unset → 1).
            ShipFamilySpecialBonuses bonuses = family.ResolveSpecialBonuses();
            float fpMul = bonuses.firePowerMul > 0.01f ? bonuses.firePowerMul : 1f;
            float rateMul = bonuses.fireRateMul > 0.01f ? bonuses.fireRateMul : 1f;
            return Mathf.Max(0f, allGunDps) * fpMul * rateMul;
        }

        /// <summary>
        /// Average DPS over a short fight when energy drain equals all-gun DPS
        /// (one energy per point of Fire Power per shot).
        /// <para>
        /// If regen ≥ drain, the ship fires full DPS the whole fight.
        /// Otherwise the battery empties at <c>drain − regen</c>, then output
        /// falls to regen (each energy point is one damage).
        /// </para>
        /// </summary>
        /// <param name="dps">Peak all-gun DPS / energy drain per second.</param>
        /// <param name="energyCap">Hull energy battery.</param>
        /// <param name="energyRegen">Energy per second while firing.</param>
        /// <param name="fightSeconds">Window for the average (default 8 s).</param>
        /// <returns>Sustain-adjusted DPS used by upgrade-tree sort.</returns>
        public static float ComputeSustainAdjustedDps(
            float dps,
            float energyCap,
            float energyRegen,
            float fightSeconds = PowerScoreReferenceFightSeconds)
        {
            float peak = Mathf.Max(0f, dps);
            if (peak <= 0.0001f)
                return 0f;

            float t = Mathf.Max(0.1f, fightSeconds);
            float regen = Mathf.Max(0f, energyRegen);
            float cap = Mathf.Max(0f, energyCap);

            // --- Infinite sustain ---
            if (regen + 0.0001f >= peak)
                return peak;

            // --- Burst until empty, then limp at regen ---
            float netDrain = peak - regen;
            float emptyIn = cap / netDrain;
            if (emptyIn >= t)
                return peak;

            float burstDamage = emptyIn * peak;
            float limpDamage = (t - emptyIn) * regen;
            return (burstDamage + limpDamage) / t;
        }

        /// <summary>
        /// Extra-Levels one gun (ship + ability, no N) when the id is a weapon
        /// with Fire Power. Cosmetic / non-weapon ids return false.
        /// </summary>
        static bool TryEvaluateGun(
            string componentId,
            in ShipComponentAbilityStats stats,
            int shipLevel,
            in ShipAbilityLevelCounts attrs,
            out float firePower,
            out float fireRate)
        {
            firePower = 0f;
            fireRate = 0f;
            if (string.IsNullOrWhiteSpace(componentId))
                return false;
            if (ShipFamilyPartCalcProfileSet.IsCosmeticPartName(componentId))
                return false;
            if (!ShipComponentAbilityStatsMath.IsWeaponComponent(componentId))
                return false;
            if (stats.firePower <= 0.01f && stats.firePowerPerExtraLevel <= 0.01f)
                return false;

            firePower = ShipComponentExtraLevelMath.Evaluate(
                stats.firePower,
                stats.firePowerPerExtraLevel,
                stats.ResolveShipLevel(shipLevel),
                stats.ResolveAbilityLevel(attrs.FirePower),
                componentCount: 1,
                includeExtraComponentLevels: false);
            fireRate = ShipComponentExtraLevelMath.Evaluate(
                stats.fireRate,
                stats.fireRatePerExtraLevel,
                stats.ResolveShipLevel(shipLevel),
                abilityLevel: 0,
                componentCount: 1,
                includeExtraComponentLevels: false);
            return firePower > 0.0001f || fireRate > 0.0001f;
        }
    }
}
