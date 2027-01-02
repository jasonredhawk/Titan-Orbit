using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.NetCode;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Personal game-over overlay when the local player's team loses its capital. Their ship explodes
    /// with the rest of the fleet, and this card opens a moment later so they can see it happen.
    /// They cannot respawn and they do not spectate. "Join next match" goes straight to a new game,
    /// and "Main menu" disconnects back to the menu.
    /// When that capital decided the match, the card stays away and
    /// <see cref="MatchEndScreenController"/> shows the final standings.
    /// <para>
    /// Client presentation only. Server sets ghosted <see cref="ShipState.IsEliminated"/>.
    /// We also treat "dead + planet cache ready + zero friendly worlds" as eliminated so
    /// Local Host does not wait a tick for the ghost field. Visual language matches
    /// <see cref="MatchEndScreenController"/> (dark void glass, uppercase telemetry).
    /// </para>
    /// Paired with <see cref="ShipRespawnSystem"/> (server) and
    /// <see cref="DeathScreenController"/> (plaque hides while this overlay is up).
    /// </summary>
    public class PlayerEliminatedScreenController : MonoBehaviour
    {
        /// <summary>
        /// True while the eliminated overlay is visible. <see cref="GameplayCursorController"/>
        /// reads this to restore the OS arrow over Continue.
        /// </summary>
        public static bool IsShowing { get; private set; }

        /// <summary>
        /// [UNITY] Domain Reload off leaves this static hot. Called from
        /// <see cref="GameplayCursorController"/> before scene load.
        /// </summary>
        public static void ClearShowingFlag() => IsShowing = false;

        [SerializeField] GameObject overlayRoot;
        [SerializeField] TextMeshProUGUI titleText;
        [SerializeField] TextMeshProUGUI subtitleText;
        [SerializeField] Button continueButton;
        [SerializeField] Button nextMatchButton;

        /// <summary>
        /// Seconds between the explosion and this card. The card covers the whole screen, so without a
        /// wait the pilot would never see their own ship and fleet go down.
        /// </summary>
        const float WatchExplosionSeconds = 3.5f;

        /// <summary>True after we have shown this death so we do not rebuild every frame.</summary>
        bool _shownThisLife;

        /// <summary>When we first saw that the local ship is out. -1 while it is not.</summary>
        float _outSince = -1f;

        /// <summary>True while ReturnToMainMenuAsync is in flight (double-click guard).</summary>
        bool _leaving;

        NceGameFlowController _flow;

        /// <summary>Build the overlay once and keep it hidden until the local ship is eliminated.</summary>
        void Awake()
        {
            _flow = GetComponent<NceGameFlowController>();
            EnsureUi();
            Hide();
        }

        /// <summary>
        /// Per-frame: if the local ship is eliminated (or dead with no friendly worlds),
        /// show the overlay. Hide when alive again or when we leave the match.
        /// </summary>
        void Update()
        {
            if (!EcsGameBridge.IsNetworkInGame() || !EcsGameBridge.HasLocalPlayerShip())
            {
                ResetLife();
                return;
            }

            if (!EcsGameBridge.TryGetLocalShipState(out var ship))
            {
                ResetLife();
                return;
            }

            if (!ship.IsDead && !ship.IsEliminated)
            {
                ResetLife();
                return;
            }

            if (!IsLocalPlayerEliminated(ship))
                return;

            if (_shownThisLife || _leaving)
                return;

            // --- That capital decided the match ---
            // The match-end card has the final standings and its own way out. This card would cover it.
            if (EcsGameBridge.TryGetMatchState(out var match) && match.WinningTeam != TeamId.None)
                return;

            // --- Let the pilot watch the explosion first ---
            if (_outSince < 0f)
                _outSince = Time.unscaledTime;
            if (Time.unscaledTime - _outSince < WatchExplosionSeconds)
                return;

            _shownThisLife = true;
            Show();
        }

        /// <summary>The local ship is flying, or there is none. Closes the card and forgets the last death.</summary>
        void ResetLife()
        {
            if (_shownThisLife)
                Hide();
            _shownThisLife = false;
            _outSince = -1f;
        }

        /// <summary>
        /// Server ghost flag, or a ready planet cache that shows this team owns nothing.
        /// Empty cache is "not ready" — we wait so join settle cannot flash this overlay.
        /// </summary>
        public static bool IsLocalPlayerEliminated(in ShipState ship)
        {
            if (ship.IsEliminated)
                return true;
            if (!ship.IsDead || ship.Team == TeamId.None)
                return false;
            if (EcsGameBridge.GetCachedPlanetCount() <= 0)
                return false;
            return !EcsGameBridge.TeamOwnsAnyPlanet(ship.Team);
        }

        /// <summary>Builds (if needed) and shows the eliminated card.</summary>
        void Show()
        {
            EnsureUi();
            if (overlayRoot != null)
                overlayRoot.SetActive(true);
            IsShowing = true;

            if (titleText != null)
                titleText.text = "YOUR CAPITAL HAS FALLEN";

            if (subtitleText != null)
                subtitleText.text = "YOUR TEAM IS OUT OF THIS MATCH\nJUMP INTO THE NEXT ONE";

            if (nextMatchButton != null)
            {
                nextMatchButton.onClick.RemoveAllListeners();
                nextMatchButton.onClick.AddListener(OnNextMatchClicked);
            }

            if (continueButton != null)
            {
                continueButton.onClick.RemoveAllListeners();
                continueButton.onClick.AddListener(OnContinueClicked);
            }
        }

        /// <summary>Hides the overlay and clears <see cref="IsShowing"/>.</summary>
        void Hide()
        {
            if (overlayRoot != null)
                overlayRoot.SetActive(false);
            IsShowing = false;
        }

        /// <summary>
        /// Join next match: leave this one and go straight into a new game. The game flow controller
        /// does the waiting, because the next match may still be opening.
        /// </summary>
        async void OnNextMatchClicked()
        {
            if (_leaving || _flow == null)
                return;

            _leaving = true;
            Hide();
            try
            {
                await _flow.JoinNextMatchAsync();
            }
            catch (System.Exception ex)
            {
                Debug.LogError("[PlayerEliminated] Join next match failed: " + ex.Message);
            }
            finally
            {
                _leaving = false;
            }
        }

        /// <summary>
        /// Main menu: leave gameplay the same way the Escape menu does — disconnect and
        /// return to Main Menu. We do not spectate the wreck.
        /// </summary>
        async void OnContinueClicked()
        {
            if (_leaving)
                return;

            _leaving = true;
            Hide();

            if (_flow != null)
                _flow.NotifyReturningToMainMenu();

            var session = TitanOrbitSessionManager.Instance;
            try
            {
                if (session != null)
                    await session.ReturnToMainMenuAsync();
            }
            catch (System.Exception ex)
            {
                Debug.LogError("[PlayerEliminated] Leave failed: " + ex.Message);
            }
            finally
            {
                // This component outlives the match. Left set, Continue did nothing the next
                // time the player was eliminated.
                _leaving = false;
            }
        }

        /// <summary>[UNITY] Clears the static flag if this instance was the one showing.</summary>
        void OnDestroy()
        {
            if (IsShowing)
                IsShowing = false;
        }

        /// <summary>
        /// Builds a full-screen void-glass card (same family as match-end). Recreates if a
        /// hot-reload leftover is found.
        /// </summary>
        void EnsureUi()
        {
            if (overlayRoot != null && titleText != null && continueButton != null && nextMatchButton != null)
                return;

            Transform existing = transform.Find("PlayerEliminatedOverlay");
            if (existing != null)
                Destroy(existing.gameObject);

            var canvasGo = new GameObject("PlayerEliminatedOverlay");
            canvasGo.transform.SetParent(transform, false);

            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 9100;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            canvasGo.AddComponent<GraphicRaycaster>();

            overlayRoot = canvasGo;

            var panel = new GameObject("Panel");
            panel.transform.SetParent(canvasGo.transform, false);
            var panelImage = panel.AddComponent<Image>();
            panelImage.color = new Color(0.012f, 0.016f, 0.028f, 0.94f);
            var panelRt = panel.GetComponent<RectTransform>();
            panelRt.anchorMin = Vector2.zero;
            panelRt.anchorMax = Vector2.one;
            panelRt.offsetMin = Vector2.zero;
            panelRt.offsetMax = Vector2.zero;

            titleText = CreateLabel(panel.transform, "Title", new Vector2(0f, 80f), 42f, FontStyles.Bold);
            titleText.color = new Color(0.95f, 0.48f, 0.28f, 0.95f);
            titleText.characterSpacing = 2.4f;

            subtitleText = CreateLabel(panel.transform, "Subtitle", new Vector2(0f, 8f), 22f, FontStyles.Normal);
            subtitleText.color = new Color(0.88f, 0.92f, 0.98f, 1f);

            // The next match comes first and brighter. Losing should lead to another game, not a menu.
            nextMatchButton = CreateButton(
                panel.transform, "NextMatchButton", "JOIN NEXT MATCH", new Vector2(0f, -90f),
                new Vector2(320f, 56f), new Color(0.14f, 0.34f, 0.52f, 0.98f), new Color(0.88f, 0.92f, 0.98f, 1f));
            continueButton = CreateButton(
                panel.transform, "ContinueButton", "MAIN MENU", new Vector2(0f, -158f),
                new Vector2(260f, 48f), new Color(0.10f, 0.14f, 0.20f, 0.95f), new Color(0.62f, 0.78f, 0.95f, 0.92f));
        }

        /// <summary>Creates one flat button with a centred label that fills it.</summary>
        static Button CreateButton(
            Transform parent, string name, string text, Vector2 position, Vector2 size, Color fill, Color textColor)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = position;
            rt.sizeDelta = size;

            var image = go.AddComponent<Image>();
            image.color = fill;
            var button = go.AddComponent<Button>();

            TextMeshProUGUI label = CreateLabel(go.transform, "Label", Vector2.zero, 22f, FontStyles.Bold);
            label.text = text;
            label.color = textColor;
            label.raycastTarget = false;
            RectTransform labelRt = label.rectTransform;
            labelRt.anchorMin = Vector2.zero;
            labelRt.anchorMax = Vector2.one;
            labelRt.offsetMin = Vector2.zero;
            labelRt.offsetMax = Vector2.zero;
            return button;
        }

        /// <summary>Creates a centred TMP label with the HUD Rajdhani face when available.</summary>
        static TextMeshProUGUI CreateLabel(Transform parent, string name, Vector2 anchoredPos, float fontSize, FontStyles style)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = new Vector2(900f, 80f);

            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.fontSize = fontSize;
            tmp.fontStyle = style;
            tmp.color = Color.white;
            tmp.enableWordWrapping = true;
            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            if (font != null)
                tmp.font = font;
            else if (TMP_Settings.defaultFontAsset != null)
                tmp.font = TMP_Settings.defaultFontAsset;
            return tmp;
        }
    }
}
