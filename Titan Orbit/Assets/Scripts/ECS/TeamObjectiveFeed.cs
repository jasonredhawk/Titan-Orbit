using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>Where a team order stands. Sent as one byte in <see cref="TeamObjectiveRpc"/>.</summary>
    public enum TeamObjectiveStatus : byte
    {
        /// <summary>No order, or it was cancelled or replaced.</summary>
        None = 0,

        /// <summary>The team is working on it.</summary>
        Active = 1,

        /// <summary>The team did it.</summary>
        Done = 2,

        /// <summary>Time ran out, or it can no longer be done.</summary>
        Ended = 3,
    }

    /// <summary>
    /// The orders the local player's commanders have running, as the server last described them. Up to
    /// four, each kept under its own number.
    /// <para>
    /// [TITAN-ORBIT] Chat words fade in four seconds. AI ships kept following an order for three
    /// minutes, but a new player had nothing left on screen to follow. This keeps the same orders
    /// readable for people for as long as the AI ships fly them.
    /// </para>
    /// Written by <see cref="TeamObjectiveClientSystem"/>, read by the order list and the minimap.
    /// Client presentation only.
    /// </summary>
    public static class TeamObjectiveFeed
    {
        /// <summary>
        /// An order is dropped when the server has not repeated it for this long. It repeats every five
        /// seconds, so this only happens when the "it is over" message never came.
        /// </summary>
        const float StaleSeconds = 20f;

        static readonly TeamObjectiveRpc[] s_orders = new TeamObjectiveRpc[TeamObjectiveRules.MaxOrders];
        static readonly float[] s_receivedAt = new float[TeamObjectiveRules.MaxOrders];
        static readonly int[] s_versions = new int[TeamObjectiveRules.MaxOrders];

        /// <summary>Last message about the order with this number minus one. Status None means there is none.</summary>
        public static TeamObjectiveRpc Get(int slot) => s_orders[slot];

        /// <summary>Unscaled time that message arrived. The countdown runs from here.</summary>
        public static float ReceivedAt(int slot) => s_receivedAt[slot];

        /// <summary>Goes up by one per message for that order, so a reader can tell something is new.</summary>
        public static int Version(int slot) => s_versions[slot];

        /// <summary>True while the team is working on the order in this slot.</summary>
        public static bool IsActive(int slot) =>
            s_orders[slot].Status == (byte)TeamObjectiveStatus.Active
            && Time.unscaledTime - s_receivedAt[slot] < StaleSeconds;

        /// <summary>Lowest number of a live order about this planet, or 0 when there is none.</summary>
        public static int NumberFor(int planetId)
        {
            if (planetId == 0)
                return 0;
            for (int slot = 0; slot < s_orders.Length; slot++)
            {
                if (s_orders[slot].PlanetId == planetId && IsActive(slot))
                    return slot + 1;
            }

            return 0;
        }

        /// <summary>Id of a live order that one player gave for one planet and task, or 0.</summary>
        public static int FindOrder(int planetId, BotTaskKind task, int commanderNetworkId)
        {
            for (int slot = 0; slot < s_orders.Length; slot++)
            {
                if (IsActive(slot) && s_orders[slot].PlanetId == planetId && s_orders[slot].Task == (byte)task
                    && s_orders[slot].CommanderNetworkId == commanderNetworkId)
                    return s_orders[slot].OrderId;
            }

            return 0;
        }

        /// <summary>Stores the newest message about one order.</summary>
        public static void Receive(in TeamObjectiveRpc rpc)
        {
            int slot = rpc.Number - 1;
            if (slot < 0 || slot >= s_orders.Length)
                return;
            s_orders[slot] = rpc;
            s_receivedAt[slot] = Time.unscaledTime;
            s_versions[slot]++;
        }

        /// <summary>Forgets every order. Called when a match starts or the player leaves one.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        public static void Clear()
        {
            for (int slot = 0; slot < s_orders.Length; slot++)
            {
                s_orders[slot] = default;
                s_receivedAt[slot] = 0f;
                s_versions[slot]++;
            }
        }
    }
}
