using System;
using System.Collections.Generic;
using TitanOrbit.Data;
using Unity.Entities;
using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Grows the ship's parts when extra Orbit Menu GEAR is stacked on them.
    /// [TITAN-ORBIT] An extra cockpit adds stats but no second cockpit appears on the hull, so
    /// the cockpit that is already there gets bigger instead. The growth is the average
    /// percentage the extras add across that part type's stats
    /// (<see cref="ShipComponentExtraLevelMath.AverageAddedFraction(IReadOnlyList{string}, IReadOnlyList{ShipComponentAbilityStats}, int, int, IReadOnlyList{ShipFamilySpecialBonuses}, Func{int, bool}, Func{int, bool})"/>):
    /// +30% average value makes the part 1.3× as big. Several extras of one type add up.
    /// Parts never shrink below their hull size.
    /// <para>
    /// A purchase that becomes the primary has its own mesh swapped in
    /// (<see cref="ShipComponentVisualSwapLogic"/>), and that mesh is 1×. Growing it for the
    /// same stats would count the upgrade twice. Only the other purchases grow it.
    /// </para>
    /// <para>
    /// The same factors drive the on-screen mesh
    /// (<see cref="ShipComponentAttributeScaleLogic"/>), the hull collider
    /// (<see cref="ShipHullColliderLogic"/>), and the hull mass
    /// (<see cref="ShipStatApplyLogic"/>), so a bigger part is also heavier.
    /// </para>
    /// <para>
    /// This type also owns the equipment-buffer helpers those systems need:
    /// catalog id collection, source-family lookup, and the dirty keys for mesh-swap
    /// and hull rebakes.
    /// </para>
    /// </summary>
    public static class ShipComponentStoreVisualScaleLogic
    {
        /// <summary>
        /// Treat ratios this close to 1 as "no grow" so float noise does not dirty collider bakes.
        /// </summary>
        const float GrowEpsilon = 0.001f;

        /// <summary>
        /// [TITAN-ORBIT] Hard ceiling so a stack of strong extras cannot explode
        /// the mesh (playtest clamp — not a combat stat cap).
        /// </summary>
        public const float MaxGroupScale = 3f;

        /// <summary>
        /// Per attribute-scale group multipliers. Default (all zeros) means "unset" —
        /// callers must treat that as <see cref="Identity"/> (see <see cref="Resolve"/>).
        /// </summary>
        public struct StoreVisualScaleFactors
        {
            public float Cockpit;
            public float Wing;
            public float Weapon;
            public float Engine;
            public float Thruster;
            public float Tail;
            public float Part;

            /// <summary>True when any group is meaningfully above 1.</summary>
            public bool HasAnyGrow =>
                Cockpit > 1f + GrowEpsilon
                || Wing > 1f + GrowEpsilon
                || Weapon > 1f + GrowEpsilon
                || Engine > 1f + GrowEpsilon
                || Thruster > 1f + GrowEpsilon
                || Tail > 1f + GrowEpsilon
                || Part > 1f + GrowEpsilon;
        }

        /// <summary>No store extras — every group stays at authored / attribute size.</summary>
        public static StoreVisualScaleFactors Identity => new StoreVisualScaleFactors
        {
            Cockpit = 1f,
            Wing = 1f,
            Weapon = 1f,
            Engine = 1f,
            Thruster = 1f,
            Tail = 1f,
            Part = 1f,
        };

        /// <summary>
        /// Turns a default (all-zero) struct into identity, and clamps each group to
        /// <c>[1, MaxGroupScale]</c> so Apply cannot zero a mesh.
        /// </summary>
        public static StoreVisualScaleFactors Resolve(StoreVisualScaleFactors factors)
        {
            // --- Unset struct (C# default) → identity ---
            bool unset = factors.Cockpit <= 0f
                && factors.Wing <= 0f
                && factors.Weapon <= 0f
                && factors.Engine <= 0f
                && factors.Thruster <= 0f
                && factors.Tail <= 0f
                && factors.Part <= 0f;
            if (unset)
                return Identity;

            factors.Cockpit = ClampGroup(factors.Cockpit);
            factors.Wing = ClampGroup(factors.Wing);
            factors.Weapon = ClampGroup(factors.Weapon);
            factors.Engine = ClampGroup(factors.Engine);
            factors.Thruster = ClampGroup(factors.Thruster);
            factors.Tail = ClampGroup(factors.Tail);
            factors.Part = ClampGroup(factors.Part);
            return factors;
        }

        /// <summary>
        /// Cheap dirty key for part <b>size</b>: the equipped parts plus everything else
        /// <see cref="ComputeForShip"/> reads (ship level and the match's fleet rolls).
        /// Used by hull sync and the hybrid applier so idle frames skip work.
        /// </summary>
        /// <param name="em">World that owns the ship ghost.</param>
        /// <param name="shipEntity">Ship with an optional <see cref="EquippedEquipmentElement"/> buffer.</param>
        /// <returns>0 when there is no buffer or no ship-component rows.</returns>
        public static int ComputeEquipmentScaleKey(EntityManager em, Entity shipEntity)
        {
            int key = ComputeEquipmentMeshKey(em, shipEntity);
            if (key == 0)
                return 0;

            unchecked
            {
                // A purchase keeps its value, but the hull part it is measured against
                // grows with the ship, so the added fraction still changes per level.
                if (em.HasComponent<ShipState>(shipEntity))
                    key = key * 31 + em.GetComponentData<ShipState>(shipEntity).ShipLevel;
                // [NETCODE] The seed can reach a client after its first apply.
                key = key * 31 + (int)ShipFamilyMatchBonuses.ActiveMatchSeed;
                return key;
            }
        }

        /// <summary>
        /// Dirty key for which <b>meshes</b> the equipped parts put on the hull.
        /// Leaves out ship level, so a level-up does not rebuild meshes that stay the same.
        /// </summary>
        /// <returns>0 when there is no buffer or no ship-component rows.</returns>
        public static int ComputeEquipmentMeshKey(EntityManager em, Entity shipEntity)
        {
            if (shipEntity == Entity.Null || !em.Exists(shipEntity))
                return 0;
            if (!em.HasBuffer<EquippedEquipmentElement>(shipEntity))
                return 0;

            return HashShipComponents(em.GetBuffer<EquippedEquipmentElement>(shipEntity));
        }

        /// <summary>
        /// Hashes ship-component rows so a purchase or discard changes the key.
        /// Support items (drones / rockets / mines) are ignored.
        /// </summary>
        static int HashShipComponents(DynamicBuffer<EquippedEquipmentElement> buffer)
        {
            // --- Hash equipped catalog ids ---
            unchecked
            {
                int hash = 17;
                int counted = 0;
                for (int i = 0; i < buffer.Length; i++)
                {
                    EquippedEquipmentElement e = buffer[i];
                    if ((StoreItemType)e.ItemType != StoreItemType.ShipComponent)
                        continue;

                    string id = e.ComponentId.ToString();
                    if (string.IsNullOrWhiteSpace(id))
                        continue;

                    hash = hash * 31 + id.GetHashCode();
                    hash = hash * 31 + e.ItemLevel;
                    // The moon it was bought at sets this part's fleet roll.
                    hash = hash * 31 + e.SourceFamilyConfigIndex;
                    counted++;
                }

                return counted == 0 ? 0 : hash;
            }
        }

        /// <summary>
        /// Per-part growth from the GEAR this ship has equipped. Walks the chassis prefab,
        /// so callers keep the result until <see cref="ComputeEquipmentScaleKey"/> changes.
        /// </summary>
        /// <param name="em">Server or client world. The equipment buffer is ghosted to both.</param>
        /// <param name="shipEntity">Ship ghost.</param>
        /// <returns><see cref="Identity"/> with no gear, on a Titan, or when the chassis is unknown.</returns>
        public static StoreVisualScaleFactors ComputeForShip(EntityManager em, Entity shipEntity)
        {
            if (ComputeEquipmentMeshKey(em, shipEntity) == 0 || !em.HasComponent<ShipState>(shipEntity))
                return Identity;

            // [TITAN-ORBIT] Titan parts are one-off catalog modules, not family part groups.
            if (em.HasComponent<MegaShipState>(shipEntity)
                && em.GetComponentData<MegaShipState>(shipEntity).IsMega)
                return Identity;

            ShipState ship = em.GetComponentData<ShipState>(shipEntity);
            if (!ShipStatApplyLogic.TryResolveChassisId(
                    em, shipEntity, ship.Team, ship.ShipLevel, ship.BranchIndex, out string chassisId)
                || !ShipStatApplyLogic.TryGetChassisPartSum(
                    em, shipEntity, chassisId, out ShipFamilyStatsCalculator.SumResult parts))
                return Identity;

            ShipStatApplyLogic.TryResolveFamilyForChassisId(chassisId, out ShipFamilyDefinition family);
            return ComputeFromParts(parts, ship.ShipLevel, family);
        }

        /// <summary>
        /// Growth from an already collected part list (hull rows, then store rows).
        /// The hull-mass apply calls this directly so it does not walk the prefab twice.
        /// </summary>
        /// <param name="parts">Result of <see cref="ShipStatApplyLogic.TryGetChassisPartSum"/>.</param>
        /// <param name="shipLevel">Live ship level.</param>
        /// <param name="hullFamily">Hull family, for the hull parts' own fleet roll.</param>
        public static StoreVisualScaleFactors ComputeFromParts(
            in ShipFamilyStatsCalculator.SumResult parts,
            int shipLevel,
            ShipFamilyDefinition hullFamily)
        {
            if (parts.MatchedComponentIds == null
                || parts.PerComponentStats == null
                || parts.StoreExtraStartIndex >= parts.MatchedComponentIds.Count)
                return Identity;

            return ComputeFromParts(
                parts.MatchedComponentIds,
                parts.PerComponentStats,
                parts.StoreExtraStartIndex,
                ShipStatApplyLogic.ResolvePartFleets(
                    parts.PerComponentStats.Count, hullFamily, parts.ComponentFleetFamilyIndex),
                shipLevel);
        }

        /// <summary>
        /// Core rule: each part group grows by the average percentage its extras add on top
        /// of the part on show. No ECS or asset access, so it can be tested on its own.
        /// </summary>
        public static StoreVisualScaleFactors ComputeFromParts(
            IReadOnlyList<string> componentIds,
            IReadOnlyList<ShipComponentAbilityStats> perComponentStats,
            int storeExtraStartIndex,
            IReadOnlyList<ShipFamilySpecialBonuses> perComponentFleet,
            int shipLevel)
        {
            StoreVisualScaleFactors factors = Identity;
            if (componentIds == null || storeExtraStartIndex >= componentIds.Count)
                return factors;

            var groups = new PartGroup[componentIds.Count];
            for (int i = 0; i < groups.Length; i++)
                groups[i] = ResolvePartGroup(componentIds[i]);

            bool[] swappedIn = FindSwappedInRows(
                componentIds, perComponentStats, storeExtraStartIndex, perComponentFleet);

            for (int i = storeExtraStartIndex; i < groups.Length; i++)
            {
                PartGroup group = groups[i];
                if (group == PartGroup.None || Array.IndexOf(groups, group, storeExtraStartIndex) != i)
                    continue; // Nothing to grow, or an earlier purchase already measured this group.

                float added = ShipComponentExtraLevelMath.AverageAddedFraction(
                    componentIds,
                    perComponentStats,
                    shipLevel,
                    storeExtraStartIndex,
                    perComponentFleet,
                    index => groups[index] == group,
                    index => swappedIn[index]);
                SetGroup(ref factors, group, 1f + added);
            }

            return Resolve(factors);
        }

        /// <summary>
        /// Marks each purchase whose own mesh replaced the hull part. Buying a part the hull
        /// already has swaps nothing (<see cref="ShipComponentVisualSwapLogic"/> keeps the hull
        /// mesh), so that one still shows as growth.
        /// </summary>
        static bool[] FindSwappedInRows(
            IReadOnlyList<string> componentIds,
            IReadOnlyList<ShipComponentAbilityStats> perComponentStats,
            int storeExtraStartIndex,
            IReadOnlyList<ShipFamilySpecialBonuses> perComponentFleet)
        {
            var swappedIn = new bool[componentIds.Count];
            var primaries = new List<int>(4);
            ShipComponentStackAggregation.CollectStoreRowsThatOwnPoolBase(
                componentIds, perComponentStats, storeExtraStartIndex, primaries, perComponentFleet);
            foreach (int row in primaries)
            {
                bool alreadyOnHull = false;
                for (int i = 0; i < storeExtraStartIndex && !alreadyOnHull; i++)
                    alreadyOnHull = ShipComponentStackAggregation.IsSameCatalogPart(componentIds[i], componentIds[row]);
                swappedIn[row] = !alreadyOnHull;
            }

            return swappedIn;
        }

        /// <summary>Mesh groups that grow together. Fins share the tail group.</summary>
        enum PartGroup
        {
            None,
            Cockpit,
            Wing,
            Weapon,
            Engine,
            Thruster,
            Tail,
            Part,
        }

        static PartGroup ResolvePartGroup(string componentId)
        {
            if (string.IsNullOrWhiteSpace(componentId)
                || ShipFamilyPartCalcProfileSet.IsCosmeticPartName(componentId))
                return PartGroup.None;

            string type = ShipFamilyPartTypes.Normalize(
                ShipComponentAbilityStats.ResolvePartTypeForSuggestedStats(componentId), componentId);
            if (!ShipFamilyPartTypes.IsContributingProfile(type))
                return PartGroup.None;
            if (ShipFamilyPartTypes.IsWeapon(type))
                return PartGroup.Weapon;
            if (ShipFamilyPartTypes.IsEngineProfile(type))
                return PartGroup.Engine;
            if (ShipFamilyPartTypes.IsThrusterProfile(type))
                return PartGroup.Thruster;
            if (ShipFamilyPartTypes.IsTurn(type))
                return PartGroup.Tail;
            if (string.Equals(type, ShipFamilyPartTypes.Cockpit, StringComparison.OrdinalIgnoreCase))
                return PartGroup.Cockpit;
            if (string.Equals(type, ShipFamilyPartTypes.Wing, StringComparison.OrdinalIgnoreCase))
                return PartGroup.Wing;
            return PartGroup.Part;
        }

        static void SetGroup(ref StoreVisualScaleFactors factors, PartGroup group, float scale)
        {
            switch (group)
            {
                case PartGroup.Cockpit: factors.Cockpit = scale; break;
                case PartGroup.Wing: factors.Wing = scale; break;
                case PartGroup.Weapon: factors.Weapon = scale; break;
                case PartGroup.Engine: factors.Engine = scale; break;
                case PartGroup.Thruster: factors.Thruster = scale; break;
                case PartGroup.Tail: factors.Tail = scale; break;
                case PartGroup.Part: factors.Part = scale; break;
            }
        }

        /// <summary>
        /// Copies ship-component catalog ids from the equipment buffer into
        /// <paramref name="extraIds"/> (list created when null).
        /// Family slots are discarded — callers that apply fleet bonuses use
        /// <see cref="CollectExtraComponents"/>.
        /// </summary>
        public static void CollectExtraComponentIds(
            EntityManager em,
            Entity shipEntity,
            out List<string> extraIds)
        {
            CollectExtraComponents(em, shipEntity, out extraIds, out _, out _);
        }

        /// <summary>
        /// Equipped moon-store ship components, in buffer order, plus the family
        /// slot stamped at purchase. Ids that have no catalog row are skipped so
        /// the two lists stay aligned with
        /// <see cref="ShipFamilyStatsCalculator.AppendExtraComponentsAndAggregate"/>.
        /// <paramref name="familyConfigIndices"/> is −1 never — 0 means home (1×).
        /// <paramref name="purchaseLevels"/> is the level each part was bought at. Its stats
        /// stay at that level, so pass it on instead of the live ship level.
        /// </summary>
        public static void CollectExtraComponents(
            EntityManager em,
            Entity shipEntity,
            out List<string> extraIds,
            out List<int> familyConfigIndices,
            out List<int> purchaseLevels)
        {
            extraIds = new List<string>(4);
            familyConfigIndices = new List<int>(4);
            purchaseLevels = new List<int>(4);
            if (shipEntity == Entity.Null || !em.Exists(shipEntity))
                return;
            if (!em.HasBuffer<EquippedEquipmentElement>(shipEntity))
                return;

            var buffer = em.GetBuffer<EquippedEquipmentElement>(shipEntity);
            for (int i = 0; i < buffer.Length; i++)
            {
                EquippedEquipmentElement e = buffer[i];
                if ((StoreItemType)e.ItemType != StoreItemType.ShipComponent)
                    continue;
                string id = e.ComponentId.ToString();
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                // Same gate as the stat append, so a missing catalog row cannot
                // shift the fleet index onto the next part.
                if (!ShipFamilyStatsCalculator.TryResolveComponentStats(null, id, out _))
                    continue;
                extraIds.Add(id);
                familyConfigIndices.Add(e.SourceFamilyConfigIndex);
                purchaseLevels.Add(Mathf.Max(1, e.ItemLevel));
            }
        }

        /// <summary>
        /// Prefers the family whose <c>familyId</c> prefixes the component id so
        /// <c>CosmicShark_Cockpit_1</c> does not resolve to AstroEagle via suffix fallback.
        /// </summary>
        public static bool TryFindSourceComponent(string componentId, out ShipFamilyComponentEntry entry)
        {
            entry = null;
            if (string.IsNullOrWhiteSpace(componentId))
                return false;

            var config = PlanetShipFamilyConfig.LoadDefault();
            if (config?.families != null)
            {
                string id = componentId.Trim();
                for (int i = 0; i < config.families.Count; i++)
                {
                    ShipFamilyDefinition family = config.families[i]?.shipFamilyDefinition;
                    if (family == null || string.IsNullOrWhiteSpace(family.familyId))
                        continue;

                    // --- Exact family prefix first (cross-family store buys) ---
                    if (!id.StartsWith(family.familyId.Trim() + "_", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (family.TryGetComponentEntry(id, out entry) && entry != null)
                        return true;
                }
            }

            // Same-family short ids (Cockpit_1) still resolve through the planet-config walk.
            return BulletBankProfileUtility.TryFindComponentInAnyFamily(componentId, out entry)
                && entry != null;
        }

        static float ClampGroup(float value) =>
            Mathf.Clamp(value, 1f, MaxGroupScale);
    }
}
