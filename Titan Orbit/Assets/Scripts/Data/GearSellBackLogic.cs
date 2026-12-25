using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// Orbit Menu gear sell-back math. Tapping × on a purchased engine, drone, rocket,
    /// or mine returns half the gems that buy actually spent to the contributed gem bank.
    /// A 200-gem engine sells for 100. Free-gear buys spent 0, so they sell for 0.
    /// The dedicated server credits the bank; the loadout card caption uses the same
    /// helpers so the number on the row matches what the bank receives.
    /// Upgrade cards are a separate discard and do not use this path.
    /// </summary>
    public static class GearSellBackLogic
    {
        /// <summary>
        /// Fraction of the original purchase returned when the player sells gear.
        /// [TITAN-ORBIT] Half the sticker, not remaining charges — a half-used rocket
        /// pack still sells for 50% of what it cost.
        /// </summary>
        public const float SellBackFraction = 0.5f;

        /// <summary>
        /// Gems credited for a sale. Half of <paramref name="paidGems"/>, never negative.
        /// </summary>
        /// <param name="paidGems">Gems spent at buy time, or the catalog fallback for older rows.</param>
        public static float RefundGems(float paidGems)
        {
            // --- Guard ---
            // Free-gear and a missing catalog both land here as 0.
            if (paidGems <= 0f)
                return 0f;

            // [TITAN-ORBIT] Exact half so 200 → 100. The contributed ledger is a float,
            // so a 81-gem drone can return 40.5 without inventing a rounding rule.
            return paidGems * SellBackFraction;
        }

        /// <summary>
        /// Catalog sticker for a row bought before <c>PaidGems</c> was stamped.
        /// Components use <see cref="ShipComponentStoreData.GetComponentGemPrice"/> at
        /// the stamped buy level. Drones, rockets, and mines use
        /// <see cref="StoreItemData.GetPrice"/>.
        /// </summary>
        /// <param name="itemType">Store kind, including <see cref="StoreItemType.ShipComponent"/>.</param>
        /// <param name="componentId">Family part id. Ignored for drones / rockets / mines.</param>
        /// <param name="itemLevel">Buy level stamped on the row. 0 falls back to level 1.</param>
        public static float CatalogCost(StoreItemType itemType, string componentId, int itemLevel)
        {
            // --- Buy level ---
            // Price tables treat anything below 1 as level 1.
            int level = Mathf.Max(1, itemLevel);

            // --- Family / Titan extra part ---
            if (itemType == StoreItemType.ShipComponent)
            {
                ShipFamilyComponentEntry entry = null;
                if (!string.IsNullOrWhiteSpace(componentId))
                    BulletBankProfileUtility.TryFindComponentInAnyFamily(componentId, out entry);
                // Null entry still returns the part-price floor, same as a missing store card.
                return ShipComponentStoreData.GetComponentGemPrice(entry, level);
            }

            // --- Support pack (drone, rocket, mine) ---
            return StoreItemData.GetPrice(itemType, level);
        }

        /// <summary>
        /// Paid amount used for sell-back. Stamped buys use the gems actually spent
        /// (0 when free-gear was on). Older rows recompute the catalog sticker from ItemLevel.
        /// </summary>
        /// <param name="paidGemsStamped">True when the server wrote PaidGems at purchase.</param>
        /// <param name="paidGems">Gems spent when stamped. Ignored on older rows.</param>
        /// <param name="itemType">Store kind of the equipped row.</param>
        /// <param name="componentId">Part id for ship components.</param>
        /// <param name="itemLevel">Stamped buy level.</param>
        public static float ResolvePaidGems(
            bool paidGemsStamped,
            float paidGems,
            StoreItemType itemType,
            string componentId,
            int itemLevel)
        {
            // --- Live stamp wins ---
            // Free-gear writes 0 with the stamp set, so we must not fall through to catalog
            // or a debug buy would sell for half a price the player never paid.
            if (paidGemsStamped)
                return Mathf.Max(0f, paidGems);

            // --- Older ghost row ---
            // Matches bought before this stamp still sell for half of today's catalog
            // at the level they were purchased.
            return CatalogCost(itemType, componentId, itemLevel);
        }

        /// <summary>
        /// Player-facing sell caption, e.g. <c>Sell 100g</c>. Whole gems stay integers;
        /// a fractional refund keeps one decimal.
        /// </summary>
        /// <param name="refundGems">Already-halved sell-back amount.</param>
        public static string FormatSellBackCaption(float refundGems)
        {
            // --- Zero ---
            if (refundGems <= 0f)
                return "Sell 0g";

            // --- Whole gems ---
            // Store buttons already paint prices as F0, so 100.0 reads as 100.
            if (Mathf.Abs(refundGems - Mathf.Round(refundGems)) < 0.05f)
                return $"Sell {Mathf.RoundToInt(refundGems)}g";

            return $"Sell {refundGems:0.#}g";
        }

        /// <summary>
        /// Store-result toast after a successful sale, e.g. <c>Sold for 100g.</c>
        /// </summary>
        /// <param name="refundGems">Already-halved sell-back amount.</param>
        public static string FormatSoldMessage(float refundGems)
        {
            if (refundGems <= 0f)
                return "Sold for 0g.";

            if (Mathf.Abs(refundGems - Mathf.Round(refundGems)) < 0.05f)
                return $"Sold for {Mathf.RoundToInt(refundGems)}g.";

            return $"Sold for {refundGems:0.#}g.";
        }
    }
}
