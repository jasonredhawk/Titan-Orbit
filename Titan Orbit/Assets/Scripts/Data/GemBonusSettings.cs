using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// Designer sheet for the two extra-gem bonuses a ship can earn from an asteroid:
    /// yellow crystals for a rock inside its team's triangle, and blue crystals for the
    /// team's best miner. Both are a share of the red gems the rock gave up, and they
    /// add together (neither one is a percentage of the other).
    /// <para>
    /// [TITAN-ORBIT] Only the server reads these numbers: <c>MiningSystem</c> for chips and
    /// <c>AsteroidDestructionSystem</c> for the burst when a rock dies. Clients are told the
    /// finished gem values, so a player cannot raise their own bonus by editing this file.
    /// </para>
    /// Lives at <c>Assets/Resources/GemBonusSettings.asset</c> so a dedicated server build
    /// loads the same numbers as the Editor. Edits apply right away in Editor Play Mode;
    /// a build keeps the numbers it was built with.
    /// </summary>
    [CreateAssetMenu(
        fileName = "GemBonusSettings",
        menuName = "Titan Orbit/Gem Bonus Settings",
        order = 53)]
    public class GemBonusSettings : ScriptableObject
    {
        /// <summary>[UNITY] Name passed to <see cref="Resources.Load"/> (no folder, no extension).</summary>
        public const string ResourcesLoadName = "GemBonusSettings";

        [Header("Team triangle (yellow gems)")]
        [Tooltip(
            "Extra gems, in percent, from a rock inside your team's triangle, for EACH level of " +
            "your home planet. 5 means +5% at home level 1, +15% at level 3, and +30% at level 6. " +
            "0 turns the triangle gem bonus off. The triangle speed boost is separate and does not change.")]
        [Min(0f)]
        public float trianglePercentPerHomeLevel = 5f;

        [Header("Best miner commander (blue gems)")]
        [Tooltip(
            "Extra gems, in percent, for the team's best miner (most gems deposited) for EACH level of " +
            "the ship they are flying. Applies to every rock, inside a triangle or not. 5 means +5% in a " +
            "level 1 ship, +15% at level 3, +30% at level 6, and +35% in a Titan (level 7). 0 turns it off. " +
            "The best killer and best troop bonuses are separate and do not change.")]
        [Min(0f)]
        public float bestMinerPercentPerShipLevel = 5f;

        /// <summary>Triangle bonus as a fraction per home level (5 percent becomes 0.05).</summary>
        public float TriangleFractionPerHomeLevel => Mathf.Max(0f, trianglePercentPerHomeLevel) * 0.01f;

        /// <summary>Best-miner bonus as a fraction per ship level (5 percent becomes 0.05).</summary>
        public float BestMinerFractionPerShipLevel => Mathf.Max(0f, bestMinerPercentPerShipLevel) * 0.01f;

        /// <summary>Asset found by <see cref="Load"/>, kept so mining does not search Resources each tick.</summary>
        static GemBonusSettings s_cached;

        /// <summary>
        /// The Resources asset, or a hidden in-memory copy of the field defaults if the file is missing.
        /// Main thread only: ScriptableObjects cannot be read from Burst jobs.
        /// </summary>
        public static GemBonusSettings Load()
        {
            if (s_cached != null)
                return s_cached;

            // [UNITY] Same file in the Editor, the player, and the dedicated server.
            s_cached = Resources.Load<GemBonusSettings>(ResourcesLoadName);
            if (s_cached != null)
                return s_cached;

            // --- Missing file: keep the bonuses working at their default 5% ---
            s_cached = CreateInstance<GemBonusSettings>();
            s_cached.hideFlags = HideFlags.HideAndDontSave;
            return s_cached;
        }
    }
}
