using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.Input;
using TitanOrbit.NetCode;
using TitanOrbit.Simulation;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// In-game team leaderboard in the top-right corner, the same width as the minimap.
    /// Each row titles the pilot on the first line and the fleet, level, and hull on
    /// the second, full width. Square job icons sit under that, for spawned AI and the local ship.
    /// Height stretches down until it meets the minimap. Opens on the team this player joined.
    /// Press TAB, or click the TAB keycap, to cycle Team A…E panels. Click a colored
    /// planet-share tab to open that team directly. Cycling does not snap back until the next join.
    /// <para>
    /// Shows a player list only: a gold Command Deck for earned commanders (living
    /// top killer / miner / troop mover), then the crew. Role icons, rank, profile
    /// badge, name, the hull they are flying (ship name and level), combined score,
    /// and a speaker mute toggle (waves while you hear them, a slash when muted). No per-stat K/G/P
    /// columns. Client presentation only — reads <see cref="MinimapBlipAnchor"/> caches from
    /// <see cref="MinimapEcsEntitySync"/> (no ship-entity gathers) and identity from
    /// <see cref="EcsGameBridge.RefreshPlayerDisplayNameCache"/>. Mute is local
    /// (<see cref="CommsMuteList"/>) — the server still broadcasts; this client drops chips
    /// and path pings from that <c>GhostOwner.NetworkId</c>.
    /// </para>
    /// <para>
    /// The header tabs are a planet-control bar: the full leaderboard width is every capturable
    /// planet (homes + neutrals). Each team's colored tab is that team's owned share; leftover
    /// width is still-neutral worlds. Clicking a team tab opens that roster. The title line
    /// shows the team name and worlds owned on the left, a TAB keycap, and that team's score
    /// pinned to the right — the sum of every member's match score. Under that line, a gem
    /// bar names one world owned by the team tab that is open, plus that world's level and
    /// gem fill. It starts on that team's home world. Clicking the bar opens that team's
    /// worlds, each with its own gem bar; picking one is remembered per team and closes the
    /// list, so TAB back restores the same world. A new moon landing retargets the team that
    /// owns that moon. A player earns 2 per
    /// deposited gem and 5 per delivered troop.
    /// An enemy kill pays half the victim's current score and leaves the victim with the other half.
    /// Layout uses the minimap's own rect size (not renderer bounds) so moving blips cannot drift
    /// the panel while the ship flies.
    /// </para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class TeamLeaderboardHUD : MonoBehaviour
    {
        // -------------------------------------------------------------------------
        // Inspector
        // -------------------------------------------------------------------------

        [Header("Input")]
        [Tooltip("Key that cycles the viewed team panel (legacy HUD used Tab).")]
        [SerializeField] Key cycleTeamKey = Key.Tab;

        [Header("Refresh")]
        [Tooltip("How often row text / sort refresh (seconds).")]
        [SerializeField] float refreshInterval = 0.25f;

        [Header("Layout")]
        [Tooltip("Gap between the leaderboard bottom edge and the minimap top edge.")]
        [SerializeField] float gapAboveMinimap = 8f;

        [Tooltip("Inset from the top of the HUD canvas.")]
        [SerializeField] float topMargin = 10f;

        [Tooltip("When no minimap is found, use this width so the panel still looks right.")]
        [SerializeField] float fallbackWidth = 333f;

        [Header("Visibility")]
        [Tooltip("Hide while the minimap is fullscreen-expanded.")]
        [SerializeField] bool hideWhenMinimapExpanded = true;

        [Tooltip("Hide while the ship upgrade tree obscures other HUD chrome.")]
        [SerializeField] bool hideWhenUpgradeTreeOpen = true;

        // -------------------------------------------------------------------------
        // Match score is ShipMatchStats.Score (gems, troops, and kill transfers).

        // -------------------------------------------------------------------------
        // Runtime UI roots
        // -------------------------------------------------------------------------

        GameObject _panelRoot;
        RectTransform _panelRect;
        Image _panelBg;
        Image _accentStripe;
        TextMeshProUGUI _titleText;
        /// <summary>Team total, right edge of the title row. Separate from the name so it stays justified.</summary>
        TextMeshProUGUI _scoreText;
        /// <summary>World name and level above the gem track. Rewritten only when the target planet or its level changes.</summary>
        TextMeshProUGUI _gemTitleText;
        /// <summary>
        /// Owner-colored fill. <see cref="Image.fillAmount"/> is current gems divided by that world's cap.
        /// </summary>
        Image _gemFill;
        /// <summary>Current / max drawn on top of the track so the numbers stay readable at any fill.</summary>
        TextMeshProUGUI _gemValueText;
        /// <summary>Last integers written into <see cref="_gemValueText"/>. MinValue forces the first paint.</summary>
        int _gemShownCurrent = int.MinValue;
        /// <summary>Last cap written into <see cref="_gemValueText"/>.</summary>
        int _gemShownMax = int.MinValue;
        /// <summary>Last planet id written into the title. MinValue forces the first paint.</summary>
        int _gemShownPlanetId = int.MinValue;
        /// <summary>Last level written into the title.</summary>
        int _gemShownLevel = int.MinValue;
        /// <summary>Whether the last paint had a planet blip. Flipping this rewrites the dashes.</summary>
        bool _gemShownKnown;
        /// <summary>
        /// Planet id the gem bar shows for each team tab (index 0 = Team A). 0 means "not
        /// chosen yet" — the bar then uses that team's home world. A click or a new landing
        /// on a world that team owns writes the id. TAB away and back reads the same slot.
        /// </summary>
        readonly int[] _gemPlanetByTeam = new int[5];
        /// <summary>
        /// Moon planet id of the landing we already applied. 0 while the ship is not fully
        /// landed, so the next touchdown counts as a new landing and can replace a manual pick.
        /// </summary>
        int _acknowledgedLandedPlanetId;
        /// <summary>Click target over the world name and the main gem track. Toggles the picker.</summary>
        Button _gemBarButton;
        /// <summary>▼ / ▲ on the name line so the bar reads as something you can open.</summary>
        TextMeshProUGUI _gemChevronText;
        /// <summary>List of the open team's worlds. Hidden until the gem bar is clicked.</summary>
        GameObject _gemPickerRoot;
        RectTransform _gemPickContent;
        TextMeshProUGUI _gemPickerEmpty;
        /// <summary>True while the world list covers the roster.</summary>
        bool _gemPickerOpen;
        /// <summary>Pooled picker rows. Grown when a team holds more worlds than we have built.</summary>
        readonly List<GemPlanetPickRow> _gemPickRows = new List<GemPlanetPickRow>(8);
        /// <summary>Owned worlds for the open team, reused each picker refresh. Not a per-frame alloc.</summary>
        readonly List<MinimapBlipAnchor> _gemPickScratch = new List<MinimapBlipAnchor>(8);
        /// <summary>Place-name catalog. Loaded once; null falls back to <see cref="PlanetDisplayNames"/>.</summary>
        static PlanetShipFamilyConfig s_PlanetNames;
        /// <summary>Title row. Rebuilt after the name or score width changes so SCORE stays on the right.</summary>
        RectTransform _headerRect;
        /// <summary>Clickable TAB keycap. Same cycle as the keyboard key.</summary>
        Button _tabCycleButton;
        RectTransform _planetBarRoot;
        ScrollRect _scrollRect;
        RectTransform _viewportRect;
        RectTransform _contentRect;
        TextMeshProUGUI _emptyText;
        CanvasGroup _canvasGroup;
        /// <summary>Sticky job icons above the roster. Not inside the scroll.</summary>
        GameObject _focusHeaderRoot;
        Button[] _focusHeaderButtons;
        Image[] _focusHeaderPlates;
        Image[] _focusHeaderIcons;
        TextMeshProUGUI _focusHeaderTitle;
        /// <summary>Y under the gem track where the all-ships squares start.</summary>
        float _focusChromeTop;
        GameObject _focusTipRoot;
        RectTransform _focusTipRect;
        TextMeshProUGUI _focusTipTitle;
        TextMeshProUGUI _focusTipBody;

        RectTransform _layoutSpace;
        RectTransform _minimapRect;
        MinimapController _minimapController;
        MinimapEcsEntitySync _entitySync;

        int _viewedTeamIndex = -1;

        /// <summary>
        /// Team we last auto-opened after a join. Stays <see cref="TeamId.None"/> until the
        /// server assigns one, so an early refresh cannot lock the board on Team A.
        /// </summary>
        TeamId _followedLocalTeam = TeamId.None;

        /// <summary>
        /// <see cref="ClientTeamFlowState.PlaySessionGeneration"/> last seen. A new match
        /// clears the follow latch so the next join opens that team again.
        /// </summary>
        int _seenPlaySession = -1;

        float _nextRefreshTime;
        Vector4 _lastLayoutSignature;

        readonly List<RowWidgets> _rows = new List<RowWidgets>(16);
        readonly List<MinimapBlipAnchor> _teamShips = new List<MinimapBlipAnchor>(16);
        readonly List<RowData> _sorted = new List<RowData>(16);
        SectionBanner _commandDeckBanner;
        SectionBanner _crewBanner;
        /// <summary>Pooled team + unowned slices for the planet-control bar.</summary>
        readonly List<PlanetBarSegment> _planetBarSegments = new List<PlanetBarSegment>(6);

        /// <summary>Owned capturable planets per team index (Team A = 0). Filled each refresh.</summary>
        readonly int[] _planetCountsByTeam = new int[5];

        static Sprite s_WhiteSprite;

        // [TITAN-ORBIT] Control bar sits above the title. Its full width is every capturable world.
        // Tall enough to click a team slice with the mouse, not only to read the planet count.
        const float PlanetControlBarHeight = 18f;
        const float HeaderHeight = 24f;
        /// <summary>World-name caption above the gem track.</summary>
        const float GemTitleHeight = 14f;
        /// <summary>Gap between that caption and the gem track.</summary>
        const float GemTitleToBarGap = 1f;
        /// <summary>Gem track under the world name. Same height as the planet-control bar so the numbers fit.</summary>
        const float GemBarHeight = 18f;
        /// <summary>Gap between the team score row and the world-name caption.</summary>
        const float GemBarGap = 3f;
        /// <summary>One world in the picker: name line plus that world's gem bar.</summary>
        const float GemPickRowHeight = 38f;
        /// <summary>Gap between picker rows.</summary>
        const float GemPickRowGap = 3f;
        const float TopChromePad = 4f;
        /// <summary>
        /// Player band. Name, fleet, score, and mute use the full row width.
        /// The job squares sit in a second band under this, only when that hull has toggles.
        /// </summary>
        const float RowHeight = 44f;
        /// <summary>Command-deck player band. The job band adds the same height as a crew row.</summary>
        const float CommanderRowHeight = 50f;
        const float SectionBannerHeight = 20f;
        const float RowSpacing = 3f;
        const float CommandDeckAfterGap = 7f;
        const float ContentPadding = 4f;
        const float PanelSidePad = 6f;
        const int MaxKeepExtraRows = 4;
        /// <summary>Profile emblem beside the name. Fits the 40px row after 5px vertical padding.</summary>
        const float PlayerBadgeSize = 26f;
        /// <summary>Comms mute hit target after the score. Small so the name column stays readable.</summary>
        const float MuteCellSize = 22f;
        /// <summary>Attack, Mine, Capture, Defend, Upgrade.</summary>
        const int FocusColumnCount = 5;
        /// <summary>Gap between the square job buttons.</summary>
        const float FocusColGap = 4f;
        /// <summary>Square hit target. The glyph sits in the middle.</summary>
        const float FocusSquare = 22f;
        /// <summary>Glyph drawn inside each square.</summary>
        const float FocusIconSize = 12f;
        /// <summary>Word band under the player lines.</summary>
        const float FocusBandHeight = 26f;
        /// <summary>"AI Focus" line above the all-ships squares.</summary>
        const float FocusTitleHeight = 16f;
        /// <summary>Title plus the square row. The scroll starts under this.</summary>
        const float FocusChromeHeight = FocusTitleHeight + FocusBandHeight;
        /// <summary>
        /// Left inset of the header squares. Matches the scroll's extra 2px, the
        /// content pad, and the row's own left pad so a header square sits over its column.
        /// </summary>
        const float FocusHeaderPad = 10f;

        /// <summary>Same order as the column headers. One bit each.</summary>
        static readonly TheatricalAiFocus[] FocusBits =
        {
            TheatricalAiFocus.Attack,
            TheatricalAiFocus.Mine,
            TheatricalAiFocus.Capture,
            TheatricalAiFocus.Defend,
            TheatricalAiFocus.Upgrade,
        };

        /// <summary>Hover title, same order as <see cref="FocusBits"/>.</summary>
        static readonly string[] FocusTipTitles = { "ATTACK", "MINE", "CAPTURE", "DEFEND", "UPGRADE" };
        /// <summary>One sentence under the title. What that job will look for.</summary>
        static readonly string[] FocusTipBodies =
        {
            "Hunt an enemy ship.",
            "Mine a nearby asteroid for gems.",
            "Carry troops and take a planet.",
            "Hold a friendly world an enemy is capturing.",
            "Buy the next hull at the home world.",
        };

        /// <summary>Lit job. Bright cyan chip so on reads against the dark panel.</summary>
        static readonly Color FocusOn = new Color(0.22f, 0.82f, 1f, 1f);
        /// <summary>Job that is off. Dark plate, easy to miss next to a lit chip on purpose.</summary>
        static readonly Color FocusOff = new Color(0.06f, 0.08f, 0.11f, 0.72f);
        /// <summary>Column header when some ships have the bit and some do not.</summary>
        static readonly Color FocusMixed = new Color(0.12f, 0.42f, 0.58f, 0.96f);
        /// <summary>Dark glyph on a lit square. Off glyphs stay gray on the dark plate.</summary>
        static readonly Color FocusLabelOn = new Color(0.02f, 0.07f, 0.12f, 1f);
        static readonly Color FocusLabelOff = new Color(0.62f, 0.68f, 0.76f, 0.55f);
        /// <summary>Pilot line. Ice, not pure white, with a dark outline so it reads over space.</summary>
        static readonly Color FleetNameColor = new Color(0.86f, 0.93f, 1f, 1f);

        // Role icon colors — match minimap top-of-team dots.
        static readonly Color BadgeKiller = new Color(0.35f, 0.55f, 1f, 1f);
        static readonly Color BadgeMiner = new Color(0.95f, 0.35f, 0.35f, 1f);
        static readonly Color BadgeTransporter = new Color(0.95f, 0.85f, 0.25f, 1f);
        static readonly Color CommanderGold = TeamCommanderRules.Gold;
        static readonly Color CommanderWashA = new Color(0.20f, 0.15f, 0.04f, 0.72f);
        static readonly Color CommanderWashB = new Color(0.12f, 0.10f, 0.03f, 0.58f);
        static readonly Color CommanderName = new Color(1f, 0.94f, 0.78f, 1f);
        static readonly Color CrewCaption = new Color(0.62f, 0.78f, 0.95f, 0.92f);
        /// <summary>Dark-glass fill on the mute cell — same void as tooltip chrome.</summary>
        static readonly Color MuteFill = new Color(0.012f, 0.016f, 0.028f, 0.96f);
        /// <summary>Gold team total — same hue as each row's score so the header reads as that stat.</summary>
        static readonly Color ScoreGold = new Color(0.95f, 0.86f, 0.55f, 1f);
        /// <summary>
        /// Dark key plate behind TAB. Same fill as the B / CTRL / arsenal chips so the bind
        /// reads as a key, not as body text in square brackets.
        /// </summary>
        static readonly Color KeycapFill = new Color(0.04f, 0.10f, 0.16f, 0.96f);
        /// <summary>Green glyph on the keycap. Matches the ready hint on brakes and fire types.</summary>
        static readonly Color KeycapGlyph = new Color(0.45f, 0.92f, 0.62f, 1f);
        /// <summary>Speaker tint while this client still hears that pilot.</summary>
        static readonly Color MuteOpenCaption = new Color(0.62f, 0.78f, 0.95f, 0.95f);
        /// <summary>Dimmer speaker with a slash when that pilot is muted.</summary>
        static readonly Color MuteClosedCaption = new Color(0.42f, 0.52f, 0.62f, 0.88f);
        /// <summary>Crosshair, gem, flag, shield, up-chevron. White pixels; the square tints them.</summary>
        static Sprite[] s_FocusIcons;
        /// <summary>Shared speaker glyph, waves on. Built once; Image.color tints it.</summary>
        static Sprite s_SpeakerOpen;
        /// <summary>Shared speaker glyph with a slash cut through it.</summary>
        static Sprite s_SpeakerMuted;

        /// <summary>
        /// One colored slice of the planet-control bar (a team, or the leftover unowned worlds).
        /// Width is a share of every capturable planet, not a fixed tab size.
        /// </summary>
        sealed class PlanetBarSegment
        {
            /// <summary>Slice GameObject; deactivated when this team owns nothing.</summary>
            public GameObject Root;

            /// <summary>Anchors are set as a fraction of capturable planets.</summary>
            public RectTransform Rect;

            /// <summary>Team color (or dark ice for unowned worlds).</summary>
            public Image Fill;

            /// <summary>Planet count, shown only when the slice is wide enough to read.</summary>
            public TextMeshProUGUI CountText;

            /// <summary>
            /// Opens this team's roster. Disabled on the unowned remainder, which is not a team.
            /// </summary>
            public Button SelectButton;
        }

        /// <summary>
        /// One world in the gem picker. The row is the place name, level, and that world's
        /// own gem bar. Clicking it makes the main bar track this planet for the open team.
        /// </summary>
        sealed class GemPlanetPickRow
        {
            public GameObject Root;
            public RectTransform Rect;
            public Image Plate;
            public Image Accent;
            public TextMeshProUGUI Title;
            public Image Fill;
            public TextMeshProUGUI Value;
            public int PlanetId;
            public int ShownLevel = int.MinValue;
            public int ShownCurrent = int.MinValue;
            public int ShownMax = int.MinValue;
            public bool ShownSelected;
            public TeamId ShownTeam = TeamId.None;
        }

        /// <summary>Widgets for one pooled leaderboard row.</summary>
        sealed class RowWidgets
        {
            public GameObject Root;
            public Image Background;
            public Image CommanderRail;
            public Image CommanderGlow;
            public RectTransform BadgeContainer;
            public RectTransform PlayerBadgeCell;
            public Image PlayerBadgeImage;
            public TextMeshProUGUI RankText;
            public TextMeshProUGUI NameText;
            /// <summary>Hull name and level under the player name. Ice caption, not a second score.</summary>
            public TextMeshProUGUI ShipText;
            public TextMeshProUGUI ScoreText;
            /// <summary>GhostOwner.NetworkId painted this refresh. Mute click reads this, not the sort index.</summary>
            public int OwnerNetworkId;
            /// <summary>True when this row is the local ship. Mute stays hidden even if NetworkId is still 0.</summary>
            public bool IsLocalPlayer;
            /// <summary>22px comms mute cell. Hidden on the local player's row.</summary>
            public GameObject MuteRoot;
            public Button MuteButton;
            public Image MuteFill;
            /// <summary>Speaker glyph. Waves while heard; a slash through the horn when muted.</summary>
            public Image MuteIcon;
            /// <summary>Player band. Full width. The job squares sit under it, not beside it.</summary>
            public RectTransform Details;
            /// <summary>Square job buttons under the player lines. Hidden on other human rows.</summary>
            public GameObject FocusRoot;
            public Button[] FocusButtons;
            public Image[] FocusPlates;
            public Image[] FocusIcons;
        }

        /// <summary>
        /// In-list banner that splits the Command Deck from the crew. Not a player row.
        /// </summary>
        sealed class SectionBanner
        {
            public GameObject Root;
            public Image Fill;
            public Image Accent;
            public TextMeshProUGUI Label;
        }

        /// <summary>One sorted scoreboard entry for the current refresh.</summary>
        struct RowData
        {
            public int OwnerNetworkId;
            public string Name;
            /// <summary>Family and hull under the title. Example: "Astro Eagle - Dart".</summary>
            public string HullCaption;
            public int BadgeId;
            public int Kills;
            public int Gems;
            public int People;
            public int Score;
            /// <summary>True when this hull is the local player's ship (minimap anchor flag).</summary>
            public bool IsLocalPlayer;
            /// <summary>Dead hulls stay on the list but cannot hold a command seat.</summary>
            public bool IsDead;
            /// <summary>True when this owner holds a living killer / miner / troop title.</summary>
            public bool IsCommander;
            /// <summary>1-based place by combined score. Gold chrome uses <see cref="IsCommander"/>, not this.</summary>
            public int ScoreRank;
            /// <summary>Spawned-bot job mask. 0 is classic. Humans stay 0.</summary>
            public byte AiFocus;
        }

        /// <summary>
        /// Last hull line built for one owner. A refresh every quarter-second reuses this
        /// string while the ship stays the same, so the name lookup does not allocate.
        /// </summary>
        struct HullCaptionSlot
        {
            public int OwnerNetworkId;
            public int Level;
            public int Branch;
            public int Family;
            public int MegaCatalog;
            public bool IsMega;
            public bool Known;
            public string Caption;
        }

        /// <summary>One slot per recent owner. A full team fits; overflow replaces the oldest.</summary>
        readonly HullCaptionSlot[] _hullCaptions = new HullCaptionSlot[48];

        /// <summary>Next slot to overwrite once <see cref="_hullCaptions"/> is full.</summary>
        int _hullCaptionCursor;

        // =========================================================================
        // Unity lifecycle
        // =========================================================================

        /// <summary>
        /// [UNITY] Builds the panel once under the gameplay HUD root (shown after team spawn).
        /// </summary>
        void Awake()
        {
            _layoutSpace = transform as RectTransform;
            if (_layoutSpace == null)
                _layoutSpace = gameObject.AddComponent<RectTransform>();

            EnsurePanelExists();
            CacheSceneRefs();
        }

#if UNITY_EDITOR
        /// <summary>
        /// [EDITOR] Builds demo rows so layout can be judged without Play Mode.
        /// </summary>
        [ContextMenu("Preview Leaderboard Layout")]
        public void EditorPreviewPopulate()
        {
            _layoutSpace = transform as RectTransform;
            EnsurePanelExists();
            CacheSceneRefs();
            UpdatePanelLayoutIfNeeded();

            Color teamColor = TeamId.TeamA.ToColor();
            if (_accentStripe != null)
                _accentStripe.color = new Color(teamColor.r, teamColor.g, teamColor.b, 0.95f);
            ApplyViewedTeamHeader(TeamId.TeamA, 2170, 4, 10);
            // Demo reservoir so the name, level, and gem track can be judged without a live world.
            PaintPlanetGemBar("Helios", 3, 640f, 800f, TeamId.TeamA.ToColor(), known: true, planetId: 1);

            // Demo: 10 capturable worlds — A leads, some still neutral.
            int[] demoCounts = { 4, 2, 1, 0, 0 };
            PaintPlanetControlBar(3, 0, demoCounts, 10);

            string[] names =
            {
                "Nova",
                "Viper",
                "Echo",
                "Ranger",
            };
            string[] hulls =
            {
                "Astro Eagle - Lv 4 Hawk",
                "Cosmic Shark - Lv 2 Fang",
                "Space Excalibur - Lv 6 Lance",
                "Titan - Lv 7 Colossus",
            };
            int[] scores = { 1280, 640, 210, 40 };
            int[] demoBadgeIds = { 1, 2, 3, 0 };
            EnsureRowCount(names.Length);
            for (int i = 0; i < names.Length; i++)
            {
                RowWidgets w = _rows[i];
                w.Root.SetActive(true);
                bool commander = TeamCommanderRules.IsCommanderRank(i + 1);
                PaintPlayerRow(
                    w,
                    i + 1,
                    names[i],
                    hulls[i],
                    scores[i],
                    commander,
                    i == 0,
                    i == 1,
                    i == 2);
                ApplyPlayerBadge(w, demoBadgeIds[i]);
            }

            if (_emptyText != null)
                _emptyText.gameObject.SetActive(false);
                LayoutScoreboard(names.Length, Mathf.Min(TeamCommanderRules.Slots, names.Length));
        }
#endif

        /// <summary>
        /// [UNITY] TAB cycles teams; periodic refresh paints rows; layout stays glued to minimap.
        /// </summary>
        void Update()
        {
            EnsurePanelExists();

            // --- TAB always handled (even if chrome is faded) so cycling never feels dead ---
            if (WasCycleKeyPressed())
                CycleViewedTeam();

            // --- Visibility gates (fade only — do not block TAB) ---
            bool hide = false;
            if (hideWhenUpgradeTreeOpen && HUDController.ShipUpgradeTreeObscuresHud)
                hide = true;
            if (hideWhenMinimapExpanded &&
                (HUDController.MinimapExpandedObscuresHud ||
                 HUDController.CommsMatrixObscuresHud ||
                 (_minimapController != null && _minimapController.IsExpanded)))
                hide = true;
            // [TITAN-ORBIT] Same death hide as minimap / rockets — keep the explosion unobstructed.
            if (HUDController.LocalPlayerDeathHidesHud)
                hide = true;

            if (_canvasGroup != null)
            {
                _canvasGroup.alpha = hide ? 0f : 1f;
                // [TITAN-ORBIT] Hits are the mute cells, AI job toggles, planet-share tabs, and the TAB keycap.
                // Enable the group only while visible so a faded panel cannot steal
                // combat clicks. Names, row scores, and the plate stay click-through.
                bool allowMuteClicks = !hide;
                _canvasGroup.blocksRaycasts = allowMuteClicks;
                _canvasGroup.interactable = allowMuteClicks;
            }

            if (hide)
                return;

            UpdatePanelLayoutIfNeeded();

            if (Time.unscaledTime >= _nextRefreshTime)
            {
                _nextRefreshTime = Time.unscaledTime + Mathf.Max(0.1f, refreshInterval);
                RefreshRows();
            }
        }

        /// <summary>Re-cache refs when the HUD is shown again after lobby / loading.</summary>
        void OnEnable()
        {
            CacheSceneRefs();
            _nextRefreshTime = 0f;
            _lastLayoutSignature = Vector4.zero;
        }

        /// <summary>
        /// True on the frame the cycle key was pressed.
        /// Prefers <see cref="Keyboard.tabKey"/> for Tab; falls back to the serialized key.
        /// </summary>
        bool WasCycleKeyPressed()
        {
            var keyboard = Keyboard.current;
            if (keyboard == null || PlayerInputHandler.IsTextEntryFocused())
                return false;

            // [UNITY] Tab is often bound to UI Navigate — tabKey.wasPressedThisFrame still fires.
            if (cycleTeamKey == Key.Tab)
                return keyboard.tabKey.wasPressedThisFrame;

            return keyboard[cycleTeamKey].wasPressedThisFrame;
        }

        // =========================================================================
        // Scene refs
        // =========================================================================

        /// <summary>
        /// Locates minimap + entity-sync singleton. Sync is created at runtime by
        /// <see cref="MinimapController"/> — prefer <see cref="MinimapEcsEntitySync.Instance"/>.
        /// </summary>
        void CacheSceneRefs()
        {
            if (_minimapController == null)
                _minimapController = FindFirstObjectByType<MinimapController>();
            if (_minimapController != null)
                _minimapRect = _minimapController.transform as RectTransform;

            _entitySync = MinimapEcsEntitySync.Instance;
        }

        // =========================================================================
        // Team cycling
        // =========================================================================

        /// <summary>
        /// Advances the viewed team within the match's active team count (2–5).
        /// Empty teams stay empty — TAB does not snap back to the local team.
        /// A later join still opens that team via <see cref="FollowJoinedTeamIfNeeded"/>.
        /// </summary>
        void CycleViewedTeam()
        {
            int teamCount = GetActiveTeamCount();
            if (teamCount <= 0)
                return;

            if (_viewedTeamIndex < 0)
                _viewedTeamIndex = 0;
            else
                _viewedTeamIndex = (_viewedTeamIndex + 1) % teamCount;

            _nextRefreshTime = 0f;
            RefreshRows();
        }

        /// <summary>
        /// Opens one team's roster from a planet-share click. The keyboard and the TAB
        /// keycap still cycle; this jumps straight to the slice the player hit.
        /// </summary>
        /// <param name="teamIndex">0-based team (Team A = 0). The unowned slice is ignored.</param>
        void OnPlanetShareClicked(int teamIndex)
        {
            int teamCount = GetActiveTeamCount();
            // The leftover dark slice is unowned worlds, not a roster.
            if (teamIndex < 0 || teamIndex >= teamCount)
                return;

            SelectViewedTeam(teamIndex);
        }

        /// <summary>
        /// Shows <paramref name="teamIndex"/> without wrapping. A second click on the
        /// team already open does nothing, so the list does not rebuild under the cursor.
        /// </summary>
        /// <param name="teamIndex">0-based team, clamped to the match's active teams.</param>
        void SelectViewedTeam(int teamIndex)
        {
            int teamCount = GetActiveTeamCount();
            if (teamCount <= 0)
                return;

            teamIndex = Mathf.Clamp(teamIndex, 0, teamCount - 1);
            if (_viewedTeamIndex == teamIndex)
                return;

            _viewedTeamIndex = teamIndex;
            _nextRefreshTime = 0f;
            RefreshRows();
        }

        /// <summary>
        /// Opens the leaderboard on the team this player joined. Runs every refresh, but
        /// only moves the selection when the joined team changes (or a new match starts).
        /// TAB browsing in between is left alone.
        /// </summary>
        /// <param name="teamCount">Active teams this match (2–5).</param>
        void FollowJoinedTeamIfNeeded(int teamCount)
        {
            // --- New match: forget the previous join so we do not reopen last match's tab ---
            int generation = ClientTeamFlowState.PlaySessionGeneration;
            if (generation != _seenPlaySession)
            {
                _seenPlaySession = generation;
                _followedLocalTeam = TeamId.None;
                _viewedTeamIndex = -1;
                // A new match must not keep the previous map's per-team world picks.
                for (int i = 0; i < _gemPlanetByTeam.Length; i++)
                    _gemPlanetByTeam[i] = 0;
                _acknowledgedLandedPlanetId = 0;
            }

            // Still on the team-pick screen, or the ack has not arrived yet.
            if (!TryGetJoinedLocalTeam(out TeamId joined))
                return;

            // Same team as last latch — player may be TABing through other rosters.
            if (joined == _followedLocalTeam)
                return;

            _followedLocalTeam = joined;
            _viewedTeamIndex = TeamToIndex(joined, teamCount);
        }

        /// <summary>
        /// Team this client has actually joined. The Join Team ack is first: it is written
        /// when the server accepts the click, before the ship ghost's Team field replicates.
        /// Reading the hull first used to see None (or a stale Team A) and lock the board there.
        /// </summary>
        /// <param name="team">Joined team when this returns true.</param>
        /// <returns>False while the player is still choosing a team.</returns>
        bool TryGetJoinedLocalTeam(out TeamId team)
        {
            team = TeamId.None;

            // --- Join ack (server accepted this click or a rejoin) ---
            // [TITAN-ORBIT] AssignedTeam is set in LatchTeamChoiceSuccess.
            // LastRequestedTeam is not used — a rejected click must not move the board.
            if (ClientTeamFlowState.AssignedTeam != TeamId.None)
            {
                team = ClientTeamFlowState.AssignedTeam;
                return true;
            }

            // --- Live hull, when no ack was stored (ship already has a team) ---
            if (EcsGameBridge.TryGetLocalShipState(out var ship)
                && ship.Team != TeamId.None
                && !ship.AwaitingTeamSelection)
            {
                team = ship.Team;
                return true;
            }

            // --- Minimap blip, when ship gathers are skipped during join settle ---
            IReadOnlyList<MinimapBlipAnchor> ships = _entitySync != null ? _entitySync.Ships : null;
            if (ships == null)
                return false;

            for (int i = 0; i < ships.Count; i++)
            {
                MinimapBlipAnchor anchor = ships[i];
                if (anchor == null || !anchor.IsLocalPlayer || anchor.AwaitingTeamSelection)
                    continue;
                if (anchor.Team == TeamId.None)
                    continue;

                team = anchor.Team;
                return true;
            }

            return false;
        }

        /// <summary>Active teams this match (meta / TeamState).</summary>
        static int GetActiveTeamCount()
        {
            if (EcsGameBridge.TryGetActiveTeamCount(out int count) && count > 0)
                return Mathf.Clamp(count, 1, 5);
            return 2;
        }

        /// <summary>Maps TeamId → 0-based index, clamped to active count.</summary>
        static int TeamToIndex(TeamId team, int activeCount)
        {
            if (team == TeamId.None)
                return 0;
            return Mathf.Clamp((int)team - 1, 0, Mathf.Max(0, activeCount - 1));
        }

        /// <summary>0-based index → TeamA…TeamE.</summary>
        static TeamId IndexToTeam(int index) => (TeamId)(Mathf.Clamp(index, 0, 4) + 1);

        /// <summary>
        /// Sum of match scores for the ships already filtered to the viewed team.
        /// Dead hulls stay in the sum — they are still on the roster, at their halved score
        /// if an enemy took the kill.
        /// </summary>
        static int SumAnchorScores(List<MinimapBlipAnchor> ships)
        {
            int total = 0;
            for (int i = 0; i < ships.Count; i++)
            {
                MinimapBlipAnchor anchor = ships[i];
                if (anchor == null)
                    continue;
                total += Mathf.Max(0, anchor.Score);
            }

            return total;
        }

        /// <summary>
        /// Title line: team name and worlds owned on the left, TAB keycap beside them,
        /// team score pinned to the right edge. Score is the sum of every member on
        /// this team, not one player's row.
        /// </summary>
        void ApplyViewedTeamHeader(TeamId viewedTeam, int teamScore, int viewedOwned, int capturableTotal)
        {
            if (_titleText == null)
                return;

            // Name and planet fraction stay together. The keycap is its own widget, not "[TAB]".
            _titleText.text = viewedTeam.ToDisplayName()
                + "  <size=80%><color=#9EB6D8>" + viewedOwned + "/" + capturableTotal + "</color></size>";
            FitHeaderLabelWidth(_titleText);

            // Gold total matches the row score color so the header reads as the same stat.
            if (_scoreText != null)
            {
                _scoreText.text = "SCORE " + teamScore;
                FitHeaderLabelWidth(_scoreText);
            }

            // Preferred widths changed — push SCORE back to the right edge this frame.
            if (_headerRect != null)
                LayoutRebuilder.ForceRebuildLayoutImmediate(_headerRect);
        }

        /// <summary>
        /// Chooses which world's gem reservoir the bar shows, then paints its name, level, and fill.
        /// Runs on the leaderboard refresh (about four times a second), not every frame.
        /// </summary>
        /// <param name="viewedTeam">Team tab that is open. Its home world is the target until the first landing.</param>
        void RefreshPlanetGemBar(TeamId viewedTeam)
        {
            // --- Which world ---
            int planetId = ResolveGemTargetPlanetId(viewedTeam);
            MinimapBlipAnchor planet = FindPlanetAnchor(planetId);
            if (planet == null)
            {
                // Name can still resolve from the id. Gems wait for the blip so we never invent 0/100.
                PaintPlanetGemBar(
                    ResolveWorldName(planetId, IsHomePlanetId(planetId), familyIndex: -1),
                    level: 0,
                    current: 0f,
                    max: 0f,
                    fillColor: GemFillForOwner(TeamId.None),
                    known: false,
                    planetId);
                return;
            }

            // --- That world's reservoir ---
            int level = Mathf.Max(1, planet.PlanetLevel);
            float max = EcsGameBridge.GetPlanetLevelGemCap(planet.PlanetId, level);
            float current = Mathf.Clamp(planet.CurrentGems, 0f, max);
            PaintPlanetGemBar(
                ResolveWorldName(planet.PlanetId, planet.IsHomePlanet, planet.ShipFamilyConfigIndex),
                level,
                current,
                max,
                GemFillForOwner(planet.Team),
                known: true,
                planet.PlanetId);
        }

        /// <summary>
        /// Planet id the gem bar should show for the open team tab.
        /// A new full landing writes that moon's world into the owning team's slot, which
        /// replaces a manual pick for that team only. Other teams keep their last choice.
        /// With nothing stored, the team's home id is used (Team A = 1).
        /// </summary>
        /// <param name="viewedTeam">Team whose roster is open.</param>
        /// <returns>Stable <c>PlanetState.PlanetId</c>, or 0 when there is no team.</returns>
        int ResolveGemTargetPlanetId(TeamId viewedTeam)
        {
            // A fresh touchdown retargets the team that owns the moon. Same landing does not,
            // so a click made while still docked holds until takeoff and the next landing.
            NoteMoonLandingForTeam();

            int index = (int)viewedTeam - 1;
            if (index >= 0 && index < _gemPlanetByTeam.Length && _gemPlanetByTeam[index] != 0)
            {
                int savedId = _gemPlanetByTeam[index];
                MinimapBlipAnchor chosen = FindPlanetAnchor(savedId);
                // Blip not in yet — keep the id so a late ghost does not wipe the pick.
                if (chosen == null)
                    return savedId;

                if (chosen.Team == viewedTeam)
                    return chosen.PlanetId;

                // Captured by someone else. This tab falls back to its home world.
                _gemPlanetByTeam[index] = 0;
            }

            if (viewedTeam == TeamId.None)
                return 0;

            // [TITAN-ORBIT] Home PlanetId is the team number. That is the default bar.
            return (int)viewedTeam;
        }

        /// <summary>
        /// If the local ship has newly finished landing, store that world on the team that
        /// owns it. Takeoff clears the ack so the next landing counts again. Does not change
        /// the team tab — only that owner's remembered planet.
        /// </summary>
        void NoteMoonLandingForTeam()
        {
            bool landed = EcsGameBridge.TryGetLocalShipMoonDockState(out ShipMoonDockState dock)
                && dock.IsFullyLanded
                && dock.MoonPlanetId != 0;
            if (!landed)
            {
                _acknowledgedLandedPlanetId = 0;
                return;
            }

            if (dock.MoonPlanetId == _acknowledgedLandedPlanetId)
                return;

            // Not streamed yet — leave the ack clear so the next refresh can still apply it.
            MinimapBlipAnchor planet = FindPlanetAnchor(dock.MoonPlanetId);
            if (planet == null)
                return;

            _acknowledgedLandedPlanetId = dock.MoonPlanetId;
            int index = (int)planet.Team - 1;
            if (index < 0 || index >= _gemPlanetByTeam.Length)
                return;

            _gemPlanetByTeam[index] = planet.PlanetId;
        }

        /// <summary>
        /// Opens or closes the list of worlds the open team holds. The main bar stays put
        /// until a row is clicked.
        /// </summary>
        void ToggleGemPlanetPicker()
        {
            SetGemPickerOpen(!_gemPickerOpen);
        }

        /// <summary>
        /// Shows or hides the world list. Opening it rebuilds rows immediately so the player
        /// does not wait for the next leaderboard refresh.
        /// </summary>
        /// <param name="open">True to cover the roster with that team's worlds.</param>
        void SetGemPickerOpen(bool open)
        {
            _gemPickerOpen = open;
            if (_gemPickerRoot != null)
            {
                _gemPickerRoot.SetActive(open);
                if (open)
                    _gemPickerRoot.transform.SetAsLastSibling();
            }

            if (_gemChevronText != null)
                _gemChevronText.text = open ? "▲" : "▼";

            if (!open)
                return;

            CacheSceneRefs();
            RefreshGemPlanetPicker();
        }

        /// <summary>
        /// Remembers <paramref name="planetId"/> for the team tab that is open, repaints
        /// the main bar, and folds the world list so the roster shows again. Held until
        /// another row is clicked or a new landing on that team.
        /// </summary>
        /// <param name="planetId">World the player chose in the picker.</param>
        void SelectGemPlanetForViewedTeam(int planetId)
        {
            if (planetId == 0)
                return;

            int index = _viewedTeamIndex;
            if (index < 0 || index >= _gemPlanetByTeam.Length)
                return;

            _gemPlanetByTeam[index] = planetId;
            // Force the caption to rewrite even if the rounded gem count did not change.
            _gemShownPlanetId = int.MinValue;
            _gemShownKnown = false;
            RefreshPlanetGemBar(IndexToTeam(index));
            // The pick is done. Close the list on this click so the roster is visible again.
            SetGemPickerOpen(false);
        }

        /// <summary>
        /// Fills the picker with worlds the open team currently owns. Each row is a name,
        /// level, and gem bar. Called on refresh while the list is open, and when it opens.
        /// </summary>
        void RefreshGemPlanetPicker()
        {
            if (!_gemPickerOpen || _gemPickContent == null)
                return;

            TeamId viewedTeam = IndexToTeam(Mathf.Max(0, _viewedTeamIndex));
            CollectOwnedPlanets(viewedTeam, _gemPickScratch);
            int targetId = ResolveGemTargetPlanetId(viewedTeam);

            EnsureGemPickRowCount(_gemPickScratch.Count);

            float y = 4f;
            for (int i = 0; i < _gemPickRows.Count; i++)
            {
                GemPlanetPickRow row = _gemPickRows[i];
                bool show = i < _gemPickScratch.Count;
                row.Root.SetActive(show);
                if (!show)
                    continue;

                PlaceGemPickRow(row.Rect, y);
                y += GemPickRowHeight + GemPickRowGap;
                PaintGemPickRow(row, _gemPickScratch[i], _gemPickScratch[i].PlanetId == targetId);
            }

            _gemPickContent.sizeDelta = new Vector2(0f, Mathf.Max(y, GemPickRowHeight));
            if (_gemPickerEmpty != null)
                _gemPickerEmpty.gameObject.SetActive(_gemPickScratch.Count == 0);
        }

        /// <summary>
        /// Copies home and neutral blips whose current owner is <paramref name="team"/>.
        /// Homes sort first, then planet id, so the list does not jump between refreshes.
        /// </summary>
        void CollectOwnedPlanets(TeamId team, List<MinimapBlipAnchor> into)
        {
            into.Clear();
            if (_entitySync == null || team == TeamId.None)
                return;

            AddOwnedPlanets(_entitySync.HomePlanets, team, into);
            AddOwnedPlanets(_entitySync.Planets, team, into);
            into.Sort(CompareOwnedPlanets);
        }

        /// <summary>Appends owned planet blips, skipping a world already copied from the other list.</summary>
        static void AddOwnedPlanets(IReadOnlyList<MinimapBlipAnchor> anchors, TeamId team, List<MinimapBlipAnchor> into)
        {
            if (anchors == null)
                return;

            for (int i = 0; i < anchors.Count; i++)
            {
                MinimapBlipAnchor anchor = anchors[i];
                if (anchor == null || anchor.Team != team || anchor.PlanetId == 0)
                    continue;
                if (anchor.Kind != MinimapBlipKind.Planet && anchor.Kind != MinimapBlipKind.HomePlanet)
                    continue;
                if (ListHasPlanetId(into, anchor.PlanetId))
                    continue;

                into.Add(anchor);
            }
        }

        /// <summary>True when <paramref name="into"/> already holds this planet id.</summary>
        static bool ListHasPlanetId(List<MinimapBlipAnchor> into, int planetId)
        {
            for (int i = 0; i < into.Count; i++)
            {
                if (into[i] != null && into[i].PlanetId == planetId)
                    return true;
            }

            return false;
        }

        /// <summary>Home worlds first, then rising planet id. Stable so rows do not shuffle.</summary>
        static int CompareOwnedPlanets(MinimapBlipAnchor a, MinimapBlipAnchor b)
        {
            int home = (b.IsHomePlanet ? 1 : 0) - (a.IsHomePlanet ? 1 : 0);
            if (home != 0)
                return home;

            return a.PlanetId.CompareTo(b.PlanetId);
        }

        /// <summary>Builds extra picker rows until <paramref name="count"/> exist. Does not destroy extras.</summary>
        void EnsureGemPickRowCount(int count)
        {
            while (_gemPickRows.Count < count)
                _gemPickRows.Add(CreateGemPickRow(_gemPickContent, _gemPickRows.Count));
        }

        /// <summary>
        /// One pooled world row: dark plate, owner rail, name and level, gem bar with numbers.
        /// The whole row is the button that selects this planet for the open team and closes the list.
        /// </summary>
        GemPlanetPickRow CreateGemPickRow(Transform parent, int index)
        {
            var go = new GameObject("GemPick_" + index, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button));
            go.transform.SetParent(parent, false);
            var plate = go.GetComponent<Image>();
            plate.sprite = GetWhiteSprite();
            plate.color = new Color(0.03f, 0.045f, 0.07f, 0.96f);
            plate.raycastTarget = true;

            var button = go.GetComponent<Button>();
            button.targetGraphic = plate;
            button.transition = Selectable.Transition.None;
            button.navigation = new Navigation { mode = Navigation.Mode.None };

            var row = new GemPlanetPickRow
            {
                Root = go,
                Rect = go.GetComponent<RectTransform>(),
                Plate = plate,
            };
            button.onClick.AddListener(() => SelectGemPlanetForViewedTeam(row.PlanetId));

            var accent = CreateUiImage(go.transform, "Accent", Color.white);
            var accentRt = accent.rectTransform;
            accentRt.anchorMin = new Vector2(0f, 0f);
            accentRt.anchorMax = new Vector2(0f, 1f);
            accentRt.pivot = new Vector2(0f, 0.5f);
            accentRt.anchoredPosition = Vector2.zero;
            accentRt.sizeDelta = new Vector2(3f, 0f);
            row.Accent = accent;

            var title = CreateTmp(go.transform, "Title", 12f, TextAlignmentOptions.MidlineLeft,
                new Color(0.92f, 0.95f, 1f, 1f));
            var titleRt = title.rectTransform;
            titleRt.anchorMin = new Vector2(0f, 1f);
            titleRt.anchorMax = new Vector2(1f, 1f);
            titleRt.pivot = new Vector2(0.5f, 1f);
            titleRt.anchoredPosition = new Vector2(0f, -2f);
            titleRt.sizeDelta = new Vector2(-16f, 16f);
            titleRt.offsetMin = new Vector2(10f, titleRt.offsetMin.y);
            titleRt.offsetMax = new Vector2(-6f, titleRt.offsetMax.y);
            title.fontStyle = FontStyles.Bold;
            title.richText = true;
            row.Title = title;

            var trackGo = new GameObject("Track", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            trackGo.transform.SetParent(go.transform, false);
            var trackRt = trackGo.GetComponent<RectTransform>();
            trackRt.anchorMin = new Vector2(0f, 0f);
            trackRt.anchorMax = new Vector2(1f, 0f);
            trackRt.pivot = new Vector2(0.5f, 0f);
            trackRt.anchoredPosition = new Vector2(0f, 3f);
            trackRt.sizeDelta = new Vector2(-16f, 14f);
            trackRt.offsetMin = new Vector2(10f, trackRt.offsetMin.y);
            trackRt.offsetMax = new Vector2(-6f, trackRt.offsetMax.y);
            var track = trackGo.GetComponent<Image>();
            track.sprite = GetWhiteSprite();
            track.color = new Color(0.04f, 0.055f, 0.09f, 0.95f);
            track.raycastTarget = false;

            var fillGo = new GameObject("Fill", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            fillGo.transform.SetParent(trackGo.transform, false);
            StretchFull(fillGo.GetComponent<RectTransform>());
            var fill = fillGo.GetComponent<Image>();
            fill.sprite = GetWhiteSprite();
            fill.type = Image.Type.Filled;
            fill.fillMethod = Image.FillMethod.Horizontal;
            fill.fillOrigin = (int)Image.OriginHorizontal.Left;
            fill.fillAmount = 0f;
            fill.raycastTarget = false;
            row.Fill = fill;

            var value = CreateTmp(trackGo.transform, "Value", 10f, TextAlignmentOptions.Center,
                new Color(0.94f, 0.96f, 1f, 1f));
            StretchFull(value.rectTransform);
            value.fontStyle = FontStyles.Bold;
            value.outlineWidth = 0.18f;
            value.outlineColor = new Color32(0, 0, 0, 220);
            row.Value = value;

            return row;
        }

        /// <summary>Pins one picker row under the previous one. Width follows the list.</summary>
        static void PlaceGemPickRow(RectTransform rt, float yFromTop)
        {
            if (rt == null)
                return;

            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, -yFromTop);
            rt.sizeDelta = new Vector2(-8f, GemPickRowHeight);
        }

        /// <summary>
        /// Writes one world's name, level, and gem fill. Skips TMP when those integers match
        /// the last paint for this row. Selection still updates the plate every time it flips.
        /// </summary>
        void PaintGemPickRow(GemPlanetPickRow row, MinimapBlipAnchor planet, bool selected)
        {
            if (row == null || planet == null)
                return;

            int level = Mathf.Max(1, planet.PlanetLevel);
            float max = EcsGameBridge.GetPlanetLevelGemCap(planet.PlanetId, level);
            int cap = Mathf.Max(0, Mathf.RoundToInt(max));
            int shown = Mathf.Clamp(Mathf.RoundToInt(planet.CurrentGems), 0, cap);
            bool rebound = row.PlanetId != planet.PlanetId || row.ShownLevel != level;
            row.PlanetId = planet.PlanetId;

            if (rebound || row.ShownTeam != planet.Team)
            {
                row.ShownTeam = planet.Team;
                if (row.Accent != null)
                    row.Accent.color = GemFillForOwner(planet.Team);
            }

            if (row.Fill != null)
            {
                row.Fill.color = GemFillForOwner(planet.Team);
                row.Fill.fillAmount = cap > 0 ? shown / (float)cap : 0f;
            }

            if (row.Title != null && rebound)
            {
                row.ShownLevel = level;
                row.Title.text = FormatGemBarTitle(
                    ResolveWorldName(planet.PlanetId, planet.IsHomePlanet, planet.ShipFamilyConfigIndex),
                    level,
                    known: true);
            }

            if (row.Value != null && (rebound || shown != row.ShownCurrent || cap != row.ShownMax))
            {
                row.ShownCurrent = shown;
                row.ShownMax = cap;
                row.Value.text = shown + " / " + cap;
            }

            if (row.Plate != null && (selected != row.ShownSelected || rebound))
            {
                row.ShownSelected = selected;
                // Selected world is a lighter plate so the tracked bar is obvious in the stack.
                row.Plate.color = selected
                    ? new Color(0.08f, 0.12f, 0.18f, 0.98f)
                    : new Color(0.03f, 0.045f, 0.07f, 0.96f);
            }
        }

        /// <summary>
        /// Finds a home or neutral blip with this <paramref name="planetId"/>.
        /// Walks the minimap lists only — those already carry <c>CurrentGems</c> and level.
        /// </summary>
        /// <param name="planetId">Stable planet id. 0 never matches.</param>
        /// <returns>The blip, or null when that world has not streamed in yet.</returns>
        MinimapBlipAnchor FindPlanetAnchor(int planetId)
        {
            if (_entitySync == null || planetId == 0)
                return null;

            MinimapBlipAnchor found = FindPlanetInList(_entitySync.HomePlanets, planetId);
            if (found != null)
                return found;

            return FindPlanetInList(_entitySync.Planets, planetId);
        }

        /// <summary>Linear search of one minimap planet list. Lists are small (homes plus neutrals).</summary>
        static MinimapBlipAnchor FindPlanetInList(IReadOnlyList<MinimapBlipAnchor> anchors, int planetId)
        {
            if (anchors == null)
                return null;

            for (int i = 0; i < anchors.Count; i++)
            {
                MinimapBlipAnchor anchor = anchors[i];
                if (anchor != null && anchor.PlanetId == planetId)
                    return anchor;
            }

            return null;
        }

        /// <summary>
        /// True when <paramref name="planetId"/> is a team home (1–5). Used only to pick a
        /// place name before the blip exists. Live blips use their own <c>IsHomePlanet</c> flag.
        /// </summary>
        static bool IsHomePlanetId(int planetId)
        {
            return planetId >= (int)TeamId.TeamA && planetId <= (int)TeamId.TeamE;
        }

        /// <summary>
        /// Player-facing world name (Helios, Aetheris, …), same catalog the world label uses.
        /// Designer <c>planetName</c> on the family config wins when that asset is present.
        /// </summary>
        static string ResolveWorldName(int planetId, bool isHome, int familyIndex)
        {
            if (planetId == 0)
                return string.Empty;

            if (s_PlanetNames == null)
                s_PlanetNames = Resources.Load<PlanetShipFamilyConfig>("PlanetShipFamilyConfig");

            if (s_PlanetNames != null)
                return s_PlanetNames.GetPlanetDisplayName(planetId, isHome, familyIndex);

            return PlanetDisplayNames.Resolve(planetId, isHome);
        }

        /// <summary>
        /// Fill tint for the world that owns this reservoir. Unowned worlds use ice so the
        /// track still shows a fill without pretending they belong to the open team tab.
        /// </summary>
        static Color GemFillForOwner(TeamId owner)
        {
            if (owner == TeamId.None)
                return new Color(0.45f, 0.62f, 0.82f, 0.92f);

            Color color = owner.ToColor();
            color.a = 0.92f;
            return color;
        }

        /// <summary>
        /// Paints the world name, level, fill, and current/max under the team score.
        /// Skips TMP writes when those values have not changed — assigning <c>.text</c> allocates.
        /// </summary>
        /// <param name="planetName">Catalog place name. Empty becomes "WORLD" once the blip is known.</param>
        /// <param name="level">Planet level. Ignored while <paramref name="known"/> is false.</param>
        /// <param name="current">Reservoir gems.</param>
        /// <param name="max">Cap for <paramref name="level"/> (100 at level 1, doubles each level).</param>
        /// <param name="fillColor">Owner tint, including alpha.</param>
        /// <param name="known">False until a minimap blip for this planet exists.</param>
        /// <param name="planetId">Stable id, so the title can change when the landing target changes.</param>
        void PaintPlanetGemBar(
            string planetName,
            int level,
            float current,
            float max,
            Color fillColor,
            bool known,
            int planetId)
        {
            if (_gemFill == null)
                return;

            int cap = known ? Mathf.Max(0, Mathf.RoundToInt(max)) : 0;
            int shown = known ? Mathf.Clamp(Mathf.RoundToInt(current), 0, cap) : 0;
            float ratio = cap > 0 ? shown / (float)cap : 0f;

            // Owner tint on the filled portion. Empty track stays the dark plate behind it.
            _gemFill.color = fillColor;
            _gemFill.fillAmount = ratio;

            if (_gemValueText != null &&
                (known != _gemShownKnown || shown != _gemShownCurrent || cap != _gemShownMax))
            {
                _gemShownCurrent = shown;
                _gemShownMax = cap;
                // Numbers live in the track. The name and level are the caption above it.
                _gemValueText.text = known ? shown + " / " + cap : "- / -";
            }

            if (_gemTitleText != null &&
                (planetId != _gemShownPlanetId || level != _gemShownLevel || known != _gemShownKnown))
            {
                _gemShownPlanetId = planetId;
                _gemShownLevel = level;
                _gemTitleText.text = FormatGemBarTitle(planetName, level, known);
            }

            _gemShownKnown = known;
        }

        /// <summary>
        /// Caption above the track: place name, then the level in the ice caption color.
        /// A dash until a blip exists, so a missing ghost is not labeled level 0.
        /// </summary>
        static string FormatGemBarTitle(string planetName, int level, bool known)
        {
            if (!known)
                return "—";

            string name = string.IsNullOrEmpty(planetName) ? "WORLD" : planetName;
            int shownLevel = Mathf.Max(1, level);
            return name + "  <size=85%><color=#9EB6D8>LV." + shownLevel + "</color></size>";
        }

        /// <summary>
        /// Sets a header label's layout width to the rendered line so the flexible spacer
        /// can shove the score to the far right instead of leaving a gap inside the text.
        /// </summary>
        static void FitHeaderLabelWidth(TextMeshProUGUI label)
        {
            if (label == null)
                return;

            label.ForceMeshUpdate();
            var le = label.GetComponent<LayoutElement>();
            if (le == null)
                return;

            le.preferredWidth = Mathf.Max(8f, Mathf.Ceil(label.preferredWidth));
        }

        /// <summary>
        /// Uses the same Shift face as the brakes / fire-type keycaps when that font is in Resources.
        /// Falls back to the leaderboard face when the asset is missing.
        /// </summary>
        static void ApplyKeycapFont(TextMeshProUGUI tmp)
        {
            if (tmp == null)
                return;

            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            if (font != null)
                tmp.font = font;
        }

        // =========================================================================
        // Layout — pinned to minimap rect size (never renderer bounds)
        // =========================================================================

        /// <summary>
        /// Width = minimap width. Job squares sit under each eligible row. Bottom sits
        /// just above the minimap. Uses <see cref="RectTransform.rect"/> only — blip
        /// children must not affect layout.
        /// </summary>
        void UpdatePanelLayoutIfNeeded()
        {
            if (_panelRect == null || _layoutSpace == null)
                return;

            if (_minimapRect == null)
                CacheSceneRefs();

            float width = fallbackWidth;
            float minimapHeight = fallbackWidth;

            if (_minimapRect != null)
            {
                // [TITAN-ORBIT] Read the widget's own rect — ignore moving blip children.
                width = Mathf.Max(120f, _minimapRect.rect.width);
                minimapHeight = Mathf.Max(120f, _minimapRect.rect.height);
            }

            // HUD is a full-stretch overlay. Minimap sits flush bottom-right of the same canvas,
            // so its top edge in HUD local space is yMin + minimapHeight.
            float bottomY = _layoutSpace.rect.yMin + minimapHeight + gapAboveMinimap;
            float topY = _layoutSpace.rect.yMax - topMargin;
            float height = Mathf.Max(120f, topY - bottomY);

            var signature = new Vector4(width, height, minimapHeight, topMargin);
            if ((signature - _lastLayoutSignature).sqrMagnitude < 0.01f)
                return;
            _lastLayoutSignature = signature;

            _panelRect.anchorMin = new Vector2(1f, 1f);
            _panelRect.anchorMax = new Vector2(1f, 1f);
            _panelRect.pivot = new Vector2(1f, 1f);
            _panelRect.anchoredPosition = new Vector2(0f, -topMargin);
            _panelRect.sizeDelta = new Vector2(width, height);
        }

        // =========================================================================
        // Data refresh
        // =========================================================================

        /// <summary>
        /// Rebuilds the planet-control bar and sorted rows for the viewed team from minimap
        /// planet/ship anchors + the name cache. No ECS entity gathers.
        /// </summary>
        void RefreshRows()
        {
            if (_panelRoot == null || _titleText == null || _contentRect == null)
                return;

            CacheSceneRefs();

            int teamCount = GetActiveTeamCount();

            // --- Open on the joined team; do not commit Team A before the pick lands ---
            FollowJoinedTeamIfNeeded(teamCount);
            if (_viewedTeamIndex < 0)
                _viewedTeamIndex = 0;

            _viewedTeamIndex = Mathf.Clamp(_viewedTeamIndex, 0, teamCount - 1);
            TeamId viewedTeam = IndexToTeam(_viewedTeamIndex);
            Color teamColor = viewedTeam.ToColor();

            if (_accentStripe != null)
                _accentStripe.color = new Color(teamColor.r, teamColor.g, teamColor.b, 0.95f);

            // Transparent black panel — team wash only on the left edge stripe.
            if (_panelBg != null)
                _panelBg.color = new Color(0f, 0f, 0f, 0.72f);

            // --- Planet-control tabs (full width = every world that can be owned) ---
            CountPlanetOwnership(teamCount, out int capturableTotal);
            PaintPlanetControlBar(teamCount, _viewedTeamIndex, _planetCountsByTeam, capturableTotal);

            int viewedOwned = _viewedTeamIndex >= 0 && _viewedTeamIndex < _planetCountsByTeam.Length
                ? _planetCountsByTeam[_viewedTeamIndex]
                : 0;

            // --- Collect ships from presentation cache ---
            // [TITAN-ORBIT] Anchors are filled by MinimapEcsEntitySync under join-safe rules.
            _teamShips.Clear();
            IReadOnlyList<MinimapBlipAnchor> ships = _entitySync != null ? _entitySync.Ships : null;
            if (ships != null)
            {
                for (int i = 0; i < ships.Count; i++)
                {
                    MinimapBlipAnchor a = ships[i];
                    if (a == null || a.Kind != MinimapBlipKind.Ship)
                        continue;
                    if (a.Team != viewedTeam || a.AwaitingTeamSelection)
                        continue;
                    _teamShips.Add(a);
                }
            }

            // Team score is every member's match score, including an empty roster (0).
            // Painted before the empty-list return so the header stays.
            int teamScore = SumAnchorScores(_teamShips);
            ApplyViewedTeamHeader(viewedTeam, teamScore, viewedOwned, capturableTotal);

            // This team's world — home until they pick, then the planet remembered for this tab.
            RefreshPlanetGemBar(viewedTeam);
            if (_gemPickerOpen)
                RefreshGemPlanetPicker();

            if (_teamShips.Count == 0)
            {
                for (int i = 0; i < _rows.Count; i++)
                    _rows[i].Root.SetActive(false);
                if (_emptyText != null)
                {
                    _emptyText.gameObject.SetActive(true);
                    _emptyText.text = "No players on this team.";
                }
                LayoutScoreboard(0, 0);
                return;
            }

            if (_emptyText != null)
                _emptyText.gameObject.SetActive(false);

            EcsGameBridge.RefreshPlayerDisplayNameCache();

            _sorted.Clear();
            for (int i = 0; i < _teamShips.Count; i++)
            {
                MinimapBlipAnchor a = _teamShips[i];
                int kills = Mathf.Max(0, a.Kills);
                int gems = Mathf.Max(0, a.GemsDeposited);
                int people = Mathf.Max(0, a.PeopleDelivered);
                string player = EcsGameBridge.GetCachedPlayerDisplayName(a.OwnerNetworkId);
                // Title is the pilot only. Level and hull sit on the second line.
                string name = string.IsNullOrEmpty(player) ? "Pilot" : player;

                _sorted.Add(new RowData
                {
                    OwnerNetworkId = a.OwnerNetworkId,
                    Name = name,
                    AiFocus = a.AiFocus,
                    HullCaption = ResolveHullCaption(a),
                    BadgeId = EcsGameBridge.GetCachedPlayerBadgeId(a.OwnerNetworkId),
                    Kills = kills,
                    Gems = gems,
                    People = people,
                    Score = Mathf.Max(0, a.Score),
                    IsLocalPlayer = a.IsLocalPlayer,
                    IsDead = a.IsDead,
                });
            }

            // --- Earned category titles (same rules as nameplates / server snapshot) ---
            // Zero scores never win. Dead hulls stay on the list but cannot sit Command Deck.
            int bestKills = 0, bestGems = 0, bestPeople = 0;
            int bestKillerId = 0, bestMinerId = 0, bestTransporterId = 0;
            for (int i = 0; i < _sorted.Count; i++)
            {
                RowData r = _sorted[i];
                if (r.IsDead || r.OwnerNetworkId <= 0 || BotShipIds.IsBot(r.OwnerNetworkId))
                    continue;

                if (TeamCommandRoleRules.IsBetterTop(r.Kills, r.OwnerNetworkId, bestKills, bestKillerId))
                {
                    bestKills = r.Kills;
                    bestKillerId = r.OwnerNetworkId;
                }

                if (TeamCommandRoleRules.IsBetterTop(r.Gems, r.OwnerNetworkId, bestGems, bestMinerId))
                {
                    bestGems = r.Gems;
                    bestMinerId = r.OwnerNetworkId;
                }

                if (TeamCommandRoleRules.IsBetterTop(r.People, r.OwnerNetworkId, bestPeople, bestTransporterId))
                {
                    bestPeople = r.People;
                    bestTransporterId = r.OwnerNetworkId;
                }
            }

            int commanderCount = 0;
            for (int i = 0; i < _sorted.Count; i++)
            {
                RowData r = _sorted[i];
                r.IsCommander = TeamCommanderRules.HoldsCommandSeat(
                    r.OwnerNetworkId == bestKillerId,
                    r.OwnerNetworkId == bestMinerId,
                    r.OwnerNetworkId == bestTransporterId);
                _sorted[i] = r;
                if (r.IsCommander)
                    commanderCount++;
            }

            // --- Score rank (leaderboard place) ---
            // Assigned before we lift commanders to the deck so # still means combined score.
            _sorted.Sort((a, b) =>
            {
                int c = b.Score.CompareTo(a.Score);
                if (c != 0) return c;
                c = b.Kills.CompareTo(a.Kills);
                if (c != 0) return c;
                return a.OwnerNetworkId.CompareTo(b.OwnerNetworkId);
            });
            for (int i = 0; i < _sorted.Count; i++)
            {
                RowData r = _sorted[i];
                r.ScoreRank = i + 1;
                _sorted[i] = r;
            }

            // Command Deck first (earned seats), then crew. Inside each slice: score, kills, id.
            _sorted.Sort((a, b) =>
            {
                int c = b.IsCommander.CompareTo(a.IsCommander);
                if (c != 0) return c;
                c = b.Score.CompareTo(a.Score);
                if (c != 0) return c;
                c = b.Kills.CompareTo(a.Kills);
                if (c != 0) return c;
                return a.OwnerNetworkId.CompareTo(b.OwnerNetworkId);
            });

            EnsureRowCount(_sorted.Count);
            bool canEditOrders = CanEditViewedOrders();
            bool canEditOwn = CanEditOwnFocus();
            for (int i = 0; i < _sorted.Count; i++)
            {
                RowData r = _sorted[i];
                RowWidgets w = _rows[i];
                w.Root.SetActive(true);
                w.OwnerNetworkId = r.OwnerNetworkId;
                w.IsLocalPlayer = r.IsLocalPlayer;
                PaintPlayerRow(
                    w,
                    r.ScoreRank,
                    r.Name,
                    r.HullCaption,
                    r.Score,
                    r.IsCommander,
                    r.OwnerNetworkId == bestKillerId,
                    r.OwnerNetworkId == bestMinerId,
                    r.OwnerNetworkId == bestTransporterId);
                ApplyPlayerBadge(w, r.BadgeId);
                PaintMuteButton(w);
                bool own = r.IsLocalPlayer;
                bool bot = BotShipIds.IsBot(r.OwnerNetworkId);
                byte focus = own ? (byte)TheatricalAiFocusState.Current : r.AiFocus;
                PaintFocusRow(w, focus, own || bot, own ? canEditOwn : canEditOrders && bot);
            }

            for (int i = _sorted.Count; i < _rows.Count; i++)
                _rows[i].Root.SetActive(false);

            UpdatePanelLayoutIfNeeded();
            PaintFocusHeader(canEditOrders, canEditOwn);
            LayoutScoreboard(_sorted.Count, commanderCount);
        }

        /// <summary>
        /// True when the local player may change AI ships on the team currently open.
        /// That team must be their own, and they must hold a living command seat.
        /// No seat means the buttons stay visible and dead.
        /// </summary>
        bool CanEditViewedOrders()
        {
            if (!TryGetJoinedLocalTeam(out TeamId local))
                return false;

            TeamId viewed = IndexToTeam(_viewedTeamIndex);
            if (viewed != local)
                return false;

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (localId <= 0)
                return false;

            return ShipTopOfTeamRoles.HoldsCommandSeat(local, localId);
        }

        /// <summary>
        /// True when the open roster is the local player's team, so their row can
        /// change the idle-autopilot mask. That does not require a command seat.
        /// Bot orders still do.
        /// </summary>
        bool CanEditOwnFocus()
        {
            if (!TryGetJoinedLocalTeam(out TeamId local))
                return false;
            return IndexToTeam(_viewedTeamIndex) == local;
        }

        /// <summary>
        /// Lights the five job squares under the player lines. Shown for spawned bots
        /// and for the local ship. Other players leave that band hidden.
        /// Clicks raycast only while <paramref name="canEdit"/> is true.
        /// </summary>
        static void PaintFocusRow(RowWidgets w, byte rawMask, bool show, bool canEdit)
        {
            if (w == null || w.FocusRoot == null)
                return;

            w.FocusRoot.SetActive(show);
            // Player lines keep the full width. The square band only reserves height when it is open.
            if (w.Details != null)
                w.Details.offsetMin = new Vector2(0f, show ? FocusBandHeight : 0f);
            if (!show || w.FocusPlates == null)
                return;

            // Zero is idle for both. Sanitize keeps a cleared local mask cleared.
            // ResolveSpawned does the same for a bot. Spawn writes Classic, not zero.
            TheatricalAiFocus mask = w.IsLocalPlayer
                ? TheatricalAiFocusState.Sanitize((TheatricalAiFocus)rawMask)
                : TheatricalAiFocusRules.ResolveSpawned(rawMask);
            for (int i = 0; i < FocusBits.Length && i < w.FocusPlates.Length; i++)
            {
                bool on = TheatricalAiFocusRules.Has(mask, FocusBits[i]);
                w.FocusPlates[i].color = on ? FocusOn : FocusOff;
                // Stay a hover target when the click is locked, so the tip still opens.
                w.FocusPlates[i].raycastTarget = true;
                if (w.FocusIcons != null && i < w.FocusIcons.Length && w.FocusIcons[i] != null)
                {
                    Color glyph = on ? FocusLabelOn : FocusLabelOff;
                    if (!canEdit)
                        glyph.a *= 0.45f;
                    w.FocusIcons[i].color = glyph;
                }
                if (w.FocusButtons != null && i < w.FocusButtons.Length && w.FocusButtons[i] != null)
                    w.FocusButtons[i].interactable = canEdit;
            }
        }

        /// <summary>
        /// Paints the sticky job squares from the ships this player can change:
        /// their own hull, and bots when they hold a command seat. All-on is cyan.
        /// Mixed is dimmer. All-off is quiet.
        /// </summary>
        void PaintFocusHeader(bool canEditOrders, bool canEditOwn)
        {
            if (_focusHeaderPlates == null)
                return;

            int ships = 0;
            for (int i = 0; i < _sorted.Count; i++)
            {
                if (RowFocusEditable(_sorted[i], canEditOrders, canEditOwn))
                    ships++;
            }

            bool allow = ships > 0;
            if (_focusHeaderRoot != null)
                _focusHeaderRoot.SetActive(allow);
            if (_scrollRect != null)
            {
                var scrollRt = _scrollRect.transform as RectTransform;
                if (scrollRt != null)
                {
                    float top = _focusChromeTop + (allow ? FocusChromeHeight : 0f);
                    scrollRt.offsetMax = new Vector2(-PanelSidePad, -top);
                }
            }

            for (int col = 0; col < FocusBits.Length && col < _focusHeaderPlates.Length; col++)
            {
                int onCount = 0;
                for (int i = 0; i < _sorted.Count; i++)
                {
                    RowData row = _sorted[i];
                    if (!RowFocusEditable(row, canEditOrders, canEditOwn))
                        continue;
                    if (TheatricalAiFocusRules.Has(FocusMask(row), FocusBits[col]))
                        onCount++;
                }

                Color plate = FocusOff;
                Color label = FocusLabelOff;
                if (ships > 0 && onCount == ships)
                {
                    plate = FocusOn;
                    label = FocusLabelOn;
                }
                else if (onCount > 0)
                {
                    plate = FocusMixed;
                    label = FocusLabelOn;
                }

                _focusHeaderPlates[col].color = plate;
                _focusHeaderPlates[col].raycastTarget = allow;
                if (_focusHeaderButtons != null && col < _focusHeaderButtons.Length && _focusHeaderButtons[col] != null)
                    _focusHeaderButtons[col].interactable = allow;
                if (_focusHeaderIcons != null && col < _focusHeaderIcons.Length && _focusHeaderIcons[col] != null)
                    _focusHeaderIcons[col].color = label;
            }
        }

        /// <summary>
        /// True when this row's jobs can be changed from here. The local ship uses
        /// the idle-autopilot mask. Bots need a command seat on this team.
        /// </summary>
        static bool RowFocusEditable(RowData row, bool canEditOrders, bool canEditOwn)
        {
            if (row.IsLocalPlayer)
                return canEditOwn;
            return canEditOrders && BotShipIds.IsBot(row.OwnerNetworkId);
        }

        /// <summary>
        /// Mask painted for one row. The local ship reads the saved autopilot bits.
        /// A bot reads the ghost byte. Zero on a bot is the classic four jobs.
        /// </summary>
        static TheatricalAiFocus FocusMask(RowData row)
        {
            if (row.IsLocalPlayer)
                return TheatricalAiFocusState.Current;
            return TheatricalAiFocusRules.ResolveSpawned(row.AiFocus);
        }

        /// <summary>
        /// Flips one job. The local ship writes <see cref="TheatricalAiFocusState"/>,
        /// which the input bridge copies onto the next command. A bot sends
        /// <see cref="SetBotAiFocusCommand"/>. Clearing the last bit idles that hull.
        /// </summary>
        void OnFocusBitClicked(RowWidgets w, int column)
        {
            if (w == null || column < 0 || column >= FocusBits.Length)
                return;

            TheatricalAiFocus bit = FocusBits[column];
            if (w.IsLocalPlayer)
            {
                if (!CanEditOwnFocus())
                    return;

                TheatricalAiFocus own = TheatricalAiFocusState.Current;
                bool ownOn = !TheatricalAiFocusRules.Has(own, bit);
                if (!TheatricalAiFocusRules.TrySetBit(own, bit, ownOn, out TheatricalAiFocus ownNext))
                    return;

                TheatricalAiFocusState.Current = ownNext;
                PaintFocusRow(w, (byte)ownNext, true, true);
                return;
            }

            if (!CanEditViewedOrders() || !BotShipIds.IsBot(w.OwnerNetworkId))
                return;

            byte raw = FindAnchorFocus(w.OwnerNetworkId);
            TheatricalAiFocus mask = TheatricalAiFocusRules.ResolveSpawned(raw);
            bool turnOn = !TheatricalAiFocusRules.Has(mask, bit);
            if (!TheatricalAiFocusRules.TrySetBit(mask, bit, turnOn, out TheatricalAiFocus next))
                return;

            WriteAnchorFocus(w.OwnerNetworkId, (byte)next);
            PaintFocusRow(w, (byte)next, true, true);
            BotAiFocusRpcClient.TrySend(w.OwnerNetworkId, (byte)bit, turnOn, applyAll: false);
        }

        /// <summary>
        /// Column header. If any ship this player can order is missing the bit,
        /// turn it on for all of them. If every one has it, turn it off. A hull
        /// whose last bit goes dark idles. Bots go through one RPC. The local
        /// ship updates the saved autopilot mask.
        /// </summary>
        void OnFocusColumnClicked(int column)
        {
            if (column < 0 || column >= FocusBits.Length)
                return;

            bool canEditOrders = CanEditViewedOrders();
            bool canEditOwn = CanEditOwnFocus();
            TheatricalAiFocus bit = FocusBits[column];
            bool anyOff = false;
            int ships = 0;
            for (int i = 0; i < _sorted.Count; i++)
            {
                RowData row = _sorted[i];
                if (!RowFocusEditable(row, canEditOrders, canEditOwn))
                    continue;
                ships++;
                if (!TheatricalAiFocusRules.Has(FocusMask(row), bit))
                    anyOff = true;
            }

            if (ships == 0)
                return;

            bool turnOn = anyOff;
            if (canEditOrders)
            {
                for (int i = 0; i < _teamShips.Count; i++)
                {
                    MinimapBlipAnchor anchor = _teamShips[i];
                    if (anchor == null || !BotShipIds.IsBot(anchor.OwnerNetworkId))
                        continue;
                    TheatricalAiFocus mask = TheatricalAiFocusRules.ResolveSpawned(anchor.AiFocus);
                    if (TheatricalAiFocusRules.TrySetBit(mask, bit, turnOn, out TheatricalAiFocus next))
                        anchor.AiFocus = (byte)next;
                }

                BotAiFocusRpcClient.TrySend(0, (byte)bit, turnOn, applyAll: true);
            }

            if (canEditOwn &&
                TheatricalAiFocusRules.TrySetBit(
                    TheatricalAiFocusState.Current, bit, turnOn, out TheatricalAiFocus ownNext))
                TheatricalAiFocusState.Current = ownNext;

            RefreshRows();
        }

        /// <summary>Job mask currently on the viewed-team anchor, or 0 when the blip is gone.</summary>
        byte FindAnchorFocus(int networkId)
        {
            for (int i = 0; i < _teamShips.Count; i++)
            {
                MinimapBlipAnchor anchor = _teamShips[i];
                if (anchor != null && anchor.OwnerNetworkId == networkId)
                    return anchor.AiFocus;
            }

            return 0;
        }

        /// <summary>Optimistic paint. The ghost overwrites this on the next sync.</summary>
        void WriteAnchorFocus(int networkId, byte mask)
        {
            for (int i = 0; i < _teamShips.Count; i++)
            {
                MinimapBlipAnchor anchor = _teamShips[i];
                if (anchor != null && anchor.OwnerNetworkId == networkId)
                    anchor.AiFocus = mask;
            }
        }

        /// <summary>
        /// Second line for one player: authored ship name and ladder level.
        /// Live ghosts already store branch, family, and Titan index on the blip.
        /// Off-screen ships get the same fields from the scoreboard packet.
        /// A position-only blip has a level but not which hull, so we print the level
        /// alone instead of guessing the home-family starter.
        /// </summary>
        string ResolveHullCaption(MinimapBlipAnchor anchor)
        {
            if (anchor == null)
                return string.Empty;

            int level = Mathf.Max(1, anchor.ShipLevel);
            int branch = anchor.BranchIndex;
            int family = anchor.ShipFamilyConfigIndex;
            int mega = anchor.MegaCatalogIndex;
            bool isMega = anchor.IsMega;
            bool known = anchor.HullIdentityKnown;
            int ownerId = anchor.OwnerNetworkId;

            // --- Reuse the last line while this hull has not changed ---
            if (ownerId > 0)
            {
                for (int i = 0; i < _hullCaptions.Length; i++)
                {
                    HullCaptionSlot slot = _hullCaptions[i];
                    if (slot.OwnerNetworkId != ownerId || slot.Caption == null)
                        continue;
                    if (slot.Level == level
                        && slot.Branch == branch
                        && slot.Family == family
                        && slot.MegaCatalog == mega
                        && slot.IsMega == isMega
                        && slot.Known == known)
                        return slot.Caption;
                    break;
                }
            }

            string caption = BuildHullCaption(known, isMega, level, branch, family, mega);
            if (ownerId > 0)
                StoreHullCaption(ownerId, level, branch, family, mega, isMega, known, caption);
            return caption;
        }

        /// <summary>
        /// Writes one caption into the reuse table. An existing owner keeps their slot.
        /// A new owner takes an empty slot, then the oldest once the table is full.
        /// </summary>
        void StoreHullCaption(
            int ownerId,
            int level,
            int branch,
            int family,
            int mega,
            bool isMega,
            bool known,
            string caption)
        {
            int empty = -1;
            for (int i = 0; i < _hullCaptions.Length; i++)
            {
                int id = _hullCaptions[i].OwnerNetworkId;
                if (id == ownerId)
                {
                    empty = i;
                    break;
                }

                if (id == 0 && empty < 0)
                    empty = i;
            }

            if (empty < 0)
            {
                empty = _hullCaptionCursor % _hullCaptions.Length;
                _hullCaptionCursor++;
            }

            _hullCaptions[empty] = new HullCaptionSlot
            {
                OwnerNetworkId = ownerId,
                Level = level,
                Branch = branch,
                Family = family,
                MegaCatalog = mega,
                IsMega = isMega,
                Known = known,
                Caption = caption,
            };
        }

        /// <summary>
        /// Second line: fleet, then level and the hull the Orbit Menu prints.
        /// Authored names start with the family ("Astro Eagle Hawk"), so that prefix
        /// is dropped and the line reads "Astro Eagle - Lv 4 Hawk". Titans use the
        /// catalog display name as the ship. An unknown hull keeps the fleet and level.
        /// </summary>
        static string BuildHullCaption(bool known, bool isMega, int level, int branch, int family, int megaCatalog)
        {
            if (s_PlanetNames == null)
                s_PlanetNames = Resources.Load<PlanetShipFamilyConfig>("PlanetShipFamilyConfig");

            string fleet = s_PlanetNames != null
                ? s_PlanetNames.GetFamilyDisplayName(family)
                : string.Empty;
            string levelLabel = "Lv " + Mathf.Max(1, level);

            if (!known)
                return JoinHullCaption(fleet, levelLabel, null);

            string ship = null;
            if (isMega)
            {
                MegaShipCatalog catalog = MegaShipCatalog.Load();
                if (catalog != null)
                    ship = catalog.GetDisplayName(megaCatalog);
            }
            else if (s_PlanetNames != null)
            {
                // Same hint ShipStatApplyLogic uses: planet id is ignored once the family index is valid.
                bool isHome = family == PlanetShipFamilyAssignment.HomeFamilyConfigIndex;
                int planetIdHint = isHome ? 0 : 100;
                string chassisId = s_PlanetNames.GetChassisIdForLadderSlot(
                    planetIdHint,
                    level,
                    branch,
                    isHome,
                    family);
                if (!string.IsNullOrEmpty(chassisId))
                    ship = s_PlanetNames.GetUpgradeTreeShipNameForChassisId(chassisId);
            }

            return JoinHullCaption(fleet, levelLabel, StripLeadingFleet(ship, fleet));
        }

        /// <summary>"Astro Eagle - Lv 4 Hawk". Missing pieces drop out instead of leaving a stray dash.</summary>
        static string JoinHullCaption(string fleet, string levelLabel, string ship)
        {
            bool hasFleet = !string.IsNullOrEmpty(fleet);
            bool hasShip = !string.IsNullOrEmpty(ship);
            if (!hasFleet && !hasShip)
                return levelLabel ?? string.Empty;
            if (!hasFleet)
                return hasShip ? levelLabel + " " + ship : levelLabel;
            if (!hasShip)
                return fleet + " - " + levelLabel;
            return fleet + " - " + levelLabel + " " + ship;
        }

        /// <summary>
        /// Drops a leading family label from an authored hull name.
        /// "Astro Eagle Hawk" with fleet "Astro Eagle" becomes "Hawk".
        /// A name that is only the fleet stays as-is.
        /// </summary>
        static string StripLeadingFleet(string ship, string fleet)
        {
            if (string.IsNullOrEmpty(ship) || string.IsNullOrEmpty(fleet))
                return ship ?? string.Empty;
            if (ship.Length <= fleet.Length)
                return ship;
            if (!ship.StartsWith(fleet, System.StringComparison.OrdinalIgnoreCase))
                return ship;
            if (ship[fleet.Length] != ' ')
                return ship;
            string rest = ship.Substring(fleet.Length + 1).Trim();
            return string.IsNullOrEmpty(rest) ? ship : rest;
        }

        /// <summary>
        /// Paints one scoreboard row. Earned Command Deck seats get gold wash,
        /// a left rail, and a CDR pip. Crew rows stay ice-dark.
        /// </summary>
        static void PaintPlayerRow(
            RowWidgets w,
            int rank,
            string name,
            string hullCaption,
            int score,
            bool commander,
            bool isKiller,
            bool isMiner,
            bool isTransporter)
        {
            if (w == null)
                return;

            if (w.RankText != null)
            {
                w.RankText.text = "#" + rank;
                w.RankText.color = commander
                    ? CommanderGold
                    : new Color(0.85f, 0.90f, 1f);
                w.RankText.fontStyle = commander ? FontStyles.Bold : FontStyles.Normal;
            }

            if (w.NameText != null)
            {
                w.NameText.text = name;
                w.NameText.color = commander ? CommanderName : FleetNameColor;
            }

            // Hull line stays a caption so the gold score and the player name stay the scan line.
            if (w.ShipText != null)
            {
                w.ShipText.text = string.IsNullOrEmpty(hullCaption) ? string.Empty : hullCaption;
                w.ShipText.color = commander
                    ? new Color(0.85f, 0.74f, 0.42f, 0.95f)
                    : CrewCaption;
            }

            if (w.ScoreText != null)
            {
                w.ScoreText.text = score.ToString();
                w.ScoreText.color = commander
                    ? CommanderGold
                    : new Color(0.95f, 0.86f, 0.55f);
            }

            if (w.Background != null)
            {
                if (commander)
                    w.Background.color = rank % 2 == 1 ? CommanderWashA : CommanderWashB;
                else
                    w.Background.color = new Color(0f, 0f, 0f, rank % 2 == 1 ? 0.30f : 0.18f);
            }

            if (w.CommanderRail != null)
            {
                w.CommanderRail.enabled = commander;
                w.CommanderRail.color = CommanderGold;
            }

            if (w.CommanderGlow != null)
            {
                w.CommanderGlow.enabled = commander;
                w.CommanderGlow.color = new Color(CommanderGold.r, CommanderGold.g, CommanderGold.b, 0.18f);
            }

            PopulateBadges(w.BadgeContainer, isKiller, isMiner, isTransporter);
        }

        /// <summary>
        /// Shows or hides the comms mute cell and paints open vs muted chrome.
        /// Hidden on the local row and on editor demo rows (OwnerNetworkId ≤ 0).
        /// </summary>
        /// <param name="w">Pooled row whose <see cref="RowWidgets.OwnerNetworkId"/> is current.</param>
        static void PaintMuteButton(RowWidgets w)
        {
            if (w == null || w.MuteRoot == null)
                return;

            int ownerId = w.OwnerNetworkId;
            int localId = EcsGameBridge.GetLocalNetworkId();

            // --- Who can be muted ---
            // Hide on self (NetworkId or anchor flag) and on editor demo rows (id ≤ 0).
            bool show = ownerId > 0 && !w.IsLocalPlayer && (localId <= 0 || ownerId != localId);
            w.MuteRoot.SetActive(show);
            if (!show)
                return;

            // --- Heard vs muted ---
            // Open speaker = this client still shows their callouts.
            // Slashed speaker = this client dropped their chips and path pings.
            bool muted = CommsMuteList.IsMuted(ownerId);
            if (w.MuteFill != null)
                w.MuteFill.color = MuteFill;

            if (w.MuteIcon != null)
            {
                w.MuteIcon.sprite = GetCommsSpeakerSprite(muted);
                w.MuteIcon.color = muted ? MuteClosedCaption : MuteOpenCaption;
            }
        }

        /// <summary>
        /// [UNITY] Mute button click. Toggles <see cref="CommsMuteList"/> for the
        /// NetworkId stored on this pooled row (not the click index). Live chips
        /// from that speaker die on the next presenter tick.
        /// </summary>
        static void OnMuteClicked(RowWidgets w)
        {
            // --- Guard ---
            // Pooled rows can be reused; OwnerNetworkId is the live occupant, not the
            // row index. Never mute yourself — hide the button and refuse the click.
            if (w == null || w.OwnerNetworkId <= 0 || w.IsLocalPlayer)
                return;

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (localId > 0 && w.OwnerNetworkId == localId)
                return;

            // --- Toggle + repaint ---
            // Inbox drops the next callout. TickBubbles kills chips already on screen.
            CommsMuteList.Toggle(w.OwnerNetworkId);
            PaintMuteButton(w);
        }

        /// <summary>Grows/shrinks the row pool.</summary>
        void EnsureRowCount(int count)
        {
            while (_rows.Count < count)
                _rows.Add(CreateRow(_rows.Count));

            while (_rows.Count > count + MaxKeepExtraRows)
            {
                int last = _rows.Count - 1;
                if (_rows[last].Root != null)
                    Destroy(_rows[last].Root);
                _rows.RemoveAt(last);
            }
        }

        /// <summary>
        /// Stacks the Command Deck banner + earned commander rows, then the crew banner +
        /// remaining rows. Banners hide when that slice is empty. An empty team at match
        /// start shows no Command Deck — seats are earned, not given to rank 1–3.
        /// </summary>
        /// <param name="visibleCount">How many player rows are on this team.</param>
        /// <param name="commanderCount">How many of those rows hold a living title.</param>
        void LayoutScoreboard(int visibleCount, int commanderCount)
        {
            if (_contentRect == null || _viewportRect == null)
                return;

            int commanders = Mathf.Clamp(commanderCount, 0, Mathf.Min(TeamCommanderRules.Slots, Mathf.Max(0, visibleCount)));
            int crew = Mathf.Max(0, visibleCount - commanders);
            float contentWidth = Mathf.Max(1f, _viewportRect.rect.width);
            float rowWidth = Mathf.Max(1f, contentWidth - ContentPadding * 2f);
            float y = -ContentPadding;

            y = PlaceSectionBanner(_commandDeckBanner, y, rowWidth, commanders > 0, true);
            for (int i = 0; i < commanders && i < _rows.Count; i++)
            {
                y = PlaceScoreRow(_rows[i], y, rowWidth, RowHeightFor(_rows[i], commander: true));
            }

            if (commanders > 0 && crew > 0)
                y -= CommandDeckAfterGap - RowSpacing;

            y = PlaceSectionBanner(_crewBanner, y, rowWidth, crew > 0, false);
            for (int i = commanders; i < visibleCount && i < _rows.Count; i++)
            {
                y = PlaceScoreRow(_rows[i], y, rowWidth, RowHeightFor(_rows[i], commander: false));
            }

            float needed = ContentPadding - y + ContentPadding;
            float viewportH = Mathf.Max(1f, _viewportRect.rect.height);
            _contentRect.sizeDelta = new Vector2(contentWidth, Mathf.Max(viewportH, needed));
        }

        /// <summary>
        /// Pins a Command Deck / CREW banner under the current cursor. Hidden banners
        /// take no height so a solo team does not leave a dead CREW strip.
        /// </summary>
        static float PlaceSectionBanner(
            SectionBanner banner,
            float y,
            float width,
            bool show,
            bool commandDeck)
        {
            if (banner == null || banner.Root == null)
                return y;

            banner.Root.SetActive(show);
            if (!show)
                return y;

            var rt = banner.Root.transform as RectTransform;
            if (rt == null)
                return y;

            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(ContentPadding, y);
            rt.sizeDelta = new Vector2(width, SectionBannerHeight);

            if (banner.Label != null)
            {
                banner.Label.text = commandDeck ? "COMMANDERS" : "CREW";
                banner.Label.color = commandDeck ? CommanderGold : CrewCaption;
            }

            if (banner.Accent != null)
                banner.Accent.color = commandDeck
                    ? CommanderGold
                    : new Color(0.35f, 0.72f, 0.95f, 0.85f);

            return y - SectionBannerHeight - RowSpacing;
        }

        /// <summary>Pins one player row and advances the layout cursor.</summary>
        static float PlaceScoreRow(RowWidgets row, float y, float width, float height)
        {
            if (row == null || row.Root == null)
                return y;

            var rowRect = row.Root.transform as RectTransform;
            if (rowRect == null)
                return y;

            rowRect.anchorMin = new Vector2(0f, 1f);
            rowRect.anchorMax = new Vector2(0f, 1f);
            rowRect.pivot = new Vector2(0f, 1f);
            rowRect.anchoredPosition = new Vector2(ContentPadding, y);
            rowRect.sizeDelta = new Vector2(width, height);
            return y - height - RowSpacing;
        }

        /// <summary>
        /// Player band, plus the square band when this hull is showing AI toggles.
        /// </summary>
        static float RowHeightFor(RowWidgets row, bool commander)
        {
            float height = commander ? CommanderRowHeight : RowHeight;
            if (row != null && row.FocusRoot != null && row.FocusRoot.activeSelf)
                height += FocusBandHeight;
            return height;
        }

        // =========================================================================
        // Badge helpers
        // =========================================================================

        /// <summary>
        /// Paints the profile emblem from <see cref="PlayerBadgeCatalog"/>. Collapses the cell
        /// when this player has no sprite so names stay tight against rank.
        /// </summary>
        static void ApplyPlayerBadge(RowWidgets w, int badgeId)
        {
            if (w == null || w.PlayerBadgeImage == null)
                return;

            Sprite sprite = PlayerBadgeCatalog.FindSprite(PlayerBadgeIdUtil.Sanitize(badgeId));
            bool show = sprite != null;
            w.PlayerBadgeImage.sprite = sprite;
            w.PlayerBadgeImage.enabled = show;
            w.PlayerBadgeImage.color = Color.white;
            w.PlayerBadgeImage.preserveAspect = true;

            var layout = w.PlayerBadgeCell != null
                ? w.PlayerBadgeCell.GetComponent<LayoutElement>()
                : null;
            if (layout != null)
            {
                float width = show ? PlayerBadgeSize : 0f;
                layout.preferredWidth = width;
                layout.minWidth = width;
                layout.preferredHeight = PlayerBadgeSize;
                layout.minHeight = PlayerBadgeSize;
            }
        }

        /// <summary>
        /// Rebuilds K / G / T role icons for team leaders. Collapses width to 0 when none apply
        /// so an empty badge slot cannot leave a blank square beside the name.
        /// </summary>
        static void PopulateBadges(
            RectTransform parent,
            bool isKiller,
            bool isMiner,
            bool isTransporter)
        {
            if (parent == null)
                return;

            for (int i = parent.childCount - 1; i >= 0; i--)
                Destroy(parent.GetChild(i).gameObject);

            int count = 0;
            if (isKiller) { CreateBadge(parent, "K", BadgeKiller); count++; }
            if (isMiner) { CreateBadge(parent, "G", BadgeMiner); count++; }
            if (isTransporter) { CreateBadge(parent, "T", BadgeTransporter); count++; }

            var layout = parent.GetComponent<LayoutElement>();
            if (layout != null)
            {
                float width = count > 0 ? count * 16f + Mathf.Max(0, count - 1) * 3f : 0f;
                layout.preferredWidth = width;
                layout.minWidth = width;
                layout.flexibleWidth = 0f;
            }
        }

        /// <summary>Small colored square with a letter — top killer / miner / transporter.</summary>
        static void CreateBadge(RectTransform parent, string symbol, Color color)
        {
            var go = new GameObject("Badge_" + symbol, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(LayoutElement));
            go.transform.SetParent(parent, false);
            var rect = go.GetComponent<RectTransform>();
            rect.sizeDelta = new Vector2(15f, 15f);
            var le = go.GetComponent<LayoutElement>();
            le.preferredWidth = 15f;
            le.preferredHeight = 15f;
            var img = go.GetComponent<Image>();
            img.sprite = GetWhiteSprite();
            img.color = color;
            img.raycastTarget = false;

            var labelGo = new GameObject("Label", typeof(RectTransform));
            labelGo.transform.SetParent(go.transform, false);
            var labelRect = labelGo.GetComponent<RectTransform>();
            StretchFull(labelRect);
            var tmp = labelGo.AddComponent<TextMeshProUGUI>();
            tmp.text = symbol;
            tmp.fontSize = 10f;
            tmp.fontStyle = FontStyles.Bold;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = Color.white;
            tmp.raycastTarget = false;
        }

        /// <summary>
        /// Tallies home + regular planets per team from <see cref="MinimapEcsEntitySync"/> anchors.
        /// The bar denominator is every capturable world: live ghost count, else session meta
        /// (homes + neutrals). Never queries ship or map-body entities — join-safe presentation only.
        /// </summary>
        /// <param name="teamCount">Active teams; ownership indices past this are ignored.</param>
        /// <param name="capturableTotal">Bar width in planets (at least 1 so layout cannot divide by zero).</param>
        void CountPlanetOwnership(int teamCount, out int capturableTotal)
        {
            // --- Reset this refresh's owned-planet tallies ---
            for (int i = 0; i < _planetCountsByTeam.Length; i++)
                _planetCountsByTeam[i] = 0;

            // Homes and neutrals live on separate minimap lists — both can be owned.
            int seen = 0;
            seen += TallyPlanetAnchors(_entitySync != null ? _entitySync.Planets : null, teamCount);
            seen += TallyPlanetAnchors(_entitySync != null ? _entitySync.HomePlanets : null, teamCount);

            // [TITAN-ORBIT] Meta is the match recipe: every home and every neutral can be owned.
            // Prefer LivePlanetCount so the bar stays full-width before every ghost has arrived.
            int metaTotal = 0;
            if (MapSessionMetaCache.LivePlanetCount > 0)
                metaTotal = MapSessionMetaCache.LivePlanetCount;
            else if (MapSessionMetaCache.TeamCount > 0 || MapSessionMetaCache.NeutralPlanetCount > 0)
            {
                metaTotal = Mathf.Max(0, MapSessionMetaCache.TeamCount)
                            + Mathf.Max(0, MapSessionMetaCache.NeutralPlanetCount);
            }

            capturableTotal = Mathf.Max(seen, metaTotal);
            if (capturableTotal <= 0)
                capturableTotal = Mathf.Max(1, teamCount);
        }

        /// <summary>
        /// Adds each planet blip's owner into <see cref="_planetCountsByTeam"/>. Neutral worlds
        /// (<see cref="TeamId.None"/>) are not stored — leftover bar width is unowned.
        /// </summary>
        /// <returns>How many planet anchors were read (owned + unowned).</returns>
        int TallyPlanetAnchors(IReadOnlyList<MinimapBlipAnchor> anchors, int teamCount)
        {
            if (anchors == null)
                return 0;

            int seen = 0;
            for (int i = 0; i < anchors.Count; i++)
            {
                MinimapBlipAnchor a = anchors[i];
                if (a == null)
                    continue;

                // Every planet counts toward the bar's total, even if nobody owns it yet.
                seen++;

                // TeamA = 1 → slot 0. TeamId.None lands at -1 and stays in the unowned remainder.
                int index = (int)a.Team - 1;
                if (index < 0 || index >= teamCount || index >= _planetCountsByTeam.Length)
                    continue;
                _planetCountsByTeam[index]++;
            }

            return seen;
        }

        /// <summary>
        /// Sizes team-color tabs so the bar width is every capturable planet. Anchors are
        /// fractions of <paramref name="capturableTotal"/> — four owned of twenty worlds is 20%
        /// of the leaderboard width. A dim remainder slice is still-neutral worlds. The viewed
        /// team is brighter so the open roster still has a selected tab. A team slice
        /// is a button; the unowned remainder is not.
        /// </summary>
        /// <param name="teamCount">How many team slices to consider.</param>
        /// <param name="viewedIndex">Selected team for the player list below.</param>
        /// <param name="counts">Owned planets per team index (Team A = 0). May be longer than teamCount.</param>
        /// <param name="capturableTotal">Planets that can be owned — the bar's 100%.</param>
        void PaintPlanetControlBar(int teamCount, int viewedIndex, int[] counts, int capturableTotal)
        {
            if (_planetBarRoot == null || counts == null)
                return;

            teamCount = Mathf.Clamp(teamCount, 1, 5);
            capturableTotal = Mathf.Max(1, capturableTotal);

            // --- Owned vs leftover ---
            int ownedTotal = 0;
            for (int i = 0; i < teamCount && i < counts.Length; i++)
                ownedTotal += Mathf.Max(0, counts[i]);

            int unowned = Mathf.Max(0, capturableTotal - ownedTotal);

            // One slice per team plus the leftover unowned worlds.
            EnsurePlanetBarSegmentCount(teamCount + 1);

            // Pixel width is only used to hide numbers on hairline slices.
            float barWidth = _planetBarRoot.rect.width;
            if (barWidth < 8f && _panelRect != null)
                barWidth = Mathf.Max(8f, _panelRect.rect.width - PanelSidePad * 2f);

            // --- Place slices left → right in Team A…E order, then unowned ---
            float cursor = 0f;
            for (int i = 0; i < _planetBarSegments.Count; i++)
            {
                PlanetBarSegment seg = _planetBarSegments[i];
                bool isNeutral = i == teamCount;
                bool isTeam = i < teamCount;
                int count = isNeutral
                    ? unowned
                    : (isTeam && i < counts.Length ? Mathf.Max(0, counts[i]) : 0);
                bool viewed = isTeam && i == viewedIndex;
                bool show = (isTeam || isNeutral) && count > 0;
                // Only a team that owns worlds accepts a click. The dark remainder is not a roster.
                bool clickable = isTeam && count > 0;
                if (seg.Fill != null)
                    seg.Fill.raycastTarget = clickable;
                if (seg.SelectButton != null)
                    seg.SelectButton.interactable = clickable;
                seg.Root.SetActive(show);
                if (!show)
                    continue;

                float share = count / (float)capturableTotal;
                PlacePlanetBarSlice(seg.Rect, cursor, share, viewed);
                cursor += share;

                if (isNeutral)
                {
                    // Unowned remainder — dark ice so team colors stay the score read.
                    seg.Fill.color = new Color(0.16f, 0.20f, 0.28f, 0.95f);
                    bool showLabel = barWidth * share >= 22f;
                    seg.CountText.text = showLabel ? count.ToString() : string.Empty;
                    seg.CountText.color = new Color(0.62f, 0.72f, 0.84f, 0.85f);
                }
                else
                {
                    Color c = IndexToTeam(i).ToColor();
                    float alpha = viewed ? 1f : 0.78f;
                    seg.Fill.color = new Color(c.r, c.g, c.b, alpha);
                    bool showLabel = barWidth * share >= 18f;
                    seg.CountText.text = showLabel ? count.ToString() : string.Empty;
                    seg.CountText.color = Color.white;
                }
            }
        }

        /// <summary>
        /// Stretches one slice across <paramref name="share"/> of the bar, starting at
        /// <paramref name="start"/>. A 1px inset keeps neighboring team colors from bleeding.
        /// The viewed team uses the full bar height; other teams inset slightly so TAB
        /// still has a selected tab.
        /// </summary>
        static void PlacePlanetBarSlice(RectTransform rt, float start, float share, bool viewed)
        {
            if (rt == null)
                return;

            rt.anchorMin = new Vector2(start, viewed ? 0f : 0.12f);
            rt.anchorMax = new Vector2(start + share, viewed ? 1f : 0.88f);
            rt.offsetMin = new Vector2(1f, 0f);
            rt.offsetMax = new Vector2(-1f, 0f);
        }

        /// <summary>Grows the planet-bar slice pool (teams + unowned remainder).</summary>
        void EnsurePlanetBarSegmentCount(int count)
        {
            while (_planetBarSegments.Count < count)
                _planetBarSegments.Add(CreatePlanetBarSegment(_planetBarSegments.Count));
        }

        /// <summary>
        /// Builds one stretchy bar slice: tinted fill, planet-count label, and a click
        /// target that opens this team. Anchors are assigned later by <see cref="PlacePlanetBarSlice"/>.
        /// </summary>
        PlanetBarSegment CreatePlanetBarSegment(int index)
        {
            // [UNITY] Image + TMP child; parent later assigns anchors as planet-share fractions.
            // The button lives on the fill so the colored tab itself is the hit target.
            int captured = index;
            var go = new GameObject("PlanetShare_" + index, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button));
            go.transform.SetParent(_planetBarRoot, false);
            var rt = go.GetComponent<RectTransform>();
            var img = go.GetComponent<Image>();
            img.sprite = GetWhiteSprite();
            img.raycastTarget = true;

            var button = go.GetComponent<Button>();
            button.targetGraphic = img;
            // ColorTint would multiply the team color. None keeps the faction tint exact.
            button.transition = Selectable.Transition.None;
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            button.onClick.AddListener(() => OnPlanetShareClicked(captured));

            var labelGo = new GameObject("Count", typeof(RectTransform));
            labelGo.transform.SetParent(go.transform, false);
            StretchFull(labelGo.GetComponent<RectTransform>());
            var tmp = labelGo.AddComponent<TextMeshProUGUI>();
            tmp.fontSize = 10f;
            tmp.fontStyle = FontStyles.Bold;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = Color.white;
            // The number is paint only. The fill behind it receives the click.
            tmp.raycastTarget = false;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Ellipsis;

            return new PlanetBarSegment
            {
                Root = go,
                Rect = rt,
                Fill = img,
                CountText = tmp,
                SelectButton = button,
            };
        }

        // =========================================================================
        // Runtime UI construction
        // =========================================================================

        /// <summary>
        /// Builds the panel once: transparent black plate, team accent edge, full-width planet-control
        /// bar, compact title, and the player list.
        /// </summary>
        void EnsurePanelExists()
        {
            if (_panelRoot != null
                && _titleText != null
                && _scoreText != null
                && _gemTitleText != null
                && _gemFill != null
                && _gemValueText != null
                && _gemBarButton != null
                && _gemPickerRoot != null
                && _tabCycleButton != null
                && _contentRect != null
                && _planetBarRoot != null
                && _commandDeckBanner != null
                && _crewBanner != null
                && _focusHeaderRoot != null
                && _focusHeaderIcons != null
                && _focusHeaderIcons.Length == FocusColumnCount
                && _focusHeaderTitle != null
                && _focusTipRoot != null)
                return;

            // Clean up a half-built tree after domain reload / script recompile.
            Transform existing = transform.Find("TeamLeaderboardPanel");
            if (existing != null)
                Destroy(existing.gameObject);
            _planetBarSegments.Clear();
            _rows.Clear();
            _gemPickRows.Clear();
            _gemPickerOpen = false;
            _commandDeckBanner = null;
            _crewBanner = null;

            _panelRoot = new GameObject("TeamLeaderboardPanel", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(CanvasGroup));
            _panelRoot.transform.SetParent(transform, false);
            _panelRect = _panelRoot.GetComponent<RectTransform>();
            _panelBg = _panelRoot.GetComponent<Image>();
            _panelBg.sprite = GetWhiteSprite();
            _panelBg.color = new Color(0f, 0f, 0f, 0.72f);
            _panelBg.raycastTarget = false;
            _canvasGroup = _panelRoot.GetComponent<CanvasGroup>();
            _canvasGroup.blocksRaycasts = false;
            _canvasGroup.interactable = false;
            BuildFocusTip();

            // Team accent edge (kept — user liked this).
            _accentStripe = CreateUiImage(_panelRoot.transform, "AccentStripe", Color.white);
            var stripeRt = _accentStripe.rectTransform;
            stripeRt.anchorMin = new Vector2(0f, 0f);
            stripeRt.anchorMax = new Vector2(0f, 1f);
            stripeRt.pivot = new Vector2(0f, 0.5f);
            stripeRt.anchoredPosition = Vector2.zero;
            stripeRt.sizeDelta = new Vector2(4f, 0f);

            // --- Planet-control bar: full panel width = every capturable world ---
            float planetBarTop = -TopChromePad;
            _planetBarRoot = new GameObject("PlanetControlBar", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image)).GetComponent<RectTransform>();
            _planetBarRoot.SetParent(_panelRoot.transform, false);
            _planetBarRoot.anchorMin = new Vector2(0f, 1f);
            _planetBarRoot.anchorMax = new Vector2(1f, 1f);
            _planetBarRoot.pivot = new Vector2(0.5f, 1f);
            _planetBarRoot.anchoredPosition = new Vector2(0f, planetBarTop);
            _planetBarRoot.sizeDelta = new Vector2(-(PanelSidePad * 2f + 4f), PlanetControlBarHeight);
            _planetBarRoot.offsetMin = new Vector2(PanelSidePad + 4f, _planetBarRoot.offsetMin.y);
            _planetBarRoot.offsetMax = new Vector2(-PanelSidePad, _planetBarRoot.offsetMax.y);
            var barTrack = _planetBarRoot.GetComponent<Image>();
            barTrack.sprite = GetWhiteSprite();
            barTrack.color = new Color(0.04f, 0.055f, 0.09f, 0.95f);
            barTrack.raycastTarget = false;

            // --- Title row: name + worlds, TAB keycap, then SCORE on the far right ---
            float headerTop = planetBarTop - PlanetControlBarHeight - 3f;
            var header = new GameObject("Header", typeof(RectTransform), typeof(HorizontalLayoutGroup));
            header.transform.SetParent(_panelRoot.transform, false);
            var headerRt = header.GetComponent<RectTransform>();
            _headerRect = headerRt;
            headerRt.anchorMin = new Vector2(0f, 1f);
            headerRt.anchorMax = new Vector2(1f, 1f);
            headerRt.pivot = new Vector2(0.5f, 1f);
            headerRt.anchoredPosition = new Vector2(0f, headerTop);
            headerRt.sizeDelta = new Vector2(-(PanelSidePad * 2f + 4f), HeaderHeight);
            headerRt.offsetMin = new Vector2(PanelSidePad + 4f, headerRt.offsetMin.y);
            headerRt.offsetMax = new Vector2(-PanelSidePad, headerRt.offsetMax.y);

            // Width comes from each child's preferred size. Height stays on the child so the
            // 14px keycap can sit centered in the 24px row instead of stretching to full height.
            var headerLayout = header.GetComponent<HorizontalLayoutGroup>();
            headerLayout.childAlignment = TextAnchor.MiddleLeft;
            headerLayout.childControlWidth = true;
            headerLayout.childControlHeight = false;
            headerLayout.childForceExpandWidth = false;
            headerLayout.childForceExpandHeight = false;
            headerLayout.spacing = 8f;

            _titleText = CreateTmp(header.transform, "Title", 15f, TextAlignmentOptions.MidlineLeft,
                new Color(0.90f, 0.94f, 1f, 1f));
            _titleText.rectTransform.sizeDelta = new Vector2(120f, HeaderHeight);
            var titleLayout = _titleText.gameObject.AddComponent<LayoutElement>();
            titleLayout.preferredHeight = HeaderHeight;
            titleLayout.minHeight = HeaderHeight;
            titleLayout.flexibleWidth = 0f;
            _titleText.fontStyle = FontStyles.Bold;
            _titleText.richText = true;
            _titleText.text = "Team A  <size=80%><color=#9EB6D8>0/0</color></size>";
            FitHeaderLabelWidth(_titleText);

            // Same dark plate + green glyph as the B / CTRL / arsenal keycaps.
            const float tabKeycapWidth = 30f;
            const float tabKeycapHeight = 14f;
            var chipGo = new GameObject("TabKeycap", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button), typeof(LayoutElement));
            chipGo.transform.SetParent(header.transform, false);
            var chipRt = chipGo.GetComponent<RectTransform>();
            chipRt.sizeDelta = new Vector2(tabKeycapWidth, tabKeycapHeight);
            var chipImg = chipGo.GetComponent<Image>();
            chipImg.sprite = GetWhiteSprite();
            chipImg.color = KeycapFill;
            chipImg.raycastTarget = true;
            var chipLayout = chipGo.GetComponent<LayoutElement>();
            chipLayout.preferredWidth = tabKeycapWidth;
            chipLayout.minWidth = tabKeycapWidth;
            chipLayout.preferredHeight = tabKeycapHeight;
            chipLayout.minHeight = tabKeycapHeight;
            chipLayout.flexibleWidth = 0f;
            _tabCycleButton = chipGo.GetComponent<Button>();
            _tabCycleButton.targetGraphic = chipImg;
            _tabCycleButton.transition = Selectable.Transition.None;
            _tabCycleButton.navigation = new Navigation { mode = Navigation.Mode.None };
            _tabCycleButton.onClick.AddListener(CycleViewedTeam);

            var chipLabel = CreateTmp(chipGo.transform, "Glyph", 8f, TextAlignmentOptions.Center, KeycapGlyph);
            StretchFull(chipLabel.rectTransform);
            chipLabel.fontStyle = FontStyles.Bold;
            chipLabel.characterSpacing = 0.6f;
            chipLabel.text = "TAB";
            ApplyKeycapFont(chipLabel);

            // Eats leftover width so the score's left edge is the right side of the row.
            var spacer = new GameObject("ScoreSpacer", typeof(RectTransform), typeof(LayoutElement));
            spacer.transform.SetParent(header.transform, false);
            var spacerLayout = spacer.GetComponent<LayoutElement>();
            spacerLayout.flexibleWidth = 1f;
            spacerLayout.minWidth = 6f;
            spacerLayout.preferredWidth = 6f;

            _scoreText = CreateTmp(header.transform, "Score", 13f, TextAlignmentOptions.MidlineRight, ScoreGold);
            _scoreText.rectTransform.sizeDelta = new Vector2(72f, HeaderHeight);
            _scoreText.fontStyle = FontStyles.Bold;
            _scoreText.text = "SCORE 0";
            var scoreLayout = _scoreText.gameObject.AddComponent<LayoutElement>();
            scoreLayout.preferredHeight = HeaderHeight;
            scoreLayout.minHeight = HeaderHeight;
            scoreLayout.flexibleWidth = 0f;
            FitHeaderLabelWidth(_scoreText);

            // --- Planet gem block: world name + level, then current / max inside the track ---
            // Same left/right inset as the team title so the caption lines up with SCORE.
            float gemTitleTop = headerTop - HeaderHeight - GemBarGap;
            _gemTitleText = CreateTmp(_panelRoot.transform, "PlanetGemTitle", 12f, TextAlignmentOptions.MidlineLeft,
                new Color(0.92f, 0.95f, 1f, 1f));
            var gemTitleRt = _gemTitleText.rectTransform;
            gemTitleRt.anchorMin = new Vector2(0f, 1f);
            gemTitleRt.anchorMax = new Vector2(1f, 1f);
            gemTitleRt.pivot = new Vector2(0.5f, 1f);
            gemTitleRt.anchoredPosition = new Vector2(0f, gemTitleTop);
            gemTitleRt.sizeDelta = new Vector2(-(PanelSidePad * 2f + 4f), GemTitleHeight);
            gemTitleRt.offsetMin = new Vector2(PanelSidePad + 4f, gemTitleRt.offsetMin.y);
            gemTitleRt.offsetMax = new Vector2(-PanelSidePad, gemTitleRt.offsetMax.y);
            _gemTitleText.fontStyle = FontStyles.Bold;
            _gemTitleText.richText = true;
            _gemTitleText.margin = new Vector4(0f, 0f, 18f, 0f);
            _gemTitleText.text = "—";

            // Chevron sits on the name line. The hit plate covers the name and the bar.
            _gemChevronText = CreateTmp(_panelRoot.transform, "PlanetGemChevron", 11f, TextAlignmentOptions.MidlineRight,
                new Color(0.62f, 0.78f, 0.95f, 0.95f));
            var chevronRt = _gemChevronText.rectTransform;
            chevronRt.anchorMin = new Vector2(0f, 1f);
            chevronRt.anchorMax = new Vector2(1f, 1f);
            chevronRt.pivot = new Vector2(0.5f, 1f);
            chevronRt.anchoredPosition = new Vector2(0f, gemTitleTop);
            chevronRt.sizeDelta = new Vector2(-(PanelSidePad * 2f + 4f), GemTitleHeight);
            chevronRt.offsetMin = new Vector2(PanelSidePad + 4f, chevronRt.offsetMin.y);
            chevronRt.offsetMax = new Vector2(-PanelSidePad, chevronRt.offsetMax.y);
            _gemChevronText.fontStyle = FontStyles.Bold;
            _gemChevronText.text = "▼";
            _gemChevronText.raycastTarget = false;

            float gemTop = gemTitleTop - GemTitleHeight - GemTitleToBarGap;
            var gemGo = new GameObject("PlanetGemBar", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            gemGo.transform.SetParent(_panelRoot.transform, false);
            var gemRt = gemGo.GetComponent<RectTransform>();
            gemRt.anchorMin = new Vector2(0f, 1f);
            gemRt.anchorMax = new Vector2(1f, 1f);
            gemRt.pivot = new Vector2(0.5f, 1f);
            gemRt.anchoredPosition = new Vector2(0f, gemTop);
            gemRt.sizeDelta = new Vector2(-(PanelSidePad * 2f + 4f), GemBarHeight);
            gemRt.offsetMin = new Vector2(PanelSidePad + 4f, gemRt.offsetMin.y);
            gemRt.offsetMax = new Vector2(-PanelSidePad, gemRt.offsetMax.y);
            var gemTrack = gemGo.GetComponent<Image>();
            gemTrack.sprite = GetWhiteSprite();
            gemTrack.color = new Color(0.04f, 0.055f, 0.09f, 0.95f);
            gemTrack.raycastTarget = false;

            var fillGo = new GameObject("Fill", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            fillGo.transform.SetParent(gemGo.transform, false);
            StretchFull(fillGo.GetComponent<RectTransform>());
            _gemFill = fillGo.GetComponent<Image>();
            _gemFill.sprite = GetWhiteSprite();
            // [UNITY] Filled horizontal clips the team tint from the left as the reservoir fills.
            _gemFill.type = Image.Type.Filled;
            _gemFill.fillMethod = Image.FillMethod.Horizontal;
            _gemFill.fillOrigin = (int)Image.OriginHorizontal.Left;
            _gemFill.fillAmount = 0f;
            _gemFill.color = ScoreGold;
            _gemFill.raycastTarget = false;

            _gemValueText = CreateTmp(gemGo.transform, "Value", 12f, TextAlignmentOptions.Center,
                new Color(0.94f, 0.96f, 1f, 1f));
            StretchFull(_gemValueText.rectTransform);
            _gemValueText.fontStyle = FontStyles.Bold;
            // Dark halo so the digits stay readable on both the empty plate and a bright team fill.
            _gemValueText.outlineWidth = 0.18f;
            _gemValueText.outlineColor = new Color32(0, 0, 0, 220);
            _gemValueText.text = "- / -";
            _gemShownCurrent = int.MinValue;
            _gemShownMax = int.MinValue;
            _gemShownPlanetId = int.MinValue;
            _gemShownLevel = int.MinValue;
            _gemShownKnown = false;

            // Transparent plate over the name and the track. Click opens this team's worlds.
            float gemHitHeight = GemTitleHeight + GemTitleToBarGap + GemBarHeight;
            var hitGo = new GameObject("PlanetGemHit", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button));
            hitGo.transform.SetParent(_panelRoot.transform, false);
            var hitRt = hitGo.GetComponent<RectTransform>();
            hitRt.anchorMin = new Vector2(0f, 1f);
            hitRt.anchorMax = new Vector2(1f, 1f);
            hitRt.pivot = new Vector2(0.5f, 1f);
            hitRt.anchoredPosition = new Vector2(0f, gemTitleTop);
            hitRt.sizeDelta = new Vector2(-(PanelSidePad * 2f + 4f), gemHitHeight);
            hitRt.offsetMin = new Vector2(PanelSidePad + 4f, hitRt.offsetMin.y);
            hitRt.offsetMax = new Vector2(-PanelSidePad, hitRt.offsetMax.y);
            var hitImg = hitGo.GetComponent<Image>();
            hitImg.sprite = GetWhiteSprite();
            hitImg.color = new Color(0f, 0f, 0f, 0f);
            hitImg.raycastTarget = true;
            _gemBarButton = hitGo.GetComponent<Button>();
            _gemBarButton.targetGraphic = hitImg;
            _gemBarButton.transition = Selectable.Transition.None;
            _gemBarButton.navigation = new Navigation { mode = Navigation.Mode.None };
            _gemBarButton.onClick.AddListener(ToggleGemPlanetPicker);

            // --- Job squares sit under the gem track. The roster scrolls beneath them. ---
            float ordersTop = TopChromePad + PlanetControlBarHeight + 3f + HeaderHeight
                + GemBarGap + GemTitleHeight + GemTitleToBarGap + GemBarHeight + 2f;
            _focusChromeTop = ordersTop;
            BuildFocusHeader(ordersTop);
            float scrollTop = ordersTop + FocusChromeHeight;
            var scrollGo = new GameObject("Scroll", typeof(RectTransform), typeof(ScrollRect));
            scrollGo.transform.SetParent(_panelRoot.transform, false);
            var scrollRt = scrollGo.GetComponent<RectTransform>();
            scrollRt.anchorMin = Vector2.zero;
            scrollRt.anchorMax = Vector2.one;
            scrollRt.offsetMin = new Vector2(PanelSidePad + 2f, PanelSidePad);
            scrollRt.offsetMax = new Vector2(-PanelSidePad, -scrollTop);
            _scrollRect = scrollGo.GetComponent<ScrollRect>();
            _scrollRect.horizontal = false;
            _scrollRect.vertical = true;
            _scrollRect.movementType = ScrollRect.MovementType.Clamped;
            _scrollRect.scrollSensitivity = 28f;

            var viewportGo = new GameObject("Viewport", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Mask));
            viewportGo.transform.SetParent(scrollGo.transform, false);
            _viewportRect = viewportGo.GetComponent<RectTransform>();
            StretchFull(_viewportRect);
            var vpImg = viewportGo.GetComponent<Image>();
            vpImg.sprite = GetWhiteSprite();
            vpImg.color = Color.white;
            vpImg.raycastTarget = false;
            viewportGo.GetComponent<Mask>().showMaskGraphic = false;

            var contentGo = new GameObject("Content", typeof(RectTransform));
            contentGo.transform.SetParent(viewportGo.transform, false);
            _contentRect = contentGo.GetComponent<RectTransform>();
            _contentRect.anchorMin = new Vector2(0f, 1f);
            _contentRect.anchorMax = new Vector2(0f, 1f);
            _contentRect.pivot = new Vector2(0f, 1f);
            _contentRect.anchoredPosition = Vector2.zero;
            _contentRect.sizeDelta = new Vector2(300f, 100f);

            _emptyText = CreateTmp(viewportGo.transform, "Empty", 14f, TextAlignmentOptions.Center,
                new Color(0.75f, 0.80f, 0.90f, 0.9f));
            StretchFull(_emptyText.rectTransform);
            _emptyText.rectTransform.offsetMin = new Vector2(10f, 10f);
            _emptyText.rectTransform.offsetMax = new Vector2(-10f, -10f);
            _emptyText.text = "No players on this team.";
            _emptyText.raycastTarget = false;

            _scrollRect.viewport = _viewportRect;
            _scrollRect.content = _contentRect;
            _scrollRect.verticalNormalizedPosition = 1f;

            _commandDeckBanner = CreateSectionBanner(_contentRect, "CommandDeckBanner");
            _crewBanner = CreateSectionBanner(_contentRect, "CrewBanner");

            BuildGemPlanetPicker(scrollTop);
            UpdatePanelLayoutIfNeeded();
        }

        /// <summary>
        /// Dark list under the gem bar, covering the roster while open. Worlds are added later
        /// from the minimap cache — this only builds the scroll plate.
        /// </summary>
        /// <param name="topInset">Distance from the panel top down to just under the gem track.</param>
        void BuildGemPlanetPicker(float topInset)
        {
            _gemPickerRoot = new GameObject("GemPlanetPicker", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            _gemPickerRoot.transform.SetParent(_panelRoot.transform, false);
            var rootRt = _gemPickerRoot.GetComponent<RectTransform>();
            rootRt.anchorMin = Vector2.zero;
            rootRt.anchorMax = Vector2.one;
            rootRt.offsetMin = new Vector2(PanelSidePad, PanelSidePad);
            rootRt.offsetMax = new Vector2(-PanelSidePad, -topInset);
            var bg = _gemPickerRoot.GetComponent<Image>();
            bg.sprite = GetWhiteSprite();
            bg.color = new Color(0.012f, 0.016f, 0.028f, 0.98f);
            bg.raycastTarget = true;

            var scrollGo = new GameObject("Scroll", typeof(RectTransform), typeof(ScrollRect));
            scrollGo.transform.SetParent(_gemPickerRoot.transform, false);
            var scrollRt = scrollGo.GetComponent<RectTransform>();
            StretchFull(scrollRt);
            scrollRt.offsetMin = new Vector2(0f, 0f);
            scrollRt.offsetMax = new Vector2(0f, 0f);
            var scroll = scrollGo.GetComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.vertical = true;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 28f;

            var viewportGo = new GameObject("Viewport", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Mask));
            viewportGo.transform.SetParent(scrollGo.transform, false);
            var viewportRt = viewportGo.GetComponent<RectTransform>();
            StretchFull(viewportRt);
            var vpImg = viewportGo.GetComponent<Image>();
            vpImg.sprite = GetWhiteSprite();
            vpImg.color = Color.white;
            vpImg.raycastTarget = true;
            viewportGo.GetComponent<Mask>().showMaskGraphic = false;

            var contentGo = new GameObject("Content", typeof(RectTransform));
            contentGo.transform.SetParent(viewportGo.transform, false);
            _gemPickContent = contentGo.GetComponent<RectTransform>();
            _gemPickContent.anchorMin = new Vector2(0f, 1f);
            _gemPickContent.anchorMax = new Vector2(1f, 1f);
            _gemPickContent.pivot = new Vector2(0.5f, 1f);
            _gemPickContent.anchoredPosition = Vector2.zero;
            _gemPickContent.sizeDelta = new Vector2(0f, 40f);

            _gemPickerEmpty = CreateTmp(viewportGo.transform, "Empty", 13f, TextAlignmentOptions.Center,
                new Color(0.75f, 0.80f, 0.90f, 0.9f));
            StretchFull(_gemPickerEmpty.rectTransform);
            _gemPickerEmpty.text = "No worlds held.";
            _gemPickerEmpty.raycastTarget = false;
            _gemPickerEmpty.gameObject.SetActive(false);

            scroll.viewport = viewportRt;
            scroll.content = _gemPickContent;
            scroll.verticalNormalizedPosition = 1f;

            // Hidden until the gem bar is clicked. Later sibling so it covers the roster.
            _gemPickerRoot.SetActive(false);
            _gemPickerOpen = false;
        }

        /// <summary>
        /// Dark-glass section rail with a thin accent stripe. Used for COMMAND DECK
        /// (gold) and CREW (ice) so the list reads as a cockpit roster, not a table.
        /// </summary>
        SectionBanner CreateSectionBanner(Transform parent, string name)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            go.transform.SetParent(parent, false);
            var fill = go.GetComponent<Image>();
            fill.sprite = GetWhiteSprite();
            fill.color = new Color(0.018f, 0.028f, 0.045f, 0.96f);
            fill.raycastTarget = false;

            var accent = CreateUiImage(go.transform, "Accent", CommanderGold);
            var accentRt = accent.rectTransform;
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.anchoredPosition = Vector2.zero;
            accentRt.sizeDelta = new Vector2(-8f, 1.4f);

            var label = CreateTmp(go.transform, "Label", 11f, TextAlignmentOptions.Center, CommanderGold);
            StretchFull(label.rectTransform);
            label.fontStyle = FontStyles.Bold;
            label.characterSpacing = 1.6f;
            label.text = "COMMAND DECK";

            go.SetActive(false);
            return new SectionBanner
            {
                Root = go,
                Fill = fill,
                Accent = accent,
                Label = label,
            };
        }

        /// <summary>
        /// One pooled row: a left details pane (role icons, rank, badge, names, score, mute)
        /// and a right strip of five AI job toggles. Human rows leave that strip hidden.
        /// Name and hull labels overflow instead of drawing an ellipsis.
        /// </summary>
        RowWidgets CreateRow(int index)
        {
            var rowGo = new GameObject("Row_" + (index + 1), typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            rowGo.transform.SetParent(_contentRect, false);
            var bg = rowGo.GetComponent<Image>();
            bg.sprite = GetWhiteSprite();
            bg.color = new Color(0f, 0f, 0f, 0.25f);
            bg.raycastTarget = false;

            // Overlay chrome — ignoreLayout so the gold rail is not a HLG cell.
            var glow = CreateUiImage(rowGo.transform, "CommanderGlow", new Color(1f, 0.84f, 0.38f, 0.16f));
            var glowRt = glow.rectTransform;
            StretchFull(glowRt);
            glowRt.offsetMin = new Vector2(4f, 1f);
            glowRt.offsetMax = new Vector2(-1f, -1f);
            glow.enabled = false;
            IgnoreLayout(glow.gameObject);

            var rail = CreateUiImage(rowGo.transform, "CommanderRail", CommanderGold);
            var railRt = rail.rectTransform;
            railRt.anchorMin = new Vector2(0f, 0f);
            railRt.anchorMax = new Vector2(0f, 1f);
            railRt.pivot = new Vector2(0f, 0.5f);
            railRt.anchoredPosition = Vector2.zero;
            railRt.sizeDelta = new Vector2(3.5f, 0f);
            rail.enabled = false;
            IgnoreLayout(rail.gameObject);

            // Player lines fill the row. PaintFocusRow insets the bottom when the square band is open.
            var detailsGo = new GameObject("Details", typeof(RectTransform));
            detailsGo.transform.SetParent(rowGo.transform, false);
            var detailsRt = detailsGo.GetComponent<RectTransform>();
            detailsRt.anchorMin = Vector2.zero;
            detailsRt.anchorMax = Vector2.one;
            detailsRt.offsetMin = Vector2.zero;
            detailsRt.offsetMax = Vector2.zero;

            var hlg = detailsGo.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(6, 8, 5, 5);
            hlg.spacing = 6f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlHeight = true;
            hlg.childControlWidth = true;
            hlg.childForceExpandHeight = true;
            hlg.childForceExpandWidth = false;

            // Role icons first — width collapses to 0 when the player has none.
            var badges = CreateCell(detailsGo.transform, "Badges", 0f);
            var badgesLayout = badges.gameObject.AddComponent<HorizontalLayoutGroup>();
            badgesLayout.spacing = 3f;
            badgesLayout.childAlignment = TextAnchor.MiddleLeft;
            badgesLayout.childControlWidth = false;
            badgesLayout.childControlHeight = false;
            badgesLayout.childForceExpandWidth = false;
            badgesLayout.childForceExpandHeight = false;

            var rank = CreateRowLabel(CreateCell(detailsGo.transform, "Rank", 26f), 13, TextAlignmentOptions.Center);
            rank.color = new Color(0.85f, 0.90f, 1f);

            var playerBadgeCell = CreateCell(detailsGo.transform, "PlayerBadge", 0f);
            var playerBadgeImage = playerBadgeCell.gameObject.AddComponent<Image>();
            playerBadgeImage.preserveAspect = true;
            playerBadgeImage.raycastTarget = false;
            playerBadgeImage.enabled = false;
            playerBadgeImage.color = Color.white;

            var nameCell = CreateCell(detailsGo.transform, "Name", -1f);
            nameCell.GetComponent<LayoutElement>().flexibleWidth = 1f;
            // Clip a very long name inside this cell so it does not paint over the score.
            nameCell.gameObject.AddComponent<RectMask2D>();
            // Two lines: "Nova", then "Astro Eagle - Lv 4 Hawk".
            var nameStack = nameCell.gameObject.AddComponent<VerticalLayoutGroup>();
            nameStack.spacing = 0f;
            nameStack.padding = new RectOffset(0, 0, 0, 0);
            nameStack.childAlignment = TextAnchor.MiddleLeft;
            nameStack.childControlWidth = true;
            nameStack.childControlHeight = true;
            nameStack.childForceExpandWidth = true;
            nameStack.childForceExpandHeight = false;
            var name = CreateRowLabel(nameCell, 13, TextAlignmentOptions.Left, ellipsis: false);
            name.color = FleetNameColor;
            // Dark halo. Pure white on a see-through row disappears over a bright planet.
            name.outlineWidth = 0.2f;
            name.outlineColor = new Color32(0, 0, 0, 220);
            PinRowLineHeight(name, 15f);
            var ship = CreateRowLabel(nameCell, 11, TextAlignmentOptions.Left, ellipsis: false);
            ship.outlineWidth = 0.18f;
            ship.outlineColor = new Color32(0, 0, 0, 210);
            ship.color = CrewCaption;
            PinRowLineHeight(ship, 13f);

            var score = CreateRowLabel(CreateCell(detailsGo.transform, "Score", 48f), 15, TextAlignmentOptions.Right);
            score.color = new Color(0.95f, 0.86f, 0.55f);
            score.fontStyle = FontStyles.Bold;

            // --- Comms mute (after score so names and scores stay aligned) ---
            // [TITAN-ORBIT] Local presentation mute. Click reads OwnerNetworkId on the
            // pooled widget so a reused row never toggles the previous occupant.
            var muteCell = CreateCell(detailsGo.transform, "Mute", MuteCellSize);
            var muteFill = muteCell.gameObject.AddComponent<Image>();
            muteFill.sprite = GetWhiteSprite();
            muteFill.color = MuteFill;
            muteFill.raycastTarget = true;

            var muteButton = muteCell.gameObject.AddComponent<Button>();
            muteButton.targetGraphic = muteFill;
            muteButton.transition = Selectable.Transition.ColorTint;
            var muteColors = muteButton.colors;
            muteColors.normalColor = Color.white;
            muteColors.highlightedColor = new Color(0.85f, 0.92f, 1f, 1f);
            muteColors.pressedColor = new Color(0.70f, 0.80f, 0.92f, 1f);
            muteColors.selectedColor = Color.white;
            muteButton.colors = muteColors;
            muteButton.navigation = new Navigation { mode = Navigation.Mode.None };

            // Speaker sits inside the hit target. The button fill stays the click graphic.
            var speaker = CreateUiImage(muteCell, "Speaker", MuteOpenCaption);
            var speakerRt = speaker.rectTransform;
            StretchFull(speakerRt);
            speakerRt.offsetMin = new Vector2(3f, 3f);
            speakerRt.offsetMax = new Vector2(-3f, -3f);
            speaker.preserveAspect = true;
            speaker.raycastTarget = false;
            speaker.sprite = GetCommsSpeakerSprite(false);

            muteCell.gameObject.SetActive(false);

            // Square band along the bottom. Hidden until PaintFocusRow sees a bot or the local hull.
            var ordersGo = new GameObject("Orders", typeof(RectTransform), typeof(HorizontalLayoutGroup));
            ordersGo.transform.SetParent(rowGo.transform, false);
            var ordersRt = ordersGo.GetComponent<RectTransform>();
            ordersRt.anchorMin = new Vector2(0f, 0f);
            ordersRt.anchorMax = new Vector2(1f, 0f);
            ordersRt.pivot = new Vector2(0.5f, 0f);
            ordersRt.anchoredPosition = Vector2.zero;
            ordersRt.sizeDelta = new Vector2(0f, FocusBandHeight);
            ordersGo.SetActive(false);
            var ordersLayout = ordersGo.GetComponent<HorizontalLayoutGroup>();
            ordersLayout.padding = new RectOffset(4, 4, 2, 2);
            ordersLayout.spacing = FocusColGap;
            ordersLayout.childAlignment = TextAnchor.MiddleLeft;
            ordersLayout.childControlWidth = true;
            ordersLayout.childControlHeight = true;
            ordersLayout.childForceExpandWidth = false;
            ordersLayout.childForceExpandHeight = false;
            var focusButtons = new Button[FocusColumnCount];
            var focusPlates = new Image[FocusColumnCount];
            var widgets = new RowWidgets
            {
                Root = rowGo,
                Background = bg,
                CommanderRail = rail,
                CommanderGlow = glow,
                BadgeContainer = badges,
                PlayerBadgeCell = playerBadgeCell,
                PlayerBadgeImage = playerBadgeImage,
                RankText = rank,
                NameText = name,
                ShipText = ship,
                ScoreText = score,
                MuteRoot = muteCell.gameObject,
                MuteButton = muteButton,
                MuteFill = muteFill,
                MuteIcon = speaker,
                Details = detailsRt,
                FocusRoot = ordersGo,
                FocusButtons = focusButtons,
                FocusPlates = focusPlates,
                FocusIcons = new Image[FocusColumnCount],
            };

            for (int column = 0; column < FocusColumnCount; column++)
            {
                int captured = column;
                Button button = CreateFocusButton(ordersGo.transform, out Image plate, out Image icon, captured);
                focusButtons[column] = button;
                focusPlates[column] = plate;
                widgets.FocusIcons[column] = icon;
                button.onClick.AddListener(() => OnFocusBitClicked(widgets, captured));
                BindFocusTip(button, captured, allShips: false);
            }

            ordersGo.SetActive(false);
            muteButton.onClick.AddListener(() => OnMuteClicked(widgets));
            return widgets;
        }

        /// <summary>
        /// "AI Focus" and the all-ships squares, under the gem track. A square click
        /// sets that job on every hull this player can order. Hidden when none can.
        /// </summary>
        void BuildFocusHeader(float top)
        {
            var headerGo = new GameObject("AiFocusHeader", typeof(RectTransform));
            headerGo.transform.SetParent(_panelRoot.transform, false);
            var headerRt = headerGo.GetComponent<RectTransform>();
            headerRt.anchorMin = new Vector2(0f, 1f);
            headerRt.anchorMax = new Vector2(1f, 1f);
            headerRt.pivot = new Vector2(0.5f, 1f);
            headerRt.anchoredPosition = new Vector2(0f, -top);
            headerRt.sizeDelta = new Vector2(-(PanelSidePad * 2f), FocusChromeHeight);

            _focusHeaderTitle = CreateTmp(
                headerGo.transform,
                "Title",
                12f,
                TextAlignmentOptions.MidlineLeft,
                CrewCaption);
            _focusHeaderTitle.fontStyle = FontStyles.Bold;
            _focusHeaderTitle.text = "AI Focus";
            var titleRt = _focusHeaderTitle.rectTransform;
            titleRt.anchorMin = new Vector2(0f, 1f);
            titleRt.anchorMax = new Vector2(1f, 1f);
            titleRt.pivot = new Vector2(0.5f, 1f);
            titleRt.anchoredPosition = Vector2.zero;
            titleRt.sizeDelta = new Vector2(-8f, FocusTitleHeight);

            var buttonsGo = new GameObject("Squares", typeof(RectTransform), typeof(HorizontalLayoutGroup));
            buttonsGo.transform.SetParent(headerGo.transform, false);
            var buttonsRt = buttonsGo.GetComponent<RectTransform>();
            buttonsRt.anchorMin = new Vector2(0f, 0f);
            buttonsRt.anchorMax = new Vector2(1f, 0f);
            buttonsRt.pivot = new Vector2(0.5f, 0f);
            buttonsRt.anchoredPosition = Vector2.zero;
            buttonsRt.sizeDelta = new Vector2(0f, FocusBandHeight);
            var layout = buttonsGo.GetComponent<HorizontalLayoutGroup>();
            layout.spacing = FocusColGap;
            layout.padding = new RectOffset((int)FocusHeaderPad, 4, 2, 2);
            layout.childAlignment = TextAnchor.MiddleLeft;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = false;
            layout.childForceExpandHeight = false;

            _focusHeaderButtons = new Button[FocusColumnCount];
            _focusHeaderPlates = new Image[FocusColumnCount];
            _focusHeaderIcons = new Image[FocusColumnCount];
            for (int column = 0; column < FocusColumnCount; column++)
            {
                int captured = column;
                Button button = CreateFocusButton(buttonsGo.transform, out Image plate, out Image icon, captured);
                _focusHeaderButtons[column] = button;
                _focusHeaderPlates[column] = plate;
                _focusHeaderIcons[column] = icon;
                button.onClick.AddListener(() => OnFocusColumnClicked(captured));
                BindFocusTip(button, captured, allShips: true);
            }

            _focusHeaderRoot = headerGo;
        }

        /// <summary>Hover card for one job square. Lives on the panel so the row mask cannot clip it.</summary>
        void BuildFocusTip()
        {
            var go = new GameObject(
                "FocusTip",
                typeof(RectTransform),
                typeof(CanvasRenderer),
                typeof(Image),
                typeof(VerticalLayoutGroup),
                typeof(ContentSizeFitter));
            go.transform.SetParent(_panelRoot.transform, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(1f, 0.5f);
            rt.sizeDelta = new Vector2(188f, 64f);
            var bg = go.GetComponent<Image>();
            bg.sprite = GetWhiteSprite();
            bg.color = new Color(0.012f, 0.016f, 0.028f, 0.98f);
            bg.raycastTarget = false;

            var layout = go.GetComponent<VerticalLayoutGroup>();
            layout.padding = new RectOffset(8, 8, 6, 8);
            layout.spacing = 2f;
            layout.childAlignment = TextAnchor.UpperLeft;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;
            var fitter = go.GetComponent<ContentSizeFitter>();
            fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            Image accent = CreateUiImage(go.transform, "Accent", new Color(0.22f, 0.82f, 1f, 0.95f));
            var accentLayout = accent.gameObject.AddComponent<LayoutElement>();
            accentLayout.preferredHeight = 2f;
            accentLayout.minHeight = 2f;

            _focusTipTitle = CreateTmp(go.transform, "Title", 12f, TextAlignmentOptions.Left, new Color(0.55f, 0.95f, 1f, 1f));
            _focusTipTitle.fontStyle = FontStyles.Bold;
            var titleLayout = _focusTipTitle.gameObject.AddComponent<LayoutElement>();
            titleLayout.preferredHeight = 16f;

            _focusTipBody = CreateTmp(go.transform, "Body", 11f, TextAlignmentOptions.TopLeft, new Color(0.86f, 0.92f, 0.98f, 1f));
            _focusTipBody.enableWordWrapping = true;
            _focusTipBody.overflowMode = TextOverflowModes.Overflow;
            var bodyLayout = _focusTipBody.gameObject.AddComponent<LayoutElement>();
            bodyLayout.preferredWidth = 172f;

            go.SetActive(false);
            _focusTipRoot = go;
            _focusTipRect = rt;
        }

        /// <summary>Pointer enter and exit on a job square. The click listener stays on the button.</summary>
        void BindFocusTip(Button button, int kind, bool allShips)
        {
            if (button == null)
                return;
            var trigger = button.gameObject.AddComponent<EventTrigger>();
            var enter = new EventTrigger.Entry { eventID = EventTriggerType.PointerEnter };
            int captured = kind;
            enter.callback.AddListener(_ => ShowFocusTip(captured, button.transform as RectTransform, allShips));
            trigger.triggers.Add(enter);
            var exit = new EventTrigger.Entry { eventID = EventTriggerType.PointerExit };
            exit.callback.AddListener(_ => HideFocusTip());
            trigger.triggers.Add(exit);
        }

        /// <summary>Small title and sentence, just left of the square so it stays on screen.</summary>
        void ShowFocusTip(int kind, RectTransform source, bool allShips)
        {
            if (_focusTipRoot == null || _focusTipRect == null || source == null || _panelRect == null)
                return;
            if ((uint)kind >= (uint)FocusTipTitles.Length)
                return;

            _focusTipTitle.text = FocusTipTitles[kind];
            string body = FocusTipBodies[kind];
            if (allShips)
                body += "\nEvery ship you can order.";
            _focusTipBody.text = body;
            _focusTipBody.ForceMeshUpdate();
            var bodyLayout = _focusTipBody.GetComponent<LayoutElement>();
            if (bodyLayout != null)
                bodyLayout.preferredHeight = Mathf.Max(28f, _focusTipBody.preferredHeight);

            _focusTipRoot.SetActive(true);
            _focusTipRoot.transform.SetAsLastSibling();
            LayoutRebuilder.ForceRebuildLayoutImmediate(_focusTipRect);

            Canvas canvas = _panelRect.GetComponentInParent<Canvas>();
            UnityEngine.Camera cam = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay
                ? canvas.worldCamera
                : null;
            Vector3 mid = source.TransformPoint(new Vector3(source.rect.xMin, source.rect.center.y, 0f));
            Vector2 screen = RectTransformUtility.WorldToScreenPoint(cam, mid);
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(_panelRect, screen, cam, out Vector2 local))
                return;

            _focusTipRect.anchorMin = _panelRect.pivot;
            _focusTipRect.anchorMax = _panelRect.pivot;
            _focusTipRect.pivot = new Vector2(1f, 0.5f);
            _focusTipRect.anchoredPosition = local + new Vector2(-6f, 0f);
        }

        void HideFocusTip()
        {
            if (_focusTipRoot != null)
                _focusTipRoot.SetActive(false);
        }

        void OnDisable()
        {
            HideFocusTip();
        }

        /// <summary>
        /// One square job. The plate is the click target. The glyph sits in the center:
        /// crosshair, gem, flag, shield, or up-chevron.
        /// </summary>
        static Button CreateFocusButton(Transform parent, out Image plate, out Image icon, int kind)
        {
            var go = new GameObject("Bit", typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
            go.transform.SetParent(parent, false);
            var layout = go.GetComponent<LayoutElement>();
            layout.minWidth = FocusSquare;
            layout.preferredWidth = FocusSquare;
            layout.minHeight = FocusSquare;
            layout.preferredHeight = FocusSquare;
            layout.flexibleWidth = 0f;
            plate = go.GetComponent<Image>();
            plate.sprite = GetWhiteSprite();
            plate.color = FocusOff;
            plate.raycastTarget = true;

            var button = go.GetComponent<Button>();
            button.targetGraphic = plate;
            button.transition = Selectable.Transition.ColorTint;
            var colors = button.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = new Color(0.85f, 0.95f, 1f, 1f);
            colors.pressedColor = new Color(0.70f, 0.84f, 0.95f, 1f);
            colors.selectedColor = Color.white;
            colors.disabledColor = new Color(1f, 1f, 1f, 0.45f);
            button.colors = colors;
            button.navigation = new Navigation { mode = Navigation.Mode.None };

            icon = CreateUiImage(go.transform, "Icon", FocusLabelOff);
            var iconRt = icon.rectTransform;
            iconRt.anchorMin = new Vector2(0.5f, 0.5f);
            iconRt.anchorMax = new Vector2(0.5f, 0.5f);
            iconRt.pivot = new Vector2(0.5f, 0.5f);
            iconRt.anchoredPosition = Vector2.zero;
            iconRt.sizeDelta = new Vector2(FocusIconSize, FocusIconSize);
            icon.preserveAspect = true;
            icon.raycastTarget = false;
            icon.sprite = GetFocusIcon(kind);

            return button;
        }

        /// <summary>
        /// Marks a child so <see cref="HorizontalLayoutGroup"/> does not treat it as a cell.
        /// Used for the gold command rail overlaid on the row.
        /// </summary>
        static void IgnoreLayout(GameObject go)
        {
            var le = go.GetComponent<LayoutElement>();
            if (le == null)
                le = go.AddComponent<LayoutElement>();
            le.ignoreLayout = true;
        }

        /// <summary>Fixed- or flexible-width cell under a horizontal row layout.</summary>
        static RectTransform CreateCell(Transform parent, string name, float width)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(LayoutElement));
            go.transform.SetParent(parent, false);
            var le = go.GetComponent<LayoutElement>();
            if (width > 0f)
            {
                le.preferredWidth = width;
                le.minWidth = width;
            }
            else if (width == 0f)
            {
                le.preferredWidth = 0f;
                le.minWidth = 0f;
            }

            return go.GetComponent<RectTransform>();
        }

        /// <summary>
        /// Keeps one line of a two-line name stack at a fixed height so the player name
        /// does not swallow the hull caption.
        /// </summary>
        static void PinRowLineHeight(TextMeshProUGUI tmp, float height)
        {
            if (tmp == null)
                return;

            var layout = tmp.gameObject.GetComponent<LayoutElement>();
            if (layout == null)
                layout = tmp.gameObject.AddComponent<LayoutElement>();
            layout.preferredHeight = height;
            layout.minHeight = height;
            layout.flexibleHeight = 0f;
            layout.flexibleWidth = 1f;
        }

        /// <summary>
        /// TMP label that fills its cell. Rank and score still ellipsis. Player and
        /// hull names pass <paramref name="ellipsis"/> false so a long line is clipped
        /// by a wider pane instead of being replaced with "...".
        /// </summary>
        static TextMeshProUGUI CreateRowLabel(
            RectTransform parent,
            int fontSize,
            TextAlignmentOptions align,
            bool ellipsis = true)
        {
            var go = new GameObject("Text", typeof(RectTransform));
            go.transform.SetParent(parent, false);
            StretchFull(go.GetComponent<RectTransform>());
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.fontSize = fontSize;
            tmp.alignment = align;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = ellipsis ? TextOverflowModes.Ellipsis : TextOverflowModes.Overflow;
            tmp.raycastTarget = false;
            return tmp;
        }

        /// <summary>Utility: Image child with white sprite for tinting.</summary>
        static Image CreateUiImage(Transform parent, string name, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            go.transform.SetParent(parent, false);
            var img = go.GetComponent<Image>();
            img.sprite = GetWhiteSprite();
            img.color = color;
            img.raycastTarget = false;
            return img;
        }

        /// <summary>Utility: TMP under a parent with sensible defaults.</summary>
        static TextMeshProUGUI CreateTmp(Transform parent, string name, float fontSize, TextAlignmentOptions align, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.fontSize = fontSize;
            tmp.alignment = align;
            tmp.color = color;
            tmp.raycastTarget = false;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            return tmp;
        }

        /// <summary>Stretch a rect to fill its parent.</summary>
        static void StretchFull(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }

        /// <summary>
        /// Speaker icon for the mute cell. Built once and tinted by the row.
        /// Open has two sound arcs. Muted cuts a slash through the horn so the
        /// dark button shows through — the usual "speaker off" mark, not a letter.
        /// </summary>
        static Sprite GetCommsSpeakerSprite(bool muted)
        {
            if (muted)
            {
                if (s_SpeakerMuted == null)
                    s_SpeakerMuted = BuildCommsSpeakerSprite(true);
                return s_SpeakerMuted;
            }

            if (s_SpeakerOpen == null)
                s_SpeakerOpen = BuildCommsSpeakerSprite(false);
            return s_SpeakerOpen;
        }

        /// <summary>
        /// Paints a 24×24 speaker into a point-filtered sprite. White pixels only;
        /// the Image color supplies ice (heard) or dim (muted).
        /// </summary>
        static Sprite BuildCommsSpeakerSprite(bool muted)
        {
            const int Size = 24;
            var tex = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
            tex.name = muted ? "LeaderboardSpeakerMuted" : "LeaderboardSpeakerOpen";
            tex.filterMode = FilterMode.Point;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.hideFlags = HideFlags.HideAndDontSave;

            var pixels = new Color32[Size * Size];
            var clear = new Color32(0, 0, 0, 0);
            var ink = new Color32(255, 255, 255, 255);
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = clear;

            // Sketch y grows downward. Texture y grows upward, so flip on write.
            void Plot(int x, int y)
            {
                if ((uint)x >= Size || (uint)y >= Size)
                    return;
                pixels[x + (Size - 1 - y) * Size] = ink;
            }

            // Cabinet on the left, horn opening to the right.
            for (int y = 9; y <= 14; y++)
                for (int x = 2; x <= 6; x++)
                    Plot(x, y);
            for (int y = 10; y <= 13; y++)
                for (int x = 7; x <= 8; x++)
                    Plot(x, y);
            for (int step = 0; step <= 5; step++)
            {
                int x = 9 + step;
                for (int y = 9 - step; y <= 14 + step; y++)
                    Plot(x, y);
            }

            if (!muted)
            {
                // Two ")" arcs. The gap between them reads as sound, not a second horn.
                PlotArc(17, 7, 16);
                PlotArc(20, 4, 19);
            }
            else
            {
                // Slash across the cabinet and horn. A dark gap separates it from
                // the white speaker so the bar still reads where they overlap.
                CutSlash(pixels, Size);
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, true);
            var sprite = Sprite.Create(tex, new Rect(0f, 0f, Size, Size), new Vector2(0.5f, 0.5f), 100f);
            sprite.name = tex.name;
            sprite.hideFlags = HideFlags.HideAndDontSave;
            return sprite;

            void PlotArc(int x, int top, int bottom)
            {
                Plot(x - 1, top);
                Plot(x - 1, bottom);
                for (int y = top + 1; y <= bottom - 1; y++)
                    Plot(x, y);
            }

            void CutSlash(Color32[] buffer, int size)
            {
                // From the top of the cabinet to past the horn. Wide cut first,
                // then a one-pixel white bar down the middle.
                const float X0 = 3f;
                const float Y0 = 2f;
                const float X1 = 21f;
                const float Y1 = 21f;
                float dx = X1 - X0;
                float dy = Y1 - Y0;
                float lenSq = dx * dx + dy * dy;
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        float t = ((x - X0) * dx + (y - Y0) * dy) / lenSq;
                        if (t < 0f || t > 1f)
                            continue;
                        float px = X0 + t * dx;
                        float py = Y0 + t * dy;
                        float distSq = (x - px) * (x - px) + (y - py) * (y - py);
                        if (distSq > 3.2f)
                            continue;
                        int index = x + (size - 1 - y) * size;
                        buffer[index] = distSq <= 1.05f ? ink : clear;
                    }
                }
            }
        }


        /// <summary>
        /// Job glyph for one square. 0 crosshair, 1 gem, 2 flag, 3 shield, 4 up-chevron.
        /// Built once; the cell tints the white pixels.
        /// </summary>
        static Sprite GetFocusIcon(int kind)
        {
            if (s_FocusIcons == null)
            {
                s_FocusIcons = new Sprite[FocusColumnCount];
                for (int i = 0; i < FocusColumnCount; i++)
                    s_FocusIcons[i] = BuildFocusIcon(i);
            }

            if ((uint)kind >= (uint)s_FocusIcons.Length)
                kind = 0;
            return s_FocusIcons[kind];
        }

        /// <summary>Paints one 16×16 job mark. Point filtered so it stays crisp at 12px.</summary>
        static Sprite BuildFocusIcon(int kind)
        {
            const int Size = 16;
            var tex = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
            tex.name = "LeaderboardFocus" + kind;
            tex.filterMode = FilterMode.Point;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.hideFlags = HideFlags.HideAndDontSave;

            var pixels = new Color32[Size * Size];
            var clear = new Color32(0, 0, 0, 0);
            var ink = new Color32(255, 255, 255, 255);
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = clear;

            void Plot(int x, int y)
            {
                if ((uint)x >= Size || (uint)y >= Size)
                    return;
                pixels[x + (Size - 1 - y) * Size] = ink;
            }

            switch (kind)
            {
                case 0:
                    for (int y = 1; y < Size - 1; y++)
                    {
                        for (int x = 1; x < Size - 1; x++)
                        {
                            int dx = x - 7;
                            int dy = y - 7;
                            int d = dx * dx + dy * dy;
                            if (d >= 22 && d <= 34)
                                Plot(x, y);
                        }
                    }
                    for (int i = 0; i < 3; i++)
                    {
                        Plot(7, i);
                        Plot(7, Size - 1 - i);
                        Plot(i, 7);
                        Plot(Size - 1 - i, 7);
                    }
                    Plot(7, 7);
                    Plot(6, 7);
                    Plot(8, 7);
                    Plot(7, 6);
                    Plot(7, 8);
                    break;
                case 1:
                    for (int y = 0; y < Size; y++)
                    {
                        for (int x = 0; x < Size; x++)
                        {
                            int dx = x - 7;
                            int dy = y - 7;
                            if (dx < 0) dx = -dx;
                            if (dy < 0) dy = -dy;
                            if (dx + dy <= 6)
                                Plot(x, y);
                        }
                    }
                    for (int i = 0; i < 4; i++)
                        pixels[(4 + i) + (Size - 1 - 5) * Size] = clear;
                    break;
                case 2:
                    for (int y = 1; y <= 14; y++)
                        Plot(3, y);
                    for (int y = 2; y <= 8; y++)
                    {
                        int reach = 4 + (y <= 5 ? (y - 2) : (8 - y));
                        for (int x = 4; x <= 4 + reach; x++)
                            Plot(x, y);
                    }
                    break;
                case 3:
                    for (int y = 1; y <= 8; y++)
                        for (int x = 3; x <= 12; x++)
                            Plot(x, y);
                    for (int y = 9; y <= 14; y++)
                    {
                        int inset = y - 8;
                        for (int x = 3 + inset; x <= 12 - inset; x++)
                            Plot(x, y);
                    }
                    break;
                default:
                    for (int row = 0; row < 2; row++)
                    {
                        int top = 2 + row * 7;
                        for (int step = 0; step < 4; step++)
                        {
                            Plot(4 + step, top + step);
                            Plot(5 + step, top + step);
                            Plot(11 - step, top + step);
                            Plot(10 - step, top + step);
                        }
                    }
                    break;
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, true);
            var sprite = Sprite.Create(tex, new Rect(0f, 0f, Size, Size), new Vector2(0.5f, 0.5f), 100f);
            sprite.name = tex.name;
            sprite.hideFlags = HideFlags.HideAndDontSave;
            return sprite;
        }

        /// <summary>Shared 1×1 white sprite for UGUI Image color tints.</summary>
        static Sprite GetWhiteSprite()
        {
            if (s_WhiteSprite != null)
                return s_WhiteSprite;
            var texture = Texture2D.whiteTexture;
            s_WhiteSprite = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(0.5f, 0.5f), 100f);
            s_WhiteSprite.name = "TeamLeaderboardWhite";
            return s_WhiteSprite;
        }
    }
}
