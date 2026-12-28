using TitanOrbit.Core;
using TitanOrbit.Game;
using TitanOrbit.NetCode;
using TitanOrbit.Shared;
using UnityEngine;
using UnityEngine.InputSystem;

namespace TitanOrbit.Camera
{
    /// <summary>
    /// Client-only shader background: hashed stars plus procedural nebula gas on one quad.
    /// Three star layers (far / mid / near) use different parallax scales; two FBM gas wisps
    /// sit in front and hide stars where the cloud is thick. No ParticleSystem, no DinV texture.
    /// <para>
    /// Lives on the <c>StarfieldBackground</c> scene object (sibling of the legacy
    /// <c>SpaceBackground</c> GO — do not parent them). Gameplay (look-down) keeps the
    /// original world-XZ floor so parallax stays smooth. Theatrical tilt switches to a
    /// camera-facing sky plane so stars still fill the frame. Parallax scroll uses
    /// <see cref="ShipDisplayPose.LocalPosition"/> after the camera
    /// (<c>DefaultExecutionOrder 67110</c>). GameManager → Show Starfield Background is the
    /// production toggle; the old space quad stays off unless you flip Show Space Background.
    /// The Main Menu and Join Game screens have no ship, so the mouse flies the field there
    /// instead (<see cref="AccumulateMenuMouseDrift"/>). That never runs during a match.
    /// Headless dedicated servers skip setup via <see cref="TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation"/>.
    /// </para>
    /// </summary>
    [DefaultExecutionOrder(67110)]
    public class ParallaxStarfieldBackground : MonoBehaviour
    {
        /// <summary>Resources material that references the starfield shader (included in player builds).</summary>
        const string StarfieldMaterialResourcePath = "Materials/TitanOrbitParallaxStarfield";

        /// <summary>Fallback shader name when the Resources material is missing.</summary>
        const string StarfieldShaderName = "TitanOrbit/ParallaxStarfield";

        /// <summary>
        /// If map size is unknown, treat a one-frame move larger than this as a torus wrap snap
        /// and do not add it to the parallax scroll (avoids a starfield yank).
        /// </summary>
        const float WrapSnapFallbackThreshold = 80f;

        /// <summary>
        /// Same look-down pole CameraFollowEcs uses. Above this, the gameplay camera is
        /// treated as top-down and we keep the world-XZ floor (smooth). Below it, the
        /// camera has tilted and we switch to the theatrical sky plane.
        /// </summary>
        const float LookDownDotThreshold = 0.92f;

        /// <summary>Default <see cref="gasFarScale"/>. <see cref="gasFarParallax"/> is tuned against this cloud size.</summary>
        const float GasFarReferenceScale = 0.024f;

        /// <summary>Default <see cref="gasNearScale"/>. <see cref="gasNearParallax"/> is tuned against this cloud size.</summary>
        const float GasNearReferenceScale = 0.038f;

        [Header("References")]
        [Tooltip("Camera used to size the star quad (defaults to Main Camera).")]
        [SerializeField] UnityEngine.Camera targetCamera;

        [Header("Placement")]
        [Tooltip("Gameplay: world-Y of the XZ floor (below the play plane). Theatrical: camera-forward distance of the sky plane. Shader is Background (ZTest Always, ZWrite Off) so ships / planets still cover the quad.")]
        [SerializeField] float depthOffset = 80f;

        [Tooltip("Extra margin beyond the visible area so zoom / wide aspects do not show a gap.")]
        [SerializeField] float sizeMargin = 1.35f;

        [Header("Look")]
        [Tooltip("Star color tint (usually cool white). Multiplies the hashed brightness.")]
        [SerializeField] Color tint = Color.white;

        [Tooltip("Master star brightness. ~0.9 with per-star hash dim still keeps variation.")]
        [SerializeField] float brightness = 0.9f;

        [Tooltip("0 = static stars. ~0.18 = a gentle twinkle. Keep low — this is a multiply in the shader, not extra draws.")]
        [SerializeField] [Range(0f, 1f)] float twinkle = 0.18f;

        [Header("Parallax speed (all layers)")]
        [Tooltip("Multiplies ship travel for every star and gas layer, so their speeds keep the same ratio. 1 = the raw per-layer Parallax values below.")]
        [SerializeField] [Min(0f)] float parallaxSpeed = 2f;

        [Header("Menu mouse drift (Main Menu + Join Game only)")]
        [Tooltip("Star speed when the mouse is in a corner of the screen, as if a ship were flying this fast. Falls evenly to 0 at the center. 0 = off. Also scaled by Parallax Speed.")]
        [SerializeField] [Min(0f)] float menuDriftTopSpeed = 10.2f;

        [Tooltip("Seconds the drift takes to catch up with the mouse. Higher = floatier, 0 = instant.")]
        [SerializeField] [Min(0f)] float menuDriftEaseTime = 0.25f;

        [Header("Far layer (deepest, almost still)")]
        [Tooltip("Cells per world unit. Higher = more tiny distant stars.")]
        [SerializeField] float farDensity = 0.42f;
        [Tooltip("Ship-travel slide. Keep tiny — this layer is “infinity.” Nebula scroll is ~0.01.")]
        [SerializeField] float farParallax = 0.0022f;
        [Tooltip("Star radius as a fraction of one cell.")]
        [SerializeField] float farSize = 0.028f;
        [Tooltip("Per-star brightness for the distant layer.")]
        [SerializeField] float farBrightness = 0.45f;
        [Tooltip("Chance a cell actually draws a star (avoids a regular grid).")]
        [SerializeField] [Range(0f, 1f)] float farOccupancy = 0.55f;

        [Header("Mid layer")]
        [Tooltip("Cells per world unit for the middle parallax layer.")]
        [SerializeField] float midDensity = 0.22f;
        [Tooltip("Still far behind the nebula. Only a hint of drift vs the far layer.")]
        [SerializeField] float midParallax = 0.005f;
        [Tooltip("Star radius as a fraction of one cell.")]
        [SerializeField] float midSize = 0.038f;
        [Tooltip("Per-star brightness for the middle layer.")]
        [SerializeField] float midBrightness = 0.7f;
        [Tooltip("Chance a mid-layer cell draws a star.")]
        [SerializeField] [Range(0f, 1f)] float midOccupancy = 0.38f;

        [Header("Near layer (least-far of the three; still deep space)")]
        [Tooltip("Cells per world unit. Lower = sparser close stars.")]
        [SerializeField] float nearDensity = 0.11f;
        [Tooltip("Fastest of the three, but still slower than the nebula (~0.01) so it reads as far back.")]
        [SerializeField] float nearParallax = 0.01f;
        [Tooltip("Star radius as a fraction of one cell.")]
        [SerializeField] float nearSize = 0.05f;
        [Tooltip("Per-star brightness for the near layer.")]
        [SerializeField] float nearBrightness = 0.95f;
        [Tooltip("Chance a near-layer cell draws a star.")]
        [SerializeField] [Range(0f, 1f)] float nearOccupancy = 0.28f;

        [Header("Nebula gas (in front of stars)")]
        [Tooltip("Cool-blue wisp colour. Mixed with tint B from the second noise layer.")]
        [SerializeField] Color gasTintA = new Color(0.32f, 0.42f, 0.82f, 1f);

        [Tooltip("Magenta/pink wisp colour.")]
        [SerializeField] Color gasTintB = new Color(0.58f, 0.26f, 0.52f, 1f);

        [Tooltip("How strong the additive gas is. Soft mist needs a bit more than hard blobs.")]
        [SerializeField] float gasIntensity = 0.36f;

        [Tooltip("How much thick gas hides stars (0 = stars shine through, 1 = full cover). Keep mid so mist stays translucent.")]
        [SerializeField] [Range(0f, 1f)] float gasOcclude = 0.42f;

        [Tooltip("Far-wisp spatial scale (world). Higher = smaller / more broken clouds.")]
        [SerializeField] float gasFarScale = 0.024f;

        [Tooltip("Near-wisp spatial scale (world). Higher = finer filaments.")]
        [SerializeField] float gasNearScale = 0.038f;

        [Tooltip("Far-wisp slide vs ship. Faster than the star layers so clouds read in front.")]
        [SerializeField] float gasFarParallax = 0.014f;

        [Tooltip("Near-wisp slide vs ship. Fastest layer in this shader.")]
        [SerializeField] float gasNearParallax = 0.022f;

        /// <summary>Runtime quad renderer. Hidden when the GameManager toggle is off; never destroyed for a cheap re-enable.</summary>
        MeshRenderer meshRenderer;

        /// <summary>Instance material so we can SetVector without MaterialPropertyBlock (WebGL / GLES safe).</summary>
        Material starMaterial;

        /// <summary>Quad transform we resize to cover the camera view.</summary>
        Transform starQuadTransform;

        /// <summary>True after the first LateUpdate sample so we can compute a travel delta.</summary>
        bool hasLastScrollPos;

        /// <summary>Previous follow position used to accumulate wrap-safe travel.</summary>
        Vector3 lastScrollPos;

        /// <summary>Accumulated ship travel on X, scaled by <see cref="parallaxSpeed"/> (not raw world position). Shader multiplies this by each layer’s parallax.</summary>
        float scrollOffsetX;

        /// <summary>Accumulated ship travel on Z. Paired with <see cref="scrollOffsetX"/>.</summary>
        float scrollOffsetZ;

        /// <summary>Menu flow on NceGameRoot. Tells us when the Main Menu / Join Game screen is up.</summary>
        NceGameFlowController menuFlow;

        /// <summary>Eased menu drift on X / Z, in ship-speed units. Zero outside the two menu screens.</summary>
        Vector2 menuDriftVelocity;

        /// <summary>
        /// True once the mouse has reported a real position. Before its first move the Input System
        /// says (0,0), which would read as "bottom-left corner" and drift at full speed.
        /// </summary>
        bool hasMouseReported;

        static readonly int TintId = Shader.PropertyToID("_Tint");
        static readonly int BrightnessId = Shader.PropertyToID("_Brightness");
        static readonly int TwinkleId = Shader.PropertyToID("_Twinkle");
        static readonly int FollowXZId = Shader.PropertyToID("_FollowXZ");
        static readonly int QuadScaleId = Shader.PropertyToID("_QuadScale");
        static readonly int OccupancyId = Shader.PropertyToID("_Occupancy");
        static readonly int LayerFarId = Shader.PropertyToID("_LayerFar");
        static readonly int LayerMidId = Shader.PropertyToID("_LayerMid");
        static readonly int LayerNearId = Shader.PropertyToID("_LayerNear");
        static readonly int GasTintAId = Shader.PropertyToID("_GasTintA");
        static readonly int GasTintBId = Shader.PropertyToID("_GasTintB");
        static readonly int GasIntensityId = Shader.PropertyToID("_GasIntensity");
        static readonly int GasOccludeId = Shader.PropertyToID("_GasOcclude");
        static readonly int GasScaleId = Shader.PropertyToID("_GasScale");
        static readonly int GasParallaxId = Shader.PropertyToID("_GasParallax");

        /// <summary>
        /// [UNITY] Awake — subscribe to GameManager, then either bail on a headless server or
        /// build the star quad. Unsubscribe only in OnDestroy so <c>enabled = false</c> does
        /// not drop the listener we need to turn the field back on.
        /// </summary>
        void Awake()
        {
            // --- Unity lifecycle ---
            GameManager.ShowStarfieldBackgroundChanged += OnShowStarfieldBackgroundChanged;

            // Headless dedicated (Edgegap/GCE): no shaders in the server player.
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
            {
                enabled = false;
                return;
            }

            ResolveTargetCamera();
            if (targetCamera == null)
            {
                Debug.LogWarning("ParallaxStarfieldBackground: No camera assigned and Main Camera not found.");
                return;
            }

            EnsureStarQuad();
        }

        /// <summary>
        /// [UNITY] Start — sync with GameManager if its Awake fired before we subscribed.
        /// </summary>
        void Start()
        {
            ApplyFeatureEnabled(GameManager.IsShowStarfieldBackgroundActive);
        }

        /// <summary>
        /// [UNITY] OnEnable — rebuild the quad if a toggle or parent disabled us after first setup.
        /// </summary>
        void OnEnable()
        {
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;

            if (targetCamera == null)
                ResolveTargetCamera();
            if (meshRenderer == null && targetCamera != null)
                EnsureStarQuad();
            if (meshRenderer != null && GameManager.IsShowStarfieldBackgroundActive)
                meshRenderer.enabled = true;
        }

        /// <summary>
        /// [UNITY] OnDisable — hide the quad so a disabled component never leaves a leftover draw.
        /// </summary>
        void OnDisable()
        {
            if (meshRenderer != null)
                meshRenderer.enabled = false;
        }

        /// <summary>
        /// [UNITY] OnDestroy — drop the static event and destroy the instance material.
        /// </summary>
        void OnDestroy()
        {
            GameManager.ShowStarfieldBackgroundChanged -= OnShowStarfieldBackgroundChanged;
            if (starMaterial != null)
                Object.Destroy(starMaterial);
        }

        /// <summary>
        /// GameManager published a new Show Starfield Background value (Play Mode Inspector or Awake).
        /// </summary>
        /// <param name="show">True when the starfield should draw and LateUpdate.</param>
        void OnShowStarfieldBackgroundChanged(bool show) => ApplyFeatureEnabled(show);

        /// <summary>
        /// Turns the starfield fully on or off. Off hides the renderer and sets
        /// <c>enabled = false</c> so Unity skips LateUpdate — not merely a black quad that still ticks.
        /// </summary>
        /// <param name="show">GameManager toggle value.</param>
        void ApplyFeatureEnabled(bool show)
        {
            // Headless already bailed in Awake and must never be re-enabled by a leftover Inspector tick.
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
            {
                if (enabled)
                    enabled = false;
                return;
            }

            if (!show)
            {
                if (meshRenderer != null)
                    meshRenderer.enabled = false;
                if (enabled)
                    enabled = false;
                return;
            }

            if (!enabled)
                enabled = true;

            // Re-enable after a toggle-off: treat the next pose as a fresh sample so we do not
            // add a huge delta from the frames we skipped.
            hasLastScrollPos = false;

            if (meshRenderer == null)
                EnsureStarQuad();
            if (meshRenderer != null)
                meshRenderer.enabled = true;
        }

        /// <summary>
        /// [UNITY] LateUpdate — after CameraFollowEcs (67001) and the nebula (67100). Places
        /// the quad (XZ floor while look-down, sky plane when tilted), accumulates wrap-safe
        /// travel, and writes uniforms. No allocations; no Find calls after the first resolve.
        /// </summary>
        void LateUpdate()
        {
            // --- Per-frame refresh ---
            ResolveTargetCamera();
            if (targetCamera == null)
                return;

            if (meshRenderer == null || starMaterial == null)
                EnsureStarQuad();
            if (starMaterial == null)
                return;

            // [HYBRID] Presentation pose, not raw sim — same source the camera and nebula use.
            Vector3 followPos;
            if (ShipDisplayPose.HasLocalPose)
                followPos = ShipDisplayPose.LocalPosition;
            else
                followPos = targetCamera.transform.position;

            bool skyPlane = PlaceBackground(followPos, out float viewDistance);
            float quadSize = ResizeQuadToCoverView(viewDistance);

            AccumulateWrapSafeScroll(followPos);
            AccumulateMenuMouseDrift();
            WriteShaderUniforms(quadSize, skyPlane);
        }

        /// <summary>
        /// Main Menu / Join Game only: flies the field toward the mouse, faster the further the
        /// mouse is from the screen center. Adds to the same scroll as ship travel, so every layer
        /// keeps its depth. Off those screens the drift is cut to zero at once, so nothing carries
        /// over into the match.
        /// </summary>
        void AccumulateMenuMouseDrift()
        {
            if (menuFlow == null)
                menuFlow = FindAnyObjectByType<NceGameFlowController>();
            if (menuFlow == null || !menuFlow.IsMainMenuOrJoinBrowserVisible)
            {
                menuDriftVelocity = Vector2.zero;
                return;
            }

            float dt = Time.deltaTime;
            Vector2 target = ReadMouseOffsetFromCenter() * menuDriftTopSpeed;
            // Exponential ease: same feel at any frame rate, and a mouse flick does not jerk the stars.
            float blend = menuDriftEaseTime > 0f ? 1f - Mathf.Exp(-dt / menuDriftEaseTime) : 1f;
            menuDriftVelocity = Vector2.Lerp(menuDriftVelocity, target, blend);

            scrollOffsetX += menuDriftVelocity.x * dt * parallaxSpeed;
            scrollOffsetZ += menuDriftVelocity.y * dt * parallaxSpeed;
        }

        /// <summary>
        /// Mouse offset from the screen center: length 0 in the middle, 1 in a corner. Both axes
        /// share one scale so equal pixel distances give equal speed on any aspect ratio.
        /// Zero when there is no mouse (phones) or it has not moved yet.
        /// </summary>
        Vector2 ReadMouseOffsetFromCenter()
        {
            if (Mouse.current == null)
                return Vector2.zero;

            // MPPM views without focus can report NaN (same guard as GameplayCursorController).
            Vector2 mouse = Mouse.current.position.ReadValue();
            if (!float.IsFinite(mouse.x) || !float.IsFinite(mouse.y))
                return Vector2.zero;

            if (!hasMouseReported)
            {
                if (mouse == Vector2.zero)
                    return Vector2.zero;
                hasMouseReported = true;
            }

            Vector2 center = new Vector2(Screen.width, Screen.height) * 0.5f;
            // Clamp: a windowed game can still report the mouse after it leaves the window.
            return Vector2.ClampMagnitude((mouse - center) / Mathf.Max(1f, center.magnitude), 1f);
        }

        /// <summary>
        /// Adds this frame’s ship travel to the parallax scroll. Uses the torus shortest offset
        /// when map size is known so a wrap snap does not yank the stars. If map size is not
        /// ready yet, a huge one-frame jump is treated as a snap and skipped.
        /// </summary>
        /// <param name="followPos">Ship display position (or camera fallback) this frame.</param>
        void AccumulateWrapSafeScroll(Vector3 followPos)
        {
            if (!hasLastScrollPos)
            {
                lastScrollPos = followPos;
                hasLastScrollPos = true;
                return;
            }

            float dx = followPos.x - lastScrollPos.x;
            float dz = followPos.z - lastScrollPos.z;
            lastScrollPos = followPos;

            ResolveWrapSafeDelta(ref dx, ref dz);
            // Scale the step, not the running total, so tuning the speed in Play Mode does not jump the stars.
            scrollOffsetX += dx * parallaxSpeed;
            scrollOffsetZ += dz * parallaxSpeed;
        }

        /// <summary>
        /// Rewrites <paramref name="dx"/> / <paramref name="dz"/> to the shortest XZ step on the
        /// torus, or zeroes a huge jump when map size is still unknown.
        /// </summary>
        static void ResolveWrapSafeDelta(ref float dx, ref float dz)
        {
            // [TITAN-ORBIT] Map width/height come from the server recipe cache — never invent 1000×1000.
            if (MapSessionMetaCache.HasMapSize)
            {
                float mapW = MapSessionMetaCache.MapWidth;
                float mapH = MapSessionMetaCache.MapHeight;
                float halfW = mapW * 0.5f;
                float halfH = mapH * 0.5f;
                if (dx > halfW)
                    dx -= mapW;
                else if (dx < -halfW)
                    dx += mapW;
                if (dz > halfH)
                    dz -= mapH;
                else if (dz < -halfH)
                    dz += mapH;
                return;
            }

            if (dx * dx + dz * dz > WrapSnapFallbackThreshold * WrapSnapFallbackThreshold)
            {
                dx = 0f;
                dz = 0f;
            }
        }

        /// <summary>
        /// Pushes look + layer + follow uniforms onto the instance material. One SetVector
        /// family per frame — no MaterialPropertyBlock (GLES / WebGL + SRP Batcher issue).
        /// </summary>
        /// <param name="quadSize">World-space quad edge length from <see cref="ResizeQuadToCoverView"/>.</param>
        void WriteShaderUniforms(float quadSize, bool mirrorFollowX)
        {
            starMaterial.SetColor(TintId, tint);
            starMaterial.SetFloat(BrightnessId, brightness);
            starMaterial.SetFloat(TwinkleId, twinkle);
            // [TITAN-ORBIT] Sky-plane LookRotation(-forward) mirrors UV.x. Flip only then.
            float followX = mirrorFollowX ? -scrollOffsetX : scrollOffsetX;
            starMaterial.SetVector(FollowXZId, new Vector4(followX, scrollOffsetZ, 0f, 0f));
            starMaterial.SetVector(QuadScaleId, new Vector4(quadSize, quadSize, 0f, 0f));
            starMaterial.SetVector(OccupancyId, new Vector4(farOccupancy, midOccupancy, nearOccupancy, 0f));
            starMaterial.SetVector(LayerFarId, new Vector4(farDensity, farParallax, farSize, farBrightness));
            starMaterial.SetVector(LayerMidId, new Vector4(midDensity, midParallax, midSize, midBrightness));
            starMaterial.SetVector(LayerNearId, new Vector4(nearDensity, nearParallax, nearSize, nearBrightness));
            starMaterial.SetColor(GasTintAId, gasTintA);
            starMaterial.SetColor(GasTintBId, gasTintB);
            starMaterial.SetFloat(GasIntensityId, gasIntensity);
            starMaterial.SetFloat(GasOccludeId, gasOcclude);
            starMaterial.SetVector(GasScaleId, new Vector4(gasFarScale, gasNearScale, 0f, 0f));
            // The shader scrolls gas in noise cells, so a bigger cloud (smaller scale) would also
            // race past faster. Rescale so the Parallax values mean the same speed at any cloud size.
            starMaterial.SetVector(GasParallaxId, new Vector4(
                gasFarParallax * gasFarScale / GasFarReferenceScale,
                gasNearParallax * gasNearScale / GasNearReferenceScale,
                0f, 0f));
        }

        /// <summary>
        /// Caches Main Camera once so LateUpdate never calls <c>Camera.main</c> after the first miss.
        /// </summary>
        void ResolveTargetCamera()
        {
            if (targetCamera != null)
                return;
            targetCamera = UnityEngine.Camera.main;
        }

        /// <summary>
        /// Creates the follow quad and instance material the first time we need to draw.
        /// No collider, no shadows. Render queue 1001 (Background+1) so all three star layers
        /// stamp after the nebula and before every gameplay opaque (ships, planets, asteroids).
        /// </summary>
        void EnsureStarQuad()
        {
            if (meshRenderer != null)
                return;

            Material template = Resources.Load<Material>(StarfieldMaterialResourcePath);
            if (template != null)
                starMaterial = new Material(template);
            else
            {
                Shader shader = Shader.Find(StarfieldShaderName);
                if (shader == null)
                {
                    Debug.LogError(
                        "ParallaxStarfieldBackground: Missing Resources/" + StarfieldMaterialResourcePath +
                        " and shader \"" + StarfieldShaderName + "\" was not found.");
                    return;
                }

                starMaterial = new Material(shader);
            }

            // [UNITY] Background+1 — must stay below 2500 or URP sorts this giant quad with
            // transparents and the stars draw on top of hulls. Opaque tag blocks that path.
            starMaterial.SetOverrideTag("RenderType", "Opaque");
            starMaterial.SetFloat("_Surface", 0f);
            starMaterial.renderQueue = 1001;

            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.name = "StarfieldBackgroundQuad";
            quad.transform.SetParent(transform);
            starQuadTransform = quad.transform;
            starQuadTransform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            ResizeQuadToCoverView();

            Object.Destroy(quad.GetComponent<Collider>());

            meshRenderer = quad.GetComponent<MeshRenderer>();
            meshRenderer.sharedMaterial = starMaterial;
            meshRenderer.SetPropertyBlock(null);
            meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            meshRenderer.receiveShadows = false;
            meshRenderer.enabled = GameManager.IsShowStarfieldBackgroundActive;
        }

        /// <summary>
        /// Gameplay look-down: world-XZ floor under the ship (the original smooth path).
        /// Theatrical tilt: camera-facing sky plane so stars still fill the frame.
        /// </summary>
        /// <param name="followPos">Ship display position (or camera fallback).</param>
        /// <param name="viewDistance">Camera-to-quad distance for frustum sizing.</param>
        /// <returns>True when the sky-plane path is active (UV.x is mirrored).</returns>
        bool PlaceBackground(Vector3 followPos, out float viewDistance)
        {
            Transform camT = targetCamera.transform;
            bool lookingDown = Vector3.Dot(camT.forward, Vector3.down) > LookDownDotThreshold;
            if (lookingDown)
            {
                // [TITAN-ORBIT] Same contract as pre-theatrical: follow ship XZ, lie on
                // the floor. Camera look-ahead slides over this plane — no per-frame
                // LookRotation, no billboard fighting the scroll.
                float floorY = -Mathf.Abs(depthOffset);
                transform.SetPositionAndRotation(
                    new Vector3(followPos.x, floorY, followPos.z),
                    Quaternion.identity);
                if (starQuadTransform != null)
                    starQuadTransform.localRotation = Quaternion.Euler(90f, 0f, 0f);
                viewDistance = Mathf.Abs(camT.position.y - floorY);
                if (viewDistance < 1f)
                    viewDistance = Mathf.Abs(depthOffset);
                return false;
            }

            viewDistance = PlaceSkyPlaneInFrontOfCamera();
            return true;
        }

        /// <summary>
        /// Pins the star/gas quad on a sky plane in front of the lens for theatrical tilt.
        /// Faces the camera with <c>LookRotation(-forward)</c> (stable off the look-down
        /// pole). UV.x is mirrored — <see cref="WriteShaderUniforms"/> flips FollowXZ.x.
        /// </summary>
        /// <returns>Exact camera-to-quad distance used for placement.</returns>
        float PlaceSkyPlaneInFrontOfCamera()
        {
            Transform camT = targetCamera.transform;
            float dist = Mathf.Max(20f, Mathf.Abs(depthOffset));
            // Stay inside the frustum — ZTest Always does not skip far-plane clip.
            dist = Mathf.Min(dist, targetCamera.farClipPlane * 0.92f);
            dist = Mathf.Max(dist, targetCamera.nearClipPlane + 1f);

            transform.SetPositionAndRotation(
                camT.position + camT.forward * dist,
                Quaternion.LookRotation(-camT.forward, camT.up));

            if (starQuadTransform != null)
                starQuadTransform.localRotation = Quaternion.identity;
            return dist;
        }

        /// <summary>
        /// Sizes the sky-plane quad so it covers the camera frustum at
        /// <paramref name="cameraToBackground"/>, plus <see cref="sizeMargin"/>.
        /// Uses the placement distance (not a re-measured Vector3.Distance) so
        /// <c>_QuadScale</c> does not shimmer from float noise and swim the star grid.
        /// </summary>
        /// <param name="cameraToBackground">World units from lens to sky plane. Negative = use depthOffset.</param>
        /// <returns>World-space edge length written to the quad (0 if we cannot size yet).</returns>
        float ResizeQuadToCoverView(float cameraToBackground = -1f)
        {
            if (targetCamera == null || starQuadTransform == null)
                return 0f;

            float aspect = targetCamera.aspect > 0.01f
                ? targetCamera.aspect
                : (float)Screen.width / Mathf.Max(1, Screen.height);

            float visibleHeight;
            if (targetCamera.orthographic)
            {
                visibleHeight = 2f * targetCamera.orthographicSize;
            }
            else
            {
                if (cameraToBackground < 1f)
                    cameraToBackground = Mathf.Abs(depthOffset);
                float halfFovRadians = targetCamera.fieldOfView * 0.5f * Mathf.Deg2Rad;
                visibleHeight = 2f * cameraToBackground * Mathf.Tan(halfFovRadians);
            }

            float visibleWidth = visibleHeight * aspect;
            float quadSize = Mathf.Max(visibleWidth, visibleHeight) * sizeMargin;
            starQuadTransform.localScale = new Vector3(quadSize, quadSize, 1f);
            return quadSize;
        }
    }
}
