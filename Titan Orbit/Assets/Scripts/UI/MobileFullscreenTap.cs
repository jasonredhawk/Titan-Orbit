using TitanOrbit.Shared;
using UnityEngine;
using UnityEngine.EventSystems;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Tap relay for the FULL / EXIT chip. Native and Editor toggle here.
    /// WebGL fullscreen is requested by the page pointerdown hit-test so Chrome
    /// still sees a user gesture; this click is ignored on WebGL to avoid a
    /// second toggle that would immediately leave fullscreen.
    /// </summary>
    [DisallowMultipleComponent]
    public class MobileFullscreenTap : MonoBehaviour, IPointerClickHandler
    {
        /// <summary>[UNITY] Click / tap. WebGL already toggled on pointerdown.</summary>
        public void OnPointerClick(PointerEventData eventData)
        {
            // --- WebGL: page gesture path owns the toggle ---
#if UNITY_WEBGL && !UNITY_EDITOR
            return;
#else
            TitanOrbitFullscreen.Toggle();
#endif
        }
    }
}
