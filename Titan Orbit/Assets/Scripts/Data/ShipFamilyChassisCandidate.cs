using System;
using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// One hull that may appear in a planet's upgrade tree.
    /// The family folder has more ship prefabs than the 21 grade slots
    /// (levels 1–6: 1 + 2 + 3 + 4 + 5 + 6). This row is one of those prefabs.
    /// <see cref="PlanetUpgradeTreeRoll"/> picks a subset per planet and sorts
    /// the winners into those grades by the baked gem costs below.
    /// The authored <see cref="ShipFamilyDefinition.upgradeTree"/> stays the
    /// fallback when no match is running, or when this pool is not larger than
    /// the grade list.
    /// </summary>
    [Serializable]
    public class ShipFamilyChassisCandidate
    {
        /// <summary>
        /// Hull identity, prefab, menu art, and level-1 power bake.
        /// <see cref="ShipFamilyChassisTierEntry.chassisId"/> uses a
        /// <c>_N</c> marker (<c>AstroEagle_N7</c>) so it does not collide with
        /// the authored slot ids (<c>AstroEagle_07</c>).
        /// <see cref="ShipFamilyChassisTierEntry.minHomePlanetLevel"/> on this
        /// asset copy stays 1. The match roll writes the real grade onto a clone.
        /// </summary>
        public ShipFamilyChassisTierEntry hull = new ShipFamilyChassisTierEntry();

        /// <summary>Gem price of this prefab at ship level 1, abilities maxed. Used to place the hull in a grade.</summary>
        public int gemCostLevel1;
        /// <summary>Gem price at ship level 2. Orders cards inside a grade after the level-1 band is chosen.</summary>
        public int gemCostLevel2;
        /// <summary>Gem price at ship level 3.</summary>
        public int gemCostLevel3;
        /// <summary>Gem price at ship level 4.</summary>
        public int gemCostLevel4;
        /// <summary>Gem price at ship level 5.</summary>
        public int gemCostLevel5;
        /// <summary>Gem price at ship level 6.</summary>
        public int gemCostLevel6;

        /// <summary>
        /// Baked gem price for a grade. Levels outside 1–6 clamp to the nearest end
        /// so a sort never reads an unpriced band as zero and shuffles the row.
        /// </summary>
        /// <param name="shipLevel">Upgrade-tree grade, normally 1–6.</param>
        /// <returns>Editor-baked part total, or 0 when the pool was never collected.</returns>
        public int GemCostAtLevel(int shipLevel)
        {
            // --- Band lookup ---
            // [TITAN-ORBIT] These six ints are the same StatGemPricing totals the
            // family inspector uses when it builds the authored tree. Runtime sort
            // reads them so a match does not walk every prefab child again.
            switch (shipLevel)
            {
                case 1: return gemCostLevel1;
                case 2: return gemCostLevel2;
                case 3: return gemCostLevel3;
                case 4: return gemCostLevel4;
                case 5: return gemCostLevel5;
                default:
                    return shipLevel < 1 ? gemCostLevel1 : gemCostLevel6;
            }
        }

        /// <summary>
        /// Stable chassis id for a folder prefab. <c>AstroEagle</c> + <c>AstroEagle7</c>
        /// becomes <c>AstroEagle_N7</c>. The <c>_N</c> marker keeps the id off the
        /// authored ladder ids <c>AstroEagle_01</c> … <c>AstroEagle_21</c>.
        /// </summary>
        /// <param name="familyId">Family prefix, such as AstroEagle.</param>
        /// <param name="prefabName">Prefab asset name, such as AstroEagle7.</param>
        /// <returns>Id that fits a NetCode fixed string (well under 64 characters).</returns>
        public static string MakeChassisId(string familyId, string prefabName)
        {
            // --- Strip a repeated family prefix ---
            // [TITAN-ORBIT] Prefab names already start with the family
            // (LightFox18, SpaceExcalibur_7). Repeating it would waste the
            // 64-character chassis-id budget on the ghost.
            string family = string.IsNullOrWhiteSpace(familyId) ? "Ship" : familyId.Trim();
            string rest = prefabName ?? string.Empty;
            if (rest.StartsWith(family, StringComparison.OrdinalIgnoreCase))
                rest = rest.Substring(family.Length);
            rest = rest.TrimStart('_', ' ');
            if (rest.Length == 0)
                rest = "Hull";

            return family + "_N" + rest;
        }
    }
}
