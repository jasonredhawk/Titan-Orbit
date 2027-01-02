#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using TitanOrbit.Data;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// [EDITOR] Draws what is stored on <see cref="MegaShipCatalog"/> for the Ship Families screen:
    /// the Titan parts, the starting stats of each part type, and the settings all Titans share.
    /// The Titans themselves are on the Ships tab. Paired with <see cref="TitanPartUpdater"/>.
    /// </summary>
    public sealed class TitanPartsInspectorUI
    {
        const string StatePrefix = "TitanOrbit.TitanParts.";

        /// <summary>Starting stats, with the name of the part type they belong to.</summary>
        static readonly (string field, string title)[] TypeFields =
        {
            ("weaponBulletStats", "Gun"), ("weaponCannonStats", "Cannon"),
            ("weaponMissileStats", "Missile Launcher"), ("weaponSniperStats", "Sniper"),
            ("cockpitStats", "Cockpit"), ("wingStats", "Wing"), ("engineStats", "Engine"),
            ("thrusterStats", "Thruster"), ("tailStats", "Tail"), ("hullStats", "Hull"), ("cargoStats", "Cargo"),
        };

        static readonly (string field, string title)[] BulletFields =
        {
            ("weaponBulletBankIndex", "Gun Bullet"), ("weaponBulletBankScale", "Gun Bullet Size"),
            ("weaponCannonBankIndex", "Cannon Bullet"), ("weaponCannonBankScale", "Cannon Bullet Size"),
            ("weaponMissileBankIndex", "Missile Bullet"), ("weaponMissileBankScale", "Missile Bullet Size"),
            ("weaponSniperBankIndex", "Sniper Bullet"), ("weaponSniperBankScale", "Sniper Bullet Size"),
        };

        readonly MegaShipCatalog _catalog;
        readonly SerializedObject _serialized;

        /// <summary>Parts whose stats are not their part type's. Null means "look again".</summary>
        List<PartTypeStatsApplier.PartBehind> _behind;

        /// <summary>[UNITY] Goes up with every edit and undo, so the list above is only made when needed.</summary>
        int _behindAtChange;

        /// <summary>True after the button changed parts, until the next draw reports it.</summary>
        bool _applied;

        public TitanPartsInspectorUI(MegaShipCatalog catalog)
        {
            _catalog = catalog;
            _serialized = new SerializedObject(catalog);
        }

        public MegaShipCatalog Catalog => _catalog;

        /// <summary>One foldout per part, with its type and how many Titans use it.</summary>
        /// <param name="search">Only show parts whose name or type contains this.</param>
        /// <param name="report">Usage counts from the last check. May be null.</param>
        /// <returns>True when the user changed something.</returns>
        public bool DrawParts(string search, TitanUpdateReport report)
        {
            EditorGUILayout.HelpBox(
                "A part's name decides its type. To turn a part into an engine, rename its prefab to something like "
                + "CraizanStar_Engine and press Update Everything. Open a row to change its stats. Every Titan with "
                + "that part gets them when you press Update Everything. The stats are for a part at size 1: a "
                + "bigger or smaller copy on a Titan gives more or less, the same as on regular ships.",
                MessageType.None);

            BeginEdits();
            SerializedProperty list = _serialized.FindProperty("uniqueComponents");
            string needle = (search ?? string.Empty).Trim();
            int shown = 0;
            MegaShipComponentEntry replace = null;
            // The list can shrink while drawing if an update runs, so both counts are checked.
            for (int i = 0; i < list.arraySize && i < _catalog.uniqueComponents.Count; i++)
            {
                MegaShipComponentEntry row = _catalog.uniqueComponents[i];
                if (row == null || !IsMatch(row, needle))
                    continue;
                shown++;
                if (DrawPart(list.GetArrayElementAtIndex(i), row, report))
                    replace = row;
            }

            if (shown == 0)
                EditorGUILayout.LabelField("No parts match.");
            bool changed = EndEdits();
            if (replace == null)
                return changed;

            Undo.RecordObject(_catalog, "Replace Titan Part Stats");
            replace.stats = _catalog.GetStatsForPartType(replace.partType);
            EditorUtility.SetDirty(_catalog);
            return true;
        }

        /// <summary>Starting stats per part type, then every setting that all Titans share.</summary>
        /// <returns>True when the user changed something.</returns>
        public bool DrawPartTypes()
        {
            EditorGUILayout.HelpBox(
                "Starting stats for each type of Titan part. A new part, or one that changes type, begins with these. "
                + "Changing them does not touch parts that already have stats until you press the button below. "
                + "Then press Update Everything to carry the new stats to the Titans.",
                MessageType.None);
            DrawApplyButton();

            BeginEdits();
            var drawn = new HashSet<string>(StringComparer.Ordinal)
            {
                // Unity's own script field, and the two lists that have a tab of their own.
                "m_Script", "uniqueComponents", "entries",
            };
            for (int i = 0; i < TypeFields.Length; i++)
                DrawField(TypeFields[i], drawn);
            EditorGUILayout.Space(6);
            for (int i = 0; i < BulletFields.Length; i++)
                DrawField(BulletFields[i], drawn);

            EditorGUILayout.Space(6);
            bool open = SessionState.GetBool(StatePrefix + "Settings", false);
            bool nowOpen = EditorGUILayout.Foldout(
                open, "Settings For All Titans (size, health, speed, price, camera, pictures)", true);
            if (nowOpen != open)
                SessionState.SetBool(StatePrefix + "Settings", nowOpen);

            if (nowOpen)
            {
                // Whatever is not drawn above, so a setting added later shows up by itself.
                SerializedProperty property = _serialized.GetIterator();
                for (bool enter = true; property.NextVisible(enter); enter = false)
                {
                    if (!drawn.Contains(property.name))
                        EditorGUILayout.PropertyField(property, true);
                }
            }

            bool changed = EndEdits() || _applied;
            _applied = false;
            return changed;
        }

        /// <summary>Brings every Titan part in step with its part type, after asking.</summary>
        void DrawApplyButton()
        {
            int change = EditorUtility.GetDirtyCount(_catalog);
            if (_behind == null || _behindAtChange != change)
            {
                _behind = PartTypeStatsApplier.FindBehind(_catalog);
                _behindAtChange = change;
            }

            if (!PartTypeStatsApplier.DrawButton(_behind))
                return;

            // [UNITY] Runs after drawing: a dialog in the middle of drawing upsets the layout.
            List<PartTypeStatsApplier.PartBehind> behind = _behind;
            EditorApplication.delayCall += () =>
            {
                if (_catalog == null || !PartTypeStatsApplier.Confirm(behind))
                    return;
                PartTypeStatsApplier.Apply(_catalog);
                _behind = null;
                _applied = true;
                UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
            };
        }

        void DrawField((string field, string title) item, HashSet<string> drawn)
        {
            SerializedProperty property = _serialized.FindProperty(item.field);
            drawn.Add(item.field);
            EditorGUILayout.PropertyField(property, new GUIContent(item.title, property.tooltip), true);
        }

        void BeginEdits()
        {
            _serialized.Update();
            EditorGUI.BeginChangeCheck();
        }

        bool EndEdits()
        {
            EditorGUI.EndChangeCheck();
            // Opening a foldout also counts as a change to the GUI, so ask what was really stored.
            if (!_serialized.ApplyModifiedProperties())
                return false;
            MegaShipCatalog.InvalidateCache();
            return true;
        }

        /// <returns>True when Replace With Part Type Stats was pressed.</returns>
        static bool DrawPart(SerializedProperty property, MegaShipComponentEntry row, TitanUpdateReport report)
        {
            Rect line = EditorGUILayout.GetControlRect();
            // Room for the foldout arrow, which Unity draws left of the row.
            line.xMin += 14f;
            property.isExpanded = EditorGUI.Foldout(line, property.isExpanded, $"{row.displayName}  ({row.partType})", true);

            string usage = DescribeUsage(row, report);
            if (usage != null)
            {
                const float width = 170f;
                GUI.Label(new Rect(line.xMax - width, line.y, width, line.height), usage, RightLabel);
            }

            if (!property.isExpanded)
                return false;

            EditorGUI.indentLevel += 2;
            if (row.isWeapon || ShipFamilyPartTypes.IsWeapon(row.partType))
            {
                EditorGUILayout.PropertyField(property.FindPropertyRelative("isLaser"));
                EditorGUILayout.PropertyField(
                    property.FindPropertyRelative("bulletPrefabIndex"), new GUIContent("Bullet Type"));
            }

            SerializedProperty stat = property.FindPropertyRelative("stats");
            SerializedProperty end = stat.GetEndProperty();
            for (bool enter = true; stat.NextVisible(enter) && !SerializedProperty.EqualContents(stat, end); enter = false)
                EditorGUILayout.PropertyField(stat);
            EditorGUI.indentLevel -= 2;

            Rect button = EditorGUILayout.GetControlRect();
            button.xMin += 30f;
            return GUI.Button(button, "Replace With Part Type Stats");
        }

        /// <summary>"57 in 39 Titans", "not used", or null before the first check.</summary>
        static string DescribeUsage(MegaShipComponentEntry row, TitanUpdateReport report)
        {
            if (report == null)
                return null;
            return report.partInfo.TryGetValue(row.displayName, out ShipFamilyPartInfo part)
                ? $"{part.placed} in {part.ships} Titans"
                : "not used";
        }

        static GUIStyle _rightLabel;

        static GUIStyle RightLabel => _rightLabel ??
            (_rightLabel = new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleRight });

        static bool IsMatch(MegaShipComponentEntry row, string needle) =>
            needle.Length == 0
            || (row.displayName ?? string.Empty).IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0
            || (row.partType ?? string.Empty).IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
#endif
