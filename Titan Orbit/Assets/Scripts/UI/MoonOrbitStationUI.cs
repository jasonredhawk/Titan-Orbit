using System;
using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.Simulation;
using TitanOrbit.Systems;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Moon orbit station menu: deposit gems, ship upgrade tree, and store.
    /// Client-only hybrid UI. Ship-tree unlock / purchase rules live here: a moon
    /// only builds hulls up to its own level, owned cards swap free on any moon that big,
    /// and a Titan already in flight swaps only onto the same tree slot. When
    /// <see cref="GameManager.DebugFreeShipUpgradeTree"/> is enabled in the Inspector
    /// (NceGameRoot → Game Manager), every tree node is free to click for local testing.
    /// <see cref="GameManager.DebugFreeGear"/> and <see cref="GameManager.DebugFreeCards"/>
    /// skip gem prices on the store / spin path the same way.
    /// Unique MEGA cards disable after purchase and show the owner's name so every
    /// docked player can see who holds that hull.
    /// Paired with <see cref="MoonOrbitStoreSystem"/> on the server for purchase validation.
    /// </summary>
    public class MoonOrbitStationUI : MonoBehaviour, IOrbitStationHost
    {
        const float MainPanelScreenWidthFraction = 0.78f;
        const float LeftMargin = 12f;
        const float TopOffsetBelowShipStats = 168f;

        [SerializeField] UpgradeTree upgradeTree;
        [SerializeField] ShipUpgradeTreeUI shipUpgradeTreePrefab;
        [SerializeField] Sprite panelBackgroundSprite;
        [SerializeField] Sprite buttonSprite;

        GameObject _rootPanel;
        GameObject _storePanel;
        GameObject _shipsTabContent;
        RectTransform _mainPanelRt;
        OrbitDockSidebarPanelUI _sidebar;
        ShipUpgradeTreeUI _shipTree;
        TextMeshProUGUI _gemsText;
        int _storePlanetId;
        int _homePlanetId;
        float _contributedGems;
        float _gemsRequestAccum;
        /// <summary>
        /// Accrual for throttled full ECS refresh (tree/store). Deposit digits update every frame /
        /// on beat — rebuilding the ship tree every Update was a major Orbit Menu hitch.
        /// </summary>
        float _fullUiRefreshAccum;
        const float FullUiRefreshIntervalSeconds = 0.25f;
        int _lastFullRefreshShipLevel = int.MinValue;
        int _lastFullRefreshBranch = int.MinValue;
        bool _visible;
        readonly List<int> _nextTargets = new List<int>(4);

        /// <summary>Store row bindings so <see cref="RefreshStore"/> can update level-scaled prices.</summary>
        sealed class StoreRowBinding
        {
            public StoreItemType ItemType;
            public TextMeshProUGUI Label;
        }

        readonly List<StoreRowBinding> _storeRows = new List<StoreRowBinding>(8);

        public UpgradeTree UpgradeTree => upgradeTree;
        public float ContributedGems => _contributedGems;
        public int StorePlanetId => _storePlanetId;
        public int StorePlanetLevel { get; private set; } = 1;
        public int HomePlanetLevel { get; private set; } = 1;
        public int ShipLevel { get; private set; } = 1;
        public int BranchIndex { get; private set; }

        /// <summary>L1–L6 cards this player can swap to for free, including on a lower-level moon.</summary>
        public uint OwnedLadderMask { get; private set; } = OwnedShipLadder.StarterMask;

        public static MoonOrbitStationUI Instance { get; private set; }

        public static MoonOrbitStationUI GetOrCreate()
        {
            if (Instance != null)
                return Instance;

            Canvas canvas = FindOverlayCanvas();
            if (canvas == null)
            {
                var canvasGo = new GameObject("MoonOrbitCanvas");
                canvas = canvasGo.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 200;
                canvas.additionalShaderChannels =
                    AdditionalCanvasShaderChannels.TexCoord1
                    | AdditionalCanvasShaderChannels.Normal
                    | AdditionalCanvasShaderChannels.Tangent;
                var scaler = canvasGo.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920f, 1080f);
                canvasGo.AddComponent<GraphicRaycaster>();
                EnsureEventSystemExists();
            }

            var go = new GameObject("MoonOrbitStationUI");
            var hostRt = go.AddComponent<RectTransform>();
            hostRt.SetParent(canvas.transform, false);
            hostRt.anchorMin = Vector2.zero;
            hostRt.anchorMax = Vector2.one;
            hostRt.offsetMin = hostRt.offsetMax = Vector2.zero;

            Instance = go.AddComponent<MoonOrbitStationUI>();
            return Instance;
        }

        static Canvas FindOverlayCanvas()
        {
            var canvases = UnityEngine.Object.FindObjectsByType<Canvas>(FindObjectsSortMode.None);
            Canvas best = null;
            for (int i = 0; i < canvases.Length; i++)
            {
                var canvas = canvases[i];
                if (canvas == null || !canvas.isActiveAndEnabled)
                    continue;
                if (canvas.renderMode != RenderMode.ScreenSpaceOverlay)
                    continue;
                // Rocket / brakes / fire-type HUDs hide their panels; never steal those canvases for Orbit Menu.
                if (canvas.GetComponent<RocketLoadoutHUD>() != null)
                    continue;
                if (canvas.GetComponent<SpaceBrakesHUD>() != null)
                    continue;
                if (canvas.GetComponent<BulletTypeHUD>() != null)
                    continue;
                if (best == null || canvas.sortingOrder > best.sortingOrder)
                    best = canvas;
            }

            return best;
        }

        static void EnsureEventSystemExists()
        {
            if (UnityEngine.Object.FindFirstObjectByType<UnityEngine.EventSystems.EventSystem>() != null)
                return;

            var esGo = new GameObject("EventSystem");
            esGo.AddComponent<UnityEngine.EventSystems.EventSystem>();
#if ENABLE_INPUT_SYSTEM
            esGo.AddComponent<UnityEngine.InputSystem.UI.InputSystemUIInputModule>();
#else
            esGo.AddComponent<UnityEngine.EventSystems.StandaloneInputModule>();
#endif
        }

        void Awake()
        {
            // --- Unity lifecycle ---
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;

            // [TITAN-ORBIT] Debug free-tree flag lives on GameManager (Inspector on NceGameRoot).
            // EnsureExists creates a fallback only when the scene object is missing.
            GameManager.EnsureExists();

            if (upgradeTree == null)
                upgradeTree = Resources.Load<UpgradeTree>("UpgradeTree");
            EnsureUiBuilt();
            Hide();
        }

        /// <summary>
        /// True when designers enabled free ship-tree unlocks on <see cref="GameManager"/>.
        /// Same gate the old <c>OrbitStationUI</c> used before the moon menu rewrite.
        /// </summary>
        static bool IsDebugFreeShipUpgradeTree() => GameManager.IsDebugFreeShipUpgradeTreeActive;

        void OnDestroy()
        {
            // --- Unity lifecycle ---
            if (Instance == this)
            {
                Instance = null;
                MoonOrbitClientState.SetOrbitMenuVisible(false);
            }
        }

        void Update()
        {
            // --- Per-frame refresh ---
            // Authoritative Bank from contributed-gems RPC (reconcile optimistic metronome ticks).
            if (MoonOrbitClientState.TryConsumeContributedGems(out float gems))
                OnContributedGemsReceived(gems);

            if (MoonOrbitClientState.TryConsumeStoreMessage(out string message))
                Debug.LogWarning($"[MoonOrbitStore] {message}");

            if (!_visible)
                return;

            // --- Deposit column: live while depositing (metronome + ghost cargo) ---
            // [TITAN-ORBIT] Do NOT call full RefreshFromEcs every frame — that rewrote store TMP,
            // refreshed the whole ship tree visual state, and repainted sidebar every Update,
            // which made the 0.5s deposit metronome feel choppy (GC + main-thread hitch).
            RefreshGemDepositFlow();

            // --- Tree / store: throttle unless level/branch changed ---
            bool needImmediateFull = false;
            if (EcsGameBridge.TryGetLocalShipState(out var ship))
            {
                int lvl = Mathf.Max(1, ship.ShipLevel);
                int branch = Mathf.Max(0, ship.BranchIndex);
                if (lvl != _lastFullRefreshShipLevel || branch != _lastFullRefreshBranch)
                    needImmediateFull = true;
            }

            _fullUiRefreshAccum += Time.deltaTime;
            if (needImmediateFull || _fullUiRefreshAccum >= FullUiRefreshIntervalSeconds)
            {
                _fullUiRefreshAccum = 0f;
                RefreshFromEcs();
            }

            _gemsRequestAccum += Time.deltaTime;
            // Keep polling while depositing — OnContributedGemsReceived soft-reconciles only.
            if (_gemsRequestAccum >= 1.5f)
            {
                _gemsRequestAccum = 0f;
                MoonOrbitRpcClient.RequestContributedGems(_homePlanetId);
            }
        }

        void OnEnable()
        {
            // --- Subscribe to deposit metronome for Bank UI sync ---
            MoonOrbitClientState.LocalDepositBeat += OnLocalDepositBeat;
        }

        void OnDisable()
        {
            MoonOrbitClientState.LocalDepositBeat -= OnLocalDepositBeat;
        }

        /// <summary>
        /// Metronome beat — snap Ship ↓ and Bank ↑ from optimistic state in the same stack as SFX.
        /// </summary>
        void OnLocalDepositBeat(float chunkAmount)
        {
            if (chunkAmount <= 0.001f)
                return;

            // NotifyLocalDepositBeat already added chunkAmount to OptimisticDepositBankGems.
            if (MoonOrbitClientState.TryGetOptimisticDepositBank(out float optBank))
                _contributedGems = optBank;
            else
                _contributedGems += chunkAmount;

            RefreshGemDepositFlow();
        }

        public void Show(int storePlanetId, int homePlanetId)
        {
            EnsureUiBuilt();

            _storePlanetId = storePlanetId;
            _homePlanetId = homePlanetId;
            _visible = true;
            MoonOrbitClientState.SetOrbitMenuVisible(true);
            if (_rootPanel != null)
                _rootPanel.SetActive(true);
            gameObject.SetActive(true);
            if (transform.parent != null)
                transform.parent.SetAsLastSibling();
            transform.SetAsLastSibling();

            bool autoDeposit = PlayerPrefs.GetInt(
                OrbitDockSidebarPanelUI.AutoDepositGemsPrefsKey,
                OrbitDockSidebarPanelUI.AutoDepositGemsDefaultEnabled) != 0;
            MoonOrbitRpcClient.SetWantDepositGems(autoDeposit);
            MoonOrbitRpcClient.RequestContributedGems(_homePlanetId);
            OnNavSelected(OrbitDockSidebarPanelUI.NavTarget.Upgrades);
            RefreshFromEcs();
            Canvas.ForceUpdateCanvases();
            if (_mainPanelRt != null)
                LayoutRebuilder.ForceRebuildLayoutImmediate(_mainPanelRt);
            RefreshShipTree();
            ShipPowerBarStatHoverRelay.NotifyMenuShown();
        }

        public void Hide()
        {
            _visible = false;
            MoonOrbitClientState.SetOrbitMenuVisible(false);
            MoonOrbitRpcClient.SetWantDepositGems(false);
            if (_rootPanel != null)
                _rootPanel.SetActive(false);
            // Same rollover card as the live dock. Awake calls Hide before play;
            // closing the gate then is correct (menu is not on screen).
            ShipPowerBarStatHoverRelay.NotifyMenuHidden();
        }

        public void OnContributedGemsReceived(float amount)
        {
            // --- Authoritative Bank from server ---
            // [TITAN-ORBIT] While depositing, soft-reconcile into metronome Bank — never snap the
            // GEM DEPOSITS column to the RPC poll clock (that desynced it from Ship ↓ / SFX).
            MoonOrbitClientState.RememberContributedGems(amount);
            float inFlightChunk = 0f;
            if (EcsGameBridge.TryGetLocalShipDepositFeedback(out ShipDepositFeedback feedback))
                inFlightChunk = Mathf.Max(0f, feedback.LastChunkAmount);
            bool metronomeBank = MoonOrbitClientState.WantDepositGems
                || MoonOrbitClientState.TryGetOptimisticDepositBank(out _);
            if (metronomeBank)
            {
                MoonOrbitClientState.EnsureOptimisticDepositBankSeed(amount);
                // Same catch-up as OrbitStationUI: AI deposits jump the ledger by
                // more than one beat, and that gap has to show without a reopen.
                MoonOrbitClientState.ApplyAuthoritativeBankBaseline(amount, inFlightChunk);
                if (MoonOrbitClientState.TryGetOptimisticDepositBank(out float optBank))
                    _contributedGems = optBank;
                else
                    _contributedGems = amount;
            }
            else
            {
                _contributedGems = amount;
            }

            RefreshGemDepositFlow();
            if (_gemsText != null)
                _gemsText.text = $"Bank: {_contributedGems:0} gems";
        }

        /// <summary>
        /// Ship → Bank flow row: live (or optimistic) cargo, contributed Bank, and planet progress.
        /// Called on metronome beats and when ECS / RPC refresh the menu.
        /// </summary>
        void RefreshGemDepositFlow()
        {
            // --- Resolve ship cargo (prefer metronome estimate while depositing) ---
            float shipGems = 0f;
            bool haveGhost = EcsGameBridge.TryGetLocalShipState(out var ship);
            float ghostGems = haveGhost ? ship.CurrentGems : 0f;

            if (MoonOrbitClientState.TryGetOptimisticDepositCargo(out float optimisticCargo) &&
                !(optimisticCargo <= 0.001f && ghostGems > 0.001f))
                shipGems = optimisticCargo;
            else if (haveGhost)
            {
                shipGems = ghostGems;
                if (MoonOrbitClientState.WantDepositGems)
                    MoonOrbitClientState.EnsureOptimisticDepositCargoSeed(ghostGems);
            }

            // --- Bank (player toggle or AI moon beats) ---
            float bankGems = _contributedGems;
            if (MoonOrbitClientState.WantDepositGems
                || MoonOrbitClientState.TryGetOptimisticDepositBank(out _))
            {
                MoonOrbitClientState.EnsureOptimisticDepositBankSeed(_contributedGems);
                if (MoonOrbitClientState.TryGetOptimisticDepositBank(out float optBank))
                {
                    bankGems = optBank;
                    _contributedGems = optBank;
                }
            }

            // --- Planet treasury progress under the Bank banner ---
            float planetGems = 0f;
            int planetLevel = 1;
            if (_storePlanetId > 0 && EcsGameBridge.TryGetPlanetStateByPlanetId(_storePlanetId, out var planet))
            {
                planetGems = planet.CurrentGems;
                planetLevel = Mathf.Max(1, planet.PlanetLevel);
            }

            _sidebar?.RefreshDepositStatus(shipGems, bankGems, planetGems, planetLevel);
            _sidebar?.RefreshOrbitPlanetName(_storePlanetId);
        }

        void RefreshFromEcs()
        {
            if (!EcsGameBridge.TryGetLocalShipState(out var ship))
                return;

            // [NETCODE] BranchIndex is ghosted on ShipState (not only loadout).
            ShipLevel = Mathf.Max(1, ship.ShipLevel);
            BranchIndex = Mathf.Max(0, ship.BranchIndex);
            bool flyingMega = EcsGameBridge.TryGetLocalMegaShipState(out MegaShipState ownedMega) && ownedMega.IsMega;
            OwnedLadderMask = OwnedShipLadder.ResolveMenuMask(
                ship.OwnedLadderMask,
                ShipLevel,
                BranchIndex,
                flyingMega,
                flyingMega ? ownedMega.PreviousLevel : 0,
                flyingMega ? ownedMega.PreviousBranch : 0);
            _lastFullRefreshShipLevel = ShipLevel;
            _lastFullRefreshBranch = BranchIndex;

            if (EcsGameBridge.TryGetPlanetStateByPlanetId(_storePlanetId, out var storePlanet))
                StorePlanetLevel = Mathf.Max(1, storePlanet.PlanetLevel);

            HomePlanetLevel = StorePlanetLevel;
            if (_homePlanetId > 0 && EcsGameBridge.TryGetPlanetStateByPlanetId(_homePlanetId, out var home))
                HomePlanetLevel = Mathf.Max(1, home.PlanetLevel);

            RefreshShipTree();
            RefreshStore();
            RefreshGemDepositFlow();
            _sidebar?.RefreshCurrentShip(PopulateTreeNode, ResolvePowerBarStatMaxes());
        }

        void EnsureUiBuilt()
        {
            var hostRt = transform as RectTransform;
            if (hostRt == null)
                hostRt = gameObject.AddComponent<RectTransform>();

            hostRt.anchorMin = Vector2.zero;
            hostRt.anchorMax = Vector2.one;
            hostRt.offsetMin = hostRt.offsetMax = Vector2.zero;

            if (_rootPanel == null)
            {
                BuildUi();
                return;
            }

            var rootRt = _rootPanel.transform as RectTransform;
            if (rootRt == null || rootRt.rect.width < 8f || rootRt.rect.height < 8f)
            {
                if (_shipTree != null)
                    Destroy(_shipTree.gameObject);
                Destroy(_rootPanel);
                _rootPanel = null;
                _storePanel = null;
                _shipsTabContent = null;
                _mainPanelRt = null;
                _sidebar = null;
                _shipTree = null;
                _gemsText = null;
                _storeRows.Clear();
                BuildUi();
            }
        }

        void BuildUi()
        {
            _rootPanel = new GameObject("OrbitStationRoot");
            _rootPanel.transform.SetParent(transform, false);
            var rootRt = _rootPanel.AddComponent<RectTransform>();
            rootRt.anchorMin = Vector2.zero;
            rootRt.anchorMax = new Vector2(MainPanelScreenWidthFraction, 1f);
            rootRt.pivot = new Vector2(0f, 0.5f);
            rootRt.anchoredPosition = Vector2.zero;
            rootRt.offsetMin = new Vector2(LeftMargin, 12f);
            rootRt.offsetMax = new Vector2(0f, -TopOffsetBelowShipStats);

            var rootBg = _rootPanel.AddComponent<Image>();
            rootBg.color = new Color(0.08f, 0.1f, 0.16f, 0.94f);
            rootBg.raycastTarget = true;
            if (panelBackgroundSprite != null)
                rootBg.sprite = panelBackgroundSprite;

            var sidebarGo = new GameObject("Sidebar");
            sidebarGo.transform.SetParent(_rootPanel.transform, false);
            var sidebarRt = sidebarGo.AddComponent<RectTransform>();
            sidebarRt.anchorMin = new Vector2(0f, 0f);
            sidebarRt.anchorMax = new Vector2(0f, 1f);
            sidebarRt.pivot = new Vector2(0f, 0.5f);
            sidebarRt.anchoredPosition = Vector2.zero;
            sidebarRt.sizeDelta = new Vector2(OrbitDockSidebarPanelUI.PanelWidth, 0f);
            sidebarRt.offsetMin = new Vector2(0f, 48f);
            sidebarRt.offsetMax = new Vector2(OrbitDockSidebarPanelUI.PanelWidth, 0f);
            _sidebar = sidebarGo.AddComponent<OrbitDockSidebarPanelUI>();
            _sidebar.ConfigureVisuals(panelBackgroundSprite, buttonSprite, null);
            _sidebar.BindStation(this);
            _sidebar.BindNavigation(OnNavSelected);
            _sidebar.BindAutoDeposit(OnAutoDepositChanged);
            _sidebar.EnsureBuilt();

            var mainGo = new GameObject("MainPanel");
            mainGo.transform.SetParent(_rootPanel.transform, false);
            _mainPanelRt = mainGo.AddComponent<RectTransform>();
            _mainPanelRt.anchorMin = Vector2.zero;
            _mainPanelRt.anchorMax = Vector2.one;
            _mainPanelRt.offsetMin = new Vector2(OrbitDockSidebarPanelUI.PanelWidth + 8f, 48f);
            _mainPanelRt.offsetMax = Vector2.zero;

            _shipsTabContent = new GameObject("ShipsTab");
            _shipsTabContent.transform.SetParent(mainGo.transform, false);
            var shipsRt = _shipsTabContent.AddComponent<RectTransform>();
            shipsRt.anchorMin = Vector2.zero;
            shipsRt.anchorMax = Vector2.one;
            shipsRt.offsetMin = shipsRt.offsetMax = Vector2.zero;

            _storePanel = new GameObject("StorePanel");
            _storePanel.transform.SetParent(mainGo.transform, false);
            var storeRt = _storePanel.AddComponent<RectTransform>();
            storeRt.anchorMin = Vector2.zero;
            storeRt.anchorMax = Vector2.one;
            storeRt.offsetMin = storeRt.offsetMax = Vector2.zero;
            _storePanel.SetActive(false);

            EnsureShipTree(_shipsTabContent.transform);
            BuildStorePanel(_storePanel.transform);

            var depositRow = new GameObject("DepositRow");
            depositRow.transform.SetParent(_rootPanel.transform, false);
            var depositRt = depositRow.AddComponent<RectTransform>();
            depositRt.anchorMin = new Vector2(0f, 0f);
            depositRt.anchorMax = new Vector2(1f, 0f);
            depositRt.pivot = new Vector2(0.5f, 0f);
            depositRt.anchoredPosition = new Vector2(0f, 4f);
            depositRt.sizeDelta = new Vector2(-16f, 40f);

            _gemsText = CreateLabel(depositRow.transform, "Bank: 0 gems", 14f, TextAlignmentOptions.Left);
            var gemsRt = _gemsText.rectTransform;
            gemsRt.anchorMin = new Vector2(0f, 0f);
            gemsRt.anchorMax = new Vector2(0.55f, 1f);
            gemsRt.offsetMin = new Vector2(OrbitDockSidebarPanelUI.PanelWidth + 12f, 0f);
            gemsRt.offsetMax = Vector2.zero;

            var depositBtn = CreateButton(depositRow.transform, "Deposit Gems", new Vector2(0.72f, 0.5f));
            depositBtn.onClick.AddListener(() => MoonOrbitRpcClient.SetWantDepositGems(true));
        }

        void EnsureShipTree(Transform parent)
        {
            if (_shipTree != null)
                return;

            if (shipUpgradeTreePrefab == null)
            {
                shipUpgradeTreePrefab = Resources.Load<ShipUpgradeTreeUI>("ShipUpgradeTree");
                if (shipUpgradeTreePrefab == null)
                {
                    var prefabGo = Resources.Load<GameObject>("ShipUpgradeTree");
                    if (prefabGo != null)
                        shipUpgradeTreePrefab = prefabGo.GetComponent<ShipUpgradeTreeUI>();
                }
            }

            if (shipUpgradeTreePrefab == null)
            {
                var hint = CreateLabel(parent, "Assign ShipUpgradeTree prefab in Resources.", 16f, TextAlignmentOptions.Center);
                hint.rectTransform.anchorMin = Vector2.zero;
                hint.rectTransform.anchorMax = Vector2.one;
                hint.rectTransform.offsetMin = hint.rectTransform.offsetMax = Vector2.zero;
                return;
            }

            _shipTree = Instantiate(shipUpgradeTreePrefab, parent);
            _shipTree.BindStation(this);
            var treeRt = (RectTransform)_shipTree.transform;
            treeRt.anchorMin = Vector2.zero;
            treeRt.anchorMax = Vector2.one;
            treeRt.offsetMin = treeRt.offsetMax = Vector2.zero;
        }

        void BuildStorePanel(Transform parent)
        {
            _storeRows.Clear();
            var scrollGo = new GameObject("StoreScroll");
            scrollGo.transform.SetParent(parent, false);
            var scrollRt = scrollGo.AddComponent<RectTransform>();
            scrollRt.anchorMin = Vector2.zero;
            scrollRt.anchorMax = Vector2.one;
            scrollRt.offsetMin = scrollRt.offsetMax = Vector2.zero;
            var scroll = scrollGo.AddComponent<ScrollRect>();
            scroll.horizontal = false;

            var contentGo = new GameObject("Content");
            contentGo.transform.SetParent(scrollGo.transform, false);
            var contentRt = contentGo.AddComponent<RectTransform>();
            contentRt.anchorMin = new Vector2(0f, 1f);
            contentRt.anchorMax = new Vector2(1f, 1f);
            contentRt.pivot = new Vector2(0.5f, 1f);
            var vlg = contentGo.AddComponent<VerticalLayoutGroup>();
            vlg.spacing = 8f;
            vlg.padding = new RectOffset(8, 8, 8, 8);
            vlg.childControlHeight = true;
            vlg.childForceExpandHeight = false;
            contentGo.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            scroll.content = contentRt;
            scroll.viewport = scrollRt;

            AddStoreSection(contentGo.transform, "Drones", new[]
            {
                StoreItemType.FighterDrone,
                StoreItemType.ShieldDrone,
                StoreItemType.MiningDrone,
            });

            AddStoreSection(contentGo.transform, "Rockets & Mines", new[]
            {
                StoreItemType.SmallRockets,
                StoreItemType.SmallMines,
            });
        }

        void AddStoreSection(Transform parent, string title, StoreItemType[] items)
        {
            var header = CreateLabel(parent, title, 18f, TextAlignmentOptions.Left);
            header.fontStyle = FontStyles.Bold;
            var headerLe = header.gameObject.AddComponent<LayoutElement>();
            headerLe.preferredHeight = 28f;

            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];
                // Initial label uses level 1; RefreshStore rewrites with min(ship, planet)
                // and the live scale-1 gun fire power.
                string label = FormatStoreRowLabel(item, 1, 1, 0, null);
                var btn = CreateButton(parent, label, Vector2.zero);
                var le = btn.gameObject.AddComponent<LayoutElement>();
                le.preferredHeight = 52f;
                int captured = (int)item;
                btn.onClick.AddListener(() =>
                {
                    MoonOrbitRpcClient.PurchaseStoreItem(_homePlanetId, (StoreItemType)captured);
                    MoonOrbitRpcClient.RequestContributedGems(_homePlanetId);
                });

                // --- Keep label ref for level/price refresh ---
                var tmp = btn.GetComponentInChildren<TextMeshProUGUI>();
                if (tmp != null)
                    _storeRows.Add(new StoreRowBinding { ItemType = item, Label = tmp });
            }
        }

        /// <summary>
        /// Builds the store button caption for the store purchase level (min of ship and planet).
        /// When <see cref="GameManager.DebugFreeGear"/> is on, the gem price reads as Free.
        /// </summary>
        static string FormatStoreRowLabel(
            StoreItemType item,
            int shipLevel,
            int liveShipLevel,
            int weaponLevel,
            ShipFamilyDefinition family)
        {
            int level = Mathf.Max(1, shipLevel);
            float price = StoreItemData.GetPrice(item, level);
            string name = StoreItemData.IsLeveledStoreGood(item)
                ? StoreItemData.GetDisplayName(item, level)
                : StoreItemData.GetDisplayName(item);
            // Fighter / mining FP follows the live scale-1 gun. Price and Lv stay on the purchase cap.
            string desc = StoreItemData.GetDescription(
                item, level, weaponLevel, family, Mathf.Max(1, liveShipLevel));
            // [TITAN-ORBIT] Same GameManager Gear toggle the moon-dock GEAR tab uses.
            string priceText = GameManager.IsDebugFreeGearActive ? "Free" : $"{price:0}g";
            return string.IsNullOrEmpty(desc)
                ? $"{name} — {priceText}"
                : $"{name} — {priceText}\n<size=12>{desc}</size>";
        }

        void OnNavSelected(OrbitDockSidebarPanelUI.NavTarget target)
        {
            bool store = target == OrbitDockSidebarPanelUI.NavTarget.Store;
            if (_shipsTabContent != null)
                _shipsTabContent.SetActive(!store);
            if (_storePanel != null)
                _storePanel.SetActive(store);
            _sidebar?.SetActiveNav(target);
        }

        void OnAutoDepositChanged(bool enabled)
        {
            PlayerPrefs.SetInt(OrbitDockSidebarPanelUI.AutoDepositGemsPrefsKey, enabled ? 1 : 0);
            MoonOrbitRpcClient.SetWantDepositGems(enabled);
        }

        /// <summary>
        /// Rebuilds the moon-dock hull ladder. Paints FAMILY BONUSES first so
        /// <see cref="ShipUpgradeTreeUI.RebuildIfNeeded"/> can reserve matrix height
        /// before it sizes L1–L7 cards.
        /// </summary>
        void RefreshShipTree()
        {
            if (_shipTree == null || upgradeTree == null)
                return;

            // --- Lineage matrix then cards ---
            // [TITAN-ORBIT] ApplyFamilyIdentity writes the complete bonus board
            // (including 1× baseline dots). RebuildIfNeeded subtracts that height
            // from the node canvas so Cosmic Shark's four live fields do not cover hulls.
            _shipTree.ApplyFamilyIdentity(
                ResolveUpgradeTreeFamily(),
                ShipLevel,
                EcsGameBridge.ResolvePlanetFamilyBulletBankIndex(_storePlanetId));
            _shipTree.RebuildIfNeeded(true, MoonOrbitStationTreeKeys.MoonDockStructureKey);
            _shipTree.RefreshVisualState();
        }

        void RefreshStore()
        {
            // --- Rewrite drone rows at min(ship, this moon's planet) ---
            // [TITAN-ORBIT] A level-6 ship on a level-3 moon sees level-3 prices and HP.
            // Fighter / mining fire power still shows the live scale-1 gun (ship level + Fire Power).
            int level = StoreItemData.GetStorePurchaseLevel(ShipLevel, StorePlanetLevel);
            int liveShipLevel = Mathf.Max(1, ShipLevel);
            int weaponLevel = 0;
            if (EcsGameBridge.TryGetLocalShipState(out ShipState liveHull))
                liveShipLevel = Mathf.Max(1, liveHull.ShipLevel);
            if (EcsGameBridge.TryGetLocalShipAttributeUpgrades(out ShipAttributeUpgradeState fireAttrs))
                weaponLevel = Mathf.Max(0, fireAttrs.FirePower);
            ShipFamilyDefinition storeFamily = ResolveUpgradeTreeFamily();
            for (int i = 0; i < _storeRows.Count; i++)
            {
                var row = _storeRows[i];
                if (row?.Label == null)
                    continue;
                string label = FormatStoreRowLabel(row.ItemType, level, liveShipLevel, weaponLevel, storeFamily);
                if (row.Label.text != label)
                    row.Label.text = label;
            }
        }

        #region IOrbitStationHost

        public bool IsTreeDataAvailable() => upgradeTree != null && _storePlanetId > 0;

        public float GetShipTreeLayoutBasisWidthPublic()
        {
            if (_mainPanelRt != null && _mainPanelRt.rect.width > 8f)
                return _mainPanelRt.rect.width;
            return Screen.width * MainPanelScreenWidthFraction - OrbitDockSidebarPanelUI.PanelWidth - 32f;
        }

        public bool TryGetPlayerUpgradePathEdges(out HashSet<(int fL, int fB, int tL, int tB)> edges)
        {
            edges = new HashSet<(int, int, int, int)>();
            int level = ShipLevel;
            int branch = BranchIndex;
            if (level < 1)
                return false;

            while (level > 1)
            {
                int prevLevel = level - 1;
                int parentBranch = -1;
                int count = UpgradeTree.GetShipCountForLevel(prevLevel);
                for (int p = 0; p < count; p++)
                {
                    if (UpgradeTree.IsValidUpgradeStep(prevLevel, p, level, branch))
                    {
                        parentBranch = p;
                        break;
                    }
                }

                if (parentBranch < 0)
                {
                    edges.Clear();
                    return false;
                }

                edges.Add((prevLevel, parentBranch, level, branch));
                level = prevLevel;
                branch = parentBranch;
            }

            return true;
        }

        public void RefreshShipUpgradeTreeNodeStates(IReadOnlyList<ShipUpgradeTreeNodeUI> nodes, ShipPowerBarStatMaxes maxes)
        {
            // --- Hint line (debug vs normal purchase rules) ---
            UpdateShipTreeHintText();

            // --- Player names for unique MEGA occupancy chips ---
            // [HYBRID] OccupiedByNetworkId is ghosted on the planet slot. Names live in
            // PlayerNameRosterCache (announce RPC). Refresh once per tree paint, not per node.
            EcsGameBridge.RefreshPlayerDisplayNameCache();

            if (nodes == null)
                return;
            for (int i = 0; i < nodes.Count; i++)
                PopulateTreeNode(nodes[i], maxes);
        }

        /// <summary>
        /// Paints family + bullet type on the identity rail and keeps the old
        /// path-legend / debug subtitle hidden so it cannot sit under those labels.
        /// </summary>
        void UpdateShipTreeHintText()
        {
            if (_shipTree == null)
                return;

            _shipTree.EnsurePanelHeader();
            _shipTree.HidePanelTitle();
            _shipTree.ApplyFamilyIdentity(
                ResolveUpgradeTreeFamily(),
                ShipLevel,
                EcsGameBridge.ResolvePlanetFamilyBulletBankIndex(_storePlanetId));

            // Identity rail (family + bullet type) owns the top-left. Do not
            // put the path-legend / debug subtitle back underneath it.
            _shipTree.HideHint();
        }

        /// <summary>
        /// Colors, prices, and click handlers for one tree node (or current-ship display).
        /// Debug mode unlocks every node; normal mode only next-tier purchases / current slot.
        /// Level-7 MEGA cards that are already owned stay disabled and show the owner's name
        /// on the price chip (or "You" when this client is the owner).
        /// </summary>
        public void PopulateTreeNode(ShipUpgradeTreeNodeUI view, ShipPowerBarStatMaxes maxes)
        {
            if (view == null || upgradeTree == null)
                return;

            // --- Current-ship sidebar card ---
            // [HYBRID] Left panel "You" node uses the same populate path with IsCurrentShipDisplay.
            if (view.IsCurrentShipDisplay)
            {
                PopulateCurrentShipDisplayNode(view, maxes);
                return;
            }

            // --- Debug: unlock entire tree ---
            // [TITAN-ORBIT] GameManager.DebugFreeShipUpgradeTree — Inspector toggle on NceGameRoot.
            if (IsDebugFreeShipUpgradeTree())
            {
                PopulateTreeNodeDebug(view, maxes);
                return;
            }

            // --- Normal unlock / purchase eligibility ---
            int currentLevel = ShipLevel;
            int currentBranch = BranchIndex;
            int nextLevel = currentLevel + 1;
            bool isCurrent = view.Level == currentLevel && view.BranchIndex == currentBranch;
            bool megaOccupied = false;
            int megaOccupiedBy = 0;
            bool megaUnlockBlocked = false;
            bool megaUnarmed = false;
            if (view.Level == 7)
            {
                if (TryResolveMegaOccupancy(_storePlanetId, view.BranchIndex, out megaOccupiedBy, out megaUnarmed))
                    megaOccupied = megaOccupiedBy != 0;
                // Every Titan waits on a full gem bank, a free swap included. The hull being
                // flown is never blocked, so its card keeps saying "Current".
                if (!IsAlreadyFlyingTreeSlot(view.Level, view.BranchIndex)
                    && (!EcsGameBridge.TryGetPlanetStateByPlanetId(_storePlanetId, out var planetBank)
                        || !EcsGameBridge.IsPlanetMegaGemBankUnlocked(
                            _storePlanetId, planetBank.PlanetLevel, planetBank.CurrentGems)))
                    megaUnlockBlocked = true;
            }

            bool planetBlocksHull = view.Level < 7
                && !OwnedShipLadder.PlanetOffersHullLevel(view.Level, StorePlanetLevel);
            bool titanBranchLocked = view.Level == 7
                && currentLevel >= 7
                && view.BranchIndex != currentBranch;
            bool tierBlocked = view.Level < 7 && (planetBlocksHull || view.Level > HomePlanetLevel)
                || megaUnlockBlocked
                || titanBranchLocked;

            UpgradeTree.GetNextLevelBranchTargets(currentLevel, currentBranch, _nextTargets);
            bool isNextChoice = view.Level == nextLevel && _nextTargets.Contains(view.BranchIndex);
            // Level-7 cost is this card's parts. Levels 1–6 are the hull's gear sum.
            // Every card is priced, including ones this moon cannot sell yet.
            // A slot with no chassis is not free — the button stays locked until a price exists.
            int titanGemCost = view.Level == 7 ? ResolveTitanCardGemCost(view.BranchIndex) : 0;
            float nodeCost = 0f;
            bool hasNodePrice = false;
            if (view.Level == 7)
            {
                nodeCost = titanGemCost;
                hasNodePrice = true;
            }
            else if (TryGetChassisIdForTreeSlot(view.Level, view.BranchIndex, out string pricedChassis))
            {
                nodeCost = StatGemPricing.PriceFamilyHull(null, pricedChassis, view.Level);
                hasNodePrice = true;
            }
            bool hasChassis = TryGetChassisIdForTreeSlot(view.Level, view.BranchIndex, out _);
            bool ownedSlot = view.Level < 7
                && OwnedShipLadder.Contains(OwnedLadderMask, view.Level, view.BranchIndex);
            // Bought cards are Free wherever the planet is big enough to build them.
            bool canReclaim = ownedSlot
                && !planetBlocksHull
                && hasChassis
                && !megaOccupied
                && !megaUnarmed
                && !IsAlreadyFlyingTreeSlot(view.Level, view.BranchIndex);
            // Same Titan tree slot on this moon, different hull. Free. Other branches stay locked.
            bool canSwapTitan = view.Level == 7
                && currentLevel >= 7
                && view.BranchIndex == currentBranch
                && !megaUnlockBlocked
                && hasChassis
                && !megaOccupied
                && !megaUnarmed
                && !IsAlreadyFlyingTreeSlot(view.Level, view.BranchIndex);
            bool canPurchase = isNextChoice && hasNodePrice && _contributedGems >= nodeCost
                && !tierBlocked && !megaOccupied && !megaUnarmed && !ownedSlot;
            bool clickable = !megaOccupied && (canPurchase || canReclaim || canSwapTitan);

            view.SetInteractable(clickable);
            // Fill + ink stay paired. Available blue tiles need cream captions —
            // ice-blue type disappears into the mid-blue fill.
            ShipUpgradeTreeNodeUI.RegularCardInk ink;
            if (canReclaim || canSwapTitan)
            {
                view.SetButtonBackgroundColor(new Color(0.28f, 0.68f, 0.82f, 0.98f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Available;
            }
            else if (isCurrent)
            {
                view.SetButtonBackgroundColor(new Color(0.26f, 0.62f, 0.36f, 0.98f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Current;
            }
            else if (canPurchase)
            {
                view.SetButtonBackgroundColor(new Color(0.28f, 0.45f, 0.82f, 0.98f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Available;
            }
            else if (tierBlocked)
            {
                view.SetButtonBackgroundColor(new Color(0.2f, 0.22f, 0.28f, 0.92f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Blocked;
            }
            else
            {
                view.SetButtonBackgroundColor(new Color(0.2f, 0.22f, 0.28f, 0.92f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Idle;
            }

            view.SetLevelLabel(ShipUpgradeTreeNodeUI.FormatTreeLevelCaption(view.Level, true));
            TryGetChassisIdForTreeSlot(view.Level, view.BranchIndex, out string chassisId);
            view.SetShipName(GetShipDisplayNameForSlot(view.Level, view.BranchIndex, chassisId));
            view.SetFamilyName(GetFamilyDisplayNameForSlot(chassisId));
            view.SetPreview(GetMenuPreviewForChassis(chassisId));
            // Gun / laser / missile / sniper counts — family cards and Titans share this row.
            view.ApplyWeaponLoadoutFromChassis(
                chassisId,
                EcsGameBridge.ResolvePlanetFamilyBulletBankIndex(_storePlanetId));
            if (view.Level == 7)
                view.ApplyMegaShipCardStyle(
                    IsAlreadyFlyingTreeSlot(view.Level, view.BranchIndex),
                    canPurchase || canSwapTitan,
                    megaOccupied,
                    tierBlocked);
            else
                view.ApplyRegularCardInk(ink);

            if (megaOccupied)
            {
                view.SetPrice(FormatMegaOwnerPriceLabel(megaOccupiedBy));
                view.SetOwnedOccupantStyle();
            }
            else if (megaUnarmed)
                view.SetPrice("NO WEAPONS");
            else if (megaUnlockBlocked)
            {
                // Planet gem bank must be full before the buy goes through. The pill
                // shows this Titan's part total. A Titan pilot pays nothing here, so
                // theirs names what the planet still needs.
                view.SetPrice(currentLevel < 7
                    ? $"{titanGemCost}g"
                    : titanBranchLocked
                        ? "LOCKED"
                        : FormatTitanSwapNeeds(StorePlanetLevel));
            }
            else if (IsAlreadyFlyingTreeSlot(view.Level, view.BranchIndex))
            {
                // The hull you are in. Gem amounts stay on cards that still need a purchase.
                view.SetPrice("Current");
            }
            else if (titanBranchLocked)
                view.SetPrice("LOCKED");
            else if (canReclaim || canSwapTitan)
                view.SetPrice("Free");
            else if (ownedSlot && planetBlocksHull)
                view.SetPrice($"Planet Lv {view.Level}+");
            else if (hasNodePrice)
                view.SetPrice($"{nodeCost:0}g");
            else
                view.SetPrice("—");

            // --- Power bar (regular vs MEGA pool) ---
            // [TITAN-ORBIT] Regular hulls fill against every family's L1–L6 chassis.
            // MEGA hulls fill against the armed MEGA catalog only.
            view.ApplyPowerBreakdown(
                GetPowerBreakdownForTreeNode(view.Level, view.BranchIndex),
                ShipFamilyPowerBarNorm.ResolveForTreeLevel(view.Level, maxes, chassisId),
                chassisId);
            UnityEngine.Events.UnityAction click = () => OnUpgradeTreeNodeClicked(view.Level, view.BranchIndex);
            // Card body is not a buy button. Only the price chip purchases.
            view.SetClickHandler(null);
            view.SetPriceClickHandler(clickable ? click : null);
            AiUpgradeRoutePins.Bind(view, ShipLevel, BranchIndex, _storePlanetId);
            if (megaOccupied)
                view.SetOwnedOccupantStyle();
        }

        /// <summary>
        /// What a planet still needs before a Titan pilot can swap there for free. Shared by both
        /// orbit menus.
        /// </summary>
        internal static string FormatTitanSwapNeeds(int planetLevel)
        {
            return planetLevel < OwnedShipLadder.MaxRegularLevel
                ? $"Planet Lv {OwnedShipLadder.MaxRegularLevel}"
                : "Fill gem bank";
        }

        /// <summary>
        /// Debug populate: family hulls stay free to click. Unique MEGAs that already have
        /// an owner are disabled and show that player's name — same as live matches.
        /// </summary>
        void PopulateTreeNodeDebug(ShipUpgradeTreeNodeUI view, ShipPowerBarStatMaxes maxes)
        {
            int level = view.Level;
            int branch = view.BranchIndex;
            bool isCurrent = level == ShipLevel && branch == BranchIndex;
            bool hasChassis = TryGetChassisIdForTreeSlot(level, branch, out string chassisId);

            // --- Unique MEGA occupancy (debug still honors uniqueness) ---
            // [TITAN-ORBIT] Debug Free Ship Upgrade Tree skips gem / tier gates, not unique hulls.
            bool megaOccupied = false;
            int megaOccupiedBy = 0;
            if (level == 7
                && TryResolveMegaOccupancy(_storePlanetId, branch, out megaOccupiedBy, out _)
                && megaOccupiedBy != 0)
                megaOccupied = true;

            bool clickable = hasChassis && !megaOccupied;
            view.SetInteractable(clickable);
            // Debug-free paints every regular hull cyan + "Free". Cream captions
            // keep Lv / family / weapons readable on that fill.
            ShipUpgradeTreeNodeUI.RegularCardInk ink;
            if (!hasChassis || megaOccupied)
            {
                view.SetButtonBackgroundColor(new Color(0.15f, 0.16f, 0.18f, 0.92f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Blocked;
            }
            else if (isCurrent)
            {
                view.SetButtonBackgroundColor(new Color(0.26f, 0.62f, 0.36f, 0.98f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Current;
            }
            else
            {
                view.SetButtonBackgroundColor(new Color(0.28f, 0.68f, 0.82f, 0.98f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Available;
            }

            view.SetLevelLabel(ShipUpgradeTreeNodeUI.FormatTreeLevelCaption(level, true));
            view.SetShipName(GetShipDisplayNameForSlot(level, branch, chassisId));
            view.SetFamilyName(GetFamilyDisplayNameForSlot(chassisId));
            view.SetPreview(GetMenuPreviewForChassis(chassisId));
            view.ApplyWeaponLoadoutFromChassis(
                chassisId,
                EcsGameBridge.ResolvePlanetFamilyBulletBankIndex(_storePlanetId));
            if (level == 7)
                view.ApplyMegaShipCardStyle(isCurrent, clickable && !isCurrent, megaOccupied, !hasChassis);
            else
                view.ApplyRegularCardInk(ink);
            if (megaOccupied)
            {
                view.SetPrice(FormatMegaOwnerPriceLabel(megaOccupiedBy));
                view.SetOwnedOccupantStyle();
            }
            else if (IsAlreadyFlyingTreeSlot(level, branch))
                view.SetPrice("Current");
            else
                view.SetPrice(hasChassis ? "Free" : "—");

            view.ApplyPowerBreakdown(
                GetPowerBreakdownForTreeNode(level, branch),
                ShipFamilyPowerBarNorm.ResolveForTreeLevel(level, maxes, chassisId),
                chassisId);

            UnityEngine.Events.UnityAction click = () => OnUpgradeTreeNodeClicked(level, branch);
            // Card body is not a buy button. Only the price chip purchases.
            view.SetClickHandler(null);
            view.SetPriceClickHandler(clickable ? click : null);
            AiUpgradeRoutePins.Bind(view, ShipLevel, BranchIndex, _storePlanetId);
            if (megaOccupied)
                view.SetOwnedOccupantStyle();
        }

        /// <summary>
        /// Unique MEGA occupancy for one L7 tree branch. Planet slot first, then any other
        /// planet that sold the same catalog hull, then this client's live
        /// <see cref="MegaShipState"/> (covers debug purchases and brief ghost delay).
        /// </summary>
        /// <param name="storePlanetId">Docked store planet id.</param>
        /// <param name="branchIndex">L7 tree branch 0 / 1 / 2.</param>
        /// <param name="occupiedByNetworkId">Owner GhostOwner id, or 0 when free.</param>
        /// <param name="unarmed">True when the rolled hull has no weapons.</param>
        /// <returns>True when this planet has a MEGA slot for the branch.</returns>
        internal static bool TryResolveMegaOccupancy(
            int storePlanetId,
            int branchIndex,
            out int occupiedByNetworkId,
            out bool unarmed)
        {
            occupiedByNetworkId = 0;
            unarmed = false;
            if (!EcsGameBridge.TryGetPlanetMegaSlot(storePlanetId, branchIndex, out ushort megaIndex, out int occupiedBy))
            {
                // --- Join-settle / missing buffer ---
                // [TITAN-ORBIT] Map-body gathers are gated off during late-join. The owner
                // ship still has MegaShipState, so we can label their own card.
                if (TryResolveOccupancyFromLocalMega(storePlanetId, branchIndex, 0, requireCatalogMatch: false, out occupiedBy))
                {
                    occupiedByNetworkId = occupiedBy;
                    return true;
                }

                return false;
            }

            // --- Unarmed catalog row ---
            var mega = MegaShipCatalog.Load();
            if (mega != null && !mega.IsEligibleForMatch(megaIndex))
                unarmed = true;

            // --- Occupancy on this planet, then unique catalog owner elsewhere ---
            if (occupiedBy == 0)
                EcsGameBridge.TryGetMegaCatalogOccupant(megaIndex, out occupiedBy);

            // --- Local hull fallback ---
            // [HYBRID] Debug / Local Host can paint the tree before the planet buffer snapshot
            // shows OccupiedByNetworkId. MegaShipState on the owner ship is already set.
            if (occupiedBy == 0)
                TryResolveOccupancyFromLocalMega(storePlanetId, branchIndex, megaIndex, requireCatalogMatch: true, out occupiedBy);

            // --- Stale "you" after a Titan swap ---
            // [TITAN-ORBIT] The ship ghost can already name the new hull while this
            // planet card still has our id. That card is a different Titan. Do not
            // keep painting our name on it. A second planet that rolled the same
            // hull stays taken — that catalog row is still unique to us.
            if (occupiedBy != 0)
                ForgetStaleLocalTitanOwnership(storePlanetId, branchIndex, megaIndex, ref occupiedBy);

            occupiedByNetworkId = occupiedBy;
            return true;
        }

        /// <summary>
        /// Clears a local "you" label on a Titan card this client is not flying.
        /// Same-catalog cards stay owned (one hull per match). A different hull
        /// that still shows this client is the bay a swap already left.
        /// </summary>
        /// <param name="storePlanetId">Planet whose card is being painted.</param>
        /// <param name="branchIndex">L7 branch on that planet.</param>
        /// <param name="catalogIndex">Rolled hull on that card.</param>
        /// <param name="occupiedByNetworkId">Owner id about to be drawn. Set to 0 when it is a stale self.</param>
        static void ForgetStaleLocalTitanOwnership(
            int storePlanetId,
            int branchIndex,
            ushort catalogIndex,
            ref int occupiedByNetworkId)
        {
            if (!EcsGameBridge.TryGetLocalMegaShipState(out MegaShipState live) || !live.IsMega)
                return;

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (localId <= 0 || occupiedByNetworkId != localId)
                return;

            bool liveBay = live.StorePlanetId == storePlanetId && live.MegaSlotIndex == branchIndex;
            bool liveHull = live.CatalogIndex == catalogIndex;
            if (liveBay || liveHull)
                return;

            occupiedByNetworkId = 0;
        }

        /// <summary>
        /// True when this client already flies the MEGA for this store slot / catalog row.
        /// Used when planet occupancy has not replicated yet.
        /// </summary>
        static bool TryResolveOccupancyFromLocalMega(
            int storePlanetId,
            int branchIndex,
            ushort megaIndex,
            bool requireCatalogMatch,
            out int occupiedByNetworkId)
        {
            occupiedByNetworkId = 0;
            if (!EcsGameBridge.TryGetLocalMegaShipState(out MegaShipState localMega) || !localMega.IsMega)
                return false;

            bool sameHull = requireCatalogMatch && localMega.CatalogIndex == megaIndex;
            bool sameSlot = localMega.StorePlanetId == storePlanetId
                && localMega.MegaSlotIndex == branchIndex;
            if (!sameHull && !sameSlot)
                return false;

            int localId = EcsGameBridge.GetLocalNetworkId();
            if (localId <= 0)
                return false;

            occupiedByNetworkId = localId;
            return true;
        }

        /// <summary>
        /// Gems this planet's Titan in <paramref name="branchIndex"/> costs.
        /// Walks that slot's catalog hull and sums its parts. No slot yet uses the fallback field.
        /// </summary>
        /// <param name="branchIndex">L7 tree branch 0, 1, or 2.</param>
        int ResolveTitanCardGemCost(int branchIndex)
        {
            MegaShipCatalog mega = MegaShipCatalog.Load();
            if (mega == null)
                return Mathf.RoundToInt(MegaShipCatalog.DefaultPurchaseGemCost);

            if (EcsGameBridge.TryGetPlanetMegaSlot(_storePlanetId, branchIndex, out ushort catalogIndex, out _))
                return mega.GetPurchaseGemCost(catalogIndex);

            return Mathf.RoundToInt(mega.GetPurchaseGemCost());
        }

        /// <summary>
        /// Price-chip copy for a unique MEGA someone already bought.
        /// Always the owner's published name (local Main Menu name when this client owns it)
        /// so every docked player can see who holds the hull.
        /// </summary>
        /// <param name="occupiedByNetworkId">GhostOwner NetworkId written on the planet MEGA slot.</param>
        /// <returns>Short label that fits the tree node's price pill.</returns>
        internal static string FormatMegaOwnerPriceLabel(int occupiedByNetworkId)
        {
            if (occupiedByNetworkId <= 0)
                return "IN SERVICE";

            // Local owner: Main Menu name is already on this machine (roster RPC may still be in flight).
            int localId = EcsGameBridge.GetLocalNetworkId();
            string name = localId > 0 && occupiedByNetworkId == localId
                ? LocalPlayerDisplayName.Get()
                : EcsGameBridge.GetCachedPlayerDisplayName(occupiedByNetworkId);

            if (string.IsNullOrEmpty(name))
                return "IN SERVICE";

            // Price pill is narrow (~40–70px). Long Steam / custom names get an ellipsis.
            const int maxChars = 10;
            if (name.Length > maxChars)
                return name.Substring(0, maxChars - 1) + "…";
            return name;
        }

        /// <summary>
        /// Sidebar "current ship" card — always shows your hull. It does not buy.
        /// The title on the art is the ship name only. The family caption already sits above the image.
        /// </summary>
        void PopulateCurrentShipDisplayNode(ShipUpgradeTreeNodeUI view, ShipPowerBarStatMaxes maxes)
        {
            view.SetInteractable(false);
            view.SetButtonBackgroundColor(new Color(0.26f, 0.62f, 0.36f, 0.98f));
            // Sidebar hero: no "You" label — hull name sits on top of the ship art instead.
            if (view.UsesSidebarHeroLayout)
                view.SetLevelLabel(string.Empty);
            else
                view.SetLevelLabel("You");
            TryGetFlownChassisId(out string currentChassisId);
            // "Astro Eagle Hawk" → "Hawk". Family is the caption above the silhouette.
            string familyLabel = GetFamilyDisplayNameForSlot(currentChassisId);
            view.SetShipName(DisplayNameFormatting.StripLeadingFamilyLabel(
                GetShipDisplayNameForSlot(ShipLevel, BranchIndex, currentChassisId), familyLabel));
            view.SetFamilyName(familyLabel);
            // Baked thumb stays underneath. The live camera covers it while the menu is open.
            view.SetPreview(GetMenuPreviewForChassis(currentChassisId));
            if (view.UsesSidebarHeroLayout)
                view.EnableLiveShipPortrait();
            view.SetPrice("—");
            // Sidebar "You" card uses the MEGA pool when this hull is a catalog MEGA.
            view.ApplyPowerBreakdown(
                GetCurrentShipPowerBreakdown(),
                ShipFamilyPowerBarNorm.ResolveForTreeLevel(ShipLevel, maxes, currentChassisId),
                currentChassisId);
        }

        /// <summary>
        /// Handles a paid next-step buy, a free swap onto a card this player already
        /// owns, a same-slot Titan swap, or a debug-free hull select. Sends
        /// <see cref="MoonOrbitRpcClient.PurchaseShipUpgrade"/>. Owned cards need a planet
        /// at that hull's level. Any other level still requires the debug toggle.
        /// </summary>
        public void OnUpgradeTreeNodeClicked(int nodeLevel, int targetBranchIndex)
        {
            // --- Debug free select (any tier / branch) ---
            if (IsDebugFreeShipUpgradeTree())
            {
                // Same level+branch on another family's tree is a different chassis.
                if (IsAlreadyFlyingTreeSlot(nodeLevel, targetBranchIndex))
                    return;

                MoonOrbitRpcClient.PurchaseShipUpgrade(_storePlanetId, nodeLevel, targetBranchIndex);
                MoonOrbitRpcClient.RequestContributedGems(_homePlanetId);
                return;
            }

            if (IsAlreadyFlyingTreeSlot(nodeLevel, targetBranchIndex))
                return;

            // Bought cards are free where the planet is big enough to build them.
            // A never-owned card is still only the next step up the tree.
            bool ownedCard = nodeLevel <= OwnedShipLadder.MaxRegularLevel
                && OwnedShipLadder.Contains(OwnedLadderMask, nodeLevel, targetBranchIndex);
            bool titanSlotSwap = nodeLevel == 7
                && ShipLevel >= 7
                && targetBranchIndex == BranchIndex;
            if (nodeLevel < 7
                && !OwnedShipLadder.PlanetOffersHullLevel(nodeLevel, StorePlanetLevel))
                return;
            if (nodeLevel != ShipLevel + 1 && !ownedCard && !titanSlotSwap)
                return;

            MoonOrbitRpcClient.PurchaseShipUpgrade(_storePlanetId, nodeLevel, targetBranchIndex);
            if (!ownedCard && !titanSlotSwap)
                MoonOrbitRpcClient.RequestContributedGems(_homePlanetId);
        }

        /// <summary>
        /// Your Ship was clicked. Does not buy or swap. Purchases stay on the
        /// price chip of the upgrade-tree card, including the same ladder slot.
        /// </summary>
        public void OnCurrentShipDisplayNodeClicked()
        {
            // Intentionally empty. This used to purchase ShipLevel + BranchIndex,
            // which is the other family's matching card when docked away from home.
        }

        /// <summary>
        /// True when this store slot is the hull the local ship is already flying.
        /// Level + branch match is not enough after a MEGA — every family's L7 branch
        /// shares that index, and same-tier family swaps share L1–L6 slot numbers.
        /// </summary>
        bool IsAlreadyFlyingTreeSlot(int nodeLevel, int targetBranchIndex)
        {
            if (!TryGetChassisIdForTreeSlot(nodeLevel, targetBranchIndex, out string slotChassis)
                || !TryGetFlownChassisId(out string flownChassis))
                return nodeLevel == ShipLevel && targetBranchIndex == BranchIndex;

            return string.Equals(slotChassis, flownChassis, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Chassis the local player is flying — MEGA catalog id, or the ship's own
        /// family ladder slot (not the docked store planet's tree).
        /// </summary>
        bool TryGetFlownChassisId(out string chassisId)
        {
            chassisId = null;
            if (EcsGameBridge.TryGetLocalMegaShipState(out MegaShipState mega) && mega.IsMega)
            {
                chassisId = MegaShipCatalog.FormatChassisId(mega.CatalogIndex);
                return true;
            }

            if (!EcsGameBridge.TryGetLocalShipState(out var ship) || ship.Team == TeamId.None)
                return false;

            return ShipStatApplyLogic.TryResolveChassisId(
                ship.Team,
                ship.ShipLevel,
                ship.BranchIndex,
                out chassisId,
                allowFallback: false,
                shipFamilyConfigIndex: ship.ShipFamilyConfigIndex);
        }

        /// <summary>
        /// Your Ship bar: the hull you are flying, plus ability purchases and equipped
        /// ship parts. Upgrade-tree cards stay on the purchase-time hull
        /// (<see cref="GetPowerBreakdownForTreeNode"/>). A Titan keeps its frozen
        /// catalog hull and only adds gear — ability purchases do not step a Titan.
        /// </summary>
        public ShipFamilyPowerScoreBreakdown GetCurrentShipPowerBreakdown()
        {
            if (!TryGetFlownChassisId(out string chassisId))
                return default;

            // Same ten slots as the tree. Fills grow when this player has bought abilities or gear.
            return CurrentShipPowerScore.ForCurrentShip(chassisId, ShipLevel);
        }

        /// <summary>Tree node bar: Extra Level at the node's ship <paramref name="level"/> with zero ability purchases.</summary>
        public ShipFamilyPowerScoreBreakdown GetPowerBreakdownForTreeNode(int level, int branchIndex)
        {
            if (!TryGetChassisIdForTreeSlot(level, branchIndex, out string chassisId))
                return default;
            if (MegaShipCatalog.IsMegaChassisId(chassisId)
                && MegaShipCatalog.TryParseCatalogIndex(chassisId, out ushort megaIndex))
            {
                var mega = MegaShipCatalog.Load();
                return mega != null ? mega.GetPowerBreakdown(megaIndex) : default;
            }

            var config = ShipStatApplyLogic.Config;
            return config != null
                ? config.GetPowerScoreBreakdownForChassisIdAtShipLevel(chassisId, level)
                : default;
        }

        /// <summary>
        /// Family whose hull ladder fills this tree — the docked store planet, not the
        /// player's current chassis. Same mapping as <see cref="TryGetChassisIdForTreeSlot"/>.
        /// </summary>
        ShipFamilyDefinition ResolveUpgradeTreeFamily()
        {
            // --- Resolve store-planet family ---
            if (CardShopSystem.Instance != null && _storePlanetId > 0)
                return CardShopSystem.Instance.GetShipFamilyForStorePlanet(_storePlanetId);

            var config = ShipStatApplyLogic.Config;
            if (config == null || _storePlanetId <= 0)
                return null;

            bool isHome = false;
            int familyIndex = -1;
            if (EcsGameBridge.TryGetPlanetStateByPlanetId(_storePlanetId, out var planet))
            {
                isHome = planet.IsHomePlanet;
                familyIndex = planet.IsHomePlanet
                    ? PlanetShipFamilyAssignment.HomeFamilyConfigIndex
                    : planet.ShipFamilyConfigIndex;
            }

            return config.GetFamilyForPlanet(_storePlanetId, isHome, familyIndex)?.shipFamilyDefinition;
        }

        /// <summary>
        /// Regular-family (L1–L6) per-stat ceilings for equal-slot power bars.
        /// MEGA nodes pick the catalog pool in <see cref="ShipFamilyPowerBarNorm.ResolveForTreeLevel"/>.
        /// </summary>
        static ShipPowerBarStatMaxes ResolvePowerBarStatMaxes()
        {
            var config = ShipStatApplyLogic.Config;
            return config != null
                ? config.GetGlobalPowerBarStatMaxes()
                : ShipFamilyPowerBarNorm.GetGlobalMaxPerStat();
        }

        /// <summary>
        /// Resolves the PlanetShipFamilyConfig ladder chassis for this store slot.
        /// Same mapping the server uses in <see cref="ShipStatApplyLogic.TryResolveChassisId"/>.
        /// </summary>
        bool TryGetChassisIdForTreeSlot(int level, int branchIndex, out string chassisId)
        {
            chassisId = null;
            if (level == 7)
            {
                if (EcsGameBridge.TryGetPlanetMegaSlot(_storePlanetId, branchIndex, out ushort catalogIndex, out _))
                {
                    var mega = MegaShipCatalog.Load();
                    if (mega != null && !mega.IsEligibleForMatch(catalogIndex))
                        return false;
                    chassisId = MegaShipCatalog.FormatChassisId(catalogIndex);
                    return true;
                }

                return false;
            }

            if (!EcsGameBridge.TryGetLocalShipState(out var ship) || ship.Team == TeamId.None)
            {
                // Menu can open briefly before team is known — still resolve home family ladder.
                return ShipStatApplyLogic.TryResolveChassisId(
                    TeamId.TeamA,
                    level,
                    branchIndex,
                    out chassisId,
                    allowFallback: false,
                    shipFamilyConfigIndex: PlanetShipFamilyAssignment.HomeFamilyConfigIndex);
            }

            // Prefer the docked store planet's family so the tree matches Cosmic Shark / etc.
            int familyIndex = ship.ShipFamilyConfigIndex;
            int storePlanetId = OrbitStationEcsContext.StorePlanetId;
            if (storePlanetId > 0 &&
                EcsGameBridge.TryGetPlanetStateByPlanetId(storePlanetId, out var planet))
            {
                if (planet.IsHomePlanet)
                    familyIndex = PlanetShipFamilyAssignment.HomeFamilyConfigIndex;
                else if (planet.ShipFamilyConfigIndex > 0)
                    familyIndex = planet.ShipFamilyConfigIndex;
            }

            return ShipStatApplyLogic.TryResolveChassisId(
                ship.Team,
                level,
                branchIndex,
                out chassisId,
                allowFallback: false,
                shipFamilyConfigIndex: familyIndex);
        }

        /// <summary>
        /// Family line under the hull name. Regular slots use the docked planet's family;
        /// MEGA slots use the catalog visual line (CraizanStar → Craizan Star).
        /// </summary>
        string GetFamilyDisplayNameForSlot(string chassisId)
        {
            return FamilyStatHudCopy.FormatFamilyDisplayNameForChassis(
                chassisId, ResolveUpgradeTreeFamily());
        }

        /// <summary>
        /// Hull title for one moon-dock tree card. Regular L1–L6 names come from the
        /// family upgrade tree (Hawk, Sparrow, …), not the legacy UpgradeTree.asset
        /// labels (2.1). A leading family prefix is dropped because the family line
        /// under the title already shows it ("Astro Eagle Hawk" → "Hawk"). MEGA
        /// cards keep the catalog name. The bullet-type row is painted separately.
        /// </summary>
        string GetShipDisplayNameForSlot(int level, int branchIndex, string chassisId)
        {
            // MEGA / Titan row uses the catalog display name, not the family ladder.
            if (MegaShipCatalog.IsMegaChassisId(chassisId)
                && MegaShipCatalog.TryParseCatalogIndex(chassisId, out ushort megaIndex))
            {
                var mega = MegaShipCatalog.Load();
                if (mega != null)
                    return mega.GetDisplayName(megaIndex);
            }

            // --- Regular hull: catalog name, then legacy node, then a slot fallback ---
            string raw = null;
            var config = ShipStatApplyLogic.Config;
            if (config != null && !string.IsNullOrEmpty(chassisId))
            {
                string treeName = config.GetUpgradeTreeShipNameForChassisId(chassisId);
                if (!string.IsNullOrEmpty(treeName))
                    raw = treeName.Trim();
            }

            if (string.IsNullOrEmpty(raw) && upgradeTree != null)
            {
                var node = upgradeTree.GetNodeForBranch(level, branchIndex);
                if (node != null && !string.IsNullOrEmpty(node.shipName))
                    raw = node.shipName.Trim();
            }

            if (string.IsNullOrEmpty(raw))
            {
                raw = string.IsNullOrEmpty(chassisId)
                    ? $"Ship {level}.{branchIndex + 1}"
                    : chassisId;
            }

            if (level >= 7)
                return raw;

            // Same family string the card prints under the title. Prefix-only match.
            return DisplayNameFormatting.StripLeadingFamilyLabel(
                raw, GetFamilyDisplayNameForSlot(chassisId));
        }

        /// <summary>Menu thumbnail for the chassis, or null when the slot has no family/MEGA entry.</summary>
        Sprite GetMenuPreviewForChassis(string chassisId)
        {
            if (string.IsNullOrEmpty(chassisId))
                return null;

            TeamManager.Team team = TeamManager.Team.None;
            if (EcsGameBridge.TryGetLocalShipState(out var ship))
                team = (TeamManager.Team)(int)ship.Team;

            if (MegaShipCatalog.IsMegaChassisId(chassisId)
                && MegaShipCatalog.TryParseCatalogIndex(chassisId, out ushort megaIndex))
            {
                MegaShipCatalog mega = MegaShipCatalog.Load();
                if (mega != null)
                    return mega.GetMenuPreviewSprite(megaIndex, team);
            }

            var config = ShipStatApplyLogic.Config;
            if (config == null)
                return null;

            return config.GetMenuPreviewSpriteForChassisId(chassisId, team);
        }

        #endregion

        static TextMeshProUGUI CreateLabel(Transform parent, string text, float fontSize, TextAlignmentOptions align)
        {
            var go = new GameObject("Label");
            go.transform.SetParent(parent, false);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.fontSize = fontSize;
            tmp.alignment = align;
            tmp.color = Color.white;
            tmp.raycastTarget = false;
            return tmp;
        }

        static Button CreateButton(Transform parent, string label, Vector2 anchorCenter)
        {
            var go = new GameObject("Button");
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            if (anchorCenter != Vector2.zero)
            {
                rt.anchorMin = rt.anchorMax = anchorCenter;
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(160f, 32f);
            }
            else
            {
                rt.anchorMin = new Vector2(0f, 1f);
                rt.anchorMax = new Vector2(1f, 1f);
                rt.pivot = new Vector2(0.5f, 1f);
                rt.sizeDelta = new Vector2(0f, 36f);
            }

            var img = go.AddComponent<Image>();
            img.color = new Color(0.22f, 0.42f, 0.78f, 0.95f);
            var btn = go.AddComponent<Button>();

            var textGo = new GameObject("Text");
            textGo.transform.SetParent(go.transform, false);
            var textRt = textGo.AddComponent<RectTransform>();
            textRt.anchorMin = Vector2.zero;
            textRt.anchorMax = Vector2.one;
            textRt.offsetMin = textRt.offsetMax = Vector2.zero;
            var tmp = textGo.AddComponent<TextMeshProUGUI>();
            tmp.text = label;
            tmp.fontSize = 14f;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = Color.white;
            return btn;
        }
    }

    static class MoonOrbitStationTreeKeys
    {
        public const string MoonDockStructureKey = "moon-dock-horizontal";
    }
}
