using UnityEngine;
using UnityEngine.EventSystems;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Sits on one WEAPONS tile and tells <see cref="BulletTypeHUD"/> when the pointer is over it.
    /// The HUD owns the rollover card: when it opens, what it says, and where it goes.
    /// [UNITY] The tile's own Image takes the raycast, and its Button still gets the click.
    /// On touch, pressing a tile counts as entering it and lifting the finger counts as leaving.
    /// </summary>
    public class BulletTypeHoverZone : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        /// <summary>Tile slot in the strip, top to bottom from 0.</summary>
        public int RowIndex;

        /// <summary>Strip that shows the card.</summary>
        public BulletTypeHUD Owner;

        /// <summary>[UNITY] Pointer moved onto this tile.</summary>
        public void OnPointerEnter(PointerEventData eventData)
        {
            if (Owner != null)
                Owner.SetHoveredRow(RowIndex);
        }

        /// <summary>[UNITY] Pointer left this tile.</summary>
        public void OnPointerExit(PointerEventData eventData) => Leave();

        /// <summary>[UNITY] A hidden tile gets no exit event, so leave here instead.</summary>
        void OnDisable() => Leave();

        void Leave()
        {
            if (Owner != null)
                Owner.ClearHoveredRow(RowIndex);
        }
    }
}
