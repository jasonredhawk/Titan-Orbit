using System.Collections.Generic;
using TitanOrbit.Core;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// What the local player knows about truces: every public one, and offers that involve their team.
    /// Written by <see cref="TeamTruceClientSystem"/>, read by the truce rows, the order menu and the
    /// alert banner. Client presentation only, except that it also sets the client side of
    /// <see cref="TeamTruces"/>, so the jam lock on the HUD agrees with the server.
    /// </summary>
    public static class TruceFeed
    {
        /// <summary>One pair of teams with something going on.</summary>
        public struct Entry
        {
            public TeamId A;
            public TeamId B;
            public TrucePhase Phase;

            /// <summary>Team that made the offer or ended the truce. None when no team did.</summary>
            public TeamId By;

            /// <summary>Unscaled time the offer closes or the truce ends. 0 = no countdown.</summary>
            public float Until;

            /// <summary>True when the team is one of the two.</summary>
            public bool Involves(TeamId team) => team != TeamId.None && (A == team || B == team);

            /// <summary>The team on the other side.</summary>
            public TeamId Other(TeamId team) => A == team ? B : A;
        }

        /// <summary>A truce or an open offer between the local player and one other player.</summary>
        public struct PlayerEntry
        {
            /// <summary>Network id of the other player.</summary>
            public int OtherId;
            public TrucePhase Phase;

            /// <summary>True when the local player made the offer or ended the truce.</summary>
            public bool ByMe;

            /// <summary>Unscaled time the offer closes or the truce ends. 0 = no countdown.</summary>
            public float Until;
        }

        static readonly List<PlayerEntry> s_Players = new List<PlayerEntry>(4);

        /// <summary>The local player's own truces and offers, newest first.</summary>
        public static IReadOnlyList<PlayerEntry> Players => s_Players;

        static readonly List<Entry> s_Entries = new List<Entry>(4);

        /// <summary>Every open offer and live truce, oldest first.</summary>
        public static IReadOnlyList<Entry> Entries => s_Entries;

        /// <summary>Goes up when <see cref="Entries"/> or <see cref="Players"/> changes.</summary>
        public static int Version { get; private set; }

        /// <summary>Forgets everything. Called when a session starts or ends.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        public static void Clear()
        {
            s_Entries.Clear();
            s_Players.Clear();
            TeamTruces.ClearClient();
            Version++;
        }

        /// <summary>Finds the state between two teams. Phase None when nothing is going on.</summary>
        public static Entry Get(TeamId a, TeamId b)
        {
            int i = IndexOf(a, b);
            return i >= 0 ? s_Entries[i] : new Entry { A = a, B = b };
        }

        /// <summary>
        /// The team this team has a truce with, or None. A truce that is ending still counts, because a
        /// team can have only one at a time and the next one has to wait for it.
        /// </summary>
        public static TeamId PartnerOf(TeamId team)
        {
            for (int i = 0; i < s_Entries.Count; i++)
            {
                Entry entry = s_Entries[i];
                if (entry.Involves(team) && (entry.Phase == TrucePhase.Active || entry.Phase == TrucePhase.Ending))
                    return entry.Other(team);
            }

            return TeamId.None;
        }

        /// <summary>The state between the local player and another one. Phase None when nothing is going on.</summary>
        public static PlayerEntry GetPlayer(int networkId)
        {
            for (int i = 0; i < s_Players.Count; i++)
            {
                if (s_Players[i].OtherId == networkId)
                    return s_Players[i];
            }

            return new PlayerEntry { OtherId = networkId };
        }

        /// <summary>
        /// True when that ship and the local player cannot hurt each other because of a truce. Used for
        /// the ALLY tag on nameplates. Teammates are not allies in this sense: they have your color.
        /// </summary>
        /// <param name="myTeam">Local player's team.</param>
        /// <param name="networkId">The other ship.</param>
        /// <param name="team">Its team.</param>
        /// <param name="endsAt">Unscaled time the truce ends, or 0 while nobody has ended it.</param>
        public static bool IsAlly(TeamId myTeam, int networkId, TeamId team, out float endsAt)
        {
            endsAt = 0f;
            if (myTeam == TeamId.None || team == TeamId.None || myTeam == team)
                return false;

            // --- Both kinds can run at once ---
            // Then the ship stays an ally until the longer one is over.
            bool byTeam = TeamTruces.AtPeace(myTeam, team, PlanetConnectionGraphSide.Client);
            float teamEnds = byTeam ? Get(myTeam, team).Until : 0f;
            PlayerEntry player = s_Players.Count > 0 ? GetPlayer(networkId) : default;
            bool byPlayer = player.Phase == TrucePhase.Active || player.Phase == TrucePhase.Ending;
            if (!byTeam && !byPlayer)
                return false;
            if (byTeam && byPlayer)
                endsAt = teamEnds <= 0f || player.Until <= 0f ? 0f : Mathf.Max(teamEnds, player.Until);
            else
                endsAt = byTeam ? teamEnds : player.Until;
            return true;
        }

        /// <summary>Applies news about one of the local player's own truces.</summary>
        public static void Receive(in PlayerTruceRpc rpc)
        {
            var phase = (TrucePhase)rpc.Phase;
            for (int i = s_Players.Count - 1; i >= 0; i--)
            {
                if (s_Players[i].OtherId == rpc.OtherNetworkId)
                    s_Players.RemoveAt(i);
            }

            if (phase == TrucePhase.Offered || phase == TrucePhase.Active || phase == TrucePhase.Ending)
            {
                s_Players.Insert(0, new PlayerEntry
                {
                    OtherId = rpc.OtherNetworkId,
                    Phase = phase,
                    ByMe = rpc.By == 1,
                    Until = rpc.Seconds > 0f ? Time.unscaledTime + rpc.Seconds : 0f,
                });
            }

            Version++;
            MatchAlertFeed.Enqueue(new MatchAlert
            {
                Kind = MatchAlertKind.PlayerTruce,
                PlanetId = rpc.OtherNetworkId,
                PlanetIdB = rpc.By,
                Amount = rpc.Phase,
            });
        }

        /// <summary>Applies one server message and queues the banner for it.</summary>
        public static void Receive(in TruceRpc rpc)
        {
            var a = (TeamId)rpc.TeamA;
            var b = (TeamId)rpc.TeamB;
            var phase = (TrucePhase)rpc.Phase;

            // The player's own offer was not possible. Nothing between the two teams changed.
            if (phase == TrucePhase.AlreadyAllied)
            {
                Announce(rpc);
                return;
            }

            int i = IndexOf(a, b);

            // A reminder of a truce already on the list changes nothing.
            if (rpc.Quiet != 0 && i >= 0 && s_Entries[i].Phase == phase)
                return;

            bool inForce = phase == TrucePhase.Active || phase == TrucePhase.Ending;
            TeamTruces.Set(a, b, PlanetConnectionGraphSide.Client, inForce);
            if (inForce || phase == TrucePhase.Offered)
            {
                var entry = new Entry
                {
                    A = a,
                    B = b,
                    Phase = phase,
                    By = (TeamId)rpc.By,
                    Until = rpc.Seconds > 0f ? Time.unscaledTime + rpc.Seconds : 0f,
                };
                if (i >= 0)
                    s_Entries[i] = entry;
                else
                    s_Entries.Add(entry);
            }
            else if (i >= 0)
            {
                s_Entries.RemoveAt(i);
            }

            Version++;
            if (rpc.Quiet == 0)
                Announce(rpc);
        }

        /// <summary>Queues the banner for one server message.</summary>
        static void Announce(in TruceRpc rpc) =>
            MatchAlertFeed.Enqueue(new MatchAlert
            {
                Kind = MatchAlertKind.Truce,
                Team = (TeamId)rpc.TeamA,
                OtherTeam = (TeamId)rpc.TeamB,
                Amount = rpc.Phase,
                PlanetId = rpc.By,
            });

        static int IndexOf(TeamId a, TeamId b)
        {
            for (int i = 0; i < s_Entries.Count; i++)
            {
                if (s_Entries[i].Involves(a) && s_Entries[i].Other(a) == b)
                    return i;
            }

            return -1;
        }
    }
}
