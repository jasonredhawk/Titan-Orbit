using TitanOrbit.Core;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Jobs an AI hull may do. Each value is one bit. The leaderboard toggles
    /// Attack, Mine, Capture, and Upgrade for the local idle hull and for spawned
    /// bots. The brain picks among the ones that are on. <see cref="All"/> is those
    /// four. <see cref="ShipInput.TheatricalFocus"/> carries the idle-hull byte.
    /// Spawned bots carry theirs on <see cref="BotAiFocus"/> instead.
    /// </summary>
    [System.Flags]
    public enum TheatricalAiFocus : byte
    {
        /// <summary>No bits. The hull stops. A new game still starts at <see cref="All"/>.</summary>
        None = 0,
        /// <summary>Fight a ship in gun range. Alone, also hunt across the torus.</summary>
        Attack = 1 << 0,
        /// <summary>Mine rocks and bank the gems. Does not leave to capture.</summary>
        Mine = 1 << 1,
        /// <summary>Load and drop troops on a world this team can take.</summary>
        Capture = 1 << 2,
        /// <summary>
        /// Old focus bit. Kept so a saved mask does not shift Upgrade.
        /// Not part of <see cref="All"/>, so the leaderboard and the brain ignore it.
        /// A comms Defend order is a task, not this bit.
        /// </summary>
        Defend = 1 << 3,
        /// <summary>
        /// Spend gems on the next hull, ship abilities, turrets, and planet levels.
        /// </summary>
        Upgrade = 1 << 4,
        /// <summary>Every leaderboard toggle on. Defend is not included.</summary>
        All = Attack | Mine | Capture | Upgrade,
    }

    /// <summary>
    /// Bit tests for <see cref="TheatricalAiFocus"/>. Shared by the panel and the
    /// server brain so both agree on what "on" means.
    /// </summary>
    public static class TheatricalAiFocusRules
    {
        /// <summary>
        /// Attack, mine, capture, and upgrade, with defend left off.
        /// That matches the brain's original program: gun-range fights, hull grind,
        /// then capture, and team orders still apply.
        /// </summary>
        public const TheatricalAiFocus Classic =
            TheatricalAiFocus.Attack | TheatricalAiFocus.Mine |
            TheatricalAiFocus.Capture | TheatricalAiFocus.Upgrade;

        /// <summary>True when <paramref name="bit"/> is set on <paramref name="mask"/>.</summary>
        public static bool Has(TheatricalAiFocus mask, TheatricalAiFocus bit) =>
            bit != 0 && (mask & bit) == bit;

        /// <summary>True when every job bit is off. The hull is idle.</summary>
        public static bool IsIdle(TheatricalAiFocus mask) =>
            (mask & TheatricalAiFocus.All) == 0;

        /// <summary>
        /// True when this hull may break off to shoot someone already in gun range.
        /// Idle does not shoot.
        /// </summary>
        public static bool AllowsAttack(TheatricalAiFocus mask) =>
            Has(mask, TheatricalAiFocus.Attack);

        /// <summary>
        /// True when the toggles match <see cref="Classic"/>. The brain then keeps
        /// its original program, including commander orders. Any of the four jobs
        /// off means the panel is narrowing the choice.
        /// Idle is not classic — a cleared mask must not fall through into mining.
        /// </summary>
        public static bool IsClassicProgram(TheatricalAiFocus mask) =>
            (mask & TheatricalAiFocus.All) == Classic;

        /// <summary>
        /// True when <paramref name="task"/> is one of the jobs still toggled on.
        /// A classic mask allows every task the original program uses.
        /// Idle allows only <see cref="BotTaskKind.None"/>, so a ship that was
        /// mining stops on the tick the last bit goes dark.
        /// Mine and collect follow the Mine bit alone. Upgrade does not keep a
        /// rock run going after Mine is turned off.
        /// </summary>
        public static bool AllowsTask(TheatricalAiFocus mask, BotTaskKind task)
        {
            if (IsIdle(mask))
                return task == BotTaskKind.None;

            if (IsClassicProgram(mask))
                return true;

            switch (task)
            {
                case BotTaskKind.Attack:
                    return Has(mask, TheatricalAiFocus.Attack);
                case BotTaskKind.Mine:
                case BotTaskKind.Collect:
                    return Has(mask, TheatricalAiFocus.Mine);
                case BotTaskKind.Deposit:
                case BotTaskKind.FundTurret:
                    return Has(mask, TheatricalAiFocus.Mine) || Has(mask, TheatricalAiFocus.Upgrade);
                case BotTaskKind.Upgrade:
                    return Has(mask, TheatricalAiFocus.Upgrade);
                case BotTaskKind.LoadTroops:
                case BotTaskKind.UnloadTroops:
                case BotTaskKind.Transport:
                    return Has(mask, TheatricalAiFocus.Capture);
                case BotTaskKind.Defend:
                    // No leaderboard toggle. A comms Defend order still counts,
                    // the same way Hold does, while any job bit is on.
                    return true;
                default:
                    return true;
            }
        }

        /// <summary>
        /// Mask stored on a spawned bot. Zero is idle: every job was turned off.
        /// A missing component is not this path — spawn writes <see cref="Classic"/>,
        /// which is non-zero, so a new bot still starts on the original four jobs.
        /// Any other value keeps only the four leaderboard bits. The old Defend
        /// bit is dropped here.
        /// </summary>
        public static TheatricalAiFocus ResolveSpawned(byte raw) =>
            (TheatricalAiFocus)(raw & (byte)TheatricalAiFocus.All);

        /// <summary>
        /// Turns one job on or off. A value that is not a single bit is ignored.
        /// Clearing the last job is allowed. The hull then idles.
        /// </summary>
        /// <returns>False when the mask did not change.</returns>
        public static bool TrySetBit(
            TheatricalAiFocus mask,
            TheatricalAiFocus bit,
            bool on,
            out TheatricalAiFocus next)
        {
            next = mask;
            byte bitValue = (byte)bit;
            // One leaderboard bit only. All, None, and the retired Defend bit are not columns.
            if (bitValue == 0 || (bitValue & (bitValue - 1)) != 0)
                return false;
            if ((bitValue & (byte)TheatricalAiFocus.All) == 0)
                return false;

            byte bits = (byte)((byte)mask & (byte)TheatricalAiFocus.All);
            byte updated = on ? (byte)(bits | bitValue) : (byte)(bits & ~bitValue);
            if (updated == bits)
                return false;

            next = (TheatricalAiFocus)updated;
            return true;
        }

        /// <summary>
        /// True when a comms sentence is still one of the jobs left on.
        /// An idle mask refuses every sentence, so a cleared ship stays stopped.
        /// Hold, Follow, Advance, Regroup, and a comms Defend stay allowed while any job
        /// bit is still on. Mine and collect require the Mine bit. Upgrade does
        /// not keep a rock order alive.
        /// </summary>
        public static bool AllowsSpawnedOrder(TheatricalAiFocus mask, BotTaskKind task)
        {
            if (IsIdle(mask))
                return false;

            switch (task)
            {
                case BotTaskKind.Attack:
                    return Has(mask, TheatricalAiFocus.Attack);
                case BotTaskKind.Mine:
                case BotTaskKind.Collect:
                    return Has(mask, TheatricalAiFocus.Mine);
                case BotTaskKind.Deposit:
                case BotTaskKind.FundTurret:
                    return Has(mask, TheatricalAiFocus.Mine) || Has(mask, TheatricalAiFocus.Upgrade);
                case BotTaskKind.Upgrade:
                    return Has(mask, TheatricalAiFocus.Upgrade);
                case BotTaskKind.LoadTroops:
                case BotTaskKind.UnloadTroops:
                case BotTaskKind.Transport:
                    return Has(mask, TheatricalAiFocus.Capture);
                case BotTaskKind.Defend:
                    return true;
                default:
                    return true;
            }
        }
    }

    /// <summary>
    /// Client-side toggles for <see cref="TheatricalAiFocus"/>. The leaderboard
    /// flips bits. <see cref="Game.ShipInputBridge"/> copies <see cref="Current"/> onto
    /// <see cref="ShipInput.TheatricalFocus"/> while idle autopilot is on.
    /// The server never reads this static — it reads the command byte.
    /// Lasts for one game. Every join starts at <see cref="TheatricalAiFocus.All"/>, so a
    /// job turned off in the last match is on again. Nothing is saved to the device.
    /// A mask of zero is idle.
    /// </summary>
    public static class TheatricalAiFocusState
    {
        /// <summary>
        /// <see cref="ClientTeamFlowState.PlaySessionGeneration"/> this mask belongs to.
        /// That number bumps on every leave and join.
        /// </summary>
        static int _seenGeneration = int.MinValue;
        static TheatricalAiFocus _current = TheatricalAiFocus.All;

        /// <summary>
        /// Bits the panel and the input bridge share. Unknown bits are stripped.
        /// Empty stays empty, which stops the hull.
        /// </summary>
        public static TheatricalAiFocus Current
        {
            get
            {
                SyncMatch();
                return _current;
            }
            set
            {
                SyncMatch();
                _current = Sanitize(value);
            }
        }

        /// <summary>True when <paramref name="bit"/> is currently on.</summary>
        public static bool IsOn(TheatricalAiFocus bit) =>
            TheatricalAiFocusRules.Has(Current, bit);

        /// <summary>
        /// Flips one job. Clearing the last job is allowed. The hull then idles.
        /// </summary>
        public static void Toggle(TheatricalAiFocus bit)
        {
            // One bit only. All / None is not a row on the panel.
            byte bitValue = (byte)bit;
            if (bitValue == 0 || (bitValue & (bitValue - 1)) != 0)
                return;

            Current = Current ^ bit;
        }

        /// <summary>Keeps the four leaderboard bits. An empty result stays idle. Defend is stripped.</summary>
        public static TheatricalAiFocus Sanitize(TheatricalAiFocus mask) =>
            (TheatricalAiFocus)((byte)mask & (byte)TheatricalAiFocus.All);

        /// <summary>
        /// Turns every job back on when the player has left or joined a game since the
        /// last look. Runs on each read and write, so neither the panel nor the input
        /// bridge can see the previous match's mask.
        /// </summary>
        static void SyncMatch()
        {
            int generation = ClientTeamFlowState.PlaySessionGeneration;
            if (generation == _seenGeneration)
                return;

            _seenGeneration = generation;
            _current = TheatricalAiFocus.All;
        }
    }
}
