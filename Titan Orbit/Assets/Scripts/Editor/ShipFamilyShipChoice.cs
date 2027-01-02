#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using TitanOrbit.Data;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// [EDITOR] The Use checkbox of the Ship Families screen: writes the designer's choice to
    /// the asset that owns the ship, and copies it back onto the worksheet rows.
    /// <para>
    /// [TITAN-ORBIT] The two kinds of ship work differently. A Titan's choice sits on
    /// <see cref="MegaShipCatalogEntry.leaveOut"/>, which the game itself reads, so it counts from
    /// the next match. A family ship's choice sits on <see cref="ShipFamilyListedShip.leaveOut"/>,
    /// which only the editor reads. It counts once the upgrade tree is rebuilt, because taking a
    /// ship out can move other ships to another level.
    /// </para>
    /// <para>
    /// A whole family has its own switch, <see cref="PlanetShipFamilyConfig.ShipFamilyEntry.leaveOut"/>.
    /// The game reads that one too. It leaves the family's ships and upgrade tree alone, so the
    /// family comes back exactly as it was.
    /// </para>
    /// Paired with <see cref="ShipFamilyBalanceRankCatalogEditor"/> and <see cref="ShipFamilyPartUpdater"/>.
    /// </summary>
    public static class ShipFamilyShipChoice
    {
        /// <summary>
        /// False when the ship is out of the game anyway, because it lacks parts. An excluded ship
        /// can always be ticked again.
        /// </summary>
        public static bool CanChoose(ShipFamilyBalanceRankRow row) =>
            row.leaveOut || string.IsNullOrEmpty(row.cutReason);

        /// <summary>True for a family ship that is excluded, but still in the tree until the next update.</summary>
        public static bool IsWaitingToLeave(ShipFamilyBalanceRankRow row) =>
            row.leaveOut && !IsTitan(row) && row.treeIndex >= 0;

        // --- Whole families ---

        /// <summary>True when no planet gets this family. False for null, so Titans can ask too.</summary>
        public static bool IsFamilyExcluded(ShipFamilyDefinition family)
        {
            int index = FindFamilyIndex(family);
            return index >= 0 && !PlanetShipFamilyConfig.LoadDefault().IsFamilyInGame(index);
        }

        /// <summary>Why this family cannot be excluded, or null when it can.</summary>
        public static string WhyFamilyMustStay(ShipFamilyDefinition family)
        {
            int index = FindFamilyIndex(family);
            if (index < 0)
                return "This family is not in the planet list (PlanetShipFamilyConfig), so no planet has it.";
            if (index == 0)
                return "Every team starts with this family, so it is always in the game.";
            return PlanetShipFamilyConfig.LoadDefault().GetNeutralFamilyCount() <= 1 && !IsFamilyExcluded(family)
                ? "It is the last family left for the neutral planets, so it has to stay."
                : null;
        }

        /// <summary>Takes a whole family out of the game, or puts it back. Ctrl+Z can undo it.</summary>
        public static void SetFamily(ShipFamilyDefinition family, bool leaveOut)
        {
            int index = FindFamilyIndex(family);
            if (index < 0 || (leaveOut && WhyFamilyMustStay(family) != null))
                return;
            PlanetShipFamilyConfig config = PlanetShipFamilyConfig.LoadDefault();
            Undo.RecordObject(config, leaveOut ? "Exclude Ship Family" : "Include Ship Family");
            config.families[index].leaveOut = leaveOut;
            EditorUtility.SetDirty(config);
            SaveFamilies();
        }

        /// <summary>Writes the family switches to disk if they changed. The game reads them from there.</summary>
        public static void SaveFamilies()
        {
            PlanetShipFamilyConfig config = PlanetShipFamilyConfig.LoadDefault();
            if (config == null || !EditorUtility.IsDirty(config))
                return;

            // The power bars remember the best ship, which may be from the family that just left.
            ShipFamilyPowerBarNorm.InvalidateCache();
            if (EditorUtility.IsPersistent(config))
                AssetDatabase.SaveAssetIfDirty(config);
        }

        static int FindFamilyIndex(ShipFamilyDefinition family)
        {
            PlanetShipFamilyConfig config = family != null ? PlanetShipFamilyConfig.LoadDefault() : null;
            return config?.families == null
                ? -1
                : config.families.FindIndex(entry => entry != null && entry.shipFamilyDefinition == family);
        }

        // --- Single ships ---

        /// <summary>Excludes or includes ships as one step that Ctrl+Z can undo.</summary>
        /// <param name="worksheet">Worksheet that holds the rows.</param>
        /// <param name="rows">Ships to change. Ones that already have this choice are skipped.</param>
        /// <param name="leaveOut">True to exclude them.</param>
        public static void Set(
            ShipFamilyBalanceRankCatalog worksheet, List<ShipFamilyBalanceRankRow> rows, bool leaveOut)
        {
            string undoName = leaveOut ? "Exclude Ships" : "Include Ships";
            var recorded = new HashSet<UnityEngine.Object>();
            for (int i = 0; i < rows.Count; i++)
            {
                ShipFamilyBalanceRankRow row = rows[i];
                if (row.leaveOut == leaveOut || !CanChoose(row))
                    continue;

                UnityEngine.Object owner = IsTitan(row) ? (UnityEngine.Object)row.megaCatalog : row.family;
                if (owner != null && recorded.Add(owner))
                    Undo.RecordObject(owner, undoName);

                // Look the ship up after recording, so the undo step holds the old value.
                if (IsTitan(row))
                {
                    MegaShipCatalogEntry titan = FindTitan(row);
                    if (titan != null)
                        titan.leaveOut = leaveOut;
                }
                else
                {
                    ShipFamilyListedShip listed = FindListed(row);
                    if (listed != null)
                        listed.leaveOut = leaveOut;
                }
            }

            foreach (UnityEngine.Object owner in recorded)
                EditorUtility.SetDirty(owner);
            Sync(worksheet);
            SaveTitans(worksheet);
        }

        /// <summary>
        /// Copies every choice from its asset onto the rows, and works out where each ship stands.
        /// Needed after an undo, or when the choice was changed on another screen.
        /// </summary>
        public static void Sync(ShipFamilyBalanceRankCatalog worksheet)
        {
            // Same answer as FindListed, without walking a family's list once per ship.
            var listedByGuid = new Dictionary<string, ShipFamilyListedShip>(StringComparer.Ordinal);
            var indexed = new HashSet<ShipFamilyDefinition>();
            bool changed = false;
            foreach (List<ShipFamilyBalanceRankRow> rows in new[] { worksheet.regularRows, worksheet.megaRows })
            {
                for (int i = 0; rows != null && i < rows.Count; i++)
                {
                    ShipFamilyBalanceRankRow row = rows[i];
                    if (row == null)
                        continue;

                    bool leaveOut;
                    if (IsTitan(row))
                    {
                        MegaShipCatalogEntry titan = FindTitan(row);
                        if (titan == null)
                            continue;
                        leaveOut = titan.leaveOut;
                    }
                    else
                    {
                        if (row.family == null)
                            continue;
                        if (indexed.Add(row.family))
                            IndexListedShips(row.family, listedByGuid);
                        if (!listedByGuid.TryGetValue(row.prefabGuid ?? string.Empty, out ShipFamilyListedShip listed))
                            continue;
                        leaveOut = listed.leaveOut;
                    }

                    ShipFamilyShipStatus status = StatusFor(row, leaveOut);
                    if (row.leaveOut == leaveOut && row.status == status)
                        continue;
                    row.leaveOut = leaveOut;
                    row.status = status;
                    changed = true;
                }
            }

            if (changed)
                EditorUtility.SetDirty(worksheet);
        }

        /// <summary>
        /// Writes the Titan catalog to disk if it has changes. Titans have no Update Everything step
        /// that would do it, so a tick has to be enough by itself.
        /// </summary>
        public static void SaveTitans(ShipFamilyBalanceRankCatalog worksheet)
        {
            MegaShipCatalog titans = worksheet.megaRows != null && worksheet.megaRows.Count > 0
                ? worksheet.megaRows[0]?.megaCatalog
                : null;
            if (titans == null || !EditorUtility.IsPersistent(titans) || !EditorUtility.IsDirty(titans))
                return;

            // The power bars remember the strongest Titan, which may have just been excluded.
            MegaShipCatalog.InvalidateCache();
            AssetDatabase.SaveAssetIfDirty(titans);
        }

        static bool IsTitan(ShipFamilyBalanceRankRow row) =>
            row.familyId == ShipFamilyBalanceRankBuilder.TitanFamilyId;

        /// <summary>
        /// Same rules as <see cref="ShipFamilyShipListUtility.ResolveStatus"/>, from numbers the row
        /// already has, so a tick does not have to open the prefab.
        /// </summary>
        static ShipFamilyShipStatus StatusFor(ShipFamilyBalanceRankRow row, bool leaveOut)
        {
            bool titan = IsTitan(row);
            bool inTree = !titan && row.treeIndex >= 0;
            if (leaveOut && !inTree)
                return ShipFamilyShipStatus.LeftOut;
            if (!string.IsNullOrEmpty(row.cutReason))
                return !titan && row.partCount == 0
                    ? ShipFamilyShipStatus.OnePieceModel
                    : ShipFamilyShipStatus.MissingParts;
            if (titan)
                return ShipFamilyShipStatus.InGame;
            if (!inTree)
                return ShipFamilyShipStatus.NotInTree;
            return row.treeIndex < ShipFamilyShipListUtility.TreeSlotCount
                ? ShipFamilyShipStatus.InGame
                : ShipFamilyShipStatus.PastLastSlot;
        }

        static void IndexListedShips(ShipFamilyDefinition family, Dictionary<string, ShipFamilyListedShip> dest)
        {
            for (int i = 0; family.shipList != null && i < family.shipList.Count; i++)
            {
                if (family.shipList[i] != null && !string.IsNullOrEmpty(family.shipList[i].prefabGuid))
                    dest[family.shipList[i].prefabGuid] = family.shipList[i];
            }
        }

        static ShipFamilyListedShip FindListed(ShipFamilyBalanceRankRow row) =>
            row.family == null ? null : row.family.shipList?.Find(
                ship => ship != null && ship.prefabGuid == row.prefabGuid);

        /// <summary>
        /// The Titan behind a row. Rebuilding the Titan catalog renumbers it, so the number only
        /// counts when the prefab agrees.
        /// </summary>
        static MegaShipCatalogEntry FindTitan(ShipFamilyBalanceRankRow row)
        {
            if (row.megaCatalog == null)
                return null;
            if (row.megaCatalog.TryGetEntry(row.treeIndex, out MegaShipCatalogEntry entry)
                && entry != null && entry.prefab == row.prefab)
                return entry;
            return row.prefab == null
                ? null
                : row.megaCatalog.entries.Find(other => other != null && other.prefab == row.prefab);
        }
    }
}
#endif
