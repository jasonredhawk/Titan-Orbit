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
    /// Mass is <see cref="ShipMassLogic.ComputeShipMass(float, float, float)"/> (hull + cargo),
    /// the same number bounces use. Titans take no recoil from their own shots, only hits.
    /// </summary>
    public static class ShipBulletRecoilApply
    {
        /// <summary>
        /// Adds opposite-muzzle delta-v for one bullet. No-ops when recoil is muted,
        /// the shooter is a Titan, or the ship cannot fly.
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
            // [TITAN-ORBIT] Titans never feel their own guns. IsMega is ghosted, so server
            // fire and owner prediction agree. Hits on a Titan still push it (ApplyImpact).
            if (IsTitan(em, ship))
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
            PushHull(em, ship, push);
            return push;
        }

        /// <summary>
        /// Shoves a hull with a set impulse, divided by its own mass. Concussive hits and mines.
        /// </summary>
        /// <param name="em">Server world that owns <paramref name="ship"/>.</param>
        /// <param name="ship">Hull to push.</param>
        /// <param name="direction">World direction of the shove (any length).</param>
        /// <param name="impulse">Mass times velocity.</param>
        /// <returns>Velocity added, or zero.</returns>
        public static float3 ApplyImpulse(EntityManager em, Entity ship, float3 direction, float impulse)
        {
            if (!TryGetPushableMass(em, ship, out float mass))
                return float3.zero;

            float3 push = ShipBulletRecoilLogic.ComputePushDeltaV(direction, impulse, mass, 1f, 0f);
            PushHull(em, ship, push);
            return push;
        }

        /// <summary>
        /// Adds a hit's velocity, and keeps the same amount in <see cref="ShipKinematics.HitPush"/>
        /// so the flight step can tell it from engine speed. Without that, thrust won the lost
        /// speed back, the top-speed cut took it, or the orbit ring deleted it, within a few ticks.
        /// </summary>
        static void PushHull(EntityManager em, Entity ship, float3 push)
        {
            if (math.lengthsq(push) < 1e-10f)
                return;

            var kin = em.GetComponentData<ShipKinematics>(ship);
            kin.Velocity += push;
            kin.Velocity.y = 0f;
            kin.HitPush += push;
            em.SetComponentData(ship, kin);
        }

        /// <summary>True while the hull is a purchased Titan.</summary>
        static bool IsTitan(EntityManager em, Entity ship) =>
            ship != Entity.Null && em.Exists(ship) &&
            em.HasComponent<MegaShipState>(ship) &&
            em.GetComponentData<MegaShipState>(ship).IsMega;

        /// <summary>
        /// False for a missing, dead, team-picking, or turret-stowed hull. Those do not move.
        /// </summary>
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
            if (em.HasComponent<ShipTurretControlState>(ship) &&
                em.GetComponentData<ShipTurretControlState>(ship).IsControlling)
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
        /// Ship mass for recoil: hull mass + current gems/people.
        /// Falls back to the light bake mass when motor config is missing or not applied yet.
        /// </summary>
        public static float ResolveMovementMass(
            EntityManager em,
            Entity ship,
            in ShipState shipState)
        {
            ShipMotorConfig motor = em.HasComponent<ShipMotorConfig>(ship)
                ? em.GetComponentData<ShipMotorConfig>(ship)
                : default;
            return ShipMassLogic.ComputeShipMass(
                ShipMassLogic.ResolveHullMass(motor.HullMassReference, motor.Mass),
                shipState.CurrentGems,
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
