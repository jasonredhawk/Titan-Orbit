using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Simulation;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>What kind of news a <see cref="MatchAlert"/> carries.</summary>
    public enum MatchAlertKind : byte
    {
        /// <summary>A planet lost a link and dropped to its smaller troop limit. Shown as "-27" over the planet.</summary>
        LinkTroopsLost = 1,

        /// <summary>Enemies are hitting one of our planets, its moon or its turrets.</summary>
        PlanetAttacked = 2,

        /// <summary>A team lost its capital and is out of the match.</summary>
        TeamOut = 3,

        /// <summary>A new link or triangle appeared. Played as notes, one per planet.</summary>
        PlanetsLinked = 4,

        /// <summary>
        /// Truce news. <see cref="MatchAlert.Team"/> and <see cref="MatchAlert.OtherTeam"/> are the
        /// pair, Amount is the <see cref="TrucePhase"/>, PlanetId is the team that acted.
        /// </summary>
        Truce = 5,

        /// <summary>
        /// News about a truce between the local player and one other player. PlanetId is that player's
        /// network id, Amount the <see cref="TrucePhase"/>, and PlanetIdB who acted: 0 nobody, 1 the
        /// local player, 2 the other one.
        /// </summary>
        PlayerTruce = 6,
    }

    /// <summary>One piece of match news waiting to be shown and heard.</summary>
    public struct MatchAlert
    {
        /// <summary>What happened.</summary>
        public MatchAlertKind Kind;

        /// <summary>Planet it happened to. First corner for <see cref="MatchAlertKind.PlanetsLinked"/>. 0 = none.</summary>
        public int PlanetId;

        /// <summary>Second linked planet, or 0.</summary>
        public int PlanetIdB;

        /// <summary>Third corner of a triangle. 0 when only two planets were linked.</summary>
        public int PlanetIdC;

        /// <summary>Team the news is about: the owner, the fallen team, or the team that linked.</summary>
        public TeamId Team;

        /// <summary>Team that took the capital. Only for <see cref="MatchAlertKind.TeamOut"/>.</summary>
        public TeamId OtherTeam;

        /// <summary>Troops lost, or planets that turned neutral. 0 when the kind has no number.</summary>
        public int Amount;

        /// <summary>True when the planet is a standing capital. Capitals get the siren, others only flash.</summary>
        public bool IsCapital;
    }

    /// <summary>
    /// Client-side inbox for match news. Network systems put alerts in; <c>MatchAlertPresenter</c>
    /// takes them out once per frame and turns them into a banner, a floating number or a sound.
    /// <para>
    /// [STANDARD] A queue between the two keeps the simulation code free of UI and audio, and keeps the
    /// UI free of network code. It is bounded, so a hidden browser tab cannot pile up old news.
    /// </para>
    /// <para>
    /// It also remembers which planets are under attack right now, because the minimap needs to ask that
    /// question every time it draws a planet. Cleared with the other client caches when a session starts.
    /// </para>
    /// </summary>
    public static class MatchAlertFeed
    {
        /// <summary>Old news is dropped past this many waiting alerts.</summary>
        const int MaxWaiting = 24;

        /// <summary>
        /// Seconds a planet keeps flashing after the last attack message. A little longer than the
        /// server's repeat time, so a steady attack flashes without gaps.
        /// </summary>
        const float FlashHoldSeconds = 4.5f;

        static readonly Queue<MatchAlert> s_Waiting = new Queue<MatchAlert>(MaxWaiting);
        static readonly Dictionary<int, float> s_AttackedUntil = new Dictionary<int, float>(8);

        /// <summary>Triangles and links from the previous client graph, used to spot new ones.</summary>
        static readonly HashSet<long> s_KnownLinks = new HashSet<long>();
        static readonly HashSet<long> s_KnownTriangles = new HashSet<long>();
        static bool s_HaveLinkBaseline;

        /// <summary>Forgets everything. Called when a session starts or ends.</summary>
        public static void Clear()
        {
            s_Waiting.Clear();
            s_AttackedUntil.Clear();
            s_KnownLinks.Clear();
            s_KnownTriangles.Clear();
            s_HaveLinkBaseline = false;
        }

        /// <summary>Adds one alert. Drops the oldest when the queue is full.</summary>
        public static void Enqueue(in MatchAlert alert)
        {
            if (s_Waiting.Count >= MaxWaiting)
                s_Waiting.Dequeue();
            s_Waiting.Enqueue(alert);

            if (alert.Kind == MatchAlertKind.PlanetAttacked && alert.PlanetId != 0)
                s_AttackedUntil[alert.PlanetId] = Time.unscaledTime + FlashHoldSeconds;
        }

        /// <summary>Takes the oldest waiting alert. False when there is no news.</summary>
        public static bool TryDequeue(out MatchAlert alert)
        {
            if (s_Waiting.Count == 0)
            {
                alert = default;
                return false;
            }

            alert = s_Waiting.Dequeue();
            return true;
        }

        /// <summary>True while a planet of ours was attacked in the last few seconds.</summary>
        public static bool IsUnderAttack(int planetId) =>
            s_AttackedUntil.Count > 0 &&
            s_AttackedUntil.TryGetValue(planetId, out float until) &&
            Time.unscaledTime < until;

        /// <summary>
        /// Compares the freshly built client graph with the last one and reports what is new. Called by
        /// <see cref="PlanetConnectionGraphClientSystem"/> right after it publishes a graph.
        /// <para>
        /// [TITAN-ORBIT] At most one alert per team per rebuild, and a triangle beats a plain link. One
        /// capture can create three links and two triangles at once, and playing all of them together
        /// would be noise instead of a chord.
        /// </para>
        /// </summary>
        public static void NoteClientGraph(
            IReadOnlyList<PlanetConnectionGraphLogic.Edge> edges,
            IReadOnlyList<PlanetConnectionGraphLogic.Triangle> triangles)
        {
            // --- First graph after joining: remember it quietly ---
            bool quiet = !s_HaveLinkBaseline;
            s_HaveLinkBaseline = true;

            for (int team = (int)TeamId.TeamA; team <= (int)TeamId.TeamE && !quiet; team++)
            {
                // --- Strongest new triangle for this team ---
                int best = -1;
                for (int i = 0; i < triangles.Count; i++)
                {
                    var t = triangles[i];
                    if ((int)t.Team != team || s_KnownTriangles.Contains(TriangleKey(t)))
                        continue;
                    if (best < 0 || t.AverageLevel > triangles[best].AverageLevel)
                        best = i;
                }

                if (best >= 0)
                {
                    var t = triangles[best];
                    Enqueue(new MatchAlert
                    {
                        Kind = MatchAlertKind.PlanetsLinked,
                        Team = t.Team,
                        PlanetId = t.PlanetIdA,
                        PlanetIdB = t.PlanetIdB,
                        PlanetIdC = t.PlanetIdC,
                    });
                    continue;
                }

                // --- No triangle: the first new link, if any ---
                for (int i = 0; i < edges.Count; i++)
                {
                    var e = edges[i];
                    if ((int)e.Team != team || s_KnownLinks.Contains(LinkKey(e)))
                        continue;
                    Enqueue(new MatchAlert
                    {
                        Kind = MatchAlertKind.PlanetsLinked,
                        Team = e.Team,
                        PlanetId = e.PlanetIdA,
                        PlanetIdB = e.PlanetIdB,
                    });
                    break;
                }
            }

            // --- Remember this graph for next time ---
            s_KnownLinks.Clear();
            for (int i = 0; i < edges.Count; i++)
                s_KnownLinks.Add(LinkKey(edges[i]));
            s_KnownTriangles.Clear();
            for (int i = 0; i < triangles.Count; i++)
                s_KnownTriangles.Add(TriangleKey(triangles[i]));
        }

        /// <summary>Same number for A–B and B–A, different per owning team.</summary>
        static long LinkKey(in PlanetConnectionGraphLogic.Edge e)
        {
            int low = Mathf.Min(e.PlanetIdA, e.PlanetIdB);
            int high = Mathf.Max(e.PlanetIdA, e.PlanetIdB);
            return ((long)e.Team << 48) | ((long)(low & 0xFFFF) << 16) | (long)(high & 0xFFFF);
        }

        /// <summary>Same number whatever order the corners are listed in, different per owning team.</summary>
        static long TriangleKey(in PlanetConnectionGraphLogic.Triangle t)
        {
            int low = Mathf.Min(t.PlanetIdA, Mathf.Min(t.PlanetIdB, t.PlanetIdC));
            int high = Mathf.Max(t.PlanetIdA, Mathf.Max(t.PlanetIdB, t.PlanetIdC));
            int mid = t.PlanetIdA + t.PlanetIdB + t.PlanetIdC - low - high;
            return ((long)t.Team << 48) | ((long)(low & 0xFFFF) << 32) |
                   ((long)(mid & 0xFFFF) << 16) | (long)(high & 0xFFFF);
        }
    }
}
