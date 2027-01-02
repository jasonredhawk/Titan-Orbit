using System.Collections.Generic;
using TitanOrbit.Audio;
using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.Entities;
using TitanOrbit.Generation;
using TitanOrbit.Diagnostics;
using TitanOrbit.NetCode;
using TitanOrbit.Shared;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Owns people-transport GameObject VFX (load / unload) and the arrive transfer SFX.
    /// <para>
    /// Server remains authoritative: non-ghost transport entities move, take bullet hits, and
    /// deliver people. This driver Instantiates cosmetic spheres from
    /// <see cref="PeopleTransportSpawnRpc"/> and end poses (Consumed / Destroyed / Returned).
    /// Load / unload hops use the same drone formation step as the server
    /// (<c>PeopleTransportEscortLogic.StepTroopDrone</c>). A load that opens a new
    /// escort slot joins that seeded seat. A load that only tops up cargo homes on
    /// the parked capsule it is joining. An unload then advances from its slot to
    /// the planet. If that planet is captured while it is still under 49% troops,
    /// the sphere keeps unloading. Otherwise it rejoins the slot.
    /// </para>
    /// <para>
    /// On <see cref="PeopleTransportPoseStatus.Consumed"/> we play the people transfer one-shot
    /// through <see cref="AudioManager"/> (pitch scales with N / <see cref="Flight.Amount"/>),
    /// matching the legacy NGO ClientRpc timing that fired on delivery — not on spawn.
    /// </para>
    /// <para>
    /// Windows-safe: no map-body <c>ToEntityArray</c>, Instantiates 1/frame after settle.
    /// Cosmetic turret barrels read planet-bound landings from <see cref="CopyAimFlights"/>.
    /// The corner map reads the same flight list from <see cref="CopyMinimapTroops"/> —
    /// one dot per sphere already in the air, with no extra ghosts or RPCs.
    /// </para>
    /// </summary>
    [DefaultExecutionOrder(66200)]
    public class PeopleTransportVfxDriver : MonoBehaviour
    {
        /// <summary>
        /// One planet-bound landing flight for cosmetic turret lead aim.
        /// Seated escorts and planet→ship loads are not included.
        /// </summary>
        public struct AimFlightSample
        {
            /// <summary>Display-space world position of the VFX sphere.</summary>
            public float3 DisplayPos;

            /// <summary>Last server planar velocity (world units/sec) for lead aim.</summary>
            public float3 Velocity;

            /// <summary>Owning team as byte (cast to <see cref="TeamId"/>).</summary>
            public byte Team;
        }

        /// <summary>
        /// One troop sphere the minimap may draw. Logical XZ is the wrapped map
        /// position (same space as ship blips), not the display-tile mesh position.
        /// </summary>
        public struct MinimapTroopSample
        {
            /// <summary>Canonical map position after wrap. Y is unused.</summary>
            public float3 LogicalPos;

            /// <summary>Owning team as a byte (cast to <see cref="TeamId"/>).</summary>
            public byte Team;

            /// <summary>
            /// Server sequence. The minimap uses this to skip a second dot when the
            /// same hop also arrived in the full-map position packet.
            /// </summary>
            public uint Sequence;
        }

        /// <summary>One space-dropped pod a wing tractor is pulling this frame.</summary>
        public struct TroopTractorBeamSample
        {
            public float3 LogicalPos;
            public int ShipNetworkId;
            public int WingIndex;
            public byte Team;
            public float Amount;
        }

        /// <summary>One active cosmetic flight keyed by server <see cref="PeopleTransportState.Sequence"/>.</summary>
        struct Flight
        {
            public GameObject Go;
            public uint Sequence;
            public float3 LogicalPos;
            /// <summary>Baked endpoint from the spawn RPC (ship hull or planet surface).</summary>
            public float3 BakedTarget;
            public float3 Velocity;
            public byte IsLoad;
            public int SourcePlanetId;
            public int TargetPlanetId;
            public int TargetShipNetworkId;
            /// <summary>Seeded escort seat. 255 = unknown (fly the ship-center fallback).</summary>
            public byte SeatId;
            /// <summary>Planet owner latched at spawn (255 = unknown). Capture flips this and recalls.</summary>
            public byte TargetOwnerAtSpawn;
            public float Amount;
            public float CruiseSpeed;
            public byte Team;
            public float RemainingLifetime;
            public float3 HopSpawnPos;
            public float HopSpawnTime;
            public bool Returning;
            public int TileK;
            public int TileM;
            public bool LeavePopupShown;
            /// <summary>True after the load flight turned around (ship left orbit) and +N was shown.</summary>
            public bool ReturnPopupShown;
            /// <summary>True after at least one Active pose RPC — suppress local arrive guesses.</summary>
            public bool HasServerPose;

            /// <summary>Aft jet — shown while this flight is moving.</summary>
            public PeopleTransportThruster Thruster;

            /// <summary>Live HP from pose RPC; negative until the first health-bearing pose.</summary>
            public float Health;

            public float3 FormationOffset;
            public float3 FormationVelocity;
            public float3 FormationPrevIdle;
            public byte FormationReady;
            public byte FormationAnchor;
            public float LastFormationClock;
            public bool HasFormationClock;
            /// <summary>Space drop was tractor-pulled last step. Letting go holds position.</summary>
            public bool WasTractorPulled;
            /// <summary>Hull already swapped to the grey skin after the capture window opened.</summary>
            public bool CaptureNeutral;
        }

        struct ShipFrameCache
        {
            public bool Ok;
            public LocalTransform Transform;
            /// <summary>Where the own hull is drawn. <see cref="Transform"/> is a step ahead of it.</summary>
            public float3 Drawn;
            public float3 Velocity;
            public float3 Heading;
            public float3 Origin;
            public byte CenterSeeded;
            public float ExtentX;
            public float ExtentZ;
        }

        const float LiftY = 1.0f;
        /// <summary>
        /// Safety despawn if pose RPCs stop (disconnect / lost end packet).
        /// Space drops self-destruct at 20s on the server, so this stays longer
        /// than that hop-clock lifetime.
        /// </summary>
        const float MaxLifetimeSeconds = 24f;
        /// <summary>Windows: Instantiates 1/frame — same discipline as GhostSpawn Instantiates cap.</summary>
        const int MaxSpawnsPerFrame = 1;

        /// <summary>
        /// Leave (−N) only plays when the hop clock says this sphere just launched.
        /// Enter-view catch-up reuses the spawn RPC, so flying in mid-landing must not
        /// stamp another departure on the ship.
        /// </summary>
        const float LeavePopupMaxAgeSeconds = 0.75f;

        /// <summary>Singleton for other client bridges (turret aim) without FindObject each frame.</summary>
        static PeopleTransportVfxDriver s_Instance;

        readonly List<Flight> _flights = new List<Flight>(32);
        readonly List<TroopTractorBeamSample> _troopBeams = new List<TroopTractorBeamSample>(8);
        readonly List<TractorShipSnap> _tractorShips = new List<TractorShipSnap>(16);
        int _tractorShipFrame = -1;

        struct TractorShipSnap
        {
            public int NetworkId;
            public Entity Entity;
            public ShipState State;
            public LocalTransform Transform;
            public bool InOrbit;
        }
        readonly Dictionary<uint, int> _indexBySequence = new Dictionary<uint, int>(32);

        /// <summary>
        /// Pose/end RPCs that arrived before the Instantiates budget created the GO (1/frame).
        /// Applied as soon as the matching Sequence spawns.
        /// </summary>
        readonly Dictionary<uint, PeopleTransportVfxBridge.PoseUpdate> _pendingPoses =
            new Dictionary<uint, PeopleTransportVfxBridge.PoseUpdate>(16);

        readonly Dictionary<int, ShipFrameCache> _shipFrames = new Dictionary<int, ShipFrameCache>(8);
        /// <summary>Sequences that finish an unload after capture while the planet is under 49%.</summary>
        readonly HashSet<uint> _garrisonKeep = new HashSet<uint>();
        readonly Dictionary<int, int> _garrisonReserved = new Dictionary<int, int>(8);
        int _shipFrameSerial = -1;

        int _lastTickFrame = -1;

        /// <summary>Live driver instance, or null when disabled.</summary>
        public static PeopleTransportVfxDriver Active => s_Instance;

        /// <summary>Authoritative load-flight HP from <see cref="BulletHitRpc"/>.</summary>
        public static void ApplyTroopHealth(uint sequence, float healthAfter)
        {
            if (s_Instance == null || sequence == 0)
                return;

            if (!s_Instance._indexBySequence.TryGetValue(sequence, out int index) ||
                index < 0 || index >= s_Instance._flights.Count)
                return;

            var f = s_Instance._flights[index];
            if (f.Sequence != sequence)
                return;

            f.Health = healthAfter;
            s_Instance._flights[index] = f;
            if (healthAfter <= 0.01f)
                s_Instance.DestroyFlightAt(index, showArrivePopup: false);
        }

        /// <summary>
        /// Join-safe cosmetic spheres for bullet tracers. Transports are not client ghosts —
        /// this is the pose the observer actually sees.
        /// </summary>
        public static void AppendBulletObstacles(List<BulletCosmeticHitQuery.Obstacle> into)
        {
            if (into == null || s_Instance == null)
                return;

            var flights = s_Instance._flights;
            for (int i = 0; i < flights.Count; i++)
            {
                var f = flights[i];
                if (f.Amount <= 0.01f)
                    continue;
                into.Add(new BulletCosmeticHitQuery.Obstacle
                {
                    Kind = BulletCosmeticHitQuery.ObstacleKind.Transport,
                    SourceEntity = Entity.Null,
                    LogicalCenter = f.LogicalPos,
                    Radius = PeopleTransportMath.GetBulletHitRadius(PeopleTransportMath.TransportRadius),
                    TeamOrOwnership = f.Team,
                });
            }
        }

        /// <summary>
        /// Nearest live transport VFX transform to a logical point (join-safe list walk).
        /// </summary>
        public static bool TryGetNearestFlightTransform(
            float3 logicalPos,
            float maxDistance,
            out Transform root)
        {
            root = null;
            if (s_Instance == null)
                return false;

            float best = maxDistance * maxDistance;
            var flights = s_Instance._flights;
            for (int i = 0; i < flights.Count; i++)
            {
                var f = flights[i];
                if (f.Go == null || f.Amount <= 0.01f)
                    continue;
                float distSq = math.distancesq(f.LogicalPos, logicalPos);
                if (distSq < best)
                {
                    best = distSq;
                    root = f.Go.transform;
                }
            }

            return root != null;
        }

        /// <summary>[UNITY] Attach to session manager when the scene loads.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInstalled()
        {
            if (FindAnyObjectByType<PeopleTransportVfxDriver>() != null)
                return;

            var session = FindAnyObjectByType<TitanOrbitSessionManager>();
            if (session != null)
            {
                session.gameObject.AddComponent<PeopleTransportVfxDriver>();
                return;
            }

            var go = new GameObject("PeopleTransportVfxDriver");
            DontDestroyOnLoad(go);
            go.AddComponent<PeopleTransportVfxDriver>();
        }

        /// <summary>Destroys in-flight transport meshes when the match ends.</summary>
        public static void ClearForSessionLeave()
        {
            if (s_Instance == null)
                return;
            s_Instance.ClearAllFlights();
            PeopleTransportVfxBridge.Clear();
        }

        void OnEnable()
        {
            s_Instance = this;
        }

        void OnDisable()
        {
            if (s_Instance == this)
                s_Instance = null;
            ClearAllFlights();
            PeopleTransportVfxBridge.Clear();
            _indexBySequence.Clear();
            _pendingPoses.Clear();
        }

        /// <summary>
        /// Copies spheres that are loading or unloading at a planet into
        /// <paramref name="dst"/>. Parked escorts live on
        /// <see cref="PeopleTransportEscortPresenter"/> and are not in this list.
        /// Hold-X space drops (<c>TargetPlanetId</c> &lt; 0) are skipped — they are
        /// not a planet hop. A recalled unload (flying back to its ship) stays,
        /// because that sphere is still the planet transfer the player is watching.
        /// Clears <paramref name="dst"/> first. Safe when this driver is missing.
        /// </summary>
        public static void CopyMinimapTroops(List<MinimapTroopSample> dst)
        {
            if (dst == null)
                return;
            dst.Clear();
            if (s_Instance == null)
                return;

            // --- Planet hops only ---
            // [TITAN-ORBIT] The flight list is already the in-air set. Seated orbs
            // never enter it, so the minimap does not walk ships or planets.
            var flights = s_Instance._flights;
            for (int i = 0; i < flights.Count; i++)
            {
                Flight f = flights[i];
                if (f.Go == null || f.Amount <= 0.01f)
                    continue;
                if (f.TargetPlanetId < 0)
                    continue;

                dst.Add(new MinimapTroopSample
                {
                    LogicalPos = f.LogicalPos,
                    Team = f.Team,
                    Sequence = f.Sequence,
                });
            }
        }

        /// <summary>
        /// Copies unloads that left a ship and are still flying toward a planet.
        /// Seated seats are not flights. Loads and recalled unloads are skipped.
        /// </summary>
        public void CopyAimFlights(List<AimFlightSample> dst)
        {
            if (dst == null)
                return;
            dst.Clear();
            for (int i = 0; i < _flights.Count; i++)
            {
                var f = _flights[i];
                if (f.Go == null)
                    continue;
                if (!PeopleTransportMath.IsPlanetBoundLanding(f.IsLoad, f.Returning ? (byte)1 : (byte)0))
                    continue;

                float3 display = (float3)f.Go.transform.position;
                display.y = 0f;
                float3 vel = f.Velocity;
                vel.y = 0f;
                dst.Add(new AimFlightSample
                {
                    DisplayPos = display,
                    Velocity = vel,
                    Team = f.Team,
                });
            }
        }

        /// <summary>
        /// LateUpdate: drain spawns/poses, dead-reckon, place GOs. Never Instantiates in onBeforeRender.
        /// </summary>
        void LateUpdate()
        {
            if (_lastTickFrame == Time.frameCount)
                return;
            _lastTickFrame = Time.frameCount;

            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;

            // [TITAN-ORBIT] Instantiates GO flights only when Settling AND GhostSpawnBacklog are
            // clear — TeamChoice ship Instantiates keeps Settling OFF; backlog covers that window.
            if (!ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                DrainSpawns();

            DrainPoses();

            _troopBeams.Clear();
            if (_flights.Count == 0)
                return;

            float dt = math.min(0.05f, math.max(0f, Time.deltaTime));
            // Missing map period → skip display unwrap (never invent 1000).
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return;

            if (!ToroidalDisplay.TryGetReferencePosition(out Vector3 reference))
                reference = Vector3.zero;

            ResolveGarrisonKeeps();

            for (int i = _flights.Count - 1; i >= 0; i--)
            {
                var f = _flights[i];
                if (f.Go == null)
                {
                    RemoveFlightAt(i);
                    continue;
                }

                // --- Lifetime safety (server end RPC is the real despawn) ---
                f.RemainingLifetime -= dt;
                if (f.RemainingLifetime <= 0f)
                {
                    DestroyFlightAt(i, showArrivePopup: false);
                    continue;
                }

                // --- Drone formation step (same function as server StepTransportMotion) ---
                if (PlanetGemMoonOrbitClock.TryGetElapsedSeconds(out double hopNow, includeTickFraction: true))
                    DroneSwarmSimTime.Publish(hopNow);
                float clock = (float)DroneSwarmSimTime.ResolveOrFallback(Time.time);
                IntegrateFlightLikeDrone(ref f, clock, mapW, mapH);

                // --- Display unwrap (cosmetic only) ---
                int k = f.TileK;
                int m = f.TileM;
                float3 display = ToroidalMapEcs.GetDisplayPositionWithHysteresis(
                    f.LogicalPos, (float3)reference, ref k, ref m, mapW, mapH);
                f.TileK = k;
                f.TileM = m;
                display.y = LiftY;
                f.Go.transform.position = display;

                float3 flatVel = f.Velocity;
                flatVel.y = 0f;
                PeopleTransportVisualApplier.ApplyTravelFacing(f.Go.transform, flatVel);

                if (f.Thruster == null)
                    f.Thruster = PeopleTransportVisualApplier.EnsureThruster(f.Go);
                if (f.Thruster != null)
                {
                    float followCruise = PeopleTransportMath.GetEscortFollowCruise(f.Amount);
                    f.Thruster.SetMotion(math.length(flatVel), followCruise);
                }

                int ownerId = f.TargetShipNetworkId;
                PeopleTransportNameplate.Sync(f.Go, ownerId, f.Amount, f.Health);
                SyncSpaceDropCapture(ref f, clock);

                TryShowReturnToPlanetPopup(ref f);
                _flights[i] = f;
            }

            RebuildSequenceIndex();
        }

        /// <summary>
        /// Same 49% garrison rule as the server. Keep-set is rebuilt every frame from
        /// the live planet so a stale recall can resume once the captured world reads
        /// as under the buffer.
        /// </summary>
        void ResolveGarrisonKeeps()
        {
            _garrisonKeep.Clear();
            _garrisonReserved.Clear();
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < _flights.Count; i++)
                {
                    Flight f = _flights[i];
                    if (f.IsLoad != 0 || f.TargetPlanetId <= 0 || f.Go == null || f.TargetOwnerAtSpawn == 255)
                        continue;
                    if (!EcsGameBridge.TryGetPlanetPoseByPlanetId(
                            f.TargetPlanetId, out _, out float scale, out PlanetState planet))
                        continue;

                    int people = (int)math.round(math.max(0f, f.Amount));
                    if (people <= 0)
                        continue;

                    bool ownerMatches = f.TargetOwnerAtSpawn == (byte)planet.Ownership;
                    if (pass == 0)
                    {
                        if (!f.Returning && ownerMatches && (TeamId)f.Team == planet.Ownership)
                        {
                            _garrisonReserved.TryGetValue(f.TargetPlanetId, out int sum);
                            _garrisonReserved[f.TargetPlanetId] = sum + people;
                        }

                        continue;
                    }

                    if (ownerMatches)
                        continue;
                    // A third team took the planet. Stay on the way home.
                    if (f.Returning && (TeamId)f.Team != planet.Ownership)
                        continue;

                    float bonus = PlanetConnectionGraphCache.GetStackedConnectionBonusFraction(f.TargetPlanetId);
                    int maxPop = PlanetPopulationMath.GetEffectiveMaxPopulation(
                        math.max(0.5f, scale), planet.PlanetLevel, bonus);
                    _garrisonReserved.TryGetValue(f.TargetPlanetId, out int already);
                    if (!PeopleTransportMath.ShouldKeepUnloadingAfterCapture(
                            f.TargetOwnerAtSpawn, planet.Ownership, (TeamId)f.Team,
                            planet.Population, maxPop, already))
                        continue;

                    _garrisonKeep.Add(f.Sequence);
                    _garrisonReserved[f.TargetPlanetId] = already + people;
                }
            }
        }

        /// <summary>
        /// Match the server: a new escort slot is joined in place. A top-up homes on
        /// the parked capsule that grows, then an unload sorties from its slot to the
        /// planet. Capture keeps the hop unloading while the planet is under 49%.
        /// </summary>
        void IntegrateFlightLikeDrone(ref Flight f, float clock, float mapW, float mapH)
        {
            float stepDt = 0f;
            if (f.HasFormationClock)
                stepDt = math.clamp(clock - f.LastFormationClock, 0f, 0.1f);
            f.LastFormationClock = clock;
            f.HasFormationClock = true;

            if (f.IsLoad == 0 && f.TargetPlanetId > 0 && f.TargetOwnerAtSpawn == 255 &&
                EcsGameBridge.TryGetPlanetPoseByPlanetId(
                    f.TargetPlanetId, out _, out _, out var latchPlanet))
                f.TargetOwnerAtSpawn = (byte)latchPlanet.Ownership;

            bool recallUnload = f.IsLoad == 0 &&
                (f.TargetPlanetId == 0 ||
                 ((f.Returning ||
                   (f.TargetPlanetId != 0 &&
                    f.TargetOwnerAtSpawn != 255 &&
                    EcsGameBridge.TryGetPlanetPoseByPlanetId(
                        f.TargetPlanetId, out _, out _, out var livePlanet) &&
                    // A truce with the owner turns the sphere around too, the same as on the server.
                    (PeopleTransportMath.ShouldRecallUnloadHop(
                         f.TargetOwnerAtSpawn, livePlanet.Ownership) ||
                     TeamTruces.AtPeace(
                         (TeamId)f.Team, livePlanet.Ownership, PlanetConnectionGraphSide.Client)))) &&
                  !_garrisonKeep.Contains(f.Sequence)));

            bool isLoad = f.IsLoad != 0;
            bool loadEligible = false;
            if (isLoad && f.TargetShipNetworkId > 0)
            {
                loadEligible = true;
                if (EcsGameBridge.TryIsShipEligibleForPeopleLoad(
                        f.TargetShipNetworkId, f.SourcePlanetId, out bool eligible))
                    loadEligible = eligible;
            }

            if (isLoad && !loadEligible)
                f.Returning = true;
            else if (isLoad)
                f.Returning = false;
            if (!isLoad && _garrisonKeep.Contains(f.Sequence))
                f.Returning = false;
            else if (!isLoad && recallUnload)
                f.Returning = true;

            bool hasSlot = false;
            float3 slot = float3.zero;
            float3 hullVelocity = float3.zero;
            if (f.TargetShipNetworkId > 0 &&
                TryCachedShipFrame(f.TargetShipNetworkId, out var frame))
            {
                hullVelocity = frame.Velocity;
                hullVelocity.y = 0f;
                // The drawn hull, like the camera and the parked orbs. A sphere flying home
                // copies every move of its slot, so the sim pose would shake it all the way.
                float3 planar = frame.Drawn;
                planar.y = 0f;
                // Own ship in idle theatrical is flown by the server, so it joins the remote path.
                bool ownerPredicted = f.TargetShipNetworkId == EcsGameBridge.GetLocalNetworkId() &&
                                      !EcsGameBridge.IsServerFlownLocalShip(f.TargetShipNetworkId);
                // Remote packs publish a trail stepped from the drawn hull. Until that
                // exists, fall back to the predicted lag (own ship) or the hull itself.
                float3 slotCenter;
                float3 faceHeading;
                if (ownerPredicted ||
                    !PeopleTransportEscortPresenter.TryGetVisualFormation(
                        f.TargetShipNetworkId, mapW, mapH, out slotCenter, out faceHeading))
                {
                    PeopleTransportMath.ResolveVisualFormation(
                        ownerPredicted,
                        planar,
                        frame.Transform.Position,
                        frame.Origin,
                        frame.CenterSeeded,
                        frame.Heading,
                        mapW,
                        mapH,
                        out slotCenter,
                        out faceHeading);
                }
                if (f.SeatId != 255)
                {
                    slot = PeopleTransportMath.EvaluateEscortSwarmPose(
                        slotCenter,
                        frame.Transform.Rotation,
                        frame.ExtentX,
                        frame.ExtentZ,
                        f.SeatId,
                        f.Amount,
                        f.TargetShipNetworkId,
                        clock,
                        mapW,
                        mapH,
                        faceHeading);
                    hasSlot = true;
                }
                else
                {
                    slot = slotCenter;
                    hasSlot = true;
                }
            }

            bool hasPlanet = false;
            float3 planetCenter = float3.zero;
            float planetSize = 1f;
            int planetId = 0;
            if (isLoad || f.Returning)
                planetId = f.SourcePlanetId;
            else
                planetId = f.TargetPlanetId > 0 ? f.TargetPlanetId : f.SourcePlanetId;

            if (planetId != 0 &&
                EcsGameBridge.TryGetPlanetPoseByPlanetId(
                    planetId, out planetCenter, out float planetScale, out _))
            {
                hasPlanet = true;
                planetSize = math.max(0.5f, planetScale);
            }

            // Planet id -1 is a hold-X or death drop. The ship id on the flight is only
            // so the leave float sticks to the hull that paid the people. A wing tractor
            // pulls the sphere in; otherwise it rests at the baked astern point.
            if (f.TargetPlanetId < 0)
            {
                hasSlot = false;
                hasPlanet = false;
                f.Returning = false;
                if (TryPullSpaceDrop(ref f, clock, stepDt, mapW, mapH))
                {
                    f.WasTractorPulled = true;
                    return;
                }

                if (f.WasTractorPulled)
                {
                    f.BakedTarget = f.LogicalPos;
                    f.BakedTarget.y = 0f;
                    f.WasTractorPulled = false;
                    f.FormationReady = 0;
                }
            }

            if (!PeopleTransportEscortLogic.TryBuildTroopMoveIntent(
                    isLoad,
                    loadEligible,
                    !isLoad && f.Returning,
                    hasSlot,
                    slot,
                    hasPlanet,
                    planetCenter,
                    planetSize,
                    f.LogicalPos,
                    mapW,
                    mapH,
                    out var intent))
            {
                // Slot or planet pose is not ready this frame. Keep flying toward the
                // baked endpoint so the sphere does not sit at the launch point until
                // the server consume packet deletes it.
                float3 baked = f.BakedTarget;
                baked.y = 0f;
                if (math.lengthsq(baked) < 1e-8f && math.lengthsq(f.LogicalPos) < 1e-8f)
                    return;
                intent.Home = baked;
                intent.DesiredOffset = float3.zero;
                // Different anchor from a later slot home so the first real seat
                // rebases the offset and the sphere curves instead of jumping.
                intent.Anchor = PeopleTransportEscortLogic.TroopAnchorPlanet;
                intent.HoldWorld = true;
                intent.HasHome = true;
            }

            // Same split as the server: space drops drift at their own speed.
            float speedScale = f.TargetPlanetId < 0
                ? PeopleTransportMath.SpaceDropSpeedMultiplier
                : PeopleTransportMath.LoadUnloadSpeedMultiplier;
            if (isLoad && loadEligible &&
                TryCachedShipFrame(f.TargetShipNetworkId, out var boostFrame))
            {
                speedScale = PeopleTransportEscortLogic.ResolveHopSpeedScale(
                    true,
                    boostFrame.Transform.Position,
                    (TeamId)f.Team,
                    PlanetConnectionGraphSide.Client,
                    mapW,
                    mapH);
            }

            float3 offset = f.FormationOffset;
            float3 offsetVel = f.FormationVelocity;
            float3 prevIdle = f.FormationPrevIdle;
            byte ready = f.FormationReady;
            byte anchor = f.FormationAnchor;
            PeopleTransportEscortLogic.StepTroopDrone(
                ref offset,
                ref offsetVel,
                ref prevIdle,
                ref ready,
                ref anchor,
                f.LogicalPos,
                in intent,
                stepDt,
                mapW,
                mapH,
                out float3 pos,
                out _,
                speedScale);
            f.FormationOffset = offset;
            f.FormationVelocity = offsetVel;
            f.FormationPrevIdle = prevIdle;
            f.FormationReady = ready;
            f.FormationAnchor = anchor;
            f.LogicalPos = pos;
            // Facing and thrust only. The hull moves in whole ticks, so distance over frame
            // time flickers between zero and double speed on a sphere that rides along with it.
            f.Velocity = intent.HoldWorld ? offsetVel : offsetVel + hullVelocity;
        }

        /// <summary>
        /// Hold-X and death drops stay on the dropping team's skin while allies can
        /// still rescue them. A white bar drains across
        /// <see cref="PeopleTransportConstants.TroopDropTeamBoundSeconds"/> (same hop
        /// clock the tractor uses). When it empties, the hull switches to grey and a
        /// second bar drains across the time left to capture the pod, until
        /// <see cref="PeopleTransportConstants.TroopDropLifetimeSeconds"/>. Planet hops
        /// are unchanged.
        /// </summary>
        void SyncSpaceDropCapture(ref Flight f, float clock)
        {
            if (f.Go == null || f.TargetPlanetId >= 0)
                return;

            float age = math.max(0f, clock - f.HopSpawnTime);
            float bound = PeopleTransportConstants.TroopDropTeamBoundSeconds;
            float life = PeopleTransportConstants.TroopDropLifetimeSeconds;
            bool teamBound = bound > 0.01f && age < bound;
            bool open = !teamBound && age < life;
            if (teamBound)
            {
                float remaining = 1f - (age / bound);
                PeopleTransportNameplate.SyncCaptureCountdown(f.Go, remaining, show: true, captureWindow: false);
            }
            else if (open)
            {
                float window = life - math.max(bound, 0f);
                float into = age - math.max(bound, 0f);
                float remaining = window > 0.01f ? 1f - math.saturate(into / window) : 0f;
                PeopleTransportNameplate.SyncCaptureCountdown(
                    f.Go, remaining, show: window > 0.01f, captureWindow: true);
            }
            else
            {
                PeopleTransportNameplate.SyncCaptureCountdown(f.Go, 0f, show: false);
            }

            if (!open || f.CaptureNeutral)
                return;

            PeopleTransportVisualApplier.ApplyNeutralCaptureSkin(f.Go);
            f.CaptureNeutral = true;
        }

        /// <summary>
        /// Slides a space drop toward the nearest eligible wing tractor and records
        /// the beam for <see cref="GemTractorBeamVisual"/>. Same reach and team rules
        /// as the server. Returns true when the pod is being pulled this frame.
        /// </summary>
        bool TryPullSpaceDrop(ref Flight f, float clock, float stepDt, float mapW, float mapH)
        {
            RefreshTractorShips();
            if (_tractorShips.Count == 0)
                return false;

            int people = (int)math.round(math.max(0f, f.Amount));
            float age = clock - f.HopSpawnTime;
            float selfReady = f.HopSpawnTime + PeopleTransportConstants.TroopDropSelfScoopBlockSeconds;
            var podTeam = (TeamId)f.Team;
            bool havePull = false;
            bool pullAlly = false;
            float pullWingDist = float.MaxValue;
            float pullSpeed = 0f;
            float3 pullHull = float3.zero;
            int pullShipId = 0;
            int pullWing = 0;

            World world = EcsGameBridge.GetVisualizationWorld();
            if (world == null || !world.IsCreated)
                return false;
            var em = world.EntityManager;

            for (int s = 0; s < _tractorShips.Count; s++)
            {
                TractorShipSnap ship = _tractorShips[s];
                if (!PeopleTransportEscortLogic.MayTractorTroop(
                        ship.State, ship.NetworkId, podTeam, f.TargetShipNetworkId,
                        age, clock, selfReady, people, 0))
                    continue;

                if (!em.Exists(ship.Entity) || !em.HasBuffer<ShipWingTractorBeamElement>(ship.Entity))
                    continue;

                var wings = em.GetBuffer<ShipWingTractorBeamElement>(ship.Entity);
                bool ally = ship.State.Team == podTeam;
                for (int w = 0; w < wings.Length; w++)
                {
                    if (!PeopleTransportEscortLogic.TryTroopTractorWing(
                            f.LogicalPos, ship.Transform, wings[w], ship.State.ShipLevel, ship.InOrbit,
                            mapW, mapH, out float wingDist, out float wingSpeed))
                        continue;

                    bool better = !havePull ||
                                  (ally && !pullAlly) ||
                                  (ally == pullAlly && wingDist < pullWingDist);
                    if (!better)
                        continue;

                    havePull = true;
                    pullAlly = ally;
                    pullWingDist = wingDist;
                    pullSpeed = wingSpeed;
                    pullHull = ship.Transform.Position;
                    pullShipId = ship.NetworkId;
                    pullWing = w;
                }
            }

            if (!havePull)
                return false;

            float3 pulled = PeopleTransportEscortLogic.StepTractorPull(
                f.LogicalPos, pullHull, pullSpeed, stepDt, mapW, mapH);
            float3 delta = ToroidalMapEcs.ShortestOffsetXZ(f.LogicalPos, pulled, mapW, mapH);
            f.Velocity = stepDt > 0.0001f ? delta / stepDt : float3.zero;
            f.Velocity.y = 0f;
            f.LogicalPos = pulled;
            f.FormationReady = 0;
            _troopBeams.Add(new TroopTractorBeamSample
            {
                LogicalPos = pulled,
                ShipNetworkId = pullShipId,
                WingIndex = pullWing,
                Team = f.Team,
                Amount = f.Amount,
            });
            return true;
        }

        void RefreshTractorShips()
        {
            if (_tractorShipFrame == Time.frameCount)
                return;
            _tractorShipFrame = Time.frameCount;
            _tractorShips.Clear();
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return;

            World world = EcsGameBridge.GetVisualizationWorld();
            if (world == null || !world.IsCreated)
                return;

            var em = world.EntityManager;
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<ShipState>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<GhostOwner>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var states = query.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                if (owners[i].NetworkId == 0)
                    continue;
                bool inOrbit = em.HasComponent<ShipOrbitState>(entities[i]) &&
                               em.GetComponentData<ShipOrbitState>(entities[i]).InOrbitRing;
                _tractorShips.Add(new TractorShipSnap
                {
                    NetworkId = owners[i].NetworkId,
                    Entity = entities[i],
                    State = states[i],
                    Transform = transforms[i],
                    InOrbit = inOrbit,
                });
            }
        }

        /// <summary>Space drops a tractor beam is pulling. Cosmetic beam drawer reads this.</summary>
        public static void CopyTroopTractorBeams(List<TroopTractorBeamSample> into)
        {
            if (into == null)
                return;
            into.Clear();
            if (s_Instance == null)
                return;
            for (int i = 0; i < s_Instance._troopBeams.Count; i++)
                into.Add(s_Instance._troopBeams[i]);
        }

        bool TryCachedShipFrame(int networkId, out ShipFrameCache frame)
        {
            if (_shipFrameSerial != Time.frameCount)
            {
                _shipFrames.Clear();
                _shipFrameSerial = Time.frameCount;
            }

            if (_shipFrames.TryGetValue(networkId, out frame))
                return frame.Ok;

            frame = default;
            frame.Ok = EcsGameBridge.TryGetShipEscortFrame(
                networkId,
                out frame.Transform,
                out frame.Velocity,
                out frame.Heading,
                out frame.Origin,
                out frame.CenterSeeded,
                out frame.ExtentX,
                out frame.ExtentZ);
            frame.Drawn = ShipDisplayPose.HasLocalPose && networkId == EcsGameBridge.GetLocalNetworkId()
                ? (float3)ShipDisplayPose.LocalPosition
                : frame.Transform.Position;
            _shipFrames[networkId] = frame;
            return frame.Ok;
        }

        /// <summary>Applies queued server pose / end updates (authoritative).</summary>
        void DrainPoses()
        {
            while (PeopleTransportVfxBridge.TryDequeuePose(out var pose))
            {
                if (pose.Sequence == 0)
                    continue;

                if (!_indexBySequence.TryGetValue(pose.Sequence, out int index) ||
                    index < 0 || index >= _flights.Count ||
                    _flights[index].Sequence != pose.Sequence)
                {
                    // Keep the packet until the real SpawnRpc Instantiates this sequence.
                    // An Active pose must not become a spawn: its XZ is the ship, and
                    // TryEnqueue would consume the sequence so the planet/seat launch
                    // is dropped. Late join already sends SpawnRpc.
                    if (pose.Status == PeopleTransportPoseStatus.Active &&
                        !IsSeatRetargetPose(in pose))
                        continue;

                    _pendingPoses[pose.Sequence] = pose;
                    continue;
                }

                ApplyPoseToFlight(index, in pose);
            }
        }

        /// <summary>Applies any buffered pose for a Sequence that just Instantiated.</summary>
        void ApplyPendingPoseForSequence(uint sequence)
        {
            if (sequence == 0 || !_pendingPoses.TryGetValue(sequence, out var pose))
                return;

            _pendingPoses.Remove(sequence);
            if (!_indexBySequence.TryGetValue(sequence, out int index))
                return;
            ApplyPoseToFlight(index, in pose);
        }

        /// <summary>
        /// Snaps / ends one flight from an authoritative pose update.
        /// On Consumed / Returned: shows the arrive +N float (ship or planet) and plays
        /// the people transfer SFX (load vs unload + N-based pitch) before destroying
        /// the cosmetic sphere.
        /// </summary>
        /// <param name="index">Index into <see cref="_flights"/>.</param>
        /// <param name="pose">Latest pose / end packet from the VFX bridge.</param>
        void ApplyPoseToFlight(int index, in PeopleTransportVfxBridge.PoseUpdate pose)
        {
            if (index < 0 || index >= _flights.Count)
                return;

            var f = _flights[index];
            if (f.Sequence != pose.Sequence)
                return;

            // --- End-of-life: delivery or planet refund (legacy NGO timing for float + SFX) ---
            // [NETCODE] Consumed / Returned arrive via PeopleTransportPoseRpc after the server applies people.
            // [TITAN-ORBIT] Pitch math lives in AudioManager.PlayPeopleLoad/UnloadSound(amount) —
            // higher N → slightly lower pitch. Destroyed (shot down) stays silent like before.
            if (pose.Status == PeopleTransportPoseStatus.Consumed ||
                pose.Status == PeopleTransportPoseStatus.Returned)
            {
                // Leftover load spheres that fly home must +N the planet, never the ship.
                // Returned is authoritative; consume-at-planet covers older Consumed refunds.
                bool loadReturnedToPlanet =
                    f.IsLoad != 0 &&
                    (pose.Status == PeopleTransportPoseStatus.Returned ||
                     f.ReturnPopupShown ||
                     IsLoadConsumeAtSourcePlanet(in f, pose.Position) ||
                     IsLoadReturningToPlanet(in f));
                if (pose.Status == PeopleTransportPoseStatus.Returned && f.IsLoad == 0)
                    f.Returning = true;

                if (f.Go != null && !f.ReturnPopupShown)
                {
                    if (loadReturnedToPlanet)
                        ShowLoadReturnedPopup(in f);
                    else
                        ShowArrivePeoplePopup(in f);
                }

                PlayPeopleArriveSound(in f, loadReturnedToPlanet, pose.Position);
                DestroyFlightAt(index, showArrivePopup: false);
                return;
            }

            if (pose.Status == PeopleTransportPoseStatus.Destroyed)
            {
                DestroyFlightAt(index, showArrivePopup: false);
                return;
            }

            // In-flight load switched seats. Rebase from the current spot — do not snap
            // XZ, and do not clear formation speed (StepTroopDrone keeps it).
            // Any other Active packet is ignored. Streaming the ship position here used
            // to lerp the sphere onto the hull, so the planet→seat and seat→planet
            // flights never played while the server still delivered on its own clock.
            if (pose.Status == PeopleTransportPoseStatus.Active)
            {
                if (IsSeatRetargetPose(in pose) && pose.Position.y >= 0.5f)
                {
                    byte seat = (byte)math.clamp((int)math.round(pose.Position.y) - 1, 0, 15);
                    if (f.SeatId != seat)
                    {
                        f.SeatId = seat;
                        f.FormationReady = 0;
                    }
                }

                _flights[index] = f;
                return;
            }
        }

        /// <summary>
        /// Active pose that only changes the escort seat. Velocity Y is the sentinel;
        /// position Y is <c>seatId + 1</c>.
        /// </summary>
        static bool IsSeatRetargetPose(in PeopleTransportVfxBridge.PoseUpdate pose)
        {
            return pose.Status == PeopleTransportPoseStatus.Active &&
                   pose.Velocity.y <= PeopleTransportPoseStatus.SeatRetargetVelocityY + 0.01f;
        }

        /// <summary>Budgeted Instantiates from the VFX bridge; shows leave (−N) at spawn.</summary>
        void DrainSpawns()
        {
            int spawnedThisFrame = 0;
            while (spawnedThisFrame < MaxSpawnsPerFrame &&
                   PeopleTransportVfxBridge.TryDequeue(out var req))
            {
                float3 spawn = req.SpawnPosition;
                byte seatId = 255;
                if (spawn.y >= 0.5f)
                    seatId = (byte)math.clamp((int)math.round(spawn.y) - 1, 0, 15);
                spawn.y = 0f;

                var go = PeopleTransportVisualApplier.CreateVisual(
                    null,
                    math.max(1f, req.Amount),
                    (TeamId)req.Team);
                if (go == null)
                    continue;

                go.name = req.IsLoad != 0 ? "PeopleTransportProxy_Load" : "PeopleTransportProxy_Unload";
                spawnedThisFrame++;

                Vector3 displayPos;
                if (ToroidalDisplay.TryGetReferencePosition(out Vector3 reference))
                {
                    int k = int.MinValue;
                    int m = int.MinValue;
                    float3 display = ToroidalMapEcs.GetDisplayPositionWithHysteresis(
                        spawn, (float3)reference, ref k, ref m);
                    display.y = LiftY;
                    displayPos = display;
                    go.transform.position = displayPos;
                }
                else
                {
                    displayPos = new Vector3(spawn.x, LiftY, spawn.z);
                    go.transform.position = displayPos;
                }

                byte ownerAtSpawn = 255;
                if (req.IsLoad == 0 && req.TargetPlanetId > 0 &&
                    EcsGameBridge.TryGetPlanetPoseByPlanetId(
                        req.TargetPlanetId, out _, out _, out var spawnPlanet))
                    ownerAtSpawn = (byte)spawnPlanet.Ownership;

                float hintedHealth = req.TargetPosition.y;
                float3 bakedTarget = req.TargetPosition;
                bakedTarget.y = 0f;
                float amount = math.max(1f, req.Amount);
                float health = hintedHealth > 0.01f
                    ? hintedHealth
                    : PeopleTransportMath.ComputeMaxHealth(amount);
                float now = (float)DroneSwarmSimTime.ResolveOrFallback(Time.time);
                float hopSpawnTime = math.abs(req.Velocity.y) > 0.001f ? req.Velocity.y : now;

                var flight = new Flight
                {
                    Go = go,
                    Sequence = req.Sequence,
                    LogicalPos = spawn,
                    BakedTarget = bakedTarget,
                    Velocity = req.Velocity,
                    IsLoad = req.IsLoad,
                    SourcePlanetId = req.SourcePlanetId,
                    TargetPlanetId = req.TargetPlanetId,
                    TargetShipNetworkId = req.TargetShipNetworkId,
                    SeatId = seatId,
                    TargetOwnerAtSpawn = ownerAtSpawn,
                    Amount = amount,
                    CruiseSpeed = req.CruiseSpeed,
                    Team = req.Team,
                    RemainingLifetime = MaxLifetimeSeconds,
                    HopSpawnPos = spawn,
                    HopSpawnTime = hopSpawnTime,
                    // Planet id -1 is a space drop: not a recall (0) and not a world.
                    // The baked target is the astern rest point, so a failed planet/slot
                    // intent holds the sphere there instead of flying it home.
                    Returning = req.IsLoad == 0 && req.TargetPlanetId == 0,
                    TileK = int.MinValue,
                    TileM = int.MinValue,
                    LeavePopupShown = false,
                    HasServerPose = true,
                    Thruster = PeopleTransportVisualApplier.EnsureThruster(go),
                    Health = health,
                };

                // Leave: planet −N (load) or ship −N (unload). Arrive is a separate target.
                // A catch-up spawn is already seconds into the hop — the departure already happened.
                // A huge age means this client clock is not the hop clock yet; keep the launch popup.
                float hopAge = now - hopSpawnTime;
                bool justLaunched = hopAge < LeavePopupMaxAgeSeconds || hopAge > 30f;
                if (justLaunched &&
                    (flight.SourcePlanetId != 0 || flight.TargetPlanetId != 0 || flight.TargetShipNetworkId != 0))
                {
                    ShowLeavePeoplePopup(in flight, displayPos);
                    flight.LeavePopupShown = true;
                }

                _flights.Add(flight);
                RebuildSequenceIndex();
                // Pose RPCs may have arrived while waiting on Instantiates=1/frame.
                ApplyPendingPoseForSequence(flight.Sequence);
            }

            RebuildSequenceIndex();
        }

        /// <summary>Rebuilds sequence → list index after add/remove.</summary>
        void RebuildSequenceIndex()
        {
            _indexBySequence.Clear();
            for (int i = 0; i < _flights.Count; i++)
            {
                uint seq = _flights[i].Sequence;
                if (seq != 0)
                    _indexBySequence[seq] = i;
            }
        }

        void DestroyFlightAt(int index, bool showArrivePopup)
        {
            var f = _flights[index];
            if (showArrivePopup && f.Go != null && !f.ReturnPopupShown)
                ShowArrivePeoplePopup(in f);

            if (f.Go != null)
                Destroy(f.Go);
            RemoveFlightAt(index);
        }

        void RemoveFlightAt(int index)
        {
            _flights.RemoveAt(index);
            RebuildSequenceIndex();
        }

        /// <summary>
        /// When a load flight turns around (ship left orbit), the planet is refunding people.
        /// Show +N once and replace the live −N streak on that planet.
        /// </summary>
        void TryShowReturnToPlanetPopup(ref Flight f)
        {
            if (f.ReturnPopupShown || f.IsLoad == 0 || f.Amount < 0.01f)
                return;
            if (!IsLoadReturningToPlanet(in f))
                return;

            ShowLoadReturnedPopup(in f);
            f.ReturnPopupShown = true;
        }

        /// <summary>
        /// True when a load flight's end pose is on the source planet surface (refund consume).
        /// </summary>
        static bool IsLoadConsumeAtSourcePlanet(in Flight f, float3 consumePos)
        {
            if (f.IsLoad == 0 || f.SourcePlanetId == 0)
                return false;
            if (!EcsGameBridge.TryGetPlanetPoseByPlanetId(f.SourcePlanetId, out float3 planetPos, out float planetScale, out _))
                return false;
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return false;

            float planetSize = math.max(0.5f, planetScale);
            float surfaceReach = math.max(0.85f, planetSize * 0.12f) * 1.5f;
            float3 surface = PeopleTransportMath.GetPlanetSurfaceToward(
                planetPos, planetSize, consumePos, mapW, mapH);
            return ToroidalMapEcs.ToroidalDistance(consumePos, surface, mapW, mapH) <= surfaceReach;
        }

        static bool IsLoadReturningToPlanet(in Flight f)
        {
            if (!f.HasServerPose || f.IsLoad == 0 || f.SourcePlanetId == 0)
                return false;

            // Still chasing the ship — not a recall. Missing eligibility data must not
            // block the toward-planet test (ghost orbit can lag a tick behind leave).
            if (f.TargetShipNetworkId > 0 &&
                EcsGameBridge.TryIsShipEligibleForPeopleLoad(
                    f.TargetShipNetworkId, f.SourcePlanetId, out bool eligible) &&
                eligible)
                return false;

            if (math.lengthsq(f.Velocity) < 0.05f)
                return false;
            if (!EcsGameBridge.TryGetPlanetPoseByPlanetId(f.SourcePlanetId, out float3 planetPos, out _, out _))
                return false;
            if (!ToroidalMapEcs.TryGetMapSize(out float mapW, out float mapH))
                return false;

            float3 toPlanet = ToroidalMapEcs.ShortestOffsetXZ(f.LogicalPos, planetPos, mapW, mapH);
            toPlanet.y = 0f;
            if (math.lengthsq(toPlanet) < 1e-6f)
                return false;
            float3 vel = f.Velocity;
            vel.y = 0f;
            return math.dot(math.normalizesafe(vel), math.normalizesafe(toPlanet)) > 0.45f;
        }

        /// <summary>Refunded load people land on the planet — +N at the surface, not the hull.</summary>
        void ShowLoadReturnedPopup(in Flight flight)
        {
            Vector3 hint = flight.Go != null
                ? flight.Go.transform.position
                : new Vector3(flight.LogicalPos.x, LiftY, flight.LogicalPos.z);
            ShowPlanetPeoplePopup(flight.Amount, (TeamId)flight.Team, in flight, hint);
        }

        void ShowLeavePeoplePopup(in Flight flight, Vector3 hintPos)
        {
            if (flight.IsLoad != 0)
                ShowPlanetPeoplePopup(-flight.Amount, (TeamId)flight.Team, in flight, hintPos);
            else
                ShowShipPeoplePopup(-flight.Amount, (TeamId)flight.Team, in flight);
        }

        void ShowArrivePeoplePopup(in Flight flight)
        {
            Vector3 hint = flight.Go != null
                ? flight.Go.transform.position
                : new Vector3(flight.LogicalPos.x, LiftY, flight.LogicalPos.z);

            // Space drop scooped in the open. +N sits on the pod, not on a planet
            // and not on the ship that originally dropped it (a teammate may be the one boarding).
            if (flight.TargetPlanetId < 0)
            {
                if (WorldFloatingCountManager.Instance == null)
                    return;

                WorldFloatingCountManager.Instance.ShowFloatingCountAtWorldPosition(
                    hint,
                    FloatingCountChannel.PeopleLoad,
                    flight.Amount,
                    (TeamId)flight.Team);
                return;
            }

            if (flight.IsLoad != 0 || flight.Returning)
                ShowShipPeoplePopup(flight.Amount, (TeamId)flight.Team, in flight);
            else
                ShowPlanetPeoplePopup(flight.Amount, (TeamId)flight.Team, in flight, hint);
        }

        /// <summary>People leaving or landing on the planet — parked on the play-plane rim.</summary>
        void ShowPlanetPeoplePopup(float signedAmount, TeamId team, in Flight flight, Vector3 hintPos)
        {
            if (WorldFloatingCountManager.Instance == null)
                return;

            int planetId = flight.IsLoad != 0
                ? flight.SourcePlanetId
                : (flight.TargetPlanetId != 0 ? flight.TargetPlanetId : flight.SourcePlanetId);
            if (planetId == 0)
                return;

            var channel = flight.IsLoad != 0
                ? FloatingCountChannel.PeopleLoad
                : FloatingCountChannel.PeopleUnload;

            if (!TryGetPlanetAvoidance(planetId, out Vector3 avoidCenter, out float avoidRadius))
                return;

            WorldFloatingCountManager.Instance.ShowFloatingCountAtWorldPosition(
                hintPos, channel, signedAmount, team, avoidCenter, avoidRadius,
                WorldFloatingCountManager.TargetIdForPlanet(planetId));
        }

        /// <summary>People loading onto or unloading from the ship — follows the hull.</summary>
        void ShowShipPeoplePopup(float signedAmount, TeamId team, in Flight flight)
        {
            if (WorldFloatingCountManager.Instance == null)
                return;

            int shipId = flight.TargetShipNetworkId;
            if (shipId <= 0)
                shipId = EcsGameBridge.GetLocalNetworkId();
            if (shipId <= 0 || !ShipWeaponProxyRegistry.TryGetHull(shipId, out Transform hull) || hull == null)
                return;

            var channel = flight.IsLoad != 0
                ? FloatingCountChannel.PeopleLoad
                : FloatingCountChannel.PeopleUnload;

            WorldFloatingCountManager.Instance.ShowOrAccumulateOnShip(
                shipId, hull, channel, signedAmount, team);
        }

        /// <summary>
        /// Plays the people transfer one-shot at arrive (Consumed / Returned).
        /// Load and unload share one clip; <see cref="AudioManager"/> picks base pitch from
        /// direction and scales further by N (<see cref="Flight.Amount"/>).
        /// </summary>
        /// <param name="flight">Flight that just delivered — Amount and IsLoad drive pitch.</param>
        /// <param name="returnedToPlanet">True when leftover load people refunded the planet.</param>
        static void PlayPeopleArriveSound(in Flight flight, bool returnedToPlanet, float3 worldPosition)
        {
            // --- Arrive transfer SFX ---
            // [HYBRID] Presentation-only — server never plays audio in headless builds.
            // [TITAN-ORBIT] GetOrFind matches gem deposit: Windows player Awake order can leave
            // AudioManager.Instance null for a frame even when the component is in the scene.
            float hear = GameplaySfxProximity.VolumeAt((Vector3)worldPosition);
            if (hear <= 0.001f)
                return;

            var audio = AudioManager.GetOrFind();
            if (audio == null)
                return;

            // A scooped space drop boards a hull, so it uses the load one-shot.
            bool landedOnPlanet = flight.TargetPlanetId >= 0 &&
                                  (returnedToPlanet || (flight.IsLoad == 0 && !flight.Returning));
            if (landedOnPlanet)
                audio.PlayPeopleUnloadSound(flight.Amount, hear);
            else
                audio.PlayPeopleLoadSound(flight.Amount, hear);
        }

        /// <summary>
        /// Display-space planet center + radius for rim-parked people floats.
        /// </summary>
        static bool TryGetPlanetAvoidance(int planetId, out Vector3 avoidCenter, out float avoidRadius)
        {
            avoidCenter = default;
            avoidRadius = 0f;
            if (planetId == 0)
                return false;

            if (!EcsGameBridge.TryGetPlanetPoseByPlanetId(
                    planetId, out float3 logicalPlanet, out float planetScale, out _))
                return false;

            float3 planetDisplay = logicalPlanet;
            if (ToroidalDisplay.TryGetReferencePosition(out Vector3 reference))
            {
                int k = int.MinValue;
                int m = int.MinValue;
                planetDisplay = ToroidalMapEcs.GetDisplayPositionWithHysteresis(
                    logicalPlanet, (float3)reference, ref k, ref m);
            }

            avoidCenter = new Vector3(planetDisplay.x, 0f, planetDisplay.z);
            avoidRadius = BodyCollisionMath.GetPlanetBodyRadiusWorld(planetScale);
            return avoidRadius > 0.01f;
        }

        void ClearAllFlights()
        {
            for (int i = 0; i < _flights.Count; i++)
            {
                if (_flights[i].Go != null)
                    Destroy(_flights[i].Go);
            }

            _flights.Clear();
            _indexBySequence.Clear();
            _pendingPoses.Clear();
        }
    }
}
