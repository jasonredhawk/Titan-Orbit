using TitanOrbit.Data;
using TitanOrbit.Simulation;
using Unity.Entities;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Converts editor <see cref="MapGenerationSettings"/> ScriptableObject into ECS
    /// <see cref="MapGenerationConfig"/> for server map generation. Used by scene bake,
    /// <see cref="MapGenerationSettingsCache"/> runtime loader, and <see cref="MapGenerationSystem"/>.
    /// </summary>
    public static class MapGenerationConfigUtility
    {
        // --- Type members ---
        /// <summary>
        /// Maps every designer-tunable field from the asset into the ECS struct consumed by
        /// <see cref="MapGenerationLogic"/>. No gameplay logic here — pure data copy.
        /// </summary>
        public static MapGenerationConfig FromSettings(MapGenerationSettings s) => new MapGenerationConfig
        {
            Seed = s.seed,
            MinMapSize = s.minMapSize,
            MaxMapSize = s.maxMapSize,
            MinTeamsPerMatch = s.minTeamsPerMatch,
            MaxTeamsPerMatch = s.maxTeamsPerMatch,
            MaxPlayersPerTeam = s.maxPlayersPerTeam < 1
                ? MapGenerationSettings.DefaultMaxPlayersPerTeam
                : s.maxPlayersPerTeam,
            HomePlanetSize = s.homePlanetSize,
            HomePlanetLevel = s.homePlanetLevel,
            HomePlanetDistance = s.homePlanetDistance,
            MinHomePlanetPairSeparation = s.minHomePlanetPairSeparation,
            ClearanceRadiusAroundHomePlanet = s.clearanceRadiusAroundHomePlanet,
            MinNeutralPlanets = s.minNeutralPlanets,
            MaxNeutralPlanets = s.maxNeutralPlanets,
            StartingOwnedNeutralPlanetsPerTeam = s.startingOwnedNeutralPlanetsPerTeam < 0
                ? 0
                : s.startingOwnedNeutralPlanetsPerTeam,
            StartingRandomDefenseTurretsMax = s.startingRandomDefenseTurretsMax < 0
                ? 0
                : s.startingRandomDefenseTurretsMax,
            MinPlanetSize = s.minPlanetSize,
            MaxPlanetSize = s.maxPlanetSize,
            RandomizeNeutralStartingLevel = (byte)(s.randomizeNeutralStartingLevel ? 1 : 0),
            MinNeutralStartingLevel = s.minNeutralStartingLevel,
            MaxNeutralStartingLevel = s.maxNeutralStartingLevel,
            PlanetRingPlacementMargin = s.planetRingPlacementMargin,
            AsteroidsAtMinMapSize = s.asteroidsAtMinMapSize,
            AsteroidsAtMaxMapSize = s.asteroidsAtMaxMapSize,
            MinAsteroidClusters = s.minAsteroidClusters,
            MaxAsteroidClusters = s.maxAsteroidClusters,
            MinAsteroidGemValue = s.minAsteroidGemValue,
            MaxAsteroidGemValue = s.maxAsteroidGemValue,
            MinAsteroidSpacing = s.minAsteroidSpacing,
        };

        /// <summary>
        /// Fallback config when no ScriptableObject is assigned in the scene or Resources cache.
        /// Creates a throwaway <see cref="MapGenerationSettings"/> with Unity default field values.
        /// </summary>
        public static MapGenerationConfig Default() =>
            FromSettings(ScriptableObject.CreateInstance<MapGenerationSettings>());

        /// <summary>
        /// Config map generation actually rolls with. The Resources asset wins over the baked
        /// <see cref="MapGenerationConfig"/> singleton so a SubScene bake cannot place a different
        /// asteroid field than the recipe clients rebuild.
        /// </summary>
        public static MapGenerationConfig ResolveLiveConfig(EntityManager em)
        {
            if (MapGenerationSettingsCache.Settings != null)
                return FromSettings(MapGenerationSettingsCache.Settings);

            using var baked = em.CreateEntityQuery(ComponentType.ReadOnly<MapGenerationConfig>());
            if (!baked.IsEmptyIgnoreFilter)
                return baked.GetSingleton<MapGenerationConfig>();

            return Default();
        }

        /// <summary>
        /// Writes the inputs <see cref="MapGenerationSystem"/> just used so the recipe RPC and
        /// occupancy catch-up cannot pick up a different bake or a later asset edit.
        /// </summary>
        public static void PublishLayoutRecipe(
            EntityManager em,
            Entity mapEntity,
            in MapGenerationConfig config,
            uint matchSeed,
            in MapGenerationLogic.AsteroidBodyTuning asteroid)
        {
            if (mapEntity == Entity.Null || !em.Exists(mapEntity))
                return;

            var stored = config;
            if (matchSeed != 0)
                stored.Seed = unchecked((int)matchSeed);

            var snapshot = new MapLayoutRecipeSnapshot
            {
                Config = stored,
                AsteroidMinSize = asteroid.MinSize,
                AsteroidMaxSize = asteroid.MaxSize,
                AsteroidSizeSmallBias = asteroid.SizeSmallBias,
                AsteroidHealthPerSize = asteroid.HealthPerSize,
                AsteroidGemsPerSize = asteroid.GemsPerSize,
                AsteroidVisualScaleAtMinSize = asteroid.VisualScaleAtMinSize,
                AsteroidVisualScaleAtMaxSize = asteroid.VisualScaleAtMaxSize,
            };

            if (em.HasComponent<MapLayoutRecipeSnapshot>(mapEntity))
                em.SetComponentData(mapEntity, snapshot);
            else
                em.AddComponentData(mapEntity, snapshot);
        }

        /// <summary>
        /// Body scale that keeps the unscaled planet gem curve (200 at level 1, doubling
        /// each level). This is the size home worlds are spawned at.
        /// Dedicated clients prefer the map recipe the server published, so a label
        /// uses the same home size the server used when it placed planets. Otherwise
        /// the designer asset (<see cref="MapGenerationSettings.homePlanetSize"/>).
        /// Last resort is that field's code default (15) when nothing has loaded yet.
        /// </summary>
        public static float ResolveReferenceHomePlanetScale()
        {
            // --- Published match recipe (dedicated client) ---
            // [TITAN-ORBIT] The RPC copies the config the server actually rolled with.
            if (ClientMapHydrateCache.HasFullRecipe &&
                ClientMapHydrateCache.RecipeConfig.HomePlanetSize > 0.01f)
                return ClientMapHydrateCache.RecipeConfig.HomePlanetSize;

            // --- Designer asset (server spawn + local host) ---
            // GameBootstrap reads this same cache before it places home worlds.
            var settings = MapGenerationSettingsCache.Settings;
            if (settings != null && settings.homePlanetSize > 0.01f)
                return settings.homePlanetSize;

            return 15f;
        }

        /// <summary>
        /// Gems required to fill <paramref name="planetLevel"/> on a body of
        /// <paramref name="planetScale"/>. Home size uses the current curve.
        /// A smaller world multiplies that curve by planetScale / home size.
        /// </summary>
        /// <param name="planetLevel">Planet level (at least 1).</param>
        /// <param name="planetScale">This planet's <c>LocalTransform.Scale</c>.</param>
        public static float GetPlanetLevelGemCap(int planetLevel, float planetScale)
        {
            return PlanetEconomyMath.GetMaxGemsForLevel(
                planetLevel,
                planetScale,
                ResolveReferenceHomePlanetScale());
        }
    }
}
