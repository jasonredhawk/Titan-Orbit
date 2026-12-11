using System;
using System.Collections.Generic;
using Unity.Mathematics;
using Random = Unity.Mathematics.Random;

namespace TitanOrbit.Data
{
    /// <summary>
    /// Match-scoped upgrade trees. Each planet, including every team's home world,
    /// draws its own subset of that family's folder and lays those hulls into the
    /// 21 grade slots (level 1 has 1 ship, level 2 has 2, … level 6 has 6).
    /// Level 7 Titans stay on the MEGA catalog and are not part of this roll.
    /// Server and client both hash <c>matchSeed + planetId + family index</c>,
    /// so the tree is not replicated. The ship stores
    /// <c>ShipState.UpgradeTreePlanetId</c> so the hull it flies is the planet
    /// it bought from, even while the player browses a different world.
    /// With no match seed, or when the folder is not larger than the grade list,
    /// callers keep the authored <see cref="ShipFamilyDefinition.upgradeTree"/>.
    /// Paired with <see cref="ShipFamilyMatchBonuses"/> (same seed lifetime)
    /// and <see cref="PlanetShipFamilyConfig.GetChassisIdForPlanetAndIndex"/>.
    /// </summary>
    public static class PlanetUpgradeTreeRoll
    {
        /// <summary>
        /// Salt so this stream does not reuse planet placement, bullet banks,
        /// or the fleet-bonus roll.
        /// </summary>
        const uint StreamSalt = 0xC0FFEE21u;

        /// <summary>
        /// One built tree. The key is the match, the planet, and the family slot
        /// so two moons that share Cosmic Shark still get different lineups.
        /// </summary>
        struct RollKey : IEquatable<RollKey>
        {
            public uint Seed;
            public int PlanetId;
            public int FamilyIndex;

            public bool Equals(RollKey other) =>
                Seed == other.Seed && PlanetId == other.PlanetId && FamilyIndex == other.FamilyIndex;

            public override bool Equals(object obj) => obj is RollKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = (int)Seed;
                    hash = (hash * 397) ^ PlanetId;
                    hash = (hash * 397) ^ FamilyIndex;
                    return hash;
                }
            }
        }

        /// <summary>One candidate inside the in-progress sort. Small enough to insertion-sort.</summary>
        struct Pick
        {
            public int PoolIndex;
            public float Power;
            public string Name;
        }

        /// <summary>
        /// Built trees for the current match. Created on first lookup for that
        /// planet, then reused. Not walked per tick — stat apply and the orbit
        /// menu hit it only when the hull or the open store changes.
        /// </summary>
        static readonly Dictionary<RollKey, ShipFamilyChassisTierEntry[]> Cache =
            new Dictionary<RollKey, ShipFamilyChassisTierEntry[]>(32);

        /// <summary>
        /// Planets whose pool is not actually larger than the grades once empty
        /// rows are skipped. Remembered so the menu does not rebuild that list
        /// on every card paint.
        /// </summary>
        static readonly HashSet<RollKey> NoSubset = new HashSet<RollKey>();

        /// <summary>
        /// How many family-hull grades exist. Levels 1–6 of
        /// <see cref="UpgradeTree.GetShipCountForLevel"/> (the triangle), not the 3 Titans.
        /// </summary>
        public static int GradeSlotCount
        {
            get
            {
                // --- Triangle ---
                // [TITAN-ORBIT] 1+2+3+4+5+6 = 21. Computed from the same helper the
                // UI and the purchase RPC use, so a grade-count change cannot drift.
                int count = 0;
                for (int level = 1; level <= 6; level++)
                    count += UpgradeTree.GetShipCountForLevel(level);
                return count;
            }
        }

        /// <summary>
        /// Drops every built tree. Called when the match seed changes or the
        /// player leaves the match. The next lookup rebuilds from that seed.
        /// </summary>
        public static void Clear()
        {
            Cache.Clear();
            NoSubset.Clear();
        }

        /// <summary>
        /// Hull at one ladder index for this planet, or false when this planet
        /// should use the authored upgrade tree (no seed, small pool, bad index).
        /// </summary>
        /// <param name="family">Family whose folder is the candidate list.</param>
        /// <param name="familyIndex">Index into PlanetShipFamilyConfig.families. Part of the hash.</param>
        /// <param name="planetId">Stable planet id. Homes use the team number. Neutrals are 100+.</param>
        /// <param name="index">Linear ladder index. 0 is level 1. Level 7 indexes are out of range here.</param>
        /// <param name="slot">Clone whose grade and chassis id belong to this planet only.</param>
        /// <returns>True when <paramref name="slot"/> is a rolled hull.</returns>
        public static bool TryGetSlot(
            ShipFamilyDefinition family,
            int familyIndex,
            int planetId,
            int index,
            out ShipFamilyChassisTierEntry slot)
        {
            slot = null;
            if (!TryGetSlots(family, familyIndex, planetId, out ShipFamilyChassisTierEntry[] slots))
                return false;
            if (slots == null || index < 0 || index >= slots.Length)
                return false;

            slot = slots[index];
            return slot != null;
        }

        /// <summary>
        /// Full rolled lineup for one planet, or false when the authored tree should show.
        /// The array is cached. Callers must not write into its entries.
        /// </summary>
        /// <param name="family">Family asset. Its <c>chassisPool</c> is the folder.</param>
        /// <param name="familyIndex">Catalog slot. Mixed into the hash so families do not share a roll.</param>
        /// <param name="planetId">Which world. Zero skips the roll (editor, menu, unset stamp).</param>
        /// <param name="slots">21 clones ordered cheapest-band first, or null when false.</param>
        /// <returns>True when this planet has its own subset.</returns>
        public static bool TryGetSlots(
            ShipFamilyDefinition family,
            int familyIndex,
            int planetId,
            out ShipFamilyChassisTierEntry[] slots)
        {
            slots = null;
            uint seed = ShipFamilyMatchBonuses.ActiveMatchSeed;
            // No match yet: inspectors and the main menu keep the authored lineup.
            if (seed == 0 || family == null || planetId <= 0)
                return false;

            int gradeCount = GradeSlotCount;
            if (family.chassisPool == null || family.chassisPool.Count <= gradeCount)
                return false;

            var key = new RollKey
            {
                Seed = seed,
                PlanetId = planetId,
                FamilyIndex = familyIndex,
            };
            if (NoSubset.Contains(key))
                return false;
            if (Cache.TryGetValue(key, out slots) && slots != null)
                return true;

            slots = Build(family, familyIndex, planetId, seed, gradeCount);
            if (slots == null)
            {
                NoSubset.Add(key);
                return false;
            }

            Cache[key] = slots;
            return true;
        }

        /// <summary>
        /// Picks <paramref name="gradeCount"/> distinct pool rows and sorts them
        /// into the triangle the same way the family inspector builds a tree:
        /// cheapest level-1 cost fills the early grades, then each grade is
        /// ordered left-to-right by that grade's own gem cost.
        /// </summary>
        static ShipFamilyChassisTierEntry[] Build(
            ShipFamilyDefinition family,
            int familyIndex,
            int planetId,
            uint seed,
            int gradeCount)
        {
            // --- Eligible rows ---
            // A pool entry with no prefab cannot be flown. Skip it without
            // changing the relative order of the rows the editor wrote.
            List<ShipFamilyChassisCandidate> pool = family.chassisPool;
            int eligible = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                ShipFamilyChassisTierEntry hull = pool[i]?.hull;
                if (hull != null && hull.prefab != null)
                    eligible++;
            }

            if (eligible <= gradeCount)
                return null;

            int[] eligibleIndex = new int[eligible];
            int written = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                ShipFamilyChassisTierEntry hull = pool[i]?.hull;
                if (hull == null || hull.prefab == null)
                    continue;
                eligibleIndex[written++] = i;
            }

            // --- Deterministic subset ---
            // [TITAN-ORBIT] Knuth mix on the planet id so worlds 1 and 2, or
            // neutrals 100 and 101, do not draw the same first hull.
            // Partial Fisher–Yates: only the first gradeCount entries are the draw.
            uint planetSalt = unchecked((uint)planetId * 2654435761u);
            uint familySalt = unchecked((uint)familyIndex * 2246822519u);
            Random rng = Random.CreateFromIndex(seed ^ planetSalt ^ familySalt ^ StreamSalt);
            for (int i = 0; i < gradeCount; i++)
            {
                int swap = rng.NextInt(i, eligible);
                int tmp = eligibleIndex[i];
                eligibleIndex[i] = eligibleIndex[swap];
                eligibleIndex[swap] = tmp;
            }

            var picks = new Pick[gradeCount];
            for (int i = 0; i < gradeCount; i++)
            {
                int poolIndex = eligibleIndex[i];
                ShipFamilyChassisTierEntry hull = pool[poolIndex].hull;
                picks[i].PoolIndex = poolIndex;
                picks[i].Power = hull != null ? hull.powerScore : 0f;
                picks[i].Name = hull != null && hull.chassisId != null ? hull.chassisId : string.Empty;
            }

            // Level-1 price decides which grade band a hull belongs to.
            SortRange(picks, 0, gradeCount, pool, shipLevel: 1);

            var slots = new ShipFamilyChassisTierEntry[gradeCount];
            int cursor = 0;
            int level = 1;
            int chunk = 1;
            while (cursor < gradeCount && level <= 6)
            {
                int count = chunk;
                if (count > gradeCount - cursor)
                    count = gradeCount - cursor;

                // Inside the band, the price at that ship level orders the cards.
                SortRange(picks, cursor, count, pool, level);
                for (int k = 0; k < count; k++)
                {
                    ShipFamilyChassisTierEntry source = pool[picks[cursor + k].PoolIndex].hull;
                    slots[cursor + k] = source.CloneAtGrade(level);
                }

                cursor += count;
                chunk++;
                level++;
            }

            return slots;
        }

        /// <summary>
        /// Insertion sort of <paramref name="count"/> picks starting at
        /// <paramref name="start"/>. Cheap hulls first. Ties fall through to
        /// lower power, then chassis id, so the same seed cannot jitter.
        /// </summary>
        static void SortRange(
            Pick[] picks,
            int start,
            int count,
            List<ShipFamilyChassisCandidate> pool,
            int shipLevel)
        {
            int end = start + count;
            for (int i = start + 1; i < end; i++)
            {
                Pick key = picks[i];
                int keyCost = Cost(pool, key.PoolIndex, shipLevel);
                int j = i - 1;
                while (j >= start && Compare(pool, picks[j], key, shipLevel, keyCost) > 0)
                {
                    picks[j + 1] = picks[j];
                    j--;
                }

                picks[j + 1] = key;
            }
        }

        /// <summary>Negative when <paramref name="a"/> should sit left of <paramref name="b"/>.</summary>
        static int Compare(
            List<ShipFamilyChassisCandidate> pool,
            Pick a,
            Pick b,
            int shipLevel,
            int bCost)
        {
            int cost = Cost(pool, a.PoolIndex, shipLevel).CompareTo(bCost);
            if (cost != 0)
                return cost;
            int power = a.Power.CompareTo(b.Power);
            if (power != 0)
                return power;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        }

        static int Cost(List<ShipFamilyChassisCandidate> pool, int poolIndex, int shipLevel)
        {
            ShipFamilyChassisCandidate candidate = pool[poolIndex];
            if (candidate == null)
                return 0;
            return candidate.GemCostAtLevel(shipLevel);
        }
    }
}
