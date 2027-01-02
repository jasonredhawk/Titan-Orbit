using System.Collections.Generic;
using TitanOrbit.Core;
using Unity.Entities;
using Unity.NetCode;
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

        /// <summary>The two cannot hurt each other. Between teams, turrets and jamming stop too.</summary>
        Active = 2,

        /// <summary>Still in force, but it ends when the countdown does.</summary>
        Ending = 3,

        /// <summary>It just ended.</summary>
        Over = 4,

        /// <summary>The other team said no.</summary>
        Declined = 5,

        /// <summary>
        /// The offer was not made, because <see cref="TruceRpc.By"/> already has a truce with someone
        /// else and a team can have only one. <see cref="TruceRpc.TeamA"/> asked. Only the player who
        /// asked hears this.
        /// </summary>
        AlreadyAllied = 6,
    }

    /// <summary>
    /// Who has a truce with whom, for both the server and the client in this process.
    /// <para>
    /// [TITAN-ORBIT] Three teams make alliances: the two weaker ones hold the leader back. "Red Ally"
    /// used to be only words. A truce gives those words a rule. There are two kinds:
    /// <list type="bullet">
    /// <item>Between two teams: none of their ships can hurt each other, their turrets hold fire, their
    /// AI ships leave each other alone, they cannot capture each other's planets, and they can talk
    /// inside each other's triangles.</item>
    /// <item>Between two players: only those two ships cannot hurt each other. Nothing else changes, so
    /// their teammates, turrets and jamming are as dangerous as before.</item>
    /// </list>
    /// Shots pass through a partner's ship, the way they pass through a teammate.
    /// </para>
    /// <para>
    /// The answer is one bit per pair of teams, so asking is nearly free. Combat asks it for every
    /// turret and ship pair. Written by <see cref="TeamTruceSystem"/>, <see cref="PlayerTruceSystem"/>
    /// and <see cref="TeamTruceClientSystem"/>. Main thread only; no Burst code reads it.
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

            /// <summary>Network id of the commander who asked, so a refusal can go back to them.</summary>
            public int Asker;
        }

        /// <summary>A request waiting for <see cref="PlayerTruceSystem"/>.</summary>
        public struct PlayerRequest
        {
            public int From;
            public int To;

            /// <summary>True refuses or ends. False offers, or accepts the other player's offer.</summary>
            public bool End;
        }

        static readonly uint[] s_Masks = new uint[2];

        /// <summary>
        /// Server only: pairs of players with a truce. A client knows its own from <see cref="TruceFeed"/>.
        /// </summary>
        static readonly HashSet<long> s_Players = new HashSet<long>();

        /// <summary>Server only: player truce requests, handled on the next look.</summary>
        public static readonly List<PlayerRequest> PlayerRequests = new List<PlayerRequest>(4);

        /// <summary>Server only: requests from chat words and buttons, handled on the next look.</summary>
        public static readonly List<Request> Requests = new List<Request>(4);

        /// <summary>Server only: enemy hits on a partner's planets since the last look, by pair bit.</summary>
        static readonly Dictionary<uint, int> s_Hits = new Dictionary<uint, int>(4);

        /// <summary>Clears everything when entering Play without a domain reload.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            ClearServer();
            ClearServerPlayers();
            ClearClient();
        }

        /// <summary>A new match starts with no truces.</summary>
        public static void ClearServer()
        {
            s_Masks[(int)PlanetConnectionGraphSide.Server] = 0u;
            Requests.Clear();
            s_Hits.Clear();
        }

        /// <summary>A new match starts with no player truces either.</summary>
        public static void ClearServerPlayers()
        {
            s_Players.Clear();
            PlayerRequests.Clear();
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

        /// <summary>One number for a pair of players. The order of the two does not matter.</summary>
        static long PlayerKey(int a, int b) =>
            a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;

        /// <summary>Server: turns the truce between two players on or off.</summary>
        public static void SetPlayers(int a, int b, bool on)
        {
            if (on)
                s_Players.Add(PlayerKey(a, b));
            else
                s_Players.Remove(PlayerKey(a, b));
        }

        /// <summary>
        /// Server: true when these two ships may not hurt each other, because their teams or their
        /// players have a truce. Every weapon asks this right after its "same team" check. Nearly free
        /// while no truce is running.
        /// </summary>
        /// <param name="idA">Network id of one ship, or 0 for a planet's turret.</param>
        /// <param name="teamA">Its team.</param>
        /// <param name="idB">Network id of the other ship.</param>
        /// <param name="teamB">Its team.</param>
        public static bool ShipsAtPeace(int idA, TeamId teamA, int idB, TeamId teamB) =>
            AtPeaceOnServer(teamA, teamB)
            || (s_Players.Count > 0 && idA > 0 && idB > 0 && s_Players.Contains(PlayerKey(idA, idB)));

        /// <summary>
        /// <see cref="ShipsAtPeace(int, TeamId, int, TeamId)"/> for code that has the target as an
        /// entity. The id is only looked up while some truce is running.
        /// </summary>
        public static bool ShipsAtPeace(int idA, TeamId teamA, EntityManager em, Entity shipB, TeamId teamB)
        {
            if (AtPeaceOnServer(teamA, teamB))
                return true;
            return s_Players.Count > 0 && em.HasComponent<GhostOwner>(shipB)
                   && ShipsAtPeace(idA, teamA, em.GetComponentData<GhostOwner>(shipB).NetworkId, teamB);
        }

        /// <summary><see cref="ShipsAtPeace(int, TeamId, int, TeamId)"/> for two entities.</summary>
        public static bool ShipsAtPeace(EntityManager em, Entity shipA, TeamId teamA, Entity shipB, TeamId teamB)
        {
            if (AtPeaceOnServer(teamA, teamB))
                return true;
            return s_Players.Count > 0 && em.HasComponent<GhostOwner>(shipA)
                   && ShipsAtPeace(em.GetComponentData<GhostOwner>(shipA).NetworkId, teamA, em, shipB, teamB);
        }

        /// <summary>True when any team truce is in force. Lets hot paths skip the rest.</summary>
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
        public static void ReportAttack(TeamId attacker, TeamId owner)
        {
            if (!AtPeaceOnServer(attacker, owner))
                return;
            uint bit = PairBit(attacker, owner);
            s_Hits.TryGetValue(bit, out int hits);
            s_Hits[bit] = hits + 1;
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
