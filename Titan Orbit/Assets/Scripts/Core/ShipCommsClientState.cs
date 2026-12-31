using UnityEngine;

namespace TitanOrbit.Core
{
    /// <summary>
    /// Client-only state for the hold-C comms matrix. <c>ShipCommsPanel</c> writes
    /// <see cref="IsOpen"/> while the overlay is visible; input and cursor code read it so
    /// left-click selects keywords instead of firing the gun. <see cref="Channel"/> is the
        /// remembered All / Team audience (PlayerPrefs) the panel and send path share.
    /// <para>
    /// Lives in Core (not the UI assembly) so <c>ShipInputBridge</c> and
    /// <c>GameplayCursorController</c> can see it without a Game → Assembly-CSharp reference.
    /// Not replicated — the server never needs to know the panel is open; it only sees the
    /// channel byte on the RPC and re-checks the speaker's team and commander rank itself.
    /// </para>
    /// </summary>
    public static class ShipCommsClientState
    {
        /// <summary>
        /// [UNITY] PlayerPrefs key for the All / Team channel. Same machine
        /// remembers the last choice; a missing key means Team.
        /// Older builds stored 0/1 only, then 2 as a Commander tab — that value
        /// now loads as Team. Commander chrome is applied at send time.
        /// </summary>
        public const string TeamOnlyPrefsKey = "TitanOrbit.ShipComms.TeamOnly";

        /// <summary>
        /// True while the local player is holding C and the compose card is on screen.
        /// </summary>
        public static bool IsOpen { get; private set; }

        /// <summary>
        /// True when the next send should go to teammates only (Team, or Team
        /// upgraded to Commander at send time). Loaded once from PlayerPrefs;
        /// <see cref="SetChannel"/> writes it back.
        /// </summary>
        public static bool TeamOnly => Channel != ShipCommsChannel.All;

        /// <summary>
        /// Current All / Team compose audience. Team is the default for first-time
        /// players. Older Commander-tab saves collapse to Team. Gold command
        /// chrome is not stored here. It is added when a sentence really is a team order.
        /// </summary>
        public static ShipCommsChannel Channel
        {
            get
            {
                EnsureChannelLoaded();
                return s_Channel;
            }
        }

        /// <summary>Remembered All / Team compose byte (Commander prefs collapse to Team).</summary>
        static ShipCommsChannel s_Channel;

        /// <summary>False until the first <see cref="Channel"/> read this process.</summary>
        static bool s_ChannelLoaded;

        /// <summary>
        /// Active PlayerPrefs key. The compose panel may swap this for an MPPM
        /// instance suffix so Player 2 does not overwrite Player 1's channel.
        /// </summary>
        static string s_PrefsKey = TeamOnlyPrefsKey;

        /// <summary>True when the player clicked the docked minimap this hold.</summary>
        static bool s_HasPendingWaypoint;

        /// <summary>True until the compose panel inserts a Here chip for the latest ping.</summary>
        static bool s_WaypointChipDirty;

        /// <summary>World XZ of the pending minimap ping (Y unused).</summary>
        static Vector3 s_PendingWaypoint;

        /// <summary>PlanetId when the ping landed on a planet disc. 0 for a bare Here point.</summary>
        static int s_PendingPlanetId;

        /// <summary>True when the pointer last unprojected onto the play plane off the HUD.</summary>
        static bool s_HasLastPlayAim;

        /// <summary>Last play-plane aim while the pointer was not over UI.</summary>
        static Vector3 s_LastPlayAim;

        /// <summary>True when this hold locked a "You" ship from the mouse.</summary>
        static bool s_HasPendingYou;

        /// <summary>NetworkId of the closest ship to the pointer when "You" was clicked.</summary>
        static int s_PendingYouNetworkId;

        /// <summary>True while the card has worked out a target the player did not click themselves.</summary>
        static bool s_HasSuggestedTarget;

        /// <summary>Where that target is.</summary>
        static Vector3 s_SuggestedTarget;

        /// <summary>True when the current hold has a minimap ping ready to send.</summary>
        public static bool HasPendingWaypoint => s_HasPendingWaypoint;

        /// <summary>World position of the pending minimap ping.</summary>
        public static Vector3 PendingWaypoint => s_PendingWaypoint;

        /// <summary>True when the pending Here ping is a named planet disc.</summary>
        public static bool HasPendingPlanet => s_HasPendingWaypoint && s_PendingPlanetId > 0;

        /// <summary>PlanetId locked by clicking a comms-map planet. 0 when the ping is a bare point.</summary>
        public static int PendingPlanetId => s_PendingPlanetId;


        /// <summary>True when a play-plane aim sample exists for this session.</summary>
        public static bool HasLastPlayAim => s_HasLastPlayAim;

        /// <summary>Last world aim taken while the pointer was off the compose HUD.</summary>
        public static Vector3 LastPlayAim => s_LastPlayAim;

        /// <summary>True when this hold locked a "You" ship.</summary>
        public static bool HasPendingYou => s_HasPendingYou;

        /// <summary>NetworkId locked by clicking "You". 0 when none.</summary>
        public static int PendingYouNetworkId => s_PendingYouNetworkId;

        /// <summary>
        /// Spot the map marker should show: the one the player clicked, or else the target the game
        /// picked for the order on the card. False when there is neither.
        /// </summary>
        /// <param name="world">World position to mark.</param>
        public static bool TryGetMapMarker(out Vector3 world)
        {
            world = s_HasPendingWaypoint ? s_PendingWaypoint : s_SuggestedTarget;
            return s_HasPendingWaypoint || s_HasSuggestedTarget;
        }

        /// <summary>Shows the target the game picked on the card's map.</summary>
        /// <param name="world">World position of the target.</param>
        public static void SetSuggestedTarget(Vector3 world)
        {
            s_HasSuggestedTarget = true;
            s_SuggestedTarget = world;
        }

        /// <summary>Takes that marker away.</summary>
        public static void ClearSuggestedTarget() => s_HasSuggestedTarget = false;

        /// <summary>
        /// [UNITY] Domain Reload off leaves statics sticky across Play Mode. Clear the
        /// fire-suppression flag and drop the prefs cache so the next Play re-reads disk.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            IsOpen = false;
            s_ChannelLoaded = false;
            s_Channel = ShipCommsChannel.Team;
            s_PrefsKey = TeamOnlyPrefsKey;
            s_HasPendingWaypoint = false;
            s_PendingWaypoint = Vector3.zero;
            s_WaypointChipDirty = false;
            s_PendingPlanetId = 0;
            s_HasLastPlayAim = false;
            s_LastPlayAim = Vector3.zero;
            s_HasPendingYou = false;
            s_PendingYouNetworkId = 0;
            s_HasSuggestedTarget = false;
        }

        /// <summary>
        /// Points later reads/writes at <paramref name="prefsKey"/> (MPPM per-instance
        /// keys). Call once at panel Awake before the first <see cref="Channel"/> get.
        /// </summary>
        /// <param name="prefsKey">PlayerPrefs key for this Editor / player instance.</param>
        public static void BindPrefsKey(string prefsKey)
        {
            if (string.IsNullOrEmpty(prefsKey))
                return;

            s_PrefsKey = prefsKey;
            s_ChannelLoaded = false;
        }

        /// <summary>
        /// Called from <c>ShipCommsPanel</c> when the matrix shows or hides.
        /// </summary>
        /// <param name="open">True while C is held and the card is interactable.</param>
        public static void SetOpen(bool open) => IsOpen = open;

        /// <summary>Remembers where the player clicked on the card's map, for the next message.</summary>
        /// <param name="worldPos">World position of the click, or of the planet that was clicked.</param>
        /// <param name="planetId">That planet, or 0 for empty space.</param>
        public static void SetPendingWaypoint(Vector3 worldPos, int planetId)
        {
            s_HasPendingWaypoint = true;
            s_PendingWaypoint = worldPos;
            s_WaypointChipDirty = true;
            s_PendingPlanetId = planetId > 0 ? planetId : 0;
        }

        /// <summary>True when the compose panel should insert or refresh a Here chip.</summary>
        public static bool ConsumeWaypointChipDirty()
        {
            if (!s_WaypointChipDirty)
                return false;
            s_WaypointChipDirty = false;
            return true;
        }

        /// <summary>Drops the pending ping (new hold, send consumed, or cancel).</summary>
        public static void ClearPendingWaypoint()
        {
            s_HasPendingWaypoint = false;
            s_PendingWaypoint = Vector3.zero;
            s_WaypointChipDirty = false;
            s_PendingPlanetId = 0;
        }

        /// <summary>
        /// Stores a play-plane aim sampled while the pointer was not over the HUD.
        /// "You" / planet / asteroid resolve from this so a click on the tile does not
        /// unproject through the compose card.
        /// </summary>
        public static void SetLastPlayAim(Vector3 worldPos)
        {
            s_HasLastPlayAim = true;
            s_LastPlayAim = worldPos;
        }

        /// <summary>Locks the closest-in-range ship for the next send's "You".</summary>
        public static void SetPendingYou(int networkId)
        {
            s_HasPendingYou = networkId > 0;
            s_PendingYouNetworkId = networkId > 0 ? networkId : 0;
        }

        /// <summary>Drops the pending "You" lock (new hold, toggle-off, or send consumed).</summary>
        public static void ClearPendingYou()
        {
            s_HasPendingYou = false;
            s_PendingYouNetworkId = 0;
        }

        /// <summary>
        /// Flips or sets the All / Team compose audience and writes PlayerPrefs so the
        /// next session (and the next hold-C) keep the same choice. A Commander
        /// value from an older build is stored as Team.
        /// </summary>
        /// <param name="channel">Audience the next send should request (All or Team).</param>
        public static void SetChannel(ShipCommsChannel channel)
        {
            // --- Persist ---
            // [UNITY] PlayerPrefs is a tiny local key/value store (registry on Windows,
            // plist on macOS). Not a server setting — each machine remembers its own toggle.
            // Compose stores 0 All / 1 Team. Byte 2 (old Commander tab) collapses to Team.
            s_ChannelLoaded = true;
            s_Channel = TeamCommanderRules.SanitizeComposeChoice((byte)channel);
            PlayerPrefs.SetInt(s_PrefsKey, (int)s_Channel);
            PlayerPrefs.Save();
        }

        /// <summary>
        /// Reads the saved channel once. A player who never chose gets Team: most sentences are orders
        /// and plans, and the enemy should not read those by accident. An old saved "Commander" (2)
        /// becomes Team as well.
        /// </summary>
        static void EnsureChannelLoaded()
        {
            if (s_ChannelLoaded)
                return;

            s_ChannelLoaded = true;
            s_Channel = TeamCommanderRules.SanitizeComposeChoice(
                (byte)PlayerPrefs.GetInt(s_PrefsKey, (int)ShipCommsChannel.Team));
        }
    }
}
