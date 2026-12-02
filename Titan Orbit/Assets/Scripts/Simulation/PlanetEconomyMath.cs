using Unity.Mathematics;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// Planet gem capacity and level-up rules shared by server ECS systems and legacy planet logic.
    /// Pure math — no EntityManager. Each level doubles the gem cap from the level-1 base, then
    /// the whole cap is scaled by this planet's body size divided by home-planet size. A home
    /// world keeps the unscaled curve (200, 400, 800, …). A smaller neutral needs fewer gems
    /// to fill the same level. Depositing fills the bar and triggers level-up when full (gems
    /// reset to 0 on level up). Paired with <see cref="PlanetPopulationMath"/> for people economy.
    /// Burst-compatible via Unity.Mathematics.
    /// </summary>
    public static class PlanetEconomyMath
    {
        /// <summary>[TITAN-ORBIT] Highest planet level reachable via gem deposits.</summary>
        public const int MaxPlanetLevel = 6;

        /// <summary>[TITAN-ORBIT] Gem cap at level 1 before doubling per level.</summary>
        public const float BaseMaxGemsLevel1 = 200f;

        /// <summary>
        /// Gem cap at <paramref name="level"/> for a planet the size of a home world.
        /// Level 1 = 200, and each level doubles (level 6 = 6400). Smaller bodies use
        /// <see cref="GetMaxGemsForLevel(int, float, float)"/>.
        /// </summary>
        /// <param name="level">Planet level (clamped to at least 1).</param>
        public static float GetMaxGemsForLevel(int level)
        {
            // Equal scales → factor 1, so this stays the home-planet curve.
            return GetMaxGemsForLevel(level, 1f, 1f);
        }

        /// <summary>
        /// How this body's size changes the gem bar compared with a home planet.
        /// 1 means "same as home". A planet one-third the home size returns about 0.33,
        /// so every level costs about one-third as many gems. Linear in body scale
        /// (the same <c>LocalTransform.Scale</c> population uses), not area or volume.
        /// </summary>
        /// <param name="planetScale">This planet's body scale. Values under 0.01 are treated as 0.01.</param>
        /// <param name="referenceHomeScale">
        /// Home-planet body scale for this match (<c>MapGenerationSettings.homePlanetSize</c>).
        /// Passing the same number as <paramref name="planetScale"/> keeps the unscaled curve.
        /// </param>
        public static float GetGemScaleFactor(float planetScale, float referenceHomeScale)
        {
            float reference = math.max(0.01f, referenceHomeScale);
            float scale = math.max(0.01f, planetScale);
            return scale / reference;
        }

        /// <summary>
        /// Gems this planet must store to leave <paramref name="level"/> (and the level-6
        /// bank a Titan purchase waits on). Home size uses 200 × 2^(level-1). Any other
        /// size multiplies that by <see cref="GetGemScaleFactor"/>. The result is rounded
        /// to a whole gem so the deposit check and the world label share one number.
        /// Never returns less than 1, so a bad scale cannot level a planet for free.
        /// </summary>
        /// <param name="level">Planet level (clamped to at least 1).</param>
        /// <param name="planetScale">This planet's body scale.</param>
        /// <param name="referenceHomeScale">Home-planet body scale. Same value as <paramref name="planetScale"/> on a home world.</param>
        public static float GetMaxGemsForLevel(int level, float planetScale, float referenceHomeScale)
        {
            level = math.max(1, level);
            // [STANDARD] Exponential cap: base × 2^(level-1), then × (planet / home).
            float unscaled = BaseMaxGemsLevel1 * math.pow(2f, level - 1);
            float scaled = unscaled * GetGemScaleFactor(planetScale, referenceHomeScale);
            return math.max(1f, math.round(scaled));
        }

        /// <summary>
        /// Adds gems up to the current level cap; when full, attempts one level-up and resets gems.
        /// Called by server deposit systems when ships contribute gems to a planet.
        /// The cap follows this planet's size — see <see cref="GetMaxGemsForLevel(int, float, float)"/>.
        /// </summary>
        /// <param name="planetLevel">Current level; incremented on successful level-up.</param>
        /// <param name="currentGems">Running gem total; clamped to cap, zeroed on level-up.</param>
        /// <param name="amount">Gems to add this deposit (ignored if ≤ 0).</param>
        /// <param name="planetScale">This planet's body scale.</param>
        /// <param name="referenceHomeScale">Home-planet body scale for this match.</param>
        public static void DepositGems(
            ref int planetLevel,
            ref float currentGems,
            float amount,
            float planetScale,
            float referenceHomeScale)
        {
            if (amount <= 0f)
                return;

            // --- Fill toward cap ---
            float maxGems = GetMaxGemsForLevel(planetLevel, planetScale, referenceHomeScale);
            currentGems = math.min(currentGems + amount, maxGems);

            // --- Level-up when bar is full ---
            // [TITAN-ORBIT] Small epsilon avoids float edge cases at exactly full.
            if (currentGems >= maxGems - 0.001f)
            {
                currentGems = maxGems;
                TryLevelUp(ref planetLevel, ref currentGems, planetScale, referenceHomeScale);
            }
        }

        /// <summary>
        /// Attempts one level-up when gems are at the current level cap. Returns false at max level
        /// or when gems are not full. The cap is the size-scaled bar, not the home-planet curve.
        /// </summary>
        /// <param name="planetLevel">Incremented on success.</param>
        /// <param name="currentGems">Reset to 0 on success.</param>
        /// <param name="planetScale">This planet's body scale.</param>
        /// <param name="referenceHomeScale">Home-planet body scale for this match.</param>
        /// <returns>True when level increased.</returns>
        public static bool TryLevelUp(
            ref int planetLevel,
            ref float currentGems,
            float planetScale,
            float referenceHomeScale)
        {
            if (planetLevel >= MaxPlanetLevel)
                return false;

            float maxGems = GetMaxGemsForLevel(planetLevel, planetScale, referenceHomeScale);
            if (currentGems < maxGems - 0.001f)
                return false;

            planetLevel++;
            currentGems = 0f;
            return true;
        }
    }
}
