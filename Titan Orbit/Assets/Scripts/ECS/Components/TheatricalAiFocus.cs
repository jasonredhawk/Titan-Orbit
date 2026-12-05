using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Jobs a player hull may do while idle theatrical autopilot is flying it.
    /// Each value is one bit. The cinematic panel toggles bits on and off, and the
    /// brain picks among the ones that are on. <see cref="All"/> is every job.
    /// <see cref="ShipInput.TheatricalFocus"/> carries the same byte to the server.
    /// Spawned bots ignore it and keep the original program.
    /// </summary>
    [System.Flags]
    public enum TheatricalAiFocus : byte
    {
        /// <summary>No bits. The wire and a fresh brain treat this as <see cref="All"/>.</summary>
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

        /// <summary>True when <paramref name="bit"/> is set on <paramref name="mask"/>.</summary>
        public static bool Has(TheatricalAiFocus mask, TheatricalAiFocus bit) =>
            bit != 0 && (mask & bit) == bit;

        /// <summary>
        /// True when this hull may break off to shoot someone already in gun range.
        /// A zero mask is the full set, which includes attack.
        /// </summary>
        public static bool AllowsAttack(TheatricalAiFocus mask) =>
            mask == 0 || Has(mask, TheatricalAiFocus.Attack);

        /// <summary>
        /// True when the toggles match <see cref="Classic"/>. The brain then keeps
        /// its original program, including commander orders. Defend on, or any of
        /// the four classic jobs off, means the panel is narrowing the choice.
        /// </summary>
        public static bool IsClassicProgram(TheatricalAiFocus mask)
        {
            if (mask == 0)
                return true;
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
