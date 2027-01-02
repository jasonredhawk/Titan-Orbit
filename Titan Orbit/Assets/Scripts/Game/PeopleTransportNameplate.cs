using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Simulation;
using UnityEngine;
using UnityEngine.Rendering;

namespace TitanOrbit.Game
{
    /// <summary>
    /// World-upright plate under a troop transport: health bar twice the capsule
    /// width, owner badge centered on the bar, and a thinner timer on space drops.
    /// The first bar drains until enemies may scoop. A second bar then drains
    /// across the time left to capture the pod. Unparented so hull yaw does not
    /// spin the chrome.
    /// Screen-below like regular ship plates — not on top.
    /// After escort presenter (67020) and its onBeforeRender pin — posing earlier
    /// left the bar on last-frame capsule position while the orb snapped to the hull.
    /// </summary>
    [DefaultExecutionOrder(67030)]
    public sealed class PeopleTransportNameplate : MonoBehaviour
    {
        const int BarSortingOrder = 5000;
        const int BadgeSortingOrder = 5004;
        /// <summary>Local bar width; LateUpdate scales the root so this equals the capsule diameter.</summary>
        const float BarWidth = 10f;
        const float BarHeight = 1.7f;
        /// <summary>
        /// Thinner than health. White while the drop is still team-bound, then cyan
        /// for the capture window.
        /// </summary>
        const float CaptureBarHeight = 0.62f;
        const float CaptureBarGap = 0.4f;
        const int CaptureQuantizeSteps = 100;
        /// <summary>Medallion over the health bar (local units, ~40% of bar width).</summary>
        const float BadgeSize = 4f;
        const float PadPastHull = 0.08f;
        const float MinTransportWidth = 0.12f;
        static readonly Vector3 ScreenBelowWorld = new Vector3(0f, 0f, -1f);
        const float BarSpritePpu = 8f;
        const int BarFillQuantizeSteps = 64;
        const float BarSliceMinWidth = 2f / BarSpritePpu;
        const float HealthHighRatio = 2f / 3f;
        const float HealthLowRatio = 1f / 3f;
        const float PlayerBadgeMipBias = -0.85f;

        static readonly int RenderQueueOverlay = (int)RenderQueue.Overlay;
        static readonly Color BarBgColor = new Color(0.12f, 0.14f, 0.18f, 0.92f);
        static readonly Color HealthFillFull = new Color(0.15f, 1f, 0.25f, 0.98f);
        static readonly Color HealthFillMid = new Color(1f, 0.55f, 0.05f, 0.98f);
        static readonly Color HealthFillEmpty = new Color(1f, 0.15f, 0.12f, 0.98f);
        /// <summary>Neutral fill so the lockout timer does not read as a second health bar.</summary>
        static readonly Color CaptureFillColor = new Color(0.93f, 0.95f, 0.98f, 0.98f);
        /// <summary>Second timer: time left to capture before the pod expires.</summary>
        static readonly Color CaptureWindowFillColor = new Color(0.35f, 0.86f, 1f, 0.98f);

        static Sprite s_BarSprite;
        static Material s_PlayerBadgeMaterial;

        int _networkId;
        float _health = 1f;
        float _maxHealth = 1f;
        float _cachedHealthRatio = -1f;
        int _cachedBadgeId = int.MinValue;

        Transform _labelRoot;
        SpriteRenderer _playerBadge;
        Transform _barRoot;
        Transform _barFill;
        SpriteRenderer _barFillRenderer;
        Transform _captureRoot;
        Transform _captureFill;
        SpriteRenderer _captureBgRenderer;
        SpriteRenderer _captureFillRenderer;
        float _cachedCaptureRatio = -1f;
        /// <summary>0 hidden, 1 team-bound lockout, 2 capture window.</summary>
        int _capturePhase;
        bool _captureShown;
        bool _ready;

        /// <summary>Adds the plate if missing (one-shot at visual spawn).</summary>
        public static PeopleTransportNameplate Ensure(GameObject host)
        {
            if (host == null)
                return null;
            var plate = host.GetComponent<PeopleTransportNameplate>();
            if (plate == null)
                plate = host.AddComponent<PeopleTransportNameplate>();
            plate.EnsureHierarchy();
            return plate;
        }

        /// <summary>
        /// Owner badge + live HP. Max is <c>ComputeMaxHealth(amount)</c>; pass
        /// server health when known (ghost vitals / pose RPC).
        /// </summary>
        public static void Sync(GameObject host, int networkId, float peopleAmount, float health = -1f)
        {
            if (host == null)
                return;
            var plate = host.GetComponent<PeopleTransportNameplate>();
            if (plate == null)
                plate = Ensure(host);
            if (plate == null)
                return;

            float max = PeopleTransportMath.ComputeMaxHealth(Mathf.Max(0.001f, peopleAmount));
            float hp = health < 0f ? max : Mathf.Clamp(health, 0f, max);
            plate.Bind(networkId, hp, max);
        }

        /// <summary>
        /// Space-drop timers. <paramref name="remaining01"/> is 1 at the start of the
        /// active phase. While <paramref name="captureWindow"/> is false, the white
        /// bar drains until enemies may scoop. When true, the second bar drains
        /// across the time left to capture the pod. Hidden for planet hops and after expiry.
        /// </summary>
        public static void SyncCaptureCountdown(
            GameObject host, float remaining01, bool show, bool captureWindow = false)
        {
            if (host == null)
                return;
            var plate = host.GetComponent<PeopleTransportNameplate>();
            if (plate == null)
                plate = Ensure(host);
            plate?.SetCaptureCountdown(remaining01, show, captureWindow);
        }

        public void Bind(int networkId, float health, float maxHealth)
        {
            if (networkId > 0)
                _networkId = networkId;
            _health = Mathf.Max(0f, health);
            _maxHealth = Mathf.Max(0.001f, maxHealth);
            EnsureHierarchy();
            ApplyBadge();
            ApplyHealthBar();
        }

        void OnDisable()
        {
            if (_labelRoot != null)
                _labelRoot.gameObject.SetActive(false);
        }

        void LateUpdate()
        {
            ApplyBadge();
            FollowHostNow();
        }

        /// <summary>
        /// Snap the unparented plate to the capsule after escort pin / magnet.
        /// </summary>
        public static void FollowHost(GameObject host)
        {
            if (host == null)
                return;
            var plate = host.GetComponent<PeopleTransportNameplate>();
            plate?.FollowHostNow();
        }

        /// <summary>
        /// World pose only — badge/HP bind stays on LateUpdate / Sync.
        /// </summary>
        public void FollowHostNow()
        {
            if (!_ready || _labelRoot == null || !isActiveAndEnabled)
                return;

            float diameter = Mathf.Max(
                MinTransportWidth,
                Mathf.Max(Mathf.Abs(transform.lossyScale.x), Mathf.Abs(transform.lossyScale.z)));
            float scale = diameter * 2f / BarWidth;
            float clearance = (diameter * 0.5f + PadPastHull) * 2f;
            Vector3 pos = transform.position + ScreenBelowWorld * clearance;
            pos.y = transform.position.y;
            bool theatrical = TitanOrbit.UI.TheatricalWorldSpaceLabelRotation.IsTheatricalEngaged();
            Quaternion rot = theatrical
                ? TitanOrbit.UI.TheatricalWorldSpaceLabelRotation.BillboardRotationFacingCamera()
                : Quaternion.Euler(-90f, 0f, 0f);
            _labelRoot.SetPositionAndRotation(pos, rot);
            _labelRoot.localScale = new Vector3(scale, -scale, scale);
            if (!_labelRoot.gameObject.activeSelf)
                _labelRoot.gameObject.SetActive(true);
        }

        void OnDestroy()
        {
            if (_labelRoot != null)
            {
                Destroy(_labelRoot.gameObject);
                _labelRoot = null;
            }
        }

        void EnsureHierarchy()
        {
            if (_ready && _labelRoot != null)
            {
                if (_captureRoot == null)
                {
                    CreateCaptureBar(_labelRoot);
                    Layout();
                }

                return;
            }

            var rootGo = new GameObject("PeopleTransportNameplate");
            // No parent, so until it is posed this sits at the map center at full size.
            // Stay hidden until FollowHostNow puts it under the host.
            rootGo.SetActive(false);
            _labelRoot = rootGo.transform;
            _labelRoot.SetParent(null, false);

            _playerBadge = CreateBadge(_labelRoot);
            CreateHealthBar(_labelRoot);
            CreateCaptureBar(_labelRoot);
            Layout();
            _ready = true;
        }

        void Layout()
        {
            if (_barRoot != null)
                _barRoot.localPosition = Vector3.zero;
            if (_playerBadge != null)
                _playerBadge.transform.localPosition = new Vector3(0f, 0f, -0.04f);
            if (_captureRoot != null)
            {
                // Negative local Y sits past the health bar, away from the capsule.
                // The plate's Y scale is flipped, so +Y would slide back toward the hull.
                float y = -((BarHeight + CaptureBarHeight) * 0.5f + CaptureBarGap);
                _captureRoot.localPosition = new Vector3(0f, y, -0.02f);
            }
        }

        void ApplyBadge()
        {
            if (_playerBadge == null)
                return;

            int badgeId = _networkId > 0
                ? EcsGameBridge.GetCachedPlayerBadgeId(_networkId)
                : PlayerBadgeIdUtil.None;
            int cleaned = PlayerBadgeIdUtil.Sanitize(badgeId);
            if (cleaned == _cachedBadgeId)
                return;

            Sprite sprite = PlayerBadgeCatalog.FindSprite(cleaned);
            bool show = sprite != null;
            _playerBadge.sprite = sprite;
            _playerBadge.enabled = show;
            if (show)
            {
                ApplyCrispBadgeSampling(sprite);
                ScaleSpriteToSize(_playerBadge, BadgeSize);
            }

            _cachedBadgeId = cleaned;
        }

        void ApplyHealthBar()
        {
            if (_barFill == null || _barFillRenderer == null)
                return;

            float ratio = Mathf.Clamp01(_health / _maxHealth);
            float qRatio = Mathf.Round(ratio * BarFillQuantizeSteps) / BarFillQuantizeSteps;
            float fillW = BarWidth * qRatio;
            bool showFill = fillW >= BarSliceMinWidth;
            Color fillColor = HealthFillColor(qRatio);

            if (Mathf.Abs(qRatio - _cachedHealthRatio) < 0.0001f
                && _barFillRenderer.enabled == showFill
                && (!showFill || _barFillRenderer.color == fillColor))
                return;

            _cachedHealthRatio = qRatio;
            if (!showFill)
            {
                _barFillRenderer.enabled = false;
                _barFill.localPosition = new Vector3(-BarWidth * 0.5f, 0f, 0f);
                _barFillRenderer.size = new Vector2(BarSliceMinWidth, BarHeight);
                return;
            }

            _barFillRenderer.enabled = true;
            _barFill.localPosition = new Vector3((-BarWidth + fillW) * 0.5f, 0f, 0f);
            _barFillRenderer.size = new Vector2(fillW, BarHeight);
            _barFillRenderer.color = fillColor;
        }

        void SetCaptureCountdown(float remaining01, bool show, bool captureWindow)
        {
            EnsureHierarchy();
            if (_captureRoot == null || _captureFill == null || _captureFillRenderer == null)
                return;

            if (!show)
            {
                if (!_captureShown && _cachedCaptureRatio < 0f)
                    return;
                _captureShown = false;
                _capturePhase = 0;
                _cachedCaptureRatio = -1f;
                if (_captureBgRenderer != null)
                    _captureBgRenderer.enabled = false;
                _captureFillRenderer.enabled = false;
                return;
            }

            int phase = captureWindow ? 2 : 1;
            float ratio = Mathf.Clamp01(remaining01);
            float qRatio = Mathf.Round(ratio * CaptureQuantizeSteps) / CaptureQuantizeSteps;
            if (_captureShown && _capturePhase == phase && Mathf.Abs(qRatio - _cachedCaptureRatio) < 0.0001f)
                return;

            _captureShown = true;
            _capturePhase = phase;
            _cachedCaptureRatio = qRatio;
            if (_captureBgRenderer != null)
                _captureBgRenderer.enabled = true;

            Color fill = captureWindow ? CaptureWindowFillColor : CaptureFillColor;
            float fillW = BarWidth * qRatio;
            bool showFill = fillW >= BarSliceMinWidth;
            if (!showFill)
            {
                _captureFillRenderer.enabled = false;
                _captureFill.localPosition = new Vector3(-BarWidth * 0.5f, 0f, 0f);
                _captureFillRenderer.size = new Vector2(BarSliceMinWidth, CaptureBarHeight);
                _captureFillRenderer.color = fill;
                return;
            }

            _captureFillRenderer.enabled = true;
            _captureFill.localPosition = new Vector3((-BarWidth + fillW) * 0.5f, 0f, 0f);
            _captureFillRenderer.size = new Vector2(fillW, CaptureBarHeight);
            _captureFillRenderer.color = fill;
        }

        static Color HealthFillColor(float ratio)
        {
            if (ratio >= HealthHighRatio)
                return HealthFillFull;
            if (ratio >= HealthLowRatio)
                return HealthFillMid;
            return HealthFillEmpty;
        }

        SpriteRenderer CreateBadge(Transform parent)
        {
            var go = new GameObject("PlayerBadge");
            go.transform.SetParent(parent, false);
            var sr = go.AddComponent<SpriteRenderer>();
            sr.sprite = null;
            sr.color = Color.white;
            sr.sortingOrder = BadgeSortingOrder;
            sr.enabled = false;
            sr.sharedMaterial = GetPlayerBadgeMaterial();
            sr.drawMode = SpriteDrawMode.Simple;
            sr.shadowCastingMode = ShadowCastingMode.Off;
            sr.receiveShadows = false;
            sr.allowOcclusionWhenDynamic = false;
            return sr;
        }

        void CreateHealthBar(Transform parent)
        {
            var rootGo = new GameObject("HealthBar");
            rootGo.transform.SetParent(parent, false);
            _barRoot = rootGo.transform;

            var bgGo = new GameObject("Bg");
            bgGo.transform.SetParent(_barRoot, false);
            var bgSr = bgGo.AddComponent<SpriteRenderer>();
            bgSr.color = BarBgColor;
            ApplyBarRendererStyle(bgSr, BarSortingOrder);
            bgSr.size = new Vector2(BarWidth, BarHeight);

            var fillGo = new GameObject("Fill");
            fillGo.transform.SetParent(_barRoot, false);
            fillGo.transform.localPosition = new Vector3(-BarWidth * 0.5f, 0f, 0f);
            _barFill = fillGo.transform;
            _barFillRenderer = fillGo.AddComponent<SpriteRenderer>();
            _barFillRenderer.color = HealthFillFull;
            ApplyBarRendererStyle(_barFillRenderer, BarSortingOrder + 1);
            _barFillRenderer.size = new Vector2(BarSliceMinWidth, BarHeight);
            _barFillRenderer.enabled = false;
        }

        void CreateCaptureBar(Transform parent)
        {
            var rootGo = new GameObject("CaptureCountdown");
            rootGo.transform.SetParent(parent, false);
            _captureRoot = rootGo.transform;

            var bgGo = new GameObject("Bg");
            bgGo.transform.SetParent(_captureRoot, false);
            _captureBgRenderer = bgGo.AddComponent<SpriteRenderer>();
            _captureBgRenderer.color = BarBgColor;
            ApplyBarRendererStyle(_captureBgRenderer, BarSortingOrder + 2);
            _captureBgRenderer.size = new Vector2(BarWidth, CaptureBarHeight);
            _captureBgRenderer.enabled = false;

            var fillGo = new GameObject("Fill");
            fillGo.transform.SetParent(_captureRoot, false);
            fillGo.transform.localPosition = new Vector3(-BarWidth * 0.5f, 0f, 0f);
            _captureFill = fillGo.transform;
            _captureFillRenderer = fillGo.AddComponent<SpriteRenderer>();
            _captureFillRenderer.color = CaptureFillColor;
            ApplyBarRendererStyle(_captureFillRenderer, BarSortingOrder + 3);
            _captureFillRenderer.size = new Vector2(BarSliceMinWidth, CaptureBarHeight);
            _captureFillRenderer.enabled = false;
        }

        static void ApplyBarRendererStyle(SpriteRenderer renderer, int sortingOrder)
        {
            renderer.sprite = GetBarSprite();
            renderer.drawMode = SpriteDrawMode.Sliced;
            renderer.sortingOrder = sortingOrder;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.allowOcclusionWhenDynamic = false;
            renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
        }

        static Sprite GetBarSprite()
        {
            if (s_BarSprite != null)
                return s_BarSprite;

            const int dim = 8;
            var tex = new Texture2D(dim, dim, TextureFormat.RGBA32, false);
            tex.name = "PeopleTransportNameplateBarTex";
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.anisoLevel = 0;

            var pixels = new Color32[dim * dim];
            var clear = new Color32(255, 255, 255, 0);
            var solid = new Color32(255, 255, 255, 255);
            for (int y = 0; y < dim; y++)
            {
                for (int x = 0; x < dim; x++)
                {
                    bool rim = x == 0 || y == 0 || x == dim - 1 || y == dim - 1;
                    pixels[y * dim + x] = rim ? clear : solid;
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, true);

            s_BarSprite = Sprite.Create(
                tex,
                new Rect(0f, 0f, dim, dim),
                new Vector2(0.5f, 0.5f),
                BarSpritePpu,
                0,
                SpriteMeshType.FullRect,
                new Vector4(1f, 1f, 1f, 1f));
            s_BarSprite.name = "PeopleTransportNameplateBarSprite";
            return s_BarSprite;
        }

        static Material GetPlayerBadgeMaterial()
        {
            if (s_PlayerBadgeMaterial != null)
                return s_PlayerBadgeMaterial;

            Shader shader = Shader.Find("Sprites/Default");
            if (shader == null)
                shader = Shader.Find("Universal Render Pipeline/2D/Sprite-Unlit-Default");

            s_PlayerBadgeMaterial = shader != null
                ? new Material(shader)
                : new Material(Shader.Find("Hidden/InternalErrorShader"));
            s_PlayerBadgeMaterial.name = "PeopleTransportNameplateBadge";
            s_PlayerBadgeMaterial.renderQueue = RenderQueueOverlay;
            return s_PlayerBadgeMaterial;
        }

        static void ApplyCrispBadgeSampling(Sprite sprite)
        {
            if (sprite == null || sprite.texture == null)
                return;
            Texture tex = sprite.texture;
            if (tex.filterMode != FilterMode.Bilinear)
                tex.filterMode = FilterMode.Bilinear;
            if (tex.anisoLevel < 4)
                tex.anisoLevel = 4;
            if (Mathf.Abs(tex.mipMapBias - PlayerBadgeMipBias) > 0.01f)
                tex.mipMapBias = PlayerBadgeMipBias;
        }

        static void ScaleSpriteToSize(SpriteRenderer renderer, float targetSize)
        {
            if (renderer == null || renderer.sprite == null)
                return;
            float worldW = renderer.sprite.rect.width / Mathf.Max(1f, renderer.sprite.pixelsPerUnit);
            float scale = targetSize / Mathf.Max(0.01f, worldW);
            renderer.transform.localScale = new Vector3(scale, scale, 1f);
        }
    }
}
