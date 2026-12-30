using System;
using System.Collections.Generic;
using UnityEngine;
using TitanOrbit.Core;

namespace TitanOrbit.Data
{
    /// <summary>
    /// ScriptableObject mapping each planet to a <see cref="ShipFamilyDefinition"/> and optional planet skin.
    /// Home planet (id 0) always resolves to AstroEagle; neutrals / captured planets use indices 1–11 rolled
    /// at spawn into <c>PlanetState.ShipFamilyConfigIndex</c>. Neutral planets also roll their own
    /// <c>PlanetState.BulletBankIndex</c>; homes stay Laserbolt (family assets default to Laserbolt). Prefabs,
    /// chassis ids, unlock tiers, and gem costs come from each family's <c>upgradeTree</c>. World labels use
    /// <see cref="GetPlanetDisplayName"/> (proper place names via <see cref="PlanetDisplayNames"/>,
    /// or a filled <see cref="ShipFamilyEntry.planetName"/>). <see cref="ShipFamilyEntry.planetMaterial"/>
    /// ties that family to a recognizable CW PLANETS surface so players can spot the ship tree from the
    /// planet look even when neutral placement is randomized. Paired with <see cref="PlanetShipFamilyAssignment"/>.
    /// </summary>
    [CreateAssetMenu(fileName = "PlanetShipFamilyConfig", menuName = "Titan Orbit/Planet Ship Family Config")]
    public class PlanetShipFamilyConfig : ScriptableObject
    {
        /// <summary>
        /// One config-list slot: ship family + optional world-skin material for neutrals that roll this index.
        /// Index 0 is reserved for home / AstroEagle (homes still use tropical water materials by team).
        /// </summary>
        [Serializable]
        public class ShipFamilyEntry
        {
            [Tooltip("List-slot label only (0 = home). Runtime neutrals use ShipFamilyConfigIndex, not this id.")]
            public int planetId;

            [Tooltip("Ship family definition. Prefabs and unlock tiers come from its upgradeTree.")]
            public ShipFamilyDefinition shipFamilyDefinition;

            [Tooltip("Optional display name; when empty, familyId from shipFamilyDefinition is used.")]
            public string familyName;

            [Tooltip(
                "Optional proper world name for planets that roll this family. When empty, " +
                "GetPlanetDisplayName uses PlanetDisplayNames (unique per PlanetId). " +
                "Does not replace familyName on ships or upgrade trees.")]
            public string planetName;

            [Tooltip(
                "Neutral / captured planet surface material for this family. Homes ignore this and use " +
                "PlanetMaterialPool water materials by team. Leave empty to fall back to planetId % pool.")]
            public Material planetMaterial;

            [Tooltip(
                "Optional override for this list slot's turret recipe. Prefer authoring " +
                "ShipFamilyDefinition.planetaryDefense instead. Leave empty to use the family " +
                "definition's recipe, then Resources/PlanetaryDefenseConfig.")]
            public PlanetaryDefenseConfig defenseConfig;

            /// <summary>
            /// True when the designer took the whole family out of the game. The row stays, because
            /// planets and ships remember a family by its place in this list. Neutral planets just
            /// never get it (<see cref="PlanetShipFamilyAssignment.RollNeutralFamilyConfigIndex"/>).
            /// </summary>
            [Tooltip("Ticked = no planet gets this family. The Ship Families screen has a switch for it. "
                + "Does nothing on the first row, because every team starts with that family.")]
            public bool leaveOut;
        }

        [Tooltip("Ordered list: index 0 = home planet family, index 1 = planet 1, etc.")]
        public List<ShipFamilyEntry> families = new List<ShipFamilyEntry>();

        const string ResourcesLoadName = "PlanetShipFamilyConfig";

        static PlanetShipFamilyConfig s_Cached;

        /// <summary>
        /// Single Resources load of this asset. Cached after first resolve — the asset
        /// references every family chassis, and <c>Resources.Load</c> on dedicated walks
        /// stripped prefabs (~10ms). Card / bank lookups were paying that every tick.
        /// </summary>
        public static PlanetShipFamilyConfig LoadDefault()
        {
            if (s_Cached != null)
                return s_Cached;

            s_Cached = Resources.Load<PlanetShipFamilyConfig>(ResourcesLoadName);
            return s_Cached;
        }

        /// <summary>
        /// Linear index into <see cref="ShipFamilyDefinition.upgradeTree"/>: sum of per-level slot counts for levels &lt; L, plus branch.
        /// Level 7 has 3 slots (MEGA); levels 1–6 have L slots each → total 24 tiers before repeating.
        /// </summary>
        public static int GetLadderLinearIndex(int level, int branchIndex)
        {
            // --- Compute value ---
            if (level < 1 || level > 7) return -1;
            int count = UpgradeTree.GetShipCountForLevel(level);
            if (branchIndex < 0 || branchIndex >= count) return -1;
            int offset = 0;
            for (int L = 1; L < level; L++)
                offset += UpgradeTree.GetShipCountForLevel(L);
            return offset + branchIndex;
        }

        /// <summary>Gets the family entry for the given planet.</summary>
        public ShipFamilyEntry GetFamilyForPlanet(int planetId) =>
            GetFamilyForPlanet(planetId, isHomePlanet: false, shipFamilyConfigIndex: -1);

        /// <summary>Resolves ship family using ECS planet state when available.</summary>
        public ShipFamilyEntry GetFamilyForPlanet(int planetId, bool isHomePlanet, int shipFamilyConfigIndex = -1)
        {
            int configIndex = ResolveConfigIndex(planetId, isHomePlanet, shipFamilyConfigIndex);
            return GetFamilyByConfigIndex(configIndex);
        }

        /// <summary>
        /// Family definition whose <see cref="ShipFamilyDefinition.familyId"/> matches
        /// <paramref name="familyId"/> (AstroEagle, CosmicShark, …).
        /// </summary>
        public ShipFamilyDefinition GetFamilyDefinitionByFamilyId(string familyId)
        {
            if (string.IsNullOrWhiteSpace(familyId) || families == null)
                return null;

            string want = familyId.Trim();
            for (int i = 0; i < families.Count; i++)
            {
                ShipFamilyDefinition family = families[i]?.shipFamilyDefinition;
                if (family == null || string.IsNullOrWhiteSpace(family.familyId))
                    continue;
                if (string.Equals(family.familyId.Trim(), want, StringComparison.OrdinalIgnoreCase))
                    return family;
            }

            return null;
        }

        /// <summary>Gets a family entry by config list index (0 = home / AstroEagle).</summary>
        public ShipFamilyEntry GetFamilyByConfigIndex(int configIndex)
        {
            // --- Compute value ---
            if (families == null || families.Count == 0)
                return null;
            configIndex = Mathf.Clamp(configIndex, 0, families.Count - 1);
            return families[configIndex];
        }

        /// <summary>
        /// Player-facing family label for a config list slot (AstroEagle → "Astro Eagle").
        /// Prefers designer <see cref="ShipFamilyEntry.familyName"/>, then camel-splits familyId.
        /// </summary>
        /// <param name="configIndex">Index into <see cref="families"/> (0 = home).</param>
        public string GetFamilyDisplayName(int configIndex)
        {
            return FormatFamilyDisplayName(GetFamilyByConfigIndex(configIndex));
        }

        /// <summary>
        /// Player-facing ship family for a planet (Astro Eagle, Cosmic Shark, …).
        /// Same resolve path as <see cref="GetPlanetDisplayName"/>: homes force the home family,
        /// neutrals use the ghosted <c>ShipFamilyConfigIndex</c>. Used by the minimap hover tip
        /// under the proper world name.
        /// </summary>
        /// <param name="planetId">Stable planet id (homes = team id, neutrals ≥ 100).</param>
        /// <param name="isHomePlanet">True for team home worlds — forces the home family.</param>
        /// <param name="shipFamilyConfigIndex">Ghosted <c>PlanetState.ShipFamilyConfigIndex</c> (−1 = infer).</param>
        /// <returns>Display name, or empty when the family row is missing.</returns>
        public string GetFamilyDisplayName(int planetId, bool isHomePlanet, int shipFamilyConfigIndex = -1)
        {
            return FormatFamilyDisplayName(GetFamilyForPlanet(planetId, isHomePlanet, shipFamilyConfigIndex));
        }

        /// <summary>
        /// Family label whose authored fallback gun is uniquely <paramref name="bankIndex"/>.
        /// Empty when none or more than one family share that bank (all families now
        /// default to Laserbolt, so this is empty for the shared default).
        /// </summary>
        /// <param name="bankIndex"><c>BulletVfxBank</c> category the HUD tile represents.</param>
        public string GetFamilyDisplayNameForDefaultBank(int bankIndex)
        {
            return TryGetUniqueFamilyEntryForDefaultBank(bankIndex, out ShipFamilyEntry entry)
                ? FormatFamilyDisplayName(entry)
                : string.Empty;
        }

        /// <summary>
        /// Family whose authored fallback gun is uniquely <paramref name="bankIndex"/>.
        /// False when several families share that bank (Laserbolt after the shared default).
        /// </summary>
        public bool TryGetFamilyForDefaultBank(int bankIndex, out ShipFamilyDefinition family)
        {
            family = null;
            if (!TryGetUniqueFamilyEntryForDefaultBank(bankIndex, out ShipFamilyEntry entry))
                return false;
            family = entry.shipFamilyDefinition;
            return family != null;
        }

        /// <summary>
        /// Exactly one catalog row whose family fallback equals <paramref name="bankIndex"/>.
        /// Shared Laserbolt (every family) must not claim a single owner — otherwise B-key
        /// visual swap would restyle every Laserbolt hull as Astro Eagle.
        /// </summary>
        bool TryGetUniqueFamilyEntryForDefaultBank(int bankIndex, out ShipFamilyEntry entry)
        {
            entry = null;
            if (families == null || bankIndex < 0)
                return false;

            ShipFamilyEntry found = null;
            int matches = 0;
            for (int i = 0; i < families.Count; i++)
            {
                var candidate = families[i];
                var family = candidate != null ? candidate.shipFamilyDefinition : null;
                if (family == null)
                    continue;
                if (BulletBankProfileUtility.ResolveBankIndexForFamily(family) != bankIndex)
                    continue;
                found = candidate;
                matches++;
                if (matches > 1)
                    return false;
            }

            if (matches != 1)
                return false;
            entry = found;
            return true;
        }

        /// <summary>Designer name, else spaced familyId (AstroEagle → Astro Eagle).</summary>
        static string FormatFamilyDisplayName(ShipFamilyEntry entry)
        {
            if (entry == null)
                return string.Empty;

            // Inspector override wins so "Cosmic Shark" can differ from familyId CosmicShark.
            if (!string.IsNullOrWhiteSpace(entry.familyName))
                return entry.familyName.Trim();

            string familyId = entry.shipFamilyDefinition != null ? entry.shipFamilyDefinition.familyId : null;
            if (string.IsNullOrWhiteSpace(familyId))
                return string.Empty;
            return DisplayNameFormatting.SplitCamelCase(familyId.Trim());
        }

        /// <summary>
        /// Planet surface material authored on the family entry at <paramref name="configIndex"/>.
        /// Returns null for missing entries or when the designer left <see cref="ShipFamilyEntry.planetMaterial"/> empty
        /// (caller should fall back to <see cref="PlanetMaterialPool"/>).
        /// </summary>
        /// <param name="configIndex">Index into <see cref="families"/> (same as ghosted ShipFamilyConfigIndex).</param>
        public Material GetPlanetMaterialForConfigIndex(int configIndex)
        {
            // --- Resolve authored skin ---
            ShipFamilyEntry entry = GetFamilyByConfigIndex(configIndex);
            return entry != null ? entry.planetMaterial : null;
        }

        /// <summary>Resolves config list index for a planet. Home planets always use AstroEagle (index 0).</summary>
        public int ResolveConfigIndex(int planetId, bool isHomePlanet, int shipFamilyConfigIndex = -1)
        {
            // --- Resolve value ---
            if (families == null || families.Count == 0)
                return 0;

            if (isHomePlanet || planetId == 0)
                return GetHomeFamilyConfigIndex();

            if (shipFamilyConfigIndex > 0 && shipFamilyConfigIndex < families.Count)
                return shipFamilyConfigIndex;

            if (planetId >= 100)
                return GetNonHomeFamilyConfigIndex(planetId - 100);

            for (int i = 0; i < families.Count; i++)
            {
                var f = families[i];
                if (f != null && f.planetId == planetId)
                    return i;
            }

            return GetNonHomeFamilyConfigIndex(Mathf.Abs(planetId));
        }

        /// <summary>Config list index for home planets (AstroEagle). [TITAN-ORBIT] Home always uses index 0.</summary>
        public int GetHomeFamilyConfigIndex()
        {
            // --- Compute value ---
            if (families == null || families.Count == 0)
                return 0;

            for (int i = 0; i < families.Count; i++)
            {
                if (families[i]?.planetId == 0)
                    return i;
            }

            return 0;
        }

        /// <summary>Number of captured-planet families (excludes home entry at index 0).</summary>
        public int GetNonHomeFamilyCount() => families == null ? 0 : Mathf.Max(0, families.Count - 1);

        /// <summary>
        /// True when players can meet this family in a match. The home family (index 0) always is,
        /// because every team starts with it.
        /// </summary>
        /// <param name="configIndex">Index into <see cref="families"/>.</param>
        public bool IsFamilyInGame(int configIndex)
        {
            if (families == null || configIndex < 0 || configIndex >= families.Count)
                return false;
            return configIndex == 0 || families[configIndex] == null || !families[configIndex].leaveOut;
        }

        /// <summary>How many families neutral planets can get: all but home and the excluded ones.</summary>
        public int GetNeutralFamilyCount()
        {
            int count = 0;
            for (int i = 1; families != null && i < families.Count; i++)
            {
                if (IsFamilyInGame(i))
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Config index of the n-th family neutral planets can get. Excluded families are stepped
        /// over, so the others keep their own index.
        /// </summary>
        /// <param name="ordinal">0 up to <see cref="GetNeutralFamilyCount"/>.</param>
        /// <returns>The config index, or the home family when there is no such family.</returns>
        public int GetNeutralFamilyConfigIndex(int ordinal)
        {
            for (int i = 1; families != null && i < families.Count; i++)
            {
                if (IsFamilyInGame(i) && ordinal-- == 0)
                    return i;
            }

            return GetHomeFamilyConfigIndex();
        }

        /// <summary>Wraps a procedural ordinal into a non-home config index (1-based slot).</summary>
        public int GetNonHomeFamilyConfigIndex(int ordinal)
        {
            // --- Compute value ---
            int nonHomeCount = GetNeutralFamilyCount();
            if (nonHomeCount <= 0)
                return GetHomeFamilyConfigIndex();
            return GetNeutralFamilyConfigIndex(Mathf.Abs(ordinal) % nonHomeCount);
        }

        /// <summary>Chassis ID at the ladder slot for this planet's resolved ship family.</summary>
        public string GetChassisIdForLadderSlot(int planetId, int level, int branchIndex, bool isHomePlanet = false, int shipFamilyConfigIndex = -1)
        {
            // --- Compute value ---
            int idx = GetLadderLinearIndex(level, branchIndex);
            if (idx < 0)
                return null;
            return GetChassisIdForPlanetAndIndex(planetId, idx, isHomePlanet, shipFamilyConfigIndex);
        }

        /// <summary>Legacy lookup by planet id only — prefer overload with isHomePlanet / config index.</summary>
        public ShipFamilyEntry GetFamilyForPlanetLegacy(int planetId)
        {
            // --- Compute value ---
            if (families == null || families.Count == 0) return null;
            for (int i = 0; i < families.Count; i++)
            {
                var f = families[i];
                if (f != null && f.planetId == planetId)
                    return f;
            }
            int safeId = planetId < 0 ? 0 : planetId;
            int index = safeId % families.Count;
            return families[index];
        }

        /// <summary>
        /// World-space / minimap planet label. Same string as
        /// <see cref="GetPlanetDisplayName"/> with home/family inferred from id only.
        /// Prefer the overload that passes <c>IsHomePlanet</c> and <c>ShipFamilyConfigIndex</c>.
        /// </summary>
        /// <param name="planetId">Stable <c>PlanetState.PlanetId</c>.</param>
        public string GetPlanetDisplayNameFromFamilyId(int planetId) =>
            GetPlanetDisplayName(planetId, isHomePlanet: false, shipFamilyConfigIndex: -1);

        /// <summary>
        /// Default gun type for this planet (Fireballs, Rift, Laserbolt, …).
        /// Prefers the planet's rolled <paramref name="bulletBankIndex"/>; falls back to the
        /// family Laserbolt asset default when the bank was not stamped. Empty when missing.
        /// </summary>
        /// <param name="planetId">Stable <c>PlanetState.PlanetId</c>.</param>
        /// <param name="isHomePlanet">True for team home worlds — forces config index 0.</param>
        /// <param name="shipFamilyConfigIndex">Ghosted <c>PlanetState.ShipFamilyConfigIndex</c> (−1 = infer).</param>
        /// <param name="bulletBankIndex">Ghosted <c>PlanetState.BulletBankIndex</c> (−1 = family fallback).</param>
        public string GetPlanetBulletTypeName(
            int planetId,
            bool isHomePlanet,
            int shipFamilyConfigIndex = -1,
            int bulletBankIndex = -1)
        {
            // --- Planet roll wins ---
            // [TITAN-ORBIT] Family assets all default to Laserbolt. The fun is the per-planet
            // gun rolled at spawn, so Cosmic Shark can be Fireballs this match and Plasma next.
            if (bulletBankIndex >= 0)
                return BulletBankProfileUtility.FormatBankCategoryName(
                    PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(bulletBankIndex));

            ShipFamilyEntry entry = GetFamilyForPlanet(planetId, isHomePlanet, shipFamilyConfigIndex);
            ShipFamilyDefinition family = entry != null ? entry.shipFamilyDefinition : null;
            return BulletBankProfileUtility.FormatFamilyBulletTypeName(family);
        }

        /// <summary>
        /// Resolves the player-facing planet name. Planets are places — this is a proper world
        /// name, not the ship family (Astro Eagle stays on hulls and the upgrade tree).
        /// <para>
        /// Designer <see cref="ShipFamilyEntry.planetName"/> on the family row wins when set.
        /// Otherwise <see cref="PlanetDisplayNames"/> picks a stable name from
        /// <paramref name="planetId"/> (homes by team, neutrals from id 100 upward).
        /// </para>
        /// </summary>
        /// <param name="planetId">Stable planet id (homes = team id, neutrals ≥ 100).</param>
        /// <param name="isHomePlanet">True for team home worlds — uses the capital-name list.</param>
        /// <param name="shipFamilyConfigIndex">Ghosted <c>PlanetState.ShipFamilyConfigIndex</c> (−1 = infer). Used only for a filled <c>planetName</c> override.</param>
        /// <returns>Display name, or empty when both the override and the catalog miss.</returns>
        public string GetPlanetDisplayName(int planetId, bool isHomePlanet, int shipFamilyConfigIndex = -1)
        {
            // --- Optional designer world name on this family row ---
            // [TITAN-ORBIT] familyName is the ship tree label. planetName is the place name.
            // Leaving planetName blank (the default) keeps every body unique via PlanetId.
            ShipFamilyEntry entry = GetFamilyForPlanet(planetId, isHomePlanet, shipFamilyConfigIndex);
            if (entry != null && !string.IsNullOrWhiteSpace(entry.planetName))
                return entry.planetName.Trim();

            // --- Unique catalog name ---
            return PlanetDisplayNames.Resolve(planetId, isHomePlanet);
        }

        /// <summary>
        /// Resolves <see cref="ShipFamilyDefinition"/> from a chassis id prefix (e.g. <c>AstroEagle_01</c> → AstroEagle family).
        /// </summary>
        public ShipFamilyDefinition GetShipFamilyDefinitionForChassisId(string chassisId)
        {
            // --- Compute value ---
            if (string.IsNullOrEmpty(chassisId) || families == null) return null;
            int underscoreIdx = chassisId.IndexOf('_');
            if (underscoreIdx <= 0) return null;
            string familyNamePrefix = chassisId.Substring(0, underscoreIdx);

            foreach (var f in families)
            {
                if (f?.shipFamilyDefinition == null) continue;
                string entryFamilyName = f.shipFamilyDefinition.familyId;
                if (string.IsNullOrEmpty(entryFamilyName) || !entryFamilyName.Equals(familyNamePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                return f.shipFamilyDefinition;
            }

            return null;
        }

        /// <summary>Gets the ship prefab for chassisId and planet. Resolves from the entry's ShipFamilyDefinition upgradeTree.</summary>
        public GameObject GetPrefabForChassisAndPlanet(string chassisId, int planetId)
        {
            // --- Compute value ---
            if (string.IsNullOrEmpty(chassisId)) return null;
            ShipFamilyEntry family = GetFamilyForPlanet(planetId);
            if (family?.shipFamilyDefinition?.upgradeTree == null) return null;

            foreach (var tier in family.shipFamilyDefinition.upgradeTree)
            {
                if (tier != null && tier.chassisId == chassisId && tier.prefab != null)
                    return tier.prefab;
            }
            return null;
        }

        /// <summary>Gets prefab by chassisId. Resolves family by name prefix in chassisId from each entry's ShipFamilyDefinition.</summary>
        public GameObject GetPrefabByChassisId(string chassisId)
        {
            // --- Compute value ---
            if (string.IsNullOrEmpty(chassisId) || families == null) return null;
            int underscoreIdx = chassisId.IndexOf('_');
            if (underscoreIdx <= 0) return null;
            string familyNamePrefix = chassisId.Substring(0, underscoreIdx);

            foreach (var f in families)
            {
                if (f?.shipFamilyDefinition?.upgradeTree == null) continue;
                string entryFamilyName = f.shipFamilyDefinition.familyId;
                if (string.IsNullOrEmpty(entryFamilyName) || !entryFamilyName.Equals(familyNamePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var tier in f.shipFamilyDefinition.upgradeTree)
                {
                    if (tier != null && tier.chassisId == chassisId && tier.prefab != null)
                        return tier.prefab;
                }
                return null;
            }
            return null;
        }

        /// <summary>
        /// Orbit Menu thumbnail for this chassis. Prefers the theatrical (3/4 hero) sprite
        /// the family inspector generates, then the older top-down slot.
        /// </summary>
        public Sprite GetMenuPreviewSpriteForChassisId(string chassisId, TeamManager.Team team = TeamManager.Team.None)
        {
            // --- Resolve family + tier ---
            if (string.IsNullOrEmpty(chassisId) || families == null) return null;
            int underscoreIdx = chassisId.IndexOf('_');
            if (underscoreIdx <= 0) return null;
            string familyNamePrefix = chassisId.Substring(0, underscoreIdx);

            foreach (var f in families)
            {
                if (f?.shipFamilyDefinition?.upgradeTree == null) continue;
                string entryFamilyName = f.shipFamilyDefinition.familyId;
                if (string.IsNullOrEmpty(entryFamilyName) || !entryFamilyName.Equals(familyNamePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var tier in f.shipFamilyDefinition.upgradeTree)
                {
                    if (tier == null || tier.chassisId != chassisId)
                        continue;

                    // Theatrical generate writes theatrical* fields; top-down writes menuPreview*.
                    Sprite theatrical = tier.GetTheatricalMenuPreviewSprite(team);
                    if (theatrical != null)
                        return theatrical;
                    return tier.GetMenuPreviewSprite(team);
                }
                return null;
            }
            return null;
        }

        /// <summary>
        /// Orbit Menu name for a chassis: authored <c>upgradeTreeShipName</c>, or the
        /// formatted prefab (SpaceExcalibur_7 → Space Excalibur 7) when that field is blank.
        /// </summary>
        public string GetUpgradeTreeShipNameForChassisId(string chassisId)
        {
            // --- Compute value ---
            if (string.IsNullOrEmpty(chassisId) || families == null) return null;
            int underscoreIdx = chassisId.IndexOf('_');
            if (underscoreIdx <= 0) return null;
            string familyNamePrefix = chassisId.Substring(0, underscoreIdx);

            foreach (var f in families)
            {
                if (f?.shipFamilyDefinition?.upgradeTree == null) continue;
                string entryFamilyName = f.shipFamilyDefinition.familyId;
                if (string.IsNullOrEmpty(entryFamilyName) || !entryFamilyName.Equals(familyNamePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var tier in f.shipFamilyDefinition.upgradeTree)
                {
                    if (tier != null && tier.chassisId == chassisId)
                    {
                        string resolved = tier.ResolveUpgradeTreeShipName();
                        return string.IsNullOrEmpty(resolved) ? null : resolved;
                    }
                }
                return null;
            }
            return null;
        }

        /// <summary>
        /// Chassis card title: formatted prefab/authored name, then chassis id if both are empty.
        /// </summary>
        static string ResolveChassisDisplayName(ShipFamilyChassisTierEntry tier)
        {
            if (tier == null)
                return string.Empty;

            string name = tier.ResolveUpgradeTreeShipName();
            return !string.IsNullOrWhiteSpace(name) ? name : (tier.chassisId ?? string.Empty);
        }

        /// <summary>Upgrade-tree tier entry for a chassis ID, or null.</summary>
        public ShipFamilyChassisTierEntry GetTierEntryForChassisId(string chassisId)
        {
            // --- Compute value ---
            if (string.IsNullOrEmpty(chassisId) || families == null) return null;
            int underscoreIdx = chassisId.IndexOf('_');
            if (underscoreIdx <= 0) return null;
            string familyNamePrefix = chassisId.Substring(0, underscoreIdx);

            foreach (var f in families)
            {
                if (f?.shipFamilyDefinition?.upgradeTree == null) continue;
                string entryFamilyName = f.shipFamilyDefinition.familyId;
                if (string.IsNullOrEmpty(entryFamilyName) || !entryFamilyName.Equals(familyNamePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var tier in f.shipFamilyDefinition.upgradeTree)
                {
                    if (tier != null && tier.chassisId == chassisId)
                        return tier;
                }
                return null;
            }
            return null;
        }

        /// <summary>
        /// Gems to buy this chassis: the sum of its parts at <paramref name="shipLevel"/>
        /// with every ability maxed to that level, each priced from <see cref="StatGemRates"/>.
        /// The orbit-tree pill and the server debit both read this.
        /// </summary>
        public int GetPurchaseGemCostForChassisId(string chassisId, int shipLevel)
        {
            return StatGemPricing.PriceFamilyHull(this, chassisId, shipLevel);
        }

        /// <summary>Power score breakdown for this chassis from baked data or live prefab sum.</summary>
        public ShipFamilyPowerScoreBreakdown GetPowerScoreBreakdownForChassisId(string chassisId)
        {
            // --- Compute value ---
            if (string.IsNullOrEmpty(chassisId) || families == null) return default;
            int underscoreIdx = chassisId.IndexOf('_');
            if (underscoreIdx <= 0) return default;
            string familyNamePrefix = chassisId.Substring(0, underscoreIdx);

            foreach (var f in families)
            {
                if (f?.shipFamilyDefinition?.upgradeTree == null) continue;
                string entryFamilyName = f.shipFamilyDefinition.familyId;
                if (string.IsNullOrEmpty(entryFamilyName) || !entryFamilyName.Equals(familyNamePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var tier in f.shipFamilyDefinition.upgradeTree)
                {
                    if (tier == null || tier.chassisId != chassisId)
                        continue;

                    if (tier.powerScoreBreakdown.HasDisplayStats)
                        return tier.powerScoreBreakdown;

                    if (tier.prefab != null &&
                        ShipFamilyStatsCalculator.TrySumFromPrefab(
                            tier.prefab,
                            f.shipFamilyDefinition,
                            shipLevel: 1,
                            out ShipComponentAbilityStats stats))
                    {
                        return ShipFamilyPowerScoreBreakdown.FromSummedShipStats(
                            ShipComponentStoreData.GetEffectiveStatsAtShipLevel(stats, 1));
                    }

                    return default;
                }
                return default;
            }
            return default;
        }

        /// <summary>
        /// Upgrade-tree power-bar breakdown at <paramref name="shipLevel"/> with zero
        /// ability purchases (the hull as bought, before bottom-HUD upgrades).
        /// Does not change level-1 <see cref="GetPowerScoreBreakdownForChassisId"/>.
        /// </summary>
        public ShipFamilyPowerScoreBreakdown GetPowerScoreBreakdownForChassisIdAtShipLevel(
            string chassisId,
            int shipLevel)
        {
            ShipFamilyDefinition family = GetShipFamilyDefinitionForChassisId(chassisId);
            ShipFamilyChassisTierEntry tier = GetTierEntryForChassisId(chassisId);
            return ShipFamilyPowerBarNorm.GetBreakdownAtShipLevel(family, tier, shipLevel);
        }

        /// <summary>
        /// Ten regular-family maxes for equal-slot power bars (cached; all families ×
        /// L1–L6 chassis at tree level). MEGA hulls use
        /// <see cref="ShipFamilyPowerBarNorm.GetMegaMaxPerStat"/> instead.
        /// </summary>
        public ShipPowerBarStatMaxes GetGlobalPowerBarStatMaxes() =>
            ShipFamilyPowerBarNorm.GetGlobalMaxPerStat(this);

        /// <summary>Gets chassis ID for the given planet and ship index (0-based). Uses the entry's ShipFamilyDefinition upgradeTree.</summary>
        public string GetChassisIdForPlanetAndIndex(int planetId, int index, bool isHomePlanet = false, int shipFamilyConfigIndex = -1)
        {
            // --- Compute value ---
            ShipFamilyEntry family = GetFamilyForPlanet(planetId, isHomePlanet, shipFamilyConfigIndex);
            if (family?.shipFamilyDefinition?.upgradeTree == null) return null;
            if (index < 0 || index >= family.shipFamilyDefinition.upgradeTree.Count) return null;

            var tier = family.shipFamilyDefinition.upgradeTree[index];
            if (tier != null) return tier.chassisId;
            return null;
        }

        /// <summary>Gets the chassis at the given index for the planet (from that planet's ShipFamilyDefinition upgrade tree).</summary>
        public ShipChassisDefinition GetChassisByIndex(int planetId, int index)
        {
            // --- Compute value ---
            if (index < 0) return null;
            ShipFamilyEntry family = GetFamilyForPlanet(planetId);
            if (family?.shipFamilyDefinition?.upgradeTree == null) return null;
            if (index >= family.shipFamilyDefinition.upgradeTree.Count) return null;

            var tier = family.shipFamilyDefinition.upgradeTree[index];
            if (tier == null) return null;

            var chassis = ScriptableObject.CreateInstance<ShipChassisDefinition>();
            chassis.chassisId = tier.chassisId;
            chassis.shipFamily = family.shipFamilyDefinition.familyId;
            chassis.displayName = ResolveChassisDisplayName(tier);
            chassis.basePrefab = tier.prefab;
            chassis.originPlanetId = planetId;
            chassis.minHomePlanetLevel = tier.minHomePlanetLevel;
            return chassis;
        }

        /// <summary>Gets the index of the chassis in the given planet's upgrade tree, or -1.</summary>
        public int GetIndexForChassisIdForPlanet(string chassisId, int planetId)
        {
            // --- Compute value ---
            if (string.IsNullOrEmpty(chassisId)) return -1;
            ShipFamilyEntry family = GetFamilyForPlanet(planetId);
            if (family?.shipFamilyDefinition?.upgradeTree == null) return -1;
            var tree = family.shipFamilyDefinition.upgradeTree;
            for (int i = 0; i < tree.Count; i++)
            {
                if (tree[i] != null && tree[i].chassisId == chassisId)
                    return i;
            }
            return -1;
        }

        /// <summary>Gets the index for chassis ID in the home planet (planet 0) upgrade tree.</summary>
        public int GetIndexForChassisId(string chassisId)
        {
            return GetIndexForChassisIdForPlanet(chassisId, 0);
        }

        /// <summary>Gets chassis by ID by searching all families' upgrade trees.</summary>
        public ShipChassisDefinition GetChassisByChassisId(string chassisId)
        {
            // --- Compute value ---
            if (string.IsNullOrEmpty(chassisId) || families == null) return null;
            foreach (var f in families)
            {
                if (f?.shipFamilyDefinition?.upgradeTree == null) continue;
                foreach (var tier in f.shipFamilyDefinition.upgradeTree)
                {
                    if (tier != null && tier.chassisId == chassisId)
                    {
                        var chassis = ScriptableObject.CreateInstance<ShipChassisDefinition>();
                        chassis.chassisId = tier.chassisId;
                        chassis.shipFamily = f.shipFamilyDefinition.familyId;
                        chassis.displayName = ResolveChassisDisplayName(tier);
                        chassis.basePrefab = tier.prefab;
                        chassis.originPlanetId = f.planetId;
                        chassis.minHomePlanetLevel = tier.minHomePlanetLevel;
                        return chassis;
                    }
                }
            }
            return null;
        }

        /// <summary>Gets prefab for chassis ID (searches all families). Alias for GetPrefabByChassisId.</summary>
        public GameObject GetPrefabForChassisId(string chassisId)
        {
            return GetPrefabByChassisId(chassisId);
        }

        /// <summary>Builds unlock entries for the given planet at the given home planet level (tier filtering by minHomePlanetLevel).</summary>
        public List<ShipUnlockEntry> GetUnlockedEntriesForPlanet(int homePlanetLevel, int planetId)
        {
            // --- Compute value ---
            var result = new List<ShipUnlockEntry>();
            ShipFamilyEntry family = GetFamilyForPlanet(planetId);
            if (family?.shipFamilyDefinition?.upgradeTree == null) return result;

            foreach (var tier in family.shipFamilyDefinition.upgradeTree)
            {
                if (tier == null) continue;
                if (homePlanetLevel < tier.minHomePlanetLevel) continue;

                var chassis = ScriptableObject.CreateInstance<ShipChassisDefinition>();
                chassis.chassisId = tier.chassisId;
                chassis.shipFamily = family.shipFamilyDefinition.familyId;
                chassis.displayName = ResolveChassisDisplayName(tier);
                chassis.basePrefab = tier.prefab;
                chassis.originPlanetId = planetId;
                chassis.minHomePlanetLevel = tier.minHomePlanetLevel;

                result.Add(new ShipUnlockEntry
                {
                    chassis = chassis,
                    minHomePlanetLevel = tier.minHomePlanetLevel,
                    gemCost = GetPurchaseGemCostForChassisId(tier.chassisId, tier.minHomePlanetLevel)
                });
            }
            return result;
        }

        /// <summary>Returns all chassis unlocked at the given home planet level for the home planet (planet 0).</summary>
        public List<ShipChassisDefinition> GetUnlockedChassis(int homePlanetLevel)
        {
            // --- Compute value ---
            var entries = GetUnlockedEntriesForPlanet(homePlanetLevel, 0);
            var result = new List<ShipChassisDefinition>();
            foreach (var e in entries)
            {
                if (e?.chassis != null) result.Add(e.chassis);
            }
            return result;
        }
    }
}
