using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// [UNITY] Designer-tunable cargo + hull mass → mobility tax.
    /// One mass number feeds Speed / Turn drag and the Accel / Brake slowdown — no per-stat gem
    /// weights, no ×10 thrust visibility. Turn tax is degrees per second, the same unit as
    /// family <c>turnSpeed</c> and motor RotationSpeed.
    /// <para>
    /// [TITAN-ORBIT] Mental model:
    /// <c>totalMass = gems×MassPerGem + people×MassPerPerson + hullMass×MassPerComponentSize</c>.
    /// Speed and turn subtract: <c>stat' = max(floor, untaxed − totalMass × WeightPerMass)</c>.
    /// Accel and brakes divide: <c>stat' = untaxed / (1 + totalMass × SlowdownPerMass)</c>, so a
    /// heavy ship loses a share of its thrust and stopping power however big those numbers are.
    /// Titans take the accel and brake part only.
    /// Gems/people are <b>current</b> counts at drive/HUD time. hullMass is the ship's final
    /// stats run through <see cref="StatMassRates"/> (stored as HullMassReference). Tune how
    /// heavy ships are over there, and what that weight costs them here.
    /// </para>
    /// Sole asset: <c>Assets/Resources/ShipCargoMobilitySettings.asset</c>
    /// (Create via Assets → Create → Titan Orbit → Ship Cargo Mobility Settings).
    /// Loaded at play by <see cref="Game.ShipCargoMobilitySettingsLoader"/> via <c>Resources.Load</c>.
    /// Formulas live in <see cref="ShipMobilityResolution"/> so HUD and motor stay matched.
    /// <para>
    /// Also owns <b>per-ship-level</b> mobility penalties (MaxSpeed / accel / turn). 0 = no level
    /// drag; defaults match the old hard-coded 11% move/turn and 0% accel curves.
    /// </para>
    /// </summary>
    [CreateAssetMenu(
        fileName = "ShipCargoMobilitySettings",
        menuName = "Titan Orbit/Ship Cargo Mobility Settings",
        order = 54)]
    public class ShipCargoMobilitySettings : ScriptableObject
    {
        // --- Per ship-level mobility drag (0 = off; applied before mass tax) ---

        [Header("Per ship-level mobility penalty (0 = no effect)")]
        [Tooltip(
            "Fraction of MaxSpeed lost per ship level after 1. " +
            "Example: 0.11 at level 7 (6 steps) removes 66% of the pre-penalty move value. " +
            "0 = no level drag on top speed. Default 0.11 matches the old hard-coded curve.")]
        [Range(0f, 0.5f)]
        public float levelMaxSpeedPenaltyFractionPerLevel = 0.11f;

        [Tooltip(
            "Fraction of acceleration lost per ship level after 1. " +
            "0 = no level drag on accel (legacy behavior — accel only grew with *PerLevel). " +
            "Raise toward 0.11 if high-tier ships should also ramp slower from level alone.")]
        [Range(0f, 0.5f)]
        public float levelAccelPenaltyFractionPerLevel = 0f;

        [Tooltip(
            "Fraction of turn rate lost per ship level after 1. " +
            "0 = no level drag on yaw. Default 0.11 matches the old hard-coded curve.")]
        [Range(0f, 0.5f)]
        public float levelTurnPenaltyFractionPerLevel = 0.11f;

        // --- Build totalMass first ---

        [Header("Mass contributors (build totalMass)")]
        [Tooltip(
            "How much one carried gem adds to totalMass. " +
            "Bounces, recoil, and orbit use the same total.")]
        [Min(0f)]
        public float massPerGem = 0.01f;

        [Tooltip(
            "How much one carried person adds to totalMass. " +
            "Bounces, recoil, and orbit use the same total. " +
            "Default higher than massPerGem so people haulers feel heavier.")]
        [Min(0f)]
        public float massPerPerson = 0.15f;

        [Tooltip(
            "Multiplier on every ship's hull mass when it goes into totalMass. " +
            "1 = use the hull mass from the StatMassRates asset as it is. " +
            "To change how much each stat weighs, edit StatMassRates instead.")]
        [Min(0f)]
        public float massPerComponentSize = 1f;

        // --- Subtract totalMass × weight from each mobility stat ---

        [Header("Mobility drag per unit of totalMass (subtractive)")]
        [Tooltip(
            "MaxSpeed lost per unit of totalMass. " +
            "Example: totalMass 10 × 0.1 → −1 MaxSpeed from the untaxed chassis value.")]
        [Min(0f)]
        public float speedWeightPerMass = 0.1f;

        [Tooltip(
            "Yaw lost per unit of totalMass, in degrees per second. " +
            "Example: 0.05 with totalMass 50 → −2.5 °/s.")]
        [Min(0f)]
        public float turnWeightPerMass = 0.5f;

        // --- Divide accel and brakes by (1 + totalMass × slowdown) ---

        [Header("Heavier ships speed up and stop more slowly (all ships, Titans too)")]
        [Tooltip(
            "How much mass weakens acceleration: accel / (1 + totalMass × this). " +
            "At 0.003, mass 80 keeps 81% and mass 200 keeps 63%. " +
            "0 = mass does not change acceleration.")]
        [Min(0f)]
        public float accelSlowdownPerMass = 0.003f;

        [Tooltip(
            "How much mass weakens the space brakes: brakes / (1 + totalMass × this). " +
            "At 0.003, mass 80 keeps 81% and mass 200 keeps 63%. " +
            "The brake strength itself is on the ShipSpaceBrakeSettings asset. " +
            "0 = every ship brakes the same.")]
        [Min(0f)]
        public float brakeSlowdownPerMass = 0.003f;

        // --- Absolute floors after subtract ---

        [Header("Absolute floors after mass tax (safety clamp)")]
        [Tooltip(
            "Minimum MaxSpeed after subtractive mass tax. " +
            "0 allows mass tax to zero cruise; raise if heavy ships should keep some top speed.")]
        [Min(0f)]
        public float minSpeed = 0.1f;

        [Tooltip(
            "Minimum acceleration after the mass slowdown, for regular ships and Titans.")]
        [Min(0f)]
        public float minAccel = 0.1f;

        [Tooltip(
            "Minimum yaw after subtractive mass tax, in degrees per second. " +
            "20 here floors yaw at 20 °/s. 0 allows mass tax to zero out turn.")]
        [Min(0f)]
        public float minTurn = 1f;

        /// <summary>
        /// Keeps weights and floors in a sane range after Inspector edits.
        /// Called from OnValidate and from the loader before publishing the cache.
        /// </summary>
        public void ClampValues()
        {
            // --- Sanitize designer fields ---
            levelMaxSpeedPenaltyFractionPerLevel = Mathf.Clamp(levelMaxSpeedPenaltyFractionPerLevel, 0f, 0.5f);
            levelAccelPenaltyFractionPerLevel = Mathf.Clamp(levelAccelPenaltyFractionPerLevel, 0f, 0.5f);
            levelTurnPenaltyFractionPerLevel = Mathf.Clamp(levelTurnPenaltyFractionPerLevel, 0f, 0.5f);
            massPerGem = Mathf.Max(0f, massPerGem);
            massPerPerson = Mathf.Max(0f, massPerPerson);
            massPerComponentSize = Mathf.Max(0f, massPerComponentSize);
            speedWeightPerMass = Mathf.Max(0f, speedWeightPerMass);
            turnWeightPerMass = Mathf.Max(0f, turnWeightPerMass);
            accelSlowdownPerMass = Mathf.Max(0f, accelSlowdownPerMass);
            brakeSlowdownPerMass = Mathf.Max(0f, brakeSlowdownPerMass);
            minSpeed = Mathf.Max(0f, minSpeed);
            minAccel = Mathf.Max(0f, minAccel);
            minTurn = Mathf.Max(0f, minTurn);
        }

        /// <summary>[UNITY] Clamp whenever a designer edits this asset in the Inspector.</summary>
        void OnValidate() => ClampValues();
    }
}
