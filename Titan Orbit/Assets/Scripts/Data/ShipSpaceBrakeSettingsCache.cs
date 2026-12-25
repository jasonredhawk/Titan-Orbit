using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// Runtime pointer to the active <see cref="ShipSpaceBrakeSettings"/> ScriptableObject.
    /// Set by <see cref="Game.ShipSpaceBrakeSettingsLoader"/> at boot; read by
    /// <see cref="Simulation.ShipMassLogic.ResolveBrakeDeceleration"/> on the main
    /// thread so server drive, client prediction, bots, and the HUD share one Inspector number.
    /// Null → <c>Resources.Load</c>, then a code default of 7.
    /// </summary>
    public static class ShipSpaceBrakeSettingsCache
    {
        /// <summary>[UNITY] Name passed to <see cref="Resources.Load"/> (no folder / extension).</summary>
        public const string ResourcesLoadName = "ShipSpaceBrakeSettings";

        /// <summary>Current space-brake balance asset, or null until loader / resolve runs.</summary>
        public static ShipSpaceBrakeSettings Settings { get; set; }

        /// <summary>
        /// Resolved settings: cached instance, Resources asset, or a transient default.
        /// Safe on a dedicated server that never runs the NceGameRoot loader, and
        /// safe to call from the motor every tick after the first resolve.
        /// </summary>
        public static ShipSpaceBrakeSettings ResolveOrDefault()
        {
            // --- Fast path: loader or a previous resolve already published the asset ---
            if (Settings != null)
                return Settings;

            // Dedicated / headless may never run the NceGameRoot MonoBehaviour loader.
            // Resources.Load keeps server brakes on the same asset as the client.
            ShipSpaceBrakeSettings loaded = Resources.Load<ShipSpaceBrakeSettings>(ResourcesLoadName);
            if (loaded != null)
            {
                loaded.ClampValues();
                Settings = loaded;
                return Settings;
            }

            // --- Code defaults (same as ScriptableObject field defaults) ---
            var fallback = ScriptableObject.CreateInstance<ShipSpaceBrakeSettings>();
            fallback.hideFlags = HideFlags.HideAndDontSave;
            fallback.BrakeDeceleration = ShipSpaceBrakeSettings.DefaultBrakeDeceleration;
            fallback.ClampValues();
            Settings = fallback;
            return Settings;
        }
    }
}
