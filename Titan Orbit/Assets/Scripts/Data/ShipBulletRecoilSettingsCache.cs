using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// Runtime pointer to the active <see cref="ShipBulletRecoilSettings"/> ScriptableObject.
    /// Set by <see cref="Game.ShipBulletRecoilSettingsLoader"/> at boot; read by fire recoil
    /// so the server shove and the predicting client use the same Inspector numbers.
    /// Null → Resources.Load, then code defaults (Enabled, ImpulsePerDamage 0.25, impact 2×).
    /// </summary>
    public static class ShipBulletRecoilSettingsCache
    {
        /// <summary>Current recoil balance asset, or null until loader / Resources resolve.</summary>
        public static ShipBulletRecoilSettings Settings { get; set; }

        /// <summary>
        /// Resolved settings, or a transient default instance when none assigned.
        /// Safe on a dedicated server that never runs the NceGameRoot loader.
        /// </summary>
        public static ShipBulletRecoilSettings ResolveOrDefault()
        {
            if (Settings != null)
                return Settings;

            // Dedicated / headless may never run the NceGameRoot MonoBehaviour loader.
            // Resources.Load keeps server recoil on the same asset as the client.
            ShipBulletRecoilSettings loaded = Resources.Load<ShipBulletRecoilSettings>("ShipBulletRecoilSettings");
            if (loaded != null)
            {
                loaded.ClampValues();
                Settings = loaded;
                return Settings;
            }

            // --- Code defaults (same as ScriptableObject field defaults) ---
            var fallback = ScriptableObject.CreateInstance<ShipBulletRecoilSettings>();
            fallback.hideFlags = HideFlags.HideAndDontSave;
            fallback.Enabled = true;
            fallback.ImpulsePerDamage = 0.25f;
            fallback.ImpactImpulseMultiplier = 2f;
            fallback.MaxDeltaVPerShot = 0f;
            Settings = fallback;
            return Settings;
        }
    }
}
