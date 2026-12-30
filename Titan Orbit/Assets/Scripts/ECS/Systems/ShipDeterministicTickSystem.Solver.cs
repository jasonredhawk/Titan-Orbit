using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Generation;
using TitanOrbit.Simulation;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// The contact solve itself: ship-vs-ship, rocks, and the planet and moon walls. Burst
    /// compiles it, so it reads only what the gather put on each body. It stays on one thread:
    /// each contact starts from what the one before it left, and that order is the bounce.
    /// </summary>
    public partial struct ShipDeterministicTickSystem
    {
        /// <summary>One live tick's solve, server and client.</summary>
        [BurstCompile]
        struct SolveContactsJob : IJob
        {
            public ContactSolver Solver;
            public float Dt;
            public float MapW;
            public float MapH;
            public ContactTuning Tuning;
            /// <summary>Moon orbit time. Read only when there are wall planets.</summary>
            public double Elapsed;

            public void Execute()
            {
                SortByNetworkId(Solver.Bodies);
                Solver.ResetSolveScratch();
                Solver.SolveNearbyPairs(MapW, MapH, Dt, in Tuning);
                Solver.SolveNearbyAsteroids(MapW, MapH, Dt, in Tuning);
                Solver.SolveRemoteWorldWalls(MapW, MapH, in Tuning, Elapsed);
            }
        }

        /// <summary>
        /// The bounce numbers from <see cref="AsteroidSettings"/>, copied because Burst cannot
        /// read the asset. The live solve and the contact replay use the same copy.
        /// </summary>
        struct ContactTuning
        {
            public float Restitution;
            public float Friction;
            public float RockMassPerSize;
            public float PlanetMassPerSize;
            public float MoonMassPerSize;

            public static ContactTuning From(AsteroidSettings settings)
            {
                return new ContactTuning
                {
                    Restitution = settings.BounceRestitution,
                    Friction = settings.Friction,
                    RockMassPerSize = settings.CollisionMassPerSize,
                    PlanetMassPerSize = settings.PlanetMassPerSize,
                    MoonMassPerSize = settings.MoonMassPerSize,
                };
            }
        }

        /// <summary>
        /// The system's scratch lists plus the solve that runs on them. A copy shares the same
        /// lists, so results are read back from the system's own fields.
        /// </summary>
        struct ContactSolver
        {
            public NativeList<ShipTickBody> Bodies;
            public NativeList<float3> DeltaV;
            public NativeList<float3> DeltaP;
            public NativeList<float3> SolveV;
            public NativeList<float> SolveYaw;
            public NativeList<int> ShipContactCount;
            /// <summary>1 when another ship really hit this body this tick, not just leaned on it.</summary>
            public NativeList<byte> ShipHit;
            /// <summary>Earliest fresh-hit departure this tick. Later contacts must not rewind again.</summary>
            public NativeList<float3> FreshP;
            /// <summary>Hit time of <see cref="FreshP"/>. 2 means no fresh hit yet.</summary>
            public NativeList<float> FreshT;
            /// <summary>Sum of overlap slides this tick, capped before publish.</summary>
            public NativeList<float3> OverlapP;
            public NativeList<ShipCollisionImpulseLogic.ShipShipRigidContact> ShipContacts;
            public NativeList<ShipTickOverlapElement> Overlaps;
            public RockField Rocks;
            public NativeList<ShipTickAsteroidContactElement> AsteroidContacts;
            public NativeList<byte> TouchedRock;
            public NativeList<int> AsteroidOrder;
            public NativeParallelMultiHashMap<int, int> Bins;
            /// <summary>Planets a remote hull can hit. Empty on the server.</summary>
            [ReadOnly] public NativeList<WallPlanet> WallPlanets;
            public NativeList<WorldWallBody> Walls;
            public NativeHashMap<Entity, uint> BrokenRocks;
            /// <summary>True on the client, where a killing ram has to be remembered.</summary>
            public bool BreaksActive;
            /// <summary>Tick being solved. 0 on the server.</summary>
            public uint SimTick;

            /// <summary>One zeroed solver slot per gathered body, starting from that body's velocity.</summary>
            public void ResetSolveScratch()
            {
                int count = Bodies.Length;
                while (DeltaV.Length < count)
                {
                    DeltaV.Add(float3.zero);
                    DeltaP.Add(float3.zero);
                    SolveV.Add(float3.zero);
                    SolveYaw.Add(0f);
                    ShipContactCount.Add(0);
                    ShipHit.Add(0);
                    FreshP.Add(float3.zero);
                    FreshT.Add(2f);
                    OverlapP.Add(float3.zero);
                }

                for (int i = 0; i < count; i++)
                {
                    DeltaV[i] = float3.zero;
                    DeltaP[i] = float3.zero;
                    SolveV[i] = Bodies[i].Velocity;
                    SolveYaw[i] = 0f;
                    ShipContactCount[i] = 0;
                    ShipHit[i] = 0;
                    FreshP[i] = float3.zero;
                    FreshT[i] = 2f;
                    OverlapP[i] = float3.zero;
                }
            }

            /// <summary>
            /// Ship-ship shove only for hulls that can touch. Bins are one diameter wide, so a
            /// ship checks its own cell and the eight neighbors (wrapped on the torus). Far
            /// pairs never reach the impulse.
            /// </summary>
            public void SolveNearbyPairs(float mapW, float mapH, float dt, in ContactTuning tuning)
            {
                ShipContacts.Clear();
                int count = Bodies.Length;
                if (count < 2)
                    return;

                float maxR = 0.5f;
                for (int i = 0; i < count; i++)
                    maxR = math.max(maxR, Bodies[i].Radius);

                float cell = math.max(8f, maxR * 2f);
                int cellsX = math.max(1, (int)math.ceil(mapW / cell));
                int cellsZ = math.max(1, (int)math.ceil(mapH / cell));
                Bins.Clear();
                if (count > Bins.Capacity)
                    Bins.Capacity = count * 2;

                for (int i = 0; i < count; i++)
                {
                    CellCoords(Bodies[i].Position, cell, cellsX, cellsZ, mapW, mapH, out int cx, out int cz);
                    Bins.Add(cz * cellsX + cx, i);
                }

                for (int i = 0; i < count; i++)
                {
                    CellCoords(Bodies[i].Position, cell, cellsX, cellsZ, mapW, mapH, out int cx, out int cz);
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        int nz = Mod(cz + dz, cellsZ);
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int key = nz * cellsX + Mod(cx + dx, cellsX);
                            if (!Bins.TryGetFirstValue(key, out int j, out var it))
                                continue;
                            do
                            {
                                if (j > i)
                                    TryCollectShipContact(i, j, mapW, mapH);
                            }
                            while (Bins.TryGetNextValue(out j, ref it));
                        }
                    }
                }

                SolveShipContacts(dt);
            }

            /// <summary>
            /// Record the contact. Velocity is solved afterwards, hardest pair first. Index order
            /// is fixed after the gather so hash-bucket walk order cannot change the bounce.
            /// </summary>
            void TryCollectShipContact(int i, int j, float mapW, float mapH)
            {
                ShipTickBody a = Bodies[i];
                ShipTickBody b = Bodies[j];
                if (a.Write == 0 && b.Write == 0)
                    return;

                float3 endA = a.Position + DeltaP[i];
                float3 endB = b.Position + DeltaP[j];
                endA.y = 0f;
                endB.y = 0f;
                // Rounded covering box, swept across this step. A circle of the long
                // axis put the normal through the centers, so a flank hit shoved the
                // other hull aft. The circle remains only when a box is not baked.
                if (!ShipCollisionImpulseLogic.TryShipShipTimeOfImpact(
                        a.PrePosition, endA, a.Rotation, a.HasHullFootprint != 0, FootprintOf(a), a.Radius,
                        b.PrePosition, endB, b.Rotation, b.HasHullFootprint != 0, FootprintOf(b), b.Radius,
                        mapW, mapH,
                        out float hitTime, out float3 normal, out bool startedInside, out float endPenetration,
                        out float3 contactPoint, out float3 centerA, out float3 centerB))
                    return;

                float3 motionA = ToroidalMapEcs.ShortestOffsetXZ(a.PrePosition, endA, mapW, mapH);
                float3 motionB = ToroidalMapEcs.ShortestOffsetXZ(b.PrePosition, endB, mapW, mapH);
                float3 velA = SolveV[i];
                float3 velB = SolveV[j];
                velA.y = 0f;
                velB.y = 0f;
                normal.y = 0f;
                float vn = math.lengthsq(normal) > 1e-8f
                    ? math.dot(velA - velB, math.normalize(normal))
                    : 0f;

                var contact = new ShipCollisionImpulseLogic.ShipShipRigidContact
                {
                    IndexA = i,
                    IndexB = j,
                    NormalAFromB = normal,
                    ContactPoint = contactPoint,
                    CenterA = centerA,
                    CenterB = centerB,
                    MotionA = motionA,
                    MotionB = motionB,
                    HitTime = hitTime,
                    Penetration = endPenetration,
                    HitSpeed = 0f,
                    // Both engines can press the hulls together, so both count.
                    PushSpeed = ShipCollisionImpulseLogic.ShipShipPushSpeed(a.ThrustStep + b.ThrustStep),
                    AccumulatedNormal = 0f,
                    AccumulatedTangent = 0f,
                    StartedInside = startedInside ? (byte)1 : (byte)0,
                };
                ShipContacts.Add(contact);
                ShipContactCount[i] += 1;
                ShipContactCount[j] += 1;
                Overlaps.Add(new ShipTickOverlapElement
                {
                    Ship = a.Entity,
                    Other = b.Entity,
                    NormalShipFromOther = normal,
                    ClosingSpeed = math.max(0f, -vn),
                });
            }

            /// <summary>
            /// Bounces one pair at a time, hardest first, until no pair is closing. Each one is a
            /// plain two-ship collision by mass, so a hit travels through a pileup the way it
            /// travels through billiard balls: the ship that hits a touching pair stops, and the
            /// far ship leaves. Then the push passes and one position pass. Scratch velocity and
            /// yaw update for both hulls so a non-writable remote still takes its half of the
            /// split. Only a writable hull is published later.
            /// </summary>
            /// <param name="dt">Fixed step length.</param>
            void SolveShipContacts(float dt)
            {
                int contacts = ShipContacts.Length;
                if (contacts == 0)
                    return;

                SortShipContacts();
                int bounces = contacts * ShipCollisionImpulseLogic.ShipShipBouncesPerContact;
                for (int bounce = 0; bounce < bounces; bounce++)
                {
                    int hardest = HardestClosingContact();
                    if (hardest < 0)
                        break;
                    ApplyShipContact(hardest, bounce: true);
                }

                int passes = ShipCollisionImpulseLogic.ShipShipVelocityIterations;
                for (int pass = 0; pass < passes; pass++)
                {
                    for (int c = 0; c < contacts; c++)
                        ApplyShipContact(c, bounce: false);
                }

                for (int c = 0; c < contacts; c++)
                {
                    ShipCollisionImpulseLogic.ShipShipRigidContact contact = ShipContacts[c];
                    if (!ShipCollisionImpulseLogic.IsShipShipHit(in contact))
                        continue;
                    ShipHit[contact.IndexA] = 1;
                    ShipHit[contact.IndexB] = 1;
                }

                for (int i = 0; i < Bodies.Length; i++)
                    SolveYaw[i] = 0f;

                for (int c = 0; c < contacts; c++)
                {
                    ShipCollisionImpulseLogic.ShipShipRigidContact contact = ShipContacts[c];
                    ShipTickBody a = Bodies[contact.IndexA];
                    ShipTickBody b = Bodies[contact.IndexB];
                    float yawA = SolveYaw[contact.IndexA];
                    float yawB = SolveYaw[contact.IndexB];
                    // [NETCODE] Remote pairs included. The server twists both hulls, so skipping
                    // it here left the local nose wrong until the next snapshot corrected it.
                    ShipCollisionImpulseLogic.AccumulateYawKick(
                        contact,
                        ShipCollisionImpulseLogic.PlanarHullInertia(a.Mass, HalfExtentX(a), HalfExtentZ(a)),
                        ShipCollisionImpulseLogic.PlanarHullInertia(b.Mass, HalfExtentX(b), HalfExtentZ(b)),
                        ref yawA, ref yawB);
                    SolveYaw[contact.IndexA] = yawA;
                    SolveYaw[contact.IndexB] = yawB;
                }

                for (int i = 0; i < Bodies.Length; i++)
                    ClampSolveYaw(i, dt);

                for (int c = 0; c < contacts; c++)
                {
                    ShipCollisionImpulseLogic.ShipShipRigidContact contact = ShipContacts[c];
                    ShipTickBody a = Bodies[contact.IndexA];
                    ShipTickBody b = Bodies[contact.IndexB];
                    // Same mass split as the server. A remote that keeps the motor pose
                    // is behind the snapshot, and the cruise correction then sprints it
                    // forward to catch that point. Rollback remotes stay unwritable.
                    ShipCollisionImpulseLogic.ComputeShipShipPosition(
                        SolveV[contact.IndexA], SolveV[contact.IndexB], contact,
                        a.Mass, b.Mass, dt,
                        out float3 dPa, out float3 dPb);
                    bool fresh = contact.StartedInside == 0;
                    if (a.Write != 0)
                        AccumulateShipCorrection(contact.IndexA, fresh, contact.HitTime, dPa);
                    if (b.Write != 0)
                        AccumulateShipCorrection(contact.IndexB, fresh, contact.HitTime, dPb);
                }

                int count = Bodies.Length;
                for (int i = 0; i < count; i++)
                {
                    float3 delta = SolveV[i] - Bodies[i].Velocity;
                    delta.y = 0f;
                    DeltaV[i] = delta;

                    // One earliest departure, or one bounce coast. Summing every contact
                    // rewound the same step several times and snapped the hull.
                    if (FreshT[i] < 2f)
                    {
                        DeltaP[i] += FreshP[i];
                        continue;
                    }

                    if (ShipContactCount[i] > 0
                        && math.lengthsq(delta) > 1e-4f
                        && OverlapIsSeparating(i))
                    {
                        // The step was integrated on the approach speed. Swap in the bounce
                        // so this tick already leaves, instead of stalling and snapping
                        // forward on the next motor step.
                        float3 coast = delta * dt;
                        coast.y = 0f;
                        DeltaP[i] += coast;
                        continue;
                    }

                    float3 overlap = OverlapP[i];
                    overlap.y = 0f;
                    float overlapLen = math.length(overlap);
                    float overlapCap = ShipCollisionImpulseLogic.RestingSeparationStep;
                    if (overlapLen > overlapCap)
                        overlap *= overlapCap / overlapLen;
                    DeltaP[i] += overlap;
                }
            }

            /// <summary>
            /// True when every overlap on this hull is already separating after the bounce.
            /// A resting contact still needs the small slide.
            /// </summary>
            bool OverlapIsSeparating(int index)
            {
                bool any = false;
                for (int c = 0; c < ShipContacts.Length; c++)
                {
                    ShipCollisionImpulseLogic.ShipShipRigidContact contact = ShipContacts[c];
                    if (contact.IndexA != index && contact.IndexB != index)
                        continue;
                    if (contact.StartedInside == 0)
                        return false;
                    float3 n = contact.NormalAFromB;
                    n.y = 0f;
                    if (math.lengthsq(n) < 1e-8f)
                        continue;
                    n = math.normalize(n);
                    float vn = math.dot(SolveV[contact.IndexA] - SolveV[contact.IndexB], n);
                    if (vn <= ShipCollisionImpulseLogic.ShipShipTickRestEpsilon)
                        return false;
                    any = true;
                }

                return any;
            }

            /// <summary>
            /// Keep the earliest fresh departure. Overlap slides add, then the solve caps the sum.
            /// </summary>
            void AccumulateShipCorrection(int index, bool fresh, float hitTime, float3 delta)
            {
                delta.y = 0f;
                if (fresh)
                {
                    if (hitTime < FreshT[index])
                    {
                        FreshT[index] = hitTime;
                        FreshP[index] = delta;
                    }

                    return;
                }

                OverlapP[index] += delta;
            }

            void ClampSolveYaw(int index, float dt)
            {
                if (ShipContactCount[index] <= 0)
                {
                    SolveYaw[index] = 0f;
                    return;
                }

                float maxRate = math.radians(ShipCollisionImpulseLogic.ShipShipMaxYawDegrees)
                                / math.max(dt, 1e-5f);
                SolveYaw[index] = math.clamp(SolveYaw[index], -maxRate, maxRate);
            }

            /// <summary>
            /// The contact closing fastest right now, among those fast enough to bounce. -1 when
            /// none is. A tie keeps the lower contact, so every peer picks the same one.
            /// </summary>
            int HardestClosingContact()
            {
                int hardest = -1;
                float speed = 0f;
                for (int c = 0; c < ShipContacts.Length; c++)
                {
                    ShipCollisionImpulseLogic.ShipShipRigidContact contact = ShipContacts[c];
                    float closing = ShipCollisionImpulseLogic.ShipShipClosingSpeed(
                        SolveV[contact.IndexA], SolveV[contact.IndexB], in contact);
                    if (closing <= speed + ShipCollisionImpulseLogic.ShipShipSameSpeed
                        || !ShipCollisionImpulseLogic.ShipShipBounces(closing, contact.PushSpeed))
                        continue;
                    hardest = c;
                    speed = closing;
                }

                return hardest;
            }

            /// <summary>One contact's impulse on both scratch velocities.</summary>
            void ApplyShipContact(int index, bool bounce)
            {
                ShipCollisionImpulseLogic.ShipShipRigidContact contact = ShipContacts[index];
                float3 vA = SolveV[contact.IndexA];
                float3 vB = SolveV[contact.IndexB];
                ShipCollisionImpulseLogic.ApplyShipShipRigidImpulse(
                    ref vA, ref vB, ref contact,
                    Bodies[contact.IndexA].Mass, Bodies[contact.IndexB].Mass, bounce);
                SolveV[contact.IndexA] = vA;
                SolveV[contact.IndexB] = vB;
                ShipContacts[index] = contact;
            }

            void SortShipContacts()
            {
                for (int i = 1; i < ShipContacts.Length; i++)
                {
                    ShipCollisionImpulseLogic.ShipShipRigidContact key = ShipContacts[i];
                    int j = i - 1;
                    while (j >= 0 && CompareShipContact(ShipContacts[j], key) > 0)
                    {
                        ShipContacts[j + 1] = ShipContacts[j];
                        j--;
                    }

                    ShipContacts[j + 1] = key;
                }
            }

            static int CompareShipContact(
                in ShipCollisionImpulseLogic.ShipShipRigidContact a,
                in ShipCollisionImpulseLogic.ShipShipRigidContact b)
            {
                if (a.IndexA != b.IndexA)
                    return a.IndexA < b.IndexA ? -1 : 1;
                if (a.IndexB != b.IndexB)
                    return a.IndexB < b.IndexB ? -1 : 1;
                return 0;
            }

            static float HalfExtentX(in ShipTickBody body)
            {
                return body.HasHullFootprint != 0 ? body.HullHalfExtents.x : body.Radius;
            }

            static float HalfExtentZ(in ShipTickBody body)
            {
                return body.HasHullFootprint != 0 ? body.HullHalfExtents.y : body.Radius;
            }

            /// <summary>
            /// Asteroid bounce on the same tick as ship-vs-ship. Rocks are binned once.
            /// A writable ship tests its cell and the eight toroidal neighbors. The rock
            /// does not move. Overlap is the yaw-aligned covering box, so a long Titan
            /// does not plow rocks that sit beside the hull. MEGA plows: no bounce, and a
            /// one-tick sweep still counts when the end pose has already cleared the rock.
            /// A killing blow reduces into-rock speed and keeps the path. A surviving rock
            /// stops on the surface and bounces with ship mass against Size × mass-per-size.
            /// Neighbor rocks are applied in canonical XZ order so a multi-rock tick matches
            /// on every peer. Hash-map walk order is not that order.
            /// </summary>
            public void SolveNearbyAsteroids(
                float mapW,
                float mapH,
                float dt,
                in ContactTuning tuning)
            {
                int shipsN = Bodies.Length;
                int rocksN = Rocks.Bodies.Length;
                TouchedRock.Clear();
                for (int i = 0; i < shipsN; i++)
                    TouchedRock.Add(0);
                if (shipsN == 0 || rocksN == 0)
                    return;

                float maxReach = 8f;
                for (int i = 0; i < shipsN; i++)
                    maxReach = math.max(maxReach, Bodies[i].Radius);
                maxReach = math.max(maxReach, Rocks.MaxRadius());
                float cell = math.max(8f, maxReach);
                int cellsX = math.max(1, (int)math.ceil(mapW / cell));
                int cellsZ = math.max(1, (int)math.ceil(mapH / cell));
                Rocks.EnsureBins(cell, cellsX, cellsZ, mapW, mapH);

                for (int i = 0; i < shipsN; i++)
                {
                    if (Bodies[i].Write == 0)
                        continue;
                    float3 shipPos = Bodies[i].Position + DeltaP[i];
                    CellCoords(shipPos, cell, cellsX, cellsZ, mapW, mapH, out int cx, out int cz);
                    AsteroidOrder.Clear();
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        int nz = Mod(cz + dz, cellsZ);
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int key = nz * cellsX + Mod(cx + dx, cellsX);
                            if (!Rocks.Bins.TryGetFirstValue(key, out int rockIndex, out var it))
                                continue;
                            do
                            {
                                AsteroidOrder.Add(rockIndex);
                            }
                            while (Rocks.Bins.TryGetNextValue(out rockIndex, ref it));
                        }
                    }

                    SortAsteroidOrder(ref AsteroidOrder, Rocks.Bodies);
                    for (int n = 0; n < AsteroidOrder.Length; n++)
                    {
                        TryAsteroidPair(
                            i, Rocks.Bodies[AsteroidOrder[n]], mapW, mapH, dt, in tuning);
                    }
                }
            }

            /// <summary>
            /// Orders this ship's neighbor rocks by canonical XZ before separation.
            /// Each rock sees the shove the previous rock already wrote, so walk order
            /// is part of the result. Position matches across server and client.
            /// </summary>
            void SortAsteroidOrder(ref NativeList<int> order, NativeList<AsteroidTickBody> rocks)
            {
                for (int i = 1; i < order.Length; i++)
                {
                    int index = order[i];
                    int j = i - 1;
                    while (j >= 0 && AsteroidIsBefore(rocks[index], rocks[order[j]]))
                    {
                        order[j + 1] = order[j];
                        j--;
                    }

                    order[j + 1] = index;
                }
            }

            static bool AsteroidIsBefore(in AsteroidTickBody a, in AsteroidTickBody b)
            {
                const float Epsilon = 0.001f;
                if (a.Position.x < b.Position.x - Epsilon)
                    return true;
                if (a.Position.x > b.Position.x + Epsilon)
                    return false;
                if (a.Position.z < b.Position.z - Epsilon)
                    return true;
                if (a.Position.z > b.Position.z + Epsilon)
                    return false;
                if (a.Entity.Index != b.Entity.Index)
                    return a.Entity.Index < b.Entity.Index;
                return a.Entity.Version < b.Entity.Version;
            }

            void TryAsteroidPair(
                int shipIndex,
                AsteroidTickBody rock,
                float mapW,
                float mapH,
                float dt,
                in ContactTuning tuning)
            {
                ShipTickBody ship = Bodies[shipIndex];
                float3 shipPos = ship.Position + DeltaP[shipIndex];
                float3 offset = ToroidalMapEcs.ShortestOffsetXZ(rock.Position, shipPos, mapW, mapH);
                offset.y = 0f;
                // Broadphase only. The hit itself is the covering box, so a rock beside a
                // long hull (inside the nose-radius circle, outside the collider) is skipped.
                float broad = rock.Radius;
                if (ship.HasHullFootprint != 0)
                    broad += math.length(ship.HullHalfExtents);
                else
                    broad += ship.Radius;
                float distSq = offset.x * offset.x + offset.z * offset.z;
                bool mega = ship.PlowsRocks != 0;
                bool endNear = broad > 0f && distSq < broad * broad;
                // A fast step can clear a rock before the end pose. The sweep still counts
                // so a regular hull stops on the surface instead of tunneling.
                if (!endNear &&
                    !SegmentPassesNear(ship.PrePosition, shipPos, rock.Position, broad, mapW, mapH))
                    return;

                // This rock's resistance was already taken on an earlier tick. The server
                // destroys it in that ram. The client copy lives until HitRpc, so a second
                // bleed here is the jerk back onto the server velocity.
                if (BreaksActive && ClientRockBrokenOnEarlierTick(rock.Entity))
                    return;

                float3 vel = ship.Velocity + DeltaV[shipIndex];
                vel.y = 0f;

                if (!mega)
                {
                    var footprint = new GemCollectMath.HullCollectFootprint
                    {
                        HalfExtents = ship.HullHalfExtents,
                        Bevel = ship.HullBevel,
                        LocalCenter = ship.HullLocalCenter,
                    };
                    bool wasInContact = ship.InRockContact != 0;
                    float damage = AsteroidImpactDamage(ship, math.length(vel));
                    float rockMass = ShipCollisionImpulseLogic.ComputeBodyCollisionMass(
                        rock.Size, tuning.RockMassPerSize);
                    ShipCollisionImpulseLogic.AsteroidContactResult resolved =
                        ShipCollisionImpulseLogic.ResolveAsteroidContact(
                            vel, ship.PrePosition, shipPos, rock.Position, rock.Radius, ship.Radius,
                            ship.HasHullFootprint != 0, footprint, ship.Rotation,
                            ship.Mass, rockMass, tuning.Restitution, tuning.Friction,
                            ShipCollisionImpulseLogic.PushClosingSpeed(ship.ThrustStep), damage, rock.Health,
                            !wasInContact,
                            ShipRammingCollisionDamageSystem.ImpactMinClosingSpeed,
                            mapW, mapH, dt);
                    if (!resolved.Hit)
                        return;

                    // A remote punch-through that has not cleared the rock yet must not reflect.
                    // Predicted hulls clear this flag in the friction pass; remotes do not.
                    if (ship.Remote != 0 && ship.PunchThrough != 0)
                    {
                        TouchedRock[shipIndex] = 1;
                        return;
                    }

                    DeltaV[shipIndex] += resolved.Velocity - vel;
                    if (resolved.PunchThrough)
                    {
                        if (ship.HasRockContact != 0)
                        {
                            ship.PunchThrough = 1;
                            Bodies[shipIndex] = ship;
                        }

                        // The server ram measures speed after this bleed. Consume the rock on the
                        // client only when that slower hit still destroys it, so the one
                        // health/damage slowdown is the whole resistance on both sides.
                        if (BreaksActive
                            && TryAsteroidOverkill(ship, rock.Health, math.length(resolved.Velocity)))
                            NoteClientAsteroidBreak(rock.Entity, SimTick);
                    }
                    else
                    {
                        DeltaP[shipIndex] += resolved.DeltaPosition;
                    }

                    TouchedRock[shipIndex] = 1;
                    AsteroidContacts.Add(new ShipTickAsteroidContactElement
                    {
                        Ship = ship.Entity,
                        Asteroid = rock.Entity,
                        NormalShipFromOther = resolved.NormalShipFromRock,
                        ClosingSpeed = resolved.ClosingSpeed,
                    });
                    return;
                }

                float3 normal;
                bool sweptOnly = false;
                if (ship.HasHullFootprint != 0)
                {
                    var footprint = new GemCollectMath.HullCollectFootprint
                    {
                        HalfExtents = ship.HullHalfExtents,
                        Bevel = ship.HullBevel,
                        LocalCenter = ship.HullLocalCenter,
                    };
                    if (!GemCollectMath.TryCircleOverlapsHull(
                            rock.Position, rock.Radius, shipPos, ship.Rotation, footprint,
                            mapW, mapH, out normal, out _))
                    {
                        if (!GemCollectMath.HullReachesGem(
                                rock.Position, shipPos, ship.PrePosition, ship.Rotation, footprint,
                                rock.Radius, mapW, mapH))
                            return;
                        sweptOnly = true;
                        normal = new float3(0f, 0f, 1f);
                    }
                }
                else
                {
                    float dist = math.sqrt(math.max(distSq, 0f));
                    float reach = ship.Radius + rock.Radius;
                    if (dist >= reach)
                    {
                        if (!GemCollectMath.SegmentReachesPoint(
                                rock.Position, ship.PrePosition, shipPos, reach, mapW, mapH))
                            return;
                        sweptOnly = true;
                        normal = new float3(0f, 0f, 1f);
                    }
                    else
                    {
                        normal = dist > 1e-4f ? offset / dist : new float3(1f, 0f, 0f);
                    }
                }

                if (sweptOnly)
                {
                    float3 approachDir = vel;
                    approachDir.y = 0f;
                    if (math.lengthsq(approachDir) < 1e-8f)
                        return;
                    normal = -math.normalize(approachDir);
                }

                // A remote punch-through that has not cleared the rock yet must not reflect.
                if (ship.Remote != 0 && ship.PunchThrough != 0)
                {
                    TouchedRock[shipIndex] = 1;
                    return;
                }

                float closing = math.max(0f, -math.dot(vel, normal));
                // Once the center is past the rock the normal points along the velocity and
                // closing reads 0. Ram still needs the ship's own speed or the pass is a miss.
                if (closing < ShipRammingCollisionDamageSystem.ImpactMinClosingSpeed)
                {
                    float speed = math.length(new float2(vel.x, vel.z));
                    if (speed >= ShipRammingCollisionDamageSystem.ImpactMinClosingSpeed)
                        closing = speed;
                }

                TouchedRock[shipIndex] = 1;
                AsteroidContacts.Add(new ShipTickAsteroidContactElement
                {
                    Ship = ship.Entity,
                    Asteroid = rock.Entity,
                    NormalShipFromOther = normal,
                    ClosingSpeed = closing,
                });
            }

            /// <summary>
            /// True when <paramref name="point"/> comes within <paramref name="reach"/> of the
            /// segment from <paramref name="from"/> to <paramref name="to"/> on the torus.
            /// Used so a Titan that has already cleared a rock still counts the pass.
            /// </summary>
            static bool SegmentPassesNear(
                float3 from,
                float3 to,
                float3 point,
                float reach,
                float mapW,
                float mapH)
            {
                if (reach <= 0f)
                    return false;
                float3 seg = ToroidalMapEcs.ShortestOffsetXZ(from, to, mapW, mapH);
                seg.y = 0f;
                float3 toPoint = ToroidalMapEcs.ShortestOffsetXZ(from, point, mapW, mapH);
                toPoint.y = 0f;
                float segLenSq = math.lengthsq(seg);
                float t = segLenSq > 1e-8f ? math.saturate(math.dot(toPoint, seg) / segLenSq) : 0f;
                float3 miss = toPoint - seg * t;
                return math.lengthsq(miss) < reach * reach;
            }

            /// <summary>True when this rock's killing ram was already applied on an earlier tick.</summary>
            bool ClientRockBrokenOnEarlierTick(Entity rock)
            {
                if (!BrokenRocks.TryGetValue(rock, out uint brokenTick))
                    return false;
                return new NetworkTick(SimTick).TicksSince(new NetworkTick(brokenTick)) > 0;
            }

            /// <summary>Remembers the earliest tick that bled this rock. A later replay keeps that tick.</summary>
            void NoteClientAsteroidBreak(Entity rock, uint tick)
            {
                if (BrokenRocks.TryGetValue(rock, out uint existing)
                    && new NetworkTick(tick).TicksSince(new NetworkTick(existing)) >= 0)
                    return;

                BrokenRocks[rock] = tick;
            }

            /// <summary>
            /// Ram damage this hull would deal at <paramref name="currentSpeed"/>.
            /// Zero when the motor or ship state is missing. Used both to decide a
            /// punch-through and to scale how hard a surviving rock yields.
            /// </summary>
            static float AsteroidImpactDamage(in ShipTickBody ship, float currentSpeed)
            {
                return ship.CanRam != 0
                    ? ShipComponentRammingSuggestions.ComputeImpactDamage(ship.RamRating, currentSpeed, ship.RamCruise)
                    : 0f;
            }

            /// <summary>
            /// True when this first contact's ram damage exceeds the rock's health.
            /// Later ticks of the same push bounce instead, matching the old contact-enter rule.
            /// </summary>
            static bool TryAsteroidOverkill(in ShipTickBody ship, float asteroidHealth, float currentSpeed)
            {
                float damage = AsteroidImpactDamage(ship, currentSpeed);
                return damage > 0.01f && asteroidHealth < damage;
            }

            /// <summary>
            /// Planet and moon circles for remote hulls. Unity Physics does not move those
            /// kinematic ghosts, so the same wall reflect the predicted hull gets from the
            /// contact stream is applied here. Map size is the caller's resolved torus.
            /// </summary>
            /// <param name="elapsed">Moon orbit time of the tick being solved.</param>
            public void SolveRemoteWorldWalls(float mapW, float mapH, in ContactTuning tuning, double elapsed)
            {
                Walls.Clear();
                for (int p = 0; p < WallPlanets.Length; p++)
                {
                    WallPlanet planet = WallPlanets[p];
                    Walls.Add(new WorldWallBody
                    {
                        Position = planet.Position,
                        BodyRadius = planet.PlanetRadius,
                        ShieldRadius = 0f,
                        Owner = TeamId.None,
                        Mass = ShipCollisionImpulseLogic.ComputeBodyCollisionMass(
                            planet.Size, tuning.PlanetMassPerSize),
                    });
                    Walls.Add(new WorldWallBody
                    {
                        Position = planet.Position + PlanetGemMoonMath.GetMoonOrbitOffset(
                            planet.Size, planet.Level, planet.Home != 0, planet.PlanetId, elapsed),
                        BodyRadius = planet.MoonRadius,
                        ShieldRadius = planet.MoonShieldRadius,
                        Owner = planet.Owner,
                        Mass = ShipCollisionImpulseLogic.ComputeBodyCollisionMass(
                            planet.Size, tuning.MoonMassPerSize),
                        Velocity = PlanetOrbitMath.GetMoonOrbitalVelocity(
                            planet.Size, planet.Level, planet.PlanetId, elapsed),
                    });
                }

                for (int i = 0; i < Bodies.Length; i++)
                {
                    if (Bodies[i].Remote == 0 || Bodies[i].Write == 0)
                        continue;

                    TeamId team = Bodies[i].Team;
                    for (int w = 0; w < Walls.Length; w++)
                        TryWorldWall(i, Walls[w], team, mapW, mapH, in tuning);
                }
            }

            void TryWorldWall(
                int shipIndex,
                in WorldWallBody wall,
                TeamId team,
                float mapW,
                float mapH,
                in ContactTuning tuning)
            {
                bool hostileShield = wall.ShieldRadius > wall.BodyRadius
                                     && wall.Owner != TeamId.None
                                     && wall.Owner != team;
                float radius = hostileShield ? wall.ShieldRadius : wall.BodyRadius;
                float3 shipPos = Bodies[shipIndex].Position + DeltaP[shipIndex];
                float3 offset = ToroidalMapEcs.ShortestOffsetXZ(wall.Position, shipPos, mapW, mapH);
                offset.y = 0f;
                float reach = Bodies[shipIndex].Radius + radius;
                float distSq = offset.x * offset.x + offset.z * offset.z;
                if (distSq >= reach * reach || reach <= 0f)
                    return;

                float dist = math.sqrt(distSq);
                float3 normal = dist > 1e-4f ? offset / dist : new float3(1f, 0f, 0f);
                float3 vel = Bodies[shipIndex].Velocity + DeltaV[shipIndex];
                vel.y = 0f;
                float3 bounced = vel;
                float bounceScale = ShipCollisionImpulseLogic.WallBounceScale(
                    -math.dot(vel - wall.Velocity, normal),
                    ShipCollisionImpulseLogic.PushClosingSpeed(Bodies[shipIndex].ThrustStep));
                if (ShipCollisionImpulseLogic.ApplyShipVsStaticMassiveImpulse(
                        ref bounced, normal, Bodies[shipIndex].Mass, wall.Mass,
                        tuning.Restitution * bounceScale, wall.Velocity, tuning.Friction))
                    DeltaV[shipIndex] += bounced - vel;
                float depth = math.max(0f, reach - dist)
                              + ShipCollisionImpulseLogic.ShipShipDepenetrationSkin * bounceScale;
                depth = math.min(depth, ShipCollisionImpulseLogic.ShipShipTickMaxSeparation);
                DeltaP[shipIndex] += normal * depth;
            }

            /// <summary>
            /// Pose, velocity, and twist the solve left on one body. False when nothing touched
            /// it this tick. Map size is the caller's resolved torus.
            /// </summary>
            public bool ReadSolvedPose(
                int index,
                float dt,
                float mapW,
                float mapH,
                out float3 pos,
                out float3 vel,
                out float yaw)
            {
                ShipTickBody body = Bodies[index];
                float3 dp = DeltaP[index];
                dp.y = 0f;
                float dpLen = math.length(dp);
                // A fresh hit may rewind the whole step back to the surface. That rewind
                // is this tick's travel, which can exceed the planet separation cap.
                // Planet shoves still fit under the cap when the step was short.
                float3 traveled = ToroidalMapEcs.ShortestOffsetXZ(body.PrePosition, body.Position, mapW, mapH);
                traveled.y = 0f;
                float separationCap = math.length(traveled)
                    + ShipCollisionImpulseLogic.ShipShipTickMaxSeparation
                    + ShipCollisionImpulseLogic.ShipShipDepenetrationSkin;
                // Ship overlap uses the same small slide as planets. The bounce is the
                // velocity change. A multi-unit position shove is what snapped back.
                if (dpLen > separationCap)
                    dp *= separationCap / dpLen;

                pos = body.Position + dp;
                pos.y = 0f;
                pos = ToroidalMapEcs.Wrap(pos, mapW, mapH);

                vel = body.Velocity + DeltaV[index];
                vel.y = 0f;

                // The yaw rate was clamped per contact during the solve. Apply it once
                // here. The next drive slews the nose back toward the cursor.
                yaw = 0f;
                if (ShipContactCount[index] > 0)
                {
                    // One tick of yaw, even when several hulls hit at once. Scaling
                    // the cap by contact count spun the nose through a pileup.
                    float yawCap = math.radians(ShipCollisionImpulseLogic.ShipShipMaxYawDegrees);
                    yaw = math.clamp(SolveYaw[index] * dt, -yawCap, yawCap);
                }

                return math.lengthsq(dp) > 1e-8f
                    || math.lengthsq(DeltaV[index]) > 1e-6f
                    || math.abs(yaw) > 1e-5f;
            }

            /// <summary>
            /// Puts a solved hit on a remote motor, so the next motor step continues from the
            /// bounce. The live tick and a contact replay both land here.
            /// </summary>
            public void ApplyRemoteHit(
                ref ShipRemoteMotorState motor,
                int index,
                float3 pos,
                float3 vel,
                float yaw,
                float mapW,
                float mapH)
            {
                motor.Position = pos;
                motor.Velocity = vel;
                if (ShipHit[index] != 0)
                {
                    motor.Orbit.KnockedLoose = true;
                    motor.ShipHits++;
                }

                // The motor has to hold the twist too. Twisting only the drawn pose
                // put the nose back on the next motor step.
                if (math.abs(yaw) > 1e-5f)
                    motor.Rotation = math.mul(quaternion.RotateY(yaw), motor.Rotation);
                ShipRemoteMotorSystem.PublishDisplay(ref motor, mapW, mapH);
                motor.CorrectionVelocity = float3.zero;
                motor.StepPosX = 0f;
                motor.StepPosZ = 0f;
                motor.StepYaw = 0f;
                motor.StepVelX = 0f;
                motor.StepVelZ = 0f;
                bool transferred = math.lengthsq(DeltaV[index]) > 1e-6f;
                if (transferred)
                {
                    motor.HitPush = float3.zero;
                    // The impulse is the motor velocity now. Drop the stale speed
                    // blend so it cannot put the pre-hit velocity back. Drop the
                    // cruise error too: that offset still points at the path from
                    // before the hit, and flying it out is the forward catch-up.
                    motor.PendingPosError = float3.zero;
                    motor.PendingYawError = 0f;
                }
                else
                {
                    // Overlap slide only. Keep the same server point, shifted by the slide,
                    // so the cruise step does not push the hull back into the other ship.
                    float3 target = ToroidalMapEcs.Wrap(
                        Bodies[index].Position + motor.PendingPosError, mapW, mapH);
                    float3 remain = ToroidalMapEcs.ShortestOffsetXZ(pos, target, mapW, mapH);
                    remain.y = 0f;
                    motor.PendingPosError = remain;
                }

                // Velocity or slide. A pre-contact sample must not blend the old
                // direction back through the shove. A newer sample still flies a real gap.
                motor.PendingVelError = float3.zero;
                motor.CorrectionTrustTick = motor.IntegratedTick;
                if (ShipContactCount[index] > 0)
                    motor.ShipContactTick = motor.IntegratedTick;
            }

            /// <summary>
            /// Remotes are not in the Simulate friction pass, so the next motor step would
            /// never see the rock normal. Punch-through stays clear of that stick until the
            /// hull leaves the rock.
            /// </summary>
            /// <returns><paramref name="contact"/> as this tick's solve leaves it.</returns>
            public ShipAsteroidContactState RemoteRockContact(int shipIndex, ShipAsteroidContactState contact)
            {
                bool touched = shipIndex < TouchedRock.Length && TouchedRock[shipIndex] != 0;
                if (!touched)
                    return default;

                if (contact.PunchThrough != 0)
                {
                    contact.InContact = 0;
                    return contact;
                }

                Entity ship = Bodies[shipIndex].Entity;
                float3 normal = new float3(0f, 0f, 1f);
                for (int c = AsteroidContacts.Length - 1; c >= 0; c--)
                {
                    if (AsteroidContacts[c].Ship != ship)
                        continue;
                    normal = AsteroidContacts[c].NormalShipFromOther;
                    break;
                }

                normal.y = 0f;
                contact.InContact = 1;
                contact.OutwardNormal = math.lengthsq(normal) > 1e-8f ? math.normalize(normal) : new float3(0f, 0f, 1f);
                return contact;
            }
        }
    }
}
