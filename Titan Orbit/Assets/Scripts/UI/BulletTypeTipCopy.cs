using System.Collections.Generic;
using System.Globalization;
using System.Text;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.Simulation;
using Unity.Entities;
using UnityEngine;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Writes the text for the rollover card on the in-flight WEAPONS strip
    /// (<see cref="BulletTypeHUD"/>). The card answers two questions about one bullet type:
    /// <list type="number">
    /// <item>What does a shot do? One sentence per ability, then the stats this type changes.</item>
    /// <item>Which planet did it come from, and what does that planet's ship family add?</item>
    /// </list>
    /// Every number comes from the same data combat reads, at the ship's current level, so the
    /// card cannot promise something the shot does not do.
    /// <para>
    /// [TITAN-ORBIT] A family bonus does not always reach the gun. The ship's own family boosts
    /// the whole ship. A bought weapon keeps its own planet's bonuses, but only on that weapon's
    /// stats. A Titan firing a family gun uses fixed numbers for it. The card splits the bonus
    /// list into the ones that count here and the ones that do not.
    /// </para>
    /// Client presentation only. Reads ECS, never writes it.
    /// <para>
    /// Plain ASCII on purpose: the Rajdhani HUD font has no multiply sign, long dash, or
    /// unicode minus, and a WebGL build cannot add glyphs while running.
    /// </para>
    /// </summary>
    public static class BulletTypeTipCopy
    {
        /// <summary>Quiet blue-gray for notes and bonuses that do not apply.</summary>
        const string HexMute = "7F9BB3";

        /// <summary>Section title colour, same orange as the other WEAPONS copy.</summary>
        const string HexSection = "FFAA66";

        /// <summary>Where the value column starts, as a share of the card's text width.</summary>
        const string ValueColumn = "<pos=62%>";

        // --- Scratch ---
        // [STANDARD] Reused between calls so an open card does not allocate new lists.
        // Safe because only the main thread builds HUD text.
        static readonly StringBuilder s_Text = new StringBuilder(768);
        static readonly StringBuilder s_Unused = new StringBuilder(256);
        static readonly List<BankSource> s_Sources = new List<BankSource>(8);
        static readonly List<FamilyStatHudCopy.BonusRow> s_Rows = new List<FamilyStatHudCopy.BonusRow>(24);
        static readonly List<string> s_PlanetNames = new List<string>(4);

        /// <summary>
        /// Builds the whole card body for one WEAPONS tile.
        /// Called when a card opens, then about twice a second while it stays open.
        /// </summary>
        /// <param name="em">Client world that owns <paramref name="ship"/>.</param>
        /// <param name="ship">Local player ship.</param>
        /// <param name="row">Tile being hovered (bullet type and whether it is owned).</param>
        /// <returns>TextMeshPro rich text.</returns>
        public static string Build(EntityManager em, Entity ship, in VisibleBankRow row)
        {
            s_Text.Clear();

            bool isMega = em.HasComponent<MegaShipState>(ship)
                && em.GetComponentData<MegaShipState>(ship).IsMega;

            // --- What a shot does ---
            // [TITAN-ORBIT] Abilities grow with ship level and Fire Power upgrades. Titan
            // shots do not grow and pay no ability energy (BulletSimulationSystem passes 0).
            int extras = isMega ? 0 : CountExtras(em, ship);
            AppendBulletType(s_Text, row.BankIndex, extras, isMega);

            // --- Where it came from ---
            BulletBankOwnership.CollectBankSources(em, ship, row.BankIndex, s_Sources);
            if (s_Sources.Count == 0)
            {
                ShipStatTooltipChrome.AppendSectionBanner(s_Text, "NOT OWNED", HexSection);
                AppendMutedLine(s_Text, "Listed by test mode only.");
            }

            for (int i = 0; i < s_Sources.Count; i++)
            {
                BankSource source = s_Sources[i];
                if (!source.IsPurchased)
                    AppendHullSource(s_Text, in source, isMega);
                else if (IsFirstOfItsFamily(i))
                    AppendPurchasedSource(s_Text, source.FamilyConfigIndex, isMega);
            }

            return s_Text.ToString().TrimEnd();
        }

        /// <summary>
        /// Steps the bullet abilities have grown: ship levels past the first, plus Fire Power
        /// upgrades. Same count the server stamps on each shot.
        /// </summary>
        static int CountExtras(EntityManager em, Entity ship)
        {
            int shipLevel = em.HasComponent<ShipState>(ship)
                ? em.GetComponentData<ShipState>(ship).ShipLevel
                : 1;
            int firePower = em.HasComponent<ShipAttributeUpgradeState>(ship)
                ? em.GetComponentData<ShipAttributeUpgradeState>(ship).FirePower
                : 0;
            return BulletBankCombatLogic.CountFirePowerExtraLevels(Mathf.Max(1, shipLevel), firePower);
        }

        // --------------------------------------------------------------------------
        // What the bullet type does
        // --------------------------------------------------------------------------

        /// <summary>
        /// Ability sentences, then one row per stat this type changes. A type with neither
        /// still gets a line, so the card never opens empty.
        /// </summary>
        static void AppendBulletType(StringBuilder sb, int bankIndex, int extras, bool isMega)
        {
            if (!BulletBankCombatLogic.TryGetProfile(bankIndex, out BulletBankProfile profile))
            {
                AppendMutedLine(sb, "No data for this bullet type.");
                return;
            }

            // --- Abilities ---
            int abilityCount = profile.abilities != null ? profile.abilities.Count : 0;
            for (int i = 0; i < abilityCount; i++)
            {
                BulletBankAbility ability = profile.abilities[i];
                if (ability == null)
                    continue;

                sb.Append(DescribeAbility(ability.Resolved(extras), ability)).AppendLine();

                // Titan shots stay at the authored numbers, so a growth line would be wrong.
                string growth = isMega ? string.Empty : DescribeGrowth(ability);
                if (growth.Length > 0)
                    AppendMutedLine(sb, "Per ship level or Fire Power upgrade: " + growth);
            }

            if (abilityCount == 0)
                sb.Append("A plain shot with no special effect.").AppendLine();

            // --- Stats this type changes ---
            // Only changed stats are listed. A type that leaves speed alone says nothing about it.
            BulletBankStatModifiers m = profile.statModifiers;
            float range = BulletBankCombatLogic.SafeMul(m.bulletRangeMultiplier);
            // [TITAN-ORBIT] Burning types also fly farther. Combat multiplies both, so do we.
            if (profile.HasBurn)
                range *= profile.GetBurnBulletRangeMultiplier(extras);

            AppendMultiplierRow(sb, "FIRE POWER", m.firePowerMultiplier);
            AppendMultiplierRow(sb, "FIRE RATE", m.fireRateMultiplier);
            AppendMultiplierRow(sb, "BULLET SPEED", m.bulletSpeedMultiplier);
            AppendMultiplierRow(sb, "BULLET RANGE", range);
            AppendMultiplierRow(sb, "RAMMING", m.rammingPowerMultiplier);

            // Each shot always costs energy equal to its damage. This is the extra on top.
            float drain = isMega ? 0f : profile.GetTotalAbilityEnergyDrain(extras);
            if (drain > 0.005f)
                AppendRow(sb, "EXTRA ENERGY", FamilyStatHudCopy.HexPenalty, "+" + F(drain) + " per shot");
        }

        /// <summary>One plain sentence for an ability at the ship's current level.</summary>
        /// <param name="now">Ability with level growth already added.</param>
        /// <param name="authored">Untouched row, used only for its type and target.</param>
        static string DescribeAbility(BulletBankAbility now, BulletBankAbility authored)
        {
            switch (authored.type)
            {
                case BulletBankAbilityType.ElectricShockDisable:
                    return "Stuns enemy ships for " + F(now.duration)
                        + "s. They cannot move, turn, or fire.";
                case BulletBankAbilityType.BurnOverTime:
                    return "Sets ships and asteroids on fire for " + F(now.duration) + "s, dealing "
                        + F(now.magnitude) + " damage per second. More hits add more fires.";
                case BulletBankAbilityType.HealFriendly:
                    return "Heals friendly ships for " + F(now.magnitude) + " per hit.";
                case BulletBankAbilityType.ConcussivePush:
                    return "Explodes on impact. Knocks enemies back with force " + F(now.magnitude)
                        + " and splashes damage out to " + F(now.radius) + ", strongest at the center.";
                case BulletBankAbilityType.GravityPull:
                    return "Leaves a gravity well for " + F(now.duration)
                        + "s that drags in enemy ships and gems within " + F(now.radius)
                        + ". Pull " + F(now.magnitude) + ".";
                case BulletBankAbilityType.DamageMultiplier:
                case BulletBankAbilityType.DamageMultiplierVsAsteroid:
                case BulletBankAbilityType.DamageMultiplierVsShip:
                case BulletBankAbilityType.DamageMultiplierVsGemMoon:
                case BulletBankAbilityType.DamageMultiplierVsGem:
                    return FamilyStatHudCopy.TintSignedBonus(Percent(now.magnitude - 1f))
                        + " damage to " + DamageTargetName(authored) + ".";
                case BulletBankAbilityType.StretchLengthInFlight:
                    return "The shot grows longer as it flies.";
                default:
                    return TitanOrbit.Core.DisplayNameFormatting.SplitCamelCase(authored.type.ToString()) + ".";
            }
        }

        /// <summary>
        /// What one more level adds to an ability, e.g. <c>+0.4 damage/s, +0.25s</c>.
        /// Empty when the ability does not grow.
        /// </summary>
        static string DescribeGrowth(BulletBankAbility a)
        {
            string text = string.Empty;
            switch (a.type)
            {
                case BulletBankAbilityType.ElectricShockDisable:
                    AddGrowth(ref text, a.durationPerExtra, "s");
                    break;
                case BulletBankAbilityType.BurnOverTime:
                    AddGrowth(ref text, a.magnitudePerExtra, " damage/s");
                    AddGrowth(ref text, a.durationPerExtra, "s");
                    break;
                case BulletBankAbilityType.HealFriendly:
                    AddGrowth(ref text, a.magnitudePerExtra, " healing");
                    break;
                case BulletBankAbilityType.ConcussivePush:
                    AddGrowth(ref text, a.magnitudePerExtra, " force");
                    AddGrowth(ref text, a.radiusPerExtra, " blast size");
                    break;
                case BulletBankAbilityType.GravityPull:
                    AddGrowth(ref text, a.radiusPerExtra, " size");
                    AddGrowth(ref text, a.magnitudePerExtra, " pull");
                    AddGrowth(ref text, a.durationPerExtra, "s");
                    break;
                case BulletBankAbilityType.DamageMultiplier:
                case BulletBankAbilityType.DamageMultiplierVsAsteroid:
                case BulletBankAbilityType.DamageMultiplierVsShip:
                case BulletBankAbilityType.DamageMultiplierVsGemMoon:
                case BulletBankAbilityType.DamageMultiplierVsGem:
                    if (a.magnitudePerExtra != 0f)
                        text = Percent(a.magnitudePerExtra);
                    break;
            }

            return text;
        }

        /// <summary>Adds one <c>+0.4 force</c> part to a growth list. A zero step adds nothing.</summary>
        static void AddGrowth(ref string text, float step, string unit)
        {
            if (step == 0f)
                return;
            if (text.Length > 0)
                text += ", ";
            text += (step > 0f ? "+" : string.Empty) + F(step) + unit;
        }

        /// <summary>Player-facing name for what a damage bonus applies to.</summary>
        static string DamageTargetName(BulletBankAbility ability)
        {
            BulletBankDamageTarget target = ability.damageTarget;
            // The older "vs X" ability types carry the target in the type itself.
            switch (ability.type)
            {
                case BulletBankAbilityType.DamageMultiplierVsAsteroid:
                    target = BulletBankDamageTarget.Asteroid;
                    break;
                case BulletBankAbilityType.DamageMultiplierVsShip:
                    target = BulletBankDamageTarget.ShipOrDrone;
                    break;
                case BulletBankAbilityType.DamageMultiplierVsGemMoon:
                    target = BulletBankDamageTarget.GemMoon;
                    break;
                case BulletBankAbilityType.DamageMultiplierVsGem:
                    target = BulletBankDamageTarget.Gem;
                    break;
            }

            switch (target)
            {
                case BulletBankDamageTarget.Asteroid: return "asteroids";
                case BulletBankDamageTarget.ShipOrDrone: return "enemy ships and drones";
                case BulletBankDamageTarget.GemMoon: return "gem moons";
                case BulletBankDamageTarget.Gem: return "gems";
                default: return "everything";
            }
        }

        // --------------------------------------------------------------------------
        // Planet and ship family
        // --------------------------------------------------------------------------

        /// <summary>
        /// Section for the ship's own gun. These bonuses came with the ship, so they boost
        /// the whole hull and not only this bullet type.
        /// </summary>
        static void AppendHullSource(StringBuilder sb, in BankSource source, bool isMega)
        {
            string planet = ResolvePlanetName(in source);
            string title;
            if (source.IsTitanOriginal)
                title = planet.Length > 0 ? "TITAN BOUGHT AT " + planet : "BUILT INTO THIS TITAN";
            else
                title = planet.Length > 0 ? "SHIP GUN FROM " + planet : "SHIP GUN";
            ShipStatTooltipChrome.AppendSectionBanner(sb, title, HexSection);

            string family = FamilyCaption(source.FamilyConfigIndex);
            if (!CollectBonuses(source.FamilyConfigIndex))
            {
                AppendMutedLine(sb, family + " has no family bonuses.");
                return;
            }

            AppendMutedLine(sb, family + (isMega ? " bonuses, on your whole Titan" : " bonuses, on your whole ship"));

            // --- Bonuses that count, then the ones that do not ---
            s_Unused.Clear();
            for (int i = 0; i < s_Rows.Count; i++)
            {
                FamilyStatHudCopy.BonusRow row = s_Rows[i];
                if (HullBonusApplies(row.ShortLabel, isMega, source.IsTitanOriginal))
                    AppendBonusRow(sb, in row);
                else
                    AppendUnused(in row);
            }

            if (s_Unused.Length > 0)
                AppendMutedLine(sb, (source.IsTitanOriginal ? "No effect on a Titan: " : "No effect on this gun: ") + s_Unused);
        }

        /// <summary>
        /// Section for bought weapons that share a family. Two planets can sell the same
        /// family, and the family roll is what sets the bonuses, so they share one list.
        /// </summary>
        static void AppendPurchasedSource(StringBuilder sb, int familyIndex, bool isMega)
        {
            // --- Which planets, and which weapon stats the parts have ---
            s_PlanetNames.Clear();
            int count = 0;
            ShipComponentAbilityStats stats = default;
            for (int i = 0; i < s_Sources.Count; i++)
            {
                BankSource source = s_Sources[i];
                if (!source.IsPurchased || source.FamilyConfigIndex != familyIndex)
                    continue;

                count++;
                string planet = ResolvePlanetName(in source);
                if (planet.Length > 0 && !s_PlanetNames.Contains(planet))
                    s_PlanetNames.Add(planet);
                if (ShipFamilyStatsCalculator.TryResolveComponentStats(
                        null, source.ComponentId, out ShipComponentAbilityStats part))
                    stats.AddInPlace(part);
            }

            string title = s_PlanetNames.Count > 0
                ? "BOUGHT AT " + string.Join(", ", s_PlanetNames)
                : "BOUGHT WEAPON";
            string copies = count > 1
                ? "<color=#" + HexMute + ">x" + count.ToString(CultureInfo.InvariantCulture) + "</color>"
                : null;
            ShipStatTooltipChrome.AppendSectionBanner(sb, title, HexSection, copies);

            string family = FamilyCaption(familyIndex);
            if (!CollectBonuses(familyIndex))
            {
                AppendMutedLine(sb, family + " has no family bonuses.");
                return;
            }

            // --- Bonuses that change this weapon ---
            // The scope line needs to know whether anything applies, so look first.
            bool any = false;
            bool travel = false;
            for (int i = 0; i < s_Rows.Count; i++)
            {
                if (!WeaponBonusApplies(s_Rows[i].ShortLabel, in stats, isMega))
                    continue;
                any = true;
                travel |= s_Rows[i].ShortLabel == "BSPD" || s_Rows[i].ShortLabel == "RANGE";
            }

            AppendMutedLine(sb, any
                ? family + " bonuses, on this weapon's own stats"
                : family + " bonuses do not change this weapon.");

            s_Unused.Clear();
            for (int i = 0; i < s_Rows.Count; i++)
            {
                FamilyStatHudCopy.BonusRow row = s_Rows[i];
                if (WeaponBonusApplies(row.ShortLabel, in stats, isMega))
                    AppendBonusRow(sb, in row);
                else
                    AppendUnused(in row);
            }

            // [TITAN-ORBIT] The ship fires every gun at its best bullet speed and range, so a
            // bought weapon only helps there when it beats the guns already on the hull.
            if (travel)
                AppendMutedLine(sb, "Speed and range count only if they beat your ship's own guns.");
            if (s_Unused.Length > 0)
                AppendMutedLine(sb, "Only on " + family + " ships: " + s_Unused);
        }

        /// <summary>
        /// Whether one of the ship family's bonuses reaches the ship while this gun fires.
        /// On a regular ship they all do.
        /// </summary>
        static bool HullBonusApplies(string stat, bool isMega, bool titanOriginal)
        {
            if (!isMega)
                return true;

            switch (stat)
            {
                // Titans have no overdrive.
                case "OD%":
                case "DRAIN":
                    return false;
                // A Titan's own barrels take these. A family gun on a Titan fires with fixed
                // catalog numbers (MegaShipStatApplyLogic.TryResolveTitanFamilyWeaponFirepower).
                case "FP":
                case "RATE":
                case "BSPD":
                case "RANGE":
                    return titanOriginal;
                default:
                    return true;
            }
        }

        /// <summary>
        /// Whether a planet's bonus changes a bought weapon. It can only scale a stat the
        /// weapon has, and a bought weapon never adds fire rate because the ship's own guns fire.
        /// </summary>
        /// <param name="stat">Short tag from <see cref="FamilyStatHudCopy.CollectBonusRows"/>.</param>
        /// <param name="part">Catalog stats of the bought weapon (summed when there are several).</param>
        /// <param name="isMega">Titans take no bullet speed or range from a bought weapon.</param>
        static bool WeaponBonusApplies(string stat, in ShipComponentAbilityStats part, bool isMega)
        {
            switch (stat)
            {
                case "FP": return Has(part.firePower, part.firePowerPerExtraLevel);
                case "BSPD": return !isMega && Has(part.bulletSpeed, part.bulletSpeedPerExtraLevel);
                case "RANGE": return !isMega && Has(part.bulletRange, part.bulletRangePerExtraLevel);
                case "RAM": return Has(part.rammingPower, part.rammingPowerPerExtraLevel);
                case "HP": return Has(part.healthCap, part.healthCapPerExtraLevel);
                case "H.REG": return Has(part.healthRegen, part.healthRegenPerExtraLevel);
                case "EN": return Has(part.energyCap, part.energyCapPerExtraLevel);
                case "E.REG": return Has(part.energyRegen, part.energyRegenPerExtraLevel);
                default: return false;
            }
        }

        /// <summary>True when a part has any of this stat, now or from levels.</summary>
        static bool Has(float baseValue, float perLevel) => baseValue > 0.0001f || perLevel > 0.0001f;

        /// <summary>
        /// Fills <see cref="s_Rows"/> with every bonus the family has this match.
        /// </summary>
        /// <returns>False when the family is stock (home worlds always are).</returns>
        static bool CollectBonuses(int familyIndex)
        {
            FamilyStatHudCopy.CollectBonusRows(
                MegaShipStatsCalculator.ResolveFleetBonuses(familyIndex), s_Rows, includeIdentity: false);
            return s_Rows.Count > 0;
        }

        /// <summary>True for the first bought weapon in the list with its family.</summary>
        static bool IsFirstOfItsFamily(int index)
        {
            for (int i = 0; i < index; i++)
            {
                if (s_Sources[i].IsPurchased
                    && s_Sources[i].FamilyConfigIndex == s_Sources[index].FamilyConfigIndex)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Uppercase planet name, or empty when it cannot be known for sure.
        /// Bought weapons carry a planet stamp. A hull does not, so its planet is named only
        /// when exactly one planet sells that family with that gun.
        /// </summary>
        static string ResolvePlanetName(in BankSource source)
        {
            int planetId = source.PlanetId;
            if (planetId <= 0)
            {
                // Every team's home sells the same ship, so the team world cannot be told apart.
                if (source.FamilyConfigIndex <= PlanetShipFamilyAssignment.HomeFamilyConfigIndex)
                    return source.IsPurchased ? string.Empty : "A HOME WORLD";
                if (!EcsGameBridge.TryFindUniquePlanetForFamilyAndBank(
                        source.FamilyConfigIndex, source.PlanetBankIndex, out planetId))
                    return string.Empty;
            }

            string name = OrbitStationUI.ResolveGearSourcePlanetName(planetId);
            return string.IsNullOrEmpty(name) ? string.Empty : name.ToUpperInvariant();
        }

        /// <summary>Uppercase ship family name for a config slot, e.g. <c>COSMIC SHARK</c>.</summary>
        static string FamilyCaption(int familyIndex)
        {
            PlanetShipFamilyConfig config = PlanetShipFamilyConfig.LoadDefault();
            PlanetShipFamilyConfig.ShipFamilyEntry entry = config != null
                ? config.GetFamilyByConfigIndex(familyIndex)
                : null;
            return FamilyStatHudCopy.FormatFamilyCaption(entry != null ? entry.shipFamilyDefinition : null);
        }

        // --------------------------------------------------------------------------
        // Lines and numbers
        // --------------------------------------------------------------------------

        /// <summary>One label and value. The value column lines up down the card.</summary>
        static void AppendRow(StringBuilder sb, string label, string valueHex, string value)
        {
            sb.Append("<color=#").Append(FamilyStatHudCopy.HexNeutral).Append('>').Append(label)
                .Append("</color>").Append(ValueColumn)
                .Append("<color=#").Append(valueHex).Append('>').Append(value).Append("</color>")
                .AppendLine();
        }

        /// <summary>Row for a bullet type multiplier. Skipped at 1x, or when the asset left it unset.</summary>
        static void AppendMultiplierRow(StringBuilder sb, string label, float multiplier)
        {
            float mul = BulletBankCombatLogic.SafeMul(multiplier);
            if (Mathf.Abs(mul - 1f) < 0.0005f)
                return;
            AppendRow(sb, label, mul > 1f ? FamilyStatHudCopy.HexBoost : FamilyStatHudCopy.HexPenalty, Percent(mul - 1f));
        }

        /// <summary>Row for a family bonus, coloured the same way as the Orbit Menu list.</summary>
        static void AppendBonusRow(StringBuilder sb, in FamilyStatHudCopy.BonusRow row) =>
            AppendRow(sb, row.FullLabel, FamilyStatHudCopy.HexForRow(row), FamilyStatHudCopy.FormatSignedPercent(row));

        /// <summary>Adds a bonus that does not count here to the single quiet line under the rows.</summary>
        static void AppendUnused(in FamilyStatHudCopy.BonusRow row)
        {
            if (s_Unused.Length > 0)
                s_Unused.Append(", ");
            s_Unused.Append(row.FullLabel).Append(' ').Append(FamilyStatHudCopy.FormatSignedPercent(row));
        }

        static void AppendMutedLine(StringBuilder sb, string text) =>
            sb.Append("<color=#").Append(HexMute).Append('>').Append(text).Append("</color>").AppendLine();

        /// <summary>A fraction as a signed percent: 0.15 is <c>+15%</c>.</summary>
        static string Percent(float fraction)
        {
            string body = (Mathf.Abs(fraction) * 100f).ToString("0.#", CultureInfo.InvariantCulture);
            return (fraction < 0f ? "-" : "+") + body + "%";
        }

        /// <summary>At most two decimals, always with a dot.</summary>
        static string F(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
