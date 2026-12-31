using TitanOrbit.Core;
using TitanOrbit.Generation;
using Unity.Mathematics;

namespace TitanOrbit.Simulation
{
    /// <summary>
    /// Magnet-steered people transport motion ported from legacy PeopleTransportProjectile.
    /// Server people-transport systems and client <c>PeopleTransportVisualSyncSystem</c> share these
    /// constants and steering math so cosmetic flight matches delivery timing. Uses toroidal helpers
    /// from <see cref="ToroidalMapEcs"/> for wrap-aware paths.
    /// </summary>
    public static class PeopleTransportMath
    {
        /// <summary>
        /// Base hop time (seconds). Effective travel =
        /// <c>Target × DurationMultiplier / SpeedBonus</c> → 3 × 5 / 2.4 = 6.25s
        /// (the slower ECS feel before the 2.75s “visibility” speedup).
        /// </summary>
        public const float TargetVisualTravelSeconds = 3f;

        /// <summary>Stretches hop time — paired with <see cref="VisualTravelSpeedBonus"/>.</summary>
        public const float VisualTravelDurationMultiplier = 5f;

        /// <summary>Shortens hop time — paired with <see cref="VisualTravelDurationMultiplier"/>.</summary>
        public const float VisualTravelSpeedBonus = 2.4f;

        /// <summary>Outward nudge from planet surface when spawning a load transport (world units).</summary>
        public const float SurfaceSpawnOutwardNudge = 0.45f;

        /// <summary>Load flights cruise a bit faster than unload (toward the moving ship).</summary>
        public const float LoadMagnetSpeedMultiplier = 1.15f;
        public const float MagnetCloseRangeWorld = 5f;
        /// <summary>Mild end-of-hop speed-up (legacy 18/11 was too snappy with the slow cruise).</summary>
        public const float MagnetCloseRangeSpeedRatio = 1.25f;
        public const float ShipLoadCollectPadding = 0.22f;
        public const float ShipLoadCollectMinDistance = 0.4f;
        public const float ShipHullMagnetInset = 0.12f;
        public const float LoadDeliveryMinSeconds = 0.22f;
        public const float LoadDeliveryMinSpawnDistance = 0.35f;
        public const float UnloadDeliveryMinSeconds = 0.18f;
        public const float UnloadDeliveryMinTravelDistance = 0.3f;
        public const float TransportRadius = 0.25f;
        /// <summary>HP per person in sphere (legacy PeopleTransportProjectile.HealthPerShipLevel).</summary>
        public const float HealthPerPeopleAmount = 3f;

        /// <summary>
        /// Fraction of <see cref="ComputeMaxHealth"/> restored each second while the
        /// sphere heals in an orbit ring. From empty, that is about four seconds,
        /// after <see cref="OrbitHealthRegenDelaySeconds"/>.
        /// </summary>
        public const float OrbitHealthRegenFractionPerSecond = 0.25f;

        /// <summary>
        /// Seconds after the last hull-point drop before orbit regen runs.
        /// A hit inside the ring does not heal on the same tick.
        /// </summary>
        public const float OrbitHealthRegenDelaySeconds = 1f;
        /// <summary>Legacy PeopleTransportProjectile amount → scale curve range.</summary>
        public const float PeopleAmountScaleMin = 1f;
        public const float PeopleAmountScaleMax = 36f;
        public const float VisualScaleMinMultiplier = 0.9f;
        /// <summary>
        /// Max scale at <see cref="PeopleAmountScaleMax"/>. Load and unload batches
        /// are <c>shipLevel × planetLevel</c> (L6×L3 = +18, L6×L6 = +36).
        /// </summary>
        public const float VisualScaleMaxMultiplier = 2.7f;

        /// <summary>
        /// Hard combat / visual seat cap per ship. Extra people pack into these orbs
        /// (bigger, more HP). Pickup and drop hops stay separate short flights.
        /// </summary>
        public const int MaxEscortVisualSlots = 12;

        /// <summary>Authored PeopleTransport prefab root scale — used for escort hit radius.</summary>
        public const float EscortPrefabBaseUniform = 0.25f;

        /// <summary>Hull radii behind the ship for the first escort row.</summary>
        public const float EscortBackHullMul = 1.15f;

        /// <summary>Extra back spacing per row after the first.</summary>
        public const float EscortRowSpacingHullMul = 0.55f;

        /// <summary>World-unit pad added to each escort row.</summary>
        public const float EscortRowSpacingPad = 0.35f;

        /// <summary>Lateral offset from centerline as a fraction of hull radius.</summary>
        public const float EscortLateralHullMul = 0.42f;

        /// <summary>World-unit pad on the left/right escort columns.</summary>
        public const float EscortLateralPad = 0.22f;

        /// <summary>
        /// Closest formation radius as a multiple of the hull ellipse at that slot angle.
        /// </summary>
        public const float EscortRingMinRadiusMul = 1.1f;

        /// <summary>
        /// Farthest formation radius as a multiple of the hull ellipse at that slot angle.
        /// </summary>
        public const float EscortRingMaxRadiusMul = 2.5f;

        /// <summary>
        /// Aft-arc jitter (radians). Kept small so hash scatter cannot push a seat
        /// past the beam into the forward hemisphere.
        /// </summary>
        public const float EscortAngleJitter = 0.22f;

        /// <summary>Minimum world gap between neighboring escort spheres on the ring.</summary>
        public const float EscortSlotGap = 0.65f;

        /// <summary>
        /// When an escort is this close to its home, latch onto the slot.
        /// Stops idle jitter; they ride with the ship once caught up.
        /// </summary>
        public const float EscortSettleSnap = 0.18f;

        /// <summary>
        /// A troop sphere has joined its seeded slot (or finished a drone-style
        /// return) once it is this close to that home. Wider than
        /// <see cref="EscortSettleSnap"/> so one sim tick cannot skip the handoff.
        /// </summary>
        public const float TroopSlotArriveDistance = 0.45f;

        /// <summary>
        /// Ship-frame dock radius. Seat pose yaws every tick — the tiny settle snap
        /// never latches while orbiting, so inbound loads sat beside the hull until
        /// the ship left the ring.
        /// </summary>
        public const float EscortSeatAttachSlack = 1.25f;

        /// <summary>
        /// Un-latch a riding escort only if it is this far from home
        /// (wrap / teleport). Smaller gaps stay glued so they do not jitter.
        /// </summary>
        public const float EscortRideBreak = 5f;

        /// <summary>
        /// Extra reach past the outer formation ring when deciding an escort has
        /// caught the ship (yaw / orbit must not starve the ready call).
        /// </summary>
        public const float EscortGatherSlack = 1.25f;

        /// <summary>Follow cruise (world units/s) for a +36 capsule.</summary>
        public const float EscortFollowCruiseMin = 4f;

        /// <summary>Follow cruise (world units/s) for a +1 capsule.</summary>
        public const float EscortFollowCruiseMax = 6f;

        /// <summary>
        /// Load and unload hops travel at 52.5% of drone formation speed.
        /// The ship↔planet gap is only a few world units, so the ramp off the hull
        /// sets the speed; acceleration scales with the square of this factor
        /// inside the formation step so that ramp slows by the same amount.
        /// An inbound load whose ship sits in its own team triangle multiplies this
        /// by <see cref="TeamTriangleLoadSpeedMultiplier"/> (50% faster).
        /// </summary>
        public const float LoadUnloadSpeedMultiplier = 0.525f;

        /// <summary>
        /// Formation speed for a hold-X or death drop drifting to its rest point.
        /// Kept apart from <see cref="LoadUnloadSpeedMultiplier"/>: a slower drift
        /// leaves the pod close to the hull when the self-scoop block ends, so a
        /// ship that stays put could pull its own drop back in.
        /// </summary>
        public const float SpaceDropSpeedMultiplier = 0.7f;

        /// <summary>
        /// Extra cruise for a load hop flying onto a ship inside that ship's own
        /// team triangle. 1.5 is 50% faster than <see cref="LoadUnloadSpeedMultiplier"/>.
        /// Unload, recall-to-planet, and space drops do not use it.
        /// </summary>
        public const float TeamTriangleLoadSpeedMultiplier = 1.5f;

        /// <summary>
        /// Magnet lerp rate toward cruise. Lower than the generic transport <c>4</c>
        /// so escorts ease on instead of snapping up to speed.
        /// </summary>
        public const float EscortAccelRate = 1.45f;

        /// <summary>
        /// How close a ready capsule's center must be to ship center before launch.
        /// Wide enough that one orbit tick of hull motion cannot miss, still far
        /// inside the formation ring so seats cannot skip the walk-in.
        /// </summary>
        public const float EscortReadyCenterSlack = 0.75f;

        /// <summary>Must be this slow at center before the one-way planet launch.</summary>
        public const float EscortReadyStopSpeed = 0.4f;

        /// <summary>Escorts must fly at least this long before surface consume.</summary>
        public const float EscortUnloadMinSeconds = 0.55f;

        /// <summary>Fraction of the launch-to-surface gap that must be covered before consume.</summary>
        public const float EscortUnloadCoverFraction = 0.78f;

        /// <summary>Planar buzz wobble (world units) — smaller than hit radius so guns still connect.</summary>
        public const float EscortBuzzAmplitude = 0.16f;

        /// <summary>Buzz frequency (radians-scale with sin/cos of seconds).</summary>
        public const float EscortBuzzSpeed = 2.4f;

        /// <summary>
        /// Seconds for the shared drone/troop formation heading to catch ~63% of a yaw change.
        /// High enough that a flick-turn does not whip the pack; low enough that
        /// they still settle behind the hull. Linear velocity is not part of this —
        /// a ram impulse must not swing the pack off the nose.
        /// </summary>
        public const float EscortHeadingLagTau = 0.95f;

        /// <summary>
        /// Seconds for the shared formation center to catch ~63% of a hull translation.
        /// Parked troops and equipment drones ease with the ship instead of sticking to the pivot.
        /// Chases hull position, not velocity, so a ram that reverses speed does not fling the pack.
        /// </summary>
        public const float EscortPositionLagTau = 0.62f;

        /// <summary>
        /// Longest trail (world units) the formation center may sit off the hull.
        /// A hard thrust eases out to this gap and no farther.
        /// </summary>
        public const float EscortPositionLagMax = 4.25f;

        /// <summary>
        /// Gap that snaps the center onto the hull (respawn, turret stow).
        /// Larger than <see cref="EscortPositionLagMax"/> so cruise lag never snaps.
        /// </summary>
        public const float EscortPositionLagSnap = 24f;

        public static float EffectiveVisualTravelSeconds =>
            TargetVisualTravelSeconds * VisualTravelDurationMultiplier / VisualTravelSpeedBonus;

        public static float ComputeCruiseSpeed(float3 fromPos, float3 toPos, bool isLoad, float mapW, float mapH)
        {
            // --- Compute value ---
            float travelDist = ToroidalMapEcs.ToroidalDistance(fromPos, toPos, mapW, mapH);
            float cruiseSpeed = math.max(0.08f, travelDist / EffectiveVisualTravelSeconds);
            if (isLoad)
                cruiseSpeed *= LoadMagnetSpeedMultiplier;
            return cruiseSpeed;
        }

        /// <summary>
        /// Fixed hop duration matching <see cref="ComputeCruiseSpeed"/> (load is shorter).
        /// Both sides lerp spawn → live target over this clock so the flight is
        /// closed-form like drone escort — no independent magnet integration.
        /// </summary>
        public static float GetHopTravelSeconds(bool isLoad)
        {
            float travel = EffectiveVisualTravelSeconds;
            if (isLoad)
                travel /= LoadMagnetSpeedMultiplier;
            return math.max(0.35f, travel);
        }

        /// <summary>
        /// True when an unload hop should abort and fly home. Ownership is latched at
        /// launch; a capture (or any other flip) recalls leftover capsules.
        /// Hops that <see cref="ShouldKeepUnloadingAfterCapture"/> already re-latched
        /// onto the new owner are not a flip, so they finish the unload.
        /// </summary>
        public static bool ShouldRecallUnloadHop(byte ownerAtSpawn, TeamId liveOwner)
        {
            return ownerAtSpawn != (byte)liveOwner;
        }

        /// <summary>
        /// After a capture, keep flying the hop onto the planet while it is still
        /// under the 49% garrison buffer. <paramref name="alreadyReserved"/> is people
        /// on earlier hops that will also land and have not been counted in
        /// <paramref name="population"/> yet.
        /// </summary>
        public static bool ShouldKeepUnloadingAfterCapture(
            byte ownerAtSpawn,
            TeamId liveOwner,
            TeamId hopTeam,
            int population,
            int maxPopulation,
            int alreadyReserved)
        {
            if (ownerAtSpawn == 255 || ownerAtSpawn == (byte)liveOwner)
                return false;
            if (liveOwner != hopTeam || liveOwner == TeamId.None)
                return false;
            int projected = population + math.max(0, alreadyReserved);
            return PlanetPopulationMath.NeedsFriendlyGarrison(projected, maxPopulation);
        }

        /// <summary>Toroidal shortest-path lerp on XZ. Y is forced to 0.</summary>
        public static float3 ToroidalLerpXZ(float3 from, float3 to, float t, float mapW, float mapH)
        {
            from.y = 0f;
            to.y = 0f;
            t = math.saturate(t);
            float3 pos = from + ToroidalMapEcs.ShortestOffsetXZ(from, to, mapW, mapH) * t;
            pos.y = 0f;
            if (ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                pos = ToroidalMapEcs.Wrap(pos, mapW, mapH);
            return pos;
        }

        /// <summary>
        /// Closed-form hop pose: smoothstep from <paramref name="spawnPos"/> to the
        /// live <paramref name="targetPos"/> over <paramref name="travelSeconds"/>.
        /// Server sim and client VFX must share spawn time (NetworkTime seconds).
        /// </summary>
        public static float3 EvaluateDeterministicHop(
            float3 spawnPos,
            float3 targetPos,
            float elapsed,
            float travelSeconds,
            float mapW,
            float mapH)
        {
            float travel = math.max(0.08f, travelSeconds);
            float t = math.saturate(elapsed / travel);
            float s = t * t * (3f - 2f * t);
            return ToroidalLerpXZ(spawnPos, targetPos, s, mapW, mapH);
        }

        /// <summary>Analytic planar velocity of <see cref="EvaluateDeterministicHop"/>.</summary>
        public static float3 EvaluateDeterministicHopVelocity(
            float3 spawnPos,
            float3 targetPos,
            float elapsed,
            float travelSeconds,
            float mapW,
            float mapH)
        {
            float travel = math.max(0.08f, travelSeconds);
            float t = math.saturate(elapsed / travel);
            float ds = 6f * t * (1f - t);
            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(spawnPos, targetPos, mapW, mapH);
            offset.y = 0f;
            return offset * (ds / travel);
        }

        public static float3 SteerMagnetVelocity(
            float3 myPos,
            float3 targetPos,
            float3 currentVel,
            float dt,
            float cruiseSpeed,
            float mapW,
            float mapH)
        {
            myPos.y = 0f;
            targetPos.y = 0f;
            float3 toTarget = ToroidalMapEcs.ToroidalDirection(myPos, targetPos, mapW, mapH);
            float dist = ToroidalMapEcs.ToroidalDistance(myPos, targetPos, mapW, mapH);
            float closeSpeed = cruiseSpeed * MagnetCloseRangeSpeedRatio;
            float speed = dist <= MagnetCloseRangeWorld ? closeSpeed : cruiseSpeed;
            float3 targetVel = toTarget * speed;
            return math.lerp(currentVel, targetVel, math.saturate(speed * dt * 4f));
        }

        /// <summary>
        /// Same magnet as <see cref="SteerMagnetVelocity"/> with mass-scaled accel.
        /// Heavier capsules ease onto the new heading instead of snapping with the pack.
        /// </summary>
        public static float3 SteerEscortVelocity(
            float3 myPos,
            float3 targetPos,
            float3 currentVel,
            float dt,
            float cruiseSpeed,
            float peopleAmount,
            float mapW,
            float mapH)
        {
            float accelMul = EscortMassAccelMul(peopleAmount);
            myPos.y = 0f;
            targetPos.y = 0f;
            float3 toTarget = ToroidalMapEcs.ToroidalDirection(myPos, targetPos, mapW, mapH);
            float dist = ToroidalMapEcs.ToroidalDistance(myPos, targetPos, mapW, mapH);
            float speed = cruiseSpeed;
            if (dist < MagnetCloseRangeWorld)
                speed = math.max(0.4f, cruiseSpeed * math.saturate(dist / MagnetCloseRangeWorld));
            float3 targetVel = toTarget * speed;
            return math.lerp(currentVel, targetVel, math.saturate(cruiseSpeed * dt * EscortAccelRate * accelMul));
        }

        /// <summary>
        /// Ease onto a point: speed scales with remaining distance so arrival
        /// does not floor at a crawl and then teleport.
        /// </summary>
        public static float3 SteerEscortArriveVelocity(
            float3 myPos,
            float3 targetPos,
            float3 currentVel,
            float dt,
            float cruiseSpeed,
            float peopleAmount,
            float mapW,
            float mapH)
        {
            float accelMul = EscortMassAccelMul(peopleAmount);
            myPos.y = 0f;
            targetPos.y = 0f;
            float3 toTarget = ToroidalMapEcs.ToroidalDirection(myPos, targetPos, mapW, mapH);
            float dist = ToroidalMapEcs.ToroidalDistance(myPos, targetPos, mapW, mapH);
            float speed = math.min(cruiseSpeed, dist / 0.42f);
            float3 targetVel = toTarget * speed;
            return math.lerp(currentVel, targetVel, math.saturate(cruiseSpeed * dt * EscortAccelRate * accelMul));
        }

        /// <summary>Ship motion this frame (toroidal) so ready capsules can track a moving center.</summary>
        public static float3 GetEscortShipCarryDelta(
            float3 lastShipPos,
            float3 shipPos,
            float mapW,
            float mapH)
        {
            lastShipPos.y = 0f;
            shipPos.y = 0f;
            if (ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                return ToroidalMapEcs.ShortestOffsetXZ(lastShipPos, shipPos, mapW, mapH);
            return shipPos - lastShipPos;
        }

        /// <summary>
        /// People packed into one load or unload sphere: <c>shipLevel × planetLevel</c>
        /// (L6 ship at L3 planet → 18). Callers may still send a smaller partial when
        /// surplus, remaining crew, or cargo space is tight.
        /// </summary>
        public static int GetTransferChunk(int shipLevel, int planetLevel)
        {
            return math.max(1, math.max(1, shipLevel) * math.max(1, planetLevel));
        }

        /// <summary>
        /// People packed into one unload sphere — same as <see cref="GetTransferChunk"/>.
        /// </summary>
        public static int GetUnloadChunk(int shipLevel, int planetLevel)
        {
            return GetTransferChunk(shipLevel, planetLevel);
        }

        /// <summary>
        /// Troops a ship can put down each second, per ship level. A level 3 ship lands 6 a second and
        /// a Titan (level 7) lands 14, so a hold of 470 takes at least 32 seconds. At one launch per
        /// second it took 11 to 30, depending on how big its transports were. The extra seconds are
        /// the time defenders have to answer the siren.
        /// </summary>
        public const float UnloadTroopsPerSecondPerShipLevel = 2f;

        /// <summary>
        /// Shortest wait between two unload launches, in seconds. It keeps small transports at the old
        /// one-per-second pace; without it a level 6 ship with a few troops would fire them all at once.
        /// </summary>
        public const float MinUnloadIntervalSeconds = 1f;

        /// <summary>
        /// Seconds to wait after launching one unload transport before the next may leave.
        /// <para>
        /// [TITAN-ORBIT] Transports keep their size, so a bigger load means a longer wait, not smaller
        /// spheres: 40 troops from a Titan is 40 / (2 × 7) = 2.9 seconds. Shared by
        /// <c>PeopleTransportDispatchSystem</c> (which enforces it) and <c>BotShipBrainSystem</c> (which
        /// plans how long a landing stays under turret fire), so the two can never disagree.
        /// </para>
        /// </summary>
        /// <param name="peopleInTransport">Troops inside the transport that just launched.</param>
        /// <param name="shipLevel">Level of the ship unloading. Titans are level 7.</param>
        public static float GetUnloadIntervalSeconds(int peopleInTransport, int shipLevel)
        {
            float troopsPerSecond = UnloadTroopsPerSecondPerShipLevel * math.max(1, shipLevel);
            return math.max(MinUnloadIntervalSeconds, math.max(0, peopleInTransport) / troopsPerSecond);
        }

        /// <summary>
        /// How many escort spheres for this cargo. Pack size is
        /// <paramref name="chunk"/> (ship × planet). Extra people merge into
        /// <see cref="MaxEscortVisualSlots"/> orbs instead of spawning more.
        /// </summary>
        public static int GetEscortSlotCount(int people, int chunk)
        {
            if (people <= 0)
                return 0;
            chunk = math.max(1, chunk);
            int raw = (people + chunk - 1) / chunk;
            return math.min(raw, MaxEscortVisualSlots);
        }

        /// <summary>
        /// People in one packed escort slot. Full capsules are <paramref name="chunk"/>
        /// (L1×L3 → 3); the last holds the remainder. If the safety ceiling clamps
        /// the count, leftover people spread so the sum still equals
        /// <paramref name="people"/>.
        /// </summary>
        public static int GetEscortSlotAmount(int people, int chunk, int slotIndex)
        {
            chunk = math.max(1, chunk);
            int count = GetEscortSlotCount(people, chunk);
            if (count <= 0 || slotIndex < 0 || slotIndex >= count)
                return 0;

            int full = people / chunk;
            int rem = people % chunk;
            int rawCount = rem > 0 ? full + 1 : full;
            if (count < rawCount)
            {
                int baseAmt = people / count;
                int extra = people - baseAmt * count;
                return baseAmt + (slotIndex < extra ? 1 : 0);
            }

            if (slotIndex < full)
                return chunk;
            if (slotIndex == full && rem > 0)
                return rem;
            return 0;
        }

        /// <summary>Heavier capsules cruise slower. Used to remap follow into 6 → 4.</summary>
        public static float EscortMassSpeedMul(float peopleAmount)
        {
            return 1f / math.sqrt(1f + math.max(0f, peopleAmount - 1f) * 0.038f);
        }

        /// <summary>Follow cruise in the 4–6 band. +1 → 6, +36 → 4.</summary>
        public static float GetEscortFollowCruise(float peopleAmount)
        {
            float t = math.saturate(
                (math.max(PeopleAmountScaleMin, peopleAmount) - PeopleAmountScaleMin) /
                math.max(0.01f, PeopleAmountScaleMax - PeopleAmountScaleMin));
            return math.lerp(EscortFollowCruiseMax, EscortFollowCruiseMin, t);
        }

        /// <summary>Heavier capsules ease onto heading more slowly. +1 → 1, +36 → ~0.52.</summary>
        public static float EscortMassAccelMul(float peopleAmount)
        {
            return 1f / math.sqrt(1f + math.max(0f, peopleAmount - 1f) * 0.095f);
        }

        /// <summary>Deterministic 0..1 hash so peers share the same escort layout with no extra net.</summary>
        public static float EscortSlotHash01(int shipNetworkId, int salt)
        {
            uint h = (uint)(shipNetworkId * unchecked((int)0x9E3779B9) ^ (salt * unchecked((int)0x85EBCA77)));
            h ^= h >> 16;
            h *= 0x7FEB352D;
            h ^= h >> 15;
            return (h & 0xFFFFu) / 65535f;
        }

        /// <summary>
        /// Hull surface distance along a ship-local XZ direction using the covering
        /// ellipse (extent X = beam, extent Z = length). Not an average of the axes.
        /// </summary>
        public static float GetHullRadiusAlongLocalDir(float extX, float extZ, float localX, float localZ)
        {
            float a = math.max(BodyCollisionMath.MinShipHullRadiusWorld, extX);
            float b = math.max(BodyCollisionMath.MinShipHullRadiusWorld, extZ);
            float2 dir = new float2(localX, localZ);
            float len = math.length(dir);
            if (len < 1e-5f)
                return a;
            dir /= len;
            float d = (dir.x / a) * (dir.x / a) + (dir.y / b) * (dir.y / b);
            return 1f / math.sqrt(math.max(1e-8f, d));
        }

        /// <summary>
        /// Per-slot radius as 1.1–2.5× the hull ellipse along <paramref name="localX"/> /
        /// <paramref name="localZ"/> (ship-local right / forward-back). Outer seat rings
        /// step farther out so 10–30 capsules do not stack on the same hash.
        /// </summary>
        public static float GetEscortSlotRadius(
            float extX,
            float extZ,
            float localX,
            float localZ,
            float peopleAmount,
            int shipNetworkId,
            int slotIndex)
        {
            _ = peopleAmount;
            float hullR = GetHullRadiusAlongLocalDir(extX, extZ, localX, localZ);
            float u = EscortSlotHash01(shipNetworkId, slotIndex * 31 + 7);
            int ring = math.max(0, slotIndex) / 8;
            float ringMul = 1f + ring * 0.18f;
            return hullR * math.lerp(EscortRingMinRadiusMul, EscortRingMaxRadiusMul, u) * ringMul;
        }

        /// <summary>
        /// True when this capsule has caught the ship (inside the outer hover ring).
        /// Uses ship proximity, not the exact hashed seat — orbit yaw moves seats
        /// faster than escorts can chase, which starved the ready-to-center call.
        /// Enroute chases farther than the ring still cannot become ready.
        /// </summary>
        public static bool IsEscortGatheredAtShip(
            float3 escortPos,
            float3 shipPos,
            quaternion shipRot,
            float extX,
            float extZ,
            int slotIndex,
            int slotCount,
            float peopleAmount,
            int shipNetworkId,
            float mapW,
            float mapH)
        {
            _ = shipRot;
            _ = slotIndex;
            _ = slotCount;
            _ = peopleAmount;
            _ = shipNetworkId;
            float outer = math.max(extX, extZ) * EscortRingMaxRadiusMul + EscortGatherSlack;
            return ToroidalMapEcs.ToroidalDistance(escortPos, shipPos, mapW, mapH) <= outer;
        }

        /// <summary>True when a ready capsule has reached the ship center and may launch.</summary>
        public static bool IsEscortReadyAtShipCenter(
            float3 escortPos,
            float3 shipPos,
            float hullRadius,
            float mapW,
            float mapH)
        {
            _ = hullRadius;
            return ToroidalMapEcs.ToroidalDistance(escortPos, shipPos, mapW, mapH) <= EscortReadyCenterSlack;
        }

        /// <summary>At ship center and nearly stopped — may launch toward the planet.</summary>
        public static bool IsEscortParkedAtShipCenter(
            float3 escortPos,
            float3 escortVel,
            float3 shipPos,
            float hullRadius,
            float mapW,
            float mapH)
        {
            if (!IsEscortReadyAtShipCenter(escortPos, shipPos, hullRadius, mapW, mapH))
                return false;
            escortVel.y = 0f;
            return math.lengthsq(escortVel) <= EscortReadyStopSpeed * EscortReadyStopSpeed;
        }

        /// <summary>
        /// First free seat in 0..<see cref="MaxEscortVisualSlots"/>. Bit <c>s</c> of
        /// <paramref name="usedMask"/> means that seat is taken.
        /// </summary>
        public static int AllocateEscortSeatId(ulong usedMask)
        {
            for (int s = 0; s < MaxEscortVisualSlots; s++)
            {
                if ((usedMask & (1UL << s)) == 0)
                    return s;
            }

            return 0;
        }

        /// <summary>
        /// Home pose in the <b>rear hemisphere</b> for a stable <paramref name="seatId"/>.
        /// Angle is hashed from the seat only — live count must not move other capsules.
        /// Client visuals and server follow / hit-scan must share this.
        /// </summary>
        public static float3 EvaluateEscortSlotPose(
            float3 shipPos,
            quaternion shipRot,
            float extX,
            float extZ,
            int seatId,
            float peopleAmount,
            int shipNetworkId,
            float mapW,
            float mapH,
            float3 formationHeading)
        {
            GetEscortFormationBasis(
                shipPos, shipRot, formationHeading, out shipPos, out float3 forward, out float3 right);
            seatId = math.max(0, seatId);

            // Golden-ratio wrap so 10 or 30 seats stay unique in the aft 180°.
            float wrapped = math.frac(seatId * 0.6180339887f + 0.5f);
            float uAng = EscortSlotHash01(shipNetworkId, seatId * 17 + 11);
            float aftAng = (wrapped - 0.5f) * math.PI + (uAng - 0.5f) * EscortAngleJitter;
            aftAng = math.clamp(aftAng, -0.5f * math.PI, 0.5f * math.PI);

            // aftAng 0 = dead astern (−forward). ±90° = beam, still not in front.
            float3 dir = math.cos(aftAng) * (-forward) + math.sin(aftAng) * right;
            float localX = math.sin(aftAng);
            float localZ = -math.cos(aftAng);
            float3 pos = shipPos + dir * GetEscortSlotRadius(
                extX, extZ, localX, localZ, peopleAmount, shipNetworkId, seatId);
            pos.y = 0f;
            if (ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                pos = ToroidalMapEcs.Wrap(pos, mapW, mapH);
            return pos;
        }

        /// <summary>
        /// Closed-form parked pose: aft seat + buzz in the lagged formation frame.
        /// Same heading drones use (<see cref="ResolveFormationForward"/>). No velocity
        /// offset — a ram impulse must not teleport the pack off the hull.
        /// Hits and meshes share this.
        /// </summary>
        public static float3 EvaluateEscortSwarmPose(
            float3 shipPos,
            quaternion shipRot,
            float extX,
            float extZ,
            int seatId,
            float peopleAmount,
            int shipNetworkId,
            double timeSeconds,
            float mapW,
            float mapH,
            float3 formationHeading)
        {
            float3 home = EvaluateEscortSlotPose(
                shipPos, shipRot, extX, extZ, seatId, peopleAmount, shipNetworkId,
                mapW, mapH, formationHeading);
            GetEscortFormationBasis(
                shipPos, shipRot, formationHeading, out _, out float3 forward, out float3 right);
            float phase = EscortSlotHash01(shipNetworkId, seatId * 19 + 3) * (math.PI * 2f);
            float t = (float)timeSeconds;
            float3 buzz = right * (math.sin(t * EscortBuzzSpeed + phase) * EscortBuzzAmplitude)
                         + (-forward) * (math.cos(t * EscortBuzzSpeed * 1.17f + phase * 1.3f)
                             * EscortBuzzAmplitude * 0.55f);
            float3 pos = home + buzz;
            pos.y = 0f;
            if (ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                pos = ToroidalMapEcs.Wrap(pos, mapW, mapH);
            return pos;
        }

        /// <summary>Cruise after size scale. Bigger troop packs move slower.</summary>
        public static float GetEscortCruise(float peopleAmount, float baseCruise)
        {
            return math.max(0.12f, baseCruise * EscortMassSpeedMul(peopleAmount));
        }

        /// <summary>
        /// Snap onto <paramref name="target"/> when close so idle escorts do not jitter.
        /// </summary>
        public static bool TrySettleEscort(
            ref float3 pos,
            ref float3 vel,
            float3 target,
            float mapW,
            float mapH)
        {
            pos.y = 0f;
            target.y = 0f;
            if (ToroidalMapEcs.ToroidalDistance(pos, target, mapW, mapH) > EscortSettleSnap)
                return false;
            pos = target;
            pos.y = 0f;
            vel = float3.zero;
            return true;
        }

        /// <summary>
        /// Close on <paramref name="target"/> in the ship's frame. Caller already applied
        /// hull carry — this only slides the remaining offset so orbit yaw cannot starve
        /// a world-space chase.
        /// </summary>
        public static void IntegrateEscortFollow(
            ref float3 pos,
            ref float3 vel,
            ref bool riding,
            float3 target,
            float3 carryDelta,
            float peopleAmount,
            float dt,
            float mapW,
            float mapH,
            bool readyToCenter)
        {
            riding = false;
            pos.y = 0f;
            target.y = 0f;
            carryDelta.y = 0f;
            pos += carryDelta;
            if (ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                pos = ToroidalMapEcs.Wrap(pos, mapW, mapH);

            float snap = readyToCenter ? EscortReadyCenterSlack : EscortSeatAttachSlack;
            float dist = ToroidalMapEcs.ToroidalDistance(pos, target, mapW, mapH);
            if (dist <= snap)
            {
                pos = target;
                pos.y = 0f;
                vel = float3.zero;
                riding = true;
                return;
            }

            float3 off = ToroidalMapEcs.ShortestOffsetXZ(pos, target, mapW, mapH);
            float len = math.length(off);
            float cruise = GetEscortFollowCruise(peopleAmount);
            float cruiseStep = cruise * math.max(dt, 1e-4f);
            float catchStep = len * math.saturate(dt * 5f);
            float step = math.min(len, math.max(cruiseStep, catchStep));
            pos += off * (step / math.max(len, 1e-5f));
            pos.y = 0f;
            if (ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                pos = ToroidalMapEcs.Wrap(pos, mapW, mapH);
            vel = off * (step / (len * math.max(dt, 1e-4f)));

            dist = ToroidalMapEcs.ToroidalDistance(pos, target, mapW, mapH);
            if (dist <= snap)
            {
                pos = target;
                pos.y = 0f;
                vel = float3.zero;
                riding = true;
            }
        }

        /// <summary>
        /// Lag the shared drone/troop formation heading toward the ship nose.
        /// Yaw only — a collision that reverses linear velocity must not swing the pack.
        /// Same function on server and predicted client so hits match meshes.
        /// </summary>
        public static float3 StepEscortFormationHeading(
            float3 current,
            quaternion shipRot,
            float dt)
        {
            float3 nose = GetEscortNose(shipRot);
            current.y = 0f;
            if (math.lengthsq(current) < 0.25f)
                return nose;

            float tau = math.max(0.05f, EscortHeadingLagTau);
            float alpha = 1f - math.exp(-math.max(0f, dt) / tau);
            return PlanarSlerpDir(current, nose, alpha);
        }

        /// <summary>
        /// Lag the shared drone/troop formation center toward the hull.
        /// Position only — velocity is not an input, so a ram cannot fling the pack.
        /// Map size comes from <c>MapStateSingleton</c> (0 when unset — euclidean, no invented period).
        /// Same function on server and predicted client so hits match meshes.
        /// Caller snaps an unseeded center onto the hull before the first step.
        /// </summary>
        public static float3 StepEscortFormationOrigin(
            float3 current,
            float3 shipPos,
            float mapW,
            float mapH,
            float dt)
        {
            shipPos.y = 0f;
            current.y = 0f;
            bool validMap = ToroidalMapEcs.IsValidMapSize(mapW, mapH);
            if (validMap)
                shipPos = ToroidalMapEcs.Wrap(shipPos, mapW, mapH);

            float3 toShip = PlanarOffset(current, shipPos, mapW, mapH);
            float snap = math.max(EscortPositionLagMax + 1f, EscortPositionLagSnap);
            if (math.lengthsq(toShip) > snap * snap)
                return shipPos;

            float tau = math.max(0.05f, EscortPositionLagTau);
            float alpha = 1f - math.exp(-math.max(0f, dt) / tau);
            float3 next = current + toShip * alpha;
            next.y = 0f;

            float3 trail = PlanarOffset(shipPos, next, mapW, mapH);
            float trailLenSq = math.lengthsq(trail);
            float max = math.max(0.05f, EscortPositionLagMax);
            if (trailLenSq > max * max)
            {
                next = shipPos + trail * (max / math.sqrt(trailLenSq));
                next.y = 0f;
            }

            if (validMap)
                next = ToroidalMapEcs.Wrap(next, mapW, mapH);
            return next;
        }

        /// <summary>
        /// Planar point parked troops and equipment drones orbit.
        /// Unseeded (<paramref name="centerSeeded"/> = 0) uses the hull so a fresh ship
        /// does not ease in from the world origin. A seeded center that has jumped
        /// farther than <see cref="EscortPositionLagSnap"/> also falls back to the hull.
        /// </summary>
        public static float3 ResolveFormationCenter(
            float3 shipPos,
            float3 formationOrigin,
            byte centerSeeded,
            float mapW,
            float mapH)
        {
            shipPos.y = 0f;
            if (centerSeeded == 0)
                return shipPos;

            formationOrigin.y = 0f;
            float3 lag = PlanarOffset(shipPos, formationOrigin, mapW, mapH);
            float snap = math.max(EscortPositionLagMax + 1f, EscortPositionLagSnap);
            if (math.lengthsq(lag) > snap * snap)
                return shipPos;

            float3 center = shipPos + lag;
            center.y = 0f;
            if (ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                center = ToroidalMapEcs.Wrap(center, mapW, mapH);
            return center;
        }

        /// <summary>
        /// Shift a presentation hull by the sim formation lag.
        /// <paramref name="presentationPos"/> may be the smoothed display pose; the lag is the
        /// toroidal gap between the sim hull and <see cref="ResolveFormationCenter"/>.
        /// Y is left on the presentation pose.
        /// </summary>
        public static float3 ApplyFormationLag(
            float3 presentationPos,
            float3 simPos,
            float3 formationOrigin,
            byte centerSeeded,
            float mapW,
            float mapH)
        {
            float3 center = ResolveFormationCenter(simPos, formationOrigin, centerSeeded, mapW, mapH);
            float3 lag = PlanarOffset(simPos, center, mapW, mapH);
            return new float3(presentationPos.x + lag.x, presentationPos.y, presentationPos.z + lag.z);
        }

        /// <summary>
        /// Center and heading for troop meshes on the locally predicted hull.
        /// Prediction steps the ghost origin on the same tick as that hull, so
        /// <see cref="ApplyFormationLag"/> is the trail. Pass <paramref name="ownerPredicted"/>
        /// false only as a fallback: remote packs must not read the ghost origin
        /// (snapshot interpolation against the remote motor shuttles them). Their
        /// trail is stepped from the presentation pose instead.
        /// </summary>
        public static void ResolveVisualFormation(
            bool ownerPredicted,
            float3 presentationPos,
            float3 simPos,
            float3 formationOrigin,
            byte centerSeeded,
            float3 formationHeading,
            float mapW,
            float mapH,
            out float3 center,
            out float3 heading)
        {
            presentationPos.y = 0f;
            if (!ownerPredicted)
            {
                center = presentationPos;
                heading = float3.zero;
                return;
            }

            center = ApplyFormationLag(
                presentationPos, simPos, formationOrigin, centerSeeded, mapW, mapH);
            heading = formationHeading;
        }

        /// <summary>
        /// Shortest planar offset from <paramref name="from"/> toward <paramref name="to"/>.
        /// Euclidean when map size is unset — never invent a period.
        /// </summary>
        static float3 PlanarOffset(float3 from, float3 to, float mapW, float mapH)
        {
            if (ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                return ToroidalMapEcs.ShortestOffsetXZ(from, to, mapW, mapH);
            return new float3(to.x - from.x, 0f, to.z - from.z);
        }

        /// <summary>
        /// Planar forward for parked troops and equipment drones.
        /// Lagged <paramref name="formationHeading"/> when seeded, otherwise the ship nose.
        /// </summary>
        public static float3 ResolveFormationForward(quaternion shipRot, float3 formationHeading)
        {
            return TryGetEscortFormationHeading(formationHeading, out float3 lagged)
                ? lagged
                : GetEscortNose(shipRot);
        }

        /// <summary>True when the ghosted heading is long enough to replace ship nose.</summary>
        public static bool TryGetEscortFormationHeading(float3 formationHeading, out float3 forward)
        {
            formationHeading.y = 0f;
            if (math.lengthsq(formationHeading) < 0.25f)
            {
                forward = default;
                return false;
            }

            forward = math.normalize(formationHeading);
            return true;
        }

        static float3 GetEscortNose(quaternion shipRot)
        {
            float3 forward = math.mul(shipRot, new float3(0f, 0f, 1f));
            forward.y = 0f;
            if (math.lengthsq(forward) < 1e-4f)
                return new float3(0f, 0f, 1f);
            return math.normalize(forward);
        }

        static float3 PlanarSlerpDir(float3 from, float3 to, float t)
        {
            from.y = 0f;
            to.y = 0f;
            float fromLenSq = math.lengthsq(from);
            float toLenSq = math.lengthsq(to);
            if (fromLenSq < 1e-8f)
                return toLenSq < 1e-8f ? new float3(0f, 0f, 1f) : math.normalize(to);
            if (toLenSq < 1e-8f)
                return math.normalize(from);

            from = math.normalize(from);
            to = math.normalize(to);
            t = math.saturate(t);
            float fromYaw = math.atan2(from.x, from.z);
            float toYaw = math.atan2(to.x, to.z);
            float delta = math.atan2(math.sin(toYaw - fromYaw), math.cos(toYaw - fromYaw));
            float yaw = fromYaw + delta * t;
            return new float3(math.sin(yaw), 0f, math.cos(yaw));
        }

        static void GetEscortFormationBasis(
            float3 shipPos,
            quaternion shipRot,
            float3 formationHeading,
            out float3 planarPos,
            out float3 forward,
            out float3 right)
        {
            planarPos = shipPos;
            planarPos.y = 0f;
            forward = ResolveFormationForward(shipRot, formationHeading);
            right = new float3(-forward.z, 0f, forward.x);
            if (math.lengthsq(right) < 1e-4f)
                right = new float3(1f, 0f, 0f);
            else
                right = math.normalize(right);
        }

        /// <summary>
        /// True when this hop has left a ship and is still flying toward a planet.
        /// Seated escorts and planet→ship loads are not turret locks. A recalled unload
        /// (<paramref name="returning"/> = 1) is going back to the ship, so it is not either.
        /// </summary>
        public static bool IsPlanetBoundLanding(byte isLoad, byte returning)
        {
            return isLoad == 0 && returning == 0;
        }

        /// <summary>World hit-sphere radius for a packed escort amount (matches visual scale).</summary>
        public static float GetEscortHitRadius(float peopleAmount)
        {
            float scale = EscortPrefabBaseUniform * GetVisualScaleMultiplier(peopleAmount);
            return GetBulletHitRadius(scale);
        }

        /// <summary>
        /// Multiplier on the prefab's authored localScale from carried people amount.
        /// Dispatch packs each batch into one sphere. Load Amount =
        /// <c>shipLevel × planetLevel</c>. Unload Amount is the parked escort's own
        /// people count — the seat flies down intact instead of being cut into a
        /// smaller landing piece. Higher Amount → larger visual (e.g. +1 ≈ 0.9×,
        /// +18 ≈ 1.7×, +36 ≈ 2.7× on the prefab's 0.25 base scale).
        /// </summary>
        public static float GetVisualScaleMultiplier(float peopleAmount)
        {
            float clamped = math.clamp(math.max(0.001f, peopleAmount), PeopleAmountScaleMin, PeopleAmountScaleMax);
            float normalized = math.unlerp(PeopleAmountScaleMin, PeopleAmountScaleMax, clamped);
            return math.lerp(VisualScaleMinMultiplier, VisualScaleMaxMultiplier, normalized);
        }

        public static float ComputeMaxHealth(float peopleAmount)
        {
            float amount = math.max(0.001f, peopleAmount);
            return math.max(HealthPerPeopleAmount, amount * HealthPerPeopleAmount);
        }

        /// <summary>
        /// Quiet-period clock for one sphere. Server-only — not a ghost field.
        /// </summary>
        public struct TroopHealthRegenClock
        {
            public double LastDamageTime;
            public float HealthAtLastPass;
            public byte HasSample;
        }

        /// <summary>
        /// Integer HP gained this tick at <see cref="OrbitHealthRegenFractionPerSecond"/>
        /// of <paramref name="maxHp"/>, and at least 1 HP/s so a one-person sphere still moves.
        /// Clock edges (not a stored fraction) so a quiet period does not dump a catch-up burst.
        /// </summary>
        public static int OrbitRegenHpThisTick(double now, float dt, float maxHp)
        {
            if (dt <= 0f || maxHp <= 1f)
                return 0;

            double perSecond = math.max(1d, (double)maxHp * OrbitHealthRegenFractionPerSecond);
            double prev = math.max(0d, now - dt);
            long stepsNow = (long)math.floor(now * perSecond);
            long stepsPrev = (long)math.floor(prev * perSecond);
            long gained = stepsNow - stepsPrev;
            if (gained <= 0)
                return 0;

            int cap = (int)math.ceil(maxHp);
            return gained > cap ? cap : (int)gained;
        }

        /// <summary>
        /// One regen step. A drop versus the previous sample restarts the quiet period.
        /// The first sample of an already-hurt sphere does too, so a hit we have not
        /// seen yet cannot heal on the tick we notice it. <paramref name="inHealingOrbit"/>
        /// false still updates the clock — damage outside the ring counts. The caller
        /// decides which rings heal: any ring for a seat riding a ship, the team's own
        /// rings for a sphere in flight.
        /// </summary>
        public static float StepOrbitRegen(
            float health,
            float maxHealth,
            bool inHealingOrbit,
            double now,
            float dt,
            ref TroopHealthRegenClock clock)
        {
            float maxHp = math.max(1f, maxHealth);
            bool fell = clock.HasSample != 0 && health < clock.HealthAtLastPass - 0.01f;
            bool firstHurt = clock.HasSample == 0 && health < maxHp - 0.01f;
            if (fell || firstHurt)
                clock.LastDamageTime = now;

            bool quietOver = now >= clock.LastDamageTime + OrbitHealthRegenDelaySeconds;
            if (inHealingOrbit && quietOver && health < maxHp - 0.01f && health > 0.01f)
            {
                int steps = OrbitRegenHpThisTick(now, dt, maxHp);
                if (steps > 0)
                    health = math.min(maxHp, health + steps);
            }

            clock.HealthAtLastPass = health;
            clock.HasSample = 1;
            return health;
        }

        /// <summary>
        /// True when <paramref name="position"/> is inside the orbit annulus of a planet
        /// owned by <paramref name="team"/>. Neutral and enemy rings are not friendly.
        /// Distance is toroidal. <paramref name="mapW"/> and <paramref name="mapH"/> come
        /// from <c>MapStateSingleton</c> — an unset size is never a hit.
        /// </summary>
        public static bool IsInFriendlyOrbitRing(
            float3 position,
            TeamId team,
            float3 planetPosition,
            float planetScale,
            int planetLevel,
            TeamId planetOwnership,
            float mapW,
            float mapH)
        {
            if (team == TeamId.None || planetOwnership != team)
                return false;
            if (!ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                return false;

            float planetSize = math.max(0.5f, planetScale);
            PlanetOrbitMath.GetRingRadiiWorld(planetSize, planetLevel, out float inner, out float outer, out _);
            float dist = ToroidalMapEcs.ToroidalDistance(position, planetPosition, mapW, mapH);
            return PlanetOrbitMath.IsInOrbitRing(dist, inner, outer);
        }

        public static float GetBulletHitRadius(float transformScale)
        {
            return math.max(TransportRadius, math.max(0.001f, transformScale));
        }

        public static float3 GetPlanetSurfaceToward(float3 planetCenter, float planetSize, float3 fromWorldPos, float mapW, float mapH)
        {
            // --- Compute value ---
            float3 fromPos = fromWorldPos;
            fromPos.y = 0f;
            float3 toCore = ToroidalMapEcs.ToroidalDirection(fromPos, planetCenter, mapW, mapH);
            float surfaceWorld = math.max(0.25f, planetSize) * 0.5f;
            float3 surface = planetCenter - toCore * surfaceWorld;
            surface.y = 0f;
            return surface;
        }

        public static float3 GetPlanetSurfaceSpawnToward(float3 planetCenter, float planetSize, float3 towardWorldPos, float mapW, float mapH)
        {
            // --- Compute value ---
            float3 surface = GetPlanetSurfaceToward(planetCenter, planetSize, towardWorldPos, mapW, mapH);
            float3 outward = ToroidalMapEcs.ToroidalDirection(planetCenter, surface, mapW, mapH);
            float nudge = math.max(SurfaceSpawnOutwardNudge, planetSize * 0.045f);
            surface += outward * nudge;
            surface.y = 0f;
            return surface;
        }

        public static float3 GetShipMagnetTarget(float3 shipCenter, float shipRadius, float3 fromWorldPos, float mapW, float mapH)
        {
            // --- Compute value ---
            float3 fromPos = fromWorldPos;
            fromPos.y = 0f;
            float3 toCenter = ToroidalMapEcs.ToroidalDirection(fromPos, shipCenter, mapW, mapH);
            float hullRadius = math.max(0.2f, shipRadius);
            float inset = math.clamp(hullRadius * ShipHullMagnetInset, 0.05f, 0.45f);
            float3 hullPoint = shipCenter - toCenter * math.max(0.2f, hullRadius - inset);
            hullPoint.y = 0f;
            return hullPoint;
        }

        /// <summary>
        /// World hull radius from ECS <c>LocalTransform.Scale</c> — matches ship presentation size.
        /// [TITAN-ORBIT] Do not use Scale raw as radius (that spawned unloads ~1 unit out and looked
        /// like they left from the nose when the ship faced the planet).
        /// </summary>
        public static float GetShipHullRadius(float shipTransformScale) =>
            BodyCollisionMath.GetShipHullRadiusWorld(shipTransformScale);

        /// <summary>
        /// Unload spawn on the planet-facing flank of the ship (toroidal), independent of ship yaw.
        /// </summary>
        /// <param name="shipCenter">Ship logical position.</param>
        /// <param name="shipRadius">World hull radius from <see cref="GetShipHullRadius"/>.</param>
        /// <param name="planetCenter">Planet center — direction ship→planet defines the flank.</param>
        public static float3 GetShipUnloadSpawnToward(
            float3 shipCenter,
            float shipRadius,
            float3 planetCenter,
            float mapW,
            float mapH)
        {
            // --- Planet-facing flank (ignore ship rotation / nose) ---
            // [TITAN-ORBIT] ToroidalDirection(ship, planet) is always the side closest to the planet.
            float3 towardPlanet = ToroidalMapEcs.ToroidalDirection(shipCenter, planetCenter, mapW, mapH);
            float hullRadius = math.max(BodyCollisionMath.MinShipHullRadiusWorld, shipRadius);
            // Clear the visual hull so the float reads as leaving the planetward side, not the cockpit.
            float nudge = math.max(0.2f, hullRadius * 0.55f);
            float3 spawn = shipCenter + towardPlanet * (hullRadius + nudge);
            spawn.y = 0f;
            return spawn;
        }

        public static bool CanDeliverLoadToShip(float3 projectilePos, float3 shipCenter, float shipRadius, float mapW, float mapH)
        {
            // --- CanDeliverLoadToShip ---
            float3 hullPoint = GetShipMagnetTarget(shipCenter, shipRadius, projectilePos, mapW, mapH);
            float collectDist = math.max(ShipLoadCollectMinDistance, TransportRadius + ShipLoadCollectPadding);
            return ToroidalMapEcs.ToroidalDistance(projectilePos, hullPoint, mapW, mapH) <= collectDist;
        }

        public static bool HasBriefTravelBeforeLoad(float3 projectilePos, float3 spawnPosition, float elapsed, float mapW, float mapH)
        {
            // --- HasBriefTravelBeforeLoad ---
            if (elapsed < LoadDeliveryMinSeconds)
                return false;
            return ToroidalMapEcs.ToroidalDistance(projectilePos, spawnPosition, mapW, mapH) >= LoadDeliveryMinSpawnDistance;
        }

        public static bool CanCompleteUnloadDelivery(float3 projectilePos, float3 spawnPosition, float3 planetCenter, float planetSize, float elapsed, float mapW, float mapH)
        {
            // --- CanCompleteUnloadDelivery ---
            // [TITAN-ORBIT] Brief min-time + min-travel so a brand-new spawn on the surface is not
            // consumed on the same tick; once those clear, surface reach finishes the hop.
            if (elapsed < UnloadDeliveryMinSeconds)
                return false;
            if (ToroidalMapEcs.ToroidalDistance(projectilePos, spawnPosition, mapW, mapH) < UnloadDeliveryMinTravelDistance)
                return false;
            float surfaceReach = math.max(0.85f, planetSize * 0.12f);
            float3 surface = GetPlanetSurfaceToward(planetCenter, planetSize, projectilePos, mapW, mapH);
            return ToroidalMapEcs.ToroidalDistance(projectilePos, surface, mapW, mapH) <= surfaceReach;
        }

        /// <summary>
        /// Escort unload consume. Capsules launch from beside the ship in the orbit ring —
        /// the generic surface-reach gate would fire while they are still next to the hull.
        /// They must cover most of the launch-to-surface gap and actually reach the planet.
        /// </summary>
        public static bool CanCompleteEscortUnload(
            float3 projectilePos,
            float3 spawnPosition,
            float3 planetCenter,
            float planetSize,
            float elapsed,
            float mapW,
            float mapH)
        {
            if (elapsed < EscortUnloadMinSeconds)
                return false;

            float3 surface = GetPlanetSurfaceToward(planetCenter, planetSize, projectilePos, mapW, mapH);
            float distNow = ToroidalMapEcs.ToroidalDistance(projectilePos, surface, mapW, mapH);
            float distAtSpawn = ToroidalMapEcs.ToroidalDistance(spawnPosition, surface, mapW, mapH);
            if (distAtSpawn > 1.25f && distNow > distAtSpawn * (1f - EscortUnloadCoverFraction))
                return false;

            float surfaceReach = math.max(0.4f, planetSize * 0.05f);
            return distNow <= surfaceReach;
        }

        /// <summary>
        /// Whether a load transport that turned around (ship left orbit / became ineligible) has
        /// reached the source planet surface and should refund population.
        /// <para>
        /// [TITAN-ORBIT] Uses surface reach + a short min elapsed only. Do <b>not</b> wait the full
        /// <see cref="EffectiveVisualTravelSeconds"/> hop (~6.25s), and do <b>not</b> require a large
        /// distance-from-spawn. Load spheres spawn on the surface; when they return along that same
        /// radial, spawn distance shrinks again while they are on the surface — a 0.75 world-unit
        /// spawn gate fought surface consume and left spheres bouncing near the planet for a long
        /// time (or until an intermittent geometry sweet spot).
        /// </para>
        /// </summary>
        public static bool CanCompleteReturnToSourcePlanet(
            float3 projectilePos,
            float3 spawnPosition,
            float3 planetCenter,
            float planetSize,
            float elapsed,
            float mapW,
            float mapH)
        {
            // --- Return-to-planet consume (ship left ring mid-load) ---
            // spawnPosition is unused for distance gating (spawn is on the surface — see summary).
            _ = spawnPosition;

            // Short min-time only: avoids same-tick refund if the ship leaves on the spawn frame.
            // Unload's min-travel-from-spawn does not apply here — that gate fights surface arrival.
            if (elapsed < UnloadDeliveryMinSeconds)
                return false;

            float surfaceReach = math.max(0.85f, planetSize * 0.12f);
            float3 surface = GetPlanetSurfaceToward(planetCenter, planetSize, projectilePos, mapW, mapH);
            return ToroidalMapEcs.ToroidalDistance(projectilePos, surface, mapW, mapH) <= surfaceReach;
        }
    }
}
