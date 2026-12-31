using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace TitanOrbit.Editor.Build
{
    /// <summary>
    /// [EDITOR] Shrinks CPU-readable planet textures while a dedicated server build runs, then puts
    /// every import setting back. Unity strips normal textures from a server build but keeps readable
    /// ones, and 28 planet maps at 4096x2048 RGBA32 added 1.2 GB to a server that never draws them.
    /// <para>
    /// This cannot be a permanent import setting: Unity 6000.4 imports server textures from the
    /// "Standalone" slot and ignores "Server", so a saved override would also blur the Windows client
    /// and the Editor. Textures stay readable, so any height lookup still works, only coarser.
    /// </para>
    /// </summary>
    internal sealed class TitanOrbitServerTextureShrink : IDisposable
    {
        const string PlanetTextureFolder = "Assets/Plugins/CW/SpaceGraphicsToolkit/Packs/PLANETS/Textures";
        const string StandalonePlatform = "Standalone";
        const int ServerMaxSize = 32;

        /// <summary>Original .meta files live here during a build, so a crash cannot lose them.</summary>
        static readonly string BackupFolder = Path.Combine("Library", "TitanOrbitServerTextureBackup");

        /// <summary>Shrinks the textures. Dispose the result after the build to restore them.</summary>
        internal static TitanOrbitServerTextureShrink Begin()
        {
            // --- Begin ---
            RestoreAll();

            var paths = new List<string>();
            foreach (string guid in AssetDatabase.FindAssets("t:Texture2D", new[] { PlanetTextureFolder }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (AssetImporter.GetAtPath(path) is TextureImporter importer && importer.isReadable)
                    paths.Add(path);
            }

            // --- Back up every .meta before the first change ---
            Directory.CreateDirectory(BackupFolder);
            foreach (string path in paths)
                File.Copy(path + ".meta", BackupPathFor(path), overwrite: true);

            var scope = new TitanOrbitServerTextureShrink();
            try
            {
                AssetDatabase.StartAssetEditing();
                try
                {
                    foreach (string path in paths)
                    {
                        var importer = (TextureImporter)AssetImporter.GetAtPath(path);
                        TextureImporterPlatformSettings settings = importer.GetPlatformTextureSettings(StandalonePlatform);
                        settings.name = StandalonePlatform;
                        settings.overridden = true;
                        settings.maxTextureSize = ServerMaxSize;
                        importer.SetPlatformTextureSettings(settings);
                        importer.SaveAndReimport();
                    }
                }
                finally
                {
                    AssetDatabase.StopAssetEditing();
                }
            }
            catch
            {
                scope.Dispose();
                throw;
            }

            Debug.Log($"[TitanOrbitBuild] Shrunk {paths.Count} readable planet texture(s) to {ServerMaxSize}px for this server build.");
            return scope;
        }

        public void Dispose()
        {
            // --- Dispose ---
            int restored = RestoreAll();
            if (restored > 0)
                Debug.Log($"[TitanOrbitBuild] Restored {restored} planet texture import setting(s) after the server build.");
        }

        /// <summary>If the Editor quit or crashed mid-build, put the settings back on the next load.</summary>
        [InitializeOnLoadMethod]
        static void RestoreAfterInterruptedBuild()
        {
            // --- RestoreAfterInterruptedBuild ---
            if (!Directory.Exists(BackupFolder))
                return;

            EditorApplication.delayCall += () =>
            {
                if (BuildPipeline.isBuildingPlayer)
                    return;
                int restored = RestoreAll();
                if (restored > 0)
                    Debug.LogWarning($"[TitanOrbitBuild] A server build was interrupted. Restored {restored} planet texture import setting(s).");
            };
        }

        static string BackupPathFor(string assetPath) =>
            Path.Combine(BackupFolder, Path.GetFileName(assetPath) + ".meta");

        /// <summary>Copies the original .meta files back byte for byte, so Git sees no change.</summary>
        static int RestoreAll()
        {
            // --- RestoreAll ---
            if (!Directory.Exists(BackupFolder))
                return 0;

            int restored = 0;
            AssetDatabase.StartAssetEditing();
            try
            {
                foreach (string backup in Directory.GetFiles(BackupFolder, "*.meta"))
                {
                    string assetPath = PlanetTextureFolder + "/" + Path.GetFileNameWithoutExtension(backup);
                    if (!File.Exists(assetPath))
                        continue;
                    File.Copy(backup, assetPath + ".meta", overwrite: true);
                    AssetDatabase.ImportAsset(assetPath);
                    restored++;
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
            }

            Directory.Delete(BackupFolder, recursive: true);
            return restored;
        }
    }
}
