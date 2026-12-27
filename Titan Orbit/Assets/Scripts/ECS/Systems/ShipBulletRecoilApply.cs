using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Writes one bullet's recoil or impact onto <see cref="ShipKinematics.Velocity"/>.
    /// Server fire calls <see cref="ApplyShot"/> when a shot spawns. Client owner prediction
    /// calls the same helper so the local hull kicks before the snapshot arrives.
    /// <see cref="ApplyImpact"/> is server-only. The hit packet carries the push so other
    /// screens move the hull at once (<see cref="ShipImpactPushClientSystem"/>). The hit
    /// player's own hull takes it through the normal prediction correction.
    /// Mass is <see cref="ShipMassLogic.ComputeMovementMass"/> (hull + cargo).
    /// MEGA hulls keep that movement mass — the 220 collision floor is for bounce,
    /// not for this shove.
    /// </summary>
    public static class ShipBulletRecoilApply
    {
        /// <summary>
        /// Adds opposite-muzzle delta-v for one bullet. No-ops when recoil is muted
        /// or the ship cannot fly.
        /// </summary>
        /// <param name="em">World that owns <paramref name="ship"/>.</param>
        /// <param name="ship">Firing hull.</param>
        /// <param name="fireForward">World XZ direction of the spawned bullet.</param>
        /// <param name="damage">Live bullet damage after killer / bank modifiers.</param>
        public static void ApplyShot(
            EntityManager em,
            Entity ship,
            float3 fireForward,
            float damage)
        {
            if (!ShipBulletRecoilLogic.TryResolveTuning(
                    out float impulsePerDamage, out float maxDeltaVPerShot))
                return;
            if (!TryGetPushableMass(em, ship, out float mass))
                return;

            AddVelocity(em, ship, ShipBulletRecoilLogic.ComputeDeltaV(
                fireForward, damage, mass, impulsePerDamage, maxDeltaVPerShot));
        }

        /// <summary>
        /// Pushes the ship a bullet hit along that bullet's travel. Same impulse as the
        /// shooter's recoil times ImpactImpulseMultiplier, divided by the hit ship's own mass.
        /// </summary>
        /// <param name="em">Server world that owns <paramref name="ship"/>.</param>
        /// <param name="ship">Hull that was hit.</param>
        /// <param name="bulletVelocity">World velocity of the bullet at impact.</param>
        /// <param name="damage">The shot's live damage, the same number its recoil used.</param>
        /// <returns>Velocity added, or zero. The hit packet carries it to the clients.</returns>
        public static float3 ApplyImpact(
            EntityManager em,
            Entity ship,
            float3 bulletVelocity,
            float damage)
        {
            if (!ShipBulletRecoilLogic.TryResolveImpactTuning(
                    out float impulsePerDamage, out float maxDeltaVPerHit))
                return float3.zero;
            if (!TryGetPushableMass(em, ship, out float mass))
                return float3.zero;

            float3 push = ShipBulletRecoilLogic.ComputePushDeltaV(
                bulletVelocity, damage, mass, impulsePerDamage, maxDeltaVPerHit);
            AddVelocity(em, ship, push);
            return push;
        }

        /// <summary>False for a missing, dead, or team-picking hull. Those do not move.</summary>
        static bool TryGetPushableMass(EntityManager em, Entity ship, out float mass)
        {
            mass = ShipMassLogic.MinMass;
            if (ship == Entity.Null || !em.Exists(ship))
                return false;
            if (!em.HasComponent<ShipKinematics>(ship) || !em.HasComponent<ShipState>(ship))
                return false;

            var shipState = em.GetComponentData<ShipState>(ship);
            if (shipState.IsDead || shipState.AwaitingTeamSelection)
                return false;

            mass = ResolveMovementMass(em, ship, in shipState);
            return true;
        }

        /// <summary>Adds a planar push to the ghosted flight velocity.</summary>
        static void AddVelocity(EntityManager em, Entity ship, float3 deltaV)
        {
            if (math.lengthsq(deltaV) < 1e-10f)
                return;

            // --- Kick the ghosted flight velocity ---
            // [TITAN-ORBIT] Drive reads ShipKinematics next tick. RecoilDecay then
            // bleeds any leftover overspeed back toward MaxSpeed.
            var kin = em.GetComponentData<ShipKinematics>(ship);
            kin.Velocity += deltaV;
            kin.Velocity.y = 0f;
            em.SetComponentData(ship, kin);
        }

        /// <summary>
        /// Movement mass for recoil: hull bulk + current gems/people.
        /// Falls back to motor Mass / default when motor config is missing.
        /// </summary>
        public static float ResolveMovementMass(
            EntityManager em,
            Entity ship,
            in ShipState shipState)
        {
            float hullRef = 0f;
            float chassisHealth = 1f;
            float baseMass = ShipMassLogic.DefaultBaseMass;
            if (em.HasComponent<ShipMotorConfig>(ship))
            {
                var motor = em.GetComponentData<ShipMotorConfig>(ship);
                hullRef = motor.HullMassReference;
                chassisHealth = motor.ChassisReferenceHealth;
                if (motor.Mass > 0f)
                    baseMass = motor.Mass;
            }

            return ShipMassLogic.ComputeMovementMass(
                hullRef,
                shipState.MaxHealth,
                chassisHealth,
                shipState.CurrentGems,
                baseMass,
                shipState.CurrentPeople);
        }

        /// <summary>
        /// Damage after the bullet-bank type multiplier, matching the spawned bolt.
        /// </summary>
        public static float ResolveLiveDamage(
            float damage,
            int bankIndex,
            int firePowerExtras,
            float hullBulletSpeed,
            float hullMaxDistance,
            float hullLifetime,
            float hullFireRate)
        {
            float bulletSpeed = hullBulletSpeed;
            float maxDistance = hullMaxDistance;
            float lifetime = hullLifetime;
            float fireRate = hullFireRate;
            BulletBankCombatLogic.ApplyFireModifiers(
                bankIndex, ref damage, ref bulletSpeed, ref maxDistance, ref lifetime, ref fireRate,
                firePowerExtras);
            return damage;
        }
    }
}
