using TitanOrbit.Data;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Loads <see cref="ShipBulletRecoilSettings"/> at play time so Inspector edits apply
    /// without rebaking SubScenes. Place on NceGameRoot (same pattern as ShipRammingSettingsLoader).
    /// Sole asset: <c>Assets/Resources/ShipBulletRecoilSettings.asset</c> — Editor and player
    /// builds both use <see cref="Resources.Load"/> (no Data/ duplicate).
    /// </summary>
    public class ShipBulletRecoilSettingsLoader : MonoBehaviour
    {
        /// <summary>[UNITY] Name passed to <see cref="Resources.Load"/> (no folder / extension).</summary>
        const string ResourcesLoadName = "ShipBulletRecoilSettings";

        /// <summary>[UNITY] Drag the ShipBulletRecoilSettings asset here, or leave empty to auto-load.</summary>
        [SerializeField] ShipBulletRecoilSettings settings;

        /// <summary>Assigned settings (may be null before Awake).</summary>
        public ShipBulletRecoilSettings Settings => settings;

        /// <summary>
        /// [UNITY] Publishes the asset into <see cref="ShipBulletRecoilSettingsCache"/> before gameplay systems run.
        /// </summary>
        void Awake()
        {
            // --- Resolve asset ---
            if (settings == null)
                settings = TryLoadDefaultAsset();

            if (settings != null)
            {
                settings.ClampValues();
                ShipBulletRecoilSettingsCache.Settings = settings;
                return;
            }

            Debug.LogWarning(
                "[ShipBulletRecoilSettingsLoader] No ShipBulletRecoilSettings found. " +
                $"Create one via Assets → Create → Titan Orbit → Ship Bullet Recoil Settings " +
                $"(expected at Assets/Resources/{ResourcesLoadName}.asset). Using code defaults until then.");
            ShipBulletRecoilSettingsCache.ResolveOrDefault();
        }

        /// <summary>
        /// [UNITY] Loads the single Resources asset — same path in Editor Play Mode and player builds.
        /// </summary>
        static ShipBulletRecoilSettings TryLoadDefaultAsset()
        {
            return Resources.Load<ShipBulletRecoilSettings>(ResourcesLoadName);
        }
    }
}
