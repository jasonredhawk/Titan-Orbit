#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using TitanOrbit.Data;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>One name mapping that no longer fits the part prefabs, and what will happen to it.</summary>
    public sealed class ShipFamilyPartChange
    {
        public enum Kind
        {
            /// <summary>The part prefab has a new name.</summary>
            Renamed,
            /// <summary>Ships use a part that has no name mapping.</summary>
            Added,
            /// <summary>The part prefab was deleted.</summary>
            Removed,
        }

        public Kind kind;
        public ShipFamilyDefinition family;
        /// <summary>Mapping name today. Null when <see cref="kind"/> is Added.</summary>
        public string oldName;
        /// <summary>Part prefab name. Null when <see cref="kind"/> is Removed.</summary>
        public string newName;
        public string oldType;
        public string newType;
        /// <summary>True when the new name says it is another kind of part, so the old stats are wrong.</summary>
        public bool changesKind;
        /// <summary>Mapping to change, or for a new part the mapping to copy (null for none).</summary>
        internal ShipFamilyPartNameMapping row;
        /// <summary>Same as <see cref="row"/>, for a Titan part.</summary>
        internal MegaShipComponentEntry titanRow;

        /// <summary>One plain sentence for the screen and the confirm dialog.</summary>
        public string Describe()
        {
            switch (kind)
            {
                case Kind.Renamed:
                    return $"{oldName} is now {newName}. "
                        + (changesKind
                            ? $"It changes from {oldType} to {newType} and gets {newType} stats."
                            : "It keeps its type and stats.");
                case Kind.Added:
                    return $"{newName} is a new part. It becomes: {newType}.";
                default:
                    return $"{oldName} no longer exists. Its row will be removed.";
            }
        }
    }

    /// <summary>Everything that is out of step right now. Made by <see cref="ShipFamilyPartUpdater.Check"/>.</summary>
    public sealed class ShipFamilyUpdateReport
    {
        /// <summary>Ships of one family that hold parts with another part's name.</summary>
        public sealed class MisnamedShips
        {
            public ShipFamilyDefinition family;
            public int parts;
            public readonly List<string> prefabPaths = new List<string>();
        }

        /// <summary>Ships that have to enter or leave one family's upgrade tree.</summary>
        public sealed class TreeChange
        {
            public ShipFamilyDefinition family;
            /// <summary>Excluded ships that are still in the tree.</summary>
            public int leaving;
            /// <summary>Usable ships that can have a slot that is free, or becomes free.</summary>
            public int joining;

            public string Describe()
            {
                string text = leaving > 0
                    ? $"{leaving} excluded {(leaving == 1 ? "ship leaves" : "ships leave")} the upgrade tree"
                    : string.Empty;
                if (joining > 0)
                {
                    text += (leaving > 0 ? ", and " : string.Empty)
                        + $"{joining} {(joining == 1 ? "ship takes" : "ships take")} a free slot";
                }

                return $"{family.familyId}: {text}.";
            }
        }

        public readonly List<ShipFamilyPartChange> parts = new List<ShipFamilyPartChange>();
        public readonly List<TreeChange> trees = new List<TreeChange>();
        public readonly List<MisnamedShips> misnamed = new List<MisnamedShips>();
        /// <summary>Parts whose family still has older stats, a missing row, or a row for a deleted part.</summary>
        public readonly List<string> outdatedComponents = new List<string>();
        /// <summary>Things only the designer can fix.</summary>
        public readonly List<string> problems = new List<string>();
        /// <summary>What each part name is and how often ships use it, for the Parts tab.</summary>
        public readonly Dictionary<string, ShipFamilyPartInfo> partInfo =
            new Dictionary<string, ShipFamilyPartInfo>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The same check for Titans. Null when only one family was checked.</summary>
        public TitanUpdateReport titans;

        internal readonly List<ShipFamilyPartUpdater.Inventory> inventories =
            new List<ShipFamilyPartUpdater.Inventory>();

        public int WorkCount => parts.Count + outdatedComponents.Count + misnamed.Count + trees.Count
            + (titans != null ? titans.WorkCount : 0);

        /// <summary>One line per change, ready to show.</summary>
        public List<string> DescribeLines()
        {
            var lines = new List<string>();
            for (int i = 0; i < parts.Count; i++)
                lines.Add(parts[i].Describe());
            for (int i = 0; i < trees.Count; i++)
                lines.Add(trees[i].Describe());
            for (int i = 0; i < misnamed.Count; i++)
            {
                lines.Add($"{misnamed[i].family.familyId}: {misnamed[i].parts} parts in "
                    + $"{misnamed[i].prefabPaths.Count} ships have another part's name inside the ship.");
            }

            if (outdatedComponents.Count > 0)
            {
                const int shown = 6;
                lines.Add($"{outdatedComponents.Count} part(s) have changes their family does not use yet: "
                    + string.Join(", ", outdatedComponents.GetRange(0, Mathf.Min(shown, outdatedComponents.Count)))
                    + (outdatedComponents.Count > shown ? ", and more." : "."));
            }

            titans?.DescribeLines(lines);
            return lines;
        }
    }

    /// <summary>One part name in one family: its prefabs, and how many are placed in ships.</summary>
    public sealed class ShipFamilyPartInfo
    {
        public string name;
        public readonly List<string> prefabGuids = new List<string>();
        public int placed;
        public int ships;
    }

    /// <summary>
    /// [EDITOR] Keeps name mappings, family Components, ships, and upgrade trees in step with the
    /// part prefabs. This is the Update Everything button.
    /// <para>
    /// The chain it follows: part prefab → name mapping on <see cref="ShipFamilyPartCalcProfileSet"/>
    /// → Components list on <see cref="ShipFamilyDefinition"/> → ship stats and prices → upgrade
    /// tree order. Changing the start of the chain used to need a button on three different assets.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] A part's name decides what it is. Rename a part prefab to
    /// <c>HyperFalcon_Weapon</c> and it becomes a weapon with weapon stats, whatever it was before.
    /// Renaming within a kind (<c>Wing_1</c> to <c>Wing_Big</c>) keeps its stats.
    /// </para>
    /// Titans keep their parts in another asset, so <see cref="TitanPartUpdater"/> does the same for them.
    /// Paired with <see cref="ShipFamilyShipListUtility"/> and <see cref="ShipFamilyBalanceRankCatalogEditor"/>.
    /// </summary>
    public static class ShipFamilyPartUpdater
    {
        const string DialogTitle = "Update Everything";

        /// <summary>
        /// Words that really mean "hull". Hull is also the guess for any unknown word, and an
        /// unknown word should not turn a wing into a hull piece.
        /// </summary>
        static readonly string[] HullWords =
        {
            "hull", "body", "core", "armor", "support", "shell", "frame",
        };

        static readonly FieldInfo[] StatFields =
            typeof(ShipComponentAbilityStats).GetFields(BindingFlags.Public | BindingFlags.Instance);

        /// <summary>Part prefabs of one family, and its ships with wrong names inside.</summary>
        internal sealed class Inventory
        {
            public ShipFamilyDefinition family;
            /// <summary>"HyperFalcon_"</summary>
            public string prefix;
            public readonly Dictionary<string, ShipFamilyPartInfo> parts =
                new Dictionary<string, ShipFamilyPartInfo>(StringComparer.OrdinalIgnoreCase);
            /// <summary>Prefab GUID → has the parts it needs. Filled in when a tree has room.</summary>
            public readonly Dictionary<string, bool> usable = new Dictionary<string, bool>(StringComparer.Ordinal);
        }

        // --- Check ----------------------------------------------------------------------------

        /// <summary>
        /// Compares the part prefabs and ships with the mappings and Components. Changes nothing,
        /// except that a mapping which matches its part remembers that part's GUID.
        /// </summary>
        /// <param name="set">Shared mappings.</param>
        /// <param name="families">Families to look at.</param>
        /// <param name="sameShips">
        /// Last report, when only stats or checkboxes changed since. Skips walking every ship again.
        /// </param>
        /// <param name="titans">Titan catalog to check as well, or null for families only.</param>
        public static ShipFamilyUpdateReport Check(
            ShipFamilyPartCalcProfileSet set,
            IReadOnlyList<ShipFamilyDefinition> families,
            ShipFamilyUpdateReport sameShips = null,
            MegaShipCatalog titans = null)
        {
            var report = new ShipFamilyUpdateReport();
            if (titans != null)
            {
                report.titans = TitanPartUpdater.Check(titans, sameShips?.titans);
                report.problems.AddRange(report.titans.problems);
            }

            if (set == null || families == null)
                return report;

            for (int i = 0; i < families.Count; i++)
            {
                if (families[i] == null || string.IsNullOrWhiteSpace(families[i].familyId))
                    continue;
                Inventory inventory = sameShips?.inventories.Find(known => known.family == families[i])
                    ?? TakeInventory(families[i], report);
                report.inventories.Add(inventory);
                foreach (ShipFamilyPartInfo part in inventory.parts.Values)
                    report.partInfo[part.name] = part;

                PlanMappings(set, inventory, report);
                FindOutdatedComponents(set, inventory, report);
                FindTreeChange(set, inventory, report);
            }

            if (sameShips != null)
                report.misnamed.AddRange(sameShips.misnamed);
            RememberPrefabs(set, report, onlyAdd: true);
            return report;
        }

        /// <summary>Lists a family's part prefabs: those placed in its ships, plus their folder neighbours.</summary>
        static Inventory TakeInventory(ShipFamilyDefinition family, ShipFamilyUpdateReport report)
        {
            var inventory = new Inventory { family = family, prefix = family.familyId.Trim() + "_" };
            var misnamed = new ShipFamilyUpdateReport.MisnamedShips { family = family };
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var inThisShip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string shipGuid in ShipFamilyShipListUtility.FindFolderPrefabGuids(family))
            {
                string shipPath = AssetDatabase.GUIDToAssetPath(shipGuid);
                var ship = AssetDatabase.LoadAssetAtPath<GameObject>(shipPath);
                if (ship == null)
                    continue;

                inThisShip.Clear();
                int wrongNames = 0;
                foreach (Transform t in ship.GetComponentsInChildren<Transform>(true))
                {
                    if (t == ship.transform || ShipFamilyShipAuditor.IsUnderOriginalPartsStash(t))
                        continue;
                    string path = ShipFamilyPrefabComponentNameUtility.FindPartPrefabPath(t);
                    ShipFamilyPartInfo part = path != null ? AddPart(inventory, path) : null;
                    if (part == null)
                        continue;

                    part.placed++;
                    if (inThisShip.Add(part.name))
                        part.ships++;
                    folders.Add(Path.GetDirectoryName(path).Replace('\\', '/'));
                    if (!string.Equals(
                            part.name, ShipFamilyDefinition.NormalizeComponentId(t.name),
                            StringComparison.OrdinalIgnoreCase))
                        wrongNames++;
                }

                if (wrongNames == 0)
                    continue;
                misnamed.parts += wrongNames;
                misnamed.prefabPaths.Add(shipPath);
            }

            if (misnamed.parts > 0)
                report.misnamed.Add(misnamed);

            // Parts nobody uses at the moment still exist, so their rows must not look deleted.
            folders.Remove(ShipFamilyShipListUtility.GetFolder(family) ?? string.Empty);
            if (folders.Count > 0)
            {
                foreach (string guid in AssetDatabase.FindAssets("t:Prefab", new List<string>(folders).ToArray()))
                    AddPart(inventory, AssetDatabase.GUIDToAssetPath(guid));
            }

            return inventory;
        }

        /// <summary>Files a prefab under its part name. Null when the name does not belong to the family.</summary>
        static ShipFamilyPartInfo AddPart(Inventory inventory, string path)
        {
            string name = ShipFamilyDefinition.NormalizeComponentId(Path.GetFileNameWithoutExtension(path));
            if (!name.StartsWith(inventory.prefix, StringComparison.OrdinalIgnoreCase)
                || name.Length == inventory.prefix.Length)
                return null;

            if (!inventory.parts.TryGetValue(name, out ShipFamilyPartInfo part))
            {
                part = new ShipFamilyPartInfo { name = name };
                inventory.parts[name] = part;
            }

            string guid = AssetDatabase.AssetPathToGUID(path);
            if (!part.prefabGuids.Contains(guid))
                part.prefabGuids.Add(guid);
            return part;
        }

        /// <summary>
        /// Decides what happens to each of the family's mappings. A mapping follows its prefab's
        /// GUID first and its name second, so a rename is never mistaken for a deleted part.
        /// </summary>
        static void PlanMappings(
            ShipFamilyPartCalcProfileSet set, Inventory inventory, ShipFamilyUpdateReport report)
        {
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var moved = new List<(ShipFamilyPartNameMapping row, List<string> names)>();
            var familyRows = new List<ShipFamilyPartNameMapping>();

            // --- Rows that still fit their part ---
            for (int i = 0; set.nameMappings != null && i < set.nameMappings.Count; i++)
            {
                ShipFamilyPartNameMapping row = set.nameMappings[i];
                if (row?.discoveredName == null
                    || !row.discoveredName.StartsWith(inventory.prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                familyRows.Add(row);
                List<string> names = CurrentPrefabNames(row);
                bool fits = names.Count > 0
                    ? ContainsName(names, row.discoveredName)
                    : inventory.parts.ContainsKey(row.discoveredName);
                if (fits)
                    taken.Add(row.discoveredName);
                else
                    moved.Add((row, names));
            }

            // --- Rows whose part was renamed or deleted ---
            for (int i = 0; i < moved.Count; i++)
            {
                (ShipFamilyPartNameMapping row, List<string> names) = moved[i];
                string newName = names.Find(name =>
                    name.StartsWith(inventory.prefix, StringComparison.OrdinalIgnoreCase) && !taken.Contains(name));
                if (newName != null)
                {
                    taken.Add(newName);
                    report.parts.Add(PlanRename(ShipFamilyPartChange.Kind.Renamed, inventory, row, newName));
                    continue;
                }

                string outsider = names.Find(name =>
                    !name.StartsWith(inventory.prefix, StringComparison.OrdinalIgnoreCase));
                if (outsider != null)
                {
                    report.problems.Add(
                        $"{row.discoveredName} was renamed to {outsider}. The game only finds parts whose "
                        + $"name starts with {inventory.prefix}, so rename the prefab again.");
                }
                else if (inventory.parts.Count > 0)
                {
                    // With no parts at all, something bigger is wrong. Keep the rows.
                    report.parts.Add(new ShipFamilyPartChange
                    {
                        kind = ShipFamilyPartChange.Kind.Removed,
                        family = inventory.family,
                        oldName = row.discoveredName,
                        oldType = row.partType,
                        row = row,
                    });
                }
            }

            // --- Parts in ships that have no row ---
            foreach (ShipFamilyPartInfo part in inventory.parts.Values)
            {
                if (part.placed == 0 || taken.Contains(part.name))
                    continue;

                // One of two mirrored copies got its own name: start from the row they shared.
                ShipFamilyPartNameMapping shared = familyRows.Find(row =>
                    row.prefabGuids != null && row.prefabGuids.Exists(part.prefabGuids.Contains));
                if (shared != null)
                {
                    report.parts.Add(PlanRename(ShipFamilyPartChange.Kind.Added, inventory, shared, part.name));
                    continue;
                }

                report.parts.Add(new ShipFamilyPartChange
                {
                    kind = ShipFamilyPartChange.Kind.Added,
                    family = inventory.family,
                    newName = part.name,
                    newType = GuessFromName(part.name, inventory.family.familyId).partType,
                });
            }
        }

        /// <summary>Works out if the new name makes it another kind of part.</summary>
        static ShipFamilyPartChange PlanRename(
            ShipFamilyPartChange.Kind kind, Inventory inventory, ShipFamilyPartNameMapping row, string newName)
        {
            string familyId = inventory.family.familyId;
            ShipFamilyPartNameMapping guess = GuessFromName(newName, familyId);
            bool changesKind = NameSaysKind(guess, familyId)
                && !SameKind(guess, row)
                // Wing_1 to Wing_Big says nothing new, so a type picked by hand stays.
                && !SameKind(guess, GuessFromName(row.discoveredName, familyId));
            return new ShipFamilyPartChange
            {
                kind = kind,
                family = inventory.family,
                oldName = row.discoveredName,
                newName = newName,
                oldType = row.partType,
                newType = changesKind ? guess.partType : row.partType,
                changesKind = changesKind,
                row = row,
            };
        }

        /// <summary>A blank mapping filled in from the words in the name ("Weapon", "Wing", "Cover").</summary>
        static ShipFamilyPartNameMapping GuessFromName(string name, string familyId)
        {
            var guess = new ShipFamilyPartNameMapping { discoveredName = name };
            ShipFamilyPartCalcProfileSet.ApplySeedDefaultsForKnownName(guess, familyId);
            return guess;
        }

        static bool NameSaysKind(ShipFamilyPartNameMapping guess, string familyId) =>
            NameSaysKind(
                ShipFamilyDefinition.GetComponentIdSuffix(familyId, guess.discoveredName), guess.partType);

        /// <summary>False when <paramref name="guessedType"/> is only Hull because no word was known.</summary>
        internal static bool NameSaysKind(string name, string guessedType) =>
            !string.Equals(guessedType, ShipFamilyPartTypes.Hull, StringComparison.OrdinalIgnoreCase)
            || Array.Exists(HullWords, word => name.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary>A cover or plate is not the same kind as the working part it is named after.</summary>
        static bool SameKind(ShipFamilyPartNameMapping a, ShipFamilyPartNameMapping b) =>
            string.Equals(a.partType, b.partType, StringComparison.OrdinalIgnoreCase)
            && a.contributesAbilityStats == b.contributesAbilityStats;

        /// <summary>What the prefabs linked to this row are called today. Deleted ones are skipped.</summary>
        static List<string> CurrentPrefabNames(ShipFamilyPartNameMapping row)
        {
            var names = new List<string>();
            for (int i = 0; row.prefabGuids != null && i < row.prefabGuids.Count; i++)
            {
                string path = FindPrefabPath(row.prefabGuids[i]);
                if (path == null)
                    continue;
                string name = ShipFamilyDefinition.NormalizeComponentId(Path.GetFileNameWithoutExtension(path));
                if (!ContainsName(names, name))
                    names.Add(name);
            }

            return names;
        }

        /// <summary>Where a part prefab is now, or null when it was deleted.</summary>
        internal static string FindPrefabPath(string guid)
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            // [UNITY] A deleted asset can keep its path until the Editor restarts, but not its type.
            return string.IsNullOrEmpty(path) || AssetDatabase.GetMainAssetTypeAtPath(path) == null
                ? null
                : path;
        }

        internal static bool ContainsName(List<string> names, string name) =>
            names.Exists(other => string.Equals(other, name, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Finds Components rows that are missing, left over, or have other stats than their mapping.
        /// Parts already listed as renamed, new, or deleted are skipped, so nothing is listed twice.
        /// </summary>
        static void FindOutdatedComponents(
            ShipFamilyPartCalcProfileSet set, Inventory inventory, ShipFamilyUpdateReport report)
        {
            var explained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < report.parts.Count; i++)
            {
                explained.Add(report.parts[i].oldName ?? string.Empty);
                explained.Add(report.parts[i].newName ?? string.Empty);
            }

            List<ShipFamilyComponentEntry> components = inventory.family.components;
            for (int i = 0; components != null && i < components.Count; i++)
            {
                ShipFamilyComponentEntry entry = components[i];
                if (entry == null || string.IsNullOrWhiteSpace(entry.componentId)
                    || explained.Contains(ShipFamilyDefinition.NormalizeComponentId(entry.componentId)))
                    continue;

                if (IsLeftOver(entry, inventory, set)
                    || !Matches(entry, ShipFamilyDefinitionEditor.BuildComponentEntry(entry, set, inventory.family.familyId)))
                    report.outdatedComponents.Add(entry.componentId);
            }

            foreach (ShipFamilyPartInfo part in inventory.parts.Values)
            {
                if (!explained.Contains(part.name) && NeedsComponent(part, inventory.family, set))
                    report.outdatedComponents.Add(part.name);
            }
        }

        /// <summary>
        /// Compares the family's checkboxes with its upgrade tree. A usable ship only counts when
        /// there is a slot for it, so a full tree with ships in reserve is not reported.
        /// </summary>
        static void FindTreeChange(
            ShipFamilyPartCalcProfileSet set, Inventory inventory, ShipFamilyUpdateReport report)
        {
            ShipFamilyDefinition family = inventory.family;
            var waiting = new List<ShipFamilyListedShip>();
            int slots = ShipFamilyShipListUtility.TreeSlotCount;
            int leaving = 0, staying = 0, pastLastSlot = 0;
            for (int i = 0; family.shipList != null && i < family.shipList.Count; i++)
            {
                ShipFamilyListedShip ship = family.shipList[i];
                GameObject prefab = ShipFamilyShipListUtility.LoadPrefab(ship);
                if (prefab == null)
                    continue;
                int treeIndex = ShipFamilyShipListUtility.FindTreeIndex(family, prefab);
                if (treeIndex >= 0 && ship.leaveOut)
                    leaving++;
                else if (treeIndex >= slots)
                    pastLastSlot++;
                else if (treeIndex >= 0)
                    staying++;
                else if (!ship.leaveOut)
                    waiting.Add(ship);
            }

            // Ships listed past the last slot are next in line when others leave.
            int room = slots - staying;
            int joining = leaving > 0 ? Mathf.Clamp(pastLastSlot, 0, room) : 0;
            room -= leaving > 0 ? 0 : pastLastSlot;
            for (int i = 0; i < waiting.Count && joining < room; i++)
            {
                if (!inventory.usable.TryGetValue(waiting[i].prefabGuid, out bool usable))
                {
                    usable = ShipFamilyShipAuditor.Audit(
                        ShipFamilyShipListUtility.LoadPrefab(waiting[i]), family, set).CanBeUsed;
                    inventory.usable[waiting[i].prefabGuid] = usable;
                }

                if (usable)
                    joining++;
            }

            if (leaving > 0 || joining > 0)
            {
                report.trees.Add(new ShipFamilyUpdateReport.TreeChange
                {
                    family = family, leaving = leaving, joining = joining,
                });
            }
        }

        /// <summary>
        /// True when neither a prefab nor a mapping has this name. A part renamed without its family
        /// prefix keeps its mapping, so its row and pictures wait here until the name is corrected.
        /// </summary>
        static bool IsLeftOver(
            ShipFamilyComponentEntry entry, Inventory inventory, ShipFamilyPartCalcProfileSet set)
        {
            string name = ShipFamilyDefinition.NormalizeComponentId(entry.componentId);
            return inventory.parts.Count > 0
                && !inventory.parts.ContainsKey(name)
                && !set.nameMappings.Exists(row => row != null
                    && string.Equals(row.discoveredName, name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>A part that ships use needs a Components row, unless its mapping says to skip it.</summary>
        static bool NeedsComponent(
            ShipFamilyPartInfo part, ShipFamilyDefinition family, ShipFamilyPartCalcProfileSet set)
        {
            if (part.placed == 0 || FindComponent(family, part.name) != null)
                return false;
            return !set.TryGetNameMapping(part.name, out ShipFamilyPartNameMapping row)
                || (row.includeInPopulate
                    && !string.Equals(row.partType, ShipFamilyPartTypes.Ignore, StringComparison.OrdinalIgnoreCase));
        }

        static ShipFamilyComponentEntry FindComponent(ShipFamilyDefinition family, string name) =>
            family.components?.Find(entry => entry != null && string.Equals(
                ShipFamilyDefinition.NormalizeComponentId(entry.componentId), name,
                StringComparison.OrdinalIgnoreCase));

        /// <param name="a">The family's row today.</param>
        /// <param name="b">The row it should have.</param>
        static bool Matches(ShipFamilyComponentEntry a, ShipFamilyComponentEntry b)
        {
            if (a.enablePropulsionVfx != b.enablePropulsionVfx
                || !Mathf.Approximately(a.propulsionVfxScale, b.propulsionVfxScale)
                || !SameCategories(a.statCategories, b.statCategories))
                return false;

            // Reflection covers every stat, including ones added later.
            object statsA = a.stats, statsB = b.stats;
            for (int i = 0; i < StatFields.Length; i++)
            {
                if (StatFields[i].FieldType == typeof(float)
                    && Mathf.Abs((float)StatFields[i].GetValue(statsA) - (float)StatFields[i].GetValue(statsB)) > 0.0005f)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// True when both lists hold the same categories, in any order. The store colors its cards by them.
        /// </summary>
        static bool SameCategories(List<ShipComponentStatCategory> today, List<ShipComponentStatCategory> wanted)
        {
            // Covers want none, but the family file fills an empty list with a guess from the name.
            if (wanted == null || wanted.Count == 0)
                return true;
            return today != null
                && wanted.TrueForAll(today.Contains)
                && today.TrueForAll(wanted.Contains);
        }

        // --- Apply ----------------------------------------------------------------------------

        /// <summary>
        /// Updates the mappings and each family's Components list from a fresh
        /// <see cref="Check"/>. Ships and upgrade trees are not touched.
        /// </summary>
        public static void ApplyParts(ShipFamilyPartCalcProfileSet set, ShipFamilyUpdateReport report)
        {
            Undo.RecordObject(set, DialogTitle);
            for (int i = 0; i < report.inventories.Count; i++)
                Undo.RecordObject(report.inventories[i].family, DialogTitle);

            // --- 1. Name mappings ---
            var needStats = new List<ShipFamilyPartNameMapping>();
            for (int i = 0; i < report.parts.Count; i++)
            {
                ShipFamilyPartChange change = report.parts[i];
                if (change.kind == ShipFamilyPartChange.Kind.Removed)
                    set.nameMappings.Remove(change.row);
                else
                    needStats.Add(ApplyMapping(set, change));
            }

            RememberPrefabs(set, report, onlyAdd: false);
            // Adds a Part Type that is missing, and sorts the rows A to Z.
            set.EnsureProfilesForMappedPartTypes();
            for (int i = 0; i < needStats.Count; i++)
                set.SeedNameMappingBaseStats(needStats[i].discoveredName, overwrite: false);
            set.InvalidateLookups();
            EditorUtility.SetDirty(set);

            // --- 2. Components on each family ---
            for (int i = 0; i < report.inventories.Count; i++)
                ApplyComponents(set, report.inventories[i], report);
        }

        /// <summary>Makes one mapping fit its part. Returns the row, which may still need stats.</summary>
        static ShipFamilyPartNameMapping ApplyMapping(ShipFamilyPartCalcProfileSet set, ShipFamilyPartChange change)
        {
            string familyId = change.family.familyId;
            ShipFamilyPartNameMapping row = change.row;
            if (row == null)
            {
                row = set.MergeDiscoveredName(change.newName, familyId);
                // The family may already have numbers for it. Those are the ones players know.
                ShipFamilyComponentEntry known = FindComponent(change.family, change.newName);
                if (known != null && !known.stats.Equals(default(ShipComponentAbilityStats)))
                    set.TryWriteAppliedBaseStats(change.newName, known.stats);
                return row;
            }

            if (change.kind == ShipFamilyPartChange.Kind.Added)
            {
                // [UNITY] JSON round trip = a separate copy, lists included.
                row = JsonUtility.FromJson<ShipFamilyPartNameMapping>(JsonUtility.ToJson(row));
                set.nameMappings.Add(row);
            }

            row.discoveredName = change.newName;
            if (!change.changesKind)
                return row;

            ShipFamilyPartNameMapping guess = GuessFromName(change.newName, familyId);
            row.partType = guess.partType;
            row.contributesAbilityStats = guess.contributesAbilityStats;
            row.enablePropulsionVfx = guess.enablePropulsionVfx;
            row.propulsionVfxScale = guess.propulsionVfxScale;
            row.additionalPartTypes = new List<string>();
            row.baseStats = default;
            row.hasBaseStats = false;
            return row;
        }

        /// <summary>
        /// Links mappings to their prefabs. While checking, it may only add links to rows that fit:
        /// dropping one would lose track of a rename that has not been applied yet.
        /// </summary>
        static void RememberPrefabs(ShipFamilyPartCalcProfileSet set, ShipFamilyUpdateReport report, bool onlyAdd)
        {
            bool changed = false;
            for (int i = 0; set.nameMappings != null && i < set.nameMappings.Count; i++)
            {
                ShipFamilyPartNameMapping row = set.nameMappings[i];
                if (row?.discoveredName == null
                    || !report.partInfo.TryGetValue(row.discoveredName, out ShipFamilyPartInfo part)
                    || (onlyAdd && report.parts.Exists(change => change.row == row)))
                    continue;

                row.prefabGuids = row.prefabGuids ?? new List<string>();
                if (!onlyAdd && row.prefabGuids.RemoveAll(guid => !part.prefabGuids.Contains(guid)) > 0)
                    changed = true;
                for (int g = 0; g < part.prefabGuids.Count; g++)
                {
                    if (row.prefabGuids.Contains(part.prefabGuids[g]))
                        continue;
                    row.prefabGuids.Add(part.prefabGuids[g]);
                    changed = true;
                }
            }

            if (changed)
                MarkLinksChanged(set, saveSoon: onlyAdd);
        }

        /// <summary>
        /// Marks an asset changed because its rows got new prefab links.
        /// <para>
        /// [EDITOR] A link has to be on disk before the prefab is renamed, or the rename looks like a
        /// deleted part plus a new one. A plain check therefore saves it a moment later, unless the
        /// asset holds other unsaved edits: those wait for you to save them.
        /// </para>
        /// </summary>
        internal static void MarkLinksChanged(UnityEngine.Object asset, bool saveSoon)
        {
            bool hadOtherEdits = EditorUtility.IsDirty(asset);
            EditorUtility.SetDirty(asset);
            if (!saveSoon || hadOtherEdits || !EditorUtility.IsPersistent(asset))
                return;

            // Later, because a check can run while Unity is still drawing or loading.
            EditorApplication.delayCall += () =>
            {
                if (asset != null)
                    AssetDatabase.SaveAssetIfDirty(asset);
            };
        }

        /// <summary>
        /// Renames, adds, and removes Components rows, then copies every mapping's stats onto them.
        /// A renamed row keeps its menu pictures and bullet choice.
        /// </summary>
        static void ApplyComponents(
            ShipFamilyPartCalcProfileSet set, Inventory inventory, ShipFamilyUpdateReport report)
        {
            ShipFamilyDefinition family = inventory.family;
            family.components = family.components ?? new List<ShipFamilyComponentEntry>();

            // Look all rows up first, so two parts that swapped names do not end up on one row.
            var renames = new List<(ShipFamilyComponentEntry entry, string name)>();
            for (int i = 0; i < report.parts.Count; i++)
            {
                ShipFamilyPartChange change = report.parts[i];
                if (change.family != family || change.kind != ShipFamilyPartChange.Kind.Renamed)
                    continue;
                ShipFamilyComponentEntry entry = FindComponent(family, change.oldName);
                if (entry != null)
                    renames.Add((entry, change.newName));
            }

            for (int i = 0; i < renames.Count; i++)
            {
                // A row that already has the new name is a duplicate, unless it is moving on too.
                ShipFamilyComponentEntry other = FindComponent(family, renames[i].name);
                if (other != null && !renames.Exists(rename => rename.entry == other))
                    family.components.Remove(other);
            }

            for (int i = 0; i < renames.Count; i++)
                renames[i].entry.componentId = renames[i].name;

            family.components.RemoveAll(entry => entry != null && IsLeftOver(entry, inventory, set));
            foreach (ShipFamilyPartInfo part in inventory.parts.Values)
            {
                if (NeedsComponent(part, family, set))
                    family.components.Add(new ShipFamilyComponentEntry { componentId = part.name });
            }

            if (family.components.Count > 0)
            {
                ShipFamilyDefinitionEditor.RecalculateComponentsFromProfiles(
                    family, set, refreshProfiles: false, showDialog: false, saveAssets: false);
            }

            family.InvalidateComponentStatsLookup();
            EditorUtility.SetDirty(family);
        }

        /// <summary>What <see cref="ApplyAll"/> did, for the summary dialog.</summary>
        public sealed class Result
        {
            public int renamedInShips;
            public readonly List<string> cutShips = new List<string>();
            /// <summary>One line per tree that was rebuilt because of the checkboxes.</summary>
            public readonly List<string> rebuiltTrees = new List<string>();
            public readonly List<string> failures = new List<string>();
            /// <summary>What changed on the Titans. Null when nothing did.</summary>
            public string titans;
        }

        /// <summary>
        /// The whole chain: mappings and Components, part names inside ships, then upgrade trees.
        /// </summary>
        public static Result ApplyAll(ShipFamilyPartCalcProfileSet set, ShipFamilyUpdateReport report)
        {
            var result = new Result();
            try
            {
                EditorUtility.DisplayProgressBar(DialogTitle, "Parts", 0.05f);
                ApplyParts(set, report);

                for (int i = 0; i < report.inventories.Count; i++)
                {
                    ShipFamilyDefinition family = report.inventories[i].family;
                    EditorUtility.DisplayProgressBar(
                        DialogTitle, family.familyId, 0.1f + 0.8f * i / report.inventories.Count);

                    // Before pricing: the game's stat code reads the names inside the ship.
                    ShipFamilyUpdateReport.MisnamedShips misnamed = report.misnamed.Find(m => m.family == family);
                    for (int s = 0; misnamed != null && s < misnamed.prefabPaths.Count; s++)
                    {
                        result.renamedInShips +=
                            ShipFamilyShipListUtility.FixPartNames(misnamed.prefabPaths[s], family.familyId);
                    }

                    if (report.trees.Exists(change => change.family == family))
                        RebuildTree(family, result);
                    else
                        UpdateTree(set, family, result);
                    if (misnamed != null)
                        ShipFamilyShipListUtility.BakeVisuals(family);
                }

                if (report.titans != null && report.titans.WorkCount > 0)
                {
                    EditorUtility.DisplayProgressBar(DialogTitle, "Titans", 0.92f);
                    result.titans = TitanPartUpdater.Apply(report.titans);
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            Save(set, report);
            return result;
        }

        /// <summary>Fills the tree again from the ticked ships, and notes who came and went.</summary>
        static void RebuildTree(ShipFamilyDefinition family, Result result)
        {
            Dictionary<GameObject, string> before = ShipsWithSlot(family);
            ShipFamilyShipListUtility.BuildTreeResult built =
                ShipFamilyShipListUtility.BuildUpgradeTree(family, saveAssets: false, keepCurrentShips: true);
            if (built.error != null)
            {
                result.failures.Add($"{family.familyId}: {built.error}");
                return;
            }

            Dictionary<GameObject, string> after = ShipsWithSlot(family);
            string gone = NamesMissingFrom(before, after), came = NamesMissingFrom(after, before);
            result.rebuiltTrees.Add($"{family.familyId}: "
                + (gone.Length > 0 ? $"out {gone}. " : string.Empty)
                + (came.Length > 0 ? $"in {came}. " : string.Empty)
                + $"{built.shipsInTree} of {ShipFamilyShipListUtility.TreeSlotCount} slots filled.");
        }

        /// <summary>Ships players can buy from this family right now, with their names.</summary>
        static Dictionary<GameObject, string> ShipsWithSlot(ShipFamilyDefinition family)
        {
            var ships = new Dictionary<GameObject, string>();
            int count = Mathf.Min(family.upgradeTree?.Count ?? 0, ShipFamilyShipListUtility.TreeSlotCount);
            for (int i = 0; i < count; i++)
            {
                if (family.upgradeTree[i]?.prefab != null)
                    ships[family.upgradeTree[i].prefab] = family.upgradeTree[i].ResolveUpgradeTreeShipName();
            }

            return ships;
        }

        static string NamesMissingFrom(Dictionary<GameObject, string> ships, Dictionary<GameObject, string> other)
        {
            var names = new List<string>();
            foreach (KeyValuePair<GameObject, string> ship in ships)
            {
                if (!other.ContainsKey(ship.Key))
                    names.Add(ship.Value);
            }

            return string.Join(", ", names);
        }

        /// <summary>Takes ships with missing parts out of the tree and sorts the rest by price.</summary>
        static void UpdateTree(ShipFamilyPartCalcProfileSet set, ShipFamilyDefinition family, Result result)
        {
            if (family.upgradeTree == null || family.upgradeTree.Count == 0)
                return;

            ShipFamilyDefinitionEditor.PruneUnplayableShipsResult prune =
                ShipFamilyDefinitionEditor.RemoveUpgradeTreeShipsMissingKeyComponents(family, set);
            for (int i = 0; prune.removedLabels != null && i < prune.removedLabels.Count; i++)
                result.cutShips.Add(prune.removedLabels[i]);

            if (!prune.success || prune.keptWithPrefab == 0)
            {
                result.failures.Add($"{family.familyId}: " + (prune.error ?? "no usable ship in its upgrade tree"));
                return;
            }

            ShipFamilyDefinitionEditor.ResortUpgradeTreeResult resort =
                ShipFamilyDefinitionEditor.ResortUpgradeTreeAndRecalculateStats(
                    family, showDialog: false, saveAssets: false);
            if (!resort.success)
                result.failures.Add($"{family.familyId}: {resort.error}");
        }

        /// <summary>Writes only the assets this touched, not every unsaved asset in the project.</summary>
        public static void Save(ShipFamilyPartCalcProfileSet set, ShipFamilyUpdateReport report)
        {
            AssetDatabase.SaveAssetIfDirty(set);
            for (int i = 0; i < report.inventories.Count; i++)
                AssetDatabase.SaveAssetIfDirty(report.inventories[i].family);
            if (report.titans != null)
                AssetDatabase.SaveAssetIfDirty(report.titans.catalog);
        }

        /// <summary>
        /// Button handler: says what will change, does it, checks the ships again, and sums up.
        /// </summary>
        /// <param name="families">All families, or just one from its own inspector.</param>
        /// <param name="titans">Titan catalog to update as well, or null for families only.</param>
        /// <returns>True when something was updated.</returns>
        public static bool UpdateWithDialogs(List<ShipFamilyDefinition> families, MegaShipCatalog titans = null)
        {
            ShipFamilyPartCalcProfileSet set = ShipFamilyPartCalcProfileSetEditorUtility.FindOrLoadShared();
            if (set == null)
            {
                EditorUtility.DisplayDialog(
                    DialogTitle, "Resources/ShipFamilyPartCalcProfileSet is missing, so there are no part stats.", "OK");
                return false;
            }

            ShipFamilyUpdateReport report = Check(set, families, null, titans);
            var text = new StringBuilder();
            AppendLines(text, report.problems);
            AppendLines(text, report.DescribeLines());
            if (text.Length == 0)
                text.Append("All parts are up to date.\n");
            text.Append("\nUpgrade trees are then sorted by price again, and ships with missing parts are taken out.");
            if (report.misnamed.Count > 0 || (report.titans != null && report.titans.misnamedParts > 0))
                text.Append(" Names inside ships are fixed too, which Ctrl+Z cannot undo.");
            if (!EditorUtility.DisplayDialog(DialogTitle, text.ToString(), "Update", "Cancel"))
                return false;

            Result result = ApplyAll(set, report);
            RefreshWorksheet(families);

            text.Clear();
            text.Append(families.Count == 1 ? families[0].familyId : $"{families.Count} families")
                .Append($" updated: {report.parts.Count} part rows changed, ")
                .Append($"{result.renamedInShips} names fixed inside ships.");
            if (result.titans != null)
                text.Append("\n\n").Append(result.titans);
            if (result.rebuiltTrees.Count > 0)
            {
                text.Append("\n\nUpgrade trees rebuilt from your checkboxes:\n");
                AppendLines(text, result.rebuiltTrees);
            }

            if (result.cutShips.Count > 0)
            {
                text.Append($"\n\nTaken out of the upgrade trees ({result.cutShips.Count}):\n");
                AppendLines(text, result.cutShips);
                text.Append("Fix them, then build the tree again to put them back.");
            }

            if (result.failures.Count > 0)
            {
                text.Append("\n\nNot updated:\n");
                AppendLines(text, result.failures);
            }

            Debug.Log("[ShipFamilyPartUpdater] " + text);
            EditorUtility.DisplayDialog(DialogTitle, text.ToString(), "OK");
            return true;
        }

        static void RefreshWorksheet(List<ShipFamilyDefinition> families)
        {
            ShipFamilyBalanceRankCatalog catalog = ShipFamilyBalanceRankBuilder.FindOrCreateCatalog();
            if (families.Count == 1)
                ShipFamilyBalanceRankBuilder.RefreshFamily(catalog, families[0]);
            else
                ShipFamilyBalanceRankBuilder.RefreshSnapshot(catalog);
        }

        /// <summary>One line each, cut off before the dialog outgrows the screen.</summary>
        static void AppendLines(StringBuilder text, List<string> lines)
        {
            const int shown = 14;
            for (int i = 0; i < lines.Count && i < shown; i++)
                text.Append(lines[i]).Append('\n');
            if (lines.Count > shown)
                text.Append($"and {lines.Count - shown} more\n");
        }
    }
}
#endif
