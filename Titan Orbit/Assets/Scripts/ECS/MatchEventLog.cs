using System;
using System.Globalization;
using System.IO;
using System.Text;
using TitanOrbit.Core;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-only diary of one match, written as a small spreadsheet file. It answers the balance
    /// questions that are hard to judge by eye: how long a match lasts, when the first capital falls,
    /// whether one ship took it alone, and who won.
    /// <para>
    /// Each match gets its own file in <c>Logs/Matches/</c>, next to the <c>Assets</c> folder in the
    /// Editor and next to the build on the dedicated server. The name is the UTC start time. Every
    /// line is also printed to the console with a <c>[MatchLog]</c> prefix, so a search for that word
    /// shows the whole story of a match.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Only rare events are written (captures, eliminations, first Titans, one summary
    /// every five minutes). Nothing here runs per tick, so it costs the simulation nothing.
    /// Written by <see cref="CaptureSystem"/>, <see cref="PeopleTransportSimulationSystem"/> and
    /// <see cref="MatchEventLogSystem"/>.
    /// </para>
    /// </summary>
    public static class MatchEventLog
    {
        /// <summary>Column titles. Keep them in the same order as <see cref="Write"/>.</summary>
        const string Header = "clock,seconds,event,team,from_team,planet,planet_level,ships,top_ship_percent,detail";

        /// <summary>Full path of the open match file. Null when no match is running or the disk refused.</summary>
        static string s_Path;

        /// <summary>True between <see cref="BeginMatch"/> and the next one. Stops lines from a map that never finished loading.</summary>
        static bool s_Open;

        /// <summary>
        /// Starts a new file once the map is fully built. Called by <see cref="MatchEventLogSystem"/>.
        /// </summary>
        /// <param name="teams">Teams playing on this map.</param>
        /// <param name="planets">All planets on the map, homes included.</param>
        /// <param name="mapSize">Side length of the square map in world units.</param>
        /// <param name="seed">Map seed, so a strange match can be rolled again.</param>
        public static void BeginMatch(int teams, int planets, float mapSize, int seed)
        {
            s_Open = true;
            s_Path = null;

            // --- Open the file (best effort) ---
            // [STANDARD] A read-only disk must never stop a match, so any failure falls back to
            // console lines only.
            try
            {
                string root = Path.GetDirectoryName(Application.dataPath);
                if (!string.IsNullOrEmpty(root))
                {
                    string folder = Path.Combine(root, "Logs", "Matches");
                    Directory.CreateDirectory(folder);
                    string stamp = DateTime.UtcNow.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture);
                    s_Path = Path.Combine(folder, "match_" + stamp + ".csv");
                    File.WriteAllText(s_Path, Header + "\n");
                }
            }
            catch (Exception ex)
            {
                s_Path = null;
                Debug.LogWarning("[MatchLog] No match file, console only: " + ex.Message);
            }

            Write(0f, "match_start", TeamId.None, TeamId.None, 0, 0, 0, 0,
                teams + " teams; " + planets + " planets; map " + mapSize.ToString("0", CultureInfo.InvariantCulture) +
                "; seed " + seed);
        }

        /// <summary>One planet changed hands through a troop landing.</summary>
        /// <param name="clock">Match time in seconds.</param>
        /// <param name="ships">How many of the capturing team's ships landed troops in this siege.</param>
        /// <param name="topShipShare">0–1 share of those troops that came from the busiest ship. 1 means one ship did it alone.</param>
        /// <param name="wasCapital">True when this was the original home of <paramref name="from"/>.</param>
        public static void PlanetCaptured(
            float clock, int planetId, int level, TeamId from, TeamId to,
            int ships, float topShipShare, bool wasCapital)
        {
            Write(clock, wasCapital ? "capital_captured" : "planet_captured", to, from, planetId, level,
                ships, Mathf.RoundToInt(Mathf.Clamp01(topShipShare) * 100f),
                wasCapital && ships <= 1 ? "taken by one ship alone" : string.Empty);
        }

        /// <summary>A team lost its capital and is out. <paramref name="released"/> planets turned neutral.</summary>
        public static void TeamOut(float clock, TeamId team, int released) =>
            Write(clock, "team_out", team, TeamId.None, 0, 0, 0, 0, released + " planets turned neutral");

        /// <summary>First Titan a team has flown this match. Tells us whether Titans arrive at 25 to 30 minutes.</summary>
        public static void FirstTitan(float clock, TeamId team) =>
            Write(clock, "first_titan", team, TeamId.None, 0, 0, 0, 0, string.Empty);

        /// <summary>A planet reached the top level, the first half of unlocking its Titans.</summary>
        public static void PlanetMaxLevel(float clock, TeamId owner, int planetId, int level) =>
            Write(clock, "planet_max_level", owner, TeamId.None, planetId, level, 0, 0, string.Empty);

        /// <summary>How many planets one team holds right now. Written every five minutes to show who is ahead.</summary>
        public static void Holdings(float clock, TeamId team, int planets, int troops) =>
            Write(clock, "holding", team, TeamId.None, 0, 0, 0, 0, planets + " planets; " + troops + " troops");

        /// <summary>The match is over. Closes this file's story; the next map opens a new file.</summary>
        public static void MatchWon(float clock, TeamId team)
        {
            Write(clock, "match_won", team, TeamId.None, 0, 0, 0, 0, string.Empty);
            s_Open = false;
        }

        /// <summary>Formats one row, prints it, and appends it to the file when there is one.</summary>
        static void Write(
            float clock, string kind, TeamId team, TeamId from, int planetId, int level,
            int ships, int topPercent, string detail)
        {
            if (!s_Open)
                return;

            int whole = Mathf.Max(0, Mathf.FloorToInt(clock));
            var row = new StringBuilder(96);
            row.Append(whole / 60).Append(':').Append((whole % 60).ToString("00", CultureInfo.InvariantCulture));
            row.Append(',').Append(whole);
            row.Append(',').Append(kind);
            row.Append(',').Append(team == TeamId.None ? string.Empty : team.ToString());
            row.Append(',').Append(from == TeamId.None ? string.Empty : from.ToString());
            row.Append(',').Append(planetId > 0 ? planetId.ToString(CultureInfo.InvariantCulture) : string.Empty);
            row.Append(',').Append(level > 0 ? level.ToString(CultureInfo.InvariantCulture) : string.Empty);
            row.Append(',').Append(ships > 0 ? ships.ToString(CultureInfo.InvariantCulture) : string.Empty);
            row.Append(',').Append(topPercent > 0 ? topPercent.ToString(CultureInfo.InvariantCulture) : string.Empty);
            row.Append(',').Append(detail);

            string line = row.ToString();
            Debug.Log("[MatchLog] " + line);
            if (string.IsNullOrEmpty(s_Path))
                return;

            try
            {
                File.AppendAllText(s_Path, line + "\n");
            }
            catch (Exception ex)
            {
                // One warning, then stay on console lines for the rest of this match.
                Debug.LogWarning("[MatchLog] Match file closed early: " + ex.Message);
                s_Path = null;
            }
        }
    }
}
