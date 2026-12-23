using System.Runtime.InteropServices;
using UnityEngine;

namespace TitanOrbit.Shared
{
    /// <summary>
    /// Client-only fullscreen toggle for phone browsers and native players.
    /// Android Chrome keeps the address bar until the page enters fullscreen;
    /// that request must run inside the tap gesture. WebGL publishes the FULL
    /// chip rect so the page can call <c>requestFullscreen</c> on pointerdown.
    /// Native players use <see cref="Screen.fullScreen"/>. Editor Force Mobile
    /// maximizes the Game view.
    /// Paired with <c>MobileControls</c> FULL chip and
    /// <c>Assets/Plugins/WebGL/TitanOrbitFullscreen.jslib</c>.
    /// </summary>
    public static class TitanOrbitFullscreen
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        /// <summary>[UNITY] Asks the page to enter or leave browser fullscreen.</summary>
        [DllImport("__Internal")]
        static extern void TitanOrbitFullscreen_Toggle();

        /// <summary>[UNITY] 1 when the document is in browser fullscreen.</summary>
        [DllImport("__Internal")]
        static extern int TitanOrbitFullscreen_IsActive();

        /// <summary>
        /// [UNITY] Publishes the FULL chip in normalized screen space so the
        /// template pointerdown listener can toggle during the real gesture.
        /// </summary>
        [DllImport("__Internal")]
        static extern void TitanOrbitFullscreen_SetButtonRect(float x, float y, float w, float h);
#endif

        /// <summary>True when the player is currently in fullscreen.</summary>
        public static bool IsActive
        {
            get
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                try
                {
                    return TitanOrbitFullscreen_IsActive() != 0;
                }
                catch (System.Exception)
                {
                    return Screen.fullScreen;
                }
#elif UNITY_EDITOR
                return EditorGameViewMaximized();
#else
                return Screen.fullScreen;
#endif
            }
        }

        /// <summary>
        /// Enters or leaves fullscreen. Call from a button press.
        /// On WebGL the page pointerdown path is the reliable one; this is the
        /// native / Editor path and a fallback if the plugin is missing.
        /// </summary>
        public static void Toggle()
        {
            // --- WebGL player ---
#if UNITY_WEBGL && !UNITY_EDITOR
            try
            {
                TitanOrbitFullscreen_Toggle();
                return;
            }
            catch (System.Exception)
            {
                // Plugin missing — fall through to Screen.fullScreen.
            }
#endif
            // --- Editor Force Mobile: maximize the Game view ---
#if UNITY_EDITOR
            ToggleEditorGameView();
            return;
#endif
            // --- Native player ---
            Screen.fullScreen = !Screen.fullScreen;
        }

        /// <summary>
        /// Tells the WebGL page where the FULL chip sits, in normalized
        /// bottom-left screen space. No-op off WebGL.
        /// </summary>
        public static void PublishButtonRect(RectTransform button, Canvas canvas)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            if (button == null)
            {
                TryPublish(0f, 0f, 0f, 0f);
                return;
            }

            UnityEngine.Camera cam = null;
            if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay)
                cam = canvas.worldCamera;

            Vector3[] corners = new Vector3[4];
            button.GetWorldCorners(corners);
            Vector2 min = RectTransformUtility.WorldToScreenPoint(cam, corners[0]);
            Vector2 max = RectTransformUtility.WorldToScreenPoint(cam, corners[2]);
            float sw = Mathf.Max(1f, Screen.width);
            float sh = Mathf.Max(1f, Screen.height);
            float x = Mathf.Min(min.x, max.x) / sw;
            float y = Mathf.Min(min.y, max.y) / sh;
            float w = Mathf.Abs(max.x - min.x) / sw;
            float h = Mathf.Abs(max.y - min.y) / sh;
            TryPublish(x, y, w, h);
#else
            // Native players do not need a DOM hit rect.
            _ = button;
            _ = canvas;
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        /// <summary>Safe jslib publish. Missing plugin is ignored.</summary>
        static void TryPublish(float x, float y, float w, float h)
        {
            try
            {
                TitanOrbitFullscreen_SetButtonRect(x, y, w, h);
            }
            catch (System.Exception)
            {
            }
        }
#endif

#if UNITY_EDITOR
        /// <summary>True when the Editor Game view is maximized (Force Mobile fullscreen).</summary>
        static bool EditorGameViewMaximized()
        {
            UnityEditor.EditorWindow window = FindGameView();
            return window != null && window.maximized;
        }

        /// <summary>Maximizes or restores the Editor Game view.</summary>
        static void ToggleEditorGameView()
        {
            UnityEditor.EditorWindow window = FindGameView();
            if (window != null)
                window.maximized = !window.maximized;
        }

        /// <summary>Finds the open Game view without stealing focus.</summary>
        static UnityEditor.EditorWindow FindGameView()
        {
            System.Type gameViewType = System.Type.GetType("UnityEditor.GameView,UnityEditor");
            if (gameViewType == null)
                return null;
            return UnityEditor.EditorWindow.GetWindow(gameViewType, false, null, false);
        }
#endif
    }
}
