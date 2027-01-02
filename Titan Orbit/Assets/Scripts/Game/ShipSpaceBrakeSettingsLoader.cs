using TitanOrbit.Data;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Loads <see cref="ShipSpaceBrakeSettings"/> at play time so Inspector edits apply
    /// without rebaking SubScenes. Place on NceGameRoot (same pattern as ShipRammingSettingsLoader).
    /// Sole asset: <c>Assets/Resources/ShipSpaceBrakeSettings.asset</c> — Editor and player
    /// builds both use <see cref="Resources.Load"/> (no Data/ duplicate).
    /// MonoBehaviour — Unity component on a GameObject; runs on the main thread.
    /// </summary>
    public class ShipSpaceBrakeSettingsLoader : MonoBehaviour
    {
        /// <summary>[UNITY] Name passed to <see cref="Resources.Load"/> (no folder / extension).</summary>
        const string ResourcesLoadName = ShipSpaceBrakeSettingsCache.ResourcesLoadName;

        /// <summary>
        /// [UNITY] Drag the ShipSpaceBrakeSettings asset here, or leave empty to auto-load
        /// from Resources. Empty is the SampleScene default.
        /// </summary>
        [SerializeField] ShipSpaceBrakeSettings settings;

        /// <summary>Assigned settings (may be null before Awake).</summary>
        public ShipSpaceBrakeSettings Settings => settings;

        /// <summary>
        /// [UNITY] Publishes the asset into <see cref="ShipSpaceBrakeSettingsCache"/> before
        /// gameplay systems run, so the first motor tick already sees the Inspector value.
        /// </summary>
        void Awake()
        {
            // --- Resolve asset ---
            if (settings == null)
                settings = TryLoadDefaultAsset();

            if (settings != null)
            {
                settings.ClampValues();
                ShipSpaceBrakeSettingsCache.Settings = settings;
                return;
            }

            Debug.LogWarning(
                "[ShipSpaceBrakeSettingsLoader] No ShipSpaceBrakeSettings found. " +
                $"Create one via Assets → Create → Titan Orbit → Ship Space Brake Settings " +
                $"(expected at Assets/Resources/{ResourcesLoadName}.asset). Using code defaults until then.");
            ShipSpaceBrakeSettingsCache.ResolveOrDefault();
        }

        /// <summary>
        /// [UNITY] Loads the single Resources asset — same path in Editor Play Mode and player builds.
        /// </summary>
        static ShipSpaceBrakeSettings TryLoadDefaultAsset()
        {
            return Resources.Load<ShipSpaceBrakeSettings>(ResourcesLoadName);
        }
    }
}
