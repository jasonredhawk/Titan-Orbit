#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using TitanOrbit.Data;
using UnityEngine;

namespace TitanOrbit.Editor
{
    /// <summary>How a ship's power compares with a typical ship of the same level.</summary>
    public enum ShipBalanceVerdict
    {
        /// <summary>Cannot be judged: it has no stats, or nothing at its level to compare with.</summary>
        None = 0,
        Fair = 1,
        TooStrong = 2,
        TooWeak = 3,
    }

    /// <summary>How much an issue matters. Lower values sort first.</summary>
    public enum ShipIssueKind
    {
        /// <summary>The tree cuts the ship.</summary>
        Cut = 0,
        /// <summary>In the game, but a part is missing or does nothing.</summary>
        Problem = 1,
        /// <summary>Much stronger or weaker than other ships of its level.</summary>
        Balance = 2,
        /// <summary>Usable, but no player can buy it right now.</summary>
        NotUsed = 3,
        /// <summary>Worth knowing. Nothing to fix.</summary>
        Note = 4,
    }

    /// <summary>One thing to know about a ship, and what to do about it.</summary>
    public struct ShipIssue
    {
        public ShipIssueKind kind;
        /// <summary>A few words for the table ("no engine").</summary>
        public string label;
        /// <summary>Full sentence for the detail panel.</summary>
        public string text;
        /// <summary>What to do. Null when there is nothing to do.</summary>
        public string fix;
    }

    /// <summary>
    /// Middle values of the ships players can buy at one level. We use the median (the middle
    /// ship) instead of the average, so one ship with 16 guns cannot drag the comparison up.
    /// </summary>
    public sealed class ShipBalanceTypical
    {
        public int shipCount;
        public float guns;
        public float damage;
        public float health;
        public float energyRegen;
        public float moveSpeed;
        public float turnSpeed;
    }

    /// <summary>One worksheet row plus everything the inspector works out from it.</summary>
    public sealed class ShipBalanceEntry
    {
        public ShipFamilyBalanceRankRow row;
        /// <summary>True when the designer took this ship's whole family out of the game.</summary>
        public bool familyLeftOut;
        /// <summary>Typical ship of the same level. Never null, but can have no ships in it.</summary>
        public ShipBalanceTypical typical;
        public ShipBalanceVerdict verdict;
        public readonly List<ShipIssue> issues = new List<ShipIssue>();

        public float damageRatio;
        public float healthRatio;
        public float speedRatio;
        /// <summary>
        /// Overall strength, 1 = typical. Damage and health count equally, so a fragile ship with
        /// big guns can still be fair.
        /// </summary>
        public float powerRatio;

        /// <summary>
        /// True when the designer has something to fix. Solid models, ships left out on purpose,
        /// and usable ships waiting for a slot do not count.
        /// </summary>
        public bool NeedsFixing =>
            row.status != ShipFamilyShipStatus.OnePieceModel
            && !row.leaveOut
            && issues.Count > 0
            && issues[0].kind <= ShipIssueKind.Balance;
    }

    /// <summary>
    /// [EDITOR] Turns worksheet rows into verdicts and plain-language issues.
    /// <para>
    /// [TITAN-ORBIT] Each ship is compared with ships of its own tree level across all families.
    /// Comparing every ship with one overall average would call every level 1 ship weak and every
    /// level 6 ship strong. Titans are only compared with Titans.
    /// </para>
    /// Drawn by <see cref="ShipFamilyBalanceRankCatalogEditor"/>.
    /// </summary>
    public static class ShipFamilyBalanceReport
    {
        /// <summary>A single stat this far from typical is worth a note, even on a fair ship.</summary>
        const float StatFarAbove = 2f;
        const float StatFarBelow = 0.5f;

        /// <summary>Builds one entry per row. Titans and family ships never share a comparison.</summary>
        public static List<ShipBalanceEntry> Build(ShipFamilyBalanceRankCatalog catalog)
        {
            var entries = new List<ShipBalanceEntry>();
            if (catalog == null)
                return entries;

            AddEntries(catalog, catalog.regularRows, entries);
            AddEntries(catalog, catalog.megaRows, entries);
            return entries;
        }

        /// <summary>Middle value of a list, or 0 when it is empty. Sorts the list.</summary>
        public static float Median(List<float> values)
        {
            if (values == null || values.Count == 0)
                return 0f;
            values.Sort();
            int middle = values.Count / 2;
            return values.Count % 2 == 1 ? values[middle] : 0.5f * (values[middle - 1] + values[middle]);
        }

        static void AddEntries(
            ShipFamilyBalanceRankCatalog catalog,
            List<ShipFamilyBalanceRankRow> rows,
            List<ShipBalanceEntry> dest)
        {
            if (rows == null)
                return;

            var typicalByLevel = new Dictionary<int, ShipBalanceTypical>();
            for (int i = 0; i < rows.Count; i++)
            {
                ShipFamilyBalanceRankRow row = rows[i];
                if (row == null)
                    continue;
                if (!typicalByLevel.TryGetValue(row.treeLevel, out ShipBalanceTypical typical))
                {
                    typical = MeasureTypical(rows, row.treeLevel);
                    typicalByLevel[row.treeLevel] = typical;
                }

                dest.Add(BuildEntry(catalog, row, typical));
            }
        }

        /// <summary>Only ships players can buy count, so a broken ship cannot shift the middle.</summary>
        static ShipBalanceTypical MeasureTypical(List<ShipFamilyBalanceRankRow> rows, int level)
        {
            var guns = new List<float>();
            var damage = new List<float>();
            var health = new List<float>();
            var energyRegen = new List<float>();
            var move = new List<float>();
            var turn = new List<float>();
            for (int i = 0; i < rows.Count; i++)
            {
                ShipFamilyBalanceRankRow row = rows[i];
                if (row == null || row.treeLevel != level || row.status != ShipFamilyShipStatus.InGame
                    || ShipFamilyShipChoice.IsFamilyExcluded(row.family))
                    continue;
                guns.Add(row.gunCount);
                damage.Add(row.bankDps);
                health.Add(row.healthCap);
                energyRegen.Add(row.energyRegen);
                move.Add(row.moveSpeed);
                turn.Add(row.turnSpeed);
            }

            return new ShipBalanceTypical
            {
                shipCount = guns.Count,
                guns = Median(guns),
                damage = Median(damage),
                health = Median(health),
                energyRegen = Median(energyRegen),
                moveSpeed = Median(move),
                turnSpeed = Median(turn),
            };
        }

        static ShipBalanceEntry BuildEntry(
            ShipFamilyBalanceRankCatalog catalog,
            ShipFamilyBalanceRankRow row,
            ShipBalanceTypical typical)
        {
            var entry = new ShipBalanceEntry
            {
                row = row,
                familyLeftOut = ShipFamilyShipChoice.IsFamilyExcluded(row.family),
                typical = typical,
                damageRatio = Ratio(row.bankDps, typical.damage),
                healthRatio = Ratio(row.healthCap, typical.health),
                speedRatio = Ratio(row.moveSpeed, typical.moveSpeed),
            };
            // Geometric mean: twice the damage with half the health comes out as exactly fair.
            entry.powerRatio = Mathf.Sqrt(entry.damageRatio * entry.healthRatio);

            bool canJudge = string.IsNullOrEmpty(row.cutReason)
                && typical.shipCount > 0
                && row.healthCap > 0f;
            if (!canJudge)
                entry.verdict = ShipBalanceVerdict.None;
            else if (entry.powerRatio >= catalog.tooStrongAt)
                entry.verdict = ShipBalanceVerdict.TooStrong;
            else if (entry.powerRatio <= catalog.tooWeakAt)
                entry.verdict = ShipBalanceVerdict.TooWeak;
            else
                entry.verdict = ShipBalanceVerdict.Fair;

            AddCutIssue(entry);
            AddPartIssues(entry);
            AddBalanceIssues(entry);
            AddNotUsedIssue(entry);

            // Worst first. Insertion order breaks ties, because List.Sort is not stable.
            var ordered = new List<ShipIssue>(entry.issues.Count);
            for (int kind = 0; kind <= (int)ShipIssueKind.Note; kind++)
            {
                for (int i = 0; i < entry.issues.Count; i++)
                {
                    if ((int)entry.issues[i].kind == kind)
                        ordered.Add(entry.issues[i]);
                }
            }

            entry.issues.Clear();
            entry.issues.AddRange(ordered);
            return entry;
        }

        static float Ratio(float value, float typical) => typical > 0.0001f ? value / typical : 0f;

        /// <summary>The ship is missing something the tree insists on.</summary>
        static void AddCutIssue(ShipBalanceEntry entry)
        {
            ShipFamilyBalanceRankRow row = entry.row;
            if (string.IsNullOrEmpty(row.cutReason))
                return;

            if (row.family != null && row.partCount == 0)
            {
                Add(entry, ShipIssueKind.Cut, "solid model",
                    "This is one solid model with no separate parts, so it has no guns, engines, or stats.",
                    "Rebuild it from the family's part prefabs, or leave it out.");
                return;
            }

            bool isTitan = row.family == null;
            if (row.weaponPartCount == 0 || isTitan)
            {
                Add(entry, ShipIssueKind.Cut, "no weapon",
                    "It has no weapon, so it is cut from the game.",
                    isTitan
                        ? "Add a gun to the prefab, or give one of its parts Fire Power on the Parts tab."
                        : SuggestPart(row.family, "weapon", ShipFamilyShipAuditor.IsWeaponPart));
            }

            if (!isTitan && row.engineCount == 0 && row.thrusterCount == 0)
            {
                Add(entry, ShipIssueKind.Cut, "no engine",
                    "It has no engine and no thruster, so it is cut from the game.",
                    SuggestPart(row.family, "engine or thruster", (id, type) =>
                        ShipFamilyShipAuditor.IsEnginePart(id, type)
                        || ShipFamilyShipAuditor.IsThrusterPart(id, type)));
            }

            if (row.treeIndex >= 0 && !isTitan)
            {
                Add(entry, ShipIssueKind.Cut, "still in tree",
                    "It is still in the upgrade tree. The next build or Update Everything removes it.", null);
            }
        }

        /// <summary>The ship works, but a part is missing or is not doing its job.</summary>
        static void AddPartIssues(ShipBalanceEntry entry)
        {
            ShipFamilyBalanceRankRow row = entry.row;

            // [TITAN-ORBIT] A Titan pays its shot's damage in energy, and a gun waits until the whole
            // shot is paid for. A shot that costs more than a full battery never comes.
            if (row.family == null && row.biggestShot > row.energyCap)
            {
                Add(entry, ShipIssueKind.Problem, "gun too big for its battery",
                    $"One shot of its biggest gun costs {row.biggestShot:0} energy, but a full battery holds "
                    + $"{row.energyCap:0}. That gun never fires, and it holds up the other guns.",
                    "Make the gun smaller in the prefab, or add parts that give energy.");
            }

            if (row.family == null || row.partCount == 0)
                return;

            bool misnamed = row.misnamedPartCount > 0;
            if (misnamed)
            {
                Add(entry, ShipIssueKind.Problem, "wrong part names",
                    $"{row.misnamedPartCount} of its parts have another part's name inside the ship: "
                    + string.Join(", ", row.misnamedParts)
                    + ". The game reads the name inside the ship, so it gives them the wrong stats.",
                    "Press Fix Part Names.");
            }

            if (row.weaponPartCount > 0 && row.bankDps <= 0.01f)
            {
                Add(entry, ShipIssueKind.Problem, "guns do nothing",
                    "Its weapon parts add up to no damage.",
                    "Give its weapon parts Fire Power and Fire Rate in the family's Components list.");
            }

            // Stats no part supplies. Each is explained by the missing part when there is one, and
            // whatever is left over gets its own line.
            var missing = new List<string>(row.defaultedStats ?? new List<string>());
            bool flies = row.engineCount > 0 || row.thrusterCount > 0;

            if (row.engineCount == 0 && flies)
            {
                string lost = TakeStats(missing, "move speed", "energy regen");
                Add(entry, ShipIssueKind.Problem, "no engine",
                    lost == null
                        ? "It has no engine. Its thrusters do the engine's job."
                        : $"It has no engine, so its {lost} is only the family's default number.",
                    SuggestPart(row.family, "engine", ShipFamilyShipAuditor.IsEnginePart));
            }
            else if (!flies)
            {
                // Already cut for having no engine or thruster.
                TakeStats(missing, "move speed", "energy regen", "acceleration");
            }

            if (row.thrusterCount == 0 && flies)
            {
                string lost = TakeStats(missing, "acceleration");
                Add(entry, ShipIssueKind.Note, "no thruster",
                    lost == null
                        ? "It has no thruster. Other parts give it acceleration."
                        : "It has no thruster, so its acceleration is only the family's default number.",
                    null);
            }

            if (row.tailCount == 0)
            {
                string lost = TakeStats(missing, "turn speed");
                if (lost != null)
                {
                    AddMissingPart(entry, "tail",
                        "It has no tail or fin, so its turn speed is only the family's default number.",
                        (id, type) => ShipFamilyPartTypes.IsTurn(type));
                }
            }

            if (row.cockpitCount == 0)
            {
                AddMissingPart(entry, "cockpit", "It has no cockpit.",
                    (id, type) => string.Equals(type, ShipFamilyPartTypes.Cockpit, StringComparison.OrdinalIgnoreCase));
            }

            if (missing.Count > 0)
            {
                Add(entry, ShipIssueKind.Problem,
                    "no " + missing[0] + (missing.Count > 1 ? $" +{missing.Count - 1}" : string.Empty),
                    "None of its parts give it " + string.Join(" or ", missing)
                    + ", so the game uses the family's default number.",
                    misnamed
                        ? "Fix the part names first. That may be all it needs."
                        : "Add a part that gives this stat, or raise it on a part the ship already has.");
            }

            if (row.unlistedParts != null && row.unlistedParts.Count > 0)
            {
                Add(entry, ShipIssueKind.Problem, "unknown part",
                    "The family does not know these parts, so they add nothing: "
                    + string.Join(", ", row.unlistedParts) + ".",
                    "Press Update Everything to add them.");
            }
        }

        /// <summary>Overall verdict first, then any single stat that is far from typical.</summary>
        static void AddBalanceIssues(ShipBalanceEntry entry)
        {
            if (entry.verdict == ShipBalanceVerdict.None)
                return;

            ShipFamilyBalanceRankRow row = entry.row;
            string typicalName = row.family == null ? "a typical Titan" : $"a typical level {row.treeLevel} ship";
            string detail = $"It has {Times(entry.powerRatio)} the power of {typicalName}: "
                + $"{Times(entry.damageRatio)} the damage and {Times(entry.healthRatio)} the health.";

            if (entry.verdict == ShipBalanceVerdict.TooStrong)
            {
                Add(entry, ShipIssueKind.Balance, "too strong", detail,
                    entry.damageRatio >= entry.healthRatio
                        ? SuggestFewerGuns(entry)
                        : "Shrink or remove its biggest cockpit and hull parts to bring its health down.");
            }
            else if (entry.verdict == ShipBalanceVerdict.TooWeak)
            {
                Add(entry, ShipIssueKind.Balance, "too weak", detail,
                    entry.damageRatio <= entry.healthRatio
                        ? $"Add or enlarge a weapon. It has {row.gunCount}, and a typical one has {entry.typical.guns:0.#}."
                        : "Enlarge its cockpit or add hull parts to raise its health.");
            }

            // A fair ship can still be lopsided. Say so without counting it as broken.
            ShipIssueKind kind = ShipIssueKind.Note;
            if (entry.verdict == ShipBalanceVerdict.Fair)
            {
                AddStatNote(entry, kind, "damage", entry.damageRatio, typicalName);
                AddStatNote(entry, kind, "health", entry.healthRatio, typicalName);
            }

            AddStatNote(entry, kind, "move speed", entry.speedRatio, typicalName);
            AddStatNote(entry, kind, "turn speed", Ratio(row.turnSpeed, entry.typical.turnSpeed), typicalName);
            AddStatNote(entry, kind, "energy regen", Ratio(row.energyRegen, entry.typical.energyRegen), typicalName);
        }

        static void AddStatNote(
            ShipBalanceEntry entry, ShipIssueKind kind, string stat, float ratio, string typicalName)
        {
            if (ratio <= 0f || (ratio < StatFarAbove && ratio > StatFarBelow))
                return;
            Add(entry, kind, (ratio >= StatFarAbove ? "high " : "low ") + stat,
                $"Its {stat} is {Times(ratio)} that of {typicalName}.", null);
        }

        /// <summary>The ship is fine, but players cannot buy it.</summary>
        static void AddNotUsedIssue(ShipBalanceEntry entry)
        {
            ShipFamilyBalanceRankRow row = entry.row;
            int slots = ShipFamilyShipListUtility.TreeSlotCount;
            if (ShipFamilyShipChoice.IsWaitingToLeave(row))
            {
                Add(entry, ShipIssueKind.NotUsed, "leaves on update",
                    "You excluded this ship, but it is still in the upgrade tree.",
                    "Press Update Everything to take it out.");
                return;
            }

            switch (row.status)
            {
                case ShipFamilyShipStatus.PastLastSlot:
                    Add(entry, ShipIssueKind.NotUsed, "no slot left",
                        $"The game shows {slots} ships per family, and this is number {row.treeIndex + 1}. "
                        + "Players cannot buy it.",
                        "Untick a ship you like less, then press Update Everything.");
                    break;
                case ShipFamilyShipStatus.NotInTree:
                    bool treeIsFull = row.family.upgradeTree != null && row.family.upgradeTree.Count >= slots;
                    Add(entry, ShipIssueKind.NotUsed, treeIsFull ? "tree is full" : "not in tree",
                        treeIsFull
                            ? $"It is ready to use, but all {slots} slots in the upgrade tree are taken."
                            : "It is ready to use, but it is not in the upgrade tree.",
                        treeIsFull
                            ? "Untick a ship you like less, then press Update Everything."
                            : "Press Update Everything to add it.");
                    break;
                case ShipFamilyShipStatus.LeftOut:
                    Add(entry, ShipIssueKind.NotUsed, "excluded",
                        "You excluded this ship, so it is not in the game.", null);
                    break;
            }
        }

        /// <summary>
        /// Adds an issue for a part the ship lacks. When the whole family has no such part, no
        /// change to this ship could fix it, so it is only a note.
        /// </summary>
        static void AddMissingPart(
            ShipBalanceEntry entry, string part, string text, Func<string, string, bool> isKind)
        {
            ShipFamilyDefinition family = entry.row.family;
            bool familyHasPart = ShipFamilyShipAuditor.FindFamilyParts(
                family, ShipFamilyDefinitionEditor.ResolveProfileSet(family), isKind).Count > 0;
            Add(entry, familyHasPart ? ShipIssueKind.Problem : ShipIssueKind.Note, "no " + part, text,
                SuggestPart(family, part, isKind));
        }

        /// <summary>Moves the named stats out of the list. Returns them as text, or null if none were there.</summary>
        static string TakeStats(List<string> missing, params string[] stats)
        {
            var taken = new List<string>();
            for (int i = 0; i < stats.Length; i++)
            {
                if (missing.Remove(stats[i]))
                    taken.Add(stats[i]);
            }

            return taken.Count == 0 ? null : string.Join(" and ", taken);
        }

        /// <summary>Names a part the family already has, or says that it has none.</summary>
        static string SuggestPart(
            ShipFamilyDefinition family, string kind, Func<string, string, bool> isKind)
        {
            List<string> parts = ShipFamilyShipAuditor.FindFamilyParts(
                family, ShipFamilyDefinitionEditor.ResolveProfileSet(family), isKind);
            return parts.Count == 0
                ? $"{family.familyId} has no {kind} part in its Components list. Make one named "
                  + $"{family.familyId}_Something first, then add it to the list."
                : $"Add a {kind} part to the prefab, such as {parts[0]}.";
        }

        /// <summary>How many guns to remove so damage lands near typical.</summary>
        static string SuggestFewerGuns(ShipBalanceEntry entry)
        {
            int guns = entry.row.gunCount;
            int keep = Mathf.Max(1, Mathf.RoundToInt(guns / Mathf.Max(0.01f, entry.damageRatio)));
            return keep < guns
                ? $"Remove about {guns - keep} of its {guns} guns, or make them smaller. "
                  + $"A typical one has {entry.typical.guns:0.#}."
                : "Make its guns smaller to bring its damage down.";
        }

        static string Times(float ratio) => ratio.ToString("0.0#") + "x";

        static void Add(ShipBalanceEntry entry, ShipIssueKind kind, string label, string text, string fix)
        {
            entry.issues.Add(new ShipIssue { kind = kind, label = label, text = text, fix = fix });
        }
    }
}
#endif
