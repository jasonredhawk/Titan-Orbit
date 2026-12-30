#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using TitanOrbit.Data;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// What one ship prefab is made of, and whether the upgrade tree will accept it.
    /// Made by <see cref="ShipFamilyShipAuditor.Audit"/>.
    /// </summary>
    public sealed class ShipFamilyShipAudit
    {
        /// <summary>Placed part prefabs named <c>FamilyId_Something</c>, cosmetic ones included.</summary>
        public int partCount;

        public int weaponCount;
        public int engineCount;
        public int thrusterCount;
        public int cockpitCount;
        public int wingCount;
        public int tailCount;

        /// <summary>
        /// Part names the family has no Components row for. They look fine on the model but
        /// add no stats.
        /// </summary>
        public readonly List<string> unlistedParts = new List<string>();

        /// <summary>
        /// Parts whose name inside the ship belongs to a different part, once per pair ("X is
        /// really Y"). [TITAN-ORBIT] The game can only see the name inside the ship, because
        /// prefab links do not exist in a build. So it gives these the wrong stats, or none.
        /// </summary>
        public readonly List<string> misnamedParts = new List<string>();

        /// <summary>How many placed parts have that problem.</summary>
        public int misnamedPartCount;

        /// <summary>
        /// True when the prefab has no family parts at all. These are single merged meshes, so
        /// there is nothing to bolt a gun or an engine stat to.
        /// </summary>
        public bool IsOnePieceModel => partCount == 0;

        /// <summary>An engine or a thruster is enough to fly. Thruster-only ships are allowed.</summary>
        public bool HasPropulsion => engineCount > 0 || thrusterCount > 0;

        /// <summary>
        /// [TITAN-ORBIT] The one rule that decides if a ship may be in the upgrade tree:
        /// a weapon, plus an engine or a thruster.
        /// </summary>
        public bool CanBeUsed => weaponCount > 0 && HasPropulsion;

        /// <summary>Why the ship is cut ("no weapon"), or null when it can be used.</summary>
        public string CutReason
        {
            get
            {
                if (CanBeUsed)
                    return null;
                if (IsOnePieceModel)
                    return "one solid model, no parts";
                if (weaponCount == 0 && !HasPropulsion)
                    return "no weapon, no engine or thruster";
                return weaponCount == 0 ? "no weapon" : "no engine or thruster";
            }
        }
    }

    /// <summary>
    /// [EDITOR] Counts the parts on a ship prefab. The prune step, the family inspector, the
    /// tree builder, and the balance catalog all call this, so what a designer sees is always
    /// what the tree will do. Paired with <see cref="ShipFamilyShipListUtility"/>.
    /// </summary>
    public static class ShipFamilyShipAuditor
    {
        /// <summary>
        /// Walks the prefab's children and counts each kind of part. A part is identified by the
        /// prefab it was placed from, so copies named "(1)" and renamed parts count correctly.
        /// </summary>
        /// <param name="prefab">Ship prefab asset. Null counts as a ship with no parts.</param>
        /// <param name="def">Family that owns the part names and the Components list.</param>
        /// <param name="profileSet">
        /// Name mappings (NightAye_Spike is a thruster). Null falls back to the part's name.
        /// </param>
        public static ShipFamilyShipAudit Audit(
            GameObject prefab,
            ShipFamilyDefinition def,
            ShipFamilyPartCalcProfileSet profileSet)
        {
            var audit = new ShipFamilyShipAudit();
            string familyId = def != null && def.familyId != null ? def.familyId.Trim() : string.Empty;
            if (prefab == null || familyId.Length == 0)
                return audit;

            string prefix = familyId + "_";
            // [UNITY] Works on the prefab asset directly, so nothing is instantiated.
            Transform[] transforms = prefab.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < transforms.Length; i++)
            {
                Transform t = transforms[i];
                if (t == null || t == prefab.transform || IsUnderOriginalPartsStash(t))
                    continue;

                // A loose object has no part prefab, so its own name is all there is to go by.
                string partPrefab = ShipFamilyPrefabComponentNameUtility.FindPartPrefabName(t);
                string nameInShip = ShipFamilyDefinition.NormalizeComponentId(t.name);
                string componentId = partPrefab != null
                    ? ShipFamilyDefinition.NormalizeComponentId(partPrefab)
                    : nameInShip;
                if (string.IsNullOrWhiteSpace(componentId)
                    || !componentId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                audit.partCount++;
                if (!string.Equals(componentId, nameInShip, StringComparison.OrdinalIgnoreCase))
                {
                    audit.misnamedPartCount++;
                    string pair = nameInShip + " is really " + componentId;
                    if (!audit.misnamedParts.Contains(pair))
                        audit.misnamedParts.Add(pair);
                }

                // Covers, plates, and holders are not a gun or an engine.
                if (ShipFamilyPartCalcProfileSet.IsCosmeticPartName(componentId)
                    || IsIgnoredPart(profileSet, componentId))
                    continue;

                CountPart(audit, componentId, profileSet);

                if (!def.TryGetComponentEntry(componentId, out _)
                    && !audit.unlistedParts.Contains(componentId))
                    audit.unlistedParts.Add(componentId);
            }

            return audit;
        }

        /// <summary>
        /// Adds one part to its counters. The Profile Set mapping and the part name both count,
        /// because combat accepts either.
        /// </summary>
        static void CountPart(
            ShipFamilyShipAudit audit,
            string componentId,
            ShipFamilyPartCalcProfileSet profileSet)
        {
            string partType = ResolvePartType(componentId, profileSet);

            if (IsWeaponPart(componentId, partType))
                audit.weaponCount++;
            if (IsEnginePart(componentId, partType))
                audit.engineCount++;
            if (IsThrusterPart(componentId, partType))
                audit.thrusterCount++;
            if (string.Equals(partType, ShipFamilyPartTypes.Cockpit, StringComparison.OrdinalIgnoreCase))
                audit.cockpitCount++;
            if (string.Equals(partType, ShipFamilyPartTypes.Wing, StringComparison.OrdinalIgnoreCase))
                audit.wingCount++;
            if (ShipFamilyPartTypes.IsTurn(partType))
                audit.tailCount++;
        }

        /// <summary>Mapped part type, or a guess from the name when nothing is mapped.</summary>
        public static string ResolvePartType(string componentId, ShipFamilyPartCalcProfileSet profileSet)
        {
            string partType = profileSet != null
                ? profileSet.ResolvePartType(componentId)
                : ShipComponentAbilityStats.ResolvePartTypeForSuggestedStats(componentId);
            return ShipFamilyPartTypes.Normalize(partType, componentId);
        }

        /// <summary>True for any gun, by mapping or by name.</summary>
        public static bool IsWeaponPart(string componentId, string partType) =>
            ShipFamilyPartTypes.IsWeapon(partType)
            || ShipComponentAbilityStatsMath.IsWeaponComponent(componentId);

        /// <summary>True for an engine, by mapping or by name.</summary>
        public static bool IsEnginePart(string componentId, string partType) =>
            ShipFamilyPartTypes.IsEngineProfile(partType)
            || ShipFamilyPartTypes.IsEngineLikeName(componentId);

        /// <summary>True for a thruster or exhaust, by mapping or by name.</summary>
        public static bool IsThrusterPart(string componentId, string partType) =>
            ShipFamilyPartTypes.IsThrusterProfile(partType)
            || ShipFamilyPartTypes.IsThrusterLikeName(componentId);

        /// <summary>
        /// Part names from the family's Components list that pass <paramref name="isKind"/>.
        /// The catalog uses this to say which part a broken ship could be given.
        /// </summary>
        public static List<string> FindFamilyParts(
            ShipFamilyDefinition def,
            ShipFamilyPartCalcProfileSet profileSet,
            Func<string, string, bool> isKind)
        {
            var found = new List<string>();
            if (def?.components == null || isKind == null)
                return found;

            for (int i = 0; i < def.components.Count; i++)
            {
                string id = def.components[i]?.componentId;
                if (string.IsNullOrWhiteSpace(id)
                    || ShipFamilyPartCalcProfileSet.IsCosmeticPartName(id)
                    || IsIgnoredPart(profileSet, id))
                    continue;
                if (isKind(id, ResolvePartType(id, profileSet)))
                    found.Add(id);
            }

            return found;
        }

        /// <summary>True when the designer mapped this part to Ignore.</summary>
        static bool IsIgnoredPart(ShipFamilyPartCalcProfileSet profileSet, string componentId)
        {
            return profileSet != null
                && profileSet.TryGetNameMapping(componentId, out ShipFamilyPartNameMapping mapping)
                && mapping != null
                && !string.IsNullOrWhiteSpace(mapping.partType)
                && string.Equals(
                    mapping.partType.Trim(), ShipFamilyPartTypes.Ignore, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Hidden copies kept for the part-swap visuals live under a stash object. They are not
        /// real parts of the ship.
        /// </summary>
        internal static bool IsUnderOriginalPartsStash(Transform t)
        {
            for (Transform walk = t; walk != null; walk = walk.parent)
            {
                if (walk.name.StartsWith(ShipFamilyPartMatch.OriginalStashName, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }
}
#endif
