#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// [EDITOR] Keeps each family's Ship List in step with its folder, says where every ship
    /// stands, and builds the upgrade tree from that list.
    /// <para>
    /// [TITAN-ORBIT] The Orbit Menu has <see cref="TreeSlotCount"/> family slots: 1 ship at
    /// level 1, 2 at level 2, up to 6 at level 6. Level 7 is Titans. A ship past the last slot
    /// can never be bought, even though it is in the list on the asset.
    /// </para>
    /// Used by <see cref="ShipFamilyDefinitionEditor"/> and <see cref="ShipFamilyBalanceRankBuilder"/>.
    /// </summary>
    public static class ShipFamilyShipListUtility
    {
        const string VisualCatalogPath = "Assets/Resources/ShipChassisVisualCatalog.asset";

        /// <summary>Family ship slots the game can show (1+2+3+4+5+6 = 21).</summary>
        public static int TreeSlotCount =>
            PlanetShipFamilyConfig.GetLadderLinearIndex(ShipFamilyPowerBarNorm.MegaTreeLevel, 0);

        /// <summary>What <see cref="BuildUpgradeTree"/> did, for the summary dialog.</summary>
        public sealed class BuildTreeResult
        {
            /// <summary>Set when the tree was left untouched. Null on success.</summary>
            public string error;
            public int shipsInTree;
            public int emptySlots;
            public int withoutPicture;
            public readonly List<string> added = new List<string>();
            public readonly List<string> removed = new List<string>();
            public readonly List<string> noSlotLeft = new List<string>();
            public readonly List<string> cut = new List<string>();
        }

        /// <summary>Folder that holds this family's asset and its ship prefabs, or null.</summary>
        public static string GetFolder(ShipFamilyDefinition def)
        {
            string path = def != null ? AssetDatabase.GetAssetPath(def) : null;
            return string.IsNullOrEmpty(path) ? null : Path.GetDirectoryName(path)?.Replace('\\', '/');
        }

        /// <summary>GUIDs of every prefab in the family's folder, in natural name order (2 before 10).</summary>
        public static List<string> FindFolderPrefabGuids(ShipFamilyDefinition def)
        {
            var found = new List<string>();
            string folder = GetFolder(def);
            if (string.IsNullOrEmpty(folder))
                return found;

            foreach (string guid in AssetDatabase.FindAssets("t:Prefab", new[] { folder }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) && !found.Contains(guid))
                    found.Add(guid);
            }

            found.Sort((a, b) => EditorUtility.NaturalCompare(
                AssetDatabase.GUIDToAssetPath(a), AssetDatabase.GUIDToAssetPath(b)));
            return found;
        }

        /// <summary>
        /// Makes the Ship List match the folder: new prefabs are added, deleted ones drop off, and
        /// each ship's tree id and name are copied down so they are not lost if it is cut later.
        /// Marks the asset dirty only when something changed.
        /// </summary>
        /// <returns>True when the list changed.</returns>
        public static bool SyncShipList(ShipFamilyDefinition def)
        {
            if (def == null || string.IsNullOrEmpty(GetFolder(def)))
                return false;

            if (def.shipList == null)
                def.shipList = new List<ShipFamilyListedShip>();

            // --- Index what we already have ---
            var known = new Dictionary<string, ShipFamilyListedShip>(StringComparer.Ordinal);
            for (int i = 0; i < def.shipList.Count; i++)
            {
                ShipFamilyListedShip ship = def.shipList[i];
                if (ship != null && !string.IsNullOrEmpty(ship.prefabGuid))
                    known[ship.prefabGuid] = ship;
            }

            var tierByGuid = new Dictionary<string, ShipFamilyChassisTierEntry>(StringComparer.Ordinal);
            if (def.upgradeTree != null)
            {
                for (int i = 0; i < def.upgradeTree.Count; i++)
                {
                    string guid = GetPrefabGuid(def.upgradeTree[i]?.prefab);
                    if (guid.Length > 0 && !tierByGuid.ContainsKey(guid))
                        tierByGuid[guid] = def.upgradeTree[i];
                }
            }

            // --- Rebuild in folder order ---
            List<string> folderGuids = FindFolderPrefabGuids(def);
            var next = new List<ShipFamilyListedShip>(folderGuids.Count);
            bool changed = folderGuids.Count != def.shipList.Count;
            for (int i = 0; i < folderGuids.Count; i++)
            {
                string guid = folderGuids[i];
                if (!known.TryGetValue(guid, out ShipFamilyListedShip ship))
                {
                    ship = new ShipFamilyListedShip { prefabGuid = guid };
                    changed = true;
                }

                changed |= SetIfDifferent(
                    ref ship.prefabName, Path.GetFileNameWithoutExtension(AssetDatabase.GUIDToAssetPath(guid)));
                if (tierByGuid.TryGetValue(guid, out ShipFamilyChassisTierEntry tier))
                {
                    changed |= SetIfDifferent(ref ship.chassisId, tier.chassisId);
                    changed |= SetIfDifferent(ref ship.shipName, tier.ResolveUpgradeTreeShipName());
                }

                changed |= i >= def.shipList.Count || !ReferenceEquals(def.shipList[i], ship);
                next.Add(ship);
            }

            if (!changed)
                return false;

            def.shipList = next;
            EditorUtility.SetDirty(def);
            return true;
        }

        /// <summary>Loads the ship prefab behind a list row, or null if it is gone.</summary>
        public static GameObject LoadPrefab(ShipFamilyListedShip ship)
        {
            if (ship == null || string.IsNullOrEmpty(ship.prefabGuid))
                return null;
            return AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(ship.prefabGuid));
        }

        /// <summary>Name to show for a list row: its Orbit Menu name, else a spaced prefab name.</summary>
        public static string GetDisplayName(ShipFamilyListedShip ship)
        {
            if (ship == null)
                return string.Empty;
            return !string.IsNullOrWhiteSpace(ship.shipName)
                ? ship.shipName
                : DisplayNameFormatting.FormatPrefabShipName(ship.prefabName);
        }

        /// <summary>First tree index that uses this prefab, or -1.</summary>
        public static int FindTreeIndex(ShipFamilyDefinition def, GameObject prefab)
        {
            if (def?.upgradeTree == null || prefab == null)
                return -1;
            for (int i = 0; i < def.upgradeTree.Count; i++)
            {
                if (def.upgradeTree[i]?.prefab == prefab)
                    return i;
            }

            return -1;
        }

        /// <summary>Tree level (1 to 6) for a slot index, or 0 when the index is past the last slot.</summary>
        public static int GetLevelForSlot(int slot)
        {
            if (slot < 0)
                return 0;
            for (int level = 1; level < ShipFamilyPowerBarNorm.MegaTreeLevel; level++)
            {
                int count = UpgradeTree.GetShipCountForLevel(level);
                if (slot < count)
                    return level;
                slot -= count;
            }

            return 0;
        }

        /// <summary>
        /// Where a ship stands right now. "Left out" only wins once the ship is out of the tree,
        /// because until the next build players can still buy it.
        /// </summary>
        public static ShipFamilyShipStatus ResolveStatus(
            ShipFamilyListedShip ship, ShipFamilyShipAudit audit, int treeIndex)
        {
            if (treeIndex < 0 && ship != null && ship.leaveOut)
                return ShipFamilyShipStatus.LeftOut;
            if (audit.IsOnePieceModel)
                return ShipFamilyShipStatus.OnePieceModel;
            if (!audit.CanBeUsed)
                return ShipFamilyShipStatus.MissingParts;
            if (treeIndex < 0)
                return ShipFamilyShipStatus.NotInTree;
            return treeIndex < TreeSlotCount ? ShipFamilyShipStatus.InGame : ShipFamilyShipStatus.PastLastSlot;
        }

        /// <summary>
        /// Fills the family's upgrade tree from its Ship List.
        /// <para>
        /// Ships that are left out or missing key parts stay out. The rest are placed cheapest
        /// first, the same order as Resort. Ships already in the tree keep their chassis id, name,
        /// menu pictures, and lock. With more usable ships than slots, locked ships and then the
        /// cheapest ships get in. With fewer, a ship the tree already listed twice may keep its
        /// second slot.
        /// </para>
        /// </summary>
        /// <param name="def">Family to change. Its tree is untouched when no ship can be used.</param>
        /// <param name="saveAssets">False when a batch caller saves once at the end.</param>
        /// <param name="keepCurrentShips">
        /// True when only checkboxes changed: ships that already have a slot keep one, and the
        /// cheapest others only fill the gaps. Otherwise unticking one ship could swap out several.
        /// </param>
        public static BuildTreeResult BuildUpgradeTree(
            ShipFamilyDefinition def, bool saveAssets = true, bool keepCurrentShips = false)
        {
            var result = new BuildTreeResult();
            string familyId = def != null && def.familyId != null ? def.familyId.Trim() : string.Empty;
            if (familyId.Length == 0)
            {
                result.error = "This family has no Family Id.";
                return result;
            }

            SyncShipList(def);
            def.InvalidateComponentStatsLookup();
            ShipFamilyPartCalcProfileSet profileSet = ShipFamilyDefinitionEditor.ResolveProfileSet(def);

            // --- What the tree holds today ---
            List<ShipFamilyChassisTierEntry> oldTree = def.upgradeTree ?? new List<ShipFamilyChassisTierEntry>();
            var oldIndex = new Dictionary<ShipFamilyChassisTierEntry, int>();
            var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < oldTree.Count; i++)
            {
                if (oldTree[i] == null)
                    continue;
                oldIndex[oldTree[i]] = i;
                usedIds.Add(oldTree[i].chassisId ?? string.Empty);
            }

            for (int i = 0; i < def.shipList.Count; i++)
                usedIds.Add(def.shipList[i].chassisId ?? string.Empty);

            // --- Usable ships, plus second copies as spare fillers ---
            var ships = new List<ShipFamilyChassisTierEntry>();
            var secondCopies = new List<ShipFamilyChassisTierEntry>();
            for (int i = 0; i < def.shipList.Count; i++)
            {
                ShipFamilyListedShip listed = def.shipList[i];
                GameObject prefab = LoadPrefab(listed);
                if (prefab == null || listed.leaveOut)
                    continue;

                ShipFamilyShipAudit audit = ShipFamilyShipAuditor.Audit(prefab, def, profileSet);
                if (!audit.CanBeUsed)
                {
                    result.cut.Add(listed.prefabName + ": " + audit.CutReason);
                    continue;
                }

                bool hadTier = false;
                for (int t = 0; t < oldTree.Count; t++)
                {
                    if (oldTree[t]?.prefab != prefab)
                        continue;
                    (hadTier ? secondCopies : ships).Add(oldTree[t]);
                    hadTier = true;
                }

                if (!hadTier)
                    ships.Add(CreateTier(familyId, listed, prefab, usedIds));
            }

            if (ships.Count == 0)
            {
                result.error = "No ticked ship in this family can be used, so the upgrade tree was not changed. "
                    + "A ship needs a weapon, and an engine or a thruster.";
                return result;
            }

            // --- Choose who gets a slot: locked ships, current ships if asked, then cheapest ---
            bool Keeps(ShipFamilyChassisTierEntry ship) =>
                keepCurrentShips && oldIndex.TryGetValue(ship, out int slot) && slot < TreeSlotCount;
            ships.Sort((a, b) =>
            {
                if (a.lockedInUpgradeTree != b.lockedInUpgradeTree)
                    return a.lockedInUpgradeTree ? -1 : 1;
                if (Keeps(a) != Keeps(b))
                    return Keeps(a) ? -1 : 1;
                return ShipFamilyDefinitionEditor.CompareHullGemCost(
                    def, a.prefab, b.prefab, 1, a.powerScore, b.powerScore, a.chassisId, b.chassisId);
            });
            for (int i = 0; i < secondCopies.Count && ships.Count < TreeSlotCount; i++)
                ships.Add(secondCopies[i]);
            while (ships.Count > TreeSlotCount)
            {
                result.noSlotLeft.Insert(0, ships[ships.Count - 1].ResolveUpgradeTreeShipName());
                ships.RemoveAt(ships.Count - 1);
            }

            // --- Write the tree ---
            Undo.RecordObject(def, "Build Upgrade Tree From Ship List");
            def.upgradeTree = PlaceLockedShips(ships, oldIndex);
            // Resort puts the unlocked ships in price order and bakes level, power, and stats.
            ShipFamilyDefinitionEditor.ResortUpgradeTreeAndRecalculateStats(
                def, showDialog: false, saveAssets: false);
            SyncShipList(def);

            DescribeChanges(result, oldTree, def.upgradeTree);
            BakeVisuals(def);

            EditorUtility.SetDirty(def);
            if (saveAssets)
                AssetDatabase.SaveAssetIfDirty(def);
            return result;
        }

        /// <summary>
        /// Button handler: confirm, build one family, show what changed, and offer to draw menu
        /// pictures for ships that have none.
        /// </summary>
        /// <returns>True when the tree was rebuilt.</returns>
        public static bool BuildUpgradeTreeWithDialogs(ShipFamilyDefinition def)
        {
            const string title = "Build Upgrade Tree";
            if (def == null
                || !EditorUtility.DisplayDialog(
                    title,
                    $"Rebuild {def.familyId}'s upgrade tree from its ship list?\n\n" +
                    "Ships you excluded and ships with missing parts stay out. Ships already in the " +
                    "tree keep their names, pictures, and locks, but may move to another level.",
                    "Build", "Cancel"))
                return false;

            BuildTreeResult result = BuildUpgradeTree(def);
            if (result.error != null)
            {
                EditorUtility.DisplayDialog(title, result.error + "\n\n" + ListNames("Cut", result.cut), "OK");
                return false;
            }

            string summary = DescribeResult(result);
            Debug.Log($"[ShipFamilyShipList] {def.familyId}: {summary}");
            if (result.withoutPicture == 0)
            {
                EditorUtility.DisplayDialog(title, summary, "OK");
                return true;
            }

            if (EditorUtility.DisplayDialog(
                    title,
                    summary + $"\n\n{result.withoutPicture} ship(s) have no menu picture. Make pictures now?",
                    "Make Pictures", "Not Now"))
                ShipFamilyMenuPreviewGenerator.GenerateTheatricalForFamily(def);
            return true;
        }

        /// <summary>
        /// Gives every part in the family's ships the name of the prefab it was placed from, so the
        /// game counts it as what it is. Changes the ship prefabs, so it asks first.
        /// </summary>
        /// <returns>True when any ship was changed.</returns>
        public static bool FixPartNamesWithDialogs(ShipFamilyDefinition def)
        {
            const string title = "Fix Part Names";
            SyncShipList(def);
            ShipFamilyPartCalcProfileSet profileSet = ShipFamilyDefinitionEditor.ResolveProfileSet(def);
            var paths = new List<string>();
            var pairs = new List<string>();
            int parts = 0;
            for (int i = 0; i < def.shipList.Count; i++)
            {
                GameObject prefab = LoadPrefab(def.shipList[i]);
                ShipFamilyShipAudit audit = ShipFamilyShipAuditor.Audit(prefab, def, profileSet);
                if (audit.misnamedPartCount == 0)
                    continue;
                paths.Add(AssetDatabase.GetAssetPath(prefab));
                parts += audit.misnamedPartCount;
                for (int p = 0; p < audit.misnamedParts.Count; p++)
                {
                    if (!pairs.Contains(audit.misnamedParts[p]))
                        pairs.Add(audit.misnamedParts[p]);
                }
            }

            if (parts == 0)
            {
                EditorUtility.DisplayDialog(title, "Every part already has the right name.", "OK");
                return false;
            }

            if (!EditorUtility.DisplayDialog(
                    title,
                    $"Rename {parts} parts in {paths.Count} {def.familyId} ships to match their part prefabs?\n\n"
                    + string.Join("\n", pairs)
                    + "\n\nThe game will then give them their real stats, so these ships can change in speed, "
                    + "strength, and price. This edits the ship prefabs and cannot be undone with Ctrl+Z.",
                    "Rename", "Cancel"))
                return false;

            int renamed = 0;
            for (int i = 0; i < paths.Count; i++)
                renamed += FixPartNames(paths[i], def.familyId);
            // The visual catalog finds guns and wings by name, so it needs the new names too.
            BakeVisuals(def);
            Debug.Log($"[ShipFamilyShipList] {def.familyId}: renamed {renamed} parts in {paths.Count} ships.");
            EditorUtility.DisplayDialog(
                title,
                $"Renamed {renamed} parts in {paths.Count} ships.\n\nBuild the upgrade tree next, so levels "
                + "and prices match the new stats.",
                "OK");
            return true;
        }

        /// <summary>Renames the misnamed parts in one ship prefab and saves it.</summary>
        /// <returns>How many parts were renamed.</returns>
        public static int FixPartNames(string prefabPath, string familyId)
        {
            int renamed = 0;
            // [UNITY] Opens the prefab out of sight, and saves it when the block ends.
            using (var scope = new PrefabUtility.EditPrefabContentsScope(prefabPath))
            {
                Transform root = scope.prefabContentsRoot.transform;
                foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                {
                    string partPrefab = t == root ? null : ShipFamilyPrefabComponentNameUtility.FindPartPrefabName(t);
                    if (partPrefab == null
                        || !partPrefab.StartsWith(familyId + "_", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(
                            ShipFamilyDefinition.NormalizeComponentId(partPrefab),
                            ShipFamilyDefinition.NormalizeComponentId(t.name),
                            StringComparison.OrdinalIgnoreCase))
                        continue;

                    t.name = partPrefab;
                    renamed++;
                }
            }

            return renamed;
        }

        /// <summary>Plain-language summary of a build, used in the dialog and the Console.</summary>
        public static string DescribeResult(BuildTreeResult result)
        {
            var text = new StringBuilder();
            text.Append(result.shipsInTree).Append(" of ").Append(TreeSlotCount).Append(" slots filled.");
            if (result.emptySlots > 0)
                text.Append(' ').Append(result.emptySlots).Append(" slot(s) are empty.");
            AppendList(text, "Added", result.added);
            AppendList(text, "Removed", result.removed);
            AppendList(text, "Usable, but no slot left", result.noSlotLeft);
            AppendList(text, "Cut", result.cut);
            return text.ToString();
        }

        /// <summary>New tier for a ship that is not in the tree. Reuses its remembered id and name.</summary>
        static ShipFamilyChassisTierEntry CreateTier(
            string familyId, ShipFamilyListedShip listed, GameObject prefab, HashSet<string> usedIds)
        {
            string id = listed.chassisId;
            if (string.IsNullOrWhiteSpace(id))
            {
                int number = 1;
                do
                    id = $"{familyId}_{number++:00}";
                while (usedIds.Contains(id));
                usedIds.Add(id);
            }

            return new ShipFamilyChassisTierEntry
            {
                chassisId = id,
                upgradeTreeShipName = GetDisplayName(listed),
                prefab = prefab,
            };
        }

        /// <summary>
        /// Puts locked ships back on the slot they were locked to and fills the gaps with the rest.
        /// A lock past the end of a shorter tree falls to the last free slot.
        /// </summary>
        static List<ShipFamilyChassisTierEntry> PlaceLockedShips(
            List<ShipFamilyChassisTierEntry> ships, Dictionary<ShipFamilyChassisTierEntry, int> oldIndex)
        {
            var slots = new ShipFamilyChassisTierEntry[ships.Count];
            for (int i = 0; i < ships.Count; i++)
            {
                if (!ships[i].lockedInUpgradeTree || !oldIndex.TryGetValue(ships[i], out int slot))
                    continue;
                slot = Mathf.Min(slot, slots.Length - 1);
                while (slot > 0 && slots[slot] != null)
                    slot--;
                // Every lower slot is taken by another lock, so use the first gap above it.
                while (slots[slot] != null)
                    slot++;
                slots[slot] = ships[i];
            }

            int next = 0;
            for (int i = 0; i < ships.Count; i++)
            {
                if (Array.IndexOf(slots, ships[i]) >= 0)
                    continue;
                while (slots[next] != null)
                    next++;
                slots[next] = ships[i];
            }

            return new List<ShipFamilyChassisTierEntry>(slots);
        }

        /// <summary>Compares the old and new trees for the summary.</summary>
        static void DescribeChanges(
            BuildTreeResult result,
            List<ShipFamilyChassisTierEntry> oldTree,
            List<ShipFamilyChassisTierEntry> newTree)
        {
            result.shipsInTree = newTree.Count;
            result.emptySlots = Mathf.Max(0, TreeSlotCount - newTree.Count);
            for (int i = 0; i < newTree.Count; i++)
            {
                if (!oldTree.Contains(newTree[i]))
                    result.added.Add(newTree[i].ResolveUpgradeTreeShipName());
                if (newTree[i].GetTheatricalMenuPreviewSprite(TeamManager.Team.TeamA) == null)
                    result.withoutPicture++;
            }

            for (int i = 0; i < oldTree.Count; i++)
            {
                // Ships that lost their slot are already listed under "no slot left".
                if (oldTree[i] != null && !newTree.Contains(oldTree[i])
                    && !result.noSlotLeft.Contains(oldTree[i].ResolveUpgradeTreeShipName()))
                {
                    result.removed.Add(oldTree[i].ResolveUpgradeTreeShipName()
                        + (oldTree[i].prefab == null ? " (its prefab was deleted)" : string.Empty));
                }
            }
        }

        /// <summary>
        /// Writes this family's ships into the visual catalog the game reads for guns and wings, so
        /// a newly added chassis id is not missing there. Same work as Titan Orbit → Presentation →
        /// Bake Ship Chassis Visual Catalog, for one family.
        /// </summary>
        internal static void BakeVisuals(ShipFamilyDefinition def)
        {
            // A family that is not saved in the project has no business in the game's catalog.
            if (!EditorUtility.IsPersistent(def))
                return;

            var catalog = AssetDatabase.LoadAssetAtPath<ShipChassisVisualCatalog>(VisualCatalogPath);
            if (catalog == null)
                return;

            for (int i = 0; i < def.upgradeTree.Count; i++)
            {
                ShipFamilyChassisTierEntry tier = def.upgradeTree[i];
                if (tier?.prefab == null || string.IsNullOrEmpty(tier.chassisId))
                    continue;
                catalog.UpsertEntry(ShipChassisPrefabBakeUtility.BakeVisualEntry(
                    tier.prefab, tier.chassisId, def, TeamId.TeamA));
            }

            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssetIfDirty(catalog);
        }

        /// <summary>Asset GUID of a prefab reference, or an empty string.</summary>
        static string GetPrefabGuid(GameObject prefab)
        {
            return prefab != null
                && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(prefab, out string guid, out long _)
                ? guid
                : string.Empty;
        }

        /// <summary>Writes a string field only when it differs. Returns true when it wrote.</summary>
        static bool SetIfDifferent(ref string field, string value)
        {
            if (string.Equals(field ?? string.Empty, value ?? string.Empty, StringComparison.Ordinal))
                return false;
            field = value;
            return true;
        }

        static void AppendList(StringBuilder text, string label, List<string> names)
        {
            if (names.Count > 0)
                text.Append("\n\n").Append(ListNames(label, names));
        }

        /// <summary>"Cut (20): A, B, C and 17 more". Keeps a dialog readable.</summary>
        static string ListNames(string label, List<string> names)
        {
            const int shown = 10;
            if (names.Count == 0)
                return string.Empty;
            string text = $"{label} ({names.Count}): "
                + string.Join(", ", names.GetRange(0, Mathf.Min(shown, names.Count)));
            return names.Count > shown ? text + $" and {names.Count - shown} more" : text;
        }
    }
}
#endif
