using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// One discovered <b>prefab asset</b> part name (family-prefixed, e.g. AstroEagle_Cockpit)
    /// and how stats / VFX / attribute mesh-scale treat it. Kept in step with the part prefabs by
    /// the editor's <c>ShipFamilyPartUpdater</c> (the Update Everything button).
    /// <para>
    /// <see cref="partType"/> is the <b>group</b> (mesh-scale bucket + which Part Profile seeds
    /// a new row). <see cref="additionalPartTypes"/> add more Part Profiles onto this same part
    /// (an engine mesh can also carry Thruster and Tail stats). <see cref="baseStats"/> is the
    /// master ability block for <b>this name only</b> — HyperFalcon_Cockpit and LightFox_Cockpit
    /// each keep their own numbers.
    /// </para>
    /// </summary>
    [Serializable]
    public class ShipFamilyPartNameMapping
    {
        /// <summary>Full prefab part id including family, e.g. SpaceExcalibur_Thrusters_Big.</summary>
        public string discoveredName;
        /// <summary>
        /// Asset GUIDs of the part prefabs behind this name (a mirrored copy counts as the same part).
        /// [UNITY] A prefab keeps its GUID when it is renamed, so this is how the updater knows that
        /// HyperFalcon_Weapon is the part that used to be HyperFalcon_Core. The game never reads it.
        /// </summary>
        [HideInInspector]
        public List<string> prefabGuids = new List<string>();
        /// <summary>
        /// Broad group key matching a Part Profile row (Engine, Thruster, Wing, Cockpit, Weapon, …).
        /// Also selects the attribute mesh-scale group at runtime.
        /// Extra stat groups belong in <see cref="additionalPartTypes"/> — they do not change the mesh group.
        /// </summary>
        [ShipFamilyPartType]
        public string partType = "Unmapped";
        /// <summary>
        /// More Part Profiles whose stats are added onto this part.
        /// Example: Engine plus Thruster (and Tail) when the hull has no separate thruster or tail mesh.
        /// </summary>
        [Tooltip("Extra Part Profiles added onto this part. Part Type above still picks the mesh-scale group.")]
        public List<string> additionalPartTypes = new List<string>();
        /// <summary>
        /// When false, the part gets zero ability stats (mass still comes from hierarchy scale).
        /// Use for covers / plates / holders that share a group for visual grow only.
        /// </summary>
        public bool contributesAbilityStats = true;
        /// <summary>When true, jet particles parent under matching mounts at runtime.</summary>
        public bool enablePropulsionVfx;
        /// <summary>Relative particle scale (Big ≈ 1.5, Tiny ≈ 0.45, default 1).</summary>
        public float propulsionVfxScale = 1f;
        /// <summary>Comma-separated family ids that contained this name.</summary>
        public string seenInFamilies = string.Empty;
        /// <summary>Optional designer note.</summary>
        public string notes = string.Empty;
        /// <summary>When false, the part is left out of its family's Components list.</summary>
        public bool includeInPopulate = true;
        /// <summary>
        /// Master ability stats for this part name. Seeded from the Part Profile (version-adjusted)
        /// the first time stats are applied to a ship component with this id. Later edits here
        /// change only this part.
        /// </summary>
        [Tooltip("Master stats for this part only. Recalculate copies these onto the matching ship component.")]
        public ShipComponentAbilityStats baseStats;
        /// <summary>
        /// True after <see cref="baseStats"/> has been written from a Part Profile apply or a hand edit.
        /// While false, apply still reads the shared Part Profile and then stamps this row.
        /// </summary>
        public bool hasBaseStats;

        /// <summary>
        /// True when this row should not receive ability stats.
        /// Ignore always wins. Unmapped / empty counts only when no extra part type is set.
        /// </summary>
        public bool IsUnmappedOrIgnore
        {
            get
            {
                if (string.Equals(partType, ShipFamilyPartTypes.Ignore, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (ShipFamilyPartTypes.IsContributingProfile(partType))
                    return false;
                return !HasAdditionalContributingPartType();
            }
        }

        /// <summary>True when <see cref="additionalPartTypes"/> contains a real Part Profile.</summary>
        public bool HasAdditionalContributingPartType()
        {
            if (additionalPartTypes == null)
                return false;
            for (int i = 0; i < additionalPartTypes.Count; i++)
            {
                if (ShipFamilyPartTypes.IsContributingProfile(additionalPartTypes[i]))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True when this part should keep turn stats from a Thruster or Tail profile,
        /// including an engine mesh that also lists one of those types.
        /// </summary>
        public bool ContributesTurnStats()
        {
            if (ShipFamilyPartTypes.ContributesTurn(partType))
                return true;
            if (additionalPartTypes == null)
                return false;
            for (int i = 0; i < additionalPartTypes.Count; i++)
            {
                if (ShipFamilyPartTypes.ContributesTurn(additionalPartTypes[i]))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Writes the primary type, then each extra type, into <paramref name="dest"/>.
        /// Skips Unmapped, Ignore, blanks, and duplicates. Primary is normalized with the part name
        /// so legacy Engine/Thrust still splits. Extra types are not rewritten from the part name.
        /// </summary>
        public int CollectContributingPartTypes(List<string> dest)
        {
            if (dest == null)
                return 0;
            dest.Clear();
            AddContributingType(dest, partType, discoveredName);
            if (additionalPartTypes == null)
                return dest.Count;
            for (int i = 0; i < additionalPartTypes.Count; i++)
                AddContributingType(dest, additionalPartTypes[i], null);
            return dest.Count;
        }

        static void AddContributingType(List<string> dest, string raw, string componentIdOrName)
        {
            if (!ShipFamilyPartTypes.IsContributingProfile(raw))
                return;
            string normalized = ShipFamilyPartTypes.Normalize(raw.Trim(), componentIdOrName);
            if (!ShipFamilyPartTypes.IsContributingProfile(normalized))
                return;
            for (int i = 0; i < dest.Count; i++)
            {
                if (string.Equals(dest[i], normalized, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            dest.Add(normalized);
        }
    }

    /// <summary>
    /// Per-part-type base + per-version increment used when Scan / Recalculate writes component stats.
    /// Formula: <c>vN = baseAtVersion1 + (N-1) * perVersionIncrement</c> for each non-zero field.
    /// </summary>
    [Serializable]
    public class ShipFamilyPartCalcProfile
    {
        [ShipFamilyPartType(includeUnmappedAndIgnore: false)]
        public string partType = "Engine";
        public List<ShipComponentStatCategory> defaultCategories = new List<ShipComponentStatCategory>();
        public ShipComponentAbilityStats baseAtVersion1;
        public ShipComponentAbilityStats perVersionIncrement;
        /// <summary>When &gt; 0, overrides global per-level fraction for *PerLevel fields.</summary>
        public float perLevelFractionOverride;

        /// <summary>Builds stats for a version tier (1-based).</summary>
        public ShipComponentAbilityStats EvaluateAtVersion(int version)
        {
            int v = Mathf.Max(1, version);
            float steps = v - 1;
            var s = new ShipComponentAbilityStats();
            AddScaled(ref s, baseAtVersion1, 1f);
            AddScaled(ref s, perVersionIncrement, steps);

            // [TITAN-ORBIT] Weapons never grow fire rate per ship level — keep authored rate flat.
            if (ShipFamilyPartTypes.IsWeapon(partType))
                s.fireRatePerExtraLevel = 0f;

            return s;
        }

        /// <summary>
        /// Effective fraction used when *PerLevel fields are still zero (override, propulsion 0.2, else 0.25).
        /// </summary>
        public float ResolvePerLevelFraction()
        {
            if (perLevelFractionOverride > 0.0001f)
                return perLevelFractionOverride;
            return IsPropulsionPartType(partType)
                ? ShipPropulsionAggregation.PropulsionPerLevelFractionOfBase
                : ShipPropulsionAggregation.PerLevelFractionOfBase;
        }

        /// <summary>
        /// Opt-in: writes *PerLevel = base × fraction where PerLevel is still 0.
        /// Used by Create Default Profile and the Inspector fill button — never on every draw or Scan,
        /// so designers can author 0 to mean no extra-level growth.
        /// </summary>
        public void EnsureAuthoredPerLevelFilled()
        {
            float frac = ResolvePerLevelFraction();
            FillPerLevelIfZero(ref baseAtVersion1, frac);
            FillPerLevelIfZero(ref perVersionIncrement, frac);

            // [TITAN-ORBIT] Weapons never grow fire rate per ship level.
            if (ShipFamilyPartTypes.IsWeapon(partType))
            {
                baseAtVersion1.fireRatePerExtraLevel = 0f;
                perVersionIncrement.fireRatePerExtraLevel = 0f;
            }
        }

        static bool IsPropulsionPartType(string type) => ShipFamilyPartTypes.IsPropulsion(type);

        static void AddScaled(ref ShipComponentAbilityStats target, ShipComponentAbilityStats source, float factor)
        {
            if (factor == 0f)
                return;
            target.firePower += source.firePower * factor;
            target.firePowerPerExtraLevel += source.firePowerPerExtraLevel * factor;
            target.bulletSpeed += source.bulletSpeed * factor;
            target.bulletSpeedPerExtraLevel += source.bulletSpeedPerExtraLevel * factor;
            target.bulletRange += source.bulletRange * factor;
            target.bulletRangePerExtraLevel += source.bulletRangePerExtraLevel * factor;
            target.fireRate += source.fireRate * factor;
            target.fireRatePerExtraLevel += source.fireRatePerExtraLevel * factor;
            target.rammingPower += source.rammingPower * factor;
            target.rammingPowerPerExtraLevel += source.rammingPowerPerExtraLevel * factor;
            target.healthCap += source.healthCap * factor;
            target.healthCapPerExtraLevel += source.healthCapPerExtraLevel * factor;
            target.healthRegen += source.healthRegen * factor;
            target.healthRegenPerExtraLevel += source.healthRegenPerExtraLevel * factor;
            target.energyCap += source.energyCap * factor;
            target.energyCapPerExtraLevel += source.energyCapPerExtraLevel * factor;
            target.energyRegen += source.energyRegen * factor;
            target.energyRegenPerExtraLevel += source.energyRegenPerExtraLevel * factor;
            target.moveSpeed += source.moveSpeed * factor;
            target.moveSpeedPerExtraLevel += source.moveSpeedPerExtraLevel * factor;
            target.accelerationCap += source.accelerationCap * factor;
            target.accelerationCapPerExtraLevel += source.accelerationCapPerExtraLevel * factor;
            // OVERDRIVE knobs: take max (same rule as AbilityStatsMath.Add).
            float esp = source.extraSpeedPercent * factor;
            if (esp > target.extraSpeedPercent) target.extraSpeedPercent = esp;
            float espPl = source.extraSpeedPercentPerExtraLevel * factor;
            if (espPl > target.extraSpeedPercentPerExtraLevel) target.extraSpeedPercentPerExtraLevel = espPl;
            float esep = source.extraSpeedEnergyDrain * factor;
            if (esep > target.extraSpeedEnergyDrain) target.extraSpeedEnergyDrain = esep;
            float esepPl = source.extraSpeedEnergyDrainPerExtraLevel * factor;
            if (esepPl > target.extraSpeedEnergyDrainPerExtraLevel) target.extraSpeedEnergyDrainPerExtraLevel = esepPl;
            target.turnSpeed += source.turnSpeed * factor;
            target.turnSpeedPerExtraLevel += source.turnSpeedPerExtraLevel * factor;
            target.maxGems += source.maxGems * factor;
            target.maxGemsPerExtraLevel += source.maxGemsPerExtraLevel * factor;
            target.tractorBeamDistance += source.tractorBeamDistance * factor;
            target.tractorBeamDistancePerExtraLevel += source.tractorBeamDistancePerExtraLevel * factor;
            target.tractorBeamPower += source.tractorBeamPower * factor;
            target.tractorBeamPowerPerExtraLevel += source.tractorBeamPowerPerExtraLevel * factor;
            target.maxPeople += source.maxPeople * factor;
            target.maxPeoplePerExtraLevel += source.maxPeoplePerExtraLevel * factor;
        }

        /// <summary>
        /// Fills each <c>*PerExtraLevel</c> from its base × <paramref name="frac"/> when still zero.
        /// Opt-in only (new profiles / fill button). 0 is a valid authored value elsewhere.
        /// </summary>
        public static void FillPerLevelIfZero(ref ShipComponentAbilityStats s, float frac)
        {
            if (s.firePowerPerExtraLevel == 0f && s.firePower != 0f) s.firePowerPerExtraLevel = s.firePower * frac;
            if (s.bulletSpeedPerExtraLevel == 0f && s.bulletSpeed != 0f) s.bulletSpeedPerExtraLevel = s.bulletSpeed * frac;
            if (s.bulletRangePerExtraLevel == 0f && s.bulletRange != 0f) s.bulletRangePerExtraLevel = s.bulletRange * frac;
            if (s.fireRatePerExtraLevel == 0f && s.fireRate != 0f) s.fireRatePerExtraLevel = s.fireRate * frac;
            if (s.rammingPowerPerExtraLevel == 0f && s.rammingPower != 0f) s.rammingPowerPerExtraLevel = s.rammingPower * frac;
            if (s.healthCapPerExtraLevel == 0f && s.healthCap != 0f) s.healthCapPerExtraLevel = s.healthCap * frac;
            if (s.healthRegenPerExtraLevel == 0f && s.healthRegen != 0f) s.healthRegenPerExtraLevel = s.healthRegen * frac;
            if (s.energyCapPerExtraLevel == 0f && s.energyCap != 0f) s.energyCapPerExtraLevel = s.energyCap * frac;
            if (s.energyRegenPerExtraLevel == 0f && s.energyRegen != 0f) s.energyRegenPerExtraLevel = s.energyRegen * frac;
            if (s.moveSpeedPerExtraLevel == 0f && s.moveSpeed != 0f) s.moveSpeedPerExtraLevel = s.moveSpeed * frac;
            if (s.accelerationCapPerExtraLevel == 0f && s.accelerationCap != 0f)
                s.accelerationCapPerExtraLevel = s.accelerationCap * frac;
            // [TITAN-ORBIT] ExtraSpeedPercent ability step stays 0 unless designers author a step.
            // ExtraSpeedEnergyDrain PerExtraLevel follows moveSpeed fraction (Move Speed HUD).
            if (s.extraSpeedEnergyDrainPerExtraLevel == 0f && s.extraSpeedEnergyDrain != 0f)
                s.extraSpeedEnergyDrainPerExtraLevel = s.extraSpeedEnergyDrain * frac;
            if (s.turnSpeedPerExtraLevel == 0f && s.turnSpeed != 0f) s.turnSpeedPerExtraLevel = s.turnSpeed * frac;
            if (s.maxGemsPerExtraLevel == 0f && s.maxGems != 0f) s.maxGemsPerExtraLevel = s.maxGems * frac;
            if (s.tractorBeamDistancePerExtraLevel == 0f && s.tractorBeamDistance != 0f)
                s.tractorBeamDistancePerExtraLevel = s.tractorBeamDistance * frac;
            if (s.tractorBeamPowerPerExtraLevel == 0f && s.tractorBeamPower != 0f)
                s.tractorBeamPowerPerExtraLevel = s.tractorBeamPower * frac;
            // [TITAN-ORBIT] No RoundToInt — small bases (e.g. maxPeople=2 × 0.25) must stay fractional
            // so attribute mesh grow and Scan curves keep the true percent-of-base step.
            if (s.maxPeoplePerExtraLevel == 0f && s.maxPeople != 0f)
                s.maxPeoplePerExtraLevel = s.maxPeople * frac;
        }
    }

    /// <summary>
    /// Project-wide shared asset: discovered component name inventory (each row holds that
    /// part's master <see cref="ShipFamilyPartNameMapping.baseStats"/>), AI-assisted classification,
    /// per-name propulsion VFX flags/scales, part-type calc profiles that seed a name mapping
    /// which does not yet have its own block, and the global attribute mesh-grow dampener
    /// (<see cref="globalUpgradeScaleMultiplier"/>).
    /// Place under Resources as <c>ShipFamilyPartCalcProfileSet</c> for runtime VFX fallback.
    /// </summary>
    [CreateAssetMenu(
        fileName = "ShipFamilyPartCalcProfileSet",
        menuName = "Titan Orbit/Ship Family Part Calc Profile Set")]
    public class ShipFamilyPartCalcProfileSet : ScriptableObject
    {
        public const string ResourcesAssetName = "ShipFamilyPartCalcProfileSet";

        /// <summary>Default global mesh-grow dampener when the field is unset / missing on old assets.</summary>
        public const float DefaultGlobalUpgradeScaleMultiplier = 0.25f;

        static readonly Regex FirstDigitRegex = new Regex(@"\d+", RegexOptions.Compiled);

        [Header("Attribute mesh grow (presentation)")]
        [Tooltip(
            "GlobalUpgradeScaleMultiplier — multiplies ALL ship-level and bottom-bar upgrade mesh growth on every " +
            "component (after per-part 1/N sharing). 1 = full growth, 0.25 = 25% of that growth, 0 = no grow. " +
            "Does not affect combat stats.")]
        [Range(0f, 2f)]
        public float globalUpgradeScaleMultiplier = DefaultGlobalUpgradeScaleMultiplier;

        [Header("Name inventory — one row per unique family-prefixed prefab part name")]
        [Tooltip("One row per prefab part id. partType is the group. baseStats is the master stat block for that part only (HyperFalcon_Cockpit and LightFox_Cockpit are independent).")]
        public List<ShipFamilyPartNameMapping> nameMappings = new List<ShipFamilyPartNameMapping>();

        [Header("Part Profiles — Cockpit, Weapons, Wing, Engine, Thruster, Tail, Hull")]
        [Tooltip("Template stats per group. Seeds a Name Mapping that does not yet have base stats. Editing a profile does not change mappings that already have their own block. Version digits in the name pick the tier when seeding. Engine = power plant. Thruster = maneuver jets.")]
        public List<ShipFamilyPartCalcProfile> partProfiles = new List<ShipFamilyPartCalcProfile>();

        [NonSerialized] Dictionary<string, ShipFamilyPartNameMapping> _nameLookup;
        [NonSerialized] Dictionary<string, ShipFamilyPartCalcProfile> _profileLookup;

        /// <summary>Loads the Resources asset, or null when missing.</summary>
        public static ShipFamilyPartCalcProfileSet LoadShared()
        {
            return Resources.Load<ShipFamilyPartCalcProfileSet>(ResourcesAssetName);
        }

        /// <summary>Invalidates dictionaries after editor edits.</summary>
        public void InvalidateLookups()
        {
            _nameLookup = null;
            _profileLookup = null;
        }

        void EnsureNameLookup()
        {
            if (_nameLookup != null)
                return;
            _nameLookup = new Dictionary<string, ShipFamilyPartNameMapping>(StringComparer.OrdinalIgnoreCase);
            if (nameMappings == null)
                return;
            for (int i = 0; i < nameMappings.Count; i++)
            {
                var m = nameMappings[i];
                if (m == null || string.IsNullOrWhiteSpace(m.discoveredName))
                    continue;
                _nameLookup[m.discoveredName.Trim()] = m;
            }
        }

        void EnsureProfileLookup()
        {
            if (_profileLookup != null)
                return;
            _profileLookup = new Dictionary<string, ShipFamilyPartCalcProfile>(StringComparer.OrdinalIgnoreCase);
            if (partProfiles == null)
                return;
            for (int i = 0; i < partProfiles.Count; i++)
            {
                var p = partProfiles[i];
                if (p == null || string.IsNullOrWhiteSpace(p.partType))
                    continue;
                _profileLookup[p.partType.Trim()] = p;
            }
        }

        /// <summary>Looks up a mapping by discovered name or alias-resolved key.</summary>
        public bool TryGetNameMapping(string componentIdOrDiscovered, out ShipFamilyPartNameMapping mapping)
        {
            EnsureNameLookup();
            mapping = null;
            if (string.IsNullOrWhiteSpace(componentIdOrDiscovered))
                return false;

            string key = ShipFamilyDefinition.NormalizeComponentId(componentIdOrDiscovered);
            if (_nameLookup.TryGetValue(key, out mapping))
                return true;

            // Family-prefixed id: retry aliases / digit-stripped keys under the same family.
            if (TrySplitFamilyPrefixedPart(key, out string familyId, out string rest))
            {
                string familyAlias = ShipFamilyComponentPartKey.ResolveAliasKey(rest);
                if (!string.IsNullOrEmpty(familyAlias)
                    && _nameLookup.TryGetValue(familyId + "_" + familyAlias, out mapping))
                    return true;

                string familyBase = ShipFamilyComponentPartKey.GetBasePartKey(rest);
                if (!string.IsNullOrEmpty(familyBase)
                    && _nameLookup.TryGetValue(familyId + "_" + familyBase, out mapping))
                    return true;
            }

            // Try alias canonical (Thrusters_Big) then base key without trailing digits.
            string alias = ShipFamilyComponentPartKey.ResolveAliasKey(key);
            if (!string.IsNullOrEmpty(alias) && _nameLookup.TryGetValue(alias, out mapping))
                return true;

            string baseKey = ShipFamilyComponentPartKey.GetBasePartKey(key);
            return !string.IsNullOrEmpty(baseKey) && _nameLookup.TryGetValue(baseKey, out mapping);
        }

        /// <summary>
        /// Splits <c>FamilyId_Part</c> on the first underscore. Used only as a lookup fallback —
        /// Discover stores the full name.
        /// </summary>
        static bool TrySplitFamilyPrefixedPart(string componentId, out string familyId, out string rest)
        {
            familyId = string.Empty;
            rest = string.Empty;
            if (string.IsNullOrEmpty(componentId))
                return false;
            int underscore = componentId.IndexOf('_');
            if (underscore <= 0 || underscore >= componentId.Length - 1)
                return false;
            familyId = componentId.Substring(0, underscore);
            rest = componentId.Substring(underscore + 1);
            return !string.IsNullOrWhiteSpace(familyId) && !string.IsNullOrWhiteSpace(rest);
        }

        /// <summary>Resolves canonical part type for stats: mapping wins, else keyword heuristic.</summary>
        public string ResolvePartType(string componentId)
        {
            if (TryGetNameMapping(componentId, out ShipFamilyPartNameMapping mapping)
                && mapping != null
                && !string.IsNullOrWhiteSpace(mapping.partType)
                && !string.Equals(mapping.partType, "Unmapped", StringComparison.OrdinalIgnoreCase))
            {
                return ShipFamilyPartTypes.Normalize(mapping.partType.Trim(), componentId);
            }

            return ShipComponentAbilityStats.ResolvePartTypeForSuggestedStats(componentId);
        }

        /// <summary>True when this component id should spawn propulsion particles.</summary>
        public bool ShouldEnablePropulsionVfx(string componentId, out float scale)
        {
            scale = 1f;
            if (TryGetNameMapping(componentId, out ShipFamilyPartNameMapping mapping) && mapping != null)
            {
                scale = mapping.propulsionVfxScale > 0.0001f ? mapping.propulsionVfxScale : 1f;
                return mapping.enablePropulsionVfx;
            }

            // Fallback: Thruster-profile mounts get VFX; cosmetics stay dark.
            string type = ResolvePartType(componentId);
            if (!ShipFamilyPartTypes.IsThrusterProfile(type) || IsCosmeticPartName(componentId))
                return false;

            return true;
        }

        /// <summary>
        /// Rewrites legacy partType labels on every mapping, then sorts Name Mappings A→Z.
        /// </summary>
        public int NormalizeMappedPartTypesAndSort()
        {
            int changed = 0;
            if (nameMappings != null)
            {
                for (int i = 0; i < nameMappings.Count; i++)
                {
                    var m = nameMappings[i];
                    if (m == null || string.IsNullOrWhiteSpace(m.partType))
                        continue;
                    if (string.Equals(m.partType, ShipFamilyPartTypes.Unmapped, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(m.partType, ShipFamilyPartTypes.Ignore, StringComparison.OrdinalIgnoreCase))
                    {
                        changed += NormalizeAdditionalPartTypes(m);
                        continue;
                    }

                    string next = ShipFamilyPartTypes.Normalize(m.partType, m.discoveredName);
                    if (!string.Equals(m.partType, next, StringComparison.Ordinal))
                    {
                        m.partType = next;
                        changed++;
                    }

                    changed += NormalizeAdditionalPartTypes(m);
                }
            }

            SortNameMappingsAlphabetically();
            InvalidateLookups();
            return changed;
        }

        /// <summary>
        /// Canonicalizes extra part types. Drops blanks, Unmapped, Ignore, and copies of the primary type.
        /// </summary>
        static int NormalizeAdditionalPartTypes(ShipFamilyPartNameMapping mapping)
        {
            if (mapping?.additionalPartTypes == null || mapping.additionalPartTypes.Count == 0)
                return 0;

            int changed = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (ShipFamilyPartTypes.IsContributingProfile(mapping.partType))
                seen.Add(ShipFamilyPartTypes.Normalize(mapping.partType.Trim(), mapping.discoveredName));

            for (int i = mapping.additionalPartTypes.Count - 1; i >= 0; i--)
            {
                string raw = mapping.additionalPartTypes[i];
                if (!ShipFamilyPartTypes.IsContributingProfile(raw))
                {
                    mapping.additionalPartTypes.RemoveAt(i);
                    changed++;
                    continue;
                }

                string next = ShipFamilyPartTypes.Normalize(raw.Trim(), null);
                if (!ShipFamilyPartTypes.IsContributingProfile(next) || !seen.Add(next))
                {
                    mapping.additionalPartTypes.RemoveAt(i);
                    changed++;
                    continue;
                }

                if (!string.Equals(raw, next, StringComparison.Ordinal))
                {
                    mapping.additionalPartTypes[i] = next;
                    changed++;
                }
            }

            return changed;
        }

        /// <summary>Sorts <see cref="nameMappings"/> by discoveredName (case-insensitive).</summary>
        public void SortNameMappingsAlphabetically()
        {
            if (nameMappings == null || nameMappings.Count < 2)
                return;
            nameMappings.Sort((a, b) =>
            {
                string an = a != null ? a.discoveredName : string.Empty;
                string bn = b != null ? b.discoveredName : string.Empty;
                return string.Compare(an, bn, StringComparison.OrdinalIgnoreCase);
            });
            InvalidateLookups();
        }

        /// <summary>Looks up a calc profile by part type string.</summary>
        public bool TryGetProfile(string partType, out ShipFamilyPartCalcProfile profile)
        {
            EnsureProfileLookup();
            profile = null;
            if (string.IsNullOrWhiteSpace(partType))
                return false;
            return _profileLookup.TryGetValue(partType.Trim(), out profile);
        }

        /// <summary>First digit in the part suffix (after FamilyId_), or 1.</summary>
        public static int ExtractVersion(string componentId)
        {
            if (string.IsNullOrEmpty(componentId))
                return 1;
            string source = componentId;
            if (TrySplitFamilyPrefixedPart(
                    ShipFamilyDefinition.NormalizeComponentId(componentId),
                    out _,
                    out string rest)
                && !string.IsNullOrEmpty(rest))
                source = rest;
            Match m = FirstDigitRegex.Match(source);
            if (!m.Success)
                return 1;
            return int.TryParse(m.Value, out int v) ? Mathf.Max(1, v) : 1;
        }

        /// <summary>
        /// True when this component should receive ability stats from its Part Profile.
        /// Covers / plates / holders stay in the group for mesh scale but return false here.
        /// </summary>
        public bool ContributesAbilityStats(string componentId)
        {
            if (TryGetNameMapping(componentId, out ShipFamilyPartNameMapping mapping) && mapping != null)
                return mapping.contributesAbilityStats;
            return !IsCosmeticPartName(componentId);
        }

        /// <summary>
        /// Part type used when writing component categories: mapping group, else name heuristic.
        /// </summary>
        public string ResolveAuthoringPartType(string componentId)
        {
            string partType = ResolvePartType(componentId);
            if (string.IsNullOrEmpty(partType)
                || string.Equals(partType, ShipFamilyPartTypes.Unmapped, StringComparison.OrdinalIgnoreCase))
                partType = ShipFamilyPartTypes.InferFromComponentName(componentId);
            else
                partType = ShipFamilyPartTypes.Normalize(partType, componentId);
            return partType;
        }

        /// <summary>
        /// Stat categories a part type gives its parts: the Default Categories list on its Part
        /// Profile. The built-in list is only for a type with no profile or an empty list, which is
        /// also what the Inspector shows then.
        /// </summary>
        /// <param name="partType">Part type, such as Wing.</param>
        /// <param name="componentId">Optional part name, for the built-in list's Engine or Thruster check.</param>
        /// <returns>A new list, safe to change.</returns>
        public List<ShipComponentStatCategory> GetPartTypeCategories(string partType, string componentId = null)
        {
            if (TryGetProfile(ShipFamilyPartTypes.Normalize(partType, componentId), out ShipFamilyPartCalcProfile profile)
                && profile?.defaultCategories != null
                && profile.defaultCategories.Count > 0)
            {
                // [UNITY] The list's + button copies the last row, so a category can be in there twice.
                var categories = new List<ShipComponentStatCategory>(profile.defaultCategories.Count);
                for (int i = 0; i < profile.defaultCategories.Count; i++)
                {
                    if (!categories.Contains(profile.defaultCategories[i]))
                        categories.Add(profile.defaultCategories[i]);
                }

                return categories;
            }

            return ShipFamilyComponentPartKey.InferDefaultStatCategoriesForPartType(partType, componentId);
        }

        /// <summary>
        /// Stat categories Recalculate / Scan write for this part. Empty for cosmetics.
        /// </summary>
        public List<ShipComponentStatCategory> GetAuthoringCategories(string componentId)
        {
            if (!ContributesAbilityStats(componentId))
                return new List<ShipComponentStatCategory>();

            string partType = ResolveAuthoringPartType(componentId);
            List<ShipComponentStatCategory> categories = GetPartTypeCategories(partType, componentId);
            if (categories == null || categories.Count == 0)
                categories = ShipFamilyComponentPartKey.InferDefaultStatCategories(componentId);
            if (categories == null)
                categories = new List<ShipComponentStatCategory>();

            // Extra part types add their categories (Thruster/Tail stay on Movement; Wing adds Capacity).
            if (TryGetNameMapping(componentId, out ShipFamilyPartNameMapping mapping)
                && mapping?.additionalPartTypes != null)
            {
                for (int i = 0; i < mapping.additionalPartTypes.Count; i++)
                    ShipFamilyComponentPartKey.UnionCategoriesForPartType(
                        categories, mapping.additionalPartTypes[i]);
            }

            return categories;
        }

        /// <summary>
        /// Ability stats from the shared Part Profile only (version digit in the name picks the tier).
        /// Does not read <see cref="ShipFamilyPartNameMapping.baseStats"/>.
        /// </summary>
        public ShipComponentAbilityStats EvaluatePartProfileStats(
            string componentId,
            IReadOnlyList<ShipComponentStatCategory> categories)
        {
            if (!ContributesAbilityStats(componentId))
                return default;

            // Several part types: add each profile's own fields (Engine move/energy + Thruster accel/turn).
            if (TryGetNameMapping(componentId, out ShipFamilyPartNameMapping mapping)
                && mapping != null
                && mapping.HasAdditionalContributingPartType())
            {
                var types = new List<string>(4);
                if (mapping.CollectContributingPartTypes(types) == 0)
                    return default;

                int combinedVersion = ExtractVersion(componentId);
                ShipComponentAbilityStats combined = default;
                for (int i = 0; i < types.Count; i++)
                {
                    ShipComponentAbilityStats part = EvaluateSinglePartProfile(types[i], combinedVersion);
                    combined = i == 0
                        ? part
                        : ShipComponentAbilityStatsMath.Add(combined, part);
                }

                return combined;
            }

            string partType = ResolvePartType(componentId);
            int version = ExtractVersion(componentId);
            if (categories == null || categories.Count == 0)
                categories = GetAuthoringCategories(componentId);

            ShipComponentAbilityStats merged;
            if (TryGetProfile(partType, out ShipFamilyPartCalcProfile profile) && profile != null)
                merged = profile.EvaluateAtVersion(version);
            else
                merged = SeedStatsHeuristic(partType, version, categories);

            return ShipComponentAbilityStats.KeepOnlyAuthoringFields(merged, categories, componentId);
        }

        /// <summary>
        /// One Part Profile at <paramref name="version"/>, limited to the fields that type authors.
        /// Does not use the part name, so a Thruster extra on an engine id still contributes accel and turn.
        /// </summary>
        ShipComponentAbilityStats EvaluateSinglePartProfile(string partType, int version)
        {
            ShipComponentAbilityStats raw;
            if (TryGetProfile(partType, out ShipFamilyPartCalcProfile profile) && profile != null)
                raw = profile.EvaluateAtVersion(version);
            else
                raw = SeedStatsHeuristic(partType, version, null);

            string[] fields = ShipFamilyComponentPartKey.GetAuthoringStatFieldNamesForExplicitPartType(partType);
            return ShipComponentAbilityStats.KeepOnlyFieldNames(raw, fields);
        }

        /// <summary>
        /// Ability stats for a component. A name mapping that already has
        /// <see cref="ShipFamilyPartNameMapping.baseStats"/> is the master for that part.
        /// Otherwise the shared Part Profile is evaluated (and apply should stamp the mapping).
        /// Cosmetics get zeros.
        /// </summary>
        public ShipComponentAbilityStats SuggestStatsForComponent(
            string componentId,
            IReadOnlyList<ShipComponentStatCategory> categories)
        {
            if (!ContributesAbilityStats(componentId))
                return default;

            bool widenForExtraTypes = TryGetNameMapping(componentId, out ShipFamilyPartNameMapping mapping)
                && mapping != null
                && mapping.HasAdditionalContributingPartType();
            if (widenForExtraTypes || categories == null || categories.Count == 0)
                categories = GetAuthoringCategories(componentId);

            // --- Per-part master: HyperFalcon_Cockpit does not share numbers with LightFox_Cockpit ---
            if (mapping != null
                && mapping.hasBaseStats
                && mapping.contributesAbilityStats)
            {
                return ShipComponentAbilityStats.KeepOnlyAuthoringFields(
                    mapping.baseStats, categories, componentId);
            }

            return EvaluatePartProfileStats(componentId, categories);
        }

        /// <summary>
        /// Writes the stats just applied to a ship component onto that part's name mapping.
        /// Rows that already have base stats are left alone so a hand edit stays the master.
        /// </summary>
        /// <returns>True when this call stored a new block.</returns>
        public bool TryWriteAppliedBaseStats(string componentId, ShipComponentAbilityStats appliedStats)
        {
            if (!TryGetNameMapping(componentId, out ShipFamilyPartNameMapping mapping) || mapping == null)
                return false;
            if (mapping.IsUnmappedOrIgnore || !mapping.contributesAbilityStats || mapping.hasBaseStats)
                return false;

            mapping.baseStats = appliedStats;
            mapping.hasBaseStats = true;
            return true;
        }

        /// <summary>Copies Part Profile stats onto one name mapping, looked up by discovered name.</summary>
        public bool SeedNameMappingBaseStats(string discoveredName, bool overwrite)
        {
            if (!TryGetNameMapping(discoveredName, out ShipFamilyPartNameMapping mapping) || mapping == null)
                return false;
            if (!TrySeedMappingFromPartProfile(mapping, overwrite))
                return false;
            InvalidateLookups();
            return true;
        }

        bool TrySeedMappingFromPartProfile(ShipFamilyPartNameMapping mapping, bool overwrite)
        {
            if (mapping == null || mapping.IsUnmappedOrIgnore || !mapping.contributesAbilityStats)
                return false;
            if (mapping.hasBaseStats && !overwrite)
                return false;
            if (string.IsNullOrWhiteSpace(mapping.discoveredName))
                return false;

            List<ShipComponentStatCategory> categories = GetAuthoringCategories(mapping.discoveredName);
            mapping.baseStats = EvaluatePartProfileStats(mapping.discoveredName, categories);
            mapping.hasBaseStats = true;
            return true;
        }

        /// <summary>
        /// Cover / Place / Plate / Holder / ThrustCover — share a gameplay group for mesh grow,
        /// but must not get jet VFX or ability stats by default.
        /// </summary>
        public static bool IsCosmeticPartName(string componentId)
        {
            if (string.IsNullOrWhiteSpace(componentId))
                return false;
            string n = ShipFamilyDefinition.NormalizeComponentId(componentId);
            if (string.IsNullOrEmpty(n))
                return false;
            return n.IndexOf("Cover", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Place", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Plate", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Holder", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Merges a discovered prefab part name into <see cref="nameMappings"/>.
        /// <para>
        /// [TITAN-ORBIT] Additive only: if the name already exists, we only append
        /// <see cref="ShipFamilyPartNameMapping.seenInFamilies"/> — partType, VFX flags, notes,
        /// and includeInPopulate are never overwritten. New names start as Unmapped (plus known-name seeds).
        /// </para>
        /// </summary>
        /// <param name="discoveredName">Full prefab part id including family (FamilyId_Part).</param>
        /// <param name="familyId">Optional family folder id recorded on seenInFamilies.</param>
        /// <returns>Existing or newly created mapping, or null if the name is empty.</returns>
        public ShipFamilyPartNameMapping MergeDiscoveredName(string discoveredName, string familyId)
        {
            if (nameMappings == null)
                nameMappings = new List<ShipFamilyPartNameMapping>();

            string key = ShipFamilyDefinition.NormalizeComponentId(discoveredName);
            if (string.IsNullOrEmpty(key))
                return null;

            // --- Existing row: preserve classification; only note which family also uses it ---
            for (int i = 0; i < nameMappings.Count; i++)
            {
                var existing = nameMappings[i];
                if (existing == null)
                    continue;
                if (!string.Equals(existing.discoveredName, key, StringComparison.OrdinalIgnoreCase))
                    continue;

                AppendSeenFamily(existing, familyId);
                InvalidateLookups();
                return existing;
            }

            // --- New row: Unmapped inventory entry (+ seed defaults for well-known names) ---
            var created = new ShipFamilyPartNameMapping
            {
                discoveredName = key,
                partType = "Unmapped",
                contributesAbilityStats = true,
                enablePropulsionVfx = false,
                propulsionVfxScale = 1f,
                includeInPopulate = true,
                additionalPartTypes = new List<string>(),
            };
            AppendSeenFamily(created, familyId);
            // Seed known specials from aliases / plan examples (first discover only).
            ApplySeedDefaultsForKnownName(created, familyId);
            nameMappings.Add(created);
            InvalidateLookups();
            return created;
        }

        static void AppendSeenFamily(ShipFamilyPartNameMapping mapping, string familyId)
        {
            if (mapping == null || string.IsNullOrWhiteSpace(familyId))
                return;
            string fid = familyId.Trim();
            if (string.IsNullOrEmpty(mapping.seenInFamilies))
            {
                mapping.seenInFamilies = fid;
                return;
            }

            if (mapping.seenInFamilies.IndexOf(fid, StringComparison.OrdinalIgnoreCase) >= 0)
                return;
            mapping.seenInFamilies += "," + fid;
        }

        /// <summary>
        /// Applies plan seed defaults for well-known names when first discovered.
        /// Cosmetics stay in their gameplay group (Thruster/Wing/…) with stats + VFX off.
        /// </summary>
        public static void ApplySeedDefaultsForKnownName(
            ShipFamilyPartNameMapping mapping,
            string familyId = null)
        {
            if (mapping == null || string.IsNullOrEmpty(mapping.discoveredName))
                return;

            string full = ShipFamilyDefinition.NormalizeComponentId(mapping.discoveredName);
            string suffix = ShipFamilyDefinition.GetComponentIdSuffix(familyId, full);
            if (string.IsNullOrEmpty(suffix))
                suffix = full;
            if (string.Equals(suffix, full, StringComparison.OrdinalIgnoreCase)
                && TrySplitFamilyPrefixedPart(full, out _, out string rest)
                && !string.IsNullOrEmpty(rest))
                suffix = rest;

            bool MatchesKnown(string known) =>
                string.Equals(full, known, StringComparison.OrdinalIgnoreCase)
                || string.Equals(suffix, known, StringComparison.OrdinalIgnoreCase);

            // Heuristics still see FamilyId_Part; exact seeds try both full and suffix.
            string n = full;

            // --- Known jet mounts (Thruster Part Profile + VFX) ---
            if (MatchesKnown("Thrusters_Big"))
            {
                mapping.partType = ShipFamilyPartTypes.Thruster;
                mapping.contributesAbilityStats = true;
                mapping.enablePropulsionVfx = true;
                mapping.propulsionVfxScale = 1.5f;
                return;
            }

            if (MatchesKnown("Tiny_Thrusters"))
            {
                mapping.partType = ShipFamilyPartTypes.Thruster;
                mapping.contributesAbilityStats = true;
                mapping.enablePropulsionVfx = true;
                mapping.propulsionVfxScale = 0.45f;
                return;
            }

            if (MatchesKnown("Exhaust")
                || MatchesKnown("Thrusters")
                || MatchesKnown("Thruster"))
            {
                mapping.partType = ShipFamilyPartTypes.Thruster;
                mapping.contributesAbilityStats = true;
                mapping.enablePropulsionVfx = true;
                mapping.propulsionVfxScale = 1f;
                return;
            }

            // --- Resolve broad group from name heuristic ---
            string heuristic = ShipComponentAbilityStats.ResolvePartTypeForSuggestedStats(n);
            if (!string.IsNullOrEmpty(heuristic))
                mapping.partType = ShipFamilyPartTypes.Normalize(heuristic, n);

            // --- Cosmetics: same group for mesh grow, no ability stats, no jet VFX ---
            if (IsCosmeticPartName(n))
            {
                if (string.IsNullOrEmpty(mapping.partType)
                    || string.Equals(mapping.partType, ShipFamilyPartTypes.Unmapped, StringComparison.OrdinalIgnoreCase))
                {
                    if (n.IndexOf("Thruster", StringComparison.OrdinalIgnoreCase) >= 0
                        || n.IndexOf("Exhaust", StringComparison.OrdinalIgnoreCase) >= 0
                        || n.IndexOf("Thrust", StringComparison.OrdinalIgnoreCase) >= 0)
                        mapping.partType = ShipFamilyPartTypes.Thruster;
                    else if (n.IndexOf("Engine", StringComparison.OrdinalIgnoreCase) >= 0)
                        mapping.partType = ShipFamilyPartTypes.Engine;
                    else if (n.IndexOf("Wing", StringComparison.OrdinalIgnoreCase) >= 0)
                        mapping.partType = ShipFamilyPartTypes.Wing;
                    else if (n.IndexOf("Cockpit", StringComparison.OrdinalIgnoreCase) >= 0)
                        mapping.partType = ShipFamilyPartTypes.Cockpit;
                    else if (ShipFamilyPartTypes.IsCargoLikeName(n))
                        mapping.partType = ShipFamilyPartTypes.Cargo;
                    else
                        mapping.partType = ShipFamilyPartTypes.Hull;
                }
                else
                {
                    mapping.partType = ShipFamilyPartTypes.Normalize(mapping.partType, n);
                }

                mapping.contributesAbilityStats = false;
                mapping.enablePropulsionVfx = false;
                mapping.propulsionVfxScale = 1f;
                return;
            }

            if (!string.IsNullOrEmpty(mapping.partType)
                && !string.Equals(mapping.partType, ShipFamilyPartTypes.Unmapped, StringComparison.OrdinalIgnoreCase))
            {
                mapping.partType = ShipFamilyPartTypes.Normalize(mapping.partType, n);
                mapping.contributesAbilityStats = true;
                // Jets only on thruster profile mounts — not Engine power-plant meshes.
                mapping.enablePropulsionVfx = ShipFamilyPartTypes.IsThrusterProfile(mapping.partType);
                mapping.propulsionVfxScale = 1f;
            }
        }

        /// <summary>
        /// Ensures every mapped partType has a Part Profile row.
        /// <para>
        /// [TITAN-ORBIT] Additive for stats: existing profile rows keep their baseAtVersion1 /
        /// perVersionIncrement / categories. We only create missing core groups and rename legacy
        /// labels (<c>Engine/Thrust</c> → Engine + Thruster profiles, Fin→Tail). Use
        /// <see cref="ResetPartProfilesToCodeDefaults"/> when you intentionally want code seeds
        /// to replace edited numbers.
        /// </para>
        /// </summary>
        /// <returns>Count of newly created profile rows (0 when everything already existed).</returns>
        public int EnsureProfilesForMappedPartTypes()
        {
            if (partProfiles == null)
                partProfiles = new List<ShipFamilyPartCalcProfile>();

            // Migrate Name Mapping labels + sort A→Z (does not invent new classifications).
            NormalizeMappedPartTypesAndSort();

            var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string core in ShipFamilyPartTypes.CoreProfiles)
                needed.Add(core);

            if (nameMappings != null)
            {
                for (int i = 0; i < nameMappings.Count; i++)
                {
                    var m = nameMappings[i];
                    if (m == null || m.IsUnmappedOrIgnore)
                        continue;
                    var types = new List<string>(4);
                    if (m.CollectContributingPartTypes(types) == 0)
                        continue;
                    for (int t = 0; t < types.Count; t++)
                        needed.Add(types[t]);
                }
            }

            // --- Keep existing core profiles (stats untouched); merge legacy type labels ---
            // Prefer rows that already use the canonical label (hand-tuned Engine/Thrust) over
            // leftover legacy seeds (Thruster → Engine/Thrust) so Ensure never clobbers edits.
            var kept = new Dictionary<string, ShipFamilyPartCalcProfile>(StringComparer.OrdinalIgnoreCase);
            // [TITAN-ORBIT] Non-core part types (custom groups) must survive Ensure — previously
            // partProfiles was replaced with core-only and authored custom rows were wiped.

            // Pass 1: already-canonical core rows win.
            for (int i = 0; i < partProfiles.Count; i++)
            {
                var p = partProfiles[i];
                if (p == null || string.IsNullOrWhiteSpace(p.partType))
                    continue;

                string original = p.partType.Trim();
                string normalized = ShipFamilyPartTypes.Normalize(original, null);
                if (IndexOfCoreProfile(normalized) >= ShipFamilyPartTypes.CoreProfiles.Length)
                    continue;
                if (!string.Equals(original, normalized, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (kept.ContainsKey(normalized))
                    continue;

                p.partType = normalized;
                kept[normalized] = p;
            }

            // Pass 2: legacy core labels fill gaps only (rename label; keep that row's numbers).
            for (int i = 0; i < partProfiles.Count; i++)
            {
                var p = partProfiles[i];
                if (p == null || string.IsNullOrWhiteSpace(p.partType))
                    continue;

                string normalized = ShipFamilyPartTypes.Normalize(p.partType.Trim(), null);
                if (IndexOfCoreProfile(normalized) >= ShipFamilyPartTypes.CoreProfiles.Length)
                    continue;
                if (kept.ContainsKey(normalized))
                    continue;

                p.partType = normalized;
                kept[normalized] = p;
            }

            // Pass 3: preserve every non-core profile (do not drop custom groups).
            for (int i = 0; i < partProfiles.Count; i++)
            {
                var p = partProfiles[i];
                if (p == null || string.IsNullOrWhiteSpace(p.partType))
                    continue;

                string normalized = ShipFamilyPartTypes.Normalize(p.partType.Trim(), null);
                if (IndexOfCoreProfile(normalized) < ShipFamilyPartTypes.CoreProfiles.Length)
                    continue; // core — already in kept
                if (kept.ContainsKey(normalized))
                    continue;

                p.partType = normalized;
                kept[normalized] = p;
            }

            partProfiles = new List<ShipFamilyPartCalcProfile>(kept.Values);
            InvalidateLookups();

            // --- Create defaults only for groups that have no row yet ---
            int created = 0;
            foreach (string type in needed)
            {
                if (TryGetProfile(type, out _))
                    continue;
                partProfiles.Add(CreateDefaultProfile(type));
                created++;
            }

            // Keep Part Profiles in the same designer order as CoreProfiles (non-core after).
            partProfiles.Sort((a, b) =>
            {
                int ai = IndexOfCoreProfile(a != null ? a.partType : null);
                int bi = IndexOfCoreProfile(b != null ? b.partType : null);
                if (ai != bi) return ai.CompareTo(bi);
                return string.Compare(a?.partType, b?.partType, StringComparison.OrdinalIgnoreCase);
            });

            InvalidateLookups();
            return created;
        }

        static int IndexOfCoreProfile(string partType)
        {
            if (string.IsNullOrEmpty(partType))
                return 999;
            for (int i = 0; i < ShipFamilyPartTypes.CoreProfiles.Length; i++)
            {
                if (string.Equals(partType, ShipFamilyPartTypes.CoreProfiles[i], StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return 500;
        }

        /// <summary>Rewrites partProfiles from code suggestion seeds (keeps nameMappings).</summary>
        public void ResetPartProfilesToCodeDefaults()
        {
            partProfiles = new List<ShipFamilyPartCalcProfile>();
            for (int i = 0; i < ShipFamilyPartTypes.CoreProfiles.Length; i++)
                partProfiles.Add(CreateDefaultProfile(ShipFamilyPartTypes.CoreProfiles[i]));
            InvalidateLookups();
        }

        /// <summary>
        /// Builds a default Part Profile row from suggestion seed constants.
        /// Used by Ensure (missing groups only) and Reset Part Profiles (full rewrite).
        /// Engine = move/accel + placeholder Energy; Thruster = move/accel + Fin-scale turn;
        /// Tail = merged Fin+Tail turn; weapons = offense + Cap-only battery (engines produce Regen).
        /// </summary>
        /// <param name="partType">Core group id (or legacy label — normalized first).</param>
        public static ShipFamilyPartCalcProfile CreateDefaultProfile(string partType)
        {
            // Normalize with a name hint so legacy Engine/Thrust can still split when possible.
            string type = ShipFamilyPartTypes.Normalize(
                string.IsNullOrEmpty(partType) ? ShipFamilyPartTypes.Hull : partType,
                partType);

            var profile = new ShipFamilyPartCalcProfile
            {
                partType = type,
                defaultCategories = ShipFamilyComponentPartKey.InferDefaultStatCategories(type),
            };

            // Version-1 bases + per-version increments derived from seed helpers (v1 vs v2 delta).
            if (ShipFamilyPartTypes.IsEngineProfile(type))
            {
                // [TITAN-ORBIT] Power plant: move/accel + Energy Cap/Regen + OVERDRIVE knobs.
                // BalanceEngineEnergyForComponents overwrites Cap/Regen from hull weapon drain on Scan.
                // Cap/Regen per-version uses the gentle moveSpeed fraction (not a second full plant).
                // OD drain/sec = ExtraSpeedEnergyDrain (absolute; not × ExtraSpeedPercent).
                profile.baseAtVersion1 = new ShipComponentAbilityStats
                {
                    moveSpeed = ShipPropulsionAggregation.GetSuggestedPropulsionMoveSpeed(1),
                    accelerationCap = ShipPropulsionAggregation.GetSuggestedPropulsionAccelerationCap(1),
                    energyCap = ShipPropulsionAggregation.EngineEnergyFallbackCapPerVersion,
                    energyRegen = ShipPropulsionAggregation.EngineEnergyFallbackRegenPerVersion,
                    extraSpeedPercent = ShipFamilyOverdriveAbility.DefaultExtraSpeedPercent,
                    extraSpeedPercentPerExtraLevel = 0f,
                    extraSpeedEnergyDrain = ShipFamilyOverdriveAbility.DefaultExtraSpeedEnergyDrain,
                    extraSpeedEnergyDrainPerExtraLevel = ShipFamilyOverdriveAbility.DefaultExtraSpeedEnergyDrain
                        * ShipPropulsionAggregation.PropulsionPerLevelFractionOfBase,
                };
                profile.perVersionIncrement = new ShipComponentAbilityStats
                {
                    moveSpeed = ShipPropulsionAggregation.SuggestedPropulsionMoveSpeedPerVersion,
                    accelerationCap = ShipPropulsionAggregation.SuggestedPropulsionMoveSpeedPerVersion
                        * ShipPropulsionAggregation.SuggestedPropulsionAccelerationFractionOfMoveSpeed,
                    energyCap = ShipPropulsionAggregation.EngineEnergyCapPerVersionIncrement,
                    energyRegen = ShipPropulsionAggregation.EngineEnergyRegenPerVersionIncrement,
                    // OVERDRIVE knobs stay flat across versions unless designers author increments.
                    extraSpeedPercent = 0f,
                    extraSpeedPercentPerExtraLevel = 0f,
                    extraSpeedEnergyDrain = 0f,
                    extraSpeedEnergyDrainPerExtraLevel = 0f,
                };
                profile.perLevelFractionOverride = ShipPropulsionAggregation.PropulsionPerLevelFractionOfBase;
            }
            else if (ShipFamilyPartTypes.IsThrusterProfile(type))
            {
                // [TITAN-ORBIT] Maneuver jets: move/accel + Fin-scale turn (no OVERDRIVE / no separate OD drain).
                float turnV1 = ShipComponentTurnSpeedSuggestions.GetSuggestedFinTurnSpeed(1);
                float turnPerVersion = ShipComponentTurnSpeedSuggestions.GetSuggestedFinTurnSpeed(2)
                    - ShipComponentTurnSpeedSuggestions.GetSuggestedFinTurnSpeed(1);
                float turnPerLevelV1 = ShipComponentTurnSpeedSuggestions.GetSuggestedTurnSpeedPerLevel(turnV1);
                float turnPerLevelPerVersion = ShipComponentTurnSpeedSuggestions.GetSuggestedTurnSpeedPerLevel(turnPerVersion);

                profile.baseAtVersion1 = new ShipComponentAbilityStats
                {
                    moveSpeed = ShipPropulsionAggregation.GetSuggestedPropulsionMoveSpeed(1),
                    accelerationCap = ShipPropulsionAggregation.GetSuggestedPropulsionAccelerationCap(1),
                    turnSpeed = turnV1,
                    turnSpeedPerExtraLevel = turnPerLevelV1,
                };
                profile.perVersionIncrement = new ShipComponentAbilityStats
                {
                    moveSpeed = ShipPropulsionAggregation.SuggestedPropulsionMoveSpeedPerVersion,
                    accelerationCap = ShipPropulsionAggregation.SuggestedPropulsionMoveSpeedPerVersion
                        * ShipPropulsionAggregation.SuggestedPropulsionAccelerationFractionOfMoveSpeed,
                    turnSpeed = turnPerVersion,
                    turnSpeedPerExtraLevel = turnPerLevelPerVersion,
                };
                profile.perLevelFractionOverride = ShipPropulsionAggregation.PropulsionPerLevelFractionOfBase;
            }
            else if (ShipFamilyPartTypes.IsTurn(type))
            {
                // [TITAN-ORBIT] Fin folded into Tail — use Fin+Tail merged seeds, not Tail-only.
                float turnV1 = ShipComponentTurnSpeedSuggestions.GetSuggestedTurnSpeed(1);
                float turnPerVersion = ShipComponentTurnSpeedSuggestions.GetSuggestedTurnSpeed(2)
                    - ShipComponentTurnSpeedSuggestions.GetSuggestedTurnSpeed(1);
                float turnPerLevelV1 = ShipComponentTurnSpeedSuggestions.GetSuggestedTurnSpeedPerLevel(turnV1);
                float turnPerLevelPerVersion = ShipComponentTurnSpeedSuggestions.GetSuggestedTurnSpeedPerLevel(turnPerVersion);

                profile.baseAtVersion1 = new ShipComponentAbilityStats
                {
                    turnSpeed = turnV1,
                    turnSpeedPerExtraLevel = turnPerLevelV1,
                };
                profile.perVersionIncrement = new ShipComponentAbilityStats
                {
                    turnSpeed = turnPerVersion,
                    turnSpeedPerExtraLevel = turnPerLevelPerVersion,
                };
            }
            else if (string.Equals(type, ShipFamilyPartTypes.WeaponBullet, StringComparison.OrdinalIgnoreCase))
            {
                // One family weapon profile: gun, cannon, missile, and launcher share these numbers.
                // 3 shots/sec. Offense + Cap-only battery (Cap = firePower × fireRate = 1 sec of fire).
                profile.baseAtVersion1 = new ShipComponentAbilityStats
                {
                    firePower = ShipComponentWeaponSuggestions.FirePowerV1,
                    firePowerPerExtraLevel = ShipComponentWeaponSuggestions.GetSuggestedFirePowerPerLevel(1),
                    bulletSpeed = ShipComponentWeaponSuggestions.BulletSpeedV1,
                    bulletSpeedPerExtraLevel = ShipComponentWeaponSuggestions.GetSuggestedBulletSpeedPerLevel(1),
                    bulletRange = ShipComponentWeaponSuggestions.BulletRangeV1,
                    bulletRangePerExtraLevel = ShipComponentWeaponSuggestions.GetSuggestedBulletRangePerLevel(1),
                    fireRate = ShipComponentWeaponSuggestions.FireRate,
                    fireRatePerExtraLevel = 0f,
                };
                ShipComponentWeaponSuggestions.ApplyWeaponBatteryCap(ref profile.baseAtVersion1);

                profile.perVersionIncrement = new ShipComponentAbilityStats
                {
                    firePower = ShipComponentWeaponSuggestions.FirePowerV1,
                    bulletSpeed = ShipComponentWeaponSuggestions.BulletSpeedV1,
                    bulletRange = ShipComponentWeaponSuggestions.BulletRangePerVersion,
                    fireRate = 0f,
                    fireRatePerExtraLevel = 0f,
                    // Cap scales linearly with firePower; v2 firePower = 2×v1 ⇒ Cap step = Cap(v1).
                    energyCap = profile.baseAtVersion1.energyCap,
                    energyCapPerExtraLevel = profile.baseAtVersion1.energyCapPerExtraLevel,
                };
            }
            else if (string.Equals(type, ShipFamilyPartTypes.Cockpit, StringComparison.OrdinalIgnoreCase))
            {
                profile.baseAtVersion1 = new ShipComponentAbilityStats
                {
                    rammingPower = 1f,
                    healthCap = ShipComponentHealthSuggestions.GetSuggestedHealthCap(1),
                    healthRegen = ShipComponentHealthSuggestions.GetSuggestedHealthRegen(1),
                    maxGems = 8f,
                    maxPeople = ShipComponentPeopleCapacitySuggestions.GetSuggestedPeopleCapacity(1),
                };
                profile.perVersionIncrement = new ShipComponentAbilityStats
                {
                    rammingPower = 0.12f,
                    healthCap = ShipComponentHealthSuggestions.HealthCapPerVersion,
                    healthRegen = ShipComponentHealthSuggestions.HealthCapPerVersion
                        * ShipComponentHealthSuggestions.HealthRegenFractionOfCap,
                    maxGems = 8f,
                    maxPeople = ShipComponentPeopleCapacitySuggestions.PeopleCapacityV1,
                };
            }
            else if (string.Equals(type, ShipFamilyPartTypes.Wing, StringComparison.OrdinalIgnoreCase))
            {
                profile.baseAtVersion1 = new ShipComponentAbilityStats
                {
                    healthCap = ShipComponentHealthSuggestions.GetSuggestedHealthCap(1),
                    healthRegen = ShipComponentHealthSuggestions.GetSuggestedHealthRegen(1),
                    maxGems = 8f,
                    maxPeople = ShipComponentPeopleCapacitySuggestions.GetSuggestedPeopleCapacity(1),
                    tractorBeamDistance = ShipComponentTractorBeamSuggestions.GetSuggestedTractorDistance(1),
                    tractorBeamPower = ShipComponentTractorBeamSuggestions.GetSuggestedTractorPower(1),
                };
                profile.perVersionIncrement = new ShipComponentAbilityStats
                {
                    healthCap = ShipComponentHealthSuggestions.HealthCapPerVersion,
                    healthRegen = ShipComponentHealthSuggestions.HealthCapPerVersion
                        * ShipComponentHealthSuggestions.HealthRegenFractionOfCap,
                    maxGems = 8f,
                    maxPeople = ShipComponentPeopleCapacitySuggestions.PeopleCapacityV1,
                    tractorBeamDistance = ShipComponentTractorBeamSuggestions.TractorDistancePerVersion,
                    tractorBeamPower = ShipComponentTractorBeamSuggestions.TractorPowerPerVersion,
                };
            }
            else if (ShipFamilyPartTypes.IsCargoProfile(type))
            {
                profile.baseAtVersion1 = new ShipComponentAbilityStats
                {
                    healthCap = ShipComponentHealthSuggestions.GetSuggestedHealthCap(1),
                    healthRegen = ShipComponentHealthSuggestions.GetSuggestedHealthRegen(1),
                    maxGems = 8f,
                    maxPeople = ShipComponentPeopleCapacitySuggestions.GetSuggestedPeopleCapacity(1),
                };
                profile.perVersionIncrement = new ShipComponentAbilityStats
                {
                    healthCap = ShipComponentHealthSuggestions.HealthCapPerVersion,
                    healthRegen = ShipComponentHealthSuggestions.HealthCapPerVersion
                        * ShipComponentHealthSuggestions.HealthRegenFractionOfCap,
                    maxGems = 8f,
                    maxPeople = ShipComponentPeopleCapacitySuggestions.PeopleCapacityV1,
                };
            }
            else
            {
                // Hull — light health filler; mass still comes from prefab scale.
                profile.baseAtVersion1 = new ShipComponentAbilityStats
                {
                    healthCap = ShipComponentHealthSuggestions.GetSuggestedHealthCap(1) * 0.5f,
                    healthRegen = ShipComponentHealthSuggestions.GetSuggestedHealthRegen(1) * 0.5f,
                };
                profile.perVersionIncrement = new ShipComponentAbilityStats
                {
                    healthCap = ShipComponentHealthSuggestions.HealthCapPerVersion * 0.5f,
                    healthRegen = ShipComponentHealthSuggestions.HealthCapPerVersion
                        * ShipComponentHealthSuggestions.HealthRegenFractionOfCap * 0.5f,
                };
            }

            // Bake *PerLevel into the row so Inspector / Scan see the same numbers.
            profile.EnsureAuthoredPerLevelFilled();
            return profile;
        }

        static ShipComponentAbilityStats SeedStatsHeuristic(
            string partType,
            int version,
            IReadOnlyList<ShipComponentStatCategory> categories)
        {
            var profile = CreateDefaultProfile(string.IsNullOrEmpty(partType) ? "Part" : partType);
            return profile.EvaluateAtVersion(version);
        }
    }
}
