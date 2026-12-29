using TitanOrbit.Data;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Syncs each ship's <see cref="PhysicsMass"/> from gameplay mass
    /// (hull mass, current gems, current people) before thrust runs.
    /// Hulls stay kinematic. The shared tick integrates flight and ship-vs-ship.
    /// A dynamic solver hit only moves the local ship, because the other ship has
    /// no physics body on the client, and the server correction then fights it.
    /// [NETCODE] Server and client must use identical mass during owner prediction.
    /// <see cref="ShipPhysicsDriveLogic"/> and the bounce tick use the same total.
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

            foreach (var (motor, shipState, physicsMass, collider, entity) in SystemAPI
                         .Query<RefRO<ShipMotorConfig>, RefRO<ShipState>,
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

                // Titans use the same line. Their weight is in HullMassReference already.
                float shipMass = ShipMassLogic.ComputeShipMass(
                    ShipMassLogic.ResolveHullMass(
                        motor.ValueRO.HullMassReference, motor.ValueRO.Mass),
                    shipState.ValueRO.CurrentGems,
                    shipState.ValueRO.CurrentPeople);
                physicsMass.ValueRW = PhysicsMass.CreateDynamic(
                    collider.ValueRO.Value.Value.MassProperties,
                    shipMass);
            }
        }
    }
}
