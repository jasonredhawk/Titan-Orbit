using TitanOrbit.Data;
using Unity.Entities;
using Unity.Mathematics;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// One saved bottom-bar for one upgrade-tree card. Server only — this buffer
    /// is never baked onto the ship ghost and has no ghost fields, so a swap does
    /// not replicate 21 copies of the ten ability ranks. The live
    /// <see cref="ShipAttributeUpgradeState"/> is the ghost clients already read.
    /// </summary>
    public struct OwnedShipAbilitySlot : IBufferElementData
    {
        /// <summary>Index from <see cref="OwnedShipLadder.SlotIndex"/>. 0 is the level-1 starter.</summary>
        public byte SlotIndex;
        public int FirePower;
        public int BulletSpeed;
        public int MaxHealth;
        public int HealthRegen;
        public int EnergyCapacity;
        public int EnergyRegen;
        public int MovementSpeed;
        public int RotationSpeed;
        public int GemCapacity;
        public int PeopleCapacity;
    }

    /// <summary>
    /// Remembers the ten ability purchases on each ladder card the player has flown.
    /// Leaving a hull writes the live bar into that card. Coming back writes that
    /// card's bar onto the ghosted ability component, capped at the destination
    /// ship level (a level-4 hull holds at most 4 ranks in each ability).
    /// A card with no memory yet copies the hull being left, so the first swap
    /// keeps the upgrades the player already bought. A brand-new purchase still
    /// starts at zero; the card they left keeps the bar they had.
    /// </summary>
    public static class OwnedShipAbilityMemory
    {
        /// <summary>
        /// Saves the live ability bar onto the ladder card the player is leaving.
        /// A Titan's live bar is already zero, so this copies the parked pre-Titan
        /// purchases onto that previous card the first time, and does not overwrite
        /// a card that already has a saved bar.
        /// </summary>
        public static void RememberLeaving(EntityManager em, Entity ship, int fromLevel, int fromBranch)
        {
            if (!em.Exists(ship))
                return;

            int slot = OwnedShipLadder.SlotIndex(fromLevel, fromBranch);
            if (slot >= 0)
            {
                if (!em.HasComponent<ShipAttributeUpgradeState>(ship))
                    return;
                Save(em, ship, slot, em.GetComponentData<ShipAttributeUpgradeState>(ship));
                return;
            }

            // --- Titan: live ranks are zeros. Keep the parked hull's purchases. ---
            if (fromLevel < 7
                || !em.HasComponent<MegaShipState>(ship)
                || !em.HasComponent<PreTitanAttributeSnapshot>(ship))
                return;

            MegaShipState mega = em.GetComponentData<MegaShipState>(ship);
            if (!mega.IsMega)
                return;

            int previousSlot = OwnedShipLadder.SlotIndex(mega.PreviousLevel, mega.PreviousBranch);
            if (previousSlot < 0 || ContainsSlot(em, ship, previousSlot))
                return;

            Save(em, ship, previousSlot, em.GetComponentData<PreTitanAttributeSnapshot>(ship).Attributes);
        }

        /// <summary>
        /// Writes the destination card's ability bar onto the live ghost component.
        /// <paramref name="restoreOwnedBar"/> true loads that card, or copies the
        /// hull being left when the card has never been saved. False zeros the bar
        /// (a gem purchase of a hull they have not owned yet).
        /// </summary>
        /// <param name="seedLevel">Ladder level to copy from when the destination has no memory. Pass the parked hull when leaving a Titan.</param>
        /// <param name="seedBranch">Branch of <paramref name="seedLevel"/>.</param>
        public static void ApplyArriving(
            EntityManager em,
            Entity ship,
            int seedLevel,
            int seedBranch,
            int toLevel,
            int toBranch,
            bool restoreOwnedBar)
        {
            if (!em.Exists(ship))
                return;
            if (toLevel < 1 || toLevel > OwnedShipLadder.MaxRegularLevel)
                return;

            ShipAttributeUpgradeState next = default;
            if (restoreOwnedBar)
            {
                int toSlot = OwnedShipLadder.SlotIndex(toLevel, toBranch);
                if (toSlot >= 0 && TryLoad(em, ship, toSlot, out ShipAttributeUpgradeState saved))
                {
                    next = saved;
                }
                else
                {
                    int seedSlot = OwnedShipLadder.SlotIndex(seedLevel, seedBranch);
                    if (seedSlot >= 0 && seedSlot != toSlot && TryLoad(em, ship, seedSlot, out ShipAttributeUpgradeState seeded))
                        next = seeded;
                    else if (em.HasComponent<ShipAttributeUpgradeState>(ship))
                        next = em.GetComponentData<ShipAttributeUpgradeState>(ship);
                }

                // A level-4 hull cannot keep a level-6 rank. The higher card's own save stays intact.
                ClampToShipLevel(ref next, toLevel);
                if (toSlot >= 0)
                    Save(em, ship, toSlot, next);
            }

            if (em.HasComponent<ShipAttributeUpgradeState>(ship))
                em.SetComponentData(ship, next);
            else
                em.AddComponentData(ship, next);
        }

        /// <summary>Caps each ability at this hull's level. Purchase rules use the same cap.</summary>
        public static void ClampToShipLevel(ref ShipAttributeUpgradeState state, int shipLevel)
        {
            int cap = math.max(0, ShipAttributeUpgradeLogic.GetMaxUpgrades(shipLevel));
            state.FirePower = math.clamp(state.FirePower, 0, cap);
            state.BulletSpeed = math.clamp(state.BulletSpeed, 0, cap);
            state.MaxHealth = math.clamp(state.MaxHealth, 0, cap);
            state.HealthRegen = math.clamp(state.HealthRegen, 0, cap);
            state.EnergyCapacity = math.clamp(state.EnergyCapacity, 0, cap);
            state.EnergyRegen = math.clamp(state.EnergyRegen, 0, cap);
            state.MovementSpeed = math.clamp(state.MovementSpeed, 0, cap);
            state.RotationSpeed = math.clamp(state.RotationSpeed, 0, cap);
            state.GemCapacity = math.clamp(state.GemCapacity, 0, cap);
            state.PeopleCapacity = math.clamp(state.PeopleCapacity, 0, cap);
        }

        static bool ContainsSlot(EntityManager em, Entity ship, int slotIndex)
        {
            if (!em.HasBuffer<OwnedShipAbilitySlot>(ship))
                return false;
            DynamicBuffer<OwnedShipAbilitySlot> buffer = em.GetBuffer<OwnedShipAbilitySlot>(ship);
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i].SlotIndex == slotIndex)
                    return true;
            }

            return false;
        }

        static bool TryLoad(EntityManager em, Entity ship, int slotIndex, out ShipAttributeUpgradeState state)
        {
            state = default;
            if (!em.HasBuffer<OwnedShipAbilitySlot>(ship))
                return false;

            DynamicBuffer<OwnedShipAbilitySlot> buffer = em.GetBuffer<OwnedShipAbilitySlot>(ship);
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i].SlotIndex != slotIndex)
                    continue;
                OwnedShipAbilitySlot row = buffer[i];
                state = new ShipAttributeUpgradeState
                {
                    FirePower = row.FirePower,
                    BulletSpeed = row.BulletSpeed,
                    MaxHealth = row.MaxHealth,
                    HealthRegen = row.HealthRegen,
                    EnergyCapacity = row.EnergyCapacity,
                    EnergyRegen = row.EnergyRegen,
                    MovementSpeed = row.MovementSpeed,
                    RotationSpeed = row.RotationSpeed,
                    GemCapacity = row.GemCapacity,
                    PeopleCapacity = row.PeopleCapacity,
                };
                return true;
            }

            return false;
        }

        static void Save(EntityManager em, Entity ship, int slotIndex, in ShipAttributeUpgradeState state)
        {
            DynamicBuffer<OwnedShipAbilitySlot> buffer = em.HasBuffer<OwnedShipAbilitySlot>(ship)
                ? em.GetBuffer<OwnedShipAbilitySlot>(ship)
                : em.AddBuffer<OwnedShipAbilitySlot>(ship);

            var row = new OwnedShipAbilitySlot
            {
                SlotIndex = (byte)slotIndex,
                FirePower = state.FirePower,
                BulletSpeed = state.BulletSpeed,
                MaxHealth = state.MaxHealth,
                HealthRegen = state.HealthRegen,
                EnergyCapacity = state.EnergyCapacity,
                EnergyRegen = state.EnergyRegen,
                MovementSpeed = state.MovementSpeed,
                RotationSpeed = state.RotationSpeed,
                GemCapacity = state.GemCapacity,
                PeopleCapacity = state.PeopleCapacity,
            };

            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i].SlotIndex != slotIndex)
                    continue;
                buffer[i] = row;
                return;
            }

            buffer.Add(row);
        }
    }
}
