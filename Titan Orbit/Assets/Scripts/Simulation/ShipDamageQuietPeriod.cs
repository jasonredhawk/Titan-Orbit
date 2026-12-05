using TitanOrbit.Data;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// Shared "no hull hit for N seconds" test. N is
    /// <see cref="ShipVitalsSettings.healthRegenDelayAfterDamage"/> — the same wait
    /// <c>ShipHullRegenSystem</c> uses before hull points climb.
    /// Tractor beams use this. Hull-collider gem scoop does not.
    /// A zero <paramref name="lastHullDamageTime"/> means no hit is on record, so beams stay on.
    /// </summary>
    public static class ShipDamageQuietPeriod
    {
        /// <summary>
        /// True when tractor beams may lock gems.
        /// <paramref name="now"/> and <paramref name="lastHullDamageTime"/> must be the same clock
        /// (server <c>World.ElapsedTime</c>, or the client copy of that stamp).
        /// </summary>
        public static bool AllowsTractorBeams(double now, double lastHullDamageTime)
        {
            if (lastHullDamageTime <= 0.0)
                return true;

            float delay = ShipVitalsSettingsCache.HealthRegenDelayAfterDamage;
            return now >= lastHullDamageTime + delay;
        }
    }
}
