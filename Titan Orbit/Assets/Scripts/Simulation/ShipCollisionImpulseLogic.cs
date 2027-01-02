using TitanOrbit.Generation;
using Unity.Mathematics;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// Shared contact math for ship bounce. Asteroids, planets, and moons use a 1D
    /// normal impulse. Ship↔ship is a planar rigid contact (surface normal, friction,
    /// yaw) so the predicted client and the server stay in lockstep. Unity Physics does
    /// not solve ship pairs.
    /// <para>
    /// Used by the deterministic tick and by world-wall bounce. Asteroid slide stays in
    /// <c>AsteroidColliderMaterialLogic.ApplyTangentialFriction</c>. Ship↔ship friction
    /// is applied here.
    /// </para>
    /// <para>
    /// [STANDARD] Classical contact impulse along a unit normal with coefficient of restitution
    /// <c>e</c>. Asteroids stay put, so the hull cannot keep an inward normal speed: the
    /// rebound is <c>e × closing × rockMass / (shipMass + rockMass)</c>, and <c>e</c>
    /// falls as ram damage approaches the rock's health. A hit that out-damages the rock
    /// does not rebound. Ship mass is the mobility total (hull mass + gems + people),
    /// the same weight as the speed tax. Planets and moons use the same formula with a much
    /// larger mass, and a moon's own orbit speed counts as part of the hit. Pressing or
    /// scraping along a surface costs sideways speed in proportion to how hard it presses.
    /// Ship↔ship is a plain elastic hit with those masses: momentum and energy are both kept,
    /// so equal ships trade speeds like billiard balls. It works on the rounded covering box.
    /// The normal is the rounded
    /// surface, not one box face. Friction scrubs the slide. An off-center hit yaws.
    /// A fresh hit leaves on the solved velocity for the rest of this step.
    /// Stopping on the contact and starting that speed on the next tick is the
    /// forward snap. A resting overlap is pushed clear along that normal.
    /// The next motor step keeps the solved velocity. It must not cancel it.
    /// </para>
    /// </summary>
    public static partial class ShipCollisionImpulseLogic
    {
        /// <summary>
        /// Default ship↔ship bounce (0 = sticky merge along the normal, 1 = perfectly elastic).
        /// Equal hulls exchange their closing speed. A ram into a stopped ship hands
        /// that speed across. This is not <c>AsteroidSettings.BounceRestitution</c>.
        /// </summary>
        public const float DefaultShipShipRestitution = 1f;

        /// <summary>
        /// Ship-vs-ship restitution on the deterministic tick for a real hit. 1 keeps all the
        /// energy: a ship that hits an equal parked ship stops, and the other leaves at its speed.
        /// </summary>
        public const float ShipShipTickRestitution = 1f;

        /// <summary>
        /// No slide scrub. Friction was removing sideways speed from the exchange, so
        /// the other hull never received that part of the hit. Space contact keeps
        /// the slide and trades only the closing speed.
        /// </summary>
        public const float ShipShipFriction = 0f;

        /// <summary>
        /// Passes that stop the closing speed left on pushing hulls once every bounce is done.
        /// Fixed so every peer matches.
        /// </summary>
        public const int ShipShipVelocityIterations = 4;

        /// <summary>
        /// Most two-ship bounces one tick works through, per contact. A bounce crosses a row of
        /// touching ships one pair at a time, so a pileup needs more than one each.
        /// </summary>
        public const int ShipShipBouncesPerContact = 8;

        /// <summary>
        /// Closing speeds within this of each other count as equal when picking the next bounce,
        /// so rounding cannot make client and server pick different pairs.
        /// </summary>
        public const float ShipShipSameSpeed = 1e-4f;

        /// <summary>
        /// Largest yaw one contact may add this tick, in degrees. The next drive
        /// slews the nose back toward the cursor. The spin is not stored.
        /// </summary>
        public const float ShipShipMaxYawDegrees = 15f;

        /// <summary>Fraction of an existing overlap removed in the position pass.</summary>
        public const float ShipShipOverlapSeparationFraction = 1f;

        /// <summary>
        /// Furthest a stuck pair is pushed apart in one tick, in world units.
        /// This is not a force. The bounce is the velocity exchange. 12 units was a
        /// teleport to unstick a deep overlap, and the snapshot then pulled the hull
        /// back. One tick only slides out by the planet cap. The new velocities
        /// carry the hulls the rest of the way.
        /// </summary>
        public const float ShipShipHullExitCap = ShipShipTickMaxSeparation;

        /// <summary>
        /// Upper bound kept for older callers. The tick eases an overlap by
        /// <see cref="RestingSeparationStep"/> so a scrum does not pop in one frame.
        /// </summary>
        public const float ShipShipOverlapSeparationCap = ShipShipHullExitCap;

        /// <summary>
        /// Approach slower than this (world units/sec along the normal) does not change
        /// velocity. Overlap still separates. Keeps resting hulls from vibrating.
        /// </summary>
        public const float ShipShipTickRestEpsilon = 0.05f;

        /// <summary>
        /// Largest positional split applied along a planet or moon normal in one tick.
        /// Ship and asteroid contacts stop at the time of impact instead.
        /// A deeper planet overlap slides out over later ticks.
        /// </summary>
        public const float ShipShipTickMaxSeparation = 0.75f;

        /// <summary>
        /// Resting overlap eases out by at most this distance per tick.
        /// About one slow-cruise step at 60 Hz. A fresh impact does not use this —
        /// it leaves on the bounced velocity for the rest of this step.
        /// </summary>
        public const float RestingSeparationStep = 0.15f;

        /// <summary>
        /// Closing speed at or below this is a push, not a hit: a rock, planet, or moon
        /// gives no rebound. One tick of thrust into a surface stays under it, so a hull
        /// held against a rock rests there instead of bouncing many times a second.
        /// </summary>
        public const float WallRestingClosingSpeed = 0.5f;

        /// <summary>
        /// Closing speed this far above the push speed gets the full designer restitution.
        /// With the 0.5 minimum push speed that is a 2.5 hit.
        /// </summary>
        public const float FullBounceSpeedAbovePush = 2f;

        /// <summary>
        /// Two ships closing slower than this are leaning on each other, not hitting. Low on
        /// purpose: any bump a player can see has to bounce the moment the hulls touch.
        /// </summary>
        public const float ShipShipMinPushSpeed = 0.25f;

        /// <summary>
        /// Two ships closing this far above their push speed bounce in full. Much narrower than
        /// <see cref="FullBounceSpeedAbovePush"/>: with that ramp a medium bump kept only part of
        /// its bounce, so the hulls stuck for a moment and then drifted apart.
        /// </summary>
        public const float ShipShipFullBounceAbovePush = 0.25f;

        /// <summary>
        /// How many ticks of a ship's own thrust still count as a push. 2 leaves room for
        /// friendly territory and OVERDRIVE, which speed the engine up by at most about 1.8.
        /// </summary>
        public const float PushTicksOfThrust = 2f;

        /// <summary>
        /// Overlap a resting hull keeps with a rock or planet. Staying in touch means the next tick
        /// still sees the contact, so the hull does not pop off the surface and fall back.
        /// </summary>
        public const float WallRestingOverlap = 0.02f;

        /// <summary>
        /// Safety cap on one tick of stacked ship-vs-ship separation. Same slide as
        /// <see cref="ShipShipTickMaxSeparation"/>, so several contacts in one tick
        /// still cannot teleport a hull.
        /// </summary>
        public const float ShipShipResolveMaxSeparation = ShipShipTickMaxSeparation;

        /// <summary>
        /// Client bounce against an interpolated remote (no <c>PhysicsVelocity</c>).
        /// Lower than <see cref="DefaultShipShipRestitution"/> so a frozen ghost does not
        /// feel like a magnetic wall.
        /// </summary>
        public const float InterpolatedRemoteRestitution = 0.32f;

        /// <summary>
        /// When hulls are still overlapping after the solver, force at least this relative
        /// normal speed (world units/sec) so they pop apart instead of resting inside each other.
        /// </summary>
        public const float MinShipShipSeparatingSpeed = 6f;

        /// <summary>
        /// Extra gap written on top of the measured penetration so the next physics step
        /// does not immediately re-generate a deep overlap. Applied only on the tick that
        /// clears the remaining overlap, so it does not stack across a multi-tick slide.
        /// </summary>
        public const float ShipShipDepenetrationSkin = 0.06f;

        /// <summary>
        /// Absolute cap on ship↔ship separation speed (world units/sec).
        /// At 60 Hz this is about 0.13 units per tick — a slide, not the solver's 25 u/s pop.
        /// </summary>
        public const float ShipShipMaxDepenetrationSpeed = 8f;

        /// <summary>
        /// Contacts closing slower than this (relative normal speed, world units/sec) do not
        /// change velocity. <c>MinShipShipSeparatingSpeed</c> stays unused — a 6 u/s kick
        /// chatters against a ~13.5 cruise.
        /// </summary>
        public const float ShipShipRestingClosingSpeed = 0.5f;

        /// <summary>
        /// Closing speed (world units/sec) that separates a light tap from a real impact.
        /// A tap uses restitution 0 (a small shared slowdown, no rebound). A faster close
        /// uses <c>AsteroidSettings.BounceRestitution</c> and may play the display ease.
        /// </summary>
        public const float ShipShipTapClosingSpeed = 2f;

        /// <summary>
        /// Default bounce when hitting an infinite-mass wall (planets / moons).
        /// Matches the old world-static material feel (~0.5).
        /// </summary>
        public const float DefaultInfiniteMassRestitution = 0.5f;

        /// <summary>
        /// Minimum mass used in impulse denominators so tiny / missing values do not explode Δv.
        /// Matches <see cref="ShipMassLogic.MinMass"/>.
        /// </summary>
        public const float MinCollisionMass = ShipMassLogic.MinMass;

        /// <summary>
        /// Collision mass of a body ships cannot move (asteroid, planet, or moon), from its
        /// Size × mass-per-size. <see cref="ApplyShipVsStaticMassiveImpulse"/> weighs the ship
        /// against it.
        /// </summary>
        /// <param name="bodySize"><c>AsteroidState.Size</c>, or the planet's scale for a planet or its moon.</param>
        /// <param name="massPerSize">The matching mass-per-size from <c>AsteroidSettings</c>.</param>
        /// <returns>Clamped positive mass for the impulse denominator.</returns>
        public static float ComputeBodyCollisionMass(float bodySize, float massPerSize)
        {
            float size = math.max(0.01f, bodySize);
            float per = math.max(0f, massPerSize);
            return math.max(MinCollisionMass, size * per);
        }

        /// <summary>
        /// Classical 1D impulse scalar along the contact normal.
        /// Only closing contacts (relative normal speed &lt; 0) produce a non-zero impulse.
        /// </summary>
        /// <param name="velocityA">Linear velocity of body A before the impulse.</param>
        /// <param name="velocityB">Linear velocity of body B before the impulse.</param>
        /// <param name="normalAFromB">Unit normal pointing from B toward A (separation direction for A).</param>
        /// <param name="massA">Mass of A (≥ <see cref="MinCollisionMass"/>).</param>
        /// <param name="massB">Mass of B (≥ <see cref="MinCollisionMass"/>).</param>
        /// <param name="restitution">Bounce coefficient in [0, 1].</param>
        /// <returns>
        /// Impulse magnitude J applied as <c>+(J/mA)·n</c> on A and <c>−(J/mB)·n</c> on B.
        /// Zero when separating or grazing.
        /// </returns>
        public static float ComputeContactImpulse(
            float3 velocityA,
            float3 velocityB,
            float3 normalAFromB,
            float massA,
            float massB,
            float restitution)
        {
            // --- Flatten to the play plane ---
            // [TITAN-ORBIT] Flight is XZ-only; ignore Y so bounce never lifts the hull.
            float3 n = normalAFromB;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                return 0f;
            n = math.normalize(n);

            float3 vA = velocityA;
            float3 vB = velocityB;
            vA.y = 0f;
            vB.y = 0f;

            // Relative velocity of A as seen from B, projected onto the separation normal.
            // Negative ⇒ A is approaching B along n ⇒ we need a separating impulse.
            float vnRel = math.dot(vA - vB, n);
            if (vnRel >= 0f)
                return 0f;

            float mA = math.max(MinCollisionMass, massA);
            float mB = math.max(MinCollisionMass, massB);
            float e = math.saturate(restitution);

            // [STANDARD] J = −(1+e) · vnRel / (1/mA + 1/mB)
            return -(1f + e) * vnRel / (1f / mA + 1f / mB);
        }

        /// <summary>
        /// Applies a two-body contact impulse to both velocities (ship↔ship energy transfer).
        /// The moving ship loses normal speed; the other gains it along the force direction.
        /// </summary>
        /// <param name="velocityA">Body A linear velocity — written on bounce.</param>
        /// <param name="velocityB">Body B linear velocity — written on bounce.</param>
        /// <param name="normalAFromB">Unit normal from B toward A.</param>
        /// <param name="massA">Mass of A.</param>
        /// <param name="massB">Mass of B.</param>
        /// <param name="restitution">Bounce coefficient (typically <see cref="DefaultShipShipRestitution"/>).</param>
        /// <returns>True when a non-zero impulse was applied.</returns>
        public static bool ApplyTwoBodyImpulse(
            ref float3 velocityA,
            ref float3 velocityB,
            float3 normalAFromB,
            float massA,
            float massB,
            float restitution)
        {
            float3 n = normalAFromB;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                return false;
            n = math.normalize(n);

            float J = ComputeContactImpulse(velocityA, velocityB, n, massA, massB, restitution);
            if (math.abs(J) < 1e-8f)
                return false;

            float mA = math.max(MinCollisionMass, massA);
            float mB = math.max(MinCollisionMass, massB);

            // --- Energy transfer along the normal ---
            // [STANDARD] ΔvA = +(J/mA)·n, ΔvB = −(J/mB)·n (equal-and-opposite momentum).
            float3 vA = velocityA;
            float3 vB = velocityB;
            vA.y = 0f;
            vB.y = 0f;
            vA += (J / mA) * n;
            vB -= (J / mB) * n;
            velocityA = vA;
            velocityB = vB;
            return true;
        }

        /// <summary>
        /// One gathered ship↔ship contact. The tick bounces the hardest closing pair until none is
        /// left, runs <see cref="ShipShipVelocityIterations"/> push passes, then one position pass.
        /// The accumulators hold the whole impulse, which the yaw kick reads afterwards.
        /// </summary>
        public struct ShipShipRigidContact
        {
            public int IndexA;
            public int IndexB;
            public float3 NormalAFromB;
            public float3 ContactPoint;
            public float3 CenterA;
            public float3 CenterB;
            public float3 MotionA;
            public float3 MotionB;
            public float HitTime;
            public float Penetration;
            /// <summary>Fastest closing speed these two bounced at this tick. 0 when they only pushed.</summary>
            public float HitSpeed;
            /// <summary>Closing speed that is still a push for these two, from <see cref="ShipShipPushSpeed"/>.</summary>
            public float PushSpeed;
            public float AccumulatedNormal;
            public float AccumulatedTangent;
            public byte StartedInside;
            /// <summary>
            /// 1 when a turn pressed these hulls together this tick. <see cref="Penetration"/> is
            /// then only the overlap that was there before the turn, past the resting depth.
            /// </summary>
            public byte TurnPressed;
        }

        /// <summary>
        /// Bounce for one ship↔ship contact: <see cref="ShipShipTickRestitution"/> for a hit, like
        /// two billiard balls, and 0 for a push. The short ramp between them keeps client and
        /// server from picking opposite outcomes over a tiny speed difference.
        /// </summary>
        static float ShipShipRestitution(float closingSpeed, float pushSpeed)
        {
            float abovePush = closingSpeed - pushSpeed;
            return ShipShipTickRestitution * math.saturate(abovePush / ShipShipFullBounceAbovePush);
        }

        /// <summary>True when two hulls closing this fast bounce. False when they only lean on each other.</summary>
        public static bool ShipShipBounces(float closingSpeed, float pushSpeed)
        {
            return ShipShipRestitution(closingSpeed, pushSpeed) > 0f;
        }

        /// <summary>True when this contact bounced. Only known once the tick's velocities are solved.</summary>
        public static bool IsShipShipHit(in ShipShipRigidContact contact)
        {
            return contact.HitSpeed > 0f;
        }

        /// <summary>How fast two touching hulls close along the contact right now. 0 when they are parting.</summary>
        public static float ShipShipClosingSpeed(
            float3 velocityA, float3 velocityB, in ShipShipRigidContact contact)
        {
            float3 n = contact.NormalAFromB;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                return 0f;
            float3 relative = velocityA - velocityB;
            relative.y = 0f;
            return math.max(0f, -math.dot(relative, math.normalize(n)));
        }

        /// <summary>
        /// Yaw inertia of a flat hull about its center. <c>m * (halfX² + halfZ²) / 3</c>.
        /// Floored so a missing extent cannot explode the yaw rate.
        /// </summary>
        public static float PlanarHullInertia(float mass, float halfExtentX, float halfExtentZ)
        {
            float m = math.max(MinCollisionMass, mass);
            float hx = math.max(0.05f, halfExtentX);
            float hz = math.max(0.05f, halfExtentZ);
            return m * (hx * hx + hz * hz) / 3f;
        }

        /// <summary>
        /// One two-ship collision at the speed they close at now, traded by mass. The bounce is
        /// center-of-mass only. Folding yaw into the constraint spent the rebound on a spin that
        /// the 15° cap then threw away, so a ram left both hulls at the same speed.
        /// Yaw is applied afterwards from the finished impulse and does not feed back.
        /// <para>
        /// It reads the speed now, not the speed before the tick. A ship knocked into a third one
        /// it already touches has to hit that one too, the way a row of billiard balls passes a
        /// shot along. Going by the old speed made that second contact dead.
        /// </para>
        /// </summary>
        /// <param name="bounce">False only stops the closing speed, for hulls that push.</param>
        public static void ApplyShipShipRigidImpulse(
            ref float3 velocityA,
            ref float3 velocityB,
            ref ShipShipRigidContact contact,
            float massA,
            float massB,
            bool bounce)
        {
            float closing = ShipShipClosingSpeed(velocityA, velocityB, in contact);
            if (closing <= 0f)
                return;

            float3 n = contact.NormalAFromB;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                return;
            n = math.normalize(n);

            float mA = math.max(MinCollisionMass, massA);
            float mB = math.max(MinCollisionMass, massB);
            float invA = 1f / mA;
            float invB = 1f / mB;
            float invN = invA + invB;
            if (invN < 1e-8f)
                return;

            float3 vA = velocityA;
            float3 vB = velocityB;
            vA.y = 0f;
            vB.y = 0f;
            float restitution = bounce ? ShipShipRestitution(closing, contact.PushSpeed) : 0f;
            float jn = (1f + restitution) * closing / invN;
            contact.AccumulatedNormal += jn;
            vA += n * (jn * invA);
            vB -= n * (jn * invB);
            if (restitution > 0f)
                contact.HitSpeed = math.max(contact.HitSpeed, closing);

            // Resting overlaps only cancel the sink. Friction there was a brake that
            // ran every tick the boxes stayed crossed and made both hulls feel heavy.
            if (restitution > 0f)
            {
                float3 tangent = PlanarTangent(n);
                float vt = math.dot(vA - vB, tangent);
                float jtDelta = -vt / invN;
                float limit = ShipShipFriction * contact.AccumulatedNormal;
                float newJt = math.clamp(contact.AccumulatedTangent + jtDelta, -limit, limit);
                jtDelta = newJt - contact.AccumulatedTangent;
                contact.AccumulatedTangent = newJt;
                if (math.abs(jtDelta) > 1e-8f)
                {
                    vA += tangent * (jtDelta * invA);
                    vB -= tangent * (jtDelta * invB);
                }
            }

            vA.y = 0f;
            vB.y = 0f;
            velocityA = vA;
            velocityB = vB;
        }

        /// <summary>
        /// Heading kick from the finished contact impulse. Does not change linear velocity.
        /// Radians about world up. Zero when the hit is through the center.
        /// </summary>
        public static void AccumulateYawKick(
            in ShipShipRigidContact contact,
            float inertiaA,
            float inertiaB,
            ref float yawRateA,
            ref float yawRateB)
        {
            // A push does not twist either nose.
            if (!IsShipShipHit(in contact))
                return;

            float3 n = contact.NormalAFromB;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                return;
            n = math.normalize(n);
            float3 impulse = n * contact.AccumulatedNormal + PlanarTangent(n) * contact.AccumulatedTangent;
            if (math.lengthsq(impulse) < 1e-10f)
                return;

            float3 rA = contact.ContactPoint - contact.CenterA;
            float3 rB = contact.ContactPoint - contact.CenterB;
            rA.y = 0f;
            rB.y = 0f;
            float iA = math.max(inertiaA, MinCollisionMass * 0.01f);
            float iB = math.max(inertiaB, MinCollisionMass * 0.01f);
            yawRateA += (rA.z * impulse.x - rA.x * impulse.z) / iA;
            yawRateB -= (rB.z * impulse.x - rB.x * impulse.z) / iB;
        }

        /// <summary>
        /// Position correction after the velocity passes. A fresh hit rewinds to the
        /// contact and spends the rest of this step on the bounced velocity, so the
        /// hull does not stall and then snap forward on the next tick. The tick keeps
        /// only the earliest fresh departure, which is what stops a pileup from
        /// stacking those rewinds. An overlap that is already separating returns
        /// zero here; the tick coasts that bounce once. A resting overlap eases out
        /// by at most <see cref="RestingSeparationStep"/>, split by inverse mass.
        /// </summary>
        public static void ComputeShipShipPosition(
            float3 velocityA,
            float3 velocityB,
            in ShipShipRigidContact contact,
            float massA,
            float massB,
            float dt,
            out float3 deltaPositionA,
            out float3 deltaPositionB)
        {
            float3 n = contact.NormalAFromB;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                n = new float3(1f, 0f, 0f);
            else
                n = math.normalize(n);

            float mA = math.max(MinCollisionMass, massA);
            float mB = math.max(MinCollisionMass, massB);
            float share = 1f / (mA + mB);
            if (contact.StartedInside == 0)
            {
                // Leave on the bounce for the unused part of this step. Stopping on
                // the surface and starting that speed next tick is the catch-up snap.
                deltaPositionA = ContactDeparture(
                    contact.MotionA, n, velocityA, contact.HitTime, false, 0f, mB * share, dt, clearOverlap: true);
                deltaPositionB = ContactDeparture(
                    contact.MotionB, -n, velocityB, contact.HitTime, false, 0f, mA * share, dt, clearOverlap: true);
                return;
            }

            // A turn holds the hulls together. The turn solve already pushed them, so only old
            // overlap is left, and a gap here would let the nose swing through it for free.
            if (contact.TurnPressed != 0)
            {
                float old = math.clamp(contact.Penetration, 0f, RestingSeparationStep);
                deltaPositionA = n * (old * mB * share);
                deltaPositionB = -n * (old * mA * share);
                return;
            }

            // The velocity pass already bounced a closing overlap. Sliding on top of
            // that rebound shoves the hull again. Leave the pose here; the tick
            // coasts the bounced velocity once so this step already leaves.
            float3 vA = velocityA;
            float3 vB = velocityB;
            vA.y = 0f;
            vB.y = 0f;
            if (math.dot(vA - vB, n) > ShipShipTickRestEpsilon)
            {
                deltaPositionA = float3.zero;
                deltaPositionB = float3.zero;
                return;
            }

            // Resting overlap. Skin keeps the next tick from counting as inside.
            // Ease the rest over later ticks so a scrum does not pop in one frame.
            float distance = math.min(
                (math.max(0f, contact.Penetration) + ShipShipDepenetrationSkin) * ShipShipOverlapSeparationFraction,
                RestingSeparationStep);
            deltaPositionA = n * (distance * mB * share);
            deltaPositionB = -n * (distance * mA * share);
            deltaPositionA.y = 0f;
            deltaPositionB.y = 0f;
        }

        /// <summary>Unit tangent on XZ, 90° from <paramref name="normal"/>.</summary>
        static float3 PlanarTangent(float3 normal)
        {
            return new float3(-normal.z, 0f, normal.x);
        }

        /// <summary>
        /// First time in this step when two moving circles on the torus meet.
        /// <paramref name="hitTime"/> is 0 when they already overlap at the start and
        /// still overlap at the end. A step that begins outside and crosses the circle
        /// stops at the entry, including a pass that would end on the far side.
        /// A step that begins inside and ends clear is not a hit — pulling back would snap.
        /// </summary>
        public static bool TryCircleTimeOfImpact(
            float3 fromA,
            float3 toA,
            float3 fromB,
            float3 toB,
            float reach,
            float mapW,
            float mapH,
            out float hitTime,
            out float3 normalAFromB,
            out bool startedInside,
            out float endPenetration)
        {
            hitTime = 0f;
            normalAFromB = new float3(1f, 0f, 0f);
            startedInside = false;
            endPenetration = 0f;
            if (reach <= 0f)
                return false;

            float3 motionA = ToroidalMapEcs.ShortestOffsetXZ(fromA, toA, mapW, mapH);
            float3 motionB = ToroidalMapEcs.ShortestOffsetXZ(fromB, toB, mapW, mapH);
            motionA.y = 0f;
            motionB.y = 0f;
            float3 rel0 = ToroidalMapEcs.ShortestOffsetXZ(fromB, fromA, mapW, mapH);
            rel0.y = 0f;
            float3 relMotion = motionA - motionB;
            relMotion.y = 0f;

            float reachSq = reach * reach;
            float dist0Sq = math.lengthsq(rel0);
            float dist0 = math.sqrt(dist0Sq);
            float3 rel1 = rel0 + relMotion;
            float dist1 = math.sqrt(math.lengthsq(rel1));
            endPenetration = math.max(0f, reach - dist1);

            if (dist0Sq <= reachSq)
            {
                // Pushed in and came out the far side. Bounce off the side they started on.
                // A hull that simply slid clear (moving apart) is left alone.
                if (dist1 * dist1 > reachSq)
                {
                    if (math.dot(rel0, relMotion) >= 0f)
                        return false;
                    startedInside = false;
                    hitTime = 0f;
                    endPenetration = 0f;
                    ContactNormal(rel0, relMotion, out normalAFromB);
                    return true;
                }

                startedInside = true;
                hitTime = 0f;
                ContactNormal(rel1, relMotion, out normalAFromB);
                return true;
            }

            float a = math.lengthsq(relMotion);
            if (a < 1e-8f)
                return false;
            float b = 2f * math.dot(rel0, relMotion);
            float c = dist0Sq - reachSq;
            float disc = b * b - 4f * a * c;
            if (disc < 0f)
                return false;
            float t = (-b - math.sqrt(disc)) / (2f * a);
            if (t > 1f)
                return false;
            if (t <= 1e-4f)
            {
                if (dist1 * dist1 > reachSq)
                    return false;
                startedInside = false;
                hitTime = 0f;
                endPenetration = 0f;
                ContactNormal(rel0, relMotion, out normalAFromB);
                return true;
            }

            hitTime = t;
            startedInside = false;
            endPenetration = 0f;
            ContactNormal(rel0 + relMotion * t, relMotion, out normalAFromB);
            return true;
        }

        /// <summary>
        /// First contact of two ships this step. The sweep time is a separating-axis
        /// test. The normal is the rounded-hull surface (closest points on the bevel,
        /// or the minimum-penetration axis when the inner boxes overlap). A missing
        /// bake falls back to the covering circles. <paramref name="normalAFromB"/>
        /// points from B toward A. Centers are the footprint origins used for the lever arm.
        /// </summary>
        public static bool TryShipShipTimeOfImpact(
            float3 fromA,
            float3 toA,
            quaternion rotationA,
            bool hullA,
            in GemCollectMath.HullCollectFootprint footprintA,
            float circleRadiusA,
            float3 fromB,
            float3 toB,
            quaternion rotationB,
            bool hullB,
            in GemCollectMath.HullCollectFootprint footprintB,
            float circleRadiusB,
            float mapW,
            float mapH,
            out float hitTime,
            out float3 normalAFromB,
            out bool startedInside,
            out float endPenetration,
            out float3 contactPoint,
            out float3 centerA,
            out float3 centerB)
        {
            if (hullA && hullB &&
                footprintA.HalfExtents.x > 0.05f && footprintA.HalfExtents.y > 0.05f &&
                footprintB.HalfExtents.x > 0.05f && footprintB.HalfExtents.y > 0.05f &&
                TryPlanarAxes(rotationA, out float2 axisAX, out float2 axisAZ) &&
                TryPlanarAxes(rotationB, out float2 axisBX, out float2 axisBZ))
            {
                return TryHullHullTimeOfImpact(
                    fromA, toA, rotationA, footprintA, axisAX, axisAZ,
                    fromB, toB, rotationB, footprintB, axisBX, axisBZ,
                    mapW, mapH,
                    out hitTime, out normalAFromB, out startedInside, out endPenetration,
                    out contactPoint, out centerA, out centerB);
            }

            contactPoint = float3.zero;
            centerA = float3.zero;
            centerB = float3.zero;
            float reach = math.max(0f, circleRadiusA) + math.max(0f, circleRadiusB);
            if (!TryCircleTimeOfImpact(
                    fromA, toA, fromB, toB, reach, mapW, mapH,
                    out hitTime, out normalAFromB, out startedInside, out endPenetration))
                return false;

            float3 motionA = ToroidalMapEcs.ShortestOffsetXZ(fromA, toA, mapW, mapH);
            float3 motionB = ToroidalMapEcs.ShortestOffsetXZ(fromB, toB, mapW, mapH);
            motionA.y = 0f;
            motionB.y = 0f;
            float t = math.saturate(hitTime);
            centerA = fromA + motionA * t;
            centerB = fromB + motionB * t;
            centerA.y = 0f;
            centerB.y = 0f;
            float3 n = normalAFromB;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                n = new float3(1f, 0f, 0f);
            else
                n = math.normalize(n);
            float radiusA = math.max(0f, circleRadiusA);
            float radiusB = math.max(0f, circleRadiusB);
            contactPoint = (centerA - n * radiusA + centerB + n * radiusB) * 0.5f;
            contactPoint.y = 0f;
            return true;
        }

        /// <summary>
        /// Swept contact of two rounded yaw-aligned boxes. The four face axes reject
        /// a miss. A rounded hull can still be apart when those projections overlap
        /// on a corner, so the hit time is the first pose where the eroded boxes are
        /// within the two bevels. Rotation is constant for the step. Motion is the
        /// toroidal shortest offset, so a wrap does not stretch the test across the map.
        /// </summary>
        static bool TryHullHullTimeOfImpact(
            float3 fromA,
            float3 toA,
            quaternion rotationA,
            in GemCollectMath.HullCollectFootprint footprintA,
            float2 axisAX,
            float2 axisAZ,
            float3 fromB,
            float3 toB,
            quaternion rotationB,
            in GemCollectMath.HullCollectFootprint footprintB,
            float2 axisBX,
            float2 axisBZ,
            float mapW,
            float mapH,
            out float hitTime,
            out float3 normalAFromB,
            out bool startedInside,
            out float endPenetration,
            out float3 contactPoint,
            out float3 centerA,
            out float3 centerB)
        {
            const float TimeEpsilon = 1e-4f;
            hitTime = 0f;
            normalAFromB = new float3(1f, 0f, 0f);
            startedInside = false;
            endPenetration = 0f;
            contactPoint = float3.zero;
            centerA = float3.zero;
            centerB = float3.zero;

            float3 motionA = ToroidalMapEcs.ShortestOffsetXZ(fromA, toA, mapW, mapH);
            float3 motionB = ToroidalMapEcs.ShortestOffsetXZ(fromB, toB, mapW, mapH);
            motionA.y = 0f;
            motionB.y = 0f;

            float3 centerA0 = FootprintCenter(fromA, rotationA, footprintA.LocalCenter);
            float3 centerB0 = FootprintCenter(fromB, rotationB, footprintB.LocalCenter);
            float3 delta0 = ToroidalMapEcs.ShortestOffsetXZ(centerB0, centerA0, mapW, mapH);
            delta0.y = 0f;
            float3 deltaVel = motionA - motionB;
            deltaVel.y = 0f;

            float2 innerA = RoundedInnerHalf(footprintA.HalfExtents, footprintA.Bevel);
            float2 innerB = RoundedInnerHalf(footprintB.HalfExtents, footprintB.Bevel);
            float bevel = math.max(0f, footprintA.Bevel) + math.max(0f, footprintB.Bevel);

            var faces = new HullFaceSweep();
            SetFace(ref faces, 0, axisAX, delta0, deltaVel, axisAX, axisAZ, innerA, axisBX, axisBZ, innerB, bevel);
            SetFace(ref faces, 1, axisAZ, delta0, deltaVel, axisAX, axisAZ, innerA, axisBX, axisBZ, innerB, bevel);
            SetFace(ref faces, 2, axisBX, delta0, deltaVel, axisAX, axisAZ, innerA, axisBX, axisBZ, innerB, bevel);
            SetFace(ref faces, 3, axisBZ, delta0, deltaVel, axisAX, axisAZ, innerA, axisBX, axisBZ, innerB, bevel);

            float tIn = float.NegativeInfinity;
            float tOut = float.PositiveInfinity;
            for (int i = 0; i < 4; i++)
            {
                faces.Get(i, out _, out float sep0, out float sepVel, out float reach);
                if (!AxisOverlapWindow(sep0, sepVel, reach, out float lo, out float hi))
                    return false;
                if (lo > tIn)
                    tIn = lo;
                if (hi < tOut)
                    tOut = hi;
                if (tIn > tOut + TimeEpsilon)
                    return false;
            }

            if (tOut < 0f || tIn > 1f)
                return false;

            // --- True rounded-hull overlap ---
            // Face projections can overlap on a corner while the eroded boxes are
            // still farther apart than the two bevels. That pose is not a hit.
            const float ClearEpsilon = 1e-3f;
            float startGap = RoundedInnerGap(
                0f, centerA0, motionA, delta0, deltaVel,
                axisAX, axisAZ, innerA, axisBX, axisBZ, innerB);
            bool startTouch = startGap <= bevel + ClearEpsilon;

            if (startTouch)
            {
                MinFace(faces, 0f, out float startPen, out float3 startNormal);
                MinFace(faces, 1f, out _, out float3 endNormal);
                float endGap = RoundedInnerGap(
                    1f, centerA0, motionA, delta0, deltaVel,
                    axisAX, axisAZ, innerA, axisBX, axisBZ, innerB);
                bool endClear = endGap > bevel + ClearEpsilon;
                bool faceFlipped = startPen >= -ClearEpsilon && math.dot(startNormal, endNormal) < 0f;
                bool separating = math.dot(deltaVel, startNormal) >= 0f;
                // Left along the side they were already on. Pulling them back would snap.
                if (endClear && separating)
                    return false;
                // Grazed off the same side and finished clear. A tunnel rewind here
                // would yank the hull back through the contact it already left.
                if (endClear && !faceFlipped)
                    return false;
                if (endClear || faceFlipped)
                {
                    // Crossed the other hull. Bounce off the side they started on.
                    hitTime = 0f;
                    startedInside = false;
                    endPenetration = 0f;
                    FillHullContact(
                        faces, 0f, centerA0, motionA, delta0, deltaVel, bevel,
                        axisAX, axisAZ, innerA, footprintA.Bevel,
                        axisBX, axisBZ, innerB, footprintB.Bevel,
                        out normalAFromB, out contactPoint, out centerA, out centerB, out _);
                    return true;
                }

                // Already overlapping. The solver writes the integrated end pose, so
                // the normal, contact, and depth all come from that pose. A start-of-
                // step normal can already point along a different face after the ram,
                // and sliding on that stale axis is what snapped the hull backward.
                startedInside = true;
                hitTime = 0f;
                FillHullContact(
                    faces, 1f, centerA0, motionA, delta0, deltaVel, bevel,
                    axisAX, axisAZ, innerA, footprintA.Bevel,
                    axisBX, axisBZ, innerB, footprintB.Bevel,
                    out normalAFromB, out contactPoint, out centerA, out centerB, out float impactPen);
                endPenetration = math.max(0f, impactPen);
                return true;
            }

            // Started apart. Advance from the SAT window to the first true touch.
            float searchFrom = math.max(0f, tIn);
            if (!TryFirstRoundedTouch(
                    searchFrom, centerA0, motionA, delta0, deltaVel,
                    axisAX, axisAZ, innerA, axisBX, axisBZ, innerB, bevel,
                    out float trueTime))
                return false;

            hitTime = math.saturate(trueTime);
            startedInside = false;
            endPenetration = 0f;
            FillHullContact(
                faces, hitTime, centerA0, motionA, delta0, deltaVel, bevel,
                axisAX, axisAZ, innerA, footprintA.Bevel,
                axisBX, axisBZ, innerB, footprintB.Bevel,
                out normalAFromB, out contactPoint, out centerA, out centerB, out _);
            return true;
        }

        /// <summary>
        /// Distance between the eroded rectangles at time <paramref name="t"/>.
        /// Zero when those inner boxes overlap. The rounded hulls touch when this
        /// gap is at most the two bevels.
        /// </summary>
        static float RoundedInnerGap(
            float t,
            float3 centerA0,
            float3 motionA,
            float3 delta0,
            float3 deltaVel,
            float2 axisAX,
            float2 axisAZ,
            float2 innerA,
            float2 axisBX,
            float2 axisBZ,
            float2 innerB)
        {
            float3 centerA = centerA0 + motionA * t;
            float3 delta = delta0 + deltaVel * t;
            float2 cA = centerA.xz;
            float2 cB = (centerA - delta).xz;
            if (!ClosestInnerPoints(cA, axisAX, axisAZ, innerA, cB, axisBX, axisBZ, innerB, out float2 pA, out float2 pB))
                return 0f;

            // Inner boxes that overlap have no outward gap. Closest-point distance
            // is only meaningful while the rectangles are still apart.
            if (InnerBoxesOverlapAt(cA, axisAX, axisAZ, innerA, cB, axisBX, axisBZ, innerB))
                return 0f;

            return math.length(pA - pB);
        }

        /// <summary>
        /// First time in <paramref name="tStart"/>…1 when the rounded hulls touch.
        /// Samples the step, then bisects the first crossing. False when a corner
        /// graze never closes the bevel gap.
        /// </summary>
        static bool TryFirstRoundedTouch(
            float tStart,
            float3 centerA0,
            float3 motionA,
            float3 delta0,
            float3 deltaVel,
            float2 axisAX,
            float2 axisAZ,
            float2 innerA,
            float2 axisBX,
            float2 axisBZ,
            float2 innerB,
            float bevelSum,
            out float hitTime)
        {
            const int Samples = 8;
            const float TouchEpsilon = 1e-4f;
            hitTime = 0f;
            float reach = math.max(0f, bevelSum) + TouchEpsilon;
            float prevT = math.saturate(tStart);
            float startGap = RoundedInnerGap(
                prevT, centerA0, motionA, delta0, deltaVel,
                axisAX, axisAZ, innerA, axisBX, axisBZ, innerB);
            if (startGap <= reach)
            {
                hitTime = prevT;
                return true;
            }

            // Walk the rest of the step. Eight samples catch a graze that the
            // face-axis window reported too early, without a full CCD solve.
            for (int i = 1; i <= Samples; i++)
            {
                float t = math.lerp(math.saturate(tStart), 1f, i / (float)Samples);
                float gap = RoundedInnerGap(
                    t, centerA0, motionA, delta0, deltaVel,
                    axisAX, axisAZ, innerA, axisBX, axisBZ, innerB);
                if (gap <= reach)
                {
                    float lo = prevT;
                    float hi = t;
                    for (int k = 0; k < 10; k++)
                    {
                        float mid = (lo + hi) * 0.5f;
                        float midGap = RoundedInnerGap(
                            mid, centerA0, motionA, delta0, deltaVel,
                            axisAX, axisAZ, innerA, axisBX, axisBZ, innerB);
                        if (midGap <= reach)
                            hi = mid;
                        else
                            lo = mid;
                    }

                    hitTime = hi;
                    return true;
                }

                prevT = t;
            }

            return false;
        }

        /// <summary>True when the eroded rectangles overlap on every face axis.</summary>
        static bool InnerBoxesOverlapAt(
            float2 cA,
            float2 axisAX,
            float2 axisAZ,
            float2 innerA,
            float2 cB,
            float2 axisBX,
            float2 axisBZ,
            float2 innerB)
        {
            float2 delta = cA - cB;
            if (InnerSeparatedOnAxis(delta, axisAX, axisAX, axisAZ, innerA, axisBX, axisBZ, innerB))
                return false;
            if (InnerSeparatedOnAxis(delta, axisAZ, axisAX, axisAZ, innerA, axisBX, axisBZ, innerB))
                return false;
            if (InnerSeparatedOnAxis(delta, axisBX, axisAX, axisAZ, innerA, axisBX, axisBZ, innerB))
                return false;
            if (InnerSeparatedOnAxis(delta, axisBZ, axisAX, axisAZ, innerA, axisBX, axisBZ, innerB))
                return false;
            return true;
        }

        /// <summary>True when this axis still has a gap between the inner boxes.</summary>
        static bool InnerSeparatedOnAxis(
            float2 delta,
            float2 axis,
            float2 axisAX,
            float2 axisAZ,
            float2 innerA,
            float2 axisBX,
            float2 axisBZ,
            float2 innerB)
        {
            float sep = math.abs(math.dot(delta, axis));
            float reach = BoxSupport(axisAX, axisAZ, innerA, axis)
                          + BoxSupport(axisBX, axisBZ, innerB, axis);
            return sep > reach + 1e-4f;
        }

        static void SetFace(
            ref HullFaceSweep faces,
            int index,
            float2 axis,
            float3 delta0,
            float3 deltaVel,
            float2 axisAX,
            float2 axisAZ,
            float2 innerA,
            float2 axisBX,
            float2 axisBZ,
            float2 innerB,
            float bevel)
        {
            float sep0 = axis.x * delta0.x + axis.y * delta0.z;
            float sepVel = axis.x * deltaVel.x + axis.y * deltaVel.z;
            float reach = BoxSupport(axisAX, axisAZ, innerA, axis)
                          + BoxSupport(axisBX, axisBZ, innerB, axis)
                          + bevel;
            faces.Set(index, axis, sep0, sepVel, reach);
        }

        /// <summary>
        /// True when the projections overlap on this axis for some time.
        /// <paramref name="lo"/> and <paramref name="hi"/> are that window.
        /// </summary>
        static bool AxisOverlapWindow(float sep0, float sepVel, float reach, out float lo, out float hi)
        {
            const float VelEps = 1e-6f;
            if (math.abs(sepVel) <= VelEps)
            {
                lo = 0f;
                hi = 0f;
                if (math.abs(sep0) > reach)
                    return false;
                lo = float.NegativeInfinity;
                hi = float.PositiveInfinity;
                return true;
            }

            float inv = 1f / sepVel;
            float tNeg = (-reach - sep0) * inv;
            float tPos = (reach - sep0) * inv;
            lo = math.min(tNeg, tPos);
            hi = math.max(tNeg, tPos);
            return true;
        }

        /// <summary>
        /// Shallowest face at <paramref name="t"/>. The normal points from B toward A.
        /// Penetration is negative when that face is already clear.
        /// </summary>
        static void MinFace(in HullFaceSweep faces, float t, out float penetration, out float3 normalAFromB)
        {
            penetration = float.PositiveInfinity;
            normalAFromB = new float3(1f, 0f, 0f);
            for (int i = 0; i < 4; i++)
            {
                faces.Get(i, out float2 axis, out float sep0, out float sepVel, out float reach);
                float sep = sep0 + sepVel * t;
                float pen = reach - math.abs(sep);
                if (pen >= penetration)
                    continue;
                penetration = pen;
                float sign = FaceSign(sep, sepVel);
                normalAFromB = new float3(axis.x * sign, 0f, axis.y * sign);
            }

            if (math.lengthsq(normalAFromB) > 1e-8f)
                normalAFromB = math.normalize(normalAFromB);
        }

        /// <summary>
        /// Normal, contact point, and centers at time <paramref name="t"/>.
        /// Inner-box overlap uses the minimum-penetration axis. Otherwise the
        /// normal runs between the closest points on the eroded rectangles, so a
        /// corner or bevel is diagonal and a flat side stays on that face.
        /// The geometric normal is kept even when a face is closing faster —
        /// snapping to that face shoved an angled hit along the ram.
        /// </summary>
        static void FillHullContact(
            in HullFaceSweep faces,
            float t,
            float3 centerA0,
            float3 motionA,
            float3 delta0,
            float3 deltaVel,
            float bevelSum,
            float2 axisAX,
            float2 axisAZ,
            float2 innerA,
            float bevelA,
            float2 axisBX,
            float2 axisBZ,
            float2 innerB,
            float bevelB,
            out float3 normalAFromB,
            out float3 contactPoint,
            out float3 centerA,
            out float3 centerB,
            out float penetration)
        {
            // --- Pose at this time in the step ---
            centerA = centerA0 + motionA * t;
            centerA.y = 0f;
            float3 delta = delta0 + deltaVel * t;
            delta.y = 0f;
            centerB = centerA - delta;
            centerB.y = 0f;

            float2 cA = centerA.xz;
            float2 cB = centerB.xz;
            // Deep embed: the eroded boxes overlap, so the short way out is a face.
            if (InnerBoxesOverlap(faces, t, bevelSum) ||
                !ClosestInnerPoints(cA, axisAX, axisAZ, innerA, cB, axisBX, axisBZ, innerB, out float2 pA, out float2 pB))
            {
                MinFace(faces, t, out float pen, out normalAFromB);
                penetration = math.max(0f, pen);
                contactPoint = ContactPatch(
                    cA, axisAX, axisAZ, innerA, bevelA,
                    cB, axisBX, axisBZ, innerB, bevelB,
                    normalAFromB);
                return;
            }

            float2 gap = pA - pB;
            float dist = math.length(gap);
            if (dist < 1e-5f)
            {
                MinFace(faces, t, out float pen, out normalAFromB);
                penetration = math.max(0f, pen);
                contactPoint = ContactPatch(
                    cA, axisAX, axisAZ, innerA, bevelA,
                    cB, axisBX, axisBZ, innerB, bevelB,
                    normalAFromB);
                return;
            }

            // --- Rounded surface ---
            // Closest points on the eroded boxes give the bevel normal. A corner
            // hit stays diagonal, so an angled ram deflects instead of shoving
            // the other hull along the approach.
            float2 n2 = gap / dist;
            normalAFromB = new float3(n2.x, 0f, n2.y);
            float bevelTotal = math.max(0f, bevelA) + math.max(0f, bevelB);
            penetration = math.max(0f, bevelTotal - dist);
            bool flat = FaceAligned(n2, axisAX) || FaceAligned(n2, axisAZ)
                        || FaceAligned(n2, axisBX) || FaceAligned(n2, axisBZ);
            if (flat)
            {
                contactPoint = ContactPatch(
                    cA, axisAX, axisAZ, innerA, bevelA,
                    cB, axisBX, axisBZ, innerB, bevelB,
                    normalAFromB);
                return;
            }

            // Pull each closest point out by its own bevel, then meet in the middle.
            float2 surfA = pA - n2 * math.max(0f, bevelA);
            float2 surfB = pB + n2 * math.max(0f, bevelB);
            float2 mid = (surfA + surfB) * 0.5f;
            contactPoint = new float3(mid.x, 0f, mid.y);
        }

        /// <summary>True when the eroded rectangles overlap. The bevel is not part of this test.</summary>
        static bool InnerBoxesOverlap(in HullFaceSweep faces, float t, float bevelSum)
        {
            const float Eps = 1e-4f;
            for (int i = 0; i < 4; i++)
            {
                faces.Get(i, out _, out float sep0, out float sepVel, out float reach);
                float sep = sep0 + sepVel * t;
                float innerReach = math.max(0f, reach - bevelSum);
                if (math.abs(sep) > innerReach + Eps)
                    return false;
            }

            return true;
        }

        static bool FaceAligned(float2 normal, float2 axis)
        {
            return math.abs(math.dot(normal, axis)) >= 0.98f;
        }

        /// <summary>
        /// Closest points on two rectangles. At least one closest point of two
        /// disjoint convex shapes is a vertex, so each corner is tested against the
        /// other rectangle. Ties keep the earlier corner.
        /// </summary>
        static bool ClosestInnerPoints(
            float2 cA,
            float2 axisAX,
            float2 axisAZ,
            float2 halfA,
            float2 cB,
            float2 axisBX,
            float2 axisBZ,
            float2 halfB,
            out float2 pointA,
            out float2 pointB)
        {
            pointA = cA;
            pointB = cB;
            float best = float.MaxValue;
            bool any = false;
            for (int i = 0; i < 4; i++)
            {
                float sx = (i & 1) == 0 ? -1f : 1f;
                float sz = (i & 2) == 0 ? -1f : 1f;
                float2 vertex = cA + axisAX * (sx * halfA.x) + axisAZ * (sz * halfA.y);
                float2 other = ClosestOnRect(vertex, cB, axisBX, axisBZ, halfB);
                float distSq = math.lengthsq(vertex - other);
                if (any && distSq >= best)
                    continue;
                any = true;
                best = distSq;
                pointA = vertex;
                pointB = other;
            }

            for (int i = 0; i < 4; i++)
            {
                float sx = (i & 1) == 0 ? -1f : 1f;
                float sz = (i & 2) == 0 ? -1f : 1f;
                float2 vertex = cB + axisBX * (sx * halfB.x) + axisBZ * (sz * halfB.y);
                float2 other = ClosestOnRect(vertex, cA, axisAX, axisAZ, halfA);
                float distSq = math.lengthsq(vertex - other);
                if (distSq >= best)
                    continue;
                any = true;
                best = distSq;
                pointA = other;
                pointB = vertex;
            }

            return any;
        }

        static float2 ClosestOnRect(float2 point, float2 center, float2 axisX, float2 axisZ, float2 half)
        {
            float2 d = point - center;
            float alongX = math.clamp(d.x * axisX.x + d.y * axisX.y, -half.x, half.x);
            float alongZ = math.clamp(d.x * axisZ.x + d.y * axisZ.y, -half.y, half.y);
            return center + axisX * alongX + axisZ * alongZ;
        }

        /// <summary>
        /// Midpoint of the overlapping tangent interval, on the rounded surface.
        /// A flush side uses this instead of an arbitrary corner, so the lever arm
        /// is the real contact patch.
        /// </summary>
        static float3 ContactPatch(
            float2 cA,
            float2 axisAX,
            float2 axisAZ,
            float2 innerA,
            float bevelA,
            float2 cB,
            float2 axisBX,
            float2 axisBZ,
            float2 innerB,
            float bevelB,
            float3 normal)
        {
            float2 n2 = normal.xz;
            float nLenSq = math.lengthsq(n2);
            if (nLenSq < 1e-8f)
            {
                float2 mid = (cA + cB) * 0.5f;
                return new float3(mid.x, 0f, mid.y);
            }

            n2 /= math.sqrt(nLenSq);
            float2 tangent = new float2(-n2.y, n2.x);
            AxisInterval(cA, axisAX, axisAZ, innerA, tangent, out float minA, out float maxA);
            AxisInterval(cB, axisBX, axisBZ, innerB, tangent, out float minB, out float maxB);
            float lo = math.max(minA, minB);
            float hi = math.min(maxA, maxB);
            if (lo > hi)
            {
                float2 between = (cA + cB) * 0.5f;
                return new float3(between.x, 0f, between.y);
            }

            float midT = (lo + hi) * 0.5f;
            float faceA = math.dot(cA, n2) - BoxSupport(axisAX, axisAZ, innerA, n2) - math.max(0f, bevelA);
            float faceB = math.dot(cB, n2) + BoxSupport(axisBX, axisBZ, innerB, n2) + math.max(0f, bevelB);
            float midN = (faceA + faceB) * 0.5f;
            float2 p = n2 * midN + tangent * midT;
            return new float3(p.x, 0f, p.y);
        }

        static void AxisInterval(
            float2 center,
            float2 axisX,
            float2 axisZ,
            float2 half,
            float2 axis,
            out float min,
            out float max)
        {
            float c = math.dot(center, axis);
            float radius = BoxSupport(axisX, axisZ, half, axis);
            min = c - radius;
            max = c + radius;
        }

        /// <summary>
        /// +1 when A sits on the positive side of the axis. A center that lies on the
        /// plane uses the closing speed so the shove still points out of B.
        /// </summary>
        static float FaceSign(float sep, float sepVel)
        {
            if (sep > 1e-4f)
                return 1f;
            if (sep < -1e-4f)
                return -1f;
            if (sepVel < -1e-6f)
                return 1f;
            if (sepVel > 1e-6f)
                return -1f;
            return 1f;
        }

        static float2 RoundedInnerHalf(float2 halfExtents, float bevel)
        {
            float b = math.max(0f, bevel);
            return math.max(halfExtents - new float2(b), float2.zero);
        }

        static float BoxSupport(float2 edgeX, float2 edgeZ, float2 innerHalf, float2 worldAxis)
        {
            return innerHalf.x * math.abs(math.dot(edgeX, worldAxis))
                   + innerHalf.y * math.abs(math.dot(edgeZ, worldAxis));
        }

        static float3 FootprintCenter(float3 bodyPosition, quaternion rotation, float2 localCenter)
        {
            float3 offset = math.mul(rotation, new float3(localCenter.x, 0f, localCenter.y));
            offset.y = 0f;
            float3 center = bodyPosition + offset;
            center.y = 0f;
            return center;
        }

        /// <summary>Yaw axes on XZ. False when the hull is tilted onto one line.</summary>
        static bool TryPlanarAxes(quaternion rotation, out float2 axisX, out float2 axisZ)
        {
            float3 right = math.mul(rotation, new float3(1f, 0f, 0f));
            float3 forward = math.mul(rotation, new float3(0f, 0f, 1f));
            right.y = 0f;
            forward.y = 0f;
            if (math.lengthsq(right) < 1e-6f || math.lengthsq(forward) < 1e-6f)
            {
                axisX = new float2(1f, 0f);
                axisZ = new float2(0f, 1f);
                return false;
            }

            axisX = math.normalize(right.xz);
            axisZ = math.normalize(forward.xz);
            if (math.abs(math.dot(axisX, axisZ)) > 0.98f)
                return false;
            return true;
        }

        /// <summary>
        /// Where this body should be relative to the end of its free step.
        /// A fresh hit spends the rest of the step on <paramref name="bouncedVelocity"/>
        /// instead of sitting on the contact. An overlap clears along
        /// <paramref name="separationDir"/> in this step when <paramref name="clearOverlap"/> is set.
        /// </summary>
        public static float3 ContactDeparture(
            float3 motion,
            float3 separationDir,
            float3 bouncedVelocity,
            float hitTime,
            bool startedInside,
            float endPenetration,
            float massShare,
            float dt,
            bool clearOverlap)
        {
            float3 dir = separationDir;
            dir.y = 0f;
            if (math.lengthsq(dir) < 1e-8f)
                dir = new float3(1f, 0f, 0f);
            else
                dir = math.normalize(dir);

            float share = math.saturate(massShare);
            float stepDt = dt > 1e-5f ? dt : 1f / 60f;
            if (!startedInside)
            {
                float remain = 1f - math.saturate(hitTime);
                float3 step = motion;
                step.y = 0f;
                float3 bounced = bouncedVelocity;
                bounced.y = 0f;
                float3 delta = -step * remain + bounced * (stepDt * remain) + dir * (ShipShipDepenetrationSkin * share);
                delta.y = 0f;
                return delta;
            }

            float depth = math.max(0f, endPenetration) + ShipShipDepenetrationSkin;
            if (!clearOverlap)
                depth = math.min(depth, RestingSeparationStep);
            // A gem-loaded partner would otherwise hand the whole overlap to the light hull
            // in one step. The bounce is the velocity change; this slide only unsticks them.
            float distance = depth * share;
            if (clearOverlap)
                distance = math.min(distance, ShipShipTickMaxSeparation);
            float3 separation = dir * distance;
            separation.y = 0f;
            return separation;
        }

        /// <summary>
        /// Closing speed that is still a push for a ship with this engine. A strong engine adds
        /// more speed in one tick, so a fixed limit read its steady push as a string of hits.
        /// </summary>
        /// <param name="thrustStep">Speed the ship's engine adds in one tick (acceleration × dt).</param>
        public static float PushClosingSpeed(float thrustStep)
        {
            return math.max(WallRestingClosingSpeed, math.max(0f, thrustStep) * PushTicksOfThrust);
        }

        /// <summary>
        /// Closing speed that is still a push for two ships. Same idea as
        /// <see cref="PushClosingSpeed"/> with a lower floor, because ships should bounce off each
        /// other at speeds where a ship just settles against a rock.
        /// </summary>
        /// <param name="combinedThrustStep">Speed both engines together add in one tick.</param>
        public static float ShipShipPushSpeed(float combinedThrustStep)
        {
            return math.max(ShipShipMinPushSpeed, math.max(0f, combinedThrustStep) * PushTicksOfThrust);
        }

        /// <summary>
        /// 0 for a push, 1 for a real hit, and a ramp between the two. Scales
        /// restitution and the gap a hit leaves. A ramp, not a cut, so a speed that differs
        /// slightly between client and server cannot pick opposite outcomes.
        /// </summary>
        /// <param name="closingSpeed">Approach speed along the contact normal.</param>
        /// <param name="pushSpeed">From <see cref="PushClosingSpeed"/>. Never below <see cref="WallRestingClosingSpeed"/>.</param>
        public static float WallBounceScale(float closingSpeed, float pushSpeed)
        {
            float push = math.max(WallRestingClosingSpeed, pushSpeed);
            return math.saturate((closingSpeed - push) / FullBounceSpeedAbovePush);
        }

        /// <summary>
        /// Places a hull on the rock it hit. Only the motion into the rock is taken back,
        /// so a hull sliding along the surface keeps its sideways step. An overlap that was
        /// already there eases out by at most <see cref="RestingSeparationStep"/>. A hit
        /// leaves the skin gap. A push leaves <see cref="WallRestingOverlap"/>.
        /// </summary>
        public static void SurfaceCorrection(
            float3 motion,
            float3 separationDir,
            float hitTime,
            bool startedInside,
            float endPenetration,
            float bounceScale,
            out float3 deltaPosition)
        {
            float3 dir = separationDir;
            dir.y = 0f;
            if (math.lengthsq(dir) < 1e-8f)
                dir = new float3(1f, 0f, 0f);
            else
                dir = math.normalize(dir);

            float scale = math.saturate(bounceScale);
            if (startedInside)
            {
                float gap = math.lerp(-WallRestingOverlap, ShipShipDepenetrationSkin, scale);
                deltaPosition = dir * math.clamp(
                    math.max(0f, endPenetration) + gap, 0f, RestingSeparationStep);
            }
            else
            {
                float3 step = motion;
                step.y = 0f;
                float into = math.max(0f, -math.dot(step, dir));
                deltaPosition = dir * (into * (1f - math.saturate(hitTime))
                                       + ShipShipDepenetrationSkin * scale);
            }

            deltaPosition.y = 0f;
        }

        /// <summary>
        /// Asteroid hit for one ship step. The rock does not move.
        /// Damage at or above remaining health keeps the integrated path and only cuts
        /// closing speed by health / damage. A surviving rock cancels the inward speed
        /// and adds a rebound scaled by the rock's share of the two masses, so a
        /// gem-loaded hull leaves more softly instead of drilling back in. Restitution
        /// falls as damage approaches health, so a near-break hit yields instead of pinging.
        /// It also fades out for a slow touch, so thrust into a rock rests on it. Friction
        /// slows the slide along the rock in proportion to how hard the hull hits or presses.
        /// </summary>
        public static AsteroidContactResult ResolveAsteroidContact(
            float3 velocity,
            float3 fromPosition,
            float3 toPosition,
            float3 rockPosition,
            float rockRadius,
            float shipCircleRadius,
            bool useHull,
            in GemCollectMath.HullCollectFootprint footprint,
            quaternion shipRotation,
            float shipMass,
            float rockMass,
            float restitution,
            float friction,
            float pushSpeed,
            float impactDamage,
            float rockHealth,
            bool allowPunchThrough,
            float minPunchClosingSpeed,
            float mapW,
            float mapH,
            float dt)
        {
            var result = new AsteroidContactResult { Velocity = velocity };
            float3 vel = velocity;
            vel.y = 0f;
            result.Velocity = vel;

            float3 motion = ToroidalMapEcs.ShortestOffsetXZ(fromPosition, toPosition, mapW, mapH);
            motion.y = 0f;
            bool hit;
            float hitTime;
            bool startedInside;
            float endPenetration;
            float3 normal;
            if (useHull)
            {
                hit = TryHullRockTimeOfImpact(
                    fromPosition, motion, rockPosition, rockRadius, shipRotation, footprint,
                    mapW, mapH, out hitTime, out normal, out startedInside, out endPenetration);
            }
            else
            {
                hit = TryCircleTimeOfImpact(
                    fromPosition, toPosition, rockPosition, rockPosition,
                    math.max(0f, shipCircleRadius) + math.max(0f, rockRadius),
                    mapW, mapH, out hitTime, out normal, out startedInside, out endPenetration);
            }

            if (!hit)
                return result;

            result.Hit = true;
            result.NormalShipFromRock = normal;
            float closing = math.max(0f, -math.dot(vel, normal));
            result.ClosingSpeed = closing;

            bool breaks = allowPunchThrough
                          && closing >= minPunchClosingSpeed
                          && impactDamage > 0.01f
                          && rockHealth < impactDamage;
            if (breaks)
            {
                float reduction = impactDamage > 1e-4f ? rockHealth / impactDamage : 0f;
                ApplyForwardSpeedReduction(ref vel, normal, reduction);
                result.PunchThrough = true;
                result.Velocity = vel;
                result.DeltaPosition = float3.zero;
                return result;
            }

            float ratio = rockHealth > 0.01f ? math.saturate(impactDamage / rockHealth) : 1f;
            float bounceScale = WallBounceScale(closing, pushSpeed);
            float e = math.saturate(restitution) * (1f - ratio) * bounceScale;
            ApplyShipVsStaticMassiveImpulse(ref vel, normal, shipMass, rockMass, e, float3.zero, friction);
            result.Velocity = vel;
            // Stop on the rock this tick. Coasting the rebound in the same step
            // yanked the hull back past the pose it started from, which read as a snap.
            // The bounced velocity leaves on the next motor step.
            SurfaceCorrection(
                motion, normal, hitTime, startedInside, endPenetration, bounceScale, out float3 delta);
            result.DeltaPosition = delta;
            result.StartedInside = startedInside;
            result.Penetration = endPenetration;
            result.BounceScale = bounceScale;
            return result;
        }

        /// <summary>Velocity and placement for one <see cref="ResolveAsteroidContact"/> call.</summary>
        public struct AsteroidContactResult
        {
            public float3 Velocity;
            public float3 DeltaPosition;
            public float3 NormalShipFromRock;
            public float ClosingSpeed;
            public bool Hit;
            public bool PunchThrough;
            /// <summary>True when the hull was already touching at the start of the step.</summary>
            public bool StartedInside;
            /// <summary>Overlap at the end of the step. Only set when <see cref="StartedInside"/>.</summary>
            public float Penetration;
            /// <summary><see cref="WallBounceScale"/> of this touch.</summary>
            public float BounceScale;
        }

        /// <summary>
        /// Time of impact of a yaw-aligned hull against a static rock. Samples the step,
        /// then bisects the first sample that overlaps. A step that starts clear and
        /// only touches mid-way still stops at the entry.
        /// </summary>
        static bool TryHullRockTimeOfImpact(
            float3 fromPosition,
            float3 motion,
            float3 rockPosition,
            float rockRadius,
            quaternion shipRotation,
            in GemCollectMath.HullCollectFootprint footprint,
            float mapW,
            float mapH,
            out float hitTime,
            out float3 normalShipFromRock,
            out bool startedInside,
            out float endPenetration)
        {
            const int Samples = 8;
            hitTime = 0f;
            normalShipFromRock = new float3(1f, 0f, 0f);
            startedInside = false;
            endPenetration = 0f;

            int firstHit = -1;
            float3 hitNormal = new float3(1f, 0f, 0f);
            for (int s = 0; s <= Samples; s++)
            {
                float t = s / (float)Samples;
                if (!HullOverlapsRock(
                        fromPosition, motion, t, rockPosition, rockRadius, shipRotation, footprint,
                        mapW, mapH, out float3 normal, out _))
                    continue;
                firstHit = s;
                hitNormal = normal;
                break;
            }

            if (firstHit < 0)
                return false;

            if (firstHit == 0)
            {
                if (!HullOverlapsRock(
                        fromPosition, motion, 1f, rockPosition, rockRadius, shipRotation, footprint,
                        mapW, mapH, out float3 endNormal, out float endPen))
                    return false;

                // Already touching at the start of the step. Sliding out from the
                // end pose keeps the hull on the surface. A fresh hitTime of 0
                // rewound the whole step and snapped the ship backward.
                startedInside = true;
                hitTime = 0f;
                normalShipFromRock = endNormal;
                endPenetration = endPen;
                return true;
            }

            float lo = (firstHit - 1) / (float)Samples;
            float hi = firstHit / (float)Samples;
            float3 entryNormal = hitNormal;
            for (int i = 0; i < 6; i++)
            {
                float mid = (lo + hi) * 0.5f;
                if (HullOverlapsRock(
                        fromPosition, motion, mid, rockPosition, rockRadius, shipRotation, footprint,
                        mapW, mapH, out float3 midNormal, out _))
                {
                    hi = mid;
                    entryNormal = midNormal;
                }
                else
                {
                    lo = mid;
                }
            }

            hitTime = hi;
            startedInside = false;
            endPenetration = 0f;
            normalShipFromRock = entryNormal;
            return true;
        }

        static bool HullOverlapsRock(
            float3 fromPosition,
            float3 motion,
            float t,
            float3 rockPosition,
            float rockRadius,
            quaternion shipRotation,
            in GemCollectMath.HullCollectFootprint footprint,
            float mapW,
            float mapH,
            out float3 normalShipFromRock,
            out float penetration)
        {
            float3 pos = fromPosition + motion * math.saturate(t);
            pos.y = 0f;
            pos = ToroidalMapEcs.Wrap(pos, mapW, mapH);
            return GemCollectMath.TryCircleOverlapsHull(
                rockPosition, rockRadius, pos, shipRotation, footprint,
                mapW, mapH, out normalShipFromRock, out penetration);
        }

        static void ContactNormal(float3 relative, float3 relativeMotion, out float3 normal)
        {
            relative.y = 0f;
            if (math.lengthsq(relative) > 1e-8f)
            {
                normal = math.normalize(relative);
                return;
            }

            relativeMotion.y = 0f;
            if (math.lengthsq(relativeMotion) > 1e-8f)
            {
                normal = math.normalize(-relativeMotion);
                return;
            }

            normal = new float3(1f, 0f, 0f);
        }

        /// <summary>
        /// Impulse against a body the ship cannot move (an asteroid, planet, or moon). Two-body exchange
        /// would give the rock a velocity and then throw it away, so a ship heavier than
        /// the rock — a gem-loaded hull against a smaller asteroid — kept moving inward
        /// and the position correction pulled it back out. The hull cannot pass through,
        /// so the inward normal speed is removed. The rebound is the wall bounce scaled
        /// by the rock's share of the two masses: a heavier ship leaves more slowly and
        /// keeps its tangent speed. A rock much heavier than the ship approaches a full
        /// wall reflect.
        /// <para>
        /// [STANDARD] Coulomb friction: the slide loses at most <paramref name="friction"/> ×
        /// the speed this contact changed along the normal. A hard hit scrubs once, and held
        /// thrust scrubs a little every tick, so pressing harder drags more. It can stop the
        /// slide but never reverse it.
        /// </para>
        /// </summary>
        /// <param name="shipVelocity">Ship linear velocity — written on bounce.</param>
        /// <param name="normalShipFromBody">Unit normal from body toward ship.</param>
        /// <param name="shipMass">Ship collision mass (mobility total: hull + gems + people).</param>
        /// <param name="bodyMass">Virtual body mass (Size × mass-per-size).</param>
        /// <param name="restitution">Bounce coefficient from asteroid settings.</param>
        /// <param name="bodyVelocity">The body's own velocity. Zero for a rock or planet, orbit velocity for a moon.</param>
        /// <param name="friction">Surface friction coefficient. 0 slides like ice.</param>
        /// <returns>True when inbound normal speed was stopped and, when <paramref name="restitution"/> is positive, rebounded.</returns>
        public static bool ApplyShipVsStaticMassiveImpulse(
            ref float3 shipVelocity,
            float3 normalShipFromBody,
            float shipMass,
            float bodyMass,
            float restitution,
            float3 bodyVelocity = default,
            float friction = 0f)
        {
            float3 n = normalShipFromBody;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                return false;
            n = math.normalize(n);

            // Everything below is measured from the body, so a moon sweeping into a parked
            // ship hits it as hard as the ship drifting into the moon at the same speed.
            float3 body = bodyVelocity;
            body.y = 0f;
            float3 vel = shipVelocity - body;
            vel.y = 0f;
            float vn = math.dot(vel, n);
            if (vn >= 0f)
                return false;

            float closing = -vn;
            float mS = math.max(MinCollisionMass, shipMass);
            float mB = math.max(MinCollisionMass, bodyMass);
            float rockShare = mB / (mS + mB);
            float outward = math.saturate(restitution) * closing * rockShare;
            float3 slide = vel + n * closing;
            float slideSpeed = math.length(slide);
            float scrub = math.max(0f, friction) * (closing + outward);
            if (scrub > 0f && slideSpeed > 1e-5f)
                slide *= math.max(0f, slideSpeed - scrub) / slideSpeed;
            vel = slide + n * outward + body;
            vel.y = 0f;
            shipVelocity = vel;
            return true;
        }

        /// <summary>
        /// Ship hits an infinite-mass wall (planet / moon). Equivalent to the classical reflect
        /// <c>v − n·vn·(1+e)</c> when the wall does not move.
        /// </summary>
        /// <param name="shipVelocity">Ship linear velocity — written on bounce.</param>
        /// <param name="normalShipFromBody">Unit normal from body toward ship.</param>
        /// <param name="restitution">Bounce coefficient (typically <see cref="DefaultInfiniteMassRestitution"/>).</param>
        /// <returns>True when inbound normal speed was reflected.</returns>
        public static bool ApplyInfiniteMassWallImpulse(
            ref float3 shipVelocity,
            float3 normalShipFromBody,
            float restitution)
        {
            float3 n = normalShipFromBody;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                return false;
            n = math.normalize(n);

            float3 vel = shipVelocity;
            vel.y = 0f;
            float vn = math.dot(vel, n);
            if (vn >= 0f)
                return false;

            float e = math.saturate(restitution);
            // [STANDARD] Infinite-mass wall: J/m_ship = −(1+e)·vn along n.
            vel -= n * vn * (1f + e);
            shipVelocity = vel;
            return true;
        }

        /// <summary>
        /// Asteroid breaks on this hit (remaining health &lt; collision damage). Do not reflect.
        /// Remove <paramref name="speedReduction"/> of the into-rock speed and keep the same
        /// direction. Tangential slide is unchanged.
        /// 5 HP / 20 damage → 0.25 → closing speed becomes 75% of incoming.
        /// 10 HP / 20 damage → 0.50. Health ≥ damage stays on the finite-mass bounce.
        /// </summary>
        /// <param name="shipVelocity">Ship linear velocity — written when it was closing.</param>
        /// <param name="normalShipFromBody">Unit normal from the asteroid toward the ship.</param>
        /// <param name="speedReduction">
        /// Fraction of into-rock speed to remove, in [0, 1). <c>health / damage</c>.
        /// </param>
        /// <returns>True when inbound normal speed was reduced.</returns>
        public static bool ApplyForwardSpeedReduction(
            ref float3 shipVelocity,
            float3 normalShipFromBody,
            float speedReduction)
        {
            float3 n = normalShipFromBody;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                return false;
            n = math.normalize(n);

            float3 vel = shipVelocity;
            vel.y = 0f;
            float vn = math.dot(vel, n);
            // Already leaving the rock — nothing to take off the closing speed.
            if (vn >= 0f)
                return false;

            float reduction = math.saturate(speedReduction);
            // vn is negative. Subtracting n·vn·reduction moves that component toward zero
            // and does not cross into a rebound (reduction &lt; 1).
            vel -= n * (vn * reduction);
            shipVelocity = vel;
            return true;
        }

        /// <summary>
        /// Infinite-mass wall that is itself moving (interpolated remote hull, gem moon).
        /// Reflects <paramref name="shipVelocity"/> in the wall's rest frame, then adds the
        /// wall velocity back so only relative closing speed bounces.
        /// </summary>
        public static bool ApplyMovingWallImpulse(
            ref float3 shipVelocity,
            float3 wallVelocity,
            float3 normalShipFromWall,
            float restitution)
        {
            float3 relative = shipVelocity - wallVelocity;
            relative.y = 0f;
            if (!ApplyInfiniteMassWallImpulse(ref relative, normalShipFromWall, restitution))
                return false;

            float3 wall = wallVelocity;
            wall.y = 0f;
            shipVelocity = relative + wall;
            shipVelocity.y = 0f;
            return true;
        }

        /// <summary>
        /// Two-body bounce, then a minimum separating speed so overlapping hulls cannot
        /// rest with ~0 relative normal velocity (the overlap-and-stick case).
        /// </summary>
        public static bool ApplyTwoBodyImpulseWithMinSeparation(
            ref float3 velocityA,
            ref float3 velocityB,
            float3 normalAFromB,
            float massA,
            float massB,
            float restitution,
            float minSeparatingSpeed)
        {
            bool bounced = ApplyTwoBodyImpulse(
                ref velocityA, ref velocityB, normalAFromB, massA, massB, restitution);
            bool separated = EnsureMinSeparatingSpeed(
                ref velocityA, ref velocityB, normalAFromB, massA, massB, minSeparatingSpeed);
            return bounced || separated;
        }

        /// <summary>
        /// If A is not moving away from B along <paramref name="normalAFromB"/> fast enough,
        /// add equal-and-opposite Δv (mass-weighted) to reach <paramref name="minSeparatingSpeed"/>.
        /// </summary>
        public static bool EnsureMinSeparatingSpeed(
            ref float3 velocityA,
            ref float3 velocityB,
            float3 normalAFromB,
            float massA,
            float massB,
            float minSeparatingSpeed)
        {
            float3 n = normalAFromB;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                return false;
            n = math.normalize(n);

            float3 vA = velocityA;
            float3 vB = velocityB;
            vA.y = 0f;
            vB.y = 0f;

            float minSep = math.max(0f, minSeparatingSpeed);
            float vnRel = math.dot(vA - vB, n);
            if (vnRel >= minSep)
                return false;

            float need = minSep - vnRel;
            float mA = math.max(MinCollisionMass, massA);
            float mB = math.max(MinCollisionMass, massB);
            float invSum = 1f / (mA + mB);
            vA += n * (need * mB * invSum);
            vB -= n * (need * mA * invSum);
            velocityA = vA;
            velocityB = vB;
            return true;
        }

        /// <summary>
        /// One ship↔ship velocity solve for a caller that does not run the rigid
        /// contact passes. Closing speed and the two masses set the push.
        /// The deterministic tick uses <see cref="ApplyShipShipRigidImpulse"/> instead.
        /// </summary>
        /// <param name="velocityA">Planar velocity of body A (the ship the normal points toward).</param>
        /// <param name="velocityB">Planar velocity of body B.</param>
        /// <param name="normalAFromB">Unit normal from B toward A.</param>
        /// <param name="rammingMassA">Ramming mass of A.</param>
        /// <param name="rammingMassB">Ramming mass of B.</param>
        /// <param name="restitution">Bounce coefficient supplied by the caller.</param>
        public static ShipShipContactResult ResolveShipShipContact(
            float3 velocityA,
            float3 velocityB,
            float3 normalAFromB,
            float rammingMassA,
            float rammingMassB,
            float restitution)
        {
            var result = new ShipShipContactResult
            {
                VelocityA = velocityA,
                VelocityB = velocityB,
            };

            // --- Flatten to the play plane ---
            float3 n = normalAFromB;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                return result;
            n = math.normalize(n);

            float3 vA = velocityA;
            float3 vB = velocityB;
            vA.y = 0f;
            vB.y = 0f;

            // Negative ⇒ A is still approaching B along the separation normal.
            float vnRel = math.dot(vA - vB, n);
            float closing = math.max(0f, -vnRel);
            result.ClosingSpeed = closing;
            result.IsValid = true;

            // Already separating, or a numerical rest: leave velocity alone.
            if (vnRel >= -ShipShipTickRestEpsilon)
            {
                result.VelocityA = vA;
                result.VelocityB = vB;
                return result;
            }

            // Impulse scales with closing speed and with both masses. A light hit is a light push.
            result.IsImpact = true;
            result.AppliedImpulse = ApplyTwoBodyImpulse(
                ref vA, ref vB, n, rammingMassA, rammingMassB, restitution);
            result.VelocityA = vA;
            result.VelocityB = vB;
            return result;
        }

        /// <summary>
        /// Velocity result of one <see cref="ResolveShipShipContact"/> call.
        /// Positions are not part of this result — callers leave physics poses or restore
        /// the pre-collision pose themselves.
        /// </summary>
        public struct ShipShipContactResult
        {
            public float3 VelocityA;
            public float3 VelocityB;
            public bool AppliedImpulse;
            public bool IsValid;
            /// <summary>Approach speed along the normal, world units/sec. Zero when separating.</summary>
            public float ClosingSpeed;
            /// <summary>True when <see cref="ClosingSpeed"/> reached <see cref="ShipShipTapClosingSpeed"/>.</summary>
            public bool IsImpact;
        }

        /// <summary>
        /// Pushes overlapping hulls apart along the contact normal. When both may move,
        /// the heavier ship travels less. When only one may move (predicted local vs an
        /// interpolated remote), that ship takes the full penetration plus skin.
        /// Live ship↔ship bounce does not call this. The server keeps the physics pose.
        /// A predicting client restores its pre-collision pose instead of taking a share.
        /// </summary>
        public static void ApplyMassWeightedDepenetration(
            ref float3 posA,
            ref float3 posB,
            float3 normalAFromB,
            float penetration,
            float massA,
            float massB,
            bool moveA,
            bool moveB)
        {
            if (penetration <= 0f || (!moveA && !moveB))
                return;

            float3 n = normalAFromB;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                n = new float3(1f, 0f, 0f);
            else
                n = math.normalize(n);

            float depth = penetration + ShipShipDepenetrationSkin;
            if (moveA && moveB)
            {
                float mA = math.max(MinCollisionMass, massA);
                float mB = math.max(MinCollisionMass, massB);
                float invSum = 1f / (mA + mB);
                posA += n * (depth * mB * invSum);
                posB -= n * (depth * mA * invSum);
            }
            else if (moveA)
            {
                posA += n * depth;
            }
            else
            {
                posB -= n * depth;
            }

            posA.y = 0f;
            posB.y = 0f;
        }

        /// <summary>
        /// Client predicted hull vs a static interpolated remote: PhysX assigns the whole
        /// positional correction to the dynamic ship. The server splits that same depth by
        /// movement mass. Keeps only the local share along <paramref name="normalShipFromRemote"/>
        /// so a ram does not yo-yo the owner back to the contact skin every tick.
        /// Tangential shove (other contacts) is left on <paramref name="solvedPosition"/>.
        /// </summary>
        /// <param name="integratedPosition">Pre-solve pose: snapshot position + snapshot velocity × dt.</param>
        /// <param name="solvedPosition">Post-PhysX pose (full static-body depenetration).</param>
        /// <param name="normalShipFromRemote">Unit normal from the remote toward the local ship.</param>
        /// <param name="movementMassLocal">Local movement mass (same scalar the solver uses).</param>
        /// <param name="movementMassRemote">Remote movement mass.</param>
        public static float3 KeepLocalShareOfStaticDepenetration(
            float3 integratedPosition,
            float3 solvedPosition,
            float3 normalShipFromRemote,
            float movementMassLocal,
            float movementMassRemote)
        {
            float3 shove = solvedPosition - integratedPosition;
            shove.y = 0f;
            float3 n = normalShipFromRemote;
            n.y = 0f;
            if (math.lengthsq(shove) < 1e-8f || math.lengthsq(n) < 1e-8f)
                return solvedPosition;
            n = math.normalize(n);

            float along = math.dot(shove, n);
            // Not pushed out along the separation normal, or a teleport-sized delta — leave PhysX.
            if (along <= 1e-4f || along > 12f)
                return solvedPosition;

            float mLocal = math.max(MinCollisionMass, movementMassLocal);
            float mRemote = math.max(MinCollisionMass, movementMassRemote);
            // [STANDARD] Inverse-mass split: local moves by mRemote / (mLocal + mRemote).
            float localShare = mRemote / (mLocal + mRemote);
            float3 tangent = shove - n * along;
            float3 corrected = integratedPosition + n * (along * localShare) + tangent;
            corrected.y = solvedPosition.y;
            return corrected;
        }

        /// <summary>
        /// Four face axes for one hull-vs-hull sweep. Stored by value so a pair
        /// test does not allocate.
        /// </summary>
        struct HullFaceSweep
        {
            float2 _axis0, _axis1, _axis2, _axis3;
            float _sep0, _sep1, _sep2, _sep3;
            float _vel0, _vel1, _vel2, _vel3;
            float _reach0, _reach1, _reach2, _reach3;

            public void Set(int index, float2 axis, float sep0, float sepVel, float reach)
            {
                switch (index)
                {
                    case 0:
                        _axis0 = axis;
                        _sep0 = sep0;
                        _vel0 = sepVel;
                        _reach0 = reach;
                        break;
                    case 1:
                        _axis1 = axis;
                        _sep1 = sep0;
                        _vel1 = sepVel;
                        _reach1 = reach;
                        break;
                    case 2:
                        _axis2 = axis;
                        _sep2 = sep0;
                        _vel2 = sepVel;
                        _reach2 = reach;
                        break;
                    default:
                        _axis3 = axis;
                        _sep3 = sep0;
                        _vel3 = sepVel;
                        _reach3 = reach;
                        break;
                }
            }

            public readonly void Get(int index, out float2 axis, out float sep0, out float sepVel, out float reach)
            {
                switch (index)
                {
                    case 0:
                        axis = _axis0;
                        sep0 = _sep0;
                        sepVel = _vel0;
                        reach = _reach0;
                        return;
                    case 1:
                        axis = _axis1;
                        sep0 = _sep1;
                        sepVel = _vel1;
                        reach = _reach1;
                        return;
                    case 2:
                        axis = _axis2;
                        sep0 = _sep2;
                        sepVel = _vel2;
                        reach = _reach2;
                        return;
                    default:
                        axis = _axis3;
                        sep0 = _sep3;
                        sepVel = _vel3;
                        reach = _reach3;
                        return;
                }
            }
        }
    }
}
