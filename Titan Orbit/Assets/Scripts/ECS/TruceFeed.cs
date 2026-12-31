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

        static readonly List<Entry> s_Entries = new List<Entry>(4);

        /// <summary>Every open offer and live truce, oldest first.</summary>
        public static IReadOnlyList<Entry> Entries => s_Entries;

        /// <summary>Goes up when <see cref="Entries"/> changes.</summary>
        public static int Version { get; private set; }

        /// <summary>Forgets everything. Called when a session starts or ends.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        public static void Clear()
        {
            s_Entries.Clear();
            TeamTruces.ClearClient();
            Version++;
        }

        /// <summary>Finds the state between two teams. Phase None when nothing is going on.</summary>
        public static Entry Get(TeamId a, TeamId b)
        {
            int i = IndexOf(a, b);
            return i >= 0 ? s_Entries[i] : new Entry { A = a, B = b };
        }

        /// <summary>Applies one server message and queues the banner for it.</summary>
        public static void Receive(in TruceRpc rpc)
        {
            var a = (TeamId)rpc.TeamA;
            var b = (TeamId)rpc.TeamB;
            var phase = (TrucePhase)rpc.Phase;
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
            {
                MatchAlertFeed.Enqueue(new MatchAlert
                {
                    Kind = MatchAlertKind.Truce,
                    Team = a,
                    OtherTeam = b,
                    Amount = (int)phase,
                    PlanetId = rpc.By,
                });
            }
        }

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
