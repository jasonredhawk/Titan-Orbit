using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.NetCode;
using TitanOrbit.Shared;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Full-screen join overlay shown while the map builds on the client.
    /// Content sits in a tight vertical cluster in the middle of the screen (not pinned to
    /// the top/bottom edges): HOW TO PLAY → six picture cards → controls line →
    /// BUILDING GALAXY → one progress bar (live status + % drawn inside the track).
    /// <para>
    /// Fill is world sync + map visuals + hidden join warmup (Orbit Menu chrome / family
    /// stores + minimap blips + graphics / VFX). Join Team stays hidden until
    /// JoinWorldReadyCache.IsComplete <b>and</b> those warmups finish
    /// so first spawn does not Instantiates those widgets or compile URP variants.
    /// </para>
    /// <para>
    /// The cards tell the match loop in order: mine → upgrade → break turrets → land troops →
    /// fly the captured fleet → own the map. Each picture fills its card and the words sit on a
    /// dark fade at the bottom. Art loads from <c>Resources/InstructionScreens/</c> (real gameplay
    /// frames, 1024×576). Does not gather asteroid entities (Crash!!! on Windows).
    /// </para>
    /// </summary>
    public class LoadingScreenControllerNce : MonoBehaviour
    {
        // --- Progress bar chrome ---
        // [TITAN-ORBIT] Taller track so live status + % fit inside; no title/caption rows.
        const float BarPadding = 2f;
        const float ProgressBarWidth = 640f;
        const float ProgressBarHeight = 32f;

        // --- Centered content cluster ---
        // [TITAN-ORBIT] Pack labels + cards + bar toward screen center so large monitors
        // do not leave a huge empty gap between a top title and a bottom progress bar.
        // These two widths set the card size: lower them for smaller cards, raise them for bigger.
        const float ContentMaxWidth = 1600f;
        const float ContentWidthScreenFraction = 0.86f;
        const float ContentSidePadding = 24f;

        /// <summary>Space between the stacked rows: heading, cards, controls line, title.</summary>
        const float SectionGap = 22f;
        const float HowToHeight = 36f;
        const float ControlsHeight = 28f;
        const float TitleHeight = 40f;
        const float TitleToBarGap = 6f;

        /// <summary>Tallest the whole cluster may be, as a share of the screen.</summary>
        const float MaxClusterScreenFraction = 0.92f;

        // --- How-to-play card grid ---
        /// <summary>
        /// Gap between cards, both across and down. [TITAN-ORBIT] Wide on purpose, so the six
        /// pictures read as separate steps and not as one busy block.
        /// </summary>
        const float CardGap = 28f;

        /// <summary>
        /// Card height ÷ width. [TITAN-ORBIT] Matches the 1024×576 (16:9) art, so a picture fills
        /// its card edge to edge with no letterbox and no stretching.
        /// </summary>
        const float CardAspect = 9f / 16f;

        /// <summary>Below this content width (canvas units) the grid drops from 3 columns to 2.</summary>
        const float TwoColumnBelowWidth = 1100f;

        /// <summary>Space between the card edge and its words.</summary>
        const float CardTextPadding = 18f;

        /// <summary>Height of the thin colored rail along the top of each card.</summary>
        const float AccentRailHeight = 3f;

        /// <summary>Share of the card height covered by the dark fade behind the words.</summary>
        const float FadeHeightFraction = 0.62f;

        /// <summary>Near-black navy used by the project's HUD panels (card fill and fade color).</summary>
        static readonly Color VoidColor = new Color(0.012f, 0.016f, 0.028f, 1f);

        /// <summary>One how-to-play step: short title, body copy, accent color, and Resources art path.</summary>
        struct InstructionStep
        {
            public string Title;
            public string Body;
            /// <summary>Tint for the top rail and the step number.</summary>
            public Color Accent;
            public string SpriteResourcePath;

            public InstructionStep(string title, string body, Color accent, string spriteResourcePath)
            {
                Title = title;
                Body = body;
                Accent = accent;
                SpriteResourcePath = spriteResourcePath;
            }
        }

        /// <summary>Runtime refs for one picture card in the grid.</summary>
        sealed class StepCard
        {
            public RectTransform Root;
            public Image Illustration;
            public TextMeshProUGUI Title;
            public TextMeshProUGUI Body;
        }

        /// <summary>
        /// The match loop, in the order a new player meets it. Card numbers come from the array
        /// index. Keep each body to about 95 characters so it stays on two lines.
        /// </summary>
        static readonly InstructionStep[] Steps =
        {
            new InstructionStep(
                "MINE ASTEROIDS",
                "Shoot asteroids and fly through the gems they drop. Gems buy your upgrades.",
                new Color(0.95f, 0.72f, 0.28f, 1f),
                "InstructionScreens/instruction_mining"),
            new InstructionStep(
                "GROW YOUR SHIP",
                "Spend gems on better stats and bigger ships. At level 7 you fly a Titan.",
                new Color(0.78f, 0.42f, 0.95f, 1f),
                "InstructionScreens/instruction_upgrades"),
            new InstructionStep(
                "BREAK DEFENSES",
                "Turrets guard planets and shoot down troops. Destroy them before you land.",
                new Color(0.98f, 0.48f, 0.38f, 1f),
                "InstructionScreens/instruction_defenses"),
            // [TITAN-ORBIT] "Stop" is the part players miss: troops only load and unload while
            // the ship is parked in the orbit ring (see OrbitRingTroopPrompt).
            new InstructionStep(
                "LAND TROOPS",
                "Stop in a friendly planet's ring to load troops, then in another world's ring to take it.",
                new Color(0.34f, 0.78f, 0.62f, 1f),
                "InstructionScreens/instruction_transport"),
            new InstructionStep(
                "FLY NEW FLEETS",
                "Each planet sells its own ships. Linked planets hold more troops.",
                new Color(0.28f, 0.62f, 0.98f, 1f),
                "InstructionScreens/instruction_planet_ships"),
            // [TITAN-ORBIT] The whole win rule (see CaptureSystem): losing the original home planet
            // puts a team out. The crown is the mark on the planet label and the minimap.
            new InstructionStep(
                "TAKE THEIR CROWN",
                "Capture an enemy's crowned home planet to knock that team out. Last team standing wins.",
                new Color(0.36f, 0.85f, 0.95f, 1f),
                "InstructionScreens/instruction_objective"),
        };

        /// <summary>
        /// One progress bar: fill track with in-bar overlay (live status + percent).
        /// </summary>
        sealed class ProgressBarUi
        {
            public RectTransform Track;
            public Image Fill;
            /// <summary>Centered overlay on the track: e.g. "Loading asteroids  120 / 678   45%".</summary>
            public TextMeshProUGUI Overlay;
        }

        RectTransform _panelRoot;
        RectTransform _contentRoot;
        ProgressBarUi _loadBar;
        TextMeshProUGUI _howToText;
        /// <summary>One line under the cards: mouse and keys, or stick and FIRE on a phone.</summary>
        TextMeshProUGUI _controlsText;
        TextMeshProUGUI _titleText;

        /// <summary>Way out of an automatic reconnect. Hidden during an ordinary join.</summary>
        GameObject _backToMenu;

        /// <summary>Parent of the picture cards; sized to the grid in <see cref="LayoutContent"/>.</summary>
        RectTransform _cardGrid;
        readonly List<StepCard> _cards = new List<StepCard>();
        readonly Dictionary<string, Sprite> _spriteCache = new Dictionary<string, Sprite>();
        bool _uiBuilt;
        static Sprite _whiteSprite;
        static Sprite _fadeSprite;

        /// <summary>1×1 white sprite used for solid UI fills (bar track / fill).</summary>
        static Sprite WhiteSprite
        {
            get
            {
                if (_whiteSprite == null)
                {
                    _whiteSprite = Sprite.Create(
                        Texture2D.whiteTexture,
                        new Rect(0f, 0f, 4f, 4f),
                        new Vector2(0.5f, 0.5f),
                        100f);
                }

                return _whiteSprite;
            }
        }

        /// <summary>
        /// Vertical fade: solid at the bottom, clear at the top. Built once in code so the words stay
        /// readable over any picture without baking a dark band into the art.
        /// </summary>
        static Sprite FadeSprite
        {
            get
            {
                if (_fadeSprite == null)
                {
                    // --- 1-pixel-wide alpha ramp ---
                    // [UNITY] Texture row 0 is the bottom row, so alpha starts high and falls with y.
                    const int height = 64;
                    var texture = new Texture2D(1, height, TextureFormat.RGBA32, false)
                    {
                        wrapMode = TextureWrapMode.Clamp,
                        filterMode = FilterMode.Bilinear,
                    };
                    for (int y = 0; y < height; y++)
                    {
                        float t = y / (float)(height - 1);
                        // SmoothStep eases both ends, so the top of the fade has no visible edge.
                        float darkness = 0.96f * (1f - Mathf.SmoothStep(0f, 1f, t));
                        // [UNITY] This project blends UI in linear color space, where a plain ramp looks
                        // much lighter than its number. The power curve gives the darkness we asked for.
                        float alpha = 1f - Mathf.Pow(1f - darkness, 2.2f);
                        texture.SetPixel(0, y, new Color(1f, 1f, 1f, alpha));
                    }

                    texture.Apply(false, true);
                    _fadeSprite = Sprite.Create(
                        texture,
                        new Rect(0f, 0f, 1f, height),
                        new Vector2(0.5f, 0.5f),
                        100f);
                }

                return _fadeSprite;
            }
        }

        /// <summary>True when the loading panel GameObject is active.</summary>
        public bool IsVisible => _panelRoot != null && _panelRoot.gameObject.activeSelf;

        /// <summary>
        /// Shows the overlay even if the controller GameObject was deactivated (Find skips inactive).
        /// Used by Join Game handoff so this frame is covered before RefreshUi runs.
        /// </summary>
        public static void ShowExisting()
        {
            var loading = Object.FindFirstObjectByType<LoadingScreenControllerNce>(FindObjectsInactive.Include);
            if (loading == null)
                return;
            if (!loading.gameObject.activeSelf)
                loading.gameObject.SetActive(true);
            loading.Show();
        }

        /// <summary>[UNITY] Build UI once, start hidden.</summary>
        void Awake()
        {
            BuildUi();
            Hide();
        }

        /// <summary>
        /// Seconds without proxy-ready before appending a stuck hint to the status line.
        /// </summary>
        const float StuckHintAfterSeconds = 8f;

        /// <summary>Realtime when the bar last looked healthy (or when shown).</summary>
        float _stuckWatchSince = -1f;

        /// <summary>
        /// Per-frame: fill is world sync + map visuals + Orbit Menu warmup + graphics warmup.
        /// Overlay names the current step. Hidden warmup Instantiates widgets and draws
        /// cold shaders off-screen so first spawn does not pay that cost.
        /// </summary>
        void Update()
        {
            if (!IsVisible)
                return;

            // --- Caption before the hitch ---
            // [TITAN-ORBIT] Camera.Render and the first SgtPlanet.Rebuild run inside Tick
            // and can block this player loop for a long time. Paint "Warming up graphics.."
            // first so the bar does not sit on the previous 100% line for that whole stall.
            RefreshBar();

            // --- Hidden Orbit Menu + graphics construction while the overlay covers hitches ---
            // [TITAN-ORBIT] Game cannot reference TitanOrbit.UI (default assembly). The UI
            // registers a tick handler on OrbitMenuJoinWarmupGate after scene load.
            // Graphics warmup lives in Game and compiles URP variants via Camera.Render.
            OrbitMenuJoinWarmupGate.Tick();
            PresentationJoinWarmupGate.Tick();

            RefreshBar();
        }

        /// <summary>
        /// Writes fill + in-bar status from the latest join gates.
        /// Map is most of the bar. Once the map and menus are in, the last slice tracks
        /// graphics warmup and stays under 100% until that gate opens Join Team.
        /// </summary>
        void RefreshBar()
        {
            float networkProgress = 0f;
            EcsGameBridge.TryGetNetworkJoinLoadProgress(out networkProgress);
            float proxyProgress = 0f;
            EcsGameBridge.TryGetProxyJoinLoadProgress(out proxyProgress);
            float mapCombined = Mathf.Clamp01(0.5f * networkProgress + 0.5f * proxyProgress);
            float menuProgress = OrbitMenuJoinWarmupGate.Progress;
            float gfxProgress = PresentationJoinWarmupGate.Progress;

            bool mapDone = EcsGameBridge.IsMapLoadingComplete();
            bool menuDone = OrbitMenuJoinWarmupGate.IsCompleteOrNotNeeded;
            bool gfxDone = PresentationJoinWarmupGate.IsCompleteOrNotNeeded;

            // Hydrate + asteroid proxies can finish before moon GameObjects exist.
            // 82% of the map weight is that earlier work; 18% is moon visuals
            // (ReceivedMoonProxies / 92% planet target). With menu and graphics
            // already done, the bar sits near 86% on "Loading moons" and climbs
            // toward 99% as each moon registers. Map-done fills the slice so a
            // zero-planet match does not stop short of the end.
            const float mapBodyShare = 0.82f;
            const float moonShare = 0.18f;
            float moonFrac = mapDone ? 1f : JoinWorldReadyCache.MoonLoadBarFraction;
            float mapVisual = Mathf.Clamp01(mapBodyShare * mapCombined + moonShare * moonFrac);

            // Map stays the bulk of the bar. Menus and graphics are honest tails so the
            // fill does not sit at 100% while those widgets / shaders are still warming.
            float combined = Mathf.Clamp01(
                0.80f * mapVisual + 0.12f * menuProgress + 0.08f * gfxProgress);

            // Moon phase owns the overlay until those visuals catch up. Graphics warmup
            // runs in parallel, and its tail used to replace this fill once asteroid
            // proxies looked done (mapCombined >= 0.98) — the bar then sat at 99%
            // for the whole moon drain.
            bool moonPhase = !mapDone &&
                             JoinWorldReadyCache.PlanetsReady &&
                             !JoinWorldReadyCache.MoonsReady &&
                             JoinWorldReadyCache.MoonReadyTarget > 0;

            // Graphics runs in parallel with the map, so its 8% slice is often already
            // high when the map latch flips — RoundToInt then prints 100% for the whole
            // planet-mesh / shader tail. Hold that tail between 92% and 99%.
            bool graphicsTail = !moonPhase && !gfxDone && menuDone && (mapDone || mapCombined >= 0.98f);
            if (graphicsTail)
            {
                // Keep the moon climb if it is already past this tail. Clamp so the
                // overlay cannot print 100% while shaders are still warming.
                combined = Mathf.Clamp(
                    Mathf.Max(combined, Mathf.Lerp(0.92f, 0.99f, gfxProgress)),
                    0f,
                    0.99f);
            }
            else if (!(mapDone && menuDone && gfxDone))
                combined = Mathf.Min(combined, 0.99f);

            // --- Stuck hint after a few seconds (recipe / prefabs vs Instantiates drain) ---
            string mapHint = null;
            bool proxyReady = EcsGameBridge.IsMapProxyCountReady(out _, out _, out _);
            bool networkLooksStuck = !ClientMapHydrateCache.HydrateStarted && networkProgress < 0.99f;
            if (proxyReady || !networkLooksStuck)
            {
                _stuckWatchSince = -1f;
            }
            else
            {
                if (_stuckWatchSince < 0f)
                    _stuckWatchSince = Time.realtimeSinceStartup;

                if (Time.realtimeSinceStartup - _stuckWatchSince >= StuckHintAfterSeconds)
                    mapHint = EcsGameBridge.GetMapLoadStuckHint();
            }

            // "Ready" from the map label used to win as soon as the map latched, so the
            // graphics tail looked like a finished 100% bar. Name that phase explicitly.
            string status;
            if (graphicsTail)
                status = PresentationJoinWarmupGate.StatusLabel;
            else if (mapDone && !menuDone)
                status = OrbitMenuJoinWarmupGate.StatusLabel;
            else
                status = EcsGameBridge.GetJoinLoadStatusLabel();

            // --- Automatic reconnect ---
            // The same bar covers the way back. Say what it is, and offer the menu.
            bool reconnecting = ClientReconnectFlow.IsActive;
            if (reconnecting)
            {
                if (ClientReconnectFlow.Current == ClientReconnectFlow.Phase.Linking && !EcsGameBridge.HasClientNetworkId())
                {
                    status = ClientReconnectFlow.Attempt > 1
                        ? "Finding your match, try " + ClientReconnectFlow.Attempt
                        : "Finding your match";
                    mapHint = null;
                }
                else if (mapDone && menuDone && gfxDone)
                    status = "Getting your ship back";
            }

            SetReconnectChrome(reconnecting);
            ApplyBar(_loadBar, combined, status, graphicsTail ? null : mapHint);
        }

        void SetReconnectChrome(bool reconnecting)
        {
            if (_backToMenu == null || _backToMenu.activeSelf == reconnecting)
                return;
            _backToMenu.SetActive(reconnecting);
            _titleText.text = reconnecting ? "RECONNECTING" : "BUILDING GALAXY";
        }

        /// <summary>[UNITY] Button callback. Ends the reconnect and shows the main menu.</summary>
        async void OnBackToMenuClicked()
        {
            var session = TitanOrbitSessionManager.Instance;
            if (session == null)
                return;
            try
            {
                await session.ReturnToMainMenuAsync();
            }
            catch (System.Exception e)
            {
                Debug.LogException(e);
            }
        }

        /// <summary>
        /// [UNITY] Canvas / resolution change — reflow the centered cluster and the card grid.
        /// </summary>
        void OnRectTransformDimensionsChange()
        {
            if (_uiBuilt && IsVisible)
                LayoutContent();
        }

        /// <summary>Shows the overlay, resets fill, and lays out the centered content cluster.</summary>
        public void Show()
        {
            BuildUi();
            bool alreadyVisible = IsVisible;
            if (!alreadyVisible)
            {
                ApplyBar(_loadBar, 0f, EcsGameBridge.GetJoinLoadStatusLabel(), stuckHint: null);
                _stuckWatchSince = Time.realtimeSinceStartup;
            }

            if (_panelRoot != null)
            {
                _panelRoot.SetAsLastSibling();
                _panelRoot.gameObject.SetActive(true);
            }

            // --- Instruction art + layout ---
            // Cards need an active frame so rect sizes are valid before we measure the grid.
            ApplyInstructionSprites();
            RefreshControlsText();
            LayoutContent();
        }

        /// <summary>Hides the overlay without destroying it.</summary>
        public void Hide()
        {
            if (_panelRoot != null)
                _panelRoot.gameObject.SetActive(false);
        }

        /// <summary>
        /// Updates fill amount and the in-bar overlay (live status + percent, optional stuck hint).
        /// </summary>
        static void ApplyBar(ProgressBarUi bar, float progress, string status, string stuckHint)
        {
            if (bar == null)
                return;

            progress = Mathf.Clamp01(progress);

            if (bar.Fill != null)
                bar.Fill.fillAmount = progress;

            if (bar.Overlay == null)
                return;

            string percent = Mathf.RoundToInt(progress * 100f) + "%";
            string overlay = string.IsNullOrEmpty(status)
                ? percent
                : status + "   " + percent;

            if (!string.IsNullOrEmpty(stuckHint))
                overlay += "  —  " + stuckHint;

            bar.Overlay.text = overlay;
        }

        /// <summary>
        /// [UNITY] Builds the full-screen panel once under the parent Canvas:
        /// full-screen backdrop + centered content cluster
        /// (HOW TO PLAY → cards → controls line → BUILDING GALAXY → combined load bar).
        /// </summary>
        void BuildUi()
        {
            if (_uiBuilt)
                return;

            var canvasRect = GetComponentInParent<Canvas>()?.GetComponent<RectTransform>();
            if (canvasRect == null)
                return;

            // --- Destroy stale panel from a previous Play Mode without Domain Reload ---
            var existingPanel = canvasRect.Find("LoadingPanel");
            if (existingPanel != null)
                Destroy(existingPanel.gameObject);

            _panelRoot = CreateRect("LoadingPanel", canvasRect);
            StretchFill(_panelRoot);

            // [TITAN-ORBIT] Nested canvas so this overlay always paints above MainMenuPanel /
            // Join Game even if those siblings are re-activated for a frame. Slightly transparent
            // so players can watch asteroids/planets Instantiates during join — menu chrome must
            // be hidden (see NceGameFlowController + JoinGameBrowserController.DismissForLoading).
            var overlayCanvas = _panelRoot.gameObject.AddComponent<Canvas>();
            overlayCanvas.overrideSorting = true;
            overlayCanvas.sortingOrder = 500;
            _panelRoot.gameObject.AddComponent<GraphicRaycaster>();

            var backdrop = _panelRoot.gameObject.AddComponent<Image>();
            backdrop.color = new Color(0.02f, 0.04f, 0.1f, 0.97f);
            backdrop.raycastTarget = true;

            // --- Centered content cluster (sized/positioned in LayoutContent) ---
            _contentRoot = CreateRect("Content", _panelRoot);
            _contentRoot.anchorMin = new Vector2(0.5f, 0.5f);
            _contentRoot.anchorMax = new Vector2(0.5f, 0.5f);
            _contentRoot.pivot = new Vector2(0.5f, 0.5f);
            _contentRoot.anchoredPosition = Vector2.zero;
            _contentRoot.sizeDelta = new Vector2(ContentMaxWidth, 600f);

            // HOW TO PLAY — top of the cluster
            _howToText = CreateText(_contentRoot, "HowToPlay", "HOW TO PLAY", 28, FontStyles.Bold);
            _howToText.alignment = TextAlignmentOptions.Center;
            _howToText.color = new Color(0.85f, 0.92f, 1f, 1f);

            // Picture cards, one per step
            _cardGrid = CreateRect("InstructionCards", _contentRoot);
            _cards.Clear();
            for (int i = 0; i < Steps.Length; i++)
                _cards.Add(CreateInstructionCard(_cardGrid, Steps[i], i));

            // Controls line — text is filled in Show, once we know mouse or touch
            _controlsText = CreateText(_contentRoot, "Controls", string.Empty, 18, FontStyles.Normal);
            _controlsText.alignment = TextAlignmentOptions.Center;
            _controlsText.verticalAlignment = VerticalAlignmentOptions.Middle;
            _controlsText.color = new Color(0.88f, 0.92f, 0.98f, 1f);
            // One line always: shrink on narrow screens and never wrap into the title below.
            _controlsText.enableWordWrapping = false;
            _controlsText.enableAutoSizing = true;
            _controlsText.fontSizeMin = 11f;
            _controlsText.fontSizeMax = 18f;

            // BUILDING GALAXY — under the controls line
            _titleText = CreateText(_contentRoot, "Title", "BUILDING GALAXY", 30, FontStyles.Bold);
            _titleText.alignment = TextAlignmentOptions.Center;
            _titleText.color = new Color(0.85f, 0.92f, 1f, 1f);

            // --- Combined bar: world sync + map visuals + Orbit Menu + graphics warmup ---
            _loadBar = CreateProgressBar(
                _contentRoot,
                "LoadBar",
                new Color(0.28f, 0.62f, 0.98f, 1f));

            BuildBackToMenu();
            _uiBuilt = true;
        }

        /// <summary>Top-left button, clear of the centered cards. Sized for a thumb.</summary>
        void BuildBackToMenu()
        {
            var rect = CreateRect("BackToMenu", _panelRoot);
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.anchoredPosition = new Vector2(32f, -24f);
            rect.sizeDelta = new Vector2(220f, 64f);

            var plate = rect.gameObject.AddComponent<Image>();
            plate.sprite = WhiteSprite;
            plate.color = new Color(0.08f, 0.12f, 0.2f, 0.95f);

            var button = rect.gameObject.AddComponent<Button>();
            button.targetGraphic = plate;
            button.onClick.AddListener(OnBackToMenuClicked);

            var label = CreateText(rect, "Label", "MAIN MENU", 20, FontStyles.Bold);
            StretchFill(label.rectTransform);
            label.alignment = TextAlignmentOptions.Center;
            label.verticalAlignment = VerticalAlignmentOptions.Middle;
            label.color = new Color(0.85f, 0.92f, 1f, 1f);

            _backToMenu = rect.gameObject;
            _backToMenu.SetActive(false);
        }

        /// <summary>
        /// Builds a compact track with in-bar overlay (live status + percent).
        /// </summary>
        ProgressBarUi CreateProgressBar(RectTransform parent, string rootName, Color fillColor)
        {
            var track = CreateRect(rootName + "Track", parent);
            var trackImage = track.gameObject.AddComponent<Image>();
            trackImage.sprite = WhiteSprite;
            trackImage.color = new Color(0.08f, 0.12f, 0.2f, 0.95f);
            trackImage.raycastTarget = false;

            var fillRect = CreateRect("Fill", track);
            StretchFill(fillRect, BarPadding, BarPadding, BarPadding, BarPadding);
            var fill = fillRect.gameObject.AddComponent<Image>();
            fill.sprite = WhiteSprite;
            fill.type = Image.Type.Filled;
            fill.fillMethod = Image.FillMethod.Horizontal;
            fill.fillOrigin = (int)Image.OriginHorizontal.Left;
            fill.fillAmount = 0f;
            fill.color = fillColor;
            fill.raycastTarget = false;

            // --- Overlay text sits on top of fill (sibling after Fill) ---
            var overlay = CreateText(track, "Overlay", "Syncing with server   0%", 15, FontStyles.Bold);
            StretchFill(overlay.rectTransform, 8f, 8f, 0f, 0f);
            overlay.alignment = TextAlignmentOptions.Center;
            overlay.verticalAlignment = VerticalAlignmentOptions.Middle;
            overlay.color = new Color(0.96f, 0.98f, 1f, 1f);
            overlay.raycastTarget = false;
            overlay.enableWordWrapping = false;
            overlay.overflowMode = TextOverflowModes.Ellipsis;
            overlay.outlineWidth = 0.2f;
            overlay.outlineColor = new Color32(8, 12, 22, 220);

            return new ProgressBarUi
            {
                Track = track,
                Fill = fill,
                Overlay = overlay,
            };
        }

        /// <summary>
        /// Builds one picture card, back to front: art → dark fade → accent rail → title and body.
        /// Sized and positioned later by <see cref="LayoutContent"/>.
        /// </summary>
        /// <param name="grid">Parent that holds every card.</param>
        /// <param name="step">Words, accent color, and art path for this card.</param>
        /// <param name="index">Zero-based position; the player sees index + 1.</param>
        StepCard CreateInstructionCard(RectTransform grid, InstructionStep step, int index)
        {
            // --- Card fill (shows only if the art is missing) ---
            var root = CreateRect("Card_" + (index + 1), grid);
            var fill = root.gameObject.AddComponent<Image>();
            fill.color = VoidColor;
            fill.raycastTarget = false;

            // --- Picture, edge to edge ---
            // Card and art are both 16:9, so stretching to the card does not distort it.
            var artRect = CreateRect("Illustration", root);
            StretchFill(artRect);
            var art = artRect.gameObject.AddComponent<Image>();
            art.type = Image.Type.Simple;
            art.raycastTarget = false;

            // --- Dark fade behind the words ---
            var fadeRect = CreateRect("Fade", root);
            fadeRect.anchorMin = Vector2.zero;
            fadeRect.anchorMax = new Vector2(1f, FadeHeightFraction);
            fadeRect.offsetMin = Vector2.zero;
            fadeRect.offsetMax = Vector2.zero;
            var fade = fadeRect.gameObject.AddComponent<Image>();
            fade.sprite = FadeSprite;
            fade.color = VoidColor;
            fade.raycastTarget = false;

            // --- Accent rail along the top edge ---
            var railRect = CreateRect("Accent", root);
            railRect.anchorMin = new Vector2(0f, 1f);
            railRect.anchorMax = new Vector2(1f, 1f);
            railRect.pivot = new Vector2(0.5f, 1f);
            railRect.anchoredPosition = Vector2.zero;
            railRect.sizeDelta = new Vector2(0f, AccentRailHeight);
            var rail = railRect.gameObject.AddComponent<Image>();
            rail.color = step.Accent;
            rail.raycastTarget = false;

            // --- Words ---
            // [UNITY] TMP rich text tints only the step number with the accent color.
            string numberTag = "<color=#" + ColorUtility.ToHtmlStringRGB(step.Accent) + ">" + (index + 1) + "</color>  ";
            var title = CreateText(root, "Title", numberTag + step.Title, 28, FontStyles.Bold);
            title.alignment = TextAlignmentOptions.BottomLeft;
            title.color = Color.white;
            title.enableWordWrapping = false;

            var body = CreateText(root, "Body", step.Body, 19, FontStyles.Normal);
            body.alignment = TextAlignmentOptions.BottomLeft;
            body.color = new Color(0.88f, 0.92f, 0.98f, 1f);
            body.enableWordWrapping = true;

            return new StepCard
            {
                Root = root,
                Illustration = art,
                Title = title,
                Body = body,
            };
        }

        /// <summary>
        /// Writes the controls line for the way this machine is played. Called from
        /// <see cref="Show"/> because the Editor's Force Mobile switch can change between joins.
        /// </summary>
        void RefreshControlsText()
        {
            if (_controlsText == null)
                return;

            // [TITAN-ORBIT] Same check the combat HUD uses to pick stick + FIRE over the mouse.
            _controlsText.text = TitanOrbitTouchPlay.IsActive
                ? Control("LEFT STICK", "Aim, push out to fly") + ControlSpacer
                  + Control("FIRE", "Hold to shoot") + ControlSpacer
                  + Control("BRAKES", "Stop")
                : Control("MOUSE", "Aim") + ControlSpacer
                  + Control("RIGHT CLICK", "Hold to fly") + ControlSpacer
                  + Control("LEFT CLICK", "Shoot") + ControlSpacer
                  + Control("CTRL", "Brakes on / off") + ControlSpacer
                  + Control("M", "Map");
        }

        /// <summary>Gap between two entries on the controls line.</summary>
        const string ControlSpacer = "<space=2em>";

        /// <summary>One controls entry: the key in ice blue, then what it does.</summary>
        static string Control(string key, string action)
        {
            return "<color=#7CC4FF><b>" + key + "</b></color>  " + action;
        }

        /// <summary>
        /// Packs the content cluster toward screen center and lays out the card grid.
        /// Order: HOW TO PLAY → cards → controls line → BUILDING GALAXY → combined load bar.
        /// </summary>
        void LayoutContent()
        {
            if (_contentRoot == null || _panelRoot == null || _cards.Count == 0)
                return;

            Canvas.ForceUpdateCanvases();

            // --- Content width from panel, capped ---
            float panelWidth = _panelRoot.rect.width;
            float panelHeight = _panelRoot.rect.height;
            if (panelWidth < 10f || panelHeight < 10f)
                return;

            float contentWidth = Mathf.Min(
                ContentMaxWidth,
                panelWidth * ContentWidthScreenFraction,
                panelWidth - ContentSidePadding * 2f);
            contentWidth = Mathf.Max(contentWidth, 480f);

            // --- Grid shape ---
            int columns = contentWidth < TwoColumnBelowWidth ? 2 : 3;
            int rows = Mathf.CeilToInt(_cards.Count / (float)columns);

            // --- Height used by everything that is not a card ---
            float chromeHeight =
                HowToHeight
                + SectionGap
                + SectionGap
                + ControlsHeight
                + SectionGap
                + TitleHeight
                + TitleToBarGap
                + ProgressBarHeight;

            // --- Card size: as wide as fits, then shrink if the rows are too tall ---
            // Shrinking keeps 16:9, so a short window gets smaller cards and never cropped art.
            float cardWidth = (contentWidth - CardGap * (columns - 1)) / columns;
            float cardHeight = cardWidth * CardAspect;
            float tallestCard =
                (panelHeight * MaxClusterScreenFraction - chromeHeight - CardGap * (rows - 1)) / rows;
            if (cardHeight > tallestCard)
            {
                cardHeight = Mathf.Max(tallestCard, 90f);
                cardWidth = cardHeight / CardAspect;
            }

            float gridWidth = cardWidth * columns + CardGap * (columns - 1);
            float gridHeight = cardHeight * rows + CardGap * (rows - 1);

            _contentRoot.sizeDelta = new Vector2(contentWidth, chromeHeight + gridHeight);
            _contentRoot.anchoredPosition = Vector2.zero;

            // --- Stack from top of content (y decreases downward; pivot is center) ---
            float yFromTop = 0f;

            PlaceTopBand(_howToText.rectTransform, contentWidth, HowToHeight, ref yFromTop);
            yFromTop += SectionGap;

            PlaceTopBand(_cardGrid, gridWidth, gridHeight, ref yFromTop);
            for (int i = 0; i < _cards.Count; i++)
            {
                // Left to right, then down: 1 2 3 on the first row, 4 5 6 on the second.
                float x = (i % columns) * (cardWidth + CardGap);
                float y = (i / columns) * (cardHeight + CardGap);

                RectTransform root = _cards[i].Root;
                root.anchorMin = new Vector2(0f, 1f);
                root.anchorMax = new Vector2(0f, 1f);
                root.pivot = new Vector2(0f, 1f);
                root.anchoredPosition = new Vector2(x, -y);
                root.sizeDelta = new Vector2(cardWidth, cardHeight);

                LayoutCardText(_cards[i], cardWidth);
            }

            yFromTop += SectionGap;

            PlaceTopBand(_controlsText.rectTransform, contentWidth, ControlsHeight, ref yFromTop);
            yFromTop += SectionGap;

            PlaceTopBand(_titleText.rectTransform, contentWidth, TitleHeight, ref yFromTop);
            yFromTop += TitleToBarGap;

            PlaceProgressBar(_loadBar, ref yFromTop);
        }

        /// <summary>
        /// Sizes one card's words to the card and stacks them up from the bottom edge:
        /// body first, then the title directly above it.
        /// </summary>
        static void LayoutCardText(StepCard card, float cardWidth)
        {
            // --- Font sizes follow the card, inside readable limits ---
            card.Title.fontSize = Mathf.Clamp(cardWidth * 0.05f, 16f, 30f);
            card.Body.fontSize = Mathf.Clamp(cardWidth * 0.034f, 12f, 20f);

            float textWidth = cardWidth - CardTextPadding * 2f;
            float bodyHeight = card.Body.GetPreferredValues(card.Body.text, textWidth, 0f).y;
            float titleHeight = card.Title.GetPreferredValues(card.Title.text, textWidth, 0f).y;

            // --- Bottom-up stack ---
            const float bottomPadding = 14f;
            const float titleGap = 2f;
            PlaceBottomBand(card.Body.rectTransform, bottomPadding, bodyHeight);
            PlaceBottomBand(card.Title.rectTransform, bottomPadding + bodyHeight + titleGap, titleHeight);
        }

        /// <summary>
        /// Stretches a rect across its card (minus the text padding) at a height above the bottom edge.
        /// </summary>
        static void PlaceBottomBand(RectTransform rect, float yFromBottom, float height)
        {
            rect.anchorMin = new Vector2(0f, 0f);
            rect.anchorMax = new Vector2(1f, 0f);
            rect.pivot = new Vector2(0.5f, 0f);
            rect.anchoredPosition = new Vector2(0f, yFromBottom);
            rect.sizeDelta = new Vector2(-CardTextPadding * 2f, height);
        }

        /// <summary>
        /// Places the combined load track (overlay is a child of the track) and advances
        /// <paramref name="yFromTop"/>.
        /// </summary>
        void PlaceProgressBar(ProgressBarUi bar, ref float yFromTop)
        {
            if (bar == null)
                return;

            bar.Track.anchorMin = new Vector2(0.5f, 1f);
            bar.Track.anchorMax = new Vector2(0.5f, 1f);
            bar.Track.pivot = new Vector2(0.5f, 1f);
            bar.Track.anchoredPosition = new Vector2(0f, -yFromTop);
            bar.Track.sizeDelta = new Vector2(ProgressBarWidth, ProgressBarHeight);
            yFromTop += ProgressBarHeight;
        }

        /// <summary>
        /// Places a centered band at the current top offset inside the content cluster,
        /// then advances <paramref name="yFromTop"/> by <paramref name="height"/>.
        /// </summary>
        static void PlaceTopBand(RectTransform rect, float width, float height, ref float yFromTop)
        {
            rect.anchorMin = new Vector2(0.5f, 1f);
            rect.anchorMax = new Vector2(0.5f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, -yFromTop);
            rect.sizeDelta = new Vector2(width, height);
            yFromTop += height;
        }

        /// <summary>Assigns each card's picture (or keeps a slate tint if the art is missing).</summary>
        void ApplyInstructionSprites()
        {
            for (int i = 0; i < _cards.Count; i++)
            {
                Image image = _cards[i].Illustration;
                if (image == null)
                    continue;

                Sprite sprite = LoadSprite(Steps[i].SpriteResourcePath);
                image.sprite = sprite;
                image.color = sprite != null ? Color.white : new Color(0.18f, 0.22f, 0.32f, 1f);
            }
        }

        /// <summary>
        /// Loads one card picture from Resources and wraps the whole texture in a Sprite.
        /// Cached, so a second join in the same session does not load it again.
        /// </summary>
        /// <param name="resourcePath">Path under a Resources folder, without the extension.</param>
        /// <returns>The sprite, or null when the file is missing (a warning is logged).</returns>
        Sprite LoadSprite(string resourcePath)
        {
            if (string.IsNullOrEmpty(resourcePath))
                return null;

            if (_spriteCache.TryGetValue(resourcePath, out Sprite cached) && cached != null)
                return cached;

            Sprite sprite = null;
            Texture2D texture = Resources.Load<Texture2D>(resourcePath);
            if (texture != null)
            {
                sprite = Sprite.Create(
                    texture,
                    new Rect(0f, 0f, texture.width, texture.height),
                    new Vector2(0.5f, 0.5f),
                    100f);
            }
            else
            {
                // Fallback if imported as Sprite only.
                sprite = Resources.Load<Sprite>(resourcePath);
            }

            if (sprite == null)
                Debug.LogWarning("[LoadingScreen] Missing instruction art at Resources/" + resourcePath);

            _spriteCache[resourcePath] = sprite;
            return sprite;
        }

        /// <summary>Creates an empty RectTransform child.</summary>
        static RectTransform CreateRect(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            return go.GetComponent<RectTransform>();
        }

        /// <summary>Creates a TMP label under <paramref name="parent"/>.</summary>
        static TextMeshProUGUI CreateText(Transform parent, string name, string text, float size, FontStyles style)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.fontSize = size;
            tmp.fontStyle = style;
            tmp.raycastTarget = false;
            return tmp;
        }

        /// <summary>Stretches a rect to its parent with optional padding.</summary>
        static void StretchFill(RectTransform rect, float left = 0f, float right = 0f, float top = 0f, float bottom = 0f)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(left, bottom);
            rect.offsetMax = new Vector2(-right, -top);
        }
    }
}
