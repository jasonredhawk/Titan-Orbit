using System;
using System.Collections;
using TitanOrbit.Data;
using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.NetCode;
using TitanOrbit.Services;
using TMPro;
using Unity.Entities;
using Unity.NetCode;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.Game
{
    /// <summary>
    /// [HYBRID] Drives the NCE (NetCode Entities) vertical-slice UI flow: main menu → local connect →
    /// loading (map + hidden Orbit Menu warmup + graphics warmup) → team pick → gameplay HUD. Wires
    /// buttons to <see cref="TitanOrbitSessionManager"/> and listens for team-choice / rejoin RPC
    /// results. Client only — dedicated server has no canvas.
    /// </summary>
    public class NceGameFlowController : MonoBehaviour
    {
        [Header("UI Panels")]
        /// <summary>Root panel with Play button and connection status.</summary>
        [SerializeField] GameObject mainMenuPanel;

        /// <summary>
        /// True while the title / team-pick Main Menu panel is on screen.
        /// <see cref="GameplayCursorController"/> uses this to restore the OS arrow.
        /// </summary>
        public bool IsMainMenuVisible => mainMenuPanel != null && mainMenuPanel.activeInHierarchy;

        /// <summary>
        /// True only while the Main Menu or the Join Game browser is on screen and no match is
        /// running. The starfield uses this to drift with the mouse. The in-game check means a
        /// leftover menu panel can never turn that drift on during a match.
        /// </summary>
        public bool IsMainMenuOrJoinBrowserVisible =>
            (IsMainMenuVisible || (_joinBrowser != null && _joinBrowser.IsVisible)) &&
            !EcsGameBridge.IsNetworkInGame();

        /// <summary>
        /// True while the match HUD is on screen: the map is loaded and the local ship has spawned.
        /// False on the main menu, join browser, loading screen, team pick, and victory screen.
        /// The phone stick and buttons live on their own canvas, so they read this to match the HUD.
        /// </summary>
        public static bool IsGameplayHudVisible { get; private set; }

        /// <summary>
        /// [UNITY] Domain Reload off keeps statics across Play Mode. Clear so a second Play
        /// starts on the menu with no match HUD.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetGameplayHudVisible() => IsGameplayHudVisible = false;

        /// <summary>Optional intermediate lobby (browser / relay) before team select.</summary>
        [SerializeField] GameObject lobbyPanel;
        /// <summary>Five-team picker shown after successful connect.</summary>
        [SerializeField] GameObject teamSelectionPanel;
        /// <summary>Full-screen blocker while worlds and ghosts stream in.</summary>
        [SerializeField] GameObject loadingRoot;
        /// <summary>HUD root enabled after local ship spawns.</summary>
        [SerializeField] GameObject gameplayRoot;
        /// <summary>Optional ship stat readout panel during gameplay.</summary>
        [SerializeField] GameObject shipStatsPanel;

        [Header("Main Menu")]
        [SerializeField] Button playButton;
        [SerializeField] TextMeshProUGUI statusText;

        [Header("Team Buttons")]
        [SerializeField] Button teamAButton;
        [SerializeField] Button teamBButton;
        [SerializeField] Button teamCButton;
        [SerializeField] Button teamDButton;
        [SerializeField] Button teamEButton;

        [Header("Team Panels (optional; auto-found by name)")]
        [SerializeField] GameObject teamAPanel;
        [SerializeField] GameObject teamBPanel;
        [SerializeField] GameObject teamCPanel;
        [SerializeField] GameObject teamDPanel;
        [SerializeField] GameObject teamEPanel;

        /// <summary>Fixed team order for wiring parallel button/panel arrays.</summary>
        static readonly TeamId[] TeamOrder =
        {
            TeamId.TeamA, TeamId.TeamB, TeamId.TeamC, TeamId.TeamD, TeamId.TeamE,
        };

        Button[] _teamButtons;
        GameObject[] _teamPanels;

        /// <summary>Join button captions (child TMP). Index matches <see cref="TeamOrder"/>.</summary>
        TextMeshProUGUI[] _teamJoinLabels;

        /// <summary>True once this frame's planet cache has at least one world (not an empty join-settle scan).</summary>
        bool _joinPlanetSnapshotReady;

        /// <summary>True when at least one on-screen team currently owns a planet.</summary>
        bool _joinScreenHasJoinableTeam = true;

        /// <summary>Per team slot: live cache says this match team owns zero planets.</summary>
        readonly bool[] _teamHasNoPlanets = new bool[5];

        [Header("Dev")]
        [SerializeField] bool autoStartLocalPlayInEditor = false;
        [Tooltip("Editor-only: auto-join Team A after a delay. Leave off to pick a team manually.")]
        [SerializeField] bool autoPickTeamAInEditor = false;
        [SerializeField] float autoPickDelaySeconds = 2f;

        bool _autoPickSent;
        bool _autoStartSent;
        bool _joinTeamUiCleaned;
        bool _teamPanelWidthsConfigured;
        bool _loggedWaitingForMap;
        bool _loggedTeamUiReady;
        float _connectedAt = -1f;
        float _dedicatedConnectedAt = -1f;
        float _mppmConnectedSince = -1f;
        LoadingScreenControllerNce _loadingScreen;
        JoinGameBrowserController _joinBrowser;
        RejoinShipChoiceController _rejoinChoice;
        string _statusMessage = "Join a match or start local play.";
        bool _mainMenuButtonsBuilt;
        bool _initialized;
        /// <summary>
        /// Keeps the loading overlay up from the Play/join click until connecting flags catch up,
        /// so MainMenuPanel cannot flash under the (slightly transparent) loading backdrop.
        /// </summary>
        bool _holdLoadingOverlay;

        /// <summary>
        /// [TITAN-ORBIT] Once the local ship has been seen this session, keep gameplay HUD up even if
        /// <see cref="EcsGameBridge.HasLocalPlayerShip"/> briefly returns false during GhostSpawnBacklog
        /// (gem Instantiates after asteroid destroy). Otherwise lobby overlay + HUD hide = black blink.
        /// </summary>
        bool _latchedHasShipThisSession;

        /// <summary>
        /// Cached <see cref="GameplayRootHostsJoinFlowUi"/> result. That helper used
        /// <c>GetComponentInChildren</c> on the HUD every frame (~ms on a large canvas).
        /// </summary>
        bool _gameplayRootHostsJoinFlow;

        /// <summary>True after the first <see cref="GameplayRootHostsJoinFlowUi"/> walk this session.</summary>
        bool _gameplayRootHostsJoinFlowResolved;

        /// <summary>
        /// True after leftover alpha-0 CanvasGroups on loading / team panels have been restored.
        /// The first minimap-warmup bug faded the shared canvas — we only need to undo that once.
        /// </summary>
        bool _sharedUiCanvasRestoreDone;

        /// <summary>
        /// [TITAN-ORBIT] Realtime when Join Team latched <see cref="ClientTeamFlowState.HasRequestedTeamPick"/>.
        /// Used to detect lost RequestTeam / missing TeamChoiceResult (Editor.log hang 2026-07-30).
        /// </summary>
        float _teamPickRequestedAt = -1f;

        /// <summary>How many automatic RequestTeam resends we have attempted this pick.</summary>
        int _teamPickRetryCount;

        /// <summary>Seconds to wait for TeamChoiceResult before clearing spawn-wait and retrying.</summary>
        const float TeamPickResultTimeoutSeconds = 8f;

        /// <summary>Max automatic retries after a TeamChoiceResult timeout (then re-enable manual pick).</summary>
        const int TeamPickMaxAutoRetries = 2;

        /// <summary>
        /// [TITAN-ORBIT] Realtime when Confirm flushed but no local hull yet (debug 1af271 hang).
        /// </summary>
        float _postConfirmShipWaitAt = -1f;

        /// <summary>Seconds after Confirm with no ship before recover/retry/return to team select.</summary>
        const float PostConfirmShipTimeoutSeconds = 8f;

        /// <summary>How many post-Confirm ship-missing auto-retries this session.</summary>
        int _postConfirmShipRetryCount;

        /// <summary>Max automatic RequestTeam retries after Confirm+no-hull.</summary>
        const int PostConfirmShipMaxAutoRetries = 1;

        /// <summary>
        /// Shown on the team panel after spawn-wait timeouts exhaust auto-retries.
        /// Cleared when the player picks again or Confirm arrives.
        /// </summary>
        string _teamPickTimeoutHint;

        void Awake()
        {
            Debug.Log("[NceGameFlow] Awake on " + gameObject.name + " enabled=" + enabled);
        }

        void OnEnable()
        {
            Debug.Log("[NceGameFlow] OnEnable");
        }

        /// <summary>[UNITY] Nothing updates the flag while this is off, so do not leave it on.</summary>
        void OnDisable()
        {
            IsGameplayHudVisible = false;
        }

        void Start()
        {
            Debug.Log("[NceGameFlow] Start");
#if !UNITY_EDITOR
#if UNITY_SERVER
            enabled = false;
            return;
#endif
            if (TitanOrbitDedicatedServerAutoBoot.IsDedicatedServerProcess())
            {
                enabled = false;
                return;
            }
#endif

            InitializeMenuFlow();
            MainMenuUiBootstrap.EnsureButtonsCreated();
        }

        /// <summary>Runs once after NetCode worlds exist — builds menu buttons and wires panels.</summary>
        void InitializeMenuFlow()
        {
            if (_initialized)
                return;
            _initialized = true;

            Debug.Log("[NceGameFlow] Initializing main menu flow.");

            ClientTeamFlowState.Reset();
            _teamButtons = new[] { teamAButton, teamBButton, teamCButton, teamDButton, teamEButton };
            _teamPanels = new[] { teamAPanel, teamBPanel, teamCPanel, teamDPanel, teamEPanel };
            ResolveMissingReferences();
            EnsureLoadingScreen();
            EnsureEcsWorldVisualizer();
            EnsureMatchFlowControllers();
            WireTeamButtons();
            EnsureMainMenuPlayButton();
            EnsureJoinGameBrowser();
            EnsureRejoinShipChoice();
            BuildMainMenuButtons();
            WireExistingMainMenuButtons();

            WirePlayButton();
            if (_teamButtons[0] == null || _teamButtons[1] == null || _teamButtons[2] == null)
                Debug.LogWarning("[NceGameFlow] One or more team Join buttons were not found. Expected TeamAPanel/Content/JoinButton etc.");
            else
                Debug.Log("[NceGameFlow] Team Join buttons wired.");

            LogNetCodeWorldState();

            if (mainMenuPanel != null) mainMenuPanel.SetActive(true);
            if (lobbyPanel != null) lobbyPanel.SetActive(false);
            if (teamSelectionPanel != null) teamSelectionPanel.SetActive(false);
            if (loadingRoot != null) loadingRoot.SetActive(false);
            if (gameplayRoot != null) gameplayRoot.SetActive(false);
            if (shipStatsPanel != null) shipStatsPanel.SetActive(false);

            if (TitanOrbitPlayModeUtility.IsMppmAdditionalEditorInstance())
            {
                _statusMessage = TitanOrbitMultiplayerConfig.ShowLocalPlayOptions
                    ? "Player " + TitanOrbitPlayModeUtility.GetMppmPlayerNumber() +
                      " — click Local client after the host starts Local play."
                    : "Player " + TitanOrbitPlayModeUtility.GetMppmPlayerNumber() +
                      " — use Join game for a dedicated match.";
            }

            WireTeamButtons();
            CleanupJoinTeamScreenUi();
            RefreshUi();
            PushStatusToUi();
            _ = PrimeGuestSessionAndPrefetchLobbiesAsync();

            if (autoStartLocalPlayInEditor && TitanOrbitMultiplayerConfig.ShowLocalPlayOptions &&
                Application.isEditor &&
                !TitanOrbitPlayModeUtility.IsMppmAdditionalEditorInstance())
                StartCoroutine(WaitAndStartLocalPlay());

            StartCoroutine(RetryBuildMainMenuButtons());
        }

        IEnumerator RetryBuildMainMenuButtons()
        {
            for (int i = 0; i < 5 && !_mainMenuButtonsBuilt; i++)
            {
                yield return null;
                ResolveMissingReferences();
                BuildMainMenuButtons();
                WireExistingMainMenuButtons();
            }

            if (!_mainMenuButtonsBuilt)
                Debug.LogError("[NceGameFlow] Failed to create Join game / host buttons after retries.");
        }

        void EnsureRejoinShipChoice()
        {
            _rejoinChoice = GetComponent<RejoinShipChoiceController>();
            if (_rejoinChoice == null)
                _rejoinChoice = gameObject.AddComponent<RejoinShipChoiceController>();
            _rejoinChoice.Configure(mainMenuPanel);
        }

        void EnsureJoinGameBrowser()
        {
            _joinBrowser = GetComponent<JoinGameBrowserController>();
            if (_joinBrowser == null)
                _joinBrowser = gameObject.AddComponent<JoinGameBrowserController>();
            _joinBrowser.Configure(mainMenuPanel);
        }

        void BuildMainMenuButtons()
        {
            if (mainMenuPanel == null)
            {
                ResolveMissingReferences();
                if (mainMenuPanel == null)
                {
                    Debug.LogError("[NceGameFlow] MainMenuPanel not found — Join game / host buttons cannot be created.");
                    return;
                }
            }

            if (_mainMenuButtonsBuilt)
                return;

            var panelRt = mainMenuPanel.GetComponent<RectTransform>();
            if (panelRt == null)
            {
                Debug.LogError("[NceGameFlow] MainMenuPanel has no RectTransform — menu buttons skipped.");
                return;
            }

            // --- Visual refresh (logo, account bar, stacked buttons, clear placeholder BG) ---
            // [TITAN-ORBIT] MainMenuPresenter owns layout so bootstrap + flow stay in sync.
            MainMenuPresenter.Apply(
                mainMenuPanel,
                playButton,
                OnBrowseGamesClicked,
                out var presentedStatus);
            if (presentedStatus != null)
                statusText = presentedStatus;

            if (statusText != null && string.IsNullOrEmpty(statusText.text))
                statusText.text = _statusMessage;

            _mainMenuButtonsBuilt = true;
            Debug.Log("[NceGameFlow] Main menu presented (logo, account, Join game" +
                      (TitanOrbitMultiplayerConfig.ShowLocalPlayOptions ? ", Local play" : "") + ").");
        }

        /// <summary>Shows connection errors on the main menu status line (not only the console).</summary>
        public void SetMainMenuStatus(string message)
        {
            _statusMessage = message ?? string.Empty;
            PushStatusToUi();
        }

        void WireExistingMainMenuButtons()
        {
            if (mainMenuPanel == null)
                return;

            // Re-apply presenter so retries after first frame still fix orphan layout / missing account bar.
            MainMenuPresenter.Apply(
                mainMenuPanel,
                playButton,
                OnBrowseGamesClicked,
                out var presentedStatus);
            if (presentedStatus != null)
                statusText = presentedStatus;
        }

        void OnBrowseGamesClicked()
        {
            if (_joinBrowser != null)
                _joinBrowser.Show();
        }

        void PushStatusToUi()
        {
            if (statusText != null)
                statusText.text = _statusMessage;
        }

        void EnsureEcsWorldVisualizer()
        {
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;

            if (GetComponent<EcsWorldVisualizer>() == null)
            {
                gameObject.AddComponent<EcsWorldVisualizer>();
                Debug.Log("[NceGameFlow] EcsWorldVisualizer added — GameObject proxies for ships, planets, gems.");
            }
        }

        /// <summary>
        /// Attaches client-only match overlays (floaters, match-end, death, Escape command menu,
        /// combat mouse cursors) onto this GameObject if they are missing. Skipped on
        /// dedicated-server processes that have no presentation canvas.
        /// </summary>
        void EnsureMatchFlowControllers()
        {
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;

            if (GetComponent<WorldFloatingCountManager>() == null)
                gameObject.AddComponent<WorldFloatingCountManager>();
            if (GetComponent<EcsFloatingCountPresenter>() == null)
                gameObject.AddComponent<EcsFloatingCountPresenter>();
            if (GetComponent<MatchEndScreenController>() == null)
                gameObject.AddComponent<MatchEndScreenController>();
            if (GetComponent<DeathScreenController>() == null)
                gameObject.AddComponent<DeathScreenController>();
            if (GetComponent<PlayerEliminatedScreenController>() == null)
                gameObject.AddComponent<PlayerEliminatedScreenController>();
            if (GetComponent<InGameEscapeMenuController>() == null)
                gameObject.AddComponent<InGameEscapeMenuController>();
            if (GetComponent<GameplayCursorController>() == null)
                gameObject.AddComponent<GameplayCursorController>();
        }

        /// <summary>
        /// Called by the Escape command overlay before disconnect so Play / Join work again.
        /// Clears loading-handoff latches that would otherwise keep MainMenuPanel hidden.
        /// </summary>
        public void NotifyReturningToMainMenu()
        {
            // --- Drop join / spawn latches ---
            // [TITAN-ORBIT] _holdLoadingOverlay is set on Play click and only cleared when
            // map-ready flags arrive. A manual leave never hits that path, so we clear it here
            // or MainMenuPanel stays off under a stale loading backdrop.
            _holdLoadingOverlay = false;
            _latchedHasShipThisSession = false;
            _autoStartSent = false;
            _teamPickRequestedAt = -1f;
            _teamPickRetryCount = 0;
            _postConfirmShipWaitAt = -1f;
            _postConfirmShipRetryCount = 0;
            _teamPickTimeoutHint = null;
            _connectedAt = -1f;
            _dedicatedConnectedAt = -1f;
            _mppmConnectedSince = -1f;
            if (_joinBrowser != null)
                _joinBrowser.ClearLoadingHandoff();
            _statusMessage = "Returned to main menu.";
            PushStatusToUi();
        }

        /// <summary>
        /// Leaves a match this player is out of and goes straight to the next one.
        /// Online, the join screen opens and joins the newest match by itself. In local play there is
        /// no match list, so this starts a fresh local match, the same as pressing Local play.
        /// </summary>
        public async System.Threading.Tasks.Task JoinNextMatchAsync()
        {
            TitanOrbitSessionManager session = TitanOrbitSessionManager.Instance;
            if (session == null)
                return;

            // --- Remember where we were, because leaving clears both ---
            bool online = TitanOrbitSessionManager.IsDedicatedOnlineClient;
            string leftLobbyId = session.CurrentLobbyId;

            NotifyReturningToMainMenu();
            await session.ReturnToMainMenuAsync();

            if (online)
            {
                if (_joinBrowser != null)
                    _joinBrowser.ShowAndJoinNext(leftLobbyId);
                return;
            }

            // --- Local play: the old connection needs a few frames to close ---
            float deadline = Time.realtimeSinceStartup + 5f;
            while (EcsGameBridge.IsNetworkInGame() && Time.realtimeSinceStartup < deadline)
                await System.Threading.Tasks.Task.Yield();
            TryStartLocalPlay();
        }

        async System.Threading.Tasks.Task PrimeGuestSessionAndPrefetchLobbiesAsync()
        {
            bool ok = await UnityGameServicesBootstrap.EnsureGuestSessionForOnlineAsync();
            Debug.Log("[NceGameFlow] UGS guest session ready=" + ok + " project=" + (Application.cloudProjectId ?? "(none)"));
            if (!ok)
            {
                _statusMessage = "Multiplayer services unavailable. Check internet and Unity project link.";
                PushStatusToUi();
                return;
            }

            await PrefetchDedicatedLobbyCountAsync();
            PushStatusToUi();
        }

        async System.Threading.Tasks.Task PrefetchDedicatedLobbyCountAsync()
        {
            try
            {
                var lobbies = await TitanOrbitLobbyService.QueryBrowsableDedicatedLobbiesAsync(40, skipEmptyStabilization: true);
                if (lobbies.Count > 0)
                {
                    _statusMessage = lobbies.Count + " dedicated match" + (lobbies.Count == 1 ? "" : "es") +
                                     " available — tap Join game.";
                    Debug.Log("[NceGameFlow] Menu lobby prefetch found " + lobbies.Count +
                              " browsable match(es); first=\"" + lobbies[0].Name + "\".");
                    return;
                }

                // --- Empty list: show query failure or "no matches yet" ---
                var kind = TitanOrbitLobbyService.LastOpenLobbyQueryKind;
                if (kind != TitanOrbitLobbyService.OpenLobbyQueryResultKind.Ok)
                {
                    string detail = TitanOrbitLobbyService.LastOpenLobbyQueryErrorDetail;
                    _statusMessage = string.IsNullOrEmpty(detail)
                        ? "Could not query lobbies — tap Join game → Refresh."
                        : "Lobby query failed: " + detail;
                    return;
                }

                _statusMessage = "No dedicated matches listed yet — tap Join game → Request match or Refresh.";
                Debug.Log("[NceGameFlow] Menu lobby prefetch: zero browsable dedicated matches (see TitanOrbitLobbyService query log).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[NceGameFlow] Lobby prefetch failed: " + ex.Message);
            }
        }

        static void LogNetCodeWorldState()
        {
            var client = ClientServerBootstrap.ClientWorld;
            var server = ClientServerBootstrap.ServerWorld;
            var message = "[NceGameFlow] NetCode worlds at Start: client=" + DescribeWorld(client) +
                          " server=" + DescribeWorld(server);
#if UNITY_EDITOR
            message += ". PlayMode Type (NetCode prefs)=" + MultiplayerPlayModePreferences.RequestedPlayType;
#endif
            message += ". Use the main Editor Game tab; run Titan Orbit > Configure Multiplayer For Local Play (LAN) or Configure Multiplayer For Dedicated Server (UGS/Relay).";
            Debug.Log(message);
        }

        void Update()
        {
            // --- Per-frame refresh ---
            UpdateStatusFromSession();
            RefreshUi();
            TryAutoPickTeamInEditor();
        }

        void ResolveMissingReferences()
        {
            if (mainMenuPanel == null)
                mainMenuPanel = FindSceneObjectByName("MainMenuPanel");
            if (lobbyPanel == null)
                lobbyPanel = FindSceneObjectByName("LobbyPanel");
            if (teamSelectionPanel == null)
                teamSelectionPanel = FindSceneObjectByName("TeamSelectionPanel");
            if (loadingRoot == null)
            {
                var loading = GameObject.Find("LoadingScreenController");
                if (loading != null)
                    loadingRoot = loading;
            }

            EnsureLoadingScreen();
            if (gameplayRoot == null)
                gameplayRoot = GameObject.Find("HUD");
            if (shipStatsPanel == null)
                shipStatsPanel = FindSceneObjectByName("ShipStatsPanel");

            if (playButton == null)
            {
                var playGo = FindSceneObjectByName("PlayButton");
                if (playGo != null)
                    playButton = playGo.GetComponent<Button>();
            }

            if (statusText == null && mainMenuPanel != null)
            {
                var statusGo = mainMenuPanel.transform.Find("MainMenuStatus");
                if (statusGo != null)
                    statusText = statusGo.GetComponent<TextMeshProUGUI>();
            }

            if (teamAButton == null) teamAButton = FindJoinButton("TeamAPanel");
            if (teamBButton == null) teamBButton = FindJoinButton("TeamBPanel");
            if (teamCButton == null) teamCButton = FindJoinButton("TeamCPanel");
            if (teamDButton == null) teamDButton = FindJoinButton("TeamDPanel");
            if (teamEButton == null) teamEButton = FindJoinButton("TeamEPanel");

            _teamButtons = new[] { teamAButton, teamBButton, teamCButton, teamDButton, teamEButton };

            if (teamAPanel == null) teamAPanel = FindSceneObjectByName("TeamAPanel");
            if (teamBPanel == null) teamBPanel = FindSceneObjectByName("TeamBPanel");
            if (teamCPanel == null) teamCPanel = FindSceneObjectByName("TeamCPanel");
            if (teamDPanel == null) teamDPanel = FindSceneObjectByName("TeamDPanel");
            if (teamEPanel == null) teamEPanel = FindSceneObjectByName("TeamEPanel");

            _teamPanels = new[] { teamAPanel, teamBPanel, teamCPanel, teamDPanel, teamEPanel };
        }

        static GameObject FindSceneObjectByName(string objectName)
        {
            var transforms = UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < transforms.Length; i++)
            {
                var transform = transforms[i];
                if (transform.name != objectName)
                    continue;
                var scene = transform.gameObject.scene;
                if (!scene.IsValid() || !scene.isLoaded)
                    continue;
                return transform.gameObject;
            }

            return null;
        }

        bool EnsureTeamUiReferences()
        {
            bool hadMissing = false;
            for (int i = 0; i < TeamOrder.Length; i++)
            {
                if (_teamPanels[i] != null && _teamButtons[i] != null)
                    continue;

                hadMissing = true;
                ResolveMissingReferences();
                break;
            }

            for (int i = 0; i < TeamOrder.Length; i++)
            {
                if (_teamPanels[i] == null && _teamButtons[i] != null)
                    _teamPanels[i] = ResolveTeamPanelFromButton(_teamButtons[i]);
            }

            return hadMissing;
        }

        static GameObject ResolveTeamPanelFromButton(Button button)
        {
            if (button == null)
                return null;

            var transform = button.transform;
            while (transform != null)
            {
                if (transform.name.StartsWith("Team") && transform.name.EndsWith("Panel"))
                    return transform.gameObject;
                transform = transform.parent;
            }

            return null;
        }

        static Button FindJoinButton(string panelName)
        {
            var panel = FindSceneObjectByName(panelName);
            if (panel == null) return null;

            var join = panel.transform.Find("Content/JoinButton");
            if (join != null && join.TryGetComponent(out Button nested))
                return nested;

            foreach (var button in panel.GetComponentsInChildren<Button>(true))
            {
                if (button.gameObject.name == "JoinButton")
                    return button;
            }

            return null;
        }

        void WirePlayButton()
        {
            if (playButton == null) return;
            // Production menu has no Quick join. This scene button is Local play only.
            bool showLocalPlay = TitanOrbitMultiplayerConfig.ShowLocalPlayOptions;
            playButton.gameObject.SetActive(showLocalPlay);
            if (!showLocalPlay)
                return;

            DisableChildRaycasts(playButton);
            EnsureMainMenuPlayButton();
            // [TITAN-ORBIT] Do NOT AddListener(OnPlayClicked) — MainMenuPlayButton owns onClick alone.
            playButton.onClick.RemoveListener(OnPlayClicked);
        }

        void EnsureMainMenuPlayButton()
        {
            if (playButton == null) return;
            if (playButton.GetComponent<MainMenuPlayButton>() == null)
                playButton.gameObject.AddComponent<MainMenuPlayButton>();
        }

        void WireTeamButtons()
        {
            for (int i = 0; i < TeamOrder.Length; i++)
                WireTeamButton(_teamButtons[i], TeamOrder[i]);
        }

        static void WireTeamButton(Button button, TeamId team)
        {
            if (button == null) return;

            DisableChildRaycasts(button);

            var join = button.GetComponent<TeamJoinButton>();
            if (join == null)
                join = button.gameObject.AddComponent<TeamJoinButton>();
            join.Configure(team);

            button.onClick.RemoveAllListeners();
            button.onClick.AddListener(join.JoinTeam);
        }

        static void DisableChildRaycasts(Button button)
        {
            foreach (var graphic in button.GetComponentsInChildren<Graphic>(true))
            {
                if (graphic.gameObject != button.gameObject)
                    graphic.raycastTarget = false;
            }
        }

        static void PickTeamStatic(TeamId team)
        {
            Debug.Log($"[NceGameFlow] PickTeam {team}.");
            if (TitanOrbitSessionManager.Instance == null)
            {
                Debug.LogError("[NceGameFlow] Cannot pick team: session manager missing.");
                return;
            }

            TitanOrbitSessionManager.Instance.RequestTeam(team);
        }

        /// <summary>
        /// [TITAN-ORBIT] If Join Team was clicked but <see cref="TeamChoiceResultRpc"/> never arrives,
        /// clear the in-flight latch and retry (then re-enable buttons). Prevents soft-lock on
        /// "Spawning your ship..." when RequestTeam is lost under Local Host IPC load.
        /// Does <b>not</b> fire while Confirm is deferred or a live owned-ship seed already exists —
        /// those are in-flight Join Team success (waiting on GhostReceive), not a lost RPC.
        /// </summary>
        /// <param name="teamPickInFlight">True while pick requested and not yet confirmed.</param>
        /// <param name="teamConfirmed">True after deferred Confirm flushed.</param>
        void TickTeamPickTimeoutWatchdog(bool teamPickInFlight, bool teamConfirmed)
        {
            // --- Success / idle / Instantiates-hold defer: reset or wait without retry ---
            // [TITAN-ORBIT] Deferred Confirm keeps TeamChoiceConfirmed false for ~PostTeamChoiceHold
            // frames after a successful TeamChoiceResult. Treating that as a lost RPC would
            // ClearTeamPickRequest + re-send RequestTeam while the ship is Instantiating.
            // Also wait while GhostReceive already seeded the owner hull — late Join Team clicks
            // used to look like a lost RPC while the snapshot was still in flight.
            World clientWorld = EcsGameBridge.ClientWorld;
            bool hasLiveSeed = clientWorld != null &&
                               clientWorld.IsCreated &&
                               LocalShipEntitySeed.HasLiveOwnedShipSeed(clientWorld.EntityManager);
            if (teamConfirmed ||
                !teamPickInFlight ||
                ClientTeamFlowState.HasDeferredTeamChoiceConfirmPending ||
                hasLiveSeed)
            {
                _teamPickRequestedAt = -1f;
                if (teamConfirmed || !IsInGameFlow())
                {
                    _teamPickRetryCount = 0;
                    if (teamConfirmed)
                        _teamPickTimeoutHint = null;
                }
                return;
            }

            // --- Rising edge of in-flight pick ---
            if (_teamPickRequestedAt < 0f)
            {
                _teamPickRequestedAt = Time.realtimeSinceStartup;
                _teamPickTimeoutHint = null;
                return;
            }

            if (Time.realtimeSinceStartup - _teamPickRequestedAt < TeamPickResultTimeoutSeconds)
                return;

            // --- Timeout: no TeamChoiceResult within window ---
            // Clear the optimistic latch so UI can leave "Spawning..." (caller recomputes flags).
            var team = ClientTeamFlowState.LastRequestedTeam;
            ClientTeamFlowState.ClearTeamPickRequest();
            _teamPickRequestedAt = -1f;

            if (_teamPickRetryCount < TeamPickMaxAutoRetries &&
                team != TeamId.None &&
                TitanOrbitSessionManager.Instance != null)
            {
                _teamPickRetryCount++;
                Debug.LogWarning(
                    $"[NceGameFlow] TeamChoiceResult timed out after {TeamPickResultTimeoutSeconds:0.#}s — " +
                    $"auto-retry RequestTeam {team} (attempt {_teamPickRetryCount}/{TeamPickMaxAutoRetries}).");
                // RequestTeam re-latches HasRequestedTeamPick — spawn-wait continues.
                TitanOrbitSessionManager.Instance.RequestTeam(team);
                return;
            }

            // --- Exhausted auto-retries: return player to team buttons ---
            _teamPickRetryCount = 0;
            _teamPickTimeoutHint = "Team join timed out — click a team again.";
            _statusMessage = _teamPickTimeoutHint;
            Debug.LogError(
                "[NceGameFlow] TeamChoiceResult timed out after retries. " +
                "RequestTeam may have been lost; choose a team again.");
        }

        /// <summary>
        /// [TITAN-ORBIT] After deferred Confirm, if no local hull appears, try seed recovery then
        /// one RequestTeam retry / return to team select. Prevents endless "Spawning your ship..."
        /// when Instantiates stay at map meta-N (debug 1af271).
        /// </summary>
        /// <param name="teamConfirmed">True after Confirm flushed.</param>
        /// <param name="hasShipLive">True when <see cref="EcsGameBridge.HasLocalPlayerShip"/> sees a hull.</param>
        void TickPostConfirmShipWatchdog(bool teamConfirmed, bool hasShipLive)
        {
            // --- Idle / success ---
            // Also treat a live owned-ship seed as success — HasLocalPlayerShip can lag one frame
            // after Confirm promotes PendingOwnedShip, and RequestTeam.Clear must not wipe it.
            World clientWorld = EcsGameBridge.ClientWorld;
            bool hasLiveSeed = clientWorld != null &&
                               clientWorld.IsCreated &&
                               LocalShipEntitySeed.HasLiveOwnedShipSeed(clientWorld.EntityManager);

            if (!teamConfirmed || hasShipLive || hasLiveSeed || _latchedHasShipThisSession)
            {
                _postConfirmShipWaitAt = -1f;
                if (hasShipLive || hasLiveSeed || _latchedHasShipThisSession)
                    _postConfirmShipRetryCount = 0;
                return;
            }

            // --- Rising edge after Confirm with no hull ---
            if (_postConfirmShipWaitAt < 0f)
            {
                _postConfirmShipWaitAt = Time.realtimeSinceStartup;
                return;
            }

            // --- Recover seed once Instantiates backlog / TeamChoice hold is clear ---
            // [TITAN-ORBIT] TryRecoverOwnedShip is Crash!!!-gated; only call when safe.
            if (!ClientJoinSettleCache.ShouldSkipShipEntityQueries)
            {
                if (clientWorld != null && clientWorld.IsCreated)
                    LocalShipEntitySeed.TryRecoverOwnedShip(clientWorld.EntityManager);
            }

            if (EcsGameBridge.HasLocalPlayerShip() ||
                (clientWorld != null &&
                 clientWorld.IsCreated &&
                 LocalShipEntitySeed.HasLiveOwnedShipSeed(clientWorld.EntityManager)))
            {
                _postConfirmShipWaitAt = -1f;
                _postConfirmShipRetryCount = 0;
                return;
            }

            if (Time.realtimeSinceStartup - _postConfirmShipWaitAt < PostConfirmShipTimeoutSeconds)
                return;

            // --- Timeout: no hull after Confirm ---
            // [TITAN-ORBIT] Do not Clear() a seed we never saw — RequestTeam clears on retry.
            // Clearing here wiped a same-frame seed and bounced UI back to Join Team.
            var team = ClientTeamFlowState.LastRequestedTeam;
            ClientTeamFlowState.ResetTeamChoiceForShipSpawnFailure();
            _postConfirmShipWaitAt = -1f;
            _latchedHasShipThisSession = false;

            if (_postConfirmShipRetryCount < PostConfirmShipMaxAutoRetries &&
                team != TeamId.None &&
                TitanOrbitSessionManager.Instance != null)
            {
                _postConfirmShipRetryCount++;
                Debug.LogWarning(
                    $"[NceGameFlow] Confirm+no-hull after {PostConfirmShipTimeoutSeconds:0.#}s — " +
                    $"auto-retry RequestTeam {team} " +
                    $"(attempt {_postConfirmShipRetryCount}/{PostConfirmShipMaxAutoRetries}).");
                TitanOrbitSessionManager.Instance.RequestTeam(team);
                return;
            }

            _postConfirmShipRetryCount = 0;
            _teamPickTimeoutHint = "Ship failed to spawn — click a team again.";
            _statusMessage = _teamPickTimeoutHint;
            Debug.LogError(
                "[NceGameFlow] Local ship never Instantiated after TeamChoice Confirm. " +
                "Returning to team select (check GhostCollection ship prefab / GhostSend).");
        }

        IEnumerator WaitAndStartLocalPlay()
        {
            float deadline = Time.realtimeSinceStartup + 20f;
            while (Time.realtimeSinceStartup < deadline)
            {
                if (HasPlayableClientWorld())
                {
                    TryStartLocalPlay();
                    yield break;
                }

                yield return null;
            }

            TryStartLocalPlay();
        }

        void OnPlayClicked()
        {
            TryStartLocalPlay();
        }

        void TryStartLocalPlay()
        {
            if (EcsGameBridge.IsNetworkInGame())
                return;

            if (TitanOrbitSessionManager.Instance == null)
            {
                _statusMessage = "Session manager missing. Run Titan Orbit → Setup NetCode Game (Full).";
                PushStatusToUi();
                Debug.LogError("[NceGameFlow] TitanOrbitSessionManager not found on NceGameRoot.");
                return;
            }

            if (!TitanOrbitMultiplayerConfig.ShowLocalPlayOptions)
            {
                _statusMessage = "Use Join game to enter a match.";
                PushStatusToUi();
                return;
            }

            if (!HasPlayableClientWorld())
            {
                _statusMessage = "No ClientWorld. Run Titan Orbit > Configure Multiplayer For Local Play, then use the main Editor Game tab.";
                PushStatusToUi();
                Debug.LogError("[NceGameFlow] ClientWorld missing. client=" + DescribeWorld(ClientServerBootstrap.ClientWorld) +
                               " server=" + DescribeWorld(ClientServerBootstrap.ServerWorld) +
                               ". Run menu: Titan Orbit > Configure Multiplayer For Local Play. " +
                               "Use the main Editor Game tab (not a Server-only player window). " +
                               "Check the ▾ dropdown next to the Play button — pick Default or Client+Server for Main Editor.");
                return;
            }

            // [TITAN-ORBIT] Main Editor: ServerWorld is created in StartLocalPlay (not at Play enter).
            // MPPM additional instances are client-only and join the host.

            _statusMessage = TitanOrbitPlayModeUtility.IsMppmAdditionalEditorInstance()
                ? "Connecting to host..."
                : "Connecting to game server...";
            if (playButton != null)
                playButton.interactable = false;

            BeginLoadingOverlay();

            if (TitanOrbitPlayModeUtility.IsMppmAdditionalEditorInstance())
                TitanOrbitSessionManager.Instance.StartLocalClientForLanTest();
            else
                TitanOrbitSessionManager.Instance.StartLocalPlay();
            _autoStartSent = true;
        }

        static bool HasPlayableClientWorld()
        {
            var client = ClientServerBootstrap.ClientWorld;
            if (client == null || !client.IsCreated)
                return false;
            return client.EntityManager.CreateEntityQuery(typeof(NetworkStreamDriver)).CalculateEntityCount() > 0;
        }

        static bool HasPlayableServerWorld()
        {
            var server = ClientServerBootstrap.ServerWorld;
            if (server == null || !server.IsCreated)
                return false;
            return server.EntityManager.CreateEntityQuery(typeof(NetworkStreamDriver)).CalculateEntityCount() > 0;
        }

        static string DescribeWorld(World world)
        {
            if (world == null) return "null";
            if (!world.IsCreated) return world.Name + "(disposed)";
            return world.Name;
        }

        void UpdateStatusFromSession()
        {
            var session = TitanOrbitSessionManager.Instance;

            if (IsInGameFlow() && IsMapReadyForTeamSelection() && !EcsGameBridge.HasLocalPlayerShip() &&
                !ClientTeamFlowState.IsRejoinChoicePending)
            {
                _statusMessage = "Choose a team.";
                if (playButton != null)
                    playButton.interactable = true;
                return;
            }

            if (session != null && !string.IsNullOrEmpty(session.LastStatusMessage))
                _statusMessage = session.LastStatusMessage;

            if (IsInGameFlow())
            {
                if (playButton != null)
                    playButton.interactable = true;
                return;
            }

            if (_autoStartSent && session != null && !session.IsInGame)
                _statusMessage = "Still connecting... check Console for errors. Click Play to retry.";
        }

        void PickTeam(TeamId team) => PickTeamStatic(team);

        void TryAutoPickTeamInEditor()
        {
#if UNITY_SERVER
            return;
#endif
            // MPPM additional players choose their team manually.
            if (TitanOrbitPlayModeUtility.IsMppmAdditionalEditorInstance())
                return;

            if (!Application.isEditor || _autoPickSent || !autoPickTeamAInEditor)
                return;

            if (ClientTeamFlowState.IsRejoinChoicePending || ClientTeamFlowState.ChoseStartFreshShip)
                return;

            if (!IsInGameFlow() || !EcsGameBridge.IsMapLoadingComplete())
                return;
            if (!EcsGameBridge.TryGetActiveTeamCount(out _))
                return;
            if (EcsGameBridge.TryGetLocalShipPosition(out _))
                return;
            if (ClientTeamFlowState.TeamChoiceConfirmed)
                return;

            if (_connectedAt < 0f)
                _connectedAt = Time.time;

            if (Time.time - _connectedAt < autoPickDelaySeconds)
                return;

            _autoPickSent = true;
            PickTeam(TeamId.TeamA);
        }

        /// <summary>
        /// True when Join Team may appear: map ghosts/proxies are ready <b>and</b> hidden
        /// Orbit Menu warmup <b>and</b> graphics warmup finished (or were skipped / timed out).
        /// First spawn used to hitch on menus and 60↔30 VSync-bounce on first-draw shaders.
        /// </summary>
        bool IsMapReadyForTeamSelection()
        {
            return EcsGameBridge.IsMapLoadingComplete() &&
                   OrbitMenuJoinWarmupGate.IsCompleteOrNotNeeded &&
                   PresentationJoinWarmupGate.IsCompleteOrNotNeeded;
        }

        bool IsInGameFlow() => EcsGameBridge.IsNetworkInGame();

        /// <summary>
        /// Turns the gameplay HUD on for play, or keeps it alive-but-invisible from connect
        /// until the first ship, so its widgets are already built and laid out at spawn.
        /// Restores CanvasGroup alpha when the ship actually appears.
        /// </summary>
        /// <param name="showGameplayHud">True when the player should see HUD chrome.</param>
        /// <param name="keepAliveForWarmup">True while the player is connected but has no ship yet.</param>
        void ApplyGameplayHudRoot(bool showGameplayHud, bool keepAliveForWarmup)
        {
            IsGameplayHudVisible = showGameplayHud;

            // --- Repair a shared-canvas fade from the first minimap-warmup bug ---
            // Fading Transform.root hid LoadingScreen + Join Team. Undo that every frame
            // until those overlays are visible again.
            RestoreSharedUiCanvasIfFaded();

            if (gameplayRoot == null)
                return;

            gameplayRoot.SetActive(showGameplayHud || keepAliveForWarmup);

            // Never attach CanvasGroup to a root that also owns loading / team panels.
            if (GameplayRootHostsJoinFlowUi())
                return;

            var group = gameplayRoot.GetComponent<CanvasGroup>();
            if (group == null && keepAliveForWarmup)
                group = gameplayRoot.AddComponent<CanvasGroup>();
            if (group == null)
                return;

            bool visible = showGameplayHud;
            group.alpha = visible ? 1f : 0f;
            group.interactable = visible;
            group.blocksRaycasts = visible;
        }

        /// <summary>
        /// True when <see cref="gameplayRoot"/> is actually the shared canvas (or otherwise
        /// contains loading / team UI). Fading that object hides Join Team.
        /// </summary>
        bool GameplayRootHostsJoinFlowUi()
        {
            if (gameplayRoot == null)
                return false;

            // --- Cache: HUD hierarchy does not grow loading / team panels at runtime ---
            if (_gameplayRootHostsJoinFlowResolved)
                return _gameplayRootHostsJoinFlow;

            bool hosts = gameplayRoot.GetComponentInChildren<LoadingScreenControllerNce>(true) != null;
            if (!hosts)
            {
                Transform tr = gameplayRoot.transform;
                hosts = tr.Find("TeamSelectionPanel") != null ||
                        tr.Find("LobbyPanel") != null ||
                        tr.Find("MainMenuPanel") != null ||
                        tr.Find("LoadingScreenController") != null;
            }

            _gameplayRootHostsJoinFlow = hosts;
            _gameplayRootHostsJoinFlowResolved = true;
            return hosts;
        }

        /// <summary>
        /// If a CanvasGroup on the shared UI canvas was set to alpha 0, restore it.
        /// The HUD object named HUD may stay faded until gameplay.
        /// </summary>
        void RestoreSharedUiCanvasIfFaded()
        {
            if (_sharedUiCanvasRestoreDone)
                return;

            RestoreCanvasGroupIfFaded(loadingRoot);
            RestoreCanvasGroupIfFaded(teamSelectionPanel);
            RestoreCanvasGroupIfFaded(lobbyPanel);
            RestoreCanvasGroupIfFaded(mainMenuPanel);
            if (_loadingScreen != null)
                RestoreCanvasGroupIfFaded(_loadingScreen.gameObject);

            Canvas canvas = null;
            if (_loadingScreen != null)
                canvas = _loadingScreen.GetComponentInParent<Canvas>();
            if (canvas == null && loadingRoot != null)
                canvas = loadingRoot.GetComponentInParent<Canvas>();
            if (canvas == null && teamSelectionPanel != null)
                canvas = teamSelectionPanel.GetComponentInParent<Canvas>();
            if (canvas == null)
            {
                // Panels themselves are restored; no shared canvas to walk.
                _sharedUiCanvasRestoreDone = true;
                return;
            }

            Transform t = canvas.transform;
            while (t.parent != null)
            {
                var parentCanvas = t.parent.GetComponentInParent<Canvas>();
                if (parentCanvas == null)
                    break;
                t = parentCanvas.transform;
            }

            if (t.gameObject.name != "HUD")
                RestoreCanvasGroupIfFaded(t.gameObject);

            _sharedUiCanvasRestoreDone = true;
        }

        /// <summary>
        /// Cheap in-game HUD keep-alive. Returns true when menu/lobby/rejoin work can be skipped
        /// this frame. Match-won and disconnect still fall through to the full <see cref="RefreshUi"/>.
        /// </summary>
        /// <param name="connected">True when NetCode reports the client is in-game.</param>
        /// <returns>True when this frame already applied gameplay HUD state.</returns>
        bool TryRefreshGameplayHudFastPath(bool connected)
        {
            if (!connected || !_latchedHasShipThisSession)
                return false;
            if (!OrbitMenuJoinWarmupGate.IsCompleteOrNotNeeded)
                return false;
            if (ClientTeamFlowState.IsRejoinChoicePending)
                return false;

            // --- Victory / end-match: full UI owns the overlay ---
            if (EcsGameBridge.TryGetMatchState(out var match) && match.WinningTeam != TeamId.None)
                return false;

            bool menusOff =
                (mainMenuPanel == null || !mainMenuPanel.activeSelf) &&
                (lobbyPanel == null || !lobbyPanel.activeSelf) &&
                (teamSelectionPanel == null || !teamSelectionPanel.activeSelf) &&
                (loadingRoot == null || !loadingRoot.activeSelf);
            bool hudOn = gameplayRoot == null || gameplayRoot.activeSelf;
            bool statsOn = shipStatsPanel == null || shipStatsPanel.activeSelf;
            if (menusOff && hudOn && statsOn)
                return true;

            // --- Keep menus off, HUD on (only SetActive when wrong) ---
            if (mainMenuPanel != null && mainMenuPanel.activeSelf)
                mainMenuPanel.SetActive(false);
            if (lobbyPanel != null && lobbyPanel.activeSelf)
                lobbyPanel.SetActive(false);
            if (teamSelectionPanel != null && teamSelectionPanel.activeSelf)
                teamSelectionPanel.SetActive(false);
            if (loadingRoot != null && loadingRoot.activeSelf)
                loadingRoot.SetActive(false);
            if (_loadingScreen != null)
                _loadingScreen.Hide();

            ApplyGameplayHudRoot(true, false);
            if (shipStatsPanel != null && !shipStatsPanel.activeSelf)
                shipStatsPanel.SetActive(true);
            return true;
        }

        /// <summary>Un-hides a join-flow object that still has a leftover alpha-0 CanvasGroup.</summary>
        static void RestoreCanvasGroupIfFaded(GameObject go)
        {
            if (go == null || go.name == "HUD")
                return;
            var group = go.GetComponent<CanvasGroup>();
            if (group == null || group.alpha >= 0.99f)
                return;
            group.alpha = 1f;
            group.interactable = true;
            group.blocksRaycasts = true;
        }

        /// <summary>How long to wait for the server to answer before showing the ordinary team screen.</summary>
        const float ReconnectAnswerSeconds = 12f;

        /// <summary>How long to wait for the hull after the server said yes.</summary>
        const float ReconnectShipSeconds = 20f;

        /// <summary>Gap between two requests. The first can arrive before the server knows who we are.</summary>
        const float ReconnectAskSeconds = 2f;

        /// <summary>True once this reconnect has restarted the menu and graphics warmup.</summary>
        bool _reconnectWarmupReset;

        /// <summary>Realtime when the current wait began. Negative while there is none.</summary>
        float _reconnectWaitSince = -1f;

        /// <summary>Realtime of the last request. Negative before the first.</summary>
        float _reconnectAskedAt = -1f;

        ClientReconnectFlow.Phase _reconnectPhaseSeen;

        /// <summary>
        /// Last part of an automatic reconnect: once the map is in, ask the server for the ship
        /// and hold the overlay until it arrives. When the server has no answer in time, the
        /// ordinary screens take over, including the saved-ship card.
        /// </summary>
        /// <returns>True while the loading overlay should stay up.</returns>
        bool TickReconnectShip(bool mapReady, bool hasShip)
        {
            var phase = ClientReconnectFlow.Current;
            if (phase != _reconnectPhaseSeen)
            {
                _reconnectPhaseSeen = phase;
                _reconnectWaitSince = -1f;
                _reconnectAskedAt = -1f;
            }

            if (phase == ClientReconnectFlow.Phase.None)
                return false;
            if (phase == ClientReconnectFlow.Phase.Linking || !mapReady)
                return true;

            float now = Time.realtimeSinceStartup;
            if (_reconnectWaitSince < 0f)
                _reconnectWaitSince = now;

            float limit = phase == ClientReconnectFlow.Phase.ShipGranted ? ReconnectShipSeconds : ReconnectAnswerSeconds;
            if (hasShip || now - _reconnectWaitSince > limit)
            {
                Debug.Log("[NceGameFlow] Reconnect finished. ship=" + hasShip + " phase=" + phase + ".");
                ClientReconnectFlow.End();
                return false;
            }

            if (phase == ClientReconnectFlow.Phase.ResumingShip &&
                (_reconnectAskedAt < 0f || now - _reconnectAskedAt >= ReconnectAskSeconds))
            {
                _reconnectAskedAt = now;
                if (TitanOrbitSessionManager.Instance != null)
                    TitanOrbitSessionManager.Instance.RequestReconnectShip();
            }

            return true;
        }

        void RefreshUi()
        {
            if (TitanOrbitPlayModeUtility.IsMppmAdditionalEditorInstance() && IsInGameFlow() && _mppmConnectedSince < 0f)
                _mppmConnectedSince = Time.time;

            bool connecting = TitanOrbitSessionManager.IsJoinConnecting;
            bool connected = IsInGameFlow();

            // Dropped WebGL sessions bump LeaveGeneration from the session manager. Apply it
            // before this frame decides the map is already loaded.
            EcsGameBridge.ConsumeSessionLeave();
            if (!connected && !connecting)
            {
                EcsGameBridge.IsMapLoadingComplete();
                ReleaseLoadingLatchesWhenIdle();
            }

            // --- Hidden Orbit Menu warmup while connecting / loading ---
            // [TITAN-ORBIT] Start as soon as Play begins so chrome Instantiates under the
            // overlay, not after Join Team. LoadingScreen also ticks; a frame stamp
            // prevents double-advance. After complete, do NOT Tick — the handler used to
            // FindFirstObjectByType every in-game frame (Profiler: 12–19 ms on this Update).
            if ((connecting || connected) && !OrbitMenuJoinWarmupGate.IsCompleteOrNotNeeded)
                OrbitMenuJoinWarmupGate.Tick();
            if ((connecting || connected) && !PresentationJoinWarmupGate.IsCompleteOrNotNeeded)
                PresentationJoinWarmupGate.Tick();
            if (TitanOrbitSessionManager.IsDedicatedOnlineClient && connected && _dedicatedConnectedAt < 0f)
                _dedicatedConnectedAt = Time.time;
            // An automatic reconnect never shows the menu, so it needs the same clean start here.
            // The leave above already threw away what the last warmup built.
            bool startReconnect = !connected &&
                                  ClientReconnectFlow.Current == ClientReconnectFlow.Phase.Linking &&
                                  !_reconnectWarmupReset;
            _reconnectWarmupReset = ClientReconnectFlow.Current == ClientReconnectFlow.Phase.Linking &&
                                    (_reconnectWarmupReset || startReconnect);
            if ((!connected && !connecting) || startReconnect)
            {
                _dedicatedConnectedAt = -1f;
                _sharedUiCanvasRestoreDone = false;
                _gameplayRootHostsJoinFlowResolved = false;
                OrbitMenuJoinWarmupGate.ResetSession();
                PresentationJoinWarmupGate.ResetSession();
            }

            // --- In-game flying: skip menu/lobby walks ---
            // [TITAN-ORBIT] Full RefreshUi rebuilt team panels, restored canvases, and queried
            // rejoin/match/team-count every frame. Once the ship is latched those are idle.
            if (TryRefreshGameplayHudFastPath(connected))
                return;

            RestoreSharedUiCanvasIfFaded();

            bool mapLoaded = connected && IsMapReadyForTeamSelection();

            ShipState rejoinShipState = default;
            bool hasLiveRejoinShip = connected &&
                                     EcsGameBridge.TryGetRejoinableShipForLocalPlayer(out rejoinShipState);
            bool hasSessionOffer = connected && SessionShipOfferCache.HasOffer;
            if (!hasLiveRejoinShip && hasSessionOffer)
                rejoinShipState = SessionShipOfferCache.Summary;
            bool hasRejoinableShip = hasLiveRejoinShip || hasSessionOffer;
            // Only evaluate rejoin once basic map readiness is met — stale ships during galaxy build must not block flow.
            if (mapLoaded)
                ClientTeamFlowState.TryNotifyRejoinableShip(hasRejoinableShip);

            int activeTeamsForUi = 0;
            // [TITAN-ORBIT] Team count from MapSessionMeta / homes — required before team picker UI.
            bool knowsTeamCount = connected &&
                                  EcsGameBridge.TryGetActiveTeamCount(out activeTeamsForUi) &&
                                  activeTeamsForUi > 0;

            // --- Map ready vs team ready (do not conflate) ---
            // [TITAN-ORBIT] Old dedicated path: mapReady required knowsTeamCount, but knowsTeamCount
            // also required mapLoaded — and showTeamCountWait required mapReady && !knowsTeamCount
            // (impossible). Windows clients sat on "Queuing map visuals... N/N" forever even at 100%.
            // Loading dismisses when the map heuristic completes; "Preparing teams..." covers meta lag.
            bool mapReady = connected && mapLoaded;
            bool hasShipLive = connected && EcsGameBridge.HasLocalPlayerShip();
            if (!connected)
                _latchedHasShipThisSession = false;
            else if (hasShipLive)
                _latchedHasShipThisSession = true;

            // Prefer live detect; latch covers GhostSpawnBacklog false-negatives mid-combat.
            bool hasShip = hasShipLive || _latchedHasShipThisSession;
            bool teamConfirmed = ClientTeamFlowState.TeamChoiceConfirmed;
            bool teamPickInFlight = ClientTeamFlowState.HasRequestedTeamPick && !teamConfirmed;

            // --- Spawn-wait watchdog (lost RequestTeam / missing TeamChoiceResult) ---
            // [TITAN-ORBIT] Failed sessions: RequestTeam logged, no TeamManagement spawn, UI stuck on
            // "Spawning your ship..." forever because HasRequestedTeamPick never cleared. Retry then
            // re-enable team buttons so the player is not soft-locked.
            // Run BEFORE showTeam / showSpawnWait so ClearTeamPickRequest / auto-retry re-latch
            // are reflected in the same frame (otherwise buttons stay disabled one frame late,
            // and final timeout still painted "Spawning your ship...").
            TickTeamPickTimeoutWatchdog(teamPickInFlight, teamConfirmed);
            TickPostConfirmShipWatchdog(teamConfirmed, hasShipLive);
            teamConfirmed = ClientTeamFlowState.TeamChoiceConfirmed;
            teamPickInFlight = ClientTeamFlowState.HasRequestedTeamPick && !teamConfirmed;
            hasShipLive = connected && EcsGameBridge.HasLocalPlayerShip();
            if (hasShipLive)
                _latchedHasShipThisSession = true;
            hasShip = hasShipLive || _latchedHasShipThisSession;

            // --- Automatic reconnect ---
            // The overlay stays up until the ship is back, so none of the choices below apply.
            bool reconnecting = TickReconnectShip(mapReady, hasShip);

            bool showRejoinChoice = connected && mapReady && hasRejoinableShip && !reconnecting &&
                                    ClientTeamFlowState.IsRejoinChoicePending &&
                                    !teamConfirmed && !ClientTeamFlowState.HasRequestedTeamPick;
            bool allowTeamPick = ClientTeamFlowState.ChoseStartFreshShip ||
                                 (!ClientTeamFlowState.IsRejoinChoicePending &&
                                  !ClientTeamFlowState.HasRequestedTeamPick &&
                                  !hasRejoinableShip);
            bool showLoading = connected && !mapReady &&
                               !ClientTeamFlowState.TeamChoiceConfirmed &&
                               !ClientTeamFlowState.HasRequestedTeamPick;
            allowTeamPick &= !reconnecting;
            bool showTeamCountWait = connected && mapReady && allowTeamPick && !hasShip && !teamConfirmed &&
                                     !teamPickInFlight && !knowsTeamCount;
            bool showTeam = connected && mapReady && allowTeamPick && !hasShip && !teamConfirmed &&
                            !teamPickInFlight && knowsTeamCount && !showRejoinChoice;
            // Do not re-enter spawn-wait lobby after we already had a ship (would flash dark overlay).
            bool showSpawnWait = connected && (teamConfirmed || teamPickInFlight) && !hasShip && !reconnecting &&
                                 !showRejoinChoice && !_latchedHasShipThisSession;

            if (TitanOrbitPlayModeUtility.IsMppmAdditionalEditorInstance() && connected && !mapReady && !_loggedWaitingForMap)
            {
                _loggedWaitingForMap = true;
                Debug.Log("[NceGameFlow] MPPM Player " + TitanOrbitPlayModeUtility.GetMppmPlayerNumber() +
                          " connected — waiting for host. Start the match on the Main Editor (Play → pick a team).");
            }

            if (showTeam && TitanOrbitPlayModeUtility.IsMppmAdditionalEditorInstance() && !_loggedTeamUiReady)
            {
                _loggedTeamUiReady = true;
                Debug.Log("[NceGameFlow] MPPM Player " + TitanOrbitPlayModeUtility.GetMppmPlayerNumber() +
                          " — team selection ready. Click Join on any team.");
            }

            // --- Loading Map owns the screen ---
            // [TITAN-ORBIT] Overlay until JoinWorldReady AND Orbit Menu warmup — not extra
            // recipe/hydrate/GoInGame ORs that can disagree with Join Team.
            // Compute this BEFORE toggling MainMenuPanel so Play cannot flash under the
            // slightly transparent loading backdrop for a frame.
            bool joinPresentationReady = IsMapReadyForTeamSelection();
            bool joinHandoff = _joinBrowser != null && _joinBrowser.IsHandedOffToLoading;
            bool showLoadingOverlay =
                _holdLoadingOverlay ||
                joinHandoff ||
                reconnecting ||
                (connecting && !connected) ||
                (EcsGameBridge.HasClientNetworkId() &&
                 !joinPresentationReady &&
                 !ClientTeamFlowState.TeamChoiceConfirmed &&
                 !ClientTeamFlowState.HasRequestedTeamPick);

            if (joinPresentationReady ||
                ClientTeamFlowState.TeamChoiceConfirmed ||
                ClientTeamFlowState.HasRequestedTeamPick)
            {
                _holdLoadingOverlay = false;
                if (_joinBrowser != null)
                    _joinBrowser.ClearLoadingHandoff();
            }

            if (mainMenuPanel != null)
                mainMenuPanel.SetActive(!connected && !connecting &&
                                      !showLoadingOverlay &&
                                      !MatchCloseGate.SuppressMainMenu &&
                                      (_joinBrowser == null || !_joinBrowser.IsVisible));

            if (showRejoinChoice && hasRejoinableShip && _rejoinChoice != null)
                _rejoinChoice.Show(rejoinShipState);
            else if (_rejoinChoice != null && _rejoinChoice.IsVisible)
            {
                _rejoinChoice.Hide();
            }

            if (playButton != null && mainMenuPanel != null && mainMenuPanel.activeSelf)
                playButton.gameObject.SetActive(TitanOrbitMultiplayerConfig.ShowLocalPlayOptions);

            // --- Planet lock for Join Team (cards stay visible) ---
            // [TITAN-ORBIT] Scan before the status line so "no planets" copy matches the buttons
            // the same frame. Empty cache is not "every team is eliminated."
            UpdateJoinPlanetLock(showTeam, activeTeamsForUi);

            if (statusText != null)
            {
                if (!connected || showLoading || showRejoinChoice || showTeam || showTeamCountWait || showSpawnWait || connecting)
                    statusText.text = reconnecting
                        ? "Reconnecting to your match..."
                        : connecting && !connected
                        ? (TitanOrbitSessionManager.IsDedicatedJoinConnecting
                            ? "Connecting to dedicated server..."
                            : "Connecting...")
                        : !connected
                        ? _statusMessage
                        : showLoading
                            ? TitanOrbitSessionManager.IsDedicatedOnlineClient
                                ? "Syncing map from dedicated server..."
                                : "Building galaxy..."
                            : showRejoinChoice
                                ? "You have a ship in this match."
                            : showTeamCountWait
                                ? "Preparing teams..."
                            : showTeam
                                ? ResolveTeamPickPrompt()
                            : showSpawnWait
                                ? "Spawning your ship..."
                                : "Choose a team.";
            }

            // Loading screen alone while map builds; LobbyPanel dim covers team pick / spawn wait
            // (TeamSelectionPanel itself draws no container fill — only the team cards with space art).
            if (lobbyPanel != null)
                lobbyPanel.SetActive((showTeam || showTeamCountWait || showSpawnWait) && !showRejoinChoice);
            if (teamSelectionPanel != null)
                teamSelectionPanel.SetActive(showTeam);
            // Ensure nebula backgrounds are on the cards when Join Team becomes visible.
            if (showTeam)
                CleanupJoinTeamScreenUi();

            if (showLoadingOverlay && _joinBrowser != null && _joinBrowser.IsVisible)
                _joinBrowser.DismissForLoading();

            if (loadingRoot != null)
                loadingRoot.SetActive(showLoadingOverlay);
            if (_loadingScreen != null)
            {
                if (showLoadingOverlay)
                    _loadingScreen.Show();
                else
                    _loadingScreen.Hide();
            }

            if (showTeam)
            {
                if (EnsureTeamUiReferences())
                    WireTeamButtons();
                EnsureUniformTeamPanelWidths();
                ApplyActiveTeamVisibility(activeTeamsForUi);
                SetTeamButtonsInteractable(true, activeTeamsForUi);
                // --- Live panel stats (worlds, gem bars, crew, team score) ---
                // [TITAN-ORBIT] Scene placeholders stay at 0 until this binder runs each frame.
                JoinTeamPanelStatsBinder.Refresh(_teamPanels, activeTeamsForUi);
            }
            else if (!connected)
            {
                RestoreTeamPanelsForNextSelection();
                SetTeamButtonsInteractable(false, MapGenerationLogic.MaxSupportedTeams);
            }
            else
            {
                SetTeamButtonsInteractable(false, MapGenerationLogic.MaxSupportedTeams);
            }

            bool matchWon = EcsGameBridge.TryGetMatchState(out var match) && match.WinningTeam != TeamId.None;
            bool showGameplayHud = connected && mapReady && hasShip && !showRejoinChoice &&
                                   !ClientTeamFlowState.IsRejoinChoicePending && !matchWon;
            // Keep HUD alive (hidden) while join warmup Instantiates minimap blips / TMP meshes
            // and while graphics warmup still draws cold shaders. The HUD used to stay inactive
            // until spawn, then the first visible frame created every disc and compiled HUD fonts.
            // [TITAN-ORBIT] Stay alive through Join Team too. Switching the HUD off here and back
            // on at spawn re-ran OnEnable and a full layout for every widget in the first frame
            // of play. Alpha 0 keeps it invisible and unclickable until the ship exists.
            bool keepHudAliveForWarmup = (connecting || connected) && !_latchedHasShipThisSession;

            ApplyGameplayHudRoot(showGameplayHud, keepHudAliveForWarmup);

            if (shipStatsPanel != null)
                shipStatsPanel.SetActive(showGameplayHud);
        }

        /// <summary>
        /// Nothing is connected or connecting, so there is nothing to load. These latches are
        /// normally dropped when the map is ready or by the Escape menu. A link that died during
        /// the load reached neither, and the loading screen covered the menu from then on.
        /// </summary>
        void ReleaseLoadingLatchesWhenIdle()
        {
            if (EcsGameBridge.HasClientNetworkId())
                return;

            _holdLoadingOverlay = false;
            // A join in progress still needs its handoff to know the list has to come back.
            if (_joinBrowser != null && !_joinBrowser.IsJoinInProgress)
                _joinBrowser.ClearLoadingHandoff();
        }

        /// <summary>
        /// Hides the main menu and shows the loading overlay immediately — before connecting
        /// flags exist — so Play cannot peek through the backdrop for a frame.
        /// </summary>
        void BeginLoadingOverlay()
        {
            _holdLoadingOverlay = true;
            if (mainMenuPanel != null)
                mainMenuPanel.SetActive(false);
            EnsureLoadingScreen();
            if (loadingRoot != null)
                loadingRoot.SetActive(true);
            if (_loadingScreen != null)
                _loadingScreen.Show();
        }

        void EnsureLoadingScreen()
        {
            if (_loadingScreen != null)
                return;

            if (loadingRoot != null)
                _loadingScreen = loadingRoot.GetComponent<LoadingScreenControllerNce>();

            if (_loadingScreen == null)
            {
                var loadingGo = GameObject.Find("LoadingScreenController");
                if (loadingGo != null)
                {
                    loadingRoot = loadingGo;
                    _loadingScreen = loadingGo.GetComponent<LoadingScreenControllerNce>();
                    if (_loadingScreen == null)
                        _loadingScreen = loadingGo.AddComponent<LoadingScreenControllerNce>();
                }
            }
        }

        /// <summary>
        /// Resources path for the Join Team card nebula (same art as the world SpaceBackground).
        /// Copied under Resources so player builds can <see cref="Resources.Load{T}"/> it.
        /// </summary>
        const string TeamPanelSpaceSpriteResourcesPath = "UI/Backgrounds/SpaceBackground";

        /// <summary>Cached nebula sprite for TeamA…TeamE panel Images (loaded once).</summary>
        static Sprite s_TeamPanelSpaceSprite;

        void CleanupJoinTeamScreenUi()
        {
            // --- One-time chrome (legacy labels + LobbyPanel / container fills) ---
            if (!_joinTeamUiCleaned)
            {
                _joinTeamUiCleaned = true;

                if (lobbyPanel != null)
                {
                    HideChildIfPresent(lobbyPanel.transform, "PlayerCount");
                    HideChildIfPresent(lobbyPanel.transform, "RoomName");
                    HideChildIfPresent(lobbyPanel.transform, "TeamStatus");
                }

                // [TITAN-ORBIT] LobbyPanel: soft transparent dim (Main Menu style).
                // TeamSelectionPanel: no fill (layout only).
                ApplyJoinTeamSpaceBackdrop(lobbyPanel);
                HideJoinTeamContainerBackground(teamSelectionPanel);
            }

            // --- Team cards: always refresh nebula fill + TitleBar accent ---
            // Cheap, and lets palette tweaks apply when Join Team becomes visible again.
            if (_teamPanels != null)
            {
                for (int i = 0; i < _teamPanels.Length; i++)
                    ApplyTeamPanelVisuals(_teamPanels[i]);
            }
        }

        /// <summary>Hides a direct child by name when present (legacy lobby labels).</summary>
        static void HideChildIfPresent(Transform parent, string childName)
        {
            var child = parent.Find(childName);
            if (child != null)
                child.gameObject.SetActive(false);
        }

        /// <summary>
        /// Full-screen Join Team dim — same soft navy tint as Main Menu / Join Game so the
        /// scrolling world <c>SpaceBackground</c> still reads behind the UI.
        /// </summary>
        /// <param name="root">Usually <c>LobbyPanel</c>; null-safe no-op.</param>
        static void ApplyJoinTeamSpaceBackdrop(GameObject root)
        {
            if (root == null)
                return;
            if (!root.TryGetComponent<Image>(out var image))
                return;

            // [TITAN-ORBIT] Shared helper — identical color/alpha to Main Menu & Join Game overlays.
            MainMenuPresenter.ApplyTransparentMenuBackdrop(image);
            image.type = Image.Type.Simple;
            image.preserveAspect = false;
        }

        /// <summary>
        /// TitleBar fill alpha when painted with the canonical team color.
        /// Opaque enough to read as a solid accent strip; text still sits on top.
        /// </summary>
        const float TeamPanelAccentBarAlpha = 0.92f;

        /// <summary>
        /// Soft darken on the nebula sprite itself (multiply grey) so labels stay readable.
        /// Team hue is NOT applied here — see <see cref="TeamPanelTintOverlayAlpha"/>.
        /// </summary>
        const float TeamPanelNebulaScrim = 0.12f;

        /// <summary>
        /// Alpha of the solid team-color overlay drawn over the nebula.
        /// [UGUI] Multiply-tinting Image.color on a blue-heavy SpaceBackground barely shows
        /// red/green/orange — a semi-transparent solid overlay actually reads as team tint.
        /// </summary>
        const float TeamPanelTintOverlayAlpha = 0.05f;

        /// <summary>Runtime child name for the team-color wash over each card nebula.</summary>
        const string TeamPanelTintOverlayName = "TeamTintOverlay";

        /// <summary>
        /// Applies Join Team card visuals: nebula fill + solid team wash overlay, TitleBar accent,
        /// and matching Outline. Overlay (not Image multiply) is what makes the faction tint visible.
        /// </summary>
        /// <param name="root">TeamAPanel…TeamEPanel root; null-safe no-op.</param>
        static void ApplyTeamPanelVisuals(GameObject root)
        {
            if (root == null)
                return;

            // --- Resolve faction RGB once (panel name → TeamId palette) ---
            if (!TryGetTeamColorForPanel(root, out Color teamRgb))
            {
                // Fallback: keep scene-authored Image RGB if the GO was renamed.
                if (root.TryGetComponent<Image>(out var fallbackImage))
                    teamRgb = new Color(fallbackImage.color.r, fallbackImage.color.g, fallbackImage.color.b, 1f);
                else
                    teamRgb = Color.white;
            }

            ApplyTeamPanelSpaceBackgroundImage(root);
            ApplyTeamPanelTintOverlay(root, teamRgb);
            ApplyTeamPanelAccentBar(root, teamRgb);
            ApplyTeamPanelOutline(root, teamRgb);
        }

        /// <summary>
        /// Puts the shared space nebula sprite on the team card root Image with a near-neutral
        /// multiply so art stays bright. Team color comes from <see cref="ApplyTeamPanelTintOverlay"/>.
        /// </summary>
        /// <param name="root">TeamAPanel…TeamEPanel root; null-safe no-op.</param>
        static void ApplyTeamPanelSpaceBackgroundImage(GameObject root)
        {
            if (root == null)
                return;
            if (!root.TryGetComponent<Image>(out var image))
                return;

            Sprite space = ResolveTeamPanelSpaceSprite();
            if (space == null)
            {
                Debug.LogWarning(
                    "[NceGameFlow] Team panel space sprite missing at Resources/" +
                    TeamPanelSpaceSpriteResourcesPath +
                    ". Team cards will keep solid color fills.");
                return;
            }

            // [UNITY] Keep sprite multiply near-white — do not bake team hue into Image.color.
            image.sprite = space;
            image.type = Image.Type.Simple;
            image.preserveAspect = false;
            image.raycastTarget = true;

            float grey = 1f - TeamPanelNebulaScrim;
            image.color = new Color(grey, grey, grey, 1f);
        }

        /// <summary>
        /// Ensures a full-rect child Image behind Content that paints a semi-transparent solid
        /// team color over the nebula. This is the visible "panel tint" players expect.
        /// </summary>
        /// <param name="root">TeamAPanel…TeamEPanel root.</param>
        /// <param name="teamRgb">Canonical team RGB (alpha ignored; we set overlay alpha).</param>
        static void ApplyTeamPanelTintOverlay(GameObject root, Color teamRgb)
        {
            if (root == null)
                return;

            // --- Find or create the wash layer ---
            Transform existing = root.transform.Find(TeamPanelTintOverlayName);
            GameObject overlayGo;
            if (existing != null)
            {
                overlayGo = existing.gameObject;
            }
            else
            {
                // [UNITY] New UI child under the panel; drawn above root Image, below Content.
                overlayGo = new GameObject(TeamPanelTintOverlayName, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                overlayGo.layer = root.layer;
                overlayGo.transform.SetParent(root.transform, false);
            }

            // Sibling 0 = first drawn after the panel's own Image (Content stays on top for text/buttons).
            overlayGo.transform.SetSiblingIndex(0);

            var rect = overlayGo.GetComponent<RectTransform>();
            // Stretch to the full card so the wash matches the nebula rect.
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.localScale = Vector3.one;

            // If a parent LayoutGroup ever appears, keep this decorative layer out of layout math.
            if (!overlayGo.TryGetComponent<LayoutElement>(out var layoutElement))
                layoutElement = overlayGo.AddComponent<LayoutElement>();
            layoutElement.ignoreLayout = true;

            var overlayImage = overlayGo.GetComponent<Image>();
            // Solid fill (no sprite) so alpha blends the true team RGB over the nebula.
            overlayImage.sprite = null;
            overlayImage.type = Image.Type.Simple;
            overlayImage.preserveAspect = false;
            overlayImage.raycastTarget = false;

            Color wash = teamRgb;
            wash.a = TeamPanelTintOverlayAlpha;
            overlayImage.color = wash;
        }

        /// <summary>
        /// Paints Content/TitleBar with the solid team color — the strong "team colour bar"
        /// on top of the softer tinted nebula fill.
        /// </summary>
        /// <param name="root">TeamAPanel…TeamEPanel root.</param>
        /// <param name="teamRgb">Canonical team RGB (alpha ignored; we set accent alpha).</param>
        static void ApplyTeamPanelAccentBar(GameObject root, Color teamRgb)
        {
            if (root == null)
                return;

            // SampleScene path: Team*Panel/Content/TitleBar (Image + LayoutElement height ~32).
            Transform titleBar = root.transform.Find("Content/TitleBar");
            if (titleBar == null)
                titleBar = FindChildRecursiveByName(root.transform, "TitleBar");
            if (titleBar == null || !titleBar.TryGetComponent<Image>(out var barImage))
                return;

            // Solid fill — drop any Placeholder HUD sprite so hue is pure team color.
            barImage.sprite = null;
            barImage.type = Image.Type.Simple;
            barImage.preserveAspect = false;
            Color accent = teamRgb;
            accent.a = TeamPanelAccentBarAlpha;
            barImage.color = accent;
        }

        /// <summary>
        /// Tints the card Outline with the team color so the panel edge matches the TitleBar accent.
        /// </summary>
        /// <param name="root">TeamAPanel…TeamEPanel root.</param>
        /// <param name="teamRgb">Canonical team RGB.</param>
        static void ApplyTeamPanelOutline(GameObject root, Color teamRgb)
        {
            if (root == null)
                return;
            if (!root.TryGetComponent<Outline>(out var outline))
                return;

            // Slightly brighter edge so the outline pops against the nebula fill.
            Color edge = Color.Lerp(teamRgb, Color.white, 0.35f);
            edge.a = 1f;
            outline.effectColor = edge;
        }

        /// <summary>
        /// Depth-first search for a child Transform by exact name (TitleBar fallback if path differs).
        /// </summary>
        static Transform FindChildRecursiveByName(Transform parent, string childName)
        {
            if (parent == null || string.IsNullOrEmpty(childName))
                return null;

            for (int i = 0; i < parent.childCount; i++)
            {
                Transform child = parent.GetChild(i);
                if (child.name == childName)
                    return child;

                Transform nested = FindChildRecursiveByName(child, childName);
                if (nested != null)
                    return nested;
            }

            return null;
        }

        /// <summary>
        /// Maps TeamAPanel…TeamEPanel to the shared <see cref="TeamIdExtensions.ToColor"/> palette.
        /// </summary>
        static bool TryGetTeamColorForPanel(GameObject root, out Color color)
        {
            color = Color.white;
            if (root == null)
                return false;

            // [TITAN-ORBIT] Panel names are authored in SampleScene as TeamAPanel … TeamEPanel.
            switch (root.name)
            {
                case "TeamAPanel":
                    color = TeamId.TeamA.ToColor();
                    return true;
                case "TeamBPanel":
                    color = TeamId.TeamB.ToColor();
                    return true;
                case "TeamCPanel":
                    color = TeamId.TeamC.ToColor();
                    return true;
                case "TeamDPanel":
                    color = TeamId.TeamD.ToColor();
                    return true;
                case "TeamEPanel":
                    color = TeamId.TeamE.ToColor();
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Loads the Join Team nebula sprite once from Resources (player-safe path).
        /// </summary>
        static Sprite ResolveTeamPanelSpaceSprite()
        {
            if (s_TeamPanelSpaceSprite != null)
                return s_TeamPanelSpaceSprite;

            // Resources.Load<Sprite> works when the texture importer type is Sprite (2D).
            s_TeamPanelSpaceSprite = Resources.Load<Sprite>(TeamPanelSpaceSpriteResourcesPath);
            if (s_TeamPanelSpaceSprite != null)
                return s_TeamPanelSpaceSprite;

            // Fallback: some importers expose the asset as Texture2D with a sub-sprite.
            var sprites = Resources.LoadAll<Sprite>(TeamPanelSpaceSpriteResourcesPath);
            if (sprites != null && sprites.Length > 0)
            {
                s_TeamPanelSpaceSprite = sprites[0];
                return s_TeamPanelSpaceSprite;
            }

            return null;
        }

        /// <summary>
        /// Makes the TeamSelectionPanel container Image fully transparent so it no longer draws
        /// a box behind the team cards. Layout (HorizontalLayoutGroup) still runs on the same GO.
        /// </summary>
        /// <param name="root">Usually <c>TeamSelectionPanel</c>; null-safe no-op.</param>
        static void HideJoinTeamContainerBackground(GameObject root)
        {
            if (root == null)
                return;

            if (!root.TryGetComponent<Image>(out var image))
                return;

            // [UNITY] Keep the Image component (layout / raycasts) but draw nothing.
            // [TITAN-ORBIT] LobbyPanel + team cards carry the look; this second fill was redundant.
            image.sprite = null;
            image.type = Image.Type.Simple;
            image.preserveAspect = false;
            var c = image.color;
            c.a = 0f;
            image.color = c;
            image.raycastTarget = false;
        }

        void EnsureUniformTeamPanelWidths()
        {
            if (_teamPanelWidthsConfigured || teamSelectionPanel == null)
                return;

            var layout = teamSelectionPanel.GetComponent<HorizontalLayoutGroup>();
            if (layout == null)
                return;

            var containerRect = teamSelectionPanel.GetComponent<RectTransform>();
            if (containerRect == null)
                return;

            Canvas.ForceUpdateCanvases();
            float containerWidth = containerRect.rect.width;
            if (containerWidth <= 0f)
                return;

            int maxTeams = MapGenerationLogic.MaxSupportedTeams;
            float padding = layout.padding.horizontal;
            float spacingTotal = layout.spacing * Mathf.Max(0, maxTeams - 1);
            float panelWidth = (containerWidth - padding - spacingTotal) / maxTeams;
            if (panelWidth <= 0f)
                return;

            layout.childForceExpandWidth = false;

            for (int i = 0; i < TeamOrder.Length; i++)
            {
                var panel = _teamPanels[i] ?? ResolveTeamPanelFromButton(_teamButtons[i]);
                if (panel == null)
                    continue;

                var layoutElement = panel.GetComponent<LayoutElement>();
                if (layoutElement == null)
                    layoutElement = panel.AddComponent<LayoutElement>();

                layoutElement.preferredWidth = panelWidth;
                layoutElement.flexibleWidth = 0f;
            }

            _teamPanelWidthsConfigured = true;
        }

        /// <summary>
        /// Shows every team rolled for this match. A team that owns no planets stays on screen;
        /// <see cref="SetTeamButtonsInteractable"/> turns Join off for that card.
        /// </summary>
        void ApplyActiveTeamVisibility(int activeTeamCount)
        {
            for (int i = 0; i < TeamOrder.Length; i++)
            {
                bool inMatch = activeTeamCount > 0 && (int)TeamOrder[i] <= activeTeamCount;
                var panel = _teamPanels[i] ?? ResolveTeamPanelFromButton(_teamButtons[i]);
                if (panel != null)
                    panel.SetActive(inMatch);
                else if (_teamButtons[i] != null)
                    _teamButtons[i].gameObject.SetActive(inMatch);
            }

            if (teamSelectionPanel != null)
                LayoutRebuilder.ForceRebuildLayoutImmediate(teamSelectionPanel.GetComponent<RectTransform>());
        }

        void RestoreTeamPanelsForNextSelection()
        {
            for (int i = 0; i < TeamOrder.Length; i++)
            {
                if (_teamPanels[i] != null)
                    _teamPanels[i].SetActive(true);
                else if (_teamButtons[i] != null)
                    _teamButtons[i].gameObject.SetActive(true);
            }
        }

        /// <summary>
        /// Fills <see cref="_teamHasNoPlanets"/> from the quarantine-safe planet cache.
        /// Call while Join Team is visible, before the status line and join buttons update.
        /// </summary>
        void UpdateJoinPlanetLock(bool showTeam, int activeTeamCount)
        {
            // --- Reset ---
            _joinPlanetSnapshotReady = false;
            _joinScreenHasJoinableTeam = !showTeam;
            for (int i = 0; i < _teamHasNoPlanets.Length; i++)
                _teamHasNoPlanets[i] = false;

            if (!showTeam || activeTeamCount <= 0)
                return;

            // [TITAN-ORBIT] GetCachedPlanetCount is 0 while join settle has not filled the cache.
            // Treating that as "no planets" would lock every Join button on a fresh match.
            int cachedPlanets = EcsGameBridge.GetCachedPlanetCount();
            _joinPlanetSnapshotReady = cachedPlanets > 0;
            if (!_joinPlanetSnapshotReady)
            {
                _joinScreenHasJoinableTeam = true;
                return;
            }

            for (int i = 0; i < TeamOrder.Length; i++)
            {
                if ((int)TeamOrder[i] > activeTeamCount)
                    continue;

                bool ownsPlanet = EcsGameBridge.TeamOwnsAnyPlanet(TeamOrder[i]);
                _teamHasNoPlanets[i] = !ownsPlanet;
                if (ownsPlanet)
                    _joinScreenHasJoinableTeam = true;
            }
        }

        /// <summary>Status line while the Join Team cards are up.</summary>
        string ResolveTeamPickPrompt()
        {
            if (!string.IsNullOrEmpty(_teamPickTimeoutHint))
                return _teamPickTimeoutHint;
            if (!string.IsNullOrEmpty(ClientTeamFlowState.LastPickRejection))
                return ClientTeamFlowState.LastPickRejection;
            if (_joinPlanetSnapshotReady && !_joinScreenHasJoinableTeam)
                return "No team has a planet left to join.";
            return "Choose a team to spawn your ship.";
        }

        void SetTeamButtonsInteractable(bool interactable, int activeTeamCount)
        {
            for (int i = 0; i < TeamOrder.Length; i++)
            {
                if (_teamButtons[i] == null)
                    continue;

                bool teamActive = activeTeamCount > 0 && (int)TeamOrder[i] <= activeTeamCount;
                // Planet-less teams stay visible. Join stays off until they own a world again.
                bool noPlanets = interactable && teamActive && _teamHasNoPlanets[i];
                _teamButtons[i].interactable = interactable && teamActive && !noPlanets;
                ApplyJoinButtonLabel(i, TeamOrder[i], noPlanets);
            }
        }

        /// <summary>Sets the Join caption to "Join A" or "No planets" without rewriting unchanged TMP.</summary>
        void ApplyJoinButtonLabel(int index, TeamId team, bool noPlanets)
        {
            if (_teamJoinLabels == null || _teamJoinLabels.Length != TeamOrder.Length)
                _teamJoinLabels = new TextMeshProUGUI[TeamOrder.Length];

            var label = _teamJoinLabels[index];
            if (label == null && _teamButtons[index] != null)
            {
                label = _teamButtons[index].GetComponentInChildren<TextMeshProUGUI>(true);
                _teamJoinLabels[index] = label;
            }

            if (label == null)
                return;

            string next = noPlanets ? "No planets" : "Join " + team.ToLetter();
            if (!string.Equals(label.text, next, StringComparison.Ordinal))
                label.text = next;
        }
    }
}
