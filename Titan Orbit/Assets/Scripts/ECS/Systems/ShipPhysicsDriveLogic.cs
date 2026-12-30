using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using RuntimeTriangle = TitanOrbit.Simulation.PlanetConnectionGraphLogic.RuntimeTriangle;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Shared Starblast-style planar motor for server authority and client owner prediction.
    /// [NETCODE] Identical math on both worlds inside PredictedFixedStepSimulationSystemGroup —
    /// same inputs must produce the same velocity/yaw so reconciliation stays quiet.
    /// [PHYSICS] Drive <b>adds</b> thrust / brakes to the previous step's
    /// <see cref="PhysicsVelocity.Linear"/> (the solver bounce). Holding thrust always
    /// ends the tick at or under MaxSpeed — keeping the previous magnitude used to
    /// ratchet cruise up to the 3× safety ceiling (speedometer 3 / overdrive 4, hull at 7–9).
    /// Ram overspeed still bleeds only while thrust is released.
    /// Unity Physics then integrates position and resolves hull contacts.
    /// [TITAN-ORBIT] Also detects planet orbit rings (ship pivot vs the annulus, toroidal),
    /// blends passive orbit
    /// velocity when coasting, writes <see cref="ShipOrbitState"/> for people-transport dwell /
    /// HUD, latches friendly-triangle speed
    /// (<c>1 + 0.05 × homePlanetLevel</c> — not a ship MovementSpeed attribute) via
    /// <see cref="ShipTerritoryBoostLatch"/>, and OVERDRIVE via ghosted
    /// <see cref="ShipState.OverdriveLockout"/> (<see cref="ShipOverdriveTuning.StepLockout"/>):
    /// burst = Shift ∧ Thrust ∧ energy &gt; 0 ∧ ¬lockout; lockout sets at energy 0 and clears at
    /// ≥25% MaxEnergy (or Shift release). The same burst is written to ghosted
    /// <see cref="ShipState.OverdriveBurstActive"/> so remote clients can show team-colored
    /// nozzle smoke. Normal RMB thrust is free. When the cruise cap drops
    /// (OVERDRIVE ends or the territory latch expires), leftover boost speed snaps down by that
    /// drop so the return to cruise is immediate — ram overspeed above the old cap still decays.
    /// Drain rate = <see cref="ShipMotorConfig.ThrustEnergyDrainPerSecond"/>
    /// (ExtraSpeedEnergyDrain summed across engines).
    /// MEGA hulls never engage overdrive. Shift locks MEGA yaw only (heading stays
    /// put while the mouse moves) while the guns auto-target. Regular hulls
    /// keep turning toward the cursor and still burst. Their guns follow
    /// Game Manager → Regular Ships — Guns: Forward stays on the nose, Point
    /// ghosts the mouse point while thrusting and while gliding, as long as that
    /// point is in front of the hull.
    /// Live mass tax (<see cref="ShipMobilityResolution"/>) converts untaxed motor
    /// baselines into MaxSpeed / accel / turn from current gems/people + hull mass.
    /// Mass also weakens the space brakes. Titans feel it in accel and brakes only.
    /// Thrust into a rock is not blocked here. <see cref="ShipDeterministicTickSystem"/> stops the
    /// hull on the surface in the same tick.
    /// While <see cref="ShipAsteroidContactState"/> reports contact from the previous physics
    /// step, yaw is slower: the covering box is not a circle, so a free turn
    /// sweeps the hull into the rock and the contact solve then shoves the pivot. Turn stays
    /// possible; it is just heavier until the hull separates. Ship↔ship contact does neither:
    /// the impulse solve in <see cref="ShipDeterministicTickSystem"/> alone owns that result.
    /// Paired with <see cref="ShipPhysicsDriveSystem"/> and
    /// <see cref="ShipClientPredictedPhysicsDriveSystem"/>.
    /// </summary>
    public static class ShipPhysicsDriveLogic
    {
        /// <summary>
        /// Hard speed limit as a multiple of the current MaxSpeed. Recoil, bullet hits, and
        /// rams can exceed MaxSpeed, never this.
        /// </summary>
        internal const float ExplosiveCeilingMul = 3f;

        /// <summary>
        /// Raw PIT mult must exceed this to count as "inside" (avoids float noise around 1.0).
        /// </summary>
        const float TerritoryBoostInsideEpsilon = 1.001f;

        /// <summary>
        /// Extra gap so attach sits outside the PhysX covering hull (matches
        /// <c>PhysicsStep.CollisionTolerance</c>). Without this the pad embeds the box in the
        /// moon and the solver shoves ~0.5 each tick (landed poseD 0.43–0.66).
        /// </summary>
        const float MoonAttachColliderClearance = 0.15f;

        /// <summary>
        /// Fraction of taxed turn rate kept while the previous step reported asteroid
        /// contact. 0.4 means the nose slews at 40% of free-flight speed.
        /// Yaw is written on the transform before the contact solve, so a full-rate
        /// turn of the covering box digs a corner in and the solve answers with a
        /// translation shove. Slowing the turn shrinks that sweep. Raise toward 1
        /// if grinding turns feel stuck; lower if the hull still walks while spinning.
        /// </summary>
        public const float ContactTurnRateScale = 0.4f;

        /// <summary>
        /// Applies player input before <see cref="Unity.Physics.Systems.PhysicsSystemGroup"/>.
        /// Starts from the previous physics step's linear velocity so ship↔ship and asteroid
        /// bounces carry forward; thrust is added on top (GameObject AddForce style).
        /// </summary>
        /// <param name="input">Predicted ship input for this tick.</param>
        /// <param name="motor">Designer motor caps (thrust, max speed, turn rate).</param>
        /// <param name="moonDock">
        /// Moon landing progress — co-orbits moon surface when fully landed without thrust.
        /// Thrust while fully landed writes takeoff fields and <see cref="ShipMoonTakeoffLogic"/>
        /// owns the motor until the hull is outside the moon orbit zone.
        /// </param>
        /// <param name="shipState">Death / team-select / mass contributors (HP, gems).</param>
        /// <param name="physicsVelocity">Read/write linear velocity handed to Unity Physics.</param>
        /// <param name="hitPush">
        /// Part of that velocity that came from bullet hits (<see cref="ShipKinematics.HitPush"/>).
        /// Fades here on its own. The engine curves and the orbit ring only see the rest.
        /// </param>
        /// <param name="physicsDamping">Cleared so package damping cannot fight motor curves.</param>
        /// <param name="transform">Position (read) and yaw (write); position integration is physics-owned.</param>
        /// <param name="orbitState">Replicated orbit ring context for HUD and people transports.</param>
        /// <param name="territoryLatch">Sticky friendly-triangle mult (client + server, not ghosted).</param>
        /// <param name="asteroidContact">
        /// Previous physics step's ship↔asteroid contact (from collision events). While in contact
        /// the hull turns slower.
        /// </param>
        /// <param name="planets">Main-thread planet snapshots shared by all ships this tick.</param>
        /// <param name="dt">Fixed prediction step delta time.</param>
        /// <param name="mapW">Toroidal map width.</param>
        /// <param name="mapH">Toroidal map height.</param>
        /// <param name="elapsedSeconds">
        /// Shared moon orbit clock (<c>PlanetGemMoonOrbitClock</c> / ServerTick seconds) for moon
        /// dock attach / takeoff phase and territory sticky expiry.
        /// </param>
        /// <param name="territoryTriangles">Baked planet-center triangles for friendly speed boost; may be empty.</param>
        /// <param name="homeLevelByTeam">Home planet level indexed by <c>TeamId</c> byte (length ≥ 6).</param>
        /// <param name="massPerGem">From <see cref="ShipCargoMobilitySettings"/> — cargo → totalMass.</param>
        /// <param name="massPerPerson">Cargo people → totalMass.</param>
        /// <param name="massPerComponentSize">Multiplier on hull mass (HullMassReference) → totalMass.</param>
        /// <param name="speedWeightPerMass">Subtract from MaxSpeed per unit totalMass.</param>
        /// <param name="accelSlowdownPerMass">Accel is divided by <c>1 + totalMass × this</c>.</param>
        /// <param name="turnWeightPerMass">
        /// Yaw lost per unit totalMass, in degrees per second (same unit as motor RotationSpeed).
        /// </param>
        /// <param name="minSpeed">Floor after subtractive MaxSpeed tax.</param>
        /// <param name="minAccel">Floor after the accel slowdown.</param>
        /// <param name="minTurn">Floor after subtractive turn tax, in degrees per second.</param>
        /// <param name="brakeDeceleration">
        /// Authored space-brake deceleration from <see cref="ShipMassLogic.ResolveBrakeDeceleration()"/>,
        /// copied on the main thread. Burst cannot read the ScriptableObject cache.
        /// This ship's mass is applied to it below.
        /// </param>
        /// <param name="brakeSlowdownPerMass">Brakes are divided by <c>1 + totalMass × this</c>.</param>
        /// <param name="hitPushKeep">
        /// Fraction of <paramref name="hitPush"/> left after this step, from
        /// <see cref="ShipBulletRecoilLogic.ResolveHitPushKeep"/>.
        /// </param>
        /// <param name="skipMassTax">
        /// True for MEGA hulls — keep chassis speed / turn. Accel and brakes still feel mass.
        /// </param>
        /// <param name="isMegaShip">
        /// True while <see cref="MegaShipState.IsMega"/>. Disables overdrive and treats
        /// Shift as a heading lock instead of a speed burst. A non-zero
        /// <see cref="ShipInput.MovePlanarDir"/> is an AI flight heading:
        /// the hull yaws toward that, and the guns stay on the aim point.
        /// Humans leave that heading at zero, so a regular ship still yaws
        /// toward the cursor.
        /// </param>
        /// <param name="shipPhysicsRadius">Live PhysX covering radius for moon-dock attach only.</param>
        /// <param name="pointGuns">
        /// True when Game Manager regular-ship guns are Point. Writes the aim
        /// point so each muzzle can converge on the cursor or bot target while
        /// thrusting and while gliding. A point behind the nose clears it so
        /// barrels stay forward. False keeps barrels on the nose.
        /// </param>
        /// <param name="shipHullHalfExtents">
        /// World XZ half-size of the live covering box from
        /// <see cref="MeasurePhysicsHullHalfExtentsXZ"/>. Decides when the hull touches a
        /// friendly moon zone. Zero (no collider yet) uses the presentation radius.
        /// </param>
        public static void Step(
            in ShipInput input,
            in ShipMotorConfig motor,
            ref ShipMoonDockState moonDock,
            ref ShipState shipState,
            ref PhysicsVelocity physicsVelocity,
            ref float3 hitPush,
            ref PhysicsDamping physicsDamping,
            ref LocalTransform transform,
            ref ShipOrbitState orbitState,
            ref ShipTerritoryBoostLatch territoryLatch,
            in ShipAsteroidContactState asteroidContact,
            in NativeArray<PlanetMotorSnapshot> planets,
            float dt,
            float mapW,
            float mapH,
            double elapsedSeconds,
            in NativeArray<RuntimeTriangle> territoryTriangles,
            in NativeArray<int> homeLevelByTeam,
            float massPerGem,
            float massPerPerson,
            float massPerComponentSize,
            float speedWeightPerMass,
            float accelSlowdownPerMass,
            float turnWeightPerMass,
            float minSpeed,
            float minAccel,
            float minTurn,
            float brakeDeceleration,
            float brakeSlowdownPerMass,
            float hitPushKeep,
            bool skipMassTax = false,
            bool isMegaShip = false,
            float shipPhysicsRadius = -1f,
            bool pointGuns = false,
            float2 shipHullHalfExtents = default)
        {
            // --- Guard: fixed-step dt only ---
            if (dt <= 0f)
                return;

            // --- Dead / team select: freeze the hull ---
            // ShipDeathColliderSystem drops the physics hull while IsDead so this
            // frozen body does not stay solid after the mesh explodes.
            if (shipState.IsDead || shipState.AwaitingTeamSelection)
            {
                physicsVelocity = PhysicsVelocity.Zero;
                hitPush = float3.zero;
                physicsDamping = default;
                orbitState = default;
                ClearTerritoryBoostLatch(ref territoryLatch);
                shipState.OverdriveLockout = false;
                shipState.OverdriveBurstActive = false;
                return;
            }

            // --- Forced moon takeoff (a new thrust press while fully landed, or already departing) ---
            // [TITAN-ORBIT] Exit along planet→moon (away from the planet) so the hull cannot
            // stall between the moon and the planet orbit ring. Bank visuals hold 0 until
            // TakeoffPlanetId clears (outside the drawn orbit zone). A thrust hold that
            // entered the zone is cut until release, so it cannot launch at the end of landing.
            if (!input.Thrust)
                moonDock.ThrustCut = 0;
            else if (!moonDock.IsFullyLanded)
                moonDock.ThrustCut = 1;
            bool startMoonTakeoff =
                moonDock.IsFullyLanded &&
                input.Thrust &&
                moonDock.ThrustCut == 0;
            if (moonDock.IsTakingOff || startMoonTakeoff)
            {
                if (!moonDock.IsTakingOff)
                {
                    moonDock.TakeoffPlanetId = moonDock.MoonPlanetId;
                    moonDock.TakeoffProgress = 0f;
                    moonDock.MoonPlanetId = 0;
                    moonDock.LandingProgress = 0f;
                    moonDock.LandingApproachDelay = 0f;
                }

                if (ShipMoonTakeoffLogic.TryApply(
                        ref moonDock,
                        ref transform,
                        ref physicsVelocity,
                        in planets,
                        dt,
                        mapW,
                        mapH,
                        elapsedSeconds,
                        shipPhysicsRadius))
                {
                    hitPush = float3.zero;
                    physicsDamping = default;
                    orbitState = default;
                    ClearTerritoryBoostLatch(ref territoryLatch);
                    shipState.OverdriveLockout = false;
                    shipState.OverdriveBurstActive = false;
                    return;
                }
            }

            // --- Landed moon dock — co-orbit the moon until thrust undocks ---
            // [TITAN-ORBIT] Moons ride the planet orbit ring every tick. Zeroing world velocity here
            // (old behavior) left the hull parked while the moon drifted away → dock zone cleared
            // → takeoff loop that felt like the ring "booting" the ship. Instead we pin the hull to
            // the moon surface and match moon orbital velocity so Physics integration keeps pace.
            // ShipMoonDockSystem owns LandingProgress; this motor runs on server + predicted client.
            if (moonDock.IsFullyLanded &&
                (!input.Thrust || moonDock.ThrustCut != 0))
            {
                ApplyMoonDockAttach(
                    moonDock.MoonPlanetId,
                    ref transform,
                    ref physicsVelocity,
                    in planets,
                    mapW,
                    mapH,
                    elapsedSeconds,
                    ResolveMoonAttachHullRadius(shipPhysicsRadius, transform));
                hitPush = float3.zero;
                physicsDamping = default;
                orbitState = default;
                ClearTerritoryBoostLatch(ref territoryLatch);
                shipState.OverdriveLockout = false;
                shipState.OverdriveBurstActive = false;
                return;
            }

            // --- One ship mass: hull from stats + cargo aboard right now ---
            // Orbit alignment, the tax, and the brakes below all use it.
            float movementMass = ShipMassLogic.ComputeShipMass(
                ShipMassLogic.ResolveHullMass(motor.HullMassReference, motor.Mass),
                shipState.CurrentGems,
                shipState.CurrentPeople,
                massPerGem,
                massPerPerson,
                massPerComponentSize);

            // --- Live mass tax (chassis baselines on the motor, minus what this mass costs) ---
            // [TITAN-ORBIT] MaxSpeed / EngineThrust / RotationSpeed are chassis pre-tax values from
            // ShipStatApplyLogic. Collecting cargo updates Speed/Accel/Turn every tick.
            // RotationSpeed, turnWeight, and minTurn are all degrees per second.
            // Titans keep chassis speed / turn, and only their accel drops with mass.
            ShipMobilityResolution.TaxedMotorStats taxed = ShipMobilityResolution.ApplyMassTaxBurst(
                motor.MaxSpeed,
                motor.EngineThrust,
                motor.RotationSpeed,
                movementMass,
                speedWeightPerMass,
                accelSlowdownPerMass,
                turnWeightPerMass,
                minSpeed,
                minAccel,
                minTurn,
                skipMassTax);

            float rotationSpeed = taxed.RotationSpeed;
            // [TITAN-ORBIT] Contact from the previous solve. Drive runs before this
            // tick's bounce, so the flag is one step old.
            rotationSpeed *= ContactTurnScale(in asteroidContact);

            // --- Yaw: dt-capped slerp toward aim (never snap to mouse in one frame) ---
            // [TITAN-ORBIT] MEGA + Shift with no flight heading: lock the hull.
            // Humans leave MovePlanarDir at zero. An AI titan writes the direction
            // it is flying there, so the hull still yaws while the turrets track
            // AimPlanarDir through a full circle. A regular AI fight writes the
            // same heading so Point-mode guns can stay on the lead while the
            // hull thrusts around it. Contact resistance is already in rotationSpeed.
            bool splitFlight = math.lengthsq(input.MovePlanarDir) > 0.01f;
            if (isMegaShip && input.Overdrive)
            {
                if (splitFlight)
                {
                    AimWorldPoint(in transform.Position, in transform.Rotation, in input.MovePlanarDir, out float2 flightXz);
                    TryRotateTowardAim(ref transform, in flightXz, rotationSpeed, dt);
                }
            }
            else if (splitFlight)
            {
                AimWorldPoint(in transform.Position, in transform.Rotation, in input.MovePlanarDir, out float2 flightXz);
                TryRotateTowardAim(ref transform, in flightXz, rotationSpeed, dt);
            }
            else
            {
                AimWorldPoint(in transform.Position, in transform.Rotation, in input.AimPlanarDir, out float2 aimWorldXz);
                TryRotateTowardAim(ref transform, in aimWorldXz, rotationSpeed, dt);
            }

            // --- Orbit ring detection (toroidal) ---
            // [TITAN-ORBIT] PeopleTransportDispatchSystem dwells on InOrbitRing; without this write,
            // load/unload never starts. Thrust cancels the passive orbit motor only — Fire does
            // not (weapons are locked in the ring by BulletSimulationSystem). Ring flag stays
            // true only while the ship pivot sits inside the annulus (tractor / HUD / dwell).
            // While moon-docking (approach / land), skip the orbit motor so radial pull cannot yank
            // the hull out of the dock sphere mid-landing. Detect the friendly zone from snapshots
            // this tick — MoonPlanetId is written later by ShipMoonDockSystem, so waiting on it
            // left one (or more) orbit/brake ticks that shoved the ship off the pad.
            bool inOrbitRing = TryFindOrbitPlanet(
                transform.Position,
                mapW,
                mapH,
                in planets,
                out PlanetState orbitPlanetState,
                out LocalTransform orbitPlanetTransform);
            float2 dockHull = math.all(shipHullHalfExtents > 0.01f)
                ? shipHullHalfExtents
                : new float2(BodyCollisionMath.GetShipHullRadiusWorld(transform.Scale));
            bool inFriendlyMoonZone = TryFindFriendlyMoonDockZone(
                in transform,
                dockHull,
                shipState.Team,
                in planets,
                mapW,
                mapH,
                elapsedSeconds,
                out _,
                out float3 friendlyMoonVel);
            // Stop on the friendly moon shell immediately, even if thrust is held.
            // Waiting for a released stick left the hull on flight speed, so the landing
            // cinematic had nothing parked to animate. Takeoff is a later press.
            bool landingActive = moonDock.MoonPlanetId != 0
                                 && (moonDock.LandingProgress > 0.001f || moonDock.IsFullyLanded);
            bool landingCapture = !moonDock.IsFullyLanded && (landingActive || inFriendlyMoonZone);
            bool moonDocking = landingCapture;
            // [TITAN-ORBIT] Bullet hits ride on top of whatever moves the ship: engines, brakes, or
            // the orbit ring. Thrust used to win a head-on hit back in a few ticks, the top-speed
            // cut ate one from behind, and the ring deleted one toward or away from the planet.
            // The first shot moved the ship and the next ones did nothing.
            hitPush.y = 0f;
            float3 ownVel = physicsVelocity.Linear - hitPush;
            ownVel.y = 0f;
            // Knocked by another ship: fly free on the bounce, and let the planet catch the hull
            // again once its brakes bring it down to ring speed. Thrust or leaving the ring ends it.
            bool knockedLoose = orbitState.KnockedLoose
                                && inOrbitRing
                                && !input.Thrust
                                && !moonDocking
                                && math.length(ownVel.xz)
                                    > PlanetOrbitMath.GetOrbitRingSpeed(orbitPlanetTransform.Scale);
            bool useOrbit = inOrbitRing && !input.Thrust && !moonDocking && !knockedLoose;
            float3 moonApproachVel = friendlyMoonVel;
            if (moonDocking && !inFriendlyMoonZone &&
                TryGetMoonOrbitalVelocity(
                    moonDock.MoonPlanetId, in planets, elapsedSeconds, out float3 latchedMoonVel))
            {
                moonApproachVel = latchedMoonVel;
            }

            // --- Friendly territory speed (1 + 0.05 × homeLevel) — not ship MovementSpeed attributes ---
            // [TITAN-ORBIT] Instant PIT can flicker at edges; latch matches presentation sticky so
            // client prediction + server authority keep the same cruise boost. Must match on both
            // worlds or reconciliation fights the boost.
            // Read last tick's cruise cap before the latch can clear it (sticky expiry).
            float previousMaxSpeed = territoryLatch.LastAppliedMaxSpeed;
            float rawTerritoryMult = PlanetConnectionGraphLogic.FriendlyTerritoryMovementMultiplier(
                transform.Position,
                shipState.Team,
                territoryTriangles,
                homeLevelByTeam,
                mapW,
                mapH);
            float territoryMult = ApplyTerritoryBoostLatch(
                ref territoryLatch, rawTerritoryMult, elapsedSeconds);
            // [TITAN-ORBIT] EngineThrust on motor is untaxed accel; live tax already applied above.
            float thrust = taxed.EngineThrust * territoryMult;
            float maxSpeed = taxed.MaxSpeed * territoryMult;

            // --- OVERDRIVE lockout + burst (shared predicted + server) ---
            // [TITAN-ORBIT] Ghosted OverdriveLockout — see ShipOverdriveTuning.StepLockout.
            // MEGAs have no overdrive at all: Shift is heading-lock / auto-target, not a speed burst.
            bool overdriveActive = false;
            if (isMegaShip)
            {
                shipState.OverdriveLockout = false;
            }
            else
            {
                ShipOverdriveTuning.StepLockout(
                    input.Overdrive,
                    shipState.CurrentEnergy,
                    shipState.MaxEnergy,
                    ref shipState.OverdriveLockout);

                // Zone capture cuts thrust, so OVERDRIVE must not keep draining on a held key.
                bool motorThrust = input.Thrust && !landingCapture;
                overdriveActive = ShipOverdriveTuning.IsBurstActive(
                    input.Overdrive,
                    motorThrust,
                    useOrbit,
                    shipState.CurrentEnergy,
                    shipState.OverdriveLockout);

                if (overdriveActive)
                {
                    thrust *= ShipOverdriveTuning.ResolveThrustMultiplier(motor);
                    maxSpeed *= ShipOverdriveTuning.ResolveSpeedMultiplier(motor);

                    // Energy cost is OVERDRIVE-only (normal flight regenerates / stays full).
                    if (motor.ThrustEnergyDrainPerSecond > 0f)
                    {
                        float drainMult = ShipOverdriveTuning.ResolveEnergyDrainMultiplier(motor);
                        float spend = motor.ThrustEnergyDrainPerSecond * drainMult * dt;
                        shipState.CurrentEnergy = math.max(0f, shipState.CurrentEnergy - spend);
                        // Empty this tick → lockout so bloom/speed drop immediately.
                        if (shipState.CurrentEnergy <= 0f)
                        {
                            shipState.OverdriveLockout = true;
                            overdriveActive = false;
                            // Restore cruise caps — drain ended the burst mid-tick.
                            thrust = taxed.EngineThrust * territoryMult;
                            maxSpeed = taxed.MaxSpeed * territoryMult;
                        }
                    }
                }
            }

            // Remotes read this for team-colored nozzle smoke. Local bloom still uses pending input.
            shipState.OverdriveBurstActive = overdriveActive;

            // --- Start from post-collision velocity (Unity Physics may have bounced us last tick) ---
            float3 vel = ownVel;

            float3 orbitDesiredVel = float3.zero;
            if (useOrbit)
            {
                // --- Passive orbit blend (replaces thrust/coast this tick) ---
                // [TITAN-ORBIT] Continuous lerp toward the shared ring speed — Starblast pillar 3.
                // Desired velocity is tangential only. A radial speed target used to shove the
                // hull out of the thin annulus; the next reconcile then snapped it back.
                // Same GetOrbitRingSpeed as gem-moon kinematics. Do NOT multiply by territoryMult:
                // friendly boost is for thrust flight only; scaling orbit made ships lap the moon.
                PlanetOrbitMath.BuildOrbitMotorParams(
                    transform.Position,
                    orbitPlanetTransform.Position,
                    orbitPlanetTransform.Scale,
                    orbitPlanetState.PlanetLevel,
                    movementMass,
                    mapW,
                    mapH,
                    out orbitDesiredVel,
                    out float alignRate);
                orbitDesiredVel.y = 0f;
                float t = math.saturate(alignRate * dt);
                vel = math.lerp(vel, orbitDesiredVel, t);
                PlanetOrbitMath.RemoveOrbitRadialVelocity(
                    ref vel, transform.Position, orbitPlanetTransform.Position, mapW, mapH);
                vel.y = 0f;
            }
            else if (moonDocking)
            {
                // --- Zone capture ---
                // [TITAN-ORBIT] Match the moon's velocity outright. A lerp toward it left
                // enough flight speed to cross the shell before the 1s landing cinematic
                // could play, and the client kept showing a flying hull. Fully-landed
                // attach (above) still pins the pose once progress completes.
                // The capture radius sits outside the drawn shell. Killing inward
                // speed there parks the hull on the rim and the dock check never
                // starts. Keep closing along the entry ray until the hull is
                // inside the shell, without teleporting it onto another radius.
                vel = moonApproachVel;
                vel.y = 0f;
                hitPush = float3.zero;
                SettleInsideMoonDock(
                    ref transform,
                    ref vel,
                    shipState.Team,
                    moonDock.MoonPlanetId,
                    in planets,
                    mapW,
                    mapH,
                    elapsedSeconds,
                    dt,
                    dockHull);
            }
            else
            {
                // [TITAN-ORBIT] Free-fall inside a friendly moon shell still uses the brake
                // curve when air brakes are off. Landing itself does not wait on speed —
                // ShipMoonDockSystem completes the dock on zone entry. Toggle already on:
                // do not override — the player brakes.
                bool moonZoneFreeFallBrake =
                    input.DisableSpaceBrakes && !input.Thrust && inFriendlyMoonZone;
                // [TITAN-ORBIT] Main-thread copy of the live asset so an Inspector edit
                // applies this tick without waiting for ShipStatApplyLogic to rewrite the motor.
                // A heavier ship gets less of it and takes longer to stop.
                ApplyThrustCoastAndBrakes(
                    ref vel,
                    in transform.Rotation,
                    thrust,
                    maxSpeed,
                    ShipMobilityResolution.ApplyMassToBrake(
                        brakeDeceleration, movementMass, brakeSlowdownPerMass),
                    movementMass,
                    input.Thrust,
                    !input.DisableSpaceBrakes || moonZoneFreeFallBrake,
                    dt);

                ApplyRecoilDecay(ref vel, maxSpeed, motor.RecoilDecayPerSecond, dt);

                // Triangle / OVERDRIVE leftover — not collision overspeed (see SnapBoostCapDrop).
                SnapBoostCapDrop(ref vel, previousMaxSpeed, maxSpeed);
            }

            ownVel = vel;
            hitPush = FadeHitPush(hitPush, hitPushKeep);
            if (math.any(hitPush != float3.zero))
            {
                vel += hitPush;
                ClampPlanarSpeed(ref vel, math.max(0.1f, maxSpeed) * ExplosiveCeilingMul);
                hitPush = vel - ownVel;
            }

            // Moon shield is a kinematic PhysX sphere (PlanetGemMoonShieldColliderTag).
            // Friendly ships omit that layer + GroupIndex; enemy bounce is AfterPhysics.

            // [TITAN-ORBIT] Thrust into a rock is not removed here. The contact solve in
            // ShipDeterministicTickSystem stops the hull on the surface the same tick. Blocking
            // it from the previous step's normal let the hull drift off and fall back.

            vel.y = 0f;
            // Keep the bounced linear; only the motor delta above changed it.
            physicsVelocity.Linear = vel;
            physicsVelocity.Angular = float3.zero;

            // Point mode ghosts the aim point (cursor, or the bot's target) while
            // thrusting and while gliding, so wide barrels can meet on a small
            // asteroid. A point behind the nose, Forward mode, and MEGA hulls
            // clear it. mapW/mapH come from the drive tick.
            if (isMegaShip || !pointGuns)
                ClearManualAim(ref shipState);
            else if (MegaShipWeaponAim.TryGetOwnerMouseAimPoint(in transform, in input, out float3 mousePoint)
                     && MegaShipWeaponAim.IsInFrontOfHull(in transform, mousePoint, mapW, mapH))
                WriteManualAim(ref shipState, in transform, in input);
            else
                ClearManualAim(ref shipState);

            // [PHYSICS] Motor owns cruise feel — clear package damping so it cannot fight our curves.
            physicsDamping = default;

            // --- Replicate orbit context for HUD, tractor beam, people transports ---
            // Preserve IsTransferringPeople while still coasting so client prediction does not
            // wipe the server/ghost flag; clear immediately on thrust or leave.
            // OrbitLocked waits until velocity has captured the rail — ring tint uses this.
            bool transferring = useOrbit && orbitState.IsTransferringPeople;
            bool orbitLocked = PlanetOrbitMath.EvaluatePositiveOrbitLock(
                useOrbit, ownVel, orbitDesiredVel, orbitState.OrbitLocked);
            orbitState = new ShipOrbitState
            {
                OrbitPlanetId = inOrbitRing ? orbitPlanetState.PlanetId : 0,
                InOrbitRing = inOrbitRing,
                UsingOrbitMotor = useOrbit,
                OrbitLocked = orbitLocked,
                IsTransferringPeople = transferring,
                KnockedLoose = knockedLoose,
            };

            // Remember this tick's cruise cap so the next drop can snap leftover boost.
            territoryLatch.LastAppliedMaxSpeed = maxSpeed;
        }

        /// <summary>
        /// Sticky-holds friendly territory mult for
        /// <see cref="PlanetConnectionGraphLogic.TerritoryBoostStickySeconds"/> after exit so
        /// edge / brief PIT misses do not chop EngineThrust and MaxSpeed every tick.
        /// Same hold window as presentation <c>LocalOwnerTerritoryMult</c>.
        /// </summary>
        /// <param name="latch">Per-ship latch written this tick (predicted, not ghosted).</param>
        /// <param name="rawMult">Instant point-in-triangle result (1 or 1+0.05×homeLevel).</param>
        /// <param name="elapsedSeconds">Shared moon orbit clock used for sticky expiry.</param>
        /// <returns>Mult to apply to thrust and max speed this tick (≥ 1).</returns>
        public static float ApplyTerritoryBoostLatch(
            ref ShipTerritoryBoostLatch latch,
            float rawMult,
            double elapsedSeconds)
        {
            rawMult = math.max(1f, rawMult);

            // --- Inside friendly fill: refresh latch ---
            if (rawMult > TerritoryBoostInsideEpsilon)
            {
                latch.LatchedMult = rawMult;
                latch.HoldUntilElapsed =
                    elapsedSeconds + PlanetConnectionGraphLogic.TerritoryBoostStickySeconds;
                return rawMult;
            }

            // --- Outside: keep latched boost briefly (edge / cache flicker) ---
            if (elapsedSeconds < latch.HoldUntilElapsed &&
                latch.LatchedMult > TerritoryBoostInsideEpsilon)
            {
                return latch.LatchedMult;
            }

            // Drop the boost only — keep LastAppliedMaxSpeed so this tick can still snap leftover.
            latch.LatchedMult = 1f;
            latch.HoldUntilElapsed = -1.0;
            return 1f;
        }

        /// <summary>Resets sticky territory boost and last cruise cap (death, team select, moon dock park).</summary>
        public static void ClearTerritoryBoostLatch(ref ShipTerritoryBoostLatch latch)
        {
            latch.LatchedMult = 1f;
            latch.HoldUntilElapsed = -1.0;
            latch.LastAppliedMaxSpeed = 0f;
        }

        /// <summary>
        /// Turn-rate multiplier for this motor step. 1 in free flight and against
        /// another ship. While the previous solve still reports an asteroid, returns
        /// <see cref="ContactTurnRateScale"/> so yaw cannot sweep the covering box
        /// through the rock at full speed.
        /// </summary>
        /// <param name="contact">Previous step's asteroid contact cache.</param>
        /// <returns>Scale in (0, 1] applied to taxed <c>RotationSpeed</c>.</returns>
        public static float ContactTurnScale(in ShipAsteroidContactState contact)
        {
            // Punch-through clears InContact, so a killing ram keeps free turn.
            // [NETCODE] Ship contact is ignored on purpose: that flag is not restored
            // on rollback, so replayed ticks would turn at a different rate than the server.
            if (contact.InContact == 0)
                return 1f;
            return ContactTurnRateScale;
        }

        /// <summary>
        /// Continuous thrust and optional space-brake deceleration on the XZ plane.
        /// Thrust is added to the inherited (post-collision) velocity. Speed already under
        /// <paramref name="maxSpeed"/> stays there. Speed a hit pushed above that cap is
        /// kept through the steer and bled back by <see cref="ApplyRecoilDecay"/>, so the
        /// impulse is not deleted on the next tick. Thrust cannot grow that leftover.
        /// The 3× ceiling below still stops a runaway.
        /// When <paramref name="spaceBrakes"/> is false and the player is not thrusting,
        /// velocity is left alone (frictionless coast — Left Ctrl / AIR BRAKES toggle).
        /// Callers may still pass true while that toggle is off if the hull is free-falling
        /// inside a friendly moon dock shell.
        /// </summary>
        static void ApplyThrustCoastAndBrakes(
            ref float3 vel,
            in quaternion rotation,
            float acceleration,
            float maxSpeed,
            float brakeDeceleration,
            float mass,
            bool thrust,
            bool spaceBrakes,
            float dt)
        {
            mass = math.max(ShipMassLogic.MinMass, mass);
            maxSpeed = math.max(0.1f, maxSpeed);

            vel.y = 0f;
            float speedIn = math.length(vel);

            if (thrust)
            {
                float3 fwd = math.mul(rotation, new float3(0f, 0f, 1f));
                fwd.y = 0f;
                if (math.lengthsq(fwd) > 0.01f)
                {
                    float3 moveDirection = math.normalize(fwd);
                    float3 accel;
                    if (speedIn < maxSpeed)
                    {
                        // [TITAN-ORBIT] EngineThrust is already acceleration for this mass.
                        // Do not divide by mass again.
                        accel = moveDirection * acceleration;
                    }
                    else
                    {
                        // Already at / above cruise (bounce leftover): steer only.
                        // Do not add along-track speed. Recoil decay bleeds the extra.
                        float3 velNorm = math.normalize(vel);
                        float3 accelVec = moveDirection * acceleration;
                        float alongVel = math.dot(accelVec, velNorm);
                        accel = accelVec - velNorm * math.max(0f, alongVel);
                    }

                    vel += accel * dt;
                    vel.y = 0f;

                    // Cruise thrust does not invent overspeed. A hit's extra speed is already
                    // in speedIn: keep it so this steer cannot grow it, and let recoil decay
                    // bleed it back to MaxSpeed. Deleting it here cancelled the impulse.
                    if (speedIn > maxSpeed)
                    {
                        float steered = math.length(vel);
                        if (steered > 1e-4f)
                            vel = math.normalize(vel) * math.min(steered, speedIn);
                    }
                    else
                        ClampPlanarSpeed(ref vel, maxSpeed);
                }
            }
            else if (spaceBrakes && math.lengthsq(vel) > 0.001f)
            {
                // --- Space brakes ON (default) ---
                // [TITAN-ORBIT] Steady deceleration toward stop when not thrusting. Strength is
                // ShipSpaceBrakeSettings (Inspector) after this ship's mass, floored at 0.5.
                // Toggle: Left Ctrl (desktop) or AIR BRAKES button (mobile).
                float brakeAccel = math.max(0.5f, brakeDeceleration);
                float3 brake = -math.normalize(vel) * brakeAccel * dt;
                if (math.lengthsq(brake) >= math.lengthsq(vel))
                    vel = float3.zero;
                else
                    vel += brake;
            }
            // else: DisableSpaceBrakes → frictionless coast (keep velocity; no CoastFriction).

            vel.y = 0f;

            // Safety only — real rams can exceed 1.35×; do not clip those down to cruise.
            float mag = math.length(vel);
            if (mag > maxSpeed * ExplosiveCeilingMul)
                vel *= (maxSpeed * ExplosiveCeilingMul) / mag;
        }

        /// <summary>
        /// One step of a hit's push dying out. The last crumb goes to zero, so the ghost field
        /// stops changing and costs nothing to send.
        /// </summary>
        public static float3 FadeHitPush(float3 hitPush, float keep)
        {
            hitPush.y = 0f;
            hitPush *= math.saturate(keep);
            return math.lengthsq(hitPush) < 0.005f * 0.005f ? float3.zero : hitPush;
        }

        /// <summary>
        /// When the cruise cap dropped this tick (territory latch expired or OVERDRIVE ended),
        /// remove that leftover immediately. Speed already above the previous cap is collision
        /// overspeed and stays for <see cref="ApplyRecoilDecay"/>.
        /// </summary>
        static void SnapBoostCapDrop(ref float3 vel, float previousMaxSpeed, float maxSpeed)
        {
            if (previousMaxSpeed <= 0.01f)
                return;

            float drop = previousMaxSpeed - maxSpeed;
            if (drop <= 0.01f)
                return;

            vel.y = 0f;
            float mag = math.length(vel);
            if (mag <= maxSpeed)
                return;

            float target = math.max(maxSpeed, mag - drop);
            vel = math.normalize(vel) * target;
        }

        /// <summary>
        /// Finds the nearest planet whose orbit ring contains the ship pivot (toroidal).
        /// When multiple rings contain the pivot, the closer planet wins.
        /// </summary>
        static bool TryFindOrbitPlanet(
            in float3 shipPos,
            float mapW,
            float mapH,
            in NativeArray<PlanetMotorSnapshot> planets,
            out PlanetState planetState,
            out LocalTransform planetTransform)
        {
            planetState = default;
            planetTransform = default;

            float bestDist = float.MaxValue;
            bool found = false;

            for (int i = 0; i < planets.Length; i++)
            {
                var snapshot = planets[i];
                var state = snapshot.Planet;
                var planetXform = snapshot.Transform;
                float planetSize = math.max(0.5f, planetXform.Scale);
                PlanetOrbitMath.GetRingRadiiWorld(planetSize, state.PlanetLevel, out float inner, out float outer, out _);

                // [TITAN-ORBIT] Pivot vs annulus — a wing in the band is not enough.
                float dist = ToroidalMapEcs.ToroidalDistance(shipPos, planetXform.Position, mapW, mapH);
                if (!PlanetOrbitMath.IsInOrbitRing(dist, inner, outer))
                    continue;

                // [TITAN-ORBIT] Toroidal distance — Euclidean would fail across map seams.
                if (dist >= bestDist)
                    continue;

                bestDist = dist;
                planetState = state;
                planetTransform = planetXform;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// Gap past the moon body so a landing hull never overlaps the rock collider.
        /// PhysX answers that overlap by throwing the ship out to the shield rim.
        /// Larger than the bounce system's rock-to-rim slack (1.3).
        /// </summary>
        const float LandingRockClearance = 1.8f;

        /// <summary>
        /// Carries the hull in along the ray it already has until it is inside the
        /// drawn moon shell, then matches moon orbital velocity and leaves that
        /// offset alone. Does not write a new position on entry — that popped the
        /// ship beside the point where it crossed. A rock overlap is the only
        /// position nudge, straight out along the same ray.
        /// Distances use the hull box as it is turned right now. The corner radius
        /// used to stand in for it, which parked a grown ship outside the zone it had
        /// just entered.
        /// </summary>
        static void SettleInsideMoonDock(
            ref LocalTransform transform,
            ref float3 vel,
            TeamId team,
            int latchedPlanetId,
            in NativeArray<PlanetMotorSnapshot> planets,
            float mapW,
            float mapH,
            double elapsedSeconds,
            float dt,
            float2 hullHalfExtents)
        {
            if (!TryResolveLandingMoon(
                    in transform,
                    hullHalfExtents,
                    team,
                    latchedPlanetId,
                    in planets,
                    mapW,
                    mapH,
                    elapsedSeconds,
                    out float3 moonPos,
                    out float3 moonVel,
                    out float bodyRadius,
                    out float zoneRadius,
                    out float shellRadius))
                return;

            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(moonPos, transform.Position, mapW, mapH);
            offset.y = 0f;
            float dist = math.length(offset);
            float3 outward = dist > 1e-4f ? offset / dist : new float3(1f, 0f, 0f);
            float hullYaw = PlanarYaw(transform.Rotation);
            float hullGap = MoonToHullDistance(
                transform.Position, hullHalfExtents, hullYaw, moonPos, mapW, mapH);
            float rockClear = bodyRadius + LandingRockClearance;
            // Drawn shell is what the player sees. The dock pad is larger, so
            // stopping on that pad leaves the hull outside the zone.
            float shell = shellRadius > 0.05f ? shellRadius : zoneRadius;
            float inner = math.max(
                rockClear + HullReachAlong(hullHalfExtents, hullYaw, outward),
                math.min(shell, zoneRadius) - 0.35f);

            vel = moonVel;
            vel.y = 0f;
            if (dist > 1e-4f && hullGap < rockClear)
            {
                float3 pos = transform.Position + outward * (rockClear - hullGap);
                pos.y = 0f;
                transform.Position = pos;
                return;
            }

            if (dist > inner)
            {
                // Continue the entry along the same ray. Cap the step so the
                // hull slides through the shell instead of popping to a new point.
                float gap = dist - inner;
                float close = math.min(18f, gap / math.max(0.05f, dt));
                vel -= outward * close;
            }
        }

        /// <summary>
        /// Moon the hull is landing on. A latched planet id wins, including when the hull
        /// has already slipped outside the shell. Otherwise the friendly dock zone this
        /// hull is in (<see cref="IsHullInMoonDockZone"/>).
        /// </summary>
        static bool TryResolveLandingMoon(
            in LocalTransform transform,
            float2 hullHalfExtents,
            TeamId team,
            int latchedPlanetId,
            in NativeArray<PlanetMotorSnapshot> planets,
            float mapW,
            float mapH,
            double elapsedSeconds,
            out float3 moonPos,
            out float3 moonVel,
            out float bodyRadius,
            out float zoneRadius,
            out float shellRadius)
        {
            float3 shipPos = transform.Position;
            moonPos = default;
            moonVel = default;
            bodyRadius = 0f;
            zoneRadius = 0f;
            shellRadius = 0f;

            if (latchedPlanetId != 0 &&
                TryFindPlanetById(latchedPlanetId, in planets, out PlanetMotorSnapshot latched))
            {
                WriteLandingMoon(
                    shipPos, in latched, mapW, mapH, elapsedSeconds,
                    out moonPos, out moonVel, out bodyRadius, out zoneRadius, out shellRadius);
                return true;
            }

            if (team == TeamId.None)
                return false;

            float hullYaw = PlanarYaw(transform.Rotation);
            for (int i = 0; i < planets.Length; i++)
            {
                PlanetMotorSnapshot snapshot = planets[i];
                if (!PlanetGemMoonCombatLogic.IsTeamFriendlyToMoon(snapshot.Planet.Ownership, team))
                    continue;

                if (snapshot.MoonDockZoneRadiusWorld <= 0.0001f)
                    continue;

                WriteLandingMoon(
                    shipPos, in snapshot, mapW, mapH, elapsedSeconds,
                    out moonPos, out moonVel, out bodyRadius, out zoneRadius, out shellRadius);
                if (!IsHullInMoonDockZone(
                        shipPos, hullHalfExtents, hullYaw, moonPos, zoneRadius, shellRadius, mapW, mapH))
                    continue;

                return true;
            }

            return false;
        }

        static void WriteLandingMoon(
            float3 shipPos,
            in PlanetMotorSnapshot snapshot,
            float mapW,
            float mapH,
            double elapsedSeconds,
            out float3 moonPos,
            out float3 moonVel,
            out float bodyRadius,
            out float zoneRadius,
            out float shellRadius)
        {
            float planetSize = math.max(0.25f, snapshot.Transform.Scale);
            zoneRadius = snapshot.MoonDockZoneRadiusWorld;
            shellRadius = snapshot.ShieldOuterRadiusWorld;
            moonPos = PlanetOrbitMath.GetMoonWorldPositionNear(
                shipPos,
                snapshot.Transform.Position,
                planetSize,
                snapshot.Planet.PlanetLevel,
                snapshot.Planet.PlanetId,
                elapsedSeconds,
                mapW,
                mapH);
            moonVel = PlanetOrbitMath.GetMoonOrbitalVelocity(
                planetSize,
                snapshot.Planet.PlanetLevel,
                snapshot.Planet.PlanetId,
                elapsedSeconds);
            moonVel.y = 0f;
            bodyRadius = snapshot.MoonBodyRadiusWorld;
        }

        /// <summary>
        /// True when a hull starts landing on a friendly moon: its center is inside the
        /// padded dock zone, or any part of its covering box is inside the drawn shell.
        /// [TITAN-ORBIT] The center test alone locked out ships grown by levels and gear.
        /// The moon rock is solid, so a long nose stopped on it while the center was still
        /// outside a zone sized for a 0.8 ship. <see cref="ShipMoonDockSystem"/> and the
        /// motor both call this, so the client captures on the same tick as the server.
        /// </summary>
        /// <param name="hullCenter">World center of the covering box.</param>
        /// <param name="hullHalfExtents">World XZ half-size of that box.</param>
        /// <param name="hullYaw">Box yaw around Y (radians).</param>
        /// <param name="moonPos">Moon center, any toroidal tile.</param>
        /// <param name="paddedZoneRadius"><see cref="PlanetGemMoonMath.GetMoonDockZoneRadiusWorld"/>.</param>
        /// <param name="shellRadius"><see cref="PlanetGemMoonMath.GetMoonVisualShellOuterRadiusWorld"/>.</param>
        /// <param name="mapW">Toroidal map width from <c>MapStateSingleton</c>.</param>
        /// <param name="mapH">Toroidal map height from <c>MapStateSingleton</c>.</param>
        public static bool IsHullInMoonDockZone(
            float3 hullCenter,
            float2 hullHalfExtents,
            float hullYaw,
            float3 moonPos,
            float paddedZoneRadius,
            float shellRadius,
            float mapW,
            float mapH)
        {
            return ToroidalMapEcs.ToroidalDistance(hullCenter, moonPos, mapW, mapH) <= paddedZoneRadius
                || MoonToHullDistance(hullCenter, hullHalfExtents, hullYaw, moonPos, mapW, mapH) <= shellRadius;
        }

        /// <summary>XZ distance from the moon center to the nearest point of the hull box. 0 inside it.</summary>
        static float MoonToHullDistance(
            float3 hullCenter,
            float2 hullHalfExtents,
            float hullYaw,
            float3 moonPos,
            float mapW,
            float mapH)
        {
            float3 moonNear = hullCenter + ToroidalMapEcs.ShortestOffsetXZ(hullCenter, moonPos, mapW, mapH);
            return BulletCollision.DistanceToOrientedBoxXZ(moonNear, hullCenter, hullHalfExtents, hullYaw);
        }

        /// <summary>How far the hull box reaches from its center along a unit XZ direction.</summary>
        static float HullReachAlong(float2 hullHalfExtents, float hullYaw, float3 direction)
        {
            math.sincos(hullYaw, out float s, out float c);
            float side = direction.x * c - direction.z * s;
            float nose = direction.x * s + direction.z * c;
            return math.abs(side) * hullHalfExtents.x + math.abs(nose) * hullHalfExtents.y;
        }

        /// <summary>Heading around Y in radians. 0 faces +Z.</summary>
        static float PlanarYaw(quaternion rotation)
        {
            float3 fwd = math.mul(rotation, new float3(0f, 0f, 1f));
            return math.atan2(fwd.x, fwd.z);
        }

        /// <summary>
        /// Finds the same-team moon whose dock zone this hull is in
        /// (<see cref="IsHullInMoonDockZone"/>).
        /// mapW/mapH from <c>MapStateSingleton</c>; moon pose uses the shared ServerTick clock.
        /// </summary>
        static bool TryFindFriendlyMoonDockZone(
            in LocalTransform transform,
            float2 hullHalfExtents,
            TeamId team,
            in NativeArray<PlanetMotorSnapshot> planets,
            float mapW,
            float mapH,
            double elapsedSeconds,
            out int planetId,
            out float3 moonOrbitalVelocity)
        {
            float3 shipPos = transform.Position;
            float hullYaw = PlanarYaw(transform.Rotation);
            planetId = 0;
            moonOrbitalVelocity = float3.zero;
            if (team == TeamId.None)
                return false;

            for (int i = 0; i < planets.Length; i++)
            {
                var snapshot = planets[i];
                if (!PlanetGemMoonCombatLogic.IsTeamFriendlyToMoon(snapshot.Planet.Ownership, team))
                    continue;

                if (snapshot.MoonDockZoneRadiusWorld <= 0.0001f)
                    continue;

                float planetSize = math.max(0.25f, snapshot.Transform.Scale);
                float3 moonPos = PlanetOrbitMath.GetMoonWorldPositionNear(
                    shipPos,
                    snapshot.Transform.Position,
                    planetSize,
                    snapshot.Planet.PlanetLevel,
                    snapshot.Planet.PlanetId,
                    elapsedSeconds,
                    mapW,
                    mapH);
                if (!IsHullInMoonDockZone(
                        shipPos, hullHalfExtents, hullYaw, moonPos,
                        snapshot.MoonDockZoneRadiusWorld, snapshot.ShieldOuterRadiusWorld, mapW, mapH))
                    continue;

                planetId = snapshot.Planet.PlanetId;
                moonOrbitalVelocity = PlanetOrbitMath.GetMoonOrbitalVelocity(
                    planetSize,
                    snapshot.Planet.PlanetLevel,
                    snapshot.Planet.PlanetId,
                    elapsedSeconds);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Moon orbital velocity for a latched <see cref="PlanetState.PlanetId"/>.
        /// </summary>
        static bool TryGetMoonOrbitalVelocity(
            int planetId,
            in NativeArray<PlanetMotorSnapshot> planets,
            double elapsedSeconds,
            out float3 moonOrbitalVelocity)
        {
            moonOrbitalVelocity = float3.zero;
            if (!TryFindPlanetById(planetId, in planets, out PlanetMotorSnapshot snapshot))
                return false;

            float planetSize = math.max(0.25f, snapshot.Transform.Scale);
            moonOrbitalVelocity = PlanetOrbitMath.GetMoonOrbitalVelocity(
                planetSize,
                snapshot.Planet.PlanetLevel,
                snapshot.Planet.PlanetId,
                elapsedSeconds);
            return true;
        }

        /// <summary>
        /// Looks up a planet snapshot by <see cref="PlanetState.PlanetId"/> for moon-dock attach.
        /// </summary>
        /// <returns>True when a matching planet exists in this tick's snapshot list.</returns>
        static bool TryFindPlanetById(
            int planetId,
            in NativeArray<PlanetMotorSnapshot> planets,
            out PlanetMotorSnapshot snapshot)
        {
            snapshot = default;
            if (planetId == 0)
                return false;

            for (int i = 0; i < planets.Length; i++)
            {
                if (planets[i].Planet.PlanetId != planetId)
                    continue;
                snapshot = planets[i];
                return true;
            }

            return false;
        }

        /// <summary>
        /// Pins a fully landed ship to the gem-moon surface and matches moon orbital velocity.
        /// Looks up <paramref name="moonPlanetId"/> in the per-tick snapshot list.
        /// Called from <see cref="Step"/> on both server and predicted client before Physics integrates.
        /// </summary>
        public static void ApplyMoonDockAttach(
            int moonPlanetId,
            ref LocalTransform transform,
            ref PhysicsVelocity physicsVelocity,
            in NativeArray<PlanetMotorSnapshot> planets,
            float mapW,
            float mapH,
            double elapsedSeconds,
            float shipPhysicsRadius = -1f)
        {
            // --- Resolve docked moon ---
            if (!TryFindPlanetById(moonPlanetId, in planets, out PlanetMotorSnapshot snapshot))
            {
                // [STANDARD] Planet missing this tick (despawn / collect race) — freeze safely.
                physicsVelocity = PhysicsVelocity.Zero;
                return;
            }

            ApplyMoonDockAttach(
                moonPlanetId,
                ref transform,
                ref physicsVelocity,
                in snapshot,
                mapW,
                mapH,
                elapsedSeconds,
                shipPhysicsRadius);
        }

        /// <summary>
        /// Pins a fully landed ship using a pre-resolved planet snapshot (upgrade re-attach path).
        /// Preserves the ship's angular side of the moon; contact radius updates for the new hull size.
        /// </summary>
        public static void ApplyMoonDockAttach(
            int moonPlanetId,
            ref LocalTransform transform,
            ref PhysicsVelocity physicsVelocity,
            in PlanetMotorSnapshot snapshot,
            float mapW,
            float mapH,
            double elapsedSeconds,
            float shipPhysicsRadius = -1f)
        {
            if (moonPlanetId == 0 || snapshot.Planet.PlanetId != moonPlanetId)
            {
                physicsVelocity = PhysicsVelocity.Zero;
                return;
            }

            var planet = snapshot.Planet;
            var planetXform = snapshot.Transform;
            float planetSize = math.max(0.25f, planetXform.Scale);

            // [TITAN-ORBIT] Near-tile moon pose so wrap seams do not place the attach point a map away.
            float3 moonPos = PlanetOrbitMath.GetMoonWorldPositionNear(
                transform.Position,
                planetXform.Position,
                planetSize,
                planet.PlanetLevel,
                planet.PlanetId,
                elapsedSeconds,
                mapW,
                mapH);

            // --- Surface contact direction (preserve approach side on the XZ plane) ---
            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(moonPos, transform.Position, mapW, mapH);
            offset.y = 0f;
            float offsetLen = math.length(offset);
            if (offsetLen < 1e-4f)
                offset = new float3(1f, 0f, 0f);
            else
                offset /= offsetLen;

            // Contact = moon body + hull radius (matches client ShipMoonDockVisualApplier standoff).
            // [TITAN-ORBIT] Flight is planar (Y = 0). Do not preserve Position.y — the kinematic
            // moon hull can push the ship upward during Physics; locking that Y made undock leave
            // the hull flying above asteroids.
            float shipRadius = ResolveMoonAttachHullRadius(shipPhysicsRadius, transform);
            float contactRadius = math.max(
                0.05f,
                snapshot.MoonBodyRadiusWorld + shipRadius + MoonAttachColliderClearance);
            float3 attachPos = moonPos + offset * contactRadius;
            attachPos.y = 0f;
            transform.Position = attachPos;

            // --- Match moon velocity so Physics does not leave the moon behind this tick ---
            float3 moonVel = PlanetOrbitMath.GetMoonOrbitalVelocity(
                planetSize,
                planet.PlanetLevel,
                planet.PlanetId,
                elapsedSeconds);
            moonVel.y = 0f;
            physicsVelocity = new PhysicsVelocity
            {
                Linear = moonVel,
                Angular = float3.zero,
            };
        }

        /// <summary>
        /// Slerps ship rotation toward the aim point, clamped by rotation speed × dt.
        /// [TITAN-ORBIT] Starblast pillar 3 — continuous turn rate; never set Rotation = LookAt in one tick.
        /// The caller may already have scaled <paramref name="rotationSpeedDeg"/> for contact resistance.
        /// </summary>
        static void TryRotateTowardAim(
            ref LocalTransform transform,
            in float2 aimWorldXz,
            float rotationSpeedDeg,
            float dt)
        {
            float3 shipPos = transform.Position;
            float3 aimPoint = new float3(aimWorldXz.x, shipPos.y, aimWorldXz.y);
            float3 directionToAim = aimPoint - shipPos;
            directionToAim.y = 0f;
            if (math.lengthsq(directionToAim) <= 0.001f)
                return;

            directionToAim = math.normalize(directionToAim);
            quaternion targetRotation = quaternion.LookRotationSafe(directionToAim, math.up());
            float maxRadians = math.radians(math.max(0f, rotationSpeedDeg) * dt);
            float angle = math.angle(transform.Rotation, targetRotation);
            transform.Rotation = angle <= maxRadians
                ? targetRotation
                : math.slerp(transform.Rotation, targetRotation, maxRadians / math.max(angle, 1e-6f));
        }

        /// <summary>
        /// Caps planar speed at <paramref name="maxSpeed"/>. Zero and sub-cap velocities
        /// are left unchanged. The thrust motor uses this while under cruise. After a
        /// shove, the planar pass caps only the along-nose component.
        /// </summary>
        public static void ClampPlanarSpeed(ref float3 vel, float maxSpeed)
        {
            if (maxSpeed <= 0.001f)
                return;

            vel.y = 0f;
            float mag = math.length(vel);
            if (mag <= maxSpeed || mag <= 0.0001f)
                return;

            vel = math.normalize(vel) * maxSpeed;
        }

        /// <summary>
        /// Caps speed along the nose at <paramref name="maxSpeed"/>. Cross-track speed
        /// from a shove is left for recoil decay. Speed toward the stern is left alone
        /// so a contact is not pulled back onto the cruise vector.
        /// </summary>
        public static void ClampPlanarForwardSpeed(ref float3 vel, float3 forward, float maxSpeed)
        {
            if (maxSpeed <= 0.001f)
                return;

            vel.y = 0f;
            forward.y = 0f;
            if (math.lengthsq(forward) < 1e-8f)
                return;

            forward = math.normalize(forward);
            float along = math.dot(vel, forward);
            if (along > maxSpeed)
                vel -= forward * (along - maxSpeed);
        }

        /// <summary>
        /// Bleeds temporary overspeed from recoil / impact / takeoff back toward MaxSpeed.
        /// Rate is world units per second. It is not divided by hull movement mass —
        /// flight accel is already a taxed rate, and dividing left heavy hulls above
        /// cruise for a long time (the speedometer still said 6.5 while the ship held ~9).
        /// </summary>
        static void ApplyRecoilDecay(
            ref float3 vel,
            float maxSpeed,
            float recoilDecayPerSecond,
            float dt)
        {
            float mag = math.length(vel);
            if (mag <= maxSpeed || maxSpeed <= 0.001f)
                return;

            float decay = recoilDecayPerSecond > 0f ? recoilDecayPerSecond : 6f;
            float targetMag = math.clamp(mag - decay * dt, maxSpeed, mag);
            vel = math.normalize(vel) * targetMag;
        }

        /// <summary>
        /// Ghosts the regular-ship mouse point so remote weapon meshes can converge on it.
        /// Inactive when the owner has no usable aim sample.
        /// </summary>
        public static void WriteManualAim(ref ShipState shipState, in LocalTransform hull, in ShipInput input)
        {
            if (!MegaShipWeaponAim.TryGetOwnerMouseAimPoint(in hull, in input, out float3 aim))
            {
                ClearManualAim(ref shipState);
                return;
            }

            shipState.ManualAimActive = true;
            shipState.ManualAimWorldX = aim.x;
            shipState.ManualAimWorldZ = aim.z;
        }

        /// <summary>Parks ghosted regular-ship mouse aim (MEGA, shock, turret).</summary>
        public static void ClearManualAim(ref ShipState shipState)
        {
            shipState.ManualAimActive = false;
            shipState.ManualAimWorldX = 0f;
            shipState.ManualAimWorldZ = 0f;
        }

        /// <summary>
        /// Builds a world aim point from stick/mouse planar direction, or falls back to current facing.
        /// </summary>
        static void AimWorldPoint(
            in float3 shipPos,
            in quaternion rot,
            in float2 aimPlanarDir,
            out float2 aimWorldXz)
        {
            if (math.lengthsq(aimPlanarDir) > 0.01f)
            {
                float2 dir = math.normalize(aimPlanarDir);
                aimWorldXz = shipPos.xz + dir * 100f;
                return;
            }

            float3 forward = math.mul(rot, new float3(0f, 0f, 1f));
            forward.y = 0f;
            if (math.lengthsq(forward) < 0.0001f)
                forward = new float3(0f, 0f, 1f);
            else
                forward = math.normalize(forward);

            aimWorldXz = shipPos.xz + forward.xz * 100f;
        }

        /// <summary>
        /// XZ radius of the live PhysX covering hull, or the presentation-sphere fallback.
        /// Landed attach used the fallback alone and seated the box inside the moon.
        /// </summary>
        public static float ResolveMoonAttachHullRadius(float physicsRadiusOrSentinel, in LocalTransform transform)
        {
            float fallback = BodyCollisionMath.GetShipHullRadiusWorld(transform.Scale);
            if (physicsRadiusOrSentinel > fallback)
                return physicsRadiusOrSentinel;
            return fallback;
        }

        /// <summary>World XZ half-extent of the ship PhysX collider (covering box or sphere).</summary>
        public static float MeasurePhysicsHullRadiusXZ(in PhysicsCollider collider, in LocalTransform transform)
        {
            float fallback = BodyCollisionMath.GetShipHullRadiusWorld(transform.Scale);
            if (!TryGetHullOrbitBox(collider, transform, out _, out float2 halfExtents, out _))
                return fallback;

            return math.max(fallback, math.length(halfExtents));
        }

        /// <summary>
        /// World XZ half-size of the ship covering box (x = side, y = nose).
        /// Zero when there is no collider yet.
        /// </summary>
        public static float2 MeasurePhysicsHullHalfExtentsXZ(in PhysicsCollider collider, in LocalTransform transform)
        {
            return TryGetHullOrbitBox(collider, transform, out _, out float2 halfExtents, out _)
                ? halfExtents
                : float2.zero;
        }

        /// <summary>
        /// Live covering collider as a yaw-aligned XZ box (presentation extents ×
        /// <c>LocalTransform.Scale</c>). Used for moon-dock attach radius and gem
        /// pickup — planet orbit capture uses the ship pivot, not this box.
        /// </summary>
        public static bool TryGetHullOrbitBox(
            in PhysicsCollider collider,
            in LocalTransform transform,
            out float3 worldCenter,
            out float2 halfExtents,
            out float yawRadians)
        {
            worldCenter = transform.Position;
            halfExtents = float2.zero;
            yawRadians = 0f;
            if (!collider.Value.IsCreated)
                return false;

            Aabb aabb = collider.Value.Value.CalculateAabb();
            float scale = math.max(0.01f, transform.Scale);
            float3 localHalf = aabb.Extents * 0.5f;
            worldCenter = transform.Position + math.rotate(transform.Rotation, aabb.Center * scale);
            worldCenter.y = transform.Position.y;
            halfExtents = new float2(localHalf.x, localHalf.z) * scale;
            yawRadians = PlanarYaw(transform.Rotation);
            return halfExtents.x > 0.01f && halfExtents.y > 0.01f;
        }
    }
}
