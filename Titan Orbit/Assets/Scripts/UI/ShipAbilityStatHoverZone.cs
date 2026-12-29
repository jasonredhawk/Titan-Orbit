using UnityEngine;
using UnityEngine.EventSystems;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Invisible hit target on an ability quick-stat chip. Forwards pointer enter/exit to
    /// <see cref="ShipAttributeUpgradeHUD"/>. The card does not open on enter — the HUD waits
    /// about a second of continuous hover, then shows that ability's calculation card.
    /// A card taller than its limit scrolls from here too: wheel on desktop, hold and drag on touch.
    /// [UNITY] Requires an EventSystem + GraphicRaycaster on the HUD canvas.
    /// </summary>
    public class ShipAbilityStatHoverZone : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler,
        IScrollHandler, IDragHandler, IEndDragHandler
    {
        /// <summary>Ability index 0–9 (matches bottom Ship Ability button order).</summary>
        public int AbilityIndex;

        /// <summary>Owner that owns the floating tip panel.</summary>
        public ShipAttributeUpgradeHUD Owner;

        bool _pointerOnChip;
        bool _dragging;

        /// <summary>[UNITY] Pointer entered this chip — start the hover dwell. The card opens later.</summary>
        public void OnPointerEnter(PointerEventData eventData)
        {
            _pointerOnChip = true;
            if (Owner != null)
                Owner.ShowAbilityStatTooltip(AbilityIndex);
        }

        /// <summary>[UNITY] Pointer left this chip — cancel a pending card, or hide it if it already opened.</summary>
        public void OnPointerExit(PointerEventData eventData)
        {
            _pointerOnChip = false;
            if (Owner != null)
                Owner.HideAbilityStatTooltip(AbilityIndex);
        }

        /// <summary>[UNITY] Wheel over this chip — scroll the open card.</summary>
        public void OnScroll(PointerEventData eventData)
        {
            // The input module scales the raw delta (6 per notch in SampleScene). Undo that.
            BaseInputModule module = eventData.currentInputModule;
            Vector2 ticks = module != null
                ? module.ConvertPointerEventScrollDeltaToTicks(eventData.scrollDelta)
                : eventData.scrollDelta;
            if (Owner != null)
                Owner.ScrollAbilityStatTooltip(AbilityIndex, ticks.y);
        }

        /// <summary>
        /// [UNITY] Pointer moved while pressed — the card's text follows it.
        /// Asks on every move, not once at the start: a finger often drifts before the
        /// hover dwell has opened the card.
        /// </summary>
        public void OnDrag(PointerEventData eventData)
        {
            if (Owner == null)
                return;
            if (!_dragging)
                _dragging = Owner.TryBeginAbilityTipDrag(AbilityIndex);
            if (_dragging)
                Owner.DragAbilityTip(eventData.delta.y);
        }

        /// <summary>[UNITY] Press released after a drag.</summary>
        public void OnEndDrag(PointerEventData eventData) => EndDrag();

        /// <summary>[UNITY] A hidden chip gets no more pointer events, so let go of the card here.</summary>
        void OnDisable()
        {
            _pointerOnChip = false;
            EndDrag();
        }

        void EndDrag()
        {
            if (!_dragging)
                return;
            _dragging = false;
            if (Owner != null)
                Owner.EndAbilityTipDrag(AbilityIndex, _pointerOnChip);
        }
    }
}
