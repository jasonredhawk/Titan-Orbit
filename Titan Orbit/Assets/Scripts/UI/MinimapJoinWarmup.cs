using TitanOrbit.Game;
using TitanOrbit.NetCode;
using UnityEngine;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Join-load minimap warmup. The loading overlay ticks this so planet / moon / asteroid
    /// blips Instantiates <b>before</b> Join Team. First spawn used to hitch because the HUD
    /// stayed inactive until the ship appeared, then <see cref="MinimapController"/> created
    /// every blip on the first visible frame.
    /// <para>
    /// [TITAN-ORBIT] "Complete" waits for the <b>whole map</b>. It used to compare blips against
    /// the planets known so far, so one planet out of twelve already counted as finished, the
    /// gate latched, and the rest of the radar was built in front of the player.
    /// </para>
    /// <para>
    /// Dedicated servers skip this. If the minimap is missing or stops making progress we still
    /// release Join Team, so loading cannot soft-lock.
    /// </para>
    /// </summary>
    public static class MinimapJoinWarmup
    {
        /// <summary>
        /// Seconds to wait for a <see cref="MinimapController"/> to exist once the map is in.
        /// No minimap in the scene means warmup is not needed.
        /// </summary>
        const float MissingControllerGraceSeconds = 3f;

        /// <summary>Realtime when we first looked for a minimap and found none. -1 = not waiting.</summary>
        static float s_MissingSinceRealtime = -1f;

        /// <summary>Releases Join Team if blip building stops moving. Ignores time spent connecting.</summary>
        static JoinWarmupStallClock s_StallClock;

        /// <summary>
        /// <see cref="Time.frameCount"/> of the last step. The loading screen and
        /// NceGameFlowController both tick us, and each step must be one drawn frame.
        /// </summary>
        static int s_LastTickFrame = -1;

        /// <summary>True after we gave up or the scene has no minimap — do not block Join Team.</summary>
        static bool s_TimedOut;

        /// <summary>
        /// Cached HUD minimap. <see cref="FindFirstObjectByType"/> is a full-scene walk and
        /// must not run every in-game frame (that hitch lived on NceGameFlowController.Update).
        /// </summary>
        static MinimapController s_CachedMinimap;

        /// <summary>
        /// Join-presentation gate piece: dedicated / timed-out / missing HUD are ready.
        /// Otherwise the map must have stopped growing and the live minimap must have finished
        /// every hidden blip for it.
        /// </summary>
        public static bool IsCompleteOrNotNeeded()
        {
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return true;
            if (s_TimedOut)
                return true;

            // --- Whole map first ---
            // Blip targets come from the bodies that have arrived. Before the map is finished
            // "all blips built" only means "caught up so far".
            if (!EcsGameBridge.IsMapFullyBuilt())
                return false;

            MinimapController minimap = FindMinimap();
            return minimap != null && minimap.IsJoinLoadWarmupComplete;
        }

        /// <summary>0–1 fill for the loading bar's minimap slice.</summary>
        public static float GetProgress()
        {
            if (IsCompleteOrNotNeeded())
                return 1f;
            MinimapController minimap = FindMinimap();
            return minimap != null ? minimap.GetJoinLoadWarmupProgress() : 0f;
        }

        /// <summary>In-bar status while minimap blips Instantiates off-screen.</summary>
        public static string GetStatusLabel()
        {
            if (IsCompleteOrNotNeeded())
                return "Minimap ready";
            MinimapController minimap = FindMinimap();
            return minimap != null
                ? minimap.GetJoinLoadWarmupStatusLabel()
                : "Preparing minimap";
        }

        /// <summary>
        /// One warmup step: wake the HUD hierarchy (hidden), upsert map-body anchors,
        /// then Instantiates a budgeted batch of blips.
        /// </summary>
        public static void Tick()
        {
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;
            if (s_TimedOut)
                return;
            // --- One step per drawn frame ---
            if (s_LastTickFrame == Time.frameCount)
                return;
            s_LastTickFrame = Time.frameCount;

            // Already finished — do not wake the HUD or force CanvasGroup alpha 0 after spawn.
            if (IsCompleteOrNotNeeded())
                return;

            float now = Time.realtimeSinceStartup;
            bool mapReady = EcsGameBridge.IsMapFullyBuilt();
            MinimapController minimap = FindMinimap();
            if (minimap == null)
            {
                // --- No minimap in this scene ---
                // Only judge that once the map is in; before that the player waits anyway.
                if (!mapReady || s_MissingSinceRealtime < 0f)
                    s_MissingSinceRealtime = now;
                else if (now - s_MissingSinceRealtime >= MissingControllerGraceSeconds)
                    s_TimedOut = true;
                return;
            }

            // --- Give up only when stuck ---
            if (s_StallClock.HasGivenUp(mapReady, minimap.GetJoinLoadWarmupProgress(), now))
            {
                s_TimedOut = true;
                minimap.CancelJoinRehearsal();
                Debug.LogWarning(
                    "[Minimap] Join-load warmup gave up (" + minimap.GetJoinLoadWarmupStatusLabel() +
                    ") — Join Team will open; leftover blips build on first show.");
                return;
            }

            minimap.TickJoinLoadWarmup();
            if (IsCompleteOrNotNeeded())
                Debug.Log("[Minimap] Join-load warmup complete (" + minimap.DescribeJoinLoadWarmup() + ").");
        }

        /// <summary>
        /// Session leave: clear timeout so the next join can retry. Built blips stay on
        /// the minimap object, which drops them itself when the new session starts.
        /// The cached minimap also stays: this runs every frame on the main menu, and clearing it
        /// forced a full scene search each time. [UNITY] A destroyed object compares equal to
        /// null, so a stale cache is still noticed in <see cref="FindMinimap"/>.
        /// </summary>
        public static void ResetSession()
        {
            s_MissingSinceRealtime = -1f;
            s_StallClock.Reset();
            s_LastTickFrame = -1;
            s_TimedOut = false;
        }

        /// <summary>
        /// Finds the scene minimap even while the HUD root is inactive.
        /// Caches the first hit so later ticks (and IsComplete checks) do not scene-scan.
        /// </summary>
        static MinimapController FindMinimap()
        {
            if (s_CachedMinimap != null)
                return s_CachedMinimap;

            s_CachedMinimap = Object.FindFirstObjectByType<MinimapController>(FindObjectsInactive.Include);
            return s_CachedMinimap;
        }

#if UNITY_EDITOR
        /// <summary>[UNITY] Domain Reload off leaves timeout sticky across Play Mode.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => ResetSession();
#endif
    }
}
