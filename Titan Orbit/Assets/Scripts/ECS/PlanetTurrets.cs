using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Answers one question about a planet's defense turrets: is there anything left to build?
    /// <para>
    /// [TITAN-ORBIT] A turret can be as high as its planet's level, and one higher when a level 6
    /// planet's gem bar is full. AI ships, "Upgrade Turret" orders and the Comms Matrix card all ask
    /// here, so they agree on when the work is done.
    /// </para>
    /// Works on the server and on a player's machine, because turret levels are sent to everyone.
    /// [ECS/DOTS] Only reads. No entities are created or changed.
    /// </summary>
    public static class PlanetTurrets
    {
        /// <summary>True when every turret of this planet is at the highest level it may have now.</summary>
        /// <param name="em">EntityManager of the world the planet lives in.</param>
        /// <param name="planet">Planet entity.</param>
        /// <param name="level">Planet level, 1 to 6.</param>
        /// <param name="gems">Gems in the planet's bar. A full bar at level 6 allows one more level.</param>
        /// <param name="scale">Planet size.</param>
        /// <param name="homeScale">Size of a home planet this match. Smaller planets have smaller bars.</param>
        /// <returns>False when a turret can still grow, or when the turrets are not known yet.</returns>
        public static bool AllAtCap(
            EntityManager em, Entity planet, int level, float gems, float scale, float homeScale)
        {
            if (!em.Exists(planet) || !em.HasBuffer<PlanetaryDefenseSlotElement>(planet))
                return false;

            DynamicBuffer<PlanetaryDefenseSlotElement> slots = em.GetBuffer<PlanetaryDefenseSlotElement>(planet, true);
            int count = math.min(slots.Length, PlanetaryDefenseMath.GetSlotCountForOwnedPlanet(level));
            int cap = PlanetaryDefenseMath.GetMaxTurretLevelForPlanet(
                level, gems, scale, homeScale > 0.01f ? homeScale : scale);
            for (int i = 0; i < count; i++)
            {
                if (slots[i].TurretLevel < cap)
                    return false;
            }

            return count > 0;
        }

        /// <summary>
        /// Same question for callers that only have the planet entity. Looks up the home planet's size
        /// first, so use it for single events, not every tick.
        /// </summary>
        public static bool AllAtCap(EntityManager em, Entity planet)
        {
            if (!em.Exists(planet) || !em.HasComponent<PlanetState>(planet) || !em.HasComponent<LocalTransform>(planet))
                return false;
            PlanetState state = em.GetComponentData<PlanetState>(planet);
            return AllAtCap(
                em, planet, state.PlanetLevel, state.CurrentGems,
                em.GetComponentData<LocalTransform>(planet).Scale, HomeScale(em));
        }

        /// <summary>Size of the first home planet found, or 0 when there is none yet.</summary>
        public static float HomeScale(EntityManager em)
        {
            using var homes = em.CreateEntityQuery(
                ComponentType.ReadOnly<HomePlanetTag>(), ComponentType.ReadOnly<LocalTransform>());
            using var poses = homes.ToComponentDataArray<LocalTransform>(Unity.Collections.Allocator.Temp);
            return poses.Length > 0 ? poses[0].Scale : 0f;
        }
    }
}
