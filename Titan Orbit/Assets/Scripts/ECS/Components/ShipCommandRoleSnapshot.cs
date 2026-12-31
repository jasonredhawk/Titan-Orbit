using TitanOrbit.Core;
using Unity.Entities;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Per-world, local-only snapshot of each team's living top killer / miner / transporter.
    /// Not ghosted — server and client each rebuild from ghosted <see cref="ShipMatchStats"/>
    /// so predicted gun damage and authoritative gems stay on the same winners without
    /// extra replicated fields.
    /// <para>
    /// Written once per sim tick by <c>ShipCommandRoleRefreshSystem</c> (OrderFirst in
    /// SimulationSystemGroup). Combat, mining, people transport, and asteroid destroy
    /// read this instead of scanning every ship again.
    /// </para>
    /// Dead hulls never hold a title (same as nameplate badges). A zero score never wins.
    /// </summary>
    public struct ShipCommandRoleSnapshot : IComponentData
    {
        public int KillerA;
        public int KillerB;
        public int KillerC;
        public int KillerD;
        public int KillerE;

        public int MinerA;
        public int MinerB;
        public int MinerC;
        public int MinerD;
        public int MinerE;

        // Ship level of each team's top miner. The blue gem bonus grows with it.
        public int MinerLevelA;
        public int MinerLevelB;
        public int MinerLevelC;
        public int MinerLevelD;
        public int MinerLevelE;

        public int TransporterA;
        public int TransporterB;
        public int TransporterC;
        public int TransporterD;
        public int TransporterE;

        public int QuartermasterA;
        public int QuartermasterB;
        public int QuartermasterC;
        public int QuartermasterD;
        public int QuartermasterE;

        /// <summary>True when <paramref name="networkId"/> is that team's living top killer.</summary>
        public bool IsKiller(TeamId team, int networkId) =>
            networkId > 0 && GetKiller(team) == networkId;

        /// <summary>True when <paramref name="networkId"/> is that team's living top miner.</summary>
        public bool IsMiner(TeamId team, int networkId) =>
            networkId > 0 && GetMiner(team) == networkId;

        /// <summary>True when <paramref name="networkId"/> is that team's living top troop mover.</summary>
        public bool IsTransporter(TeamId team, int networkId) =>
            networkId > 0 && GetTransporter(team) == networkId;

        /// <summary>
        /// True when <paramref name="networkId"/> is the living teammate whose gifts were used most.
        /// </summary>
        public bool IsQuartermaster(TeamId team, int networkId) =>
            networkId > 0 && GetQuartermaster(team) == networkId;

        /// <summary>
        /// True when this owner holds at least one living title on <paramref name="team"/>.
        /// Same rule as the Command Deck and the Team Commander pill.
        /// </summary>
        public bool HoldsCommandSeat(TeamId team, int networkId) =>
            TeamCommanderRules.HoldsCommandSeat(
                IsKiller(team, networkId),
                IsMiner(team, networkId),
                IsTransporter(team, networkId),
                IsQuartermaster(team, networkId));

        /// <summary>
        /// How many of the four command seats this player holds right now, 0 to 4. Each seat may
        /// keep one team order running, so this is also how many orders they can have at once.
        /// </summary>
        public int SeatsHeld(TeamId team, int networkId) =>
            (IsKiller(team, networkId) ? 1 : 0)
            + (IsMiner(team, networkId) ? 1 : 0)
            + (IsTransporter(team, networkId) ? 1 : 0)
            + (IsQuartermaster(team, networkId) ? 1 : 0);

        /// <summary>True when this team has any living killer, miner, troop, or Quartermaster title.</summary>
        public bool TeamHasCommandSeat(TeamId team) =>
            GetKiller(team) != 0 || GetMiner(team) != 0 || GetTransporter(team) != 0
            || GetQuartermaster(team) != 0;

        /// <summary>Winner NetworkId for kills, or 0.</summary>
        public int GetKiller(TeamId team) => Read(team, KillerA, KillerB, KillerC, KillerD, KillerE);

        /// <summary>Winner NetworkId for deposited gems, or 0.</summary>
        public int GetMiner(TeamId team) => Read(team, MinerA, MinerB, MinerC, MinerD, MinerE);

        /// <summary>
        /// Ship level of that team's top miner (1–6, or 7 for a Titan), or 0 when nobody holds
        /// the title. Mining chips and destroy bursts both read this, so they pay the same percent.
        /// </summary>
        public int GetMinerLevel(TeamId team) =>
            Read(team, MinerLevelA, MinerLevelB, MinerLevelC, MinerLevelD, MinerLevelE);

        /// <summary>Winner NetworkId for delivered troops, or 0.</summary>
        public int GetTransporter(TeamId team) =>
            Read(team, TransporterA, TransporterB, TransporterC, TransporterD, TransporterE);

        /// <summary>Winner NetworkId for gems given and then used, or 0.</summary>
        public int GetQuartermaster(TeamId team) =>
            Read(team, QuartermasterA, QuartermasterB, QuartermasterC, QuartermasterD, QuartermasterE);

        /// <summary>
        /// Writes one team's four winners, plus the top miner's ship level. Team None is ignored.
        /// </summary>
        public void Set(
            TeamId team, int killerId, int minerId, int minerShipLevel, int transporterId, int quartermasterId)
        {
            switch (team)
            {
                case TeamId.TeamA:
                    KillerA = killerId;
                    MinerA = minerId;
                    MinerLevelA = minerShipLevel;
                    TransporterA = transporterId;
                    QuartermasterA = quartermasterId;
                    break;
                case TeamId.TeamB:
                    KillerB = killerId;
                    MinerB = minerId;
                    MinerLevelB = minerShipLevel;
                    TransporterB = transporterId;
                    QuartermasterB = quartermasterId;
                    break;
                case TeamId.TeamC:
                    KillerC = killerId;
                    MinerC = minerId;
                    MinerLevelC = minerShipLevel;
                    TransporterC = transporterId;
                    QuartermasterC = quartermasterId;
                    break;
                case TeamId.TeamD:
                    KillerD = killerId;
                    MinerD = minerId;
                    MinerLevelD = minerShipLevel;
                    TransporterD = transporterId;
                    QuartermasterD = quartermasterId;
                    break;
                case TeamId.TeamE:
                    KillerE = killerId;
                    MinerE = minerId;
                    MinerLevelE = minerShipLevel;
                    TransporterE = transporterId;
                    QuartermasterE = quartermasterId;
                    break;
            }
        }

        /// <summary>Clears every slot before a rebuild so a departed team cannot keep a stale title.</summary>
        public void Clear()
        {
            KillerA = KillerB = KillerC = KillerD = KillerE = 0;
            MinerA = MinerB = MinerC = MinerD = MinerE = 0;
            MinerLevelA = MinerLevelB = MinerLevelC = MinerLevelD = MinerLevelE = 0;
            TransporterA = TransporterB = TransporterC = TransporterD = TransporterE = 0;
            QuartermasterA = QuartermasterB = QuartermasterC = QuartermasterD = QuartermasterE = 0;
        }

        static int Read(TeamId team, int a, int b, int c, int d, int e)
        {
            switch (team)
            {
                case TeamId.TeamA: return a;
                case TeamId.TeamB: return b;
                case TeamId.TeamC: return c;
                case TeamId.TeamD: return d;
                case TeamId.TeamE: return e;
                default: return 0;
            }
        }
    }
}
