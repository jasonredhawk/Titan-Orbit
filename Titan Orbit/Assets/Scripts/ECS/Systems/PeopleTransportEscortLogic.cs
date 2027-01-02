using TitanOrbit.Core;
using TitanOrbit.Entities;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server bookkeeping for troop escort drones. Parked seats are a cheap skin on the
    /// ship ghost (<see cref="PeopleEscortVitalElement"/> + the same slot pose drones use).
    /// Load hops join that slot when the batch opens a new escort. A batch that only
    /// tops up cargo homes on the capsule that grows. Either way the seat is chosen once,
    /// at launch, and never changes in flight. Unload hops leave a slot
    /// toward the planet at <see cref="PeopleTransportMath.LoadUnloadSpeedMultiplier"/> of
    /// drone formation speed, and a capture coasts them back.
    /// </summary>
    public static class PeopleTransportEscortLogic
    {
        /// <summary>
        /// NetworkTime seconds when valid, else world elapsed. Hop pose and buzz share this
        /// clock with <c>DroneSwarmSimTime</c> so client meshes match server hit spheres.
        /// </summary>
        public static float ReadHopClockSeconds(float elapsedTime, in NetworkTime networkTime, int simulationHz)
        {
            if (networkTime.ServerTick.IsValid)
            {
                int hz = simulationHz > 0 ? simulationHz : PlanetGemMoonOrbitClock.FallbackSimulationHz;
                return (float)PlanetGemMoonOrbitClock.ToElapsedSeconds(networkTime, hz, includeTickFraction: false);
            }

            return elapsedTime;
        }

        /// <summary>Pack size for escort orbs: last load combine, else ship level.</summary>
        public static int ResolveChunk(int shipLevel, int lastLoadCombineMax)
        {
            if (lastLoadCombineMax > 0)
                return lastLoadCombineMax;
            return math.max(1, shipLevel);
        }

        /// <summary>
        /// Hull points in the form <see cref="PeopleEscortVitalElement.Health"/> stores.
        /// A living seat keeps at least 1 so rounding cannot empty it.
        /// </summary>
        public static ushort PackSeatHealth(float health) =>
            (ushort)math.clamp((int)math.round(health), 1, ushort.MaxValue);

        /// <summary>
        /// Rebuild parked seats so they pack <paramref name="cargoPeople"/>. In-flight
        /// reservations (load hops still flying) are kept. Health ratio is preserved
        /// when a seat's amount changes.
        /// </summary>
        public static void SyncParkedEscorts(
            EntityManager em,
            Entity ship,
            int cargoPeople,
            int chunk,
            int shipNetworkId)
        {
            if (!em.HasBuffer<PeopleEscortVitalElement>(ship))
                return;

            var buf = em.GetBuffer<PeopleEscortVitalElement>(ship);
            cargoPeople = math.max(0, cargoPeople);
            chunk = math.max(1, chunk);

            ulong usedMask = 0;
            int inFlightCount = 0;
            int parkedCount = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                var v = buf[i];
                usedMask |= 1UL << (v.SeatId & 15);
                if (v.InFlight != 0)
                    inFlightCount++;
                else
                    parkedCount++;
            }

            int want = PeopleTransportMath.GetEscortSlotCount(cargoPeople, chunk);
            while (parkedCount > want)
            {
                for (int i = buf.Length - 1; i >= 0; i--)
                {
                    if (buf[i].InFlight != 0)
                        continue;
                    usedMask &= ~(1UL << (buf[i].SeatId & 15));
                    buf.RemoveAt(i);
                    parkedCount--;
                    break;
                }
            }

            for (int slot = 0; slot < want; slot++)
            {
                int amount = PeopleTransportMath.GetEscortSlotAmount(cargoPeople, chunk, slot);
                int parkedIndex = FindNthParked(buf, slot);
                if (parkedIndex >= 0)
                {
                    var v = buf[parkedIndex];
                    float oldAmt = math.max(1f, v.Amount);
                    float ratio = v.Health / math.max(1f, PeopleTransportMath.ComputeMaxHealth(oldAmt));
                    v.Amount = (byte)math.clamp(amount, 1, 255);
                    float newMax = PeopleTransportMath.ComputeMaxHealth(v.Amount);
                    v.Health = PackSeatHealth(newMax * math.saturate(ratio));
                    buf[parkedIndex] = v;
                    continue;
                }

                // Every seat is parked or promised to a sphere still in the air. The
                // landing that frees its promise fills this slot; a 13th entry would
                // have to double up on a seat that is already taken.
                if (buf.Length >= PeopleTransportMath.MaxEscortVisualSlots)
                    break;

                byte seat = (byte)PeopleTransportMath.AllocateEscortSeatId(usedMask);
                usedMask |= 1UL << (seat & 15);
                float hp = PeopleTransportMath.ComputeMaxHealth(amount);
                buf.Add(new PeopleEscortVitalElement
                {
                    SeatId = seat,
                    Amount = (byte)math.clamp(amount, 1, 255),
                    Health = PackSeatHealth(hp),
                    InFlight = 0,
                });
                parkedCount++;
            }

            _ = inFlightCount;
            _ = shipNetworkId;
        }

        /// <summary>
        /// Pick the one escort seat a planet→ship hop flies to. Called once, at launch.
        /// The sphere keeps this seat until it lands, so every later landing, and every
        /// turn of the ship, leaves its path alone.
        /// <paramref name="peopleBefore"/> is crew already committed ahead of this
        /// sphere (aboard plus earlier inbound), so the choice already counts the
        /// spheres in front of it.
        /// <list type="bullet">
        /// <item>A batch that needs another capsule reserves its own seat and parks there.</item>
        /// <item>A batch that only tops one up flies to that capsule, parked or still inbound.</item>
        /// <item>Past 12 capsules the extra people spread over all of them, so it takes
        /// the seat nearest the planet.</item>
        /// </list>
        /// </summary>
        public static void ResolveLoadHomeSeat(
            EntityManager em,
            Entity ship,
            int peopleBefore,
            int incomingAmount,
            int chunk,
            in LocalTransform shipTransform,
            int shipNetworkId,
            float3 planetPos,
            double timeSeconds,
            float mapW,
            float mapH,
            out byte seatId,
            out bool ownsSeat)
        {
            seatId = 0;
            ownsSeat = false;
            incomingAmount = math.max(1, incomingAmount);
            chunk = math.max(1, chunk);
            int before = math.max(0, peopleBefore);
            int after = before + incomingAmount;

            bool opensSlot = PeopleTransportMath.GetEscortSlotCount(after, chunk) >
                             PeopleTransportMath.GetEscortSlotCount(before, chunk);
            if (opensSlot && TryReserveLoadSeat(em, ship, incomingAmount, out seatId))
            {
                ownsSeat = true;
                return;
            }

            if (IsEscortOverflow(after, chunk) &&
                TryPickClosestSeat(
                    em, ship, shipTransform, shipNetworkId, planetPos,
                    timeSeconds, mapW, mapH, out seatId))
                return;

            if (TryPickGrowingSeat(em, ship, before, after, chunk, out seatId))
                return;

            // Packing did not flag a gain. Take a free seat, and if there is none
            // join the first capsule instead of an empty seat hash.
            if (TryReserveLoadSeat(em, ship, incomingAmount, out seatId))
            {
                ownsSeat = true;
                return;
            }

            if (em.HasBuffer<PeopleEscortVitalElement>(ship))
            {
                var buf = em.GetBuffer<PeopleEscortVitalElement>(ship);
                if (buf.Length > 0)
                    seatId = buf[0].SeatId;
            }
        }

        /// <summary>
        /// Capsule whose packed troop count grows the most from
        /// <paramref name="peopleBefore"/> to <paramref name="peopleAfter"/>.
        /// Seats still in the air count too: those spheres left earlier and are part
        /// of <paramref name="peopleBefore"/>. False when no seat on the ship grows.
        /// Ties keep the earliest seat, matching how leftover people are spread.
        /// </summary>
        static bool TryPickGrowingSeat(
            EntityManager em,
            Entity ship,
            int peopleBefore,
            int peopleAfter,
            int chunk,
            out byte seatId)
        {
            seatId = 0;
            if (!em.HasBuffer<PeopleEscortVitalElement>(ship))
                return false;

            var buf = em.GetBuffer<PeopleEscortVitalElement>(ship);
            int bestGain = 0;
            int limit = math.min(buf.Length, PeopleTransportMath.MaxEscortVisualSlots);
            for (int slot = 0; slot < limit; slot++)
            {
                int beforeAmt = PeopleTransportMath.GetEscortSlotAmount(peopleBefore, chunk, slot);
                int afterAmt = PeopleTransportMath.GetEscortSlotAmount(peopleAfter, chunk, slot);
                int gain = afterAmt - beforeAmt;
                if (gain <= bestGain)
                    continue;
                bestGain = gain;
                seatId = buf[slot].SeatId;
            }

            return bestGain > 0;
        }

        /// <summary>
        /// True when this many people need more than 12 escort slots, so leftovers
        /// are spread across the existing seats instead of opening another one.
        /// </summary>
        static bool IsEscortOverflow(int people, int chunk)
        {
            if (people <= 0)
                return false;
            int raw = (people + chunk - 1) / chunk;
            return raw > PeopleTransportMath.MaxEscortVisualSlots;
        }

        /// <summary>
        /// Escort seat whose world pose is nearest <paramref name="approachPos"/> right now.
        /// </summary>
        static bool TryPickClosestSeat(
            EntityManager em,
            Entity ship,
            in LocalTransform shipTransform,
            int shipNetworkId,
            float3 approachPos,
            double timeSeconds,
            float mapW,
            float mapH,
            out byte seatId)
        {
            seatId = 0;
            if (!em.HasBuffer<PeopleEscortVitalElement>(ship))
                return false;

            var buf = em.GetBuffer<PeopleEscortVitalElement>(ship);
            approachPos.y = 0f;
            float bestDist = float.MaxValue;
            bool found = false;
            for (int i = 0; i < buf.Length; i++)
            {
                var vital = buf[i];
                if (!TryEvaluateTroopSlot(
                        em, ship, shipTransform, shipNetworkId, vital.SeatId, vital.Amount,
                        timeSeconds, mapW, mapH, out float3 pose))
                    return false;

                float dist = ToroidalMapEcs.ToroidalDistance(pose, approachPos, mapW, mapH);
                if (dist >= bestDist)
                    continue;
                bestDist = dist;
                seatId = vital.SeatId;
                found = true;
            }

            return found;
        }

        /// <summary>Reserve a seat for a planet→ship hop. False when the 12-seat cap is full.</summary>
        public static bool TryReserveLoadSeat(EntityManager em, Entity ship, int amount, out byte seatId)
        {
            seatId = 0;
            if (!em.HasBuffer<PeopleEscortVitalElement>(ship) || amount <= 0)
                return false;

            var buf = em.GetBuffer<PeopleEscortVitalElement>(ship);
            if (buf.Length >= PeopleTransportMath.MaxEscortVisualSlots)
                return false;
            ulong used = 0;
            for (int i = 0; i < buf.Length; i++)
                used |= 1UL << (buf[i].SeatId & 15);

            seatId = (byte)PeopleTransportMath.AllocateEscortSeatId(used);
            float hp = PeopleTransportMath.ComputeMaxHealth(amount);
            buf.Add(new PeopleEscortVitalElement
            {
                SeatId = seatId,
                Amount = (byte)math.clamp(amount, 1, 255),
                Health = PackSeatHealth(hp),
                InFlight = 1,
            });
            return true;
        }

        /// <summary>
        /// Load hop arrived, so its seat parks around the hull. When the sphere that
        /// reserved this seat was shot down on the way, the one that followed it opens the
        /// seat here. The orb then shows up where the sphere landed, not on another seat.
        /// </summary>
        /// <param name="cargoPeople">Crew aboard with this landing already counted.</param>
        public static void ParkLoadSeat(
            EntityManager em,
            Entity ship,
            byte seatId,
            int amount,
            int cargoPeople,
            int chunk)
        {
            if (!em.HasBuffer<PeopleEscortVitalElement>(ship))
                return;

            var buf = em.GetBuffer<PeopleEscortVitalElement>(ship);
            int parked = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                var v = buf[i];
                if (v.SeatId == seatId)
                {
                    v.InFlight = 0;
                    buf[i] = v;
                    return;
                }

                if (v.InFlight == 0)
                    parked++;
            }

            if (amount <= 0 ||
                buf.Length >= PeopleTransportMath.MaxEscortVisualSlots ||
                parked >= PeopleTransportMath.GetEscortSlotCount(cargoPeople, chunk))
                return;

            buf.Add(new PeopleEscortVitalElement
            {
                SeatId = seatId,
                Amount = (byte)math.clamp(amount, 1, 255),
                Health = PackSeatHealth(PeopleTransportMath.ComputeMaxHealth(amount)),
                InFlight = 0,
            });
        }

        /// <summary>
        /// Free the seat a load reserved (shot down or refunded). A seat that is already
        /// parked stays: a sphere topping it up can land before the one that reserved it.
        /// </summary>
        public static void ReleaseReservedSeat(EntityManager em, Entity ship, byte seatId)
        {
            if (!em.HasBuffer<PeopleEscortVitalElement>(ship))
                return;

            var buf = em.GetBuffer<PeopleEscortVitalElement>(ship);
            for (int i = 0; i < buf.Length; i++)
            {
                if (buf[i].SeatId != seatId || buf[i].InFlight == 0)
                    continue;
                buf.RemoveAt(i);
                return;
            }
        }

        /// <summary>
        /// Peel one parked seat for a ship→planet hop. Returns false when no parked orb is ready.
        /// </summary>
        public static bool TryPeelParkedSeat(
            EntityManager em,
            Entity ship,
            out byte seatId,
            out int amount,
            out float health)
        {
            seatId = 0;
            amount = 0;
            health = 0f;
            if (!em.HasBuffer<PeopleEscortVitalElement>(ship))
                return false;

            var buf = em.GetBuffer<PeopleEscortVitalElement>(ship);
            int best = -1;
            for (int i = 0; i < buf.Length; i++)
            {
                if (buf[i].InFlight != 0 || buf[i].Amount <= 0)
                    continue;
                best = i;
                break;
            }

            if (best < 0)
                return false;

            var v = buf[best];
            seatId = v.SeatId;
            amount = v.Amount;
            health = v.Health;
            buf.RemoveAt(best);
            return amount > 0;
        }

        /// <summary>
        /// Damage a parked escort. Returns remaining HP (0 = seat destroyed and cargo lost).
        /// </summary>
        public static float ApplyDamage(EntityManager em, Entity ship, byte seatId, float damage)
        {
            if (!em.HasBuffer<PeopleEscortVitalElement>(ship) || !em.HasComponent<ShipState>(ship))
                return -1f;

            var buf = em.GetBuffer<PeopleEscortVitalElement>(ship);
            for (int i = 0; i < buf.Length; i++)
            {
                var v = buf[i];
                if (v.SeatId != seatId || v.InFlight != 0)
                    continue;

                float hp = math.max(0f, v.Health - math.max(0f, damage));
                if (hp <= 0.01f)
                {
                    int lost = v.Amount;
                    buf.RemoveAt(i);
                    var shipState = em.GetComponentData<ShipState>(ship);
                    shipState.CurrentPeople = math.max(0, shipState.CurrentPeople - lost);
                    em.SetComponentData(ship, shipState);
                    return 0f;
                }

                v.Health = PackSeatHealth(hp);
                buf[i] = v;
                return v.Health;
            }

            return -1f;
        }

        /// <summary>
        /// Drop every escort seat (death / respawn / team select). Sim only —
        /// parked meshes scatter on the client when the ship explodes.
        /// </summary>
        public static void ClearAll(EntityManager em, Entity ship)
        {
            if (!em.HasBuffer<PeopleEscortVitalElement>(ship))
                return;
            em.GetBuffer<PeopleEscortVitalElement>(ship).Clear();
        }

        /// <summary>
        /// Covering ellipse in world units, falling back to hull radius on both axes.
        /// </summary>
        public static void GetEscortHullExtents(
            EntityManager em,
            Entity ship,
            float transformScale,
            out float extX,
            out float extZ)
        {
            float hull = PeopleTransportMath.GetShipHullRadius(transformScale);
            extX = hull;
            extZ = hull;
            if (!em.HasComponent<ShipHullColliderState>(ship))
                return;

            var covering = em.GetComponentData<ShipHullColliderState>(ship);
            float scale = math.max(0.25f, transformScale);
            float worldX = covering.AppliedCoveringExtentX * scale;
            float worldZ = covering.AppliedCoveringExtentZ * scale;
            if (worldX >= 0.05f && worldZ >= 0.05f)
            {
                extX = worldX;
                extZ = worldZ;
            }
        }

        /// <summary>
        /// Lagged planar center for parked troops and equipment drones.
        /// Map size is the caller's <c>MapStateSingleton</c> (0 → euclidean).
        /// </summary>
        public static float3 FormationCenter(
            EntityManager em,
            Entity ship,
            float3 shipPos,
            float mapW,
            float mapH)
        {
            float3 origin = float3.zero;
            byte seeded = 0;
            if (ship != Entity.Null && em.Exists(ship) && em.HasComponent<ShipKinematics>(ship))
            {
                var kin = em.GetComponentData<ShipKinematics>(ship);
                origin = kin.FormationOrigin;
                seeded = kin.FormationCenterSeeded;
            }

            return PeopleTransportMath.ResolveFormationCenter(shipPos, origin, seeded, mapW, mapH);
        }

        /// <summary>Parked-seat world pose (same function client visuals use).</summary>
        public static float3 EvaluateParkedPose(
            EntityManager em,
            Entity ship,
            in LocalTransform transform,
            in PeopleEscortVitalElement vital,
            int shipNetworkId,
            double timeSeconds,
            float mapW,
            float mapH,
            float3 formationHeading)
        {
            GetEscortHullExtents(em, ship, transform.Scale, out float extX, out float extZ);
            return PeopleTransportMath.EvaluateEscortSwarmPose(
                FormationCenter(em, ship, transform.Position, mapW, mapH),
                transform.Rotation, extX, extZ,
                vital.SeatId, vital.Amount, shipNetworkId,
                timeSeconds, mapW, mapH, formationHeading);
        }

        /// <summary>Formation home is the seeded escort slot on the ship.</summary>
        public const byte TroopAnchorSlot = 1;

        /// <summary>Formation home is a planet surface point (load refund).</summary>
        public const byte TroopAnchorPlanet = 2;

        /// <summary>Inside this distance an inbound load moves fully with its seat.</summary>
        const float TroopSeatRideDistance = 1.5f;

        /// <summary>
        /// Distance an inbound load needs to stop from cruise (v² / 2a, the same at every
        /// speed scale). From here in it eases onto its seat's own motion. Braking toward a
        /// seat that swings along with an orbiting ship used to leave the sphere trailing
        /// about 2 units behind, where it never landed.
        /// </summary>
        const float TroopSeatBrakeDistance =
            DroneSwarmLogic.FormationAnchorSpeed * DroneSwarmLogic.FormationAnchorSpeed /
            (2f * DroneSwarmLogic.FormationAnchorAccel);

        /// <summary>
        /// Where a troop sphere should fly this tick. Same struct on the server
        /// entity and the client VFX so both use drone formation motion.
        /// </summary>
        public struct TroopMoveIntent
        {
            public float3 Home;
            public float3 DesiredOffset;
            public byte Anchor;
            public bool HoldWorld;

            /// <summary>
            /// 0..1 share of the seat's own motion a world-held sphere already copies.
            /// See <see cref="TroopSeatBrakeDistance"/>.
            /// </summary>
            public float SeatCarry;
            public bool HasHome;
        }

        /// <summary>
        /// Seeded rear slot for this seat. Buzz stays on the parked presenter —
        /// the flight home is that same hull-locked slot drones orbit in.
        /// </summary>
        public static bool TryEvaluateTroopSlot(
            EntityManager em,
            Entity ship,
            in LocalTransform transform,
            int shipNetworkId,
            int seatId,
            float amount,
            double timeSeconds,
            float mapW,
            float mapH,
            out float3 slot)
        {
            slot = transform.Position;
            slot.y = 0f;
            if (ship == Entity.Null || !em.Exists(ship))
                return false;

            GetEscortHullExtents(em, ship, transform.Scale, out float extX, out float extZ);
            float3 heading = float3.zero;
            if (em.HasComponent<ShipKinematics>(ship))
                heading = em.GetComponentData<ShipKinematics>(ship).FormationHeading;

            // Same pose the parked presenter draws, so joining and rejoining
            // land on the orb the player already sees.
            slot = PeopleTransportMath.EvaluateEscortSwarmPose(
                FormationCenter(em, ship, transform.Position, mapW, mapH),
                transform.Rotation, extX, extZ,
                seatId, amount, shipNetworkId, timeSeconds, mapW, mapH, heading);
            return true;
        }

        /// <summary>
        /// Load joins the seeded slot. Unload advances from that slot toward the
        /// planet the way a mining drone leaves its idle pose. Capture clears the
        /// offset so the sphere coasts back onto the slot.
        /// </summary>
        public static bool TryBuildTroopMoveIntent(
            bool isLoad,
            bool loadEligible,
            bool recallUnload,
            bool hasSlot,
            float3 slot,
            bool hasPlanet,
            float3 planetCenter,
            float planetSize,
            float3 world,
            float mapW,
            float mapH,
            out TroopMoveIntent intent)
        {
            intent = default;
            world.y = 0f;
            slot.y = 0f;
            planetCenter.y = 0f;

            if (isLoad && loadEligible && hasSlot)
            {
                intent.Home = slot;
                intent.DesiredOffset = float3.zero;
                intent.Anchor = TroopAnchorSlot;
                float gap = ToroidalMapEcs.ToroidalDistance(world, slot, mapW, mapH);
                intent.HoldWorld = gap > TroopSeatRideDistance;
                intent.SeatCarry = math.saturate(
                    (TroopSeatBrakeDistance - gap) / (TroopSeatBrakeDistance - TroopSeatRideDistance));
                intent.HasHome = true;
                return true;
            }

            // Ship is still the target but the slot pose is not ready this tick.
            // Hold — do not treat that as a refund back to the planet.
            if (isLoad && loadEligible)
                return false;

            if (isLoad && hasPlanet)
            {
                intent.Home = PeopleTransportMath.GetPlanetSurfaceToward(
                    planetCenter, planetSize, world, mapW, mapH);
                intent.DesiredOffset = float3.zero;
                intent.Anchor = TroopAnchorPlanet;
                intent.HoldWorld = true;
                intent.HasHome = true;
                return true;
            }

            if (!isLoad && recallUnload && hasSlot)
            {
                intent.Home = slot;
                intent.DesiredOffset = float3.zero;
                intent.Anchor = TroopAnchorSlot;
                // No target: offset stays ship-relative so the sphere swings back
                // onto the slot with the hull, matching fighter / mining return.
                intent.HoldWorld = false;
                intent.HasHome = true;
                return true;
            }

            if (!isLoad && hasPlanet && hasSlot)
            {
                float3 surface = PeopleTransportMath.GetPlanetSurfaceToward(
                    planetCenter, planetSize, slot, mapW, mapH);
                intent.Home = slot;
                intent.DesiredOffset = TroopOffsetToward(slot, surface, mapW, mapH);
                intent.Anchor = TroopAnchorSlot;
                intent.HoldWorld = true;
                intent.HasHome = true;
                return true;
            }

            if (!isLoad && hasPlanet)
            {
                intent.Home = PeopleTransportMath.GetPlanetSurfaceToward(
                    planetCenter, planetSize, world, mapW, mapH);
                intent.DesiredOffset = float3.zero;
                intent.Anchor = TroopAnchorPlanet;
                intent.HoldWorld = true;
                intent.HasHome = true;
                return true;
            }

            if (!isLoad && recallUnload)
            {
                return false;
            }

            return false;
        }

        /// <summary>
        /// Full advance from a drone idle pose to a point. Troop sorties are not
        /// leash-limited — they have to reach the planet surface.
        /// </summary>
        public static float3 TroopOffsetToward(float3 home, float3 point, float mapW, float mapH)
        {
            Vector3 desired = DroneSwarmLogic.ComputeDesiredFormationOffset(
                new Vector3(home.x, 0f, home.z),
                new Vector3(point.x, 0f, point.z),
                true,
                100000f,
                0f,
                mapW,
                mapH);
            return new float3(desired.x, 0f, desired.z);
        }

        /// <summary>
        /// Formation speed for one hop. An inbound load onto a hull inside its own
        /// team triangle cruises 50% faster. Unload and recall stay at
        /// <see cref="PeopleTransportMath.LoadUnloadSpeedMultiplier"/>. Space drops use
        /// <see cref="PeopleTransportMath.SpaceDropSpeedMultiplier"/>.
        /// <paramref name="graphSide"/> is the published triangle cache for this world
        /// (server authority vs client presentation). A missing cache leaves the hop
        /// at the normal load speed.
        /// </summary>
        public static float ResolveHopSpeedScale(
            bool loadingOntoShip,
            float3 shipPos,
            TeamId shipTeam,
            PlanetConnectionGraphSide graphSide,
            float mapW,
            float mapH)
        {
            float scale = PeopleTransportMath.LoadUnloadSpeedMultiplier;
            if (!loadingOntoShip || shipTeam == TeamId.None)
                return scale;
            if (!PlanetConnectionGraphCache.TryGetPublishedRuntimeNative(graphSide, out var triangles))
                return scale;
            if (!PlanetConnectionGraphLogic.IsTeamAtPosition(shipTeam, shipPos, triangles, mapW, mapH))
                return scale;
            return scale * PeopleTransportMath.TeamTriangleLoadSpeedMultiplier;
        }

        /// <summary>
        /// One drone formation step. A new home (ship slot to planet, or back) rebases
        /// the offset so the sphere stays where it is and curves onto that home. Speed
        /// is kept, so turning around does not brake it to a stop first.
        /// <paramref name="speedScale"/> is the formation cap (the load/unload speed, ×1.5
        /// inside a team triangle). Acceleration still scales with its square.
        /// </summary>
        public static void StepTroopDrone(
            ref float3 offset,
            ref float3 offsetVelocity,
            ref float3 previousIdle,
            ref byte ready,
            ref byte anchor,
            float3 world,
            in TroopMoveIntent intent,
            float dt,
            float mapW,
            float mapH,
            out float3 newWorld,
            out float3 worldVelocity,
            float speedScale = PeopleTransportMath.LoadUnloadSpeedMultiplier)
        {
            world.y = 0f;
            newWorld = world;
            worldVelocity = float3.zero;
            if (!intent.HasHome)
                return;

            float3 home = intent.Home;
            home.y = 0f;
            bool first = ready == 0;
            if (first || anchor != intent.Anchor)
            {
                offset = ToroidalMapEcs.ShortestOffsetXZ(home, world, mapW, mapH);
                offset.y = 0f;
                previousIdle = home;
                ready = 1;
                anchor = intent.Anchor;
            }

            // A held sphere ignores how its home moved since the last step. Shrinking that
            // move lets it copy part of it, so it closes on a seat that is swinging.
            if (intent.HoldWorld && intent.SeatCarry > 0f)
                previousIdle = home + ToroidalMapEcs.ShortestOffsetXZ(home, previousIdle, mapW, mapH) *
                               (1f - intent.SeatCarry);

            var state = new DroneSwarmLogic.FormationAnchorState
            {
                Offset = new Vector3(offset.x, 0f, offset.z),
                Velocity = new Vector3(offsetVelocity.x, 0f, offsetVelocity.z),
                PreviousIdle = new Vector3(previousIdle.x, 0f, previousIdle.z),
                HasPreviousIdle = true,
            };
            state = DroneSwarmLogic.StepFormationOffset(
                state,
                new Vector3(intent.DesiredOffset.x, 0f, intent.DesiredOffset.z),
                new Vector3(home.x, 0f, home.z),
                dt,
                mapW,
                mapH,
                intent.HoldWorld,
                speedScale);
            offset = new float3(state.Offset.x, 0f, state.Offset.z);
            offsetVelocity = new float3(state.Velocity.x, 0f, state.Velocity.z);
            previousIdle = new float3(state.PreviousIdle.x, 0f, state.PreviousIdle.z);

            newWorld = home + offset;
            newWorld.y = 0f;
            if (ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                newWorld = ToroidalMapEcs.Wrap(newWorld, mapW, mapH);

            if (dt > 0.0001f)
            {
                float3 delta = ToroidalMapEcs.ShortestOffsetXZ(world, newWorld, mapW, mapH);
                worldVelocity = delta / dt;
                worldVelocity.y = 0f;
            }
        }

        /// <summary>
        /// Put a peeled seat back on the hull at the same id so a recalled sortie
        /// reappears in the slot it just flew home to.
        /// </summary>
        public static void RestoreParkedSeat(
            EntityManager em,
            Entity ship,
            byte seatId,
            int amount,
            float health)
        {
            if (!em.HasBuffer<PeopleEscortVitalElement>(ship) || amount <= 0)
                return;

            var buf = em.GetBuffer<PeopleEscortVitalElement>(ship);
            byte amt = (byte)math.clamp(amount, 1, 255);
            ushort hp = PackSeatHealth(health);
            for (int i = 0; i < buf.Length; i++)
            {
                if (buf[i].SeatId != seatId)
                    continue;
                var v = buf[i];
                v.Amount = amt;
                v.Health = hp;
                v.InFlight = 0;
                buf[i] = v;
                return;
            }

            buf.Add(new PeopleEscortVitalElement
            {
                SeatId = seatId,
                Amount = amt,
                Health = hp,
                InFlight = 0,
            });
        }

        /// <summary>
        /// True when this living hull may tractor a space-dropped pod.
        /// Allies may always (except the dropper during its self-scoop block).
        /// Enemies may only after <see cref="PeopleTransportConstants.TroopDropTeamBoundSeconds"/>.
        /// The whole pod must fit. <paramref name="inboundPeople"/> is server-only
        /// cargo already committed to this hull.
        /// </summary>
        public static bool MayTractorTroop(
            in ShipState ship,
            int shipNetworkId,
            TeamId podTeam,
            int sourceShipNetworkId,
            float ageSeconds,
            float hopClock,
            float selfScoopReadyTime,
            int people,
            int inboundPeople)
        {
            if (people <= 0 || shipNetworkId == 0)
                return false;
            if (ship.IsDead || ship.AwaitingTeamSelection || ship.Team == TeamId.None)
                return false;

            bool ally = ship.Team == podTeam;
            if (!ally && ageSeconds < PeopleTransportConstants.TroopDropTeamBoundSeconds)
                return false;
            if (ally &&
                shipNetworkId == sourceShipNetworkId &&
                hopClock < selfScoopReadyTime)
                return false;

            int space = ship.PeopleCapacity - ship.CurrentPeople - math.max(0, inboundPeople);
            return space >= people;
        }

        /// <summary>
        /// Wing search radius and pull speed, same resolution gems use
        /// (<see cref="ShipWingTractorBeamPose.GetTractorParams"/>).
        /// </summary>
        public static bool TryTroopTractorWing(
            float3 podPos,
            in LocalTransform shipTransform,
            in ShipWingTractorBeamElement wing,
            int shipLevel,
            bool inOrbit,
            float mapW,
            float mapH,
            out float distance,
            out float speed)
        {
            ShipWingTractorBeamPose.GetTractorParams(
                wing, math.max(1, shipLevel), inOrbit, out float radius, out speed);
            float3 origin = ShipWingTractorBeamPose.GetWorldPosition(shipTransform, wing);
            distance = ToroidalMapEcs.ToroidalDistance(podPos, origin, mapW, mapH);
            return distance <= radius;
        }

        /// <summary>
        /// One tick of tractor travel toward a hull. Shortest torus step, capped at
        /// <paramref name="speed"/> so a far pod cannot snap aboard.
        /// </summary>
        public static float3 StepTractorPull(
            float3 from,
            float3 hull,
            float speed,
            float dt,
            float mapW,
            float mapH)
        {
            from.y = 0f;
            hull.y = 0f;
            float3 offset = ToroidalMapEcs.ShortestOffsetXZ(from, hull, mapW, mapH);
            float dist = math.length(offset);
            if (dist < 0.001f)
                return from;

            float step = math.max(0f, speed) * math.max(0f, dt);
            float3 pos = step >= dist ? hull : from + offset * (step / dist);
            pos.y = 0f;
            if (ToroidalMapEcs.IsValidMapSize(mapW, mapH))
                pos = ToroidalMapEcs.Wrap(pos, mapW, mapH);
            return pos;
        }

        static int FindNthParked(DynamicBuffer<PeopleEscortVitalElement> buf, int n)
        {
            int seen = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                if (buf[i].InFlight != 0)
                    continue;
                if (seen == n)
                    return i;
                seen++;
            }

            return -1;
        }
    }
}
