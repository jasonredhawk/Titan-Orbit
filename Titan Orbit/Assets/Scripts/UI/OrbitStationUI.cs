using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using TitanOrbit.Entities;
using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.Systems;
using TitanOrbit.Data;
using TitanOrbit.Services;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace TitanOrbit.UI
{
    /// <summary>
    /// Combined orbit station UI: ship loadout grids (stacked vertically) at top, orbit actions and store below.
    /// Single left-anchored panel. Optional Shift Sci-Fi UI sprites/font assignable in inspector.
    /// Gem-moon docking uses the full-screen moon-dock chrome (sidebar + SHIPS / GEAR / CARDS).
    /// Chrome + one GEAR grid per ship family are built on the join loading screen
    /// (<see cref="TickJoinLoadWarmup"/>) so first spawn / first land do not Instantiates widgets.
    /// <see cref="TickIdleOrbitMenuCache"/> is a leftover fallback while flying if join warmup
    /// timed out. <see cref="TickLandedMoonTreePrepare"/> paints this moon's hull screenshots
    /// during the 0.5s land delay so Show does not swap 24 thumbnails on the first visible frame.
    /// Landing only reveals the already-built overlay. GameManager debug toggles
    /// (<see cref="GameManager.DebugFreeShipUpgradeTree"/>, <see cref="GameManager.DebugFreeGear"/>,
    /// <see cref="GameManager.DebugFreeCards"/>) paint Free prices and skip gem afford checks.
    /// <see cref="GameManager.ShowOrbitMenuCardsPanel"/> (default off) hides the CARDS center
    /// panel so the menu only offers ship upgrades and gear.
    /// Free players see one WATCH AD plate over every non-home store. One completed
    /// ad opens that planet's ships, gear, and cards until the match ends.
    /// </summary>
    public partial class OrbitStationUI : MonoBehaviour, IOrbitStationHost
    {
        [Header("Shift Sci-Fi UI (optional)")]
        [Tooltip("Assign Shift UI panel/sprite for sci-fi look.")]
        [SerializeField] private Sprite panelBackgroundSprite;
        [SerializeField] private Sprite buttonSprite;
        [Tooltip("Spin cards: defaults to Resources/SpinCardShiftVisuals if unset.")]
        [SerializeField] private SpinCardShiftVisuals spinCardShiftVisuals;
        [Tooltip("e.g. Rajdhani from Shift UI/Fonts.")]
        [SerializeField] private TMP_FontAsset fontAsset;

        [Header("Ship upgrade tree")]
        [Tooltip("Prefab with ShipUpgradeTreeUI (hint, nodes). Create via Titan Orbit/UI/Create Ship Upgrade Tree Prefab.")]
        [SerializeField] private ShipUpgradeTreeUI shipUpgradeTreePrefab;

        private SpinCardShiftVisuals _cachedSpinCardShiftVisuals;
        private bool _spinCardShiftResolveAttempted;
        private Image cardSpinButtonImage;

        private const float PanelWidth = 486f;
        private const float LeftMargin = 12f;
        /// <summary>Vertical offset from top so orbit panel sits below ShipStatsPanel (top-left anchor).</summary>
        private const float TopOffsetBelowShipStats = 168f;
        private const float SectionSpacing = 12f;
        private const int MaxSlotRows = 12;
        private const int SlotGridColumns = 6;
        /// <summary>Roomier slot card height so title/description/level bubble all fit.</summary>
        private const float SlotCardWidth = 110f;
        private const float SlotCardHeight = 82f;
        private const float SlotCellSpacing = 11f;
        private const float SlotPanelWidthConst = 12f + 6 * SlotCardWidth + 5 * SlotCellSpacing + 12f; // 6 cards + spacing
        private const float SlotPanelHeaderHeight = 28f;
        // --- Left dock purchased inventory (Upgrade Cards + Equipment) ---
        // [TITAN-ORBIT] Compact glance cards: title + icon + colorful power bar only.
        // Line-by-line ability stats stay on the right store purchase cards — do not duplicate here.
        private const int SidebarSlotColumns = 1;
        private const float SidebarSlotCardWidth = 262f;
        private const float SidebarSlotCardHeight = 68f;
        private const float SidebarSlotCellSpacing = 5f;
        /// <summary>Filled equipment card: icon + title/type row + power bar (no mount panel).</summary>
        private const float SidebarEquipmentSlotCardHeight = 102f;
        /// <summary>
        /// Empty equipment slot: accent rail + "Empty" + one hint line.
        /// Earlier 38px cards crushed those two TMP lines into the 3px top rail.
        /// </summary>
        private const float SidebarEquipmentSlotCardHeightEmpty = 56f;
        /// <summary>Header row when the slot is empty (title + one-line store hint, no icon).</summary>
        private const float SidebarEquipmentHeaderHeightEmpty = 38f;
        /// <summary>Single-line hint under "Empty" ("Buy from store" / bonus copy). Filled meta stays taller.</summary>
        private const float SidebarEquipmentEmptySublineHeight = 14f;
        /// <summary>Bumps <see cref="SetEquipmentSlotLayoutMode"/> so existing sessions rebuild the glance cards.</summary>
        private const int EquipmentSlotCardLayoutVersion = 4;
        /// <summary>
        /// Locked +1 row: accent + "+1 SLOT" + a full-width WATCH AD button (no power bar).
        /// Taller than empty so the button has a usable hit target inside the same card chrome.
        /// </summary>
        private const float SidebarEquipmentSlotCardHeightLocked = 78f;
        private const float SidebarEquipmentIconHeight = 52f;
        private const float SidebarEquipmentIconMinHeight = 44f;
        /// <summary>Stats footer holds only the colourful category power bar (no ability text, no dark track chrome).</summary>
        private const float SidebarEquipmentStatsFooterHeight = 14f;
        private const float SidebarEquipmentHeaderHeight = 54f;
        private static readonly Color SidebarEquipmentEmptyAccent = new Color(0.35f, 0.4f, 0.48f, 0.85f);
        /// <summary>
        /// Gold rail on the extra loadout row (Orbit Unlocked or a claimed match bonus).
        /// Level-capped empties stay ice-grey; this slot must read as a permanent extra.
        /// </summary>
        private static readonly Color SidebarEquipmentBonusAccent = new Color(0.92f, 0.72f, 0.28f, 0.95f);
        /// <summary>Warm dark glass — slightly different from the cool navy used by regular gear cards.</summary>
        private static readonly Color SidebarEquipmentBonusBg = new Color(0.16f, 0.13f, 0.07f, 0.98f);
        /// <summary>Gold outline so the bonus row stays distinct even when a component is mounted in it.</summary>
        private static readonly Color SidebarEquipmentBonusOutline = new Color(0.85f, 0.68f, 0.28f, 0.78f);
        /// <summary>Empty-bonus title / subline — same gold family as Orbit Unlocked chrome.</summary>
        private static readonly Color SidebarEquipmentBonusTitle = new Color(0.96f, 0.86f, 0.52f, 1f);
        /// <summary>Regular empty-slot meta line (reset when a row stops being the bonus slot).</summary>
        private static readonly Color SidebarEquipmentSublineColor = new Color(0.82f, 0.88f, 0.96f, 0.92f);
        const string BonusSlotEmptyTitle = "+1 BONUS";
        const string BonusSlotEmptySubline = "Permanent extra slot";
        private const float MoonDockUpgradeSpinCardHeight = 280f;
        private const float MoonDockUpgradeSpinCardMinWidth = 210f;
        private const float MoonDockUpgradeSpinIconHeight = 88f;
        private const float MoonDockUpgradeSpinDescHeight = 72f;
        private const float MoonDockUpgradeSpinDescFontSize = 11f;
        /// <summary>Owned upgrade-card glance height (title + icon + equipped subline; no description block).</summary>
        private const float SidebarUpgradeCardSlotHeight = 70f;
        /// <summary>Empty upgrade-card slot height.</summary>
        private const float SidebarUpgradeCardSlotHeightEmpty = 38f;
        private const float SidebarUpgradeCardIconHeight = 30f;
        private const float SidebarUpgradeCardIconMinHeight = 24f;
        private static readonly Color SidebarUpgradeCardEmptyAccent = new Color(0.35f, 0.42f, 0.55f, 0.85f);

        private GameObject rootPanel;
        private GameObject slotPanel;
        private GameObject storePanel;
        private ScrollRect storeScrollRect;
        private RectTransform storeContentRoot;
        private GameObject cardsTabContent;
        private GameObject shipsTabContent;
        private int activeStoreTab = 0; // 0 = Cards, 1 = Ships
        private const int MaxStoreShips = 80;
        private const int MaxShipCards = 20;
        private const float ShipCardPreviewSize = 80f;
        private const float ShipCardWidth = 140f;
        private const float ShipCardHeight = 88f;
        private const float ShipRowSpacing = 8f;
        private Transform shipsRowsContainer;
        private Starship currentShip;
        private Planet currentPlanet;
        private HomePlanet currentHomePlanet;
        private float contributedGems;
        private static float lastReceivedGems;

        /// <summary>
        /// Gems a buy chip may spend. While GEM DEPOSITS is ticking, the sidebar
        /// number runs ahead of the server ledger. A chip painted from that
        /// preview stays green and the server answers "Not enough contributed gems."
        /// </summary>
        float SpendableBankGems =>
            MoonOrbitClientState.WantDepositGems ? lastReceivedGems : contributedGems;

        private static bool pendingGemsRequest;

        private GameObject slotGridRoot;
        private RectTransform slotPanelRect;
        private RectTransform slotGridRect;
        private RectTransform storePanelRect;
        private TextMeshProUGUI loadoutSectionLabel;
        private GameObject[] slotBoxes;
        private Image[] slotBgImages;
        private Image[] slotBorderImages;
        private TextMeshProUGUI[] slotLevelTexts;
        private TextMeshProUGUI[] slotTitleTexts;
        private TextMeshProUGUI[] slotDescTexts;
        private Button[] slotDeleteButtons;

        private GameObject equipmentPanel;
        private RectTransform equipmentPanelRect;
        private GameObject equipmentGridRoot;
        private RectTransform equipmentGridRect;
        private TextMeshProUGUI equipmentSectionLabel;
        private GameObject[] equipmentBoxes;
        private Image[] equipmentBgImages;
        private Image[] equipmentBorderImages;
        private TextMeshProUGUI[] equipmentChargeTexts;
        private TextMeshProUGUI[] equipmentTitleTexts;
        private TextMeshProUGUI[] equipmentDescTexts;
        private Button[] equipmentDeleteButtons;

        /// <summary>
        /// Per-slot "WATCH AD" control for the locked +1 loadout row.
        /// Hidden on filled / normal-empty slots.
        /// </summary>
        private Button[] equipmentBonusAdButtons;
        private Starship _equipmentUiWatchShip;

        private GameObject cardRemoveConfirmRoot;
        private TextMeshProUGUI cardRemoveConfirmBodyText;
        private int _pendingRemoveSlotIndex = -1;

        private TextMeshProUGUI gemsText;
        private GameObject[] cardRoots;
        private Image[] cardBgImages;
        private TextMeshProUGUI[] cardTitleTexts;
        private TextMeshProUGUI[] cardLevelTexts;
        private TextMeshProUGUI[] cardDescTexts;
        private Button[] cardButtons;
        private CardData[] cardEntries;
        private Button[] chassisButtons;
        private TextMeshProUGUI[] chassisLabels;
        private ShipUnlockEntry[] shipUnlockEntries;
        private ShipUpgradeTreeUI shipUpgradeTree;
        private RectTransform shipTreeCenterRow;
        private RectTransform shipTreeCanvas;
        private TextMeshProUGUI shipTreeHintText;
        /// <summary>When unchanged, only update labels/colors — full rebuild was causing visible blinking every store refresh.</summary>
        private string _shipTreeStructureKey = "";
        private const int MaxShipTreeColumns = 7;
        private const float ShipTreeColGap = 6f;
        private const int ShipTreeMaxColumns = 6;
        /// <summary>Left/right inset from canvas edge to the node layout area (matches <see cref="BuildShipUpgradeTreeVisualFull"/> margin).</summary>
        private const float ShipTreeCanvasInnerMargin = 8f;
        private const float ShipTreeNodeHeight = 216f;
        /// <summary>Vertical distance between node centers; must exceed <see cref="ShipTreeNodeHeight"/> so rows do not overlap.</summary>
        private const float ShipTreeLevelSpacing = ShipTreeNodeHeight + 44f;
        private const string ShipTreeStructureKey = "vertical_tree_prefab_v1";
        private const string MoonDockShipTreeStructureKey = "moon_hlayout_prefab_v1";
        private float _cachedShipTreeBasisWidth = -999f;
        private int _cachedShipTreeWidthBucket = -1;
        private float _shipTreeLayoutCheckAccum;
        private const float ShipTreeLayoutCheckInterval = 0.25f;
        private const float ShipTreeLayoutWidthChangeThreshold = 12f;
        private HorizontalLayoutGroup _cardSpinRowLayout;
        private LayoutElement _cardSpinBlockLayout;
        private VerticalLayoutGroup _cardSpinBlockVlg;
        private LayoutElement _cardSpinButtonLayout;
        private Button cardSpinButton;
        private TextMeshProUGUI cardSpinButtonLabel;
        private Image[] cardRarityFrameImages;
        private Image[] cardIconImages;
        private TextMeshProUGUI[] cardRarityLabels;

        private bool _moonDockLayoutActive;
        private bool _moonDockChromeReady;
        /// <summary>
        /// How far Orbit Menu construction has gotten. The loading screen advances
        /// this one step per frame so Join Team / first spawn never Instantiates widgets.
        /// Flight idle cache only runs if join warmup timed out incomplete.
        /// </summary>
        enum MoonDockWarmupPhase
        {
            /// <summary>Nothing built yet (or we only created the empty host GameObject).</summary>
            None = 0,
            /// <summary>Legacy slot / store widgets from <see cref="EnsurePanelExists"/> exist.</summary>
            Panel = 1,
            /// <summary>Full-screen sidebar + SHIPS / GEAR / CARDS hosts exist.</summary>
            Chrome = 2,
            /// <summary>Widgets are reparented into the moon-dock split and ECS views are bound.</summary>
            Layout = 3,
            /// <summary>Ship upgrade tree nodes are instantiated at the real dock width.</summary>
            Tree = 4,
            /// <summary>At least one family GEAR grid is cached; idle ticks keep filling the rest.</summary>
            Store = 5
        }

        /// <summary>Next idle-cache step. After <see cref="MoonDockWarmupPhase.Store"/> we keep filling missing families.</summary>
        MoonDockWarmupPhase _moonDockWarmupPhase;
        /// <summary>True after the 24-node moon-dock ship tree has been spawned once (structure is shared across families).</summary>
        bool _moonDockTreeWarmed;
        /// <summary>
        /// Store planet id whose hull screenshots are currently on the shared tree.
        /// Join warmup paints a dummy / first-known planet; land prepare overwrites this.
        /// </summary>
        int _landPreparePlanetId;
        /// <summary>Next tree-node index to paint during the landing-delay stagger.</summary>
        int _landPrepareNodeIndex;
        /// <summary>True when every tree card (and the sidebar Your Ship hero) has this moon's screenshots.</summary>
        bool _landPrepareComplete;
        /// <summary>
        /// True after this dock already activated the hidden tree and rebuilt its layout once.
        /// Later delay frames must not call that again — it was a multi-frame hitch.
        /// </summary>
        bool _landPrepareRearmed;
        /// <summary>How many tree cards to screenshot-paint per landing-delay frame.</summary>
        const int LandPrepareNodesPerTick = 6;
        /// <summary>Planet ids scratch for idle family-store caching. Filled from <see cref="EcsGameBridge.CopyKnownPlanetIds"/>.</summary>
        readonly List<int> _idlePlanetIdScratch = new List<int>(16);
        /// <summary>
        /// Distinct catalog families still missing a GEAR grid. Join warmup fills from
        /// <see cref="PlanetShipFamilyConfig"/> so we do not wait on the planet-state cache
        /// (that cache is empty while <see cref="ClientJoinSettleCache.Settling"/>).
        /// </summary>
        readonly List<ShipFamilyDefinition> _catalogFamilyScratch = new List<ShipFamilyDefinition>(16);
        /// <summary>[UNITY] <see cref="Time.frameCount"/> of the last join-warmup tick — blocks double-advance.</summary>
        int _joinWarmupLastTickFrame = -1;

        /// <summary>
        /// One prebuilt GEAR panel per ship family (Astro Eagle, Cosmic Shark, …).
        /// Landing on a moon only swaps the visible section — it does not Destroy/Instantiate cards.
        /// </summary>
        sealed class CachedFamilyStore
        {
            public string FamilyKey;
            public GameObject Section;
            public RectTransform GridContent;
            public GridLayoutGroup Grid;
            /// <summary>Drones, rockets, and mines. Sits above <see cref="Grid"/>.</summary>
            public GridLayoutGroup PackGrid;
            public RectTransform ScrollViewport;
            /// <summary>Card-layout version this section was last rebuilt at. Stale entries rebuild in place.</summary>
            public int LayoutVersion;
            public readonly List<MoonDockStoreCardBinding> Cards = new List<MoonDockStoreCardBinding>(32);
        }

        /// <summary>Family id → prebuilt GEAR section. Survives hide / next land.</summary>
        readonly Dictionary<string, CachedFamilyStore> _familyStoreCache =
            new Dictionary<string, CachedFamilyStore>(12);
        /// <summary>
        /// [UNITY] Alpha / raycast gate on the full-screen dock backdrop. Warmup activates the
        /// hierarchy at alpha 0 so layout can measure width without the player seeing the menu.
        /// </summary>
        CanvasGroup _moonDockBackdropGroup;
        private bool _moonDockShipTreeHorizontal;
        private enum MoonDockCenterView { None, Ships, Gear, Cards }
        private MoonDockCenterView _moonDockCenterView = MoonDockCenterView.None;
        private bool _moonDockMenuClosedByUser;

        /// <summary>
        /// Center panel that was open when M swapped the Orbit Menu for the full map.
        /// <see cref="TryResumeMoonDockMenuAfterMap"/> puts this same view back
        /// (SHIPS, GEAR, or CARDS) instead of always landing on SHIPS.
        /// </summary>
        MoonDockCenterView _viewBeforeMapSwap = MoonDockCenterView.Ships;
        private GameObject moonDockStoreSection;
        private GameObject _moonDockStoreToCardsDivider;
        private GameObject _moonDockCardsToEquipmentDivider;
        private RectTransform _moonDockStoreScrollViewport;
        private RectTransform _moonDockStoreGridContent;
        /// <summary>Component cards. Below the drone, rocket, and mine block.</summary>
        private GridLayoutGroup _moonDockStoreGrid;
        /// <summary>Drones, rockets, and mines together, above the component grid.</summary>
        private GridLayoutGroup _moonDockPackGrid;
        private string _moonDockStoreBuiltForFamilyKey;
        private int _moonDockEquipmentCardLayoutVersionBuilt = -1;
        /// <summary>Bump when gear-card chrome changes so cached family grids rebuild in place.</summary>
        private const int MoonDockEquipmentCardLayoutVersion = 22;
        /// <summary>Space between the gear scroll and the left and right edges of the page.</summary>
        const float GearPageSidePadding = 16f;

        private sealed class MoonDockStoreCardBinding
        {
            public bool isComponent;
            public string componentId;
            public StoreItemType supportItem;
            public GameObject root;
            public Image bgImage;
            public Image iconImage;
            public TextMeshProUGUI iconGlyph;
            public TextMeshProUGUI titleText;
            /// <summary>Purchase level, drawn at the left of the title row.</summary>
            public TextMeshProUGUI levelText;
            public TextMeshProUGUI roleText;
            public TextMeshProUGUI descriptionText;
            public TextMeshProUGUI sublineText;
            public ShipUpgradeTreePowerBarUI powerBar;
            public Button buyButton;
            public Image buyImage;
            public TextMeshProUGUI buyLabel;
            public LayoutElement cardLayout;
            public LayoutElement iconLayout;
            public LayoutElement descriptionLayout;
            public LayoutElement descriptionPlateLayout;
        }

        private readonly List<MoonDockStoreCardBinding> _moonDockStoreCards = new List<MoonDockStoreCardBinding>();

        /// <summary>
        /// Runtime wiring for one compact Equipment card in the left Orbit Menu dock.
        /// </summary>
        private sealed class SidebarEquipmentSlotUi
        {
            /// <summary>LayoutElement on the card root — preferredHeight updates when empty or filled.</summary>
            public LayoutElement cardLayout;
            /// <summary>Card-edge outline. Gold on the bonus row, ice-white on regular slots.</summary>
            public Outline outline;
            public Image accentImage;
            public Image iconImage;
            public TextMeshProUGUI iconGlyph;
            public TextMeshProUGUI sublineText;
            public ShipUpgradeTreePowerBarUI powerBar;
            public GameObject statsFooter;
            public GameObject iconRoot;
            public GameObject headerRow;
        }

        private SidebarEquipmentSlotUi[] _sidebarEquipmentSlotUi;
        private bool _equipmentSlotRichLayoutActive;
        private int _equipmentSlotCardLayoutVersionBuilt;

        /// <summary>
        /// Runtime wiring for one compact Upgrade Card slot in the left Orbit Menu dock.
        /// Full card descriptions live on store spin offers — owned slots show title + icon + level/rarity only.
        /// </summary>
        private sealed class SidebarUpgradeCardSlotUi
        {
            /// <summary>LayoutElement on the card root — short when empty, taller when filled.</summary>
            public LayoutElement cardLayout;
            public Image accentImage;
            public Image iconImage;
            public TextMeshProUGUI iconGlyph;
            public TextMeshProUGUI sublineText;
            public GameObject iconRoot;
        }

        private SidebarUpgradeCardSlotUi[] _sidebarUpgradeCardSlotUi;
        private bool _upgradeCardSlotRichLayoutActive;
        private bool _upgradeSpinRowUsesTallLayout;

        private const int MoonDockStoreTilesPerRow = 8;
        private const float MoonDockStoreTileSpacing = 6f;
        private const float MoonDockStoreTileMinWidth = 72f;
        private const float MoonDockStoreCardHeight = 176f;
        private const float MoonDockEquipmentCardHeight = 280f;
        private const float MoonDockEquipmentIconHeight = 84f;
        private const float MoonDockEquipmentIconMinHeight = 56f;
        private const float MoonDockEquipmentAbilityFontSize = 7.5f;
        private const float MoonDockEquipmentAbilityAreaMinHeight = 24f;
        private const float MoonDockEquipmentAbilityAreaMaxHeight = 180f;
        private const float MoonDockEquipmentPowerBarHeight = 12f;
        private const float MoonDockEquipmentPowerBarPairGap = 6f;
        private const float MoonDockEquipmentScrollMinHeight = 200f;
        /// <summary>One property segment. Every card uses a single row of these, side by side.</summary>
        const float GearStripeHeight = 5f;
        /// <summary>Width of the level chip and the matching spacer that keeps the title centered.</summary>
        const float GearTitleSideWidth = 36f;
        /// <summary>Hairline between side-by-side property segments so each color stays distinct.</summary>
        const float GearStripeGap = 1f;
        /// <summary>Caption under the title. One line, kept even when the text is blank.</summary>
        const float GearCaptionHeight = 10f;
        /// <summary>Gap inside the card header between the color bar, the title, and the caption.</summary>
        const float GearHeaderSpacing = 1f;
        private const float MoonDockSectionHeaderHeight = 60f;
        private const float MoonDockSectionHeaderTitleHeight = 22f;
        private const float MoonDockSectionHeaderSubtitleHeight = 36f;
        private const float MoonDockSectionHeaderTextSpacing = 2f;
        private const float MoonDockCardsToEquipmentGap = 12f;
        private const float MoonDockEquipmentHeaderToGridGap = 10f;
        private static readonly Color MoonDockEquipmentCardBg = new Color(0.1f, 0.14f, 0.22f, 0.98f);
        private static readonly Color MoonDockEquipmentStatsFooterBg = new Color(0.06f, 0.08f, 0.12f, 0.96f);
        private static readonly Color MoonDockEquipmentPowerBarTrackBg = new Color(0.02f, 0.03f, 0.05f, 0.94f);
        private static readonly Color MoonDockStoreCardFrameColor = new Color(0.95f, 0.98f, 1f, 0.42f);
        private static readonly Color MoonDockStoreCardInnerShade = new Color(0f, 0f, 0f, 0.22f);
        private static readonly Color MoonDockItemTileButtonIdle = new Color(0.08f, 0.1f, 0.16f, 0.88f);
        private static readonly Color MoonDockItemTileButtonDisabled = new Color(0.08f, 0.1f, 0.16f, 0.55f);
        private static readonly Color MoonDockSpinButtonIdle = new Color(0.16f, 0.24f, 0.40f, 0.96f);
        private static readonly Color MoonDockSpinButtonDisabled = new Color(0.12f, 0.16f, 0.26f, 0.82f);

        private GameObject moonDockCenterBackdrop;
        private RectTransform moonDockSplitRow;
        private OrbitMenuTitleBar _moonDockTitleBar;
        private RectTransform moonDockSidebarHost;
        private RectTransform moonDockMainHost;
        /// <summary>Dark plate over SHIPS / GEAR / CARDS until this planet's one ad completes.</summary>
        GameObject _planetStoreLockRoot;
        /// <summary>WATCH AD on the lock plate. Disabled while a video is already playing.</summary>
        Button _planetStoreAdButton;
        /// <summary>Short line under the button after a failed or missing ad.</summary>
        TextMeshProUGUI _planetStoreLockStatus;
        private OrbitDockSidebarPanelUI orbitDockSidebar;
        private RectTransform moonDockCenterCardsHost;
        private ScrollRect moonDockCardsScroll;
        private RectTransform moonDockCenterGearHost;
        private ScrollRect moonDockGearScroll;
        private RectTransform moonDockCenterShipsHost;
        // --- Orbit Menu frame, as fractions of the screen ---
        // Top to bottom: margin, title bar, gap, panels, margin. The two margins are equal.
        /// <summary>Empty strip above the title bar and below the panels.</summary>
        const float MoonDockScreenMargin = 0.03f;
        const float MoonDockPanelBottom = MoonDockScreenMargin;
        const float MoonDockPanelTop = 0.91f;
        const float MoonDockTitleBottom = 0.92f;
        const float MoonDockTitleTop = 1f - MoonDockScreenMargin;
        /// <summary>Right edge of the title bar and the panels. The × lines up with it.</summary>
        const float MoonDockPanelRight = 0.96f;
        const float MoonDockPanelLeft = 0.04f;
        /// <summary>Name of this screen, as the player reads it in the title bar.</summary>
        const string OrbitMenuTitle = "Orbit Menu";
        private Button moonDockCloseButton;
        /// <summary>Plate alpha before the button's own normal / hover / pressed tint.</summary>
        const float MoonDockClosePlateAlpha = 0.5f;
        /// <summary>The × glyph. Scales with the button on touch play.</summary>
        TextMeshProUGUI _moonDockCloseLabel;
        private Transform _moonDockSavedSlotPanelParent;
        private int _moonDockSavedSlotPanelSibling;
        private Transform _moonDockSavedEquipmentPanelParent;
        private int _moonDockSavedEquipmentPanelSibling;
        private Transform _moonDockSavedCardsTabParent;
        private int _moonDockSavedCardsTabSibling;
        private Transform _moonDockSavedShipsTabParent;
        private int _moonDockSavedShipsTabSibling;

        private readonly List<int> _shipTreeNextTargets = new List<int>(4);

        private float _cardsContentHeight;
        private float _shipsContentHeight;

        private Vector2 _storeScrollLastMousePos;
        private bool _storeScrollDragging;
        /// <summary>Track which tab was active so we only reset scroll position when switching tabs, not when using the scrollbar.</summary>
        private int _lastActiveStoreTab = -1;

        public static OrbitStationUI GetOrCreate()
        {
            // --- Hot path: never scene-scan after the singleton exists ---
            // [TITAN-ORBIT] FindFirstObjectByType walks every Transform (including inactive).
            // Join warmup used to call this every frame from NceGameFlowController — Profiler
            // pinned ~12–19 ms on NceGameFlowController.Update while flying.
            if (Instance != null)
                return Instance;

            var existing = UnityEngine.Object.FindFirstObjectByType<OrbitStationUI>();
            if (existing != null)
            {
                Instance = existing;
                return existing;
            }

            // --- Dedicated canvas ---
            // [TITAN-ORBIT] Do not parent under RocketLoadoutHUD / BulletTypeHUD (or any other
            // AfterSceneLoad overlay). Those HUDs hide themselves on the moon; sharing a Canvas hid Orbit Menu.
            var canvasGo = new GameObject("OrbitStationCanvas");
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 200;
            // [UNITY] TMP body text on the STAT TELEMETRY card needs TexCoord1 on this canvas.
            canvas.additionalShaderChannels =
                AdditionalCanvasShaderChannels.TexCoord1
                | AdditionalCanvasShaderChannels.Normal
                | AdditionalCanvasShaderChannels.Tangent;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            canvasGo.AddComponent<GraphicRaycaster>();

            var uiObj = new GameObject("OrbitStationUI");
            uiObj.transform.SetParent(canvas.transform, false);
            var ui = uiObj.AddComponent<OrbitStationUI>();
            Instance = ui;
            return ui;
        }

        public static void OnContributedGemsReceived(float gems)
        {
            lastReceivedGems = gems;
            pendingGemsRequest = false;
            // Keep metronome Bank seed in sync with the latest authoritative total.
            MoonOrbitClientState.RememberContributedGems(gems);
            var ui = UnityEngine.Object.FindFirstObjectByType<OrbitStationUI>();
            if (ui != null) ui.RefreshFromReceivedGems();
        }

        /// <summary>Switch moon dock main panel (Upgrades vs Store+Cards). Sidebar nav uses the same paths.</summary>
        public void OpenGemMoonDockPanelFromWorld(bool upgradesPanel)
        {
            if (!_moonDockLayoutActive) return;
            OpenMoonDockMenu(upgradesPanel);
        }

        private void OnSidebarNavSelected(OrbitDockSidebarPanelUI.NavTarget target)
        {
            if (!_moonDockLayoutActive) return;
            // [TITAN-ORBIT] CARDS stays in the enum so the panel can return later.
            // While GameManager.ShowOrbitMenuCardsPanel is off, that click opens SHIPS.
            if (target == OrbitDockSidebarPanelUI.NavTarget.Cards && !GameManager.IsShowOrbitMenuCardsPanelActive)
                target = OrbitDockSidebarPanelUI.NavTarget.Ships;
            MoonDockCenterView view = target switch
            {
                OrbitDockSidebarPanelUI.NavTarget.Gear => MoonDockCenterView.Gear,
                OrbitDockSidebarPanelUI.NavTarget.Cards => MoonDockCenterView.Cards,
                _ => MoonDockCenterView.Ships
            };
            SetMoonDockCenterView(view);
        }

        private float storeRefreshAccum;
        private const float StoreRefreshInterval = 0.35f;
        /// <summary>
        /// Loadout fingerprint last painted into the slot grids.
        /// The 0.35s poll skips <see cref="RefreshSlots"/> when this still matches,
        /// so unchanged gear does not rebuild TextMesh Pro meshes.
        /// </summary>
        int _storeRefreshLoadoutFingerprint = int.MinValue;
        /// <summary>False until <see cref="RefreshSidebar"/> has painted the Your Ship card for <see cref="_sidebarShipPaintSignature"/>.</summary>
        bool _sidebarShipPaintValid;
        /// <summary>Last <see cref="ComputeTreeVisualSignature"/> applied to the sidebar hero card.</summary>
        int _sidebarShipPaintSignature;
        private float contributedGemsRequestAccum;
        private const float ContributedGemsRequestInterval = 1f; // Request contributed gems periodically so deposits show up

        private void Awake()
        {
            // --- Unity lifecycle ---
            // [TITAN-ORBIT] Do not call EnsurePanelExists here. That method creates dozens of
            // TextMesh Pro widgets (loadout slots, store rows). Doing it in Awake on first
            // land made the Orbit Menu hitch. The loading screen spreads the build via
            // TickJoinLoadWarmup; Show still builds as a fallback if warmup was skipped.
            OnOrbitStationEcsAwake();
        }

        void OnDestroy()
        {
            OnOrbitStationEcsDestroy();
        }

        partial void OnOrbitStationEcsUpdate();
        partial void OnOrbitStationEcsHide();

        private void OnEnable()
        {
            CardShopSystem.ClientSpinOfferReceived += OnClientSpinOfferReceived;
            CardShopSystem.ClientSpinOfferConsumed += OnClientSpinOfferConsumed;
            // Bank GEM DEPOSITS ticks with deposit metronome (not only the 1s contributed-gems poll).
            MoonOrbitClientState.LocalDepositBeat += OnLocalDepositBeatForBank;
            GameManager.ShowOrbitMenuCardsPanelChanged += OnShowOrbitMenuCardsPanelChanged;
            TitanOrbitEntitlements.OrbitUnlockedOwnershipChanged += OnOrbitUnlockedForPlanetStore;
            ApplyOrbitMenuCardsPanelVisibility();
        }

        private void OnDisable()
        {
            CardShopSystem.ClientSpinOfferReceived -= OnClientSpinOfferReceived;
            CardShopSystem.ClientSpinOfferConsumed -= OnClientSpinOfferConsumed;
            MoonOrbitClientState.LocalDepositBeat -= OnLocalDepositBeatForBank;
            GameManager.ShowOrbitMenuCardsPanelChanged -= OnShowOrbitMenuCardsPanelChanged;
            TitanOrbitEntitlements.OrbitUnlockedOwnershipChanged -= OnOrbitUnlockedForPlanetStore;
        }

        /// <summary>
        /// Play Mode callback when the Game Manager CARDS checkbox changes.
        /// Hides the nav tab immediately. If the player is looking at CARDS when it turns off,
        /// the center panel falls back to ship upgrades.
        /// </summary>
        void OnShowOrbitMenuCardsPanelChanged(bool show)
        {
            ApplyOrbitMenuCardsPanelVisibility();
            if (!show && _moonDockCenterView == MoonDockCenterView.Cards)
                SetMoonDockCenterView(MoonDockCenterView.Ships);
        }

        /// <summary>
        /// Applies <see cref="GameManager.ShowOrbitMenuCardsPanel"/> to the left-dock CARDS button.
        /// Safe before the sidebar exists — the dock applies the same flag when it builds.
        /// </summary>
        void ApplyOrbitMenuCardsPanelVisibility()
        {
            if (orbitDockSidebar != null)
                orbitDockSidebar.ApplyCardsNavVisibility();
        }

        private void OnClientSpinOfferReceived()
        {
            RefreshStoreLabels();
        }

        private void OnClientSpinOfferConsumed()
        {
            RefreshStoreLabels();
            RefreshSlots();
            RefreshEquipmentSlots();
        }

        private SpinCardShiftVisuals GetSpinCardShiftVisuals()
        {
            if (spinCardShiftVisuals != null) return spinCardShiftVisuals;
            if (_spinCardShiftResolveAttempted) return _cachedSpinCardShiftVisuals;
            _spinCardShiftResolveAttempted = true;
            _cachedSpinCardShiftVisuals = Resources.Load<SpinCardShiftVisuals>("SpinCardShiftVisuals");
            return _cachedSpinCardShiftVisuals;
        }

        private void ApplySpinCardImageSprite(Image img, Sprite sp, Image.Type type)
        {
            if (img == null) return;
            if (sp != null)
            {
                img.sprite = sp;
                img.type = type;
            }
            else if (buttonSprite != null)
            {
                img.sprite = buttonSprite;
                img.type = Image.Type.Sliced;
            }
        }

        private void OnRectTransformDimensionsChange()
        {
            _cachedShipTreeBasisWidth = -999f;
            _cachedShipTreeWidthBucket = -1;
        }

        /// <summary>
        /// Closes the Orbit Menu overlay while the ship stays moon-docked.
        /// [TITAN-ORBIT] Dismiss is visual only — deposit can keep running. Gameplay HUD
        /// (speedometer, rockets, brakes) must come back; undock still requires thrust.
        /// </summary>
        public void CloseMoonDockMenu()
        {
            if (!_moonDockLayoutActive || _moonDockCenterView == MoonDockCenterView.None)
                return;

            // --- Dismiss overlay, keep dock session ---
            _moonDockMenuClosedByUser = true;
            SetMoonDockCenterView(MoonDockCenterView.None);
        }

        /// <summary>
        /// Reopens the Orbit Menu after a close-button dismiss (still gem-moon docked).
        /// Escape now opens <see cref="InGameEscapeMenuController"/> instead of toggling this overlay.
        /// </summary>
        public void OpenMoonDockMenu(bool upgradesPanel = true)
        {
            if (!_moonDockLayoutActive || _moonDockCenterView != MoonDockCenterView.None)
                return;

            // --- Restore overlay ---
            _moonDockMenuClosedByUser = false;
            SetMoonDockCenterView(
                upgradesPanel ? MoonDockCenterView.Ships : MoonDockCenterView.Gear,
                reuseWarmedTree: true);
        }

        public bool IsMoonDockMenuOpen =>
            _moonDockLayoutActive && _moonDockCenterView != MoonDockCenterView.None;

        /// <summary>
        /// True while the ship is in the moon-dock layout, including after the player
        /// dismissed the overlay. The map uses this so M does not try to reopen the
        /// Orbit Menu after the ship has already left the moon.
        /// </summary>
        public bool IsMoonDockSessionActive => _moonDockLayoutActive;

        /// <summary>
        /// Hides the Orbit Menu so the full map can take the screen, and remembers
        /// which center panel was open. The ship stays moon-docked. Deposit keeps
        /// running. <see cref="TryResumeMoonDockMenuAfterMap"/> puts that panel back.
        /// </summary>
        public void PauseMoonDockMenuForMap()
        {
            if (!IsMoonDockMenuOpen)
                return;

            // --- Remember the panel, then dismiss ---
            // CloseMoonDockMenu only clears the view to None. Without this copy,
            // the next M would always return the player to SHIPS.
            _viewBeforeMapSwap = _moonDockCenterView;
            CloseMoonDockMenu();
        }

        /// <summary>
        /// Puts the Orbit Menu back after the full map was showing in its place.
        /// No-op if the ship has left the moon — undock already tore the layout down,
        /// and forcing the overlay open would show a store with no docked hull.
        /// </summary>
        /// <returns>True when the overlay is on screen again.</returns>
        public bool TryResumeMoonDockMenuAfterMap()
        {
            if (!_moonDockLayoutActive || _moonDockCenterView != MoonDockCenterView.None)
                return false;

            // --- Same panel the player left ---
            // × sets _moonDockMenuClosedByUser. Clear it so the next land still
            // auto-opens, and so this resume is not treated as a player dismiss.
            _moonDockMenuClosedByUser = false;
            MoonDockCenterView view = _viewBeforeMapSwap;
            if (view == MoonDockCenterView.None)
                view = MoonDockCenterView.Ships;
            SetMoonDockCenterView(view, reuseWarmedTree: true);
            return true;
        }

        /// <summary>
        /// Escape while gem-moon docked used to toggle this overlay. That key now opens
        /// <see cref="InGameEscapeMenuController"/> (leave to Main Menu). The × control
        /// still dismisses the dock overlay. This method is a no-op when the command menu
        /// exists so the two overlays do not fight for the same key.
        /// </summary>
        private void HandleMoonDockDismissInput()
        {
            // --- Yield Escape to the session command menu ---
            // [TITAN-ORBIT] Players expect Escape to leave the match. Dock close stays on ×.
            if (InGameEscapeMenuController.IsAvailable)
                return;

            if (!_moonDockLayoutActive || currentShip == null || !currentShip.GemMoonDocked)
                return;

#if ENABLE_INPUT_SYSTEM
            if (Keyboard.current == null || !Keyboard.current.escapeKey.wasPressedThisFrame)
                return;
#else
            if (!Input.GetKeyDown(KeyCode.Escape))
                return;
#endif

            if (IsMoonDockMenuOpen)
                CloseMoonDockMenu();
            else
                OpenMoonDockMenu();
        }

        private void Update()
        {
            // --- Per-frame refresh ---
            OnOrbitStationEcsUpdate();
            HandleMoonDockDismissInput();
            if (currentShip == null || currentPlanet == null) return;
            if (!_moonDockLayoutActive && (rootPanel == null || !rootPanel.activeSelf)) return;
            storeRefreshAccum += Time.deltaTime;
            contributedGemsRequestAccum += Time.deltaTime;
            if (storeRefreshAccum >= StoreRefreshInterval)
            {
                storeRefreshAccum = 0f;
                RefreshStoreLabels();
                // Slot grids rewrite every title. Only do that when the equipped
                // cards or gear actually changed — otherwise each poll dirties the canvas.
                int loadoutFp = currentShip.LoadoutFingerprint;
                if (loadoutFp != _storeRefreshLoadoutFingerprint)
                {
                    RefreshSlots();
                    RefreshEquipmentSlots();
                }
            }
            // Periodically request contributed gems (soft-reconcile while depositing — never skip
            // entirely or Bank freezes if a beat was missed).
            if (contributedGemsRequestAccum >= ContributedGemsRequestInterval &&
                HomePlanetStoreSystem.Instance != null)
            {
                contributedGemsRequestAccum = 0f;
                HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
            }
            // Fallback: apply mouse scroll and drag to store ScrollRect when pointer is over the viewport (works even if event system doesn't deliver to children)
            ApplyStoreScrollFallback();
            bool shipsTreeActive = activeStoreTab == 1 && (!_moonDockLayoutActive || _moonDockCenterView == MoonDockCenterView.Ships);
            bool treeUiOpen = shipsTreeActive && (
                (_moonDockLayoutActive && moonDockCenterBackdrop != null && moonDockCenterBackdrop.activeSelf) ||
                (rootPanel != null && rootPanel.activeSelf));
            if (treeUiOpen)
            {
                _shipTreeLayoutCheckAccum += Time.deltaTime;
                if (_shipTreeLayoutCheckAccum >= ShipTreeLayoutCheckInterval)
                {
                    _shipTreeLayoutCheckAccum = 0f;
                    CheckShipTreeLayoutBasisChanged();
                }
            }
        }

        private void ApplyStoreScrollFallback()
        {
            if (_moonDockLayoutActive) return;
            if (storeScrollRect == null || storeScrollRect.viewport == null || storeScrollRect.content == null || !storeScrollRect.vertical) return;

            Canvas canvas = GetComponentInParent<Canvas>();
            if (canvas == null) return;

            Vector2 mousePos;
            bool pointerDown;
            float scrollY;
#if ENABLE_INPUT_SYSTEM
            if (Mouse.current == null) return;
            mousePos = Mouse.current.position.ReadValue();
            pointerDown = Mouse.current.leftButton.isPressed;
            scrollY = Mouse.current.scroll.ReadValue().y;
#else
            mousePos = UnityEngine.Input.mousePosition;
            pointerDown = UnityEngine.Input.GetMouseButton(0);
            scrollY = UnityEngine.Input.mouseScrollDelta.y;
#endif

            RectTransform viewport = storeScrollRect.viewport;
            RectTransform content = storeScrollRect.content;
            UnityEngine.Camera cam = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
            bool overViewport = RectTransformUtility.RectangleContainsScreenPoint(viewport, mousePos, cam);

            float viewportHeight = viewport.rect.height;
            float contentHeight = content.sizeDelta.y;
            float scrollable = contentHeight - viewportHeight;
            if (scrollable <= 0f) return;

            const float scrollWheelScale = 0.04f;
            const float dragScale = 1f;

            float currentY = content.anchoredPosition.y;

            // Mouse wheel: apply whenever orbit panel is open and we have scroll input (no hit test so it always works)
            if (Mathf.Abs(scrollY) > 0.001f)
            {
                float delta = scrollY * scrollWheelScale * scrollable;
                ApplyStoreScrollByDelta(-delta);
                return; // applied wheel, skip drag handling this frame
            }

            if (pointerDown)
            {
                if (overViewport)
                {
                    if (_storeScrollDragging)
                    {
                        float deltaY = _storeScrollLastMousePos.y - mousePos.y;
                        float nextY = Mathf.Clamp(currentY + (deltaY * dragScale), 0f, scrollable);
                        content.anchoredPosition = new Vector2(content.anchoredPosition.x, nextY);
                        storeScrollRect.verticalNormalizedPosition = 1f - (nextY / scrollable);
                    }
                    _storeScrollLastMousePos = mousePos;
                    _storeScrollDragging = true;
                }
                else
                    _storeScrollDragging = false;
            }
            else
                _storeScrollDragging = false;
        }

        /// <summary>Scroll the store list by a delta in content space (positive = scroll down/see lower items).</summary>
        private void ApplyStoreScrollByDelta(float deltaY)
        {
            if (storeScrollRect == null || storeScrollRect.content == null || storeScrollRect.viewport == null) return;
            RectTransform content = storeScrollRect.content;
            float viewportHeight = storeScrollRect.viewport.rect.height;
            float contentHeight = content.sizeDelta.y;
            float scrollable = contentHeight - viewportHeight;
            if (scrollable <= 0f) return;
            float currentY = content.anchoredPosition.y;
            float nextY = Mathf.Clamp(currentY + deltaY, 0f, scrollable);
            content.anchoredPosition = new Vector2(content.anchoredPosition.x, nextY);
            storeScrollRect.verticalNormalizedPosition = 1f - (nextY / scrollable);
        }

        private void OnStoreScrollUp()
        {
            float viewportHeight = storeScrollRect != null && storeScrollRect.viewport != null ? storeScrollRect.viewport.rect.height : 200f;
            ApplyStoreScrollByDelta(viewportHeight * 0.4f);
        }

        private void OnStoreScrollDown()
        {
            float viewportHeight = storeScrollRect != null && storeScrollRect.viewport != null ? storeScrollRect.viewport.rect.height : 200f;
            ApplyStoreScrollByDelta(-viewportHeight * 0.4f);
        }

        private Button CreateStoreScrollButton(Transform parent, string label, bool atTop, float storeY, float height)
        {
            var go = new GameObject("StoreScroll_" + label);
            go.transform.SetParent(parent, false);
            var rect = go.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(1f, atTop ? 1f : 0f);
            rect.anchorMax = new Vector2(1f, atTop ? 1f : 0f);
            rect.pivot = new Vector2(1f, atTop ? 1f : 0f);
            rect.anchoredPosition = Vector2.zero;
            rect.offsetMin = new Vector2(-28f, atTop ? storeY - height : 12f);
            rect.offsetMax = new Vector2(-12f, atTop ? storeY : 12f + height);
            var img = go.AddComponent<Image>();
            img.color = new Color(0.2f, 0.3f, 0.5f, 0.95f);
            if (buttonSprite != null) { img.sprite = buttonSprite; img.type = Image.Type.Sliced; }
            var btn = go.AddComponent<Button>();
            var textGo = new GameObject("Text");
            textGo.transform.SetParent(go.transform, false);
            var textRect = textGo.AddComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = Vector2.zero;
            textRect.offsetMax = Vector2.zero;
            var tmp = textGo.AddComponent<TextMeshProUGUI>();
            tmp.text = label;
            tmp.fontSize = 14;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = Color.white;
            tmp.raycastTarget = false;
            if (fontAsset != null) tmp.font = fontAsset;
            return btn;
        }

        private float _lastHomePlanetLookupTime = -999f;
        private const float HomePlanetLookupInterval = 1f;

        public void Show(Starship ship, Planet planet)
        {
            // --- Bind this dock session ---
            // Starship / Planet here are lightweight MonoBehaviour adapters (not ghosts).
            // ShowFromEcs already synced them; a second Show (Escape reopen) passes the same refs.
            UnsubscribeEquipmentUiWatch();
            currentShip = ship;
            SubscribeEquipmentUiWatch(ship);
            currentPlanet = planet;
            if (ship != null && (currentHomePlanet == null || Time.time - _lastHomePlanetLookupTime >= HomePlanetLookupInterval))
            {
                _lastHomePlanetLookupTime = Time.time;
                foreach (var h in HomePlanet.AllHomePlanets)
                {
                    if (h != null && h.AssignedTeam == ship.ShipTeam) { currentHomePlanet = h; break; }
                }
            }
            // AI deposits while this overlay is hidden. The cached total is the number
            // from the last time the menu was open. On a local host the server ledger
            // is already current — seed from that, not from the stale cache. A stale
            // Remember looked like a store spend and snapped GEM DEPOSITS back down.
            if (EcsGameBridge.TryGetContributedGems(OrbitStationEcsContext.HomePlanetId, out float liveBankOnShow))
            {
                lastReceivedGems = liveBankOnShow;
                contributedGems = liveBankOnShow;
                MoonOrbitClientState.RememberContributedGems(contributedGems);
            }
            else
            {
                contributedGems = lastReceivedGems;
            }
            // One-shot auto-deposit apply on open (not every sidebar refresh — that raced Windows SFX).
            ApplyAutoDepositPreferenceToShip();
            EnsurePanelExists();
            EnterMoonDockLayout();
            if (rootPanel != null)
            {
                transform.SetAsLastSibling(); // Bring orbit panel to front so it draws above other HUD
            }
            pendingGemsRequest = true;
            if (HomePlanetStoreSystem.Instance != null)
                HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();

            // --- Reveal ---
            // [TITAN-ORBIT] Hidden warmup already built chrome + the 24-node ship tree.
            // A cold Show used to RefreshAll (store labels → sidebar → full GEAR grid),
            // ForceRebuild the cards host, then SetMoonDockCenterView which spawned the
            // tree and rebuilt the store again — that was the landing hitch.
            bool warmed = IsMoonDockWarmForInstantShow;
            if (_moonDockLayoutActive)
            {
                if (warmed)
                    RevealWarmedShipsView();
                else
                {
                    RefreshSlots();
                    RefreshEquipmentSlots();
                    RefreshSidebar(includeStore: false);
                    RebuildMoonDockLayoutsAfterShow();
                    if (!_moonDockMenuClosedByUser)
                        SetMoonDockCenterView(MoonDockCenterView.Ships);
                }
            }
            else
            {
                RefreshStoreTabVisibility();
                if (rootPanel != null)
                {
                    var rootRect = rootPanel.transform as RectTransform;
                    if (rootRect != null) UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(rootRect);
                    if (storeContentRoot != null) UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(storeContentRoot);
                    if (slotGridRoot != null)
                    {
                        var slotRect = slotGridRoot.transform as RectTransform;
                        if (slotRect != null) UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(slotRect);
                    }
                    Canvas.ForceUpdateCanvases();
                }
                RefreshShipsTab(scrollToActiveShipNode: activeStoreTab == 1);
            }
        }

        public void Hide()
        {
            // --- Conceal, keep widgets ---
            // [TITAN-ORBIT] Do not tear the moon-dock split back into the legacy stacked
            // panel. Reparent + tree rebuild on the next land is what made the second
            // docking hitch. Widgets stay assembled; we only hide the backdrop.
            HideCardRemoveConfirm();
            _moonDockMenuClosedByUser = false;
            ConcealMoonDockMenu();
            UnsubscribeEquipmentUiWatch();
            currentShip = null;
            currentPlanet = null;
            currentHomePlanet = null; // Clear so next Show does fresh lookup
            if (rootPanel != null) rootPanel.SetActive(false);
            OnOrbitStationEcsHide();
        }

        /// <summary>
        /// Leftover flight-path warmup. Join Team already waited on
        /// <see cref="TickJoinLoadWarmup"/>; this only fills families the loading screen
        /// timed out before finishing. One phase per call so flight stays smooth.
        /// </summary>
        /// <param name="storePlanetHint">Home or any known planet id used to bind adapters; 0 = pick first known.</param>
        /// <param name="homePlanetId">Team home planet id for Bank RPCs (0 if unknown yet).</param>
        public void TickIdleOrbitMenuCache(int storePlanetHint, int homePlanetId)
        {
            TickOrbitMenuWarmup(storePlanetHint, homePlanetId, allowDummyShip: false);
        }

        /// <summary>
        /// Builds Orbit Menu widgets off-screen, one phase per call.
        /// Shared chrome first, then one GEAR grid per catalog family so landing on any
        /// moon is a swap, not a rebuild.
        /// </summary>
        /// <param name="storePlanetHint">Home or any known planet id used to bind adapters; 0 = pick first known.</param>
        /// <param name="homePlanetId">Team home planet id for Bank RPCs (0 if unknown yet).</param>
        /// <param name="allowDummyShip">
        /// True on the loading screen: bind a dummy <see cref="Starship"/> when the local
        /// hull is not spawned yet. False while flying — wait for a real planet + ship.
        /// </param>
        void TickOrbitMenuWarmup(int storePlanetHint, int homePlanetId, bool allowDummyShip)
        {
            // --- Shared shell first ---
            int bindPlanetId = ResolveIdleBindPlanetId(storePlanetHint);

            switch (_moonDockWarmupPhase)
            {
                case MoonDockWarmupPhase.None:
                    // --- Phase 1: slot grids + store scroll (lots of TextMesh Pro) ---
                    EnsurePanelExists();
                    if (rootPanel != null)
                        rootPanel.SetActive(false);
                    _moonDockWarmupPhase = MoonDockWarmupPhase.Panel;
                    return;

                case MoonDockWarmupPhase.Panel:
                    // --- Phase 2: full-screen dock chrome + catalog + preview sprites ---
                    EnsureMoonDockChromeExists();
                    CreateMoonDockGearHost();
                    PrimeOrbitMenuStaticCaches();
                    _moonDockWarmupPhase = MoonDockWarmupPhase.Chrome;
                    return;

                case MoonDockWarmupPhase.Chrome:
                    // --- Phase 3: reparent into the split + bind ECS adapters ---
                    // [TITAN-ORBIT] Join warmup has no local ship yet. BindEcsViews(0, 0)
                    // still creates the Starship adapter; SyncFromEcs no-ops until spawn.
                    if (bindPlanetId > 0)
                        BindEcsViews(bindPlanetId, homePlanetId);
                    else if (allowDummyShip)
                        BindEcsViews(0, 0);
                    else
                        return;
                    EnterMoonDockLayout();
                    _moonDockLayoutActive = false;
                    _moonDockWarmupPhase = MoonDockWarmupPhase.Layout;
                    return;

                case MoonDockWarmupPhase.Layout:
                    // --- Phase 4: spawn tree nodes once (same 24-node DAG on every moon) ---
                    if (currentShip == null)
                    {
                        if (bindPlanetId > 0)
                            BindEcsViews(bindPlanetId, homePlanetId);
                        else if (allowDummyShip)
                            BindEcsViews(0, 0);
                        if (currentShip == null)
                            return;
                    }

                    BuildShipTreeHidden();
                    if (_moonDockTreeWarmed)
                        _moonDockWarmupPhase = MoonDockWarmupPhase.Tree;
                    return;

                case MoonDockWarmupPhase.Tree:
                case MoonDockWarmupPhase.Store:
                    // --- One family GEAR grid per tick ---
                    // Catalog first so join does not wait on the planet-state cache.
                    // Planet walk is the leftover path for families the catalog missed.
                    if (TryCacheNextCatalogFamilyStore() || TryCacheNextFamilyStore(homePlanetId))
                        _moonDockWarmupPhase = MoonDockWarmupPhase.Store;
                    return;
            }
        }

        /// <summary>
        /// Picks a planet id for idle adapter bind: the hint if valid, else the first
        /// id from this frame's planet cache.
        /// </summary>
        int ResolveIdleBindPlanetId(int storePlanetHint)
        {
            if (storePlanetHint > 0)
                return storePlanetHint;
            EcsGameBridge.CopyKnownPlanetIds(_idlePlanetIdScratch);
            return _idlePlanetIdScratch.Count > 0 ? _idlePlanetIdScratch[0] : 0;
        }

        /// <summary>
        /// True when hidden warmup finished the ship tree, so <see cref="Show"/> can
        /// skip store rebuilds and node Instantiate.
        /// </summary>
        public bool IsMoonDockWarmForInstantShow =>
            _moonDockTreeWarmed && _moonDockReparentDone;

        /// <summary>
        /// Loads ScriptableObject catalogs and the regular-family power-bar ceiling
        /// so the first tree paint does not hitch on Resources.Load / family scans.
        /// </summary>
        void PrimeOrbitMenuStaticCaches()
        {
            // --- Catalog + bar-pool caches ---
            // MegaShipCatalog and PlanetShipFamilyConfig are ScriptableObjects under Resources.
            MegaShipCatalog.Load();
            _ = PlanetShipFamilyConfig.LoadDefault();
            _ = ShipFamilyPowerBarNorm.GetGlobalMaxPerStat();
            _ = ShipFamilyPowerBarNorm.GetMegaMaxPerStat();
            if (shipUpgradeTreePrefab == null)
                shipUpgradeTreePrefab = Resources.Load<ShipUpgradeTreeUI>("ShipUpgradeTree");
            PreloadFamilyMenuPreviewSprites();
            PreloadFamilyChassisPrefabs();
        }

        /// <summary>
        /// Touches every family / MEGA hull prefab so Unity loads the assets during the
        /// loading screen. First spawn still Instantiates the live proxy, but the hitch
        /// is meshes/materials already in memory instead of a cold Resources pull.
        /// </summary>
        void PreloadFamilyChassisPrefabs()
        {
            // --- Touch prefab references ---
            var config = PlanetShipFamilyConfig.LoadDefault();
            if (config?.families != null)
            {
                for (int i = 0; i < config.families.Count; i++)
                {
                    ShipFamilyDefinition family = config.families[i]?.shipFamilyDefinition;
                    if (family?.upgradeTree == null)
                        continue;
                    for (int t = 0; t < family.upgradeTree.Count; t++)
                    {
                        GameObject prefab = family.upgradeTree[t]?.prefab;
                        if (prefab != null)
                            _ = prefab.name;
                    }
                }
            }

            MegaShipCatalog mega = MegaShipCatalog.Load();
            if (mega?.entries == null)
                return;
            for (int i = 0; i < mega.entries.Count; i++)
            {
                GameObject prefab = mega.entries[i]?.prefab;
                if (prefab != null)
                    _ = prefab.name;
            }
        }

        /// <summary>
        /// Touches every family / MEGA menu thumbnail so the first tree paint does not
        /// hitch on texture upload when the player lands.
        /// </summary>
        void PreloadFamilyMenuPreviewSprites()
        {
            // --- Warm sprites ---
            TeamManager.Team team = TeamManager.Team.None;
            if (EcsGameBridge.TryGetLocalShipState(out var ship))
                team = TeamManager.FromTeamId(ship.Team);

            var config = PlanetShipFamilyConfig.LoadDefault();
            if (config?.families != null)
            {
                for (int i = 0; i < config.families.Count; i++)
                {
                    ShipFamilyDefinition family = config.families[i]?.shipFamilyDefinition;
                    if (family?.upgradeTree == null)
                        continue;
                    for (int t = 0; t < family.upgradeTree.Count; t++)
                    {
                        ShipFamilyChassisTierEntry tier = family.upgradeTree[t];
                        if (tier != null)
                            tier.GetMenuPreviewSprite(team);
                    }
                }
            }

            MegaShipCatalog mega = MegaShipCatalog.Load();
            if (mega?.entries == null)
                return;
            for (int i = 0; i < mega.entries.Count; i++)
                mega.GetMenuPreviewSprite(i, team);
        }

        /// <summary>
        /// Instantiates the horizontal moon-dock ship tree while the backdrop is
        /// active at alpha 0. Unity only reports a real RectTransform width when the
        /// hierarchy is active — building while disabled used to spawn at a fallback
        /// width, then rebuild again on Show (second hitch).
        /// </summary>
        void BuildShipTreeHidden()
        {
            // --- Invisible layout pass ---
            if (moonDockCenterBackdrop == null || shipUpgradeTree == null)
                return;

            EnsureMoonDockBackdropGroup();
            _moonDockBackdropGroup.alpha = 0f;
            _moonDockBackdropGroup.blocksRaycasts = false;
            _moonDockBackdropGroup.interactable = false;

            moonDockCenterBackdrop.SetActive(true);
            if (moonDockCenterShipsHost != null)
                moonDockCenterShipsHost.gameObject.SetActive(true);
            if (moonDockCardsScroll != null)
                moonDockCardsScroll.gameObject.SetActive(false);
            if (moonDockGearScroll != null)
                moonDockGearScroll.gameObject.SetActive(false);

            // [TITAN-ORBIT] RefreshShipsTab reads these flags to pick the horizontal layout key.
            _moonDockLayoutActive = true;
            _moonDockShipTreeHorizontal = true;
            activeStoreTab = 1;
            if (shipsTabContent != null)
                shipsTabContent.SetActive(true);

            Canvas.ForceUpdateCanvases();
            RefreshShipsTab(scrollToActiveShipNode: false);

            // Stay active with the nested canvas off. SetActive(false) here made the
            // next land Activate every card and rebuild the HUD canvases.
            SetMoonDockOverlayRendering(false);
            // Hide must not leave Update() refreshing store/slots every frame.
            _moonDockLayoutActive = false;
            _moonDockTreeWarmed = shipUpgradeTree.Nodes != null && shipUpgradeTree.Nodes.Count > 0;
        }

        /// <summary>
        /// Builds the next missing catalog family GEAR grid (Astro Eagle, Cosmic Shark, …).
        /// Does not need live planet ids — safe during join settle when the planet cache is empty.
        /// </summary>
        /// <returns>True if the cache has at least one family after this tick.</returns>
        bool TryCacheNextCatalogFamilyStore()
        {
            // --- Next uncached catalog family ---
            CollectUncachedCatalogFamilies(_catalogFamilyScratch);
            if (_catalogFamilyScratch.Count == 0)
                return _familyStoreCache.Count > 0;

            ShipFamilyDefinition family = _catalogFamilyScratch[0];
            bool wasActive = _moonDockLayoutActive;
            _moonDockLayoutActive = true;
            BuildAndCacheFamilyStore(family);
            _moonDockLayoutActive = wasActive;
            return _familyStoreCache.Count > 0;
        }

        /// <summary>
        /// Fills <paramref name="dest"/> with catalog families that do not yet have a
        /// cached GEAR section. Dedupes by <see cref="ShipFamilyDefinition.familyId"/>.
        /// </summary>
        /// <param name="dest">Caller-owned list. Cleared then filled.</param>
        /// <returns>Number of uncached families written.</returns>
        int CollectUncachedCatalogFamilies(List<ShipFamilyDefinition> dest)
        {
            dest.Clear();
            var config = PlanetShipFamilyConfig.LoadDefault();
            if (config?.families == null)
                return 0;

            for (int i = 0; i < config.families.Count; i++)
            {
                ShipFamilyDefinition family = config.families[i]?.shipFamilyDefinition;
                if (family == null || string.IsNullOrEmpty(family.familyId))
                    continue;
                if (_familyStoreCache.ContainsKey(family.familyId))
                    continue;

                bool alreadyListed = false;
                for (int j = 0; j < dest.Count; j++)
                {
                    if (dest[j] != null && dest[j].familyId == family.familyId)
                    {
                        alreadyListed = true;
                        break;
                    }
                }

                if (!alreadyListed)
                    dest.Add(family);
            }

            return dest.Count;
        }

        /// <summary>How many distinct family ids exist on the default planet-family catalog.</summary>
        int CountDistinctCatalogFamilies()
        {
            var config = PlanetShipFamilyConfig.LoadDefault();
            if (config?.families == null)
                return 0;

            int count = 0;
            for (int i = 0; i < config.families.Count; i++)
            {
                ShipFamilyDefinition family = config.families[i]?.shipFamilyDefinition;
                if (family == null || string.IsNullOrEmpty(family.familyId))
                    continue;

                bool seen = false;
                for (int j = 0; j < i; j++)
                {
                    ShipFamilyDefinition earlier = config.families[j]?.shipFamilyDefinition;
                    if (earlier != null && earlier.familyId == family.familyId)
                    {
                        seen = true;
                        break;
                    }
                }

                if (!seen)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// True when every distinct catalog family has a cached GEAR grid (or the catalog is empty).
        /// </summary>
        bool AreAllCatalogFamilyStoresCached()
        {
            return CollectUncachedCatalogFamilies(_catalogFamilyScratch) == 0;
        }

        /// <summary>
        /// Builds the next missing planet-family GEAR grid and keeps it in
        /// <see cref="_familyStoreCache"/>. Returns true when at least one family is cached.
        /// </summary>
        /// <param name="homePlanetId">Team home planet id for adapter bind.</param>
        /// <returns>True if the cache has at least one family after this tick.</returns>
        bool TryCacheNextFamilyStore(int homePlanetId)
        {
            // --- Find an uncached family ---
            if (CardShopSystem.Instance == null)
                return _familyStoreCache.Count > 0;

            EcsGameBridge.CopyKnownPlanetIds(_idlePlanetIdScratch);
            if (homePlanetId > 0 && !_idlePlanetIdScratch.Contains(homePlanetId))
                _idlePlanetIdScratch.Insert(0, homePlanetId);
            else if (homePlanetId > 0)
            {
                _idlePlanetIdScratch.Remove(homePlanetId);
                _idlePlanetIdScratch.Insert(0, homePlanetId);
            }

            for (int i = 0; i < _idlePlanetIdScratch.Count; i++)
            {
                int planetId = _idlePlanetIdScratch[i];
                ShipFamilyDefinition family = CardShopSystem.Instance.GetShipFamilyForStorePlanet(planetId, currentShip);
                string key = family != null ? family.familyId : string.Empty;
                if (string.IsNullOrEmpty(key) || _familyStoreCache.ContainsKey(key))
                    continue;

                BindEcsViews(planetId, homePlanetId);
                bool wasActive = _moonDockLayoutActive;
                _moonDockLayoutActive = true;
                BuildAndCacheFamilyStore(family);
                _moonDockLayoutActive = wasActive;
                return _familyStoreCache.Count > 0;
            }

            return _familyStoreCache.Count > 0;
        }

        /// <summary>
        /// Shows exactly one GEAR section for <paramref name="family"/>. Reuses the cached
        /// GameObject when that family was already built so we never stack two grids.
        /// </summary>
        void BuildAndCacheFamilyStore(ShipFamilyDefinition family)
        {
            // --- One visible grid ---
            // [TITAN-ORBIT] Creating a new MoonDockStoreSection without hiding leftovers
            // stacked every family's cards in the Gear scroll (the "big Family panel").
            string key = family != null ? family.familyId : string.Empty;
            if (TryShowExistingFamilyStoreSection(key))
            {
                RebuildMoonDockEquipmentStore(family);
                SyncCachedFamilyStoreCards(key);
                return;
            }

            HideEveryGearStoreSection();
            StashLiveFamilyStoreIfNeeded();
            CreateMoonDockStoreSection();
            RebuildMoonDockEquipmentStore(family);
            StashLiveFamilyStoreIfNeeded();
        }

        /// <summary>
        /// Snapshots the live GEAR section into <see cref="_familyStoreCache"/> if it is
        /// a finished family grid we have not stored yet. Hides that section after the snapshot
        /// so the next family's build cannot sit on top of it.
        /// </summary>
        void StashLiveFamilyStoreIfNeeded()
        {
            if (moonDockStoreSection == null)
                return;
            if (_moonDockEquipmentCardLayoutVersionBuilt != MoonDockEquipmentCardLayoutVersion)
                return;
            if (_moonDockStoreCards.Count == 0 && string.IsNullOrEmpty(_moonDockStoreBuiltForFamilyKey))
                return;

            string key = _moonDockStoreBuiltForFamilyKey ?? string.Empty;
            if (_familyStoreCache.TryGetValue(key, out CachedFamilyStore existing) && existing != null)
            {
                // --- Refresh an already-cached row ---
                // Rebuild-in-place updates the card list; do not leave a second Section allocated.
                existing.Section = moonDockStoreSection;
                existing.GridContent = _moonDockStoreGridContent;
                existing.Grid = _moonDockStoreGrid;
                existing.PackGrid = _moonDockPackGrid;
                existing.ScrollViewport = _moonDockStoreScrollViewport;
                existing.LayoutVersion = MoonDockEquipmentCardLayoutVersion;
                existing.Cards.Clear();
                for (int i = 0; i < _moonDockStoreCards.Count; i++)
                    existing.Cards.Add(_moonDockStoreCards[i]);
                moonDockStoreSection.SetActive(false);
                return;
            }

            var cached = new CachedFamilyStore
            {
                FamilyKey = key,
                Section = moonDockStoreSection,
                GridContent = _moonDockStoreGridContent,
                Grid = _moonDockStoreGrid,
                PackGrid = _moonDockPackGrid,
                ScrollViewport = _moonDockStoreScrollViewport,
                LayoutVersion = MoonDockEquipmentCardLayoutVersion,
            };
            for (int i = 0; i < _moonDockStoreCards.Count; i++)
                cached.Cards.Add(_moonDockStoreCards[i]);
            _familyStoreCache[key] = cached;
            moonDockStoreSection.SetActive(false);
        }

        /// <summary>Copies the live card list onto the cache entry for <paramref name="familyKey"/>.</summary>
        void SyncCachedFamilyStoreCards(string familyKey)
        {
            if (familyKey == null)
                familyKey = string.Empty;
            if (!_familyStoreCache.TryGetValue(familyKey, out CachedFamilyStore cached) || cached == null)
            {
                StashLiveFamilyStoreIfNeeded();
                if (moonDockStoreSection != null)
                    moonDockStoreSection.SetActive(true);
                return;
            }

            cached.Section = moonDockStoreSection;
            cached.GridContent = _moonDockStoreGridContent;
            cached.Grid = _moonDockStoreGrid;
            cached.PackGrid = _moonDockPackGrid;
            cached.ScrollViewport = _moonDockStoreScrollViewport;
            cached.LayoutVersion = MoonDockEquipmentCardLayoutVersion;
            cached.Cards.Clear();
            for (int i = 0; i < _moonDockStoreCards.Count; i++)
                cached.Cards.Add(_moonDockStoreCards[i]);
        }

        /// <summary>Hides every cached GEAR section so only the docked family is visible.</summary>
        void HideAllCachedFamilyStores()
        {
            foreach (var pair in _familyStoreCache)
            {
                if (pair.Value?.Section != null)
                    pair.Value.Section.SetActive(false);
            }
        }

        /// <summary>
        /// Hides cached grids, the live section, and any leftover MoonDockStoreSection
        /// children under the Gear host (orphans from an earlier double-create).
        /// </summary>
        void HideEveryGearStoreSection()
        {
            HideAllCachedFamilyStores();
            if (moonDockStoreSection != null)
                moonDockStoreSection.SetActive(false);
            HideOrphanGearStoreSections(destroyUntracked: true);
        }

        /// <summary>
        /// Walks Gear-host children named MoonDockStoreSection and hides them.
        /// When <paramref name="destroyUntracked"/> is true, destroys sections that are not
        /// the live ref and not in <see cref="_familyStoreCache"/> (duplicate leftovers).
        /// </summary>
        void HideOrphanGearStoreSections(bool destroyUntracked)
        {
            if (moonDockCenterGearHost == null)
                return;

            for (int i = moonDockCenterGearHost.childCount - 1; i >= 0; i--)
            {
                Transform child = moonDockCenterGearHost.GetChild(i);
                if (child == null || child.name != "MoonDockStoreSection")
                    continue;

                GameObject go = child.gameObject;
                bool tracked = go == moonDockStoreSection || IsCachedFamilyStoreSection(go);
                if (!tracked && destroyUntracked)
                {
                    Destroy(go);
                    continue;
                }

                HideLegacyFamilyRail(go);
                go.SetActive(false);
            }
        }

        /// <summary>
        /// Older Gear sections painted a FAMILY caption under GEAR. Hide that leftover —
        /// the left dock already names the hull, and weapon cards now show their bullet type.
        /// </summary>
        static void HideLegacyFamilyRail(GameObject section)
        {
            if (section == null)
                return;
            Transform rail = section.transform.Find("FamilyRail");
            if (rail != null)
                rail.gameObject.SetActive(false);
        }

        /// <summary>True when <paramref name="section"/> is one of the cached family grids.</summary>
        bool IsCachedFamilyStoreSection(GameObject section)
        {
            if (section == null)
                return false;
            foreach (var pair in _familyStoreCache)
            {
                if (pair.Value != null && pair.Value.Section == section)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Makes the cached GEAR grid for <paramref name="familyKey"/> the only visible section.
        /// Returns false when that family has not been built, or its card layout is stale.
        /// </summary>
        bool TryApplyCachedFamilyStore(string familyKey)
        {
            if (familyKey == null)
                familyKey = string.Empty;
            if (!_familyStoreCache.TryGetValue(familyKey, out CachedFamilyStore cached) || cached?.Section == null)
                return false;
            // Stale layout (weapon-card copy, tile metrics) must rebuild — do not stamp a new version here.
            if (cached.LayoutVersion != MoonDockEquipmentCardLayoutVersion)
                return false;

            return ShowCachedFamilyStore(cached);
        }

        /// <summary>
        /// Shows an existing cached section even when its layout version is stale so a rebuild
        /// can reuse the GameObject instead of stacking a second grid.
        /// </summary>
        bool TryShowExistingFamilyStoreSection(string familyKey)
        {
            if (familyKey == null)
                familyKey = string.Empty;
            if (!_familyStoreCache.TryGetValue(familyKey, out CachedFamilyStore cached) || cached?.Section == null)
                return false;
            return ShowCachedFamilyStore(cached);
        }

        /// <summary>Hides every other family grid, then wires live refs to <paramref name="cached"/>.</summary>
        bool ShowCachedFamilyStore(CachedFamilyStore cached)
        {
            if (cached?.Section == null)
                return false;

            HideEveryGearStoreSection();
            cached.Section.SetActive(true);
            HideLegacyFamilyRail(cached.Section);
            moonDockStoreSection = cached.Section;
            _moonDockStoreGridContent = cached.GridContent;
            _moonDockStoreGrid = cached.Grid;
            _moonDockPackGrid = cached.PackGrid;
            _moonDockStoreScrollViewport = cached.ScrollViewport;
            _moonDockStoreBuiltForFamilyKey = cached.FamilyKey;
            _moonDockEquipmentCardLayoutVersionBuilt = cached.LayoutVersion;
            _moonDockStoreCards.Clear();
            for (int i = 0; i < cached.Cards.Count; i++)
                _moonDockStoreCards.Add(cached.Cards[i]);
            return true;
        }

        /// <summary>
        /// Opens the already-built SHIPS view: paint current hull / Bank, then fade the
        /// backdrop in. Does not spawn tree nodes or rebuild the GEAR grid.
        /// </summary>
        void RevealWarmedShipsView()
        {
            // --- Light paint ---
            // Swap the prebuilt GEAR grid for this moon's family so the first Gear click
            // does not Instantiate cards. Then paint Bank / hull and fade the overlay in.
            ApplyCachedStoreForBoundPlanet();
            RefreshSlots();
            RefreshEquipmentSlots();
            // SetMoonDockCenterView paints the sidebar once. A second RefreshSidebar
            // here used to populate the hero card twice on the open frame.
            if (!_moonDockMenuClosedByUser)
                SetMoonDockCenterView(MoonDockCenterView.Ships, reuseWarmedTree: true);
        }

        /// <summary>
        /// Points the live GEAR host at the cached section for the bound store planet's family.
        /// Builds that family now only if idle cache never reached it (rushed first land).
        /// </summary>
        void ApplyCachedStoreForBoundPlanet()
        {
            Planet storePlanet = GetShipUpgradeStorePlanet();
            ShipFamilyDefinition family = null;
            if (CardShopSystem.Instance != null && storePlanet != null)
                family = CardShopSystem.Instance.GetShipFamilyForStorePlanet(storePlanet.PlanetId, currentShip);
            string key = family != null ? family.familyId : string.Empty;
            if (TryApplyCachedFamilyStore(key))
                return;

            bool wasActive = _moonDockLayoutActive;
            _moonDockLayoutActive = true;
            BuildAndCacheFamilyStore(family);
            TryApplyCachedFamilyStore(key);
            _moonDockLayoutActive = wasActive;
        }

        /// <summary>
        /// Hides the Orbit Menu overlay without dismantling the moon-dock split.
        /// Next land reuses chrome + tree; only visual state is refreshed.
        /// </summary>
        void ConcealMoonDockMenu()
        {
            // --- Conceal ---
            ApplyShipTreeHudObscuring(false);
            _moonDockLayoutActive = false;
            _moonDockCenterView = MoonDockCenterView.None;
            // Next land must re-arm the hidden tree once. Forgetting this left the
            // backdrop inactive and pushed Activate + a full canvas rebuild onto Show.
            _landPrepareRearmed = false;
            _sidebarShipPaintValid = false;
            _storeRefreshLoadoutFingerprint = int.MinValue;
            if (_planetStoreLockRoot != null)
                _planetStoreLockRoot.SetActive(false);
            if (moonDockCenterBackdrop != null)
            {
                // Keep the warmed tree active. SetActive(false) made the next land
                // pay ActivateAwake plus a canvas rebuild for every card.
                if (_moonDockTreeWarmed)
                    SetMoonDockOverlayRendering(false);
                else
                    moonDockCenterBackdrop.SetActive(false);
            }
            if (_moonDockBackdropGroup != null)
            {
                _moonDockBackdropGroup.alpha = 0f;
                _moonDockBackdropGroup.blocksRaycasts = false;
                _moonDockBackdropGroup.interactable = false;
            }
            // Pads stay active with the warmed tree. Tell the probe the menu is gone
            // so STAT TELEMETRY cannot stay up on the last hovered lane.
            ShipPowerBarStatHoverRelay.NotifyMenuHidden();
        }

        /// <summary>Nested canvas so the dock can stay active without redrawing during flight.</summary>
        Canvas _moonDockOverlayCanvas;
        /// <summary>Clicks on the dock. A nested canvas is not hit by the parent raycaster.</summary>
        GraphicRaycaster _moonDockOverlayRaycaster;

        /// <summary>
        /// Adds a <see cref="CanvasGroup"/> on the dock backdrop so warmup can keep the
        /// hierarchy active (for layout) while alpha 0 hides it from the player.
        /// </summary>
        void EnsureMoonDockBackdropGroup()
        {
            // --- CanvasGroup ---
            if (moonDockCenterBackdrop == null)
                return;
            if (_moonDockBackdropGroup == null)
                _moonDockBackdropGroup = moonDockCenterBackdrop.GetComponent<CanvasGroup>();
            if (_moonDockBackdropGroup == null)
                _moonDockBackdropGroup = moonDockCenterBackdrop.AddComponent<CanvasGroup>();
            EnsureMoonDockOverlayCanvas();
        }

        /// <summary>
        /// Gives the dock its own canvas. Disabling that canvas hides the menu without
        /// <c>SetActive(false)</c>, so the next land does not run ActivateAwake on every card.
        /// </summary>
        void EnsureMoonDockOverlayCanvas()
        {
            if (moonDockCenterBackdrop == null)
                return;
            if (_moonDockOverlayCanvas == null)
                _moonDockOverlayCanvas = moonDockCenterBackdrop.GetComponent<Canvas>();
            if (_moonDockOverlayCanvas == null)
            {
                Canvas parent = null;
                if (moonDockCenterBackdrop.transform.parent != null)
                    parent = moonDockCenterBackdrop.transform.parent.GetComponentInParent<Canvas>();
                _moonDockOverlayCanvas = moonDockCenterBackdrop.AddComponent<Canvas>();
                _moonDockOverlayCanvas.overrideSorting = false;
                if (parent != null)
                    _moonDockOverlayCanvas.additionalShaderChannels = parent.additionalShaderChannels;
            }

            if (_moonDockOverlayRaycaster == null)
                _moonDockOverlayRaycaster = moonDockCenterBackdrop.GetComponent<GraphicRaycaster>();
            if (_moonDockOverlayRaycaster == null)
                _moonDockOverlayRaycaster = moonDockCenterBackdrop.AddComponent<GraphicRaycaster>();
        }

        /// <summary>
        /// Turns dock rendering on or off. The GameObjects stay active once the tree exists.
        /// </summary>
        /// <param name="render">True while the hidden prepare or the visible menu needs graphics.</param>
        void SetMoonDockOverlayRendering(bool render)
        {
            EnsureMoonDockOverlayCanvas();
            if (_moonDockOverlayCanvas != null)
                _moonDockOverlayCanvas.enabled = render;
            if (_moonDockOverlayRaycaster != null)
                _moonDockOverlayRaycaster.enabled = render;
        }

        /// <summary>
        /// Gems on the latest server deposit beat. The menu leaves a gap of this size
        /// for the sound-effect tick, and treats anything larger as an AI deposit
        /// that has to be painted immediately.
        /// </summary>
        static float ReadInFlightDepositChunk()
        {
            if (EcsGameBridge.TryGetLocalShipDepositFeedback(out ShipDepositFeedback feedback))
                return Mathf.Max(0f, feedback.LastChunkAmount);
            return 0f;
        }

        public void RefreshFromReceivedGems()
        {
            // --- Authoritative Bank from RPC / live ledger ---
            // One in-flight beat stays on the metronome so GEM DEPOSITS stays with the
            // sound. A bigger gap is gems the metronome missed (AI deposit, or the total
            // from before this menu opened) and has to be painted now.
            float inFlightChunk = ReadInFlightDepositChunk();
            bool metronomeBank = MoonOrbitClientState.WantDepositGems
                || MoonOrbitClientState.TryGetOptimisticDepositBank(out _);
            if (metronomeBank)
            {
                MoonOrbitClientState.EnsureOptimisticDepositBankSeed(lastReceivedGems);
                // RPC path may correct a late/stale seed. A gap bigger than one beat
                // is an AI deposit the metronome never painted.
                MoonOrbitClientState.ApplyAuthoritativeBankBaseline(lastReceivedGems, inFlightChunk);
                if (MoonOrbitClientState.TryGetOptimisticDepositBank(out float optBank))
                    contributedGems = optBank;
                else
                    contributedGems = lastReceivedGems;
            }
            else
            {
                contributedGems = lastReceivedGems;
            }

            RefreshStoreLabels();
        }

        private void SubscribeEquipmentUiWatch(Starship ship)
        {
            _equipmentUiWatchShip = ship;
        }

        private void UnsubscribeEquipmentUiWatch()
        {
            _equipmentUiWatchShip = null;
        }

        private void RefreshAll()
        {
            RefreshStoreLabels();
            RefreshSlots();
            RefreshEquipmentSlots();
            RefreshSidebar();
        }

        private void EnsurePanelExists()
        {
            if (rootPanel != null && rootPanel) return;

            rootPanel = null;
            storeContentRoot = null;
            cardsTabContent = null;
            shipsTabContent = null;
            shipTreeCenterRow = null;
            shipTreeCanvas = null;
            shipsRowsContainer = null;

            Canvas canvas = GetComponentInParent<Canvas>(true);
            if (canvas == null) canvas = UnityEngine.Object.FindFirstObjectByType<Canvas>();
            if (canvas == null) return;

            if (transform == null || !transform) return;

            // Always position this panel top-left under ShipStatsPanel (fixes center positioning in existing scenes).
            var myRect = transform as RectTransform;
            if (myRect == null) myRect = gameObject.AddComponent<RectTransform>();
            myRect.anchorMin = new Vector2(0f, 1f);
            myRect.anchorMax = new Vector2(0f, 1f);
            myRect.pivot = new Vector2(0f, 1f);
            myRect.anchoredPosition = new Vector2(LeftMargin, -TopOffsetBelowShipStats);
            myRect.sizeDelta = new Vector2(Mathf.Max(PanelWidth, SlotPanelWidthConst), 860f);

            // Build content as child of this panel so it appears under ShipStatsPanel (position comes from this transform).
            rootPanel = new GameObject("OrbitStationRoot");
            rootPanel.transform.SetParent(transform, false);
            var rootRect = rootPanel.AddComponent<RectTransform>();
            rootRect.anchorMin = Vector2.zero;
            rootRect.anchorMax = Vector2.one;
            rootRect.offsetMin = Vector2.zero;
            rootRect.offsetMax = Vector2.zero;
            rootPanel.AddComponent<Image>().color = new Color(0f, 0f, 0f, 0f);

            // —— Independent Ship Slot Panel (6 wide, roomy cards) ——
            int slotGridRows = Mathf.Min(2, (MaxSlotRows + SlotGridColumns - 1) / SlotGridColumns);
            float slotGridTotalH = slotGridRows * SlotCardHeight + (slotGridRows - 1) * SlotCellSpacing;
            float slotPanelHeight = SlotPanelHeaderHeight + 8f + slotGridTotalH + 12f;

            slotPanel = new GameObject("ShipSlotPanel");
            slotPanel.transform.SetParent(rootPanel.transform, false);
            slotPanelRect = slotPanel.AddComponent<RectTransform>();
            slotPanelRect.anchorMin = new Vector2(0f, 1f);
            slotPanelRect.anchorMax = new Vector2(1f, 1f);
            slotPanelRect.pivot = new Vector2(0.5f, 1f);
            slotPanelRect.anchoredPosition = Vector2.zero;
            slotPanelRect.offsetMin = new Vector2(12f, -slotPanelHeight);
            slotPanelRect.offsetMax = new Vector2(-12f, 0f);
            var slotPanelImg = slotPanel.AddComponent<Image>();
            slotPanelImg.color = new Color(0.08f, 0.1f, 0.16f, 0.94f);
            if (panelBackgroundSprite != null) { slotPanelImg.sprite = panelBackgroundSprite; slotPanelImg.type = panelBackgroundSprite.border.sqrMagnitude > 0 ? Image.Type.Sliced : Image.Type.Simple; }

            float slotY = -4f;
            loadoutSectionLabel = CreateSectionLabelWithRef(slotPanel.transform, "Loadout", OrbitDockSidebarPanelUI.SectionTitleUpgradeCards, ref slotY);
            slotY -= 8f;
            slotGridRoot = new GameObject("SlotGrid");
            slotGridRoot.transform.SetParent(slotPanel.transform, false);
            slotGridRect = slotGridRoot.AddComponent<RectTransform>();
            slotGridRect.anchorMin = new Vector2(0f, 1f);
            slotGridRect.anchorMax = new Vector2(1f, 1f);
            slotGridRect.pivot = new Vector2(0.5f, 1f);
            slotGridRect.anchoredPosition = new Vector2(0f, slotY);
            slotGridRect.sizeDelta = new Vector2(-24f, slotGridTotalH);
            var gridLayout = slotGridRoot.AddComponent<GridLayoutGroup>();
            gridLayout.cellSize = new Vector2(SlotCardWidth, SlotCardHeight);
            gridLayout.spacing = new Vector2(SlotCellSpacing, SlotCellSpacing);
            gridLayout.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            gridLayout.constraintCount = SlotGridColumns;
            gridLayout.childAlignment = TextAnchor.UpperLeft;
            slotBoxes = new GameObject[MaxSlotRows];
            slotBgImages = new Image[MaxSlotRows];
            slotBorderImages = new Image[MaxSlotRows];
            slotLevelTexts = new TextMeshProUGUI[MaxSlotRows];
            slotTitleTexts = new TextMeshProUGUI[MaxSlotRows];
            slotDescTexts = new TextMeshProUGUI[MaxSlotRows];
            slotDeleteButtons = new Button[MaxSlotRows];
            for (int i = 0; i < MaxSlotRows; i++)
            {
                CreateSlotBoxForGrid(slotGridRoot.transform, SlotCardWidth, SlotCardHeight, i, out slotBoxes[i], out slotBgImages[i], out slotBorderImages[i], out slotLevelTexts[i], out slotTitleTexts[i], out slotDescTexts[i], out slotDeleteButtons[i]);
                int idx = i;
                if (slotDeleteButtons[i] != null)
                    slotDeleteButtons[i].onClick.AddListener(() => ShowCardRemoveConfirm(idx));
            }

            // —— Equipment Slot Panel ——
            int equipmentGridRows = Mathf.Min(2, (MaxSlotRows + SlotGridColumns - 1) / SlotGridColumns);
            float equipmentGridTotalH = equipmentGridRows * SlotCardHeight + (equipmentGridRows - 1) * SlotCellSpacing;
            float equipmentPanelHeight = SlotPanelHeaderHeight + 8f + equipmentGridTotalH + 12f;

            equipmentPanel = new GameObject("ShipEquipmentPanel");
            equipmentPanel.transform.SetParent(rootPanel.transform, false);
            equipmentPanelRect = equipmentPanel.AddComponent<RectTransform>();
            equipmentPanelRect.anchorMin = new Vector2(0f, 1f);
            equipmentPanelRect.anchorMax = new Vector2(1f, 1f);
            equipmentPanelRect.pivot = new Vector2(0.5f, 1f);
            equipmentPanelRect.anchoredPosition = Vector2.zero;
            equipmentPanelRect.offsetMin = new Vector2(12f, -(slotPanelHeight + 8f + equipmentPanelHeight));
            equipmentPanelRect.offsetMax = new Vector2(-12f, -(slotPanelHeight + 8f));
            var equipmentPanelImg = equipmentPanel.AddComponent<Image>();
            equipmentPanelImg.color = new Color(0.08f, 0.1f, 0.16f, 0.94f);
            if (panelBackgroundSprite != null) { equipmentPanelImg.sprite = panelBackgroundSprite; equipmentPanelImg.type = panelBackgroundSprite.border.sqrMagnitude > 0 ? Image.Type.Sliced : Image.Type.Simple; }

            float equipmentY = -4f;
            equipmentSectionLabel = CreateSectionLabelWithRef(equipmentPanel.transform, "Equipment", OrbitDockSidebarPanelUI.SectionTitleEquipment, ref equipmentY);
            equipmentY -= 8f;
            equipmentGridRoot = new GameObject("EquipmentGrid");
            equipmentGridRoot.transform.SetParent(equipmentPanel.transform, false);
            equipmentGridRect = equipmentGridRoot.AddComponent<RectTransform>();
            equipmentGridRect.anchorMin = new Vector2(0f, 1f);
            equipmentGridRect.anchorMax = new Vector2(1f, 1f);
            equipmentGridRect.pivot = new Vector2(0.5f, 1f);
            equipmentGridRect.anchoredPosition = new Vector2(0f, equipmentY);
            equipmentGridRect.sizeDelta = new Vector2(-24f, equipmentGridTotalH);
            var equipmentGridLayout = equipmentGridRoot.AddComponent<GridLayoutGroup>();
            equipmentGridLayout.cellSize = new Vector2(SlotCardWidth, SlotCardHeight);
            equipmentGridLayout.spacing = new Vector2(SlotCellSpacing, SlotCellSpacing);
            equipmentGridLayout.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            equipmentGridLayout.constraintCount = SlotGridColumns;
            equipmentGridLayout.childAlignment = TextAnchor.UpperLeft;
            equipmentBoxes = new GameObject[MaxSlotRows];
            equipmentBgImages = new Image[MaxSlotRows];
            equipmentBorderImages = new Image[MaxSlotRows];
            equipmentChargeTexts = new TextMeshProUGUI[MaxSlotRows];
            equipmentTitleTexts = new TextMeshProUGUI[MaxSlotRows];
            equipmentDescTexts = new TextMeshProUGUI[MaxSlotRows];
            equipmentDeleteButtons = new Button[MaxSlotRows];
            equipmentBonusAdButtons = new Button[MaxSlotRows];
            for (int i = 0; i < MaxSlotRows; i++)
            {
                CreateSlotBoxForGrid(equipmentGridRoot.transform, SlotCardWidth, SlotCardHeight, i, out equipmentBoxes[i], out equipmentBgImages[i], out equipmentBorderImages[i], out equipmentChargeTexts[i], out equipmentTitleTexts[i], out equipmentDescTexts[i], out equipmentDeleteButtons[i]);
                int idx = i;
                if (equipmentDeleteButtons[i] != null)
                    equipmentDeleteButtons[i].onClick.AddListener(() => RemoveEquippedGearImmediately(idx));
                equipmentBonusAdButtons[i] = CreateEquipmentBonusAdButton(equipmentBoxes[i].transform);
            }

            // —— Store Panel ——
            float storePanelTop = slotPanelHeight + equipmentPanelHeight + 16f;
            storePanel = new GameObject("StorePanel");
            storePanel.transform.SetParent(rootPanel.transform, false);
            storePanelRect = storePanel.AddComponent<RectTransform>();
            storePanelRect.anchorMin = new Vector2(0f, 0f);
            storePanelRect.anchorMax = new Vector2(1f, 1f);
            storePanelRect.offsetMin = new Vector2(12f, 12f);
            storePanelRect.offsetMax = new Vector2(-12f, -storePanelTop);
            var storePanelImg = storePanel.AddComponent<Image>();
            storePanelImg.color = new Color(0.06f, 0.07f, 0.12f, 0.96f);
            if (panelBackgroundSprite != null) { storePanelImg.sprite = panelBackgroundSprite; storePanelImg.type = panelBackgroundSprite.border.sqrMagnitude > 0 ? Image.Type.Sliced : Image.Type.Simple; }

            float storeY = 0f;
            CreateSectionLabel(storePanel.transform, "Store", "Store", ref storeY);
            gemsText = CreateTMP(storePanel.transform, "Gems", "Your contributed gems: 0", 14, ref storeY);
            storeY -= 4f;
            const float StoreBlockShiftUpPx = 14f; // Tighter header: tabs + scroll start higher in the store panel
            storeY += StoreBlockShiftUpPx;

            // Scroll + content for store
            var scrollViewGo = new GameObject("StoreScrollView");
            scrollViewGo.transform.SetParent(storePanel.transform, false);
            var scrollViewRect = scrollViewGo.AddComponent<RectTransform>();
            scrollViewRect.anchorMin = new Vector2(0f, 0f);
            scrollViewRect.anchorMax = new Vector2(1f, 1f);
            scrollViewRect.offsetMin = new Vector2(12f, 12f);
            scrollViewRect.offsetMax = new Vector2(-28f, storeY); // Leave room for scrollbar
            storeScrollRect = scrollViewGo.AddComponent<ScrollRect>();
            storeScrollRect.horizontal = false;
            storeScrollRect.vertical = true;
            storeScrollRect.movementType = ScrollRect.MovementType.Clamped;
            storeScrollRect.scrollSensitivity = 20f;
            var viewport = new GameObject("Viewport");
            viewport.transform.SetParent(scrollViewGo.transform, false);
            var viewportRect = viewport.AddComponent<RectTransform>();
            viewportRect.anchorMin = Vector2.zero;
            viewportRect.anchorMax = Vector2.one;
            viewportRect.offsetMin = Vector2.zero;
            viewportRect.offsetMax = Vector2.zero;
            viewport.AddComponent<RectMask2D>();
            var viewportImg = viewport.AddComponent<Image>();
            viewportImg.color = new Color(1f, 1f, 1f, 0.01f);
            viewportImg.raycastTarget = true; // Required for ScrollRect to receive drag events
            viewport.AddComponent<ScrollRectForwarder>();
            storeScrollRect.viewport = viewportRect;
            storeContentRoot = new GameObject("StoreContent").AddComponent<RectTransform>();
            storeContentRoot.SetParent(viewport.transform, false);
            // Horizontal stretch: width = viewportWidth + sizeDelta.x — keep x=0 so content matches viewport (not 2× wide).
            storeContentRoot.anchorMin = new Vector2(0f, 1f);
            storeContentRoot.anchorMax = new Vector2(1f, 1f);
            storeContentRoot.pivot = new Vector2(0f, 1f);
            storeContentRoot.anchoredPosition = Vector2.zero;
            storeContentRoot.sizeDelta = new Vector2(0f, 800f); // height updated below; width follows viewport
            var contentBg = storeContentRoot.gameObject.AddComponent<Image>();
            contentBg.color = new Color(0f, 0f, 0f, 0.01f);
            contentBg.raycastTarget = true;
            storeContentRoot.gameObject.AddComponent<ScrollRectForwarder>();
            var contentSizeFitter = storeContentRoot.gameObject.AddComponent<ContentSizeFitter>();
            contentSizeFitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            contentSizeFitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            // Disable so we control content height explicitly (ContentSizeFitter can prevent scrolling)
            contentSizeFitter.enabled = false;
            var contentVlg = storeContentRoot.gameObject.AddComponent<VerticalLayoutGroup>();
            contentVlg.childAlignment = TextAnchor.UpperCenter;
            contentVlg.childControlWidth = true;
            contentVlg.childControlHeight = true;
            contentVlg.childForceExpandWidth = true;
            contentVlg.childForceExpandHeight = false;
            contentVlg.spacing = 0f;
            storeScrollRect.content = storeContentRoot;

            // Cards tab content — vertical layout (moon dock + legacy orbit panel)
            cardsTabContent = new GameObject("CardsTabContent");
            cardsTabContent.transform.SetParent(storeContentRoot, false);
            var cardsContentRect = cardsTabContent.AddComponent<RectTransform>();
            cardsContentRect.anchorMin = new Vector2(0f, 1f);
            cardsContentRect.anchorMax = new Vector2(1f, 1f);
            cardsContentRect.pivot = new Vector2(0.5f, 1f);
            cardsContentRect.offsetMin = Vector2.zero;
            cardsContentRect.offsetMax = Vector2.zero;
            var cardsTabVlg = cardsTabContent.AddComponent<VerticalLayoutGroup>();
            cardsTabVlg.spacing = 10f;
            cardsTabVlg.padding = new RectOffset(16, 16, 12, 12);
            cardsTabVlg.childAlignment = TextAnchor.UpperCenter;
            cardsTabVlg.childControlWidth = true;
            cardsTabVlg.childControlHeight = true;
            cardsTabVlg.childForceExpandWidth = true;
            cardsTabVlg.childForceExpandHeight = true;

            CreateMoonDockSectionHeader(
                cardsTabContent.transform,
                "CARDS",
                "Pay gems to spin three offers — pick one for a LOADOUT slot.",
                OrbitDockSidebarPanelUI.UpgradeCardsAccent);

            var spinBlockGo = new GameObject("CardSpinBlock");
            spinBlockGo.transform.SetParent(cardsTabContent.transform, false);
            var spinBlockLe = spinBlockGo.AddComponent<LayoutElement>();
            spinBlockLe.flexibleWidth = 1f;
            spinBlockLe.flexibleHeight = 1f;
            spinBlockLe.preferredHeight = 36f + 10f + MoonDockUpgradeSpinCardHeight;
            spinBlockLe.minHeight = 220f;
            _cardSpinBlockLayout = spinBlockLe;
            var spinBlockVlg = spinBlockGo.AddComponent<VerticalLayoutGroup>();
            spinBlockVlg.spacing = 10f;
            spinBlockVlg.padding = new RectOffset(8, 8, 8, 8);
            spinBlockVlg.childAlignment = TextAnchor.MiddleCenter;
            spinBlockVlg.childControlWidth = true;
            spinBlockVlg.childControlHeight = true;
            spinBlockVlg.childForceExpandWidth = true;
            spinBlockVlg.childForceExpandHeight = false;
            _cardSpinBlockVlg = spinBlockVlg;

            var spinBtnGo = new GameObject("CardSpinButton");
            spinBtnGo.transform.SetParent(spinBlockGo.transform, false);
            _cardSpinButtonLayout = spinBtnGo.AddComponent<LayoutElement>();
            _cardSpinButtonLayout.flexibleWidth = 1f;
            _cardSpinButtonLayout.preferredHeight = 36f;
            _cardSpinButtonLayout.minHeight = 34f;
            var spinImg = spinBtnGo.AddComponent<Image>();
            cardSpinButtonImage = spinImg;
            spinImg.color = MoonDockSpinButtonIdle;
            if (buttonSprite != null) { spinImg.sprite = buttonSprite; spinImg.type = Image.Type.Sliced; }
            var spinOutline = spinBtnGo.AddComponent<Outline>();
            spinOutline.effectColor = new Color(
                OrbitDockSidebarPanelUI.UpgradeCardsAccent.r,
                OrbitDockSidebarPanelUI.UpgradeCardsAccent.g,
                OrbitDockSidebarPanelUI.UpgradeCardsAccent.b,
                0.72f);
            spinOutline.effectDistance = new Vector2(1f, -1f);
            cardSpinButton = spinBtnGo.AddComponent<Button>();
            var spinBtnColors = cardSpinButton.colors;
            spinBtnColors.normalColor = Color.white;
            spinBtnColors.highlightedColor = new Color(1.08f, 1.08f, 1.1f, 1f);
            spinBtnColors.pressedColor = new Color(0.92f, 0.94f, 0.98f, 1f);
            spinBtnColors.disabledColor = new Color(0.75f, 0.78f, 0.84f, 0.9f);
            cardSpinButton.colors = spinBtnColors;
            cardSpinButton.onClick.AddListener(OnCardSpinClick);
            var spinLabelGo = new GameObject("Text");
            spinLabelGo.transform.SetParent(spinBtnGo.transform, false);
            var spinLabelRect = spinLabelGo.AddComponent<RectTransform>();
            spinLabelRect.anchorMin = Vector2.zero;
            spinLabelRect.anchorMax = Vector2.one;
            spinLabelRect.offsetMin = new Vector2(12f, 4f);
            spinLabelRect.offsetMax = new Vector2(-12f, -4f);
            cardSpinButtonLabel = spinLabelGo.AddComponent<TextMeshProUGUI>();
            cardSpinButtonLabel.text = "Spin";
            cardSpinButtonLabel.fontSize = 14;
            cardSpinButtonLabel.fontStyle = FontStyles.Bold;
            cardSpinButtonLabel.alignment = TextAlignmentOptions.Center;
            cardSpinButtonLabel.color = Color.white;
            if (fontAsset != null) cardSpinButtonLabel.font = fontAsset;

            const int maxStoreCards = 3;
            var cardSpinRowGo = new GameObject("CardSpinRow");
            cardSpinRowGo.transform.SetParent(spinBlockGo.transform, false);
            var cardSpinRowLe = cardSpinRowGo.AddComponent<LayoutElement>();
            cardSpinRowLe.flexibleWidth = 1f;
            cardSpinRowLe.preferredHeight = MoonDockUpgradeSpinCardHeight;
            cardSpinRowLe.minHeight = MoonDockUpgradeSpinCardHeight;
            _cardSpinRowLayout = cardSpinRowGo.AddComponent<HorizontalLayoutGroup>();
            _cardSpinRowLayout.spacing = 12f;
            _cardSpinRowLayout.padding = new RectOffset(0, 0, 0, 0);
            _cardSpinRowLayout.childAlignment = TextAnchor.MiddleCenter;
            _cardSpinRowLayout.childControlWidth = true;
            _cardSpinRowLayout.childControlHeight = true;
            _cardSpinRowLayout.childForceExpandWidth = true;
            _cardSpinRowLayout.childForceExpandHeight = true;
            cardRoots = new GameObject[maxStoreCards];
            cardBgImages = new Image[maxStoreCards];
            cardTitleTexts = new TextMeshProUGUI[maxStoreCards];
            cardLevelTexts = new TextMeshProUGUI[maxStoreCards];
            cardDescTexts = new TextMeshProUGUI[maxStoreCards];
            cardButtons = new Button[maxStoreCards];
            cardEntries = new CardData[maxStoreCards];
            cardRarityFrameImages = new Image[maxStoreCards];
            cardIconImages = new Image[maxStoreCards];
            cardRarityLabels = new TextMeshProUGUI[maxStoreCards];
            for (int i = 0; i < maxStoreCards; i++)
            {
                CreateUpgradeSpinOfferCard(cardSpinRowGo.transform, i, out cardRoots[i], out cardRarityFrameImages[i], out cardBgImages[i], out cardIconImages[i], out cardTitleTexts[i], out cardLevelTexts[i], out cardRarityLabels[i], out cardDescTexts[i], out cardButtons[i]);
                if (cardRoots[i] != null)
                    cardRoots[i].AddComponent<ScrollRectForwarder>();
                int idx = i;
                cardButtons[i].onClick.AddListener(() => OnTakeSpinOffer(idx));
            }
            _upgradeSpinRowUsesTallLayout = true;

            var cardsLayoutEl = cardsTabContent.AddComponent<LayoutElement>();
            cardsLayoutEl.flexibleHeight = 1f;
            cardsLayoutEl.flexibleWidth = 1f;
            var cardsTabFitter = cardsTabContent.AddComponent<ContentSizeFitter>();
            cardsTabFitter.verticalFit = ContentSizeFitter.FitMode.Unconstrained;
            cardsTabFitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            ApplyMoonDockUpgradeCardsSectionHeight();

            // Ships tab content — fixed list of ship slots (like Cards tab), populated when tab is shown
            shipsTabContent = new GameObject("ShipsTabContent");
            shipsTabContent.transform.SetParent(storeContentRoot, false);
            var shipsContentRect = shipsTabContent.AddComponent<RectTransform>();
            shipsContentRect.anchorMin = new Vector2(0f, 1f);
            shipsContentRect.anchorMax = new Vector2(1f, 1f);
            shipsContentRect.pivot = new Vector2(0.5f, 1f);
            shipsContentRect.offsetMin = Vector2.zero;
            shipsContentRect.offsetMax = Vector2.zero;
            chassisButtons = new Button[MaxShipCards];
            chassisLabels = new TextMeshProUGUI[MaxShipCards];
            shipUnlockEntries = new ShipUnlockEntry[MaxShipCards];
            EnsureShipUpgradeTreeInstance(shipsTabContent.transform);

            shipsRowsContainer = null;

            float shipsContentHeight = Mathf.Max(820f, MaxShipCards * 40f + 60f);
            _shipsContentHeight = shipsContentHeight;
            var shipsLayoutEl = shipsTabContent.AddComponent<LayoutElement>();
            shipsLayoutEl.preferredHeight = shipsContentHeight;
            shipsLayoutEl.flexibleWidth = 1f;

            storeContentRoot.sizeDelta = new Vector2(0f, Mathf.Max(_cardsContentHeight, shipsContentHeight, 600f));

            // Vertical scrollbar for store + scroll up/down buttons
            const float scrollBtnHeight = 28f;
            var scrollbarGo = new GameObject("StoreScrollbar");
            scrollbarGo.transform.SetParent(storePanel.transform, false);
            var scrollbarRect = scrollbarGo.AddComponent<RectTransform>();
            scrollbarRect.anchorMin = new Vector2(1f, 0f);
            scrollbarRect.anchorMax = new Vector2(1f, 1f);
            scrollbarRect.pivot = new Vector2(1f, 1f);
            scrollbarRect.anchoredPosition = Vector2.zero;
            scrollbarRect.offsetMin = new Vector2(-20f, 12f + scrollBtnHeight);
            scrollbarRect.offsetMax = new Vector2(-12f, storeY - scrollBtnHeight);
            var scrollbar = scrollbarGo.AddComponent<Scrollbar>();
            scrollbar.direction = Scrollbar.Direction.BottomToTop;
            var scrollbarBg = scrollbarGo.AddComponent<Image>();
            scrollbarBg.color = new Color(0.1f, 0.12f, 0.18f, 0.8f);
            var scrollbarHandleArea = new GameObject("Sliding Area");
            scrollbarHandleArea.transform.SetParent(scrollbarGo.transform, false);
            var handleAreaRect = scrollbarHandleArea.AddComponent<RectTransform>();
            handleAreaRect.anchorMin = Vector2.zero;
            handleAreaRect.anchorMax = Vector2.one;
            handleAreaRect.offsetMin = new Vector2(2f, 2f);
            handleAreaRect.offsetMax = new Vector2(-2f, -2f);
            var scrollbarHandle = new GameObject("Handle");
            scrollbarHandle.transform.SetParent(scrollbarHandleArea.transform, false);
            var handleRect = scrollbarHandle.AddComponent<RectTransform>();
            handleRect.anchorMin = new Vector2(0f, 0f);
            handleRect.anchorMax = new Vector2(1f, 1f);
            handleRect.offsetMin = Vector2.zero;
            handleRect.offsetMax = Vector2.zero;
            var handleImg = scrollbarHandle.AddComponent<Image>();
            handleImg.color = new Color(0.35f, 0.45f, 0.65f, 0.95f);
            if (buttonSprite != null) { handleImg.sprite = buttonSprite; handleImg.type = Image.Type.Sliced; }
            scrollbar.handleRect = handleRect;
            scrollbar.targetGraphic = handleImg;
            storeScrollRect.verticalScrollbar = scrollbar;
            storeScrollRect.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;

            // Scroll Up / Scroll Down buttons (reliable scroll without wheel/drag)
            Button storeScrollUpBtn = CreateStoreScrollButton(storePanel.transform, "▲", true, storeY, scrollBtnHeight);
            Button storeScrollDownBtn = CreateStoreScrollButton(storePanel.transform, "▼", false, storeY, scrollBtnHeight);
            if (storeScrollUpBtn != null) storeScrollUpBtn.onClick.AddListener(OnStoreScrollUp);
            if (storeScrollDownBtn != null) storeScrollDownBtn.onClick.AddListener(OnStoreScrollDown);

            RefreshStoreTabVisibility();
            RefreshShipsTab();
            UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(storeContentRoot);
            if (canvas != null) Canvas.ForceUpdateCanvases();

            EnsureMoonDockChromeExists();
        }

        private void RefreshStoreTabVisibility()
        {
            if (cardsTabContent == null || shipsTabContent == null) return;

            if (_moonDockLayoutActive)
            {
                _lastActiveStoreTab = activeStoreTab;
                cardsTabContent.SetActive(activeStoreTab == 0);
                shipsTabContent.SetActive(activeStoreTab == 1);
                if (activeStoreTab == 1)
                    EnsureShipsTabPopulated();
                return;
            }

            bool tabChanged = _lastActiveStoreTab != activeStoreTab;
            _lastActiveStoreTab = activeStoreTab;

            cardsTabContent.SetActive(activeStoreTab == 0);
            shipsTabContent.SetActive(activeStoreTab == 1);

            if (activeStoreTab == 1)
                EnsureShipsTabPopulated();

            if (storeScrollRect != null && storeScrollRect.content != null)
            {
                if (tabChanged)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(storeScrollRect.content);
                    Canvas.ForceUpdateCanvases();
                    RectTransform content = storeScrollRect.content;
                    RectTransform viewport = storeScrollRect.viewport;
                    if (viewport != null && content != null)
                    {
                        float viewportHeight = viewport.rect.height;
                        float contentHeight = activeStoreTab == 0 ? _cardsContentHeight : _shipsContentHeight;
                        float minContentHeight = viewportHeight + 50f;
                        content.sizeDelta = new Vector2(0f, Mathf.Max(contentHeight, minContentHeight));
                    }
                    if (activeStoreTab == 0)
                        storeScrollRect.verticalNormalizedPosition = 1f;
                    else
                        ScrollStoreToCurrentShipTreeNode();
                }
            }
        }

        private void EnsureShipsTabPopulated()
        {
            EnsurePanelExists();
            RefreshShipsTab(scrollToActiveShipNode: false);
        }

        private Button CreateShipSlotButton(Transform parent, ref float y)
        {
            var go = new GameObject("ShipSlot");
            go.transform.SetParent(parent, false);
            var rect = go.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, y);
            rect.sizeDelta = new Vector2(-24f, 36f);
            y -= 40f;
            var img = go.AddComponent<Image>();
            img.color = new Color(0.15f, 0.28f, 0.5f, 0.95f);
            if (buttonSprite != null) { img.sprite = buttonSprite; img.type = Image.Type.Sliced; }
            var btn = go.AddComponent<Button>();
            var textGo = new GameObject("Text");
            textGo.transform.SetParent(go.transform, false);
            var textRect = textGo.AddComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = new Vector2(8f, 4f);
            textRect.offsetMax = new Vector2(-8f, -4f);
            var tmp = textGo.AddComponent<TextMeshProUGUI>();
            tmp.text = "";
            tmp.fontSize = 14;
            tmp.alignment = TextAlignmentOptions.Left;
            tmp.color = Color.white;
            tmp.overflowMode = TextOverflowModes.Truncate;
            tmp.raycastTarget = false;
            if (fontAsset != null) tmp.font = fontAsset;
            go.SetActive(false);
            go.AddComponent<ScrollRectForwarder>();
            return btn;
        }

        private GameObject CreateUpgradeShipRow(Transform parent, ref float y)
        {
            var go = new GameObject("UpgradeShipRow");
            go.transform.SetParent(parent, false);
            var rect = go.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, y);
            rect.sizeDelta = new Vector2(-24f, 36f);
            y -= 40f;
            var img = go.AddComponent<Image>();
            img.color = new Color(0.2f, 0.45f, 0.35f, 0.95f);
            if (buttonSprite != null) { img.sprite = buttonSprite; img.type = Image.Type.Sliced; }
            var btn = go.AddComponent<Button>();
            var textGo = new GameObject("Text");
            textGo.transform.SetParent(go.transform, false);
            var textRect = textGo.AddComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = new Vector2(8f, 4f);
            textRect.offsetMax = new Vector2(-8f, -4f);
            var tmp = textGo.AddComponent<TextMeshProUGUI>();
            tmp.text = "";
            tmp.fontSize = 14;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = Color.white;
            tmp.raycastTarget = false;
            if (fontAsset != null) tmp.font = fontAsset;
            go.SetActive(false);
            go.AddComponent<ScrollRectForwarder>();
            return go;
        }

        private float GetOrbitStationPanelWidth()
        {
            var rt = transform as RectTransform;
            if (rt == null) return Mathf.Max(PanelWidth, SlotPanelWidthConst);
            return Mathf.Max(1f, rt.rect.width);
        }

        /// <summary>Width available for laying out the ship tree (row / ships tab / orbit, widest reliable source).</summary>
        private float GetShipTreeLayoutBasisWidth()
        {
            if (_moonDockLayoutActive && _moonDockShipTreeHorizontal)
            {
                // [TITAN-ORBIT] Prefer the already-laid-out width. ForceUpdateCanvases here
                // used to run from CheckShipTreeLayoutBasisChanged every 0.25s and from
                // tree RebuildIfNeeded — a layout storm on every dock open.
                if (shipUpgradeTree != null)
                {
                    var treeRt = (RectTransform)shipUpgradeTree.transform;
                    if (treeRt.rect.width > 80f)
                        return treeRt.rect.width;
                    LayoutRebuilder.ForceRebuildLayoutImmediate(treeRt);
                    if (treeRt.rect.width > 80f)
                        return treeRt.rect.width;
                }

                if (moonDockCenterShipsHost != null && moonDockCenterShipsHost.gameObject.activeInHierarchy)
                {
                    float w = moonDockCenterShipsHost.rect.width;
                    if (w > 80f)
                        return Mathf.Max(120f, w - 24f);
                    LayoutRebuilder.ForceRebuildLayoutImmediate(moonDockCenterShipsHost);
                    w = moonDockCenterShipsHost.rect.width;
                    if (w > 80f)
                        return Mathf.Max(120f, w - 24f);
                }
            }
            if (shipTreeCenterRow != null && shipTreeCenterRow.rect.width > 8f)
                return shipTreeCenterRow.rect.width;
            if (shipsTabContent != null)
            {
                var srt = shipsTabContent.GetComponent<RectTransform>();
                if (srt != null && srt.rect.width > 8f)
                    return srt.rect.width;
            }
            return Mathf.Max(160f, GetOrbitStationPanelWidth() - 52f);
        }

        /// <summary>Tree canvas width and per-node width from basis ÷ 6 columns + gaps (orbit menu scales → tree reflows).</summary>
        private void ComputeShipTreeGeometry(out float treeCanvasWidth, out float nodeWidth, out float innerLayoutWidth)
        {
            int cols = ShipTreeMaxColumns;
            var rowRt = shipTreeCenterRow != null ? shipTreeCenterRow : null;
            float rowHlgPad = 0f;
            if (rowRt != null)
            {
                var hlg = rowRt.GetComponent<HorizontalLayoutGroup>();
                if (hlg != null)
                    rowHlgPad = hlg.padding.left + hlg.padding.right;
            }
            float basis = GetShipTreeLayoutBasisWidth();
            float usable = Mathf.Max(120f, basis - rowHlgPad);
            nodeWidth = (usable - (cols - 1) * ShipTreeColGap) / cols;
            nodeWidth = Mathf.Max(52f, nodeWidth);
            innerLayoutWidth = cols * nodeWidth + (cols - 1) * ShipTreeColGap;
            treeCanvasWidth = innerLayoutWidth + 2f * ShipTreeCanvasInnerMargin;
        }

        /// <summary>Sets tree canvas width to exactly 6 columns + gaps (+ inner margin); centered in the row, not stretched.</summary>
        private void ApplyShipTreeCanvasWidth()
        {
            if (_moonDockShipTreeHorizontal) return;
            if (shipTreeCanvas == null || shipsTabContent == null) return;
            var parentRt = shipsTabContent.GetComponent<RectTransform>();
            UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(parentRt);
            if (shipTreeCenterRow != null)
                UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(shipTreeCenterRow);
            ComputeShipTreeGeometry(out float treeW, out _, out _);
            float h = shipTreeCanvas.sizeDelta.y;
            shipTreeCanvas.sizeDelta = new Vector2(treeW, h);
            var le = shipTreeCanvas.GetComponent<LayoutElement>();
            if (le != null)
            {
                le.preferredWidth = treeW;
                le.minWidth = treeW;
                le.flexibleWidth = 0f;
            }
            if (shipTreeCenterRow != null)
            {
                shipTreeCenterRow.sizeDelta = new Vector2(0f, Mathf.Max(h, 400f));
                var rowLe = shipTreeCenterRow.GetComponent<LayoutElement>();
                if (rowLe != null) rowLe.preferredHeight = Mathf.Max(h, 400f);
            }
        }

        private void CheckShipTreeLayoutBasisChanged()
        {
            if (shipTreeCanvas == null || shipsTabContent == null) return;
            float b = GetShipTreeLayoutBasisWidth();
            int bucket = Mathf.RoundToInt(b / 32f);
            if (bucket == _cachedShipTreeWidthBucket)
                return;
            _cachedShipTreeWidthBucket = bucket;
            _cachedShipTreeBasisWidth = b;
            if (UpgradeSystem.Instance != null && currentShip != null && currentPlanet != null && CardShopSystem.Instance != null)
                RefreshShipsTab(false);
        }

        /// <summary>Height of the tree canvas only (matches <see cref="BuildShipUpgradeTreeVisualFull"/>).</summary>
        private static float ComputeShipTreeCanvasContentHeight()
        {
            const int maxLevel = 7;
            float margin = 8f;
            return Mathf.Max(160f, margin * 2f + (maxLevel - 1) * ShipTreeLevelSpacing + ShipTreeNodeHeight);
        }

        /// <summary>
        /// Ships tab was created with a fixed ~820px height; the tree is taller — sync LayoutElement + scroll content
        /// so the store ScrollRect can reach the bottom.
        /// </summary>
        private void UpdateShipsTabContentHeight()
        {
            if (shipsTabContent == null) return;
            if (_moonDockShipTreeHorizontal && _moonDockLayoutActive)
            {
                var shipsLayoutElQuick = shipsTabContent.GetComponent<LayoutElement>();
                if (shipsLayoutElQuick != null)
                {
                    shipsLayoutElQuick.flexibleHeight = 1f;
                    shipsLayoutElQuick.minHeight = 280f;
                }
                return;
            }
            var shipsRt = shipsTabContent.GetComponent<RectTransform>();
            LayoutRebuilder.ForceRebuildLayoutImmediate(shipsRt);
            if (shipUpgradeTree != null)
                LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform)shipUpgradeTree.transform);
            else if (shipTreeCenterRow != null)
                LayoutRebuilder.ForceRebuildLayoutImmediate(shipTreeCenterRow);
            if (shipTreeCanvas != null)
                LayoutRebuilder.ForceRebuildLayoutImmediate(shipTreeCanvas);
            Canvas.ForceUpdateCanvases();

            float treeH = 0f;
            if (shipUpgradeTree != null)
                treeH = ((RectTransform)shipUpgradeTree.transform).rect.height;
            if (treeH < 1f && shipTreeCanvas != null)
                treeH = shipTreeCanvas.sizeDelta.y;
            if (treeH < 1f)
                treeH = ComputeShipTreeCanvasContentHeight();

            // Section title + hint + tree block
            const float analyticHeaderAndGap = 88f;
            const float analyticBottomSlack = 40f;
            float analytic = analyticHeaderAndGap + treeH + analyticBottomSlack;

            // Measured: union axis-aligned bounds of each top-level child in ships-tab space (includes connectors under canvas)
            float measured = MeasureShipsTabUnionHeight(shipsRt, shipTreeCanvas);
            if (measured > 0.5f)
                measured += 72f; // padding below last pixel (scrollbar thumb, layout rounding)

            float preferred = Mathf.Max(analytic, measured, 400f);

            var shipsLayoutEl = shipsTabContent.GetComponent<LayoutElement>();
            if (shipsLayoutEl != null)
            {
                shipsLayoutEl.preferredHeight = preferred;
                shipsLayoutEl.minHeight = preferred;
            }
            _shipsContentHeight = preferred;

            if (storeContentRoot == null) return;
            float h = Mathf.Max(_cardsContentHeight, _shipsContentHeight, 600f);
            if (storeScrollRect != null && storeScrollRect.viewport != null)
            {
                float vh = storeScrollRect.viewport.rect.height;
                if (vh > 1f)
                    h = Mathf.Max(h, vh + 50f);
            }
            storeContentRoot.sizeDelta = new Vector2(0f, h);
        }

        /// <summary>
        /// Unions bounds of each direct child of the ships tab, plus the tree canvas again so connector lines
        /// that extend past the row/canvas RectTransform are included.
        /// </summary>
        private static float MeasureShipsTabUnionHeight(RectTransform shipsRt, RectTransform shipTreeCanvas)
        {
            if (shipsRt == null) return 0f;
            bool first = true;
            Bounds combined = default;
            void Encapsulate(RectTransform child)
            {
                if (child == null || !child.gameObject.activeInHierarchy) return;
                Bounds b = RectTransformUtility.CalculateRelativeRectTransformBounds(shipsRt, child);
                if (first)
                {
                    combined = b;
                    first = false;
                }
                else
                    combined.Encapsulate(b);
            }
            for (int i = 0; i < shipsRt.childCount; i++)
                Encapsulate(shipsRt.GetChild(i) as RectTransform);
            Encapsulate(shipTreeCanvas);
            return first ? 0f : combined.size.y;
        }

        /// <summary>Scrolls the store viewport so the current ship's tree node is visible (centers when possible).</summary>
        private void ScrollStoreToCurrentShipTreeNode()
        {
            if (_moonDockLayoutActive && _moonDockShipTreeHorizontal) return;
            if (activeStoreTab != 1 || storeScrollRect == null || storeContentRoot == null || storeScrollRect.viewport == null)
                return;
            if (currentShip == null || shipUpgradeTree == null) return;

            ShipUpgradeTreeNodeUI target = shipUpgradeTree.CurrentShipDisplayNode;
            if (target?.Rect == null)
            {
                int curL = currentShip.ShipLevel;
                int curB = currentShip.BranchIndex;
                for (int i = 0; i < shipUpgradeTree.Nodes.Count; i++)
                {
                    var v = shipUpgradeTree.Nodes[i];
                    if (v != null && !v.IsCurrentShipDisplay && v.Level == curL && v.BranchIndex == curB)
                    {
                        target = v;
                        break;
                    }
                }
            }
            if (target?.Rect == null) return;

            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(storeContentRoot);

            RectTransform viewport = storeScrollRect.viewport;
            RectTransform content = storeContentRoot;
            RectTransform node = target.Rect;

            for (int iter = 0; iter < 6; iter++)
            {
                Bounds b = RectTransformUtility.CalculateRelativeRectTransformBounds(viewport, node);
                Rect vr = viewport.rect;
                float dy = 0f;
                if (b.max.y > vr.yMax) dy = vr.yMax - b.max.y;
                else if (b.min.y < vr.yMin) dy = vr.yMin - b.min.y;
                else break;

                Vector2 ap = content.anchoredPosition;
                ap.y += dy;
                float maxScroll = Mathf.Max(0f, content.rect.height - viewport.rect.height);
                ap.y = Mathf.Clamp(ap.y, -maxScroll, 0f);
                content.anchoredPosition = ap;
            }

            storeScrollRect.velocity = Vector2.zero;
        }

        /// <param name="scrollToActiveShipNode">When true, scrolls the store viewport to the current ship node (e.g. opening the panel on Ships tab). Avoid true on periodic refreshes so manual scrolling is not overridden.</param>
        private void RefreshShipsTab(bool scrollToActiveShipNode = false)
        {
            if (shipUpgradeTree == null)
                return;

            ApplyShipUpgradeTreeContainerLayout();
            if (shipsTabContent != null)
                LayoutRebuilder.ForceRebuildLayoutImmediate(shipsTabContent.GetComponent<RectTransform>());
            if (moonDockCenterShipsHost != null && _moonDockLayoutActive)
                LayoutRebuilder.ForceRebuildLayoutImmediate(moonDockCenterShipsHost);

            if (!IsTreeDataAvailable())
            {
                _shipTreeStructureKey = "";
                shipUpgradeTree.Clear();
                shipUpgradeTree.HideHint();
                UpdateShipsTabContentHeight();
                return;
            }

            string expectedStructureKey = _moonDockShipTreeHorizontal ? MoonDockShipTreeStructureKey : ShipTreeStructureKey;
            // Paint FAMILY BONUSES before node geometry so the tree can subtract the matrix height.
            shipUpgradeTree.ApplyFamilyIdentity(
                ResolveUpgradeTreeFamily(),
                currentShip != null ? currentShip.ShipLevel : 1,
                ResolveStoreFamilyBulletBankIndex());
            shipUpgradeTree.RebuildIfNeeded(_moonDockShipTreeHorizontal, expectedStructureKey);
            _shipTreeStructureKey = expectedStructureKey;

            UpdateShipsTabContentHeight();
            ApplyMoonDockShipTreeRowLayout();
            if (storeContentRoot != null)
                LayoutRebuilder.ForceRebuildLayoutImmediate(storeContentRoot);
            Canvas.ForceUpdateCanvases();
            if (scrollToActiveShipNode)
                ScrollStoreToCurrentShipTreeNode();
        }

        private void ApplyMoonDockShipTreeRowLayout()
        {
            if (shipTreeCenterRow == null) return;
            var hlg = shipTreeCenterRow.GetComponent<HorizontalLayoutGroup>();
            if (hlg == null) return;
            if (_moonDockLayoutActive && _moonDockShipTreeHorizontal)
            {
                shipTreeCenterRow.anchorMin = Vector2.zero;
                shipTreeCenterRow.anchorMax = Vector2.one;
                shipTreeCenterRow.pivot = new Vector2(0.5f, 0.5f);
                shipTreeCenterRow.offsetMin = Vector2.zero;
                shipTreeCenterRow.offsetMax = Vector2.zero;
                shipTreeCenterRow.anchoredPosition = Vector2.zero;
                hlg.childAlignment = TextAnchor.MiddleCenter;
                hlg.padding = new RectOffset(0, 0, 0, 0);
                hlg.childForceExpandWidth = true;
                hlg.childControlWidth = true;
                return;
            }

            // Orbit menu tree should stay centered in the parent panel regardless of aspect ratio.
            shipTreeCenterRow.anchorMin = new Vector2(0f, 0.5f);
            shipTreeCenterRow.anchorMax = new Vector2(1f, 0.5f);
            shipTreeCenterRow.pivot = new Vector2(0.5f, 0.5f);
            shipTreeCenterRow.anchoredPosition = Vector2.zero;
            hlg.childAlignment = TextAnchor.MiddleCenter;
            hlg.padding = new RectOffset(0, 0, 0, 0);
        }

        /// <summary>
        /// Hull title painted on one upgrade-tree card. Regular L1–L6 cards drop a
        /// leading family label ("Astro Eagle Hawk" → "Hawk") because the family
        /// line under the title already says Astro Eagle. L7 MEGA cards keep the
        /// catalog name. Client-only label — does not change the chassis id.
        /// </summary>
        /// <param name="node">Legacy tree row used when the family catalog has no name.</param>
        /// <param name="level">Tree level 1–7. Levels below 7 are regular hulls.</param>
        /// <param name="branchIndex">Branch at that level (0-based).</param>
        private string GetShipDisplayName(ShipUpgradeNode node, int level, int branchIndex)
        {
            // --- Resolve the authored or prefab hull label ---
            string raw = null;
            Planet storePlanet = GetShipUpgradeStorePlanet();
            if (currentShip != null && storePlanet != null && CardShopSystem.Instance != null)
            {
                string treeName = CardShopSystem.Instance.GetUpgradeTreeShipNameForUpgradeSlot(currentShip, storePlanet.PlanetId, level, branchIndex);
                if (!string.IsNullOrEmpty(treeName))
                    raw = treeName.Trim();
            }
            if (string.IsNullOrEmpty(raw) && node != null)
            {
                if (!string.IsNullOrEmpty(node.shipName))
                    raw = node.shipName.Trim();
                else if (node.shipData != null && !string.IsNullOrEmpty(node.shipData.shipName))
                    raw = node.shipData.shipName.Trim();
            }
            if (string.IsNullOrEmpty(raw))
                return "Unassigned";

            string spaced = DisplayNameFormatting.SplitCamelCase(raw);
            // L7 is the MEGA row. Those titles are catalog hulls, not "family + ship".
            if (level >= 7)
                return spaced;

            // Family line under the title already shows "Astro Eagle" — drop that prefix.
            return DisplayNameFormatting.StripLeadingFamilyLabel(
                spaced, GetShipFamilyDisplayName(level, branchIndex));
        }

        private Sprite ResolveShipTreePreviewSprite(int level, int branchIndex)
        {
            Planet storePlanet = GetShipUpgradeStorePlanet();
            if (currentShip == null || storePlanet == null || CardShopSystem.Instance == null) return null;
            TeamManager.Team team = currentShip.ShipTeam;
            return CardShopSystem.Instance.GetMenuPreviewSpriteForUpgradeSlot(
                currentShip, storePlanet.PlanetId, level, branchIndex, team);
        }

        private Sprite ResolveCurrentShipPreviewSprite()
        {
            if (currentShip == null || CardShopSystem.Instance == null) return null;
            return CardShopSystem.Instance.GetMenuPreviewSpriteForChassisId(currentShip.CurrentChassisId, currentShip.ShipTeam);
        }

        private string GetCurrentShipDisplayName()
        {
            if (currentShip != null && CardShopSystem.Instance != null && !string.IsNullOrEmpty(currentShip.CurrentChassisId))
            {
                string treeName = CardShopSystem.Instance.GetUpgradeTreeShipNameForChassisId(currentShip.CurrentChassisId);
                if (!string.IsNullOrEmpty(treeName))
                    return DisplayNameFormatting.SplitCamelCase(treeName.Trim());
                ShipChassisDefinition ch = CardShopSystem.Instance.GetChassisDefinitionByChassisId(currentShip.CurrentChassisId);
                if (ch != null && !string.IsNullOrEmpty(ch.displayName))
                    return DisplayNameFormatting.SplitCamelCase(ch.displayName.Trim());
            }
            if (currentShip != null && currentShip.CurrentShipData != null && !string.IsNullOrEmpty(currentShip.CurrentShipData.shipName))
                return DisplayNameFormatting.SplitCamelCase(currentShip.CurrentShipData.shipName.Trim());
            return "Your Ship";
        }

        private void CreateSectionLabel(Transform parent, string name, string text, ref float y)
        {
            CreateSectionLabelWithRef(parent, name, text, ref y);
        }

        private TextMeshProUGUI CreateSectionLabelWithRef(Transform parent, string name, string text, ref float y)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rect = go.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, y);
            rect.sizeDelta = new Vector2(-24f, 24f);
            y -= 28f;
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.fontSize = 18;
            tmp.fontStyle = FontStyles.Bold;
            tmp.color = new Color(0.7f, 0.85f, 1f, 1f);
            tmp.overflowMode = TextOverflowModes.Overflow;
            tmp.enableWordWrapping = false;
            if (fontAsset != null) tmp.font = fontAsset;
            return tmp;
        }

        private void CreateRowLabel(Transform parent, string text, ref float y)
        {
            var go = new GameObject("Row_" + text);
            go.transform.SetParent(parent, false);
            var rect = go.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, y);
            rect.sizeDelta = new Vector2(-24f, 18f);
            y -= 22f;
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.fontSize = 14;
            tmp.color = new Color(0.85f, 0.9f, 1f, 0.95f);
            tmp.overflowMode = TextOverflowModes.Overflow;
            tmp.enableWordWrapping = false;
            tmp.raycastTarget = false;
            if (fontAsset != null) tmp.font = fontAsset;
        }

        /// <summary>Title + muted subtitle for cards/ships moon-dock sections (stacked from top).</summary>
        private void CreateSectionHeaderPair(Transform parent, string title, string subtitle, ref float y)
        {
            var titleGo = new GameObject("SectionHeaderTitle");
            titleGo.transform.SetParent(parent, false);
            var titleRt = titleGo.AddComponent<RectTransform>();
            titleRt.anchorMin = new Vector2(0f, 1f);
            titleRt.anchorMax = new Vector2(1f, 1f);
            titleRt.pivot = new Vector2(0.5f, 1f);
            titleRt.anchoredPosition = new Vector2(0f, y);
            titleRt.sizeDelta = new Vector2(-24f, 34f);
            var titleTmp = titleGo.AddComponent<TextMeshProUGUI>();
            titleTmp.text = title;
            titleTmp.fontSize = 22f;
            titleTmp.fontStyle = FontStyles.Bold;
            titleTmp.color = new Color(0.94f, 0.96f, 1f, 1f);
            titleTmp.alignment = TextAlignmentOptions.Left;
            titleTmp.raycastTarget = false;
            if (fontAsset != null) titleTmp.font = fontAsset;
            y -= 32f;

            var subGo = new GameObject("SectionHeaderSub");
            subGo.transform.SetParent(parent, false);
            var subRt = subGo.AddComponent<RectTransform>();
            subRt.anchorMin = new Vector2(0f, 1f);
            subRt.anchorMax = new Vector2(1f, 1f);
            subRt.pivot = new Vector2(0.5f, 1f);
            subRt.anchoredPosition = new Vector2(0f, y);
            subRt.sizeDelta = new Vector2(-24f, 44f);
            var subTmp = subGo.AddComponent<TextMeshProUGUI>();
            subTmp.text = subtitle;
            subTmp.fontSize = 13f;
            subTmp.color = new Color(0.78f, 0.86f, 0.96f, 0.98f);
            subTmp.alignment = TextAlignmentOptions.TopLeft;
            subTmp.enableWordWrapping = true;
            subTmp.raycastTarget = false;
            if (fontAsset != null) subTmp.font = fontAsset;
            y -= 46f;
        }

        /// <summary>Creates a roomy slot card: level bubble (top-right), title (top-center), description (bottom-center), bg + highlighted border by slot type; small delete control (top-left).</summary>
        private void CreateSlotBoxForGrid(Transform gridParent, float cellW, float cellH, int index, out GameObject boxRoot, out Image bgImage, out Image borderImage, out TextMeshProUGUI levelText, out TextMeshProUGUI titleText, out TextMeshProUGUI descText, out Button deleteButton)
        {
            boxRoot = new GameObject("SlotBox_" + (index + 1));
            boxRoot.transform.SetParent(gridParent, false);
            var rect = boxRoot.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0f, 0f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.sizeDelta = new Vector2(cellW, cellH);

            bgImage = boxRoot.AddComponent<Image>();
            bgImage.color = new Color(0.18f, 0.22f, 0.32f, 0.95f);
            if (buttonSprite != null) { bgImage.sprite = buttonSprite; bgImage.type = Image.Type.Sliced; }
            bgImage.raycastTarget = false;

            var borderGo = new GameObject("Border");
            borderGo.transform.SetParent(boxRoot.transform, false);
            var borderRect = borderGo.AddComponent<RectTransform>();
            borderRect.anchorMin = Vector2.zero;
            borderRect.anchorMax = Vector2.one;
            borderRect.offsetMin = new Vector2(-2f, -2f);
            borderRect.offsetMax = new Vector2(2f, 2f);
            borderImage = borderGo.AddComponent<Image>();
            borderImage.color = new Color(0.4f, 0.5f, 0.7f, 0.9f);
            borderImage.raycastTarget = false;
            borderImage.enabled = true;

            var levelBubbleGo = new GameObject("LevelBubble");
            levelBubbleGo.transform.SetParent(boxRoot.transform, false);
            var levelBubbleRect = levelBubbleGo.AddComponent<RectTransform>();
            levelBubbleRect.anchorMin = new Vector2(1f, 1f);
            levelBubbleRect.anchorMax = new Vector2(1f, 1f);
            levelBubbleRect.pivot = new Vector2(1f, 1f);
            levelBubbleRect.anchoredPosition = new Vector2(-4f, -4f);
            levelBubbleRect.sizeDelta = new Vector2(22f, 22f);
            var bubbleBg = levelBubbleGo.AddComponent<Image>();
            bubbleBg.color = new Color(0.15f, 0.2f, 0.35f, 0.95f);
            var levelTextGo = new GameObject("LevelText");
            levelTextGo.transform.SetParent(levelBubbleGo.transform, false);
            var levelTextRect = levelTextGo.AddComponent<RectTransform>();
            levelTextRect.anchorMin = Vector2.zero;
            levelTextRect.anchorMax = Vector2.one;
            levelTextRect.offsetMin = Vector2.zero;
            levelTextRect.offsetMax = Vector2.zero;
            levelText = levelTextGo.AddComponent<TextMeshProUGUI>();
            levelText.text = "—";
            levelText.fontSize = 11;
            levelText.alignment = TextAlignmentOptions.Center;
            levelText.color = new Color(0.9f, 0.95f, 1f, 1f);
            if (fontAsset != null) levelText.font = fontAsset;
            levelText.raycastTarget = false;

            var titleGo = new GameObject("Title");
            titleGo.transform.SetParent(boxRoot.transform, false);
            var titleRect = titleGo.AddComponent<RectTransform>();
            titleRect.anchorMin = new Vector2(0f, 1f);
            titleRect.anchorMax = new Vector2(1f, 1f);
            titleRect.pivot = new Vector2(0.5f, 1f);
            titleRect.anchoredPosition = new Vector2(14f, -6f);
            titleRect.sizeDelta = new Vector2(-64f, -24f);
            titleText = titleGo.AddComponent<TextMeshProUGUI>();
            titleText.text = "Empty";
            titleText.fontSize = 12;
            titleText.alignment = TextAlignmentOptions.Top;
            titleText.enableAutoSizing = true;
            titleText.fontSizeMin = 8;
            titleText.fontSizeMax = 13;
            titleText.color = new Color(0.95f, 0.97f, 1f, 0.98f);
            titleText.overflowMode = TextOverflowModes.Ellipsis;
            if (fontAsset != null) titleText.font = fontAsset;

            var descGo = new GameObject("Desc");
            descGo.transform.SetParent(boxRoot.transform, false);
            var descRect = descGo.AddComponent<RectTransform>();
            descRect.anchorMin = new Vector2(0f, 0f);
            descRect.anchorMax = new Vector2(1f, 0.5f);
            descRect.offsetMin = new Vector2(6f, 4f);
            descRect.offsetMax = new Vector2(-6f, 4f);
            descText = descGo.AddComponent<TextMeshProUGUI>();
            descText.text = "";
            descText.fontSize = 9;
            descText.alignment = TextAlignmentOptions.Bottom;
            descText.enableWordWrapping = true;
            descText.enableAutoSizing = true;
            descText.fontSizeMin = 6;
            descText.fontSizeMax = 10;
            descText.color = new Color(0.75f, 0.82f, 0.9f, 0.92f);
            descText.overflowMode = TextOverflowModes.Ellipsis;
            if (fontAsset != null) descText.font = fontAsset;

            var delGo = new GameObject("Delete");
            delGo.transform.SetParent(boxRoot.transform, false);
            var delRt = delGo.AddComponent<RectTransform>();
            delRt.anchorMin = new Vector2(0f, 1f);
            delRt.anchorMax = new Vector2(0f, 1f);
            delRt.pivot = new Vector2(0f, 1f);
            delRt.anchoredPosition = new Vector2(4f, -4f);
            delRt.sizeDelta = new Vector2(22f, 22f);
            var delImg = delGo.AddComponent<Image>();
            delImg.color = new Color(0.42f, 0.18f, 0.2f, 0.96f);
            if (buttonSprite != null) { delImg.sprite = buttonSprite; delImg.type = Image.Type.Sliced; }
            deleteButton = delGo.AddComponent<Button>();
            var delTxtGo = new GameObject("Text");
            delTxtGo.transform.SetParent(delGo.transform, false);
            var delTxtRect = delTxtGo.AddComponent<RectTransform>();
            delTxtRect.anchorMin = Vector2.zero;
            delTxtRect.anchorMax = Vector2.one;
            delTxtRect.offsetMin = Vector2.zero;
            delTxtRect.offsetMax = Vector2.zero;
            var delTmp = delTxtGo.AddComponent<TextMeshProUGUI>();
            delTmp.text = "×";
            delTmp.fontSize = 16;
            delTmp.alignment = TextAlignmentOptions.Center;
            delTmp.color = new Color(1f, 0.92f, 0.92f, 1f);
            if (fontAsset != null) delTmp.font = fontAsset;
            delTmp.raycastTarget = false;
            deleteButton.gameObject.SetActive(false);
        }

        private void SetEquipmentSlotLayoutMode(bool richLayout)
        {
            if (equipmentGridRoot == null)
                return;

            if (_equipmentSlotRichLayoutActive == richLayout
                && equipmentBoxes != null
                && equipmentBoxes[0] != null
                && _equipmentSlotCardLayoutVersionBuilt == EquipmentSlotCardLayoutVersion)
                return;

            _equipmentSlotRichLayoutActive = richLayout;
            _equipmentSlotCardLayoutVersionBuilt = EquipmentSlotCardLayoutVersion;
            _sidebarEquipmentSlotUi = richLayout ? new SidebarEquipmentSlotUi[MaxSlotRows] : null;

            for (int i = 0; i < MaxSlotRows; i++)
            {
                if (equipmentBoxes != null && equipmentBoxes[i] != null)
                    Destroy(equipmentBoxes[i]);
                if (equipmentBoxes != null)
                    equipmentBoxes[i] = null;
            }

            equipmentBoxes = new GameObject[MaxSlotRows];
            equipmentBgImages = new Image[MaxSlotRows];
            equipmentBorderImages = new Image[MaxSlotRows];
            equipmentChargeTexts = new TextMeshProUGUI[MaxSlotRows];
            equipmentTitleTexts = new TextMeshProUGUI[MaxSlotRows];
            equipmentDescTexts = new TextMeshProUGUI[MaxSlotRows];
            equipmentDeleteButtons = new Button[MaxSlotRows];
            equipmentBonusAdButtons = new Button[MaxSlotRows];

            for (int i = 0; i < MaxSlotRows; i++)
            {
                int idx = i;
                if (richLayout)
                {
                    CreateSidebarEquipmentSlotCard(
                        equipmentGridRoot.transform,
                        i,
                        out equipmentBoxes[i],
                        out equipmentBgImages[i],
                        out equipmentTitleTexts[i],
                        out equipmentDescTexts[i],
                        out equipmentDeleteButtons[i],
                        out _sidebarEquipmentSlotUi[i]);
                }
                else
                {
                    CreateSlotBoxForGrid(
                        equipmentGridRoot.transform,
                        SlotCardWidth,
                        SlotCardHeight,
                        i,
                        out equipmentBoxes[i],
                        out equipmentBgImages[i],
                        out equipmentBorderImages[i],
                        out equipmentChargeTexts[i],
                        out equipmentTitleTexts[i],
                        out equipmentDescTexts[i],
                        out equipmentDeleteButtons[i]);
                }

                if (equipmentDeleteButtons[i] != null)
                    equipmentDeleteButtons[i].onClick.AddListener(() => RemoveEquippedGearImmediately(idx));
                if (equipmentBoxes[i] != null)
                    equipmentBonusAdButtons[i] = CreateEquipmentBonusAdButton(equipmentBoxes[i].transform);
            }
        }

        /// <summary>
        /// Builds one compact Equipment card for the left Orbit Menu purchased list.
        /// Layout: accent → title → icon → colorful power bar → subline → delete.
        /// Ability text is intentionally omitted — the right-hand store cards already show line-by-line stats.
        /// </summary>
        /// <param name="gridParent">Equipment grid under the sidebar Equipment host.</param>
        /// <param name="index">Zero-based equipment slot index (used for delete).</param>
        /// <param name="boxRoot">Card root GameObject.</param>
        /// <param name="bgImage">Card background image.</param>
        /// <param name="titleText">Item name (or "Empty").</param>
        /// <param name="descText">Unused on compact cards — kept for array wiring compatibility (hidden).</param>
        /// <param name="deleteButton">Top-left ×. One click sells that gear row back for half its purchase price.</param>
        /// <param name="slotUi">Runtime refs for refresh.</param>
        private void CreateSidebarEquipmentSlotCard(
            Transform gridParent,
            int index,
            out GameObject boxRoot,
            out Image bgImage,
            out TextMeshProUGUI titleText,
            out TextMeshProUGUI descText,
            out Button deleteButton,
            out SidebarEquipmentSlotUi slotUi)
        {
            // --- Card shell ---
            // [TITAN-ORBIT] Preferred height starts at the empty-slot size; RefreshSidebarEquipmentSlotRich
            // grows it when the row is filled.
            slotUi = new SidebarEquipmentSlotUi();
            float trackWidth = Mathf.Max(40f, SidebarSlotCardWidth - 22f);

            boxRoot = new GameObject("EquipmentSlot_" + (index + 1));
            boxRoot.transform.SetParent(gridParent, false);
            slotUi.cardLayout = boxRoot.AddComponent<LayoutElement>();
            slotUi.cardLayout.flexibleWidth = 0f;
            slotUi.cardLayout.flexibleHeight = 0f;
            slotUi.cardLayout.preferredWidth = SidebarSlotCardWidth;
            slotUi.cardLayout.minWidth = SidebarSlotCardWidth;
            slotUi.cardLayout.preferredHeight = SidebarEquipmentSlotCardHeightEmpty;
            slotUi.cardLayout.minHeight = SidebarEquipmentSlotCardHeightEmpty;

            bgImage = boxRoot.AddComponent<Image>();
            bgImage.color = MoonDockEquipmentCardBg;
            bgImage.raycastTarget = false;
            var cardOutline = boxRoot.AddComponent<Outline>();
            cardOutline.effectColor = MoonDockStoreCardFrameColor;
            cardOutline.effectDistance = new Vector2(1f, 1f);
            slotUi.outline = cardOutline;

            var cardVlg = boxRoot.AddComponent<VerticalLayoutGroup>();
            // [TITAN-ORBIT] Extra top pad + spacing after the 3px accent so empty-slot
            // titles sit below the rail instead of drawing through it.
            cardVlg.spacing = 4f;
            cardVlg.padding = new RectOffset(4, 4, 6, 4);
            cardVlg.childAlignment = TextAnchor.UpperCenter;
            cardVlg.childControlWidth = true;
            cardVlg.childControlHeight = true;
            cardVlg.childForceExpandWidth = true;
            cardVlg.childForceExpandHeight = false;

            // --- Category accent stripe ---
            var accentGo = new GameObject("Accent");
            accentGo.transform.SetParent(boxRoot.transform, false);
            var accentLe = accentGo.AddComponent<LayoutElement>();
            accentLe.preferredHeight = 3f;
            accentLe.minHeight = 3f;
            slotUi.accentImage = accentGo.AddComponent<Image>();
            slotUi.accentImage.color = SidebarEquipmentEmptyAccent;
            slotUi.accentImage.raycastTarget = false;

            // --- Header: icon left, title + type/level right ---
            slotUi.headerRow = new GameObject("Header");
            slotUi.headerRow.transform.SetParent(boxRoot.transform, false);
            var headerLe = slotUi.headerRow.AddComponent<LayoutElement>();
            headerLe.flexibleHeight = 0f;
            headerLe.minHeight = SidebarEquipmentHeaderHeight;
            headerLe.preferredHeight = SidebarEquipmentHeaderHeight;
            var headerHlg = slotUi.headerRow.AddComponent<HorizontalLayoutGroup>();
            headerHlg.spacing = 8f;
            headerHlg.padding = new RectOffset(2, 2, 4, 2);
            headerHlg.childAlignment = TextAnchor.MiddleLeft;
            headerHlg.childControlWidth = true;
            headerHlg.childControlHeight = true;
            headerHlg.childForceExpandWidth = false;
            headerHlg.childForceExpandHeight = true;

            slotUi.iconRoot = new GameObject("Icon");
            slotUi.iconRoot.transform.SetParent(slotUi.headerRow.transform, false);
            var iconLe = slotUi.iconRoot.AddComponent<LayoutElement>();
            iconLe.flexibleWidth = 0f;
            iconLe.flexibleHeight = 0f;
            iconLe.minWidth = SidebarEquipmentIconMinHeight;
            iconLe.preferredWidth = SidebarEquipmentIconHeight;
            iconLe.minHeight = SidebarEquipmentIconMinHeight;
            iconLe.preferredHeight = SidebarEquipmentIconHeight;
            slotUi.iconImage = slotUi.iconRoot.AddComponent<Image>();
            slotUi.iconImage.color = new Color(1f, 1f, 1f, 0f);
            slotUi.iconImage.preserveAspect = true;
            slotUi.iconImage.raycastTarget = false;

            var glyphGo = new GameObject("Glyph");
            glyphGo.transform.SetParent(slotUi.iconRoot.transform, false);
            var glyphRt = glyphGo.AddComponent<RectTransform>();
            glyphRt.anchorMin = Vector2.zero;
            glyphRt.anchorMax = Vector2.one;
            glyphRt.offsetMin = Vector2.zero;
            glyphRt.offsetMax = Vector2.zero;
            slotUi.iconGlyph = glyphGo.AddComponent<TextMeshProUGUI>();
            slotUi.iconGlyph.fontSize = 26f;
            slotUi.iconGlyph.alignment = TextAlignmentOptions.Center;
            slotUi.iconGlyph.color = new Color(1f, 1f, 1f, 0.95f);
            slotUi.iconGlyph.raycastTarget = false;
            if (fontAsset != null) slotUi.iconGlyph.font = fontAsset;

            var textCol = new GameObject("Text");
            textCol.transform.SetParent(slotUi.headerRow.transform, false);
            var textColLe = textCol.AddComponent<LayoutElement>();
            textColLe.flexibleWidth = 1f;
            textColLe.minWidth = 80f;
            var textVlg = textCol.AddComponent<VerticalLayoutGroup>();
            textVlg.spacing = 1f;
            textVlg.padding = new RectOffset(0, 0, 0, 0);
            textVlg.childAlignment = TextAnchor.MiddleLeft;
            textVlg.childControlWidth = true;
            textVlg.childControlHeight = true;
            textVlg.childForceExpandWidth = true;
            textVlg.childForceExpandHeight = false;

            var titleGo = new GameObject("Title");
            titleGo.transform.SetParent(textCol.transform, false);
            var titleLe = titleGo.AddComponent<LayoutElement>();
            titleLe.preferredHeight = 16f;
            titleLe.minHeight = 14f;
            titleText = titleGo.AddComponent<TextMeshProUGUI>();
            titleText.text = "Empty";
            titleText.fontSize = 12f;
            titleText.fontStyle = FontStyles.Bold;
            // [UNITY] TMP Left is top-left — MidlineLeft keeps glyphs off the accent rail.
            titleText.alignment = TextAlignmentOptions.MidlineLeft;
            titleText.color = Color.white;
            titleText.overflowMode = TextOverflowModes.Ellipsis;
            titleText.raycastTarget = false;
            if (fontAsset != null) titleText.font = fontAsset;

            var sublineGo = new GameObject("Meta");
            sublineGo.transform.SetParent(textCol.transform, false);
            var sublineLe = sublineGo.AddComponent<LayoutElement>();
            sublineLe.preferredHeight = 24f;
            sublineLe.minHeight = 18f;
            slotUi.sublineText = sublineGo.AddComponent<TextMeshProUGUI>();
            slotUi.sublineText.fontSize = 10f;
            slotUi.sublineText.fontStyle = FontStyles.Normal;
            slotUi.sublineText.alignment = TextAlignmentOptions.MidlineLeft;
            slotUi.sublineText.color = new Color(0.82f, 0.88f, 0.96f, 0.92f);
            slotUi.sublineText.enableWordWrapping = true;
            slotUi.sublineText.overflowMode = TextOverflowModes.Ellipsis;
            slotUi.sublineText.maxVisibleLines = 2;
            slotUi.sublineText.raycastTarget = false;
            if (fontAsset != null) slotUi.sublineText.font = fontAsset;

            // --- Power-bar-only footer (no duplicated ability lines, no dark track plate) ---
            // [TITAN-ORBIT] Earlier builds wrapped the bar in a near-black StatsFooter + PowerBarTrack;
            // that read as a useless black strip above the coloured segments — keep the bar bare.
            slotUi.statsFooter = new GameObject("StatsFooter");
            slotUi.statsFooter.transform.SetParent(boxRoot.transform, false);
            var statsFooterLe = slotUi.statsFooter.AddComponent<LayoutElement>();
            statsFooterLe.flexibleHeight = 0f;
            statsFooterLe.minHeight = SidebarEquipmentStatsFooterHeight;
            statsFooterLe.preferredHeight = SidebarEquipmentStatsFooterHeight;
            var statsFooterVlg = slotUi.statsFooter.AddComponent<VerticalLayoutGroup>();
            statsFooterVlg.spacing = 0f;
            statsFooterVlg.padding = new RectOffset(0, 0, 0, 0);
            statsFooterVlg.childAlignment = TextAnchor.MiddleCenter;
            statsFooterVlg.childControlWidth = true;
            statsFooterVlg.childControlHeight = true;
            statsFooterVlg.childForceExpandWidth = true;
            statsFooterVlg.childForceExpandHeight = false;

            // Hidden desc stub keeps equipmentDescTexts[] non-null for legacy refresh branches.
            var descriptionGo = new GameObject("Description");
            descriptionGo.transform.SetParent(slotUi.statsFooter.transform, false);
            descriptionGo.SetActive(false);
            descText = descriptionGo.AddComponent<TextMeshProUGUI>();
            descText.gameObject.SetActive(false);

            slotUi.powerBar = ShipUpgradeTreePowerBarUI.Create(
                slotUi.statsFooter.transform,
                MoonDockEquipmentPowerBarHeight,
                MoonDockEquipmentPowerBarPairGap,
                trackWidth);

            // --- Sell × (layout-ignored overlay). Click sells the row back for half price. ---
            var delGo = new GameObject("Delete");
            delGo.transform.SetParent(boxRoot.transform, false);
            var delRt = delGo.AddComponent<RectTransform>();
            delRt.anchorMin = new Vector2(0f, 1f);
            delRt.anchorMax = new Vector2(0f, 1f);
            delRt.pivot = new Vector2(0f, 1f);
            delRt.anchoredPosition = new Vector2(3f, -6f);
            delRt.sizeDelta = new Vector2(18f, 18f);
            delGo.AddComponent<LayoutElement>().ignoreLayout = true;
            var delImg = delGo.AddComponent<Image>();
            delImg.color = new Color(0.42f, 0.18f, 0.2f, 0.96f);
            if (buttonSprite != null) { delImg.sprite = buttonSprite; delImg.type = Image.Type.Sliced; }
            deleteButton = delGo.AddComponent<Button>();
            var delTxtGo = new GameObject("Text");
            delTxtGo.transform.SetParent(delGo.transform, false);
            var delTxtRect = delTxtGo.AddComponent<RectTransform>();
            delTxtRect.anchorMin = Vector2.zero;
            delTxtRect.anchorMax = Vector2.one;
            delTxtRect.offsetMin = Vector2.zero;
            delTxtRect.offsetMax = Vector2.zero;
            var delTmp = delTxtGo.AddComponent<TextMeshProUGUI>();
            delTmp.text = "×";
            delTmp.fontSize = 14;
            delTmp.alignment = TextAlignmentOptions.Center;
            delTmp.color = new Color(1f, 0.92f, 0.92f, 1f);
            if (fontAsset != null) delTmp.font = fontAsset;
            delTmp.raycastTarget = false;
            deleteButton.gameObject.SetActive(false);
        }

        private void SetUpgradeCardSlotLayoutMode(bool richLayout)
        {
            if (slotGridRoot == null)
                return;

            if (_upgradeCardSlotRichLayoutActive == richLayout && slotBoxes != null && slotBoxes[0] != null)
                return;

            _upgradeCardSlotRichLayoutActive = richLayout;
            _sidebarUpgradeCardSlotUi = richLayout ? new SidebarUpgradeCardSlotUi[MaxSlotRows] : null;

            for (int i = 0; i < MaxSlotRows; i++)
            {
                if (slotBoxes != null && slotBoxes[i] != null)
                    Destroy(slotBoxes[i]);
                if (slotBoxes != null)
                    slotBoxes[i] = null;
            }

            slotBoxes = new GameObject[MaxSlotRows];
            slotBgImages = new Image[MaxSlotRows];
            slotBorderImages = new Image[MaxSlotRows];
            slotLevelTexts = new TextMeshProUGUI[MaxSlotRows];
            slotTitleTexts = new TextMeshProUGUI[MaxSlotRows];
            slotDescTexts = new TextMeshProUGUI[MaxSlotRows];
            slotDeleteButtons = new Button[MaxSlotRows];

            for (int i = 0; i < MaxSlotRows; i++)
            {
                int idx = i;
                if (richLayout)
                {
                    CreateSidebarUpgradeCardSlotCard(
                        slotGridRoot.transform,
                        i,
                        out slotBoxes[i],
                        out slotBgImages[i],
                        out slotTitleTexts[i],
                        out slotDescTexts[i],
                        out slotDeleteButtons[i],
                        out _sidebarUpgradeCardSlotUi[i]);
                }
                else
                {
                    CreateSlotBoxForGrid(
                        slotGridRoot.transform,
                        SlotCardWidth,
                        SlotCardHeight,
                        i,
                        out slotBoxes[i],
                        out slotBgImages[i],
                        out slotBorderImages[i],
                        out slotLevelTexts[i],
                        out slotTitleTexts[i],
                        out slotDescTexts[i],
                        out slotDeleteButtons[i]);
                }

                if (slotDeleteButtons[i] != null)
                    slotDeleteButtons[i].onClick.AddListener(() => ShowCardRemoveConfirm(idx));
            }
        }

        /// <summary>
        /// Builds one compact Upgrade Card slot for the left Orbit Menu purchased list.
        /// Layout: accent → title → icon → equipped subline. Full descriptions stay on store spin offers.
        /// </summary>
        private void CreateSidebarUpgradeCardSlotCard(
            Transform gridParent,
            int index,
            out GameObject boxRoot,
            out Image bgImage,
            out TextMeshProUGUI titleText,
            out TextMeshProUGUI descText,
            out Button deleteButton,
            out SidebarUpgradeCardSlotUi slotUi)
        {
            // --- Card shell ---
            slotUi = new SidebarUpgradeCardSlotUi();

            boxRoot = new GameObject("UpgradeCardSlot_" + (index + 1));
            boxRoot.transform.SetParent(gridParent, false);
            slotUi.cardLayout = boxRoot.AddComponent<LayoutElement>();
            slotUi.cardLayout.flexibleWidth = 0f;
            slotUi.cardLayout.flexibleHeight = 0f;
            slotUi.cardLayout.preferredWidth = SidebarSlotCardWidth;
            slotUi.cardLayout.minWidth = SidebarSlotCardWidth;
            slotUi.cardLayout.preferredHeight = SidebarUpgradeCardSlotHeightEmpty;
            slotUi.cardLayout.minHeight = SidebarUpgradeCardSlotHeightEmpty;

            bgImage = boxRoot.AddComponent<Image>();
            bgImage.color = MoonDockEquipmentCardBg;
            bgImage.raycastTarget = false;
            var cardOutline = boxRoot.AddComponent<Outline>();
            cardOutline.effectColor = MoonDockStoreCardFrameColor;
            cardOutline.effectDistance = new Vector2(1f, 1f);

            var cardVlg = boxRoot.AddComponent<VerticalLayoutGroup>();
            cardVlg.spacing = 2f;
            cardVlg.padding = new RectOffset(4, 4, 3, 3);
            cardVlg.childAlignment = TextAnchor.UpperCenter;
            cardVlg.childControlWidth = true;
            cardVlg.childControlHeight = true;
            cardVlg.childForceExpandWidth = true;
            cardVlg.childForceExpandHeight = false;

            // --- Slot-type accent ---
            var accentGo = new GameObject("Accent");
            accentGo.transform.SetParent(boxRoot.transform, false);
            var accentLe = accentGo.AddComponent<LayoutElement>();
            accentLe.preferredHeight = 3f;
            accentLe.minHeight = 3f;
            slotUi.accentImage = accentGo.AddComponent<Image>();
            slotUi.accentImage.color = SidebarUpgradeCardEmptyAccent;
            slotUi.accentImage.raycastTarget = false;

            // --- Title ---
            var titleGo = new GameObject("Title");
            titleGo.transform.SetParent(boxRoot.transform, false);
            var titleLe = titleGo.AddComponent<LayoutElement>();
            titleLe.preferredHeight = 13f;
            titleLe.minHeight = 12f;
            titleText = titleGo.AddComponent<TextMeshProUGUI>();
            titleText.text = "Empty";
            titleText.fontSize = 10f;
            titleText.fontStyle = FontStyles.Bold;
            titleText.alignment = TextAlignmentOptions.Center;
            titleText.color = Color.white;
            titleText.overflowMode = TextOverflowModes.Ellipsis;
            titleText.raycastTarget = false;
            if (fontAsset != null) titleText.font = fontAsset;

            // --- Icon / glyph ---
            slotUi.iconRoot = new GameObject("Icon");
            slotUi.iconRoot.transform.SetParent(boxRoot.transform, false);
            var iconLe = slotUi.iconRoot.AddComponent<LayoutElement>();
            iconLe.flexibleHeight = 0f;
            iconLe.minHeight = SidebarUpgradeCardIconMinHeight;
            iconLe.preferredHeight = SidebarUpgradeCardIconHeight;
            slotUi.iconImage = slotUi.iconRoot.AddComponent<Image>();
            slotUi.iconImage.color = new Color(1f, 1f, 1f, 0f);
            slotUi.iconImage.preserveAspect = true;
            slotUi.iconImage.raycastTarget = false;

            var glyphGo = new GameObject("Glyph");
            glyphGo.transform.SetParent(slotUi.iconRoot.transform, false);
            var glyphRt = glyphGo.AddComponent<RectTransform>();
            glyphRt.anchorMin = Vector2.zero;
            glyphRt.anchorMax = Vector2.one;
            glyphRt.offsetMin = Vector2.zero;
            glyphRt.offsetMax = Vector2.zero;
            slotUi.iconGlyph = glyphGo.AddComponent<TextMeshProUGUI>();
            slotUi.iconGlyph.fontSize = 20f;
            slotUi.iconGlyph.alignment = TextAlignmentOptions.Center;
            slotUi.iconGlyph.color = new Color(1f, 1f, 1f, 0.95f);
            slotUi.iconGlyph.raycastTarget = false;
            if (fontAsset != null) slotUi.iconGlyph.font = fontAsset;

            // Hidden desc stub keeps slotDescTexts[] non-null for legacy refresh branches.
            var descriptionGo = new GameObject("Description");
            descriptionGo.transform.SetParent(boxRoot.transform, false);
            descriptionGo.SetActive(false);
            var descriptionLe = descriptionGo.AddComponent<LayoutElement>();
            descriptionLe.ignoreLayout = true;
            descText = descriptionGo.AddComponent<TextMeshProUGUI>();

            // --- Equipped · Lv · rarity ---
            var sublineGo = new GameObject("Subline");
            sublineGo.transform.SetParent(boxRoot.transform, false);
            var sublineLe = sublineGo.AddComponent<LayoutElement>();
            sublineLe.preferredHeight = 10f;
            sublineLe.minHeight = 9f;
            slotUi.sublineText = sublineGo.AddComponent<TextMeshProUGUI>();
            slotUi.sublineText.fontSize = 8f;
            slotUi.sublineText.fontStyle = FontStyles.Bold;
            slotUi.sublineText.alignment = TextAlignmentOptions.Center;
            slotUi.sublineText.color = new Color(1f, 1f, 1f, 0.82f);
            slotUi.sublineText.overflowMode = TextOverflowModes.Ellipsis;
            slotUi.sublineText.raycastTarget = false;
            if (fontAsset != null) slotUi.sublineText.font = fontAsset;

            // --- Delete × ---
            var delGo = new GameObject("Delete");
            delGo.transform.SetParent(boxRoot.transform, false);
            var delRt = delGo.AddComponent<RectTransform>();
            delRt.anchorMin = new Vector2(0f, 1f);
            delRt.anchorMax = new Vector2(0f, 1f);
            delRt.pivot = new Vector2(0f, 1f);
            delRt.anchoredPosition = new Vector2(3f, -6f);
            delRt.sizeDelta = new Vector2(18f, 18f);
            delGo.AddComponent<LayoutElement>().ignoreLayout = true;
            var delImg = delGo.AddComponent<Image>();
            delImg.color = new Color(0.42f, 0.18f, 0.2f, 0.96f);
            if (buttonSprite != null) { delImg.sprite = buttonSprite; delImg.type = Image.Type.Sliced; }
            deleteButton = delGo.AddComponent<Button>();
            var delTxtGo = new GameObject("Text");
            delTxtGo.transform.SetParent(delGo.transform, false);
            var delTxtRect = delTxtGo.AddComponent<RectTransform>();
            delTxtRect.anchorMin = Vector2.zero;
            delTxtRect.anchorMax = Vector2.one;
            delTxtRect.offsetMin = Vector2.zero;
            delTxtRect.offsetMax = Vector2.zero;
            var delTmp = delTxtGo.AddComponent<TextMeshProUGUI>();
            delTmp.text = "×";
            delTmp.fontSize = 14;
            delTmp.alignment = TextAlignmentOptions.Center;
            delTmp.color = new Color(1f, 0.92f, 0.92f, 1f);
            if (fontAsset != null) delTmp.font = fontAsset;
            delTmp.raycastTarget = false;
            deleteButton.gameObject.SetActive(false);
        }

        private void CreateSlotBox(Transform parent, int index, ref float y, out GameObject boxRoot, out Image iconImage, out TextMeshProUGUI levelText)
        {
            boxRoot = new GameObject("SlotBox_" + (index + 1));
            boxRoot.transform.SetParent(parent, false);
            var rect = boxRoot.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, y);
            rect.sizeDelta = new Vector2(-24f, SlotCardHeight);
            y -= SlotCardHeight + SlotCellSpacing;

            var bg = boxRoot.AddComponent<Image>();
            bg.color = new Color(0.12f, 0.18f, 0.28f, 0.95f);
            if (buttonSprite != null) { bg.sprite = buttonSprite; bg.type = Image.Type.Sliced; }

            var iconGo = new GameObject("Icon");
            iconGo.transform.SetParent(boxRoot.transform, false);
            var iconRect = iconGo.AddComponent<RectTransform>();
            iconRect.anchorMin = new Vector2(0f, 0f);
            iconRect.anchorMax = new Vector2(0f, 0f);
            iconRect.pivot = new Vector2(0f, 0f);
            iconRect.anchoredPosition = new Vector2(6f, 6f);
            iconRect.sizeDelta = new Vector2(SlotCardHeight - 24f, SlotCardHeight - 22f);
            iconImage = iconGo.AddComponent<Image>();
            iconImage.color = new Color(1f, 1f, 1f, 0.9f);
            iconImage.preserveAspect = true;
            iconImage.raycastTarget = false;

            var levelGo = new GameObject("Level");
            levelGo.transform.SetParent(boxRoot.transform, false);
            var levelRect = levelGo.AddComponent<RectTransform>();
            levelRect.anchorMin = new Vector2(1f, 0f);
            levelRect.anchorMax = new Vector2(1f, 0f);
            levelRect.pivot = new Vector2(1f, 0f);
            levelRect.anchoredPosition = new Vector2(-4f, 4f);
            levelRect.sizeDelta = new Vector2(32f, 16f);
            levelText = levelGo.AddComponent<TextMeshProUGUI>();
            levelText.text = "—";
            levelText.fontSize = 11;
            levelText.alignment = TextAlignmentOptions.BottomRight;
            levelText.color = new Color(0.85f, 0.9f, 1f, 0.95f);
            if (fontAsset != null) levelText.font = fontAsset;
        }

        private TextMeshProUGUI CreateTMP(Transform parent, string name, string text, int fontSize, ref float y)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rect = go.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, y);
            rect.sizeDelta = new Vector2(-24f, 22f);
            y -= 26f;
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.fontSize = fontSize;
            tmp.color = Color.white;
            if (fontAsset != null) tmp.font = fontAsset;
            return tmp;
        }

        private static Color GetSlotTypeColor(SlotType slotType)
        {
            switch (slotType)
            {
                case SlotType.Weapon: return new Color(0.32f, 0.14f, 0.12f, 0.95f);
                case SlotType.Ship:   return new Color(0.12f, 0.2f, 0.32f, 0.95f);
                case SlotType.Cargo:  return new Color(0.12f, 0.28f, 0.18f, 0.95f);
                default:              return new Color(0.18f, 0.2f, 0.26f, 0.95f);
            }
        }

        private static Color GetSlotTypeBorderColor(SlotType slotType)
        {
            switch (slotType)
            {
                case SlotType.Weapon: return new Color(0.6f, 0.35f, 0.3f, 0.95f);
                case SlotType.Ship:   return new Color(0.35f, 0.5f, 0.75f, 0.95f);
                case SlotType.Cargo:  return new Color(0.35f, 0.6f, 0.45f, 0.95f);
                default:              return new Color(0.45f, 0.5f, 0.6f, 0.95f);
            }
        }

        private static string GetSlotTypeIconChar(SlotType slotType)
        {
            switch (slotType)
            {
                case SlotType.Weapon: return "⚔";
                case SlotType.Ship:   return "◆";
                case SlotType.Cargo:  return "●";
                default:              return "?";
            }
        }

        private static Color GetCardRarityFrameColor(int rarity)
        {
            if (rarity <= 1) return new Color(0.55f, 0.65f, 0.78f, 1f);
            if (rarity == 2) return new Color(0.3f, 0.9f, 0.55f, 1f);
            if (rarity == 3) return new Color(0.35f, 0.7f, 1f, 1f);
            if (rarity == 4) return new Color(0.85f, 0.45f, 1f, 1f);
            return new Color(1f, 0.85f, 0.28f, 1f);
        }

        private static void ApplySpaceCardOutline(TextMeshProUGUI tmp, float width = 0.2f)
        {
            if (tmp == null || tmp.font == null)
                return;
            tmp.outlineWidth = width;
            tmp.outlineColor = new Color(0.02f, 0.05f, 0.12f, 0.92f);
        }

        private static string GetCardRarityLabel(int rarity)
        {
            if (rarity <= 1) return "Common";
            if (rarity == 2) return "Uncommon";
            if (rarity == 3) return "Rare";
            if (rarity == 4) return "Epic";
            return "Legendary";
        }

        private static string GetCardSlotTypeLabel(SlotType slotType)
        {
            switch (slotType)
            {
                case SlotType.Weapon: return "Weapon";
                case SlotType.Ship: return "Hull";
                case SlotType.Cargo: return "Cargo";
                default: return "Module";
            }
        }

        /// <summary>Shared moon-dock item tile used by equipment store cards and upgrade spin offers.</summary>
        private void CreateMoonDockItemTile(
            Transform parent,
            string tileName,
            Color tileColor,
            Color accentColor,
            string actionLabel,
            out GameObject root,
            out Image accentImage,
            out Image bgImage,
            out Image iconImage,
            out TextMeshProUGUI iconGlyphText,
            out TextMeshProUGUI titleText,
            out TextMeshProUGUI sublineText,
            out Button actionButton,
            out Image actionButtonImage)
        {
            root = new GameObject(tileName);
            root.transform.SetParent(parent, false);
            var cardLe = root.AddComponent<LayoutElement>();
            cardLe.flexibleWidth = 0f;
            cardLe.minWidth = MoonDockStoreTileMinWidth;
            cardLe.preferredWidth = MoonDockStoreTileMinWidth;
            cardLe.preferredHeight = MoonDockStoreCardHeight;
            cardLe.minHeight = MoonDockStoreCardHeight;
            cardLe.flexibleHeight = 0f;

            bgImage = root.AddComponent<Image>();
            bgImage.color = tileColor;
            bgImage.raycastTarget = false;
            var cardOutline = root.AddComponent<Outline>();
            cardOutline.effectColor = MoonDockStoreCardFrameColor;
            cardOutline.effectDistance = new Vector2(1f, 1f);

            var innerShadeGo = new GameObject("InnerShade");
            innerShadeGo.transform.SetParent(root.transform, false);
            var innerShadeRt = innerShadeGo.AddComponent<RectTransform>();
            innerShadeRt.anchorMin = Vector2.zero;
            innerShadeRt.anchorMax = Vector2.one;
            innerShadeRt.offsetMin = new Vector2(3f, 3f);
            innerShadeRt.offsetMax = new Vector2(-3f, -3f);
            var innerShadeImg = innerShadeGo.AddComponent<Image>();
            innerShadeImg.color = MoonDockStoreCardInnerShade;
            innerShadeImg.raycastTarget = false;
            innerShadeGo.AddComponent<LayoutElement>().ignoreLayout = true;

            var cardVlg = root.AddComponent<VerticalLayoutGroup>();
            cardVlg.spacing = 2f;
            cardVlg.padding = new RectOffset(4, 4, 5, 4);
            cardVlg.childAlignment = TextAnchor.UpperCenter;
            cardVlg.childControlWidth = true;
            cardVlg.childControlHeight = true;
            cardVlg.childForceExpandWidth = true;
            cardVlg.childForceExpandHeight = false;

            var accentGo = new GameObject("Accent");
            accentGo.transform.SetParent(root.transform, false);
            var accentLe = accentGo.AddComponent<LayoutElement>();
            accentLe.preferredHeight = 3f;
            accentLe.minHeight = 3f;
            accentImage = accentGo.AddComponent<Image>();
            accentImage.color = accentColor;
            accentImage.raycastTarget = false;

            var titleGo = new GameObject("Title");
            titleGo.transform.SetParent(root.transform, false);
            var titleLe = titleGo.AddComponent<LayoutElement>();
            titleLe.preferredHeight = 22f;
            titleLe.minHeight = 18f;
            titleText = titleGo.AddComponent<TextMeshProUGUI>();
            titleText.fontSize = 11f;
            titleText.fontStyle = FontStyles.Bold;
            titleText.alignment = TextAlignmentOptions.Center;
            titleText.color = Color.white;
            titleText.enableWordWrapping = true;
            titleText.overflowMode = TextOverflowModes.Ellipsis;
            titleText.raycastTarget = false;
            if (fontAsset != null) titleText.font = fontAsset;

            var iconGo = new GameObject("Icon");
            iconGo.transform.SetParent(root.transform, false);
            var iconLe = iconGo.AddComponent<LayoutElement>();
            iconLe.flexibleHeight = 0f;
            iconLe.minHeight = 28f;
            iconLe.preferredHeight = 36f;
            iconImage = iconGo.AddComponent<Image>();
            iconImage.color = new Color(1f, 1f, 1f, 0f);
            iconImage.preserveAspect = true;
            iconImage.raycastTarget = false;

            var glyphGo = new GameObject("Glyph");
            glyphGo.transform.SetParent(iconGo.transform, false);
            var glyphRt = glyphGo.AddComponent<RectTransform>();
            glyphRt.anchorMin = Vector2.zero;
            glyphRt.anchorMax = Vector2.one;
            glyphRt.offsetMin = Vector2.zero;
            glyphRt.offsetMax = Vector2.zero;
            iconGlyphText = glyphGo.AddComponent<TextMeshProUGUI>();
            iconGlyphText.fontSize = 26f;
            iconGlyphText.alignment = TextAlignmentOptions.Center;
            iconGlyphText.color = new Color(1f, 1f, 1f, 0.95f);
            iconGlyphText.raycastTarget = false;
            if (fontAsset != null) iconGlyphText.font = fontAsset;

            var sublineGo = new GameObject("Subline");
            sublineGo.transform.SetParent(root.transform, false);
            var sublineLe = sublineGo.AddComponent<LayoutElement>();
            sublineLe.preferredHeight = 14f;
            sublineLe.minHeight = 12f;
            sublineText = sublineGo.AddComponent<TextMeshProUGUI>();
            sublineText.fontSize = 10f;
            sublineText.fontStyle = FontStyles.Bold;
            sublineText.alignment = TextAlignmentOptions.Center;
            sublineText.color = new Color(1f, 1f, 1f, 0.88f);
            sublineText.overflowMode = TextOverflowModes.Ellipsis;
            sublineText.raycastTarget = false;
            if (fontAsset != null) sublineText.font = fontAsset;

            var actionGo = new GameObject("Action");
            actionGo.transform.SetParent(root.transform, false);
            var actionLe = actionGo.AddComponent<LayoutElement>();
            actionLe.preferredHeight = 24f;
            actionLe.minHeight = 22f;
            actionButtonImage = actionGo.AddComponent<Image>();
            actionButtonImage.color = MoonDockItemTileButtonIdle;
            if (buttonSprite != null)
            {
                actionButtonImage.sprite = buttonSprite;
                actionButtonImage.type = Image.Type.Sliced;
            }
            actionButton = actionGo.AddComponent<Button>();
            actionButton.targetGraphic = actionButtonImage;
            var actionLabelGo = new GameObject("Label");
            actionLabelGo.transform.SetParent(actionGo.transform, false);
            var actionLabelRt = actionLabelGo.AddComponent<RectTransform>();
            actionLabelRt.anchorMin = Vector2.zero;
            actionLabelRt.anchorMax = Vector2.one;
            actionLabelRt.offsetMin = new Vector2(2f, 1f);
            actionLabelRt.offsetMax = new Vector2(-2f, -1f);
            var actionLabelTmp = actionLabelGo.AddComponent<TextMeshProUGUI>();
            actionLabelTmp.text = actionLabel;
            actionLabelTmp.fontSize = 11f;
            actionLabelTmp.fontStyle = FontStyles.Bold;
            actionLabelTmp.alignment = TextAlignmentOptions.Center;
            actionLabelTmp.color = Color.white;
            actionLabelTmp.raycastTarget = false;
            if (fontAsset != null) actionLabelTmp.font = fontAsset;
        }

        private static Color GetSlotTypeAccentColor(SlotType slotType)
        {
            switch (slotType)
            {
                case SlotType.Weapon: return new Color(0.92f, 0.38f, 0.28f, 1f);
                case SlotType.Ship: return OrbitDockSidebarPanelUI.UpgradeCardsAccent;
                case SlotType.Cargo: return new Color(0.34f, 0.82f, 0.52f, 1f);
                default: return OrbitDockSidebarPanelUI.UpgradeCardsAccent;
            }
        }

        /// <summary>Upgrade spin-offer tile with icon, description, and choose action.</summary>
        private void CreateUpgradeSpinOfferCard(
            Transform parent,
            int index,
            out GameObject root,
            out Image accentImage,
            out Image bgImage,
            out Image iconImage,
            out TextMeshProUGUI titleText,
            out TextMeshProUGUI levelText,
            out TextMeshProUGUI metaLabel,
            out TextMeshProUGUI descText,
            out Button takeButton)
        {
            root = new GameObject("SpinOffer_" + (index + 1));
            root.transform.SetParent(parent, false);
            var cardLe = root.AddComponent<LayoutElement>();
            cardLe.flexibleWidth = 0f;
            cardLe.flexibleHeight = 0f;
            cardLe.minWidth = MoonDockUpgradeSpinCardMinWidth;
            cardLe.preferredWidth = MoonDockUpgradeSpinCardMinWidth;
            cardLe.preferredHeight = MoonDockUpgradeSpinCardHeight;
            cardLe.minHeight = MoonDockUpgradeSpinCardHeight;

            bgImage = root.AddComponent<Image>();
            bgImage.color = MoonDockEquipmentCardBg;
            bgImage.raycastTarget = false;
            var cardOutline = root.AddComponent<Outline>();
            cardOutline.effectColor = MoonDockStoreCardFrameColor;
            cardOutline.effectDistance = new Vector2(1f, 1f);

            var cardVlg = root.AddComponent<VerticalLayoutGroup>();
            cardVlg.spacing = 3f;
            cardVlg.padding = new RectOffset(4, 4, 5, 4);
            cardVlg.childAlignment = TextAnchor.UpperCenter;
            cardVlg.childControlWidth = true;
            cardVlg.childControlHeight = true;
            cardVlg.childForceExpandWidth = true;
            cardVlg.childForceExpandHeight = false;

            var accentGo = new GameObject("Accent");
            accentGo.transform.SetParent(root.transform, false);
            var accentLe = accentGo.AddComponent<LayoutElement>();
            accentLe.preferredHeight = 4f;
            accentLe.minHeight = 4f;
            accentImage = accentGo.AddComponent<Image>();
            accentImage.color = OrbitDockSidebarPanelUI.UpgradeCardsAccent;
            accentImage.raycastTarget = false;

            var titleGo = new GameObject("Title");
            titleGo.transform.SetParent(root.transform, false);
            var titleLe = titleGo.AddComponent<LayoutElement>();
            titleLe.preferredHeight = 14f;
            titleLe.minHeight = 12f;
            titleText = titleGo.AddComponent<TextMeshProUGUI>();
            titleText.text = $"Offer {index + 1}";
            titleText.fontSize = 10f;
            titleText.fontStyle = FontStyles.Bold;
            titleText.alignment = TextAlignmentOptions.Center;
            titleText.color = Color.white;
            titleText.overflowMode = TextOverflowModes.Ellipsis;
            titleText.raycastTarget = false;
            if (fontAsset != null) titleText.font = fontAsset;

            var iconGo = new GameObject("Icon");
            iconGo.transform.SetParent(root.transform, false);
            var iconLe = iconGo.AddComponent<LayoutElement>();
            iconLe.flexibleHeight = 0f;
            iconLe.minHeight = 36f;
            iconLe.preferredHeight = MoonDockUpgradeSpinIconHeight;
            iconImage = iconGo.AddComponent<Image>();
            iconImage.color = new Color(1f, 1f, 1f, 0f);
            iconImage.preserveAspect = true;
            iconImage.raycastTarget = false;

            var glyphGo = new GameObject("Glyph");
            glyphGo.transform.SetParent(iconGo.transform, false);
            var glyphRt = glyphGo.AddComponent<RectTransform>();
            glyphRt.anchorMin = Vector2.zero;
            glyphRt.anchorMax = Vector2.one;
            glyphRt.offsetMin = Vector2.zero;
            glyphRt.offsetMax = Vector2.zero;
            var iconGlyphText = glyphGo.AddComponent<TextMeshProUGUI>();
            iconGlyphText.text = "?";
            iconGlyphText.fontSize = 30f;
            iconGlyphText.alignment = TextAlignmentOptions.Center;
            iconGlyphText.color = new Color(1f, 1f, 1f, 0.95f);
            iconGlyphText.raycastTarget = false;
            if (fontAsset != null) iconGlyphText.font = fontAsset;

            var descFooterGo = new GameObject("DescFooter");
            descFooterGo.transform.SetParent(root.transform, false);
            var descFooterLe = descFooterGo.AddComponent<LayoutElement>();
            descFooterLe.flexibleHeight = 0f;
            descFooterLe.minHeight = MoonDockUpgradeSpinDescHeight;
            descFooterLe.preferredHeight = MoonDockUpgradeSpinDescHeight;
            var descFooterBg = descFooterGo.AddComponent<Image>();
            descFooterBg.color = MoonDockEquipmentStatsFooterBg;
            descFooterBg.raycastTarget = false;
            var descFooterVlg = descFooterGo.AddComponent<VerticalLayoutGroup>();
            descFooterVlg.padding = new RectOffset(4, 4, 4, 4);
            descFooterVlg.childAlignment = TextAnchor.UpperCenter;
            descFooterVlg.childControlWidth = true;
            descFooterVlg.childControlHeight = true;
            descFooterVlg.childForceExpandWidth = true;
            descFooterVlg.childForceExpandHeight = true;

            var descriptionGo = new GameObject("Description");
            descriptionGo.transform.SetParent(descFooterGo.transform, false);
            var descriptionLe = descriptionGo.AddComponent<LayoutElement>();
            descriptionLe.flexibleHeight = 1f;
            descriptionLe.minHeight = MoonDockUpgradeSpinDescHeight - 8f;
            descText = descriptionGo.AddComponent<TextMeshProUGUI>();
            descText.text = "Spin to reveal card abilities.";
            descText.fontSize = MoonDockUpgradeSpinDescFontSize;
            descText.alignment = TextAlignmentOptions.Top;
            descText.color = new Color(0.92f, 0.95f, 1f, 0.92f);
            descText.enableWordWrapping = true;
            descText.overflowMode = TextOverflowModes.Ellipsis;
            descText.maxVisibleLines = 4;
            descText.raycastTarget = false;
            if (fontAsset != null) descText.font = fontAsset;

            var sublineGo = new GameObject("Subline");
            sublineGo.transform.SetParent(root.transform, false);
            var sublineLe = sublineGo.AddComponent<LayoutElement>();
            sublineLe.preferredHeight = 11f;
            sublineLe.minHeight = 10f;
            metaLabel = sublineGo.AddComponent<TextMeshProUGUI>();
            metaLabel.text = "Spin to reveal";
            metaLabel.fontSize = 8.5f;
            metaLabel.fontStyle = FontStyles.Bold;
            metaLabel.alignment = TextAlignmentOptions.Center;
            metaLabel.color = new Color(1f, 1f, 1f, 0.82f);
            metaLabel.overflowMode = TextOverflowModes.Ellipsis;
            metaLabel.raycastTarget = false;
            if (fontAsset != null) metaLabel.font = fontAsset;

            var actionGo = new GameObject("Action");
            actionGo.transform.SetParent(root.transform, false);
            var actionLe = actionGo.AddComponent<LayoutElement>();
            actionLe.preferredHeight = 22f;
            actionLe.minHeight = 20f;
            var actionButtonImage = actionGo.AddComponent<Image>();
            actionButtonImage.color = MoonDockItemTileButtonIdle;
            if (buttonSprite != null)
            {
                actionButtonImage.sprite = buttonSprite;
                actionButtonImage.type = Image.Type.Sliced;
            }
            takeButton = actionGo.AddComponent<Button>();
            takeButton.targetGraphic = actionButtonImage;
            var actionLabelGo = new GameObject("Label");
            actionLabelGo.transform.SetParent(actionGo.transform, false);
            var actionLabelRt = actionLabelGo.AddComponent<RectTransform>();
            actionLabelRt.anchorMin = Vector2.zero;
            actionLabelRt.anchorMax = Vector2.one;
            actionLabelRt.offsetMin = new Vector2(2f, 1f);
            actionLabelRt.offsetMax = new Vector2(-2f, -1f);
            var actionLabelTmp = actionLabelGo.AddComponent<TextMeshProUGUI>();
            actionLabelTmp.text = "Choose";
            actionLabelTmp.fontSize = 10f;
            actionLabelTmp.fontStyle = FontStyles.Bold;
            actionLabelTmp.alignment = TextAlignmentOptions.Center;
            actionLabelTmp.color = Color.white;
            actionLabelTmp.raycastTarget = false;
            if (fontAsset != null) actionLabelTmp.font = fontAsset;

            var levelHidden = new GameObject("LevelUnused");
            levelHidden.transform.SetParent(root.transform, false);
            levelHidden.SetActive(false);
            levelText = levelHidden.AddComponent<TextMeshProUGUI>();
        }

        private static void CreateMoonDockSectionHeader(
            Transform parent,
            string title,
            string subtitle,
            Color accent,
            float topPadding = 0f,
            float subtitleHeight = -1f)
        {
            bool hasSubtitle = !string.IsNullOrEmpty(subtitle);
            float subH = hasSubtitle
                ? (subtitleHeight > 0f ? subtitleHeight : MoonDockSectionHeaderSubtitleHeight)
                : 0f;
            float textH = MoonDockSectionHeaderTitleHeight
                + (hasSubtitle ? MoonDockSectionHeaderTextSpacing + subH : 0f);
            float blockH = topPadding + textH;

            var blockGo = new GameObject("SectionHeader_" + title.Replace(" ", ""));
            blockGo.transform.SetParent(parent, false);
            var blockLe = blockGo.AddComponent<LayoutElement>();
            blockLe.preferredHeight = blockH;
            blockLe.minHeight = blockH;
            blockLe.flexibleHeight = 0f;

            var row = blockGo.AddComponent<HorizontalLayoutGroup>();
            row.spacing = 10f;
            row.padding = new RectOffset(0, 0, Mathf.RoundToInt(topPadding), 0);
            row.childAlignment = TextAnchor.UpperLeft;
            row.childControlWidth = true;
            row.childControlHeight = true;
            row.childForceExpandWidth = false;
            row.childForceExpandHeight = false;

            var accentGo = new GameObject("Accent");
            accentGo.transform.SetParent(blockGo.transform, false);
            var accentLe = accentGo.AddComponent<LayoutElement>();
            accentLe.preferredWidth = 4f;
            accentLe.minWidth = 4f;
            // The bar is only as tall as the title and its one-line description.
            accentLe.preferredHeight = textH;
            accentLe.minHeight = textH;
            accentLe.flexibleHeight = 0f;
            var accentImg = accentGo.AddComponent<Image>();
            accentImg.color = accent;
            accentImg.raycastTarget = false;

            var textColGo = new GameObject("TextCol");
            textColGo.transform.SetParent(blockGo.transform, false);
            var textColLe = textColGo.AddComponent<LayoutElement>();
            textColLe.flexibleWidth = 1f;
            textColLe.preferredHeight = textH;
            textColLe.minHeight = textH;
            textColLe.flexibleHeight = 0f;
            var textVlg = textColGo.AddComponent<VerticalLayoutGroup>();
            textVlg.spacing = MoonDockSectionHeaderTextSpacing;
            textVlg.childAlignment = TextAnchor.UpperLeft;
            textVlg.childControlWidth = true;
            textVlg.childControlHeight = true;
            textVlg.childForceExpandWidth = true;
            textVlg.childForceExpandHeight = false;

            var titleGo = new GameObject("Title");
            titleGo.transform.SetParent(textColGo.transform, false);
            var titleLe = titleGo.AddComponent<LayoutElement>();
            titleLe.preferredHeight = MoonDockSectionHeaderTitleHeight;
            titleLe.minHeight = MoonDockSectionHeaderTitleHeight;
            titleLe.flexibleHeight = 0f;
            var titleTmp = titleGo.AddComponent<TextMeshProUGUI>();
            titleTmp.text = title;
            titleTmp.fontSize = 20f;
            titleTmp.fontStyle = FontStyles.Bold;
            titleTmp.alignment = TextAlignmentOptions.Left;
            titleTmp.color = new Color(0.94f, 0.96f, 1f, 1f);
            titleTmp.raycastTarget = false;

            if (hasSubtitle)
            {
                var subGo = new GameObject("Subtitle");
                subGo.transform.SetParent(textColGo.transform, false);
                var subLe = subGo.AddComponent<LayoutElement>();
                subLe.preferredHeight = subH;
                subLe.minHeight = subH;
                subLe.flexibleHeight = 0f;
                var subTmp = subGo.AddComponent<TextMeshProUGUI>();
                subTmp.text = subtitle;
                subTmp.fontSize = 12f;
                subTmp.lineSpacing = -4f;
                subTmp.alignment = TextAlignmentOptions.TopLeft;
                subTmp.color = new Color(0.72f, 0.8f, 0.94f, 0.95f);
                subTmp.enableWordWrapping = true;
                subTmp.overflowMode = TextOverflowModes.Ellipsis;
                subTmp.maxVisibleLines = subH > 36f ? 4 : 2;
                subTmp.raycastTarget = false;
            }
        }

        private static void ApplyMoonDockSectionHeaderMetrics(Transform headerRoot)
        {
            if (headerRoot == null)
                return;

            var blockLe = headerRoot.GetComponent<LayoutElement>();
            if (blockLe != null)
            {
                blockLe.preferredHeight = MoonDockSectionHeaderHeight;
                blockLe.minHeight = MoonDockSectionHeaderHeight;
                blockLe.flexibleHeight = 0f;
            }

            var row = headerRoot.GetComponent<HorizontalLayoutGroup>();
            if (row != null)
                row.childForceExpandHeight = false;

            var accent = headerRoot.Find("Accent");
            if (accent != null)
            {
                var accentLe = accent.GetComponent<LayoutElement>();
                if (accentLe != null)
                {
                    accentLe.preferredHeight = MoonDockSectionHeaderHeight;
                    accentLe.minHeight = MoonDockSectionHeaderHeight;
                    accentLe.flexibleHeight = 0f;
                }
            }

            var textCol = headerRoot.Find("TextCol");
            if (textCol == null)
                return;

            var textColLe = textCol.GetComponent<LayoutElement>();
            if (textColLe != null)
            {
                textColLe.preferredHeight = MoonDockSectionHeaderTitleHeight + MoonDockSectionHeaderTextSpacing + MoonDockSectionHeaderSubtitleHeight;
                textColLe.minHeight = textColLe.preferredHeight;
                textColLe.flexibleHeight = 0f;
            }

            var title = textCol.Find("Title");
            if (title != null)
            {
                var titleLe = title.GetComponent<LayoutElement>();
                if (titleLe != null)
                {
                    titleLe.preferredHeight = MoonDockSectionHeaderTitleHeight;
                    titleLe.minHeight = MoonDockSectionHeaderTitleHeight;
                    titleLe.flexibleHeight = 0f;
                }
            }

            var subtitle = textCol.Find("Subtitle");
            if (subtitle != null)
            {
                var subLe = subtitle.GetComponent<LayoutElement>();
                if (subLe != null)
                {
                    subLe.preferredHeight = MoonDockSectionHeaderSubtitleHeight;
                    subLe.minHeight = MoonDockSectionHeaderSubtitleHeight;
                    subLe.flexibleHeight = 0f;
                }

                var subTmp = subtitle.GetComponent<TextMeshProUGUI>();
                if (subTmp != null)
                {
                    subTmp.lineSpacing = -4f;
                    subTmp.alignment = TextAlignmentOptions.TopLeft;
                    subTmp.enableWordWrapping = true;
                    subTmp.overflowMode = TextOverflowModes.Ellipsis;
                    subTmp.maxVisibleLines = 2;
                }
            }
        }

        private Button CreateActionButton(Transform parent, string label, ref float y, float width = 360f)
        {
            var go = new GameObject("Button");
            go.transform.SetParent(parent, false);
            var rect = go.AddComponent<RectTransform>();
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, y);
            rect.sizeDelta = new Vector2(-24f, 32f);
            y -= 36f;
            var img = go.AddComponent<Image>();
            img.color = new Color(0.15f, 0.28f, 0.5f, 0.95f);
            if (buttonSprite != null) { img.sprite = buttonSprite; img.type = Image.Type.Sliced; }
            var btn = go.AddComponent<Button>();
            var textGo = new GameObject("Text");
            textGo.transform.SetParent(go.transform, false);
            var textRect = textGo.AddComponent<RectTransform>();
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = new Vector2(8f, 4f);
            textRect.offsetMax = new Vector2(-8f, -4f);
            var tmp = textGo.AddComponent<TextMeshProUGUI>();
            tmp.text = label;
            tmp.fontSize = 14;
            tmp.alignment = TextAlignmentOptions.Left;
            tmp.color = Color.white;
            tmp.raycastTarget = false;
            if (fontAsset != null) tmp.font = fontAsset;
            return btn;
        }

        private static TextMeshProUGUI GetTileIconGlyph(GameObject tileRoot)
        {
            if (tileRoot == null) return null;
            Transform glyph = tileRoot.transform.Find("Icon/Glyph");
            return glyph != null ? glyph.GetComponent<TextMeshProUGUI>() : null;
        }

        private static void SetTileIconGlyphVisible(GameObject tileRoot, bool visible, string glyphText = "")
        {
            TextMeshProUGUI glyph = GetTileIconGlyph(tileRoot);
            if (glyph == null) return;
            glyph.gameObject.SetActive(visible);
            if (visible && !string.IsNullOrEmpty(glyphText))
                glyph.text = glyphText;
        }

        private void RefreshStoreLabels()
        {
            // --- Bank label + sidebar ---
            // Prefer metronome optimistic Bank while depositing so GEM DEPOSITS stays in phase
            // with Ship cargo drops and SFX (not the 0.35s / 1s poll clocks).
            if (MoonOrbitClientState.TryGetOptimisticDepositBank(out float optBank))
            {
                // Manual ticks and AI moon beats both live here. The RPC cache can
                // still be ahead when the beat was missed — paint whichever is higher.
                contributedGems = Mathf.Max(optBank, lastReceivedGems);
            }
            else
            {
                // Server is source of truth when not mid-deposit metronome.
                // (Show() was zeroing contributedGems while pendingGemsRequest blocked syncing.)
                contributedGems = lastReceivedGems;
            }

            if (gemsText != null)
            {
                gemsText.text = $"Your contributed gems: {contributedGems:F0}";
                gemsText.gameObject.SetActive(!_moonDockLayoutActive);
            }
            // Ships / Cards tabs do not need the GEAR purchase grid rebuilt every 0.35s.
            RefreshSidebar(includeStore: _moonDockCenterView == MoonDockCenterView.Gear);

            if (cardRoots == null || cardButtons == null || currentShip == null || currentPlanet == null)
            {
                // Card grid is not built yet. The ship tree still has to see a
                // planet level-up, or the next hulls stay gray until the menu reopens.
                if (currentShip != null && currentPlanet != null
                    && (!_moonDockLayoutActive || _moonDockCenterView == MoonDockCenterView.Ships))
                    RefreshShipTreeVisualStateOnly();
                return;
            }

            // Card tier and the ship tree both gate on the docked planet's level.
            // Copy the ghost level before either read so a level-up in this poll
            // unlocks the next hulls instead of leaving them on "Planet Lv N+".
            SyncDockedPlanetLevelsFromEcs();

            // Ships and GEAR do not show spin-offer tiles. Writing those labels
            // on the 0.35s poll rebuilt text meshes for a hidden panel.
            if (_moonDockLayoutActive && _moonDockCenterView != MoonDockCenterView.Cards)
            {
                if (_moonDockCenterView == MoonDockCenterView.Ships)
                    RefreshShipTreeVisualStateOnly();
                return;
            }

            if (CardShopSystem.Instance == null)
            {
                for (int i = 0; i < cardRoots.Length; i++)
                {
                    if (cardRoots[i] != null) cardRoots[i].SetActive(false);
                }
                if (cardSpinButton != null) cardSpinButton.gameObject.SetActive(false);
                if (!_moonDockLayoutActive || _moonDockCenterView == MoonDockCenterView.Ships)
                    RefreshShipTreeVisualStateOnly();
                return;
            }
            int homeLevel = currentHomePlanet != null ? currentHomePlanet.HomePlanetLevel : 1;
            bool isHomeStore = currentPlanet is HomePlanet;
            bool hasEmptySlot = currentShip.HasEmptySlot;
            int shipLevel = currentShip.ShipLevel;
            // [TITAN-ORBIT] Card tier is min(ship, this moon's planet), not home.
            // A level-6 ship on a level-3 moon only spins level-3 cards.
            int storePlanetLevel = GetStorePurchasePlanetLevel();
            int spinTier = CardShopSystem.GetSpinCardTier(shipLevel, storePlanetLevel);
            float spinCost = CardShopSystem.Instance.GetCardSpinCost(spinTier);
            int poolCount = CardShopSystem.Instance.GetCardPoolCountForSpin(currentShip, spinTier, homeLevel, isHomeStore, currentPlanet.PlanetId, currentShip.ShipTeam);
            // [TITAN-ORBIT] GameManager.DebugFreeCards — Inspector toggle on NceGameRoot.
            // Same convenience as the free ship-tree: skip the gem check, keep slot / pool gates.
            bool debugFreeCards = GameManager.IsDebugFreeCardsActive;

            if (cardSpinButton != null)
            {
                cardSpinButton.gameObject.SetActive(true);
                cardSpinButton.interactable = poolCount > 0 && (debugFreeCards || contributedGems >= spinCost) && hasEmptySlot;
                if (cardSpinButtonImage != null)
                {
                    cardSpinButtonImage.color = cardSpinButton.interactable
                        ? OrbitDockSidebarPanelUI.UpgradeCardsAccent
                        : MoonDockSpinButtonDisabled;
                }
            }
            if (cardSpinButtonLabel != null)
                cardSpinButtonLabel.text = !hasEmptySlot
                    ? "No loadout slot"
                    : debugFreeCards
                        ? "Spin — Free"
                        : $"Spin — {spinCost:F0} g";

            for (int i = 0; i < cardRoots.Length; i++)
            {
                string offerId = CardShopSystem.Instance.GetClientSpinOfferCardId(i);
                CardData card = !string.IsNullOrEmpty(offerId) ? CardShopSystem.Instance.GetCardByIdForShip(currentShip, offerId) : null;
                cardEntries[i] = card;
                if (cardRoots[i] != null)
                    cardRoots[i].SetActive(true);

                if (card == null)
                {
                    if (cardTitleTexts[i] != null)
                    {
                        cardTitleTexts[i].fontSize = 10f;
                        cardTitleTexts[i].color = new Color(0.75f, 0.82f, 0.95f, 0.9f);
                        cardTitleTexts[i].text = $"Offer {i + 1}";
                    }
                    if (cardDescTexts != null && i < cardDescTexts.Length && cardDescTexts[i] != null)
                        cardDescTexts[i].text = "Spin to reveal card abilities.";
                    if (cardRarityLabels != null && i < cardRarityLabels.Length && cardRarityLabels[i] != null)
                    {
                        cardRarityLabels[i].fontSize = 8.5f;
                        cardRarityLabels[i].text = "Awaiting spin";
                    }
                    if (cardRarityFrameImages != null && i < cardRarityFrameImages.Length && cardRarityFrameImages[i] != null)
                        cardRarityFrameImages[i].color = OrbitDockSidebarPanelUI.UpgradeCardsAccent;
                    if (cardIconImages != null && i < cardIconImages.Length && cardIconImages[i] != null)
                    {
                        cardIconImages[i].sprite = null;
                        cardIconImages[i].color = new Color(1f, 1f, 1f, 0f);
                    }
                    SetTileIconGlyphVisible(cardRoots[i], true, "?");
                    if (cardBgImages != null && i < cardBgImages.Length && cardBgImages[i] != null)
                        cardBgImages[i].color = MoonDockEquipmentCardBg;
                    if (cardButtons[i] != null)
                    {
                        cardButtons[i].interactable = false;
                        var takeImgEmpty = cardButtons[i].GetComponent<Image>();
                        if (takeImgEmpty != null)
                            takeImgEmpty.color = MoonDockItemTileButtonDisabled;
                        var tl = cardButtons[i].GetComponentInChildren<TextMeshProUGUI>();
                        if (tl != null)
                        {
                            tl.text = "Choose";
                            tl.color = new Color(0.85f, 0.88f, 0.92f, 0.85f);
                        }
                    }
                    continue;
                }

                if (cardTitleTexts[i] != null)
                {
                    cardTitleTexts[i].fontSize = 10f;
                    cardTitleTexts[i].color = Color.white;
                    cardTitleTexts[i].text = card.GetDisplayNameOrDefault();
                }
                int rar = Mathf.Clamp((int)card.rarity, 1, 5);
                int cl = Mathf.Max(1, card.cardLevel);
                if (cardRarityFrameImages != null && i < cardRarityFrameImages.Length && cardRarityFrameImages[i] != null)
                    cardRarityFrameImages[i].color = GetSlotTypeAccentColor(card.slotType);
                if (cardBgImages != null && i < cardBgImages.Length && cardBgImages[i] != null)
                    cardBgImages[i].color = MoonDockEquipmentCardBg;
                if (cardDescTexts != null && i < cardDescTexts.Length && cardDescTexts[i] != null)
                {
                    cardDescTexts[i].text = !string.IsNullOrEmpty(card.description)
                        ? card.description
                        : "No description.";
                }
                if (cardIconImages != null && i < cardIconImages.Length && cardIconImages[i] != null)
                {
                    if (card.icon != null)
                    {
                        cardIconImages[i].sprite = card.icon;
                        cardIconImages[i].color = Color.white;
                        cardIconImages[i].preserveAspect = true;
                        SetTileIconGlyphVisible(cardRoots[i], false);
                    }
                    else
                    {
                        cardIconImages[i].sprite = null;
                        cardIconImages[i].color = new Color(1f, 1f, 1f, 0f);
                        SetTileIconGlyphVisible(cardRoots[i], true, GetCardSlotTypeLabel(card.slotType).Substring(0, 1));
                    }
                }
                if (cardRarityLabels != null && i < cardRarityLabels.Length && cardRarityLabels[i] != null)
                {
                    cardRarityLabels[i].fontSize = 8.5f;
                    cardRarityLabels[i].text = $"Lv {cl} · {GetCardSlotTypeLabel(card.slotType)} · {GetCardRarityLabel(rar)}";
                    cardRarityLabels[i].color = new Color(1f, 1f, 1f, 0.88f);
                }
                int cardLvl = Mathf.Max(1, card.cardLevel);
                bool levelOk = cardLvl <= StoreItemData.GetStorePurchaseLevel(shipLevel, storePlanetLevel);
                if (cardButtons[i] != null)
                {
                    bool canChoose = hasEmptySlot && levelOk && !string.IsNullOrEmpty(offerId);
                    cardButtons[i].interactable = canChoose;
                    var takeImgFilled = cardButtons[i].GetComponent<Image>();
                    if (takeImgFilled != null)
                        takeImgFilled.color = canChoose
                            ? OrbitDockSidebarPanelUI.UpgradeCardsAccent
                            : MoonDockItemTileButtonDisabled;
                    var takeLabel = cardButtons[i].GetComponentInChildren<TextMeshProUGUI>();
                    if (takeLabel != null)
                    {
                        takeLabel.color = Color.white;
                        if (!hasEmptySlot) takeLabel.text = "No loadout slot";
                        else if (!levelOk) takeLabel.text = $"Need Lv.{cardLvl}";
                        else takeLabel.text = "Choose";
                    }
                }
            }

            if (!_moonDockLayoutActive || _moonDockCenterView == MoonDockCenterView.Ships)
                RefreshShipTreeVisualStateOnly();
        }

        /// <summary>
        /// Paints the left dock: Bank / ship cargo, auto-deposit, current-ship card, family rail.
        /// <paramref name="includeStore"/> rebuilds the GEAR purchase grid — only do that
        /// when the Gear tab is visible. Ships-open used to rebuild the store three times.
        /// </summary>
        /// <param name="includeStore">True to refresh / rebuild moon-dock equipment store tiles.</param>
        private void RefreshSidebar(bool includeStore = true)
        {
            if (!_moonDockLayoutActive || orbitDockSidebar == null)
                return;

            // --- Bank (GEM DEPOSITS) ---
            // [TITAN-ORBIT] A player deposit ticks from ShipDepositFeedback beats so the
            // number stays with the sound. AI deposits use those same beats, and a ledger
            // jump bigger than one beat is copied in so the total does not wait for a reopen.
            float bankBalance = contributedGems;
            bool depositingSynced = MoonOrbitClientState.WantDepositGems
                || MoonOrbitClientState.TryGetOptimisticDepositBank(out _);
            float inFlightChunk = ReadInFlightDepositChunk();

            if (EcsGameBridge.TryGetContributedGems(OrbitStationEcsContext.HomePlanetId, out float liveBank))
            {
                MoonOrbitClientState.RememberContributedGems(liveBank);

                if (depositingSynced)
                {
                    MoonOrbitClientState.EnsureOptimisticDepositBankSeed(contributedGems);
                    // One in-flight beat stays on the metronome. A larger jump is the
                    // AI deposit (or a reopen) that used to stay invisible until the
                    // player left the menu and came back.
                    MoonOrbitClientState.ApplyAuthoritativeBankBaseline(liveBank, inFlightChunk);
                    if (MoonOrbitClientState.TryGetOptimisticDepositBank(out float optBank))
                    {
                        bankBalance = optBank;
                        contributedGems = optBank;
                    }
                    else
                    {
                        bankBalance = contributedGems;
                    }
                }
                else
                {
                    bankBalance = liveBank;
                    if (Mathf.Abs(liveBank - lastReceivedGems) > 0.01f)
                        OnContributedGemsReceived(liveBank);
                }
            }
            else if (depositingSynced)
            {
                MoonOrbitClientState.EnsureOptimisticDepositBankSeed(contributedGems);
                // Dedicated client: the ledger arrives as the contributed-gems reply,
                // already stored in lastReceivedGems. Raise a stale metronome total to it.
                MoonOrbitClientState.ApplyAuthoritativeBankBaseline(lastReceivedGems, inFlightChunk);
                if (MoonOrbitClientState.TryGetOptimisticDepositBank(out float optBank))
                {
                    bankBalance = optBank;
                    contributedGems = optBank;
                }
            }

            // --- Ship cargo (prefer metronome estimate while depositing) ---
            // Prefer optimistic only when it is a real seeded value — never stick on a false 0
            // while the ghost still reports cargo (seed bug / Instantiates gap).
            float shipGems = 0f;
            bool haveGhostShip = EcsGameBridge.TryGetLocalShipState(out var shipState);
            float ghostShipGems = haveGhostShip ? shipState.CurrentGems : 0f;

            if (MoonOrbitClientState.WantDepositGems &&
                MoonOrbitClientState.TryGetOptimisticDepositCargo(out float optimisticCargo) &&
                !(optimisticCargo <= 0.001f && ghostShipGems > 0.001f))
            {
                shipGems = optimisticCargo;
            }
            else if (haveGhostShip)
            {
                shipGems = ghostShipGems;
                if (MoonOrbitClientState.WantDepositGems)
                    MoonOrbitClientState.EnsureOptimisticDepositCargoSeed(ghostShipGems);
            }

            float planetGems = 0f;
            int planetLevel = 1;
            int storePlanetId = OrbitStationEcsContext.StorePlanetId;
            if (storePlanetId <= 0 && currentPlanet != null)
                storePlanetId = currentPlanet.PlanetId;
            if (storePlanetId > 0 && EcsGameBridge.TryGetPlanetStateByPlanetId(storePlanetId, out var planetState))
            {
                planetGems = planetState.CurrentGems;
                planetLevel = Mathf.Max(1, planetState.PlanetLevel);
            }

            // While depositing with a valid optimistic pair, keep Ship+Bank from the same beat.
            if (depositingSynced &&
                MoonOrbitClientState.TryGetOptimisticDepositCargo(out float beatCargo) &&
                MoonOrbitClientState.TryGetOptimisticDepositBank(out float beatBank) &&
                !(beatCargo <= 0.001f && ghostShipGems > 0.001f))
            {
                shipGems = beatCargo;
                bankBalance = beatBank;
                contributedGems = beatBank;
            }

            orbitDockSidebar.RefreshDepositStatus(shipGems, bankBalance, planetGems, planetLevel);
            // World name (Helios, Aetheris, …) sits above the gem plate.
            orbitDockSidebar.RefreshOrbitPlanetName(storePlanetId);
            // Do NOT re-apply auto-deposit every sidebar refresh — that spammed SetWantDepositGems
            // RPCs and could race HideMenu / metronome clear on the Windows client.
            orbitDockSidebar.RefreshAutoDepositToggle(GetSavedAutoDepositGems());
            bool healingActive = EcsGameBridge.TryGetLocalShipLoadout(out ShipLoadoutState healLoadout)
                && healLoadout.HealingBulletsActive;
            orbitDockSidebar.RefreshHealingBulletsToggle(healingActive);
            TeamId paintTeam = currentShip != null
                ? TeamManager.ToTeamId(currentShip.ShipTeam)
                : TeamId.None;
            orbitDockSidebar.RefreshAccentPicker(paintTeam);
            // Hero card + family line walk the upgrade tree. Bank ticks must not
            // repaint them while the hull, planet, and afford mask are unchanged.
            int shipPaintSignature = ComputeTreeVisualSignature();
            if (!_sidebarShipPaintValid || shipPaintSignature != _sidebarShipPaintSignature)
            {
                _sidebarShipPaintValid = true;
                _sidebarShipPaintSignature = shipPaintSignature;
                ShipPowerBarStatMaxes maxes = shipUpgradeTree != null
                    ? shipUpgradeTree.GetPowerBarStatMaxes()
                    : ShipFamilyPowerBarNorm.GetGlobalMaxPerStat();
                orbitDockSidebar.RefreshCurrentShip(PopulateTreeNode, maxes);
                ShipFamilyDefinition sidebarFamily = CardShopSystem.Instance != null && currentShip != null
                    ? CardShopSystem.Instance.GetShipFamilyForShip(currentShip)
                    : null;
                orbitDockSidebar.RefreshFamilyIdentity(
                    sidebarFamily,
                    currentShip != null ? currentShip.ShipLevel : 1,
                    EcsGameBridge.ResolvePlanetFamilyBulletBankIndex(storePlanetId));
            }
            if (includeStore)
                RefreshMoonDockStore();
        }

        private static bool GetSavedAutoDepositGems()
        {
            return PlayerPrefs.GetInt(OrbitDockSidebarPanelUI.AutoDepositGemsPrefsKey,
                OrbitDockSidebarPanelUI.AutoDepositGemsDefaultEnabled) != 0;
        }

        private void OnAutoDepositToggleChanged(bool enabled)
        {
            ApplyAutoDepositToShip(enabled);
        }

        private void OnHealingBulletsToggleChanged(bool healingActive)
        {
            MoonOrbitRpcClient.SetHealingBullets(healingActive);
        }

        private void ApplyAutoDepositPreferenceToShip()
        {
            ApplyAutoDepositToShip(GetSavedAutoDepositGems());
        }

        private void ApplyAutoDepositToShip(bool wantDeposit)
        {
            if (currentShip != null)
                currentShip.SetWantToDepositGemsServerRpc(wantDeposit);
            else
                MoonOrbitRpcClient.SetWantDepositGems(wantDeposit);
        }

        private void RefreshMoonDockStore()
        {
            if (!_moonDockLayoutActive)
                return;

            Planet storePlanet = GetShipUpgradeStorePlanet();
            ShipFamilyDefinition family = null;
            if (CardShopSystem.Instance != null && storePlanet != null)
                family = CardShopSystem.Instance.GetShipFamilyForStorePlanet(storePlanet.PlanetId, currentShip);
            else if (CardShopSystem.Instance != null && currentShip != null)
                family = CardShopSystem.Instance.GetShipFamilyForShip(currentShip);
            string familyKey = family != null ? family.familyId : string.Empty;
            if (TryApplyCachedFamilyStore(familyKey))
            {
                // Live refs now point at the prebuilt family grid. Fall through to price paint.
            }

            bool needsEquipmentRebuild = !string.Equals(familyKey, _moonDockStoreBuiltForFamilyKey, StringComparison.Ordinal)
                || _moonDockEquipmentCardLayoutVersionBuilt != MoonDockEquipmentCardLayoutVersion;
            if (!needsEquipmentRebuild && family?.components != null && family.components.Count > 0)
            {
                for (int c = 0; c < _moonDockStoreCards.Count; c++)
                {
                    MoonDockStoreCardBinding existing = _moonDockStoreCards[c];
                    if (existing != null && existing.powerBar == null)
                    {
                        needsEquipmentRebuild = true;
                        break;
                    }
                }
            }

            if (needsEquipmentRebuild)
            {
                // Reuse the cached section for this family — never add a second grid beside it.
                BuildAndCacheFamilyStore(family);
                TryShowExistingFamilyStoreSection(familyKey);
            }

            int shipLevel = GetStorePurchaseLevel();
            GearStorePrimaryContext.Prepare();
            // [TITAN-ORBIT] GameManager.DebugFreeGear — Inspector toggle on NceGameRoot.
            // Same convenience as the free ship-tree: skip the gem check, keep slot / owned gates.
            bool debugFreeGear = GameManager.IsDebugFreeGearActive;
            for (int i = 0; i < _moonDockStoreCards.Count; i++)
            {
                MoonDockStoreCardBinding card = _moonDockStoreCards[i];
                if (card == null) continue;

                bool canBuy;
                float price;
                ShipComponentStackAggregation.GearCardRole gearRole =
                    ShipComponentStackAggregation.GearCardRole.Unclassified;
                Color gearAccent = OrbitDockSidebarPanelUI.EquipmentAccent;
                if (card.isComponent)
                {
                    ShipFamilyComponentEntry componentEntry = null;
                    if (family != null)
                        family.TryGetComponentEntry(card.componentId, out componentEntry);
                    price = componentEntry != null
                        ? ShipComponentStoreData.GetComponentGemPrice(componentEntry, shipLevel)
                        : 999f;
                    bool owned = currentShip != null && currentShip.HasComponentEquipped(card.componentId);
                    bool storeOpen = !IsPlanetStoreLocked();
                    canBuy = storeOpen && currentShip != null && !owned && (debugFreeGear || SpendableBankGems >= price) && currentShip.HasEmptyEquipmentSlot;
                    bool weapon = ShipComponentAbilityStats.IsWeaponComponent(card.componentId);
                    if (card.titleText != null)
                        card.titleText.text = ShipComponentStoreData.GetDisplayName(componentEntry);
                    ApplyGearCardLevel(card.levelText, shipLevel);
                    if (componentEntry != null)
                    {
                        gearRole = GearStorePrimaryContext.Classify(componentEntry);
                        gearAccent = ShipAbilityCategoryColors.GetPowerBreakdownStatColorForHud(
                            ShipComponentStoreData.GetAbilityColorStatIndex(componentEntry), 0.92f);
                        GearCardStripes stripes = StripesForComponent(componentEntry);
                        ApplyGearCardStripes(card.root, stripes);
                    }
                    else
                        ApplyGearCardStripes(card.root, default);
                    if (card.descriptionText != null && componentEntry != null)
                    {
                        ResolveOldPrimary(
                            componentEntry, shipLevel, family, ResolveStoreFamilyBulletBankIndex(),
                            out bool hasDisplaced, out ShipComponentAbilityStats oldAdjusted);
                        ApplyEquipmentCardAbilityDescription(
                            card.descriptionText, componentEntry, shipLevel, family, gearRole,
                            hasDisplaced, oldAdjusted);
                    }
                    if (weapon)
                        ApplyGearUnderTitleCaption(
                            card.roleText,
                            BulletBankProfileUtility.FormatComponentBulletTypeName(
                                componentEntry, family, ResolveStoreFamilyBulletBankIndex()));
                    else
                        ApplyGearRoleLabel(card.roleText, gearRole);
                    if (card.powerBar != null && componentEntry != null)
                    {
                        ApplyMoonDockGearPowerBar(
                            card.powerBar,
                            ShipComponentStoreData.GetPowerBreakdown(
                                componentEntry, shipLevel, family, ResolveStoreFamilyBulletBankIndex()),
                            family != null ? family.familyId : null,
                            componentEntry.componentId,
                            shipLevel);
                    }
                    ApplyMoonDockEquipmentTileIcon(
                        card.iconImage,
                        card.iconGlyph,
                        ShipComponentStoreData.GetMenuPreviewSprite(family, componentEntry, currentShip != null ? currentShip.ShipTeam : TeamManager.Team.None),
                        componentEntry != null ? ShipComponentStoreData.GetIconGlyph(componentEntry) : "?");
                }
                else
                {
                    price = StoreItemData.GetPrice(card.supportItem, shipLevel);
                    bool storeOpen = !IsPlanetStoreLocked();
                    canBuy = storeOpen && currentShip != null && (debugFreeGear || SpendableBankGems >= price) && currentShip.HasEmptyEquipmentSlot;
                    if (card.titleText != null)
                        card.titleText.text = GetPackGearCardTitle(card.supportItem);
                    ApplyGearCardLevel(card.levelText, shipLevel);
                    ApplyPackGearCard(
                        card.descriptionText,
                        card.powerBar,
                        card.supportItem,
                        shipLevel,
                        family != null ? family.familyId : null,
                        family);
                    ApplyGearCardStripes(card.root, StripesForPack(card.supportItem));
                    ApplyDroneBulletTypeCaption(card.roleText, card.supportItem, family);
                    ApplyMoonDockEquipmentTileIcon(
                        card.iconImage,
                        card.iconGlyph,
                        StoreItemData.GetMenuPreviewSprite(
                            card.supportItem,
                            currentShip != null ? currentShip.ShipTeam : TeamManager.Team.None,
                            family),
                        StoreItemData.GetIconGlyph(card.supportItem));
                }

                // Level sits on the title row. The old Lv / PWR line under the bar is gone.
                HideGearCardBottomText(card.sublineText);
                if (card.buyLabel != null)
                    card.buyLabel.text = debugFreeGear ? "Free" : $"{price:F0}g";
                if (card.buyButton != null)
                {
                    card.buyButton.interactable = canBuy;
                    card.buyButton.onClick.RemoveAllListeners();
                    if (card.isComponent)
                    {
                        string capturedId = card.componentId;
                        card.buyButton.onClick.AddListener(() => OnBuyComponent(capturedId));
                    }
                    else
                    {
                        StoreItemType capturedItem = card.supportItem;
                        card.buyButton.onClick.AddListener(() => OnBuySupportItem(capturedItem));
                    }
                }
                if (card.buyImage != null)
                {
                    card.buyImage.color = canBuy
                        ? OrbitDockSidebarPanelUI.EquipmentAccent
                        : MoonDockItemTileButtonDisabled;
                }
                if (card.bgImage != null)
                {
                    if (card.isComponent)
                        RestoreMoonDockEquipmentCardColors(card.root, card.bgImage, card.titleText, canBuy, gearAccent);
                    else
                    {
                        var c = card.bgImage.color;
                        c.a = canBuy ? 0.92f : 0.58f;
                        card.bgImage.color = c;
                    }
                }
            }

            ApplyMoonDockCardGridWidth();
        }

        /// <summary>
        /// Fills the visible GEAR scroll for one hull family.
        /// Drones, rockets, and mines go in the top block. Ship components go underneath,
        /// ordered like the ship ability list: offense, health, energy, movement, cargo.
        /// Hull parts are left out (<see cref="ShipComponentStoreData.IsSoldInOrbitMenu"/>).
        /// Runs when a family grid is first built and again when the card layout version changes.
        /// </summary>
        private void RebuildMoonDockEquipmentStore(ShipFamilyDefinition family)
        {
            if (_moonDockStoreGridContent == null)
                return;

            // --- Drones, rockets, mines, then ship parts ---
            // A cached family may still be one flat grid. Split it before parenting cards,
            // or the section headers would be treated as extra tiles.
            EnsureMoonDockGearSplitGrids();

            _moonDockStoreCards.Clear();
            ClearMoonDockCardGrid(_moonDockPackGrid);
            ClearMoonDockCardGrid(_moonDockStoreGrid);

            int shipLevel = GetStorePurchaseLevel();
            GearStorePrimaryContext.Prepare();

            // Enum order is drones, then rockets, then mines. Large legacy SKUs stay hidden.
            Transform packParent = _moonDockPackGrid != null
                ? _moonDockPackGrid.transform
                : _moonDockStoreGridContent;
            foreach (StoreItemType item in Enum.GetValues(typeof(StoreItemType)))
            {
                if (!StoreItemData.IsSoldInOrbitMenu(item))
                    continue;
                CreateMoonDockSupportStoreCard(packParent, item, family);
            }

            if (family?.components != null && _moonDockStoreGrid != null)
            {
                var sorted = new List<ShipFamilyComponentEntry>();
                for (int i = 0; i < family.components.Count; i++)
                {
                    ShipFamilyComponentEntry entry = family.components[i];
                    if (entry != null && ShipComponentStoreData.IsSoldInOrbitMenu(entry.componentId))
                        sorted.Add(entry);
                }
                // Same pair order as the ship ability bar. Name is only a tie-break inside a pair.
                sorted.Sort(CompareMoonDockGearCards);

                for (int i = 0; i < sorted.Count; i++)
                    CreateMoonDockEquipmentStoreCard(_moonDockStoreGrid.transform, sorted[i], shipLevel);
            }

            _moonDockStoreBuiltForFamilyKey = family != null ? family.familyId : string.Empty;
            _moonDockEquipmentCardLayoutVersionBuilt = MoonDockEquipmentCardLayoutVersion;
            ApplyMoonDockCardGridWidth();
        }

        private float GetMoonDockItemTileWidth()
        {
            if (_moonDockStoreScrollViewport != null && _moonDockStoreScrollViewport.rect.width > 1f)
            {
                float pad = _moonDockStoreGrid != null
                    ? _moonDockStoreGrid.padding.left + _moonDockStoreGrid.padding.right
                    : 0f;
                return ComputeMoonDockStoreTileWidth(
                    _moonDockStoreScrollViewport.rect.width - pad - GearPageSidePadding * 2f,
                    MoonDockStoreTileSpacing);
            }

            if (cardsTabContent != null)
            {
                var rt = cardsTabContent.GetComponent<RectTransform>();
                var vlg = cardsTabContent.GetComponent<VerticalLayoutGroup>();
                float pad = vlg != null ? vlg.padding.left + vlg.padding.right : 0f;
                if (rt != null && rt.rect.width > pad + 1f)
                    return ComputeMoonDockStoreTileWidth(rt.rect.width - pad, MoonDockStoreTileSpacing);
            }

            return MoonDockStoreTileMinWidth;
        }

        private static float ComputeMoonDockStoreTileWidth(float rowInnerWidth, float spacing)
        {
            float totalSpacing = spacing * (MoonDockStoreTilesPerRow - 1);
            return Mathf.Max(MoonDockStoreTileMinWidth, (rowInnerWidth - totalSpacing) / MoonDockStoreTilesPerRow);
        }

        private static void ApplyMoonDockTileLayoutToRow(RectTransform row, float tileWidth, float tileHeight = MoonDockStoreCardHeight)
        {
            if (row == null || tileWidth <= 1f) return;
            for (int i = 0; i < row.childCount; i++)
            {
                var child = row.GetChild(i);
                if (child == null) continue;
                var le = child.GetComponent<LayoutElement>();
                if (le == null) le = child.gameObject.AddComponent<LayoutElement>();
                le.flexibleWidth = 0f;
                le.flexibleHeight = 0f;
                le.preferredWidth = tileWidth;
                le.minWidth = tileWidth;
                le.preferredHeight = tileHeight;
                le.minHeight = tileHeight;
            }
        }

        private static float ComputeMoonDockSpinBandWidth(float tileWidth, int tileCount = 3)
        {
            if (tileCount <= 0) return tileWidth;
            return tileCount * tileWidth + 12f * (tileCount - 1);
        }

        private void EnsureMoonDockSpinBlockRefs()
        {
            if (_cardSpinBlockLayout != null && _cardSpinBlockVlg != null)
                return;
            if (cardsTabContent == null)
                return;

            Transform block = cardsTabContent.transform.Find("CardSpinBlock");
            if (block == null)
                return;
            if (_cardSpinBlockLayout == null)
                _cardSpinBlockLayout = block.GetComponent<LayoutElement>();
            if (_cardSpinBlockVlg == null)
                _cardSpinBlockVlg = block.GetComponent<VerticalLayoutGroup>();
        }

        /// <summary>
        /// Gear grids are created per family by <see cref="BuildAndCacheFamilyStore"/>.
        /// Do not spawn an empty MoonDockStoreSection here — that leftover sat beside the
        /// real family list and looked like a second FAMILY panel.
        /// </summary>
        private void EnsureMoonDockStoreSection()
        {
            if (moonDockStoreSection != null || (moonDockCenterGearHost == null && moonDockCenterCardsHost == null))
                return;
            ApplyCachedStoreForBoundPlanet();
        }

        /// <summary>
        /// Creates a new GEAR section under the gear host after hiding leftover family grids.
        /// Idle cache calls this once per family that is not already cached.
        /// </summary>
        void CreateMoonDockStoreSection()
        {
            if (moonDockCenterGearHost == null && moonDockCenterCardsHost == null)
                return;

            HideEveryGearStoreSection();

            moonDockStoreSection = new GameObject("MoonDockStoreSection");
            Transform storeParent = moonDockCenterGearHost != null ? moonDockCenterGearHost : moonDockCenterCardsHost;
            moonDockStoreSection.transform.SetParent(storeParent, false);
            var sectionVlg = moonDockStoreSection.AddComponent<VerticalLayoutGroup>();
            sectionVlg.spacing = 4f;
            sectionVlg.padding = new RectOffset(0, 0, 8, 0);
            sectionVlg.childAlignment = TextAnchor.UpperCenter;
            sectionVlg.childControlWidth = true;
            sectionVlg.childControlHeight = true;
            sectionVlg.childForceExpandWidth = true;
            sectionVlg.childForceExpandHeight = true;
            var sectionLe = moonDockStoreSection.AddComponent<LayoutElement>();
            sectionLe.flexibleHeight = 1f;
            sectionLe.flexibleWidth = 1f;

            var scrollGo = new GameObject("EquipmentStoreScroll");
            scrollGo.transform.SetParent(moonDockStoreSection.transform, false);
            var scrollLe = scrollGo.AddComponent<LayoutElement>();
            scrollLe.flexibleHeight = 1f;
            scrollLe.minHeight = MoonDockEquipmentScrollMinHeight;
            scrollLe.flexibleWidth = 1f;
            var scrollRect = scrollGo.AddComponent<ScrollRect>();
            scrollRect.horizontal = false;
            scrollRect.vertical = true;
            scrollRect.movementType = ScrollRect.MovementType.Clamped;
            scrollRect.scrollSensitivity = 24f;

            var viewportGo = new GameObject("Viewport");
            viewportGo.transform.SetParent(scrollGo.transform, false);
            _moonDockStoreScrollViewport = viewportGo.AddComponent<RectTransform>();
            _moonDockStoreScrollViewport.anchorMin = Vector2.zero;
            _moonDockStoreScrollViewport.anchorMax = Vector2.one;
            _moonDockStoreScrollViewport.offsetMin = Vector2.zero;
            _moonDockStoreScrollViewport.offsetMax = Vector2.zero;
            viewportGo.AddComponent<RectMask2D>();
            var viewportImg = viewportGo.AddComponent<Image>();
            viewportImg.color = new Color(1f, 1f, 1f, 0.02f);
            scrollRect.viewport = _moonDockStoreScrollViewport;

            var contentGo = new GameObject("EquipmentGrid");
            contentGo.transform.SetParent(viewportGo.transform, false);
            _moonDockStoreGridContent = contentGo.AddComponent<RectTransform>();
            _moonDockStoreGridContent.anchorMin = new Vector2(0f, 1f);
            _moonDockStoreGridContent.anchorMax = new Vector2(1f, 1f);
            _moonDockStoreGridContent.pivot = new Vector2(0.5f, 1f);
            _moonDockStoreGridContent.anchoredPosition = Vector2.zero;
            // The scroll body stacks two card grids. A single GridLayoutGroup cannot
            // give a section title a full-width row between them.
            var stack = contentGo.AddComponent<VerticalLayoutGroup>();
            ConfigureGearScrollStack(stack);
            var contentFitter = contentGo.AddComponent<ContentSizeFitter>();
            contentFitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            contentFitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            scrollRect.content = _moonDockStoreGridContent;
            EnsureMoonDockGearSplitGrids();
        }

        /// <summary>
        /// Makes sure the scroll has one drone/rocket/mine block, then hull parts.
        /// A split into three pack sections is folded back into that one block.
        /// </summary>
        void EnsureMoonDockGearSplitGrids()
        {
            if (_moonDockStoreGridContent == null)
                return;

            RemoveGearPageHeader(moonDockStoreSection);

            Transform pack = _moonDockStoreGridContent.Find("PackBlock");
            Transform components = _moonDockStoreGridContent.Find("ComponentBlock");
            bool splitPacks = _moonDockStoreGridContent.Find("DroneBlock") != null
                || _moonDockStoreGridContent.Find("RocketBlock") != null
                || _moonDockStoreGridContent.Find("MineBlock") != null;
            if (pack != null && components != null && !splitPacks
                && pack.Find("SectionHeader_DRONES,ROCKETS,ANDMINES") != null)
            {
                _moonDockPackGrid = pack.Find("PackGrid")?.GetComponent<GridLayoutGroup>();
                _moonDockStoreGrid = components.Find("ComponentGrid")?.GetComponent<GridLayoutGroup>();
                if (pack.GetSiblingIndex() > components.GetSiblingIndex())
                    pack.SetAsFirstSibling();
                ConfigureGearScrollStack(_moonDockStoreGridContent.GetComponent<VerticalLayoutGroup>());
                return;
            }

            // --- Upgrade a flat grid or the three separate pack sections ---
            // Unparent before Destroy. Otherwise the new vertical layout still
            // measures the doomed cards for the rest of this frame.
            for (int c = _moonDockStoreGridContent.childCount - 1; c >= 0; c--)
            {
                Transform child = _moonDockStoreGridContent.GetChild(c);
                if (child == null)
                    continue;
                child.SetParent(null, false);
                Destroy(child.gameObject);
            }

            GridLayoutGroup flatGrid = _moonDockStoreGridContent.GetComponent<GridLayoutGroup>();
            if (flatGrid != null)
                DestroyImmediate(flatGrid);

            VerticalLayoutGroup stack = _moonDockStoreGridContent.GetComponent<VerticalLayoutGroup>();
            if (stack == null)
                stack = _moonDockStoreGridContent.gameObject.AddComponent<VerticalLayoutGroup>();
            ConfigureGearScrollStack(stack);

            _moonDockPackGrid = CreateGearCardBlock(
                _moonDockStoreGridContent,
                "PackBlock",
                "PackGrid",
                "DRONES, ROCKETS, AND MINES",
                "Fighter drones shoot ships, shield drones block fire, and mining drones break asteroids. Guided rockets chase a target, two per purchase. Mines explode when a ship gets close, four per purchase.",
                ShipAbilityCategoryColors.GetPowerBreakdownStatColorForHud(0, 0.92f),
                subtitleHeight: 52f);
            _moonDockStoreGrid = CreateGearCardBlock(
                _moonDockStoreGridContent,
                "ComponentBlock",
                "ComponentGrid",
                "COMPONENTS",
                "Parts for this hull. They add firepower, health, engines, turning, or cargo.",
                OrbitDockSidebarPanelUI.EquipmentAccent);
        }

        /// <summary>Drops the old GEAR page title so the scroll opens on the first section.</summary>
        static void RemoveGearPageHeader(GameObject section)
        {
            if (section == null)
                return;
            Transform header = section.transform.Find("SectionHeader_GEAR");
            if (header == null)
                return;
            header.SetParent(null, false);
            Destroy(header.gameObject);
        }

        /// <summary>Name printed on a drone, rocket, or mine card.</summary>
        static string GetPackGearCardTitle(StoreItemType item)
        {
            switch (item)
            {
                case StoreItemType.FighterDrone: return "Fighter Drones";
                case StoreItemType.ShieldDrone: return "Shielded Drones";
                case StoreItemType.MiningDrone: return "Mining Drones";
                case StoreItemType.SmallRockets:
                case StoreItemType.LargeRockets: return "Rockets";
                case StoreItemType.SmallMines:
                case StoreItemType.LargeMines: return "Mines";
                default: return StoreItemData.GetDisplayName(item);
            }
        }

        /// <summary>
        /// Vertical stack settings for the GEAR scroll body.
        /// Side padding keeps the sections off the edges of the page.
        /// </summary>
        static void ConfigureGearScrollStack(VerticalLayoutGroup stack)
        {
            if (stack == null)
                return;
            stack.spacing = 16f;
            int side = Mathf.RoundToInt(GearPageSidePadding);
            stack.padding = new RectOffset(side, side, 0, 8);
            stack.childAlignment = TextAnchor.UpperLeft;
            stack.childControlWidth = true;
            stack.childControlHeight = true;
            stack.childForceExpandWidth = true;
            stack.childForceExpandHeight = false;
        }

        /// <summary>
        /// One labeled card grid inside the GEAR scroll: a full-width header, then an 8-column grid.
        /// The parent vertical layout reads the grid's preferred height, so this block
        /// does not add its own ContentSizeFitter (that would fight the parent).
        /// </summary>
        GridLayoutGroup CreateGearCardBlock(
            Transform parent,
            string blockName,
            string gridName,
            string title,
            string subtitle,
            Color accent,
            float subtitleHeight = 32f)
        {
            var blockGo = new GameObject(blockName);
            blockGo.transform.SetParent(parent, false);
            var blockLe = blockGo.AddComponent<LayoutElement>();
            blockLe.flexibleWidth = 1f;
            blockLe.flexibleHeight = 0f;
            var blockVlg = blockGo.AddComponent<VerticalLayoutGroup>();
            blockVlg.spacing = 8f;
            blockVlg.childAlignment = TextAnchor.UpperLeft;
            blockVlg.childControlWidth = true;
            blockVlg.childControlHeight = true;
            blockVlg.childForceExpandWidth = true;
            blockVlg.childForceExpandHeight = false;

            CreateMoonDockSectionHeader(
                blockGo.transform, title, subtitle, accent, topPadding: 10f, subtitleHeight: subtitleHeight);

            var gridGo = new GameObject(gridName);
            gridGo.transform.SetParent(blockGo.transform, false);
            var gridLe = gridGo.AddComponent<LayoutElement>();
            gridLe.flexibleWidth = 1f;
            gridLe.flexibleHeight = 0f;
            var grid = gridGo.AddComponent<GridLayoutGroup>();
            grid.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            grid.constraintCount = MoonDockStoreTilesPerRow;
            grid.spacing = new Vector2(MoonDockStoreTileSpacing, MoonDockStoreTileSpacing);
            grid.padding = new RectOffset(0, 0, 0, 0);
            grid.startCorner = GridLayoutGroup.Corner.UpperLeft;
            grid.startAxis = GridLayoutGroup.Axis.Horizontal;
            grid.childAlignment = TextAnchor.UpperLeft;
            return grid;
        }

        /// <summary>
        /// Drops card widgets under one gear grid without touching the section header.
        /// Cards are unparented first so layout does not count them after Destroy.
        /// </summary>
        static void ClearMoonDockCardGrid(GridLayoutGroup grid)
        {
            if (grid == null)
                return;
            for (int c = grid.transform.childCount - 1; c >= 0; c--)
            {
                Transform child = grid.transform.GetChild(c);
                if (child == null)
                    continue;
                child.SetParent(null, false);
                Destroy(child.gameObject);
            }
        }

        /// <summary>
        /// Offense, health, energy, movement, cargo — the ship ability pairs.
        /// Palette slots are two per pair (Fire/Bullet, Health/Regen, …), so index / 2 is the pair.
        /// A part with no category tints as Offense and sorts with that group.
        /// </summary>
        static int MoonDockGearCategoryOrder(ShipFamilyComponentEntry entry)
        {
            int statIndex = ShipComponentStoreData.GetAbilityColorStatIndex(entry);
            if (statIndex < 0)
                return 0;
            return statIndex / 2;
        }

        /// <summary>
        /// Component-card order for the GEAR grid. Category first, then display name.
        /// </summary>
        static int CompareMoonDockGearCards(ShipFamilyComponentEntry a, ShipFamilyComponentEntry b)
        {
            int cmp = MoonDockGearCategoryOrder(a).CompareTo(MoonDockGearCategoryOrder(b));
            if (cmp != 0)
                return cmp;
            string nameA = ShipComponentStoreData.GetDisplayName(a);
            string nameB = ShipComponentStoreData.GetDisplayName(b);
            cmp = string.Compare(nameA, nameB, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0)
                return cmp;
            return string.Compare(
                a != null ? a.componentId : null,
                b != null ? b.componentId : null,
                StringComparison.OrdinalIgnoreCase);
        }

        private void ApplyMoonDockUpgradeCardsSectionHeight()
        {
            if (cardsTabContent == null)
                return;

            const float sectionSpacing = 10f;
            const float spinButtonHeight = 36f;
            const float spinBlockSpacing = 10f;
            const float spinRowHeight = MoonDockUpgradeSpinCardHeight;
            float verticalPadding = _moonDockLayoutActive ? 24f : 16f;
            float contentHeight = MoonDockSectionHeaderHeight + sectionSpacing + spinButtonHeight + spinBlockSpacing + spinRowHeight + verticalPadding;

            var cardsLe = cardsTabContent.GetComponent<LayoutElement>();
            if (cardsLe != null)
            {
                if (_moonDockLayoutActive)
                {
                    cardsLe.flexibleHeight = 1f;
                    cardsLe.minHeight = contentHeight;
                    cardsLe.preferredHeight = 0f;
                }
                else
                {
                    cardsLe.flexibleHeight = 0f;
                    cardsLe.minHeight = contentHeight;
                    cardsLe.preferredHeight = contentHeight;
                }
            }

            _cardsContentHeight = contentHeight;
        }

        /// <summary>
        /// Paints a gear card’s power bar against every family’s components at
        /// <paramref name="shipLevel"/>, not against a whole ship.
        /// Ship parts compare inside one profile (engines with engines). Drones,
        /// rockets, and mines pass <paramref name="compareWithinPartCategory"/> false
        /// and keep the mixed gear ceiling.
        /// </summary>
        private void ApplyMoonDockGearPowerBar(
            ShipUpgradeTreePowerBarUI powerBar,
            ShipFamilyPowerScoreBreakdown breakdown,
            string familyId,
            string componentId,
            int shipLevel,
            bool compareWithinPartCategory = true)
        {
            if (powerBar == null)
                return;

            // --- Same-profile ceiling ---
            // [TITAN-ORBIT] Hovering an engine’s energy lane must name the best
            // engine, not a weapon from another family that happens to hold more
            // energy. The fill uses that same ceiling so the percent matches RANK 1.
            string partCategory = compareWithinPartCategory
                ? ShipFamilyPowerBarNorm.ResolveComponentCompareCategory(componentId)
                : null;
            ShipPowerBarStatMaxes maxes = ShipFamilyPowerBarNorm.GetComponentMaxPerStat(
                shipLevel,
                s_ComponentFamilyBankResolver,
                partCategory);
            float trackW = Mathf.Max(40f, GetMoonDockItemTileWidth() - 10f);
            powerBar.ConfigureLayoutScale(1f, 1f);
            powerBar.ApplyEquipmentBreakdown(
                breakdown,
                in maxes,
                trackW,
                ShipFamilyPowerBarNorm.FormatComponentLeaderKey(familyId, componentId),
                shipLevel,
                partCategory);
        }

        /// <summary>
        /// One delegate for the whole session. Passing the method fresh on every
        /// card would allocate, and the gear list repaints when gems or the loadout change.
        /// </summary>
        static readonly Func<int, int> s_ComponentFamilyBankResolver =
            EcsGameBridge.ResolvePlanetBulletBankForFamilyConfigIndex;

        private void CreateMoonDockEquipmentStoreCard(Transform parent, ShipFamilyComponentEntry entry, int shipLevel)
        {
            if (entry == null) return;

            Color accentColor = ShipAbilityCategoryColors.GetPowerBreakdownStatColorForHud(
                ShipComponentStoreData.GetAbilityColorStatIndex(entry), 0.92f);
            Planet storePlanet = GetShipUpgradeStorePlanet();
            ShipFamilyDefinition family = null;
            if (CardShopSystem.Instance != null && storePlanet != null)
                family = CardShopSystem.Instance.GetShipFamilyForStorePlanet(storePlanet.PlanetId, currentShip);
            else if (CardShopSystem.Instance != null && currentShip != null)
                family = CardShopSystem.Instance.GetShipFamilyForShip(currentShip);
            int familyBank = ResolveStoreFamilyBulletBankIndex();
            float price = ShipComponentStoreData.GetComponentGemPrice(entry, shipLevel);

            CreateMoonDockEquipmentItemTile(
                parent,
                "Component_" + entry.componentId,
                MoonDockEquipmentCardBg,
                accentColor,
                $"{price:F0}g",
                includePowerBar: true,
                includeRoleLabel: true,
                out GameObject root,
                out _,
                out Image cardBg,
                out Image iconImg,
                out TextMeshProUGUI iconGlyph,
                out TextMeshProUGUI titleTmp,
                out TextMeshProUGUI roleTmp,
                out TextMeshProUGUI descriptionTmp,
                out TextMeshProUGUI sublineTmp,
                out ShipUpgradeTreePowerBarUI powerBar,
                out Button buyBtn,
                out Image buyImg);

            ShipComponentStackAggregation.GearCardRole gearRole = GearStorePrimaryContext.Classify(entry);
            bool weapon = ShipComponentAbilityStats.IsWeaponComponent(entry.componentId);
            if (titleTmp != null)
                titleTmp.text = ShipComponentStoreData.GetDisplayName(entry);
            ApplyGearCardLevel(root.transform.Find("CardHeader/TitleRow/Level")?.GetComponent<TextMeshProUGUI>(), shipLevel);
            GearCardStripes stripes = StripesForComponent(entry);
            ApplyGearCardStripes(root, stripes);
            ResolveOldPrimary(
                entry, shipLevel, family, familyBank,
                out bool hasDisplaced, out ShipComponentAbilityStats oldAdjusted);
            if (descriptionTmp != null)
                ApplyEquipmentCardAbilityDescription(
                    descriptionTmp, entry, shipLevel, family, gearRole, hasDisplaced, oldAdjusted);
            if (weapon)
                ApplyGearUnderTitleCaption(
                    roleTmp,
                    BulletBankProfileUtility.FormatComponentBulletTypeName(entry, family, familyBank));
            else
                ApplyGearRoleLabel(roleTmp, gearRole);
            RestoreMoonDockEquipmentCardColors(root, cardBg, titleTmp, canBuy: true, accentColor);
            HideGearCardBottomText(sublineTmp);

            ApplyMoonDockEquipmentTileIcon(
                iconImg,
                iconGlyph,
                ShipComponentStoreData.GetMenuPreviewSprite(family, entry, currentShip != null ? currentShip.ShipTeam : TeamManager.Team.None),
                ShipComponentStoreData.GetIconGlyph(entry));

            var tip = root.GetComponent<MoonDockHoverTip>();
            if (tip == null)
                tip = root.AddComponent<MoonDockHoverTip>();
            tip.Caption = "GEAR";
            var extra = ShipComponentStoreData.BuildExtraLevelTooltipRichText(
                entry, shipLevel, family, familyBank);
            if (ShipComponentAbilityStats.IsWeaponComponent(entry.componentId))
                extra = extra + "\n\n" + BulletBankHudCopy.BuildComponentOrdnanceTooltip(
                    entry, family, shipLevel, familyBank);
            tip.Body = extra;

            if (powerBar != null)
                ApplyMoonDockGearPowerBar(
                    powerBar,
                    ShipComponentStoreData.GetPowerBreakdown(entry, shipLevel, family, familyBank),
                    family != null ? family.familyId : null,
                    entry.componentId,
                    shipLevel);

            _moonDockStoreCards.Add(BindMoonDockEquipmentTile(
                new MoonDockStoreCardBinding
                {
                    isComponent = true,
                    componentId = entry.componentId,
                    root = root,
                    bgImage = cardBg,
                    iconImage = iconImg,
                    iconGlyph = iconGlyph,
                    titleText = titleTmp,
                    levelText = root.transform.Find("CardHeader/TitleRow/Level")?.GetComponent<TextMeshProUGUI>(),
                    roleText = roleTmp,
                    descriptionText = descriptionTmp,
                    sublineText = sublineTmp,
                    powerBar = powerBar,
                    buyButton = buyBtn,
                    buyImage = buyImg,
                    buyLabel = buyBtn != null ? buyBtn.GetComponentInChildren<TextMeshProUGUI>() : null
                }));
        }

        private void CreateMoonDockSupportStoreCard(Transform parent, StoreItemType itemType, ShipFamilyDefinition family)
        {
            Color accentColor = ShipAbilityCategoryColors.GetPowerBreakdownStatColorForHud(
                StoreItemData.GetAbilityColorStatIndex(itemType), 0.92f);

            int shipLevel = GetStorePurchaseLevel();
            CreateMoonDockEquipmentItemTile(
                parent,
                "Support_" + itemType,
                MoonDockEquipmentCardBg,
                accentColor,
                $"{StoreItemData.GetPrice(itemType, shipLevel):F0}g",
                includePowerBar: true,
                includeRoleLabel: true,
                out GameObject root,
                out _,
                out Image cardBg,
                out Image iconImg,
                out TextMeshProUGUI iconGlyph,
                out TextMeshProUGUI titleTmp,
                out TextMeshProUGUI roleTmp,
                out TextMeshProUGUI descriptionTmp,
                out TextMeshProUGUI sublineTmp,
                out ShipUpgradeTreePowerBarUI powerBar,
                out Button buyBtn,
                out Image buyImg);

            if (titleTmp != null)
                titleTmp.text = GetPackGearCardTitle(itemType);
            ApplyGearCardLevel(root.transform.Find("CardHeader/TitleRow/Level")?.GetComponent<TextMeshProUGUI>(), shipLevel);
            ApplyPackGearCard(
                descriptionTmp,
                powerBar,
                itemType,
                shipLevel,
                family != null ? family.familyId : null,
                family);
            ApplyGearCardStripes(root, StripesForPack(itemType));
            ApplyDroneBulletTypeCaption(roleTmp, itemType, family);
            HideGearCardBottomText(sublineTmp);
            ApplyMoonDockEquipmentTileIcon(
                iconImg,
                iconGlyph,
                StoreItemData.GetMenuPreviewSprite(
                    itemType,
                    currentShip != null ? currentShip.ShipTeam : TeamManager.Team.None,
                    family),
                StoreItemData.GetIconGlyph(itemType));

            _moonDockStoreCards.Add(BindMoonDockEquipmentTile(
                new MoonDockStoreCardBinding
                {
                    isComponent = false,
                    supportItem = itemType,
                    root = root,
                    bgImage = cardBg,
                    iconImage = iconImg,
                    iconGlyph = iconGlyph,
                    titleText = titleTmp,
                    levelText = root.transform.Find("CardHeader/TitleRow/Level")?.GetComponent<TextMeshProUGUI>(),
                    roleText = roleTmp,
                    descriptionText = descriptionTmp,
                    sublineText = sublineTmp,
                    powerBar = powerBar,
                    buyButton = buyBtn,
                    buyImage = buyImg,
                    buyLabel = buyBtn != null ? buyBtn.GetComponentInChildren<TextMeshProUGUI>() : null
                }));
        }

        private static MoonDockStoreCardBinding BindMoonDockEquipmentTile(MoonDockStoreCardBinding card)
        {
            if (card?.root == null)
                return card;

            card.cardLayout = card.root.GetComponent<LayoutElement>();
            Transform icon = card.root.transform.Find("Icon");
            if (icon != null)
                card.iconLayout = icon.GetComponent<LayoutElement>();
            Transform plate = card.root.transform.Find("DescriptionPlate");
            if (plate != null)
            {
                card.descriptionPlateLayout = plate.GetComponent<LayoutElement>();
                Transform desc = plate.Find("Description");
                if (desc != null)
                    card.descriptionLayout = desc.GetComponent<LayoutElement>();
            }

            return card;
        }

        private float ApplyMoonDockEquipmentCardMetrics(float tileWidth = 0f)
        {
            if (tileWidth <= 1f)
                tileWidth = GetMoonDockItemTileWidth();

            float iconHeight = Mathf.Max(MoonDockEquipmentIconMinHeight, tileWidth - 8f);
            float textWidth = Mathf.Max(16f, tileWidth - 16f);
            float maxDesc = MoonDockEquipmentAbilityAreaMinHeight;

            for (int i = 0; i < _moonDockStoreCards.Count; i++)
            {
                MoonDockStoreCardBinding card = _moonDockStoreCards[i];
                if (card?.descriptionText == null)
                    continue;
                // One line per stat on every card. A wider tile can use a slightly larger face;
                // a narrow 8-up tile stays at 7 so BONUS and FINAL do not collide.
                card.descriptionText.fontSize = tileWidth >= 140f ? 8f : 7f;
                float preferred = MeasureMoonDockDescriptionHeight(card.descriptionText, textWidth);
                if (preferred > maxDesc)
                    maxDesc = preferred;
            }

            maxDesc = Mathf.Clamp(maxDesc, MoonDockEquipmentAbilityAreaMinHeight, MoonDockEquipmentAbilityAreaMaxHeight);
            // Every gear card reserves the caption row and the power-bar slot, so pack
            // cards and component cards share one height.
            float cardHeight = ComputeMoonDockEquipmentCardHeight(
                iconHeight, maxDesc, includePowerBar: true, includeRoleRow: true);

            for (int i = 0; i < _moonDockStoreCards.Count; i++)
            {
                MoonDockStoreCardBinding card = _moonDockStoreCards[i];
                if (card == null)
                    continue;
                if (card.descriptionLayout != null)
                {
                    card.descriptionLayout.minHeight = maxDesc;
                    card.descriptionLayout.preferredHeight = maxDesc;
                }
                if (card.descriptionPlateLayout != null)
                {
                    card.descriptionPlateLayout.minHeight = maxDesc + 8f;
                    card.descriptionPlateLayout.preferredHeight = maxDesc + 8f;
                }
                if (card.iconLayout != null)
                {
                    card.iconLayout.minHeight = iconHeight;
                    card.iconLayout.preferredHeight = iconHeight;
                }
                if (card.cardLayout != null)
                {
                    card.cardLayout.minHeight = cardHeight;
                    card.cardLayout.preferredHeight = cardHeight;
                    card.cardLayout.minWidth = tileWidth;
                    card.cardLayout.preferredWidth = tileWidth;
                }
            }

            return cardHeight;
        }

        private void EnsureMoonDockTmpFont(TextMeshProUGUI tmp)
        {
            if (tmp == null)
                return;
            if (tmp.font == null)
            {
                if (fontAsset != null)
                    tmp.font = fontAsset;
                else if (TMP_Settings.defaultFontAsset != null)
                    tmp.font = TMP_Settings.defaultFontAsset;
            }

            if (tmp.font != null && tmp.fontSharedMaterial == null && tmp.font.material != null)
                tmp.fontSharedMaterial = tmp.font.material;
        }

        private float MeasureMoonDockDescriptionHeight(TextMeshProUGUI tmp, float width)
        {
            EnsureMoonDockTmpFont(tmp);
            tmp.overflowMode = TextOverflowModes.Overflow;
            tmp.maxVisibleLines = 20;
            return EstimateMoonDockDescriptionHeight(tmp, width);
        }

        private static float EstimateMoonDockDescriptionHeight(TextMeshProUGUI tmp, float width)
        {
            string text = tmp != null ? tmp.text : null;
            float lineH = tmp != null ? Mathf.Max(10f, tmp.fontSize * 1.25f) : 10f;
            if (string.IsNullOrEmpty(text))
                return MoonDockEquipmentAbilityAreaMinHeight;

            // The stat grid is one row per newline. Wrapping those rows would split VAL from FINAL.
            if (tmp != null && !tmp.enableWordWrapping)
            {
                int rows = 1;
                for (int i = 0; i < text.Length; i++)
                {
                    if (text[i] == '\n')
                        rows++;
                }

                return Mathf.Clamp(rows * lineH, MoonDockEquipmentAbilityAreaMinHeight, MoonDockEquipmentAbilityAreaMaxHeight);
            }

            float charW = Mathf.Max(3.5f, (tmp != null ? tmp.fontSize : 8f) * 0.48f);
            int cols = Mathf.Max(8, Mathf.FloorToInt(Mathf.Max(16f, width) / charW));
            int lines = 0;
            int col = 0;
            bool inTag = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '<')
                {
                    inTag = true;
                    continue;
                }
                if (inTag)
                {
                    if (c == '>')
                        inTag = false;
                    continue;
                }
                if (c == '\n')
                {
                    lines++;
                    col = 0;
                    continue;
                }
                col++;
                if (col >= cols)
                {
                    lines++;
                    col = 0;
                }
            }

            if (col > 0 || lines == 0)
                lines++;

            return Mathf.Clamp(lines * lineH, MoonDockEquipmentAbilityAreaMinHeight, MoonDockEquipmentAbilityAreaMaxHeight);
        }

        private static float ComputeMoonDockEquipmentCardHeight(
            float iconHeight,
            float descHeight,
            bool includePowerBar,
            bool includeRoleRow = false)
        {
            const float verticalPadding = 10f;
            const float spacing = 4f;
            const float title = 20f;
            // Stripe, title, and caption sit in one header. The card gap starts under that block.
            int gaps = includePowerBar ? 4 : 3;
            int headerGaps = includeRoleRow ? 2 : 1;
            float role = includeRoleRow ? GearCaptionHeight : 0f;
            float header = GearStripeHeight + title + role + headerGaps * GearHeaderSpacing;
            float descPlate = descHeight + 8f;
            float power = includePowerBar ? MoonDockEquipmentPowerBarHeight + 4f : 0f;
            float action = 22f;
            return verticalPadding + gaps * spacing + header + iconHeight + descPlate + power + action;
        }

        private static void ApplyMoonDockEquipmentTileIcon(Image iconImage, TextMeshProUGUI iconGlyph, Sprite sprite, string fallbackGlyph)
        {
            bool hasSprite = sprite != null;
            if (iconImage != null)
            {
                iconImage.sprite = sprite;
                iconImage.color = hasSprite ? Color.white : new Color(1f, 1f, 1f, 0f);
                iconImage.preserveAspect = true;
            }

            if (iconGlyph != null)
            {
                iconGlyph.gameObject.SetActive(!hasSprite);
                if (!hasSprite && !string.IsNullOrEmpty(fallbackGlyph))
                    iconGlyph.text = fallbackGlyph;
            }
        }

        /// <summary>
        /// Which thin stripes a gear card draws, in ship-ability order.
        /// Offense is red, hit points are green, energy is yellow, movement is blue,
        /// gem cap or troop cap is purple.
        /// </summary>
        struct GearCardStripes
        {
            public bool Offense;
            public bool HitPoints;
            public bool Energy;
            public bool Movement;
            public bool GemsOrTroops;
        }

        /// <summary>Writes the purchase level into the left cell of the title row.</summary>
        static void ApplyGearCardLevel(TextMeshProUGUI levelText, int level)
        {
            if (levelText == null)
                return;
            levelText.text = "Lv " + Mathf.Max(1, level);
        }

        /// <summary>
        /// Hides the old footer under the power bar. Level moved to the title row,
        /// and power is the bar itself, so this line stays empty and out of the layout.
        /// </summary>
        static void HideGearCardBottomText(TextMeshProUGUI subline)
        {
            if (subline == null)
                return;
            subline.text = string.Empty;
            LayoutElement layout = subline.GetComponent<LayoutElement>();
            if (layout != null)
            {
                layout.preferredHeight = 0f;
                layout.minHeight = 0f;
                layout.flexibleHeight = 0f;
            }
            if (subline.gameObject.activeSelf)
                subline.gameObject.SetActive(false);
        }

        /// <summary>
        /// One equal slice of the top row. Hidden until ApplyGearCardStripes turns it on.
        /// Flexible width is 1 so the visible slices split the row evenly.
        /// </summary>
        static void CreateGearStripe(Transform parent, string stripeName, Color color)
        {
            var go = new GameObject(stripeName);
            go.transform.SetParent(parent, false);
            var layout = go.AddComponent<LayoutElement>();
            layout.preferredHeight = GearStripeHeight;
            layout.minHeight = GearStripeHeight;
            layout.flexibleHeight = 0f;
            layout.flexibleWidth = 1f;
            layout.minWidth = 0f;
            layout.preferredWidth = 0f;
            var image = go.AddComponent<Image>();
            image.color = color;
            image.raycastTarget = false;
            go.SetActive(false);
        }

        /// <summary>
        /// Paints the top row as one line of equal segments.
        /// Two properties each take half the width. Three each take a third.
        /// The row itself stays one height on every card, so titles stay aligned.
        /// </summary>
        static void ApplyGearCardStripes(GameObject root, GearCardStripes stripes)
        {
            if (root == null)
                return;
            Transform stack = root.transform.Find("CardHeader/AccentStack");
            if (stack == null)
                return;

            SetGearStripe(stack, "Offense", stripes.Offense);
            SetGearStripe(stack, "HitPoints", stripes.HitPoints);
            SetGearStripe(stack, "Energy", stripes.Energy);
            SetGearStripe(stack, "Movement", stripes.Movement);
            SetGearStripe(stack, "Capacity", stripes.GemsOrTroops);

            LayoutElement layout = stack.GetComponent<LayoutElement>();
            if (layout != null)
            {
                layout.preferredHeight = GearStripeHeight;
                layout.minHeight = GearStripeHeight;
                layout.flexibleHeight = 0f;
            }
            if (!stack.gameObject.activeSelf)
                stack.gameObject.SetActive(true);
        }

        /// <summary>Turns one named segment on or off.</summary>
        static int SetGearStripe(Transform stack, string stripeName, bool on)
        {
            Transform stripe = stack.Find(stripeName);
            if (stripe == null)
                return 0;
            if (stripe.gameObject.activeSelf != on)
                stripe.gameObject.SetActive(on);
            return on ? 1 : 0;
        }

        /// <summary>
        /// Offense, hit points, energy, movement, and gem or troop cap from the part's numbers.
        /// A per-level step counts even when the base is zero. The authored category list
        /// counts too, so an engine still gets yellow and a fin still gets blue.
        /// </summary>
        static GearCardStripes StripesForComponent(ShipFamilyComponentEntry entry)
        {
            if (entry == null)
                return default;
            entry.EnsureStatCategories();
            ShipComponentAbilityStats stats = entry.stats;
            bool HasCategory(ShipComponentStatCategory category) =>
                entry.statCategories != null && entry.statCategories.Contains(category);
            return new GearCardStripes
            {
                Offense = HasCategory(ShipComponentStatCategory.Offense)
                    || StatPresent(stats.firePower) || StatPresent(stats.firePowerPerExtraLevel)
                    || StatPresent(stats.bulletSpeed) || StatPresent(stats.bulletSpeedPerExtraLevel)
                    || StatPresent(stats.bulletRange) || StatPresent(stats.bulletRangePerExtraLevel)
                    || StatPresent(stats.fireRate) || StatPresent(stats.fireRatePerExtraLevel)
                    || StatPresent(stats.rammingPower) || StatPresent(stats.rammingPowerPerExtraLevel),
                HitPoints = HasCategory(ShipComponentStatCategory.Health)
                    || StatPresent(stats.healthCap) || StatPresent(stats.healthCapPerExtraLevel),
                Energy = HasCategory(ShipComponentStatCategory.Energy)
                    || StatPresent(stats.energyCap) || StatPresent(stats.energyCapPerExtraLevel)
                    || StatPresent(stats.energyRegen) || StatPresent(stats.energyRegenPerExtraLevel),
                Movement = HasCategory(ShipComponentStatCategory.Movement)
                    || StatPresent(stats.moveSpeed) || StatPresent(stats.moveSpeedPerExtraLevel)
                    || StatPresent(stats.accelerationCap) || StatPresent(stats.accelerationCapPerExtraLevel)
                    || StatPresent(stats.turnSpeed) || StatPresent(stats.turnSpeedPerExtraLevel)
                    || StatPresent(stats.extraSpeedPercent) || StatPresent(stats.extraSpeedPercentPerExtraLevel),
                GemsOrTroops = HasCategory(ShipComponentStatCategory.Capacity)
                    || StatPresent(stats.maxGems) || StatPresent(stats.maxGemsPerExtraLevel)
                    || StatPresent(stats.maxPeople) || StatPresent(stats.maxPeoplePerExtraLevel),
            };
        }

        /// <summary>
        /// Pack stripes follow the numbers in the stat grid.
        /// Fighters and miners deal damage, fly (blue speed), and have hit points.
        /// Shields are hit points only. Rockets and mines deal damage.
        /// </summary>
        static GearCardStripes StripesForPack(StoreItemType item)
        {
            switch (item)
            {
                case StoreItemType.FighterDrone:
                case StoreItemType.MiningDrone:
                    return new GearCardStripes { Offense = true, HitPoints = true, Movement = true };
                case StoreItemType.ShieldDrone:
                    return new GearCardStripes { HitPoints = true };
                case StoreItemType.SmallRockets:
                case StoreItemType.LargeRockets:
                case StoreItemType.SmallMines:
                case StoreItemType.LargeMines:
                    return new GearCardStripes { Offense = true };
                default:
                    return default;
            }
        }

        static bool StatPresent(float value) => Mathf.Abs(value) > 0.0001f;

        /// <summary>
        /// Paints a drone, rocket, or mine with the component card's stat grid and power bar.
        /// The numbers come from that item. The columns and the bar widget do not.
        /// </summary>
        void ApplyPackGearCard(
            TextMeshProUGUI description,
            ShipUpgradeTreePowerBarUI powerBar,
            StoreItemType item,
            int shipLevel,
            string familyId,
            ShipFamilyDefinition family)
        {
            // Fire on fighter/mining cards is the live scale-1 gun, not the moon purchase cap
            // (that cap still sets HP, price, and the Lv badge).
            int liveShipLevel = currentShip != null ? Mathf.Max(1, currentShip.ShipLevel) : Mathf.Max(1, shipLevel);
            int weaponLevel = 0;
            if (EcsGameBridge.TryGetLocalShipState(out ShipState liveShip))
                liveShipLevel = Mathf.Max(1, liveShip.ShipLevel);
            if (EcsGameBridge.TryGetLocalShipAttributeUpgrades(out ShipAttributeUpgradeState attrs))
                weaponLevel = Mathf.Max(0, attrs.FirePower);

            ShipComponentAbilityStats stats = ReadPackGearStats(
                item, shipLevel, liveShipLevel, weaponLevel, family,
                out ShipComponentStoreData.PlainGearStat[] rows, out int rowCount);
            if (description != null)
            {
                description.richText = true;
                description.enableWordWrapping = false;
                description.alignment = TextAlignmentOptions.TopLeft;
                description.overflowMode = TextOverflowModes.Overflow;
                description.maxVisibleLines = 12;
                description.text = ShipComponentStoreData.FormatPlainGearStatGrid(rows, rowCount);
            }

            if (powerBar != null)
            {
                ApplyMoonDockGearPowerBar(
                    powerBar,
                    ShipFamilyPowerScoreBreakdown.FromSummedShipStats(stats),
                    familyId,
                    item.ToString(),
                    shipLevel,
                    compareWithinPartCategory: false);
            }
        }

        /// <summary>
        /// Stat rows and the ability struct that feeds the power bar.
        /// Fighter and mining Fire is a scale-1 family gun at
        /// <paramref name="liveShipLevel"/> and <paramref name="weaponLevel"/>.
        /// Their HP still uses the purchase cap in <paramref name="shipLevel"/>.
        /// Speed is movement (blue). Rocket speed is bullet speed.
        /// Mine fire and blast stay in the grid. The bar only has lanes components use,
        /// so a mine lights no lane unless one of those fields is set.
        /// </summary>
        static ShipComponentAbilityStats ReadPackGearStats(
            StoreItemType item,
            int shipLevel,
            int liveShipLevel,
            int weaponLevel,
            ShipFamilyDefinition family,
            out ShipComponentStoreData.PlainGearStat[] rows,
            out int count)
        {
            // Purchase cap for HP. Live ship level + Fire Power for fighter/mining fire.
            int level = Mathf.Max(1, shipLevel);
            int fireLevel = Mathf.Max(1, liveShipLevel);
            var stats = default(ShipComponentAbilityStats);
            rows = new ShipComponentStoreData.PlainGearStat[4];
            count = 0;

            switch (item)
            {
                case StoreItemType.FighterDrone:
                case StoreItemType.MiningDrone:
                {
                    bool mining = item == StoreItemType.MiningDrone;
                    float fire = StoreItemData.GetCombatDroneDamage(fireLevel, weaponLevel, family);
                    float rate = mining ? DroneSwarmLogic.MiningFireRate : DroneSwarmLogic.FighterFireRate;
                    float speed = mining ? DroneSwarmLogic.MiningBulletSpeed : DroneSwarmLogic.FighterBulletSpeed;
                    float hp = StoreItemData.GetDroneMaxHp(item, level);
                    stats.firePower = fire;
                    stats.fireRate = rate;
                    stats.moveSpeed = speed;
                    stats.healthCap = hp;
                    AddPlainGearStat(rows, ref count, "Fire", fire, 0);
                    AddPlainGearStat(rows, ref count, "Rate", rate, 1);
                    AddPlainGearStat(rows, ref count, "Speed", speed, 6);
                    AddPlainGearStat(rows, ref count, "HP", hp, 2);
                    break;
                }
                case StoreItemType.ShieldDrone:
                {
                    float hp = StoreItemData.GetDroneMaxHp(item, level);
                    stats.healthCap = hp;
                    AddPlainGearStat(rows, ref count, "HP", hp, 2);
                    break;
                }
                case StoreItemType.SmallRockets:
                case StoreItemType.LargeRockets:
                {
                    RocketCatalog.LevelStats rocket = RocketCatalog.Get(level);
                    stats.firePower = rocket.firePower;
                    stats.bulletSpeed = rocket.speed;
                    stats.turnSpeed = rocket.turnSpeedDegreesPerSecond;
                    stats.fireRate = rocket.fireCooldown > 0.05f ? 1f / rocket.fireCooldown : 0f;
                    AddPlainGearStat(rows, ref count, "Fire", rocket.firePower, 0);
                    AddPlainGearStat(rows, ref count, "Speed", rocket.speed, 1);
                    AddPlainGearStat(rows, ref count, "Turn", rocket.turnSpeedDegreesPerSecond, 7);
                    AddPlainGearStat(rows, ref count, "Reload", rocket.fireCooldown, 0);
                    break;
                }
                case StoreItemType.SmallMines:
                case StoreItemType.LargeMines:
                {
                    MineCatalog.LevelStats mine = MineCatalog.Get(level);
                    stats.firePower = mine.firePower;
                    stats.fireRate = mine.deployCooldown > 0.05f ? 1f / mine.deployCooldown : 0f;
                    // Blast is the mine's area. Gear bars have no blast lane, so it
                    // stays in the stat grid. Fire uses the same empty gear slot as
                    // a component's fire power.
                    AddPlainGearStat(rows, ref count, "Fire", mine.firePower, 0);
                    AddPlainGearStat(rows, ref count, "Blast", mine.blastRadius, 0);
                    AddPlainGearStat(rows, ref count, "Reload", mine.deployCooldown, 0);
                    break;
                }
            }

            return stats;
        }

        /// <summary>Appends one stat row. Kept out of a local function so the out-array stays legal.</summary>
        static void AddPlainGearStat(
            ShipComponentStoreData.PlainGearStat[] rows,
            ref int count,
            string label,
            float value,
            int colorIndex)
        {
            rows[count++] = new ShipComponentStoreData.PlainGearStat
            {
                Label = label,
                Value = value,
                ColorIndex = colorIndex
            };
        }

        /// <summary>
        /// Bullet type under the drone title, same caption slot weapon cards use.
        /// Fighter and mining drones only. Shields, rockets, and mines leave it blank.
        /// </summary>
        static void ApplyDroneBulletTypeCaption(
            TextMeshProUGUI label,
            StoreItemType item,
            ShipFamilyDefinition family)
        {
            string typeName = string.Empty;
            if (StoreItemData.IsLeveledCombatDrone(item))
                typeName = BulletBankProfileUtility.FormatFamilyBulletTypeName(
                    family, ResolveStoreFamilyBulletBankIndex());
            ApplyGearUnderTitleCaption(label, typeName);
        }

        /// <summary>
        /// Owned component glance. Line one is the world it was bought at, and for
        /// guns also the bullet type that world stamped (Fireballs, Laserbolt, …).
        /// Line two stays level and power. Engines and other non-guns omit the type.
        /// </summary>
        static string FormatEquippedComponentMeta(
            ShipFamilyComponentEntry entry,
            ShipFamilyDefinition family,
            int shipLevel,
            float power,
            int sourceBank,
            string planetName)
        {
            int level = Mathf.Max(1, shipLevel);
            // --- Gun type only on weapon parts ---
            // [TITAN-ORBIT] An engine from Kryos is still just Kryos. A gun from Kryos
            // is "Kryos · Fireballs" because that planet's roll is what the barrel fires.
            string typeName = entry != null && ShipComponentAbilityStats.IsWeaponComponent(entry.componentId)
                ? BulletBankProfileUtility.FormatComponentBulletTypeName(entry, family, sourceBank)
                : string.Empty;
            string origin = FormatLoadoutOriginLine(planetName, typeName);
            return JoinOriginAndStats(origin, $"Lv {level} · PWR {power:F0}");
        }

        /// <summary>
        /// Half the gems this equipped row cost, shown on the owned gear card so the
        /// × button reads as a sell-back. Uses the stamped purchase price when present.
        /// </summary>
        static string FormatEquippedGearSellBack(in EquippedEquipmentEntry entry)
        {
            // --- Paid amount ---
            // Stamped free-gear buys stay 0. Older rows without a stamp fall back to catalog.
            float paid = GearSellBackLogic.ResolvePaidGems(
                entry.paidGemsStamped,
                entry.paidGems,
                entry.ItemType,
                entry.ComponentId,
                entry.itemLevel);
            return GearSellBackLogic.FormatSellBackCaption(GearSellBackLogic.RefundGems(paid));
        }

        /// <summary>
        /// Appends the sell-back caption to a loadout stats line, e.g. <c>Lv 3 · PWR 40 · Sell 100g</c>.
        /// </summary>
        static string AppendSellBackCaption(string statsLine, in EquippedEquipmentEntry entry)
        {
            string sell = FormatEquippedGearSellBack(entry);
            if (string.IsNullOrEmpty(statsLine))
                return sell;
            return statsLine + " · " + sell;
        }

        /// <summary>
        /// Adds the sell-back caption onto the second line of a two-line loadout meta
        /// string from <see cref="FormatEquippedComponentMeta"/>.
        /// </summary>
        static string AppendSellBackToMeta(string meta, in EquippedEquipmentEntry entry)
        {
            if (string.IsNullOrEmpty(meta))
                return FormatEquippedGearSellBack(entry);

            int breakAt = meta.LastIndexOf('\n');
            if (breakAt < 0)
                return AppendSellBackCaption(meta, entry);

            string origin = meta.Substring(0, breakAt);
            string stats = meta.Substring(breakAt + 1);
            return JoinOriginAndStats(origin, AppendSellBackCaption(stats, entry));
        }

        /// <summary>
        /// First glance line on an owned loadout card: planet name, and when the row
        /// fires a planet gun, that bullet type after a middle dot.
        /// Either half may be missing (older gear, or a non-weapon).
        /// </summary>
        /// <param name="planetName">World name (Helios, Aetheris, …), or empty.</param>
        /// <param name="bulletTypeName">Bank category (Fireballs, Rift, …), or empty.</param>
        static string FormatLoadoutOriginLine(string planetName, string bulletTypeName)
        {
            bool hasPlanet = !string.IsNullOrEmpty(planetName);
            bool hasBullet = !string.IsNullOrEmpty(bulletTypeName);
            if (hasPlanet && hasBullet)
                return planetName + " · " + bulletTypeName;
            if (hasPlanet)
                return planetName;
            return bulletTypeName ?? string.Empty;
        }

        /// <summary>
        /// Stacks the origin line over the existing stats line. A missing origin
        /// leaves the stats alone so older rows still read as they did before.
        /// </summary>
        static string JoinOriginAndStats(string originLine, string statsLine)
        {
            if (string.IsNullOrEmpty(originLine))
                return statsLine ?? string.Empty;
            if (string.IsNullOrEmpty(statsLine))
                return originLine;
            return originLine + "\n" + statsLine;
        }

        /// <summary>
        /// World name for one equipped row. The purchase stamp wins. When it is 0
        /// (gear bought before <c>SourcePlanetId</c>), a unique family-and-gun match
        /// in the live planet cache is used. Two planets that share both stay unnamed.
        /// </summary>
        static string ResolveEquippedGearPlanetName(
            EquippedEquipmentEntry entry,
            ShipFamilyDefinition componentOrHullFamily)
        {
            int planetId = entry.sourcePlanetId;
            if (planetId <= 0)
                planetId = TryInferUniqueSourcePlanetId(entry, componentOrHullFamily);
            return ResolveGearSourcePlanetName(planetId);
        }

        /// <summary>
        /// Best-effort planet id for a row that has no <c>SourcePlanetId</c>.
        /// Drones use the <c>DroneFam</c> stamp. Ship parts use their catalog family
        /// plus the purchase bullet-bank stamp. Returns 0 when the pair is missing
        /// or more than one cached planet fits.
        /// </summary>
        static int TryInferUniqueSourcePlanetId(
            EquippedEquipmentEntry entry,
            ShipFamilyDefinition componentOrHullFamily)
        {
            // --- Drones already carry family + gun ---
            if (StoreItemData.IsDrone(entry.ItemType)
                && BulletBankProfileUtility.TryParseDroneSource(
                    entry.ComponentId, out int droneFamily, out int droneBank)
                && droneBank >= 0
                && EcsGameBridge.TryFindUniquePlanetForFamilyAndBank(
                    droneFamily, droneBank, out int dronePlanetId))
                return dronePlanetId;

            // --- Weapons and engines: family of the part + stamped gun ---
            if (!entry.IsShipComponent || entry.stampedBulletBankPlusOne <= 0)
                return 0;

            int familyIndex = FindComponentFamilyConfigIndex(componentOrHullFamily);
            if (familyIndex < 0)
                return 0;

            int bank = entry.stampedBulletBankPlusOne - 1;
            return EcsGameBridge.TryFindUniquePlanetForFamilyAndBank(familyIndex, bank, out int partPlanetId)
                ? partPlanetId
                : 0;
        }

        /// <summary>
        /// PlanetShipFamilyConfig list index for a component's source family, or −1.
        /// Reference match first, then family id, same walk the gun resolver uses.
        /// </summary>
        static int FindComponentFamilyConfigIndex(ShipFamilyDefinition componentFamily)
        {
            if (componentFamily == null)
                return -1;

            var config = PlanetShipFamilyConfig.LoadDefault();
            if (config?.families == null)
                return -1;

            for (int i = 0; i < config.families.Count; i++)
            {
                var candidate = config.families[i]?.shipFamilyDefinition;
                if (candidate == null)
                    continue;
                if (candidate == componentFamily)
                    return i;
                if (!string.IsNullOrEmpty(candidate.familyId)
                    && string.Equals(candidate.familyId, componentFamily.familyId, StringComparison.Ordinal))
                    return i;
            }

            return -1;
        }

        /// <summary>
        /// Player-facing world name for a planet id. Live <c>PlanetState</c> supplies
        /// the home flag and family index so a designer <c>planetName</c> override wins.
        /// If that body is not in the ghost set, the name is still deterministic from
        /// the id (homes under 100, neutrals from 100 up).
        /// </summary>
        internal static string ResolveGearSourcePlanetName(int planetId)
        {
            if (planetId <= 0)
                return string.Empty;

            // --- Home vs neutral when the ghost is missing ---
            bool isHome = planetId < PlanetDisplayNames.NeutralPlanetIdBase;
            int familyIndex = -1;
            if (EcsGameBridge.TryGetPlanetStateByPlanetId(planetId, out PlanetState state))
            {
                isHome = state.IsHomePlanet;
                familyIndex = state.ShipFamilyConfigIndex;
            }

            var config = PlanetShipFamilyConfig.LoadDefault();
            if (config != null)
                return config.GetPlanetDisplayName(planetId, isHome, familyIndex);

            return PlanetDisplayNames.Resolve(planetId, isHome);
        }

        /// <summary>
        /// Bullet-type caption for a fighter or mining drone. Shield drones, rockets,
        /// and mines return empty — they do not fire that planet's gun.
        /// Uses the <c>DroneFam</c> purchase stamp, which is the bank the swarm actually fires.
        /// </summary>
        static string ResolveDroneBulletTypeName(
            EquippedEquipmentEntry entry,
            ShipFamilyDefinition hullFamily)
        {
            if (!StoreItemData.IsLeveledCombatDrone(entry.ItemType))
                return string.Empty;

            int bank = BulletBankProfileUtility.ResolveBankIndexForDrone(entry.ComponentId, hullFamily);
            return BulletBankProfileUtility.FormatBankCategoryName(bank);
        }

        /// <summary>
        /// Gun the family sold at this moon uses. Homes stay Laserbolt; neutrals use
        /// the planet's rolled <c>PlanetState.BulletBankIndex</c>. −1 falls back to
        /// the family asset default.
        /// </summary>
        static int ResolveStoreFamilyBulletBankIndex()
        {
            return EcsGameBridge.ResolvePlanetFamilyBulletBankIndex(OrbitStationEcsContext.StorePlanetId);
        }

        /// <summary>
        /// Gun the docked hull actually fires. Prefers the ghosted hull stamp so gear
        /// bought at another world still previews that planet's type.
        /// </summary>
        static int ResolveEquippedFamilyBulletBankIndex()
        {
            if (EcsGameBridge.TryGetLocalShipState(out ShipState ship))
                return PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(ship.HullBulletBankIndex);
            return ResolveStoreFamilyBulletBankIndex();
        }

        /// <summary>
        /// Catalog row for an equipped part. Current hull family first, then any
        /// family — a Cosmic Shark gun bought on an Astro Eagle hull still resolves.
        /// </summary>
        static bool TryResolveEquippedComponent(
            string componentId,
            ShipFamilyDefinition hullFamily,
            out ShipFamilyComponentEntry entry,
            out ShipFamilyDefinition family)
        {
            entry = null;
            family = hullFamily;
            if (string.IsNullOrWhiteSpace(componentId))
                return false;
            if (hullFamily != null && hullFamily.TryGetComponentEntry(componentId, out entry) && entry != null)
                return true;
            return BulletBankProfileUtility.TryFindComponentInAnyFamily(
                componentId, out entry, out family, out _);
        }

        /// <summary>
        /// Gun on an owned weapon card. The purchase stamp wins — that is the moon
        /// you bought at (Ring stays Ring even when another world of the same family
        /// rolled Fireballs). Older gear with no stamp still walks that family's planet.
        /// </summary>
        static int ResolveEquippedComponentBulletBank(
            EquippedEquipmentEntry entry,
            ShipFamilyDefinition componentFamily)
        {
            if (entry.stampedBulletBankPlusOne > 0)
            {
                return PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(
                    entry.stampedBulletBankPlusOne - 1);
            }

            return ResolveComponentSourceBulletBankIndex(componentFamily);
        }

        /// <summary>
        /// Gun stamped on the planet that rolled <paramref name="componentFamily"/> this match.
        /// Hull stamp is the fallback when that world is unknown. Prefer
        /// <see cref="ResolveEquippedComponentBulletBank"/> for a row that already has a purchase stamp.
        /// </summary>
        static int ResolveComponentSourceBulletBankIndex(ShipFamilyDefinition componentFamily)
        {
            if (componentFamily == null)
                return ResolveEquippedFamilyBulletBankIndex();

            var config = PlanetShipFamilyConfig.LoadDefault();
            if (config?.families != null)
            {
                for (int i = 0; i < config.families.Count; i++)
                {
                    var candidate = config.families[i]?.shipFamilyDefinition;
                    if (candidate == null)
                        continue;
                    if (candidate != componentFamily
                        && (string.IsNullOrEmpty(candidate.familyId)
                            || !string.Equals(candidate.familyId, componentFamily.familyId, StringComparison.Ordinal)))
                        continue;
                    int planetBank = EcsGameBridge.ResolvePlanetBulletBankForFamilyConfigIndex(i);
                    if (planetBank >= 0)
                        return planetBank;
                    break;
                }
            }

            return ResolveEquippedFamilyBulletBankIndex();
        }

        /// <summary>
        /// Puts the gear card back on the standard dock colours: navy plate, ice frame,
        /// white title, category accent. Primary and Extra are words under the title,
        /// not a second paint of the card.
        /// </summary>
        private static void RestoreMoonDockEquipmentCardColors(
            GameObject root,
            Image bgImage,
            TextMeshProUGUI title,
            bool canBuy,
            Color categoryAccent)
        {
            float alpha = canBuy ? 0.98f : 0.72f;
            if (bgImage != null)
            {
                bgImage.color = new Color(
                    MoonDockEquipmentCardBg.r,
                    MoonDockEquipmentCardBg.g,
                    MoonDockEquipmentCardBg.b,
                    alpha);
            }

            if (title != null)
                title.color = Color.white;
            if (root == null)
                return;

            Outline outline = root.GetComponent<Outline>();
            if (outline != null)
                outline.effectColor = MoonDockStoreCardFrameColor;

            // Property stripes keep their own colors. categoryAccent is the old single bar.
            _ = categoryAccent;

            Transform plateTransform = root.transform.Find("DescriptionPlate");
            if (plateTransform != null)
            {
                Image plateImage = plateTransform.GetComponent<Image>();
                if (plateImage != null)
                    plateImage.color = MoonDockEquipmentStatsFooterBg;
            }
        }

        /// <summary>
        /// Caption under the part name. Primary is a part that would beat the best of its
        /// type already on the ship. Extra is every other piece, including one already owned.
        /// Weapons use this same line for the bullet type instead.
        /// </summary>
        private static void ApplyGearRoleLabel(
            TextMeshProUGUI label,
            ShipComponentStackAggregation.GearCardRole role)
        {
            string text = role == ShipComponentStackAggregation.GearCardRole.Primary
                ? "Primary"
                : role == ShipComponentStackAggregation.GearCardRole.Each
                    ? "Extra"
                    : string.Empty;
            ApplyGearUnderTitleCaption(label, text);
        }

        /// <summary>
        /// Centers one short line under the part name.
        /// Weapons and combat drones pass the bullet type. Other parts pass Primary or Extra.
        /// A blank line still keeps <see cref="GearCaptionHeight"/> so cards without a caption
        /// stay aligned with cards that have one.
        /// </summary>
        static void ApplyGearUnderTitleCaption(TextMeshProUGUI label, string text)
        {
            if (label == null)
                return;

            label.text = text ?? string.Empty;
            label.alignment = TextAlignmentOptions.Center;
            label.enableWordWrapping = false;
            if (!label.gameObject.activeSelf)
                label.gameObject.SetActive(true);

            LayoutElement layout = label.GetComponent<LayoutElement>();
            if (layout != null)
            {
                layout.preferredHeight = GearCaptionHeight;
                layout.minHeight = GearCaptionHeight;
                layout.flexibleHeight = 0f;
                layout.flexibleWidth = 1f;
            }
        }

        /// <summary>
        /// The owned primary of this card’s type, for the OLD column of an upgrade.
        /// <paramref name="adjusted"/> is its post-bonus total, including the prefab scale
        /// of a hull part.
        /// </summary>
        private static void ResolveOldPrimary(
            ShipFamilyComponentEntry entry,
            int shipLevel,
            ShipFamilyDefinition family,
            int bankIndex,
            out bool hasDisplaced,
            out ShipComponentAbilityStats adjusted)
        {
            hasDisplaced = false;
            adjusted = default;
            if (entry == null
                || !GearStorePrimaryContext.TryGetOwnedPrimary(
                    entry, out string oldId, out ShipComponentAbilityStats raw, out ShipFamilySpecialBonuses fleet))
                return;

            ShipFamilyComponentEntry oldEntry = null;
            if (family == null || !family.TryGetComponentEntry(oldId, out oldEntry) || oldEntry == null)
                GearStorePrimaryContext.TryGetHullComponentEntry(oldId, out oldEntry);

            adjusted = ShipComponentStoreData.GetDisplayedAdjustedStats(
                raw, shipLevel, oldId, fleet, oldEntry, family, bankIndex);
            hasDisplaced = true;
        }

        private static string BuildMoonDockComponentStatRichText(
            ShipFamilyComponentEntry entry,
            int shipLevel,
            ShipFamilyDefinition family,
            int maxLines = 14,
            int planetOrHullBankIndex = -1,
            ShipComponentStackAggregation.GearCardRole role = ShipComponentStackAggregation.GearCardRole.Unclassified,
            bool hasDisplacedPrimary = false,
            ShipComponentAbilityStats displacedAdjusted = default)
        {
            // [TITAN-ORBIT] Compact Extra Level list (family muls already baked into the numbers).
            // BEST keeps the full part. EACH prints PerExtra × ship level after the moon roll.
            // Primary OLD is always shown. DLTA is the post-bonus total minus that old value.
            return ShipComponentStoreData.BuildAbilityDescriptionRichText(
                entry, shipLevel, family, maxLines, planetOrHullBankIndex, role,
                hasDisplacedPrimary, displacedAdjusted,
                includeBulletTypeLine: false);
        }

        /// <summary>
        /// Paints a component card's stat block as a VAL / BONUS / FINAL grid.
        /// BEST and EACH replace the STAT header so a row of cards reads at a glance.
        /// Word wrap stays off so a stat name cannot push the columns onto the next line.
        /// Called when the card is built and again whenever the dock refreshes prices.
        /// </summary>
        private static void ApplyEquipmentCardAbilityDescription(
            TextMeshProUGUI descriptionTmp,
            ShipFamilyComponentEntry entry,
            int shipLevel,
            ShipFamilyDefinition family = null,
            ShipComponentStackAggregation.GearCardRole role = ShipComponentStackAggregation.GearCardRole.Unclassified,
            bool hasDisplacedPrimary = false,
            ShipComponentAbilityStats displacedAdjusted = default)
        {
            if (descriptionTmp == null)
                return;

            // [UNITY] Left edge is the STAT column. Centered text would slide every <pos> stop.
            descriptionTmp.richText = true;
            descriptionTmp.enableWordWrapping = false;
            descriptionTmp.alignment = TextAlignmentOptions.TopLeft;
            descriptionTmp.overflowMode = TextOverflowModes.Overflow;
            descriptionTmp.maxVisibleLines = 24;
            descriptionTmp.text = entry != null
                ? BuildMoonDockComponentStatRichText(
                    entry, shipLevel, family, planetOrHullBankIndex: ResolveStoreFamilyBulletBankIndex(), role: role,
                    hasDisplacedPrimary: hasDisplacedPrimary, displacedAdjusted: displacedAdjusted)
                : string.Empty;
            descriptionTmp.ForceMeshUpdate(true);

            RectTransform descriptionRt = descriptionTmp.rectTransform;
            if (descriptionRt != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(descriptionRt);
                Transform layoutRoot = descriptionRt.parent;
                if (layoutRoot is RectTransform parentRt)
                    LayoutRebuilder.ForceRebuildLayoutImmediate(parentRt);
            }
        }

        private void CreateMoonDockEquipmentItemTile(
            Transform parent,
            string tileName,
            Color tileColor,
            Color accentColor,
            string actionLabel,
            bool includePowerBar,
            bool includeRoleLabel,
            out GameObject root,
            out Image accentImage,
            out Image bgImage,
            out Image iconImage,
            out TextMeshProUGUI iconGlyphText,
            out TextMeshProUGUI titleText,
            out TextMeshProUGUI roleText,
            out TextMeshProUGUI descriptionText,
            out TextMeshProUGUI sublineText,
            out ShipUpgradeTreePowerBarUI powerBar,
            out Button actionButton,
            out Image actionButtonImage)
        {
            powerBar = null;
            roleText = null;
            float cardHeight = MoonDockEquipmentCardHeight;

            root = new GameObject(tileName);
            root.transform.SetParent(parent, false);
            var cardLe = root.AddComponent<LayoutElement>();
            cardLe.flexibleWidth = 0f;
            cardLe.flexibleHeight = 0f;
            cardLe.minWidth = MoonDockStoreTileMinWidth;
            cardLe.preferredWidth = MoonDockStoreTileMinWidth;
            cardLe.preferredHeight = cardHeight;
            cardLe.minHeight = cardHeight;

            bgImage = root.AddComponent<Image>();
            bgImage.color = tileColor;
            bgImage.raycastTarget = false;
            var cardOutline = root.AddComponent<Outline>();
            cardOutline.effectColor = MoonDockStoreCardFrameColor;
            cardOutline.effectDistance = new Vector2(1f, 1f);

            var cardVlg = root.AddComponent<VerticalLayoutGroup>();
            cardVlg.spacing = 4f;
            cardVlg.padding = new RectOffset(4, 4, 6, 4);
            cardVlg.childAlignment = TextAnchor.UpperCenter;
            cardVlg.childControlWidth = true;
            cardVlg.childControlHeight = true;
            cardVlg.childForceExpandWidth = true;
            // Preferred heights only. Stretching leftover cell space made the top line,
            // the title, and the gaps grow differently on cards that omit the power bar.
            cardVlg.childForceExpandHeight = false;

            // Color bar, title, and Primary / Extra / bullet type. Tight spacing so this
            // block stays short. The page's side padding is unchanged.
            var headerGo = new GameObject("CardHeader");
            headerGo.transform.SetParent(root.transform, false);
            var headerLe = headerGo.AddComponent<LayoutElement>();
            headerLe.flexibleHeight = 0f;
            headerLe.flexibleWidth = 1f;
            var headerVlg = headerGo.AddComponent<VerticalLayoutGroup>();
            headerVlg.spacing = GearHeaderSpacing;
            headerVlg.padding = new RectOffset(0, 0, 0, 0);
            headerVlg.childAlignment = TextAnchor.UpperCenter;
            headerVlg.childControlWidth = true;
            headerVlg.childControlHeight = true;
            headerVlg.childForceExpandWidth = true;
            headerVlg.childForceExpandHeight = false;

            // One row of property segments. Visible slices share the width equally.
            var stackGo = new GameObject("AccentStack");
            stackGo.transform.SetParent(headerGo.transform, false);
            var stackLe = stackGo.AddComponent<LayoutElement>();
            stackLe.preferredHeight = GearStripeHeight;
            stackLe.minHeight = GearStripeHeight;
            stackLe.flexibleHeight = 0f;
            var stackHlg = stackGo.AddComponent<HorizontalLayoutGroup>();
            stackHlg.spacing = GearStripeGap;
            stackHlg.padding = new RectOffset(0, 0, 0, 0);
            stackHlg.childAlignment = TextAnchor.MiddleLeft;
            stackHlg.childControlWidth = true;
            stackHlg.childControlHeight = true;
            stackHlg.childForceExpandWidth = true;
            stackHlg.childForceExpandHeight = true;
            CreateGearStripe(stackGo.transform, "Offense", ShipStatPalette.Offense);
            CreateGearStripe(stackGo.transform, "HitPoints", ShipStatPalette.Defense);
            CreateGearStripe(stackGo.transform, "Energy", ShipStatPalette.Energy);
            CreateGearStripe(stackGo.transform, "Movement", ShipStatPalette.Mobility);
            CreateGearStripe(stackGo.transform, "Capacity", ShipStatPalette.Capacity);
            accentImage = null;
            _ = accentColor;

            // Level stays at the left. An equal spacer on the right lets the name sit
            // on the card's center instead of sliding toward the level.
            var titleRowGo = new GameObject("TitleRow");
            titleRowGo.transform.SetParent(headerGo.transform, false);
            var titleRowLe = titleRowGo.AddComponent<LayoutElement>();
            titleRowLe.preferredHeight = 20f;
            titleRowLe.minHeight = 16f;
            titleRowLe.flexibleHeight = 0f;
            var titleRowHlg = titleRowGo.AddComponent<HorizontalLayoutGroup>();
            titleRowHlg.spacing = 4f;
            titleRowHlg.childAlignment = TextAnchor.MiddleCenter;
            titleRowHlg.childControlWidth = true;
            titleRowHlg.childControlHeight = true;
            titleRowHlg.childForceExpandWidth = false;
            titleRowHlg.childForceExpandHeight = false;

            var levelGo = new GameObject("Level");
            levelGo.transform.SetParent(titleRowGo.transform, false);
            var levelLe = levelGo.AddComponent<LayoutElement>();
            levelLe.preferredWidth = GearTitleSideWidth;
            levelLe.minWidth = GearTitleSideWidth;
            levelLe.flexibleWidth = 0f;
            levelLe.preferredHeight = 16f;
            levelLe.minHeight = 14f;
            var levelText = levelGo.AddComponent<TextMeshProUGUI>();
            levelText.fontSize = 8f;
            levelText.fontStyle = FontStyles.Bold;
            levelText.alignment = TextAlignmentOptions.MidlineLeft;
            levelText.color = new Color(0.78f, 0.86f, 0.98f, 0.95f);
            levelText.enableWordWrapping = false;
            levelText.overflowMode = TextOverflowModes.Overflow;
            levelText.raycastTarget = false;
            if (fontAsset != null) levelText.font = fontAsset;

            var titleGo = new GameObject("Title");
            titleGo.transform.SetParent(titleRowGo.transform, false);
            var titleLe = titleGo.AddComponent<LayoutElement>();
            titleLe.flexibleWidth = 1f;
            titleLe.preferredHeight = 20f;
            titleLe.minHeight = 16f;
            titleText = titleGo.AddComponent<TextMeshProUGUI>();
            titleText.fontSize = 9.5f;
            titleText.fontStyle = FontStyles.Bold;
            titleText.alignment = TextAlignmentOptions.Center;
            titleText.color = Color.white;
            titleText.enableWordWrapping = true;
            titleText.lineSpacing = -8f;
            titleText.overflowMode = TextOverflowModes.Ellipsis;
            titleText.maxVisibleLines = 2;
            titleText.raycastTarget = false;
            if (fontAsset != null) titleText.font = fontAsset;

            var titleBalanceGo = new GameObject("TitleBalance");
            titleBalanceGo.transform.SetParent(titleRowGo.transform, false);
            var titleBalanceLe = titleBalanceGo.AddComponent<LayoutElement>();
            titleBalanceLe.preferredWidth = GearTitleSideWidth;
            titleBalanceLe.minWidth = GearTitleSideWidth;
            titleBalanceLe.flexibleWidth = 0f;
            titleBalanceLe.preferredHeight = 16f;
            titleBalanceLe.minHeight = 14f;

            if (includeRoleLabel)
            {
                // Always the same height. Shield drones, rockets, and mines leave the text blank.
                var roleGo = new GameObject("Role");
                roleGo.transform.SetParent(headerGo.transform, false);
                var roleLe = roleGo.AddComponent<LayoutElement>();
                roleLe.preferredHeight = GearCaptionHeight;
                roleLe.minHeight = GearCaptionHeight;
                roleLe.flexibleHeight = 0f;
                roleLe.flexibleWidth = 1f;
                roleText = roleGo.AddComponent<TextMeshProUGUI>();
                roleText.fontSize = 8f;
                roleText.fontStyle = FontStyles.Bold;
                roleText.alignment = TextAlignmentOptions.Center;
                roleText.enableWordWrapping = false;
                roleText.color = new Color(0.82f, 0.86f, 0.94f, 0.92f);
                roleText.overflowMode = TextOverflowModes.Ellipsis;
                roleText.raycastTarget = false;
                if (fontAsset != null) roleText.font = fontAsset;
            }

            var iconGo = new GameObject("Icon");
            iconGo.transform.SetParent(root.transform, false);
            var iconLe = iconGo.AddComponent<LayoutElement>();
            iconLe.flexibleHeight = 0f;
            iconLe.minHeight = MoonDockEquipmentIconMinHeight;
            iconLe.preferredHeight = MoonDockEquipmentIconHeight;
            iconImage = iconGo.AddComponent<Image>();
            iconImage.color = new Color(1f, 1f, 1f, 0f);
            iconImage.preserveAspect = true;
            iconImage.raycastTarget = false;

            var glyphGo = new GameObject("Glyph");
            glyphGo.transform.SetParent(iconImage.transform, false);
            var glyphRt = glyphGo.AddComponent<RectTransform>();
            glyphRt.anchorMin = Vector2.zero;
            glyphRt.anchorMax = Vector2.one;
            glyphRt.offsetMin = Vector2.zero;
            glyphRt.offsetMax = Vector2.zero;
            iconGlyphText = glyphGo.AddComponent<TextMeshProUGUI>();
            iconGlyphText.fontSize = 28f;
            iconGlyphText.alignment = TextAlignmentOptions.Center;
            iconGlyphText.color = new Color(1f, 1f, 1f, 0.95f);
            iconGlyphText.raycastTarget = false;
            if (fontAsset != null) iconGlyphText.font = fontAsset;

            var descPlateGo = new GameObject("DescriptionPlate");
            descPlateGo.transform.SetParent(root.transform, false);
            var descPlateLe = descPlateGo.AddComponent<LayoutElement>();
            descPlateLe.flexibleHeight = 0f;
            descPlateLe.minHeight = MoonDockEquipmentAbilityAreaMinHeight + 8f;
            descPlateLe.preferredHeight = MoonDockEquipmentAbilityAreaMinHeight + 8f;
            var descPlateBg = descPlateGo.AddComponent<Image>();
            descPlateBg.color = MoonDockEquipmentStatsFooterBg;
            descPlateBg.raycastTarget = false;
            // [UNITY] Clip the stat grid to this plate so a wide FINAL column cannot paint onto the next card.
            descPlateGo.AddComponent<RectMask2D>();
            var descPlateVlg = descPlateGo.AddComponent<VerticalLayoutGroup>();
            descPlateVlg.padding = new RectOffset(4, 4, 4, 4);
            descPlateVlg.spacing = 0f;
            descPlateVlg.childAlignment = TextAnchor.UpperCenter;
            descPlateVlg.childControlWidth = true;
            descPlateVlg.childControlHeight = true;
            descPlateVlg.childForceExpandWidth = true;
            descPlateVlg.childForceExpandHeight = false;

            var descriptionGo = new GameObject("Description");
            descriptionGo.transform.SetParent(descPlateGo.transform, false);
            var descriptionLe = descriptionGo.AddComponent<LayoutElement>();
            descriptionLe.flexibleHeight = 0f;
            descriptionLe.minHeight = MoonDockEquipmentAbilityAreaMinHeight;
            descriptionLe.preferredHeight = MoonDockEquipmentAbilityAreaMinHeight;
            descriptionText = descriptionGo.AddComponent<TextMeshProUGUI>();
            descriptionText.fontSize = MoonDockEquipmentAbilityFontSize;
            descriptionText.alignment = TextAlignmentOptions.Top;
            descriptionText.color = new Color(0.92f, 0.95f, 1f, 0.92f);
            descriptionText.enableWordWrapping = true;
            descriptionText.richText = true;
            descriptionText.overflowMode = TextOverflowModes.Overflow;
            descriptionText.maxVisibleLines = 20;
            descriptionText.raycastTarget = false;
            EnsureMoonDockTmpFont(descriptionText);

            if (includePowerBar)
            {
                powerBar = ShipUpgradeTreePowerBarUI.CreateInTrack(
                    root.transform,
                    MoonDockEquipmentPowerBarTrackBg,
                    MoonDockEquipmentPowerBarHeight,
                    MoonDockEquipmentPowerBarPairGap,
                    Mathf.Max(40f, MoonDockStoreTileMinWidth - 10f));
            }

            var sublineGo = new GameObject("Subline");
            sublineGo.transform.SetParent(root.transform, false);
            sublineGo.SetActive(false);
            var sublineLe = sublineGo.AddComponent<LayoutElement>();
            sublineLe.preferredHeight = 0f;
            sublineLe.minHeight = 0f;
            sublineLe.flexibleHeight = 0f;
            sublineText = sublineGo.AddComponent<TextMeshProUGUI>();
            sublineText.fontSize = 9f;
            sublineText.fontStyle = FontStyles.Bold;
            sublineText.alignment = TextAlignmentOptions.Center;
            sublineText.color = new Color(1f, 1f, 1f, 0.82f);
            sublineText.overflowMode = TextOverflowModes.Ellipsis;
            sublineText.raycastTarget = false;
            if (fontAsset != null) sublineText.font = fontAsset;

            var actionGo = new GameObject("Action");
            actionGo.transform.SetParent(root.transform, false);
            var actionLe = actionGo.AddComponent<LayoutElement>();
            actionLe.preferredHeight = 22f;
            actionLe.minHeight = 20f;
            actionButtonImage = actionGo.AddComponent<Image>();
            actionButtonImage.color = MoonDockItemTileButtonIdle;
            if (buttonSprite != null)
            {
                actionButtonImage.sprite = buttonSprite;
                actionButtonImage.type = Image.Type.Sliced;
            }
            actionButton = actionGo.AddComponent<Button>();
            actionButton.targetGraphic = actionButtonImage;
            var actionLabelGo = new GameObject("Label");
            actionLabelGo.transform.SetParent(actionGo.transform, false);
            var actionLabelRt = actionLabelGo.AddComponent<RectTransform>();
            actionLabelRt.anchorMin = Vector2.zero;
            actionLabelRt.anchorMax = Vector2.one;
            actionLabelRt.offsetMin = new Vector2(2f, 1f);
            actionLabelRt.offsetMax = new Vector2(-2f, -1f);
            var actionLabelTmp = actionLabelGo.AddComponent<TextMeshProUGUI>();
            actionLabelTmp.text = actionLabel;
            actionLabelTmp.fontSize = 10f;
            actionLabelTmp.fontStyle = FontStyles.Bold;
            actionLabelTmp.alignment = TextAlignmentOptions.Center;
            actionLabelTmp.color = Color.white;
            actionLabelTmp.raycastTarget = false;
            if (fontAsset != null) actionLabelTmp.font = fontAsset;
        }

        private static Color GetEquipmentSlotColor(StoreItemType itemType)
        {
            if (StoreItemData.IsShipComponent(itemType))
                return new Color(0.18f, 0.28f, 0.42f, 0.95f);
            return ShipAbilityCategoryColors.GetPowerBreakdownStatColorForHud(
                StoreItemData.GetAbilityColorStatIndex(itemType));
        }

        private static Color GetEquipmentSlotColor(ShipFamilyComponentEntry entry)
        {
            return ShipAbilityCategoryColors.GetPowerBreakdownStatColorForHud(
                ShipComponentStoreData.GetAbilityColorStatIndex(entry));
        }

        private static Color GetEquipmentSlotBorderColor(StoreItemType itemType)
        {
            Color c = GetEquipmentSlotColor(itemType);
            return new Color(Mathf.Min(1f, c.r + 0.12f), Mathf.Min(1f, c.g + 0.12f), Mathf.Min(1f, c.b + 0.12f), 0.95f);
        }

        private static Color GetEquipmentSlotBorderColor(ShipFamilyComponentEntry entry)
        {
            Color c = GetEquipmentSlotColor(entry);
            return new Color(Mathf.Min(1f, c.r + 0.12f), Mathf.Min(1f, c.g + 0.12f), Mathf.Min(1f, c.b + 0.12f), 0.95f);
        }

        private static int CountSupportItem(Starship ship, StoreItemType item)
        {
            if (ship == null)
                return 0;

            int total = 0;
            var equipment = ship.EquippedEquipment;
            for (int i = 0; i < equipment.Count; i++)
            {
                if (equipment[i].ItemType != item)
                    continue;
                total += StoreItemData.IsDrone(item) ? 1 : Mathf.Max(1, equipment[i].remainingCharges);
            }
            return total;
        }

        private void OnBuySupportItem(StoreItemType item)
        {
            if (!PrepareStorePurchase())
                return;
            if (currentShip == null || HomePlanetStoreSystem.Instance == null)
            {
                MoonOrbitClientState.SetStoreMessage("Store is not ready.");
                return;
            }
            if (StoreItemData.IsShipComponent(item))
                return;
            if (OrbitStationEcsContext.UseEcsStoreRpc)
            {
                if (!EnsureEcsHomePlanetId())
                {
                    MoonOrbitClientState.SetStoreMessage("Home planet not found.");
                    return;
                }
                HomePlanetStoreSystem.Instance.PurchaseItemServerRpc(0, 0, item);
                RefreshStoreAfterLocalPurchase();
                pendingGemsRequest = true;
                HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
                return;
            }
            if (currentHomePlanet == null)
            {
                MoonOrbitClientState.SetStoreMessage("Home planet not found.");
                return;
            }
            var homeNo = currentHomePlanet.GetComponent<Unity.Netcode.NetworkObject>();
            if (homeNo == null || !homeNo.IsSpawned)
                return;
            HomePlanetStoreSystem.Instance.PurchaseItemServerRpc(homeNo.NetworkObjectId, currentShip.NetworkObjectId, item);
            pendingGemsRequest = true;
            HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
        }

        private void OnBuyComponent(string componentId)
        {
            if (!PrepareStorePurchase())
                return;
            if (currentShip == null || HomePlanetStoreSystem.Instance == null)
            {
                MoonOrbitClientState.SetStoreMessage("Store is not ready.");
                return;
            }
            if (string.IsNullOrWhiteSpace(componentId))
                return;
            // [TITAN-ORBIT] ECS orbit context — do not require NGO NetworkObject.IsSpawned
            // (LegacyNetcodeStubs always report false and silently blocked all component buys).
            if (OrbitStationEcsContext.UseEcsStoreRpc)
            {
                if (!EnsureEcsHomePlanetId())
                {
                    MoonOrbitClientState.SetStoreMessage("Home planet not found.");
                    return;
                }
                HomePlanetStoreSystem.Instance.PurchaseComponentServerRpc(0, 0, componentId);
                RefreshStoreAfterLocalPurchase();
                pendingGemsRequest = true;
                HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
                return;
            }
            if (currentHomePlanet == null)
            {
                MoonOrbitClientState.SetStoreMessage("Home planet not found.");
                return;
            }
            var homeNo = currentHomePlanet.GetComponent<Unity.Netcode.NetworkObject>();
            if (homeNo == null || !homeNo.IsSpawned)
                return;
            HomePlanetStoreSystem.Instance.PurchaseComponentServerRpc(homeNo.NetworkObjectId, currentShip.NetworkObjectId, componentId);
            pendingGemsRequest = true;
            HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
        }

        /// <summary>
        /// Removes any LayoutGroup from a sidebar card list root so we can stack cards manually.
        /// [UNITY] Only one LayoutGroup is allowed per GameObject — we avoid adding a second type.
        /// </summary>
        /// <param name="root">SlotGrid or EquipmentGrid GameObject.</param>
        private static void ClearSidebarListLayoutGroups(GameObject root)
        {
            if (root == null)
                return;

            // Disable first, then DestroyImmediate so same-frame manual layout is not fought by Grid.
            var gridLayout = root.GetComponent<GridLayoutGroup>();
            if (gridLayout != null)
            {
                gridLayout.enabled = false;
                UnityEngine.Object.DestroyImmediate(gridLayout);
            }

            var vlg = root.GetComponent<VerticalLayoutGroup>();
            if (vlg != null)
            {
                vlg.enabled = false;
                UnityEngine.Object.DestroyImmediate(vlg);
            }

            var hlg = root.GetComponent<HorizontalLayoutGroup>();
            if (hlg != null)
            {
                hlg.enabled = false;
                UnityEngine.Object.DestroyImmediate(hlg);
            }

            // Belt-and-suspenders: if destroy did not take (rare Play Mode edge), keep groups disabled.
            var leftover = root.GetComponent<LayoutGroup>();
            if (leftover != null)
                leftover.enabled = false;
        }

        /// <summary>
        /// Stacks visible sidebar cards top-to-bottom using each card's LayoutElement height.
        /// No LayoutGroup on the parent — avoids Grid+VLG conflicts and supports empty vs filled heights.
        /// </summary>
        /// <param name="boxes">Card roots (upgrade or equipment slots).</param>
        /// <param name="slotCount">How many slots are active for this ship.</param>
        /// <param name="spacing">Gap between cards.</param>
        /// <param name="fallbackHeight">Height used when a card has no LayoutElement.</param>
        /// <returns>Total stacked height including spacing.</returns>
        private static float StackSidebarCardsManually(
            GameObject[] boxes,
            int slotCount,
            float spacing,
            float fallbackHeight)
        {
            float y = 0f;
            int visible = 0;
            int rows = Mathf.Max(0, Mathf.Min(boxes != null ? boxes.Length : 0, slotCount));

            for (int i = 0; i < rows; i++)
            {
                if (boxes[i] == null || !boxes[i].activeSelf)
                    continue;

                var le = boxes[i].GetComponent<LayoutElement>();
                float h = le != null ? le.preferredHeight : fallbackHeight;
                float w = le != null && le.preferredWidth > 0f ? le.preferredWidth : SidebarSlotCardWidth;

                if (visible > 0)
                    y += spacing;

                var rt = boxes[i].transform as RectTransform;
                if (rt != null)
                {
                    // --- Top-center stack ---
                    // [UNITY] Parent has no LayoutGroup; we own Y placement here.
                    rt.anchorMin = new Vector2(0.5f, 1f);
                    rt.anchorMax = new Vector2(0.5f, 1f);
                    rt.pivot = new Vector2(0.5f, 1f);
                    rt.sizeDelta = new Vector2(w, h);
                    rt.anchoredPosition = new Vector2(0f, -y);
                }

                y += h;
                visible++;
            }

            return visible == 0 ? fallbackHeight : y;
        }

        /// <summary>
        /// Restores a GridLayoutGroup on a list root for legacy (non–moon-dock) equal-cell layout.
        /// </summary>
        private static void CollapseSidebarSectionLabel(TextMeshProUGUI label)
        {
            if (label == null)
                return;
            label.gameObject.SetActive(false);
            var le = label.GetComponent<LayoutElement>();
            if (le == null)
                le = label.gameObject.AddComponent<LayoutElement>();
            le.ignoreLayout = true;
            le.preferredHeight = 0f;
            le.minHeight = 0f;
            le.flexibleHeight = 0f;
        }

        private static void ApplyTopPackedPanelLayout(GameObject panel)
        {
            if (panel == null)
                return;

            var vlg = panel.GetComponent<VerticalLayoutGroup>();
            if (vlg == null)
                vlg = panel.AddComponent<VerticalLayoutGroup>();
            vlg.spacing = 0f;
            vlg.padding = new RectOffset(0, 0, 0, 0);
            vlg.childAlignment = TextAnchor.UpperCenter;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;
        }

        private static GridLayoutGroup EnsureSidebarEqualCellGridLayout(GameObject root)
        {
            if (root == null)
                return null;

            ClearSidebarListLayoutGroups(root);

            var gridLayout = root.GetComponent<GridLayoutGroup>();
            if (gridLayout == null)
                gridLayout = root.AddComponent<GridLayoutGroup>();
            gridLayout.enabled = true;
            return gridLayout;
        }

        /// <summary>
        /// Sizes the left-dock Upgrade Cards host from each compact card's LayoutElement height.
        /// Rich mode stacks cards manually (no LayoutGroup) so empty slots stay short.
        /// </summary>
        private void ApplySidebarSlotGridLayout(int slotCount)
        {
            if (slotGridRoot == null)
                return;

            float slotGridTotalH;

            if (_upgradeCardSlotRichLayoutActive)
            {
                // --- Variable-height list without LayoutGroup ---
                ClearSidebarListLayoutGroups(slotGridRoot);
                slotGridTotalH = StackSidebarCardsManually(
                    slotBoxes,
                    slotCount,
                    SidebarSlotCellSpacing,
                    SidebarUpgradeCardSlotHeightEmpty);
            }
            else
            {
                var gridLayout = EnsureSidebarEqualCellGridLayout(slotGridRoot);
                if (gridLayout == null)
                    return;

                int rows = Mathf.Max(1, Mathf.Min(MaxSlotRows, slotCount));
                float cardHeight = SidebarSlotCardHeight;
                slotGridTotalH = rows * cardHeight + (rows - 1) * SidebarSlotCellSpacing;
                gridLayout.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
                gridLayout.constraintCount = SidebarSlotColumns;
                gridLayout.cellSize = new Vector2(SidebarSlotCardWidth, cardHeight);
                gridLayout.spacing = new Vector2(SidebarSlotCellSpacing, SidebarSlotCellSpacing);
                gridLayout.childAlignment = TextAnchor.UpperCenter;
            }

            if (slotPanelRect != null)
            {
                float slotPanelHeight = slotGridTotalH;
                var slotLe = slotPanel.GetComponent<LayoutElement>();
                if (slotLe == null)
                    slotLe = slotPanel.AddComponent<LayoutElement>();
                slotLe.preferredHeight = slotPanelHeight;
                slotLe.minHeight = slotPanelHeight;
                slotLe.flexibleHeight = 0f;
                slotLe.flexibleWidth = 1f;
            }

            if (slotGridRect != null)
            {
                slotGridRect.anchorMin = new Vector2(0f, 1f);
                slotGridRect.anchorMax = new Vector2(1f, 1f);
                slotGridRect.pivot = new Vector2(0.5f, 1f);
                slotGridRect.anchoredPosition = Vector2.zero;
                slotGridRect.sizeDelta = new Vector2(0f, slotGridTotalH);
                var gridLe = slotGridRoot.GetComponent<LayoutElement>();
                if (gridLe == null)
                    gridLe = slotGridRoot.AddComponent<LayoutElement>();
                gridLe.preferredHeight = slotGridTotalH;
                gridLe.minHeight = slotGridTotalH;
                gridLe.flexibleHeight = 0f;
            }

            if (orbitDockSidebar != null && orbitDockSidebar.LoadoutHost != null)
            {
                var loadoutLe = orbitDockSidebar.LoadoutHost.GetComponent<LayoutElement>();
                if (loadoutLe != null)
                {
                    float hostH = slotGridTotalH;
                    loadoutLe.preferredHeight = hostH;
                    loadoutLe.minHeight = hostH;
                }
            }
        }

        private void BuildShipsTabByLevel(List<ShipUnlockEntry> unlocked, float contributedGems)
        {
            if (shipsRowsContainer == null)
            {
                EnsurePanelExists();
                if (shipsRowsContainer == null) return;
            }
            for (int i = 0; i < chassisButtons.Length; i++)
            {
                chassisButtons[i] = null;
                chassisLabels[i] = null;
                shipUnlockEntries[i] = null;
            }
            for (int c = shipsRowsContainer.childCount - 1; c >= 0; c--)
            {
                var child = shipsRowsContainer.GetChild(c);
                if (child != null && child.gameObject != null) Destroy(child.gameObject);
            }
            if (unlocked == null || unlocked.Count == 0)
            {
                AddNoShipsPlaceholderRow();
                return;
            }

            var byTier = new Dictionary<int, List<ShipUnlockEntry>>();
            foreach (var entry in unlocked)
            {
                if (entry?.chassis == null) continue;
                int tier = Mathf.Max(1, entry.minHomePlanetLevel);
                if (!byTier.ContainsKey(tier)) byTier[tier] = new List<ShipUnlockEntry>();
                byTier[tier].Add(entry);
            }
            var tiersDesc = new List<int>(byTier.Keys);
            tiersDesc.Sort((a, b) => b.CompareTo(a));

            int globalIndex = 0;
            foreach (int tier in tiersDesc)
            {
                var entries = byTier[tier];
                if (entries == null || entries.Count == 0) continue;
                GameObject rowGo = new GameObject("ShipRow_Lv" + tier);
                rowGo.transform.SetParent(shipsRowsContainer, false);
                var rowRect = rowGo.AddComponent<RectTransform>();
                rowRect.sizeDelta = new Vector2(0f, ShipCardHeight);
                var rowLE = rowGo.AddComponent<LayoutElement>();
                rowLE.preferredHeight = ShipCardHeight;
                rowLE.minHeight = ShipCardHeight;
                var rowLayout = rowGo.AddComponent<HorizontalLayoutGroup>();
                rowLayout.spacing = 8f;
                rowLayout.childAlignment = TextAnchor.MiddleCenter;
                rowLayout.childControlWidth = false;
                rowLayout.childControlHeight = true;
                rowLayout.childForceExpandWidth = false;
                rowLayout.childForceExpandHeight = true;

                foreach (var entry in entries)
                {
                    if (globalIndex >= MaxShipCards) break;
                    CreateShipCard(rowGo.transform, entry, globalIndex, contributedGems);
                    shipUnlockEntries[globalIndex] = entry;
                    globalIndex++;
                }
            }
            float totalHeight = tiersDesc.Count * (ShipCardHeight + ShipRowSpacing) + 60f;
            var shipsRowsRect = shipsRowsContainer as RectTransform;
            if (shipsRowsRect != null)
            {
                shipsRowsRect.sizeDelta = new Vector2(shipsRowsRect.sizeDelta.x, Mathf.Max(400f, totalHeight));
                UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(shipsRowsRect);
            }
            if (storeContentRoot != null)
            {
                float contentH = storeContentRoot.sizeDelta.y;
                if (totalHeight + 80f > contentH)
                    storeContentRoot.sizeDelta = new Vector2(0f, totalHeight + 80f);
                UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(storeContentRoot);
            }
        }

        private void AddNoShipsPlaceholderRow()
        {
            if (shipsRowsContainer == null) return;
            GameObject rowGo = new GameObject("ShipRow_Empty");
            rowGo.transform.SetParent(shipsRowsContainer, false);
            var rowRect = rowGo.AddComponent<RectTransform>();
            rowRect.sizeDelta = new Vector2(0f, ShipCardHeight);
            var rowLE = rowGo.AddComponent<LayoutElement>();
            rowLE.preferredHeight = ShipCardHeight;
            var tmp = rowGo.AddComponent<TextMeshProUGUI>();
            tmp.text = "No ships available. Dock at your home planet or level up to unlock more.";
            tmp.fontSize = 14;
            tmp.color = new Color(0.85f, 0.9f, 1f, 0.95f);
            tmp.enableWordWrapping = true;
            if (fontAsset != null) tmp.font = fontAsset;
            var shipsRowsRect = shipsRowsContainer as RectTransform;
            if (shipsRowsRect != null)
            {
                shipsRowsRect.sizeDelta = new Vector2(shipsRowsRect.sizeDelta.x, Mathf.Max(400f, ShipCardHeight + 60f));
                UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(shipsRowsRect);
            }
            if (storeContentRoot != null) UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(storeContentRoot);
        }

        private void CreateShipCard(Transform rowParent, ShipUnlockEntry entry, int index, float contributedGems)
        {
            ShipChassisDefinition chassis = entry?.chassis;
            if (chassis == null) return;
            int tierLevel = Mathf.Max(1, entry.minHomePlanetLevel);
            int cost = entry.gemCost > 0f
                ? Mathf.RoundToInt(entry.gemCost)
                : (CardShopSystem.Instance != null && chassis != null
                    ? CardShopSystem.Instance.GetPurchaseGemCostForChassisId(chassis.chassisId, tierLevel)
                    : 0);
            string family = string.IsNullOrEmpty(chassis.shipFamily) ? "Ship" : chassis.shipFamily;
            bool canAfford = contributedGems >= cost;

            GameObject cardGo = new GameObject("ShipCard_" + index);
            cardGo.transform.SetParent(rowParent, false);
            var cardRect = cardGo.AddComponent<RectTransform>();
            cardRect.sizeDelta = new Vector2(ShipCardWidth, ShipCardHeight);
            var cardLE = cardGo.AddComponent<LayoutElement>();
            cardLE.preferredWidth = ShipCardWidth;
            cardLE.preferredHeight = ShipCardHeight;
            var cardImg = cardGo.AddComponent<Image>();
            cardImg.color = new Color(0.15f, 0.28f, 0.5f, 0.95f);
            if (buttonSprite != null) { cardImg.sprite = buttonSprite; cardImg.type = Image.Type.Sliced; }
            var cardBtn = cardGo.AddComponent<Button>();

            var horz = cardGo.AddComponent<HorizontalLayoutGroup>();
            horz.spacing = 6f;
            horz.padding = new RectOffset(4, 4, 4, 4);
            horz.childAlignment = TextAnchor.MiddleLeft;
            horz.childControlWidth = true;
            horz.childControlHeight = true;
            horz.childForceExpandWidth = false;
            horz.childForceExpandHeight = true;

            var previewGo = new GameObject("Preview");
            previewGo.transform.SetParent(cardGo.transform, false);
            var previewRect = previewGo.AddComponent<RectTransform>();
            previewRect.sizeDelta = new Vector2(ShipCardPreviewSize, ShipCardPreviewSize);
            var previewLE = previewGo.AddComponent<LayoutElement>();
            previewLE.preferredWidth = ShipCardPreviewSize;
            previewLE.preferredHeight = ShipCardPreviewSize;
            var previewImg = previewGo.AddComponent<Image>();
            previewImg.color = new Color(0.08f, 0.1f, 0.18f, 0.95f);
            if (CardShopSystem.Instance != null)
            {
                TeamManager.Team team = currentShip != null ? currentShip.ShipTeam : TeamManager.Team.None;
                Sprite previewSprite = CardShopSystem.Instance.GetMenuPreviewSpriteForChassisId(chassis.chassisId, team);
                if (previewSprite != null)
                {
                    previewImg.sprite = previewSprite;
                    previewImg.preserveAspect = true;
                }
            }

            var contentGo = new GameObject("Content");
            contentGo.transform.SetParent(cardGo.transform, false);
            var contentLE = contentGo.AddComponent<LayoutElement>();
            contentLE.flexibleWidth = 1f;
            contentLE.preferredHeight = ShipCardHeight - 8f;
            var contentVlg = contentGo.AddComponent<VerticalLayoutGroup>();
            contentVlg.spacing = 4f;
            contentVlg.childAlignment = TextAnchor.UpperLeft;
            contentVlg.childControlWidth = true;
            contentVlg.childControlHeight = true;
            contentVlg.childForceExpandWidth = true;
            contentVlg.childForceExpandHeight = false;

            var labelGo = new GameObject("Label");
            labelGo.transform.SetParent(contentGo.transform, false);
            var labelTmp = labelGo.AddComponent<TextMeshProUGUI>();
            labelTmp.text = $"Lv.{tierLevel} • {chassis.displayName} ({family}) — {cost:F0}g";
            labelTmp.fontSize = 11;
            labelTmp.enableWordWrapping = true;
            labelTmp.overflowMode = TextOverflowModes.Ellipsis;
            labelTmp.color = Color.white;
            labelTmp.raycastTarget = false;
            if (fontAsset != null) labelTmp.font = fontAsset;
            var labelLE = labelGo.AddComponent<LayoutElement>();
            labelLE.flexibleHeight = 1f;

            var buyGo = new GameObject("BuyButton");
            buyGo.transform.SetParent(contentGo.transform, false);
            var buyRect = buyGo.AddComponent<RectTransform>();
            buyRect.sizeDelta = new Vector2(0f, 24f);
            var buyImg = buyGo.AddComponent<Image>();
            buyImg.color = canAfford ? new Color(0.2f, 0.4f, 0.65f, 0.95f) : new Color(0.2f, 0.2f, 0.25f, 0.95f);
            if (buttonSprite != null) { buyImg.sprite = buttonSprite; buyImg.type = Image.Type.Sliced; }
            var buyBtn = buyGo.AddComponent<Button>();
            buyBtn.interactable = canAfford;
            var buyLabelGo = new GameObject("Text");
            buyLabelGo.transform.SetParent(buyGo.transform, false);
            var buyLabelRect = buyLabelGo.AddComponent<RectTransform>();
            buyLabelRect.anchorMin = Vector2.zero;
            buyLabelRect.anchorMax = Vector2.one;
            buyLabelRect.offsetMin = Vector2.zero;
            buyLabelRect.offsetMax = Vector2.zero;
            var buyLabel = buyLabelGo.AddComponent<TextMeshProUGUI>();
            buyLabel.text = $"Buy {cost:F0}g";
            buyLabel.fontSize = 11;
            buyLabel.alignment = TextAlignmentOptions.Center;
            buyLabel.color = Color.white;
            buyLabel.raycastTarget = false;
            if (fontAsset != null) buyLabel.font = fontAsset;

            chassisButtons[index] = cardBtn;
            chassisLabels[index] = labelTmp;
            cardGo.AddComponent<ScrollRectForwarder>();
            int idx = index;
            cardBtn.onClick.AddListener(() => OnBuyChassis(idx));
            buyBtn.onClick.AddListener(() => OnBuyChassis(idx));
        }

        private void EnsureCardRemoveConfirmModal()
        {
            if (cardRemoveConfirmRoot != null) return;
            var canvas = GetComponentInParent<Canvas>();
            Transform parent = canvas != null ? canvas.transform : transform;
            cardRemoveConfirmRoot = new GameObject("CardRemoveConfirm");
            cardRemoveConfirmRoot.transform.SetParent(parent, false);
            var rootRt = cardRemoveConfirmRoot.AddComponent<RectTransform>();
            rootRt.anchorMin = Vector2.zero;
            rootRt.anchorMax = Vector2.one;
            rootRt.offsetMin = Vector2.zero;
            rootRt.offsetMax = Vector2.zero;
            var backdrop = new GameObject("Backdrop");
            backdrop.transform.SetParent(cardRemoveConfirmRoot.transform, false);
            var bdRt = backdrop.AddComponent<RectTransform>();
            bdRt.anchorMin = Vector2.zero;
            bdRt.anchorMax = Vector2.one;
            bdRt.offsetMin = Vector2.zero;
            bdRt.offsetMax = Vector2.zero;
            var bdImg = backdrop.AddComponent<Image>();
            bdImg.color = new Color(0.02f, 0.04f, 0.08f, 0.72f);
            var bdBtn = backdrop.AddComponent<Button>();
            bdBtn.targetGraphic = bdImg;
            bdBtn.onClick.AddListener(OnCardRemoveConfirmCancel);

            var panel = new GameObject("Panel");
            panel.transform.SetParent(cardRemoveConfirmRoot.transform, false);
            var panelRt = panel.AddComponent<RectTransform>();
            panelRt.anchorMin = new Vector2(0.5f, 0.5f);
            panelRt.anchorMax = new Vector2(0.5f, 0.5f);
            panelRt.sizeDelta = new Vector2(360f, 168f);
            var panelImg = panel.AddComponent<Image>();
            panelImg.color = new Color(0.1f, 0.12f, 0.18f, 0.98f);
            if (panelBackgroundSprite != null) { panelImg.sprite = panelBackgroundSprite; panelImg.type = panelBackgroundSprite.border.sqrMagnitude > 0 ? Image.Type.Sliced : Image.Type.Simple; }

            var titleGo = new GameObject("Title");
            titleGo.transform.SetParent(panel.transform, false);
            var titleRt = titleGo.AddComponent<RectTransform>();
            titleRt.anchorMin = new Vector2(0f, 1f);
            titleRt.anchorMax = new Vector2(1f, 1f);
            titleRt.pivot = new Vector2(0.5f, 1f);
            titleRt.anchoredPosition = new Vector2(0f, -12f);
            titleRt.sizeDelta = new Vector2(-32f, 28f);
            var titleTmp = titleGo.AddComponent<TextMeshProUGUI>();
            titleTmp.text = "Remove card?";
            titleTmp.fontSize = 18;
            titleTmp.fontStyle = FontStyles.Bold;
            titleTmp.alignment = TextAlignmentOptions.Center;
            titleTmp.color = new Color(0.95f, 0.97f, 1f, 1f);
            if (fontAsset != null) titleTmp.font = fontAsset;

            var bodyGo = new GameObject("Body");
            bodyGo.transform.SetParent(panel.transform, false);
            var bodyRt = bodyGo.AddComponent<RectTransform>();
            bodyRt.anchorMin = new Vector2(0f, 0f);
            bodyRt.anchorMax = new Vector2(1f, 1f);
            bodyRt.offsetMin = new Vector2(20f, 56f);
            bodyRt.offsetMax = new Vector2(-20f, -44f);
            cardRemoveConfirmBodyText = bodyGo.AddComponent<TextMeshProUGUI>();
            cardRemoveConfirmBodyText.text = "";
            cardRemoveConfirmBodyText.fontSize = 14;
            cardRemoveConfirmBodyText.alignment = TextAlignmentOptions.Top;
            cardRemoveConfirmBodyText.enableWordWrapping = true;
            cardRemoveConfirmBodyText.color = new Color(0.82f, 0.88f, 0.96f, 0.98f);
            if (fontAsset != null) cardRemoveConfirmBodyText.font = fontAsset;

            var row = new GameObject("Buttons");
            row.transform.SetParent(panel.transform, false);
            var rowRt = row.AddComponent<RectTransform>();
            rowRt.anchorMin = new Vector2(0f, 0f);
            rowRt.anchorMax = new Vector2(1f, 0f);
            rowRt.pivot = new Vector2(0.5f, 0f);
            rowRt.anchoredPosition = new Vector2(0f, 14f);
            rowRt.sizeDelta = new Vector2(-32f, 36f);
            var rowH = row.AddComponent<HorizontalLayoutGroup>();
            rowH.spacing = 12f;
            rowH.childAlignment = TextAnchor.MiddleCenter;
            rowH.childControlWidth = true;
            rowH.childControlHeight = true;
            rowH.childForceExpandWidth = true;
            rowH.childForceExpandHeight = true;

            var cancelGo = new GameObject("Cancel");
            cancelGo.transform.SetParent(row.transform, false);
            var cancelRt = cancelGo.AddComponent<RectTransform>();
            cancelRt.sizeDelta = new Vector2(120f, 36f);
            var cancelImg = cancelGo.AddComponent<Image>();
            cancelImg.color = new Color(0.22f, 0.24f, 0.32f, 0.98f);
            if (buttonSprite != null) { cancelImg.sprite = buttonSprite; cancelImg.type = Image.Type.Sliced; }
            var cancelBtn = cancelGo.AddComponent<Button>();
            cancelBtn.onClick.AddListener(OnCardRemoveConfirmCancel);
            var cancelTxtGo = new GameObject("Text");
            cancelTxtGo.transform.SetParent(cancelGo.transform, false);
            var cancelTxtRt = cancelTxtGo.AddComponent<RectTransform>();
            cancelTxtRt.anchorMin = Vector2.zero;
            cancelTxtRt.anchorMax = Vector2.one;
            cancelTxtRt.offsetMin = new Vector2(8f, 4f);
            cancelTxtRt.offsetMax = new Vector2(-8f, -4f);
            var cancelTmp = cancelTxtGo.AddComponent<TextMeshProUGUI>();
            cancelTmp.text = "Cancel";
            cancelTmp.fontSize = 14;
            cancelTmp.alignment = TextAlignmentOptions.Center;
            cancelTmp.color = Color.white;
            if (fontAsset != null) cancelTmp.font = fontAsset;
            cancelTmp.raycastTarget = false;

            var removeGo = new GameObject("Remove");
            removeGo.transform.SetParent(row.transform, false);
            var removeRt = removeGo.AddComponent<RectTransform>();
            removeRt.sizeDelta = new Vector2(120f, 36f);
            var removeImg = removeGo.AddComponent<Image>();
            removeImg.color = new Color(0.5f, 0.22f, 0.22f, 0.98f);
            if (buttonSprite != null) { removeImg.sprite = buttonSprite; removeImg.type = Image.Type.Sliced; }
            var removeBtn = removeGo.AddComponent<Button>();
            removeBtn.onClick.AddListener(OnCardRemoveConfirmYes);
            var removeTxtGo = new GameObject("Text");
            removeTxtGo.transform.SetParent(removeGo.transform, false);
            var removeTxtRt = removeTxtGo.AddComponent<RectTransform>();
            removeTxtRt.anchorMin = Vector2.zero;
            removeTxtRt.anchorMax = Vector2.one;
            removeTxtRt.offsetMin = new Vector2(8f, 4f);
            removeTxtRt.offsetMax = new Vector2(-8f, -4f);
            var removeTmp = removeTxtGo.AddComponent<TextMeshProUGUI>();
            removeTmp.text = "Remove";
            removeTmp.fontSize = 14;
            removeTmp.alignment = TextAlignmentOptions.Center;
            removeTmp.color = Color.white;
            if (fontAsset != null) removeTmp.font = fontAsset;
            removeTmp.raycastTarget = false;

            cardRemoveConfirmRoot.SetActive(false);
        }

        private void ShowCardRemoveConfirm(int slotIndex)
        {
            if (currentShip == null) return;
            var cards = currentShip.EquippedCards;
            if (cards == null || slotIndex < 0 || slotIndex >= cards.Count) return;
            var c = cards[slotIndex];
            if (c == null) return;
            _pendingRemoveSlotIndex = slotIndex;
            EnsureCardRemoveConfirmModal();
            if (cardRemoveConfirmBodyText != null)
                cardRemoveConfirmBodyText.text = $"Remove \"{c.displayName}\" from your loadout?";
            cardRemoveConfirmRoot.SetActive(true);
            cardRemoveConfirmRoot.transform.SetAsLastSibling();
        }

        private void OnCardRemoveConfirmYes()
        {
            if (currentShip != null && _pendingRemoveSlotIndex >= 0)
                currentShip.RemoveCardServerRpc(_pendingRemoveSlotIndex);
            HideCardRemoveConfirm();
        }

        private void OnCardRemoveConfirmCancel()
        {
            HideCardRemoveConfirm();
        }

        private void HideCardRemoveConfirm()
        {
            _pendingRemoveSlotIndex = -1;
            if (cardRemoveConfirmRoot != null)
                cardRemoveConfirmRoot.SetActive(false);
        }

        /// <summary>
        /// Sells one piece of gear from the left Orbit Menu list the moment the player
        /// taps that row's × button. There is no confirm dialog — the click is the sale.
        /// The dedicated server still owns the loadout and the gem bank; this only asks
        /// it to sell that slot via <see cref="OrbitStationShipView.RemoveEquipmentServerRpc"/>.
        /// A 200-gem engine returns 100 contributed gems.
        /// </summary>
        /// <param name="slotIndex">Index into the docked ship's equipped-gear list (filled rows only).</param>
        private void RemoveEquippedGearImmediately(int slotIndex)
        {
            // --- Guard ---
            if (currentShip == null || slotIndex < 0)
                return;

            var equipment = currentShip.EquippedEquipment;
            if (equipment == null || slotIndex >= equipment.Count)
                return;

            // Display row is not the buffer index once destroyed drones are hidden.
            // [NETCODE] Server removes the row and credits half the stamped purchase price.
            currentShip.RemoveEquipmentServerRpc(equipment[slotIndex].bufferIndex);

            // Refresh the contributed bank so the store header shows the sell-back gems.
            pendingGemsRequest = true;
            if (HomePlanetStoreSystem.Instance != null)
                HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
        }

        private void RefreshSlots()
        {
            if (currentShip == null || slotBoxes == null) return;

            int slotCount = currentShip.SlotCount;

            // Resize card slot panel and grid to match ship's slot count (level 2 = 2 slots, level 3 = 3 slots, etc.)
            if (!_moonDockLayoutActive && slotPanelRect != null && slotGridRect != null)
            {
                int effectiveSlotRows = Mathf.Max(1, Mathf.Min(MaxSlotRows / SlotGridColumns, Mathf.CeilToInt((float)slotCount / SlotGridColumns)));
                float slotGridTotalH = effectiveSlotRows * SlotCardHeight + (effectiveSlotRows - 1) * SlotCellSpacing;
                float slotPanelHeight = SlotPanelHeaderHeight + 8f + slotGridTotalH + 12f;
                slotPanelRect.offsetMin = new Vector2(12f, -slotPanelHeight);
                slotPanelRect.offsetMax = new Vector2(-12f, 0f);
                slotGridRect.sizeDelta = new Vector2(-24f, slotGridTotalH);
            }
            if (loadoutSectionLabel != null)
                loadoutSectionLabel.text = OrbitDockSidebarPanelUI.SectionTitleUpgradeCards;
            var cards = currentShip.EquippedCards;
            int cardCount = cards != null ? cards.Count : 0;
            for (int i = 0; i < slotBoxes.Length; i++)
            {
                if (slotBoxes[i] == null) continue;
                bool visible = i < cardCount;
                slotBoxes[i].SetActive(visible);
                if (!visible) continue;
                CardData card = (cards != null && i < cards.Count) ? cards[i] : null;

                SidebarUpgradeCardSlotUi slotUi = _upgradeCardSlotRichLayoutActive && _sidebarUpgradeCardSlotUi != null && i < _sidebarUpgradeCardSlotUi.Length
                    ? _sidebarUpgradeCardSlotUi[i]
                    : null;

                if (_upgradeCardSlotRichLayoutActive)
                {
                    RefreshSidebarUpgradeCardSlotRich(i, card, slotUi);
                    continue;
                }

                if (slotTitleTexts != null && i < slotTitleTexts.Length && slotTitleTexts[i] != null)
                    slotTitleTexts[i].text = card != null ? card.displayName : "Empty";
                if (slotDescTexts != null && i < slotDescTexts.Length && slotDescTexts[i] != null)
                    slotDescTexts[i].text = card != null && !string.IsNullOrEmpty(card.description) ? card.description : "";
                if (slotLevelTexts != null && i < slotLevelTexts.Length && slotLevelTexts[i] != null)
                {
                    slotLevelTexts[i].text = card != null ? Mathf.Max(1, card.cardLevel).ToString() : "—";
                    var bubble = slotLevelTexts[i].transform.parent;
                    if (bubble != null) bubble.gameObject.SetActive(card != null);
                }
                if (slotBgImages != null && i < slotBgImages.Length && slotBgImages[i] != null)
                    slotBgImages[i].color = card != null ? GetSlotTypeColor(card.slotType) : new Color(0.18f, 0.22f, 0.32f, 0.95f);
                if (slotBorderImages != null && i < slotBorderImages.Length && slotBorderImages[i] != null)
                {
                    slotBorderImages[i].enabled = true;
                    slotBorderImages[i].color = card != null ? GetSlotTypeBorderColor(card.slotType) : new Color(0.35f, 0.4f, 0.5f, 0.8f);
                }
                if (slotDeleteButtons != null && i < slotDeleteButtons.Length && slotDeleteButtons[i] != null)
                {
                    slotDeleteButtons[i].gameObject.SetActive(card != null);
                    slotDeleteButtons[i].interactable = card != null;
                }
            }

            // Relayout after card heights are known (empty vs filled).
            if (_moonDockLayoutActive && slotPanelRect != null && slotGridRect != null)
                ApplySidebarSlotGridLayout(cardCount);
            RememberStoreRefreshLoadout();
        }

        /// <summary>Records the loadout currently shown in the slot grids so the next poll can no-op.</summary>
        void RememberStoreRefreshLoadout()
        {
            _storeRefreshLoadoutFingerprint = currentShip != null
                ? currentShip.LoadoutFingerprint
                : int.MinValue;
        }

        /// <summary>
        /// Paints one compact owned upgrade-card slot: accent, title, icon, equipped subline.
        /// Skips description text — store spin offers already show full card copy.
        /// </summary>
        private void RefreshSidebarUpgradeCardSlotRich(int index, CardData card, SidebarUpgradeCardSlotUi slotUi)
        {
            // --- Card chrome ---
            if (slotBgImages != null && index < slotBgImages.Length && slotBgImages[index] != null)
                slotBgImages[index].color = MoonDockEquipmentCardBg;

            Color accentColor = card != null ? GetSlotTypeAccentColor(card.slotType) : SidebarUpgradeCardEmptyAccent;
            if (slotUi?.accentImage != null)
                slotUi.accentImage.color = accentColor;

            // --- Title ---
            if (slotTitleTexts != null && index < slotTitleTexts.Length && slotTitleTexts[index] != null)
                slotTitleTexts[index].text = card != null ? card.GetDisplayNameOrDefault() : "Empty";

            // Description intentionally unused on compact owned cards (store offers keep full text).
            if (slotDescTexts != null && index < slotDescTexts.Length && slotDescTexts[index] != null)
                slotDescTexts[index].text = string.Empty;

            // --- Equipped subline ---
            if (slotUi?.sublineText != null)
            {
                if (card != null)
                {
                    int cl = Mathf.Max(1, card.cardLevel);
                    int rar = Mathf.Clamp((int)card.rarity, 1, 5);
                    slotUi.sublineText.text = $"Equipped · Lv {cl} · {GetCardRarityLabel(rar)}";
                    slotUi.sublineText.gameObject.SetActive(true);
                }
                else
                    slotUi.sublineText.gameObject.SetActive(false);
            }

            // --- Icon / empty ---
            if (slotUi != null)
            {
                if (card != null)
                {
                    if (card.icon != null && slotUi.iconImage != null)
                    {
                        slotUi.iconImage.sprite = card.icon;
                        slotUi.iconImage.color = Color.white;
                        if (slotUi.iconGlyph != null)
                            slotUi.iconGlyph.gameObject.SetActive(false);
                    }
                    else
                    {
                        if (slotUi.iconImage != null)
                        {
                            slotUi.iconImage.sprite = null;
                            slotUi.iconImage.color = new Color(1f, 1f, 1f, 0f);
                        }
                        if (slotUi.iconGlyph != null)
                        {
                            slotUi.iconGlyph.gameObject.SetActive(true);
                            slotUi.iconGlyph.text = GetSlotTypeIconChar(card.slotType);
                        }
                    }
                    if (slotUi.iconRoot != null)
                        slotUi.iconRoot.SetActive(true);
                }
                else if (slotUi.iconRoot != null)
                    slotUi.iconRoot.SetActive(false);
            }

            if (slotDeleteButtons != null && index < slotDeleteButtons.Length && slotDeleteButtons[index] != null)
            {
                slotDeleteButtons[index].gameObject.SetActive(card != null);
                slotDeleteButtons[index].interactable = card != null;
            }

            // --- Variable card height (empty vs filled) ---
            if (slotUi?.cardLayout != null)
            {
                float h = card != null ? SidebarUpgradeCardSlotHeight : SidebarUpgradeCardSlotHeightEmpty;
                slotUi.cardLayout.preferredHeight = h;
                slotUi.cardLayout.minHeight = h;
            }
        }

        private void RebuildUpgradeSpinOfferRowIfNeeded()
        {
            if (_upgradeSpinRowUsesTallLayout || _cardSpinRowLayout == null)
                return;

            Transform row = _cardSpinRowLayout.transform;
            for (int i = row.childCount - 1; i >= 0; i--)
                Destroy(row.GetChild(i).gameObject);

            const int maxStoreCards = 3;
            cardRoots = new GameObject[maxStoreCards];
            cardBgImages = new Image[maxStoreCards];
            cardTitleTexts = new TextMeshProUGUI[maxStoreCards];
            cardLevelTexts = new TextMeshProUGUI[maxStoreCards];
            cardDescTexts = new TextMeshProUGUI[maxStoreCards];
            cardButtons = new Button[maxStoreCards];
            cardEntries = new CardData[maxStoreCards];
            cardRarityFrameImages = new Image[maxStoreCards];
            cardIconImages = new Image[maxStoreCards];
            cardRarityLabels = new TextMeshProUGUI[maxStoreCards];

            for (int i = 0; i < maxStoreCards; i++)
            {
                CreateUpgradeSpinOfferCard(row, i, out cardRoots[i], out cardRarityFrameImages[i], out cardBgImages[i], out cardIconImages[i], out cardTitleTexts[i], out cardLevelTexts[i], out cardRarityLabels[i], out cardDescTexts[i], out cardButtons[i]);
                if (cardRoots[i] != null)
                    cardRoots[i].AddComponent<ScrollRectForwarder>();
                int idx = i;
                cardButtons[i].onClick.AddListener(() => OnTakeSpinOffer(idx));
            }

            var spinBlockLe = row.parent != null ? row.parent.GetComponent<LayoutElement>() : null;
            if (spinBlockLe != null)
            {
                spinBlockLe.flexibleHeight = 1f;
                spinBlockLe.preferredHeight = 36f + 10f + MoonDockUpgradeSpinCardHeight;
                spinBlockLe.minHeight = 220f;
            }

            var spinRowLe = row.GetComponent<LayoutElement>();
            if (spinRowLe != null)
            {
                spinRowLe.flexibleWidth = 1f;
                spinRowLe.preferredHeight = MoonDockUpgradeSpinCardHeight;
                spinRowLe.minHeight = MoonDockUpgradeSpinCardHeight;
            }

            _upgradeSpinRowUsesTallLayout = true;
            ApplyMoonDockUpgradeCardsSectionHeight();
        }

        /// <summary>
        /// Rebuilds the left-dock gear list from the docked hull's loadout.
        /// Filled components come first, then empty level-capped rows, then either
        /// the locked WATCH AD row or the granted gold "+1 BONUS" plate.
        /// Called from store refresh / claim callbacks — not per frame.
        /// </summary>
        private void RefreshEquipmentSlots()
        {
            if (currentShip == null || equipmentBoxes == null) return;

            int cap = currentShip.SlotCount;
            int cardCount = currentShip.EquippedCards != null ? currentShip.EquippedCards.Count : 0;
            var equipment = currentShip.EquippedEquipment;
            int gearCount = equipment != null ? equipment.Count : 0;
            int emptyNeeded = Mathf.Max(0, cap - cardCount - gearCount);
            // Locked +1 row sits below level-capped empties until the rewarded bonus is granted.
            // Orbit Unlocked owners never see WATCH AD — the grant helper claims for them.
            bool showLockedExtra = currentShip.LoadoutBonusSlots <= 0
                && !TitanOrbitEntitlements.IsOrbitUnlockedOwned
                && (TitanOrbitRewardedAds.CanOfferRewarded || !TitanOrbitAdsGate.ShouldShowAds);
            int slotCount = gearCount + emptyNeeded + (showLockedExtra ? 1 : 0);
            int lockedIndex = showLockedExtra ? slotCount - 1 : -1;
            // Granted extra capacity always sits on the last visible gear row so
            // Orbit Unlocked / claimed-ad players still see a gold "+1 BONUS" plate
            // instead of another ice-grey Empty.
            int bonusIndex = currentShip.LoadoutBonusSlots > 0 && slotCount > 0
                ? slotCount - 1
                : -1;

            if (equipmentSectionLabel != null)
                equipmentSectionLabel.text = OrbitDockSidebarPanelUI.SectionTitleEquipment;
            ShipFamilyDefinition shipFamily = CardShopSystem.Instance != null
                ? CardShopSystem.Instance.GetShipFamilyForShip(currentShip)
                : null;
            int shipLevel = currentShip.ShipLevel;
            float sidebarPowerTrackWidth = Mathf.Max(40f, SidebarSlotCardWidth - 22f);

            for (int i = 0; i < equipmentBoxes.Length; i++)
            {
                if (equipmentBoxes[i] == null) continue;
                bool visible = i < slotCount;
                equipmentBoxes[i].SetActive(visible);
                if (!visible)
                {
                    SetEquipmentBonusAdButtonVisible(i, visible: false);
                    continue;
                }

                if (i == lockedIndex)
                {
                    PaintLockedBonusEquipmentSlot(i);
                    continue;
                }

                SetEquipmentBonusAdButtonVisible(i, visible: false);

                EquippedEquipmentEntry entry = (equipment != null && i < gearCount) ? equipment[i] : default;
                bool filled = i < gearCount;
                StoreItemType itemType = filled ? entry.ItemType : default;
                ShipFamilyComponentEntry componentEntry = null;
                ShipFamilyDefinition componentFamily = shipFamily;
                if (filled && entry.IsShipComponent)
                    TryResolveEquippedComponent(entry.ComponentId, shipFamily, out componentEntry, out componentFamily);

                SidebarEquipmentSlotUi slotUi = _equipmentSlotRichLayoutActive && _sidebarEquipmentSlotUi != null && i < _sidebarEquipmentSlotUi.Length
                    ? _sidebarEquipmentSlotUi[i]
                    : null;

                if (_equipmentSlotRichLayoutActive)
                {
                    RefreshSidebarEquipmentSlotRich(
                        i,
                        filled,
                        entry,
                        itemType,
                        componentEntry,
                        componentFamily,
                        shipLevel,
                        sidebarPowerTrackWidth,
                        slotUi,
                        isPermanentBonus: i == bonusIndex);
                    continue;
                }

                if (equipmentTitleTexts != null && i < equipmentTitleTexts.Length && equipmentTitleTexts[i] != null)
                {
                    if (!filled)
                        equipmentTitleTexts[i].text = "Empty";
                    else if (entry.IsShipComponent && componentEntry != null)
                        equipmentTitleTexts[i].text = ShipComponentStoreData.GetDisplayName(componentEntry);
                    else if (entry.IsShipComponent)
                        equipmentTitleTexts[i].text = ShipComponentStoreData.FormatComponentId(entry.ComponentId);
                    else
                        equipmentTitleTexts[i].text = StoreItemData.GetShortDisplayName(itemType);
                    equipmentTitleTexts[i].color = Color.white;
                }
                if (equipmentDescTexts != null && i < equipmentDescTexts.Length && equipmentDescTexts[i] != null)
                {
                    if (!filled)
                        equipmentDescTexts[i].text = "Buy from Store tab";
                    else if (entry.IsShipComponent && componentEntry != null)
                    {
                        int componentLevel = entry.itemLevel > 0 ? entry.itemLevel : shipLevel;
                        int sourceBank = ResolveEquippedComponentBulletBank(entry, componentFamily);
                        string stats = ShipComponentStoreData.GetStatsDescription(
                            componentEntry,
                            componentLevel,
                            componentFamily,
                            2,
                            sourceBank);
                        string bullet = ShipComponentAbilityStats.IsWeaponComponent(componentEntry.componentId)
                            ? BulletBankProfileUtility.FormatComponentBulletTypeName(
                                componentEntry, componentFamily, sourceBank)
                            : string.Empty;
                        string planetName = ResolveEquippedGearPlanetName(entry, componentFamily);
                        equipmentDescTexts[i].text = JoinOriginAndStats(
                            FormatLoadoutOriginLine(planetName, bullet),
                            AppendSellBackCaption(stats, entry));
                    }
                    else
                    {
                        // Drones that shoot append the planet gun; rockets and mines stay planet-only.
                        // Fighter / mining fire power is the live scale-1 gun, not purchase-level HP.
                        string planetName = ResolveEquippedGearPlanetName(entry, shipFamily);
                        string bullet = ResolveDroneBulletTypeName(entry, shipFamily);
                        string stats = StoreItemData.GetDescription(itemType);
                        if (filled && StoreItemData.IsLeveledCombatDrone(itemType))
                        {
                            int weaponLevel = 0;
                            int liveShipLevel = Mathf.Max(1, shipLevel);
                            if (EcsGameBridge.TryGetLocalShipAttributeUpgrades(out ShipAttributeUpgradeState fireAttrs))
                                weaponLevel = Mathf.Max(0, fireAttrs.FirePower);
                            if (EcsGameBridge.TryGetLocalShipState(out ShipState liveHull))
                                liveShipLevel = Mathf.Max(1, liveHull.ShipLevel);
                            ShipFamilyDefinition droneFamily = StoreItemData.ResolveDroneShipFamily(
                                entry.ComponentId, shipFamily);
                            int purchaseLevel = entry.itemLevel > 0 ? entry.itemLevel : liveShipLevel;
                            stats = StoreItemData.GetDescription(
                                itemType, purchaseLevel, weaponLevel, droneFamily, liveShipLevel);
                        }

                        equipmentDescTexts[i].text = JoinOriginAndStats(
                            FormatLoadoutOriginLine(planetName, bullet),
                            AppendSellBackCaption(stats, entry));
                    }
                }
                if (equipmentChargeTexts != null && i < equipmentChargeTexts.Length && equipmentChargeTexts[i] != null)
                {
                    if (filled && entry.IsShipComponent && componentEntry != null)
                        equipmentChargeTexts[i].text = ShipComponentStoreData.GetIconGlyph(componentEntry);
                    else if (filled && !StoreItemData.IsDrone(itemType))
                        equipmentChargeTexts[i].text = entry.remainingCharges.ToString();
                    else if (filled)
                        equipmentChargeTexts[i].text = StoreItemData.GetIconGlyph(itemType);
                    else
                        equipmentChargeTexts[i].text = "—";
                    var bubble = equipmentChargeTexts[i].transform.parent;
                    if (bubble != null) bubble.gameObject.SetActive(filled);
                }
                if (equipmentBgImages != null && i < equipmentBgImages.Length && equipmentBgImages[i] != null)
                {
                    if (!filled)
                        equipmentBgImages[i].color = new Color(0.18f, 0.22f, 0.32f, 0.95f);
                    else if (entry.IsShipComponent && componentEntry != null)
                        equipmentBgImages[i].color = GetEquipmentSlotColor(componentEntry);
                    else
                        equipmentBgImages[i].color = GetEquipmentSlotColor(itemType);
                }
                if (equipmentBorderImages != null && i < equipmentBorderImages.Length && equipmentBorderImages[i] != null)
                {
                    equipmentBorderImages[i].enabled = true;
                    if (!filled)
                        equipmentBorderImages[i].color = new Color(0.35f, 0.4f, 0.5f, 0.8f);
                    else if (entry.IsShipComponent && componentEntry != null)
                        equipmentBorderImages[i].color = GetEquipmentSlotBorderColor(componentEntry);
                    else
                        equipmentBorderImages[i].color = GetEquipmentSlotBorderColor(itemType);
                }
                if (equipmentDeleteButtons != null && i < equipmentDeleteButtons.Length && equipmentDeleteButtons[i] != null)
                {
                    equipmentDeleteButtons[i].gameObject.SetActive(filled);
                    equipmentDeleteButtons[i].interactable = filled;
                }

                if (i == bonusIndex)
                    ApplyEquipmentSlotPermanentBonusLook(i, slotUi: null, filled);
            }

            // Relayout after per-card heights are known (empty / filled / mount expanded).
            if (_moonDockLayoutActive && equipmentPanelRect != null && equipmentGridRect != null)
                ApplySidebarEquipmentGridLayout(slotCount);

            UpdateLegacyOrbitStorePanelTop(currentShip.SlotCount, slotCount);
            RememberStoreRefreshLoadout();
        }

        /// <summary>
        /// Dim locked row under the level-capped slots. Same gold plate as the
        /// granted "+1 BONUS" row, plus WATCH AD / UNLOCK. Clicking plays a
        /// rewarded video then RPCs <see cref="MoonOrbitRpcClient.ClaimRewardedBonusSlot"/>.
        /// </summary>
        void PaintLockedBonusEquipmentSlot(int index)
        {
            if (equipmentTitleTexts != null && index < equipmentTitleTexts.Length && equipmentTitleTexts[index] != null)
            {
                equipmentTitleTexts[index].text = "+1 SLOT";
                equipmentTitleTexts[index].color = SidebarEquipmentBonusTitle;
            }
            if (equipmentDescTexts != null && index < equipmentDescTexts.Length && equipmentDescTexts[index] != null)
                equipmentDescTexts[index].text = string.Empty;
            if (equipmentChargeTexts != null && index < equipmentChargeTexts.Length && equipmentChargeTexts[index] != null)
            {
                var bubble = equipmentChargeTexts[index].transform.parent;
                if (bubble != null)
                    bubble.gameObject.SetActive(false);
            }
            if (equipmentBgImages != null && index < equipmentBgImages.Length && equipmentBgImages[index] != null)
                equipmentBgImages[index].color = SidebarEquipmentBonusBg;
            if (equipmentBorderImages != null && index < equipmentBorderImages.Length && equipmentBorderImages[index] != null)
            {
                equipmentBorderImages[index].enabled = true;
                equipmentBorderImages[index].color = SidebarEquipmentBonusOutline;
            }
            if (equipmentDeleteButtons != null && index < equipmentDeleteButtons.Length && equipmentDeleteButtons[index] != null)
            {
                equipmentDeleteButtons[index].gameObject.SetActive(false);
                equipmentDeleteButtons[index].interactable = false;
            }

            SidebarEquipmentSlotUi slotUi = _equipmentSlotRichLayoutActive && _sidebarEquipmentSlotUi != null && index < _sidebarEquipmentSlotUi.Length
                ? _sidebarEquipmentSlotUi[index]
                : null;
            if (slotUi != null)
            {
                if (slotUi.accentImage != null)
                    slotUi.accentImage.color = SidebarEquipmentBonusAccent;
                ApplyEquipmentSlotOutline(slotUi, index, bonusLook: true);
                // Locked row is title + watch-ad button only — hide the empty-slot power bar,
                // icon, charges, and mount chrome so the button can fill the card body.
                if (slotUi.sublineText != null)
                    slotUi.sublineText.gameObject.SetActive(false);
                if (slotUi.iconRoot != null)
                    slotUi.iconRoot.SetActive(false);
                if (slotUi.headerRow != null)
                {
                    var headerLe = slotUi.headerRow.GetComponent<LayoutElement>();
                    if (headerLe != null)
                    {
                        headerLe.preferredHeight = 22f;
                        headerLe.minHeight = 18f;
                    }
                }
                if (slotUi.statsFooter != null)
                    slotUi.statsFooter.SetActive(false);
                if (slotUi.powerBar != null)
                    slotUi.powerBar.gameObject.SetActive(false);
                if (slotUi.cardLayout != null)
                {
                    slotUi.cardLayout.preferredHeight = SidebarEquipmentSlotCardHeightLocked;
                    slotUi.cardLayout.minHeight = SidebarEquipmentSlotCardHeightLocked;
                }
            }

            SetEquipmentBonusAdButtonVisible(index, visible: true);
            if (equipmentBoxes != null && index < equipmentBoxes.Length && equipmentBoxes[index] != null)
                LayoutRebuilder.ForceRebuildLayoutImmediate(equipmentBoxes[index].transform as RectTransform);
        }

        /// <summary>
        /// Builds the per-slot rewarded-ad button. Hidden until the row is the locked extra.
        /// Sized as the body of the loadout card (full width, one action row).
        /// </summary>
        Button CreateEquipmentBonusAdButton(Transform parent)
        {
            var go = new GameObject("BonusAdButton");
            go.transform.SetParent(parent, false);
            var le = go.AddComponent<LayoutElement>();
            le.flexibleWidth = 1f;
            le.flexibleHeight = 1f;
            le.minHeight = 26f;
            le.preferredHeight = 32f;

            var img = go.AddComponent<Image>();
            img.color = new Color(0.18f, 0.16f, 0.08f, 0.96f);
            img.raycastTarget = true;
            if (buttonSprite != null)
            {
                img.sprite = buttonSprite;
                img.type = Image.Type.Sliced;
            }

            var btn = go.AddComponent<Button>();
            btn.targetGraphic = img;
            btn.onClick.AddListener(OnBonusLoadoutSlotAdClicked);
            go.AddComponent<TitanOrbitRewardedHotspot>();

            var labelGo = new GameObject("Label");
            labelGo.transform.SetParent(go.transform, false);
            var labelRt = labelGo.AddComponent<RectTransform>();
            labelRt.anchorMin = Vector2.zero;
            labelRt.anchorMax = Vector2.one;
            labelRt.offsetMin = new Vector2(6f, 2f);
            labelRt.offsetMax = new Vector2(-6f, -2f);
            var tmp = labelGo.AddComponent<TextMeshProUGUI>();
            tmp.text = TitanOrbitAdsGate.ShouldShowAds ? "WATCH AD" : "UNLOCK";
            tmp.fontSize = 11f;
            tmp.fontStyle = FontStyles.Bold;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = new Color(0.92f, 0.88f, 0.62f, 1f);
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            tmp.raycastTarget = false;
            if (fontAsset != null)
                tmp.font = fontAsset;

            go.SetActive(false);
            return btn;
        }

        /// <summary>Shows or hides one slot's WATCH AD button and paints UNLOCK vs WATCH AD.</summary>
        void SetEquipmentBonusAdButtonVisible(int index, bool visible)
        {
            if (equipmentBonusAdButtons == null || index < 0 || index >= equipmentBonusAdButtons.Length)
                return;
            Button btn = equipmentBonusAdButtons[index];
            if (btn == null)
                return;
            btn.gameObject.SetActive(visible);
            if (!visible)
                return;
            btn.interactable = !TitanOrbitRewardedAds.IsShowing;
            var label = btn.GetComponentInChildren<TextMeshProUGUI>();
            if (label != null)
                label.text = TitanOrbitAdsGate.ShouldShowAds ? "WATCH AD" : "UNLOCK";
        }

        /// <summary>
        /// Plays a rewarded ad (or instant-grants for remove-ads) then asks the server
        /// for the match-only extra slot. Failure leaves the row locked.
        /// </summary>
        void OnBonusLoadoutSlotAdClicked()
        {
            if (TitanOrbitRewardedAds.IsShowing)
                return;
            if (currentShip != null && currentShip.LoadoutBonusSlots > 0)
                return;

            SetBonusAdButtonsInteractable(false);
            TitanOrbitRewardedAds.Show(TitanOrbitRewardedAds.PlacementBonusSlot, result =>
            {
                SetBonusAdButtonsInteractable(true);
                if (result != TitanOrbitRewardedAdResult.Completed)
                    return;
                MoonOrbitRpcClient.ClaimRewardedBonusSlot();
                if (currentShip != null)
                    currentShip.InvalidateLoadoutCache();
                RefreshEquipmentSlots();
            });
        }

        /// <summary>Disables every bonus-ad button while a video is in flight.</summary>
        void SetBonusAdButtonsInteractable(bool interactable)
        {
            if (equipmentBonusAdButtons == null)
                return;
            for (int i = 0; i < equipmentBonusAdButtons.Length; i++)
            {
                if (equipmentBonusAdButtons[i] != null)
                    equipmentBonusAdButtons[i].interactable = interactable;
            }
        }

        /// <summary>
        /// Paints one compact owned Equipment card: accent, title, icon, colorful power bar, subline.
        /// Ability line-by-line stats are omitted (store purchase cards already show them).
        /// <paramref name="isPermanentBonus"/> is the extra capacity row (last visible
        /// slot when <c>LoadoutBonusSlots</c> is 1) — gold glass instead of navy Empty.
        /// </summary>
        private void RefreshSidebarEquipmentSlotRich(
            int index,
            bool filled,
            EquippedEquipmentEntry entry,
            StoreItemType itemType,
            ShipFamilyComponentEntry componentEntry,
            ShipFamilyDefinition family,
            int shipLevel,
            float trackWidth,
            SidebarEquipmentSlotUi slotUi,
            bool isPermanentBonus)
        {
            // --- Standard chrome first ---
            // A row that used to be the bonus slot must drop gold outline / title colour
            // before we paint this refresh, or the gold sticks after the extra moves.
            ApplyEquipmentSlotStandardFrame(index, slotUi);

            if (equipmentBgImages != null && index < equipmentBgImages.Length && equipmentBgImages[index] != null)
                equipmentBgImages[index].color = MoonDockEquipmentCardBg;

            Color accentColor = SidebarEquipmentEmptyAccent;
            if (filled)
            {
                if (entry.IsShipComponent && componentEntry != null)
                {
                    accentColor = ShipAbilityCategoryColors.GetPowerBreakdownStatColorForHud(
                        ShipComponentStoreData.GetAbilityColorStatIndex(componentEntry));
                }
                else
                {
                    accentColor = ShipAbilityCategoryColors.GetPowerBreakdownStatColorForHud(
                        StoreItemData.GetAbilityColorStatIndex(itemType));
                }
            }

            if (slotUi?.accentImage != null)
                slotUi.accentImage.color = accentColor;

            if (equipmentTitleTexts != null && index < equipmentTitleTexts.Length && equipmentTitleTexts[index] != null)
            {
                // Midline keeps "Empty" off the 3px accent — TMP Left is top-left and drew through it.
                equipmentTitleTexts[index].alignment = TextAlignmentOptions.MidlineLeft;
                if (!filled)
                    equipmentTitleTexts[index].text = "Empty";
                else if (entry.IsShipComponent && componentEntry != null)
                    equipmentTitleTexts[index].text = ShipComponentStoreData.GetDisplayName(componentEntry);
                else if (entry.IsShipComponent)
                    equipmentTitleTexts[index].text = ShipComponentStoreData.FormatComponentId(entry.ComponentId);
                else if (StoreItemData.IsLeveledStoreGood(itemType))
                {
                    int titleLevel = entry.itemLevel > 0
                        ? entry.itemLevel
                        : (StoreItemData.IsRocket(itemType) || StoreItemData.IsMine(itemType)
                            ? 1
                            : StoreItemData.DroneReferenceMaxLevel);
                    equipmentTitleTexts[index].text = StoreItemData.GetDisplayName(itemType, titleLevel);
                }
                else
                    equipmentTitleTexts[index].text = StoreItemData.GetShortDisplayName(itemType);
            }

            // Description intentionally unused — colorful power bar + store purchase cards carry the stats.
            if (equipmentDescTexts != null && index < equipmentDescTexts.Length && equipmentDescTexts[index] != null)
                equipmentDescTexts[index].text = string.Empty;

            if (slotUi?.sublineText != null)
            {
                // --- Origin caption ---
                // [TITAN-ORBIT] Every filled row names the planet it was bought at.
                // Weapons and fighter/mining drones also name that planet's bullet type.
                string planetName = filled
                    ? ResolveEquippedGearPlanetName(entry, family)
                    : string.Empty;

                if (filled && entry.IsShipComponent && componentEntry != null)
                {
                    int componentLevel = entry.itemLevel > 0 ? entry.itemLevel : shipLevel;
                    int sourceBank = ResolveEquippedComponentBulletBank(entry, family);
                    float power = ShipComponentStoreData.GetComponentPowerScore(
                        componentEntry, componentLevel, family, sourceBank);
                    slotUi.sublineText.text = AppendSellBackToMeta(
                        FormatEquippedComponentMeta(
                            componentEntry, family, componentLevel, power, sourceBank, planetName),
                        entry);
                    slotUi.sublineText.gameObject.SetActive(true);
                }
                else if (filled && StoreItemData.IsDrone(itemType))
                {
                    int droneLevel = entry.itemLevel > 0
                        ? entry.itemLevel
                        : StoreItemData.DroneReferenceMaxLevel;
                    int maxHp = StoreItemData.GetDroneMaxHp(itemType, droneLevel);
                    string hpLine = StoreItemData.IsLeveledDrone(itemType)
                        ? $"Lv.{droneLevel} · {entry.remainingCharges}/{maxHp} HP"
                        : $"{entry.remainingCharges}/{maxHp} HP";
                    string origin = FormatLoadoutOriginLine(
                        planetName, ResolveDroneBulletTypeName(entry, family));
                    slotUi.sublineText.text = JoinOriginAndStats(
                        origin, AppendSellBackCaption(hpLine, entry));
                    slotUi.sublineText.gameObject.SetActive(true);
                }
                else if (filled && StoreItemData.IsRocket(itemType))
                {
                    int rocketLevel = entry.itemLevel > 0 ? entry.itemLevel : 1;
                    slotUi.sublineText.text = JoinOriginAndStats(
                        planetName,
                        AppendSellBackCaption($"Lv.{rocketLevel} · \u00d7{entry.remainingCharges}", entry));
                    slotUi.sublineText.gameObject.SetActive(true);
                }
                else if (filled && StoreItemData.IsMine(itemType))
                {
                    int mineLevel = entry.itemLevel > 0 ? entry.itemLevel : 1;
                    slotUi.sublineText.text = JoinOriginAndStats(
                        planetName,
                        AppendSellBackCaption($"Lv.{mineLevel} · \u00d7{entry.remainingCharges}", entry));
                    slotUi.sublineText.gameObject.SetActive(true);
                }
                else if (filled && !entry.IsShipComponent)
                {
                    slotUi.sublineText.text = JoinOriginAndStats(
                        planetName,
                        AppendSellBackCaption($"\u00d7{entry.remainingCharges} charges", entry));
                    slotUi.sublineText.gameObject.SetActive(true);
                }
                else
                {
                    slotUi.sublineText.text = "Buy from store";
                    slotUi.sublineText.gameObject.SetActive(true);
                }
            }

            bool showComponentPowerBar = filled && entry.IsShipComponent && componentEntry != null;
            if (slotUi?.statsFooter != null)
                slotUi.statsFooter.SetActive(showComponentPowerBar);
            if (slotUi?.powerBar != null)
            {
                slotUi.powerBar.gameObject.SetActive(showComponentPowerBar);
                if (showComponentPowerBar)
                {
                    // Same Extra Level as the numbers on this card, then the same-profile part ceiling.
                    int componentLevel = entry.itemLevel > 0 ? entry.itemLevel : shipLevel;
                    string partCategory = ShipFamilyPowerBarNorm.ResolveComponentCompareCategory(
                        componentEntry.componentId);
                    ShipPowerBarStatMaxes componentMaxes = ShipFamilyPowerBarNorm.GetComponentMaxPerStat(
                        componentLevel,
                        s_ComponentFamilyBankResolver,
                        partCategory);
                    slotUi.powerBar.ConfigureLayoutScale(1f, 1f);
                    slotUi.powerBar.ApplyEquipmentBreakdown(
                        ShipComponentStoreData.GetPowerBreakdown(
                            componentEntry,
                            componentLevel,
                            family,
                            ResolveEquippedComponentBulletBank(entry, family)),
                        in componentMaxes,
                        trackWidth,
                        ShipFamilyPowerBarNorm.FormatComponentLeaderKey(
                            family != null ? family.familyId : null,
                            componentEntry.componentId),
                        componentLevel,
                        partCategory);
                }
            }

            if (slotUi != null)
            {
                if (filled && entry.IsShipComponent && componentEntry != null)
                {
                    ApplyMoonDockEquipmentTileIcon(
                        slotUi.iconImage,
                        slotUi.iconGlyph,
                        ShipComponentStoreData.GetMenuPreviewSprite(
                            family,
                            componentEntry,
                            currentShip != null ? currentShip.ShipTeam : TeamManager.Team.None),
                        ShipComponentStoreData.GetIconGlyph(componentEntry));
                    if (slotUi.iconRoot != null)
                        slotUi.iconRoot.SetActive(true);
                }
                else if (filled)
                {
                    ApplyMoonDockEquipmentTileIcon(
                        slotUi.iconImage,
                        slotUi.iconGlyph,
                        StoreItemData.GetMenuPreviewSprite(
                            itemType,
                            currentShip != null ? currentShip.ShipTeam : TeamManager.Team.None,
                            family),
                        StoreItemData.GetIconGlyph(itemType));
                    if (slotUi.iconRoot != null)
                        slotUi.iconRoot.SetActive(true);
                }
                else if (slotUi.iconRoot != null)
                    slotUi.iconRoot.SetActive(false);

                ApplyEquipmentSlotHeaderMetrics(slotUi, filled);
            }

            if (equipmentDeleteButtons != null && index < equipmentDeleteButtons.Length && equipmentDeleteButtons[index] != null)
            {
                equipmentDeleteButtons[index].gameObject.SetActive(filled);
                equipmentDeleteButtons[index].interactable = filled;
            }

            // --- Variable card height ---
            // Empty = accent + title + one hint line (tall enough that text clears the rail).
            // Filled = glance card. Non-component rows have no power-bar footer.
            if (slotUi?.cardLayout != null)
            {
                float h;
                if (!filled)
                    h = SidebarEquipmentSlotCardHeightEmpty;
                else
                {
                    h = SidebarEquipmentSlotCardHeight;
                    if (!showComponentPowerBar)
                        h -= SidebarEquipmentStatsFooterHeight + 2f;
                }
                slotUi.cardLayout.preferredHeight = h;
                slotUi.cardLayout.minHeight = h;
            }

            // --- Permanent bonus plate ---
            // Last after item copy so we only override chrome (and empty title / subline).
            if (isPermanentBonus)
                ApplyEquipmentSlotPermanentBonusLook(index, slotUi, filled);
        }

        /// <summary>
        /// Sizes the title/meta header for a filled glance card vs a short empty slot.
        /// Empty slots keep one hint line; filled slots keep the two-line item meta.
        /// Called from <see cref="RefreshSidebarEquipmentSlotRich"/> after icon visibility is set.
        /// </summary>
        /// <param name="slotUi">Rich-layout refs for this row.</param>
        /// <param name="filled">True when a card / component occupies the slot.</param>
        void ApplyEquipmentSlotHeaderMetrics(SidebarEquipmentSlotUi slotUi, bool filled)
        {
            if (slotUi == null)
                return;

            // --- Header row ---
            // Empty: no icon, so the row only needs title + one hint line.
            // Filled: icon column is ~52px; header matches that so the name sits mid-row.
            if (slotUi.headerRow != null)
            {
                var headerLe = slotUi.headerRow.GetComponent<LayoutElement>();
                if (headerLe != null)
                {
                    float hh = filled ? SidebarEquipmentHeaderHeight : SidebarEquipmentHeaderHeightEmpty;
                    headerLe.preferredHeight = hh;
                    headerLe.minHeight = filled ? SidebarEquipmentIconMinHeight : SidebarEquipmentHeaderHeightEmpty;
                }
            }

            // --- Hint / meta line ---
            // The same TMP is "Buy from store" when empty and "Lv.3 · Weapon" when filled.
            // Empty uses one short line so it cannot shove "Empty" up into the accent rail.
            if (slotUi.sublineText == null)
                return;

            var subLe = slotUi.sublineText.GetComponent<LayoutElement>();
            if (subLe != null)
            {
                subLe.preferredHeight = filled ? 24f : SidebarEquipmentEmptySublineHeight;
                subLe.minHeight = filled ? 18f : 12f;
            }
            slotUi.sublineText.maxVisibleLines = filled ? 2 : 1;
            // Filled meta is two explicit lines (origin, then level). Wrapping would let a
            // long "Aetheris · Fireballs" steal the stats line. Ellipsis clips the origin instead.
            slotUi.sublineText.enableWordWrapping = false;
            slotUi.sublineText.alignment = TextAlignmentOptions.MidlineLeft;
        }

        /// <summary>
        /// Restores cool-navy card chrome after a row stops being the extra bonus slot.
        /// Title / subline colour reset here; callers still write the actual copy.
        /// </summary>
        /// <param name="index">Zero-based equipment row.</param>
        /// <param name="slotUi">Rich-layout refs, or null on the legacy grid.</param>
        void ApplyEquipmentSlotStandardFrame(int index, SidebarEquipmentSlotUi slotUi)
        {
            ApplyEquipmentSlotOutline(slotUi, index, bonusLook: false);
            if (equipmentTitleTexts != null && index < equipmentTitleTexts.Length && equipmentTitleTexts[index] != null)
                equipmentTitleTexts[index].color = Color.white;
            if (slotUi?.sublineText != null)
                slotUi.sublineText.color = SidebarEquipmentSublineColor;
        }

        /// <summary>
        /// Gold glass on the extra loadout row so it never reads as another Empty.
        /// Filled items keep their name and category accent — only the plate changes.
        /// Empty rows show "+1 BONUS" / "Permanent extra slot".
        /// </summary>
        /// <param name="index">Zero-based equipment row (last visible when bonus is granted).</param>
        /// <param name="slotUi">Rich-layout refs, or null on the legacy grid.</param>
        /// <param name="filled">True when a card / component already occupies the extra slot.</param>
        void ApplyEquipmentSlotPermanentBonusLook(int index, SidebarEquipmentSlotUi slotUi, bool filled)
        {
            // --- Warm plate ---
            if (equipmentBgImages != null && index < equipmentBgImages.Length && equipmentBgImages[index] != null)
                equipmentBgImages[index].color = SidebarEquipmentBonusBg;

            if (slotUi?.accentImage != null && !filled)
                slotUi.accentImage.color = SidebarEquipmentBonusAccent;

            ApplyEquipmentSlotOutline(slotUi, index, bonusLook: true);

            if (equipmentBorderImages != null && index < equipmentBorderImages.Length && equipmentBorderImages[index] != null)
            {
                equipmentBorderImages[index].enabled = true;
                equipmentBorderImages[index].color = SidebarEquipmentBonusOutline;
            }

            // --- Empty copy ---
            // Occupied bonus rows keep the item name; only the empty extra needs a label.
            if (filled)
                return;

            if (equipmentTitleTexts != null && index < equipmentTitleTexts.Length && equipmentTitleTexts[index] != null)
            {
                equipmentTitleTexts[index].text = BonusSlotEmptyTitle;
                equipmentTitleTexts[index].color = SidebarEquipmentBonusTitle;
            }
            if (slotUi?.sublineText != null)
            {
                // Orbit Unlocked keeps the extra every match; an ad claim lasts this match only.
                slotUi.sublineText.text = TitanOrbitEntitlements.IsOrbitUnlockedOwned
                    ? BonusSlotEmptySubline
                    : "Match bonus slot";
                slotUi.sublineText.color = SidebarEquipmentBonusTitle;
                slotUi.sublineText.gameObject.SetActive(true);
            }
        }

        /// <summary>
        /// Sets the UGUI Outline on one equipment card. Gold + a slightly thicker
        /// stroke for the bonus row; ice-white hairline for regular slots.
        /// </summary>
        void ApplyEquipmentSlotOutline(SidebarEquipmentSlotUi slotUi, int index, bool bonusLook)
        {
            Outline outline = slotUi != null ? slotUi.outline : null;
            if (outline == null
                && equipmentBoxes != null
                && index >= 0
                && index < equipmentBoxes.Length
                && equipmentBoxes[index] != null)
            {
                outline = equipmentBoxes[index].GetComponent<Outline>();
            }
            if (outline == null)
                return;

            outline.effectColor = bonusLook ? SidebarEquipmentBonusOutline : MoonDockStoreCardFrameColor;
            outline.effectDistance = bonusLook ? new Vector2(1.5f, 1.5f) : new Vector2(1f, 1f);
        }

        private void UpdateLegacyOrbitStorePanelTop(int cardSlotCount, int equipmentSlotCount)
        {
            if (_moonDockLayoutActive || slotPanelRect == null || equipmentPanelRect == null || storePanelRect == null)
                return;

            int cardRows = Mathf.Max(1, Mathf.Min(MaxSlotRows / SlotGridColumns, Mathf.CeilToInt((float)cardSlotCount / SlotGridColumns)));
            float cardGridTotalH = cardRows * SlotCardHeight + (cardRows - 1) * SlotCellSpacing;
            float cardPanelHeight = SlotPanelHeaderHeight + 8f + cardGridTotalH + 12f;

            int equipmentRows = Mathf.Max(1, Mathf.Min(MaxSlotRows / SlotGridColumns, Mathf.CeilToInt((float)equipmentSlotCount / SlotGridColumns)));
            float equipmentGridTotalH = equipmentRows * SlotCardHeight + (equipmentRows - 1) * SlotCellSpacing;
            float equipmentPanelHeight = SlotPanelHeaderHeight + 8f + equipmentGridTotalH + 12f;

            slotPanelRect.offsetMin = new Vector2(12f, -(cardPanelHeight));
            slotPanelRect.offsetMax = new Vector2(-12f, 0f);
            if (slotGridRect != null)
                slotGridRect.sizeDelta = new Vector2(-24f, cardGridTotalH);

            equipmentPanelRect.offsetMin = new Vector2(12f, -(cardPanelHeight + 8f + equipmentPanelHeight));
            equipmentPanelRect.offsetMax = new Vector2(-12f, -(cardPanelHeight + 8f));
            if (equipmentGridRect != null)
                equipmentGridRect.sizeDelta = new Vector2(-24f, equipmentGridTotalH);

            float storePanelTop = cardPanelHeight + equipmentPanelHeight + 16f;
            storePanelRect.offsetMax = new Vector2(-12f, -storePanelTop);
        }

        /// <summary>
        /// Sizes the left-dock Equipment host from each compact card's LayoutElement height.
        /// Rich mode stacks cards manually (no LayoutGroup) so empty/expanded heights can differ.
        /// </summary>
        private void ApplySidebarEquipmentGridLayout(int slotCount)
        {
            if (equipmentGridRoot == null)
                return;

            float equipmentGridTotalH;

            if (_equipmentSlotRichLayoutActive)
            {
                // --- Variable-height list without LayoutGroup ---
                ClearSidebarListLayoutGroups(equipmentGridRoot);
                equipmentGridTotalH = StackSidebarCardsManually(
                    equipmentBoxes,
                    slotCount,
                    SidebarSlotCellSpacing,
                    SidebarEquipmentSlotCardHeightEmpty);
            }
            else
            {
                // --- Legacy equal-cell grid ---
                var gridLayout = EnsureSidebarEqualCellGridLayout(equipmentGridRoot);
                if (gridLayout == null)
                    return;

                int rows = Mathf.Max(1, Mathf.Min(MaxSlotRows, slotCount));
                float cardHeight = SidebarSlotCardHeight;
                equipmentGridTotalH = rows * cardHeight + (rows - 1) * SidebarSlotCellSpacing;
                gridLayout.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
                gridLayout.constraintCount = SidebarSlotColumns;
                gridLayout.cellSize = new Vector2(SidebarSlotCardWidth, cardHeight);
                gridLayout.spacing = new Vector2(SidebarSlotCellSpacing, SidebarSlotCellSpacing);
                gridLayout.childAlignment = TextAnchor.UpperCenter;
            }

            if (equipmentPanelRect != null)
            {
                float equipmentPanelHeight = equipmentGridTotalH;
                var equipmentLe = equipmentPanel.GetComponent<LayoutElement>();
                if (equipmentLe == null)
                    equipmentLe = equipmentPanel.AddComponent<LayoutElement>();
                equipmentLe.preferredHeight = equipmentPanelHeight;
                equipmentLe.minHeight = equipmentPanelHeight;
                equipmentLe.flexibleHeight = 0f;
                equipmentLe.flexibleWidth = 1f;
            }

            if (equipmentGridRect != null)
            {
                equipmentGridRect.anchorMin = new Vector2(0f, 1f);
                equipmentGridRect.anchorMax = new Vector2(1f, 1f);
                equipmentGridRect.pivot = new Vector2(0.5f, 1f);
                equipmentGridRect.anchoredPosition = Vector2.zero;
                equipmentGridRect.sizeDelta = new Vector2(0f, equipmentGridTotalH);
                var gridLe = equipmentGridRoot.GetComponent<LayoutElement>();
                if (gridLe == null)
                    gridLe = equipmentGridRoot.AddComponent<LayoutElement>();
                gridLe.preferredHeight = equipmentGridTotalH;
                gridLe.minHeight = equipmentGridTotalH;
                gridLe.flexibleHeight = 0f;
            }

            if (orbitDockSidebar != null && orbitDockSidebar.EquipmentHost != null)
            {
                var equipmentHostLe = orbitDockSidebar.EquipmentHost.GetComponent<LayoutElement>();
                if (equipmentHostLe != null)
                {
                    float hostH = equipmentGridTotalH;
                    equipmentHostLe.preferredHeight = hostH;
                    equipmentHostLe.minHeight = hostH;
                }
            }
        }

        private void OnCardSpinClick()
        {
            if (IsPlanetStoreLocked())
                return;
            if (currentShip == null || currentPlanet == null || CardShopSystem.Instance == null) return;
            NotifyServerPlanetStoreOpen();
            // [TITAN-ORBIT] ECS path — skip NGO NetworkObject gates (stubs always fail IsSpawned).
            if (OrbitStationEcsContext.UseEcsStoreRpc)
            {
                CardShopSystem.Instance.CardSpinServerRpc(0, 0);
                pendingGemsRequest = true;
                if (HomePlanetStoreSystem.Instance != null)
                    HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
                return;
            }
            var planetNo = currentPlanet.GetComponent<Unity.Netcode.NetworkObject>();
            if (planetNo == null || !planetNo.IsSpawned) return;
            var shipNo = currentShip.GetComponent<Unity.Netcode.NetworkObject>();
            if (shipNo == null || !shipNo.IsSpawned) return;
            CardShopSystem.Instance.CardSpinServerRpc(planetNo.NetworkObjectId, shipNo.NetworkObjectId);
            pendingGemsRequest = true;
            if (HomePlanetStoreSystem.Instance != null) HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
        }

        private void OnTakeSpinOffer(int index)
        {
            if (IsPlanetStoreLocked())
                return;
            if (currentShip == null || currentPlanet == null || CardShopSystem.Instance == null) return;
            NotifyServerPlanetStoreOpen();
            if (cardEntries == null || index < 0 || index >= cardEntries.Length) return;
            CardData card = cardEntries[index];
            if (card == null) return;
            if (OrbitStationEcsContext.UseEcsStoreRpc)
            {
                CardShopSystem.Instance.PurchaseCardServerRpc(0, 0, card.GetStableCardId());
                pendingGemsRequest = true;
                if (HomePlanetStoreSystem.Instance != null)
                    HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
                return;
            }
            var planetNo = currentPlanet.GetComponent<Unity.Netcode.NetworkObject>();
            if (planetNo == null || !planetNo.IsSpawned) return;
            var shipNo = currentShip.GetComponent<Unity.Netcode.NetworkObject>();
            if (shipNo == null || !shipNo.IsSpawned) return;
            CardShopSystem.Instance.PurchaseCardServerRpc(planetNo.NetworkObjectId, shipNo.NetworkObjectId, card.GetStableCardId());
            pendingGemsRequest = true;
            if (HomePlanetStoreSystem.Instance != null) HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
        }

        private bool _moonDockReparentDone;

        private void EnsureMoonDockChromeExists()
        {
            if (_moonDockChromeReady && moonDockCenterBackdrop != null)
            {
                EnsureMoonDockTitleBarExists();
                EnsureMoonDockCloseButtonExists();
                CreateMoonDockGearHost();
                return;
            }

            moonDockCenterBackdrop = new GameObject("MoonDockCenterBackdrop");
            moonDockCenterBackdrop.transform.SetParent(transform, false);
            var bdRt = moonDockCenterBackdrop.AddComponent<RectTransform>();
            bdRt.anchorMin = Vector2.zero;
            bdRt.anchorMax = Vector2.one;
            bdRt.offsetMin = bdRt.offsetMax = Vector2.zero;
            var bdImg = moonDockCenterBackdrop.AddComponent<Image>();
            bdImg.color = new Color(0f, 0f, 0f, 0.45f);
            bdImg.raycastTarget = true;

            moonDockSplitRow = new GameObject("MoonDockSplitRow").AddComponent<RectTransform>();
            moonDockSplitRow.SetParent(moonDockCenterBackdrop.transform, false);
            moonDockSplitRow.anchorMin = new Vector2(MoonDockPanelLeft, MoonDockPanelBottom);
            moonDockSplitRow.anchorMax = new Vector2(MoonDockPanelRight, MoonDockPanelTop);
            moonDockSplitRow.offsetMin = moonDockSplitRow.offsetMax = Vector2.zero;
            var splitHlg = moonDockSplitRow.gameObject.AddComponent<HorizontalLayoutGroup>();
            splitHlg.spacing = 10f;
            splitHlg.padding = new RectOffset(0, 0, 0, 0);
            splitHlg.childAlignment = TextAnchor.UpperLeft;
            splitHlg.childControlWidth = true;
            splitHlg.childControlHeight = true;
            splitHlg.childForceExpandWidth = false;
            splitHlg.childForceExpandHeight = true;

            moonDockSidebarHost = new GameObject("MoonDockSidebarHost").AddComponent<RectTransform>();
            moonDockSidebarHost.SetParent(moonDockSplitRow, false);
            var sidebarHostLe = moonDockSidebarHost.gameObject.AddComponent<LayoutElement>();
            sidebarHostLe.preferredWidth = OrbitDockSidebarPanelUI.PanelWidth;
            sidebarHostLe.minWidth = OrbitDockSidebarPanelUI.PanelWidth;
            sidebarHostLe.flexibleWidth = 0f;
            sidebarHostLe.flexibleHeight = 1f;

            var sidebarGo = new GameObject("OrbitDockSidebarPanel");
            sidebarGo.transform.SetParent(moonDockSidebarHost, false);
            var sidebarRt = sidebarGo.AddComponent<RectTransform>();
            sidebarRt.anchorMin = Vector2.zero;
            sidebarRt.anchorMax = Vector2.one;
            sidebarRt.offsetMin = Vector2.zero;
            sidebarRt.offsetMax = Vector2.zero;
            orbitDockSidebar = sidebarGo.AddComponent<OrbitDockSidebarPanelUI>();
            orbitDockSidebar.ConfigureVisuals(panelBackgroundSprite, buttonSprite, fontAsset);
            orbitDockSidebar.BindStation(this);
            orbitDockSidebar.BindNavigation(OnSidebarNavSelected);
            orbitDockSidebar.BindAutoDeposit(OnAutoDepositToggleChanged);
            orbitDockSidebar.BindHealingBullets(OnHealingBulletsToggleChanged);
            orbitDockSidebar.EnsureBuilt();

            moonDockMainHost = new GameObject("MoonDockMainHost").AddComponent<RectTransform>();
            moonDockMainHost.SetParent(moonDockSplitRow, false);
            var mainHostLe = moonDockMainHost.gameObject.AddComponent<LayoutElement>();
            mainHostLe.flexibleWidth = 1f;
            mainHostLe.minWidth = 280f;
            mainHostLe.flexibleHeight = 1f;

            var cardsScrollGo = new GameObject("MoonDockCardsScroll");
            cardsScrollGo.transform.SetParent(moonDockMainHost, false);
            var cardsScrollRt = cardsScrollGo.AddComponent<RectTransform>();
            cardsScrollRt.anchorMin = Vector2.zero;
            cardsScrollRt.anchorMax = Vector2.one;
            cardsScrollRt.offsetMin = cardsScrollRt.offsetMax = Vector2.zero;
            var cardsScrollLe = cardsScrollGo.AddComponent<LayoutElement>();
            cardsScrollLe.flexibleWidth = 1f;
            cardsScrollLe.flexibleHeight = 1f;
            moonDockCardsScroll = cardsScrollGo.AddComponent<ScrollRect>();
            moonDockCardsScroll.horizontal = false;
            moonDockCardsScroll.vertical = true;
            moonDockCardsScroll.movementType = ScrollRect.MovementType.Clamped;
            var cardsVp = new GameObject("Viewport");
            cardsVp.transform.SetParent(cardsScrollGo.transform, false);
            var cardsVpRt = cardsVp.AddComponent<RectTransform>();
            cardsVpRt.anchorMin = Vector2.zero;
            cardsVpRt.anchorMax = Vector2.one;
            cardsVpRt.offsetMin = Vector2.zero;
            cardsVpRt.offsetMax = Vector2.zero;
            cardsVp.AddComponent<RectMask2D>();
            var cardsVpImg = cardsVp.AddComponent<Image>();
            cardsVpImg.color = new Color(1f, 1f, 1f, 0.02f);
            moonDockCardsScroll.viewport = cardsVpRt;

            moonDockCenterCardsHost = new GameObject("MoonDockCardsHost").AddComponent<RectTransform>();
            moonDockCenterCardsHost.SetParent(cardsVp.transform, false);
            moonDockCenterCardsHost.anchorMin = new Vector2(0f, 1f);
            moonDockCenterCardsHost.anchorMax = new Vector2(1f, 1f);
            moonDockCenterCardsHost.pivot = new Vector2(0.5f, 1f);
            moonDockCenterCardsHost.anchoredPosition = Vector2.zero;
            moonDockCenterCardsHost.sizeDelta = new Vector2(0f, 1200f);
            var cardsHostBg = moonDockCenterCardsHost.gameObject.AddComponent<Image>();
            cardsHostBg.color = new Color(0.012f, 0.016f, 0.028f, 1f);
            if (panelBackgroundSprite != null) { cardsHostBg.sprite = panelBackgroundSprite; cardsHostBg.type = panelBackgroundSprite.border.sqrMagnitude > 0 ? Image.Type.Sliced : Image.Type.Simple; }
            var cardsVlg = moonDockCenterCardsHost.gameObject.AddComponent<VerticalLayoutGroup>();
            cardsVlg.spacing = 10f;
            cardsVlg.childAlignment = TextAnchor.UpperCenter;
            cardsVlg.childControlWidth = true;
            cardsVlg.childControlHeight = true;
            cardsVlg.childForceExpandWidth = true;
            cardsVlg.childForceExpandHeight = true;
            cardsVlg.padding = new RectOffset(20, 20, 18, 18);
            var cardsFitter = moonDockCenterCardsHost.gameObject.AddComponent<ContentSizeFitter>();
            cardsFitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            cardsFitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            moonDockCardsScroll.content = moonDockCenterCardsHost;

            CreateMoonDockGearHost();

            moonDockCenterShipsHost = new GameObject("MoonDockShipsHost").AddComponent<RectTransform>();
            moonDockCenterShipsHost.SetParent(moonDockMainHost, false);
            var shipsHostRt = moonDockCenterShipsHost;
            shipsHostRt.anchorMin = Vector2.zero;
            shipsHostRt.anchorMax = Vector2.one;
            shipsHostRt.offsetMin = shipsHostRt.offsetMax = Vector2.zero;
            var shipsHostLe = moonDockCenterShipsHost.gameObject.AddComponent<LayoutElement>();
            shipsHostLe.flexibleWidth = 1f;
            shipsHostLe.flexibleHeight = 1f;
            var shipsHostBg = moonDockCenterShipsHost.gameObject.AddComponent<Image>();
            shipsHostBg.color = new Color(0.012f, 0.016f, 0.028f, 1f);
            shipsHostBg.raycastTarget = false;
            if (panelBackgroundSprite != null) { shipsHostBg.sprite = panelBackgroundSprite; shipsHostBg.type = panelBackgroundSprite.border.sqrMagnitude > 0 ? Image.Type.Sliced : Image.Type.Simple; }
            var shipsHostVlg = moonDockCenterShipsHost.gameObject.AddComponent<VerticalLayoutGroup>();
            shipsHostVlg.childAlignment = TextAnchor.UpperCenter;
            shipsHostVlg.childControlWidth = true;
            shipsHostVlg.childControlHeight = true;
            shipsHostVlg.childForceExpandWidth = true;
            shipsHostVlg.childForceExpandHeight = true;
            shipsHostVlg.padding = new RectOffset(12, 12, 16, 16);
            shipsHostVlg.spacing = 4f;

            EnsureMoonDockTitleBarExists();
            EnsureMoonDockCloseButtonExists();

            _moonDockChromeReady = true;
            moonDockCenterBackdrop.SetActive(false);
        }

        /// <summary>Full-panel GEAR scroll so the purchase grid is not stacked under card spin.</summary>
        void CreateMoonDockGearHost()
        {
            if (moonDockMainHost == null || moonDockGearScroll != null)
                return;

            var gearScrollGo = new GameObject("MoonDockGearScroll");
            gearScrollGo.transform.SetParent(moonDockMainHost, false);
            var gearScrollRt = gearScrollGo.AddComponent<RectTransform>();
            gearScrollRt.anchorMin = Vector2.zero;
            gearScrollRt.anchorMax = Vector2.one;
            gearScrollRt.offsetMin = gearScrollRt.offsetMax = Vector2.zero;
            var gearScrollLe = gearScrollGo.AddComponent<LayoutElement>();
            gearScrollLe.flexibleWidth = 1f;
            gearScrollLe.flexibleHeight = 1f;
            moonDockGearScroll = gearScrollGo.AddComponent<ScrollRect>();
            moonDockGearScroll.horizontal = false;
            moonDockGearScroll.vertical = true;
            moonDockGearScroll.movementType = ScrollRect.MovementType.Clamped;
            var gearVp = new GameObject("Viewport");
            gearVp.transform.SetParent(gearScrollGo.transform, false);
            var gearVpRt = gearVp.AddComponent<RectTransform>();
            gearVpRt.anchorMin = Vector2.zero;
            gearVpRt.anchorMax = Vector2.one;
            gearVpRt.offsetMin = Vector2.zero;
            gearVpRt.offsetMax = Vector2.zero;
            gearVp.AddComponent<RectMask2D>();
            var gearVpImg = gearVp.AddComponent<Image>();
            gearVpImg.color = new Color(1f, 1f, 1f, 0.02f);
            moonDockGearScroll.viewport = gearVpRt;

            moonDockCenterGearHost = new GameObject("MoonDockGearHost").AddComponent<RectTransform>();
            moonDockCenterGearHost.SetParent(gearVp.transform, false);
            moonDockCenterGearHost.anchorMin = Vector2.zero;
            moonDockCenterGearHost.anchorMax = Vector2.one;
            moonDockCenterGearHost.offsetMin = Vector2.zero;
            moonDockCenterGearHost.offsetMax = Vector2.zero;
            var gearHostBg = moonDockCenterGearHost.gameObject.AddComponent<Image>();
            gearHostBg.color = new Color(0.012f, 0.016f, 0.028f, 1f);
            if (panelBackgroundSprite != null)
            {
                gearHostBg.sprite = panelBackgroundSprite;
                gearHostBg.type = panelBackgroundSprite.border.sqrMagnitude > 0 ? Image.Type.Sliced : Image.Type.Simple;
            }

            var gearVlg = moonDockCenterGearHost.gameObject.AddComponent<VerticalLayoutGroup>();
            gearVlg.spacing = 8f;
            gearVlg.childAlignment = TextAnchor.UpperCenter;
            gearVlg.childControlWidth = true;
            gearVlg.childControlHeight = true;
            gearVlg.childForceExpandWidth = true;
            gearVlg.childForceExpandHeight = true;
            gearVlg.padding = new RectOffset(16, 16, 14, 14);
            moonDockGearScroll.content = moonDockCenterGearHost;
            gearScrollGo.SetActive(false);
        }

        /// <summary>
        /// "Orbit Menu" title bar above the dock and the main panel.
        /// It stays up on SHIPS, GEAR, and CARDS.
        /// </summary>
        private void EnsureMoonDockTitleBarExists()
        {
            if (moonDockCenterBackdrop == null || moonDockSplitRow == null || _moonDockTitleBar != null)
                return;

            SpinCardShiftVisuals visuals = GetSpinCardShiftVisuals();
            TMP_FontAsset font = visuals != null && visuals.rajdhaniBold != null
                ? visuals.rajdhaniBold
                : ShipStatTooltipChrome.ResolveRajdhani();
            _moonDockTitleBar = OrbitMenuTitleBar.Build(moonDockCenterBackdrop.transform, OrbitMenuTitle, font);
            var bar = (RectTransform)_moonDockTitleBar.transform;
            bar.anchorMin = new Vector2(MoonDockPanelLeft, MoonDockTitleBottom);
            bar.anchorMax = new Vector2(MoonDockPanelRight, MoonDockTitleTop);
            bar.offsetMin = bar.offsetMax = Vector2.zero;
            // Right after the panels, so the × at the end of this bar still draws on top.
            bar.SetSiblingIndex(moonDockSplitRow.GetSiblingIndex() + 1);
        }

        /// <summary>
        /// Lights the title bar and its × in the player's team color.
        /// Runs on every open: the menu is built before the player has a team, and the team can
        /// change between matches.
        /// </summary>
        void ApplyMoonDockTeamColor()
        {
            if (_moonDockTitleBar == null)
                return;

            _moonDockTitleBar.SetTeam(ClientTeamFlowState.ResolvePresentationTeam(
                currentShip != null ? TeamManager.ToTeamId(currentShip.ShipTeam) : TeamId.None));

            if (moonDockCloseButton != null && moonDockCloseButton.targetGraphic != null)
            {
                Color plate = _moonDockTitleBar.AccentColor;
                plate.a = MoonDockClosePlateAlpha;
                moonDockCloseButton.targetGraphic.color = plate;
            }
        }

        private void EnsureMoonDockCloseButtonExists()
        {
            if (moonDockCenterBackdrop == null || moonDockCloseButton != null) return;

            var go = new GameObject("MoonDockClose");
            go.transform.SetParent(moonDockCenterBackdrop.transform, false);
            go.AddComponent<RectTransform>();
            var img = go.AddComponent<Image>();
            // See-through, so the title bar's right brackets frame the button.
            // ApplyMoonDockTeamColor sets the hue.
            img.color = new Color(1f, 1f, 1f, MoonDockClosePlateAlpha);
            if (buttonSprite != null) { img.sprite = buttonSprite; img.type = Image.Type.Sliced; }
            moonDockCloseButton = go.AddComponent<Button>();
            var colors = moonDockCloseButton.colors;
            colors.normalColor = colors.selectedColor = new Color(1f, 1f, 1f, 0.3f);
            colors.highlightedColor = new Color(1f, 1f, 1f, 0.8f);
            colors.pressedColor = Color.white;
            moonDockCloseButton.colors = colors;
            moonDockCloseButton.onClick.AddListener(CloseMoonDockMenu);
            var textGo = new GameObject("Text");
            textGo.transform.SetParent(go.transform, false);
            var tr = textGo.AddComponent<RectTransform>();
            tr.anchorMin = Vector2.zero;
            tr.anchorMax = Vector2.one;
            tr.offsetMin = Vector2.zero;
            tr.offsetMax = Vector2.zero;
            var tmp = textGo.AddComponent<TextMeshProUGUI>();
            tmp.text = "\u00d7";
            tmp.fontStyle = FontStyles.Bold;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = new Color(0.92f, 0.94f, 0.98f, 1f);
            tmp.raycastTarget = false;
            if (fontAsset != null) tmp.font = fontAsset;
            _moonDockCloseLabel = tmp;
            ApplyMoonDockCloseButtonLayout();
        }

        /// <summary>
        /// Centers the × in the right end of the title bar instead of in the screen corner,
        /// where a thumb cannot reach it. Touch play also gets a wider button and a hit pad
        /// that covers the empty strips above, below and beside the bar.
        /// Runs on every open because the safe area flips when the phone is turned around.
        /// </summary>
        void ApplyMoonDockCloseButtonLayout()
        {
            if (moonDockCloseButton == null)
                return;

            bool touch = TitanOrbit.Shared.TitanOrbitTouchPlay.IsActive;

            // --- Anchor: end of the bar, or the notch / rounded corner if that reaches further in ---
            float safeRight = Mathf.Clamp01(Screen.safeArea.xMax / Mathf.Max(1f, Screen.width));
            float right = Mathf.Min(MoonDockPanelRight, safeRight);

            // Same inset above, below and beside the ×, so it sits evenly in the bar.
            const float inset = OrbitMenuTitleBar.BracketInset;
            var rt = (RectTransform)moonDockCloseButton.transform;
            rt.anchorMin = new Vector2(right, MoonDockTitleBottom);
            rt.anchorMax = new Vector2(right, MoonDockTitleTop);
            rt.pivot = new Vector2(1f, 0.5f);
            rt.anchoredPosition = new Vector2(-inset, 0f);
            rt.sizeDelta = new Vector2(touch ? 96f : 44f, -2f * inset);

            // [UNITY] raycastPadding is left, bottom, right, top. Negative grows the hit area.
            // It stops at the panel's top edge so it never steals a tap from the card underneath.
            if (moonDockCloseButton.targetGraphic != null)
            {
                float screenHeight = moonDockCenterBackdrop != null
                    ? ((RectTransform)moonDockCenterBackdrop.transform).rect.height
                    : 0f;
                float above = (1f - MoonDockTitleTop) * screenHeight + inset;
                float below = (MoonDockTitleBottom - MoonDockPanelTop) * screenHeight + inset;
                moonDockCloseButton.targetGraphic.raycastPadding = touch
                    ? new Vector4(-20f, -below, -28f, -above)
                    : Vector4.zero;
            }

            if (_moonDockCloseLabel != null)
                _moonDockCloseLabel.fontSize = touch ? 40f : 30f;
        }

        private void EnterMoonDockLayout()
        {
            EnsureMoonDockChromeExists();
            if (moonDockCenterCardsHost == null || moonDockCenterShipsHost == null) return;
            CreateMoonDockGearHost();

            _moonDockLayoutActive = true;

            var myRect = transform as RectTransform;
            if (myRect != null)
            {
                myRect.anchorMin = Vector2.zero;
                myRect.anchorMax = Vector2.one;
                myRect.pivot = new Vector2(0.5f, 0.5f);
                myRect.offsetMin = Vector2.zero;
                myRect.offsetMax = Vector2.zero;
            }

            if (rootPanel != null) rootPanel.SetActive(false);

            ReparentMoonDockContent();

            _moonDockCenterView = MoonDockCenterView.None;
            _moonDockShipTreeHorizontal = false;
            // --- Keep a hidden land-prepare backdrop ---
            // [TITAN-ORBIT] TickLandedMoonTreePrepare turns the backdrop on at
            // CanvasGroup alpha 0 so layout can measure. SetActive(false) here used
            // to wipe those tray rects, then a warmed Show skipped ForceUpdateCanvases
            // and power-bar hover died on the second land. Join warmup still hides a
            // leftover visible overlay (active + alpha 1, or no CanvasGroup yet).
            bool hiddenPrepareArmed = moonDockCenterBackdrop != null
                && moonDockCenterBackdrop.activeSelf
                && _moonDockBackdropGroup != null
                && _moonDockBackdropGroup.alpha <= 0.01f;
            if (moonDockCenterBackdrop != null && !hiddenPrepareArmed)
                moonDockCenterBackdrop.SetActive(false);
            ApplyShipTreeHudObscuring(false);
        }

        /// <summary>
        /// Full teardown: hide the dock overlay and move widgets back to the legacy stacked
        /// panel. <see cref="Hide"/> no longer calls this — it uses <see cref="ConcealMoonDockMenu"/>
        /// so the next land reuses chrome + tree. Kept if we ever need to leave moon-dock layout.
        /// </summary>
        private void ExitMoonDockLayout()
        {
            if (!_moonDockLayoutActive) return;

            ApplyShipTreeHudObscuring(false);

            _moonDockLayoutActive = false;
            _moonDockShipTreeHorizontal = false;
            _moonDockCenterView = MoonDockCenterView.None;
            _shipTreeStructureKey = "";

            if (moonDockCenterBackdrop != null) moonDockCenterBackdrop.SetActive(false);

            RestoreMoonDockParents();

            if (currentShip != null)
            {
                RefreshSlots();
                RefreshEquipmentSlots();
            }

            var myRect = transform as RectTransform;
            if (myRect != null)
            {
                myRect.anchorMin = new Vector2(0f, 1f);
                myRect.anchorMax = new Vector2(0f, 1f);
                myRect.pivot = new Vector2(0f, 1f);
                myRect.anchoredPosition = new Vector2(LeftMargin, -TopOffsetBelowShipStats);
                myRect.sizeDelta = new Vector2(Mathf.Max(PanelWidth, SlotPanelWidthConst), 860f);
            }
        }

        private void ReparentMoonDockContent()
        {
            if (_moonDockReparentDone || slotPanel == null || equipmentPanel == null || moonDockCenterCardsHost == null || storeContentRoot == null || cardsTabContent == null || shipsTabContent == null || orbitDockSidebar == null)
                return;

            if (shipUpgradeTreePrefab == null)
                shipUpgradeTreePrefab = Resources.Load<ShipUpgradeTreeUI>("ShipUpgradeTree");
            if (shipUpgradeTreePrefab != null)
            {
                orbitDockSidebar.EnsureCurrentShipNode(
                    shipUpgradeTreePrefab.NodePrefab,
                    shipUpgradeTreePrefab.NodeBackgroundSprite);
            }

            _moonDockSavedSlotPanelParent = slotPanel.transform.parent;
            _moonDockSavedSlotPanelSibling = slotPanel.transform.GetSiblingIndex();
            slotPanel.transform.SetParent(orbitDockSidebar.LoadoutHost, false);
            var slotPanelRt = slotPanel.GetComponent<RectTransform>();
            slotPanelRt.anchorMin = new Vector2(0f, 1f);
            slotPanelRt.anchorMax = new Vector2(1f, 1f);
            slotPanelRt.pivot = new Vector2(0.5f, 1f);
            slotPanelRt.anchoredPosition = Vector2.zero;
            slotPanelRt.sizeDelta = new Vector2(0f, slotPanelRt.sizeDelta.y);
            CollapseSidebarSectionLabel(loadoutSectionLabel);
            ApplyTopPackedPanelLayout(slotPanel);
            if (slotGridRect != null)
            {
                slotGridRect.anchorMin = new Vector2(0f, 1f);
                slotGridRect.anchorMax = new Vector2(1f, 1f);
                slotGridRect.pivot = new Vector2(0.5f, 1f);
                slotGridRect.anchoredPosition = Vector2.zero;
            }

            _moonDockSavedEquipmentPanelParent = equipmentPanel.transform.parent;
            _moonDockSavedEquipmentPanelSibling = equipmentPanel.transform.GetSiblingIndex();
            equipmentPanel.transform.SetParent(orbitDockSidebar.EquipmentHost, false);
            var equipmentPanelRt = equipmentPanel.GetComponent<RectTransform>();
            equipmentPanelRt.anchorMin = new Vector2(0f, 1f);
            equipmentPanelRt.anchorMax = new Vector2(1f, 1f);
            equipmentPanelRt.pivot = new Vector2(0.5f, 1f);
            equipmentPanelRt.anchoredPosition = Vector2.zero;
            equipmentPanelRt.sizeDelta = new Vector2(0f, equipmentPanelRt.sizeDelta.y);
            CollapseSidebarSectionLabel(equipmentSectionLabel);
            ApplyTopPackedPanelLayout(equipmentPanel);

            var equipmentPanelImg = equipmentPanel.GetComponent<Image>();
            if (equipmentPanelImg != null)
                equipmentPanelImg.color = new Color(0f, 0f, 0f, 0f);

            var slotPanelImg = slotPanel.GetComponent<Image>();
            if (slotPanelImg != null)
                slotPanelImg.color = new Color(0f, 0f, 0f, 0f);

            _moonDockSavedCardsTabParent = cardsTabContent.transform.parent;
            _moonDockSavedCardsTabSibling = cardsTabContent.transform.GetSiblingIndex();
            cardsTabContent.transform.SetParent(moonDockCenterCardsHost, false);
            cardsTabContent.transform.SetAsFirstSibling();

            // Gear cards are built per planet family by idle cache / first Gear click.
            // Do not spawn an empty store section here — it stacked under the real grid.

            if (_moonDockCardsToEquipmentDivider == null && moonDockCenterCardsHost != null)
            {
                _moonDockCardsToEquipmentDivider = new GameObject("CardsToEquipmentDivider");
                _moonDockCardsToEquipmentDivider.transform.SetParent(moonDockCenterCardsHost, false);
                var divLe = _moonDockCardsToEquipmentDivider.AddComponent<LayoutElement>();
                divLe.preferredHeight = 0f;
                divLe.minHeight = 0f;
                divLe.flexibleHeight = 0f;
                _moonDockCardsToEquipmentDivider.SetActive(false);
            }
            else if (_moonDockCardsToEquipmentDivider != null)
                _moonDockCardsToEquipmentDivider.SetActive(false);

            if (_moonDockStoreToCardsDivider != null)
                _moonDockStoreToCardsDivider.SetActive(false);

            _moonDockSavedShipsTabParent = shipsTabContent.transform.parent;
            _moonDockSavedShipsTabSibling = shipsTabContent.transform.GetSiblingIndex();
            shipsTabContent.transform.SetParent(moonDockCenterShipsHost, false);

            if (storePanel != null)
            {
                var storeLabel = storePanel.transform.Find("Store");
                if (storeLabel != null) storeLabel.gameObject.SetActive(false);
                var scroll = storePanel.transform.Find("StoreScrollView");
                if (scroll != null) scroll.gameObject.SetActive(false);
                var sb = storePanel.transform.Find("StoreScrollbar");
                if (sb != null) sb.gameObject.SetActive(false);
                foreach (Transform c in storePanel.transform)
                {
                    if (c.name.StartsWith("StoreScroll_", StringComparison.Ordinal)) c.gameObject.SetActive(false);
                }
            }

            var slotLe = slotPanel.GetComponent<LayoutElement>();
            if (slotLe == null) slotLe = slotPanel.AddComponent<LayoutElement>();
            slotLe.flexibleHeight = 0f;
            slotLe.flexibleWidth = 1f;

            var equipmentLe = equipmentPanel.GetComponent<LayoutElement>();
            if (equipmentLe == null) equipmentLe = equipmentPanel.AddComponent<LayoutElement>();
            equipmentLe.flexibleHeight = 0f;
            equipmentLe.flexibleWidth = 1f;

            var cardsLe = cardsTabContent.GetComponent<LayoutElement>();
            if (cardsLe == null) cardsLe = cardsTabContent.AddComponent<LayoutElement>();
            cardsLe.flexibleHeight = 0f;
            ApplyMoonDockUpgradeCardsSectionHeight();

            var shipsTabLe = shipsTabContent.GetComponent<LayoutElement>();
            if (shipsTabLe == null) shipsTabLe = shipsTabContent.AddComponent<LayoutElement>();
            shipsTabLe.flexibleWidth = 1f;
            shipsTabLe.flexibleHeight = 1f;
            shipsTabLe.minHeight = 320f;

            var shipsRt = shipsTabContent.GetComponent<RectTransform>();
            shipsRt.anchorMin = Vector2.zero;
            shipsRt.anchorMax = Vector2.one;
            shipsRt.pivot = new Vector2(0.5f, 0.5f);
            shipsRt.offsetMin = Vector2.zero;
            shipsRt.offsetMax = Vector2.zero;
            shipsRt.sizeDelta = Vector2.zero;

            _moonDockReparentDone = true;
            // [TITAN-ORBIT] Do not refresh slots / spin / cards layout here. Reparent runs
            // during hidden warmup; painting cards + GEAR on that frame stole the landing
            // budget. Cards / Gear tabs refresh themselves when the player opens them.
            SetUpgradeCardSlotLayoutMode(true);
            SetEquipmentSlotLayoutMode(true);
        }

        private void ApplyMoonDockCardsHostLayout()
        {
            if (!_moonDockLayoutActive || moonDockCenterCardsHost == null)
                return;

            moonDockCenterCardsHost.anchorMin = Vector2.zero;
            moonDockCenterCardsHost.anchorMax = Vector2.one;
            moonDockCenterCardsHost.pivot = new Vector2(0.5f, 0.5f);
            moonDockCenterCardsHost.offsetMin = Vector2.zero;
            moonDockCenterCardsHost.offsetMax = Vector2.zero;
            moonDockCenterCardsHost.sizeDelta = Vector2.zero;

            var cardsFitter = moonDockCenterCardsHost.GetComponent<ContentSizeFitter>();
            if (cardsFitter != null)
                cardsFitter.verticalFit = ContentSizeFitter.FitMode.Unconstrained;

            var cardsVlg = moonDockCenterCardsHost.GetComponent<VerticalLayoutGroup>();
            if (cardsVlg != null)
            {
                cardsVlg.spacing = 8f;
                // The tab under this adds 8 more at the bottom, so both ends come to 17.
                cardsVlg.padding = new RectOffset(20, 20, 17, 9);
                cardsVlg.childAlignment = TextAnchor.UpperCenter;
                cardsVlg.childForceExpandHeight = true;
            }

            if (cardsTabContent != null)
            {
                var upgradeHeader = cardsTabContent.transform.Find("SectionHeader_CARDS")
                    ?? cardsTabContent.transform.Find("SectionHeader_UpgradeCards")
                    ?? moonDockCenterCardsHost.Find("SectionHeader_CARDS")
                    ?? moonDockCenterCardsHost.Find("SectionHeader_UpgradeCards");
                if (upgradeHeader != null)
                {
                    upgradeHeader.SetParent(moonDockCenterCardsHost, false);
                    upgradeHeader.SetAsFirstSibling();
                    ApplyMoonDockSectionHeaderMetrics(upgradeHeader);
                    var headerLe = upgradeHeader.GetComponent<LayoutElement>();
                    if (headerLe != null)
                    {
                        headerLe.flexibleHeight = 0f;
                        headerLe.preferredHeight = MoonDockSectionHeaderHeight;
                    }
                }

                var cardsTabVlg = cardsTabContent.GetComponent<VerticalLayoutGroup>();
                if (cardsTabVlg != null)
                {
                    cardsTabVlg.padding = new RectOffset(8, 8, 0, 8);
                    cardsTabVlg.childAlignment = TextAnchor.MiddleCenter;
                    cardsTabVlg.childForceExpandHeight = true;
                }

                var cardsLe = cardsTabContent.GetComponent<LayoutElement>();
                if (cardsLe == null)
                    cardsLe = cardsTabContent.AddComponent<LayoutElement>();
                cardsLe.flexibleHeight = 1f;
                cardsLe.minHeight = 220f;
                ApplyMoonDockUpgradeCardsSectionHeight();
            }

            if (_moonDockCardsToEquipmentDivider != null)
                _moonDockCardsToEquipmentDivider.SetActive(false);

            if (moonDockStoreSection != null)
            {
                var sectionLe = moonDockStoreSection.GetComponent<LayoutElement>();
                if (sectionLe == null)
                    sectionLe = moonDockStoreSection.AddComponent<LayoutElement>();
                sectionLe.flexibleHeight = 1f;
                sectionLe.flexibleWidth = 1f;

                var sectionVlg = moonDockStoreSection.GetComponent<VerticalLayoutGroup>();
                if (sectionVlg != null)
                {
                    sectionVlg.spacing = MoonDockEquipmentHeaderToGridGap;
                    sectionVlg.padding = new RectOffset(12, 12, 0, 0);
                    sectionVlg.childForceExpandHeight = false;
                }

                var equipmentHeader = moonDockStoreSection.transform.Find("SectionHeader_Equipment");
                ApplyMoonDockSectionHeaderMetrics(equipmentHeader);

                Transform scrollTransform = moonDockStoreSection.transform.Find("EquipmentStoreScroll");
                if (scrollTransform != null)
                {
                    var scrollLe = scrollTransform.GetComponent<LayoutElement>();
                    if (scrollLe != null)
                    {
                        scrollLe.flexibleHeight = 1f;
                        scrollLe.flexibleWidth = 1f;
                        scrollLe.minHeight = MoonDockEquipmentScrollMinHeight;
                    }
                }
            }

            if (_moonDockStoreGridContent != null)
                _moonDockStoreGridContent.sizeDelta = new Vector2(0f, 0f);

            if (moonDockCardsScroll != null)
            {
                moonDockCardsScroll.verticalNormalizedPosition = 1f;
                moonDockCardsScroll.enabled = true;
            }
        }

        private void RestoreMoonDockParents()
        {
            if (!_moonDockReparentDone) return;

            if (cardsTabContent != null)
            {
                var cle = cardsTabContent.GetComponent<LayoutElement>();
                if (cle != null)
                {
                    cle.flexibleHeight = 1f;
                    cle.minHeight = 240f;
                }
            }

            if (slotPanel != null && _moonDockSavedSlotPanelParent != null)
            {
                slotPanel.transform.SetParent(_moonDockSavedSlotPanelParent, false);
                slotPanel.transform.SetSiblingIndex(_moonDockSavedSlotPanelSibling);
                if (loadoutSectionLabel != null)
                    loadoutSectionLabel.gameObject.SetActive(true);
                var slotPanelImg = slotPanel.GetComponent<Image>();
                if (slotPanelImg != null)
                    slotPanelImg.color = new Color(0.08f, 0.1f, 0.16f, 0.94f);
            }
            if (equipmentPanel != null && _moonDockSavedEquipmentPanelParent != null)
            {
                equipmentPanel.transform.SetParent(_moonDockSavedEquipmentPanelParent, false);
                equipmentPanel.transform.SetSiblingIndex(_moonDockSavedEquipmentPanelSibling);
                if (equipmentSectionLabel != null)
                    equipmentSectionLabel.gameObject.SetActive(true);
                var equipmentPanelImg = equipmentPanel.GetComponent<Image>();
                if (equipmentPanelImg != null)
                    equipmentPanelImg.color = new Color(0.08f, 0.1f, 0.16f, 0.94f);
            }
            SetEquipmentSlotLayoutMode(false);
            SetUpgradeCardSlotLayoutMode(false);
            RefreshEquipmentSlots();
            RefreshSlots();
            if (cardsTabContent != null && _moonDockSavedCardsTabParent != null)
            {
                cardsTabContent.transform.SetParent(_moonDockSavedCardsTabParent, false);
                cardsTabContent.transform.SetSiblingIndex(_moonDockSavedCardsTabSibling);
                var cardsTabVlg = cardsTabContent.GetComponent<VerticalLayoutGroup>();
                if (cardsTabVlg != null)
                    cardsTabVlg.padding = new RectOffset(12, 12, 8, 8);
            }

            if (moonDockCenterCardsHost != null)
            {
                var cardsVlg = moonDockCenterCardsHost.GetComponent<VerticalLayoutGroup>();
                if (cardsVlg != null)
                {
                    cardsVlg.spacing = 10f;
                    cardsVlg.childForceExpandHeight = false;
                }
            }

            if (moonDockStoreSection != null)
            {
                var sectionVlg = moonDockStoreSection.GetComponent<VerticalLayoutGroup>();
                if (sectionVlg != null)
                {
                    sectionVlg.spacing = 4f;
                    sectionVlg.padding = new RectOffset(0, 0, 0, 0);
                }
            }
            if (shipsTabContent != null && _moonDockSavedShipsTabParent != null)
            {
                shipsTabContent.transform.SetParent(_moonDockSavedShipsTabParent, false);
                shipsTabContent.transform.SetSiblingIndex(_moonDockSavedShipsTabSibling);
            }

            if (storePanel != null)
            {
                var storeLabel = storePanel.transform.Find("Store");
                if (storeLabel != null) storeLabel.gameObject.SetActive(true);
                var scroll = storePanel.transform.Find("StoreScrollView");
                if (scroll != null) scroll.gameObject.SetActive(true);
                var sb = storePanel.transform.Find("StoreScrollbar");
                if (sb != null) sb.gameObject.SetActive(true);
                foreach (Transform c in storePanel.transform)
                {
                    if (c.name.StartsWith("StoreScroll_", StringComparison.Ordinal)) c.gameObject.SetActive(true);
                }
            }

            _moonDockReparentDone = false;
        }

        private static void ApplyShipTreeHudObscuring(bool obscuring)
        {
            HUDController.SetShipUpgradeTreeObscuresHud(obscuring);
        }

        /// <summary>
        /// Purchase clicked while the lock plate is up. The plate also eats the raycast.
        /// This is the backup so a tree node under the plate cannot send an RPC.
        /// Home and Orbit Unlocked return false. A remembered ad for this planet returns false.
        /// </summary>
        bool IsPlanetStoreLocked()
        {
            // Bought the game: every planet's store is open, no video.
            if (!TitanOrbitAdsGate.ShouldShowAds)
                return false;

            int storeId = OrbitStationEcsContext.IsActive
                ? OrbitStationEcsContext.StorePlanetId
                : (currentPlanet != null ? currentPlanet.PlanetId : 0);
            if (storeId <= 0)
                return false;

            int homeId = OrbitStationEcsContext.IsActive
                ? OrbitStationEcsContext.HomePlanetId
                : (currentHomePlanet != null ? currentHomePlanet.PlanetId : 0);
            // The spawn capital is open even when HomePlanetId still names a
            // captured enemy capital (that world keeps HomePlanetTag). Comparing
            // only the two ids locked the real home and left the green chips dead.
            if (currentShip != null
                && EcsGameBridge.TryGetPlanetStateByPlanetId(storeId, out PlanetState storeState)
                && PlanetStoreUnlock.IsTeamSpawnHome(storeState, TeamManager.ToTeamId(currentShip.ShipTeam)))
                return false;

            // Known home id wins. If the menu opened before that id arrived, the
            // spawn capital is still the team number (Team A is planet 1).
            bool teamHome = homeId > 0
                ? storeId == homeId
                : currentShip != null && storeId == (int)currentShip.ShipTeam;
            if (teamHome)
                return false;

            PlanetStoreAdUnlocks.SyncMatch();
            return !PlanetStoreAdUnlocks.Contains(storeId);
        }

        /// <summary>
        /// Shared gate for a ship or gear click. A locked store raises the plate
        /// instead of returning with the chip still green. A planet this client
        /// already unlocked sends that unlock again before the buy, so a dip in
        /// landing progress cannot leave the server locked.
        /// </summary>
        bool PrepareStorePurchase()
        {
            if (IsPlanetStoreLocked())
            {
                RefreshPlanetStoreLock();
                MoonOrbitClientState.SetStoreMessage("Watch an ad to unlock this store.");
                return false;
            }

            // Orbit Unlocked never shows the ad plate, so this click used to
            // buy with no unlock RPC. The server then rejected a captured moon
            // with the ad sentence and there was no button left to press.
            // The same docked unlock the ad button sends is enough: the handler
            // runs before purchases in this tick.
            NotifyServerPlanetStoreOpen();
            return true;
        }

        /// <summary>
        /// Tells the server this docked moon may sell. A free player only does
        /// this after the video. Orbit Unlocked does it on the buy itself,
        /// because that account has no video and no plate.
        /// </summary>
        void NotifyServerPlanetStoreOpen()
        {
            int storeId = OrbitStationEcsContext.IsActive
                ? OrbitStationEcsContext.StorePlanetId
                : (currentPlanet != null ? currentPlanet.PlanetId : 0);
            if (storeId <= 0)
                return;

            if (!TitanOrbitAdsGate.ShouldShowAds)
            {
                MoonOrbitRpcClient.UnlockPlanetStore(storeId);
                return;
            }

            PlanetStoreAdUnlocks.SyncMatch();
            if (PlanetStoreAdUnlocks.Contains(storeId))
                MoonOrbitRpcClient.UnlockPlanetStore(storeId);
        }

        /// <summary>
        /// Gear RPCs name the home bank. The ECS menu can be open with no
        /// <see cref="HomePlanet"/> behaviour; that used to return before the RPC
        /// while the price button stayed green.
        /// </summary>
        bool EnsureEcsHomePlanetId()
        {
            if (OrbitStationEcsContext.HomePlanetId > 0)
                return true;
            if (currentShip == null)
                return false;
            if (!EcsGameBridge.TryGetHomePlanetIdForTeam(
                    TeamManager.ToTeamId(currentShip.ShipTeam), out int home)
                || home <= 0)
                return false;

            int storeId = OrbitStationEcsContext.StorePlanetId;
            if (storeId <= 0)
                storeId = _ecsStorePlanetId;
            OrbitStationEcsContext.Set(
                storeId,
                home,
                currentShip.ShipLevel,
                currentShip.BranchIndex);
            return OrbitStationEcsContext.HomePlanetId > 0;
        }

        /// <summary>
        /// Copies the server hull into the open menu and repaints the tab that
        /// is up. A local-host buy has already been applied, so the chip that
        /// was just clicked stops offering that same hull.
        /// </summary>
        void RefreshStoreAfterLocalPurchase()
        {
            if (!EcsGameBridge.IsLocalHost() || currentShip == null)
                return;

            int storeId = OrbitStationEcsContext.StorePlanetId;
            if (storeId <= 0)
                storeId = _ecsStorePlanetId;
            if (storeId <= 0)
                return;

            currentShip.SyncFromEcs(storeId);
            if (_moonDockCenterView == MoonDockCenterView.Gear)
                RefreshMoonDockStore();
            else
                RefreshShipTreeAfterShipChange();
        }

        /// <summary>
        /// Shows or hides the one-ad plate over the center store. Called when the
        /// menu opens, closes, or the purchase entitlement flips. Does not rebuild
        /// the plate every time — the widgets are created once.
        /// </summary>
        void RefreshPlanetStoreLock()
        {
            if (moonDockMainHost == null)
                return;

            bool menuOpen = _moonDockCenterView != MoonDockCenterView.None;
            // Ships stay usable on every moon this team owns. The plate still
            // covers gear and cards until this planet is unlocked.
            bool locked = menuOpen
                && _moonDockCenterView != MoonDockCenterView.Ships
                && IsPlanetStoreLocked();
            if (locked)
                EnsurePlanetStoreLockPlate();
            if (_planetStoreLockRoot == null)
                return;

            _planetStoreLockRoot.SetActive(locked);
            if (!locked)
                return;

            // Gear and ship hosts are reparented on tab change. Stay above them.
            _planetStoreLockRoot.transform.SetAsLastSibling();
            if (_planetStoreAdButton != null)
                _planetStoreAdButton.interactable = !TitanOrbitRewardedAds.IsShowing;
        }

        /// <summary>
        /// Orbit Unlocked just changed. A purchase removes the plate on the open menu.
        /// An Editor revoke puts it back on a non-home moon.
        /// </summary>
        void OnOrbitUnlockedForPlanetStore()
        {
            RefreshPlanetStoreLock();
        }

        /// <summary>
        /// Builds the dark lock plate once, as a child of the center column.
        /// The sidebar and the close button stay outside this host, so the player
        /// can still leave orbit. Clicks on the plate do not reach the tree or gear.
        /// </summary>
        void EnsurePlanetStoreLockPlate()
        {
            if (_planetStoreLockRoot != null || moonDockMainHost == null)
                return;

            // --- Full-column glass ---
            var root = new GameObject("PlanetStoreLock");
            root.transform.SetParent(moonDockMainHost, false);
            var rt = root.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            var bg = root.AddComponent<Image>();
            bg.color = new Color(0.012f, 0.016f, 0.028f, 0.94f);
            bg.raycastTarget = true;

            var column = new GameObject("LockColumn").AddComponent<RectTransform>();
            column.SetParent(root.transform, false);
            column.anchorMin = new Vector2(0.12f, 0.2f);
            column.anchorMax = new Vector2(0.88f, 0.8f);
            column.offsetMin = Vector2.zero;
            column.offsetMax = Vector2.zero;
            var layout = column.gameObject.AddComponent<VerticalLayoutGroup>();
            layout.childAlignment = TextAnchor.MiddleCenter;
            layout.spacing = 12f;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;

            var title = CreatePlanetStoreLockLabel(column, "STORE LOCKED", 28f, new Color(0.62f, 0.78f, 0.95f, 1f));
            title.fontStyle = FontStyles.Bold;
            CreatePlanetStoreLockLabel(
                column,
                "WATCH ONE AD TO UNLOCK THIS PLANET'S SHIPS AND GEAR.",
                16f,
                new Color(0.88f, 0.92f, 0.98f, 1f));

            // --- One ad for the whole planet ---
            var buttonGo = new GameObject("WatchAdButton");
            buttonGo.transform.SetParent(column, false);
            var buttonLe = buttonGo.AddComponent<LayoutElement>();
            buttonLe.preferredHeight = 48f;
            buttonLe.preferredWidth = 240f;
            buttonLe.flexibleWidth = 0f;
            var buttonImage = buttonGo.AddComponent<Image>();
            buttonImage.color = new Color(0.08f, 0.16f, 0.28f, 1f);
            _planetStoreAdButton = buttonGo.AddComponent<Button>();
            _planetStoreAdButton.targetGraphic = buttonImage;
            _planetStoreAdButton.onClick.AddListener(OnWatchPlanetStoreAd);
            _planetStoreAdButton.gameObject.AddComponent<TitanOrbitRewardedHotspot>();
            var buttonLabel = CreatePlanetStoreLockLabel(buttonGo.transform, "WATCH AD", 18f, new Color(0.88f, 0.95f, 1f, 1f));
            var buttonLabelRt = buttonLabel.rectTransform;
            buttonLabelRt.anchorMin = Vector2.zero;
            buttonLabelRt.anchorMax = Vector2.one;
            buttonLabelRt.offsetMin = Vector2.zero;
            buttonLabelRt.offsetMax = Vector2.zero;

            _planetStoreLockStatus = CreatePlanetStoreLockLabel(column, string.Empty, 14f, new Color(0.95f, 0.55f, 0.35f, 1f));
            _planetStoreLockRoot = root;
        }

        /// <summary>
        /// One TMP line on the lock plate. Raycasts stay off so the plate and the
        /// button own the clicks.
        /// </summary>
        TextMeshProUGUI CreatePlanetStoreLockLabel(Transform parent, string text, float size, Color color)
        {
            var go = new GameObject("Label");
            go.transform.SetParent(parent, false);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.fontSize = size;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = color;
            tmp.raycastTarget = false;
            EnsureMoonDockTmpFont(tmp);
            var le = go.AddComponent<LayoutElement>();
            le.preferredHeight = size + 10f;
            return tmp;
        }

        /// <summary>
        /// WATCH AD clicked. Plays the planet_store placement. Completed records the
        /// planet locally and asks the server to allow buys. Failed or unavailable
        /// leaves the plate up.
        /// </summary>
        void OnWatchPlanetStoreAd()
        {
            int planetId = OrbitStationEcsContext.IsActive
                ? OrbitStationEcsContext.StorePlanetId
                : (currentPlanet != null ? currentPlanet.PlanetId : 0);
            if (planetId <= 0 || TitanOrbitRewardedAds.IsShowing)
                return;

            if (_planetStoreAdButton != null)
                _planetStoreAdButton.interactable = false;
            if (_planetStoreLockStatus != null)
                _planetStoreLockStatus.text = string.Empty;

            TitanOrbitRewardedAds.Show(TitanOrbitRewardedAds.PlacementPlanetStore, result =>
            {
                if (_planetStoreAdButton != null)
                    _planetStoreAdButton.interactable = !TitanOrbitRewardedAds.IsShowing;
                if (result != TitanOrbitRewardedAdResult.Completed)
                {
                    if (_planetStoreLockStatus != null)
                        _planetStoreLockStatus.text = result == TitanOrbitRewardedAdResult.Unavailable
                            ? "AD UNAVAILABLE"
                            : "AD DID NOT FINISH";
                    return;
                }

                // Server is the buy gate. The local set only removes this plate.
                PlanetStoreAdUnlocks.Remember(planetId);
                MoonOrbitRpcClient.UnlockPlanetStore(planetId);
                RefreshPlanetStoreLock();
                // Chips were painted while the store was locked. Repaint now so
                // the price button is actually a buy, not a green-looking dead control.
                if (_moonDockCenterView == MoonDockCenterView.Gear)
                    RefreshMoonDockStore();
                else if (_moonDockCenterView == MoonDockCenterView.Ships)
                    RefreshShipTreeVisualStateOnly();
            });
        }

        /// <summary>
        /// Shows or hides the full-screen Orbit Menu (sidebar + SHIPS / GEAR / CARDS).
        /// <paramref name="view"/> <see cref="MoonDockCenterView.None"/> is a dismiss:
        /// the ship can stay on the moon, and gameplay HUD must return.
        /// </summary>
        /// <param name="view">Which center panel to show, or None to conceal.</param>
        /// <param name="reuseWarmedTree">
        /// True when hidden warmup already spawned tree nodes. Skips Instantiate /
        /// ForceRebuild and only refreshes colors, prices, and the current-ship card.
        /// </param>
        private void SetMoonDockCenterView(MoonDockCenterView view, bool reuseWarmedTree = false)
        {
            // [TITAN-ORBIT] Cards panel is optional. Default off keeps the menu on SHIPS / GEAR
            // even if an older path asks for the spin-offer center.
            if (view == MoonDockCenterView.Cards && !GameManager.IsShowOrbitMenuCardsPanelActive)
                view = MoonDockCenterView.Ships;

            _moonDockCenterView = view;
            bool show = view != MoonDockCenterView.None;

            // [TITAN-ORBIT] OrbitMenuHudSuppressor, rockets, brakes, fire-type HUD, and fire input all
            // key off this flag. Closing the × button must clear it even while still docked.
            MoonOrbitClientState.SetOrbitMenuVisible(show);

            // × / Escape dismiss. The warmed tree stays active, so power-bar pads do not
            // get OnDisable — drop the rollover card here or it stays on the last lane.
            if (!show)
                ShipPowerBarStatHoverRelay.NotifyMenuHidden();

            if (moonDockCenterBackdrop == null) return;

            EnsureMoonDockBackdropGroup();
            if (_moonDockBackdropGroup != null)
            {
                _moonDockBackdropGroup.alpha = show ? 1f : 0f;
                _moonDockBackdropGroup.blocksRaycasts = show;
                _moonDockBackdropGroup.interactable = show;
            }

            if (show)
            {
                moonDockCenterBackdrop.SetActive(true);
                SetMoonDockOverlayRendering(true);
            }
            else if (_moonDockTreeWarmed)
                SetMoonDockOverlayRendering(false);
            else
                moonDockCenterBackdrop.SetActive(false);
            if (!show)
            {
                ApplyShipTreeHudObscuring(false);
                RefreshPlanetStoreLock();
                return;
            }

            bool ships = view == MoonDockCenterView.Ships;
            bool gear = view == MoonDockCenterView.Gear;
            bool cards = view == MoonDockCenterView.Cards;
            ApplyShipTreeHudObscuring(show);
            if (orbitDockSidebar != null)
            {
                orbitDockSidebar.SetActiveNav(ships
                    ? OrbitDockSidebarPanelUI.NavTarget.Ships
                    : gear
                        ? OrbitDockSidebarPanelUI.NavTarget.Gear
                        : OrbitDockSidebarPanelUI.NavTarget.Cards);
            }
            if (moonDockCardsScroll != null) moonDockCardsScroll.gameObject.SetActive(cards);
            if (moonDockGearScroll != null) moonDockGearScroll.gameObject.SetActive(gear);
            if (moonDockCenterShipsHost != null) moonDockCenterShipsHost.gameObject.SetActive(ships);

            if (cards)
            {
                activeStoreTab = 0;
                _moonDockShipTreeHorizontal = false;
                RefreshStoreTabVisibility();
                ApplyMoonDockCardsHostLayout();
                ApplyMoonDockCardGridWidth();
                RefreshSlots();
                RefreshEquipmentSlots();
                RefreshStoreLabels();
                RefreshSidebar(includeStore: false);
            }
            else if (gear)
            {
                activeStoreTab = 0;
                _moonDockShipTreeHorizontal = false;
                ApplyCachedStoreForBoundPlanet();
                if (moonDockStoreSection != null && moonDockCenterGearHost != null)
                    moonDockStoreSection.transform.SetParent(moonDockCenterGearHost, false);
                RefreshStoreTabVisibility();
                ApplyMoonDockCardsHostLayout();
                ApplyMoonDockCardGridWidth();
                RefreshSlots();
                RefreshEquipmentSlots();
                RefreshMoonDockStore();
                RefreshSidebar(includeStore: false);
            }
            else if (reuseWarmedTree && shipUpgradeTree != null && shipUpgradeTree.Nodes.Count > 0)
            {
                // --- Warmed SHIPS ---
                // Nodes already exist. RefreshStoreTabVisibility → EnsureShipsTabPopulated
                // would call RefreshShipsTab and ForceUpdateCanvases again.
                // Landing-delay prepare already wrote this moon's screenshots — skip a
                // second 24-card paint on the first visible frame.
                activeStoreTab = 1;
                _moonDockShipTreeHorizontal = true;
                if (shipsTabContent != null)
                    shipsTabContent.SetActive(true);
                if (cardsTabContent != null)
                    cardsTabContent.SetActive(false);
                if (!IsLandedMoonTreePreparedForCurrentPlanet())
                    RefreshShipTreeVisualStateOnly();
                RefreshSidebar(includeStore: false);
            }
            else
            {
                activeStoreTab = 1;
                _moonDockShipTreeHorizontal = true;
                RefreshStoreTabVisibility();
                RefreshShipsTab(scrollToActiveShipNode: false);
                RefreshSidebar(includeStore: false);
            }

            if (cards && moonDockCardsScroll != null) moonDockCardsScroll.verticalNormalizedPosition = 1f;
            if (gear && moonDockGearScroll != null) moonDockGearScroll.verticalNormalizedPosition = 1f;
            if (moonDockCenterBackdrop != null) moonDockCenterBackdrop.transform.SetAsLastSibling();
            if (moonDockCloseButton != null) moonDockCloseButton.transform.SetAsLastSibling();
            ApplyMoonDockCloseButtonLayout();
            ApplyMoonDockTeamColor();
            ApplyMoonDockShipTreeRowLayout();
            // --- Hover trays + STAT TELEMETRY overlay ---
            // [UNITY] Canvas.ForceUpdateCanvases rebuilds every canvas in the game
            // (HUD, minimap, dock). That was the 100–280ms land hitch. The landing
            // delay already laid out this backdrop; only a cold open still needs
            // a rebuild, and only of this panel.
            bool warmedLayout = reuseWarmedTree
                && _landPrepareRearmed
                && IsLandedMoonTreePreparedForCurrentPlanet();
            if (!warmedLayout)
                RebuildMoonDockBackdropLayout();
            ShipPowerBarStatHoverRelay.NotifyMenuShown();
            RefreshPlanetStoreLock();
        }

        /// <summary>
        /// Lays out the moon-dock overlay only. Does not touch the gameplay HUD canvases.
        /// </summary>
        void RebuildMoonDockBackdropLayout()
        {
            if (moonDockCenterBackdrop == null)
                return;
            if (moonDockCenterBackdrop.transform is RectTransform backdropRt)
                LayoutRebuilder.ForceRebuildLayoutImmediate(backdropRt);
        }

        private void RebuildMoonDockLayoutsAfterShow()
        {
            ApplyMoonDockCardsHostLayout();
            if (moonDockCenterCardsHost != null)
                UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(moonDockCenterCardsHost);
            if (slotGridRoot != null)
            {
                var slotRect = slotGridRoot.transform as RectTransform;
                if (slotRect != null) UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(slotRect);
            }
            Canvas.ForceUpdateCanvases();
            ApplyMoonDockCardGridWidth();
        }

        private void ApplyMoonDockCardGridWidth()
        {
            ApplyMoonDockUpgradeCardsSectionHeight();
            ApplyMoonDockCardsHostLayout();
            if (moonDockCenterCardsHost != null)
                UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(moonDockCenterCardsHost);
            else if (storeContentRoot != null)
                UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(storeContentRoot);
            Canvas.ForceUpdateCanvases();
            EnsureMoonDockSpinBlockRefs();

            float tileWidth = GetMoonDockItemTileWidth();
            float tileHeight = ApplyMoonDockEquipmentCardMetrics(tileWidth);
            // Both blocks share one tile size so the pack row and the component rows line up.
            var gearCell = new Vector2(tileWidth, tileHeight);
            if (_moonDockPackGrid != null)
                _moonDockPackGrid.cellSize = gearCell;
            if (_moonDockStoreGrid != null)
                _moonDockStoreGrid.cellSize = gearCell;
            if (_moonDockStoreGridContent != null && (_moonDockPackGrid != null || _moonDockStoreGrid != null))
                UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(_moonDockStoreGridContent);

            GetMoonDockSpinOfferCardSize(out float spinCardWidth, out float spinCardHeight);
            float spinBandWidth = ComputeMoonDockSpinBandWidth(spinCardWidth);
            if (_cardSpinBlockVlg != null)
                _cardSpinBlockVlg.childAlignment = TextAnchor.MiddleCenter;
            if (_cardSpinBlockLayout != null)
            {
                _cardSpinBlockLayout.flexibleWidth = 1f;
                _cardSpinBlockLayout.flexibleHeight = 1f;
                _cardSpinBlockLayout.minHeight = 36f + 10f + spinCardHeight;
            }
            if (_cardSpinRowLayout != null)
            {
                _cardSpinRowLayout.childAlignment = TextAnchor.MiddleCenter;
                _cardSpinRowLayout.childForceExpandWidth = true;
                var spinRowRt = _cardSpinRowLayout.GetComponent<RectTransform>();
                ApplyMoonDockTileLayoutToRow(spinRowRt, spinCardWidth, spinCardHeight);
                var spinRowLe = spinRowRt.GetComponent<LayoutElement>();
                if (spinRowLe == null) spinRowLe = spinRowRt.gameObject.AddComponent<LayoutElement>();
                spinRowLe.flexibleWidth = 1f;
                spinRowLe.flexibleHeight = 0f;
                spinRowLe.preferredWidth = spinBandWidth;
                spinRowLe.minWidth = spinBandWidth;
                spinRowLe.preferredHeight = spinCardHeight;
                spinRowLe.minHeight = spinCardHeight;
                UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(spinRowRt);
            }
            if (_cardSpinButtonLayout != null)
            {
                _cardSpinButtonLayout.flexibleWidth = 1f;
                _cardSpinButtonLayout.preferredWidth = spinBandWidth;
                _cardSpinButtonLayout.minWidth = spinBandWidth;
            }
        }

        private void GetMoonDockSpinOfferCardSize(out float cardWidth, out float cardHeight)
        {
            float hostW = 0f;
            float hostH = 0f;
            if (moonDockCenterCardsHost != null && moonDockCenterCardsHost.rect.width > 8f)
            {
                hostW = moonDockCenterCardsHost.rect.width;
                hostH = moonDockCenterCardsHost.rect.height;
            }
            else if (cardsTabContent != null)
            {
                var rt = cardsTabContent.GetComponent<RectTransform>();
                if (rt != null)
                {
                    hostW = rt.rect.width;
                    hostH = rt.rect.height;
                }
            }

            float innerW = Mathf.Max(MoonDockUpgradeSpinCardMinWidth * 3f, hostW - 56f);
            cardWidth = Mathf.Clamp((innerW - 24f) / 3f, MoonDockUpgradeSpinCardMinWidth, 280f);
            cardHeight = hostH > 200f
                ? Mathf.Clamp(hostH - 140f, 240f, 340f)
                : MoonDockUpgradeSpinCardHeight;
        }

        /// <summary>
        /// Level of the planet whose moon is hosting this Orbit Menu (1 if unknown).
        /// </summary>
        private int GetStorePurchasePlanetLevel()
        {
            Planet store = GetShipUpgradeStorePlanet();
            if (store != null)
                return Mathf.Max(1, store.PlanetLevel);
            if (currentPlanet != null)
                return Mathf.Max(1, currentPlanet.PlanetLevel);
            return 1;
        }

        /// <summary>
        /// Level the store may sell drones, components, and cards at:
        /// <c>min(ship, docked planet)</c>. Slot counts still follow the real ship level.
        /// </summary>
        private int GetStorePurchaseLevel()
        {
            int shipLevel = currentShip != null ? Mathf.Max(1, currentShip.ShipLevel) : 1;
            return StoreItemData.GetStorePurchaseLevel(shipLevel, GetStorePurchasePlanetLevel());
        }

        private Planet GetShipUpgradeStorePlanet()
        {
            // --- Prefer ECS moon-dock store planet ---
            // [TITAN-ORBIT] Captured neutrals must keep their ShipFamilyConfigIndex tree (Cosmic Shark…).
            // Falling back to currentHomePlanet forced AstroEagle whenever the store view looked like a home.
            if (OrbitStationEcsContext.IsActive && _ecsStorePlanetView != null && _ecsStorePlanetId > 0)
            {
                if (_ecsStorePlanetView.PlanetId != _ecsStorePlanetId)
                    _ecsStorePlanetView.PlanetId = _ecsStorePlanetId;
                return _ecsStorePlanetView;
            }

            if (currentShip == null) return null;
            if (currentPlanet != null)
            {
                // [TITAN-ORBIT] HomePlanet is a Planet subclass — only treat as home when AssignedTeam matches.
                bool isHome = currentPlanet is HomePlanet hp && hp.AssignedTeam == currentShip.ShipTeam;
                bool isCaptured = !isHome && currentPlanet.TeamOwnership == currentShip.ShipTeam;
                if (isHome || isCaptured)
                    return currentPlanet;
            }
            if (currentHomePlanet != null && currentHomePlanet.AssignedTeam == currentShip.ShipTeam)
                return currentHomePlanet;
            return currentPlanet;
        }

        private void OnBuyChassis(int index)
        {
            if (currentShip == null || currentHomePlanet == null || currentPlanet == null || CardShopSystem.Instance == null) return;
            if (shipUnlockEntries == null || index < 0 || index >= shipUnlockEntries.Length) return;
            ShipUnlockEntry entry = shipUnlockEntries[index];
            if (entry?.chassis == null) return;
            var planetNo = currentPlanet.GetComponent<Unity.Netcode.NetworkObject>();
            if (planetNo == null || !planetNo.IsSpawned) return;
            int tierLevel = Mathf.Max(1, entry.minHomePlanetLevel);
            CardShopSystem.Instance.PurchaseChassisServerRpc(planetNo.NetworkObjectId, currentShip.NetworkObjectId, entry.chassis.chassisId, tierLevel);
            pendingGemsRequest = true;
            if (HomePlanetStoreSystem.Instance != null) HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
        }
    }
}
