using TitanOrbit.Data;
using Unity.Mathematics;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// Shared bullet-recoil math for server fire and client owner prediction.
    /// A shot of damage <c>D</c> adds velocity opposite the muzzle:
    /// <c>Δv = −normalize(fireForward) × (D × ImpulsePerDamage) / movementMass</c>.
    /// Mass is <see cref="ShipMassLogic.ComputeMovementMass"/> (hull bulk + cargo),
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
            // --- Mute / empty shot ---
            if (damage <= 0.0001f || impulsePerDamage <= 0.0001f)
                return float3.zero;

            // --- Opposite the bullet, flattened to the flight plane ---
            // [TITAN-ORBIT] Recoil follows the muzzle ray, not the hull stern, so a
            // Point-mode or MEGA turret shot shoves along that barrel.
            fireForward.y = 0f;
            if (math.lengthsq(fireForward) < 0.0001f)
                return float3.zero;
            float3 opposite = -math.normalize(fireForward);

            // --- F = damage × scale, a = F / m ---
            float mass = math.max(ShipMassLogic.MinMass, movementMass);
            float deltaSpeed = (damage * impulsePerDamage) / mass;
            if (maxDeltaVPerShot > 0.0001f)
                deltaSpeed = math.min(deltaSpeed, maxDeltaVPerShot);
            if (deltaSpeed <= 0.0001f)
                return float3.zero;

            float3 deltaV = opposite * deltaSpeed;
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
    }
}
