using System.Runtime.InteropServices;
using UnityEngine;

namespace TitanOrbit.Shared
{
    /// <summary>
    /// Client-only answer to "should this machine use the phone touch HUD?"
    /// Native Android / iOS set <see cref="Application.isMobilePlatform"/>. WebGL phone
    /// browsers do <b>not</b> — they report <see cref="RuntimePlatform.WebGLPlayer"/> —
    /// so this helper also asks a tiny JavaScript user-agent plugin.
    /// Desktop WebGL, including touchscreen laptops, stays on mouse aim.
    /// Editor Play Mode uses Force Mobile on <c>MobileControls</c>.
    /// Paired with <c>MobileControls</c>, <c>MobileInputHandler</c>, and the combat HUD.
    /// Dedicated servers never show this HUD.
    /// </summary>
    public static class TitanOrbitTouchPlay
    {
        /// <summary>
        /// Editor / development override. <c>MobileControls</c> sets this when Force Mobile
        /// is checked so a desktop Game view can drive the stick with the mouse.
        /// </summary>
        static bool s_editorForce;

        /// <summary>
        /// Cached WebGL user-agent result. The jslib is cheap but we still avoid
        /// crossing into JavaScript every HUD LateUpdate.
        /// −1 = not asked yet, 0 = desktop browser, 1 = phone / tablet browser.
        /// </summary>
        static int s_webGlMobileBrowser = -1;

#if UNITY_WEBGL && !UNITY_EDITOR
        /// <summary>
        /// [UNITY] WebGL plugin in <c>Assets/Plugins/WebGL/TitanOrbitTouchPlay.jslib</c>.
        /// Returns 1 when the browser looks like a phone or tablet.
        /// </summary>
        [DllImport("__Internal")]
        static extern int TitanOrbitTouchPlay_IsMobileBrowser();
#endif

        /// <summary>
        /// True when gameplay should show the floating stick, FIRE button, and
        /// scaled phone HUD. False for desktop mouse play and dedicated servers.
        /// </summary>
        public static bool IsActive
        {
            get
            {
                // --- Dedicated server: no local player, no touch HUD ---
                // [TITAN-ORBIT] UNITY_SERVER players skip presentation. Editor host still runs.
#if UNITY_SERVER && !UNITY_EDITOR
                return false;
#else
                // --- Editor Force Mobile ---
                if (s_editorForce)
                    return true;

                // --- Native phone / tablet builds ---
                // [UNITY] Android and iOS player builds set this. WebGL does not.
                if (Application.isMobilePlatform)
                    return true;

                // --- WebGL phone browser ---
                if (Application.platform == RuntimePlatform.WebGLPlayer)
                    return IsWebGlMobileBrowser();

                return false;
#endif
            }
        }

        /// <summary>
        /// True when the current window is taller than it is wide.
        /// The combat HUD is a landscape cockpit; portrait WebGL shows a rotate veil.
        /// </summary>
        public static bool IsPortrait => Screen.height > Screen.width;

        /// <summary>
        /// True when combat VFX must stay on mobile-safe URP particle materials.
        /// Native phones set <see cref="Application.isMobilePlatform"/>. Android Chrome
        /// WebGL does not. Authored bank prefabs still spawn; AllIn1 / built-in
        /// particle shaders are retargeted so the glow textures draw on that GPU.
        /// Desktop WebGL keeps the authored AllIn1 path.
        /// </summary>
        public static bool UseLiteCombatVfx => Application.isMobilePlatform || IsActive;

        /// <summary>
        /// Called from <c>MobileControls</c> when Force Mobile is toggled.
        /// Does not affect native or WebGL detection.
        /// </summary>
        /// <param name="force">True while the Editor should pretend to be a phone.</param>
        public static void SetEditorForce(bool force)
        {
            // --- Store editor override ---
            s_editorForce = force;
        }

        /// <summary>
        /// Locks native phones to landscape left/right. Portrait crushes the 1920×1080 HUD.
        /// Safe to call more than once (Start + first touch-HUD enable).
        /// </summary>
        public static void ApplyNativeLandscapeLock()
        {
            // --- Native only ---
            // [UNITY] WebGL cannot force orientation; that path uses the rotate veil instead.
            if (!Application.isMobilePlatform)
                return;

            Screen.autorotateToPortrait = false;
            Screen.autorotateToPortraitUpsideDown = false;
            Screen.autorotateToLandscapeLeft = true;
            Screen.autorotateToLandscapeRight = true;
            Screen.orientation = ScreenOrientation.AutoRotation;
        }

        /// <summary>
        /// WebGL: handheld device type, then the user-agent plugin.
        /// Result is cached for the session.
        /// </summary>
        static bool IsWebGlMobileBrowser()
        {
            // --- Cache hit ---
            if (s_webGlMobileBrowser >= 0)
                return s_webGlMobileBrowser == 1;

            // --- Unity handheld flag (sometimes set on mobile browsers) ---
            if (SystemInfo.deviceType == DeviceType.Handheld)
            {
                s_webGlMobileBrowser = 1;
                return true;
            }

#if UNITY_WEBGL && !UNITY_EDITOR
            // --- Browser user agent ---
            // Do not use Input.touchSupported alone: many Windows laptops report touch
            // and would lose mouse aim on the live site.
            try
            {
                s_webGlMobileBrowser = TitanOrbitTouchPlay_IsMobileBrowser() != 0 ? 1 : 0;
            }
            catch (System.Exception)
            {
                // Missing plugin or blocked JS — stay on desktop mouse.
                s_webGlMobileBrowser = 0;
            }
#else
            // Editor is never a WebGL player; Force Mobile covers Game-view tests.
            s_webGlMobileBrowser = 0;
#endif
            return s_webGlMobileBrowser == 1;
        }
    }
}
