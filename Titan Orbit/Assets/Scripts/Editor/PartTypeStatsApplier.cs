#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using TitanOrbit.Data;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// [EDITOR] Copies part type stats onto every part of that type in one press. Used by the Part
    /// Types tab of the Ship Families screen, for family parts and for Titan parts.
    /// <para>
    /// [TITAN-ORBIT] Each part keeps its own copy of its stats, so one part can be tuned alone. The
    /// price is that editing a part type changes nothing by itself. This finds the parts that are
    /// behind and brings them all along.
    /// </para>
    /// <para>
    /// Ships do not change here. They take their numbers from the parts when Update Everything runs
    /// (<see cref="ShipFamilyPartUpdater"/>), and the screen already says when that is needed.
    /// </para>
    /// </summary>
    public static class PartTypeStatsApplier
    {
        /// <summary>Stats closer than this are the same number. Saving to a file rounds a little.</summary>
        const float Tolerance = 0.00001f;

        /// <summary>One part whose stats are not the ones its part type has now.</summary>
        public struct PartBehind
        {
            /// <summary>Part name, such as HyperFalcon_Engine.</summary>
            public string Name;

            /// <summary>Part type, such as Engine.</summary>
            public string Type;
        }

        // --- Finding parts that are behind ----------------------------------------------------

        /// <summary>Family parts whose stats differ from their part type's.</summary>
        /// <remarks>
        /// A part's stats depend on the number in its name too (Engine2 is a bit stronger than
        /// Engine), and a part with two types gets both added up. The profile set works that out.
        /// </remarks>
        public static List<PartBehind> FindBehind(ShipFamilyPartCalcProfileSet set)
        {
            var behind = new List<PartBehind>();
            // The set keeps quick lookups that still hold the old numbers after an edit or an undo.
            set.InvalidateLookups();
            for (int i = 0; i < set.nameMappings.Count; i++)
            {
                ShipFamilyPartNameMapping row = set.nameMappings[i];
                // A row without stats of its own takes the part type's stats on the next update anyway.
                if (row == null || !row.hasBaseStats || row.IsUnmappedOrIgnore || !row.contributesAbilityStats
                    || string.IsNullOrWhiteSpace(row.discoveredName))
                    continue;

                ShipComponentAbilityStats wanted = set.EvaluatePartProfileStats(
                    row.discoveredName, set.GetAuthoringCategories(row.discoveredName));
                if (!SameStats(row.baseStats, wanted))
                    behind.Add(new PartBehind { Name = row.discoveredName, Type = row.partType });
            }

            return behind;
        }

        /// <summary>Titan parts whose stats differ from their part type's.</summary>
        public static List<PartBehind> FindBehind(MegaShipCatalog catalog)
        {
            var behind = new List<PartBehind>();
            for (int i = 0; i < catalog.uniqueComponents.Count; i++)
            {
                MegaShipComponentEntry row = catalog.uniqueComponents[i];
                if (HasTitanType(row) && !SameStats(row.stats, catalog.GetStatsForPartType(row.partType)))
                    behind.Add(new PartBehind { Name = row.displayName, Type = row.partType });
            }

            return behind;
        }

        /// <summary>False for parts that are left out on purpose. Those must not get hull stats.</summary>
        static bool HasTitanType(MegaShipComponentEntry row) =>
            row != null && !string.IsNullOrWhiteSpace(row.partType)
            && !string.Equals(row.partType, ShipFamilyPartTypes.Ignore, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(row.partType, ShipFamilyPartTypes.Unmapped, StringComparison.OrdinalIgnoreCase);

        // --- Applying -------------------------------------------------------------------------

        /// <summary>Gives every family part the stats of its part type. Ctrl+Z undoes it in one step.</summary>
        /// <returns>How many parts changed.</returns>
        public static int Apply(ShipFamilyPartCalcProfileSet set)
        {
            List<PartBehind> behind = FindBehind(set);
            if (behind.Count == 0)
                return 0;

            Undo.RecordObject(set, "Give Part Type Stats To All Parts");
            int changed = 0;
            for (int i = 0; i < behind.Count; i++)
            {
                if (set.SeedNameMappingBaseStats(behind[i].Name, overwrite: true))
                    changed++;
            }

            // [UNITY] Without this, Unity would not know the file has to be saved.
            EditorUtility.SetDirty(set);
            return changed;
        }

        /// <summary>Gives every Titan part the stats of its part type. Ctrl+Z undoes it in one step.</summary>
        /// <returns>How many parts changed.</returns>
        public static int Apply(MegaShipCatalog catalog)
        {
            Undo.RecordObject(catalog, "Give Part Type Stats To All Titan Parts");
            int changed = 0;
            for (int i = 0; i < catalog.uniqueComponents.Count; i++)
            {
                MegaShipComponentEntry row = catalog.uniqueComponents[i];
                if (!HasTitanType(row))
                    continue;
                MegaShipPartStats wanted = catalog.GetStatsForPartType(row.partType);
                if (SameStats(row.stats, wanted))
                    continue;
                row.stats = wanted;
                changed++;
            }

            if (changed > 0)
            {
                EditorUtility.SetDirty(catalog);
                MegaShipCatalog.InvalidateCache();
            }

            return changed;
        }

        /// <summary>
        /// Compares every number in two stat blocks. [STANDARD] Reflection reads the fields by
        /// itself, so a stat added later is compared too. Slow, but this is a tool, not the game.
        /// </summary>
        static bool SameStats<T>(T a, T b) where T : struct
        {
            object boxedA = a, boxedB = b;
            FieldInfo[] fields = typeof(T).GetFields(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i].FieldType != typeof(float))
                    continue;
                float x = (float)fields[i].GetValue(boxedA), y = (float)fields[i].GetValue(boxedB);
                if (Mathf.Abs(x - y) > Tolerance * Mathf.Max(1f, Mathf.Abs(x)))
                    return false;
            }

            return true;
        }

        // --- The button -----------------------------------------------------------------------

        /// <summary>"33 Hull, 5 Wing, 4 Engine", most first.</summary>
        public static string DescribeTypes(List<PartBehind> behind)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < behind.Count; i++)
            {
                counts.TryGetValue(behind[i].Type, out int count);
                counts[behind[i].Type] = count + 1;
            }

            var types = new List<KeyValuePair<string, int>>(counts);
            types.Sort((a, b) => b.Value != a.Value ? b.Value.CompareTo(a.Value) : string.CompareOrdinal(a.Key, b.Key));
            var text = new StringBuilder();
            for (int i = 0; i < types.Count; i++)
                text.Append(i > 0 ? ", " : string.Empty).Append(types[i].Value).Append(' ').Append(types[i].Key);
            return text.ToString();
        }

        /// <summary>
        /// The one button on a Part Types tab, with how many parts it would change. It is grey when
        /// every part is already in step.
        /// </summary>
        /// <param name="behind">Parts that are behind, from FindBehind.</param>
        /// <returns>True when it was pressed.</returns>
        public static bool DrawButton(List<PartBehind> behind)
        {
            using (new EditorGUI.DisabledScope(behind.Count == 0))
            {
                string label = behind.Count == 0
                    ? "Every Part Has These Stats"
                    : $"Give These Stats To All Parts ({behind.Count})";
                if (!GUILayout.Button(new GUIContent(label, DescribeTypes(behind)), GUILayout.Height(30)))
                    return false;
            }

            return true;
        }

        /// <summary>Says what will change and asks first, because hand-made part stats are replaced.</summary>
        public static bool Confirm(List<PartBehind> behind)
        {
            const int shown = 12;
            var names = new StringBuilder();
            for (int i = 0; i < behind.Count && i < shown; i++)
                names.Append("\n    ").Append(behind[i].Name);
            if (behind.Count > shown)
                names.Append("\n    and ").Append(behind.Count - shown).Append(" more");
            string parts = behind.Count == 1 ? "1 part gets" : behind.Count + " parts get";
            return EditorUtility.DisplayDialog(
                "Give Part Type Stats To All Parts",
                $"{parts} the stats of their part type: {DescribeTypes(behind)}.\n{names}\n\n"
                + "Stats you typed into one of these parts by hand are replaced. Ctrl+Z undoes it.\n\n"
                + "Press Update Everything afterwards to carry the new stats to the ships.",
                "Give Them These Stats", "Cancel");
        }
    }
}
#endif
