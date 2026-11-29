using TitanOrbit.Data;
using Unity.Entities;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// How many shared loadout slots a hull is actually using.
    /// Cards and store gear share one pool (<see cref="ShipLoadoutCapacity"/>).
    /// A destroyed drone left at 0 HP does not count — the swarm already hides it,
    /// and the store must be able to sell into that hole.
    /// The server publish system copies this number onto the ghost. The owning
    /// client's predicted equipment buffer sometimes keeps the old rows after a
    /// death clear shrinks the server buffer to length 0; the orbit menu trusts
    /// the ghosted number instead of those leftover rows.
    /// </summary>
    public static class ShipLoadoutOccupancy
    {
        /// <summary>
        /// Cards with a real id, plus every equipment row that is not a dead drone.
        /// Safe to call from the store and from the end-of-tick publisher.
        /// </summary>
        /// <param name="em">World that owns this hull (server when validating a buy).</param>
        /// <param name="ship">Ship ghost whose equipment and card buffers we count.</param>
        /// <returns>Slots currently filled. 0 means the next gear or drone fits.</returns>
        public static int Count(EntityManager em, Entity ship)
        {
            int used = 0;

            // --- Upgrade cards (same pool as drones and parts) ---
            if (em.HasBuffer<EquippedCardElement>(ship))
            {
                var cards = em.GetBuffer<EquippedCardElement>(ship);
                for (int i = 0; i < cards.Length; i++)
                {
                    // A cleared id is an empty hole, not a held card.
                    if (!cards[i].CardId.IsEmpty)
                        used++;
                }
            }

            // --- Drones, rockets, mines, ship parts ---
            if (em.HasBuffer<EquippedEquipmentElement>(ship))
            {
                var gear = em.GetBuffer<EquippedEquipmentElement>(ship);
                for (int i = 0; i < gear.Length; i++)
                {
                    var row = gear[i];
                    // [TITAN-ORBIT] 0 HP fighters stay in the buffer until something
                    // RemoveAt's them. The mesh is already gone. Counting them here
                    // is what made a visibly empty slot refuse the next purchase.
                    if (StoreItemData.IsDrone((StoreItemType)row.ItemType) && row.RemainingCharges <= 0)
                        continue;
                    used++;
                }
            }

            return used;
        }
    }

    /// <summary>
    /// Server: after purchases, discards, drone deaths, and the death-forfeit clear
    /// have run this tick, write how many slots are filled onto
    /// <see cref="ShipLoadoutState"/>.
    /// Runs last in the simulation group so the snapshot matches the buffers.
    /// Skips the write when the number did not change — a dirty ghost field
    /// every tick would resend the loadout for no reason.
    /// A hull only has a handful of rows, and there are not many ships, so the
    /// walk is cheap even on ticks where nothing was equipped.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderLast = true)]
    public partial struct ShipLoadoutOccupancyPublishSystem : ISystem
    {
        /// <summary>Publish the filled-slot count for every ship that has a loadout.</summary>
        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            foreach (var (loadout, entity) in SystemAPI.Query<RefRW<ShipLoadoutState>>()
                         .WithAll<ShipTag>()
                         .WithEntityAccess())
            {
                int used = ShipLoadoutOccupancy.Count(em, entity);
                if (loadout.ValueRO.OccupancyValid != 0 && loadout.ValueRO.OccupiedSlotCount == used)
                    continue;

                loadout.ValueRW.OccupiedSlotCount = used;
                loadout.ValueRW.OccupancyValid = 1;
            }
        }
    }

    /// <summary>
    /// Owning client: when the server says the loadout is empty, drop leftover
    /// equipment and card rows on the predicted hull.
    /// [NETCODE] Owner-predicted ghosts restore dynamic buffers from the client's
    /// own history. A death forfeit clears those buffers on the server, but the
    /// owner's copy can keep the old drones and parts. The buy button then stays
    /// off because it still sees a full ship. The ghosted
    /// <see cref="ShipLoadoutState.OccupiedSlotCount"/> is a normal component field
    /// and does arrive. This system makes the buffers match it.
    /// Runs inside prediction so a rollback that puts the old rows back is
    /// cleared again on the resim, instead of only once.
    /// </summary>
    [WorldSystemFilter(WorldSystemFilterFlags.ClientSimulation)]
    [UpdateInGroup(typeof(PredictedSimulationSystemGroup))]
    public partial struct ShipLoadoutOccupancyClientReconcileSystem : ISystem
    {
        /// <summary>
        /// Clear the local owner's equipment and cards when the server count is 0.
        /// Other people's ships are left alone — only the owner predicts this ghost.
        /// </summary>
        public void OnUpdate(ref SystemState state)
        {
            var em = state.EntityManager;
            foreach (var (loadout, entity) in SystemAPI.Query<RefRO<ShipLoadoutState>>()
                         .WithAll<ShipTag, GhostOwnerIsLocal>()
                         .WithEntityAccess())
            {
                // Baked 0 is "not published yet", not "the server stripped us".
                if (loadout.ValueRO.OccupancyValid == 0)
                    continue;
                if (loadout.ValueRO.OccupiedSlotCount > 0)
                    continue;

                // Server holds nothing. Any local row is a leftover from before the clear.
                if (em.HasBuffer<EquippedEquipmentElement>(entity) &&
                    em.GetBuffer<EquippedEquipmentElement>(entity).Length > 0)
                    em.GetBuffer<EquippedEquipmentElement>(entity).Clear();

                if (em.HasBuffer<EquippedCardElement>(entity) &&
                    em.GetBuffer<EquippedCardElement>(entity).Length > 0)
                    em.GetBuffer<EquippedCardElement>(entity).Clear();
            }
        }
    }
}
