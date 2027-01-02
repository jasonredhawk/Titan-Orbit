using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.Input;
using TitanOrbit.Shared;
using TitanOrbit.Simulation;
using TMPro;
using Unity.Entities;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.Serialization;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Bottom-left ship attribute upgrade bar (10 slots, keys 1–9 and 0). Reads local ship
    /// ShipState and ShipAttributeUpgradeState from EcsGameBridge; sends purchases via
    /// MoonOrbitRpcClient.PurchaseAttributeUpgrade (server validates in ShipAttributeUpgradeSystem).
    /// Cost = ShipLevel × 5 gems; max levels per attribute = ShipLevel.
    /// Most abilities are Extra Level purchases; Move Speed adds each engine’s Move
    /// PerExtra and each thruster’s Accel PerExtra (plus engine OVERDRIVE drain) —
    /// see ShipAttributeUpgradeLogic.
    /// <para>
    /// [TITAN-ORBIT] Optional quick-stat chips above each button show <b>current</b> and
    /// <c>+per-buy</c> (toggle with the S key or the [S]TATS control). Fire Power's chip is sustained
    /// DPS (<c>firePower × fireRate</c>), not damage per shot — same score as the Orbit
    /// Menu power-bar Fire Power lane. Bottom buttons keep name + gem cost
    /// and paint three purchase states: Ready (affordable), Locked (not enough gems), Maxed.
    /// Both rows share dark-glass + category-accent chrome (space-gamer HUD). Resting the pointer
    /// on a STATS chip for <see cref="abilityStatHoverDelaySeconds"/> opens a calculation card
    /// from <see cref="ShipAbilityStatBreakdown"/> when the STATS row is on. A quick slide across
    /// the row does not pop the card.
    /// That card lives on an always-active overlay Canvas (sort 160) so rockets, brakes, turret
    /// pad, comms, and sibling HUD cannot paint through it — even on the first hover.
    /// A RESET chip appears on a slot that has at least one Extra Level. Hold it for
    /// <see cref="abilityResetHoldSeconds"/> to zero that ability (no gem refund). Release early
    /// cancels. MEGA hulls keep the ten buttons visible but disabled (no Extra Level purchases)
    /// and hide the little tick squares so the strip does not look like upgrades are still available.
    /// MEGA identity is latched through gem Instantiates (plow destroy) so ticks/costs do not flicker.
    /// Titan chips use <see cref="MegaShipStatsCalculator"/> (frozen hull + PerExtra-only
    /// LOADOUT gear, no +per-buy).
    /// Chip values and tip bodies are rebuilt when the ship / ability snapshot key changes
    /// (new ship, ability purchase, or B-key bullet type) — never every frame for live
    /// HP/speed/cargo. Fire Power / Bullet Speed numbers include the live bank's
    /// fire-time multipliers so they change with the type name under the chip.
    /// The snapshot key latches only after chassis stats <b>and</b> hull ComponentSize are ready
    /// (mass tax for MS/TS). Painting with a MinMass placeholder froze an untaxed Move Speed until
    /// the player toggled [STATS]. ComponentSize is part of the snapshot key so late hull refs repaint.
    /// </para>
    /// Strip layout: recomputed only when screen / canvas / minimap size changes; positions are
    /// snapped to whole canvas units so windowed (non-1:1) views do not shimmer.
    /// Button height stays on <see cref="barHeight"/> (the short strip). The ability name
    /// auto-sizes into that box, and the Extra Level squares shrink to fill it instead of
    /// pushing the button taller.
    /// <para>
    /// [TITAN-ORBIT] Holds a last-good HUD cache during <see cref="ClientJoinSettleCache.GhostSpawnBacklog"/>
    /// (gem Instantiates after asteroid destroy). Without it the strip hid or zeroed ticks for a frame —
    /// the same combat flicker class already fixed in <see cref="ShipSpeedometerHUD"/>.
    /// </para>
    /// </summary>
    public class ShipAttributeUpgradeHUD : MonoBehaviour
    {
        [Header("Enable")]
        [Tooltip("Uncheck to disable this HUD (e.g. if it causes crashes).")]
        [SerializeField] private bool upgradeBarEnabled = true;

        [Header("Screen / strip placement")]
        [Tooltip("When on (recommended), the strip sits on the root canvas bottom-left plus the insets below. Layout only recomputes on screen/minimap size changes (not every frame). When off, reserved for safe-area anchoring on notched layouts.")]
        [SerializeField] private bool stripAnchorUseCanvasRectPadding = true;
        [Tooltip("Padding from the root canvas rect's left (before mobile scale). Positive moves right; negative moves left. Applied live in Play mode.")]
        [SerializeField] private float upgradeStripInsetFromLeft = 12f;
        [Tooltip("Padding from the root canvas rect's bottom (before mobile scale). Applied live in Play mode.")]
        [SerializeField] private float upgradeStripInsetFromBottom = 12f;
        [Tooltip("Horizontal gap between the strip's right edge and the minimap (logical pixels before mobile scale).")]
        [SerializeField] private float minimapHorizontalGap = 12f;
        [Tooltip("When no minimap is found: reserve this width on the right (logical pixels before mobile scale).")]
        [SerializeField] private float fallbackRightReserve = 400f;
        [Tooltip("Minimum horizontal squeeze when space is tight (1 = full nominal width).")]
        [SerializeField, Range(0.25f, 1f)] private float minWidthFitScale = 0.55f;

        [Header("Layout")]
        [SerializeField] private float barHeight = 68f;
        [SerializeField] private float buttonWidth = 112f;
        [SerializeField] private float buttonSpacing = 10f;
        [Tooltip("Height of the quick-stat chip band (value + +per-buy only — no title line).")]
        [SerializeField] private float chipBandHeight = 34f;
        [Tooltip("STATS chip font (current value and +per-buy). Mobile scale only. A wide strip does not enlarge it.")]
        [SerializeField] private float statsChipFontSize = 10f;
        [Header("Mobile / touch")]
        [Tooltip("Multiplies bar height, button width, fonts, ticks, and padding on phones/tablets so the bottom upgrade strip is easier to read and tap.")]
        [SerializeField] private float mobileHudScale = 1.48f;
        [Tooltip("Top inset for the title area (from button top). Increase to move title down.")]
        [SerializeField] private float titleAreaTopInset = 16f;
        [Tooltip("Right inset reserved for the vertical upgrade ticks column.")]
        [SerializeField] private float tickColumnRightInset = 14f;
        [Tooltip("Horizontal offset of the tick column from the button's right edge (negative = inset).")]
        [SerializeField] private float tickColumnFromRight = -5f;
        [Tooltip("Vertical offset of the upgrade tick column (center anchor). Increase to move ticks up. Clamped so the squares stay inside the button.")]
        [SerializeField] private float ticksCenterYOffset = -3f;
        [Tooltip("Largest Extra Level square (logical pixels before scale). The column never grows the button; squares shrink to fit barHeight when this would overflow.")]
        [SerializeField] private float tickSquareSize = 10f;
        [Tooltip("Gap between Extra Level squares (logical pixels before mobile scale).")]
        [SerializeField] private float tickSquareGap = 1f;
        [Tooltip("Space above and below the Extra Level column inside the button (logical pixels before mobile scale).")]
        [SerializeField] private float tickColumnVerticalPad = 2f;
        [Tooltip("Ability name on each upgrade button. Mobile scale only — strip width does not enlarge it.")]
        [SerializeField, FormerlySerializedAs("titleFontSizeMax")] private float titleFontSize = 11f;

        [Header("Ability reset")]
        [Tooltip("Hold RESET this long to zero that ability. No gem refund. Release early cancels.")]
        [SerializeField] private float abilityResetHoldSeconds = 3f;

        [Header("STATS row toggle")]
        [Tooltip("When on, the top value/+per-buy chips and their hover tips are available.")]
        [SerializeField] private bool statsChipsVisible = true;
        [Tooltip("Seconds the pointer must rest on one STATS chip before the calculation card opens. Leaving early cancels. A quick pass across the row does not pop a card.")]
        [SerializeField] private float abilityStatHoverDelaySeconds = 1f;
        [Tooltip("Tallest a calculation card may get, as a share of the screen height. A longer card scrolls: mouse wheel while resting on the chip, or hold and drag on touch.")]
        [SerializeField, Range(0.3f, 1f)] private float abilityTipMaxScreenHeight = 0.7f;
        [Tooltip("Width of the small [S]TATS toggle (logical pixels before scale). Layout never draws it narrower than 72.")]
        [SerializeField] private float statsToggleWidth = 72f;
        [Tooltip("Height of the small STATS toggle control (logical pixels before scale).")]
        [SerializeField] private float statsToggleHeight = 18f;

        [Header("Visual Styling — dark glass HUD")]
        [Tooltip("Near-black void glass fill shared by top chips and bottom upgrade buttons.")]
        [SerializeField] private Color glassFillColor = new Color(0.04f, 0.06f, 0.09f, 0.92f);
        [Tooltip("How much category colour bleeds into the glass fill when READY (0 = pure void, 1 = full flood).")]
        [SerializeField, Range(0f, 0.45f)] private float categoryFillBlend = 0.16f;
        [Tooltip("Subtle inner shade on bottom buttons (kept very dark).")]
        [SerializeField] private Color buttonInnerShadeColor = new Color(0f, 0f, 0f, 0.28f);

        [Header("Upgrade button states")]
        [Tooltip("Title / body text when the slot can be purchased (enough gems).")]
        [SerializeField] private Color readyTitleColor = new Color(0.88f, 0.92f, 0.98f, 1f);
        [Tooltip("Fill darken + desaturate when LOCKED (not enough gems). Higher = flatter / greyer.")]
        [SerializeField, Range(0f, 1f)] private float lockedDim = 0.55f;
        [Tooltip("Cost digits when LOCKED — amber “can’t afford” signal.")]
        [SerializeField] private Color lockedCostColor = new Color(0.72f, 0.55f, 0.35f, 0.85f);
        [Tooltip("How much white is mixed into the ability colour for MAXED title / MAX label (proud completed chrome).")]
        [SerializeField, Range(0f, 0.55f)] private float maxedTitleBrighten = 0.32f;

        [Header("Cost icon")]
        [Tooltip("Shown next to the gem cost on each bottom upgrade slot. If empty, falls back to WorldStatLabelIcons.Gem.")]
        [SerializeField] private Sprite gemCostIconSprite;
        [SerializeField] private float gemIconSize = 11f;
        /// <summary>
        /// Off-white tint for gem icon + cost digits when READY. Not moon-label red.
        /// </summary>
        [SerializeField] private Color gemCostIconColor = new Color(0.9f, 0.92f, 0.95f, 1f);

        const string StatsChipsPrefsKey = "TitanOrbit.AbilityStatsChipsVisible";

        /// <summary>
        /// Overlay-canvas sort for the hover calculation card.
        /// Main HUD canvas is 0; rocket / space-brake / ordnance overlays are 80; turret pad is 120;
        /// comms is 150; orbit station is 200. 160 sits above gameplay HUD and below dock / death / match-end.
        /// <see cref="Transform.SetAsLastSibling"/> only wins inside one canvas — it cannot beat
        /// those overlay canvases. The sort lives on an always-active host, not the inactive tip
        /// child: Unity drops <c>overrideSorting</c> when you set it on a disabled GameObject.
        /// </summary>
        const int AbilityTipSortingOrder = 160;

        /// <summary>
        /// Purchase affordance for one bottom upgrade slot.
        /// Ready = can buy; Locked = room to level but not enough gems; Maxed = at ship-level cap;
        /// Unavailable = MEGA hull — button stays visible but purchases and tick squares are off.
        /// </summary>
        enum UpgradeSlotVisualState
        {
            Ready = 0,
            Locked = 1,
            Maxed = 2,
            Unavailable = 3
        }

        private static readonly string[] Titles =
        {
            "Fire Power", "Bullet Speed",
            "Health Cap", "Health Regen",
            "Energy Cap", "Energy Regen",
            "Move Speed", "Turn Speed",
            "Gem Cap", "Troop Cap"
        };

        private GameObject rootPanel;
        private RectTransform _stripRootRect;
        private RectTransform _layoutCanvasRect;
        private RectTransform[] _buttonRects = new RectTransform[10];
        private bool _uiBuilt;
        private float _lastLayoutWidth = -1f;

        private Button[] buttons = new Button[10];
        private TextMeshProUGUI[] titleTexts = new TextMeshProUGUI[10];
        private GameObject[] tickContainers = new GameObject[10];
        private Image[] buttonImages = new Image[10];
        private Outline[] buttonOutlines = new Outline[10];
        private Image[] buttonAccentRails = new Image[10];
        private Color[] buttonCategoryColors = new Color[10];
        private TextMeshProUGUI[] keyLabels = new TextMeshProUGUI[10];
        private TextMeshProUGUI[] costLabels = new TextMeshProUGUI[10];
        private Image[] costGemIcons = new Image[10];
        private readonly UpgradeSlotVisualState[] _lastSlotVisualState =
        {
            (UpgradeSlotVisualState)(-1), (UpgradeSlotVisualState)(-1), (UpgradeSlotVisualState)(-1),
            (UpgradeSlotVisualState)(-1), (UpgradeSlotVisualState)(-1), (UpgradeSlotVisualState)(-1),
            (UpgradeSlotVisualState)(-1), (UpgradeSlotVisualState)(-1), (UpgradeSlotVisualState)(-1),
            (UpgradeSlotVisualState)(-1)
        };

        // --- Hold-to-reset (visible only when that ability has at least one Extra Level) ---
        private GameObject[] _resetHoldRoots = new GameObject[10];
        private RectTransform[] _resetHoldRects = new RectTransform[10];
        private Image[] _resetHoldFills = new Image[10];
        private TextMeshProUGUI[] _resetHoldLabels = new TextMeshProUGUI[10];
        private int _resetHoldIndex = -1;
        private float _resetHoldStart;
        /// <summary>
        /// Slot whose RESET pointer is still down. Hiding the chip or flipping the parent
        /// Button back to interactable mid-press made Unity treat the release as a purchase.
        /// </summary>
        private int _resetPointerBlockIndex = -1;
        /// <summary>Slot that just finished a RESET press — swallow Button.onClick this/next frame.</summary>
        private int _resetClickSuppressIndex = -1;
        private int _resetClickSuppressThroughFrame = -1;
        static Sprite s_resetFillSprite;

        // --- Quick-stat chips above each ability button ---
        private RectTransform[] _chipRects = new RectTransform[10];
        private TextMeshProUGUI[] _chipValueTexts = new TextMeshProUGUI[10];
        private readonly string[] _lastChipText = new string[10];
        /// <summary>
        /// Always-active host for the ability calculation card. Owns the overlay Canvas so Unity
        /// keeps sort 160 registered even while the tip child is hidden. Parent of
        /// <see cref="_abilityTipPanel"/>. Stretch-matches the layout canvas so tip
        /// <c>anchoredPosition</c> stays in the same space as the upgrade strip.
        /// </summary>
        private GameObject _abilityTipOverlay;

        private GameObject _abilityTipPanel;
        private RectTransform _abilityTipRect;
        private TextMeshProUGUI _abilityTipLabel;
        /// <summary>[TITAN-ORBIT] Sci-fi chrome handles — accent stripe recolors per ability category.</summary>
        private ShipStatTooltipChrome.Handles _abilityTipChrome;
        /// <summary>Card width at build time. A narrow screen shrinks the card, never this.</summary>
        private float _abilityTipFullWidth;
        /// <summary>Distance the open card is scrolled down, in canvas units.</summary>
        private float _abilityTipScroll;
        /// <summary>Full text height of the open card, in canvas units.</summary>
        private float _abilityTipContentHeight;
        /// <summary>
        /// True while a press that began on the open card's chip is dragging its text.
        /// The pointer may leave the chip, or cross other chips, without closing the card.
        /// </summary>
        private bool _abilityTipDragging;
        private int? _activeAbilityTipIndex;
        private int? _pendingHideAbilityTip;
        /// <summary>
        /// Chip the pointer is resting on, waiting out <see cref="abilityStatHoverDelaySeconds"/>
        /// before <see cref="PresentAbilityStatTooltip"/> runs. Null when nothing is pending.
        /// </summary>
        private int? _pendingShowAbilityTip;
        /// <summary>Unscaled time when the pending STATS chip may open its card.</summary>
        private float _abilityTipShowAtUnscaled;
        /// <summary>Last laid-out Extra Level square edge, in canvas pixels. Tick rebuilds reuse it.</summary>
        private float _laidOutTickSquare = 8f;
        /// <summary>Last laid-out gap between Extra Level squares, in canvas pixels.</summary>
        private float _laidOutTickGap = 1f;
        /// <summary>Last laid-out upgrade button size. MEGA chrome reapplies the title box from these.</summary>
        private float _laidOutButtonW;
        private float _laidOutButtonH;
        /// <summary>Title box insets from the last layout pass (canvas pixels).</summary>
        private float _titleTopInset = 16f;
        private float _titleBottomInset = 18f;
        private float _titleSidePad = 4f;

        /// <summary>How many Extra Level squares a fully upgraded ability can show.</summary>
        const int UpgradeTickSlotCount = 7;
        private string _lastAbilityTipBody = "";
        private ShipSpeedometerHUD _cachedSpeedometer;
        private bool _triedSpeedometerLookup;
        private float _lastChipBandH = -1f;
        private bool _lastStatsChipsVisible = true;

        /// <summary>
        /// Fingerprint of ship identity + ability levels. When this changes we rebuild chips / tips.
        /// [TITAN-ORBIT] Avoids StringBuilder + TMP ForceMeshUpdate every Update (Profiler GC spike).
        /// </summary>
        private int _statsSnapshotKey = int.MinValue;

        /// <summary>Last painted cargo bucket (rounded gems). Grind changes this every pulse.</summary>
        private int _lastGemBucket = int.MinValue;

        /// <summary>Unscaled time of the last chip paint (cargo-only rebuilds are throttled).</summary>
        private float _lastChipPaintTime = -999f;

        /// <summary>Min seconds between gem-only STATS chip rebuilds while grinding.</summary>
        const float CargoChipRepaintMinInterval = 0.4f;

        /// <summary>
        /// Cheap identity (no chassis string / part aggregate). When this is unchanged we skip
        /// <see cref="TryResolveChipLiveContext"/> — that path allocated ~27KB every LateUpdate
        /// (Profiler: ShipAttributeUpgradeHUD self GC).
        /// </summary>
        int _lastCheapIdentityKey = int.MinValue;

        /// <summary>Last time we walked equipped gear for the chip snapshot key.</summary>
        float _lastEquipmentPollTime = -999f;

        // --- STATS toggle (shows/hides chip row + hover tips) ---
        private RectTransform _statsToggleRect;
        private TextMeshProUGUI _statsToggleLabel;
        private Image _statsToggleBg;

        private float _layoutScale = 1f;
        private float _elementScale = 1f;

        private const float FontSizeScale = 1f;

        /// <summary>
        /// [TITAN-ORBIT] Last successful ship + attribute snapshot. GhostSpawnBacklog skips full ship
        /// scans; brief misses used to SetActive(false) the strip or paint zero ticks mid-combat.
        /// </summary>
        private bool _hasHudCache;
        private ShipState _cachedShip;
        private ShipAttributeUpgradeState _cachedAttrs;
        private bool _lastShowActive;
        private readonly int[] _lastTickLevels = { -1, -1, -1, -1, -1, -1, -1, -1, -1, -1 };
        private int _lastMaxUpgrades = -1;
        private int _lastCost = -1;
        /// <summary>Cached <c>cost.ToString()</c> so Update does not allocate 10 number strings per frame.</summary>
        private string _cachedCostNumberText = "";
        private readonly string[] _lastCostText = new string[10];
        private bool _slotVisualsSeeded;
        /// <summary>
        /// Last MEGA vs regular hull we painted. Null until the first Update so a MEGA spawn
        /// hides ticks immediately instead of waiting for a ship swap.
        /// </summary>
        private bool? _lastMegaHud;

        /// <summary>Cached minimap rect so layout dirty-checks do not FindFirstObjectByType every frame.</summary>
        private RectTransform _cachedMinimapRect;

        /// <summary>
        /// Ignore sub-pixel noise when deciding whether the strip must relayout.
        /// Windowed / non-integer canvas scale makes 0.01–0.4 unit wobble look like the whole bar jittering.
        /// </summary>
        private const float LayoutDirtyEpsilon = 0.5f;

        private int _lastScreenW = -1;
        private int _lastScreenH = -1;
        private Vector2 _lastCanvasSize = new Vector2(-1f, -1f);
        private Vector2 _lastMinimapSize = new Vector2(-1f, -1f);
        private Vector2 _lastMinimapPos = new Vector2(float.NaN, float.NaN);
        private float _lastInsetL = float.NaN;
        private float _lastInsetB = float.NaN;
        private float _lastBarH = -1f;
        private float _lastButtonW = -1f;
        private float _lastSpacing = -1f;

        private float S(float v) => v * _layoutScale;
        private float E(float v) => v * _elementScale;
        private float F(float nominalFontSize) => E(nominalFontSize * FontSizeScale);

        public float GetUpgradeBarCanvasHeight()
        {
            if (rootPanel == null) return 0f;
            return ((RectTransform)rootPanel.transform).sizeDelta.y;
        }

        public float GetUpgradeStripReserveHeight()
        {
            if (_stripRootRect == null) return GetUpgradeBarCanvasHeight();
            return _stripRootRect.anchoredPosition.y + _stripRootRect.sizeDelta.y;
        }

        private void OnEnable()
        {
            // [TITAN-ORBIT] Do not force-hide here — this component lives on gameplayRoot, so any
            // brief OnDisable/OnEnable would blink the whole strip for a frame.
            _lastShowActive = false;
        }

        private void OnDisable()
        {
            if (rootPanel != null)
                rootPanel.SetActive(false);
            _lastShowActive = false;
        }

        /// <summary>
        /// Resolves live ship + attrs, or holds the last-good cache while Instantiates gate ship scans.
        /// </summary>
        /// <returns>False only when there is no ship and no cache to show.</returns>
        private bool TryGetUpgradeHudSnapshot(out ShipState ship, out ShipAttributeUpgradeState attrs)
        {
            // --- Live ECS read ---
            bool hasShip = EcsGameBridge.TryGetLocalShipState(out ship);
            bool hasAttrs = EcsGameBridge.TryGetLocalShipAttributeUpgrades(out attrs);

            if (hasShip)
            {
                _cachedShip = ship;
                if (hasAttrs)
                    _cachedAttrs = attrs;
                else if (_hasHudCache)
                    attrs = _cachedAttrs;
                else
                    attrs = default;
                _hasHudCache = true;
                return true;
            }

            // --- Hold last good snapshot during GhostSpawnBacklog ---
            // [TITAN-ORBIT] Same pattern as ShipSpeedometerHUD: pose / HasLocalPlayerShip means the
            // ship still exists; only the entity query was skipped for Crash!!! safety.
            if (_hasHudCache &&
                (EcsGameBridge.HasLocalPlayerShip() || ShipDisplayPose.HasLocalPose) &&
                !ClientTeamFlowState.ShouldSuppressLocalPlayerControl())
            {
                ship = _cachedShip;
                attrs = _cachedAttrs;
                return true;
            }

            ship = default;
            attrs = default;
            return false;
        }

        /// <summary>Gameplay gate only — does not require the bar to already exist.</summary>
        private bool CanShowUpgradeBar()
        {
            // --- CanShowUpgradeBar ---
            if (!upgradeBarEnabled)
                return false;
            if (!EcsGameBridge.HasLocalPlayerShip() && !(_hasHudCache && ShipDisplayPose.HasLocalPose))
                return false;
            if (!TryGetUpgradeHudSnapshot(out var ship, out _))
                return false;
            if (ship.IsDead || ship.AwaitingTeamSelection || ship.Team == TeamId.None)
                return false;
            if (HUDController.GameplayChromeObscured)
                return false;

            return true;
        }

        /// <summary>
        /// True when the local hull is a MEGA. Stats chips stay useful; Extra Level purchases
        /// and the tick squares are blocked.
        /// <para>
        /// [TITAN-ORBIT] MEGA plow instantly destroys rocks → gem Instantiates →
        /// <see cref="ClientJoinSettleCache.GhostSpawnBacklog"/>. A miss from
        /// <see cref="TryGetLocalShipEntityOnWorld"/> used to read as “not MEGA” and flip the
        /// bottom strip (ticks + gem costs) for a frame. Seeded
        /// <see cref="EcsGameBridge.TryGetLocalMegaShipState"/> plus <see cref="_lastMegaHud"/>
        /// keep chrome stable through that burst.
        /// </para>
        /// </summary>
        bool IsLocalShipMega()
        {
            if (TryGetLocalMegaCatalogIndex(out _))
                return true;

            // --- Live regular hull ---
            // [HYBRID] Seeded ship state without MegaShipState means this is not a MEGA.
            if (EcsGameBridge.TryGetLocalShipState(out _))
                return false;

            // --- Instantiates miss: hold last painted identity ---
            // [TITAN-ORBIT] Do not treat a gated entity lookup as “sold the MEGA”.
            return _lastMegaHud == true;
        }

        /// <summary>
        /// Reads the local owner's <see cref="MegaShipState.CatalogIndex"/> when the hull is a MEGA.
        /// Uses the seeded local-ship lookup — no extra archetype gather (Join Team Crash!!! safe).
        /// </summary>
        /// <param name="catalogIndex">MEGA catalog row when this returns true.</param>
        /// <returns>True when the local ghost is a MEGA with a readable catalog index.</returns>
        static bool TryGetLocalMegaCatalogIndex(out ushort catalogIndex)
        {
            catalogIndex = 0;

            // --- Seeded / cached owner (safe during GhostSpawnBacklog) ---
            // [TITAN-ORBIT] TryGetLocalShipEntityOnWorld gathers and returns false while
            // ShouldSkipShipEntityQueries — that is the MEGA-plow UI flicker. Prefer the
            // Instantiates-hook seed the same way ShipState HUD reads do.
            if (EcsGameBridge.TryGetLocalMegaShipState(out MegaShipState mega))
            {
                catalogIndex = mega.CatalogIndex;
                return true;
            }

            return false;
        }

        private bool ShouldShowUpgradeBar() =>
            _uiBuilt && rootPanel != null && CanShowUpgradeBar();

        private bool TryResolveLayoutCanvas()
        {
            // --- Attempt resolution ---
            if (_layoutCanvasRect != null)
                return true;

            var canvas = GetComponentInParent<Canvas>();
            if (canvas == null)
                canvas = UnityEngine.Object.FindFirstObjectByType<Canvas>();
            if (canvas == null)
                return false;

            canvas = canvas.rootCanvas != null ? canvas.rootCanvas : canvas;
            _layoutCanvasRect = canvas.transform as RectTransform;
            return _layoutCanvasRect != null;
        }

        /// <summary>Whole-canvas-unit snap — stops half-pixel shimmer in windowed / scaled canvases.</summary>
        private static float SnapUi(float v) => Mathf.Round(v);

        private static bool NearlyEqual(float a, float b) => Mathf.Abs(a - b) < LayoutDirtyEpsilon;

        private void EnsureMinimapRectCached()
        {
            // --- Cache minimap RectTransform ---
            if (_cachedMinimapRect != null)
                return;
            var minimap = UnityEngine.Object.FindFirstObjectByType<MinimapController>();
            if (minimap != null)
                _cachedMinimapRect = minimap.transform as RectTransform;
        }

        private static bool TryGetMinimapLeftLocalX(RectTransform layoutSpace, RectTransform minimapRect, out float minimapLeftLocalX)
        {
            // --- Attempt resolution ---
            minimapLeftLocalX = 0f;
            if (layoutSpace == null || minimapRect == null)
                return false;
            Bounds b = RectTransformUtility.CalculateRelativeRectTransformBounds(layoutSpace, minimapRect);
            minimapLeftLocalX = b.min.x;
            return true;
        }

        /// <summary>
        /// True when screen, canvas, or minimap geometry changed enough to justify a strip relayout.
        /// Sub-pixel wobble from CalculateRelativeRectTransformBounds is intentionally ignored.
        /// </summary>
        private bool IsStripLayoutDirty()
        {
            // --- Dirty check (no writes) ---
            if (Screen.width != _lastScreenW || Screen.height != _lastScreenH)
                return true;

            if (!TryResolveLayoutCanvas())
                return false;

            Vector2 canvasSize = _layoutCanvasRect.rect.size;
            if (!NearlyEqual(canvasSize.x, _lastCanvasSize.x) || !NearlyEqual(canvasSize.y, _lastCanvasSize.y))
                return true;

            EnsureMinimapRectCached();
            if (_cachedMinimapRect != null)
            {
                Vector2 mmSize = _cachedMinimapRect.sizeDelta;
                Vector2 mmPos = _cachedMinimapRect.anchoredPosition;
                if (!NearlyEqual(mmSize.x, _lastMinimapSize.x) || !NearlyEqual(mmSize.y, _lastMinimapSize.y))
                    return true;
                if (float.IsNaN(_lastMinimapPos.x) ||
                    !NearlyEqual(mmPos.x, _lastMinimapPos.x) ||
                    !NearlyEqual(mmPos.y, _lastMinimapPos.y))
                    return true;
            }

            return false;
        }

        private void RememberLayoutInputs()
        {
            // --- Latch inputs after a successful layout pass ---
            _lastScreenW = Screen.width;
            _lastScreenH = Screen.height;
            if (_layoutCanvasRect != null)
                _lastCanvasSize = _layoutCanvasRect.rect.size;
            EnsureMinimapRectCached();
            if (_cachedMinimapRect != null)
            {
                _lastMinimapSize = _cachedMinimapRect.sizeDelta;
                _lastMinimapPos = _cachedMinimapRect.anchoredPosition;
            }
        }

        private bool TryComputeStripMetrics(out float insetL, out float insetB, out float availableWidth, out float barH, out float buttonW, out float spacing, bool forceCanvasUpdate)
        {
            // --- Attempt resolution ---
            insetL = insetB = availableWidth = barH = buttonW = spacing = 0f;
            if (!TryResolveLayoutCanvas())
                return false;

            // [UNITY] ForceUpdateCanvases is expensive — only on first build / forced layout.
            if (forceCanvasUpdate)
                Canvas.ForceUpdateCanvases();

            Rect canvasRect = _layoutCanvasRect.rect;
            float canvasW = canvasRect.width;
            float canvasH = canvasRect.height;
            if (canvasW < 100f || canvasH < 100f)
            {
                var scaler = _layoutCanvasRect.GetComponent<CanvasScaler>();
                if (scaler != null)
                {
                    canvasW = scaler.referenceResolution.x;
                    canvasH = scaler.referenceResolution.y;
                }
            }

            if (canvasW < 100f || canvasH < 100f)
                return false;

            // Touch play includes WebGL phones, which do not set Application.isMobilePlatform.
            // Keep the strip on the bottom edge — the stick rest hint sits above it.
            _layoutScale = TitanOrbitTouchPlay.IsActive ? Mathf.Clamp(mobileHudScale, 1f, 2.25f) : 1f;
            insetL = S(upgradeStripInsetFromLeft);
            insetB = S(upgradeStripInsetFromBottom);
            spacing = S(buttonSpacing);
            barH = S(barHeight);

            float leftEdgeX = canvasRect.xMin + insetL;
            float rightEdgeX = canvasRect.xMax;

            EnsureMinimapRectCached();
            if (TryGetMinimapLeftLocalX(_layoutCanvasRect, _cachedMinimapRect, out float minimapLeftLocalX))
                rightEdgeX = minimapLeftLocalX - S(minimapHorizontalGap);
            else
                rightEdgeX = canvasRect.xMin + canvasW - S(fallbackRightReserve);

            availableWidth = rightEdgeX - leftEdgeX;
            float nominalW = 10f * S(buttonWidth) + 9f * spacing;
            float minW = nominalW * minWidthFitScale;
            availableWidth = Mathf.Max(minW, availableWidth);

            // Fill the strip between the left edge and minimap (scale up as well as down).
            _elementScale = _layoutScale * (nominalW > 0.01f ? availableWidth / nominalW : 1f);
            buttonW = Mathf.Max(24f, (availableWidth - 9f * spacing) / 10f);

            // --- Pixel snap (stable under windowed / non-integer canvas scale) ---
            // [UNITY] Fractional RectTransform sizes shimmer when the game view is not 1:1 pixels.
            insetL = SnapUi(insetL);
            insetB = SnapUi(insetB);
            spacing = SnapUi(spacing);
            barH = SnapUi(barH);
            buttonW = SnapUi(buttonW);
            availableWidth = 10f * buttonW + 9f * spacing;
            return availableWidth > 1f;
        }

        private void RefreshUpgradeStripLayout(bool force)
        {
            // --- RefreshUpgradeStripLayout ---
            if (!_uiBuilt || _stripRootRect == null)
                return;
            if (!TryComputeStripMetrics(out float insetL, out float insetB, out float availableWidth, out float barH, out float buttonW, out float spacing, forceCanvasUpdate: force))
                return;

            RememberLayoutInputs();

            // Skip writes when snapped metrics match last apply — no per-frame position chase.
            // Chip band stays on the mobile scale (S), same as the button height. Width-fit (E)
            // would make the chips taller on a wide screen and stack more height on the strip.
            float chipH = SnapUi(S(chipBandHeight));
            bool chipsOn = statsChipsVisible;
            bool metricsUnchanged =
                !force &&
                NearlyEqual(availableWidth, _lastLayoutWidth) &&
                NearlyEqual(insetL, _lastInsetL) &&
                NearlyEqual(insetB, _lastInsetB) &&
                NearlyEqual(barH, _lastBarH) &&
                NearlyEqual(buttonW, _lastButtonW) &&
                NearlyEqual(spacing, _lastSpacing) &&
                NearlyEqual(chipH, _lastChipBandH) &&
                chipsOn == _lastStatsChipsVisible;
            if (metricsUnchanged)
                return;

            _lastLayoutWidth = availableWidth;
            _lastInsetL = insetL;
            _lastInsetB = insetB;
            _lastBarH = barH;
            _lastButtonW = buttonW;
            _lastSpacing = spacing;
            _lastChipBandH = chipH;
            _lastStatsChipsVisible = chipsOn;

            // [TITAN-ORBIT] Strip = optional chip band + ability buttons. STATS toggle sits top-left.
            // Button height is the inspector bar (SampleScene is 75, minus a small lip). Squares
            // and the title fit inside that. They do not add a second, taller content height.
            float gap = SnapUi(E(4f));
            float buttonH = ComputeUpgradeButtonHeight(out float tickSquare, out float tickGap);
            _laidOutTickSquare = tickSquare;
            _laidOutTickGap = tickGap;
            _laidOutButtonW = buttonW;
            _laidOutButtonH = buttonH;
            float toggleH = SnapUi(S(statsToggleHeight));
            float chipBand = chipsOn ? chipH : 0f;
            float chipGap = chipsOn ? gap : 0f;
            // Toggle always peeks above the button row (and above chips when they are on).
            float totalH = SnapUi(buttonH + chipGap + chipBand + gap + toggleH);
            _stripRootRect.anchoredPosition = new Vector2(insetL, insetB);
            _stripRootRect.sizeDelta = new Vector2(availableWidth, totalH);

            // [S]TATS is one character wider than the old [STATS] label. A saved
            // 58px width clips the hotkey, so the control never draws narrower than 72.
            float toggleW = Mathf.Max(SnapUi(S(statsToggleWidth)), SnapUi(S(72f)));
            if (_statsToggleRect != null)
            {
                _statsToggleRect.anchorMin = new Vector2(0f, 0f);
                _statsToggleRect.anchorMax = new Vector2(0f, 0f);
                _statsToggleRect.pivot = new Vector2(0f, 0f);
                _statsToggleRect.anchoredPosition = new Vector2(0f, buttonH + chipGap + chipBand + gap);
                _statsToggleRect.sizeDelta = new Vector2(toggleW, toggleH);
            }

            if (_statsToggleLabel != null)
                _statsToggleLabel.fontSize = Mathf.Max(8f, S(10f));

            for (int i = 0; i < 10; i++)
            {
                float x = i * (buttonW + spacing);
                if (_buttonRects[i] != null)
                {
                    // Buttons sit on the strip floor.
                    _buttonRects[i].anchorMin = new Vector2(0f, 0f);
                    _buttonRects[i].anchorMax = new Vector2(0f, 0f);
                    _buttonRects[i].pivot = new Vector2(0f, 0f);
                    _buttonRects[i].anchoredPosition = new Vector2(x, 0f);
                    _buttonRects[i].sizeDelta = new Vector2(buttonW, buttonH);
                }

                if (_chipRects[i] != null)
                {
                    bool showChip = chipsOn;
                    if (_chipRects[i].gameObject.activeSelf != showChip)
                        _chipRects[i].gameObject.SetActive(showChip);
                    if (showChip)
                    {
                        _chipRects[i].anchorMin = new Vector2(0f, 0f);
                        _chipRects[i].anchorMax = new Vector2(0f, 0f);
                        _chipRects[i].pivot = new Vector2(0f, 0f);
                        _chipRects[i].anchoredPosition = new Vector2(x, buttonH + gap);
                        _chipRects[i].sizeDelta = new Vector2(buttonW, chipH);
                    }
                }

                // STATS numbers stay small enough for the chip. F(12) tracked strip width and
                // overflowed the 34px band (value, +per-buy, and the bullet-type line).
                ApplyStatsChipTextStyle(_chipValueTexts[i]);

                // Title, gem cost, hotkey, and Extra Level squares — all in this button's box.
                LayoutUpgradeButtonContents(i, buttonW, buttonH);
            }

            RefreshStatsToggleVisual();
        }

        private void OnValidate()
        {
            if (Application.isPlaying && _uiBuilt)
                RefreshUpgradeStripLayout(force: true);
        }

        /// <summary>
        /// Height of one bottom upgrade button, in canvas pixels.
        /// </summary>
        /// <param name="square">
        /// Edge length of one Extra Level square. Fills the button's inner height, and never
        /// larger than <see cref="tickSquareSize"/>, so a big square cannot stretch the strip.
        /// </param>
        /// <param name="gap">Pixel gap between those squares.</param>
        /// <returns>
        /// Snapped button height: inspector <see cref="barHeight"/> on the mobile scale, minus a
        /// 6px lip. Same height the strip used before the squares were allowed to grow the button.
        /// </returns>
        float ComputeUpgradeButtonHeight(out float square, out float gap)
        {
            // --- Height is the bar, not the square stack ---
            // S() is mobile scale only. E() also grows with how wide the strip is. Using E()
            // for seven 13px squares made every button about twice as tall as barHeight (75
            // in SampleScene). The lip matches the previous `barHeight - 6` button.
            float buttonH = SnapUi(Mathf.Max(36f, S(barHeight) - S(6f)));

            // Gap and pad stay on the mobile scale too. Width-fit would fatten the gaps and
            // leave the squares smaller inside the same short button.
            gap = Mathf.Max(0f, SnapUi(S(tickSquareGap)));
            float pad = Mathf.Max(0f, S(tickColumnVerticalPad));
            float squareCap = Mathf.Max(1f, S(tickSquareSize));

            // Title box: hotkey band on top, gem cost on the bottom. If those two bands would
            // eat a short button, scale them down so the name still has a place to sit.
            float costRow = Mathf.Max(S(12f), S(gemIconSize) + S(2f));
            _titleTopInset = Mathf.Max(0f, S(titleAreaTopInset));
            _titleBottomInset = S(2f) + costRow;
            _titleSidePad = S(4f);
            float minTitle = S(titleFontSize) * 1.8f;
            float chrome = _titleTopInset + _titleBottomInset;
            if (chrome + minTitle > buttonH)
            {
                float budget = Mathf.Max(8f, buttonH - minTitle);
                float shrink = budget / Mathf.Max(1f, chrome);
                _titleTopInset *= shrink;
                _titleBottomInset *= shrink;
            }

            // --- Squares fill whatever vertical room the bar actually has ---
            float inner = Mathf.Max(4f, buttonH - pad * 2f);
            float gapSum = gap * (UpgradeTickSlotCount - 1);
            if (gapSum >= inner)
            {
                gap = 0f;
                gapSum = 0f;
            }
            square = Mathf.Floor((inner - gapSum) / UpgradeTickSlotCount);
            if (square > squareCap)
                square = squareCap;
            if (square < 1f)
                square = 1f;
            return buttonH;
        }

        /// <summary>
        /// Places the ability name, hotkey, gem cost, and Extra Level squares inside one button
        /// so none of them draw outside the rect. Called on strip layout and again when MEGA
        /// chrome hides the squares and the title can use the right gutter.
        /// </summary>
        /// <param name="index">Ability slot 0–9.</param>
        /// <param name="buttonW">Button width in canvas pixels.</param>
        /// <param name="buttonH">Button height in canvas pixels.</param>
        void LayoutUpgradeButtonContents(int index, float buttonW, float buttonH)
        {
            if (index < 0 || index >= 10)
                return;

            float square = _laidOutTickSquare;
            float tickGap = _laidOutTickGap;
            float stackH = UpgradeTickSlotCount * square + (UpgradeTickSlotCount - 1) * tickGap;
            bool ticksOn = tickContainers[index] != null && tickContainers[index].activeSelf;
            // The column is exactly one square wide so the cells stay square (not stretched
            // into the old 14px gutter). The title still respects tickColumnRightInset when
            // that reserved gutter is wider than the square plus its right pad.
            float columnW = square;
            float rightPad = Mathf.Max(E(3f), -E(tickColumnFromRight));

            // --- Ability name ---
            // The box stops above the gem cost and to the left of the squares. Wrap + ellipsis
            // keeps a long word inside that box instead of painting over the cost or the ticks.
            if (titleTexts[index] != null)
            {
                float rightInset = ticksOn
                    ? Mathf.Max(rightPad + columnW + E(2f), E(tickColumnRightInset))
                    : _titleSidePad;
                RectTransform titleRect = titleTexts[index].rectTransform;
                titleRect.anchorMin = Vector2.zero;
                titleRect.anchorMax = Vector2.one;
                titleRect.offsetMin = new Vector2(_titleSidePad, _titleBottomInset);
                titleRect.offsetMax = new Vector2(-rightInset, -_titleTopInset);
                // Original name size, without the width-fit multiplier. That multiplier is what
                // made these labels jump from readable to overflowing on a wide screen.
                titleTexts[index].enableAutoSizing = false;
                titleTexts[index].fontSize = Mathf.Max(8f, S(titleFontSize));
                titleTexts[index].enableWordWrapping = true;
                titleTexts[index].overflowMode = TextOverflowModes.Ellipsis;
                titleTexts[index].alignment = TextAlignmentOptions.Center;
            }

            // --- Hotkey digit, top-left ---
            // S(), not F(). F() multiplies by strip width and was the oversized extreme.
            if (keyLabels[index] != null)
            {
                keyLabels[index].enableAutoSizing = false;
                keyLabels[index].fontSize = Mathf.Max(8f, S(11f));
                RectTransform keyRect = keyLabels[index].rectTransform;
                keyRect.anchoredPosition = new Vector2(S(3f), -S(2f));
                keyRect.sizeDelta = new Vector2(S(14f), S(11f));
            }

            // --- Gem icon + cost, bottom center, no wider than this button ---
            if (costLabels[index] != null)
            {
                costLabels[index].enableAutoSizing = false;
                costLabels[index].fontSize = Mathf.Max(8f, S(10f));
                RectTransform costRow = costLabels[index].transform.parent as RectTransform;
                if (costRow != null)
                {
                    float rowH = Mathf.Max(E(14f), E(gemIconSize) + E(2f));
                    costRow.anchoredPosition = new Vector2(0f, E(3f));
                    costRow.sizeDelta = new Vector2(Mathf.Max(0f, buttonW - E(8f)), rowH);
                    LayoutRebuilder.ForceRebuildLayoutImmediate(costRow);
                }
            }

            if (costGemIcons[index] != null)
            {
                float gemSz = E(gemIconSize);
                LayoutElement gemLe = costGemIcons[index].GetComponent<LayoutElement>();
                if (gemLe != null)
                {
                    gemLe.preferredWidth = gemSz;
                    gemLe.preferredHeight = gemSz;
                }
                costGemIcons[index].rectTransform.sizeDelta = new Vector2(gemSz, gemSz);
            }

            // --- Extra Level column, right side, vertically inside the button ---
            if (tickContainers[index] != null)
            {
                RectTransform tickRect = tickContainers[index].GetComponent<RectTransform>();
                if (tickRect != null)
                {
                    // Scene value is negative (inset from the right edge). Never push the column
                    // out through the right or top/bottom edges.
                    float freeY = Mathf.Max(0f, (buttonH - stackH) * 0.5f);
                    float y = Mathf.Clamp(E(ticksCenterYOffset), -freeY, freeY);
                    tickRect.anchorMin = new Vector2(1f, 0.5f);
                    tickRect.anchorMax = new Vector2(1f, 0.5f);
                    tickRect.pivot = new Vector2(1f, 0.5f);
                    tickRect.anchoredPosition = new Vector2(-rightPad, y);
                    tickRect.sizeDelta = new Vector2(columnW, stackH);

                    VerticalLayoutGroup tickLayout = tickContainers[index].GetComponent<VerticalLayoutGroup>();
                    if (tickLayout != null)
                        tickLayout.spacing = tickGap;

                    ApplyTickCellSize(tickContainers[index], square);
                    if (ticksOn)
                        LayoutRebuilder.ForceRebuildLayoutImmediate(tickRect);
                }
            }

            LayoutAbilityResetChip(_resetHoldRects[index]);
            if (_resetHoldLabels[index] != null)
                _resetHoldLabels[index].fontSize = F(7f);
        }

        /// <summary>
        /// Locks every Extra Level square on this button to <paramref name="square"/> pixels.
        /// Min and preferred match so the vertical layout group cannot squash them when the
        /// column is exactly as tall as the stack.
        /// </summary>
        /// <param name="container">The button's tick column.</param>
        /// <param name="square">Edge length in canvas pixels.</param>
        static void ApplyTickCellSize(GameObject container, float square)
        {
            if (container == null)
                return;

            Transform root = container.transform;
            for (int i = 0; i < root.childCount; i++)
            {
                LayoutElement le = root.GetChild(i).GetComponent<LayoutElement>();
                if (le == null)
                    continue;
                le.minWidth = le.preferredWidth = square;
                le.minHeight = le.preferredHeight = square;
                le.flexibleWidth = 0f;
                le.flexibleHeight = 0f;
            }
        }

        private void EnsureUiBuilt()
        {
            // --- Ensure setup ---
            if (_uiBuilt || !upgradeBarEnabled || !CanShowUpgradeBar())
                return;
            BuildUI();
        }

        private void BuildUI()
        {
            // --- Build data ---
            if (_uiBuilt || !TryResolveLayoutCanvas())
                return;

            rootPanel = new GameObject("ShipAttributeUpgradeBar", typeof(RectTransform));
            RectTransform rootRect = rootPanel.GetComponent<RectTransform>();
            rootRect.SetParent(_layoutCanvasRect, false);
            rootRect.SetAsLastSibling();
            rootRect.localScale = Vector3.one;
            rootRect.anchorMin = Vector2.zero;
            rootRect.anchorMax = Vector2.zero;
            rootRect.pivot = Vector2.zero;

            _stripRootRect = rootRect;
            _uiBuilt = true;

            Image bgImage = rootPanel.AddComponent<Image>();
            bgImage.color = new Color(0f, 0f, 0f, 0f);
            bgImage.raycastTarget = false;
            rootPanel.SetActive(false);

            // Restore last STATS-row choice (default on for first-time players).
            if (PlayerPrefs.HasKey(StatsChipsPrefsKey))
                statsChipsVisible = PlayerPrefs.GetInt(StatsChipsPrefsKey, 1) != 0;

            string[] keyStrings = { "1", "2", "3", "4", "5", "6", "7", "8", "9", "0" };

            CreateStatsToggle(rootPanel.transform);

            for (int i = 0; i < 10; i++)
            {
                Color statColor = ShipAbilityCategoryColors.GetPowerBreakdownStatColorForHud(i);
                var btn = CreateUpgradeButton(rootPanel.transform, i, statColor, keyStrings[i]);
                buttons[i] = btn.button;
                titleTexts[i] = btn.titleText;
                tickContainers[i] = btn.tickContainer;
                buttonImages[i] = btn.bgImage;
                buttonOutlines[i] = btn.outline;
                buttonAccentRails[i] = btn.accentRail;
                buttonCategoryColors[i] = statColor;
                keyLabels[i] = btn.keyLabel;
                costLabels[i] = btn.costLabel;
                costGemIcons[i] = btn.costGemIcon;
                _buttonRects[i] = btn.buttonRect;
                _resetHoldRoots[i] = btn.resetRoot;
                _resetHoldRects[i] = btn.resetRect;
                _resetHoldFills[i] = btn.resetFill;
                _resetHoldLabels[i] = btn.resetLabel;
                _lastSlotVisualState[i] = (UpgradeSlotVisualState)(-1);

                var chip = CreateStatChip(rootPanel.transform, i, statColor);
                _chipRects[i] = chip.chipRect;
                _chipValueTexts[i] = chip.valueText;
            }

            BuildAbilityTipPanel();
            RefreshUpgradeStripLayout(force: true);
        }

        /// <summary>
        /// Small top-left [S]TATS control — toggles the chip row and its hover tips
        /// on/off. The S key calls the same flip from <see cref="LateUpdate"/>.
        /// </summary>
        void CreateStatsToggle(Transform parent)
        {
            GameObject go = new GameObject("StatsToggle");
            go.transform.SetParent(parent, false);
            _statsToggleRect = go.AddComponent<RectTransform>();

            _statsToggleBg = go.AddComponent<Image>();
            _statsToggleBg.raycastTarget = true;
            var outline = go.AddComponent<Outline>();
            outline.effectDistance = new Vector2(E(1f), E(1f));

            // Cool ice accent (not category-specific) — cockpit toggle chrome.
            Color ice = new Color(0.35f, 0.72f, 0.95f, 0.95f);
            ApplyGamerGlassChrome(_statsToggleBg, outline, ice, includeInnerShade: false);

            Button btn = go.AddComponent<Button>();
            btn.targetGraphic = _statsToggleBg;
            btn.onClick.AddListener(ToggleStatsChipsVisible);

            GameObject textGo = new GameObject("Label");
            textGo.transform.SetParent(go.transform, false);
            RectTransform textRt = textGo.AddComponent<RectTransform>();
            textRt.anchorMin = Vector2.zero;
            textRt.anchorMax = Vector2.one;
            textRt.offsetMin = new Vector2(E(2f), E(1f));
            textRt.offsetMax = new Vector2(E(-2f), E(-1f));
            _statsToggleLabel = textGo.AddComponent<TextMeshProUGUI>();
            _statsToggleLabel.alignment = TextAlignmentOptions.Center;
            _statsToggleLabel.fontStyle = FontStyles.Bold;
            _statsToggleLabel.fontSize = Mathf.Max(8f, S(10f));
            _statsToggleLabel.color = new Color(0.88f, 0.92f, 0.98f, 1f);
            _statsToggleLabel.raycastTarget = false;
            if (TMP_Settings.defaultFontAsset != null)
                _statsToggleLabel.font = TMP_Settings.defaultFontAsset;

            RefreshStatsToggleVisual();
        }

        /// <summary>Flips the STATS chip row and persists the choice.</summary>
        void ToggleStatsChipsVisible()
        {
            SetStatsChipsVisible(!statsChipsVisible);
        }

        /// <summary>
        /// Shows or hides the top value chips and their hover tooltips.
        /// Bottom upgrade buttons stay available either way.
        /// </summary>
        public void SetStatsChipsVisible(bool visible)
        {
            if (statsChipsVisible == visible && _uiBuilt)
            {
                RefreshStatsToggleVisual();
                return;
            }

            statsChipsVisible = visible;
            PlayerPrefs.SetInt(StatsChipsPrefsKey, visible ? 1 : 0);
            PlayerPrefs.Save();

            // Hide any open tip when collapsing the row (hover functionality off).
            if (!visible)
            {
                _pendingHideAbilityTip = null;
                _pendingShowAbilityTip = null;
                HideAbilityTipImmediate();
            }
            else
            {
                // Turning STATS back on — force one chip rebuild on the next Update.
                _statsSnapshotKey = int.MinValue;
                _lastCheapIdentityKey = int.MinValue;
            }

            if (_uiBuilt)
                RefreshUpgradeStripLayout(force: true);
            else
                RefreshStatsToggleVisual();
        }

        /// <summary>Paints STATS label + accent for the current on/off state.</summary>
        void RefreshStatsToggleVisual()
        {
            if (_statsToggleLabel != null)
                _statsToggleLabel.text = "[S]TATS";
            // Dim when off so the control still reads as a toggle, not a missing button.
            if (_statsToggleBg != null)
            {
                Color ice = new Color(0.35f, 0.72f, 0.95f, statsChipsVisible ? 0.95f : 0.45f);
                Color fill = Color.Lerp(glassFillColor, ice, statsChipsVisible ? categoryFillBlend : categoryFillBlend * 0.5f);
                fill.a = glassFillColor.a;
                _statsToggleBg.color = fill;
                var outline = _statsToggleBg.GetComponent<Outline>();
                if (outline != null)
                {
                    Color o = ice;
                    o.a = statsChipsVisible ? 0.9f : 0.4f;
                    outline.effectColor = o;
                }
            }

            if (_statsToggleLabel != null)
            {
                float a = statsChipsVisible ? 1f : 0.55f;
                _statsToggleLabel.color = new Color(0.88f, 0.92f, 0.98f, a);
            }
        }

        /// <summary>
        /// Shared dark-void glass + thin category accent — used by chips and bottom buttons.
        /// [TITAN-ORBIT] Matches titan-orbit-ui-space-gamer-theme (no full-panel colour floods).
        /// </summary>
        void ApplyGamerGlassChrome(Image fill, Outline outline, Color categoryAccent, bool includeInnerShade)
        {
            Color fillCol = Color.Lerp(glassFillColor, categoryAccent, categoryFillBlend);
            fillCol.a = glassFillColor.a;
            fill.color = fillCol;

            Color outlineCol = categoryAccent;
            outlineCol.a = 0.85f;
            outline.effectColor = outlineCol;
            outline.effectDistance = new Vector2(E(1f), E(1f));
            _ = includeInnerShade; // reserved — callers add InnerShade child when needed
        }

        /// <summary>
        /// Thin top accent rail (category tint only). Shared by chips and upgrade buttons.
        /// Returns the Image so hosts can recolor per Ready / Locked / Maxed state.
        /// </summary>
        static Image AddCategoryAccentRail(Transform parent, Color accent, float insetX, float thickness)
        {
            GameObject accentGo = new GameObject("Accent");
            accentGo.transform.SetParent(parent, false);
            RectTransform accentRt = accentGo.AddComponent<RectTransform>();
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.offsetMin = new Vector2(insetX, -thickness);
            accentRt.offsetMax = new Vector2(-insetX, -1f);
            Image accentImg = accentGo.AddComponent<Image>();
            Color c = accent;
            c.a = 0.9f;
            accentImg.color = c;
            accentImg.raycastTarget = false;
            return accentImg;
        }

        /// <summary>
        /// Resolves Ready / Locked / Maxed from level vs ship-level cap and current gems.
        /// </summary>
        static UpgradeSlotVisualState ResolveUpgradeSlotState(int currentLevel, int maxUpgrades, float currentGems, int cost)
        {
            if (currentLevel >= maxUpgrades)
                return UpgradeSlotVisualState.Maxed;
            if (currentGems >= cost - 0.01f)
                return UpgradeSlotVisualState.Ready;
            return UpgradeSlotVisualState.Locked;
        }

        /// <summary>
        /// Paints one bottom upgrade button for Ready / Locked / Maxed / Unavailable.
        /// We drive colours ourselves — Unity's default Button grey fade fights dark-glass chrome.
        /// Called from Update when a slot's affordance changes (gems cross the cost, hit MAX, or
        /// the local hull becomes a MEGA).
        /// </summary>
        void ApplyUpgradeSlotVisual(int index, UpgradeSlotVisualState state)
        {
            if (index < 0 || index >= 10 || buttonImages[index] == null)
                return;

            Color category = buttonCategoryColors[index];
            Image fill = buttonImages[index];
            Outline outline = buttonOutlines[index];
            Image rail = buttonAccentRails[index];
            TextMeshProUGUI title = titleTexts[index];
            TextMeshProUGUI key = keyLabels[index];
            TextMeshProUGUI cost = costLabels[index];
            Image gem = costGemIcons[index];
            Button btn = buttons[index];

            Color accent;
            Color fillCol;
            Color titleCol;
            Color keyCol;
            Color costCol;
            Color gemCol;
            bool interactable;

            switch (state)
            {
                case UpgradeSlotVisualState.Maxed:
                    // --- Completed chrome in this ability’s own colour ---
                    // Same proud full-tint treatment as the old gold MAXED look (fill wash, title,
                    // key, MAX label, ticks) — but Fire Power stays orange, Move Speed cyan, etc.
                    accent = category;
                    accent.a = 0.95f;
                    fillCol = Color.Lerp(glassFillColor, category, 0.22f);
                    fillCol.a = glassFillColor.a;
                    // Slightly brighter than the rail so title / MAX read clearly on dark glass.
                    titleCol = Color.Lerp(category, Color.white, maxedTitleBrighten);
                    titleCol.a = 1f;
                    keyCol = new Color(category.r, category.g, category.b, 0.9f);
                    costCol = titleCol;
                    gemCol = titleCol;
                    interactable = false;
                    break;

                case UpgradeSlotVisualState.Unavailable:
                    // --- MEGA: visible but not purchasable ---
                    // [TITAN-ORBIT] Same dim as Locked so the button reads "off", but no amber
                    // “need more gems” — Extra Levels are not a MEGA feature at all.
                    accent = Color.Lerp(category, new Color(0.35f, 0.38f, 0.42f, 1f), lockedDim);
                    accent.a = 0.4f;
                    fillCol = Color.Lerp(glassFillColor, accent, categoryFillBlend * 0.25f);
                    fillCol.a = glassFillColor.a * 0.92f;
                    titleCol = Color.Lerp(readyTitleColor, new Color(0.45f, 0.48f, 0.52f, 1f), lockedDim);
                    keyCol = new Color(0.4f, 0.45f, 0.52f, 0.65f);
                    costCol = new Color(0.5f, 0.55f, 0.6f, 0.7f);
                    gemCol = costCol;
                    interactable = false;
                    break;

                case UpgradeSlotVisualState.Locked:
                    // Dimmed category glass + amber cost (“need more gems”).
                    accent = Color.Lerp(category, new Color(0.35f, 0.38f, 0.42f, 1f), lockedDim);
                    accent.a = 0.45f;
                    fillCol = Color.Lerp(glassFillColor, accent, categoryFillBlend * 0.35f);
                    fillCol.a = glassFillColor.a * 0.92f;
                    titleCol = Color.Lerp(readyTitleColor, new Color(0.45f, 0.48f, 0.52f, 1f), lockedDim);
                    keyCol = new Color(0.4f, 0.45f, 0.52f, 0.65f);
                    costCol = lockedCostColor;
                    gemCol = lockedCostColor;
                    interactable = false;
                    break;

                default: // Ready
                    accent = category;
                    accent.a = 0.9f;
                    fillCol = Color.Lerp(glassFillColor, category, categoryFillBlend);
                    fillCol.a = glassFillColor.a;
                    titleCol = readyTitleColor;
                    keyCol = new Color(0.62f, 0.78f, 0.95f, 0.92f);
                    costCol = gemCostIconColor;
                    gemCol = gemCostIconColor;
                    interactable = true;
                    break;
            }

            fill.color = fillCol;
            if (outline != null)
            {
                Color o = accent;
                o.a = state == UpgradeSlotVisualState.Ready ? 0.9f
                    : state == UpgradeSlotVisualState.Maxed ? 0.95f
                    : 0.4f;
                outline.effectColor = o;
            }

            if (rail != null)
            {
                Color r = accent;
                r.a = state == UpgradeSlotVisualState.Locked || state == UpgradeSlotVisualState.Unavailable
                    ? 0.4f
                    : 0.95f;
                rail.color = r;
            }

            if (title != null) title.color = titleCol;
            if (key != null) key.color = keyCol;
            if (cost != null) cost.color = costCol;
            if (gem != null && gem.enabled) gem.color = gemCol;

            if (btn != null && btn.interactable != interactable)
                btn.interactable = interactable;

            // Tick marks: lit ticks match the slot accent (category colour when MAXED).
            // Unavailable hides the whole column — do not paint squares the player cannot buy.
            if (state != UpgradeSlotVisualState.Unavailable)
                ApplyTickStateColors(index, state, category);
        }

        /// <summary>
        /// Retints upgrade ticks when the slot state changes.
        /// MAXED lit ticks use that ability’s category colour (same proud chrome as the button).
        /// </summary>
        void ApplyTickStateColors(int index, UpgradeSlotVisualState state, Color category)
        {
            if (tickContainers == null || index < 0 || index >= tickContainers.Length || tickContainers[index] == null)
                return;
            if (!tickContainers[index].activeSelf)
                return;

            Color lit;
            if (state == UpgradeSlotVisualState.Maxed)
            {
                // Full ability colour — matches title / rail / MAX label on the maxed button.
                lit = category;
                lit.a = 1f;
            }
            else
            {
                lit = new Color(1f, 1f, 0.9f, 1f);
                // Slight category wash on Ready lit ticks so they match the button accent.
                if (state == UpgradeSlotVisualState.Ready)
                    lit = Color.Lerp(lit, category, 0.35f);
                else if (state == UpgradeSlotVisualState.Locked)
                    lit = Color.Lerp(lit, new Color(0.45f, 0.48f, 0.52f, 1f), lockedDim);
            }

            Color empty = state == UpgradeSlotVisualState.Locked
                ? new Color(0.22f, 0.24f, 0.28f, 0.55f)
                : new Color(0.3f, 0.3f, 0.35f, 0.8f);

            Transform container = tickContainers[index].transform;
            int litCount = _lastTickLevels[index];
            for (int i = 0; i < container.childCount; i++)
            {
                Image img = container.GetChild(i).GetComponent<Image>();
                if (img == null) continue;
                img.color = i < litCount ? lit : empty;
            }
        }

        /// <summary>
        /// Quick-stat chip above one ability button — value and +per-buy only (no title).
        /// Hover opens the calculation tip when the STATS row is visible.
        /// </summary>
        (RectTransform chipRect, TextMeshProUGUI valueText) CreateStatChip(Transform parent, int index, Color statColor)
        {
            GameObject chipObj = new GameObject($"StatChip_{index}");
            chipObj.transform.SetParent(parent, false);
            RectTransform chipRect = chipObj.AddComponent<RectTransform>();

            Image bg = chipObj.AddComponent<Image>();
            bg.raycastTarget = true;
            var outline = chipObj.AddComponent<Outline>();
            ApplyGamerGlassChrome(bg, outline, statColor, includeInnerShade: false);
            AddCategoryAccentRail(chipObj.transform, statColor, E(2f), E(3f));

            GameObject textGo = new GameObject("ChipText");
            textGo.transform.SetParent(chipObj.transform, false);
            RectTransform textRt = textGo.AddComponent<RectTransform>();
            textRt.anchorMin = Vector2.zero;
            textRt.anchorMax = Vector2.one;
            textRt.offsetMin = new Vector2(E(3f), E(2f));
            textRt.offsetMax = new Vector2(E(-3f), E(-4f));
            TextMeshProUGUI valueText = textGo.AddComponent<TextMeshProUGUI>();
            valueText.richText = true;
            valueText.color = new Color(0.88f, 0.92f, 0.98f, 1f);
            ApplyStatsChipTextStyle(valueText);
            valueText.raycastTarget = false;
            if (TMP_Settings.defaultFontAsset != null)
                valueText.font = TMP_Settings.defaultFontAsset;
            valueText.text = "—";

            var zone = chipObj.AddComponent<ShipAbilityStatHoverZone>();
            zone.Owner = this;
            zone.AbilityIndex = index;

            return (chipRect, valueText);
        }

        /// <summary>
        /// Sizes one STATS chip label so the current value, the green +per-buy, and the
        /// optional bullet-type line sit inside the chip. Size is <see cref="statsChipFontSize"/>
        /// on the mobile scale only. It does not grow with how wide the upgrade strip is.
        /// </summary>
        /// <param name="valueText">The chip's TMP label. Ignored when null.</param>
        void ApplyStatsChipTextStyle(TextMeshProUGUI valueText)
        {
            if (valueText == null)
                return;

            // --- Fit the chip, don't follow strip width ---
            // Auto-size was keeping the max, and F() had already scaled a 12px stat up with
            // the strip. A fixed S() size is what actually lands in the 34px chip.
            float size = Mathf.Max(8f, S(statsChipFontSize));
            RectTransform textRt = valueText.rectTransform;
            textRt.anchorMin = Vector2.zero;
            textRt.anchorMax = Vector2.one;
            textRt.offsetMin = new Vector2(S(3f), S(1f));
            textRt.offsetMax = new Vector2(-S(3f), -S(2f));
            valueText.enableAutoSizing = false;
            valueText.fontSize = size;
            valueText.enableWordWrapping = true;
            // Ellipsis only if auto-size still cannot fit. Overflow painted past the chip.
            valueText.overflowMode = TextOverflowModes.Ellipsis;
            valueText.alignment = TextAlignmentOptions.Center;
        }

        /// <summary>
        /// Floating calculation card for ability-chip rollovers.
        /// [TITAN-ORBIT] Uses <see cref="ShipStatTooltipChrome"/> (Shift cut-frame + accent) so the
        /// tip matches orbit-station / spin-card sci-fi language instead of a plain debug box.
        /// </summary>
        void BuildAbilityTipPanel()
        {
            // --- Overlay host ---
            // Stretch-match the layout canvas so tip anchoredPosition stays in strip space,
            // then park the card under that host (not the root canvas). Chrome.Build starts
            // the tip inactive; the overlay stays on so its Canvas sort is never dropped.
            EnsureAbilityTipOverlay();
            Transform tipParent = _abilityTipOverlay != null
                ? _abilityTipOverlay.transform
                : (_layoutCanvasRect != null ? (Transform)_layoutCanvasRect : transform);

            _abilityTipChrome = ShipStatTooltipChrome.Build(
                "ShipAbilityStatTooltip",
                tipParent,
                "ABILITY MATRIX",
                E(560f),
                E(160f),
                _elementScale);
            ShipStatTooltipChrome.EnableBodyScroll(
                ref _abilityTipChrome,
                _elementScale,
                TitanOrbitTouchPlay.IsActive ? "DRAG TO SCROLL" : "WHEEL TO SCROLL");
            _abilityTipFullWidth = E(560f);
            _abilityTipPanel = _abilityTipChrome.Root;
            _abilityTipRect = _abilityTipChrome.RootRect;
            _abilityTipLabel = _abilityTipChrome.BodyLabel;
            if (_abilityTipRect != null)
                _abilityTipRect.pivot = new Vector2(0.5f, 0f);
            if (_abilityTipLabel != null)
            {
                _abilityTipLabel.fontSize = F(11f);
                // The colours already separate the rows, so the card skips the shared line gap.
                _abilityTipLabel.lineSpacing = 0f;
                _abilityTipLabel.paragraphSpacing = 0f;
            }

            ElevateAbilityTipDrawOrder();
        }

        /// <summary>
        /// Creates the always-active overlay that owns the ability-tip Canvas.
        /// Called at strip build and again on hover if a later HUD destroyed the host.
        /// Stretch-fills the layout canvas so child <c>anchoredPosition</c> equals strip space.
        /// </summary>
        void EnsureAbilityTipOverlay()
        {
            if (_abilityTipOverlay != null)
                return;

            // --- Parent ---
            // Same root as the upgrade strip. Overlay is stretch-full, so a child with
            // bottom-left anchors uses the same (x, y) as if it were parented to the canvas.
            Transform parent = _layoutCanvasRect != null ? (Transform)_layoutCanvasRect : transform;
            _abilityTipOverlay = new GameObject("ShipAbilityTipOverlay");
            _abilityTipOverlay.transform.SetParent(parent, false);

            RectTransform overlayRt = _abilityTipOverlay.AddComponent<RectTransform>();
            overlayRt.anchorMin = Vector2.zero;
            overlayRt.anchorMax = Vector2.one;
            overlayRt.offsetMin = Vector2.zero;
            overlayRt.offsetMax = Vector2.zero;
            overlayRt.localScale = Vector3.one;

            // --- Overlay canvas ---
            // [UNITY] Canvas must live on this active host. Adding overrideSorting to the
            // inactive tip child is why the first N hovers painted under Rocket / Ordnance / Brakes
            // (those HUDs are sort 80). Unity only keeps the sort once the Canvas GameObject is on.
            Canvas overlayCanvas = _abilityTipOverlay.AddComponent<Canvas>();
            overlayCanvas.overrideSorting = true;
            overlayCanvas.sortingOrder = AbilityTipSortingOrder;

            // [UNITY] Nested canvases start with no extra shader channels. TMP needs TexCoord1
            // (and usually Normal / Tangent) or the body text disappears.
            overlayCanvas.additionalShaderChannels =
                AdditionalCanvasShaderChannels.TexCoord1
                | AdditionalCanvasShaderChannels.Normal
                | AdditionalCanvasShaderChannels.Tangent;

            // Intentional: no GraphicRaycaster — tip fill/frame are already non-raycast so
            // clicks still reach the chips and the world under the card.
            overlayRt.SetAsLastSibling();
        }

        /// <summary>
        /// Re-asserts overlay sort 160 and last-sibling order.
        /// Called once at build and again on hover in case a later HUD sibling stole hierarchy order.
        /// </summary>
        void ElevateAbilityTipDrawOrder()
        {
            // --- Guarantee the host exists ---
            // Build creates it; hover re-runs this if another HUD tore the overlay down.
            EnsureAbilityTipOverlay();
            if (_abilityTipOverlay == null)
                return;

            // --- Overlay canvas (beats overlay HUDs that sibling-order cannot) ---
            // [UNITY] A child Canvas with overrideSorting is a separate draw batch. Without it,
            // RocketLoadoutHUD / SpaceBrakesHUD / BulletTypeHUD (order 80) and the turret pad (120)
            // always cover this tip even after SetAsLastSibling on the main canvas.
            Canvas overlayCanvas = _abilityTipOverlay.GetComponent<Canvas>();
            if (overlayCanvas == null)
                overlayCanvas = _abilityTipOverlay.AddComponent<Canvas>();

            overlayCanvas.overrideSorting = true;
            overlayCanvas.sortingOrder = AbilityTipSortingOrder;
            overlayCanvas.additionalShaderChannels =
                AdditionalCanvasShaderChannels.TexCoord1
                | AdditionalCanvasShaderChannels.Normal
                | AdditionalCanvasShaderChannels.Tangent;

            _abilityTipOverlay.transform.SetAsLastSibling();
        }

        /// <summary>
        /// Pointer entered a quick-stat chip. Starts the dwell timer; the calculation card
        /// opens from <see cref="FlushPendingAbilityTipShow"/> only if the pointer is still
        /// here after <see cref="abilityStatHoverDelaySeconds"/>.
        /// </summary>
        public void ShowAbilityStatTooltip(int abilityIndex)
        {
            // STATS row off → chips hidden and hover tips stay dormant.
            if (!statsChipsVisible)
                return;
            if (!_uiBuilt || _abilityTipPanel == null || _abilityTipLabel == null)
                return;
            if (abilityIndex < 0 || abilityIndex > 9)
                return;
            // A drag that scrolls the open card can cross other chips. They wait.
            if (_abilityTipDragging)
                return;

            // Neighbor-chip grace: cancel a hide that was queued when the pointer left the previous chip.
            _pendingHideAbilityTip = null;

            // Already showing this chip (pointer jittered inside it) — do not make them wait again.
            if (_activeAbilityTipIndex == abilityIndex
                && _abilityTipPanel.activeSelf)
            {
                _pendingShowAbilityTip = null;
                return;
            }

            // Sliding onto a different chip must not keep the previous ability's card on screen.
            if (_activeAbilityTipIndex.HasValue && _activeAbilityTipIndex.Value != abilityIndex)
                HideAbilityTipImmediate();

            _pendingShowAbilityTip = abilityIndex;
            _abilityTipShowAtUnscaled = Time.unscaledTime + Mathf.Max(0f, abilityStatHoverDelaySeconds);
        }

        /// <summary>
        /// Opens the calculation card for one ability. Called after the hover dwell, not from
        /// the pointer-enter event itself.
        /// </summary>
        /// <param name="abilityIndex">0–9, matching the bottom ability buttons and the STATS chips.</param>
        void PresentAbilityStatTooltip(int abilityIndex)
        {
            // STATS row off → chips hidden and hover tips stay dormant.
            if (!statsChipsVisible)
                return;
            if (!_uiBuilt || _abilityTipPanel == null || _abilityTipLabel == null)
                return;
            if (abilityIndex < 0 || abilityIndex > 9)
                return;

            _pendingHideAbilityTip = null;
            _activeAbilityTipIndex = abilityIndex;
            // [TITAN-ORBIT] Recolor chrome accent to the hovered ability's ODEMC category tone.
            ShipStatTooltipChrome.ApplyAccent(
                in _abilityTipChrome,
                ShipStatTooltipChrome.AccentForAbilityIndex(abilityIndex));
            _abilityTipChrome.CaptionLabel.text = ShipPowerBarStatCopy.GetTitleLine(abilityIndex);
            _abilityTipScroll = 0f;

            // --- Show, then fill, then re-assert draw order ---
            // [UNITY] Activate the tip child first: TMP only re-measures a label after a width
            // change while it is active. The overlay Canvas is already on (sort 160); we still
            // call Elevate so a late-spawned HUD cannot steal last-sibling order.
            if (!_abilityTipPanel.activeSelf)
                _abilityTipPanel.SetActive(true);
            // Build once on enter — not every Update (LIVE vitals removed; body is static until upgrade).
            RefreshAbilityTipContent();
            ElevateAbilityTipDrawOrder();
        }

        /// <summary>
        /// Hash of ship chassis identity + the ten ability levels + hull ComponentSize + cargo.
        /// Used to dirty-check chip/tip rebuilds without allocating.
        /// </summary>
        /// <param name="ship">Local ship vitals (level / team / branch / family / cargo).</param>
        /// <param name="attrs">Ghost attribute upgrade levels.</param>
        /// <param name="componentSize">
        /// Hull mass used for mass tax. Included so MS/TS chips repaint when
        /// <see cref="ShipMotorConfig.HullMassReference"/> arrives after the first chassis paint.
        /// </param>
        /// <param name="megaCatalogKey">
        /// 0 for a regular hull; MEGA catalog index + 1 so chips rebuild when the MEGA row changes.
        /// </param>
        /// <returns>Stable fingerprint for the current loadout matrix.</returns>
        static int ComputeStatsSnapshotKey(
            in ShipState ship,
            in ShipAttributeUpgradeState attrs,
            float componentSize,
            int megaCatalogKey,
            int equipmentHash)
        {
            // [STANDARD] Unchecked hash combine — collisions are rare; worst case is one extra rebuild.
            unchecked
            {
                int h = 17;
                h = h * 31 + ship.ShipLevel;
                h = h * 31 + (int)ship.Team;
                h = h * 31 + ship.BranchIndex;
                h = h * 31 + ship.ShipFamilyConfigIndex;
                h = h * 31 + attrs.FirePower;
                h = h * 31 + attrs.BulletSpeed;
                h = h * 31 + attrs.MaxHealth;
                h = h * 31 + attrs.HealthRegen;
                h = h * 31 + attrs.EnergyCapacity;
                h = h * 31 + attrs.EnergyRegen;
                h = h * 31 + attrs.MovementSpeed;
                h = h * 31 + attrs.RotationSpeed;
                h = h * 31 + attrs.GemCapacity;
                h = h * 31 + attrs.PeopleCapacity;
                // Centi-units — ignores sub-0.01 noise, still catches MinMass → real hull size.
                h = h * 31 + Mathf.RoundToInt(componentSize * 100f);
                // People still in the identity key (rare). Gems are throttled in
                // TryRefreshAbilityChipSnapshot — grind pulses used to rebuild all 10 TMP
                // chips every 0.25s (Profiler ~9.6 ms hitch).
                h = h * 31 + ship.CurrentPeople;
                h = h * 31 + BulletBankHudCopy.SnapshotKey();
                // MEGA catalog row — buying / swapping a MEGA must rebuild chips even when
                // ship level and family stay at 7. 0 = regular hull.
                h = h * 31 + megaCatalogKey;
                // Orbit Menu gear — buying a cockpit must rebuild chips even when level/attrs stay put.
                h = h * 31 + equipmentHash;
                return h;
            }
        }

        /// <summary>
        /// Identity that can be hashed without chassis strings or equipment buffer walks.
        /// Used to skip <see cref="TryResolveChipLiveContext"/> on unchanged frames.
        /// </summary>
        static int ComputeCheapChipIdentityKey(
            in ShipState ship,
            in ShipAttributeUpgradeState attrs,
            float componentSize,
            int gemBucket,
            int bankKey,
            int megaCatalogKey,
            int territoryHundredths)
        {
            unchecked
            {
                int h = 17;
                h = h * 31 + ship.ShipLevel;
                h = h * 31 + (int)ship.Team;
                h = h * 31 + ship.BranchIndex;
                h = h * 31 + ship.ShipFamilyConfigIndex;
                h = h * 31 + attrs.FirePower;
                h = h * 31 + attrs.BulletSpeed;
                h = h * 31 + attrs.MaxHealth;
                h = h * 31 + attrs.HealthRegen;
                h = h * 31 + attrs.EnergyCapacity;
                h = h * 31 + attrs.EnergyRegen;
                h = h * 31 + attrs.MovementSpeed;
                h = h * 31 + attrs.RotationSpeed;
                h = h * 31 + attrs.GemCapacity;
                h = h * 31 + attrs.PeopleCapacity;
                h = h * 31 + Mathf.RoundToInt(componentSize * 100f);
                h = h * 31 + ship.CurrentPeople;
                h = h * 31 + gemBucket;
                h = h * 31 + bankKey;
                h = h * 31 + megaCatalogKey;
                h = h * 31 + territoryHundredths;
                return h;
            }
        }

        /// <summary>
        /// Pointer left a chip. Cancels a dwell that has not opened yet, and queues a hide
        /// when this chip's card is the one on screen (a same-frame enter on a neighbor clears it).
        /// </summary>
        public void HideAbilityStatTooltip(int abilityIndex)
        {
            if (_pendingShowAbilityTip == abilityIndex)
                _pendingShowAbilityTip = null;

            if (_activeAbilityTipIndex != abilityIndex || _abilityTipDragging)
                return;
            _pendingHideAbilityTip = abilityIndex;
        }

        /// <summary>
        /// Mouse wheel over a chip. Scrolls that chip's card when it is open and too tall to fit.
        /// The pointer stays on the chip, because leaving it closes the card.
        /// </summary>
        /// <param name="abilityIndex">Chip under the pointer.</param>
        /// <param name="wheelTicks">Wheel notches. Positive is up, toward the top of the card.</param>
        public void ScrollAbilityStatTooltip(int abilityIndex, float wheelTicks)
        {
            if (_activeAbilityTipIndex != abilityIndex)
                return;
            // About three lines per notch.
            SetAbilityTipScroll(_abilityTipScroll - wheelTicks * F(11f) * 4f);
        }

        /// <summary>
        /// A press on a chip is moving. Touch has no wheel, so this drag scrolls the card.
        /// </summary>
        /// <returns>True when that chip's card is open. False leaves the drag unused.</returns>
        public bool TryBeginAbilityTipDrag(int abilityIndex)
        {
            if (_activeAbilityTipIndex != abilityIndex)
                return false;
            _abilityTipDragging = true;
            // A fast flick can leave the chip in the same event pass that starts the drag.
            _pendingHideAbilityTip = null;
            return true;
        }

        /// <summary>Moves the card's text with the finger.</summary>
        /// <param name="screenDeltaY">Pointer movement in screen pixels. Positive is up.</param>
        public void DragAbilityTip(float screenDeltaY)
        {
            if (!_abilityTipDragging || _layoutCanvasRect == null)
                return;
            float pixelsPerUnit = Mathf.Max(0.0001f, _layoutCanvasRect.lossyScale.y);
            SetAbilityTipScroll(_abilityTipScroll + screenDeltaY / pixelsPerUnit);
        }

        /// <summary>The drag ended. Closes the card unless the pointer is still on its chip.</summary>
        public void EndAbilityTipDrag(int abilityIndex, bool pointerOnChip)
        {
            _abilityTipDragging = false;
            if (!pointerOnChip)
                HideAbilityStatTooltip(abilityIndex);
        }

        void SetAbilityTipScroll(float offset)
        {
            _abilityTipScroll = ShipStatTooltipChrome.SetBodyScroll(
                in _abilityTipChrome, _abilityTipContentHeight, offset);
        }

        /// <summary>
        /// Opens a STATS card whose dwell timer has finished. Runs from Update, not from the
        /// pointer event, so a one-second rest is a real wait and not "the next frame".
        /// </summary>
        void FlushPendingAbilityTipShow()
        {
            if (!_pendingShowAbilityTip.HasValue)
                return;
            if (Time.unscaledTime < _abilityTipShowAtUnscaled)
                return;

            int index = _pendingShowAbilityTip.Value;
            _pendingShowAbilityTip = null;
            PresentAbilityStatTooltip(index);
        }

        void FlushPendingAbilityTipHide()
        {
            if (!_pendingHideAbilityTip.HasValue)
                return;
            int pending = _pendingHideAbilityTip.Value;
            _pendingHideAbilityTip = null;
            if (_activeAbilityTipIndex != pending)
                return;
            HideAbilityTipImmediate();
        }

        /// <summary>Closes the calculation card immediately and forgets which chip owned it.</summary>
        void HideAbilityTipImmediate()
        {
            _activeAbilityTipIndex = null;
            _abilityTipDragging = false;
            if (_abilityTipPanel != null && _abilityTipPanel.activeSelf)
                _abilityTipPanel.SetActive(false);
        }

        /// <summary>
        /// Rebuilds the open ability tip from a static capacity snapshot.
        /// Call on pointer-enter or when <see cref="_statsSnapshotKey"/> changes — not every Update.
        /// </summary>
        void RefreshAbilityTipContent()
        {
            if (_abilityTipLabel == null || !_activeAbilityTipIndex.HasValue)
                return;

            int index = _activeAbilityTipIndex.Value;
            string body = TryResolveChipLiveContext(out var parts, out var live, out var attrs)
                ? ShipAbilityStatBreakdown.BuildForAbilityIndex(index, in parts, in live, in attrs)
                : "<color=#5B7A94>// AWAITING SHIP LINK...</color>";
            if (body != _lastAbilityTipBody)
            {
                _lastAbilityTipBody = body;
                _abilityTipLabel.text = body;
            }

            LayoutAbilityTipPanel(index);
        }

        /// <summary>
        /// Sizes and places the ability calculation card above the hovered chip. X stays on-screen
        /// and clear of the bottom-right minimap (wide tips near slot 0 or 9 used to spill off the
        /// left edge or cover the map). Height follows the text up to
        /// <see cref="abilityTipMaxScreenHeight"/>, and longer text scrolls.
        /// </summary>
        /// <param name="abilityIndex">0–9 chip/button index.</param>
        void LayoutAbilityTipPanel(int abilityIndex)
        {
            if (_abilityTipRect == null || _chipRects[abilityIndex] == null || _stripRootRect == null)
                return;

            // --- Preferred spot: above the chip, horizontally centered on that slot ---
            // Tip is parented to the stretch-full overlay, which matches the layout canvas rect.
            // Same bottom-left anchors as the strip, so anchoredPosition is strip.anchoredPosition + chip local X.
            RectTransform chip = _chipRects[abilityIndex];
            _abilityTipRect.anchorMin = _stripRootRect.anchorMin;
            _abilityTipRect.anchorMax = _stripRootRect.anchorMax;
            _abilityTipRect.pivot = new Vector2(0.5f, 0f);

            float stripX = _stripRootRect.anchoredPosition.x;
            float stripY = _stripRootRect.anchoredPosition.y;
            float preferredX = stripX + chip.anchoredPosition.x + chip.sizeDelta.x * 0.5f;
            float tipBottom = stripY + chip.anchoredPosition.y + chip.sizeDelta.y + E(8f);

            float tipW = _abilityTipFullWidth;
            float maxTipH = float.MaxValue;
            float margin = E(8f);

            // --- Horizontal clamp (canvas left ↔ minimap left) ---
            // [TITAN-ORBIT] Same bounds the upgrade strip uses when measuring availableWidth.
            if (TryResolveLayoutCanvas())
            {
                Rect canvasRect = _layoutCanvasRect.rect;
                float canvasXMin = canvasRect.xMin;
                float halfW = tipW * 0.5f;

                // Tip left edge in canvas-local = canvasXMin + (centerX - halfW).
                // Keep at least `margin` inside the canvas left.
                float minCenterX = halfW + margin;

                // Tip right edge must stay left of the minimap (or canvas right if no minimap).
                EnsureMinimapRectCached();
                float maxCenterX;
                if (TryGetMinimapLeftLocalX(_layoutCanvasRect, _cachedMinimapRect, out float minimapLeftLocalX))
                {
                    // canvasXMin + centerX + halfW <= minimapLeft - gap
                    maxCenterX = minimapLeftLocalX - S(minimapHorizontalGap) - canvasXMin - halfW;
                }
                else
                {
                    maxCenterX = canvasRect.width - margin - halfW;
                }

                // If the tip is wider than the safe band, shrink width so clamp can succeed.
                float safeSpan = maxCenterX - minCenterX;
                if (safeSpan < 0f)
                {
                    float maxTipW = tipW + safeSpan * 2f;
                    maxTipW = Mathf.Max(E(220f), maxTipW);
                    tipW = maxTipW;
                    halfW = tipW * 0.5f;
                    minCenterX = halfW + margin;
                    if (TryGetMinimapLeftLocalX(_layoutCanvasRect, _cachedMinimapRect, out minimapLeftLocalX))
                        maxCenterX = minimapLeftLocalX - S(minimapHorizontalGap) - canvasXMin - halfW;
                    else
                        maxCenterX = canvasRect.width - margin - halfW;
                }

                preferredX = Mathf.Clamp(preferredX, minCenterX, Mathf.Max(minCenterX, maxCenterX));

                // --- Vertical limit (space above the chip, and the screen share) ---
                maxTipH = Mathf.Max(
                    E(120f),
                    Mathf.Min(
                        canvasRect.height - margin - tipBottom,
                        canvasRect.height * abilityTipMaxScreenHeight));
            }

            // --- Height from the text at the final width ---
            // Width first: a narrower card wraps more lines.
            _abilityTipRect.sizeDelta = new Vector2(tipW, _abilityTipRect.sizeDelta.y);
            _abilityTipLabel.ForceMeshUpdate(true);
            _abilityTipContentHeight = _abilityTipLabel.preferredHeight;
            // [TITAN-ORBIT] ExtraHeightPadding covers caption bar + frame insets from chrome.
            float tipH = Mathf.Min(maxTipH, _abilityTipContentHeight + _abilityTipChrome.ExtraHeightPadding);
            _abilityTipRect.sizeDelta = new Vector2(tipW, tipH);
            _abilityTipRect.anchoredPosition = new Vector2(preferredX, tipBottom);

            // Re-clamps too, so a card that got shorter cannot stay scrolled past its end.
            SetAbilityTipScroll(_abilityTipScroll);
        }

        /// <summary>
        /// Builds a static chip/tip snapshot from the current ship + ability levels.
        /// Re-applies level growth + attribute multipliers locally so an upgrade never sticks to the
        /// previous speedometer frame. Parts / ram / OD extras may still come from the speedometer
        /// when its part cache is ready (expensive prefab Instantiates).
        /// </summary>
        /// <returns>
        /// True when a ship snapshot exists. Callers must also check <see cref="IsChipLiveContextReady"/>
        /// before latching chip text — chassis catalogs can lag the first Update after spawn.
        /// </returns>
        bool TryResolveChipLiveContext(
            out ShipSpeedometerStatTooltips.PartCache parts,
            out ShipSpeedometerStatTooltips.LiveContext live,
            out ShipAttributeUpgradeState attrs)
        {
            parts = default;
            live = default;
            attrs = default;
            if (!TryGetUpgradeHudSnapshot(out ShipState ship, out attrs))
                return false;

            if (!_triedSpeedometerLookup)
            {
                _triedSpeedometerLookup = true;
                _cachedSpeedometer = UnityEngine.Object.FindFirstObjectByType<ShipSpeedometerHUD>();
            }

            // --- Hull mass for mass tax ---
            // [TITAN-ORBIT] ComponentSize = ShipMotorConfig.HullMassReference. Never fall back to
            // MinMass and latch — that paints nearly untaxed MS/TS until the player toggles [STATS].
            // Leave ComponentSize/Cruise at 0 until motor or speedometer mobility is ready.
            bool hasComponentSize = TryGetLocalHullComponentSize(out float componentSize);
            float moveStepPreview = 0f;
            ShipWeaponConfig weapon = default;
            float ramRating = 0f;
            float ramAst = 0f;
            float ramSelf = 0f;
            float barMax = 0f;
            float odCap = 1f;

            // Mobility shared does not require part-cache Instantiates (unlike tip grids).
            ShipSpeedometerStatTooltips.LiveContext mobilityShared = default;
            bool gotMobilityShared = _cachedSpeedometer != null
                && _cachedSpeedometer.TryGetMobilitySharedState(out mobilityShared);

            if (!hasComponentSize
                && gotMobilityShared
                && mobilityShared.ComponentSize > ShipMassLogic.MinMass + 0.0001f)
            {
                // [TITAN-ORBIT] Reject MinMass-only speedometer placeholders (HullMassReference lag) —
                // that painted nearly untaxed MS until [STATS] was toggled. Real hulls may equal
                // MinMass; those are accepted via TryGetLocalHullComponentSize above.
                componentSize = mobilityShared.ComponentSize;
                hasComponentSize = true;
            }

            if (gotMobilityShared)
            {
                // Move-step / ram / OD extras — independent of whether hull size came from motor.
                if (mobilityShared.MoveStepPreview > 0.0001f)
                    moveStepPreview = mobilityShared.MoveStepPreview;
                weapon = mobilityShared.Weapon;
                ramRating = mobilityShared.RamRating;
                ramAst = mobilityShared.RamAsteroidDamage;
                ramSelf = mobilityShared.RamSelfDamage;
                barMax = mobilityShared.BarMaxSpeed;
                odCap = mobilityShared.OverdriveCapacityMult;
            }

            // Tip part grids still need the stricter parts.Valid shared state when available.
            if (_cachedSpeedometer != null)
                _cachedSpeedometer.TryGetTooltipSharedState(out parts, out _);

            // --- Fresh chassis pipeline (same Extra Level path as ShipSpeedometerHUD) ---
            // [TITAN-ORBIT] Prefer AggregateAndEvaluate when part Ids/Stats are available.
            live = new ShipSpeedometerStatTooltips.LiveContext
            {
                Ship = ship,
                Weapon = weapon,
                MoveStepPreview = moveStepPreview,
                RamRating = ramRating,
                RamAsteroidDamage = ramAst,
                RamSelfDamage = ramSelf,
                BarMaxSpeed = barMax,
                OverdriveCapacityMult = odCap,
                ComponentSize = hasComponentSize ? componentSize : 0f,
                FirePowerAbilityLevel = attrs.FirePower,
                Motor = new ShipMotorConfig { SkipMassTax = IsLocalShipMega() ? (byte)1 : (byte)0 },
            };
            BulletBankHudCopy.ApplyLoadout(ref live);

            bool mega = IsLocalShipMega();
            ushort megaIndex = 0;
            if (mega)
                TryGetLocalMegaCatalogIndex(out megaIndex);
            else if (gotMobilityShared && mobilityShared.IsMega)
            {
                // Speedometer already latched MEGA this frame (entity lookup can miss during backlog).
                mega = true;
                megaIndex = mobilityShared.MegaCatalogIndex;
            }

            live.IsMega = mega;
            if (mega && TrySumLocalMegaWithGear(
                    megaIndex, ship.ShipLevel, ship.ShipFamilyConfigIndex,
                    out ShipComponentAbilityStats megaStats, out float megaDps,
                    out float megaGearFirePowerMul))
            {
                // --- MEGA: frozen catalog + PerExtra-only LOADOUT gear ---
                // [TITAN-ORBIT] Team+level+branch would resolve a regular L7 family chassis
                // (same slot index as the MEGA planet slot) and Extra-Level the hull. Titans
                // stay static on unique-parts; moon-store extras add PerExtra × tier only.
                live.MegaCatalogIndex = megaIndex;
                live.EffectiveStats = megaStats;
                live.AllGunDps = megaDps;
                live.MegaGearFirePowerMul = megaGearFirePowerMul;
                live.ChassisMaxSpeed = megaStats.moveSpeed;
                live.ChassisAccel = megaStats.accelerationCap > 0.1f
                    ? megaStats.accelerationCap
                    : megaStats.moveSpeed;
                // Catalog turnSpeed is already degrees per second.
                live.ChassisTurnDeg = Mathf.Max(0f, megaStats.turnSpeed);
                live.MoveStepPreview = 0f;
                if (hasComponentSize)
                {
                    ShipMobilityResolution.TaxedMotorStats taxed = ShipMobilityResolution.ResolveLiveMotorStats(
                        live.ChassisMaxSpeed,
                        live.ChassisAccel,
                        live.ChassisTurnDeg,
                        ship.CurrentGems,
                        ship.CurrentPeople,
                        componentSize,
                        skipMassTax: true);
                    live.TotalMass = taxed.TotalMass;
                    live.CruiseMaxSpeed = taxed.MaxSpeed;
                    live.BaseCruiseSpeed = taxed.MaxSpeed;
                    live.TaxedAccel = taxed.EngineThrust;
                    live.TaxedTurnDeg = taxed.RotationSpeed;
                    live.LiveMaxSpeed = taxed.MaxSpeed;
                }

                if (ramAst <= 0.0001f && megaStats.rammingPower > 0.01f)
                    live.RamRating = megaStats.rammingPower;

                // Selected weapon's muzzle, then the bullet-type multiplier.
                // Titans and a purchased regular-ship bank both land here.
                ShipAbilityStatBreakdown.ApplySelectedWeaponBulletSpeed(ref live, attrs.BulletSpeed);
                BulletBankHudCopy.ApplyLiveCombatMuls(ref live);
                return true;
            }

            if (ShipStatApplyLogic.TryResolveChassisId(
                    ship.Team,
                    ship.ShipLevel,
                    ship.BranchIndex,
                    out string chassisId,
                    allowFallback: true,
                    ship.ShipFamilyConfigIndex))
            {
                ShipAbilityLevelCounts abilityCounts =
                    ShipAttributeUpgradeLogic.ToAbilityLevelCounts(in attrs);
                ShipComponentAbilityStats effective;

                if (parts.Valid && parts.Ids != null && parts.Ids.Count > 0)
                {
                    ShipFamilyDefinition family = null;
                    ShipStatApplyLogic.TryResolveFamilyForChassisId(chassisId, out family);
                    effective = ShipStatApplyLogic.EvaluatePartsWithGearFleet(
                        parts.Ids,
                        parts.Stats,
                        ship.ShipLevel,
                        in abilityCounts,
                        parts.StoreExtraStartIndex,
                        family,
                        parts.ComponentFleetFamilyIndex);

                    ApplyLocalCardStatModifiers(chassisId, ref effective);

                    // --- All-gun DPS for the Fire Power chip ---
                    // Store weapons sit after StoreExtraStartIndex. They never fire; the
                    // chassis guns share their fire power. Each row carries its own fleet
                    // roll, so the family multiplier is already inside these numbers.
                    // ApplyLiveCombatMuls scales them for the selected bullet type.
                    List<ShipFamilySpecialBonuses> partFleets = ShipStatApplyLogic.ResolvePartFleets(
                        parts.Stats.Count, family, parts.ComponentFleetFamilyIndex);
                    live.AllGunDps = ShipWeaponDpsMath.SumAllGunDps(
                        parts.Ids, parts.Stats, ship.ShipLevel, in abilityCounts,
                        parts.StoreExtraStartIndex, partFleets);
                    live.AllGunDpsNextStep = ShipWeaponDpsMath.SumAllGunDpsAtNextFirePower(
                        parts.Ids, parts.Stats, ship.ShipLevel, in abilityCounts,
                        parts.StoreExtraStartIndex, partFleets);
                }
                else if (ShipStatApplyLogic.TryGetBaseStatsForChassis(
                             chassisId, ship.ShipLevel, out ShipComponentAbilityStats levelOneSummed))
                {
                    // Fallback when part cache is not ready yet.
                    effective = ShipComponentStoreData.GetEffectiveStatsAtShipLevel(
                        levelOneSummed, ship.ShipLevel);
                    // [LEGACY] No-ops — kept so this path matches older call sites.
                    ShipAttributeUpgradeLogic.ApplyMultipliers(ref effective, in attrs);
                    ShipAttributeUpgradeLogic.ResolveMoveSpeedAbilitySteps(
                        levelOneSummed, out float moveStep, out float accelStep, out float odDrainStep);
                    ShipAttributeUpgradeLogic.ApplyMoveSpeedAbilitySteps(
                        ref effective, attrs, moveStep, accelStep, odDrainStep);
                    ApplyLocalCardStatModifiers(chassisId, ref effective);
                }
                else
                {
                    effective = default;
                }

                live.EffectiveStats = effective;
                live.ChassisMaxSpeed = effective.moveSpeed;
                live.ChassisAccel = effective.accelerationCap > 0.1f
                    ? effective.accelerationCap
                    : effective.moveSpeed;
                // [TITAN-ORBIT] turnSpeed is already degrees per second — same number the motor yaws at.
                live.ChassisTurnDeg = Mathf.Max(0f, effective.turnSpeed);

                // Mass tax only when ComponentSize is known — otherwise leave CruiseMaxSpeed at 0
                // so IsChipLiveContextReady keeps retrying (MS would look like chassis / no drag).
                // Stock cruise is the motor's pre-Move-Speed max, taxed the same way. Buying Move
                // Speed does not change that baseline, so a stale speedometer motor is still right.
                float stockUntaxed = live.ChassisMaxSpeed;
                if (gotMobilityShared && mobilityShared.Motor.BaseMaxSpeed > 0.01f)
                    stockUntaxed = mobilityShared.Motor.BaseMaxSpeed;
                if (hasComponentSize)
                {
                    ShipMobilityResolution.TaxedMotorStats taxed = ShipMobilityResolution.ResolveLiveMotorStats(
                        live.ChassisMaxSpeed,
                        live.ChassisAccel,
                        live.ChassisTurnDeg,
                        ship.CurrentGems,
                        ship.CurrentPeople,
                        componentSize,
                        skipMassTax: IsLocalShipMega());
                    live.TotalMass = taxed.TotalMass;
                    live.CruiseMaxSpeed = taxed.MaxSpeed;
                    live.TaxedAccel = taxed.EngineThrust;
                    live.TaxedTurnDeg = taxed.RotationSpeed;
                    live.LiveMaxSpeed = taxed.MaxSpeed;
                    if (Mathf.Abs(stockUntaxed - live.ChassisMaxSpeed) <= 0.01f)
                    {
                        live.BaseCruiseSpeed = taxed.MaxSpeed;
                    }
                    else
                    {
                        ShipMobilityResolution.TaxedMotorStats taxedStock =
                            ShipMobilityResolution.ResolveLiveMotorStats(
                                stockUntaxed,
                                live.ChassisAccel,
                                live.ChassisTurnDeg,
                                ship.CurrentGems,
                                ship.CurrentPeople,
                                componentSize,
                                skipMassTax: IsLocalShipMega());
                        live.BaseCruiseSpeed = taxedStock.MaxSpeed;
                    }
                }

                // If speedometer has not filled max-ram yet, estimate at full cruise here.
                if (ramAst <= 0.0001f && effective.rammingPower > 0.01f)
                {
                    // Rating/mass/speed product matches tip language; exact server formula lives in
                    // ShipComponentRammingSuggestions — speedometer fills this when its snapshot runs.
                    live.RamRating = effective.rammingPower;
                }

                if (moveStepPreview <= 0.0001f)
                    live.MoveStepPreview = Mathf.Max(0f, effective.moveSpeedPerExtraLevel);
            }

            if (live.MoveStepPreview <= 0.0001f)
                live.MoveStepPreview = Mathf.Max(0f, live.EffectiveStats.moveSpeedPerExtraLevel);

            ApplyLocalTerritoryToCruise(ref live);

            // [TITAN-ORBIT] SnapshotKey already includes the B-key bank so chips rebuild.
            // Swap in the selected weapon's bullet speed first, then the same
            // fire-time muls combat uses, or speed stays on the previous weapon.
            ShipAbilityStatBreakdown.ApplySelectedWeaponBulletSpeed(ref live, attrs.BulletSpeed);
            BulletBankHudCopy.ApplyLiveCombatMuls(ref live);
            return true;
        }

        /// <summary>
        /// Same card flats the motor bakes into MaxSpeed. Without this the Move Speed chip
        /// stays at the pre-card cruise while the ship flies the card-boosted cap.
        /// </summary>
        static void ApplyLocalCardStatModifiers(string chassisId, ref ShipComponentAbilityStats effective)
        {
            if (string.IsNullOrEmpty(chassisId))
                return;

            var world = EcsGameBridge.GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return;

            var em = world.EntityManager;
            if (!LocalShipEntitySeed.TryGetSeededShip(em, out Entity ship)
                || ship == Entity.Null
                || !em.Exists(ship))
                return;

            ShipStatApplyLogic.ApplyEquippedCardStatModifiers(em, ship, chassisId, ref effective);
        }

        /// <summary>
        /// Multiplies chip cruise / accel by the motor's friendly-territory latch.
        /// The chip used to stay at chassis cruise (6.5) while flight in home space was ~9.
        /// </summary>
        static void ApplyLocalTerritoryToCruise(ref ShipSpeedometerStatTooltips.LiveContext live)
        {
            if (live.CruiseMaxSpeed <= 0.01f)
                return;

            float territory = ReadLocalTerritoryMult();
            live.TerritoryMult = territory;
            if (territory <= 1.001f)
                return;

            live.CruiseMaxSpeed *= territory;
            if (live.BaseCruiseSpeed > 0.01f)
                live.BaseCruiseSpeed *= territory;
            live.TaxedAccel *= territory;
            live.LiveMaxSpeed = live.CruiseMaxSpeed;
        }

        /// <summary>Territory multiplier the predicted motor is holding (1 outside friendly space).</summary>
        static float ReadLocalTerritoryMult()
        {
            var world = EcsGameBridge.GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return Mathf.Max(1f, PlanetConnectionGraphCache.LocalOwnerTerritoryMult);

            var em = world.EntityManager;
            if (!LocalShipEntitySeed.TryGetSeededShip(em, out Entity ship)
                || ship == Entity.Null
                || !em.Exists(ship)
                || !em.HasComponent<ShipTerritoryBoostLatch>(ship))
                return Mathf.Max(1f, PlanetConnectionGraphCache.LocalOwnerTerritoryMult);

            float latched = em.GetComponentData<ShipTerritoryBoostLatch>(ship).LatchedMult;
            return latched > 0.01f
                ? Mathf.Max(1f, latched)
                : 1f;
        }

        /// <summary>
        /// Reads <see cref="ShipMotorConfig.HullMassReference"/> from the seeded local ship.
        /// Uses Instantiates-hook seed only — no ship archetype gather (Join Team Crash!!! safe).
        /// </summary>
        /// <param name="componentSize">Hull mass for mass tax when known.</param>
        /// <returns>True when the motor has a positive HullMassReference.</returns>
        /// <summary>
        /// Hash of the local ship's moon-store gear + cards. Used so buying a component
        /// rebuilds STATS chips even when ship level and ability purchases did not change.
        /// One local ship only — not a fleet walk.
        /// </summary>
        static int ResolveLocalEquipmentHash()
        {
            var world = EcsGameBridge.GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return 0;

            var em = world.EntityManager;
            if (!LocalShipEntitySeed.TryGetSeededShip(em, out Entity ship)
                || ship == Entity.Null
                || !em.Exists(ship))
                return 0;

            return ShipStatApplyLogic.ComputeEquippedLoadoutFingerprint(em, ship);
        }

        /// <summary>
        /// Catalog Titan totals plus moon-store ship components, each at the level it was bought at.
        /// Uses the seeded local-ship lookup — no extra archetype gather.
        /// </summary>
        /// <param name="megaIndex">Catalog row for the current Titan.</param>
        /// <param name="shipLevel">Ghosted ship level (7 on a live Titan).</param>
        /// <param name="familyConfigIndex">Planet family slot stamped on the Titan at purchase.</param>
        /// <param name="megaStats">Hull + gear totals when this returns true.</param>
        /// <param name="megaDps">Every barrel's DPS with its share of the bought weapons.</param>
        /// <param name="gearFirePowerMul">What the bought weapons multiply each barrel by. 1 with none.</param>
        static bool TrySumLocalMegaWithGear(
            ushort megaIndex,
            int shipLevel,
            int familyConfigIndex,
            out ShipComponentAbilityStats megaStats,
            out float megaDps,
            out float gearFirePowerMul)
        {
            megaStats = default;
            megaDps = 0f;
            gearFirePowerMul = 1f;
            var extraIds = new List<string>(4);
            var gearFamilies = new List<int>(4);
            var gearLevels = new List<int>(4);
            CollectLocalStoreComponents(extraIds, gearFamilies, gearLevels);
            if (!MegaShipStatsCalculator.TrySumForCatalogIndex(
                    megaIndex, shipLevel, out megaStats))
                return false;

            // Titan roll on the catalog hull only. Each purchased part adds its own.
            megaStats = MegaShipStatsCalculator.ApplyFleetBonuses(megaStats, familyConfigIndex);
            // Taken before the gear joins the total: this is what the barrels do bare.
            gearFirePowerMul = ShipWeaponDpsMath.GearShareMultiplier(
                megaStats.firePower,
                MegaShipStatsCalculator.SumGearFirePower(extraIds, gearLevels, gearFamilies));
            MegaShipStatsCalculator.AddEquippedStoreComponents(
                ref megaStats, extraIds, gearLevels, gearFamilies);

            // Catalog barrels, each with its share of the bought weapons. The selected
            // bullet type's modifiers scale this after the snapshot fills.
            // Fire power and fire rate rolls scale the chip the same way shots do.
            var megaCat = MegaShipCatalog.Load();
            if (megaCat != null)
                megaDps = megaCat.GetPowerBreakdown(megaIndex).GetDisplayDps();
            ShipFamilySpecialBonuses fleet = MegaShipStatsCalculator.ResolveFleetBonuses(familyConfigIndex);
            float firePowerMul = fleet.firePowerMul > 0.0001f ? fleet.firePowerMul : 1f;
            float fireRateMul = fleet.fireRateMul > 0.0001f ? fleet.fireRateMul : 1f;
            megaDps *= firePowerMul * fireRateMul * gearFirePowerMul;
            return true;
        }

        /// <summary>
        /// Equipped moon-store ship-component ids on the local owner. Empty when the
        /// seed is missing (Join Team Instantiates) — chips then show catalog-only.
        /// </summary>
        static void CollectLocalStoreComponents(
            List<string> extraIds, List<int> gearFamilies, List<int> gearLevels)
        {
            extraIds.Clear();
            gearFamilies.Clear();
            gearLevels.Clear();
            var world = EcsGameBridge.GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return;

            var em = world.EntityManager;
            if (!LocalShipEntitySeed.TryGetSeededShip(em, out Entity ship)
                || ship == Entity.Null
                || !em.Exists(ship))
                return;

            ShipComponentStoreVisualScaleLogic.CollectExtraComponents(
                em, ship, out List<string> ids, out List<int> families, out List<int> levels);
            if (ids != null)
                extraIds.AddRange(ids);
            if (families != null)
                gearFamilies.AddRange(families);
            if (levels != null)
                gearLevels.AddRange(levels);
        }

        static List<string> CollectLocalStoreComponentIds()
        {
            var ids = new List<string>(4);
            CollectLocalStoreComponents(ids, new List<int>(4), new List<int>(4));
            return ids;
        }

        static bool TryGetLocalHullComponentSize(out float componentSize)
        {
            componentSize = 0f;

            // --- Seeded entity only (no CalculateEntityCount / WithEntityAccess) ---
            var world = EcsGameBridge.GetLocalPlayerShipWorld();
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            if (!LocalShipEntitySeed.TryGetSeededShip(em, out Entity ship)
                || ship == Entity.Null
                || !em.Exists(ship)
                || !em.HasComponent<ShipMotorConfig>(ship))
                return false;

            float hull = em.GetComponentData<ShipMotorConfig>(ship).HullMassReference;
            if (hull <= 0f)
                return false;

            componentSize = hull;
            return true;
        }

        /// <summary>
        /// Chip glance text: <b>current</b> and green <c>+per-buy</c> only (no FP/MS title).
        /// Ability name lives on the bottom button; full math is on hover.
        /// </summary>
        static string FormatChipText(
            int index,
            float value,
            float nextStep,
            int abilityLv,
            string unit,
            in ShipSpeedometerStatTooltips.LiveContext live)
        {
            _ = abilityLv;
            var sb = new System.Text.StringBuilder(64);
            AppendCurrentAndPerBuy(sb, value, nextStep, unit, sizePercent: 100);
            // Fire Power chip is DPS (/s). Bullet type sits under the number.
            if (index == 0 || index == 1)
            {
                string typeLine = BulletBankHudCopy.FormatChipTypeLine(in live);
                if (!string.IsNullOrEmpty(typeLine))
                    sb.Append('\n').Append("<size=85%><color=#FFAA66>").Append(typeLine).Append("</color></size>");
            }

            return sb.ToString();
        }

        /// <summary>
        /// Appends <c>12.5 DPS/s  +1.25</c> — the two glance stats on each top chip (not the bottom button).
        /// </summary>
        /// <param name="sb">TMP rich-text builder.</param>
        /// <param name="value">Current effective value.</param>
        /// <param name="nextStep">Gain from the next gem purchase (0 hides the +).</param>
        /// <param name="unit">Optional unit suffix on the current value (e.g. <c>/s</c>, <c>°/s</c>).</param>
        /// <param name="sizePercent">TMP size tag for the whole stats line (100 = default).</param>
        static void AppendCurrentAndPerBuy(
            System.Text.StringBuilder sb,
            float value,
            float nextStep,
            string unit,
            int sizePercent)
        {
            string val = value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            bool wrapSize = sizePercent > 0 && sizePercent != 100;
            if (wrapSize)
                sb.Append("<size=").Append(sizePercent).Append("%>");

            sb.Append("<b>").Append(val).Append(unit).Append("</b>");
            if (nextStep > 0.0001f)
            {
                // Green delta — gamification “what you get if you buy” signal.
                sb.Append(" <color=#7DFFB2>+")
                    .Append(nextStep.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
                    .Append("</color>");
            }

            if (wrapSize)
                sb.Append("</size>");
        }

        private (Button button, RectTransform buttonRect, TextMeshProUGUI titleText, GameObject tickContainer, Image bgImage, Outline outline, Image accentRail, TextMeshProUGUI keyLabel, TextMeshProUGUI costLabel, Image costGemIcon, GameObject resetRoot, RectTransform resetRect, Image resetFill, TextMeshProUGUI resetLabel) CreateUpgradeButton(Transform parent, int index, Color statColor, string keyStr)
        {
            GameObject btnObj = new GameObject($"UpgradeBtn_{index}");
            btnObj.transform.SetParent(parent, false);

            RectTransform btnRect = btnObj.AddComponent<RectTransform>();
            btnRect.anchorMin = new Vector2(0f, 0.5f);
            btnRect.anchorMax = new Vector2(0f, 0.5f);
            btnRect.pivot = new Vector2(0f, 0.5f);

            // --- Dark glass + category accent (same language as the top STATS chips) ---
            // [TITAN-ORBIT] No full-panel category flood — thin rail + outline carry the tint.
            // Per-frame ApplyUpgradeSlotVisual recolors for Ready / Locked / Maxed.
            Image bgImage = btnObj.AddComponent<Image>();
            bgImage.raycastTarget = true;
            var buttonOutline = btnObj.AddComponent<Outline>();
            ApplyGamerGlassChrome(bgImage, buttonOutline, statColor, includeInnerShade: true);
            Image accentRail = AddCategoryAccentRail(btnObj.transform, statColor, E(4f), E(3f));

            GameObject innerShade = new GameObject("InnerShade");
            innerShade.transform.SetParent(btnObj.transform, false);
            RectTransform shadeRect = innerShade.AddComponent<RectTransform>();
            shadeRect.anchorMin = Vector2.zero;
            shadeRect.anchorMax = Vector2.one;
            shadeRect.offsetMin = new Vector2(E(3f), E(3f));
            shadeRect.offsetMax = new Vector2(E(-3f), E(-3f));
            Image shadeImage = innerShade.AddComponent<Image>();
            shadeImage.color = buttonInnerShadeColor;
            shadeImage.raycastTarget = false;

            Button button = btnObj.AddComponent<Button>();
            button.targetGraphic = bgImage;
            // [UNITY] Neutral ColorBlock so interactable=false does not wash our custom state paints grey.
            var colors = button.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = new Color(1.05f, 1.05f, 1.05f, 1f);
            colors.pressedColor = new Color(0.9f, 0.9f, 0.9f, 1f);
            colors.selectedColor = Color.white;
            colors.disabledColor = Color.white;
            colors.colorMultiplier = 1f;
            button.colors = colors;
            int capturedIndex = index;
            button.onClick.AddListener(() => TryUpgrade(capturedIndex));

            GameObject keyObj = new GameObject("KeyLabel");
            keyObj.transform.SetParent(btnObj.transform, false);
            RectTransform keyRect = keyObj.AddComponent<RectTransform>();
            keyRect.anchorMin = new Vector2(0f, 1f);
            keyRect.anchorMax = new Vector2(0f, 1f);
            keyRect.pivot = new Vector2(0f, 1f);
            keyRect.anchoredPosition = new Vector2(E(4f), E(-5f));
            keyRect.sizeDelta = new Vector2(E(20f), E(16f));
            TextMeshProUGUI keyLabel = keyObj.AddComponent<TextMeshProUGUI>();
            keyLabel.text = keyStr;
            keyLabel.fontSize = F(13f);
            if (TMP_Settings.defaultFontAsset != null) keyLabel.font = TMP_Settings.defaultFontAsset;
            // Cool caption tone (space-gamer theme), not pure white glare.
            keyLabel.color = new Color(0.62f, 0.78f, 0.95f, 0.92f);
            keyLabel.alignment = TextAlignmentOptions.TopLeft;

            GameObject titleObj = new GameObject("Title");
            titleObj.transform.SetParent(btnObj.transform, false);
            RectTransform titleRect = titleObj.AddComponent<RectTransform>();
            titleRect.anchorMin = Vector2.zero;
            titleRect.anchorMax = Vector2.one;
            titleRect.pivot = new Vector2(0.5f, 0.5f);
            float bottomForCost = E(20f);
            titleRect.offsetMin = new Vector2(E(4f), bottomForCost);
            titleRect.offsetMax = new Vector2(-E(tickColumnRightInset), -E(titleAreaTopInset));
            TextMeshProUGUI titleText = titleObj.AddComponent<TextMeshProUGUI>();
            // [TITAN-ORBIT] Bottom button = ability name only. Current / +per-buy live on the chip above.
            titleText.text = Titles[index];
            if (TMP_Settings.defaultFontAsset != null) titleText.font = TMP_Settings.defaultFontAsset;
            titleText.color = new Color(0.88f, 0.92f, 0.98f, 1f);
            titleText.fontStyle = FontStyles.Bold;
            titleText.alignment = TextAlignmentOptions.Center;
            titleText.enableWordWrapping = true;
            // Ellipsis, not Overflow: a word that does not fit stays inside the button
            // instead of drawing through the gem cost or the Extra Level squares.
            titleText.overflowMode = TextOverflowModes.Ellipsis;
            titleText.enableAutoSizing = false;
            titleText.fontSize = E(titleFontSize);
            titleText.raycastTarget = false;

            GameObject tickContainer = new GameObject("Ticks");
            tickContainer.transform.SetParent(btnObj.transform, false);
            RectTransform tickRect = tickContainer.AddComponent<RectTransform>();
            tickRect.anchorMin = new Vector2(1f, 0.5f);
            tickRect.anchorMax = new Vector2(1f, 0.5f);
            tickRect.pivot = new Vector2(1f, 0.5f);
            tickRect.anchoredPosition = new Vector2(E(tickColumnFromRight), E(ticksCenterYOffset));
            // Real size is applied in LayoutUpgradeButtonContents once the strip scale is known.
            // This is only a placeholder so the column exists before the first layout pass.
            float tickCell = E(tickSquareSize) + E(tickSquareGap);
            tickRect.sizeDelta = new Vector2(E(tickColumnRightInset), tickCell * UpgradeTickSlotCount - E(tickSquareGap));

            VerticalLayoutGroup tickLayout = tickContainer.AddComponent<VerticalLayoutGroup>();
            tickLayout.spacing = E(2f);
            tickLayout.padding = new RectOffset(0, 0, 0, 0);
            tickLayout.childAlignment = TextAnchor.MiddleRight;
            tickLayout.childControlWidth = true;
            tickLayout.childControlHeight = true;
            tickLayout.childForceExpandWidth = false;
            tickLayout.childForceExpandHeight = false;

            GameObject costRow = new GameObject("CostRow");
            costRow.transform.SetParent(btnObj.transform, false);
            RectTransform costRowRect = costRow.AddComponent<RectTransform>();
            costRowRect.anchorMin = new Vector2(0.5f, 0f);
            costRowRect.anchorMax = new Vector2(0.5f, 0f);
            costRowRect.pivot = new Vector2(0.5f, 0f);
            costRowRect.anchoredPosition = new Vector2(0f, E(3f));
            float scaledGem = E(gemIconSize);
            costRowRect.sizeDelta = new Vector2(E(buttonWidth) - E(6f), Mathf.Max(E(14f), scaledGem + E(2f)));

            HorizontalLayoutGroup costRowLayout = costRow.AddComponent<HorizontalLayoutGroup>();
            costRowLayout.childAlignment = TextAnchor.MiddleCenter;
            costRowLayout.spacing = E(2f);
            costRowLayout.padding = new RectOffset(0, 0, 0, 0);
            costRowLayout.childForceExpandWidth = false;
            costRowLayout.childForceExpandHeight = false;
            costRowLayout.childControlWidth = true;
            costRowLayout.childControlHeight = true;

            // --- Gem icon then cost digits: [💎] 15 ---
            // [TITAN-ORBIT] Same gem art as moon / defense-pad labels when Inspector sprite is empty.
            Sprite gemSprite = ResolveGemCostIcon();
            GameObject gemObj = new GameObject("GemIcon");
            gemObj.transform.SetParent(costRow.transform, false);
            RectTransform gemRect = gemObj.AddComponent<RectTransform>();
            float gemSz = E(gemIconSize);
            gemRect.sizeDelta = new Vector2(gemSz, gemSz);
            Image costGemIcon = gemObj.AddComponent<Image>();
            costGemIcon.raycastTarget = false;
            costGemIcon.preserveAspect = true;
            costGemIcon.color = gemCostIconColor;
            costGemIcon.sprite = gemSprite;
            costGemIcon.enabled = gemSprite != null;
            LayoutElement gemLe = gemObj.AddComponent<LayoutElement>();
            gemLe.preferredWidth = gemSz;
            gemLe.preferredHeight = gemSz;
            gemLe.flexibleWidth = 0f;

            GameObject costObj = new GameObject("CostLabel");
            costObj.transform.SetParent(costRow.transform, false);
            RectTransform costRect = costObj.AddComponent<RectTransform>();
            costRect.sizeDelta = Vector2.zero;
            TextMeshProUGUI costLabel = costObj.AddComponent<TextMeshProUGUI>();
            costLabel.text = "";
            costLabel.fontSize = F(11f);
            if (TMP_Settings.defaultFontAsset != null) costLabel.font = TMP_Settings.defaultFontAsset;
            // Same warm gold as gemCostIconColor so icon + digits match.
            costLabel.color = gemCostIconColor;
            // Midline (not MidlineLeft): the row sizes to the glyphs, and MAX has no gem beside it.
            costLabel.alignment = TextAlignmentOptions.Midline;
            costLabel.overflowMode = TextOverflowModes.Overflow;
            ContentSizeFitter costCsf = costObj.AddComponent<ContentSizeFitter>();
            costCsf.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
            costCsf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            LayoutElement costLe = costObj.AddComponent<LayoutElement>();
            costLe.flexibleWidth = 0f;

            var reset = CreateAbilityResetHold(btnObj.transform, index);
            return (button, btnRect, titleText, tickContainer, bgImage, buttonOutline, accentRail, keyLabel, costLabel, costGemIcon, reset.root, reset.rect, reset.fill, reset.label);
        }

        /// <summary>
        /// Compact RESET chip centered on the top of the slot.
        /// Hold 3s to zero that ability. Hidden until the slot has at least one Extra Level.
        /// </summary>
        (GameObject root, RectTransform rect, Image fill, TextMeshProUGUI label) CreateAbilityResetHold(Transform parent, int index)
        {
            GameObject root = new GameObject("ResetHold");
            root.transform.SetParent(parent, false);
            RectTransform rect = root.AddComponent<RectTransform>();
            LayoutAbilityResetChip(rect);

            Image bg = root.AddComponent<Image>();
            bg.color = new Color(0.18f, 0.05f, 0.07f, 0.92f);
            bg.raycastTarget = true;
            bg.sprite = GetResetFillSprite();

            GameObject fillGo = new GameObject("Fill");
            fillGo.transform.SetParent(root.transform, false);
            RectTransform fillRt = fillGo.AddComponent<RectTransform>();
            fillRt.anchorMin = Vector2.zero;
            fillRt.anchorMax = Vector2.one;
            fillRt.offsetMin = Vector2.zero;
            fillRt.offsetMax = Vector2.zero;
            Image fill = fillGo.AddComponent<Image>();
            fill.sprite = GetResetFillSprite();
            fill.color = new Color(0.86f, 0.22f, 0.24f, 0.85f);
            fill.type = Image.Type.Filled;
            fill.fillMethod = Image.FillMethod.Horizontal;
            fill.fillOrigin = (int)Image.OriginHorizontal.Left;
            fill.fillAmount = 0f;
            fill.raycastTarget = false;

            GameObject labelGo = new GameObject("Label");
            labelGo.transform.SetParent(root.transform, false);
            RectTransform labelRt = labelGo.AddComponent<RectTransform>();
            labelRt.anchorMin = Vector2.zero;
            labelRt.anchorMax = Vector2.one;
            labelRt.offsetMin = Vector2.zero;
            labelRt.offsetMax = Vector2.zero;
            TextMeshProUGUI label = labelGo.AddComponent<TextMeshProUGUI>();
            label.text = "RESET";
            label.fontSize = F(7f);
            label.fontStyle = FontStyles.Bold;
            label.enableWordWrapping = false;
            label.overflowMode = TextOverflowModes.Overflow;
            label.alignment = TextAlignmentOptions.Center;
            label.color = new Color(0.96f, 0.74f, 0.74f, 1f);
            label.raycastTarget = false;
            if (TMP_Settings.defaultFontAsset != null)
                label.font = TMP_Settings.defaultFontAsset;

            var relay = root.AddComponent<AbilityResetHoldRelay>();
            relay.Bind(this, index);
            root.SetActive(false);
            return (root, rect, fill, label);
        }

        /// <summary>
        /// Top-center hold chip. Fixed size so the ability name stays readable.
        /// </summary>
        void LayoutAbilityResetChip(RectTransform rect)
        {
            if (rect == null)
                return;

            rect.anchorMin = new Vector2(0.5f, 1f);
            rect.anchorMax = new Vector2(0.5f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, -E(3f));
            rect.sizeDelta = new Vector2(E(40f), E(12f));
        }

        /// <summary>1×1 white sprite so the RESET hold fill can clip.</summary>
        static Sprite GetResetFillSprite()
        {
            if (s_resetFillSprite != null)
                return s_resetFillSprite;

            Texture2D tex = Texture2D.whiteTexture;
            s_resetFillSprite = Sprite.Create(
                tex,
                new Rect(0f, 0f, tex.width, tex.height),
                new Vector2(0.5f, 0.5f),
                100f);
            s_resetFillSprite.name = "AbilityResetFillWhite";
            return s_resetFillSprite;
        }

        /// <summary>
        /// Gem sprite for the cost row: Inspector override, else shared <see cref="WorldStatLabelIcons.Gem"/>.
        /// </summary>
        Sprite ResolveGemCostIcon()
        {
            if (gemCostIconSprite != null)
                return gemCostIconSprite;

            // [HYBRID] Same CleanFlatIcon gem used by moon gem counts / defense pad costs.
            Sprite shared = WorldStatLabelIcons.Gem;
            if (shared != null)
                gemCostIconSprite = shared;
            return shared;
        }

        private void CreateTickMarks(GameObject container, int maxCount)
        {
            // --- Create instance ---
            // Square size comes from the last strip layout so a ship-level change (more squares)
            // does not snap the column back to the old 7px cells.
            maxCount = Mathf.Clamp(maxCount, 0, UpgradeTickSlotCount);
            float square = _laidOutTickSquare > 1f ? _laidOutTickSquare : E(tickSquareSize);
            for (int i = 0; i < maxCount; i++)
            {
                GameObject tick = new GameObject($"Tick_{i}");
                tick.transform.SetParent(container.transform, false);
                Image img = tick.AddComponent<Image>();
                img.color = new Color(0.3f, 0.3f, 0.35f, 0.8f);
                img.raycastTarget = false;
                LayoutElement le = tick.AddComponent<LayoutElement>();
                le.minWidth = le.preferredWidth = square;
                le.minHeight = le.preferredHeight = square;
                le.flexibleWidth = 0f;
                le.flexibleHeight = 0f;
            }
        }

        /// <summary>
        /// Shows or hides the vertical Extra Level tick column on every bottom button.
        /// MEGA hulls hide the squares (they cannot buy Extra Levels). Regular hulls restore them
        /// and give the title its reserved right inset so text does not sit under the ticks.
        /// </summary>
        /// <param name="mega">True when the local ship is a MEGA this frame.</param>
        void ApplyMegaButtonChrome(bool mega)
        {
            // --- Tick column + title inset ---
            // [TITAN-ORBIT] The ticks are the Extra Level squares (one per ship-level cap, up to 7).
            // Painting them as empty or MAXED on a MEGA looked like upgrades were
            // still on offer. Buttons stay in the strip; only the squares go away.
            for (int i = 0; i < 10; i++)
            {
                if (tickContainers[i] != null && tickContainers[i].activeSelf == mega)
                    tickContainers[i].SetActive(!mega);

                if (mega && _resetHoldRoots[i] != null && _resetHoldRoots[i].activeSelf)
                {
                    _resetHoldRoots[i].SetActive(false);
                    if (_resetHoldIndex == i)
                        CancelAbilityResetHold();
                }

                // Ticks hidden → the name reclaims the right gutter. Ticks shown → the name
                // stops short of the column. Both use the same box as the strip layout.
                if (_laidOutButtonH > 1f)
                    LayoutUpgradeButtonContents(i, _laidOutButtonW, _laidOutButtonH);
            }
        }

        /// <summary>
        /// Rebuilds or retints the Extra Level squares on one bottom button.
        /// Skipped while the column is hidden (MEGA). Called from Update for regular hulls only.
        /// </summary>
        /// <param name="index">Ability slot 0–9 (Fire Power … Troop Cap).</param>
        /// <param name="currentLevel">Purchased Extra Levels for this ability.</param>
        /// <param name="maxLevel">Ship-level cap (how many squares to show).</param>
        /// <param name="slotState">Ready / Locked / Maxed — drives lit vs empty colours.</param>
        private void UpdateTickMarks(int index, int currentLevel, int maxLevel, UpgradeSlotVisualState slotState)
        {
            // --- Per-slot tick paint ---
            if (tickContainers == null || index < 0 || index >= tickContainers.Length || tickContainers[index] == null) return;
            // MEGA chrome hides this column — do not spawn squares behind SetActive(false).
            if (!tickContainers[index].activeSelf)
                return;
            maxLevel = Mathf.Clamp(maxLevel, 0, UpgradeTickSlotCount);
            Transform container = tickContainers[index].transform;
            int childCount = container.childCount;

            // Rebuild only when the allowed max level changes (ship level-up).
            // [UNITY] Destroy() is deferred to end-of-frame — CreateTickMarks right after would
            // duplicate children until then (same bug MinimapController fixed with DestroyImmediate).
            if (childCount != maxLevel)
            {
                for (int i = container.childCount - 1; i >= 0; i--)
                    DestroyImmediate(container.GetChild(i).gameObject);
                CreateTickMarks(tickContainers[index], maxLevel);
                childCount = maxLevel;
                _lastTickLevels[index] = -1; // force color refresh after rebuild
            }

            // Skip Image.color writes when fill count + state are unchanged (avoids per-frame dirty).
            if (_lastTickLevels[index] == currentLevel
                && _lastMaxUpgrades == maxLevel
                && _lastSlotVisualState[index] == slotState)
                return;

            _lastTickLevels[index] = currentLevel;
            ApplyTickStateColors(index, slotState, buttonCategoryColors[index]);
        }

        /// <summary>
        /// Client HUD tick: show/hide the strip, then paint each slot's cost and Ready/Locked/Maxed
        /// (or Unavailable on a MEGA). Keyboard 1–0 is handled in LateUpdate via TryUpgrade.
        /// </summary>
        private void Update()
        {
            // --- Per-frame refresh ---
            if (!upgradeBarEnabled)
                return;

            EnsureUiBuilt();
            if (rootPanel == null)
                return;

            bool show = CanShowUpgradeBar();

            // Only toggle active when visibility actually changes (avoids layout rebuild thrash).
            if (show != _lastShowActive)
            {
                rootPanel.SetActive(show);
                _lastShowActive = show;
                if (!show)
                {
                    CancelAbilityResetHold();
                    _pendingHideAbilityTip = null;
                    _pendingShowAbilityTip = null;
                    HideAbilityTipImmediate();
                }
            }

            if (!show)
                return;

            if (!TryGetUpgradeHudSnapshot(out var ship, out var attrs))
                return;

            int maxUpgrades = ShipAttributeUpgradeLogic.GetMaxUpgrades(ship.ShipLevel);
            int cost = ShipAttributeUpgradeLogic.GetUpgradeCost(ship.ShipLevel);
            bool maxChanged = maxUpgrades != _lastMaxUpgrades;
            bool costChanged = cost != _lastCost;
            if (costChanged || string.IsNullOrEmpty(_cachedCostNumberText))
                _cachedCostNumberText = cost.ToString();
            bool hasGemIcon = ResolveGemCostIcon() != null;

            // MEGA — Extra Levels are not sold. Keep the ten buttons, hide the tick squares.
            bool mega = IsLocalShipMega();
            if (_lastMegaHud != mega)
            {
                _lastMegaHud = mega;
                _slotVisualsSeeded = false;
                _statsSnapshotKey = int.MinValue;
                ApplyMegaButtonChrome(mega);
            }

            for (int i = 0; i < 10; i++)
            {
                int current = ShipAttributeUpgradeLogic.GetAttributeLevel(attrs, i);

                // --- Slot state: Ready (buyable) / Locked (broke) / Maxed (cap) / Unavailable (MEGA) ---
                UpgradeSlotVisualState slotState = mega
                    ? UpgradeSlotVisualState.Unavailable
                    : ResolveUpgradeSlotState(current, maxUpgrades, ship.CurrentGems, cost);
                if (!mega)
                    UpdateTickMarks(i, current, maxUpgrades, slotState);

                // Keep the chip under the finger after a completed reset so the parent
                // Button does not inherit the still-down press and buy a level on release.
                bool showReset = !mega && (current > 0 || _resetPointerBlockIndex == i);
                if (_resetHoldRoots[i] != null && _resetHoldRoots[i].activeSelf != showReset)
                {
                    _resetHoldRoots[i].SetActive(showReset);
                    if (!showReset && _resetHoldIndex == i)
                        CancelAbilityResetHold();
                }

                if (costLabels[i] == null)
                    continue;

                string costText;
                bool showGemIcon;
                if (mega)
                {
                    costText = "—";
                    showGemIcon = false;
                }
                else if (slotState == UpgradeSlotVisualState.Maxed)
                {
                    // At cap — hide the gem; "MAX" is enough.
                    costText = "MAX";
                    showGemIcon = false;
                }
                else
                {
                    costText = _cachedCostNumberText;
                    showGemIcon = hasGemIcon;
                }

                // Dirty-check TMP / icon — farming asteroids changes gems every frame; skip when text identical.
                if (costChanged || maxChanged || _lastCostText[i] != costText)
                {
                    costLabels[i].text = costText;
                    _lastCostText[i] = costText;
                    if (costGemIcons[i] != null)
                    {
                        Sprite gemSprite = ResolveGemCostIcon();
                        if (costGemIcons[i].sprite == null && gemSprite != null)
                            costGemIcons[i].sprite = gemSprite;
                        bool gemOn = showGemIcon && costGemIcons[i].sprite != null;
                        costGemIcons[i].enabled = gemOn;
                        // Hiding the Image still leaves its LayoutElement width, which shoves
                        // MAX (and the MEGA dash) right of the button center.
                        LayoutElement gemLayout = costGemIcons[i].GetComponent<LayoutElement>();
                        if (gemLayout != null)
                            gemLayout.ignoreLayout = !gemOn;
                    }
                }

                // Repaint chrome when affordance changes (gems cross the cost threshold, or hit MAX).
                if (!_slotVisualsSeeded || _lastSlotVisualState[i] != slotState)
                {
                    ApplyUpgradeSlotVisual(i, slotState);
                    _lastSlotVisualState[i] = slotState;
                }

                // After Ready paint — a RESET press turns the button off so its release cannot buy
                // (including a mid-press Maxed→Ready flip). Set it both ways every frame: the paint
                // above only runs when the slot state changes, so a RESET tap on a slot that stays
                // Ready would otherwise leave the button off until gems crossed the cost again.
                bool canClick = slotState == UpgradeSlotVisualState.Ready
                    && !ShouldSuppressUpgradeAfterReset(i);
                if (buttons[i] != null && buttons[i].interactable != canClick)
                    buttons[i].interactable = canClick;
            }

            _lastMaxUpgrades = maxUpgrades;
            _lastCost = cost;
            _slotVisualsSeeded = true;

            TickAbilityResetHold();
            ReleaseAbilityResetPointerIfUp();
            // Hide first so a chip we just left does not stay up, then open a dwell that finished.
            FlushPendingAbilityTipHide();
            FlushPendingAbilityTipShow();
        }

        /// <summary>
        /// Rebuilds STATS chips when the loadout / hull-size / cargo snapshot changes.
        /// Gems and people are in the fingerprint because mass tax changes Move / Turn chips.
        /// Runs from LateUpdate so <see cref="ShipSpeedometerHUD"/> can publish ComponentSize first.
        /// </summary>
        void TryRefreshAbilityChipSnapshot(in ShipState ship, in ShipAttributeUpgradeState attrs)
        {
            // STATS row off — do not latch; SetStatsChipsVisible resets the key when turned back on.
            if (!statsChipsVisible)
                return;

            // --- Cheap dirty check (no chassis ToString / AggregateAndEvaluate) ---
            // [TITAN-ORBIT] Profiler median frame: this LateUpdate self-allocated 27KB because
            // TryResolveChipLiveContext ran every tick just to decide not to repaint.
            int gemBucket = Mathf.RoundToInt(ship.CurrentGems);
            TryGetLocalHullComponentSize(out float componentSize);
            int megaKey = 0;
            if (EcsGameBridge.TryGetLocalMegaShipState(out MegaShipState mega))
                megaKey = mega.CatalogIndex + 1;
            int territoryKey = Mathf.RoundToInt(ReadLocalTerritoryMult() * 100f);
            int cheapKey = ComputeCheapChipIdentityKey(
                in ship,
                in attrs,
                componentSize,
                gemBucket,
                BulletBankHudCopy.SnapshotKey(),
                megaKey,
                territoryKey);
            bool cheapChanged = cheapKey != _lastCheapIdentityKey;
            bool havePainted = _statsSnapshotKey != int.MinValue;
            if (!cheapChanged && havePainted &&
                Time.unscaledTime - _lastEquipmentPollTime < CargoChipRepaintMinInterval)
                return;

            if (!TryResolveChipLiveContext(out _, out var live, out _) || !IsChipLiveContextReady(in live))
                return;

            // Key includes ComponentSize + people so cargo mass tax repaints MS/TS.
            // Gems are bucketed + throttled — 4 Hz grind expulsion must not ForceMeshUpdate
            // every pulse (Profiler hitch ~9.6 ms on ShipAttributeUpgradeHUD.LateUpdate).
            _lastCheapIdentityKey = cheapKey;
            _lastEquipmentPollTime = Time.unscaledTime;
            int snapshotKey = ComputeStatsSnapshotKey(
                in ship,
                in attrs,
                live.ComponentSize,
                live.IsMega ? live.MegaCatalogIndex + 1 : 0,
                ResolveLocalEquipmentHash());
            bool identityChanged = snapshotKey != _statsSnapshotKey;
            bool gemsChanged = gemBucket != _lastGemBucket;
            if (!identityChanged && !gemsChanged)
                return;
            if (!identityChanged &&
                Time.unscaledTime - _lastChipPaintTime < CargoChipRepaintMinInterval)
                return;

            _statsSnapshotKey = snapshotKey;
            _lastGemBucket = gemBucket;
            _lastChipPaintTime = Time.unscaledTime;
            PaintChipValues(in live, in attrs);
            if (_activeAbilityTipIndex.HasValue)
                RefreshAbilityTipContent();
        }

        /// <summary>
        /// Writes glance text onto every visible chip from a ready live context.
        /// </summary>
        void PaintChipValues(
            in ShipSpeedometerStatTooltips.LiveContext live,
            in ShipAttributeUpgradeState attrs)
        {
            for (int i = 0; i < 10; i++)
            {
                if (_chipValueTexts[i] == null)
                    continue;

                ShipAbilityStatBreakdown.ResolveChipDisplay(
                    i, in live, in attrs, out float value, out float nextStep, out int abilityLv, out string unit);
                string chipText = FormatChipText(i, value, nextStep, abilityLv, unit, in live);
                if (_lastChipText[i] == chipText)
                    continue;
                _lastChipText[i] = chipText;
                _chipValueTexts[i].text = chipText;
            }
        }

        /// <summary>
        /// True when chassis EffectiveStats and mass-tax inputs are ready to paint.
        /// Missing ComponentSize / CruiseMaxSpeed means MS/TS would show untaxed chassis speed.
        /// </summary>
        static bool IsChipLiveContextReady(in ShipSpeedometerStatTooltips.LiveContext live)
        {
            // Any primary pool above epsilon means GetEffectiveStatsAtShipLevel + attrs ran.
            ShipComponentAbilityStats eff = live.EffectiveStats;
            bool statsReady = eff.healthCap > 0.01f
                || eff.firePower > 0.01f
                || eff.energyCap > 0.01f
                || eff.moveSpeed > 0.01f;
            if (!statsReady)
                return false;

            // [TITAN-ORBIT] ComponentSize 0 = unknown (we refuse MinMass placeholders). A real hull
            // may equal MinMass (0.5); CruiseMaxSpeed > 0 means mass tax ran with that size.
            if (live.ComponentSize <= 0.01f)
                return false;
            if (live.CruiseMaxSpeed <= 0.01f)
                return false;

            return true;
        }

        private void LateUpdate()
        {
            // --- Per-frame refresh ---
            if (!upgradeBarEnabled)
                return;

            EnsureUiBuilt();

            // Comms / expanded map hide this strip — do not remeasure against a docked minimap.
            if (HUDController.GameplayChromeObscured)
                return;

            // Layout only when screen / canvas / minimap geometry actually changes — not every frame.
            // Continuous remeasure against the minimap left edge caused sub-pixel button jitter
            // (especially visible in a windowed Game view that is not 1:1 with canvas units).
            if (_uiBuilt && IsStripLayoutDirty())
                RefreshUpgradeStripLayout(force: false);

            if (!ShouldShowUpgradeBar())
                return;

            // --- STATS chips after speedometer LateUpdate when possible ---
            // [TITAN-ORBIT] Chip mass tax needs HullMassReference / speedometer ComponentSize.
            // Update() often runs before those exist; LateUpdate retries until ready then latches.
            if (TryGetUpgradeHudSnapshot(out var ship, out var attrs))
                TryRefreshAbilityChipSnapshot(in ship, in attrs);

            var keyboard = Keyboard.current;
            if (keyboard == null || PlayerInputHandler.IsTextEntryFocused())
                return;

            // S toggles the chip row. Same result as clicking [S]TATS. Edge only,
            // so holding S does not flicker the row. Digit keys below still buy.
            if (keyboard.sKey.wasPressedThisFrame)
                ToggleStatsChipsVisible();

            for (int i = 0; i < 9; i++)
            {
                Key key = (Key)((int)Key.Digit1 + i);
                if (keyboard[key].wasPressedThisFrame)
                {
                    TryUpgrade(i);
                    return;
                }
            }
            if (keyboard.digit0Key.wasPressedThisFrame)
                TryUpgrade(9);
        }

        /// <summary>
        /// Client-side pre-check then RPC — server re-validates gems/caps in ShipAttributeUpgradeLogic.
        /// </summary>
        private void TryUpgrade(int index)
        {
            // --- Attempt resolution ---
            if (ShouldSuppressUpgradeAfterReset(index))
                return;
            if (!CanShowUpgradeBar() || IsLocalShipMega())
                return;
            if (index < 0 || index > 9)
                return;
            if (!TryGetUpgradeHudSnapshot(out var ship, out var attrs))
                return;

            int current = ShipAttributeUpgradeLogic.GetAttributeLevel(attrs, index);
            if (current >= ShipAttributeUpgradeLogic.GetMaxUpgrades(ship.ShipLevel)) return;
            if (ship.CurrentGems < ShipAttributeUpgradeLogic.GetUpgradeCost(ship.ShipLevel) - 0.01f) return;

            // [NETCODE] Authoritative purchase runs on server after RPC delivery.
            MoonOrbitRpcClient.PurchaseAttributeUpgrade(index);
        }

        /// <summary>
        /// Client-side pre-check then RPC — server re-validates in ShipAttributeUpgradeLogic.TryReset.
        /// No gem refund.
        /// </summary>
        void TryResetAbility(int index)
        {
            if (!CanShowUpgradeBar() || IsLocalShipMega())
                return;
            if (index < 0 || index > 9)
                return;
            if (!TryGetUpgradeHudSnapshot(out _, out var attrs))
                return;
            if (ShipAttributeUpgradeLogic.GetAttributeLevel(attrs, index) <= 0)
                return;

            MoonOrbitRpcClient.ResetAttributeUpgrade(index);
        }

        void BeginAbilityResetHold(int index)
        {
            if (!CanShowUpgradeBar() || IsLocalShipMega())
                return;
            if (index < 0 || index > 9)
                return;
            if (!TryGetUpgradeHudSnapshot(out _, out var attrs))
                return;
            if (ShipAttributeUpgradeLogic.GetAttributeLevel(attrs, index) <= 0)
                return;

            if (_resetHoldIndex >= 0 && _resetHoldIndex != index)
                CancelAbilityResetHold();

            _resetHoldIndex = index;
            _resetHoldStart = Time.unscaledTime;
            _resetPointerBlockIndex = index;
            _resetClickSuppressIndex = index;
            _resetClickSuppressThroughFrame = int.MaxValue;
            if (_resetHoldFills[index] != null)
                _resetHoldFills[index].fillAmount = 0f;
            if (_resetHoldLabels[index] != null)
                _resetHoldLabels[index].text = "HOLD";
            if (buttons[index] != null)
                buttons[index].interactable = false;
        }

        void CancelAbilityResetHold(int index)
        {
            if (_resetHoldIndex != index)
                return;
            CancelAbilityResetHold();
        }

        void CancelAbilityResetHold()
        {
            if (_resetHoldIndex < 0)
                return;

            int i = _resetHoldIndex;
            _resetHoldIndex = -1;
            if (i >= 0 && i < _resetHoldFills.Length && _resetHoldFills[i] != null)
                _resetHoldFills[i].fillAmount = 0f;
            if (i >= 0 && i < _resetHoldLabels.Length && _resetHoldLabels[i] != null)
                _resetHoldLabels[i].text = "RESET";
        }

        void TickAbilityResetHold()
        {
            if (_resetHoldIndex < 0)
                return;

            float needed = Mathf.Max(0.25f, abilityResetHoldSeconds);
            float elapsed = Time.unscaledTime - _resetHoldStart;
            int i = _resetHoldIndex;
            if (i >= 0 && i < _resetHoldFills.Length && _resetHoldFills[i] != null)
                _resetHoldFills[i].fillAmount = Mathf.Clamp01(elapsed / needed);

            if (elapsed < needed)
                return;

            int completed = i;
            CancelAbilityResetHold();
            _resetPointerBlockIndex = completed;
            _resetClickSuppressIndex = completed;
            _resetClickSuppressThroughFrame = int.MaxValue;
            TryResetAbility(completed);
        }

        bool ShouldSuppressUpgradeAfterReset(int index)
        {
            if (index < 0 || index > 9)
                return false;
            if (_resetPointerBlockIndex == index)
                return true;
            return _resetClickSuppressIndex == index
                && Time.frameCount <= _resetClickSuppressThroughFrame;
        }

        void ReleaseAbilityResetPointer(int index)
        {
            if (_resetHoldIndex == index)
                CancelAbilityResetHold();
            if (_resetPointerBlockIndex == index)
                _resetPointerBlockIndex = -1;
            _resetClickSuppressIndex = index;
            _resetClickSuppressThroughFrame = Time.frameCount + 1;
        }

        /// <summary>
        /// Pointer-up can be lost if the RESET chip hides under a still-down press.
        /// Poll so the parent Button cannot buy a level on that same release.
        /// </summary>
        void ReleaseAbilityResetPointerIfUp()
        {
            if (_resetPointerBlockIndex < 0)
                return;
            if (IsPrimaryPointerHeld())
                return;
            ReleaseAbilityResetPointer(_resetPointerBlockIndex);
        }

        static bool IsPrimaryPointerHeld()
        {
            var mouse = Mouse.current;
            if (mouse != null && mouse.leftButton.isPressed)
                return true;
            var touch = Touchscreen.current;
            if (touch != null && touch.primaryTouch.press.isPressed)
                return true;
            return false;
        }

        /// <summary>
        /// Pointer relay for one RESET chip. Reports down / up / exit so the HUD can run
        /// the 3-second hold without a Button.onClick (a short tap must not reset).
        /// </summary>
        sealed class AbilityResetHoldRelay : MonoBehaviour, IPointerDownHandler, IPointerUpHandler, IPointerExitHandler
        {
            ShipAttributeUpgradeHUD _host;
            int _index;

            public void Bind(ShipAttributeUpgradeHUD host, int index)
            {
                _host = host;
                _index = index;
            }

            public void OnPointerDown(PointerEventData eventData) => _host?.BeginAbilityResetHold(_index);

            public void OnPointerUp(PointerEventData eventData) => _host?.ReleaseAbilityResetPointer(_index);

            public void OnPointerExit(PointerEventData eventData)
            {
                // Leaving the chip cancels the 3s hold, but the parent Button must not
                // purchase on the same press (slide-off or chip hide mid-hold).
                _host?.CancelAbilityResetHold(_index);
            }
        }
    }
}
