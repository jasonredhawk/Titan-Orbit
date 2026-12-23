using UnityEngine;
using UnityEngine.EventSystems;
using TitanOrbit.Input;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Hold-to-fire on the on-screen FIRE button. Pointer down sets shoot; up or exit clears it.
    /// Prefer this over Button.onClick — click fires once, but guns need a hold like desktop LMB.
    /// Paired with <see cref="MobileInputHandler.SetShootHeld"/>.
    /// </summary>
    [DisallowMultipleComponent]
    public class MobileShootHoldRelay : MonoBehaviour, IPointerDownHandler, IPointerUpHandler, IPointerExitHandler
    {
        /// <summary>Touch handler that owns ShootButtonPressed. Assigned by MobileControls.</summary>
        private MobileInputHandler handler;

        /// <summary>Wires the live handler after MobileControls builds the FIRE button.</summary>
        public void SetHandler(MobileInputHandler h) => handler = h;

        /// <summary>[UNITY] Finger / mouse down on FIRE — start hold-to-shoot.</summary>
        public void OnPointerDown(PointerEventData eventData) => handler?.SetShootHeld(true);

        /// <summary>[UNITY] Finger lifted — stop shooting.</summary>
        public void OnPointerUp(PointerEventData eventData) => handler?.SetShootHeld(false);

        /// <summary>[UNITY] Finger slid off FIRE — stop shooting so a drag onto HUD does not keep firing.</summary>
        public void OnPointerExit(PointerEventData eventData) => handler?.SetShootHeld(false);
    }
}
