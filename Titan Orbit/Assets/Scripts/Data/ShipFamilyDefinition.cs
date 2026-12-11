using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using TitanOrbit.Core;
using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// Baseline ability stats used when a <see cref="ShipFamilyDefinition"/> leaves
    /// <see cref="ShipFamilyDefinition.defaultFallbackStats"/> all zero. Paired with
    /// <see cref="ShipComponentAbilityStatsMath.WithZeroStatFallbacks"/> so every chassis still has
    /// playable movement, health, and weapon numbers after prefab scan.
    /// </summary>
    public static class ShipFamilyDefaultFallbackStats
    {
        /// <summary>Returns the project-wide default stat block for a generic level-1 ship.</summary>
        public static ShipComponentAbilityStats CreateBaseline()
        {
            return new ShipComponentAbilityStats
            {
                firePower = 3f,
                firePowerPerExtraLevel = 0.75f,
                bulletSpeed = 12f,
                bulletSpeedPerExtraLevel = 3f,
                // [TITAN-ORBIT] Matches ShipWeaponConfig.DefaultBulletMaxDistance; +25%/level like most offense stats.
                bulletRange = 30f,
                bulletRangePerExtraLevel = 7.5f,
                fireRate = 3f,
                fireRatePerExtraLevel = 0f,
                rammingPower = 1f,
                rammingPowerPerExtraLevel = 0.25f,
                healthCap = 6.3f,
                healthCapPerExtraLevel = 1.575f,
                healthRegen = 0.225f,
                healthRegenPerExtraLevel = 0.05625f,
                energyCap = 18f,
                energyCapPerExtraLevel = 4.5f,
                energyRegen = 3f,
                energyRegenPerExtraLevel = 0.75f,
                moveSpeed = 9f,
                moveSpeedPerExtraLevel = 1.8f,
                accelerationCap = 2.4f,
                accelerationCapPerExtraLevel = 0.6f,
                turnSpeed = 14f,
                turnSpeedPerExtraLevel = 3.5f,
                maxGems = 8f,
                maxGemsPerExtraLevel = 2f,
                tractorBeamDistance = 3f,
                tractorBeamDistancePerExtraLevel = 0.75f,
                tractorBeamPower = 4f,
                tractorBeamPowerPerExtraLevel = 1f,
                maxPeople = 2f,
                maxPeoplePerExtraLevel = 0f,
            };
        }
    }

    /// <summary>
    /// ScriptableObject (designer asset) that defines one ship family — AstroEagle, Cosmic Shark, etc.
    /// Holds per-component ability stats, the upgrade-tree chassis tiers, team materials,
    /// optional <see cref="planetaryDefense"/> turret recipe, optional
    /// <see cref="cameraFollowSettings"/> gameplay camera profile, optional
    /// <see cref="damageSmokeSettings"/> hull-damage VFX profile, optional
    /// <see cref="bankVisualSettings"/> roll-while-turning profile, and lookup helpers.
    /// Read by <see cref="ShipFamilyStatsCalculator"/>, <see cref="PlanetShipFamilyConfig"/>, and orbit-station UI
    /// to resolve prefabs, power bars, and moon-dock component prices. Does not run in ECS sim directly.
    /// </summary>
    [CreateAssetMenu(fileName = "ShipFamily", menuName = "Titan Orbit/Ship Family Definition")]
    public class ShipFamilyDefinition : ScriptableObject
    {
        static readonly Regex CloneSuffixRegex = new Regex(@"\(Clone\)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        /// <summary>[UNITY] Hierarchy duplicates append <c> (1)</c>, <c> (2)</c> — must not become catalog ids.</summary>
        static readonly Regex UnityDuplicateSuffixRegex = new Regex(@"\s*\(\d+\)\s*$", RegexOptions.Compiled);
        static readonly Regex PropulsionIdUnderscoreFormRegex = new Regex(
            @"^(?:(?<family>[A-Za-z]+)_)?(?<kind>Engine|Thruster)_(?<num>\d+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly Regex PropulsionIdCompactFormRegex = new Regex(
            @"^(?:(?<family>[A-Za-z]+)_)?(?<kind>Engine|Thruster)(?<num>\d+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public string familyId;

        [Header("Part Calc Profiles")]
        [Tooltip("Profile set used by Recalculate Component Stats. Leave empty to use Resources/ShipFamilyPartCalcProfileSet.")]
        public ShipFamilyPartCalcProfileSet partCalcProfileSet;

        [Header("Ship Tier Growth (Legacy)")]
        [Tooltip(
            "[LEGACY] Unused by combat. Stats now use Extra Level per part: " +
            "Base + that part’s PerExtra × (shipLevel+ability). " +
            "Engines and thrusters keep different Move PerExtra values and both add. " +
            "Kept on the asset so older family YAML still loads cleanly.")]
        [Min(0f)]
        public float shipLevelStatGrowthFraction = DefaultShipLevelStatGrowthFraction;

        /// <summary>[LEGACY] Old default +10% ship-tier growth — Extra Level formula replaced this.</summary>
        public const float DefaultShipLevelStatGrowthFraction = 0.10f;

        /// <summary>
        /// [LEGACY] Resolves authored growth fraction. Combat no longer multiplies by this.
        /// </summary>
        public float ResolveShipLevelStatGrowthFraction() =>
            shipLevelStatGrowthFraction > 0.0001f
                ? shipLevelStatGrowthFraction
                : DefaultShipLevelStatGrowthFraction;

        [Header("Default Stat Fallbacks")]
        public ShipComponentAbilityStats defaultFallbackStats;

        [Header("Family Special Bonuses")]
        [Tooltip(
            "Authored fleet multipliers. Home-planet ships are always 1× during a match. " +
            "Every other planet's family keeps these numbers, then the match seed replaces " +
            "3 to 6 of them with a bell curve centered on 1×, tails 0.5 to 2.0 " +
            "(ShipFamilyMatchBonuses).")]
        public ShipFamilySpecialBonuses specialBonuses = ShipFamilySpecialBonuses.Identity;

        [Header("Bullets")]
        [Tooltip(
            "Fallback BulletVfxBank category when a planet did not stamp a gun (Darts = 0). " +
            "Live planets roll their own type at spawn so the same family can fire Fireballs one " +
            "match and Rift the next. Do not assign Rockets — that bank is reserved for store rocket packs.")]
        public int bulletPrefabIndex = 0;

        /// <summary>
        /// [TITAN-ORBIT] Hull-wide multi-mount fire policy (volley vs round-robin vs energy hybrid).
        /// Copied into <c>ShipWeaponConfig.FireMode</c> at stat apply. Default
        /// <see cref="ShipWeaponFireMode.EnergyHybrid"/> preserves legacy feel for existing families.
        /// </summary>
        [Tooltip(
            "How this family's weapon mounts spend the shared energy pool:\n" +
            "• Energy Hybrid — full volley when energy covers every ready barrel; otherwise round-robin.\n" +
            "• Always Fire Together — only fire when every barrel is ready and energy pays all at once.\n" +
            "• Always Round-Robin — never volley; cycle mounts 0→1→2→… waiting for each shot's cost.")]
        public ShipWeaponFireMode weaponFireMode = ShipWeaponFireMode.EnergyHybrid;

        [Header("Planetary Defense")]
        [Tooltip(
            "Turret recipe for planets of this family (mesh prefab, Level 1→6 combat ranges, " +
            "bullet bank). Primary authoring site — leave empty to use Resources/PlanetaryDefenseConfig. " +
            "PlanetShipFamilyConfig.ShipFamilyEntry.defenseConfig can still override per list slot.")]
        public PlanetaryDefenseConfig planetaryDefense;

        [Header("Gameplay Camera")]
        [Tooltip(
            "In-game CameraFollowEcs profile for ships of this family (height zoom, look-ahead, FOV). " +
            "Create via Assets → Create → Titan Orbit → Camera Follow Settings. " +
            "Leave empty to keep the Main Camera's default profile. " +
            "Applied when the local player's ShipFamilyConfigIndex resolves to this family " +
            "(team spawn or moon-dock ship purchase).")]
        public CameraFollowSettings cameraFollowSettings;

        [Header("Damage Smoke VFX")]
        [Tooltip(
            "Client-only hull-damage smoke profile for this family. " +
            "Create via Assets → Create → Titan Orbit → Ship Damage Smoke Settings. " +
            "Families may share one asset today; assign a unique asset later for per-family VFX. " +
            "Leave empty to fall back to Resources/ShipDamageSmokeSettings.")]
        public ShipDamageSmokeSettings damageSmokeSettings;

        [Header("Ship Banking (visual roll + pitch)")]
        [Tooltip(
            "Client-only roll-while-turning and pitch-from-accel/collision profile for this family. " +
            "Create via Assets → Create → Titan Orbit → Ship Bank Visual Settings. " +
            "Families may share one asset today; assign a unique asset later for per-family lean. " +
            "Leave empty to fall back to Resources/ShipBankVisualSettings.")]
        public ShipBankVisualSettings bankVisualSettings;

        [Header("Menu Preview Camera")]
        [Tooltip("Field of view for theatrical (3/4 hero) menu preview renders.")]
        [Range(20f, 55f)]
        public float menuPreviewTheatricalFieldOfView = 35f;

        [Tooltip("Bounds padding multiplier when framing menu preview cameras (top-down and theatrical).")]
        [Min(1f)]
        public float menuPreviewBoundsPadding = 1.15f;

        [Tooltip("Clear color behind top-down menu preview PNGs. Theatrical renders always use opaque black (same as MEGA hull thumbs).")]
        public Color menuPreviewBackgroundColor = Color.black;

        [Header("Components")]
        public List<ShipFamilyComponentEntry> components = new List<ShipFamilyComponentEntry>();

        [Header("Upgrade Tree")]
        public List<ShipFamilyChassisTierEntry> upgradeTree = new List<ShipFamilyChassisTierEntry>();

        [Header("Chassis Pool")]
        [Tooltip(
            "Every hull prefab in this family's folder. During a match each planet, " +
            "including every team's home world, draws its own subset and sorts those " +
            "hulls into the 21 grade slots. Empty, or no larger than the grade list, " +
            "keeps the authored upgrade tree. Fill via Titan Orbit → Ships → Collect Chassis Pools From Folders.")]
        public List<ShipFamilyChassisCandidate> chassisPool = new List<ShipFamilyChassisCandidate>();

        [Header("Team Materials")]
        public List<ShipFamilyTeamMaterialSet> teamMaterials = new List<ShipFamilyTeamMaterialSet>();

        [Header("Upgrade Card Deck (optional)")]
        [Tooltip("Optional authored card deck. When null, runtime uses procedural defaults.")]
        public CardDeckDefinition upgradeCardDeck;

        [Header("Mass (editor)")]
        [Tooltip("Sum of average localScale across chassis parts — used by editor mass tools.")]
        public float TotalComponentMass;

        [NonSerialized] bool _lookupBuilt;
        [NonSerialized] readonly Dictionary<string, ShipComponentAbilityStats> _lookup = new Dictionary<string, ShipComponentAbilityStats>(StringComparer.OrdinalIgnoreCase);
        [NonSerialized] List<CardData> _runtimeProceduralCards;

        /// <summary>Default hull mass scale matching legacy Starship HUD (component mass × 0.7).</summary>
        public const float DefaultHullMassScale = 0.7f;

        /// <summary>
        /// Returns authored fallback stats, or the global baseline when the asset field is all zero.
        /// </summary>
        public ShipComponentAbilityStats GetEffectiveDefaultFallbackStats()
        {
            return ShipComponentAbilityStatsMath.IsAllZero(defaultFallbackStats)
                ? ShipFamilyDefaultFallbackStats.CreateBaseline()
                : defaultFallbackStats;
        }

        /// <summary>
        /// Fills any zero fields in <paramref name="summedStats"/> from this family's effective defaults.
        /// Called after prefab stat scan so missing component entries do not zero out the hull.
        /// </summary>
        public ShipComponentAbilityStats ApplyStatFallbacks(ShipComponentAbilityStats summedStats)
        {
            return ShipComponentAbilityStatsMath.WithZeroStatFallbacks(summedStats, GetEffectiveDefaultFallbackStats());
        }

        /// <summary>
        /// Bonuses that actually apply to this family right now.
        /// During a match, home planets are exactly 1×. Other planets keep
        /// <see cref="specialBonuses"/> and the seed replaces 3–6 of those fields.
        /// With no match, this is the authored block (inspector and power-bar bake).
        /// </summary>
        public ShipFamilySpecialBonuses ResolveSpecialBonuses()
        {
            return ShipFamilyMatchBonuses.Resolve(this);
        }

        /// <summary>
        /// Multiplies summed stats by <see cref="ResolveSpecialBonuses"/>.
        /// Unset authored values (all zeros) still count as 1× when no match is running.
        /// </summary>
        public ShipComponentAbilityStats ApplySpecialBonuses(ShipComponentAbilityStats summedStats)
        {
            return ResolveSpecialBonuses().Apply(summedStats);
        }

        /// <summary>Resets <see cref="defaultFallbackStats"/> to the global baseline.</summary>
        public void ResetDefaultFallbackStatsToBaseline()
        {
            defaultFallbackStats = ShipFamilyDefaultFallbackStats.CreateBaseline();
            InvalidateComponentStatsLookup();
        }

        /// <summary>Resets family special bonuses to 1× identity.</summary>
        public void ResetSpecialBonusesToIdentity()
        {
            specialBonuses = ShipFamilySpecialBonuses.Identity;
        }

        /// <summary>
        /// Zeroes ability fields that sit outside the component's stat categories.
        /// Offense is not narrowed by part type: fire power, bullet speed, range,
        /// fire rate, and ramming all stay on the row. Cockpit scan still seeds
        /// ramming only; weapon scan still focuses on bullet speed.
        /// Called from editor OnValidate and after Scan / Populate.
        /// </summary>
        public void EnforceComponentStatCategories()
        {
            if (components == null)
                return;

            for (int i = 0; i < components.Count; i++)
            {
                ShipFamilyComponentEntry entry = components[i];
                if (entry == null)
                    continue;
                entry.EnsureStatCategories();
                if (entry.statCategories.Count == 0)
                    entry.statCategories = ShipFamilyComponentPartKey.InferDefaultStatCategories(entry.componentId);
                entry.stats = ShipComponentAbilityStats.KeepOnlyAuthoringFields(
                    entry.stats,
                    entry.statCategories,
                    entry.componentId);
            }

            InvalidateComponentStatsLookup();
        }

        /// <summary>Component mass from a chassis prefab hierarchy (average localScale sum).</summary>
        public float ComputeComponentMassFromPrefab(GameObject prefab)
        {
            if (prefab == null)
                return 0f;
            string prefix = !string.IsNullOrWhiteSpace(familyId)
                ? familyId.Trim()
                : prefab.name;
            return ChassisComponentStats.ComputeComponentMassFromTransform(prefab.transform, prefix);
        }

        /// <summary>HUD-style hull mass at level 1 with empty cargo.</summary>
        public float ComputeHudHullMassFromPrefab(GameObject prefab) =>
            Mathf.Max(0.5f, ComputeComponentMassFromPrefab(prefab) * DefaultHullMassScale);

        /// <summary>HUD hull mass from the cached <see cref="TotalComponentMass"/>.</summary>
        public float ComputeHudHullMassFromTotal() =>
            Mathf.Max(0.5f, TotalComponentMass * DefaultHullMassScale);

        /// <summary>
        /// Hull row for <paramref name="chassisId"/> in the folder pool, then the authored tree.
        /// Pool ids look like <c>AstroEagle_N7</c>. Authored slot ids look like <c>AstroEagle_07</c>.
        /// The pool row's grade stays 1; the planet roll's clone carries the real grade.
        /// </summary>
        /// <param name="chassisId">Ladder id or folder id. Empty returns null.</param>
        /// <returns>The asset row, or null when this family does not own that id.</returns>
        public ShipFamilyChassisTierEntry FindHull(string chassisId)
        {
            if (string.IsNullOrEmpty(chassisId))
                return null;

            // --- Folder pool first ---
            // Rolled trees hand out pool ids. Those prefabs are not on the authored
            // 21-slot list, so the tree search below would miss them.
            if (chassisPool != null)
            {
                for (int i = 0; i < chassisPool.Count; i++)
                {
                    ShipFamilyChassisTierEntry hull = chassisPool[i]?.hull;
                    if (hull != null &&
                        string.Equals(hull.chassisId, chassisId, StringComparison.OrdinalIgnoreCase))
                        return hull;
                }
            }

            if (upgradeTree == null)
                return null;

            for (int i = 0; i < upgradeTree.Count; i++)
            {
                ShipFamilyChassisTierEntry tier = upgradeTree[i];
                if (tier != null &&
                    string.Equals(tier.chassisId, chassisId, StringComparison.OrdinalIgnoreCase))
                    return tier;
            }

            return null;
        }

        /// <summary>Recomputes <see cref="TotalComponentMass"/> from the first upgrade-tree prefab with a hull.</summary>
        public void RecalculateTotalComponentMass()
        {
            TotalComponentMass = 0f;
            if (upgradeTree == null)
                return;
            for (int i = 0; i < upgradeTree.Count; i++)
            {
                var tier = upgradeTree[i];
                if (tier?.prefab == null)
                    continue;
                TotalComponentMass = ComputeComponentMassFromPrefab(tier.prefab);
                return;
            }
        }

        /// <summary>
        /// One Colorize material set for this family. Color1 is not taken from the
        /// .mat — <see cref="TeamColor1Palette"/> writes it at apply time so every
        /// team shares the same Colorize asset.
        /// Prefers the Team A slot, then the first non-empty set.
        /// </summary>
        public List<Material> GetColorizeBaseMaterials()
        {
            if (teamMaterials == null || teamMaterials.Count == 0)
                return null;

            List<Material> fallback = null;
            for (int i = 0; i < teamMaterials.Count; i++)
            {
                var set = teamMaterials[i];
                if (set == null || set.materials == null || set.materials.Count == 0)
                    continue;
                if (set.team == TeamId.TeamA)
                    return set.materials;
                if (fallback == null)
                    fallback = set.materials;
            }

            return fallback;
        }

        /// <summary>Team-tinted hull materials for visual proxies, or null when none are configured.</summary>
        public List<Material> GetMaterialsForTeam(TeamId team)
        {
            if (teamMaterials == null || teamMaterials.Count == 0)
                return null;

            for (int i = 0; i < teamMaterials.Count; i++)
            {
                var set = teamMaterials[i];
                if (set == null || set.materials == null || set.materials.Count == 0)
                    continue;
                if (set.team == team)
                    return set.materials;
            }

            return null;
        }

        /// <summary>Authored upgrade card deck when assigned; otherwise a procedural deck for this family.</summary>
        public IReadOnlyList<CardData> GetUpgradeCards()
        {
            if (upgradeCardDeck != null && upgradeCardDeck.cards != null && upgradeCardDeck.cards.Count > 0)
                return upgradeCardDeck.cards;
            // Identity on purpose. The old Family Crest card copied this asset's fixed
            // trade-offs onto the hull. Match bonuses are the seed roll, not a card.
            return _runtimeProceduralCards ??= CardDeckRuntimeDefaults.CreateUniqueDeck(
                familyId, ShipFamilySpecialBonuses.Identity);
        }

        /// <summary>Clears the cached component-id → stats dictionary (editor OnValidate calls this).</summary>
        public void InvalidateComponentStatsLookup() => _lookupBuilt = false;

        /// <summary>
        /// Looks up authored stats for a prefab child name such as <c>AstroEagle_Engine_2</c>
        /// or the short suffix <c>Engine_2</c>. Tries raw id, normalized id, family-prefixed /
        /// suffix forms, and alternate propulsion naming (<c>Engine1</c> ↔ <c>Engine_1</c>).
        /// </summary>
        public bool TryGetStatsForComponent(string componentId, out ShipComponentAbilityStats stats)
        {
            EnsureLookup();
            stats = default;
            if (string.IsNullOrWhiteSpace(componentId))
                return false;

            if (TryLookupStats(componentId, out stats))
                return true;
            if (TryLookupStats(NormalizeComponentId(componentId), out stats))
                return true;
            if (TryLookupStats(GetAlternateComponentIdForm(componentId), out stats))
                return true;

            if (string.IsNullOrWhiteSpace(familyId))
                return false;

            string full = ComposeFamilyPrefixedComponentId(familyId, componentId);
            if (TryLookupStats(full, out stats))
                return true;
            if (TryLookupStats(GetAlternateComponentIdForm(full), out stats))
                return true;

            string suffix = GetComponentIdSuffix(familyId, componentId);
            if (TryLookupStats(suffix, out stats))
                return true;
            return TryLookupStats(GetAlternateComponentIdForm(suffix), out stats);
        }

        bool TryLookupStats(string key, out ShipComponentAbilityStats stats)
        {
            stats = default;
            return !string.IsNullOrWhiteSpace(key) && _lookup.TryGetValue(key.Trim(), out stats);
        }

        /// <summary>Full component row (stats, preview sprite, categories) for a component id, or false.</summary>
        public bool TryGetComponentEntry(string componentId, out ShipFamilyComponentEntry entry)
        {
            entry = null;
            if (components == null || string.IsNullOrWhiteSpace(componentId))
                return false;

            if (TryMatchComponentEntry(componentId, out entry))
                return true;

            if (string.IsNullOrWhiteSpace(familyId))
                return false;

            if (TryMatchComponentEntry(ComposeFamilyPrefixedComponentId(familyId, componentId), out entry))
                return true;
            return TryMatchComponentEntry(GetComponentIdSuffix(familyId, componentId), out entry);
        }

        bool TryMatchComponentEntry(string componentId, out ShipFamilyComponentEntry entry)
        {
            entry = null;
            if (string.IsNullOrWhiteSpace(componentId))
                return false;

            string id = componentId.Trim();
            string canonical = NormalizeComponentId(id);
            string alternate = GetAlternateComponentIdForm(id);
            for (int i = 0; i < components.Count; i++)
            {
                if (components[i] == null) continue;
                string test = components[i].componentId?.Trim();
                if (string.IsNullOrEmpty(test))
                    continue;
                if (string.Equals(test, id, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(canonical)
                        && string.Equals(NormalizeComponentId(test), canonical, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(alternate)
                        && string.Equals(NormalizeComponentId(test), alternate, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(alternate)
                        && string.Equals(GetAlternateComponentIdForm(test), alternate, StringComparison.OrdinalIgnoreCase)))
                {
                    entry = components[i];
                    return true;
                }
            }

            return false;
        }

        /// <summary>Menu thumbnail for a purchasable component; theatrical first, then top-down.</summary>
        public Sprite GetMenuPreviewSpriteForComponent(string componentId, TeamManager.Team team = TeamManager.Team.None)
        {
            if (!TryGetComponentEntry(componentId, out ShipFamilyComponentEntry entry) || entry == null)
                return null;
            Sprite theatrical = entry.GetTheatricalMenuPreviewSprite(team);
            return theatrical != null ? theatrical : entry.GetMenuPreviewSprite(team);
        }

        /// <summary>
        /// Chooses the visual chassis prefab for a home-planet level. Prefers an exact locked-in tier match,
        /// else the highest tier whose <c>minHomePlanetLevel</c> is ≤ <paramref name="shipLevel"/>.
        /// </summary>
        public bool TryGetVisualPrefabForLevel(int shipLevel, out GameObject prefab)
        {
            prefab = null;
            if (upgradeTree == null || upgradeTree.Count == 0)
                return false;

            shipLevel = Mathf.Max(1, shipLevel);

            // --- Exact locked-in tier (e.g. level-3 slot baked to a specific hull) ---
            for (int i = 0; i < upgradeTree.Count; i++)
            {
                var tier = upgradeTree[i];
                if (tier?.prefab == null)
                    continue;
                if (tier.lockedInUpgradeTree && tier.minHomePlanetLevel == shipLevel)
                {
                    prefab = tier.prefab;
                    return true;
                }
            }

            // --- Best tier at or below requested level ---
            ShipFamilyChassisTierEntry best = null;
            for (int i = 0; i < upgradeTree.Count; i++)
            {
                var tier = upgradeTree[i];
                if (tier?.prefab == null)
                    continue;
                if (tier.minHomePlanetLevel > shipLevel)
                    continue;
                if (best == null || tier.minHomePlanetLevel > best.minHomePlanetLevel)
                    best = tier;
            }

            if (best != null)
            {
                prefab = best.prefab;
                return true;
            }

            // [STANDARD] Last resort — first prefab in the tree so callers never get null when any tier exists.
            for (int i = 0; i < upgradeTree.Count; i++)
            {
                if (upgradeTree[i]?.prefab != null)
                {
                    prefab = upgradeTree[i].prefab;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Strips Unity clone suffixes (<c>(Clone)</c>), hierarchy duplicate suffixes
        /// (<c> (1)</c>, <c> (2)</c>), mirrored-part markers, and left/right suffixes so prefab
        /// child names match authored ids (<c>StarForce_Weapon (3)</c> → <c>StarForce_Weapon</c>,
        /// <c>AstroEagle_Wing_1_L</c> → <c>AstroEagle_Wing_1</c>).
        /// </summary>
        public static string NormalizeComponentId(string rawId)
        {
            if (string.IsNullOrWhiteSpace(rawId))
                return string.Empty;

            string s = rawId.Trim();
            s = CloneSuffixRegex.Replace(s, string.Empty).Trim();
            s = UnityDuplicateSuffixRegex.Replace(s, string.Empty).Trim();
            if (s.EndsWith("_Mirrored", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(0, s.Length - "_Mirrored".Length);
            if (s.EndsWith("_L", StringComparison.OrdinalIgnoreCase)
                || s.EndsWith("_R", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(0, s.Length - 2);
            return s.Trim();
        }

        /// <summary>
        /// Builds <c>FamilyId_Part</c> when the part is not already family-prefixed.
        /// </summary>
        public static string ComposeFamilyPrefixedComponentId(string familyId, string partOrFullId)
        {
            string part = NormalizeComponentId(partOrFullId);
            if (string.IsNullOrEmpty(part))
                return string.Empty;
            if (string.IsNullOrWhiteSpace(familyId))
                return part;

            string fid = familyId.Trim();
            if (part.StartsWith(fid + "_", StringComparison.OrdinalIgnoreCase))
                return part;
            return fid + "_" + part;
        }

        /// <summary>
        /// Returns the part suffix after <c>FamilyId_</c> when present; otherwise the normalized id.
        /// </summary>
        public static string GetComponentIdSuffix(string familyId, string componentId)
        {
            string id = NormalizeComponentId(componentId);
            if (string.IsNullOrEmpty(id) || string.IsNullOrWhiteSpace(familyId))
                return id;

            string fid = familyId.Trim();
            if (id.StartsWith(fid + "_", StringComparison.OrdinalIgnoreCase))
                return id.Substring(fid.Length + 1);
            return id;
        }

        /// <summary>
        /// Converts between <c>Engine_1</c> and <c>Engine1</c> forms (including
        /// <c>AstroEagle_Engine_1</c> ↔ <c>AstroEagle_Engine1</c>) so lookups survive inconsistent naming.
        /// </summary>
        public static string GetAlternateComponentIdForm(string componentId)
        {
            if (string.IsNullOrWhiteSpace(componentId))
                return string.Empty;

            string s = NormalizeComponentId(componentId);
            Match underscored = PropulsionIdUnderscoreFormRegex.Match(s);
            if (underscored.Success)
            {
                string family = underscored.Groups["family"].Value;
                string kind = underscored.Groups["kind"].Value;
                string num = underscored.Groups["num"].Value;
                return string.IsNullOrEmpty(family) ? kind + num : family + "_" + kind + num;
            }

            Match compact = PropulsionIdCompactFormRegex.Match(s);
            if (compact.Success)
            {
                string family = compact.Groups["family"].Value;
                string kind = compact.Groups["kind"].Value;
                string num = compact.Groups["num"].Value;
                return string.IsNullOrEmpty(family) ? kind + "_" + num : family + "_" + kind + "_" + num;
            }

            return string.Empty;
        }

        void EnsureLookup()
        {
            if (_lookupBuilt) return;
            _lookup.Clear();
            if (components != null)
            {
                foreach (var entry in components)
                {
                    if (entry == null || string.IsNullOrWhiteSpace(entry.componentId))
                        continue;
                    string raw = entry.componentId.Trim();
                    RegisterLookupKey(raw, entry.stats);
                    RegisterLookupKey(NormalizeComponentId(raw), entry.stats);
                    RegisterLookupKey(GetAlternateComponentIdForm(raw), entry.stats);
                    if (!string.IsNullOrWhiteSpace(familyId))
                    {
                        string full = ComposeFamilyPrefixedComponentId(familyId, raw);
                        RegisterLookupKey(full, entry.stats);
                        RegisterLookupKey(GetAlternateComponentIdForm(full), entry.stats);
                        string suffix = GetComponentIdSuffix(familyId, raw);
                        RegisterLookupKey(suffix, entry.stats);
                        RegisterLookupKey(GetAlternateComponentIdForm(suffix), entry.stats);
                    }
                }
            }

            _lookupBuilt = true;
        }

        void RegisterLookupKey(string key, ShipComponentAbilityStats stats)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;
            _lookup[key.Trim()] = stats;
        }

        static float s_cachedGlobalMaxUpgradeTreeTurnSpeedAuthored = -1f;

        /// <summary>
        /// Highest level-1 turn speed among upgrade-tree chassis tiers
        /// (from <see cref="ShipFamilyChassisTierEntry.powerScoreBreakdown"/>).
        /// </summary>
        public static float GetMaxUpgradeTreeTurnSpeedAuthoredUnits(IEnumerable<ShipFamilyDefinition> families)
        {
            float max = 0f;
            if (families == null)
                return max;

            foreach (ShipFamilyDefinition def in families)
            {
                if (def?.upgradeTree == null)
                    continue;

                for (int i = 0; i < def.upgradeTree.Count; i++)
                {
                    ShipFamilyChassisTierEntry tier = def.upgradeTree[i];
                    if (tier == null)
                        continue;
                    max = Mathf.Max(max, tier.powerScoreBreakdown.turnSpeed);
                }
            }

            return max;
        }

        /// <summary>
        /// Cached global max yaw (°/s, level 1) across every loaded ship family upgrade tree.
        /// </summary>
        public static float GetGlobalMaxUpgradeTreeTurnSpeedAuthoredUnits()
        {
            if (s_cachedGlobalMaxUpgradeTreeTurnSpeedAuthored >= 0f)
                return s_cachedGlobalMaxUpgradeTreeTurnSpeedAuthored;

            ShipFamilyDefinition[] all = Resources.FindObjectsOfTypeAll<ShipFamilyDefinition>();
            s_cachedGlobalMaxUpgradeTreeTurnSpeedAuthored = GetMaxUpgradeTreeTurnSpeedAuthoredUnits(all);

            return s_cachedGlobalMaxUpgradeTreeTurnSpeedAuthored > 0f
                ? s_cachedGlobalMaxUpgradeTreeTurnSpeedAuthored
                : ShipPropulsionAggregation.VisualBankReferenceMaxTurnSpeedAuthoredUnits;
        }

        /// <summary>
        /// Clears cached global max turn speed and upgrade-tree power-bar maxes
        /// (call after upgrade-tree stat scans in the editor).
        /// </summary>
        public static void InvalidateGlobalMaxUpgradeTreeTurnSpeedCache()
        {
            s_cachedGlobalMaxUpgradeTreeTurnSpeedAuthored = -1f;
            ShipFamilyPowerBarNorm.InvalidateCache();
        }

#if UNITY_EDITOR
        void OnValidate()
        {
            // Fresh serialized specialBonuses are all 0 — show 1× in the Inspector (Apply already treats 0 as 1).
            if (specialBonuses.moveSpeedMul == 0f
                && specialBonuses.accelerationMul == 0f
                && specialBonuses.firePowerMul == 0f
                && specialBonuses.maxGemsMul == 0f
                && specialBonuses.healthCapMul == 0f)
            {
                specialBonuses = ShipFamilySpecialBonuses.Identity;
            }

            EnforceComponentStatCategories();
            RefreshComponentDisplayNamesFromIds();
            PrepopulateBlankUpgradeTreeShipNames();
            InvalidateComponentStatsLookup();
            InvalidateGlobalMaxUpgradeTreeTurnSpeedCache();
            _runtimeProceduralCards = null;
        }

        /// <summary>
        /// Writes each component's display name from its Component ID
        /// (<c>SpaceExcalibur_Tiny_Thrusters</c> → Tiny Thrusters). Returns true when any row changed.
        /// </summary>
        public bool RefreshComponentDisplayNamesFromIds()
        {
            if (components == null)
                return false;

            bool changed = false;
            for (int i = 0; i < components.Count; i++)
            {
                ShipFamilyComponentEntry entry = components[i];
                if (entry == null || string.IsNullOrWhiteSpace(entry.componentId))
                    continue;

                string generated = DisplayNameFormatting.FormatComponentDisplayName(entry.componentId, familyId);
                if (string.IsNullOrWhiteSpace(generated))
                    continue;
                if (string.Equals(entry.displayName, generated, StringComparison.Ordinal))
                    continue;

                entry.displayName = generated;
                changed = true;
            }

            return changed;
        }

        /// <summary>
        /// Fills empty <see cref="ShipFamilyChassisTierEntry.upgradeTreeShipName"/> fields
        /// from the chassis prefab (SpaceExcalibur_7 → Space Excalibur 7). Authored names stay.
        /// </summary>
        void PrepopulateBlankUpgradeTreeShipNames()
        {
            if (upgradeTree == null)
                return;

            for (int i = 0; i < upgradeTree.Count; i++)
                upgradeTree[i]?.TryPrepopulateUpgradeTreeShipName();
        }
#endif
    }

    /// <summary>One upgrade-tree slot: chassis id, prefab, unlock level, and baked power breakdown.</summary>
    [Serializable]
    public class ShipFamilyChassisTierEntry
    {
        public string chassisId;

        /// <summary>
        /// Orbit Menu ship name. Leave blank and the prefab name is used:
        /// SpaceExcalibur_7 → Space Excalibur 7 (CamelCase, digits, underscores).
        /// </summary>
        [Tooltip("Orbit Menu ship name. Blank fills from the prefab (SpaceExcalibur_7 → Space Excalibur 7).")]
        public string upgradeTreeShipName;
        public GameObject prefab;
        public Sprite menuPreviewSprite;
        public List<ShipFamilyTeamMenuPreview> teamMenuPreviewSprites = new List<ShipFamilyTeamMenuPreview>();
        public Sprite theatricalMenuPreviewSprite;
        public List<ShipFamilyTeamMenuPreview> teamTheatricalMenuPreviewSprites = new List<ShipFamilyTeamMenuPreview>();
        public int minHomePlanetLevel = 1;
        public float powerScore;
        public float powerScoreAtMaxLevel;
        /// <summary>
        /// Level-1 Extra Level sum (abilities = 0). Used for gem cost, tree sort, and
        /// runtime chassis bases. <c>sustainedDps</c> is all-gun DPS; sort uses that
        /// after energy-sustain. Do not put ship-level PerExtra growth here — that
        /// double-applies when the live ship is evaluated.
        /// </summary>
        public ShipFamilyPowerScoreBreakdown powerScoreBreakdown;
        /// <summary>
        /// Ten display stats at <see cref="minHomePlanetLevel"/> with zero ability
        /// purchases. Orbit Menu power bars show this purchase-time hull: ship level
        /// still applies, bottom-HUD Extra Levels do not. Baked in the editor; the
        /// menu itself live-sums the prefab the same way.
        /// </summary>
        public ShipFamilyPowerScoreBreakdown powerScoreBreakdownAtShipLevel;
        public float componentMass;
        public bool lockedInUpgradeTree;

        /// <summary>
        /// Authored Orbit Menu name, or a spaced prefab name when that field is blank.
        /// SpaceExcalibur_7 becomes Space Excalibur 7. Used by the upgrade tree, moon dock,
        /// and power-bar RANK 1 tips so empty designer fields still show a real hull name.
        /// </summary>
        public string ResolveUpgradeTreeShipName()
        {
            if (!string.IsNullOrWhiteSpace(upgradeTreeShipName))
                return upgradeTreeShipName.Trim();

            if (prefab != null && !string.IsNullOrWhiteSpace(prefab.name))
                return DisplayNameFormatting.FormatPrefabShipName(prefab.name);

            if (!string.IsNullOrWhiteSpace(chassisId))
                return DisplayNameFormatting.FormatPrefabShipName(chassisId);

            return string.Empty;
        }

        /// <summary>
        /// Writes the formatted prefab name into <see cref="upgradeTreeShipName"/> when that
        /// field is still blank. Editor OnValidate and the family inspector call this so
        /// designers see Space Excalibur 7 instead of an empty box. Returns true when it wrote.
        /// </summary>
        public bool TryPrepopulateUpgradeTreeShipName()
        {
            if (!string.IsNullOrWhiteSpace(upgradeTreeShipName))
                return false;
            if (prefab == null || string.IsNullOrWhiteSpace(prefab.name))
                return false;

            string generated = DisplayNameFormatting.FormatPrefabShipName(prefab.name);
            if (string.IsNullOrWhiteSpace(generated))
                return false;

            upgradeTreeShipName = generated;
            return true;
        }

        /// <summary>
        /// Copy used by a planet's rolled tree. Prefab, art, and power bakes are shared
        /// with the pool row. Only the grade and the object identity change, so one
        /// planet can place this hull at level 2 while another places it at level 5
        /// without writing the shared asset.
        /// </summary>
        /// <param name="grade">Tree level 1–6 this planet assigned.</param>
        /// <returns>A new row. Nested sprite lists are the same references; do not mutate them.</returns>
        public ShipFamilyChassisTierEntry CloneAtGrade(int grade)
        {
            return new ShipFamilyChassisTierEntry
            {
                chassisId = chassisId,
                upgradeTreeShipName = upgradeTreeShipName,
                prefab = prefab,
                menuPreviewSprite = menuPreviewSprite,
                teamMenuPreviewSprites = teamMenuPreviewSprites,
                theatricalMenuPreviewSprite = theatricalMenuPreviewSprite,
                teamTheatricalMenuPreviewSprites = teamTheatricalMenuPreviewSprites,
                minHomePlanetLevel = Mathf.Max(1, grade),
                powerScore = powerScore,
                powerScoreAtMaxLevel = powerScoreAtMaxLevel,
                powerScoreBreakdown = powerScoreBreakdown,
                powerScoreBreakdownAtShipLevel = powerScoreBreakdownAtShipLevel,
                componentMass = componentMass,
                lockedInUpgradeTree = false,
            };
        }

        /// <summary>
        /// Menu thumbnail for this hull. Prefers a team-tinted top-down sprite, then the
        /// shared top-down slot. Theatrical generate only writes <see cref="theatricalMenuPreviewSprite"/>
        /// / <see cref="teamTheatricalMenuPreviewSprites"/>, so those are the fallback —
        /// otherwise the upgrade tree stays blank after a theatrical rebuild.
        /// </summary>
        public Sprite GetMenuPreviewSprite(TeamManager.Team team = TeamManager.Team.None)
        {
            Sprite teamSprite = FindTeamMenuPreview(teamMenuPreviewSprites, team);
            if (teamSprite != null)
                return teamSprite;
            if (menuPreviewSprite != null)
                return menuPreviewSprite;

            teamSprite = FindTeamMenuPreview(teamTheatricalMenuPreviewSprites, team);
            if (teamSprite != null)
                return teamSprite;
            return theatricalMenuPreviewSprite;
        }

        /// <summary>
        /// 3/4 hero thumbnail. Team theatrical first, then the shared theatrical slot,
        /// then <see cref="GetMenuPreviewSprite"/> so a family that only ran top-down
        /// generate still has a thumb.
        /// </summary>
        public Sprite GetTheatricalMenuPreviewSprite(TeamManager.Team team = TeamManager.Team.None)
        {
            Sprite teamSprite = FindTeamMenuPreview(teamTheatricalMenuPreviewSprites, team);
            if (teamSprite != null)
                return teamSprite;
            if (theatricalMenuPreviewSprite != null)
                return theatricalMenuPreviewSprite;
            return GetMenuPreviewSprite(team);
        }

        static Sprite FindTeamMenuPreview(List<ShipFamilyTeamMenuPreview> list, TeamManager.Team team)
        {
            if (team == TeamManager.Team.None || list == null)
                return null;
            for (int i = 0; i < list.Count; i++)
            {
                ShipFamilyTeamMenuPreview entry = list[i];
                if (entry != null && entry.team == team && entry.sprite != null)
                    return entry.sprite;
            }

            return null;
        }
    }

    /// <summary>Team-specific menu sprite override for a chassis tier.</summary>
    [Serializable]
    public class ShipFamilyTeamMenuPreview
    {
        public string variantName;
        public TeamManager.Team team = TeamManager.Team.None;
        public Sprite sprite;
    }

    /// <summary>Material list applied to hull proxies for one team color variant.</summary>
    [Serializable]
    public class ShipFamilyTeamMaterialSet
    {
        public string variantName;
        public TeamId team = TeamId.None;
        public List<Material> materials = new List<Material>();
    }
}
