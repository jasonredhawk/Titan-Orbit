using System;
using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.Input;
using TitanOrbit.NetCode;
using TitanOrbit.Services;
using TitanOrbit.Shared;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Comms matrix: tap C to open a three-word sentence (who, verb, where). The center
    /// row of a vertical wheel is the word being chosen; the list scrolls and the sentence
    /// slides so that slot stays in the middle. Free players send the who word. One ad
    /// unlocks the verb and the place. A quick social row sends Yes / No / GG on its own.
    /// RECENT keeps ten sentences. Keys 1–9 and 0 send them. The expanded minimap sits
    /// above the card and draws a temporary line as the sentence grows.
    /// <para>
    /// Commander words (Everyone, Form Up, …) stay locked until this ship holds a command
    /// seat. Enemy territory jams the card and the map. Client presentation only — sending
    /// goes through <see cref="ShipCommsRpcClient"/>. Paired with
    /// <see cref="ShipCommsBubblePresenter"/> and <see cref="ShipCommsClientState"/>.
    /// The wheel itself lives in <c>ShipCommsWheel.cs</c> (same class).
    /// </para>
    /// </summary>
    [DefaultExecutionOrder(66240)]
    public sealed partial class ShipCommsPanel : MonoBehaviour
    {
        /// <summary>
        /// Wide HUD button, not a square. World chips in <see cref="ShipCommsBubblePresenter"/>
        /// use these same pixel sizes so a word like NO PROBLEM fits on one line.
        /// </summary>
        public const float TileWidth = 100f;
        public const float TileHeight = 26f;
        public const float TileGap = 4f;
        public const int KeywordColumns = 5;

        /// <summary>RECENT row is one-third smaller than the matrix; chips sit inside that row.</summary>
        const float RecentScale = 2f / 3f;
        const float RecentChipFit = 0.85f;
        const float RecentChipWidth = TileWidth * RecentScale * RecentChipFit;
        const float RecentChipHeight = TileHeight * RecentScale * RecentChipFit;
        const float RecentChipGap = TileGap * RecentScale;
        const float RecentChipFont = 6.5f;
        const float RecentRowPadLeft = 8f;
        const float RecentRowPadRight = 4f;
        /// <summary>Key caption (1–9, 0) on the left of each RECENT row.</summary>
        const float RecentKeyWidth = 18f;
        /// <summary>Docked full-map card above the sentence. The circle inside is about 240px.</summary>
        const float MinimapDockSize = 280f;
        const float RecentColWidth =
            RecentRowPadLeft
            + RecentKeyWidth
            + ShipCommsKeywordCatalog.ComposeMaxLength * RecentChipWidth
            + (ShipCommsKeywordCatalog.ComposeMaxLength - 1) * RecentChipGap
            + RecentRowPadRight;
        const float RootGap = 10f;
        /// <summary>Keeps the docked map circle inside the chrome instead of kissing the card edge.</summary>
        const float MinimapCircleInset = 20f;
        const float HeaderHeight = 26f;
        /// <summary>ALL pill. TEAM grows to <see cref="AudienceTeamToggleWidth"/> so TEAM COMMANDER fits.</summary>
        const float AudienceToggleWidth = 48f;
        /// <summary>TEAM / TEAM COMMANDER pill — wide enough for the commander caption on one line.</summary>
        const float AudienceTeamToggleWidth = 116f;
        const float AudienceToggleGap = 4f;
        const float BannerHeight = 14f;
        /// <summary>Top-level TACTICAL / SUBJECT rail — same role as the old section titles.</summary>
        const float SectionBannerHeight = 15f;
        /// <summary>Slim telemetry caption for STRIKE / WHO / GEAR rows (not a second banner).</summary>
        const float ThemeCaptionHeight = 8f;
        const float SectionGap = 6f;
        /// <summary>Tight gap between themed 5-wide rows in the same family (STRIKE→HOLD).</summary>
        const float ThemeRowGap = 3f;
        /// <summary>Air after a family (verbs → nouns) before the next section rail.</summary>
        const float FamilyGap = 8f;
        const float PanelPad = 12f;
        /// <summary>
        /// Margin inside the compose bay, around the who / verb / where slots.
        /// Horizontal pad hangs into the card padding and the gap before RECENT
        /// so the keyword grid below stays column-aligned. Vertical pad is what
        /// makes the bay taller than one chip row.
        /// </summary>
        const float PreviewWellPadX = 5f;
        const float PreviewWellPadY = 6f;
        const float PreviewWellHeight = TileHeight + PreviewWellPadY * 2f;
        const float RecentRowHeight = TileHeight * RecentScale;
        /// <summary>SEND / CLOSE row hung under the card when the matrix was opened from the button.</summary>
        const float PinnedActionHeight = 28f;
        const float PinnedCloseWidth = 72f;
        const float PinnedSendWidth = 96f;
        const float PinnedActionGap = 6f;

        static readonly Color FillColor = new Color(0.012f, 0.016f, 0.028f, 1f);
        static readonly Color CaptionPlateColor = new Color(0.018f, 0.028f, 0.045f, 1f);
        static readonly Color FrameTint = new Color(0.22f, 0.32f, 0.45f, 0.55f);
        static readonly Color CaptionTextColor = new Color(0.62f, 0.78f, 0.95f, 0.92f);
        static readonly Color BodyTextColor = new Color(0.88f, 0.92f, 0.98f, 1f);
        static readonly Color AccentColor = new Color(0.35f, 0.72f, 0.95f, 0.95f);
        static readonly Color BracketColor = new Color(0.35f, 0.55f, 0.75f, 0.55f);
        static readonly Color TileIdle = new Color(0.03f, 0.05f, 0.09f, 0.96f);
        static readonly Color TileSelected = new Color(0.05f, 0.12f, 0.22f, 0.98f);
        static readonly Color PreviewEmpty = new Color(0.02f, 0.04f, 0.07f, 0.92f);
        /// <summary>
        /// Compose bay plate. One flat navy band behind the sentence slots so the
        /// typing strip reads against the card void. No extra frame.
        /// </summary>
        static readonly Color PreviewWellFill = new Color(0.07f, 0.14f, 0.22f, 1f);
        /// <summary>Empty compose cell. Darker than the bay so each slot reads as a pocket in that band.</summary>
        static readonly Color PreviewSlotEmptyFill = new Color(0.015f, 0.03f, 0.05f, 1f);
        /// <summary>Slot index (1–5) on an empty cell.</summary>
        static readonly Color PreviewSlotIndex = new Color(0.74f, 0.88f, 1f, 0.95f);
        /// <summary>
        /// Dark glass under a chosen word. Mixed with that word's accent so the
        /// compose chip stays in the void palette and still reads as armed.
        /// </summary>
        static readonly Color PreviewArmedBase = new Color(0.035f, 0.07f, 0.12f, 1f);
        /// <summary>
        /// How far a filled compose chip moves from <see cref="PreviewArmedBase"/>
        /// toward its accent. High enough to separate it from an empty slot;
        /// low enough that the plate stays cockpit glass, not a light card.
        /// </summary>
        const float PreviewArmedWash = 0.46f;
        static readonly Color LabelOutline = new Color(0.02f, 0.04f, 0.08f, 0.85f);
        static readonly Color SeparatorColor = new Color(0.12f, 0.18f, 0.28f, 0.85f);
        static readonly Color TeamChannelColor = new Color(0.95f, 0.62f, 0.22f, 0.95f);
        /// <summary>Same white plate as world-chip All frames.</summary>
        static readonly Color AllChannelColor = new Color(1f, 1f, 1f, 0.92f);
        /// <summary>Command-deck brass — same gold as the leaderboard Command Deck.</summary>
        static readonly Color CommanderChannelColor = TeamCommanderRules.Gold;
        /// <summary>Near-void plate so a locked command tile does not read as a live chip.</summary>
        static readonly Color CommanderLockedFill = new Color(0.008f, 0.008f, 0.012f, 0.92f);
        /// <summary>
        /// Opaque void over a commander-gated RECENT row. Chips sit under this veil,
        /// so LOCK needs a solid plate or the gold stamp washes out on the sentence.
        /// </summary>
        static readonly Color CommanderLockedRecentVeil = new Color(0.008f, 0.008f, 0.012f, 0.97f);
        /// <summary>
        /// Bright command brass for the LOCK stamp. Close to
        /// <see cref="TeamCommanderRules.Gold"/> so gated tiles read at a glance,
        /// but not the live selected outline (that glow is still off while locked).
        /// </summary>
        static readonly Color CommanderLockedStamp = new Color(0.94f, 0.80f, 0.38f, 0.98f);
        /// <summary>Word under LOCK — low contrast so it cannot be mistaken for a pick.</summary>
        static readonly Color CommanderLockedWord = new Color(0.28f, 0.30f, 0.34f, 0.38f);
        /// <summary>Veil over a whole locked group so one ad reads as one lock, not a stamp per chip.</summary>
        static readonly Color AdGateVeil = new Color(0.010f, 0.012f, 0.020f, 0.82f);
        /// <summary>Amber plate for the single watch-ad CTA (same hue as the old AD stamp).</summary>
        static readonly Color AdGatePlate = new Color(0.07f, 0.045f, 0.018f, 0.96f);
        /// <summary>
        /// Quiet brass wash for granted keyword chips 4–5. Extra RECENT rows
        /// skip this fill and use <see cref="BonusPlateOutline"/> only.
        /// </summary>
        static readonly Color BonusPlateBg = new Color(0.038f, 0.036f, 0.032f, 0.94f);
        /// <summary>Thin muted brass frame — low alpha so it does not glow like command gold.</summary>
        static readonly Color BonusPlateOutline = new Color(0.56f, 0.48f, 0.34f, 0.38f);
        /// <summary>Empty extra-slot number (4 / 5) — warm caption, not bright gold leaf.</summary>
        static readonly Color BonusPlateTitle = new Color(0.72f, 0.68f, 0.54f, 0.88f);
        /// <summary>Dark veil over every compose button while flying in enemy fill.</summary>
        static readonly Color JamVeil = new Color(0.018f, 0.008f, 0.010f, 0.88f);
        /// <summary>Hostile red plate for the jam lock stamp (not command gold).</summary>
        static readonly Color JamPlate = new Color(0.08f, 0.018f, 0.022f, 0.96f);
        /// <summary>Lock caption — reads as jammed, not as a command-deck unlock.</summary>
        static readonly Color JamStamp = new Color(0.95f, 0.32f, 0.34f, 0.98f);

        /// <summary>Keyword bytes chosen this session, in sentence order (max 3).</summary>
        readonly List<byte> _sequence = new List<byte>(ShipCommsKeywordCatalog.ComposeMaxLength);

        readonly PreviewSlot[] _preview = new PreviewSlot[ShipCommsKeywordCatalog.ComposeMaxLength];
        /// <summary>
        /// RECENT rows built to fill the card. Allocated in <see cref="BuildUi"/> after
        /// the keyword grid sets the panel height — not a compile-time 10-slot rail.
        /// </summary>
        RecentSlot[] _recent = Array.Empty<RecentSlot>();

        Canvas _canvas;
        CanvasGroup _group;
        RectTransform _panel;
        PlayerInputHandler _input;
        Keyboard _cachedKeyboard;
        UnityEngine.Camera _playAimCamera;
        TextMeshProUGUI _headerSub;
        Image _allFill;
        Image _teamFill;
        Outline _allOutline;
        Outline _teamOutline;
        TextMeshProUGUI _allLabel;
        TextMeshProUGUI _teamLabel;
        bool _built;
        /// <summary>Live card. The left-column launcher calls <see cref="ToggleFromLauncher"/>.</summary>
        static ShipCommsPanel s_instance;
        RectTransform _pinnedActions;
        Button _sendButton;
        Image _sendFill;
        TextMeshProUGUI _sendLabel;
        Outline _sendOutline;
        /// <summary>Last SHOW we applied to the SEND / CLOSE row. Skips repeat paints.</summary>
        bool _pinnedActionsShown;
        /// <summary>Last armed state of SEND. False while the rail is empty or jammed.</summary>
        bool _sendArmed;
        RectTransform _minimapDock;
        RectTransform _minimapHost;
        float _overlayW;
        float _dockSize;
        bool _minimapDocked;

        /// <summary>Highlighted RECENT row while the matrix is open. -1 = none.</summary>
        int _recentCursor = -1;

        /// <summary>
        /// Last commander rank we painted while the matrix was open. Rank can flip mid-hold
        /// (a teammate deposits). We only rebuild audience / tiles / RECENT when
        /// this changes so LateUpdate does not recolor the card every frame.
        /// </summary>
        bool _lastPaintedLocalCommander;

        /// <summary>One plate over every RECENT row past the free three. Hidden after that unlock ad.</summary>
        UnlockGate _recentUnlockGate;
        /// <summary>Full-card lock while the local hull is in a non-friendly triangle.</summary>
        GameObject _jamOverlay;
        /// <summary>Same lock over the docked minimap so Here pings cannot be planted.</summary>
        GameObject _jamMinimapOverlay;
        /// <summary>Last painted jam visibility so LateUpdate does not SetActive every frame.</summary>
        bool _jamOverlayVisible;

        /// <summary>
        /// One of the three sentence chips (who, verb, where). The track slides so
        /// the active chip stays in the middle of the well.
        /// </summary>
        struct PreviewSlot
        {
            public Image Fill;
            public TextMeshProUGUI Label;
            public Outline Outline;
            public Button Button;
            /// <summary>Left ice rail. Lit only while this slot holds a chosen word.</summary>
            public Image Caret;
            /// <summary>Top ice rail. Same armed state as <see cref="Caret"/>.</summary>
            public Image TopRail;
        }

        /// <summary>
        /// One rewarded-ad plate over the paid RECENT rows. A click starts the
        /// single video that opens every row past the free three.
        /// </summary>
        sealed class UnlockGate
        {
            public GameObject Root;
            public Button Button;
        }

        /// <summary>One keyword chip inside a RECENT row.</summary>
        struct RecentChip
        {
            public Image Fill;
            public TextMeshProUGUI Label;
            public Outline Outline;
        }

        /// <summary>One saved sentence. The row shows the first three words and a number key.</summary>
        sealed class RecentSlot
        {
            public Image Fill;
            public Image Caret;
            public Outline Outline;
            public Button Button;
            /// <summary>
            /// Dark glass over the sentence chips while this machine is not a commander.
            /// Sits under <see cref="LockLabel"/> so the stamp has a readable plate.
            /// </summary>
            public Image LockVeil;
            /// <summary>Gold LOCK stamp over a command sentence while this machine is not a commander.</summary>
            public TextMeshProUGUI LockLabel;
            public TextMeshProUGUI KeyLabel;
            public readonly RecentChip[] Chips = new RecentChip[ShipCommsKeywordCatalog.ComposeMaxLength];
        }

        /// <summary>
        /// [UNITY] Creates the HUD once after the first scene load.
        /// Do not wrap this in <c>#if UNITY_SERVER</c> — the Editor Dedicated Server build
        /// target defines that symbol and would strip the panel in Play Mode. Use
        /// <see cref="TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation"/> instead
        /// (true in Editor, false only on a real headless binary).
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureExists()
        {
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;
            if (FindFirstObjectByType<ShipCommsPanel>() != null)
                return;

            var go = new GameObject(nameof(ShipCommsPanel));
            DontDestroyOnLoad(go);
            go.AddComponent<ShipCommsPanel>();
        }

        /// <summary>Builds the overlay once, then starts hidden.</summary>
        void Awake()
        {
            s_instance = this;
            // [TITAN-ORBIT] MPPM clones share one PlayerPrefs store — suffix the keys so
            // Player 2's All/Team choice and RECENT list do not overwrite Player 1.
            ShipCommsClientState.BindPrefsKey(
                TitanOrbitPlayModeUtility.GetInstancePlayerPrefsKey(ShipCommsClientState.TeamOnlyPrefsKey));
            ShipCommsHistory.BindPrefsKey(
                TitanOrbitPlayModeUtility.GetInstancePlayerPrefsKey(ShipCommsHistory.HistoryPrefsKey));
            BuildUi();
            SetOpen(false, clearSequence: true);
        }

        /// <summary>
        /// [UNITY] Domain Reload / scene teardown. Clear the shared fire-suppression flag
        /// so the next Play does not start with guns muted.
        /// </summary>
        void OnDestroy()
        {
            if (s_instance == this)
                s_instance = null;
            UndockMinimap();
            ShipCommsCalloutGraphics.ClearComposeDraft();
            HUDController.SetCommsMatrixObscuresHud(false);
            if (ShipCommsClientState.IsOpen)
                ShipCommsClientState.SetOpen(false);
        }

        /// <summary>
        /// Toggles the card on a C press. Enter and SEND transmit. Number keys send a
        /// RECENT row. Runs after <see cref="PlayerInputHandler"/> so
        /// <see cref="PlayerInputHandler.CommsPressed"/> is this frame's edge.
        /// </summary>
        void LateUpdate()
        {
            if (!_built)
                return;

            if (_input == null)
                _input = FindFirstObjectByType<PlayerInputHandler>();

            bool canUse = CanUseComms();
            bool pressed = IsCommsKeyPressed();

            // --- Cancel while blocked ---
            // Escape, orbit station, death, or the title screen must not leave a stuck overlay.
            if (ShipCommsClientState.IsOpen && (!canUse || InGameEscapeMenuController.IsOpen))
            {
                SetOpen(false, clearSequence: true);
                return;
            }

            if (pressed && canUse)
            {
                if (ShipCommsClientState.IsOpen)
                    SetOpen(false, clearSequence: true);
                else
                    OpenFresh();
            }

            if (!ShipCommsClientState.IsOpen)
            {
                // Recover a map left under the dock after a prior close that disabled it first.
                if (_minimapDocked)
                    UndockMinimap();
                return;
            }

            // Aim only matters while the matrix is up. Sampling Camera.main every
            // closed frame showed up as extra LateUpdate work.
            TrySamplePlayAim();
            EnsureCommanderLocksWhileOpen();
            bool jammed = ShipCommsRpcClient.IsLocalShipJammed();
            PaintJamLock(jammed);
            if (!jammed)
            {
                TryComposeHotkeys();
                if (ShipCommsClientState.ConsumeWaypointChipDirty())
                    EnsureMapPointChip();
            }

            TickWheelMotion();
            PaintPinnedActions();
        }

        /// <summary>
        /// Mouse-wheel delta this frame. Positive is scroll up. The word list uses it
        /// while the matrix is open. Returns false when the wheel did not move.
        /// </summary>
        static bool TryReadScrollY(out float scrollY)
        {
            scrollY = 0f;
#if ENABLE_INPUT_SYSTEM
            if (Mouse.current == null)
                return false;
            scrollY = Mouse.current.scroll.ReadValue().y;
#else
            scrollY = UnityEngine.Input.mouseScrollDelta.y;
#endif
            return Mathf.Abs(scrollY) > 0.01f;
        }

        /// <summary>
        /// Play-plane aim while the pointer is off the HUD. "You" / planet / asteroid
        /// resolve from this so a click on the tile does not unproject through the card.
        /// </summary>
        void TrySamplePlayAim()
        {
            if (EventSystem.current != null && EventSystem.current.IsPointerOverGameObject())
                return;

            if (_playAimCamera == null)
                _playAimCamera = UnityEngine.Camera.main;
            if (_input != null && _input.TryGetMouseWorldPosition(_playAimCamera, out Vector3 world))
                ShipCommsClientState.SetLastPlayAim(world);
        }

        /// <summary>
        /// True when this machine may open the matrix: in a match, flying, desktop, no
        /// blocking overlay. Mobile is v2 (no C key, no on-screen comms button yet).
        /// </summary>
        bool CanUseComms()
        {
            if (Application.isMobilePlatform)
                return false;
            if (ClientTeamFlowState.ShouldSuppressLocalPlayerControl())
                return false;
            if (!EcsGameBridge.IsNetworkInGame() || !EcsGameBridge.HasLocalPlayerShip())
                return false;
            if (HUDController.LocalPlayerDeathHidesHud)
                return false;
            if (MoonOrbitClientState.IsOrbitMenuVisible)
                return false;
            if (InGameEscapeMenuController.IsOpen)
                return false;
            if (DeathScreenController.IsShowing)
                return false;
            return true;
        }

        /// <summary>
        /// Left-column [C] COMMS MATRIX click. Opens a fresh sentence or closes the
        /// card without sending. Same toggle as the C key.
        /// </summary>
        public static void ToggleFromLauncher()
        {
            if (s_instance == null)
                return;
            s_instance.TogglePinned();
        }

        /// <summary>
        /// Button path. First click clears the rail and leaves the card up.
        /// Second click (or CLOSE) drops it without sending.
        /// </summary>
        void TogglePinned()
        {
            if (!_built || !CanUseComms())
                return;

            if (ShipCommsClientState.IsOpen)
            {
                SetOpen(false, clearSequence: true);
                return;
            }

            OpenFresh();
        }

        /// <summary>
        /// SEND under the card, and the Enter key. Empty and jammed sentences stay
        /// on the card so the player can still CLOSE or pick a word.
        /// </summary>
        void OnSendClicked()
        {
            if (!ShipCommsClientState.IsOpen)
                return;
            if (_sequence.Count < 1 || ShipCommsRpcClient.IsLocalShipJammed())
                return;

            TrySendSequence();
            SetOpen(false, clearSequence: true);
        }

        /// <summary>Sticky-session dismiss. Does not transmit the rail.</summary>
        void OnCloseClicked()
        {
            if (!ShipCommsClientState.IsOpen)
                return;
            SetOpen(false, clearSequence: true);
        }

        /// <summary>
        /// Shows or hides the card and publishes <see cref="ShipCommsClientState.IsOpen"/>
        /// so guns and the combat cursor yield to keyword clicks.
        /// </summary>
        void SetOpen(bool open, bool clearSequence)
        {
            bool wasOpen = ShipCommsClientState.IsOpen;
            if (clearSequence)
            {
                _sequence.Clear();
                _activeSlot = 0;
                _wheelFocus = 0;
                _wheelVisual = 0f;
                _recentCursor = -1;
                PaintSequence();
            }

            // Put the HUD map back before hiding the dock. The live minimap is a child of
            // the dock while C is held — SetActive(false) on the dock would disable it,
            // clear MinimapController.Instance, and skip the reparent.
            if (!open && wasOpen)
            {
                UndockMinimap();
                HUDController.SetCommsMatrixObscuresHud(false);
                ShipCommsCalloutGraphics.ClearComposeDraft();
                if (clearSequence)
                {
                    ShipCommsClientState.ClearPendingWaypoint();
                    ShipCommsClientState.ClearPendingYou();
                    ShipCommsClientState.ClearPendingUs();
                }
            }

            if (_group != null)
            {
                _group.alpha = open ? 1f : 0f;
                _group.blocksRaycasts = open;
                _group.interactable = open;
            }

            if (_panel != null)
                _panel.gameObject.SetActive(open);
            if (_minimapDock != null)
                _minimapDock.gameObject.SetActive(open);

            if (open && !wasOpen)
            {
                GrantOwnedAdUnlocks();
                _recentCursor = -1;
                PaintRecent();
                PaintAudience();
                PaintSequence();
                _lastPaintedLocalCommander = IsLocalCommander();
                ShipCommsClientState.ClearPendingWaypoint();
                ShipCommsClientState.ClearPendingYou();
                ShipCommsClientState.ClearPendingUs();
                HUDController.SetCommsMatrixObscuresHud(true);
                DockMinimap();
            }

            ShipCommsClientState.SetOpen(open);
            PaintPinnedActions();
        }

        /// <summary>
        /// Releases C, or the sticky SEND button: send 1–5 indices (and an optional
        /// minimap ping), paint an optimistic local bubble, then clear.
        /// </summary>
        void TrySendSequence()
        {
            // --- Enemy-territory jam ---
            // Overlay already blocks clicks. Release-C and SEND must not sneak a sentence out
            // if the hull crossed into enemy fill after the last paint.
            if (ShipCommsRpcClient.IsLocalShipJammed())
                return;

            // --- Channel ---
            // [TITAN-ORBIT] PlayerPrefs-backed All / Team toggle. The server re-checks
            // team and commander rank — this byte is a request, not a rank the client
            // can spoof. Command-deck words never leave this machine unless this
            // hold still has a living category title. Team + those words upgrades
            // to gold Commander chrome at send time (no CMDR tab).
            if (!IsLocalCommander())
                StripCommanderKeywordsFromSequence();
            bool usesCommanderWords = SequenceHasCommanderKeyword();
            ShipCommsChannel channel = TeamCommanderRules.ResolveDeliveryChannel(
                ShipCommsClientState.Channel, IsLocalCommander(), usesCommanderWords);

            int count = _sequence.Count;
            if (count < 1)
                return;

            int allowed = Mathf.Min(
                ShipCommsClientState.AllowedSequenceLength,
                ShipCommsKeywordCatalog.ComposeMaxLength);
            if (count > allowed)
                count = allowed;

            byte k0 = _sequence[0];
            byte k1 = count >= 2 ? _sequence[1] : (byte)0;
            byte k2 = count >= 3 ? _sequence[2] : (byte)0;
            byte k3 = count >= 4 ? _sequence[3] : (byte)0;
            byte k4 = count >= 5 ? _sequence[4] : (byte)0;
            byte teamOnly = (byte)channel;
            byte hasWaypoint = 0;
            float waypointX = 0f;
            float waypointZ = 0f;
            if (ShipCommsClientState.HasPendingWaypoint)
            {
                hasWaypoint = 1;
                Vector3 ping = ShipCommsClientState.PendingWaypoint;
                waypointX = ping.x;
                waypointZ = ping.z;
            }

            var payload = new ShipCommsInbox.Callout
            {
                NetworkId = EcsGameBridge.GetLocalNetworkId(),
                Count = (byte)count,
                K0 = k0,
                K1 = k1,
                K2 = k2,
                K3 = k3,
                K4 = k4,
                TeamOnly = teamOnly,
                HasWaypoint = hasWaypoint,
                WaypointX = waypointX,
                WaypointZ = waypointZ,
            };

            ShipCommsCalloutGraphics.BindResolvedTargets(ref payload);

            ShipCommsRpcClient.TrySend(payload);
            // Remember a player-picked Here ping only. Asteroid / planet re-resolve on reuse.
            byte persistPing = payload.FocusKind == ShipCommsInbox.FocusKind.MapPing
                ? payload.HasWaypoint
                : (byte)0;
            ShipCommsHistory.Record(
                (byte)count, k0, k1, k2, k3, k4,
                persistPing, payload.WaypointX, payload.WaypointZ);

            // --- Optimistic local chips ---
            // [TITAN-ORBIT] Enqueue through the ECS inbox (same path as the broadcast RPC)
            // so the speaker does not wait on round-trip. The echo replaces the same bubble.
            if (payload.NetworkId > 0)
                ShipCommsInbox.Enqueue(payload);

            ShipCommsClientState.ClearPendingWaypoint();
            ShipCommsClientState.ClearPendingYou();
            ShipCommsClientState.ClearPendingUs();
        }

        /// <summary>
        /// Locks the closest on-screen ship when the player clicks "You".
        /// [TITAN-ORBIT] No hull in the local view (or only the local ship) leaves
        /// You empty. A ship past the camera edge is not "You" even if it is the
        /// nearest body inside the select radius. Send must not rewrite an empty
        /// You as Me — "You Asteroid" then draws the rock only.
        /// </summary>
        void TryLockYouOnClick(byte index)
        {
            var catalog = ShipCommsKeywordCatalog.LoadDefault();
            if (!catalog.TryGetLabel(index, out string label)
                || !string.Equals(label, "You", System.StringComparison.OrdinalIgnoreCase))
                return;

            // Play-plane aim — the last world point under the pointer, not the HUD tile.
            Vector3 aim = ShipCommsClientState.HasLastPlayAim
                ? ShipCommsClientState.LastPlayAim
                : Vector3.zero;
            int localId = EcsGameBridge.GetLocalNetworkId();
            if (ShipCommsCalloutGraphics.TryResolveYou(aim, localId, out int youId)
                && youId > 0
                && youId != localId)
                ShipCommsClientState.SetPendingYou(youId);
            else
                ShipCommsClientState.ClearPendingYou();
        }

        /// <summary>
        /// Rings the speaker plus friendlies on the local camera when the player
        /// clicks "Us". [TITAN-ORBIT] Us always includes this hull. Other seats
        /// are teammates inside <see cref="ShipCommsCalloutGraphics.YouSelectRange"/>
        /// whose hulls are on screen — not far ships, and not the play-plane aim
        /// used by You.
        /// </summary>
        void TryLockUsOnClick(byte index)
        {
            var catalog = ShipCommsKeywordCatalog.LoadDefault();
            if (!catalog.TryGetLabel(index, out string label)
                || !string.Equals(label, "Us", System.StringComparison.OrdinalIgnoreCase))
                return;

            // Compose can open only while this machine has a local ship, so Me
            // is always a legal Us seat even when nobody else is nearby.
            ShipCommsClientState.SetPendingUs();
        }

        bool SequenceHasYou() => SequenceHasLabel("You");

        bool SequenceHasUs() => SequenceHasLabel("Us");

        bool SequenceHasHere() => SequenceHasLabel("Here");

        bool SequenceHasLabel(string label)
        {
            var catalog = ShipCommsKeywordCatalog.LoadDefault();
            for (int i = 0; i < _sequence.Count; i++)
            {
                if (catalog.TryGetLabel(_sequence[i], out string word)
                    && string.Equals(word, label, System.StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Clicking sentence slot N reopens that role and drops every word after it.
        /// A locked verb or place slot offers the keyword ad instead.
        /// </summary>
        void OnPreviewClicked(int slot)
        {
            if (!ShipCommsClientState.IsOpen)
                return;
            if (ShipCommsRpcClient.IsLocalShipJammed())
                return;
            if (slot < 0 || slot >= ShipCommsKeywordCatalog.ComposeMaxLength)
                return;

            if (slot >= ShipCommsClientState.AllowedSequenceLength)
            {
                _activeSlot = slot;
                _wheelFocus = 0;
                _wheelVisual = 0f;
                PaintSequence();
                TryUnlockNextSlot();
                return;
            }

            if (slot > _sequence.Count)
                return;

            if (slot == _sequence.Count)
            {
                _activeSlot = slot;
                _wheelFocus = 0;
                _wheelVisual = 0f;
                PaintSequence();
                return;
            }

            _sequence.RemoveRange(slot, _sequence.Count - slot);
            _activeSlot = slot;
            _wheelFocus = 0;
            _wheelVisual = 0f;
            if (!SequenceHasYou())
                ShipCommsClientState.ClearPendingYou();
            if (!SequenceHasUs())
                ShipCommsClientState.ClearPendingUs();
            if (!SequenceHasHere())
                ShipCommsClientState.ClearPendingWaypoint();
            PaintSequence();
            RebuildComposeDraft();
        }

        /// <summary>
        /// Loads a previous sentence into the 1/2/3 rail so the next send repeats it.
        /// Rows past the free first three sit under one unlock plate until that ad runs.
        /// A command sentence is ignored while this machine is not a commander — the
        /// row stays in history and the click is a no-op until rank returns.
        /// </summary>
        void OnRecentClicked(int index)
        {
            if (!ShipCommsClientState.IsOpen)
                return;
            if (ShipCommsRpcClient.IsLocalShipJammed())
                return;

            if (!ShipCommsClientState.IsRecentRowUnlocked(index))
            {
                TryUnlockRecentRows(index);
                return;
            }

            if (IsRecentCommanderLocked(index))
                return;

            ApplyRecentSentence(index);
        }

        /// <summary>
        /// Copies history slot <paramref name="index"/> onto the compose rail.
        /// Caller already checked that the row is unlocked and exists. Command
        /// sentences are refused while this machine is not a commander so we never
        /// silently turn "Everyone Attack Planet" into "Attack Planet".
        /// </summary>
        void ApplyRecentSentence(int index)
        {
            if (!ShipCommsHistory.TryGet(index, out ShipCommsHistory.Sentence sentence))
                return;

            // [TITAN-ORBIT] Keep the saved sentence intact. The RECENT row shows LOCK
            // until this player is a commander again.
            if (IsRecentCommanderLocked(index))
                return;

            _sequence.Clear();
            int allowed = Mathf.Min(
                ShipCommsClientState.AllowedSequenceLength,
                ShipCommsKeywordCatalog.ComposeMaxLength);
            _sequence.Add(sentence.K0);
            if (sentence.Count >= 2 && allowed >= 2)
                _sequence.Add(sentence.K1);
            if (sentence.Count >= 3 && allowed >= 3)
                _sequence.Add(sentence.K2);

            // Here pings replay the clicked map point. Asteroid / planet / You resolve
            // again from the speaker so "Asteroid" is a new closest rock.
            if (sentence.HasWaypoint != 0 && SequenceHasHere())
                ShipCommsClientState.SetPendingWaypoint(
                    new Vector3(sentence.WaypointX, 0f, sentence.WaypointZ));
            else
                ShipCommsClientState.ClearPendingWaypoint();

            ShipCommsClientState.ClearPendingYou();
            if (SequenceHasUs())
                ShipCommsClientState.SetPendingUs();
            else
                ShipCommsClientState.ClearPendingUs();
            ShipCommsClientState.ClearLastPlayAim();

            // Command-deck words stay on whichever All / Team pill is armed. The
            // seat itself unlocks them — we do not force a third channel.

            int cap = Mathf.Min(allowed, ShipCommsKeywordCatalog.ComposeMaxLength);
            _activeSlot = _sequence.Count < cap ? _sequence.Count : Mathf.Max(0, cap - 1);
            _wheelFocus = 0;
            _wheelVisual = 0f;

            _recentCursor = index;
            PaintAudience();
            PaintSequence();
            PaintRecent();
            RebuildComposeDraft();
        }

        /// <summary>
        /// Refreshes the who / verb / where chips and the word wheel.
        /// An empty chip shows its role (WHO, VERB, WHERE). A chosen word fills that
        /// cell. The verb and the place stay brass until the keyword ad.
        /// </summary>
        void PaintSequence()
        {
            RefreshWheelList();
            var catalog = ShipCommsKeywordCatalog.LoadDefault();

            int allowed = ShipCommsClientState.AllowedSequenceLength;
            for (int i = 0; i < _preview.Length; i++)
            {
                bool locked = i >= allowed;
                bool filled = i < _sequence.Count;
                string role = SlotRoleName(i);
                string label = role;
                if (filled && catalog.TryGetLabel(_sequence[i], out string word))
                {
                    label = word;
                    if (ShipCommsCalloutGraphics.TryResolvePendingHereDisplayLabel(word, out string planetName))
                        label = planetName;
                }

                PreviewSlot slot = _preview[i];
                // Slots 4–5 after the keyword ad (or Orbit Unlocked) — quiet brass until a word lands.
                bool bonusSlot = !locked && i >= ShipCommsKeywordCatalog.DefaultSequenceLength;
                bool armed = filled && !locked;
                Color previewFill = locked ? CaptionPlateColor : PreviewSlotEmptyFill;
                Color previewLabel = PreviewSlotIndex;
                Color previewAccent = AccentColor;
                if (filled)
                    ShipCommsCalloutGraphics.ResolveChipPaint(label, selected: true, out previewFill, out previewLabel, out previewAccent);

                // --- Armed compose chip ---
                // Empty cells stay dark pockets on the bay. A chosen word replaces
                // that fill with a wash of its own accent (team red, command gold,
                // action tint, or ice). The wash starts from a fixed navy base so a
                // faction word does not stack two tints.
                Color frame = previewAccent;
                if (armed)
                {
                    previewFill = Color.Lerp(PreviewArmedBase, previewAccent, PreviewArmedWash);
                    previewFill.a = 1f;
                    frame = Color.Lerp(previewAccent, Color.white, 0.30f);
                    frame.a = 1f;
                    previewLabel = Color.Lerp(BodyTextColor, previewAccent, 0.20f);
                    previewLabel.a = 1f;
                }
                else if (bonusSlot)
                {
                    previewFill = BonusPlateBg;
                }

                if (slot.Fill != null)
                    slot.Fill.color = previewFill;
                if (slot.Outline != null)
                {
                    if (armed)
                    {
                        slot.Outline.effectColor = frame;
                        slot.Outline.effectDistance = new Vector2(2f, -2f);
                        slot.Outline.enabled = true;
                    }
                    else if (bonusSlot)
                    {
                        // Empty extras keep a quiet brass edge so 4 and 5 stay readable.
                        slot.Outline.effectColor = BonusPlateOutline;
                        slot.Outline.effectDistance = new Vector2(1.1f, -1.1f);
                        slot.Outline.enabled = true;
                    }
                    else
                    {
                        slot.Outline.enabled = false;
                    }
                }
                if (slot.Caret != null)
                {
                    slot.Caret.color = frame;
                    slot.Caret.enabled = armed;
                }
                if (slot.TopRail != null)
                {
                    slot.TopRail.color = frame;
                    slot.TopRail.enabled = armed;
                }
                bool active = i == _activeSlot;
                if (slot.Label != null)
                {
                    slot.Label.text = filled && !locked ? label.ToUpperInvariant() : role;
                    if (!filled && locked)
                        slot.Label.color = BonusPlateTitle;
                    else if (!filled && active)
                        slot.Label.color = AccentColor;
                    else
                        slot.Label.color = !filled && bonusSlot ? BonusPlateTitle : previewLabel;
                    slot.Label.fontStyle = armed || active ? FontStyles.Bold : FontStyles.Normal;
                }

                if (!armed && active && slot.Outline != null)
                {
                    slot.Outline.effectColor = locked ? BonusPlateOutline : AccentColor;
                    slot.Outline.effectDistance = new Vector2(1.4f, -1.4f);
                    slot.Outline.enabled = true;
                }

                if (slot.Button != null)
                    slot.Button.interactable = true;
            }

            PaintWheel();
        }

        /// <summary>
        /// Fills the RECENT column from <see cref="ShipCommsHistory"/>. Rows past the
        /// free first three stay ghosted under one unlock plate until that video runs,
        /// then keep a brass outline only so they stay distinct from the free three.
        /// A filled row that used command-deck words is temporarily locked (opaque
        /// veil + LOCK stamp, same language as the command tiles) while this machine
        /// is not a commander. The sentence stays in history; we do not rewrite it.
        /// </summary>
        void PaintRecent()
        {
            var catalog = ShipCommsKeywordCatalog.LoadDefault();
            bool commanderLive = IsLocalCommander();
            for (int i = 0; i < _recent.Length; i++)
            {
                RecentSlot slot = _recent[i];
                if (slot == null)
                    continue;

                bool adLocked = !ShipCommsClientState.IsRecentRowUnlocked(i);
                bool hasSentence = ShipCommsHistory.TryGet(i, out ShipCommsHistory.Sentence sentence);
                bool filled = hasSentence;
                bool commanderLocked = !adLocked
                    && filled
                    && !commanderLive
                    && SentenceUsesCommanderKeyword(catalog, in sentence);
                bool selected = !adLocked && !commanderLocked && filled && i == _recentCursor;

                // --- Row plate ---
                // Ad-locked rows stay the caption plate under the veil. Command-gated
                // rows use an opaque void so LOCK does not sit on see-through chips.
                // Granted extras (past the free first three) keep the same navy fill
                // as the free rows — only a quiet brass outline marks them.
                bool bonusRow = !adLocked && i >= ShipCommsClientState.FreeRecentRows;
                if (slot.Fill != null)
                {
                    if (commanderLocked)
                        slot.Fill.color = CommanderLockedRecentVeil;
                    else if (adLocked)
                        slot.Fill.color = CaptionPlateColor;
                    else
                        slot.Fill.color = selected
                            ? Color.Lerp(TileSelected, AllChannelColor, 0.42f)
                            : (filled ? TileSelected : PreviewEmpty);
                }
                if (slot.Outline != null)
                {
                    if (bonusRow && !commanderLocked)
                    {
                        slot.Outline.effectColor = BonusPlateOutline;
                        slot.Outline.effectDistance = selected
                            ? new Vector2(1.6f, -1.6f)
                            : new Vector2(1.0f, -1.0f);
                        slot.Outline.enabled = true;
                    }
                    else
                    {
                        slot.Outline.effectColor = commanderLocked ? CommanderLockedStamp : AllChannelColor;
                        slot.Outline.effectDistance = selected ? new Vector2(2f, -2f) : new Vector2(0.8f, -0.8f);
                        slot.Outline.enabled = selected;
                    }
                }
                if (slot.Caret != null)
                {
                    slot.Caret.color = AllChannelColor;
                    slot.Caret.enabled = selected;
                }
                if (slot.Button != null)
                    slot.Button.interactable = !adLocked && !commanderLocked && filled;
                if (slot.LockVeil != null)
                {
                    slot.LockVeil.enabled = commanderLocked;
                    slot.LockVeil.color = CommanderLockedRecentVeil;
                }
                if (slot.LockLabel != null)
                {
                    slot.LockLabel.enabled = commanderLocked;
                    slot.LockLabel.text = commanderLocked ? "LOCK" : string.Empty;
                    slot.LockLabel.color = CommanderLockedStamp;
                }

                for (int c = 0; c < slot.Chips.Length; c++)
                {
                    bool on = filled && c < sentence.Count;
                    PaintRecentChip(
                        slot.Chips[c],
                        catalog,
                        on ? SentenceKeyword(in sentence, c) : (byte)0,
                        on,
                        ghost: adLocked || commanderLocked);
                }
            }

            PaintUnlockGate(
                _recentUnlockGate,
                !ShipCommsClientState.RecentRowsUnlocked
                    && _recent.Length > ShipCommsClientState.FreeRecentRows);
        }

        /// <summary>Paints one RECENT chip like a selected matrix / preview tile.</summary>
        /// <param name="ghost">True under the unlock veil so paid rows still preview the payoff.</param>
        static void PaintRecentChip(RecentChip chip, ShipCommsKeywordCatalog catalog, byte index, bool on, bool ghost)
        {
            if (chip.Fill != null)
                chip.Fill.gameObject.SetActive(on);
            if (!on)
                return;

            string label = catalog.TryGetLabel(index, out string word) ? word : "?";
            ShipCommsCalloutGraphics.ResolveChipPaint(label, selected: true, out Color fill, out Color body, out Color accent);
            if (ghost)
            {
                fill = Color.Lerp(fill, CaptionPlateColor, 0.55f);
                fill.a *= 0.55f;
                body = Color.Lerp(body, CaptionTextColor, 0.45f);
                body.a *= 0.55f;
                accent.a *= 0.35f;
            }

            if (chip.Fill != null)
                chip.Fill.color = fill;
            if (chip.Outline != null)
            {
                chip.Outline.effectColor = accent;
                chip.Outline.enabled = !ghost;
            }
            if (chip.Label != null)
            {
                chip.Label.text = label.ToUpperInvariant();
                chip.Label.color = body;
            }
        }

        static byte SentenceKeyword(in ShipCommsHistory.Sentence sentence, int slot)
        {
            switch (slot)
            {
                case 0: return sentence.K0;
                case 1: return sentence.K1;
                case 2: return sentence.K2;
                case 3: return sentence.K3;
                case 4: return sentence.K4;
                default: return 0;
            }
        }

        /// <summary>
        /// Builds the card: title, sliding sentence, word wheel, social row, and ten
        /// RECENT rows beside the wheel. The minimap dock is a sibling above the card.
        /// </summary>
        void BuildUi()
        {
            _canvas = gameObject.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 150;
            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            gameObject.AddComponent<GraphicRaycaster>();

            _group = gameObject.AddComponent<CanvasGroup>();
            _group.alpha = 0f;
            _group.blocksRaycasts = false;
            _group.interactable = false;

            BuildRoleLists();

            // Ten rows, not "however many fit". Keys 1–9 and 0 map onto them.
            const int recentRows = 10;
            ShipCommsHistory.BindCapacity(recentRows);
            _recent = new RecentSlot[recentRows];

            float innerW = WheelWidth + RootGap + RecentColWidth;
            float wheelH = WheelRowCount * WheelStride;
            float socialH = MeasureSocialHeight(innerW);
            float overlayW = PanelPad + innerW + PanelPad;
            float overlayH = PanelPad
                + HeaderHeight + SectionGap
                + PreviewWellHeight + SectionGap
                + wheelH + SectionGap
                + socialH
                + PanelPad;
            _overlayW = overlayW;
            _dockSize = MinimapDockSize;

            var panelGo = new GameObject("Panel", typeof(RectTransform), typeof(Image));
            panelGo.transform.SetParent(transform, false);
            _panel = panelGo.GetComponent<RectTransform>();
            _panel.anchorMin = new Vector2(0.5f, 0.5f);
            _panel.anchorMax = new Vector2(0.5f, 0.5f);
            _panel.pivot = new Vector2(0.5f, 0.5f);
            _panel.anchoredPosition = Vector2.zero;
            _panel.sizeDelta = new Vector2(overlayW, overlayH);

            var panelImage = panelGo.GetComponent<Image>();
            panelImage.color = FillColor;
            panelImage.raycastTarget = true;

            BuildSciFiChrome(_panel);
            RectTransform main = CreateTopLeft(_panel, "Main", PanelPad, PanelPad, innerW, overlayH - PanelPad * 2f);
            float y = 0f;
            BuildHeader(main, ref y, innerW);
            y += SectionGap;
            // The sentence well is only as wide as the wheel so the active word
            // sits over the list. RECENT hangs to the right of that column.
            BuildPreviewRail(main, ref y, WheelWidth);
            y += SectionGap;

            RectTransform body = CreateTopLeft(main, "Body", 0f, y, innerW, wheelH);
            BuildWheel(body, WheelWidth, wheelH);
            RectTransform recent = CreateTopLeft(body, "Recent", WheelWidth + RootGap, 0f, RecentColWidth, wheelH);
            BuildRecentColumn(recent, recentRows, wheelH);
            y += wheelH + SectionGap;
            BuildSocialRow(main, ref y, innerW);

            BuildMinimapDock();
            try
            {
                BuildJamOverlay();
            }
            catch (Exception e)
            {
                // Jam veils are presentation-only. A TMP/UGUI failure here used to
                // abort Awake, disable this behaviour, and make the matrix never open.
                Debug.LogException(e);
            }

            BuildPinnedActions();

            if (_minimapDock != null)
                _minimapDock.gameObject.SetActive(false);

            _built = true;
        }

        /// <summary>
        /// Dark-glass frame, cyan top rail, and L-brackets — same cockpit language as
        /// <see cref="ShipStatTooltipChrome"/>.
        /// </summary>
        static void BuildSciFiChrome(Transform parent)
        {
            var frame = CreateIgnoredImage(parent, "Frame", FrameTint);
            var frameRt = frame.rectTransform;
            frameRt.anchorMin = Vector2.zero;
            frameRt.anchorMax = Vector2.one;
            frameRt.offsetMin = Vector2.zero;
            frameRt.offsetMax = Vector2.zero;

            var accent = CreateIgnoredImage(parent, "Accent", AccentColor);
            var accentRt = accent.rectTransform;
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.sizeDelta = new Vector2(-16f, 2f);
            accentRt.anchoredPosition = Vector2.zero;

            AddCornerBracket(parent, "TL", new Vector2(0f, 1f), new Vector2(6f, -6f), true, true);
            AddCornerBracket(parent, "TR", new Vector2(1f, 1f), new Vector2(-6f, -6f), false, true);
            AddCornerBracket(parent, "BL", new Vector2(0f, 0f), new Vector2(6f, 6f), true, false);
            AddCornerBracket(parent, "BR", new Vector2(1f, 0f), new Vector2(-6f, 6f), false, false);
        }

        /// <summary>
        /// Two-line header: COMMS MATRIX + HOLD C or SEND · N WORDS, with an All / Team
        /// channel switch on the right. Team relabels to Team Commander when this
        /// machine holds a command seat. The switch is remembered in PlayerPrefs.
        /// HOLD C is the key session. SEND is the sticky button session.
        /// </summary>
        void BuildHeader(Transform parent, ref float y, float width)
        {
            RectTransform plate = CreateTopLeft(parent, "Header", 0f, y, width, HeaderHeight);
            var bg = plate.gameObject.AddComponent<Image>();
            bg.color = CaptionPlateColor;
            bg.raycastTarget = false;

            // Leave room on the right for All + the wide TEAM / TEAM COMMANDER pill.
            float toggleReserve = AudienceToggleWidth + AudienceTeamToggleWidth + AudienceToggleGap + 10f;

            var title = CreateLabel(plate, "Title", "COMMS MATRIX", 11f, AccentColor, TextAlignmentOptions.Left);
            var titleRt = title.rectTransform;
            titleRt.anchorMin = new Vector2(0f, 0.42f);
            titleRt.anchorMax = new Vector2(1f, 1f);
            titleRt.offsetMin = new Vector2(8f, 0f);
            titleRt.offsetMax = new Vector2(-toggleReserve, -1f);
            title.characterSpacing = 1.8f;
            title.fontStyle = FontStyles.Bold;

            _headerSub = CreateLabel(plate, "Sub", "TAP C  ·  1 WORD  ·  ALL", 8f, CaptionTextColor, TextAlignmentOptions.Left);
            var subRt = _headerSub.rectTransform;
            subRt.anchorMin = new Vector2(0f, 0f);
            subRt.anchorMax = new Vector2(1f, 0.48f);
            subRt.offsetMin = new Vector2(8f, 1f);
            subRt.offsetMax = new Vector2(-toggleReserve, 0f);
            _headerSub.characterSpacing = 0.8f;

            BuildAudienceToggle(plate, width);
            PaintAudience();

            y += HeaderHeight;
        }

        /// <summary>
        /// SEND and CLOSE hung under the card. They show whenever the matrix is open,
        /// because C toggles the card and does not send on release.
        /// Parent is the compose card, pivot on the top edge, so the buttons sit
        /// just below the glass and move with the card when the minimap docks.
        /// </summary>
        void BuildPinnedActions()
        {
            if (_panel == null)
                return;

            const float pad = 4f;
            float innerW = PinnedCloseWidth + PinnedActionGap + PinnedSendWidth;
            float width = innerW + pad * 2f;
            float height = PinnedActionHeight + pad * 2f;

            var rowGo = new GameObject("PinnedActions", typeof(RectTransform), typeof(Image));
            rowGo.transform.SetParent(_panel, false);
            _pinnedActions = rowGo.GetComponent<RectTransform>();
            _pinnedActions.anchorMin = new Vector2(0.5f, 0f);
            _pinnedActions.anchorMax = new Vector2(0.5f, 0f);
            _pinnedActions.pivot = new Vector2(0.5f, 1f);
            _pinnedActions.anchoredPosition = new Vector2(0f, -8f);
            _pinnedActions.sizeDelta = new Vector2(width, height);
            var plate = rowGo.GetComponent<Image>();
            plate.color = FillColor;
            plate.raycastTarget = true;

            var accent = CreateIgnoredImage(rowGo.transform, "Accent", AccentColor);
            var accentRt = accent.rectTransform;
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.sizeDelta = new Vector2(-8f, 2f);
            accentRt.anchoredPosition = Vector2.zero;

            Image closeFill = CreateTile(
                rowGo.transform, "Close", pad, pad, PinnedCloseWidth, PinnedActionHeight, TileIdle);
            var closeLabel = CreateLabel(closeFill.transform, "Label", "CLOSE", 10f, CaptionTextColor, TextAlignmentOptions.Center);
            Stretch(closeLabel.rectTransform, 2f);
            closeLabel.fontStyle = FontStyles.Bold;
            closeLabel.characterSpacing = 1.2f;
            closeFill.GetComponent<Button>().onClick.AddListener(OnCloseClicked);

            _sendFill = CreateTile(
                rowGo.transform,
                "Send",
                pad + PinnedCloseWidth + PinnedActionGap,
                pad,
                PinnedSendWidth,
                PinnedActionHeight,
                TileIdle);
            _sendLabel = CreateLabel(_sendFill.transform, "Label", "SEND", 11f, CaptionTextColor, TextAlignmentOptions.Center);
            Stretch(_sendLabel.rectTransform, 2f);
            _sendLabel.fontStyle = FontStyles.Bold;
            _sendLabel.characterSpacing = 1.6f;
            var sendOutline = _sendFill.gameObject.AddComponent<Outline>();
            sendOutline.effectColor = AccentColor;
            sendOutline.effectDistance = new Vector2(1.2f, -1.2f);
            sendOutline.useGraphicAlpha = false;
            sendOutline.enabled = false;
            _sendOutline = sendOutline;
            _sendButton = _sendFill.GetComponent<Button>();
            _sendButton.onClick.AddListener(OnSendClicked);

            rowGo.transform.SetAsLastSibling();
            rowGo.SetActive(false);
        }

        /// <summary>
        /// Shows SEND / CLOSE while the matrix is open, and lights SEND when the
        /// sentence has a word and the hull is not jammed.
        /// Cached so a held key does not recolor the buttons every frame.
        /// </summary>
        void PaintPinnedActions()
        {
            bool show = ShipCommsClientState.IsOpen;
            bool canSend = show && _sequence.Count > 0 && !ShipCommsRpcClient.IsLocalShipJammed();
            if (_pinnedActionsShown == show && _sendArmed == canSend)
                return;

            _pinnedActionsShown = show;
            _sendArmed = canSend;

            if (_pinnedActions != null)
                _pinnedActions.gameObject.SetActive(show);
            if (!show)
                return;

            if (_sendButton != null)
                _sendButton.interactable = canSend;
            if (_sendFill != null)
                _sendFill.color = canSend ? Color.Lerp(TileSelected, AccentColor, 0.45f) : TileIdle;
            if (_sendLabel != null)
                _sendLabel.color = canSend ? BodyTextColor : CaptionTextColor;
            if (_sendOutline != null)
                _sendOutline.enabled = canSend;
        }

        /// <summary>
        /// Two compact pills on the header's right: ALL (everyone) and TEAM
        /// (teammates). TEAM becomes TEAM COMMANDER while this machine holds a
        /// command seat. Clicking one writes <see cref="ShipCommsClientState.SetChannel"/>.
        /// </summary>
        void BuildAudienceToggle(RectTransform header, float headerWidth)
        {
            float teamX = headerWidth - AudienceTeamToggleWidth - 6f;
            float allX = teamX - AudienceToggleGap - AudienceToggleWidth;
            float y = (HeaderHeight - TileHeight + 8f) * 0.5f;
            float h = HeaderHeight - 6f;

            _allFill = CreateTile(header, "AllChannel", allX, y, AudienceToggleWidth, h, TileIdle);
            _allLabel = CreateLabel(_allFill.transform, "Label", "ALL", 9f, BodyTextColor, TextAlignmentOptions.Center);
            Stretch(_allLabel.rectTransform, 2f);
            _allOutline = _allFill.gameObject.AddComponent<Outline>();
            _allOutline.effectColor = AllChannelColor;
            _allOutline.effectDistance = new Vector2(1f, -1f);
            _allOutline.useGraphicAlpha = false;
            _allFill.gameObject.GetComponent<Button>().onClick.AddListener(
                () => OnAudienceClicked(ShipCommsChannel.All));

            _teamFill = CreateTile(header, "TeamChannel", teamX, y, AudienceTeamToggleWidth, h, TileIdle);
            _teamLabel = CreateLabel(_teamFill.transform, "Label", "TEAM", 8f, BodyTextColor, TextAlignmentOptions.Center);
            Stretch(_teamLabel.rectTransform, 2f);
            _teamLabel.enableWordWrapping = false;
            _teamLabel.overflowMode = TextOverflowModes.Ellipsis;
            _teamOutline = _teamFill.gameObject.AddComponent<Outline>();
            _teamOutline.effectColor = AllChannelColor;
            _teamOutline.effectDistance = new Vector2(1f, -1f);
            _teamOutline.useGraphicAlpha = false;
            _teamFill.gameObject.GetComponent<Button>().onClick.AddListener(
                () => OnAudienceClicked(ShipCommsChannel.Team));
        }

        /// <summary>
        /// Header pill click: remember All / Team and repaint the switch.
        /// Safe to tap while composing — command-deck words stay on the rail when
        /// this machine still holds a command seat (the seat unlocks them, not a tab).
        /// Switching audience never strips those words just to change All ↔ Team.
        /// </summary>
        /// <param name="channel">Audience the next send should request (All or Team).</param>
        void OnAudienceClicked(ShipCommsChannel channel)
        {
            if (!ShipCommsClientState.IsOpen)
                return;
            if (ShipCommsRpcClient.IsLocalShipJammed())
                return;

            // Compose UI is All / Team only. An old Commander value collapses to Team.
            ShipCommsClientState.SetChannel(TeamCommanderRules.SanitizeComposeChoice((byte)channel));
            PaintAudience();
            PaintSequence();
        }

        /// <summary>
        /// Local faction RGB for the TEAM pill — same palette as world-chip Team frames.
        /// White until Join Team so the pill is not the old amber stand-in.
        /// </summary>
        static Color ResolveLocalTeamAccent()
        {
            TeamId team = ClientTeamFlowState.ResolvePresentationTeam(TeamId.None);
            return team != TeamId.None ? team.ToColor() : AllChannelColor;
        }

        /// <summary>
        /// Highlights the active All / Team pill and updates the subtitle so the
        /// channel is readable without staring at the switch. The subtitle says
        /// TAP C plus 1 WORD or 3 WORDS. While this machine holds a command seat,
        /// TEAM reads TEAM COMMANDER and uses command brass instead of the faction accent.
        /// </summary>
        void PaintAudience()
        {
            ShipCommsChannel channel = TeamCommanderRules.SanitizeComposeChoice(
                (byte)ShipCommsClientState.Channel);
            Color teamAccent = ResolveLocalTeamAccent();
            bool commanderEligible = IsLocalCommander();
            bool allOn = channel == ShipCommsChannel.All;
            bool teamOn = channel == ShipCommsChannel.Team;
            Color teamPaint = commanderEligible ? CommanderChannelColor : teamAccent;

            if (_allFill != null)
                _allFill.color = allOn ? Color.Lerp(TileSelected, AllChannelColor, 0.22f) : TileIdle;
            if (_teamFill != null)
                _teamFill.color = teamOn ? Color.Lerp(TileSelected, teamPaint, 0.35f) : TileIdle;

            if (_allOutline != null)
            {
                _allOutline.effectColor = AllChannelColor;
                _allOutline.enabled = allOn;
            }
            if (_teamOutline != null)
            {
                _teamOutline.effectColor = teamPaint;
                _teamOutline.enabled = teamOn;
            }

            if (_allLabel != null)
                _allLabel.color = allOn ? AllChannelColor : CaptionTextColor;
            if (_teamLabel != null)
            {
                _teamLabel.text = commanderEligible ? "TEAM COMMANDER" : "TEAM";
                _teamLabel.fontSize = commanderEligible ? 7.5f : 9f;
                _teamLabel.color = teamOn ? teamPaint : CaptionTextColor;
            }

            if (_headerSub != null)
            {
                int allowed = ShipCommsClientState.AllowedSequenceLength;
                string words = allowed >= ShipCommsKeywordCatalog.ComposeMaxLength ? "3 WORDS" : "1 WORD";
                string audience = allOn
                    ? "ALL"
                    : (commanderEligible ? "TEAM COMMANDER" : "TEAM");
                _headerSub.text = "TAP C  ·  " + words + "  ·  " + audience;
            }
        }

        /// <summary>
        /// While the matrix is open, titles can flip (a teammate deposits more gems). Strip
        /// command-deck words from the compose rail and lock RECENT rows that used
        /// those words. We only repaint when commander status changes so this
        /// LateUpdate path stays cheap.
        /// </summary>
        void EnsureCommanderLocksWhileOpen()
        {
            bool commander = IsLocalCommander();

            // --- Compose rail ---
            // Words typed this hold cannot send once the command deck is gone.
            if (!commander && SequenceHasCommanderKeyword())
            {
                StripCommanderKeywordsFromSequence();
                int cap = Mathf.Min(
                    ShipCommsClientState.AllowedSequenceLength,
                    ShipCommsKeywordCatalog.ComposeMaxLength);
                _activeSlot = _sequence.Count < cap ? _sequence.Count : Mathf.Max(0, cap - 1);
                _wheelFocus = 0;
                _wheelVisual = 0f;
                RebuildComposeDraft();
            }

            // --- RECENT cursor ---
            // Deselect a command sentence so the locked row does not stay highlighted.
            if (!commander && _recentCursor >= 0 && IsRecentCommanderLocked(_recentCursor))
                _recentCursor = -1;

            if (commander == _lastPaintedLocalCommander)
                return;

            _lastPaintedLocalCommander = commander;
            PaintAudience();
            PaintSequence();
            PaintRecent();
        }

        /// <summary>
        /// True when command-deck tiles may enter the sentence: this machine holds
        /// an earned category title. The compose card does not require a CMDR tab —
        /// becoming commander is the unlock.
        /// </summary>
        static bool CommanderKeywordsUnlocked()
        {
            return IsLocalCommander();
        }

        /// <summary>
        /// True when the local player currently holds a living killer, miner, or
        /// troop title on their team. Score rank alone is never enough — a fresh
        /// spawn on an empty board stays crew until they earn a category.
        /// Prefers the last minimap / nameplate role flush; falls back to scanning
        /// every playable faction when team is still unknown.
        /// </summary>
        static bool IsLocalCommander()
        {
            int localId = EcsGameBridge.GetLocalNetworkId();
            if (localId <= 0)
                return false;

            // --- Local team ---
            // Presentation team covers join-team frames before the living hull is ready.
            TeamId team = TeamId.None;
            if (EcsGameBridge.TryGetLocalShipState(out var localShip))
                team = localShip.Team;
            if (team == TeamId.None)
                team = ClientTeamFlowState.ResolvePresentationTeam(TeamId.None);

            if (team != TeamId.None)
                return ShipTopOfTeamRoles.HoldsCommandSeat(team, localId);

            return ShipMatchScoreLogic.IsCommander(localId);
        }

        /// <summary>Removes command-deck words from the current compose rail.</summary>
        void StripCommanderKeywordsFromSequence()
        {
            var catalog = ShipCommsKeywordCatalog.LoadDefault();
            for (int i = _sequence.Count - 1; i >= 0; i--)
            {
                if (catalog.IsCommanderKeyword(_sequence[i]))
                    _sequence.RemoveAt(i);
            }
        }

        /// <summary>True when the current rail holds at least one command-deck word.</summary>
        bool SequenceHasCommanderKeyword()
        {
            var catalog = ShipCommsKeywordCatalog.LoadDefault();
            for (int i = 0; i < _sequence.Count; i++)
            {
                if (catalog.IsCommanderKeyword(_sequence[i]))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True when RECENT slot <paramref name="index"/> used a command-deck word
        /// and this machine is not a commander. Ad-locked rows stay under the
        /// watch-ad veil instead — this gate is only the temporary rank lock.
        /// </summary>
        /// <param name="index">RECENT column row (0 = newest).</param>
        bool IsRecentCommanderLocked(int index)
        {
            if (IsLocalCommander())
                return false;
            if (!ShipCommsClientState.IsRecentRowUnlocked(index))
                return false;
            if (!ShipCommsHistory.TryGet(index, out ShipCommsHistory.Sentence sentence))
                return false;

            return SentenceUsesCommanderKeyword(ShipCommsKeywordCatalog.LoadDefault(), in sentence);
        }

        /// <summary>
        /// True when any live keyword in a saved sentence is a command-deck word
        /// (Everyone, Escort, Form Up, …).
        /// </summary>
        static bool SentenceUsesCommanderKeyword(
            ShipCommsKeywordCatalog catalog,
            in ShipCommsHistory.Sentence sentence)
        {
            return catalog.SequenceUsesCommanderKeyword(
                sentence.Count, sentence.K0, sentence.K1, sentence.K2, sentence.K3, sentence.K4);
        }

        /// <summary>
        /// Who, verb, and where. The track slides so the active slot stays in the
        /// middle of the well. A mask clips the slots that have moved aside.
        /// </summary>
        /// <param name="parent">Card column.</param>
        /// <param name="y">Top of the well. Advanced to the bottom on return.</param>
        /// <param name="width">Well width. Matches the wheel column.</param>
        void BuildPreviewRail(Transform parent, ref float y, float width)
        {
            _sentenceWellWidth = width;
            RectTransform well = CreateTopLeft(parent, "PreviewWell", 0f, y, width, PreviewWellHeight);
            well.gameObject.AddComponent<RectMask2D>();

            var wellFill = well.gameObject.AddComponent<Image>();
            wellFill.color = PreviewWellFill;
            wellFill.raycastTarget = false;

            float stride = TileWidth + TileGap;
            float slotsW = ShipCommsKeywordCatalog.ComposeMaxLength * TileWidth
                + (ShipCommsKeywordCatalog.ComposeMaxLength - 1) * TileGap;
            _sentenceTrack = CreateTopLeft(well, "Track", 0f, 0f, slotsW, PreviewWellHeight);
            _sentenceTrack.anchoredPosition = new Vector2(SentenceTrackTargetX(), 0f);

            for (int i = 0; i < _preview.Length; i++)
            {
                int slot = i;
                float x = i * stride;
                Image tile = CreateTile(_sentenceTrack, "Preview" + (i + 1), x, PreviewWellPadY, TileWidth, TileHeight, PreviewSlotEmptyFill);
                var label = CreateLabel(tile.transform, "Label", (i + 1).ToString(), 10f, PreviewSlotIndex, TextAlignmentOptions.Center);
                Stretch(label.rectTransform, 4f);
                label.enableWordWrapping = false;
                label.overflowMode = TextOverflowModes.Ellipsis;
                var outline = tile.gameObject.AddComponent<Outline>();
                outline.effectColor = AccentColor;
                outline.effectDistance = new Vector2(1.2f, -1.2f);
                outline.useGraphicAlpha = false;
                outline.enabled = false;

                // Left and top rails stay off until PaintSequence arms the slot.
                // They sit in the label's 4px inset so the word is not covered.
                var caretGo = new GameObject("Caret", typeof(RectTransform), typeof(Image));
                caretGo.transform.SetParent(tile.transform, false);
                var caretRt = caretGo.GetComponent<RectTransform>();
                caretRt.anchorMin = new Vector2(0f, 0f);
                caretRt.anchorMax = new Vector2(0f, 1f);
                caretRt.pivot = new Vector2(0f, 0.5f);
                caretRt.sizeDelta = new Vector2(3f, -4f);
                caretRt.anchoredPosition = new Vector2(2f, 0f);
                var caret = caretGo.GetComponent<Image>();
                caret.color = AccentColor;
                caret.raycastTarget = false;
                caret.enabled = false;

                var topRail = CreateIgnoredImage(tile.transform, "TopRail", AccentColor);
                var topRt = topRail.rectTransform;
                topRt.anchorMin = new Vector2(0f, 1f);
                topRt.anchorMax = new Vector2(1f, 1f);
                topRt.pivot = new Vector2(0.5f, 1f);
                topRt.sizeDelta = new Vector2(-6f, 2f);
                topRt.anchoredPosition = new Vector2(0f, -1f);
                topRail.enabled = false;

                var btn = tile.gameObject.GetComponent<Button>();
                btn.onClick.AddListener(() => OnPreviewClicked(slot));

                _preview[i] = new PreviewSlot
                {
                    Fill = tile,
                    Label = label,
                    Outline = outline,
                    Button = btn,
                    Caret = caret,
                    TopRail = topRail,
                };
            }

            y += PreviewWellHeight;
        }

        /// <summary>
        /// Right-rail of saved sentences. Row count fills the card; leftover height
        /// becomes even gaps so the last chip sits on the bottom pad.
        /// </summary>
        /// <param name="parent">RECENT column rect (already sized to the card inner height).</param>
        /// <param name="rowCount">Slots to build — same value bound on <see cref="ShipCommsHistory"/>.</param>
        /// <param name="innerHeight">Column height in canvas units (panel minus pads).</param>
        void BuildRecentColumn(RectTransform parent, int rowCount, float innerHeight)
        {
            var rail = CreateIgnoredImage(parent, "Rail", SeparatorColor);
            var railRt = rail.rectTransform;
            railRt.anchorMin = new Vector2(0f, 0f);
            railRt.anchorMax = new Vector2(0f, 1f);
            railRt.pivot = new Vector2(0f, 0.5f);
            railRt.sizeDelta = new Vector2(1f, 0f);
            railRt.anchoredPosition = new Vector2(-6f, 0f);

            var banner = CreateLabel(parent, "RecentBanner", "RECENT", 8f, CaptionTextColor, TextAlignmentOptions.Left);
            var bannerRt = banner.rectTransform;
            bannerRt.anchorMin = new Vector2(0f, 1f);
            bannerRt.anchorMax = new Vector2(1f, 1f);
            bannerRt.pivot = new Vector2(0f, 1f);
            bannerRt.anchoredPosition = Vector2.zero;
            bannerRt.sizeDelta = new Vector2(0f, BannerHeight);
            banner.characterSpacing = 1.4f;

            // --- Even gaps ---
            // n * row + n * gap = space under the banner, so the last row's bottom
            // lands on the column edge instead of leaving a dead strip.
            float gap = ComputeRecentRowGap(innerHeight, rowCount);
            float y = BannerHeight + gap;
            for (int i = 0; i < rowCount; i++)
            {
                int slot = i;
                Image tile = CreateTile(parent, "Recent" + i, 0f, y, RecentColWidth, RecentRowHeight, PreviewEmpty);
                var caretGo = new GameObject("Caret", typeof(RectTransform), typeof(Image));
                caretGo.transform.SetParent(tile.transform, false);
                var caretRt = caretGo.GetComponent<RectTransform>();
                caretRt.anchorMin = new Vector2(0f, 0f);
                caretRt.anchorMax = new Vector2(0f, 1f);
                caretRt.pivot = new Vector2(0f, 0.5f);
                caretRt.sizeDelta = new Vector2(4f, -4f);
                caretRt.anchoredPosition = new Vector2(2f, 0f);
                var caret = caretGo.GetComponent<Image>();
                caret.color = AllChannelColor;
                caret.raycastTarget = false;
                caret.enabled = false;
                var outline = tile.gameObject.AddComponent<Outline>();
                outline.effectColor = AllChannelColor;
                outline.effectDistance = new Vector2(2f, -2f);
                outline.useGraphicAlpha = false;
                outline.enabled = false;
                var btn = tile.gameObject.GetComponent<Button>();
                btn.onClick.AddListener(() => OnRecentClicked(slot));
                btn.interactable = false;

                var key = CreateLabel(
                    tile.transform, "Key", RecentHotkeyCaption(i), 9f, AccentColor, TextAlignmentOptions.Center);
                var keyRt = key.rectTransform;
                keyRt.anchorMin = new Vector2(0f, 0f);
                keyRt.anchorMax = new Vector2(0f, 1f);
                keyRt.pivot = new Vector2(0f, 0.5f);
                keyRt.anchoredPosition = new Vector2(2f, 0f);
                keyRt.sizeDelta = new Vector2(RecentKeyWidth, 0f);
                key.fontStyle = FontStyles.Bold;

                var row = new RecentSlot
                {
                    Fill = tile,
                    Caret = caret,
                    Outline = outline,
                    Button = btn,
                    KeyLabel = key,
                };
                for (int c = 0; c < row.Chips.Length; c++)
                    row.Chips[c] = CreateRecentChip(tile.transform, c);

                // [TITAN-ORBIT] Veil sits above the chips and under LOCK. The row
                // fill is behind the sentence, so without this plate the gold stamp
                // reads on top of live chip colors and disappears.
                var lockVeil = CreateIgnoredImage(tile.transform, "LockVeil", CommanderLockedRecentVeil);
                Stretch(lockVeil.rectTransform, 0f);
                lockVeil.enabled = false;
                row.LockVeil = lockVeil;

                // Built after the veil so the stamp draws on the opaque plate.
                // Hidden until PaintRecent sees a command sentence on a non-commander.
                var lockLabel = CreateLabel(
                    tile.transform, "Lock", "LOCK", 8f, CommanderLockedStamp, TextAlignmentOptions.Center);
                Stretch(lockLabel.rectTransform, 2f);
                lockLabel.characterSpacing = 1.2f;
                lockLabel.fontStyle = FontStyles.Bold;
                lockLabel.enabled = false;
                row.LockLabel = lockLabel;

                _recent[i] = row;
                y += RecentRowHeight + gap;
            }

            // --- One ad, every paid row ---
            // [TITAN-ORBIT] An AD stamp on each extra row reads as one video per
            // sentence. One veil over the whole paid block is the same unlock.
            int lockedStart = ShipCommsClientState.FreeRecentRows;
            if (rowCount > lockedStart)
            {
                float lockedY = BannerHeight + gap + lockedStart * (RecentRowHeight + gap);
                float lockedH = (rowCount - lockedStart) * (RecentRowHeight + gap) - gap;
                _recentUnlockGate = CreateUnlockGate(
                    parent,
                    "UnlockRecent",
                    0f,
                    lockedY,
                    RecentColWidth,
                    Mathf.Max(RecentRowHeight, lockedH),
                    compact: lockedH < 48f,
                    title: lockedH < 48f ? "WATCH AD · UNLOCK ALL" : "WATCH AD",
                    sub: "UNLOCK ALL",
                    onClick: () => TryUnlockRecentRows(-1));
            }
        }

        /// <summary>
        /// How many RECENT rows fit under the banner using the compact chip gap.
        /// Extra leftover height is later turned into even spacing, not more rows.
        /// </summary>
        /// <param name="innerHeight">Column height in canvas units (panel minus pads).</param>
        /// <returns>At least 1, at most <see cref="ShipCommsHistory.HardMaxEntries"/>.</returns>
        static int CountRecentRowsThatFill(float innerHeight)
        {
            // Banner, then n stacks of (gap + row). Floor so we never overflow the card.
            float budget = innerHeight - BannerHeight;
            float stride = RecentRowHeight + RecentChipGap;
            if (budget < stride)
                return 1;

            int n = Mathf.FloorToInt(budget / stride);
            return Mathf.Clamp(n, 1, ShipCommsHistory.HardMaxEntries);
        }

        /// <summary>
        /// Gap after the banner and between rows so the last chip sits on the column bottom.
        /// </summary>
        /// <param name="innerHeight">Column height in canvas units (panel minus pads).</param>
        /// <param name="rowCount">Slots actually built.</param>
        static float ComputeRecentRowGap(float innerHeight, int rowCount)
        {
            if (rowCount < 1)
                return RecentChipGap;

            float leftover = innerHeight - BannerHeight - rowCount * RecentRowHeight;
            float gap = leftover / rowCount;
            return Mathf.Max(RecentChipGap, gap);
        }

        /// <summary>One matrix-sized chip inside a RECENT row. Clicks go through to the row.</summary>
        static RecentChip CreateRecentChip(Transform parent, int slot)
        {
            float x = RecentRowPadLeft + RecentKeyWidth + slot * (RecentChipWidth + RecentChipGap);
            var go = new GameObject("Chip" + slot, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 0.5f);
            rt.anchorMax = new Vector2(0f, 0.5f);
            rt.pivot = new Vector2(0f, 0.5f);
            rt.anchoredPosition = new Vector2(x, 0f);
            rt.sizeDelta = new Vector2(RecentChipWidth, RecentChipHeight);
            var fill = go.GetComponent<Image>();
            fill.color = TileSelected;
            fill.raycastTarget = false;

            var label = CreateLabel(go.transform, "Label", string.Empty, RecentChipFont, BodyTextColor, TextAlignmentOptions.Center);
            Stretch(label.rectTransform, 2f);
            label.enableWordWrapping = false;
            label.overflowMode = TextOverflowModes.Ellipsis;

            var outline = go.AddComponent<Outline>();
            outline.effectColor = AccentColor;
            outline.effectDistance = new Vector2(1.1f, -1.1f);
            outline.useGraphicAlpha = false;
            outline.enabled = false;

            go.SetActive(false);
            return new RecentChip
            {
                Fill = fill,
                Label = label,
                Outline = outline,
            };
        }

        /// <summary>Child rect pinned to the parent's top-left, sized in canvas units.</summary>
        static RectTransform CreateTopLeft(Transform parent, string name, float x, float yFromTop, float width, float height)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, -yFromTop);
            rt.sizeDelta = new Vector2(width, height);
            return rt;
        }

        /// <summary>Non-layout Image used for frame / rails.</summary>
        static Image CreateIgnoredImage(Transform parent, string name, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var img = go.GetComponent<Image>();
            img.color = color;
            img.raycastTarget = false;
            return img;
        }

        /// <summary>L-bracket targeting mark in one corner (HUD / cockpit motif).</summary>
        static void AddCornerBracket(Transform parent, string name, Vector2 anchor, Vector2 inset, bool openRight, bool openDown)
        {
            const float arm = 10f;
            const float thick = 1.2f;
            var holder = new GameObject("Bracket" + name, typeof(RectTransform));
            holder.transform.SetParent(parent, false);
            var rt = holder.GetComponent<RectTransform>();
            rt.anchorMin = anchor;
            rt.anchorMax = anchor;
            rt.pivot = anchor;
            rt.anchoredPosition = inset;
            rt.sizeDelta = new Vector2(arm, arm);

            var h = CreateIgnoredImage(holder.transform, "H", BracketColor);
            var hRt = h.rectTransform;
            hRt.pivot = new Vector2(openRight ? 0f : 1f, openDown ? 1f : 0f);
            hRt.anchorMin = hRt.pivot;
            hRt.anchorMax = hRt.pivot;
            hRt.anchoredPosition = Vector2.zero;
            hRt.sizeDelta = new Vector2(arm, thick);

            var v = CreateIgnoredImage(holder.transform, "V", BracketColor);
            var vRt = v.rectTransform;
            vRt.pivot = new Vector2(openRight ? 0f : 1f, openDown ? 1f : 0f);
            vRt.anchorMin = vRt.pivot;
            vRt.anchorMax = vRt.pivot;
            vRt.anchoredPosition = Vector2.zero;
            vRt.sizeDelta = new Vector2(thick, arm);
        }

        /// <summary>Image + Button tile placed from the parent's top-left.</summary>
        static Image CreateTile(Transform parent, string name, float x, float yFromTop, float width, float height, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button));
            go.transform.SetParent(parent, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, -yFromTop);
            rt.sizeDelta = new Vector2(width, height);
            var img = go.GetComponent<Image>();
            img.color = color;
            img.raycastTarget = true;
            var btn = go.GetComponent<Button>();
            btn.transition = Selectable.Transition.None;
            return img;
        }

        /// <summary>TMP label using the shared Rajdhani HUD font when present.</summary>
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
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.fontSize = size;
            tmp.color = color;
            tmp.alignment = align;
            tmp.raycastTarget = false;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            tmp.outlineWidth = 0.16f;
            tmp.outlineColor = LabelOutline;
            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            if (font != null)
                tmp.font = font;
            return tmp;
        }

        /// <summary>
        /// Orbit Unlocked / remove-ads skips both comms videos for this match:
        /// the verb and the place, and every RECENT row past the free first three.
        /// </summary>
        void GrantOwnedAdUnlocks()
        {
            if (!TitanOrbitEntitlements.IsRemoveAdsOwned)
                return;

            ShipCommsClientState.SetExtraKeywordSlots(2);
            ShipCommsClientState.SetRecentRowsUnlocked(true);
        }

        /// <summary>
        /// One rewarded ad unlocks the verb and the place for this match.
        /// Orbit Unlocked / remove-ads grants both immediately.
        /// </summary>
        void TryUnlockNextSlot()
        {
            if (ShipCommsClientState.ExtraKeywordSlots >= 2)
                return;

            if (TitanOrbitEntitlements.IsRemoveAdsOwned)
            {
                ShipCommsClientState.SetExtraKeywordSlots(2);
                FocusSentenceAfterUnlock();
                return;
            }

            if (!TitanOrbitRewardedAds.CanOfferRewarded || TitanOrbitRewardedAds.IsShowing)
                return;

            TitanOrbitRewardedAds.Show(TitanOrbitRewardedAds.PlacementCommsSlot, result =>
            {
                if (result != TitanOrbitRewardedAdResult.Completed)
                    return;

                ShipCommsClientState.SetExtraKeywordSlots(2);
                FocusSentenceAfterUnlock();
            });
        }

        /// <summary>
        /// After the keyword ad, the wheel moves to the next empty slot (the verb,
        /// once Who is filled) instead of staying on the WATCH AD row.
        /// </summary>
        void FocusSentenceAfterUnlock()
        {
            int cap = ShipCommsKeywordCatalog.ComposeMaxLength;
            _activeSlot = _sequence.Count < cap ? _sequence.Count : cap - 1;
            _wheelFocus = 0;
            _wheelVisual = 0f;
            PaintSequence();
            PaintAudience();
            RebuildComposeDraft();
        }

        /// <summary>
        /// One rewarded ad unlocks every RECENT row past the free first three.
        /// After the video, a filled row that started the click is loaded onto the rail.
        /// </summary>
        /// <param name="pendingIndex">Row the player tapped, or -1 if none should auto-load.</param>
        /// <param name="sendAfterLoad">True when a number key asked to transmit that row.</param>
        void TryUnlockRecentRows(int pendingIndex, bool sendAfterLoad = false)
        {
            if (ShipCommsClientState.RecentRowsUnlocked)
            {
                FinishRecentUnlock(pendingIndex, sendAfterLoad);
                return;
            }

            if (TitanOrbitEntitlements.IsRemoveAdsOwned)
            {
                ShipCommsClientState.SetRecentRowsUnlocked(true);
                PaintRecent();
                FinishRecentUnlock(pendingIndex, sendAfterLoad);
                return;
            }

            if (!TitanOrbitRewardedAds.CanOfferRewarded || TitanOrbitRewardedAds.IsShowing)
                return;

            TitanOrbitRewardedAds.Show(TitanOrbitRewardedAds.PlacementCommsRecent, result =>
            {
                if (result != TitanOrbitRewardedAdResult.Completed)
                    return;

                ShipCommsClientState.SetRecentRowsUnlocked(true);
                PaintRecent();
                FinishRecentUnlock(pendingIndex, sendAfterLoad);
            });
        }

        /// <summary>
        /// Loads a RECENT row after its ad (or when it was already free). A number-key
        /// request also sends that sentence and closes the card.
        /// </summary>
        void FinishRecentUnlock(int pendingIndex, bool sendAfterLoad)
        {
            if (pendingIndex < 0)
                return;
            if (IsRecentCommanderLocked(pendingIndex))
                return;
            if (!ShipCommsHistory.TryGet(pendingIndex, out ShipCommsHistory.Sentence sentence) || sentence.Count < 1)
                return;

            ApplyRecentSentence(pendingIndex);
            if (!sendAfterLoad)
                return;

            TrySendSequence();
            SetOpen(false, clearSequence: true);
        }

        /// <summary>
        /// Space-glass card to the left of the compose panel, same height, same chrome.
        /// The live minimap reparents into the inner host while the matrix is open so the player
        /// can ping a world point.
        /// </summary>
        void BuildMinimapDock()
        {
            var go = new GameObject("CommsMinimapDock", typeof(RectTransform), typeof(Image));
            go.transform.SetParent(transform, false);
            _minimapDock = go.GetComponent<RectTransform>();
            _minimapDock.anchorMin = new Vector2(0.5f, 0.5f);
            _minimapDock.anchorMax = new Vector2(0.5f, 0.5f);
            _minimapDock.pivot = new Vector2(0.5f, 0.5f);
            LayoutMinimapDock(_dockSize);
            var bg = go.GetComponent<Image>();
            bg.color = FillColor;
            bg.raycastTarget = false;
            BuildSciFiChrome(_minimapDock);

            var hostGo = new GameObject("MapHost", typeof(RectTransform));
            hostGo.transform.SetParent(_minimapDock, false);
            _minimapHost = hostGo.GetComponent<RectTransform>();
            _minimapHost.anchorMin = new Vector2(0.5f, 0.5f);
            _minimapHost.anchorMax = new Vector2(0.5f, 0.5f);
            _minimapHost.pivot = new Vector2(0.5f, 0.5f);
            _minimapHost.anchoredPosition = Vector2.zero;
            LayoutMinimapDock(_dockSize);

            // Stay active until BuildJamOverlay parents the lock veil. Building TMP /
            // UGUI on an inactive dock threw in Awake and disabled this behaviour,
            // so hold-C never opened the matrix.
        }

        /// <summary>
        /// Smaller full-map card centered above the wheel. The compose card shifts
        /// right so the wheel (not the RECENT column) stays on the screen center.
        /// </summary>
        void LayoutMinimapDock(float panelHeight)
        {
            float side = MinimapDockSize;
            _dockSize = side;
            float panelH = _panel != null ? _panel.sizeDelta.y : panelHeight;
            const float gap = 12f;
            float shiftDown = (side + gap) * 0.5f;
            // Wheel is the left column. Moving the card right puts that column on center.
            float sideShift = (RecentColWidth + RootGap) * 0.5f;
            if (_panel != null)
                _panel.anchoredPosition = new Vector2(sideShift, -shiftDown);

            if (_minimapDock != null)
            {
                _minimapDock.sizeDelta = new Vector2(side, side);
                float mapY = panelH * 0.5f + gap + side * 0.5f - shiftDown;
                _minimapDock.anchoredPosition = new Vector2(0f, mapY);
            }

            if (_minimapHost != null)
            {
                float mapSide = Mathf.Max(72f, side - MinimapCircleInset * 2f);
                _minimapHost.sizeDelta = new Vector2(mapSide, mapSide);
            }
        }

        /// <summary>Reparents the HUD minimap into the dock as a full-height map view.</summary>
        void DockMinimap()
        {
            if (_minimapDocked || _minimapHost == null)
                return;

            var minimap = FindMinimapController();
            if (minimap == null)
                return;

            float panelH = _panel != null ? _panel.sizeDelta.y : _dockSize;
            LayoutMinimapDock(panelH);
            _minimapDock.gameObject.SetActive(true);
            float mapSide = _minimapHost.sizeDelta.x;
            minimap.AttachToCommsDock(_minimapHost, mapSide);
            _minimapDocked = true;
        }

        /// <summary>Returns the HUD minimap to its corner circle.</summary>
        void UndockMinimap()
        {
            var minimap = FindMinimapController();
            if (minimap != null && minimap.IsCommsDocked)
                minimap.DetachFromCommsDock();

            _minimapDocked = false;
            if (_minimapDock != null)
                _minimapDock.gameObject.SetActive(false);
        }

        /// <summary>
        /// Live HUD map, including when it is still a child of a disabled comms dock
        /// (that path clears <see cref="MinimapController.Instance"/> in OnDisable).
        /// </summary>
        static MinimapController FindMinimapController()
        {
            if (MinimapController.Instance != null)
                return MinimapController.Instance;

            return FindFirstObjectByType<MinimapController>(FindObjectsInactive.Include);
        }

        /// <summary>
        /// Builds one clickable plate over a locked group. Compact mode is a single
        /// chip. Tall mode veils the paid RECENT block and
        /// centers a CTA so the extra rows stay visible underneath.
        /// </summary>
        UnlockGate CreateUnlockGate(
            Transform parent,
            string name,
            float x,
            float yFromTop,
            float width,
            float height,
            bool compact,
            string title,
            string sub,
            UnityEngine.Events.UnityAction onClick)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button));
            go.transform.SetParent(parent, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, -yFromTop);
            rt.sizeDelta = new Vector2(width, height);
            var fill = go.GetComponent<Image>();
            fill.color = compact ? AdGatePlate : AdGateVeil;
            fill.raycastTarget = true;
            var btn = go.GetComponent<Button>();
            btn.transition = Selectable.Transition.None;
            btn.onClick.AddListener(onClick);
            go.AddComponent<TitanOrbitRewardedHotspot>();

            var accent = CreateIgnoredImage(go.transform, "Accent", TeamChannelColor);
            var accentRt = accent.rectTransform;
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.sizeDelta = new Vector2(-8f, 2f);
            accentRt.anchoredPosition = Vector2.zero;

            Transform labelParent = go.transform;
            if (!compact)
            {
                float plateW = Mathf.Min(width - 12f, 220f);
                float plateH = Mathf.Min(40f, height - 8f);
                var plate = CreateIgnoredImage(go.transform, "Cta", AdGatePlate);
                var plateRt = plate.rectTransform;
                plateRt.anchorMin = new Vector2(0.5f, 0.5f);
                plateRt.anchorMax = new Vector2(0.5f, 0.5f);
                plateRt.pivot = new Vector2(0.5f, 0.5f);
                plateRt.anchoredPosition = Vector2.zero;
                plateRt.sizeDelta = new Vector2(plateW, plateH);
                var plateOutline = plate.gameObject.AddComponent<Outline>();
                plateOutline.effectColor = TeamChannelColor;
                plateOutline.effectDistance = new Vector2(1.1f, -1.1f);
                plateOutline.useGraphicAlpha = false;
                labelParent = plate.transform;
            }

            bool twoLine = !compact && !string.IsNullOrEmpty(sub) && height >= 48f;
            var titleLabel = CreateLabel(
                labelParent,
                "Title",
                title,
                compact ? 8f : 10f,
                TeamChannelColor,
                TextAlignmentOptions.Center);
            titleLabel.fontStyle = FontStyles.Bold;
            titleLabel.characterSpacing = 1.1f;
            if (twoLine)
            {
                var titleRt = titleLabel.rectTransform;
                titleRt.anchorMin = new Vector2(0f, 0.42f);
                titleRt.anchorMax = new Vector2(1f, 1f);
                titleRt.offsetMin = new Vector2(6f, 0f);
                titleRt.offsetMax = new Vector2(-6f, -2f);
                var subLabel = CreateLabel(
                    labelParent, "Sub", sub, 8f, CaptionTextColor, TextAlignmentOptions.Center);
                subLabel.characterSpacing = 0.8f;
                var subRt = subLabel.rectTransform;
                subRt.anchorMin = new Vector2(0f, 0f);
                subRt.anchorMax = new Vector2(1f, 0.48f);
                subRt.offsetMin = new Vector2(6f, 2f);
                subRt.offsetMax = new Vector2(-6f, 0f);
            }
            else
            {
                Stretch(titleLabel.rectTransform, 4f);
            }

            go.transform.SetAsLastSibling();
            return new UnlockGate
            {
                Root = go,
                Button = btn,
            };
        }

        /// <summary>
        /// Builds the enemy-territory lock on the keyword card and the docked minimap.
        /// The map uses its own mouse hit-test (not UGUI), so the veil is the visual
        /// lock; <see cref="MinimapController"/> also refuses Here pings while jammed.
        /// </summary>
        void BuildJamOverlay()
        {
            _jamOverlay = CreateJamOverlay(_panel, "JamLock");
            _jamMinimapOverlay = CreateJamOverlay(_minimapDock, "JamLock");
            _jamOverlayVisible = false;
        }

        /// <summary>
        /// One raycast-blocking veil plus the LOCK / COMMS JAMMED plate. Last sibling
        /// so it sits above keywords or the reparented HUD map.
        /// </summary>
        /// <param name="parent">Compose card or minimap dock.</param>
        /// <param name="name">GameObject name in the hierarchy.</param>
        /// <returns>Hidden overlay root, or null when <paramref name="parent"/> is missing.</returns>
        GameObject CreateJamOverlay(Transform parent, string name)
        {
            if (parent == null)
                return null;

            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var rt = go.GetComponent<RectTransform>();
            Stretch(rt, 0f);
            var veil = go.GetComponent<Image>();
            veil.color = JamVeil;
            veil.raycastTarget = true;

            // --- Center lock plate ---
            // Same CTA language as the ad-gate plate: dark glass, thin rail, two-line
            // caption. Hostile red instead of amber so it cannot be mistaken for WATCH AD.
            var plate = CreateIgnoredImage(go.transform, "Plate", JamPlate);
            var plateRt = plate.rectTransform;
            plateRt.anchorMin = new Vector2(0.5f, 0.5f);
            plateRt.anchorMax = new Vector2(0.5f, 0.5f);
            plateRt.pivot = new Vector2(0.5f, 0.5f);
            plateRt.anchoredPosition = Vector2.zero;
            plateRt.sizeDelta = new Vector2(260f, 72f);
            var plateOutline = plate.gameObject.AddComponent<Outline>();
            plateOutline.effectColor = JamStamp;
            plateOutline.effectDistance = new Vector2(1.1f, -1.1f);
            plateOutline.useGraphicAlpha = false;

            var accent = CreateIgnoredImage(plate.transform, "Accent", JamStamp);
            var accentRt = accent.rectTransform;
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.sizeDelta = new Vector2(-10f, 2f);
            accentRt.anchoredPosition = Vector2.zero;

            var lockLabel = CreateLabel(
                plate.transform, "Lock", "LOCK", 9f, JamStamp, TextAlignmentOptions.Center);
            lockLabel.fontStyle = FontStyles.Bold;
            lockLabel.characterSpacing = 2.2f;
            var lockRt = lockLabel.rectTransform;
            lockRt.anchorMin = new Vector2(0f, 0.68f);
            lockRt.anchorMax = new Vector2(1f, 1f);
            lockRt.offsetMin = new Vector2(8f, 0f);
            lockRt.offsetMax = new Vector2(-8f, -6f);

            var title = CreateLabel(
                plate.transform,
                "Title",
                "COMMS JAMMED",
                13f,
                JamStamp,
                TextAlignmentOptions.Center);
            title.fontStyle = FontStyles.Bold;
            title.characterSpacing = 1.2f;
            var titleRt = title.rectTransform;
            titleRt.anchorMin = new Vector2(0f, 0.32f);
            titleRt.anchorMax = new Vector2(1f, 0.72f);
            titleRt.offsetMin = new Vector2(8f, 0f);
            titleRt.offsetMax = new Vector2(-8f, 0f);

            var sub = CreateLabel(
                plate.transform,
                "Sub",
                "FROM ENEMY TERRITORY",
                8f,
                CaptionTextColor,
                TextAlignmentOptions.Center);
            sub.characterSpacing = 0.8f;
            var subRt = sub.rectTransform;
            subRt.anchorMin = new Vector2(0f, 0f);
            subRt.anchorMax = new Vector2(1f, 0.36f);
            subRt.offsetMin = new Vector2(8f, 6f);
            subRt.offsetMax = new Vector2(-8f, 0f);

            go.transform.SetAsLastSibling();
            go.SetActive(false);
            return go;
        }

        /// <summary>
        /// Shows or hides the enemy-territory lock on both the keyword card and the
        /// docked minimap. Called while the matrix is open so crossing a triangle edge
        /// mid-compose updates the veil without reopening the card.
        /// </summary>
        /// <param name="jammed">True when the local hull is in a non-friendly triangle.</param>
        void PaintJamLock(bool jammed)
        {
            if (jammed == _jamOverlayVisible)
                return;

            _jamOverlayVisible = jammed;
            SetJamOverlayActive(_jamOverlay, jammed);
            SetJamOverlayActive(_jamMinimapOverlay, jammed);
        }

        /// <summary>Toggles one jam veil and keeps it above later-reparented children.</summary>
        static void SetJamOverlayActive(GameObject overlay, bool jammed)
        {
            if (overlay == null)
                return;

            overlay.SetActive(jammed);
            if (jammed)
                overlay.transform.SetAsLastSibling();
        }

        /// <summary>Shows or hides a group unlock plate and blocks clicks while a video is up.</summary>
        static void PaintUnlockGate(UnlockGate gate, bool visible)
        {
            if (gate?.Root == null)
                return;

            gate.Root.SetActive(visible);
            if (gate.Button != null)
                gate.Button.interactable = visible && !TitanOrbitRewardedAds.IsShowing;
        }

        /// <summary>Stretches a rect to its parent with a uniform inset.</summary>
        static void Stretch(RectTransform rt, float inset)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(inset, inset);
            rt.offsetMax = new Vector2(-inset, -inset);
        }
    }
}
