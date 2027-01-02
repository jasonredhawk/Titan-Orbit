namespace TitanOrbit.Core
{
    /// <summary>
    /// What a comms sentence is for. The card has one button for each.
    /// <para>
    /// [TITAN-ORBIT] All and Team are only talk. Commander is the one that gives orders, so a commander
    /// can also just say something to the team. The server checks the command seat, so a changed client
    /// cannot fake a gold message.
    /// </para>
    /// </summary>
    public enum ShipCommsChannel : byte
    {
        /// <summary>Every connected client hears the sentence. Never an order.</summary>
        All = 0,

        /// <summary>
        /// Only connections whose living or dead hull shares the speaker's team. Never an order, not
        /// even from a commander.
        /// </summary>
        Team = 1,

        /// <summary>
        /// The same readers as Team, shown in gold. Order words really become orders here. Only for
        /// players who hold a command seat.
        /// </summary>
        Commander = 2,
    }

    /// <summary>
    /// Shared commander rules for the comms matrix, leaderboard Command Deck, and
    /// the server RPC check. One place so "earned command seat" cannot drift between
    /// HUD and authority.
    /// A Command Deck seat is the same person as a
    /// <see cref="TeamCommandRoleRules"/> title: most kills, most gems deposited,
    /// or most troops delivered on that team. Zero scores never win, so a fresh
    /// spawn is never a commander even if they sit first on an empty leaderboard.
    /// </summary>
    public static class TeamCommanderRules
    {
        /// <summary>
        /// How many command seats a team can fill — one per earned category
        /// (killer / miner / troops / gems given). A team can have 0–4 commanders; one
        /// player can hold more than one title.
        /// </summary>
        public const int Slots = 4;

        /// <summary>How many places at the top of the score list get the thicker path stroke.</summary>
        public const int TopScoreRanks = 3;

        /// <summary>
        /// True when this player holds at least one earned category title.
        /// [TITAN-ORBIT] Command is earned (a kill, a gem deposit, or a troop drop
        /// that currently leads the team) — not leaderboard place. A zero-score
        /// hull can still be rank 1 on an empty team; that is not a command seat.
        /// </summary>
        /// <param name="isKiller">True when this NetworkId is the team's living top killer.</param>
        /// <param name="isMiner">True when this NetworkId is the team's living top miner.</param>
        /// <param name="isTransporter">True when this NetworkId is the team's living top troop mover.</param>
        /// <param name="isQuartermaster">True when this NetworkId gave the most gems that teammates used.</param>
        public static bool HoldsCommandSeat(
            bool isKiller, bool isMiner, bool isTransporter, bool isQuartermaster)
        {
            return isKiller || isMiner || isTransporter || isQuartermaster;
        }

        /// <summary>Deposited-gem points. Each whole gem deposited adds this much match score.</summary>
        public const int PointsPerGem = 2;

        /// <summary>Delivered-troop points. Each person unloaded adds this much match score.</summary>
        public const int PointsPerPerson = 5;

        /// <summary>
        /// Gold used by the Team Commander pill, commander keyword tiles,
        /// world-chip frames, and the leaderboard Command Deck. Space-command
        /// brass, not team amber.
        /// </summary>
        public static readonly UnityEngine.Color Gold = new UnityEngine.Color(0.95f, 0.78f, 0.32f, 1f);

        /// <summary>
        /// Mint green of the Quartermaster badge, minimap dot, and gift messages. Shared so the
        /// three stay the same color. The other titles are blue, red, and yellow.
        /// </summary>
        public static readonly UnityEngine.Color QuartermasterMint = new UnityEngine.Color(0.35f, 0.95f, 0.65f, 1f);

        /// <summary>
        /// Match-score points for a gem deposit. Whole gems only; fractional leftovers score 0.
        /// </summary>
        public static int ScoreForGems(int gemsDeposited)
        {
            if (gemsDeposited <= 0)
                return 0;
            return gemsDeposited * PointsPerGem;
        }

        /// <summary>Match-score points for troops that reached a planet.</summary>
        public static int ScoreForPeople(int peopleDelivered)
        {
            if (peopleDelivered <= 0)
                return 0;
            return peopleDelivered * PointsPerPerson;
        }

        /// <summary>
        /// Half of a ship's current match score, rounded down.
        /// The killer receives this many points and the victim is left with this many.
        /// A score of 0 or 1 pays nothing and leaves the victim at 0.
        /// </summary>
        public static int HalfScore(int score)
        {
            if (score <= 0)
                return 0;
            return score / 2;
        }

        /// <summary>
        /// True when this 1-based team score rank is 1–3. Used for path-stroke
        /// thickness only — it is <b>not</b> command authority. Call
        /// <see cref="HoldsCommandSeat"/> for the Command Deck / Team Commander pill.
        /// </summary>
        /// <param name="rank">1 = highest combined score on that team.</param>
        public static bool IsCommanderRank(int rank)
        {
            return rank >= 1 && rank <= TopScoreRanks;
        }

        /// <summary>
        /// Clamps a raw RPC byte into a known channel. Unknown values become All so
        /// a future client cannot invent a fourth audience on an older server.
        /// </summary>
        /// <param name="raw">Byte from <c>ShipCommsCommand.TeamOnly</c>.</param>
        public static ShipCommsChannel Sanitize(byte raw)
        {
            if (raw == (byte)ShipCommsChannel.Team)
                return ShipCommsChannel.Team;
            if (raw == (byte)ShipCommsChannel.Commander)
                return ShipCommsChannel.Commander;
            return ShipCommsChannel.All;
        }

        /// <summary>
        /// Channel a sentence really goes out on. Commander needs a command seat. Without one it is a
        /// normal Team message. The card and the server both use this, so they agree.
        /// </summary>
        /// <param name="requested">What the player picked on the card.</param>
        /// <param name="isCommander">True when the player holds a command seat right now.</param>
        public static ShipCommsChannel ResolveChannel(ShipCommsChannel requested, bool isCommander)
        {
            ShipCommsChannel channel = Sanitize((byte)requested);
            return channel == ShipCommsChannel.Commander && !isCommander ? ShipCommsChannel.Team : channel;
        }

        /// <summary>
        /// True when the server should deliver to teammates only (Team or Commander).
        /// All is the only match-wide broadcast.
        /// </summary>
        public static bool IsTeamScoped(ShipCommsChannel channel)
        {
            return channel != ShipCommsChannel.All;
        }
    }
}
