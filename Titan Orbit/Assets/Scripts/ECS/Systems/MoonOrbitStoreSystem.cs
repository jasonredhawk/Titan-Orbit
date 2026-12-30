using System;
using System.Collections.Generic;
using TitanOrbit;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Transforms;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Server RPC handlers for moon orbit store: contributed gem balance queries, deposit intent,
    /// ship level upgrades, drones/support items, extra components, card spin/take, loadout remove,
    /// and the match-only rewarded +1 loadout slot. Free players (no Orbit Unlocked
    /// purchase) may buy ships, gear, and cards only at their team home. Any other
    /// planet stays locked until <see cref="UnlockPlanetStoreCommand"/> records that
    /// planet for this connection. The list dies with the match.
    /// Validates team, planet id, and contributed gem balances before mutating ship/planet state.
    /// [TITAN-ORBIT] Drones, extra components, and card spins sell at
    /// <c>min(ship level, docked planet level)</c> — a high-level ship on a low-level moon
    /// cannot buy max-tier gear there. GameManager debug toggles
    /// (<see cref="TitanOrbitDebugFlags.FreeShipUpgradeTree"/>,
    /// <see cref="TitanOrbitDebugFlags.FreeGear"/>,
    /// <see cref="TitanOrbitDebugFlags.FreeCards"/>) skip gem debits for local Editor testing.
    /// Local Host also calls the public <c>Try*ForNetworkId</c> helpers directly (SendRpc on
    /// ServerWorld never becomes <see cref="ReceiveRpcCommandRequest"/>).
    /// Paired with <see cref="MoonOrbitRpcClientSystem"/> on the client.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    public partial struct MoonOrbitStoreSystem : ISystem
    {
        /// <summary>
        /// [TITAN-ORBIT] Server-only pending card spin offers keyed by GhostOwner.NetworkId.
        /// Client never trusts this — take-card RPCs must match these ids.
        /// </summary>
        static readonly Dictionary<int, PendingCardSpinOffer> s_pendingCardSpins =
            new Dictionary<int, PendingCardSpinOffer>();

        /// <summary>Three stable card ids waiting for the player to pick one after a paid spin.</summary>
        sealed class PendingCardSpinOffer
        {
            public string[] CardIds = new string[3];
        }

        public void OnUpdate(ref SystemState state)
        {
            var ecb = new EntityCommandBuffer(Allocator.Temp);

            // Before the RPC queries. The first balance read of the match creates the
            // player gem ledger; doing that inside the foreach is a structural change.
            ContributedGemsLogic.GetOrCreateLedger(state.EntityManager);

            // --- Contributed gems balance query ---
            foreach (var (cmd, req, entity) in SystemAPI
                         .Query<RefRO<RequestContributedGemsCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                int networkId = GetSenderNetworkId(state.EntityManager, req.ValueRO.SourceConnection);
                float amount = GetContributedGemsForTeam(state.EntityManager, networkId, cmd.ValueRO.HomePlanetId);
                SendContributedGemsResult(ref ecb, req.ValueRO.SourceConnection, amount);
                ecb.DestroyEntity(entity);
            }

            // --- Deposit toggle RPC (orbit station UI) ---
            foreach (var (cmd, req, entity) in SystemAPI
                         .Query<RefRO<SetWantDepositGemsCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                int networkId = GetSenderNetworkId(state.EntityManager, req.ValueRO.SourceConnection);
                if (TryGetOwnedShip(state.EntityManager, networkId, out var shipEntity))
                {
                    var input = state.EntityManager.GetComponentData<ShipInput>(shipEntity);
                    input.WantDepositGems = cmd.ValueRO.WantDeposit;
                    state.EntityManager.SetComponentData(shipEntity, input);

                    if (state.EntityManager.HasComponent<ShipDepositIntent>(shipEntity))
                    {
                        state.EntityManager.SetComponentData(shipEntity, new ShipDepositIntent
                        {
                            WantDepositGems = cmd.ValueRO.WantDeposit,
                        });
                    }
                    else
                    {
                        state.EntityManager.AddComponentData(shipEntity, new ShipDepositIntent
                        {
                            WantDepositGems = cmd.ValueRO.WantDeposit,
                        });
                    }
                }

                ecb.DestroyEntity(entity);
            }

            // --- Damage vs Heal toggle (orbit station UI) ---
            foreach (var (cmd, req, entity) in SystemAPI
                         .Query<RefRO<SetHealingBulletsCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                int networkId = GetSenderNetworkId(state.EntityManager, req.ValueRO.SourceConnection);
                TrySetHealingBulletsForNetworkId(state.EntityManager, networkId, cmd.ValueRO.HealingActive);
                ecb.DestroyEntity(entity);
            }

            // --- One ad unlocks this planet's store for the rest of the match ---
            // Runs before purchases in this tick. A click that retries the unlock
            // and then buys must not be rejected because the buy RPC was handled first.
            foreach (var (cmd, req, entity) in SystemAPI
                         .Query<RefRO<UnlockPlanetStoreCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                int networkId = GetSenderNetworkId(state.EntityManager, req.ValueRO.SourceConnection);
                TryUnlockPlanetStoreForNetworkId(
                    state.EntityManager,
                    networkId,
                    cmd.ValueRO.PlanetId,
                    out _);
                ecb.DestroyEntity(entity);
            }

            // --- Ship level / branch upgrade purchase ---
            foreach (var (cmd, req, entity) in SystemAPI
                         .Query<RefRO<PurchaseShipUpgradeCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                int networkId = GetSenderNetworkId(state.EntityManager, req.ValueRO.SourceConnection);
                bool ok = TryPurchaseShipUpgradeForNetworkId(
                    state.EntityManager,
                    networkId,
                    cmd.ValueRO.StorePlanetId,
                    cmd.ValueRO.TargetLevel,
                    cmd.ValueRO.TargetBranchIndex,
                    out var message);
                SendStoreResult(ref ecb, req.ValueRO.SourceConnection, ok, message);
                ecb.DestroyEntity(entity);
            }

            // --- Equipment / consumable store purchase (drones, rockets, mines) ---
            foreach (var (cmd, req, entity) in SystemAPI
                         .Query<RefRO<PurchaseStoreItemCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                int networkId = GetSenderNetworkId(state.EntityManager, req.ValueRO.SourceConnection);
                bool ok = TryPurchaseStoreItemForNetworkId(
                    state.EntityManager,
                    networkId,
                    cmd.ValueRO.HomePlanetId,
                    cmd.ValueRO.ItemType,
                    out var message);
                SendStoreResult(ref ecb, req.ValueRO.SourceConnection, ok, message);
                ecb.DestroyEntity(entity);
            }

            // --- Extra ship-family component purchase ---
            foreach (var (cmd, req, entity) in SystemAPI
                         .Query<RefRO<PurchaseStoreComponentCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                int networkId = GetSenderNetworkId(state.EntityManager, req.ValueRO.SourceConnection);
                bool ok = TryPurchaseStoreComponentForNetworkId(
                    state.EntityManager,
                    networkId,
                    cmd.ValueRO.HomePlanetId,
                    cmd.ValueRO.ComponentId.ToString(),
                    out var message);
                SendStoreResult(ref ecb, req.ValueRO.SourceConnection, ok, message);
                ecb.DestroyEntity(entity);
            }

            // --- Card spin (pay + roll three offers) ---
            foreach (var (cmd, req, entity) in SystemAPI
                         .Query<RefRO<CardSpinCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                int networkId = GetSenderNetworkId(state.EntityManager, req.ValueRO.SourceConnection);
                bool ok = TryCardSpinForNetworkId(
                    state.EntityManager,
                    networkId,
                    cmd.ValueRO.StorePlanetId,
                    out var offer0,
                    out var offer1,
                    out var offer2,
                    out var message);
                SendCardSpinOffer(ref ecb, req.ValueRO.SourceConnection, ok, offer0, offer1, offer2);
                if (!ok)
                    SendStoreResult(ref ecb, req.ValueRO.SourceConnection, false, message);
                ecb.DestroyEntity(entity);
            }

            // --- Take one card from the current spin offer ---
            foreach (var (cmd, req, entity) in SystemAPI
                         .Query<RefRO<TakeSpinCardCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                int networkId = GetSenderNetworkId(state.EntityManager, req.ValueRO.SourceConnection);
                bool ok = TryTakeSpinCardForNetworkId(
                    state.EntityManager,
                    networkId,
                    cmd.ValueRO.StorePlanetId,
                    cmd.ValueRO.CardId.ToString(),
                    out var message);
                SendStoreResult(ref ecb, req.ValueRO.SourceConnection, ok, message);
                if (ok)
                    SendCardSpinOffer(ref ecb, req.ValueRO.SourceConnection, false, default, default, default);
                ecb.DestroyEntity(entity);
            }

            // --- Remove equipped card ---
            foreach (var (cmd, req, entity) in SystemAPI
                         .Query<RefRO<RemoveEquippedCardCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                int networkId = GetSenderNetworkId(state.EntityManager, req.ValueRO.SourceConnection);
                bool ok = TryRemoveEquippedCardForNetworkId(
                    state.EntityManager, networkId, cmd.ValueRO.SlotIndex, out var message);
                SendStoreResult(ref ecb, req.ValueRO.SourceConnection, ok, message);
                ecb.DestroyEntity(entity);
            }

            // --- Sell equipped equipment / component (half purchase price) ---
            foreach (var (cmd, req, entity) in SystemAPI
                         .Query<RefRO<RemoveEquippedEquipmentCommand>, RefRO<ReceiveRpcCommandRequest>>()
                         .WithEntityAccess())
            {
                int networkId = GetSenderNetworkId(state.EntityManager, req.ValueRO.SourceConnection);
                bool ok = TryRemoveEquippedEquipmentForNetworkId(
                    state.EntityManager, networkId, cmd.ValueRO.SlotIndex, out var message);
                SendStoreResult(ref ecb, req.ValueRO.SourceConnection, ok, message);
                ecb.DestroyEntity(entity);
            }

            // --- Rewarded +1 loadout slot (one per ship / match) ---
            foreach (var (req, entity) in SystemAPI
                         .Query<RefRO<ReceiveRpcCommandRequest>>()
                         .WithAll<ClaimRewardedBonusSlotCommand>()
                         .WithEntityAccess())
            {
                int networkId = GetSenderNetworkId(state.EntityManager, req.ValueRO.SourceConnection);
                TryClaimRewardedBonusSlotForNetworkId(state.EntityManager, networkId, out _);
                ecb.DestroyEntity(entity);
            }

            ecb.Playback(state.EntityManager);
            ecb.Dispose();
        }

        /// <summary>Reads <see cref="NetworkId"/> from the NetCode connection that sent the store RPC.</summary>
        static int GetSenderNetworkId(EntityManager em, Entity connection)
        {
            if (connection == Entity.Null || !em.HasComponent<NetworkId>(connection))
                return -1;
            return em.GetComponentData<NetworkId>(connection).Value;
        }

        /// <summary>
        /// Finds the ship ghost owned by this client's <see cref="GhostOwner.NetworkId"/>.
        /// When a reconnect left two hulls on the same id, this is the newest one —
        /// the hull the orbit menu reads — so a purchase cannot land on an older
        /// ghost that still has a full drone loadout.
        /// </summary>
        static bool TryGetOwnedShip(EntityManager em, int networkId, out Entity shipEntity)
        {
            shipEntity = Entity.Null;
            if (networkId <= 0)
                return false;

            using var query = em.CreateEntityQuery(typeof(ShipTag), typeof(GhostOwner));
            using var owners = query.ToComponentDataArray<GhostOwner>(Allocator.Temp);
            using var entities = query.ToEntityArray(Allocator.Temp);
            int newest = ShipGhostAge.IndexOfNewest(em, entities, owners, networkId);
            if (newest < 0)
                return false;

            shipEntity = entities[newest];
            return true;
        }

        /// <summary>
        /// Body scale homes were spawned at. Titan unlock and gem deposits both divide
        /// by this so a home world stays on the 200 / 400 / 800 curve.
        /// </summary>
        static float ResolveHomePlanetBodyScale(EntityManager em)
        {
            return MegaShipPlanetLogic.ResolveMatchHomeBodyScale(em);
        }

        /// <summary>Locates the home planet entity for a team (store purchases debit its contributed gems).</summary>
        static bool TryFindHomePlanet(EntityManager em, TeamId team, out Entity homeEntity, out PlanetState homeState)
        {
            homeEntity = Entity.Null;
            homeState = default;

            // Spawn capital (PlanetId == team) is the ledger. The first owned
            // HomePlanetTag can be a captured enemy capital, which has an empty
            // buffer while the menu is showing the spawn balance.
            using var query = em.CreateEntityQuery(typeof(HomePlanetTag), typeof(PlanetState));
            using var states = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
            using var entities = query.ToEntityArray(Allocator.Temp);
            bool found = false;
            for (int i = 0; i < states.Length; i++)
            {
                PlanetState candidate = states[i];
                if (!PlanetStoreUnlock.PreferAsTeamBank(candidate, found, homeState, team))
                    continue;
                homeEntity = entities[i];
                homeState = candidate;
                found = true;
                if (PlanetStoreUnlock.IsTeamSpawnHome(homeState, team))
                    break;
            }

            return found;
        }

        /// <summary>
        /// The gear RPC names a home id. The ledger is the spawn capital when
        /// this team still owns it. A hint that names a captured capital used
        /// to fail the buy ("Wrong home planet") while the chip stayed green.
        /// </summary>
        static bool AcceptHomeBankHint(
            int hintedHomePlanetId,
            in PlanetState bank,
            TeamId team,
            out FixedString128Bytes message)
        {
            message = default;
            if (hintedHomePlanetId <= 0 || bank.PlanetId == hintedHomePlanetId)
                return true;
            if (PlanetStoreUnlock.IsTeamSpawnHome(bank, team))
                return true;

            message = "Wrong home planet.";
            return false;
        }

        static bool TryFindPlanetById(EntityManager em, int planetId, out Entity planetEntity, out PlanetState planetState)
        {
            planetEntity = Entity.Null;
            planetState = default;
            using var query = em.CreateEntityQuery(typeof(PlanetTag), typeof(PlanetState));
            using var states = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
            using var entities = query.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i].PlanetId != planetId)
                    continue;
                planetEntity = entities[i];
                planetState = states[i];
                return true;
            }

            return false;
        }

        /// <summary>
        /// True when this planet's ships, gear, and cards are closed for this player.
        /// The team spawn capital is open. Orbit Unlocked and a recorded ad for this
        /// planet id are open. Anything else stays closed. Does not spend gems.
        /// </summary>
        static bool PlanetStoreIsLocked(
            EntityManager em,
            int networkId,
            TeamId team,
            in PlanetState storePlanet)
        {
            if (PlanetStoreUnlock.IsTeamSpawnHome(storePlanet, team))
                return false;
            return !PlanetStoreUnlock.Allows(em, networkId, storePlanet.PlanetId);
        }

        /// <summary>
        /// True when the moon under the ship may sell drones and components.
        /// Those RPCs only carry the home planet id (the gem bank). The store the
        /// player is looking at is <see cref="ShipMoonDockState.MoonPlanetId"/>.
        /// Undocked buys fail closed so a client cannot shop while flying.
        /// </summary>
        /// <returns>False when <paramref name="message"/> explains why the buy stops.</returns>
        static bool TryAllowDockedStore(
            EntityManager em,
            int networkId,
            Entity shipEntity,
            in ShipState ship,
            out FixedString128Bytes message)
        {
            message = default;
            if (!em.HasComponent<ShipMoonDockState>(shipEntity))
            {
                message = "Not docked.";
                return false;
            }

            int dockedId = em.GetComponentData<ShipMoonDockState>(shipEntity).MoonPlanetId;
            if (dockedId <= 0 || !TryFindPlanetById(em, dockedId, out _, out var docked))
            {
                message = "Not docked.";
                return false;
            }

            if (PlanetStoreIsLocked(em, networkId, ship.Team, docked))
            {
                message = "Watch an ad to unlock this store.";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Records one planet store unlock after the client reports a completed ad.
        /// The ship must still be on that moon (<see cref="ShipMoonDockState.MoonPlanetId"/>).
        /// A landing-progress dip keeps the Orbit Menu open and used to reject the
        /// unlock, so the plate disappeared and later buys did nothing. A second
        /// call for the same id is a no-op success. The watch itself is client-trusted,
        /// same as the bonus loadout slot. Orbit Unlocked is not granted here.
        /// </summary>
        public static bool TryUnlockPlanetStoreForNetworkId(
            EntityManager em,
            int networkId,
            int planetId,
            out FixedString128Bytes message)
        {
            message = default;
            if (planetId <= 0)
            {
                message = "Planet not found.";
                return false;
            }

            if (!TryGetOwnedShip(em, networkId, out var shipEntity))
            {
                message = "Ship not found.";
                return false;
            }

            if (!em.HasComponent<ShipMoonDockState>(shipEntity))
            {
                message = "Not docked.";
                return false;
            }

            ShipMoonDockState dock = em.GetComponentData<ShipMoonDockState>(shipEntity);
            // Moon id clears on a real undock. Progress can dip while the menu
            // stays up; that dip must not throw away a completed ad.
            if (dock.MoonPlanetId <= 0 || dock.MoonPlanetId != planetId)
            {
                message = "Not docked.";
                return false;
            }

            if (!PlanetStoreUnlock.RememberPlanet(em, networkId, planetId))
            {
                message = "Could not unlock store.";
                return false;
            }

            message = "Store unlocked.";
            return true;
        }

        static float GetContributedGemsForTeam(EntityManager em, int networkId, int homePlanetId)
        {
            // homePlanetId is the moon the menu named. The balance is not stored there.
            // A captured home, or a deposit on another team's former capital, used to
            // answer 0 and the GEM DEPOSITS column snapped back to empty.
            _ = homePlanetId;
            return ContributedGemsLogic.GetForPlayer(em, networkId);
        }

        /// <summary>Writes <see cref="ShipLoadoutState.HealingBulletsActive"/> for the owning ship.</summary>
        public static bool TrySetHealingBulletsForNetworkId(EntityManager em, int networkId, bool healingActive)
        {
            if (!TryGetOwnedShip(em, networkId, out var shipEntity))
                return false;
            if (!em.HasComponent<ShipLoadoutState>(shipEntity))
                return false;

            var loadout = em.GetComponentData<ShipLoadoutState>(shipEntity);
            loadout.HealingBulletsActive = healingActive;
            em.SetComponentData(shipEntity, loadout);
            return true;
        }

        /// <summary>
        /// Server-authoritative ship upgrade, owned-card swap, or debug-free hull select.
        /// A ladder card this player has already bought (any earlier level or branch, and
        /// the same card on another planet's family) swaps for free. The moon does not
        /// have to be that hull's level — a level-6 ship on a level-3 moon can take any
        /// card it already bought. The ten ability ranks saved for that card come back,
        /// capped at the destination hull's level. A card they have never owned is still
        /// the next level along a tree edge, still needs a planet at that level, still
        /// costs gems, and still starts with a zero bar. A first Titan still waits until
        /// this planet's gem bank is full. A player who already flies a Titan swaps for
        /// free onto the same Titan tree slot on another owned planet; a different Titan
        /// branch stays locked.
        /// A Titan purchase parks the bar first so death can put it back.
        /// Also called directly from <see cref="UI.MoonOrbitRpcClient"/> on Local Host.
        /// </summary>
        public static bool TryPurchaseShipUpgradeForNetworkId(
            EntityManager em,
            int networkId,
            int storePlanetId,
            int targetLevel,
            int targetBranchIndex,
            out FixedString128Bytes message)
        {
            message = default;
            if (!TryGetOwnedShip(em, networkId, out var shipEntity))
            {
                message = "Ship not found.";
                return false;
            }

            var ship = em.GetComponentData<ShipState>(shipEntity);
            if (ship.Team == TeamId.None)
            {
                message = "No team.";
                return false;
            }

            if (!TryFindPlanetById(em, storePlanetId, out _, out var storePlanet))
            {
                message = "Planet not found.";
                return false;
            }

            if (storePlanet.Ownership != ship.Team)
            {
                message = "Planet not owned.";
                return false;
            }

            // [TITAN-ORBIT] Hull buys and free swaps are allowed on every planet this
            // team owns, including a captured moon and another team's former capital.
            // The one-ad store lock still covers gear and cards (TryAllowDockedStore
            // and the card RPCs). It must not eat the upgrade-tree chip.

            // [TITAN-ORBIT] Local Editor / development convenience — GameManager Inspector toggle
            // "Debug Free Ship Upgrade Tree" publishes into TitanOrbitDebugFlags (Shared).
            // Global editor cheat, or this player's confirmed beta toggle.
            bool debugFree = TitanOrbitDebugFlags.FreeShipUpgradeTree
                || BetaTesterMatch.Allows(em, networkId, BetaTesterClientFlags.FreeShipTree);

            // --- Cards this player already bought ---
            // [TITAN-ORBIT] The orbit menu paints these chips "Free" on every owned
            // moon, whatever its level. That includes the same level + branch on
            // another family's moon, and every other card on the unlocked branch
            // (a level-6 hull on a level-3 moon taking its level 4, then 6 again).
            // A mask that is still empty (hulls bought before the mask existed)
            // fills one straight parent chain so those cards are free too. A new
            // branch they have never bought is still ShipLevel + 1 along a tree
            // edge and still costs gems.
            bool sameLadderSlot = targetLevel == ship.ShipLevel
                && targetBranchIndex == ship.BranchIndex;
            // --- Same-slot Titan swap ---
            // [TITAN-ORBIT] Already flying a Titan. Another planet's Titan in that
            // exact tree slot is a free one-to-one swap. A different Titan branch
            // stays locked — the player cannot buy across branches. The moon does
            // not need a full gem bank. A first Titan leaves this false and keeps
            // the bank gate.
            bool alreadyFlyingTitan = em.HasComponent<MegaShipState>(shipEntity)
                && em.GetComponentData<MegaShipState>(shipEntity).IsMega;
            int currentTitanSlot = ship.BranchIndex;
            if (alreadyFlyingTitan)
            {
                MegaShipState flyingMega = em.GetComponentData<MegaShipState>(shipEntity);
                currentTitanSlot = flyingMega.MegaSlotIndex;
            }

            bool sameTitanSlotSwap = !debugFree
                && MegaShipPlanetLogic.IsSameSlotTitanSwap(
                    alreadyFlyingTitan, currentTitanSlot, targetLevel, targetBranchIndex);
            bool sameSlotFamilySwap = !debugFree && sameLadderSlot && !alreadyFlyingTitan;

            int rememberedLevel = ship.ShipLevel;
            int rememberedBranch = ship.BranchIndex;
            if (rememberedLevel >= 7 && em.HasComponent<MegaShipState>(shipEntity))
            {
                MegaShipState rememberedMega = em.GetComponentData<MegaShipState>(shipEntity);
                if (rememberedMega.IsMega)
                {
                    rememberedLevel = math.max(1, rememberedMega.PreviousLevel);
                    rememberedBranch = math.max(0, rememberedMega.PreviousBranch);
                }
            }

            uint ownedMask = OwnedShipLadder.StampCurrentIfMissing(
                ship.OwnedLadderMask, rememberedLevel, rememberedBranch);
            bool reclaimOwned = !sameLadderSlot
                && OwnedShipLadder.Contains(ownedMask, targetLevel, targetBranchIndex);
            // Free move: another family's copy of the current card, any bought
            // card, or the same Titan slot on another planet.
            bool ownedHullMove = sameSlotFamilySwap || reclaimOwned || sameTitanSlotSwap;

            if (!debugFree)
            {
                // A Titan already in flight may only take the same tree slot.
                // Buying a different Titan branch is not a legal step.
                if (alreadyFlyingTitan && targetLevel >= 7 && !sameTitanSlotSwap)
                {
                    message = "Titan swaps stay on this branch.";
                    return false;
                }

                // A same-slot Titan swap is already level 7 taking level 7. It is
                // not "next level" and it is not a family-card reclaim.
                if (!ownedHullMove)
                {
                    int nextLevel = ship.ShipLevel + 1;
                    if (targetLevel != nextLevel)
                    {
                        message = "Invalid upgrade level.";
                        return false;
                    }

                    if (!UpgradeTree.IsValidUpgradeStep(ship.ShipLevel, ship.BranchIndex, targetLevel, targetBranchIndex))
                    {
                        message = "Invalid upgrade path.";
                        return false;
                    }
                }

                // Planets cap at 6. L7 Titans use the full planet-gem gate below, not planet level 7.
                // A new purchase cannot jump onto a hull this moon is too small to sell.
                // A card they already own can be equipped here even when the moon is lower
                // than that hull — the gems were spent when they first unlocked it.
                if (!ownedHullMove
                    && targetLevel < 7
                    && !OwnedShipLadder.PlanetOffersHullLevel(targetLevel, storePlanet.PlanetLevel))
                {
                    message = "Planet level too low.";
                    return false;
                }
            }
            else
            {
                if (targetLevel < 1 || targetLevel > 7)
                {
                    message = "Invalid debug ship level.";
                    return false;
                }

                int branchCount = UpgradeTree.GetShipCountForLevel(targetLevel);
                if (targetBranchIndex < 0 || targetBranchIndex >= branchCount)
                {
                    message = "Invalid debug ship branch.";
                    return false;
                }
            }

            if (!TryFindHomePlanet(em, ship.Team, out _, out _))
            {
                message = "Home planet not found.";
                return false;
            }

            // --- Adopt store planet's ship family ---
            // [TITAN-ORBIT] Home → AstroEagle (index 0). Captured neutrals keep the family rolled at
            // spawn; buying here switches the ship onto that family's upgrade tree (not AstroEagle).
            byte storeFamilyIndex = ResolveStoreFamilyConfigIndex(storePlanet);

            bool buyingMega = targetLevel == 7;
            ushort megaCatalogIndex = 0;
            string purchasedChassisId = null;
            if (buyingMega)
            {
                if (!TryFindPlanetById(em, storePlanetId, out var storePlanetEntity, out _))
                {
                    message = "Planet not found.";
                    return false;
                }

                if (!debugFree)
                {
                    // --- Titan gem-bank gate ---
                    // [TITAN-ORBIT] The moon combat reservoir stays full after spawn, so it
                    // cannot tell us the planet is loaded. Moon hits pull gems out of
                    // PlanetState.CurrentGems. A first Titan stays locked until that bank
                    // is full, and locks again the moment damage drops it under the
                    // level-6 cap. A player who already flies a Titan skips the bank
                    // on a same-slot swap — that move is free.
                    // Same size-scaled bar deposits fill. A small moon unlocks below the home 6400.
                    float planetScale = MapGenerationConfigUtility.ResolveReferenceHomePlanetScale();
                    if (em.HasComponent<LocalTransform>(storePlanetEntity))
                        planetScale = math.max(0.25f, em.GetComponentData<LocalTransform>(storePlanetEntity).Scale);
                    float referenceHomeScale = ResolveHomePlanetBodyScale(em);
                    // First Titan: the level-6 bank must be full. A player who
                    // already flies one skips this on a same-slot swap.
                    if (!sameTitanSlotSwap
                        && !MegaShipPlanetLogic.IsMegaPurchaseUnlocked(
                            storePlanet.PlanetLevel, storePlanet.CurrentGems, planetScale, referenceHomeScale))
                    {
                        message = "Titan locked — level 6 planet must be full of gems.";
                        return false;
                    }
                }

                if (!MegaShipPlanetLogic.TryGetSlot(
                        em, storePlanetEntity, targetBranchIndex, out var megaSlot))
                {
                    message = "No Titan assigned to that slot.";
                    return false;
                }

                if (megaSlot.OccupiedByNetworkId != 0 && megaSlot.OccupiedByNetworkId != networkId)
                {
                    message = "That Titan is already in service.";
                    return false;
                }

                megaCatalogIndex = megaSlot.CatalogIndex;

                // --- Unique hull across the match ---
                // [TITAN-ORBIT] MEGAs are unique. Occupancy lives on this planet's slot, but
                // the armed pool can wrap and assign the same catalog row to another planet.
                // Reject a second buyer even when this slot still reads as free.
                if (MegaShipPlanetLogic.TryFindCatalogOccupant(em, megaCatalogIndex, out int catalogOwner)
                    && catalogOwner != 0
                    && catalogOwner != networkId)
                {
                    message = "That Titan is already owned.";
                    return false;
                }

                // --- Unarmed hulls stay in the catalog, never in a match ---
                // [TITAN-ORBIT] Match roll already skips firepower-0, but a stale slot or
                // debug click must not spend gems or spawn an unarmed MEGA.
                var megaCatalog = MegaShipCatalog.Load();
                if (megaCatalog == null || !megaCatalog.IsEligibleForMatch(megaCatalogIndex))
                {
                    message = "That Titan has no weapons.";
                    return false;
                }
            }
            else if (!ShipStatApplyLogic.TryResolveChassisId(
                    ship.Team,
                    targetLevel,
                    targetBranchIndex,
                    out purchasedChassisId,
                    allowFallback: false,
                    shipFamilyConfigIndex: storeFamilyIndex))
            {
                message = "No chassis for that upgrade slot.";
                return false;
            }

            // --- Already flying this exact card ---
            // [TITAN-ORBIT] Same family + same slot is not a swap. A different family's
            // slot at this level is the free swap, and that path keeps every purchased
            // ability level. Titans compare catalog rows: another planet's L7 branch
            // can be a different hull even when the previous family index still matches.
            // A same-slot Titan swap uses the same catalog check so clicking the
            // hull you already fly does nothing.
            if (sameSlotFamilySwap || (sameTitanSlotSwap && buyingMega))
            {
                if (buyingMega)
                {
                    if (em.HasComponent<MegaShipState>(shipEntity))
                    {
                        var already = em.GetComponentData<MegaShipState>(shipEntity);
                        if (already.IsMega && already.CatalogIndex == megaCatalogIndex)
                        {
                            message = "Already flying that hull.";
                            return false;
                        }
                    }
                }
                else if (ship.ShipFamilyConfigIndex == storeFamilyIndex)
                {
                    message = "Already flying that hull.";
                    return false;
                }
            }

            // Owned cards are free on every owned moon, including a lower hull
            // and another family's copy. A same-slot Titan swap is free too. Debug-free
            // also skips the debit. A hull they have never owned still spends gems.
            if (!debugFree && !ownedHullMove)
            {
                // --- Same number the card shows ---
                // [TITAN-ORBIT] Family hulls sum their gear prices from StatGemRates.
                // Titans sum the same rates over each bolted part. The old 100/150/250 ladder is not charged.
                float cost = buyingMega
                    ? (MegaShipCatalog.Load() != null
                        ? MegaShipCatalog.Load().GetPurchaseGemCost(megaCatalogIndex)
                        : MegaShipCatalog.DefaultPurchaseGemCost)
                    : StatGemPricing.PriceFamilyHull(null, purchasedChassisId, targetLevel);
                if (!ContributedGemsLogic.TrySpendForPlayer(em, networkId, cost))
                {
                    message = "Not enough contributed gems.";
                    return false;
                }
            }

            // Save this hull's ability ranks before a Titan park or a mega clear can zero them.
            int abilityFromLevel = ship.ShipLevel;
            int abilityFromBranch = ship.BranchIndex;
            OwnedShipAbilityMemory.RememberLeaving(em, shipEntity, abilityFromLevel, abilityFromBranch);

            if (buyingMega)
            {
                if (!MegaShipPlanetLogic.TryOccupySlot(em, storePlanetId, targetBranchIndex, networkId))
                {
                    message = "That Titan is already in service.";
                    return false;
                }

                byte prevFamily = ship.ShipFamilyConfigIndex;
                int prevLevel = math.max(1, ship.ShipLevel);
                int prevBranch = math.max(0, ship.BranchIndex);
                // Read before the Titan stamp below replaces it with this planet's gun.
                byte prevHullBank = ship.HullBulletBankIndex;
                if (em.HasComponent<MegaShipState>(shipEntity))
                {
                    var existingMega = em.GetComponentData<MegaShipState>(shipEntity);
                    if (existingMega.IsMega)
                    {
                        // Already a Titan. Keep Previous* and the parked ability bar
                        // from the original hull. Parking the live bar here would
                        // save zeros and forget those purchases.
                        prevFamily = existingMega.PreviousFamilyIndex;
                        prevLevel = math.max(1, existingMega.PreviousLevel);
                        prevBranch = math.max(0, existingMega.PreviousBranch);
                        prevHullBank = existingMega.PreviousHullBulletBankIndex;
                    }
                    else
                    {
                        // First Titan on this hull. The live bar is zeroed below
                        // because Titans do not use ability purchases. Keep a server
                        // copy so death can put the same ten levels on the old chassis.
                        MegaShipStatApplyLogic.ParkAttributesForTitan(em, shipEntity);
                    }

                    em.SetComponentData(shipEntity, new MegaShipState
                    {
                        IsMega = true,
                        CatalogIndex = megaCatalogIndex,
                        StorePlanetId = storePlanetId,
                        MegaSlotIndex = (byte)math.clamp(targetBranchIndex, 0, 2),
                        PreviousFamilyIndex = prevFamily,
                        PreviousLevel = prevLevel,
                        PreviousBranch = prevBranch,
                        PreviousHullBulletBankIndex = prevHullBank,
                    });
                }

                // --- Release every Titan this player is not flying now ---
                // [TITAN-ORBIT] TryOccupySlot above claimed the new card. The old card
                // used to stay "in service" when this hull's MegaShipState was not the
                // ghost that owned the previous bay (newer ship, or IsMega was still
                // false). One player, one bay: clear every other slot with this id,
                // including the bay stored on an older hull.
                // Runs after the claim so the new bay is the one we keep.
                MegaShipPlanetLogic.FreeSlotsOccupiedByExcept(
                    em, networkId, storePlanetId, targetBranchIndex);
                MegaShipPlanetLogic.ClearSiblingMegaHulls(
                    em, networkId, shipEntity, storePlanetId, targetBranchIndex);
            }
            else
            {
                // --- Leave MEGA when buying a regular family hull ---
                // [TITAN-ORBIT] Debug free-tree and same-tier family swaps can pick Cosmic
                // Shark / etc. after a MEGA. ApplyToShip routes to MEGA stats while
                // MegaShipState.IsMega is true and then writes ShipLevel 7 again — so
                // the click looked like it did nothing. Drop occupancy first.
                MegaShipStatApplyLogic.ClearMegaHull(em, shipEntity);
            }

            if (targetLevel >= 1 && targetLevel <= OwnedShipLadder.MaxRegularLevel)
                ownedMask = OwnedShipLadder.WithSlot(ownedMask, targetLevel, targetBranchIndex);

            ship.ShipLevel = targetLevel;
            ship.BranchIndex = targetBranchIndex;
            ship.OwnedLadderMask = ownedMask;
            // Remember the family and gun already on this hull. A same-family
            // level-up, branch move, or owned-card recall at another world must
            // keep that gun. Death respawn parks the ship at a friendly planet;
            // the next dock buy used to copy that world's roll and swap Fireballs
            // for Rift even though the family never changed.
            byte previousFamily = ship.ShipFamilyConfigIndex;
            byte previousHullBank = ship.HullBulletBankIndex;
            ship.ShipFamilyConfigIndex = storeFamilyIndex;
            // [TITAN-ORBIT] Planet-rolled gun travels with a newly taken family
            // hull. Family assets are Laserbolt; this stamp is why Cosmic Shark
            // bought at a Rift world fires Rift. Titans still take the docked
            // world's gun so the family-fleet B-key row matches that moon.
            if (buyingMega || previousFamily != storeFamilyIndex)
            {
                ship.HullBulletBankIndex = (byte)PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(
                    storePlanet.BulletBankIndex);
            }
            else
            {
                ship.HullBulletBankIndex = previousHullBank;
            }
            em.SetComponentData(shipEntity, ship);

            // --- Ability bar ---
            // [TITAN-ORBIT] A bought card, including a lower level on another planet,
            // puts that card's saved ranks back (capped at the hull's level). The first
            // visit to a card with no save copies the hull being left, so the upgrades
            // already paid for are still unlocked. Paying for a never-owned chassis
            // still zeros the live bar after RememberLeaving stored the old one.
            // A Titan purchase zeros the live bar too, after ParkAttributesForTitan.
            bool keepAbilityBar = (ownedHullMove || sameLadderSlot) && !buyingMega;
            if (targetLevel <= OwnedShipLadder.MaxRegularLevel)
            {
                int seedLevel = abilityFromLevel;
                int seedBranch = abilityFromBranch;
                if (abilityFromLevel >= 7 && em.HasComponent<MegaShipState>(shipEntity))
                {
                    MegaShipState seedMega = em.GetComponentData<MegaShipState>(shipEntity);
                    if (seedMega.PreviousLevel >= 1 && seedMega.PreviousLevel <= OwnedShipLadder.MaxRegularLevel)
                    {
                        seedLevel = seedMega.PreviousLevel;
                        seedBranch = seedMega.PreviousBranch;
                    }
                }

                OwnedShipAbilityMemory.ApplyArriving(
                    em,
                    shipEntity,
                    seedLevel,
                    seedBranch,
                    targetLevel,
                    targetBranchIndex,
                    keepAbilityBar);
            }
            else if (!keepAbilityBar && em.HasComponent<ShipAttributeUpgradeState>(shipEntity))
            {
                var attrs = em.GetComponentData<ShipAttributeUpgradeState>(shipEntity);
                ShipAttributeUpgradeLogic.Reset(ref attrs);
                em.SetComponentData(shipEntity, attrs);
            }

            if (em.HasComponent<ShipLoadoutState>(shipEntity))
            {
                var loadout = em.GetComponentData<ShipLoadoutState>(shipEntity);
                loadout.BranchIndex = targetBranchIndex;
                loadout.ChassisIndex = targetBranchIndex;
                em.SetComponentData(shipEntity, loadout);
            }
            else
            {
                em.AddComponentData(shipEntity, new ShipLoadoutState
                {
                    BranchIndex = targetBranchIndex,
                    ChassisIndex = targetBranchIndex,
                });
            }

            ShipStatApplyLogic.ApplyToShip(
                em,
                shipEntity,
                ship.Team,
                targetLevel,
                targetBranchIndex);

            // Re-pin docked ship after upgrade — skip when map size is missing (never invent 1000).
            if (ShipMoonDockAttachLogic.TryGetMapSize(em, out float mapW, out float mapH))
            {
                double moonElapsed = 0.0;
                using (var tickQuery = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkTime>()))
                using (var rateQuery = em.CreateEntityQuery(ComponentType.ReadOnly<ClientServerTickRate>()))
                {
                    int hz = 0;
                    if (rateQuery.TryGetSingleton<ClientServerTickRate>(out var tickRate))
                        hz = tickRate.SimulationTickRate;
                    if (tickQuery.TryGetSingleton<NetworkTime>(out var networkTime))
                        moonElapsed = PlanetGemMoonOrbitClock.GetElapsedSeconds(
                            networkTime, hz, includeTickFraction: false);
                }

                ShipMoonDockAttachLogic.TryReattachFullyDockedShip(
                    em, shipEntity, mapW, mapH, moonElapsed);
            }

            message = debugFree
                ? "Debug ship selected."
                : sameTitanSlotSwap || sameSlotFamilySwap || reclaimOwned ? "Hull swapped."
                : buyingMega ? "Titan purchased."
                : "Ship upgraded.";
            return true;
        }

        /// <summary>
        /// Buys a drone / rocket / mine pack into an empty equipment slot.
        /// Drones stamp <c>ItemLevel = min(ship, docked planet)</c>.
        /// When <see cref="TitanOrbitDebugFlags.FreeGear"/> is on, skips the gem debit
        /// (slot limits still apply). Local Host calls this directly — do not SendRpc on ServerWorld.
        /// </summary>
        public static bool TryPurchaseStoreItemForNetworkId(
            EntityManager em,
            int networkId,
            int homePlanetId,
            int itemTypeInt,
            out FixedString128Bytes message)
        {
            message = default;
            if (!TryGetOwnedShip(em, networkId, out var shipEntity))
            {
                message = "Ship not found.";
                return false;
            }

            var ship = em.GetComponentData<ShipState>(shipEntity);
            if (ship.Team == TeamId.None)
            {
                message = "No team.";
                return false;
            }

            // Gear RPCs name the home bank, not the moon. The lock follows the
            // moon the ship is actually docked on.
            if (!TryAllowDockedStore(em, networkId, shipEntity, ship, out message))
                return false;

            if (!TryFindHomePlanet(em, ship.Team, out _, out var homeState))
            {
                message = "Home planet not found.";
                return false;
            }

            if (!AcceptHomeBankHint(homePlanetId, homeState, ship.Team, out message))
                return false;

            var itemType = (StoreItemType)itemTypeInt;
            if (StoreItemData.IsShipComponent(itemType))
            {
                message = "Use component purchase for ship parts.";
                return false;
            }

            // [TITAN-ORBIT] Drones lock ItemLevel to min(ship, docked planet). A level-6 ship
            // on a level-3 moon can only buy a level-3 drone (price, HP, and damage).
            int purchaseLevel = ResolveStorePurchaseLevel(em, shipEntity, ship, storePlanetIdHint: 0);
            float cost = StoreItemData.GetPrice(itemType, purchaseLevel);

            // [TITAN-ORBIT] Editor cheat, or this player's confirmed free-gear toggle.
            bool debugFree = TitanOrbitDebugFlags.FreeGear
                || BetaTesterMatch.Allows(em, networkId, BetaTesterClientFlags.FreeGear);
            if (!debugFree && !ContributedGemsLogic.TrySpendForPlayer(em, networkId, cost))
            {
                message = "Not enough contributed gems.";
                return false;
            }

            ResolveDroneSource(em, shipEntity, out byte sourceFamilyIndex, out byte sourceBulletBank);
            // Stamp what was actually spent so a later × sell-back returns half of this,
            // not half of a catalog price the player never paid (free-gear writes 0).
            float paidGems = debugFree ? 0f : cost;
            if (!TryAddEquipmentItem(
                    em,
                    shipEntity,
                    itemType,
                    ship.ShipLevel,
                    purchaseLevel,
                    sourceFamilyIndex,
                    sourceBulletBank,
                    paidGems,
                    out message))
            {
                if (!debugFree)
                    ContributedGemsLogic.RefundForPlayer(em, networkId, cost);
                return false;
            }

            // [TITAN-ORBIT] Support items do not change chassis stats, but fingerprint still updates
            // so UI/systems that watch loadout see a consistent apply bookkeeping path.
            ReapplyShipStats(em, shipEntity, ship);

            message = "Purchased.";
            return true;
        }

        /// <summary>
        /// Buys a ship-family extra component by stable id into an empty equipment slot.
        /// That purchase becomes the primary for its part type — wing for wing, engine
        /// for engine, and the same for every other non-weapon type — on both the mesh
        /// and the Base, even when the number is lower than the hull part. Several buys
        /// of one type keep the highest. Price and stamped ItemLevel use
        /// <c>min(ship, docked planet)</c>.
        /// When <see cref="TitanOrbitDebugFlags.FreeGear"/> is on, skips the gem debit
        /// (already-equipped and slot limits still apply).
        /// </summary>
        public static bool TryPurchaseStoreComponentForNetworkId(
            EntityManager em,
            int networkId,
            int homePlanetId,
            string componentId,
            out FixedString128Bytes message)
        {
            message = default;
            if (string.IsNullOrWhiteSpace(componentId))
            {
                message = "Invalid component.";
                return false;
            }

            if (!TryGetOwnedShip(em, networkId, out var shipEntity))
            {
                message = "Ship not found.";
                return false;
            }

            var ship = em.GetComponentData<ShipState>(shipEntity);
            if (ship.Team == TeamId.None)
            {
                message = "No team.";
                return false;
            }

            // Same dock check as drones: the component grid belongs to the moon
            // under the ship, not the home id carried on the RPC.
            if (!TryAllowDockedStore(em, networkId, shipEntity, ship, out message))
                return false;

            if (!TryFindHomePlanet(em, ship.Team, out _, out var homeState))
            {
                message = "Home planet not found.";
                return false;
            }

            if (!AcceptHomeBankHint(homePlanetId, homeState, ship.Team, out message))
                return false;

            // --- Catalog row (family is optional) ---
            // [TITAN-ORBIT] Titan chassis ids are MEGA_### — they have no family prefix.
            // Prefer the docked / previous family when it exists, then any-family lookup
            // so a CosmicShark cockpit still buys on a Titan.
            TryResolveFamilyForShip(em, shipEntity, ship, out ShipFamilyDefinition family);
            ShipFamilyComponentEntry entry = null;
            if (family != null)
                family.TryGetComponentEntry(componentId, out entry);
            if (entry == null
                && (!BulletBankProfileUtility.TryFindComponentInAnyFamily(componentId, out entry) || entry == null))
            {
                message = "Component not in catalog.";
                return false;
            }

            // The menu hides Hull parts. An older client can still ask for one.
            if (!ShipComponentStoreData.IsSoldInOrbitMenu(entry.componentId))
            {
                message = "Hull parts are not sold.";
                return false;
            }

            if (HasComponentEquipped(em, shipEntity, componentId))
            {
                message = "Already equipped.";
                return false;
            }

            // [TITAN-ORBIT] Same planet cap as drones: price and stamped ItemLevel use
            // min(ship, docked planet) so a high-level hull cannot buy max-tier parts on a weak world.
            int purchaseLevel = ResolveStorePurchaseLevel(em, shipEntity, ship, storePlanetIdHint: 0);
            float cost = ShipComponentStoreData.GetComponentGemPrice(entry, purchaseLevel);

            // [TITAN-ORBIT] Same free-gear rule as drones — skip the gem debit only.
            // Already-equipped and empty-slot checks still run so a toggle cannot stack duplicates.
            bool debugFree = TitanOrbitDebugFlags.FreeGear
                || BetaTesterMatch.Allows(em, networkId, BetaTesterClientFlags.FreeGear);
            if (!debugFree && !ContributedGemsLogic.TrySpendForPlayer(em, networkId, cost))
            {
                message = "Not enough contributed gems.";
                return false;
            }

            // Same stamp as drones: sell-back later returns half of what this buy spent.
            float paidGems = debugFree ? 0f : cost;
            if (!TryAddShipComponentItem(
                    em, shipEntity, componentId, ship.ShipLevel, purchaseLevel, paidGems, out message))
            {
                if (!debugFree)
                    ContributedGemsLogic.RefundForPlayer(em, networkId, cost);
                return false;
            }

            ReapplyShipStats(em, shipEntity, ship);
            message = "Component purchased.";
            return true;
        }

        /// <summary>
        /// Pays spin cost, rolls three weighted cards, stores a pending offer for take-card.
        /// Spin tier is <c>min(ship, store planet)</c> so a high-level ship on a low-level moon
        /// only sees that planet's card tier. On Local Host the caller also mirrors offer ids
        /// into <see cref="MoonOrbitClientState"/>. When <see cref="TitanOrbitDebugFlags.FreeCards"/>
        /// is on, skips the gem debit (empty-slot and pool checks still apply).
        /// </summary>
        public static bool TryCardSpinForNetworkId(
            EntityManager em,
            int networkId,
            int storePlanetId,
            out FixedString64Bytes offer0,
            out FixedString64Bytes offer1,
            out FixedString64Bytes offer2,
            out FixedString128Bytes message)
        {
            offer0 = default;
            offer1 = default;
            offer2 = default;
            message = default;

            if (!TryGetOwnedShip(em, networkId, out var shipEntity))
            {
                message = "Ship not found.";
                return false;
            }

            var ship = em.GetComponentData<ShipState>(shipEntity);
            if (ship.Team == TeamId.None)
            {
                message = "No team.";
                return false;
            }

            if (!TryFindPlanetById(em, storePlanetId, out _, out var storePlanet))
            {
                message = "Planet not found.";
                return false;
            }

            if (storePlanet.Ownership != ship.Team)
            {
                message = "Planet not owned.";
                return false;
            }

            if (PlanetStoreIsLocked(em, networkId, ship.Team, storePlanet))
            {
                message = "Watch an ad to unlock this store.";
                return false;
            }

            if (!TryFindHomePlanet(em, ship.Team, out _, out var homeState))
            {
                message = "Home planet not found.";
                return false;
            }

            if (!HasEmptyLoadoutSlot(em, shipEntity, ship.ShipLevel))
            {
                message = "No empty loadout slot.";
                return false;
            }

            if (!TryResolveFamilyForShip(em, shipEntity, ship, out ShipFamilyDefinition family) || family == null)
            {
                message = "Ship family not found.";
                return false;
            }

            // [TITAN-ORBIT] Spin tier is min(ship, docked store planet) — not home.
            // Landing on a level-3 moon with a level-6 ship rolls level-3 cards only.
            int storeLevel = math.max(1, storePlanet.PlanetLevel);
            int homeLevel = math.max(1, homeState.PlanetLevel);
            int spinTier = StoreItemData.GetStorePurchaseLevel(ship.ShipLevel, storeLevel);
            var pool = BuildCardPoolForSpin(family, spinTier, homeLevel);
            if (pool.Count == 0)
            {
                message = "No cards available.";
                return false;
            }

            float spinCost = GetCardSpinCost(spinTier);

            // [TITAN-ORBIT] GameManager "Debug — Cards" publishes TitanOrbitDebugFlags.FreeCards
            // so local Editor / MPPM hosts can spin without a gem bank. Empty-slot and pool
            // checks still apply; take-card still has to match this offer.
            bool debugFree = TitanOrbitDebugFlags.FreeCards;
            if (!debugFree && !ContributedGemsLogic.TrySpendForPlayer(em, networkId, spinCost))
            {
                message = "Not enough contributed gems.";
                return false;
            }

            // [STANDARD] Weighted rarity roll — same distribution as pre-ECS CardShopSystem.
            var rng = new System.Random(
                unchecked((int)(DateTime.UtcNow.Ticks ^ (long)networkId ^ (long)storePlanetId)));
            string a = PickOneWeighted(pool, rng)?.GetStableCardId() ?? string.Empty;
            string b = PickOneWeighted(pool, rng)?.GetStableCardId() ?? string.Empty;
            string c = PickOneWeighted(pool, rng)?.GetStableCardId() ?? string.Empty;

            if (!s_pendingCardSpins.TryGetValue(networkId, out var pend) || pend == null)
            {
                pend = new PendingCardSpinOffer();
                s_pendingCardSpins[networkId] = pend;
            }

            pend.CardIds[0] = a;
            pend.CardIds[1] = b;
            pend.CardIds[2] = c;

            offer0 = a;
            offer1 = b;
            offer2 = c;
            message = "Spin ready.";
            return true;
        }

        /// <summary>
        /// Equips one card from the pending spin offer (spin already paid). Clears the offer.
        /// </summary>
        public static bool TryTakeSpinCardForNetworkId(
            EntityManager em,
            int networkId,
            int storePlanetId,
            string cardId,
            out FixedString128Bytes message)
        {
            message = default;
            if (string.IsNullOrEmpty(cardId))
            {
                message = "Invalid card.";
                return false;
            }

            if (!TryGetOwnedShip(em, networkId, out var shipEntity))
            {
                message = "Ship not found.";
                return false;
            }

            var ship = em.GetComponentData<ShipState>(shipEntity);
            if (ship.Team == TeamId.None)
            {
                message = "No team.";
                return false;
            }

            if (!TryFindPlanetById(em, storePlanetId, out _, out var storePlanet))
            {
                message = "Planet not found.";
                return false;
            }

            if (storePlanet.Ownership != ship.Team)
            {
                message = "Planet not owned.";
                return false;
            }

            if (PlanetStoreIsLocked(em, networkId, ship.Team, storePlanet))
            {
                message = "Watch an ad to unlock this store.";
                return false;
            }

            if (!TryFindHomePlanet(em, ship.Team, out _, out var homeState))
            {
                message = "Home planet not found.";
                return false;
            }

            if (!s_pendingCardSpins.TryGetValue(networkId, out var pend) || pend?.CardIds == null)
            {
                message = "No spin offer.";
                return false;
            }

            bool inOffer = false;
            for (int i = 0; i < pend.CardIds.Length; i++)
            {
                if (!string.IsNullOrEmpty(pend.CardIds[i]) &&
                    string.Equals(pend.CardIds[i], cardId, StringComparison.Ordinal))
                {
                    inOffer = true;
                    break;
                }
            }

            if (!inOffer)
            {
                message = "Card not in offer.";
                return false;
            }

            CardData card = ShipStatApplyLogic.FindCardAnywhere(cardId);
            if (card == null && TryResolveFamilyForShip(em, shipEntity, ship, out var family))
                card = ShipStatApplyLogic.FindCardInFamily(family, cardId);
            if (card == null)
            {
                message = "Card not found.";
                return false;
            }

            int homeLevel = math.max(1, homeState.PlanetLevel);
            if (homeLevel < card.minHomePlanetLevel)
            {
                message = "Home level too low.";
                return false;
            }

            // [TITAN-ORBIT] Card tier cannot exceed min(ship, this moon's planet).
            int purchaseLevel = StoreItemData.GetStorePurchaseLevel(ship.ShipLevel, storePlanet.PlanetLevel);
            int cardLvl = math.max(1, card.cardLevel);
            if (cardLvl > purchaseLevel)
            {
                message = cardLvl > ship.ShipLevel ? "Ship level too low." : "Planet level too low.";
                return false;
            }

            if (!TryAddCard(em, shipEntity, cardId, ship.ShipLevel, out message))
                return false;

            s_pendingCardSpins.Remove(networkId);
            ReapplyShipStats(em, shipEntity, ship);
            message = "Card equipped.";
            return true;
        }

        /// <summary>Removes an equipped upgrade card at <paramref name="slotIndex"/> (free discard).</summary>
        public static bool TryRemoveEquippedCardForNetworkId(
            EntityManager em,
            int networkId,
            int slotIndex,
            out FixedString128Bytes message)
        {
            message = default;
            if (!TryGetOwnedShip(em, networkId, out var shipEntity))
            {
                message = "Ship not found.";
                return false;
            }

            if (!em.HasBuffer<EquippedCardElement>(shipEntity))
            {
                message = "No cards.";
                return false;
            }

            var buf = em.GetBuffer<EquippedCardElement>(shipEntity);
            if (slotIndex < 0 || slotIndex >= buf.Length)
            {
                message = "Invalid card slot.";
                return false;
            }

            buf.RemoveAt(slotIndex);
            var ship = em.GetComponentData<ShipState>(shipEntity);
            ReapplyShipStats(em, shipEntity, ship);
            message = "Card removed.";
            return true;
        }

        /// <summary>
        /// Sells an equipped store item / component at <paramref name="slotIndex"/>.
        /// Removes the row, reapplies hull stats, and credits half the gems spent at
        /// purchase back to this player's contributed bank. A 200-gem engine returns 100.
        /// Free-gear buys spent 0 and sell for 0. Older rows with no PaidGems stamp
        /// fall back to the catalog price at the stamped buy level.
        /// Local Host calls this directly — do not SendRpc on ServerWorld.
        /// </summary>
        public static bool TryRemoveEquippedEquipmentForNetworkId(
            EntityManager em,
            int networkId,
            int slotIndex,
            out FixedString128Bytes message)
        {
            message = default;

            // --- Owned hull ---
            if (!TryGetOwnedShip(em, networkId, out var shipEntity))
            {
                message = "Ship not found.";
                return false;
            }

            if (!em.HasBuffer<EquippedEquipmentElement>(shipEntity))
            {
                message = "No equipment.";
                return false;
            }

            var buf = em.GetBuffer<EquippedEquipmentElement>(shipEntity);
            if (slotIndex < 0 || slotIndex >= buf.Length)
            {
                message = "Invalid equipment slot.";
                return false;
            }

            // --- Price the sale before RemoveAt ---
            // The buffer handle stays valid until RemoveAt; read the row first so we
            // still know what it cost after the slot is gone.
            EquippedEquipmentElement row = buf[slotIndex];
            float paid = GearSellBackLogic.ResolvePaidGems(
                row.PaidGemsStamped != 0,
                row.PaidGems,
                (StoreItemType)row.ItemType,
                row.ComponentId.ToString(),
                row.ItemLevel);
            float refund = GearSellBackLogic.RefundGems(paid);

            // --- Drop the row, then pay ---
            // Credit after the remove so a failed bank write cannot leave a sold part
            // still equipped. AddForPlayer ignores amounts ≤ 0 (free-gear sales).
            buf.RemoveAt(slotIndex);
            if (refund > 0f)
                ContributedGemsLogic.AddForPlayer(em, networkId, refund);

            var ship = em.GetComponentData<ShipState>(shipEntity);
            ReapplyShipStats(em, shipEntity, ship);
            message = GearSellBackLogic.FormatSoldMessage(refund);
            return true;
        }

        /// <summary>Copies the current pending spin offer for Local Host UI (no network round-trip).</summary>
        public static bool TryGetPendingSpinOffer(int networkId, out string a, out string b, out string c)
        {
            a = b = c = string.Empty;
            if (!s_pendingCardSpins.TryGetValue(networkId, out var pend) || pend?.CardIds == null)
                return false;
            a = pend.CardIds[0] ?? string.Empty;
            b = pend.CardIds[1] ?? string.Empty;
            c = pend.CardIds[2] ?? string.Empty;
            return true;
        }

        /// <summary>Clears pending spin offer (Local Host take-card success).</summary>
        public static void ClearPendingSpinOffer(int networkId) => s_pendingCardSpins.Remove(networkId);

        static void ReapplyShipStats(EntityManager em, Entity shipEntity, in ShipState ship)
        {
            int branch = ship.BranchIndex;
            ShipStatApplyLogic.ApplyToShip(em, shipEntity, ship.Team, ship.ShipLevel, branch);
        }

        static bool TryResolveFamilyForShip(
            EntityManager em,
            Entity shipEntity,
            in ShipState ship,
            out ShipFamilyDefinition family)
        {
            family = null;
            int branch = ship.BranchIndex;
            if (!ShipStatApplyLogic.TryResolveChassisId(
                    em, shipEntity, ship.Team, ship.ShipLevel, branch, out string chassisId))
                return false;

            if (ShipStatApplyLogic.TryResolveFamilyForChassisId(chassisId, out family) && family != null)
                return true;

            // Titan hulls use MEGA_### — that prefix is not a PlanetShipFamilyConfig family.
            return TryResolveFamilyForMegaOrFallback(em, shipEntity, ship, out family);
        }

        /// <summary>
        /// Family catalog for a Titan (or any chassis whose id has no family prefix).
        /// Prefers the moon you are docked at, then the ghosted family index stamped on
        /// Titan purchase, then the previous L6 family, then home AstroEagle.
        /// Used so GEAR / card spin still have a shop catalog after buying a MEGA hull.
        /// </summary>
        static bool TryResolveFamilyForMegaOrFallback(
            EntityManager em,
            Entity shipEntity,
            in ShipState ship,
            out ShipFamilyDefinition family)
        {
            family = null;
            var config = ShipStatApplyLogic.Config;
            if (config == null)
                return false;

            // --- Docked moon shop ---
            if (em.HasComponent<ShipMoonDockState>(shipEntity))
            {
                int planetId = em.GetComponentData<ShipMoonDockState>(shipEntity).MoonPlanetId;
                if (planetId > 0 && TryFindPlanetById(em, planetId, out _, out var storePlanet))
                {
                    family = config.GetFamilyByConfigIndex(ResolveStoreFamilyConfigIndex(storePlanet))
                        ?.shipFamilyDefinition;
                    if (family != null)
                        return true;
                }
            }

            // --- Family index on the ship (Titan purchase writes the store planet's family) ---
            family = config.GetFamilyByConfigIndex(ship.ShipFamilyConfigIndex)?.shipFamilyDefinition;
            if (family != null)
                return true;

            // --- Previous L6 family after Titan death restore bookkeeping ---
            if (em.HasComponent<MegaShipState>(shipEntity))
            {
                var mega = em.GetComponentData<MegaShipState>(shipEntity);
                if (mega.IsMega)
                {
                    family = config.GetFamilyByConfigIndex(mega.PreviousFamilyIndex)?.shipFamilyDefinition;
                    if (family != null)
                        return true;
                }
            }

            family = config.GetFamilyByConfigIndex(PlanetShipFamilyAssignment.HomeFamilyConfigIndex)
                ?.shipFamilyDefinition;
            return family != null;
        }

        static bool HasComponentEquipped(EntityManager em, Entity shipEntity, string componentId)
        {
            if (!em.HasBuffer<EquippedEquipmentElement>(shipEntity))
                return false;

            var buf = em.GetBuffer<EquippedEquipmentElement>(shipEntity);
            for (int i = 0; i < buf.Length; i++)
            {
                var e = buf[i];
                if ((StoreItemType)e.ItemType != StoreItemType.ShipComponent)
                    continue;
                if (string.Equals(e.ComponentId.ToString(), componentId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Stable <c>PlanetId</c> of the moon this purchase is happening at.
        /// Docked moon wins. If the ship is somehow undocked, the team home is used
        /// so the loadout still has a world name. 0 only when neither planet exists.
        /// </summary>
        /// <param name="em">Server entity manager (store RPCs run on the server world).</param>
        /// <param name="shipEntity">Hull receiving the new gear row.</param>
        /// <returns>Ghosted planet id, or 0 when no planet can be resolved.</returns>
        static int ResolvePurchasePlanetId(EntityManager em, Entity shipEntity)
        {
            // --- Docked moon (the Orbit Menu the player is standing in) ---
            if (em.HasComponent<ShipMoonDockState>(shipEntity))
            {
                int planetId = em.GetComponentData<ShipMoonDockState>(shipEntity).MoonPlanetId;
                if (planetId > 0 && TryFindPlanetById(em, planetId, out _, out _))
                    return planetId;
            }

            // --- Team capital if the dock ghost has not arrived ---
            if (em.HasComponent<ShipState>(shipEntity))
            {
                var ship = em.GetComponentData<ShipState>(shipEntity);
                if (TryFindHomePlanet(em, ship.Team, out _, out var home))
                    return home.PlanetId;
            }

            return 0;
        }

        /// <summary>
        /// Family + rolled gun of the moon the ship is docked at (home if undocked / unknown).
        /// Stamped onto purchased drones so each drone keeps that planet's bullet type,
        /// not merely the family's Laserbolt fallback.
        /// </summary>
        static void ResolveDroneSource(
            EntityManager em,
            Entity shipEntity,
            out byte familyIndex,
            out byte bulletBankIndex)
        {
            familyIndex = PlanetShipFamilyAssignment.HomeFamilyConfigIndex;
            bulletBankIndex = PlanetShipFamilyAssignment.DefaultBulletBankIndex;

            if (em.HasComponent<ShipMoonDockState>(shipEntity))
            {
                int planetId = em.GetComponentData<ShipMoonDockState>(shipEntity).MoonPlanetId;
                if (planetId > 0 && TryFindPlanetById(em, planetId, out _, out var storePlanet))
                {
                    familyIndex = ResolveStoreFamilyConfigIndex(storePlanet);
                    bulletBankIndex = (byte)PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(
                        storePlanet.BulletBankIndex);
                    return;
                }
            }

            if (em.HasComponent<ShipState>(shipEntity))
            {
                var ship = em.GetComponentData<ShipState>(shipEntity);
                if (TryFindHomePlanet(em, ship.Team, out _, out var home))
                {
                    bulletBankIndex = home.BulletBankIndex;
                    return;
                }

                bulletBankIndex = ship.HullBulletBankIndex;
            }
        }

        static byte ResolveStoreFamilyConfigIndex(in PlanetState storePlanet)
        {
            return storePlanet.IsHomePlanet
                ? PlanetShipFamilyAssignment.HomeFamilyConfigIndex
                : (storePlanet.ShipFamilyConfigIndex > 0
                    ? storePlanet.ShipFamilyConfigIndex
                    : PlanetShipFamilyAssignment.HomeFamilyConfigIndex);
        }

        /// <summary>
        /// Cards and gear share one LOADOUT pool. Cap is ship level plus an optional
        /// rewarded bonus (<see cref="ShipLoadoutCapacity"/>).
        /// A fighter that died to turret fire used to stay in the equipment buffer at 0 HP:
        /// the swarm mesh hid, the menu drew an Empty row, and this check still counted
        /// the wreck. Strip those rows first, then count only living drones and real cards.
        /// </summary>
        static bool HasEmptyLoadoutSlot(EntityManager em, Entity shipEntity, int shipLevel)
        {
            // [TITAN-ORBIT] Purchase, spin, and take-card all come through here, including
            // while the ship is moon-docked (combat compact still runs, this covers a
            // wreck that has not been stripped yet this tick).
            DroneSwarmHitScan.CompactDestroyedDroneSlots(em, shipEntity);

            int bonus = 0;
            if (em.HasComponent<ShipLoadoutState>(shipEntity))
                bonus = em.GetComponentData<ShipLoadoutState>(shipEntity).LoadoutBonusSlots;
            int cap = ShipLoadoutCapacity.GetCap(shipLevel, bonus);
            // Same count the orbit menu reads off the ghost (0 HP drones do not own a slot).
            int used = ShipLoadoutOccupancy.Count(em, shipEntity);
            return used < cap;
        }

        /// <summary>
        /// Grants the match-only extra loadout slot after the client reports a completed
        /// rewarded ad (or remove-ads skip). Idempotent — a second claim is a no-op.
        /// [NETCODE] Trusts the client watch in v1; rate-limit is "already 1".
        /// </summary>
        public static bool TryClaimRewardedBonusSlotForNetworkId(
            EntityManager em,
            int networkId,
            out FixedString128Bytes message)
        {
            message = default;
            if (!TryGetOwnedShip(em, networkId, out var shipEntity))
            {
                message = "Ship not found.";
                return false;
            }

            if (!em.HasComponent<ShipLoadoutState>(shipEntity))
            {
                message = "No loadout.";
                return false;
            }

            var loadout = em.GetComponentData<ShipLoadoutState>(shipEntity);
            if (loadout.LoadoutBonusSlots >= ShipLoadoutCapacity.MaxBonusSlots)
            {
                message = "Bonus slot already unlocked.";
                return false;
            }

            loadout.LoadoutBonusSlots = ShipLoadoutCapacity.MaxBonusSlots;
            em.SetComponentData(shipEntity, loadout);
            message = "Bonus slot unlocked.";
            return true;
        }

        /// <summary>
        /// Level the docked moon store may sell: <c>min(ship, that planet)</c>.
        /// Prefers the moon the ship is actually docked at (authoritative, not client-sent).
        /// Falls back to <paramref name="storePlanetIdHint"/> then the team's home planet.
        /// </summary>
        static int ResolveStorePurchaseLevel(
            EntityManager em,
            Entity shipEntity,
            in ShipState ship,
            int storePlanetIdHint)
        {
            int shipLevel = math.max(1, ship.ShipLevel);
            int planetLevel = 0;

            // --- Docked moon first (where the Orbit Menu is open) ---
            if (em.HasComponent<ShipMoonDockState>(shipEntity))
            {
                int dockedId = em.GetComponentData<ShipMoonDockState>(shipEntity).MoonPlanetId;
                if (dockedId > 0 && TryFindPlanetById(em, dockedId, out _, out var docked))
                    planetLevel = math.max(1, docked.PlanetLevel);
            }

            // --- Explicit store planet (card RPCs already send this) ---
            if (planetLevel <= 0 && storePlanetIdHint > 0 &&
                TryFindPlanetById(em, storePlanetIdHint, out _, out var hinted))
                planetLevel = math.max(1, hinted.PlanetLevel);

            // --- Home planet if the ship is somehow undocked ---
            if (planetLevel <= 0 && TryFindHomePlanet(em, ship.Team, out _, out var home))
                planetLevel = math.max(1, home.PlanetLevel);

            if (planetLevel <= 0)
                planetLevel = 1;

            return StoreItemData.GetStorePurchaseLevel(shipLevel, planetLevel);
        }

        /// <summary>
        /// Appends a drone / rocket / mine into the equipment buffer.
        /// Slot count uses <paramref name="shipLevel"/>; drone ItemLevel uses
        /// <paramref name="purchaseLevel"/> (already capped to the docked planet).
        /// <paramref name="paidGems"/> is stamped so a later sell-back returns half
        /// of what this buy spent (0 when free-gear skipped the debit).
        /// </summary>
        static bool TryAddEquipmentItem(
            EntityManager em,
            Entity shipEntity,
            StoreItemType itemType,
            int shipLevel,
            int purchaseLevel,
            byte sourceFamilyConfigIndex,
            byte sourceBulletBankIndex,
            float paidGems,
            out FixedString128Bytes message)
        {
            message = default;
            if (!em.HasBuffer<EquippedEquipmentElement>(shipEntity))
                em.AddBuffer<EquippedEquipmentElement>(shipEntity);

            // [TITAN-ORBIT] Cards and gear share one LOADOUT pool capped at ship level.
            // Check before taking a buffer handle: the check strips dead drones, and a
            // handle taken earlier would point at freed buffer memory after RemoveAt.
            if (!HasEmptyLoadoutSlot(em, shipEntity, shipLevel))
            {
                message = "No empty loadout slot.";
                return false;
            }

            var buffer = em.GetBuffer<EquippedEquipmentElement>(shipEntity);

            int lockedLevel = math.max(1, purchaseLevel);
            int charges = StoreItemData.IsDrone(itemType)
                ? StoreItemData.GetDroneMaxHp(itemType, lockedLevel)
                : StoreItemData.GetPackSize(itemType);
            if (StoreItemData.IsDrone(itemType))
            {
                float hpMul = CardEffectQuery.GetMul(em, shipEntity, CardEffectKind.DroneHitPointsMul);
                charges = math.max(1, (int)math.round(charges * hpMul));
            }
            else if (itemType == StoreItemType.SmallRockets || itemType == StoreItemType.LargeRockets)
                charges += (int)math.round(CardEffectQuery.GetValue(em, shipEntity, CardEffectKind.RocketPackSizeAdd));
            else if (itemType == StoreItemType.SmallMines || itemType == StoreItemType.LargeMines)
                charges += (int)math.round(CardEffectQuery.GetValue(em, shipEntity, CardEffectKind.MinePackSizeAdd));
            // [TITAN-ORBIT] Drones, rockets, and mines lock ItemLevel to the store purchase
            // level (min of ship and planet). Damage/HP/cost already used this level; store
            // it so stats stay fixed after buy.
            int itemLevel = StoreItemData.IsLeveledStoreGood(itemType)
                ? lockedLevel
                : 0;
            FixedString64Bytes componentId = default;
            if (StoreItemData.IsDrone(itemType))
                componentId = BulletBankProfileUtility.FormatDroneSourceFamilyId(
                    sourceFamilyConfigIndex, sourceBulletBankIndex);
            // [TITAN-ORBIT] Every support row remembers the moon it was bought at so the
            // loadout can name that world (engines, drones, rockets, mines — not only guns).
            buffer.Add(new EquippedEquipmentElement
            {
                ItemType = (int)itemType,
                RemainingCharges = math.max(1, charges),
                ItemLevel = itemLevel,
                ComponentId = componentId,
                SourcePlanetId = ResolvePurchasePlanetId(em, shipEntity),
                // Sell-back reads this stamp. Free-gear writes 0 with Stamped = 1
                // so a later catalog fallback cannot pay out gems that were never spent.
                PaidGems = math.max(0f, paidGems),
                PaidGemsStamped = 1,
            });
            return true;
        }

        /// <summary>
        /// Appends a ship-family extra component. Slot count uses the ship;
        /// ItemLevel stores the planet-capped purchase level for Orbit Menu labels.
        /// <paramref name="paidGems"/> is stamped so a later sell-back returns half
        /// of what this buy spent (0 when free-gear skipped the debit).
        /// </summary>
        static bool TryAddShipComponentItem(
            EntityManager em,
            Entity shipEntity,
            string componentId,
            int shipLevel,
            int purchaseLevel,
            float paidGems,
            out FixedString128Bytes message)
        {
            message = default;
            if (!em.HasBuffer<EquippedEquipmentElement>(shipEntity))
                em.AddBuffer<EquippedEquipmentElement>(shipEntity);

            // Same dead-drone strip as support-item buys. Re-fetch the buffer after.
            if (!HasEmptyLoadoutSlot(em, shipEntity, shipLevel))
            {
                message = "No empty loadout slot.";
                return false;
            }

            var buffer = em.GetBuffer<EquippedEquipmentElement>(shipEntity);

            byte stampedBank = 0;
            // Docked moon's family. Home is 0 (1×). A later dock does not change this.
            ResolveDroneSource(em, shipEntity, out byte sourceFamily, out byte dockBank);
            if (!string.IsNullOrWhiteSpace(componentId))
            {
                // [TITAN-ORBIT] Ghost the gun this purchase adds to B-key.
                // Inherit weapons take the moon you are buying at (Ring stays Ring).
                // Walking "first planet of this family" stamped a sibling world's
                // Fireballs onto a Ring dock — two planets can share a family and
                // roll different guns. A unique authored bank still wins inside
                // ResolveBankIndexForComponent.
                int bank = BulletBankProfileUtility.ResolveBankIndexForComponent(
                    componentId, null, dockBank);
                stampedBank = BulletBankOwnership.ToStampedBulletBankPlusOne(bank);
            }

            buffer.Add(new EquippedEquipmentElement
            {
                ItemType = (int)StoreItemType.ShipComponent,
                RemainingCharges = 1,
                // [TITAN-ORBIT] Stamp the planet-capped purchase level so Orbit Menu loadout
                // can show "Lv 3" for a part bought on a level-3 moon.
                ItemLevel = math.max(1, purchaseLevel),
                ComponentId = componentId,
                StampedBulletBankPlusOne = stampedBank,
                // Same moon id drones get — a Cosmic Shark engine bought at Kryos stays "Kryos"
                // even after the ship docks somewhere else.
                SourcePlanetId = ResolvePurchasePlanetId(em, shipEntity),
                // This part's fleet roll. The hull's family does not replace it.
                SourceFamilyConfigIndex = sourceFamily,
                // Sell-back reads this stamp. Free-gear writes 0 with Stamped = 1
                // so a later catalog fallback cannot pay out gems that were never spent.
                PaidGems = math.max(0f, paidGems),
                PaidGemsStamped = 1,
            });
            return true;
        }

        static bool TryAddCard(
            EntityManager em,
            Entity shipEntity,
            string cardId,
            int shipLevel,
            out FixedString128Bytes message)
        {
            message = default;
            if (!em.HasBuffer<EquippedCardElement>(shipEntity))
                em.AddBuffer<EquippedCardElement>(shipEntity);

            // Dead drones share this pool. Strip them before the card is appended.
            if (!HasEmptyLoadoutSlot(em, shipEntity, shipLevel))
            {
                message = "No empty loadout slot.";
                return false;
            }

            var buffer = em.GetBuffer<EquippedCardElement>(shipEntity);

            buffer.Add(new EquippedCardElement { CardId = cardId });
            return true;
        }

        static float GetCardSpinCost(int spinCardTier)
        {
            int gemLevel = math.clamp(math.max(1, spinCardTier), 1, 24);
            return math.max(15f, 20f * gemLevel * gemLevel);
        }

        static List<CardData> BuildCardPoolForSpin(ShipFamilyDefinition family, int spinCardTier, int homePlanetLevel)
        {
            var pool = new List<CardData>();
            int tier = math.max(1, spinCardTier);
            foreach (var card in family.GetUpgradeCards())
            {
                if (card == null)
                    continue;
                if (math.max(1, card.cardLevel) != tier)
                    continue;
                if (homePlanetLevel < card.minHomePlanetLevel)
                    continue;
                pool.Add(card);
            }

            return pool;
        }

        static int GetRarityWeight(int rarity)
        {
            // Common 50%, Uncommon 27%, Rare 14%, Epic 7%, Legendary 2%.
            if (rarity <= 1) return 50;
            if (rarity == 2) return 27;
            if (rarity == 3) return 14;
            if (rarity == 4) return 7;
            return 2;
        }

        static CardData PickOneWeighted(List<CardData> pool, System.Random rng)
        {
            if (pool == null || pool.Count == 0)
                return null;

            int totalRarityWeight = 0;
            for (int rarity = 1; rarity <= 5; rarity++)
                totalRarityWeight += GetRarityWeight(rarity);

            int rarityRoll = rng.Next(0, math.max(1, totalRarityWeight));
            int selectedRarity = 1;
            int rarityAcc = 0;
            for (int rarity = 1; rarity <= 5; rarity++)
            {
                rarityAcc += GetRarityWeight(rarity);
                if (rarityRoll < rarityAcc)
                {
                    selectedRarity = rarity;
                    break;
                }
            }

            int matches = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                if ((int)pool[i].rarity == selectedRarity)
                    matches++;
            }

            if (matches > 0)
            {
                int pick = rng.Next(matches);
                int seen = 0;
                for (int i = 0; i < pool.Count; i++)
                {
                    if ((int)pool[i].rarity != selectedRarity)
                        continue;
                    if (seen == pick)
                        return pool[i];
                    seen++;
                }
            }

            return pool[rng.Next(pool.Count)];
        }

        static void SendContributedGemsResult(ref EntityCommandBuffer ecb, Entity connection, float amount)
        {
            var resultEntity = ecb.CreateEntity();
            ecb.AddComponent(resultEntity, new ContributedGemsResultRpc { Amount = amount });
            ecb.AddComponent(resultEntity, new SendRpcCommandRequest { TargetConnection = connection });
        }

        static void SendStoreResult(ref EntityCommandBuffer ecb, Entity connection, bool success, FixedString128Bytes message)
        {
            var resultEntity = ecb.CreateEntity();
            ecb.AddComponent(resultEntity, new OrbitStoreResultRpc
            {
                Success = (byte)(success ? 1 : 0),
                Message = message,
            });
            ecb.AddComponent(resultEntity, new SendRpcCommandRequest { TargetConnection = connection });
        }

        static void SendCardSpinOffer(
            ref EntityCommandBuffer ecb,
            Entity connection,
            bool success,
            FixedString64Bytes a,
            FixedString64Bytes b,
            FixedString64Bytes c)
        {
            var resultEntity = ecb.CreateEntity();
            ecb.AddComponent(resultEntity, new CardSpinOfferRpc
            {
                CardId0 = a,
                CardId1 = b,
                CardId2 = c,
                Success = (byte)(success ? 1 : 0),
            });
            ecb.AddComponent(resultEntity, new SendRpcCommandRequest { TargetConnection = connection });
        }
    }

    /// <summary>
    /// Retired level ladder (100 / 150 / 250 / 400 / 650 / 1200).
    /// Live buys charge <see cref="StatGemPricing"/> from <see cref="StatGemRates"/>.
    /// </summary>
    public static class MoonOrbitStorePricing
    {
        /// <summary>Old fixed ladder. Not used by the purchase debit or the orbit-tree pill.</summary>
        public static float GetShipUpgradeCost(int targetLevel)
        {
            switch (targetLevel)
            {
                case 2: return 100f;
                case 3: return 150f;
                case 4: return 250f;
                case 5: return 400f;
                case 6: return 650f;
                case 7: return 1200f;
                default: return 9999f;
            }
        }
    }
}
