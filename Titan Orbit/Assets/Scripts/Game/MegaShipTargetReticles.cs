using System.Collections.Generic;
using TitanOrbit.ECS;
using Unity.Entities;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.Game
{
    /// <summary>
    /// One small reticle per titan gun, sitting on the target that gun auto-locked while
    /// the local player holds Shift. Each one flies out of the mouse cursor, glides to a new
    /// target in <see cref="ReticleGlide.Seconds"/>, and slides back under the cursor when
    /// its gun has nothing to shoot. Guns that share a target share a spot.
    /// <para>
    /// Presentation only. Targets come from the ghosted
    /// <see cref="MegaShipGunnerSlotElement"/> the server's <see cref="MegaShipAutoFireSystem"/>
    /// writes, the same data the turret meshes look at. Driven by
    /// <see cref="GameplayCursorController"/>, which decides when to show them.
    /// </para>
    /// Runs after the camera (67001) and the ship proxies (66000), so a reticle does not
    /// trail its target by a frame.
    /// </summary>
    [DefaultExecutionOrder(67046)]
    public sealed class MegaShipTargetReticles : MonoBehaviour
    {
        /// <summary>On-screen size in overlay pixels. The mouse reticle is 40.</summary>
        const float SizePixels = 30f;

        /// <summary>
        /// How long a reticle waits on a lost target. Covers a dropped snapshot, and lets
        /// it glide straight to the next target after a kill instead of turning for home first.
        /// </summary>
        const float LostHoldSeconds = 0.15f;

        /// <summary>
        /// A lock point that moves further than this in one frame is another target.
        /// Pads and the moon of one planet share an entity, so the entity cannot tell.
        /// </summary>
        const float RetargetJumpWorld = 1.5f;

        /// <summary>
        /// Rocks, pads and moons are followed from ghosted points rounded to 0.1 units.
        /// This evens out those steps. Ships use their drawn pose and need none.
        /// </summary>
        const float PointSmoothSeconds = 0.05f;

        /// <summary>Under the overlay HUD canvases, above the world.</summary>
        const int SortingOrder = -10;

        /// <summary>Amber, so a gun's lock never reads as the ice-cyan mouse reticle.</summary>
        static readonly Color LockColor = new Color(1f, 0.74f, 0.28f, 1f);

        enum Phase : byte
        {
            Hidden = 0,
            OnTarget = 1,
            Returning = 2,
        }

        sealed class Reticle
        {
            public RectTransform Root;
            public Image Shadow;
            public Image Icon;
            public Phase Phase;
            public ReticleGlide Glide;
            /// <summary>Lock point in display space.</summary>
            public Vector3 World;
            public Entity Target;
            /// <summary>Ghost id when the target is a ship, otherwise 0.</summary>
            public int ShipGhostId;
            /// <summary>Last time the gun had a live lock.</summary>
            public float LastLockAt;
        }

        readonly List<Reticle> _reticles = new List<Reticle>(32);

        Sprite _sprite;
        Canvas _canvas;
        UnityEngine.Camera _camera;

        bool _shown;
        bool _hasHome;
        Vector2 _home;
        bool _anyVisible;

        // Guns usually share targets, and each lookup walks every nearby body.
        int _lookupFrame = -1;
        float _lookupX;
        float _lookupZ;
        bool _lookupFound;
        Entity _lookupEntity;

        /// <summary>Reticle art. Null (never loaded) keeps the reticles off.</summary>
        public void SetSprite(Sprite sprite) => _sprite = sprite;

        /// <summary>Called every frame, before this component's LateUpdate.</summary>
        /// <param name="shown">The local titan is auto-targeting.</param>
        /// <param name="hasHome">False on touch, where the reticles leave from the ship.</param>
        /// <param name="home">Mouse cursor in screen pixels.</param>
        public void SetShown(bool shown, bool hasHome, Vector2 home)
        {
            _shown = shown;
            _hasHome = hasHome;
            _home = home;
        }

        void LateUpdate()
        {
            if (!_shown || _sprite == null || !TryStepAll())
                HideAll();
        }

        void OnDisable() => HideAll();

        /// <summary>Poses every reticle. False when there is no local titan to read.</summary>
        bool TryStepAll()
        {
            if (ClientJoinSettleCache.ShouldSkipShipEntityQueries)
                return false;

            if (_camera == null)
                _camera = UnityEngine.Camera.main;
            if (_camera == null)
                return false;

            var world = EcsGameBridge.GetVisualizationWorld();
            if (world == null || !world.IsCreated)
                return false;

            var em = world.EntityManager;
            if (!TryGetLocalTitan(em, out MegaShipWeaponVisualBinding titan))
                return false;

            Entity ship = titan.ShipEntity;
            var gunners = em.GetBuffer<MegaShipGunnerSlotElement>(ship);
            var mounts = em.GetBuffer<ShipWeaponMountElement>(ship);
            // Overlay the arsenal click so a muted gun drops its reticle this frame.
            var ghostArm = ShipWeaponArmState.Resolve(em, ship);
            var arm = WeaponArmSelection.Overlay(in ghostArm, mounts);

            Vector3 shipPos = titan.transform.position;
            Vector2 home = _hasHome ? _home : (Vector2)_camera.WorldToScreenPoint(shipPos);
            float now = Time.unscaledTime;

            int count = Mathf.Min(mounts.Length, gunners.Length);
            for (int m = 0; m < count; m++)
            {
                var slot = gunners[m];
                bool armed = ShipWeaponArmState.IsArmed(in arm, m);
                Entity target = Entity.Null;
                int shipGhostId = 0;
                Vector3 point = default;
                bool locked = armed
                    && TryGetLockPoint(em, in slot, shipPos, out target, out shipGhostId, out point);

                Reticle reticle = GetOrCreate(m);
                if (locked)
                    Follow(reticle, target, shipGhostId, point, home, now);
                else
                    Lose(reticle, armed, shipPos, now);
                Draw(reticle, home, now);
            }

            for (int m = count; m < _reticles.Count; m++)
                Hide(_reticles[m]);
            return true;
        }

        /// <summary>The local player's living titan and its drawn hull.</summary>
        static bool TryGetLocalTitan(EntityManager em, out MegaShipWeaponVisualBinding titan)
        {
            titan = null;
            var live = MegaShipWeaponVisualBinding.Live;
            for (int i = 0; i < live.Count; i++)
            {
                var binding = live[i];
                if (binding == null)
                    continue;
                Entity ship = binding.ShipEntity;
                if (!em.Exists(ship)
                    || !em.HasComponent<LocalPlayerShipTag>(ship)
                    || !em.HasComponent<MegaShipState>(ship)
                    || !em.GetComponentData<MegaShipState>(ship).IsMega
                    || !em.HasComponent<ShipState>(ship)
                    || em.GetComponentData<ShipState>(ship).IsDead
                    || !em.HasBuffer<MegaShipGunnerSlotElement>(ship)
                    || !em.HasBuffer<ShipWeaponMountElement>(ship))
                    continue;

                titan = binding;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Where this gun's live lock is drawn, tiled next to the ship on the toroidal map.
        /// Ships use their drawn pose. Rocks, pads and moons use the ghosted lock point.
        /// </summary>
        bool TryGetLockPoint(
            EntityManager em,
            in MegaShipGunnerSlotElement slot,
            Vector3 shipPos,
            out Entity target,
            out int shipGhostId,
            out Vector3 point)
        {
            target = Entity.Null;
            shipGhostId = 0;
            point = shipPos;
            if (!MegaShipWeaponAim.IsTrackingAim(in slot))
                return false;

            int ghostId = slot.TargetGhostId;
            if (ghostId == 0)
            {
                // Also rejects the bare cursor point these slots hold until the server
                // answers the Shift press.
                if (!TryFindBodyAt(em, slot.AimWorldX, slot.AimWorldZ, out target))
                    return false;
            }
            else if (MegaShipWeaponVisualTargets.TryGetEntity(ghostId, out target))
            {
                if (!MegaShipWeaponVisualTargets.IsLiveVisualTarget(em, target))
                    return false;
                if (em.HasComponent<ShipState>(target)
                    && MegaShipWeaponVisualTargets.TryGetDisplayPos(ghostId, shipPos, out point))
                {
                    shipGhostId = ghostId;
                    return true;
                }
            }

            return MegaShipWeaponVisualTargets.TryGetTiledPoint(
                slot.AimWorldX, slot.AimWorldZ, shipPos, out point);
        }

        /// <summary>Living rock, pad or moon at a lock point. Remembers the last answer this frame.</summary>
        bool TryFindBodyAt(EntityManager em, float x, float z, out Entity body)
        {
            if (_lookupFrame != Time.frameCount || _lookupX != x || _lookupZ != z)
            {
                _lookupFrame = Time.frameCount;
                _lookupX = x;
                _lookupZ = z;
                _lookupFound = MegaShipWeaponVisualTargets.TryGetLockEntity(
                    em, 0, x, z, out _lookupEntity);
            }

            body = _lookupEntity;
            return _lookupFound;
        }

        /// <summary>Puts a reticle on its gun's lock, and starts a glide when that lock is new.</summary>
        static void Follow(
            Reticle reticle,
            Entity target,
            int shipGhostId,
            Vector3 point,
            Vector2 home,
            float now)
        {
            if (reticle.Phase == Phase.Hidden)
                reticle.Glide.Place(home);

            bool retarget = reticle.Phase != Phase.OnTarget
                || reticle.Target != target
                || reticle.ShipGhostId != shipGhostId
                || (shipGhostId == 0
                    && (point - reticle.World).sqrMagnitude > RetargetJumpWorld * RetargetJumpWorld);
            if (retarget)
                reticle.Glide.Begin(now);

            reticle.World = retarget || shipGhostId != 0
                ? point
                : Vector3.Lerp(
                    reticle.World, point, 1f - Mathf.Exp(-Time.unscaledDeltaTime / PointSmoothSeconds));
            reticle.Target = target;
            reticle.ShipGhostId = shipGhostId;
            reticle.LastLockAt = now;
            reticle.Phase = Phase.OnTarget;
        }

        /// <summary>Waits a moment on a lost target, then sends the reticle back to the cursor.</summary>
        static void Lose(Reticle reticle, bool armed, Vector3 shipPos, float now)
        {
            if (reticle.Phase != Phase.OnTarget)
                return;

            if (armed && now - reticle.LastLockAt <= LostHoldSeconds)
            {
                // Keep up with a moving ship through a dropped snapshot.
                if (reticle.ShipGhostId != 0
                    && MegaShipWeaponVisualTargets.TryGetDisplayPos(
                        reticle.ShipGhostId, shipPos, out Vector3 point))
                    reticle.World = point;
                return;
            }

            reticle.Phase = Phase.Returning;
            reticle.Glide.Begin(now);
        }

        void Draw(Reticle reticle, Vector2 home, float now)
        {
            if (reticle.Phase == Phase.Hidden)
                return;

            Vector2 goal = home;
            bool inView = true;
            if (reticle.Phase == Phase.OnTarget)
            {
                Vector3 screen = _camera.WorldToScreenPoint(reticle.World);
                inView = screen.z > 0f;
                if (inView)
                    goal = screen;
            }

            bool arrived = reticle.Glide.Step(goal, now);
            if (arrived && reticle.Phase == Phase.Returning)
            {
                Hide(reticle);
                return;
            }

            reticle.Root.position = reticle.Glide.Position;
            if (reticle.Root.gameObject.activeSelf != inView)
                reticle.Root.gameObject.SetActive(inView);
            _anyVisible = true;
        }

        static void Hide(Reticle reticle)
        {
            reticle.Phase = Phase.Hidden;
            reticle.Target = Entity.Null;
            reticle.ShipGhostId = 0;
            if (reticle.Root != null && reticle.Root.gameObject.activeSelf)
                reticle.Root.gameObject.SetActive(false);
        }

        void HideAll()
        {
            if (!_anyVisible)
                return;
            for (int i = 0; i < _reticles.Count; i++)
                Hide(_reticles[i]);
            _anyVisible = false;
        }

        Reticle GetOrCreate(int mountIndex)
        {
            EnsureCanvas();
            while (_reticles.Count <= mountIndex)
            {
                var go = new GameObject("GunTarget" + _reticles.Count);
                go.transform.SetParent(_canvas.transform, false);
                var root = go.AddComponent<RectTransform>();
                root.anchorMin = Vector2.zero;
                root.anchorMax = Vector2.zero;
                root.pivot = new Vector2(0.5f, 0.5f);
                root.sizeDelta = new Vector2(SizePixels, SizePixels);

                var reticle = new Reticle
                {
                    Root = root,
                    Shadow = GameplayCursorController.CreateLayer(
                        root, "Shadow", SizePixels + 2f, GameplayCursorController.ShadowColor),
                    Icon = GameplayCursorController.CreateLayer(
                        root, "Icon", SizePixels, LockColor),
                };
                reticle.Shadow.sprite = _sprite;
                reticle.Icon.sprite = _sprite;
                go.SetActive(false);
                _reticles.Add(reticle);
            }

            return _reticles[mountIndex];
        }

        /// <summary>Own overlay canvas: under the overlay HUD, and no pixel snapping on moving targets.</summary>
        void EnsureCanvas()
        {
            if (_canvas != null)
                return;

            var go = new GameObject("GunTargetCanvas");
            go.transform.SetParent(transform, false);
            _canvas = go.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = SortingOrder;
        }
    }
}
