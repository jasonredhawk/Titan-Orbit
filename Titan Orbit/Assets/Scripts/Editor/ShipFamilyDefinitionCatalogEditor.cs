using TitanOrbit.Data;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// Inspector for the old <see cref="ShipFamilyDefinitionCatalog"/>. Its buttons now live on the
    /// Ship Families screen, which finds every family by itself.
    /// </summary>
    [CustomEditor(typeof(ShipFamilyDefinitionCatalog))]
    public class ShipFamilyDefinitionCatalogEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            EditorGUILayout.HelpBox(
                "Everything here moved to the Ship Families screen. Nothing uses this file any more, "
                + "so you can delete it.",
                MessageType.Info);
            if (GUILayout.Button("Open Ship Families", GUILayout.Height(30)))
                ShipFamilyBalanceRankCatalogEditor.OpenCatalogMenu();
        }
    }
}
