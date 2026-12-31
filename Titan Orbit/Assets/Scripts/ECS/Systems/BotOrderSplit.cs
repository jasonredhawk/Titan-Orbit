using TitanOrbit.Core;
using TitanOrbit.Generation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Shares a team's AI ships out between its live orders, and answers "which order does this
    /// ship follow?".
    /// <para>
    /// [TITAN-ORBIT] Several commanders can give orders at once. Four AI ships and two orders means
    /// two ships each. Ships keep the order they have, and only as many move as it takes to make the
    /// numbers even again, so nobody flips back and forth.
    /// </para>
    /// <para>
    /// Server only and plain math: no entities are created here. <see cref="TeamObjectiveSystem"/>
    /// calls <see cref="Balance"/> twice a second. <see cref="BotShipBrainSystem"/> calls
    /// <see cref="OrderFor"/> when a ship decides what to do.
    /// </para>
    /// </summary>
    public static class BotOrderSplit
    {
        /// <summary>
        /// Added to or taken from a distance to say "never" or "first". Bigger than any map, so it
        /// always outweighs real distance.
        /// </summary>
        const float Strongly = 100000f;

        /// <summary>One team order, as the split sees it.</summary>
        public struct Job
        {
            /// <summary><see cref="BotTeamOrder.Id"/>.</summary>
            public int Id;

            /// <summary>Where the work is. Nearby ships are picked first.</summary>
            public float3 Target;

            /// <summary>False for work without a place, such as "mine gems". Then distance is ignored.</summary>
            public bool HasTarget;

            /// <summary>
            /// True for "bring troops". Empty ships have to load first, so ships with troops aboard are
            /// picked before them.
            /// </summary>
            public bool NeedsTroops;

            /// <summary>Ships on this order. Filled in by <see cref="Balance"/>.</summary>
            public int Ships;

            /// <summary>Fair share for this order. Filled in by <see cref="Balance"/>.</summary>
            public int Share;
        }

        /// <summary>One AI ship that is free to take a team order.</summary>
        public struct Pilot
        {
            public Entity Ship;
            public float3 Position;

            /// <summary>Order this ship is on. Read as the old one, written as the new one.</summary>
            public int OrderId;

            /// <summary>The ship already finished that order, so moving it costs nothing.</summary>
            public bool Finished;

            /// <summary>The ship is hauling troops for that order, so moving it wastes a trip.</summary>
            public bool Hauling;

            /// <summary>The ship has troops aboard, so it is best kept for a "bring troops" order.</summary>
            public bool HasTroops;
        }

        /// <summary>
        /// Gives every pilot an order, with the orders as evenly staffed as possible. When the
        /// numbers do not divide, the spare ship stays where it already is.
        /// </summary>
        /// <param name="jobs">The team's live orders, oldest first. Ships and Share are written.</param>
        /// <param name="pilots">Free AI ships of that team. OrderId is written.</param>
        /// <param name="mapWidth">Map width, for distances across the edge.</param>
        /// <param name="mapHeight">Map height, for distances across the edge.</param>
        public static void Balance(NativeArray<Job> jobs, NativeArray<Pilot> pilots, float mapWidth, float mapHeight)
        {
            // --- Who is on what now ---
            // A ship whose order has ended is free. Everyone else keeps their order for the moment.
            for (int j = 0; j < jobs.Length; j++)
            {
                Job job = jobs[j];
                job.Ships = 0;
                job.Share = pilots.Length / jobs.Length;
                jobs[j] = job;
            }

            for (int p = 0; p < pilots.Length; p++)
            {
                Pilot pilot = pilots[p];
                int j = IndexOf(jobs, pilot.OrderId);
                if (j < 0)
                {
                    pilot.OrderId = 0;
                    pilots[p] = pilot;
                    continue;
                }

                Job job = jobs[j];
                job.Ships++;
                jobs[j] = job;
            }

            if (jobs.Length == 0)
                return;

            // --- Spare ships ---
            // Five ships, two orders: one order gets three. It is the one that has the most already,
            // so the spare ship does not move. On a tie it is the oldest order.
            int spare = pilots.Length % jobs.Length;
            int evenShare = pilots.Length / jobs.Length;
            for (; spare > 0; spare--)
            {
                int most = -1;
                for (int j = 0; j < jobs.Length; j++)
                {
                    if (jobs[j].Share == evenShare && (most < 0 || jobs[j].Ships > jobs[most].Ships))
                        most = j;
                }

                Job job = jobs[most];
                job.Share++;
                jobs[most] = job;
            }

            // --- Fill the short ones ---
            // Free ships and ships from orders with too many. The shares add up to the number of
            // ships, so when every order is full, every ship has one.
            for (int j = 0; j < jobs.Length; j++)
            {
                while (jobs[j].Ships < jobs[j].Share)
                {
                    int best = BestPilotFor(jobs, j, pilots, mapWidth, mapHeight);
                    if (best < 0)
                        break;

                    Pilot pilot = pilots[best];
                    int from = IndexOf(jobs, pilot.OrderId);
                    if (from >= 0)
                    {
                        Job old = jobs[from];
                        old.Ships--;
                        jobs[from] = old;
                    }

                    pilot.OrderId = jobs[j].Id;
                    pilot.Finished = false;
                    pilot.Hauling = false;
                    pilots[best] = pilot;
                    Job job = jobs[j];
                    job.Ships++;
                    jobs[j] = job;
                }
            }
        }

        /// <summary>
        /// The pilot who should move to an order: the nearest one, but anyone who has finished their
        /// old order goes first, and anyone hauling troops goes last. A "bring troops" order takes
        /// ships with troops aboard before all others, and other orders leave those ships for it.
        /// </summary>
        static int BestPilotFor(
            NativeArray<Job> jobs, int target, NativeArray<Pilot> pilots, float mapWidth, float mapHeight)
        {
            int best = -1;
            float bestCost = float.MaxValue;
            for (int p = 0; p < pilots.Length; p++)
            {
                Pilot pilot = pilots[p];
                int from = IndexOf(jobs, pilot.OrderId);
                if (from == target || (from >= 0 && jobs[from].Ships <= jobs[from].Share))
                    continue;

                float cost = jobs[target].HasTarget
                    ? ToroidalMapEcs.ToroidalDistance(pilot.Position, jobs[target].Target, mapWidth, mapHeight)
                    : 0f;
                if (pilot.Finished)
                    cost -= Strongly;
                if (pilot.Hauling)
                    cost += Strongly;
                // A loaded ship can deliver at once, so for a troop order it beats even a free one.
                if (pilot.HasTroops)
                    cost += jobs[target].NeedsTroops ? -2f * Strongly : 0.5f * Strongly;
                if (cost >= bestCost)
                    continue;
                bestCost = cost;
                best = p;
            }

            return best;
        }

        static int IndexOf(NativeArray<Job> jobs, int orderId)
        {
            if (orderId == 0)
                return -1;
            for (int j = 0; j < jobs.Length; j++)
            {
                if (jobs[j].Id == orderId)
                    return j;
            }

            return -1;
        }

        /// <summary>
        /// The order one ship should follow now. An errand the ship was circled for comes first, and
        /// only the newest one counts. After that comes the team order it was given.
        /// </summary>
        /// <param name="orders">Every live order, from <see cref="BotShipOrderLogic.CopyOrders"/>.</param>
        /// <param name="team">The ship's team.</param>
        /// <param name="networkId">The ship's owner id.</param>
        /// <param name="brain">The ship's memory: which order it has, and what it finished.</param>
        /// <param name="now">Server time in seconds.</param>
        /// <returns>The order, or an empty one (Task None) when the ship is on its own.</returns>
        public static BotTeamOrder OrderFor(
            NativeArray<BotTeamOrder> orders, TeamId team, int networkId, in BotShipBrain brain, float now)
        {
            BotTeamOrder errand = NewestErrand(orders, team, networkId, now);
            if (errand.Id != 0 && !IsFinished(errand, brain))
                return errand;

            for (int i = 0; i < orders.Length; i++)
            {
                BotTeamOrder order = orders[i];
                if (order.LimitAudience == 0 && order.Id == brain.AssignedOrderId && order.Id != 0
                    && order.Team == team && order.IsActive(now))
                    return order;
            }

            return default;
        }

        /// <summary>True while the ship is busy with an errand, so the split must leave it alone.</summary>
        public static bool IsOnErrand(
            NativeArray<BotTeamOrder> orders, TeamId team, int networkId, in BotShipBrain brain, float now)
        {
            BotTeamOrder errand = NewestErrand(orders, team, networkId, now);
            return errand.Id != 0 && !IsFinished(errand, brain);
        }

        /// <summary>The latest live order that names this ship, or an empty one.</summary>
        static BotTeamOrder NewestErrand(NativeArray<BotTeamOrder> orders, TeamId team, int networkId, float now)
        {
            BotTeamOrder newest = default;
            for (int i = 0; i < orders.Length; i++)
            {
                BotTeamOrder order = orders[i];
                if (order.LimitAudience != 0 && order.Id > newest.Id && order.Team == team
                    && order.IsActive(now) && order.Includes(networkId))
                    newest = order;
            }

            return newest;
        }

        /// <summary>
        /// Takes a ship off an order its commander called off, and lets it think again at once.
        /// <para>
        /// A ship hauling troops would otherwise finish the trip on its own, because its own program
        /// also captures planets. After a cancel it drops that target and rests from captures, as it
        /// does after a failed one.
        /// </para>
        /// </summary>
        /// <param name="task">What the cancelled order asked for.</param>
        /// <param name="planetId">Planet it was about, or 0.</param>
        /// <param name="brain">Memory of one ship that was on that order.</param>
        /// <param name="now">Server time in seconds.</param>
        public static void StandDown(BotTaskKind task, int planetId, ref BotShipBrain brain, float now)
        {
            brain.AssignedOrderId = 0;
            brain.NextDecisionTime = 0f;
            if (task != BotTaskKind.Transport || (planetId != 0 && brain.CapturePlanetId != planetId))
                return;
            BotShipBrainSystem.ClearCapture(ref brain);
            brain.CaptureRestUntil = now + BotShipBrainSystem.CaptureRestSeconds;
        }

        /// <summary>
        /// True when this ship already did its part of the order, such as a full hold on "mine gems".
        /// It then follows its own program until the order is given again.
        /// </summary>
        public static bool IsFinished(in BotTeamOrder order, in BotShipBrain brain)
        {
            if (order.Id == 0)
                return false;
            return order.LimitAudience != 0
                ? brain.FinishedErrandId == order.Id
                : brain.FinishedOrderId == order.Id && brain.FinishedOrderExpireTime == order.ExpireTime;
        }

        /// <summary>Remembers that this ship did its part. See <see cref="IsFinished"/>.</summary>
        public static void MarkFinished(in BotTeamOrder order, ref BotShipBrain brain)
        {
            if (order.LimitAudience != 0)
            {
                brain.FinishedErrandId = order.Id;
                return;
            }

            brain.FinishedOrderId = order.Id;
            brain.FinishedOrderExpireTime = order.ExpireTime;
        }
    }
}
