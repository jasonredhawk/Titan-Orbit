using System.Collections.Generic;
using System.Globalization;
using System.Text;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Simulation;
using Unity.Entities;
using UnityEngine;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Which speedometer band the player is hovering. Each maps to a rollover that lists the
    /// chassis / store parts and live motor factors behind that HUD number.
    /// </summary>
    public enum SpeedometerStatSection
    {
        /// <summary>Speed bar, SPD line, territory / load / OVERDRIVE factors.</summary>
        Speed = 0,
        /// <summary>Accel bar and ACC / brake numbers, both after this ship's mass.</summary>
        Accel = 1,
        /// <summary>MASS on the ACC line — mobility totalMass (gems + people + hull mass).</summary>
        Mass = 2,
        /// <summary>RAM line — grind is the chip HP/s. A ram is chip × (1 + closing / stock cruise).</summary>
        Ram = 3,
        /// <summary>BUL line — hull-average firepower / rate from weapon parts.</summary>
        Bullets = 4
    }

    /// <summary>
    /// Builds rich-text rollover copy for <see cref="ShipSpeedometerHUD"/>.
    /// Resolves the same prefab + moon-store part list the motor uses
    /// (<see cref="ShipFamilyStatsCalculator"/>), then filters lines per section so players can see
    /// which components feed SPD / ACC / MASS / RAM / BUL.
    /// Presentation-only — never writes ECS. Caches the expensive prefab Instantiates across frames.
    /// <para>
    /// [TITAN-ORBIT] Tip bodies are static capacity / max-impact snapshots. The HUD rebuilds them
    /// on hover-enter or when chassis / ability levels change — not every LateUpdate with live speed.
    /// </para>
    /// </summary>
    public static class ShipSpeedometerStatTooltips
    {
        /// <summary>Reused tip builder (main-thread UI only) to cut GC on hover rebuilds.</summary>
        static readonly StringBuilder s_BuildSb = new StringBuilder(512);
        /// <summary>
        /// Cached chassis part list for tooltip rebuilds. Invalidated when chassis id, ship level,
        /// or equipped store-component hash changes.
        /// </summary>
        public struct PartCache
        {
            /// <summary>True after a successful <see cref="TryRefreshPartCache"/>.</summary>
            public bool Valid;

            /// <summary>Chassis id used for the last successful refresh.</summary>
            public string ChassisId;

            /// <summary>Ship level used when aggregating propulsion at level 1 then scaled in copy.</summary>
            public int ShipLevel;

            /// <summary>Hash of moon-store ShipComponent rows (0 when none).</summary>
            public int EquipmentHash;

            /// <summary>
            /// First index in <see cref="Ids"/> that is a moon-store extra (appended after prefab
            /// children). <see cref="int.MaxValue"/> when the hull has no store gear. Extra Level
            /// / HUD score these rows with the chassis; the highest base of each type is primary.
            /// </summary>
            public int StoreExtraStartIndex;

            /// <summary>Family asset for display names and growth fraction.</summary>
            public ShipFamilyDefinition Family;

            /// <summary>Matched prefab + store component ids (parallel to <see cref="Stats"/>).</summary>
            public List<string> Ids;

            /// <summary>
            /// Level-1 scaled per-part stats (catalog × prefab start scale, pre Extra Level).
            /// Store rows are locked to the level they were bought at.
            /// </summary>
            public List<ShipComponentAbilityStats> Stats;

            /// <summary>
            /// Authored prefab child <c>localScale</c> parallel to <see cref="Ids"/>.
            /// Store extras are <c>(1,1,1)</c>. Ability details cards use this so Base / PerExtra
            /// can show the starting-scale multiply (Cockpit at 3 → ×3 Health / Gems / Troops).
            /// </summary>
            public List<Vector3> LocalScales;

            /// <summary>
            /// Parallel to <see cref="Ids"/>. −1 is a chassis part (hull fleet).
            /// Zero or higher is a purchased part's family slot (0 = home, 1×).
            /// </summary>
            public List<int> ComponentFleetFamilyIndex;

            /// <summary>Propulsion at ship level (engine Move + thruster Accel, Extra-Leveled then summed).</summary>
            public ShipPropulsionAggregation.Result Propulsion;
        }

        /// <summary>
        /// Static motor / capacity numbers for tip and ability-chip rebuilds.
        /// Filled when chassis / ability levels change (or on tip hover), not every flight frame.
        /// Ram fields are max impact at full cruise — not current closing speed.
        /// </summary>
        public struct LiveContext
        {
            public ShipState Ship;
            public ShipMotorConfig Motor;
            public ShipComponentAbilityStats EffectiveStats;
            public ShipWeaponConfig Weapon;
            /// <summary>Unused for tip copy (kept so older call sites compile); prefer cruise/bar max.</summary>
            public float CurrentSpeed;
            /// <summary>Cruise ceiling used as “full speed” for max-impact ram estimates.</summary>
            public float LiveMaxSpeed;
            public float CruiseMaxSpeed;
            public float BarMaxSpeed;
            public float TerritoryMult;
            /// <summary>totalMass = gems×mG + people×mP + hull mass (mobility tax).</summary>
            public float TotalMass;
            /// <summary>Chassis MaxSpeed before mass tax (leveled + attrs, including Move Speed purchases).</summary>
            public float ChassisMaxSpeed;
            /// <summary>
            /// After-tax cruise before Move Speed ability purchases, including territory.
            /// Ram divisor. Equal to <see cref="CruiseMaxSpeed"/> when that ability is 0, so a full ram is 2× the chip.
            /// </summary>
            public float BaseCruiseSpeed;
            /// <summary>Chassis Accel before mass tax (leveled + attrs).</summary>
            public float ChassisAccel;
            /// <summary>Chassis turn °/s before mass tax.</summary>
            public float ChassisTurnDeg;
            /// <summary>
            /// After-tax Accel (mobility tax only — no territory / OVERDRIVE).
            /// Grind uses this only as a "thrusting into the rock" gate, not a damage scale.
            /// </summary>
            public float TaxedAccel;
            /// <summary>
            /// After-tax turn °/s (mobility tax only — no territory / OVERDRIVE).
            /// Quick-stat TS chip shows this; chassis turn stays in <see cref="ChassisTurnDeg"/>.
            /// </summary>
            public float TaxedTurnDeg;
            /// <summary>Hull mass from stats (HullMassReference). The field kept its old name.</summary>
            public float ComponentSize;
            public float OverdriveCapacityMult;
            public float OverdriveActiveMult;
            public float MovementMass;
            public float MaxForwardAccel;
            public float MaxBrake;
            /// <summary>Asteroid impact at full cruise (static max).</summary>
            public float RamAsteroidDamage;
            /// <summary>Self damage at full cruise (static max).</summary>
            public float RamSelfDamage;
            public float RamRating;
            /// <summary>
            /// Bottom-HUD Move Speed ability purchases (adds each propulsion part’s own PerExtra).
            /// </summary>
            public int MoveSpeedAbilityLevel;

            /// <summary>
            /// Preview for next Move Speed purchase (sum of every propulsion part’s move PerExtra).
            /// </summary>
            public float MoveStepPreview;

            /// <summary>Live B-key / heal bank the ship actually fires.</summary>
            public int FireBankIndex;

            /// <summary>
            /// Muzzle speed of the weapon this bank fires, before the bullet-type
            /// speed multiplier. 0 means the card has not resolved a weapon yet.
            /// </summary>
            public float WeaponBulletSpeed;

            /// <summary>
            /// Name of the weapon whose bullet speed replaced the hull sum.
            /// Empty when the chip is still the hull's own guns.
            /// </summary>
            public string SelectedBulletWeaponName;

            /// <summary>
            /// True when <see cref="WeaponBulletSpeed"/> replaced the hull bullet speed
            /// (Titan family gun, Titan catalog bullets, or a purchased weapon bank).
            /// </summary>
            public bool SelectedBulletReplacesHull;

            /// <summary>True when Orbit Menu HEAL is on (EnergySpheres).</summary>
            public bool HealingBulletsActive;

            /// <summary>Bottom-HUD Fire Power purchases (Extra Level steps with ship level).</summary>
            public int FirePowerAbilityLevel;

            /// <summary>
            /// Sum of every gun's Extra-Leveled <c>firePower × fireRate</c>.
            /// Fire Power chip and hover DPS use this, not the primary-gun hull average.
            /// </summary>
            public float AllGunDps;

            /// <summary>
            /// All-gun DPS after one more Fire Power purchase (green + on the chip).
            /// </summary>
            public float AllGunDpsNextStep;

            /// <summary>
            /// Titans only: what purchased weapons multiply every barrel's fire power by
            /// (1.25 = 25% more). 0 means unset and reads as 1×. Already inside
            /// <see cref="AllGunDps"/>. Regular hulls work it out from the part cache.
            /// </summary>
            public float MegaGearFirePowerMul;

            /// <summary>
            /// True when the local hull is a MEGA / Titan. Chips hide +per-buy. Details
            /// cards show frozen catalog parts plus PerExtra-only LOADOUT gear.
            /// </summary>
            public bool IsMega;

            /// <summary>
            /// <see cref="MegaShipCatalog"/> index when <see cref="IsMega"/> is true.
            /// Details cards walk unique-component counts from this row.
            /// </summary>
            public ushort MegaCatalogIndex;
        }

        /// <summary>
        /// Rebuilds the part list when chassis / equipment / level changed. Instantiates the chassis
        /// prefab once per change (same path as <see cref="ShipStatApplyLogic"/> store merge).
        /// </summary>
        /// <param name="em">Client visualization world EntityManager.</param>
        /// <param name="shipEntity">Local ship ghost.</param>
        /// <param name="chassisId">Resolved chassis id (e.g. AstroEagle_T3).</param>
        /// <param name="shipLevel">Current ship level for propulsion aggregation.</param>
        /// <param name="cache">In/out cache — left unchanged when key matches.</param>
        /// <returns>True when the cache is valid for tooltip builds.</returns>
        public static bool TryRefreshPartCache(
            EntityManager em,
            Entity shipEntity,
            string chassisId,
            int shipLevel,
            ref PartCache cache)
        {
            // --- Guards ---
            if (string.IsNullOrEmpty(chassisId) || shipEntity == Entity.Null || !em.Exists(shipEntity))
            {
                cache.Valid = false;
                return false;
            }

            int equipmentHash = ComputeStoreComponentHash(em, shipEntity);
            if (cache.Valid
                && cache.ChassisId == chassisId
                && cache.ShipLevel == shipLevel
                && cache.EquipmentHash == equipmentHash
                && cache.Ids != null
                && cache.Stats != null
                && cache.LocalScales != null
                && cache.LocalScales.Count == cache.Ids.Count)
            {
                return true;
            }

            // --- MEGA hulls: unique-component library, not family Extra Level ---
            // [TITAN-ORBIT] MEGA_### is not an AstroEagle/CosmicShark chassis. Instantiating
            // a family prefab here would list the wrong parts and Extra-Level them.
            if (MegaShipCatalog.IsMegaChassisId(chassisId))
                return TryRefreshMegaPartCache(em, shipEntity, chassisId, shipLevel, equipmentHash, ref cache);

            // --- Resolve family + tier prefab ---
            if (!ShipStatApplyLogic.TryResolveFamilyForChassisId(chassisId, out ShipFamilyDefinition family)
                || family == null)
            {
                cache.Valid = false;
                return false;
            }

            var config = ShipStatApplyLogic.Config;
            var tier = config != null ? config.GetTierEntryForChassisId(chassisId) : null;
            if (tier?.prefab == null)
            {
                cache.Valid = false;
                return false;
            }

            // --- Prefab sum (raw) + optional moon-store ShipComponent rows ---
            // [TITAN-ORBIT] Same merge as ShipStatApplyLogic so tooltip part lists match the motor.
            // Extras keep their catalog family’s PerExtra (any-family lookup inside Append).
            ShipComponentStoreVisualScaleLogic.CollectExtraComponents(
                em, shipEntity, out List<string> extraIds, out List<int> extraFamilies,
                out List<int> extraLevels);
            ShipFamilyStatsCalculator.SumResult sum =
                ShipFamilyStatsCalculator.SumFromPrefabHierarchy(
                    tier.prefab, family, shipLevel: 1, applyPropulsionAndWeaponRules: false);
            int storeExtraStart = sum.MatchedComponentIds != null
                ? sum.MatchedComponentIds.Count
                : 0;
            if (extraIds.Count > 0)
                sum = ShipFamilyStatsCalculator.AppendExtraComponentsAndAggregate(
                    sum, family, extraIds, extraLevels, shipLevel: 1);
            else
                ShipFamilyStatsCalculator.ApplySharedAggregationRules(ref sum, family, shipLevel: 1);

            if (cache.Ids == null)
                cache.Ids = new List<string>(8);
            else
                cache.Ids.Clear();
            if (cache.Stats == null)
                cache.Stats = new List<ShipComponentAbilityStats>(8);
            else
                cache.Stats.Clear();
            if (cache.LocalScales == null)
                cache.LocalScales = new List<Vector3>(8);
            else
                cache.LocalScales.Clear();

            if (sum.MatchedComponentIds != null && sum.PerComponentStats != null)
            {
                int n = Mathf.Min(sum.MatchedComponentIds.Count, sum.PerComponentStats.Count);
                for (int i = 0; i < n; i++)
                {
                    cache.Ids.Add(sum.MatchedComponentIds[i]);
                    cache.Stats.Add(sum.PerComponentStats[i]);
                    // Missing scale list (older callers) → treat as authored 1,1,1.
                    Vector3 scale = Vector3.one;
                    if (sum.PerComponentLocalScales != null && i < sum.PerComponentLocalScales.Count)
                        scale = sum.PerComponentLocalScales[i];
                    cache.LocalScales.Add(scale);
                }
            }

            cache.StoreExtraStartIndex = extraIds.Count > 0 ? storeExtraStart : int.MaxValue;
            FillComponentFleetFamilies(ref cache, extraFamilies);
            cache.Propulsion = ShipPropulsionAggregation.ComputeThrusterPropulsion(
                cache.Ids, cache.Stats, shipLevel, cache.StoreExtraStartIndex);
            cache.Family = family;
            cache.ChassisId = chassisId;
            cache.ShipLevel = shipLevel;
            cache.EquipmentHash = equipmentHash;
            cache.Valid = cache.Ids.Count > 0;
            return cache.Valid;
        }

        /// <summary>
        /// Fills <paramref name="cache"/> from the MEGA unique-component library × hull counts,
        /// then appends equipped moon-store ship components (raw catalog stats, Extra Level later).
        /// Hull rows stay frozen. Store extras sit after <see cref="PartCache.StoreExtraStartIndex"/>
        /// so Titan chips can list GEAR separately from catalog parts.
        /// Each counted hull copy is one list row so the details card can show <c>3× Armor1</c>.
        /// </summary>
        /// <param name="em">Client visualization world EntityManager.</param>
        /// <param name="shipEntity">Local ship ghost (reads the equipment buffer).</param>
        /// <param name="chassisId">MEGA chassis id (<c>MEGA_007</c>).</param>
        /// <param name="shipLevel">Stored so the cache key stays stable when extras Extra-Level.</param>
        /// <param name="equipmentHash">Store-component hash from <see cref="TryRefreshPartCache"/>.</param>
        /// <param name="cache">In/out part cache for chip / tip grids.</param>
        /// <returns>True when at least one unique component or extra was listed.</returns>
        static bool TryRefreshMegaPartCache(
            EntityManager em,
            Entity shipEntity,
            string chassisId,
            int shipLevel,
            int equipmentHash,
            ref PartCache cache)
        {
            // --- Catalog row ---
            var catalog = MegaShipCatalog.Load();
            if (catalog == null
                || !catalog.TryGetEntryByChassisId(chassisId, out MegaShipCatalogEntry entry)
                || entry == null)
            {
                cache.Valid = false;
                return false;
            }

            if (cache.Ids == null)
                cache.Ids = new List<string>(16);
            else
                cache.Ids.Clear();
            if (cache.Stats == null)
                cache.Stats = new List<ShipComponentAbilityStats>(16);
            else
                cache.Stats.Clear();
            if (cache.LocalScales == null)
                cache.LocalScales = new List<Vector3>(16);
            else
                cache.LocalScales.Clear();

            // --- Unique names × how many times they appear on this hull ---
            List<MegaShipComponentCount> counts = entry.componentCounts;
            if (counts != null)
            {
                for (int i = 0; i < counts.Count; i++)
                {
                    MegaShipComponentCount row = counts[i];
                    if (row == null || row.count <= 0 || string.IsNullOrEmpty(row.displayName))
                        continue;
                    if (!catalog.TryGetUniqueComponent(row.displayName, out MegaShipComponentEntry unique)
                        || unique == null)
                        continue;

                    // Raw unique-component numbers — hull-level defaults/minimums apply only
                    // to the summed chip total (MegaShipStatsCalculator), not each listed part.
                    // Each copy is listed at the size it has on this hull, as on regular ships.
                    for (int n = 0; n < row.count; n++)
                    {
                        Vector3 scale = row.GetScale(n);
                        cache.Ids.Add(row.displayName);
                        cache.Stats.Add(MegaShipPartStats.ApplyPartScale(unique.stats, unique.partType, scale)
                            .ToAbilityStats());
                        cache.LocalScales.Add(scale);
                    }
                }
            }

            // --- Moon-store extras after hull rows (raw catalog stats, ×1 scale) ---
            // [TITAN-ORBIT] Same append as regular ships. MegaShipStatsCalculator.EvaluateLoadoutExtra
            // evaluates these rows at the level they were bought at.
            // Do not Extra-Level the whole Titan list or hull parts inflate at shipLevel 7.
            int extraStart = cache.Ids.Count;
            ShipComponentStoreVisualScaleLogic.CollectExtraComponents(
                em, shipEntity, out List<string> extraIds, out List<int> extraFamilies,
                out List<int> extraLevels);
            for (int i = 0; i < extraIds.Count; i++)
            {
                string id = extraIds[i];
                if (!ShipFamilyStatsCalculator.TryResolveComponentStats(null, id, out ShipComponentAbilityStats extra))
                    continue;
                cache.Ids.Add(id);
                cache.Stats.Add(extra.LockedAt(extraLevels[i]));
                cache.LocalScales.Add(Vector3.one);
            }

            cache.Propulsion = default;
            // Titans are not a family chassis. Fleet rolls are the purchase planet's
            // ShipFamilyConfigIndex (MegaShipStatsCalculator.ResolveFleetBonuses),
            // read when the ability card builds — not this cache.
            cache.Family = null;
            cache.ChassisId = chassisId;
            cache.ShipLevel = shipLevel;
            cache.EquipmentHash = equipmentHash;
            cache.StoreExtraStartIndex = extraIds.Count > 0 && cache.Ids.Count > extraStart
                ? extraStart
                : int.MaxValue;
            FillComponentFleetFamilies(ref cache, extraFamilies);
            cache.Valid = cache.Ids.Count > 0;
            return cache.Valid;
        }

        /// <summary>
        /// Builds TMP rich text for one section. Call on hover-enter or snapshot dirty — not every frame.
        /// Returns a short fallback when the part cache is empty.
        /// </summary>
        public static string Build(SpeedometerStatSection section, in PartCache parts, in LiveContext live)
        {
            StringBuilder sb = s_BuildSb;
            sb.Clear();
            switch (section)
            {
                case SpeedometerStatSection.Speed:
                    AppendSpeedTooltip(sb, parts, live);
                    break;
                case SpeedometerStatSection.Accel:
                    AppendAccelTooltip(sb, parts, live);
                    break;
                case SpeedometerStatSection.Mass:
                    AppendMassTooltip(sb, parts, live);
                    break;
                case SpeedometerStatSection.Ram:
                    AppendRamTooltip(sb, parts, live);
                    break;
                case SpeedometerStatSection.Bullets:
                    AppendBulletsTooltip(sb, parts, live);
                    break;
            }

            return sb.Length > 0 ? sb.ToString() : "<color=#888888>No breakdown available</color>";
        }

        // --------------------------------------------------------------------------
        // Section builders
        // -------------------------------------------------------------------------

        /// <summary>SPD: propulsion parts + mass tax + static cruise / OD capacity ceilings.</summary>
        static void AppendSpeedTooltip(StringBuilder sb, in PartCache parts, in LiveContext live)
        {
            AppendHeader(sb, "SPD — top speed");
            sb.AppendLine("<color=#5B7A94>Engine primary Base + each engine PerExtra. Capacity values are static ceilings.</color>");
            ShipAbilityStatBreakdown.AppendStatCalcGrid(
                sb, in parts, in live,
                ShipAbilityStatBreakdown.StatField.MoveSpeed,
                "Move",
                live.MoveSpeedAbilityLevel,
                live.CruiseMaxSpeed);
            ShipAbilityStatBreakdown.AppendMassTaxGrid(
                sb, in live, ShipAbilityStatBreakdown.StatField.MoveSpeed, live.CruiseMaxSpeed, writeComposition: true);

            // --- Static ceilings (no current flight speed) ---
            ShipStatTooltipChrome.AppendSectionBanner(sb, "CAPACITY", "7EC8FF");
            float cruise = live.CruiseMaxSpeed > 0.01f ? live.CruiseMaxSpeed : live.ChassisMaxSpeed;
            sb.Append("Cruise max  ").Append(FResult(cruise)).AppendLine();
            if (live.OverdriveCapacityMult > 1.001f)
            {
                sb.Append("<color=#FFCC66>OVERDRIVE cap x")
                    .Append(FDetail(live.OverdriveCapacityMult))
                    .Append(" -> bar ")
                    .Append(FResult(live.BarMaxSpeed))
                    .Append("</color>");
            }
        }

        /// <summary>ACC: Extra Level Accel on primary → chassis → mass tax.</summary>
        static void AppendAccelTooltip(StringBuilder sb, in PartCache parts, in LiveContext live)
        {
            AppendHeader(sb, "ACC — acceleration");
            sb.AppendLine("<color=#5B7A94>Thruster primary Base + each thruster PerExtra. Capacity values are static ceilings.</color>");
            ShipAbilityStatBreakdown.AppendStatCalcGrid(
                sb, in parts, in live,
                ShipAbilityStatBreakdown.StatField.AccelerationCap,
                "Accel",
                live.MoveSpeedAbilityLevel,
                live.TaxedAccel);
            ShipAbilityStatBreakdown.AppendMassTaxGrid(
                sb, in live, ShipAbilityStatBreakdown.StatField.AccelerationCap, live.TaxedAccel, writeComposition: true);

            ShipStatTooltipChrome.AppendSectionBanner(sb, "CAPACITY", "7EC8FF");
            sb.Append("Max thrust  <color=#40EB73>").Append(FResult(live.MaxForwardAccel)).Append("</color>");
            if (live.TerritoryMult > 1.001f)
                sb.Append(" <color=#5B7A94>(x territory)</color>");
            sb.AppendLine();
            sb.Append("Brake  ").Append(FResult(live.MaxBrake)).Append("/s");
            sb.Append(" <color=#5B7A94>(after mass)</color>");
        }

        /// <summary>MASS: totalMass for mobility tax (gems + people + hull mass from stats).</summary>
        static void AppendMassTooltip(StringBuilder sb, in PartCache parts, in LiveContext live)
        {
            AppendHeader(sb, "MASS — totalMass (mobility tax)");
            ShipStatTooltipChrome.AppendSectionBanner(sb, "BREAKDOWN", "C9A0FF");
            sb.AppendLine("<color=#5B7A94>totalMass = hull + gems + troops. Every stat the ship has adds a little hull mass.</color>");

            ShipCargoMobilitySettings settings = ShipCargoMobilitySettingsCache.ResolveOrDefault();
            float mGem = settings != null ? settings.massPerGem : 0.01f;
            float mPerson = settings != null ? settings.massPerPerson : 0.15f;
            float mSize = settings != null ? settings.massPerComponentSize : 1f;

            float gemMass = live.Ship.CurrentGems * mGem;
            float peopleMass = live.Ship.CurrentPeople * mPerson;
            float sizeMass = live.ComponentSize * mSize;

            sb.Append("Gems  ").Append(F0(live.Ship.CurrentGems))
                .Append(" x ").Append(F2(mGem))
                .Append(" = ").Append(F2(gemMass)).AppendLine();
            sb.Append("Troops  ").Append(F0(live.Ship.CurrentPeople))
                .Append(" x ").Append(F2(mPerson))
                .Append(" = ").Append(F2(peopleMass)).AppendLine();
            sb.Append("Hull (from stats)  ").Append(F1(live.ComponentSize))
                .Append(" x ").Append(F2(mSize))
                .Append(" = ").Append(F2(sizeMass)).AppendLine();
            // Same totalMass the MASS line prints (and that Speed/Accel/Turn tax uses).
            float sumParts = gemMass + peopleMass + sizeMass;
            sb.Append("totalMass  <color=#AAEEDD>").Append(F1(live.TotalMass)).Append("</color>");
            if (Mathf.Abs(sumParts - live.TotalMass) > 0.05f)
                sb.Append(" <color=#5B7A94>(parts ").Append(F1(sumParts)).Append(")</color>");
            sb.AppendLine();

            if (settings != null)
            {
                ShipStatTooltipChrome.AppendSectionBanner(sb, "DRAG", "7EC8FF");
                sb.Append("Accel  x").Append(F2(ShipMobilityResolution.ComputeMassSlowdown(
                    live.TotalMass, settings.accelSlowdownPerMass))).AppendLine();
                sb.Append("Brakes  x").Append(F2(ShipMobilityResolution.ComputeMassSlowdown(
                    live.TotalMass, settings.brakeSlowdownPerMass)));
                if (live.Motor.SkipMassTax != 0)
                {
                    sb.AppendLine();
                    sb.Append("<color=#5B7A94>Titan top speed and turn ignore mass.</color>");
                }
                else
                {
                    sb.AppendLine();
                    sb.Append("Speed drag  -").Append(F1(live.TotalMass * settings.speedWeightPerMass)).AppendLine();
                    // [TITAN-ORBIT] Turn weight is already °/s, so this line matches the chip.
                    sb.Append("Turn drag  -").Append(F1(
                        ShipMobilityResolution.ComputeTurnDragDegreesPerSecond(
                            live.TotalMass, settings.turnWeightPerMass))).Append("/s");
                }
            }

            // --- Optional: list non-cosmetic hullish parts as structure contributors ---
            if (parts.Valid && parts.Ids != null && parts.Ids.Count > 0)
            {
                ShipStatTooltipChrome.AppendSectionBanner(sb, "CHASSIS", "5B7A94");
                int shown = 0;
                for (int i = 0; i < parts.Ids.Count && shown < 8; i++)
                {
                    string id = parts.Ids[i];
                    if (ShipFamilyPartCalcProfileSet.IsCosmeticPartName(id))
                        continue;
                    sb.Append("- ").Append(ResolvePartName(parts.Family, id)).AppendLine();
                    shown++;
                }

                if (parts.Ids.Count > shown)
                    sb.Append("<color=#5B7A94>+")
                        .Append(parts.Ids.Count - shown)
                        .Append(" more</color>");
            }
        }

        /// <summary>
        /// RAM tip: parts, then the same full-cruise product as the Fire Power card.
        /// Asteroid is the first-contact floater: chip × (1 + cruise / stock cruise).
        /// Stock cruise is max speed before Move Speed purchases, so that speed is 2× the chip.
        /// </summary>
        static void AppendRamTooltip(StringBuilder sb, in PartCache parts, in LiveContext live)
        {
            AppendHeader(sb, "RAM — grind / impact");
            ShipStatTooltipChrome.AppendSectionBanner(sb, "PARTS", "FFAA66");
            sb.AppendLine("<color=#5B7A94>Grind = the RAM chip HP/s. Hull mass and cargo do not change it.</color>");
            sb.AppendLine("<color=#5B7A94>Ram = chip x (1 + current speed / stock cruise). At stock cruise that is 2x the chip. OVERDRIVE and extra speed raise it.</color>");

            int written = 0;
            float sumRam = 0f;
            if (parts.Valid && parts.Ids != null)
            {
                for (int i = 0; i < parts.Ids.Count && i < parts.Stats.Count; i++)
                {
                    float ram = parts.Stats[i].rammingPower;
                    if (ram < 0.05f)
                        continue;

                    string name = ResolvePartName(parts.Family, parts.Ids[i]);
                    sb.Append("- ").Append(name).Append("  +")
                        .Append(F1(ram)).Append(" Ramming").AppendLine();
                    sumRam += ram;
                    written++;
                }
            }

            if (written == 0)
                sb.AppendLine("<color=#5B7A94>No parts author Ramming (family fallback may apply).</color>");
            else
                sb.Append("Sum (level-1)  ").Append(F1(sumRam)).AppendLine();

            float familyRam = live.Motor.RammingPower > 0f
                ? live.Motor.RammingPower
                : live.EffectiveStats.rammingPower;
            float fullCruise = live.CruiseMaxSpeed > 0.01f ? live.CruiseMaxSpeed : live.ChassisMaxSpeed;
            ShipStatTooltipChrome.AppendSectionBanner(sb, "MAX IMPACT", "FFCC66");
            sb.Append("Motor Ramming  ").Append(F1(familyRam)).AppendLine();

            // --- Same product the Fire Power card prints ---
            // [TITAN-ORBIT] Chip × (1 + cruise / stock cruise). Stock is 2×.
            // Move Speed purchases raise cruise above stock.
            float rating = live.RamRating > 0.001f
                ? live.RamRating
                : ShipComponentRammingSuggestions.ComputeDamageRatingFromFamilyPower(familyRam);
            float stockCruise = live.BaseCruiseSpeed > 0.01f ? live.BaseCruiseSpeed : fullCruise;
            ShipComponentRammingSuggestions.RamCruiseImpactPreview hit =
                ShipComponentRammingSuggestions.BuildCruiseImpactPreview(rating, fullCruise, stockCruise);
            sb.Append("Chip  ").Append(F1(hit.Rating));
            sb.Append(" <color=#5B7A94>grind/s</color>").AppendLine();
            sb.Append("Grind  ").Append(F1(hit.GrindDps)).Append("/s");
            sb.Append(" <color=#5B7A94>chip, while held</color>").AppendLine();
            sb.Append("Cruise  ").Append(F1(hit.CruiseSpeed)).Append("/s");
            sb.Append("   Stock  ").Append(F1(hit.BaseShipSpeed)).Append("/s");
            sb.Append("   Speed  1 + current/").Append(F1(hit.BaseShipSpeed));
            sb.Append("  at cruise  <color=#FFCC66>").Append(F1(hit.SpeedMultiplier)).Append("x</color>").AppendLine();
            sb.Append("Asteroid  <color=#FFAA66>").Append(F1(hit.AsteroidDamage)).Append("</color>");
            sb.Append(" <color=#5B7A94>first contact</color>").AppendLine();
            sb.Append("Hull  <color=#FF6666>").Append(F1(hit.SelfDamage)).Append("</color>");
            sb.Append(" <color=#5B7A94>")
                .Append(F1(ShipComponentRammingSuggestions.SelfToAsteroidDamageRatio))
                .Append("x asteroid, capped to rock HP</color>").AppendLine();
        }

        /// <summary>BUL: weapon parts + hull-average config the HUD shows.</summary>
        static void AppendBulletsTooltip(StringBuilder sb, in PartCache parts, in LiveContext live)
        {
            AppendHeader(sb, "BUL — weapons");
            ShipStatTooltipChrome.AppendSectionBanner(sb, "WEAPONS", "FF8A5B");
            sb.AppendLine("<color=#5B7A94>HUD shows hull averages. Each mount still fires its own Fire Power.</color>");

            int written = 0;
            if (parts.Valid && parts.Ids != null)
            {
                for (int i = 0; i < parts.Ids.Count && i < parts.Stats.Count; i++)
                {
                    if (!ShipComponentAbilityStats.IsWeaponComponent(parts.Ids[i]))
                        continue;

                    var s = parts.Stats[i];
                    if (s.firePower < 0.05f && s.fireRate < 0.01f)
                        continue;

                    string name = ResolvePartName(parts.Family, parts.Ids[i]);
                    sb.Append("- ").Append(name).Append("  ");
                    if (s.firePower >= 0.05f)
                        sb.Append("+").Append(F1(s.firePower)).Append(" Fire  ");
                    if (s.fireRate >= 0.01f)
                        sb.Append(F1(s.fireRate)).Append("/s  ");
                    if (s.bulletSpeed >= 0.05f)
                        sb.Append("spd ").Append(F1(s.bulletSpeed));
                    sb.AppendLine();
                    written++;
                }
            }

            if (written == 0)
                sb.AppendLine("<color=#5B7A94>No weapon parts matched.</color>");

            ShipStatTooltipChrome.AppendSectionBanner(sb, "HULL AVG", "7EC8FF");
            float dps = live.Weapon.BulletDamage * live.Weapon.FireRate;
            sb.Append("Hull avg  ").Append(F1(live.Weapon.BulletDamage)).Append("/hit  ");
            sb.Append(F1(dps)).Append("/s  ");
            sb.Append("<color=#5B7A94>").Append(F1(live.Weapon.FireRate)).Append("/s</color>").AppendLine();

            BulletBankHudCopy.AppendFullSection(sb, in live, default);
        }

        // --------------------------------------------------------------------------
        // Helpers
        // -------------------------------------------------------------------------

        /// <summary>
        /// Expanded totalMass composition + what that mass costs Move / Accel.
        /// Used by Move Speed ability tips and SPD/ACC speedometer tips so the old one-liner
        /// "- totalMass X tax -> cruise Y" is replaced with a readable pipeline.
        /// </summary>
        /// <param name="sb">Tip string builder.</param>
        /// <param name="live">Live motor / cargo numbers from the HUD.</param>
        /// <param name="includeMove">When true, show chassis Move - speed drag -> cruise.</param>
        /// <param name="includeAccel">When true, show chassis Accel x mass slowdown -> taxed Accel.</param>
        public static void AppendMassTaxEffectsBreakdown(
            StringBuilder sb,
            in LiveContext live,
            bool includeMove,
            bool includeAccel)
        {
            ShipStatTooltipChrome.AppendSectionBanner(sb, "MASS TAX", "C9A0FF");
            if (live.Motor.SkipMassTax != 0)
            {
                sb.AppendLine("<color=#AAEEDD>Titan top speed and turn ignore mass.</color>");
                sb.Append("Cruise  ").Append(FResult(live.ChassisMaxSpeed)).AppendLine();
                includeMove = false;
            }

            ShipCargoMobilitySettings settings = ShipCargoMobilitySettingsCache.ResolveOrDefault();
            float mGem = settings != null ? settings.massPerGem : 0.01f;
            float mPerson = settings != null ? settings.massPerPerson : 0.15f;
            float mSize = settings != null ? settings.massPerComponentSize : 1f;
            float speedW = settings != null ? settings.speedWeightPerMass : 0.1f;
            float accelSlow = ShipMobilityResolution.ComputeMassSlowdown(
                live.TotalMass, settings != null ? settings.accelSlowdownPerMass : 0.003f);
            float minSpeed = settings != null ? settings.minSpeed : 0.1f;
            float minAccel = settings != null ? settings.minAccel : 0.1f;

            float gemMass = live.Ship.CurrentGems * mGem;
            float peopleMass = live.Ship.CurrentPeople * mPerson;
            float sizeMass = live.ComponentSize * mSize;

            sb.AppendLine("<color=#5B7A94>totalMass = cargo + hull mass from stats</color>");
            sb.Append("Gems  ").Append(F0(live.Ship.CurrentGems))
                .Append(" x ").Append(F2(mGem))
                .Append(" = ").Append(F2(gemMass)).AppendLine();
            sb.Append("Troops  ").Append(F0(live.Ship.CurrentPeople))
                .Append(" x ").Append(F2(mPerson))
                .Append(" = ").Append(F2(peopleMass)).AppendLine();
            sb.Append("Hull (from stats)  ").Append(F1(live.ComponentSize))
                .Append(" x ").Append(F2(mSize))
                .Append(" = ").Append(F2(sizeMass)).AppendLine();
            sb.Append("totalMass  <color=#AAEEDD>").Append(F1(live.TotalMass)).Append("</color>")
                .AppendLine();

            ShipStatTooltipChrome.AppendSubDivider(sb);

            float speedDrag = live.TotalMass * speedW;

            if (includeMove)
            {
                // Cruise before territory = chassis - speed drag (floored).
                float cruisePreTerritory = Mathf.Max(
                    minSpeed,
                    live.ChassisMaxSpeed - speedDrag);
                // Prefer live cruise when territory is 1 so we stay honest to the HUD.
                float cruiseShown = live.TerritoryMult > 1.001f
                    ? live.CruiseMaxSpeed / Mathf.Max(0.001f, live.TerritoryMult)
                    : live.CruiseMaxSpeed;

                sb.Append("Speed drag  totalMass x ").Append(F2(speedW))
                    .Append(" = <color=#FFAA66>-").Append(F1(speedDrag)).Append("</color>")
                    .AppendLine();
                sb.Append("Chassis Move  ").Append(FResult(live.ChassisMaxSpeed))
                    .Append(" - ").Append(F1(speedDrag))
                    .Append(" -> cruise <color=#AAEEDD>").Append(FResult(cruiseShown)).Append("</color>")
                    .AppendLine();
                if (Mathf.Abs(cruiseShown - cruisePreTerritory) > 0.05f)
                {
                    sb.Append("<color=#5B7A94>(floor/clamp ").Append(FResult(cruisePreTerritory))
                        .Append(")</color>").AppendLine();
                }

                if (live.TerritoryMult > 1.001f)
                {
                    sb.Append("Territory  x").Append(FDetail(live.TerritoryMult))
                        .Append(" -> cruise ").Append(FResult(live.CruiseMaxSpeed)).AppendLine();
                }
            }

            if (includeAccel)
            {
                float taxed = Mathf.Max(minAccel, live.ChassisAccel * accelSlow);
                // Prefer live TaxedAccel when available (same after-tax Accel the motor uses).
                float taxedShown = live.TaxedAccel > 0.01f ? live.TaxedAccel : taxed;

                sb.Append("Chassis Accel  ").Append(FResult(live.ChassisAccel))
                    .Append(" x <color=#FFAA66>").Append(F2(accelSlow)).Append("</color>")
                    .Append(" -> <color=#40EB73>").Append(FResult(taxedShown)).Append("</color>")
                    .AppendLine();
            }
        }

        /// <summary>
        /// Primary propulsion Base Move/Accel plus extra-part count (extras add PerExtra only).
        /// </summary>
        static bool TryResolvePoolL1(
            in PartCache parts,
            out float moveL1,
            out float accelL1,
            out int moveExtras,
            out int accelExtras)
        {
            moveL1 = 0f;
            accelL1 = 0f;
            moveExtras = 0;
            accelExtras = 0;
            if (!parts.Valid || parts.Ids == null || parts.Stats == null)
                return false;

            int movePrimary = parts.Propulsion.movePrimaryIndex >= 0
                ? parts.Propulsion.movePrimaryIndex
                : parts.Propulsion.primaryIndex;
            int accelPrimary = parts.Propulsion.accelPrimaryIndex >= 0
                ? parts.Propulsion.accelPrimaryIndex
                : parts.Propulsion.primaryIndex;

            if (movePrimary >= 0 && movePrimary < parts.Stats.Count)
                moveL1 = Mathf.Max(0f, parts.Stats[movePrimary].moveSpeed);
            if (accelPrimary >= 0 && accelPrimary < parts.Stats.Count)
            {
                accelL1 = Mathf.Max(
                    0f,
                    ShipPropulsionAggregation.GetPropulsionAccelerationContribution(
                        parts.Stats[accelPrimary], 0));
            }

            int moveCount = parts.Propulsion.moveCount > 0
                ? parts.Propulsion.moveCount
                : parts.Propulsion.propulsionCount;
            int accelCount = parts.Propulsion.accelCount > 0
                ? parts.Propulsion.accelCount
                : parts.Propulsion.propulsionCount;
            moveExtras = Mathf.Max(0, moveCount - 1);
            accelExtras = Mathf.Max(0, accelCount - 1);
            return moveL1 > 0.01f || accelL1 > 0.01f;
        }

        /// <summary>
        /// Chassis Move pipeline: primary Base → Extra Level → level mobility drag.
        /// Final line is the live chassis MaxSpeed the HUD taxes from.
        /// </summary>
        static void AppendChassisMoveBreakdown(StringBuilder sb, in PartCache parts, in LiveContext live)
        {
            int shipLevel = Mathf.Max(1, live.Ship.ShipLevel);
            int perLvl = Mathf.Max(0, shipLevel - 1);

            if (!TryResolvePoolL1(parts, out float moveL1, out _, out int extras, out _))
            {
                sb.Append("Chassis Move  ").Append(FResult(live.ChassisMaxSpeed)).AppendLine();
                return;
            }

            int n = parts.Propulsion.moveCount > 0
                ? parts.Propulsion.moveCount
                : parts.Propulsion.propulsionCount;
            float movePer = Mathf.Max(0f, parts.Propulsion.moveSpeedPerExtraLevel);
            int extraLevelsNoAbility = ShipComponentExtraLevelMath.CountExtraLevels(shipLevel, 0, n);
            float afterExtra = moveL1 + movePer * extraLevelsNoAbility;

            // --- Primary Base + each part’s own PerExtra × shipLevel ---
            sb.Append("Primary Base  <color=#B8C8D8>").Append(FDetail(moveL1)).Append("</color>");
            if (extras > 0)
            {
                sb.Append(" <color=#888888>(+")
                    .Append(extras)
                    .Append(" extra parts)</color>");
            }

            sb.AppendLine();
            sb.Append("Extra Level  +").Append(FDetail(movePer)).Append(" × ")
                .Append(extraLevelsNoAbility.ToString(CultureInfo.InvariantCulture))
                .Append(" (shipLv) → ").Append(FDetail(afterExtra)).AppendLine();

            // --- Optional level MaxSpeed drag from mobility settings ---
            ShipCargoMobilitySettings mobility = ShipCargoMobilitySettingsCache.ResolveOrDefault();
            float speedPenalty = mobility != null ? mobility.levelMaxSpeedPenaltyFractionPerLevel : 0f;
            float afterDrag = ShipPropulsionAggregation.ApplyShipLevelMobilityScale(
                afterExtra, perLvl, speedPenalty);
            if (perLvl > 0 && speedPenalty > 0.0001f && !Mathf.Approximately(afterDrag, afterExtra))
            {
                sb.Append("Level speed drag  −")
                    .Append(F0(speedPenalty * 100f))
                    .Append("%/Lv → ")
                    .Append(FDetail(afterDrag))
                    .AppendLine();
            }

            // --- Move Speed ability step (how +Move per purchase is built) ---
            AppendMoveSpeedAbilityBreakdown(sb, parts, live, forAccel: false, moveL1);
            sb.Append("<b>Chassis Move</b>  ").Append(FResult(live.ChassisMaxSpeed)).AppendLine();
        }

        /// <summary>
        /// Chassis Accel pipeline: primary Base → Extra Level → level accel drag → Move Speed ability.
        /// </summary>
        static void AppendChassisAccelBreakdown(StringBuilder sb, in PartCache parts, in LiveContext live)
        {
            int shipLevel = Mathf.Max(1, live.Ship.ShipLevel);
            int perLvl = Mathf.Max(0, shipLevel - 1);

            if (!TryResolvePoolL1(parts, out float moveL1, out float accelL1, out _, out int extras))
            {
                sb.Append("Chassis Accel  ").Append(FResult(live.ChassisAccel)).AppendLine();
                return;
            }

            int n = parts.Propulsion.accelCount > 0
                ? parts.Propulsion.accelCount
                : parts.Propulsion.propulsionCount;
            float accelPer = Mathf.Max(0f, parts.Propulsion.accelerationCapPerExtraLevel);
            int extraLevelsNoAbility = ShipComponentExtraLevelMath.CountExtraLevels(shipLevel, 0, n);
            float afterExtra = accelL1 + accelPer * extraLevelsNoAbility;

            sb.Append("Primary Base  <color=#B8C8D8>").Append(FDetail(accelL1)).Append("</color>");
            if (extras > 0)
            {
                sb.Append(" <color=#888888>(+")
                    .Append(extras)
                    .Append(" extra parts)</color>");
            }

            sb.AppendLine();
            sb.Append("Extra Level  +").Append(FDetail(accelPer)).Append(" × ")
                .Append(extraLevelsNoAbility.ToString(CultureInfo.InvariantCulture))
                .Append(" (shipLv) → ").Append(FDetail(afterExtra)).AppendLine();

            ShipCargoMobilitySettings mobility = ShipCargoMobilitySettingsCache.ResolveOrDefault();
            float accelPenalty = mobility != null ? mobility.levelAccelPenaltyFractionPerLevel : 0f;
            float afterDrag = ShipPropulsionAggregation.ApplyShipLevelMobilityScale(
                afterExtra, perLvl, accelPenalty);
            if (perLvl > 0 && accelPenalty > 0.0001f && !Mathf.Approximately(afterDrag, afterExtra))
            {
                sb.Append("Level accel drag  −")
                    .Append(F0(accelPenalty * 100f))
                    .Append("%/Lv → ")
                    .Append(FDetail(afterDrag))
                    .AppendLine();
            }

            // --- Move Speed ability step (how +Accel per purchase is built) ---
            AppendMoveSpeedAbilityBreakdown(sb, parts, live, forAccel: true, moveL1);
            sb.Append("<b>Chassis Accel</b>  ").Append(FResult(live.ChassisAccel)).AppendLine();
        }

        /// <summary>
        /// Explains one Move Speed ability purchase: engines add Move PerExtra,
        /// thrusters add Accel PerExtra. Same purchase still raises both stats.
        /// </summary>
        /// <param name="forAccel">True = Accel/Lvl step; false = Move/Lvl step.</param>
        /// <param name="moveL1">Primary Base Move for fallback when PerExtraLevel is unset.</param>
        static void AppendMoveSpeedAbilityBreakdown(
            StringBuilder sb,
            in PartCache parts,
            in LiveContext live,
            bool forAccel,
            float moveL1)
        {
            sb.AppendLine(forAccel
                ? "<color=#AAAAAA>Move Speed ability: +1 Extra Level of each thruster’s Accel PerExtra.</color>"
                : "<color=#AAAAAA>Move Speed ability: +1 Extra Level of each engine’s Move PerExtra.</color>");

            float stepTotal = 0f;
            bool usedFallback = false;
            string unitLabel = forAccel ? "Accel/Lvl" : "Move/Lvl";
            ShipPropulsionAggregation.ClassifyPropulsionRoles(
                parts.Ids, out bool hasEngines, out bool hasThrusters);

            // --- Sum the owning role’s PerExtra (engines → Move, thrusters → Accel) ---
            if (parts.Valid && parts.Stats != null && parts.Ids != null)
            {
                for (int i = 0; i < parts.Ids.Count && i < parts.Stats.Count; i++)
                {
                    string id = parts.Ids[i];
                    bool include = forAccel
                        ? ShipPropulsionAggregation.ContributesAcceleration(id, hasThrusters)
                        : ShipPropulsionAggregation.ContributesMoveSpeed(id, hasEngines);
                    if (!include)
                        continue;

                    ShipComponentAbilityStats part = parts.Stats[i];
                    float authored;
                    if (forAccel)
                    {
                        authored = Mathf.Max(0f, part.accelerationCapPerExtraLevel);
                        if (authored <= 0.0001f && part.moveSpeedPerExtraLevel > 0.0001f)
                        {
                            authored = part.moveSpeedPerExtraLevel
                                * ShipPropulsionAggregation.SuggestedPropulsionAccelerationFractionOfMoveSpeed;
                        }
                    }
                    else
                    {
                        authored = Mathf.Max(0f, part.moveSpeedPerExtraLevel);
                    }

                    if (authored <= 0.0001f)
                        continue;

                    stepTotal += authored;
                    string name = ResolvePartName(
                        parts.Family,
                        parts.Ids[i]);
                    sb.Append(name).Append("  +").Append(FDetail(authored)).Append(" ").Append(unitLabel).AppendLine();
                }
            }

            if (stepTotal <= 0.0001f
                && parts.Valid
                && parts.Stats != null
                && parts.Propulsion.primaryIndex >= 0
                && parts.Propulsion.primaryIndex < parts.Stats.Count)
            {
                ShipComponentAbilityStats primary = parts.Stats[parts.Propulsion.primaryIndex];
                float authored;
                if (forAccel)
                {
                    authored = Mathf.Max(0f, primary.accelerationCapPerExtraLevel);
                    if (authored <= 0.0001f && primary.moveSpeedPerExtraLevel > 0.0001f)
                    {
                        authored = primary.moveSpeedPerExtraLevel
                            * ShipPropulsionAggregation.SuggestedPropulsionAccelerationFractionOfMoveSpeed;
                    }
                }
                else
                {
                    authored = Mathf.Max(0f, primary.moveSpeedPerExtraLevel);
                }

                if (authored > 0.0001f)
                {
                    stepTotal = authored;
                    string name = ResolvePartName(
                        parts.Family,
                        parts.Ids != null && parts.Propulsion.primaryIndex < parts.Ids.Count
                            ? parts.Ids[parts.Propulsion.primaryIndex]
                            : "Primary");
                    sb.Append("  • <color=#AAEEDD>").Append(name).Append("</color>");
                    sb.Append("  ").Append(FDetail(authored)).Append(" ").Append(unitLabel)
                        .Append(" = +").Append(FDetail(authored)).Append("/buy").AppendLine();
                }
            }

            // Prefer aggregated propulsion totals when present (matches motor apply).
            float aggregated = forAccel
                ? parts.Propulsion.accelerationCapPerExtraLevel
                : parts.Propulsion.moveSpeedPerExtraLevel;
            if (aggregated > 0.0001f)
                stepTotal = aggregated;

            // --- Fallback when no part authored PerExtraLevel (Scan fraction of pool) ---
            if (stepTotal <= 0.0001f)
            {
                usedFallback = true;
                ShipAttributeUpgradeLogic.ResolveMoveSpeedAbilitySteps(
                    BuildLevelOneSumForSteps(parts, moveL1, out _),
                    out float moveStep,
                    out float accelStep,
                    out _);
                stepTotal = forAccel ? accelStep : moveStep;
                float fracPct = ShipPropulsionAggregation.PropulsionPerLevelFractionOfBase * 100f;
                sb.Append("  <color=#888888>No authored PerExtraLevel — fallback ")
                    .Append(F0(fracPct))
                    .Append("% of primary Base → +")
                    .Append(FDetail(stepTotal))
                    .Append("/purchase</color>")
                    .AppendLine();
            }

            _ = usedFallback;
            int abilityLv = Mathf.Max(0, live.MoveSpeedAbilityLevel);
            float attrAdd = abilityLv * Mathf.Max(0f, stepTotal);
            string statWord = forAccel ? "Accel" : "Move";

            if (abilityLv > 0 && stepTotal > 0.0001f)
            {
                sb.Append("Purchased  Lv")
                    .Append(abilityLv)
                    .Append(" × +")
                    .Append(FDetail(stepTotal))
                    .Append(" ")
                    .Append(statWord)
                    .Append(" → +")
                    .Append(FResult(attrAdd))
                    .AppendLine();
            }
            else
            {
                sb.Append("Purchased  <color=#888888>0</color>  (step still +")
                    .Append(FDetail(stepTotal))
                    .Append(" ")
                    .Append(statWord)
                    .Append("/buy)")
                    .AppendLine();
            }
        }

        /// <summary>
        /// Minimal level-1 sum for <see cref="ShipAttributeUpgradeLogic.ResolveMoveSpeedAbilitySteps"/>
        /// fallbacks when PerExtraLevel fields are still 0.
        /// </summary>
        static ShipComponentAbilityStats BuildLevelOneSumForSteps(
            in PartCache parts,
            float moveL1,
            out float accelL1)
        {
            TryResolvePoolL1(parts, out float move, out accelL1, out _, out _);
            if (moveL1 > 0.01f)
                move = moveL1;

            return new ShipComponentAbilityStats
            {
                moveSpeed = move,
                accelerationCap = accelL1,
                moveSpeedPerExtraLevel = parts.Propulsion.moveSpeedPerExtraLevel,
                accelerationCapPerExtraLevel = parts.Propulsion.accelerationCapPerExtraLevel,
                extraSpeedEnergyDrain = 0f,
                extraSpeedEnergyDrainPerExtraLevel = 0f,
            };
        }

        /// <summary>
        /// Telemetry-style section title inside a READOUT banner.
        /// [TITAN-ORBIT] Matches ability-chip tip language from <see cref="ShipAbilityStatBreakdown"/>.
        /// </summary>
        static void AppendHeader(StringBuilder sb, string title)
        {
            ShipStatTooltipChrome.AppendSectionBanner(sb, "READOUT", "7EC8FF");
            sb.Append("<b><color=#E8F4FF>").Append(title).Append("</color></b>").AppendLine();
        }

        /// <summary>Moon-dock display name, or formatted component id.</summary>
        static string ResolvePartName(ShipFamilyDefinition family, string componentId)
        {
            if (family != null
                && family.TryGetComponentEntry(componentId, out ShipFamilyComponentEntry entry)
                && entry != null)
            {
                return ShipComponentStoreData.GetDisplayName(entry);
            }

            return ShipComponentStoreData.FormatComponentId(componentId);
        }

        /// <summary>
        /// Chassis rows are −1. Store rows copy the purchase family in the same
        /// order <see cref="ShipComponentStoreVisualScaleLogic.CollectExtraComponents"/> returned.
        /// </summary>
        static void FillComponentFleetFamilies(ref PartCache cache, List<int> extraFamilies)
        {
            int count = cache.Ids != null ? cache.Ids.Count : 0;
            if (cache.ComponentFleetFamilyIndex == null)
                cache.ComponentFleetFamilyIndex = new List<int>(count);
            else
                cache.ComponentFleetFamilyIndex.Clear();

            int extraStart = cache.StoreExtraStartIndex;
            int extraI = 0;
            for (int i = 0; i < count; i++)
            {
                if (extraStart != int.MaxValue && i >= extraStart
                    && extraFamilies != null && extraI < extraFamilies.Count)
                {
                    cache.ComponentFleetFamilyIndex.Add(extraFamilies[extraI]);
                    extraI++;
                }
                else
                {
                    cache.ComponentFleetFamilyIndex.Add(-1);
                }
            }
        }

        /// <summary>Stable hash of store ShipComponent rows for cache invalidation.</summary>
        static int ComputeStoreComponentHash(EntityManager em, Entity shipEntity)
        {
            if (!em.HasBuffer<EquippedEquipmentElement>(shipEntity))
                return 0;

            var buf = em.GetBuffer<EquippedEquipmentElement>(shipEntity);
            int hash = 17;
            for (int i = 0; i < buf.Length; i++)
            {
                var e = buf[i];
                if ((StoreItemType)e.ItemType != StoreItemType.ShipComponent)
                    continue;
                hash = hash * 31 + e.ComponentId.GetHashCode();
                hash = hash * 31 + e.ItemLevel;
                hash = hash * 31 + e.SourceFamilyConfigIndex;
            }

            return hash;
        }

        static string F0(float v) =>
            v.ToString("0", CultureInfo.InvariantCulture);

        /// <summary>
        /// Intermediate calc display — enough digits that part lines add to the step total.
        /// Math always uses full floats; this is display only.
        /// </summary>
        static string FDetail(float v) =>
            v.ToString("0.####", CultureInfo.InvariantCulture);

        /// <summary>Final / player-facing totals — up to 2 decimal places.</summary>
        static string FResult(float v) =>
            v.ToString("0.##", CultureInfo.InvariantCulture);

        /// <summary>[LEGACY name] Same as <see cref="FResult"/> — prefer FResult for new lines.</summary>
        static string F1(float v) => FResult(v);

        /// <summary>Always two fraction digits (mass weights, etc.).</summary>
        static string F2(float v) =>
            v.ToString("0.00", CultureInfo.InvariantCulture);
    }
}
