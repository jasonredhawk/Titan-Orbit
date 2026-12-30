using TitanOrbit.Data;
using Unity.Mathematics;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// Shared bullet-recoil math for server fire and client owner prediction.
    /// A shot of damage <c>D</c> adds velocity opposite the muzzle:
    /// <c>Δv = −normalize(fireForward) × (D × ImpulsePerDamage) / movementMass</c>.
    /// The ship that bullet hits is pushed along the bullet's travel with the same formula,
    /// its own mass, and <c>ImpulsePerDamage × ImpactImpulseMultiplier</c>.
    /// Mass is <see cref="ShipMassLogic.ComputeShipMass(float, float, float)"/> (hull + cargo),
    /// the same scalar orbit and collision recoil already use.
    /// </summary>
    public static class ShipBulletRecoilLogic
    {
        /// <summary>Default ImpulsePerDamage when the settings asset is missing.</summary>
        public const float DefaultImpulsePerDamage = 0.25f;

        /// <summary>
        /// Planar velocity to add to the firing hull for one bullet.
        /// Returns zero when recoil is muted, damage is empty, or the muzzle dir degenerates.
        /// </summary>
        /// <param name="fireForward">World XZ muzzle direction of the spawned bullet.</param>
        /// <param name="damage">Live bullet damage after killer / bank modifiers.</param>
        /// <param name="movementMass">Ship movement mass (≥ <see cref="ShipMassLogic.MinMass"/>).</param>
        /// <param name="impulsePerDamage">From <see cref="ShipBulletRecoilSettings"/>.</param>
        /// <param name="maxDeltaVPerShot">Cap after mass divide; 0 = uncapped.</param>
        /// <returns>XZ delta-v opposite <paramref name="fireForward"/>.</returns>
        public static float3 ComputeDeltaV(
            float3 fireForward,
            float damage,
            float movementMass,
            float impulsePerDamage,
            float maxDeltaVPerShot)
        {
            // [TITAN-ORBIT] Recoil follows the muzzle ray, not the hull stern, so a
            // Point-mode or MEGA turret shot shoves along that barrel.
            return ComputePushDeltaV(
                -fireForward, damage, movementMass, impulsePerDamage, maxDeltaVPerShot);
        }

        /// <summary>
        /// Planar velocity one bullet adds to a hull along <paramref name="pushDirection"/>.
        /// Recoil passes the reversed muzzle; an impact passes the bullet's travel.
        /// Returns zero when muted, damage is empty, or the direction degenerates.
        /// </summary>
        /// <param name="pushDirection">World direction of the shove (any length).</param>
        /// <param name="damage">Live bullet damage after killer / bank modifiers.</param>
        /// <param name="movementMass">Mass of the hull being pushed.</param>
        /// <param name="impulsePerDamage">Impulse per damage point for this push.</param>
        /// <param name="maxDeltaV">Cap after mass divide; 0 = uncapped.</param>
        public static float3 ComputePushDeltaV(
            float3 pushDirection,
            float damage,
            float movementMass,
            float impulsePerDamage,
            float maxDeltaV)
        {
            // --- Mute / empty shot ---
            if (damage <= 0.0001f || impulsePerDamage <= 0.0001f)
                return float3.zero;

            // --- Flatten to the flight plane ---
            pushDirection.y = 0f;
            if (math.lengthsq(pushDirection) < 0.0001f)
                return float3.zero;

            // --- F = damage × scale, a = F / m ---
            float mass = math.max(ShipMassLogic.MinMass, movementMass);
            float deltaSpeed = (damage * impulsePerDamage) / mass;
            if (maxDeltaV > 0.0001f)
                deltaSpeed = math.min(deltaSpeed, maxDeltaV);
            if (deltaSpeed <= 0.0001f)
                return float3.zero;

            float3 deltaV = math.normalize(pushDirection) * deltaSpeed;
            deltaV.y = 0f;
            return deltaV;
        }

        /// <summary>
        /// Reads ImpulsePerDamage / cap / Enabled from the cached settings asset.
        /// </summary>
        public static bool TryResolveTuning(
            out float impulsePerDamage,
            out float maxDeltaVPerShot)
        {
            impulsePerDamage = DefaultImpulsePerDamage;
            maxDeltaVPerShot = 0f;
            ShipBulletRecoilSettings settings = ShipBulletRecoilSettingsCache.ResolveOrDefault();
            if (settings == null || !settings.Enabled)
                return false;

            impulsePerDamage = math.max(0f, settings.ImpulsePerDamage);
            maxDeltaVPerShot = math.max(0f, settings.MaxDeltaVPerShot);
            return impulsePerDamage > 0.0001f;
        }

        /// <summary>
        /// Recoil tuning scaled by ImpactImpulseMultiplier, for the ship a bullet hits.
        /// The cap scales too, so a capped shot still hits that many times harder than it kicks.
        /// </summary>
        public static bool TryResolveImpactTuning(
            out float impulsePerDamage,
            out float maxDeltaVPerHit)
        {
            if (!TryResolveTuning(out impulsePerDamage, out maxDeltaVPerHit))
                return false;

            float multiplier = math.max(
                0f, ShipBulletRecoilSettingsCache.ResolveOrDefault().ImpactImpulseMultiplier);
            impulsePerDamage *= multiplier;
            maxDeltaVPerHit *= multiplier;
            return impulsePerDamage > 0.0001f;
        }

        /// <summary>
        /// Fraction of a hit's push left after one flight step. Main thread only: the flight jobs
        /// get the number, because Burst cannot read the settings asset.
        /// </summary>
        /// <param name="dt">Fixed step in seconds.</param>
        public static float ResolveHitPushKeep(float dt)
        {
            float fade = math.max(0.05f, ShipBulletRecoilSettingsCache.ResolveOrDefault().PushFadeSeconds);
            return math.exp(-math.max(0f, dt) / fade);
        }
    }
}
