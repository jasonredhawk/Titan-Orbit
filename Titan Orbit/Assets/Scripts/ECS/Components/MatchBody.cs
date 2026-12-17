using Unity.Entities;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Marks a runtime match entity (planet, asteroid, gem, ship, transport, moon hull).
    /// Prefab assets must not carry this. Leave and map regen destroy every instance.
    /// Singletons, ghost prefabs, and connection entities stay unmarked.
    /// </summary>
    public struct MatchBody : IComponentData
    {
    }

    /// <summary>Adds <see cref="MatchBody"/> to an instantiated body. Skips prefab assets.</summary>
    public static class MatchBodyStamp
    {
        /// <summary>Stamps one live instance. No-op for a missing entity or a prefab asset.</summary>
        public static void Stamp(EntityManager em, Entity entity)
        {
            if (entity == Entity.Null || !em.Exists(entity) || em.HasComponent<Prefab>(entity))
                return;
            if (!em.HasComponent<MatchBody>(entity))
                em.AddComponent<MatchBody>(entity);
        }
    }
}
