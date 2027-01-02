#if UNITY_EDITOR
using TitanOrbit.Data;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// Hull-pool row tint: muted cyan when firepower is 0 (unarmed — stays in the
    /// catalog, not rolled into matches), orange when a non-firepower stat is still 0.
    /// Cyan wins when both apply. Grey is a hull the designer excluded. Theatrical previews and in-game team colors are unchanged.
    /// </summary>
    [CustomPropertyDrawer(typeof(MegaShipCatalogEntry))]
    public class MegaShipCatalogEntryDrawer : PropertyDrawer
    {
        /// <summary>Missing non-firepower stats (existing orange).</summary>
        static readonly Color MissingNonFirepowerColor = new Color(1f, 0.55f, 0.35f, 1f);

        /// <summary>Raw summed firepower is 0 — unfinished / unarmed hull.</summary>
        static readonly Color UnarmedFirepowerColor = new Color(0.40f, 0.78f, 0.94f, 1f);

        /// <summary>Excluded by the designer on the Ship Families screen.</summary>
        static readonly Color LeftOutColor = new Color(0.62f, 0.62f, 0.62f, 1f);

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
        {
            return EditorGUI.GetPropertyHeight(property, label, true);
        }

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            var firePower = property.FindPropertyRelative("summedStats.firePower");
            var nameProp = property.FindPropertyRelative("displayName");
            string name = nameProp != null ? nameProp.stringValue : label.text;
            var content = new GUIContent(string.IsNullOrEmpty(name) ? label.text : name);

            var leaveOut = property.FindPropertyRelative("leaveOut");
            bool excluded = leaveOut != null && leaveOut.boolValue;
            bool unarmed = firePower != null && firePower.floatValue <= 0.01f;
            bool hasMissing = !unarmed && HasMissingNonFirepower(property);

            // --- Precedence: grey (excluded) > cyan (0 firepower) > orange (missing other stats) > default ---
            if (excluded)
                content.tooltip = "Excluded with the checkbox on the Ship Families screen. It is not rolled into matches.";
            else if (unarmed)
                content.tooltip = "Firepower is 0. This hull stays in the catalog but is not rolled into matches.";
            else if (hasMissing)
                content.tooltip = "One or more non-firepower stats are 0 in the catalog. In-game they use Default Stats, then Minimum Stats.";

            Color prev = GUI.color;
            if (excluded)
                GUI.color = LeftOutColor;
            else if (unarmed)
                GUI.color = UnarmedFirepowerColor;
            else if (hasMissing)
                GUI.color = MissingNonFirepowerColor;
            EditorGUI.PropertyField(position, property, content, true);
            GUI.color = prev;
        }

        static bool HasMissingNonFirepower(SerializedProperty entry)
        {
            var summed = entry.FindPropertyRelative("summedStats");
            if (summed == null)
                return false;

            return FloatAtOrBelow(summed, "bulletSpeed")
                   || FloatAtOrBelow(summed, "bulletRange")
                   || FloatAtOrBelow(summed, "fireRate")
                   || FloatAtOrBelow(summed, "rammingPower")
                   || FloatAtOrBelow(summed, "healthCap")
                   || FloatAtOrBelow(summed, "healthRegen")
                   || FloatAtOrBelow(summed, "energyCap")
                   || FloatAtOrBelow(summed, "energyRegen")
                   || FloatAtOrBelow(summed, "moveSpeed")
                   || FloatAtOrBelow(summed, "accelerationCap")
                   || FloatAtOrBelow(summed, "turnSpeed")
                   || FloatAtOrBelow(summed, "maxPeople")
                   || FloatAtOrBelow(summed, "weaponRotationSpeed");
        }

        static bool FloatAtOrBelow(SerializedProperty summed, string field)
        {
            var prop = summed.FindPropertyRelative(field);
            return prop != null && prop.floatValue <= 0.01f;
        }
    }

    /// <summary>
    /// Inspector for <see cref="MegaShipCatalog"/>. Titans, their parts, and their settings are all on
    /// the Ship Families screen, so this mostly points there.
    /// </summary>
    [CustomEditor(typeof(MegaShipCatalog))]
    public class MegaShipCatalogEditor : UnityEditor.Editor
    {
        static bool _showEverything;

        public override void OnInspectorGUI()
        {
            EditorGUILayout.HelpBox(
                "This file holds every Titan and its part stats. The game reads it, so it stays a separate file. "
                + "You do not need to open it: the Titans tab of the Ship Families screen has it all.",
                MessageType.Info);
            if (GUILayout.Button("Open Ship Families", GUILayout.Height(30)))
            {
                ShipFamilyBalanceRankCatalogEditor.OpenFamily(ShipFamilyBalanceRankBuilder.TitanFamilyId);
                return;
            }

            EditorGUILayout.Space(6);
            _showEverything = EditorGUILayout.Foldout(_showEverything, "Show everything in this file", true);
            if (_showEverything)
                DrawDefaultInspector();
        }
    }
}

#endif
