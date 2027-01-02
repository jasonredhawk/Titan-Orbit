#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// [EDITOR] The Ship Families screen, drawn as the inspector of
    /// <see cref="ShipFamilyBalanceRankCatalog"/>. Everything about ship families is here:
    /// <list type="bullet">
    /// <item>Ships: which ones players can buy, which are cut and why, and which are too strong or weak.
    /// The checkbox on each row excludes a ship from the game (<see cref="ShipFamilyShipChoice"/>).</item>
    /// <item>Parts: every part's type and stats (<see cref="ShipFamilyPartsInspectorUI"/>, and
    /// <see cref="TitanPartsInspectorUI"/> for Titans).</item>
    /// <item>Part Types: starting stats for each type of part, and the settings all Titans share.</item>
    /// </list>
    /// Each family tab also has a switch that takes the whole family out of the game.
    /// Update Everything carries a change through all of it (<see cref="ShipFamilyPartUpdater"/>).
    /// <para>
    /// [TITAN-ORBIT] The data stays in separate files on purpose. The game loads the part stats from
    /// Resources, and this worksheet points to every ship prefab, so one shared file would pull
    /// hundreds of unused ships into the build.
    /// </para>
    /// <para>
    /// When you save a prefab and come back here, the family you are looking at is checked again
    /// by itself. Verdicts and wording come from <see cref="ShipFamilyBalanceReport"/>.
    /// </para>
    /// </summary>
    [CustomEditor(typeof(ShipFamilyBalanceRankCatalog))]
    public class ShipFamilyBalanceRankCatalogEditor : UnityEditor.Editor
    {
        /// <summary>Tab id for "every family at once".</summary>
        const string AllTab = "";

        /// <summary>The three pages of the screen.</summary>
        enum View
        {
            Ships,
            Parts,
            PartTypes,
        }

        static readonly string[] ViewTitles = { "Ships", "Parts", "Part Types" };

        const string StatePrefix = "TitanOrbit.ShipBalance.";
        const float RowHeight = 20f;
        const float MaxTableHeight = 460f;

        /// <summary>Which ships the table shows. Buttons above the table switch it.</summary>
        enum Filter
        {
            All,
            NeedsFixing,
            Cut,
            TooStrong,
            TooWeak,
            InGame,
            NotUsed,
            SolidModel,
            Excluded,
        }

        /// <summary>Table columns, left to right. Clicking a header sorts by it.</summary>
        enum Column
        {
            Ship,
            Level,
            Guns,
            Engines,
            Thrusters,
            Cockpits,
            Damage,
            Health,
            Speed,
            Power,
            Status,
        }

        static readonly string[] ColumnTitles =
        {
            "Ship", "Level", "Guns", "Eng", "Thr", "Cpit", "Damage", "Health", "Speed", "Power", "Status",
        };

        static readonly string[] ColumnTips =
        {
            "Ship name", "Level in the upgrade tree. ~ means a guess from its price.",
            "Weapon parts that do damage", "Engine parts", "Thruster parts", "Cockpit parts",
            "Damage compared with a typical ship of the same level",
            "Health compared with a typical ship of the same level",
            "Move speed compared with a typical ship of the same level",
            "Damage and health together, compared with a typical ship of the same level",
            "Most important thing to know about this ship",
        };

        /// <summary>Fixed widths. 0 means the column shares the space that is left.</summary>
        static readonly float[] ColumnWidths = { 0f, 42f, 38f, 32f, 32f, 34f, 54f, 50f, 48f, 48f, 0f };

        /// <summary>Space for the checkbox, left of the first column.</summary>
        const float CheckboxWidth = 34f;

        /// <summary>Below this width, only the columns that say what is wrong are shown.</summary>
        const float NarrowTableWidth = 640f;

        /// <summary>Below this inspector width, the family buttons go on top of each other.</summary>
        const float NarrowButtonsWidth = 560f;

        static readonly Color Red = new Color(0.93f, 0.33f, 0.31f);
        static readonly Color Orange = new Color(0.95f, 0.61f, 0.22f);
        static readonly Color Blue = new Color(0.38f, 0.63f, 0.97f);
        static readonly Color Green = new Color(0.36f, 0.76f, 0.43f);
        static readonly Color Grey = new Color(0.55f, 0.55f, 0.58f);

        // --- View state (kept while the Editor is open) ---
        View _view = View.Ships;
        string _partSearch = string.Empty;
        string _tab = AllTab;
        Filter _filter = Filter.All;
        Column _sort = Column.Status;
        bool _descending;
        string _search = string.Empty;
        string _selected = string.Empty;
        Vector2 _scroll;
        float _tabWidth;

        // --- Worked out from the rows ---
        List<ShipFamilyDefinition> _families = new List<ShipFamilyDefinition>();
        List<ShipBalanceEntry> _entries = new List<ShipBalanceEntry>();
        readonly List<ShipBalanceEntry> _shown = new List<ShipBalanceEntry>();
        readonly List<string> _changedFamilies = new List<string>();
        ShipFamilyUpdateReport _report;
        List<string> _reportLines = new List<string>();
        ShipFamilyPartsInspectorUI _parts;
        TitanPartsInspectorUI _titanParts;

        GUIStyle _cell;
        GUIStyle _cellCentered;
        GUIStyle _wrapped;
        GUIStyle _tabStyle;

        ShipFamilyBalanceRankCatalog Catalog => (ShipFamilyBalanceRankCatalog)target;

        /// <summary>Restores the last view and checks the open family for saved changes.</summary>
        void OnEnable()
        {
            _view = (View)SessionState.GetInt(StatePrefix + "View", (int)View.Ships);
            _partSearch = SessionState.GetString(StatePrefix + "PartSearch", string.Empty);
            _tab = SessionState.GetString(StatePrefix + "Tab", AllTab);
            _filter = (Filter)SessionState.GetInt(StatePrefix + "Filter", (int)Filter.All);
            _sort = (Column)SessionState.GetInt(StatePrefix + "Sort", (int)Column.Status);
            _descending = SessionState.GetBool(StatePrefix + "Descending", false);
            _search = SessionState.GetString(StatePrefix + "Search", string.Empty);
            _selected = SessionState.GetString(StatePrefix + "Selected", string.Empty);

            _families = ShipFamilyBalanceRankBuilder.FindFamilies();
            CheckParts(null);
            CheckOpenFamilyForChanges();
            ShipFamilyShipChoice.Sync(Catalog);
            Rebuild();
            EditorApplication.projectChanged += OnProjectChanged;
            Undo.undoRedoPerformed += OnUndoRedo;
        }

        void OnDisable()
        {
            EditorApplication.projectChanged -= OnProjectChanged;
            Undo.undoRedoPerformed -= OnUndoRedo;
        }

        /// <summary>[UNITY] Runs when prefabs are saved, added, or deleted while this is open.</summary>
        void OnProjectChanged()
        {
            CheckParts(null);
            CheckOpenFamilyForChanges();
            ShipFamilyShipChoice.Sync(Catalog);
            RebuildInPlace();
        }

        /// <summary>Ctrl+Z puts the choice back on its asset, so read it from there again.</summary>
        void OnUndoRedo()
        {
            ShipFamilyShipChoice.Sync(Catalog);
            ShipFamilyShipChoice.SaveTitans(Catalog);
            ShipFamilyShipChoice.SaveFamilies();
            CheckParts(_report);
            RebuildInPlace();
        }

        void SaveViewState()
        {
            SessionState.SetInt(StatePrefix + "View", (int)_view);
            SessionState.SetString(StatePrefix + "PartSearch", _partSearch);
            SessionState.SetString(StatePrefix + "Tab", _tab);
            SessionState.SetInt(StatePrefix + "Filter", (int)_filter);
            SessionState.SetInt(StatePrefix + "Sort", (int)_sort);
            SessionState.SetBool(StatePrefix + "Descending", _descending);
            SessionState.SetString(StatePrefix + "Search", _search);
            SessionState.SetString(StatePrefix + "Selected", _selected);
        }

        public override void OnInspectorGUI()
        {
            EnsureStyles();
            DrawHeaderBox();
            EditorGUILayout.Space(6);

            EditorGUI.BeginChangeCheck();
            _view = (View)GUILayout.Toolbar((int)_view, ViewTitles, GUILayout.Height(26f));
            if (EditorGUI.EndChangeCheck())
                SaveViewState();
            EditorGUILayout.Space(6);

            if (_view == View.PartTypes)
            {
                DrawPartTypes();
                return;
            }

            DrawTabs();
            EditorGUILayout.Space(6);
            if (_view == View.Parts)
            {
                DrawParts();
                return;
            }

            DrawSummary();
            DrawFilters();
            DrawExcludeButtons();
            DrawTable();
            DrawSelectedShip();
            DrawBalanceLimits();
        }

        /// <summary>Parts of the open family, or of the Titans, which keep their own list.</summary>
        void DrawParts()
        {
            if (IsPartListMissing())
                return;

            EditorGUI.BeginChangeCheck();
            _partSearch = EditorGUILayout.TextField("Search", _partSearch);
            if (EditorGUI.EndChangeCheck())
                SaveViewState();
            if (OnTitans
                    ? _titanParts.DrawParts(_partSearch, _report?.titans)
                    : _parts.DrawParts(_tab, _partSearch, _report))
                CheckParts(_report);
        }

        /// <summary>All families share one list of part types. Titans have another.</summary>
        void DrawPartTypes()
        {
            bool titans = GUILayout.Toolbar(OnTitans ? 1 : 0, new[] { "Family Ships", "Titans" }) == 1;
            if (titans != OnTitans)
                OpenTab(titans ? ShipFamilyBalanceRankBuilder.TitanFamilyId : AllTab);
            EditorGUILayout.Space(4);
            if (!IsPartListMissing() && (OnTitans ? _titanParts.DrawPartTypes() : _parts.DrawPartTypes()))
                CheckParts(_report);
        }

        bool OnTitans => _tab == ShipFamilyBalanceRankBuilder.TitanFamilyId;

        bool IsPartListMissing()
        {
            if (OnTitans ? _titanParts != null : _parts != null)
                return false;
            EditorGUILayout.HelpBox(
                $"Resources/{(OnTitans ? MegaShipCatalog.ResourcesPath : "ShipFamilyPartCalcProfileSet")} is missing, "
                + "so there are no part stats.", MessageType.Info);
            return true;
        }

        // --- Header ---------------------------------------------------------------------------

        void DrawHeaderBox()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("Ship Families", EditorStyles.boldLabel);
                DrawPendingChanges();

                int work = _report != null ? _report.WorkCount : 0;
                if (GUILayout.Button(
                        work > 0 ? $"Update Everything ({work})" : "Update Everything", GUILayout.Height(34)))
                {
                    // [UNITY] Runs after drawing, because it changes the assets being drawn.
                    EditorApplication.delayCall += () =>
                    {
                        if (!ShipFamilyPartUpdater.UpdateWithDialogs(_families, _titanParts?.Catalog) || this == null)
                            return;
                        OnProjectChanged();
                        Rebuild();
                    };
                }

                string when = string.IsNullOrEmpty(Catalog.lastRefreshedLocal) ? "never" : Catalog.lastRefreshedLocal;
                EditorGUILayout.LabelField($"Ships last checked: {when}   ({Catalog.lastRefreshRowCount} ships)");
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Check All Ships", GUILayout.Height(24)))
                    {
                        ShipFamilyBalanceRankBuilder.RefreshSnapshot(Catalog);
                        CheckOpenFamilyForChanges();
                        Rebuild();
                        GUIUtility.ExitGUI();
                    }

                    if (GUILayout.Button("Open In Big Window", GUILayout.Height(24), GUILayout.Width(140)))
                        EditorUtility.OpenPropertyEditor(target);
                }
            }
        }

        /// <summary>What Update Everything would do right now, so nothing has to be remembered.</summary>
        void DrawPendingChanges()
        {
            if (_report == null)
                return;
            for (int i = 0; i < _report.problems.Count; i++)
                EditorGUILayout.HelpBox(_report.problems[i], MessageType.Error);

            if (_reportLines.Count == 0)
            {
                EditorGUILayout.LabelField("Parts, ships, families, and Titans are all in step.");
                return;
            }

            const int shown = 8;
            string text = string.Join("\n", _reportLines.GetRange(0, Mathf.Min(shown, _reportLines.Count)));
            if (_reportLines.Count > shown)
                text += $"\nand {_reportLines.Count - shown} more";
            EditorGUILayout.HelpBox(text + "\nPress Update Everything to carry this through.", MessageType.Warning);
        }

        /// <summary>How far from typical a ship may be before it counts as too strong or too weak.</summary>
        void DrawBalanceLimits()
        {
            EditorGUILayout.Space(4);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                serializedObject.Update();
                EditorGUI.BeginChangeCheck();
                EditorGUILayout.PropertyField(serializedObject.FindProperty("tooStrongAt"));
                EditorGUILayout.PropertyField(serializedObject.FindProperty("tooWeakAt"));
                if (EditorGUI.EndChangeCheck())
                {
                    serializedObject.ApplyModifiedProperties();
                    Rebuild();
                }
            }
        }

        // --- Family tabs ----------------------------------------------------------------------

        /// <summary>One button per family, each with how much of its tree is filled and what is broken.</summary>
        void DrawTabs()
        {
            float width = EditorGUIUtility.currentViewWidth - 34f;
            int perRow = Mathf.Max(2, Mathf.FloorToInt(width / 132f));
            _tabWidth = Mathf.Floor(width / perRow) - 3f;
            int drawn = 0;
            EditorGUILayout.BeginHorizontal();
            DrawTab(AllTab, "All Families", ref drawn, perRow);
            for (int i = 0; i < _families.Count; i++)
                DrawTab(_families[i].familyId, FamilyName(_families[i].familyId), ref drawn, perRow);
            DrawTab(ShipFamilyBalanceRankBuilder.TitanFamilyId, "Titans", ref drawn, perRow);
            EditorGUILayout.EndHorizontal();
        }

        void DrawTab(string id, string label, ref int drawn, int perRow)
        {
            if (drawn > 0 && drawn % perRow == 0)
            {
                EditorGUILayout.EndHorizontal();
                EditorGUILayout.BeginHorizontal();
            }

            drawn++;
            CountTab(id, out int inGame, out int toFix, out int total);
            bool isFamily = id != AllTab && id != ShipFamilyBalanceRankBuilder.TitanFamilyId;
            string count = isFamily
                ? $"{inGame}/{ShipFamilyShipListUtility.TreeSlotCount} slots"
                : $"{inGame} in game";
            bool excluded = isFamily && ShipFamilyShipChoice.IsFamilyExcluded(FindFamily(id));
            string text = label + "\n" + (excluded ? "excluded"
                : total == 0 ? "not checked yet" : $"{count}, {toFix} to fix");

            bool selected = _tab == id;
            Rect rect = GUILayoutUtility.GetRect(
                new GUIContent(text), _tabStyle, GUILayout.Height(36f), GUILayout.Width(_tabWidth));
            if (GUI.Toggle(rect, selected, text, _tabStyle) && !selected)
                OpenTab(id);

            // Thin status stripe: red when nobody can buy this family, orange when ships need work.
            Color stripe = total == 0 || excluded ? Grey : inGame == 0 ? Red : toFix > 0 ? Orange : Green;
            EditorGUI.DrawRect(new Rect(rect.x + 1f, rect.y + 3f, 3f, rect.height - 6f), stripe);
        }

        void OpenTab(string id)
        {
            _tab = id;
            _scroll = Vector2.zero;
            _selected = string.Empty;
            CheckOpenFamilyForChanges();
            Rebuild();
        }

        void CountTab(string id, out int inGame, out int toFix, out int total)
        {
            inGame = toFix = total = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (!IsInTab(_entries[i], id))
                    continue;
                total++;
                if (_entries[i].row.status == ShipFamilyShipStatus.InGame)
                    inGame++;
                if (_entries[i].NeedsFixing)
                    toFix++;
            }
        }

        /// <summary>
        /// "All Families" leaves out Titans and excluded families, so its numbers are about ships
        /// players can meet. An excluded family still shows its ships on its own tab.
        /// </summary>
        static bool IsInTab(ShipBalanceEntry entry, string tab)
        {
            bool titan = entry.row.familyId == ShipFamilyBalanceRankBuilder.TitanFamilyId;
            return tab == AllTab ? !titan && !entry.familyLeftOut : entry.row.familyId == tab;
        }

        // --- Summary of the open tab ----------------------------------------------------------

        void DrawSummary()
        {
            ShipFamilyDefinition family = FindFamily(_tab);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                string title = _tab == AllTab ? "All Families"
                    : family != null ? FamilyName(_tab) : "Titans";
                EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
                if (family != null)
                    DrawFamilySwitch(family);

                int total = 0, inGame = 0, cut = 0, solid = 0, notUsed = 0, excluded = 0, leaving = 0;
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (!IsInTab(_entries[i], _tab))
                        continue;
                    total++;
                    if (_entries[i].row.leaveOut)
                        excluded++;
                    if (ShipFamilyShipChoice.IsWaitingToLeave(_entries[i].row))
                        leaving++;
                    switch (_entries[i].row.status)
                    {
                        case ShipFamilyShipStatus.InGame: inGame++; break;
                        case ShipFamilyShipStatus.MissingParts: cut++; break;
                        case ShipFamilyShipStatus.OnePieceModel: solid++; break;
                        case ShipFamilyShipStatus.LeftOut: break;
                        default: notUsed++; break;
                    }
                }

                EditorGUILayout.LabelField(
                    $"{total} ships: {inGame} in the game, {excluded} excluded by you, {cut} cut for missing parts"
                    + (_tab == ShipFamilyBalanceRankBuilder.TitanFamilyId
                        ? "."
                        : $", {solid} solid models, {notUsed} usable but not in the tree.")
                    + (leaving > 0
                        ? $" {leaving} of the excluded ships are still in the tree. Press Update Everything to take them out."
                        : string.Empty), _wrapped);

                if (family != null)
                    DrawFamilyWarnings(family, inGame);
                else if (_tab == ShipFamilyBalanceRankBuilder.TitanFamilyId)
                    DrawTitanWarning(inGame);
                else
                    DrawExcludedFamilies();
                if (_changedFamilies.Count > 0)
                {
                    EditorGUILayout.HelpBox(
                        "Changed since the last check: " + string.Join(", ", _changedFamilies)
                        + ". Press Check All Ships to update them.",
                        MessageType.Warning);
                }

                // Side by side when there is room, else on top of each other.
                bool stacked = EditorGUIUtility.currentViewWidth < NarrowButtonsWidth;
                using (stacked ? (GUI.Scope)new EditorGUILayout.VerticalScope() : new EditorGUILayout.HorizontalScope())
                {
                    if (family != null)
                        DrawFamilyButtons(family, stacked);
                    else if (_tab == AllTab)
                        DrawAllFamiliesButtons();
                    else if (_titanParts != null && GUILayout.Button("Make All Titan Pictures"))
                        EditorApplication.delayCall += () =>
                            MegaShipMenuPreviewGenerator.GenerateTheatricalForCatalog(_titanParts.Catalog);
                }
            }
        }

        /// <summary>
        /// Turns the whole family on or off. The game reads this itself, so unlike the checkboxes of
        /// single ships it needs no Update Everything.
        /// </summary>
        void DrawFamilySwitch(ShipFamilyDefinition family)
        {
            bool excluded = ShipFamilyShipChoice.IsFamilyExcluded(family);
            string mustStay = ShipFamilyShipChoice.WhyFamilyMustStay(family);
            using (new EditorGUI.DisabledScope(mustStay != null))
            {
                bool use = EditorGUILayout.ToggleLeft("Use this family in the game", !excluded);
                if (use == excluded)
                {
                    ShipFamilyShipChoice.SetFamily(family, !use);
                    RebuildInPlace();
                    GUIUtility.ExitGUI();
                }
            }

            if (mustStay != null)
                EditorGUILayout.LabelField(mustStay, _wrapped);
            else if (excluded)
            {
                EditorGUILayout.HelpBox(
                    "Excluded: from the next match, no planet gets this family, so nobody can buy its ships or parts. "
                    + "Its ships and upgrade tree stay as they are. Tick the box to bring it back.",
                    MessageType.Info);
            }
        }

        /// <summary>Names the families that the numbers on the All Families tab leave out.</summary>
        void DrawExcludedFamilies()
        {
            List<ShipFamilyDefinition> excluded = _families.FindAll(ShipFamilyShipChoice.IsFamilyExcluded);
            if (excluded.Count > 0)
            {
                EditorGUILayout.LabelField(
                    "Excluded families, not counted here: "
                    + string.Join(", ", excluded.ConvertAll(family => FamilyName(family.familyId))) + ".", _wrapped);
            }
        }

        /// <summary>
        /// Every planet offers its own Titans, drawn without repeats until the pool runs out. Too
        /// few of them means the same Titan on two planets, and only one player can own it.
        /// </summary>
        static void DrawTitanWarning(int inGame)
        {
            var map = Resources.Load<MapGenerationSettings>("MapGenerationSettings");
            if (map == null)
                return;

            int planets = map.maxTeamsPerMatch + map.maxNeutralPlanets;
            int needed = planets * MegaShipPlanetLogic.SlotCount;
            if (inGame >= needed)
                return;
            EditorGUILayout.HelpBox(
                inGame == 0
                    ? "No Titan is in the game, so nobody can buy one. Tick some Titans."
                    : $"The biggest map has {planets} planets with {MegaShipPlanetLogic.SlotCount} Titans each, so it "
                      + $"needs {needed}. With {inGame}, some Titans show up on more than one planet, and only one "
                      + "player can own each.",
                MessageType.Warning);
        }

        /// <summary>Problems that belong to the whole family rather than to one ship.</summary>
        void DrawFamilyWarnings(ShipFamilyDefinition family, int inGame)
        {
            ShipFamilyPartCalcProfileSet profileSet = ShipFamilyDefinitionEditor.ResolveProfileSet(family);
            if (ShipFamilyShipAuditor.FindFamilyParts(
                    family, profileSet, ShipFamilyShipAuditor.IsWeaponPart).Count == 0)
            {
                EditorGUILayout.HelpBox(
                    $"{family.familyId} has no weapon part in its Components list, so none of its ships can be " +
                    "used. Make a weapon part first, then add it to the ships.",
                    MessageType.Error);
            }

            int misnamed = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].row.family == family)
                    misnamed += _entries[i].row.misnamedPartCount;
            }

            if (misnamed > 0)
                ShipFamilyShipListInspectorUI.DrawFixPartNames(family, misnamed);

            int empty = ShipFamilyShipListUtility.TreeSlotCount - inGame;
            if (empty > 0)
            {
                EditorGUILayout.HelpBox(
                    $"{empty} of {ShipFamilyShipListUtility.TreeSlotCount} upgrade tree slots have no " +
                    "ship of their own. Fix cut ships, then build the tree again to fill them.",
                    MessageType.Warning);
            }

            int deleted = 0;
            for (int i = 0; family.upgradeTree != null && i < family.upgradeTree.Count; i++)
            {
                if (family.upgradeTree[i] != null && family.upgradeTree[i].prefab == null)
                    deleted++;
            }

            if (deleted > 0)
            {
                EditorGUILayout.HelpBox(
                    $"{deleted} upgrade tree entries point to deleted prefabs. Building the tree removes them.",
                    MessageType.Warning);
            }
        }

        void DrawAllFamiliesButtons()
        {
            if (GUILayout.Button("Build Every Upgrade Tree From Ship Lists"))
                BuildEveryTree();
            if (GUILayout.Button("Make All Ship Pictures"))
                EditorApplication.delayCall += () =>
                    ShipFamilyMenuPreviewGenerator.GenerateTheatricalForFamilies(_families, components: false);
            if (GUILayout.Button("Make All Part Pictures"))
                EditorApplication.delayCall += () =>
                    ShipFamilyMenuPreviewGenerator.GenerateTheatricalForFamilies(_families, components: true);
        }

        void DrawFamilyButtons(ShipFamilyDefinition family, bool stacked)
        {
            if (GUILayout.Button("Build Upgrade Tree From Ship List"))
            {
                if (ShipFamilyShipListUtility.BuildUpgradeTreeWithDialogs(family))
                    RefreshFamily(family);
                GUIUtility.ExitGUI();
            }

            if (GUILayout.Button("Check This Family", stacked ? GUILayout.ExpandWidth(true) : GUILayout.Width(130)))
                RefreshFamily(family);
            if (GUILayout.Button("Open Family", stacked ? GUILayout.ExpandWidth(true) : GUILayout.Width(96)))
                Selection.activeObject = family;
        }

        /// <summary>Rebuilds all trees after one confirmation and logs the details per family.</summary>
        void BuildEveryTree()
        {
            const string title = "Build Every Upgrade Tree";
            if (!EditorUtility.DisplayDialog(
                    title,
                    $"Rebuild the upgrade trees of all {_families.Count} families from their ship lists?\n\n" +
                    "Ships may move to another level. Families with no usable ships are not changed.",
                    "Build All", "Cancel"))
                return;

            int built = 0;
            var skipped = new List<string>();
            try
            {
                for (int i = 0; i < _families.Count; i++)
                {
                    EditorUtility.DisplayProgressBar(title, _families[i].familyId, (float)i / _families.Count);
                    ShipFamilyShipListUtility.BuildTreeResult result =
                        ShipFamilyShipListUtility.BuildUpgradeTree(_families[i]);
                    if (result.error != null)
                    {
                        skipped.Add(_families[i].familyId);
                        continue;
                    }

                    built++;
                    Debug.Log($"[ShipFamilyShipList] {_families[i].familyId}: "
                        + ShipFamilyShipListUtility.DescribeResult(result));
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            ShipFamilyBalanceRankBuilder.RefreshSnapshot(Catalog);
            CheckOpenFamilyForChanges();
            Rebuild();
            EditorUtility.DisplayDialog(
                title,
                $"Built {built} upgrade trees. The Console lists what changed."
                + (skipped.Count == 0 ? string.Empty : "\n\nNo usable ships: " + string.Join(", ", skipped)),
                "OK");
            GUIUtility.ExitGUI();
        }

        // --- Filters and search ---------------------------------------------------------------

        void DrawFilters()
        {
            // A filter that would show nothing is hidden, unless it is the one you are on.
            var labels = new List<string>();
            var filters = new List<Filter>();
            foreach (Filter filter in Enum.GetValues(typeof(Filter)))
            {
                int count = 0;
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (IsInTab(_entries[i], _tab) && Matches(_entries[i], filter))
                        count++;
                }

                if (count == 0 && filter != Filter.All && filter != _filter)
                    continue;
                filters.Add(filter);
                labels.Add($"{FilterName(filter)} ({count})");
            }

            EditorGUI.BeginChangeCheck();
            float width = EditorGUIUtility.currentViewWidth;
            int perRow = width > 1000f ? labels.Count : width > 500f ? 4 : 3;
            _filter = filters[GUILayout.SelectionGrid(
                filters.IndexOf(_filter), labels.ToArray(), perRow, EditorStyles.miniButton)];
            _search = EditorGUILayout.TextField("Search", _search);
            if (EditorGUI.EndChangeCheck())
            {
                _scroll = Vector2.zero;
                RebuildShown();
            }
        }

        static string FilterName(Filter filter)
        {
            switch (filter)
            {
                case Filter.NeedsFixing: return "Needs Fixing";
                case Filter.Cut: return "Missing Parts";
                case Filter.TooStrong: return "Too Strong";
                case Filter.TooWeak: return "Too Weak";
                case Filter.InGame: return "In Game";
                case Filter.NotUsed: return "Not In Tree";
                case Filter.SolidModel: return "Solid Models";
                case Filter.Excluded: return "Excluded";
                default: return "All";
            }
        }

        static bool Matches(ShipBalanceEntry entry, Filter filter)
        {
            switch (filter)
            {
                case Filter.NeedsFixing: return entry.NeedsFixing;
                case Filter.Cut: return entry.row.status == ShipFamilyShipStatus.MissingParts;
                // An excluded ship is dealt with, so it only shows under Excluded.
                case Filter.TooStrong: return entry.verdict == ShipBalanceVerdict.TooStrong && !entry.row.leaveOut;
                case Filter.TooWeak: return entry.verdict == ShipBalanceVerdict.TooWeak && !entry.row.leaveOut;
                case Filter.InGame: return entry.row.status == ShipFamilyShipStatus.InGame;
                case Filter.NotUsed:
                    return entry.row.status == ShipFamilyShipStatus.NotInTree
                        || entry.row.status == ShipFamilyShipStatus.PastLastSlot;
                case Filter.Excluded: return entry.row.leaveOut;
                case Filter.SolidModel: return entry.row.status == ShipFamilyShipStatus.OnePieceModel;
                default: return true;
            }
        }

        /// <summary>
        /// Says what the checkboxes do on this tab, and flips every ship the table shows. Pick Too
        /// Strong first to exclude just those.
        /// </summary>
        void DrawExcludeButtons()
        {
            var toExclude = new List<ShipFamilyBalanceRankRow>();
            var toInclude = new List<ShipFamilyBalanceRankRow>();
            for (int i = 0; i < _shown.Count; i++)
            {
                ShipFamilyBalanceRankRow row = _shown[i].row;
                if (ShipFamilyShipChoice.CanChoose(row))
                    (row.leaveOut ? toInclude : toExclude).Add(row);
            }

            EditorGUILayout.LabelField(
                _tab == ShipFamilyBalanceRankBuilder.TitanFamilyId
                    ? "Untick a Titan to exclude it. It counts from the next match."
                    : "Untick a ship to exclude it, then press Update Everything.", _wrapped);
            using (new EditorGUILayout.HorizontalScope())
            {
                DrawExcludeButton("Exclude All Shown", toExclude, true);
                DrawExcludeButton("Include All Shown", toInclude, false);
            }
        }

        void DrawExcludeButton(string label, List<ShipFamilyBalanceRankRow> rows, bool exclude)
        {
            using (new EditorGUI.DisabledScope(rows.Count == 0))
            {
                if (!GUILayout.Button($"{label} ({rows.Count})"))
                    return;
            }

            SetExcluded(rows, exclude);
            GUIUtility.ExitGUI();
        }

        /// <summary>Stores the choice. Rows stay where they are, so you can keep ticking down the list.</summary>
        void SetExcluded(List<ShipFamilyBalanceRankRow> rows, bool exclude)
        {
            ShipFamilyShipChoice.Set(Catalog, rows, exclude);
            CheckParts(_report);
            RebuildInPlace();
        }

        // --- Table ----------------------------------------------------------------------------

        /// <summary>
        /// Header plus one line per ship. Only the lines you can see are drawn, so the All tab
        /// stays quick with hundreds of ships.
        /// </summary>
        void DrawTable()
        {
            EditorGUILayout.Space(4);
            Rect header = GUILayoutUtility.GetRect(0f, RowHeight, GUILayout.ExpandWidth(true));
            const float scrollBar = 14f;
            GUI.Label(
                new Rect(header.x, header.y, CheckboxWidth, RowHeight),
                new GUIContent("Use", "Ticked ships may be in the game. Unticked ships are excluded."),
                EditorStyles.toolbarButton);
            var columns = LayoutColumns(new Rect(header.x, header.y, header.width - scrollBar, RowHeight));
            for (int c = 0; c < columns.Length; c++)
            {
                if (columns[c].width <= 0f)
                    continue;
                string arrow = (Column)c == _sort ? (_descending ? " ▼" : " ▲") : string.Empty;
                if (!GUI.Button(columns[c], new GUIContent(ColumnTitles[c] + arrow, ColumnTips[c]),
                        EditorStyles.toolbarButton))
                    continue;

                // Second click on the same header flips the direction.
                _descending = (Column)c == _sort ? !_descending : c >= (int)Column.Guns && c <= (int)Column.Power;
                _sort = (Column)c;
                RebuildShown();
            }

            if (_shown.Count == 0)
            {
                EditorGUILayout.HelpBox(
                    _entries.Count == 0 ? "Press Check All Ships to fill this list." : "No ships match.",
                    MessageType.Info);
                return;
            }

            float height = Mathf.Min(MaxTableHeight, _shown.Count * RowHeight + 2f);
            Rect view = GUILayoutUtility.GetRect(0f, height, GUILayout.ExpandWidth(true));
            var content = new Rect(0f, 0f, view.width - scrollBar, _shown.Count * RowHeight);
            _scroll = GUI.BeginScrollView(view, _scroll, content);
            int first = Mathf.Max(0, Mathf.FloorToInt(_scroll.y / RowHeight));
            int last = Mathf.Min(_shown.Count - 1, Mathf.CeilToInt((_scroll.y + height) / RowHeight));
            ShipFamilyBalanceRankRow ticked = null;
            for (int i = first; i <= last; i++)
            {
                if (DrawRow(new Rect(0f, i * RowHeight, content.width, RowHeight), i))
                    ticked = _shown[i].row;
            }

            GUI.EndScrollView();

            // After the loop, because this replaces the list that was being drawn.
            if (ticked != null)
            {
                SetExcluded(new List<ShipFamilyBalanceRankRow> { ticked }, !ticked.leaveOut);
                GUIUtility.ExitGUI();
            }
        }

        /// <summary>The details panel still shows everything, so these are safe to drop.</summary>
        static bool IsHiddenWhenNarrow(Column column) =>
            column == Column.Thrusters || column == Column.Cockpits || column == Column.Damage
            || column == Column.Health || column == Column.Speed;

        /// <summary>One rect per column, right of the checkbox. A hidden column gets an empty rect.</summary>
        static Rect[] LayoutColumns(Rect row)
        {
            row.xMin += CheckboxWidth;
            float fixedTotal = 0f;
            int flexible = 0;
            bool narrow = row.width < NarrowTableWidth;
            for (int c = 0; c < ColumnWidths.Length; c++)
            {
                if (narrow && IsHiddenWhenNarrow((Column)c))
                    continue;
                fixedTotal += ColumnWidths[c];
                if (ColumnWidths[c] <= 0f)
                    flexible++;
            }

            float share = Mathf.Max(70f, (row.width - fixedTotal) / flexible);
            var rects = new Rect[ColumnWidths.Length];
            float x = row.x;
            for (int c = 0; c < rects.Length; c++)
            {
                if (narrow && IsHiddenWhenNarrow((Column)c))
                    continue;
                float width = ColumnWidths[c] > 0f ? ColumnWidths[c] : share;
                rects[c] = new Rect(x, row.y, width, row.height);
                x += width;
            }

            return rects;
        }

        /// <summary>Draws one ship.</summary>
        /// <returns>True when its checkbox was clicked.</returns>
        bool DrawRow(Rect rect, int index)
        {
            ShipBalanceEntry entry = _shown[index];
            ShipFamilyBalanceRankRow row = entry.row;
            bool selected = ShipKey(row) == _selected;

            if (Event.current.type == EventType.Repaint)
            {
                Color back = selected ? new Color(0.24f, 0.49f, 0.9f, 0.35f)
                    : index % 2 == 0 ? new Color(0.5f, 0.5f, 0.5f, 0.08f) : Color.clear;
                EditorGUI.DrawRect(rect, back);
                EditorGUI.DrawRect(new Rect(rect.x, rect.y + 1f, 3f, rect.height - 2f), EntryColor(entry));
            }

            // Drawn before the click check below, so a click on the box does not also select the row.
            bool canChoose = ShipFamilyShipChoice.CanChoose(row);
            bool use = canChoose && !row.leaveOut;
            bool clicked;
            using (new EditorGUI.DisabledScope(!canChoose))
            {
                var box = new Rect(rect.x + 11f, rect.y + 1f, 18f, rect.height - 2f);
                clicked = EditorGUI.Toggle(box, use) != use;
                if (!canChoose)
                    GUI.Label(box, new GUIContent(string.Empty, "It cannot be in the game: " + row.cutReason));
            }

            // One click selects, a double click opens the prefab.
            if (Event.current.type == EventType.MouseDown && rect.Contains(Event.current.mousePosition))
            {
                _selected = ShipKey(row);
                SaveViewState();
                if (Event.current.clickCount == 2)
                    OpenPrefab(row);
                Event.current.Use();
                Repaint();
            }

            Rect[] cells = LayoutColumns(rect);
            var name = new Rect(cells[0].x + 7f, cells[0].y, cells[0].width - 7f, cells[0].height);
            GUI.Label(name, new GUIContent(row.displayName, row.prefab != null ? row.prefab.name : string.Empty), _cell);

            // A solid model has no parts or stats, so a line of zeros would only add noise.
            if (row.partCount > 0)
            {
                DrawText(cells[1], (row.levelIsGuess ? "~" : string.Empty) + row.treeLevel);
                DrawCount(cells[2], row.gunCount, Red);
                // A Titan only needs guns. The game gives it at least a minimum of everything else.
                bool titan = row.family == null;
                DrawCount(cells[3], row.engineCount, titan ? Grey : row.thrusterCount == 0 ? Red : Orange);
                DrawCount(cells[4], row.thrusterCount, !titan && row.engineCount == 0 ? Red : Grey);
                DrawCount(cells[5], row.cockpitCount, titan ? Grey : Orange);
                bool judged = entry.verdict != ShipBalanceVerdict.None;
                DrawRatio(cells[6], entry.damageRatio, judged);
                DrawRatio(cells[7], entry.healthRatio, judged);
                DrawRatio(cells[8], entry.speedRatio, judged);
                DrawRatio(cells[9], entry.powerRatio, judged);
            }

            DrawColored(cells[10], StatusText(entry), EntryColor(entry), _cell);
            return clicked;
        }

        /// <summary>Tells ships apart. Two Titans may share a prefab, so the prefab alone is not enough.</summary>
        static string ShipKey(ShipFamilyBalanceRankRow row) =>
            row.familyId + "/" + row.prefabGuid + "/" + row.chassisId;

        void DrawText(Rect rect, string text)
        {
            if (rect.width > 0f)
                GUI.Label(rect, text, _cellCentered);
        }

        /// <summary>A zero is the thing to notice, so only zeros are colored.</summary>
        void DrawCount(Rect rect, int count, Color zeroColor)
        {
            if (count == 0)
                DrawColored(rect, "0", zeroColor, _cellCentered);
            else
                DrawText(rect, count.ToString());
        }

        void DrawRatio(Rect rect, float ratio, bool judged)
        {
            if (!judged)
                return;
            string text = ratio.ToString("0.0#") + "x";
            if (ratio >= Catalog.tooStrongAt)
                DrawColored(rect, text, Red, _cellCentered);
            else if (ratio <= Catalog.tooWeakAt)
                DrawColored(rect, text, Blue, _cellCentered);
            else
                DrawText(rect, text);
        }

        static void DrawColored(Rect rect, string text, Color color, GUIStyle style)
        {
            if (rect.width <= 0f)
                return;
            Color previous = GUI.contentColor;
            GUI.contentColor = color;
            GUI.Label(rect, new GUIContent(text, text), style);
            GUI.contentColor = previous;
        }

        /// <summary>Short status: "Cut: no weapon", "Too strong", "No engine", or "OK".</summary>
        static string StatusText(ShipBalanceEntry entry)
        {
            if (entry.row.leaveOut)
            {
                return ShipFamilyShipChoice.IsWaitingToLeave(entry.row) ? "Excluded, leaves on update"
                    : entry.verdict == ShipBalanceVerdict.TooStrong ? "Excluded (too strong)"
                    : entry.verdict == ShipBalanceVerdict.TooWeak ? "Excluded (too weak)"
                    : "Excluded";
            }

            if (entry.issues.Count == 0 || entry.issues[0].kind == ShipIssueKind.Note)
                return "OK";

            var labels = new List<string>();
            for (int i = 0; i < entry.issues.Count; i++)
            {
                if (entry.issues[i].kind != ShipIssueKind.Note)
                    labels.Add(entry.issues[i].label);
            }

            string text = string.Join(", ", labels);
            return entry.issues[0].kind == ShipIssueKind.Cut
                ? "Cut: " + text
                : char.ToUpperInvariant(text[0]) + text.Substring(1);
        }

        static Color EntryColor(ShipBalanceEntry entry)
        {
            if (entry.row.status == ShipFamilyShipStatus.OnePieceModel
                || entry.row.leaveOut)
                return Grey;
            if (entry.issues.Count == 0)
                return Green;
            switch (entry.issues[0].kind)
            {
                case ShipIssueKind.Cut: return Red;
                case ShipIssueKind.Problem: return Orange;
                case ShipIssueKind.Balance:
                    return entry.verdict == ShipBalanceVerdict.TooWeak ? Blue : Red;
                case ShipIssueKind.NotUsed: return Grey;
                default: return Green;
            }
        }

        // --- Selected ship --------------------------------------------------------------------

        /// <summary>Everything about the clicked ship: issues with fixes, numbers, and actions.</summary>
        void DrawSelectedShip()
        {
            ShipBalanceEntry entry = null;
            for (int i = 0; i < _shown.Count && entry == null; i++)
            {
                if (ShipKey(_shown[i].row) == _selected)
                    entry = _shown[i];
            }

            EditorGUILayout.Space(4);
            if (entry == null)
            {
                if (_shown.Count > 0)
                    EditorGUILayout.LabelField("Click a ship for details. Double-click to open it.");
                return;
            }

            ShipFamilyBalanceRankRow row = entry.row;
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                string prefabName = row.prefab != null ? row.prefab.name : "prefab missing";
                EditorGUILayout.LabelField($"{row.displayName}  ({prefabName})", EditorStyles.boldLabel);

                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(row.prefab == null))
                    {
                        if (GUILayout.Button("Open Prefab"))
                            OpenPrefab(row);
                        if (GUILayout.Button("Show In Project"))
                            EditorGUIUtility.PingObject(row.prefab);
                    }
                }

                if (entry.issues.Count == 0)
                    EditorGUILayout.LabelField("Nothing to fix.");
                for (int i = 0; i < entry.issues.Count; i++)
                    DrawIssue(entry.issues[i]);

                if (row.partCount > 0)
                    DrawNumbers(entry);
            }
        }

        void DrawIssue(ShipIssue issue)
        {
            MessageType icon = issue.kind == ShipIssueKind.Cut ? MessageType.Error
                : issue.kind <= ShipIssueKind.Balance ? MessageType.Warning
                : MessageType.Info;
            EditorGUILayout.HelpBox(issue.fix == null ? issue.text : issue.text + "\nTo fix: " + issue.fix, icon);
        }

        /// <summary>This ship's numbers beside a typical ship of its level.</summary>
        void DrawNumbers(ShipBalanceEntry entry)
        {
            ShipFamilyBalanceRankRow row = entry.row;
            ShipBalanceTypical typical = entry.typical;
            string typicalTitle = row.family == null ? "Typical Titan" : $"Typical level {row.treeLevel}";

            EditorGUILayout.Space(2);
            DrawNumberLine("With all abilities maxed", "This ship", typicalTitle, EditorStyles.miniBoldLabel);
            DrawNumberLine("Damage per second", row.bankDps.ToString("0.#"), typical.damage.ToString("0.#"));
            DrawNumberLine("Guns", row.gunCount.ToString(), typical.guns.ToString("0.#"));
            DrawNumberLine("Health", row.healthCap.ToString("0.#"), typical.health.ToString("0.#"));
            DrawNumberLine("Energy regen", row.energyRegen.ToString("0.#"), typical.energyRegen.ToString("0.#"));
            DrawNumberLine("Move speed", row.moveSpeed.ToString("0.##"), typical.moveSpeed.ToString("0.##"));
            DrawNumberLine("Turn speed", row.turnSpeed.ToString("0.#"), typical.turnSpeed.ToString("0.#"));

            string other = $"Fires {row.bankName}. {row.wingCount} wings, {row.tailCount} tails, {row.partCount} parts in all.";
            if (row.gemPrice > 0)
                other += $" Price at level 1: {row.gemPrice} gems.";
            EditorGUILayout.LabelField(other, _wrapped);
        }

        static void DrawNumberLine(string label, string value, string typical, GUIStyle style = null)
        {
            style = style ?? EditorStyles.label;
            Rect rect = EditorGUILayout.GetControlRect(false, 17f);
            float column = rect.width / 3f;
            GUI.Label(new Rect(rect.x, rect.y, column, rect.height), label, style);
            GUI.Label(new Rect(rect.x + column, rect.y, column, rect.height), value, style);
            GUI.Label(new Rect(rect.x + column * 2f, rect.y, column, rect.height), typical, style);
        }

        // --- Data -----------------------------------------------------------------------------

        /// <summary>
        /// Looks for renamed, new, and deleted parts, and for stats that families do not have yet.
        /// </summary>
        /// <param name="sameShips">The last report when only stats were edited, else null.</param>
        void CheckParts(ShipFamilyUpdateReport sameShips)
        {
            MegaShipCatalog titans = ShipFamilyBalanceRankBuilder.LoadMegaCatalog();
            if (titans != null && _titanParts?.Catalog != titans)
                _titanParts = new TitanPartsInspectorUI(titans);
            ShipFamilyPartCalcProfileSet set = ShipFamilyPartCalcProfileSetEditorUtility.FindOrLoadShared();
            if (set == null)
                return;
            _parts = _parts ?? new ShipFamilyPartsInspectorUI(set);
            _report = ShipFamilyPartUpdater.Check(set, _families, sameShips, titans);
            _reportLines = _report.DescribeLines();
        }

        /// <summary>
        /// Checks the open family again if its folder or a prefab was saved since last time. The All
        /// tab only lists what changed, because checking every family takes a while.
        /// </summary>
        void CheckOpenFamilyForChanges()
        {
            _changedFamilies.Clear();
            for (int i = 0; _tab == AllTab && i < _families.Count; i++)
            {
                if (ShipFamilyBalanceRankBuilder.IsFamilyOutOfDate(Catalog, _families[i]))
                    _changedFamilies.Add(FamilyName(_families[i].familyId));
            }

            ShipFamilyDefinition family = FindFamily(_tab);
            if (family != null && ShipFamilyBalanceRankBuilder.IsFamilyOutOfDate(Catalog, family))
                ShipFamilyBalanceRankBuilder.RefreshFamily(Catalog, family);
        }

        void RefreshFamily(ShipFamilyDefinition family)
        {
            ShipFamilyBalanceRankBuilder.RefreshFamily(Catalog, family);
            Rebuild();
        }

        /// <summary>Works out verdicts again. Call after rows or thresholds change.</summary>
        void Rebuild()
        {
            _entries = ShipFamilyBalanceReport.Build(Catalog);
            RebuildShown();
        }

        /// <summary>
        /// Same as <see cref="Rebuild"/>, but rows keep their place until you sort, filter, or
        /// switch tabs. Otherwise a ship would jump away from the mouse when you tick it.
        /// </summary>
        void RebuildInPlace()
        {
            var place = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < _shown.Count; i++)
                place[ShipKey(_shown[i].row)] = i;

            _entries = ShipFamilyBalanceReport.Build(Catalog);
            var kept = new List<ShipBalanceEntry>();
            var arrived = new List<ShipBalanceEntry>();
            for (int i = 0; i < _entries.Count; i++)
            {
                if (place.ContainsKey(ShipKey(_entries[i].row)))
                    kept.Add(_entries[i]);
                else if (IsShown(_entries[i]))
                    arrived.Add(_entries[i]);
            }

            kept.Sort((a, b) => place[ShipKey(a.row)].CompareTo(place[ShipKey(b.row)]));
            arrived.Sort(CompareEntries);
            _shown.Clear();
            _shown.AddRange(kept);
            _shown.AddRange(arrived);
            Repaint();
        }

        /// <summary>Applies the tab, filter, search, and sort.</summary>
        void RebuildShown()
        {
            _shown.Clear();
            for (int i = 0; i < _entries.Count; i++)
            {
                if (IsShown(_entries[i]))
                    _shown.Add(_entries[i]);
            }

            _shown.Sort(CompareEntries);
            SaveViewState();
            Repaint();
        }

        /// <summary>True when a ship passes the tab, the filter, and the search box.</summary>
        bool IsShown(ShipBalanceEntry entry)
        {
            string needle = (_search ?? string.Empty).Trim();
            return IsInTab(entry, _tab)
                && Matches(entry, _filter)
                && (needle.Length == 0
                    || Contains(entry.row.displayName, needle)
                    || Contains(entry.row.chassisId, needle)
                    || (entry.row.prefab != null && Contains(entry.row.prefab.name, needle)));
        }

        static bool Contains(string text, string needle) =>
            !string.IsNullOrEmpty(text) && text.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

        int CompareEntries(ShipBalanceEntry a, ShipBalanceEntry b)
        {
            int result = _sort == Column.Ship
                ? EditorUtility.NaturalCompare(a.row.displayName, b.row.displayName)
                : SortValue(a).CompareTo(SortValue(b));
            if (_descending)
                result = -result;
            if (result == 0)
                result = a.row.treeLevel.CompareTo(b.row.treeLevel);
            return result != 0 ? result : EditorUtility.NaturalCompare(a.row.displayName, b.row.displayName);
        }

        float SortValue(ShipBalanceEntry entry)
        {
            switch (_sort)
            {
                case Column.Level: return entry.row.treeLevel;
                case Column.Guns: return entry.row.gunCount;
                case Column.Engines: return entry.row.engineCount;
                case Column.Thrusters: return entry.row.thrusterCount;
                case Column.Cockpits: return entry.row.cockpitCount;
                case Column.Damage: return entry.damageRatio;
                case Column.Health: return entry.healthRatio;
                case Column.Speed: return entry.speedRatio;
                case Column.Power: return entry.powerRatio;
                default:
                    // Ships you can repair first, then fine ones, then excluded ones and solid models.
                    if (entry.row.status == ShipFamilyShipStatus.OnePieceModel)
                        return 9f;
                    if (entry.row.leaveOut)
                        return 8f;
                    return entry.issues.Count == 0 ? (float)ShipIssueKind.Note : (float)entry.issues[0].kind;
            }
        }

        ShipFamilyDefinition FindFamily(string familyId)
        {
            for (int i = 0; i < _families.Count; i++)
            {
                if (_families[i] != null && _families[i].familyId == familyId)
                    return _families[i];
            }

            return null;
        }

        /// <summary>AstroEagle becomes "Astro Eagle".</summary>
        static string FamilyName(string familyId) => DisplayNameFormatting.SplitCamelCase(familyId);

        static void OpenPrefab(ShipFamilyBalanceRankRow row)
        {
            if (row.prefab != null)
                AssetDatabase.OpenAsset(row.prefab);
        }

        /// <summary>[UNITY] EditorStyles only exist inside OnGUI, so we make ours on first draw.</summary>
        void EnsureStyles()
        {
            if (_cell != null)
                return;
            _cell = new GUIStyle(EditorStyles.label) { alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip };
            _cellCentered = new GUIStyle(_cell) { alignment = TextAnchor.MiddleCenter };
            _wrapped = new GUIStyle(EditorStyles.label) { wordWrap = true };
            _tabStyle = new GUIStyle(EditorStyles.miniButton) { fixedHeight = 0f, fontSize = 11, alignment = TextAnchor.MiddleCenter };
        }

        /// <summary>Opens the worksheet on one family's tab. Called from that family's inspector.</summary>
        public static void OpenFamily(string familyId)
        {
            SessionState.SetInt(StatePrefix + "View", (int)View.Ships);
            SessionState.SetString(StatePrefix + "Tab", familyId ?? AllTab);
            SessionState.SetInt(StatePrefix + "Filter", (int)Filter.All);
            SessionState.SetString(StatePrefix + "Search", string.Empty);
            OpenCatalogMenu();
        }

        /// <summary>Opens the Parts tab on one family, or on all of them when the id is empty.</summary>
        public static void OpenParts(string familyId)
        {
            SessionState.SetInt(StatePrefix + "View", (int)View.Parts);
            SessionState.SetString(StatePrefix + "Tab", familyId ?? AllTab);
            SessionState.SetString(StatePrefix + "PartSearch", string.Empty);
            OpenCatalogMenu();
        }

        /// <summary>Finds or creates the worksheet and selects it.</summary>
        [MenuItem("TitanOrbit/Ship Families/Open Ship Families Screen", priority = -100)]
        public static void OpenCatalogMenu()
        {
            ShipFamilyBalanceRankCatalog catalog = ShipFamilyBalanceRankBuilder.FindOrCreateCatalog();
            Selection.activeObject = catalog;
            EditorGUIUtility.PingObject(catalog);
        }
    }
}
#endif
