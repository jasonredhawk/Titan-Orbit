namespace TitanOrbit.Data
{
    /// <summary>
    /// Which upgrade-tree cards a player has already paid for this match.
    /// Levels 1–6 are 21 ladder slots (1 + 2 + 3 + 4 + 5 + 6). Each slot is one bit
    /// in a <see cref="uint"/> so the ship ghost can carry the set without a list.
    /// Level 7 Titans stay unique planet bays and are not bits here.
    /// A set bit makes that card a free swap on every owned moon whose planet is big enough
    /// to build it. A level-6 pilot on a level-3 moon can take any card up to level 3 that they
    /// have already bought, and has to level the planet up for the rest. They always keep the
    /// ship they are flying. A card with no bit is a paid next-step buy, and that buy needs the
    /// same planet level.
    /// This helper is store/UI only. It does not change ghost layout or join.
    /// </summary>
    public static class OwnedShipLadder
    {
        /// <summary>Highest family hull on this mask. Titans are level 7 and are not stored.</summary>
        public const int MaxRegularLevel = 6;

        /// <summary>How many L1–L6 cards exist. Also the bit count used in the mask.</summary>
        public const int SlotCount = 21;

        /// <summary>Level 1, branch 0. Every new hull starts here, already owned.</summary>
        public const uint StarterMask = 1u;

        /// <summary>
        /// Bit index for one card, or -1 when the level or branch is not a family hull.
        /// Level 1 uses bit 0. Level 2 uses bits 1–2. Level 6 uses bits 15–20.
        /// The running start is the triangular number (level - 1) * level / 2.
        /// </summary>
        public static int SlotIndex(int level, int branch)
        {
            if (level < 1 || level > MaxRegularLevel)
                return -1;
            if (branch < 0 || branch >= level)
                return -1;
            return (level - 1) * level / 2 + branch;
        }

        /// <summary>
        /// True when this docked planet is big enough to build that family hull.
        /// Planets build ships up to their own level: a level-3 moon builds L1–L3.
        /// The same test covers a new purchase and a free swap onto a card the player
        /// already bought, so a freshly captured small planet is not a full shipyard.
        /// Titans (level 7) are not gated here — they need a level-6 planet with a full
        /// gem bank instead.
        /// </summary>
        /// <param name="hullLevel">Upgrade-tree level of the card.</param>
        /// <param name="planetLevel">Docked store planet level.</param>
        public static bool PlanetOffersHullLevel(int hullLevel, int planetLevel)
        {
            // Titans sit above the planet cap. Callers apply the Titan bay rules.
            if (hullLevel > MaxRegularLevel)
                return hullLevel == 7;
            if (hullLevel < 1)
                return false;
            // [TITAN-ORBIT] Planet level caps purchases and free swaps alike.
            int cap = planetLevel < 1 ? 1 : planetLevel;
            return hullLevel <= cap;
        }

        /// <summary>True when this mask already contains that L1–L6 card.</summary>
        public static bool Contains(uint mask, int level, int branch)
        {
            int index = SlotIndex(level, branch);
            if (index < 0)
                return false;
            return (mask & (1u << index)) != 0u;
        }

        /// <summary>Returns the mask with this card turned on. Out-of-range slots leave the mask unchanged.</summary>
        public static uint WithSlot(uint mask, int level, int branch)
        {
            int index = SlotIndex(level, branch);
            if (index < 0)
                return mask;
            return mask | (1u << index);
        }

        /// <summary>
        /// Fills a straight parent chain only when the hull the player is flying
        /// is missing from the mask. Ships bought before this mask existed have
        /// every bit clear; one legal walk (prefer the same branch index, else
        /// the branch below it) makes that current card and its ancestors Free.
        /// A mask that already contains the current card is left alone, so a
        /// later side-branch purchase is not replaced by this straight path.
        /// </summary>
        public static uint StampCurrentIfMissing(uint mask, int level, int branch)
        {
            // Titans are not bits. Callers pass the parked L1–L6 hull instead.
            if (level < 1 || level > MaxRegularLevel)
                return mask | StarterMask;

            if (branch < 0)
                branch = 0;
            if (branch >= level)
                branch = level - 1;

            if (Contains(mask, level, branch))
                return mask | StarterMask;

            int walkLevel = level;
            int walkBranch = branch;
            while (walkLevel >= 1)
            {
                mask = WithSlot(mask, walkLevel, walkBranch);
                if (walkLevel == 1)
                    break;

                // Parent of branch B is B when that index exists one level down, else B - 1.
                // Both are legal edges: a card at p can step to p or p + 1.
                int parentCount = walkLevel - 1;
                walkBranch = walkBranch < parentCount ? walkBranch : walkBranch - 1;
                if (walkBranch < 0)
                    walkBranch = 0;
                walkLevel--;
            }

            return mask;
        }

        /// <summary>
        /// Mask the orbit menu should paint. While a Titan is equipped the ghost
        /// level is 7, so the missing-path fill uses the hull parked on the Titan
        /// (<paramref name="previousLevel"/> / <paramref name="previousBranch"/>).
        /// </summary>
        public static uint ResolveMenuMask(
            uint mask,
            int shipLevel,
            int shipBranch,
            bool isMega,
            int previousLevel,
            int previousBranch)
        {
            int level = shipLevel;
            int branch = shipBranch;
            if (isMega && previousLevel >= 1 && previousLevel <= MaxRegularLevel)
            {
                level = previousLevel;
                branch = previousBranch;
            }

            return StampCurrentIfMissing(mask, level, branch);
        }
    }
}
