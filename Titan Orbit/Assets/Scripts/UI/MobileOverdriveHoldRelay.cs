using UnityEngine;
using UnityEngine.EventSystems;
using TitanOrbit.Input;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Hold relay for the on-screen BOOST button. Same <c>ShipInput.Overdrive</c> bit as
    /// desktop Shift: regular hulls burst while thrusting; MEGAs lock heading.
    /// Paired with <see cref="MobileInputHandler.SetOverdriveHeld"/>.
    /// </summary>
    [DisallowMultipleComponent]
    public class MobileOverdriveHoldRelay : MonoBehaviour, IPointerDownHandler, IPointerUpHandler, IPointerExitHandler
    {
        /// <summary>Touch handler that owns OverdriveHeld. Assigned by MobileControls.</summary>
        private MobileInputHandler handler;

        /// <summary>Wires the live handler after MobileControls builds the BOOST button.</summary>
        public void SetHandler(MobileInputHandler h) => handler = h;

        /// <summary>[UNITY] Finger down on BOOST — hold overdrive.</summary>
        public void OnPointerDown(PointerEventData eventData) => handler?.SetOverdriveHeld(true);

        /// <summary>[UNITY] Finger lifted — drop overdrive.</summary>
        public void OnPointerUp(PointerEventData eventData) => handler?.SetOverdriveHeld(false);

        /// <summary>[UNITY] Finger slid off BOOST — drop overdrive.</summary>
        public void OnPointerExit(PointerEventData eventData) => handler?.SetOverdriveHeld(false);
    }
}
