using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Replaces a ghost's baked physics blob with a runtime sphere on WebGL.
    /// <para>
    /// Asteroids already build their spheres at hydrate time and do not crash.
    /// The first ship or planet ghost still carries the prefab blob. Touching that
    /// blob from the physics world the same frame has been a Chrome WASM fault.
    /// Desktop keeps the baked collider.
    /// </para>
    /// </summary>
    public static class WebGlGhostPhysicsRepair
    {
        /// <summary>
        /// Rebuilds the root sphere when this entity is a ship or planet ghost.
        /// No structural changes — safe to call from the GhostSpawn Instantiates hook.
        /// </summary>
        public static void Repair(EntityManager em, Entity entity)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            if (entity == Entity.Null || !em.Exists(entity) || !em.HasComponent<PhysicsCollider>(entity))
                return;

            BlobAssetReference<Collider> collider = default;
            if (em.HasComponent<ShipTag>(entity))
            {
                float radius = BodyCollisionMath.GetShipHullRadiusWorld(1f);
                collider = SphereCollider.Create(
                    new SphereGeometry { Center = float3.zero, Radius = math.max(0.05f, radius) },
                    TitanOrbitPhysicsLayers.Ship,
                    ShipHullColliderLogic.CreateHullMaterial());
            }
            else if (em.HasComponent<PlanetTag>(entity))
            {
                var material = Unity.Physics.Material.Default;
                material.Restitution = 0f;
                collider = SphereCollider.Create(
                    new SphereGeometry
                    {
                        Center = float3.zero,
                        Radius = BodyCollisionMath.PlanetMeshBaseRadius,
                    },
                    TitanOrbitPhysicsLayers.WorldStatic,
                    material);
            }

            if (!collider.IsCreated)
                return;

            em.SetComponentData(entity, new PhysicsCollider { Value = collider });
            if (em.HasComponent<PhysicsMass>(entity))
            {
                float mass = 1f;
                var existing = em.GetComponentData<PhysicsMass>(entity);
                if (existing.InverseMass > 1e-4f)
                    mass = 1f / existing.InverseMass;
                em.SetComponentData(entity, PhysicsMass.CreateDynamic(collider.Value.MassProperties, math.max(0.5f, mass)));
            }
#else
            _ = em;
            _ = entity;
#endif
        }
    }
}
