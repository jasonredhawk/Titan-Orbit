using Unity.Mathematics;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// Shared 1D contact-impulse math for ship bounce. Owns normal energy transfer so
    /// mass and closing speed produce the correct rebound — Unity Physics only depenetrates
    /// (asteroid material restitution is 0) and raises collision events.
    /// <para>
    /// Used by same-tile <c>ShipCollisionBounceSystem</c> and retired cross-seam
    /// <c>ShipToroidalWorldCollisionLogic</c> so predicted client and server stay in lockstep.
    /// Tangential grip stays in <c>AsteroidColliderMaterialLogic.ApplyTangentialFriction</c>
    /// (orthogonal to this normal response).
    /// </para>
    /// <para>
    /// [STANDARD] Classical contact impulse along a unit normal with coefficient of restitution
    /// <c>e</c>. Live bounce uses one designer <c>e</c> (<c>AsteroidSettings.BounceRestitution</c>):
    /// world bodies are an infinite-mass wall; ship↔ship is two-body ramming mass.
    /// </para>
    /// </summary>
    public static class ShipCollisionImpulseLogic
    {
        /// <summary>
        /// Default ship↔ship bounce (0 = sticky merge along the normal, 1 = perfectly elastic).
        /// High enough that rams rebound like solid hulls instead of merging.
        /// </summary>
        public const float DefaultShipShipRestitution = 0.75f;

        /// <summary>
        /// Ship-vs-ship bounce used by the deterministic tick. Elastic, so equal mass
        /// exchanges normal velocity: matching speeds rebound equally, and a heavier
        /// hull changes speed less than the lighter one. This is not
        /// <c>AsteroidSettings.BounceRestitution</c> (the world-wall coefficient).
        /// </summary>
        public const float ShipShipTickRestitution = 1f;

        /// <summary>
        /// Approach slower than this (world units/sec along the normal) does not change
        /// velocity. Overlap still separates. Keeps resting hulls from vibrating.
        /// </summary>
        public const float ShipShipTickRestEpsilon = 0.05f;

        /// <summary>
        /// Largest positional split applied along the contact normal in one tick.
        /// A deeper overlap slides out over later ticks. One tick does not jump the hull
        /// to the fully separated pose.
        /// </summary>
        public const float ShipShipTickMaxSeparation = 0.75f;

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
        /// Virtual asteroid collision mass from designer Size × mass-per-size.
        /// Kept for retired seam helpers and Inspector assets — live bounce treats rocks as
        /// immovable walls (<see cref="ApplyInfiniteMassWallImpulse"/>).
        /// </summary>
        /// <param name="asteroidSize">Designer Size stored on <c>AsteroidState.Size</c>.</param>
        /// <param name="massPerSize">From <c>AsteroidSettings.CollisionMassPerSize</c>.</param>
        /// <returns>Clamped positive mass for the impulse denominator.</returns>
        public static float ComputeAsteroidCollisionMass(float asteroidSize, float massPerSize)
        {
            float size = math.max(0.01f, asteroidSize);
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
        /// One deterministic ship↔ship overlap. Both sides receive the same mass-weighted
        /// impulse and the same split of the overlap. Callers that do not own a hull
        /// (a client looking at an interpolated ship) discard that side's delta.
        /// Equal mass exchanges the normal velocity on a real approach. A heavier hull
        /// takes less of that change, so the lighter hull rebounds farther. A slow
        /// re-contact shares the normal speed by mass and does not add another rebound.
        /// Resting overlap still separates and does not change velocity.
        /// </summary>
        public static void ComputeDeterministicShipShip(
            float3 velocityA,
            float3 velocityB,
            float3 normalAFromB,
            float massA,
            float massB,
            float penetration,
            out float3 deltaVelocityA,
            out float3 deltaVelocityB,
            out float3 deltaPositionA,
            out float3 deltaPositionB,
            out float closingSpeed)
        {
            deltaVelocityA = float3.zero;
            deltaVelocityB = float3.zero;
            deltaPositionA = float3.zero;
            deltaPositionB = float3.zero;
            closingSpeed = 0f;

            float3 n = normalAFromB;
            n.y = 0f;
            if (math.lengthsq(n) < 1e-8f)
                n = new float3(1f, 0f, 0f);
            else
                n = math.normalize(n);

            float depth = math.max(0f, penetration) + ShipShipDepenetrationSkin;
            depth = math.min(depth, ShipShipResolveMaxSeparation);
            float mA = math.max(MinCollisionMass, massA);
            float mB = math.max(MinCollisionMass, massB);
            float share = 1f / (mA + mB);
            if (depth > 0f)
            {
                deltaPositionA = n * (depth * mB * share);
                deltaPositionB = -n * (depth * mA * share);
            }

            float3 vA = velocityA;
            float3 vB = velocityB;
            vA.y = 0f;
            vB.y = 0f;
            float vnRel = math.dot(vA - vB, n);
            closingSpeed = math.max(0f, -vnRel);
            if (vnRel >= -ShipShipTickRestEpsilon)
                return;

            // A real approach exchanges normal speed (elastic). A slow re-contact while
            // the hulls are still overlapped only shares that speed by mass (inelastic),
            // so thrust cannot bounce the pair again every tick.
            float restitution = closingSpeed >= ShipShipTapClosingSpeed
                ? ShipShipTickRestitution
                : 0f;

            float3 bouncedA = vA;
            float3 bouncedB = vB;
            if (!ApplyTwoBodyImpulse(
                    ref bouncedA, ref bouncedB, n, mA, mB, restitution))
                return;

            deltaVelocityA = bouncedA - vA;
            deltaVelocityB = bouncedB - vB;
        }

        /// <summary>
        /// Legacy finite-mass rock impulse (retired seam path). Live asteroid bounce uses
        /// <see cref="ApplyInfiniteMassWallImpulse"/> so a static rock always reflects incoming speed.
        /// The body does not move; only the ship velocity is rewritten.
        /// </summary>
        /// <param name="shipVelocity">Ship linear velocity — written on bounce.</param>
        /// <param name="normalShipFromBody">Unit normal from body toward ship.</param>
        /// <param name="shipMass">Ship collision mass (ramming mass).</param>
        /// <param name="bodyMass">Virtual body mass (asteroid Size × mass-per-size).</param>
        /// <param name="restitution">Bounce coefficient from asteroid settings.</param>
        /// <returns>True when a non-zero impulse was applied.</returns>
        public static bool ApplyShipVsStaticMassiveImpulse(
            ref float3 shipVelocity,
            float3 normalShipFromBody,
            float shipMass,
            float bodyMass,
            float restitution)
        {
            // Body velocity is always zero and stays zero (WorldStatic / intentional).
            float3 bodyVel = float3.zero;
            float3 shipVel = shipVelocity;
            if (!ApplyTwoBodyImpulse(
                    ref shipVel,
                    ref bodyVel,
                    normalShipFromBody,
                    shipMass,
                    bodyMass,
                    restitution))
                return false;

            shipVelocity = shipVel;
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
        /// 10 HP / 20 damage → 0.50. Health ≥ damage stays on
        /// <see cref="ApplyInfiniteMassWallImpulse"/> (full bounce).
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
        /// One ship↔ship velocity solve. Closing speed and the two masses set the push.
        /// There is no dead band that turns a real approach into a zero-restitution merge.
        /// Overlap separation is <see cref="ComputeDeterministicShipShip"/>.
        /// </summary>
        /// <param name="velocityA">Planar velocity of body A (the ship the normal points toward).</param>
        /// <param name="velocityB">Planar velocity of body B.</param>
        /// <param name="normalAFromB">Unit normal from B toward A.</param>
        /// <param name="rammingMassA">Ramming mass of A.</param>
        /// <param name="rammingMassB">Ramming mass of B.</param>
        /// <param name="restitution">Bounce coefficient. The tick passes <see cref="ShipShipTickRestitution"/>.</param>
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
    }
}
