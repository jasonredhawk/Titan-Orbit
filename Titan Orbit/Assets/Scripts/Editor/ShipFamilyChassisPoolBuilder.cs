using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using TitanOrbit.Core;
using TitanOrbit.Data;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// Fills <see cref="ShipFamilyDefinition.chassisPool"/> from the prefabs that
    /// sit next to the family asset. The authored upgrade tree stays put — it is
    /// the lineup when no match is running. The pool is every flyable hull in the
    /// folder, including the ones already on that tree, so a planet can draw a
    /// different 21.
    /// Run from the family inspector or from
    /// Titan Orbit → Ships → Collect Chassis Pools From Folders.
    /// </summary>
    public static class ShipFamilyChassisPoolBuilder
    {
        const string MenuPath = "Titan Orbit/Ships/Collect Chassis Pools From Folders";

        /// <summary>
        /// Collects every family asset under Assets. Shows one dialog with the totals.
        /// </summary>
        [MenuItem(MenuPath)]
        public static void CollectAllFromMenu()
        {
            EditorUtility.DisplayDialog("Chassis Pools", CollectAllSilent(), "OK");
        }

        /// <summary>
        /// Same work as the menu, without a modal dialog. Returns the summary text.
        /// </summary>
        public static string CollectAllSilent()
        {
            string[] guids = AssetDatabase.FindAssets("t:ShipFamilyDefinition");
            int families = 0;
            int hulls = 0;
            int extras = 0;
            var notes = new List<string>();

            try
            {
                for (int i = 0; i < guids.Length; i++)
                {
                    string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                    var def = AssetDatabase.LoadAssetAtPath<ShipFamilyDefinition>(path);
                    if (def == null)
                        continue;

                    float progress = guids.Length == 0 ? 1f : (float)i / guids.Length;
                    EditorUtility.DisplayProgressBar(
                        "Chassis pools",
                        def.familyId ?? path,
                        progress);

                    if (!Collect(def, out string note, out int count))
                    {
                        if (!string.IsNullOrEmpty(note))
                            notes.Add(note);
                        continue;
                    }

                    if (!string.IsNullOrEmpty(note))
                        notes.Add(note);

                    families++;
                    hulls += count;
                    int grades = GradeCount();
                    if (count > grades)
                        extras += count - grades;
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            AssetDatabase.SaveAssets();
            string body = "Updated " + families + " families, " + hulls +
                          " folder hulls, " + extras + " beyond the grade slots.";
            if (notes.Count > 0)
                body += "\n\n" + string.Join("\n", notes);
            return body;
        }

        /// <summary>
        /// Rebuilds one family's pool from the folder that contains the asset.
        /// </summary>
        /// <param name="def">Family to fill. Null is ignored.</param>
        /// <param name="showDialog">True from the inspector button. The batch menu summarizes once.</param>
        public static void Collect(ShipFamilyDefinition def, bool showDialog)
        {
            if (!Collect(def, out string note, out int count))
            {
                if (showDialog && !string.IsNullOrEmpty(note))
                    EditorUtility.DisplayDialog("Chassis Pool", note, "OK");
                return;
            }

            if (showDialog)
            {
                AssetDatabase.SaveAssets();
                int grades = GradeCount();
                EditorUtility.DisplayDialog(
                    "Chassis Pool",
                    def.familyId + ": " + count + " folder hulls. Grade slots: " + grades +
                    (count > grades
                        ? ". Each planet will draw its own " + grades + "."
                        : ". The folder is not larger than the tree, so matches keep the authored lineup."),
                    "OK");
            }
        }

        /// <summary>
        /// Scans the family folder, bakes gem costs, and writes <c>chassisPool</c>.
        /// Does not clear the pool when the folder has no flyable prefabs.
        /// </summary>
        static bool Collect(ShipFamilyDefinition def, out string note, out int count)
        {
            note = null;
            count = 0;
            if (def == null)
            {
                note = "Ship family is missing.";
                return false;
            }

            string familyId = def.familyId != null ? def.familyId.Trim() : string.Empty;
            if (familyId.Length == 0)
            {
                note = "Set familyId before collecting a pool.";
                return false;
            }

            string assetPath = AssetDatabase.GetAssetPath(def);
            string folder = Path.GetDirectoryName(assetPath);
            if (string.IsNullOrEmpty(folder))
            {
                note = familyId + ": asset path is missing.";
                return false;
            }

            // Prefabs that live next to the family asset. Nested preview folders
            // are not hulls. SearchInFolders is one directory deep.
            string[] guids = AssetDatabase.FindAssets("t:Prefab", new[] { folder.Replace('\\', '/') });
            var prefabs = new List<GameObject>();
            var skipped = new List<string>();
            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (string.IsNullOrEmpty(path))
                    continue;
                // FindAssets walks subfolders. Keep only the family directory itself.
                string prefabFolder = Path.GetDirectoryName(path);
                if (!string.Equals(
                        Normalize(prefabFolder),
                        Normalize(folder),
                        StringComparison.OrdinalIgnoreCase))
                    continue;

                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null)
                    continue;

                // Unity's duplicate command writes "ForceBadger17 1". Those copies
                // are the same hull twice and would crowd the draw.
                if (prefab.name.IndexOf(' ') >= 0)
                {
                    skipped.Add(prefab.name + " (duplicate name)");
                    continue;
                }

                if (!prefab.name.StartsWith(familyId, StringComparison.OrdinalIgnoreCase))
                {
                    skipped.Add(prefab.name + " (not a " + familyId + " hull)");
                    continue;
                }

                prefabs.Add(prefab);
            }

            if (prefabs.Count == 0)
            {
                note = familyId + ": no flyable prefabs in " + folder + ".";
                return false;
            }

            prefabs.Sort((a, b) => string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase));

            var pool = new List<ShipFamilyChassisCandidate>(prefabs.Count);
            var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < prefabs.Count; i++)
            {
                GameObject prefab = prefabs[i];
                string chassisId = UniqueId(familyId, prefab.name, usedIds);
                pool.Add(new ShipFamilyChassisCandidate
                {
                    hull = BuildHull(def, prefab, chassisId),
                    gemCostLevel1 = StatGemPricing.PriceFamilyPrefab(prefab, def, 1),
                    gemCostLevel2 = StatGemPricing.PriceFamilyPrefab(prefab, def, 2),
                    gemCostLevel3 = StatGemPricing.PriceFamilyPrefab(prefab, def, 3),
                    gemCostLevel4 = StatGemPricing.PriceFamilyPrefab(prefab, def, 4),
                    gemCostLevel5 = StatGemPricing.PriceFamilyPrefab(prefab, def, 5),
                    gemCostLevel6 = StatGemPricing.PriceFamilyPrefab(prefab, def, 6),
                });
            }

            Undo.RecordObject(def, "Collect Chassis Pool");
            def.chassisPool = pool;
            EditorUtility.SetDirty(def);
            count = pool.Count;

            if (skipped.Count > 0)
                note = familyId + " skipped " + skipped.Count + " prefab(s) (duplicate names or not this family).";
            return true;
        }

        /// <summary>
        /// Copies menu art and the level-1 power bake from the authored tree when
        /// this prefab is already a grade. New folder hulls get a fresh level-1 bake
        /// and a name taken from the prefab (LightFox30 → Light Fox 30).
        /// </summary>
        static ShipFamilyChassisTierEntry BuildHull(ShipFamilyDefinition def, GameObject prefab, string chassisId)
        {
            ShipFamilyChassisTierEntry authored = null;
            if (def.upgradeTree != null)
            {
                for (int i = 0; i < def.upgradeTree.Count; i++)
                {
                    ShipFamilyChassisTierEntry tier = def.upgradeTree[i];
                    if (tier != null && tier.prefab == prefab)
                    {
                        authored = tier;
                        break;
                    }
                }
            }

            ShipFamilyChassisTierEntry hull = authored != null
                ? authored.CloneAtGrade(1)
                : new ShipFamilyChassisTierEntry();
            hull.chassisId = chassisId;
            hull.prefab = prefab;
            hull.lockedInUpgradeTree = false;
            hull.minHomePlanetLevel = 1;
            if (string.IsNullOrWhiteSpace(hull.upgradeTreeShipName))
                hull.upgradeTreeShipName = DisplayNameFormatting.FormatPrefabShipName(prefab.name);
            if (hull.componentMass <= 0f)
                hull.componentMass = def.ComputeComponentMassFromPrefab(prefab);

            if (!hull.powerScoreBreakdown.HasDisplayStats &&
                ShipFamilyPowerBarNorm.TryBuildBreakdown(
                    prefab, def, shipLevel: 1, default,
                    out _, out ShipFamilyPowerScoreBreakdown breakdown))
            {
                hull.powerScoreBreakdown = breakdown;
                hull.powerScore = breakdown.GetUpgradeTreeSortPowerScore();
            }

            // A collider-only hull has no catalog rows. Family fallback stats
            // still fly it, and its gem price is the single-part floor, so the
            // grade sort parks it with the cheaper ships.
            return hull;
        }

        static string UniqueId(string familyId, string prefabName, HashSet<string> used)
        {
            string id = ShipFamilyChassisCandidate.MakeChassisId(familyId, prefabName);
            if (used.Add(id))
                return id;

            int suffix = 2;
            string next = id + "_" + suffix;
            while (!used.Add(next))
            {
                suffix++;
                next = id + "_" + suffix;
            }

            return next;
        }

        static int GradeCount()
        {
            int count = 0;
            for (int level = 1; level <= 6; level++)
                count += UpgradeTree.GetShipCountForLevel(level);
            return count;
        }

        static string Normalize(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;
            return path.Replace('\\', '/').TrimEnd('/');
        }
    }
}
