using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Entities;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// Custom inspector for ShipFamilyDefinition.
    /// Adds a button to scan a prefab folder, detect components by name (FamilyId_ComponentSuffix),
    /// and auto-populate entries with heuristic stats (part type inferred from keywords in the suffix, e.g. Weapon1, weapon(1)).
    /// </summary>
    [CustomEditor(typeof(ShipFamilyDefinition))]
    public class ShipFamilyDefinitionEditor : UnityEditor.Editor
    {
        private ReorderableList _componentsList;
        private ReorderableList _upgradeTreeList;

        private void OnEnable()
        {
            SerializedProperty componentsProp = serializedObject.FindProperty("components");
            _componentsList = new ReorderableList(serializedObject, componentsProp, true, true, true, true)
            {
                drawHeaderCallback = DrawComponentsListHeader,
                drawElementCallback = DrawComponentsListElement,
                elementHeightCallback = GetComponentsListElementHeight
            };

            SerializedProperty upgradeTreeProp = serializedObject.FindProperty("upgradeTree");
            _upgradeTreeList = new ReorderableList(serializedObject, upgradeTreeProp, true, true, true, true)
            {
                drawHeaderCallback = DrawUpgradeTreeListHeader,
                drawElementCallback = DrawUpgradeTreeListElement,
                elementHeightCallback = GetUpgradeTreeListElementHeight
            };
        }

        private static void DrawMassSummary(ShipFamilyDefinition def)
        {
            if (def == null)
                return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Ship Mass (component scales)", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Total mass is the sum of average localScale (x+y+z)/3 per chassis part on the reference prefab ΓÇö " +
                "same as Starship componentMass and the speedometer MASS line (before gems). " +
                "Typical HUD hull mass Γëê total ├ù 0.7 (hullMassScale on the ship prefab).",
                MessageType.None);

            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.FloatField("Total Component Mass", def.TotalComponentMass);
                EditorGUILayout.FloatField(
                    "HUD Hull Mass (est.)",
                    def.ComputeHudHullMassFromTotal());
            }

            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(def.familyId)))
            {
                if (GUILayout.Button("Recalculate Mass From Reference / Upgrade Tree"))
                {
                    Undo.RecordObject(def, "Recalculate Ship Family Mass");
                    def.RecalculateTotalComponentMass();
                    EditorUtility.SetDirty(def);
                }
            }

            EditorGUILayout.EndVertical();
        }

        private static void DrawDefaultFallbackStatsSummary(ShipFamilyDefinition def)
        {
            if (def == null)
                return;

            EditorGUILayout.Space(4);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Default Stat Fallbacks", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "When summed ship stats from components are zero (missing weapon, fin, engine, etc.), " +
                "each zero field is replaced by the matching value here. Edit per family or reset to the global baseline.",
                MessageType.None);

            if (GUILayout.Button("Reset Default Fallback Stats to Baseline"))
            {
                Undo.RecordObject(def, "Reset Default Fallback Stats");
                def.ResetDefaultFallbackStatsToBaseline();
                EditorUtility.SetDirty(def);
            }

            EditorGUILayout.EndVertical();
        }

        static void DrawSpecialBonusesSummary(ShipFamilyDefinition def)
        {
            if (def == null)
                return;

            EditorGUILayout.Space(4);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Family Special Bonuses", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Authored fleet multipliers. A running match keeps these, then replaces 3 to 6 " +
                "of them from the match seed on a bell curve centered on 1× (tails 0.5 to 2.0). " +
                "Home-planet ships stay at 1×. Quit Play Mode before rebaking power scores " +
                "so the bake keeps these authored numbers.",
                MessageType.None);

            if (GUILayout.Button("Reset Family Bonuses To 1×"))
            {
                Undo.RecordObject(def, "Reset Family Special Bonuses");
                def.ResetSpecialBonusesToIdentity();
                EditorUtility.SetDirty(def);
            }

            EditorGUILayout.EndVertical();
        }

        static void DrawProfileSetLink(ShipFamilyDefinition def)
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Part Calc Profile Set", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Recalculate Component Stats reads this family's Part Calc Profile Set field. " +
                "Leave empty to use the shared Resources/ShipFamilyPartCalcProfileSet.",
                MessageType.None);

            if (def != null && def.partCalcProfileSet == null)
            {
                if (GUILayout.Button("Assign Shared Profile Set"))
                {
                    var shared = ShipFamilyPartCalcProfileSetEditorUtility.FindOrLoadShared();
                    if (shared == null)
                    {
                        EditorUtility.DisplayDialog(
                            "Missing Profile Set",
                            "Create Resources/ShipFamilyPartCalcProfileSet first (Open / Create Shared Profile Set).",
                            "OK");
                    }
                    else
                    {
                        Undo.RecordObject(def, "Assign Shared Profile Set");
                        def.partCalcProfileSet = shared;
                        EditorUtility.SetDirty(def);
                    }
                }
            }

            if (GUILayout.Button("Open / Create Shared Profile Set"))
                ShipFamilyPartCalcProfileSetEditorUtility.PingOrCreateShared();
            EditorGUILayout.HelpBox(
                "On the ProfileSet: Discover All Ship Families scans Assets/Prefabs/Ships/* " +
                "(every family folder), then export a prompt for Cursor — not ChatGPT.",
                MessageType.None);
            EditorGUILayout.EndVertical();
        }

        private static void DrawComponentsListHeader(Rect rect)
        {
            EditorGUI.LabelField(rect, "Components");
        }

        private void DrawComponentsListElement(Rect rect, int index, bool isActive, bool isFocused)
        {
            SerializedProperty element = _componentsList.serializedProperty.GetArrayElementAtIndex(index);
            var label = new GUIContent($"Element {index}");
            ShipFamilyComponentEntryInspectorUI.Draw(rect, element, label);
        }

        private float GetComponentsListElementHeight(int index)
        {
            SerializedProperty element = _componentsList.serializedProperty.GetArrayElementAtIndex(index);
            return ShipFamilyComponentEntryInspectorUI.GetHeight(element);
        }

        private static void DrawUpgradeTreeListHeader(Rect rect)
        {
            EditorGUI.LabelField(rect, "Upgrade Tree");
        }

        private void DrawUpgradeTreeListElement(Rect rect, int index, bool isActive, bool isFocused)
        {
            SerializedProperty element = _upgradeTreeList.serializedProperty.GetArrayElementAtIndex(index);
            var label = new GUIContent($"Element {index}");
            ShipFamilyUpgradeTreeEntryInspectorUI.Draw(rect, element, label, target as ShipFamilyDefinition);
        }

        private float GetUpgradeTreeListElementHeight(int index)
        {
            SerializedProperty element = _upgradeTreeList.serializedProperty.GetArrayElementAtIndex(index);
            return ShipFamilyUpgradeTreeEntryInspectorUI.GetHeight(element, element.isExpanded);
        }

        private void DrawInspectorFieldsExceptCustomLists()
        {
            SerializedProperty prop = serializedObject.GetIterator();
            bool enterChildren = true;
            while (prop.NextVisible(enterChildren))
            {
                enterChildren = false;
                if (prop.name == "m_Script")
                    continue;
                if (prop.name == "components")
                {
                    _componentsList.DoLayoutList();
                    continue;
                }
                if (prop.name == "upgradeTree")
                {
                    _upgradeTreeList.DoLayoutList();
                    continue;
                }
                if (prop.name == "totalComponentMass")
                    continue;
                EditorGUILayout.PropertyField(prop, true);
            }
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            var def = target as ShipFamilyDefinition;

            EditorGUILayout.Space(2);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Create Unique Card Deck", EditorStyles.boldLabel); // unique overlay cards
            EditorGUILayout.LabelField(
                "Writes this family's unique 3-archetype overlay cards (levels 1–7) and assigns Upgrade Card Deck. Same as Redo in Titan Orbit → Card Decks.",
                new GUIStyle(EditorStyles.miniLabel) { wordWrap = true });
            using (new EditorGUI.DisabledScope(def == null || string.IsNullOrWhiteSpace(def.familyId)))
            {
                var prev = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.55f, 0.82f, 1f, 1f);
                if (GUILayout.Button("Create Unique Card Deck", GUILayout.Height(34)))
                {
                    if (def != null)
                        CardDeckScaledAssetGenerator.BuildScaledDeckForFamily(def, interactiveDialogs: true);
                }
                GUI.backgroundColor = prev;
            }
            if (def != null && string.IsNullOrWhiteSpace(def.familyId))
                EditorGUILayout.HelpBox("Set Family Id on this asset to enable Create New Card Deck.", MessageType.Warning);
            EditorGUILayout.EndVertical();
            EditorGUILayout.Space(6);

            EditorGUI.BeginChangeCheck();
            DrawInspectorFieldsExceptCustomLists();
            bool serializedChanged = EditorGUI.EndChangeCheck();
            serializedObject.ApplyModifiedProperties();
            if (serializedChanged && def != null)
                ShipFamilyStatsPreviewLiveRefresh.OnShipFamilyDefinitionSerializedChanged(def);

            if (def == null)
                return;

            DrawMassSummary(def);
            DrawDefaultFallbackStatsSummary(def);
            DrawSpecialBonusesSummary(def);
            DrawProfileSetLink(def);

            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(
                "Bullet Prefab Index: index into CombatSystem's Bullet Prefab Bank (0 = first). The list of bullets lives only on CombatSystem; change the index here to pick which bullet this family uses.",
                MessageType.None);
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Auto Populate From Prefab Folder", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Scans all prefabs in the family folder for child names like 'GalaxyRaptor_Wing2' or 'AstroEagle_Engine_2'. " +
                "Uses the shared ShipFamilyPartCalcProfileSet. Each name mapping's base stats are the master for that part; " +
                "a mapping with no stats yet is seeded from its Part Profile and the numbers are written onto the mapping. " +
                "Recalculate copies those per-part stats onto every component (Energy Cap included) — " +
                "it does not rebalance Cap from weapons (Scan Folder still does).",
                MessageType.Info);

            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(def.familyId)))
            {
                if (GUILayout.Button("Scan Folder And Auto-Populate Components"))
                {
                    // Flush pending Inspector edits before mutating the asset outside SerializedObject.
                    serializedObject.ApplyModifiedProperties();
                    ScanFolderAndPopulate(def);
                    def.RecalculateTotalComponentMass();
                    EditorUtility.SetDirty(def);
                    serializedObject.Update();
                    GUIUtility.ExitGUI();
                }

                if (GUILayout.Button("Recalculate Component Stats From Part Profiles"))
                {
                    // Flush Inspector edits, then recalculate on delayCall so DisplayDialog /
                    // SerializedObject writes are not fighting mid-OnInspectorGUI.
                    serializedObject.ApplyModifiedProperties();
                    ShipFamilyDefinition defCapture = def;
                    EditorApplication.delayCall += () =>
                    {
                        if (defCapture == null)
                            return;
                        RecalculateComponentsFromProfiles(defCapture);
                    };
                    GUIUtility.ExitGUI();
                }

                if (GUILayout.Button("Export Canonical Component Inventory (CSV)"))
                {
                    ExportCanonicalComponentInventory(def);
                }

                if (GUILayout.Button("Build Upgrade Tree From Folder"))
                {
                    BuildUpgradeTreeFromFolder(def);
                }

                if (GUILayout.Button("Resort Upgrade Tree & Recalculate Power Scores"))
                {
                    ResortUpgradeTreeAndRecalculateStats(def);
                }

                if (GUILayout.Button("Recalculate Stats & Resort Upgrade Tree"))
                {
                    serializedObject.ApplyModifiedProperties();
                    ShipFamilyDefinition defCapture = def;
                    EditorApplication.delayCall += () =>
                    {
                        if (defCapture == null)
                            return;
                        RecalculateAndResort(defCapture);
                    };
                    GUIUtility.ExitGUI();
                }

                if (GUILayout.Button("Rebalance Cockpit Ramming Stats (Lower For Heavy Ships)"))
                {
                    RebalanceRammingStatsOnDefinition(def, interactive: true);
                }

                if (GUILayout.Button("Add Ship Family Stats Preview To All Upgrade Tree Prefabs"))
                {
                    AddShipFamilyStatsPreviewToUpgradeTreePrefabs(def);
                }

                if (GUILayout.Button("Generate Menu Preview Images (Top-Down)"))
                {
                    // delayCall: mutating nested lists mid-OnInspectorGUI lets the
                    // open SerializedObject write empty Menu Preview Sprite slots back.
                    serializedObject.ApplyModifiedProperties();
                    ShipFamilyDefinition defCapture = def;
                    EditorApplication.delayCall += () =>
                    {
                        if (defCapture == null)
                            return;
                        ShipFamilyMenuPreviewGenerator.GenerateForFamily(defCapture);
                    };
                    GUIUtility.ExitGUI();
                }

                if (GUILayout.Button("Generate Menu Preview Images (Theatrical)"))
                {
                    serializedObject.ApplyModifiedProperties();
                    ShipFamilyDefinition defCapture = def;
                    EditorApplication.delayCall += () =>
                    {
                        if (defCapture == null)
                            return;
                        ShipFamilyMenuPreviewGenerator.GenerateTheatricalForFamily(defCapture);
                    };
                    GUIUtility.ExitGUI();
                }

                if (GUILayout.Button("Generate Component Menu Preview Images (Top-Down)"))
                {
                    serializedObject.ApplyModifiedProperties();
                    ShipFamilyDefinition defCapture = def;
                    EditorApplication.delayCall += () =>
                    {
                        if (defCapture == null)
                            return;
                        ShipFamilyMenuPreviewGenerator.GenerateComponentPreviewsForFamily(defCapture);
                    };
                    GUIUtility.ExitGUI();
                }

                if (GUILayout.Button("Generate Component Menu Preview Images (Theatrical)"))
                {
                    serializedObject.ApplyModifiedProperties();
                    ShipFamilyDefinition defCapture = def;
                    EditorApplication.delayCall += () =>
                    {
                        if (defCapture == null)
                            return;
                        ShipFamilyMenuPreviewGenerator.GenerateTheatricalComponentPreviewsForFamily(defCapture);
                    };
                    GUIUtility.ExitGUI();
                }

                if (GUILayout.Button("Auto-Detect Team Materials From Upgrade Tree (5 Teams)"))
                {
                    AutoDetectTeamMaterialsFromUpgradeTree(def);
                }
            }

            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(
                "Rebalance Cockpit Ramming: sets rammingPower / rammingPowerPerExtraLevel on cockpit entries to current ShipComponentRammingSuggestions (low values for mass-heavy ships). Run after changing ram tuning or if rams one-shot your hull.",
                MessageType.None);
            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(
                "Resort Upgrade Tree: recomputes power scores from prefabs, then places ships into levels by total gem cost " +
                "(cheapest unlock earlier). Each row is filled with the cheapest remaining hulls priced at that ship level, " +
                "and branch 0 is the cheapest hull at that level. " +
                "Cost is prefab scale, then base + Per Extra at that ship level, then the family bonuses, then Stat Gem Rates. " +
                "The catalog button Recalculate All Families From Profiles & Resort Upgrade Trees uses this same order. " +
                "Locked tiers keep their list index. List order stays the triangular ladder runtime uses.",
                MessageType.None);
            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(
                "Menu Preview Images: writes PNGs to MenuPreviews/<variant>/ next to this asset, imports them as Sprites, and assigns each tier's teamMenuPreviewSprites (plus legacy menuPreviewSprite). Variants come from ShipFamilyDefinition Team Materials. Re-run anytime after prefab/material changes.",
                MessageType.None);
            EditorGUILayout.HelpBox(
                "Theatrical Menu Preview Images: 3/4 hero camera and an opaque black clear (same as MEGA hull thumbs). Overwrites PNGs in MenuPreviews/<variant>/ and assigns theatricalMenuPreviewSprite / teamTheatricalMenuPreviewSprites plus menuPreviewSprite / teamMenuPreviewSprites on each upgrade-tree tier so the Inspector and live tree both show the new thumbs.",
                MessageType.None);
            EditorGUILayout.HelpBox(
                "Component Menu Preview Images: renders each component entry from the strongest upgrade-tree prefab into ComponentMenuPreviews/<variant>/ and assigns menuPreviewSprite on each ShipFamilyComponentEntry (used by the moon dock equipment store).",
                MessageType.None);
            EditorGUILayout.HelpBox(
                "Theatrical Component Menu Preview Images: 3/4 hero camera. Overwrites PNGs in ComponentMenuPreviews/<variant>/ and assigns theatrical plus menuPreviewSprite / team lists on each component entry.",
                MessageType.None);

            EditorGUILayout.Space(10);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Upgrade Card Deck", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                "Unique overlay cards (not extra hull parts). Redo rebuilds from the family archetype table + special bonuses.",
                new GUIStyle(EditorStyles.miniLabel) { wordWrap = true });

            IReadOnlyList<CardData> cards = def.GetUpgradeCards();
            int shown = cards != null ? Mathf.Min(8, cards.Count) : 0;
            EditorGUILayout.LabelField(cards != null && cards.Count > 0
                ? $"{cards.Count} cards  (showing {shown})"
                : "Procedural fallback — press Redo to author a deck.");
            for (int i = 0; i < shown; i++)
            {
                if (cards[i] == null)
                    continue;
                EditorGUILayout.LabelField($"  {cards[i].GetDisplayNameOrDefault()}  Lv{cards[i].cardLevel}  {cards[i].rarity}");
            }

            if (GUILayout.Button("Open Card Decks window", GUILayout.MinHeight(24)))
                ShipFamilyCardDeckEditorWindow.OpenFocused(def);

            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(def.familyId)))
            {
                var prevBg = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.78f, 0.98f, 0.82f, 1f);
                if (GUILayout.Button("Redo this family's unique card deck", GUILayout.MinHeight(26)))
                {
                    if (EditorUtility.DisplayDialog(
                        "Redo card deck",
                        $"Replace {def.familyId} cards from the unique-archetype table?",
                        "Redo",
                        "Cancel"))
                        UniqueCardDeckGenerator.RebuildFamilyDeck(def, interactiveDialogs: true);
                }
                GUI.backgroundColor = prevBg;
            }

            EditorGUILayout.EndVertical();
        }

        private static void CreateEmptyCardDeckAndAssign(ShipFamilyDefinition def)
        {
            if (def == null)
                return;

            string familyAssetPath = AssetDatabase.GetAssetPath(def);
            if (string.IsNullOrEmpty(familyAssetPath))
            {
                EditorUtility.DisplayDialog("Upgrade Card Deck", "Save the Ship Family Definition asset to disk first.", "OK");
                return;
            }

            string dir = Path.GetDirectoryName(familyAssetPath)?.Replace('\\', '/') ?? "Assets";
            string baseName = Path.GetFileNameWithoutExtension(familyAssetPath);
            string deckPath = AssetDatabase.GenerateUniqueAssetPath($"{dir}/{baseName}_CardDeck.asset");

            var deck = ScriptableObject.CreateInstance<CardDeckDefinition>();
            deck.deckId = string.IsNullOrWhiteSpace(def.familyId) ? baseName + "Deck" : def.familyId.Trim() + "Deck";
            deck.cards = new List<CardData>();

            AssetDatabase.CreateAsset(deck, deckPath);
            Undo.RecordObject(def, "Create Card Deck Definition");
            def.upgradeCardDeck = deck;
            EditorUtility.SetDirty(def);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            EditorGUIUtility.PingObject(deck);
            EditorUtility.DisplayDialog("Upgrade Card Deck", $"Created {deckPath} and assigned Upgrade Card Deck.", "OK");
        }

        /// <summary>Adds ShipFamilyStatsPreview to each prefab in the upgrade tree if missing; assigns this definition as Ship Family.</summary>
        private static void AddShipFamilyStatsPreviewToUpgradeTreePrefabs(ShipFamilyDefinition def)
        {
            if (def == null || def.upgradeTree == null || def.upgradeTree.Count == 0)
            {
                EditorUtility.DisplayDialog("No Prefabs", "Upgrade tree is empty. Build the upgrade tree first.", "OK");
                return;
            }
            int added = 0;
            int updated = 0;
            foreach (var entry in def.upgradeTree)
            {
                if (entry?.prefab == null) continue;
                string path = AssetDatabase.GetAssetPath(entry.prefab);
                if (string.IsNullOrEmpty(path)) continue;
                GameObject contents = PrefabUtility.LoadPrefabContents(path);
                if (contents == null) continue;
                try
                {
                    var preview = contents.GetComponent<ShipFamilyStatsPreview>();
                    if (preview == null)
                    {
                        preview = contents.AddComponent<ShipFamilyStatsPreview>();
                        added++;
                    }
                    else
                        updated++;
                    var so = new SerializedObject(preview);
                    so.FindProperty("shipFamily").objectReferenceValue = def;
                    so.ApplyModifiedPropertiesWithoutUndo();
                    PrefabUtility.SaveAsPrefabAsset(contents, path);
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(contents);
                }
            }
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            EditorUtility.DisplayDialog("Done", $"Added ShipFamilyStatsPreview to {added} prefab(s), updated Ship Family on {updated} existing. All upgrade tree prefabs now use this definition for summed stats.", "OK");
        }

        private static void ScanFolderAndPopulate(ShipFamilyDefinition def)
        {
            string startPath = Path.Combine(Application.dataPath, "Prefabs/Ships/" + def.familyId);
            string folder = EditorUtility.OpenFolderPanel("Select Prefab Folder", startPath, "");
            if (string.IsNullOrEmpty(folder))
                return;

            if (!folder.StartsWith(Application.dataPath, StringComparison.OrdinalIgnoreCase))
            {
                EditorUtility.DisplayDialog("Invalid Folder",
                    "Folder must be inside the project's Assets folder.", "OK");
                return;
            }

            string relativeFolder = "Assets" + folder.Substring(Application.dataPath.Length);

            string familyId = def.familyId != null ? def.familyId.Trim() : string.Empty;
            if (string.IsNullOrEmpty(familyId))
            {
                EditorUtility.DisplayDialog("Missing Family Id",
                    "Please set 'familyId' on the ShipFamilyDefinition before scanning.", "OK");
                return;
            }

            var scan = ScanCanonicalComponents(relativeFolder, familyId);
            if (scan.Count == 0)
            {
                EditorUtility.DisplayDialog("No Components Detected",
                    $"No child transforms with names starting with '{familyId}_' were found in prefabs under:\n{relativeFolder}",
                    "OK");
                return;
            }

            Undo.RecordObject(def, "Auto-Populate Ship Family Components");

            if (def.components == null)
                def.components = new List<ShipFamilyComponentEntry>();
            else
                def.components.Clear();

            var profileSet = ShipFamilyPartCalcProfileSetEditorUtility.FindOrLoadShared();
            if (profileSet != null)
                Undo.RecordObject(profileSet, "Write Name Mapping Base Stats");
            int skippedUnmapped = 0;
            int nameMappingsStamped = 0;
            foreach (var data in scan)
            {
                string componentId = data.canonicalId;
                string type = data.partType;
                int version = data.version;

                // ProfileSet mapping wins for part type / include / VFX / cosmetic role.
                bool contributesStats = true;
                if (profileSet != null && profileSet.TryGetNameMapping(componentId, out var mapping) && mapping != null)
                {
                    if (!mapping.includeInPopulate
                        || string.Equals(mapping.partType, "Ignore", StringComparison.OrdinalIgnoreCase))
                    {
                        skippedUnmapped++;
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(mapping.partType)
                        && !string.Equals(mapping.partType, "Unmapped", StringComparison.OrdinalIgnoreCase))
                        type = ShipFamilyPartTypes.Normalize(mapping.partType.Trim(), componentId);
                    contributesStats = mapping.contributesAbilityStats;
                }
                else if (profileSet != null)
                {
                    contributesStats = profileSet.ContributesAbilityStats(componentId);
                    if (string.IsNullOrEmpty(type) || string.Equals(type, "Unmapped", StringComparison.OrdinalIgnoreCase))
                        type = profileSet.ResolvePartType(componentId);
                }

                // Normalize legacy labels; if still empty, infer from the prefab suffix name.
                if (string.IsNullOrEmpty(type)
                    || string.Equals(type, ShipFamilyPartTypes.Unmapped, StringComparison.OrdinalIgnoreCase))
                    type = ShipFamilyPartTypes.InferFromComponentName(componentId);
                else
                    type = ShipFamilyPartTypes.Normalize(type, componentId);

                List<ShipComponentStatCategory> categories;
                if (!contributesStats)
                    categories = new List<ShipComponentStatCategory>();
                else if (profileSet != null)
                    categories = profileSet.GetAuthoringCategories(componentId);
                else
                    categories = ShipFamilyComponentPartKey.InferDefaultStatCategoriesForPartType(
                        string.IsNullOrEmpty(type) ? componentId : type,
                        componentId);
                if (contributesStats && (categories == null || categories.Count == 0))
                    categories = ShipFamilyComponentPartKey.InferDefaultStatCategories(componentId);

                ShipComponentAbilityStats stats = default;
                if (contributesStats)
                {
                    stats = profileSet != null
                        ? profileSet.SuggestStatsForComponent(componentId, categories)
                        : SuggestStatsForComponent(componentId, type, version, categories);
                    // Stamp the applied block onto this name so it becomes that part's master.
                    if (profileSet != null && profileSet.TryWriteAppliedBaseStats(componentId, stats))
                        nameMappingsStamped++;
                }

                bool enableVfx = false;
                float vfxScale = 1f;
                if (profileSet != null)
                    enableVfx = profileSet.ShouldEnablePropulsionVfx(componentId, out vfxScale);

                var entry = new ShipFamilyComponentEntry
                {
                    componentId = componentId,
                    displayName = DisplayNameFormatting.FormatComponentDisplayName(componentId, familyId),
                    statCategories = categories,
                    stats = stats,
                    enablePropulsionVfx = enableVfx,
                    propulsionVfxScale = vfxScale,
                };
                def.components.Add(entry);
            }

            // [TITAN-ORBIT] Weapons: Cap battery (no Regen). Engines: Cap+Regen power plant.
            ShipPropulsionAggregation.BalanceWeaponEnergyForComponents(def.components);
            ShipPropulsionAggregation.ApplyThrusterTurnSuggestionsForComponents(def.components);
            ShipPropulsionAggregation.BalanceEngineEnergyForComponents(def.components);

            def.EnforceComponentStatCategories();
            def.InvalidateComponentStatsLookup();
            EditorUtility.SetDirty(def);
            if (profileSet != null && nameMappingsStamped > 0)
            {
                profileSet.InvalidateLookups();
                EditorUtility.SetDirty(profileSet);
            }
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            EditorUtility.DisplayDialog(
                "Scan Complete",
                $"Found {scan.Count} unique component(s); wrote {def.components.Count} (skipped {skippedUnmapped} Ignore/unmapped).\n" +
                $"Name mappings newly stamped with those stats: {nameMappingsStamped}.\n" +
                "Stats come from each name mapping (seeded from the Part Profile when that row had none). " +
                "Engines Cap/Regen; weapons Cap-only (extra storage). VFX flags baked per name.",
                "OK");
        }

        /// <summary>
        /// Result of pushing each name mapping's base stats onto a family's component rows.
        /// </summary>
        public struct RecalculateComponentsResult
        {
            public bool success;
            public string error;
            public int profilesUpdated;
            public int updated;
            public int cosmetics;
            public int missingProfile;
            public int nameMappingsStamped;
            public int totalRows;
        }

        /// <summary>
        /// Result of resorting a family's upgrade tree and rewriting power scores.
        /// </summary>
        public struct ResortUpgradeTreeResult
        {
            public bool success;
            public string error;
            public int resortedUnlocked;
            public int lockedCount;
            public int trailingNoPrefab;
        }

        /// <summary>
        /// Result of dropping upgrade-tree hulls that are missing a weapon or propulsion.
        /// </summary>
        public struct PruneUnplayableShipsResult
        {
            public bool success;
            public string error;
            public int removed;
            public int keptWithPrefab;
            /// <summary>Prefab name plus why it was dropped, for the catalog summary.</summary>
            public List<string> removedLabels;
        }

        /// <summary>
        /// Resolves the ProfileSet this family should use for Recalculate:
        /// assigned <see cref="ShipFamilyDefinition.partCalcProfileSet"/>, else the shared Resources asset.
        /// </summary>
        public static ShipFamilyPartCalcProfileSet ResolveProfileSet(ShipFamilyDefinition def)
        {
            if (def != null && def.partCalcProfileSet != null)
                return def.partCalcProfileSet;
            return ShipFamilyPartCalcProfileSetEditorUtility.FindOrLoadShared();
        }

        /// <summary>
        /// Recalculate component stats from profiles, then resort the upgrade tree and rewrite power scores.
        /// Used by the per-family combined button and the catalog batch button.
        /// </summary>
        public static bool RecalculateAndResort(
            ShipFamilyDefinition def,
            ShipFamilyPartCalcProfileSet profileSet = null,
            bool refreshProfiles = true,
            bool showDialog = true,
            bool saveAssets = true)
        {
            RecalculateComponentsResult recalc = RecalculateComponentsFromProfiles(
                def, profileSet, refreshProfiles, showDialog: false, saveAssets: false);
            if (!recalc.success)
            {
                if (showDialog)
                    EditorUtility.DisplayDialog("Recalculate & Resort", recalc.error ?? "Recalculate failed.", "OK");
                return false;
            }

            ResortUpgradeTreeResult resort = ResortUpgradeTreeAndRecalculateStats(
                def, showDialog: false, saveAssets: saveAssets);
            if (!resort.success)
            {
                if (showDialog)
                    EditorUtility.DisplayDialog("Recalculate & Resort", resort.error ?? "Resort failed.", "OK");
                return false;
            }

            if (showDialog)
            {
                EditorUtility.DisplayDialog(
                    "Recalculate & Resort",
                    $"Part profiles refreshed: {recalc.profilesUpdated}.\n" +
                    $"Components with ability stats: {recalc.updated}. Cosmetics zeroed: {recalc.cosmetics}.\n" +
                    $"Name mappings newly stamped with those stats: {recalc.nameMappingsStamped}.\n" +
                    $"Rows without a matching Part Profile: {recalc.missingProfile}.\n" +
                    $"Resorted {resort.resortedUnlocked} unlocked tier(s). " +
                    $"{resort.lockedCount} locked. {resort.trailingNoPrefab} with no prefab appended.",
                    "OK");
            }

            return true;
        }

        /// <summary>
        /// Pushes each name mapping's base stats onto every component row (categories + ability numbers + VFX).
        /// A mapping with no block yet is seeded from its Part Profile and those numbers are stored on the mapping.
        /// <para>
        /// [TITAN-ORBIT] Unlike Scan Folder, this does <b>not</b> run weapon/engine energy rebalance
        /// or thruster-turn overrides — Energy Cap / Regen come from the part's own stat block.
        /// Writes through SerializedObject so the Inspector refreshes.
        /// </para>
        /// </summary>
        public static RecalculateComponentsResult RecalculateComponentsFromProfiles(
            ShipFamilyDefinition def,
            ShipFamilyPartCalcProfileSet profileSet = null,
            bool refreshProfiles = true,
            bool showDialog = true,
            bool saveAssets = true)
        {
            var result = new RecalculateComponentsResult();
            if (def?.components == null || def.components.Count == 0)
            {
                result.error = "No components on this family. Scan a folder first.";
                if (showDialog)
                    EditorUtility.DisplayDialog("Recalculate", result.error, "OK");
                return result;
            }

            if (profileSet == null)
                profileSet = ResolveProfileSet(def);
            if (profileSet == null)
            {
                result.error =
                    "Create Resources/ShipFamilyPartCalcProfileSet first (Open / Create Shared Profile Set).";
                if (showDialog)
                    EditorUtility.DisplayDialog("Missing Profile Set", result.error, "OK");
                return result;
            }

            int profilesUpdated = 0;
            if (refreshProfiles)
            {
                // --- Ensure missing Part Profile rows exist (does not overwrite authored zeros) ---
                Undo.RecordObject(profileSet, "Refresh Part Profiles For Recalculate");
                profilesUpdated = RefreshAllPartProfiles(profileSet);
                profileSet.InvalidateLookups();
                EditorUtility.SetDirty(profileSet);
            }

            Undo.RecordObject(def, "Recalculate Component Stats From Name Mappings");
            Undo.RecordObject(profileSet, "Recalculate Component Stats From Name Mappings");
            int updated = 0;
            int cosmetics = 0;
            int missingProfile = 0;
            int nameMappingsStamped = 0;

            for (int i = 0; i < def.components.Count; i++)
            {
                ShipFamilyComponentEntry old = def.components[i];
                if (old == null || string.IsNullOrWhiteSpace(old.componentId))
                    continue;

                string componentId = old.componentId.Trim();

                // Always re-resolve type / categories from ProfileSet + id (do not keep stale filters).
                string partType = profileSet.ResolvePartType(componentId);
                if (string.IsNullOrEmpty(partType)
                    || string.Equals(partType, ShipFamilyPartTypes.Unmapped, StringComparison.OrdinalIgnoreCase))
                    partType = ShipFamilyPartTypes.InferFromComponentName(componentId);
                else
                    partType = ShipFamilyPartTypes.Normalize(partType, componentId);

                bool hasProfile = profileSet.TryGetProfile(partType, out _);
                if (!hasProfile)
                    missingProfile++;

                List<ShipComponentStatCategory> categories;
                ShipComponentAbilityStats stats;
                string displayName = DisplayNameFormatting.FormatComponentDisplayName(componentId, def.familyId);

                // Cosmetics stay in the family list for mass/scale grouping but get zero ability stats.
                if (!profileSet.ContributesAbilityStats(componentId))
                {
                    categories = new List<ShipComponentStatCategory>();
                    stats = default;
                    cosmetics++;
                }
                else
                {
                    // Categories from every part type on the name mapping (primary plus extras).
                    categories = profileSet.GetAuthoringCategories(componentId);
                    if (categories == null || categories.Count == 0)
                        categories = ShipFamilyComponentPartKey.InferDefaultStatCategoriesForPartType(
                            partType,
                            componentId);

                    stats = profileSet.SuggestStatsForComponent(componentId, categories);
                    if (profileSet.TryWriteAppliedBaseStats(componentId, stats))
                        nameMappingsStamped++;
                    updated++;
                }

                bool enableVfx = profileSet.ShouldEnablePropulsionVfx(componentId, out float scale);

                // [UNITY] Replace the list element so SerializedObject.Update picks up a full rewrite
                // (mutating nested struct fields alone can leave the Inspector showing stale floats).
                def.components[i] = new ShipFamilyComponentEntry
                {
                    componentId = componentId,
                    displayName = displayName,
                    statCategories = categories,
                    stats = stats,
                    bulletPrefabIndex = old.bulletPrefabIndex,
                    menuPreviewSprite = old.menuPreviewSprite,
                    theatricalMenuPreviewSprite = old.theatricalMenuPreviewSprite,
                    teamMenuPreviewSprites = old.teamMenuPreviewSprites,
                    teamTheatricalMenuPreviewSprites = old.teamTheatricalMenuPreviewSprites,
                    enablePropulsionVfx = enableVfx,
                    propulsionVfxScale = scale,
                };
            }

            // [TITAN-ORBIT] Do NOT run BalanceWeaponEnergy / BalanceEngineEnergy / thruster-turn
            // overrides here — those rewrite Cap/Regen from weapons and ignore Engine Part Profile
            // Energy Cap. Scan Folder still runs the balancers; Recalculate = pure ProfileSet push.
            def.EnforceComponentStatCategories();

            // Write every float through SerializedObject so the Inspector cannot keep stale values.
            WriteComponentsStatsViaSerializedObject(def);

            def.InvalidateComponentStatsLookup();
            EditorUtility.SetDirty(def);
            if (nameMappingsStamped > 0)
            {
                profileSet.InvalidateLookups();
                EditorUtility.SetDirty(profileSet);
            }
            if (saveAssets)
                AssetDatabase.SaveAssets();

            result.success = true;
            result.profilesUpdated = profilesUpdated;
            result.updated = updated;
            result.cosmetics = cosmetics;
            result.missingProfile = missingProfile;
            result.nameMappingsStamped = nameMappingsStamped;
            result.totalRows = def.components.Count;

            if (showDialog)
            {
                EditorUtility.DisplayDialog(
                    "Recalculate",
                    $"Part profiles refreshed: {profilesUpdated}.\n" +
                    $"Components with ability stats: {updated}. Cosmetics zeroed: {cosmetics}.\n" +
                    $"Name mappings newly stamped with those stats: {nameMappingsStamped}.\n" +
                    $"Rows without a matching Part Profile (heuristic seed): {missingProfile}.\n" +
                    $"Total rows: {def.components.Count}.\n\n" +
                    "Each name mapping is the master for that part. Energy comes from that block (no weapon-based rebalance).",
                    "OK");
            }

            return result;
        }

        /// <summary>
        /// Copies each component's in-memory stats/categories into a fresh SerializedObject and
        /// ApplyModifiedProperties — required so expanded Inspector rows show the new floats.
        /// </summary>
        static void WriteComponentsStatsViaSerializedObject(ShipFamilyDefinition def)
        {
            if (def?.components == null)
                return;

            var so = new SerializedObject(def);
            so.Update();
            SerializedProperty componentsProp = so.FindProperty("components");
            if (componentsProp == null || !componentsProp.isArray)
                return;

            int n = Mathf.Min(componentsProp.arraySize, def.components.Count);
            for (int i = 0; i < n; i++)
            {
                ShipFamilyComponentEntry entry = def.components[i];
                if (entry == null)
                    continue;

                SerializedProperty element = componentsProp.GetArrayElementAtIndex(i);
                element.FindPropertyRelative("componentId").stringValue = entry.componentId ?? string.Empty;
                element.FindPropertyRelative("displayName").stringValue = entry.displayName ?? string.Empty;
                WriteStatCategoriesProperty(element.FindPropertyRelative("statCategories"), entry.statCategories);
                WriteAbilityStatsProperty(element.FindPropertyRelative("stats"), entry.stats);
                element.FindPropertyRelative("enablePropulsionVfx").boolValue = entry.enablePropulsionVfx;
                element.FindPropertyRelative("propulsionVfxScale").floatValue = entry.propulsionVfxScale;
            }

            so.ApplyModifiedProperties();
        }

        /// <summary>Writes a stat-category list into a SerializedProperty enum array.</summary>
        static void WriteStatCategoriesProperty(
            SerializedProperty categoriesProp,
            List<ShipComponentStatCategory> categories)
        {
            if (categoriesProp == null || !categoriesProp.isArray)
                return;

            if (categories == null)
                categories = new List<ShipComponentStatCategory>();
            categoriesProp.arraySize = categories.Count;
            for (int i = 0; i < categories.Count; i++)
                categoriesProp.GetArrayElementAtIndex(i).enumValueIndex = (int)categories[i];
        }

        /// <summary>Writes every float on <see cref="ShipComponentAbilityStats"/> for Inspector refresh.</summary>
        static void WriteAbilityStatsProperty(SerializedProperty statsProp, ShipComponentAbilityStats s)
        {
            if (statsProp == null)
                return;

            void Set(string name, float value)
            {
                SerializedProperty p = statsProp.FindPropertyRelative(name);
                if (p != null)
                    p.floatValue = value;
            }

            Set("firePower", s.firePower);
            Set("firePowerPerExtraLevel", s.firePowerPerExtraLevel);
            Set("bulletSpeed", s.bulletSpeed);
            Set("bulletSpeedPerExtraLevel", s.bulletSpeedPerExtraLevel);
            Set("bulletRange", s.bulletRange);
            Set("bulletRangePerExtraLevel", s.bulletRangePerExtraLevel);
            Set("fireRate", s.fireRate);
            Set("fireRatePerExtraLevel", s.fireRatePerExtraLevel);
            Set("rammingPower", s.rammingPower);
            Set("rammingPowerPerExtraLevel", s.rammingPowerPerExtraLevel);
            Set("healthCap", s.healthCap);
            Set("healthCapPerExtraLevel", s.healthCapPerExtraLevel);
            Set("healthRegen", s.healthRegen);
            Set("healthRegenPerExtraLevel", s.healthRegenPerExtraLevel);
            Set("energyCap", s.energyCap);
            Set("energyCapPerExtraLevel", s.energyCapPerExtraLevel);
            Set("energyRegen", s.energyRegen);
            Set("energyRegenPerExtraLevel", s.energyRegenPerExtraLevel);
            Set("moveSpeed", s.moveSpeed);
            Set("moveSpeedPerExtraLevel", s.moveSpeedPerExtraLevel);
            Set("accelerationCap", s.accelerationCap);
            Set("accelerationCapPerExtraLevel", s.accelerationCapPerExtraLevel);
            Set("extraSpeedPercent", s.extraSpeedPercent);
            Set("extraSpeedPercentPerExtraLevel", s.extraSpeedPercentPerExtraLevel);
            Set("extraSpeedEnergyDrain", s.extraSpeedEnergyDrain);
            Set("extraSpeedEnergyDrainPerExtraLevel", s.extraSpeedEnergyDrainPerExtraLevel);
            Set("turnSpeed", s.turnSpeed);
            Set("turnSpeedPerExtraLevel", s.turnSpeedPerExtraLevel);
            Set("maxGems", s.maxGems);
            Set("maxGemsPerExtraLevel", s.maxGemsPerExtraLevel);
            Set("tractorBeamDistance", s.tractorBeamDistance);
            Set("tractorBeamDistancePerExtraLevel", s.tractorBeamDistancePerExtraLevel);
            Set("tractorBeamPower", s.tractorBeamPower);
            Set("tractorBeamPowerPerExtraLevel", s.tractorBeamPowerPerExtraLevel);
            Set("maxPeople", s.maxPeople);
            Set("maxPeoplePerExtraLevel", s.maxPeoplePerExtraLevel);
        }

        /// <summary>
        /// Ensures missing Part Profile rows exist and weapons keep fire-rate-per-level flat.
        /// Does not fill *PerLevel zeros — 0 is a valid authored "no extra-level growth" value.
        /// </summary>
        /// <returns>Number of profiles touched.</returns>
        public static int RefreshAllPartProfiles(ShipFamilyPartCalcProfileSet profileSet)
        {
            if (profileSet == null)
                return 0;

            // Additive: create any missing mapped/core profiles without wiping authored numbers.
            profileSet.EnsureProfilesForMappedPartTypes();

            int count = 0;
            if (profileSet.partProfiles == null)
                return 0;

            for (int i = 0; i < profileSet.partProfiles.Count; i++)
            {
                ShipFamilyPartCalcProfile profile = profileSet.partProfiles[i];
                if (profile == null)
                    continue;

                // Weapons keep fireRatePerExtraLevel flat.
                if (ShipFamilyPartTypes.IsWeapon(profile.partType))
                {
                    profile.baseAtVersion1.fireRatePerExtraLevel = 0f;
                    profile.perVersionIncrement.fireRatePerExtraLevel = 0f;
                }

                count++;
            }

            return count;
        }

        /// <summary>First integer in the part suffix (e.g. AstroEagle_Wing_3 → 3, Weapon1 → 1); 1 if none.</summary>
        private static int ExtractFirstVersionNumberFromComponentRest(string rest)
        {
            return ShipFamilyPartCalcProfileSet.ExtractVersion(rest);
        }

        private static void BuildUpgradeTreeFromFolder(ShipFamilyDefinition def)
        {
            string startPath = Path.Combine(Application.dataPath, "Prefabs/Ships/" + def.familyId);
            string folder = EditorUtility.OpenFolderPanel("Select Family Prefab Folder", startPath, "");
            if (string.IsNullOrEmpty(folder))
                return;

            if (!folder.StartsWith(Application.dataPath, StringComparison.OrdinalIgnoreCase))
            {
                EditorUtility.DisplayDialog("Invalid Folder",
                    "Folder must be inside the project's Assets folder.", "OK");
                return;
            }

            string relativeFolder = "Assets" + folder.Substring(Application.dataPath.Length);
            string[] guids = AssetDatabase.FindAssets("t:GameObject", new[] { relativeFolder });
            if (guids == null || guids.Length == 0)
            {
                EditorUtility.DisplayDialog("No Prefabs Found",
                    $"No prefabs found under folder:\n{relativeFolder}", "OK");
                return;
            }

            string familyId = def.familyId != null ? def.familyId.Trim() : string.Empty;
            if (string.IsNullOrEmpty(familyId))
            {
                EditorUtility.DisplayDialog("Missing Family Id",
                    "Please set 'familyId' on the ShipFamilyDefinition before building the upgrade tree.", "OK");
                return;
            }

            // Collect prefab + power score (+ breakdown for inspector)
            var list = new List<(GameObject prefab, float power, ShipFamilyPowerScoreBreakdown breakdown)>();
            var skippedNoFamilyParts = new List<string>();
            foreach (var guid in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path) || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                    continue;

                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null) continue;

                if (!ShipFamilyPowerBarNorm.TryBuildBreakdown(
                        prefab, def, shipLevel: 1, default,
                        out _, out ShipFamilyPowerScoreBreakdown breakdown))
                {
                    skippedNoFamilyParts.Add(prefab.name);
                    continue;
                }
                float power = breakdown.GetUpgradeTreeSortPowerScore();
                list.Add((prefab, power, breakdown));
            }

            if (list.Count == 0)
            {
                EditorUtility.DisplayDialog("No Family Components Detected",
                    $"No child transforms with names starting with '{familyId}_' were found in the prefabs under:\n{relativeFolder}",
                    "OK");
                return;
            }

            // Level placement by total gem cost at that row's ship level, cheapest first.
            var orderedForTree = OrderPrefabsIntoLevelsByGemCost(list, def);

            Undo.RecordObject(def, "Build Ship Family Upgrade Tree");

            if (def.upgradeTree == null)
                def.upgradeTree = new List<ShipFamilyChassisTierEntry>();
            else
                def.upgradeTree.Clear();

            int count = orderedForTree.Count;
            int index = 0;
            int currentLevel = 1;
            int shipsAtCurrentLevel = 1;
            int assignedAtThisLevel = 0;

            for (int i = 0; i < count; i++)
            {
                var (prefab, power, breakdown) = orderedForTree[i];
                if (prefab == null) continue;

                if (assignedAtThisLevel >= shipsAtCurrentLevel)
                {
                    currentLevel++;
                    shipsAtCurrentLevel++;
                    assignedAtThisLevel = 0;
                }

                index++;
                string chassisId = $"{familyId}_{index:00}";

                var entry = new ShipFamilyChassisTierEntry
                {
                    chassisId = chassisId,
                    upgradeTreeShipName = GetUpgradeTreeShipNameFromPrefabName(prefab.name),
                    prefab = prefab,
                    minHomePlanetLevel = currentLevel,
                    componentMass = def.ComputeComponentMassFromPrefab(prefab)
                };
                if (!ShipFamilyPowerBarNorm.TryBuildBreakdown(
                        prefab, def, shipLevel: 1, default,
                        out ShipComponentAbilityStats stats, out _))
                    stats = default;
                AssignTierPowerScores(entry, stats, breakdown);
                def.upgradeTree.Add(entry);
                assignedAtThisLevel++;
            }

            RefreshMaxLevelPowerScores(def, familyId);
            def.RecalculateTotalComponentMass();
            EditorUtility.SetDirty(def);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            string skipNote = skippedNoFamilyParts.Count == 0
                ? string.Empty
                : $"\n\nSkipped {skippedNoFamilyParts.Count} prefab(s) with no matching {familyId}_ catalog parts: "
                  + string.Join(", ", skippedNoFamilyParts);
            EditorUtility.DisplayDialog(
                "Upgrade Tree Built",
                $"Added {def.upgradeTree.Count} chassis from {relativeFolder}.{skipNote}",
                "OK");
        }

        /// <summary>
        /// Drops upgrade-tree hulls that cannot fight or fly, using one rule for every family.
        /// A prefab stays when it has a weapon and either an engine or a thruster.
        /// Thruster-only hulls stay. Tiers with no prefab stay for the resort pass.
        /// Locked tiers are removed too, so a broken hull cannot remain purchasable.
        /// </summary>
        public static PruneUnplayableShipsResult RemoveUpgradeTreeShipsMissingKeyComponents(
            ShipFamilyDefinition def,
            ShipFamilyPartCalcProfileSet profileSet,
            bool saveAssets = false)
        {
            var result = new PruneUnplayableShipsResult
            {
                removedLabels = new List<string>()
            };

            if (def == null)
            {
                result.error = "Ship family definition is missing.";
                return result;
            }

            string familyId = def.familyId != null ? def.familyId.Trim() : string.Empty;
            if (string.IsNullOrEmpty(familyId))
            {
                result.error = "Please set 'familyId' on the ShipFamilyDefinition before pruning the upgrade tree.";
                return result;
            }

            if (def.upgradeTree == null || def.upgradeTree.Count == 0)
            {
                result.success = true;
                return result;
            }

            if (profileSet == null)
                profileSet = ResolveProfileSet(def);

            var kept = new List<ShipFamilyChassisTierEntry>(def.upgradeTree.Count);
            int removed = 0;

            for (int i = 0; i < def.upgradeTree.Count; i++)
            {
                ShipFamilyChassisTierEntry tier = def.upgradeTree[i];
                if (tier == null || tier.prefab == null)
                {
                    kept.Add(tier);
                    continue;
                }

                if (TryGetMissingKeyComponents(tier.prefab, familyId, profileSet, out string reason))
                {
                    removed++;
                    string shipName = !string.IsNullOrWhiteSpace(tier.prefab.name)
                        ? tier.prefab.name
                        : tier.chassisId;
                    result.removedLabels.Add($"{shipName} — {reason}");
                    continue;
                }

                kept.Add(tier);
                result.keptWithPrefab++;
            }

            result.success = true;
            result.removed = removed;
            if (removed == 0)
                return result;

            Undo.RecordObject(def, "Remove Unplayable Upgrade Tree Ships");
            def.upgradeTree = kept;
            def.RecalculateTotalComponentMass();
            EditorUtility.SetDirty(def);
            if (saveAssets)
            {
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
            }

            ShipFamilyPowerBarNorm.InvalidateCache();
            return result;
        }

        /// <summary>
        /// True when <paramref name="prefab"/> is missing a weapon, or missing both an engine and a thruster.
        /// Profile Set name mappings win; otherwise the part name is used (Weapon, Missile, Engine, Thruster, Exhaust).
        /// Parts marked Ignore do not count. Hidden original-part stash copies do not count.
        /// </summary>
        static bool TryGetMissingKeyComponents(
            GameObject prefab,
            string familyId,
            ShipFamilyPartCalcProfileSet profileSet,
            out string reason)
        {
            reason = null;
            bool hasWeapon = false;
            bool hasEngine = false;
            bool hasThruster = false;

            if (prefab != null)
            {
                Transform[] transforms = prefab.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < transforms.Length; i++)
                {
                    Transform t = transforms[i];
                    if (t == null || t == prefab.transform)
                        continue;
                    if (IsUnderOriginalPartsStash(t))
                        continue;

                    string componentId = ShipFamilyDefinition.NormalizeComponentId(t.name);
                    if (string.IsNullOrWhiteSpace(componentId))
                        continue;
                    if (!componentId.StartsWith(familyId + "_", StringComparison.OrdinalIgnoreCase))
                        continue;
                    // Covers, plates, and holders are not a gun or an engine.
                    if (ShipFamilyPartCalcProfileSet.IsCosmeticPartName(componentId))
                        continue;
                    if (IsIgnoredPart(profileSet, componentId))
                        continue;

                    string partType = profileSet != null
                        ? profileSet.ResolvePartType(componentId)
                        : ShipComponentAbilityStats.ResolvePartTypeForSuggestedStats(componentId);
                    partType = ShipFamilyPartTypes.Normalize(partType, componentId);

                    if (ShipFamilyPartTypes.IsWeapon(partType)
                        || ShipComponentAbilityStatsMath.IsWeaponComponent(componentId))
                        hasWeapon = true;
                    if (ShipFamilyPartTypes.IsEngineProfile(partType)
                        || ShipFamilyPartTypes.IsEngineLikeName(componentId))
                        hasEngine = true;
                    if (ShipFamilyPartTypes.IsThrusterProfile(partType)
                        || ShipFamilyPartTypes.IsThrusterLikeName(componentId))
                        hasThruster = true;

                    if (hasWeapon && (hasEngine || hasThruster))
                        return false;
                }
            }

            bool missingWeapon = !hasWeapon;
            bool missingPropulsion = !hasEngine && !hasThruster;
            if (!missingWeapon && !missingPropulsion)
                return false;

            if (missingWeapon && missingPropulsion)
                reason = "no weapon, no engine or thruster";
            else if (missingWeapon)
                reason = "no weapon";
            else
                reason = "no engine or thruster";
            return true;
        }

        static bool IsIgnoredPart(ShipFamilyPartCalcProfileSet profileSet, string componentId)
        {
            if (profileSet == null
                || !profileSet.TryGetNameMapping(componentId, out ShipFamilyPartNameMapping mapping)
                || mapping == null
                || string.IsNullOrWhiteSpace(mapping.partType))
                return false;

            return string.Equals(
                mapping.partType.Trim(),
                ShipFamilyPartTypes.Ignore,
                StringComparison.OrdinalIgnoreCase);
        }

        static bool IsUnderOriginalPartsStash(Transform t)
        {
            Transform walk = t;
            while (walk != null)
            {
                if (walk.name == ShipFamilyPartMatch.OriginalStashName
                    || walk.name.StartsWith(ShipFamilyPartMatch.OriginalStashName, StringComparison.Ordinal))
                    return true;
                walk = walk.parent;
            }

            return false;
        }

        /// <summary>
        /// Reorders unlocked upgrade-tree entries using the same rules as <see cref="BuildUpgradeTreeFromFolder"/>.
        /// Locked entries stay at their current list index; power scores are still refreshed for all tiers with prefabs.
        /// </summary>
        public static ResortUpgradeTreeResult ResortUpgradeTreeAndRecalculateStats(
            ShipFamilyDefinition def,
            bool showDialog = true,
            bool saveAssets = true)
        {
            var result = new ResortUpgradeTreeResult();
            if (def == null)
            {
                result.error = "Ship family definition is missing.";
                return result;
            }

            string familyId = def.familyId != null ? def.familyId.Trim() : string.Empty;
            if (string.IsNullOrEmpty(familyId))
            {
                result.error = "Please set 'familyId' on the ShipFamilyDefinition before resorting the upgrade tree.";
                if (showDialog)
                    EditorUtility.DisplayDialog("Missing Family Id", result.error, "OK");
                return result;
            }

            if (def.upgradeTree == null || def.upgradeTree.Count == 0)
            {
                result.error = "Upgrade tree is empty. Build the upgrade tree from a folder first.";
                if (showDialog)
                    EditorUtility.DisplayDialog("No Upgrade Tree", result.error, "OK");
                return result;
            }

            int treeCount = def.upgradeTree.Count;
            var unlockedWithPrefab = new List<(ShipFamilyChassisTierEntry entry, float power, ShipFamilyPowerScoreBreakdown breakdown)>();
            var trailingNoPrefab = new List<ShipFamilyChassisTierEntry>();
            int lockedCount = 0;

            for (int i = 0; i < treeCount; i++)
            {
                ShipFamilyChassisTierEntry tier = def.upgradeTree[i];
                if (tier == null)
                    continue;

                if (tier.lockedInUpgradeTree)
                    lockedCount++;

                if (tier.prefab == null)
                {
                    if (!tier.lockedInUpgradeTree)
                        trailingNoPrefab.Add(tier);
                    continue;
                }

                float power = 0f;
                ShipFamilyPowerScoreBreakdown breakdown = default;
                if (ShipFamilyPowerBarNorm.TryBuildBreakdown(
                        tier.prefab, def, shipLevel: 1, default,
                        out _, out breakdown))
                {
                    power = breakdown.GetUpgradeTreeSortPowerScore();
                    tier.powerScoreBreakdown = breakdown;
                }

                tier.componentMass = def.ComputeComponentMassFromPrefab(tier.prefab);

                if (!tier.lockedInUpgradeTree)
                    unlockedWithPrefab.Add((tier, power, breakdown));
            }

            if (unlockedWithPrefab.Count == 0 && lockedCount == 0)
            {
                result.error = "No upgrade-tree entries have a prefab assigned; nothing to resort.";
                if (showDialog)
                    EditorUtility.DisplayDialog("No Prefabs", result.error, "OK");
                return result;
            }

            Undo.RecordObject(def, "Resort Ship Family Upgrade Tree");

            var previousTree = def.upgradeTree;
            var newTree = BuildUpgradeTreeSortedByGemCostAndLevel(
                def, unlockedWithPrefab, trailingNoPrefab);
            if (!UpgradeTreeKeepsLadderSlots(previousTree, newTree, out string ladderError))
            {
                def.upgradeTree = previousTree;
                result.error = ladderError;
                if (showDialog)
                    EditorUtility.DisplayDialog("Resort Upgrade Tree", result.error, "OK");
                return result;
            }

            def.upgradeTree = newTree;
            RefreshMaxLevelPowerScores(def, familyId);
            def.RecalculateTotalComponentMass();

            EditorUtility.SetDirty(def);
            if (saveAssets)
            {
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
            }

            ShipFamilyPowerBarNorm.InvalidateCache();

            result.success = true;
            result.resortedUnlocked = unlockedWithPrefab.Count;
            result.lockedCount = lockedCount;
            result.trailingNoPrefab = trailingNoPrefab.Count;

            if (showDialog)
            {
                EditorUtility.DisplayDialog(
                    "Resort Upgrade Tree",
                    $"Resorted {unlockedWithPrefab.Count} unlocked tier(s) with prefabs. " +
                    $"{lockedCount} locked tier(s) kept at their list index. " +
                    $"{trailingNoPrefab.Count} unlocked entr(y/ies) with no prefab appended at the end.",
                    "OK");
            }

            return result;
        }

        /// <summary>
        /// Rebuilds the upgrade tree so unlocked hulls fill triangular rows by gem cost
        /// at that row's ship level. Locked tiers keep their list index. Trailing
        /// no-prefab rows stay at the end.
        /// <para>
        /// [TITAN-ORBIT] Runtime ladder lookup uses list index
        /// (<c>PlanetShipFamilyConfig.GetLadderLinearIndex</c>), so this rebuild must keep
        /// the same triangular list order: slot 0 is level 1, the next two slots are level 2,
        /// and so on. It does not add, drop, or reorder past that prefix except to keep
        /// locked rows and trailing no-prefab rows in place.
        /// </para>
        /// </summary>
        static List<ShipFamilyChassisTierEntry> BuildUpgradeTreeSortedByGemCostAndLevel(
            ShipFamilyDefinition def,
            List<(ShipFamilyChassisTierEntry entry, float power, ShipFamilyPowerScoreBreakdown breakdown)> unlockedWithPrefab,
            List<ShipFamilyChassisTierEntry> trailingNoPrefab)
        {
            var remaining = new List<(ShipFamilyChassisTierEntry entry, float power, ShipFamilyPowerScoreBreakdown breakdown)>(
                unlockedWithPrefab ?? new List<(ShipFamilyChassisTierEntry entry, float power, ShipFamilyPowerScoreBreakdown breakdown)>());
            var slots = new List<(bool locked, bool isNull, ShipFamilyChassisTierEntry lockedEntry, int level)>();

            int treeCount = def.upgradeTree.Count;
            for (int i = 0; i < treeCount; i++)
            {
                ShipFamilyChassisTierEntry tier = def.upgradeTree[i];
                if (tier == null)
                {
                    slots.Add((false, true, null, 0));
                    continue;
                }

                if (tier.lockedInUpgradeTree)
                {
                    slots.Add((true, false, tier, 0));
                    continue;
                }

                if (tier.prefab != null)
                    slots.Add((false, false, null, 0));
            }

            int currentLevel = 1;
            int shipsAtCurrentLevel = 1;
            int assignedAtThisLevel = 0;
            for (int i = 0; i < slots.Count; i++)
            {
                if (assignedAtThisLevel >= shipsAtCurrentLevel)
                {
                    currentLevel++;
                    shipsAtCurrentLevel++;
                    assignedAtThisLevel = 0;
                }

                var slot = slots[i];
                slot.level = currentLevel;
                slots[i] = slot;
                assignedAtThisLevel++;
            }

            var newTree = new List<ShipFamilyChassisTierEntry>(slots.Count + (trailingNoPrefab != null ? trailingNoPrefab.Count : 0));
            int slotIdx = 0;
            while (slotIdx < slots.Count)
            {
                int level = slots[slotIdx].level;
                int levelStart = slotIdx;
                int unlockedSlots = 0;
                while (slotIdx < slots.Count && slots[slotIdx].level == level)
                {
                    if (!slots[slotIdx].locked && !slots[slotIdx].isNull)
                        unlockedSlots++;
                    slotIdx++;
                }

                int levelForCost = level;
                remaining.Sort((a, b) => CompareHullGemCost(
                    def, a.entry?.prefab, b.entry?.prefab, levelForCost, a.power, b.power,
                    a.entry?.chassisId, b.entry?.chassisId));

                int take = Mathf.Min(unlockedSlots, remaining.Count);
                int takeIdx = 0;
                for (int s = levelStart; s < slotIdx; s++)
                {
                    var slot = slots[s];
                    if (slot.isNull)
                    {
                        newTree.Add(null);
                        continue;
                    }

                    ShipFamilyChassisTierEntry entry;
                    if (slot.locked)
                    {
                        entry = slot.lockedEntry;
                    }
                    else
                    {
                        if (takeIdx >= take)
                            continue;
                        var (sortedEntry, power, breakdown) = remaining[takeIdx++];
                        entry = sortedEntry;
                        entry.powerScore = power;
                        entry.powerScoreBreakdown = breakdown;
                    }

                    if (entry == null)
                        continue;

                    entry.minHomePlanetLevel = level;
                    newTree.Add(entry);
                }

                if (take > 0)
                    remaining.RemoveRange(0, take);
            }

            if (trailingNoPrefab != null)
            {
                for (int i = 0; i < trailingNoPrefab.Count; i++)
                    newTree.Add(trailingNoPrefab[i]);
            }

            return newTree;
        }

        /// <summary>
        /// True when the rebuilt tree still has every original chassis and the same
        /// triangular list length. Runtime reads <c>upgradeTree[ladderIndex]</c>, so a
        /// short or shuffled-length tree would be an out-of-range lookup.
        /// </summary>
        static bool UpgradeTreeKeepsLadderSlots(
            List<ShipFamilyChassisTierEntry> previousTree,
            List<ShipFamilyChassisTierEntry> newTree,
            out string error)
        {
            error = null;
            if (previousTree == null || newTree == null)
            {
                error = "Upgrade tree resort produced an empty tree.";
                return false;
            }

            if (newTree.Count != previousTree.Count)
            {
                error = $"Upgrade tree resort changed length from {previousTree.Count} to {newTree.Count}. Tree left unchanged.";
                return false;
            }

            var before = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var after = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectChassisIds(previousTree, before);
            CollectChassisIds(newTree, after);
            if (!before.SetEquals(after))
            {
                error = "Upgrade tree resort dropped or duplicated a chassis id. Tree left unchanged.";
                return false;
            }

            int expectedLevel = 1;
            int shipsAtLevel = 1;
            int assignedAtLevel = 0;
            for (int i = 0; i < newTree.Count; i++)
            {
                ShipFamilyChassisTierEntry tier = newTree[i];
                if (tier == null || (tier.prefab == null && !tier.lockedInUpgradeTree))
                    continue;

                if (assignedAtLevel >= shipsAtLevel)
                {
                    expectedLevel++;
                    shipsAtLevel++;
                    assignedAtLevel = 0;
                }

                if (tier.minHomePlanetLevel != expectedLevel)
                {
                    error = $"Upgrade tree slot {i} is level {tier.minHomePlanetLevel}, expected {expectedLevel}. Tree left unchanged.";
                    return false;
                }

                assignedAtLevel++;
            }

            return true;
        }

        static void CollectChassisIds(List<ShipFamilyChassisTierEntry> tree, HashSet<string> ids)
        {
            if (tree == null || ids == null)
                return;

            for (int i = 0; i < tree.Count; i++)
            {
                string id = tree[i] != null ? tree[i].chassisId : null;
                if (!string.IsNullOrWhiteSpace(id))
                    ids.Add(id.Trim());
            }
        }

        /// <summary>
        /// Fills triangular rows (1 ship, then 2, then 3…) with the cheapest remaining
        /// hulls priced at that row's ship level. Branch 0 is the cheapest card on the row.
        /// Tie-break: lower power, then name.
        /// </summary>
        static List<(GameObject prefab, float power, ShipFamilyPowerScoreBreakdown breakdown)> OrderPrefabsIntoLevelsByGemCost(
            List<(GameObject prefab, float power, ShipFamilyPowerScoreBreakdown breakdown)> ships,
            ShipFamilyDefinition family)
        {
            var orderedForTree = new List<(GameObject prefab, float power, ShipFamilyPowerScoreBreakdown breakdown)>();
            if (ships == null || ships.Count == 0)
                return orderedForTree;

            var remaining = new List<(GameObject prefab, float power, ShipFamilyPowerScoreBreakdown breakdown)>(ships);
            int chunkSize = 1;
            int level = 1;
            while (remaining.Count > 0)
            {
                int levelForCost = level;
                remaining.Sort((a, b) => CompareHullGemCost(
                    family, a.prefab, b.prefab, levelForCost, a.power, b.power));

                int take = Mathf.Min(chunkSize, remaining.Count);
                for (int i = 0; i < take; i++)
                    orderedForTree.Add(remaining[i]);
                remaining.RemoveRange(0, take);
                chunkSize++;
                level++;
            }

            return orderedForTree;
        }

        /// <summary>
        /// Cheap hulls sort first. Equal prices fall through to lower power, then name,
        /// so a resort does not shuffle identical stickers at random.
        /// </summary>
        static int CompareHullGemCost(
            ShipFamilyDefinition family,
            GameObject prefabA,
            GameObject prefabB,
            int shipLevel,
            float powerA,
            float powerB,
            string nameA = null,
            string nameB = null)
        {
            int costA = StatGemPricing.PriceFamilyPrefab(prefabA, family, shipLevel);
            int costB = StatGemPricing.PriceFamilyPrefab(prefabB, family, shipLevel);
            int cmp = costA.CompareTo(costB);
            if (cmp != 0)
                return cmp;
            cmp = powerA.CompareTo(powerB);
            if (cmp != 0)
                return cmp;
            string idA = nameA ?? prefabA?.name ?? string.Empty;
            string idB = nameB ?? prefabB?.name ?? string.Empty;
            return string.Compare(idA, idB, StringComparison.OrdinalIgnoreCase);
        }

        private static void AssignTierPowerScores(
            ShipFamilyChassisTierEntry entry,
            ShipComponentAbilityStats stats,
            ShipFamilyPowerScoreBreakdown breakdown)
        {
            entry.powerScore = breakdown.GetUpgradeTreeSortPowerScore();
            entry.powerScoreBreakdown = breakdown;
            int maxUpgrades = ShipFamilyPowerScoreBreakdown.GetMaxUpgradeCountForTier(entry.minHomePlanetLevel);
            entry.powerScoreAtMaxLevel = ShipFamilyPowerScoreBreakdown.FromSummedShipStats(
                ShipFamilyPowerScoreBreakdown.ApplyMaxEffectiveLevels(stats, maxUpgrades)).Total;
        }

        private static void RefreshMaxLevelPowerScores(ShipFamilyDefinition def, string familyId)
        {
            if (def?.upgradeTree == null || string.IsNullOrEmpty(familyId)) return;
            for (int i = 0; i < def.upgradeTree.Count; i++)
            {
                ShipFamilyChassisTierEntry tier = def.upgradeTree[i];
                if (tier?.prefab == null) continue;
                int shipLevel = Mathf.Max(1, tier.minHomePlanetLevel);
                ShipAbilityLevelCounts maxed = ShipAbilityLevelCounts.Maxed(shipLevel);
                if (ShipFamilyPowerBarNorm.TryBuildBreakdown(
                        tier.prefab, def, shipLevel, in maxed,
                        out _, out ShipFamilyPowerScoreBreakdown atLevel))
                    tier.powerScoreAtMaxLevel = atLevel.GetUpgradeTreeSortPowerScore();
                // Extra Level at this chassis's tree level with zero ability purchases.
                ShipFamilyPowerBarNorm.BakeAtShipLevel(tier, def);
            }

            ShipFamilyDefinition.InvalidateGlobalMaxUpgradeTreeTurnSpeedCache();
        }

        /// <summary>Scale-adjusted stats for power scoring (loads prefab contents so nested part localScale is included).</summary>
        private static ShipComponentAbilityStats SumStatsForPrefab(GameObject prefab, ShipFamilyDefinition def, string familyId)
        {
            return ShipFamilyUpgradeTreeStatScanner.SumStatsForPrefabAsset(prefab, def, familyId);
        }

        /// <summary>
        /// Orbit Menu name from the prefab root: CamelCase, digits, and underscores
        /// become spaces (SpaceExcalibur_7 → Space Excalibur 7).
        /// </summary>
        private static string GetUpgradeTreeShipNameFromPrefabName(string prefabRootName)
        {
            return DisplayNameFormatting.FormatPrefabShipName(prefabRootName);
        }

        /// <summary>Per-level stat terms are ~25% of the base value (within the 20ΓÇô30% design band).</summary>
        private static float PerLevelFromBase(float baseValue) =>
            baseValue * ShipPropulsionAggregation.PerLevelFractionOfBase;

        /// <summary>People PerLevel from base × 25% — float only (no RoundToInt).</summary>
        private static float PerLevelPeopleFromBase(float maxPeople) =>
            Mathf.Max(0f, PerLevelFromBase(maxPeople));

        private static ShipComponentAbilityStats SuggestStatsForComponent(
            string componentId,
            string type,
            int version,
            IReadOnlyList<ShipComponentStatCategory> categories)
        {
            var merged = new ShipComponentAbilityStats();
            if (categories == null || categories.Count == 0)
                categories = ShipFamilyComponentPartKey.InferDefaultStatCategories(componentId);

            for (int i = 0; i < categories.Count; i++)
            {
                ShipComponentAbilityStats part = SuggestStatsForCategory(componentId, type, version, categories[i]);
                merged = MergeSuggestedStats(merged, part);
            }

            return ShipComponentAbilityStats.KeepOnlyAuthoringFields(merged, categories, componentId);
        }

        private static ShipComponentAbilityStats MergeSuggestedStats(
            ShipComponentAbilityStats target,
            ShipComponentAbilityStats source)
        {
            if (source.firePower != 0f) target.firePower = source.firePower;
            if (source.firePowerPerExtraLevel != 0f) target.firePowerPerExtraLevel = source.firePowerPerExtraLevel;
            if (source.bulletSpeed != 0f) target.bulletSpeed = source.bulletSpeed;
            if (source.bulletSpeedPerExtraLevel != 0f) target.bulletSpeedPerExtraLevel = source.bulletSpeedPerExtraLevel;
            if (source.bulletRange != 0f) target.bulletRange = source.bulletRange;
            if (source.bulletRangePerExtraLevel != 0f) target.bulletRangePerExtraLevel = source.bulletRangePerExtraLevel;
            if (source.fireRate != 0f) target.fireRate = source.fireRate;
            if (source.fireRatePerExtraLevel != 0f) target.fireRatePerExtraLevel = source.fireRatePerExtraLevel;
            if (source.rammingPower != 0f) target.rammingPower = source.rammingPower;
            if (source.rammingPowerPerExtraLevel != 0f) target.rammingPowerPerExtraLevel = source.rammingPowerPerExtraLevel;
            if (source.healthCap != 0f) target.healthCap = source.healthCap;
            if (source.healthCapPerExtraLevel != 0f) target.healthCapPerExtraLevel = source.healthCapPerExtraLevel;
            if (source.healthRegen != 0f) target.healthRegen = source.healthRegen;
            if (source.healthRegenPerExtraLevel != 0f) target.healthRegenPerExtraLevel = source.healthRegenPerExtraLevel;
            if (source.energyCap != 0f) target.energyCap = source.energyCap;
            if (source.energyCapPerExtraLevel != 0f) target.energyCapPerExtraLevel = source.energyCapPerExtraLevel;
            if (source.energyRegen != 0f) target.energyRegen = source.energyRegen;
            if (source.energyRegenPerExtraLevel != 0f) target.energyRegenPerExtraLevel = source.energyRegenPerExtraLevel;
            if (source.moveSpeed != 0f) target.moveSpeed = source.moveSpeed;
            if (source.moveSpeedPerExtraLevel != 0f) target.moveSpeedPerExtraLevel = source.moveSpeedPerExtraLevel;
            if (source.accelerationCap != 0f) target.accelerationCap = source.accelerationCap;
            if (source.accelerationCapPerExtraLevel != 0f) target.accelerationCapPerExtraLevel = source.accelerationCapPerExtraLevel;
            if (source.extraSpeedPercent != 0f) target.extraSpeedPercent = source.extraSpeedPercent;
            if (source.extraSpeedPercentPerExtraLevel != 0f)
                target.extraSpeedPercentPerExtraLevel = source.extraSpeedPercentPerExtraLevel;
            if (source.extraSpeedEnergyDrain != 0f)
                target.extraSpeedEnergyDrain = source.extraSpeedEnergyDrain;
            if (source.extraSpeedEnergyDrainPerExtraLevel != 0f)
                target.extraSpeedEnergyDrainPerExtraLevel = source.extraSpeedEnergyDrainPerExtraLevel;
            if (source.turnSpeed != 0f) target.turnSpeed = source.turnSpeed;
            if (source.turnSpeedPerExtraLevel != 0f) target.turnSpeedPerExtraLevel = source.turnSpeedPerExtraLevel;
            if (source.maxGems != 0f) target.maxGems = source.maxGems;
            if (source.maxGemsPerExtraLevel != 0f) target.maxGemsPerExtraLevel = source.maxGemsPerExtraLevel;
            if (source.tractorBeamDistance != 0f) target.tractorBeamDistance = source.tractorBeamDistance;
            if (source.tractorBeamDistancePerExtraLevel != 0f) target.tractorBeamDistancePerExtraLevel = source.tractorBeamDistancePerExtraLevel;
            if (source.tractorBeamPower != 0f) target.tractorBeamPower = source.tractorBeamPower;
            if (source.tractorBeamPowerPerExtraLevel != 0f) target.tractorBeamPowerPerExtraLevel = source.tractorBeamPowerPerExtraLevel;
            if (source.maxPeople != 0f) target.maxPeople = source.maxPeople;
            if (source.maxPeoplePerExtraLevel != 0f) target.maxPeoplePerExtraLevel = source.maxPeoplePerExtraLevel;
            return target;
        }

        private static ShipComponentAbilityStats SuggestStatsForCategory(
            string componentId,
            string type,
            int version,
            ShipComponentStatCategory category)
        {
            float v = Mathf.Max(1, version);
            var stats = new ShipComponentAbilityStats();

            switch (category)
            {
                case ShipComponentStatCategory.Offense:
                    // Cockpit contributes ramming only. Other offense fields stay on the row at 0.
                    if (string.Equals(type, "Cockpit", StringComparison.OrdinalIgnoreCase))
                    {
                        stats.rammingPower = ShipComponentRammingSuggestions.GetSuggestedRammingPower(version);
                        stats.rammingPowerPerExtraLevel = ShipComponentRammingSuggestions.GetSuggestedRammingPowerPerLevel(version);
                    }
                    else
                    {
                        // Weapons focus on bullet speed. Fire power, range, and rate stay authored too.
                        stats.bulletSpeed = ShipComponentWeaponSuggestions.GetSuggestedBulletSpeed(version);
                        stats.bulletSpeedPerExtraLevel = ShipComponentWeaponSuggestions.GetSuggestedBulletSpeedPerLevel(version);
                        stats.firePower = ShipComponentWeaponSuggestions.GetSuggestedFirePower(version);
                        stats.firePowerPerExtraLevel = ShipComponentWeaponSuggestions.GetSuggestedFirePowerPerLevel(version);
                        stats.bulletRange = ShipComponentWeaponSuggestions.GetSuggestedBulletRange(version);
                        stats.bulletRangePerExtraLevel = ShipComponentWeaponSuggestions.GetSuggestedBulletRangePerLevel(version);
                        stats.fireRate = ShipComponentWeaponSuggestions.FireRate;
                        stats.fireRatePerExtraLevel = ShipComponentWeaponSuggestions.FireRatePerLevel;
                    }
                    break;

                case ShipComponentStatCategory.Health:
                    stats.healthCap = ShipComponentHealthSuggestions.GetSuggestedHealthCap(version);
                    stats.healthRegen = ShipComponentHealthSuggestions.GetSuggestedHealthRegen(version);
                    stats.healthCapPerExtraLevel = ShipComponentHealthSuggestions.GetSuggestedHealthCapPerLevel(version);
                    stats.healthRegenPerExtraLevel = ShipComponentHealthSuggestions.GetSuggestedHealthRegenPerLevel(version);
                    break;

                case ShipComponentStatCategory.Energy:
                    // [TITAN-ORBIT] Weapons: Cap-only battery. Engines: Cap+Regen (BalanceEngineEnergy after Scan).
                    if (ShipFamilyPartTypes.IsWeapon(type)
                        || ShipComponentAbilityStats.IsWeaponComponent(componentId))
                    {
                        // Fresh stats struct — seed Offense fields needed for Cap = firePower × fireRate.
                        // Gun, cannon, and missile components share the one family weapon profile.
                        stats.firePower = ShipComponentWeaponSuggestions.GetSuggestedFirePower(version);
                        stats.fireRate = ShipComponentWeaponSuggestions.FireRate;
                        ShipComponentWeaponSuggestions.ApplyWeaponBatteryCap(ref stats);
                        // Do not leave Offense fields on the Energy-only fragment.
                        stats.firePower = 0f;
                        stats.fireRate = 0f;
                        break;
                    }

                    if (ShipFamilyPartTypes.IsEngineLikeName(componentId)
                        || string.Equals(type, "Engine", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(type, ShipFamilyPartTypes.Engine, StringComparison.OrdinalIgnoreCase))
                    {
                        // Placeholder until BalanceEngineEnergyForComponents runs (fleet-aware split).
                        stats.energyCap = 20f * v;
                        stats.energyRegen = 2.5f * v;
                        stats.energyCapPerExtraLevel = PerLevelFromBase(stats.energyCap);
                        stats.energyRegenPerExtraLevel = PerLevelFromBase(stats.energyRegen);
                    }
                    break;

                case ShipComponentStatCategory.Movement:
                    // [TITAN-ORBIT] Tail/Fin = turn package; thrusters = move/accel + Fin-scale turn;
                    // engines = move/accel only (Energy category owns Cap/Regen).
                    if (string.Equals(type, "Tail", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(type, "Fin", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(type, ShipFamilyPartTypes.Tail, StringComparison.OrdinalIgnoreCase))
                    {
                        stats.turnSpeed = ShipComponentTurnSpeedSuggestions.GetSuggestedTurnSpeed(version);
                        stats.turnSpeedPerExtraLevel = ShipComponentTurnSpeedSuggestions.GetSuggestedTurnSpeedPerLevel(stats.turnSpeed);
                    }
                    else if (ShipFamilyPartTypes.IsThrusterLikeName(componentId)
                        || string.Equals(type, "Thruster", StringComparison.OrdinalIgnoreCase))
                    {
                        stats.moveSpeed = ShipPropulsionAggregation.GetSuggestedPropulsionMoveSpeed(version);
                        stats.accelerationCap = ShipPropulsionAggregation.GetSuggestedPropulsionAccelerationCap(version);
                        stats.moveSpeedPerExtraLevel = ShipPropulsionAggregation.GetSuggestedPropulsionMoveSpeedPerLevel(version);
                        stats.accelerationCapPerExtraLevel = ShipPropulsionAggregation.GetSuggestedPropulsionAccelerationCapPerLevel(version);
                        // Fin-scale turn so Tail + thruster stacks without exploding the turn budget.
                        stats.turnSpeed = ShipComponentTurnSpeedSuggestions.GetSuggestedFinTurnSpeed(version);
                        stats.turnSpeedPerExtraLevel = ShipComponentTurnSpeedSuggestions.GetSuggestedTurnSpeedPerLevel(stats.turnSpeed);
                    }
                    else if (string.Equals(type, "Engine", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(type, ShipFamilyPartTypes.Engine, StringComparison.OrdinalIgnoreCase)
                        || ShipFamilyPartTypes.IsEngineLikeName(componentId))
                    {
                        stats.moveSpeed = ShipPropulsionAggregation.GetSuggestedPropulsionMoveSpeed(version);
                        stats.accelerationCap = ShipPropulsionAggregation.GetSuggestedPropulsionAccelerationCap(version);
                        stats.moveSpeedPerExtraLevel = ShipPropulsionAggregation.GetSuggestedPropulsionMoveSpeedPerLevel(version);
                        stats.accelerationCapPerExtraLevel = ShipPropulsionAggregation.GetSuggestedPropulsionAccelerationCapPerLevel(version);
                        // [TITAN-ORBIT] OD drain PerExtraLevel uses the same fraction as moveSpeed (Move Speed HUD).
                        stats.extraSpeedPercent = ShipFamilyOverdriveAbility.DefaultExtraSpeedPercent;
                        stats.extraSpeedEnergyDrain = ShipFamilyOverdriveAbility.DefaultExtraSpeedEnergyDrain;
                        stats.extraSpeedPercentPerExtraLevel = 0f;
                        stats.extraSpeedEnergyDrainPerExtraLevel =
                            stats.extraSpeedEnergyDrain * ShipPropulsionAggregation.PropulsionPerLevelFractionOfBase;
                    }
                    else
                    {
                        stats.moveSpeed = ShipPropulsionAggregation.GetSuggestedPropulsionMoveSpeed(version);
                        stats.accelerationCap = ShipPropulsionAggregation.GetSuggestedPropulsionAccelerationCap(version);
                        stats.moveSpeedPerExtraLevel = ShipPropulsionAggregation.GetSuggestedPropulsionMoveSpeedPerLevel(version);
                        stats.accelerationCapPerExtraLevel = ShipPropulsionAggregation.GetSuggestedPropulsionAccelerationCapPerLevel(version);
                    }
                    break;

                case ShipComponentStatCategory.Capacity:
                    stats.maxGems = 8f * v;
                    stats.maxPeople = ShipComponentPeopleCapacitySuggestions.GetSuggestedPeopleCapacity(version);
                    stats.maxGemsPerExtraLevel = PerLevelFromBase(stats.maxGems);
                    stats.maxPeoplePerExtraLevel = ShipComponentPeopleCapacitySuggestions.GetSuggestedPeopleCapacityPerLevel(version);
                    if (string.Equals(type, "Wing", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(type, "Arm", StringComparison.OrdinalIgnoreCase))
                    {
                        stats.tractorBeamDistance = ShipComponentTractorBeamSuggestions.GetSuggestedTractorDistance(version);
                        stats.tractorBeamPower = ShipComponentTractorBeamSuggestions.GetSuggestedTractorPower(version);
                        stats.tractorBeamDistancePerExtraLevel = ShipComponentTractorBeamSuggestions.GetSuggestedTractorDistancePerLevel(version);
                        stats.tractorBeamPowerPerExtraLevel = ShipComponentTractorBeamSuggestions.GetSuggestedTractorPowerPerLevel(version);
                    }
                    break;
            }

            return stats;
        }

        private static void ExportCanonicalComponentInventory(ShipFamilyDefinition def)
        {
            if (def == null) return;
            string folder = EditorUtility.OpenFolderPanel("Select Prefab Folder", Application.dataPath, "");
            if (string.IsNullOrEmpty(folder)) return;
            if (!folder.StartsWith(Application.dataPath, StringComparison.OrdinalIgnoreCase))
            {
                EditorUtility.DisplayDialog("Invalid Folder", "Folder must be inside the project's Assets folder.", "OK");
                return;
            }
            string familyId = string.IsNullOrWhiteSpace(def.familyId) ? string.Empty : def.familyId.Trim();
            if (string.IsNullOrEmpty(familyId))
            {
                EditorUtility.DisplayDialog("Missing Family Id", "Please set familyId before exporting inventory.", "OK");
                return;
            }

            string relativeFolder = "Assets" + folder.Substring(Application.dataPath.Length);
            var scan = ScanCanonicalComponents(relativeFolder, familyId);
            if (scan.Count == 0)
            {
                EditorUtility.DisplayDialog("No Components", "No matching family components found in selected folder.", "OK");
                return;
            }

            string assetPath = AssetDatabase.GetAssetPath(def);
            string dir = string.IsNullOrEmpty(assetPath) ? "Assets" : Path.GetDirectoryName(assetPath)?.Replace('\\', '/') ?? "Assets";
            string file = AssetDatabase.GenerateUniqueAssetPath($"{dir}/{def.familyId}_ComponentInventory.csv");
            var sb = new StringBuilder();
            sb.AppendLine("CanonicalId,PartType,Version,StatCategories,Aliases");
            for (int i = 0; i < scan.Count; i++)
            {
                var d = scan[i];
                string aliases = string.Join("|", d.aliases);
                var categories = ShipFamilyComponentPartKey.InferDefaultStatCategories(d.canonicalId);
                string categoryList = string.Join("|", categories);
                sb.AppendLine($"{EscapeCsv(d.canonicalId)},{EscapeCsv(d.partType)},{d.version},{EscapeCsv(categoryList)},{EscapeCsv(aliases)}");
            }
            File.WriteAllText(file, sb.ToString(), Encoding.UTF8);
            AssetDatabase.ImportAsset(file);
            AssetDatabase.Refresh();
            var obj = AssetDatabase.LoadAssetAtPath<TextAsset>(file);
            if (obj != null) EditorGUIUtility.PingObject(obj);
            EditorUtility.DisplayDialog("Inventory Exported", $"Wrote canonical component inventory:\n{file}", "OK");
        }

        private static string EscapeCsv(string s)
        {
            if (s == null) return "\"\"";
            string t = s.Replace("\"", "\"\"");
            return $"\"{t}\"";
        }

        private static List<CanonicalComponentScanData> ScanCanonicalComponents(string relativeFolder, string familyId)
        {
            string[] guids = AssetDatabase.FindAssets("t:GameObject", new[] { relativeFolder });
            var map = new Dictionary<string, CanonicalComponentScanData>(StringComparer.OrdinalIgnoreCase);
            foreach (string guid in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path) || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                    continue;

                GameObject root = PrefabUtility.LoadPrefabContents(path);
                if (root == null)
                    continue;

                try
                {
                    CollectComponentsFromPrefabHierarchy(root, root.transform, familyId, map);
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(root);
                }
            }
            var list = new List<CanonicalComponentScanData>(map.Values);
            list.Sort((a, b) => string.Compare(a.canonicalId, b.canonicalId, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        private static void CollectComponentsFromPrefabHierarchy(
            GameObject prefabRoot,
            Transform rootTransform,
            string familyId,
            Dictionary<string, CanonicalComponentScanData> map)
        {
            string rootShipSuffix = ShipFamilyPrefabComponentNameUtility.ExtractFamilySuffix(
                rootTransform != null ? rootTransform.name : prefabRoot.name, familyId);

            var transforms = prefabRoot.GetComponentsInChildren<Transform>(true);
            foreach (var t in transforms)
            {
                if (t == null || t == rootTransform) continue;

                // Prefab asset name — never Unity "Name (1)" instance duplicates.
                if (!ShipFamilyPrefabComponentNameUtility.TryResolveComponentRest(
                        t, familyId, out string rest))
                    continue;

                if (!string.IsNullOrEmpty(rootShipSuffix)
                    && string.Equals(rest, rootShipSuffix, StringComparison.OrdinalIgnoreCase))
                    continue;

                string canonicalId = ShipFamilyDefinition.ComposeFamilyPrefixedComponentId(familyId, rest);
                if (string.IsNullOrWhiteSpace(canonicalId)) continue;

                string type = ShipComponentAbilityStats.ResolvePartTypeForSuggestedStats(canonicalId);
                int version = ExtractFirstVersionNumberFromComponentRest(canonicalId);
                if (!map.TryGetValue(canonicalId, out CanonicalComponentScanData data))
                {
                    data = new CanonicalComponentScanData(canonicalId, type, version);
                    map[canonicalId] = data;
                }
                data.aliases.Add(rest);
            }
        }

        private sealed class CanonicalComponentScanData
        {
            public string canonicalId;
            public string partType;
            public int version;
            public HashSet<string> aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public CanonicalComponentScanData(string canonicalId, string partType, int version)
            {
                this.canonicalId = canonicalId;
                this.partType = partType;
                this.version = version;
            }
        }

        private static void AutoDetectTeamMaterialsFromUpgradeTree(ShipFamilyDefinition def)
        {
            if (def == null || def.upgradeTree == null || def.upgradeTree.Count == 0)
            {
                EditorUtility.DisplayDialog("No Upgrade Tree", "Upgrade tree is empty. Build the upgrade tree first.", "OK");
                return;
            }

            // Team order and color keyword mapping are kept explicit and deterministic.
            var teamSpecs = new[]
            {
                new TeamMaterialSpec(TeamManager.Team.TeamA, "Red",    new[] { "red", "teama", "team_a", "team a" }),
                new TeamMaterialSpec(TeamManager.Team.TeamB, "Blue",   new[] { "blue", "teamb", "team_b", "team b" }),
                new TeamMaterialSpec(TeamManager.Team.TeamC, "Green",  new[] { "green", "teamc", "team_c", "team c" }),
                new TeamMaterialSpec(TeamManager.Team.TeamD, "Orange", new[] { "orange", "teamd", "team_d", "team d" }),
                new TeamMaterialSpec(TeamManager.Team.TeamE, "Purple", new[] { "purple", "violet", "teame", "team_e", "team e" }),
            };

            var detectedByTeam = new Dictionary<TeamManager.Team, Material>();
            var detectedLocationByTeam = new Dictionary<TeamManager.Team, string>();
            var seenMaterialPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int scannedPrefabs = 0;
            int scannedSlots = 0;

            foreach (var entry in def.upgradeTree)
            {
                if (entry?.prefab == null)
                    continue;

                string prefabPath = AssetDatabase.GetAssetPath(entry.prefab);
                if (string.IsNullOrEmpty(prefabPath))
                    continue;

                GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
                if (root == null)
                    continue;

                scannedPrefabs++;
                try
                {
                    Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
                    foreach (Renderer renderer in renderers)
                    {
                        if (renderer == null) continue;
                        if (renderer is ParticleSystemRenderer) continue;

                        Material[] mats = renderer.sharedMaterials;
                        if (mats == null || mats.Length == 0) continue;

                        for (int slot = 0; slot < mats.Length; slot++)
                        {
                            Material mat = mats[slot];
                            if (mat == null) continue;
                            scannedSlots++;

                            string matPath = AssetDatabase.GetAssetPath(mat);
                            string uniqueKey = string.IsNullOrEmpty(matPath) ? mat.name : matPath;
                            if (seenMaterialPaths.Contains(uniqueKey))
                                continue;
                            seenMaterialPaths.Add(uniqueKey);

                            string token = BuildMaterialSearchToken(mat, matPath);
                            if (string.IsNullOrEmpty(token))
                                continue;

                            for (int i = 0; i < teamSpecs.Length; i++)
                            {
                                TeamMaterialSpec spec = teamSpecs[i];
                                if (detectedByTeam.ContainsKey(spec.team))
                                    continue;
                                if (!ContainsAnyKeyword(token, spec.keywords))
                                    continue;

                                detectedByTeam[spec.team] = mat;
                                detectedLocationByTeam[spec.team] = $"{entry.prefab.name}/{GetTransformPath(renderer.transform, root.transform)} [slot {slot}]";
                            }
                        }
                    }
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(root);
                }
            }

            Undo.RecordObject(def, "Auto-Detect Team Materials From Upgrade Tree");
            def.teamMaterials ??= new List<ShipFamilyTeamMaterialSet>();
            def.teamMaterials.Clear();

            for (int i = 0; i < teamSpecs.Length; i++)
            {
                TeamMaterialSpec spec = teamSpecs[i];
                var set = new ShipFamilyTeamMaterialSet
                {
                    // [TITAN-ORBIT] Auto-detect uses TeamManager.Team keywords; material sets store TeamId.
                    team = TeamManager.ToTeamId(spec.team),
                    variantName = spec.variantName,
                    materials = new List<Material>()
                };

                if (detectedByTeam.TryGetValue(spec.team, out Material found) && found != null)
                    set.materials.Add(found);

                def.teamMaterials.Add(set);
            }

            EditorUtility.SetDirty(def);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            var report = new StringBuilder();
            report.AppendLine($"Scanned {scannedPrefabs} upgrade-tree prefab(s), {scannedSlots} material slot(s).");
            report.AppendLine("Team material assignment:");
            for (int i = 0; i < teamSpecs.Length; i++)
            {
                TeamMaterialSpec spec = teamSpecs[i];
                if (detectedByTeam.TryGetValue(spec.team, out Material found) && found != null)
                {
                    string location = detectedLocationByTeam.TryGetValue(spec.team, out string loc) ? loc : "(location unknown)";
                    report.AppendLine($"- {spec.team} ({spec.variantName}): {found.name} @ {location}");
                }
                else
                {
                    report.AppendLine($"- {spec.team} ({spec.variantName}): no material name match found");
                }
            }

            EditorUtility.DisplayDialog("Auto-Detect Team Materials", report.ToString(), "OK");
        }

        private static string BuildMaterialSearchToken(Material material, string assetPath)
        {
            if (material == null)
                return string.Empty;

            string matName = material.name ?? string.Empty;
            string fileName = string.IsNullOrEmpty(assetPath) ? string.Empty : Path.GetFileNameWithoutExtension(assetPath);
            return (matName + " " + fileName).ToLowerInvariant();
        }

        private static bool ContainsAnyKeyword(string text, IReadOnlyList<string> keywords)
        {
            if (string.IsNullOrEmpty(text) || keywords == null)
                return false;
            for (int i = 0; i < keywords.Count; i++)
            {
                string k = keywords[i];
                if (string.IsNullOrEmpty(k)) continue;
                if (text.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static string GetTransformPath(Transform current, Transform root)
        {
            if (current == null)
                return "(null)";
            if (root == null || current == root)
                return current.name;

            var names = new Stack<string>();
            Transform t = current;
            while (t != null && t != root)
            {
                names.Push(t.name);
                t = t.parent;
            }

            if (t == root)
                names.Push(root.name);

            return string.Join("/", names);
        }

        /// <summary>Reset cockpit rammingPower fields to current low suggestions (version-aware).</summary>
        public static int RebalanceRammingStatsOnDefinition(ShipFamilyDefinition def, bool interactive)
        {
            if (def == null || def.components == null) return 0;

            int updated = 0;
            Undo.RecordObject(def, "Rebalance Ramming Stats");

            for (int i = 0; i < def.components.Count; i++)
            {
                var entry = def.components[i];
                if (entry == null) continue;
                string type = ShipComponentAbilityStats.ResolvePartTypeForSuggestedStats(entry.componentId);
                if (!string.Equals(type, "Cockpit", StringComparison.OrdinalIgnoreCase)) continue;
                if (entry.stats.rammingPower == 0f && entry.stats.rammingPowerPerExtraLevel == 0f)
                    continue;

                int version = ExtractFirstVersionNumberFromComponentRest(entry.componentId);
                float power = ShipComponentRammingSuggestions.GetSuggestedRammingPower(version);
                float perLevel = ShipComponentRammingSuggestions.GetSuggestedRammingPowerPerLevel(version);

                if (!Mathf.Approximately(entry.stats.rammingPower, power)
                    || !Mathf.Approximately(entry.stats.rammingPowerPerExtraLevel, perLevel))
                {
                    entry.stats.rammingPower = power;
                    entry.stats.rammingPowerPerExtraLevel = perLevel;
                    updated++;
                }
            }

            if (updated > 0)
            {
                EditorUtility.SetDirty(def);
                ShipFamilyStatsPreviewLiveRefresh.OnShipFamilyDefinitionSerializedChanged(def);
            }

            if (interactive)
            {
                EditorUtility.DisplayDialog(
                    "Rebalance Ramming",
                    updated > 0
                        ? $"Updated ramming stats on {updated} cockpit component(s) in '{def.name}'."
                        : $"No cockpit ramming stats needed changes on '{def.name}'.",
                    "OK");
            }

            return updated;
        }

        [MenuItem("Titan Orbit/Ships/Rebalance Ramming On All Ship Families")]
        private static void RebalanceRammingOnAllShipFamilies()
        {
            string[] guids = AssetDatabase.FindAssets("t:ShipFamilyDefinition");
            int families = 0;
            int totalUpdated = 0;
            foreach (string guid in guids)
            {
                var def = AssetDatabase.LoadAssetAtPath<ShipFamilyDefinition>(AssetDatabase.GUIDToAssetPath(guid));
                if (def == null) continue;
                int n = RebalanceRammingStatsOnDefinition(def, interactive: false);
                if (n > 0)
                {
                    families++;
                    totalUpdated += n;
                }
            }

            AssetDatabase.SaveAssets();
            EditorUtility.DisplayDialog(
                "Rebalance Ramming",
                totalUpdated > 0
                    ? $"Updated {totalUpdated} cockpit entries across {families} ShipFamilyDefinition asset(s)."
                    : "All ship families already use current ramming suggestions (no changes).",
                "OK");
        }

        [MenuItem("Titan Orbit/Card Decks")]
        private static void OpenCardDecksWindow()
        {
            ShipFamilyCardDeckEditorWindow.Open();
        }

        [MenuItem("Titan Orbit/Card Decks/Redo All Families")]
        private static void RedoAllFamilyCardDecks()
        {
            UniqueCardDeckGenerator.RedoAllFromMenu();
        }

        [MenuItem("Titan Orbit/Store Items/Generate Theatrical Menu Previews")]
        private static void GenerateStoreItemPreviews()
        {
            StoreItemMenuPreviewGenerator.GenerateFromMenu();
        }

        private readonly struct TeamMaterialSpec
        {
            public readonly TeamManager.Team team;
            public readonly string variantName;
            public readonly string[] keywords;

            public TeamMaterialSpec(TeamManager.Team team, string variantName, string[] keywords)
            {
                this.team = team;
                this.variantName = variantName;
                this.keywords = keywords;
            }
        }
    }
}

