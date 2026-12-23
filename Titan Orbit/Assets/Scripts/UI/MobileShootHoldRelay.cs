using UnityEngine;
using UnityEngine.EventSystems;
using TitanOrbit.Input;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Hold-to-fire on the on-screen FIRE button. Pointer down sets shoot; pointer up clears it.
    /// Finger slide (PointerExit) does <b>not</b> stop fire — thumbs drift on glass, and
    /// dropping the hold made guns stutter or look like they never spawned bullets.
    /// Prefer this over Button.onClick — click fires once, but guns need a hold like desktop LMB.
    /// Paired with <see cref="MobileInputHandler.SetShootHeld"/>.
    /// </summary>
    [DisallowMultipleComponent]
    public class MobileShootHoldRelay : MonoBehaviour, IPointerDownHandler, IPointerUpHandler
    {
        /// <summary>Touch handler that owns ShootButtonPressed. Assigned by MobileControls.</summary>
        private MobileInputHandler handler;

        /// <summary>Wires the live handler after MobileControls builds the FIRE button.</summary>
        public void SetHandler(MobileInputHandler h) => handler = h;

        /// <summary>[UNITY] Finger / mouse down on FIRE — start hold-to-shoot.</summary>
        public void OnPointerDown(PointerEventData eventData) => handler?.SetShootHeld(true);

        /// <summary>
        /// [UNITY] Finger lifted — stop shooting. A slide off the button keeps firing
        /// until this up event, same as holding desktop LMB after a small mouse drift.
        /// </summary>
        public void OnPointerUp(PointerEventData eventData) => handler?.SetShootHeld(false);
    }
}
