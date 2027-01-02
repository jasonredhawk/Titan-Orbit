#if UNITY_EDITOR
using System.Collections.Generic;
using TitanOrbit.Data;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// [EDITOR] Draws the Ship List at the top of a <see cref="ShipFamilyDefinition"/>: every ship
    /// in the folder, whether players can buy it, and why not. Also gives the Upgrade Tree rows
    /// below it their warnings, so a ship that is about to be cut says so.
    /// <para>
    /// Part counts are read once and kept until the asset or the project changes, because
    /// [UNITY] redraws an inspector many times a second.
    /// </para>
    /// Owned by <see cref="ShipFamilyDefinitionEditor"/>. Rules live in
    /// <see cref="ShipFamilyShipAuditor"/> and <see cref="ShipFamilyShipListUtility"/>.
    /// </summary>
    public sealed class ShipFamilyShipListInspectorUI
    {
        const string OpenKey = "TitanOrbit.ShipList.Open";
        const string OnlyMissingKey = "TitanOrbit.ShipList.OnlyMissing";

        static readonly Color Red = new Color(0.93f, 0.33f, 0.31f);
        static readonly Color Orange = new Color(0.95f, 0.61f, 0.22f);
        static readonly Color Green = new Color(0.36f, 0.76f, 0.43f);
        static readonly Color Grey = new Color(0.55f, 0.55f, 0.58f);

        /// <summary>One ship, with everything worked out ahead of drawing.</summary>
        sealed class Row
        {
            public ShipFamilyListedShip ship;
            public GameObject prefab;
            public string name;
            public string slot;
            public string status;
            public Color color;
            public ShipFamilyShipStatus state;
            public int treeIndex;
        }

        readonly ShipFamilyDefinition _def;
        readonly List<Row> _rows = new List<Row>();
        readonly List<string> _treeWarnings = new List<string>();
        int _builtForDirtyCount = -1;
        string _summary = string.Empty;
        int _misnamedParts;

        public ShipFamilyShipListInspectorUI(ShipFamilyDefinition def)
        {
            _def = def;
        }

        /// <summary>Forces the parts to be counted again on the next draw.</summary>
        public void Invalidate() => _builtForDirtyCount = -1;

        /// <summary>Warning for one Upgrade Tree row, or null when the ship is fine.</summary>
        public string GetTreeWarning(int treeIndex)
        {
            RebuildIfNeeded();
            return treeIndex >= 0 && treeIndex < _treeWarnings.Count ? _treeWarnings[treeIndex] : null;
        }

        /// <summary>Draws the whole Ship List box.</summary>
        public void Draw()
        {
            RebuildIfNeeded();
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                bool open = SessionState.GetBool(OpenKey, true);
                bool nowOpen = EditorGUILayout.Foldout(
                    open, $"Ship List ({_rows.Count} ships in this folder)", true, EditorStyles.foldoutHeader);
                if (nowOpen != open)
                    SessionState.SetBool(OpenKey, nowOpen);

                EditorGUILayout.LabelField(_summary, EditorStyles.wordWrappedLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Build Upgrade Tree From Ship List", GUILayout.Height(28)))
                    {
                        // [UNITY] Wait until the inspector is done drawing. Changing the tree in the
                        // middle of a draw lets the old list write itself back over the new one.
                        ShipFamilyDefinition def = _def;
                        EditorApplication.delayCall += () =>
                        {
                            if (def != null)
                                ShipFamilyShipListUtility.BuildUpgradeTreeWithDialogs(def);
                        };
                    }

                    if (GUILayout.Button("Check Balance", GUILayout.Height(28), GUILayout.Width(110)))
                        ShipFamilyBalanceRankCatalogEditor.OpenFamily(_def.familyId);
                }

                if (_misnamedParts > 0)
                    DrawFixPartNames(_def, _misnamedParts);

                if (!nowOpen)
                    return;

                bool onlyMissing = SessionState.GetBool(OnlyMissingKey, false);
                bool nowOnlyMissing = EditorGUILayout.ToggleLeft(
                    "Only show ships that players cannot buy", onlyMissing);
                if (nowOnlyMissing != onlyMissing)
                    SessionState.SetBool(OnlyMissingKey, nowOnlyMissing);

                EditorGUILayout.LabelField(
                    "Untick a ship to exclude it. It leaves the game on the next build or update.", EditorStyles.miniLabel);
                for (int i = 0; i < _rows.Count; i++)
                {
                    if (!nowOnlyMissing || _rows[i].state != ShipFamilyShipStatus.InGame)
                        DrawRow(_rows[i], i);
                }
            }
        }

        /// <summary>
        /// Warning plus button for parts that carry another part's name. Shared with
        /// <see cref="ShipFamilyBalanceRankCatalogEditor"/>.
        /// </summary>
        public static void DrawFixPartNames(ShipFamilyDefinition family, int misnamedParts)
        {
            EditorGUILayout.HelpBox(
                $"{misnamedParts} parts have another part's name inside their ship. This list goes by the part "
                + "prefab, but the game can only read the name inside the ship, so those parts give the wrong stats.",
                MessageType.Warning);
            if (!GUILayout.Button($"Fix Part Names ({misnamedParts})"))
                return;

            // Wait until the inspector is done drawing, because this saves prefabs.
            EditorApplication.delayCall += () =>
            {
                if (family != null)
                    ShipFamilyShipListUtility.FixPartNamesWithDialogs(family);
            };
        }

        void DrawRow(Row row, int index)
        {
            Rect rect = EditorGUILayout.GetControlRect(false, 20f);
            if (Event.current.type == EventType.Repaint)
            {
                if (index % 2 == 0)
                    EditorGUI.DrawRect(rect, new Color(0.5f, 0.5f, 0.5f, 0.08f));
                EditorGUI.DrawRect(new Rect(rect.x, rect.y + 1f, 3f, rect.height - 2f), row.color);
            }

            // Tick, slot, name, status, and Open, left to right.
            const float tick = 20f, slotWidth = 58f, button = 48f;
            float share = Mathf.Max(60f, (rect.width - tick - slotWidth - button - 12f) * 0.5f);
            float x = rect.x + 7f;

            EditorGUI.BeginChangeCheck();
            bool use = EditorGUI.Toggle(new Rect(x, rect.y + 1f, tick, 18f), !row.ship.leaveOut);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(_def, "Change Ship List");
                row.ship.leaveOut = !use;
                EditorUtility.SetDirty(_def);
                Invalidate();
            }

            x += tick;
            GUI.Label(new Rect(x, rect.y, slotWidth, rect.height), row.slot);
            x += slotWidth;
            GUI.Label(new Rect(x, rect.y, share, rect.height), new GUIContent(row.name, row.ship.prefabName));
            x += share;

            Color previous = GUI.contentColor;
            GUI.contentColor = row.color;
            GUI.Label(new Rect(x, rect.y, share, rect.height), new GUIContent(row.status, row.status));
            GUI.contentColor = previous;

            using (new EditorGUI.DisabledScope(row.prefab == null))
            {
                if (GUI.Button(new Rect(rect.xMax - button, rect.y + 1f, button, 18f), "Open"))
                    AssetDatabase.OpenAsset(row.prefab);
            }
        }

        // --- Data -----------------------------------------------------------------------------

        /// <summary>[UNITY] The dirty count goes up on every edit, so it tells us when to look again.</summary>
        void RebuildIfNeeded()
        {
            int dirtyCount = _def != null ? EditorUtility.GetDirtyCount(_def) : 0;
            if (_def == null || dirtyCount == _builtForDirtyCount)
                return;
            _builtForDirtyCount = dirtyCount;

            _def.InvalidateComponentStatsLookup();
            ShipFamilyPartCalcProfileSet profileSet = ShipFamilyDefinitionEditor.ResolveProfileSet(_def);
            BuildRows(profileSet);
            BuildTreeWarnings(profileSet);
        }

        void BuildRows(ShipFamilyPartCalcProfileSet profileSet)
        {
            _rows.Clear();
            _misnamedParts = 0;
            int inGame = 0, cut = 0, solid = 0, other = 0;
            bool treeIsFull = _def.upgradeTree != null
                && _def.upgradeTree.Count >= ShipFamilyShipListUtility.TreeSlotCount;
            for (int i = 0; _def.shipList != null && i < _def.shipList.Count; i++)
            {
                ShipFamilyListedShip ship = _def.shipList[i];
                if (ship == null)
                    continue;

                GameObject prefab = ShipFamilyShipListUtility.LoadPrefab(ship);
                ShipFamilyShipAudit audit = ShipFamilyShipAuditor.Audit(prefab, _def, profileSet);
                _misnamedParts += audit.misnamedPartCount;
                int treeIndex = ShipFamilyShipListUtility.FindTreeIndex(_def, prefab);
                ShipFamilyShipStatus state = ShipFamilyShipListUtility.ResolveStatus(ship, audit, treeIndex);
                switch (state)
                {
                    case ShipFamilyShipStatus.InGame: inGame++; break;
                    case ShipFamilyShipStatus.MissingParts: cut++; break;
                    case ShipFamilyShipStatus.OnePieceModel: solid++; break;
                    default: other++; break;
                }

                var row = new Row
                {
                    ship = ship,
                    prefab = prefab,
                    name = ShipFamilyShipListUtility.GetDisplayName(ship),
                    slot = DescribeSlot(treeIndex),
                    state = state,
                    treeIndex = treeIndex,
                };
                DescribeStatus(row, audit, treeIsFull);
                _rows.Add(row);
            }

            // Ships in the tree first, in tree order. The rest are grouped by why they are out.
            _rows.Sort((a, b) =>
            {
                int result = (a.treeIndex < 0).CompareTo(b.treeIndex < 0);
                if (result == 0)
                    result = a.treeIndex.CompareTo(b.treeIndex);
                if (result == 0)
                    result = a.state.CompareTo(b.state);
                return result != 0 ? result : EditorUtility.NaturalCompare(a.ship.prefabName, b.ship.prefabName);
            });

            _summary = $"{inGame} in the game, {cut} cut for missing parts, {solid} solid models with no parts, "
                + $"{other} usable but not in the tree. The game has room for "
                + $"{ShipFamilyShipListUtility.TreeSlotCount} per family.";
        }

        static string DescribeSlot(int treeIndex)
        {
            if (treeIndex < 0)
                return "-";
            int level = ShipFamilyShipListUtility.GetLevelForSlot(treeIndex);
            return level > 0 ? "Level " + level : "No slot";
        }

        /// <summary>Says in a few words where the ship stands, and picks the matching color.</summary>
        static void DescribeStatus(Row row, ShipFamilyShipAudit audit, bool treeIsFull)
        {
            switch (row.state)
            {
                case ShipFamilyShipStatus.MissingParts:
                    // Still in the tree means the next rebuild takes it out.
                    row.status = (row.treeIndex >= 0 ? "Will be cut: " : "Cut: ") + audit.CutReason;
                    row.color = Red;
                    break;
                case ShipFamilyShipStatus.OnePieceModel:
                    row.status = "Cut: " + audit.CutReason;
                    row.color = row.treeIndex >= 0 ? Red : Grey;
                    break;
                case ShipFamilyShipStatus.PastLastSlot:
                    row.status = "No slot left, players cannot buy it";
                    row.color = Orange;
                    break;
                case ShipFamilyShipStatus.NotInTree:
                    row.status = treeIsFull ? "Usable, but the tree is full" : "Usable, not in the tree yet";
                    row.color = Orange;
                    break;
                case ShipFamilyShipStatus.LeftOut:
                    row.status = "Excluded by you";
                    row.color = Grey;
                    break;
                default:
                    bool noEngine = audit.engineCount == 0;
                    row.status = row.ship.leaveOut ? "Excluded, leaves on update"
                        : audit.misnamedPartCount > 0 ? "In game, wrong part names"
                        : noEngine ? "In game, no engine (thrusters only)" : "In game";
                    row.color = noEngine || audit.misnamedPartCount > 0 || row.ship.leaveOut ? Orange : Green;
                    break;
            }
        }

        /// <summary>
        /// Checked per tree row rather than per ship, because a tree can list one ship twice and
        /// only the second copy may be past the last slot.
        /// </summary>
        void BuildTreeWarnings(ShipFamilyPartCalcProfileSet profileSet)
        {
            _treeWarnings.Clear();
            for (int i = 0; _def.upgradeTree != null && i < _def.upgradeTree.Count; i++)
            {
                GameObject prefab = _def.upgradeTree[i]?.prefab;
                string warning = null;
                if (prefab == null)
                {
                    warning = "no prefab";
                }
                else
                {
                    ShipFamilyShipAudit audit = ShipFamilyShipAuditor.Audit(prefab, _def, profileSet);
                    if (!audit.CanBeUsed)
                        warning = "WILL BE CUT: " + audit.CutReason;
                    else if (i >= ShipFamilyShipListUtility.TreeSlotCount)
                        warning = $"NOT IN GAME: only {ShipFamilyShipListUtility.TreeSlotCount} slots";
                }

                _treeWarnings.Add(warning);
            }
        }
    }
}
#endif
