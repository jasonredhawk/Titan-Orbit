using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Jobs a hull may do while a brain is flying it.
    /// Each value is one bit. The leaderboard grid toggles bits on and off, and the
    /// brain picks among the ones that are on. <see cref="All"/> is every job.
    /// <see cref="ShipInput.TheatricalFocus"/> still carries a byte for the local hull.
    /// A commander can also pin a mask on <see cref="BotShipAim.Focus"/>. Bit 7 of that
    /// byte means the mask was set on purpose, so an empty mask stays empty instead of
    /// turning back into every job. Spawned bots stay on <see cref="TheatricalAiFocusRules.Classic"/>
    /// until a commander writes that pin.
    /// </summary>
    [System.Flags]
    public enum TheatricalAiFocus : byte
    {
        /// <summary>
        /// No job bits. A missing byte is still treated as every job. An explicit pin
        /// (bit 7 on <see cref="BotShipAim.Focus"/>) can store this for real, and the
        /// brain then waits at home.
        /// </summary>
        None = 0,
        /// <summary>Fight a ship in gun range. Alone, also hunt across the torus.</summary>
        Attack = 1 << 0,
        /// <summary>Mine rocks and bank the gems. Does not leave to capture.</summary>
        Mine = 1 << 1,
        /// <summary>Load and drop troops on a world this team can take.</summary>
        Capture = 1 << 2,
        /// <summary>Hold a friendly world, and prefer one an enemy is already near.</summary>
        Defend = 1 << 3,
        /// <summary>Haul gems to the home moon and buy the next hull that moon sells.</summary>
        Upgrade = 1 << 4,
        /// <summary>Every toggle on. The brain chooses among all five.</summary>
        All = Attack | Mine | Capture | Defend | Upgrade,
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

        /// <summary>
        /// Bit 7 on a focus byte. The low five bits are the jobs. This flag is how an
        /// empty mask stays empty — without it, a zero byte still means "not set".
        /// It is not one of the job bits in <see cref="TheatricalAiFocus.All"/>.
        /// </summary>
        public const byte ExplicitFlag = 128;

        /// <summary>True when <paramref name="bit"/> is set on <paramref name="mask"/>.</summary>
        public static bool Has(TheatricalAiFocus mask, TheatricalAiFocus bit) =>
            bit != 0 && (mask & bit) == bit;

        /// <summary>
        /// Packs a program the brain will obey, including every job off.
        /// The high bit marks it as a real choice rather than an unset byte.
        /// </summary>
        public static byte ToWire(TheatricalAiFocus mask) =>
            (byte)(ExplicitFlag | ((byte)mask & (byte)TheatricalAiFocus.All));

        /// <summary>
        /// True when <paramref name="raw"/> was written by the grid. <paramref name="mask"/>
        /// may be <see cref="TheatricalAiFocus.None"/>. A byte without the flag is unset.
        /// </summary>
        public static bool TryReadExplicit(byte raw, out TheatricalAiFocus mask)
        {
            if ((raw & ExplicitFlag) == 0)
            {
                mask = TheatricalAiFocus.None;
                return false;
            }

            mask = (TheatricalAiFocus)(raw & (byte)TheatricalAiFocus.All);
            return true;
        }

        /// <summary>
        /// True when this hull may break off to shoot someone already in gun range.
        /// An explicit empty program does not. Callers substitute Classic or All
        /// before this test when the byte was never set, so a fresh bot still fights.
        /// </summary>
        public static bool AllowsAttack(TheatricalAiFocus mask) =>
            Has(mask, TheatricalAiFocus.Attack);

        /// <summary>
        /// True when the toggles match <see cref="Classic"/>. The brain then keeps
        /// its original program, including commander orders. Defend on, or any of
        /// the four classic jobs off, means the grid is narrowing the choice.
        /// An explicit empty mask is not classic — the hull waits at home.
        /// </summary>
        public static bool IsClassicProgram(TheatricalAiFocus mask)
        {
            return (mask & TheatricalAiFocus.All) == Classic;
        }

        /// <summary>
        /// True when <paramref name="task"/> is one of the jobs still toggled on.
        /// A classic mask allows every task the original program uses.
        /// Hold and None stay allowed so a ship between jobs is not retasked every tick.
        /// </summary>
        public static bool AllowsTask(TheatricalAiFocus mask, BotTaskKind task)
        {
            if (IsClassicProgram(mask))
                return true;

            switch (task)
            {
                case BotTaskKind.Attack:
                    return Has(mask, TheatricalAiFocus.Attack);
                case BotTaskKind.Mine:
                case BotTaskKind.Collect:
                case BotTaskKind.Deposit:
                    return Has(mask, TheatricalAiFocus.Mine) || Has(mask, TheatricalAiFocus.Upgrade);
                case BotTaskKind.Upgrade:
                    return Has(mask, TheatricalAiFocus.Upgrade) || Has(mask, TheatricalAiFocus.Mine);
                case BotTaskKind.LoadTroops:
                case BotTaskKind.UnloadTroops:
                case BotTaskKind.Transport:
                    return Has(mask, TheatricalAiFocus.Capture);
                case BotTaskKind.Defend:
                    return Has(mask, TheatricalAiFocus.Defend);
                default:
                    return true;
            }
        }
    }

    /// <summary>
    /// Client-side toggles for <see cref="TheatricalAiFocus"/>. The theatrical panel
    /// flips bits. <see cref="Game.ShipInputBridge"/> copies <see cref="Current"/> onto
    /// <see cref="ShipInput.TheatricalFocus"/> while idle autopilot is on.
    /// The server never reads this static — it reads the command byte.
    /// Remembered in PlayerPrefs so the next cinematic opens on the same set.
    /// A mask of zero is stored as <see cref="TheatricalAiFocus.All"/>.
    /// </summary>
    public static class TheatricalAiFocusState
    {
        /// <summary>
        /// PlayerPrefs key. One byte. A new key so an older exclusive pick
        /// (0–5) is not read as a bit mask.
        /// </summary>
        const string PrefKey = "TitanOrbit.TheatricalAiMask";

        static bool _loaded;
        static TheatricalAiFocus _current = TheatricalAiFocus.All;

        /// <summary>
        /// Bits the panel and the input bridge share. Unknown bits are stripped.
        /// Empty becomes every job on.
        /// </summary>
        public static TheatricalAiFocus Current
        {
            get
            {
                EnsureLoaded();
                return _current;
            }
            set
            {
                TheatricalAiFocus next = Sanitize(value);
                EnsureLoaded();
                if (_current == next)
                    return;

                _current = next;
                PlayerPrefs.SetInt(PrefKey, (int)next);
                PlayerPrefs.Save();
            }
        }

        /// <summary>True when <paramref name="bit"/> is currently on.</summary>
        public static bool IsOn(TheatricalAiFocus bit) =>
            TheatricalAiFocusRules.Has(Current, bit);

        /// <summary>
        /// Flips one job. The last remaining job stays on, so the brain always
        /// has something it is allowed to choose.
        /// </summary>
        public static void Toggle(TheatricalAiFocus bit)
        {
            // One bit only. All / None is not a row on the panel.
            byte bitValue = (byte)bit;
            if (bitValue == 0 || (bitValue & (bitValue - 1)) != 0)
                return;

            TheatricalAiFocus next = Current ^ bit;
            if ((next & TheatricalAiFocus.All) == 0)
                return;

            Current = next;
        }

        /// <summary>Keeps the five known bits. An empty result is every job on.</summary>
        public static TheatricalAiFocus Sanitize(TheatricalAiFocus mask)
        {
            byte bits = (byte)((byte)mask & (byte)TheatricalAiFocus.All);
            if (bits == 0)
                return TheatricalAiFocus.All;
            return (TheatricalAiFocus)bits;
        }

        /// <summary>Reads the saved mask once. A missing key starts with every job on.</summary>
        static void EnsureLoaded()
        {
            if (_loaded)
                return;

            _loaded = true;
            int saved = PlayerPrefs.GetInt(PrefKey, (int)TheatricalAiFocus.All);
            _current = Sanitize((TheatricalAiFocus)saved);
        }
    }
}
