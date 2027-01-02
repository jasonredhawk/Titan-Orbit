using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// [UNITY] Designer-tunable space-brake strength. When the player is not thrusting
    /// and space brakes are on (default; Left Ctrl / AIR BRAKES toggles them off),
    /// the motor slows the hull toward a stop at this deceleration.
    /// ScriptableObject — Unity asset file holding design data, loaded at runtime.
    /// Sole asset: <c>Assets/Resources/ShipSpaceBrakeSettings.asset</c>
    /// (Create via Assets → Create → Titan Orbit → Ship Space Brake Settings).
    /// Loaded at play by <see cref="Game.ShipSpaceBrakeSettingsLoader"/> via
    /// <c>Resources.Load</c> so Editor, player, and headless server share one file.
    /// Drive systems, bot arrive math, and the speedometer all read
    /// <see cref="Simulation.ShipMassLogic.ResolveBrakeDeceleration"/> on the main
    /// thread so a live Inspector edit applies on the next sim tick without rebaking SubScenes.
    /// </summary>
    [CreateAssetMenu(
        fileName = "ShipSpaceBrakeSettings",
        menuName = "Titan Orbit/Ship Space Brake Settings",
        order = 56)]
    public class ShipSpaceBrakeSettings : ScriptableObject
    {
        /// <summary>
        /// Fallback used when the Resources asset is missing. Matches the old
        /// hard-coded <see cref="Simulation.ShipMassLogic.DefaultBrakeDeceleration"/>.
        /// </summary>
        public const float DefaultBrakeDeceleration = 7f;

        /// <summary>
        /// Floor shared with the motor. Values below this made arrive/stop math
        /// divide by a near-zero brake and overshoot every hold point.
        /// </summary>
        public const float MinBrakeDeceleration = 0.5f;

        /// <summary>
        /// How hard space brakes slow the hull, in world units per second squared.
        /// 7 is the stock feel: a cruise-speed ship stops in a few seconds.
        /// Raise to stop faster; lower to coast longer before the hull settles.
        /// Heavier ships get less of it: see
        /// <see cref="ShipCargoMobilitySettings.brakeSlowdownPerMass"/>.
        /// </summary>
        [Header("Space brakes")]
        [Tooltip(
            "Space-brake deceleration in world units per second squared. " +
            "7 is the stock stop. Higher = snappier brakes; lower = longer coast. " +
            "Floored at 0.5 so arrive math stays stable. Applies to regular hulls and titans. " +
            "Mass weakens it: see Brake Slowdown Per Mass on ShipCargoMobilitySettings.")]
        [Min(0.5f)]
        public float BrakeDeceleration = DefaultBrakeDeceleration;

        /// <summary>
        /// Keeps the Inspector number legal after an edit. The motor also floors
        /// at <see cref="MinBrakeDeceleration"/> so a 0 cannot freeze arrive math.
        /// </summary>
        public void ClampValues()
        {
            // --- Sanitize designer field ---
            // [TITAN-ORBIT] 0.5 is the same floor ShipPhysicsDriveLogic already used
            // when the value lived as a code constant.
            BrakeDeceleration = Mathf.Max(MinBrakeDeceleration, BrakeDeceleration);
        }

        /// <summary>[UNITY] Inspector edit — keep the authored brake legal.</summary>
        void OnValidate() => ClampValues();
    }
}
