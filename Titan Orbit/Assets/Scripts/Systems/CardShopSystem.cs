using System;
using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Entities;
using TitanOrbit.Game;
using TitanOrbit.NetCode;
using TitanOrbit.UI;
using UnityEngine;

namespace TitanOrbit.Systems
{
    /// <summary>Legacy card/ship shop for OrbitStationUI; purchases delegate to ECS RPCs.</summary>
    public class CardShopSystem : MonoBehaviour
    {
        public static CardShopSystem Instance { get; private set; }

        public bool IsSpawned => true;

        public static event Action ClientSpinOfferReceived;
        public static event Action ClientSpinOfferConsumed;

        /// <summary>Raises <see cref="ClientSpinOfferReceived"/> for ECS / Local Host spin results.</summary>
        public static void RaiseClientSpinOfferReceived() => ClientSpinOfferReceived?.Invoke();

        /// <summary>Raises <see cref="ClientSpinOfferConsumed"/> after take-card clears the offer.</summary>
        public static void RaiseClientSpinOfferConsumed() => ClientSpinOfferConsumed?.Invoke();

        PlanetShipFamilyConfig _planetShipFamilyConfig;

        void Awake()
        {
            // --- Unity lifecycle ---
            // Dedicated server has no orbit-station UI. Older builds loaded every chassis
            // prefab here and printed thousands of "referenced script is missing" lines.
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
            {
                enabled = false;
                return;
            }

            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            // [UNITY] Do not Resources.Load the family config here. Loading pulls every chassis
            // prefab reference and spam-logs "referenced script (Unknown)" for any missing
            // MonoBehaviour on those prefabs — that Console flood hurts Editor frame time.
            // Config is resolved lazily via ShipStatApplyLogic (same asset, one shared cache).
        }

        void OnDestroy()
        {
            if (Instance == this)
                Instance = null;
        }

        /// <summary>
        /// Shared PlanetShipFamilyConfig — same Resources asset ShipStatApplyLogic uses for motor stats.
        /// </summary>
        PlanetShipFamilyConfig Config
        {
            get
            {
                if (_planetShipFamilyConfig != null)
                    return _planetShipFamilyConfig;

                // [TITAN-ORBIT] Prefer the ECS apply cache so shop UI and motor MaxSpeed stay aligned.
                _planetShipFamilyConfig = ShipStatApplyLogic.Config;
                if (_planetShipFamilyConfig != null)
                    return _planetShipFamilyConfig;

                _planetShipFamilyConfig = Resources.Load<PlanetShipFamilyConfig>("PlanetShipFamilyConfig");
                return _planetShipFamilyConfig;
            }
        }

        public ShipFamilyDefinition GetShipFamilyForShip(Starship ship)
        {
            // --- Compute value ---
            if (Config == null || ship == null)
                return null;
            string cid = ship.CurrentChassisId;
            if (string.IsNullOrEmpty(cid))
                cid = GetStarterChassisId();

            ShipFamilyDefinition family = Config.GetShipFamilyDefinitionForChassisId(cid);
            if (family != null)
                return family;

            // Titan chassis ids are MEGA_### — no family prefix. Use the ghosted family
            // index (store planet on purchase, or previous L6) so GEAR tiles still resolve.
            if (MegaShipCatalog.IsMegaChassisId(cid)
                && EcsGameBridge.TryGetLocalShipState(out ShipState shipState))
            {
                family = Config.GetFamilyByConfigIndex(shipState.ShipFamilyConfigIndex)
                    ?.shipFamilyDefinition;
                if (family != null)
                    return family;
            }

            return null;
        }

        public string GetStarterChassisId()
        {
            // --- Compute value ---
            if (Config?.families != null && Config.families.Count > 0)
            {
                string id = Config.GetChassisIdForPlanetAndIndex(0, 0);
                if (!string.IsNullOrEmpty(id))
                    return id;
            }

            return "AstroEagle_01";
        }

        public string GetChassisIdForUpgradeLadderSlot(Starship ship, int storePlanetId, int level, int branchIndex)
        {
            // --- Compute value ---
            if (level == 7)
            {
                if (EcsGameBridge.TryGetPlanetMegaSlot(storePlanetId, branchIndex, out ushort catalogIndex, out _))
                {
                    var mega = MegaShipCatalog.Load();
                    if (mega != null && !mega.IsEligibleForMatch(catalogIndex))
                        return null;
                    return MegaShipCatalog.FormatChassisId(catalogIndex);
                }
                return null;
            }

            if (Config == null || ship == null)
                return null;

            ResolveStorePlanetFamily(storePlanetId, ship, out bool isHomePlanet, out int configIndex);
            return Config.GetChassisIdForLadderSlot(storePlanetId, level, branchIndex, isHomePlanet, configIndex);
        }

        public ShipFamilyDefinition GetShipFamilyForStorePlanet(int storePlanetId, Starship ship = null)
        {
            // --- Compute value ---
            if (Config == null || storePlanetId <= 0)
                return null;

            ResolveStorePlanetFamily(storePlanetId, ship, out bool isHomePlanet, out int configIndex);
            return Config.GetFamilyForPlanet(storePlanetId, isHomePlanet, configIndex)?.shipFamilyDefinition;
        }

        static void ResolveStorePlanetFamily(int storePlanetId, Starship ship, out bool isHomePlanet, out int configIndex)
        {
            // --- Resolve value ---
            isHomePlanet = false;
            configIndex = -1;

            if (EcsGameBridge.TryGetPlanetStateByPlanetId(storePlanetId, out PlanetState state))
            {
                isHomePlanet = state.IsHomePlanet;
                if (state.IsHomePlanet)
                    configIndex = PlanetShipFamilyAssignment.HomeFamilyConfigIndex;
                else if (state.ShipFamilyConfigIndex > 0)
                    configIndex = state.ShipFamilyConfigIndex;
                return;
            }

            if (ship != null)
            {
                foreach (var home in HomePlanet.AllHomePlanets)
                {
                    if (home != null && home.PlanetId == storePlanetId && home.AssignedTeam == ship.ShipTeam)
                    {
                        isHomePlanet = true;
                        configIndex = PlanetShipFamilyAssignment.HomeFamilyConfigIndex;
                        return;
                    }
                }
            }
        }

        public ShipChassisDefinition GetChassisDefinitionByChassisId(string chassisId)
        {
            return Config != null ? Config.GetChassisByChassisId(chassisId) : null;
        }

        public Sprite GetMenuPreviewSpriteForChassisId(string chassisId, TeamManager.Team team = TeamManager.Team.None)
        {
            if (MegaShipCatalog.IsMegaChassisId(chassisId)
                && MegaShipCatalog.TryParseCatalogIndex(chassisId, out ushort megaIndex))
            {
                var mega = MegaShipCatalog.Load();
                if (mega != null)
                    return mega.GetMenuPreviewSprite(megaIndex, team);
            }

            return Config != null ? Config.GetMenuPreviewSpriteForChassisId(chassisId, team) : null;
        }

        public string GetUpgradeTreeShipNameForChassisId(string chassisId)
        {
            if (MegaShipCatalog.IsMegaChassisId(chassisId)
                && MegaShipCatalog.TryParseCatalogIndex(chassisId, out ushort megaIndex))
            {
                var mega = MegaShipCatalog.Load();
                if (mega != null)
                    return mega.GetDisplayName(megaIndex);
            }

            return Config != null ? Config.GetUpgradeTreeShipNameForChassisId(chassisId) : null;
        }

        public ShipFamilyPowerScoreBreakdown GetPowerScoreBreakdownForChassisId(string chassisId)
        {
            if (MegaShipCatalog.IsMegaChassisId(chassisId)
                && MegaShipCatalog.TryParseCatalogIndex(chassisId, out ushort megaIndex))
            {
                var mega = MegaShipCatalog.Load();
                if (mega != null)
                    return mega.GetPowerBreakdown(megaIndex);
            }

            return Config != null ? Config.GetPowerScoreBreakdownForChassisId(chassisId) : default;
        }

        /// <summary>
        /// Gems to buy this chassis. A Titan (<c>MEGA_###</c>) sums that hull's parts
        /// through <see cref="StatGemRates"/>. Levels 1–6 sum the family's gear prices
        /// at this card's level. Any other level-7 id uses the catalog fallback.
        /// </summary>
        public int GetPurchaseGemCostForChassisId(string chassisId, int shipLevel)
        {
            if (MegaShipCatalog.IsMegaChassisId(chassisId))
            {
                var mega = MegaShipCatalog.Load();
                return mega != null
                    ? mega.GetPurchaseGemCostForChassisId(chassisId)
                    : Mathf.RoundToInt(MegaShipCatalog.DefaultPurchaseGemCost);
            }

            if (shipLevel >= 7)
            {
                var mega = MegaShipCatalog.Load();
                return mega != null
                    ? Mathf.RoundToInt(mega.GetPurchaseGemCost())
                    : Mathf.RoundToInt(MegaShipCatalog.DefaultPurchaseGemCost);
            }

            return Config != null ? Config.GetPurchaseGemCostForChassisId(chassisId, shipLevel) : 0;
        }

        public ShipFamilyPowerScoreBreakdown GetPowerScoreBreakdownForUpgradeSlot(
            Starship ship, int storePlanetId, int level, int branchIndex)
        {
            string cid = GetChassisIdForUpgradeLadderSlot(ship, storePlanetId, level, branchIndex);
            return string.IsNullOrEmpty(cid) ? default : GetPowerScoreBreakdownForChassisId(cid);
        }

        /// <summary>
        /// Upgrade-tree power bar: Extra Level at the slot's ship <paramref name="level"/>
        /// with zero ability purchases. Level-1 <see cref="GetPowerScoreBreakdownForUpgradeSlot"/> stays
        /// for gem cost / sort.
        /// </summary>
        public ShipFamilyPowerScoreBreakdown GetPowerScoreBreakdownForUpgradeSlotAtShipLevel(
            Starship ship, int storePlanetId, int level, int branchIndex)
        {
            string cid = GetChassisIdForUpgradeLadderSlot(ship, storePlanetId, level, branchIndex);
            return string.IsNullOrEmpty(cid)
                ? default
                : GetPowerScoreBreakdownForChassisIdAtShipLevel(cid, level);
        }

        /// <summary>At-ship-level power-bar breakdown with zero ability purchases.</summary>
        public ShipFamilyPowerScoreBreakdown GetPowerScoreBreakdownForChassisIdAtShipLevel(
            string chassisId, int shipLevel)
        {
            if (MegaShipCatalog.IsMegaChassisId(chassisId))
                return GetPowerScoreBreakdownForChassisId(chassisId);

            return Config != null
                ? Config.GetPowerScoreBreakdownForChassisIdAtShipLevel(chassisId, shipLevel)
                : default;
        }

        public string GetUpgradeTreeShipNameForUpgradeSlot(Starship ship, int storePlanetId, int level, int branchIndex)
        {
            string cid = GetChassisIdForUpgradeLadderSlot(ship, storePlanetId, level, branchIndex);
            return string.IsNullOrEmpty(cid) ? null : GetUpgradeTreeShipNameForChassisId(cid);
        }

        public Sprite GetMenuPreviewSpriteForUpgradeSlot(
            Starship ship, int storePlanetId, int level, int branchIndex, TeamManager.Team team = TeamManager.Team.None)
        {
            string cid = GetChassisIdForUpgradeLadderSlot(ship, storePlanetId, level, branchIndex);
            return string.IsNullOrEmpty(cid) ? null : GetMenuPreviewSpriteForChassisId(cid, team);
        }

        public int GetPurchaseGemCostForUpgradeSlot(Starship ship, int storePlanetId, int level, int branchIndex)
        {
            string cid = GetChassisIdForUpgradeLadderSlot(ship, storePlanetId, level, branchIndex);
            return string.IsNullOrEmpty(cid) ? 0 : GetPurchaseGemCostForChassisId(cid, level);
        }

        public bool CanPurchaseShipLevelUpgrade(Starship ship, Planet storePlanet, out int nextLevel, out float cost, out string chassisId)
        {
            // --- CanPurchaseShipLevelUpgrade ---
            nextLevel = 0;
            cost = 0f;
            chassisId = null;
            if (ship == null || storePlanet == null)
                return false;
            if (ship.ShipLevel >= 7)
                return false;

            HomePlanet homePlanet = FindHomePlanetForTeam(ship.ShipTeam);
            if (homePlanet == null)
                return false;

            int homeLevel = homePlanet.HomePlanetLevel;
            nextLevel = ship.ShipLevel + 1;
            if (nextLevel < 7 && nextLevel > homeLevel)
                return false;
            if (nextLevel == 7)
            {
                // Live ghost bank, not the moon combat reservoir. A level-6 world
                // with a partial bar (or gems just expelled by moon damage) stays closed.
                if (!EcsGameBridge.TryGetPlanetStateByPlanetId(storePlanet.PlanetId, out var planetBank)
                    || !EcsGameBridge.IsPlanetMegaGemBankUnlocked(
                        storePlanet.PlanetId, planetBank.PlanetLevel, planetBank.CurrentGems))
                    return false;
            }

            bool isHome = storePlanet is HomePlanet hp && hp.AssignedTeam == ship.ShipTeam;
            bool isCaptured = !isHome && storePlanet.TeamOwnership == ship.ShipTeam;
            if (!isHome && !isCaptured)
                return false;

            // Planets cap at level 6; L7 Titans use the full planet-gem gate above, not planet level 7.
            if (nextLevel < 7 && nextLevel > storePlanet.PlanetLevel)
                return false;

            int storePlanetId = storePlanet.PlanetId;
            var targets = new List<int>(4);
            UpgradeTree.GetNextLevelBranchTargets(ship.ShipLevel, ship.BranchIndex, targets);
            for (int i = 0; i < targets.Count; i++)
            {
                chassisId = GetChassisIdForUpgradeLadderSlot(ship, storePlanetId, nextLevel, targets[i]);
                if (!string.IsNullOrEmpty(chassisId))
                    break;
            }

            if (string.IsNullOrEmpty(chassisId))
                return false;

            cost = GetPurchaseGemCostForChassisId(chassisId, nextLevel);
            return true;
        }

        /// <summary>
        /// True when this docked moon's hull at the player's current ladder slot is a
        /// different chassis (another family's L3). Levels 1–6 still require home and
        /// store planet level, and the move is free. A Titan uses
        /// <see cref="CanSwapTitanAtSameTreeSlot"/> instead — same tree slot, also free.
        /// </summary>
        public bool CanSwapShipAtSameTreeSlot(
            Starship ship, Planet storePlanet, int targetLevel, int targetBranchIndex, out string chassisId)
        {
            chassisId = null;
            if (ship == null || storePlanet == null)
                return false;
            if (targetLevel != ship.ShipLevel || targetBranchIndex != ship.BranchIndex)
                return false;

            HomePlanet homePlanet = FindHomePlanetForTeam(ship.ShipTeam);
            if (homePlanet == null)
                return false;

            bool isHome = storePlanet is HomePlanet hp && hp.AssignedTeam == ship.ShipTeam;
            bool isCaptured = !isHome && storePlanet.TeamOwnership == ship.ShipTeam;
            if (!isHome && !isCaptured)
                return false;

            // --- Titans use the same-slot Titan swap, not this family-hull move ---
            // [TITAN-ORBIT] Planets cap at 6, so this level check would block every
            // Titan. Same-slot Titan swaps go through CanSwapTitanAtSameTreeSlot.
            if (targetLevel >= 7)
                return false;

            if (targetLevel > homePlanet.HomePlanetLevel)
                return false;
            // [TITAN-ORBIT] The moon must be able to sell this hull. A level-6 ship
            // on a level-3 moon cannot swap onto that moon's level-6 family card.
            if (!OwnedShipLadder.PlanetOffersHullLevel(targetLevel, storePlanet.PlanetLevel))
                return false;

            chassisId = GetChassisIdForUpgradeLadderSlot(ship, storePlanet.PlanetId, targetLevel, targetBranchIndex);
            if (string.IsNullOrEmpty(chassisId))
                return false;

            string current = ship.CurrentChassisId;
            return string.IsNullOrEmpty(current)
                || !string.Equals(chassisId, current, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when this player already flies a Titan and this moon is selling a
        /// different hull in that same upgrade-tree slot. Slot 1 swaps to slot 1
        /// only. The other two Titan branches stay locked — a Titan is not rebought
        /// across branches. The moon's gem bank does not have to be full; that gate
        /// is only the first Titan (<see cref="CanPurchaseShipLevelUpgrade"/>).
        /// The server releases the old bay. The move spends no gems.
        /// </summary>
        /// <param name="ship">Local hull. Level 7 means they already fly a Titan.</param>
        /// <param name="storePlanet">Moon whose upgrade tree is open.</param>
        /// <param name="targetLevel">Tree level of the card. Titans are 7.</param>
        /// <param name="targetBranchIndex">Titan slot 0, 1, or 2.</param>
        /// <param name="chassisId">That slot's <c>MEGA_###</c> id when this returns true.</param>
        public bool CanSwapTitanAtSameTreeSlot(
            Starship ship, Planet storePlanet, int targetLevel, int targetBranchIndex, out string chassisId)
        {
            chassisId = null;
            if (ship == null || storePlanet == null)
                return false;
            // Menus treat ship level 7 as "already flying a Titan". The server
            // checks MegaShipState.IsMega, which is the same state.
            if (!MegaShipPlanetLogic.IsSameSlotTitanSwap(
                    ship.ShipLevel >= 7, ship.BranchIndex, targetLevel, targetBranchIndex))
                return false;

            bool isHome = storePlanet is HomePlanet hp && hp.AssignedTeam == ship.ShipTeam;
            bool isCaptured = !isHome && storePlanet.TeamOwnership == ship.ShipTeam;
            if (!isHome && !isCaptured)
                return false;

            chassisId = GetChassisIdForUpgradeLadderSlot(
                ship, storePlanet.PlanetId, targetLevel, targetBranchIndex);
            if (string.IsNullOrEmpty(chassisId))
                return false;

            string current = ship.CurrentChassisId;
            return string.IsNullOrEmpty(current)
                || !string.Equals(chassisId, current, StringComparison.OrdinalIgnoreCase);
        }

        public void PurchaseShipLevelUpgradeServerRpc(ulong planetNetworkId, ulong shipNetworkId, int targetBranchIndex)
        {
            // --- PurchaseShipLevelUpgradeServerRpc ---
            int storePlanetId = OrbitStationEcsContext.StorePlanetId;
            if (storePlanetId <= 0)
                return;

            int targetLevel = OrbitStationEcsContext.ShipLevel + 1;
            MoonOrbitRpcClient.PurchaseShipUpgrade(storePlanetId, targetLevel, targetBranchIndex);
            MoonOrbitRpcClient.RequestContributedGems(OrbitStationEcsContext.HomePlanetId);
        }

        public void SwapShipAtSameTreeSlotServerRpc(
            ulong planetNetworkId, ulong shipNetworkId, int targetLevel, int targetBranchIndex)
        {
            int storePlanetId = OrbitStationEcsContext.StorePlanetId;
            if (storePlanetId <= 0)
                return;
            MoonOrbitRpcClient.PurchaseShipUpgrade(storePlanetId, targetLevel, targetBranchIndex);
            MoonOrbitRpcClient.RequestContributedGems(OrbitStationEcsContext.HomePlanetId);
        }

        public void RequestDebugSelectUpgradeTreeNode(ulong planetNetworkId, ulong shipNetworkId, int nodeLevel, int targetBranchIndex)
        {
            PurchaseShipLevelUpgradeServerRpc(planetNetworkId, shipNetworkId, targetBranchIndex);
        }

        /// <summary>
        /// Card-spin tier at a moon store: <c>min(ship, docked planet)</c>.
        /// [TITAN-ORBIT] Same limiter as drones and components — a high-level ship on a
        /// low-level moon only rolls that planet's card tier.
        /// </summary>
        /// <param name="shipLevel">Current ship chassis tier.</param>
        /// <param name="storePlanetLevel">Level of the planet whose moon is hosting the store.</param>
        public static int GetSpinCardTier(int shipLevel, int storePlanetLevel)
        {
            // --- Limiting tier ---
            // [TITAN-ORBIT] Delegates to StoreItemData so card spins stay in lockstep with drone buys.
            return StoreItemData.GetStorePurchaseLevel(shipLevel, storePlanetLevel);
        }

        public float GetCardSpinCost(int spinCardTier)
        {
            int gemLevel = Mathf.Clamp(Mathf.Max(1, spinCardTier), 1, 24);
            return Mathf.Max(15f, 20f * gemLevel * gemLevel);
        }

        public int GetCardPoolCountForSpin(
            Starship ship, int spinCardTier, int homePlanetLevel, bool isHomeStore, int storePlanetId, TeamManager.Team team)
        {
            return GetCardPoolForSpin(ship, spinCardTier, homePlanetLevel, isHomeStore, storePlanetId, team).Count;
        }

        /// <summary>
        /// Cards that can appear on a paid spin. <paramref name="spinCardTier"/> is
        /// <see cref="GetSpinCardTier"/> (min of ship and the docked planet).
        /// <paramref name="homePlanetLevel"/> still gates <see cref="CardData.minHomePlanetLevel"/>
        /// (career unlock on the team's home world).
        /// </summary>
        public List<CardData> GetCardPoolForSpin(
            Starship ship, int spinCardTier, int homePlanetLevel, bool isHomeStore, int storePlanetId, TeamManager.Team team)
        {
            var pool = new List<CardData>();
            var family = GetShipFamilyForShip(ship);
            if (family == null)
                return pool;

            // --- Filter family deck to this spin tier ---
            int tier = Mathf.Max(1, spinCardTier);
            foreach (var card in family.GetUpgradeCards())
            {
                if (card == null || Mathf.Max(1, card.cardLevel) != tier)
                    continue;
                if (homePlanetLevel < card.minHomePlanetLevel)
                    continue;
                pool.Add(card);
            }

            return pool;
        }

        public string GetClientSpinOfferCardId(int index) => MoonOrbitClientState.GetSpinOfferCardId(index);

        public CardData GetCardByIdForShip(Starship ship, string cardId)
        {
            // --- GetCardByIdForShip ---
            if (string.IsNullOrEmpty(cardId))
                return null;

            var family = GetShipFamilyForShip(ship);
            if (family != null)
            {
                var fromFamily = ShipStatApplyLogic.FindCardInFamily(family, cardId);
                if (fromFamily != null)
                    return fromFamily;
            }

            return ShipStatApplyLogic.FindCardAnywhere(cardId);
        }

        public void CardSpinServerRpc(ulong planetNetworkId, ulong shipNetworkId)
        {
            // --- CardSpinServerRpc ---
            int storePlanetId = OrbitStationEcsContext.StorePlanetId;
            if (storePlanetId <= 0)
                return;

            MoonOrbitRpcClient.CardSpin(storePlanetId);
            MoonOrbitRpcClient.RequestContributedGems(OrbitStationEcsContext.HomePlanetId);
        }

        public void PurchaseCardServerRpc(ulong planetNetworkId, ulong shipNetworkId, string cardId)
        {
            // --- PurchaseCardServerRpc ---
            int storePlanetId = OrbitStationEcsContext.StorePlanetId;
            if (storePlanetId <= 0 || string.IsNullOrEmpty(cardId))
                return;

            MoonOrbitRpcClient.TakeSpinCard(storePlanetId, cardId);
        }

        public void PurchaseChassisServerRpc(ulong planetNetworkId, ulong shipNetworkId, string chassisId, int tierLevel)
        {
            Debug.LogWarning("[CardShopSystem] Chassis purchase via legacy RPC is not wired to ECS yet.");
        }

        static HomePlanet FindHomePlanetForTeam(TeamManager.Team team)
        {
            // --- FindHomePlanetForTeam ---
            foreach (var home in HomePlanet.AllHomePlanets)
            {
                if (home != null && home.AssignedTeam == team)
                    return home;
            }

            return null;
        }
    }
}
