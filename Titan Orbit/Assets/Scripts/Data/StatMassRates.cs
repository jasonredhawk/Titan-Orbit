using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// Designer table of how much mass one point of each ship stat adds to the hull.
    /// A ship with 100 health at 0.1 mass per health carries 10 mass from health alone.
    /// The hull's mass is the sum of every stat it actually has, so a bigger engine makes
    /// the ship faster and heavier at the same time.
    /// <para>
    /// [TITAN-ORBIT] Regular ships and Titans use this one table on their final stats:
    /// parts, ship level, ability purchases, moon-store gear, cards, and the family roll.
    /// Part scale is not an input. Parts grow because their stats grew, so counting the
    /// scale as well would charge the same upgrade twice.
    /// Carried gems and people are not in here. Their weight is
    /// <see cref="ShipCargoMobilitySettings.massPerGem"/> and
    /// <see cref="ShipCargoMobilitySettings.massPerPerson"/>, added live on top.
    /// </para>
    /// Same idea as <see cref="StatGemRates"/>, which prices the same stats in gems.
    /// Lives at <c>Assets/Resources/StatMassRates.asset</c> so a dedicated server build
    /// loads the same numbers as the client. Read by <c>ShipStatApplyLogic</c> and
    /// <c>MegaShipStatApplyLogic</c> when they write <c>ShipMotorConfig.HullMassReference</c>.
    /// </summary>
    [CreateAssetMenu(
        fileName = "StatMassRates",
        menuName = "Titan Orbit/Stat Mass Rates",
        order = 56)]
    public class StatMassRates : ScriptableObject
    {
        /// <summary>[UNITY] Name passed to <see cref="Resources.Load"/> (no folder, no extension).</summary>
        public const string ResourcesLoadName = "StatMassRates";

        /// <summary>
        /// Lightest hull the table can return. Mass is a divisor in recoil and collisions,
        /// so a ship with no stats must not reach 0.
        /// </summary>
        public const float MinHullMass = 0.5f;

        /// <summary>
        /// Hull mass is rounded to steps of 1 / this. [NETCODE] <c>ShipState.HullMass</c> is
        /// ghosted at the same step, so the server flies the exact number clients receive.
        /// Without it the two would differ by up to 0.05 and predict slightly different bumps.
        /// </summary>
        public const int MassStepsPerUnit = 10;

        [Header("Titans")]
        [Tooltip(
            "Multiplies a Titan's hull mass after the table below. 1 = Titans weigh exactly what " +
            "their stats say, the same as every other ship. 2 = twice that. Cargo is not multiplied.")]
        [Min(0f)]
        public float titanMassMultiplier = 1f;

        [Header("Offense: mass per 1 point")]
        [Tooltip("Mass for each point of damage (fire power), summed over every gun on the hull.")]
        [Min(0f)]
        public float massPerDamage = 0.2f;

        [Tooltip("Mass for each world unit per second of bullet speed. The hull has one value (its fastest gun).")]
        [Min(0f)]
        public float massPerBulletSpeed = 0.02f;

        [Tooltip("Mass for each world unit of bullet range. The hull has one value (its longest gun).")]
        [Min(0f)]
        public float massPerBulletRange = 0.01f;

        [Tooltip("Mass for each shot per second, summed over every gun on the hull.")]
        [Min(0f)]
        public float massPerFireRate = 0.1f;

        [Tooltip("Mass for each point of ramming power.")]
        [Min(0f)]
        public float massPerRamming = 0.2f;

        [Header("Health: mass per 1 point")]
        [Tooltip("Mass for each hit point. Health is the biggest number on a hull, so this rate decides most of its weight.")]
        [Min(0f)]
        public float massPerHealth = 0.1f;

        [Tooltip("Mass for each hit point regenerated per second.")]
        [Min(0f)]
        public float massPerHealthRegen = 0.2f;

        [Header("Energy: mass per 1 point")]
        [Tooltip("Mass for each point of energy capacity.")]
        [Min(0f)]
        public float massPerEnergy = 0.02f;

        [Tooltip("Mass for each point of energy regenerated per second.")]
        [Min(0f)]
        public float massPerEnergyRegen = 0.05f;

        [Header("Movement: mass per 1 point")]
        [Tooltip(
            "Mass for each point of move speed. A bigger engine is faster and heavier. " +
            "The speed it loses to its own weight is this times Speed Weight Per Mass on " +
            "ShipCargoMobilitySettings, so 0.5 here costs 0.0025 of each point bought.")]
        [Min(0f)]
        public float massPerMoveSpeed = 0.5f;

        [Tooltip("Mass for each point of acceleration.")]
        [Min(0f)]
        public float massPerAcceleration = 0.25f;

        [Tooltip("Mass for each degree per second of turn. Turn is a bigger number than speed or acceleration, so this rate stays small.")]
        [Min(0f)]
        public float massPerTurnSpeed = 0.01f;

        [Tooltip("Mass for a full +100% overdrive (extraSpeedPercent of 1). A 50% overdrive adds half of this.")]
        [Min(0f)]
        public float massPerOverdrive = 0.5f;

        [Header("Capacity: mass per 1 point")]
        [Tooltip("Mass of each empty gem slot. The gems inside weigh Mass Per Gem on ShipCargoMobilitySettings.")]
        [Min(0f)]
        public float massPerGemCap = 0.01f;

        [Tooltip("Mass of each empty troop slot. The people inside weigh Mass Per Person on ShipCargoMobilitySettings.")]
        [Min(0f)]
        public float massPerTroopCap = 0.02f;

        [Tooltip("Mass for each world unit of wing tractor-beam reach.")]
        [Min(0f)]
        public float massPerTractorRange = 0.01f;

        [Tooltip("Mass for each point of tractor-beam power.")]
        [Min(0f)]
        public float massPerTractorPower = 0.05f;

        static StatMassRates s_cached;
        static StatMassRates s_missingFileDefaults;

        /// <summary>
        /// Goes up by one on every Inspector edit. Ships remember the value they were built
        /// with, so an edit in Play Mode re-weighs every living ship instead of waiting for
        /// its next upgrade. Stays 0 in a player or dedicated server build.
        /// </summary>
        public static int Revision { get; private set; }

        /// <summary>
        /// The Resources asset, or a hidden in-memory copy of the field defaults if the file is missing.
        /// Called when a ship's stats are applied. Not a per-frame hot path.
        /// </summary>
        public static StatMassRates Load()
        {
            if (s_cached != null)
                return s_cached;

            // [UNITY] Same file in the Editor, the player, and the dedicated server.
            StatMassRates fromResources = Resources.Load<StatMassRates>(ResourcesLoadName);
            if (fromResources != null)
            {
                fromResources.ClampRates();
                s_cached = fromResources;
                return s_cached;
            }

            // Missing file: fly on the defaults above rather than on weightless hulls.
            // Kept apart from s_cached so the next call looks for the real asset again.
            // An Editor preview can ask before Unity has finished importing it.
            if (s_missingFileDefaults == null)
            {
                s_missingFileDefaults = CreateInstance<StatMassRates>();
                s_missingFileDefaults.hideFlags = HideFlags.HideAndDontSave;
            }

            return s_missingFileDefaults;
        }

        /// <summary>
        /// Hull mass for stats that are already final. Per-extra fields are not read, and
        /// carried cargo is not included.
        /// </summary>
        /// <param name="stats">
        /// The ship's totals before the mass tax. Using taxed speed here would make mass
        /// depend on itself.
        /// </param>
        /// <param name="isTitan">True applies <see cref="titanMassMultiplier"/>.</param>
        /// <returns>
        /// Hull mass, never under <see cref="MinHullMass"/>, rounded to the ghosted step.
        /// </returns>
        public float ComputeHullMass(in ShipComponentAbilityStats stats, bool isTitan)
        {
            // --- Each stat × its own rate ---
            // [TITAN-ORBIT] Health is in the hundreds and fire rate is a handful, so they do
            // not share a rate. A stat at 0 adds nothing. Negative stats are treated as 0.
            float mass = 0f;
            mass += NonNegative(stats.firePower) * massPerDamage;
            mass += NonNegative(stats.bulletSpeed) * massPerBulletSpeed;
            mass += NonNegative(stats.bulletRange) * massPerBulletRange;
            mass += NonNegative(stats.fireRate) * massPerFireRate;
            mass += NonNegative(stats.rammingPower) * massPerRamming;
            mass += NonNegative(stats.healthCap) * massPerHealth;
            mass += NonNegative(stats.healthRegen) * massPerHealthRegen;
            mass += NonNegative(stats.energyCap) * massPerEnergy;
            mass += NonNegative(stats.energyRegen) * massPerEnergyRegen;
            mass += NonNegative(stats.moveSpeed) * massPerMoveSpeed;
            mass += NonNegative(stats.accelerationCap) * massPerAcceleration;
            mass += NonNegative(stats.turnSpeed) * massPerTurnSpeed;
            mass += NonNegative(stats.extraSpeedPercent) * massPerOverdrive;
            mass += NonNegative(stats.maxGems) * massPerGemCap;
            mass += NonNegative(stats.maxPeople) * massPerTroopCap;
            mass += NonNegative(stats.tractorBeamDistance) * massPerTractorRange;
            mass += NonNegative(stats.tractorBeamPower) * massPerTractorPower;

            // --- Titan knob ---
            if (isTitan)
                mass *= titanMassMultiplier;

            // --- Round to what the ghost field can carry ---
            // Multiplying by the step (not dividing) gives the same bits NetCode decodes.
            float steps = Mathf.Round(Mathf.Max(MinHullMass, mass) * MassStepsPerUnit);
            return steps * (1f / MassStepsPerUnit);
        }

        /// <summary>
        /// Drops negative rates. A negative mass per health would make armor lift the ship.
        /// </summary>
        public void ClampRates()
        {
            titanMassMultiplier = Mathf.Max(0f, titanMassMultiplier);
            massPerDamage = Mathf.Max(0f, massPerDamage);
            massPerBulletSpeed = Mathf.Max(0f, massPerBulletSpeed);
            massPerBulletRange = Mathf.Max(0f, massPerBulletRange);
            massPerFireRate = Mathf.Max(0f, massPerFireRate);
            massPerRamming = Mathf.Max(0f, massPerRamming);
            massPerHealth = Mathf.Max(0f, massPerHealth);
            massPerHealthRegen = Mathf.Max(0f, massPerHealthRegen);
            massPerEnergy = Mathf.Max(0f, massPerEnergy);
            massPerEnergyRegen = Mathf.Max(0f, massPerEnergyRegen);
            massPerMoveSpeed = Mathf.Max(0f, massPerMoveSpeed);
            massPerAcceleration = Mathf.Max(0f, massPerAcceleration);
            massPerTurnSpeed = Mathf.Max(0f, massPerTurnSpeed);
            massPerOverdrive = Mathf.Max(0f, massPerOverdrive);
            massPerGemCap = Mathf.Max(0f, massPerGemCap);
            massPerTroopCap = Mathf.Max(0f, massPerTroopCap);
            massPerTractorRange = Mathf.Max(0f, massPerTractorRange);
            massPerTractorPower = Mathf.Max(0f, massPerTractorPower);
        }

        /// <summary>[UNITY] Inspector edit: clamp it, then tell living ships to re-weigh.</summary>
        void OnValidate()
        {
            ClampRates();
            Revision++;
        }

        /// <summary>A missing or negative stat weighs nothing.</summary>
        static float NonNegative(float value)
        {
            return value > 0f ? value : 0f;
        }
    }
}
