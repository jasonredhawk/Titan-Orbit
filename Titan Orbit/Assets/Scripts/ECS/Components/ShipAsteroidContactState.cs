using Unity.Mathematics;
using Unity.Entities;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Per-ship cache of the latest same-tile ship↔asteroid contact normal from Unity Physics
    /// collision events. Written after Export by <see cref="ShipAsteroidContactFrictionSystem"/>;
    /// read on the <b>next</b> fixed step by <see cref="ShipPhysicsDriveLogic"/> so the motor
    /// cannot re-accelerate into the rock (progressive grind penetration).
    /// <para>
    /// [TITAN-ORBIT] Not ghosted — local predicted / server sim only. Asteroid fields are cleared
    /// every physics tick before events run. Ship↔ship fields are written by the deterministic
    /// tick and kept across that clear. Only <see cref="ShipRemoteMotorSystem"/> reads them,
    /// to keep a remote's position correction from stepping through the other hull.
    /// The motor must not act on them: they are not restored on rollback, and the other
    /// ship moves, so speed toward it is often correct. Unity Physics does not solve ship pairs.
    /// </para>
    /// </summary>
    public struct ShipAsteroidContactState : IComponentData
    {
        /// <summary>
        /// 1 when a ship↔asteroid collision event fired this physics step; 0 otherwise.
        /// Drive reads the previous step's value (events run after drive) to reject
        /// inward thrust and to slow yaw while the covering box is still touching.
        /// </summary>
        public byte InContact;

        /// <summary>
        /// 1 when the deterministic tick found a ship↔ship contact. Read by the client's
        /// remote position correction only. The motor and the camera ignore it.
        /// </summary>
        public byte InContactHull;

        /// <summary>
        /// Unit XZ normal that separates this hull from the other ship.
        /// Valid only when <see cref="InContactHull"/> is 1. Summed across contacts, then normalized.
        /// </summary>
        public float3 HullOutwardNormal;

        /// <summary>
        /// Unit XZ normal pointing from the asteroid toward the ship (separation direction).
        /// Valid only when <see cref="InContact"/> is 1.
        /// </summary>
        public float3 OutwardNormal;

        /// <summary>
        /// 1 for the rest of this physics step when the ship is punching through an asteroid
        /// (remaining health &lt; collision damage). Set by bounce, read by friction so this
        /// step does not stick the hull or arm next tick's inward-velocity reject.
        /// Cleared at the end of friction. Not ghosted.
        /// </summary>
        public byte PunchThrough;
    }
}
