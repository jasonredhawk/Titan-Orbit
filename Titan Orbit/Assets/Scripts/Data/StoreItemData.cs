using TitanOrbit.Core;
using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// Static store item definitions: gem prices, display names, pack sizes, UI glyphs, and
    /// drone HP for moon-dock / home-planet store rows. Consumed by
    /// <see cref="Systems.HomePlanetStoreSystem"/> and orbit station equipment UI. Prices are
    /// code constants today — not ScriptableObject tunables.
    /// <para>
    /// [TITAN-ORBIT] Drones (fighter, mining, shield) and other leveled store goods are sold at
    /// <see cref="GetStorePurchaseLevel"/> — <c>min(ship, docked planet)</c>. A level-6 ship on a
    /// level-3 moon can only buy level-3 gear. Cost, visual size, and HP scale with that
    /// purchase level. Fighter and mining <b>fire power</b> does not use that cap and does not
    /// copy the hull's live <c>BulletDamage</c> (that average includes oversized barrels).
    /// Each shot matches a scale-1 gun of the drone's ship family:
    /// catalog Base + Per Extra × (ship level + Fire Power purchases).
    /// HP still lerps Level 1 → Level 6 (4×). Gem price stays on that same 4× ladder
    /// even though live shots now follow the weapon formula.
    /// Visual size is a separate ladder: 0.25 of prefab scale at level 1, 0.75 at level 6 (3×).
    /// </para>
    /// </summary>
    public static class StoreItemData
    {
        // --- Drone leveling (fighter + mining + shield) ---

        /// <summary>
        /// Design reference for “full size / full stats” drones. Level-1 → Level-6 fire
        /// power and HP lerp toward these tops. Levels above this keep growing one extra
        /// step (same idea as planetary-defense Level 7).
        /// </summary>
        public const int DroneReferenceMaxLevel = 6;

        /// <summary>
        /// Gem-price anchor at purchase Level 1. Not live shot damage.
        /// Live fighter / mining shots use <see cref="GetCombatDroneDamage"/>.
        /// Level 6 of this ladder is 4× this value so prices stay on the old curve.
        /// </summary>
        public const float CombatDroneDamageAtLevel1 = 0.6f;

        /// <summary>
        /// Gem-price anchor at purchase Level 6. 4× <see cref="CombatDroneDamageAtLevel1"/>.
        /// Not live shot damage.
        /// </summary>
        public const float CombatDroneDamageAtLevel6 = 2.4f;

        /// <summary>
        /// Legacy alias for the Level-1 fire-power end. Prefer
        /// <see cref="CombatDroneDamageAtLevel1"/>.
        /// </summary>
        public const float CombatDroneBaseDamage = CombatDroneDamageAtLevel1;

        /// <summary>
        /// Legacy per-level step if someone still adds <c>base + per × level</c>.
        /// Live combat uses the Level-1 → Level-6 lerp instead.
        /// </summary>
        public const float CombatDroneDamagePerLevel =
            (CombatDroneDamageAtLevel6 - CombatDroneDamageAtLevel1) / (DroneReferenceMaxLevel - 1);

        /// <summary>
        /// Fighter / mining max HP at purchase Level 1. Shield drones use
        /// <see cref="ShieldDroneHpMultiplier"/> × this ladder.
        /// </summary>
        public const int DroneHpAtLevel1 = 10;

        /// <summary>
        /// Fighter / mining max HP at purchase Level 6. 4× Level 1 (10 → 40).
        /// </summary>
        public const int DroneHpAtLevel6 = 40;

        /// <summary>
        /// Fighter / mining HP at <see cref="DroneReferenceMaxLevel"/>. Prefer
        /// <see cref="DroneHpAtLevel6"/>.
        /// </summary>
        public const int DroneMaxHpAtReferenceLevel = DroneHpAtLevel6;

        /// <summary>
        /// [TITAN-ORBIT] Shields tank more — 3× fighter/mining HP at the same purchase level
        /// (level 6 shield → 120 HP when combat drones are at 40).
        /// </summary>
        public const int ShieldDroneHpMultiplier = 3;

        /// <summary>
        /// True when fighter or mining — these fire leveled damage bolts.
        /// </summary>
        public static bool IsLeveledCombatDrone(StoreItemType item)
        {
            return item == StoreItemType.FighterDrone
                || item == StoreItemType.MiningDrone;
        }

        /// <summary>
        /// True when any autonomous drone sold at store purchase level (fighter, mining, shield).
        /// Cost, size, and ItemLevel apply to all of these.
        /// </summary>
        public static bool IsLeveledDrone(StoreItemType item)
        {
            return IsDrone(item);
        }

        /// <summary>
        /// Level the moon Orbit Menu may sell drones, components, and cards at.
        /// [TITAN-ORBIT] The docked planet is a hard cap: you cannot buy gear above that world's
        /// level even if the ship is higher. Same formula as card-spin tier.
        /// </summary>
        /// <param name="shipLevel">Current ship chassis tier (1-based).</param>
        /// <param name="planetLevel">Level of the planet whose moon the ship is docked at.</param>
        /// <returns>At least 1; never above the weaker of the two inputs.</returns>
        public static int GetStorePurchaseLevel(int shipLevel, int planetLevel)
        {
            // --- Limiting level ---
            // [TITAN-ORBIT] Example: ship 6 + planet 3 → buy level 3. Ship 2 + planet 6 → buy level 2.
            return Mathf.Min(Mathf.Max(1, shipLevel), Mathf.Max(1, planetLevel));
        }

        /// <summary>
        /// 0 at Level 1, 1 at Level 6. Levels above 6 step past 1 (Level 7 = 1.2).
        /// Shared by fire power, HP, and any other drone ladder that should stay in lockstep.
        /// </summary>
        /// <param name="itemLevel">Purchase level (clamped to ≥ 1).</param>
        /// <returns>Linear t for <c>LerpUnclamped(level1, level6, t)</c>.</returns>
        public static float GetDroneLevelT(int itemLevel)
        {
            // --- Ladder t ---
            // [TITAN-ORBIT] Same 1→6 lerp planetary defense uses. Denominator is 5
            // (six rungs minus one) so Level 1 = 0 and Level 6 = 1.
            int level = Mathf.Max(1, itemLevel);
            float denom = Mathf.Max(1, DroneReferenceMaxLevel - 1);
            return (level - 1) / denom;
        }

        /// <summary>
        /// Catalog fire power of the family's regular Weapon row, before prefab scale.
        /// A barrel at local scale 1 keeps these numbers. Bigger barrels raise them with
        /// (average |X| and |Y|) ^ that average — drones do not take that raise.
        /// Missing family or missing Weapon row falls back to the project gun seed (3 and 0.75).
        /// </summary>
        /// <param name="family">Ship family the drone was bought from, or the hull family.</param>
        /// <param name="baseFirePower">Damage at zero Extra Levels (the Weapon row's Base).</param>
        /// <param name="perExtraLevel">Added once per ship level and once per Fire Power purchase.</param>
        public static void GetScale1WeaponCatalog(
            ShipFamilyDefinition family,
            out float baseFirePower,
            out float perExtraLevel)
        {
            // --- Project seed, then the family's Weapon row ---
            // [TITAN-ORBIT] Every current family authors Weapon at 3 / 0.75. The seed
            // covers a drone whose family asset failed to load.
            baseFirePower = ShipComponentWeaponSuggestions.FirePowerV1;
            perExtraLevel = ShipComponentWeaponSuggestions.GetSuggestedFirePowerPerLevel(1);
            if (family == null)
                return;

            string weaponId = ShipFamilyDefinition.ComposeFamilyPrefixedComponentId(family.familyId, "Weapon");
            if (!family.TryGetStatsForComponent(weaponId, out ShipComponentAbilityStats stats)
                && !family.TryGetStatsForComponent("Weapon", out stats))
                return;

            // A real row wins even when Per Extra is 0 (that gun does not grow).
            if (stats.firePower > 0.01f)
            {
                baseFirePower = stats.firePower;
                perExtraLevel = Mathf.Max(0f, stats.firePowerPerExtraLevel);
            }
        }

        /// <summary>
        /// Per-shot damage for a fighter or mining drone. Same number a scale-1 gun of
        /// <paramref name="family"/> would deal at this ship level and Fire Power purchase count.
        /// Fighter and mining share the curve. Fire rate and who the bolt can hit stay in combat.
        /// </summary>
        /// <param name="shipLevel">Live chassis tier (1-based). Not the moon purchase cap.</param>
        /// <param name="weaponLevel">Ship's Fire Power ability purchases. 0 = no buys.</param>
        /// <param name="family">Drone's purchase family. Null uses the project gun seed.</param>
        /// <returns>
        /// <c>Base + PerExtra × (shipLevel + weaponLevel)</c> from
        /// <see cref="GetScale1WeaponCatalog"/>. At least 0.05.
        /// </returns>
        public static float GetCombatDroneDamage(
            int shipLevel,
            int weaponLevel = 0,
            ShipFamilyDefinition family = null)
        {
            // --- Same Extra Level a scale-1 barrel uses ---
            // [TITAN-ORBIT] ShipWeaponMountCombatLogic multiplies these catalog numbers by
            // prefab XY^avg. Scale 1 is ×1, so the drone keeps the catalog pair.
            // Gem prices do not call this — they stay on the 0.6 → 2.4 ladder.
            GetScale1WeaponCatalog(family, out float baseFirePower, out float perExtraLevel);
            float leveled = ShipComponentExtraLevelMath.Evaluate(
                baseFirePower,
                perExtraLevel,
                Mathf.Max(1, shipLevel),
                Mathf.Max(0, weaponLevel),
                componentCount: 1,
                includeExtraComponentLevels: false);
            return Mathf.Max(0.05f, leveled);
        }

        /// <summary>
        /// Extra Level steps for a fighter or mining bolt's bullet-type abilities
        /// (burn, heal, damage multipliers). Matches a ship gun:
        /// <c>shipLevel + Fire Power purchases</c>.
        /// </summary>
        /// <param name="shipLevel">Live chassis tier.</param>
        /// <param name="weaponLevel">Fire Power ability purchases.</param>
        public static int GetDroneFirePowerExtraLevels(int shipLevel, int weaponLevel)
        {
            // --- Same steps as BulletBankCombatLogic.CountFirePowerExtraLevels ---
            // [TITAN-ORBIT] Purchase ItemLevel used to freeze this at (level − 1).
            // Live shots now climb with the hull the same way a scale-1 gun does.
            return ShipComponentExtraLevelMath.CountWeaponExtraLevels(shipLevel, weaponLevel);
        }

        /// <summary>
        /// Ship family stamped on a drone (<c>DroneFam:{index}</c>), else <paramref name="hullFallback"/>.
        /// Used so a drone bought on another world keeps that world's Weapon catalog.
        /// </summary>
        /// <param name="componentId">Equipment <c>ComponentId</c> (may be empty on older drones).</param>
        /// <param name="hullFallback">Owner hull family when the stamp is missing.</param>
        public static ShipFamilyDefinition ResolveDroneShipFamily(
            string componentId,
            ShipFamilyDefinition hullFallback = null)
        {
            // --- Purchase-planet family ---
            if (BulletBankProfileUtility.TryParseDroneSource(componentId, out int familyIndex, out _))
            {
                PlanetShipFamilyConfig config = PlanetShipFamilyConfig.LoadDefault();
                PlanetShipFamilyConfig.ShipFamilyEntry entry = config != null
                    ? config.GetFamilyByConfigIndex(familyIndex)
                    : null;
                if (entry != null && entry.shipFamilyDefinition != null)
                    return entry.shipFamilyDefinition;
            }

            return hullFallback;
        }

        /// <summary>
        /// Shared level power used for gem cost. 1.0 at level 1; 4.0 at level 6.
        /// This ladder is the old fire-power price curve. Live shots no longer use it.
        /// Visual size uses <see cref="GetDroneVisualScale"/> (3× from level 1 to 6).
        /// HP uses <see cref="GetDroneMaxHp(StoreItemType, int)"/> (its own 4× lerp).
        /// </summary>
        public static float GetDroneLevelPowerMul(int itemLevel)
        {
            // --- Price vs Level 1 (not live shot damage) ---
            // [TITAN-ORBIT] Level 1 keeps the original catalog gem price; Level 6 costs 4×.
            // Do not route this through GetCombatDroneDamage — that now follows the gun.
            float t = GetDroneLevelT(itemLevel);
            float power = Mathf.LerpUnclamped(
                CombatDroneDamageAtLevel1, CombatDroneDamageAtLevel6, t);
            return power / Mathf.Max(0.01f, CombatDroneDamageAtLevel1);
        }

        /// <summary>
        /// Mesh scale at purchase level 1, as a fraction of the drone prefab localScale.
        /// This is the 1× end of the visual ladder.
        /// </summary>
        public const float DroneVisualScaleAtLevel1 = 0.25f;

        /// <summary>
        /// Mesh scale at <see cref="DroneReferenceMaxLevel"/>, as a fraction of prefab localScale.
        /// 3× <see cref="DroneVisualScaleAtLevel1"/>. Levels above 6 stay at this cap.
        /// </summary>
        public const float DroneVisualScaleAtLevel6 = 0.75f;

        /// <summary>
        /// Level size multiplier applied on top of the drone prefab's authored localScale.
        /// 0.25 at level 1 and 0.75 at level 6 (3×, not the 4× fire-power ladder).
        /// Levels above <see cref="DroneReferenceMaxLevel"/> stay at the level-6 size.
        /// </summary>
        public static float GetDroneVisualScale(int itemLevel)
        {
            float t = GetDroneLevelT(itemLevel);
            return Mathf.Clamp(
                Mathf.LerpUnclamped(DroneVisualScaleAtLevel1, DroneVisualScaleAtLevel6, t),
                DroneVisualScaleAtLevel1,
                DroneVisualScaleAtLevel6);
        }

        /// <summary>
        /// Gem price for a store item. Leveled drones scale cost with
        /// <see cref="GetDroneLevelPowerMul"/> so level 1 keeps the original catalog price.
        /// </summary>
        /// <param name="item">Catalog item kind.</param>
        /// <param name="shipLevel">
        /// Store purchase level from <see cref="GetStorePurchaseLevel"/> — used for
        /// fighter/mining/shield drones, rockets, and mines.
        /// </param>
        public static float GetPrice(StoreItemType item, int shipLevel = 1)
        {
            // --- Base catalog price (level-1 / non-leveled) ---
            float basePrice = GetBasePrice(item);
            if (!IsLeveledStoreGood(item))
                return basePrice;

            // --- Scale cost with level power: cost(L) = base × power(L) / power(1) ---
            // [TITAN-ORBIT] Level 1 stays at the original catalog price; higher levels pay more.
            return basePrice * GetDroneLevelPowerMul(shipLevel);
        }

        /// <summary>Original flat gem prices before combat-drone level scaling.</summary>
        public static float GetBasePrice(StoreItemType item)
        {
            // --- Compute value ---
            switch (item)
            {
                case StoreItemType.FighterDrone: return 80f;
                case StoreItemType.ShieldDrone: return 100f;
                case StoreItemType.MiningDrone: return 70f;
                case StoreItemType.SmallRockets: return 50f;
                case StoreItemType.LargeRockets: return 90f;
                case StoreItemType.SmallMines: return 45f;
                case StoreItemType.LargeMines: return 85f;
                default: return 999f;
            }
        }

        /// <summary>Long display name for store cards and purchase confirmation.</summary>
        public static string GetDisplayName(StoreItemType item)
        {
            // --- Compute value ---
            switch (item)
            {
                case StoreItemType.FighterDrone: return "Fighter Drone";
                case StoreItemType.ShieldDrone: return "Shield Drone";
                case StoreItemType.MiningDrone: return "Mining Drone";
                case StoreItemType.SmallRockets: return "Rockets (x2)";
                case StoreItemType.LargeRockets: return "Rockets (x2)";
                case StoreItemType.SmallMines: return "Mines (x4)";
                case StoreItemType.LargeMines: return "Mines (x4)";
                default: return item.ToString();
            }
        }

        /// <summary>
        /// Display name including purchase level for leveled drones (e.g. "Mining Drone Lv.6").
        /// Non-leveled items ignore <paramref name="itemLevel"/>.
        /// </summary>
        public static string GetDisplayName(StoreItemType item, int itemLevel)
        {
            string name = GetDisplayName(item);
            if (!IsLeveledStoreGood(item))
                return name;
            return $"{name} Lv.{Mathf.Max(1, itemLevel)}";
        }

        /// <summary>Pack size for rockets/mines; drones are 1 per purchase.</summary>
        public static int GetPackSize(StoreItemType item)
        {
            // --- Compute value ---
            switch (item)
            {
                case StoreItemType.SmallRockets:
                case StoreItemType.LargeRockets: return 2;
                case StoreItemType.SmallMines:
                case StoreItemType.LargeMines: return 4;
                default: return 1;
            }
        }

        /// <summary>Short title for compact moon-dock store rows.</summary>
        public static string GetShortDisplayName(StoreItemType item)
        {
            // --- Compute value ---
            switch (item)
            {
                case StoreItemType.FighterDrone: return "Fighter";
                case StoreItemType.ShieldDrone: return "Shield";
                case StoreItemType.MiningDrone: return "Mining";
                case StoreItemType.SmallRockets: return "Rockets";
                case StoreItemType.LargeRockets: return "Rockets";
                case StoreItemType.SmallMines: return "Mines";
                case StoreItemType.LargeMines: return "Mines";
                default: return item.ToString();
            }
        }

        /// <summary>
        /// Stat index (0–9) into <see cref="TitanOrbit.UI.ShipAbilityCategoryColors"/> for card tinting —
        /// same palette as the bottom ship upgrade bar.
        /// </summary>
        public static int GetAbilityColorStatIndex(StoreItemType item)
        {
            // --- Compute value ---
            switch (item)
            {
                case StoreItemType.FighterDrone: return 0; // Fire Power
                case StoreItemType.SmallRockets: return 1; // Bullet Speed
                case StoreItemType.LargeRockets: return 0;
                case StoreItemType.ShieldDrone: return 2; // Health Cap
                case StoreItemType.SmallMines: return 3; // Health Regen
                case StoreItemType.LargeMines: return 3;
                case StoreItemType.MiningDrone: return 8; // Gem Cap
                default: return 0;
            }
        }

        /// <summary>True for autonomous drone items (fighter, shield, mining).</summary>
        public static bool IsDrone(StoreItemType item)
        {
            // --- IsDrone ---
            return item == StoreItemType.FighterDrone
                || item == StoreItemType.ShieldDrone
                || item == StoreItemType.MiningDrone;
        }

        /// <summary>
        /// True for store rocket packs. Canonical SKU is <see cref="StoreItemType.SmallRockets"/>;
        /// <see cref="StoreItemType.LargeRockets"/> stays valid if an old slot is still equipped.
        /// </summary>
        public static bool IsRocket(StoreItemType item)
        {
            return item == StoreItemType.SmallRockets
                || item == StoreItemType.LargeRockets;
        }

        /// <summary>
        /// Rockets stamp <c>ItemLevel = min(ship, planet)</c> and scale price / fire power from it.
        /// </summary>
        public static bool IsLeveledRocket(StoreItemType item) => IsRocket(item);

        /// <summary>
        /// True for store mine packs. Canonical SKU is <see cref="StoreItemType.SmallMines"/>;
        /// <see cref="StoreItemType.LargeMines"/> stays valid if an old slot is still equipped.
        /// </summary>
        public static bool IsMine(StoreItemType item)
        {
            return item == StoreItemType.SmallMines
                || item == StoreItemType.LargeMines;
        }

        /// <summary>
        /// Mines stamp <c>ItemLevel = min(ship, planet)</c> and scale price / blast from it.
        /// </summary>
        public static bool IsLeveledMine(StoreItemType item) => IsMine(item);

        /// <summary>
        /// True for store cards that show a purchase level (drones, rockets, and mines).
        /// </summary>
        public static bool IsLeveledStoreGood(StoreItemType item) =>
            IsLeveledDrone(item) || IsLeveledRocket(item) || IsLeveledMine(item);

        /// <summary>
        /// Orbit Menu catalog filter. Hides the legacy Large Rockets / Large Mines SKUs
        /// and the ship-component enum.
        /// </summary>
        public static bool IsSoldInOrbitMenu(StoreItemType item)
        {
            return !IsShipComponent(item)
                && item != StoreItemType.LargeRockets
                && item != StoreItemType.LargeMines;
        }

        /// <summary>
        /// Max HP for a drone at reference max level (legacy callers / unequipped display).
        /// Prefer <see cref="GetDroneMaxHp(StoreItemType, int)"/> with purchase level.
        /// </summary>
        public static int GetDroneMaxHp(StoreItemType item)
        {
            return GetDroneMaxHp(item, DroneReferenceMaxLevel);
        }

        /// <summary>
        /// Max HP stored in equipment RemainingCharges. Scales with purchase level so a
        /// level-1 drone is weaker than a level-6 drone. Fighter/mining lerp
        /// <see cref="DroneHpAtLevel1"/> → <see cref="DroneHpAtLevel6"/>; shields use
        /// <see cref="ShieldDroneHpMultiplier"/> × that (3× tougher at the same level).
        /// </summary>
        public static int GetDroneMaxHp(StoreItemType item, int itemLevel)
        {
            if (!IsDrone(item)) return 1;

            // --- Combat HP ladder (independent of mesh scale) ---
            // [TITAN-ORBIT] Same GetDroneLevelT as fire power so HP and damage climb together.
            // Visual size still uses GetDroneVisualScale; we do not reuse that ratio here
            // because it clamped at 1.0 and only grew ~2.3× (13 → 30).
            float t = GetDroneLevelT(itemLevel);
            int combatHp = Mathf.Max(1, Mathf.RoundToInt(Mathf.LerpUnclamped(
                DroneHpAtLevel1, DroneHpAtLevel6, t)));

            // --- Shields tank more ---
            // [TITAN-ORBIT] Block wall role: 3× fighter/mining HP at every purchase level.
            if (item == StoreItemType.ShieldDrone)
                return Mathf.Max(1, combatHp * ShieldDroneHpMultiplier);

            return combatHp;
        }

        /// <summary>True when item is an authored ship-family component row.</summary>
        public static bool IsShipComponent(StoreItemType item) => item == StoreItemType.ShipComponent;

        /// <summary>True for drones, rockets, and mines (non-chassis gear).</summary>
        public static bool IsSupportItem(StoreItemType item) => !IsShipComponent(item);

        /// <summary>Short description for equipment slot UI.</summary>
        public static string GetDescription(StoreItemType item)
        {
            return GetDescription(item, itemLevel: 1);
        }

        /// <summary>
        /// Short description for equipment / store UI. The printed level and HP are the
        /// purchase cap (<c>min(ship, planet)</c>). Fighter and mining fire power is the
        /// scale-1 family gun at <paramref name="shipLevelForFire"/> and
        /// <paramref name="weaponLevel"/> (live hull, not the moon cap).
        /// </summary>
        /// <param name="itemLevel">Purchase level printed as Lv and used for HP / rocket / mine stats.</param>
        /// <param name="weaponLevel">Fire Power ability purchases. Ignored for shields, rockets, and mines.</param>
        /// <param name="family">Family whose Weapon row supplies drone fire power. Null uses the gun seed.</param>
        /// <param name="shipLevelForFire">Live ship level for drone fire. Values below 1 fall back to <paramref name="itemLevel"/>.</param>
        public static string GetDescription(
            StoreItemType item,
            int itemLevel,
            int weaponLevel = 0,
            ShipFamilyDefinition family = null,
            int shipLevelForFire = -1)
        {
            // --- Purchase cap vs live fire ---
            int level = Mathf.Max(1, itemLevel);
            int fireShipLevel = shipLevelForFire > 0 ? shipLevelForFire : level;
            switch (item)
            {
                case StoreItemType.FighterDrone:
                {
                    // [TITAN-ORBIT] Asteroid-immune: fighter bolts only hurt ships (Starblast-style).
                    // Fire uses the live ship + Fire Power purchases. HP stays on the purchase cap.
                    float dmg = GetCombatDroneDamage(fireShipLevel, weaponLevel, family);
                    int hp = GetDroneMaxHp(item, level);
                    return $"Lv.{level} · {dmg:0.##} FP · {hp} HP · vs ships.";
                }
                case StoreItemType.ShieldDrone:
                {
                    int hp = GetDroneMaxHp(item, level);
                    return $"Lv.{level} · {hp} HP · blocks incoming fire.";
                }
                case StoreItemType.MiningDrone:
                {
                    // [TITAN-ORBIT] Ship-immune: mining bolts only hurt asteroids (Starblast-style).
                    // Fire uses the live ship + Fire Power purchases. HP stays on the purchase cap.
                    float dmg = GetCombatDroneDamage(fireShipLevel, weaponLevel, family);
                    int hp = GetDroneMaxHp(item, level);
                    return $"Lv.{level} · {dmg:0.##} FP · {hp} HP · vs rocks.";
                }
                case StoreItemType.SmallRockets:
                case StoreItemType.LargeRockets:
                {
                    float cd = RocketCatalog.Get(level).fireCooldown;
                    return $"Q to fire · 2 per slot · Lv.{level} · {cd:0.#}s reload.";
                }
                case StoreItemType.SmallMines:
                case StoreItemType.LargeMines:
                {
                    float cd = MineCatalog.Get(level).deployCooldown;
                    return $"Q to place · 4 per slot · Lv.{level} · {cd:0.##}s drop.";
                }
                default: return string.Empty;
            }
        }

        /// <summary>
        /// Theatrical team thumb from <see cref="StoreItemPreviewCatalog"/>, or null for glyph fallback.
        /// Large rockets/mines share the small-pack preview.
        /// </summary>
        public static Sprite GetMenuPreviewSprite(
            StoreItemType item,
            TeamManager.Team team,
            ShipFamilyDefinition family = null)
        {
            StoreItemType key = item;
            if (item == StoreItemType.LargeRockets)
                key = StoreItemType.SmallRockets;
            if (item == StoreItemType.LargeMines)
                key = StoreItemType.SmallMines;
            StoreItemPreviewCatalog catalog = StoreItemPreviewCatalog.LoadDefault();
            return catalog != null ? catalog.GetSprite(key, team) : null;
        }

        /// <summary>Large glyph shown in the card icon area when no sprite is assigned.</summary>
        public static string GetIconGlyph(StoreItemType item)
        {
            // --- Compute value ---
            switch (item)
            {
                case StoreItemType.FighterDrone: return "\u2694"; // crossed swords
                case StoreItemType.ShieldDrone: return "\u25C8"; // diamond
                case StoreItemType.MiningDrone: return "\u2692"; // pick
                case StoreItemType.SmallRockets:
                case StoreItemType.LargeRockets: return "\u25B2"; // triangle
                case StoreItemType.SmallMines:
                case StoreItemType.LargeMines: return "\u25CF"; // circle
                default: return "?";
            }
        }
    }
}
