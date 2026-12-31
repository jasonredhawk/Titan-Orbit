using TitanOrbit.Core;
using Unity.Collections;
using Unity.Entities;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server: feeds <see cref="MatchEventLog"/> the facts that have no single event of their own.
    /// It opens the file when the map is ready, notes each team's first Titan, notes planets that
    /// reach level 6, and writes who holds what every five minutes.
    /// <para>
    /// [TITAN-ORBIT] Looks at the world once per second, not every tick. A Titan or a level-up that
    /// lands between two looks is still logged, at most one second late, which is plenty for balance
    /// work. World: ServerSimulation. Group: SimulationSystemGroup, after <see cref="CaptureSystem"/>
    /// so a match that was won this tick is already closed.
    /// </para>
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(CaptureSystem))]
    public partial struct MatchEventLogSystem : ISystem
    {
        /// <summary>Seconds between looks at the world.</summary>
        const double LookEverySeconds = 1d;

        /// <summary>Seconds of match clock between two "who holds what" summaries.</summary>
        const float HoldingsEverySeconds = 300f;

        /// <summary>Planet level where Titans can be sold. Matches the top of the planet ladder.</summary>
        const int TopPlanetLevel = 6;

        double _nextLook;
        float _nextHoldings;

        /// <summary>Map seed the open file belongs to. A different seed means a new match started in this world.</summary>
        int _loggedSeed;

        /// <summary>1 after <see cref="MatchEventLog.BeginMatch"/> ran for <see cref="_loggedSeed"/>.</summary>
        byte _begun;

        /// <summary>Bit per team that has already flown a Titan (bit 1 = Team A).</summary>
        int _titanTeams;

        /// <summary>Planet ids already logged at the top level.</summary>
        NativeHashSet<int> _maxedPlanets;

        /// <summary>Allocates the small id set once for the life of this world.</summary>
        public void OnCreate(ref SystemState state)
        {
            _maxedPlanets = new NativeHashSet<int>(32, Allocator.Persistent);
            state.RequireForUpdate<MapStateSingleton>();
            state.RequireForUpdate<MatchStateSingleton>();
        }

        /// <summary>Frees the id set when the server world closes.</summary>
        public void OnDestroy(ref SystemState state)
        {
            if (_maxedPlanets.IsCreated)
                _maxedPlanets.Dispose();
        }

        /// <summary>Once per second: open the file if needed, then look for the slow events.</summary>
        public void OnUpdate(ref SystemState state)
        {
            double now = SystemAPI.Time.ElapsedTime;
            if (now < _nextLook)
                return;
            _nextLook = now + LookEverySeconds;

            // --- Wait for a finished map ---
            var map = SystemAPI.GetSingleton<MapStateSingleton>();
            if (!map.LoadingComplete)
                return;

            var match = SystemAPI.GetSingleton<MatchStateSingleton>();
            if (_begun == 0 || _loggedSeed != map.BlueprintSeed)
            {
                int planetCount = 0;
                foreach (var _ in SystemAPI.Query<RefRO<PlanetState>>().WithAll<PlanetTag>())
                    planetCount++;

                _begun = 1;
                _loggedSeed = map.BlueprintSeed;
                _titanTeams = 0;
                _nextHoldings = match.MatchTimer + HoldingsEverySeconds;
                _maxedPlanets.Clear();
                MatchEventLog.BeginMatch(map.TeamCount, planetCount, map.MapWidth, map.BlueprintSeed);
            }

            if (match.WinningTeam != TeamId.None)
                return;

            // --- First Titan per team ---
            foreach (var (ship, mega) in SystemAPI
                         .Query<RefRO<ShipState>, RefRO<MegaShipState>>()
                         .WithAll<ShipTag>())
            {
                if (!mega.ValueRO.IsMega || ship.ValueRO.Team == TeamId.None)
                    continue;
                int bit = TeamElimination.Bit(ship.ValueRO.Team);
                if ((_titanTeams & bit) != 0)
                    continue;
                _titanTeams |= bit;
                MatchEventLog.FirstTitan(match.MatchTimer, ship.ValueRO.Team);
            }

            // --- Planets that reached the top level, and the running totals ---
            bool writeHoldings = match.MatchTimer >= _nextHoldings;
            var planets = new NativeArray<int>(8, Allocator.Temp);
            var troops = new NativeArray<int>(8, Allocator.Temp);
            foreach (var planet in SystemAPI.Query<RefRO<PlanetState>>().WithAll<PlanetTag>())
            {
                int team = (int)planet.ValueRO.Ownership;
                if (team > 0 && team < planets.Length)
                {
                    planets[team] += 1;
                    troops[team] += planet.ValueRO.Population;
                }

                if (planet.ValueRO.PlanetLevel >= TopPlanetLevel && _maxedPlanets.Add(planet.ValueRO.PlanetId))
                {
                    MatchEventLog.PlanetMaxLevel(
                        match.MatchTimer, planet.ValueRO.Ownership,
                        planet.ValueRO.PlanetId, planet.ValueRO.PlanetLevel);
                }
            }

            if (writeHoldings)
            {
                _nextHoldings = match.MatchTimer + HoldingsEverySeconds;
                for (int team = 1; team <= map.TeamCount && team < planets.Length; team++)
                    MatchEventLog.Holdings(match.MatchTimer, (TeamId)team, planets[team], troops[team]);
            }

            planets.Dispose();
            troops.Dispose();
        }
    }
}
