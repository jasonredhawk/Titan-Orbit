using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Diagnostics;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.Generation;
using TitanOrbit.NetCode;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;
using UnityEngine;

namespace TitanOrbit.UI
{
    /// <summary>
    /// [HYBRID] Syncs ECS ghost entities into hidden MinimapBlipAnchor transforms for minimap UI.
    /// Rebuilds anchor cache periodically; updates positions every LateUpdate.
    /// World: visualization world via EcsGameBridge. Paired with MinimapController.
    /// <para>
    /// [TITAN-ORBIT] LateUpdate still no-ops while <see cref="ClientJoinSettleCache.ShouldSkipShipEntityQueries"/>
    /// (loading + post–Join Team ship Instantiates). Join-load warmup calls
    /// <see cref="TickJoinLoadWarmup"/> instead — planets/asteroids from hybrid proxies only,
    /// never a ship <c>ToEntityArray</c>. After settle, <see cref="ClientJoinSettleCache.TransformQuarantine"/>
    /// stays on for the whole Windows in-game session — map-body <c>ToEntityArray</c> still Crash!!! then
    /// (Player.log 2026-07-18 14:24). Under quarantine we rebuild planet/asteroid blips from
    /// <see cref="EcsWorldVisualizer"/> hybrid proxies (managed dictionary walk). Ship queries
    /// stay small and match the visualizer's own ship <c>ToEntityArray</c> path.
    /// </para>
    /// </summary>
    [DefaultExecutionOrder(-50)]
    public sealed class MinimapEcsEntitySync : MonoBehaviour
    {
        /// <summary>Singleton for MinimapController and marker managers.</summary>
        public static MinimapEcsEntitySync Instance { get; private set; }

        /// <summary>Seconds between full entity→anchor rebuild (new ghosts, despawns).</summary>
        const float EntityCacheRefreshInterval = 6f;

        readonly Dictionary<Entity, MinimapBlipAnchor> _anchors = new Dictionary<Entity, MinimapBlipAnchor>();
        readonly Dictionary<int, MinimapBlipAnchor> _gemMoonsByPlanetId = new Dictionary<int, MinimapBlipAnchor>();
        readonly List<MinimapBlipAnchor> _ships = new List<MinimapBlipAnchor>();
        readonly List<MinimapBlipAnchor> _planets = new List<MinimapBlipAnchor>();
        readonly List<MinimapBlipAnchor> _homePlanets = new List<MinimapBlipAnchor>();
        readonly List<MinimapBlipAnchor> _asteroids = new List<MinimapBlipAnchor>();
        readonly List<MinimapBlipAnchor> _gemMoons = new List<MinimapBlipAnchor>();

        /// <summary>
        /// Scratch list for quarantine-safe proxy entity keys from <see cref="EcsWorldVisualizer"/>.
        /// Reused to avoid per-rebuild List allocations on the hot path.
        /// </summary>
        readonly List<Entity> _proxyEntityScratch = new List<Entity>(256);
        /// <summary>Reuse for join-warmup planet/asteroid upserts (ApplyPlanetAnchor wants an alive set).</summary>
        readonly HashSet<Entity> _joinWarmupAliveScratch = new HashSet<Entity>();

        /// <summary>Reuse for full / proxy rebuilds — a new HashSet every 6s still GC-spiked LateUpdate.</summary>
        readonly HashSet<Entity> _rebuildAliveScratch = new HashSet<Entity>();

        /// <summary>Reuse for pruning dead blips (was <c>new List</c> every rebuild).</summary>
        readonly List<Entity> _pruneScratch = new List<Entity>(64);

        readonly List<int> _pruneMoonScratch = new List<int>(16);

        /// <summary>Off-screen ships keyed by network id. Not backed by a ghost entity.</summary>
        readonly Dictionary<int, MinimapBlipAnchor> _interestByNetId = new Dictionary<int, MinimapBlipAnchor>(32);

        /// <summary>Network ids that already have a live ghost anchor this frame.</summary>
        readonly HashSet<int> _liveOwnerScratch = new HashSet<int>();

        /// <summary>Interest anchors to drop after a flush (ship gone, or a live ghost took over).</summary>
        readonly List<int> _interestPruneScratch = new List<int>(32);

        Transform _root;
        MinimapBlipAnchor _localPlayer;
        Entity _localPlayerEntity;
        /// <summary>Last <see cref="ClientTeamFlowState.PlaySessionGeneration"/> whose anchors we built.</summary>
        int _seenPlaySessionGeneration = -1;
        float _lastCacheRefreshTime = -999f;
        float _lastMapWidth = float.NaN;
        float _lastMapHeight = float.NaN;

        public IReadOnlyList<MinimapBlipAnchor> Ships => _ships;
        public IReadOnlyList<MinimapBlipAnchor> Planets => _planets;
        public IReadOnlyList<MinimapBlipAnchor> HomePlanets => _homePlanets;
        public IReadOnlyList<MinimapBlipAnchor> Asteroids => _asteroids;
        public IReadOnlyList<MinimapBlipAnchor> GemMoons => _gemMoons;

        /// <summary>
        /// Bumps when the asteroid anchor list is rebuilt (kill, respawn, or a new match).
        /// The minimap copies <see cref="Asteroids"/> only when this changes.
        /// </summary>
        public int AsteroidListGeneration { get; private set; }

        /// <summary>
        /// Bumps when ship anchors were added outside the 6 second rebuild, which happens when
        /// the local ship spawns. The minimap copies its lists again when this changes.
        /// </summary>
        public int ShipListGeneration { get; private set; }

        /// <summary>
        /// True once anchors from the previous play session were dropped. Join warmup waits for
        /// this, or it could count the last match's blips as finished work.
        /// </summary>
        public bool IsOnCurrentPlaySession =>
            _seenPlaySessionGeneration == ClientTeamFlowState.PlaySessionGeneration;

        /// <summary>
        /// Last <see cref="EcsWorldVisualizer.AsteroidProxyGeneration"/> already copied
        /// into <see cref="_asteroids"/>. −1 forces a catch-up after join.
        /// </summary>
        int _builtAsteroidProxyGeneration = -1;

        /// <summary>[UNITY] Creates hidden root for blip anchor GameObjects.</summary>
        void Awake()
        {
            // --- Unity lifecycle ---
            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }

            Instance = this;
            var rootGo = new GameObject("MinimapEcsAnchors");
            rootGo.hideFlags = HideFlags.HideAndDontSave;
            _root = rootGo.transform;
        }

        void OnDestroy()
        {
            // --- Unity lifecycle ---
            if (Instance == this)
                Instance = null;

            if (_root != null)
                Destroy(_root.gameObject);
        }

        /// <summary>Per-frame minimap blip sync — rebuild or position-only update.</summary>
        void LateUpdate()
        {
            // A new play session (main menu, then join) must not keep blips from the hull you left.
            if (ClientTeamFlowState.PlaySessionGeneration != _seenPlaySessionGeneration)
            {
                _seenPlaySessionGeneration = ClientTeamFlowState.PlaySessionGeneration;
                ClearAllAnchors();
                ShipInterestClientCache.Clear();
                TroopHopBlipClientCache.Clear();
                // The world visualizer may still be holding the previous map's meshes
                // this frame. Catch the counter up so we do not immediately recreate
                // those diamonds, and publish an empty asteroid list to the minimap.
                CatchUpAsteroidProxyGeneration();
            }

            // --- Join settle / ship Instantiates gate ---
            // [TITAN-ORBIT] During GhostSpawn Instantiates the loading screen owns the UI
            // (Settling). After Join Team, Settling stays OFF but GhostSpawnBacklog covers the
            // ship Instantiates window — SyncShips ToEntityArray then Crash!!! (2026-07-19).
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
            {
                // Ship gathers are closed. Drop the center only when that hull is already gone
                // so a post–Join Team hold does not blank a live radar.
                if (_localPlayerEntity != Entity.Null)
                {
                    var skipWorld = EcsGameBridge.GetVisualizationWorld();
                    if (skipWorld == null || !skipWorld.IsCreated ||
                        !skipWorld.EntityManager.Exists(_localPlayerEntity) ||
                        !skipWorld.EntityManager.HasComponent<ShipTag>(_localPlayerEntity))
                    {
                        _localPlayer = null;
                        _localPlayerEntity = Entity.Null;
                    }
                }
                return;
            }

            // --- Per-frame refresh ---
            var world = EcsGameBridge.GetVisualizationWorld();
            if (world == null || !world.IsCreated)
                return;

            SyncMapSize(world.EntityManager);

            if (Time.time - _lastCacheRefreshTime >= EntityCacheRefreshInterval)
            {
                // --- Quarantine vs full ECS gather ---
                // [TITAN-ORBIT] TransformQuarantine stays true all in-game on Windows. Returning
                // early here hid the minimap forever (no local-player blip). Instead: ships via
                // small ToEntityArray; planets/asteroids via hybrid proxy registry (no map gather).
                if (ClientJoinSettleCache.TransformQuarantine)
                    RebuildAnchorsFromHybridProxies(world.EntityManager);
                else
                    RebuildAnchors(world.EntityManager);

                _lastCacheRefreshTime = Time.time;
            }
            else
            {
                // Position-only: iterates known anchors with Exists/GetComponentData — no gather.
                UpdateAnchorPositions(world.EntityManager);
            }

            ApplyInterestAnchors();
            // Respawn meshes are created later in this frame (visualizer runs after this
            // component). The next Update picks up the generation bump and draws the diamond.
            TryRefreshAsteroidsFromProxyGeneration();
        }

        /// <summary>
        /// Join-load: upsert planet / home / asteroid / gem-moon anchors from hybrid proxies.
        /// Safe during Settling — no ship queries. Does not prune existing ship anchors.
        /// </summary>
        public void TickJoinLoadWarmup()
        {
            // --- Map bodies only (loading overlay covers this walk) ---
            var world = EcsGameBridge.GetVisualizationWorld();
            if (world == null || !world.IsCreated)
                return;

            var em = world.EntityManager;
            SyncMapSize(em);

            var visualizer = EcsWorldVisualizer.Active;
            if (visualizer == null)
                return;

            visualizer.CopyLiveProxyEntities(_proxyEntityScratch);
            double elapsed = PlanetGemMoonOrbitClock.TryGetElapsedSeconds(out double orbitElapsed, includeTickFraction: true)
                ? orbitElapsed
                : Time.timeAsDouble;

            _joinWarmupAliveScratch.Clear();
            for (int i = 0; i < _proxyEntityScratch.Count; i++)
            {
                Entity entity = _proxyEntityScratch[i];
                if (!em.Exists(entity) || !em.HasComponent<LocalTransform>(entity))
                    continue;

                if (em.HasComponent<PlanetTag>(entity) && em.HasComponent<PlanetState>(entity))
                    SyncOnePlanet(em, entity, _joinWarmupAliveScratch, elapsed);
                else if (em.HasComponent<AsteroidTag>(entity) && em.HasComponent<AsteroidState>(entity))
                    SyncOneAsteroid(em, entity, _joinWarmupAliveScratch);
            }

            RebuildLists();
        }

        /// <summary>Local player blip for minimap centering and team tint.</summary>
        public bool TryGetLocalPlayer(out MinimapBlipAnchor anchor)
        {
            // Center on the hull the bridge is flying now. A cached blip from the exited ship
            // stays in the dictionary until the next rebuild and used to pin the radar there.
            var world = EcsGameBridge.GetVisualizationWorld();
            if (world != null && world.IsCreated &&
                EcsGameBridge.TryGetLocalShipEntityOnWorld(world, out Entity ship) &&
                _anchors.TryGetValue(ship, out var current) &&
                current != null)
            {
                _localPlayer = current;
                _localPlayerEntity = ship;
                anchor = current;
                return true;
            }

            bool cachedAlive = _localPlayer != null &&
                               world != null && world.IsCreated &&
                               _localPlayerEntity != Entity.Null &&
                               world.EntityManager.Exists(_localPlayerEntity) &&
                               world.EntityManager.HasComponent<ShipTag>(_localPlayerEntity);
            if (!cachedAlive)
            {
                _localPlayer = null;
                _localPlayerEntity = Entity.Null;
            }

            anchor = _localPlayer;
            return anchor != null;
        }

        /// <summary>
        /// Keeps <see cref="ToroidalMap"/> and <see cref="ToroidalMapEcs"/> on the rolled match size.
        /// Prefers MapStateSingleton, then <see cref="MapSessionMetaCache"/> (dedicated clients often
        /// never receive the singleton ghost — without this, size stays at the 1000 default).
        /// </summary>
        void SyncMapSize(EntityManager em)
        {
            // --- Resolve authoritative size (no CreateEntityQuery on the hot path) ---
            // [TITAN-ORBIT] Prefer MapSessionMetaCache — same as ToroidalDisplay.SyncMapSize.
            // Creating a MapStateSingleton query every LateUpdate while flying was wasted work:
            // we early-out on unchanged size only AFTER paying CreateEntityQuery.
            // Never invent a period — only apply when a real rolled size is available.
            float mapW = 0f;
            float mapH = 0f;
            bool haveSize = false;
            if (MapSessionMetaCache.HasMapSize)
            {
                mapW = MapSessionMetaCache.MapWidth;
                mapH = MapSessionMetaCache.MapHeight;
                haveSize = true;
            }
            else if (ToroidalMapEcs.TryGetMapSize(out mapW, out mapH))
            {
                haveSize = true;
            }
            else
            {
                using var mapQuery = em.CreateEntityQuery(typeof(MapStateSingleton));
                if (mapQuery.TryGetSingleton<MapStateSingleton>(out var map) &&
                    ToroidalMapEcs.IsValidMapSize(map.MapWidth, map.MapHeight))
                {
                    mapW = map.MapWidth;
                    mapH = map.MapHeight;
                    haveSize = true;
                }
            }

            if (!haveSize)
                return;

            if (mapW == _lastMapWidth && mapH == _lastMapHeight)
                return;

            _lastMapWidth = mapW;
            _lastMapHeight = mapH;
            // [TITAN-ORBIT] Both caches — display wrap used Ecs, minimap used ToroidalMap; they diverged.
            MapSessionMetaCache.ApplyMapSizeToToroidalHelpers(mapW, mapH);
        }

        /// <summary>
        /// Full rebuild using ECS queries (ships + planets + asteroids).
        /// Only safe when <see cref="ClientJoinSettleCache.TransformQuarantine"/> is false —
        /// Editor/MPPM paths without the Windows join quarantine.
        /// </summary>
        void RebuildAnchors(EntityManager em)
        {
            // --- Rebuild cache (full ECS gathers) ---
            var alive = _rebuildAliveScratch;
            alive.Clear();
            _localPlayer = null;
            _localPlayerEntity = Entity.Null;

            SyncShips(em, alive);
            SyncPlanets(em, alive);
            SyncAsteroids(em, alive);

            PruneDeadAnchors(alive);
            RebuildLists();
        }

        /// <summary>
        /// Quarantine-safe rebuild: ships via small query; planets/asteroids from hybrid proxies.
        /// [TITAN-ORBIT] Must not call <see cref="SyncPlanets"/> / <see cref="SyncAsteroids"/> —
        /// those <c>ToEntityArray</c> map bodies while GhostSpawn Instantiates is in flight.
        /// </summary>
        void RebuildAnchorsFromHybridProxies(EntityManager em)
        {
            // --- Rebuild cache (proxy walk) ---
            var alive = _rebuildAliveScratch;
            alive.Clear();
            _localPlayer = null;
            _localPlayerEntity = Entity.Null;

            // Ships stay few; same ToEntityArray shape as EcsWorldVisualizer.SyncShipProxyTransforms.
            SyncShips(em, alive);

            var visualizer = EcsWorldVisualizer.Active;
            if (visualizer != null)
            {
                visualizer.CopyLiveProxyEntities(_proxyEntityScratch);
                // [TITAN-ORBIT] Shared ServerTick moon clock — not Unity Time.timeAsDouble.
                double elapsed = PlanetGemMoonOrbitClock.TryGetElapsedSeconds(out double orbitElapsed, includeTickFraction: true)
                    ? orbitElapsed
                    : Time.timeAsDouble;

                for (int i = 0; i < _proxyEntityScratch.Count; i++)
                {
                    Entity entity = _proxyEntityScratch[i];
                    if (!em.Exists(entity) || !em.HasComponent<LocalTransform>(entity))
                        continue;

                    // Per-entity HasComponent — not GatherEntitiesWithoutFilter over all asteroids.
                    if (em.HasComponent<PlanetTag>(entity) && em.HasComponent<PlanetState>(entity))
                    {
                        SyncOnePlanet(em, entity, alive, elapsed);
                    }
                    else if (em.HasComponent<AsteroidTag>(entity) && em.HasComponent<AsteroidState>(entity))
                    {
                        SyncOneAsteroid(em, entity, alive);
                    }
                    // Gems / transports / bullets: no dedicated minimap blip kinds here.
                }
            }

            PruneDeadAnchors(alive);
            RebuildLists();
        }

        /// <summary>
        /// Destroys anchors (and gem-moon helpers) whose entities were not marked alive this rebuild.
        /// </summary>
        void PruneDeadAnchors(HashSet<Entity> alive)
        {
            // --- Drop despawned blips ---
            var remove = _pruneScratch;
            remove.Clear();
            foreach (var kv in _anchors)
            {
                if (!alive.Contains(kv.Key))
                    remove.Add(kv.Key);
            }

            foreach (var entity in remove)
                DestroyAnchor(entity);

            var removeMoons = _pruneMoonScratch;
            removeMoons.Clear();
            foreach (var kv in _gemMoonsByPlanetId)
            {
                bool planetAlive = false;
                foreach (var planet in _anchors.Values)
                {
                    if (planet != null &&
                        (planet.Kind == MinimapBlipKind.Planet || planet.Kind == MinimapBlipKind.HomePlanet) &&
                        planet.PlanetId == kv.Key)
                    {
                        planetAlive = true;
                        break;
                    }
                }

                if (!planetAlive)
                    removeMoons.Add(kv.Key);
            }

            foreach (int planetId in removeMoons)
            {
                if (_gemMoonsByPlanetId.TryGetValue(planetId, out var moon) && moon != null)
                    Destroy(moon.gameObject);
                _gemMoonsByPlanetId.Remove(planetId);
            }
        }

        void UpdateAnchorPositions(EntityManager em)
        {
            // --- Per-frame refresh ---
            // [TITAN-ORBIT] Shared ServerTick moon clock — not Unity Time.timeAsDouble.
            // Rebuild the local-player pick every frame so a new hull replaces the one
            // left behind after exit / rejoin. The old anchor can still exist for a tick.
            _localPlayer = null;
            _localPlayerEntity = Entity.Null;
            var dead = _pruneScratch;
            dead.Clear();
            double elapsed = PlanetGemMoonOrbitClock.TryGetElapsedSeconds(out double orbitElapsed, includeTickFraction: true)
                ? orbitElapsed
                : Time.timeAsDouble;
            foreach (var kv in _anchors)
            {
                var entity = kv.Key;
                var anchor = kv.Value;
                if (anchor == null || !em.Exists(entity))
                {
                    dead.Add(entity);
                    continue;
                }

                // Ghost cleanup keeps the entity id after DestroyEntity strips ShipTag.
                // That id must not stay the radar center.
                if (anchor.Kind == MinimapBlipKind.Ship && !em.HasComponent<ShipTag>(entity))
                {
                    dead.Add(entity);
                    continue;
                }

                if (!em.HasComponent<LocalTransform>(entity))
                    continue;

                var lt = em.GetComponentData<LocalTransform>(entity);

                if (anchor.Kind == MinimapBlipKind.GemMoon)
                    continue;

                if (anchor.Kind == MinimapBlipKind.Ship && em.HasComponent<ShipState>(entity))
                {
                    // Mesh pose, not the tick-stepped sim transform. See OverlayPresentedShipPose.
                    OverlayPresentedShipPose(entity, ref lt);
                    WriteAnchorPoseIfChanged(anchor, lt);
                    var ship = em.GetComponentData<ShipState>(entity);
                    ApplyShipAnchorPresentation(em, entity, anchor, ship, lt);
                    if (anchor.IsLocalPlayer)
                        ConsiderLocalPlayer(em, entity, anchor);
                }
                else if ((anchor.Kind == MinimapBlipKind.Planet || anchor.Kind == MinimapBlipKind.HomePlanet) &&
                         em.HasComponent<PlanetState>(entity))
                {
                    WriteAnchorPoseIfChanged(anchor, lt);
                    var planet = em.GetComponentData<PlanetState>(entity);
                    anchor.Team = planet.Ownership;
                    anchor.PlanetLevel = planet.PlanetLevel;
                    // Surface reservoir for the leaderboard gem bar. Same read as the other
                    // planet fields — no extra entity query.
                    anchor.CurrentGems = planet.CurrentGems;
                    anchor.Population = ResolvePlanetCrew(planet);
                    anchor.PlanetId = planet.PlanetId;
                    anchor.IsHomePlanet = planet.IsHomePlanet;
                    anchor.ShipFamilyConfigIndex = planet.ShipFamilyConfigIndex;
                    anchor.BulletBankIndex = planet.BulletBankIndex;
                    anchor.BodySize = math.max(0.25f, lt.Scale);
                    // Per-entity buffer read — not a map-body archetype gather (quarantine-safe).
                    anchor.DefenseTurretBuiltMask = ReadDefenseTurretBuiltMask(em, entity);
                    UpdateGemMoonAnchor(anchor, lt, planet, elapsed);
                }
                else if (anchor.Kind == MinimapBlipKind.Asteroid && em.HasComponent<AsteroidState>(entity))
                {
                    // Rocks do not move. Skip transform writes every LateUpdate (~200 dirty
                    // Transforms while grinding — Profiler hitch). A kill drops the anchor
                    // so the minimap can keep a faded diamond. A respawn grow-in changes
                    // only the visual scale — LocalTransform stays at the full designer size,
                    // which used to pop the diamond to full the instant the rock returned.
                    var asteroid = em.GetComponentData<AsteroidState>(entity);
                    if (IsAsteroidGone(asteroid))
                    {
                        dead.Add(entity);
                        continue;
                    }

                    anchor.IsDestroyed = false;
                    float size = ResolveMinimapAsteroidScale(em, entity, lt.Scale);
                    if (math.abs(anchor.BodySize - size) > 0.01f)
                    {
                        anchor.BodySize = size;
                        Vector3 scale = Vector3.one * size;
                        if ((anchor.transform.localScale - scale).sqrMagnitude > 0.0001f)
                            anchor.transform.localScale = scale;
                    }

                    Vector3 pos = lt.Position;
                    if ((anchor.transform.position - pos).sqrMagnitude > 0.0001f)
                        anchor.transform.position = pos;
                }
            }

            for (int i = 0; i < dead.Count; i++)
                DestroyAnchor(dead[i]);

            if (_localPlayer == null)
                TryResolveLocalPlayerByNetworkId(em);
        }

        /// <summary>Destroys every blip so the next join cannot reuse the exited hull's anchor.</summary>
        void ClearAllAnchors()
        {
            foreach (var anchor in _anchors.Values)
            {
                if (anchor != null)
                    Destroy(anchor.gameObject);
            }

            _anchors.Clear();
            foreach (var moon in _gemMoonsByPlanetId.Values)
            {
                if (moon != null)
                    Destroy(moon.gameObject);
            }

            _gemMoonsByPlanetId.Clear();
            foreach (var interest in _interestByNetId.Values)
            {
                if (interest != null)
                    Destroy(interest.gameObject);
            }

            _interestByNetId.Clear();
            _localPlayer = null;
            _localPlayerEntity = Entity.Null;
            RebuildLists();
            AsteroidListGeneration++;
        }

        /// <summary>
        /// Replaces <paramref name="lt"/> with the pose <see cref="ShipVisualSyncSystem"/>
        /// published for the mesh, when one exists.
        /// Remote hulls write <see cref="LocalTransform"/> only on a simulation tick
        /// (~60 Hz). Between ticks the mesh keeps coasting on its velocity, so a
        /// minimap mark that copied the sim transform froze and then jumped.
        /// The local ship has the same split: the camera follows the published pose
        /// while the raw transform steps. Both marks use the mesh pose so the radar
        /// center and every other ship move together. A hull that has never been
        /// published (spawn frame) keeps the sim transform.
        /// </summary>
        /// <param name="entity">Ship ghost the anchor tracks.</param>
        /// <param name="lt">Sim transform in, mesh pose out when a publish exists.</param>
        static void OverlayPresentedShipPose(Entity entity, ref LocalTransform lt)
        {
            // --- One dictionary read; no ship gather ---
            if (!ShipPresentationPose.TryGetShip(entity, out float3 position, out quaternion rotation, out float scale))
                return;

            lt.Position = position;
            lt.Rotation = rotation;
            // Scale of 0 is an empty snapshot, not a real hull. Keep the sim scale.
            if (scale > 0.01f)
                lt.Scale = scale;
        }

        /// <summary>
        /// Writes minimap anchor pose only when the ECS transform actually moved/scaled.
        /// Assigning the same position still dirties the Transform and showed up in grind hitches.
        /// </summary>
        static void WriteAnchorPoseIfChanged(MinimapBlipAnchor anchor, in LocalTransform lt)
        {
            Vector3 pos = lt.Position;
            float size = math.max(0.25f, lt.Scale);
            Vector3 scale = Vector3.one * size;
            Transform t = anchor.transform;
            if ((t.position - pos).sqrMagnitude > 0.0001f)
                t.position = pos;
            if ((t.localScale - scale).sqrMagnitude > 0.0001f)
                t.localScale = scale;
        }

        /// <summary>
        /// Finds the local ship by network id when no anchor is flagged as ours, and creates its
        /// anchor if the ship just spawned. Runs only while there is no local anchor, so the
        /// ship query costs nothing during normal flight.
        /// </summary>
        /// <param name="em">Client EntityManager.</param>
        void TryResolveLocalPlayerByNetworkId(EntityManager em)
        {
            // --- Attempt resolution ---
            // [TITAN-ORBIT] GhostOwner orphans must not become the minimap center before team pick.
            if (ClientTeamFlowState.ShouldSuppressLocalPlayerControl())
                return;

            // [TITAN-ORBIT] Suppress clear is not enough — ship ToEntityArray during Instantiates
            // Crash!!! (Player.log 2026-07-30 Confirm flush). Parent LateUpdate also gates, but
            // keep the helper self-contained so future callers cannot omit ShouldSkip.
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return;

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (localId <= 0)
                return;

            using var query = em.CreateEntityQuery(typeof(ShipTag), typeof(GhostOwner));
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            int newest = ShipGhostAge.IndexOfNewest(em, entities, owners, localId);
            if (newest < 0)
                return;

            // --- Our ship just spawned: add it now ---
            // [TITAN-ORBIT] Ship anchors were only created by the 6 second rebuild, and the
            // whole radar stays hidden until our own anchor exists. So the minimap appeared up
            // to 6 seconds after the ship did.
            if (!_anchors.ContainsKey(entities[newest]))
            {
                _rebuildAliveScratch.Clear();
                SyncShips(em, _rebuildAliveScratch);
                RebuildLists();
                ShipListGeneration++;
            }

            if (_anchors.TryGetValue(entities[newest], out var anchor))
            {
                anchor.IsLocalPlayer = true;
                ConsiderLocalPlayer(em, entities[newest], anchor);
            }
        }

        /// <summary>
        /// Keeps the minimap center on the newest locally owned hull when exit/rejoin
        /// left the previous ship in the world for a tick.
        /// </summary>
        void ConsiderLocalPlayer(EntityManager em, Entity entity, MinimapBlipAnchor anchor)
        {
            if (anchor == null || !anchor.IsLocalPlayer)
                return;
            if (_localPlayer != null &&
                _localPlayerEntity != Entity.Null &&
                !ShipGhostAge.IsNewerThan(em, entity, _localPlayerEntity))
                return;
            _localPlayer = anchor;
            _localPlayerEntity = entity;
        }

        void SyncShips(EntityManager em, HashSet<Entity> alive)
        {
            // --- SyncShips ---
            using var query = em.CreateEntityQuery(typeof(ShipTag), typeof(ShipState), typeof(LocalTransform));
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var states = query.ToComponentDataArray<ShipState>(Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Allocator.Temp);

            for (int i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                alive.Add(entity);
                var state = states[i];
                var lt = transforms[i];
                // Same mesh pose as the per-frame path, so a cache rebuild does not
                // plant the mark on the stepped sim transform for one frame.
                OverlayPresentedShipPose(entity, ref lt);
                var anchor = GetOrCreateAnchor(entity, MinimapBlipKind.Ship);
                ApplyShipAnchorPresentation(em, entity, anchor, state, lt);
                anchor.transform.position = lt.Position;
                anchor.transform.localScale = Vector3.one * anchor.BodySize;
                if (anchor.IsLocalPlayer)
                    ConsiderLocalPlayer(em, entity, anchor);
            }
        }

        /// <summary>
        /// Copies ship ghost fields onto the minimap anchor for silhouette / cargo / badge rendering
        /// (including <see cref="MinimapBlipAnchor.IsMega"/> so MEGAs get a solid team triangle).
        /// Controller reads anchors only — no ECS walks there.
        /// </summary>
        static void ApplyShipAnchorPresentation(
            EntityManager em,
            Entity entity,
            MinimapBlipAnchor anchor,
            ShipState ship,
            LocalTransform lt)
        {
            // --- Core identity / team ---
            anchor.Team = ship.Team;
            anchor.IsDead = ship.IsDead;
            anchor.AwaitingTeamSelection = ship.AwaitingTeamSelection;
            // [TITAN-ORBIT] No local blip until Join Team / resume confirms.
            anchor.IsLocalPlayer = !ClientTeamFlowState.ShouldSuppressLocalPlayerControl() &&
                                   (em.HasComponent<LocalPlayerShipTag>(entity) ||
                                    (em.HasComponent<GhostOwnerIsLocal>(entity) &&
                                     em.IsComponentEnabled<GhostOwnerIsLocal>(entity)));
            anchor.BodySize = math.max(0.25f, lt.Scale);

            // --- Chassis ladder (minimap X/triangle size is fixed; ShipLevel still feeds camera zoom) ---
            anchor.ShipLevel = ship.ShipLevel;
            anchor.BranchIndex = ship.BranchIndex;
            anchor.ShipFamilyConfigIndex = ship.ShipFamilyConfigIndex;
            // Hull gun is ghosted on ShipState. The leaderboard prints it next to the pilot.
            anchor.BulletBankIndex = ship.HullBulletBankIndex;
            anchor.HullGunKnown = true;

            // --- MEGA hull flag (solid triangle vs X on the minimap) ---
            // [NETCODE] MegaShipState is baked on StarshipGhost and ghosted, so late joiners
            // already see IsMega. Per-entity HasComponent matches ShipMatchStats below —
            // not a map-body gather, so this stays quarantine-safe.
            // Catalog index names that Titan on the leaderboard. Index 0 is a real hull,
            // so we only store it while IsMega is true.
            anchor.IsMega = false;
            anchor.MegaCatalogIndex = 0;
            if (em.HasComponent<MegaShipState>(entity))
            {
                MegaShipState megaState = em.GetComponentData<MegaShipState>(entity);
                anchor.IsMega = megaState.IsMega;
                if (megaState.IsMega)
                    anchor.MegaCatalogIndex = megaState.CatalogIndex;
            }

            // Live ghost: branch and family on ShipState are the real hull, not defaults.
            anchor.HullIdentityKnown = true;

            // --- Live vitals / cargo (nameplates + minimap consumers) ---
            anchor.Health = ship.Health;
            anchor.MaxHealth = ship.MaxHealth;
            anchor.CurrentGems = ship.CurrentGems;
            anchor.GemCapacity = ship.GemCapacity;
            anchor.CurrentPeople = ship.CurrentPeople;
            anchor.PeopleCapacity = ship.PeopleCapacity;

            // --- Facing (optional consumers; ship blips stay axis-aligned) ---
            float3 forward = math.mul(lt.Rotation, new float3(0f, 0f, 1f));
            anchor.YawDegrees = math.degrees(math.atan2(forward.x, forward.z));

            // --- Owner id (role-dot tie-break) ---
            anchor.OwnerNetworkId = 0;
            if (em.HasComponent<GhostOwner>(entity))
                anchor.OwnerNetworkId = em.GetComponentData<GhostOwner>(entity).NetworkId;

            // [NETCODE] Commander focus byte. Missing on an old ghost reads as classic.
            anchor.AiFocus = 0;
            if (em.HasComponent<BotAiFocus>(entity))
                anchor.AiFocus = em.GetComponentData<BotAiFocus>(entity).Mask;

            // --- Match-long scores for top killer / miner / transporter dots ---
            if (em.HasComponent<ShipMatchStats>(entity))
            {
                var stats = em.GetComponentData<ShipMatchStats>(entity);
                anchor.Kills = stats.Kills;
                anchor.GemsDeposited = stats.GemsDeposited;
                anchor.PeopleDelivered = stats.PeopleDelivered;
                anchor.GemsShared = stats.GemsShared;
                anchor.Score = stats.Score;
            }
            else
            {
                anchor.Kills = 0;
                anchor.GemsDeposited = 0;
                anchor.PeopleDelivered = 0;
                anchor.GemsShared = 0;
                anchor.Score = 0;
            }
        }

        /// <summary>
        /// Full planet gather — forbidden under TransformQuarantine (see rebuild-from-proxies path).
        /// </summary>
        void SyncPlanets(EntityManager em, HashSet<Entity> alive)
        {
            // --- SyncPlanets (ECS gather — quarantine OFF only) ---
            using var query = em.CreateEntityQuery(typeof(PlanetTag), typeof(PlanetState), typeof(LocalTransform));
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var states = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            // [TITAN-ORBIT] Shared ServerTick moon clock — not Unity Time.timeAsDouble.
            double elapsed = PlanetGemMoonOrbitClock.TryGetElapsedSeconds(out double orbitElapsed, includeTickFraction: true)
                ? orbitElapsed
                : Time.timeAsDouble;

            for (int i = 0; i < entities.Length; i++)
                ApplyPlanetAnchor(em, entities[i], states[i], transforms[i], alive, elapsed);
        }

        /// <summary>
        /// Writes one planet blip from known entity components (no query gather).
        /// Used by the quarantine proxy walk and by <see cref="SyncPlanets"/>.
        /// </summary>
        void SyncOnePlanet(EntityManager em, Entity entity, HashSet<Entity> alive, double elapsed)
        {
            // --- Single planet from proxy entity ---
            var state = em.GetComponentData<PlanetState>(entity);
            var lt = em.GetComponentData<LocalTransform>(entity);
            ApplyPlanetAnchor(em, entity, state, lt, alive, elapsed);
        }

        /// <summary>
        /// Crew painted on the blip. After a capture, neighboring worlds keep the server
        /// link total until the planet ghost snapshot catches up.
        /// </summary>
        static int ResolvePlanetCrew(in PlanetState planet)
        {
            float bonus = planet.PlanetId > 0
                ? PlanetConnectionGraphCache.GetStackedConnectionBonusFraction(planet.PlanetId)
                : 0f;
            PlanetConnectionGraphCache.ResolveDisplayedLinkCrew(
                planet.PlanetId, planet.Population, bonus, out int crew, out _);
            return crew;
        }

        /// <summary>Applies PlanetState + LocalTransform onto a minimap planet/home blip + gem moon.</summary>
        void ApplyPlanetAnchor(
            EntityManager em,
            Entity entity,
            PlanetState state,
            LocalTransform lt,
            HashSet<Entity> alive,
            double elapsed)
        {
            // --- Write planet blip fields ---
            alive.Add(entity);
            var kind = state.IsHomePlanet ? MinimapBlipKind.HomePlanet : MinimapBlipKind.Planet;
            var anchor = GetOrCreateAnchor(entity, kind);
            anchor.Team = state.Ownership;
            anchor.PlanetLevel = state.PlanetLevel;
            // Surface reservoir for the leaderboard gem bar. Same read as the other
            // planet fields — no extra entity query.
            anchor.CurrentGems = state.CurrentGems;
            anchor.Population = ResolvePlanetCrew(state);
            anchor.PlanetId = state.PlanetId;
            // Home + family index — world labels and the minimap hover tip resolve the name from these.
            anchor.IsHomePlanet = state.IsHomePlanet;
            anchor.ShipFamilyConfigIndex = state.ShipFamilyConfigIndex;
            anchor.BulletBankIndex = state.BulletBankIndex;
            anchor.BodySize = math.max(0.25f, lt.Scale);
            // Per-entity buffer read — not a map-body archetype gather (quarantine-safe).
            anchor.DefenseTurretBuiltMask = ReadDefenseTurretBuiltMask(em, entity);
            anchor.transform.position = lt.Position;
            anchor.transform.localScale = Vector3.one * anchor.BodySize;
            UpdateGemMoonAnchor(anchor, lt, state, elapsed);
        }

        /// <summary>
        /// Builds a bit mask of slots with active turrets from the ghosted defense buffer.
        /// Safe under TransformQuarantine: single-entity <c>HasBuffer</c>/<c>GetBuffer</c> only.
        /// </summary>
        static byte ReadDefenseTurretBuiltMask(EntityManager em, Entity entity)
        {
            if (entity == Entity.Null || !em.Exists(entity) ||
                !em.HasBuffer<PlanetaryDefenseSlotElement>(entity))
                return 0;

            var buffer = em.GetBuffer<PlanetaryDefenseSlotElement>(entity);
            byte mask = 0;
            for (int i = 0; i < buffer.Length; i++)
            {
                var slot = buffer[i];
                if (slot.TurretLevel <= 0)
                    continue;
                // Prefer SlotIndex so bit i matches minimap / world pad index.
                int bit = slot.SlotIndex < 8 ? slot.SlotIndex : i;
                if (bit >= 0 && bit < 8)
                    mask |= (byte)(1 << bit);
            }

            return mask;
        }

        void UpdateGemMoonAnchor(MinimapBlipAnchor planetAnchor, LocalTransform lt, PlanetState state, double elapsed)
        {
            // --- Per-frame refresh ---
            if (!_gemMoonsByPlanetId.TryGetValue(state.PlanetId, out var moonAnchor) || moonAnchor == null)
            {
                var go = new GameObject($"MinimapAnchor_GemMoon_{state.PlanetId}");
                go.hideFlags = HideFlags.HideAndDontSave;
                go.transform.SetParent(_root, false);
                moonAnchor = go.AddComponent<MinimapBlipAnchor>();
                moonAnchor.Kind = MinimapBlipKind.GemMoon;
                _gemMoonsByPlanetId[state.PlanetId] = moonAnchor;
            }

            moonAnchor.Team = state.Ownership;
            moonAnchor.PlanetId = state.PlanetId;
            moonAnchor.PlanetLevel = state.PlanetLevel;
            moonAnchor.IsHomePlanet = state.IsHomePlanet;
            moonAnchor.BodySize = planetAnchor.BodySize;

            float homeMul = state.IsHomePlanet ? 1.5f : 1f;
            moonAnchor.MoonVisualSize = PlanetGemMoonMath.ComputeVisualUniformScale(planetAnchor.BodySize, homeMul) *
                                        planetAnchor.BodySize;
            var offset = PlanetGemMoonMath.GetMoonOrbitOffset(
                planetAnchor.BodySize,
                state.PlanetLevel,
                state.IsHomePlanet,
                state.PlanetId,
                elapsed);
            moonAnchor.transform.position = (Vector3)(lt.Position + offset);
            moonAnchor.transform.localScale = Vector3.one * moonAnchor.MoonVisualSize;
        }

        /// <summary>
        /// Full asteroid gather — forbidden under TransformQuarantine (see rebuild-from-proxies path).
        /// </summary>
        void SyncAsteroids(EntityManager em, HashSet<Entity> alive)
        {
            // --- SyncAsteroids (ECS gather — quarantine OFF only) ---
            using var query = em.CreateEntityQuery(typeof(AsteroidTag), typeof(AsteroidState), typeof(LocalTransform));
            using var entities = query.ToEntityArray(Allocator.Temp);
            using var states = query.ToComponentDataArray<AsteroidState>(Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Allocator.Temp);

            for (int i = 0; i < entities.Length; i++)
                ApplyAsteroidAnchor(em, entities[i], states[i], transforms[i], alive);
        }

        /// <summary>
        /// Rebuilds asteroid anchors from the live hybrid meshes when that set has changed.
        /// Called from the minimap Update (so the new diamond is drawn the same frame)
        /// and from LateUpdate (so a hidden minimap still drops killed rocks).
        /// </summary>
        /// <returns>True when <see cref="Asteroids"/> was rebuilt.</returns>
        public bool TryRefreshAsteroidsFromProxyGeneration()
        {
            // --- Join / ship Instantiates: the loading warmup owns this walk ---
            // [TITAN-ORBIT] A respawn during Settling is rare. Catching up once the hold
            // ends is one proxy walk, not a walk on every rock as the map streams in.
            if (ClientJoinSettleCache.Settling || ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            var visualizer = EcsWorldVisualizer.Active;
            if (visualizer == null)
                return false;

            int generation = visualizer.AsteroidProxyGeneration;
            if (generation == _builtAsteroidProxyGeneration)
                return false;

            var world = EcsGameBridge.GetVisualizationWorld();
            if (world == null || !world.IsCreated)
                return false;

            _builtAsteroidProxyGeneration = generation;
            RefreshAsteroidAnchorsFromProxies(world.EntityManager);
            return true;
        }

        /// <summary>
        /// Remembers the visualizer's current asteroid-mesh generation without copying it.
        /// Used on a match change so the previous map's still-alive meshes are not
        /// turned back into diamonds the same frame we destroyed the anchors.
        /// </summary>
        void CatchUpAsteroidProxyGeneration()
        {
            var visualizer = EcsWorldVisualizer.Active;
            _builtAsteroidProxyGeneration = visualizer != null
                ? visualizer.AsteroidProxyGeneration
                : -1;
        }

        /// <summary>
        /// Upserts one anchor per live asteroid mesh and drops anchors whose mesh is gone.
        /// Proxy list only — never a map-wide asteroid <c>ToEntityArray</c>.
        /// </summary>
        void RefreshAsteroidAnchorsFromProxies(EntityManager em)
        {
            var alive = _rebuildAliveScratch;
            alive.Clear();

            var visualizer = EcsWorldVisualizer.Active;
            if (visualizer == null)
                return;

            visualizer.CopyAsteroidProxyEntitiesTo(_proxyEntityScratch);
            for (int i = 0; i < _proxyEntityScratch.Count; i++)
            {
                Entity entity = _proxyEntityScratch[i];
                if (!em.Exists(entity) || !em.HasComponent<LocalTransform>(entity))
                    continue;
                if (!em.HasComponent<AsteroidTag>(entity) || !em.HasComponent<AsteroidState>(entity))
                    continue;
                SyncOneAsteroid(em, entity, alive);
            }

            PruneMissingAsteroidAnchors(alive);
            RebuildLists();
            AsteroidListGeneration++;
        }

        /// <summary>
        /// Drops asteroid anchors that were not in this refresh's live set.
        /// Ships and planets in <see cref="_anchors"/> stay — <paramref name="aliveAsteroids"/>
        /// is only rocks.
        /// </summary>
        void PruneMissingAsteroidAnchors(HashSet<Entity> aliveAsteroids)
        {
            var remove = _pruneScratch;
            remove.Clear();
            foreach (var kv in _anchors)
            {
                if (kv.Value == null || kv.Value.Kind != MinimapBlipKind.Asteroid)
                    continue;
                if (!aliveAsteroids.Contains(kv.Key))
                    remove.Add(kv.Key);
            }

            for (int i = 0; i < remove.Count; i++)
                DestroyAnchor(remove[i]);
        }

        /// <summary>
        /// Writes one asteroid blip from known entity components (no query gather).
        /// </summary>
        void SyncOneAsteroid(EntityManager em, Entity entity, HashSet<Entity> alive)
        {
            // --- Single asteroid from proxy entity ---
            var state = em.GetComponentData<AsteroidState>(entity);
            var lt = em.GetComponentData<LocalTransform>(entity);
            ApplyAsteroidAnchor(em, entity, state, lt, alive);
        }

        /// <summary>True when the rock has been mined or shot out and should leave the solid minimap diamond.</summary>
        static bool IsAsteroidGone(in AsteroidState state)
        {
            // Health <= 0 and NaN both count as dead — the bullet path sometimes
            // zeroes Health a frame before IsDestroyed is set.
            return state.IsDestroyed || !(state.Health > 0.01f);
        }

        /// <summary>
        /// World-unit size for the minimap diamond. Matches the mesh: a respawn eases
        /// from a pebble while <c>LocalTransform.Scale</c> stays at the full designer size.
        /// </summary>
        static float ResolveMinimapAsteroidScale(EntityManager em, Entity entity, float ltScale)
        {
            if (em.Exists(entity) && em.HasComponent<AsteroidRespawnGrowIn>(entity))
                return AsteroidRespawnGrowInLogic.ComputeVisualScale(
                    em.GetComponentData<AsteroidRespawnGrowIn>(entity));
            return math.max(0.25f, ltScale);
        }

        /// <summary>Applies AsteroidState + LocalTransform onto a minimap asteroid blip.</summary>
        void ApplyAsteroidAnchor(EntityManager em, Entity entity, AsteroidState state, LocalTransform lt, HashSet<Entity> alive)
        {
            // --- Skip killed rocks ---
            // [TITAN-ORBIT] The entity stays until the respawn RPC hard-destroys it.
            // Keeping an anchor here left a solid diamond on empty space for the whole wait,
            // then the new mesh had no blip until the next 6 second rebuild.
            if (IsAsteroidGone(state))
                return;

            alive.Add(entity);
            var anchor = GetOrCreateAnchor(entity, MinimapBlipKind.Asteroid);
            anchor.IsDestroyed = false;
            // Only dirty the Transform when the pose actually changed. A kill refreshes
            // every live rock, and writing the same position on all of them would hitch.
            float displayScale = ResolveMinimapAsteroidScale(em, entity, lt.Scale);
            Vector3 pos = lt.Position;
            bool moved = (anchor.transform.position - pos).sqrMagnitude > 0.0001f;
            bool resized = math.abs(anchor.BodySize - displayScale) > 0.01f;
            if (!moved && !resized)
                return;

            anchor.BodySize = displayScale;
            if (moved)
                anchor.transform.position = pos;
            if (resized)
                anchor.transform.localScale = Vector3.one * displayScale;
        }

        MinimapBlipAnchor GetOrCreateAnchor(Entity entity, MinimapBlipKind kind)
        {
            // --- Compute value ---
            if (_anchors.TryGetValue(entity, out var existing) && existing != null)
            {
                existing.Kind = kind;
                return existing;
            }

            var go = new GameObject($"MinimapAnchor_{kind}_{entity.Index}");
            go.hideFlags = HideFlags.HideAndDontSave;
            go.transform.SetParent(_root, false);
            var anchor = go.AddComponent<MinimapBlipAnchor>();
            anchor.Kind = kind;
            anchor.SourceEntity = entity;
            _anchors[entity] = anchor;
            return anchor;
        }

        void DestroyAnchor(Entity entity)
        {
            // --- DestroyAnchor ---
            if (!_anchors.TryGetValue(entity, out var anchor))
                return;

            if (_localPlayer == anchor)
            {
                _localPlayer = null;
                _localPlayerEntity = Entity.Null;
            }

            if (anchor != null)
            {
                // Deactivate before Destroy so the minimap's same-frame blip pass treats
                // the mark as gone and can leave a faded diamond. Destroy itself waits
                // until the end of the frame, which used to keep a solid rock one frame
                // after the mesh had already disappeared.
                anchor.gameObject.SetActive(false);
                Destroy(anchor.gameObject);
            }
            _anchors.Remove(entity);
        }

        /// <summary>
        /// Keeps a hidden anchor for every roster or blip ship that has no live ghost.
        /// Live ghosts stay the minimap source while they are on screen. Roster-only anchors
        /// feed the leaderboard, and the expanded map once a position arrives.
        /// </summary>
        void ApplyInterestAnchors()
        {
            if (_root == null)
                return;

            // --- Who already has a ghost anchor ---
            _liveOwnerScratch.Clear();
            for (int i = 0; i < _ships.Count; i++)
            {
                MinimapBlipAnchor ship = _ships[i];
                if (ship == null || ship.IsRosterOnly || ship.OwnerNetworkId == 0)
                    continue;
                _liveOwnerScratch.Add(ship.OwnerNetworkId);
            }

            for (int i = _ships.Count - 1; i >= 0; i--)
            {
                if (_ships[i] != null && _ships[i].IsRosterOnly)
                    _ships.RemoveAt(i);
            }

            // --- Roster rows (scores, even with no position yet) ---
            int rosterCount = ShipInterestClientCache.RosterCount;
            for (int i = 0; i < rosterCount; i++)
            {
                ShipWireRoster row = ShipInterestClientCache.Roster[i];
                if (row.NetworkId == 0)
                    continue;
                if (_liveOwnerScratch.Contains(row.NetworkId))
                {
                    RemoveInterest(row.NetworkId);
                    continue;
                }

                MinimapBlipAnchor anchor = GetOrCreateInterest(row.NetworkId);
                ApplyRoster(anchor, row);
                if (ShipInterestClientCache.TryGetBlip(row.NetworkId, out ShipWireBlip blip))
                    PlaceInterest(anchor, blip);
                _ships.Add(anchor);
            }

            // --- Position rows that arrived before the roster ---
            int blipCount = ShipInterestClientCache.BlipCount;
            for (int i = 0; i < blipCount; i++)
            {
                ShipWireBlip blip = ShipInterestClientCache.Blips[i];
                if (blip.NetworkId == 0 || _liveOwnerScratch.Contains(blip.NetworkId))
                {
                    RemoveInterest(blip.NetworkId);
                    continue;
                }

                if (_interestByNetId.TryGetValue(blip.NetworkId, out MinimapBlipAnchor placed))
                {
                    // Position packets already carry FlagDead (4 Hz). The scoreboard can lag
                    // half a second, which left this X on the expanded map after the hull died.
                    // Only raise the bit here — a respawn clears it from the roster row above.
                    if (ViewInterestTuning.ClientWantsAllShipPositions
                        && (blip.Flags & ViewInterestTuning.FlagDead) != 0)
                        placed.IsDead = true;
                    PlaceInterest(placed, blip);
                    continue;
                }

                MinimapBlipAnchor anchor = GetOrCreateInterest(blip.NetworkId);
                ApplyBlipIdentity(anchor, blip);
                PlaceInterest(anchor, blip);
                _ships.Add(anchor);
            }

            // --- Drop ships that left both feeds ---
            _interestPruneScratch.Clear();
            foreach (var kv in _interestByNetId)
            {
                if (_liveOwnerScratch.Contains(kv.Key)
                    || ShipInterestClientCache.TryGetRoster(kv.Key, out _)
                    || ShipInterestClientCache.TryGetBlip(kv.Key, out _))
                    continue;
                _interestPruneScratch.Add(kv.Key);
            }

            for (int i = 0; i < _interestPruneScratch.Count; i++)
                RemoveInterest(_interestPruneScratch[i]);
        }

        /// <summary>Creates the hidden anchor used when the ship ghost is not on this client.</summary>
        MinimapBlipAnchor GetOrCreateInterest(int networkId)
        {
            if (_interestByNetId.TryGetValue(networkId, out var existing) && existing != null)
                return existing;

            var go = new GameObject($"MinimapInterest_{networkId}");
            go.hideFlags = HideFlags.HideAndDontSave;
            go.transform.SetParent(_root, false);
            var anchor = go.AddComponent<MinimapBlipAnchor>();
            anchor.Kind = MinimapBlipKind.Ship;
            anchor.IsRosterOnly = true;
            anchor.OwnerNetworkId = networkId;
            anchor.SourceEntity = Entity.Null;
            _interestByNetId[networkId] = anchor;
            return anchor;
        }

        /// <summary>Copies scoreboard fields. Troop fill stays empty — that stream is view-culled.</summary>
        static void ApplyRoster(MinimapBlipAnchor anchor, in ShipWireRoster row)
        {
            anchor.IsRosterOnly = true;
            anchor.OwnerNetworkId = row.NetworkId;
            anchor.Team = (TeamId)row.Team;
            anchor.ShipLevel = row.Level;
            anchor.BranchIndex = row.Branch;
            anchor.ShipFamilyConfigIndex = row.Family;
            anchor.MegaCatalogIndex = row.MegaCatalog;
            // Scoreboard packet carried the hull. Safe to name it even with no ghost.
            anchor.HullIdentityKnown = true;
            // Scoreboard packets do not carry the hull gun. Do not keep a stale bank.
            anchor.HullGunKnown = false;
            anchor.IsMega = (row.Flags & ViewInterestTuning.FlagMega) != 0;
            anchor.IsDead = (row.Flags & ViewInterestTuning.FlagDead) != 0;
            anchor.AwaitingTeamSelection = (row.Flags & ViewInterestTuning.FlagAwaiting) != 0;
            anchor.Kills = row.Kills;
            anchor.GemsDeposited = row.GemsDeposited;
            anchor.PeopleDelivered = row.PeopleDelivered;
            anchor.GemsShared = row.GemsShared;
            anchor.Score = row.Score;
            anchor.CurrentPeople = 0;
            anchor.PeopleCapacity = 0;
        }

        /// <summary>
        /// Identity from a position packet when the roster has not arrived yet.
        /// Level and the Titan flag travel on this packet. Branch, family, and catalog
        /// index do not, so <see cref="MinimapBlipAnchor.HullIdentityKnown"/> stays false
        /// and the leaderboard prints the level alone until the scoreboard row arrives.
        /// </summary>
        static void ApplyBlipIdentity(MinimapBlipAnchor anchor, in ShipWireBlip blip)
        {
            anchor.IsRosterOnly = true;
            anchor.HullGunKnown = false;
            anchor.OwnerNetworkId = blip.NetworkId;
            anchor.Team = (TeamId)blip.Team;
            anchor.ShipLevel = blip.Level;
            anchor.IsMega = (blip.Flags & ViewInterestTuning.FlagMega) != 0;
            anchor.IsDead = (blip.Flags & ViewInterestTuning.FlagDead) != 0;
            anchor.AwaitingTeamSelection = (blip.Flags & ViewInterestTuning.FlagAwaiting) != 0;
            anchor.CurrentPeople = 0;
            anchor.PeopleCapacity = 0;
        }

        /// <summary>
        /// Slides a full-map ship mark toward the latest position sample.
        /// Samples arrive a few times a second, so writing them straight onto the transform
        /// made the X pop. The slide follows the toroidal shortest path. A jump farther than
        /// a ship can fly between samples (respawn, first report) snaps instead.
        /// Map size comes from the rolled size already latched in <see cref="_lastMapWidth"/>.
        /// </summary>
        void PlaceInterest(MinimapBlipAnchor anchor, in ShipWireBlip blip)
        {
            if (anchor == null)
                return;

            // Farther than this between samples is a teleport, not flight.
            const float SnapDistance = 48f;
            var next = new Vector3(blip.X, 0f, blip.Z);
            bool haveMap = ToroidalMapEcs.IsValidMapSize(_lastMapWidth, _lastMapHeight);

            if (!anchor.HasMapPosition)
            {
                anchor.transform.position = next;
                anchor.MapLerpFrom = next;
                anchor.MapLerpTo = next;
                anchor.MapLerpStartTime = Time.unscaledTime;
                anchor.HasMapPosition = true;
                return;
            }

            bool newSample = (anchor.MapLerpTo - next).sqrMagnitude > 0.0025f;
            if (newSample)
            {
                float3 from = new float3(anchor.transform.position.x, 0f, anchor.transform.position.z);
                float3 to = new float3(next.x, 0f, next.z);
                float3 offset = haveMap
                    ? ToroidalMapEcs.ShortestOffsetXZ(from, to, _lastMapWidth, _lastMapHeight)
                    : to - from;
                if (math.lengthsq(offset) > SnapDistance * SnapDistance)
                {
                    anchor.transform.position = next;
                    anchor.MapLerpFrom = next;
                    anchor.MapLerpTo = next;
                    anchor.MapLerpStartTime = Time.unscaledTime;
                    return;
                }

                anchor.MapLerpFrom = anchor.transform.position;
                anchor.MapLerpTo = next;
                anchor.MapLerpStartTime = Time.unscaledTime;
            }

            float duration = ViewInterestTuning.BlipInterval;
            float u = duration > 0f
                ? Mathf.Clamp01((Time.unscaledTime - anchor.MapLerpStartTime) / duration)
                : 1f;
            if (!newSample && u >= 1f)
                return;

            float3 start = new float3(anchor.MapLerpFrom.x, 0f, anchor.MapLerpFrom.z);
            float3 end = new float3(anchor.MapLerpTo.x, 0f, anchor.MapLerpTo.z);
            float3 delta = haveMap
                ? ToroidalMapEcs.ShortestOffsetXZ(start, end, _lastMapWidth, _lastMapHeight)
                : end - start;
            float3 pos = start + delta * u;
            if (haveMap)
                pos = ToroidalMapEcs.Wrap(pos, _lastMapWidth, _lastMapHeight);
            anchor.transform.position = new Vector3(pos.x, 0f, pos.z);
        }

        /// <summary>Destroys one off-screen anchor and forgets its network id.</summary>
        void RemoveInterest(int networkId)
        {
            if (!_interestByNetId.TryGetValue(networkId, out var anchor))
                return;

            if (anchor != null)
                Destroy(anchor.gameObject);
            _interestByNetId.Remove(networkId);
        }

        void RebuildLists()
        {
            // --- Rebuild cache ---
            _ships.Clear();
            _planets.Clear();
            _homePlanets.Clear();
            _asteroids.Clear();
            _gemMoons.Clear();

            foreach (var anchor in _anchors.Values)
            {
                if (anchor == null)
                    continue;

                switch (anchor.Kind)
                {
                    case MinimapBlipKind.Ship:
                        _ships.Add(anchor);
                        break;
                    case MinimapBlipKind.Planet:
                        _planets.Add(anchor);
                        break;
                    case MinimapBlipKind.HomePlanet:
                        _homePlanets.Add(anchor);
                        break;
                    case MinimapBlipKind.Asteroid:
                        _asteroids.Add(anchor);
                        break;
                }
            }

            foreach (var moon in _gemMoonsByPlanetId.Values)
            {
                if (moon != null)
                    _gemMoons.Add(moon);
            }
        }
    }
}
