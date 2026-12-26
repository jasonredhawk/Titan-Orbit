using System;
using System.Collections.Generic;
using System.Text;
using TitanOrbit.Data;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// Custom inspector for <see cref="ShipFamilyDefinitionCatalog"/>:
    /// refresh the family list from Prefabs/Ships, Recalculate + Resort every listed family,
    /// and batch-generate theatrical ship / component menu preview images.
    /// </summary>
    [CustomEditor(typeof(ShipFamilyDefinitionCatalog))]
    public class ShipFamilyDefinitionCatalogEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            DrawDefaultInspector();
            serializedObject.ApplyModifiedProperties();

            var catalog = target as ShipFamilyDefinitionCatalog;
            if (catalog == null)
                return;

            EditorGUILayout.Space(8);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Batch Update All Families", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Refresh Family List finds every ShipFamilyDefinition under Assets/Prefabs/Ships " +
                "and assigns the shared Profile Set when a family field is empty.\n\n" +
                "Recalculate All rewrites each family's component stats from part profiles, " +
                "drops upgrade-tree ships that cannot fight or fly, then resorts the remaining " +
                "unlocked tiers by total gem cost. A hull stays only when its prefab has a weapon " +
                "and either an engine or a thruster (SpaceExcalibur-style thruster-only hulls stay). " +
                "The same part rules apply to every family. Resort order matches " +
                "TitanOrbit → Ship Families → Resort All Upgrade Trees: each level takes the cheapest " +
                "remaining hulls priced at that ship level, and branch 0 is the cheapest ship at that level. " +
                "The price is prefab scale, then base + Per Extra at that ship level, then the family bonuses, " +
                "then Stat Gem Rates.",
                MessageType.Info);

            if (GUILayout.Button("Refresh Family List From Project", GUILayout.Height(28)))
            {
                RefreshFamilyListFromProject(catalog);
            }

            int listed = CountListedFamilies(catalog);
            using (new EditorGUI.DisabledScope(listed == 0))
            {
                var prev = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.55f, 0.82f, 1f, 1f);
                if (GUILayout.Button(
                        $"Recalculate All Families From Profiles & Resort Upgrade Trees ({listed})",
                        GUILayout.Height(36)))
                {
                    RecalculateAndResortAll(catalog);
                }
                GUI.backgroundColor = prev;
            }

            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(8);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Theatrical Menu Previews", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Runs the same 3/4 hero generators as each family's inspector, for every listed family, " +
                "with an opaque black clear (same as MEGA hull thumbs).\n\n" +
                "Ship thumbs overwrite MenuPreviews/<variant>/ and assign theatricalMenuPreviewSprite / " +
                "teamTheatricalMenuPreviewSprites on each upgrade-tree tier.\n\n" +
                "Component thumbs overwrite ComponentMenuPreviews/<variant>/ and assign the same fields " +
                "on each ShipFamilyComponentEntry.",
                MessageType.Info);

            using (new EditorGUI.DisabledScope(listed == 0))
            {
                if (GUILayout.Button(
                        $"Generate Theatrical Ship Menu Preview Images ({listed})",
                        GUILayout.Height(28)))
                {
                    GenerateTheatricalShipPreviewsAll(catalog);
                }

                if (GUILayout.Button(
                        $"Generate Theatrical Component Menu Preview Images ({listed})",
                        GUILayout.Height(28)))
                {
                    GenerateTheatricalComponentPreviewsAll(catalog);
                }
            }

            EditorGUILayout.EndVertical();
        }

        static int CountListedFamilies(ShipFamilyDefinitionCatalog catalog)
        {
            if (catalog?.families == null)
                return 0;

            int count = 0;
            for (int i = 0; i < catalog.families.Count; i++)
            {
                if (catalog.families[i] != null)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Finds every <see cref="ShipFamilyDefinition"/> under Prefabs/Ships, fills the catalog list,
        /// and assigns the shared ProfileSet onto any family (and the catalog) that is missing one.
        /// </summary>
        public static void RefreshFamilyListFromProject(ShipFamilyDefinitionCatalog catalog)
        {
            if (catalog == null)
                return;

            string[] guids = AssetDatabase.FindAssets(
                "t:ShipFamilyDefinition",
                new[] { ShipFamilyPartCalcProfileSetEditorUtility.ShipsRootFolder });
            if (guids == null || guids.Length == 0)
            {
                EditorUtility.DisplayDialog(
                    "Refresh Family List",
                    "No ShipFamilyDefinition assets found under Assets/Prefabs/Ships.",
                    "OK");
                return;
            }

            var profileSet = catalog.partCalcProfileSet != null
                ? catalog.partCalcProfileSet
                : ShipFamilyPartCalcProfileSetEditorUtility.FindOrLoadShared();

            Undo.RecordObject(catalog, "Refresh Ship Family Definition Catalog");
            if (catalog.partCalcProfileSet == null && profileSet != null)
                catalog.partCalcProfileSet = profileSet;

            var seen = new HashSet<ShipFamilyDefinition>();
            var next = new List<ShipFamilyDefinition>(guids.Length);
            int assignedProfiles = 0;

            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                var def = AssetDatabase.LoadAssetAtPath<ShipFamilyDefinition>(path);
                if (def == null || !seen.Add(def))
                    continue;

                next.Add(def);
                if (def.partCalcProfileSet == null && profileSet != null)
                {
                    Undo.RecordObject(def, "Assign Shared Profile Set");
                    def.partCalcProfileSet = profileSet;
                    EditorUtility.SetDirty(def);
                    assignedProfiles++;
                }
            }

            next.Sort((a, b) =>
            {
                string aId = a.familyId != null ? a.familyId : a.name;
                string bId = b.familyId != null ? b.familyId : b.name;
                return string.CompareOrdinal(aId, bId);
            });

            catalog.families = next;
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssets();

            EditorUtility.DisplayDialog(
                "Refresh Family List",
                $"Listed {next.Count} family asset(s).\n" +
                $"Assigned shared Profile Set on {assignedProfiles} family asset(s).",
                "OK");
        }

        /// <summary>
        /// Recalculate component stats from profiles, drop hulls missing a weapon or propulsion,
        /// then resort upgrade trees, for every listed family.
        /// Refreshes Part Profiles once, then saves once.
        /// </summary>
        public static void RecalculateAndResortAll(ShipFamilyDefinitionCatalog catalog)
        {
            if (catalog?.families == null)
                return;

            var families = new List<ShipFamilyDefinition>();
            for (int i = 0; i < catalog.families.Count; i++)
            {
                if (catalog.families[i] != null)
                    families.Add(catalog.families[i]);
            }

            if (families.Count == 0)
            {
                EditorUtility.DisplayDialog(
                    "Recalculate All Families",
                    "Catalog family list is empty. Use Refresh Family List From Project first.",
                    "OK");
                return;
            }

            if (!EditorUtility.DisplayDialog(
                    "Recalculate All Families",
                    $"Recalculate component stats from part profiles, remove upgrade-tree ships " +
                    $"that are missing a weapon or missing both an engine and a thruster, then " +
                    $"resort the remaining trees, for {families.Count} family asset(s)?\n\n" +
                    "Every family uses the same part check (Profile Set mapping, else the part name). " +
                    "Thruster-only hulls stay. Locked tiers are removed too when the prefab is missing " +
                    "those parts. This rewrites components[] and reorders unlocked tiers by total gem " +
                    "cost (prefab scale, then Extra Level, then family bonuses). Cheapest unlocks first.",
                    "Update All",
                    "Cancel"))
            {
                return;
            }

            var catalogSet = catalog.partCalcProfileSet != null
                ? catalog.partCalcProfileSet
                : ShipFamilyPartCalcProfileSetEditorUtility.FindOrLoadShared();
            if (catalogSet == null)
            {
                EditorUtility.DisplayDialog(
                    "Missing Profile Set",
                    "Assign a Part Calc Profile Set on this catalog, or create " +
                    "Resources/ShipFamilyPartCalcProfileSet first.",
                    "OK");
                return;
            }

            Undo.RecordObject(catalogSet, "Refresh Part Profiles For Catalog Recalculate");
            int profilesUpdated = ShipFamilyDefinitionEditor.RefreshAllPartProfiles(catalogSet);
            catalogSet.InvalidateLookups();
            EditorUtility.SetDirty(catalogSet);

            int succeeded = 0;
            int failed = 0;
            int componentsUpdated = 0;
            int cosmetics = 0;
            int resorted = 0;
            int removedShips = 0;
            var failures = new StringBuilder();
            var removedLog = new StringBuilder();

            try
            {
                for (int i = 0; i < families.Count; i++)
                {
                    ShipFamilyDefinition def = families[i];
                    string label = !string.IsNullOrWhiteSpace(def.familyId) ? def.familyId : def.name;
                    EditorUtility.DisplayProgressBar(
                        "Recalculate All Families",
                        label,
                        (float)i / families.Count);

                    var profileSet = def.partCalcProfileSet != null ? def.partCalcProfileSet : catalogSet;
                    var recalc = ShipFamilyDefinitionEditor.RecalculateComponentsFromProfiles(
                        def,
                        profileSet,
                        refreshProfiles: false,
                        showDialog: false,
                        saveAssets: false);
                    if (!recalc.success)
                    {
                        failed++;
                        failures.AppendLine($"{label}: {recalc.error}");
                        continue;
                    }

                    var prune = ShipFamilyDefinitionEditor.RemoveUpgradeTreeShipsMissingKeyComponents(
                        def,
                        profileSet,
                        saveAssets: false);
                    if (!prune.success)
                    {
                        failed++;
                        failures.AppendLine($"{label}: {prune.error}");
                        continue;
                    }

                    removedShips += prune.removed;
                    if (prune.removedLabels != null)
                    {
                        for (int r = 0; r < prune.removedLabels.Count; r++)
                            removedLog.AppendLine($"{label}: {prune.removedLabels[r]}");
                    }

                    // Every prefab was unplayable. Keep the emptied tree; there is nothing left to resort.
                    if (prune.keptWithPrefab == 0)
                    {
                        if (prune.removed == 0)
                        {
                            failed++;
                            failures.AppendLine($"{label}: Upgrade tree has no prefabs to resort.");
                            continue;
                        }

                        succeeded++;
                        componentsUpdated += recalc.updated;
                        cosmetics += recalc.cosmetics;
                        continue;
                    }

                    var resort = ShipFamilyDefinitionEditor.ResortUpgradeTreeAndRecalculateStats(
                        def,
                        showDialog: false,
                        saveAssets: false);
                    if (!resort.success)
                    {
                        failed++;
                        failures.AppendLine($"{label}: {resort.error}");
                        continue;
                    }

                    succeeded++;
                    componentsUpdated += recalc.updated;
                    cosmetics += recalc.cosmetics;
                    resorted += resort.resortedUnlocked;
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            string failBlock = failed == 0
                ? string.Empty
                : $"\n\nFailed ({failed}):\n{failures}";
            string removedBlock = removedShips == 0
                ? "Removed unplayable ships: 0."
                : $"Removed unplayable ships: {removedShips}.\n{FormatRemovedShipPreview(removedLog)}";
            EditorUtility.DisplayDialog(
                "Recalculate All Families",
                $"Part profiles refreshed: {profilesUpdated}.\n" +
                $"Updated {succeeded} family asset(s).\n" +
                $"Components with ability stats: {componentsUpdated}. Cosmetics zeroed: {cosmetics}.\n" +
                $"{removedBlock}\n" +
                $"Unlocked tiers resorted by total gem cost (scale, Extra Level, family bonuses): {resorted}.{failBlock}",
                "OK");

            Debug.Log(
                $"[ShipFamilyDefinitionCatalog] Recalculate+Resort updated {succeeded} family asset(s), " +
                $"failed {failed}, removed {removedShips} unplayable ship(s). " +
                $"Profiles refreshed: {profilesUpdated}.\n{removedLog}");
        }

        /// <summary>
        /// First few removed hulls for the dialog. The full list is written to the Console.
        /// </summary>
        static string FormatRemovedShipPreview(StringBuilder removedLog)
        {
            if (removedLog == null || removedLog.Length == 0)
                return string.Empty;

            string[] lines = removedLog.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            const int previewCount = 12;
            var preview = new StringBuilder();
            int shown = Mathf.Min(previewCount, lines.Length);
            for (int i = 0; i < shown; i++)
                preview.AppendLine(lines[i]);
            if (lines.Length > shown)
                preview.AppendLine($"… and {lines.Length - shown} more (see Console).");
            return preview.ToString().TrimEnd();
        }

        /// <summary>
        /// Theatrical 3/4 hero hull thumbs for every listed family. One progress bar, one save, one summary.
        /// </summary>
        public static void GenerateTheatricalShipPreviewsAll(ShipFamilyDefinitionCatalog catalog)
        {
            GenerateTheatricalPreviewsAll(
                catalog,
                components: false,
                title: "Theatrical Ship Menu Previews",
                confirmBody:
                    "Generate theatrical (3/4 hero) ship menu preview images for {0} family asset(s)?\n\n" +
                    "Overwrites PNGs under each family's MenuPreviews/<variant>/ folder and reassigns " +
                    "theatrical sprite fields on every upgrade-tree tier.");
        }

        /// <summary>
        /// Theatrical 3/4 hero component thumbs for every listed family. One progress bar, one save, one summary.
        /// </summary>
        public static void GenerateTheatricalComponentPreviewsAll(ShipFamilyDefinitionCatalog catalog)
        {
            GenerateTheatricalPreviewsAll(
                catalog,
                components: true,
                title: "Theatrical Component Menu Previews",
                confirmBody:
                    "Generate theatrical (3/4 hero) component menu preview images for {0} family asset(s)?\n\n" +
                    "Overwrites PNGs under each family's ComponentMenuPreviews/<variant>/ folder and reassigns " +
                    "theatrical sprite fields on every component entry.");
        }

        static void GenerateTheatricalPreviewsAll(
            ShipFamilyDefinitionCatalog catalog,
            bool components,
            string title,
            string confirmBody)
        {
            var families = new List<ShipFamilyDefinition>();
            if (catalog?.families != null)
            {
                for (int i = 0; i < catalog.families.Count; i++)
                {
                    if (catalog.families[i] != null)
                        families.Add(catalog.families[i]);
                }
            }

            if (families.Count == 0)
            {
                EditorUtility.DisplayDialog(
                    title,
                    "Catalog family list is empty. Use Refresh Family List From Project first.",
                    "OK");
                return;
            }

            if (!EditorUtility.DisplayDialog(
                    title,
                    string.Format(confirmBody, families.Count),
                    "Generate All",
                    "Cancel"))
            {
                return;
            }

            int succeeded = 0;
            int failed = 0;
            int done = 0;
            int skipped = 0;
            var failures = new StringBuilder();

            try
            {
                for (int i = 0; i < families.Count; i++)
                {
                    ShipFamilyDefinition def = families[i];
                    string label = !string.IsNullOrWhiteSpace(def.familyId) ? def.familyId : def.name;
                    EditorUtility.DisplayProgressBar(
                        title,
                        $"{i + 1}/{families.Count}  {label}",
                        (i + 0.5f) / families.Count);

                    ShipFamilyMenuPreviewGenerator.MenuPreviewGenerateResult result = components
                        ? ShipFamilyMenuPreviewGenerator.GenerateTheatricalComponentPreviewsForFamily(
                            def,
                            showDialog: false,
                            saveAssets: false)
                        : ShipFamilyMenuPreviewGenerator.GenerateTheatricalForFamily(
                            def,
                            showDialog: false,
                            saveAssets: false);

                    if (!result.success)
                    {
                        failed++;
                        failures.AppendLine($"{label}: {result.error}");
                        continue;
                    }

                    succeeded++;
                    done += result.done;
                    skipped += result.skipped;
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            string failBlock = failed == 0
                ? string.Empty
                : $"\n\nFailed ({failed}):\n{failures}";
            EditorUtility.DisplayDialog(
                title,
                $"Updated {succeeded} family asset(s).\n" +
                $"Generated {done} image(s). Skipped {skipped}.{failBlock}",
                "OK");

            Debug.Log(
                $"[ShipFamilyDefinitionCatalog] {title}: updated {succeeded} family asset(s), " +
                $"failed {failed}, generated {done}, skipped {skipped}.");
        }
    }
}
