using Unity.Mathematics;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// Shared fire-time numbers for one ship / MEGA shot. Server
    /// <c>BulletSimulationSystem</c> and client anticipation / barrel reproject
    /// use this so range, speed, lifetime, and visual scale cannot drift.
    /// </summary>
    public struct BulletShotPlan
    {
        /// <summary>Muzzle origin in logical / unbounded XZ (Y kept from the barrel).</summary>
        public float3 Origin;

        /// <summary>Planar velocity: <c>aim * speed + shipVel</c>.</summary>
        public float3 Velocity;

        /// <summary>Euclidean travel budget (mount range when set, else hull).</summary>
        public float MaxDistance;

        /// <summary>Age budget in seconds (rebuilt from range/speed when modifiers apply).</summary>
        public float Lifetime;

        /// <summary>Per-shot damage after bank modifiers.</summary>
        public float Damage;

        /// <summary>Per-shot visual scale written onto the tracer / spawn RPC.</summary>
        public float VisualScale;

        /// <summary>Cooldown scale: modified fireRate / hull fireRate.</summary>
        public float FireRateMul;
    }

    /// <summary>
    /// Builds a <see cref="BulletShotPlan"/> from hull + mount combat numbers.
    /// Burst-safe primitives only — no EntityManager.
    /// </summary>
    public static class BulletShotMath
    {
        /// <summary>
        /// Per-mount travel range when authored, otherwise the hull max distance.
        /// </summary>
        public static float ResolveMaxDistance(float mountBulletRange, float hullMaxDistance)
        {
            return mountBulletRange > 0.5f ? mountBulletRange : hullMaxDistance;
        }

        /// <summary>
        /// Per-mount muzzle speed when authored (MEGA unique component), otherwise hull speed.
        /// </summary>
        public static float ResolveMuzzleSpeed(float mountBulletSpeed, float hullBulletSpeed)
        {
            return mountBulletSpeed > 0.01f ? mountBulletSpeed : hullBulletSpeed;
        }

        /// <summary>
        /// One ship/MEGA shot: bank modifiers, visual scale, Starblast velocity.
        /// Guns and snipers scale as this shot's fire power ÷ the Bullet VFX Bank
        /// reference (<see cref="BulletVisualScale.ResolveFixedBulletReferenceDamage"/>, default 4).
        /// <paramref name="sniperVisual"/> then multiplies by <paramref name="authoredBulletScale"/>
        /// (MEGA Weapon Sniper bank scale). A 90-power shot at scale 1 is about 3.6× a
        /// 25-power Titan gun; the catalog scale pulls that bolt back down.
        /// <paramref name="missileVisual"/> uses the live store-rocket size curve for
        /// this shot's fire power, then multiplies by <paramref name="authoredBulletScale"/>
        /// (MEGA Weapon Missile bank scale 1 = a store rocket of that fire power).
        /// </summary>
        public static BulletShotPlan Build(
            float3 fireOrigin,
            float3 fireForward,
            float3 shipVel,
            float damage,
            float hullBulletSpeed,
            float hullMaxDistance,
            float hullLifetime,
            float hullFireRate,
            float mountBulletRange,
            float authoredBulletScale,
            float referenceDamage,
            float referenceSpeed,
            int bankIndex,
            int firePowerExtras,
            float categoryUpgradeScale,
            bool missileVisual = false,
            bool sniperVisual = false)
        {
            // Fire power before the bullet-type multiplier. Type changes hit damage, not size.
            float bulletDamage = damage;
            float bulletSpeed = hullBulletSpeed;
            float maxDistance = ResolveMaxDistance(mountBulletRange, hullMaxDistance);
            float lifetime = hullLifetime;
            float fireRate = hullFireRate;
            BulletBankCombatLogic.ApplyFireModifiers(
                bankIndex, ref damage, ref bulletSpeed, ref maxDistance, ref lifetime, ref fireRate,
                firePowerExtras);
            float fireRateMul = fireRate / math.max(0.1f, hullFireRate);

            // Guns and snipers: fire power ÷ the bullet bank asset reference
            // (Bullet Reference Fire Power, live value 4). Titan presentation then
            // applies the same hull-family shrink to both. A sniper also multiplies
            // by the catalog Weapon Sniper bank scale so a 90-power bolt is not a
            // 3.6× gun shell. A missile uses the store-rocket size for this shot's
            // fire power (catalog 40 → 1, 60 → 1.2, 30 → 0.75, then
            // RocketShotMath.GlobalMeshScale). The gun divisor is not used for rockets.
            // Lasers never reach this builder.
            _ = categoryUpgradeScale;
            _ = referenceDamage;
            _ = referenceSpeed;
            float reference = math.max(0.01f, BulletVisualScale.ResolveFixedBulletReferenceDamage());
            float gunScale = bulletDamage / reference;
            float authored = authoredBulletScale > 0.01f ? authoredBulletScale : 1f;
            float visualScale = missileVisual
                ? BulletVisualScale.ComputeMissileShotScale(
                    RocketShotMath.ShotVisualScale(bulletDamage),
                    authoredBulletScale)
                : sniperVisual
                    ? gunScale * authored
                    : gunScale;

            fireForward.y = 0f;
            if (math.lengthsq(fireForward) < 0.0001f)
                fireForward = new float3(0f, 0f, 1f);
            else
                fireForward = math.normalize(fireForward);

            float3 vel = shipVel;
            vel.y = 0f;
            vel = fireForward * math.max(1f, bulletSpeed) + vel;

            return new BulletShotPlan
            {
                Origin = fireOrigin,
                Velocity = vel,
                MaxDistance = math.max(10f, maxDistance),
                Lifetime = math.max(0.1f, lifetime),
                Damage = damage,
                VisualScale = visualScale,
                FireRateMul = fireRateMul,
            };
        }
    }
}
