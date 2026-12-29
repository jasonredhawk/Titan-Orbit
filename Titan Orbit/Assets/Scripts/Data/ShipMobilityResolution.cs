using Unity.Mathematics;
using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// Pure cargo + hull mass → mobility tax shared by drive (live each tick), HUD, and tests.
    /// <para>
    /// [TITAN-ORBIT] One mass:
    /// <c>totalMass = gems×MassPerGem + people×MassPerPerson + hullMass×MassPerComponentSize</c>.
    /// Speed and turn subtract: <c>stat' = max(floor, untaxed − totalMass × WeightPerMass)</c>.
    /// Accel and brakes divide: <c>stat' = untaxed / (1 + totalMass × SlowdownPerMass)</c>.
    /// Titans skip the subtraction. They still speed up and stop slower for their mass.
    /// Motor stores <b>untaxed</b> baselines; drive/HUD apply this live so collecting cargo updates
    /// Speed / Accel / Turn immediately. Burst overloads take plain floats (no ScriptableObject).
    /// The <c>componentSize</c> parameters below are that hull mass: the ship's final stats run
    /// through <see cref="StatMassRates"/>. They kept the name from when mass came from part scale.
    /// </para>
    /// <para>
    /// Turn uses the same units everywhere: family <c>turnSpeed</c>, motor
    /// <c>RotationSpeed</c>, <c>turnWeightPerMass</c>, and <c>minTurn</c> are all degrees
    /// per second. Cargo subtracts <c>totalMass × turnWeightPerMass</c> from that yaw rate.
    /// </para>
    /// </summary>
    public static class ShipMobilityResolution
    {
        /// <summary>
        /// Result of the mass tax on untaxed motor inputs.
        /// Units: MaxSpeed (world units/s), EngineThrust (= acceleration), RotationSpeed (°/s).
        /// </summary>
        public struct TaxedMotorStats
        {
            /// <summary>Top speed after mass tax.</summary>
            public float MaxSpeed;

            /// <summary>Acceleration after mass tax (stored on motor as EngineThrust).</summary>
            public float EngineThrust;

            /// <summary>Yaw rate in degrees per second after mass tax.</summary>
            public float RotationSpeed;

            /// <summary>totalMass used for this tax (for HUD breakdowns).</summary>
            public float TotalMass;
        }

        /// <summary>
        /// Live yaw drag in °/s: <c>totalMass × turnWeightPerMass</c>.
        /// HUD tooltips call this so the printed line matches drive tax.
        /// </summary>
        /// <param name="totalMass">Same totalMass Speed/Accel tax already used.</param>
        /// <param name="turnWeightPerMass">
        /// <see cref="ShipCargoMobilitySettings.turnWeightPerMass"/> — degrees per second lost per unit mass.
        /// </param>
        /// <returns>Degrees per second subtracted from chassis turn.</returns>
        public static float ComputeTurnDragDegreesPerSecond(float totalMass, float turnWeightPerMass)
        {
            return math.max(0f, totalMass) * math.max(0f, turnWeightPerMass);
        }

        /// <summary>
        /// [ECS/DOTS] Share of thrust or brake strength a ship keeps at this mass:
        /// <c>1 / (1 + totalMass × slowdownPerMass)</c>. 1 = no loss.
        /// Dividing instead of subtracting means it never reaches zero, and strong engines feel
        /// the weight as much as weak ones do.
        /// </summary>
        /// <param name="totalMass">Hull + gems + people.</param>
        /// <param name="slowdownPerMass">
        /// <see cref="ShipCargoMobilitySettings.accelSlowdownPerMass"/> or
        /// <see cref="ShipCargoMobilitySettings.brakeSlowdownPerMass"/>.
        /// </param>
        public static float ComputeMassSlowdown(float totalMass, float slowdownPerMass)
        {
            return 1f / (1f + math.max(0f, totalMass) * math.max(0f, slowdownPerMass));
        }

        /// <summary>
        /// [ECS/DOTS] Space-brake deceleration for a ship of this mass. The motor, bots, and the
        /// speedometer all come through here, so a bot plans the same stop the motor flies.
        /// </summary>
        /// <param name="brakeDeceleration">Authored strength from <see cref="ShipSpaceBrakeSettings"/>.</param>
        /// <param name="totalMass">Hull + gems + people.</param>
        /// <param name="brakeSlowdownPerMass"><see cref="ShipCargoMobilitySettings.brakeSlowdownPerMass"/>.</param>
        /// <returns>
        /// World units/s², never under <see cref="ShipSpaceBrakeSettings.MinBrakeDeceleration"/>.
        /// </returns>
        public static float ApplyMassToBrake(
            float brakeDeceleration,
            float totalMass,
            float brakeSlowdownPerMass)
        {
            return math.max(
                ShipSpaceBrakeSettings.MinBrakeDeceleration,
                brakeDeceleration * ComputeMassSlowdown(totalMass, brakeSlowdownPerMass));
        }

        /// <summary>
        /// Builds totalMass from current gems/people and hull mass using cached settings.
        /// </summary>
        public static float ComputeTotalMass(float gems, float people, float componentSize)
        {
            return ComputeTotalMass(gems, people, componentSize, ShipCargoMobilitySettingsCache.ResolveOrDefault());
        }

        /// <summary>
        /// Builds totalMass with an explicit settings instance (tests / editor / HUD).
        /// </summary>
        public static float ComputeTotalMass(
            float gems,
            float people,
            float componentSize,
            ShipCargoMobilitySettings settings)
        {
            if (settings == null)
            {
                return ComputeTotalMassBurst(
                    gems, people, componentSize,
                    massPerGem: 0.01f,
                    massPerPerson: 0.15f,
                    massPerComponentSize: 1f);
            }

            return ComputeTotalMassBurst(
                gems,
                people,
                componentSize,
                settings.massPerGem,
                settings.massPerPerson,
                settings.massPerComponentSize);
        }

        /// <summary>
        /// [ECS/DOTS] Burst-safe totalMass — same formula as the managed overload.
        /// </summary>
        public static float ComputeTotalMassBurst(
            float gems,
            float people,
            float componentSize,
            float massPerGem,
            float massPerPerson,
            float massPerComponentSize)
        {
            float g = math.max(0f, gems);
            float p = math.max(0f, people);
            float size = math.max(0f, componentSize);
            return g * math.max(0f, massPerGem)
                   + p * math.max(0f, massPerPerson)
                   + size * math.max(0f, massPerComponentSize);
        }

        /// <summary>
        /// Applies the mass tax using cached settings.
        /// </summary>
        public static TaxedMotorStats ApplyMassTax(
            float untaxedMaxSpeed,
            float untaxedAccel,
            float untaxedRotationSpeedDeg,
            float totalMass)
        {
            return ApplyMassTax(
                untaxedMaxSpeed,
                untaxedAccel,
                untaxedRotationSpeedDeg,
                totalMass,
                ShipCargoMobilitySettingsCache.ResolveOrDefault());
        }

        /// <summary>
        /// Applies the mass tax with an explicit settings instance.
        /// </summary>
        /// <param name="skipMassTax">True for Titans: only acceleration feels the mass.</param>
        public static TaxedMotorStats ApplyMassTax(
            float untaxedMaxSpeed,
            float untaxedAccel,
            float untaxedRotationSpeedDeg,
            float totalMass,
            ShipCargoMobilitySettings settings,
            bool skipMassTax = false)
        {
            if (settings == null)
            {
                return ApplyMassTaxBurst(
                    untaxedMaxSpeed,
                    untaxedAccel,
                    untaxedRotationSpeedDeg,
                    totalMass,
                    speedWeightPerMass: 0.1f,
                    accelSlowdownPerMass: 0.003f,
                    turnWeightPerMass: 0.5f,
                    minSpeed: 0.1f,
                    minAccel: 0.1f,
                    minTurn: 1f,
                    skipMassTax);
            }

            return ApplyMassTaxBurst(
                untaxedMaxSpeed,
                untaxedAccel,
                untaxedRotationSpeedDeg,
                totalMass,
                settings.speedWeightPerMass,
                settings.accelSlowdownPerMass,
                settings.turnWeightPerMass,
                settings.minSpeed,
                settings.minAccel,
                settings.minTurn,
                skipMassTax);
        }

        /// <summary>
        /// Live motor numbers for HUD, bots, and ram math. MEGAs pass
        /// <paramref name="skipMassTax"/> and keep chassis speed / turn, but their accel still
        /// drops with mass. Total mass is gems + people + hull mass for every ship.
        /// </summary>
        public static TaxedMotorStats ResolveLiveMotorStats(
            float untaxedMaxSpeed,
            float untaxedAccel,
            float untaxedRotationSpeedDeg,
            float gems,
            float people,
            float componentSize,
            bool skipMassTax,
            ShipCargoMobilitySettings settings = null)
        {
            return ApplyMassTaxFromCargo(
                untaxedMaxSpeed,
                untaxedAccel,
                untaxedRotationSpeedDeg,
                gems,
                people,
                componentSize,
                settings,
                skipMassTax);
        }

        /// <summary>
        /// Convenience: compute totalMass then tax (managed / HUD).
        /// </summary>
        public static TaxedMotorStats ApplyMassTaxFromCargo(
            float untaxedMaxSpeed,
            float untaxedAccel,
            float untaxedRotationSpeedDeg,
            float gems,
            float people,
            float componentSize,
            ShipCargoMobilitySettings settings = null,
            bool skipMassTax = false)
        {
            settings ??= ShipCargoMobilitySettingsCache.ResolveOrDefault();
            float totalMass = ComputeTotalMass(gems, people, componentSize, settings);
            TaxedMotorStats taxed = ApplyMassTax(
                untaxedMaxSpeed, untaxedAccel, untaxedRotationSpeedDeg, totalMass, settings, skipMassTax);
            taxed.TotalMass = totalMass;
            return taxed;
        }

        /// <summary>
        /// [ECS/DOTS] Burst-safe mass tax — same formula as the managed overload.
        /// Called from server and predicted-client drive jobs each fixed step (plain floats,
        /// no ScriptableObject). HUD and ramming reuse this so the number on the chip matches
        /// the motor.
        /// </summary>
        /// <param name="untaxedMaxSpeed">Chassis MaxSpeed (world units/s) before cargo tax.</param>
        /// <param name="untaxedAccel">Chassis Accel (world units/s²) before cargo tax.</param>
        /// <param name="untaxedRotationSpeedDeg">Chassis yaw in degrees per second, before cargo tax.</param>
        /// <param name="totalMass">gems + people + hull mass contribution.</param>
        /// <param name="speedWeightPerMass">MaxSpeed lost per unit totalMass (same units as MaxSpeed).</param>
        /// <param name="accelSlowdownPerMass">Accel is divided by <c>1 + totalMass × this</c>.</param>
        /// <param name="turnWeightPerMass">Yaw lost per unit totalMass, in degrees per second.</param>
        /// <param name="minSpeed">Floor after Speed tax (world units/s).</param>
        /// <param name="minAccel">Floor after Accel tax (world units/s²).</param>
        /// <param name="minTurn">Floor after Turn tax, in degrees per second.</param>
        /// <param name="skipMassTax">
        /// True for Titans: speed and turn come back untouched. Accel still drops with mass.
        /// </param>
        public static TaxedMotorStats ApplyMassTaxBurst(
            float untaxedMaxSpeed,
            float untaxedAccel,
            float untaxedRotationSpeedDeg,
            float totalMass,
            float speedWeightPerMass,
            float accelSlowdownPerMass,
            float turnWeightPerMass,
            float minSpeed,
            float minAccel,
            float minTurn,
            bool skipMassTax = false)
        {
            // --- Shared mass (never negative) ---
            float mass = math.max(0f, totalMass);

            // --- Accel: heavier ships speed up more slowly, Titans included ---
            float accel = math.max(
                minAccel, untaxedAccel * ComputeMassSlowdown(mass, accelSlowdownPerMass));

            if (skipMassTax)
            {
                return new TaxedMotorStats
                {
                    MaxSpeed = math.max(0f, untaxedMaxSpeed),
                    EngineThrust = accel,
                    RotationSpeed = math.max(0f, untaxedRotationSpeedDeg),
                    TotalMass = mass,
                };
            }

            // --- Speed drag (same units as the chassis stat) ---
            float speedDrag = mass * math.max(0f, speedWeightPerMass);

            // --- Turn tax is already °/s, same unit as motor RotationSpeed ---
            float turnDrag = ComputeTurnDragDegreesPerSecond(mass, turnWeightPerMass);
            float minTurnDeg = math.max(0f, minTurn);

            return new TaxedMotorStats
            {
                MaxSpeed = math.max(minSpeed, untaxedMaxSpeed - speedDrag),
                EngineThrust = accel,
                RotationSpeed = math.max(minTurnDeg, untaxedRotationSpeedDeg - turnDrag),
                TotalMass = mass,
            };
        }
    }
}
