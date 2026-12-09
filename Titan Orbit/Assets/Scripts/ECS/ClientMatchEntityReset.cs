using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Deletes the previous match from the client world.
    /// WebGL keeps one ClientWorld for the life of the page. NetCode drops streamed ghosts
    /// only after <see cref="NetworkStreamInGame"/> is gone, and seed-hydrated asteroids and
    /// gems are not ghosts at all — they used to stay in the world and draw on the next map.
    /// A browser refresh was the only full clear.
    /// Call only after this client has left the match (<c>NetworkStreamInGame</c> removed).
    /// </summary>
    public static class ClientMatchEntityReset
    {
        /// <summary>
        /// Destroys runtime match bodies. Ghost prefabs (the <see cref="Prefab"/> component)
        /// stay so the next map can instantiate them.
        /// </summary>
        /// <returns>How many root entities were destroyed.</returns>
        public static int DestroyLeftoverMatchEntities(EntityManager em)
        {
            int removed = 0;
            removed += DestroyTagged<MatchBody>(em);
            removed += DestroyTagged<ClientSeedHydratedMapBody>(em);
            removed += DestroyTagged<ClientSeedHydratedGem>(em);
            removed += DestroyTagged<AsteroidTag>(em);
            removed += DestroyTagged<GemTag>(em);
            removed += DestroyTagged<PlanetTag>(em);
            removed += DestroyTagged<ShipTag>(em);
            removed += DestroyTagged<PeopleTransportTag>(em);
            removed += DestroyTagged<PeopleTransportPresentationTag>(em);
            // Placeholders and any streamed body that was not tagged above.
            removed += DestroyTagged<GhostInstance>(em);

            ClientLocalGemSpawn.Clear();
            ClientLocalAsteroidCombatSync.ClearPendingQueues();
            MineViewClientCache.Clear();
            return removed;
        }

        static int DestroyTagged<T>(EntityManager em) where T : unmanaged, IComponentData
        {
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<T>(),
                ComponentType.Exclude<Prefab>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            int removed = 0;
            for (int i = 0; i < entities.Length; i++)
            {
                if (DestroyTree(em, entities[i]))
                    removed++;
            }

            return removed;
        }

        /// <summary>
        /// Strips ghost identity, then destroys the linked group. A bare
        /// <c>DestroyEntity</c> on a ghost root leaves child colliders and a ghost id
        /// that the next snapshot still believes is alive.
        /// </summary>
        static bool DestroyTree(EntityManager em, Entity root)
        {
            if (!em.Exists(root) || em.HasComponent<Prefab>(root))
                return false;

            ClientLocalMapBodySpawn.StripGhostNetworking(em, root);

            if (em.Exists(root) && em.HasBuffer<LinkedEntityGroup>(root))
            {
                var group = em.GetBuffer<LinkedEntityGroup>(root);
                var members = new NativeArray<Entity>(group.Length, Allocator.Temp);
                for (int i = 0; i < group.Length; i++)
                    members[i] = group[i].Value;

                for (int i = 0; i < members.Length; i++)
                {
                    Entity member = members[i];
                    if (member == root || !em.Exists(member) || em.HasComponent<Prefab>(member))
                        continue;
                    em.DestroyEntity(member);
                }

                members.Dispose();
            }

            if (em.Exists(root))
                em.DestroyEntity(root);
            return true;
        }
    }
}
