using TitanOrbit.Generation;
using Unity.Mathematics;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// Turning against something solid. The nose of a turning ship moves, so it presses on what it
    /// touches, with the ship's turn engine behind it. That force acts on both sides: it pushes the
    /// other hull, pushes this one back, and holds up the turn. Mass, hull length, and how far from
    /// the center the hulls touch decide how much of each.
    /// <para>
    /// The turn engine can only push so hard (<see cref="TurnAcceleration"/>). That limit is what
    /// makes a heavy ship hard to move. Without it the nose swept through at full speed and the
    /// overlap was slid apart for free.
    /// </para>
    /// </summary>
    public static partial class ShipCollisionImpulseLogic
    {
        /// <summary>
        /// Sets how hard a turn pushes: the engine could bring the ship from still to its full
        /// turn speed in this many seconds. Lower lets every ship push harder with its nose.
        /// Higher makes contacts feel heavier.
        /// </summary>
        public const float TurnSpinUpSeconds = 1f;

        /// <summary>
        /// A turn always pushes with at least this many times the ship's own space brakes.
        /// Otherwise a slow turner parked against a big ship could never push itself off.
        /// </summary>
        public const float TurnPushOverBrakes = 1.1f;

        /// <summary>
        /// Share of its turn a blocked ship always keeps, by sliding itself off the contact.
        /// The other hull is not moved by this. Without it a ship thrusting into a wall is stuck there.
        /// </summary>
        public const float BlockedTurnShare = 0.1f;

        /// <summary>
        /// Fastest a contact may spin a hull, in radians per second. A push near the center would
        /// otherwise whip a light ship around. Past this the push moves the hull instead.
        /// </summary>
        public const float MaxPushedSpin = 3f;

        /// <summary>Passes over all turning contacts in one tick. Fixed so every peer matches.</summary>
        public const int TurnIterations = 8;

        /// <summary>Speed into the contact (world units / second) a turn needs before it counts as pressing.</summary>
        public const float TurnPressSpeed = 0.01f;

        /// <summary>Flat sides that share less than this (world units) count as one point.</summary>
        const float MinFlatContactWidth = 0.05f;

        /// <summary>One hull's turn while the contacts of a tick are solved.</summary>
        public struct TurnBody
        {
            /// <summary>Yaw speed right now, in radians per second.</summary>
            public float Rate;

            /// <summary>Yaw speed the flight step asked for.</summary>
            public float Wanted;

            /// <summary>Twist the turn engine can hold for this tick (yaw inertia × yaw speed).</summary>
            public float MaxTwist;

            /// <summary>Twist the contacts have put on the hull so far. The engine holds it up.</summary>
            public float Twist;
        }

        /// <summary>How fast the turn engine could speed the ship up, in radians per second squared.</summary>
        /// <param name="turnRate">Full turn speed in radians per second.</param>
        /// <param name="halfExtents">World XZ half size of the hull.</param>
        /// <param name="brakeDeceleration">This ship's space brakes at its current mass.</param>
        public static float TurnAcceleration(float turnRate, float2 halfExtents, float brakeDeceleration)
        {
            // A box pushing with its corner moves itself at a third of (reach × turn acceleration).
            float reach = math.max(0.5f, math.length(halfExtents));
            float overBrakes = 3f * TurnPushOverBrakes * math.max(0f, brakeDeceleration) / reach;
            return math.max(math.max(0f, turnRate) / TurnSpinUpSeconds, overBrakes);
        }

        /// <summary>
        /// Speed along <paramref name="normal"/> that one radian per second of yaw gives a point at
        /// <paramref name="arm"/> from the ship's center. Zero when the push goes through the center.
        /// </summary>
        public static float TurnLever(float3 arm, float3 normal)
        {
            return arm.z * normal.x - arm.x * normal.z;
        }

        /// <summary>
        /// Takes <paramref name="closing"/> out of one contact point. The engines push the hulls
        /// apart as hard as they can hold. What is left over turns the weaker one back.
        /// </summary>
        /// <param name="closing">Speed the point still closes at. Above 0.</param>
        /// <param name="inverseMassA">1 / mass. 0 for something that cannot move.</param>
        /// <param name="leverA"><see cref="TurnLever"/> of the point on A, with the normal from B to A.</param>
        /// <returns>Impulse along the normal, for A. B gets the opposite.</returns>
        public static float SolveTurnPress(
            float closing,
            float inverseMassA, float leverA, ref TurnBody a,
            float inverseMassB, float leverB, ref TurnBody b)
        {
            float inverseMass = inverseMassA + inverseMassB;
            float holdA = TurnHold(in a, leverA);
            float holdB = TurnHold(in b, -leverB);
            float hold = math.min(holdA, holdB);
            float push = closing / math.max(inverseMass, 1e-8f);
            float impulse = math.min(push, hold);
            a.Twist += impulse * leverA;
            b.Twist -= impulse * leverB;
            float left = closing - impulse * inverseMass;
            if (left <= 0f || push <= hold)
                return impulse;

            // Two equal ships share it. A clearly weaker one takes all of it. A smooth split, so a
            // tiny mass difference between client and server cannot flip who gives way.
            float shareA = TurnGiveShare(holdA, holdB);
            float given = 0f;
            if (shareA > 0f)
                given += GiveTurn(ref a, left * shareA, leverA);
            if (shareA < 1f)
                given += GiveTurn(ref b, left * (1f - shareA), -leverB);
            return impulse + math.max(0f, left - given) / math.max(inverseMass, 1e-8f);
        }

        /// <summary>Turns a hull so its contact point gives way at up to <paramref name="speed"/>.</summary>
        /// <returns>The speed it really gave, less when the hull already spins as fast as it may.</returns>
        static float GiveTurn(ref TurnBody body, float speed, float lever)
        {
            float limit = math.max(MaxPushedSpin, math.abs(body.Wanted));
            float before = body.Rate;
            body.Rate = math.clamp(before + speed / lever, -limit, limit);
            return (body.Rate - before) * lever;
        }

        /// <summary>
        /// Impulse this hull's turn engine can still hold up at one contact point. Unlimited when
        /// the push goes through the center, because then it does not turn the hull.
        /// </summary>
        /// <param name="lever">Yaw twist that one unit of impulse puts on this hull.</param>
        static float TurnHold(in TurnBody body, float lever)
        {
            float reach = math.abs(lever);
            if (reach < 1e-3f)
                return float.MaxValue;
            return math.max(0f, body.MaxTwist - math.sign(lever) * body.Twist) / reach;
        }

        /// <summary>Share of the leftover turn A gives up. 0.5 when both hold equally well.</summary>
        static float TurnGiveShare(float holdA, float holdB)
        {
            if (holdA >= float.MaxValue)
                return 0f;
            if (holdB >= float.MaxValue)
                return 1f;
            float squareA = holdA * holdA;
            float squareB = holdB * holdB;
            float a = squareA * squareA;
            float b = squareB * squareB;
            return a + b > 1e-20f ? b / (a + b) : 0.5f;
        }

        /// <summary>
        /// Yaw speed after contacts, with the small part of the turn a blocked ship keeps
        /// (<see cref="BlockedTurnShare"/>). Fades out for a hull that is being turned backward.
        /// </summary>
        public static float KeepBlockedTurn(in TurnBody body)
        {
            if (math.abs(body.Wanted) < 1e-5f)
                return body.Rate;
            float share = body.Rate / body.Wanted;
            if (share >= BlockedTurnShare || share <= -1f)
                return body.Rate;
            return body.Wanted * (share >= 0f ? BlockedTurnShare : math.lerp(-1f, BlockedTurnShare, 1f + share));
        }

        /// <summary>
        /// A hull that turns while it touches a rock. The rock cannot move, so the turn engine
        /// pushes the ship itself away, and the turn waits until there is room.
        /// </summary>
        /// <param name="contact">What <see cref="ResolveAsteroidContact"/> found for this rock. Velocity and placement are updated.</param>
        /// <param name="turn">The ship's turn this tick. Loses what the rock blocked.</param>
        public static void TurnAgainstRock(
            ref AsteroidContactResult contact,
            ref TurnBody turn,
            float3 shipPosition,
            float3 rockPosition,
            float rockRadius,
            float shipMass,
            float mapW,
            float mapH,
            float dt)
        {
            if (!contact.StartedInside || contact.PunchThrough)
                return;

            float3 n = contact.NormalShipFromRock;
            float3 arm = ToroidalMapEcs.ShortestOffsetXZ(shipPosition, rockPosition, mapW, mapH) + n * rockRadius;
            float lever = TurnLever(arm, n);
            float pressing = -turn.Rate * lever;
            if (pressing <= TurnPressSpeed)
                return;

            // Only the part that digs in. A nose with a gap in front of it may still swing into it.
            float closing = math.min(
                pressing - math.dot(contact.Velocity, n),
                (contact.Penetration - WallRestingOverlap) / dt);
            if (closing <= 1e-4f)
                return;

            float inverseMass = 1f / math.max(MinCollisionMass, shipMass);
            var rock = new TurnBody();
            float impulse = SolveTurnPress(closing, inverseMass, lever, ref turn, 0f, 0f, ref rock);
            float3 push = n * (impulse * inverseMass);
            contact.Velocity += push;

            float kept = KeepBlockedTurn(in turn);
            float slide = math.clamp(-(kept - turn.Rate) * lever, 0f, closing) * dt;
            turn.Rate = kept;

            SurfaceCorrection(
                float3.zero, n, 0f, true, contact.Penetration - closing * dt, contact.BounceScale, out float3 old);
            contact.DeltaPosition = old + push * dt + n * slide;
        }

        /// <summary>
        /// Where two touching hulls press on each other. Two flat sides touch along a line, and a
        /// turn presses with one end of it, so both ends are returned with their own depth. A depth
        /// below 0 is a gap. A corner is one point.
        /// </summary>
        /// <returns>1 or 2 points.</returns>
        public static int TurnContactPoints(
            in ShipShipRigidContact contact,
            quaternion rotationA,
            in GemCollectMath.HullCollectFootprint footprintA,
            quaternion rotationB,
            in GemCollectMath.HullCollectFootprint footprintB,
            out float3 point0,
            out float depth0,
            out float3 point1,
            out float depth1)
        {
            point0 = contact.ContactPoint;
            depth0 = contact.Penetration;
            point1 = point0;
            depth1 = depth0;
            float2 n = contact.NormalAFromB.xz;
            if (math.lengthsq(n) < 1e-8f
                || !TryPlanarAxes(rotationA, out float2 axisAX, out float2 axisAZ)
                || !TryPlanarAxes(rotationB, out float2 axisBX, out float2 axisBZ))
                return 1;
            n = math.normalize(n);
            if (!FaceAligned(n, axisAX) && !FaceAligned(n, axisAZ)
                && !FaceAligned(n, axisBX) && !FaceAligned(n, axisBZ))
                return 1;

            float2 tangent = new float2(-n.y, n.x);
            FacingEdge(
                contact.CenterA.xz, axisAX, axisAZ, RoundedInnerHalf(footprintA.HalfExtents, footprintA.Bevel),
                -n, tangent, out float2 a0, out float2 a1);
            FacingEdge(
                contact.CenterB.xz, axisBX, axisBZ, RoundedInnerHalf(footprintB.HalfExtents, footprintB.Bevel),
                n, tangent, out float2 b0, out float2 b1);
            float lo = math.max(math.dot(a0, tangent), math.dot(b0, tangent));
            float hi = math.min(math.dot(a1, tangent), math.dot(b1, tangent));
            if (hi - lo < MinFlatContactWidth)
                return 1;

            float bevelA = math.max(0f, footprintA.Bevel);
            float bevelB = math.max(0f, footprintB.Bevel);
            EdgeContact(lo, n, tangent, a0, a1, bevelA, b0, b1, bevelB, out point0, out depth0);
            EdgeContact(hi, n, tangent, a0, a1, bevelA, b0, b1, bevelB, out point1, out depth1);
            return 2;
        }

        /// <summary>Side of a rectangle that faces <paramref name="facing"/>, ordered along the tangent.</summary>
        static void FacingEdge(
            float2 center,
            float2 axisX,
            float2 axisZ,
            float2 half,
            float2 facing,
            float2 tangent,
            out float2 start,
            out float2 end)
        {
            float alongX = math.dot(axisX, facing);
            float alongZ = math.dot(axisZ, facing);
            bool xFace = math.abs(alongX) >= math.abs(alongZ);
            float2 face = xFace
                ? center + axisX * (math.sign(alongX) * half.x)
                : center + axisZ * (math.sign(alongZ) * half.y);
            float2 side = xFace ? axisZ * half.y : axisX * half.x;
            if (math.dot(side, tangent) < 0f)
                side = -side;
            start = face - side;
            end = face + side;
        }

        /// <summary>Contact point and depth of two facing edges at one place along the tangent.</summary>
        static void EdgeContact(
            float along,
            float2 n,
            float2 tangent,
            float2 a0,
            float2 a1,
            float bevelA,
            float2 b0,
            float2 b1,
            float bevelB,
            out float3 point,
            out float depth)
        {
            float surfaceA = HeightAt(along, n, tangent, a0, a1) - bevelA;
            float surfaceB = HeightAt(along, n, tangent, b0, b1) + bevelB;
            depth = surfaceB - surfaceA;
            float2 p = n * ((surfaceA + surfaceB) * 0.5f) + tangent * along;
            point = new float3(p.x, 0f, p.y);
        }

        static float HeightAt(float along, float2 n, float2 tangent, float2 start, float2 end)
        {
            float from = math.dot(start, tangent);
            float span = math.dot(end, tangent) - from;
            float t = span > 1e-5f ? math.saturate((along - from) / span) : 0.5f;
            return math.dot(math.lerp(start, end, t), n);
        }
    }
}
