using Unity.Entities;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [ECS/DOTS] Baked map-generation parameters copied from <see cref="Data.MapGenerationSettings"/>
    /// at SubScene bake. Server map generation prefers the runtime Resources asset over this bake
    /// (<see cref="MapGenerationConfigUtility.ResolveLiveConfig"/>). Not ghost-replicated — joining
    /// clients rebuild asteroids from <see cref="MapLayoutRecipeSnapshot"/> on the recipe RPC.
    /// Planets still arrive as ghosts.
    /// </summary>
    public struct MapGenerationConfig : IComponentData
    {
        // --- Type members ---
        /// <summary>[TITAN-ORBIT] Deterministic seed for planet/asteroid placement RNG.</summary>
        public int Seed;

        /// <summary>Smallest allowed toroidal map width/height in world units.</summary>
        public float MinMapSize;

        /// <summary>Largest allowed toroidal map width/height in world units.</summary>
        public float MaxMapSize;

        /// <summary>Minimum teams spawned for this match (2–5).</summary>
        public int MinTeamsPerMatch;

        /// <summary>Maximum teams spawned for this match (2–5).</summary>
        public int MaxTeamsPerMatch;

        /// <summary>Hard cap on players who can join each team.</summary>
        public int MaxPlayersPerTeam;

        /// <summary>Collider/visual radius for home planet bodies.</summary>
        public float HomePlanetSize;

        /// <summary>Starting planet level for home worlds (upgrade ladder baseline).</summary>
        public int HomePlanetLevel;

        /// <summary>Distance from map center to home planet spawn ring.</summary>
        public float HomePlanetDistance;

        /// <summary>Minimum angular separation between two home planets on the spawn ring.</summary>
        public float MinHomePlanetPairSeparation;

        /// <summary>Exclusion radius around each home planet where neutrals cannot spawn.</summary>
        public float ClearanceRadiusAroundHomePlanet;

        /// <summary>Lower bound on neutral planet count for rolled map size.</summary>
        public int MinNeutralPlanets;

        /// <summary>Upper bound on neutral planet count for rolled map size.</summary>
        public int MaxNeutralPlanets;

        /// <summary>
        /// How many non-home planets each team starts owning (0 = all stay neutral).
        /// Applied round-robin after spawn (one claim per tick) so sticky connections rebuild
        /// between captures. Each pick is lowest level, then smallest size, and never above
        /// home-planet level. Capped/evened against eligible neutrals.
        /// </summary>
        public int StartingOwnedNeutralPlanetsPerTeam;

        /// <summary>
        /// Per starting owned neutral: randomly place 0..N defense turrets at random levels 1..N
        /// (0 = seed none). Also capped by planet slot count / max turret level. Home worlds
        /// ignore this and start every pad at <see cref="HomePlanetLevel"/> turret level.
        /// </summary>
        public int StartingRandomDefenseTurretsMax;

        /// <summary>Smallest neutral planet body radius.</summary>
        public float MinPlanetSize;

        /// <summary>Largest neutral planet body radius.</summary>
        public float MaxPlanetSize;

        /// <summary>1 = roll random starting level per neutral; 0 = use fixed level.</summary>
        public byte RandomizeNeutralStartingLevel;

        /// <summary>Minimum neutral starting level when randomization is enabled.</summary>
        public int MinNeutralStartingLevel;

        /// <summary>Maximum neutral starting level when randomization is enabled.</summary>
        public int MaxNeutralStartingLevel;

        /// <summary>
        /// Extra gap between planet orbit/moon discs, and extra inset from the map edge
        /// so rings and gem moons stay fully inside the canonical rectangle.
        /// </summary>
        public float PlanetRingPlacementMargin;

        /// <summary>Target asteroid count when map size is at minimum (lerped toward max with map size).</summary>
        public int AsteroidsAtMinMapSize;

        /// <summary>Target asteroid count when map size is at maximum (lerped by map size).</summary>
        public int AsteroidsAtMaxMapSize;

        /// <summary>Minimum clusters per asteroid field group.</summary>
        public int MinAsteroidClusters;

        /// <summary>Maximum clusters per asteroid field group.</summary>
        public int MaxAsteroidClusters;

        /// <summary>Smallest gem value per mineable asteroid.</summary>
        public float MinAsteroidGemValue;

        /// <summary>Largest gem value per mineable asteroid.</summary>
        public float MaxAsteroidGemValue;

        /// <summary>Minimum distance between asteroid cluster centers.</summary>
        public float MinAsteroidSpacing;
    }

    /// <summary>
    /// [TITAN-ORBIT] Server-only copy of the config and asteroid tuning that actually placed this
    /// match. The baked <see cref="MapGenerationConfig"/> singleton can lag
    /// <c>Resources/MapGenerationSettings.asset</c> — generation reads the asset, and the recipe
    /// used to send the bake, so clients rebuilt a different asteroid field while planet ghosts
    /// stayed on the server layout.
    /// </summary>
    public struct MapLayoutRecipeSnapshot : IComponentData
    {
        /// <summary>Config passed to <see cref="MapGenerationLogic"/> for this match. Seed is the rolled match seed.</summary>
        public MapGenerationConfig Config;

        /// <summary>See <see cref="MapGenerationLogic.AsteroidBodyTuning.MinSize"/>.</summary>
        public float AsteroidMinSize;

        /// <summary>See <see cref="MapGenerationLogic.AsteroidBodyTuning.MaxSize"/>.</summary>
        public float AsteroidMaxSize;

        /// <summary>See <see cref="MapGenerationLogic.AsteroidBodyTuning.SizeSmallBias"/>.</summary>
        public float AsteroidSizeSmallBias;

        /// <summary>See <see cref="MapGenerationLogic.AsteroidBodyTuning.HealthPerSize"/>.</summary>
        public float AsteroidHealthPerSize;

        /// <summary>See <see cref="MapGenerationLogic.AsteroidBodyTuning.GemsPerSize"/>.</summary>
        public float AsteroidGemsPerSize;

        /// <summary>See <see cref="MapGenerationLogic.AsteroidBodyTuning.VisualScaleAtMinSize"/>.</summary>
        public float AsteroidVisualScaleAtMinSize;

        /// <summary>See <see cref="MapGenerationLogic.AsteroidBodyTuning.VisualScaleAtMaxSize"/>.</summary>
        public float AsteroidVisualScaleAtMaxSize;

        /// <summary>Tuning struct the client must pass to <see cref="MapLayoutBlueprint.Build"/>.</summary>
        public MapGenerationLogic.AsteroidBodyTuning ToAsteroidBody()
        {
            return new MapGenerationLogic.AsteroidBodyTuning
            {
                MinSize = AsteroidMinSize,
                MaxSize = AsteroidMaxSize,
                SizeSmallBias = AsteroidSizeSmallBias,
                HealthPerSize = AsteroidHealthPerSize,
                GemsPerSize = AsteroidGemsPerSize,
                VisualScaleAtMinSize = AsteroidVisualScaleAtMinSize,
                VisualScaleAtMaxSize = AsteroidVisualScaleAtMaxSize,
            };
        }
    }
}
