using UnityEngine;

namespace TitanOrbit.Core
{
    /// <summary>
    /// Client-only state of an automatic reconnect: the link to the match dropped and this
    /// client is on its way back without going through the main menu.
    /// <c>TitanOrbitSessionManager</c> drives the joins, <c>NceGameFlowController</c> asks for
    /// the ship once the map is ready, and <c>ClientReconnectHUD</c> shows the notice.
    /// </summary>
    public static class ClientReconnectFlow
    {
        public enum Phase : byte
        {
            /// <summary>Normal play, or the menu.</summary>
            None = 0,

            /// <summary>Joining the same match again.</summary>
            Linking = 1,

            /// <summary>Back in the match, waiting for the server to return the ship.</summary>
            ResumingShip = 2,

            /// <summary>The server said yes. The hull ghost is on its way.</summary>
            ShipGranted = 3,
        }

        /// <summary>What told us the link was gone. Sent to the server log as a byte, so keep the numbers.</summary>
        public enum DropCause : byte
        {
            Unknown = 0,

            /// <summary>No server update for several seconds with the page in front.</summary>
            LinkSilent = 1,

            /// <summary>Relay reported the connection as no longer valid.</summary>
            RelayClosed = 2,

            /// <summary>NetCode removed the connection.</summary>
            ConnectionGone = 3,

            /// <summary>The page had been in the background or the screen was off.</summary>
            BackFromBackground = 4,
        }

        public static Phase Current { get; private set; }
        public static bool IsActive => Current != Phase.None;
        public static bool IsResumingShip => Current == Phase.ResumingShip;

        /// <summary>1 on the first join, then up. 0 before that.</summary>
        public static int Attempt { get; private set; }

        /// <summary>False when the drop happened before a team was picked. There is no ship to ask for.</summary>
        public static bool HadShip { get; private set; }

        public static DropCause Cause { get; private set; }
        public static float SilentSeconds { get; private set; }
        public static float HiddenSeconds { get; private set; }

        static float s_startedRealtime;

        /// <summary>Seconds since the old link was given up.</summary>
        public static float OutageSeconds =>
            IsActive ? Mathf.Max(0f, Time.realtimeSinceStartup - s_startedRealtime) : 0f;

        /// <summary>[UNITY] Statics outlive Play Mode when Domain Reload is off.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStaticsForPlayMode() => End();

        /// <summary>
        /// Starts a reconnect. A second drop on the way back keeps the first start time and
        /// still remembers that there was a ship.
        /// </summary>
        public static void Begin(DropCause cause, float silentSeconds, float hiddenSeconds, bool hadShip)
        {
            if (!IsActive)
            {
                s_startedRealtime = Time.realtimeSinceStartup;
                HadShip = false;
                Cause = cause;
                SilentSeconds = silentSeconds;
                HiddenSeconds = hiddenSeconds;
            }

            HadShip |= hadShip;
            Attempt = 0;
            Current = Phase.Linking;
        }

        public static void NoteAttempt(int attempt) => Attempt = attempt;

        /// <summary>Connected again. Nothing left to do when there was no ship.</summary>
        public static void NotifyLinked()
        {
            if (Current != Phase.Linking)
                return;
            if (HadShip)
                Current = Phase.ResumingShip;
            else
                End();
        }

        /// <summary>The server answered. A refusal hands over to the ordinary team screen.</summary>
        public static void NotifyShipResult(bool success)
        {
            if (Current != Phase.ResumingShip)
                return;
            if (success)
                Current = Phase.ShipGranted;
            else
                End();
        }

        public static void End()
        {
            Current = Phase.None;
            Attempt = 0;
            HadShip = false;
            Cause = DropCause.Unknown;
            SilentSeconds = 0f;
            HiddenSeconds = 0f;
        }
    }
}
