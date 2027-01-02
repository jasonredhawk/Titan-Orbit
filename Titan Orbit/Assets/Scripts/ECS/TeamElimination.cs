using TitanOrbit.Core;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// The one rule that ends a team: lose your capital and you are out.
    /// <para>
    /// A <b>capital</b> is the home world a team starts with. Map generation stamps it with a planet
    /// id equal to the team number (Team A starts on planet 1), and that id never changes. So a planet
    /// is somebody's living capital only while its owner still matches its id. Once captured it is a
    /// regular planet, and losing it again knocks nobody out.
    /// </para>
    /// <para>
    /// [TITAN-ORBIT] Plain math with no ECS queries, so the server, the minimap and the planet labels
    /// all ask the same question the same way. The server keeps the list of fallen teams in
    /// <see cref="TeamStateSingleton.EliminatedTeamsMask"/>; clients do not need it, because a capital
    /// with the wrong owner tells them the same thing.
    /// </para>
    /// </summary>
    public static class TeamElimination
    {
        /// <summary>Bit for one team in <see cref="TeamStateSingleton.EliminatedTeamsMask"/>. Neutral has no bit.</summary>
        public static int Bit(TeamId team) => team == TeamId.None ? 0 : 1 << (int)team;

        /// <summary>True when <paramref name="team"/> has already lost its capital.</summary>
        public static bool IsOut(int eliminatedMask, TeamId team) => (eliminatedMask & Bit(team)) != 0;

        /// <summary>
        /// Team that started the match on this planet, or None for every ordinary world.
        /// Stays the same after a capture.
        /// </summary>
        public static TeamId CapitalOf(in PlanetState planet)
        {
            // Neutral ids start at 100, so a small id on a home world is always a team number.
            if (!planet.IsHomePlanet || planet.PlanetId < (int)TeamId.TeamA || planet.PlanetId > (int)TeamId.TeamE)
                return TeamId.None;
            return (TeamId)planet.PlanetId;
        }

        /// <summary>
        /// True while this world still wears its crown: it is a capital, and the team that started
        /// on it still owns it.
        /// </summary>
        public static bool IsStandingCapital(in PlanetState planet)
        {
            TeamId original = CapitalOf(planet);
            return original != TeamId.None && planet.Ownership == original;
        }

        /// <summary>
        /// Same question for code that only has the loose values, such as a minimap icon.
        /// </summary>
        public static bool IsStandingCapital(int planetId, bool isHomePlanet, TeamId owner)
        {
            return IsStandingCapital(new PlanetState
            {
                PlanetId = planetId,
                IsHomePlanet = isHomePlanet,
                Ownership = owner,
            });
        }
    }
}
