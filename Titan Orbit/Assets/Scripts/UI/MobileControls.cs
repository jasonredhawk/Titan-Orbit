using TitanOrbit.Core;
using TitanOrbit.Game;
using TitanOrbit.Input;
using TitanOrbit.Shared;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Phone combat overlay: floating left stick, FIRE hold, and a BRAKES / BOOST / ROCKET cluster.
    /// Builds missing chrome at runtime so SampleScene does not need a hand-authored button tree.
    /// Shows when <see cref="TitanOrbitTouchPlay.IsActive"/> or Force Mobile is on.
    /// Stays hidden on the main menu, loading screen, and team pick. The controls appear with
    /// the match HUD, once the local ship has spawned.
    /// Hides stick / FIRE while death, expanded map, comms, or the orbit station is open.
    /// Client presentation only — flight still goes through <see cref="PlayerInputHandler"/>.
    /// </summary>
    [DefaultExecutionOrder(-10090)]
    public class MobileControls : MonoBehaviour
    {
        [Header("Mobile Controls")]
        [Tooltip("Full-stretch panel under this component (used as input + canvas root).")]
        [SerializeField] private GameObject mobileControlsPanel;
        [Tooltip("Canvas that holds mobile-only touch buttons. Hidden on desktop unless Force Mobile.")]
        [SerializeField] private Canvas mobileTouchCanvas;
        [Tooltip("Optional: gameplay HUD that should only appear on desktop (disabled when mobile HUD is shown).")]
        [SerializeField] private Canvas classicHudCanvas;
        [Tooltip("When classic HUD is assigned, disable it while the mobile touch canvas is active.")]
        [SerializeField] private bool disableClassicHudWhileMobileActive = true;

        [Header("Shoot exclusions")]
        [Tooltip("UI rects that must not plant the stick (FIRE and the action cluster).")]
        [SerializeField] private RectTransform[] shootZoneExclusions;

        [Header("Settings")]
        [SerializeField] private bool forceMobileControls;
        [SerializeField] private float joystickRadius = 72f;

        /// <summary>Live touch sampler. Added at runtime if the scene object lacks one.</summary>
        private MobileInputHandler mobileInputHandler;
        /// <summary>True after Initialize wired the handler once.</summary>
        private bool wired;
        /// <summary>Safe-area padded root for FIRE / cluster / stick chrome.</summary>
        private RectTransform _safeAreaRoot;
        /// <summary>FIRE hold rect — also the shoot exclusion.</summary>
        private RectTransform _fireRect;
        /// <summary>FULL / EXIT chip. WebGL page hit-tests this rect on pointerdown.</summary>
        private RectTransform _fullscreenRect;
        /// <summary>Label on the FULL chip so it can flip to EXIT.</summary>
        private TextMeshProUGUI _fullscreenLabel;
        /// <summary>Full-screen veil shown on portrait WebGL / Force Mobile.</summary>
        private GameObject _rotateVeil;
        /// <summary>Cluster + FIRE parent so overlays can hide combat thumbs together.</summary>
        private CanvasGroup _combatGroup;

        static readonly Color GlassFill = new Color(0.012f, 0.016f, 0.028f, 0.88f);
        static readonly Color IceRail = new Color(0.35f, 0.72f, 0.95f, 0.95f);
        static readonly Color BodyText = new Color(0.88f, 0.92f, 0.98f, 1f);
        static readonly Color FireFill = new Color(0.08f, 0.04f, 0.05f, 0.90f);
        static readonly Color FireRail = new Color(0.95f, 0.42f, 0.38f, 0.95f);

        /// <summary>[UNITY] Wire handler and build chrome before the first Update.</summary>
        private void Awake()
        {
            TryWireMobileControls();
        }

        /// <summary>[UNITY] Re-wire if the object was disabled and enabled again.</summary>
        private void OnEnable()
        {
            TryWireMobileControls();
        }

        /// <summary>[UNITY] Drop Editor Force Mobile so the next desktop Play is mouse-aim again.</summary>
        private void OnDisable()
        {
            MobileInputHandler.SetForceTouchSteer(false);
            TitanOrbitTouchPlay.SetEditorForce(false);
        }

        /// <summary>
        /// Shows or hides the overlay for this machine, locks native landscape, and
        /// finishes wiring after other Awakes have created EventSystem / HUD.
        /// </summary>
        private void Start()
        {
            // --- Who sees the touch HUD ---
            bool showMobileHud = TitanOrbitTouchPlay.IsActive || forceMobileControls;

            GameObject mobileRoot = mobileTouchCanvas != null ? mobileTouchCanvas.gameObject : mobileControlsPanel;
            if (mobileRoot != null)
                mobileRoot.SetActive(showMobileHud);

            if (classicHudCanvas != null && disableClassicHudWhileMobileActive)
                classicHudCanvas.gameObject.SetActive(!showMobileHud);

            bool editorForce = forceMobileControls && !Application.isMobilePlatform;
            MobileInputHandler.SetForceTouchSteer(editorForce);
            TitanOrbitTouchPlay.SetEditorForce(editorForce || (forceMobileControls && Application.isEditor));

            if (showMobileHud)
                TitanOrbitTouchPlay.ApplyNativeLandscapeLock();

            TryWireMobileControls();
        }

        /// <summary>
        /// Hides combat thumbs on the menus and under full-screen overlays, and shows the
        /// rotate veil in portrait.
        /// Runs after HUDController flags have been written this frame.
        /// </summary>
        private void LateUpdate()
        {
            if (!wired)
                return;
            if (!(TitanOrbitTouchPlay.IsActive || forceMobileControls))
                return;

            // The stick visual checks the same flag itself.
            bool inMatch = NceGameFlowController.IsGameplayHudVisible;
            mobileInputHandler.SetControlsShown(inMatch);

            ApplySafeArea();
            RefreshRotateVeil();
            RefreshCombatChromeVisibility(inMatch);
            RefreshFullscreenChip(inMatch);
        }

        /// <summary>
        /// One-time setup: overlay canvas, safe area, FIRE cluster, stick visual, handler.
        /// Safe to call from Awake, OnEnable, and Start.
        /// </summary>
        private void TryWireMobileControls()
        {
            if (wired) return;

            RectTransform panelRect = mobileControlsPanel != null
                ? mobileControlsPanel.GetComponent<RectTransform>()
                : GetComponent<RectTransform>();

            if (panelRect == null)
            {
                Debug.LogWarning("MobileControls: assign Mobile Controls Panel (full-stretch RectTransform).");
                return;
            }

            Canvas canvas = mobileTouchCanvas != null ? mobileTouchCanvas : GetComponentInParent<Canvas>();
            ConfigureOverlayCanvas(canvas);

            if (canvas != null && canvas.GetComponent<GraphicRaycaster>() == null)
                canvas.gameObject.AddComponent<GraphicRaycaster>();

            EnsureEventSystemExists();
            EnsureSafeAreaRoot(canvas != null ? canvas.transform : panelRect);
            EnsureCombatChrome();
            EnsureSteerVisualLayer(canvas != null ? canvas.transform : panelRect);
            EnsureRotateVeil(canvas != null ? canvas.transform : panelRect);

            mobileInputHandler = gameObject.GetComponent<MobileInputHandler>();
            if (mobileInputHandler == null)
                mobileInputHandler = gameObject.AddComponent<MobileInputHandler>();

            RectTransform[] exclusions = BuildExclusionList();
            mobileInputHandler.Initialize(_fireRect, null, null, joystickRadius, exclusions);
            mobileInputHandler.SetRootCanvasForUiTests(canvas);

            WireButtonHandlers();

            if (canvas != null && canvas.GetComponent<CanvasScaler>() == null)
            {
                var scaler = canvas.gameObject.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920, 1080);
                scaler.matchWidthOrHeight = 0.5f;
            }

            wired = true;
        }

        /// <summary>
        /// World Space with no camera cannot place overlay buttons. Force Screen Space Overlay
        /// and a high sort so FIRE sits above the gameplay HUD.
        /// </summary>
        static void ConfigureOverlayCanvas(Canvas canvas)
        {
            if (canvas == null)
                return;
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 100;
            canvas.worldCamera = null;
        }

        /// <summary>Creates a stretch root padded to <see cref="Screen.safeArea"/>.</summary>
        void EnsureSafeAreaRoot(Transform canvasTransform)
        {
            if (canvasTransform == null)
                return;

            Transform existing = canvasTransform.Find("SafeArea");
            GameObject go = existing != null ? existing.gameObject : new GameObject("SafeArea");
            if (existing == null)
            {
                go.transform.SetParent(canvasTransform, false);
                go.transform.SetAsFirstSibling();
            }

            _safeAreaRoot = go.GetComponent<RectTransform>();
            if (_safeAreaRoot == null)
                _safeAreaRoot = go.AddComponent<RectTransform>();
            ApplySafeArea();
        }

        /// <summary>Maps Screen.safeArea into anchors so notches do not cover FIRE or the stick.</summary>
        void ApplySafeArea()
        {
            if (_safeAreaRoot == null)
                return;

            Rect safe = Screen.safeArea;
            float w = Mathf.Max(1f, Screen.width);
            float h = Mathf.Max(1f, Screen.height);
            _safeAreaRoot.anchorMin = new Vector2(safe.xMin / w, safe.yMin / h);
            _safeAreaRoot.anchorMax = new Vector2(safe.xMax / w, safe.yMax / h);
            _safeAreaRoot.offsetMin = Vector2.zero;
            _safeAreaRoot.offsetMax = Vector2.zero;
            _safeAreaRoot.pivot = new Vector2(0.5f, 0.5f);
        }

        /// <summary>
        /// Builds FIRE + BRAKES / BOOST / ROCKET if the scene still has the old AIR BRAKES chip.
        /// Reparents existing AirBrakesToggle into the cluster when present.
        /// </summary>
        void EnsureCombatChrome()
        {
            if (_safeAreaRoot == null)
                return;

            Transform combat = _safeAreaRoot.Find("CombatChrome");
            GameObject combatGo = combat != null ? combat.gameObject : new GameObject("CombatChrome");
            if (combat == null)
                combatGo.transform.SetParent(_safeAreaRoot, false);

            RectTransform combatRt = combatGo.GetComponent<RectTransform>();
            if (combatRt == null)
                combatRt = combatGo.AddComponent<RectTransform>();
            StretchFull(combatRt);

            _combatGroup = combatGo.GetComponent<CanvasGroup>();
            if (_combatGroup == null)
                _combatGroup = combatGo.AddComponent<CanvasGroup>();
            _combatGroup.blocksRaycasts = true;
            _combatGroup.interactable = true;

            // --- FIRE ---
            // Left of the 333px minimap / leaderboard column, above the upgrade strip.
            // Sitting at y=352 put FIRE and the cluster on top of the leaderboard.
            const float rightHudClearX = 349f;
            const float fireY = 156f;
            const float fireSize = 176f;
            const float clusterY = 344f;
            _fireRect = EnsureHudButton(
                combatRt,
                "FireButton",
                "FIRE",
                FireFill,
                FireRail,
                new Vector2(1f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 0f),
                new Vector2(-rightHudClearX, fireY),
                new Vector2(fireSize, fireSize));

            if (_fireRect.GetComponent<MobileShootHoldRelay>() == null)
                _fireRect.gameObject.AddComponent<MobileShootHoldRelay>();

            // --- Cluster above FIRE, still left of the leaderboard ---
            RectTransform brakes = EnsureHudButton(
                combatRt,
                "AirBrakesToggle",
                "BRAKES",
                GlassFill,
                IceRail,
                new Vector2(1f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 0f),
                new Vector2(-(rightHudClearX + 240f), clusterY),
                new Vector2(112f, 72f));
            if (brakes.GetComponent<MobileSpaceBrakesToggle>() == null)
                brakes.gameObject.AddComponent<MobileSpaceBrakesToggle>();

            RectTransform boost = EnsureHudButton(
                combatRt,
                "OverdriveHold",
                "BOOST",
                GlassFill,
                IceRail,
                new Vector2(1f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 0f),
                new Vector2(-(rightHudClearX + 120f), clusterY),
                new Vector2(112f, 72f));
            if (boost.GetComponent<MobileOverdriveHoldRelay>() == null)
                boost.gameObject.AddComponent<MobileOverdriveHoldRelay>();

            RectTransform rocket = EnsureHudButton(
                combatRt,
                "RocketTap",
                "ROCKET",
                GlassFill,
                IceRail,
                new Vector2(1f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 0f),
                new Vector2(-rightHudClearX, clusterY),
                new Vector2(112f, 72f));
            if (rocket.GetComponent<MobileRocketTapRelay>() == null)
                rocket.gameObject.AddComponent<MobileRocketTapRelay>();

            // Hide the old scene AIR BRAKES chip if it still lives on the panel.
            HideLegacyBrakesChip(brakes);

            // --- FULLSCREEN ---
            // Top-left corner. Top-center covered the SPD / ACC bars. Left-column
            // chips start at y=-168, so this 56px chip stays above them.
            _fullscreenRect = EnsureHudButton(
                _safeAreaRoot,
                "FullscreenTap",
                "FULL",
                GlassFill,
                IceRail,
                new Vector2(0f, 1f),
                new Vector2(0f, 1f),
                new Vector2(0f, 1f),
                new Vector2(16f, -12f),
                new Vector2(112f, 56f));
            if (_fullscreenRect.GetComponent<MobileFullscreenTap>() == null)
                _fullscreenRect.gameObject.AddComponent<MobileFullscreenTap>();
            Transform fullLabel = _fullscreenRect.Find("Text");
            _fullscreenLabel = fullLabel != null ? fullLabel.GetComponent<TextMeshProUGUI>() : null;
        }

        /// <summary>
        /// Finds or creates a dark-glass HUD button with an uppercase label and ice rail.
        /// Reparents a scene / editor-menu button of the same name so we do not spawn duplicates.
        /// </summary>
        RectTransform EnsureHudButton(
            RectTransform parent,
            string name,
            string label,
            Color fill,
            Color rail,
            Vector2 anchorMin,
            Vector2 anchorMax,
            Vector2 pivot,
            Vector2 anchoredPos,
            Vector2 size)
        {
            Transform existing = parent.Find(name);
            if (existing == null && mobileControlsPanel != null)
                existing = mobileControlsPanel.transform.Find(name);
            if (existing == null && _safeAreaRoot != null)
            {
                Transform combat = _safeAreaRoot.Find("CombatChrome");
                if (combat != null)
                    existing = combat.Find(name);
            }
            GameObject go = existing != null ? existing.gameObject : new GameObject(name);
            if (existing == null)
                go.transform.SetParent(parent, false);
            else if (existing.parent != parent)
                existing.SetParent(parent, false);

            RectTransform rt = go.GetComponent<RectTransform>();
            if (rt == null)
                rt = go.AddComponent<RectTransform>();
            rt.anchorMin = anchorMin;
            rt.anchorMax = anchorMax;
            rt.pivot = pivot;
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;

            Image img = go.GetComponent<Image>();
            if (img == null)
                img = go.AddComponent<Image>();
            img.color = fill;
            img.raycastTarget = true;

            Transform railT = go.transform.Find("Rail");
            GameObject railGo = railT != null ? railT.gameObject : new GameObject("Rail");
            if (railT == null)
                railGo.transform.SetParent(go.transform, false);
            RectTransform railRt = railGo.GetComponent<RectTransform>();
            if (railRt == null)
                railRt = railGo.AddComponent<RectTransform>();
            railRt.anchorMin = new Vector2(0f, 1f);
            railRt.anchorMax = new Vector2(1f, 1f);
            railRt.pivot = new Vector2(0.5f, 1f);
            railRt.offsetMin = new Vector2(6f, -4f);
            railRt.offsetMax = new Vector2(-6f, -1f);
            Image railImg = railGo.GetComponent<Image>();
            if (railImg == null)
                railImg = railGo.AddComponent<Image>();
            railImg.color = rail;
            railImg.raycastTarget = false;

            Transform labelT = go.transform.Find("Text");
            if (labelT == null)
                labelT = go.transform.Find("Label");
            GameObject labelGo = labelT != null ? labelT.gameObject : new GameObject("Text");
            if (labelT == null)
                labelGo.transform.SetParent(go.transform, false);
            RectTransform labelRt = labelGo.GetComponent<RectTransform>();
            if (labelRt == null)
                labelRt = labelGo.AddComponent<RectTransform>();
            StretchFull(labelRt);
            TextMeshProUGUI tmp = labelGo.GetComponent<TextMeshProUGUI>();
            if (tmp == null)
                tmp = labelGo.AddComponent<TextMeshProUGUI>();
            tmp.text = label;
            tmp.fontSize = name == "FireButton" ? 28f : 20f;
            tmp.fontStyle = FontStyles.Bold;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = BodyText;
            tmp.raycastTarget = false;
            tmp.characterSpacing = 1.2f;

            return rt;
        }

        /// <summary>Old SampleScene brakes sat bottom-left and stole stick plants. Hide that chip.</summary>
        void HideLegacyBrakesChip(RectTransform newBrakes)
        {
            if (mobileControlsPanel == null)
                return;
            Transform legacy = mobileControlsPanel.transform.Find("AirBrakesToggle");
            if (legacy != null && legacy != newBrakes.transform)
                legacy.gameObject.SetActive(false);
        }

        /// <summary>FIRE + cluster rects so a press on those buttons never plants the stick.</summary>
        RectTransform[] BuildExclusionList()
        {
            var list = new System.Collections.Generic.List<RectTransform>(8);
            if (_fireRect != null)
                list.Add(_fireRect);
            if (_safeAreaRoot != null)
            {
                Transform combat = _safeAreaRoot.Find("CombatChrome");
                if (combat != null)
                {
                    AddIfPresent(list, combat, "AirBrakesToggle");
                    AddIfPresent(list, combat, "OverdriveHold");
                    AddIfPresent(list, combat, "RocketTap");
                }
            }
            if (_fullscreenRect != null && !list.Contains(_fullscreenRect))
                list.Add(_fullscreenRect);
            else if (_safeAreaRoot != null)
                AddIfPresent(list, _safeAreaRoot, "FullscreenTap");
            if (shootZoneExclusions != null)
            {
                for (int i = 0; i < shootZoneExclusions.Length; i++)
                {
                    if (shootZoneExclusions[i] != null && !list.Contains(shootZoneExclusions[i]))
                        list.Add(shootZoneExclusions[i]);
                }
            }
            return list.ToArray();
        }

        /// <summary>Adds a named child rect to the exclusion list when it exists.</summary>
        static void AddIfPresent(System.Collections.Generic.List<RectTransform> list, Transform parent, string childName)
        {
            Transform t = parent.Find(childName);
            if (t == null)
                return;
            RectTransform rt = t as RectTransform;
            if (rt != null && !list.Contains(rt))
                list.Add(rt);
        }

        /// <summary>Connects FIRE / BOOST / ROCKET relays to the live handler.</summary>
        void WireButtonHandlers()
        {
            if (mobileInputHandler == null || _safeAreaRoot == null)
                return;
            Transform combat = _safeAreaRoot.Find("CombatChrome");
            if (combat == null)
                return;

            var fire = combat.Find("FireButton")?.GetComponent<MobileShootHoldRelay>();
            fire?.SetHandler(mobileInputHandler);
            var boost = combat.Find("OverdriveHold")?.GetComponent<MobileOverdriveHoldRelay>();
            boost?.SetHandler(mobileInputHandler);
            var rocket = combat.Find("RocketTap")?.GetComponent<MobileRocketTapRelay>();
            rocket?.SetHandler(mobileInputHandler);
        }

        /// <summary>Stick ring / line overlay. Does not block raycasts.</summary>
        static void EnsureSteerVisualLayer(Transform canvasTransform)
        {
            if (canvasTransform == null)
                return;

            Transform existing = canvasTransform.Find("SteerVisual");
            if (existing != null)
            {
                if (existing.GetComponent<MobileSteerVisualUI>() == null)
                    existing.gameObject.AddComponent<MobileSteerVisualUI>();
                return;
            }

            GameObject go = new GameObject("SteerVisual");
            go.transform.SetParent(canvasTransform, false);
            go.transform.SetAsLastSibling();
            RectTransform rt = go.AddComponent<RectTransform>();
            StretchFull(rt);
            go.AddComponent<MobileSteerVisualUI>();
        }

        /// <summary>
        /// Updates FULL / EXIT and publishes the chip rect for the WebGL gesture path.
        /// Hidden on the menus. The portrait rotate veil also blocks it.
        /// </summary>
        /// <param name="inMatch">True while the match HUD is on screen.</param>
        void RefreshFullscreenChip(bool inMatch)
        {
            if (_fullscreenRect == null)
                return;

            if (_fullscreenRect.gameObject.activeSelf != inMatch)
                _fullscreenRect.gameObject.SetActive(inMatch);

            if (_fullscreenLabel != null)
                _fullscreenLabel.text = TitanOrbitFullscreen.IsActive ? "EXIT" : "FULL";

            Canvas canvas = mobileTouchCanvas != null ? mobileTouchCanvas : GetComponentInParent<Canvas>();
            // A hidden chip must not leave its tap area behind on the web page.
            bool publish = inMatch && !TitanOrbitTouchPlay.IsPortrait;
            if (publish)
                TitanOrbitFullscreen.PublishButtonRect(_fullscreenRect, canvas);
            else
                TitanOrbitFullscreen.PublishButtonRect(null, canvas);
        }

        /// <summary>Portrait veil: ROTATE TO LANDSCAPE. Hidden in landscape.</summary>
        void EnsureRotateVeil(Transform canvasTransform)
        {
            if (canvasTransform == null)
                return;

            Transform existing = canvasTransform.Find("RotateVeil");
            GameObject go = existing != null ? existing.gameObject : new GameObject("RotateVeil");
            if (existing == null)
                go.transform.SetParent(canvasTransform, false);
            go.transform.SetAsLastSibling();

            RectTransform rt = go.GetComponent<RectTransform>();
            if (rt == null)
                rt = go.AddComponent<RectTransform>();
            StretchFull(rt);

            Image img = go.GetComponent<Image>();
            if (img == null)
                img = go.AddComponent<Image>();
            img.color = new Color(0.012f, 0.016f, 0.028f, 0.94f);
            img.raycastTarget = true;

            Transform labelT = go.transform.Find("Label");
            GameObject labelGo = labelT != null ? labelT.gameObject : new GameObject("Label");
            if (labelT == null)
                labelGo.transform.SetParent(go.transform, false);
            RectTransform labelRt = labelGo.GetComponent<RectTransform>();
            if (labelRt == null)
                labelRt = labelGo.AddComponent<RectTransform>();
            StretchFull(labelRt);
            TextMeshProUGUI tmp = labelGo.GetComponent<TextMeshProUGUI>();
            if (tmp == null)
                tmp = labelGo.AddComponent<TextMeshProUGUI>();
            tmp.text = "ROTATE TO LANDSCAPE";
            tmp.fontSize = 36f;
            tmp.fontStyle = FontStyles.Bold;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = BodyText;
            tmp.raycastTarget = false;

            _rotateVeil = go;
            go.SetActive(false);
        }

        /// <summary>Shows the veil when the phone is held upright. Native lock usually prevents this.</summary>
        void RefreshRotateVeil()
        {
            if (_rotateVeil == null)
                return;
            bool show = TitanOrbitTouchPlay.IsPortrait;
            if (_rotateVeil.activeSelf != show)
                _rotateVeil.SetActive(show);
        }

        /// <summary>
        /// Combat thumbs hide on the menus, and while death, expanded map, comms, or the moon
        /// store is up, so those screens stay tappable.
        /// </summary>
        /// <param name="inMatch">True while the match HUD is on screen.</param>
        void RefreshCombatChromeVisibility(bool inMatch)
        {
            if (_combatGroup == null)
                return;

            bool hide = !inMatch
                || HUDController.LocalPlayerDeathHidesHud
                || HUDController.MinimapExpandedObscuresHud
                || HUDController.CommsMatrixObscuresHud
                || HUDController.ShipUpgradeTreeObscuresHud
                || MoonOrbitClientState.IsOrbitMenuVisible
                || TitanOrbitTouchPlay.IsPortrait;

            _combatGroup.alpha = hide ? 0f : 1f;
            _combatGroup.blocksRaycasts = !hide;
            _combatGroup.interactable = !hide;

            if (hide && mobileInputHandler != null)
            {
                mobileInputHandler.SetShootHeld(false);
                mobileInputHandler.SetOverdriveHeld(false);
            }
        }

        /// <summary>Creates an EventSystem if the scene has none (needed for FIRE / HUD clicks).</summary>
        private static void EnsureEventSystemExists()
        {
            if (EventSystem.current != null)
                return;
            if (Object.FindAnyObjectByType<EventSystem>(FindObjectsInactive.Include) != null)
                return;

            GameObject es = new GameObject("EventSystem");
            es.AddComponent<EventSystem>();
            es.AddComponent<InputSystemUIInputModule>();
        }

        /// <summary>Stretches a RectTransform to its parent.</summary>
        static void StretchFull(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            rt.pivot = new Vector2(0.5f, 0.5f);
        }
    }
}
