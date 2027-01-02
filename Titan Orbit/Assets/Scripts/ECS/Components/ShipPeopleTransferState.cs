using Unity.Entities;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-only accumulator state for people transport between planets. Tracks orbit dwell time,
    /// fractional load/unload progress, and inbound (planet→ship) crew still in flight.
    /// Unload debits <see cref="ShipState.CurrentPeople"/> at dispatch — this component does not
    /// reserve outbound crew. Not ghost-serialized; clients show floats via transport VFX.
    /// </summary>
    public struct ShipPeopleTransferState : IComponentData
    {
        // --- Type members ---
        /// <summary>Seconds the ship has remained in orbit at the current planet.</summary>
        public float OrbitDwellSeconds;

        /// <summary>PlanetId where dwell timer is accumulating; 0 when not in a tracked orbit.</summary>
        public int LastOrbitPlanetId;

        /// <summary>
        /// Inbound crew still flying planet→ship (load). Counts against ship capacity until
        /// <see cref="PeopleTransportSimulationSystem"/> delivers or returns/destroys the transport.
        /// Unload does not use this — ship <see cref="ShipState.CurrentPeople"/> drops at dispatch.
        /// </summary>
        public float PeopleInTransit;

        /// <summary>
        /// Fractional accumulator toward the next load batch.
        /// Ideal batch size is <c>shipLevel × planetLevel</c> people in one packed sphere.
        /// When surplus above the 50% reserve is smaller, dispatch still fires a partial amount
        /// (often +1) so multiple orbiting ships can share trickle people.
        /// </summary>
        public float LoadAccumulator;

        /// <summary>
        /// <see cref="Unity.Core.TimeData.ElapsedTime"/> when the next unload transport may launch.
        /// 0 means right away. Set after each launch from
        /// <see cref="TitanOrbit.Simulation.PeopleTransportMath.GetUnloadIntervalSeconds"/>, so a big
        /// transport is followed by a longer wait.
        /// <para>
        /// [TITAN-ORBIT] Deliberately <b>not</b> cleared when the orbit dwell resets. Otherwise a pilot
        /// could tap thrust, wait out the short dwell, and launch the next big transport early.
        /// Not scaled by transfer-speed cards.
        /// </para>
        /// </summary>
        public float NextUnloadTime;

        /// <summary>
        /// Last load combine cap (<c>shipLevel × planetLevel</c>). Partial inbound
        /// spheres grow an existing escort until this size.
        /// </summary>
        public int LastLoadCombineMax;

        /// <summary>
        /// Latched for this parked dwell: 0 none, 1 load, 2 unload.
        /// Once load is chosen, stay on load for the rest of this dwell.
        /// Once unload is chosen, this dwell does not flip into a load — the 49%
        /// garrison buffer would be undone by packing the same people back aboard.
        /// Cleared with the dwell when the ship leaves, thrusts, or changes planet.
        /// </summary>
        public byte TransferDirection;
    }

    /// <summary>Values for <see cref="ShipPeopleTransferState.TransferDirection"/>.</summary>
    public static class PeopleTransferDirection
    {
        public const byte None = 0;
        public const byte Load = 1;
        public const byte Unload = 2;
    }
}
