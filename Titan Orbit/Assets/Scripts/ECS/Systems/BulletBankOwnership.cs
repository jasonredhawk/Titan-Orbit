using System.Collections.Generic;
using TitanOrbit;
using TitanOrbit.Data;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// One HUD / cycle row: a <c>BulletVfxBank</c> category the ship may show, plus whether
    /// production mode would allow it (hull default or a purchased weapon).
    /// </summary>
    public struct VisibleBankRow
    {
        /// <summary>Category index into <see cref="BulletVfxBank"/>.</summary>
        public int BankIndex;

        /// <summary>True when this bank is on the hull or a purchased weapon component.</summary>
        public bool IsOwned;

        /// <summary>
        /// True for the hull family's fleet gun. Regular hulls: the first owned
        /// row (planet-stamped type). Titans: the second row, after the original
        /// catalog gun. The HUD labels this tile with the local ship family, not
        /// "whoever authored the bank first". When the Titan gun and the family
        /// gun are the same bank, the row is the original type instead.
        /// </summary>
        public bool IsHullDefault;

        /// <summary>
        /// True for a Titan's authored Gun-class bank (usually "Bullets").
        /// First owned row so a Titan spawns on that catalog type, then B-key
        /// reaches the ship-family weapon (Laserbolt on Astro Eagle).
        /// </summary>
        public bool IsTitanOriginal;
    }

    /// <summary>
    /// One reason a ship can fire a bullet type: its own gun, or one bought weapon.
    /// Filled by <see cref="BulletBankOwnership.CollectBankSources"/> for the WEAPONS rollover.
    /// </summary>
    public struct BankSource
    {
        /// <summary>True for a weapon bought in the Orbit Menu. False for the hull's own gun.</summary>
        public bool IsPurchased;

        /// <summary>True for the catalog gun built into a Titan.</summary>
        public bool IsTitanOriginal;

        /// <summary>
        /// Planet family slot whose bonuses apply (0 = home, no bonuses). The hull's family
        /// for its own gun, or the purchase stamp for a bought weapon.
        /// </summary>
        public int FamilyConfigIndex;

        /// <summary>Planet the weapon was bought at. 0 when nothing stamped it (hull guns, old gear).</summary>
        public int PlanetId;

        /// <summary>Gun that planet sells. With the family, it can name the planet when there is no stamp.</summary>
        public int PlanetBankIndex;

        /// <summary>Catalog id of the bought weapon. Null for the hull's own gun.</summary>
        public string ComponentId;
    }

    /// <summary>
    /// Owned damage banks. Regular hulls: family fleet gun, then each purchased
    /// weapon. Titans: original catalog Gun bank (Bullets) first, then the
    /// ship-family fleet gun when that type is different, then purchases.
    /// Heal / EnergySpheres is never in the production set. Cycle-all
    /// (GameManager Test) walks every non-reserved catalog category so B and
    /// the HUD stay on the same list.
    /// </summary>
    public static class BulletBankOwnership
    {
        static readonly List<int> s_Scratch = new List<int>(8);

        /// <summary>
        /// Fills <paramref name="dest"/> with unique owned damage bank indices.
        /// Titans: original catalog gun, then the family fleet gun, then purchases.
        /// Regular hulls: family fleet, then purchases. Returns how many were written.
        /// </summary>
        public static int CollectOwnedDamageBanks(
            EntityManager em,
            Entity shipEntity,
            int[] dest)
        {
            if (dest == null || dest.Length == 0)
                return 0;

            s_Scratch.Clear();
            var config = PlanetShipFamilyConfig.LoadDefault();
            ResolveHullDefault(em, shipEntity, config, out _, out int hullBank);

            // --- Titan original gun first ---
            // [TITAN-ORBIT] Do not sort. Spawn and B-key start on catalog "Bullets",
            // then the ship-family weapon, then purchases. Skipped when it matches
            // the family fleet (one row, not a duplicate). Regular hulls skip this.
            if (TryResolveMegaOriginalGunBank(em, shipEntity, out int titanGun))
                AddUniqueDamageBank(s_Scratch, titanGun);

            // --- Family fleet ---
            // Planet-stamped HullBulletBankIndex wins; family Laserbolt is the
            // fallback. Sanitize remaps heal / rocket authors to 0 so this always
            // yields a damage bank. On a Titan this is the second owned row.
            AddUniqueDamageBank(s_Scratch, hullBank);
            if (s_Scratch.Count == 0)
                s_Scratch.Add(0);

            if (em.HasBuffer<EquippedEquipmentElement>(shipEntity))
            {
                var equipment = em.GetBuffer<EquippedEquipmentElement>(shipEntity);
                for (int i = 0; i < equipment.Length; i++)
                {
                    EquippedEquipmentElement item = equipment[i];
                    if ((StoreItemType)item.ItemType != StoreItemType.ShipComponent)
                        continue;

                    string id = item.ComponentId.ToString();
                    if (!IsPurchasedWeaponComponent(id))
                        continue;

                    AddUniqueDamageBank(
                        s_Scratch,
                        ResolveEquippedWeaponBank(em, item, id, config, hullBank));
                }
            }

            int count = 0;
            for (int i = 0; i < s_Scratch.Count && count < dest.Length; i++)
                dest[count++] = s_Scratch[i];
            return count;
        }

        /// <summary>
        /// Banks the HUD lists right now. Production = a Titan's original catalog
        /// gun (when this hull is a Titan), then the family fleet gun, then
        /// purchased weapons. Cycle-all = every non-reserved catalog category
        /// (same walk as B).
        /// </summary>
        /// <param name="em">World that owns <paramref name="shipEntity"/> (client ghost or server).</param>
        /// <param name="shipEntity">Local ship whose loadout we read.</param>
        /// <param name="dest">Caller-owned buffer. Writes stop at dest.Length.</param>
        /// <returns>How many rows were written.</returns>
        public static int CollectVisibleBankRows(
            EntityManager em,
            Entity shipEntity,
            VisibleBankRow[] dest)
        {
            if (dest == null || dest.Length == 0)
                return 0;

            int[] owned = s_OwnedScratch;
            int ownedCount = CollectOwnedDamageBanks(em, shipEntity, owned);
            int hullBank = ResolveHullDefaultBank(em, shipEntity);
            bool hasTitanGun = TryResolveMegaOriginalGunBank(em, shipEntity, out int titanGun);

            if (!TitanOrbitDebugFlags.CycleAllBulletBanks)
            {
                int count = 0;
                for (int i = 0; i < ownedCount && count < dest.Length; i++)
                    dest[count++] = MakeVisibleRow(owned[i], true, hullBank, hasTitanGun, titanGun);

                return count;
            }

            // --- Test / cycle-all ---
            // B and the HUD must walk the same catalog. Owned-only tiles parked the
            // caret on the hull gun while fire used EnergySpheres / empty banks —
            // looked like every owned weapon had jammed.
            var bank = BulletVfxBank.LoadDefault();
            int categoryCount = bank != null ? bank.CategoryCount : 0;
            int written = 0;
            for (int i = 0; i < categoryCount && written < dest.Length; i++)
            {
                if (BulletBankProfileUtility.IsStoreReservedBankIndex(i))
                    continue;

                bool isOwned = false;
                for (int o = 0; o < ownedCount; o++)
                {
                    if (owned[o] == i)
                    {
                        isOwned = true;
                        break;
                    }
                }

                dest[written++] = MakeVisibleRow(i, isOwned, hullBank, hasTitanGun, titanGun);
            }

            return written;
        }

        /// <summary>
        /// True when a HUD click / SetBulletBank may write this index onto the ship.
        /// Cycle-all accepts any non-reserved catalog bank. Production requires ownership.
        /// </summary>
        public static bool IsSelectableBank(EntityManager em, Entity shipEntity, int bankIndex)
        {
            if (bankIndex < 0)
                return false;
            if (BulletBankProfileUtility.IsStoreReservedBankIndex(bankIndex))
                return false;

            if (TitanOrbitDebugFlags.CycleAllBulletBanks)
            {
                var bank = BulletVfxBank.LoadDefault();
                int categoryCount = bank != null ? bank.CategoryCount : 0;
                return bankIndex < categoryCount;
            }

            int[] owned = s_OwnedScratch;
            int ownedCount = CollectOwnedDamageBanks(em, shipEntity, owned);
            for (int i = 0; i < ownedCount; i++)
            {
                if (owned[i] == bankIndex)
                    return true;
            }

            return false;
        }

        /// <summary>Next owned damage bank after <paramref name="current"/>, or current when only one.</summary>
        public static int NextOwnedDamageBank(EntityManager em, Entity shipEntity, int current)
        {
            int[] dest = s_NextScratch;
            int count = CollectOwnedDamageBanks(em, shipEntity, dest);
            if (count <= 0)
                return current < 0 ? 0 : current;
            if (count == 1)
                return dest[0];

            int idx = 0;
            for (int i = 0; i < count; i++)
            {
                if (dest[i] == current)
                {
                    idx = i;
                    break;
                }
            }

            return dest[(idx + 1) % count];
        }

        /// <summary>
        /// Next bank on the same list the Weapons HUD paints. Production walks a
        /// Titan's original gun, then the family fleet gun, then purchases.
        /// Cycle-all walks every non-reserved catalog row.
        /// When <paramref name="current"/> is missing from that list, treat the caret
        /// as parked on the first row (same as the HUD) and step to the second.
        /// </summary>
        /// <param name="em">World that owns <paramref name="shipEntity"/>.</param>
        /// <param name="shipEntity">Ship whose visible banks we walk.</param>
        /// <param name="current">Bank the player is on (runtime index or optimistic HUD caret).</param>
        /// <returns>The next visible bank, or <paramref name="current"/> when the list is empty.</returns>
        public static int NextVisibleBank(EntityManager em, Entity shipEntity, int current)
        {
            // --- Same rows as BulletTypeHUD ---
            // [TITAN-ORBIT] B and the left-side WEAPONS strip must share this walk.
            // NextOwnedDamageBank is production-only; cycle-all used a catalog increment
            // that could land on a row the 16-tile HUD never painted.
            int count = CollectVisibleBankRows(em, shipEntity, s_VisibleScratch);
            if (count <= 0)
                return current < 0 ? 0 : current;
            if (count == 1)
                return s_VisibleScratch[0].BankIndex;

            // --- Find the live row ---
            // Missing current → idx 0. HUD already parks the caret there, so B
            // advances to row 1 instead of snapping to a type the player thinks
            // they already have selected.
            int idx = 0;
            for (int i = 0; i < count; i++)
            {
                if (s_VisibleScratch[i].BankIndex == current)
                {
                    idx = i;
                    break;
                }
            }

            return s_VisibleScratch[(idx + 1) % count].BankIndex;
        }

        static readonly int[] s_NextScratch = new int[16];

        /// <summary>
        /// Scratch for <see cref="NextVisibleBank"/>. Length matches
        /// <c>BulletTypeHUD</c> MaxRows so B cannot pick a bank the strip never shows.
        /// </summary>
        static readonly VisibleBankRow[] s_VisibleScratch = new VisibleBankRow[16];

        /// <summary>Scratch for ownership checks shared by visible-row and selectable helpers.</summary>
        static readonly int[] s_OwnedScratch = new int[16];

        /// <summary>
        /// True for a Moon Orbit extra part that should add a fire-type row.
        /// Name match plus Part Profile (Weapon Bullet / Cannon / …) so family-prefixed
        /// store ids like CosmicShark_Gun_2 still count.
        /// </summary>
        static bool IsPurchasedWeaponComponent(string componentId)
        {
            if (string.IsNullOrWhiteSpace(componentId))
                return false;
            if (ShipComponentAbilityStats.IsWeaponComponent(componentId))
                return true;

            string partType = ShipComponentAbilityStats.ResolvePartTypeForSuggestedStats(componentId);
            return ShipFamilyPartTypes.IsWeapon(partType);
        }

        /// <summary>
        /// Bank for an unstamped weapon id. New buys do not call this — they stamp
        /// the docked moon in <c>TryAddShipComponentItem</c>. Kept for older gear
        /// that still has to walk the family's planet.
        /// </summary>
        public static int ResolveBankForPurchasedComponent(
            EntityManager em,
            Entity shipEntity,
            string componentId)
        {
            var config = PlanetShipFamilyConfig.LoadDefault();
            int hullBank = ResolveHullDefaultBank(em, shipEntity);
            return ResolvePurchasedWeaponBank(em, componentId, config, hullBank);
        }

        /// <summary>Ghost stamp: bank index plus one. 0 is reserved for "not stamped".</summary>
        public static byte ToStampedBulletBankPlusOne(int bankIndex)
        {
            int sanitized = PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(bankIndex);
            if (sanitized < 0)
                sanitized = 0;
            if (sanitized > 254)
                sanitized = 254;
            return (byte)(sanitized + 1);
        }

        /// <summary>
        /// Purchased weapon row. The purchase stamp wins so client and server list
        /// the same B-key bank. Older gear (stamp 0) still walks the source planet.
        /// </summary>
        static int ResolveEquippedWeaponBank(
            EntityManager em,
            in EquippedEquipmentElement item,
            string componentId,
            PlanetShipFamilyConfig config,
            int hullBank)
        {
            if (item.StampedBulletBankPlusOne > 0)
            {
                return PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(
                    item.StampedBulletBankPlusOne - 1);
            }

            return ResolvePurchasedWeaponBank(em, componentId, config, hullBank);
        }

        /// <summary>
        /// Unstamped (older) inherit guns walk the first planet of that family.
        /// New purchases do not use this — they stamp the docked moon's rolled gun
        /// in <c>MoonOrbitStoreSystem</c> so a Ring dock cannot pick up a sibling
        /// world's Fireballs. Buying a Cosmic Shark gun at a Fireballs world while
        /// flying a Laserbolt home hull must add Fireballs to B-key.
        /// </summary>
        static int ResolvePurchasedWeaponBank(
            EntityManager em,
            string componentId,
            PlanetShipFamilyConfig config,
            int hullFallback)
        {
            if (!BulletBankProfileUtility.TryFindComponentInAnyFamily(
                    componentId, out ShipFamilyComponentEntry entry, out ShipFamilyDefinition family,
                    out int familyIndex, config))
            {
                return BulletBankProfileUtility.ResolveBankIndexForComponent(
                    componentId, config, hullFallback);
            }

            int sourceBank = ResolvePlanetBankForFamilyIndex(em, familyIndex, hullFallback);
            return BulletBankProfileUtility.ResolveBankIndexForComponentEntry(entry, family, sourceBank);
        }

        /// <summary>
        /// One planet-bank map per world. A single shared array let client LateUpdate
        /// overwrite the server's map in the same frame, so the server thought the
        /// ship only owned the hull gun and rolled B back.
        /// </summary>
        struct FamilyPlanetBankCache
        {
            public World World;
            public int Frame;
            public int[] Banks;
        }

        static FamilyPlanetBankCache s_PlanetBanks0;
        static FamilyPlanetBankCache s_PlanetBanks1;

        /// <summary>
        /// One planet walk per frame: family config index → that world's rolled gun.
        /// Home family (0) is always Laserbolt. Missing neutrals fall back to
        /// <paramref name="hullFallback"/>.
        /// </summary>
        static int ResolvePlanetBankForFamilyIndex(EntityManager em, int familyIndex, int hullFallback)
        {
            if (familyIndex <= PlanetShipFamilyAssignment.HomeFamilyConfigIndex)
                return PlanetShipFamilyAssignment.DefaultBulletBankIndex;

            EnsureFamilyPlanetBanks(em);
            int[] banks = PlanetBankSlot(em.World).Banks;
            if (banks != null
                && familyIndex >= 0
                && familyIndex < banks.Length
                && banks[familyIndex] >= 0)
            {
                return PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(
                    banks[familyIndex]);
            }

            return hullFallback >= 0
                ? PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(hullFallback)
                : PlanetShipFamilyAssignment.DefaultBulletBankIndex;
        }

        static ref FamilyPlanetBankCache PlanetBankSlot(World world)
        {
            if (s_PlanetBanks0.World == null || s_PlanetBanks0.World == world)
                return ref s_PlanetBanks0;
            return ref s_PlanetBanks1;
        }

        static void EnsureFamilyPlanetBanks(EntityManager em)
        {
            World world = em.World;
            int frame = Time.frameCount;
            ref FamilyPlanetBankCache slot = ref PlanetBankSlot(world);
            if (slot.World == world
                && slot.Frame == frame
                && slot.Banks != null)
                return;

            // Client Instantiates window: do not gather planets (and do not replace
            // this world's last good map with an empty client query).
            if (world != null && world.IsClient() && ClientJoinSettleCache.ShouldSkipMapBodyQueries)
                return;

            slot.World = world;
            slot.Frame = frame;
            if (slot.Banks == null)
                slot.Banks = new int[16];
            for (int i = 0; i < slot.Banks.Length; i++)
                slot.Banks[i] = -1;
            slot.Banks[PlanetShipFamilyAssignment.HomeFamilyConfigIndex] =
                PlanetShipFamilyAssignment.DefaultBulletBankIndex;

            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<PlanetState>());
            using var states = query.ToComponentDataArray<PlanetState>(Allocator.Temp);
            for (int i = 0; i < states.Length; i++)
            {
                var planet = states[i];
                int idx = planet.IsHomePlanet
                    ? PlanetShipFamilyAssignment.HomeFamilyConfigIndex
                    : planet.ShipFamilyConfigIndex;
                if (idx < 0 || idx >= slot.Banks.Length)
                    continue;
                if (slot.Banks[idx] >= 0)
                    continue;
                slot.Banks[idx] = planet.IsHomePlanet
                    ? PlanetShipFamilyAssignment.DefaultBulletBankIndex
                    : PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(planet.BulletBankIndex);
            }
        }

        /// <summary>
        /// One HUD row. A Titan's catalog gun wins the original flag even when it
        /// shares an index with the family stamp, so that single tile stays Bullets.
        /// </summary>
        static VisibleBankRow MakeVisibleRow(
            int bankIndex,
            bool isOwned,
            int hullBank,
            bool hasTitanGun,
            int titanGun)
        {
            bool isTitanOriginal = hasTitanGun && bankIndex == titanGun;
            return new VisibleBankRow
            {
                BankIndex = bankIndex,
                IsOwned = isOwned,
                IsTitanOriginal = isTitanOriginal,
                IsHullDefault = bankIndex == hullBank && !isTitanOriginal
            };
        }

        static void AddUniqueDamageBank(List<int> list, int bankIndex)
        {
            if (bankIndex < 0 ||
                BulletBankProfileUtility.IsHealBankIndex(bankIndex) ||
                BulletBankProfileUtility.IsStoreReservedBankIndex(bankIndex))
                return;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] == bankIndex)
                    return;
            }

            list.Add(bankIndex);
        }

        /// <summary>
        /// Family fleet gun stamped on this hull (planet roll, or Laserbolt when
        /// the stamp is missing). Titans also own this bank as the second B-key
        /// row; they spawn on the original catalog gun
        /// (<see cref="ResolveDefaultSelectedBank"/>).
        /// </summary>
        /// <param name="em">World that owns <paramref name="shipEntity"/>.</param>
        /// <param name="shipEntity">Ship whose <c>ShipState</c> stamp we read.</param>
        /// <returns>Sanitized <c>BulletVfxBank</c> index (Laserbolt when the stamp is missing).</returns>
        public static int ResolveHullDefaultBank(EntityManager em, Entity shipEntity)
        {
            var config = PlanetShipFamilyConfig.LoadDefault();
            ResolveHullDefault(em, shipEntity, config, out _, out int hullBank);
            return hullBank;
        }

        /// <summary>
        /// Bank written onto <c>RuntimeBulletIndex</c> when a hull is first applied.
        /// Titans start on the original catalog Bullets type. Regular hulls start
        /// on the family fleet gun.
        /// </summary>
        /// <param name="em">World that owns <paramref name="shipEntity"/>.</param>
        /// <param name="shipEntity">Ship whose spawn fire type we resolve.</param>
        /// <returns>Sanitized <c>BulletVfxBank</c> index.</returns>
        public static int ResolveDefaultSelectedBank(EntityManager em, Entity shipEntity)
        {
            if (TryResolveMegaOriginalGunBank(em, shipEntity, out int titanGun))
                return titanGun;
            return ResolveHullDefaultBank(em, shipEntity);
        }

        /// <summary>
        /// Family whose weapon meshes belong on this B-key / HUD bank.
        /// Hull default → this ship's family. Purchased foreign guns → that extra's
        /// family. Cycle-all then walks the planet that rolled the bank, then the
        /// rare unique authored default (Laserbolt is shared, so it never wins there).
        /// </summary>
        public static bool TryResolveFamilyForBank(
            EntityManager em,
            Entity shipEntity,
            int bankIndex,
            out ShipFamilyDefinition family)
        {
            family = null;
            if (shipEntity == Entity.Null || em == default || !em.Exists(shipEntity))
                return false;

            var config = PlanetShipFamilyConfig.LoadDefault();
            ResolveHullDefault(em, shipEntity, config, out ShipFamilyDefinition hullFamily, out int hullBank);

            // --- Hull fleet gun ---
            // [TITAN-ORBIT] Same bank as spawn keeps host guns. A purchased Laserbolt
            // on a Fireballs hull is a different row and must not land here.
            if (bankIndex == hullBank && hullFamily != null)
            {
                family = hullFamily;
                return true;
            }

            // --- Purchased weapon extras ---
            // Buying CosmicShark_Weapon_2 at a Fireballs world adds Fireballs to B-key;
            // cycling there restyles every barrel to that family's catalog guns.
            if (em.HasBuffer<EquippedEquipmentElement>(shipEntity))
            {
                var equipment = em.GetBuffer<EquippedEquipmentElement>(shipEntity);
                for (int i = 0; i < equipment.Length; i++)
                {
                    EquippedEquipmentElement item = equipment[i];
                    if ((StoreItemType)item.ItemType != StoreItemType.ShipComponent)
                        continue;

                    string id = item.ComponentId.ToString();
                    if (!IsPurchasedWeaponComponent(id))
                        continue;
                    if (ResolveEquippedWeaponBank(em, item, id, config, hullBank) != bankIndex)
                        continue;
                    if (!BulletBankProfileUtility.TryFindComponentInAnyFamily(
                            id, out _, out ShipFamilyDefinition extraFamily, out _, config)
                        || extraFamily == null)
                        continue;

                    family = extraFamily;
                    return true;
                }
            }

            // Cycle-all banks with no purchased extra keep the current meshes.
            // A planet gather from presentation LateUpdate used to overwrite the
            // shared per-frame cache and made the server think only the hull gun
            // was owned — B then snapped back to the default type.
            return false;
        }

        /// <summary>
        /// Lists where one bullet type on this ship came from: the hull's own gun, each
        /// bought weapon that fires it, or both. The WEAPONS rollover reads this to name
        /// the planet and to look up that planet's family bonuses.
        /// Presentation only. Nothing in combat calls it.
        /// </summary>
        /// <param name="em">World that owns <paramref name="shipEntity"/>.</param>
        /// <param name="shipEntity">Ship whose loadout we read.</param>
        /// <param name="bankIndex">Bullet type (<c>BulletVfxBank</c> row) being described.</param>
        /// <param name="dest">Caller-owned list. Cleared, then filled hull first.</param>
        /// <returns>How many sources were found. 0 for a test-mode type the ship does not own.</returns>
        public static int CollectBankSources(
            EntityManager em,
            Entity shipEntity,
            int bankIndex,
            List<BankSource> dest)
        {
            if (dest == null)
                return 0;
            dest.Clear();
            if (shipEntity == Entity.Null || em == default || !em.Exists(shipEntity))
                return 0;

            var config = PlanetShipFamilyConfig.LoadDefault();
            ResolveHullDefault(em, shipEntity, config, out _, out int hullBank);
            int hullFamily = em.HasComponent<ShipState>(shipEntity)
                ? em.GetComponentData<ShipState>(shipEntity).ShipFamilyConfigIndex
                : PlanetShipFamilyAssignment.HomeFamilyConfigIndex;

            // --- The hull's own gun ---
            // Same order as MakeVisibleRow: a Titan's catalog gun wins the tile when it
            // shares a type with the family gun, because that is what the barrels fire.
            bool titanGun = TryResolveMegaOriginalGunBank(em, shipEntity, out int titanBank)
                && bankIndex == titanBank;
            if (titanGun || bankIndex == hullBank)
            {
                dest.Add(new BankSource
                {
                    IsTitanOriginal = titanGun,
                    FamilyConfigIndex = hullFamily,
                    // The hull has no planet stamp. Family plus this gun is the best match.
                    PlanetBankIndex = hullBank,
                });
            }

            // --- Bought weapons ---
            // Each one keeps the planet and family roll it was bought with.
            if (em.HasBuffer<EquippedEquipmentElement>(shipEntity))
            {
                var equipment = em.GetBuffer<EquippedEquipmentElement>(shipEntity);
                for (int i = 0; i < equipment.Length; i++)
                {
                    EquippedEquipmentElement item = equipment[i];
                    if ((StoreItemType)item.ItemType != StoreItemType.ShipComponent)
                        continue;

                    string id = item.ComponentId.ToString();
                    if (!IsPurchasedWeaponComponent(id))
                        continue;
                    if (ResolveEquippedWeaponBank(em, item, id, config, hullBank) != bankIndex)
                        continue;

                    dest.Add(new BankSource
                    {
                        IsPurchased = true,
                        FamilyConfigIndex = item.SourceFamilyConfigIndex,
                        PlanetId = item.SourcePlanetId,
                        PlanetBankIndex = bankIndex,
                        ComponentId = id,
                    });
                }
            }

            return dest.Count;
        }

        /// <summary>
        /// Authored fire-power base and per-extra for the family weapon on this bank.
        /// Does not Extra-Level. A purchased gear weapon uses that part's numbers.
        /// The inherited planet fleet gun uses the family's Weapon row.
        /// Regular ships do not read this for live shots.
        /// </summary>
        /// <param name="em">World that owns <paramref name="shipEntity"/>.</param>
        /// <param name="shipEntity">Ship whose loadout and family stamp we read.</param>
        /// <param name="bankIndex">B-key bank being fired.</param>
        /// <param name="baseFirePower">Catalog fire power before Extra Level.</param>
        /// <param name="perExtraLevel">Catalog fire power added once per Extra Level step.</param>
        /// <returns>True when this bank is a family weapon with a usable fire-power row.</returns>
        public static bool TryGetFamilyWeaponFirepowerParts(
            EntityManager em,
            Entity shipEntity,
            int bankIndex,
            out float baseFirePower,
            out float perExtraLevel)
        {
            baseFirePower = 0f;
            perExtraLevel = 0f;
            if (!TryGetFamilyWeaponCatalogStats(em, shipEntity, bankIndex, out ShipComponentAbilityStats stats))
                return false;
            baseFirePower = stats.firePower;
            perExtraLevel = stats.firePowerPerExtraLevel;
            return true;
        }

        /// <summary>
        /// Authored family-weapon stat block for this bank, before Extra Level.
        /// Gear-slot guns use that part. The inherited planet gun uses the family's Weapon row.
        /// </summary>
        public static bool TryGetFamilyWeaponCatalogStats(
            EntityManager em,
            Entity shipEntity,
            int bankIndex,
            out ShipComponentAbilityStats stats)
        {
            stats = default;
            if (shipEntity == Entity.Null || em == default || !em.Exists(shipEntity) || bankIndex < 0)
                return false;

            var config = PlanetShipFamilyConfig.LoadDefault();
            int hullBank = ResolveHullDefaultBank(em, shipEntity);

            // --- Gear-slot weapon ---
            // [TITAN-ORBIT] A gun bought at another planet keeps that part's base and per-extra.
            // The hull sum still ignores this damage; only the selected bank's bullets use it.
            if (em.HasBuffer<EquippedEquipmentElement>(shipEntity))
            {
                var equipment = em.GetBuffer<EquippedEquipmentElement>(shipEntity);
                for (int i = 0; i < equipment.Length; i++)
                {
                    EquippedEquipmentElement item = equipment[i];
                    if ((StoreItemType)item.ItemType != StoreItemType.ShipComponent)
                        continue;

                    string id = item.ComponentId.ToString();
                    if (!IsPurchasedWeaponComponent(id))
                        continue;
                    if (ResolveEquippedWeaponBank(em, item, id, config, hullBank) != bankIndex)
                        continue;
                    if (!ShipFamilyStatsCalculator.TryResolveComponentStats(
                            null, id, out ShipComponentAbilityStats part))
                        continue;
                    if (part.firePower <= 0.01f && part.firePowerPerExtraLevel <= 0.01f)
                        continue;

                    stats = part;
                    return true;
                }
            }

            // --- Inherited family fleet gun ---
            // No purchase required. The planet's Weapon row is the bullet the Titan inherits.
            if (bankIndex != hullBank)
                return false;
            if (!TryResolveFamilyForBank(em, shipEntity, bankIndex, out ShipFamilyDefinition family)
                || family == null)
                return false;
            if (!TryGetFamilyFleetWeaponStats(family, out ShipComponentAbilityStats fleet))
                return false;
            if (fleet.firePower <= 0.01f && fleet.firePowerPerExtraLevel <= 0.01f)
                return false;

            stats = fleet;
            return true;
        }

        /// <summary>
        /// The family's fleet gun: the <c>Weapon</c> row, or the first weapon part that authored fire power.
        /// </summary>
        static bool TryGetFamilyFleetWeaponStats(
            ShipFamilyDefinition family,
            out ShipComponentAbilityStats stats)
        {
            stats = default;
            if (family == null)
                return false;

            if (family.TryGetStatsForComponent("Weapon", out stats)
                && (stats.firePower > 0.01f || stats.firePowerPerExtraLevel > 0.01f))
                return true;

            if (family.components == null)
                return false;

            for (int i = 0; i < family.components.Count; i++)
            {
                ShipFamilyComponentEntry entry = family.components[i];
                if (entry == null || string.IsNullOrWhiteSpace(entry.componentId))
                    continue;
                if (!ShipComponentAbilityStats.IsWeaponComponent(entry.componentId))
                    continue;
                if (entry.stats.firePower <= 0.01f && entry.stats.firePowerPerExtraLevel <= 0.01f)
                    continue;

                stats = entry.stats;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Authored Titan Gun-class bank (usually "Bullets") for this MEGA hull.
        /// False on regular family ships or when the catalog row is missing.
        /// </summary>
        /// <param name="em">World that owns <paramref name="shipEntity"/>.</param>
        /// <param name="shipEntity">MEGA ship whose catalog entry we read.</param>
        /// <param name="bankIndex">Sanitized catalog Gun bank, or −1 when this is not a Titan.</param>
        /// <returns>True when <paramref name="shipEntity"/> is a live Titan with a gun bank.</returns>
        public static bool TryResolveMegaOriginalGunBank(
            EntityManager em,
            Entity shipEntity,
            out int bankIndex)
        {
            bankIndex = -1;
            if (!em.HasComponent<MegaShipState>(shipEntity)
                || !em.GetComponentData<MegaShipState>(shipEntity).IsMega)
                return false;

            var catalog = MegaShipCatalog.Load();
            if (catalog == null)
                return false;

            var mega = em.GetComponentData<MegaShipState>(shipEntity);
            if (catalog.TryGetEntry(mega.CatalogIndex, out MegaShipCatalogEntry entry)
                && catalog.TryGetFirstGunBankIndex(entry, out int gunBank))
            {
                bankIndex = PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(gunBank);
                return true;
            }

            bankIndex = PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(
                catalog.GetTypeTableBankIndex(ShipFamilyPartTypes.WeaponBullet));
            return true;
        }

        /// <summary>
        /// Family fleet gun for this hull. Planet roll on
        /// <c>ShipState.HullBulletBankIndex</c> wins; missing stamp uses the
        /// family's Laserbolt fallback. Titans keep this as the second owned type;
        /// <see cref="ResolveDefaultSelectedBank"/> is the catalog Bullets they spawn on.
        /// </summary>
        static void ResolveHullDefault(
            EntityManager em,
            Entity shipEntity,
            PlanetShipFamilyConfig config,
            out ShipFamilyDefinition family,
            out int hullBank)
        {
            family = null;
            hullBank = PlanetShipFamilyAssignment.DefaultBulletBankIndex;

            int familyIndex = 0;
            byte stampedBank = PlanetShipFamilyAssignment.DefaultBulletBankIndex;
            bool hasStamp = false;
            if (em.HasComponent<ShipState>(shipEntity))
            {
                var ship = em.GetComponentData<ShipState>(shipEntity);
                familyIndex = ship.ShipFamilyConfigIndex;
                stampedBank = ship.HullBulletBankIndex;
                hasStamp = true;
            }

            if (config != null)
            {
                var entry = config.GetFamilyByConfigIndex(familyIndex);
                family = entry != null ? entry.shipFamilyDefinition : null;
            }

            hullBank = hasStamp
                ? PlanetShipFamilyAssignment.SanitizeSelectableDamageBank(stampedBank)
                : BulletBankProfileUtility.ResolveBankIndexForFamily(family);
        }
    }
}
