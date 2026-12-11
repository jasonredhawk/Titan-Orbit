using System.Collections.Generic;
using TitanOrbit;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Entities;
using TitanOrbit.Game;
using TitanOrbit.Systems;
using TitanOrbit.UI;
using Unity.Entities;
using UnityEngine;

namespace TitanOrbit.Entities
{
    /// <summary>
    /// Lightweight MonoBehaviour adapter that mirrors local ship ECS state into the legacy <c>Starship</c> API
    /// expected by <see cref="OrbitStationUI"/>. Lives in a DontDestroyOnLoad "OrbitStationShipView" object —
    /// not a networked ghost. Refreshed via <see cref="SyncFromEcs"/> when the orbit station opens.
    /// </summary>
    public class Starship : MonoBehaviour
    {
        const ulong FakeNetworkObjectId = 1;

        public TeamManager.Team ShipTeam { get; set; } = TeamManager.Team.None;
        public int ShipLevel { get; set; } = 1;
        public int BranchIndex { get; set; }

        /// <summary>
        /// L1–L6 cards this player can swap to for free. Resolved for the menu
        /// (a Titan uses the parked hull so those cards still show Free).
        /// </summary>
        public uint OwnedLadderMask { get; private set; } = OwnedShipLadder.StarterMask;
        public string CurrentChassisId { get; set; }
        public bool GemMoonDocked { get; set; }
        public bool WantToDepositGems { get; private set; }
        public ulong NetworkObjectId => FakeNetworkObjectId;
        public ShipData CurrentShipData { get; set; }

        /// <summary>
        /// Ghosted rewarded extra slots for this match (0 or 1).
        /// SlotCount includes this so store buy gates match the server.
        /// </summary>
        public int LoadoutBonusSlots { get; set; }

        /// <summary>
        /// Server's filled-slot count from <see cref="ShipLoadoutState.OccupiedSlotCount"/>,
        /// or -1 when that ghost field has not been published yet.
        /// The buy button uses this so a death clear frees the slot even when the
        /// predicted equipment buffer still has the old gear.
        /// </summary>
        public int AuthoritativeOccupiedSlots { get; private set; } = -1;

        public int SlotCount => ShipLoadoutCapacity.GetCap(ShipLevel, LoadoutBonusSlots);
        public int EquipmentSlotCount => SlotCount;
        /// <summary>Cards + gear share one LOADOUT pool capped at ship level.</summary>
        /// <summary>
        /// Cards plus living gear. Destroyed drones (0 HP) are omitted from
        /// <see cref="EquippedEquipment"/>, so an empty menu row is a free slot.
        /// When the server has published a count, that wins over these lists.
        /// </summary>
        public int LoadoutUsedCount =>
            AuthoritativeOccupiedSlots >= 0
                ? AuthoritativeOccupiedSlots
                : (EquippedCards != null ? EquippedCards.Count : 0)
                  + (EquippedEquipment != null ? EquippedEquipment.Count : 0);
        public bool HasEmptyLoadoutSlot => LoadoutUsedCount < SlotCount;
        public bool HasEmptySlot => HasEmptyLoadoutSlot;
        public bool HasEmptyEquipmentSlot => HasEmptyLoadoutSlot;

        public List<CardData> EquippedCards { get; } = new List<CardData>();
        public List<EquippedEquipmentEntry> EquippedEquipment { get; } = new List<EquippedEquipmentEntry>();

        /// <summary>Last loadout fingerprint — skip buffer rebuild when equipment/cards unchanged.</summary>
        int _lastLoadoutFingerprint = int.MinValue;

        /// <summary>
        /// Stand-in fingerprint while the server says the loadout is empty but this
        /// client's buffer still has the old rows. Not a real equipment hash.
        /// </summary>
        const int HiddenStaleLoadoutFingerprint = unchecked((int)0xA11E0000);

        /// <summary>
        /// Last equipped-loadout hash from <see cref="SyncLoadoutBuffers"/>.
        /// The orbit menu compares this so a gem tick does not rebuild every ship card.
        /// </summary>
        public int LoadoutFingerprint => _lastLoadoutFingerprint;

        /// <summary>
        /// Cached <c>Resources/PlanetShipFamilyConfig</c>. SyncFromEcs used to
        /// <see cref="Resources.Load{T}(string)"/> every refresh (including every Orbit Menu
        /// frame) — Unity caches the asset, but the lookup still showed up on the dock hitch.
        /// </summary>
        static PlanetShipFamilyConfig s_familyConfig;

        /// <summary>Singleton accessor — finds existing view or creates the DontDestroyOnLoad adapter.</summary>
        public static Starship GetOrCreate()
        {
            // --- Compute value ---
            var existing = FindFirstObjectByType<Starship>();
            if (existing != null)
                return existing;

            var go = new GameObject("OrbitStationShipView");
            DontDestroyOnLoad(go);
            return go.AddComponent<Starship>();
        }

        /// <summary>
        /// Pulls team, level, branch, moon-dock, deposit intent, chassis id, and equipment buffers from ECS.
        /// Called by orbit station UI each refresh frame.
        /// Local Host reads the server ship. A buy writes that world immediately, and the
        /// client ghost still has the old level, so the green chip stayed on a hull the
        /// server had already sold and the next click was rejected.
        /// </summary>
        public void SyncFromEcs(int storePlanetId)
        {
            // --- SyncFromEcs ---
            if (TryCopyLocalHostServerShip(storePlanetId))
                return;

            if (!EcsGameBridge.TryGetLocalShipState(out var ship))
                return;

            bool hasMega = EcsGameBridge.TryGetLocalMegaShipState(out MegaShipState mega);
            ApplyMenuShip(storePlanetId, ship, mega, hasMega);
            SyncLoadoutBuffers();
        }

        /// <summary>
        /// Copies the authoritative server hull into this menu adapter.
        /// False when this process is not the local host or the server ship is missing,
        /// so the caller falls back to the client ghost.
        /// </summary>
        bool TryCopyLocalHostServerShip(int storePlanetId)
        {
            if (!EcsGameBridge.IsLocalHost())
                return false;

            World server = EcsGameBridge.ServerWorld;
            if (server == null || !server.IsCreated)
                return false;
            if (!EcsGameBridge.TryGetLocalShipEntityOnWorld(server, out Entity shipEntity))
                return false;

            EntityManager em = server.EntityManager;
            if (!em.HasComponent<ShipState>(shipEntity))
                return false;

            ShipState ship = em.GetComponentData<ShipState>(shipEntity);
            bool hasMega = em.HasComponent<MegaShipState>(shipEntity);
            MegaShipState mega = hasMega ? em.GetComponentData<MegaShipState>(shipEntity) : default;
            ApplyMenuShip(storePlanetId, ship, mega, hasMega);
            SyncLoadoutFromEntity(em, shipEntity);
            return true;
        }

        /// <summary>
        /// Writes hull identity onto this adapter from a <see cref="ShipState"/> already read.
        /// <paramref name="hasMega"/> is the server or ghost <see cref="MegaShipState"/>, not a second query.
        /// </summary>
        void ApplyMenuShip(int storePlanetId, ShipState ship, MegaShipState mega, bool hasMega)
        {
            ShipTeam = TeamManager.FromTeamId(ship.Team);
            ShipLevel = Mathf.Max(1, ship.ShipLevel);
            // [NETCODE] ShipState.BranchIndex is the authoritative ghosted upgrade-tree branch.
            // Loadout.BranchIndex alone used to leave the tree highlighting branch 0 while the
            // correct hull (ShipState branch) was already on screen after a purchase.
            BranchIndex = Mathf.Max(0, ship.BranchIndex);
            bool flyingMega = hasMega && mega.IsMega;
            OwnedLadderMask = OwnedShipLadder.ResolveMenuMask(
                ship.OwnedLadderMask,
                ShipLevel,
                BranchIndex,
                flyingMega,
                flyingMega ? mega.PreviousLevel : 0,
                flyingMega ? mega.PreviousBranch : 0);

            if (EcsGameBridge.TryGetLocalShipMoonDockState(out var moonDock))
                GemMoonDocked = moonDock.MoonPlanetId != 0
                    && moonDock.LandingProgress >= GemEconomyConstants.MoonLandingCompleteThreshold;

            if (EcsGameBridge.TryGetLocalShipInput(out var input))
                WantToDepositGems = input.WantDepositGems;

            if (EcsGameBridge.TryGetLocalShipDepositIntent(out bool depositIntent))
                WantToDepositGems = depositIntent;

            ResolveChassisId(storePlanetId, ship, mega, hasMega);
        }

        /// <summary>
        /// Resolves <see cref="CurrentChassisId"/> from the ship's family + ladder slot.
        /// Uses <see cref="ShipState.ShipFamilyConfigIndex"/> (not the store planet) so the "current hull"
        /// identity stays correct while browsing another family's tree at a captured moon.
        /// The <see cref="ShipState"/> is the one <see cref="SyncFromEcs"/> already chose
        /// (server world on a local host) so this does not read a stale client ghost.
        /// </summary>
        void ResolveChassisId(int storePlanetId, ShipState ship, MegaShipState mega, bool hasMega)
        {
            // --- Resolve value ---
            CurrentChassisId = null;

            // MEGA hulls are not family ladder chassis — use the catalog index.
            if (hasMega && mega.IsMega)
            {
                CurrentChassisId = MegaShipCatalog.FormatChassisId(mega.CatalogIndex);
                return;
            }

            // [UNITY] Resources.Load is cached on the asset, but we keep our own static
            // so SyncFromEcs (every Orbit Menu refresh) does not keep hashing the path.
            var config = s_familyConfig;
            if (config == null)
            {
                config = Resources.Load<PlanetShipFamilyConfig>("PlanetShipFamilyConfig");
                s_familyConfig = config;
            }

            if (config == null)
                return;

            // Ship's owned family (0 = AstroEagle until a captured-planet purchase).
            int familyIndex = ship.ShipFamilyConfigIndex;

            bool isHomeFamily = familyIndex == PlanetShipFamilyAssignment.HomeFamilyConfigIndex;
            // The world this hull was bought on — not the store the menu is browsing.
            // Zero falls back to the team capital for a home-family ship that has
            // not been stamped yet (spawn writes the team number).
            int treePlanetId = ship.UpgradeTreePlanetId;
            if (treePlanetId <= 0 && isHomeFamily && ship.Team != TeamId.None)
                treePlanetId = (int)ship.Team;

            // storePlanetId is the world the menu is browsing. The flown hull
            // stays on treePlanetId so another moon's tree does not rename this ship.
            CurrentChassisId = config.GetChassisIdForLadderSlot(
                treePlanetId, ShipLevel, BranchIndex, isHomeFamily, familyIndex);
        }

        /// <summary>
        /// Copies equipped equipment + card buffers from ECS into legacy lists for orbit UI.
        /// Local Host reads ServerWorld so purchases applied directly there show immediately
        /// (ghost buffer replication can lag one snapshot behind the menu refresh).
        /// Skips rebuild when the equipment fingerprint is unchanged (avoids lag while menu is open).
        /// </summary>
        void SyncLoadoutBuffers()
        {
            // --- SyncLoadoutBuffers ---
            // [TITAN-ORBIT] Prefer authoritative ServerWorld on Local Host for store inventory.
            World world = null;
            if (EcsGameBridge.IsLocalHost() &&
                EcsGameBridge.ServerWorld != null &&
                EcsGameBridge.ServerWorld.IsCreated)
            {
                world = EcsGameBridge.ServerWorld;
            }
            else
            {
                world = EcsGameBridge.GetVisualizationWorld();
            }

            if (world == null || !world.IsCreated)
                return;

            if (!EcsGameBridge.TryGetLocalShipEntityOnWorld(world, out var shipEntity))
                return;

            SyncLoadoutFromEntity(world.EntityManager, shipEntity);
        }

        /// <summary>
        /// Copies equipment buffers from a ship entity already resolved.
        /// Local Host passes the server entity so this does not query the ship set again.
        /// </summary>
        void SyncLoadoutFromEntity(EntityManager em, Entity shipEntity)
        {
            if (shipEntity == Entity.Null || !em.Exists(shipEntity))
                return;

            // Bonus slot is capacity, not an equipped item — refresh it every sync so the
            // locked +1 row disappears as soon as the ghost arrives (even if fingerprint
            // early-out used to skip this method before bonus was part of the hash).
            if (em.HasComponent<ShipLoadoutState>(shipEntity))
            {
                var loadoutState = em.GetComponentData<ShipLoadoutState>(shipEntity);
                LoadoutBonusSlots = loadoutState.LoadoutBonusSlots;
                // 0 until the server publisher has run. Until then the lists below are the gate.
                AuthoritativeOccupiedSlots = loadoutState.OccupancyValid != 0
                    ? loadoutState.OccupiedSlotCount
                    : -1;
            }
            else
            {
                LoadoutBonusSlots = 0;
                AuthoritativeOccupiedSlots = -1;
            }

            // [NETCODE] Death forfeit sets the ghosted count to 0 before this client's
            // predicted buffer shrinks. Copying that buffer would paint the old drones
            // back into the menu and the buy button would stay off. Trust the count
            // and show an empty loadout. While the buffer still has those rows, pin
            // one fingerprint the slot poll has not seen, so the widgets rebuild once
            // as empty and do not flip back to the old gear hash on the next frame.
            if (AuthoritativeOccupiedSlots == 0)
            {
                EquippedCards.Clear();
                EquippedEquipment.Clear();
                bool bufferStillHoldsRows = ShipLoadoutOccupancy.Count(em, shipEntity) > 0;
                _lastLoadoutFingerprint = bufferStillHoldsRows
                    ? HiddenStaleLoadoutFingerprint
                    : ShipStatApplyLogic.ComputeEquippedLoadoutFingerprint(em, shipEntity);
                return;
            }

            int fingerprint = ShipStatApplyLogic.ComputeEquippedLoadoutFingerprint(em, shipEntity);
            if (fingerprint == _lastLoadoutFingerprint)
                return;

            _lastLoadoutFingerprint = fingerprint;
            EquippedCards.Clear();
            EquippedEquipment.Clear();

            // --- Equipment (drones / rockets / mines / ship components) ---
            if (em.HasBuffer<EquippedEquipmentElement>(shipEntity))
            {
                var buffer = em.GetBuffer<EquippedEquipmentElement>(shipEntity);
                for (int i = 0; i < buffer.Length; i++)
                {
                    var e = buffer[i];
                    // [TITAN-ORBIT] A fighter killed by turrets stays in the ghost buffer at
                    // 0 HP until the server strips it. The swarm already hides that mesh.
                    // Counting it here kept the store buy button off while the slot read Empty.
                    if (StoreItemData.IsDrone((StoreItemType)e.ItemType) && e.RemainingCharges <= 0)
                        continue;

                    EquippedEquipment.Add(new EquippedEquipmentEntry
                    {
                        itemType = e.ItemType,
                        componentId = e.ComponentId.ToString(),
                        remainingCharges = e.RemainingCharges,
                        itemLevel = e.ItemLevel,
                        stampedBulletBankPlusOne = e.StampedBulletBankPlusOne,
                        // [TITAN-ORBIT] World the row was bought at. 0 on older ghosts.
                        sourcePlanetId = e.SourcePlanetId,
                        // Fleet roll travels with the part, not with the hull's family.
                        sourceFamilyConfigIndex = e.SourceFamilyConfigIndex,
                        bufferIndex = i,
                    });
                }
            }

            // --- Upgrade cards ---
            if (em.HasBuffer<EquippedCardElement>(shipEntity))
            {
                var cards = em.GetBuffer<EquippedCardElement>(shipEntity);
                for (int i = 0; i < cards.Length; i++)
                {
                    string cardId = cards[i].CardId.ToString();
                    if (string.IsNullOrWhiteSpace(cardId))
                        continue;

                    CardData card = null;
                    if (CardShopSystem.Instance != null)
                        card = CardShopSystem.Instance.GetCardByIdForShip(this, cardId);
                    if (card == null)
                        card = ShipStatApplyLogic.FindCardAnywhere(cardId);
                    if (card != null)
                        EquippedCards.Add(card);
                }
            }
        }

        /// <summary>Forces next SyncLoadoutBuffers to rebuild lists (after purchase / remove).</summary>
        public void InvalidateLoadoutCache() => _lastLoadoutFingerprint = int.MinValue;

        /// <summary>Returns true when a ship component id is already in the equipped equipment buffer.</summary>
        public bool HasComponentEquipped(string componentId)
        {
            // --- HasComponentEquipped ---
            if (string.IsNullOrWhiteSpace(componentId))
                return false;

            for (int i = 0; i < EquippedEquipment.Count; i++)
            {
                var e = EquippedEquipment[i];
                if (e.IsShipComponent && string.Equals(e.ComponentId, componentId, System.StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>Forwards gem-deposit intent to server via <see cref="MoonOrbitRpcClient"/>.</summary>
        public void SetWantToDepositGemsServerRpc(bool wantDeposit)
        {
            WantToDepositGems = wantDeposit;
            MoonOrbitRpcClient.SetWantDepositGems(wantDeposit);
        }

        /// <summary>Requests server removal of an equipped upgrade card (free discard).</summary>
        public void RemoveCardServerRpc(int slotIndex)
        {
            MoonOrbitRpcClient.RemoveEquippedCard(slotIndex);
        }

        /// <summary>Requests server removal of an equipped store item / component (free discard).</summary>
        public void RemoveEquipmentServerRpc(int slotIndex)
        {
            MoonOrbitRpcClient.RemoveEquippedEquipment(slotIndex);
        }

        /// <summary>
        /// [LEGACY] Component placement editor — not wired to ECS yet (buy uses default placement).
        /// </summary>
        public void UpdateEquippedComponentPlacementServerRpc(
            int slotIndex,
            float localPosX,
            float localPosY,
            float localPosZ,
            float localRotX,
            float localRotY,
            float localRotZ) { }
    }
}
