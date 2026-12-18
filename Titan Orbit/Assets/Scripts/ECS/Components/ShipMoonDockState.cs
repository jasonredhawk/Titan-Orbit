using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// [NETCODE] Replicated moon landing progress for a ship. Updated server-side by
    /// <see cref="ShipMoonDockSystem"/> each fixed step. [TITAN-ORBIT] LandingProgress reaches 1 when
    /// the ship is fully docked and gem deposit / orbit store actions are allowed. While fully
    /// landed, dock latches until thrust — the hull co-orbits via <see cref="ShipPhysicsDriveLogic"/>
    /// so the moving moon cannot clear the zone. A thrust hold that enters the zone is cut
    /// until the key is released (<see cref="ThrustCut"/>). A new thrust press after that
    /// starts a forced takeoff (<see cref="TakeoffPlanetId"/>) out of the moon orbit zone.
    /// Ghost-serialized so clients show landing UI and dock cinematics without reading raw sim
    /// in MonoBehaviour.
    /// </summary>
    public struct ShipMoonDockState : IComponentData
    {
        // --- Type members ---
        /// <summary>
        /// [TITAN-ORBIT] <see cref="PlanetState.PlanetId"/> of the moon being approached or landed on;
        /// 0 when the ship is not in a docking sequence.
        /// </summary>
        [GhostField] public int MoonPlanetId;

        /// <summary>
        /// [TITAN-ORBIT] 0–1 landing cinematic. Starts the tick the hull enters a friendly
        /// moon orbit zone, including while it is still moving, and reaches 1 when that
        /// cinematic finishes. Orbit store and deposit require progress near 1.
        /// </summary>
        [GhostField] public float LandingProgress;

        /// <summary>
        /// [TITAN-ORBIT] Latched to <see cref="GemEconomyConstants.MoonLandingApproachDelaySeconds"/>
        /// when the landing cinematic starts so clients play the dock animation immediately.
        /// Not a stillness timer.
        /// </summary>
        [GhostField] public float LandingApproachDelay;

        /// <summary>
        /// [TITAN-ORBIT] Planet id while the motor is forcing the hull out of this moon's
        /// orbit zone (away from the planet). 0 when not taking off.
        /// </summary>
        [GhostField] public int TakeoffPlanetId;

        /// <summary>
        /// [TITAN-ORBIT] 0–1 takeoff progress along the outward ray. Reaches 1 when the hull
        /// is outside the moon orbit zone; bank presentation holds neutral until then.
        /// </summary>
        [GhostField] public float TakeoffProgress;

        /// <summary>
        /// 1 while a thrust hold that began before landing is still down. Takeoff waits
        /// until this clears, so holding the key through the zone cannot launch the ship
        /// at the end of the cinematic. 0 after release.
        /// </summary>
        [GhostField] public byte ThrustCut;

        /// <summary>
        /// True when this ship is fully docked on a gem moon. Same gate as bullet / ram immunity
        /// and planetary-defense targeting (do not acquire landed hulls).
        /// </summary>
        public bool IsFullyLanded =>
            MoonPlanetId != 0 &&
            LandingProgress >= GemEconomyConstants.MoonLandingCompleteThreshold;

        /// <summary>
        /// True while thrust-to-leave is forcing the hull out of the moon orbit zone.
        /// </summary>
        public bool IsTakingOff => TakeoffPlanetId != 0;

        /// <summary>
        /// Reads <see cref="ShipMoonDockState"/> when present and reports
        /// <see cref="IsFullyLanded"/>. False when the component is missing.
        /// </summary>
        public static bool IsFullyLandedOnMoon(EntityManager em, Entity ship)
        {
            if (!em.HasComponent<ShipMoonDockState>(ship))
                return false;
            return em.GetComponentData<ShipMoonDockState>(ship).IsFullyLanded;
        }
    }
}
