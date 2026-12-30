using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Extended ship loadout replicated as ghost fields. Tracks consumables (rockets, mines),
    /// runtime bullet bank index, upgrade branch, and chassis index. Equipped cards and store
    /// equipment live in DynamicBuffers on the same ship entity. Server validates purchases via
    /// orbit-store RPC handlers; this struct holds the authoritative result.
    /// <para>
    /// [NETCODE] Must be baked on the starship ghost (<see cref="Authoring.StarshipGhostAuthoring"/>).
    /// Adding this component only at runtime does <b>not</b> replicate GhostFields — B-key
    /// <see cref="RuntimeBulletIndex"/> stays stuck at 0 on clients.
    /// </para>
    /// </summary>
    public struct ShipLoadoutState : IComponentData
    {
        // --- Type members ---
        /// <summary>Remaining homing rocket charges (store consumable).</summary>
        [GhostField] public int RocketCount;

        /// <summary>Remaining deployable mine charges.</summary>
        [GhostField] public int MineCount;

        /// <summary>
        /// Index into <c>BulletVfxBank</c> categories for current weapon VFX.
        /// B-key cycles via <see cref="ShipCycleBulletSystem"/>; wraps at CategoryCount.
        /// </summary>
        [GhostField] public int RuntimeBulletIndex;

        /// <summary>
        /// Orbit Menu Damage vs Heal. When true, fire uses the shared EnergySpheres heal bank
        /// instead of <see cref="RuntimeBulletIndex"/> (unless debug cycle-all is on).
        /// </summary>
        [GhostField] public bool HealingBulletsActive;

        /// <summary>Upgrade tree branch — selects chassis row from PlanetShipFamilyConfig.</summary>
        [GhostField] public int BranchIndex;

        /// <summary>Chassis variant within the family branch (visual + base stats).</summary>
        [GhostField] public int ChassisIndex;

        /// <summary>
        /// [TITAN-ORBIT] Server <c>ElapsedTime</c> when the next rocket may fire.
        /// Ghosted so the left-middle HUD can show the 5s reload without a separate RPC.
        /// 0 = ready.
        /// </summary>
        [GhostField] public double NextRocketFireTime;

        /// <summary>
        /// [TITAN-ORBIT] Server <c>ElapsedTime</c> when the next mine may be placed.
        /// Ghosted so the left-middle HUD can show the drop cooldown without a separate RPC.
        /// 0 = ready.
        /// </summary>
        [GhostField] public double NextMinePlaceTime;

        /// <summary>
        /// Extra loadout slots granted this match after a rewarded ad (0 or 1).
        /// [NETCODE] Ghosted so orbit UI and store buy gates match the server cap.
        /// Death does not clear this — only a new ship bake starts at 0.
        /// </summary>
        [GhostField] public int LoadoutBonusSlots;

        /// <summary>
        /// How many upgrade cards plus living gear currently fill the shared loadout.
        /// Destroyed drones (0 HP) are not included. 0 means every slot is free.
        /// [NETCODE] Ghosted on purpose. The equipment buffer is a predicted-owner
        /// dynamic buffer; shrinking it all the way to length 0 after a death forfeit
        /// can lag on the owning client, so the orbit menu would still see a full
        /// loadout and refuse the next drone or part. This int travels with the
        /// rest of <see cref="ShipLoadoutState"/> and is what the buy button trusts.
        /// Written once per server tick by <see cref="ShipLoadoutOccupancyPublishSystem"/>
        /// after purchases, discards, and the death clear have already run.
        /// </summary>
        [GhostField] public int OccupiedSlotCount;

        /// <summary>
        /// 0 until the server has published <see cref="OccupiedSlotCount"/> at least once.
        /// A baked ship starts at 0 slots, which would look "empty, go ahead and buy"
        /// before the first snapshot. Clients ignore the count while this is 0 and
        /// fall back to the equipment buffer they can already see.
        /// </summary>
        [GhostField] public byte OccupancyValid;
    }

    /// <summary>
    /// One equipped upgrade card in the ship's card buffer (supports multiple slots).
    /// [NETCODE] Uses a stable string id (same as <see cref="Data.CardData.GetStableCardId"/>) so
    /// orbit spin/take and UI sync do not need a separate int registry.
    /// </summary>
    public struct EquippedCardElement : IBufferElementData
    {
        /// <summary>Catalog card id from the ship family deck (e.g. AstroEagle_Engine_2_L).</summary>
        [GhostField] public FixedString64Bytes CardId;
    }

    /// <summary>One equipped store item with remaining charges (rockets, shields, etc.).</summary>
    public struct EquippedEquipmentElement : IBufferElementData
    {
        /// <summary>Store item type enum value.</summary>
        [GhostField] public int ItemType;

        /// <summary>Uses left before the item is consumed or removed.</summary>
        [GhostField] public int RemainingCharges;

        /// <summary>
        /// Store purchase level at buy time: <c>min(ship, docked planet)</c> for drones,
        /// rockets, mines, and extra components. [TITAN-ORBIT] All of them lock their stats
        /// to this level. A bought part does not grow when the ship levels or its abilities
        /// are upgraded (<see cref="Data.ShipComponentAbilityStats.LockedAt"/>).
        /// </summary>
        [GhostField] public int ItemLevel;

        /// <summary>
        /// Ship-part catalog id, or <c>DroneFam:{family}:{bank}</c> for drones
        /// (purchase-planet family plus that planet's rolled gun).
        /// </summary>
        [GhostField] public FixedString64Bytes ComponentId;

        /// <summary>
        /// Purchased weapon's <c>BulletVfxBank</c> index plus one.
        /// 0 means unset (older buys resolve from the live planet roll).
        /// Stamped at purchase so client prediction and the server agree on the
        /// B-key row even when that source planet is not in the client's ghost set.
        /// </summary>
        [GhostField] public byte StampedBulletBankPlusOne;

        /// <summary>
        /// <c>PlanetState.PlanetId</c> of the moon this row was bought at.
        /// 0 means an older buy from before the stamp — the Orbit Menu then tries
        /// a unique family-and-gun match, and hides the world name if two planets
        /// could both be the source. Ghosted so every client paints the same
        /// place name (Helios, Aetheris, …) without a separate name string.
        /// </summary>
        [GhostField] public int SourcePlanetId;

        /// <summary>
        /// Planet family slot this ship component was bought from.
        /// <see cref="Data.MegaShipStatsCalculator.ResolveFleetBonuses"/> turns it
        /// into that moon's fleet multipliers. Those multipliers scale this row
        /// only — the hull and every other part keep their own family roll.
        /// 0 is home (exactly 1×) and also older buys from before the stamp.
        /// One byte, not the 19 multipliers: client and server both recompute
        /// the roll from the match seed.
        /// </summary>
        [GhostField] public byte SourceFamilyConfigIndex;

        /// <summary>
        /// Gems actually spent when this row was bought. 0 when free-gear skipped
        /// the debit. Sell-back returns half of this amount.
        /// [NETCODE] Quantized to 0.01 so a fractional drone sticker survives the ghost.
        /// </summary>
        [GhostField(Quantization = 100)] public float PaidGems;

        /// <summary>
        /// 1 when <see cref="PaidGems"/> was written at purchase. 0 on older rows
        /// bought before the stamp — sell-back then recomputes the catalog price
        /// from <see cref="ItemLevel"/> instead of treating 0 as a free buy.
        /// </summary>
        [GhostField] public byte PaidGemsStamped;
    }

    /// <summary>
    /// Placeholder server system for ship upgrades from orbit store UI. Full parity builds send
    /// PurchaseShipUpgradeCommand RPCs from MoonOrbitStoreSystem instead of polling here.
    /// World: ServerSimulation.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    public partial struct ShipUpgradeSystem : ISystem
    {
        /// <summary>Intentionally empty — upgrade validation lives in RPC handlers today.</summary>
        public void OnUpdate(ref SystemState state)
        {
            // [TITAN-ORBIT] Server validates upgrades via RPC; this system reserves a future hook.
        }
    }
}
