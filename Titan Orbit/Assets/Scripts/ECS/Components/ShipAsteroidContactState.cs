using Unity.Mathematics;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Per-ship cache of the latest ship↔asteroid contact. Written after physics by
    /// <see cref="ShipAsteroidContactFrictionSystem"/> and read on the <b>next</b> fixed step:
    /// <see cref="ShipPhysicsDriveLogic"/> slows the turn, and the tick solve does not count a
    /// grind as a new ram.
    /// <para>
    /// [NETCODE] <see cref="InContact"/> changes the next tick, so it is sent to the owner with
    /// the pose it belongs to. When it was not, every rollback replayed its first tick with the
    /// newest flag instead of the old one, and a grinding ship snapped back. Any other field the
    /// motor starts to read must be ghosted too. Asteroid fields are cleared
    /// every physics tick before contacts are read. Ship↔ship fields are written by the deterministic
    /// tick and kept across that clear. Only <see cref="ShipRemoteMotorSystem"/> reads them,
    /// to keep a remote's position correction from stepping through the other hull.
    /// The motor must not act on them: they are not ghosted, and the other
    /// ship moves, so speed toward it is often correct. Unity Physics does not solve ship pairs.
    /// </para>
    /// </summary>
    [GhostComponent(SendTypeOptimization = GhostSendType.OnlyPredictedClients)]
    public struct ShipAsteroidContactState : IComponentData
    {
        /// <summary>
        /// 1 when a ship↔asteroid collision event fired this physics step; 0 otherwise.
        /// Drive reads the previous step's value (events run after drive) to slow yaw
        /// while the covering box is still touching. Ghosted to the owning client.
        /// </summary>
        [GhostField] public byte InContact;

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
        /// step does not mark the hull as touching a rock it just destroyed.
        /// Cleared at the end of friction. Not ghosted.
        /// </summary>
        public byte PunchThrough;
    }
}
