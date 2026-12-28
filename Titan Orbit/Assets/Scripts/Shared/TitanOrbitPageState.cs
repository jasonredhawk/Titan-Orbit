using System.Runtime.InteropServices;
using UnityEngine;

namespace TitanOrbit.Shared
{
    /// <summary>
    /// What the browser page (or the phone OS) is doing around the game: keeps the screen lit
    /// during a match, and reports how long the page was hidden. A hidden page does not run at
    /// all, so the game cannot time that by itself.
    /// Paired with <c>Assets/Plugins/WebGL/TitanOrbitPageState.jslib</c>.
    /// </summary>
    public static class TitanOrbitPageState
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void TitanOrbitPage_SetKeepAwake(int on);

        [DllImport("__Internal")]
        static extern int TitanOrbitPage_ConsumeHiddenMs();
#endif

        static bool s_keepAwake;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStaticsForPlayMode() => s_keepAwake = false;

        /// <summary>
        /// Asks the phone not to dim and lock. A locked screen freezes the page, and the match
        /// drops this client about ten seconds later. Desktops keep their own power settings.
        /// Safe to call every frame.
        /// </summary>
        public static void SetKeepAwake(bool on)
        {
            on &= TitanOrbitTouchPlay.IsActive;
            if (on == s_keepAwake)
                return;
            s_keepAwake = on;

#if UNITY_WEBGL && !UNITY_EDITOR
            try
            {
                TitanOrbitPage_SetKeepAwake(on ? 1 : 0);
            }
            catch (System.Exception e)
            {
                Debug.LogWarning("[TitanOrbitPageState] Screen wake lock unavailable: " + e.Message);
            }
#else
            if (Application.isMobilePlatform)
                Screen.sleepTimeout = on ? SleepTimeout.NeverSleep : SleepTimeout.SystemSetting;
#endif
        }

        /// <summary>
        /// Seconds the page was hidden since the last call, once, after the player comes back.
        /// </summary>
        /// <returns>False when the page stayed in front the whole time.</returns>
        public static bool TryConsumeReturn(out float hiddenSeconds)
        {
            hiddenSeconds = 0f;
#if UNITY_WEBGL && !UNITY_EDITOR
            try
            {
                hiddenSeconds = TitanOrbitPage_ConsumeHiddenMs() / 1000f;
            }
            catch (System.Exception)
            {
                hiddenSeconds = 0f;
            }
#endif
            return hiddenSeconds > 0f;
        }
    }
}
