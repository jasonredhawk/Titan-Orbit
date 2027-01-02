using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.Entities;
using TitanOrbit.Generation;
using TitanOrbit.NetCode;
using TitanOrbit.Shared;
using TitanOrbit.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Client-only: Instantiates parked troop-escort meshes from ghosted
    /// <see cref="PeopleEscortVitalElement"/> + ship pose. Same cheap model as
    /// attack / defense / mining drones — no escort ghosts, pose is
    /// <see cref="PeopleTransportMath.EvaluateEscortSwarmPose"/>.
    /// In-flight seats are the hop VFX, not this presenter.
    /// When the owning ship explodes, the server releases those escorts as space
    /// drops. This presenter drops the parked meshes so the transport VFX can
    /// take over. Hull chunks still use the death word on the ship ghost.
    /// </summary>
    [DefaultExecutionOrder(67020)]
    public sealed class PeopleTransportEscortPresenter : MonoBehaviour
    {
        const float RemoteVisualRange = 48f;
        const float LiftY = 0.28f;
        /// <summary>At most 12 orbs, and only when the parked layout changes.</summary>
        const int MaxSpawnsPerFrame = 12;

        struct PackedSeat
        {
            public byte SeatId;
            public float Amount;
            public float Health;
        }

        struct SlotVisual
        {
            public byte SeatId;
            public float Amount;
            public GameObject Instance;
        }

        sealed class ShipEscortGroup
        {
            public int NetworkId;
            /// <summary>Ship team. Cosmetic tracers skip same-team orbs (server escort scan does too).</summary>
            public byte Team;
            public readonly List<SlotVisual> Visuals = new List<SlotVisual>(12);
            public int LayoutFingerprint = int.MinValue;
            /// <summary>Last presentation hull used so Instantiates-skip can carry orbs with the ship.</summary>
            public Vector3 LastShipPos;
            public bool HasLastShipPos;
            /// <summary>
            /// Trail stepped from the drawn hull, not the ghost origin. Drives remote ships and
            /// the own ship in idle theatrical. While the own ship is predicted this only copies
            /// the trail on screen, so theatrical continues from it.
            /// </summary>
            public float3 PresentationOrigin;
            public float3 PresentationHeading;
            public bool HasPresentationFormation;
            /// <summary>Motor tick the own-ship trail was last stepped to. 0 while it is predicted.</summary>
            public uint TrailTick;
        }

        static PeopleTransportEscortPresenter s_Instance;

        readonly Dictionary<int, ShipEscortGroup> _groups = new Dictionary<int, ShipEscortGroup>(8);
        readonly List<int> _aliveIds = new List<int>(8);
        readonly List<int> _removeIds = new List<int>(8);
        readonly List<SlotVisual> _visualsScratch = new List<SlotVisual>(12);

        World _cachedQueryWorld;
        EntityQuery _shipQuery;
        bool _queriesCreated;
        int _spawnsThisFrame;

        public static PeopleTransportEscortPresenter Active => s_Instance;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
#if UNITY_SERVER && !UNITY_EDITOR
            return;
#else
            if (TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation() == false)
                return;
            if (FindAnyObjectByType<PeopleTransportEscortPresenter>() != null)
                return;
            var go = new GameObject("PeopleTransportEscortPresenter");
            DontDestroyOnLoad(go);
            go.AddComponent<PeopleTransportEscortPresenter>();
#endif
        }

        void Awake()
        {
            if (s_Instance != null && s_Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            s_Instance = this;
        }

        void OnDestroy()
        {
            if (s_Instance == this)
                s_Instance = null;
            DisposeQueries();
            ClearAll();
        }

        void LateUpdate()
        {
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;

            // [TITAN-ORBIT] Moon-dock land-prepare Instantiates can raise ShouldSkipShipEntityQueries.
            // Fully landed: drop parked orbs (orbit menu owns that state). Still approaching:
            // carry them with the hull so they do not freeze in orbit.
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
            {
                if (IsLocalShipFullyMoonLanded())
                    HideLocalGroup();
                else
                    CarryExistingGroupsWithLocalHull();
                return;
            }
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return;

            if (PlanetGemMoonOrbitClock.TryGetElapsedSeconds(out double elapsed, includeTickFraction: true))
                DroneSwarmSimTime.Publish(elapsed);
            double timeSeconds = DroneSwarmSimTime.ResolveOrFallback(Time.time);

            World world = ResolveShipWorld();
            if (world == null || !world.IsCreated)
                return;
            EnsureQueries(world);
            if (!_queriesCreated)
                return;

            var em = world.EntityManager;
            _spawnsThisFrame = 0;
            _aliveIds.Clear();

            using var ships = _shipQuery.ToEntityArray(Unity.Collections.Allocator.Temp);
            int localId = EcsGameBridge.GetLocalNetworkId();
            Vector3 localPos = Vector3.zero;
            bool haveLocal = localId > 0 && TryGetShipPresentation(
                em, Entity.Null, localId, out localPos, out _, out _);

            for (int s = 0; s < ships.Length; s++)
            {
                Entity ship = ships[s];
                if (!em.HasComponent<ShipState>(ship) ||
                    !em.HasComponent<GhostOwner>(ship))
                    continue;

                var shipState = em.GetComponentData<ShipState>(ship);
                int netId = em.GetComponentData<GhostOwner>(ship).NetworkId;
                if (netId == 0)
                    continue;

                // Death: drop parked meshes. The server space-drop VFX is the troop that remains.
                // Do this before the moon-dock and range culls, which still delete escorts
                // that are simply not drawn.
                if (shipState.IsDead)
                {
                    ExplodeParkedEscorts(ship, em);
                    continue;
                }

                if (shipState.AwaitingTeamSelection)
                    continue;

                // Parked troop orbs vanish with the hull once this ship is fully moon-docked.
                // In-flight hops stay on PeopleTransportVfxDriver. Other ships keep their escorts.
                if (ShipMoonDockState.IsFullyLandedOnMoon(em, ship))
                    continue;

                if (!TryGetShipPresentation(em, ship, netId, out Vector3 pos, out Quaternion rot, out float scale))
                    continue;

                if (haveLocal && netId != localId)
                {
                    float dist = DroneSwarmLogic.ToroidalDistanceXZ(
                        localPos.x, localPos.z, pos.x, pos.z, mapW, mapH);
                    if (dist > RemoteVisualRange)
                        continue;
                }

                _aliveIds.Add(netId);
                TickShipGroup(
                    em, ship, netId, localId, shipState.Team, pos, rot, scale, timeSeconds, mapW, mapH);
            }

            _removeIds.Clear();
            foreach (var kv in _groups)
            {
                if (!_aliveIds.Contains(kv.Key))
                    _removeIds.Add(kv.Key);
            }

            for (int i = 0; i < _removeIds.Count; i++)
                DestroyGroup(_removeIds[i]);
        }

        void TickShipGroup(
            EntityManager em,
            Entity ship,
            int netId,
            int localId,
            TeamId team,
            Vector3 pos,
            Quaternion rot,
            float scale,
            double timeSeconds,
            float mapW,
            float mapH)
        {
            CollectParkedSeats(em, ship, netId, out var seats, out int fingerprint);
            if (!_groups.TryGetValue(netId, out var group))
            {
                group = new ShipEscortGroup { NetworkId = netId };
                _groups[netId] = group;
            }

            group.Team = (byte)team;

            PeopleTransportEscortLogic.GetEscortHullExtents(em, ship, scale, out float extX, out float extZ);
            float3 heading = float3.zero;
            float3 formationOrigin = float3.zero;
            byte centerSeeded = 0;
            if (em.HasComponent<ShipKinematics>(ship))
            {
                var kin = em.GetComponentData<ShipKinematics>(ship);
                heading = kin.FormationHeading;
                formationOrigin = kin.FormationOrigin;
                centerSeeded = kin.FormationCenterSeeded;
            }

            float3 presentPlanar = new float3(pos.x, 0f, pos.z);
            float3 simPos = presentPlanar;
            if (em.HasComponent<LocalTransform>(ship))
                simPos = em.GetComponentData<LocalTransform>(ship).Position;
            // Owned hull: ghost origin is stepped with prediction, same trail the owner sees.
            // Remote hull: that ghost origin is a snapshot clock and shuttles the pack.
            // Step the same lag here from the drawn pose so other ships ease the same way.
            // Idle theatrical: the server flies the owned hull, so it takes the remote path too.
            bool isOwn = localId > 0 && netId == localId;
            bool ownerPredicted = isOwn && !ShipRemoteMotorSystem.IsFlyingOwnHull(em, ship);
            float3 center;
            float3 faceHeading;
            if (ownerPredicted)
            {
                PeopleTransportMath.ResolveVisualFormation(
                    true,
                    presentPlanar,
                    simPos,
                    formationOrigin,
                    centerSeeded,
                    heading,
                    mapW,
                    mapH,
                    out center,
                    out faceHeading);
                group.PresentationOrigin = center;
                group.PresentationHeading = faceHeading;
                group.HasPresentationFormation = true;
                group.TrailTick = 0;
            }
            else
            {
                float trailDt = isOwn
                    ? OwnTrailSeconds(group, em.GetComponentData<ShipRemoteMotorState>(ship).IntegratedTick)
                    : math.min(0.1f, math.max(0f, Time.deltaTime));
                StepRemotePresentationFormation(group, presentPlanar, rot, mapW, mapH, trailDt);
                center = group.PresentationOrigin;
                faceHeading = group.PresentationHeading;
            }

            if (group.LayoutFingerprint != fingerprint)
                SyncVisuals(group, seats, fingerprint, team, faceHeading, rot);

            quaternion shipRot = rot;
            for (int i = 0; i < group.Visuals.Count; i++)
            {
                var vis = group.Visuals[i];
                if (vis.Instance == null)
                    continue;

                // Closed-form home is wrapped sim. The hull pose is presentation (moon cinematic
                // may sit on the surface). Shortest toroidal offset onto that hull — never a
                // display-tile unwrap, and never flatten to world Y=0.28 (that parks orbs inside
                // the planet while the camera is on the moon).
                float3 home = PeopleTransportMath.EvaluateEscortSwarmPose(
                    center, shipRot, extX, extZ, vis.SeatId, vis.Amount, netId,
                    timeSeconds, mapW, mapH, faceHeading);
                Vector3 offset = DroneSwarmLogic.ToroidalOffsetXZ(
                    new Vector3(presentPlanar.x, 0f, presentPlanar.z),
                    new Vector3(home.x, 0f, home.z),
                    mapW, mapH);
                Vector3 display = pos + offset;
                display.y = pos.y + LiftY;
                vis.Instance.transform.position = display;
                float3 face = PeopleTransportMath.ResolveFormationForward(shipRot, faceHeading);
                vis.Instance.transform.rotation = DroneSwarmPositioning.SlerpIdleFacing(
                    vis.Instance.transform.rotation,
                    new Vector3(face.x, 0f, face.z),
                    Time.deltaTime);
                float hp = ReadSeatHealth(seats, vis.SeatId);
                PeopleTransportNameplate.Sync(vis.Instance, netId, vis.Amount, hp);
            }

            group.LastShipPos = pos;
            group.HasLastShipPos = true;
        }

        /// <summary>
        /// Same position and heading lag the server steps onto <see cref="ShipKinematics"/>,
        /// driven by the remote hull already on screen. A wrap or respawn is farther than
        /// <see cref="PeopleTransportMath.EscortPositionLagSnap"/>, so the pack snaps
        /// onto the hull instead of crossing the map.
        /// </summary>
        static void StepRemotePresentationFormation(
            ShipEscortGroup group,
            float3 hull,
            quaternion hullRot,
            float mapW,
            float mapH,
            float dt)
        {
            if (!group.HasPresentationFormation)
            {
                group.PresentationOrigin = hull;
                group.PresentationHeading = PeopleTransportMath.ResolveFormationForward(hullRot, float3.zero);
                group.HasPresentationFormation = true;
                return;
            }

            group.PresentationOrigin = PeopleTransportMath.StepEscortFormationOrigin(
                group.PresentationOrigin, hull, mapW, mapH, dt);
            group.PresentationHeading = PeopleTransportMath.StepEscortFormationHeading(
                group.PresentationHeading, hullRot, dt);
        }

        /// <summary>
        /// Trail time for the own ship in idle theatrical, in whole motor ticks. The hull only
        /// moves on those ticks and the camera is locked to it, so easing the pack on the
        /// frames in between would shimmer against a hull that is standing still.
        /// </summary>
        static float OwnTrailSeconds(ShipEscortGroup group, uint motorTick)
        {
            int ticks = group.TrailTick == 0
                ? 1
                : new NetworkTick(motorTick).TicksSince(new NetworkTick(group.TrailTick));
            group.TrailTick = motorTick;
            return math.clamp(ticks, 0, 6) / (float)TitanOrbitServerTickRateSystem.SimulationHz;
        }

        /// <summary>
        /// Lagged seat frame for a hull drawn from the remote motor, after parked escorts have
        /// been posed this session. In-flight hops and equipment drones read it, so they share
        /// the trail of the orbs on screen. Both run before this presenter, so the own ship's
        /// frame is carried by the hull's move since then. Without that they sit one frame
        /// behind a hull the camera is locked to. Other ships ease every frame, not every tick,
        /// so carrying theirs would overshoot on a tick and step back on the frame after it.
        /// </summary>
        public static bool TryGetVisualFormation(
            int networkId, float mapW, float mapH, out float3 center, out float3 heading)
        {
            center = default;
            heading = default;
            if (s_Instance == null || networkId <= 0)
                return false;
            if (!s_Instance._groups.TryGetValue(networkId, out var group) || !group.HasPresentationFormation)
                return false;
            center = group.PresentationOrigin;
            heading = group.PresentationHeading;
            if (group.HasLastShipPos && ShipDisplayPose.HasLocalPose &&
                networkId == EcsGameBridge.GetLocalNetworkId())
            {
                Vector3 hull = ShipDisplayPose.LocalPosition;
                center = PeopleTransportMath.ApplyFormationLag(
                    new float3(hull.x, 0f, hull.z), group.LastShipPos, group.PresentationOrigin, 1, mapW, mapH);
            }

            return true;
        }

        /// <summary>
        /// No ECS gather. Slides already-spawned orbs by the local hull delta so a moon-dock
        /// Instantiates hold cannot leave the swarm at last orbit pose.
        /// </summary>
        void CarryExistingGroupsWithLocalHull()
        {
            if (!ShipDisplayPose.HasLocalPose)
                return;

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (localId <= 0 || !_groups.TryGetValue(localId, out var group) || !group.HasLastShipPos)
                return;

            Vector3 now = ShipDisplayPose.LocalPosition;
            Vector3 delta = now - group.LastShipPos;
            if (delta.sqrMagnitude < 0.0000001f)
                return;

            for (int i = 0; i < group.Visuals.Count; i++)
            {
                var vis = group.Visuals[i];
                if (vis.Instance == null)
                    continue;
                vis.Instance.transform.position += delta;
            }

            group.LastShipPos = now;
        }

        static bool IsLocalShipFullyMoonLanded()
        {
            return EcsGameBridge.TryGetLocalShipMoonDockState(out var dock) && dock.IsFullyLanded;
        }

        void HideLocalGroup()
        {
            int localId = EcsGameBridge.GetLocalNetworkId();
            if (localId > 0)
                DestroyGroup(localId);
        }

        readonly List<PackedSeat> _seatsScratch = new List<PackedSeat>(12);

        void CollectParkedSeats(
            EntityManager em,
            Entity ship,
            int networkId,
            out List<PackedSeat> seats,
            out int fingerprint)
        {
            _seatsScratch.Clear();
            seats = _seatsScratch;

            int people = 0;
            int chunk = 1;
            bool haveShip = em.HasComponent<ShipState>(ship);
            if (haveShip)
            {
                var shipState = em.GetComponentData<ShipState>(ship);
                people = shipState.CurrentPeople;
                chunk = ResolveDisplayChunk(em, ship, in shipState, networkId);
            }

            if (em.HasBuffer<PeopleEscortVitalElement>(ship))
            {
                var buf = em.GetBuffer<PeopleEscortVitalElement>(ship);
                for (int i = 0; i < buf.Length; i++)
                {
                    var v = buf[i];
                    if (v.InFlight != 0 || v.Amount <= 0)
                        continue;
                    _seatsScratch.Add(new PackedSeat
                    {
                        SeatId = v.SeatId,
                        Amount = v.Amount,
                        Health = v.Health,
                    });
                }
            }

            // Ghost Amount can lag CurrentPeople on a dedicated client. When the parked
            // count still matches the pack, raise a stale amount so the orb grows as
            // people land. Never shrink a seat the server already packed larger.
            if (haveShip && _seatsScratch.Count > 0)
            {
                int expect = PeopleTransportMath.GetEscortSlotCount(people, chunk);
                if (expect == _seatsScratch.Count)
                {
                    for (int i = 0; i < _seatsScratch.Count; i++)
                    {
                        var seat = _seatsScratch[i];
                        int amount = PeopleTransportMath.GetEscortSlotAmount(people, chunk, i);
                        if (amount <= seat.Amount)
                            continue;
                        // The bar divides by the max for this amount. Grow HP by the same
                        // step (the server keeps the ratio too), or a healthy seat reads hurt.
                        seat.Health *= PeopleTransportMath.ComputeMaxHealth(amount) /
                                       PeopleTransportMath.ComputeMaxHealth(seat.Amount);
                        seat.Amount = amount;
                        _seatsScratch[i] = seat;
                    }
                }
            }

            // Predicted local ships used to omit escort vitals. CurrentPeople is always
            // ghosted — pack the same ≤12 growing orbs so cargo still shows.
            if (_seatsScratch.Count == 0 && haveShip && people > 0)
            {
                int count = PeopleTransportMath.GetEscortSlotCount(people, chunk);
                for (int i = 0; i < count; i++)
                {
                    int amount = PeopleTransportMath.GetEscortSlotAmount(people, chunk, i);
                    if (amount <= 0)
                        continue;
                    _seatsScratch.Add(new PackedSeat
                    {
                        SeatId = (byte)i,
                        Amount = amount,
                        Health = PeopleTransportMath.ComputeMaxHealth(amount),
                    });
                }
            }

            fingerprint = Fingerprint(_seatsScratch);
        }

        /// <summary>
        /// Pack size the parked orbs should grow toward. Server latches
        /// <c>shipLevel × planetLevel</c> (troop-commander bonus included). Clients
        /// recompute that from the orbit planet because the latch is not ghosted.
        /// </summary>
        static int ResolveDisplayChunk(
            EntityManager em,
            Entity ship,
            in ShipState shipState,
            int networkId)
        {
            int shipLevel = math.max(1, shipState.ShipLevel);
            int planetLevel = 1;
            if (em.HasComponent<ShipOrbitState>(ship))
            {
                int planetId = em.GetComponentData<ShipOrbitState>(ship).OrbitPlanetId;
                if (planetId != 0 &&
                    EcsGameBridge.TryGetPlanetPoseByPlanetId(planetId, out _, out _, out var planet))
                    planetLevel = math.max(1, planet.PlanetLevel);
            }

            int raw = PeopleTransportMath.GetTransferChunk(shipLevel, planetLevel);
            bool topTroop = ShipTopOfTeamRoles.IsTransporter(shipState.Team, networkId);
            return TeamCommandRoleRules.ScaleTransferChunk(raw, topTroop);
        }

        /// <summary>
        /// Keep meshes that still have a seat. Destroy/create only the delta — a full
        /// wipe respawned every orb at the prefab's upright pose and they all spun back.
        /// </summary>
        void SyncVisuals(
            ShipEscortGroup group,
            List<PackedSeat> seats,
            int fingerprint,
            TeamId team,
            float3 formationHeading,
            Quaternion shipRot)
        {
            _visualsScratch.Clear();
            bool spawnedAll = true;
            Quaternion seedFacing = SeedEscortFacing(formationHeading, shipRot);

            for (int i = 0; i < seats.Count; i++)
            {
                var seat = seats[i];
                int existing = FindVisualIndex(group.Visuals, seat.SeatId);
                if (existing >= 0)
                {
                    var vis = group.Visuals[existing];
                    if (vis.Instance != null && !Mathf.Approximately(vis.Amount, seat.Amount))
                    {
                        PeopleTransportVisualApplier.ApplyAmountScale(vis.Instance, seat.Amount);
                        vis.Amount = seat.Amount;
                    }

                    _visualsScratch.Add(vis);
                    if (existing != group.Visuals.Count - 1)
                    {
                        group.Visuals[existing] = group.Visuals[group.Visuals.Count - 1];
                    }

                    group.Visuals.RemoveAt(group.Visuals.Count - 1);
                    continue;
                }

                if (_spawnsThisFrame >= MaxSpawnsPerFrame)
                {
                    spawnedAll = false;
                    break;
                }

                var go = PeopleTransportVisualApplier.CreateVisual(null, seat.Amount, team);
                if (go == null)
                    continue;
                go.name = "PeopleTransportEscort";
                go.transform.rotation = seedFacing;
                _spawnsThisFrame++;
                _visualsScratch.Add(new SlotVisual
                {
                    SeatId = seat.SeatId,
                    Amount = seat.Amount,
                    Instance = go,
                });
            }

            for (int i = 0; i < group.Visuals.Count; i++)
            {
                if (group.Visuals[i].Instance != null)
                    Destroy(group.Visuals[i].Instance);
            }

            group.Visuals.Clear();
            for (int i = 0; i < _visualsScratch.Count; i++)
                group.Visuals.Add(_visualsScratch[i]);
            _visualsScratch.Clear();
            group.LayoutFingerprint = spawnedAll ? fingerprint : int.MinValue;
        }

        static int FindVisualIndex(List<SlotVisual> visuals, byte seatId)
        {
            for (int i = 0; i < visuals.Count; i++)
            {
                if (visuals[i].SeatId == seatId)
                    return i;
            }

            return -1;
        }

        static Quaternion SeedEscortFacing(float3 formationHeading, Quaternion shipRot)
        {
            float3 face = PeopleTransportMath.ResolveFormationForward(shipRot, formationHeading);
            if (math.lengthsq(face) < 1e-4f)
                return Quaternion.identity;
            return Quaternion.LookRotation(new Vector3(face.x, 0f, face.z), Vector3.up);
        }

        static int Fingerprint(List<PackedSeat> seats)
        {
            unchecked
            {
                int fp = 17;
                for (int i = 0; i < seats.Count; i++)
                {
                    fp = fp * 31 + seats[i].SeatId;
                    fp = fp * 31 + (int)seats[i].Amount;
                }

                return fp;
            }
        }

        static float ReadSeatHealth(List<PackedSeat> seats, byte seatId)
        {
            for (int i = 0; i < seats.Count; i++)
            {
                if (seats[i].SeatId == seatId)
                    return seats[i].Health;
            }

            return -1f;
        }

        bool TryGetShipPresentation(
            EntityManager em,
            Entity shipEntity,
            int networkId,
            out Vector3 position,
            out Quaternion rotation,
            out float scale)
        {
            position = default;
            rotation = Quaternion.identity;
            scale = 1f;

            int localId = EcsGameBridge.GetLocalNetworkId();
            bool isLocal = localId > 0 && networkId == localId;
            if (isLocal && ShipDisplayPose.HasLocalPose)
            {
                position = ShipDisplayPose.LocalPosition;
                rotation = ShipDisplayPose.LocalRotation;
            }
            else if (shipEntity != Entity.Null &&
                     GhostPresentationTransformCache.TryGetShip(shipEntity, out var snap))
            {
                position = (Vector3)snap.Position;
                rotation = (Quaternion)snap.Rotation;
            }
            else if (EcsGameBridge.TryGetShipSimTransformByNetworkId(networkId, out var lt))
            {
                position = (Vector3)lt.Position;
                rotation = (Quaternion)lt.Rotation;
                scale = lt.Scale > 0.01f ? lt.Scale : 1f;
                return true;
            }
            else
            {
                return false;
            }

            if (shipEntity != Entity.Null && em.HasComponent<LocalTransform>(shipEntity))
            {
                float s = em.GetComponentData<LocalTransform>(shipEntity).Scale;
                if (s > 0.01f)
                    scale = s;
            }

            return true;
        }

        /// <summary>
        /// Join-safe parked escort spheres for cosmetic tracers.
        /// Team and owner must be set — a zero team makes the cannon beam and tracers
        /// treat the orb as hostile and stop on the shooter's own troop drones.
        /// </summary>
        public static void AppendBulletObstacles(List<BulletCosmeticHitQuery.Obstacle> into)
        {
            if (into == null || s_Instance == null)
                return;

            foreach (var kv in s_Instance._groups)
            {
                var group = kv.Value;
                for (int i = 0; i < group.Visuals.Count; i++)
                {
                    var vis = group.Visuals[i];
                    if (vis.Instance == null || vis.Amount <= 0.01f)
                        continue;
                    Vector3 p = vis.Instance.transform.position;
                    into.Add(new BulletCosmeticHitQuery.Obstacle
                    {
                        Kind = BulletCosmeticHitQuery.ObstacleKind.Transport,
                        SourceEntity = Entity.Null,
                        LogicalCenter = new float3(p.x, 0f, p.z),
                        Radius = PeopleTransportMath.GetEscortHitRadius(vis.Amount),
                        TeamOrOwnership = group.Team,
                        OwnerNetworkId = group.NetworkId,
                    });
                }
            }
        }

        /// <summary>
        /// Range cull, moon dock, and team select. Ship death uses the same destroy —
        /// the troops stay in the match as server space drops, not as flying meshes.
        /// </summary>
        void DestroyGroup(int netId)
        {
            if (!_groups.TryGetValue(netId, out var group))
                return;
            for (int i = 0; i < group.Visuals.Count; i++)
            {
                if (group.Visuals[i].Instance != null)
                    Destroy(group.Visuals[i].Instance);
            }

            _groups.Remove(netId);
        }

        /// <summary>
        /// Drop every parked escort mesh on a dying ship. Idempotent: the group is
        /// removed on the first call, so the hull breakup and this presenter can both
        /// ask in the same frame. The troops themselves stay in the match as server
        /// space drops. In-flight hops are not in this group.
        /// </summary>
        public static void ExplodeParkedEscorts(Entity ship, EntityManager em)
        {
            if (s_Instance == null || ship == Entity.Null || !em.Exists(ship))
                return;
            if (!em.HasComponent<ShipState>(ship) || !em.GetComponentData<ShipState>(ship).IsDead)
                return;
            if (!em.HasComponent<GhostOwner>(ship))
                return;

            int netId = em.GetComponentData<GhostOwner>(ship).NetworkId;
            if (netId == 0)
                return;
            s_Instance.ExplodeGroup(netId, ship, em);
        }

        void ExplodeGroup(int netId, Entity ship, EntityManager em)
        {
            _ = ship;
            _ = em;
            DestroyGroup(netId);
        }

        void ClearAll()
        {
            _removeIds.Clear();
            foreach (var key in _groups.Keys)
                _removeIds.Add(key);
            for (int i = 0; i < _removeIds.Count; i++)
                DestroyGroup(_removeIds[i]);
        }

        void EnsureQueries(World world)
        {
            if (world == null || !world.IsCreated)
                return;
            if (_queriesCreated && _cachedQueryWorld == world)
                return;

            DisposeQueries();
            _shipQuery = world.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<GhostOwner>());
            _cachedQueryWorld = world;
            _queriesCreated = true;
        }

        static World ResolveShipWorld()
        {
            World viz = EcsGameBridge.GetVisualizationWorld();
            if (viz != null && viz.IsCreated)
                return viz;
            if (EcsGameBridge.IsLocalHost() &&
                EcsGameBridge.ServerWorld != null &&
                EcsGameBridge.ServerWorld.IsCreated)
                return EcsGameBridge.ServerWorld;
            return EcsGameBridge.ClientWorld;
        }

        void DisposeQueries()
        {
            if (_queriesCreated && _cachedQueryWorld != null && _cachedQueryWorld.IsCreated)
            {
                if (_shipQuery != default)
                    _shipQuery.Dispose();
            }

            _shipQuery = default;
            _queriesCreated = false;
            _cachedQueryWorld = null;
        }
    }
}
