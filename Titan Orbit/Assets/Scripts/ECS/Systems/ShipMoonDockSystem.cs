using TitanOrbit.Core;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server-authoritative moon dock zone detection and landing progress for gem deposit UI.
    /// [TITAN-ORBIT] While fully landed, dock state latches until the player thrusts — the moon
    /// keeps orbiting the planet ring, so a pure world-space stillness check would clear landing
    /// after a few seconds (felt like the orbit ring "booting" the ship). Hull co-orbit attach
    /// lives in shared <see cref="ShipPhysicsDriveLogic"/> so client prediction matches.
    /// Fully-landed ships also ignore other friendly moon dock zones whose spheres briefly overlap
    /// when planet orbit rings cross — stealing the dock used to reset LandingProgress and replay
    /// the client grow/shrink land cinematic. Ships stowed in a planetary defense turret never
    /// accumulate dock state (pad parks under home-moon paths). MEGA hulls start landing when any
    /// part of the collider box is inside the moon orbit shell (pivot-only tests missed long ships).
    /// A new thrust press while fully landed starts a forced takeoff — <see cref="ShipPhysicsDriveLogic"/>
    /// drives the hull out of the moon orbit zone away from the planet; this system does not
    /// rewrite dock state during that window. Entering the friendly moon orbit zone starts the
    /// landing cinematic on that tick even if thrust is held, and matches moon velocity so
    /// flight speed cannot carry the hull back out. That held thrust stays cut until release.
    /// Runs before <see cref="GemDepositSystem"/> so deposit sees the latest dock flags.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(GemDepositSystem))]
    public partial struct ShipMoonDockSystem : ISystem
    {
        /// <summary>Seconds of in-zone cinematic after entry to reach LandingProgress = 1.</summary>
        const float LandingDurationSeconds = 1f;

        /// <summary>Slight expand of the authored dock shell so approach feels fair at the rim.</summary>
        const float MoonDockZoneMultiplier = 1.05f;

        /// <summary>Fallback hull radius when estimating dock zone size (matches legacy dock feel).</summary>
        const float ShipRadiusEstimate = 0.8f;

        /// <summary>
        /// Each server sim tick: update who is in a friendly moon dock zone, play the landing
        /// cinematic from the entry tick, latch fully-landed ships until thrust, and mirror moon
        /// orbital velocity so flight speed cannot carry the hull back out of the shell.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            float dt = SystemAPI.Time.DeltaTime;

            // --- Shared orbit clock for moon dock zone center ---
            // [TITAN-ORBIT] Dock sphere must sit on the same analytic pose as colliders / visuals.
            int hz = 0;
            if (SystemAPI.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                hz = tickRate.SimulationTickRate;
            double elapsed = SystemAPI.TryGetSingleton<NetworkTime>(out var networkTime)
                ? PlanetGemMoonOrbitClock.GetElapsedSeconds(networkTime, hz, includeTickFraction: false)
                : SystemAPI.Time.ElapsedTime;

            // Missing map period → skip moon dock this tick (never invent 1000).
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return;
            float approachDelayRequired = GemEconomyConstants.MoonLandingApproachDelaySeconds;

            foreach (var (shipTransform, shipInput, shipKinematics, shipState, moonDock, physicsVelocity, shipEntity) in SystemAPI
                         .Query<RefRO<LocalTransform>, RefRO<ShipInput>, RefRW<ShipKinematics>, RefRO<ShipState>, RefRW<ShipMoonDockState>, RefRW<PhysicsVelocity>>()
                         .WithAll<ShipTag>()
                         .WithEntityAccess())
            {
                // --- Dead / team-select: clear dock ---
                if (shipState.ValueRO.IsDead || shipState.ValueRO.AwaitingTeamSelection)
                {
                    moonDock.ValueRW = default;
                    continue;
                }

                // --- Planetary defense turret possession: never moon-dock ---
                // [TITAN-ORBIT] Stow parks the hull on the pad. Home moons sweeping that zone used
                // to accumulate LandingProgress and open Orbit Menu while the player was piloting.
                if (PlanetaryDefenseTurretControlLogic.IsControllingTurret(state.EntityManager, shipEntity))
                {
                    moonDock.ValueRW = default;
                    continue;
                }

                // --- Forced takeoff owns dock state until the hull leaves the orbit zone ---
                // [TITAN-ORBIT] DriveLogic starts/advances takeoff on predicted + server ticks.
                // Do not rewrite MoonPlanetId here or we wipe TakeoffPlanetId and recapture
                // the ship in the moon/planet sandwich.
                if (moonDock.ValueRO.IsTakingOff)
                    continue;

                // --- Held thrust is cut. A new press after landing is the leave. ---
                // [TITAN-ORBIT] Entering the zone used to require the stick to be up, and any
                // thrust mid-cinematic wiped the dock. A hold that started before landing stays
                // cut so the ship actually stays down. Release, then press, to take off.
                byte thrustCut = moonDock.ValueRO.ThrustCut;
                if (!shipInput.ValueRO.Thrust)
                    thrustCut = 0;
                else if (!moonDock.ValueRO.IsFullyLanded)
                    thrustCut = 1;

                if (shipInput.ValueRO.Thrust &&
                    moonDock.ValueRO.IsFullyLanded &&
                    thrustCut == 0)
                {
                    moonDock.ValueRW = new ShipMoonDockState
                    {
                        TakeoffPlanetId = moonDock.ValueRO.MoonPlanetId,
                        TakeoffProgress = 0f,
                    };
                    continue;
                }

                int landedPlanetId = moonDock.ValueRO.MoonPlanetId;
                float landingProgress = moonDock.ValueRO.LandingProgress;
                float approachDelay = moonDock.ValueRO.LandingApproachDelay;

                // [TITAN-ORBIT] Once fully landed, keep dock state even if the zone check flickers —
                // the moon moves every tick; attach in ShipPhysicsDriveLogic re-centers the hull.
                // A cut thrust hold is not an undock.
                bool thrustOrdersTakeoff = shipInput.ValueRO.Thrust && thrustCut == 0;
                bool fullyLandedLatch =
                    landedPlanetId != 0 &&
                    landingProgress >= GemEconomyConstants.MoonLandingCompleteThreshold &&
                    !thrustOrdersTakeoff;
                // A rim slip used to zero progress and make the hull fly back in.
                // Once the cinematic has started, keep it until it finishes.
                bool landingLatch =
                    landedPlanetId != 0 &&
                    landingProgress > 0.001f &&
                    !fullyLandedLatch &&
                    !thrustOrdersTakeoff;

                bool inMoonZone = false;
                float3 dockedMoonOrbitalVelocity = float3.zero;
                bool haveDockedMoonVelocity = false;

                if (shipState.ValueRO.Team != TeamId.None)
                {
                    // Tight MEGA collider box (half-extents). Regular ships leave this false
                    // and keep the pivot + 0.8 pad. mapW/mapH from MapStateSingleton.
                    bool megaHull = MegaShipCombatAim.TryGetOverlapBoxWorld(
                        state.EntityManager,
                        shipEntity,
                        shipTransform.ValueRO,
                        out float3 hullCenter,
                        out float2 hullHalfExtents,
                        out float hullYaw);
                    float3 zoneRef = megaHull ? hullCenter : shipTransform.ValueRO.Position;

                    foreach (var (planetState, planetTransform) in SystemAPI
                                 .Query<RefRO<PlanetState>, RefRO<LocalTransform>>()
                                 .WithAll<PlanetTag>())
                    {
                        // Friendly moons only — enemy / neutral moons never accept a dock.
                        if (planetState.ValueRO.Ownership != shipState.ValueRO.Team)
                            continue;

                        // --- Fully-landed planet lock ---
                        // [TITAN-ORBIT] Moons ride planet orbit rings. When two rings cross, another
                        // friendly moon's dock sphere can briefly contain this hull. Query order used
                        // to "steal" the dock: reset LandingProgress to 0, switch MoonPlanetId, then
                        // climb 0→1 again. Client scale is 24% docked vs full flight — that replay
                        // looked like the ship growing, shrinking, and re-landing on the moon while
                        // the orbit menu stayed open (UI soft-undock hysteresis). Thrust is the only
                        // intentional undock, so ignore every other moon until then.
                        if ((fullyLandedLatch || landingLatch) && planetState.ValueRO.PlanetId != landedPlanetId)
                            continue;

                        float planetSize = math.max(0.25f, planetTransform.ValueRO.Scale);
                        // [TITAN-ORBIT] Near-tile moon — same unwrap as motor attach / combat.
                        // MEGA: unwrap next to the collider center so a long hull across a seam
                        // still sees the moon copy nearest the part that can enter the zone.
                        float3 moonPos = PlanetOrbitMath.GetMoonWorldPositionNear(
                            zoneRef,
                            planetTransform.ValueRO.Position,
                            planetSize,
                            planetState.ValueRO.PlanetLevel,
                            planetState.ValueRO.PlanetId,
                            elapsed,
                            mapW,
                            mapH);

                        bool inThisMoon = IsInMoonOrbitDockZone(
                            megaHull,
                            shipTransform.ValueRO,
                            hullCenter,
                            hullHalfExtents,
                            hullYaw,
                            moonPos,
                            mapW,
                            mapH,
                            planetSize,
                            planetState.ValueRO.IsHomePlanet);

                        // Latch path: still resolve orbital velocity for the docked planet even if
                        // the hull briefly sits outside the zone (attach runs next drive tick).
                        bool isLatchedPlanet = (fullyLandedLatch || landingLatch) &&
                                               planetState.ValueRO.PlanetId == landedPlanetId;
                        if (!inThisMoon && !isLatchedPlanet)
                            continue;

                        // A real departure is farther than a shield-rim yeet. Drop the
                        // cinematic so a ship that left the moon is not dragged back.
                        if (isLatchedPlanet && !inThisMoon && !fullyLandedLatch)
                        {
                            float away = ToroidalMapEcs.ToroidalDistance(zoneRef, moonPos, mapW, mapH);
                            float zone = PlanetGemMoonMath.GetMoonDockZoneRadiusWorld(
                                planetSize,
                                planetState.ValueRO.IsHomePlanet,
                                ShipRadiusEstimate,
                                MoonDockZoneMultiplier);
                            if (away > zone + 6f)
                            {
                                landingLatch = false;
                                continue;
                            }
                        }

                        if (inThisMoon)
                            inMoonZone = true;

                        // Planet switch only during approach — never after the fully-landed latch.
                        // (The latch skip above already blocks other moons; this guards progress.)
                        if (!fullyLandedLatch &&
                            landedPlanetId != 0 &&
                            landedPlanetId != planetState.ValueRO.PlanetId)
                        {
                            landingProgress = 0f;
                            approachDelay = 0f;
                        }

                        landedPlanetId = planetState.ValueRO.PlanetId;
                        dockedMoonOrbitalVelocity = PlanetOrbitMath.GetMoonOrbitalVelocity(
                            planetSize,
                            planetState.ValueRO.PlanetLevel,
                            planetState.ValueRO.PlanetId,
                            elapsed);
                        haveDockedMoonVelocity = true;

                        // --- Landing cinematic starts the tick the hull enters ---
                        // [TITAN-ORBIT] Speed used to have to fall under a cap, then a stillness
                        // delay, before this ramp. A moving hull now starts immediately. Progress
                        // still climbs 0→1 over LandingDurationSeconds so the client shrink-to-
                        // surface animation has a ramp to follow. Snapping to 1 skipped that
                        // cinematic and left the hull on its flight velocity. Held thrust does
                        // not cancel this. Once fully landed, do not touch progress.
                        if ((inThisMoon || (isLatchedPlanet && landingLatch)) &&
                            landingProgress < GemEconomyConstants.MoonLandingCompleteThreshold)
                        {
                            approachDelay = approachDelayRequired;
                            landingProgress = math.min(1f, landingProgress + dt / LandingDurationSeconds);
                        }

                        break;
                    }
                }

                // --- Leave zone: clear unless a landing is already underway ---
                // If the latched planet vanished from the world, drop dock so we cannot soft-lock.
                bool keepDock = haveDockedMoonVelocity && (fullyLandedLatch || landingLatch);
                if (!inMoonZone && !keepDock)
                {
                    landedPlanetId = 0;
                    landingProgress = 0f;
                    approachDelay = 0f;
                }

                // No dock id until the hull is inside and the landing above has committed.
                if (!fullyLandedLatch && landingProgress <= 0f && approachDelay <= 0f)
                    landedPlanetId = 0;

                // --- Landing or landed: match the moon so flight speed cannot carry us out ---
                // [TITAN-ORBIT] This used to run only at progress = 1. During the cinematic the
                // hull kept its entry velocity, flew through the shell, and the client never
                // had a parked ship to animate onto the surface.
                if (landedPlanetId != 0 &&
                    landingProgress > 0f &&
                    haveDockedMoonVelocity)
                {
                    if (landingProgress >= GemEconomyConstants.MoonLandingCompleteThreshold)
                        approachDelay = approachDelayRequired;
                    physicsVelocity.ValueRW = new PhysicsVelocity
                    {
                        Linear = dockedMoonOrbitalVelocity,
                        Angular = float3.zero,
                    };
                    var kin = shipKinematics.ValueRO;
                    kin.Velocity = dockedMoonOrbitalVelocity;
                    shipKinematics.ValueRW = kin;
                }

                moonDock.ValueRW = new ShipMoonDockState
                {
                    MoonPlanetId = landedPlanetId,
                    LandingProgress = landingProgress,
                    LandingApproachDelay = approachDelay,
                    TakeoffPlanetId = 0,
                    TakeoffProgress = 0f,
                    ThrustCut = thrustCut,
                };
            }
        }

        /// <summary>
        /// True when any part of the ship is inside this moon's orbit / dock shell.
        /// MEGA hulls use the tight yaw-aligned collider box against the drawn orbit
        /// zone (mapW/mapH from <see cref="ToroidalMapEcs"/>). Regular ships keep the
        /// legacy pivot + 0.8 radius pad.
        /// </summary>
        /// <param name="megaHull">True when <see cref="MegaShipCombatAim.TryGetHitBoxWorld"/> succeeded.</param>
        /// <param name="shipXf">Ship transform (pivot used for regular ships).</param>
        /// <param name="hullCenter">MEGA collider center already unwrapped with the moon.</param>
        /// <param name="hullHalfExtents">MEGA XZ half-extents in world units.</param>
        /// <param name="hullYaw">MEGA yaw around Y (radians).</param>
        /// <param name="moonPos">Moon center already placed on the near tile.</param>
        /// <param name="mapW">Toroidal map width from <c>MapStateSingleton</c>.</param>
        /// <param name="mapH">Toroidal map height from <c>MapStateSingleton</c>.</param>
        /// <param name="planetSize">Planet uniform scale (moon radius input).</param>
        /// <param name="isHomePlanet">Homeworlds use a larger moon / dock shell.</param>
        static bool IsInMoonOrbitDockZone(
            bool megaHull,
            in LocalTransform shipXf,
            float3 hullCenter,
            float2 hullHalfExtents,
            float hullYaw,
            float3 moonPos,
            float mapW,
            float mapH,
            float planetSize,
            bool isHomePlanet)
        {
            if (megaHull)
            {
                // Drawn moon orbit shell — no 0.8 pad and no 1.05 rim expand. The tight
                // hull box must actually reach that disc (any part inside starts landing).
                float zoneRadius = PlanetGemMoonMath.GetMoonVisualShellOuterRadiusWorld(
                    planetSize, isHomePlanet);
                float3 moonNear = hullCenter + ToroidalMapEcs.ShortestOffsetXZ(hullCenter, moonPos, mapW, mapH);
                float hullDist = BulletCollision.DistanceToOrientedBoxXZ(
                    moonNear, hullCenter, hullHalfExtents, hullYaw);
                return hullDist <= zoneRadius;
            }

            float paddedZone = PlanetGemMoonMath.GetMoonDockZoneRadiusWorld(
                planetSize,
                isHomePlanet,
                ShipRadiusEstimate,
                MoonDockZoneMultiplier);
            float dist = ToroidalMapEcs.ToroidalDistance(shipXf.Position, moonPos, mapW, mapH);
            return dist <= paddedZone;
        }
    }
}
