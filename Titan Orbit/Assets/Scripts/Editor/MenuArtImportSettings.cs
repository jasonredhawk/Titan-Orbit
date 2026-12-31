using UnityEditor;

namespace TitanOrbit.Editor
{
    /// <summary>
    /// [EDITOR] Browser download limits for small UI art. The generators call this so new or
    /// rebuilt pictures get the same WebGL cap as the existing ones. Other platforms are untouched.
    /// </summary>
    internal static class MenuArtImportSettings
    {
        /// <summary>Ship, part and store previews are drawn at 56-80 UI units.</summary>
        internal const int MenuPreviewWebGlMaxSize = 256;

        /// <summary>Badges are drawn at 88 UI units or smaller.</summary>
        internal const int BadgeWebGlMaxSize = 128;

        const string WebGlPlatform = "WebGL";

        /// <summary>Caps the WebGL size. Returns true when the importer changed and needs a reimport.</summary>
        internal static bool CapWebGlSize(TextureImporter importer, int maxSize)
        {
            // --- CapWebGlSize ---
            TextureImporterPlatformSettings webgl = importer.GetPlatformTextureSettings(WebGlPlatform);
            if (webgl.overridden && webgl.maxTextureSize <= maxSize)
                return false;

            webgl.name = WebGlPlatform;
            webgl.overridden = true;
            webgl.maxTextureSize = maxSize;
            webgl.format = TextureImporterFormat.Automatic;
            webgl.textureCompression = importer.textureCompression;
            importer.SetPlatformTextureSettings(webgl);
            return true;
        }
    }
}
