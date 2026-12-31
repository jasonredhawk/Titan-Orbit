using UnityEngine;

namespace TitanOrbit.ECS
{
    /// <summary>Where a team goal stands. Sent as one byte in <see cref="TeamObjectiveRpc"/>.</summary>
    public enum TeamObjectiveStatus : byte
    {
        /// <summary>No goal.</summary>
        None = 0,

        /// <summary>The team is working on it.</summary>
        Active = 1,

        /// <summary>The team did it.</summary>
        Done = 2,

        /// <summary>Time ran out, or it can no longer be done.</summary>
        Ended = 3,
    }

    /// <summary>
    /// The one goal a commander set for the local player's team, as the server last described it.
    /// <para>
    /// [TITAN-ORBIT] Chat words fade in four seconds. AI ships kept following the order for three
    /// minutes, but a new player had nothing left on screen to follow. This keeps the same order
    /// readable for people for as long as the AI ships fly it.
    /// </para>
    /// Written by <see cref="TeamObjectiveClientSystem"/>, read by the goal card and the minimap.
    /// Client presentation only.
    /// </summary>
    public static class TeamObjectiveFeed
    {
        /// <summary>Last message about the goal. <c>Status</c> None means there is no goal.</summary>
        public static TeamObjectiveRpc Current { get; private set; }

        /// <summary>Unscaled time <see cref="Current"/> arrived. The countdown runs from here.</summary>
        public static float ReceivedAt { get; private set; }

        /// <summary>Goes up by one per message, so a reader can tell that something is new.</summary>
        public static int Version { get; private set; }

        /// <summary>Planet the team is working on right now, or 0.</summary>
        public static int ActivePlanetId =>
            Current.Status == (byte)TeamObjectiveStatus.Active ? Current.PlanetId : 0;

        /// <summary>Seconds left on the goal, counted down locally between messages.</summary>
        public static float SecondsLeft =>
            Mathf.Max(0f, Current.SecondsLeft - (Time.unscaledTime - ReceivedAt));

        /// <summary>Stores the newest message.</summary>
        public static void Receive(in TeamObjectiveRpc rpc)
        {
            Current = rpc;
            ReceivedAt = Time.unscaledTime;
            Version++;
        }

        /// <summary>Forgets the goal. Called when a match starts or the player leaves one.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        public static void Clear()
        {
            Current = default;
            ReceivedAt = 0f;
            Version++;
        }
    }
}
