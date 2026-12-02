using System;
using TitanOrbit.Simulation;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;

namespace TitanOrbit.Game
{
    /// <summary>
    /// [HYBRID] Runtime-created world-space popup: parks on the target, billboards to camera,
    /// pops on each accumulate, and fades only after the streak window expires.
    /// Layout and motion come from <see cref="FloatingText"/>. Cosmetic only.
    /// <para>
    /// Execution order 67050: after <see cref="EcsWorldVisualizer"/> (66000) and
    /// <see cref="CameraFollowEcs"/> (67001) so ship-follow popups (gem pickup) stay locked
    /// to the same presentation pose the camera used this frame.
    /// </para>
    /// </summary>
    [DefaultExecutionOrder(67050)]
    public class FloatingCountPopup : MonoBehaviour
    {
        const int TextSortingOrder = 5001;
        const int IconSortingOrder = 5000;
        static readonly int RenderQueueOverlay = (int)RenderQueue.Overlay;

        const float PopDuration = 0.15f;
        const float PopPeakScale = 1.35f;
        const float FadeInDuration = 0.08f;
        const float FadeRiseSpeed = 1.15f;

        /// <summary>Gap past the hull edge so ship numbers sit aft of the nose.</summary>
        const float ShipAftPad = 0.85f;

        /// <summary>
        /// Low play-plane height. A tall world-Y lift pulls top-down text back over the hull.
        /// </summary>
        const float LocalShipPopupHeight = 0.4f;

        /// <summary>Extra screen-up gap so a kill line sits just above the hull, not through it.</summary>
        const float KillCreditAboveShipGap = 0.7f;
        const float LocalShipTextClearanceMin = 0.45f;
        const float LocalShipTextClearanceMax = 2.4f;

        enum Phase
        {
            Hot = 0,
            Fading = 1,
        }

        TMP_Text tmpText;
        SpriteRenderer iconRenderer;

        Color baseColor = Color.white;
        float elapsed;
        float fadeDuration;
        float lockedY;
        Transform followAnchor;
        Vector3 followWorldOffset;
        int stackLane;
        float stackSpacing;
        Vector3 worldMotionOffset;
        bool _materialReady;
        Camera _cachedCamera;
        Phase _phase;
        float _popElapsed = 99f;
        float _iconScale = 2f;
        float _iconLeftPadding = 8f;
        float _baseWorldScale = 0.155f;
        float _extraHeight = 8f;
        float _shipExtraHeight = 2f;
        Vector3 _worldOffset;
        float _hotAge;
        float _fontSize = 32f;
        float _baseIconScale = 2f;
        float _textLeft;
        float _textRight;
        float _bodyRadius;
        float _cachedTargetHeight;
        float _cachedHullLift;
        bool _hasCachedHullLift;
        Vector3 _lockedWorldPos;
        bool _hasLockedWorldPos;
        bool _clearShipHull;
        /// <summary>Kill lines sit on the hull pivot. Damage numbers stay aft of the nose.</summary>
        bool _pinToAnchorCenter;
        /// <summary>1 for damage numbers. Kill lines use a larger multiple.</summary>
        float _worldScaleMul = 1f;
        bool _layoutDirty;
        bool _iconMaterialReady;
        string _cachedMessage;
        float _cachedAlpha = -1f;
        float _cachedZoom = -1f;
        bool _popScaleSettled;
        Sprite _cachedIcon;

        public Action<FloatingCountPopup> OnFinished;
        public bool IsHot => _phase == Phase.Hot;

        void EnsureTextAndIcon()
        {
            if (tmpText == null)
            {
                Transform textT = transform.Find("Text");
                GameObject textGo = textT != null ? textT.gameObject : new GameObject("Text");
                if (textT == null)
                    textGo.transform.SetParent(transform, false);

                var text3d = textGo.GetComponent<TextMeshPro>();
                if (text3d == null)
                    text3d = textGo.AddComponent<TextMeshPro>();
                tmpText = text3d;
            }

            if (iconRenderer == null)
            {
                Transform iconT = transform.Find("Icon");
                GameObject iconGo = iconT != null ? iconT.gameObject : new GameObject("Icon");
                if (iconT == null)
                    iconGo.transform.SetParent(transform, false);

                iconRenderer = iconGo.GetComponent<SpriteRenderer>();
                if (iconRenderer == null)
                    iconRenderer = iconGo.AddComponent<SpriteRenderer>();
            }
        }

        public void Initialize(
            string message,
            Sprite iconSprite,
            Color color,
            TMP_FontAsset font,
            FloatingText settings,
            Transform followAnchor,
            Vector3 followWorldOffset,
            int stackLane,
            float stackSpacing,
            float bodyRadius = 0f,
            bool clearShipHull = false,
            float magnitude = 1f)
        {
            ApplySettings(settings);
            ApplyMagnitudeScale(magnitude);
            _hasLockedWorldPos = false;
            _cachedTargetHeight = 0f;
            _cachedHullLift = 0f;
            _hasCachedHullLift = false;
            _cachedMessage = null;
            _cachedAlpha = -1f;
            _cachedZoom = -1f;
            _cachedIcon = null;
            _popScaleSettled = false;
            _layoutDirty = true;
            _clearShipHull = clearShipHull;
            _pinToAnchorCenter = false;
            _worldScaleMul = 1f;
            SetFollow(followAnchor, followWorldOffset, stackLane, stackSpacing, bodyRadius);
            worldMotionOffset = Vector3.zero;
            EnsureTextAndIcon();

            if (tmpText == null)
            {
                Debug.LogWarning("FloatingCountPopup: TMP_Text missing; cannot initialize popup text.");
                Finish();
                return;
            }

            if (_cachedCamera == null)
                _cachedCamera = Camera.main;

            elapsed = 0f;
            fadeDuration = 0f;
            _hotAge = 0f;
            _phase = Phase.Hot;
            PlayPop();

            if (followAnchor == null)
            {
                Vector3 initPos = transform.position + _worldOffset;
                lockedY = initPos.y;
                initPos.y = LiftAboveLocalShipIfOverlapping(initPos);
                transform.position = initPos;
                _lockedWorldPos = initPos;
                _hasLockedWorldPos = true;
            }
            else
            {
                ApplyFollowPosition();
                RememberFollowPose();
            }

            baseColor = color;
            ApplyMessage(message, font, _fontSize);

            if (!_materialReady)
            {
                ApplyReadableTextMaterial(tmpText);
                _materialReady = true;
            }

            ApplyIcon(iconSprite, 0f);
            ApplyZoomScale();
            ApplyPopScale();
            ApplyAlpha(0f);
        }

        public void Refresh(
            string message,
            Color color,
            Transform followAnchor,
            Vector3 followWorldOffset,
            int stackLane,
            float stackSpacing,
            Sprite iconSprite = null,
            float bodyRadius = -1f,
            bool clearShipHull = false,
            bool replayPop = true,
            float magnitude = -1f)
        {
            _clearShipHull = clearShipHull;
            bool fontChanged = magnitude >= 0f && ApplyMagnitudeScale(magnitude);
            SetFollow(followAnchor, followWorldOffset, stackLane, stackSpacing, bodyRadius);
            worldMotionOffset = Vector3.zero;
            _phase = Phase.Hot;
            elapsed = 0f;
            fadeDuration = 0f;
            _hotAge = 0f;
            baseColor = color;
            _cachedAlpha = -1f;
            if (replayPop)
            {
                PlayPop();
                _popScaleSettled = false;
            }

            ApplyMessageIfChanged(message, forceMesh: fontChanged);

            if (iconSprite != null)
                ApplyIcon(iconSprite, 1f);
            else if (_layoutDirty)
                LayoutCenteredGroup();

            if (followAnchor == null)
            {
                Vector3 pos = transform.position;
                if (!_hasLockedWorldPos)
                    lockedY = pos.y;
                pos.y = LiftAboveLocalShipIfOverlapping(new Vector3(pos.x, lockedY, pos.z));
                transform.position = pos;
                _lockedWorldPos = pos;
                _hasLockedWorldPos = true;
            }
            else
            {
                ApplyFollowPosition();
                RememberFollowPose();
            }

            ApplyAlpha(1f);
        }

        void ApplySettings(FloatingText settings)
        {
            if (settings == null)
                return;

            _fontSize = settings.FontSize;
            _baseIconScale = settings.IconScale;
            _iconScale = _baseIconScale;
            _iconLeftPadding = settings.IconLeftPadding;
            _extraHeight = settings.ExtraHeight;
            _shipExtraHeight = settings.ShipExtraHeight;
            _worldOffset = settings.worldOffset;
            _baseWorldScale = BodyCollisionMath.ShipPresentationScale;
        }

        void PullLiveSettings()
        {
            var manager = WorldFloatingCountManager.Instance;
            if (manager != null)
                ApplySettings(manager.Settings);
        }

        void SetFollow(Transform anchor, Vector3 worldOffset, int lane, float spacing, float bodyRadius)
        {
            followWorldOffset = worldOffset;
            stackLane = Mathf.Max(0, lane);
            stackSpacing = Mathf.Max(0f, spacing);
            if (bodyRadius >= 0f)
                _bodyRadius = Mathf.Max(0f, bodyRadius);

            if (IsUsableAnchor(anchor))
            {
                followAnchor = anchor;
                CacheTargetHeight(anchor);
                return;
            }

            // Dead / hidden target (asteroid kill): keep the last parked pose.
            CacheTargetHeight(null);
            if (followAnchor != null && !IsUsableAnchor(followAnchor))
                LockAtCurrentPose();
            else
                followAnchor = null;
        }

        static bool IsUsableAnchor(Transform anchor) =>
            anchor != null && anchor.gameObject.activeInHierarchy;

        void CacheTargetHeight(Transform anchor)
        {
            if (!IsUsableAnchor(anchor))
            {
                if (_cachedTargetHeight <= 0.0001f)
                    _cachedTargetHeight = _bodyRadius;
                return;
            }

            _cachedTargetHeight = _bodyRadius;
            _cachedHullLift = 0f;
            _hasCachedHullLift = false;
            if (_clearShipHull &&
                ShipWeaponProxyRegistry.TryGetCachedHullClearance(anchor, out float liftFromPivot, out _))
            {
                _hasCachedHullLift = true;
                _cachedHullLift = liftFromPivot;
                _cachedTargetHeight = Mathf.Max(_cachedTargetHeight, liftFromPivot);
            }
        }

        void LockAtCurrentPose()
        {
            if (!_hasLockedWorldPos)
            {
                Vector3 pos = transform.position;
                pos.y = pos.y + ResolveLiftY() + _worldOffset.y;
                _lockedWorldPos = pos;
                _hasLockedWorldPos = true;
            }

            lockedY = _lockedWorldPos.y;
            followAnchor = null;
        }

        void RememberFollowPose()
        {
            _lockedWorldPos = transform.position;
            lockedY = _lockedWorldPos.y;
            _hasLockedWorldPos = true;
        }

        float ResolveLiftY()
        {
            float height = Mathf.Max(_bodyRadius, _cachedTargetHeight);
            if (_hasCachedHullLift)
                height = Mathf.Max(height, _cachedHullLift);

            return height + Mathf.Max(0f, _extraHeight) +
                   (_clearShipHull ? Mathf.Max(0f, _shipExtraHeight) : 0f);
        }

        float ResolveShipOverlapGap() =>
            Mathf.Max(0f, _extraHeight) + Mathf.Max(0f, _shipExtraHeight);

        public void RelocateWorld(Vector3 worldPosition, float bodyRadius = 0f)
        {
            PullLiveSettings();
            followAnchor = null;
            if (bodyRadius >= 0f)
                _bodyRadius = Mathf.Max(0f, bodyRadius);
            CacheTargetHeight(null);
            worldMotionOffset = Vector3.zero;
            worldPosition += _worldOffset;
            lockedY = worldPosition.y;
            worldPosition.y = LiftAboveLocalShipIfOverlapping(worldPosition);
            if (_pinToAnchorCenter)
                worldPosition = KillCreditAboveShipPosition(worldPosition);
            transform.position = worldPosition;
            _lockedWorldPos = worldPosition;
            _hasLockedWorldPos = true;
        }

        public void BeginFadeOut(float duration)
        {
            if (!IsUsableAnchor(followAnchor))
                LockAtCurrentPose();
            _phase = Phase.Fading;
            elapsed = 0f;
            fadeDuration = Mathf.Max(0.08f, duration);
        }

        /// <summary>
        /// Grows the TMP point size (and matching icon) with the live shown amount.
        /// Returns true when the font size changed and the mesh bounds need a rebuild.
        /// </summary>
        bool ApplyMagnitudeScale(float magnitude)
        {
            magnitude = Mathf.Max(0f, magnitude);
            var settings = WorldFloatingCountManager.Instance != null
                ? WorldFloatingCountManager.Instance.Settings
                : null;

            float nextFont = settings != null ? settings.ResolveFontSize(magnitude) : Mathf.Max(1f, _fontSize);
            float nextIcon = settings != null ? settings.ResolveIconScale(nextFont) : _baseIconScale;
            bool fontChanged = Mathf.Abs(nextFont - _fontSize) > 0.05f;
            if (tmpText != null)
                fontChanged |= Mathf.Abs(tmpText.fontSize - nextFont) > 0.05f;
            bool iconChanged = Mathf.Abs(nextIcon - _iconScale) > 0.001f;

            _fontSize = nextFont;
            _iconScale = nextIcon;

            if (tmpText != null && fontChanged)
            {
                tmpText.fontSize = _fontSize;
                _layoutDirty = true;
            }

            if (iconChanged)
            {
                _layoutDirty = true;
                _popScaleSettled = false;
                ApplySettledIconScale();
            }

            return fontChanged || iconChanged;
        }

        /// <summary>Writes the magnitude icon size when the pop bounce is not running.</summary>
        void ApplySettledIconScale()
        {
            if (iconRenderer == null || !iconRenderer.enabled || _popElapsed < PopDuration)
                return;
            iconRenderer.transform.localScale = Vector3.one * _iconScale;
        }

        void ApplyMessage(string message, TMP_FontAsset font, float fontSize)
        {
            if (font != null)
                tmpText.font = font;
            _fontSize = Mathf.Max(1f, fontSize);
            tmpText.fontSize = _fontSize;
            tmpText.fontStyle = FontStyles.Bold;
            tmpText.transform.localScale = Vector3.one;
            tmpText.alignment = TextAlignmentOptions.Left;
            tmpText.enableWordWrapping = false;
            tmpText.richText = false;
            ApplyMessageIfChanged(message, forceMesh: true);
        }

        /// <summary>
        /// Skip TMP assign + ForceMeshUpdate when the visible string and font size did not change.
        /// [TITAN-ORBIT] Profiler: heal / remaining-HP ticks rebuilt the mesh on every +N.
        /// </summary>
        void ApplyMessageIfChanged(string message, bool forceMesh)
        {
            if (tmpText == null)
                return;

            string next = message ?? string.Empty;
            bool textChanged = !string.Equals(next, _cachedMessage, StringComparison.Ordinal);
            if (!textChanged && !forceMesh)
                return;

            if (textChanged)
            {
                _cachedMessage = next;
                tmpText.text = next;
                tmpText.alignment = TextAlignmentOptions.Left;
            }

            if (textChanged || forceMesh)
                tmpText.ForceMeshUpdate();
            CacheTextLeft();
            _layoutDirty = true;
        }

        void PlayPop()
        {
            _popElapsed = 0f;
        }

        void ApplyIcon(Sprite iconSprite, float alpha)
        {
            if (iconRenderer == null)
                return;

            if (iconSprite == null)
            {
                if (iconRenderer.enabled)
                {
                    iconRenderer.enabled = false;
                    _cachedIcon = null;
                    _layoutDirty = true;
                }
                return;
            }

            bool spriteChanged = _cachedIcon != iconSprite || iconRenderer.sprite != iconSprite || !iconRenderer.enabled;
            if (spriteChanged)
            {
                iconRenderer.sprite = iconSprite;
                iconRenderer.enabled = true;
                iconRenderer.sortingOrder = IconSortingOrder;
                _cachedIcon = iconSprite;
                _layoutDirty = true;
                EnsureIconOverlayMaterial();
            }

            if (_layoutDirty)
                LayoutCenteredGroup();
            iconRenderer.color = WithAlpha(baseColor, alpha);
        }

        void EnsureIconOverlayMaterial()
        {
            if (_iconMaterialReady || iconRenderer == null)
                return;

            // .material instances; do this once per pooled popup, not on every +N refresh.
            Material iconMat = iconRenderer.material;
            if (iconMat != null)
            {
                iconMat.renderQueue = RenderQueueOverlay;
                iconMat.SetInt("_ZTest", (int)CompareFunction.Always);
            }

            _iconMaterialReady = true;
        }

        void CacheTextLeft()
        {
            _textLeft = 0f;
            _textRight = 0f;
            if (tmpText == null)
                return;
            tmpText.alignment = TextAlignmentOptions.Left;
            tmpText.transform.localPosition = Vector3.zero;
            _textLeft = tmpText.textBounds.min.x;
            _textRight = tmpText.textBounds.max.x;
        }

        /// <summary>
        /// Icon stays left of the digits; the whole icon+number group is centered on the target.
        /// </summary>
        void LayoutCenteredGroup()
        {
            _iconScale = Mathf.Max(0.05f, _iconScale);
            _layoutDirty = false;

            if (tmpText != null)
                tmpText.transform.localPosition = Vector3.zero;

            float groupLeft = _textLeft;
            float groupRight = _textRight;
            float iconX = 0f;
            float iconHalfW = 0f;
            bool hasIcon = iconRenderer != null && iconRenderer.enabled && iconRenderer.sprite != null;
            if (hasIcon)
            {
                iconHalfW = iconRenderer.sprite.bounds.extents.x * _iconScale;
                iconX = _textLeft - _iconLeftPadding - iconHalfW;
                groupLeft = iconX - iconHalfW;
            }

            float mid = (groupLeft + groupRight) * 0.5f;
            if (tmpText != null)
                tmpText.transform.localPosition = new Vector3(-mid, 0f, 0f);
            if (hasIcon)
                iconRenderer.transform.localPosition = new Vector3(iconX - mid, 0f, 0f);
        }

        static void ApplyReadableTextMaterial(TMP_Text text)
        {
            if (text == null)
                return;

            Material mat = text.fontMaterial;
            if (mat == null)
                return;

            ApplyNoOutlineStyle(text);
            mat.renderQueue = RenderQueueOverlay;
            if (mat.HasProperty("_ZTestMode"))
                mat.SetFloat("_ZTestMode", 8f);

            var renderer = text.GetComponent<Renderer>();
            if (renderer != null)
                renderer.sortingOrder = TextSortingOrder;
        }

        static void ApplyNoOutlineStyle(TMP_Text text)
        {
            if (text == null)
                return;

            Material mat = text.fontMaterial;
            if (mat == null)
                return;

            mat.DisableKeyword("OUTLINE_ON");
            if (mat.HasProperty("_OutlineWidth"))
                mat.SetFloat("_OutlineWidth", 0f);
            if (mat.HasProperty("_OutlineSoftness"))
                mat.SetFloat("_OutlineSoftness", 0f);

            text.fontStyle = FontStyles.Bold;
        }

        /// <summary>
        /// Top-down cameras read world +Y as "back onto the hull". Screen-up on the play
        /// plane is what looks higher, so the label clears the ship and stays centered on it.
        /// </summary>
        void PlaceKillCreditAboveShip(Vector3 shipCenter)
        {
            Vector3 pos = KillCreditAboveShipPosition(shipCenter);
            transform.position = pos;
            _lockedWorldPos = pos;
            lockedY = pos.y;
            _hasLockedWorldPos = true;
        }

        Vector3 KillCreditAboveShipPosition(Vector3 shipCenter)
        {
            if (_cachedCamera == null)
                _cachedCamera = Camera.main;

            Vector3 screenUp = GetRiseDirectionOnPlayPlane(_cachedCamera);
            float zoom = Mathf.Max(0.01f, WorldFloatingCountManager.ResolveCameraZoomScale());
            float halfH = 0f;
            float halfW = 0f;
            if (tmpText != null)
            {
                Vector3 size = tmpText.textBounds.size;
                halfW = Mathf.Max(0f, size.x) * 0.5f;
                halfH = Mathf.Max(0f, size.y) * 0.5f;
            }

            if (halfH < 0.01f)
                halfH = Mathf.Max(4f, _fontSize * 0.35f);

            float scale = _baseWorldScale * _worldScaleMul * zoom;
            float along = Mathf.Abs(Vector3.Dot(screenUp, transform.right)) * halfW * scale
                        + Mathf.Abs(Vector3.Dot(screenUp, transform.up)) * halfH * scale;
            if (along < 0.15f)
                along = halfH * scale;

            // Collider / mesh radius in world units, live with the proxy scale, so a bigger
            // ship pushes the label out instead of letting the hull grow through the words.
            float hullRadius = ResolveLiveHullRadius(followAnchor, ref shipCenter);
            shipCenter += screenUp * (hullRadius + along + KillCreditAboveShipGap * zoom);
            return shipCenter;
        }

        /// <summary>
        /// World XZ radius of the hull. Uses the fitted footprint (mesh, which matches the
        /// covering collider) scaled to the proxy's current size, and never smaller than the
        /// live collider sphere from <see cref="BodyCollisionMath.GetShipHullRadiusWorld"/>.
        /// </summary>
        static float ResolveLiveHullRadius(Transform hull, ref Vector3 shipCenter)
        {
            if (hull == null)
                return 0f;

            float presentation = Mathf.Max(0.0001f, hull.lossyScale.x);
            float ecsScale = presentation / Mathf.Max(0.0001f, BodyCollisionMath.ShipPresentationScale);
            float radius = BodyCollisionMath.GetShipHullRadiusWorld(ecsScale);

            if (ShipWeaponProxyRegistry.TryGetCachedHullFootprint(
                    hull, out float footprint, out Vector3 localCenter))
            {
                radius = Mathf.Max(radius, footprint);
                Vector3 visualCenter = hull.TransformPoint(localCenter);
                shipCenter.x = visualCenter.x;
                shipCenter.z = visualCenter.z;
            }

            return radius;
        }

        static Vector3 GetRiseDirectionOnPlayPlane(Camera cam)
        {
            if (cam == null)
                return Vector3.forward;

            Vector3 dir = cam.transform.up;
            dir.y = 0f;
            if (dir.sqrMagnitude < 1e-8f)
                dir = Vector3.ProjectOnPlane(-cam.transform.forward, Vector3.up);
            if (dir.sqrMagnitude < 1e-8f)
                dir = Vector3.forward;
            return dir.normalized;
        }

        void Update()
        {
            _popElapsed += Time.deltaTime;

            if (_phase == Phase.Hot)
            {
                if (_hotAge < FadeInDuration)
                {
                    _hotAge += Time.deltaTime;
                    float fadeIn = FadeInDuration <= 0.001f ? 1f : Mathf.Clamp01(_hotAge / FadeInDuration);
                    ApplyAlpha(fadeIn);
                }
                else if (_cachedAlpha < 1f)
                {
                    _hotAge = FadeInDuration;
                    ApplyAlpha(1f);
                }
            }
            else
            {
                elapsed += Time.deltaTime;
                float t = fadeDuration <= 0.001f ? 1f : Mathf.Clamp01(elapsed / fadeDuration);
                ApplyAlpha(1f - t);

                if (elapsed >= fadeDuration)
                {
                    Finish();
                    return;
                }
            }
        }

        void LateUpdate()
        {
            if (_cachedCamera == null)
                _cachedCamera = Camera.main;
            var cam = _cachedCamera;
            if (cam != null)
                transform.rotation = Quaternion.LookRotation(cam.transform.forward, cam.transform.up);

            if (_phase == Phase.Fading)
            {
                Vector3 drift = _clearShipHull && IsUsableAnchor(followAnchor)
                    ? ResolveShipAftDirection(followAnchor)
                    : GetRiseDirectionOnPlayPlane(cam);
                worldMotionOffset += drift * FadeRiseSpeed * Time.deltaTime;
            }

            ApplyZoomScale();

            if (IsUsableAnchor(followAnchor))
            {
                ApplyFollowPosition();
                RememberFollowPose();
            }
            else
            {
                if (followAnchor != null)
                    LockAtCurrentPose();

                Vector3 pos = _hasLockedWorldPos ? _lockedWorldPos : transform.position;
                if (_phase == Phase.Fading)
                    pos += GetRiseDirectionOnPlayPlane(cam) * FadeRiseSpeed * Time.deltaTime;
                pos.y = _hasLockedWorldPos ? lockedY : pos.y;
                pos.y = LiftAboveLocalShipIfOverlapping(pos);
                transform.position = pos;
                if (_phase == Phase.Fading)
                {
                    _lockedWorldPos = pos;
                    _lockedWorldPos.y = lockedY;
                }
            }

            if (_layoutDirty)
                LayoutCenteredGroup();
            ApplyPopScale();
        }

        /// <summary>
        /// Kill credit only: draw over the hull center, larger than a damage number.
        /// Pooled popups clear this in <see cref="Initialize"/>.
        /// </summary>
        public void ConfigureKillCreditPresentation(float scaleMultiplier)
        {
            _pinToAnchorCenter = true;
            _clearShipHull = false;
            stackLane = 0;
            _worldScaleMul = Mathf.Max(1f, scaleMultiplier);
            _cachedZoom = -1f;
            ApplyZoomScale();
            if (!IsUsableAnchor(followAnchor))
                PlaceKillCreditAboveShip(transform.position);
        }

        void ApplyFollowPosition()
        {
            if (!IsUsableAnchor(followAnchor))
            {
                LockAtCurrentPose();
                return;
            }

            if (_cachedCamera == null)
                _cachedCamera = Camera.main;

            if (_pinToAnchorCenter)
            {
                Vector3 centered = followAnchor.position + _worldOffset + worldMotionOffset;
                centered.y = followAnchor.position.y + LocalShipPopupHeight + _worldOffset.y;
                PlaceKillCreditAboveShip(centered);
                return;
            }

            Vector3 pos = followAnchor.position + followWorldOffset + _worldOffset;
            bool parkAft = TryGetShipAftOffset(out Vector3 aftOffset, out Vector3 aftDir);
            if (stackLane > 0 && stackSpacing > 0.001f)
            {
                float zoom = WorldFloatingCountManager.ResolveCameraZoomScale();
                Vector3 stackDir = parkAft ? aftDir : GetRiseDirectionOnPlayPlane(_cachedCamera);
                pos += stackDir * (stackLane * stackSpacing * zoom);
            }

            pos += worldMotionOffset;

            // [TITAN-ORBIT] Ship numbers sit aft of the nose on the play plane. A world-Y
            // lift still lands on the mesh from the top-down camera, and a fixed screen
            // side disappears into the asteroid the ship is grinding.
            if (parkAft)
            {
                pos += aftOffset;
                pos.y = followAnchor.position.y + LocalShipPopupHeight + _worldOffset.y;
            }
            else
            {
                pos.y = followAnchor.position.y + ResolveLiftY() + _worldOffset.y;
                pos.y = LiftAboveLocalShipIfOverlapping(pos);
            }

            transform.position = pos;
        }

        /// <summary>
        /// Aft of the hull on the play plane, opposite <see cref="Transform.forward"/>.
        /// False when this popup is not following a ship.
        /// </summary>
        bool TryGetShipAftOffset(out Vector3 offset, out Vector3 aftDir)
        {
            offset = Vector3.zero;
            aftDir = Vector3.back;
            if (!_clearShipHull || !IsUsableAnchor(followAnchor))
                return false;

            aftDir = ResolveShipAftDirection(followAnchor);

            Vector3 center = followAnchor.position;
            float radius = Mathf.Max(0.35f, _bodyRadius);
            if (ShipWeaponProxyRegistry.TryGetCachedHullFootprint(
                    followAnchor, out float xzRadius, out Vector3 localCenter))
            {
                Vector3 parked = followAnchor.TransformPoint(localCenter);
                parked.y = followAnchor.position.y;
                center = parked;
                radius = Mathf.Max(radius, xzRadius);
            }

            float reach = radius + EstimateGroupExtentAlong(aftDir) + ShipAftPad;
            offset = center - followAnchor.position;
            offset.y = 0f;
            offset += aftDir * reach;
            return true;
        }

        /// <summary>Unit XZ direction opposite the hull nose. Falls back to screen-above.</summary>
        Vector3 ResolveShipAftDirection(Transform hull)
        {
            Vector3 aft = Vector3.zero;
            if (hull != null)
            {
                aft = -hull.forward;
                aft.y = 0f;
            }

            if (aft.sqrMagnitude < 1e-6f)
                return GetRiseDirectionOnPlayPlane(_cachedCamera);
            return aft.normalized;
        }

        /// <summary>How far the billboard reaches back toward the ship along <paramref name="aftDir"/>.</summary>
        float EstimateGroupExtentAlong(Vector3 aftDir)
        {
            float halfW = 0f;
            float halfH = 0f;
            if (tmpText != null)
            {
                Vector3 size = tmpText.textBounds.size;
                halfW = Mathf.Max(0f, size.x) * 0.5f;
                halfH = Mathf.Max(0f, size.y) * 0.5f;
            }

            if (iconRenderer != null && iconRenderer.enabled && iconRenderer.sprite != null)
            {
                Vector3 ext = iconRenderer.sprite.bounds.extents;
                halfW += ext.x * _iconScale + _iconLeftPadding * 0.5f;
                halfH = Mathf.Max(halfH, ext.y * _iconScale);
            }

            if (halfW < 0.01f && halfH < 0.01f)
            {
                float fallback = Mathf.Max(4f, _fontSize * 0.5f);
                halfW = fallback;
                halfH = fallback;
            }

            float scale = _baseWorldScale * Mathf.Max(0.01f, WorldFloatingCountManager.ResolveCameraZoomScale());
            float along = Mathf.Abs(Vector3.Dot(aftDir, transform.right)) * halfW * scale
                        + Mathf.Abs(Vector3.Dot(aftDir, transform.up)) * halfH * scale;
            return Mathf.Clamp(along, LocalShipTextClearanceMin, LocalShipTextClearanceMax);
        }

        float LiftAboveLocalShipIfOverlapping(Vector3 worldPos)
        {
            var manager = WorldFloatingCountManager.Instance;
            if (manager == null ||
                !manager.TryGetLocalShipVisualClearance(out Vector3 shipPos, out float shipTopY, out float shipRadius))
                return worldPos.y;

            float dx = worldPos.x - shipPos.x;
            float dz = worldPos.z - shipPos.z;
            float reach = shipRadius + Mathf.Max(1.25f, _shipExtraHeight);
            if (dx * dx + dz * dz > reach * reach)
                return worldPos.y;

            return Mathf.Max(worldPos.y, shipTopY + ResolveShipOverlapGap() + _worldOffset.y);
        }

        void ApplyZoomScale()
        {
            float zoom = WorldFloatingCountManager.ResolveCameraZoomScale();
            if (Mathf.Abs(zoom - _cachedZoom) < 0.0001f)
                return;
            _cachedZoom = zoom;
            transform.localScale = Vector3.one * (_baseWorldScale * _worldScaleMul * zoom);
        }

        void ApplyPopScale()
        {
            if (_popElapsed >= PopDuration)
            {
                bool iconNeedsScale = iconRenderer != null && iconRenderer.enabled &&
                    Mathf.Abs(iconRenderer.transform.localScale.x - _iconScale) > 0.001f;
                if (_popScaleSettled && !iconNeedsScale)
                    return;
                _popScaleSettled = true;
                if (tmpText != null)
                    tmpText.transform.localScale = Vector3.one;
                if (iconRenderer != null && iconRenderer.enabled)
                    iconRenderer.transform.localScale = Vector3.one * _iconScale;
                return;
            }

            _popScaleSettled = false;
            float t = Mathf.Clamp01(_popElapsed / PopDuration);
            float eased = 1f - (1f - t) * (1f - t);
            float pop = Mathf.Lerp(PopPeakScale, 1f, eased);

            if (tmpText != null)
                tmpText.transform.localScale = Vector3.one * pop;
            if (iconRenderer != null && iconRenderer.enabled)
                iconRenderer.transform.localScale = Vector3.one * (_iconScale * pop);
        }

        void ApplyAlpha(float alpha)
        {
            alpha = Mathf.Clamp01(alpha);
            if (Mathf.Abs(alpha - _cachedAlpha) < 0.001f)
                return;
            _cachedAlpha = alpha;
            Color c = WithAlpha(baseColor, alpha);
            if (tmpText != null)
                tmpText.color = c;
            if (iconRenderer != null && iconRenderer.enabled)
                iconRenderer.color = WithAlpha(baseColor, alpha);
        }

        static Color WithAlpha(Color color, float alpha)
        {
            color.a = alpha;
            return color;
        }

        void Finish()
        {
            fadeDuration = 0f;
            followAnchor = null;
            _hasLockedWorldPos = false;
            _phase = Phase.Fading;
            if (OnFinished != null)
            {
                OnFinished.Invoke(this);
                return;
            }

            Destroy(gameObject);
        }
    }
}
