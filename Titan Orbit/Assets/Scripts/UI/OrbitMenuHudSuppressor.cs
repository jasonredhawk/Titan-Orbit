using System.Collections.Generic;
using TitanOrbit.Core;
using TitanOrbit.Game;
using UnityEngine;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Hides gameplay HUD canvases while the moon Orbit Menu overlay is on screen.
    /// [TITAN-ORBIT] Closing the menu with × (still docked) must restore HUD — we follow
    /// <see cref="OrbitStationUI.IsMoonDockMenuOpen"/>, not a sticky "is docked" flag.
    /// </summary>
    public class OrbitMenuHudSuppressor : MonoBehaviour
    {
        struct HiddenUiState
        {
            public CanvasGroup Group;
            public bool AddedGroup;
            public float Alpha;
            public bool Interactable;
            public bool BlocksRaycasts;
        }

        readonly List<HiddenUiState> _hidden = new List<HiddenUiState>();
        bool _isHiding;

        /// <summary>
        /// The one suppressor created after the scene loads. The map calls
        /// <see cref="ApplyNow"/> on the M key so the HUD fade happens in that
        /// same frame, not on the next <see cref="LateUpdate"/>.
        /// </summary>
        static OrbitMenuHudSuppressor s_Instance;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureExists()
        {
            if (FindFirstObjectByType<OrbitMenuHudSuppressor>() != null)
                return;

            var go = new GameObject(nameof(OrbitMenuHudSuppressor));
            DontDestroyOnLoad(go);
            go.AddComponent<OrbitMenuHudSuppressor>();
        }

        void OnEnable() => s_Instance = this;

        void LateUpdate() => SyncToMenu(destroyAddedGroupsImmediately: false);

        void OnDisable()
        {
            if (s_Instance == this)
                s_Instance = null;
            RestoreGameplayHud(destroyAddedGroupsImmediately: false);
        }

        /// <summary>
        /// Applies the Orbit Menu hide or restore immediately.
        /// <see cref="MinimapController"/> calls this when M swaps the menu for the
        /// full map. Waiting for <see cref="LateUpdate"/> left the map expanded
        /// under a canvas that was still alpha 0, so the player saw nothing.
        /// </summary>
        /// <param name="destroyAddedGroupsImmediately">
        /// True on the swap-to-map press. <c>Destroy</c> waits until end of frame,
        /// and the map then finds that doomed <see cref="CanvasGroup"/> and reuses
        /// it — the group vanishes and the HUD pops back over the map. Immediate
        /// destroy lets the map add a fresh group in this same press.
        /// </param>
        public static void ApplyNow(bool destroyAddedGroupsImmediately)
        {
            if (s_Instance == null)
                s_Instance = FindFirstObjectByType<OrbitMenuHudSuppressor>();
            if (s_Instance == null)
                return;

            s_Instance.SyncToMenu(destroyAddedGroupsImmediately);
        }

        /// <summary>
        /// Hides gameplay HUD while the Orbit Menu overlay is on screen, and
        /// restores it the moment that overlay closes. No-op when the flag has
        /// not changed, so a per-frame call is cheap.
        /// </summary>
        /// <param name="destroyAddedGroupsImmediately">
        /// See <see cref="ApplyNow"/>. False for the normal end-of-frame path.
        /// </param>
        void SyncToMenu(bool destroyAddedGroupsImmediately)
        {
            // --- Toggle hide when the Orbit Menu overlay is actually on screen ---
            // [TITAN-ORBIT] Prefer the visual dock flag. Closing × while still on the moon
            // hides the overlay but the ship stays docked — gameplay HUD must return.
            bool shouldHide = OrbitStationUI.Instance != null
                ? OrbitStationUI.Instance.IsMoonDockMenuOpen
                : MoonOrbitClientState.IsOrbitMenuVisible;
            if (shouldHide == _isHiding)
                return;

            _isHiding = shouldHide;
            if (shouldHide)
                HideGameplayHud();
            else
                RestoreGameplayHud(destroyAddedGroupsImmediately);
        }

        /// <summary>
        /// Alpha-zeros gameplay canvases so the Orbit Menu reads as the only HUD.
        /// Skips rocket/brakes/fire-type HUDs (they hide themselves) and the Escape command overlay.
        /// </summary>
        void HideGameplayHud()
        {
            // --- Alpha-zero all gameplay canvases except orbit station ---
            RestoreGameplayHud(destroyAddedGroupsImmediately: false);

            Transform keepA = OrbitStationUI.Instance != null
                ? OrbitStationUI.Instance.transform
                : null;
            Transform keepB = MoonOrbitStationUI.Instance != null
                ? MoonOrbitStationUI.Instance.transform
                : null;

            var canvases = FindObjectsByType<Canvas>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < canvases.Length; i++)
            {
                var canvas = canvases[i];
                if (canvas == null)
                    continue;

                // Rocket / brakes / fire-type HUDs hide their own panels — do not alpha-zero a shared parent canvas.
                if (canvas.GetComponent<RocketLoadoutHUD>() != null)
                    continue;
                if (canvas.GetComponent<SpaceBrakesHUD>() != null)
                    continue;
                if (canvas.GetComponent<BulletTypeHUD>() != null)
                    continue;
                // Escape command card must stay visible while the Orbit Menu is also up.
                if (canvas.GetComponentInParent<InGameEscapeMenuController>() != null)
                    continue;

                // STAT TELEMETRY is its own overlay, not gameplay HUD. Folding it into
                // this hide list saved whatever alpha it had on open (often 1, if the
                // pointer was already on a power bar) and restored that alpha when the
                // menu closed — the rollover card stayed up over the match.
                if (ShipPowerBarStatTooltip.OverlayCanvas != null
                    && canvas == ShipPowerBarStatTooltip.OverlayCanvas)
                    continue;

                if (ShouldKeepOrbitCanvas(canvas.transform, keepA, keepB))
                    continue;

                if (keepA != null && keepA.IsChildOf(canvas.transform))
                {
                    HideCanvasSiblingsExcept(canvas.transform, keepA, _hidden);
                    continue;
                }

                if (keepB != null && keepB.IsChildOf(canvas.transform))
                {
                    HideCanvasSiblingsExcept(canvas.transform, keepB, _hidden);
                    continue;
                }

                PushCanvasGroupHide(canvas.gameObject, _hidden);
            }
        }

        /// <summary>True when this canvas is the orbit menu (or nested under it).</summary>
        static bool ShouldKeepOrbitCanvas(Transform canvasTransform, Transform keepA, Transform keepB)
        {
            if (keepA != null && canvasTransform.IsChildOf(keepA))
                return true;
            if (keepB != null && canvasTransform.IsChildOf(keepB))
                return true;
            return false;
        }

        static void HideCanvasSiblingsExcept(Transform canvasTransform, Transform keepVisible, List<HiddenUiState> hidden)
        {
            for (int i = 0; i < canvasTransform.childCount; i++)
            {
                Transform child = canvasTransform.GetChild(i);
                if (child == keepVisible || child.IsChildOf(keepVisible))
                    continue;

                PushCanvasGroupHide(child.gameObject, hidden);
            }
        }

        static void PushCanvasGroupHide(GameObject root, List<HiddenUiState> hidden)
        {
            if (root == null)
                return;

            var group = root.GetComponent<CanvasGroup>();
            bool added = group == null;
            if (group == null)
                group = root.AddComponent<CanvasGroup>();

            hidden.Add(new HiddenUiState
            {
                Group = group,
                AddedGroup = added,
                Alpha = group.alpha,
                Interactable = group.interactable,
                BlocksRaycasts = group.blocksRaycasts,
            });

            group.alpha = 0f;
            group.interactable = false;
            group.blocksRaycasts = false;
        }

        /// <summary>
        /// Puts every faded canvas back to the alpha it had before the Orbit Menu
        /// opened, then forgets the list. Groups this script added are removed so
        /// we do not leave invisible raycast blockers on HUD objects.
        /// </summary>
        /// <param name="destroyAddedGroupsImmediately">
        /// True when the map is about to expand in this same frame and must not
        /// inherit a <see cref="CanvasGroup"/> that <c>Destroy</c> will delete later.
        /// </param>
        void RestoreGameplayHud(bool destroyAddedGroupsImmediately)
        {
            // --- Restore saved CanvasGroup state ---
            for (int i = 0; i < _hidden.Count; i++)
            {
                HiddenUiState state = _hidden[i];
                if (state.Group == null)
                    continue;

                state.Group.alpha = state.Alpha;
                state.Group.interactable = state.Interactable;
                state.Group.blocksRaycasts = state.BlocksRaycasts;
                if (!state.AddedGroup)
                    continue;

                // Destroy waits until end of frame. The map swap needs the
                // component gone before it calls GetComponent on this object.
                if (destroyAddedGroupsImmediately)
                    DestroyImmediate(state.Group);
                else
                    Destroy(state.Group);
            }

            _hidden.Clear();
        }
    }
}
