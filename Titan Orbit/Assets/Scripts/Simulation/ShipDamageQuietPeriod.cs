using TitanOrbit.Data;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// Tractor beams stay off until <see cref="TractorBeamDisableSeconds"/> have passed
    /// since the last hull or cargo loss. That wait is longer than hull regen
    /// (<see cref="ShipVitalsSettings.healthRegenDelayAfterDamage"/>, 1 second).
    /// Both read <c>ShipVitalsState.LastHullDamageTime</c>. Hull-collider gem scoop does not.
    /// A zero stamp means no hit is on record, so beams stay on.
    /// Asteroid impact and grind count, including cargo spilled after the hull is already empty.
    /// Each new hit restarts the wait.
    /// </summary>
    public static class ShipDamageQuietPeriod
    {
        /// <summary>
        /// Seconds tractor beams stay off after the latest damage.
        /// Not the hull-regen delay.
        /// </summary>
        public const double TractorBeamDisableSeconds = 3.0;

        /// <summary>
        /// True when tractor beams may lock gems.
        /// <paramref name="now"/> and <paramref name="lastHullDamageTime"/> must be the same clock
        /// (server simulation <c>ElapsedTime</c>, or the client copy of that stamp).
        /// </summary>
        public static bool AllowsTractorBeams(double now, double lastHullDamageTime)
        {
            if (lastHullDamageTime <= 0.0)
                return true;

            return now >= lastHullDamageTime + TractorBeamDisableSeconds;
        }
    }
}
