using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Entities;
using TitanOrbit.Game;
using TitanOrbit.Systems;
using UnityEngine;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Partial <see cref="OrbitStationUI"/> — implements <see cref="IOrbitStationHost"/> and wires
    /// ECS-backed planet/ship views for the orbit dock sidebar. [HYBRID] bridges legacy Planet/Starship
    /// MonoBehaviour views with NetCode ghost state via <see cref="OrbitStationEcsContext"/>.
    /// </summary>
    public partial class OrbitStationUI
    {
        // --- Singleton and ECS store context ---
        public static OrbitStationUI Instance { get; private set; }

        int _ecsStorePlanetId;
        int _ecsHomePlanetId;

        Planet _ecsStorePlanetView;
        HomePlanet _ecsHomePlanetView;
        Starship _ecsShipView;

        UpgradeTree IOrbitStationHost.UpgradeTree =>
            UpgradeSystem.Instance != null ? UpgradeSystem.Instance.UpgradeTree : null;

        float IOrbitStationHost.ContributedGems => contributedGems;

        int IOrbitStationHost.StorePlanetId => _ecsStorePlanetId;

        int IOrbitStationHost.StorePlanetLevel =>
            _ecsStorePlanetView != null ? Mathf.Max(1, _ecsStorePlanetView.PlanetLevel) : 1;

        int IOrbitStationHost.HomePlanetLevel =>
            _ecsHomePlanetView != null ? Mathf.Max(1, _ecsHomePlanetView.HomePlanetLevel) : 1;

        int IOrbitStationHost.ShipLevel =>
            currentShip != null ? currentShip.ShipLevel : 1;

        int IOrbitStationHost.BranchIndex =>
            currentShip != null ? currentShip.BranchIndex : 0;

        bool IOrbitStationHost.IsTreeDataAvailable() => IsTreeDataAvailable();

        float IOrbitStationHost.GetShipTreeLayoutBasisWidthPublic() => GetShipTreeLayoutBasisWidthPublic();

        bool IOrbitStationHost.TryGetPlayerUpgradePathEdges(out HashSet<(int fL, int fB, int tL, int tB)> edges) =>
            TryGetPlayerUpgradePathEdges(out edges);

        void IOrbitStationHost.RefreshShipUpgradeTreeNodeStates(IReadOnlyList<ShipUpgradeTreeNodeUI> nodes, ShipPowerBarStatMaxes maxes) =>
            RefreshShipUpgradeTreeNodeStates(nodes, maxes);

        void IOrbitStationHost.PopulateTreeNode(ShipUpgradeTreeNodeUI view, ShipPowerBarStatMaxes maxes) =>
            PopulateTreeNode(view, maxes);

        void IOrbitStationHost.OnUpgradeTreeNodeClicked(int nodeLevel, int targetBranchIndex) =>
            OnUpgradeTreeNodeClicked(nodeLevel, targetBranchIndex);

        void IOrbitStationHost.OnCurrentShipDisplayNodeClicked() =>
            OnCurrentShipDisplayNodeClicked();

        ShipFamilyPowerScoreBreakdown IOrbitStationHost.GetCurrentShipPowerBreakdown() =>
            GetCurrentShipPowerBreakdown();

        ShipFamilyPowerScoreBreakdown IOrbitStationHost.GetPowerBreakdownForTreeNode(int level, int branchIndex) =>
            GetPowerBreakdownForTreeNode(level, branchIndex);

        public void ShowFromEcs(int storePlanetId, int homePlanetId)
        {
            // --- Bind adapters, then reveal ---
            BindEcsViews(storePlanetId, homePlanetId);
            MoonOrbitClientState.SetOrbitMenuVisible(true);
            Show(_ecsShipView, _ecsStorePlanetView);
        }

        /// <summary>
        /// Mirrors the docked moon + home planet + local ship into the legacy
        /// <see cref="Planet"/> / <see cref="Starship"/> adapters the Orbit Menu still
        /// reads. Does not show the overlay — hidden warmup calls this so the ship
        /// tree can resolve a family ladder before <see cref="ShowFromEcs"/>.
        /// </summary>
        /// <param name="storePlanetId">Planet id of the gem moon the ship is docking on.</param>
        /// <param name="homePlanetId">Team home planet id for Bank / contributed-gem RPCs.</param>
        void BindEcsViews(int storePlanetId, int homePlanetId)
        {
            // --- Cache planet ids and sync legacy views from ECS ---
            _ecsStorePlanetId = storePlanetId;
            _ecsHomePlanetId = homePlanetId;

            _ecsShipView = Starship.GetOrCreate();
            _ecsShipView.SyncFromEcs(storePlanetId);

            _ecsStorePlanetView = GetOrCreatePlanetView<Planet>("OrbitStationStorePlanetView");
            SyncPlanetView(_ecsStorePlanetView, storePlanetId, isHome: false);

            if (homePlanetId > 0)
            {
                _ecsHomePlanetView = GetOrCreatePlanetView<HomePlanet>("OrbitStationHomePlanetView");
                SyncPlanetView(_ecsHomePlanetView, homePlanetId, isHome: true);
            }
            else
            {
                _ecsHomePlanetView = null;
            }

            OrbitStationEcsContext.Set(
                storePlanetId,
                homePlanetId,
                _ecsShipView.ShipLevel,
                _ecsShipView.BranchIndex);

            Instance = this;
            // [TITAN-ORBIT] Pass store + home explicitly so Show does not rediscover a wrong HomePlanet
            // via AllHomePlanets and treat the docked captured moon as AstroEagle.
            currentHomePlanet = _ecsHomePlanetView;
            currentShip = _ecsShipView;
            currentPlanet = _ecsStorePlanetView;
            _lastHomePlanetLookupTime = Time.time;
        }

        static T GetOrCreatePlanetView<T>(string objectName) where T : Planet
        {
            // --- Reuse existing named view or create DontDestroyOnLoad shell ---
            // [TITAN-ORBIT] Do NOT use FindFirstObjectByType<Planet>() — HomePlanet subclasses
            // Planet, so the store-planet view would steal the home adapter and the Orbit Menu
            // would always resolve AstroEagle for captured neutrals.
            var named = GameObject.Find(objectName);
            if (named != null)
            {
                var existing = named.GetComponent<T>();
                if (existing != null)
                    return existing;
            }

            var go = new GameObject(objectName);
            Object.DontDestroyOnLoad(go);
            return go.AddComponent<T>();
        }

        static void SyncPlanetView(Planet view, int planetId, bool isHome)
        {
            // --- Mirror planet ghost state into legacy Planet view ---
            if (view == null || planetId <= 0)
                return;

            view.PlanetId = planetId;
            if (EcsGameBridge.TryGetPlanetStateByPlanetId(planetId, out var state))
            {
                view.PlanetLevel = Mathf.Max(1, state.PlanetLevel);
                view.TeamOwnership = TeamManager.FromTeamId(state.Ownership);
            }

            if (isHome && view is HomePlanet home)
                home.AssignedTeam = view.TeamOwnership;
        }

        /// <summary>
        /// Copies the live ghost <see cref="PlanetState.PlanetLevel"/> onto the dock adapters
        /// the upgrade tree reads. <see cref="BindEcsViews"/> does this once when the menu
        /// opens. Deposits raise the planet while the menu stays up: the gem header already
        /// reads the ghost, but the tree kept the opening level and left the new tier gray
        /// ("Planet Lv 6+"). A purchased hull's two next options stay blocked until this runs.
        /// The lookup is <see cref="EcsGameBridge"/>'s per-frame planet cache, not a new query.
        /// </summary>
        /// <returns>True when the store or home adapter level actually changed.</returns>
        bool SyncDockedPlanetLevelsFromEcs()
        {
            // --- Store moon, then home (they are different adapters even on the same world) ---
            bool changed = false;
            changed |= SyncPlanetViewLevel(_ecsStorePlanetView, _ecsStorePlanetId);
            if (currentPlanet != null && !ReferenceEquals(currentPlanet, _ecsStorePlanetView))
            {
                int storeId = currentPlanet.PlanetId > 0 ? currentPlanet.PlanetId : _ecsStorePlanetId;
                changed |= SyncPlanetViewLevel(currentPlanet, storeId);
            }

            int homeId = _ecsHomePlanetId;
            if (homeId <= 0 && currentHomePlanet != null)
                homeId = currentHomePlanet.PlanetId;
            changed |= SyncPlanetViewLevel(_ecsHomePlanetView, homeId);
            if (currentHomePlanet != null && !ReferenceEquals(currentHomePlanet, _ecsHomePlanetView))
            {
                int id = currentHomePlanet.PlanetId > 0 ? currentHomePlanet.PlanetId : homeId;
                changed |= SyncPlanetViewLevel(currentHomePlanet, id);
            }

            return changed;
        }

        /// <summary>
        /// Writes one planet's ghost level onto a legacy adapter.
        /// A missing ghost leaves the adapter alone so a join-settle gap cannot
        /// snap the tree back to level 1.
        /// </summary>
        /// <param name="view">Store or home adapter the orbit menu already holds.</param>
        /// <param name="planetId">Stable <c>PlanetState.PlanetId</c>. Zero skips the write.</param>
        /// <returns>True when <paramref name="view"/>'s level number changed.</returns>
        static bool SyncPlanetViewLevel(Planet view, int planetId)
        {
            if (view == null || planetId <= 0)
                return false;
            if (!EcsGameBridge.TryGetPlanetStateByPlanetId(planetId, out var state))
                return false;

            // [NETCODE] PlanetLevel is a ghost field. The server increments it in
            // PlanetEconomyMath.TryLevelUp; clients see the new value on this read.
            int level = Mathf.Max(1, state.PlanetLevel);
            if (view.PlanetLevel == level)
                return false;

            view.PlanetLevel = level;
            return true;
        }

        /// <summary>
        /// Success lines from the store ("Ship upgraded.", "Purchased.") are not
        /// errors. Anything else is the reason a green chip did not buy.
        /// </summary>
        static bool IsBenignStoreMessage(string message)
        {
            if (string.IsNullOrEmpty(message))
                return true;
            if (message.IndexOf("upgraded", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (message.IndexOf("purchased", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (message.IndexOf("swapped", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (message.IndexOf("unlocked", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (message.IndexOf("selected", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return false;
        }

        partial void OnOrbitStationEcsUpdate()
        {
            // --- Consume RPC scratch state and refresh ship view ---
            if (MoonOrbitClientState.TryConsumeContributedGems(out float gems))
                OnContributedGemsReceived(gems);

            // Hull and planet level before any store refresh. The purchase result and
            // the level-up both land on the ghost first. Painting first used the hull
            // and planet level from when the menu opened, so the two next cards stayed gray.
            if (_ecsShipView != null && _ecsStorePlanetId > 0)
            {
                // [TITAN-ORBIT] Sync ship view every frame for dock state, but only rebuild
                // equipment/card lists when store RPCs fire (RefreshAll) or every ~0.35s —
                // SyncLoadoutBuffers used to scan ServerWorld buffers every Update and felt laggy.
                int prevLevel = _ecsShipView.ShipLevel;
                int prevBranch = _ecsShipView.BranchIndex;
                uint prevMask = _ecsShipView.OwnedLadderMask;
                _ecsShipView.SyncFromEcs(_ecsStorePlanetId);
                // A purchase writes the server hull before the client ghost moves.
                // Repaint that frame so the green chip is not still the hull just bought.
                bool hullChanged = prevLevel != _ecsShipView.ShipLevel
                    || prevBranch != _ecsShipView.BranchIndex
                    || prevMask != _ecsShipView.OwnedLadderMask;
                if (hullChanged
                    && _moonDockLayoutActive
                    && _moonDockCenterView != MoonDockCenterView.None)
                {
                    SyncDockedPlanetLevelsFromEcs();
                    if (_moonDockCenterView == MoonDockCenterView.Gear)
                        RefreshMoonDockStore();
                    else if (_moonDockCenterView == MoonDockCenterView.Ships)
                        RefreshShipTreeVisualStateOnly();
                }
            }

            if (MoonOrbitClientState.TryConsumeStoreMessage(out string message))
            {
                Debug.LogWarning($"[OrbitStationStore] {message}");
                if (orbitDockSidebar != null)
                    orbitDockSidebar.ShowStoreNotice(IsBenignStoreMessage(message) ? null : message);
                // [TITAN-ORBIT] Purchase / remove results — rebuild slots immediately (don't wait for poll).
                _ecsShipView?.InvalidateLoadoutCache();
                // Refresh Bank after spend (Local Host already updated ledger; dedicated needs a pull).
                if (OrbitStationEcsContext.HomePlanetId > 0)
                    MoonOrbitRpcClient.RequestContributedGems(OrbitStationEcsContext.HomePlanetId);
                SyncDockedPlanetLevelsFromEcs();
                RefreshAll();
            }

            // [TITAN-ORBIT] Spin offer / take-card events — rebuild offer tiles + card slots.
            if (MoonOrbitClientState.TryConsumeSpinOfferReceived())
            {
                TitanOrbit.Systems.CardShopSystem.RaiseClientSpinOfferReceived();
                RefreshStoreLabels();
                RefreshSlots();
            }

            if (MoonOrbitClientState.TryConsumeSpinOfferConsumed())
            {
                TitanOrbit.Systems.CardShopSystem.RaiseClientSpinOfferConsumed();
                _ecsShipView?.InvalidateLoadoutCache();
                RefreshStoreLabels();
                RefreshSlots();
            }
        }

        /// <summary>
        /// Metronome beat — snap Ship cargo ↓ and Bank ↑ together from optimistic state already
        /// bumped in <see cref="MoonOrbitClientState.NotifyLocalDepositBeat"/> (same stack as SFX).
        /// Hooked from the main <see cref="OrbitStationUI"/> OnEnable/OnDisable.
        /// </summary>
        void OnLocalDepositBeatForBank(float chunkAmount)
        {
            if (chunkAmount <= 0.001f)
                return;

            // NotifyLocalDepositBeat already added chunkAmount to OptimisticDepositBankGems.
            if (MoonOrbitClientState.TryGetOptimisticDepositBank(out float optBank))
                contributedGems = optBank;
            else
            {
                // Fallback if optimistic Bank was cleared mid-event (deposit toggle race).
                contributedGems += chunkAmount;
                MoonOrbitClientState.RememberContributedGems(contributedGems);
                MoonOrbitClientState.EnsureOptimisticDepositBankSeed(contributedGems);
            }

            // Beat-only deposit row refresh — avoid full RefreshSidebar (store rebuild / auto-deposit
            // re-apply) which could race the numbers off the audible tick.
            RefreshDepositFlowFromMetronome();
        }

        /// <summary>
        /// Writes Ship + Bank sidebar numbers from optimistic metronome state in one paint.
        /// Planet progress comes from the ghost. When that ghost level changes, the upgrade
        /// tree is repainted once so the next hulls unlock on the same beat as the header.
        /// </summary>
        void RefreshDepositFlowFromMetronome()
        {
            if (!_moonDockLayoutActive || orbitDockSidebar == null)
                return;

            float shipGems = 0f;
            bool haveGhost = EcsGameBridge.TryGetLocalShipState(out var shipState);
            float ghostGems = haveGhost ? shipState.CurrentGems : 0f;

            if (MoonOrbitClientState.TryGetOptimisticDepositCargo(out float optCargo) &&
                !(optCargo <= 0.001f && ghostGems > 0.001f))
                shipGems = optCargo;
            else if (haveGhost)
                shipGems = ghostGems;

            float bankGems = contributedGems;
            if (MoonOrbitClientState.TryGetOptimisticDepositBank(out float optBank))
            {
                bankGems = optBank;
                contributedGems = optBank;
            }

            float planetGems = 0f;
            int planetLevel = 1;
            int storePlanetId = OrbitStationEcsContext.StorePlanetId;
            if (storePlanetId <= 0 && currentPlanet != null)
                storePlanetId = currentPlanet.PlanetId;
            if (storePlanetId > 0 &&
                EcsGameBridge.TryGetPlanetStateByPlanetId(storePlanetId, out var planetState))
            {
                planetGems = planetState.CurrentGems;
                planetLevel = Mathf.Max(1, planetState.PlanetLevel);
            }

            // The header reads the ghost directly. The tree reads the adapter, which
            // stayed at the level from menu open. Push the ghost level across on the
            // same beat that fills the bar. The tree signature includes each next
            // hull's gem gate, so this no-ops on ordinary ticks and repaints only
            // when a buy button should turn on or a planet level unlocks the column.
            SyncDockedPlanetLevelsFromEcs();
            RefreshShipTreeVisualStateOnly();

            orbitDockSidebar.RefreshDepositStatus(shipGems, bankGems, planetGems, planetLevel);
            orbitDockSidebar.RefreshOrbitPlanetName(storePlanetId);
        }

        partial void OnOrbitStationEcsHide()
        {
            // --- Clear orbit menu visibility and ECS context ---
            MoonOrbitClientState.SetOrbitMenuVisible(false);
            // Keep deposit intent while still moon-docked; MoonOrbitStationController clears on undock.
            OrbitStationEcsContext.Clear();
            _ecsStorePlanetId = 0;
            _ecsHomePlanetId = 0;
        }

        void OnOrbitStationEcsAwake()
        {
            if (Instance != null && Instance != this)
                return;
            Instance = this;
        }

        void OnOrbitStationEcsDestroy()
        {
            if (Instance == this)
                Instance = null;
        }
    }
}
