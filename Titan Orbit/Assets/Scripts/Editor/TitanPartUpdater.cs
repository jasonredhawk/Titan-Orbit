#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using TitanOrbit.Data;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>Everything about Titans that is out of step. Made by <see cref="TitanPartUpdater.Check"/>.</summary>
    public sealed class TitanUpdateReport
    {
        public MegaShipCatalog catalog;
        public readonly List<ShipFamilyPartChange> parts = new List<ShipFamilyPartChange>();
        /// <summary>Titans whose stored part counts or totals are old, by name.</summary>
        public readonly List<string> outdatedTitans = new List<string>();
        /// <summary>Things only the designer can fix.</summary>
        public readonly List<string> problems = new List<string>();

        // --- From walking the prefabs, so a stat edit can reuse these ---
        /// <summary>Prefabs in the Titan folders that the catalog does not have yet.</summary>
        public List<string> newTitanPaths = new List<string>();
        /// <summary>Titan prefabs with parts whose name inside the Titan misleads the game.</summary>
        public List<string> misnamedPaths = new List<string>();
        public int misnamedParts;
        /// <summary>What each part name is and how often Titans use it, for the Parts tab.</summary>
        public Dictionary<string, ShipFamilyPartInfo> partInfo =
            new Dictionary<string, ShipFamilyPartInfo>(StringComparer.OrdinalIgnoreCase);
        /// <summary>The parts of each Titan, in the order of <see cref="MegaShipCatalog.entries"/>.</summary>
        internal List<List<MegaShipComponentInventory.PlacedPart>> placed =
            new List<List<MegaShipComponentInventory.PlacedPart>>();

        public int WorkCount => parts.Count + newTitanPaths.Count
            + (misnamedParts > 0 ? 1 : 0) + (outdatedTitans.Count > 0 ? 1 : 0);

        /// <summary>Adds one line per change, ready to show.</summary>
        public void DescribeLines(List<string> lines)
        {
            for (int i = 0; i < parts.Count; i++)
                lines.Add("Titans: " + parts[i].Describe());
            if (newTitanPaths.Count > 0)
            {
                lines.Add($"Titans: {newTitanPaths.Count} new prefab(s) join the list: "
                    + Shorten(newTitanPaths.ConvertAll(Path.GetFileNameWithoutExtension)));
            }

            if (misnamedParts > 0)
            {
                lines.Add($"Titans: {misnamedParts} parts in {misnamedPaths.Count} Titans have a name inside "
                    + "the Titan that hides what they are. They get their prefab's name.");
            }

            if (outdatedTitans.Count > 0)
                lines.Add($"Titans: {outdatedTitans.Count} do not use the latest part stats and sizes yet: " + Shorten(outdatedTitans));
        }

        static string Shorten(List<string> names)
        {
            const int shown = 6;
            return string.Join(", ", names.GetRange(0, Mathf.Min(shown, names.Count)))
                + (names.Count > shown ? ", and more." : ".");
        }
    }

    /// <summary>
    /// [EDITOR] Keeps the Titan part list and every Titan's totals in step with the part prefabs. It
    /// runs as part of Update Everything (<see cref="ShipFamilyPartUpdater"/>).
    /// <para>
    /// The chain it follows: part prefab → row in <see cref="MegaShipCatalog.uniqueComponents"/> →
    /// part counts and totals of each Titan. The game reads those stored totals, so before this a
    /// renamed part changed nothing until several buttons were pressed in the right order.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] The same rule as for family ships: the name of a part prefab decides what it is.
    /// Rename <c>CraizanStar_Thruster</c> to <c>CraizanStar_Engine</c> and it gets engine stats.
    /// Renaming within a kind keeps the stats you set by hand.
    /// </para>
    /// </summary>
    public static class TitanPartUpdater
    {
        const string UndoName = "Update Titans";

        static readonly FieldInfo[] StatFields =
            typeof(MegaShipPartStats).GetFields(BindingFlags.Public | BindingFlags.Instance);

        // --- Check ----------------------------------------------------------------------------

        /// <summary>
        /// Compares the Titan prefabs with the catalog. Changes nothing, except that a row which
        /// matches its part remembers that part's GUID.
        /// </summary>
        /// <param name="catalog">Titan catalog.</param>
        /// <param name="sameTitans">
        /// Last report, when only stats or checkboxes changed since. Skips walking every Titan again.
        /// </param>
        public static TitanUpdateReport Check(MegaShipCatalog catalog, TitanUpdateReport sameTitans = null)
        {
            var report = new TitanUpdateReport { catalog = catalog };
            if (sameTitans != null && sameTitans.catalog == catalog
                && sameTitans.placed.Count == catalog.entries.Count)
            {
                report.newTitanPaths = sameTitans.newTitanPaths;
                report.misnamedPaths = sameTitans.misnamedPaths;
                report.misnamedParts = sameTitans.misnamedParts;
                report.partInfo = sameTitans.partInfo;
                report.placed = sameTitans.placed;
            }
            else
            {
                report.newTitanPaths = MegaShipCatalogEditorMenu.FindNewTitanPaths(catalog);
                for (int i = 0; i < catalog.entries.Count; i++)
                    report.placed.Add(TakeInventory(catalog.entries[i]?.prefab, report));
            }

            PlanRows(catalog, report);
            FindOutdatedTitans(catalog, report);
            RememberPrefabs(catalog, report, onlyAdd: true);
            return report;
        }

        /// <summary>Lists one Titan's parts, notes their prefabs, and counts misleading names.</summary>
        static List<MegaShipComponentInventory.PlacedPart> TakeInventory(GameObject titan, TitanUpdateReport report)
        {
            var placed = new List<MegaShipComponentInventory.PlacedPart>();
            if (titan == null)
                return placed;

            MegaShipComponentInventory.CollectPlacedParts(titan, placed);
            var inThisTitan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < placed.Count; i++)
            {
                if (!report.partInfo.TryGetValue(placed[i].id, out ShipFamilyPartInfo part))
                {
                    part = new ShipFamilyPartInfo { name = placed[i].id };
                    report.partInfo[part.name] = part;
                }

                part.placed++;
                if (inThisTitan.Add(part.name))
                    part.ships++;
            }

            int misnamed = 0;
            foreach (Transform t in titan.GetComponentsInChildren<Transform>(true))
            {
                string path = t != titan.transform
                    ? ShipFamilyPrefabComponentNameUtility.FindPartPrefabPath(t)
                    : null;
                if (path == null)
                    continue;

                if (report.partInfo.TryGetValue(PartName(path), out ShipFamilyPartInfo part))
                {
                    string guid = AssetDatabase.AssetPathToGUID(path);
                    if (!part.prefabGuids.Contains(guid))
                        part.prefabGuids.Add(guid);
                }

                if (HasMisleadingName(t, titan.transform, PartName(path)))
                    misnamed++;
            }

            if (misnamed > 0)
            {
                report.misnamedParts += misnamed;
                report.misnamedPaths.Add(AssetDatabase.GetAssetPath(titan));
            }

            return placed;
        }

        /// <summary>
        /// True when the game would read this part wrongly from its name inside the Titan.
        /// <para>
        /// [UNITY] A built game cannot see which prefab a part came from, only its name inside the
        /// Titan. The game uses that name to find guns and their stats, and to place engine flames.
        /// Everything else comes from the stored totals, so other short names ("Armor2") are fine.
        /// </para>
        /// </summary>
        static bool HasMisleadingName(Transform t, Transform titan, string partName)
        {
            string inside = MegaShipPartClassifier.StripUnityDuplicateSuffix(t.name);
            if (string.Equals(inside, partName, StringComparison.OrdinalIgnoreCase))
                return false;

            string type = MegaShipPartClassifier.ResolvePartType(partName);
            bool gun = ShipFamilyPartTypes.IsWeapon(type);
            // The new name would hide the part instead, so leave it. PlanRows reports such guns.
            if (IsIgnored(type) || (gun && !MegaShipPartClassifier.IsNamedWeapon(partName)))
                return false;

            // A barrel inside a turret is part of that turret.
            for (Transform above = t.parent; above != null && above != titan; above = above.parent)
            {
                if (MegaShipPartClassifier.IsWeaponMountTransform(above))
                    return false;
            }

            if (gun)
                return true;
            return ShipFamilyPartUpdater.NameSaysKind(partName, type)
                && !string.Equals(type, MegaShipPartClassifier.ResolvePartType(inside), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Decides what happens to each part row. A row follows its prefab's GUID first and its name
        /// second, so a rename is never mistaken for a deleted part.
        /// </summary>
        static void PlanRows(MegaShipCatalog catalog, TitanUpdateReport report)
        {
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var moved = new List<(MegaShipComponentEntry row, List<string> names)>();

            // --- Rows that still fit their part ---
            for (int i = 0; i < catalog.uniqueComponents.Count; i++)
            {
                MegaShipComponentEntry row = catalog.uniqueComponents[i];
                if (string.IsNullOrEmpty(row?.displayName))
                    continue;

                List<string> names = CurrentPrefabNames(row);
                bool fits = names.Count > 0
                    ? ShipFamilyPartUpdater.ContainsName(names, row.displayName)
                    : report.partInfo.ContainsKey(row.displayName);
                if (fits)
                    taken.Add(row.displayName);
                else
                    moved.Add((row, names));
            }

            // --- Rows whose part was renamed or deleted ---
            for (int i = 0; i < moved.Count; i++)
            {
                (MegaShipComponentEntry row, List<string> names) = moved[i];
                string newName = names.Find(name => !taken.Contains(name));
                if (newName == null)
                {
                    report.parts.Add(new ShipFamilyPartChange
                    {
                        kind = ShipFamilyPartChange.Kind.Removed,
                        oldName = row.displayName,
                        oldType = row.partType,
                        titanRow = row,
                    });
                    continue;
                }

                taken.Add(newName);
                string type = MegaShipPartClassifier.ResolvePartType(newName);
                if (IsIgnored(type))
                {
                    report.problems.Add(
                        $"Titans: {row.displayName} was renamed to {newName}. The game skips parts with that "
                        + "kind of name, so rename the prefab again.");
                    continue;
                }

                bool changesKind = ShipFamilyPartUpdater.NameSaysKind(newName, type)
                    && !string.Equals(type, row.partType, StringComparison.OrdinalIgnoreCase)
                    // Turret_1 to Turret_Big says nothing new, so a type set by a tag stays.
                    && !string.Equals(
                        type, MegaShipPartClassifier.ResolvePartType(row.displayName), StringComparison.OrdinalIgnoreCase);
                string newType = changesKind ? type : row.partType;
                if (ShipFamilyPartTypes.IsWeapon(newType) && !MegaShipPartClassifier.IsNamedWeapon(newName))
                {
                    report.problems.Add(
                        $"Titans: {newName} is a gun, but its name does not say so, and the game finds Titan guns "
                        + "by name. Put Turret, Gun, Weapon, Launcher, or Sniper in the prefab's name.");
                }

                report.parts.Add(new ShipFamilyPartChange
                {
                    kind = ShipFamilyPartChange.Kind.Renamed,
                    oldName = row.displayName,
                    newName = newName,
                    oldType = row.partType,
                    newType = newType,
                    changesKind = changesKind,
                    titanRow = row,
                });
            }

            // --- Parts on Titans that have no row ---
            foreach (ShipFamilyPartInfo part in report.partInfo.Values)
            {
                if (taken.Contains(part.name))
                    continue;
                report.parts.Add(new ShipFamilyPartChange
                {
                    kind = ShipFamilyPartChange.Kind.Added,
                    newName = part.name,
                    newType = MegaShipPartClassifier.ResolvePartType(part.name),
                });
            }
        }

        /// <summary>
        /// Adds up every Titan again and compares the result with what is stored. Titans that hold a
        /// part listed as renamed, new, or deleted are skipped, so nothing is listed twice.
        /// </summary>
        static void FindOutdatedTitans(MegaShipCatalog catalog, TitanUpdateReport report)
        {
            var explained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < report.parts.Count; i++)
            {
                explained.Add(report.parts[i].oldName ?? string.Empty);
                explained.Add(report.parts[i].newName ?? string.Empty);
            }

            var counts = new List<MegaShipComponentCount>();
            for (int i = 0; i < catalog.entries.Count; i++)
            {
                MegaShipCatalogEntry entry = catalog.entries[i];
                if (entry == null || report.placed[i].Exists(part => explained.Contains(part.id)))
                    continue;

                counts.Clear();
                MegaShipPartStats sum = MegaShipComponentInventory.SumPlacedParts(catalog, report.placed[i], counts);
                if (!SameStats(sum, entry.summedStats) || !SameCounts(counts, entry.componentCounts))
                    report.outdatedTitans.Add(catalog.GetDisplayName(i));
            }
        }

        static bool SameStats(MegaShipPartStats a, MegaShipPartStats b)
        {
            // Reflection covers every stat, including ones added later.
            object boxedA = a, boxedB = b;
            for (int i = 0; i < StatFields.Length; i++)
            {
                if (StatFields[i].FieldType == typeof(float)
                    && Mathf.Abs((float)StatFields[i].GetValue(boxedA) - (float)StatFields[i].GetValue(boxedB)) > 0.001f)
                    return false;
            }

            return true;
        }

        static bool SameCounts(List<MegaShipComponentCount> a, List<MegaShipComponentCount> b)
        {
            if (b == null || a.Count != b.Count)
                return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].count != b[i].count
                    || !string.Equals(a[i].displayName, b[i].displayName, StringComparison.OrdinalIgnoreCase))
                    return false;

                // One size per copy. A catalog from before sizes counted has none.
                if (b[i].scales == null || b[i].scales.Count != a[i].scales.Count)
                    return false;
                for (int copy = 0; copy < a[i].scales.Count; copy++)
                {
                    if ((a[i].scales[copy] - b[i].scales[copy]).sqrMagnitude > 0.000001f)
                        return false;
                }
            }

            return true;
        }

        /// <summary>What the prefabs linked to this row are called today. Deleted ones are skipped.</summary>
        static List<string> CurrentPrefabNames(MegaShipComponentEntry row)
        {
            var names = new List<string>();
            for (int i = 0; row.prefabGuids != null && i < row.prefabGuids.Count; i++)
            {
                string path = ShipFamilyPartUpdater.FindPrefabPath(row.prefabGuids[i]);
                if (path != null && !ShipFamilyPartUpdater.ContainsName(names, PartName(path)))
                    names.Add(PartName(path));
            }

            return names;
        }

        /// <summary>
        /// Unlike family parts, a mirrored copy is a part of its own here, because
        /// <see cref="MegaShipPartClassifier.GetPrefabAssetName(Transform)"/> keeps it apart.
        /// </summary>
        static string PartName(string path) =>
            MegaShipPartClassifier.StripUnityDuplicateSuffix(Path.GetFileNameWithoutExtension(path));

        static bool IsIgnored(string partType) =>
            string.Equals(partType, ShipFamilyPartTypes.Ignore, StringComparison.OrdinalIgnoreCase);

        // --- Apply ----------------------------------------------------------------------------

        /// <summary>
        /// Carries every change through: names inside Titans, new Titans, part rows, then the totals
        /// of every Titan. The caller saves the catalog.
        /// </summary>
        /// <returns>What happened, for the summary dialog.</returns>
        public static string Apply(TitanUpdateReport report)
        {
            MegaShipCatalog catalog = report.catalog;

            // Names first: a plate that became a gun only counts as a gun under its new name.
            int renamed = 0;
            for (int i = 0; i < report.misnamedPaths.Count; i++)
                renamed += FixPartNames(report.misnamedPaths[i]);

            Undo.RecordObject(catalog, UndoName);
            int added = report.newTitanPaths.Count;
            MegaShipCatalogEditorMenu.AddTitans(catalog, report.newTitanPaths);
            if (renamed > 0 || added > 0)
                report = Check(catalog);

            for (int i = 0; i < report.parts.Count; i++)
                ApplyRow(catalog, report.parts[i]);
            RememberPrefabs(catalog, report, onlyAdd: false);
            MegaShipComponentInventory.SortUniqueComponents(catalog);

            int recalculated = 0;
            for (int i = 0; i < catalog.entries.Count; i++)
            {
                MegaShipCatalogEntry entry = catalog.entries[i];
                if (entry == null)
                    continue;
                MegaShipPartStats before = entry.summedStats;
                if (!SameStats(before, MegaShipComponentInventory.RecalcShipSum(catalog, entry)))
                    recalculated++;
            }

            EditorUtility.SetDirty(catalog);
            MegaShipCatalog.InvalidateCache();
            return $"Titans: {report.parts.Count} part rows changed, {recalculated} Titans have new stats, "
                + $"{renamed} names fixed inside Titans"
                + (added > 0 ? $", {added} new Titans added." : ".");
        }

        static void ApplyRow(MegaShipCatalog catalog, ShipFamilyPartChange change)
        {
            if (change.kind == ShipFamilyPartChange.Kind.Removed)
            {
                catalog.uniqueComponents.Remove(change.titanRow);
                return;
            }

            MegaShipComponentEntry row = change.titanRow;
            if (row == null)
            {
                row = new MegaShipComponentEntry();
                catalog.uniqueComponents.Add(row);
            }

            row.displayName = change.newName;
            if (change.changesKind || change.kind == ShipFamilyPartChange.Kind.Added)
            {
                MegaShipComponentInventory.TakeTypeDefaults(
                    row, catalog, change.newType, ShipFamilyPartTypes.IsWeapon(change.newType));
            }
        }

        /// <summary>Gives parts with a misleading name their prefab's name, in one Titan prefab.</summary>
        /// <returns>How many parts were renamed.</returns>
        public static int FixPartNames(string titanPath)
        {
            int renamed = 0;
            // [UNITY] Opens the prefab out of sight, and saves it when the block ends.
            using (var scope = new PrefabUtility.EditPrefabContentsScope(titanPath))
            {
                Transform titan = scope.prefabContentsRoot.transform;
                foreach (Transform t in titan.GetComponentsInChildren<Transform>(true))
                {
                    string path = t != titan ? ShipFamilyPrefabComponentNameUtility.FindPartPrefabPath(t) : null;
                    if (path == null || !HasMisleadingName(t, titan, PartName(path)))
                        continue;
                    t.name = PartName(path);
                    // Adds " (1)" next to a twin. The game leaves that ending out when it reads names.
                    GameObjectUtility.EnsureUniqueNameForSibling(t.gameObject);
                    renamed++;
                }
            }

            return renamed;
        }

        /// <summary>
        /// Links rows to their prefabs. While checking, it may only add links to rows that fit:
        /// dropping one would lose track of a rename that has not been applied yet.
        /// </summary>
        static void RememberPrefabs(MegaShipCatalog catalog, TitanUpdateReport report, bool onlyAdd)
        {
            bool changed = false;
            for (int i = 0; i < catalog.uniqueComponents.Count; i++)
            {
                MegaShipComponentEntry row = catalog.uniqueComponents[i];
                if (string.IsNullOrEmpty(row?.displayName)
                    || !report.partInfo.TryGetValue(row.displayName, out ShipFamilyPartInfo part)
                    || (onlyAdd && report.parts.Exists(change => change.titanRow == row)))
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
                ShipFamilyPartUpdater.MarkLinksChanged(catalog, saveSoon: onlyAdd);
        }
    }
}
#endif
