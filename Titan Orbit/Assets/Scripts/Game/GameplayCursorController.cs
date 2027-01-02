using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.Input;
using TitanOrbit.NetCode;
using TitanOrbit.Shared;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Client-only mouse pointer. Hides the OS pointer while flying and draws a
    /// screen-space reticle that follows the mouse: general crosshair, MEGA reticle, or
    /// MEGA+Shift auto-target. Menus, loading, death, and match-end show the custom menu
    /// pointer instead, and so does hovering a HUD button or the minimap in flight.
    /// Touch UI leaves the OS default alone.
    /// <para>
    /// [TITAN-ORBIT] We do <em>not</em> use <c>Cursor.SetCursor</c> for the combat look.
    /// Windows hardware cursors are capped at 32×32 (thin line art vanishes), so a UI Image
    /// is the reticle the player sees. Aim still uses the OS mouse position via
    /// <see cref="PlayerInputHandler"/>.
    /// </para>
    /// <para>
    /// The menu pointer <em>is</em> a hardware cursor. Its art is drawn at 32×32 for that
    /// cap, and a hardware cursor keeps moving while loading stalls the frame rate.
    /// </para>
    /// Presentation only — no ECS writes, no ghosts, no RPCs. Lives on NceGameRoot.
    /// Dedicated-server processes disable immediately.
    /// Paired with <see cref="EcsGameBridge.TryGetLocalMegaShipState"/> and
    /// <see cref="PlayerInputHandler.OverdriveHeld"/>.
    /// </summary>
    [DefaultExecutionOrder(67000)]
    public class GameplayCursorController : MonoBehaviour
    {
        /// <summary>
        /// Which pointer is showing. Sprite / OS-visibility swaps only when this changes.
        /// Position still updates every LateUpdate while a combat reticle is up.
        /// </summary>
        enum GameplayCursorMode
        {
            /// <summary>Plain OS pointer — touch play only.</summary>
            SystemDefault = 0,

            /// <summary>Flying a normal L1–L6 family hull.</summary>
            General = 1,

            /// <summary>Flying a MEGA with Shift up (guns follow the cursor).</summary>
            Mega = 2,

            /// <summary>MEGA with Shift held: hull heading locked, every gun on the mouse (or auto-targeting if the GameManager checkbox is on).</summary>
            MegaShift = 3,

            /// <summary>Custom arrow — menus, loading, death, match-end, no local ship, or hovering the HUD.</summary>
            Menu = 4,
        }

        /// <summary>
        /// Editor / scene paths for the three copied CleanFlatIcon line-aim textures.
        /// Used when Inspector slots are empty (runtime <c>AddComponent</c> without wiring).
        /// </summary>
        public const string GeneralCursorAssetPath = "Assets/Art/Cursors/cursor_general.png";

        /// <summary>MEGA reticle path. See <see cref="GeneralCursorAssetPath"/>.</summary>
        public const string MegaCursorAssetPath = "Assets/Art/Cursors/cursor_mega.png";

        /// <summary>MEGA+Shift auto-target reticle path (the file kept its old name). See <see cref="GeneralCursorAssetPath"/>.</summary>
        public const string MegaManualCursorAssetPath = "Assets/Art/Cursors/cursor_mega_manual.png";

        /// <summary>
        /// Menu pointer path under a Resources folder. Loaded by name so player builds get
        /// it without a scene reference.
        /// </summary>
        const string MenuCursorResourcePath = "UI/cursor_menu";

        /// <summary>Click point in the menu pointer texture: the arrow tip, in pixels from the top-left.</summary>
        static readonly Vector2 MenuCursorHotspot = new Vector2(2f, 2f);

        /// <summary>On-screen size of every aim reticle in overlay pixels. The menu pointer has its own size.</summary>
        const float CursorSizePixels = 40f;

        /// <summary>
        /// How long the menu pointer stays after the mouse leaves the HUD. Upgrade-bar chips
        /// have gaps between them, so without this the pointer strobes along the row.
        /// </summary>
        const float UiHoverLingerSeconds = 0.08f;

        /// <summary>Ice-cyan tint so white pack icons read as HUD chrome on the dark map.</summary>
        static readonly Color ReticleColor = new Color(0.45f, 0.92f, 1f, 1f);

        /// <summary>Near-black duplicate behind the reticle so it stays visible over bright planets.</summary>
        internal static readonly Color ShadowColor = new Color(0.02f, 0.04f, 0.08f, 0.9f);

        [Header("Cursor textures")]
        /// <summary>
        /// Simple line crosshair for a normal family hull. Read/Write should stay on so
        /// we can <see cref="Sprite.Create"/> a runtime sprite for the HUD Image.
        /// </summary>
        [SerializeField] Texture2D generalCursor;

        /// <summary>Heavier capital-ship reticle while flying a MEGA without Shift.</summary>
        [SerializeField] Texture2D megaCursor;

        /// <summary>Tighter lock / bullseye while MEGA Shift auto-target is held.</summary>
        [SerializeField] Texture2D megaManualCursor;

        /// <summary>
        /// Optional override for the menu pointer. Empty uses <see cref="MenuCursorResourcePath"/>.
        /// Must be a readable 32×32 Cursor-type texture.
        /// </summary>
        [SerializeField] Texture2D menuCursor;

        /// <summary>
        /// Last mode we applied. Starts as an unused sentinel so the first LateUpdate
        /// always applies (we never assume the OS arrow is already showing).
        /// </summary>
        GameplayCursorMode _appliedMode = (GameplayCursorMode)(-1);

        /// <summary>Unscaled time until which the last HUD hover still counts. See <see cref="UiHoverLingerSeconds"/>.</summary>
        float _uiHoverUntil;

        /// <summary>Same NceGameRoot input reader — Shift maps to <see cref="PlayerInputHandler.OverdriveHeld"/>.</summary>
        PlayerInputHandler _input;

        /// <summary>Join Game overlay on this root (null if the browser was never added).</summary>
        JoinGameBrowserController _joinBrowser;

        /// <summary>Main-menu / loading flow on this root (null if missing).</summary>
        NceGameFlowController _flow;

        /// <summary>Overlay canvas that owns the reticle. No GraphicRaycaster — it must not steal HUD clicks.</summary>
        Canvas _cursorCanvas;

        /// <summary>Root rect we park on the mouse pixel (pivot centre = aim hotspot).</summary>
        RectTransform _cursorRoot;

        /// <summary>Dark copy of the reticle, slightly larger, for contrast.</summary>
        Image _shadowImage;

        /// <summary>Tinted combat reticle the player sees.</summary>
        Image _reticleImage;

        /// <summary>One small reticle per titan gun, shown on its auto-target while Shift is held.</summary>
        MegaShipTargetReticles _targetReticles;

        Sprite _generalSprite;
        Sprite _megaSprite;
        Sprite _megaManualSprite;

        /// <summary>
        /// [UNITY] Domain Reload off leaves static overlay flags hot. Clear them so a leftover
        /// death / match-end / orbit-menu flag from the last Play Mode session cannot pin the OS arrow.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void ResetStaticsBeforeSceneLoad()
        {
            DeathScreenController.ClearShowingFlag();
            MatchEndScreenController.ClearShowingFlag();
            PlayerEliminatedScreenController.ClearShowingFlag();
            MoonOrbitClientState.SetOrbitMenuVisible(false);
        }

        /// <summary>
        /// [UNITY] Awake runs when NceGameRoot wakes. Dedicated-server processes have no
        /// hardware cursor, so we disable and leave the OS pointer alone.
        /// </summary>
        void Awake()
        {
            // [EDITOR] Unity also defines UNITY_SERVER in the Editor while the build target is
            // Dedicated Server. Play Mode there still has a player, so only strip real servers.
#if UNITY_SERVER && !UNITY_EDITOR
            enabled = false;
            return;
#endif
            // --- Dedicated server / headless ---
            // [TITAN-ORBIT] Editor Play Mode can host a server world on the same process.
            // ShouldRunClientPresentation is false only on a true dedicated-server binary.
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
            {
                enabled = false;
                return;
            }

            // --- Cache neighbors on this GameObject ---
            // GetComponent is fine once in Awake. LateUpdate must stay allocation-free.
            _input = GetComponent<PlayerInputHandler>();
            _joinBrowser = GetComponent<JoinGameBrowserController>();
            _flow = GetComponent<NceGameFlowController>();

            TryLoadDefaultTexturesIfMissing();
            BuildSprites();
            EnsureCursorUi();
            HideReticle();

            _targetReticles = GetComponent<MegaShipTargetReticles>();
            if (_targetReticles == null)
                _targetReticles = gameObject.AddComponent<MegaShipTargetReticles>();
            _targetReticles.SetSprite(_megaManualSprite);
        }

        /// <summary>
        /// After every gameplay Update (input + overlay show/hide). Resolves the mode,
        /// swaps the reticle when it changes, and follows the mouse while flying.
        /// </summary>
        void LateUpdate()
        {
            GameplayCursorMode mode = ResolveMode();

            // --- HUD hover ---
            // Only the picture changes. The ship still aims at the mouse, and the titan
            // guns below keep the mode they had, so their target reticles stay up.
            GameplayCursorMode next = mode;
            if (mode != GameplayCursorMode.SystemDefault && IsHoveringHud())
                next = GameplayCursorMode.Menu;

            if (next != _appliedMode)
            {
                ApplyMode(next);
                _appliedMode = next;
            }

            // --- Follow the mouse ---
            // Screen Space Overlay world position is the pixel. Pivot is centred so the
            // reticle sits on the same point PlayerInputHandler unprojects for aim.
            bool haveMouse = TryReadMouseScreen(out Vector2 screen);
            if (next != GameplayCursorMode.SystemDefault && haveMouse)
                _cursorRoot.position = screen;

            // --- Per-gun target reticles ---
            // They leave from this cursor. Touch play has none, so they leave from the ship.
            if (_targetReticles != null)
            {
                _targetReticles.SetShown(
                    ShouldShowTargetReticles(mode),
                    haveMouse && mode == GameplayCursorMode.MegaShift,
                    screen);
            }
        }

        /// <summary>
        /// True while the local titan is auto-targeting: Shift on desktop, or the BOOST
        /// hold on touch, where <see cref="ResolveMode"/> never leaves the default pointer.
        /// Never with the GameManager checkbox off, when Shift puts every gun on the mouse.
        /// </summary>
        bool ShouldShowTargetReticles(GameplayCursorMode mode)
        {
            if (!TitanOrbitDebugFlags.MegaShipProjectileAutoAim)
                return false;
            if (mode == GameplayCursorMode.MegaShift)
                return true;
            if (mode != GameplayCursorMode.SystemDefault)
                return false;
            return _input != null
                && _input.OverdriveHeld
                && !UsesMenuCursorOverlay()
                && EcsGameBridge.TryGetLocalMegaShipState(out MegaShipState mega)
                && mega.IsMega;
        }

        /// <summary>
        /// [UNITY] Component disabled (leave Play Mode, destroy root). Restore the OS arrow
        /// so the Editor and Main Menu do not keep a leftover combat reticle.
        /// </summary>
        void OnDisable()
        {
            RestoreSystemCursor();
            HideReticle();
            if (_targetReticles != null)
                _targetReticles.SetShown(false, false, default);
            _appliedMode = (GameplayCursorMode)(-1);
        }

        /// <summary>[UNITY] Drops runtime sprites we created so Domain Reload does not leak them.</summary>
        void OnDestroy()
        {
            DestroySprite(ref _generalSprite);
            DestroySprite(ref _megaSprite);
            DestroySprite(ref _megaManualSprite);
        }

        /// <summary>
        /// Picks the pointer for this frame from cheap static / cached flags.
        /// No ECS gathers — <see cref="EcsGameBridge.TryGetLocalMegaShipState"/> uses the
        /// cached local-player entity.
        /// </summary>
        /// <returns>Mode to show. Overlays and "no ship" always win over combat reticles.</returns>
        GameplayCursorMode ResolveMode()
        {
            // --- Touch play ---
            // Touch UI has no hardware pointer — leave the OS default (often hidden on device).
            // [TITAN-ORBIT] Do not test MobileInputHandler.Instance.TouchUiActive here.
            // MobileControls wires itself in Awake on every platform, so that flag is true on
            // desktop too, and it used to pin the OS arrow for the whole session.
            // TitanOrbitTouchPlay covers phones, phone browsers, and Force Mobile.
            if (TitanOrbitTouchPlay.IsActive)
                return GameplayCursorMode.SystemDefault;

            // --- Menus / overlays ---
            // Hovering a HUD button in flight is handled in LateUpdate, not here.
            if (UsesMenuCursorOverlay())
                return GameplayCursorMode.Menu;

            // No local hull (Main Menu, connecting, join warmup without a ship).
            if (!EcsGameBridge.HasLocalPlayerShip() && !ShipDisplayPose.HasLocalPose)
                return GameplayCursorMode.Menu;

            // --- Combat reticles ---
            // Shift locks MEGA heading only. Regular hulls keep the general cursor
            // and still yaw toward the mouse.
            bool shiftHeld = _input != null && _input.OverdriveHeld;
            if (EcsGameBridge.TryGetLocalMegaShipState(out MegaShipState mega) && mega.IsMega)
                return shiftHeld ? GameplayCursorMode.MegaShift : GameplayCursorMode.Mega;

            return GameplayCursorMode.General;
        }

        /// <summary>
        /// True while the mouse is on a HUD element that takes clicks (button, upgrade chip,
        /// minimap), plus a short linger. Same rule as the fire gate in
        /// <see cref="PlayerInputHandler"/>: where a click will not shoot, show the arrow.
        /// Readouts with <c>raycastTarget</c> off let shots through, so they keep the crosshair.
        /// </summary>
        bool IsHoveringHud()
        {
            if (IsPointerOverUi())
            {
                _uiHoverUntil = Time.unscaledTime + UiHoverLingerSeconds;
                return true;
            }

            return Time.unscaledTime < _uiHoverUntil;
        }

        /// <summary>
        /// Reads the mouse hit the UI input module already found this frame.
        /// [TITAN-ORBIT] Do not call <c>EventSystem.RaycastAll</c> here. It cost ~3ms a frame
        /// when the fire gate did that, and the module has just done the same raycast.
        /// </summary>
        static bool IsPointerOverUi()
        {
            EventSystem events = EventSystem.current;
            if (events == null || Mouse.current == null)
                return false;

            return events.currentInputModule is InputSystemUIInputModule module
                && module.GetLastRaycastResult(Mouse.current.deviceId).isValid;
        }

        /// <summary>
        /// True when a full-screen / modal overlay should show the menu pointer so buttons
        /// feel like UI, not combat aim.
        /// </summary>
        bool UsesMenuCursorOverlay()
        {
            // --- In-match command / store / plaques ---
            // These can sit on top of a live ship, so they always win.
            if (InGameEscapeMenuController.IsOpen)
                return true;
            if (MoonOrbitClientState.IsOrbitMenuVisible)
                return true;
            if (ShipCommsClientState.IsOpen)
                return true;
            if (DeathScreenController.IsShowing)
                return true;
            if (PlayerEliminatedScreenController.IsShowing)
                return true;
            if (MatchEndScreenController.IsShowing)
                return true;

            // --- Title / join ---
            // Ignore leftover Main Menu / Join Game flags once we already have a live hull
            // in a match. Those overlays should be off; a stuck activeInHierarchy must not
            // pin the menu pointer for the whole flight.
            bool inMatchWithShip = EcsGameBridge.IsNetworkInGame() &&
                                   (EcsGameBridge.HasLocalPlayerShip() || ShipDisplayPose.HasLocalPose);
            if (inMatchWithShip)
                return false;

            if (_flow != null && _flow.IsMainMenuVisible)
                return true;
            if (_joinBrowser != null && _joinBrowser.IsVisible)
                return true;

            return false;
        }

        /// <summary>
        /// Shows or hides the HUD reticle and swaps the hardware pointer. Called only on mode change.
        /// </summary>
        /// <param name="mode">Mode resolved this frame.</param>
        void ApplyMode(GameplayCursorMode mode)
        {
            if (mode == GameplayCursorMode.SystemDefault)
            {
                RestoreSystemCursor();
                HideReticle();
                return;
            }

            // A combat reticle that never loaded falls back to the menu pointer.
            Sprite sprite = mode == GameplayCursorMode.Menu ? null : SpriteForMode(mode);
            if (sprite == null)
            {
                ShowMenuCursor();
                HideReticle();
                return;
            }

            // --- Combat pointer ---
            // Hide the OS arrow so the player sees one reticle, not two stacked pointers.
            // [UNITY] Never call Cursor.SetCursor here. On WebGL it writes the canvas CSS
            // cursor directly, and Unity still thinks the pointer is hidden, so later
            // Cursor.visible = false calls are skipped and the pointer stays on screen.
            Cursor.visible = false;

            if (_shadowImage != null)
                _shadowImage.sprite = sprite;
            if (_reticleImage != null)
                _reticleImage.sprite = sprite;
            if (_cursorRoot != null)
                _cursorRoot.gameObject.SetActive(true);
        }

        /// <summary>Runtime sprite for a combat mode. Null if that texture never loaded.</summary>
        Sprite SpriteForMode(GameplayCursorMode mode)
        {
            switch (mode)
            {
                case GameplayCursorMode.Mega:
                    return _megaSprite;
                case GameplayCursorMode.MegaShift:
                    return _megaManualSprite;
                default:
                    return _generalSprite;
            }
        }

        /// <summary>
        /// Shows the custom menu pointer. <c>visible</c> must be set first: on WebGL it
        /// resets the canvas to the plain arrow, which would wipe a cursor set before it.
        /// A missing texture passes null, which is the plain OS arrow.
        /// </summary>
        void ShowMenuCursor()
        {
            Cursor.visible = true;
            Cursor.SetCursor(menuCursor, MenuCursorHotspot, UnityEngine.CursorMode.Auto);
        }

        /// <summary>
        /// Hands back the plain OS pointer. Safe to pass null here only because the pointer
        /// is made visible first — see the WebGL note in <see cref="ApplyMode"/>.
        /// </summary>
        static void RestoreSystemCursor()
        {
            Cursor.visible = true;
            Cursor.SetCursor(null, Vector2.zero, UnityEngine.CursorMode.Auto);
        }

        /// <summary>Turns the HUD reticle off without touching the OS cursor.</summary>
        void HideReticle()
        {
            if (_cursorRoot != null)
                _cursorRoot.gameObject.SetActive(false);
        }

        /// <summary>
        /// Reads the Input System mouse in Game-view pixels. False on MPPM unfocused views
        /// that report NaN (same guard as <see cref="PlayerInputHandler"/>).
        /// </summary>
        static bool TryReadMouseScreen(out Vector2 screenPos)
        {
            screenPos = default;
            if (Mouse.current == null)
                return false;

            Vector2 raw = Mouse.current.position.ReadValue();
            if (!float.IsFinite(raw.x) || !float.IsFinite(raw.y))
                return false;

            screenPos = raw;
            return true;
        }

        /// <summary>
        /// Builds a Screen Space Overlay canvas with a centred shadow + reticle Image.
        /// No raycaster — clicks still hit the real HUD / world.
        /// </summary>
        void EnsureCursorUi()
        {
            if (_cursorRoot != null)
                return;

            var canvasGo = new GameObject("GameplayCursorCanvas");
            canvasGo.transform.SetParent(transform, false);

            _cursorCanvas = canvasGo.AddComponent<Canvas>();
            _cursorCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            // Above match-end (9000) and other HUD so the reticle is never under a plaque.
            _cursorCanvas.sortingOrder = 32000;
            _cursorCanvas.pixelPerfect = true;

            var rootGo = new GameObject("Reticle");
            rootGo.transform.SetParent(canvasGo.transform, false);
            _cursorRoot = rootGo.AddComponent<RectTransform>();
            _cursorRoot.pivot = new Vector2(0.5f, 0.5f);
            _cursorRoot.anchorMin = new Vector2(0f, 0f);
            _cursorRoot.anchorMax = new Vector2(0f, 0f);
            _cursorRoot.sizeDelta = new Vector2(CursorSizePixels, CursorSizePixels);

            _shadowImage = CreateLayer(rootGo.transform, "Shadow", CursorSizePixels + 2f, ShadowColor);
            _reticleImage = CreateLayer(rootGo.transform, "Icon", CursorSizePixels, ReticleColor);
        }

        /// <summary>
        /// Adds a full-stretch Image under <paramref name="parent"/>.
        /// <c>raycastTarget</c> stays false so the pointer never blocks HUD clicks.
        /// </summary>
        internal static Image CreateLayer(Transform parent, string name, float size, Color color)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);

            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(size, size);

            var image = go.AddComponent<Image>();
            image.raycastTarget = false;
            image.preserveAspect = true;
            image.color = color;
            return image;
        }

        /// <summary>One-shot <see cref="Sprite.Create"/> for each loaded texture.</summary>
        void BuildSprites()
        {
            _generalSprite = CreateCenteredSprite(generalCursor);
            _megaSprite = CreateCenteredSprite(megaCursor);
            _megaManualSprite = CreateCenteredSprite(megaManualCursor);
        }

        /// <summary>
        /// Turns a Cursor-type texture into a centred sprite. Returns null when the
        /// texture is missing or has no pixels (SetCursor would also fail in that case).
        /// </summary>
        static Sprite CreateCenteredSprite(Texture2D tex)
        {
            if (tex == null || tex.width < 2 || tex.height < 2)
                return null;

            return Sprite.Create(
                tex,
                new Rect(0f, 0f, tex.width, tex.height),
                new Vector2(0.5f, 0.5f),
                100f);
        }

        /// <summary>Destroys a runtime sprite we created. Scene-imported sprites are left alone.</summary>
        static void DestroySprite(ref Sprite sprite)
        {
            if (sprite == null)
                return;
            Destroy(sprite);
            sprite = null;
        }

        /// <summary>
        /// Fills empty Inspector slots: the menu pointer from Resources, the combat reticles
        /// from the known Art/Cursors paths.
        /// [EDITOR] For the reticles, player builds rely on scene-serialized refs from
        /// NetCodeGameSetup; AssetDatabase is stripped from those binaries.
        /// </summary>
        void TryLoadDefaultTexturesIfMissing()
        {
            if (menuCursor == null)
                menuCursor = Resources.Load<Texture2D>(MenuCursorResourcePath);
            if (menuCursor == null)
                Debug.LogWarning("[GameplayCursor] Missing Resources/" + MenuCursorResourcePath + ". Menus will show the OS arrow.");

#if UNITY_EDITOR
            if (generalCursor == null)
                generalCursor = UnityEditor.AssetDatabase.LoadAssetAtPath<Texture2D>(GeneralCursorAssetPath);
            if (megaCursor == null)
                megaCursor = UnityEditor.AssetDatabase.LoadAssetAtPath<Texture2D>(MegaCursorAssetPath);
            if (megaManualCursor == null)
                megaManualCursor = UnityEditor.AssetDatabase.LoadAssetAtPath<Texture2D>(MegaManualCursorAssetPath);
#endif
        }
    }
}
