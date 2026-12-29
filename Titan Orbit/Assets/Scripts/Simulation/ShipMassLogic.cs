using TitanOrbit.Data;
using Unity.Mathematics;
using UnityEngine;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// One mass per ship: hull mass + gems + people. Bounces, recoil, orbit, the physics body,
    /// and the speed / accel / turn tax all use this total.
    /// <para>
    /// [TITAN-ORBIT] Hull mass is the ship's final stats run through <see cref="StatMassRates"/>.
    /// <c>ShipStatApplyLogic</c> and <c>MegaShipStatApplyLogic</c> store it on
    /// <c>ShipMotorConfig.HullMassReference</c>. Health is already part of it, so nothing here
    /// scales it by health again, and Titans get no minimum of their own.
    /// </para>
    /// <para>
    /// Cargo weight is <see cref="ShipCargoMobilitySettings.massPerGem"/> and
    /// <see cref="ShipCargoMobilitySettings.massPerPerson"/>, counted live, so scooping gems
    /// makes the ship heavier right away.
    /// </para>
    /// Acceleration and braking get weaker as this mass goes up, for Titans too. The amounts are
    /// <see cref="ShipCargoMobilitySettings.accelSlowdownPerMass"/> and
    /// <see cref="ShipCargoMobilitySettings.brakeSlowdownPerMass"/>.
    /// </summary>
    public static class ShipMassLogic
    {
        /// <summary>Stand-in hull mass for a ship whose stats have not been applied yet.</summary>
        public const float DefaultBaseMass = 1f;

        /// <summary>
        /// Stock space-brake deceleration (world units / sec²) when the Resources
        /// asset is missing. Live flight reads <see cref="ResolveBrakeDeceleration"/>.
        /// </summary>
        public const float DefaultBrakeDeceleration = ShipSpaceBrakeSettings.DefaultBrakeDeceleration;

        /// <summary>Lightest a ship can be. Mass is a divisor in recoil and bounces.</summary>
        public const float MinMass = StatMassRates.MinHullMass;

        /// <summary>
        /// Authored space-brake deceleration from <see cref="ShipSpaceBrakeSettings"/>, before
        /// the ship's mass weakens it. For how fast one ship really stops, use the overload
        /// that takes its mass.
        /// Call this on the main thread (drive systems, stat apply) so one Inspector edit
        /// changes stop feel on the next tick. Burst jobs cannot read the ScriptableObject
        /// cache — they receive the copied float.
        /// Floored at 0.5 so arrive distance math cannot divide by a near-zero brake.
        /// </summary>
        public static float ResolveBrakeDeceleration()
        {
            // --- Read the designer asset (cached after first load) ---
            ShipSpaceBrakeSettings settings = ShipSpaceBrakeSettingsCache.ResolveOrDefault();
            float authored = settings != null
                ? settings.BrakeDeceleration
                : DefaultBrakeDeceleration;
            // [TITAN-ORBIT] Same floor the motor used when this was a hard-coded 7.
            return Mathf.Max(ShipSpaceBrakeSettings.MinBrakeDeceleration, authored);
        }

        /// <summary>
        /// How fast a ship of this mass really stops. Main thread only (bots, speedometer).
        /// The motor gets the same number from <see cref="ShipMobilityResolution.ApplyMassToBrake"/>.
        /// </summary>
        /// <param name="shipMass">From <see cref="ComputeShipMass(float, float, float)"/>.</param>
        public static float ResolveBrakeDeceleration(float shipMass)
        {
            return ShipMobilityResolution.ApplyMassToBrake(
                ResolveBrakeDeceleration(),
                shipMass,
                ShipCargoMobilitySettingsCache.ResolveOrDefault().brakeSlowdownPerMass);
        }

        /// <summary>
        /// Hull mass to use for a ship. The stat-based value, or a light stand-in during the
        /// moment between spawn and the first stat apply.
        /// </summary>
        /// <param name="hullMassReference"><c>ShipMotorConfig.HullMassReference</c>. 0 = not applied yet.</param>
        /// <param name="bakedMass"><c>ShipMotorConfig.Mass</c> from the ship prefab.</param>
        public static float ResolveHullMass(float hullMassReference, float bakedMass)
        {
            if (hullMassReference > 0f)
                return hullMassReference;
            return math.max(MinMass, bakedMass > 0f ? bakedMass : DefaultBaseMass);
        }

        /// <summary>
        /// Hull + cargo mass with the weights from <see cref="ShipCargoMobilitySettingsCache"/>.
        /// Main thread only. Burst code uses the overload that takes the weights.
        /// </summary>
        /// <param name="hullMass">From <see cref="ResolveHullMass"/>.</param>
        /// <param name="gems">Gems aboard now.</param>
        /// <param name="people">People aboard now.</param>
        public static float ComputeShipMass(float hullMass, float gems, float people)
        {
            // Same formula and the same missing-asset defaults the speed tax uses.
            return math.max(MinMass, ShipMobilityResolution.ComputeTotalMass(gems, people, hullMass));
        }

        /// <summary>
        /// [ECS/DOTS] Burst-safe hull + cargo mass. Same result as the managed overload.
        /// </summary>
        /// <param name="hullMass">From <see cref="ResolveHullMass"/>.</param>
        /// <param name="gems">Gems aboard now.</param>
        /// <param name="people">People aboard now.</param>
        /// <param name="massPerGem"><see cref="ShipCargoMobilitySettings.massPerGem"/>.</param>
        /// <param name="massPerPerson"><see cref="ShipCargoMobilitySettings.massPerPerson"/>.</param>
        /// <param name="massPerComponentSize"><see cref="ShipCargoMobilitySettings.massPerComponentSize"/>, the hull multiplier.</param>
        public static float ComputeShipMass(
            float hullMass,
            float gems,
            float people,
            float massPerGem,
            float massPerPerson,
            float massPerComponentSize)
        {
            return math.max(MinMass, ShipMobilityResolution.ComputeTotalMassBurst(
                gems, people, hullMass, massPerGem, massPerPerson, massPerComponentSize));
        }
    }
}
