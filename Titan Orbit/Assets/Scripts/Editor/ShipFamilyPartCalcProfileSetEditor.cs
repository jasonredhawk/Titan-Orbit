using TitanOrbit.Data;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// Finds the project-wide <see cref="ShipFamilyPartCalcProfileSet"/> under Resources. Every ship
    /// family tool reads part types and stats from it.
    /// </summary>
    public static class ShipFamilyPartCalcProfileSetEditorUtility
    {
        /// <summary>Loads the Resources asset or finds any ProfileSet in the project.</summary>
        public static ShipFamilyPartCalcProfileSet FindOrLoadShared()
        {
            var fromResources = ShipFamilyPartCalcProfileSet.LoadShared();
            if (fromResources != null)
                return fromResources;

            string[] guids = AssetDatabase.FindAssets("t:ShipFamilyPartCalcProfileSet");
            if (guids == null || guids.Length == 0)
                return null;
            return AssetDatabase.LoadAssetAtPath<ShipFamilyPartCalcProfileSet>(
                AssetDatabase.GUIDToAssetPath(guids[0]));
        }
    }

    /// <summary>
    /// Inspector for <see cref="ShipFamilyPartCalcProfileSet"/>. The same lists are on the Parts and
    /// Part Types tabs of the Ship Families screen, next to the ships they belong to, so this mostly
    /// points there.
    /// </summary>
    [CustomEditor(typeof(ShipFamilyPartCalcProfileSet))]
    public class ShipFamilyPartCalcProfileSetEditor : UnityEditor.Editor
    {
        ShipFamilyPartsInspectorUI _parts;
        string _search = string.Empty;
        bool _showTypes;

        public override void OnInspectorGUI()
        {
            EditorGUILayout.HelpBox(
                "This file holds the type and stats of every part. The game reads it, so it stays a separate file. "
                + "You do not need to open it: the Ship Families screen has the same lists, with your ships.",
                MessageType.Info);
            if (GUILayout.Button("Open Ship Families", GUILayout.Height(30)))
            {
                ShipFamilyBalanceRankCatalogEditor.OpenParts(null);
                return;
            }

            EditorGUILayout.Space(6);
            _parts = _parts ?? new ShipFamilyPartsInspectorUI((ShipFamilyPartCalcProfileSet)target);
            _showTypes = GUILayout.Toolbar(_showTypes ? 1 : 0, new[] { "Parts", "Part Types" }) == 1;
            if (_showTypes)
            {
                _parts.DrawPartTypes();
                return;
            }

            _search = EditorGUILayout.TextField("Search", _search);
            _parts.DrawParts(null, _search, null);
        }
    }
}
