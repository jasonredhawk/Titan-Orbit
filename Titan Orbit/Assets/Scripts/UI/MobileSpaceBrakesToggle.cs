using UnityEngine;
using UnityEngine.EventSystems;
using TitanOrbit.Input;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Touch / click control that toggles the same space-brakes mode as Left Ctrl on desktop.
    /// Default is ON: the hull slows when the stick is not thrusting. OFF lets the ship float.
    /// </summary>
    public class MobileSpaceBrakesToggle : MonoBehaviour, IPointerClickHandler
    {
        /// <summary>
        /// [UNITY] Click / tap. Finds the scene PlayerInputHandler once per tap (not per frame)
        /// and flips the same flag Ctrl toggles.
        /// </summary>
        public void OnPointerClick(PointerEventData eventData)
        {
            // --- Resolve input handler ---
            PlayerInputHandler p = Object.FindAnyObjectByType<PlayerInputHandler>();
            p?.ToggleSpaceBrakes();
        }
    }
}
