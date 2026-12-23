using TitanOrbit.Data;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Syncs each ship's <see cref="PhysicsMass"/> from gameplay movement mass
    /// (hull, HP bulk, current gems, current people) before thrust runs.
    /// Hulls stay kinematic. The shared tick integrates flight and ship-vs-ship.
    /// A dynamic solver hit only moves the local ship, because the other ship has
    /// no physics body on the client, and the server correction then fights it.
    /// [NETCODE] Server and client must use identical mass during owner prediction.
    /// Paired with <see cref="ShipPhysicsDriveLogic"/> which divides thrust by the same mass value.
    /// </summary>
    // OrderFirst: before drive systems. Do not UpdateBefore server-only or client-only drive types —
    // the missing peer on the other world spams invalid UpdateBefore warnings at bootstrap.
    [UpdateInGroup(typeof(PredictedFixedStepSimulationSystemGroup), OrderFirst = true)]
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation | WorldSystemFilterFlags.ClientSimulation)]
    public partial struct ShipPhysicsMassSyncSystem : ISystem
    {
        public void OnUpdate(ref SystemState state)
        {
            // [TITAN-ORBIT] Client: skip during TeamChoice / ship Instantiates holds only
            // (ShouldSkipShipSimulation). Map Instantiates backlog must not freeze mass sync or
            // thrust feels stuck after Join Team. IsClient() — Local Host shares settle statics.
            if (state.World.IsClient() && ClientJoinSettleCache.ShouldSkipShipSimulation)
                return;

            var overrideLookup = SystemAPI.GetComponentLookup<PhysicsMassOverride>(false);

            foreach (var (motor, shipState, mega, physicsMass, collider, entity) in SystemAPI
                         .Query<RefRO<ShipMotorConfig>, RefRO<ShipState>, RefRO<MegaShipState>,
                             RefRW<PhysicsMass>, RefRO<PhysicsCollider>>()
                         .WithAll<ShipTag, Simulate>()
                         .WithEntityAccess())
            {
                if (overrideLookup.HasComponent(entity))
                {
                    overrideLookup[entity] = new PhysicsMassOverride
                    {
                        IsKinematic = 1,
                        SetVelocityToZero = 1,
                    };
                }

                // Dead hulls wear the shared no-collide sphere. Keep the last living
                // inertia; ShipDeathColliderSystem restores the real hull before this
                // system on the respawn tick.
                if (shipState.ValueRO.IsDead)
                    continue;

                float baseMass = motor.ValueRO.Mass > 0f ? motor.ValueRO.Mass : ShipMassLogic.DefaultBaseMass;
                float movementMass = ShipMassLogic.ComputeMovementMass(
                    motor.ValueRO.HullMassReference,
                    shipState.ValueRO.MaxHealth,
                    motor.ValueRO.ChassisReferenceHealth,
                    shipState.ValueRO.CurrentGems,
                    baseMass,
                    shipState.ValueRO.CurrentPeople);

                if (mega.ValueRO.IsMega)
                    movementMass = math.max(movementMass, MegaShipCatalog.DefaultHullCollisionMass);

                movementMass = math.max(ShipMassLogic.MinMass, movementMass);
                physicsMass.ValueRW = PhysicsMass.CreateDynamic(
                    collider.ValueRO.Value.Value.MassProperties,
                    movementMass);
            }
        }
    }
}
