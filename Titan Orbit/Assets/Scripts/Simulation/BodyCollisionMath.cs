using Unity.Mathematics;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// World-space collision and presentation radii for ships, planets, and asteroids. Aligns
    /// logical hit tests (bullets, orbit-ring disk fallback) with ECS visual scale — not bullet forgiveness
    /// radii in <see cref="BulletCollision"/>. Used by mining, orbit math, and legacy minimap.
    /// <para>
    /// [TITAN-ORBIT] A regular ship's <c>LocalTransform.Scale</c> is always
    /// <see cref="ShipHullScale"/>, and visual proxies multiply that by
    /// <see cref="ShipPresentationScale"/>. A ship gets bigger part by part, from the PerExtra stats
    /// its levels and ability upgrades add and from purchased GEAR
    /// (<c>ShipComponentAttributeScaleLogic</c>).
    /// </para>
    /// </summary>
    public static class BodyCollisionMath
    {
        // --- Presentation scale constants ---
        /// <summary>Matches <c>EcsWorldVisualizer</c> ship visual uniform scale factor.</summary>
        public const float ShipPresentationScale = 0.155f;

        /// <summary>
        /// <c>LocalTransform.Scale</c> of every regular ship: the size its prefab was authored at.
        /// </summary>
        public const float ShipHullScale = 1f;

        /// <summary>
        /// Baseline that the Titan catalog's per-family hull scales multiply. Titans do not level,
        /// so this is a fixed size.
        /// </summary>
        public const float TitanHullBaseScale = 1.6f;

        /// <summary>Approximate AstroEagle chassis half-width in unscaled model space.</summary>
        public const float ShipHullHalfExtentLocal = 0.85f;

        /// <summary>Floor radius so tiny scale values still collide.</summary>
        public const float MinShipHullRadiusWorld = 0.05f;

        /// <summary>SgtPlanet.radius on planet prefabs before world scale.</summary>
        public const float PlanetMeshBaseRadius = 0.5f;

        /// <summary>SgtPlanet base radius on asteroid prefabs.</summary>
        public const float AsteroidMeshBaseRadius = 0.5f;

        /// <summary>
        /// Max SgtPlanet vertex displacement on asteroid proxies
        /// (<c>WorldBodyVisualApplier</c>). The physics sphere stays at
        /// <see cref="AsteroidMeshBaseRadius"/> so ships bounce on the authored collider;
        /// the drawn rock can puff this far past that sphere in mesh-local units.
        /// </summary>
        public const float AsteroidVisualDisplacementLocal = 0.32f;

        /// <summary>
        /// Effective ship hull sphere radius in world units from entity LocalTransform.Scale.
        /// Matches visual proxy scale in <see cref="EcsWorldVisualizer"/> for gameplay overlap tests.
        /// Titans carry their catalog size on that scale, so pass the live value, not 1.
        /// </summary>
        public static float GetShipHullRadiusWorld(float transformScale)
        {
            float presentation = math.max(0.25f, transformScale) * ShipPresentationScale;
            return math.max(MinShipHullRadiusWorld, presentation * ShipHullHalfExtentLocal);
        }

        /// <summary>Planet body radius from baked planet scale component (SgtPlanet mesh × scale).</summary>
        public static float GetPlanetBodyRadiusWorld(float planetScale) =>
            math.max(0.25f, planetScale) * PlanetMeshBaseRadius;

        /// <summary>Asteroid body radius from baked asteroid scale.</summary>
        public static float GetAsteroidBodyRadiusWorld(float asteroidScale) =>
            math.max(0.1f, asteroidScale) * AsteroidMeshBaseRadius;
    }
}
