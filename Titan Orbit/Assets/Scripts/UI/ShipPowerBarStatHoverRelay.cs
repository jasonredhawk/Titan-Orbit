using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace TitanOrbit.UI
{
    /// <summary>
    /// Invisible padded hit target over a colourful power bar. One shared
    /// <see cref="Probe"/> reads the pointer while the Orbit Menu is open and maps
    /// it to a slot — we do not trust EventSystem enter/exit here.
    /// <para>
    /// [TITAN-ORBIT] IPointerEnter on this pad used to open
    /// <see cref="ShipPowerBarStatTooltip"/>. A nested tip canvas (or any later
    /// sibling over the pointer) made EventSystem fire Exit on the same hover,
    /// so the STAT TELEMETRY card vanished. LateUpdate containment against the
    /// dark tray ignores that hole. Among overlapping live bars we keep the
    /// closest visible tray so a stale full-card rect cannot steal the hover.
    /// </para>
    /// Click / drag still forward to the card Button / ScrollRect when this pad
    /// has raycastTarget, so purchase and list scroll keep working.
    /// Presentation-only — no ECS writes. Paired with <see cref="ShipUpgradeTreePowerBarUI"/>.
    /// </summary>
    public class ShipPowerBarStatHoverRelay : MonoBehaviour,
        IPointerClickHandler,
        IInitializePotentialDragHandler,
        IBeginDragHandler,
        IDragHandler,
        IEndDragHandler
    {
        /// <summary>Live pads. The probe walks this once per frame — not 24 LateUpdates.</summary>
        static readonly List<ShipPowerBarStatHoverRelay> s_Live = new List<ShipPowerBarStatHoverRelay>(32);

        /// <summary>
        /// [UNITY] Domain Reload can be off, so a previous Play Mode would leave
        /// <see cref="s_MenuOpen"/> true and the next session's hidden warmup would
        /// treat power bars as hoverable. This runs before any scene object awakens.
        /// The old probe is a DontDestroyOnLoad object; drop it if it survived so
        /// we do not tick hover twice.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStaticsOnLoad()
        {
            s_MenuOpen = false;
            if (s_Probe != null)
            {
                Object.Destroy(s_Probe.gameObject);
                s_Probe = null;
            }

            s_Live.Clear();
        }

        /// <summary>One hidden runner. Created on first enable; destroyed with play mode.</summary>
        static Probe s_Probe;

        /// <summary>
        /// True only while the Orbit Menu overlay is on screen.
        /// Join warmup keeps the ship tree active so layout can measure, and closing
        /// the menu disables the dock canvas without disabling these pads. Neither
        /// of those may open STAT TELEMETRY. <see cref="MoonOrbitClientState.IsOrbitMenuVisible"/>
        /// is the wrong signal here — it has been false during a visible dock and true
        /// after the × button — so show/hide of the overlay sets this flag directly.
        /// </summary>
        static bool s_MenuOpen;

        /// <summary>Bar that owns the ten slot rects and the last painted breakdown.</summary>
        public ShipUpgradeTreePowerBarUI Owner;

        int _hoverSlot = -1;

        void OnEnable()
        {
            if (!s_Live.Contains(this))
                s_Live.Add(this);
            EnsureProbe();
        }

        void OnDisable()
        {
            s_Live.Remove(this);
            _hoverSlot = -1;
            ShipPowerBarStatTooltip.HideIfOwner(this);
        }

        /// <summary>
        /// Call when the Orbit Menu becomes visible. Recreates the LateUpdate probe and
        /// the STAT TELEMETRY overlay so a leftover Unity 6 canvas from the last dock
        /// cannot stay invisible. Also rebuilds every live tray rect.
        /// Arms hover. <see cref="NotifyMenuHidden"/> is the matching dismiss.
        /// </summary>
        public static void NotifyMenuShown()
        {
            // --- Fresh probe + overlay ---
            // [UNITY] HideAndDontSave / a disabled nested canvas survived the first
            // close and left second-open hover with pads but no painted card.
            // The flag is armed before the probe's next LateUpdate so the first
            // hover frame after open can paint the card.
            s_MenuOpen = true;
            if (s_Probe != null)
            {
                Object.Destroy(s_Probe.gameObject);
                s_Probe = null;
            }

            EnsureProbe();
            ShipPowerBarStatTooltip.RecreateOverlay();
            PurgeDead();
            ClearSlots();

            for (int i = 0; i < s_Live.Count; i++)
            {
                ShipPowerBarStatHoverRelay relay = s_Live[i];
                if (relay == null || relay.Owner == null)
                    continue;
                relay._hoverSlot = -1;
                relay.Owner.ForceRebuildHoverTray();
            }
        }

        /// <summary>
        /// Call when the Orbit Menu overlay is dismissed (×, Escape, or undock).
        /// Hides STAT TELEMETRY immediately. The probe will not open it again until
        /// <see cref="NotifyMenuShown"/>.
        /// </summary>
        public static void NotifyMenuHidden()
        {
            // --- Drop the card ---
            // [TITAN-ORBIT] The warmed dock stays active: we only turn its canvas off
            // and fade the CanvasGroup. These pads never get OnDisable, and their
            // last on-screen rects still contain the pointer. Without this gate the
            // rollover card (its own overlay, sort 260) stayed up over the match.
            s_MenuOpen = false;
            ClearSlots();
            ShipPowerBarStatTooltip.Hide();
        }

        /// <summary>
        /// Treat a click on the colourful bar as a click on the tree card / gear tile.
        /// [UNITY] Button.OnPointerClick is public — we call it so purchase still works.
        /// </summary>
        public void OnPointerClick(PointerEventData eventData)
        {
            Button button = GetComponentInParent<Button>();
            if (button != null && button.interactable)
            {
                button.OnPointerClick(eventData);
                return;
            }

            // The tree card's root Button is disarmed. The price chip and the
            // gear Action button sit beside the bar, not above this pad. Climb
            // to the card that owns those buttons and stop there so a miss
            // cannot press a different card in the list.
            Transform walk = transform.parent;
            for (int depth = 0; depth < 6 && walk != null; depth++)
            {
                Button[] buttons = walk.GetComponentsInChildren<Button>(false);
                if (buttons.Length == 0)
                {
                    walk = walk.parent;
                    continue;
                }

                for (int i = 0; i < buttons.Length; i++)
                {
                    Button candidate = buttons[i];
                    if (candidate == null || !candidate.interactable || !candidate.gameObject.activeInHierarchy)
                        continue;
                    candidate.OnPointerClick(eventData);
                    return;
                }

                return;
            }
        }

        /// <summary>Forwards potential-drag so a ScrollRect parent can still start a flick.</summary>
        public void OnInitializePotentialDrag(PointerEventData eventData)
        {
            Forward(eventData, ExecuteEvents.initializePotentialDrag);
        }

        /// <summary>Forwards begin-drag to a parent ScrollRect (tree / shop lists).</summary>
        public void OnBeginDrag(PointerEventData eventData)
        {
            Forward(eventData, ExecuteEvents.beginDragHandler);
        }

        /// <summary>Forwards drag so scrolling does not stick when the pointer started on the bar.</summary>
        public void OnDrag(PointerEventData eventData)
        {
            Forward(eventData, ExecuteEvents.dragHandler);
        }

        /// <summary>Forwards end-drag to the same parent that received begin-drag.</summary>
        public void OnEndDrag(PointerEventData eventData)
        {
            Forward(eventData, ExecuteEvents.endDragHandler);
        }

        /// <summary>
        /// One pointer sample for every live bar. Called from <see cref="Probe.LateUpdate"/>.
        /// Picks the closest visible tray under the cursor — not the first enabled bar.
        /// </summary>
        public static void TickAll()
        {
            // --- Menu closed or still warming up ---
            // [TITAN-ORBIT] Pads stay enabled after × (canvas off, objects on) so the
            // next land does not pay Activate on every card. Their world corners still
            // sit where the dock was. Hit-testing them re-opens STAT TELEMETRY over
            // the match. Hide once, then leave the card alone until the menu is shown.
            if (!s_MenuOpen)
            {
                if (ShipPowerBarStatTooltip.IsShowing || ShipPowerBarStatTooltip.ActiveSlot >= 0)
                    ShipPowerBarStatTooltip.Hide();
                return;
            }

            // --- Pointer vs tray ---
            // Inactive parents already drop us from s_Live via OnDisable.
            // [TITAN-ORBIT] First-in-list used to win. Warmup leftovers, GEAR tiles, and
            // a stale full-card track can all "contain" the same screen point. The player
            // then sees no card (wrong bar, off-screen tip) except on the rare frame
            // the real 16px tray was first. Closest visible tray wins instead.
            if (!TryReadPointerScreen(out Vector2 screen))
            {
                ShipPowerBarStatTooltip.Hide();
                ClearSlots();
                return;
            }

            ShipPowerBarStatHoverRelay hit = null;
            int slot = -1;
            float bestArea = float.MaxValue;
            float bestDist = float.MaxValue;
            for (int i = 0; i < s_Live.Count; i++)
            {
                ShipPowerBarStatHoverRelay relay = s_Live[i];
                if (relay == null || !relay.isActiveAndEnabled || relay.Owner == null)
                    continue;
                if (!relay.gameObject.activeInHierarchy)
                    continue;
                if (!IsShownForHover(relay.transform))
                    continue;

                UnityEngine.Camera cam = EventCameraFor(relay.transform);
                if (!relay.Owner.TryHitSlot(screen, cam, out int picked, out float area, out float dist))
                    continue;

                // Closest tray center = the bar under the cursor. A leftover full-card
                // rect loses to the 16px track. Same distance: smaller tray (MEGA vs L6).
                bool better = dist + 0.5f < bestDist
                    || (Mathf.Abs(dist - bestDist) <= 0.5f && area < bestArea);
                if (!better)
                    continue;

                bestArea = area;
                bestDist = dist;
                hit = relay;
                slot = picked;
            }

            if (hit == null)
            {
                ShipPowerBarStatTooltip.Hide();
                ClearSlots();
                return;
            }

            for (int i = 0; i < s_Live.Count; i++)
            {
                if (s_Live[i] != null && s_Live[i] != hit)
                    s_Live[i]._hoverSlot = -1;
            }

            // --- Zero gear lanes ---
            // [TITAN-ORBIT] A dim gear slot (this part adds nothing to that stat)
            // still sits under the pointer. It must own the hit so a hull bar
            // behind it cannot pop a card, and it must not open STAT TELEMETRY.
            // Once the card is already hidden, later frames on the same empty
            // lane do nothing.
            if (!hit.Owner.SlotAcceptsStatHover(slot))
            {
                bool alreadyQuiet = slot == hit._hoverSlot && ShipPowerBarStatTooltip.ActiveSlot < 0;
                hit._hoverSlot = slot;
                if (!alreadyQuiet)
                    ShipPowerBarStatTooltip.Hide();
                return;
            }

            // Same lane as last frame. Skip the text rebuild — unless the card was
            // faded out from under us (HUD suppressor used to zero this overlay).
            // A stale ActiveSlot with alpha 0 looked like hover was dead until the
            // pointer moved to a different lane.
            if (slot == hit._hoverSlot && ShipPowerBarStatTooltip.ActiveSlot == slot
                && ReferenceEquals(ShipPowerBarStatTooltip.ActiveOwner, hit)
                && ShipPowerBarStatTooltip.IsShowing)
                return;

            hit._hoverSlot = slot;
            hit.Owner.ShowStatTooltip(slot);
        }

        /// <summary>
        /// False when a parent CanvasGroup has faded this bar out (hidden warmup,
        /// concealed dock). Those leftover rects must not steal the hover.
        /// </summary>
        /// <param name="t">Hover pad or bar transform.</param>
        /// <returns>True when the player can see this hierarchy.</returns>
        static bool IsShownForHover(Transform t)
        {
            if (t == null)
                return false;

            // --- Walk CanvasGroups ---
            // [UNITY] Alpha multiplies down the chain unless ignoreParentGroups is on.
            // Join warmup keeps the 24-node tree active at alpha 0 so layout can
            // measure — those trays still have world rects over the loading screen.
            float alpha = 1f;
            Transform walk = t;
            while (walk != null)
            {
                // [UNITY] GetComponent on a miss builds an error string in the Editor.
                // This walk runs for every power bar every frame the orbit menu is up,
                // and that string was ~170KB plus a later GC pause. TryGetComponent does not.
                // [UNITY] Closing the Orbit Menu sets this nested canvas off and leaves
                // the GameObjects active. World corners stay on the last screen rect.
                // Alpha can also be 0; either one means the player cannot see the bar.
                if (walk.TryGetComponent(out Canvas canvas) && !canvas.enabled)
                    return false;

                if (walk.TryGetComponent(out CanvasGroup group))
                {
                    if (group.ignoreParentGroups)
                        alpha = group.alpha;
                    else
                        alpha *= group.alpha;
                    if (alpha < 0.01f)
                        return false;
                }

                walk = walk.parent;
            }

            return true;
        }

        /// <summary>Screen-space camera for Overlay (null) vs Camera-space canvases.</summary>
        static UnityEngine.Camera EventCameraFor(Transform t)
        {
            Canvas canvas = t != null ? t.GetComponentInParent<Canvas>() : null;
            if (canvas == null)
                return null;
            if (canvas.rootCanvas != null)
                canvas = canvas.rootCanvas;
            return canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
        }

        /// <summary>Mouse (or primary touch) in screen pixels. False when there is no pointer.</summary>
        static bool TryReadPointerScreen(out Vector2 screen)
        {
#if ENABLE_INPUT_SYSTEM
            if (Mouse.current != null)
            {
                screen = Mouse.current.position.ReadValue();
                return float.IsFinite(screen.x) && float.IsFinite(screen.y);
            }

            if (Touchscreen.current != null && Touchscreen.current.primaryTouch.press.isPressed)
            {
                screen = Touchscreen.current.primaryTouch.position.ReadValue();
                return float.IsFinite(screen.x) && float.IsFinite(screen.y);
            }

            screen = new Vector2(-1f, -1f);
            return false;
#else
            screen = UnityEngine.Input.mousePosition;
            return float.IsFinite(screen.x) && float.IsFinite(screen.y);
#endif
        }

        static void ClearSlots()
        {
            for (int i = 0; i < s_Live.Count; i++)
            {
                if (s_Live[i] != null)
                    s_Live[i]._hoverSlot = -1;
            }
        }

        /// <summary>Drops Unity fake-nulls left after a hide/destroy so the next open does not walk ghosts.</summary>
        static void PurgeDead()
        {
            for (int i = s_Live.Count - 1; i >= 0; i--)
            {
                if (s_Live[i] == null)
                    s_Live.RemoveAt(i);
            }
        }

        static void EnsureProbe()
        {
            // [UNITY] Destroyed objects compare as null. Do not use HideAndDontSave —
            // that flag let the runner vanish after the first Orbit Menu close.
            if (s_Probe != null)
                return;
            var go = new GameObject("ShipPowerBarHoverProbe");
            Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideInHierarchy;
            s_Probe = go.AddComponent<Probe>();
        }

        /// <summary>
        /// Re-raises a pointer event on the first parent that implements
        /// <typeparamref name="T"/> (usually ScrollRect). Skips this GameObject
        /// so we do not recurse into ourselves.
        /// </summary>
        void Forward<T>(PointerEventData eventData, ExecuteEvents.EventFunction<T> functor)
            where T : IEventSystemHandler
        {
            if (transform.parent == null)
                return;
            ExecuteEvents.ExecuteHierarchy(transform.parent.gameObject, eventData, functor);
        }

        /// <summary>Hidden runner — one LateUpdate for every power-bar pad.</summary>
        sealed class Probe : MonoBehaviour
        {
            void LateUpdate()
            {
                TickAll();
            }
        }
    }
}
