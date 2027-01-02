using System;
using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Entities;
using TitanOrbit.Game;
using TitanOrbit.Systems;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Partial <see cref="OrbitStationUI"/> — ship upgrade tree instantiation, layout, node population,
    /// purchase/swap clicks, and hint text. Kept in a separate file so the main station UI stays readable.
    /// </summary>
    public partial class OrbitStationUI
    {
        /// <summary>Instantiates tree prefab under ships tab and wires layout element + host binding.</summary>
        private void EnsureShipUpgradeTreeInstance(Transform parent)
        {
            if (shipUpgradeTree != null)
                return;

            if (shipUpgradeTreePrefab == null)
                shipUpgradeTreePrefab = Resources.Load<ShipUpgradeTreeUI>("ShipUpgradeTree");

            if (shipUpgradeTreePrefab == null)
            {
                Debug.LogError("OrbitStationUI: Assign Ship Upgrade Tree Prefab or run Titan Orbit / UI / Create Ship Upgrade Tree Prefab.");
                return;
            }

            shipUpgradeTree = Instantiate(shipUpgradeTreePrefab, parent);
            shipUpgradeTree.BindStation(this);
            shipUpgradeTree.Clear();
            shipTreeHintText = shipUpgradeTree.Hint;
            shipTreeCenterRow = shipUpgradeTree.CenterRow;
            shipTreeCanvas = shipUpgradeTree.NodesCanvas;

            var treeLe = shipUpgradeTree.GetComponent<LayoutElement>();
            if (treeLe == null)
                treeLe = shipUpgradeTree.gameObject.AddComponent<LayoutElement>();
            treeLe.flexibleWidth = 1f;
            treeLe.flexibleHeight = 1f;
            treeLe.minHeight = 280f;

            ApplyShipUpgradeTreeContainerLayout();
        }

        private void ApplyShipUpgradeTreeContainerLayout()
        {
            if (shipUpgradeTree == null)
                return;

            bool fillContainer = _moonDockLayoutActive && _moonDockShipTreeHorizontal;

            var treeRt = (RectTransform)shipUpgradeTree.transform;
            var treeLe = shipUpgradeTree.GetComponent<LayoutElement>();

            if (fillContainer)
            {
                treeRt.anchorMin = Vector2.zero;
                treeRt.anchorMax = Vector2.one;
                treeRt.pivot = new Vector2(0.5f, 0.5f);
                treeRt.offsetMin = new Vector2(4f, 4f);
                treeRt.offsetMax = new Vector2(-4f, -4f);
                treeRt.anchoredPosition = Vector2.zero;
                treeRt.sizeDelta = Vector2.zero;
                if (treeLe != null)
                {
                    treeLe.flexibleWidth = 1f;
                    treeLe.flexibleHeight = 1f;
                    treeLe.minWidth = 160f;
                    treeLe.minHeight = 280f;
                }

                if (shipsTabContent != null)
                {
                    var shipsRt = shipsTabContent.GetComponent<RectTransform>();
                    shipsRt.anchorMin = Vector2.zero;
                    shipsRt.anchorMax = Vector2.one;
                    shipsRt.pivot = new Vector2(0.5f, 0.5f);
                    shipsRt.offsetMin = Vector2.zero;
                    shipsRt.offsetMax = Vector2.zero;
                    shipsRt.sizeDelta = Vector2.zero;
                    var shipsTabLe = shipsTabContent.GetComponent<LayoutElement>();
                    if (shipsTabLe != null)
                    {
                        shipsTabLe.flexibleWidth = 1f;
                        shipsTabLe.flexibleHeight = 1f;
                        shipsTabLe.minHeight = 280f;
                    }
                }
            }
            else
            {
                treeRt.anchorMin = new Vector2(0f, 1f);
                treeRt.anchorMax = new Vector2(1f, 1f);
                treeRt.pivot = new Vector2(0.5f, 1f);
                treeRt.anchoredPosition = new Vector2(0f, -72f);
                treeRt.sizeDelta = new Vector2(-24f, 520f);
                if (treeLe != null)
                {
                    treeLe.flexibleWidth = 1f;
                    treeLe.flexibleHeight = 0f;
                    treeLe.minHeight = 420f;
                    treeLe.preferredHeight = 520f;
                }
            }

            var treeVlg = treeRt.GetComponent<VerticalLayoutGroup>();
            if (treeVlg != null)
            {
                treeVlg.childControlHeight = true;
                treeVlg.childForceExpandHeight = fillContainer;
            }
        }

        /// <summary>
        /// Last <see cref="ComputeTreeVisualSignature"/> applied to the visible cards.
        /// The 0.35s store poll and the Bank RPC both call
        /// <see cref="RefreshShipTreeVisualStateOnly"/>. Repainting all 24 cards
        /// (chassis lookup plus a power breakdown each) was about 25ms, and gem
        /// deposits changed the totals often enough that the hitch never stopped.
        /// </summary>
        int _treeVisualSignature;

        /// <summary>False until a paint has stored <see cref="_treeVisualSignature"/>.</summary>
        bool _hasTreeVisualSignature;

        /// <summary>
        /// Repaints colors, prices, power bars, and screenshots on the existing tree
        /// nodes. Does not Instantiate. Landing-delay prepare already did this for the
        /// docked moon — Show skips this when <see cref="IsLandedMoonTreePreparedForCurrentPlanet"/>
        /// is true so the first visible frame is not a 24-card hitch.
        /// A later poll skips again while the hull, moon, planet level, loadout, and
        /// which next-tier hulls the Bank can afford are unchanged. Bank and cargo
        /// labels still update. Planet level is copied from the ghost first — the
        /// adapter otherwise keeps the level from when the menu opened, and a 5→6
        /// level-up leaves the two next hulls gray.
        /// </summary>
        internal void RefreshShipTreeVisualStateOnly()
        {
            // --- Paint existing cards ---
            if (shipUpgradeTree == null)
                return;

            // [NETCODE] Ghost PlanetLevel → adapter, before the signature hash.
            // Without this, a level-up changes the header and not the cards.
            SyncDockedPlanetLevelsFromEcs();

            if (!IsTreeDataAvailable())
            {
                shipUpgradeTree.HideHint();
                _hasTreeVisualSignature = false;
                return;
            }

            int signature = ComputeTreeVisualSignature();
            if (_hasTreeVisualSignature && signature == _treeVisualSignature)
                return;

            shipUpgradeTree.RefreshVisualState();
            _treeVisualSignature = signature;
            _hasTreeVisualSignature = true;
        }

        /// <summary>
        /// Stores the signature after the hidden landing prepare paints the cards,
        /// so the first visible poll does not paint them again.
        /// </summary>
        void RememberTreeVisualSignature()
        {
            if (!IsTreeDataAvailable())
            {
                _hasTreeVisualSignature = false;
                return;
            }

            _treeVisualSignature = ComputeTreeVisualSignature();
            _hasTreeVisualSignature = true;
        }

        /// <summary>
        /// Identity of what the 24 cards show. Gem totals are not included — only
        /// which next-tier hulls the Bank can currently buy, and whether the same
        /// Titan slot on this moon is a free swap — so a deposit beat does
        /// not redo every power bar. The store lock is included, so finishing the
        /// ad repaints chips that were grey while the plate was up. Each fork target has its own bit: the two ships
        /// you can upgrade into often cost different amounts, and one shared
        /// "next hull is affordable" flag left the dearer button grey after the
        /// cheaper one had already unlocked. The beta free-ship switch is included:
        /// without it the poll keeps the paid labels and leaves the other cards locked.
        /// </summary>
        int ComputeTreeVisualSignature()
        {
            int level = currentShip != null ? currentShip.ShipLevel : 0;
            int branch = currentShip != null ? currentShip.BranchIndex : 0;
            int chassis = currentShip != null && !string.IsNullOrEmpty(currentShip.CurrentChassisId)
                ? currentShip.CurrentChassisId.GetHashCode()
                : 0;
            int loadout = currentShip != null ? currentShip.LoadoutFingerprint : 0;

            Planet store = GetShipUpgradeStorePlanet();
            int planetId = store != null ? store.PlanetId : 0;
            int planetLevel = store != null ? Mathf.Max(1, store.PlanetLevel) : 0;
            int homeLevel = currentHomePlanet != null ? Mathf.Max(1, currentHomePlanet.HomePlanetLevel) : 0;

            int nextAffordMask = ComputeNextHullAffordMask(store, level, branch);
            // One bit: this player already flies a Titan, and this moon's matching
            // tree slot is a different hull they can swap onto for free.
            int titanSwapAffordMask = ComputeSameSlotTitanSwapMask(store, level, branch);

            // One bit for the Titan column: level 6 and the planet gem bank at its cap.
            // Ordinary deposits under that cap do not flip the bit, so this poll does not
            // repaint the 24 cards. Crossing the cap — or moon damage dropping the bank —
            // does, and the cards lock or unlock on that frame.
            bool megaOpen = false;
            if (store != null &&
                EcsGameBridge.TryGetPlanetStateByPlanetId(store.PlanetId, out var planetBank))
                megaOpen = EcsGameBridge.IsPlanetMegaGemBankUnlocked(
                    store.PlanetId, planetBank.PlanetLevel, planetBank.CurrentGems);

            unchecked
            {
                int hash = 17;
                hash = hash * 31 + level;
                hash = hash * 31 + branch;
                hash = hash * 31 + chassis;
                hash = hash * 31 + loadout;
                hash = hash * 31 + planetId;
                hash = hash * 31 + planetLevel;
                hash = hash * 31 + homeLevel;
                hash = hash * 31 + nextAffordMask;
                hash = hash * 31 + titanSwapAffordMask;
                hash = hash * 31 + (megaOpen ? 1 : 0);
                hash = hash * 31 + (GameManager.IsDebugFreeShipUpgradeTreeActive ? 1 : 0);
                hash = hash * 31 + (int)ShipFamilyMatchBonuses.ActiveMatchSeed;
                hash = hash * 31 + (currentShip != null ? (int)currentShip.OwnedLadderMask : 0);
                hash = hash * 31 + (IsPlanetStoreLocked() ? 1 : 0);
                return hash;
            }
        }

        /// <summary>
        /// One bit per legal next-tier branch from (<paramref name="shipLevel"/>,
        /// <paramref name="shipBranch"/>). Bit 0 is the first target
        /// <see cref="UpgradeTree.GetNextLevelBranchTargets"/> returns. A bit is set
        /// when Bank covers that hull's price — the same test the price chip uses
        /// before it becomes a buy button.
        /// </summary>
        int ComputeNextHullAffordMask(Planet store, int shipLevel, int shipBranch)
        {
            // --- Per-fork gem gate ---
            // [TITAN-ORBIT] Levels 1–5 offer two next hulls (this branch and the next).
            // Their part totals differ. Folding both into one boolean meant the poll
            // stopped repainting once the cheaper chip turned on.
            if (CardShopSystem.Instance == null || currentShip == null || store == null)
                return 0;
            if (shipLevel < 1 || shipLevel > 6)
                return 0;

            UpgradeTree.GetNextLevelBranchTargets(shipLevel, shipBranch, _shipTreeNextTargets);
            int nextLevel = shipLevel + 1;
            int mask = 0;
            int count = _shipTreeNextTargets.Count;
            if (count > 8)
                count = 8;
            for (int i = 0; i < count; i++)
            {
                int cost = CardShopSystem.Instance.GetPurchaseGemCostForUpgradeSlot(
                    currentShip, store.PlanetId, nextLevel, _shipTreeNextTargets[i]);
                if (SpendableBankGems >= cost)
                    mask |= 1 << i;
            }

            return mask;
        }

        /// <summary>
        /// One bit for the Titan slot this player already flies, set when this moon
        /// sells a different hull in that same tree position. Other Titan branches
        /// stay locked, so they are not bits here. A first Titan still waits on the
        /// planet gem bank, which is a separate bit in the tree signature.
        /// </summary>
        int ComputeSameSlotTitanSwapMask(Planet store, int shipLevel, int shipBranch)
        {
            if (CardShopSystem.Instance == null || currentShip == null || store == null)
                return 0;
            if (shipLevel < 7)
                return 0;
            if (shipBranch < 0 || shipBranch >= MegaShipPlanetLogic.SlotCount)
                return 0;

            // Same slot only. The swap is free, so Bank does not gate the bit.
            if (!CardShopSystem.Instance.CanSwapTitanAtSameTreeSlot(
                    currentShip, store, 7, shipBranch, out _))
                return 0;

            return 1 << shipBranch;
        }

        /// <summary>
        /// Paints a few upgrade-tree cards for the moon we just landed on, while the
        /// overlay stays hidden. <see cref="MoonOrbitStationController"/> ticks this
        /// during the 0.5s cinematic delay so <see cref="Show"/> does not swap every
        /// hull screenshot on the first visible frame.
        /// Same-moon re-docks skip the paint but still re-arm the backdrop once so
        /// power-bar hover trays have real rects after <c>Hide</c> deactivated them.
        /// </summary>
        /// <param name="storePlanetId">Gem-moon planet whose family ladder fills the tree.</param>
        /// <param name="homePlanetId">Team home planet id for Bank RPCs (0 if unknown).</param>
        public void TickLandedMoonTreePrepare(int storePlanetId, int homePlanetId)
        {
            // --- Bind then stagger screenshots ---
            // [TITAN-ORBIT] Join warmup already Instantiates the 24-node tree, but it
            // paints the dummy / first-known family's thumbs. A Cosmic Shark moon then
            // used to replace all 24 Image.sprite refs in one Show frame (GPU upload +
            // canvas dirty). We do that swap here, a handful of cards per frame, at
            // CanvasGroup alpha 0 so the player never sees the old family flash.
            if (storePlanetId <= 0)
                return;

            BindEcsViews(storePlanetId, homePlanetId);
            if (!IsMoonDockWarmForInstantShow)
                return;

            if (_landPrepareComplete && _landPreparePlanetId == storePlanetId)
            {
                // --- Same moon as last dock ---
                // Screenshots are already assigned. Hide() deactivated the backdrop, so
                // re-arm it once at alpha 0. Doing this every delay frame, plus
                // Canvas.ForceUpdateCanvases, rebuilt the HUD on each of those frames.
                if (_landPrepareRearmed)
                    return;

                if (moonDockCenterBackdrop == null || !moonDockCenterBackdrop.activeSelf)
                    ArmHiddenLandPrepareHierarchy();
                else
                    SetMoonDockOverlayRendering(true);
                // If Bank crossed another hull's price while we were away, paint that
                // chip. Remembering the new signature without a paint left the dearer
                // button grey, and the later poll then thought the cards were current.
                RefreshShipTreeVisualStateOnly();
                RebuildMoonDockBackdropLayout();
                _landPrepareRearmed = true;
                return;
            }

            if (_landPreparePlanetId != storePlanetId)
            {
                _landPreparePlanetId = storePlanetId;
                _landPrepareNodeIndex = 0;
                _landPrepareComplete = false;
                _landPrepareRearmed = false;
            }

            if (!IsTreeDataAvailable() || shipUpgradeTree == null)
                return;

            ArmHiddenLandPrepareHierarchy();

            IReadOnlyList<ShipUpgradeTreeNodeUI> nodes = shipUpgradeTree.Nodes;
            if (nodes == null || nodes.Count == 0)
                return;

            ShipPowerBarStatMaxes maxes = shipUpgradeTree.GetPowerBarStatMaxes();
            int end = Mathf.Min(_landPrepareNodeIndex + LandPrepareNodesPerTick, nodes.Count);
            for (int i = _landPrepareNodeIndex; i < end; i++)
                PopulateTreeNode(nodes[i], maxes);
            _landPrepareNodeIndex = end;

            if (_landPrepareNodeIndex < nodes.Count)
                return;

            // --- Last batch: header + Your Ship hero ---
            // One layout of this backdrop, not Canvas.ForceUpdateCanvases. The global
            // flush was rebuilding HUD text meshes on the landing frames.
            UpdateShipTreeHintText();
            if (orbitDockSidebar != null)
                orbitDockSidebar.RefreshCurrentShip(PopulateTreeNode, maxes);
            RebuildMoonDockBackdropLayout();
            _landPrepareComplete = true;
            _landPrepareRearmed = true;
            // The cards are already this moon's hulls. Remember that so the first
            // store poll after the menu appears does not paint all 24 again.
            RememberTreeVisualSignature();
        }

        /// <summary>
        /// True when the shared tree already shows this docked moon's family screenshots.
        /// Warmed Show can skip a second full tree paint.
        /// </summary>
        bool IsLandedMoonTreePreparedForCurrentPlanet()
        {
            Planet storePlanet = GetShipUpgradeStorePlanet();
            int planetId = storePlanet != null ? storePlanet.PlanetId : _ecsStorePlanetId;
            return _landPrepareComplete && planetId > 0 && _landPreparePlanetId == planetId;
        }

        /// <summary>
        /// Turns the moon-dock backdrop on at alpha 0 so Image.sprite assignments
        /// upload to the GPU without the player seeing the menu.
        /// Does not set <c>_moonDockLayoutActive</c> — that would start the 0.35s
        /// store refresh in <see cref="Update"/> during the landing delay.
        /// </summary>
        void ArmHiddenLandPrepareHierarchy()
        {
            // --- Invisible but active ---
            // [UNITY] Inactive Images skip GPU upload. CanvasGroup.alpha = 0 still
            // rebuilds graphics; the player just cannot see them.
            if (moonDockCenterBackdrop == null)
                return;

            EnsureMoonDockBackdropGroup();
            _moonDockBackdropGroup.alpha = 0f;
            _moonDockBackdropGroup.blocksRaycasts = false;
            _moonDockBackdropGroup.interactable = false;
            moonDockCenterBackdrop.SetActive(true);
            SetMoonDockOverlayRendering(true);
            if (moonDockCenterShipsHost != null)
                moonDockCenterShipsHost.gameObject.SetActive(true);
            if (shipsTabContent != null)
                shipsTabContent.SetActive(true);
            if (moonDockCardsScroll != null)
                moonDockCardsScroll.gameObject.SetActive(false);
            if (moonDockGearScroll != null)
                moonDockGearScroll.gameObject.SetActive(false);
        }

        /// <summary>Called after a ship purchase/swap so tree highlights and labels match the new hull.</summary>
        public void RefreshShipTreeAfterShipChange()
        {
            RefreshShipTreeVisualStateOnly();
            RefreshShipsTab(scrollToActiveShipNode: false);
            RefreshSidebar();
        }

        internal bool IsTreeDataAvailable()
        {
            return UpgradeSystem.Instance != null
                && UpgradeSystem.Instance.UpgradeTree != null
                && currentShip != null
                && GetShipUpgradeStorePlanet() != null
                && CardShopSystem.Instance != null;
        }

        internal float GetShipTreeLayoutBasisWidthPublic() => GetShipTreeLayoutBasisWidth();

        /// <summary>Walks upgrade path from current ship back to level 1 for green connector highlighting.</summary>
        internal bool TryGetPlayerUpgradePathEdges(out HashSet<(int fL, int fB, int tL, int tB)> edges)
        {
            edges = new HashSet<(int, int, int, int)>();
            if (currentShip == null) return false;
            int L = currentShip.ShipLevel;
            int B = currentShip.BranchIndex;
            if (L < 1) return false;
            while (L > 1)
            {
                int prevL = L - 1;
                int parentB = -1;
                int countP = UpgradeTree.GetShipCountForLevel(prevL);
                for (int p = 0; p < countP; p++)
                {
                    if (UpgradeTree.IsValidUpgradeStep(prevL, p, L, B))
                    {
                        parentB = p;
                        break;
                    }
                }

                if (parentB < 0)
                {
                    edges.Clear();
                    return false;
                }

                edges.Add((prevL, parentB, L, B));
                L = prevL;
                B = parentB;
            }

            return true;
        }

        internal void RefreshShipUpgradeTreeNodeStates(IReadOnlyList<ShipUpgradeTreeNodeUI> nodes, ShipPowerBarStatMaxes maxes)
        {
            UpdateShipTreeHintText();

            // [HYBRID] Names for unique MEGA occupancy chips — refresh once per tree paint.
            EcsGameBridge.RefreshPlayerDisplayNameCache();

            if (nodes == null || nodes.Count == 0)
                return;

            for (int i = 0; i < nodes.Count; i++)
                PopulateTreeNode(nodes[i], maxes);
        }

        private static bool IsDebugFreeShipUpgradeTree() =>
            GameManager.IsDebugFreeShipUpgradeTreeActive;

        /// <summary>
        /// Price pill for one Titan card: gems from that hull's parts, written as <c>1840g</c>.
        /// A missing chassis id uses the catalog fallback so the pill never stays on "MOON FULL".
        /// </summary>
        /// <param name="chassisId"><c>MEGA_###</c> for this tree slot, or empty when the slot has no hull.</param>
        static string FormatTitanCardGemCost(string chassisId)
        {
            MegaShipCatalog mega = MegaShipCatalog.Load();
            int gems = mega != null
                ? mega.GetPurchaseGemCostForChassisId(chassisId)
                : Mathf.RoundToInt(MegaShipCatalog.DefaultPurchaseGemCost);
            return $"{gems}g";
        }

        /// <summary>
        /// Gem chip for a hull the player is not flying and has not already bought.
        /// Farther tiers and planet-locked cards still show this total. The grey
        /// card is the lock. A ladder slot with no chassis stays on the dash.
        /// </summary>
        /// <param name="storePlanet">Moon whose family ladder owns this card.</param>
        /// <param name="level">Tree level 1–7.</param>
        /// <param name="branchIndex">Branch inside that level.</param>
        /// <param name="chassisId">Resolved hull id, or empty when the slot has no ship.</param>
        string FormatUpgradeSlotGemPrice(Planet storePlanet, int level, int branchIndex, string chassisId)
        {
            // Titans price from the catalog even before the slot resolves a hull.
            if (level >= 7)
                return FormatTitanCardGemCost(chassisId);

            if (CardShopSystem.Instance == null || currentShip == null || storePlanet == null
                || string.IsNullOrEmpty(chassisId))
                return "—";

            int gems = CardShopSystem.Instance.GetPurchaseGemCostForUpgradeSlot(
                currentShip, storePlanet.PlanetId, level, branchIndex);
            return $"{gems}g";
        }

        /// <summary>
        /// Colors, prices, interactable state, and power bars for every tree node (and current-ship display).
        /// Called from <see cref="ShipUpgradeTreeUI.RefreshVisualState"/>.
        /// </summary>
        internal void PopulateTreeNode(ShipUpgradeTreeNodeUI view, ShipPowerBarStatMaxes maxes)
        {
            if (view == null || currentShip == null)
                return;

            UpgradeTree tree = UpgradeSystem.Instance != null ? UpgradeSystem.Instance.UpgradeTree : null;
            Planet storePlanet = GetShipUpgradeStorePlanet();
            if (tree == null || storePlanet == null || CardShopSystem.Instance == null)
                return;

            if (view.IsCurrentShipDisplay)
            {
                PopulateCurrentShipDisplayNode(view, maxes);
                return;
            }

            if (IsDebugFreeShipUpgradeTree())
            {
                PopulateTreeNodeDebug(view, maxes);
                return;
            }

            // --- Unlock / purchase eligibility ---
            int homeLevel = currentHomePlanet != null ? Mathf.Max(1, currentHomePlanet.HomePlanetLevel) : 1;
            int currentLevel = currentShip.ShipLevel;
            int currentBranch = currentShip.BranchIndex;
            int nextLevel = currentLevel + 1;
            bool canBuyAny = CardShopSystem.Instance.CanPurchaseShipLevelUpgrade(currentShip, storePlanet, out _, out _, out _);
            int storePlanetLevel = Mathf.Max(1, storePlanet.PlanetLevel);

            bool isCurrent = view.Level == currentLevel && view.BranchIndex == currentBranch;
            bool megaOccupied = false;
            int megaOccupiedBy = 0;
            bool megaUnlockBlocked = false;
            bool megaUnarmed = false;
            if (view.Level == 7)
            {
                if (MoonOrbitStationUI.TryResolveMegaOccupancy(
                        storePlanet.PlanetId, view.BranchIndex, out megaOccupiedBy, out megaUnarmed))
                    megaOccupied = megaOccupiedBy != 0;
                // Every Titan waits on a full gem bank, a free swap included. The hull being
                // flown is never blocked, so its card keeps saying "Current".
                if (!IsAlreadyFlyingUpgradeSlot(view.Level, view.BranchIndex)
                    && (!EcsGameBridge.TryGetPlanetStateByPlanetId(storePlanet.PlanetId, out var planetBank)
                        || !EcsGameBridge.IsPlanetMegaGemBankUnlocked(
                            storePlanet.PlanetId, planetBank.PlanetLevel, planetBank.CurrentGems)))
                    megaUnlockBlocked = true;
            }

            bool tierBlockedByHome = view.Level < 7 && view.Level > homeLevel;
            bool tierBlockedByStore = view.Level < 7
                && !OwnedShipLadder.PlanetOffersHullLevel(view.Level, storePlanetLevel);
            // Already flying a Titan: only this same tree slot can swap. The other
            // two Titan cards stay locked.
            bool titanBranchLocked = view.Level == 7
                && currentLevel >= 7
                && view.BranchIndex != currentBranch;
            bool tierBlocked = tierBlockedByHome || tierBlockedByStore || megaUnlockBlocked
                || titanBranchLocked;
            bool isNextChoice = false;
            if (view.Level == nextLevel)
            {
                UpgradeTree.GetNextLevelBranchTargets(currentLevel, currentBranch, _shipTreeNextTargets);
                isNextChoice = _shipTreeNextTargets.Contains(view.BranchIndex);
            }

            string viewChassisId = CardShopSystem.Instance.GetChassisIdForUpgradeLadderSlot(
                currentShip, storePlanet.PlanetId, view.Level, view.BranchIndex);
            bool ladderOk = !string.IsNullOrEmpty(viewChassisId);
            bool canApplyPurchase = ladderOk || (view.Node != null && view.Node.shipData != null);
            bool canSwapHull = isCurrent
                && CardShopSystem.Instance.CanSwapShipAtSameTreeSlot(currentShip, storePlanet, view.Level, view.BranchIndex, out _);
            // Bought cards are Free wherever the planet is big enough to build them.
            bool ownedSlot = view.Level < 7
                && OwnedShipLadder.Contains(currentShip.OwnedLadderMask, view.Level, view.BranchIndex);
            bool canReclaim = ownedSlot
                && !tierBlockedByStore
                && canApplyPurchase
                && !megaOccupied
                && !megaUnarmed
                && !IsAlreadyFlyingUpgradeSlot(view.Level, view.BranchIndex);
            // Same Titan tree slot on this moon. Free. Other Titan branches stay locked.
            bool canSwapTitan = view.Level == 7
                && !megaOccupied
                && !megaUnarmed
                && CardShopSystem.Instance.CanSwapTitanAtSameTreeSlot(
                    currentShip, storePlanet, view.Level, view.BranchIndex, out _);
            bool freeSwap = canSwapHull || canReclaim || canSwapTitan;
            int nodeCost = isNextChoice
                ? CardShopSystem.Instance.GetPurchaseGemCostForUpgradeSlot(
                    currentShip, storePlanet.PlanetId, nextLevel, view.BranchIndex)
                : 0;
            bool canPurchase = isNextChoice && canBuyAny && SpendableBankGems >= nodeCost && !tierBlocked
                && canApplyPurchase && !megaOccupied && !megaUnarmed && !ownedSlot;
            // The one-ad plate covers gear and cards. Ship chips stay live on any
            // moon this team owns — a locked store used to paint "Free" and then
            // leave the price button with no click.
            bool clickable = !megaOccupied && (freeSwap || canPurchase);

            string slotChassisId = CardShopSystem.Instance.GetChassisIdForUpgradeLadderSlot(
                currentShip, storePlanet.PlanetId, currentLevel, currentBranch);
            bool storePlanetLevelBlocksSwap = !string.IsNullOrEmpty(slotChassisId)
                && !string.Equals(slotChassisId, currentShip.CurrentChassisId, StringComparison.OrdinalIgnoreCase)
                && storePlanetLevel < currentLevel;

            view.SetInteractable(clickable);
            view.EnsureStableButtonRendering();
            // Fill + ink stay paired. Cyan available tiles need cream captions —
            // ice-blue type disappears into (0.28, 0.68, 0.82).
            ShipUpgradeTreeNodeUI.RegularCardInk ink;
            if (freeSwap)
            {
                view.SetButtonBackgroundColor(new Color(0.28f, 0.68f, 0.82f, 0.98f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Available;
            }
            else if (isCurrent)
            {
                view.SetButtonBackgroundColor(new Color(0.26f, 0.62f, 0.36f, 0.98f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Current;
            }
            else if (tierBlocked)
            {
                view.SetButtonBackgroundColor(new Color(0.1f, 0.11f, 0.14f, 0.92f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Blocked;
            }
            else if (isNextChoice)
            {
                view.SetButtonBackgroundColor(new Color(0.25f, 0.48f, 0.78f, 0.98f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Available;
            }
            else
            {
                view.SetButtonBackgroundColor(new Color(0.19f, 0.23f, 0.31f, 0.94f));
                ink = ShipUpgradeTreeNodeUI.RegularCardInk.Idle;
            }

            Sprite sp = ResolveShipTreePreviewSprite(view.Level, view.BranchIndex);
            view.SetPreview(sp);

            view.SetLevelLabel(ShipUpgradeTreeNodeUI.FormatTreeLevelCaption(view.Level, view.UsesMoonHorizontalLayout));
            view.SetShipName(GetShipDisplayName(view.Node, view.Level, view.BranchIndex));
            view.SetFamilyName(GetShipFamilyDisplayName(view.Level, view.BranchIndex));
            // Gun / laser / missile / sniper counts from the catalog or family prefab.
            view.ApplyWeaponLoadoutFromChassis(
                viewChassisId,
                EcsGameBridge.ResolvePlanetFamilyBulletBankIndex(OrbitStationEcsContext.StorePlanetId));
            if (view.Level == 7)
            {
                // Same branch on another planet is a different Titan. Gold "current"
                // chrome is only the hull this player is actually flying.
                bool flyingThisHull = IsAlreadyFlyingUpgradeSlot(view.Level, view.BranchIndex);
                view.ApplyMegaShipCardStyle(flyingThisHull, canPurchase || canSwapTitan, megaOccupied, tierBlocked);
            }
            else
                view.ApplyRegularCardInk(ink);

            if (megaOccupied)
            {
                view.SetPrice(MoonOrbitStationUI.FormatMegaOwnerPriceLabel(megaOccupiedBy));
                view.SetOwnedOccupantStyle();
            }
            else if (megaUnarmed)
                view.SetPrice("NO WEAPONS");
            else if (megaUnlockBlocked)
            {
                // The planet gem bank is not full yet (or the world is under level 6).
                // The pill still shows what this Titan's parts cost. A Titan pilot pays
                // nothing here, so theirs names what the planet still needs.
                view.SetPrice(currentLevel < 7
                    ? FormatTitanCardGemCost(viewChassisId)
                    : titanBranchLocked
                        ? "LOCKED"
                        : MoonOrbitStationUI.FormatTitanSwapNeeds(storePlanetLevel));
            }
            else if (IsAlreadyFlyingUpgradeSlot(view.Level, view.BranchIndex))
            {
                // The hull you are in. Not a price, and not "Free" — that word is a swap.
                view.SetPrice("Current");
            }
            else if (titanBranchLocked)
            {
                // Another Titan branch. Locked — Titans swap one-to-one.
                view.SetPrice("LOCKED");
            }
            else if (freeSwap)
                view.SetPrice("Free");
            else if (isCurrent && storePlanetLevelBlocksSwap)
                view.SetPrice($"Planet Lv {currentLevel}+");
            else if (ownedSlot && tierBlockedByStore)
                view.SetPrice($"Planet Lv {view.Level}+");
            else
            {
                // Next buy, a later tier, and a moon that is still too low all
                // show the same gem total. Only an empty slot keeps the dash.
                view.SetPrice(FormatUpgradeSlotGemPrice(
                    storePlanet, view.Level, view.BranchIndex, viewChassisId));
            }

            // --- Power bar (regular vs MEGA pool) ---
            // [TITAN-ORBIT] Regular hulls fill against every family's L1–L6 chassis.
            // MEGA hulls fill against the armed MEGA catalog only. Mixing those
            // ceilings would shrink regular bars and flatten every MEGA bar to full.
            view.ApplyPowerBreakdown(
                GetPowerBreakdownForTreeNode(view.Level, view.BranchIndex),
                ShipFamilyPowerBarNorm.ResolveForTreeLevel(view.Level, maxes, viewChassisId),
                viewChassisId);

            // --- Price chip is the only buy / swap control ---
            // [TITAN-ORBIT] Spawn wires this once, before EnsurePriceButton may rebuild the
            // pill. Repaint attaches it again so the "Free" same-slot chip actually clicks.
            // The card body stays a picture. Capture level and branch so a later rebind of
            // this view cannot purchase a different slot.
            int clickLevel = view.Level;
            int clickBranch = view.BranchIndex;
            view.SetPriceClickHandler(clickable
                ? () => OnUpgradeTreeNodeClicked(clickLevel, clickBranch)
                : null);
            int routeShipLevel = currentShip != null ? currentShip.ShipLevel : 1;
            int routeShipBranch = currentShip != null ? currentShip.BranchIndex : 0;
            Planet routeStore = GetShipUpgradeStorePlanet();
            int routeStoreId = routeStore != null ? routeStore.PlanetId : 0;
            AiUpgradeRoutePins.Bind(view, routeShipLevel, routeShipBranch, routeStoreId);
            if (megaOccupied)
                view.SetOwnedOccupantStyle();
        }

        private void PopulateTreeNodeDebug(ShipUpgradeTreeNodeUI view, ShipPowerBarStatMaxes maxes)
        {
            int currentLevel = currentShip.ShipLevel;
            int currentBranch = currentShip.BranchIndex;
            bool isCurrent = view.Level == currentLevel && view.BranchIndex == currentBranch;
            int nodeLevel = view.Level;
            int nodeBranch = view.BranchIndex;
            Planet storePlanet = GetShipUpgradeStorePlanet();

            // --- Unique MEGA occupancy (debug still honors uniqueness) ---
            bool megaOccupied = false;
            int megaOccupiedBy = 0;
            if (nodeLevel == 7
                && storePlanet != null
                && MoonOrbitStationUI.TryResolveMegaOccupancy(
                    storePlanet.PlanetId, nodeBranch, out megaOccupiedBy, out _)
                && megaOccupiedBy != 0)
                megaOccupied = true;

            bool clickable = !megaOccupied;
            view.SetInteractable(clickable);
            view.EnsureStableButtonRendering();
            view.SetInteractable(clickable);
            // Debug-free paints every regular hull cyan + "Free". Cream captions
            // keep Lv / family / weapons readable on that fill.
            ShipUpgradeTreeNodeUI.RegularCardInk ink;
            if (megaOccupied)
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

            view.SetPreview(ResolveShipTreePreviewSprite(view.Level, view.BranchIndex));

            view.SetLevelLabel(ShipUpgradeTreeNodeUI.FormatTreeLevelCaption(view.Level, view.UsesMoonHorizontalLayout));
            view.SetShipName(GetShipDisplayName(view.Node, view.Level, view.BranchIndex));
            view.SetFamilyName(GetShipFamilyDisplayName(view.Level, view.BranchIndex));
            string debugChassisId = storePlanet != null
                ? CardShopSystem.Instance.GetChassisIdForUpgradeLadderSlot(
                    currentShip, storePlanet.PlanetId, nodeLevel, nodeBranch)
                : null;
            // Same roster as the live tree — debug-free still shows what the hull mounts.
            view.ApplyWeaponLoadoutFromChassis(
                debugChassisId,
                EcsGameBridge.ResolvePlanetFamilyBulletBankIndex(OrbitStationEcsContext.StorePlanetId));
            if (view.Level == 7)
                view.ApplyMegaShipCardStyle(isCurrent, clickable && !isCurrent, megaOccupied, false);
            else
                view.ApplyRegularCardInk(ink);

            if (megaOccupied)
            {
                view.SetPrice(MoonOrbitStationUI.FormatMegaOwnerPriceLabel(megaOccupiedBy));
                view.SetOwnedOccupantStyle();
            }
            else if (IsAlreadyFlyingUpgradeSlot(nodeLevel, nodeBranch))
                view.SetPrice("Current");
            else
                view.SetPrice("Free");
            view.ApplyPowerBreakdown(
                GetPowerBreakdownForTreeNode(view.Level, view.BranchIndex),
                ShipFamilyPowerBarNorm.ResolveForTreeLevel(view.Level, maxes, debugChassisId),
                debugChassisId);
            view.SetPriceClickHandler(clickable ? () => OnUpgradeTreeNodeClicked(nodeLevel, nodeBranch) : null);
            int routeShipLevel = currentShip != null ? currentShip.ShipLevel : 1;
            int routeShipBranch = currentShip != null ? currentShip.BranchIndex : 0;
            Planet routeStore = GetShipUpgradeStorePlanet();
            int routeStoreId = routeStore != null ? routeStore.PlanetId : 0;
            AiUpgradeRoutePins.Bind(view, routeShipLevel, routeShipBranch, routeStoreId);
            if (megaOccupied)
                view.SetOwnedOccupantStyle();
        }

        /// <summary>
        /// Paints the left-panel Your Ship card: the hull you are flying, its preview,
        /// and the power bar. The title on the art is the ship name only — the family
        /// caption already sits above that image. Regular tree cards drop the same
        /// leading family prefix; their family line stays under the title.
        /// </summary>
        private void PopulateCurrentShipDisplayNode(ShipUpgradeTreeNodeUI view, ShipPowerBarStatMaxes maxes)
        {
            int currentLevel = currentShip.ShipLevel;
            // Picture of the hull you are flying. Same-slot swaps (another family's
            // matching card) stay on that card's price chip — this view does not buy.
            view.SetInteractable(false);
            view.SetAutoPurchasePin(false, false, null);
            view.EnsureStableButtonRendering();
            view.SetButtonBackgroundColor(new Color(0.26f, 0.62f, 0.36f, 0.98f));

            view.SetPreview(ResolveCurrentShipPreviewSprite());
            // Left hero only. SHIPS-tab cards keep the baked theatrical sprite.
            if (view.UsesSidebarHeroLayout)
                view.EnableLiveShipPortrait();
            // Sidebar hero hides level ("You") and shows the hull name on top of the ship art.
            if (view.UsesSidebarHeroLayout)
                view.SetLevelLabel(string.Empty);
            else if (view.UsesMoonHorizontalLayout)
                view.SetLevelLabel("You");
            else
                view.SetLevelLabel($"Lv {currentLevel}");
            // "Astro Eagle Hawk" → "Hawk". Family is the caption above the silhouette.
            string familyLabel = GetCurrentShipFamilyDisplayName();
            view.SetShipName(DisplayNameFormatting.StripLeadingFamilyLabel(
                GetCurrentShipDisplayName(), familyLabel));
            view.SetFamilyName(familyLabel);
            view.SetPrice("—");
            // Sidebar "You" card uses the same pool as the tree node for this hull.
            view.ApplyPowerBreakdown(
                GetCurrentShipPowerBreakdown(),
                ShipFamilyPowerBarNorm.ResolveForTreeLevel(currentLevel, maxes, currentShip.CurrentChassisId),
                currentShip.CurrentChassisId);
        }

        /// <summary>
        /// Paints family + bullet type on the identity rail and keeps the old
        /// path-legend / debug subtitle hidden so it cannot sit under those labels.
        /// </summary>
        private void UpdateShipTreeHintText()
        {
            if (shipUpgradeTree == null)
                return;

            shipUpgradeTree.EnsurePanelHeader();
            shipUpgradeTree.HidePanelTitle();
            shipUpgradeTree.ApplyFamilyIdentity(
                ResolveUpgradeTreeFamily(),
                currentShip != null ? currentShip.ShipLevel : 1,
                ResolveStoreFamilyBulletBankIndex());

            // Hint copy used to sit under COSMIC SHARK / FIREBALLS. The
            // identity rail owns that corner now — keep the line off.
            shipUpgradeTree.HideHint();
        }

        /// <summary>
        /// Family line for one tree card. Regular slots use the docked planet's family
        /// (CosmicShark → Cosmic Shark). MEGA slots use the catalog visual line.
        /// </summary>
        string GetShipFamilyDisplayName(int level, int branchIndex)
        {
            Planet storePlanet = GetShipUpgradeStorePlanet();
            string chassisId = null;
            if (currentShip != null && storePlanet != null && CardShopSystem.Instance != null)
            {
                chassisId = CardShopSystem.Instance.GetChassisIdForUpgradeLadderSlot(
                    currentShip, storePlanet.PlanetId, level, branchIndex);
            }

            return FamilyStatHudCopy.FormatFamilyDisplayNameForChassis(
                chassisId, ResolveUpgradeTreeFamily());
        }

        /// <summary>
        /// Family line on the left-panel "Your Ship" card — the hull you are flying,
        /// not the store planet's ladder (you may be docked at another family's moon).
        /// </summary>
        string GetCurrentShipFamilyDisplayName()
        {
            if (currentShip == null)
                return string.Empty;

            ShipFamilyDefinition shipFamily = CardShopSystem.Instance != null
                ? CardShopSystem.Instance.GetShipFamilyForShip(currentShip)
                : null;
            return FamilyStatHudCopy.FormatFamilyDisplayNameForChassis(
                currentShip.CurrentChassisId, shipFamily);
        }

        /// <summary>
        /// Family whose hull ladder fills this tree — the docked store planet, not the
        /// player's current chassis. Docking a Cosmic Shark moon while flying Astro Eagle
        /// should still title the tree COSMIC SHARK.
        /// </summary>
        ShipFamilyDefinition ResolveUpgradeTreeFamily()
        {
            // --- Resolve store-planet family ---
            Planet storePlanet = GetShipUpgradeStorePlanet();
            if (CardShopSystem.Instance != null && storePlanet != null)
                return CardShopSystem.Instance.GetShipFamilyForStorePlanet(storePlanet.PlanetId, currentShip);
            if (CardShopSystem.Instance != null && currentShip != null)
                return CardShopSystem.Instance.GetShipFamilyForShip(currentShip);
            return null;
        }

        internal ShipFamilyPowerScoreBreakdown GetPowerBreakdownForTreeNode(int level, int branchIndex)
        {
            Planet storePlanet = GetShipUpgradeStorePlanet();
            if (currentShip == null || storePlanet == null || CardShopSystem.Instance == null)
                return default;
            return CardShopSystem.Instance.GetPowerScoreBreakdownForUpgradeSlotAtShipLevel(
                currentShip, storePlanet.PlanetId, level, branchIndex);
        }

        /// <summary>
        /// Sidebar "Your Ship" bar. Tree cards stay at the hull as bought.
        /// This card adds the local player's ability purchases and equipped ship parts
        /// on top of that hull. See <see cref="CurrentShipPowerScore"/>.
        /// </summary>
        internal ShipFamilyPowerScoreBreakdown GetCurrentShipPowerBreakdown()
        {
            if (currentShip == null)
                return default;

            return CurrentShipPowerScore.ForCurrentShip(
                currentShip.CurrentChassisId, currentShip.ShipLevel);
        }

        /// <summary>
        /// Your Ship was clicked. Does not buy or swap. The price chip on the
        /// upgrade-tree card is the only purchase control, including the card
        /// at this hull's level and branch on another family's moon.
        /// </summary>
        internal void OnCurrentShipDisplayNodeClicked()
        {
            // Intentionally empty. A previous handler sent the current level and
            // branch into OnUpgradeTreeNodeClicked, which purchases that slot.
        }

        /// <summary>
        /// Handles upgrade purchase, same-tier hull swap, a same-slot Titan swap,
        /// or debug-free selection. Routes to ECS RPC or legacy Netcode RPC.
        /// Owned family cards are free on any moon whose planet is at least that hull's level.
        /// A Titan already in flight may only swap onto the same tree slot, for free.
        /// </summary>
        internal void OnUpgradeTreeNodeClicked(int nodeLevel, int targetBranchIndex)
        {
            Planet storePlanet = GetShipUpgradeStorePlanet();
            if (currentShip == null || storePlanet == null || CardShopSystem.Instance == null)
            {
                MoonOrbitClientState.SetStoreMessage("Store is not ready.");
                return;
            }
            // Hull buys are not behind the one-ad plate. PrepareStorePurchase
            // would swallow this click on every moon except the spawn capital.

            var shipNo = currentShip.GetComponent<Unity.Netcode.NetworkObject>();
            var planetNo = storePlanet.GetComponent<Unity.Netcode.NetworkObject>();
            bool ecsPath = OrbitStationEcsContext.UseEcsStoreRpc
                || shipNo == null
                || planetNo == null
                || !shipNo.IsSpawned
                || !planetNo.IsSpawned;

            if (ecsPath)
            {
                if (IsDebugFreeShipUpgradeTree())
                {
                    // Same ladder slot on this planet can still be a different chassis
                    // (other family at this tier, or another planet's unique MEGA).
                    if (IsAlreadyFlyingUpgradeSlot(nodeLevel, targetBranchIndex))
                        return;

                    int storePlanetId = OrbitStationEcsContext.StorePlanetId;
                    if (storePlanetId <= 0)
                        storePlanetId = _ecsStorePlanetId;

                    MoonOrbitRpcClient.PurchaseShipUpgrade(storePlanetId, nodeLevel, targetBranchIndex);
                    // Optimistic UI update — ClientWorld ghost may lag the Local Host server apply.
                    if (currentShip != null)
                    {
                        currentShip.ShipLevel = nodeLevel;
                        currentShip.BranchIndex = targetBranchIndex;
                    }
                    RefreshShipTreeAfterShipChange();
                    return;
                }

                if (IsAlreadyFlyingUpgradeSlot(nodeLevel, targetBranchIndex))
                {
                    MoonOrbitClientState.SetStoreMessage("Already flying that hull.");
                    RefreshStoreAfterLocalPurchase();
                    return;
                }

                bool ownedCard = nodeLevel <= OwnedShipLadder.MaxRegularLevel
                    && OwnedShipLadder.Contains(currentShip.OwnedLadderMask, nodeLevel, targetBranchIndex);
                bool nextLevelBuy = nodeLevel == currentShip.ShipLevel + 1;
                bool sameSlot = nodeLevel == currentShip.ShipLevel && targetBranchIndex == currentShip.BranchIndex;
                // Already flying a Titan: only this same tree slot on this moon is a free swap.
                bool titanSlotSwap = CardShopSystem.Instance.CanSwapTitanAtSameTreeSlot(
                    currentShip, storePlanet, nodeLevel, targetBranchIndex, out _);
                if (nodeLevel < 7
                    && !OwnedShipLadder.PlanetOffersHullLevel(nodeLevel, storePlanet.PlanetLevel))
                {
                    MoonOrbitClientState.SetStoreMessage("Planet level too low.");
                    RefreshStoreAfterLocalPurchase();
                    return;
                }
                if (!ownedCard && !nextLevelBuy && !sameSlot && !titanSlotSwap)
                {
                    MoonOrbitClientState.SetStoreMessage("That hull is not for sale.");
                    RefreshStoreAfterLocalPurchase();
                    return;
                }
                if (sameSlot && !ownedCard && !titanSlotSwap
                    && !CardShopSystem.Instance.CanSwapShipAtSameTreeSlot(
                        currentShip, storePlanet, nodeLevel, targetBranchIndex, out _))
                {
                    MoonOrbitClientState.SetStoreMessage("Cannot swap to that hull.");
                    return;
                }

                int buyPlanetId = OrbitStationEcsContext.StorePlanetId;
                if (buyPlanetId <= 0)
                    buyPlanetId = _ecsStorePlanetId;

                // Owned cards and same-slot Titan swaps are free on the server.
                // A never-owned next step still spends gems.
                MoonOrbitRpcClient.PurchaseShipUpgrade(buyPlanetId, nodeLevel, targetBranchIndex);
                RefreshStoreAfterLocalPurchase();
                if (!ownedCard && !titanSlotSwap)
                {
                    pendingGemsRequest = true;
                    if (HomePlanetStoreSystem.Instance != null)
                        HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
                }

                return;
            }

            if (shipNo == null || !shipNo.IsSpawned) return;
            if (planetNo == null || !planetNo.IsSpawned) return;

            if (IsDebugFreeShipUpgradeTree())
            {
                if (IsAlreadyFlyingUpgradeSlot(nodeLevel, targetBranchIndex))
                    return;

                var nm = Unity.Netcode.NetworkManager.Singleton;
                bool shopReady = CardShopSystem.Instance.IsSpawned
                    || (nm != null && nm.IsServer && nm.IsListening);
                if (!shopReady)
                {
                    Debug.LogWarning("OrbitStationUI: CardShopSystem is not ready — start a networked game (host) to change ships.");
                    return;
                }

                CardShopSystem.Instance.RequestDebugSelectUpgradeTreeNode(
                    planetNo.NetworkObjectId, shipNo.NetworkObjectId, nodeLevel, targetBranchIndex);

                if (nm != null && nm.IsServer)
                    RefreshShipTreeAfterShipChange();
                return;
            }

            if (IsAlreadyFlyingUpgradeSlot(nodeLevel, targetBranchIndex))
                return;

            bool legacyOwned = nodeLevel <= OwnedShipLadder.MaxRegularLevel
                && OwnedShipLadder.Contains(currentShip.OwnedLadderMask, nodeLevel, targetBranchIndex);
            bool legacyNext = nodeLevel == currentShip.ShipLevel + 1;
            bool legacySame = nodeLevel == currentShip.ShipLevel && targetBranchIndex == currentShip.BranchIndex;
            bool legacyTitanSwap = CardShopSystem.Instance.CanSwapTitanAtSameTreeSlot(
                currentShip, storePlanet, nodeLevel, targetBranchIndex, out _);
            if (nodeLevel < 7
                && !OwnedShipLadder.PlanetOffersHullLevel(nodeLevel, storePlanet.PlanetLevel))
                return;
            if (!legacyOwned && !legacyNext && !legacySame && !legacyTitanSwap)
                return;
            if (legacySame && !legacyOwned && !legacyTitanSwap
                && !CardShopSystem.Instance.CanSwapShipAtSameTreeSlot(
                    currentShip, storePlanet, nodeLevel, targetBranchIndex, out _))
                return;

            int legacyPlanetId = OrbitStationEcsContext.StorePlanetId;
            if (legacyPlanetId <= 0)
                legacyPlanetId = _ecsStorePlanetId;
            MoonOrbitRpcClient.PurchaseShipUpgrade(legacyPlanetId, nodeLevel, targetBranchIndex);
            if (!legacyOwned && !legacyTitanSwap)
            {
                pendingGemsRequest = true;
                if (HomePlanetStoreSystem.Instance != null)
                    HomePlanetStoreSystem.Instance.RequestContributedGemsServerRpc();
            }
        }

        /// <summary>
        /// True when this store slot is the hull the player is already flying.
        /// Level + branch alone is not enough: Cosmic Shark L3 and Astro Eagle L3 share
        /// a slot index, and every family's L7 branch 0 looks like "your MEGA" after
        /// you buy one. Compare chassis ids so a different family's ship still clicks.
        /// </summary>
        bool IsAlreadyFlyingUpgradeSlot(int level, int branchIndex)
        {
            if (currentShip == null || CardShopSystem.Instance == null)
                return false;

            Planet storePlanet = GetShipUpgradeStorePlanet();
            if (storePlanet == null)
                return false;

            string slotChassis = CardShopSystem.Instance.GetChassisIdForUpgradeLadderSlot(
                currentShip, storePlanet.PlanetId, level, branchIndex);
            string flown = currentShip.CurrentChassisId;
            if (string.IsNullOrEmpty(slotChassis) || string.IsNullOrEmpty(flown))
                return level == currentShip.ShipLevel && branchIndex == currentShip.BranchIndex;

            return string.Equals(slotChassis, flown, StringComparison.OrdinalIgnoreCase);
        }
    }
}
