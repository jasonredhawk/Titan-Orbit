#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using TitanOrbit.Data;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// [EDITOR] Draws the parts and part types stored on <see cref="ShipFamilyPartCalcProfileSet"/>.
    /// The Ship Families screen shows them as tabs, and the profile set's own inspector shows the
    /// same thing, so there is only one version of each list.
    /// <para>
    /// Rows are drawn by <see cref="ShipFamilyPartNameMappingDrawer"/> and
    /// <see cref="ShipFamilyPartCalcProfileDrawer"/>. Edits here are the master numbers. Families get
    /// them when <see cref="ShipFamilyPartUpdater"/> runs.
    /// </para>
    /// </summary>
    public sealed class ShipFamilyPartsInspectorUI
    {
        readonly ShipFamilyPartCalcProfileSet _set;
        readonly SerializedObject _serialized;

        /// <summary>Parts whose stats are not their part type's. Null means "look again".</summary>
        List<PartTypeStatsApplier.PartBehind> _behind;

        /// <summary>[UNITY] Goes up with every edit and undo, so the list above is only made when needed.</summary>
        int _behindAtChange;

        /// <summary>True after the button changed parts, until the next draw reports it.</summary>
        bool _applied;

        public ShipFamilyPartsInspectorUI(ShipFamilyPartCalcProfileSet set)
        {
            _set = set;
            _serialized = new SerializedObject(set);
        }

        /// <summary>One foldout per part, with its type and how many ships use it.</summary>
        /// <param name="familyId">Family to show, or empty for all.</param>
        /// <param name="search">Only show parts whose name or type contains this.</param>
        /// <param name="report">Usage counts from the last check. May be null.</param>
        /// <returns>True when the user changed something.</returns>
        public bool DrawParts(string familyId, string search, ShipFamilyUpdateReport report)
        {
            EditorGUILayout.HelpBox(
                "A part's name decides its type. To turn a part into a weapon, rename its prefab to something like "
                + "HyperFalcon_Weapon and press Update Everything. Open a row to change its type or stats by hand.",
                MessageType.None);

            _serialized.Update();
            // [UNITY] Undo swaps the rows behind the quick lookups, and each part asks for its type's categories.
            _set.InvalidateLookups();
            EditorGUI.BeginChangeCheck();
            SerializedProperty list = _serialized.FindProperty("nameMappings");
            string needle = (search ?? string.Empty).Trim();
            int shown = 0;
            // The list can shrink while drawing if an update runs, so both counts are checked.
            for (int i = 0; i < list.arraySize && i < _set.nameMappings.Count; i++)
            {
                ShipFamilyPartNameMapping row = _set.nameMappings[i];
                if (row == null || !IsInFamily(row, familyId) || !IsMatch(row, needle))
                    continue;
                shown++;
                DrawPart(list.GetArrayElementAtIndex(i), row, report);
            }

            if (shown == 0)
                EditorGUILayout.LabelField("No parts match.");
            return EndEdits();
        }

        /// <summary>Starting stats for each type of part, plus the one global mesh growth setting.</summary>
        /// <returns>True when the user changed something.</returns>
        public bool DrawPartTypes()
        {
            EditorGUILayout.HelpBox(
                "Starting stats for each type of part. A new part, or one that changes type, begins with these. "
                + "Changing them does not touch parts that already have stats until you press the button below. "
                + "Then press Update Everything to carry the new stats to the ships.",
                MessageType.None);
            DrawApplyButton();

            _serialized.Update();
            EditorGUI.BeginChangeCheck();
            EditorGUILayout.PropertyField(_serialized.FindProperty("partProfiles"), new GUIContent("Part Types"), true);
            EditorGUILayout.Space(6);
            SerializedProperty growth = _serialized.FindProperty("globalUpgradeScaleMultiplier");
            EditorGUILayout.PropertyField(growth, new GUIContent("Upgrade Growth", growth.tooltip));
            bool changed = EndEdits() || _applied;
            _applied = false;
            return changed;
        }

        /// <summary>Brings every part in step with its part type, after asking.</summary>
        void DrawApplyButton()
        {
            int change = EditorUtility.GetDirtyCount(_set);
            if (_behind == null || _behindAtChange != change)
            {
                _behind = PartTypeStatsApplier.FindBehind(_set);
                _behindAtChange = change;
            }

            if (!PartTypeStatsApplier.DrawButton(_behind))
                return;

            // [UNITY] Runs after drawing: a dialog in the middle of drawing upsets the layout.
            List<PartTypeStatsApplier.PartBehind> behind = _behind;
            EditorApplication.delayCall += () =>
            {
                if (_set == null || !PartTypeStatsApplier.Confirm(behind))
                    return;
                PartTypeStatsApplier.Apply(_set);
                _behind = null;
                _applied = true;
                UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
            };
        }

        bool EndEdits()
        {
            bool changed = EditorGUI.EndChangeCheck();
            _serialized.ApplyModifiedProperties();
            if (changed)
                _set.InvalidateLookups();
            return changed;
        }

        static void DrawPart(
            SerializedProperty property, ShipFamilyPartNameMapping row, ShipFamilyUpdateReport report)
        {
            Rect rect = EditorGUILayout.GetControlRect(true, EditorGUI.GetPropertyHeight(property, true));
            // Room for the foldout arrow, which Unity draws left of the row.
            rect.xMin += 14f;
            EditorGUI.PropertyField(rect, property, true);

            string usage = DescribeUsage(row, report);
            if (usage == null || Event.current.type != EventType.Repaint)
                return;
            const float width = 170f;
            var right = new Rect(rect.xMax - width, rect.y, width, EditorGUIUtility.singleLineHeight);
            GUI.Label(right, usage, RightLabel);
        }

        /// <summary>"57 in 39 ships", "not used", or null before the first check.</summary>
        static string DescribeUsage(ShipFamilyPartNameMapping row, ShipFamilyUpdateReport report)
        {
            if (report == null)
                return null;
            if (!report.partInfo.TryGetValue(row.discoveredName, out ShipFamilyPartInfo part))
                return "no such prefab";
            return part.placed == 0 ? "not used" : $"{part.placed} in {part.ships} ships";
        }

        static GUIStyle _rightLabel;

        static GUIStyle RightLabel => _rightLabel ??
            (_rightLabel = new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleRight });

        static bool IsInFamily(ShipFamilyPartNameMapping row, string familyId) =>
            string.IsNullOrEmpty(familyId)
            || (row.discoveredName ?? string.Empty).StartsWith(familyId + "_", StringComparison.OrdinalIgnoreCase);

        static bool IsMatch(ShipFamilyPartNameMapping row, string needle) =>
            needle.Length == 0
            || (row.discoveredName ?? string.Empty).IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0
            || (row.partType ?? string.Empty).IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
#endif
