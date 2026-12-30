#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// Editor tools that scan <c>Assets/Prefabs/MEGA_Ships/</c> and write
    /// <c>Resources/MegaShipCatalog.asset</c>. Runtime never depends on this file.
    /// Everyday changes go through Update Everything on the Ship Families screen
    /// (<see cref="TitanPartUpdater"/>). The menu items here are for starting over.
    /// </summary>
    public static class MegaShipCatalogEditorMenu
    {
        const string CatalogAssetPath = "Assets/Resources/MegaShipCatalog.asset";
        const string MegaRoot = "Assets/Prefabs/MEGA_Ships";

        static readonly (MegaShipVisualFamily family, string folder)[] VisualFolders =
        {
            (MegaShipVisualFamily.CraizanStar, "CraizanStar (Mega)"),
            (MegaShipVisualFamily.GalacticLeopard, "GalacticLeopard (Mega)"),
            (MegaShipVisualFamily.GalacticOkamoto, "GalacticOkamoto (Mega)"),
        };

        /// <summary>Titan prefabs in the three folders that the catalog does not have yet, A to Z.</summary>
        internal static List<string> FindNewTitanPaths(MegaShipCatalog catalog)
        {
            var known = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < catalog.entries.Count; i++)
            {
                if (catalog.entries[i]?.prefab != null)
                    known.Add(AssetDatabase.GetAssetPath(catalog.entries[i].prefab));
            }

            var paths = new List<string>();
            for (int f = 0; f < VisualFolders.Length; f++)
                paths.AddRange(FindPrefabPathsInFolder(VisualFolders[f].folder).FindAll(path => !known.Contains(path)));
            return paths;
        }

        /// <summary>
        /// Puts new Titans at the end of the list, so the ones already there keep their
        /// <c>MEGA_###</c> number. Their part counts and totals still have to be worked out.
        /// </summary>
        internal static void AddTitans(MegaShipCatalog catalog, List<string> paths)
        {
            for (int i = 0; i < paths.Count; i++)
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(paths[i]);
                if (prefab == null)
                    continue;
                int folder = System.Array.FindIndex(
                    VisualFolders, item => paths[i].StartsWith(MegaRoot + "/" + item.folder + "/"));
                catalog.entries.Add(new MegaShipCatalogEntry
                {
                    catalogIndex = (ushort)catalog.entries.Count,
                    visualFamily = VisualFolders[Mathf.Max(0, folder)].family,
                    displayName = prefab.name,
                    prefab = prefab,
                });
            }
        }

        /// <summary>
        /// Recreates the hull list from the three visual-family folders (sorted paths,
        /// re-indexed). Preview sprites, display names, and exclusions are kept. Unique-component
        /// rows are reset from the type table — use Update Everything to keep hand-edits.
        /// </summary>
        [MenuItem("Titan Orbit/Titan Ships/Rebuild Catalog From Folders")]
        public static void RebuildCatalogFromFolders()
        {
            var catalog = LoadOrCreateCatalog();
            if (catalog.weaponBulletStats.firePower <= 0.01f
                && catalog.hullStats.healthCap <= 0.01f)
            {
                catalog.ApplyDefaultStaticStats();
            }

            var previousSprites = new Dictionary<string, Sprite>(System.StringComparer.OrdinalIgnoreCase);
            var previousTeamSprites = new Dictionary<string, List<ShipFamilyTeamMenuPreview>>(
                System.StringComparer.OrdinalIgnoreCase);
            var previousDisplayNames = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
            var leftOut = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < catalog.entries.Count; i++)
            {
                MegaShipCatalogEntry existing = catalog.entries[i];
                if (existing?.prefab == null)
                    continue;
                string keepPath = AssetDatabase.GetAssetPath(existing.prefab);
                if (string.IsNullOrEmpty(keepPath))
                    continue;
                if (existing.menuPreviewSprite != null)
                    previousSprites[keepPath] = existing.menuPreviewSprite;
                if (existing.teamMenuPreviewSprites != null && existing.teamMenuPreviewSprites.Count > 0)
                    previousTeamSprites[keepPath] = existing.teamMenuPreviewSprites;
                if (!string.IsNullOrWhiteSpace(existing.displayName))
                    previousDisplayNames[keepPath] = existing.displayName.Trim();
                if (existing.leaveOut)
                    leftOut.Add(keepPath);
            }

            catalog.entries.Clear();
            ushort nextIndex = 0;

            for (int f = 0; f < VisualFolders.Length; f++)
            {
                List<string> paths = FindPrefabPathsInFolder(VisualFolders[f].folder);
                for (int i = 0; i < paths.Count; i++)
                {
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(paths[i]);
                    if (prefab == null)
                        continue;

                    previousSprites.TryGetValue(paths[i], out Sprite keepSprite);
                    previousTeamSprites.TryGetValue(paths[i], out List<ShipFamilyTeamMenuPreview> keepTeams);
                    previousDisplayNames.TryGetValue(paths[i], out string keepName);
                    catalog.entries.Add(new MegaShipCatalogEntry
                    {
                        catalogIndex = nextIndex,
                        visualFamily = VisualFolders[f].family,
                        displayName = !string.IsNullOrWhiteSpace(keepName) ? keepName : prefab.name,
                        prefab = prefab,
                        leaveOut = leftOut.Contains(paths[i]),
                        menuPreviewSprite = keepSprite,
                        teamMenuPreviewSprites = keepTeams ?? new List<ShipFamilyTeamMenuPreview>(),
                    });
                    nextIndex++;
                }
            }

            int components = MegaShipComponentInventory.RefreshAll(catalog, keepManualStats: false);
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssets();
            MegaShipCatalog.InvalidateCache();
            Debug.Log(
                $"[MegaShipCatalog] Rebuilt {catalog.entries.Count} MEGA hulls " +
                $"({components} unique components) into {CatalogAssetPath}.");
        }

        /// <summary>Renders 5-team theatrical 3/4 hero thumbs and assigns teamMenuPreviewSprites.</summary>
        [MenuItem("Titan Orbit/Titan Ships/Generate Theatrical Menu Previews")]
        public static void GenerateTheatricalMenuPreviews()
        {
            var catalog = AssetDatabase.LoadAssetAtPath<MegaShipCatalog>(CatalogAssetPath);
            if (catalog == null)
            {
                Debug.LogError($"[MegaShipCatalog] Missing {CatalogAssetPath}. Run Rebuild Catalog From Folders first.");
                return;
            }

            Undo.RecordObject(catalog, "Generate MEGA Theatrical Menu Previews");
            MegaShipMenuPreviewGenerator.GenerateTheatricalForCatalog(catalog);
        }

        /// <summary>Bakes MEGA chassis into the Entities Graphics visual catalog after a rebuild.</summary>
        [MenuItem("Titan Orbit/Titan Ships/Bake Titan Visual Catalog Entries")]
        public static void BakeMegaVisualCatalogEntries()
        {
            RebuildCatalogFromFolders();

            var mega = AssetDatabase.LoadAssetAtPath<MegaShipCatalog>(CatalogAssetPath);
            var visual = AssetDatabase.LoadAssetAtPath<ShipChassisVisualCatalog>(
                "Assets/Resources/ShipChassisVisualCatalog.asset");
            if (mega == null || visual == null)
            {
                Debug.LogError("[MegaShipCatalog] MegaShipCatalog or ShipChassisVisualCatalog missing.");
                return;
            }

            int baked = 0;
            for (int i = 0; i < mega.entries.Count; i++)
            {
                var entry = mega.entries[i];
                if (entry == null || entry.prefab == null)
                    continue;

                string chassisId = MegaShipCatalog.FormatChassisId(i);
                var visualEntry = ShipChassisPrefabBakeUtility.BakeVisualEntry(
                    entry.prefab,
                    chassisId,
                    family: null,
                    TitanOrbit.Core.TeamId.TeamA);
                visual.UpsertEntry(visualEntry);
                baked++;
            }

            EditorUtility.SetDirty(visual);
            AssetDatabase.SaveAssets();
            Debug.Log($"[MegaShipCatalog] Baked {baked} MEGA visual entries.");
        }

        static List<string> FindPrefabPathsInFolder(string familyFolder)
        {
            string folder = Path.Combine(MegaRoot, familyFolder).Replace('\\', '/');
            string[] guids = AssetDatabase.FindAssets("t:Prefab", new[] { folder });
            var paths = new List<string>(guids.Length);
            for (int i = 0; i < guids.Length; i++)
                paths.Add(AssetDatabase.GUIDToAssetPath(guids[i]));
            paths.Sort(System.StringComparer.OrdinalIgnoreCase);
            return paths;
        }

        static MegaShipCatalog LoadOrCreateCatalog()
        {
            var existing = AssetDatabase.LoadAssetAtPath<MegaShipCatalog>(CatalogAssetPath);
            if (existing != null)
                return existing;

            Directory.CreateDirectory("Assets/Resources");
            var created = ScriptableObject.CreateInstance<MegaShipCatalog>();
            created.ApplyDefaultStaticStats();
            AssetDatabase.CreateAsset(created, CatalogAssetPath);
            return created;
        }
    }
}
#endif
