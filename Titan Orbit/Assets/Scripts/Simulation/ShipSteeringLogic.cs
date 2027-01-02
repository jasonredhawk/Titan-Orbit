using Unity.Mathematics;

namespace TitanOrbit.Simulation
{
    /// <summary>What <see cref="ShipSteeringLogic.Travel"/> is doing with an AI hull right now.</summary>
    public enum ShipSteeringMode : byte
    {
        /// <summary>Normal flight: thrust, with the nose leaned against sideways drift.</summary>
        Fly = 0,
        /// <summary>Thrust is off until the hull has slowed and the nose is back on the path.</summary>
        Realign = 1,
        /// <summary>Thrust is held so the passive orbit motor cannot keep the hull in a ring.</summary>
        LeaveRing = 2,
        /// <summary>Flying straight past an enemy and out the other side, before turning back in.</summary>
        BreakAway = 3,
    }

    /// <summary>
    /// What an AI hull remembers between steering ticks. Server only, stored on the brain.
    /// </summary>
    public struct ShipSteeringMemory
    {
        public ShipSteeringMode Mode;
        /// <summary>1 while thrust was on last tick, so the nose gate does not flicker.</summary>
        public byte Thrusting;
        /// <summary>Unit bearing to the goal last tick. Zero when nothing is tracked.</summary>
        public float2 GoalBearing;
        public float GoalDistance;
        /// <summary>Closest the hull has been since <see cref="GoalSweep"/> last restarted.</summary>
        public float GoalBest;
        /// <summary>Signed radians flown around the goal without getting closer.</summary>
        public float GoalSweep;
        /// <summary>Unit bearing to the enemy last tick. Zero when nothing is tracked.</summary>
        public float2 FightBearing;
        /// <summary>
        /// Net signed radians this hull's own flying has turned the line to the enemy lately,
        /// capped at about one pass. Each pass picks the side that brings it back toward zero.
        /// </summary>
        public float FightSweep;
        /// <summary><see cref="FightSweep"/> when the current attack pass began.</summary>
        public float FightPassSweep;
        /// <summary>World time a break-away ends, or before which the next may not start.</summary>
        public float FightPhaseUntil;
        /// <summary>
        /// Seconds this hull needs to turn around and rebuild its speed. A titan needs several
        /// times what a fighter does, so its break-away lasts that much longer.
        /// </summary>
        public float TurnaroundSeconds;
        /// <summary>How much farther out the hull drifts before it can come back.</summary>
        public float OutrunDistance;
        /// <summary>
        /// World heading of the current break-away. Fixed for the whole run: a heading that
        /// followed the enemy would turn as fast as the hull does, and both ships would fly
        /// the same circle.
        /// </summary>
        public float2 FightHeading;
        /// <summary>World time before the fight throttle may change again.</summary>
        public float FightThrottleUntil;
    }

    /// <summary>
    /// The hull being steered. <see cref="Velocity"/> is relative to the goal, so a moon
    /// or a ship that is moving counts as standing still.
    /// </summary>
    public struct ShipSteeringHull
    {
        public float2 Nose;
        public float2 Velocity;
        /// <summary>Live top speed after the cargo tax (world units/s).</summary>
        public float MaxSpeed;
        /// <summary>Live thrust after the cargo tax (world units/s²).</summary>
        public float Acceleration;
        /// <summary>Live yaw rate after the cargo tax (radians/s).</summary>
        public float TurnRate;
        /// <summary>Space-brake deceleration (world units/s²).</summary>
        public float Brake;
    }

    /// <summary>One tick of a trip. Offsets are toroidal shortest offsets on XZ.</summary>
    public struct ShipSteeringLeg
    {
        /// <summary>Offset from the hull to the goal.</summary>
        public float2 ToGoal;
        /// <summary>Unit heading the path wants, after obstacle avoidance.</summary>
        public float2 Heading;
        /// <summary>How close counts as arriving.</summary>
        public float ArriveRadius;
        /// <summary>The task wants to keep closing. False once it is braking into the goal.</summary>
        public bool WantThrust;
        /// <summary>Obstacle avoidance turned <see cref="Heading"/> away from the goal.</summary>
        public bool Detour;
        /// <summary>The hull is inside a planet's orbit ring, where coasting starts an orbit.</summary>
        public bool InOrbitRing;
        /// <summary>The goal is somewhere past this ring, so coasting here is never arriving.</summary>
        public bool RingInTheWay;
        /// <summary>Coasting would start a people transfer the task has not asked for.</summary>
        public bool NeverCoast;
    }

    /// <summary>
    /// Flies AI hulls to a point without circling it.
    /// <para>
    /// Thrust only pushes along the nose. A hull that points at its goal and holds thrust
    /// is pulled toward that goal exactly the way gravity pulls a moon: any sideways speed
    /// stays forever and the hull orbits. A slow-turning hull orbits for a second reason:
    /// the goal sits inside its turning circle. Both are settled here:
    /// </para>
    /// <para>1. The nose leans against sideways speed, so thrust removes it.</para>
    /// <para>2. A goal inside the turning circle cuts thrust. The space brakes shrink that
    /// circle while the nose comes around, then the hull flies straight in.</para>
    /// <para>3. A full lap around a goal without getting closer always ends in a stop and a
    /// straight run, whatever caused it.</para>
    /// Pure math on XZ. The caller passes toroidal offsets.
    /// </summary>
    public static class ShipSteeringLogic
    {
        /// <summary>
        /// Slow enough to turn on the spot. Above the fastest orbit ring (about 1.1), so a
        /// hull the passive orbit motor is carrying still counts as stopped.
        /// </summary>
        const float SettledSpeed = 1.3f;
        /// <summary>
        /// A realign starts this much above the speed that ends it. Without the gap, a hull
        /// sitting at that speed switched thrust on and off every tick.
        /// </summary>
        const float RealignSpeedGap = 1.35f;
        /// <summary>Nose this close to the path (about 15 degrees) ends a realign.</summary>
        const float AlignedDot = 0.966f;
        /// <summary>Thrust starts once the nose is within about 53 degrees of the heading.</summary>
        const float ThrustOnDot = 0.6f;
        /// <summary>Thrust then stays on until the nose is about 75 degrees off.</summary>
        const float ThrustOffDot = 0.25f;
        /// <summary>Most the nose leans off the goal to cancel drift (about 63 degrees).</summary>
        const float MaxLean = 1.1f;
        /// <summary>Radians around a goal, with no progress, that count as circling it.</summary>
        const float LoopSweep = 5.5f;
        /// <summary>Shortest time the fight throttle holds, so thrust does not flicker.</summary>
        const float FightThrottleHold = 0.3f;
        // Fight sweeps count only what this hull causes. In an even fight the enemy adds as much
        // again, so the line really turns about twice these angles.
        /// <summary>Net turn of a fight (about 17 degrees) that starts choosing the side.</summary>
        const float UnwindSweep = 0.3f;
        /// <summary>Most turning a fight remembers (about 100 degrees, one pass and the way back).</summary>
        const float MaxSweep = 1.75f;
        /// <summary>Turn within one pass (about 50 degrees) that ends the pass.</summary>
        const float PassSweep = 0.9f;
        /// <summary>Least angle off the enemy when flying past it (about 37 degrees).</summary>
        const float PassAngle = 0.65f;
        /// <summary>Nose this far off the enemy (about 20 degrees) already picks the side.</summary>
        const float PassCommit = 0.35f;
        /// <summary>Nose this far to the wrong side of the enemy (about 12 degrees) holds thrust.</summary>
        const float WrongSideAngle = 0.2f;
        /// <summary>Nose this far to the unwinding side (about 9 degrees) frees thrust again.</summary>
        const float RightSideAngle = 0.15f;
        /// <summary>Least lean to the unwinding side once a fight has turned far (about 20 degrees).</summary>
        const float UnwindLean = 0.35f;
        /// <summary>Turn needed to come back in after a pass (about 110 degrees).</summary>
        const float TurnBackAngle = 1.9f;
        /// <summary>
        /// Longest a break-away lasts when the enemy keeps up, on top of the hull's own
        /// <see cref="ShipSteeringMemory.TurnaroundSeconds"/>.
        /// </summary>
        const float BreakAwaySeconds = 1.5f;
        /// <summary>Shortest attack pass, so a hull that could not get clear still shoots.</summary>
        const float PassMinSeconds = 1.5f;
        // --- Fights with a titan in them ---
        /// <summary>A strafing run slides past a titan this many times the room it needs.</summary>
        const float StrafeScale = 1.6f;
        /// <summary>Thrust, which pulls the run inward, stops this close to the strafing distance.</summary>
        const float StrafeCoastScale = 1.15f;
        /// <summary>Share of top speed a strafing run never coasts below, so it does not park.</summary>
        const float StrafeMinSpeed = 0.5f;
        /// <summary>A run that got this many times the room from a titan flies out at once.</summary>
        const float TitanBreakScale = 1.1f;
        /// <summary>Turn within one strafing run (about 125 degrees) that ends it.</summary>
        const float StrafeSweep = 2.2f;
        /// <summary>Angle off the titan when flying out (about 100 degrees): away, not past it.</summary>
        const float StrafeExitAngle = 1.75f;
        /// <summary>Swerve starts with this much more time than it needs.</summary>
        const float ClearTimeMargin = 1.35f;
        /// <summary>Least angle off the titan while swerving (about 80 degrees).</summary>
        const float ClearAngle = 1.4f;
        /// <summary>Nose must be this far to the outside (sine) before thrust helps a swerve.</summary>
        const float ClearThrustSine = 0.3f;

        /// <summary>
        /// Heading and thrust for a trip to <see cref="ShipSteeringLeg.ToGoal"/>.
        /// </summary>
        public static bool Travel(
            ref ShipSteeringMemory memory,
            in ShipSteeringHull hull,
            in ShipSteeringLeg leg,
            out float2 heading)
        {
            heading = leg.Heading;
            memory.FightBearing = float2.zero;
            if (memory.Mode == ShipSteeringMode.BreakAway)
                memory.Mode = ShipSteeringMode.Fly;

            float dist = math.length(leg.ToGoal);
            if (dist <= math.max(0.05f, leg.ArriveRadius) && !leg.WantThrust)
            {
                // Parked on the goal.
                memory = default;
                return false;
            }

            float2 toGoal = leg.ToGoal / math.max(dist, 0.05f);
            bool looped = NoteGoalLoop(ref memory, toGoal, dist);
            float speed = math.length(hull.Velocity);
            float settled = math.max(SettledSpeed, hull.MaxSpeed * 0.2f);

            // --- Orbit ring between the hull and the goal ---
            // Braking in here starts the passive orbit motor, and one tick of thrust is not
            // enough to leave it. Turn while the ring carries the hull, then hold thrust
            // until the ring is behind it.
            bool ringTrap = leg.InOrbitRing && leg.RingInTheWay && !leg.Detour;
            if (memory.Mode == ShipSteeringMode.LeaveRing && !ringTrap)
                memory.Mode = ShipSteeringMode.Fly;
            if (ringTrap)
            {
                heading = toGoal;
                float facing = math.dot(hull.Nose, toGoal);
                bool leaving = facing >= (memory.Mode == ShipSteeringMode.LeaveRing ? ThrustOnDot : AlignedDot);
                memory.Mode = leaving ? ShipSteeringMode.LeaveRing : ShipSteeringMode.Realign;
                return Latch(ref memory, leaving);
            }

            // --- Goal inside the turning circle, or already circling it ---
            if (memory.Mode != ShipSteeringMode.Realign &&
                (looped || (leg.WantThrust && !leg.Detour && !leg.NeverCoast && speed > settled * RealignSpeedGap &&
                            !CanReach(in hull, toGoal, dist, leg.ArriveRadius, 1f))))
                memory.Mode = ShipSteeringMode.Realign;

            if (memory.Mode == ShipSteeringMode.Realign)
            {
                bool aligned = math.dot(hull.Nose, leg.Heading) >= AlignedDot;
                bool slowEnough = speed <= settled ||
                                  (memory.GoalSweep != 0f || !leg.Detour) &&
                                  CanReach(in hull, toGoal, dist, leg.ArriveRadius, 0.6f);
                if (!aligned || !slowEnough)
                    return Latch(ref memory, false);
                memory.Mode = ShipSteeringMode.Fly;
            }

            if (!leg.Detour)
                heading = LeanAgainstDrift(in hull, toGoal);

            if (!leg.WantThrust)
                return Latch(ref memory, false);
            if (leg.NeverCoast && leg.InOrbitRing)
                return Latch(ref memory, true);

            // Thrust along a nose that still points somewhere else only adds drift.
            float face = math.dot(hull.Nose, heading);
            return Latch(ref memory, face >= (memory.Thrusting != 0 ? ThrustOffDot : ThrustOnDot));
        }

        static bool Latch(ref ShipSteeringMemory memory, bool thrust)
        {
            memory.Thrusting = (byte)(thrust ? 1 : 0);
            return thrust;
        }

        /// <summary>
        /// Heading toward the goal, turned against sideways speed. The lean is capped by how
        /// much yaw the hull has left to undo it: a titan that leans too far is still leaning
        /// after the drift is gone, and weaves.
        /// </summary>
        public static float2 LeanAgainstDrift(in ShipSteeringHull hull, float2 toGoal)
        {
            float closing = math.dot(hull.Velocity, toGoal);
            float2 drift = hull.Velocity - toGoal * closing;
            float driftSpeed = math.length(drift);
            if (driftSpeed < 0.05f)
                return toGoal;

            float forward = math.max(hull.MaxSpeed * 0.25f, hull.MaxSpeed - closing);
            float lean = math.atan2(driftSpeed, math.max(0.1f, forward));
            float undo = math.sqrt(2f * math.max(0.05f, hull.TurnRate) * driftSpeed / math.max(0.1f, hull.Acceleration));
            lean = math.min(math.min(lean, undo * 0.9f), MaxLean);
            return toGoal * math.cos(lean) - drift / driftSpeed * math.sin(lean);
        }

        /// <summary>
        /// True when a full-rate turn at this speed passes within <paramref name="radius"/> of
        /// the goal. The turning circle is the wider of what the nose can yaw and what thrust
        /// can bend. <paramref name="scale"/> under 1 asks for that much margin.
        /// </summary>
        public static bool CanReach(
            in ShipSteeringHull hull, float2 toGoal, float dist, float radius, float scale)
        {
            float speed = math.length(hull.Velocity);
            if (speed < 0.1f || dist <= radius)
                return true;

            float turn = math.max(
                speed / math.max(0.05f, hull.TurnRate),
                speed * speed / math.max(0.1f, hull.Acceleration));
            float closing = math.dot(hull.Velocity, toGoal);
            if (closing < 0f)
            {
                // Flying away. Thrust stops that once the nose is on the goal. Before then a
                // wide U-turn is only worth it when the goal is well outside it.
                return math.dot(hull.Nose, toGoal) >= AlignedDot || dist * scale > turn * 2f;
            }

            float side = dist * math.length(hull.Velocity - toGoal * closing) / speed;
            if (side <= radius)
                return true;
            float widest = (dist * dist - radius * radius) / (2f * (side - radius));
            return turn <= widest * scale;
        }

        /// <summary>
        /// Adds up how far the hull has flown around the goal since it last got closer.
        /// True once that is nearly a full lap. A goal that jumps is a new goal.
        /// </summary>
        static bool NoteGoalLoop(ref ShipSteeringMemory memory, float2 toGoal, float dist)
        {
            float step = SignedAngle(memory.GoalBearing, toGoal);
            bool fresh = math.lengthsq(memory.GoalBearing) < 0.5f ||
                         math.abs(dist - memory.GoalDistance) > 3f ||
                         (math.abs(step) > 0.5f && dist > 4f);
            memory.GoalBearing = toGoal;
            memory.GoalDistance = dist;
            if (fresh || dist < memory.GoalBest - math.max(1f, memory.GoalBest * 0.15f))
            {
                memory.GoalBest = dist;
                memory.GoalSweep = 0f;
                return false;
            }

            memory.GoalSweep += step;
            if (math.abs(memory.GoalSweep) < LoopSweep)
                return false;
            memory.GoalBest = dist;
            memory.GoalSweep = 0f;
            return true;
        }

        /// <summary>
        /// Picks the attack pass or the break-away for a ship fight.
        /// <para>
        /// Two hulls that keep their noses on each other can only close in and spin, because
        /// neither can thrust backward. A fight is flown as passes instead: go in firing, fly
        /// straight past, and turn back in from the far side. Turning the line between the
        /// ships too far one way ends a pass early.
        /// </para>
        /// <paramref name="side"/> comes in as the weave side and leaves as the side that
        /// unwinds the circling so far (+1 is left of the line to the enemy). Returns true
        /// while breaking away, and then <paramref name="heading"/> is the way out.
        /// <paramref name="room"/> is the center distance that keeps both hulls apart when one
        /// of them is a titan. 0 is a fight between regular hulls.
        /// </summary>
        public static bool FightPass(
            ref ShipSteeringMemory memory,
            float2 nose,
            float2 ownVelocity,
            float2 toEnemy,
            float dist,
            float breakRange,
            float returnRange,
            float room,
            float now,
            float dt,
            ref sbyte side,
            out float2 heading)
        {
            heading = toEnemy;
            // Both ranges are center distances, and a titan's hull alone can reach past them.
            float titanBreak = math.max(breakRange, room * TitanBreakScale);
            returnRange += titanBreak - breakRange;
            breakRange = titanBreak;
            float step = SignedAngle(memory.FightBearing, toEnemy);
            if (math.lengthsq(memory.FightBearing) < 0.5f || (math.abs(step) > 0.5f && dist > 4f))
            {
                // A new fight, or a new enemy in the same one.
                memory.FightSweep = 0f;
                memory.FightPassSweep = 0f;
                memory.FightPhaseUntil = 0f;
                memory.Mode = ShipSteeringMode.Fly;
            }
            else
            {
                // Only turning this hull causes counts. An enemy flying rings around it is no
                // reason to stop shooting. And only the last pass or so counts: a total for
                // the whole fight would be paid back at once, as one long circle back.
                float slide = toEnemy.x * ownVelocity.y - toEnemy.y * ownVelocity.x;
                float swept = memory.FightSweep - slide * dt / math.max(1f, dist);
                memory.FightSweep = math.clamp(swept, -MaxSweep, MaxSweep);
                memory.FightPassSweep += memory.FightSweep - swept;
            }
            memory.FightBearing = toEnemy;

            // Flying left turns the line right (negative), so a line that has turned left is
            // brought back by flying left.
            if (math.abs(memory.FightSweep) > UnwindSweep)
                side = memory.FightSweep > 0f ? (sbyte)1 : (sbyte)-1;
            else if (side == 0)
                side = 1;

            if (memory.Mode == ShipSteeringMode.BreakAway)
            {
                bool past = math.dot(memory.FightHeading, toEnemy) < 0f;
                if ((past && dist + memory.OutrunDistance >= returnRange) || now >= memory.FightPhaseUntil)
                {
                    memory.Mode = ShipSteeringMode.Fly;
                    memory.FightPassSweep = memory.FightSweep;
                    memory.FightPhaseUntil = now + PassMinSeconds;
                }
            }
            else if (now >= memory.FightPhaseUntil &&
                     (dist <= breakRange ||
                      (dist <= returnRange &&
                       math.abs(memory.FightSweep - memory.FightPassSweep) > (room > 0f ? StrafeSweep : PassSweep))))
            {
                memory.Mode = ShipSteeringMode.BreakAway;
                memory.FightPhaseUntil = now + BreakAwaySeconds + memory.TurnaroundSeconds;

                // A nose already off to one side goes past on that side, unless that adds to
                // the circle.
                float off = SignedAngle(toEnemy, nose);
                bool woundUp = math.abs(memory.FightSweep) > PassSweep;
                float pass = !woundUp && math.abs(off) > PassCommit ? math.sign(off) : side;
                float passAngle = PassAngle;
                if (room > 0f)
                {
                    // Too big to cut across. Keep going the way the run was sliding, and out.
                    float slide = toEnemy.x * ownVelocity.y - toEnemy.y * ownVelocity.x;
                    pass = math.abs(slide) > 0.5f ? math.sign(slide) : side;
                    passAngle = math.max(StrafeExitAngle, LaneAngle(room, dist));
                }
                memory.FightHeading = off * pass >= passAngle ? nose : Rotate(toEnemy, passAngle * pass);
            }

            if (memory.Mode != ShipSteeringMode.BreakAway)
                return false;
            heading = memory.FightHeading;
            return true;
        }

        /// <summary>
        /// Angle off the enemy's center that flies past <paramref name="room"/> away from it.
        /// 0 when there is no room to keep.
        /// </summary>
        public static float LaneAngle(float room, float dist) =>
            room <= 0f ? 0f : math.asin(math.min(1f, room / math.max(dist, 0.05f)));

        /// <summary>
        /// Attack run on a titan. Flying past close enough to be worth it would point the nose
        /// away from the hull, so the ship slides around it instead: in beside the hull, guns on
        /// it, with thrust bending the path around. <see cref="FightPass"/> ends the run after
        /// about a third of a lap. <paramref name="heading"/> comes in as the weave and stays
        /// that way while the path already clears the hull. <paramref name="maxLean"/> keeps the
        /// nose inside the shot cone. Returns the throttle.
        /// </summary>
        public static bool Strafe(
            ref ShipSteeringMemory memory,
            in ShipSteeringHull hull,
            float2 toEnemy,
            float dist,
            float room,
            float ownSpeed,
            float maxLean,
            float now,
            ref sbyte side,
            ref float2 heading)
        {
            float strafe = room * StrafeScale;
            float closing = math.dot(hull.Velocity, toEnemy);
            float across = toEnemy.x * hull.Velocity.y - toEnemy.y * hull.Velocity.x;
            // Close in, the side the ship already slides to is the only one left.
            if (dist < strafe * 1.6f && math.abs(across) > 0.5f)
                side = across > 0f ? (sbyte)1 : (sbyte)-1;
            float outside = side >= 0 ? 1f : -1f;

            if (closing > 0f && dist * across * outside < strafe * math.length(hull.Velocity))
            {
                float2 lane = LeanAgainstDrift(in hull, Rotate(toEnemy, LaneAngle(strafe, dist) * outside));
                heading = Rotate(toEnemy, math.clamp(SignedAngle(toEnemy, lane) * outside, 0f, maxLean) * outside);
            }

            if (now < memory.FightThrottleUntil)
                return memory.Thrusting != 0;
            bool coast = dist < strafe * StrafeCoastScale &&
                         ownSpeed > hull.MaxSpeed * StrafeMinSpeed &&
                         closing > -hull.MaxSpeed * 0.25f;
            bool thrust = !coast && math.dot(hull.Nose, heading) >= ThrustOnDot;
            if (thrust != (memory.Thrusting != 0))
                memory.FightThrottleUntil = now + FightThrottleHold;
            return Latch(ref memory, thrust);
        }

        /// <summary>
        /// Swerves off a titan while there is still time. The nose can be clear of the hull
        /// while the ship still slides at it, so this looks at where the ship is really going:
        /// <see cref="ShipSteeringHull.Velocity"/> relative to the enemy. It acts only once
        /// turning and thrusting sideways would take nearly all the time that is left, so an
        /// attack run keeps its aim until then. Returns true while swerving.
        /// </summary>
        public static bool KeepClear(
            in ShipSteeringHull hull,
            float2 toEnemy,
            float dist,
            float room,
            ref sbyte side,
            ref float2 heading,
            ref bool thrust)
        {
            if (room <= 0f)
                return false;

            float closing = math.dot(hull.Velocity, toEnemy);
            if (closing <= 0.05f)
                return false;

            // Positive slides past on the left of the enemy. Go on around the side the ship is
            // already sliding to: changing sides means crossing in front of the hull.
            float across = toEnemy.x * hull.Velocity.y - toEnemy.y * hull.Velocity.x;
            float outside = math.abs(across) > 0.5f ? math.sign(across) : side >= 0 ? 1f : -1f;
            float shortBy = room - dist * across * outside / math.length(hull.Velocity);
            if (shortBy <= 0f)
                return false;

            float2 outward = new float2(-toEnemy.y, toEnemy.x) * outside;
            float turn = math.acos(math.clamp(math.dot(hull.Nose, outward), -1f, 1f));
            float needed = turn / math.max(0.05f, hull.TurnRate) +
                           math.sqrt(2f * shortBy / math.max(0.1f, hull.Acceleration));
            if (math.max(0f, dist - room) > closing * needed * ClearTimeMargin)
                return false;

            side = (sbyte)outside;
            heading = Rotate(toEnemy, math.max(ClearAngle, LaneAngle(room, dist)) * outside);
            // Until the nose is on the outside, thrust only drives the ship in harder.
            thrust = math.dot(hull.Nose, outward) > ClearThrustSine;
            return true;
        }

        /// <summary>
        /// Heading for the way in. Coming about after a pass leaves the hull sliding around the
        /// enemy the same way as before, so the next pass would add to the circle. The nose
        /// leans against that slide until it is gone. <paramref name="maxLean"/> keeps the lean
        /// inside the shot cone once the guns are in range.
        /// </summary>
        public static float2 FightLean(
            in ShipSteeringMemory memory,
            in ShipSteeringHull hull,
            float2 ownVelocity,
            float2 toEnemy,
            float2 heading,
            float maxLean)
        {
            float unwind = UnwindSide(in memory);
            if (memory.Mode == ShipSteeringMode.BreakAway || unwind == 0f)
                return heading;

            // Sliding left of the line unwinds a fight that has turned left.
            float lean = math.abs(memory.FightSweep) > PassSweep ? UnwindLean : 0f;
            ShipSteeringHull own = hull;
            own.Velocity = ownVelocity;
            if (SignedAngle(toEnemy, ownVelocity) * unwind < 0f)
                lean = math.max(lean, SignedAngle(toEnemy, LeanAgainstDrift(in own, toEnemy)) * unwind);
            lean = math.min(lean, maxLean);
            return lean > SignedAngle(toEnemy, heading) * unwind ? Rotate(toEnemy, lean * unwind) : heading;
        }

        /// <summary>+1 or -1 for the side that unwinds this fight. 0 while it has hardly turned.</summary>
        static float UnwindSide(in ShipSteeringMemory memory) =>
            math.abs(memory.FightSweep) > UnwindSweep ? math.sign(memory.FightSweep) : 0f;

        /// <summary>
        /// Throttle for a ship fight. <see cref="ShipSteeringHull.Velocity"/> is relative to
        /// the enemy and <paramref name="ownVelocity"/> is over the ground. Thrust stops while
        /// the nose is still swinging around, or while the hull slides sideways faster than the
        /// nose can follow or the engines can bend, because thrust then only feeds the circle.
        /// A slow hull thrusts again, so it does not park in front of the guns.
        /// </summary>
        public static bool FightThrust(
            ref ShipSteeringMemory memory,
            in ShipSteeringHull hull,
            float2 toEnemy,
            float dist,
            float hold,
            float2 heading,
            float2 ownVelocity,
            float now)
        {
            float closing = math.dot(hull.Velocity, toEnemy);
            memory.TurnaroundSeconds = TurnBackAngle / math.max(0.2f, hull.TurnRate) +
                                       hull.MaxSpeed / math.max(0.5f, hull.Acceleration);
            memory.OutrunDistance = closing < 0f
                ? closing * closing / (2f * math.max(math.max(0.5f, hull.Brake), hull.Acceleration))
                : 0f;
            if (now < memory.FightThrottleUntil)
                return memory.Thrusting != 0;

            float ownSpeed = math.length(ownVelocity);
            // Doubled, because in an even fight the enemy slides the other way just as fast.
            float crossing = 2f * math.length(ownVelocity - toEnemy * math.dot(ownVelocity, toEnemy));
            float face = math.dot(hull.Nose, heading);
            bool brake;
            float slowest = hull.MaxSpeed * 0.4f;
            if (memory.Mode == ShipSteeringMode.BreakAway)
                brake = face < 0f;
            else if (SignedAngle(toEnemy, hull.Nose) * UnwindSide(in memory) <
                     (math.abs(memory.FightSweep) > PassSweep ? RightSideAngle : -WrongSideAngle))
            {
                // Coming about on the side that adds to the circle. Once the fight has turned
                // far, the nose has to be all the way across first: a slow hull that thrusts
                // early is past the enemy before it gets there.
                brake = true;
                // Nearly stop while closing, or a titan drifts into range still half turned.
                slowest = hull.MaxSpeed * (closing > 0f ? 0.1f : 0.25f);
            }
            else
                brake = face < ThrustOnDot ||
                        crossing > dist * hull.TurnRate * 0.8f ||
                        crossing * crossing > dist * hull.Acceleration ||
                        (dist < hold && closing > hull.MaxSpeed * 0.8f);
            brake &= ownSpeed > slowest;
            if (brake == (memory.Thrusting == 0))
                return !brake;

            memory.FightThrottleUntil = now + FightThrottleHold;
            return Latch(ref memory, !brake);
        }

        static float2 Rotate(float2 dir, float radians)
        {
            math.sincos(radians, out float s, out float c);
            return new float2(dir.x * c - dir.y * s, dir.x * s + dir.y * c);
        }

        static float SignedAngle(float2 from, float2 to) =>
            math.atan2(from.x * to.y - from.y * to.x, math.dot(from, to));
    }
}
