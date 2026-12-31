using System.Collections.Generic;
using TitanOrbit.Core;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>One step in the life of a truce. Sent as a byte in <see cref="TruceRpc"/>.</summary>
    public enum TrucePhase : byte
    {
        /// <summary>No truce between the two teams.</summary>
        None = 0,

        /// <summary><see cref="TruceRpc.TeamA"/> asked <see cref="TruceRpc.TeamB"/> for one.</summary>
        Offered = 1,

        /// <summary>Turrets hold fire and jamming is off between the two.</summary>
        Active = 2,

        /// <summary>Still in force, but it ends when the countdown does.</summary>
        Ending = 3,

        /// <summary>It just ended.</summary>
        Over = 4,

        /// <summary>The other team said no.</summary>
        Declined = 5,
    }

    /// <summary>
    /// Who has a truce with whom, for both the server and the client in this process.
    /// <para>
    /// [TITAN-ORBIT] Three teams make alliances: the two weaker ones hold the leader back. "Red Ally"
    /// used to be only words. A truce gives those words a rule. It covers turrets, jamming and AI
    /// ships. Players can still shoot each other, so trust stays a choice.
    /// </para>
    /// <para>
    /// The answer is one bit per pair of teams, so asking is nearly free. Combat asks it for every
    /// turret and ship pair. Written by <see cref="TeamTruceSystem"/> and
    /// <see cref="TeamTruceClientSystem"/>. Main thread only; no Burst code reads it.
    /// </para>
    /// </summary>
    public static class TeamTruces
    {
        /// <summary>A request waiting for <see cref="TeamTruceSystem"/>.</summary>
        public struct Request
        {
            public TeamId From;
            public TeamId To;

            /// <summary>True ends the truce. False offers one, or accepts the other team's offer.</summary>
            public bool End;
        }

        static readonly uint[] s_Masks = new uint[2];

        /// <summary>Server only: requests from chat words and buttons, handled on the next look.</summary>
        public static readonly List<Request> Requests = new List<Request>(4);

        /// <summary>Server only: enemy hits on a partner's planets since the last look, by pair bit.</summary>
        static readonly Dictionary<uint, int> s_Hits = new Dictionary<uint, int>(4);

        /// <summary>Clears everything when entering Play without a domain reload.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            ClearServer();
            ClearClient();
        }

        /// <summary>A new match starts with no truces.</summary>
        public static void ClearServer()
        {
            s_Masks[(int)PlanetConnectionGraphSide.Server] = 0u;
            Requests.Clear();
            s_Hits.Clear();
        }

        /// <summary>The player joined or left a match.</summary>
        public static void ClearClient() => s_Masks[(int)PlanetConnectionGraphSide.Client] = 0u;

        /// <summary>The bit for a pair of teams. The order of the two does not matter. 0 when invalid.</summary>
        public static uint PairBit(TeamId a, TeamId b)
        {
            int lo = Mathf.Min((int)a, (int)b);
            int hi = Mathf.Max((int)a, (int)b);
            if (lo < 1 || hi > 5 || lo == hi)
                return 0u;
            return 1u << ((lo - 1) * 5 + (hi - 1));
        }

        /// <summary>True when any truce is in force. Lets hot paths skip the rest.</summary>
        public static bool Any(PlanetConnectionGraphSide side) => s_Masks[(int)side] != 0u;

        /// <summary>True when these two teams have a truce, including its last ten seconds.</summary>
        public static bool AtPeace(TeamId a, TeamId b, PlanetConnectionGraphSide side)
        {
            uint mask = s_Masks[(int)side];
            return mask != 0u && (mask & PairBit(a, b)) != 0u;
        }

        /// <summary>Server shorthand for <see cref="AtPeace"/>.</summary>
        public static bool AtPeaceOnServer(TeamId a, TeamId b) => AtPeace(a, b, PlanetConnectionGraphSide.Server);

        /// <summary>Turns one pair on or off for a side.</summary>
        public static void Set(TeamId a, TeamId b, PlanetConnectionGraphSide side, bool on)
        {
            uint bit = PairBit(a, b);
            if (on)
                s_Masks[(int)side] |= bit;
            else
                s_Masks[(int)side] &= ~bit;
        }

        /// <summary>
        /// Server: a ship of <paramref name="attacker"/> hurt a planet, moon or turret of
        /// <paramref name="owner"/>. Costs nothing unless the two have a truce.
        /// </summary>
        public static void ReportAttack(TeamId attacker, TeamId owner, int weight = 1)
        {
            if (!AtPeaceOnServer(attacker, owner))
                return;
            uint bit = PairBit(attacker, owner);
            s_Hits.TryGetValue(bit, out int hits);
            s_Hits[bit] = hits + weight;
        }

        /// <summary>Server: takes and resets the hit count for a pair.</summary>
        public static int TakeHits(TeamId a, TeamId b)
        {
            uint bit = PairBit(a, b);
            if (!s_Hits.TryGetValue(bit, out int hits))
                return 0;
            s_Hits.Remove(bit);
            return hits;
        }
    }
}
