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
    /// Custom inspector for ShipFamilyDefinition. The Ship List at the top shows every ship in the
    /// folder and which ones players can buy (<see cref="ShipFamilyShipListInspectorUI"/>).
    /// The Components list is a copy of the family's part stats, filled by <see cref="ShipFamilyPartUpdater"/>.
    /// </summary>
    [CustomEditor(typeof(ShipFamilyDefinition))]
    public class ShipFamilyDefinitionEditor : UnityEditor.Editor
    {
        private ReorderableList _componentsList;
        private ReorderableList _upgradeTreeList;
        private ShipFamilyShipListInspectorUI _shipListUI;

        private void OnEnable()
        {
            // Sync first: serializedObject copies the asset, so it must see the synced list.
            var def = target as ShipFamilyDefinition;
            ShipFamilyShipListUtility.SyncShipList(def);
            serializedObject.Update();
            _shipListUI = new ShipFamilyShipListInspectorUI(def);
            EditorApplication.projectChanged += OnProjectChanged;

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

        private void OnDisable()
        {
            EditorApplication.projectChanged -= OnProjectChanged;
        }

        /// <summary>[UNITY] Runs when prefabs are saved, added, or deleted, so the Ship List stays right.</summary>
        private void OnProjectChanged()
        {
            ShipFamilyShipListUtility.SyncShipList(target as ShipFamilyDefinition);
            _shipListUI?.Invalidate();
            Repaint();
        }

        /// <summary>
        /// Says where ship mass comes from and links the asset. Mass has no per-family setting:
        /// one table turns every ship's stats into mass.
        /// </summary>
        private static void DrawMassSummary(ShipFamilyDefinition def)
        {
            if (def == null)
                return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Ship Mass (from stats)", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Every stat point adds a little mass. The rates are in the Stat Mass Rates asset and " +
                "apply to all ships, Titans included. Part scale does not change mass. " +
                "To see one ship's hull mass, open its prefab and look at Ship Family Stats Preview.",
                MessageType.None);

            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.ObjectField(
                    "Stat Mass Rates", StatMassRates.Load(), typeof(StatMassRates), false);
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
            EditorGUILayout.LabelField("Part Stats", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Each part's type and stats are on the Parts tab of the Ship Families screen. " +
                "The Components list above is a copy of them.",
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
                            "Resources/ShipFamilyPartCalcProfileSet is missing.",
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

            if (GUILayout.Button("Open This Family's Parts"))
                ShipFamilyBalanceRankCatalogEditor.OpenParts(def != null ? def.familyId : null);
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
            ShipFamilyUpgradeTreeEntryInspectorUI.Draw(
                rect, element, label, target as ShipFamilyDefinition, _shipListUI?.GetTreeWarning(index));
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
                // The Ship List has its own section at the top.
                if (prop.name == "m_Script" || prop.name == "shipList")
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
                EditorGUILayout.PropertyField(prop, true);
            }
        }

        public override void OnInspectorGUI()
        {
            var def = target as ShipFamilyDefinition;

            // Drawn before Update() because it edits the asset directly. Update() then picks that up.
            if (def != null && !string.IsNullOrWhiteSpace(def.familyId))
                _shipListUI?.Draw();
            serializedObject.Update();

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
            EditorGUILayout.LabelField("Update This Family", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Finds new, renamed, and deleted part prefabs, copies each part's stats into the Components list, " +
                "and sorts the upgrade tree by price. Part stats are edited on the Parts tab of the Ship Families " +
                "screen. Its Update Everything button does this for every family.",
                MessageType.Info);

            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(def.familyId)))
            {
                if (GUILayout.Button("Update Parts, Stats, And Upgrade Tree", GUILayout.Height(28)))
                {
                    // Flush pending edits, then wait until drawing is done, because this changes the asset.
                    serializedObject.ApplyModifiedProperties();
                    ShipFamilyDefinition defCapture = def;
                    EditorApplication.delayCall += () =>
                    {
                        if (defCapture != null)
                            ShipFamilyPartUpdater.UpdateWithDialogs(new List<ShipFamilyDefinition> { defCapture });
                    };
                    GUIUtility.ExitGUI();
                }

                if (GUILayout.Button("Export Canonical Component Inventory (CSV)"))
                {
                    ExportCanonicalComponentInventory(def);
                }

                if (GUILayout.Button("Resort Upgrade Tree & Recalculate Power Scores"))
                {
                    ResortUpgradeTreeAndRecalculateStats(def);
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
                "(cheapest unlock earlier). Within each level, branch 0 is the cheapest hull at that level. " +
                "Cost is prefab scale, then base + Per Extra at that ship level, then the family bonuses, then Stat Gem Rates. " +
                "Update Everything uses this same order. " +
                "Locked tiers keep their list index.",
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
        /// Pushes each name mapping's base stats onto every component row (categories + ability numbers + VFX).
        /// A mapping with no block yet is seeded from its Part Profile and those numbers are stored on the mapping.
        /// <para>
        /// [TITAN-ORBIT] This does <b>not</b> run weapon/engine energy rebalance or thruster-turn
        /// overrides — Energy Cap / Regen come from the part's own stat block.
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
                result.error = "No components on this family. Press Update Parts first.";
                if (showDialog)
                    EditorUtility.DisplayDialog("Recalculate", result.error, "OK");
                return result;
            }

            if (profileSet == null)
                profileSet = ResolveProfileSet(def);
            if (profileSet == null)
            {
                result.error =
                    "Resources/ShipFamilyPartCalcProfileSet is missing.";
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

                ShipFamilyComponentEntry next = BuildComponentEntry(old, profileSet, def.familyId);
                if (!profileSet.TryGetProfile(profileSet.ResolveAuthoringPartType(next.componentId), out _))
                    missingProfile++;
                if (!profileSet.ContributesAbilityStats(next.componentId))
                {
                    cosmetics++;
                }
                else
                {
                    if (profileSet.TryWriteAppliedBaseStats(next.componentId, next.stats))
                        nameMappingsStamped++;
                    updated++;
                }

                // [UNITY] Replace the list element so SerializedObject.Update picks up a full rewrite
                // (mutating nested struct fields alone can leave the Inspector showing stale floats).
                def.components[i] = next;
            }

            // [TITAN-ORBIT] Do NOT run BalanceWeaponEnergy / BalanceEngineEnergy / thruster-turn
            // overrides here — those rewrite Cap/Regen from weapons and ignore Engine Part Profile
            // Energy Cap. Recalculate = pure ProfileSet push.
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
        /// The Components row a part should have right now: type, categories, stats, and VFX from its
        /// name mapping, plus the pictures and bullet choice already on <paramref name="old"/>.
        /// </summary>
        internal static ShipFamilyComponentEntry BuildComponentEntry(
            ShipFamilyComponentEntry old, ShipFamilyPartCalcProfileSet profileSet, string familyId)
        {
            string componentId = old.componentId.Trim();
            // Covers and plates stay on the list for grouping, with no categories and no stats.
            List<ShipComponentStatCategory> categories = profileSet.GetAuthoringCategories(componentId);
            bool enableVfx = profileSet.ShouldEnablePropulsionVfx(componentId, out float scale);
            return new ShipFamilyComponentEntry
            {
                componentId = componentId,
                displayName = DisplayNameFormatting.FormatComponentDisplayName(componentId, familyId),
                statCategories = categories,
                stats = profileSet.SuggestStatsForComponent(componentId, categories),
                bulletPrefabIndex = old.bulletPrefabIndex,
                menuPreviewSprite = old.menuPreviewSprite,
                theatricalMenuPreviewSprite = old.theatricalMenuPreviewSprite,
                teamMenuPreviewSprites = old.teamMenuPreviewSprites,
                teamTheatricalMenuPreviewSprites = old.teamTheatricalMenuPreviewSprites,
                enablePropulsionVfx = enableVfx,
                propulsionVfxScale = scale,
            };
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

        /// <summary>
        /// Drops upgrade-tree hulls that cannot fight or fly, using one rule for every family
        /// (<see cref="ShipFamilyShipAudit.CanBeUsed"/>). They stay visible in the Ship List.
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

                ShipFamilyShipAudit audit = ShipFamilyShipAuditor.Audit(tier.prefab, def, profileSet);
                if (!audit.CanBeUsed)
                {
                    removed++;
                    string shipName = !string.IsNullOrWhiteSpace(tier.prefab.name)
                        ? tier.prefab.name
                        : tier.chassisId;
                    result.removedLabels.Add($"{shipName} — {audit.CutReason}");
                    continue;
                }

                kept.Add(tier);
                result.keptWithPrefab++;
            }

            result.success = true;
            result.removed = removed;
            if (removed == 0)
                return result;

            // Copy ids and names to the Ship List first, so a cut ship gets them back once it is fixed.
            ShipFamilyShipListUtility.SyncShipList(def);
            Undo.RecordObject(def, "Remove Unplayable Upgrade Tree Ships");
            def.upgradeTree = kept;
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
        /// Reorders unlocked upgrade-tree entries using the same rules as <see cref="ShipFamilyShipListUtility.BuildUpgradeTree"/>.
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
                result.error = "The upgrade tree is empty. Build it from the Ship List first.";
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

                if (!ShipFamilyPowerBarNorm.TryBuildBreakdown(
                        tier.prefab, def, shipLevel: 1, default,
                        out _, out ShipFamilyPowerScoreBreakdown breakdown))
                    continue;
                float power = breakdown.GetUpgradeTreeSortPowerScore();
                tier.powerScoreBreakdown = breakdown;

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

            List<(ShipFamilyChassisTierEntry entry, float power, ShipFamilyPowerScoreBreakdown breakdown)> orderedUnlocked =
                OrderUpgradeTreeEntriesByGemCost(unlockedWithPrefab, def);

            Undo.RecordObject(def, "Resort Ship Family Upgrade Tree");

            var newTree = new List<ShipFamilyChassisTierEntry>(treeCount + trailingNoPrefab.Count);
            int unlockedIdx = 0;
            int currentLevel = 1;
            int shipsAtCurrentLevel = 1;
            int assignedAtThisLevel = 0;

            for (int i = 0; i < treeCount; i++)
            {
                ShipFamilyChassisTierEntry tier = def.upgradeTree[i];
                if (tier == null)
                {
                    newTree.Add(null);
                    continue;
                }

                ShipFamilyChassisTierEntry entry;
                if (tier.lockedInUpgradeTree)
                {
                    entry = tier;
                }
                else if (tier.prefab != null)
                {
                    if (unlockedIdx >= orderedUnlocked.Count)
                        continue;
                    var (sortedEntry, power, breakdown) = orderedUnlocked[unlockedIdx++];
                    entry = sortedEntry;
                    entry.powerScore = power;
                    entry.powerScoreBreakdown = breakdown;
                }
                else
                {
                    continue;
                }

                if (assignedAtThisLevel >= shipsAtCurrentLevel)
                {
                    currentLevel++;
                    shipsAtCurrentLevel++;
                    assignedAtThisLevel = 0;
                }

                entry.minHomePlanetLevel = currentLevel;
                newTree.Add(entry);
                assignedAtThisLevel++;
            }

            for (int i = 0; i < trailingNoPrefab.Count; i++)
                newTree.Add(trailingNoPrefab[i]);

            def.upgradeTree = newTree;
            RefreshMaxLevelPowerScores(def, familyId);

            EditorUtility.SetDirty(def);
            if (saveAssets)
            {
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
            }

            ShipFamilyPowerBarNorm.InvalidateCache();

            result.success = true;
            result.resortedUnlocked = orderedUnlocked.Count;
            result.lockedCount = lockedCount;
            result.trailingNoPrefab = trailingNoPrefab.Count;

            if (showDialog)
            {
                EditorUtility.DisplayDialog(
                    "Resort Upgrade Tree",
                    $"Resorted {orderedUnlocked.Count} unlocked tier(s) with prefabs. " +
                    $"{lockedCount} locked tier(s) kept at their list index. " +
                    $"{trailingNoPrefab.Count} unlocked entr(y/ies) with no prefab appended at the end.",
                    "OK");
            }

            return result;
        }

        /// <summary>
        /// Cheapest total gem cost into the early triangular rows (1 ship, then 2, then 3…).
        /// Within a row, branch 0 is the cheapest hull at that row's ship level, so the
        /// price on the card and the left-to-right order match. Tie-break: lower power, then name.
        /// </summary>
        private static List<(ShipFamilyChassisTierEntry entry, float power, ShipFamilyPowerScoreBreakdown breakdown)> OrderUpgradeTreeEntriesByGemCost(
            List<(ShipFamilyChassisTierEntry entry, float power, ShipFamilyPowerScoreBreakdown breakdown)> withPrefab,
            ShipFamilyDefinition family)
        {
            if (withPrefab == null || withPrefab.Count == 0)
                return new List<(ShipFamilyChassisTierEntry entry, float power, ShipFamilyPowerScoreBreakdown breakdown)>();

            // Level 1 cost, including each child's prefab scale, decides which band a hull
            // belongs to. Extra Level at the destination row then orders the cards the player sees.
            withPrefab.Sort((a, b) => CompareHullGemCost(
                family, a.entry?.prefab, b.entry?.prefab, 1, a.power, b.power,
                a.entry?.chassisId, b.entry?.chassisId));

            var orderedForTree = new List<(ShipFamilyChassisTierEntry entry, float power, ShipFamilyPowerScoreBreakdown breakdown)>();
            int listIdx = 0;
            int chunkSize = 1;
            int level = 1;
            while (listIdx < withPrefab.Count)
            {
                var chunk = new List<(ShipFamilyChassisTierEntry entry, float power, ShipFamilyPowerScoreBreakdown breakdown)>();
                for (int c = 0; c < chunkSize && listIdx < withPrefab.Count; c++)
                    chunk.Add(withPrefab[listIdx++]);

                int levelForCost = level;
                chunk.Sort((a, b) => CompareHullGemCost(
                    family, a.entry?.prefab, b.entry?.prefab, levelForCost, a.power, b.power,
                    a.entry?.chassisId, b.entry?.chassisId));

                orderedForTree.AddRange(chunk);
                chunkSize++;
                level++;
            }

            return orderedForTree;
        }

        /// <summary>
        /// Cheap hulls sort first. Equal prices fall through to lower power, then name,
        /// so a resort does not shuffle identical stickers at random.
        /// </summary>
        internal static int CompareHullGemCost(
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

