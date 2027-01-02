using System.Collections.Generic;
using Stopwatch = System.Diagnostics.Stopwatch;
using TitanOrbit;
using TitanOrbit.Audio;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Entities;
using TitanOrbit.Generation;
using TitanOrbit.Diagnostics;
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
    /// GameObject proxies for ghost entities. Transforms come from <see cref="GhostPresentationTransformCache"/>
    /// (published in NetCode PresentationSystemGroup by <see cref="ShipVisualSyncSystem"/>), not raw sim ECS.
    /// Proxies are render shells only — no extra movement smoothing on the local owner.
    /// <para>
    /// [TITAN-ORBIT] Join load: GhostSpawn Instantiates → Pending drain → GameObject proxies
    /// (few per frame). Loading bar numerator is <see cref="MapLoadingProxyCount"/> /
    /// <c>MapSessionMetaCache.LoadingTotalSteps</c> — see <see cref="EcsGameBridge.TryGetJoinLoadProgress"/>.
    /// Drain runs during Settling too so GO Instantiates happen under the loading screen, not after 100%.
    /// </para>
    /// </summary>
    [DefaultExecutionOrder(66000)]
    public class EcsWorldVisualizer : MonoBehaviour
    {
        /// <summary>
        /// [HYBRID] Live visualizer for UI bridges (minimap) that must not <c>ToEntityArray</c>
        /// map bodies under <see cref="ClientJoinSettleCache.TransformQuarantine"/>.
        /// </summary>
        public static EcsWorldVisualizer Active { get; private set; }

        /// <summary>
        /// Inspector / Awake-resolved ship family used for hybrid hull Instantiates.
        /// Join-load graphics warmup reads this so the hidden starting-hull probe matches
        /// the chassis the player will spawn.
        /// </summary>
        public ShipFamilyDefinition ResolvedShipFamily => shipFamily;

        /// <summary>
        /// Max new world-body GameObject Instantiates per frame after join settle.
        /// Loading bar advances when these Instantiates succeed (proxy count / meta N).
        /// </summary>
        const int MaxNewWorldBodyProxiesPerFrame = 48;

        /// <summary>
        /// Cap while GhostSpawn Instantiates are still draining (Settling).
        /// Instantiates of relevant ghosts are 16/frame — keep GO create modest so Instantiates + GO do not flood one frame.
        /// Still drains every frame so the loading screen absorbs map-build cost.
        /// </summary>
        const int MaxNewWorldBodyProxiesWhileSettling = 8;

        /// <summary>
        /// Planet prefabs (each one builds its moon visual) while the loading bar is on moons.
        /// Two per frame so "Loading moons N / target" can tick; asteroids keep the rest of the budget.
        /// A full post-settle budget of 48 would hitch one frame and freeze the bar.
        /// </summary>
        const int MaxPlanetProxiesWhileMoonsPending = 2;
        const string DefaultShipFamilyAssetPath = "Assets/Prefabs/Ships/AstroEagle/AstroEagleShipFamily.asset";
        const string DefaultHomePlanetPath = "Assets/Prefabs/HomePlanet.prefab";
        const string DefaultNeutralPlanetPath = "Assets/Prefabs/Planet.prefab";
        const string DefaultAsteroidPath = "Assets/Prefabs/Asteroid.prefab";
        const string DefaultGemPath = "Assets/Prefabs/Gem.prefab";
        const string DefaultPeopleTransportPath = "Assets/Prefabs/PeopleTransport.prefab";

        // --- Inspector references (designer-tunable visual prefabs) ---

        [Header("Ships")]
        /// <summary>Ship family ScriptableObject — chassis prefabs per level and team materials.</summary>
        [SerializeField] ShipFamilyDefinition shipFamily;
        /// <summary>Optional single prefab override when shipFamily is unset.</summary>
        [SerializeField] GameObject shipVisualPrefab;
        /// <summary>
        /// Presentation multiplier on top of ECS <see cref="LocalTransform.Scale"/>. That scale is 1
        /// for regular ships (their parts grow instead), and the catalog size for Titans. Draw scale is Scale × this.
        /// </summary>
        [SerializeField] float shipVisualScale = BodyCollisionMath.ShipPresentationScale;
        /// <summary>Fallback muzzle offset when ship entity lacks <see cref="ShipWeaponConfig"/>.</summary>
        [SerializeField] float defaultMuzzleOffset = 2f;

        [Header("Planets & Bodies")]
        [SerializeField] GameObject homePlanetVisualPrefab;
        [SerializeField] GameObject neutralPlanetVisualPrefab;
        [SerializeField] GameObject asteroidVisualPrefab;
        [SerializeField] GameObject gemVisualPrefab;
        [SerializeField] GameObject peopleTransportVisualPrefab;
        /// <summary>Team-tinted planet materials — shared with WorldBodyVisualApplier.</summary>
        [SerializeField] PlanetMaterialPool planetMaterialPool;

        [Header("Combat VFX")]
        [SerializeField] BulletVfxBank bulletVfxBank;
        [SerializeField] int defaultBulletBankIndex;
        [SerializeField] float defaultBulletScaleMultiplier = 1f;

        [Header("Ship Propulsion VFX")]
        [SerializeField] ShipPropulsionVisualApplier.Settings propulsionVfxSettings;

        // Ship bank + pitch knobs live on ShipBankVisualSettings (Resources default, family field, or MegaShipCatalog).

        // --- Runtime proxy registries (entity → GameObject) ---

        /// <summary>All active ECS entity → visual proxy instances.</summary>
        readonly Dictionary<Entity, GameObject> _proxies = new Dictionary<Entity, GameObject>();
        /// <summary>Bullet entities with stretch-trail cosmetic component attached.</summary>
        readonly Dictionary<Entity, ClientBulletStretchVisual> _bulletStretchVisuals = new Dictionary<Entity, ClientBulletStretchVisual>();
        /// <summary>Ship network id for <see cref="ShipWeaponProxyRegistry"/> weapon mount lookup.</summary>
        readonly Dictionary<Entity, int> _proxyNetworkIds = new Dictionary<Entity, int>();
        /// <summary>Last applied ship level — triggers proxy rebuild on upgrade.</summary>
        readonly Dictionary<Entity, int> _proxyShipLevels = new Dictionary<Entity, int>();
        /// <summary>
        /// Last applied upgrade-tree branch — must rebuild when branch changes at the same level
        /// (debug free-tree / hull swap), not only when ShipLevel changes.
        /// </summary>
        readonly Dictionary<Entity, int> _proxyBranchIndices = new Dictionary<Entity, int>();
        /// <summary>
        /// Last applied chassis id string — exact hull identity for hybrid proxies under TransformQuarantine.
        /// </summary>
        readonly Dictionary<Entity, string> _proxyChassisIds = new Dictionary<Entity, string>();
        /// <summary>Last applied team — triggers material swap on capture.</summary>
        readonly Dictionary<Entity, TeamId> _proxyTeams = new Dictionary<Entity, TeamId>();
        readonly Dictionary<Entity, int> _proxyAccentKeys = new Dictionary<Entity, int>();
        /// <summary>Planet visual identity — rebuild when home/team/level/id changes.</summary>
        readonly Dictionary<Entity, PlanetVisualKey> _proxyPlanetVisuals = new Dictionary<Entity, PlanetVisualKey>();

        /// <summary>
        /// Match seed and water range last applied to this planet. A new map seed, or an
        /// edit to <see cref="PlanetMaterialPool"/> min/max, rolls the oceans again once.
        /// </summary>
        readonly Dictionary<Entity, PlanetSurfaceWaterRoll> _planetSurfaceWaterSeeds =
            new Dictionary<Entity, PlanetSurfaceWaterRoll>();

        struct PlanetSurfaceWaterRoll
        {
            public uint Seed;
            public float Min;
            public float Max;
        }

        /// <summary>
        /// Last applied display tint team per asteroid proxy (after overlap → prefer-local resolve).
        /// Skip GetComponent/tint work every SyncAllProxies when unchanged.
        /// </summary>
        readonly Dictionary<Entity, TeamId> _proxyAsteroidTerritory = new Dictionary<Entity, TeamId>();

        /// <summary>Last applied bonus-gem tint flag per gem proxy (skip retint every sync).</summary>
        readonly Dictionary<Entity, GemVisualTint> _proxyGemBonusTint = new Dictionary<Entity, GemVisualTint>();

        /// <summary>
        /// Local scoop fade: 0 = normal tint, 1 = this ship cannot pull yet
        /// (alpha 0.3 — own cargo spill, or another ship's asteroid first dibs),
        /// 2 = delay elapsed (alpha 1).
        /// </summary>
        readonly Dictionary<Entity, byte> _proxyGemSelfPickupFade = new Dictionary<Entity, byte>();

        /// <summary>
        /// [TITAN-ORBIT] Client topology revision last used for asteroid tint PIT.
        /// Full PIT for every rock on every PublishClient was ~2+ ms — revision + budget instead.
        /// </summary>
        int _lastAsteroidTintGraphRevision = int.MinValue;

        /// <summary>Viewer team latched with <see cref="_lastAsteroidTintGraphRevision"/>.</summary>
        TeamId _lastAsteroidTintViewerTeam = TeamId.None;

        /// <summary>
        /// <see cref="PlanetConnectionPresentationTriangles.RebuildStamp"/> last used to drop
        /// latched rock tints. Vertex resolves can change the drawn set without a graph republish.
        /// </summary>
        int _lastAsteroidTintPresentationStamp = int.MinValue;

        /// <summary>
        /// Last asteroid walked by the territory-tint budget. The next sync continues after
        /// this entity so unlatched rocks are not stuck behind the same first slice.
        /// </summary>
        Entity _asteroidTintResume;

        /// <summary>Max asteroid territory PIT evaluations per visual sync frame.</summary>
        const int MaxAsteroidTerritoryTintsPerFrame = 24;

        /// <summary>Cached local ship entity for dedicated-client weapon VFX (avoids per-frame query).</summary>
        Entity _cachedDedicatedLocalShipEntity;
        /// <summary>Cached local ship entity for transform sync and camera pose feed.</summary>
        Entity _cachedLocalPlayerShipEntity;

        /// <summary>Guards VR / multi-camera double onBeforeRender in the same frame.</summary>
        int _lastVisualSyncFrame = -1;

        /// <summary>
        /// [TITAN-ORBIT] Process-wide latch so duplicate EcsWorldVisualizer instances cannot both
        /// SyncAllProxies the same frame (duplicate instances were interleaving work).
        /// </summary>
        static int s_GlobalVisualSyncFrame = -1;

        /// <summary>
        /// [TITAN-ORBIT] Local-ship (or camera) XZ used as toroidal display reference this frame.
        /// Remotes and world bodies unwrap toward this point so seams stay seamless.
        /// </summary>
        Vector3 _toroidalReference;

        /// <summary>True when <see cref="_toroidalReference"/> was resolved for the current sync.</summary>
        bool _hasToroidalReference;

        /// <summary>
        /// Planet id the local ship is orbiting or moon-docked on this frame (0 = none).
        /// That planet uses force-nearest display tiles so the ring does not lag across seams.
        /// </summary>
        int _forceNearestPlanetId;

        /// <summary>
        /// New planet/asteroid/gem proxies created this frame (reset in SyncAllProxies).
        /// Used with <see cref="ClientJoinSettleCache.Settling"/> to rate-limit Instantiates.
        /// </summary>
        int _newWorldBodyProxiesThisFrame;

        /// <summary>
        /// Asteroid entities already handled for kill hide (HitRpc or IsDestroyed detect).
        /// Prevents double-hide work. Gem visuals come from networked gem Instantiates only.
        /// </summary>
        readonly HashSet<Entity> _asteroidBurstFired = new HashSet<Entity>();

        /// <summary>
        /// World-body proxies posed at least once. The camera-rect cull uses the GameObject
        /// position, so a brand-new proxy is synced once before it can hide.
        /// </summary>
        readonly HashSet<Entity> _proxyViewPlaced = new HashSet<Entity>();

        /// <summary>
        /// Last known asteroid pose/value so we can burst even if the ghost despawns before
        /// the client observes <see cref="AsteroidState.IsDestroyed"/>.
        /// </summary>
        readonly Dictionary<Entity, AsteroidBurstCache> _asteroidLastKnown = new Dictionary<Entity, AsteroidBurstCache>();

        /// <summary>
        /// Cached visual kind per proxy — avoids per-frame <c>string.IndexOf</c> over ~300 names
        /// (was a major SyncAllProxies cost in debug session 74383c).
        /// </summary>
        readonly Dictionary<Entity, ProxyVisualKind> _proxyKinds = new Dictionary<Entity, ProxyVisualKind>();

        /// <summary>Asteroid proxy keys only — DetectAsteroidGemBursts must not walk ships/planets/gems.</summary>
        readonly HashSet<Entity> _asteroidProxyEntities = new HashSet<Entity>();

        /// <summary>
        /// Bumps when an asteroid mesh is created, parked, or handed to a new entity.
        /// A respawn keeps the rock count the same (one mesh leaves, one mesh returns),
        /// so the minimap cannot watch the count — it watches this counter.
        /// </summary>
        int _asteroidProxyGeneration;

        /// <summary>
        /// Generation of the live asteroid-mesh set. <see cref="MinimapEcsEntitySync"/>
        /// copies asteroid blips when this changes, instead of waiting out the 6 second
        /// full anchor rebuild. A mined rock's faded diamond then becomes a solid one
        /// the frame the respawned mesh exists.
        /// </summary>
        public int AsteroidProxyGeneration => _asteroidProxyGeneration;

        /// <summary>Layout slot for each live asteroid proxy so a kill can park that same GameObject.</summary>
        readonly Dictionary<Entity, int> _asteroidLayoutSlots = new Dictionary<Entity, int>();

        /// <summary>Gem proxy keys — comms "Gems" walks this, never asteroids.</summary>
        readonly HashSet<Entity> _gemProxyEntities = new HashSet<Entity>();

        /// <summary>Ship proxy keys — pose sync walks this instead of a per-frame ship gather.</summary>
        readonly HashSet<Entity> _shipProxyEntities = new HashSet<Entity>();

        /// <summary>Scratch copy of ship keys so Ensure/Sync can DestroyProxy without enumerating the set.</summary>
        readonly List<Entity> _shipEnsureScratch = new List<Entity>(16);

        /// <summary>Reused Pending/SpawnRequest drain batch (no List alloc per frame).</summary>
        readonly List<Entity> _pendingBodyBatchScratch = new List<Entity>(48);

        /// <summary>Reused urgent-gem Instantiates drain (was <c>new List</c> every LateUpdate).</summary>
        readonly List<Entity> _urgentGemScratch = new List<Entity>(8);

        World _cachedQueryWorld;
        EntityQuery _pendingBodiesQuery;
        EntityQuery _shipQuery;
        EntityQuery _localTaggedShipQuery;
        EntityQuery _ownedShipQuery;
        bool _queriesValid;

        /// <summary>Reused each sync — allocating a 300+ entity HashSet every frame caused GC hitch.</summary>
        readonly HashSet<Entity> _aliveScratch = new HashSet<Entity>();

        /// <summary>Reused prune list for dead proxy entities.</summary>
        readonly List<Entity> _removeScratch = new List<Entity>(64);

        /// <summary>
        /// Reused list for quarantine-safe planet/asteroid registry repair walks
        /// (missing GO after second Local Host — never a full ECS map gather).
        /// </summary>
        readonly List<Entity> _registryRepairScratch = new List<Entity>(64);

        /// <summary>
        /// Scratch candidates for <see cref="ShipTopOfTeamRoles"/> while syncing ship proxies
        /// (nameplate role icons). Filled from <c>ShipMatchStats</c> already read in the ship loop.
        /// </summary>
        readonly List<ShipTopOfTeamRoles.Candidate> _nameplateRoleCandidates =
            new List<ShipTopOfTeamRoles.Candidate>(32);

        /// <summary>
        /// Ship proxies waiting for nameplate paint after role recompute this frame.
        /// Avoids a second ship <c>ToEntityArray</c> — collect during sync, apply after Recompute.
        /// </summary>
        readonly List<PendingShipNameplate> _pendingShipNameplates = new List<PendingShipNameplate>(32);

        /// <summary>Per-owner 1-based team rank from the last nameplate flush.</summary>
        readonly Dictionary<int, int> _nameplateRankByNetworkId = new Dictionary<int, int>(32);

        /// <summary>One ship row deferred until top-of-team winners + ranks are known.</summary>
        struct PendingShipNameplate
        {
            public GameObject Go;
            public int NetworkId;
            public ShipState Ship;
            public int Score;
            /// <summary>
            /// True when the ship is fully moon-docked — nameplate stays hidden for that state.
            /// </summary>
            public bool IsLandedOnMoon;

            /// <summary>
            /// True when the ship is stowed in a planetary defense turret — nameplate stays hidden.
            /// </summary>
            public bool IsStowedInTurret;

            /// <summary>
            /// True when the hull is a purchased MEGA — plate sits above mid-center, not under the ship.
            /// </summary>
            public bool IsMega;
        }

        /// <summary>
        /// Max SpawnRequest tags added per frame from Instantiates registries when the GO dict
        /// is missing a proxy. Keeps structural adds modest under Settling.
        /// </summary>
        const int MaxRegistryProxyRepairsPerFrame = 16;

        /// <summary>Incremental world-body count (planet/asteroid/gem/transport) — no full recount/frame.</summary>
        int _worldBodyProxyCountCached;

        /// <summary>Incremental planet+asteroid count for the loading bar.</summary>
        int _mapLoadingProxyCountCached;

        /// <summary>Proxy category for hot-path sync / counts / destroy.</summary>
        enum ProxyVisualKind : byte
        {
            Other = 0,
            Planet = 1,
            Asteroid = 2,
            Gem = 3,
            Ship = 4,
            PeopleTransport = 5,
        }

        struct AsteroidBurstCache
        {
            public float3 Position;
            public float RemainingGems;
        }

        /// <summary>Local-player ship proxy on dedicated clients / host ClientWorld viz.</summary>
        public GameObject LocalPlayerShipProxy { get; private set; }

        /// <summary>
        /// [HYBRID] Live visual hull Transform for local muzzle VFX (updated in LateUpdate before
        /// <see cref="ClientLocalBulletVfxBridge"/> / <see cref="BulletVfxDriver"/>).
        /// </summary>
        public static Transform LocalPlayerShipVisualRoot { get; private set; }

        /// <summary>
        /// Planet + asteroid + gem GameObject proxies currently alive.
        /// </summary>
        public static int WorldBodyProxyCount { get; private set; }

        /// <summary>
        /// Planet + asteroid GameObject proxies only — loading-bar numerator.
        /// Matches <c>MapSessionMetaCache.LoadingTotalSteps</c> (homes + neutrals + asteroids).
        /// Do not count gems/transports; those are not part of the map-build total.
        /// </summary>
        public static int MapLoadingProxyCount { get; private set; }

        /// <summary>
        /// [UNITY] Clears static proxy counters when entering Play Mode without Domain Reload.
        /// Without this, a prior session's <see cref="MapLoadingProxyCount"/> (e.g. 272) survives
        /// and can lie to the loading bar until the first successful <see cref="SyncAllProxies"/>.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStaticProxyCountsForPlayMode()
        {
            ResetLoadingProxyCounts();
        }

        /// <summary>
        /// Zeros published loading / world-body proxy numerators <b>and</b> the Active instance
        /// caches. Call on Play Mode enter and when leaving <c>NetworkStreamInGame</c>.
        /// <para>
        /// [TITAN-ORBIT] Without clearing <c>_mapLoadingProxyCountCached</c>, the next
        /// <see cref="SyncAllProxies"/> republished a stale numerator across Play without Domain
        /// Reload (false complete or wrong bar).
        /// </para>
        /// </summary>
        public static void ResetLoadingProxyCounts()
        {
            // --- Zero published numerators only (Play Mode enter / Domain Reload off) ---
            // [TITAN-ORBIT] Do NOT Destroy hybrid GOs here. SubsystemRegistration and count resets
            // used to call ClearAllProxies while a session was still alive → Active=null + empty
            // registries → SyncAllProxies stopped → ships/moons frozen until quit Play.
            // Full GO teardown is TearDownHybridProxiesForSessionEnd (leave NetworkStreamInGame).
            if (Active != null)
                Active.ResetInstanceLoadingCounts();

            MapLoadingProxyCount = 0;
            WorldBodyProxyCount = 0;
            LocalPlayerShipVisualRoot = null;
            s_GlobalVisualSyncFrame = -1;
            ClientJoinSettleCache.SetMapProxyBuildReady(false);
            // Keep Active pointing at a live visualizer so LateUpdate sync does not starve.
            // Callers that truly leave the session should call TearDownHybridProxiesForSessionEnd.
        }

        /// <summary>
        /// Destroys every hybrid proxy GameObject and drops Active.
        /// Call only when leaving <c>NetworkStreamInGame</c> / ending the match session.
        /// </summary>
        public static void TearDownHybridProxiesForSessionEnd()
        {
            if (Active != null)
                Active.ClearAllProxiesForSessionReset();

            MapLoadingProxyCount = 0;
            WorldBodyProxyCount = 0;
            LocalPlayerShipVisualRoot = null;
            Active = null;
            s_GlobalVisualSyncFrame = -1;
            ClientJoinSettleCache.SetMapProxyBuildReady(false);
            PlanetGemMoonVisualRegistry.Clear();
        }

        /// <summary>
        /// Destroys every hybrid proxy GameObject and zeros incremental loading counts.
        /// </summary>
        void ClearAllProxiesForSessionReset()
        {
            // --- Snapshot keys (DestroyProxy mutates _proxies) ---
            _removeScratch.Clear();
            foreach (var kv in _proxies)
                _removeScratch.Add(kv.Key);

            for (int i = 0; i < _removeScratch.Count; i++)
                DestroyProxy(_removeScratch[i]);

            _proxies.Clear();
            _proxyKinds.Clear();
            // DestroyProxy already dropped each rock. This catches any key that survived.
            if (_asteroidProxyEntities.Count > 0)
            {
                _asteroidProxyEntities.Clear();
                _asteroidProxyGeneration++;
            }
            _gemProxyEntities.Clear();
            _asteroidBurstFired.Clear();
            _asteroidLastKnown.Clear();
            _proxyGemBonusTint.Clear();
            _proxyGemSelfPickupFade.Clear();
            ResetInstanceLoadingCounts();
        }

        /// <summary>
        /// Zeros this visualizer's incremental proxy counters without destroying GameObjects.
        /// Used only when counts must be republished without tearing the GO map down.
        /// </summary>
        void ResetInstanceLoadingCounts()
        {
            _mapLoadingProxyCountCached = 0;
            _worldBodyProxyCountCached = 0;
        }

        /// <summary>Composite key for planet proxy rebuild — any field change forces new visual.</summary>
        struct PlanetVisualKey : System.IEquatable<PlanetVisualKey>
        {
            public bool IsHome;
            public TeamId Team;
            public int PlanetLevel;
            public int PlanetId;

            public bool Equals(PlanetVisualKey other) =>
                IsHome == other.IsHome && Team == other.Team && PlanetLevel == other.PlanetLevel && PlanetId == other.PlanetId;
        }

        /// <summary>
        /// [UNITY] Loads default prefabs and ScriptableObjects when inspector references are empty.
        /// Runs once at scene start before any LateUpdate proxy sync.
        /// </summary>
        void Awake()
        {
#if UNITY_SERVER && !UNITY_EDITOR
            enabled = false;
            return;
#endif
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
            {
                enabled = false;
                return;
            }

            // --- Resolve designer assets (editor paths; player builds use serialized refs) ---
            if (shipFamily == null)
                shipFamily = LoadDefaultShipFamily();
            if (planetMaterialPool == null)
                planetMaterialPool = WorldBodyVisualApplier.LoadDefaultMaterialPool();
            if (homePlanetVisualPrefab == null)
                homePlanetVisualPrefab = LoadDefaultPrefab(DefaultHomePlanetPath);
            if (neutralPlanetVisualPrefab == null)
                neutralPlanetVisualPrefab = LoadDefaultPrefab(DefaultNeutralPlanetPath);
            if (asteroidVisualPrefab == null)
                asteroidVisualPrefab = LoadDefaultPrefab(DefaultAsteroidPath);
            if (gemVisualPrefab == null)
                gemVisualPrefab = GemVisualApplier.LoadDefaultGemPrefab();
            // [TITAN-ORBIT] Gem visuals rent from a pool — prewarm so destroy bursts do not Instantiates.
            GemVisualPool.EnsurePrefab(gemVisualPrefab);
            GemVisualPool.Prewarm(GemVisualPool.DefaultPrewarmCount);
            if (peopleTransportVisualPrefab == null)
                peopleTransportVisualPrefab = PeopleTransportVisualApplier.LoadDefaultPrefab();
            if (peopleTransportVisualPrefab == null)
                peopleTransportVisualPrefab = LoadDefaultPrefab(DefaultPeopleTransportPath);
            if (bulletVfxBank == null)
                bulletVfxBank = BulletVfxBank.LoadDefault();
            if (bulletVfxBank != null)
                BulletVisualScale.ActiveUpgradeVisualScaleMultiplier =
                    bulletVfxBank.UpgradeVisualScaleMultiplier;
            // --- Propulsion jet flames (player builds need Resources) ---
            // [TITAN-ORBIT] SampleScene often serializes an empty thrusterJetFlameBank. Awake must
            // load ModularJetFlame2 via Resources (Windows) — AssetDatabase-only defaults left
            // thrusters dark in player builds while Editor still showed flames.
            // Do not require engineVfxPrefab: defaults intentionally leave it null so only
            // Thruster_* mounts get aft-oriented flames.
            if (propulsionVfxSettings.thrusterJetFlameBank == null ||
                propulsionVfxSettings.thrusterJetFlameBank.Count == 0)
            {
                propulsionVfxSettings = ShipPropulsionVisualApplier.LoadDefaultSettings();
            }
            else
            {
                // [TITAN-ORBIT] Scene may serialize useThrusterVfxForAcceleration:0 / zeroed
                // transition knobs. Thrusters are always input-driven in code now; still repair
                // zeroed blend speed so flames do not pop or stick.
                propulsionVfxSettings.useThrusterVfxForAcceleration = true;
                if (propulsionVfxSettings.thrusterVfxTransitionSpeed <= 0.01f)
                    propulsionVfxSettings.thrusterVfxTransitionSpeed = 3f;
            }

            // --- Ship banking (cosmetic roll) ---
            // [TITAN-ORBIT] Shared profile on Resources/ShipBankVisualSettings; families may
            // override via ShipFamilyDefinition.bankVisualSettings. MEGAs bind
            // MegaShipCatalog.bankVisualSettings on the hybrid proxy instead of this cache.
            PublishShipBankVisualSettings();
        }

        /// <summary>
        /// Points <see cref="ShipBankVisualSettingsCache"/> at the shared Resources default
        /// so Entities Graphics and turret bank match hybrid proxies that have no family bind.
        /// </summary>
        void PublishShipBankVisualSettings()
        {
            ShipBankVisualSettingsCache.Publish(ShipBankVisualSettings.LoadDefault());
            ShipBankVisualSettingsCache.PublishDefaultIfNeeded();
        }

        /// <summary>
        /// [HYBRID] Subscribe to render-phase sync — runs after NetCode PresentationSystemGroup
        /// and after LateUpdate, so GhostPresentationTransformCache is populated for this frame.
        /// </summary>
        void OnEnable()
        {
            // --- Singleton for quarantine-safe UI ---
            // [TITAN-ORBIT] Minimap walks this instance's proxy dictionary instead of ECS gathers.
            Active = this;
            // [TITAN-ORBIT] Re-publish banking knobs in case Awake ran before serialized values settled.
            PublishShipBankVisualSettings();
            Application.onBeforeRender += OnBeforeRenderSync;

            // --- Territory triangle world drawer (Shapes) ---
            // [HYBRID] Reads PlanetConnectionGraphCache — no map-body ECS gathers.
            PlanetConnectionShapesVisual.EnsureExists();
            MapSeamDebugVisual.EnsureExists();
        }

        /// <summary>[UNITY] Unsubscribe to avoid leaks when the visualizer is destroyed.</summary>
        void OnDisable()
        {
            Application.onBeforeRender -= OnBeforeRenderSync;
            // --- Drop instance numerator so second Play cannot republish a stale cache ---
            ResetInstanceLoadingCounts();
            if (Active == this)
            {
                Active = null;
                MapLoadingProxyCount = 0;
                WorldBodyProxyCount = 0;
                ClientJoinSettleCache.SetMapProxyBuildReady(false);
            }

            // Force full asteroid tint recompute next enable (viewer team / graph may change).
            _lastAsteroidTintGraphRevision = int.MinValue;
            _lastAsteroidTintViewerTeam = TeamId.None;
            _lastAsteroidTintPresentationStamp = int.MinValue;
            _asteroidTintResume = Entity.Null;
            DisposeVisualizerQueries();
        }

        /// <summary>
        /// [UNITY] Drop static loading numerators when this visualizer is destroyed (Play Mode exit
        /// without Domain Reload leaves statics otherwise).
        /// </summary>
        void ClearProxyCountStaticsIfOwner()
        {
            // --- Only clear if our instance counts were the published ones ---
            // Avoid wiping a newer Active visualizer's totals mid-handoff.
            if (Active != null && Active != this)
                return;

            MapLoadingProxyCount = 0;
            WorldBodyProxyCount = 0;
            LocalPlayerShipVisualRoot = null;
            _mapLoadingProxyCountCached = 0;
            _worldBodyProxyCountCached = 0;
        }

        /// <summary>
        /// Copies entity keys of live hybrid GameObject proxies into <paramref name="dst"/>.
        /// Walks the managed dictionary only — never runs an ECS <c>ToEntityArray</c> over asteroids/planets.
        /// Safe under <see cref="ClientJoinSettleCache.TransformQuarantine"/> for minimap rebuilds.
        /// </summary>
        /// <param name="dst">Cleared then filled with entities that currently have a non-null proxy.</param>
        public void CopyLiveProxyEntities(List<Entity> dst)
        {
            // --- Managed registry walk (no Burst gather) ---
            if (dst == null)
                return;

            dst.Clear();
            foreach (var kv in _proxies)
            {
                // Skip destroyed GameObjects; entity may still exist briefly.
                if (kv.Value != null)
                    dst.Add(kv.Key);
            }
        }

        /// <summary>
        /// Copies asteroid hybrid-proxy entity keys into <paramref name="dst"/> (clears first).
        /// Used by phantom-collision debug scans — never a full ECS asteroid gather.
        /// </summary>
        public void CopyAsteroidProxyEntitiesTo(List<Entity> dst)
        {
            if (dst == null)
                return;
            dst.Clear();
            foreach (Entity e in _asteroidProxyEntities)
                dst.Add(e);
        }

        /// <summary>
        /// Drops one asteroid mesh key and publishes <see cref="AsteroidProxyGeneration"/>
        /// when the set actually changed. Safe to call for ships and gems — a miss does
        /// not bump the counter.
        /// </summary>
        void ForgetAsteroidProxy(Entity entity)
        {
            if (_asteroidProxyEntities.Remove(entity))
                _asteroidProxyGeneration++;
        }

        /// <summary>
        /// Records one asteroid mesh key. The generation bumps only when the entity
        /// was not already in the set (a second register of the same rock is not a respawn).
        /// </summary>
        void RememberAsteroidProxy(Entity entity)
        {
            if (_asteroidProxyEntities.Add(entity))
                _asteroidProxyGeneration++;
        }

        /// <summary>
        /// Copies ship hybrid-proxy entity keys into <paramref name="dst"/> (clears first).
        /// Dictionary walk only — no ECS ship gather.
        /// </summary>
        public void CopyShipProxyEntitiesTo(List<Entity> dst)
        {
            if (dst == null)
                return;
            dst.Clear();
            foreach (Entity e in _shipProxyEntities)
                dst.Add(e);
        }

        /// <summary>
        /// [HYBRID] Looks up the GameObject proxy for one entity (gem diameter, anchors, etc.).
        /// Dictionary only — no ECS gathers.
        /// </summary>
        public bool TryGetProxy(Entity entity, out GameObject proxy)
        {
            proxy = null;
            if (!_proxies.TryGetValue(entity, out proxy) || proxy == null)
            {
                proxy = null;
                return false;
            }

            return true;
        }

        /// <summary>
        /// [HYBRID] Copies unique <c>sharedMaterial</c>s from live map/ship/gem proxies into
        /// <paramref name="dst"/> so join-load graphics warmup can <c>Camera.Render</c> them.
        /// Dictionary walk only — no ECS gathers. Caps GO scans and new materials per call
        /// so a 300-rock map does not hitch one overlay frame.
        /// </summary>
        /// <param name="dst">Material queue (appended, not cleared).</param>
        /// <param name="seenMaterialIds">Material InstanceIDs already queued this join.</param>
        /// <param name="scannedEntities">Proxy entities already walked this join.</param>
        /// <param name="maxNewMaterials">Stop after this many newly queued materials.</param>
        /// <param name="maxNewProxies">Stop after walking this many not-yet-scanned proxies.</param>
        /// <returns>How many new materials were appended.</returns>
        public int EnqueueUniqueProxySharedMaterials(
            List<Material> dst,
            HashSet<int> seenMaterialIds,
            HashSet<Entity> scannedEntities,
            int maxNewMaterials,
            int maxNewProxies)
        {
            if (dst == null || seenMaterialIds == null || scannedEntities == null)
                return 0;
            if (maxNewMaterials <= 0 || maxNewProxies <= 0)
                return 0;

            int added = 0;
            int proxiesWalked = 0;
            foreach (var kv in _proxies)
            {
                if (proxiesWalked >= maxNewProxies || added >= maxNewMaterials)
                    break;
                if (kv.Key == Entity.Null || kv.Value == null)
                    continue;
                if (!scannedEntities.Add(kv.Key))
                    continue;

                proxiesWalked++;
                var renderers = kv.Value.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer renderer = renderers[i];
                    if (renderer == null)
                        continue;
                    Material[] mats = renderer.sharedMaterials;
                    if (mats == null)
                        continue;
                    for (int m = 0; m < mats.Length; m++)
                    {
                        Material material = mats[m];
                        if (material == null)
                            continue;
                        if (!seenMaterialIds.Add(material.GetInstanceID()))
                            continue;
                        dst.Add(material);
                        added++;
                        if (added >= maxNewMaterials)
                            return added;
                    }
                }
            }

            return added;
        }

        /// <summary>
        /// True when every live proxy key is already in <paramref name="scannedEntities"/>.
        /// Used by join-load warmup to know the current Instantiates set has been sampled.
        /// </summary>
        /// <param name="scannedEntities">Entities the warmup already walked.</param>
        public bool HaveScannedAllProxies(HashSet<Entity> scannedEntities)
        {
            if (scannedEntities == null)
                return false;

            foreach (var kv in _proxies)
            {
                if (kv.Key == Entity.Null || kv.Value == null)
                    continue;
                if (!scannedEntities.Contains(kv.Key))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Hides an asteroid hybrid proxy when <see cref="BulletHitRpc"/> reports Health after = 0.
        /// <para>
        /// [TITAN-ORBIT] Server destroys the rock the same tick it sets IsDestroyed; clients often
        /// never observe Health≤0 / IsDestroyed before ghost despawn. HitRpc is the reliable kill
        /// signal. Gem visuals wait for networked gem Instantiates — server owns pose/velocity;
        /// the client does not invent a local burst.
        /// </para>
        /// </summary>
        /// <param name="entity">Asteroid ghost entity whose proxy should hide.</param>
        /// <returns>True when a proxy was found and hidden (or already inactive).</returns>
        public bool TryHideAsteroidProxyFromHitRpc(Entity entity)
        {
            if (entity == Entity.Null || !_proxies.TryGetValue(entity, out var go) || go == null)
                return false;

            // Mark kill handled so DetectAsteroidGemBursts does not re-process this rock.
            _asteroidBurstFired.Add(entity);

            if (go.activeSelf)
                go.SetActive(false);
            // [TITAN-ORBIT] Cull ECS PhysicsCollider now — visual hide alone left a phantom hull
            // until NetCode despawn (ship bounce on empty space / pose step with stable FPS).
            ClientAsteroidCollisionCull.TryDisablePhysicsCollider(entity);

            // Gem GOs appear only after gem ghosts Instantiates (server GemKinematics / LocalTransform).
            return true;
        }

        /// <summary>
        /// Copies planet proxy entity keys into <paramref name="dst"/> (clears first).
        /// [TITAN-ORBIT] Quarantine-safe — dictionary walk only, never <c>ToEntityArray</c>.
        /// Used by <c>PlanetaryDefenseVisualDriver</c> to place turrets without map-body gathers.
        /// </summary>
        public void CopyPlanetProxyEntities(List<Entity> dst)
        {
            if (dst == null)
                return;
            dst.Clear();
            foreach (var kv in _proxyPlanetVisuals)
            {
                if (kv.Key != Entity.Null)
                    dst.Add(kv.Key);
            }
        }

        /// <summary>
        /// Quarantine-safe planet lookup by <see cref="PlanetState.PlanetId"/>.
        /// Walks hybrid proxy keys only, then per-entity <c>HasComponent</c>/<c>GetComponentData</c> —
        /// never <c>ToEntityArray</c> / full planet archetype gathers (Crash!!! after Settling OFF).
        /// </summary>
        public bool TryGetPlanetPoseByPlanetId(
            EntityManager em,
            int planetId,
            out float3 position,
            out float scale,
            out PlanetState state)
        {
            position = default;
            scale = 1f;
            state = default;
            if (planetId == 0)
                return false;

            // Prefer the planet-visual registry (smaller) then fall back to all proxies.
            foreach (var kv in _proxyPlanetVisuals)
            {
                if (kv.Value.PlanetId != planetId)
                    continue;
                if (!TryReadPlanetPose(em, kv.Key, planetId, out position, out scale, out state))
                    continue;
                return true;
            }

            foreach (var kv in _proxies)
            {
                if (kv.Value == null)
                    continue;
                if (!TryReadPlanetPose(em, kv.Key, planetId, out position, out scale, out state))
                    continue;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Closest planet proxy to <paramref name="aim"/> on the torus.
        /// Walks hybrid dictionaries only — no ECS gather. Used by comms "Orange Planet".
        /// Map size from <see cref="ToroidalMap"/> (bootstrap / session meta).
        /// </summary>
        public bool TryFindClosestPlanet(
            Vector3 aim,
            TeamId teamFilter,
            bool homeOnly,
            out int planetId,
            out Vector3 worldPos,
            TeamId excludeTeam = TeamId.None,
            bool allowFallback = true)
        {
            if (TryFindClosestPlanetFiltered(
                    aim, teamFilter, homeOnly, excludeTeam, out planetId, out worldPos))
                return true;
            if (allowFallback && teamFilter != TeamId.None && excludeTeam == TeamId.None)
                return TryFindClosestPlanetFiltered(
                    aim, TeamId.None, homeOnly, excludeTeam, out planetId, out worldPos);
            return false;
        }

        bool TryFindClosestPlanetFiltered(
            Vector3 aim,
            TeamId teamFilter,
            bool homeOnly,
            TeamId excludeTeam,
            out int planetId,
            out Vector3 worldPos)
        {
            planetId = 0;
            worldPos = default;
            float best = float.MaxValue;
            bool found = false;

            foreach (var kv in _proxyPlanetVisuals)
            {
                if (homeOnly && !kv.Value.IsHome)
                    continue;
                if (teamFilter != TeamId.None && kv.Value.Team != teamFilter)
                    continue;
                if (excludeTeam != TeamId.None && kv.Value.Team == excludeTeam)
                    continue;
                if (kv.Value.PlanetId == 0)
                    continue;
                if (!_proxies.TryGetValue(kv.Key, out GameObject go) || go == null)
                    continue;

                float d = ToroidalMap.ToroidalDistance(aim, go.transform.position);
                if (d >= best)
                    continue;

                best = d;
                planetId = kv.Value.PlanetId;
                worldPos = go.transform.position;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// World pose of a planet proxy by <see cref="PlanetState.PlanetId"/>.
        /// Dictionary walk only — comms viewers resolve the sender's locked planet.
        /// </summary>
        public bool TryGetPlanetWorldPosition(int planetId, out Vector3 worldPos)
        {
            worldPos = default;
            if (planetId == 0)
                return false;

            foreach (var kv in _proxyPlanetVisuals)
            {
                if (kv.Value.PlanetId != planetId)
                    continue;
                if (!_proxies.TryGetValue(kv.Key, out GameObject go) || go == null)
                    continue;
                worldPos = go.transform.position;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Collider-scale planet radius from the visual-body child. Dictionary walk only.
        /// </summary>
        public bool TryGetPlanetColliderRadius(int planetId, out float radius)
        {
            radius = 0f;
            if (planetId == 0)
                return false;

            foreach (var kv in _proxyPlanetVisuals)
            {
                if (kv.Value.PlanetId != planetId)
                    continue;
                if (!_proxies.TryGetValue(kv.Key, out GameObject go) || go == null)
                    continue;

                float scale = 1f;
                if (PlanetVisualBody.TryGet(go.transform, out Transform body) && body != null)
                    scale = Mathf.Max(0.25f, body.localScale.x);
                radius = BodyCollisionMath.GetPlanetBodyRadiusWorld(scale);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Closest live asteroid proxy to <paramref name="aim"/> on the torus.
        /// Optional territory filter (Red / Orange Asteroid) uses live ownership, not the
        /// viewer-biased tint cache. <paramref name="allowFallback"/> may widen to any rock
        /// when the filter misses — callers that named a color should pass false.
        /// Map size from <see cref="ToroidalMap"/>.
        /// </summary>
        public bool TryFindClosestAsteroid(Vector3 aim, TeamId territoryFilter, out Vector3 worldPos)
        {
            return TryFindClosestAsteroid(aim, territoryFilter, out worldPos, out _);
        }

        /// <summary>
        /// Closest live asteroid plus collider-scale radius from proxy scale.
        /// </summary>
        public bool TryFindClosestAsteroid(
            Vector3 aim, TeamId territoryFilter, out Vector3 worldPos, out float radius,
            TeamId excludeTeam = TeamId.None, bool allowFallback = true)
        {
            if (TryFindClosestAsteroidFiltered(aim, territoryFilter, excludeTeam, out worldPos, out radius))
                return true;
            if (allowFallback && territoryFilter != TeamId.None && excludeTeam == TeamId.None)
                return TryFindClosestAsteroidFiltered(aim, TeamId.None, excludeTeam, out worldPos, out radius);
            return false;
        }

        bool TryFindClosestAsteroidFiltered(
            Vector3 aim, TeamId territoryFilter, TeamId excludeTeam, out Vector3 worldPos, out float radius)
        {
            worldPos = default;
            radius = 0f;
            float best = float.MaxValue;
            bool found = false;

            foreach (Entity entity in _asteroidProxyEntities)
            {
                if (!_proxies.TryGetValue(entity, out GameObject go) || go == null)
                    continue;
                if (territoryFilter != TeamId.None || excludeTeam != TeamId.None)
                {
                    // Live PIT ownership — the tint cache prefers the viewer's team on
                    // overlap and may still be empty (budgeted). "Red Asteroid" must
                    // match Red territory, not the nearest painted rock.
                    Vector3 wrapped = ToroidalMap.WrapPosition(go.transform.position);
                    PlanetConnectionPresentationTriangles.GetOwnershipAtPosition(
                        new float3(wrapped.x, 0f, wrapped.z), out byte mask, out _);
                    if (territoryFilter != TeamId.None
                        && !PlanetConnectionGraphLogic.TeamMaskContains(mask, territoryFilter))
                        continue;
                    if (excludeTeam != TeamId.None
                        && PlanetConnectionGraphLogic.TeamMaskContains(mask, excludeTeam))
                        continue;
                }

                float d = ToroidalMap.ToroidalDistance(aim, go.transform.position);
                if (d >= best)
                    continue;

                best = d;
                worldPos = go.transform.position;
                radius = BodyCollisionMath.GetAsteroidBodyRadiusWorld(
                    Mathf.Max(0.1f, go.transform.lossyScale.x));
                found = true;
            }

            return found;
        }

        /// <summary>
        /// Closest live gem proxy to <paramref name="aim"/> on the torus.
        /// Never returns an asteroid. <paramref name="maxRange"/> ≤ 0 is unbounded.
        /// Map size from <see cref="ToroidalMap"/>.
        /// </summary>
        public bool TryFindClosestGem(
            Vector3 aim, float maxRange, out Vector3 worldPos, out float radius)
        {
            worldPos = default;
            radius = 0f;
            float best = float.MaxValue;
            bool found = false;
            float cap = maxRange > 0f ? maxRange : float.MaxValue;

            foreach (Entity entity in _gemProxyEntities)
            {
                if (!_proxies.TryGetValue(entity, out GameObject go) || go == null || !go.activeInHierarchy)
                    continue;

                float d = ToroidalMap.ToroidalDistance(aim, go.transform.position);
                if (d >= best || d > cap)
                    continue;

                best = d;
                worldPos = go.transform.position;
                if (GemVisualDiameterRegistry.TryGetDiameter(entity, out float diameter) && diameter > 0.05f)
                    radius = diameter * 0.5f;
                else
                    radius = Mathf.Max(0.12f, go.transform.lossyScale.x * 0.5f);
                found = true;
            }

            return found;
        }

        /// <summary>Per-entity planet read — safe under TransformQuarantine.</summary>
        static bool TryReadPlanetPose(
            EntityManager em,
            Entity entity,
            int planetId,
            out float3 position,
            out float scale,
            out PlanetState state)
        {
            position = default;
            scale = 1f;
            state = default;
            if (!em.Exists(entity) ||
                !em.HasComponent<PlanetTag>(entity) ||
                !em.HasComponent<PlanetState>(entity) ||
                !em.HasComponent<LocalTransform>(entity))
                return false;

            state = em.GetComponentData<PlanetState>(entity);
            if (state.PlanetId != planetId)
                return false;

            var lt = em.GetComponentData<LocalTransform>(entity);
            position = lt.Position;
            scale = math.max(0.25f, lt.Scale);
            return true;
        }

        /// <summary>
        /// [HYBRID] Per-frame proxy sync — reads presentation transforms, spawns/destroys GameObjects, applies VFX.
        /// Invoked from Application.onBeforeRender (not LateUpdate) so presentation cache is ready.
        /// </summary>
        void OnBeforeRenderSync()
        {
            TryBecomeActiveIfPreferred();
            if (Active != this)
                return;
            SyncAllProxies();
        }

        /// <summary>Fallback when onBeforeRender does not fire (some batch/headless paths).</summary>
        void LateUpdate()
        {
            TryBecomeActiveIfPreferred();
            if (Active != this)
                return;
            SyncAllProxies();
        }

        /// <summary>
        /// If Active is missing or empty while this instance owns hybrids, take Active.
        /// Prevents a leftover empty visualizer from starving the real map proxy owner.
        /// </summary>
        void TryBecomeActiveIfPreferred()
        {
            if (Active == this)
                return;

            // --- Always reclaim when nobody is Active ---
            // [TITAN-ORBIT] Session reset used to set Active=null while TransformQuarantine was
            // briefly false (cache Clear). Then this method refused to reclaim → SyncAllProxies
            // never ran → hybrid ships/planets/moons froze for the rest of Play Mode.
            if (Active == null)
            {
                Active = this;
                return;
            }

            if (Active._proxies.Count == 0)
            {
                // [TITAN-ORBIT] Claim Active while quarantined / settling even with 0 proxies so
                // FlushPending + Pending drain still run under the loading screen.
                if (_proxies.Count > 0 ||
                    ClientJoinSettleCache.Settling ||
                    ClientJoinSettleCache.TransformQuarantine)
                    Active = this;
            }
        }

        void SyncAllProxies()
        {
            // --- One sync per frame across all visualizer instances ---
            if (s_GlobalVisualSyncFrame == Time.frameCount)
                return;
            if (_lastVisualSyncFrame == Time.frameCount)
                return;
            s_GlobalVisualSyncFrame = Time.frameCount;
            _lastVisualSyncFrame = Time.frameCount;

            // One colour compare per frame so AsteroidSettings.DefaultGemColor updates live crystals.
            GemVisualApplier.RefreshStandardTintFromSettings();

            var world = PickVisualizationWorld();
            if (world == null || !world.IsCreated)
                return;

            var em = world.EntityManager;
            BindVisualizerQueries(em);
            _newWorldBodyProxiesThisFrame = 0;
            // [TITAN-ORBIT] Reuse scratch set — SyncAllProxies hitched with ~320 proxies when
            // allocating a fresh HashSet every frame + string name scans.
            var alive = _aliveScratch;
            alive.Clear();
            bool settling = ClientJoinSettleCache.Settling;

            // --- Seed-hydrate asteroid kills (sim queued GO teardown) ---
            // [TITAN-ORBIT] Kill frames soft-destroy (cull + hide). Hybrid GOs tear down here.
            // If the ECS rock still exists as a culled zombie, do NOT AsteroidClientEntityRegistry
            // NotifyDestroyed — respawn hard-destroy still needs that registry entry. Full
            // DestroyProxy (registry drop) only when the entity is already gone.
            // Never DestroyProxy a ship hull from this queue.
            ClientLocalAsteroidCombatSync.DrainPendingProxyDestroys(_removeScratch);
            for (int i = 0; i < _removeScratch.Count; i++)
            {
                Entity doomed = _removeScratch[i];
                // Only tear down asteroid (or unknown) proxies — never a ship hull GO.
                if (_proxyKinds.TryGetValue(doomed, out var kind) && kind == ProxyVisualKind.Ship)
                    continue;

                bool softZombie =
                    em.Exists(doomed) &&
                    em.HasComponent<AsteroidTag>(doomed) &&
                    em.HasComponent<ClientSeedHydratedMapBody>(doomed);
                if (softZombie)
                    TearDownAsteroidProxyKeepRegistry(doomed);
                else
                    DestroyProxy(doomed);
            }

            // --- Toroidal display: unbounded local ship; each body picks its own tile ---
            ToroidalDisplay.BeginFrame();
            ToroidalDisplay.SyncMapSize(em);
            _hasToroidalReference = ToroidalDisplay.TryGetReferencePosition(out _toroidalReference);
            // Planet the local ship is glued to (orbit ring / moon dock) — force-nearest tile.
            _forceNearestPlanetId = ResolveForceNearestPlanetId(em);

            // --- Map bodies: drain baked Pending / existing SpawnRequest only ---
            // [TITAN-ORBIT] Player.log 2026-07-18 21:18: MarkSpawnRequestQuery over unqueued
            // asteroids → ArchetypeChunk.GetNativeArray(EntityTypeHandle) NRE → Crash!!!
            // Same failure as the disabled ECS mark system. Do NOT backfill by scanning all
            // asteroids. Visuals require baked MapBodyHybridVisualPending on ghost prefabs
            // (rebake SubScenes / EntityScenes for the Windows player).
            //
            // Drain during Settling (budgeted) so GameObject Instantiates run under the loading
            // bar. Skipping drain until Settling OFF dumped all GO lag after 100% / Join Team.
            // Flush Instantiates-hook SpawnRequest queue first (Windows EntityScenes lack Pending).
            MapBodyHybridVisualInstantiateHook.FlushPending(em);
            // --- Second Local Host: Linked/Pending orphans with no GO ---
            // [TITAN-ORBIT] Registry walk only (Instantiates hook populated). Never ToEntityArray
            // all asteroids/planets under TransformQuarantine.
            RequeueMissingMapBodyProxiesFromRegistries(em);
            // [TITAN-ORBIT] Gems Instantiated this frame — create GO immediately (bypass asteroid budget).
            DrainUrgentGemProxies(em, alive);
            // Immediate local gem explosion when client sees IsDestroyed (do not wait Instantiates).
            // Bullet kills already burst via HitRpc — this walks asteroid keys only (not all proxies).
            DetectAsteroidGemBursts(em);
            SyncExistingWorldBodyProxyTransforms(em, alive);
            DrainPendingWorldBodyProxies(em, alive);

            // --- Ships ---
            // [TITAN-ORBIT] Prefer hybrid GameObject proxies. EG + hybrid dual-path produced:
            // stuck hybrid (nameplate/thrusters/muzzle) at spawn + choppy EG mesh that flew.
            // Thrusters / nameplates / shoot origin are wired to hybrid — keep one owner.
            // UseEntitiesGraphicsForShips already folds WebGL + SRP Batcher; still require no
            // TeamChoice Instantiates window before EG could ever own remotes alone.
            bool egShipsSafe = TitanOrbitPresentationConfig.UseEntitiesGraphicsForShips &&
                               !ClientJoinSettleCache.TransformQuarantine &&
                               !ClientJoinSettleCache.ShouldSkipShipEntityQueries;
            bool hybridShips = !egShipsSafe;
            if (hybridShips)
            {
                // [TITAN-ORBIT] Both EnsureShipProxies AND SyncShipProxyTransforms use ship
                // ToEntityArray — Sync was previously ungated and Crash!!!'d after TeamChoice
                // (Player.log 2026-07-20) while Ensure alone was skipped. Gate both.
                if (!ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                {
                    EnsureShipProxies(em);
                    SyncShipProxyTransforms(em, alive);
                }
                else
                {
                    // --- Local hull only during Instantiates backlog (no ship gather) ---
                    // [TITAN-ORBIT] After Join Team, map Instantiates can keep GhostSpawnBacklog
                    // true for a long time. Seeded local ship Instantiates must still get a hybrid
                    // GO + pose or the player sees a white fallback / stuck "Spawning your ship...".
                    EnsureAndSyncLocalSeededShipProxy(em, alive);
                }
            }

            // --- People transports ---
            // Owned by PeopleTransportVfxDriver (MonoBehaviour Instantiates from VFX bridge).
            // Do not DrawPeopleTransports here — ECS presentation path was unreliable under quarantine.

            // --- Bullets ---
            // [LEGACY] DrawBullets / ProcessBulletHitEvents retired — owned by BulletVfxDriver
            // (BulletSpawnRpc / BulletHitRpc + BulletVfxBridge). Do not re-enable ECS tracer draws
            // under TransformQuarantine (map gathers / Instantiates risk).

            // --- Proxy prune (quarantine-safe: dictionary only, no map-body ToEntityArray) ---
            {
                _removeScratch.Clear();
                foreach (var kv in _proxies)
                {
                    if (kv.Value == null || !em.Exists(kv.Key))
                    {
                        _removeScratch.Add(kv.Key);
                        continue;
                    }

                    if (!_proxyKinds.TryGetValue(kv.Key, out var pruneKind))
                        continue;

                    if (pruneKind == ProxyVisualKind.Ship &&
                        !em.HasComponent<ShipTag>(kv.Key))
                    {
                        // Ghost root is gone but this GameObject is still being moved.
                        _removeScratch.Add(kv.Key);
                        continue;
                    }

                    if (pruneKind == ProxyVisualKind.Gem)
                    {
                        if (!em.HasComponent<GemTag>(kv.Key))
                        {
                            _removeScratch.Add(kv.Key);
                            continue;
                        }

                        if (em.HasComponent<GemState>(kv.Key) &&
                            em.GetComponentData<GemState>(kv.Key).IsConsumed)
                        {
                            _removeScratch.Add(kv.Key);
                            continue;
                        }
                    }
                }

                for (int i = 0; i < _removeScratch.Count; i++)
                    DestroyProxy(_removeScratch[i]);

                if (!ClientJoinSettleCache.TransformQuarantine && !settling)
                    ToroidalDisplay.PruneStale(alive);
            }

            // Incremental counts maintained in RegisterProxyKind / DestroyProxy.
            WorldBodyProxyCount = _worldBodyProxyCountCached;
            MapLoadingProxyCount = _mapLoadingProxyCountCached;

            // --- Join-gate mirror (ECS cannot reference Game) ---
            // [TITAN-ORBIT] Publish after drain so Settling can exit on proxy-ready the next frame
            // without waiting for GhostSpawn idle (314/315 hang).
            ClientJoinSettleCache.SetMapProxyBuildReady(
                EcsGameBridge.IsMapProxyCountReady(out _, out _, out _));

            // Cannon lasers are world-space lines — pin them to the barrels just posed.
            CannonLaserBeamVisual.SyncAfterHullProxies();
        }

        /// <summary>
        /// Camera ground rectangle, not a circle around the ship. Static planets and rocks
        /// outside it turn off. While the camera sees the horizon, rocks outside its real view
        /// turn off too. Gems and transports are not hidden from a stale GameObject.
        /// </summary>
        bool TrySkipWorldBodyOutsideCamera(Entity entity, GameObject go, ProxyVisualKind kind)
        {
            if (!_proxyViewPlaced.Contains(entity))
                return false;

            Transform body = go.transform;
            bool outside = kind == ProxyVisualKind.Asteroid
                ? CameraGroundView.IsAsteroidOutside(body.position, body.localScale.x)
                : CameraGroundView.IsOutside(
                    body.position,
                    kind == ProxyVisualKind.Planet ? CameraGroundView.PlanetMargin : CameraGroundView.BodyMargin);
            if (!outside)
                return false;

            // Gems and transports move. A stale GameObject position would hide one
            // that drifted into a still camera. Only planets and rocks use this path.
            if (kind != ProxyVisualKind.Planet && kind != ProxyVisualKind.Asteroid)
                return false;

            if (go.activeSelf)
                go.SetActive(false);
            return true;
        }

        /// <summary>
        /// Updates poses for world-body proxies already in <see cref="_proxies"/> without scanning
        /// every asteroid entity (safe during GhostSpawn Instantiates). Planets and rocks
        /// outside the camera ground rectangle skip the component read and turn off.
        /// Gems still read their live position and skip tint. Transports skip the pose write.
        /// Gems use ghosted <see cref="GemKinematics"/> for a short presentation extrapolate + lerp
        /// so glide looks continuous between NetCode snapshot samples.
        /// <para>
        /// [TITAN-ORBIT] Toroidal display positions are absolute and only change on tile switch
        /// (or when the logical ghost moves). Writing <c>transform.position</c> every frame while
        /// flying still dirties ~200+ Transforms and showed up as ~25 ms wall-clock hitches with
        /// unchanged tile switches. Skip unchanged writes.
        /// </para>
        /// </summary>
        void SyncExistingWorldBodyProxyTransforms(EntityManager em, HashSet<Entity> alive)
        {
            // --- Asteroid territory tint: only when topology / viewer team changes ---
            // [TITAN-ORBIT] Presentation triangles use planet centers (not moons), so revision
            // is stable between graph publishes. Running PIT for every rock every frame cost
            // ~2.3 ms with ~236 asteroids — budget + revision invalidate instead.
            TeamId viewerTeam = TeamId.None;
            int localNetworkId = 0;
            if (TryResolveLocalPlayerShipEntityCached(em, out var localShip) &&
                localShip != Entity.Null &&
                em.Exists(localShip) &&
                em.HasComponent<ShipState>(localShip))
            {
                viewerTeam = em.GetComponentData<ShipState>(localShip).Team;
                if (em.HasComponent<GhostOwner>(localShip))
                    localNetworkId = em.GetComponentData<GhostOwner>(localShip).NetworkId;
            }

            int graphRevision = PlanetConnectionGraphCache.ClientPublishRevision;
            // Refresh before the stamp compare — a vertex resolve this call must drop latched tints
            // in the same sync, otherwise rocks keep a team colour after the fill is gone.
            PlanetConnectionPresentationTriangles.GetRuntimeNative();
            int presentationStamp = PlanetConnectionPresentationTriangles.RebuildStamp;
            if (graphRevision != _lastAsteroidTintGraphRevision ||
                viewerTeam != _lastAsteroidTintViewerTeam ||
                presentationStamp != _lastAsteroidTintPresentationStamp)
            {
                _lastAsteroidTintGraphRevision = graphRevision;
                _lastAsteroidTintViewerTeam = viewerTeam;
                _lastAsteroidTintPresentationStamp = presentationStamp;
                // Invalidate applied tints so rocks re-enter the budgeted uncached queue.
                _proxyAsteroidTerritory.Clear();
                _asteroidTintResume = Entity.Null;
            }

            foreach (var kv in _proxies)
            {
                Entity entity = kv.Key;
                GameObject go = kv.Value;
                if (go == null)
                    continue;

                // Ships/bullets have their own sync paths after settle.
                // [TITAN-ORBIT] Kind is cached at create — do not string-scan GO names every frame.
                if (!_proxyKinds.TryGetValue(entity, out var kind))
                    kind = ProxyVisualKind.Other;
                bool isGem = kind == ProxyVisualKind.Gem;
                bool isWorldBody = kind == ProxyVisualKind.Planet ||
                                   kind == ProxyVisualKind.Asteroid ||
                                   isGem ||
                                   kind == ProxyVisualKind.PeopleTransport;
                if (isWorldBody && TrySkipWorldBodyOutsideCamera(entity, go, kind))
                {
                    alive.Add(entity);
                    continue;
                }

                if (!em.Exists(entity) || !em.HasComponent<LocalTransform>(entity))
                    continue;

                if (!isWorldBody)
                    continue;

                if (!go.activeSelf)
                    go.SetActive(true);

                var lt = em.GetComponentData<LocalTransform>(entity);
                float scale = kind == ProxyVisualKind.Asteroid
                    ? ResolveAsteroidDisplayScale(em, entity, lt.Scale)
                    : math.max(0.25f, lt.Scale);
                float gemValue = 0f;
                if (isGem && em.HasComponent<GemState>(entity))
                {
                    // --- Gem value scale + end-of-life shrink (original Gem.shrinkDuration) ---
                    var gemState = em.GetComponentData<GemState>(entity);
                    if (gemState.IsConsumed)
                    {
                        if (go.activeSelf)
                            go.SetActive(false);
                        continue;
                    }

                    // Live position, not the GameObject. Off-screen gems skip tint and scale.
                    if (CameraGroundView.IsOutside(lt.Position, CameraGroundView.BodyMargin))
                    {
                        alive.Add(entity);
                        continue;
                    }

                    gemValue = gemState.Value;
                    // [TITAN-ORBIT] Tint can arrive one snapshot after Instantiates — retint
                    // so a yellow / blue extra does not stay on the pooled red material.
                    // Skip GetComponentInChildren + sharedMaterial write when the tint is unchanged
                    // (grind dumps gems at 4 Hz; walking them all used to retint every frame).
                    bool tintChanged = !_proxyGemBonusTint.TryGetValue(entity, out GemVisualTint appliedTint) ||
                                       appliedTint != gemState.Tint;
                    // [TITAN-ORBIT] ServerTick clock — World.Time diverges on late-join (moon orbit rule).
                    float now = PlanetGemMoonOrbitClock.TryGetElapsedSeconds(out double tickNow, includeTickFraction: true)
                        ? (float)tickNow
                        : (float)Time.timeAsDouble;
                    // White while this ship cannot pull: own spill penalty, or another ship's
                    // asteroid-destroy first dibs. Window length is GemExplosionSettings.
                    // The reserved ship keeps the normal tint.
                    byte fade = 0;
                    if (localNetworkId > 0 &&
                        GemSelfPickupBlock.IsPickupBlockedForShip(gemState, localNetworkId, now))
                    {
                        fade = 1;
                    }
                    else if (_proxyGemSelfPickupFade.TryGetValue(entity, out byte prevFade) && prevFade != 0)
                    {
                        fade = 2;
                    }

                    if (tintChanged && fade == 0)
                    {
                        GemVisualApplier.ApplyTint(go, gemState.Tint);
                        _proxyGemBonusTint[entity] = gemState.Tint;
                    }
                    else if (tintChanged)
                    {
                        _proxyGemBonusTint[entity] = gemState.Tint;
                    }

                    if (tintChanged ||
                        !_proxyGemSelfPickupFade.TryGetValue(entity, out byte appliedFade) ||
                        appliedFade != fade)
                    {
                        if (fade == 1)
                            GemVisualApplier.ApplySelfPickupConsumeAlpha(go, gemState.Tint, blocked: true);
                        else if (fade == 2)
                            GemVisualApplier.ApplySelfPickupConsumeAlpha(go, gemState.Tint, blocked: false);
                        else if (!tintChanged)
                            GemVisualApplier.ApplyTint(go, gemState.Tint);
                        _proxyGemSelfPickupFade[entity] = fade;
                    }
                    scale = GemVisualApplier.ComputeLifetimeVisualScale(
                        gemValue, gemState.SpawnServerTime, now);
                }

                alive.Add(entity);

                // Live position. A still camera still sees a transport that flies into the rect.
                if (kind == ProxyVisualKind.PeopleTransport &&
                    CameraGroundView.IsOutside(lt.Position, CameraGroundView.BodyMargin))
                    continue;

                // --- World-body / gem pose ---
                // Gems: GemClientMotionApplier copies interpolated LocalTransform (no second sim).
                // Other bodies: snap to toroidal display of LocalTransform.
                if (isGem)
                {
                    // Scale / diameter only — do not overwrite pose (that caused “frozen until ship moves”).
                    // ReadWorldDiameter walks MeshFilter. Doing that for every spilled gem every
                    // frame is what hitches after a fight. Scale the cached diameter instead.
                    Vector3 gemScale = Vector3.one * scale;
                    float previousGemScale = go.transform.localScale.x;
                    if ((go.transform.localScale - gemScale).sqrMagnitude > 0.0001f)
                        go.transform.localScale = gemScale;
                    RefreshGemDiameter(entity, go, gemValue, previousGemScale, scale);
                    continue;
                }

                // --- Skip identical Transform writes (tile stable while ship flies) ---
                // [UNITY] Assigning the same position still marks the Transform dirty and cascades
                // into culling/rendering cost on the next frame.
                Vector3 displayPos = GetVisualPosition(entity, lt.Position);
                Transform t = go.transform;
                if ((t.position - displayPos).sqrMagnitude > 0.0001f)
                    t.position = displayPos;
                _proxyViewPlaced.Add(entity);

                // --- Rotation: asteroids must NOT be overwritten ---
                // [TITAN-ORBIT] AsteroidSpinVisualProxy tumbles a child pivot (SgtPlanet migrated
                // under it). Writing ECS LocalTransform.Rotation onto the root is unnecessary and
                // used to fight root-level spin before the pivot migration. Planets also spin a
                // child pivot (PlanetSpinVisualProxy) — root rot can stay from ECS.
                if (kind != ProxyVisualKind.Asteroid)
                {
                    Quaternion displayRot = lt.Rotation;
                    if (Quaternion.Angle(t.rotation, displayRot) > 0.05f)
                        t.rotation = displayRot;
                }

                // --- Scale ---
                // Planets: unit-scale root; ECS diameter lives on PlanetVisualBody.
                // Asteroids / other bodies: scale stays on the proxy root.
                if (kind == ProxyVisualKind.Planet)
                {
                    PlanetVisualBody.ApplyScale(go, scale);
                }
                else
                {
                    Vector3 displayScale = Vector3.one * scale;
                    if ((t.localScale - displayScale).sqrMagnitude > 0.0001f)
                        t.localScale = displayScale;
                }

                // --- Planet level / ownership visuals (rings, moon, materials) ---
                // [TITAN-ORBIT] DrawPlanets used to Destroy+recreate when PlanetVisualKey changed,
                // but SyncAllProxies never calls it under TransformQuarantine. Rings were stuck at
                // Instantiates-time Configure. Refresh in place from ghosted PlanetState — per known
                // proxy only (no planet ToEntityArray / map gather).
                if (kind == ProxyVisualKind.Planet)
                {
                    TryApplyNeutralPlanetSurfaceWater(entity, go);
                    RefreshPlanetProxyAppearanceIfChanged(em, entity, go, scale);
                }
            }

            TintAsteroidTerritoryBudget(em, viewerTeam);
        }

        /// <summary>
        /// Point-in-triangle tint for rocks that do not yet have a latched team.
        /// Walks forward from <see cref="_asteroidTintResume"/> so a slice of neutral
        /// rocks cannot consume the budget forever while later rocks sit in a triangle.
        /// </summary>
        void TintAsteroidTerritoryBudget(EntityManager em, TeamId viewerTeam)
        {
            if (_asteroidProxyEntities.Count == 0)
                return;

            int budget = MaxAsteroidTerritoryTintsPerFrame;
            bool armed = _asteroidTintResume == Entity.Null;

            foreach (Entity entity in _asteroidProxyEntities)
            {
                if (!armed)
                {
                    if (entity == _asteroidTintResume)
                        armed = true;
                    continue;
                }

                if (_proxyAsteroidTerritory.ContainsKey(entity))
                    continue;
                if (!_proxies.TryGetValue(entity, out GameObject go) || go == null)
                    continue;
                if (!em.Exists(entity) || !em.HasComponent<LocalTransform>(entity))
                    continue;

                float3 pos = em.GetComponentData<LocalTransform>(entity).Position;
                RefreshAsteroidTerritoryTintIfChanged(em, entity, go, pos, viewerTeam);
                _asteroidTintResume = entity;
                budget--;
                if (budget <= 0)
                    return;
            }

            // End of the set (or the resume entity was removed). Next sync starts over.
            _asteroidTintResume = Entity.Null;
        }

        /// <summary>
        /// Applies team territory highlight so rock colour matches the drawn territory fill.
        /// Uses <see cref="PlanetConnectionPresentationTriangles"/> (same Client graph and
        /// planet-center verts as <see cref="PlanetConnectionShapesVisual"/>). Overlap prefers
        /// the local player's team. Per known proxy only — no asteroid archetype gather.
        /// </summary>
        /// <param name="em">Client EntityManager.</param>
        /// <param name="entity">Asteroid ghost already in <see cref="_proxies"/>.</param>
        /// <param name="go">Hybrid asteroid GameObject root.</param>
        /// <param name="logicalPos">Ghost <see cref="LocalTransform.Position"/> (pre-display retile).</param>
        /// <param name="viewerTeam">Local player team (resolved once per sync by caller).</param>
        void RefreshAsteroidTerritoryTintIfChanged(
            EntityManager em, Entity entity, GameObject go, float3 logicalPos, TeamId viewerTeam)
        {
            if (go == null || !em.Exists(entity))
                return;

            // --- Canonical XZ (same space as planet-center verts / drawn fill) ---
            // [TITAN-ORBIT] Do not use display-retiled proxy position — wrap copies would
            // fail PIT against canonical triangle verts.
            Vector3 wrapped = ToroidalMap.WrapPosition(new Vector3(logicalPos.x, 0f, logicalPos.z));
            float3 canonical = new float3(wrapped.x, 0f, wrapped.z);

            PlanetConnectionPresentationTriangles.GetOwnershipAtPosition(
                canonical, out byte mask, out TeamId primary);
            bool authoritative = PlanetConnectionPresentationTriangles.IsOwnershipAuthoritative();

            TeamId displayTeam = PlanetConnectionGraphLogic.ResolveAsteroidTintTeam(
                mask, primary, viewerTeam);

            // Outside every resolved triangle the rock is neutral, including while some
            // other triangle's vertices are still missing — those faces are not drawn.
            // Do not latch None until the set is complete: map size or planet proxies
            // can show up without another graph publish, and a latched None would stick.

            // --- Skip before GetComponentInChildren / material writes ---
            if (_proxyAsteroidTerritory.TryGetValue(entity, out var applied) && applied == displayTeam)
                return;

            // [TITAN-ORBIT] Only latch when SgtPlanet actually applied — missing material
            // used to freeze "applied" forever and leave the rock untinted.
            if (!WorldBodyVisualApplier.ApplyAsteroidTerritoryTint(go, displayTeam))
                return;
            if (authoritative || displayTeam != TeamId.None)
                _proxyAsteroidTerritory[entity] = displayTeam;
        }

        /// <summary>
        /// Rolls ocean coverage once per map seed. Skips after the seed is latched so
        /// sync does not touch <c>SgtPlanet</c> every frame. Homes keep their prefab water.
        /// </summary>
        void TryApplyNeutralPlanetSurfaceWater(Entity entity, GameObject go)
        {
            uint seed = ClientMapHydrateCache.MatchSeed;
            if (seed == 0 || go == null)
                return;

            if (planetMaterialPool == null)
                planetMaterialPool = WorldBodyVisualApplier.LoadDefaultMaterialPool();

            float min = planetMaterialPool != null ? planetMaterialPool.NeutralWaterLevelMin : 0.07f;
            float max = planetMaterialPool != null ? planetMaterialPool.NeutralWaterLevelMax : 0.26f;
            if (_planetSurfaceWaterSeeds.TryGetValue(entity, out PlanetSurfaceWaterRoll applied) &&
                applied.Seed == seed &&
                applied.Min == min &&
                applied.Max == max)
                return;

            if (!_proxyPlanetVisuals.TryGetValue(entity, out var key))
                return;

            WorldBodyVisualApplier.ApplyNeutralSurfaceWater(go, key.PlanetId, key.IsHome, seed, planetMaterialPool);
            _planetSurfaceWaterSeeds[entity] = new PlanetSurfaceWaterRoll
            {
                Seed = seed,
                Min = min,
                Max = max,
            };
        }

        /// <summary>
        /// When ghosted <see cref="PlanetState"/> level/team/home diverges from the cached
        /// <see cref="PlanetVisualKey"/>, reconfigure the existing proxy (Saturn rings, moon, materials)
        /// without Destroy+Instantiate.
        /// </summary>
        /// <param name="em">Client EntityManager — per-entity reads only.</param>
        /// <param name="entity">Planet ghost entity already in <see cref="_proxies"/>.</param>
        /// <param name="go">Hybrid planet GameObject proxy root.</param>
        /// <param name="scale">Current ECS world scale applied to the proxy.</param>
        void RefreshPlanetProxyAppearanceIfChanged(EntityManager em, Entity entity, GameObject go, float scale)
        {
            // --- Guard: must be a live planet ghost ---
            if (go == null || !em.Exists(entity) || !em.HasComponent<PlanetState>(entity))
                return;

            var state = em.GetComponentData<PlanetState>(entity);
            var key = new PlanetVisualKey
            {
                IsHome = state.IsHomePlanet,
                Team = state.Ownership,
                PlanetLevel = state.PlanetLevel,
                PlanetId = state.PlanetId,
            };

            // --- Skip when identity matches Instantiates-time / last refresh ---
            bool hadKey = _proxyPlanetVisuals.TryGetValue(entity, out var existingKey);
            if (hadKey && existingKey.Equals(key))
                return;

            // --- In-place refresh (materials only when home/team/id identity changed) ---
            // Level-only gem deposits keep the same surface; capture retints home/team mats.
            bool materialsChanged = !hadKey
                || existingKey.IsHome != key.IsHome
                || existingKey.Team != key.Team
                || existingKey.PlanetId != key.PlanetId;

            WorldBodyVisualApplier.RefreshPlanetVisualAppearance(
                go,
                planetMaterialPool,
                key.IsHome,
                key.Team,
                key.PlanetLevel,
                key.PlanetId,
                scale,
                materialsChanged,
                state.ShipFamilyConfigIndex);

            _proxyPlanetVisuals[entity] = key;
        }

        /// <summary>
        /// When a client asteroid ghost reports <see cref="AsteroidState.IsDestroyed"/>, hide the
        /// rock immediately. Gem visuals wait for networked gem Instantiates (server pose/velocity).
        /// Also refreshes <see cref="_asteroidLastKnown"/> for despawn-without-flag cases.
        /// Per-entity HasComponent only — no full asteroid ToEntityArray.
        /// </summary>
        void DetectAsteroidGemBursts(EntityManager em)
        {
            if (ClientJoinSettleCache.Settling)
                return;

            // Walk asteroid proxy keys only (not ships/planets/gems). Bullet kills already hide
            // via TryHideAsteroidProxyFromHitRpc — this is the ram / missed-RPC fallback.
            foreach (Entity entity in _asteroidProxyEntities)
            {
                if (!_proxies.TryGetValue(entity, out var go) || go == null || !em.Exists(entity))
                    continue;
                if (!em.HasComponent<AsteroidTag>(entity) || !em.HasComponent<AsteroidState>(entity))
                    continue;
                if (!em.HasComponent<LocalTransform>(entity))
                    continue;

                var asteroid = em.GetComponentData<AsteroidState>(entity);

                // Cache only while alive — needed if RemainingGems is zeroed on the destroy frame.
                // [TITAN-ORBIT] Health<=0 also means dead (bullet kill) even if IsDestroyed lags
                // behind on a low MaxSendRate asteroid ghost.
                bool dead = asteroid.IsDestroyed || asteroid.Health <= 0f;
                if (!dead)
                {
                    // Skip LT + Dictionary write when RemainingGems is unchanged (asteroids
                    // do not move). Used to run for every live rock every LateUpdate.
                    if (_asteroidLastKnown.TryGetValue(entity, out var known) &&
                        math.abs(known.RemainingGems - asteroid.RemainingGems) <= 0.01f)
                        continue;

                    var liveLt = em.GetComponentData<LocalTransform>(entity);
                    _asteroidLastKnown[entity] = new AsteroidBurstCache
                    {
                        Position = liveLt.Position,
                        RemainingGems = asteroid.RemainingGems,
                    };
                    continue;
                }

                if (!_asteroidBurstFired.Add(entity))
                    continue;

                // Hide the asteroid proxy immediately — the ghost may linger a few frames while
                // gems Instantiates. Keeping a dead rock visible under a hitch made the blink worse.
                if (go != null && go.activeSelf)
                    go.SetActive(false);
                // Same phantom-hull cull as HitRpc hide (ram / missed-RPC destroy path).
                ClientAsteroidCollisionCull.TryDisablePhysicsCollider(entity);

                // No client-invented gem VFX — wait for server gem ghosts + GemClientMotionApplier.
            }
        }

        /// <summary>
        /// Budgeted repair: Instantiates registries know which planet/asteroid ghosts exist, but
        /// the hybrid GO dictionary may be empty after a session reset (or Linked without Pending).
        /// Adds <see cref="MapBodyHybridVisualSpawnRequest"/> so <see cref="DrainPendingWorldBodyProxies"/>
        /// can rebuild — quarantine-safe (no full map <c>ToEntityArray</c>).
        /// </summary>
        /// <param name="em">Client / visualization EntityManager.</param>
        void RequeueMissingMapBodyProxiesFromRegistries(EntityManager em)
        {
            // --- Only while the loading bar still needs map GOs ---
            // After proxy-ready, do not keep AddComponent-ing SpawnRequest every frame.
            if (EcsGameBridge.IsMapProxyCountReady(out _, out _, out _))
                return;

            int queued = 0;
            queued += RequeueMissingFromRegistry(
                em, isPlanetRegistry: true, MaxRegistryProxyRepairsPerFrame - queued);
            if (queued < MaxRegistryProxyRepairsPerFrame)
            {
                RequeueMissingFromRegistry(
                    em, isPlanetRegistry: false, MaxRegistryProxyRepairsPerFrame - queued);
            }
        }

        /// <summary>
        /// Walks one Instantiates registry and tags entities that exist but have no live GO proxy.
        /// </summary>
        /// <param name="em">Client EntityManager.</param>
        /// <param name="isPlanetRegistry">True = planets; false = asteroids.</param>
        /// <param name="budget">Max new SpawnRequest tags this call.</param>
        /// <returns>How many SpawnRequest components were added.</returns>
        int RequeueMissingFromRegistry(EntityManager em, bool isPlanetRegistry, int budget)
        {
            if (budget <= 0)
                return 0;

            var scratch = _registryRepairScratch;
            if (isPlanetRegistry)
                PlanetClientEntityRegistry.CopyLive(scratch);
            else
                AsteroidClientEntityRegistry.CopyLive(scratch);

            int queued = 0;
            for (int i = 0; i < scratch.Count && queued < budget; i++)
            {
                Entity entity = scratch[i];

                // --- Drop dead registry entries (despawned between Instantiates and now) ---
                if (entity == Entity.Null || !em.Exists(entity))
                {
                    if (isPlanetRegistry)
                        PlanetClientEntityRegistry.NotifyDestroyed(entity);
                    else
                        AsteroidClientEntityRegistry.NotifyDestroyed(entity);
                    continue;
                }

                // --- Already has a live GameObject ---
                if (_proxies.TryGetValue(entity, out var go) && go != null)
                    continue;

                // --- Do not rebuild proxies for rocks the server already killed ---
                // [TITAN-ORBIT] Culled / IsDestroyed seed-hydrated asteroids must not get a new GO
                // after DestroyProxy (that recreated the phantom mesh).
                if (!isPlanetRegistry &&
                    em.HasComponent<AsteroidState>(entity))
                {
                    var asteroid = em.GetComponentData<AsteroidState>(entity);
                    if (asteroid.IsDestroyed || asteroid.Health <= 0f ||
                        em.HasComponent<AsteroidClientCulledTag>(entity))
                    {
                        AsteroidClientEntityRegistry.NotifyDestroyed(entity);
                        continue;
                    }
                }

                // --- Already in Pending / SpawnRequest drain queue ---
                if (em.HasComponent<MapBodyHybridVisualPending>(entity) ||
                    em.HasComponent<MapBodyHybridVisualSpawnRequest>(entity))
                    continue;

                // [HYBRID] Runtime SpawnRequest — not a GhostComponent; safe AddComponent.
                em.AddComponentData(entity, new MapBodyHybridVisualSpawnRequest());
                queued++;
            }

            return queued;
        }

        /// <summary>
        /// Instantiates GameObject proxies for entities tagged with baked
        /// <see cref="MapBodyHybridVisualPending"/> or runtime
        /// <see cref="MapBodyHybridVisualSpawnRequest"/>.
        /// Per-frame budget — never gathers every asteroid (only the Pending/SpawnRequest queue).
        /// Runs during Settling (smaller budget) so the loading bar covers GO Instantiates cost.
        /// </summary>
        /// <returns>Number of new proxies created this call.</returns>
        int DrainPendingWorldBodyProxies(EntityManager em, HashSet<Entity> alive)
        {
            if (!_queriesValid || _pendingBodiesQuery.IsEmptyIgnoreFilter)
                return 0;
            var query = _pendingBodiesQuery;

            // --- Collect up to this frame's budget, then mutate ---
            // [TITAN-ORBIT] Prefer GemTag first so destroy/mining pickups appear before leftover
            // asteroid proxies fill the same budget (GhostSpawn Instantiates is 16/frame).
            //
            // Player.log 2026-07-22: EntityManager.GetEntityTypeHandle() + ToArchetypeChunkArray
            // → ArchetypeChunk.GetNativeArray NRE every LateUpdate (~2500×) → zero proxy climb →
            // loading bar stuck (meta N latched, proxies never rise). Same stale-handle class as
            // the forbidden ISystem mark path — do NOT chunk-walk with EntityTypeHandle here.
            // ToEntityArray on this Pending/SpawnRequest queue only is join-safe (not all asteroids).
            int frameBudget = GetWorldBodyProxyBudgetThisFrame();
            using var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp);
            var batch = _pendingBodyBatchScratch;
            batch.Clear();

            // Pass 0: respawn grow-in — bypass the world-body budget so the pebble is
            // Instantiates the same frame the client entity exists (not a second later).
            int created = 0;
            for (int i = 0; i < entities.Length; i++)
            {
                if (!em.HasComponent<AsteroidRespawnGrowIn>(entities[i]))
                    continue;
                if (TryConsumePendingWorldBodyProxy(em, entities[i], alive, consumeBudget: false))
                    created++;
            }

            // Leave room for the planet cap so a gem burst cannot postpone moon visuals.
            bool moonsPending = !JoinWorldReadyCache.MoonsReady &&
                                JoinWorldReadyCache.MoonReadyTarget > 0;
            int reservedForPlanets = moonsPending
                ? math.min(MaxPlanetProxiesWhileMoonsPending, frameBudget)
                : 0;

            // Pass 1: gems only
            int gemLimit = frameBudget - reservedForPlanets;
            for (int i = 0; i < entities.Length && batch.Count < gemLimit; i++)
            {
                if (em.HasComponent<GemTag>(entities[i]))
                    batch.Add(entities[i]);
            }

            // Pass 1b: planets ahead of leftover asteroids while moon visuals are the
            // loading-bar step. Each planet Instantiates the prefab plus its moon.
            // Cap so the next Update can paint "Loading moons N / target".
            int planetsQueued = 0;
            if (moonsPending)
            {
                for (int i = 0; i < entities.Length &&
                     batch.Count < frameBudget &&
                     planetsQueued < MaxPlanetProxiesWhileMoonsPending; i++)
                {
                    Entity entity = entities[i];
                    if (!em.HasComponent<PlanetTag>(entity) ||
                        !em.HasComponent<PlanetState>(entity))
                        continue;
                    if (em.HasComponent<AsteroidRespawnGrowIn>(entity))
                        continue;
                    batch.Add(entity);
                    planetsQueued++;
                }
            }

            // Pass 2: remaining world bodies (skip grow-in — already handled).
            // Extra planets wait for a later frame while the moon bar is still climbing.
            for (int i = 0; i < entities.Length && batch.Count < frameBudget; i++)
            {
                if (em.HasComponent<GemTag>(entities[i]) ||
                    em.HasComponent<AsteroidRespawnGrowIn>(entities[i]))
                    continue;
                if (moonsPending && em.HasComponent<PlanetTag>(entities[i]))
                    continue;
                batch.Add(entities[i]);
            }

            for (int i = 0; i < batch.Count; i++)
            {
                if (!TryConsumeWorldBodyProxyBudget())
                    break;
                if (TryConsumePendingWorldBodyProxy(em, batch[i], alive, consumeBudget: true))
                    created++;
            }

            return created;
        }

        /// <summary>
        /// Instantiates one Pending/SpawnRequest world-body proxy. When
        /// <paramref name="consumeBudget"/> is false the caller already decided this GO
        /// must appear this frame (respawn grow-in).
        /// </summary>
        bool TryConsumePendingWorldBodyProxy(
            EntityManager em,
            Entity entity,
            HashSet<Entity> alive,
            bool consumeBudget)
        {
            if (!em.Exists(entity) || !em.HasComponent<LocalTransform>(entity))
            {
                ClearVisualQueueTags(em, entity);
                return false;
            }

            if (_proxies.TryGetValue(entity, out var existing) && existing != null)
            {
                ClearVisualQueueTags(em, entity);
                if (!em.HasComponent<MapBodyHybridVisualLinked>(entity))
                    em.AddComponentData(entity, new MapBodyHybridVisualLinked());
                alive.Add(entity);
                return false;
            }

            var lt = em.GetComponentData<LocalTransform>(entity);
            if (!TryCreateWorldBodyProxyForEntity(em, entity, lt, out _))
                return false;

            ClearVisualQueueTags(em, entity);
            if (!em.HasComponent<MapBodyHybridVisualLinked>(entity))
                em.AddComponentData(entity, new MapBodyHybridVisualLinked());

            alive.Add(entity);
            if (!consumeBudget)
                _newWorldBodyProxiesThisFrame++;
            return true;
        }

        /// <summary>
        /// Hybrid asteroid scale: grow-in uses the eased pebble→full curve (no 0.25 floor,
        /// or the start of the grow would be invisible on small rocks).
        /// </summary>
        /// <summary>
        /// Keeps the tractor diameter in sync without walking the gem mesh every frame.
        /// The first sighting measures the proxy. Later scale changes, including lifetime
        /// shrink, multiply that cached diameter.
        /// </summary>
        static void RefreshGemDiameter(Entity entity, GameObject go, float gemValue, float previousScale, float newScale)
        {
            if (gemValue <= 0f || go == null)
                return;

            if (GemVisualDiameterRegistry.TryGetDiameter(entity, out float diameter) && previousScale > 0.0001f)
            {
                if (math.abs(newScale - previousScale) > 0.0001f)
                    GemVisualDiameterRegistry.SetDiameter(entity, diameter * (newScale / previousScale));
                return;
            }

            GemVisualDiameterRegistry.SetDiameter(entity, GemVisualApplier.ReadWorldDiameter(go, gemValue));
        }

        static float ResolveAsteroidDisplayScale(EntityManager em, Entity entity, float ltScale)
        {
            if (em.Exists(entity) && em.HasComponent<AsteroidRespawnGrowIn>(entity))
                return AsteroidRespawnGrowInLogic.ComputeVisualScale(
                    em.GetComponentData<AsteroidRespawnGrowIn>(entity));
            return math.max(0.25f, ltScale);
        }

        /// <summary>Removes baked Pending and/or runtime SpawnRequest after a proxy is handled.</summary>
        static void ClearVisualQueueTags(EntityManager em, Entity entity)
        {
            if (!em.Exists(entity))
                return;
            if (em.HasComponent<MapBodyHybridVisualPending>(entity))
                em.RemoveComponent<MapBodyHybridVisualPending>(entity);
            if (em.HasComponent<MapBodyHybridVisualSpawnRequest>(entity))
                em.RemoveComponent<MapBodyHybridVisualSpawnRequest>(entity);
        }

        /// <summary>
        /// Creates the correct planet/asteroid/gem proxy for an Instantiated map entity.
        /// </summary>
        bool TryCreateWorldBodyProxyForEntity(EntityManager em, Entity entity, LocalTransform lt, out GameObject go)
        {
            go = null;
            float scale = math.max(0.25f, lt.Scale);

            if (em.HasComponent<PlanetState>(entity) && em.HasComponent<PlanetTag>(entity))
            {
                var state = em.GetComponentData<PlanetState>(entity);
                var key = new PlanetVisualKey
                {
                    IsHome = state.IsHomePlanet,
                    Team = state.Ownership,
                    PlanetLevel = state.PlanetLevel,
                    PlanetId = state.PlanetId,
                };

                if (!WorldBodyVisualApplier.TryCreatePlanetVisual(
                        homePlanetVisualPrefab,
                        neutralPlanetVisualPrefab,
                        planetMaterialPool,
                        state.IsHomePlanet,
                        state.Ownership,
                        state.PlanetLevel,
                        state.PlanetId,
                        scale,
                        out go,
                        state.ShipFamilyConfigIndex))
                {
                    go = CreatePrimitivePlanetProxy(state.Ownership);
                }

                MatchPresentationRoot.Adopt(go);
                _proxies[entity] = go;
                RegisterProxyKind(entity, ProxyVisualKind.Planet);
                _proxyPlanetVisuals[entity] = key;
                // [TITAN-ORBIT] Backup if Instantiates hook missed Pending early-return — orbit motor
                // CollectFromClientRegistry needs this entity under TransformQuarantine.
                PlanetClientEntityRegistry.NotifyInstantiated(entity);
                go.transform.SetPositionAndRotation(GetVisualPosition(entity, lt.Position), lt.Rotation);
                // Unit root + scaled PlanetVisualBody (TryCreatePlanetVisual already set this;
                // re-apply in case CreatePrimitivePlanetProxy fallback was used).
                PlanetVisualBody.EnsureAndApplyScale(go, scale);
                return true;
            }

            if (em.HasComponent<AsteroidState>(entity) || em.HasComponent<AsteroidTag>(entity))
            {
                scale = ResolveAsteroidDisplayScale(em, entity, lt.Scale);
                if (!TryAcquireAsteroidProxy(em, entity, lt.Position, scale, out go))
                {
                    go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    go.name = "AsteroidTagProxy";
                    var col = go.GetComponent<Collider>();
                    if (col != null) Destroy(col);
                    var renderer = go.GetComponent<Renderer>();
                    if (renderer != null)
                        renderer.material = WorldBodyVisualApplier.CreateLitMaterial(new Color(0.55f, 0.45f, 0.35f));
                    WorldBodyVisualApplier.EnsureAsteroidSpin(go, lt.Position);
                }

                MatchPresentationRoot.Adopt(go);
                _proxies[entity] = go;
                RegisterProxyKind(entity, ProxyVisualKind.Asteroid);
                // [TITAN-ORBIT] Backup Instantiates tracking for loading-bar registry repair.
                AsteroidClientEntityRegistry.NotifyInstantiated(entity);
                go.transform.position = GetVisualPosition(entity, lt.Position);
                go.transform.localScale = Vector3.one * scale;
                return true;
            }

            if (em.HasComponent<GemState>(entity) && em.HasComponent<GemTag>(entity))
            {
                var state = em.GetComponentData<GemState>(entity);
                if (state.IsConsumed)
                    return false;
                scale = GemVisualApplier.ComputeVisualScale(math.max(0.25f, state.Value));
                Vector3 displayPos = GetVisualPosition(entity, lt.Position);

                // --- Network gem proxy from Instantiates ghost only ---
                // [TITAN-ORBIT] No ClientGemBurstPresenter invent. Pose comes from the
                // interpolated gem ghost; GemClientMotionApplier copies LocalTransform.
                if (!GemVisualApplier.TryCreateGemVisual(
                        gemVisualPrefab, state.Value, state.Tint, out go))
                {
                    go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    go.name = "GemTagProxy";
                    var col = go.GetComponent<Collider>();
                    if (col != null) Destroy(col);
                    var renderer = go.GetComponent<Renderer>();
                    if (renderer != null)
                        renderer.material = WorldBodyVisualApplier.CreateLitMaterial(
                            GemVisualTintColors.FallbackLit(state.Tint));
                }
                else
                {
                    go.name = "GemTagProxy";
                }

                MatchPresentationRoot.Adopt(go);
                _proxies[entity] = go;
                RegisterProxyKind(entity, ProxyVisualKind.Gem);
                go.transform.localScale = Vector3.one * scale;
                GemVisualDiameterRegistry.SetDiameter(entity, GemVisualApplier.ReadWorldDiameter(go, state.Value));
                go.transform.SetPositionAndRotation(displayPos, lt.Rotation);

                var motion = go.GetComponent<GemClientMotionApplier>();
                if (motion == null)
                    motion = go.AddComponent<GemClientMotionApplier>();
                motion.Bind(entity, lt.Position);

                return true;
            }

            return false;
        }

        /// <summary>
        /// Records proxy kind + incremental loading/world-body counts.
        /// Call whenever a proxy is first inserted into <see cref="_proxies"/>.
        /// </summary>
        void RegisterProxyKind(Entity entity, ProxyVisualKind kind)
        {
            if (_proxyKinds.TryGetValue(entity, out var prev))
            {
                if (prev == kind)
                    return;
                UnregisterProxyKindCounts(prev);
                if (prev == ProxyVisualKind.Asteroid)
                    ForgetAsteroidProxy(entity);
                else if (prev == ProxyVisualKind.Gem)
                    _gemProxyEntities.Remove(entity);
                else if (prev == ProxyVisualKind.Ship)
                    _shipProxyEntities.Remove(entity);
            }

            _proxyKinds[entity] = kind;
            if (kind == ProxyVisualKind.Asteroid)
                RememberAsteroidProxy(entity);
            else if (kind == ProxyVisualKind.Gem)
                _gemProxyEntities.Add(entity);
            else if (kind == ProxyVisualKind.Ship)
                _shipProxyEntities.Add(entity);

            switch (kind)
            {
                case ProxyVisualKind.Planet:
                case ProxyVisualKind.Asteroid:
                    _mapLoadingProxyCountCached++;
                    _worldBodyProxyCountCached++;
                    break;
                case ProxyVisualKind.Gem:
                case ProxyVisualKind.PeopleTransport:
                    _worldBodyProxyCountCached++;
                    break;
            }
        }

        /// <summary>Decrements incremental counts when a kind is cleared or replaced.</summary>
        void UnregisterProxyKindCounts(ProxyVisualKind kind)
        {
            switch (kind)
            {
                case ProxyVisualKind.Planet:
                case ProxyVisualKind.Asteroid:
                    _mapLoadingProxyCountCached = math.max(0, _mapLoadingProxyCountCached - 1);
                    _worldBodyProxyCountCached = math.max(0, _worldBodyProxyCountCached - 1);
                    break;
                case ProxyVisualKind.Gem:
                case ProxyVisualKind.PeopleTransport:
                    _worldBodyProxyCountCached = math.max(0, _worldBodyProxyCountCached - 1);
                    break;
            }
        }

        /// <summary>Delegates world pick to <see cref="EcsGameBridge.GetVisualizationWorld"/>.</summary>
        static World PickVisualizationWorld() => EcsGameBridge.GetVisualizationWorld();

        /// <summary>
        /// [HYBRID] Prefer presentation cache from ShipVisualSyncSystem; fall back to raw LocalTransform
        /// only when the entity has never been published (spawn frame, world not ready).
        /// </summary>
        static bool TryGetPresentationTransform(Entity entity, EntityManager em, out LocalTransform lt)
        {
            lt = default;
            // [NETCODE] Use the cache whenever we have a snapshot — one-frame staleness is fine;
            // rejecting stale entries and falling back to sim LocalTransform caused pose fighting.
            if (GhostPresentationTransformCache.TryGetShip(entity, out var snap))
            {
                lt = LocalTransform.FromPositionRotationScale(snap.Position, snap.Rotation, snap.Scale);
                return true;
            }

            if (!em.HasComponent<LocalTransform>(entity))
                return false;

            lt = em.GetComponentData<LocalTransform>(entity);
            return true;
        }

        /// <summary>Presentation pose for people-transport ghosts (separate cache slot from ships).</summary>
        static bool TryGetPeopleTransportPresentationTransform(Entity entity, EntityManager em, out LocalTransform lt)
        {
            lt = default;
            if (GhostPresentationTransformCache.TryGetPeopleTransport(entity, out var snap))
            {
                lt = LocalTransform.FromPositionRotationScale(snap.Position, snap.Rotation, snap.Scale);
                return true;
            }

            if (!em.HasComponent<LocalTransform>(entity))
                return false;

            lt = em.GetComponentData<LocalTransform>(entity);
            return true;
        }

        /// <summary>Applies position, rotation, and uniform scale to a generic body proxy.</summary>
        static void ApplyProxyTransform(Vector3 target, Quaternion targetRot, Transform go, float scale)
        {
            go.SetPositionAndRotation(target, targetRot);
            go.localScale = Vector3.one * scale;
        }

        /// <summary>
        /// Applies NetCode presentation pose to the GameObject proxy. No extra lerp on the local owner —
        /// prediction owns sim feel; proxies are render shells only. Remotes copy the interpolated
        /// snapshot. A second velocity step used to replace that pose near the map edge.
        /// </summary>
        void ApplyShipProxyTransform(
            Entity entity,
            EntityManager em,
            bool isLocalPlayerShip,
            in LocalTransform lt,
            Transform go,
            float scale)
        {
            Vector3 pos = lt.Position;
            Quaternion rot = lt.Rotation;
            go.SetPositionAndRotation(pos, rot);
            go.localScale = Vector3.one * scale;

            if (isLocalPlayerShip && LocalShipEntitySeed.EntityMatchesLocalOwner(em, entity))
                ShipDisplayPose.SetLocalPose(pos, rot);

            MegaShipWeaponVisualSync.Apply(em, entity, go.gameObject);
            ShipWeaponManualAimVisual.Apply(em, entity, go.gameObject);
        }

        /// <summary>
        /// Planet id the local ship should keep force-nearest-tiled (active orbit or moon dock).
        /// </summary>
        /// <param name="em">Visualization-world EntityManager.</param>
        /// <returns>Planet id, or 0 when the local ship is free-flying.</returns>
        int ResolveForceNearestPlanetId(EntityManager em)
        {
            // --- No local ship yet (loading / team select) ---
            if (!TryResolveLocalPlayerShipEntityCached(em, out Entity localShip) ||
                localShip == Entity.Null ||
                !em.Exists(localShip))
            {
                return 0;
            }

            // --- Moon dock wins (ship is glued to that planet's moon) ---
            if (em.HasComponent<ShipMoonDockState>(localShip))
            {
                int dockPlanetId = em.GetComponentData<ShipMoonDockState>(localShip).MoonPlanetId;
                if (dockPlanetId != 0)
                    return dockPlanetId;
            }

            // --- Passive orbit ring — keep planet + ring + moon on the ship's tile ---
            if (em.HasComponent<ShipOrbitState>(localShip))
            {
                var orbit = em.GetComponentData<ShipOrbitState>(localShip);
                if (orbit.InOrbitRing && orbit.OrbitPlanetId != 0)
                    return orbit.OrbitPlanetId;
            }

            return 0;
        }

        /// <summary>
        /// Resolves and caches local player ship entity — LocalPlayerShipTag first, then GhostOwner NetworkId.
        /// Returns false while team/rejoin flow suppresses control so map-load orphans do not drive camera.
        /// While <see cref="ClientJoinSettleCache.ShouldSkipShipEntityQueries"/>, never runs ship
        /// <c>ToEntityArray</c> / <c>ToComponentDataArray</c> — only Instantiates-hook seed or cache
        /// (asteroid tint calls this from map-body sync after Join Team).
        /// </summary>
        bool TryResolveLocalPlayerShipEntityCached(EntityManager em, out Entity localShipEntity)
        {
            localShipEntity = Entity.Null;

            // [TITAN-ORBIT] Match EcsGameBridge / ShipVisualSyncSystem — no "my ship" before Join Team.
            if (ClientTeamFlowState.ShouldSuppressLocalPlayerControl())
            {
                _cachedLocalPlayerShipEntity = Entity.Null;
                LocalPlayerShipProxy = null;
                LocalPlayerShipVisualRoot = null;
                return false;
            }

            // --- Instantiates / post–TeamChoice hold: no ship archetype gather ---
            // [TITAN-ORBIT] Player.log 2026-07-27: TeamChoiceResult → SyncExistingWorldBodyProxyTransforms
            // → RefreshAsteroidTerritoryTintIfChanged → this method → ToComponentDataArray<GhostOwner>
            // → GatherComponentDataWithoutFilter → Crash!!!. EnsureShipProxies was already gated, but
            // map-body sync still called this every asteroid. Prefer seed (no gather) or bail.
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
            {
                // Seeded local ship is a known Entity — Exists/HasComponent are safe; ToEntityArray is not.
                if (LocalShipEntitySeed.TryGetSeededShip(em, out var seeded) &&
                    seeded != Entity.Null &&
                    em.Exists(seeded) &&
                    em.HasComponent<ShipTag>(seeded) &&
                    LocalShipEntitySeed.EntityMatchesLocalOwner(em, seeded))
                {
                    localShipEntity = seeded;
                    _cachedLocalPlayerShipEntity = seeded;
                    return true;
                }

                // Cache hit only — never fall through to CreateEntityQuery + ToEntityArray below.
                if (_cachedLocalPlayerShipEntity != Entity.Null &&
                    em.Exists(_cachedLocalPlayerShipEntity) &&
                    em.HasComponent<ShipTag>(_cachedLocalPlayerShipEntity) &&
                    LocalShipEntitySeed.EntityMatchesLocalOwner(em, _cachedLocalPlayerShipEntity))
                {
                    localShipEntity = _cachedLocalPlayerShipEntity;
                    return true;
                }

                return false;
            }

            if (_cachedLocalPlayerShipEntity != Entity.Null &&
                em.Exists(_cachedLocalPlayerShipEntity) &&
                em.HasComponent<ShipTag>(_cachedLocalPlayerShipEntity) &&
                LocalShipEntitySeed.EntityMatchesLocalOwner(em, _cachedLocalPlayerShipEntity))
            {
                localShipEntity = _cachedLocalPlayerShipEntity;
                return true;
            }

            if (_cachedLocalPlayerShipEntity != Entity.Null)
                _cachedLocalPlayerShipEntity = Entity.Null;

            if (!_queriesValid)
                return false;
            var localQuery = _localTaggedShipQuery;
            using var localEntities = localQuery.ToEntityArray(Unity.Collections.Allocator.Temp);
            if (localEntities.Length == 1 &&
                LocalShipEntitySeed.EntityMatchesLocalOwner(em, localEntities[0]))
            {
                localShipEntity = localEntities[0];
                _cachedLocalPlayerShipEntity = localShipEntity;
                return true;
            }

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (localId > 0)
            {
                var owned = _ownedShipQuery;
                using var owners = owned.ToComponentDataArray<GhostOwner>(Unity.Collections.Allocator.Temp);
                using var entities = owned.ToEntityArray(Unity.Collections.Allocator.Temp);
                for (int i = 0; i < entities.Length; i++)
                {
                    if (owners[i].NetworkId != localId)
                        continue;
                    localShipEntity = entities[i];
                    _cachedLocalPlayerShipEntity = localShipEntity;
                    return true;
                }
            }

            return false;
        }

        /// <summary>True when entity matches cached local ship — feeds ShipDisplayPose and weapon VFX.</summary>
        static bool IsLocalPlayerShip(Entity entity, Entity localShipEntity) =>
            localShipEntity != Entity.Null && entity == localShipEntity;

        /// <summary>
        /// World pose for a proxy. Movers wrap in sim, so display equals logical
        /// <see cref="LocalTransform"/> — no per-body tile offset.
        /// </summary>
        /// <param name="forceLogical">Unused; kept so call sites do not need a compile break.</param>
        Vector3 GetVisualPosition(Entity entity, EntityManager em, float3 logicalPos, bool forceLogical = false)
        {
            _ = entity;
            _ = em;
            _ = forceLogical;
            return logicalPos;
        }

        /// <summary>World pose for a proxy (logical = wrapped sim).</summary>
        Vector3 GetVisualPosition(Entity entity, float3 logicalPos)
        {
            _ = entity;
            return logicalPos;
        }

        /// <summary>
        /// True when this entity is the planet the local ship is orbiting or moon-docked on.
        /// </summary>
        bool ShouldForceNearestPlanetTile(EntityManager em, Entity entity)
        {
            if (_forceNearestPlanetId == 0 || !em.HasComponent<PlanetState>(entity))
                return false;
            return em.GetComponentData<PlanetState>(entity).PlanetId == _forceNearestPlanetId;
        }

        /// <summary>
        /// During <see cref="ClientJoinSettleCache.GhostSpawnBacklog"/>, create/sync only the
        /// Instantiates-hook seeded local ship — never <c>ToEntityArray</c> all ships.
        /// Remotes wait until the Instantiates queue drains.
        /// </summary>
        /// <param name="em">Client EntityManager.</param>
        /// <param name="alive">Entities that still need a proxy this frame (prune set).</param>
        void EnsureAndSyncLocalSeededShipProxy(EntityManager em, HashSet<Entity> alive)
        {
            // --- Team suppress: no owned hull until Join Team confirms ---
            if (ClientTeamFlowState.ShouldSuppressLocalPlayerControl())
                return;

            // --- Seed from Instantiates hook (no ship gather); recover when Instantiates idle ---
            if (!LocalShipEntitySeed.TryGetSeededShip(em, out var shipEntity))
                LocalShipEntitySeed.TryRecoverOwnedShip(em);

            if (!LocalShipEntitySeed.TryGetSeededShip(em, out shipEntity) ||
                shipEntity == Entity.Null ||
                !em.Exists(shipEntity) ||
                !em.HasComponent<LocalTransform>(shipEntity))
                return;

            // --- Warm local-ship cache without archetype gather ---
            // [TITAN-ORBIT] TryResolveLocalPlayerShipEntityCached skips ToEntityArray during
            // ShouldSkipShipEntityQueries; seeding the cache here lets tint / force-nearest reuse
            // the known entity once Instantiates-hook fires.
            _cachedLocalPlayerShipEntity = shipEntity;

            alive.Add(shipEntity);

            int networkId = 0;
            if (em.HasComponent<GhostOwner>(shipEntity))
                networkId = em.GetComponentData<GhostOwner>(shipEntity).NetworkId;

            TeamId team = TeamId.None;
            int shipLevel = 1;
            int branchIndex = 0;
            int shipFamilyConfigIndex = PlanetShipFamilyAssignment.HomeFamilyConfigIndex;
            if (em.HasComponent<ShipState>(shipEntity))
            {
                var ship = em.GetComponentData<ShipState>(shipEntity);
                team = ship.Team;
                shipLevel = Mathf.Max(1, ship.ShipLevel);
                branchIndex = Mathf.Max(0, ship.BranchIndex);
                shipFamilyConfigIndex = ship.ShipFamilyConfigIndex;
            }

            // Ghost Team can stay None for many frames after Join Team — use the RPC assign.
            team = ClientTeamFlowState.ResolvePresentationTeam(team);

            string chassisId = null;
            if (team != TeamId.None)
            {
                ShipStatApplyLogic.TryResolveChassisId(
                    em,
                    shipEntity,
                    team,
                    shipLevel,
                    branchIndex,
                    out chassisId,
                    allowFallback: true);
            }

            var lt = em.GetComponentData<LocalTransform>(shipEntity);
            float scale = Mathf.Max(0.25f, lt.Scale) * shipVisualScale;

            // --- Create hybrid GO if missing (or rebuild on chassis/team change) ---
            bool needCreate = true;
            if (_proxies.TryGetValue(shipEntity, out var existing) && existing != null)
            {
                _proxyShipLevels.TryGetValue(shipEntity, out int lastLevel);
                _proxyBranchIndices.TryGetValue(shipEntity, out int lastBranch);
                _proxyTeams.TryGetValue(shipEntity, out TeamId lastTeam);
                _proxyChassisIds.TryGetValue(shipEntity, out string lastChassis);
                bool sameHull = lastLevel == shipLevel
                    && lastBranch == branchIndex
                    && lastTeam == team
                    && string.Equals(lastChassis, chassisId, System.StringComparison.Ordinal);
                bool isDead = em.HasComponent<ShipState>(shipEntity)
                              && em.GetComponentData<ShipState>(shipEntity).IsDead;
                // Keep the death-frame hull so debris can snapshot MEGA / current modules.
                needCreate = !sameHull && !isDead;
                if (needCreate)
                    DestroyProxy(shipEntity);
            }

            if (needCreate)
            {
                float muzzleOffset = defaultMuzzleOffset;
                if (em.HasComponent<ShipWeaponConfig>(shipEntity))
                    muzzleOffset = em.GetComponentData<ShipWeaponConfig>(shipEntity).MuzzleOffset;

                var go = CreateShipProxy(
                    shipEntity, networkId, team, shipLevel, branchIndex, chassisId, scale, muzzleOffset);
                if (TryGetPresentationTransform(shipEntity, em, out var presentLt))
                    ApplyShipProxyTransform(shipEntity, em, true, presentLt, go.transform, scale);
                if (networkId > 0)
                    ShipWeaponProxyRegistry.SnapshotClearance(networkId);
            }

            // --- Pose sync for the one known entity (no WithEntityAccess / ToEntityArray) ---
            if (!_proxies.TryGetValue(shipEntity, out var proxyGo) || proxyGo == null)
                return;

            if (!TryGetPresentationTransform(shipEntity, em, out var poseLt))
                return;

            float poseScale = Mathf.Max(0.25f, poseLt.Scale) * shipVisualScale;
            LocalPlayerShipProxy = proxyGo;
            LocalPlayerShipVisualRoot = proxyGo.transform;
            ApplyShipProxyTransform(shipEntity, em, true, poseLt, proxyGo.transform, poseScale);

            if (em.HasComponent<ShipState>(shipEntity))
            {
                var ship = em.GetComponentData<ShipState>(shipEntity);
                _proxyShipLevels[shipEntity] = Mathf.Max(1, ship.ShipLevel);
                _proxyTeams[shipEntity] = ship.Team;
                _proxyBranchIndices[shipEntity] = Mathf.Max(0, ship.BranchIndex);
                ApplyShipDeathOrStowPresentation(em, shipEntity, proxyGo, in ship);

                // --- Local nameplate during Instantiates backlog (seeded path only) ---
                // [TITAN-ORBIT] Full SyncShipProxyTransforms is skipped while ShouldSkipShipEntityQueries;
                // still paint the local hull so the player sees name/bars after Join Team.
                // Do NOT Recompute top-of-team from this single ship — that would wipe other
                // teams' winners in the shared ShipTopOfTeamRoles snapshot (minimap + remotes).
                EnsureShipNameplate(proxyGo, networkId);
                EcsGameBridge.RefreshPlayerDisplayNameCache();
                int score = 0;
                if (em.HasComponent<ShipMatchStats>(shipEntity))
                    score = em.GetComponentData<ShipMatchStats>(shipEntity).Score;

                // [TITAN-ORBIT] Same fully-landed / turret-stow gates as the batched nameplate path.
                bool landedOnMoon = IsShipFullyLandedOnMoon(em, shipEntity);
                bool stowedInTurret = IsShipHullStowed(em, shipEntity);
                ApplyShipNameplatePresentation(
                    proxyGo, networkId, ship, score,
                    landedOnMoon, stowedInTurret, IsMegaNameplateHull(em, shipEntity));
            }
        }

        /// <summary>
        /// Spawns missing ship proxies and rebuilds when team, ship level, branch, or chassis id changes.
        /// Does not move transforms — SyncShipProxyTransforms handles per-frame pose.
        /// <para>
        /// [TITAN-ORBIT] Under TransformQuarantine, Entities Graphics ship meshes are skipped — this hybrid
        /// path is the only hull the player sees. Branch/chassis must be tracked or moon-menu ship picks
        /// look unlocked but keep showing the wrong prefab.
        /// </para>
        /// </summary>
        void EnsureShipProxies(EntityManager em)
        {
            TryResolveLocalPlayerShipEntityCached(em, out var localShipEntity);

            _shipEnsureScratch.Clear();
            foreach (var existing in _shipProxyEntities)
                _shipEnsureScratch.Add(existing);

            // New hulls only — chassis rebuilds walk the known proxy set above.
            if (_queriesValid)
            {
                int ecsCount = _shipQuery.CalculateEntityCount();
                if (ecsCount > _shipProxyEntities.Count)
                {
                    using var discovered = _shipQuery.ToEntityArray(Unity.Collections.Allocator.Temp);
                    for (int d = 0; d < discovered.Length; d++)
                    {
                        if (!_proxies.ContainsKey(discovered[d]))
                            _shipEnsureScratch.Add(discovered[d]);
                    }
                }
            }

            int localNetworkId = EcsGameBridge.GetLocalNetworkId();
            bool suppressOwnedVisuals = ClientTeamFlowState.ShouldSuppressLocalPlayerControl();

            for (int i = 0; i < _shipEnsureScratch.Count; i++)
            {
                var entity = _shipEnsureScratch[i];
                if (!em.Exists(entity) || !em.HasComponent<LocalTransform>(entity))
                    continue;
                var lt = em.GetComponentData<LocalTransform>(entity);
                bool isLocalPlayerShip = IsLocalPlayerShip(entity, localShipEntity);
                float scale = Mathf.Max(0.25f, lt.Scale) * shipVisualScale;

                int networkId = 0;
                if (em.HasComponent<GhostOwner>(entity))
                    networkId = em.GetComponentData<GhostOwner>(entity).NetworkId;

                bool isClaimedLocal =
                    LocalShipEntitySeed.TryGetOwnedShipEntityUnchecked(em, out var claimed) &&
                    claimed == entity;

                // [TITAN-ORBIT] Do not spawn a hybrid hull for the local NetworkId until team confirm.
                // Ownerless Instantiates (NetworkId 0) used to skip this gate and appear grey at
                // the prefab origin — hide those too while Confirm is still deferred.
                if (suppressOwnedVisuals &&
                    ((localNetworkId > 0 && networkId == localNetworkId) ||
                     isClaimedLocal ||
                     (networkId <= 0 && ClientTeamFlowState.HasDeferredTeamChoiceConfirmPending)))
                {
                    if (_proxies.ContainsKey(entity))
                        DestroyProxy(entity);
                    continue;
                }

                // --- Resolve live chassis identity (level + branch → chassis id) ---
                // [NETCODE] ShipState.BranchIndex is ghosted with ShipLevel — required for correct hull.
                TeamId team = TeamId.None;
                int shipLevel = 1;
                int branchIndex = 0;
                int shipFamilyConfigIndex = PlanetShipFamilyAssignment.HomeFamilyConfigIndex;
                if (em.HasComponent<ShipState>(entity))
                {
                    var ship = em.GetComponentData<ShipState>(entity);
                    team = ship.Team;
                    shipLevel = Mathf.Max(1, ship.ShipLevel);
                    branchIndex = Mathf.Max(0, ship.BranchIndex);
                    shipFamilyConfigIndex = ship.ShipFamilyConfigIndex;
                }

                if (isClaimedLocal || isLocalPlayerShip)
                    team = ClientTeamFlowState.ResolvePresentationTeam(team);

                string chassisId = null;
                if (team != TeamId.None && em.HasComponent<ShipState>(entity))
                {
                    var presented = em.GetComponentData<ShipState>(entity);
                    if (BotShipPresentation.TryResolveChassis(
                            em,
                            entity,
                            presented,
                            out chassisId,
                            out int presentedLevel,
                            out int presentedBranch))
                    {
                        shipLevel = presentedLevel;
                        branchIndex = presentedBranch;
                    }
                }

                // [TITAN-ORBIT] Chassis swap while moon-docked: keep the old hull's spinning
                // surface contact so the new ship appears glued to the same moon pose.
                Vector3 preservedMoonSurfaceDir = default;
                bool havePreservedMoonSurfaceDir = false;

                if (_proxies.TryGetValue(entity, out var existing) && existing != null)
                {
                    _proxyShipLevels.TryGetValue(entity, out int lastLevel);
                    _proxyBranchIndices.TryGetValue(entity, out int lastBranch);
                    _proxyTeams.TryGetValue(entity, out TeamId lastTeam);
                    _proxyChassisIds.TryGetValue(entity, out string lastChassis);

                    // Same level + different branch (or chassis) still needs a new hull prefab.
                    bool sameHull = lastLevel == shipLevel
                        && lastBranch == branchIndex
                        && lastTeam == team
                        && string.Equals(lastChassis, chassisId, System.StringComparison.Ordinal);
                    bool isDead = em.HasComponent<ShipState>(entity)
                                  && em.GetComponentData<ShipState>(entity).IsDead;
                    if (sameHull || isDead)
                        continue;

                    // Capture contact dir before DestroyProxy clears the old applier.
                    var oldMoonDockVisual = existing.GetComponent<ShipMoonDockVisualApplier>();
                    if (oldMoonDockVisual != null && oldMoonDockVisual.IsDrivingMoonDockPresentation)
                    {
                        preservedMoonSurfaceDir = oldMoonDockVisual.LandingSurfaceDir;
                        havePreservedMoonSurfaceDir = preservedMoonSurfaceDir.sqrMagnitude > 0.0001f;
                    }

                    DestroyProxy(entity);
                }

                float muzzleOffset = defaultMuzzleOffset;
                if (em.HasComponent<ShipWeaponConfig>(entity))
                    muzzleOffset = em.GetComponentData<ShipWeaponConfig>(entity).MuzzleOffset;

                var go = CreateShipProxy(
                    entity, networkId, team, shipLevel, branchIndex, chassisId, scale, muzzleOffset);
                if (TryGetPresentationTransform(entity, em, out var presentLt))
                    ApplyShipProxyTransform(entity, em, isLocalPlayerShip, presentLt, go.transform, scale);
                if (networkId > 0)
                    ShipWeaponProxyRegistry.SnapshotClearance(networkId);

                // After pose apply: if still fully moon-docked, snap cinematic to landed (chassis swap).
                // Prefer preserved surface dir so purchase keeps the spinning moon pose.
                var moonDockVisual = go.GetComponent<ShipMoonDockVisualApplier>();
                if (moonDockVisual != null)
                {
                    if (havePreservedMoonSurfaceDir)
                        moonDockVisual.SeedFullyLandedPresentation(em, preservedMoonSurfaceDir);
                    else
                        moonDockVisual.SeedFullyLandedPresentation(em);
                }
            }
        }

        /// <summary>
        /// Per-frame ship proxy pose sync from presentation cache. Skips transform during moon-dock cinematic.
        /// Registers weapon mounts with ShipWeaponProxyRegistry by network id.
        /// </summary>
        void SyncShipProxyTransforms(EntityManager em, HashSet<Entity> alive)
        {
            MegaShipWeaponVisualTargets.RebuildFromProxies(em, _proxies);
            TryResolveLocalPlayerShipEntityCached(em, out var localShipEntity);
            int localNetworkId = EcsGameBridge.GetLocalNetworkId();
            bool suppressOwnedVisuals = ClientTeamFlowState.ShouldSuppressLocalPlayerControl();

            // --- Nameplate batch (collect during loop, flush after role recompute) ---
            _pendingShipNameplates.Clear();
            _nameplateRoleCandidates.Clear();

            _shipEnsureScratch.Clear();
            foreach (var existing in _shipProxyEntities)
                _shipEnsureScratch.Add(existing);

            for (int i = 0; i < _shipEnsureScratch.Count; i++)
            {
                var entity = _shipEnsureScratch[i];
                if (!em.Exists(entity))
                    continue;
                alive.Add(entity);

                int networkId = 0;
                if (em.HasComponent<GhostOwner>(entity))
                    networkId = em.GetComponentData<GhostOwner>(entity).NetworkId;

                // [TITAN-ORBIT] Tear down leftover owned proxies while Join Team / rejoin is pending.
                if (suppressOwnedVisuals && localNetworkId > 0 && networkId == localNetworkId)
                {
                    if (_proxies.ContainsKey(entity))
                        DestroyProxy(entity);
                    continue;
                }

                if (!_proxies.TryGetValue(entity, out var go) || go == null)
                    continue;

                if (!TryGetPresentationTransform(entity, em, out var lt))
                    continue;

                float scale = Mathf.Max(0.25f, lt.Scale) * shipVisualScale;

                bool skipTransformSync = false;
                var moonDockVisual = go.GetComponent<ShipMoonDockVisualApplier>();
                if (moonDockVisual != null)
                    skipTransformSync = moonDockVisual.ShouldSkipTransformSync;
                else if (em.HasComponent<ShipMoonDockState>(entity))
                {
                    var moonDock = em.GetComponentData<ShipMoonDockState>(entity);
                    // [TITAN-ORBIT] Same gate as ShipMoonDockVisualApplier — fully landed stays skipped
                    // even if approach delay briefly replicates as 0.
                    bool approachReady = moonDock.LandingApproachDelay + 0.0001f >= GemEconomyConstants.MoonLandingApproachDelaySeconds;
                    bool fullyLanded = moonDock.LandingProgress + 0.0001f >= GemEconomyConstants.MoonLandingCompleteThreshold;
                    skipTransformSync = moonDock.MoonPlanetId != 0
                        && moonDock.LandingProgress > 0.001f
                        && (approachReady || fullyLanded);
                }

                bool isLocalPlayerShip = IsLocalPlayerShip(entity, localShipEntity);
                if (isLocalPlayerShip)
                {
                    LocalPlayerShipProxy = go;
                    LocalPlayerShipVisualRoot = go != null ? go.transform : null;
                }

                if (!skipTransformSync)
                    ApplyShipProxyTransform(entity, em, isLocalPlayerShip, lt, go.transform, scale);
                else
                {
                    if (isLocalPlayerShip)
                        ShipDisplayPose.SetLocalPose(go.transform.position, go.transform.rotation);
                    MegaShipWeaponVisualSync.Apply(em, entity, go);
                    ShipWeaponManualAimVisual.Apply(em, entity, go);
                }

                if (em.HasComponent<ShipState>(entity))
                {
                    var ship = em.GetComponentData<ShipState>(entity);
                    BotShipPresentation.Read(
                        em, entity, ship,
                        out int presentLevel, out int presentBranch, out _, out _, out _);
                    _proxyShipLevels[entity] = presentLevel;
                    _proxyTeams[entity] = ship.Team;
                    _proxyBranchIndices[entity] = presentBranch;
                    ApplyShipDeathOrStowPresentation(em, entity, go, in ship);

                    // Owner paint comes from local prefs so your hull does not wait on
                    // a ghost/RPC that may still be Default after join.
                    ShipAccentColors ghostAccents = default;
                    if (em.HasComponent<ShipAccentColors>(entity))
                        ghostAccents = em.GetComponentData<ShipAccentColors>(entity);
                    ShipAccentColors accents = LocalPlayerShipAccents.ResolveForPresentation(
                        isLocalPlayerShip, ghostAccents);
                    int accentKey = accents.CacheKey;
                    _proxyAccentKeys.TryGetValue(entity, out int lastAccent);
                    if (lastAccent != accentKey)
                    {
                        ShipColorizeAccentApplier.ApplyFromCapturedBase(go, accents, ship.Team);
                        var propulsion = go.GetComponent<ShipPropulsionVisualApplier>();
                        if (propulsion != null)
                            propulsion.RefreshFromCurrentStyle();
                        _proxyAccentKeys[entity] = accentKey;
                    }

                    // --- Nameplate vitals / role candidates (no extra ship gather) ---
                    QueueShipNameplate(em, entity, go, networkId, ship);
                }

                if (networkId > 0)
                {
                    _proxyNetworkIds.TryGetValue(entity, out int existingId);
                    if (existingId != networkId)
                    {
                        if (existingId > 0)
                            ShipWeaponProxyRegistry.Unregister(existingId, go.transform);
                        ShipWeaponProxyRegistry.Register(networkId, go.transform);
                        ShipWeaponProxyRegistry.SnapshotClearance(networkId);
                        _proxyNetworkIds[entity] = networkId;
                    }
                }
            }

            // --- Paint nameplates after winners are known ---
            FlushPendingShipNameplates();
        }

        /// <summary>
        /// Instantiates ship visual hierarchy with bank, moon-dock, propulsion, and attribute-scale appliers bound to ECS entity.
        /// Prefab comes from the exact chassis id (level + branch) so upgrade-tree picks match the hull on screen.
        /// </summary>
        GameObject CreateShipProxy(
            Entity entity,
            int networkId,
            TeamId team,
            int shipLevel,
            int branchIndex,
            string chassisId,
            float scale,
            float muzzleOffset)
        {
            // --- Instantiate chassis-specific hull ---
            GameObject go;
            if (ShipVisualApplier.TryCreateShipVisualForChassis(
                    shipFamily, shipVisualPrefab, team, shipLevel, chassisId, out go))
            {
                go.name = "ShipTagProxy";
            }
            else
            {
                go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                go.name = "ShipTagProxy";
                var col = go.GetComponent<Collider>();
                if (col != null) Destroy(col);
                var renderer = go.GetComponent<Renderer>();
                if (renderer != null)
                {
                    renderer.material = new Material(Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard"));
                    renderer.material.color = team.ToColor();
                }
            }

            if (networkId > 0)
                _proxyNetworkIds[entity] = networkId;

            // --- Bookkeeping for rebuild detection ---
            _proxyShipLevels[entity] = shipLevel;
            _proxyBranchIndices[entity] = branchIndex;
            _proxyChassisIds[entity] = chassisId ?? string.Empty;
            _proxyTeams[entity] = team;
            MatchPresentationRoot.Adopt(go);
            _proxies[entity] = go;
            RegisterProxyKind(entity, ProxyVisualKind.Ship);

            ShipAccentColors spawnGhost = default;
            var visWorld = EcsGameBridge.GetVisualizationWorld();
            if (visWorld != null && visWorld.IsCreated)
            {
                var visEm = visWorld.EntityManager;
                if (visEm.Exists(entity) && visEm.HasComponent<ShipAccentColors>(entity))
                    spawnGhost = visEm.GetComponentData<ShipAccentColors>(entity);
            }

            int localNetworkId = EcsGameBridge.GetLocalNetworkId();
            bool isLocalOwner = localNetworkId > 0 && networkId == localNetworkId;
            ShipAccentColors spawnAccents = LocalPlayerShipAccents.ResolveForPresentation(
                isLocalOwner, spawnGhost);
            ShipColorizeAccentApplier.CaptureBaseAndApply(go, spawnAccents, team);
            _proxyAccentKeys[entity] = spawnAccents.CacheKey;

            // Family prefix from chassis id (AstroEagle_T2 → AstroEagle) when available.
            ShipFamilyDefinition bindFamily = shipFamily;
            string familyPrefix = shipFamily != null ? shipFamily.familyId : "AstroEagle";
            if (!string.IsNullOrEmpty(chassisId)
                && ShipStatApplyLogic.TryResolveFamilyForChassisId(chassisId, out ShipFamilyDefinition resolved)
                && resolved != null)
            {
                bindFamily = resolved;
                familyPrefix = resolved.familyId;
            }

            // --- Cross-family part remaps before collectors / scale Bind ---
            var swapVisual = go.GetComponent<ShipComponentVisualSwapApplier>();
            if (swapVisual == null)
                swapVisual = go.AddComponent<ShipComponentVisualSwapApplier>();
            swapVisual.Bind(entity, familyPrefix, bindFamily, team, networkId, muzzleOffset);

            ShipWeaponMountCollector.EnsureWeaponMountsOnHierarchy(go.transform, muzzleOffset);
            ShipWingTractorBeamCollector.EnsureWingTractorBeamsOnHierarchy(go.transform);

            var moonDockVisual = go.GetComponent<ShipMoonDockVisualApplier>();
            if (moonDockVisual == null)
                moonDockVisual = go.AddComponent<ShipMoonDockVisualApplier>();
            moonDockVisual.Bind(entity, scale);

            var propulsionVisual = go.GetComponent<ShipPropulsionVisualApplier>();
            if (propulsionVisual == null)
                propulsionVisual = go.AddComponent<ShipPropulsionVisualApplier>();

            // Scene / ModularJetFlame2 settings are the fallback. RebuildVfx prefers
            // ThrusterVfxBank by family id; remapped mounts use ShipPartVisualSource.
            propulsionVisual.Bind(entity, familyPrefix, propulsionVfxSettings, bindFamily);
            swapVisual.CapturePropulsionBind(familyPrefix, propulsionVfxSettings, bindFamily);

            // --- Cosmetic bank (roll while turning) ---
            // [HYBRID] MEGA hulls use MegaShipCatalog.bankVisualSettings; regular families
            // use ShipFamilyDefinition.bankVisualSettings (shared Resources default today).
            var bankVisual = go.GetComponent<ShipBankVisualApplier>();
            if (bankVisual == null)
                bankVisual = go.AddComponent<ShipBankVisualApplier>();
            bankVisual.Bind(entity, ShipBankVisualSettings.ResolveForChassis(chassisId, bindFamily));

            // --- Damage smoke (hull HP → trail density) ---
            // [HYBRID] Cosmetic only — profile from ShipFamilyDefinition.damageSmokeSettings.
            var damageSmokeVisual = go.GetComponent<ShipDamageSmokeVisualApplier>();
            if (damageSmokeVisual == null)
                damageSmokeVisual = go.AddComponent<ShipDamageSmokeVisualApplier>();
            ShipDamageSmokeSettings smokeSettings = bindFamily != null
                ? bindFamily.damageSmokeSettings
                : null;
            if (smokeSettings == null)
                smokeSettings = ShipDamageSmokeSettings.LoadDefault();
            damageSmokeVisual.Bind(entity, smokeSettings, familyPrefix, bindFamily);

            // --- Burn / shock looping impact (DoT + stun duration) ---
            var statusLoopVfx = go.GetComponent<ShipStatusLoopVfxApplier>();
            if (statusLoopVfx == null)
                statusLoopVfx = go.AddComponent<ShipStatusLoopVfxApplier>();
            statusLoopVfx.Bind(entity);

            var attributeScaleVisual = go.GetComponent<ShipComponentAttributeScaleApplier>();
            if (attributeScaleVisual == null)
                attributeScaleVisual = go.AddComponent<ShipComponentAttributeScaleApplier>();
            attributeScaleVisual.Bind(entity, familyPrefix, bindFamily);

            // --- World nameplate (name / badge / thin bars / top-role slots) ---
            // [HYBRID] Presentation only — vitals pushed from SyncShipProxyTransforms.
            EnsureShipNameplate(go, networkId);

            if (networkId > 0)
                ShipWeaponProxyRegistry.Register(networkId, go.transform);

            return go;
        }

        /// <summary>
        /// Ensures a <see cref="ShipWorldNameplate"/> exists on the hybrid ship proxy and binds
        /// the owner NetworkId. Safe to call repeatedly (Bind rebuilds only when needed).
        /// </summary>
        /// <param name="proxyGo">Ship proxy GameObject from <see cref="CreateShipProxy"/>.</param>
        /// <param name="networkId">Owner <c>GhostOwner.NetworkId</c> (0 until known).</param>
        static void EnsureShipNameplate(GameObject proxyGo, int networkId)
        {
            // --- EnsureShipNameplate ---
            if (proxyGo == null)
                return;

            var nameplate = proxyGo.GetComponent<ShipWorldNameplate>();
            if (nameplate == null)
                nameplate = proxyGo.AddComponent<ShipWorldNameplate>();
            nameplate.Bind(networkId);
        }

        /// <summary>
        /// Paints one ship nameplate from already-read ship/match state and the last
        /// <see cref="ShipTopOfTeamRoles.Recompute"/> / rank snapshot. No ECS queries.
        /// </summary>
        /// <param name="isLandedOnMoon">
        /// True when the ship is fully docked on a gem moon — plate is hidden for that state.
        /// </param>
        /// <param name="isStowedInTurret">
        /// True when the ship is piloting a planetary defense pad — plate is hidden.
        /// </param>
        /// <param name="isMega">
        /// True when the hull is a purchased MEGA — plate sits above mid-center, not under the ship.
        /// </param>
        void ApplyShipNameplatePresentation(
            GameObject proxyGo,
            int networkId,
            in ShipState ship,
            int score,
            bool isLandedOnMoon,
            bool isStowedInTurret,
            bool isMega)
        {
            // --- ApplyShipNameplatePresentation ---
            if (proxyGo == null)
                return;

            var nameplate = proxyGo.GetComponent<ShipWorldNameplate>();
            if (nameplate == null)
                return;

            string displayName = EcsGameBridge.GetCachedPlayerDisplayName(networkId);
            if (!_nameplateRankByNetworkId.TryGetValue(networkId, out int rank))
                rank = 1;

            // --- Truce partner ---
            // The team comes from the HUD's own cache, so a ship that cannot be read costs nothing.
            bool isAlly = TruceFeed.IsAlly(_nameplateLocalTeam, networkId, ship.Team, out float allyUntil);
            int allySeconds = allyUntil > 0f ? Mathf.Max(0, Mathf.CeilToInt(allyUntil - Time.unscaledTime)) : -1;

            nameplate.ApplyPresentation(
                networkId,
                displayName,
                EcsGameBridge.GetCachedPlayerBadgeId(networkId),
                ship.Team,
                ship.IsDead,
                ship.AwaitingTeamSelection,
                isLandedOnMoon,
                isStowedInTurret,
                ship.ShipLevel,
                score,
                rank,
                ship.Health,
                ship.MaxHealth,
                ship.CurrentGems,
                ship.GemCapacity,
                ship.CurrentPeople,
                ship.PeopleCapacity,
                ShipTopOfTeamRoles.IsKiller(ship.Team, networkId),
                ShipTopOfTeamRoles.IsMiner(ship.Team, networkId),
                ShipTopOfTeamRoles.IsTransporter(ship.Team, networkId),
                ShipTopOfTeamRoles.IsQuartermaster(ship.Team, networkId),
                isMega,
                isAlly,
                allySeconds);
        }

        /// <summary>Local player's team, read once per nameplate batch. None before joining one.</summary>
        TeamId _nameplateLocalTeam;

        /// <summary>
        /// Recomputes top-of-team winners and per-team ranks, refreshes the player-name
        /// cache once, then paints every pending ship nameplate.
        /// </summary>
        void FlushPendingShipNameplates()
        {
            _nameplateLocalTeam = EcsGameBridge.TryGetLocalShipState(out ShipState mine) ? mine.Team : TeamId.None;

            // --- Role winners + ranks + name cache (once per ship sync batch) ---
            ShipTopOfTeamRoles.Recompute(_nameplateRoleCandidates);
            ShipMatchScoreLogic.ComputeTeamRanks(_nameplateRoleCandidates, _nameplateRankByNetworkId);
            EcsGameBridge.RefreshPlayerDisplayNameCache();

            for (int i = 0; i < _pendingShipNameplates.Count; i++)
            {
                PendingShipNameplate pending = _pendingShipNameplates[i];
                ApplyShipNameplatePresentation(
                    pending.Go,
                    pending.NetworkId,
                    pending.Ship,
                    pending.Score,
                    pending.IsLandedOnMoon,
                    pending.IsStowedInTurret,
                    pending.IsMega);
            }

            _pendingShipNameplates.Clear();
            _nameplateRoleCandidates.Clear();
        }

        /// <summary>
        /// Queues one ship for nameplate paint and records its match scores for role/rank recompute.
        /// Call only from the gated ship sync paths (no extra gathers).
        /// </summary>
        void QueueShipNameplate(
            EntityManager em,
            Entity entity,
            GameObject proxyGo,
            int networkId,
            in ShipState ship)
        {
            // --- QueueShipNameplate ---
            if (proxyGo == null)
                return;

            EnsureShipNameplate(proxyGo, networkId);

            int kills = 0;
            int gemsDeposited = 0;
            int peopleDelivered = 0;
            int gemsShared = 0;
            int score = 0;
            if (em.HasComponent<ShipMatchStats>(entity))
            {
                var stats = em.GetComponentData<ShipMatchStats>(entity);
                kills = stats.Kills;
                gemsDeposited = stats.GemsDeposited;
                peopleDelivered = stats.PeopleDelivered;
                gemsShared = stats.GemsShared;
                score = stats.Score;
            }

            // [NETCODE] ShipMoonDockState is ghosted — same component the orbit menu / dock VFX read.
            bool landedOnMoon = IsShipFullyLandedOnMoon(em, entity);
            // [NETCODE] ShipTurretControlState is ghosted — nameplate root is unparented, so we
            // must hide explicitly (SetActive(false) on the hull proxy is not enough).
            bool stowedInTurret = IsShipHullStowed(em, entity);
            bool isMega = IsMegaNameplateHull(em, entity);

            _nameplateRoleCandidates.Add(new ShipTopOfTeamRoles.Candidate
            {
                Team = ship.Team,
                OwnerNetworkId = networkId,
                Kills = kills,
                GemsDeposited = gemsDeposited,
                PeopleDelivered = peopleDelivered,
                GemsShared = gemsShared,
                Score = score,
                IsDead = ship.IsDead,
            });

            _pendingShipNameplates.Add(new PendingShipNameplate
            {
                Go = proxyGo,
                NetworkId = networkId,
                Ship = ship,
                Score = score,
                IsLandedOnMoon = landedOnMoon,
                IsStowedInTurret = stowedInTurret,
                IsMega = isMega,
            });
        }

        /// <summary>
        /// True when the ship is fully docked on a gem moon (deposit / orbit store allowed).
        /// Reads the already-synced ghost component for this entity only — not a map-body gather.
        /// </summary>
        /// <param name="em">Client world entity manager from the ship sync path.</param>
        /// <param name="shipEntity">Ship ghost entity already in hand from the ship loop.</param>
        /// <returns>True when MoonPlanetId is set and landing progress is at the complete threshold.</returns>
        /// <summary>
        /// True when the hull is hidden on a planetary turret pad.
        /// </summary>
        static bool IsShipHullStowed(EntityManager em, Entity shipEntity)
        {
            return em.HasComponent<ShipTurretControlState>(shipEntity)
                && em.GetComponentData<ShipTurretControlState>(shipEntity).IsControlling;
        }

        /// <summary>
        /// True when this hull should use the MEGA mid-center nameplate (ghost MEGA or MEGA chassis id).
        /// Reads the already-synced ghost / cached chassis id — not a ship gather.
        /// </summary>
        bool IsMegaNameplateHull(EntityManager em, Entity shipEntity)
        {
            if (em.HasComponent<MegaShipState>(shipEntity)
                && em.GetComponentData<MegaShipState>(shipEntity).IsMega)
                return true;

            return _proxyChassisIds.TryGetValue(shipEntity, out string chassisId)
                   && MegaShipCatalog.IsMegaChassisId(chassisId);
        }

        static bool IsShipFullyLandedOnMoon(EntityManager em, Entity shipEntity)
        {
            // --- Per-entity moon dock read (safe under quarantine — not a planet/asteroid scan) ---
            if (!em.HasComponent<ShipMoonDockState>(shipEntity))
                return false;

            var moonDock = em.GetComponentData<ShipMoonDockState>(shipEntity);
            return moonDock.MoonPlanetId != 0
                   && moonDock.LandingProgress + 0.0001f
                   >= GemEconomyConstants.MoonLandingCompleteThreshold;
        }

        /// <summary>[EDITOR] Default ship family asset when inspector field is empty.</summary>
        static ShipFamilyDefinition LoadDefaultShipFamily()
        {
#if UNITY_EDITOR
            return UnityEditor.AssetDatabase.LoadAssetAtPath<ShipFamilyDefinition>(DefaultShipFamilyAssetPath);
#else
            return null;
#endif
        }

        /// <summary>[EDITOR] Loads a GameObject prefab from project path for Awake defaults.</summary>
        static GameObject LoadDefaultPrefab(string assetPath)
        {
#if UNITY_EDITOR
            return UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
#else
            return null;
#endif
        }

        /// <summary>
        /// Max networked gem GO proxies per frame from the urgent Instantiates queue.
        /// GhostSpawn Instantiates is 16/frame. Once a gem ghost exists,
        /// we may Rent several pool GOs per frame so a small destroy burst becomes visible
        /// within a split second — still server-driven (no local invent).
        /// </summary>
        const int MaxUrgentGemProxiesPerFrame = 4;

        /// <summary>
        /// Creates GameObject proxies for gems that Instantiated this frame (from
        /// <see cref="GemClientEntityRegistry"/>). Bypasses the shared world-body budget so
        /// destroy bursts are not stuck behind asteroid Pending drain — but still rate-limits
        /// Instantiates per frame (see <see cref="MaxUrgentGemProxiesPerFrame"/>).
        /// </summary>
        void DrainUrgentGemProxies(EntityManager em, HashSet<Entity> alive)
        {
            // --- Skip during map Instantiates storm ---
            // [TITAN-ORBIT] Urgent gem Instantiates during Settling pile hitch cost onto join;
            // map load already drains Pending/SpawnRequest under the loading screen.
            if (ClientJoinSettleCache.Settling)
                return;

            var urgent = _urgentGemScratch;
            urgent.Clear();
            int remainingAfter = GemClientEntityRegistry.DrainUrgentVisualQueue(urgent, MaxUrgentGemProxiesPerFrame);
            if (urgent.Count == 0)
                return;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            int created = 0;

            for (int i = 0; i < urgent.Count; i++)
            {
                Entity entity = urgent[i];
                if (!em.Exists(entity) || !em.HasComponent<LocalTransform>(entity))
                {
                    GemClientEntityRegistry.NotifyDestroyed(entity);
                    continue;
                }

                if (_proxies.TryGetValue(entity, out var existing) && existing != null)
                {
                    ClearVisualQueueTags(em, entity);
                    if (!em.HasComponent<MapBodyHybridVisualLinked>(entity))
                        em.AddComponentData(entity, new MapBodyHybridVisualLinked());
                    alive.Add(entity);
                    continue;
                }

                var lt = em.GetComponentData<LocalTransform>(entity);
                if (!TryCreateWorldBodyProxyForEntity(em, entity, lt, out _))
                    continue;

                ClearVisualQueueTags(em, entity);
                if (!em.HasComponent<MapBodyHybridVisualLinked>(entity))
                    em.AddComponentData(entity, new MapBodyHybridVisualLinked());
                alive.Add(entity);
                // Do not consume world-body asteroid budget — gems use their own per-frame cap.
                _newWorldBodyProxiesThisFrame++;
                created++;
            }

            sw.Stop();
            if (TitanOrbitDebugFlags.LogAsteroidDestroyPerf)
            {
                Debug.Log(
                    $"[AsteroidDestroy] Urgent gem proxies created={created}/{urgent.Count} " +
                    $"queueLeft={remainingAfter} ms={sw.Elapsed.TotalMilliseconds:F2} " +
                    $"frameDtMs={Time.deltaTime * 1000f:F1}");
            }
        }

        /// <summary>
        /// Reuses a parked asteroid at this layout slot, or builds one. Position and size
        /// are applied by the caller. A recycled rock keeps its mesh.
        /// </summary>
        bool TryAcquireAsteroidProxy(EntityManager em, Entity entity, float3 position, float scale, out GameObject go)
        {
            int slot = AsteroidLayoutSlot.Read(em, entity);
            if (AsteroidVisualPool.TryTake(slot, out go) && go != null)
            {
                _asteroidLayoutSlots[entity] = slot;
                return true;
            }

            if (slot >= 0 && TryDetachHiddenAsteroid(slot, out go))
            {
                _asteroidLayoutSlots[entity] = slot;
                return true;
            }

            if (!WorldBodyVisualApplier.TryCreateAsteroidVisual(asteroidVisualPrefab, position, scale, out go))
            {
                go = null;
                return false;
            }

            _asteroidLayoutSlots[entity] = slot;
            return true;
        }

        /// <summary>
        /// Hides an asteroid proxy for its layout slot. Returns false for every other proxy kind.
        /// </summary>
        bool TryRecycleAsteroidProxy(Entity entity, GameObject go)
        {
            if (go == null)
                return false;
            if (!_proxyKinds.TryGetValue(entity, out ProxyVisualKind kind) || kind != ProxyVisualKind.Asteroid)
                return false;

            _asteroidLayoutSlots.TryGetValue(entity, out int slot);
            _asteroidLayoutSlots.Remove(entity);
            return AsteroidVisualPool.TryPark(slot, go);
        }

        /// <summary>
        /// Takes a hidden rock that is still registered to a dead entity at <paramref name="slot"/>.
        /// Respawn can arrive before the kill teardown parks it.
        /// </summary>
        bool TryDetachHiddenAsteroid(int slot, out GameObject go)
        {
            go = null;
            Entity owner = Entity.Null;
            foreach (KeyValuePair<Entity, int> pair in _asteroidLayoutSlots)
            {
                if (pair.Value != slot)
                    continue;
                owner = pair.Key;
                break;
            }

            if (owner == Entity.Null || !_proxies.TryGetValue(owner, out go) || go == null || go.activeSelf)
            {
                go = null;
                return false;
            }

            _proxies.Remove(owner);
            _asteroidLayoutSlots.Remove(owner);
            // The parked mesh is about to be registered on the respawned entity.
            // Forgetting it here lets the minimap drop the dead blip even when the
            // live rock count does not change.
            ForgetAsteroidProxy(owner);
            _proxyAsteroidTerritory.Remove(owner);
            if (_proxyKinds.TryGetValue(owner, out ProxyVisualKind kind))
            {
                UnregisterProxyKindCounts(kind);
                _proxyKinds.Remove(owner);
            }

            go.SetActive(true);
            return true;
        }

        /// <summary>
        /// Soft-kill GO teardown: hide the hybrid mesh but keep
        /// <see cref="AsteroidClientEntityRegistry"/> so respawn can hard-DestroyEntity the zombie.
        /// </summary>
        void TearDownAsteroidProxyKeepRegistry(Entity entity)
        {
            if (entity == Entity.Null)
                return;

            // Kill-handled so DetectAsteroidGemBursts does not re-fire on this rock.
            _asteroidBurstFired.Add(entity);
            _asteroidLastKnown.Remove(entity);
            ToroidalDisplay.RemoveEntity(entity);

            if (!_proxies.TryGetValue(entity, out var go))
                return;

            if (go != null && !TryRecycleAsteroidProxy(entity, go))
            {
                if (!GemVisualPool.TryReturn(go))
                    Destroy(go);
            }

            if (_proxyKinds.TryGetValue(entity, out var registeredKind))
            {
                UnregisterProxyKindCounts(registeredKind);
                _proxyKinds.Remove(entity);
            }

            _proxies.Remove(entity);
            _proxyNetworkIds.Remove(entity);
            _asteroidLayoutSlots.Remove(entity);
            ForgetAsteroidProxy(entity);
            _proxyAsteroidTerritory.Remove(entity);
            // Mesh is parked — strip ECS collision now or the ship rams empty space.
            ClientAsteroidCollisionCull.TryDisablePhysicsCollider(entity);
            // Intentionally skip AsteroidClientEntityRegistry.NotifyDestroyed — ECS zombie remains.
        }

        /// <summary>
        /// Starts the cosmetic death breakup, then hides the live hull — or hides a turret-stowed
        /// ship, or shows the hull again after respawn.
        /// <para>
        /// [TITAN-ORBIT] We do <b>not</b> <c>SetActive(false)</c> until debris actually exists.
        /// <see cref="ShipState.IsDead"/> can replicate a tick before
        /// <see cref="ShipDeathVfxState.Packed"/> (different ghost components; Packed is an
        /// event word that goes 0 → seed → 0 → new seed). The first death usually had both in
        /// the same first snapshot. The second death hid the still-intact proxy while Packed
        /// was still 0, so <see cref="ShipDeathDebrisDriver.TryBegin"/> no-op'd and the ship
        /// popped out. Hiding only after a wreck is playing (and retrying while it is not)
        /// keeps every death exploding.
        /// </para>
        /// </summary>
        /// <param name="em">Client presentation EntityManager.</param>
        /// <param name="shipEntity">Ship ghost this proxy follows.</param>
        /// <param name="proxyGo">Hybrid GameObject hull (must still be snapshot-able).</param>
        /// <param name="ship">This frame's ghosted <see cref="ShipState"/>.</param>
        void ApplyShipDeathOrStowPresentation(
            EntityManager em,
            Entity shipEntity,
            GameObject proxyGo,
            in ShipState ship)
        {
            if (proxyGo == null)
                return;

            // --- Dead: explode first, hide only when wreckage is in the world ---
            if (ship.IsDead)
            {
                bool wreckPlaying = ShipDeathDebrisDriver.TryBegin(shipEntity, proxyGo, em)
                                    || ShipDeathDebrisDriver.IsPlaying(shipEntity);
                if (wreckPlaying && proxyGo.activeSelf)
                    proxyGo.SetActive(false);
                return;
            }

            // --- Alive: drop last death's debris and show the hull again (unless turret-stowed) ---
            ShipDeathDebrisDriver.End(shipEntity);
            bool stowedInTurret = IsShipHullStowed(em, shipEntity);
            if (stowedInTurret)
            {
                proxyGo.SetActive(false);
                return;
            }

            // Turret exit: the hull was inactive, so thruster jets kept a Hierarchy scale
            // captured while hidden (flames render ~1/ShipPresentationScale too big).
            // Show first, then rewrite mount + jet scale against the live hull.
            if (!proxyGo.activeSelf)
            {
                proxyGo.SetActive(true);
                RestoreThrusterScaleAfterTurretExit(proxyGo);
            }
        }

        /// <summary>
        /// Puts thruster meshes, pad smoke, and jet flames back on authored hull scale
        /// after <see cref="ApplyShipDeathOrStowPresentation"/> shows a stowed ship.
        /// </summary>
        static void RestoreThrusterScaleAfterTurretExit(GameObject proxyGo)
        {
            var attributeScale = proxyGo.GetComponent<ShipComponentAttributeScaleApplier>();
            if (attributeScale != null)
                attributeScale.ReapplyAuthoredScales();

            var smoke = proxyGo.GetComponent<ShipDamageSmokeVisualApplier>();
            if (smoke != null)
                smoke.ReapplyThrusterAnchorScale();

            var propulsion = proxyGo.GetComponent<ShipPropulsionVisualApplier>();
            if (propulsion != null)
                propulsion.NotifyHullShownAfterStow();
        }

        /// <summary>Tears down proxy GameObject and clears all per-entity registry entries.</summary>
        void DestroyProxy(Entity entity)
        {
            ShipDeathDebrisDriver.EndWithShip(entity);

            if (entity == _cachedDedicatedLocalShipEntity)
                _cachedDedicatedLocalShipEntity = Entity.Null;

            // --- Drop toroidal tile memory for this entity ---
            ToroidalDisplay.RemoveEntity(entity);
            GemClientEntityRegistry.NotifyDestroyed(entity);
            PlanetClientEntityRegistry.NotifyDestroyed(entity);
            AsteroidClientEntityRegistry.NotifyDestroyed(entity);
            _asteroidBurstFired.Remove(entity);
            _asteroidLastKnown.Remove(entity);
            _proxyViewPlaced.Remove(entity);

            if (_proxies.TryGetValue(entity, out var go))
            {
                if (_proxyNetworkIds.TryGetValue(entity, out int networkId) && go != null)
                    ShipWeaponProxyRegistry.Unregister(networkId, go.transform);
                if (go != null)
                {
                    // Keep camera / thruster refs from pointing at a destroyed hull GO.
                    if (LocalPlayerShipProxy == go)
                    {
                        LocalPlayerShipProxy = null;
                        LocalPlayerShipVisualRoot = null;
                    }

                    // Asteroid rocks park by layout slot. Gems recycle via GemVisualPool.
                    if (!TryRecycleAsteroidProxy(entity, go) && !GemVisualPool.TryReturn(go))
                        Destroy(go);
                }

                if (_proxyKinds.TryGetValue(entity, out var registeredKind))
                {
                    UnregisterProxyKindCounts(registeredKind);
                    _proxyKinds.Remove(entity);
                }

                ForgetAsteroidProxy(entity);
                _asteroidLayoutSlots.Remove(entity);
                _gemProxyEntities.Remove(entity);
                _shipProxyEntities.Remove(entity);
                _proxies.Remove(entity);
                _proxyNetworkIds.Remove(entity);
                _proxyShipLevels.Remove(entity);
                _proxyBranchIndices.Remove(entity);
                _proxyChassisIds.Remove(entity);
                _proxyTeams.Remove(entity);
                _proxyAccentKeys.Remove(entity);
                _proxyPlanetVisuals.Remove(entity);
                _planetSurfaceWaterSeeds.Remove(entity);
                _proxyAsteroidTerritory.Remove(entity);
                _proxyGemBonusTint.Remove(entity);
                _proxyGemSelfPickupFade.Remove(entity);
                _bulletStretchVisuals.Remove(entity);
            }
        }

        /// <summary>
        /// [LEGACY] Formerly consumed <see cref="BulletHitEventElement"/>. Impact VFX is now owned by
        /// <see cref="BulletVfxDriver"/> via <see cref="BulletHitRpc"/>. Kept for reference; not called.
        /// </summary>
        void ProcessBulletHitEvents(EntityManager em)
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<ActiveBulletsTag>());
            if (query.CalculateEntityCount() == 0)
                return;

            var bulletEntity = query.GetSingletonEntity();
            if (!em.HasBuffer<BulletHitEventElement>(bulletEntity))
                return;

            var hits = em.GetBuffer<BulletHitEventElement>(bulletEntity);
            for (int i = 0; i < hits.Length; i++)
            {
                var hit = hits[i];
                var team = (TeamId)hit.OwnerTeam;
                int bankIndex = hit.BankIndex >= 0 ? hit.BankIndex : defaultBulletBankIndex;
                float scaleMul = hit.ScaleMultiplier > 0f ? hit.ScaleMultiplier : defaultBulletScaleMultiplier;
                // --- Impact VFX on nearest tile to local ship (classic display) ---
                BulletImpactAttach.PlayAtLogicalPoint(
                    hit.HitPosition,
                    bulletVfxBank,
                    bankIndex,
                    team,
                    hit.Damage,
                    scaleMul);
            }

            hits.Clear();
        }

        /// <summary>
        /// People-transport float proxies — client-local presentation entities (not ghosts).
        /// Runs under TransformQuarantine (session-long) just like hybrid ships; only skipped while Settling.
        /// </summary>
        void DrawPeopleTransports(EntityManager em, HashSet<Entity> alive)
        {
            using var presentationQuery = em.CreateEntityQuery(
                ComponentType.ReadOnly<PeopleTransportPresentationTag>(),
                ComponentType.ReadOnly<PeopleTransportPresentation>(),
                ComponentType.ReadOnly<LocalTransform>());
            if (presentationQuery.IsEmptyIgnoreFilter)
                return;

            using var entities = presentationQuery.ToEntityArray(Unity.Collections.Allocator.Temp);
            using var presentations = presentationQuery.ToComponentDataArray<PeopleTransportPresentation>(Unity.Collections.Allocator.Temp);

            for (int i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                alive.Add(entity);
                var state = presentations[i];
                // Prefer presentation cache; fall back to entity LocalTransform (spawn frame).
                if (!TryGetPeopleTransportPresentationTransform(entity, em, out var lt))
                    continue;
                float scale = PeopleTransportVisualApplier.ComputeWorldScale(math.max(1f, state.Amount));
                var team = (TeamId)state.Team;

                if (!_proxies.TryGetValue(entity, out var go) || go == null)
                {
                    go = PeopleTransportVisualApplier.CreateVisual(peopleTransportVisualPrefab, state.Amount, team);
                    MatchPresentationRoot.Adopt(go);
                    _proxies[entity] = go;
                    RegisterProxyKind(entity, ProxyVisualKind.PeopleTransport);
                }

                var pos = GetVisualPosition(entity, lt.Position);
                ApplyProxyTransform(pos, lt.Rotation, go.transform, scale);
                PeopleTransportNameplate.Sync(go, state.TargetShipNetworkId, state.Amount);
            }
        }

        /// <summary>Applies team color materials to primitive fallback visuals.</summary>
        static void ApplyTeamColorToVisual(GameObject go, TeamId team)
        {
            var color = TeamColor(team);
            foreach (var renderer in go.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null) continue;
                renderer.material = WorldBodyVisualApplier.CreateLitMaterial(color);
            }
        }

        /// <summary>
        /// Bullet tracer display position — unwrap toward local ship so tracers crossing a seam
        /// stay near the combat they belong to.
        /// </summary>
        Vector3 GetBulletVisualPosition(Entity entity, EntityManager em, float3 logicalPos) =>
            GetVisualPosition(entity, em, logicalPos);

        Vector3 GetBulletVisualPosition(float3 logicalPos)
        {
            if (!_hasToroidalReference && !ToroidalDisplay.TryGetReferencePosition(out _toroidalReference))
                return logicalPos;
            _hasToroidalReference = true;
            return ToroidalDisplay.ToDisplayPosition(logicalPos, _toroidalReference);
        }

        /// <summary>
        /// [LEGACY] Formerly drew ECS <see cref="BulletTracerState"/> proxies. Muzzle/tracer/impact
        /// are now owned by <see cref="BulletVfxDriver"/>. Kept for reference; not called.
        /// </summary>
        void DrawBullets(EntityManager em, HashSet<Entity> alive)
        {
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<BulletTracerState>(),
                ComponentType.ReadOnly<LocalTransform>());
            using var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp);
            using var tracers = query.ToComponentDataArray<BulletTracerState>(Unity.Collections.Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Unity.Collections.Allocator.Temp);

            for (int i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                alive.Add(entity);
                var tracer = tracers[i];
                var lt = transforms[i];
                var team = (TeamId)tracer.OwnerTeam;
                int bankIndex = tracer.BankIndex >= 0 ? tracer.BankIndex : defaultBulletBankIndex;
                float scaleMul = tracer.ScaleMultiplier > 0f ? tracer.ScaleMultiplier : defaultBulletScaleMultiplier;
                float3 velocity = tracer.Velocity;
                float bulletSpeed = math.length(velocity);

                if (!_proxies.TryGetValue(entity, out var go) || go == null)
                {
                    go = new GameObject("BulletTracer");
                    MatchPresentationRoot.Adopt(go);
                    _proxies[entity] = go;

                    Vector3 spawnPos = GetBulletVisualPosition(entity, em, tracer.SpawnPosition);
                    Vector3 vel = velocity;
                    BulletVisualFactory.PlayMuzzleVfx(
                        spawnPos,
                        vel,
                        bulletVfxBank,
                        bankIndex,
                        team,
                        scaleMul,
                        tracer.Damage);
                    AudioManager.Instance?.PlayWeaponShootSound(
                        BulletVisualFactory.GetFirePowerSoundPitch(tracer.Damage),
                        BulletVisualFactory.GetFirePowerShootVolume(tracer.Damage));

                    GameObject visual = BulletVisualFactory.BuildVisual(
                        go.transform,
                        bulletVfxBank,
                        bankIndex,
                        team,
                        BulletShape.Sphere,
                        scaleMul,
                        bulletSpeed,
                        tracer.Damage,
                        noTrail: false);

                    if (bulletVfxBank != null
                        && bulletVfxBank.TryGetProfile(bankIndex, out var profile)
                        && profile != null
                        && profile.TryGetStretchLengthFactors(out float startFactor, out float endFactor))
                    {
                        ClientBulletStretchVisual.ApplyShotScale(scaleMul, ref startFactor, ref endFactor);
                        if (ClientBulletStretchVisual.TryAttach(go.transform, visual, startFactor, endFactor))
                            _bulletStretchVisuals[entity] = go.GetComponent<ClientBulletStretchVisual>();
                    }
                }

                go.transform.position = GetBulletVisualPosition(entity, em, lt.Position);
                if (math.lengthsq(velocity) > 0.0001f)
                    go.transform.rotation = Quaternion.LookRotation(((Vector3)velocity).normalized, Vector3.up);

                if (_bulletStretchVisuals.TryGetValue(entity, out var stretch) && stretch != null)
                {
                    float travelled = math.distance(tracer.SpawnPosition, tracer.Position);
                    float progress = travelled / math.max(0.5f, tracer.MaxDistance);
                    stretch.ApplyTravelProgress(progress);
                }
            }
        }

        /// <summary>Planet proxies — rebuild when home/team/level/id key changes; else position-only update.</summary>
        void DrawPlanets(EntityManager em, HashSet<Entity> alive)
        {
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<PlanetTag>(),
                ComponentType.ReadOnly<PlanetState>(),
                ComponentType.ReadOnly<LocalTransform>());
            using var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp);
            using var states = query.ToComponentDataArray<PlanetState>(Unity.Collections.Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Unity.Collections.Allocator.Temp);

            for (int i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                var state = states[i];
                var lt = transforms[i];
                float scale = math.max(0.25f, lt.Scale);

                var key = new PlanetVisualKey
                {
                    IsHome = state.IsHomePlanet,
                    Team = state.Ownership,
                    PlanetLevel = state.PlanetLevel,
                    PlanetId = state.PlanetId,
                };

                if (_proxies.TryGetValue(entity, out var go) && go != null)
                {
                    _proxyPlanetVisuals.TryGetValue(entity, out var existingKey);
                    if (existingKey.Equals(key))
                    {
                        // Existing proxy — always keep alive and update pose.
                        alive.Add(entity);
                        go.transform.position = GetVisualPosition(entity, lt.Position);
                        go.transform.rotation = lt.Rotation;
                        PlanetVisualBody.ApplyScale(go, scale);
                        continue;
                    }

                    DestroyProxy(entity);
                }

                // --- Rate-limit new Instantiates during join settle ---
                // [TITAN-ORBIT] Skip create this frame; entity stays without a proxy until budget allows.
                // Do NOT add to alive until a proxy exists (teardown only destroys existing proxies).
                if (!TryConsumeWorldBodyProxyBudget())
                    continue;

                if (!WorldBodyVisualApplier.TryCreatePlanetVisual(
                        homePlanetVisualPrefab,
                        neutralPlanetVisualPrefab,
                        planetMaterialPool,
                        state.IsHomePlanet,
                        state.Ownership,
                        state.PlanetLevel,
                        state.PlanetId,
                        scale,
                        out go,
                        state.ShipFamilyConfigIndex))
                {
                    go = CreatePrimitivePlanetProxy(state.Ownership);
                    MatchPresentationRoot.Adopt(go);
                    _proxies[entity] = go;
                }
                else
                {
                    MatchPresentationRoot.Adopt(go);
                    _proxies[entity] = go;
                }

                RegisterProxyKind(entity, ProxyVisualKind.Planet);
                alive.Add(entity);
                _proxyPlanetVisuals[entity] = key;
                // [TITAN-ORBIT] Backup Instantiates registry for quarantine-safe orbit Collect.
                PlanetClientEntityRegistry.NotifyInstantiated(entity);
                go.transform.position = GetVisualPosition(entity, lt.Position);
                go.transform.rotation = lt.Rotation;
                PlanetVisualBody.EnsureAndApplyScale(go, scale);
            }
        }

        /// <summary>Asteroid proxies — prefab or primitive sphere with spin visual helper.</summary>
        void DrawAsteroids(EntityManager em, HashSet<Entity> alive)
        {
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<AsteroidTag>(),
                ComponentType.ReadOnly<LocalTransform>());
            using var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Unity.Collections.Allocator.Temp);

            for (int i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                var lt = transforms[i];
                float scale = math.max(0.25f, lt.Scale);

                if (_proxies.TryGetValue(entity, out var go) && go != null)
                {
                    alive.Add(entity);
                    go.transform.position = GetVisualPosition(entity, lt.Position);
                    go.transform.localScale = Vector3.one * scale;
                    continue;
                }

                // --- Rate-limit new Instantiates during join settle ---
                if (!TryConsumeWorldBodyProxyBudget())
                    continue;

                if (!TryAcquireAsteroidProxy(em, entity, lt.Position, scale, out go))
                {
                    go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    go.name = "AsteroidTagProxy";
                    var col = go.GetComponent<Collider>();
                    if (col != null) Destroy(col);
                    var renderer = go.GetComponent<Renderer>();
                    if (renderer != null)
                    {
                        renderer.material = WorldBodyVisualApplier.CreateLitMaterial(new Color(0.55f, 0.45f, 0.35f));
                    }

                    WorldBodyVisualApplier.EnsureAsteroidSpin(go, lt.Position);
                }

                MatchPresentationRoot.Adopt(go);
                _proxies[entity] = go;
                RegisterProxyKind(entity, ProxyVisualKind.Asteroid);
                alive.Add(entity);
                go.transform.position = GetVisualPosition(entity, lt.Position);
                go.transform.localScale = Vector3.one * scale;
            }
        }

        /// <summary>
        /// Gem proxies — value-scaled via <see cref="GemVisualApplier"/> with end-of-life shrink;
        /// registers diameter for tractor beam.
        /// <para>
        /// [LEGACY] Not called from <see cref="SyncAllProxies"/> under TransformQuarantine
        /// (Pending/SpawnRequest + urgent Instantiates own gem creates). Kept for catch-up
        /// tooling — must match the urgent path: <see cref="GemClientMotionApplier"/> owns pose.
        /// </para>
        /// </summary>
        void DrawGems(EntityManager em, HashSet<Entity> alive)
        {
            using var query = em.CreateEntityQuery(
                ComponentType.ReadOnly<GemTag>(),
                ComponentType.ReadOnly<GemState>(),
                ComponentType.ReadOnly<LocalTransform>());
            using var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp);
            using var states = query.ToComponentDataArray<GemState>(Unity.Collections.Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Unity.Collections.Allocator.Temp);

            // --- Lifetime clock (ServerTick — same as SpawnServerTime stamp) ---
            float now = PlanetGemMoonOrbitClock.TryGetElapsedSeconds(out double tickNow, includeTickFraction: true)
                ? (float)tickNow
                : (float)Time.timeAsDouble;

            for (int i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                var state = states[i];
                var lt = transforms[i];
                float scale = GemVisualApplier.ComputeLifetimeVisualScale(
                    state.Value, state.SpawnServerTime, now);

                if (_proxies.TryGetValue(entity, out var go) && go != null)
                {
                    alive.Add(entity);
                    // Scale / diameter only — GemClientMotionApplier owns display pose (wrap tiles).
                    float previousGemScale = go.transform.localScale.x;
                    go.transform.localScale = Vector3.one * scale;
                    RefreshGemDiameter(entity, go, state.Value, previousGemScale, scale);
                    continue;
                }

                // --- Rate-limit new Instantiates during join settle ---
                if (!TryConsumeWorldBodyProxyBudget())
                    continue;

                // DrawGems catch-up — same pool Rent + motion applier as urgent Instantiates path.
                GemVisualPool.EnsurePrefab(gemVisualPrefab);
                if (!GemVisualApplier.TryCreateGemVisual(
                        gemVisualPrefab, state.Value, state.Tint, out go))
                {
                    go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    go.name = "GemTagProxy";
                    var col = go.GetComponent<Collider>();
                    if (col != null) Destroy(col);
                    var renderer = go.GetComponent<Renderer>();
                    if (renderer != null)
                        renderer.material = WorldBodyVisualApplier.CreateLitMaterial(
                            GemVisualTintColors.FallbackLit(state.Tint));
                }

                MatchPresentationRoot.Adopt(go);
                _proxies[entity] = go;
                RegisterProxyKind(entity, ProxyVisualKind.Gem);
                alive.Add(entity);
                Vector3 displayPos = GetVisualPosition(entity, lt.Position);
                go.transform.SetPositionAndRotation(displayPos, lt.Rotation);
                go.transform.localScale = Vector3.one * scale;
                GemVisualDiameterRegistry.SetDiameter(entity, GemVisualApplier.ReadWorldDiameter(go, state.Value));

                var motion = go.GetComponent<GemClientMotionApplier>();
                if (motion == null)
                    motion = go.AddComponent<GemClientMotionApplier>();
                motion.Bind(entity, lt.Position);
            }
        }

        /// <summary>
        /// Per-frame GO Instantiates cap — tighter while Settling (GhostSpawn Instantiates 16/frame).
        /// </summary>
        static int GetWorldBodyProxyBudgetThisFrame()
        {
            return ClientJoinSettleCache.Settling
                ? MaxNewWorldBodyProxiesWhileSettling
                : MaxNewWorldBodyProxiesPerFrame;
        }

        /// <summary>
        /// Returns true when a new world-body proxy Instantiates is allowed this frame
        /// (shared Pending drain + post-settle Draw* catch-up).
        /// </summary>
        bool TryConsumeWorldBodyProxyBudget()
        {
            if (_newWorldBodyProxiesThisFrame >= GetWorldBodyProxyBudgetThisFrame())
                return false;

            _newWorldBodyProxiesThisFrame++;
            return true;
        }

        /// <summary>
        /// Colored primitive sphere fallback when planet prefab pipeline fails.
        /// Mesh lives under <see cref="PlanetVisualBody"/> so the proxy root stays unit-scale.
        /// </summary>
        static GameObject CreatePrimitivePlanetProxy(TeamId ownership)
        {
            var go = new GameObject("PlanetTagProxy");
            Transform body = PlanetVisualBody.EnsureAndApplyScale(go, 1f);
            var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = "PlanetBody";
            sphere.transform.SetParent(body, false);
            var col = sphere.GetComponent<Collider>();
            if (col != null) Destroy(col);
            var renderer = sphere.GetComponent<Renderer>();
            if (renderer != null)
            {
                Color color = ownership == TeamId.None
                    ? new Color(0.35f, 0.55f, 1f)
                    : ownership.ToColor();
                renderer.material = WorldBodyVisualApplier.CreateLitMaterial(color);
            }

            return go;
        }

        /// <summary>Generic tagged-entity primitive drawer — legacy helper for simple debug proxies.</summary>
        void DrawTagged<T>(EntityManager em, HashSet<Entity> alive, PrimitiveType primitive, Color color, float scaleMul)
            where T : unmanaged, IComponentData
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<T>(), ComponentType.ReadOnly<LocalTransform>());
            using var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp);
            using var transforms = query.ToComponentDataArray<LocalTransform>(Unity.Collections.Allocator.Temp);

            for (int i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                alive.Add(entity);
                var lt = transforms[i];
                float scale = Mathf.Max(0.25f, lt.Scale) * scaleMul;

                if (!_proxies.TryGetValue(entity, out var go) || go == null)
                {
                    go = GameObject.CreatePrimitive(primitive);
                    go.name = typeof(T).Name + "Proxy";
                    var col = go.GetComponent<Collider>();
                    if (col != null) Destroy(col);
                    var renderer = go.GetComponent<Renderer>();
                    if (renderer != null)
                    {
                        renderer.material = new Material(Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard"));
                        renderer.material.color = color;
                    }
                    MatchPresentationRoot.Adopt(go);
                    _proxies[entity] = go;
                }

                go.transform.position = GetVisualPosition(entity, lt.Position);
                go.transform.rotation = lt.Rotation;
                go.transform.localScale = Vector3.one * scale;
            }
        }

        /// <summary>Hard-coded team palette for primitive fallback renderers.</summary>
        static Color TeamColor(TeamId team)
        {
            switch (team)
            {
                case TeamId.TeamA: return new Color(1f, 0.35f, 0.35f);
                case TeamId.TeamB: return new Color(0.35f, 0.75f, 1f);
                case TeamId.TeamC: return new Color(0.45f, 1f, 0.45f);
                default: return Color.white;
            }
        }

        void BindVisualizerQueries(EntityManager em)
        {
            var world = em.World;
            if (_queriesValid && _cachedQueryWorld == world && world != null && world.IsCreated)
                return;

            DisposeVisualizerQueries();
            if (world == null || !world.IsCreated)
                return;

            _cachedQueryWorld = world;
            _pendingBodiesQuery = em.CreateEntityQuery(new EntityQueryDesc
            {
                Any = new[]
                {
                    ComponentType.ReadOnly<MapBodyHybridVisualPending>(),
                    ComponentType.ReadOnly<MapBodyHybridVisualSpawnRequest>(),
                },
                All = new[] { ComponentType.ReadOnly<LocalTransform>() },
                None = new[] { ComponentType.ReadOnly<PendingSpawnPlaceholder>() },
            });
            _shipQuery = em.CreateEntityQuery(
                ComponentType.ReadOnly<ShipTag>(),
                ComponentType.ReadOnly<LocalTransform>());
            _localTaggedShipQuery = em.CreateEntityQuery(
                ComponentType.ReadOnly<LocalPlayerShipTag>(),
                ComponentType.ReadOnly<ShipTag>());
            _ownedShipQuery = em.CreateEntityQuery(typeof(ShipTag), typeof(GhostOwner));
            _queriesValid = true;
        }

        void DisposeVisualizerQueries()
        {
            if (_queriesValid && _cachedQueryWorld != null && _cachedQueryWorld.IsCreated)
            {
                _pendingBodiesQuery.Dispose();
                _shipQuery.Dispose();
                _localTaggedShipQuery.Dispose();
                _ownedShipQuery.Dispose();
            }

            _queriesValid = false;
            _cachedQueryWorld = null;
        }

        /// <summary>[UNITY] Unregisters weapon mounts and destroys all proxies on scene teardown.</summary>
        void OnDestroy()
        {
            DisposeVisualizerQueries();
            foreach (var kv in _proxies)
            {
                if (_proxyNetworkIds.TryGetValue(kv.Key, out int networkId) && kv.Value != null)
                    ShipWeaponProxyRegistry.Unregister(networkId, kv.Value.transform);
                if (kv.Value != null)
                    Destroy(kv.Value);
            }
            _proxies.Clear();
            _proxyNetworkIds.Clear();
            AsteroidVisualPool.DestroyParked();
            _asteroidLayoutSlots.Clear();
            _proxyShipLevels.Clear();
            _proxyBranchIndices.Clear();
            _proxyChassisIds.Clear();
            _proxyTeams.Clear();
            _proxyAccentKeys.Clear();
            _proxyPlanetVisuals.Clear();
            _planetSurfaceWaterSeeds.Clear();
            _proxyAsteroidTerritory.Clear();
            _proxyGemBonusTint.Clear();
            _proxyGemSelfPickupFade.Clear();
            ClearProxyCountStaticsIfOwner();
        }
    }
}
