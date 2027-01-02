using System.Globalization;
using TitanOrbit;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.Shared;
using TMPro;
using Unity.Entities;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Compact top-left in-flight list of fire types the local ship can shoot. Each tile
    /// names only the <see cref="BulletVfxBank"/> category (LASERBOLT). Production shows a Titan's original catalog
    /// gun first, then the family fleet gun, plus purchased foreign weapons. GameManager cycle-all
    /// (Test) lists every non-reserved catalog bank so testers can click types they
    /// have not bought. B walks the same list; a tile click jumps to that bank.
    /// <para>
    /// Parks under <see cref="RocketLoadoutHUD"/> when that column is showing, or in the
    /// same slot under the ship stats when no rockets / mines are equipped. Grows downward.
    /// <see cref="SpaceBrakesHUD"/> docks under this strip. Writes nothing to ECS — B and
    /// clicks latch <see cref="BulletBankSelection"/>; the caret paints that request
    /// immediately. <see cref="ShipCycleBulletSystem"/> then writes the ghosted
    /// <see cref="ShipLoadoutState.RuntimeBulletIndex"/> on the predicted tick.
    /// Hidden on the main menu, Join Team, Orbit Menu, and while the local
    /// ship is dead. MEGA hulls show original Titan gun, then family fleet; only
    /// Titan Bullet mounts adopt the selected bank. Holds last paint during
    /// <see cref="ClientJoinSettleCache.ShouldSkipShipEntityQueries"/> so MEGA plow gem
    /// Instantiates do not blink the panel off.
    /// </para>
    /// Resting the pointer on a tile (or holding a finger on it) opens a card beside the strip
    /// with what that bullet type does and what its planet's ship family adds. The words come
    /// from <see cref="BulletTypeTipCopy"/>.
    /// Dark space-gamer chrome — same void glass, caret, and outline as
    /// <see cref="RocketLoadoutHUD"/>.
    /// </summary>
    [DefaultExecutionOrder(66220)]
    public class BulletTypeHUD : MonoBehaviour
    {
        /// <summary>Hard cap. Catalog has 17 categories; store Rockets are skipped.</summary>
        const int MaxRows = 16;

        /// <summary>Button width in overlay pixels. Matches the rocket / mine tiles.</summary>
        const float TileWidth = 108f;

        /// <summary>
        /// Single-line tile. Tall enough for the bullet-type word and the B keycap,
        /// with no second line reserved for a ship-family caption.
        /// </summary>
        const float TileHeight = 22f;

        /// <summary>Gap between stacked fire-type buttons.</summary>
        const float TileGap = 3f;

        /// <summary>Inset from the dark panel edge to the first tile.</summary>
        const float PanelPad = 6f;

        /// <summary>Thin WEAPONS caption above the first tile.</summary>
        const float HeaderHeight = 14f;

        /// <summary>Panel width = tile + left/right pad.</summary>
        const float PanelWidth = TileWidth + PanelPad * 2f;

        /// <summary>Air between the rocket column bottom and this strip's top.</summary>
        const float DockGap = 8f;

        // --- Rollover card ---

        /// <summary>Card width before touch scaling, in overlay pixels.</summary>
        const float TipWidth = 300f;

        /// <summary>Air between the strip's right edge and the card.</summary>
        const float TipGap = 8f;

        /// <summary>The card never comes closer than this to the top or bottom of the screen.</summary>
        const float TipScreenMargin = 12f;

        /// <summary>
        /// Seconds the pointer rests on the strip before the card opens. The mouse also aims the
        /// ship, so a card that opened at once would flash every time the cursor swept past.
        /// </summary>
        const float TipOpenDelay = 0.3f;

        /// <summary>
        /// Seconds an open card waits after the pointer leaves. Long enough to cross the gap
        /// between two tiles, so moving down the list swaps the card without a blink.
        /// </summary>
        const float TipLinger = 0.15f;

        /// <summary>Seconds between text checks while a card is open (upgrades change the numbers).</summary>
        const float TipRefreshSeconds = 0.5f;

        /// <summary>
        /// Draws above the gameplay HUD (80 to 150) and below the Orbit Menu (200).
        /// Same layer as the ability cards in <see cref="ShipAttributeUpgradeHUD"/>.
        /// </summary>
        const int TipSortingOrder = 160;

        static readonly Color FillColor = new Color(0.012f, 0.016f, 0.028f, 0.92f);
        static readonly Color CaptionSelected = new Color(0.95f, 0.98f, 1f, 1f);
        static readonly Color CaptionDim = new Color(0.62f, 0.78f, 0.95f, 0.55f);
        static readonly Color CaptionUnowned = new Color(0.55f, 0.62f, 0.72f, 0.45f);
        static readonly Color ReadyColor = new Color(0.45f, 0.92f, 0.62f, 1f);
        static readonly Color HealColor = new Color(0.49f, 1f, 0.70f, 1f);
        static readonly Color TestColor = new Color(0.95f, 0.72f, 0.28f, 0.85f);
        static readonly Color RowIdle = new Color(1f, 1f, 1f, 0.03f);
        static readonly Color RowSelected = new Color(0.04f, 0.10f, 0.20f, 0.94f);
        static readonly Color CaretColor = new Color(0.45f, 0.95f, 1f, 1f);
        static readonly Color LabelOutline = new Color(0.02f, 0.04f, 0.08f, 0.95f);
        static readonly Color HeaderColor = new Color(0.55f, 0.72f, 0.88f, 0.7f);
        static readonly Color RuleColor = new Color(0.18f, 0.28f, 0.40f, 0.75f);
        static readonly Color KeycapFill = new Color(0.04f, 0.10f, 0.16f, 0.96f);
        static readonly Color KeycapIdle = new Color(0.04f, 0.08f, 0.12f, 0.55f);

        /// <summary>
        /// Live overlay instance. <see cref="SpaceBrakesHUD"/> docks under this strip
        /// after we LateUpdate.
        /// </summary>
        static BulletTypeHUD _instance;

        Canvas _canvas;
        RectTransform _panel;
        GameObject _mainMenuPanel;
        BulletVfxBank _bank;

        /// <summary>Bank indices painted this frame so clicks map a row to a category.</summary>
        readonly int[] _paintedBanks = new int[MaxRows];

        /// <summary>How many tiles Paint filled (and how many clicks are valid).</summary>
        int _paintedCount;

        /// <summary>Last GameManager cycle-all value so a live Inspector flip rebuilds the list.</summary>
        bool _lastCycleAll;

        readonly BankTile[] _tiles = new BankTile[MaxRows];
        readonly VisibleBankRow[] _rowScratch = new VisibleBankRow[MaxRows];

        /// <summary>Rollover card. Built the first time it opens; <c>Root</c> is null until then.</summary>
        ShipStatTooltipChrome.Handles _tip;

        /// <summary>Tile under the pointer, or -1.</summary>
        int _hoveredRow = -1;

        /// <summary>When the pointer arrived on the strip (unscaled seconds).</summary>
        float _hoverStartedAt;

        /// <summary>Last frame the pointer was on a tile (unscaled seconds).</summary>
        float _lastHoveredAt = float.NegativeInfinity;

        /// <summary>Bullet type the open card describes.</summary>
        int _tipBank = -1;

        /// <summary>Text on the card now, so an unchanged rebuild does not redo the layout.</summary>
        string _tipText;

        /// <summary>When the open card next checks its text (unscaled seconds).</summary>
        float _tipNextRefreshAt;

        /// <summary>One fire-type button. The bullet-type word fills the tile; B sits on the right.</summary>
        sealed class BankTile
        {
            /// <summary>Root GameObject. Hidden when this slot has no bank.</summary>
            public GameObject Root;

            /// <summary>Anchored to the panel top so Paint can stack rows by Y.</summary>
            public RectTransform Rect;

            /// <summary>[UNITY] Click latches this bank for the predicted cycle system.</summary>
            public Button Button;

            /// <summary>Idle vs selected fill behind the labels.</summary>
            public Image Background;

            /// <summary>Left cyan rail. Enabled only on the live fire type.</summary>
            public Image Caret;

            /// <summary>Cyan edge. Enabled only on the live fire type.</summary>
            public Outline Outline;

            /// <summary>Bank category in rocket-style caps: LASERBOLT, PLASMA, …</summary>
            public TextMeshProUGUI KindLabel;

            /// <summary>B on the live tile; HEAL while heal mode locks B; TEST on catalog-only rows.</summary>
            public TextMeshProUGUI HintLabel;

            /// <summary>Dark keycap behind the hint so B reads as a bind, not body text.</summary>
            public Image HintChip;
        }

        /// <summary>[UNITY] Creates the HUD once after the first scene load.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureExists()
        {
            if (FindFirstObjectByType<BulletTypeHUD>() != null)
                return;

            var go = new GameObject(nameof(BulletTypeHUD));
            DontDestroyOnLoad(go);
            go.AddComponent<BulletTypeHUD>();
        }

        /// <summary>Builds the left-side overlay canvas and empty fire-type rows.</summary>
        void Awake()
        {
            _instance = this;
            _bank = BulletVfxBank.LoadDefault();
            _lastCycleAll = TitanOrbitDebugFlags.CycleAllBulletBanks;
            BuildUi();
            SetVisible(false);
        }

        /// <summary>Drops the static dock pointer so brakes cannot sit under a destroyed panel.</summary>
        void OnDestroy()
        {
            if (_instance == this)
                _instance = null;
        }

        /// <summary>
        /// Bottom edge of the fire-type glass in the shared 1920×1080 overlay
        /// (left-center anchor space). <see cref="SpaceBrakesHUD"/> calls this after we
        /// LateUpdate so CTRL docks under this strip.
        /// </summary>
        /// <param name="y">Overlay Y of the panel bottom when visible, or 0 when hidden.</param>
        /// <param name="visible">True when at least one fire-type tile is showing.</param>
        /// <returns>True when this HUD exists and has a panel to measure.</returns>
        public static bool TryGetOverlayDockBottomY(out float y, out bool visible)
        {
            y = 0f;
            visible = false;
            if (_instance == null || _instance._panel == null)
                return false;

            visible = _instance._panel.gameObject.activeSelf;
            if (!visible)
                return true;

            y = RocketLoadoutHUD.OverlayPanelBottomY(_instance._panel);
            return true;
        }

        /// <summary>
        /// Refreshes the list from the local ship and docks under rockets. No ECS gathers
        /// during join Instantiates; combat gem bursts keep the last paint instead of
        /// blinking the panel off.
        /// </summary>
        void LateUpdate()
        {
            // --- Menu / team pick / Orbit Menu ---
            // [TITAN-ORBIT] Same suppress as rockets. Cycle-all debug must not paint
            // this overlay on Main Menu or Join Team.
            if (ClientTeamFlowState.ShouldSuppressLocalPlayerControl() ||
                IsMainMenuShowing() ||
                MoonOrbitClientState.IsOrbitMenuVisible ||
                HUDController.LocalPlayerDeathHidesHud ||
                HUDController.MinimapExpandedObscuresHud ||
                HUDController.CommsMatrixObscuresHud)
            {
                if (HUDController.LocalPlayerDeathHidesHud ||
                    ClientTeamFlowState.ShouldSuppressLocalPlayerControl() ||
                    IsMainMenuShowing())
                    BulletBankSelection.Clear();
                SetVisible(false);
                return;
            }

            // --- Instantiates gate: hold last paint, do not hide ---
            // [TITAN-ORBIT] ShouldSkipShipEntityQueries is also true mid-combat when MEGA plow
            // Instantiates gem ghosts. SetVisible(false) here blinked the left-side list.
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
            {
                if (_panel != null &&
                    _panel.gameObject.activeSelf &&
                    (EcsGameBridge.HasLocalPlayerShip() || ShipDisplayPose.HasLocalPose))
                    return;

                SetVisible(false);
                return;
            }

            if (!EcsGameBridge.HasLocalPlayerShip())
            {
                BulletBankSelection.Clear();
                SetVisible(false);
                return;
            }

            if (!TryReadRows(out int rowCount, out int selectedBank, out bool healLocked))
            {
                SetVisible(false);
                return;
            }

            SetVisible(true);
            Paint(rowCount, selectedBank, healLocked);
            UpdateTip(rowCount);
        }

        /// <summary>
        /// Reads owned / catalog rows and the live fire bank from the client-world local ship.
        /// </summary>
        /// <param name="rowCount">How many <see cref="_rowScratch"/> slots are valid.</param>
        /// <param name="selectedBank">Ghosted fire index (heal bank when heal mode is firing).</param>
        /// <param name="healLocked">True when Production heal mode ignores clicks (same as B).</param>
        /// <returns>True when at least one tile should paint.</returns>
        bool TryReadRows(out int rowCount, out int selectedBank, out bool healLocked)
        {
            rowCount = 0;
            selectedBank = 0;
            healLocked = false;

            var world = EcsGameBridge.ClientWorld;
            if (world == null || !world.IsCreated)
                return false;

            if (!EcsGameBridge.TryGetLocalShipEntityOnWorld(world, out Entity ship) ||
                ship == Entity.Null)
                return false;

            var em = world.EntityManager;
            rowCount = BulletBankOwnership.CollectVisibleBankRows(em, ship, _rowScratch);
            if (rowCount <= 0)
                return false;

            if (em.HasComponent<ShipLoadoutState>(ship))
            {
                var loadout = em.GetComponentData<ShipLoadoutState>(ship);
                selectedBank = BulletBankFireResolve.ResolveFireBankIndex(in loadout);
                healLocked = loadout.HealingBulletsActive && !TitanOrbitDebugFlags.CycleAllBulletBanks;
            }

            return true;
        }

        /// <summary>
        /// Stacks compact tiles for the current visible set, docks under rockets, and
        /// enables scroll only when Test cycle-all would cover Space Brakes.
        /// </summary>
        void Paint(int rowCount, int selectedBank, bool healLocked)
        {
            bool cycleAll = TitanOrbitDebugFlags.CycleAllBulletBanks;
            if (cycleAll != _lastCycleAll)
                _lastCycleAll = cycleAll;

            _paintedCount = 0;

            // --- Caret ---
            // [TITAN-ORBIT] B / click latch an optimistic bank so this strip moves on
            // the same Unity frame. Heal / Test can still fire a bank that is not in
            // this owned list — park on the first row (Titan Bullets, or the family
            // gun) so a tile stays live.
            int caretBank = BulletBankSelection.ResolveCaretBank(selectedBank);
            bool caretInList = false;
            for (int i = 0; i < rowCount; i++)
            {
                if (_rowScratch[i].BankIndex == selectedBank)
                {
                    caretInList = true;
                    break;
                }
            }

            if (!caretInList && rowCount > 0)
                caretBank = _rowScratch[0].BankIndex;

            for (int i = 0; i < _tiles.Length; i++)
            {
                if (i >= rowCount)
                {
                    HideTile(_tiles[i]);
                    continue;
                }

                VisibleBankRow row = _rowScratch[i];
                bool isSelected = row.BankIndex == caretBank;
                PaintTile(_tiles[i], i, row, isSelected, healLocked, cycleAll);
                _paintedBanks[i] = row.BankIndex;
                _paintedCount++;
            }

            // --- Panel size ---
            // Owned list is short (hull + purchases). Scroll stays off unless the
            // loadout grows past the tile pool.
            float tilesHeight = rowCount <= 0
                ? 0f
                : rowCount * TileHeight + (rowCount - 1) * TileGap;
            float contentHeight = HeaderHeight + tilesHeight + PanelPad * 2f;
            ApplyDock(contentHeight);
        }

        /// <summary>
        /// Parks this strip under the rocket column, or under the ship stats when that
        /// column is hidden. Space Brakes docks under whatever height we settle on.
        /// </summary>
        /// <param name="contentHeight">Full stacked-tile height including panel pad.</param>
        void ApplyDock(float contentHeight)
        {
            if (_panel == null)
                return;

            float minHeight = HeaderHeight + TileHeight + PanelPad * 2f;
            bool rocketsVisible = false;
            float dockBottom = 0f;

            // Execution order 66220 runs after RocketLoadoutHUD (66200), so this
            // measurement already includes this frame's rocket / mine row count.
            bool stacked = RocketLoadoutHUD.TryGetOverlayDockBottomY(out dockBottom, out rocketsVisible) &&
                           rocketsVisible;
            // Under rockets when that glass is up; otherwise the home slot under ship stats.
            RocketLoadoutHUD.PlaceInLeftColumn(_panel, stacked, dockBottom, DockGap);

            float panelHeight = Mathf.Max(minHeight, contentHeight);
            _panel.sizeDelta = new Vector2(PanelWidth, panelHeight);
        }

        /// <summary>
        /// Fills one fire-type button with the bullet-type word (LASERBOLT) and the
        /// B / HEAL / TEST hint on the live row — same caret language as rockets.
        /// </summary>
        void PaintTile(
            BankTile tile,
            int row,
            VisibleBankRow data,
            bool isSelected,
            bool healLocked,
            bool cycleAll)
        {
            if (tile == null || tile.Root == null)
                return;

            tile.Root.SetActive(true);
            tile.Rect.sizeDelta = new Vector2(TileWidth, TileHeight);
            tile.Rect.anchoredPosition = new Vector2(
                PanelPad,
                -PanelPad - HeaderHeight - row * (TileHeight + TileGap));

            string category = ResolveCategoryName(data.BankIndex);
            bool unowned = cycleAll && !data.IsOwned;

            // Uppercase type word fills the button. No family caption under it.
            tile.KindLabel.text = string.IsNullOrEmpty(category)
                ? "BANK " + data.BankIndex.ToString(CultureInfo.InvariantCulture)
                : category.ToUpperInvariant();

            if (isSelected)
                tile.KindLabel.color = CaptionSelected;
            else if (unowned)
                tile.KindLabel.color = CaptionUnowned;
            else
                tile.KindLabel.color = CaptionDim;

            PaintHint(tile, isSelected, healLocked, unowned);

            tile.Background.color = isSelected ? RowSelected : RowIdle;
            if (tile.Caret != null)
                tile.Caret.enabled = isSelected;
            if (tile.Outline != null)
                tile.Outline.enabled = isSelected;
            if (tile.Button != null)
                tile.Button.interactable = !healLocked;
        }

        /// <summary>
        /// Hotkey hint only on the live type, like Q on the selected rocket row.
        /// Unfocused owned rows stay quiet. Unowned Test rows keep a TEST tag.
        /// </summary>
        static void PaintHint(BankTile tile, bool isSelected, bool healLocked, bool unowned)
        {
            if (tile?.HintLabel == null)
                return;

            TextMeshProUGUI label = tile.HintLabel;
            bool showChip = false;
            Color chip = KeycapIdle;

            if (healLocked && isSelected)
            {
                label.text = "HEAL";
                label.color = HealColor;
                showChip = true;
                chip = KeycapFill;
            }
            else if (isSelected)
            {
                label.text = "B";
                label.color = ReadyColor;
                showChip = true;
                chip = KeycapFill;
            }
            else if (unowned)
            {
                label.text = "TEST";
                label.color = TestColor;
                showChip = true;
                chip = KeycapIdle;
            }
            else
            {
                label.text = string.Empty;
            }

            if (tile.HintChip != null)
            {
                tile.HintChip.enabled = showChip;
                tile.HintChip.color = chip;
                var chipRt = tile.HintChip.rectTransform;
                bool wide = label.text != null && label.text.Length > 1;
                chipRt.sizeDelta = new Vector2(wide ? 26f : 16f, 12f);
            }
        }

        /// <summary>Category name from the VFX bank (Laserbolt, Plasma, …).</summary>
        string ResolveCategoryName(int bankIndex)
        {
            if (_bank == null)
                _bank = BulletVfxBank.LoadDefault();
            if (_bank == null)
                return "Bank " + bankIndex.ToString(CultureInfo.InvariantCulture);
            string name = _bank.GetCategoryName(bankIndex);
            return string.IsNullOrEmpty(name)
                ? "Bank " + bankIndex.ToString(CultureInfo.InvariantCulture)
                : name;
        }

        /// <summary>Turns a spare row off so unused MaxRows slots do not show empty chrome.</summary>
        static void HideTile(BankTile tile)
        {
            if (tile == null || tile.Root == null)
                return;

            tile.Root.SetActive(false);
            if (tile.Outline != null)
                tile.Outline.enabled = false;
            if (tile.Caret != null)
                tile.Caret.enabled = false;
        }

        /// <summary>True while the scene Main Menu panel is up (Play / Join Game).</summary>
        bool IsMainMenuShowing()
        {
            if (_mainMenuPanel == null)
                _mainMenuPanel = GameObject.Find("MainMenuPanel");
            return _mainMenuPanel != null && _mainMenuPanel.activeInHierarchy;
        }

        /// <summary>
        /// Shows or hides the fire-type panel only. Never disables the Canvas — Orbit Menu
        /// must not share a disabled overlay.
        /// </summary>
        void SetVisible(bool visible)
        {
            if (_canvas != null)
                _canvas.enabled = true;
            if (_panel != null)
                _panel.gameObject.SetActive(visible);
            // The card is not a child of the panel, so it has to be closed on its own.
            if (!visible)
                HideTip();
        }

        /// <summary>
        /// Click a row to fire that bank. Production heal mode ignores clicks (same as B).
        /// The server still validates ownership / cycle-all before writing the ghost field.
        /// </summary>
        void OnRowClicked(int hudIndex)
        {
            if (MoonOrbitClientState.IsOrbitMenuVisible)
                return;
            if (PlanetaryDefenseTurretClientState.IsControlling)
                return;
            if (hudIndex < 0 || hudIndex >= _paintedCount)
                return;

            int bankIndex = _paintedBanks[hudIndex];
            if (bankIndex < 0)
                return;

            // Production heal locks B — do not send a set that the cycle system will ignore.
            if (!TitanOrbitDebugFlags.CycleAllBulletBanks &&
                EcsGameBridge.TryGetLocalShipLoadout(out ShipLoadoutState loadout) &&
                loadout.HealingBulletsActive)
                return;

            BulletBankSelection.Request(bankIndex);
        }

        // --------------------------------------------------------------------------
        // Rollover card
        // --------------------------------------------------------------------------

        /// <summary>
        /// Pointer entered a tile. <see cref="UpdateTip"/> opens the card once it has rested
        /// long enough. Called by <see cref="BulletTypeHoverZone"/>.
        /// </summary>
        internal void SetHoveredRow(int row)
        {
            float now = Time.unscaledTime;
            // Sliding from tile to tile is one hover, so only a fresh arrival restarts the wait.
            if (_hoveredRow < 0 && now - _lastHoveredAt > TipLinger)
                _hoverStartedAt = now;
            _hoveredRow = row;
            _lastHoveredAt = now;
        }

        /// <summary>
        /// Pointer left a tile. Ignored when it is already on another one, because the two
        /// events can arrive in either order.
        /// </summary>
        internal void ClearHoveredRow(int row)
        {
            if (_hoveredRow == row)
                _hoveredRow = -1;
        }

        /// <summary>
        /// Opens, refreshes, moves, or closes the rollover card. Runs every frame after
        /// <see cref="Paint"/>, so <see cref="_rowScratch"/> already holds this frame's tiles.
        /// </summary>
        /// <param name="rowCount">How many tiles are showing.</param>
        void UpdateTip(int rowCount)
        {
            float now = Time.unscaledTime;
            bool open = _tip.Root != null && _tip.Root.activeSelf;
            bool hovering = _hoveredRow >= 0 && _hoveredRow < rowCount;

            // --- Pointer is off the tiles ---
            if (!hovering)
            {
                if (open && now - _lastHoveredAt > TipLinger)
                    HideTip();
                return;
            }

            _lastHoveredAt = now;
            if (!open && now - _hoverStartedAt < TipOpenDelay)
                return;

            // --- Text ---
            // Rebuilt for a new tile, and now and then while open so a level up or a new
            // weapon shows without moving the mouse.
            VisibleBankRow row = _rowScratch[_hoveredRow];
            if ((!open || row.BankIndex != _tipBank || now >= _tipNextRefreshAt) && !FillTip(in row))
                return;

            PlaceTip(_tiles[_hoveredRow].Rect);
        }

        /// <summary>
        /// Writes one bullet type onto the card and sizes the card to the text.
        /// </summary>
        /// <returns>False when the local ship is not ready, and the card stays as it was.</returns>
        bool FillTip(in VisibleBankRow row)
        {
            var world = EcsGameBridge.ClientWorld;
            if (world == null || !world.IsCreated ||
                !EcsGameBridge.TryGetLocalShipEntityOnWorld(world, out Entity ship) ||
                ship == Entity.Null)
                return false;

            string text = BulletTypeTipCopy.Build(world.EntityManager, ship, in row);
            _tipNextRefreshAt = Time.unscaledTime + TipRefreshSeconds;

            EnsureTip();
            bool open = _tip.Root.activeSelf;
            if (open && row.BankIndex == _tipBank && text == _tipText)
                return true;

            _tipBank = row.BankIndex;
            _tipText = text;
            if (!open)
                _tip.Root.SetActive(true);
            _tip.CaptionLabel.text = ResolveCategoryName(row.BankIndex).ToUpperInvariant();
            _tip.BodyLabel.text = text;

            // --- Size ---
            // [UNITY] The body stretches inside the card, so its offsets are the side padding.
            RectTransform body = _tip.BodyLabel.rectTransform;
            float width = _tip.RootRect.sizeDelta.x;
            float textWidth = width - body.offsetMin.x + body.offsetMax.x;
            float textHeight = _tip.BodyLabel.GetPreferredValues(text, textWidth, 0f).y;
            _tip.RootRect.sizeDelta = new Vector2(width, textHeight + _tip.ExtraHeightPadding);
            return true;
        }

        /// <summary>
        /// Puts the card beside a tile, top edges level. A card that would run off the bottom
        /// slides up until it fits.
        /// </summary>
        /// <param name="tile">Hovered tile. It and the panel both measure from their top left.</param>
        void PlaceTip(RectTransform tile)
        {
            float screenHeight = ((RectTransform)_canvas.transform).rect.height;
            float height = _tip.RootRect.sizeDelta.y;

            float y = _panel.anchoredPosition.y + tile.anchoredPosition.y;
            y = Mathf.Max(y, height + TipScreenMargin - screenHeight);
            // Last, so a card taller than the screen still shows its first lines.
            y = Mathf.Min(y, -TipScreenMargin);

            _tip.RootRect.anchoredPosition = new Vector2(
                _panel.anchoredPosition.x + PanelWidth + TipGap, y);
        }

        /// <summary>Closes the card. Safe to call when it was never built.</summary>
        void HideTip()
        {
            if (_tip.Root != null && _tip.Root.activeSelf)
                _tip.Root.SetActive(false);
        }

        /// <summary>
        /// Builds the card once, in the shared <see cref="ShipStatTooltipChrome"/> style.
        /// Nothing on it takes raycasts, so it never blocks a click or steals the hover.
        /// </summary>
        void EnsureTip()
        {
            if (_tip.Root != null)
                return;

            // --- Own draw layer ---
            // [UNITY] overrideSorting only sticks on an active object, so the layer lives on
            // this always-on host and only the card inside it is switched on and off.
            var hostGo = new GameObject("TipLayer", typeof(RectTransform), typeof(Canvas));
            hostGo.transform.SetParent(transform, false);
            Stretch(hostGo.GetComponent<RectTransform>());
            var layer = hostGo.GetComponent<Canvas>();
            layer.overrideSorting = true;
            layer.sortingOrder = TipSortingOrder;
            // [UNITY] A nested canvas starts without these, and TextMeshPro text needs them.
            layer.additionalShaderChannels =
                AdditionalCanvasShaderChannels.TexCoord1
                | AdditionalCanvasShaderChannels.Normal
                | AdditionalCanvasShaderChannels.Tangent;

            // --- Card ---
            // Phones show this overlay smaller, so the text gets a little more size there.
            float scale = TitanOrbitTouchPlay.IsActive ? 1.3f : 1.1f;
            _tip = ShipStatTooltipChrome.Build(
                "BulletTypeTip", hostGo.transform, "WEAPONS", TipWidth * scale, 160f, scale);
            ShipStatTooltipChrome.ApplyAccent(in _tip, ShipAbilityCategoryColors.GetPowerBreakdownStatColorForHud(0));

            // Measured from the top left, like the strip itself.
            _tip.RootRect.anchorMin = new Vector2(0f, 1f);
            _tip.RootRect.anchorMax = new Vector2(0f, 1f);
            _tip.RootRect.pivot = new Vector2(0f, 1f);
        }

        /// <summary>
        /// Builds dark-glass canvas and a pool of tappable fire-type buttons parented
        /// to the panel (same as rockets). A Mask + Color.clear viewport used to hide
        /// every tile. Starts under the ship stats; LateUpdate docks under rockets.
        /// </summary>
        void BuildUi()
        {
            _canvas = gameObject.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 80;
            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            gameObject.AddComponent<GraphicRaycaster>();

            var panelGo = new GameObject("Panel", typeof(RectTransform), typeof(Image));
            panelGo.transform.SetParent(transform, false);
            _panel = panelGo.GetComponent<RectTransform>();
            RocketLoadoutHUD.PlaceInLeftColumn(_panel, false, 0f, 0f);
            _panel.sizeDelta = new Vector2(PanelWidth, TileHeight + PanelPad * 2f);
            var bg = panelGo.GetComponent<Image>();
            bg.color = FillColor;
            bg.raycastTarget = true;

            var accentGo = new GameObject("Accent", typeof(RectTransform), typeof(Image));
            accentGo.transform.SetParent(_panel, false);
            var accentRt = accentGo.GetComponent<RectTransform>();
            accentRt.anchorMin = new Vector2(0f, 0f);
            accentRt.anchorMax = new Vector2(0f, 1f);
            accentRt.pivot = new Vector2(0f, 0.5f);
            accentRt.sizeDelta = new Vector2(3f, 0f);
            accentRt.anchoredPosition = Vector2.zero;
            accentGo.GetComponent<Image>().color = ShipAbilityCategoryColors.GetPowerBreakdownStatColorForHud(0);
            accentGo.GetComponent<Image>().raycastTarget = false;

            var header = CreateLabel(_panel, "Header", "WEAPONS", 7.5f, HeaderColor, TextAlignmentOptions.Left);
            var headerRt = header.rectTransform;
            headerRt.anchorMin = new Vector2(0f, 1f);
            headerRt.anchorMax = new Vector2(1f, 1f);
            headerRt.pivot = new Vector2(0.5f, 1f);
            headerRt.anchoredPosition = new Vector2(0f, -2f);
            headerRt.sizeDelta = new Vector2(-16f, HeaderHeight);
            header.characterSpacing = 2.4f;

            var ruleGo = new GameObject("HeaderRule", typeof(RectTransform), typeof(Image));
            ruleGo.transform.SetParent(_panel, false);
            var ruleRt = ruleGo.GetComponent<RectTransform>();
            ruleRt.anchorMin = new Vector2(0f, 1f);
            ruleRt.anchorMax = new Vector2(1f, 1f);
            ruleRt.pivot = new Vector2(0.5f, 1f);
            ruleRt.anchoredPosition = new Vector2(0f, -HeaderHeight);
            ruleRt.sizeDelta = new Vector2(-16f, 1f);
            var ruleImg = ruleGo.GetComponent<Image>();
            ruleImg.color = RuleColor;
            ruleImg.raycastTarget = false;

            for (int i = 0; i < MaxRows; i++)
                _tiles[i] = BuildTile(_panel, i);
        }

        /// <summary>
        /// Builds one fire-type button: bullet-type word and the B/HEAL/TEST hint.
        /// </summary>
        /// <param name="parent">Dark panel that holds the stacked list.</param>
        /// <param name="index">Pool index and click identity (0..MaxRows-1).</param>
        BankTile BuildTile(RectTransform parent, int index)
        {
            int captured = index;
            var tile = new BankTile();

            var rowGo = new GameObject($"Tile{index}", typeof(RectTransform), typeof(Image), typeof(Button));
            rowGo.transform.SetParent(parent, false);
            var rt = rowGo.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(PanelPad, -PanelPad - HeaderHeight - index * (TileHeight + TileGap));
            rt.sizeDelta = new Vector2(TileWidth, TileHeight);
            var img = rowGo.GetComponent<Image>();
            img.color = RowIdle;
            var btn = rowGo.GetComponent<Button>();
            btn.transition = Selectable.Transition.None;
            btn.onClick.AddListener(() => OnRowClicked(captured));

            // Rollover card. The zone only reports the pointer; UpdateTip does the rest.
            var hoverZone = rowGo.AddComponent<BulletTypeHoverZone>();
            hoverZone.RowIndex = index;
            hoverZone.Owner = this;

            tile.Root = rowGo;
            tile.Rect = rt;
            tile.Button = btn;
            tile.Background = img;
            tile.Outline = AddFocusOutline(rowGo);

            var caretGo = new GameObject("Caret", typeof(RectTransform), typeof(Image));
            caretGo.transform.SetParent(rt, false);
            var caretRt = caretGo.GetComponent<RectTransform>();
            caretRt.anchorMin = new Vector2(0f, 0f);
            caretRt.anchorMax = new Vector2(0f, 1f);
            caretRt.pivot = new Vector2(0f, 0.5f);
            caretRt.sizeDelta = new Vector2(3f, 0f);
            caretRt.anchoredPosition = Vector2.zero;
            var caretImg = caretGo.GetComponent<Image>();
            caretImg.color = CaretColor;
            caretImg.raycastTarget = false;
            caretImg.enabled = false;
            tile.Caret = caretImg;

            // The type word fills the short row. The B keycap sits on the right
            // so LASERBOLT does not run into the bind.
            var kind = CreateLabel(rt, "Kind", "LASERBOLT", 9.5f, CaptionSelected, TextAlignmentOptions.MidlineLeft);
            var kindRt = kind.rectTransform;
            kindRt.anchorMin = Vector2.zero;
            kindRt.anchorMax = Vector2.one;
            kindRt.pivot = new Vector2(0f, 0.5f);
            kindRt.offsetMin = new Vector2(8f, 0f);
            kindRt.offsetMax = new Vector2(-30f, 0f);
            kind.characterSpacing = 0.4f;
            tile.KindLabel = kind;

            var chipGo = new GameObject("HintChip", typeof(RectTransform), typeof(Image));
            chipGo.transform.SetParent(rt, false);
            var chipRt = chipGo.GetComponent<RectTransform>();
            chipRt.anchorMin = new Vector2(1f, 0.5f);
            chipRt.anchorMax = new Vector2(1f, 0.5f);
            chipRt.pivot = new Vector2(1f, 0.5f);
            chipRt.anchoredPosition = new Vector2(-4f, 0f);
            chipRt.sizeDelta = new Vector2(16f, 12f);
            var chipImg = chipGo.GetComponent<Image>();
            chipImg.color = KeycapFill;
            chipImg.raycastTarget = false;
            chipImg.enabled = false;
            tile.HintChip = chipImg;

            var hint = CreateLabel(chipRt, "Hint", "B", 8f, ReadyColor, TextAlignmentOptions.Center);
            Stretch(hint.rectTransform);
            hint.characterSpacing = 0f;
            tile.HintLabel = hint;

            rowGo.SetActive(false);
            return tile;
        }

        /// <summary>
        /// Cyan edge around the live tile so B / click have a clear caret beyond the fill tint.
        /// </summary>
        static Outline AddFocusOutline(GameObject rowGo)
        {
            var outline = rowGo.AddComponent<Outline>();
            outline.effectColor = CaretColor;
            outline.effectDistance = new Vector2(1f, -1f);
            outline.useGraphicAlpha = false;
            outline.enabled = false;
            return outline;
        }

        /// <summary>Creates a TMP label under <paramref name="parent"/>.</summary>
        static TextMeshProUGUI CreateLabel(
            Transform parent,
            string name,
            string text,
            float size,
            Color color,
            TextAlignmentOptions align)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.sizeDelta = new Vector2(-16f, 18f);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.fontSize = size;
            tmp.color = color;
            tmp.alignment = align;
            tmp.raycastTarget = false;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            tmp.fontSizeMin = 6f;
            tmp.outlineWidth = 0.18f;
            tmp.outlineColor = LabelOutline;
            ApplyHudFont(tmp);
            return tmp;
        }

        /// <summary>Fills the parent rect so the B glyph sits in the keycap.</summary>
        static void Stretch(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }

        /// <summary>Prefers Shift Rajdhani so this strip matches tooltip / orbit chrome.</summary>
        static void ApplyHudFont(TextMeshProUGUI tmp)
        {
            if (tmp == null)
                return;
            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            if (font != null)
                tmp.font = font;
        }
    }
}
