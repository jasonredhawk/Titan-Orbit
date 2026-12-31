using Unity.Mathematics;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using TMPro;
using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Generation;
using TitanOrbit.Game;
using TitanOrbit.Input;
using TitanOrbit.Shared;
using TitanOrbit.Simulation;
using Shapes;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Minimap showing a larger region around the player (not full map).
    /// Displays: player and remote ships as a team-colored X, all the same pixel size
    /// (<see cref="ShipBlipSizePx"/>). A purchased MEGA swaps that mark for a solid
    /// team-colored triangle of the same size
    /// (<see cref="MinimapBlipAnchor.IsMega"/>).
    /// Troops aboard do not paint the ship icon. A hairline under the X or triangle fills left to
    /// right in Troop Cap purple (<c>CurrentPeople / PeopleCapacity</c>), the same idea
    /// as a nameplate bar. Spheres in the air between a ship and a planet get their own
    /// small team-colored dot. Nearby meshes come from <see cref="PeopleTransportVfxDriver"/>.
    /// Every other team's hops, and the whole torus while this map is expanded, come from
    /// <see cref="TroopHopBlipClientCache"/> (a position packet, not a world mesh). Small colored
    /// circles mark a team's top killer (blue) / gem miner (red) / transporter (yellow).
    /// Also planets, home planets, gem moons, and asteroids. Each team has its own color.
    /// Planet blips also draw a thin orbit ring at the gem-moon / ship orbit radius
    /// (<see cref="PlanetOrbitMath.GetOrbitRingCenterRadiusLocal"/>). The ring stays on the
    /// radar while any part of it still crosses the circle, even when the planet disc
    /// itself has not entered yet — the circular mask clips the rest. Ring RGB always matches
    /// the world orbit fill (idle white, or locked-in ship teams cycling ~1s each).
    /// The planet disc itself stays empty (dark interior, team-colored rim) at zero troops
    /// and fills from the bottom with team color as population rises toward the cap.
    /// Collapsed world radius scales with ship-level camera zoom (<see cref="CameraFollowEcs.CurrentHeightZoomFactor"/>)
    /// so the circle shows proportionally more map as the gameplay camera rises. Expanded mode still fits the full torus.
    /// Hovering a planet disc (or its off-screen edge arrow) shows the proper world name via
    /// <see cref="MinimapPlanetHoverTip"/>. Team Attack / Defend orders live in the
    /// <see cref="ShipCommsPanel"/> Comms Matrix — this map no longer pops those buttons.
    /// Clicks still pick a respawn planet (death overlay) or plant a Here ping (comms dock),
    /// except while comms are jammed in enemy territory — then the docked map is locked.
    /// Live comms sentences keep a dest bullseye on this disc for the message (and
    /// commander linger), clamped to the rim when the world point sits outside radar.
    /// Client presentation only — reads <see cref="MinimapBlipAnchor"/> caches, never map-body ECS gathers.
    /// The background disc, the rim, and the content mask are drawn by <c>TitanOrbitMinimapDisc.shader</c>
    /// so a full-screen map stays a smooth circle instead of a stretched low-resolution texture.
    /// </summary>
    public class MinimapController : MonoBehaviour
    {
        [Header("Minimap Settings")]
        [SerializeField] private float minimapRadius = 40f;
        [SerializeField] private float collapsedZoomOutMultiplier = 1.5f;
        [Tooltip(
            "When on, collapsed minimap world radius grows with ship-level camera height " +
            "(same proportion as CameraFollowEcs: CurrentHeight / heightAtLevel1). Expanded full-map mode is unchanged.")]
        [SerializeField] private bool scaleCollapsedRadiusWithShipLevel = true;
        [SerializeField] private float displaySize = 150f;
        [SerializeField] private RectTransform minimapContent;
        [SerializeField] private float sizeScaleFactor = 1.2f; // Increased from 0.5f - makes entities more visible when zoomed in
        /// <summary>
        /// Pixel size of every ship mark: the local player's X, every remote X, and the MEGA triangle.
        /// One constant so a higher ship level or a capital hull cannot draw a bigger blip than the player's own.
        /// </summary>
        const float ShipBlipSizePx = 9f;
        [SerializeField] private float asteroidBlipScaleFactor = 1f; // Asteroids use physical scale for blip size
        [SerializeField] private float moonBlipScaleFactor = 0.85f;
        [SerializeField] private float moonBlipMinSize = 5f;
        [Tooltip("Alpha of the thin moon-orbit ring around each planet blip (planet team, or locked-in ship teams).")]
        [SerializeField] [Range(0.15f, 1f)] private float planetOrbitRingAlpha = 0.4f;
        [SerializeField] private float edgeMarkerSize = 36f; // Base size of edge markers for planets outside visible area
        [SerializeField] private float edgeMarkerMinSize = 20f; // Minimum size for farthest planets
        [SerializeField] private float edgeMarkerMaxSize = 48f; // Maximum size for closest planets
        [SerializeField] private float maxPlanetDistance = 150f; // Maximum distance to consider for scaling (beyond minimap radius)
        
        [Header("Expand Settings")]
        [SerializeField] private float expandedSizePercent = 0.85f; // Percentage of screen to fill (85%)
        [SerializeField] private float expandedBackgroundAlpha = 0.9f;
        [Tooltip("World-space radius when expanded. Leave at 0 to auto-fit the full toroidal map.")]
        [SerializeField] private float fullMapRadius = 0f;
        [SerializeField] private float expandedMapFitPadding = 1.03f;

        [Header("Map size label")]
        [Tooltip("Optional; if null, a label is created on Start. Shows ToroidalMap width x height.")]
        [SerializeField] private TextMeshProUGUI mapSizeLabel;
        private float _lastMapSizeLabelW = float.NaN;
        private float _lastMapSizeLabelH = float.NaN;
        
        private RectTransform minimapRect;
        private RectTransform edgeMarkerContainer; // Container for edge markers (outside mask)
        private Image borderImage; // Reference to the border image
        /// <summary>Rim stroke measured inward from the background edge, in UI pixels.</summary>
        const float RingWidthPx = 10f;
        /// <summary>
        /// How far the stroke stays solid past the background edge, in UI pixels.
        /// The fill and the rim share one circle; this overlap is what hides the fill's outer edge.
        /// </summary>
        const float RingPastBackgroundPx = 5f;
        /// <summary>
        /// Extra size of the Border rect on each side, in UI pixels.
        /// Larger than <see cref="RingPastBackgroundPx"/> so the soft outer fade is not cut off by the quad.
        /// </summary>
        const float RingEdgeCoverPx = 7f;
        /// <summary>Filled-circle material shared by the background and the stencil mask. Radii stay 0 and 0.5.</summary>
        Material _filledDiscMaterial;
        /// <summary>Rim material on the Border image. Radii are in that larger rect's UV space and change with size.</summary>
        Material _ringDiscMaterial;
        /// <summary>Cached lookup of <c>TitanOrbit/UI/MinimapDisc</c>. Null until the shader has imported.</summary>
        static Shader _minimapDiscShader;
        static bool _loggedMissingMinimapDiscShader;
        /// <summary>Full-rect white quad the disc shader stretches. The circle comes from UV, not from the texture.</summary>
        static Sprite _discQuadSprite;
        static readonly int DiscInnerRadiusId = Shader.PropertyToID("_InnerRadius");
        static readonly int DiscOuterRadiusId = Shader.PropertyToID("_OuterRadius");
        private CanvasGroup canvasGroup; // Used to hide minimap until team chosen (keeps Update running so we can show again)
        private Button expandButton;
        private TextMeshProUGUI expandButtonLabel;
        private static Sprite _whiteUiSprite;
        private bool isExpanded = false;

        /// <summary>
        /// True after M dismissed the Orbit Menu so this full map could show.
        /// The next M (or the map's ×) puts that same menu back and shrinks the map
        /// to the corner. Cleared if the ship leaves the moon first — undock must
        /// not pop the store on the following key press.
        /// </summary>
        bool _orbitMenuHiddenForMap;

        /// <summary>
        /// Set only for the collapse that is handing the screen back to the Orbit Menu.
        /// Every other collapse (death picker, comms dock) clears
        /// <see cref="_orbitMenuHiddenForMap"/> so a later M does not reopen a menu
        /// the player already left.
        /// </summary>
        bool _keepOrbitMenuSwap;

        /// <summary>
        /// True only while that handoff collapse restores HUD canvas groups.
        /// <c>Destroy</c> waits until end of frame; the Orbit Menu suppressor would
        /// then reuse a group that is about to be deleted and the HUD would flash
        /// back on top of the menu. Immediate destroy avoids that.
        /// </summary>
        bool _destroyCanvasGroupsImmediately;

        /// <summary>
        /// Scene instance so death UI can force-expand the picker without a Find.
        /// Set in OnEnable; cleared in OnDisable.
        /// </summary>
        public static MinimapController Instance { get; private set; }

        /// <summary>
        /// True while the local player is dead, not eliminated, and choosing a respawn planet.
        /// Locks expanded mode (M / collapse button ignored) until they respawn or are out.
        /// </summary>
        bool _respawnSelectLocked;

        /// <summary>
        /// True while the hold-S comms matrix has reparented this map as a smaller
        /// full-map dock. Uses expanded projection without hiding the rest of the HUD.
        /// </summary>
        bool _commsDocked;

        Transform _commsDockRestoreParent;
        int _commsDockRestoreSibling;
        RectTransform _commsPingRt;
        static Sprite s_CommsBullseyeSprite;
        static readonly Color CommsPingColor = new Color(0.35f, 0.72f, 0.95f, 0.95f);
        const float CommsPingSize = 16f;
        const int MaxCommsMapLines = 24;
        static readonly Vector3[] s_CommsFrom = new Vector3[MaxCommsMapLines];
        static readonly Vector3[] s_CommsTo = new Vector3[MaxCommsMapLines];
        static readonly Color[] s_CommsColors = new Color[MaxCommsMapLines];
        static readonly int[] s_CommsRanks = new int[MaxCommsMapLines];
        static readonly bool[] s_CommsLinger = new bool[MaxCommsMapLines];
        static readonly Vector3[] s_CommsTargets = new Vector3[MaxCommsMapLines];
        static readonly Color[] s_CommsTargetColors = new Color[MaxCommsMapLines];
        static readonly bool[] s_CommsTargetLinger = new bool[MaxCommsMapLines];

        struct CommsMapLine
        {
            public Image Outline;
            public Image Core;
        }

        readonly List<CommsMapLine> _commsPathLines = new List<CommsMapLine>(8);
        readonly List<Image> _commsTargetIcons = new List<Image>(8);

        /// <summary>Unscaled time of the last respawn RPC so a double-click cannot spam the server.</summary>
        float _lastRespawnRequestTime = -10f;
        private Vector2 originalAnchoredPosition;
        private Vector2 originalSizeDelta;
        private Vector2 originalAnchorMin;
        private Vector2 originalAnchorMax;
        /// <summary>
        /// Level-1 collapsed world radius (after <see cref="collapsedZoomOutMultiplier"/>).
        /// Expand/collapse restore this base; ship-level zoom multiplies it each blip pass.
        /// </summary>
        private float originalMinimapRadius;

        /// <summary>
        /// Designer <see cref="minimapRadius"/> × collapsed multiplier at level 1.
        /// Never stores the ship-level-scaled value — that would double-scale on collapse.
        /// </summary>
        private float _baseCollapsedMinimapRadius;

        /// <summary>
        /// Designer <see cref="maxPlanetDistance"/> at level 1; scales with the same zoom factor
        /// so edge-marker falloff stays relative to the visible circle.
        /// </summary>
        private float _baseMaxPlanetDistance;

        /// <summary>
        /// Cached gameplay camera follow — supplies <see cref="CameraFollowEcs.CurrentHeightZoomFactor"/>.
        /// Null until found; missing camera falls back to <see cref="CameraFollowSettings"/> math from the player anchor level.
        /// </summary>
        private CameraFollowEcs _cameraFollow;

        /// <summary>
        /// Last good local ship level for zoom when the camera is missing and the player anchor has no level yet.
        /// </summary>
        private int _lastKnownShipLevelForZoom = 1;

        /// <summary>When expanded, other UI roots are faded via CanvasGroup; we restore previous values on collapse.</summary>
        private struct NonMinimapUiRestoreState
        {
            public CanvasGroup Group;
            public bool AddedByMinimap;
            public float Alpha;
            public bool Interactable;
            public bool BlocksRaycasts;
        }

        private readonly List<NonMinimapUiRestoreState> _nonMinimapUiRestore = new List<NonMinimapUiRestoreState>(24);

        [Header("Entity Prefabs")]
        [SerializeField] private GameObject playerBlipPrefab;
        [SerializeField] private GameObject shipBlipPrefab;
        [SerializeField] private GameObject planetBlipPrefab;
        [SerializeField] private GameObject homePlanetBlipPrefab;
        [SerializeField] private GameObject asteroidBlipPrefab;

        [Header("Team Colors")]
        [SerializeField] private Color teamAColor = new Color(1f, 0.3f, 0.3f);
        [SerializeField] private Color teamBColor = new Color(0.3f, 0.5f, 1f);
        [SerializeField] private Color teamCColor = new Color(0.2f, 0.7f, 0.28f);
        [SerializeField] private Color teamDColor = new Color(0.95f, 0.55f, 0.12f);
        [SerializeField] private Color teamEColor = new Color(0.65f, 0.25f, 0.85f);
        [SerializeField] private Color planetColor = new Color(0.6f, 0.6f, 0.6f);
        [SerializeField] private Color homePlanetColor = new Color(1f, 0.9f, 0.2f);
        [SerializeField] private Color asteroidColor = new Color(0.8f, 0.8f, 0.8f); // Light grey for better visibility
        [SerializeField] private Color moonColor = new Color(0.55f, 0.88f, 1f); // Neutral gem-moon tint when planet is uncaptured

        private MinimapBlipAnchor playerAnchor;
        private Transform playerTransform;
        /// <summary>Last play session whose center we accepted. A new join must not keep the exited hull.</summary>
        int _playSessionGeneration = -1;
        /// <summary>
        /// Blip passes that must not turn a vanished asteroid into a faded diamond.
        /// A new match destroys every rock at once. Treating that like a mining kill
        /// left the previous map's asteroids on the minimap until a browser refresh.
        /// Two passes cover the session-change frame and the frame after anchors are destroyed.
        /// </summary>
        int _suppressDeadAsteroidGhostFrames;
        private Dictionary<Transform, RectTransform> blips = new Dictionary<Transform, RectTransform>();
        private Dictionary<Transform, Image> blipImages = new Dictionary<Transform, Image>();
        private Dictionary<Transform, BlipType> blipTypes = new Dictionary<Transform, BlipType>();

        // --- Top-of-team role dots on ship Cross blips (anchor stats only — no ECS walks) ---
        /// <summary>Child root under each ship blip for 0–3 small role circles.</summary>
        readonly Dictionary<Transform, RectTransform> _shipRoleDotRoots = new Dictionary<Transform, RectTransform>();
        /// <summary>Last role mask per ship (bit0 killer, bit1 miner, bit2 transporter).</summary>
        readonly Dictionary<Transform, byte> _shipRoleDotMask = new Dictionary<Transform, byte>();
        /// <summary>
        /// Scratch list for <see cref="ShipTopOfTeamRoles.Recompute"/> — filled from
        /// <see cref="cachedShips"/> each blip pass (no ECS gathers).
        /// </summary>
        readonly List<ShipTopOfTeamRoles.Candidate> _topRoleCandidates = new List<ShipTopOfTeamRoles.Candidate>(32);
        /// <summary>Shared white circle sprite, tinted blue / red / yellow per role.</summary>
        static Sprite _shipRoleDotSprite;
        // [TITAN-ORBIT] Role colors: blue = killer, red = gems (miner), yellow = transports.
        static readonly Color RoleDotKiller = new Color(0.35f, 0.55f, 1f, 0.95f);
        static readonly Color RoleDotMiner = new Color(1f, 0.28f, 0.28f, 0.95f);
        static readonly Color RoleDotTransporter = new Color(1f, 0.88f, 0.25f, 0.95f);
        /// <summary>Mint dot for the player whose gifted gems were used most.</summary>
        static readonly Color RoleDotQuartermaster = TeamCommanderRules.QuartermasterMint;
        /// <summary>
        /// Troop Cap purple on the hairline under ship icons — same hue as the nameplate
        /// troop bar and the Troop Cap ability, so a full transport does not read as energy yellow.
        /// </summary>
        static readonly Color MegaTroopFill = MegaTroopFillColor();
        /// <summary>Quiet slot behind the troop hairline so an empty ship still shows the meter.</summary>
        static readonly Color ShipTroopBarTrack = new Color(0.10f, 0.12f, 0.16f, 0.92f);
        /// <summary>Pixel height of the troop hairline. Kept far thinner than the X or triangle.</summary>
        const float ShipTroopBarHeightPx = 1.5f;
        /// <summary>Gap between the bottom of the icon rect and the troop hairline.</summary>
        const float ShipTroopBarGapPx = 1f;
        /// <summary>Side inset so the hairline sits slightly inside the icon width.</summary>
        const float ShipTroopBarSideInsetPx = 1f;
        /// <summary>Child Image on each ship icon; <c>fillAmount</c> tracks people aboard.</summary>
        readonly Dictionary<Transform, Image> _shipTroopFillImages = new Dictionary<Transform, Image>();
        /// <summary>
        /// Pixel size of a troop sphere that is loading or unloading. Smaller than the
        /// ship X (<see cref="ShipBlipSizePx"/>) so a hop reads as cargo, not a hull.
        /// </summary>
        const float TroopHopDotSizePx = 4f;
        /// <summary>Reused sample buffer. Filled each blip pass; never allocated per sphere.</summary>
        readonly List<PeopleTransportVfxDriver.MinimapTroopSample> _troopHopSamples =
            new List<PeopleTransportVfxDriver.MinimapTroopSample>(64);
        /// <summary>Sequences already drawn from a world mesh, so the position packet does not add a twin.</summary>
        readonly HashSet<uint> _troopHopSeen = new HashSet<uint>(64);
        /// <summary>Pooled dot rects. Index matches <see cref="_troopHopDotImages"/>.</summary>
        readonly List<RectTransform> _troopHopDots = new List<RectTransform>(32);
        /// <summary>Pooled dot images. Color is written only when the team byte changes.</summary>
        readonly List<Image> _troopHopDotImages = new List<Image>(32);
        /// <summary>Last team painted on each pooled dot. 255 means "never tinted".</summary>
        readonly List<byte> _troopHopDotTeams = new List<byte>(32);
        /// <summary>X on the regular-ship blip. Team tint; troops live on the hairline under it.</summary>
        readonly Dictionary<Transform, Image> _shipCrossImages = new Dictionary<Transform, Image>();
        /// <summary>
        /// Ship anchors whose mark stays off for this blip pass. A dead hull used to skip
        /// the draw loop and leave its X (or MEGA triangle) sitting on the radar until respawn,
        /// because <see cref="UpdateBlipPositions"/> turns every in-range blip back on.
        /// </summary>
        readonly HashSet<Transform> _deadShipBlips = new HashSet<Transform>();
        /// <summary>Shared solid MEGA triangle (white; Image.color tints team).</summary>
        Sprite _megaTriangleSpriteCache;
        /// <summary>Shared X on the regular-ship blip (white; Image.color tints team).</summary>
        Sprite _shipSquareCrossSpriteCache;
        /// <summary>One diamond for every asteroid blip. A texture per rock OOMs WebGL when the map is expanded.</summary>
        Sprite _asteroidBlipSpriteCache;
        /// <summary>Circular fill/ring textures stay this size. The RectTransform scales them. A full-screen Color[] per expand toggle does not return on WebGL.</summary>
        const int MaxCircularSpriteTex = 256;
        const string MegaTriangleSpriteName = "MegaTriangleSolid_v1";
        const string ShipSquareCrossSpriteName = "ShipSquareCross_v4";

        /// <summary>
        /// Troop Cap color at minimap opacity. Kept beside the role-dot yellow so a
        /// transporter medal and the troop meter are not the same hue.
        /// </summary>
        static Color MegaTroopFillColor()
        {
            Color c = ShipStatPalette.GetVitalBarColor(3);
            c.a = 0.98f;
            return c;
        }

        // Edge markers for planets outside visible area
        private Dictionary<Transform, RectTransform> edgeMarkers = new Dictionary<Transform, RectTransform>();
        /// <summary>
        /// Planets whose center is outside the radar circle but whose moon-orbit ring still
        /// crosses it. <see cref="UpdateBlipPositions"/> keeps these blips alive so the arc
        /// can draw under the circular mask. Cleared and rebuilt each blip tick.
        /// </summary>
        readonly HashSet<Transform> _orbitRingCrossesRadar = new HashSet<Transform>();
        private Dictionary<Transform, Image> edgeMarkerImages = new Dictionary<Transform, Image>();
        private Dictionary<Transform, bool> edgeMarkerIsHomePlanet = new Dictionary<Transform, bool>();

        /// <summary>
        /// Crown per planet disc or rim arrow, keyed by that icon. Only standing capitals ever get one,
        /// so this holds a handful of entries.
        /// </summary>
        readonly Dictionary<Transform, Image> _capitalCrowns = new Dictionary<Transform, Image>();

        /// <summary>Red alarm ring per planet disc, keyed by that disc. Made the first time it is attacked.</summary>
        readonly Dictionary<Transform, Image> _attackRings = new Dictionary<Transform, Image>();

        /// <summary>Gold ring on the planet our commander picked, one per disc, built on first use.</summary>
        readonly Dictionary<Transform, Image> _goalRings = new Dictionary<Transform, Image>();

        /// <summary>Order number on each gold ring, so the map and the order list point at each other.</summary>
        readonly Dictionary<Transform, TMPro.TextMeshProUGUI> _goalNumbers =
            new Dictionary<Transform, TMPro.TextMeshProUGUI>();

        /// <summary>Order numbers as text, made once. A team never has more than four orders.</summary>
        static readonly string[] s_orderNumbers = { string.Empty, "1", "2", "3", "4" };

        /// <summary>Alarm red, the same colour as the attack banner's rail.</summary>
        static readonly Color AttackFlashColor = new Color(0.95f, 0.30f, 0.20f, 1f);

        /// <summary>
        /// First color of each warning beat. Almost white, because no team wears white,
        /// so the flash shows on every faction's planet and rim arrow.
        /// </summary>
        static readonly Color AttackFlashHotColor = new Color(1f, 0.96f, 0.86f, 1f);

        private float lastEntityCacheRefreshTime = -999f;
        /// <summary>
        /// Next Unity frame we may <see cref="RefreshEntityCache"/> while the local ship
        /// is missing. Profiler: forced cache every Update before spawn was ~22 ms.
        /// </summary>
        int _nextNoShipCacheFrame;

        /// <summary>Last <c>Time.frameCount</c> we regenerated circular sprites (size-change hitch).</summary>
        int _lastCircularSpriteRebuildFrame = -999;
        // Refresh minimap entity cache less frequently to avoid repeated FindObjectsByType spikes (seen growing to 8–15 ms in logs).
        private const float EntityCacheRefreshInterval = 6f;
        /// <summary>
        /// Last <see cref="MinimapEcsEntitySync.AsteroidListGeneration"/> copied into
        /// <see cref="cachedAsteroids"/>. A respawn bumps that generation; the diamond
        /// list is not waiting on the 6 second full cache refresh anymore.
        /// </summary>
        int _copiedAsteroidListGeneration = -1;
        private MinimapBlipAnchor[] cachedShips = System.Array.Empty<MinimapBlipAnchor>();
        private MinimapBlipAnchor[] cachedPlanets = System.Array.Empty<MinimapBlipAnchor>();
        private MinimapBlipAnchor[] cachedHomePlanets = System.Array.Empty<MinimapBlipAnchor>();
        private MinimapBlipAnchor[] cachedAsteroids = System.Array.Empty<MinimapBlipAnchor>();
        private MinimapBlipAnchor[] cachedGemMoons = System.Array.Empty<MinimapBlipAnchor>();
        private int skippedNullShips = 0;
        private int skippedNullPlanets = 0;
        private int skippedNullHomePlanets = 0;
        private int skippedNullAsteroids = 0;
        private const int MaxAsteroidBlips = 80;

        /// <summary>Planet / home blips created per join-warmup tick (TMP + orbit ring).</summary>
        const int JoinWarmupPlanetBlipsPerTick = 3;

        /// <summary>Gem-moon discs created per join-warmup tick.</summary>
        const int JoinWarmupMoonBlipsPerTick = 4;

        /// <summary>Asteroid discs created per join-warmup tick. They share one sprite, so each is cheap.</summary>
        const int JoinWarmupAsteroidBlipsPerTick = 32;

        /// <summary>
        /// Opacity during the join rehearsal. High enough that Unity really draws the radar,
        /// far too faint to see behind the loading screen.
        /// </summary>
        const float JoinRehearsalAlpha = 0.02f;

        /// <summary>True while the hidden radar is being drawn at <see cref="JoinRehearsalAlpha"/>.</summary>
        bool _joinRehearsing;

        /// <summary>True after every home world had its rehearsal frame this session.</summary>
        bool _joinRehearsalDone;

        /// <summary>Index into <see cref="cachedHomePlanets"/> of the next home to rehearse.</summary>
        int _joinRehearsalStep;

        /// <summary>
        /// Last <see cref="MinimapEcsEntitySync.ShipListGeneration"/> we copied lists for.
        /// </summary>
        int _copiedShipListGeneration;

        private readonly List<Transform> blipsToRemove = new List<Transform>();
        private readonly List<Transform> edgeMarkersToRemoveList = new List<Transform>();

        /// <summary>
        /// Destroyed asteroids despawn (transform gone); we keep a faded blip at the last
        /// known position until a new asteroid spawns there (then a full-color blip again).
        /// A new match clears these — the next map does not respawn rocks on the old sites.
        /// </summary>
        private const float DeadAsteroidBlipAlpha = 0.2f;
        /// <summary>Toroidal distance under which a dim ghost is cleared because a live asteroid respawned at that site.</summary>
        private const float DeadAsteroidGhostClearMatchRadius = 2f;
        private readonly HashSet<int> lastFrameAsteroidInstanceIds = new HashSet<int>();
        private readonly HashSet<int> currentAsteroidInstanceIds = new HashSet<int>();
        private readonly Dictionary<int, Vector3> asteroidLastWorldPosByInstanceId = new Dictionary<int, Vector3>();
        private readonly Dictionary<int, float> asteroidBlipPixelSizeByInstanceId = new Dictionary<int, float>();

        /// <summary>Avoids per-frame planet blip relayout from floating-point jitter in computed pixel size.</summary>
        private struct PlanetBlipLayoutState
        {
            public float QuantizedSize;
            /// <summary>Quantized world→minimap scale used for orbit ring radius (position scale).</summary>
            public float QuantizedWorldToMinimapScale;
            public int Population;
            public int Level;
            /// <summary>Bitmask of slots with active turrets (filled vs ring dots).</summary>
            public byte DefenseTurretBuiltMask;
            public Color32 Color;
        }

        private readonly Dictionary<Transform, PlanetBlipLayoutState> planetBlipLayoutState = new Dictionary<Transform, PlanetBlipLayoutState>();

        private struct DeadAsteroidGhost
        {
            public Vector3 worldPos;
            public RectTransform rt;
        }

        private readonly List<DeadAsteroidGhost> deadAsteroidGhosts = new List<DeadAsteroidGhost>();

        private enum BlipType
        {
            Circle,      // Planets, Gems
            Capsule,     // (legacy sprite shape)
            Triangle,    // (legacy directional blip)
            Cross,       // Legacy solid X — regular ships rebuild into ShipSquare
            ShipSquare,       // Regular ship — team-colored X; troop meter is the hairline under it
            ShipSquareCross,  // X sprite stamped on the regular-ship blip
            MegaTriangle,     // MEGA — solid team-colored triangle; troop meter is the hairline under it
            Irregular,   // Asteroids
            Bullseye,    // Legacy sprite id — comms Here ping uses CreateBullseyeSprite
            Ring,        // Thin annulus — planet moon-orbit path on the minimap
            PlanetDiscOutline // Planet rim — hollow disc so troop fill can rise inside
        }

        /// <summary>
        /// Shortest XZ delta on the Pac-Man map so blips wrap around the player instead of
        /// drawing a long Euclidean line across the full map.
        /// </summary>
        private static void GetToroidalDelta(Vector3 from, Vector3 to, out float dx, out float dz)
        {
            // --- Periodic shortest-path delta (matches ToroidalMap / ToroidalMapEcs) ---
            // Missing map size → Euclidean delta (caller should prefer skipping when unset).
            dx = to.x - from.x;
            dz = to.z - from.z;
            if (!ToroidalMap.TryGetMapSize(out float mapW, out float mapH))
                return;
            dx -= mapW * Mathf.Round(dx / mapW);
            dz -= mapH * Mathf.Round(dz / mapH);
        }

        /// <summary>Half-diagonal of the toroidal map — circle radius that fits every world point around the player.</summary>
        private float GetFullMapToroidalRadius()
        {
            float w = ToroidalMap.GetMapWidth();
            float h = ToroidalMap.GetMapHeight();
            if (w > 1f && h > 1f)
            {
                float hw = w * 0.5f;
                float hh = h * 0.5f;
                return Mathf.Sqrt(hw * hw + hh * hh);
            }

            return fullMapRadius > 0f ? fullMapRadius : 212f;
        }

        private float GetMaxCachedEntityToroidalDistance(Vector3 playerPos)
        {
            float maxDist = 0f;
            AccumulateMaxToroidalDistance(playerPos, cachedShips, ref maxDist);
            AccumulateMaxToroidalDistance(playerPos, cachedPlanets, ref maxDist);
            AccumulateMaxToroidalDistance(playerPos, cachedHomePlanets, ref maxDist);
            AccumulateMaxToroidalDistance(playerPos, cachedAsteroids, ref maxDist);
            AccumulateMaxToroidalDistance(playerPos, cachedGemMoons, ref maxDist);
            return maxDist;
        }

        static void AccumulateMaxToroidalDistance(Vector3 playerPos, MinimapBlipAnchor[] entities, ref float maxDist)
        {
            if (entities == null)
                return;

            for (int i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                if (entity == null)
                    continue;

                GetToroidalDelta(playerPos, entity.transform.position, out float dx, out float dz);
                float dist = Mathf.Sqrt(dx * dx + dz * dz);
                if (dist > maxDist)
                    maxDist = dist;
            }
        }

        /// <summary>
        /// World-space radius for expanded minimap: fit the full toroidal map (half-diagonal)
        /// zoomed to the rolled map size. Does not inflate from blip display positions — those can
        /// sit many tiles away and made the map look tiny when size was wrong or unbounded.
        /// </summary>
        private float GetExpandedWorldRadius(Vector3 playerPos)
        {
            _ = playerPos;
            // --- Full map fit: half-diagonal of W×H period cell ---
            float radius = GetFullMapToroidalRadius();
            return Mathf.Max(1f, radius * expandedMapFitPadding);
        }

        private void OnValidate()
        {
            if (!Application.isPlaying || !isExpanded)
                return;
            minimapRadius = GetExpandedWorldRadius(PlayerPosition);
        }

        /// <summary>
        /// World-radius multiplier matching gameplay camera zoom-out from ship level.
        /// Level 1 → 1; higher levels track <see cref="CameraFollowEcs.CurrentHeightZoomFactor"/>
        /// (smoothed height / heightAtLevel1). Falls back to the same formula from the player blip level
        /// when the follow camera is not in the scene yet.
        /// </summary>
        /// <returns>Factor ≥ ~0.01 to multiply the level-1 collapsed radius.</returns>
        private float GetShipLevelZoomFactor()
        {
            // --- Prefer live camera height (includes SmoothDamp during level-up) ---
            if (_cameraFollow == null)
                _cameraFollow = FindFirstObjectByType<CameraFollowEcs>();

            if (_cameraFollow != null)
                return _cameraFollow.CurrentHeightZoomFactor;

            // --- Fallback: same curve as CameraFollowSettings without a camera instance ---
            // [HYBRID] playerAnchor.ShipLevel is filled by MinimapEcsEntitySync — no new ECS gathers.
            int level = 1;
            if (playerAnchor != null && playerAnchor.ShipLevel > 0)
                level = playerAnchor.ShipLevel;
            _lastKnownShipLevelForZoom = Mathf.Max(1, level);

            // Code defaults match CameraFollowSettings field defaults (25 + 3×(L−1)).
            float heightAtLevel1 = 25f;
            float heightPerLevel = 3f;
            float height = heightAtLevel1 + heightPerLevel * Mathf.Max(0, _lastKnownShipLevelForZoom - 1);
            return Mathf.Max(0.01f, height / heightAtLevel1);
        }

        /// <summary>
        /// Applies ship-level proportional zoom to the collapsed minimap.
        /// Sets <see cref="minimapRadius"/> and <see cref="maxPlanetDistance"/> from level-1 bases × zoom factor.
        /// No-op while expanded (full-map fit owns radius) or when scaling is disabled.
        /// </summary>
        private void ApplyCollapsedShipLevelZoom()
        {
            // --- Expanded mode shows the whole torus — do not ship-level scale that radius ---
            if (IsFullMapView || !scaleCollapsedRadiusWithShipLevel)
                return;

            // Bases are captured in Start after collapsedZoomOutMultiplier; guard if Start has not run yet.
            float baseRadius = _baseCollapsedMinimapRadius > 0.01f
                ? _baseCollapsedMinimapRadius
                : Mathf.Max(0.01f, minimapRadius);
            float baseMaxDist = _baseMaxPlanetDistance > 0.01f
                ? _baseMaxPlanetDistance
                : Mathf.Max(baseRadius, maxPlanetDistance);

            float factor = GetShipLevelZoomFactor();
            minimapRadius = baseRadius * factor;
            maxPlanetDistance = baseMaxDist * factor;
        }

        // Exposed read‑only helpers so other systems (like Shapes panels) can match minimap math.
        public float MinimapRadius => minimapRadius;
        public float DisplaySize => displaySize;

        /// <summary>True while the minimap is expanded to (near) full-map view.</summary>
        public bool IsExpanded => isExpanded;

        /// <summary>True while comms has this map docked as a smaller full-map ping pad.</summary>
        public bool IsCommsDocked => _commsDocked;

        /// <summary>
        /// True when this client needs every ship's position: expanded map, death respawn picker,
        /// or the comms dock. The corner radar does not.
        /// </summary>
        public bool WantsAllShipPositions => isExpanded || _commsDocked || _respawnSelectLocked;

        /// <summary>Full-map projection (M-expand or comms dock).</summary>
        bool IsFullMapView => isExpanded || _commsDocked;

        /// <summary>
        /// Locks the map in expanded mode so the dead player can click a friendly planet.
        /// Idempotent — already-locked calls just keep it expanded.
        /// </summary>
        void EnterRespawnPlanetSelect()
        {
            _respawnSelectLocked = true;
            if (expandButton != null)
                expandButton.gameObject.SetActive(false);
            if (!isExpanded)
                SetExpanded(true);
        }

        /// <summary>
        /// Leaves death-picker mode, collapses the map, and restores planet blip look.
        /// [TITAN-ORBIT] The picker dims unowned worlds and pulses friendly ones; those
        /// Image tints must be cleared here. <see cref="UpdatePlanetBlip"/> caches the
        /// un-dimmed team color and can skip rewriting the fill after respawn.
        /// </summary>
        void ExitRespawnPlanetSelect()
        {
            _respawnSelectLocked = false;
            if (expandButton != null)
                expandButton.gameObject.SetActive(true);
            RestoreRespawnSelectBlipAppearance();
            if (isExpanded)
                SetExpanded(false);
        }

        /// <summary>
        /// Clears the friendly-planet pulse scale and the dim/pulse fill tint so live
        /// play does not keep looking like the death picker.
        /// Called from <see cref="ExitRespawnPlanetSelect"/> before the next blip pass.
        /// </summary>
        void RestoreRespawnSelectBlipAppearance()
        {
            foreach (var kv in blips)
            {
                RectTransform rt = kv.Value;
                if (rt == null)
                    continue;

                // Pulse used localScale; live radar always wants identity scale.
                rt.localScale = Vector3.one;

                // Layout cache still holds the real team color from before the picker tint.
                if (!planetBlipLayoutState.TryGetValue(kv.Key, out var layout))
                    continue;

                Image fill = FindPlanetFillImage(rt);
                if (fill != null)
                    fill.color = layout.Color;
                Image outline = FindPlanetOutlineImage(rt);
                if (outline != null)
                    outline.color = layout.Color;
            }
        }

        /// <summary>
        /// Programmatically expand or collapse the minimap (same as the M key / expand button).
        /// Used by <see cref="TitanOrbit.Game.InstructionReferenceCaptureSession"/> for a full-map plate.
        /// No-op when already in the requested state.
        /// </summary>
        /// <param name="expanded">True = full toroidal map overlay; false = collapsed corner circle.</param>
        public void SetExpanded(bool expanded)
        {
            // --- Idempotent toggle ---
            // [TITAN-ORBIT] Capture tools need a deterministic "show full map" without simulating keypresses.
            if (isExpanded == expanded)
                return;

            isExpanded = expanded;
            if (isExpanded)
                ExpandMinimap();
            else
                CollapseMinimap();
        }

        /// <summary>
        /// Reparents this map into the comms card as a smaller full-map view so the
        /// player can ping a world point. Does not hide gameplay HUD.
        /// </summary>
        public void AttachToCommsDock(RectTransform host, float size = 0f)
        {
            if (host == null || minimapRect == null || _commsDocked)
                return;

            if (isExpanded)
                SetExpanded(false);

            _commsDocked = true;
            _commsDockRestoreParent = minimapRect.parent;
            _commsDockRestoreSibling = minimapRect.GetSiblingIndex();

            // Caller size wins. Do not trust host.rect.width this frame — the dock
            // was just enabled and the laid-out rect is still the HUD circle.
            if (size < 8f)
                size = Mathf.Max(host.sizeDelta.x, host.rect.width);
            size = Mathf.Max(80f, size);

            minimapRect.SetParent(host, false);
            minimapRect.localScale = Vector3.one;
            minimapRect.anchorMin = new Vector2(0.5f, 0.5f);
            minimapRect.anchorMax = new Vector2(0.5f, 0.5f);
            minimapRect.pivot = new Vector2(0.5f, 0.5f);
            minimapRect.anchoredPosition = Vector2.zero;
            minimapRect.sizeDelta = new Vector2(size, size);

            displaySize = size;
            minimapRadius = GetExpandedWorldRadius(playerTransform != null ? playerTransform.position : Vector3.zero);

            SetupCircularBackground();
            SetupMask();
            SetupCircularBorder();
            if (expandButton != null)
                expandButton.gameObject.SetActive(false);

            foreach (var marker in edgeMarkers.Values)
            {
                if (marker != null)
                    marker.gameObject.SetActive(false);
            }
        }

        /// <summary>Returns the map to the HUD corner circle after comms closes.</summary>
        public void DetachFromCommsDock()
        {
            if (!_commsDocked || minimapRect == null)
                return;

            Transform hudParent = _commsDockRestoreParent;
            if (hudParent == null)
                hudParent = transform.parent;

            if (hudParent != null)
            {
                minimapRect.SetParent(hudParent, false);
                minimapRect.SetSiblingIndex(_commsDockRestoreSibling);
            }

            // Reparent can leave this GO inactive if the dock was SetActive(false) first.
            if (!gameObject.activeSelf)
                gameObject.SetActive(true);

            _commsDocked = false;
            _commsDockRestoreParent = null;
            if (expandButton != null)
                expandButton.gameObject.SetActive(true);

            HideCommsPingMarker();
            CollapseMinimap();
        }

        /// <summary>
        /// Cyan bullseye on the docked comms map at the pending Here ping.
        /// One Image, reused — hide when the ping is cleared or comms closes.
        /// </summary>
        void EnsureCommsPingMarker()
        {
            if (_commsPingRt != null || minimapContent == null)
                return;

            var go = new GameObject("CommsPing");
            go.transform.SetParent(minimapContent, false);
            var img = go.AddComponent<Image>();
            img.raycastTarget = false;
            img.sprite = GetCommsBullseyeSprite();
            img.color = CommsPingColor;

            _commsPingRt = go.GetComponent<RectTransform>();
            _commsPingRt.sizeDelta = new Vector2(CommsPingSize, CommsPingSize);
            _commsPingRt.anchorMin = new Vector2(0.5f, 0.5f);
            _commsPingRt.anchorMax = new Vector2(0.5f, 0.5f);
            _commsPingRt.pivot = new Vector2(0.5f, 0.5f);
            go.SetActive(false);
        }

        /// <summary>
        /// Places the compose-time Here bullseye on the docked map. Hidden while
        /// enemy-territory jam covers the dock so a leftover ping cannot peek
        /// through the veil.
        /// </summary>
        /// <param name="playerPos">Local hull world pose used as the map origin.</param>
        void UpdateCommsPingMarker(Vector3 playerPos)
        {
            // --- Jam / missing ping ---
            // [TITAN-ORBIT] The docked map click path is custom (not UGUI). Jam hides
            // this marker even if a Here was planted before the hull crossed the fill.
            if (!_commsDocked
                || ShipCommsRpcClient.IsLocalShipJammed()
                || !ShipCommsClientState.HasPendingWaypoint
                || minimapRadius < 0.01f)
            {
                HideCommsPingMarker();
                return;
            }

            EnsureCommsPingMarker();
            if (_commsPingRt == null)
                return;

            GetToroidalDelta(playerPos, ShipCommsClientState.PendingWaypoint, out float dx, out float dz);
            float normX = dx / minimapRadius;
            float normZ = dz / minimapRadius;
            _commsPingRt.anchoredPosition = new Vector2(
                normX * displaySize * 0.5f,
                normZ * displaySize * 0.5f);

            if (!_commsPingRt.gameObject.activeSelf)
            {
                _commsPingRt.gameObject.SetActive(true);
                _commsPingRt.SetAsLastSibling();
            }

            float pulse = 1f + 0.12f * Mathf.Sin(Time.unscaledTime * 8f);
            _commsPingRt.localScale = new Vector3(pulse, pulse, 1f);
        }

        void HideCommsPingMarker()
        {
            if (_commsPingRt != null && _commsPingRt.gameObject.activeSelf)
                _commsPingRt.gameObject.SetActive(false);
        }

        /// <summary>
        /// Projects live world comms lines and dest icons onto the map (HUD circle
        /// and comms dock). Uses shortest-path offsets so a wrap does not stretch
        /// across the disc. Commander linger copies the same thinner, quieter stroke
        /// as the world ghost. Dest bullseyes stay for the full message — including
        /// that linger — and clamp to the rim when the world point is off-radar.
        /// </summary>
        /// <param name="playerPos">Local ship world pose; map center.</param>
        void UpdateCommsPathLines(Vector3 playerPos)
        {
            if (minimapContent == null || displaySize < 8f || minimapRadius < 0.01f)
            {
                HideCommsPathLines();
                HideCommsTargetIcons();
                return;
            }

            // --- Lines ---
            // Travel pulse can write 0 this frame (the "off" gap). Dest icons
            // still update so the target does not blink with the stroke.
            int count = ShipCommsBubblePresenter.CopyLivePathSegments(
                s_CommsFrom, s_CommsTo, s_CommsColors, s_CommsRanks, MaxCommsMapLines, s_CommsLinger);
            if (count <= 0)
            {
                HideCommsPathLines();
            }
            else
            {
                float half = displaySize * 0.5f;
                float invR = 1f / minimapRadius;
                float inset = CommsMapDiscInset(half);
                for (int i = 0; i < count; i++)
                {
                    CommsMapLine line = EnsureCommsPathLine(i);
                    GetToroidalDelta(playerPos, s_CommsFrom[i], out float fx, out float fz);
                    GetToroidalDelta(s_CommsFrom[i], s_CommsTo[i], out float ox, out float oz);
                    Vector2 a = ClampToMinimapDisc(new Vector2(fx * invR * half, fz * invR * half), half, inset);
                    Vector2 b = ClampToMinimapDisc(new Vector2((fx + ox) * invR * half, (fz + oz) * invR * half), half, inset);
                    Vector2 delta = b - a;
                    float len = delta.magnitude;
                    if (len < 1.5f)
                    {
                        HideCommsMapLine(line);
                        continue;
                    }

                    ShipCommsCalloutGraphics.ResolveLineStrokeForRank(
                        s_CommsRanks[i], forMinimap: true,
                        out float corePx, out float outlinePx, out Color outlineColor);

                    Vector2 mid = (a + b) * 0.5f;
                    float angle = Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg;
                    Color core = s_CommsColors[i];
                    // World DrawIntent already wrote linger alpha onto the color. Live
                    // paths still get the usual near-solid map stroke.
                    if (s_CommsLinger[i])
                        ShipCommsCalloutGraphics.ApplyLingerStroke(ref corePx, ref outlinePx);
                    else
                        core.a = 0.92f;
                    if (outlinePx > corePx && line.Outline != null)
                        PlaceCommsMapStroke(line.Outline, mid, len, outlinePx, angle, outlineColor, asLast: false);
                    else if (line.Outline != null && line.Outline.gameObject.activeSelf)
                        line.Outline.gameObject.SetActive(false);
                    PlaceCommsMapStroke(line.Core, mid, len, corePx, angle, core, asLast: true);
                    if (line.Outline != null && line.Outline.gameObject.activeSelf && line.Core != null)
                        line.Outline.transform.SetSiblingIndex(line.Core.transform.GetSiblingIndex());
                }

                for (int i = count; i < _commsPathLines.Count; i++)
                    HideCommsMapLine(_commsPathLines[i]);
            }

            // --- Dest icons ---
            // [TITAN-ORBIT] Compose-time Here pings already have UpdateCommsPingMarker.
            // These icons cover every sentence dest (planet, You, rock, Here) after send.
            int targets = ShipCommsBubblePresenter.CopyLivePathTargets(
                s_CommsTargets, s_CommsTargetColors, s_CommsTargetLinger, MaxCommsMapLines);
            UpdateCommsTargetIcons(playerPos, targets);
        }

        /// <summary>
        /// Places pooled bullseyes on each live comms dest. Off-radar points pin to
        /// the rim so the target stays on this disc for the whole message.
        /// </summary>
        /// <param name="playerPos">Local ship world pose; map center.</param>
        /// <param name="count">How many dests <see cref="ShipCommsBubblePresenter.CopyLivePathTargets"/> wrote.</param>
        void UpdateCommsTargetIcons(Vector3 playerPos, int count)
        {
            if (count <= 0)
            {
                HideCommsTargetIcons();
                return;
            }

            float half = displaySize * 0.5f;
            float invR = 1f / minimapRadius;
            float inset = CommsMapDiscInset(half);
            for (int i = 0; i < count; i++)
            {
                Image img = EnsureCommsTargetIcon(i);
                if (img == null)
                    continue;

                GetToroidalDelta(playerPos, s_CommsTargets[i], out float dx, out float dz);
                Vector2 p = ClampToMinimapDisc(new Vector2(dx * invR * half, dz * invR * half), half, inset);
                RectTransform rt = img.rectTransform;
                rt.anchoredPosition = p;
                rt.sizeDelta = new Vector2(CommsPingSize, CommsPingSize);

                Color c = s_CommsTargetColors[i];
                if (s_CommsTargetLinger[i])
                    c.a = Mathf.Clamp(c.a, 0.2f, ShipCommsCalloutGraphics.PathLineLingerAlpha);
                else if (c.a < 0.35f)
                    c.a = 0.95f;
                img.color = c;

                // Live chips pulse; commander ghost stays still so it does not shout.
                float pulse = s_CommsTargetLinger[i]
                    ? 1f
                    : 1f + 0.12f * Mathf.Sin(Time.unscaledTime * 8f);
                rt.localScale = new Vector3(pulse, pulse, 1f);

                if (!img.gameObject.activeSelf)
                    img.gameObject.SetActive(true);
                rt.SetAsLastSibling();
            }

            for (int i = count; i < _commsTargetIcons.Count; i++)
            {
                Image extra = _commsTargetIcons[i];
                if (extra != null && extra.gameObject.activeSelf)
                    extra.gameObject.SetActive(false);
            }
        }

        /// <summary>
        /// Recycles a bullseye Image under <see cref="minimapContent"/>. Same sprite
        /// as the compose Here ping so click-marks and live dests read as one language.
        /// </summary>
        /// <param name="index">Slot in the dest list this frame.</param>
        Image EnsureCommsTargetIcon(int index)
        {
            while (_commsTargetIcons.Count <= index)
            {
                if (minimapContent == null)
                    return null;

                var go = new GameObject("CommsTarget");
                go.transform.SetParent(minimapContent, false);
                var img = go.AddComponent<Image>();
                img.raycastTarget = false;
                img.sprite = GetCommsBullseyeSprite();
                img.color = CommsPingColor;
                var rt = go.GetComponent<RectTransform>();
                rt.sizeDelta = new Vector2(CommsPingSize, CommsPingSize);
                rt.anchorMin = new Vector2(0.5f, 0.5f);
                rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.pivot = new Vector2(0.5f, 0.5f);
                go.SetActive(false);
                _commsTargetIcons.Add(img);
            }

            return _commsTargetIcons[index];
        }

        /// <summary>Hides every pooled dest icon. Called when no comms path is live.</summary>
        void HideCommsTargetIcons()
        {
            for (int i = 0; i < _commsTargetIcons.Count; i++)
            {
                Image img = _commsTargetIcons[i];
                if (img != null && img.gameObject.activeSelf)
                    img.gameObject.SetActive(false);
            }
        }

        /// <summary>
        /// How far inside the circular mask a dest icon must sit so the bullseye
        /// is not half-clipped. Full-map / expanded views still clamp — far dests
        /// stay on the rim instead of vanishing past the circle.
        /// </summary>
        /// <param name="half">Half the laid-out square in UI pixels.</param>
        static float CommsMapDiscInset(float half)
        {
            if (half < 8f)
                return 0.88f;
            float inset = 1f - (CommsPingSize * 0.55f / half);
            return Mathf.Clamp(inset, 0.82f, 0.96f);
        }

        /// <summary>
        /// Pins a map-space point to the radar disc. [TITAN-ORBIT] Compact radar
        /// only shows a local radius — a planet across the torus would otherwise
        /// leave the dest icon off the mask. Rim clamp keeps the target readable.
        /// </summary>
        /// <param name="p">Center-relative UI pixels.</param>
        /// <param name="half">Half the laid-out square in UI pixels.</param>
        /// <param name="inset">0–1 fraction of <paramref name="half"/> used as the rim.</param>
        static Vector2 ClampToMinimapDisc(Vector2 p, float half, float inset)
        {
            float max = half * inset;
            float magSq = p.sqrMagnitude;
            if (magSq <= max * max || magSq < 0.0001f)
                return p;
            return p * (max / Mathf.Sqrt(magSq));
        }

        CommsMapLine EnsureCommsPathLine(int index)
        {
            while (_commsPathLines.Count <= index)
            {
                _commsPathLines.Add(new CommsMapLine
                {
                    Outline = CreateCommsMapStroke("CommsPathOutline"),
                    Core = CreateCommsMapStroke("CommsPathLine"),
                });
            }

            return _commsPathLines[index];
        }

        Image CreateCommsMapStroke(string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(minimapContent, false);
            var img = go.AddComponent<Image>();
            img.raycastTarget = false;
            img.sprite = GetOrCreateWhiteUiSprite();
            img.type = Image.Type.Simple;
            img.color = Color.white;
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(8f, 2f);
            go.SetActive(false);
            return img;
        }

        static void PlaceCommsMapStroke(
            Image img, Vector2 mid, float length, float thickness, float angle, Color color, bool asLast)
        {
            if (img == null)
                return;
            RectTransform rt = img.rectTransform;
            rt.anchoredPosition = mid;
            rt.sizeDelta = new Vector2(length, Mathf.Max(1.6f, thickness));
            rt.localRotation = Quaternion.Euler(0f, 0f, angle);
            // Keep the caller's alpha (live ~0.92 / linger ~0.38). Forcing 1 made
            // commander ghosts as loud as the 4s stroke.
            if (color.a < 0.01f)
                color.a = 0.92f;
            img.color = color;
            if (!img.gameObject.activeSelf)
                img.gameObject.SetActive(true);
            if (asLast)
                rt.SetAsLastSibling();
        }

        static void HideCommsMapLine(CommsMapLine line)
        {
            if (line.Outline != null && line.Outline.gameObject.activeSelf)
                line.Outline.gameObject.SetActive(false);
            if (line.Core != null && line.Core.gameObject.activeSelf)
                line.Core.gameObject.SetActive(false);
        }

        void HideCommsPathLines()
        {
            for (int i = 0; i < _commsPathLines.Count; i++)
                HideCommsMapLine(_commsPathLines[i]);
        }

        /// <summary>
        /// Converts a center-relative minimap local point to a wrapped world XZ ping.
        /// </summary>
        public bool TryMinimapLocalToWorld(Vector2 centerRelativeLocal, out Vector3 world)
        {
            world = Vector3.zero;
            if (displaySize < 1f || minimapRadius < 0.01f)
                return false;

            Vector3 playerPos = PlayerPosition;
            float nx = centerRelativeLocal.x / (displaySize * 0.5f);
            float nz = centerRelativeLocal.y / (displaySize * 0.5f);
            float dx = nx * minimapRadius;
            float dz = nz * minimapRadius;
            world = new Vector3(playerPos.x + dx, playerPos.y, playerPos.z + dz);
            if (ToroidalMap.TryGetMapSize(out float mapW, out float mapH) && mapW > 1f && mapH > 1f)
            {
                world.x = WrapCanonical(world.x, mapW);
                world.z = WrapCanonical(world.z, mapH);
            }

            return true;
        }

        /// <summary>
        /// Pixel width of a square minimap. Stretch layouts report sizeDelta 0 —
        /// prefer the laid-out rect, then sizeDelta, then a usable floor.
        /// </summary>
        static float ResolveLaidOutSquareSize(RectTransform rt)
        {
            if (rt == null)
                return 80f;

            float laidOut = rt.rect.width;
            float delta = rt.sizeDelta.x;
            float best = Mathf.Max(laidOut, delta);
            if (best >= 8f)
                return best;

            return 80f;
        }

        /// <summary>Wraps one axis into <c>[-size/2, size/2)</c> — same rectangle as sim hulls.</summary>
        static float WrapCanonical(float value, float size)
        {
            float half = size * 0.5f;
            value += half;
            value -= size * Mathf.Floor(value / size);
            return value - half;
        }

        public Vector3 PlayerPosition => playerTransform != null ? playerTransform.position : Vector3.zero;

        public void GetToroidalDeltaForMinimap(Vector3 from, Vector3 to, out float dx, out float dz)
        {
            GetToroidalDelta(from, to, out dx, out dz);
        }

        private void RefreshEntityCache(bool force = false)
        {
            if (!Application.isPlaying) return;
            if (!force && Time.time - lastEntityCacheRefreshTime < EntityCacheRefreshInterval) return;

            var sync = MinimapEcsEntitySync.Instance;
            if (sync == null)
                return;

            cachedShips = ToArray(sync.Ships);
            cachedPlanets = ToArray(sync.Planets);
            cachedHomePlanets = ToArray(sync.HomePlanets);
            cachedAsteroids = ToArray(sync.Asteroids);
            cachedGemMoons = ToArray(sync.GemMoons);
            lastEntityCacheRefreshTime = Time.time;
        }

        static MinimapBlipAnchor[] ToArray(IReadOnlyList<MinimapBlipAnchor> list)
        {
            if (list == null || list.Count == 0)
                return System.Array.Empty<MinimapBlipAnchor>();
            var arr = new MinimapBlipAnchor[list.Count];
            for (int i = 0; i < list.Count; i++)
                arr[i] = list[i];
            return arr;
        }

        private void Start()
        {
            // --- Unity lifecycle ---
            if (MinimapEcsEntitySync.Instance == null)
                gameObject.AddComponent<MinimapEcsEntitySync>();

            minimapRect = GetComponent<RectTransform>();
            if (minimapRect != null)
            {
                // Update display size to match actual minimap size
                displaySize = minimapRect.sizeDelta.x; // Square, so x = y
            }

            if (collapsedZoomOutMultiplier > 0f && !Mathf.Approximately(collapsedZoomOutMultiplier, 1f))
                minimapRadius *= collapsedZoomOutMultiplier;

            // --- Level-1 bases for ship-level proportional zoom ---
            // [TITAN-ORBIT] collapsedZoomOutMultiplier is baked into the base once; each blip pass
            // multiplies by CameraFollowEcs.CurrentHeightZoomFactor so L2+ shows more world.
            _baseCollapsedMinimapRadius = minimapRadius;
            _baseMaxPlanetDistance = maxPlanetDistance;
            ApplyCollapsedShipLevelZoom();
            
            // Setup circular background
            SetupCircularBackground();
            
            // Setup circular border
            SetupCircularBorder();
            
            // Create content container if it doesn't exist
            if (minimapContent == null)
            {
                GameObject contentObj = new GameObject("MinimapContent");
                contentObj.transform.SetParent(minimapRect, false);
                minimapContent = contentObj.AddComponent<RectTransform>();
                minimapContent.anchorMin = Vector2.zero;
                minimapContent.anchorMax = Vector2.one;
                minimapContent.offsetMin = Vector2.zero;
                minimapContent.offsetMax = Vector2.zero;
            }
            
            // Setup mask for minimap content
            SetupMask();
            
            // Setup edge marker container (outside mask)
            SetupEdgeMarkerContainer();
            
            // Setup expand button
            SetupExpandButton();

            SetupMapSizeLabel();

            // Store original minimap position and size for collapse
            StoreOriginalMinimapState();

            // CanvasGroup: hide minimap visually until player has a team (don't SetActive(false) or Update would stop and we'd never show again)
            canvasGroup = GetComponent<CanvasGroup>();
            if (canvasGroup == null)
                canvasGroup = gameObject.AddComponent<CanvasGroup>();

            // Ensure the parent canvas has an ImmediateModeCanvas (TitanOrbitShapesCanvas) so Shapes panels render.
            var canvas = GetComponentInParent<Canvas>();
            if (canvas != null && canvas.GetComponent<ImmediateModeCanvas>() == null)
            {
                canvas.gameObject.AddComponent<TitanOrbit.UI.TitanOrbitShapesCanvas>();
            }

            // Territory triangles: UGUI MinimapConnectionsUI under minimapContent so the circular
            // Mask clips them. First sibling so later planet/ship blips draw on top of the fill.
            // Draws wrap copies for expanded full-map view (toroidal seams).
            Transform connectionsParent = minimapContent != null ? minimapContent : minimapRect;

            var connectionsUI = GetComponentInChildren<MinimapConnectionsUI>(true);
            if (connectionsUI == null)
            {
                GameObject panelObj = new GameObject("MinimapConnectionsUI");
                panelObj.transform.SetParent(connectionsParent, false);
                panelObj.transform.SetAsFirstSibling();
                var rt = panelObj.AddComponent<RectTransform>();
                rt.anchorMin = Vector2.zero;
                rt.anchorMax = Vector2.one;
                rt.offsetMin = Vector2.zero;
                rt.offsetMax = Vector2.zero;
                connectionsUI = panelObj.AddComponent<MinimapConnectionsUI>();
            }
            else
            {
                if (connectionsParent != null && connectionsUI.transform.parent != connectionsParent)
                    connectionsUI.transform.SetParent(connectionsParent, false);
                connectionsUI.transform.SetAsFirstSibling();
            }

            // Temporary wrap-test rectangle (cyan seams). Same parent so the circular Mask clips it.
            var seamUI = GetComponentInChildren<MinimapSeamDebugUI>(true);
            if (seamUI == null)
            {
                GameObject seamObj = new GameObject("MinimapSeamDebugUI");
                seamObj.transform.SetParent(connectionsParent, false);
                seamObj.transform.SetAsLastSibling();
                var seamRt = seamObj.AddComponent<RectTransform>();
                seamRt.anchorMin = Vector2.zero;
                seamRt.anchorMax = Vector2.one;
                seamRt.offsetMin = Vector2.zero;
                seamRt.offsetMax = Vector2.zero;
                seamUI = seamObj.AddComponent<MinimapSeamDebugUI>();
            }
            else
            {
                if (connectionsParent != null && seamUI.transform.parent != connectionsParent)
                    seamUI.transform.SetParent(connectionsParent, false);
                seamUI.transform.SetAsLastSibling();
            }

            ApplyMinimapDrawOrder();
        }

        /// <summary>
        /// Later siblings paint on top. Planets, lines, and asteroids stay under the rim
        /// ring. Off-screen planet arrows stay above the ring. Buttons and labels stay above both.
        /// </summary>
        void ApplyMinimapDrawOrder()
        {
            if (minimapContent != null)
                minimapContent.SetAsFirstSibling();

            Transform borderTransform = borderImage != null ? borderImage.transform : null;
            if (borderTransform != null)
            {
                int afterContent = minimapContent != null ? minimapContent.GetSiblingIndex() + 1 : 0;
                borderTransform.SetSiblingIndex(afterContent);
            }

            if (edgeMarkerContainer != null)
            {
                int afterRing = borderTransform != null
                    ? borderTransform.GetSiblingIndex() + 1
                    : (minimapContent != null ? minimapContent.GetSiblingIndex() + 1 : 0);
                edgeMarkerContainer.SetSiblingIndex(afterRing);
            }
        }
        
        
        private void StoreOriginalMinimapState()
        {
            if (minimapRect != null)
            {
                originalAnchoredPosition = minimapRect.anchoredPosition;
                originalSizeDelta = minimapRect.sizeDelta;
                originalAnchorMin = minimapRect.anchorMin;
                originalAnchorMax = minimapRect.anchorMax;
            }

            // Store level-1 base (not the live ship-level-scaled radius) so collapse never double-scales.
            originalMinimapRadius = _baseCollapsedMinimapRadius > 0.01f
                ? _baseCollapsedMinimapRadius
                : minimapRadius;
        }

        /// <summary>
        /// True when hidden join warmup created a blip for every known planet / home / moon /
        /// asteroid and the radar was drawn once around each home world.
        /// The caller (<see cref="MinimapJoinWarmup"/>) checks that the map itself is finished.
        /// </summary>
        public bool IsJoinLoadWarmupComplete =>
            _joinRehearsalDone && IsOnCurrentPlaySession() && AreJoinWarmupBlipsBuilt();

        /// <summary>True when every body we know about already has its blip.</summary>
        bool AreJoinWarmupBlipsBuilt()
        {
            CountJoinWarmupTargets(
                out int planetTargets, out int planetDone,
                out int moonTargets, out int moonDone,
                out int asteroidTargets, out int asteroidDone);
            return planetTargets > 0 &&
                   planetDone >= planetTargets &&
                   moonDone >= moonTargets &&
                   asteroidDone >= asteroidTargets;
        }

        /// <summary>
        /// True once this minimap and its entity sync both dropped the previous match.
        /// Until then, existing blips belong to a map that is already gone.
        /// </summary>
        bool IsOnCurrentPlaySession()
        {
            var sync = MinimapEcsEntitySync.Instance;
            return sync != null && sync.IsOnCurrentPlaySession &&
                   _playSessionGeneration == ClientTeamFlowState.PlaySessionGeneration;
        }

        /// <summary>Blip counts for the one Console line written when warmup finishes.</summary>
        public string DescribeJoinLoadWarmup()
        {
            CountJoinWarmupTargets(
                out _, out int planets, out _, out int moons, out _, out int asteroids);
            return planets + " planets, " + moons + " moons, " + asteroids + " asteroids";
        }

        /// <summary>0–1 construction progress for the loading bar.</summary>
        public float GetJoinLoadWarmupProgress()
        {
            CountJoinWarmupTargets(
                out int planetTargets, out int planetDone,
                out int moonTargets, out int moonDone,
                out int asteroidTargets, out int asteroidDone);
            int total = planetTargets + moonTargets + asteroidTargets;
            if (total <= 0)
                return 0f;
            int done = planetDone + moonDone + asteroidDone;
            return Mathf.Clamp01((float)done / total);
        }

        /// <summary>Honest in-bar counts while blips Instantiates under the loading overlay.</summary>
        public string GetJoinLoadWarmupStatusLabel()
        {
            CountJoinWarmupTargets(
                out int planetTargets, out int planetDone,
                out int moonTargets, out int moonDone,
                out int asteroidTargets, out int asteroidDone);
            if (planetDone < planetTargets)
                return "Preparing minimap  planets " + planetDone + " / " + planetTargets;
            if (moonDone < moonTargets)
                return "Preparing minimap  moons " + moonDone + " / " + moonTargets;
            if (asteroidDone < asteroidTargets)
                return "Preparing minimap  asteroids " + asteroidDone + " / " + asteroidTargets;
            return "Preparing minimap";
        }

        /// <summary>
        /// Join-load step: wake inactive HUD parents, upsert map-body anchors, then
        /// Instantiates a budgeted batch of blips. Once the map is finished and every blip
        /// exists, rehearses the first visible frame. The player sees none of it.
        /// </summary>
        public void TickJoinLoadWarmup()
        {
            // --- Wake HUD so Start() / canvas exist (parent is inactive until spawn) ---
            EnsureHierarchyActiveForJoinWarmup();
            if (MinimapEcsEntitySync.Instance == null)
                gameObject.AddComponent<MinimapEcsEntitySync>();

            MinimapEcsEntitySync.Instance?.TickJoinLoadWarmup();
            RefreshEntityCache(true);

            if (minimapContent == null || displaySize < 1f)
                return;

            float radius = Mathf.Max(minimapRadius, 1f);
            float worldToMinimapScale = displaySize * 0.5f / radius;
            int created = 0;

            created += CreateMissingPlanetBlips(cachedPlanets, false, worldToMinimapScale, JoinWarmupPlanetBlipsPerTick);
            if (created >= JoinWarmupPlanetBlipsPerTick)
                return;

            created += CreateMissingPlanetBlips(
                cachedHomePlanets, true, worldToMinimapScale, JoinWarmupPlanetBlipsPerTick - created);
            if (created >= JoinWarmupPlanetBlipsPerTick)
                return;

            created += CreateMissingMoonBlips(worldToMinimapScale, JoinWarmupMoonBlipsPerTick);
            if (created >= JoinWarmupMoonBlipsPerTick)
                return;

            created += CreateMissingAsteroidBlips(worldToMinimapScale, JoinWarmupAsteroidBlipsPerTick);
            if (created > 0)
                return;

            // --- Everything exists: draw it once while nobody can see it ---
            if (!_joinRehearsalDone && EcsGameBridge.IsMapFullyBuilt() &&
                IsOnCurrentPlaySession() && AreJoinWarmupBlipsBuilt())
                TickJoinRehearsal(worldToMinimapScale);
        }

        /// <summary>
        /// Draws the radar around one home world per frame, almost fully transparent, behind
        /// the loading screen.
        /// <para>
        /// [UNITY] Building UI objects is only half of the cost. The first <b>visible</b> frame
        /// also enables every blip in range, lays out the planet numbers, builds the canvas
        /// mesh, and compiles the disc shader. A canvas at alpha 0 is skipped by the renderer,
        /// so that all landed on the first frame of play.
        /// </para>
        /// <para>
        /// [TITAN-ORBIT] The team is not picked yet, so we visit every home world. That covers
        /// each possible start and creates the off-screen planet arrows for all of them.
        /// </para>
        /// </summary>
        /// <param name="worldToMinimapScale">Minimap pixels per world unit.</param>
        void TickJoinRehearsal(float worldToMinimapScale)
        {
            // --- Last home was drawn in the previous frame: finish ---
            if (_joinRehearsalStep >= cachedHomePlanets.Length)
            {
                CancelJoinRehearsal();
                _joinRehearsalDone = true;
                return;
            }

            // --- First step: stamp the ship icons, which need a ship to be created otherwise ---
            if (_joinRehearsalStep == 0)
            {
                GetShipSquareCrossSprite();
                GetMegaTriangleSprite();
                GetOrCreateShipRoleDotSprite();
            }

            // --- Same body passes as UpdateBlips, centered on this home instead of a ship ---
            MinimapBlipAnchor home = cachedHomePlanets[_joinRehearsalStep];
            _joinRehearsalStep++;
            if (home == null)
                return;

            Vector3 center = home.transform.position;
            _orbitRingCrossesRadar.Clear();
            foreach (var planet in cachedPlanets)
            {
                if (planet != null)
                    UpdateCachedPlanetBlip(planet, center, worldToMinimapScale, isHome: false, planetColor);
            }

            foreach (var other in cachedHomePlanets)
            {
                if (other != null)
                    UpdateCachedPlanetBlip(other, center, worldToMinimapScale, isHome: true, homePlanetColor);
            }

            UpdateGemMoonBlips(center, worldToMinimapScale);
            UpdateBlipPositions(center, worldToMinimapScale);

            _joinRehearsing = true;
            SetMinimapVisible(false);
        }

        /// <summary>Ends the faint rehearsal draw and hides the radar completely.</summary>
        public void CancelJoinRehearsal()
        {
            _joinRehearsing = false;
            SetMinimapVisible(false);
        }

        /// <summary>
        /// Wakes the HUD object so Start() / canvas exist while it is normally inactive
        /// until spawn. Only the GameObject named HUD is faded — never
        /// <see cref="Transform.root"/> (that is the shared UI canvas; fading it hid
        /// the loading screen and Join Team).
        /// </summary>
        void EnsureHierarchyActiveForJoinWarmup()
        {
            // --- Find HUD ancestor; do not climb to the shared canvas ---
            Transform t = transform;
            Transform hudRoot = null;
            while (t != null)
            {
                if (t.gameObject.name == "HUD")
                {
                    hudRoot = t;
                    break;
                }

                t = t.parent;
            }

            if (hudRoot != null)
            {
                if (!hudRoot.gameObject.activeSelf)
                    hudRoot.gameObject.SetActive(true);
                HideOnlyHudChrome(hudRoot);
            }

            if (!gameObject.activeSelf)
                gameObject.SetActive(true);

            SetMinimapVisible(false);
        }

        /// <summary>
        /// Alpha-zeros the HUD object only. Skips if this object also hosts loading / team
        /// panels (wrong wiring) so Join Team cannot disappear.
        /// </summary>
        static void HideOnlyHudChrome(Transform hudRoot)
        {
            if (hudRoot == null)
                return;
            if (hudRoot.GetComponentInChildren<LoadingScreenControllerNce>(true) != null)
                return;
            if (hudRoot.Find("TeamSelectionPanel") != null ||
                hudRoot.Find("LobbyPanel") != null ||
                hudRoot.Find("MainMenuPanel") != null)
                return;

            var group = hudRoot.GetComponent<CanvasGroup>();
            if (group == null)
                group = hudRoot.gameObject.AddComponent<CanvasGroup>();
            group.alpha = 0f;
            group.interactable = false;
            group.blocksRaycasts = false;
        }

        /// <summary>How many map-body blips we still need vs how many already exist.</summary>
        void CountJoinWarmupTargets(
            out int planetTargets, out int planetDone,
            out int moonTargets, out int moonDone,
            out int asteroidTargets, out int asteroidDone)
        {
            planetTargets = CountLiveAnchors(cachedPlanets) + CountLiveAnchors(cachedHomePlanets);
            planetDone = CountExistingBlips(cachedPlanets) + CountExistingBlips(cachedHomePlanets);
            moonTargets = CountLiveAnchors(cachedGemMoons);
            moonDone = CountExistingBlips(cachedGemMoons);

            // --- Every rock, not the first 80 ---
            // [TITAN-ORBIT] MaxAsteroidBlips only limits one blip pass during play, so all of
            // them were created anyway: 80 at a time, every 8 frames, right after spawning.
            asteroidTargets = 0;
            asteroidDone = 0;
            for (int i = 0; i < cachedAsteroids.Length; i++)
            {
                MinimapBlipAnchor rock = cachedAsteroids[i];
                if (rock == null || rock.IsDestroyed)
                    continue;
                asteroidTargets++;
                if (blips.ContainsKey(rock.transform))
                    asteroidDone++;
            }
        }

        static int CountLiveAnchors(MinimapBlipAnchor[] anchors)
        {
            if (anchors == null)
                return 0;
            int n = 0;
            for (int i = 0; i < anchors.Length; i++)
            {
                if (anchors[i] != null)
                    n++;
            }

            return n;
        }

        int CountExistingBlips(MinimapBlipAnchor[] anchors)
        {
            if (anchors == null)
                return 0;
            int n = 0;
            for (int i = 0; i < anchors.Length; i++)
            {
                MinimapBlipAnchor a = anchors[i];
                if (a == null)
                    continue;
                if (blips.ContainsKey(a.transform))
                    n++;
            }

            return n;
        }

        /// <summary>Creates up to <paramref name="budget"/> missing planet / home discs.</summary>
        int CreateMissingPlanetBlips(
            MinimapBlipAnchor[] anchors,
            bool isHome,
            float worldToMinimapScale,
            int budget)
        {
            if (anchors == null || budget <= 0)
                return 0;

            int created = 0;
            for (int i = 0; i < anchors.Length && created < budget; i++)
            {
                MinimapBlipAnchor p = anchors[i];
                if (p == null || blips.ContainsKey(p.transform))
                    continue;

                Color color = p.Team == TeamId.None
                    ? (isHome ? homePlanetColor : planetColor)
                    : GetTeamColor(p.Team);
                float actualSize = (p.transform.localScale.x + p.transform.localScale.y + p.transform.localScale.z) / 3f;
                if (actualSize < 0.1f)
                    actualSize = p.BodySize;
                float blipSize = actualSize * worldToMinimapScale * sizeScaleFactor;
                EnsureBlip(p.transform, () => CreatePlanetBlip(p, color, blipSize, worldToMinimapScale));
                created++;
            }

            return created;
        }

        /// <summary>Creates up to <paramref name="budget"/> missing gem-moon discs.</summary>
        int CreateMissingMoonBlips(float worldToMinimapScale, int budget)
        {
            if (cachedGemMoons == null || budget <= 0)
                return 0;

            int created = 0;
            for (int i = 0; i < cachedGemMoons.Length && created < budget; i++)
            {
                MinimapBlipAnchor moon = cachedGemMoons[i];
                if (moon == null || blips.ContainsKey(moon.transform))
                    continue;

                Color moonBlipColor = moon.Team == TeamId.None ? moonColor : GetTeamColor(moon.Team);
                float moonBlipSize = GetGemMoonBlipSize(moon, worldToMinimapScale);
                EnsureBlip(moon.transform, () => CreateBlip(moonBlipColor, moonBlipSize, BlipType.Circle));
                created++;
            }

            return created;
        }

        /// <summary>Creates up to <paramref name="budget"/> missing asteroid discs.</summary>
        /// <returns>How many were created. Zero means every live rock already has one.</returns>
        int CreateMissingAsteroidBlips(float worldToMinimapScale, int budget)
        {
            if (cachedAsteroids == null || budget <= 0)
                return 0;

            int created = 0;
            for (int i = 0; i < cachedAsteroids.Length && created < budget; i++)
            {
                MinimapBlipAnchor a = cachedAsteroids[i];
                if (a == null || a.IsDestroyed || blips.ContainsKey(a.transform))
                    continue;

                float physicalSize = (a.transform.localScale.x + a.transform.localScale.y + a.transform.localScale.z) / 3f;
                float asteroidBlipSize = physicalSize * worldToMinimapScale * sizeScaleFactor * asteroidBlipScaleFactor;
                EnsureBlip(a.transform, () => CreateBlip(asteroidColor, asteroidBlipSize, BlipType.Irregular));
                created++;
            }

            return created;
        }

        /// <summary>Show or hide minimap using CanvasGroup so Update() keeps running and we can show again after team is chosen.</summary>
        private void SetMinimapVisible(bool visible)
        {
            if (canvasGroup == null)
            {
                canvasGroup = GetComponent<CanvasGroup>();
                if (canvasGroup == null)
                    canvasGroup = gameObject.AddComponent<CanvasGroup>();
            }
            // Update hides the minimap every frame while there is no ship, so the rehearsal's
            // faint alpha has to be applied here or it would be overwritten before drawing.
            float hiddenAlpha = _joinRehearsing ? JoinRehearsalAlpha : 0f;
            canvasGroup.alpha = visible ? 1f : hiddenAlpha;
            canvasGroup.interactable = visible;
            canvasGroup.blocksRaycasts = visible;

            if (!visible)
            {
                HUDController.SetMinimapExpandedObscuresHud(false);
                RestoreNonMinimapUi();
            }
            else if (isExpanded)
            {
                HUDController.SetMinimapExpandedObscuresHud(true);
                ApplyHideNonMinimapUi();
            }
        }
        
        private void SetupMapSizeLabel()
        {
            if (mapSizeLabel == null)
            {
                Transform existing = minimapRect != null ? minimapRect.Find("MapSizeLabel") : null;
                if (existing != null)
                    mapSizeLabel = existing.GetComponent<TextMeshProUGUI>();
            }

            if (mapSizeLabel == null)
            {
                GameObject go = new GameObject("MapSizeLabel");
                go.transform.SetParent(minimapRect, false);
                RectTransform rt = go.AddComponent<RectTransform>();
                rt.anchorMin = new Vector2(0f, 0f);
                rt.anchorMax = new Vector2(0f, 0f);
                rt.pivot = new Vector2(0f, 0f);
                rt.anchoredPosition = new Vector2(10f, 10f);
                rt.sizeDelta = new Vector2(220f, 26f);

                mapSizeLabel = go.AddComponent<TextMeshProUGUI>();
                mapSizeLabel.alignment = TextAlignmentOptions.BottomLeft;
                mapSizeLabel.color = new Color(0.88f, 0.9f, 0.95f, 0.92f);
                mapSizeLabel.raycastTarget = false;
                mapSizeLabel.enableWordWrapping = false;
                mapSizeLabel.overflowMode = TextOverflowModes.Overflow;
                mapSizeLabel.fontSize = 12;
            }

            _lastMapSizeLabelW = float.NaN;
            _lastMapSizeLabelH = float.NaN;
            RefreshMapSizeLabelText(force: true);
        }

        private void RefreshMapSizeLabelText(bool force = false)
        {
            if (mapSizeLabel == null) return;

            float w = ToroidalMap.GetMapWidth();
            float h = ToroidalMap.GetMapHeight();
            if (!force && w == _lastMapSizeLabelW && h == _lastMapSizeLabelH) return;

            _lastMapSizeLabelW = w;
            _lastMapSizeLabelH = h;

            if (w <= 1f || h <= 1f)
                mapSizeLabel.text = "";
            else
                mapSizeLabel.text = $"{Mathf.RoundToInt(w)} \u00d7 {Mathf.RoundToInt(h)}";
        }

        private static Sprite GetOrCreateWhiteUiSprite()
        {
            if (_whiteUiSprite != null)
                return _whiteUiSprite;
            var texture = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            texture.SetPixel(0, 0, Color.white);
            texture.Apply();
            _whiteUiSprite = Sprite.Create(texture, new Rect(0, 0, 1, 1), new Vector2(0.5f, 0.5f), 100f);
            _whiteUiSprite.name = "MinimapExpandButtonWhite";
            return _whiteUiSprite;
        }

        private void SetupExpandButton()
        {
            // Top-left of the radar disc. Same control becomes the × when the map is expanded.
            // [TITAN-ORBIT] Dark void glass + ice rail, same cockpit chrome as the STATS toggle.
            // A light gray plate read as a website chip sitting on the radar.
            GameObject buttonObj = new GameObject("ExpandButton");
            buttonObj.transform.SetParent(minimapRect, false);
            
            RectTransform buttonRect = buttonObj.AddComponent<RectTransform>();
            buttonRect.anchorMin = new Vector2(0, 1);
            buttonRect.anchorMax = new Vector2(0, 1);
            buttonRect.pivot = new Vector2(0, 1);
            buttonRect.anchoredPosition = new Vector2(8, -8);
            // Touch play needs a larger tap target than the desktop [M] chip.
            bool touchPlay = TitanOrbitTouchPlay.IsActive;
            buttonRect.sizeDelta = touchPlay ? new Vector2(72f, 36f) : new Vector2(52f, 22f);
            
            Image buttonImage = buttonObj.AddComponent<Image>();
            buttonImage.sprite = GetOrCreateWhiteUiSprite();
            buttonImage.type = Image.Type.Simple;
            buttonImage.raycastTarget = true;

            Color ice = new Color(0.35f, 0.72f, 0.95f, 0.95f);
            Color glass = new Color(0.04f, 0.06f, 0.09f, 0.92f);
            Color fill = Color.Lerp(glass, ice, 0.16f);
            fill.a = glass.a;
            buttonImage.color = fill;

            var outline = buttonObj.AddComponent<Outline>();
            Color outlineCol = ice;
            outlineCol.a = 0.85f;
            outline.effectColor = outlineCol;
            outline.effectDistance = new Vector2(1f, -1f);

            // Thin ice rail along the top edge — the only bright colour on the chip.
            GameObject accentGo = new GameObject("Accent");
            accentGo.transform.SetParent(buttonObj.transform, false);
            RectTransform accentRt = accentGo.AddComponent<RectTransform>();
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.offsetMin = new Vector2(3f, -3f);
            accentRt.offsetMax = new Vector2(-3f, -1f);
            Image accentImg = accentGo.AddComponent<Image>();
            accentImg.sprite = GetOrCreateWhiteUiSprite();
            accentImg.color = ice;
            accentImg.raycastTarget = false;
            
            expandButton = buttonObj.AddComponent<Button>();
            expandButton.targetGraphic = buttonImage;
            expandButton.onClick.AddListener(ToggleExpand);

            // ColorTint multiplies the glass. Keep the block near white so hover
            // only lifts the ice, and disabled state cannot wash the chip gray.
            var colors = expandButton.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = new Color(1.35f, 1.45f, 1.6f, 1f);
            colors.pressedColor = new Color(0.72f, 0.8f, 0.9f, 1f);
            colors.selectedColor = Color.white;
            colors.disabledColor = new Color(0.7f, 0.75f, 0.82f, 1f);
            colors.colorMultiplier = 1f;
            colors.fadeDuration = 0.08f;
            expandButton.colors = colors;

            GameObject labelGo = new GameObject("Label");
            labelGo.transform.SetParent(buttonObj.transform, false);
            RectTransform labelRt = labelGo.AddComponent<RectTransform>();
            labelRt.anchorMin = Vector2.zero;
            labelRt.anchorMax = Vector2.one;
            labelRt.offsetMin = new Vector2(2f, 1f);
            labelRt.offsetMax = new Vector2(-2f, -1f);

            expandButtonLabel = labelGo.AddComponent<TextMeshProUGUI>();
            expandButtonLabel.text = TitanOrbitTouchPlay.IsActive ? "MAP" : "[M]ap";
            expandButtonLabel.alignment = TextAlignmentOptions.Center;
            expandButtonLabel.fontStyle = FontStyles.Bold;
            expandButtonLabel.fontSize = TitanOrbitTouchPlay.IsActive ? 16f : 11f;
            expandButtonLabel.characterSpacing = 0.6f;
            expandButtonLabel.color = new Color(0.88f, 0.92f, 0.98f, 1f);
            expandButtonLabel.raycastTarget = false;
            expandButtonLabel.enableWordWrapping = false;
            expandButtonLabel.overflowMode = TextOverflowModes.Overflow;
            if (TMP_Settings.defaultFontAsset != null)
                expandButtonLabel.font = TMP_Settings.defaultFontAsset;
        }
        
        private void ToggleExpand()
        {
            // Death picker stays full-map so every friendly world is clickable.
            // Comms dock owns the rect; M must not fight that reparent.
            if (_respawnSelectLocked || _commsDocked)
                return;

            OrbitStationUI orbit = OrbitStationUI.Instance;

            // --- Orbit Menu ↔ full map ---
            // While the moon Orbit Menu is up, OrbitMenuHudSuppressor zeros every
            // gameplay canvas, including this map. M used to expand underneath that
            // veil, so the map never appeared. M now swaps the two overlays: the
            // menu hides and the full map shows; the next M puts the same menu back.
            // The × chip on the expanded map uses this same method, so it returns
            // to the menu too.
            if (orbit != null && orbit.IsMoonDockMenuOpen)
            {
                ShowMapInsteadOfOrbitMenu(orbit);
                return;
            }

            if (_orbitMenuHiddenForMap && isExpanded)
            {
                ShowOrbitMenuInsteadOfMap(orbit);
                return;
            }

            isExpanded = !isExpanded;

            if (isExpanded)
                ExpandMinimap();
            else
                CollapseMinimap();
        }

        /// <summary>
        /// M while the Orbit Menu is open: close that overlay, restore the HUD
        /// canvases it had faded, then expand this map to the full torus.
        /// The ship stays docked. The next M calls <see cref="ShowOrbitMenuInsteadOfMap"/>.
        /// </summary>
        /// <param name="orbit">Live moon-dock UI. Caller already checked the menu is open.</param>
        void ShowMapInsteadOfOrbitMenu(OrbitStationUI orbit)
        {
            // --- Dismiss first, then expand ---
            // Pause remembers SHIPS vs GEAR. ApplyNow restores canvas alphas in
            // this frame. Expanding before that restore snapshots alpha 0, and
            // the following LateUpdate paints the HUD back over the map.
            orbit.PauseMoonDockMenuForMap();
            OrbitMenuHudSuppressor.ApplyNow(destroyAddedGroupsImmediately: true);

            _orbitMenuHiddenForMap = true;
            if (!isExpanded)
            {
                SetExpanded(true);
                return;
            }

            // Already full-map (expanded, then the player docked). SetExpanded
            // would no-op. Re-hide the HUD only if that fade list is empty —
            // the dock suppressor may have restored corner panels to full alpha.
            if (_nonMinimapUiRestore.Count == 0)
                ApplyHideNonMinimapUi();
        }

        /// <summary>
        /// M while the full map is standing in for the Orbit Menu: shrink the map
        /// and open the same SHIPS / GEAR panel the player left.
        /// </summary>
        /// <param name="orbit">Live moon-dock UI, or null if the dock object is gone.</param>
        void ShowOrbitMenuInsteadOfMap(OrbitStationUI orbit)
        {
            // --- Collapse, then reopen ---
            // _keepOrbitMenuSwap stops CollapseMinimap from forgetting this swap.
            // Immediate destroy lets the suppressor add a fresh CanvasGroup after
            // the map releases the ones it added.
            _keepOrbitMenuSwap = true;
            _destroyCanvasGroupsImmediately = true;
            if (isExpanded)
                SetExpanded(false);
            _destroyCanvasGroupsImmediately = false;
            _keepOrbitMenuSwap = false;
            _orbitMenuHiddenForMap = false;

            if (orbit != null && orbit.TryResumeMoonDockMenuAfterMap())
                OrbitMenuHudSuppressor.ApplyNow(destroyAddedGroupsImmediately: false);
        }
        
        private void ExpandMinimap()
        {
            if (minimapRect == null) return;

            // Save level-1 base radius for collapse — not the live ship-level-scaled value.
            originalMinimapRadius = _baseCollapsedMinimapRadius > 0.01f
                ? _baseCollapsedMinimapRadius
                : minimapRadius;
            
            // Same minimap: only change zoom (visible radius) and circle size. Content and coordinate system unchanged.
            Canvas canvas = GetComponentInParent<Canvas>();
            if (canvas != null)
            {
                RectTransform canvasRect = canvas.GetComponent<RectTransform>();
                // Calculate size based on canvas dimensions
                // CanvasScaler uses reference resolution, so we use that for consistent sizing
                CanvasScaler scaler = canvas.GetComponent<CanvasScaler>();
                float screenWidth, screenHeight;
                
                if (scaler != null)
                {
                    // Use reference resolution from CanvasScaler
                    screenWidth = scaler.referenceResolution.x;
                    screenHeight = scaler.referenceResolution.y;
                }
                else
                {
                    // Fallback to actual canvas size or screen size
                    screenWidth = canvasRect.sizeDelta.x > 0 ? canvasRect.sizeDelta.x : Screen.width;
                    screenHeight = canvasRect.sizeDelta.y > 0 ? canvasRect.sizeDelta.y : Screen.height;
                }
                
                // Use smaller dimension to ensure it fits on screen
                float minDimension = Mathf.Min(screenWidth, screenHeight);
                float calculatedExpandedSize = minDimension * expandedSizePercent;
                
                minimapRect.anchorMin = new Vector2(0.5f, 0.5f);
                minimapRect.anchorMax = new Vector2(0.5f, 0.5f);
                minimapRect.pivot = new Vector2(0.5f, 0.5f);
                minimapRect.anchoredPosition = Vector2.zero;
                minimapRect.sizeDelta = new Vector2(calculatedExpandedSize, calculatedExpandedSize);
                
                // Same minimap: larger circle (displaySize) and zoom to fit full map
                displaySize = calculatedExpandedSize;
                minimapRadius = GetExpandedWorldRadius(playerTransform != null ? playerTransform.position : Vector3.zero);
                
                // Update mask and background
                SetupCircularBackground();
                SetupMask();
                SetupCircularBorder();
                
                // Update button icon to collapse icon and reposition to top-middle
                if (expandButton != null)
                {
                    RectTransform buttonRect = expandButton.GetComponent<RectTransform>();
                    if (buttonRect != null)
                    {
                        buttonRect.anchorMin = new Vector2(0.5f, 1f);
                        buttonRect.anchorMax = new Vector2(0.5f, 1f);
                        buttonRect.pivot = new Vector2(0.5f, 1f);
                        buttonRect.anchoredPosition = new Vector2(0, -8);
                        buttonRect.sizeDelta = TitanOrbitTouchPlay.IsActive
                            ? new Vector2(48f, 36f)
                            : new Vector2(32f, 24f);
                    }

                    if (expandButtonLabel != null)
                    {
                        expandButtonLabel.text = "\u00d7";
                        expandButtonLabel.fontSize = TitanOrbitTouchPlay.IsActive ? 18f : 12f;
                    }
                }
                
                // Death-picker and comms Here clicks use Input System bounds in
                // HandleMinimapClicks, not these Images. The background still catches
                // empty-disc rays so the pointer does not fall through to the game view.
                Image minimapBg = GetComponent<Image>();
                if (minimapBg != null)
                {
                    minimapBg.raycastTarget = true;
                }

                // Content is the mask under the blips, so its raycast does not cover HoverHit.
                if (minimapContent != null)
                {
                    Image contentImg = minimapContent.GetComponent<Image>();
                    if (contentImg != null)
                    {
                        contentImg.raycastTarget = true;
                    }
                }

                // The border is the next sibling after MinimapContent, so it paints — and
                // raycasts — above every planet disc. Its rect fills the whole circle
                // (only the pixels are a ring). Leaving raycastTarget on swallows
                // MinimapPlanetHoverTip while the map is expanded. Collapsed already
                // leaves this off, which is why the name card only failed full-screen.
                if (borderImage != null)
                {
                    borderImage.raycastTarget = false;
                }
                
                // Hide edge markers when expanded (showing full map)
                foreach (var marker in edgeMarkers.Values)
                {
                    if (marker != null) marker.gameObject.SetActive(false);
                }

                transform.SetAsLastSibling();
            }

            HUDController.SetMinimapExpandedObscuresHud(true);
            ApplyHideNonMinimapUi();
        }

        /// <summary>
        /// Hide every UI branch that is a sibling of the minimap on the path up to the HUD canvas,
        /// plus other screen-space overlay canvases (rockets, brakes, turret enter, mobile steer).
        /// </summary>
        private void ApplyHideNonMinimapUi()
        {
            if (_nonMinimapUiRestore.Count > 0)
                return;

            Canvas minimapCanvas = GetComponentInParent<Canvas>();
            if (minimapCanvas != null)
            {
                Transform canvasT = minimapCanvas.transform;
                Transform t = transform;
                while (t != null && t != canvasT)
                {
                    Transform parent = t.parent;
                    if (parent == null)
                        break;

                    for (int i = 0; i < parent.childCount; i++)
                    {
                        Transform sibling = parent.GetChild(i);
                        if (sibling == t)
                            continue;
                        PushCanvasGroupHide(sibling.gameObject);
                    }

                    t = parent;
                }
            }

            HideOtherOverlayCanvases(minimapCanvas);
        }

        /// <summary>
        /// Fade gameplay overlay canvases that are not on the minimap's HUD canvas.
        /// Escape / death / match-end stay up so those flows are not buried under the map.
        /// </summary>
        private void HideOtherOverlayCanvases(Canvas minimapCanvas)
        {
            Canvas[] canvases = FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            for (int i = 0; i < canvases.Length; i++)
            {
                Canvas canvas = canvases[i];
                if (ShouldKeepCanvasWhenMinimapExpanded(canvas, minimapCanvas))
                    continue;

                PushCanvasGroupHide(canvas.gameObject);
            }
        }

        /// <summary>True when this canvas is the expanded map, a world-space plate, or a modal overlay we must not bury.</summary>
        private bool ShouldKeepCanvasWhenMinimapExpanded(Canvas canvas, Canvas minimapCanvas)
        {
            if (canvas == null)
                return true;
            if (canvas.renderMode == RenderMode.WorldSpace)
                return true;
            if (minimapCanvas != null &&
                (canvas == minimapCanvas || canvas.transform.IsChildOf(minimapCanvas.transform)))
                return true;
            if (canvas.transform.IsChildOf(transform) || canvas.GetComponentInParent<MinimapController>() != null)
                return true;
            if (canvas.GetComponentInParent<InGameEscapeMenuController>() != null)
                return true;
            if (canvas.GetComponentInParent<DeathScreenController>() != null)
                return true;
            if (canvas.GetComponentInParent<PlayerEliminatedScreenController>() != null)
                return true;
            if (canvas.GetComponentInParent<MatchEndScreenController>() != null)
                return true;
            return false;
        }

        private void PushCanvasGroupHide(GameObject root)
        {
            if (root == null)
                return;

            CanvasGroup cg = root.GetComponent<CanvasGroup>();
            bool added = cg == null;
            if (cg == null)
                cg = root.AddComponent<CanvasGroup>();

            _nonMinimapUiRestore.Add(new NonMinimapUiRestoreState
            {
                Group = cg,
                AddedByMinimap = added,
                Alpha = cg.alpha,
                Interactable = cg.interactable,
                BlocksRaycasts = cg.blocksRaycasts
            });

            cg.alpha = 0f;
            cg.interactable = false;
            cg.blocksRaycasts = false;
        }

        private void RestoreNonMinimapUi()
        {
            for (int i = 0; i < _nonMinimapUiRestore.Count; i++)
            {
                NonMinimapUiRestoreState s = _nonMinimapUiRestore[i];
                if (s.Group == null)
                    continue;

                s.Group.alpha = s.Alpha;
                s.Group.interactable = s.Interactable;
                s.Group.blocksRaycasts = s.BlocksRaycasts;
                if (!s.AddedByMinimap)
                    continue;

                // The Orbit Menu handoff adds a new group on this same object
                // before the frame ends. A deferred Destroy would delete that
                // new hide and the HUD would draw on top of the menu.
                if (_destroyCanvasGroupsImmediately)
                    DestroyImmediate(s.Group);
                else
                    Destroy(s.Group);
            }

            _nonMinimapUiRestore.Clear();
        }

        /// <summary>
        /// [UNITY] Component disabled (scene unload, HUD hide). Restore sibling HUD we faded
        /// while expanded, and drop the singleton if this instance owned it.
        /// </summary>
        private void OnDisable()
        {
            if (Instance == this)
            {
                Instance = null;
                ViewInterestTuning.ClientWantsAllShipPositions = false;
            }
            HUDController.SetMinimapExpandedObscuresHud(false);
            RestoreNonMinimapUi();
        }

        /// <summary>
        /// [UNITY] Component enabled. Latch the singleton so death / elimination UI can force
        /// the respawn picker, then restore expanded HUD fade if we were already full-map.
        /// </summary>
        private void OnEnable()
        {
            Instance = this;

            // Force role-dot rebuild next frame (size/color tweaks after script reload).
            _shipRoleDotMask.Clear();

            if (isExpanded)
            {
                HUDController.SetMinimapExpandedObscuresHud(true);
                ApplyHideNonMinimapUi();
            }
        }

        /// <summary>
        /// [UNITY] Component destroyed with the HUD. Drop the runtime disc materials so they
        /// are not left behind after the images that used them are gone.
        /// </summary>
        private void OnDestroy()
        {
            if (_filledDiscMaterial != null)
                Destroy(_filledDiscMaterial);
            if (_ringDiscMaterial != null)
                Destroy(_ringDiscMaterial);
            _filledDiscMaterial = null;
            _ringDiscMaterial = null;
        }
        
        private void CollapseMinimap()
        {
            if (minimapRect == null) return;

            // Death, comms, and a normal M collapse are not "return to the Orbit Menu".
            // Drop the swap flag so the next M only resizes the map.
            if (!_keepOrbitMenuSwap)
                _orbitMenuHiddenForMap = false;

            HUDController.SetMinimapExpandedObscuresHud(false);
            RestoreNonMinimapUi();
            
            // Same minimap: restore smaller circle and zoomed-in radius
            minimapRect.anchorMin = originalAnchorMin;
            minimapRect.anchorMax = originalAnchorMax;
            minimapRect.pivot = new Vector2(1, 0);
            minimapRect.anchoredPosition = originalAnchoredPosition;
            minimapRect.sizeDelta = originalSizeDelta;
            
            // Restore display size
            displaySize = originalSizeDelta.x;
            
            // Restore level-1 base, then re-apply ship-level zoom so collapse matches current camera height.
            minimapRadius = originalMinimapRadius > 0.01f
                ? originalMinimapRadius
                : _baseCollapsedMinimapRadius;
            if (_baseMaxPlanetDistance > 0.01f)
                maxPlanetDistance = _baseMaxPlanetDistance;
            ApplyCollapsedShipLevelZoom();
            
            // Update mask and background
            SetupCircularBackground();
            SetupMask();
            SetupCircularBorder();
            
            // Update button icon back to expand icon and reposition to top-left of minimap
            if (expandButton != null)
            {
                RectTransform buttonRect = expandButton.GetComponent<RectTransform>();
                if (buttonRect != null)
                {
                    buttonRect.anchorMin = new Vector2(0, 1);
                    buttonRect.anchorMax = new Vector2(0, 1);
                    buttonRect.pivot = new Vector2(0, 1);
                    buttonRect.anchoredPosition = new Vector2(8, -8);
                    buttonRect.sizeDelta = TitanOrbitTouchPlay.IsActive
                        ? new Vector2(72f, 36f)
                        : new Vector2(52f, 22f);
                }

                if (expandButtonLabel != null)
                {
                    expandButtonLabel.text = TitanOrbitTouchPlay.IsActive ? "MAP" : "[M]ap";
                    expandButtonLabel.fontSize = TitanOrbitTouchPlay.IsActive ? 16f : 11f;
                }
            }
            
            // Re-enable raycast blocking on minimap background when collapsed
            Image minimapBg = GetComponent<Image>();
            if (minimapBg != null)
            {
                minimapBg.raycastTarget = true; // Keep enabled so clicks are detected
            }
            
            // Disable raycast on content and border so clicks pass through to minimap background
            // This ensures the entire minimap area is clickable, not just empty spaces
            if (minimapContent != null)
            {
                Image contentImg = minimapContent.GetComponent<Image>();
                if (contentImg != null)
                {
                    contentImg.raycastTarget = false; // Disable so clicks pass through to parent
                }
            }
            
            if (borderImage != null)
            {
                borderImage.raycastTarget = false; // Disable so clicks pass through to parent minimap
            }
            
            // Show edge markers again when collapsed
            foreach (var marker in edgeMarkers.Values)
            {
                if (marker != null) marker.gameObject.SetActive(true);
            }
        }
        
        /// <summary>
        /// Replaces a circular minimap sprite and destroys the previous runtime sprite and its texture.
        /// Prefab sprites (anything not named MinimapBorder / MinimapBackground / MinimapMask) are left alone.
        /// WebGL does not GC <see cref="Texture2D"/> native memory when <see cref="Image.sprite"/> is overwritten.
        /// </summary>
        static void AssignOwnedCircularSprite(Image image, Sprite next)
        {
            if (image == null)
                return;

            Sprite prev = image.sprite;
            image.sprite = next;
            if (prev == null || prev == next || !IsOwnedCircularSprite(prev))
                return;

            Texture2D tex = prev.texture;
            Destroy(prev);
            if (tex != null)
                Destroy(tex);
        }

        static bool IsOwnedCircularSprite(Sprite sprite)
        {
            if (sprite == null)
                return false;
            string n = sprite.name;
            return n == "MinimapBorder" || n == "MinimapBackground" || n == "MinimapMask";
        }

        /// <summary>
        /// Drops the CPU pixel copy after <see cref="Sprite.Create"/>. FullRect and Tight meshes
        /// are already built, so the readable duplicate is only extra WASM heap.
        /// </summary>
        static void DropCpuTextureCopy(Texture2D texture)
        {
            if (texture != null)
                texture.Apply(false, true);
        }

        /// <summary>
        /// Finds <c>TitanOrbit/UI/MinimapDisc</c>. A miss is not cached, so a late import still works.
        /// </summary>
        /// <returns>The disc shader, or null if it is not in the build yet.</returns>
        static Shader GetMinimapDiscShader()
        {
            if (_minimapDiscShader == null)
                _minimapDiscShader = Shader.Find("TitanOrbit/UI/MinimapDisc");
            return _minimapDiscShader;
        }

        /// <summary>
        /// White full-rect sprite used as a UV canvas. The disc shader does not sample it for the shape.
        /// </summary>
        /// <returns>A shared sprite. Do not destroy it.</returns>
        static Sprite GetOrCreateDiscQuadSprite()
        {
            if (_discQuadSprite != null)
                return _discQuadSprite;

            // [UNITY] Built-in white texture. Other systems share it, so this sprite must not destroy the texture.
            Texture2D tex = Texture2D.whiteTexture;
            _discQuadSprite = Sprite.Create(
                tex,
                new Rect(0, 0, tex.width, tex.height),
                new Vector2(0.5f, 0.5f),
                100f,
                0,
                SpriteMeshType.FullRect);
            _discQuadSprite.name = "MinimapDiscQuad";
            return _discQuadSprite;
        }

        /// <summary>
        /// Draws an analytic circle (or ring) on a UI Image.
        /// Called whenever the minimap is created or resized. Reuses one material per slot.
        /// </summary>
        /// <param name="image">Background, border, or mask graphic.</param>
        /// <param name="innerUv">Hole radius as a fraction of the rect width. 0 is a filled disc.</param>
        /// <param name="outerUv">Outer half-alpha radius as a fraction of the rect width. 0.5 meets the rect edge.</param>
        /// <param name="material">Reused material for this slot. Created on the first success.</param>
        /// <returns>False when the shader is missing. The caller keeps the old texture circle.</returns>
        bool TryApplyMinimapDisc(Image image, float innerUv, float outerUv, ref Material material)
        {
            if (image == null)
                return false;

            // --- Shader ---
            Shader shader = GetMinimapDiscShader();
            if (shader == null)
            {
                if (!_loggedMissingMinimapDiscShader)
                {
                    _loggedMissingMinimapDiscShader = true;
                    Debug.LogWarning("Minimap disc shader missing (TitanOrbit/UI/MinimapDisc). Using the stretched circle texture.");
                }
                return false;
            }

            // --- Material radii ---
            // [UNITY] One material instance per slot. Image.color still tints each graphic on its own.
            if (material == null)
            {
                material = new Material(shader)
                {
                    name = "MinimapDisc",
                    hideFlags = HideFlags.HideAndDontSave
                };
            }

            material.SetFloat(DiscInnerRadiusId, innerUv);
            material.SetFloat(DiscOuterRadiusId, outerUv);

            // Full-rect quad so UV 0.5 is the center of the widget. The shader turns that into the circle.
            AssignOwnedCircularSprite(image, GetOrCreateDiscQuadSprite());
            image.useSpriteMesh = false;
            image.type = Image.Type.Simple;
            image.material = material;

            // [UNITY] A Mask clones this material for the stencil. Push the radii onto that copy,
            // or the blip clip would stay on the circle from the first time the mask was built.
            Material live = image.materialForRendering;
            if (live != null && live != material)
            {
                live.SetFloat(DiscInnerRadiusId, innerUv);
                live.SetFloat(DiscOuterRadiusId, outerUv);
            }

            // Radius changes are material floats. Dirty the graphic so the canvas
            // picks them up on the next draw instead of keeping a stale batch.
            image.SetMaterialDirty();
            return true;
        }

        /// <summary>
        /// Builds the dark rim on the Border child.
        /// The rect is a few pixels larger than the disc so the stroke can sit on top of the
        /// background edge and still have room for a soft fade. Runs from Start, expand, collapse, and resize.
        /// </summary>
        private void SetupCircularBorder()
        {
            // --- Find the rim graphic ---
            Transform borderTransform = transform.Find("Border");
            if (borderTransform == null)
                return;

            borderImage = borderTransform.GetComponent<Image>();
            if (borderImage == null)
                return;

            // --- Overhang ---
            // The corner HUD sits flush to the screen, so only a slim overhang fits there.
            // The centered full map has room for a wider stroke that fully covers the fill's rim.
            // Anchors stay stretched to the disc. sizeDelta adds `coverPx` on every side
            // so the soft outer fade is not cut off by the quad.
            float discSize = Mathf.Max(8f, displaySize);
            float pastPx = IsFullMapView ? RingPastBackgroundPx : 2f;
            float coverPx = IsFullMapView ? RingEdgeCoverPx : 4f;
            RectTransform borderRect = borderTransform.GetComponent<RectTransform>();
            if (borderRect != null)
            {
                borderRect.anchorMin = Vector2.zero;
                borderRect.anchorMax = Vector2.one;
                borderRect.pivot = new Vector2(0.5f, 0.5f);
                borderRect.anchoredPosition = Vector2.zero;
                borderRect.sizeDelta = new Vector2(coverPx * 2f, coverPx * 2f);
            }

            float borderSize = discSize + coverPx * 2f;
            // Outer half-alpha is past the background. Inner half-alpha is RingWidthPx inside it.
            // UV radius is "pixels from center / rect width".
            float outerPx = discSize * 0.5f + pastPx;
            float innerPx = Mathf.Max(0f, discSize * 0.5f - RingWidthPx);
            float outerUv = Mathf.Clamp(outerPx / borderSize, 0.02f, 0.5f);
            float innerUv = Mathf.Clamp(innerPx / borderSize, 0f, outerUv - 0.001f);

            // Same navy the old texture baked in. The shader reads Image.color.
            // Scene tint used to multiply the sprite and wash the stroke out, so do not leave it at 0.8.
            borderImage.color = new Color(0.15f, 0.15f, 0.24f, 0.92f);
            if (TryApplyMinimapDisc(borderImage, innerUv, outerUv, ref _ringDiscMaterial))
                return;

            // Shader not imported yet. Keep the previous texture ring so the map is not a white square.
            borderImage.material = null;
            borderImage.color = Color.white;
            borderImage.useSpriteMesh = false;
            borderImage.type = Image.Type.Simple;
            int textureSize = CircularSpriteTexSize(displaySize);
            int discTex = Mathf.Max(8, textureSize - Mathf.RoundToInt(coverPx) * 2);
            AssignOwnedCircularSprite(borderImage, CreateCircularBorderSprite(textureSize, discTex));
        }
        
        private Sprite CreateCircularBorderSprite(int textureSize, int discTex)
        {
            Texture2D texture = new Texture2D(textureSize, textureSize, TextureFormat.RGBA32, false);
            texture.filterMode = FilterMode.Bilinear;
            texture.wrapMode = TextureWrapMode.Clamp;
            
            Color[] pixels = new Color[textureSize * textureSize];
            float center = textureSize * 0.5f;
            float discRadius = discTex * 0.5f;
            float cover = (textureSize - discTex) * 0.5f;
            // Solid through the disc rim; the extra texels hang outside the background.
            float outerRadius = discRadius + cover;
            float innerRadius = discRadius - RingWidthPx;
            
            // Previous tint was about (0.15, 0.15, 0.24) at 76% opacity. Same dark color, less see-through.
            Color borderColor = new Color(0.15f, 0.15f, 0.24f, 0.92f);
            
            for (int y = 0; y < textureSize; y++)
            {
                for (int x = 0; x < textureSize; x++)
                {
                    float dx = (x + 0.5f) - center;
                    float dy = (y + 0.5f) - center;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    
                    if (dist <= outerRadius && dist >= innerRadius)
                        pixels[y * textureSize + x] = borderColor;
                    else
                        pixels[y * textureSize + x] = Color.clear;
                }
            }
            
            texture.SetPixels(pixels);
            texture.Apply();
            
            Sprite sprite = Sprite.Create(
                texture,
                new Rect(0, 0, textureSize, textureSize),
                new Vector2(0.5f, 0.5f),
                100f,
                0,
                SpriteMeshType.FullRect);
            sprite.name = "MinimapBorder";
            DropCpuTextureCopy(texture);
            return sprite;
        }
        
        /// <summary>
        /// Fills the minimap root with a smooth black disc.
        /// Collapsed alpha matches the team leaderboard (0.72). Expanded uses <see cref="expandedBackgroundAlpha"/>.
        /// The circle radius is the rect edge (UV 0.5). The rim rect is larger and paints over that edge.
        /// </summary>
        private void SetupCircularBackground()
        {
            Image bgImage = GetComponent<Image>();
            if (bgImage == null)
                bgImage = gameObject.AddComponent<Image>();

            float backgroundAlpha = isExpanded ? expandedBackgroundAlpha : 0.72f;
            // Black so the disc reads as void glass. Alpha lives here, not in a texture.
            bgImage.color = new Color(0f, 0f, 0f, backgroundAlpha);
            if (TryApplyMinimapDisc(bgImage, 0f, 0.5f, ref _filledDiscMaterial))
                return;

            bgImage.material = null;
            bgImage.type = Image.Type.Simple;
            // Fallback sprite already contains the alpha. White stops the Image tint from darkening it again.
            bgImage.color = Color.white;
            AssignOwnedCircularSprite(bgImage, CreateCircularBackgroundSprite(CircularSpriteTexSize(displaySize), backgroundAlpha));
        }
        
        private Sprite CreateCircularBackgroundSprite(int size, float alpha)
        {
            int textureSize = size;
            Texture2D texture = new Texture2D(textureSize, textureSize, TextureFormat.RGBA32, false);
            texture.filterMode = FilterMode.Bilinear;
            
            Color[] pixels = new Color[textureSize * textureSize];
            float centerX = textureSize / 2f;
            float centerY = textureSize / 2f;
            float radius = textureSize / 2f;
            
            // Create circular background with semi-transparent black
            Color bgColor = new Color(0, 0, 0, alpha);
            
            for (int y = 0; y < textureSize; y++)
            {
                for (int x = 0; x < textureSize; x++)
                {
                    float dx = x - centerX;
                    float dy = y - centerY;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    if (dist <= radius)
                    {
                        pixels[y * textureSize + x] = bgColor;
                    }
                    else
                    {
                        pixels[y * textureSize + x] = Color.clear;
                    }
                }
            }
            
            texture.SetPixels(pixels);
            texture.Apply();
            
            Sprite sprite = Sprite.Create(texture, new Rect(0, 0, textureSize, textureSize), new Vector2(0.5f, 0.5f), 100f);
            sprite.name = "MinimapBackground";
            DropCpuTextureCopy(texture);
            return sprite;
        }
        
        /// <summary>
        /// Clips blips to the same circle as the background.
        /// [UNITY] Mask writes a stencil from this Image's alpha. The disc shader discards
        /// pixels outside the circle, so the clip is screen-resolution instead of a stretched texture.
        /// The mask graphic itself stays hidden; only the stencil is used.
        /// </summary>
        private void SetupMask()
        {
            if (minimapContent == null)
                return;

            Mask mask = minimapContent.GetComponent<Mask>();
            if (mask == null)
                mask = minimapContent.gameObject.AddComponent<Mask>();
            mask.showMaskGraphic = false;

            Image maskImage = minimapContent.GetComponent<Image>();
            if (maskImage == null)
                maskImage = minimapContent.gameObject.AddComponent<Image>();

            // White so the shader's circle alpha is not multiplied down. The graphic is not shown.
            maskImage.color = Color.white;
            if (TryApplyMinimapDisc(maskImage, 0f, 0.5f, ref _filledDiscMaterial))
                return;

            maskImage.material = null;
            maskImage.type = Image.Type.Simple;
            AssignOwnedCircularSprite(maskImage, CreateCircularMaskSprite(CircularSpriteTexSize(displaySize)));
        }
        
        private void SetupEdgeMarkerContainer()
        {
            // Create a container for edge markers that's outside the mask
            GameObject edgeContainerObj = new GameObject("EdgeMarkers");
            edgeContainerObj.transform.SetParent(minimapRect, false);
            edgeMarkerContainer = edgeContainerObj.AddComponent<RectTransform>();
            edgeMarkerContainer.anchorMin = Vector2.zero;
            edgeMarkerContainer.anchorMax = Vector2.one;
            edgeMarkerContainer.offsetMin = Vector2.zero;
            edgeMarkerContainer.offsetMax = Vector2.zero;
        }
        
        /// <summary>Pixel size for the circle textures. The widget can be larger; the sprite stretches.</summary>
        static int CircularSpriteTexSize(float displayPixels)
        {
            int size = Mathf.RoundToInt(displayPixels);
            if (size < 8)
                size = 8;
            if (size > MaxCircularSpriteTex)
                size = MaxCircularSpriteTex;
            return size;
        }

        private Sprite CreateCircularMaskSprite(int size)
        {
            int textureSize = size;
            Texture2D texture = new Texture2D(textureSize, textureSize, TextureFormat.RGBA32, false);
            texture.filterMode = FilterMode.Bilinear;
            
            Color[] pixels = new Color[textureSize * textureSize];
            float centerX = textureSize / 2f;
            float centerY = textureSize / 2f;
            float radius = textureSize / 2f;
            
            for (int y = 0; y < textureSize; y++)
            {
                for (int x = 0; x < textureSize; x++)
                {
                    float dx = x - centerX;
                    float dy = y - centerY;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    if (dist <= radius)
                    {
                        pixels[y * textureSize + x] = Color.white;
                    }
                    else
                    {
                        pixels[y * textureSize + x] = Color.clear;
                    }
                }
            }
            
            texture.SetPixels(pixels);
            texture.Apply();
            
            Sprite sprite = Sprite.Create(texture, new Rect(0, 0, textureSize, textureSize), new Vector2(0.5f, 0.5f), 100f);
            sprite.name = "MinimapMask";
            DropCpuTextureCopy(texture);
            return sprite;
        }

        private void Update()
        {
            // [TITAN-ORBIT] The camera reporter lives in the Game assembly and cannot see this
            // component. One bool write tells the server whether to send all-ship positions.
            ViewInterestTuning.ClientWantsAllShipPositions = WantsAllShipPositions;

            // --- Per-frame refresh ---
            // Update display size if minimap size changed
            if (minimapRect != null)
            {
                float newSize = ResolveLaidOutSquareSize(minimapRect);
                if (newSize >= 8f &&
                    Mathf.Abs(newSize - displaySize) > 1f &&
                    Time.frameCount - _lastCircularSpriteRebuildFrame >= 30)
                {
                    displaySize = newSize;
                    // Refresh the rim radii for the new widget size. The circle itself is the shader,
                    // so this does not allocate a texture.
                    // [TITAN-ORBIT] HUD show after spawn used to change sizeDelta every frame and
                    // rebuild textures (Profiler ~22 ms). Cooldown keeps one rebuild per half-second.
                    _lastCircularSpriteRebuildFrame = Time.frameCount;
                    SetupCircularBackground();
                    SetupCircularBorder();
                    SetupMask();
                }
            }

            RefreshMapSizeLabelText();

            if (ClientTeamFlowState.PlaySessionGeneration != _playSessionGeneration)
            {
                // --- New match: drop the previous map's radar marks ---
                // [TITAN-ORBIT] Leave / join bumps this generation. The world visualizer
                // already destroys asteroid meshes. Faded "mined rock" diamonds are not
                // tied to those meshes, so they used to survive until a page refresh.
                _playSessionGeneration = ClientTeamFlowState.PlaySessionGeneration;
                playerAnchor = null;
                playerTransform = null;
                ClearMinimapForNewMatch();
                _suppressDeadAsteroidGhostFrames = 2;
            }

            // Clear stale reference if player ship was destroyed
            if (playerAnchor == null)
                playerTransform = null;

            // Always follow the sync's current local hull. A cached anchor from the ship
            // you exited stays valid until that ghost despawns, and used to pin the radar there.
            var sync = MinimapEcsEntitySync.Instance;
            if (sync != null && sync.TryGetLocalPlayer(out var resolvedLocal) && resolvedLocal != null)
            {
                playerAnchor = resolvedLocal;
                playerTransform = resolvedLocal.transform;
            }
            else if (sync != null)
            {
                // Sync already rebuilt this frame and has no local hull. Drop the exited ship.
                playerAnchor = null;
                playerTransform = null;
                SetMinimapVisible(false);
                return;
            }
            else if (playerAnchor == null || playerTransform == null)
            {
                // --- Cheap resolve first (no list copy) ---
                // [TITAN-ORBIT] Join warmup and the first spawn frames have no local ship.
                // RefreshEntityCache(true) copied every blip list every Update (~22 ms).
                playerAnchor = null;
                playerTransform = null;

                if (Time.frameCount >= _nextNoShipCacheFrame)
                {
                    _nextNoShipCacheFrame = Time.frameCount + 15;
                    RefreshEntityCache(true);
                    foreach (var ship in cachedShips)
                    {
                        if (ship == null || !ship.IsLocalPlayer)
                            continue;
                        playerAnchor = ship;
                        playerTransform = ship.transform;
                        break;
                    }
                }

                if (playerAnchor == null)
                {
                    SetMinimapVisible(false);
                    return;
                }
            }

            if (playerAnchor.AwaitingTeamSelection || playerAnchor.Team == TeamId.None)
            {
                SetMinimapVisible(false);
                return;
            }

            // --- Death: hide the radar for the 10s beat, then expand as the planet picker ---
            // [TITAN-ORBIT] The explosion and death plaque stay unobstructed until
            // DeathScreenController.CanPickRespawnPlanet (timer + keep/forfeit choice).
            // After that, lock expanded so they can click a friendly world.
            // Eliminated players never get the picker.
            bool localDead = HUDController.LocalPlayerDeathHidesHud || playerAnchor.IsDead;
            bool eliminated = EcsGameBridge.TryGetLocalShipState(out var localShip)
                && PlayerEliminatedScreenController.IsLocalPlayerEliminated(localShip);
            // Empty planet cache means "not ready" (gem Instantiates / join settle), not
            // "this team owns nothing." Treating that as no worlds closed the picker
            // mid-click and the next press landed on a hidden map.
            int knownPlanets = EcsGameBridge.GetCachedPlanetCount();
            bool ownsPlanet = knownPlanets <= 0 || EcsGameBridge.TeamOwnsAnyPlanet(playerAnchor.Team);
            bool canPickWorld = localDead
                && !eliminated
                && DeathScreenController.CanPickRespawnPlanet
                && playerAnchor.Team != TeamId.None
                && ownsPlanet;

            if (canPickWorld)
            {
                EnterRespawnPlanetSelect();
                SetMinimapVisible(true);
                UpdateBlips();
                HandleMinimapClicks();
                return;
            }

            if (_respawnSelectLocked)
                ExitRespawnPlanetSelect();

            if (localDead || eliminated)
            {
                SetMinimapVisible(false);
                return;
            }

            // Leaving the moon while the full map stands in for the Orbit Menu
            // ends the swap. The next M only collapses the map — it must not
            // reopen a store for a ship that is no longer docked.
            if (_orbitMenuHiddenForMap)
            {
                OrbitStationUI dock = OrbitStationUI.Instance;
                if (dock == null || !dock.IsMoonDockSessionActive)
                    _orbitMenuHiddenForMap = false;
            }

            // Toggle minimap expanded/minimized with M key. Not while typing a note.
            // While the Orbit Menu is up, ToggleExpand swaps that menu and the full map.
            if (Keyboard.current != null && Keyboard.current.mKey.wasPressedThisFrame
                && !PlayerInputHandler.IsTextEntryFocused())
                ToggleExpand();

            SetMinimapVisible(true);

            // Run every frame so blip motion stays smooth; heavy work inside UpdateBlips is throttled separately.
            UpdateBlips();
            
            // Death-planet pick + comms Here ping only — Attack/Defend lives in Comms Matrix.
            HandleMinimapClicks();
        }
        
        /// <summary>
        /// Click routing for the collapsed and expanded map. Attack / Defend pins used to
        /// pop a two-button menu here; <see cref="ShipCommsPanel"/> Comms Matrix owns those
        /// orders now. This method only handles death-planet pick and comms Here pings.
        /// </summary>
        private void HandleMinimapClicks()
        {
            // --- Click routing ---
            // [TITAN-ORBIT] Normal radar clicks do nothing. Comms Matrix replaced Attack/Defend.
            if (!_respawnSelectLocked && !_commsDocked)
                return;
            
            // Check for clicks/touches using new Input System
            bool clicked = false;
            Vector2 clickPos = Vector2.zero;
            
            // Mouse input
            if (Mouse.current != null && Mouse.current.leftButton.wasPressedThisFrame)
            {
                clicked = true;
                clickPos = Mouse.current.position.ReadValue();
                Debug.Log($"Mouse click detected at: {clickPos}");
            }
            // Touch input (mobile)
            else if (Touchscreen.current != null && Touchscreen.current.touches.Count > 0)
            {
                var touch = Touchscreen.current.touches[0];
                if (touch.press.wasPressedThisFrame)
                {
                    clicked = true;
                    clickPos = touch.position.ReadValue();
                    Debug.Log($"Touch detected at: {clickPos}");
                }
            }
            
            if (clicked)
            {
                // Death picker does not use the circle gate. Planet discs and their orbit
                // rings (and rim arrows) can sit on or past that edge; the hit test below
                // is what decides whether this click chose a world.
                if (_respawnSelectLocked)
                {
                    TryHandleRespawnPlanetClick(clickPos);
                    return;
                }

                Debug.Log($"Click detected! Checking minimap bounds...");
                
                // Check if click is over minimap using direct bounds checking
                Canvas canvas = GetComponentInParent<Canvas>();
                if (canvas == null)
                {
                    Debug.LogWarning("Canvas is null!");
                    return;
                }
                if (minimapRect == null)
                {
                    Debug.LogWarning("minimapRect is null!");
                    return;
                }
                
                // Check canvas render mode - Screen Space - Overlay doesn't use a camera
                UnityEngine.Camera uiCamera = null;
                if (canvas.renderMode == RenderMode.ScreenSpaceOverlay)
                {
                    uiCamera = null; // Overlay mode doesn't use camera
                    Debug.Log($"Canvas is Screen Space Overlay, no camera needed");
                }
                else
                {
                    uiCamera = canvas.worldCamera ?? UnityEngine.Camera.main;
                    Debug.Log($"Using camera: {uiCamera?.name ?? "null"}");
                }
                
                Debug.Log($"Canvas render mode: {canvas.renderMode}, minimapRect size: {minimapRect.sizeDelta}, position: {minimapRect.anchoredPosition}");
                
                // Convert screen point to local point in minimap rect
                Vector2 localPoint;
                bool converted = RectTransformUtility.ScreenPointToLocalPointInRectangle(
                    minimapRect, clickPos, uiCamera, out localPoint);
                
                Debug.Log($"ScreenPointToLocalPointInRectangle result: {converted}, clickPos: {clickPos}, localPoint: {localPoint}");
                
                Vector2 localPointToUse = localPoint;
                bool useLocalPoint = converted;
                
                // Fallback: if conversion failed, try using world position
                if (!converted)
                {
                    Debug.LogWarning($"Failed to convert screen point to local point! Trying alternative method...");
                    
                    // Try using world position of minimap rect
                    Vector3[] worldCorners = new Vector3[4];
                    minimapRect.GetWorldCorners(worldCorners);
                    
                    // Get world position of click
                    Vector3 clickWorldPos;
                    if (uiCamera != null)
                    {
                        clickWorldPos = uiCamera.ScreenToWorldPoint(new Vector3(clickPos.x, clickPos.y, uiCamera.nearClipPlane));
                    }
                    else
                    {
                        // For overlay canvas, use screen coordinates directly
                        clickWorldPos = new Vector3(clickPos.x, clickPos.y, 0);
                    }
                    
                    // Convert to local space manually
                    Vector3 localPos = minimapRect.InverseTransformPoint(clickWorldPos);
                    localPointToUse = new Vector2(localPos.x, localPos.y);
                    useLocalPoint = true;
                    
                    Debug.Log($"Using fallback conversion: clickWorldPos={clickWorldPos}, localPointToUse={localPointToUse}");
                }
                
                if (useLocalPoint)
                {
                    Debug.Log($"Using local point: {localPointToUse}");
                    
                    // Convert local point to be relative to center, not pivot
                    // When minimized, pivot is at (1,0) so center is offset
                    // When expanded, pivot is at (0.5,0.5) so center is at (0,0)
                    Vector2 centerOffset = Vector2.zero;
                    if (!IsFullMapView)
                    {
                        // Pivot is at bottom-right (1,0), so center is at (-width/2, height/2) in local space
                        centerOffset = new Vector2(-minimapRect.sizeDelta.x / 2f, minimapRect.sizeDelta.y / 2f);
                    }
                    Vector2 centerRelativePoint = localPointToUse - centerOffset;
                    
                    // Check if point is within minimap bounds (circular check)
                    float radius = minimapRect.sizeDelta.x / 2f;
                    float dist = Mathf.Sqrt(centerRelativePoint.x * centerRelativePoint.x + centerRelativePoint.y * centerRelativePoint.y);
                    Debug.Log($"Distance from center: {dist}, radius: {radius}, centerRelativePoint: {centerRelativePoint}, centerOffset: {centerOffset}");
                    
                    if (dist <= radius)
                    {
                        Debug.Log("Click is within minimap bounds!");
                        
                        // Expand / collapse is its own Button — skip so we do not steal that click.
                        if (expandButton != null)
                        {
                            RectTransform buttonRect = expandButton.GetComponent<RectTransform>();
                            if (RectTransformUtility.RectangleContainsScreenPoint(buttonRect, clickPos, uiCamera))
                            {
                                Debug.Log("Click is on expand button, ignoring");
                                return;
                            }
                        }

                        // Comms dock: click plants a world ping for the next send.
                        // A planet disc locks that world's name onto the Here chip.
                        // [TITAN-ORBIT] Custom hit-test ignores the jam Image veil, so
                        // refuse Here pings here when the hull is in enemy fill.
                        if (_commsDocked)
                        {
                            if (ShipCommsRpcClient.IsLocalShipJammed())
                                return;

                            if (TryFindPlanetBlipAtScreen(clickPos, out MinimapBlipAnchor planet)
                                && planet != null
                                && planet.PlanetId > 0)
                            {
                                Vector3 planetWorld = planet.transform.position;
                                planetWorld.y = 0f;
                                ShipCommsClientState.SetPendingWaypoint(
                                    planetWorld,
                                    planet.PlanetId,
                                    planet.IsHomePlanet,
                                    planet.ShipFamilyConfigIndex);
                                UpdateCommsPingMarker(PlayerPosition);
                                return;
                            }

                            if (TryMinimapLocalToWorld(centerRelativePoint, out Vector3 world))
                            {
                                ShipCommsClientState.SetPendingWaypoint(world);
                                UpdateCommsPingMarker(PlayerPosition);
                            }
                        }
                    }
                    else
                    {
                        Debug.Log($"Click is outside minimap circle (dist: {dist} > radius: {radius})");
                    }
                }
                else
                {
                    Debug.LogError("Completely failed to convert screen point.");
                }
            }
        }

        /// <summary>
        /// Death-picker click: hit-test the nearest friendly planet (disc, orbit ring, or
        /// rim arrow) and send <see cref="ShipRespawnRpcClient.TryRequestRespawnAtPlanet"/>
        /// after the 10s beat. Clicks before the timer or on enemy/neutral worlds are ignored.
        /// </summary>
        /// <param name="clickPos">Screen-space mouse / touch position from the Input System.</param>
        void TryHandleRespawnPlanetClick(Vector2 clickPos)
        {
            if (!DeathScreenController.CanPickRespawnPlanet)
                return;
            if (playerAnchor == null || playerAnchor.Team == TeamId.None)
                return;
            if (Time.unscaledTime - _lastRespawnRequestTime < 0.35f)
                return;
            if (!TryFindFriendlyPlanetBlipAtScreen(clickPos, playerAnchor.Team, out int planetId))
                return;

            if (ShipRespawnRpcClient.TryRequestRespawnAtPlanet(
                    planetId, DeathScreenController.KeepLoadoutOnRespawn))
                _lastRespawnRequestTime = Time.unscaledTime;
        }

        /// <summary>
        /// Camera passed to <see cref="RectTransformUtility.WorldToScreenPoint"/>.
        /// Overlay canvases must pass null — a camera would project the HUD into the wrong space.
        /// </summary>
        UnityEngine.Camera ResolveUiEventCamera()
        {
            Canvas canvas = GetComponentInParent<Canvas>();
            if (canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay)
                return null;
            return canvas.worldCamera != null ? canvas.worldCamera : UnityEngine.Camera.main;
        }

        /// <summary>
        /// Screen-pixel distance from <paramref name="clickPos"/> to the blip pivot.
        /// [UNITY] CanvasScaler scales the HUD (reference 1920×1080). <c>RectTransform.position</c>
        /// on an overlay canvas is already screen pixels; <c>sizeDelta</c> is not. Callers must
        /// multiply local sizes by <c>lossyScale</c> before comparing to this distance.
        /// </summary>
        bool TryScreenDistanceToBlip(RectTransform rt, Vector2 clickPos, UnityEngine.Camera uiCamera, out float dist)
        {
            dist = float.MaxValue;
            if (rt == null)
                return false;

            Vector2 blipScreen = RectTransformUtility.WorldToScreenPoint(uiCamera, rt.position);
            dist = Vector2.Distance(clickPos, blipScreen);
            return true;
        }

        /// <summary>
        /// Click radius in screen pixels for a planet blip. Covers the coloured disc and the
        /// orbit ring around it — that ring is the marker players actually aim at, and it is
        /// wider than the fill. Also grows with the canvas scale so a 1440p or 4K window
        /// does not shrink the target relative to the graphic.
        /// </summary>
        /// <param name="blipRt">Planet blip root under the minimap mask.</param>
        float PlanetBlipHitRadiusScreen(RectTransform blipRt)
        {
            float scale = blipRt.lossyScale.x;
            if (scale < 0.01f)
                scale = 1f;

            // Disc diameter is the root sizeDelta. Half of that, in screen pixels, is the fill.
            float discRadius = blipRt.sizeDelta.x * 0.5f * scale;
            float ringRadius = discRadius;
            Transform ringTf = blipRt.Find("OrbitRing");
            if (ringTf is RectTransform ringRt)
            {
                float ringScale = ringRt.lossyScale.x;
                if (ringScale < 0.01f)
                    ringScale = scale;
                ringRadius = ringRt.sizeDelta.x * 0.5f * ringScale;
            }

            // Extra pixels past the ring stroke so a click on the line itself still counts.
            float pad = 10f * scale;
            float minRadius = MinimapPlanetHoverTip.MinHitSize * scale;
            return Mathf.Max(minRadius, Mathf.Max(discRadius, ringRadius) + pad);
        }

        /// <summary>
        /// Finds the closest friendly planet under the click: on-map disc/ring, or the rim
        /// arrow used when that world is outside the current radar radius.
        /// </summary>
        bool TryFindFriendlyPlanetBlipAtScreen(Vector2 clickPos, TeamId team, out int planetId)
        {
            planetId = 0;
            float best = float.MaxValue;
            UnityEngine.Camera uiCamera = ResolveUiEventCamera();
            ConsiderPlanetList(cachedPlanets, clickPos, team, uiCamera, ref best, ref planetId);
            ConsiderPlanetList(cachedHomePlanets, clickPos, team, uiCamera, ref best, ref planetId);
            ConsiderFriendlyEdgeMarkers(clickPos, team, uiCamera, ref best, ref planetId);
            return planetId > 0;
        }

        /// <summary>
        /// Closest planet or home disc under the comms-map click. Any team — Here
        /// names the world, not only a friendly capital.
        /// </summary>
        bool TryFindPlanetBlipAtScreen(Vector2 clickPos, out MinimapBlipAnchor planet)
        {
            planet = null;
            float best = float.MaxValue;
            UnityEngine.Camera uiCamera = ResolveUiEventCamera();
            ConsiderAnyPlanetList(cachedPlanets, clickPos, uiCamera, ref best, ref planet);
            ConsiderAnyPlanetList(cachedHomePlanets, clickPos, uiCamera, ref best, ref planet);
            return planet != null && planet.PlanetId > 0;
        }

        /// <summary>Walks one cached planet list and keeps the nearest disc under the click.</summary>
        void ConsiderAnyPlanetList(
            MinimapBlipAnchor[] list,
            Vector2 clickPos,
            UnityEngine.Camera uiCamera,
            ref float best,
            ref MinimapBlipAnchor planet)
        {
            if (list == null)
                return;

            for (int i = 0; i < list.Length; i++)
            {
                MinimapBlipAnchor p = list[i];
                if (p == null || p.PlanetId <= 0)
                    continue;
                if (!blips.TryGetValue(p.transform, out RectTransform rt) || rt == null || !rt.gameObject.activeInHierarchy)
                    continue;
                if (!TryScreenDistanceToBlip(rt, clickPos, uiCamera, out float dist))
                    continue;

                float hitR = PlanetBlipHitRadiusScreen(rt);
                if (dist > hitR || dist >= best)
                    continue;

                best = dist;
                planet = p;
            }
        }

        /// <summary>Walks one cached planet list and keeps the nearest friendly hit.</summary>
        void ConsiderPlanetList(
            MinimapBlipAnchor[] list,
            Vector2 clickPos,
            TeamId team,
            UnityEngine.Camera uiCamera,
            ref float best,
            ref int planetId)
        {
            if (list == null)
                return;

            for (int i = 0; i < list.Length; i++)
            {
                var p = list[i];
                if (p == null || p.PlanetId <= 0 || p.Team != team)
                    continue;
                if (!blips.TryGetValue(p.transform, out RectTransform rt) || rt == null || !rt.gameObject.activeInHierarchy)
                    continue;
                if (!TryScreenDistanceToBlip(rt, clickPos, uiCamera, out float dist))
                    continue;

                // Ring + disc in screen pixels. A click on the orbit line used to miss
                // because the old radius only covered about half the fill, in canvas units.
                float hitR = PlanetBlipHitRadiusScreen(rt);
                if (dist > hitR || dist >= best)
                    continue;

                best = dist;
                planetId = p.PlanetId;
            }
        }

        /// <summary>
        /// Friendly worlds drawn as rim arrows (blip hidden because they sit outside the
        /// radar radius). Those arrows are the only thing to click; the old path ignored them.
        /// </summary>
        void ConsiderFriendlyEdgeMarkers(
            Vector2 clickPos,
            TeamId team,
            UnityEngine.Camera uiCamera,
            ref float best,
            ref int planetId)
        {
            foreach (var kv in edgeMarkers)
            {
                RectTransform rt = kv.Value;
                if (kv.Key == null || rt == null || !rt.gameObject.activeInHierarchy)
                    continue;

                var anchor = kv.Key.GetComponent<MinimapBlipAnchor>();
                if (anchor == null || anchor.PlanetId <= 0 || anchor.Team != team)
                    continue;
                if (!TryScreenDistanceToBlip(rt, clickPos, uiCamera, out float dist))
                    continue;

                float scale = rt.lossyScale.x;
                if (scale < 0.01f)
                    scale = 1f;
                float hitR = Mathf.Max(rt.sizeDelta.x, rt.sizeDelta.y) * 0.5f * scale + 8f * scale;
                if (dist > hitR || dist >= best)
                    continue;

                best = dist;
                planetId = anchor.PlanetId;
            }
        }

        /// <summary>
        /// While choosing a respawn world: pulse friendly planet fills and dim the rest
        /// so the clickable set is obvious. No extra GameObjects — retints existing Images.
        /// [TITAN-ORBIT] This writes straight onto PlanetFill. The layout cache in
        /// <see cref="UpdatePlanetBlip"/> still stores the un-dimmed team color, so
        /// <see cref="RestoreRespawnSelectBlipAppearance"/> must put that color back
        /// when the picker closes (otherwise worlds stay dim after respawn).
        /// </summary>
        void ApplyRespawnSelectPlanetTint(RectTransform blipRt, MinimapBlipAnchor p)
        {
            if (!_respawnSelectLocked || blipRt == null || p == null)
                return;

            Image img = FindPlanetFillImage(blipRt);
            Image outline = FindPlanetOutlineImage(blipRt);
            if (img == null && outline == null)
                return;

            bool friendly = playerAnchor != null && p.Team == playerAnchor.Team && p.Team != TeamId.None;
            if (friendly)
            {
                float wave = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 4.2f);
                Color c = GetTeamColor(p.Team);
                c.a = 0.78f + 0.22f * wave;
                if (img != null)
                    img.color = c;
                if (outline != null)
                    outline.color = c;
                float s = 1f + 0.07f * wave;
                blipRt.localScale = new Vector3(s, s, 1f);
            }
            else
            {
                Color baseColor = p.Team == TeamId.None ? planetColor : GetTeamColor(p.Team);
                Color dim = new Color(baseColor.r * 0.35f, baseColor.g * 0.35f, baseColor.b * 0.35f, 0.32f);
                if (img != null)
                    img.color = dim;
                if (outline != null)
                    outline.color = dim;
                blipRt.localScale = Vector3.one;
            }
        }

        /// <summary>
        /// Planet discs keep the team tint on a child named PlanetFill, not the root.
        /// Returns that Image, or the root Image if the child is missing (older blips).
        /// </summary>
        static Image FindPlanetFillImage(RectTransform blipRt)
        {
            if (blipRt == null)
                return null;

            Transform fillTf = blipRt.Find("PlanetFill");
            if (fillTf != null)
            {
                Image fill = fillTf.GetComponent<Image>();
                if (fill != null)
                    return fill;
            }

            return blipRt.GetComponent<Image>();
        }

        /// <summary>
        /// Team-colored rim drawn on top of the troop fill so an empty planet still reads as a disc.
        /// </summary>
        static Image FindPlanetOutlineImage(RectTransform blipRt)
        {
            if (blipRt == null)
                return null;
            Transform outlineTf = blipRt.Find("PlanetOutline");
            return outlineTf != null ? outlineTf.GetComponent<Image>() : null;
        }

        /// <summary>
        /// Stretches one disc layer to the planet blip. Troop fill uses vertical
        /// <see cref="Image.Type.Filled"/> from the bottom; interior and rim stay solid.
        /// </summary>
        static Image AddPlanetDiscLayer(RectTransform blipRt, string layerName, Sprite sprite, Color color, bool filled)
        {
            var layerGo = new GameObject(layerName, typeof(RectTransform));
            layerGo.transform.SetParent(blipRt, false);
            var layerRt = layerGo.GetComponent<RectTransform>();
            layerRt.anchorMin = Vector2.zero;
            layerRt.anchorMax = Vector2.one;
            layerRt.offsetMin = Vector2.zero;
            layerRt.offsetMax = Vector2.zero;
            var img = layerGo.AddComponent<Image>();
            img.sprite = sprite;
            img.color = color;
            img.raycastTarget = false;
            if (filled)
            {
                img.type = Image.Type.Filled;
                img.fillMethod = Image.FillMethod.Vertical;
                img.fillOrigin = (int)Image.OriginVertical.Bottom;
                img.fillAmount = 0f;
            }
            return img;
        }

        /// <summary>
        /// Population / effective cap (size, level, and triangle connection bonus).
        /// 0 troops → empty disc; a full planet → solid team color.
        /// </summary>
        static float ResolvePlanetPopulationFillAmount(MinimapBlipAnchor p)
        {
            if (p == null || p.Population <= 0)
                return 0f;

            float size = ResolvePlanetWorldSize(p);
            float bonus = p.PlanetId > 0
                ? PlanetConnectionGraphCache.GetStackedConnectionBonusFraction(p.PlanetId)
                : 0f;
            // Same fraction the server used when it retargeted crew. Peek does not
            // drop the latch — sync already resolved the blip's crew number.
            if (p.PlanetId > 0 &&
                PlanetConnectionGraphCache.TryPeekLinkCrew(p.PlanetId, out _, out float serverBonus))
                bonus = serverBonus;
            int maxPop = PlanetPopulationMath.GetEffectiveMaxPopulation(size, p.PlanetLevel, bonus);
            if (maxPop <= 0)
                return 0f;
            return Mathf.Clamp01(p.Population / (float)maxPop);
        }

        /// <summary>
        /// Keeps the dark interior, team rim, and bottom-up troop fill in sync.
        /// Creates any missing layer so a blip built before this gauge still upgrades in place.
        /// </summary>
        void ApplyPlanetTroopFill(RectTransform blipRt, MinimapBlipAnchor p, Color teamColor)
        {
            if (blipRt == null || p == null)
                return;

            Image fill = FindPlanetFillImage(blipRt);
            if (fill == null || fill.gameObject == blipRt.gameObject)
                fill = AddPlanetDiscLayer(blipRt, "PlanetFill", GetPlanetDiscFillSprite(), teamColor, filled: true);

            if (fill.sprite == null || fill.type != Image.Type.Filled)
            {
                fill.sprite = GetPlanetDiscFillSprite();
                fill.type = Image.Type.Filled;
                fill.fillMethod = Image.FillMethod.Vertical;
                fill.fillOrigin = (int)Image.OriginVertical.Bottom;
            }

            fill.color = teamColor;
            fill.fillAmount = ResolvePlanetPopulationFillAmount(p);

            // Interior sits behind the rising fill. Insert only when missing — reordering
            // every frame swaps siblings with the population label.
            Image interior = FindNamedImage(blipRt, "PlanetInterior");
            if (interior == null)
            {
                interior = AddPlanetDiscLayer(blipRt, "PlanetInterior", GetPlanetDiscFillSprite(), PlanetEmptyInterior, filled: false);
                if (fill.transform.parent == blipRt)
                    interior.transform.SetSiblingIndex(fill.transform.GetSiblingIndex());
            }

            Image outline = FindPlanetOutlineImage(blipRt);
            if (outline == null)
            {
                outline = AddPlanetDiscLayer(blipRt, "PlanetOutline", GetPlanetDiscOutlineSprite(), teamColor, filled: false);
                Transform text = blipRt.Find("PopulationText");
                if (text != null)
                    outline.transform.SetSiblingIndex(text.GetSiblingIndex());
            }

            outline.color = teamColor;
        }

        static Image FindNamedImage(RectTransform blipRt, string childName)
        {
            if (blipRt == null)
                return null;
            Transform child = blipRt.Find(childName);
            return child != null ? child.GetComponent<Image>() : null;
        }

        Sprite GetPlanetDiscFillSprite()
        {
            if (_planetDiscFillSpriteCache != null && _planetDiscFillSpriteCache.name == PlanetDiscFillSpriteName)
                return _planetDiscFillSpriteCache;
            _planetDiscFillSpriteCache = CreateBlipSprite(64, BlipType.Circle);
            if (_planetDiscFillSpriteCache != null)
                _planetDiscFillSpriteCache.name = PlanetDiscFillSpriteName;
            return _planetDiscFillSpriteCache;
        }

        Sprite GetPlanetDiscOutlineSprite()
        {
            if (_planetDiscOutlineSpriteCache != null && _planetDiscOutlineSpriteCache.name == PlanetDiscOutlineSpriteName)
                return _planetDiscOutlineSpriteCache;
            _planetDiscOutlineSpriteCache = CreateBlipSprite(64, BlipType.PlanetDiscOutline);
            if (_planetDiscOutlineSpriteCache != null)
                _planetDiscOutlineSpriteCache.name = PlanetDiscOutlineSpriteName;
            return _planetDiscOutlineSpriteCache;
        }

        private void UpdateBlips()
        {
            if (playerTransform == null || playerAnchor == null)
            {
                HideTroopHopDotsFrom(0);
                return;
            }
            // Normal 6s full refresh. Asteroid respawns do not wait on this — a mesh
            // create/park bumps MinimapEcsEntitySync.AsteroidListGeneration and we copy
            // just that list. Copying every blip list every frame was a hitch.
            // The first frame with our own ship also refreshes, so ships near the start show
            // up together with us and not at the next 6s mark.
            var asteroidSync = MinimapEcsEntitySync.Instance;
            bool shipsJustAdded = asteroidSync != null &&
                                  asteroidSync.ShipListGeneration != _copiedShipListGeneration;
            if (shipsJustAdded)
                _copiedShipListGeneration = asteroidSync.ShipListGeneration;
            RefreshEntityCache(shipsJustAdded);
            bool asteroidAnchorsChanged = false;
            if (asteroidSync != null)
            {
                // Same-frame draw: the new mesh landed last LateUpdate, so the diamond
                // can appear on this pass and grow with the pebble instead of popping in
                // full size several seconds later.
                asteroidSync.TryRefreshAsteroidsFromProxyGeneration();
                if (asteroidSync.AsteroidListGeneration != _copiedAsteroidListGeneration)
                {
                    _copiedAsteroidListGeneration = asteroidSync.AsteroidListGeneration;
                    cachedAsteroids = ToArray(asteroidSync.Asteroids);
                    asteroidAnchorsChanged = true;
                }
            }
            // Player + entity proxies share logical/display space; toroidal delta handles the seam.
            Vector3 playerPos = playerTransform.position;
            if (IsFullMapView)
                minimapRadius = GetExpandedWorldRadius(playerPos);
            else
                ApplyCollapsedShipLevelZoom();

            // 1 world unit → minimap pixels (used for blip sizing and asteroid scale updates every frame)
            float worldToMinimapScale = displaySize / (minimapRadius * 2f);
            blipsToRemove.Clear();

            BuildCurrentAsteroidInstanceIdsFromBlips();
            // A match teardown removes every rock in one frame. Those are not mining kills,
            // so they must not become permanent faded diamonds on the next map.
            bool suppressAsteroidGhosts = _suppressDeadAsteroidGhostFrames > 0;
            if (!suppressAsteroidGhosts)
            {
                foreach (var id in lastFrameAsteroidInstanceIds)
                {
                    if (currentAsteroidInstanceIds.Contains(id))
                        continue;
                    if (!asteroidLastWorldPosByInstanceId.TryGetValue(id, out var lastPos))
                        continue;
                    if (!asteroidBlipPixelSizeByInstanceId.TryGetValue(id, out float pixSize))
                        pixSize = 8f;
                    AddDeadAsteroidGhost(lastPos, pixSize);
                    asteroidLastWorldPosByInstanceId.Remove(id);
                    asteroidBlipPixelSizeByInstanceId.Remove(id);
                }
            }

            blipsToRemove.Clear();
            foreach (var kv in blips)
            {
                if (kv.Key == null) { blipsToRemove.Add(kv.Key); continue; }
                if (!kv.Key.gameObject.activeInHierarchy) { blipsToRemove.Add(kv.Key); continue; }
            }

            foreach (var t in blipsToRemove)
            {
                if (blips.TryGetValue(t, out var rt) && rt != null) Destroy(rt.gameObject);
                blips.Remove(t);
                blipImages.Remove(t);
                blipTypes.Remove(t);
                planetBlipLayoutState.Remove(t);
                _shipRoleDotRoots.Remove(t);
                _shipRoleDotMask.Remove(t);
                _shipTroopFillImages.Remove(t);
                _shipCrossImages.Remove(t);

                // Also remove edge markers
                if (edgeMarkers.TryGetValue(t, out var edgeRt) && edgeRt != null) Destroy(edgeRt.gameObject);
                edgeMarkers.Remove(t);
                edgeMarkerImages.Remove(t);
                edgeMarkerIsHomePlanet.Remove(t);
            }
            
            edgeMarkersToRemoveList.Clear();
            foreach (var kv in edgeMarkers)
            {
                if (kv.Key == null || !kv.Key.gameObject.activeInHierarchy)
                {
                    edgeMarkersToRemoveList.Add(kv.Key);
                }
            }
            foreach (var t in edgeMarkersToRemoveList)
            {
                if (edgeMarkers.TryGetValue(t, out var rt) && rt != null) Destroy(rt.gameObject);
                edgeMarkers.Remove(t);
                edgeMarkerImages.Remove(t);
                edgeMarkerIsHomePlanet.Remove(t);
            }

            // --- Top-of-team leaders (O(ships)) before drawing role dots ---
            RecomputeTopOfTeamFromCachedShips();

            // --- Local player ship (X, or solid triangle while flying a MEGA) ---
            // Death hides the mark the same frame the HUD knows the hull is dead.
            // The anchor flag is one presentation frame behind that read.
            _deadShipBlips.Clear();
            TeamId playerTeam = playerAnchor.Team;
            Color playerColor = playerTeam == TeamId.None ? Color.white : GetTeamColor(playerTeam);
            bool localShipDead = playerAnchor.IsDead || HUDController.LocalPlayerDeathHidesHud;
            if (localShipDead)
            {
                SuppressDeadShipBlip(playerTransform);
            }
            else
            {
                // Same pixel size as every remote ship (X or MEGA triangle).
                EnsureShipBlip(playerTransform, playerColor, ShipBlipSizePx, playerAnchor.IsMega, isPlayer: true);
                if (blips.TryGetValue(playerTransform, out var playerRt) && playerRt != null)
                {
                    playerRt.localEulerAngles = Vector3.zero;
                    UpdateBlip(playerTransform, playerColor, ShipBlipSizePx);
                    UpdateShipTroopFill(playerAnchor);
                    UpdateShipRoleDots(playerAnchor);
                }
            }

            // Show all ships (friendly and enemy, including AI) on the minimap
            float currentRadius = minimapRadius;
            foreach (var ship in cachedShips)
            {
                if (ship == null)
                {
                    skippedNullShips++;
                    continue;
                }
                if (ship == playerAnchor)
                    continue;
                // Pull the X off as soon as this hull is dead. Leaving it skipped the
                // update but kept the last icon until the player respawned.
                if (ship.IsDead)
                {
                    SuppressDeadShipBlip(ship.transform);
                    continue;
                }

                // Off-screen roster dots exist for the scoreboard. The corner map does not draw
                // them, and the expanded map waits until a position packet has arrived.
                if (ship.IsRosterOnly && (!WantsAllShipPositions || !ship.HasMapPosition))
                {
                    if (blips.ContainsKey(ship.transform))
                        blips[ship.transform].gameObject.SetActive(false);
                    RemoveShipEdgeMarker(ship.transform);
                    continue;
                }

                // Calculate distance to check if ship is within visible area
                Vector3 worldPos = ship.transform.position;
                GetToroidalDelta(playerPos, worldPos, out float dx, out float dz);

                float dist = Mathf.Sqrt(dx * dx + dz * dz);
                bool friendly = ship.Team == playerAnchor.Team && ship.Team != TeamId.None;
                Color shipColor = friendly ? GetTeamColor(playerAnchor.Team) : GetEnemyColor(ship.Team);

                if (dist <= currentRadius)
                {
                    // Show blip when within visible area. MEGAs use a triangle so they
                    // do not look like regular fighters on the same team color.
                    // Pixel size matches the local player's X (ShipBlipSizePx).
                    EnsureShipBlip(ship.transform, shipColor, ShipBlipSizePx, ship.IsMega);
                    UpdateBlip(ship.transform, shipColor, ShipBlipSizePx);
                    UpdateShipTroopFill(ship);
                    UpdateShipRoleDots(ship);
                    // Remove any old ship edge marker (markers only for planets)
                    RemoveShipEdgeMarker(ship.transform);
                }
                else
                {
                    // Hide blip when outside visible area - ships don't get edge markers
                    if (blips.ContainsKey(ship.transform))
                    {
                        blips[ship.transform].gameObject.SetActive(false);
                    }
                    RemoveShipEdgeMarker(ship.transform);
                }
            }

            // Asteroid blip creation scans cached asteroids. Most frames the set is unchanged.
            // A respawn must not wait for the 8-frame throttle or the faded diamond stays
            // on top of a rock that is already growing back in.
            if (asteroidAnchorsChanged || (Time.frameCount & 7) == 0)
                EnsureAsteroidBlips(worldToMinimapScale);
            if (asteroidAnchorsChanged || deadAsteroidGhosts.Count == 0 || (Time.frameCount & 3) == 0)
                RemoveDeadAsteroidGhostsOverlappingLiveAsteroids();
            
            // Rebuild which off-center planets still owe a visible orbit arc this tick.
            _orbitRingCrossesRadar.Clear();

            foreach (var p in cachedPlanets)
            {
                if (p == null)
                {
                    skippedNullPlanets++;
                    continue;
                }

                UpdateCachedPlanetBlip(p, playerPos, worldToMinimapScale, isHome: false, planetColor);
            }

            foreach (var hp in cachedHomePlanets)
            {
                if (hp == null)
                {
                    skippedNullHomePlanets++;
                    continue;
                }

                UpdateCachedPlanetBlip(hp, playerPos, worldToMinimapScale, isHome: true, homePlanetColor);
            }

            UpdateGemMoonBlips(playerPos, worldToMinimapScale);

            // Position after all EnsureBlip calls so new blips never flash at center (0,0) for a frame.
            UpdateBlipPositions(playerPos, worldToMinimapScale);
            UpdateTroopHopDots(playerPos);
            UpdateCommsPingMarker(playerPos);
            UpdateCommsPathLines(playerPos);

            if (suppressAsteroidGhosts)
            {
                _suppressDeadAsteroidGhostFrames--;
                // Forget the old rocks. Recording them here would ghost the teardown
                // on the next pass, after this suppression window closes.
                lastFrameAsteroidInstanceIds.Clear();
                asteroidLastWorldPosByInstanceId.Clear();
                asteroidBlipPixelSizeByInstanceId.Clear();
                ClearDeadAsteroidGhosts();
            }
            else
            {
                RebuildLastFrameAsteroidInstanceIds();
            }

            UpdateDeadAsteroidGhosts(playerPos);
        }

        /// <summary>
        /// Places one small team dot for each troop sphere that is loading or unloading
        /// at a planet. Nearby spheres use the world-mesh list. Every team the camera
        /// did not spawn a mesh for comes from <see cref="TroopHopBlipClientCache"/>.
        /// While the map is expanded that cache is the whole torus, and
        /// <see cref="minimapRadius"/> is the full-map fit, so nothing is left outside
        /// the circle. Parked escorts stay off this pass — the ship hairline covers
        /// people aboard. Color is written only when the team changes. Every team uses
        /// its full color: a 4px dot at the dimmer enemy tint disappeared into the disc.
        /// </summary>
        void UpdateTroopHopDots(Vector3 playerPos)
        {
            if (minimapContent == null || minimapRadius < 0.01f)
            {
                HideTroopHopDotsFrom(0);
                return;
            }

            // --- Meshes first, then the position packet for everyone else ---
            // [HYBRID] The mesh list is one frame behind LateUpdate. The packet is a
            // few times a second. The mesh wins when both know the same sequence.
            PeopleTransportVfxDriver.CopyMinimapTroops(_troopHopSamples);
            _troopHopSeen.Clear();
            for (int i = 0; i < _troopHopSamples.Count; i++)
            {
                uint sequence = _troopHopSamples[i].Sequence;
                if (sequence != 0)
                    _troopHopSeen.Add(sequence);
            }

            int packetCount = TroopHopBlipClientCache.Count;
            for (int i = 0; i < packetCount; i++)
            {
                TroopHopWire row = TroopHopBlipClientCache.At(i);
                if (row.Sequence == 0 || !_troopHopSeen.Add(row.Sequence))
                    continue;
                _troopHopSamples.Add(new PeopleTransportVfxDriver.MinimapTroopSample
                {
                    LogicalPos = new float3(row.X, 0f, row.Z),
                    Team = row.Team,
                    Sequence = row.Sequence,
                });
            }

            float half = displaySize * 0.5f;
            float radiusSq = minimapRadius * minimapRadius;
            int shown = 0;

            for (int i = 0; i < _troopHopSamples.Count; i++)
            {
                PeopleTransportVfxDriver.MinimapTroopSample sample = _troopHopSamples[i];
                var world = new Vector3(sample.LogicalPos.x, 0f, sample.LogicalPos.z);
                GetToroidalDelta(playerPos, world, out float dx, out float dz);
                float distSq = dx * dx + dz * dz;
                if (distSq > radiusSq)
                    continue;

                RectTransform rt = EnsureTroopHopDot(shown);
                Image img = _troopHopDotImages[shown];
                byte teamByte = sample.Team;
                if (_troopHopDotTeams[shown] != teamByte)
                {
                    _troopHopDotTeams[shown] = teamByte;
                    var team = (TeamId)teamByte;
                    img.color = team == TeamId.None ? Color.white : GetTeamColor(team);
                }

                float invRadius = 1f / minimapRadius;
                rt.anchoredPosition = new Vector2(dx * invRadius * half, dz * invRadius * half);
                if (!rt.gameObject.activeSelf)
                {
                    rt.gameObject.SetActive(true);
                    // Newly visible hops should sit above a planet disc they are leaving.
                    rt.SetAsLastSibling();
                }

                shown++;
            }

            HideTroopHopDotsFrom(shown);
        }

        /// <summary>
        /// Returns the pooled dot at <paramref name="index"/>, creating one the first
        /// time that many hops are visible at once. Size and sprite are set once.
        /// </summary>
        RectTransform EnsureTroopHopDot(int index)
        {
            while (_troopHopDots.Count <= index)
            {
                var go = new GameObject("TroopHopDot");
                go.transform.SetParent(minimapContent, false);
                go.SetActive(false);

                var img = go.AddComponent<Image>();
                img.raycastTarget = false;
                img.sprite = GetMinimapLevelDotFilledSprite();
                img.color = Color.white;

                var rt = go.GetComponent<RectTransform>();
                rt.anchorMin = new Vector2(0.5f, 0.5f);
                rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(TroopHopDotSizePx, TroopHopDotSizePx);

                _troopHopDots.Add(rt);
                _troopHopDotImages.Add(img);
                _troopHopDotTeams.Add(255);
            }

            return _troopHopDots[index];
        }

        /// <summary>
        /// Hides pooled dots from <paramref name="start"/> onward. The objects stay
        /// so the next hop does not allocate a new Image.
        /// </summary>
        void HideTroopHopDotsFrom(int start)
        {
            for (int i = start; i < _troopHopDots.Count; i++)
            {
                RectTransform rt = _troopHopDots[i];
                if (rt != null && rt.gameObject.activeSelf)
                    rt.gameObject.SetActive(false);
                // Next occupant may be another team. Force one color write then.
                if (i < _troopHopDotTeams.Count)
                    _troopHopDotTeams[i] = 255;
            }
        }

        /// <summary>
        /// Shows a planet or home-world blip while its moon-orbit ring still crosses the radar,
        /// and swaps in a rim arrow only after that ring has left the circle.
        /// </summary>
        void UpdateCachedPlanetBlip(
            MinimapBlipAnchor planet,
            Vector3 playerPos,
            float worldToMinimapScale,
            bool isHome,
            Color neutralColor)
        {
            Vector3 worldPos = planet.transform.position;
            GetToroidalDelta(playerPos, worldPos, out float dx, out float dz);
            float dist = Mathf.Sqrt(dx * dx + dz * dz);

            // Ring reach is the gameplay outer lip, which sits just outside the thin
            // minimap stroke — so the arc is already on-screen before the planet disc enters.
            float ringOuter = GetPlanetOrbitRingOuterRadiusWorld(planet);
            bool ringOnMap = dist <= minimapRadius + ringOuter;

            if (!ringOnMap)
            {
                if (blips.TryGetValue(planet.transform, out var hidden) && hidden != null)
                    hidden.gameObject.SetActive(false);
                // Arrow is largest the moment the ring leaves, then shrinks with distance.
                UpdateEdgeMarker(planet.transform, dx, dz, dist, isHome, planet.Team, minimapRadius + ringOuter);
                return;
            }

            if (dist > minimapRadius)
                _orbitRingCrossesRadar.Add(planet.transform);

            if (edgeMarkers.TryGetValue(planet.transform, out var marker) && marker != null)
                marker.gameObject.SetActive(false);

            Color planetBlipColor = planet.Team == TeamId.None
                ? neutralColor
                : GetTeamColor(planet.Team);
            float actualPlanetSize = (planet.transform.localScale.x + planet.transform.localScale.y + planet.transform.localScale.z) / 3f;
            if (actualPlanetSize < 0.1f) actualPlanetSize = planet.BodySize;
            float planetBlipSize = actualPlanetSize * worldToMinimapScale * sizeScaleFactor;
            if (blips.TryGetValue(planet.transform, out var blipRt) && blipRt != null)
            {
                blipRt.gameObject.SetActive(true);
                UpdatePlanetBlip(blipRt, planet, planetBlipColor, planetBlipSize, worldToMinimapScale);
                ApplyRespawnSelectPlanetTint(blipRt, planet);
                UpdateCapitalCrown(blipRt, planet, Mathf.Clamp(planetBlipSize * 0.6f, 11f, 30f), 0.5f, 0f);
                UpdateAttackRing(blipRt, planet);
                UpdateGoalRing(blipRt, planet);
            }
            else
            {
                EnsureBlip(planet.transform, () => CreatePlanetBlip(planet, planetBlipColor, planetBlipSize, worldToMinimapScale));
            }
        }

        /// <summary>
        /// Shows the gold crown on a planet disc or a rim arrow while that planet is a team's original
        /// home. Turns it off the moment the planet is captured.
        /// </summary>
        /// <param name="icon">The disc or arrow the crown sits on.</param>
        /// <param name="planet">Planet the icon stands for.</param>
        /// <param name="width">Crown width in minimap pixels.</param>
        /// <param name="lift">Where the crown sits, as a share of the icon's height above its centre.</param>
        /// <param name="iconAngle">Icon rotation in degrees. The crown turns back by this so it stays upright.</param>
        void UpdateCapitalCrown(
            RectTransform icon, MinimapBlipAnchor planet, float width, float lift, float iconAngle)
        {
            bool show = TeamElimination.IsStandingCapital(planet.PlanetId, planet.IsHomePlanet, planet.Team);
            _capitalCrowns.TryGetValue(icon, out Image crown);
            if (!show)
            {
                if (crown != null && crown.gameObject.activeSelf)
                    crown.gameObject.SetActive(false);
                return;
            }

            if (crown == null)
            {
                var go = new GameObject("CapitalCrown", typeof(RectTransform));
                go.transform.SetParent(icon, false);
                crown = go.AddComponent<Image>();
                crown.sprite = CapitalCrownSprite.Get();
                crown.raycastTarget = false;
                _capitalCrowns[icon] = crown;
            }

            if (!crown.gameObject.activeSelf)
                crown.gameObject.SetActive(true);
            var rt = (RectTransform)crown.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f + lift);
            rt.sizeDelta = new Vector2(width, width * CapitalCrownSprite.Aspect);
            rt.anchoredPosition = Vector2.zero;
            rt.localEulerAngles = new Vector3(0f, 0f, -iconAngle);
        }

        /// <summary>
        /// Gold ring on each planet the team has an order for, with the number that order has on the
        /// order list. It breathes slowly, so it reads as "go here" next to the fast flashing attack
        /// ring, which means "danger".
        /// </summary>
        /// <param name="disc">The planet's disc on the map.</param>
        /// <param name="planet">Minimap anchor with the planet id.</param>
        void UpdateGoalRing(RectTransform disc, MinimapBlipAnchor planet)
        {
            int number = TeamObjectiveFeed.NumberFor(planet.PlanetId);
            _goalRings.TryGetValue(disc, out Image ring);
            if (number == 0)
            {
                if (ring != null && ring.gameObject.activeSelf)
                    ring.gameObject.SetActive(false);
                return;
            }

            if (ring == null)
            {
                ring = AddPlanetDiscLayer(
                    disc, "GoalRing", GetPlanetDiscOutlineSprite(), TeamOrderList.GoalColor, filled: false);
                _goalRings[disc] = ring;
                _goalNumbers[disc] = AddGoalNumber(ring.rectTransform);
            }

            // Setting the same text again costs nothing, so this is safe every frame.
            if (_goalNumbers.TryGetValue(disc, out TMPro.TextMeshProUGUI label) && label != null)
                label.text = s_orderNumbers[number];

            if (!ring.gameObject.activeSelf)
                ring.gameObject.SetActive(true);
            float scale = 1.30f + 0.08f * Mathf.Sin(Time.unscaledTime * 3f);
            ring.rectTransform.localScale = new Vector3(scale, scale, 1f);
        }

        /// <summary>
        /// Small order number on the ring's upper left edge, where it does not cover the troop count.
        /// </summary>
        static TMPro.TextMeshProUGUI AddGoalNumber(RectTransform ring)
        {
            var go = new GameObject("Number", typeof(RectTransform));
            go.transform.SetParent(ring, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.10f, 0.92f);
            rt.sizeDelta = new Vector2(18f, 18f);
            rt.anchoredPosition = Vector2.zero;
            var label = go.AddComponent<TMPro.TextMeshProUGUI>();
            var font = Resources.Load<TMPro.TMP_FontAsset>("Rajdhani-SemiBold SDF");
            if (font != null)
                label.font = font;
            label.fontSize = 15f;
            label.alignment = TMPro.TextAlignmentOptions.Center;
            label.textWrappingMode = TMPro.TextWrappingModes.NoWrap;
            label.color = TeamOrderList.GoalColor;
            label.raycastTarget = false;
            return label;
        }

        /// <summary>
        /// Red ring that beats outward from one of our planets while enemies are hitting it.
        /// [TITAN-ORBIT] The server only tells the owning team, so nobody else's map flashes.
        /// </summary>
        void UpdateAttackRing(RectTransform disc, MinimapBlipAnchor planet)
        {
            bool attacked = MatchAlertFeed.IsUnderAttack(planet.PlanetId);
            _attackRings.TryGetValue(disc, out Image ring);
            if (!attacked)
            {
                if (ring != null && ring.gameObject.activeSelf)
                    ring.gameObject.SetActive(false);
                return;
            }

            if (ring == null)
            {
                ring = AddPlanetDiscLayer(disc, "AttackRing", GetPlanetDiscOutlineSprite(), AttackFlashColor, filled: false);
                _attackRings[disc] = ring;
            }

            if (!ring.gameObject.activeSelf)
                ring.gameObject.SetActive(true);

            // Grows and fades once every 0.7 seconds. Unscaled time, so a paused Editor still beats.
            float beat = Mathf.Repeat(Time.unscaledTime / 0.7f, 1f);
            float scale = Mathf.Lerp(1.05f, 1.75f, beat);
            ring.rectTransform.localScale = new Vector3(scale, scale, 1f);
            // Starts white hot and cools to red. Red alone vanished on a red team's planet.
            Color c = Color.Lerp(AttackFlashHotColor, AttackFlashColor, beat);
            c.a = 1f - beat * 0.85f;
            ring.color = c;
        }

        private void UpdateBlipPositions(Vector3 playerPos, float worldToMinimapScale)
        {
            foreach (var kv in blips)
            {
                if (kv.Key == null || kv.Value == null)
                    continue;

                // Dead ships stay hidden even when the death site is still inside the circle.
                // Respawn drops them from this set and the next pass shows the mark again.
                if (_deadShipBlips.Contains(kv.Key))
                {
                    if (kv.Value.gameObject.activeSelf)
                        kv.Value.gameObject.SetActive(false);
                    continue;
                }

                Vector3 worldPos = kv.Key.position;
                GetToroidalDelta(playerPos, worldPos, out float dx, out float dz);

                float dist = Mathf.Sqrt(dx * dx + dz * dz);
                // Ships, moons, and asteroids cull at the circle. Planets stay positioned
                // past that edge while their orbit ring still overlaps, so the mask can
                // show the arc before the disc itself arrives.
                if (dist > minimapRadius && !_orbitRingCrossesRadar.Contains(kv.Key))
                {
                    if (kv.Value.gameObject.activeSelf)
                        kv.Value.gameObject.SetActive(false);
                    continue;
                }

                if (!kv.Value.gameObject.activeSelf)
                    kv.Value.gameObject.SetActive(true);

                float normX = dx / minimapRadius;
                float normZ = dz / minimapRadius;
                kv.Value.anchoredPosition = new Vector2(normX * displaySize * 0.5f, normZ * displaySize * 0.5f);

                if (blipTypes.TryGetValue(kv.Key, out var bt) && bt == BlipType.Irregular)
                {
                    // Asteroids can animate scale (e.g. respawn grow); keep blip size in sync — not only at first create.
                    float physicalSize = (kv.Key.localScale.x + kv.Key.localScale.y + kv.Key.localScale.z) / 3f;
                    float asteroidBlipSize = physicalSize * worldToMinimapScale * sizeScaleFactor * asteroidBlipScaleFactor;

                    int instanceId = kv.Key.GetInstanceID();
                    asteroidLastWorldPosByInstanceId[instanceId] = worldPos;
                    // [TITAN-ORBIT] Writing Image.color / sizeDelta every asteroid every frame
                    // dirtied the HUD canvas while grinding (profiler: Minimap ~16 KB/frame).
                    if (!asteroidBlipPixelSizeByInstanceId.TryGetValue(instanceId, out float prevSize) ||
                        Mathf.Abs(prevSize - asteroidBlipSize) > 0.25f)
                    {
                        UpdateBlip(kv.Key, asteroidColor, asteroidBlipSize);
                        asteroidBlipPixelSizeByInstanceId[instanceId] = asteroidBlipSize;
                    }
                }
            }
        }

        private void BuildCurrentAsteroidInstanceIdsFromBlips()
        {
            currentAsteroidInstanceIds.Clear();
            foreach (var kv in blips)
            {
                if (kv.Key == null || !kv.Key.gameObject.activeInHierarchy)
                    continue;
                if (!blipTypes.TryGetValue(kv.Key, out var bt) || bt != BlipType.Irregular)
                    continue;
                currentAsteroidInstanceIds.Add(kv.Key.GetInstanceID());
            }
        }

        private void RebuildLastFrameAsteroidInstanceIds()
        {
            lastFrameAsteroidInstanceIds.Clear();
            foreach (var kv in blips)
            {
                if (kv.Key == null || !kv.Key.gameObject.activeInHierarchy)
                    continue;
                if (!blipTypes.TryGetValue(kv.Key, out var bt) || bt != BlipType.Irregular)
                    continue;
                lastFrameAsteroidInstanceIds.Add(kv.Key.GetInstanceID());
            }
        }

        /// <summary>
        /// Drops every minimap mark from the match that just ended: live blips, edge arrows,
        /// and faded asteroid diamonds. The next map's anchors build fresh blips.
        /// </summary>
        void ClearMinimapForNewMatch()
        {
            // --- The next loading screen must build and rehearse its own map ---
            _joinRehearsing = false;
            _joinRehearsalDone = false;
            _joinRehearsalStep = 0;

            foreach (var kv in blips)
            {
                if (kv.Value != null)
                    Destroy(kv.Value.gameObject);
            }

            blips.Clear();
            blipImages.Clear();
            blipTypes.Clear();
            planetBlipLayoutState.Clear();
            _shipRoleDotRoots.Clear();
            _shipRoleDotMask.Clear();
            _shipTroopFillImages.Clear();
            _shipCrossImages.Clear();

            foreach (var kv in edgeMarkers)
            {
                if (kv.Value != null)
                    Destroy(kv.Value.gameObject);
            }

            edgeMarkers.Clear();
            edgeMarkerImages.Clear();
            edgeMarkerIsHomePlanet.Clear();
            _capitalCrowns.Clear();
            _attackRings.Clear();
            _goalRings.Clear();
            _goalNumbers.Clear();

            ClearDeadAsteroidGhosts();
            lastFrameAsteroidInstanceIds.Clear();
            currentAsteroidInstanceIds.Clear();
            asteroidLastWorldPosByInstanceId.Clear();
            asteroidBlipPixelSizeByInstanceId.Clear();
            cachedShips = System.Array.Empty<MinimapBlipAnchor>();
            cachedPlanets = System.Array.Empty<MinimapBlipAnchor>();
            cachedHomePlanets = System.Array.Empty<MinimapBlipAnchor>();
            cachedAsteroids = System.Array.Empty<MinimapBlipAnchor>();
            cachedGemMoons = System.Array.Empty<MinimapBlipAnchor>();
            HideTroopHopDotsFrom(0);
            // The sync publishes a new generation when it actually drops this match's rocks.
            // Matching it here keeps the empty cache from being refilled with the old list
            // in the same blip pass.
            var sync = MinimapEcsEntitySync.Instance;
            _copiedAsteroidListGeneration = sync != null ? sync.AsteroidListGeneration : -1;
        }

        /// <summary>Destroys faded mined-asteroid diamonds and forgets their world positions.</summary>
        void ClearDeadAsteroidGhosts()
        {
            for (int i = 0; i < deadAsteroidGhosts.Count; i++)
            {
                if (deadAsteroidGhosts[i].rt != null)
                    Destroy(deadAsteroidGhosts[i].rt.gameObject);
            }

            deadAsteroidGhosts.Clear();
        }

        private void AddDeadAsteroidGhost(Vector3 worldPos, float blipPixelSize)
        {
            Color c = asteroidColor;
            c.a = DeadAsteroidBlipAlpha;
            var rt = CreateBlip(c, blipPixelSize, BlipType.Irregular);
            if (rt == null)
                return;
            deadAsteroidGhosts.Add(new DeadAsteroidGhost
            {
                worldPos = worldPos,
                rt = rt
            });
        }

        private void RemoveDeadAsteroidGhostsOverlappingLiveAsteroids()
        {
            if (cachedAsteroids == null || cachedAsteroids.Length == 0 || deadAsteroidGhosts.Count == 0)
                return;
            for (int i = deadAsteroidGhosts.Count - 1; i >= 0; i--)
            {
                var g = deadAsteroidGhosts[i];
                foreach (var a in cachedAsteroids)
                {
                    if (a == null || a.IsDestroyed)
                        continue;
                    if (!blips.ContainsKey(a.transform))
                        continue;
                    GetToroidalDelta(g.worldPos, a.transform.position, out float dx, out float dz);
                    float dist = Mathf.Sqrt(dx * dx + dz * dz);
                    if (dist < DeadAsteroidGhostClearMatchRadius)
                    {
                        if (g.rt != null)
                            Destroy(g.rt.gameObject);
                        deadAsteroidGhosts.RemoveAt(i);
                        break;
                    }
                }
            }
        }

        private void UpdateDeadAsteroidGhosts(Vector3 playerPos)
        {
            for (int i = deadAsteroidGhosts.Count - 1; i >= 0; i--)
            {
                var g = deadAsteroidGhosts[i];
                if (g.rt == null)
                {
                    deadAsteroidGhosts.RemoveAt(i);
                    continue;
                }
                GetToroidalDelta(playerPos, g.worldPos, out float dx, out float dz);
                float dist = Mathf.Sqrt(dx * dx + dz * dz);
                if (dist > minimapRadius)
                {
                    g.rt.gameObject.SetActive(false);
                    deadAsteroidGhosts[i] = g;
                    continue;
                }
                g.rt.gameObject.SetActive(true);
                float normX = dx / minimapRadius;
                float normZ = dz / minimapRadius;
                g.rt.anchoredPosition = new Vector2(normX * displaySize * 0.5f, normZ * displaySize * 0.5f);
                deadAsteroidGhosts[i] = g;
            }
        }

        private void EnsureBlip(Transform t, System.Func<RectTransform> create, bool isPlayer = false)
        {
            if (blips.ContainsKey(t))
            {
                return;
            }
            var newBlipRect = create();
            if (newBlipRect != null)
            {
                blips[t] = newBlipRect;
                var img = newBlipRect.GetComponent<Image>();
                if (img == null)
                {
                    var planetFill = newBlipRect.Find("PlanetFill");
                    if (planetFill != null)
                        img = planetFill.GetComponent<Image>();
                }
                // Regular ships have no root Image — the X is the tinted mark.
                if (img == null)
                {
                    var cross = newBlipRect.Find("ShipCross");
                    if (cross != null)
                        img = cross.GetComponent<Image>();
                }
                if (img != null)
                {
                    blipImages[t] = img;
                    // Store the blip type for reference
                    if (img.sprite != null && img.sprite.name.Contains("Circle")) blipTypes[t] = BlipType.Circle;
                    else if (img.sprite != null && img.sprite.name.Contains("Capsule")) blipTypes[t] = BlipType.Capsule;
                    else if (img.sprite != null && img.sprite.name.Contains("MegaTriangle")) blipTypes[t] = BlipType.MegaTriangle;
                    else if (img.sprite != null && img.sprite.name.Contains("ShipSquare")) blipTypes[t] = BlipType.ShipSquare;
                    else if (img.sprite != null && img.sprite.name.Contains("Cross")) blipTypes[t] = BlipType.Cross;
                    else if (img.sprite != null && img.sprite.name.Contains("Irregular")) blipTypes[t] = BlipType.Irregular;
                    else if (img.sprite != null && img.sprite.name.Contains("Bullseye")) blipTypes[t] = BlipType.Bullseye;
                }
            }
        }
        
        private void UpdateBlip(Transform t, Color color, float size)
        {
            if (blips.TryGetValue(t, out var rt) && rt != null)
            {
                rt.sizeDelta = new Vector2(size, size);
                if (blipImages.TryGetValue(t, out var img) && img != null)
                {
                    img.color = color;
                }
                // Regular ships tint the child X. MEGAs tint the root triangle Image.
                if (_shipCrossImages.TryGetValue(t, out var cross) && cross != null)
                    cross.color = color;
            }
        }

        /// <summary>One white diamond. Image.color tints each asteroid. Built once.</summary>
        Sprite GetSharedAsteroidBlipSprite()
        {
            if (_asteroidBlipSpriteCache != null)
                return _asteroidBlipSpriteCache;

            _asteroidBlipSpriteCache = CreateBlipSprite(32, BlipType.Irregular);
            if (_asteroidBlipSpriteCache != null && _asteroidBlipSpriteCache.texture is Texture2D tex)
                DropCpuTextureCopy(tex);
            return _asteroidBlipSpriteCache;
        }

        private RectTransform CreateBlip(Color color, float size, BlipType blipType)
        {
            if (minimapContent == null) return null;

            var go = new GameObject("Blip");
            go.transform.SetParent(minimapContent, false);
            go.SetActive(false);

            var img = go.AddComponent<Image>();
            img.color = color;
            img.raycastTarget = false; // Don't block clicks - let them pass through to minimap background
            
            // Asteroids share one diamond. Expanded mode used to stamp a Texture2D per rock
            // (up to every asteroid on the map). Those textures stay in the WASM heap.
            Sprite sprite = blipType == BlipType.Irregular
                ? GetSharedAsteroidBlipSprite()
                : CreateBlipSprite((int)size, blipType);
            img.sprite = sprite;

            var rt = go.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(size, size);
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);

            return rt;
        }

        /// <summary>
        /// Hides one ship's minimap mark (X or MEGA triangle, plus troop hairline and role dots)
        /// for the rest of this blip pass. The UGUI object stays so respawn can show it again
        /// without rebuilding the sprite.
        /// </summary>
        void SuppressDeadShipBlip(Transform shipTransform)
        {
            if (shipTransform == null)
                return;

            _deadShipBlips.Add(shipTransform);
            if (blips.TryGetValue(shipTransform, out var rt) && rt != null && rt.gameObject.activeSelf)
                rt.gameObject.SetActive(false);
        }

        /// <summary>
        /// Creates or replaces a ship blip so the icon matches hull class.
        /// Regular ships are a team-colored X. A purchased MEGA swaps to a solid team-colored triangle.
        /// Both keep a Troop Cap purple hairline under the icon for people aboard.
        /// Mid-match MEGA buy / death-restore rebuilds the UGUI Image so the shape follows the hull.
        /// Also rebuilds if the sprite name is stale (old hollow triangle or square troop fill).
        /// </summary>
        /// <param name="shipTransform">World-space <see cref="MinimapBlipAnchor"/> transform used as the blip dictionary key.</param>
        /// <param name="color">Team tint already resolved by the caller (friendly vs enemy).</param>
        /// <param name="size">Pixel size of the icon this frame.</param>
        /// <param name="isMega">True when <see cref="MinimapBlipAnchor.IsMega"/> is set.</param>
        /// <param name="isPlayer">Unused by <see cref="EnsureBlip"/> today; kept so the local-player call site stays explicit.</param>
        void EnsureShipBlip(Transform shipTransform, Color color, float size, bool isMega, bool isPlayer = false)
        {
            // --- Wanted shape ---
            // [TITAN-ORBIT] MEGA = solid team triangle; everyone else = X. Troops are the hairline under either mark.
            BlipType wanted = isMega ? BlipType.MegaTriangle : BlipType.ShipSquare;
            string wantedSprite = isMega ? MegaTriangleSpriteName : ShipSquareCrossSpriteName;

            // --- Rebuild if hull class or sprite stamp changed ---
            // EnsureBlip is create-once. Buying a MEGA keeps the same ECS entity / anchor,
            // so we must destroy the old square ourselves or the icon never changes.
            // Sprite-name check also catches a leftover solid Cross after this shape swap.
            bool typeOk = blipTypes.TryGetValue(shipTransform, out var existing) && existing == wanted;
            bool spriteOk = blipImages.TryGetValue(shipTransform, out var img)
                            && img != null && img.sprite != null
                            && img.sprite.name == wantedSprite;
            if (blips.ContainsKey(shipTransform) && (!typeOk || !spriteOk))
            {
                DestroyShipBlipVisual(shipTransform);
            }

            EnsureBlip(shipTransform, () => CreateShipBlip(shipTransform, color, size, wanted), isPlayer);
        }

        /// <summary>
        /// Drops one ship blip's UGUI objects and dictionary rows so
        /// <see cref="EnsureShipBlip"/> can spawn the other shape in the same frame.
        /// Does not destroy the hidden world-space <see cref="MinimapBlipAnchor"/>.
        /// </summary>
        void DestroyShipBlipVisual(Transform t)
        {
            if (t == null)
                return;

            // [UNITY] Destroy the UGUI Image only — the hidden anchor GameObject stays.
            if (blips.TryGetValue(t, out var rt) && rt != null)
                Destroy(rt.gameObject);

            // --- Drop every row keyed by this ship so EnsureBlip treats it as new ---
            blips.Remove(t);
            blipImages.Remove(t);
            blipTypes.Remove(t);
            _shipRoleDotRoots.Remove(t);
            _shipRoleDotMask.Remove(t);
            _shipTroopFillImages.Remove(t);
            _shipCrossImages.Remove(t);
        }

        /// <summary>
        /// Team-colored ship blip (X or solid MEGA triangle) plus the troop hairline and an empty
        /// role-dot stack (filled later when this ship leads killer / miner / transporter on their team).
        /// </summary>
        RectTransform CreateShipBlip(Transform shipTransform, Color color, float size, BlipType blipType)
        {
            RectTransform rt;
            if (blipType == BlipType.MegaTriangle)
                rt = CreateMegaTriangleBlip(color, size);
            else if (blipType == BlipType.ShipSquare)
                rt = CreateShipSquareBlip(color, size);
            else
                rt = CreateBlip(color, size, blipType);
            if (rt == null || shipTransform == null)
                return rt;

            RegisterTroopFillImage(shipTransform, rt);
            if (blipType == BlipType.ShipSquare)
            {
                var crossTf = rt.Find("ShipCross");
                if (crossTf != null)
                {
                    var crossImg = crossTf.GetComponent<Image>();
                    if (crossImg != null)
                        _shipCrossImages[shipTransform] = crossImg;
                }
            }

            EnsureShipRoleDotRoot(shipTransform, rt);
            return rt;
        }

        /// <summary>Caches the hairline fill so <see cref="UpdateShipTroopFill"/> can set <c>fillAmount</c>.</summary>
        void RegisterTroopFillImage(Transform shipTransform, RectTransform rt)
        {
            var fillTf = rt.Find("TroopBarTrack/ShipTroopFill");
            if (fillTf == null)
                return;
            var fillImg = fillTf.GetComponent<Image>();
            if (fillImg != null)
                _shipTroopFillImages[shipTransform] = fillImg;
        }

        /// <summary>
        /// Regular-ship icon: team-colored X, with a Troop Cap purple hairline under it.
        /// The X sprite is generated once; per-frame work is only the hairline <c>fillAmount</c>.
        /// </summary>
        RectTransform CreateShipSquareBlip(Color teamColor, float size)
        {
            if (minimapContent == null)
                return null;

            var go = new GameObject("ShipBlip", typeof(RectTransform));
            go.transform.SetParent(minimapContent, false);
            go.SetActive(false);

            var rt = go.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(size, size);
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);

            var crossGo = new GameObject("ShipCross", typeof(RectTransform));
            crossGo.transform.SetParent(rt, false);
            var crossRt = crossGo.GetComponent<RectTransform>();
            crossRt.anchorMin = Vector2.zero;
            crossRt.anchorMax = Vector2.one;
            crossRt.offsetMin = Vector2.zero;
            crossRt.offsetMax = Vector2.zero;

            var crossImg = crossGo.AddComponent<Image>();
            crossImg.raycastTarget = false;
            crossImg.sprite = GetShipSquareCrossSprite();
            crossImg.color = teamColor;

            AttachShipTroopBar(rt);
            return rt;
        }

        /// <summary>
        /// MEGA icon: solid triangle tinted with the ship team color, plus the same troop
        /// hairline used by regular ships. The triangle sprite is generated once.
        /// </summary>
        RectTransform CreateMegaTriangleBlip(Color teamColor, float size)
        {
            if (minimapContent == null)
                return null;

            var go = new GameObject("MegaBlip");
            go.transform.SetParent(minimapContent, false);
            go.SetActive(false);

            var triangle = go.AddComponent<Image>();
            triangle.color = teamColor;
            triangle.raycastTarget = false;
            triangle.sprite = GetMegaTriangleSprite();

            var rt = go.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(size, size);
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);

            AttachShipTroopBar(rt);
            return rt;
        }

        /// <summary>
        /// Hairline under a ship icon. A dark slot spans the icon width; Troop Cap purple
        /// fills it from the left as people board. Hangs just below the icon rect so the
        /// X or triangle stays centered on the ship.
        /// </summary>
        void AttachShipTroopBar(RectTransform iconRt)
        {
            var trackGo = new GameObject("TroopBarTrack", typeof(RectTransform));
            trackGo.transform.SetParent(iconRt, false);
            var trackRt = trackGo.GetComponent<RectTransform>();
            trackRt.anchorMin = new Vector2(0f, 0f);
            trackRt.anchorMax = new Vector2(1f, 0f);
            trackRt.pivot = new Vector2(0.5f, 1f);
            trackRt.anchoredPosition = new Vector2(0f, -ShipTroopBarGapPx);
            trackRt.sizeDelta = new Vector2(-ShipTroopBarSideInsetPx * 2f, ShipTroopBarHeightPx);

            var trackImg = trackGo.AddComponent<Image>();
            trackImg.raycastTarget = false;
            trackImg.sprite = GetOrCreateWhiteUiSprite();
            trackImg.color = ShipTroopBarTrack;

            var fillGo = new GameObject("ShipTroopFill", typeof(RectTransform));
            fillGo.transform.SetParent(trackRt, false);
            var fillRt = fillGo.GetComponent<RectTransform>();
            fillRt.anchorMin = Vector2.zero;
            fillRt.anchorMax = Vector2.one;
            fillRt.offsetMin = Vector2.zero;
            fillRt.offsetMax = Vector2.zero;

            var fillImg = fillGo.AddComponent<Image>();
            fillImg.raycastTarget = false;
            fillImg.sprite = GetOrCreateWhiteUiSprite();
            fillImg.color = MegaTroopFill;
            fillImg.type = Image.Type.Filled;
            fillImg.fillMethod = Image.FillMethod.Horizontal;
            fillImg.fillOrigin = (int)Image.OriginHorizontal.Left;
            fillImg.fillAmount = 0f;
        }

        /// <summary>
        /// Sets a ship icon's Troop Cap purple hairline from people aboard / people cap.
        /// Used by both the regular-ship X and the MEGA triangle.
        /// Unity's Image setter no-ops when the value is unchanged, so this is cheap.
        /// </summary>
        void UpdateShipTroopFill(MinimapBlipAnchor ship)
        {
            if (ship == null || ship.transform == null)
                return;
            if (!_shipTroopFillImages.TryGetValue(ship.transform, out var fill) || fill == null)
                return;

            float amount = ship.PeopleCapacity > 0
                ? Mathf.Clamp01(ship.CurrentPeople / (float)ship.PeopleCapacity)
                : 0f;
            fill.fillAmount = amount;
        }

        /// <summary>Shared solid MEGA triangle. Generated once at 64px, then scaled by Image size. Team tint is Image.color.</summary>
        Sprite GetMegaTriangleSprite()
        {
            if (_megaTriangleSpriteCache != null
                && _megaTriangleSpriteCache.name == MegaTriangleSpriteName)
                return _megaTriangleSpriteCache;
            _megaTriangleSpriteCache = CreateBlipSprite(64, BlipType.MegaTriangle);
            if (_megaTriangleSpriteCache != null)
                _megaTriangleSpriteCache.name = MegaTriangleSpriteName;
            return _megaTriangleSpriteCache;
        }

        /// <summary>Shared X drawn on the regular-ship blip. Troop load is the hairline under it.</summary>
        Sprite GetShipSquareCrossSprite()
        {
            if (_shipSquareCrossSpriteCache != null
                && _shipSquareCrossSpriteCache.name == ShipSquareCrossSpriteName)
                return _shipSquareCrossSpriteCache;
            _shipSquareCrossSpriteCache = CreateBlipSprite(64, BlipType.ShipSquareCross);
            if (_shipSquareCrossSpriteCache != null)
                _shipSquareCrossSpriteCache.name = ShipSquareCrossSpriteName;
            return _shipSquareCrossSpriteCache;
        }

        /// <summary>Attaches the RoleDots child under a ship blip (X or MEGA triangle) if missing.</summary>
        void EnsureShipRoleDotRoot(Transform shipTransform, RectTransform blipRt)
        {
            if (shipTransform == null || blipRt == null)
                return;
            if (_shipRoleDotRoots.TryGetValue(shipTransform, out var existing) && existing != null)
                return;

            var dotsGo = new GameObject("RoleDots", typeof(RectTransform));
            dotsGo.transform.SetParent(blipRt, false);
            var dotsRt = dotsGo.GetComponent<RectTransform>();
            dotsRt.anchorMin = new Vector2(1f, 1f);
            dotsRt.anchorMax = new Vector2(1f, 1f);
            dotsRt.pivot = new Vector2(0f, 1f);
            dotsRt.anchoredPosition = new Vector2(1f, 1f);
            dotsRt.sizeDelta = new Vector2(16f, 16f);
            dotsGo.SetActive(false);
            _shipRoleDotRoots[shipTransform] = dotsRt;
        }

        /// <summary>
        /// Picks each team's top killer / miner / transporter from <see cref="cachedShips"/>
        /// via shared <see cref="ShipTopOfTeamRoles"/> (same rules as ship nameplates).
        /// Ties → lowest <see cref="MinimapBlipAnchor.OwnerNetworkId"/>. Zero scores never win.
        /// </summary>
        void RecomputeTopOfTeamFromCachedShips()
        {
            // --- Copy anchor rows into shared candidate list ---
            _topRoleCandidates.Clear();
            if (cachedShips == null)
            {
                ShipTopOfTeamRoles.Recompute(_topRoleCandidates);
                return;
            }

            for (int i = 0; i < cachedShips.Length; i++)
            {
                var ship = cachedShips[i];
                if (ship == null)
                    continue;

                _topRoleCandidates.Add(new ShipTopOfTeamRoles.Candidate
                {
                    Team = ship.Team,
                    OwnerNetworkId = ship.OwnerNetworkId,
                    Kills = ship.Kills,
                    GemsDeposited = ship.GemsDeposited,
                    PeopleDelivered = ship.PeopleDelivered,
                    GemsShared = ship.GemsShared,
                    Score = ship.Score,
                    IsDead = ship.IsDead,
                });
            }

            ShipTopOfTeamRoles.Recompute(_topRoleCandidates);
        }

        /// <summary>
        /// Shows up to three small circles next to the X: blue = top killer, red = top gem miner,
        /// yellow = top transporter (per team, from match stats on the blip anchor).
        /// </summary>
        void UpdateShipRoleDots(MinimapBlipAnchor ship)
        {
            if (ship == null || ship.transform == null)
                return;

            // Hot-reload / blips created before role dots existed — attach the stack once.
            if (!_shipRoleDotRoots.TryGetValue(ship.transform, out var dotsRoot) || dotsRoot == null)
            {
                if (!blips.TryGetValue(ship.transform, out var blipRt) || blipRt == null)
                    return;
                EnsureShipRoleDotRoot(ship.transform, blipRt);
                if (!_shipRoleDotRoots.TryGetValue(ship.transform, out dotsRoot) || dotsRoot == null)
                    return;
            }

            // --- Role winners from shared helper (recomputed from cachedShips this pass) ---
            bool isKiller = ShipTopOfTeamRoles.IsKiller(ship.Team, ship.OwnerNetworkId);
            bool isMiner = ShipTopOfTeamRoles.IsMiner(ship.Team, ship.OwnerNetworkId);
            bool isTransporter = ShipTopOfTeamRoles.IsTransporter(ship.Team, ship.OwnerNetworkId);
            bool isQuartermaster = ShipTopOfTeamRoles.IsQuartermaster(ship.Team, ship.OwnerNetworkId);

            byte mask = 0;
            if (isKiller) mask |= 1;
            if (isMiner) mask |= 2;
            if (isTransporter) mask |= 4;
            if (isQuartermaster) mask |= 8;

            if (!_shipRoleDotMask.TryGetValue(ship.transform, out byte prevMask) || prevMask != mask)
            {
                for (int i = dotsRoot.childCount - 1; i >= 0; i--)
                    Destroy(dotsRoot.GetChild(i).gameObject);

                int slot = 0;
                if (isKiller)
                    AddRoleDot(dotsRoot, RoleDotKiller, ref slot);
                if (isMiner)
                    AddRoleDot(dotsRoot, RoleDotMiner, ref slot);
                if (isTransporter)
                    AddRoleDot(dotsRoot, RoleDotTransporter, ref slot);
                if (isQuartermaster)
                    AddRoleDot(dotsRoot, RoleDotQuartermaster, ref slot);

                _shipRoleDotMask[ship.transform] = mask;
                dotsRoot.gameObject.SetActive(slot > 0);
            }
        }

        /// <summary>Adds one tinted circle into the role-dot stack (stacked downward).</summary>
        static void AddRoleDot(RectTransform dotsRoot, Color color, ref int slot)
        {
            if (dotsRoot == null)
                return;

            // Smaller than the Cross so the X stays readable; stacked downward beside it.
            const float dotSize = 4f;
            var go = new GameObject($"RoleDot_{slot}", typeof(RectTransform));
            go.transform.SetParent(dotsRoot, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.sizeDelta = new Vector2(dotSize, dotSize);
            rt.anchoredPosition = new Vector2(0f, -slot * (dotSize + 1f));
            var img = go.AddComponent<Image>();
            img.raycastTarget = false;
            img.sprite = GetOrCreateShipRoleDotSprite();
            img.color = color;
            slot++;
        }

        /// <summary>Lazy-builds the shared white circle used for all role dots.</summary>
        static Sprite GetOrCreateShipRoleDotSprite()
        {
            if (_shipRoleDotSprite != null)
                return _shipRoleDotSprite;

            const int size = 24;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            var pixels = new Color[size * size];
            float cx = (size - 1) * 0.5f;
            float cy = (size - 1) * 0.5f;
            float rSq = (size * 0.48f) * (size * 0.48f);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - cx;
                    float dy = y - cy;
                    pixels[y * size + x] = (dx * dx + dy * dy) <= rSq ? Color.white : Color.clear;
                }
            }

            tex.SetPixels(pixels);
            tex.Apply(false, true);
            _shipRoleDotSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f);
            _shipRoleDotSprite.name = "ShipRoleDot";
            return _shipRoleDotSprite;
        }

        /// <summary>
        /// Builds a layered planet blip under <see cref="minimapContent"/>: orbit ring, level dots,
        /// empty disc that fills with team color as population grows, and a population label.
        /// Ring radius matches the gem-moon / ship orbit centerline.
        /// </summary>
        /// <param name="p">Planet (or home) anchor with team, level, and population.</param>
        /// <param name="color">Team tint, or neutral grey / gold when unowned.</param>
        /// <param name="size">Planet disc diameter in minimap UI pixels (includes sizeScaleFactor).</param>
        /// <param name="worldToMinimapScale">World→UI scale used for blip <em>positions</em> (no sizeScaleFactor).</param>
        private RectTransform CreatePlanetBlip(MinimapBlipAnchor p, Color color, float size, float worldToMinimapScale)
        {
            if (minimapContent == null || p == null) return null;

            // --- Root blip (positioned later by UpdateBlipPositions) ---
            var go = new GameObject("Blip", typeof(RectTransform));
            go.transform.SetParent(minimapContent, false);
            go.SetActive(false);
            var rt = go.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(size, size);
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);

            // --- Moon / ship orbit ring (behind everything else) ---
            // [TITAN-ORBIT] Same centerline as PlanetOrbitMath / gem moon — not the tight level-dot ring.
            // Ring uses worldToMinimapScale (position scale), not the enlarged planet disc size.
            float planetWorldSize = ResolvePlanetWorldSize(p);
            AddOrUpdatePlanetOrbitRing(rt, planetWorldSize, worldToMinimapScale, p.PlanetId);

            // --- Level dots (small circles just outside the planet fill) ---
            var dotsGo = new GameObject("LevelDots", typeof(RectTransform));
            dotsGo.transform.SetParent(rt, false);
            var dotsRect = dotsGo.GetComponent<RectTransform>();
            dotsRect.anchorMin = Vector2.zero;
            dotsRect.anchorMax = Vector2.one;
            dotsRect.offsetMin = Vector2.zero;
            dotsRect.offsetMax = Vector2.zero;
            AddLevelDotsToContainer(
                dotsRect, p.PlanetLevel, size, color, p.DefenseTurretBuiltMask,
                planetWorldSize, worldToMinimapScale);

            // --- Empty interior, then team-color troop fill rising from the bottom ---
            AddPlanetDiscLayer(rt, "PlanetInterior", GetPlanetDiscFillSprite(), PlanetEmptyInterior, filled: false);
            Image troopFill = AddPlanetDiscLayer(rt, "PlanetFill", GetPlanetDiscFillSprite(), color, filled: true);
            troopFill.fillAmount = ResolvePlanetPopulationFillAmount(p);
            AddPlanetDiscLayer(rt, "PlanetOutline", GetPlanetDiscOutlineSprite(), color, filled: false);

            // --- Population text (auto-sized inside the disc) ---
            var textGo = new GameObject("PopulationText", typeof(RectTransform));
            textGo.transform.SetParent(rt, false);
            var textRect = textGo.GetComponent<RectTransform>();
            textRect.anchorMin = new Vector2(0.5f, 0.5f);
            textRect.anchorMax = new Vector2(0.5f, 0.5f);
            textRect.pivot = new Vector2(0.5f, 0.5f);
            textRect.anchoredPosition = Vector2.zero;
            var tmp = textGo.AddComponent<TextMeshProUGUI>();
            tmp.text = p.Population.ToString();
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = Color.white;
            tmp.raycastTarget = false;
            ApplyPlanetPopulationTextLayout(tmp, size);

            // Invisible pad so the player can hover the disc and read the planet world name.
            MinimapPlanetHoverTip.AttachToPlanetBlip(rt, p, size);

            return rt;
        }

        /// <summary>
        /// Planet uniform scale used for moon orbit math — same value as
        /// <see cref="MinimapEcsEntitySync"/> passes into <c>GetMoonOrbitOffset</c>.
        /// </summary>
        private static float ResolvePlanetWorldSize(MinimapBlipAnchor p)
        {
            if (p == null) return 1f;
            // Prefer ECS BodySize — hybrid planet proxy roots are unit-scale now; blip
            // anchors still store diameter in BodySize from MinimapEcsEntitySync.
            if (p.BodySize >= 0.1f)
                return p.BodySize;
            float fromScale = (p.transform.localScale.x + p.transform.localScale.y + p.transform.localScale.z) / 3f;
            return Mathf.Max(0.25f, fromScale);
        }

        /// <summary>
        /// UI diameter (pixels) of the moon-orbit ring so its path matches the moon blip position.
        /// Uses world orbit centerline × <paramref name="worldToMinimapScale"/> — the same scale as
        /// blip positions — not the enlarged planet disc (<c>sizeScaleFactor</c>).
        /// </summary>
        /// <param name="planetWorldSize">Planet <c>LocalTransform.Scale</c> / BodySize (world units).</param>
        /// <param name="worldToMinimapScale">displaySize / (minimapRadius × 2).</param>
        /// <returns>Ring Image sizeDelta (diameter) in minimap pixels.</returns>
        private static float GetPlanetOrbitRingBlipDiameter(float planetWorldSize, float worldToMinimapScale)
        {
            // --- Match moon blip distance from planet ---
            // World moon offset length ≈ centerWorld from PlanetOrbitMath.GetRingRadiiWorld.
            // Minimap positions: uiDelta = worldDelta * worldToMinimapScale (no sizeScaleFactor).
            // Intentional: planet fill is enlarged for readability; the orbit ring is not.
            PlanetOrbitMath.GetRingRadiiWorld(
                Mathf.Max(0.01f, planetWorldSize),
                1,
                out _,
                out _,
                out float centerWorld);
            // Stroke centerline sits slightly inside the texture edge (see BlipType.Ring) —
            // scale sizeDelta so that centerline lands on centerWorld * worldToMinimapScale.
            const float ringTexHalf = 128f;       // CreateBlipSprite(256) → half = 128
            const float ringTexMid = 128f - 1.5f; // matches midRadius in Ring pixel gen
            float centerlineScale = ringTexHalf / ringTexMid;
            float diameter = 2f * centerWorld * Mathf.Max(0.0001f, worldToMinimapScale) * centerlineScale;
            return Mathf.Max(4f, diameter);
        }

        /// <summary>
        /// World-space outer lip of the moon-orbit ring. The minimap keeps the planet blip
        /// alive until the player is farther than the radar radius plus this reach, so the
        /// arc is visible before the planet disc enters the circle.
        /// </summary>
        float GetPlanetOrbitRingOuterRadiusWorld(MinimapBlipAnchor planet)
        {
            PlanetOrbitMath.GetRingRadiiWorld(
                Mathf.Max(0.01f, ResolvePlanetWorldSize(planet)),
                1,
                out _,
                out float outerWorld,
                out _);
            return outerWorld;
        }

        /// <summary>
        /// Creates or refreshes the thin OrbitRing child under a planet blip.
        /// Drawn behind LevelDots / PlanetFill. RGB always matches the world orbit ring
        /// via <see cref="PlanetOrbitRingOccupancy"/> (idle white, or locked-in teams).
        /// Radius follows the gem-moon orbit centerline in UI space.
        /// </summary>
        /// <param name="planetBlipRoot">Root RectTransform of the planet blip hierarchy.</param>
        /// <param name="planetWorldSize">Planet world scale for <see cref="PlanetOrbitMath"/>.</param>
        /// <param name="worldToMinimapScale">Same scale used to project moon/planet positions.</param>
        /// <param name="planetId">Stable planet id for occupancy lookup (0 = shared idle tint).</param>
        private void AddOrUpdatePlanetOrbitRing(
            RectTransform planetBlipRoot,
            float planetWorldSize,
            float worldToMinimapScale,
            int planetId)
        {
            if (planetBlipRoot == null) return;

            // --- Resolve / create OrbitRing child ---
            Transform ringTf = planetBlipRoot.Find("OrbitRing");
            RectTransform ringRt;
            Image ringImg;
            if (ringTf == null)
            {
                var ringGo = new GameObject("OrbitRing", typeof(RectTransform));
                ringGo.transform.SetParent(planetBlipRoot, false);
                ringRt = ringGo.GetComponent<RectTransform>();
                // Centered on the planet; sizeDelta is the ring diameter (through the moon path).
                ringRt.anchorMin = new Vector2(0.5f, 0.5f);
                ringRt.anchorMax = new Vector2(0.5f, 0.5f);
                ringRt.pivot = new Vector2(0.5f, 0.5f);
                ringRt.anchoredPosition = Vector2.zero;
                ringImg = ringGo.AddComponent<Image>();
                ringImg.sprite = GetMinimapOrbitRingSprite();
                ringImg.type = Image.Type.Simple;
                ringImg.raycastTarget = false;
                // [UNITY] First sibling draws behind later siblings under the same parent.
                ringGo.transform.SetAsFirstSibling();
            }
            else
            {
                ringRt = ringTf as RectTransform;
                ringImg = ringTf.GetComponent<Image>();
                if (ringRt == null || ringImg == null) return;
                // Hot-reload / thickness tweak: refresh sprite if an older thick ring is cached.
                if (ringImg.sprite == null || ringImg.sprite.name != "MinimapOrbitRing_v3")
                    ringImg.sprite = GetMinimapOrbitRingSprite();
                ringTf.SetAsFirstSibling();
            }

            // --- Size + occupancy / planet tint ---
            float ringDiameter = GetPlanetOrbitRingBlipDiameter(planetWorldSize, worldToMinimapScale);
            ringRt.sizeDelta = new Vector2(ringDiameter, ringDiameter);
            ApplyPlanetOrbitRingOccupancyTint(ringImg, planetId);
        }

        /// <summary>
        /// Tints a planet's minimap orbit ring with the same RGB as the world ring
        /// (idle white, or locked-in team colors, including the multi-team cycle).
        /// </summary>
        void ApplyPlanetOrbitRingOccupancyTint(Image ringImg, int planetId)
        {
            if (ringImg == null)
                return;

            Color ringColor = PlanetOrbitRingOccupancy.ResolveRingTint(planetId);
            ringColor.a = planetOrbitRingAlpha;
            ringImg.color = ringColor;
        }

        /// <summary>
        /// Finds the OrbitRing child and applies the shared occupancy tint.
        /// Used when planet blip layout is stable so the cycle still animates.
        /// </summary>
        void ApplyPlanetOrbitRingOccupancyTint(RectTransform planetBlipRoot, int planetId)
        {
            if (planetBlipRoot == null)
                return;
            Transform ringTf = planetBlipRoot.Find("OrbitRing");
            if (ringTf == null)
                return;
            ApplyPlanetOrbitRingOccupancyTint(ringTf.GetComponent<Image>(), planetId);
        }

        /// <summary>
        /// Cached thin-ring sprite shared by all planet orbit rings (white, tinted by Image.color).
        /// </summary>
        private Sprite _minimapOrbitRingSpriteCache;

        /// <summary>Shared solid disc used as the empty interior and the troop fill mask.</summary>
        private Sprite _planetDiscFillSpriteCache;

        /// <summary>Shared rim so a planet with zero troops still reads as a circle.</summary>
        private Sprite _planetDiscOutlineSpriteCache;

        const string PlanetDiscFillSpriteName = "PlanetDiscFill_v1";
        const string PlanetDiscOutlineSpriteName = "PlanetDiscOutline_v1";

        /// <summary>
        /// Dark void inside the planet disc. Team color is the rim and the rising troop fill,
        /// so zero population stays an empty circle.
        /// </summary>
        static readonly Color PlanetEmptyInterior = new Color(0.04f, 0.05f, 0.07f, 0.95f);

        /// <summary>
        /// Returns a high-resolution thin annulus sprite for planet orbit rings on the minimap.
        /// Generated once and reused; RGB is white so Image.color supplies the team tint.
        /// </summary>
        private Sprite GetMinimapOrbitRingSprite()
        {
            // v3 = medium-thin stroke; recreate if an older cache is still hanging around in Play Mode.
            if (_minimapOrbitRingSpriteCache != null && _minimapOrbitRingSpriteCache.name == "MinimapOrbitRing_v3")
                return _minimapOrbitRingSpriteCache;
            _minimapOrbitRingSpriteCache = CreateBlipSprite(256, BlipType.Ring);
            if (_minimapOrbitRingSpriteCache != null)
                _minimapOrbitRingSpriteCache.name = "MinimapOrbitRing_v3";
            return _minimapOrbitRingSpriteCache;
        }

        /// <summary>Single-line population label: shrinks font to fit inside the planet, no wrapping.</summary>
        private static void ApplyPlanetPopulationTextLayout(TextMeshProUGUI tmp, float size)
        {
            if (tmp == null) return;
            float box = Mathf.Max(8f, size * 0.82f);
            tmp.rectTransform.sizeDelta = new Vector2(box, box);
            tmp.enableWordWrapping = false;
            tmp.enableAutoSizing = true;
            tmp.fontSizeMin = 6f;
            tmp.fontSizeMax = Mathf.Max(8f, size * 0.52f);
            tmp.overflowMode = TextOverflowModes.Overflow;
        }

        private Sprite _minimapLevelDotFilledSpriteCache;
        private Sprite _minimapLevelDotRingSpriteCache;

        /// <summary>Filled disc — planetary defense slot with an active turret.</summary>
        private Sprite GetMinimapLevelDotFilledSprite()
        {
            if (_minimapLevelDotFilledSpriteCache != null) return _minimapLevelDotFilledSpriteCache;
            _minimapLevelDotFilledSpriteCache = CreateBlipSprite(24, BlipType.Circle);
            if (_minimapLevelDotFilledSpriteCache != null)
                _minimapLevelDotFilledSpriteCache.name = "MinimapLevelDotFilled";
            return _minimapLevelDotFilledSpriteCache;
        }

        /// <summary>Hollow ring — empty planetary defense pad (no turret yet).</summary>
        private Sprite GetMinimapLevelDotRingSprite()
        {
            if (_minimapLevelDotRingSpriteCache != null) return _minimapLevelDotRingSpriteCache;
            _minimapLevelDotRingSpriteCache = CreateBlipSprite(24, BlipType.Ring);
            if (_minimapLevelDotRingSpriteCache != null)
                _minimapLevelDotRingSpriteCache.name = "MinimapLevelDotRing";
            return _minimapLevelDotRingSpriteCache;
        }

        private void AddLevelDotsToContainer(
            RectTransform container,
            int level,
            float blipSize,
            Color teamColor,
            byte defenseTurretBuiltMask,
            float planetWorldSize,
            float worldToMinimapScale)
        {
            if (container == null || level < 1) return;
            Sprite filled = GetMinimapLevelDotFilledSprite();
            Sprite ring = GetMinimapLevelDotRingSprite();
            if (filled == null || ring == null) return;

            for (int i = 0; i < level; i++)
            {
                var dotGo = new GameObject("LevelDot" + i, typeof(RectTransform));
                dotGo.transform.SetParent(container, false);
                var dotRect = dotGo.GetComponent<RectTransform>();
                dotRect.anchorMin = new Vector2(0.5f, 0.5f);
                dotRect.anchorMax = new Vector2(0.5f, 0.5f);
                dotRect.pivot = new Vector2(0.5f, 0.5f);
                var img = dotGo.AddComponent<Image>();
                bool hasTurret = (defenseTurretBuiltMask & (1 << i)) != 0;
                img.sprite = hasTurret ? filled : ring;
                img.type = Image.Type.Simple;
                img.color = teamColor;
                img.raycastTarget = false;
            }

            LayoutLevelDots(
                container, level, blipSize, teamColor, defenseTurretBuiltMask,
                planetWorldSize, worldToMinimapScale);
        }

        /// <summary>
        /// Positions defense/level dots at the same ring as world pads:
        /// <see cref="PlanetaryDefenseMath.GetSlotRingRadiusWorld"/> × position scale
        /// (midpoint surface↔orbit), not the enlarged planet-fill rim.
        /// Filled = turret built; ring = empty pad.
        /// </summary>
        private void LayoutLevelDots(
            RectTransform container,
            int level,
            float blipSize,
            Color teamColor,
            byte defenseTurretBuiltMask,
            float planetWorldSize,
            float worldToMinimapScale)
        {
            if (container == null || level < 1) return;
            // Dot size still scales with the (enlarged) planet disc for readability.
            float dotSize = Mathf.Max(3f, Mathf.Round(blipSize * 0.12f));
            // [TITAN-ORBIT] Match world pad radius — same formula as PlanetaryDefenseVisualDriver.
            float slotRadiusWorld = PlanetaryDefenseMath.GetSlotRingRadiusWorld(
                Mathf.Max(0.01f, planetWorldSize), level);
            float orbitR = slotRadiusWorld * Mathf.Max(0.0001f, worldToMinimapScale);
            // Keep dots readable if the planet disc is huge vs the true ring (rare).
            orbitR = Mathf.Max(orbitR, dotSize);
            Sprite filled = GetMinimapLevelDotFilledSprite();
            Sprite ring = GetMinimapLevelDotRingSprite();

            for (int i = 0; i < level; i++)
            {
                var dotRect = container.GetChild(i) as RectTransform;
                if (dotRect == null) continue;
                dotRect.sizeDelta = new Vector2(dotSize, dotSize);
                // Same even-ring angles as world defense pads (index 0 = +Z / UI +Y).
                float angle = PlanetaryDefenseMath.GetEvenRingSlotAngle(i, level);
                float x = orbitR * Mathf.Cos(angle);
                float y = orbitR * Mathf.Sin(angle);
                dotRect.anchoredPosition = new Vector2(Mathf.Round(x), Mathf.Round(y));
                if (dotRect.GetComponent<Image>() is Image img)
                {
                    bool hasTurret = (defenseTurretBuiltMask & (1 << i)) != 0;
                    if (filled != null && ring != null)
                        img.sprite = hasTurret ? filled : ring;
                    img.color = teamColor;
                }
            }
        }

        /// <summary>
        /// Refreshes planet blip layout when size, population, level, or team color changes.
        /// Also keeps the moon-orbit ring sized/tinted to the gem-moon path (position scale).
        /// Cache hits still rewrite PlanetFill so a leftover death-picker dim cannot stick.
        /// </summary>
        private void UpdatePlanetBlip(
            RectTransform blipRt,
            MinimapBlipAnchor p,
            Color color,
            float size,
            float worldToMinimapScale)
        {
            if (blipRt == null || p == null) return;

            // --- Quantize size so float jitter does not rebuild sprites every frame ---
            const float sizeQuantStep = 0.5f;
            float qSize = Mathf.Round(size / sizeQuantStep) * sizeQuantStep;
            // Quantize position-scale too — ring radius uses this, not the enlarged disc size.
            float qWorldScale = Mathf.Round(worldToMinimapScale * 1000f) / 1000f;
            int pop = p.Population;
            int level = p.PlanetLevel;
            byte turretMask = p.DefenseTurretBuiltMask;
            Color32 c32 = color;

            if (planetBlipLayoutState.TryGetValue(p.transform, out var prev) &&
                Mathf.Approximately(prev.QuantizedSize, qSize) &&
                Mathf.Approximately(prev.QuantizedWorldToMinimapScale, qWorldScale) &&
                prev.Population == pop &&
                prev.Level == level &&
                prev.DefenseTurretBuiltMask == turretMask &&
                prev.Color.r == c32.r && prev.Color.g == c32.g && prev.Color.b == c32.b && prev.Color.a == c32.a)
            {
                // Layout is stable — skip sprite rebuilds. Still rewrite the troop gauge so a
                // leftover death-picker dim cannot stick, and a connection-bonus cap change
                // still moves the fill while population itself is unchanged.
                ApplyPlanetTroopFill(blipRt, p, color);

                // Orbit ring still retints every frame so multi-team cycles animate.
                ApplyPlanetOrbitRingOccupancyTint(blipRt, p.PlanetId);
                MinimapPlanetHoverTip.AttachToPlanetBlip(blipRt, p, qSize);
                return;
            }

            planetBlipLayoutState[p.transform] = new PlanetBlipLayoutState
            {
                QuantizedSize = qSize,
                QuantizedWorldToMinimapScale = qWorldScale,
                Population = pop,
                Level = level,
                DefenseTurretBuiltMask = turretMask,
                Color = c32
            };

            // --- Root + orbit ring (ring follows moon path; disc may be larger for readability) ---
            blipRt.sizeDelta = new Vector2(qSize, qSize);
            float planetWorldSize = ResolvePlanetWorldSize(p);
            AddOrUpdatePlanetOrbitRing(blipRt, planetWorldSize, worldToMinimapScale, p.PlanetId);

            // --- Empty disc + troop gauge (team color rises with population / cap) ---
            ApplyPlanetTroopFill(blipRt, p, color);

            // --- Population label ---
            var textGo = blipRt.Find("PopulationText");
            if (textGo != null && textGo.GetComponent<TextMeshProUGUI>() is TextMeshProUGUI tmp)
            {
                tmp.text = pop.ToString();
                ApplyPlanetPopulationTextLayout(tmp, qSize);
            }

            // Keep the hover pad sized/bound if layout rebuilt after a zoom or population change.
            MinimapPlanetHoverTip.AttachToPlanetBlip(blipRt, p, qSize);

            // --- Defense dots at world pad radius (ring = empty, filled = turret) ---
            var dotsGo = blipRt.Find("LevelDots");
            if (dotsGo != null)
            {
                int needed = level;
                var dotsRect = dotsGo.GetComponent<RectTransform>();
                if (needed < 1)
                {
                    ClearLevelDotsChildrenImmediate(dotsGo.transform);
                }
                else if (dotsGo.childCount != needed)
                {
                    ClearLevelDotsChildrenImmediate(dotsGo.transform);
                    AddLevelDotsToContainer(
                        dotsRect, needed, qSize, color, turretMask,
                        planetWorldSize, worldToMinimapScale);
                }
                else
                {
                    LayoutLevelDots(
                        dotsRect, needed, qSize, color, turretMask,
                        planetWorldSize, worldToMinimapScale);
                }
            }
        }

        /// <summary>Deferred Destroy would leave stale children until end of frame and duplicate dots on rebuild.</summary>
        private static void ClearLevelDotsChildrenImmediate(Transform dotsGo)
        {
            if (dotsGo == null) return;
            while (dotsGo.childCount > 0)
                Object.DestroyImmediate(dotsGo.GetChild(0).gameObject);
        }

        /// <summary>
        /// Ensure asteroid blips exist. Size is updated every frame in the main blip loop when scale changes (respawn, etc.).
        /// </summary>
        private void UpdateGemMoonBlips(Vector3 playerPos, float worldToMinimapScale)
        {
            foreach (var moon in cachedGemMoons)
            {
                if (moon == null) continue;

                Transform moonTransform = moon.transform;
                Vector3 worldPos = moonTransform.position;
                GetToroidalDelta(playerPos, worldPos, out float dx, out float dz);

                float dist = Mathf.Sqrt(dx * dx + dz * dz);
                bool isOutsideVisibleArea = dist > minimapRadius;
                bool isHome = moon.IsHomePlanet;
                TeamId team = moon.Team;

                Color moonBlipColor = team == TeamId.None
                    ? (isHome ? Color.Lerp(moonColor, homePlanetColor, 0.35f) : moonColor)
                    : GetTeamColor(team);
                float moonBlipSize = GetGemMoonBlipSize(moon, worldToMinimapScale);

                if (isOutsideVisibleArea)
                {
                    if (blips.ContainsKey(moonTransform))
                        blips[moonTransform].gameObject.SetActive(false);
                    RemoveShipEdgeMarker(moonTransform);
                }
                else
                {
                    if (blips.ContainsKey(moonTransform))
                    {
                        blips[moonTransform].gameObject.SetActive(true);
                        UpdateBlip(moonTransform, moonBlipColor, moonBlipSize);
                    }
                    else
                    {
                        EnsureBlip(moonTransform, () => CreateBlip(moonBlipColor, moonBlipSize, BlipType.Circle));
                    }
                }
            }
        }

        private float GetGemMoonBlipSize(MinimapBlipAnchor moon, float worldToMinimapScale)
        {
            float physicalSize = moon.MoonVisualSize > 0f
                ? moon.MoonVisualSize
                : (moon.transform.localScale.x + moon.transform.localScale.y + moon.transform.localScale.z) / 3f;

            return Mathf.Max(
                moonBlipMinSize,
                physicalSize * worldToMinimapScale * sizeScaleFactor * moonBlipScaleFactor);
        }

        private void EnsureAsteroidBlips(float worldToMinimapScale)
        {
            if (cachedAsteroids == null || cachedAsteroids.Length == 0)
                return;

            int maxAsteroids = isExpanded ? int.MaxValue : MaxAsteroidBlips;
            int created = 0;

            foreach (var a in cachedAsteroids)
            {
                if (a == null || a.IsDestroyed)
                    continue;

                if (blips.ContainsKey(a.transform))
                    continue;

                // Respect the same cap as before, but only when initially creating blips.
                if (created >= maxAsteroids)
                    break;

                created++;

                // Match blip size to world size: same mapping as planets/home (world units → pixels).
                float physicalSize = (a.transform.localScale.x + a.transform.localScale.y + a.transform.localScale.z) / 3f;
                float asteroidBlipSize = physicalSize * worldToMinimapScale * sizeScaleFactor * asteroidBlipScaleFactor;

                EnsureBlip(a.transform, () => CreateBlip(asteroidColor, asteroidBlipSize, BlipType.Irregular));
            }
        }

        /// <summary>
        /// Builds a white UGUI sprite for one <see cref="BlipType"/>. Image.color tints it
        /// to the team / body color. Called once per newly created blip (not every frame).
        /// </summary>
        /// <param name="size">Requested pixel size; textures are at least 32 (64 for discs).</param>
        /// <param name="blipType">Which silhouette to stamp (ShipSquare X, solid MegaTriangle, Circle, …).</param>
        private Sprite CreateBlipSprite(int size, BlipType blipType)
        {
            // --- Texture resolution ---
            int textureSize = Mathf.Max(size, 32); // Minimum size for quality
            if (blipType == BlipType.Circle)
                textureSize = Mathf.Max(textureSize, 64); // Planet discs: extra resolution for smooth edges when scaled
            Texture2D texture = new Texture2D(textureSize, textureSize, TextureFormat.RGBA32, false);
            texture.filterMode = FilterMode.Bilinear;
            
            Color[] pixels = new Color[textureSize * textureSize];
            float centerX = textureSize / 2f;
            float centerY = textureSize / 2f;
            
            switch (blipType)
            {
                case BlipType.Circle:
                {
                    // Anti-aliased disc (soft edge)
                    float radius = textureSize / 2f - 1f;
                    float aa = Mathf.Max(1f, textureSize * 0.02f);
                    for (int y = 0; y < textureSize; y++)
                    {
                        for (int x = 0; x < textureSize; x++)
                        {
                            float dx = x - centerX;
                            float dy = y - centerY;
                            float dist = Mathf.Sqrt(dx * dx + dy * dy);
                            float alpha;
                            if (dist <= radius - aa)
                                alpha = 1f;
                            else if (dist < radius + aa)
                                alpha = 1f - Mathf.SmoothStep(radius - aa, radius + aa, dist);
                            else
                                alpha = 0f;
                            pixels[y * textureSize + x] = new Color(1f, 1f, 1f, alpha);
                        }
                    }
                    break;
                }
                    
                case BlipType.Capsule:
                {
                    // Create a capsule/ellipse sprite (wider than tall)
                    float radiusX = textureSize / 2f - 1f;
                    float radiusY = radiusX * 0.5f; // Make it half as tall as wide
                    for (int y = 0; y < textureSize; y++)
                    {
                        for (int x = 0; x < textureSize; x++)
                        {
                            float dx = (x - centerX) / radiusX;
                            float dy = (y - centerY) / radiusY;
                            float dist = Mathf.Sqrt(dx * dx + dy * dy);
                            if (dist <= 1f)
                            {
                                pixels[y * textureSize + x] = Color.white;
                            }
                            else
                            {
                                pixels[y * textureSize + x] = Color.clear;
                            }
                        }
                    }
                    break;
                }
                    
                case BlipType.Triangle:
                {
                    // Slightly tall, directional triangle so the tip indicates forward
                    float height = textureSize * 0.8f;
                    float halfBase = textureSize * 0.24f;
                    Vector2 p1 = new Vector2(centerX, centerY + height * 0.5f);          // Sharp tip
                    Vector2 p2 = new Vector2(centerX - halfBase, centerY - height * 0.5f); // Left base
                    Vector2 p3 = new Vector2(centerX + halfBase, centerY - height * 0.5f); // Right base
                    for (int y = 0; y < textureSize; y++)
                    {
                        for (int x = 0; x < textureSize; x++)
                        {
                            Vector2 p = new Vector2(x, y);
                            float d1 = Sign(p, p1, p2);
                            float d2 = Sign(p, p2, p3);
                            float d3 = Sign(p, p3, p1);
                            bool hasNeg = (d1 < 0) || (d2 < 0) || (d3 < 0);
                            bool hasPos = (d1 > 0) || (d2 > 0) || (d3 > 0);
                            bool inside = !(hasNeg && hasPos);
                            pixels[y * textureSize + x] = inside ? Color.white : Color.clear;
                        }
                    }
                    break;
                }

                case BlipType.Cross:
                {
                    float halfStroke = Mathf.Max(1.25f, textureSize * 0.13f);
                    float invSqrt2 = 0.70710678f;
                    for (int y = 0; y < textureSize; y++)
                    {
                        for (int x = 0; x < textureSize; x++)
                        {
                            float dx = x - centerX;
                            float dy = y - centerY;
                            float d1 = Mathf.Abs(dx - dy) * invSqrt2;
                            float d2 = Mathf.Abs(dx + dy) * invSqrt2;
                            bool inside = d1 < halfStroke || d2 < halfStroke;
                            pixels[y * textureSize + x] = inside ? Color.white : Color.clear;
                        }
                    }
                    break;
                }

                case BlipType.ShipSquareCross:
                {
                    // Team-colored X. Troops are the hairline under the icon, so the stroke
                    // stays thick enough to read on the dark radar without a backing square.
                    GetShipSquareEdges(textureSize, out float outerMin, out float outerMax, out _, out _);
                    float halfStroke = Mathf.Max(1f, textureSize * 0.10f);
                    float invSqrt2 = 0.70710678f;
                    float aa = Mathf.Max(0.75f, textureSize * 0.04f);
                    for (int y = 0; y < textureSize; y++)
                    {
                        for (int x = 0; x < textureSize; x++)
                        {
                            float dx = x - centerX;
                            float dy = y - centerY;
                            float d1 = Mathf.Abs(dx - dy) * invSqrt2;
                            float d2 = Mathf.Abs(dx + dy) * invSqrt2;
                            float crossOutside = Mathf.Min(d1, d2) - halfStroke;
                            float boxOutside = OutsideAabb(x, y, outerMin, outerMax);
                            float crossAlpha = crossOutside <= 0f
                                ? 1f
                                : (crossOutside < aa ? 1f - Mathf.SmoothStep(0f, aa, crossOutside) : 0f);
                            float boxAlpha = boxOutside <= 0f
                                ? 1f
                                : (boxOutside < aa ? 1f - Mathf.SmoothStep(0f, aa, boxOutside) : 0f);
                            pixels[y * textureSize + x] = new Color(1f, 1f, 1f, crossAlpha * boxAlpha);
                        }
                    }
                    break;
                }

                case BlipType.MegaTriangle:
                {
                    // --- Solid point-up triangle (MEGA / Titan mark) ---
                    // [TITAN-ORBIT] Filled with the ship team color via Image.color.
                    // Troops are the hairline under the icon, not a fill inside the triangle.
                    // Regular ships are an X; asteroids are a diamond; planets are a disc.
                    GetMegaTriangleVerts(textureSize, out Vector2 tip, out Vector2 left, out Vector2 right);
                    float aa = Mathf.Max(0.75f, textureSize * 0.04f);
                    for (int y = 0; y < textureSize; y++)
                    {
                        for (int x = 0; x < textureSize; x++)
                        {
                            Vector2 p = new Vector2(x, y);
                            bool inside = PointInTriangle(p, tip, left, right);
                            float alpha = 1f;
                            if (!inside)
                            {
                                float edge = Mathf.Min(
                                    DistToSegment(p, tip, left),
                                    DistToSegment(p, left, right),
                                    DistToSegment(p, right, tip));
                                alpha = edge < aa ? 1f - Mathf.SmoothStep(0f, aa, edge) : 0f;
                            }
                            pixels[y * textureSize + x] = new Color(1f, 1f, 1f, alpha);
                        }
                    }
                    break;
                }
                    
                case BlipType.Irregular:
                {
                    // Diamond/rhombus shape for asteroids - clear and compact on minimap
                    float halfW = textureSize / 2f - 0.5f;
                    float halfH = textureSize / 2f - 0.5f;
                    for (int y = 0; y < textureSize; y++)
                    {
                        for (int x = 0; x < textureSize; x++)
                        {
                            float nx = (x - centerX) / halfW;
                            float ny = (y - centerY) / halfH;
                            // Diamond: |nx| + |ny| <= 1
                            if (Mathf.Abs(nx) + Mathf.Abs(ny) <= 1f)
                            {
                                pixels[y * textureSize + x] = Color.white;
                            }
                            else
                            {
                                pixels[y * textureSize + x] = Color.clear;
                            }
                        }
                    }
                    break;
                }
                    
                case BlipType.Bullseye:
                {
                    // Bullseye: circle within a circle, two-tone
                    float outerRadius = textureSize / 2f - 1f;
                    float innerRadius = outerRadius * 0.5f; // Inner circle is half the size
                    
                    for (int y = 0; y < textureSize; y++)
                    {
                        for (int x = 0; x < textureSize; x++)
                        {
                            float dx = x - centerX;
                            float dy = y - centerY;
                            float dist = Mathf.Sqrt(dx * dx + dy * dy);
                            
                            if (dist <= outerRadius)
                            {
                                // Outer circle - use white (will be tinted by color)
                                if (dist <= innerRadius)
                                {
                                    // Inner circle - slightly brighter
                                    pixels[y * textureSize + x] = Color.white;
                                }
                                else
                                {
                                    // Outer ring - slightly dimmer for contrast
                                    pixels[y * textureSize + x] = new Color(0.7f, 0.7f, 0.7f, 1f);
                                }
                            }
                            else
                            {
                                pixels[y * textureSize + x] = Color.clear;
                            }
                        }
                    }
                    break;
                }

                case BlipType.Ring:
                {
                    // Thin anti-aliased annulus for planet moon-orbit path on the minimap.
                    // Stroke is centered near the outer edge so Image sizeDelta ≈ orbit diameter
                    // (centerline through the moon). Slightly thicker than a hairline for readability.
                    float midRadius = textureSize * 0.5f - 1.5f;
                    float halfStroke = Mathf.Max(1.1f, textureSize * 0.008f); // ~2px @ 256
                    float aa = Mathf.Max(0.9f, textureSize * 0.007f);
                    for (int y = 0; y < textureSize; y++)
                    {
                        for (int x = 0; x < textureSize; x++)
                        {
                            float dx = x - centerX;
                            float dy = y - centerY;
                            float dist = Mathf.Sqrt(dx * dx + dy * dy);
                            float outside = Mathf.Abs(dist - midRadius) - halfStroke;
                            float alpha;
                            if (outside <= 0f)
                                alpha = 1f;
                            else if (outside < aa)
                                alpha = 1f - Mathf.SmoothStep(0f, aa, outside);
                            else
                                alpha = 0f;
                            pixels[y * textureSize + x] = new Color(1f, 1f, 1f, alpha);
                        }
                    }
                    break;
                }

                case BlipType.PlanetDiscOutline:
                {
                    // Disc rim thick enough to read on a small minimap planet.
                    // Troop fill uses the solid Circle sprite inside this stroke.
                    float outer = textureSize * 0.5f - 1f;
                    float stroke = Mathf.Max(2.5f, textureSize * 0.11f);
                    float inner = Mathf.Max(1f, outer - stroke);
                    float aa = Mathf.Max(0.75f, textureSize * 0.03f);
                    for (int y = 0; y < textureSize; y++)
                    {
                        for (int x = 0; x < textureSize; x++)
                        {
                            float dx = x - centerX;
                            float dy = y - centerY;
                            float dist = Mathf.Sqrt(dx * dx + dy * dy);
                            float outside = Mathf.Max(dist - outer, inner - dist);
                            float alpha;
                            if (outside <= 0f)
                                alpha = 1f;
                            else if (outside < aa)
                                alpha = 1f - Mathf.SmoothStep(0f, aa, outside);
                            else
                                alpha = 0f;
                            pixels[y * textureSize + x] = new Color(1f, 1f, 1f, alpha);
                        }
                    }
                    break;
                }
            }
            
            texture.SetPixels(pixels);
            texture.Apply();
            
            string spriteName = "BlipSprite";
            switch (blipType)
            {
                case BlipType.Circle: spriteName = "Circle"; break;
                case BlipType.Capsule: spriteName = "Capsule"; break;
                case BlipType.Triangle: spriteName = "Triangle"; break;
                case BlipType.Cross: spriteName = "Cross"; break;
                case BlipType.ShipSquareCross: spriteName = "ShipSquareCross"; break;
                case BlipType.MegaTriangle: spriteName = "MegaTriangle"; break;
                case BlipType.Irregular: spriteName = "Irregular"; break;
                case BlipType.Bullseye: spriteName = "Bullseye"; break;
                case BlipType.Ring: spriteName = "Ring"; break;
                case BlipType.PlanetDiscOutline: spriteName = "PlanetDiscOutline"; break;
            }
            
            Sprite sprite = Sprite.Create(texture, new Rect(0, 0, textureSize, textureSize), new Vector2(0.5f, 0.5f), 100f);
            sprite.name = spriteName;
            
            return sprite;
        }

        private Color GetTeamColor(TeamId team) => team.ToColor();

        private Color GetEnemyColor(TeamId team)
        {
            Color c = GetTeamColor(team);
            return new Color(c.r * 0.7f, c.g * 0.7f, c.b * 0.7f);
        }
        
        private void RemoveShipEdgeMarker(Transform shipTransform)
        {
            if (shipTransform == null || !edgeMarkers.ContainsKey(shipTransform)) return;
            var rt = edgeMarkers[shipTransform];
            if (rt != null) Destroy(rt.gameObject);
            edgeMarkers.Remove(shipTransform);
            edgeMarkerImages.Remove(shipTransform);
            edgeMarkerIsHomePlanet.Remove(shipTransform);
        }

        /// <summary>
        /// Places or refreshes the off-screen arrow for a planet outside the radar circle.
        /// Distance scales the arrow (closer to the rim = larger). Also binds the hover name tip
        /// so the player can still read the family without expanding the map.
        /// </summary>
        /// <param name="planetTransform">World anchor transform (dictionary key).</param>
        /// <param name="dx">Toroidal X delta from the player (world units).</param>
        /// <param name="dz">Toroidal Z delta from the player (world units).</param>
        /// <param name="distance">Toroidal distance used for arrow size falloff.</param>
        /// <param name="isHomePlanet">True for home-world arrows (gold / team tint).</param>
        /// <param name="team">Owning team for tint; None uses the neutral planet colour.</param>
        /// <param name="falloffInnerRadius">Distance where the arrow is largest. Defaults to the radar radius.
        /// Planet markers pass radar radius plus orbit-ring reach so the arrow starts full size
        /// when the ring leaves the circle, not already shrunk.</param>
        private void UpdateEdgeMarker(
            Transform planetTransform,
            float dx,
            float dz,
            float distance,
            bool isHomePlanet,
            TeamId team,
            float falloffInnerRadius = -1f)
        {
            if (edgeMarkerContainer == null) return;
            
            // Calculate angle and position on edge
            float angle = Mathf.Atan2(dz, dx);
            float radius = displaySize / 2f;
            
            // Position on the edge of the circular minimap
            float edgeX = Mathf.Cos(angle) * radius;
            float edgeZ = Mathf.Sin(angle) * radius;
            
            // Get color
            Color markerColor = isHomePlanet 
                ? (team == TeamId.None ? homePlanetColor : GetTeamColor(team))
                : (team == TeamId.None ? planetColor : GetTeamColor(team));
            
            // Closer to the visible edge = bigger, farther = smaller.
            // Orbit rings delay the arrow until the arc has left the circle, so falloff
            // starts at that farther lip instead of the planet-center radar radius.
            float inner = falloffInnerRadius > 0f ? falloffInnerRadius : minimapRadius;
            float span = Mathf.Max(0.01f, maxPlanetDistance - inner);
            float normalizedDistance = Mathf.Clamp01((distance - inner) / span);
            float markerSize = Mathf.Lerp(edgeMarkerMaxSize, edgeMarkerMinSize, normalizedDistance);
            
            // Create or update edge marker
            if (!edgeMarkers.ContainsKey(planetTransform))
            {
                CreateEdgeMarker(planetTransform, edgeX, edgeZ, angle, markerColor, isHomePlanet, markerSize);
            }
            else
            {
                RectTransform markerRect = edgeMarkers[planetTransform];
                if (markerRect != null)
                {
                    markerRect.gameObject.SetActive(true);
                    markerRect.anchoredPosition = new Vector2(edgeX, edgeZ);
                    markerRect.localEulerAngles = new Vector3(0, 0, angle * Mathf.Rad2Deg);
                    markerRect.sizeDelta = new Vector2(markerSize, markerSize);
                    
                    // Update color if team ownership changed
                    if (edgeMarkerImages.TryGetValue(planetTransform, out var img) && img != null)
                    {
                        img.color = markerColor;
                    }

                    // Hot-reload / already-spawned arrows: bind the name tip without recreating the marker.
                    var planetAnchor = planetTransform.GetComponent<MinimapBlipAnchor>();
                    if (planetAnchor != null)
                    {
                        MinimapPlanetHoverTip.AttachToEdgeMarker(markerRect.gameObject, planetAnchor);

                        // Off the radar is where a warning matters most, so the arrow flashes too.
                        UpdateCapitalCrown(
                            markerRect, planetAnchor, markerSize * 0.62f, 0f, angle * Mathf.Rad2Deg);
                        // An ordered planet's arrow turns gold and grows, so pilots know which way to fly.
                        if (img != null && TeamObjectiveFeed.NumberFor(planetAnchor.PlanetId) != 0)
                        {
                            img.color = TeamOrderList.GoalColor;
                            markerRect.sizeDelta *= 1.35f;
                        }

                        if (img != null && MatchAlertFeed.IsUnderAttack(planetAnchor.PlanetId))
                        {
                            float beat = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 9f);
                            // White hot, not red: a red team's arrow has to change color too.
                            img.color = Color.Lerp(markerColor, AttackFlashHotColor, beat);
                            markerRect.sizeDelta *= 1f + 0.25f * beat;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Shared ring-and-dot stamp for the compose Here ping and live dest icons.
        /// Built once; tint comes from each Image's color.
        /// </summary>
        static Sprite GetCommsBullseyeSprite()
        {
            if (s_CommsBullseyeSprite == null)
                s_CommsBullseyeSprite = CreateBullseyeSprite(32);
            return s_CommsBullseyeSprite;
        }

        /// <summary>
        /// Builds a white ring-and-dot stamp for comms dest marks on the map.
        /// Tint comes from <see cref="Image.color"/> on the ping / dest Image.
        /// One-shot at first use — <see cref="GetCommsBullseyeSprite"/> caches it.
        /// </summary>
        /// <param name="textureSize">Square pixel size of the generated sprite.</param>
        /// <returns>New Sprite (cached by <see cref="GetCommsBullseyeSprite"/>).</returns>
        private static Sprite CreateBullseyeSprite(int textureSize)
        {
            // --- Stamp a concentric target ---
            Texture2D texture = new Texture2D(textureSize, textureSize, TextureFormat.RGBA32, false);
            texture.filterMode = FilterMode.Bilinear;

            Color[] pixels = new Color[textureSize * textureSize];
            float centerX = textureSize / 2f;
            float centerY = textureSize / 2f;

            for (int y = 0; y < textureSize; y++)
            {
                for (int x = 0; x < textureSize; x++)
                {
                    float dx = x - centerX;
                    float dy = y - centerY;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);

                    bool isInside = false;

                    // Outer ring, gap, then filled inner disc.
                    float outerRadius = textureSize * 0.45f;
                    float middleRadius = textureSize * 0.3f;
                    float innerRadius = textureSize * 0.15f;

                    if (dist <= outerRadius && dist > middleRadius)
                        isInside = true;
                    else if (dist <= middleRadius && dist > innerRadius)
                        isInside = false;
                    else if (dist <= innerRadius)
                        isInside = true;

                    pixels[y * textureSize + x] = isInside ? Color.white : Color.clear;
                }
            }

            texture.SetPixels(pixels);
            texture.Apply();

            Sprite sprite = Sprite.Create(texture, new Rect(0, 0, textureSize, textureSize), new Vector2(0.5f, 0.5f), 100f);
            sprite.name = "CommsPingBullseye";
            return sprite;
        }
        
        /// <summary>
        /// Builds a new off-screen planet arrow under <see cref="edgeMarkerContainer"/> (outside the mask).
        /// The Image is a raycast target so <see cref="MinimapPlanetHoverTip"/> can name the planet.
        /// </summary>
        private void CreateEdgeMarker(Transform planetTransform, float x, float z, float angle, Color color, bool isHomePlanet, float size)
        {
            GameObject markerObj = new GameObject(isHomePlanet ? "HomePlanetEdgeMarker" : "PlanetEdgeMarker");
            markerObj.transform.SetParent(edgeMarkerContainer, false);
            
            Image img = markerObj.AddComponent<Image>();
            img.color = color;
            // Hover tip needs raycasts; death-picker / comms clicks use Input System bounds, not this Image.
            img.raycastTarget = true;
            
            // Create arrow/pointer sprite (use base size for sprite quality, but scale the rect transform)
            Sprite arrowSprite = CreateArrowSprite(isHomePlanet, (int)edgeMarkerSize);
            img.sprite = arrowSprite;
            
            RectTransform rt = markerObj.GetComponent<RectTransform>();
            rt.sizeDelta = new Vector2(size, size);
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = new Vector2(x, z);
            rt.localEulerAngles = new Vector3(0, 0, angle * Mathf.Rad2Deg);

            // Same world name as the on-map planet disc (off-screen arrows are still that planet).
            var planetAnchor = planetTransform.GetComponent<MinimapBlipAnchor>();
            if (planetAnchor != null)
                MinimapPlanetHoverTip.AttachToEdgeMarker(markerObj, planetAnchor);
            
            edgeMarkers[planetTransform] = rt;
            edgeMarkerImages[planetTransform] = img;
            edgeMarkerIsHomePlanet[planetTransform] = isHomePlanet;
        }
        
        private Sprite CreateArrowSprite(bool isHomePlanet, int textureSize)
        {
            Texture2D texture = new Texture2D(textureSize, textureSize, TextureFormat.RGBA32, false);
            texture.filterMode = FilterMode.Bilinear;
            
            Color[] pixels = new Color[textureSize * textureSize];
            float centerX = textureSize / 2f;
            float centerY = textureSize / 2f;
            
            // Create arrow shape pointing right (will be rotated)
            // Arrow: triangle pointing right with a small circle/hexagon base for home planets
            for (int y = 0; y < textureSize; y++)
            {
                for (int x = 0; x < textureSize; x++)
                {
                    float dx = x - centerX;
                    float dy = y - centerY;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    
                    bool isInside = false;
                    
                    if (isHomePlanet)
                    {
                        // Home planet: circle base with arrow
                        // Circle base (left side)
                        float circleRadius = textureSize * 0.25f;
                        float circleCenterX = -textureSize * 0.15f;
                        float distFromCircleCenter = Mathf.Sqrt((x - (centerX + circleCenterX)) * (x - (centerX + circleCenterX)) + dy * dy);
                        if (distFromCircleCenter < circleRadius)
                        {
                            isInside = true;
                        }
                        // Arrow tip (right side)
                        else if (dx > -textureSize * 0.05f)
                        {
                            // Triangle pointing right
                            float tipX = textureSize * 0.4f;
                            float tipY = centerY;
                            float baseLeft = -textureSize * 0.05f;
                            float baseWidth = textureSize * 0.3f;
                            
                            // Check if point is inside triangle
                            Vector2 p1 = new Vector2(tipX, tipY);
                            Vector2 p2 = new Vector2(baseLeft, tipY - baseWidth / 2f);
                            Vector2 p3 = new Vector2(baseLeft, tipY + baseWidth / 2f);
                            Vector2 p = new Vector2(x, y);
                            
                            float d1 = Sign(p, p1, p2);
                            float d2 = Sign(p, p2, p3);
                            float d3 = Sign(p, p3, p1);
                            
                            bool hasNeg = (d1 < 0) || (d2 < 0) || (d3 < 0);
                            bool hasPos = (d1 > 0) || (d2 > 0) || (d3 > 0);
                            
                            isInside = !(hasNeg && hasPos);
                        }
                    }
                    else
                    {
                        // Regular planet: simple arrow/triangle
                        float tipX = textureSize * 0.4f;
                        float tipY = centerY;
                        float baseLeft = -textureSize * 0.2f;
                        float baseWidth = textureSize * 0.35f;
                        
                        // Check if point is inside triangle
                        Vector2 p1 = new Vector2(tipX, tipY);
                        Vector2 p2 = new Vector2(baseLeft, tipY - baseWidth / 2f);
                        Vector2 p3 = new Vector2(baseLeft, tipY + baseWidth / 2f);
                        Vector2 p = new Vector2(x, y);
                        
                        float d1 = Sign(p, p1, p2);
                        float d2 = Sign(p, p2, p3);
                        float d3 = Sign(p, p3, p1);
                        
                        bool hasNeg = (d1 < 0) || (d2 < 0) || (d3 < 0);
                        bool hasPos = (d1 > 0) || (d2 > 0) || (d3 > 0);
                        
                        isInside = !(hasNeg && hasPos);
                    }
                    
                    pixels[y * textureSize + x] = isInside ? Color.white : Color.clear;
                }
            }
            
            texture.SetPixels(pixels);
            texture.Apply();
            
            Sprite sprite = Sprite.Create(texture, new Rect(0, 0, textureSize, textureSize), new Vector2(0.5f, 0.5f), 100f);
            sprite.name = isHomePlanet ? "HomePlanetArrow" : "PlanetArrow";
            return sprite;
        }
        
        /// <summary>
        /// Cross product used as a side-of-edge test for filled triangles
        /// (legacy Triangle stamp, MEGA triangle, and planet edge arrows).
        /// </summary>
        private float Sign(Vector2 p1, Vector2 p2, Vector2 p3)
        {
            return (p1.x - p3.x) * (p2.y - p3.y) - (p2.x - p3.x) * (p1.y - p3.y);
        }

        /// <summary>True when <paramref name="p"/> is inside triangle abc (barycentric side test).</summary>
        bool PointInTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float d1 = Sign(p, a, b);
            float d2 = Sign(p, b, c);
            float d3 = Sign(p, c, a);
            bool hasNeg = (d1 < 0) || (d2 < 0) || (d3 < 0);
            bool hasPos = (d1 > 0) || (d2 > 0) || (d3 > 0);
            return !(hasNeg && hasPos);
        }

        /// <summary>
        /// Square bounds the regular-ship X is clipped to, so the arms stay inside the blip.
        /// </summary>
        static void GetShipSquareEdges(
            int textureSize,
            out float outerMin,
            out float outerMax,
            out float innerMin,
            out float innerMax)
        {
            float margin = Mathf.Max(1f, textureSize * 0.04f);
            outerMin = margin;
            outerMax = (textureSize - 1f) - margin;
            innerMin = outerMin;
            innerMax = outerMax;
        }

        /// <summary>
        /// Chebyshev distance outside an axis-aligned square. Negative when <paramref name="x"/>,<paramref name="y"/> is inside.
        /// </summary>
        static float OutsideAabb(float x, float y, float min, float max)
        {
            float dx = Mathf.Max(min - x, x - max);
            float dy = Mathf.Max(min - y, y - max);
            return Mathf.Max(dx, dy);
        }

        /// <summary>Point-up MEGA triangle vertices. Image.color tints the solid stamp to the ship team.</summary>
        static void GetMegaTriangleVerts(
            float textureSize,
            out Vector2 tip,
            out Vector2 left,
            out Vector2 right)
        {
            float cx = textureSize * 0.5f;
            float cy = textureSize * 0.5f;
            float height = textureSize * 0.88f;
            float halfBase = textureSize * 0.46f;
            tip = new Vector2(cx, cy + height * 0.5f);
            left = new Vector2(cx - halfBase, cy - height * 0.5f);
            right = new Vector2(cx + halfBase, cy - height * 0.5f);
        }

        /// <summary>
        /// Pixel distance from <paramref name="p"/> to the closest point on segment a→b.
        /// Used to anti-alias the MEGA triangle's edges.
        /// </summary>
        static float DistToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float denom = ab.sqrMagnitude;
            if (denom < 0.0001f)
                return Vector2.Distance(p, a);
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / denom);
            return Vector2.Distance(p, a + ab * t);
        }
    }
}
