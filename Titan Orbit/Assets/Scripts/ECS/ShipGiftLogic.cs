using TitanOrbit.Core;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// How many gems in this ship's hold came from one teammate.
    /// <para>
    /// [ECS/DOTS] A dynamic buffer is a small list that lives on an entity. Each row is one
    /// giver. Server only: clients see the result through <see cref="ShipMatchStats.GemsShared"/>
    /// and <see cref="ShipMatchStats.Score"/>.
    /// </para>
    /// </summary>
    [InternalBufferCapacity(4)]
    public struct ShipGiftCredit : IBufferElementData
    {
        /// <summary>[NETCODE] NetworkId of the teammate who dropped these gems on purpose.</summary>
        public int GiverNetworkId;

        /// <summary>Gems from that teammate still sitting in this hold.</summary>
        public float Gems;
    }

    /// <summary>
    /// Pays a player for gems they give away.
    /// <para>
    /// [TITAN-ORBIT] The rule is that a gem scores once. When a teammate banks your gift, the
    /// points go to you instead of them. When they spend it on a turret or an ability, you score
    /// it too. Two players who swap hauls and bank them end up with exactly the points they would
    /// have had anyway, so passing gems back and forth earns nothing.
    /// </para>
    /// <para>
    /// The Quartermaster seat works the same way. It counts gems given minus gifts used, so a swap
    /// leaves both players at 0 and only real giving wins the seat.
    /// </para>
    /// <para>
    /// A gift counts when it is used, not when it is caught. Gems lost to an enemy on the way to
    /// the moon helped nobody, and tossing the same gems to and fro never counts at all.
    /// </para>
    /// Server only. Every method is a no-op when the ship has no <see cref="ShipGiftCredit"/>
    /// buffer yet, and none of them change the entity's structure.
    /// </summary>
    public static class ShipGiftLogic
    {
        /// <summary>Below this many gems a row is treated as empty.</summary>
        const float Epsilon = 0.001f;

        /// <summary>
        /// Call when a ship scoops any gem, before or after the cargo number changes.
        /// Old rows are first cut down to what the hold really had, so gems that were shot
        /// away or tossed back out cannot be paid for later. A teammate's gift is then added.
        /// </summary>
        /// <param name="em">Server EntityManager.</param>
        /// <param name="ship">Ship that scooped the gem.</param>
        /// <param name="shipNetworkId">That ship's owner.</param>
        /// <param name="shipTeam">That ship's team. Gifts only count inside one team.</param>
        /// <param name="gem">The gem. Its gift fields say who dropped it, if anyone did.</param>
        /// <param name="heldBefore">Cargo just before this gem was added.</param>
        /// <param name="take">Gems that actually fit in the hold.</param>
        public static void OnPickup(
            EntityManager em,
            Entity ship,
            int shipNetworkId,
            TeamId shipTeam,
            in GemState gem,
            float heldBefore,
            float take)
        {
            bool isGift = gem.GiftSourceNetworkId > 0
                && gem.GiftSourceNetworkId != shipNetworkId
                && gem.GiftSourceTeam == shipTeam
                && take > Epsilon;

            if (!em.HasBuffer<ShipGiftCredit>(ship))
                return;

            var rows = em.GetBuffer<ShipGiftCredit>(ship);
            Trim(rows, heldBefore);
            if (!isGift)
                return;

            for (int i = 0; i < rows.Length; i++)
            {
                if (rows[i].GiverNetworkId != gem.GiftSourceNetworkId)
                    continue;
                ShipGiftCredit row = rows[i];
                row.Gems += take;
                rows[i] = row;
                return;
            }

            rows.Add(new ShipGiftCredit { GiverNetworkId = gem.GiftSourceNetworkId, Gems = take });
        }

        /// <summary>
        /// Call when a ship puts gems to use: a moon deposit, a turret pad, or an ability.
        /// Gifted gems leave the hold first, and each giver is paid for theirs.
        /// </summary>
        /// <param name="em">Server EntityManager.</param>
        /// <param name="ship">Ship that used the gems.</param>
        /// <param name="heldBefore">Cargo just before the gems were used.</param>
        /// <param name="amount">Gems used.</param>
        /// <returns>
        /// How many of <paramref name="amount"/> were gifts. A moon deposit takes these out of
        /// the depositor's own points, because the givers already scored them.
        /// </returns>
        public static float OnUsed(EntityManager em, Entity ship, float heldBefore, float amount)
        {
            if (amount <= Epsilon || !em.HasBuffer<ShipGiftCredit>(ship))
                return 0f;

            var rows = em.GetBuffer<ShipGiftCredit>(ship);
            if (rows.Length == 0)
                return 0f;

            Trim(rows, heldBefore);
            float left = amount;
            for (int i = 0; i < rows.Length && left > Epsilon;)
            {
                ShipGiftCredit row = rows[i];
                float paid = math.min(row.Gems, left);
                left -= paid;
                row.Gems -= paid;

                // Paying a giver writes to their ship, never to this buffer, so rows stays valid.
                ShipHonorStatsLogic.PayGiver(em, row.GiverNetworkId, paid);

                if (row.Gems <= Epsilon)
                {
                    rows.RemoveAt(i);
                    continue;
                }

                rows[i] = row;
                i++;
            }

            // Whoever uses a gift goes down by as much as the giver went up.
            float gifts = amount - math.max(0f, left);
            ShipHonorStatsLogic.ChargeReceiver(em, ship, gifts);
            return gifts;
        }

        /// <summary>
        /// Cuts the rows down until they add up to no more than the hold. The newest gift is cut
        /// first. Without this, a pilot who lost your gems could mine new ones and pay you for those.
        /// </summary>
        static void Trim(DynamicBuffer<ShipGiftCredit> rows, float held)
        {
            float total = 0f;
            for (int i = 0; i < rows.Length; i++)
                total += rows[i].Gems;

            float over = total - math.max(0f, held);
            for (int i = rows.Length - 1; i >= 0 && over > Epsilon; i--)
            {
                ShipGiftCredit row = rows[i];
                float cut = math.min(row.Gems, over);
                over -= cut;
                row.Gems -= cut;
                if (row.Gems <= Epsilon)
                    rows.RemoveAt(i);
                else
                    rows[i] = row;
            }
        }
    }
}
