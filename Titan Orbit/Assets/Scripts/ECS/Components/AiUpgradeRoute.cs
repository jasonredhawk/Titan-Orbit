using TitanOrbit.Core;
using TitanOrbit.Data;
using Unity.Entities;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Hulls on one auto-purchase ladder. One branch per level, 2 through 7.
    /// <see cref="Unset"/> means that level is not part of the path.
    /// The orbit menu writes this onto the local player's ship only. Spawned
    /// AI ships roll their own ladder at spawn and never read the player's marks.
    /// The menu keeps a matching copy in <see cref="AiUpgradeRouteState"/>.
    /// </summary>
    public struct AiUpgradeRoute : IComponentData
    {
        /// <summary>No card marked at this level.</summary>
        public const byte Unset = 255;

        /// <summary>Branch index at level 2, or <see cref="Unset"/>.</summary>
        public byte B2;
        /// <summary>Branch index at level 3, or <see cref="Unset"/>.</summary>
        public byte B3;
        /// <summary>Branch index at level 4, or <see cref="Unset"/>.</summary>
        public byte B4;
        /// <summary>Branch index at level 5, or <see cref="Unset"/>.</summary>
        public byte B5;
        /// <summary>Branch index at level 6, or <see cref="Unset"/>.</summary>
        public byte B6;
        /// <summary>Branch index at level 7, or <see cref="Unset"/>.</summary>
        public byte B7;
        /// <summary>
        /// Planet whose upgrade tree these marks belong to. 0 until the player pins
        /// a card this match. Autopilot buys on that moon, so the highlighted hulls
        /// are the ones that get purchased.
        /// </summary>
        public int StorePlanetId;

        /// <summary>Marked branch at <paramref name="level"/>, or <see cref="Unset"/>.</summary>
        public byte Get(int level)
        {
            switch (level)
            {
                case 2: return B2;
                case 3: return B3;
                case 4: return B4;
                case 5: return B5;
                case 6: return B6;
                case 7: return B7;
                default: return Unset;
            }
        }

        /// <summary>Writes <paramref name="branch"/> at <paramref name="level"/>. Out of range clears that level.</summary>
        public void Set(int level, int branch)
        {
            byte value = branch < 0 || branch > 254 ? Unset : (byte)branch;
            switch (level)
            {
                case 2: B2 = value; break;
                case 3: B3 = value; break;
                case 4: B4 = value; break;
                case 5: B5 = value; break;
                case 6: B6 = value; break;
                case 7: B7 = value; break;
            }
        }
    }

    /// <summary>
    /// Client copy of the auto-purchase marks for the match that is open now.
    /// The orbit menu paints these on the tree cards. The server never reads this
    /// static. A new game starts blank — the old ladder is not kept on this device.
    /// </summary>
    public static class AiUpgradeRouteState
    {
        /// <summary>Older builds wrote the ladder here. A new game deletes that key.</summary>
        const string PrefKey = "TitanOrbit.AiUpgradeRoute";

        static bool _loaded;
        static int _seenGeneration = int.MinValue;
        static uint _seenSeed;
        static uint _pick;
        static int _storePlanetId;
        static byte _b2 = AiUpgradeRoute.Unset;
        static byte _b3 = AiUpgradeRoute.Unset;
        static byte _b4 = AiUpgradeRoute.Unset;
        static byte _b5 = AiUpgradeRoute.Unset;
        static byte _b6 = AiUpgradeRoute.Unset;
        static byte _b7 = AiUpgradeRoute.Unset;

        /// <summary>
        /// Domain reload and the next Play Mode enter start with an empty ladder.
        /// <see cref="ClientTeamFlowState"/> bumps its generation the same way.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetSubsystemRegistration() => ClearForNewMatch();

        /// <summary>Play Mode enter with domain reload disabled still starts blank.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void ResetBeforeSceneLoad() => ClearForNewMatch();

        /// <summary>The six marks, ready to send.</summary>
        public static AiUpgradeRoute Current
        {
            get
            {
                EnsureLoaded();
                return Pack();
            }
        }

        /// <summary>True when this tree card is on the auto-purchase path.</summary>
        public static bool IsMarked(int level, int branch)
        {
            EnsureLoaded();
            byte marked = Pack().Get(level);
            return marked != AiUpgradeRoute.Unset && marked == branch;
        }

        /// <summary>
        /// Turns this card on or off. One card per level. A second tap clears
        /// only that level. A high card turned on while the levels under it are
        /// empty gets a random legal walk down to level 2. If those levels are
        /// already filled but cannot reach the new card, they are replaced with
        /// a walk that can. A card above the click that the new ship cannot
        /// reach is replaced the same way. Clearing every card leaves the ladder
        /// empty so autopilot picks at random.
        /// <paramref name="storePlanetId"/> is the moon whose tree is on screen.
        /// Autopilot buys that family's hulls.
        /// </summary>
        public static void Select(int level, int branch, int shipLevel, int shipBranch, int storePlanetId)
        {
            // --- Reject a card the tree does not have ---
            EnsureLoaded();
            if (storePlanetId > 0)
                _storePlanetId = storePlanetId;
            if (level < 2 || level > 7)
                return;
            int count = UpgradeTree.GetShipCountForLevel(level);
            if (branch < 0 || branch >= count)
                return;

            // --- Second tap on the lit card clears only that level ---
            // The ships above and below stay as they were. The player can turn
            // the last one off and leave the whole ladder empty.
            if (IsMarked(level, branch))
            {
                Assign(level, AiUpgradeRoute.Unset);
                return;
            }

            Assign(level, (byte)branch);

            // --- Keep a lower path that still reaches this ship ---
            // An empty stretch under the click is filled. A stretch that can no
            // longer upgrade into the click is thrown out and rolled again.
            // Cards further up the tree that this ship cannot buy are replaced.
            AiUpgradeRoute current = Pack();
            bool fillBelow = level > 2 &&
                             (!AnyMarkedBelow(level) ||
                              !AiUpgradeRoutePaths.LowerMarksReach(
                                  current, level, branch, shipLevel, shipBranch));
            bool repairAbove = AiUpgradeRoutePaths.UpperMarksBroken(current, level, branch);
            if (fillBelow || repairAbove)
            {
                if (_pick == 0u)
                    _pick = 0x51A7C0DEu;
                if (fillBelow)
                {
                    AiUpgradeRoutePaths.FillLevelsBelow(
                        ref current, level, branch, ref _pick, shipLevel, shipBranch);
                }

                if (repairAbove)
                {
                    AiUpgradeRoutePaths.RepairLevelsAbove(
                        ref current, level, branch, ref _pick);
                }

                _b2 = current.B2;
                _b3 = current.B3;
                _b4 = current.B4;
                _b5 = current.B5;
                _b6 = current.B6;
                _b7 = current.B7;
            }
        }

        /// <summary>True when some level under <paramref name="level"/> already has a card.</summary>
        static bool AnyMarkedBelow(int level)
        {
            AiUpgradeRoute route = Pack();
            for (int below = 2; below < level; below++)
            {
                if (route.Get(below) != AiUpgradeRoute.Unset)
                    return true;
            }

            return false;
        }

        /// <summary>Writes one level. Other levels are left alone.</summary>
        static void Assign(int level, byte branch)
        {
            switch (level)
            {
                case 2: _b2 = branch; break;
                case 3: _b3 = branch; break;
                case 4: _b4 = branch; break;
                case 5: _b5 = branch; break;
                case 6: _b6 = branch; break;
                case 7: _b7 = branch; break;
            }
        }

        /// <summary>
        /// Drops the ladder when the player leaves a match or the map seed changes.
        /// The first look at a generation does not wipe marks pinned in this same game.
        /// A saved ladder from an older build is deleted and not shown.
        /// </summary>
        public static bool SyncMatch()
        {
            EnsureLoaded();
            int generation = ClientTeamFlowState.PlaySessionGeneration;
            uint seed = ShipFamilyMatchBonuses.ActiveMatchSeed;
            bool generationChanged = _seenGeneration != int.MinValue && generation != _seenGeneration;
            bool seedChanged = _seenSeed != 0 && seed != 0 && seed != _seenSeed;
            bool cleared = generationChanged || seedChanged;
            if (cleared)
                ClearForNewMatch();
            _seenGeneration = generation;
            if (seed != 0)
                _seenSeed = seed;
            return cleared;
        }

        /// <summary>Empty marks for the next game, and forget the device copy.</summary>
        public static void ClearForNewMatch()
        {
            _loaded = true;
            _pick = 0u;
            _storePlanetId = 0;
            _b2 = AiUpgradeRoute.Unset;
            _b3 = AiUpgradeRoute.Unset;
            _b4 = AiUpgradeRoute.Unset;
            _b5 = AiUpgradeRoute.Unset;
            _b6 = AiUpgradeRoute.Unset;
            _b7 = AiUpgradeRoute.Unset;
            if (PlayerPrefs.HasKey(PrefKey))
            {
                PlayerPrefs.DeleteKey(PrefKey);
                PlayerPrefs.Save();
            }
        }

        static AiUpgradeRoute Pack() => new AiUpgradeRoute
        {
            B2 = _b2, B3 = _b3, B4 = _b4, B5 = _b5, B6 = _b6, B7 = _b7,
            StorePlanetId = _storePlanetId,
        };

        static void EnsureLoaded()
        {
            if (_loaded)
                return;

            _loaded = true;
            _b2 = AiUpgradeRoute.Unset;
            _b3 = AiUpgradeRoute.Unset;
            _b4 = AiUpgradeRoute.Unset;
            _b5 = AiUpgradeRoute.Unset;
            _b6 = AiUpgradeRoute.Unset;
            _b7 = AiUpgradeRoute.Unset;
            _storePlanetId = 0;
            if (PlayerPrefs.HasKey(PrefKey))
            {
                PlayerPrefs.DeleteKey(PrefKey);
                PlayerPrefs.Save();
            }
        }
    }

    /// <summary>
    /// Builds one fixed upgrade ladder. Levels 1–5 can step to the same branch or
    /// one branch higher. Level 6 pairs into a titan: branches 0–1, 2–3, and 4–5.
    /// Walking backward from a chosen hull picks a random legal parent at each
    /// lower level, so the menu can show every card before the first purchase.
    /// Rolling only the next buy would still be random, and two ships that share
    /// a level-6 goal could diverge on the way there.
    /// </summary>
    public static class AiUpgradeRoutePaths
    {
        /// <summary>
        /// Ladder for the ship the local player clicked. Always includes the titan
        /// that the level-6 card on this ladder unlocks. <paramref name="roll"/>
        /// advances once per random parent or child. Parents stay reachable from
        /// (<paramref name="shipLevel"/>, <paramref name="shipBranch"/>) when any
        /// legal parent still is, so autopilot can actually buy the ladder.
        /// </summary>
        public static AiUpgradeRoute FromChosenCard(
            int level,
            int branch,
            ref uint roll,
            int shipLevel,
            int shipBranch)
        {
            // --- Empty marks, then the clicked card ---
            // A zeroed struct would mean branch 0, which is a real hull. Unset is
            // the only value that means "not on the path".
            AiUpgradeRoute route = Blank();
            if (level < 2 || level > 7)
                return route;
            if (shipLevel < 1)
                shipLevel = 1;
            if (shipBranch < 0)
                shipBranch = 0;

            if (level == 7)
            {
                // Two level-6 hulls feed each titan. Prefer one this ship can still reach.
                route.B7 = (byte)branch;
                int first = branch * 2;
                int second = first + 1;
                int parent = PickReachable(first, second, 6, shipLevel, shipBranch, ref roll);
                route.B6 = (byte)parent;
                WalkDown(ref route, 6, parent, ref roll, shipLevel, shipBranch);
                return route;
            }

            route.Set(level, branch);
            int cursor = branch;
            for (int at = level; at < 6; at++)
            {
                cursor = PickChild(at, cursor, ref roll);
                route.Set(at + 1, cursor);
            }

            // The titan is determined by the level-6 hull. Autopilot on this
            // player's ship buys that titan after the ladder.
            route.B7 = (byte)(cursor / 2);
            WalkDown(ref route, level, branch, ref roll, shipLevel, shipBranch);
            return route;
        }

        /// <summary>
        /// Fills every level under <paramref name="level"/> with one random legal
        /// parent chain that still reaches <paramref name="branch"/>. Levels at
        /// and above the click are left as the caller set them, so a titan click
        /// on a blank tree also picks one of the two level-6 hulls that feed it.
        /// </summary>
        public static void FillLevelsBelow(
            ref AiUpgradeRoute route,
            int level,
            int branch,
            ref uint roll,
            int shipLevel,
            int shipBranch)
        {
            if (shipLevel < 1)
                shipLevel = 1;
            if (shipBranch < 0)
                shipBranch = 0;

            // A titan is not a parent of a level-6 hull. Pick one of the two
            // level-6 cards that upgrade into it, then walk down from there.
            if (level == 7)
            {
                int first = branch * 2;
                int second = first + 1;
                int parent = PickReachable(first, second, 6, shipLevel, shipBranch, ref roll);
                route.B6 = (byte)parent;
                WalkDown(ref route, 6, parent, ref roll, shipLevel, shipBranch);
                return;
            }

            WalkDown(ref route, level, branch, ref roll, shipLevel, shipBranch);
        }

        /// <summary>
        /// True when every marked ship under <paramref name="level"/> can still
        /// upgrade into <paramref name="branch"/>, including through the hull the
        /// player is flying when that hull sits between two marks.
        /// </summary>
        public static bool LowerMarksReach(
            AiUpgradeRoute route,
            int level,
            int branch,
            int shipLevel,
            int shipBranch)
        {
            if (shipLevel < 1)
                shipLevel = 1;
            if (shipBranch < 0)
                shipBranch = 0;

            // Walk the marks from the level-1 starter. A gap is fine: the next
            // mark only has to be reachable across the steps between them.
            int prevLevel = 1;
            int prevBranch = 0;
            for (int below = 2; below < level; below++)
            {
                byte marked = route.Get(below);
                if (marked == AiUpgradeRoute.Unset)
                    continue;
                if (!MarkFits(prevLevel, prevBranch, below, marked, shipLevel, shipBranch))
                    return false;
                prevLevel = below;
                prevBranch = marked;
            }

            return MarkFits(prevLevel, prevBranch, level, branch, shipLevel, shipBranch);
        }

        /// <summary>
        /// True when a marked ship above <paramref name="level"/> cannot be
        /// bought from <paramref name="branch"/>. Unmarked levels are not a break.
        /// </summary>
        public static bool UpperMarksBroken(AiUpgradeRoute route, int level, int branch)
        {
            int cursorLevel = level;
            int cursorBranch = branch;
            for (int above = level + 1; above <= 7; above++)
            {
                byte marked = route.Get(above);
                if (marked == AiUpgradeRoute.Unset)
                    continue;
                if (!CanStillReach(cursorLevel, cursorBranch, above, marked))
                    return true;
                cursorLevel = above;
                cursorBranch = marked;
            }

            return false;
        }

        /// <summary>
        /// Replaces marked ships above <paramref name="level"/> that
        /// <paramref name="branch"/> can no longer reach. A mark that is still
        /// reachable stays. A broken one becomes a random ship that is.
        /// </summary>
        public static void RepairLevelsAbove(
            ref AiUpgradeRoute route,
            int level,
            int branch,
            ref uint roll)
        {
            int cursorLevel = level;
            int cursorBranch = branch;
            for (int above = level + 1; above <= 7; above++)
            {
                byte marked = route.Get(above);
                if (marked == AiUpgradeRoute.Unset)
                    continue;
                if (CanStillReach(cursorLevel, cursorBranch, above, marked))
                {
                    cursorLevel = above;
                    cursorBranch = marked;
                    continue;
                }

                // The old card is off the ladder. Pick any ship at this level
                // the cursor can still buy, then keep walking from that ship.
                int replacement = RandomReachable(cursorLevel, cursorBranch, above, ref roll);
                if (replacement < 0)
                {
                    route.Set(above, AiUpgradeRoute.Unset);
                    continue;
                }

                route.Set(above, replacement);
                cursorLevel = above;
                cursorBranch = replacement;
            }
        }

        /// <summary>
        /// True when <paramref name="nextBranch"/> at <paramref name="nextLevel"/>
        /// is reachable from the previous mark, and from the live hull when the
        /// hull sits strictly between those two marks.
        /// </summary>
        static bool MarkFits(
            int prevLevel,
            int prevBranch,
            int nextLevel,
            int nextBranch,
            int shipLevel,
            int shipBranch)
        {
            if (!CanStillReach(prevLevel, prevBranch, nextLevel, nextBranch))
                return false;
            if (shipLevel <= prevLevel || shipLevel >= nextLevel)
                return true;
            return CanStillReach(prevLevel, prevBranch, shipLevel, shipBranch) &&
                   CanStillReach(shipLevel, shipBranch, nextLevel, nextBranch);
        }

        /// <summary>
        /// Uniform pick among branches at <paramref name="toLevel"/> that
        /// <paramref name="fromLevel"/> / <paramref name="fromBranch"/> can still reach.
        /// Returns -1 when none can.
        /// </summary>
        static int RandomReachable(int fromLevel, int fromBranch, int toLevel, ref uint roll)
        {
            int count = UpgradeTree.GetShipCountForLevel(toLevel);
            int matches = 0;
            int chosen = -1;
            for (int candidate = 0; candidate < count; candidate++)
            {
                if (!CanStillReach(fromLevel, fromBranch, toLevel, candidate))
                    continue;
                matches++;
                // Reservoir: each match so far has an equal chance to be kept.
                if (Next(ref roll, matches) == 0)
                    chosen = candidate;
            }

            return chosen;
        }

        /// <summary>Same ladder, starting from the level-1 hull every bot launches in.</summary>
        public static AiUpgradeRoute FromChosenCard(int level, int branch, ref uint roll)
        {
            return FromChosenCard(level, branch, ref roll, 1, 0);
        }

        /// <summary>
        /// Ladder for one spawned AI ship. Picks any level-6 hull — every one is
        /// reachable from the level-1 starter — then a random legal walk back to
        /// level 2. The titan is left unset. Only the player's own autopilot buys one.
        /// </summary>
        public static AiUpgradeRoute RollRemoteShip(ref uint roll)
        {
            int count = UpgradeTree.GetShipCountForLevel(6);
            int goal = Next(ref roll, count);
            AiUpgradeRoute route = FromChosenCard(6, goal, ref roll);
            route.B7 = AiUpgradeRoute.Unset;
            return route;
        }

        /// <summary>All six levels unmarked.</summary>
        static AiUpgradeRoute Blank()
        {
            return new AiUpgradeRoute
            {
                B2 = AiUpgradeRoute.Unset,
                B3 = AiUpgradeRoute.Unset,
                B4 = AiUpgradeRoute.Unset,
                B5 = AiUpgradeRoute.Unset,
                B6 = AiUpgradeRoute.Unset,
                B7 = AiUpgradeRoute.Unset,
            };
        }

        /// <summary>
        /// Fills levels below <paramref name="fromLevel"/> without changing the
        /// card already chosen there. Each parent is a hull that can legally
        /// upgrade into the child.
        /// </summary>
        static void WalkDown(
            ref AiUpgradeRoute route,
            int fromLevel,
            int fromBranch,
            ref uint roll,
            int shipLevel,
            int shipBranch)
        {
            int child = fromBranch;
            for (int level = fromLevel; level > 2; level--)
            {
                int parent = PickParent(level, child, ref roll, shipLevel, shipBranch);
                route.Set(level - 1, parent);
                child = parent;
            }
        }

        /// <summary>
        /// Random legal branch at <paramref name="childLevel"/> − 1 that upgrades
        /// into <paramref name="childBranch"/>. When the ship can still reach one
        /// of those parents, the other parent is not used.
        /// </summary>
        static int PickParent(
            int childLevel,
            int childBranch,
            ref uint roll,
            int shipLevel,
            int shipBranch)
        {
            // Staying on a branch and moving one higher are the only forward steps,
            // so the parent is this branch or the one just below it.
            int stay = childBranch;
            int drop = childBranch - 1;
            bool stayOk = UpgradeTree.IsValidUpgradeStep(childLevel - 1, stay, childLevel, childBranch);
            bool dropOk = UpgradeTree.IsValidUpgradeStep(childLevel - 1, drop, childLevel, childBranch);
            if (stayOk && dropOk)
            {
                bool stayReach = CanStillReach(shipLevel, shipBranch, childLevel - 1, stay);
                bool dropReach = CanStillReach(shipLevel, shipBranch, childLevel - 1, drop);
                if (stayReach && !dropReach)
                    return stay;
                if (dropReach && !stayReach)
                    return drop;
                return Next(ref roll, 2) == 0 ? drop : stay;
            }

            if (dropOk)
                return drop;
            return stay;
        }

        /// <summary>
        /// Picks <paramref name="first"/> or <paramref name="second"/> at
        /// <paramref name="level"/>. A branch this ship can still reach wins.
        /// </summary>
        static int PickReachable(
            int first,
            int second,
            int level,
            int shipLevel,
            int shipBranch,
            ref uint roll)
        {
            bool firstOk = CanStillReach(shipLevel, shipBranch, level, first);
            bool secondOk = CanStillReach(shipLevel, shipBranch, level, second);
            if (firstOk && !secondOk)
                return first;
            if (secondOk && !firstOk)
                return second;
            return Next(ref roll, 2) == 0 ? first : second;
        }

        /// <summary>
        /// True when a hull at <paramref name="shipLevel"/> / <paramref name="shipBranch"/>
        /// can still arrive at <paramref name="level"/> / <paramref name="branch"/> by
        /// staying or moving one branch higher each step. Titans use the level-6 pair map.
        /// </summary>
        static bool CanStillReach(int shipLevel, int shipBranch, int level, int branch)
        {
            if (shipLevel < 1 || level < shipLevel || shipBranch < 0 || branch < 0)
                return false;
            if (branch >= UpgradeTree.GetShipCountForLevel(level))
                return false;
            if (level == shipLevel)
                return branch == shipBranch;
            if (level <= 6)
            {
                int steps = level - shipLevel;
                return branch >= shipBranch && branch <= shipBranch + steps;
            }

            if (shipLevel >= 6)
                return shipLevel == 6 && branch == shipBranch / 2;

            int stepsToSix = 6 - shipLevel;
            int maxBranch = shipBranch + stepsToSix;
            if (maxBranch > 5)
                maxBranch = 5;
            for (int candidate = shipBranch; candidate <= maxBranch; candidate++)
            {
                if (candidate / 2 == branch)
                    return true;
            }

            return false;
        }

        /// <summary>Random legal branch at <paramref name="level"/> + 1 from <paramref name="branch"/>.</summary>
        static int PickChild(int level, int branch, ref uint roll)
        {
            int stay = branch;
            int rise = branch + 1;
            bool stayOk = UpgradeTree.IsValidUpgradeStep(level, branch, level + 1, stay);
            bool riseOk = UpgradeTree.IsValidUpgradeStep(level, branch, level + 1, rise);
            if (stayOk && riseOk)
                return Next(ref roll, 2) == 0 ? stay : rise;
            if (riseOk)
                return rise;
            return stay;
        }

        /// <summary>Uniform value in 0 .. <paramref name="span"/> − 1. Advances <paramref name="roll"/>.</summary>
        static int Next(ref uint roll, int span)
        {
            if (span <= 1)
                return 0;

            uint x = roll == 0u ? 0xA11CE5u : roll;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            if (x == 0u)
                x = 0xA11CE5u;
            roll = x;
            return (int)(x % (uint)span);
        }
    }
}
