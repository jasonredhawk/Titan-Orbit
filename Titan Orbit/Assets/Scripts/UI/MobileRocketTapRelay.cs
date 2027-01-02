using UnityEngine;
using UnityEngine.EventSystems;
using TitanOrbit.Input;

namespace TitanOrbit.UI
{
    /// <summary>
    /// One-shot tap on the on-screen ROCKET button. Same action as desktop Q:
    /// fire the focused rocket pack, or place the focused mine pack.
    /// Holding the button does not dump the pack — only pointer down latches.
    /// Paired with <see cref="MobileInputHandler.NotifyRocketTapped"/>.
    /// </summary>
    [DisallowMultipleComponent]
    public class MobileRocketTapRelay : MonoBehaviour, IPointerDownHandler
    {
        /// <summary>Touch handler that owns the rocket tap latch. Assigned by MobileControls.</summary>
        private MobileInputHandler handler;

        /// <summary>Wires the live handler after MobileControls builds the ROCKET button.</summary>
        public void SetHandler(MobileInputHandler h) => handler = h;

        /// <summary>[UNITY] Finger down — latch one rocket/mine activate for PlayerInputHandler.</summary>
        public void OnPointerDown(PointerEventData eventData) => handler?.NotifyRocketTapped();
    }
}
