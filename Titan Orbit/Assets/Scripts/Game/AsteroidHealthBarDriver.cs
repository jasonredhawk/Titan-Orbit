using System.Collections.Generic;
using TitanOrbit.ECS;
using TitanOrbit.NetCode;
using TitanOrbit.Simulation;
using TitanOrbit.UI;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Rendering;

namespace TitanOrbit.Game
{
    /// <summary>
    /// Client-only: small health bar under each asteroid that is taking damage.
    /// A bar appears on the first hit, stays for <see cref="HoldSeconds"/> after the last
    /// one, then fades out. It goes away with the rock when the rock is destroyed.
    /// <para>
    /// Bullets, rams, and burns arrive through <see cref="AsteroidDamageBridge"/> with the
    /// server's Health. Cannon lasers never send a hit RPC, so <see cref="NotifyLaserSlice"/>
    /// counts the replicated burn down locally until the next server value replaces it.
    /// </para>
    /// Runs after hybrid rocks, the camera, and <see cref="CannonLaserBeamVisual"/> have moved.
    /// </summary>
    [DefaultExecutionOrder(67045)]
    public sealed class AsteroidHealthBarDriver : MonoBehaviour
    {
        // --- Timing ---
        const float HoldSeconds = 2f;
        const float FadeSeconds = 0.5f;

        // --- Size (world units) ---
        const float BarHeight = 0.12f;
        const float OutlinePad = 0.035f;
        const float WidthPerRadius = 1.3f;
        const float MinWidth = 0.6f;
        const float MaxWidth = 2.4f;
        const float GapBelowRock = 0.12f;

        /// <summary>
        /// How far the bar slides toward the lens so a neighbor rock in a packed belt cannot
        /// cover it. It moves along the view ray and shrinks to match, so it looks the same.
        /// </summary>
        const float DepthLift = 5f;

        /// <summary>
        /// Width of each layer's soft edge in screen pixels. The game has no anti-aliasing, so
        /// a hard edge on a bar this thin snaps between pixel rows while the camera moves.
        /// 1.5 still covers a full pixel at the mobile 0.8 render scale.
        /// </summary>
        const float EdgePixels = 1.5f;

        /// <summary>Bars on screen at once. Past this the longest-idle bar is reused.</summary>
        const int MaxBars = 32;

        /// <summary>Under ship and mine plates (5000+).</summary>
        const int SortingOrder = 4990;

        // --- Colors (same as the ship / mine plates) ---
        const float HealthHighRatio = 2f / 3f;
        const float HealthLowRatio = 1f / 3f;
        static readonly Color OutlineColor = new Color(0.02f, 0.02f, 0.03f, 1f);
        static readonly Color TrackColor = new Color(0.06f, 0.07f, 0.09f, 1f);
        static readonly Color FillHigh = new Color(0.45f, 1f, 0.2f, 1f);
        static readonly Color FillMid = new Color(1f, 0.72f, 0.12f, 1f);
        static readonly Color FillLow = new Color(1f, 0.28f, 0.16f, 1f);

        sealed class Bar
        {
            public Entity Rock;
            public Transform Root;
            public SpriteRenderer Outline;
            public SpriteRenderer Track;
            public SpriteRenderer Fill;
            public float LastDamageTime;
            public float Ratio;
        }

        static AsteroidHealthBarDriver s_instance;
        static Sprite s_sprite;
        static Material s_material;

        readonly List<Bar> _live = new List<Bar>(MaxBars);
        readonly Stack<Bar> _idle = new Stack<Bar>(MaxBars);

        /// <summary>
        /// Health left on rocks a cannon laser has burned since the last server value.
        /// Kept after the bar fades so the next burn does not restart from a stale full rock.
        /// </summary>
        readonly Dictionary<Entity, float> _laserHealth = new Dictionary<Entity, float>();
        readonly List<Entity> _staleScratch = new List<Entity>();

        World _world;
        int _seenLeaveGeneration;

        /// <summary>[UNITY] Spawns the driver without scene wiring. Dedicated server has no presentation.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
#if UNITY_SERVER && !UNITY_EDITOR
            return;
#else
            if (s_instance != null || !TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;

            var go = new GameObject(nameof(AsteroidHealthBarDriver));
            DontDestroyOnLoad(go);
            s_instance = go.AddComponent<AsteroidHealthBarDriver>();
#endif
        }

        void OnDestroy()
        {
            if (s_instance == this)
                s_instance = null;
        }

        /// <summary>
        /// One replicated cannon-laser burn step on <paramref name="rock"/>, from any ship.
        /// No-op when the target is not a live asteroid or the beam is a healing one.
        /// </summary>
        /// <param name="slice">Estimated hull damage, after the vs-asteroid bonus.</param>
        public static void NotifyLaserSlice(EntityManager em, Entity shooter, Entity rock, float slice)
        {
            var driver = s_instance;
            if (driver == null || slice <= 0f || !TryReadLiveRock(em, rock, out AsteroidState state))
                return;
            if (em.Exists(shooter)
                && em.HasComponent<ShipLoadoutState>(shooter)
                && em.GetComponentData<ShipLoadoutState>(shooter).HealingBulletsActive)
                return;

            float health = driver._laserHealth.TryGetValue(rock, out float tracked)
                ? Mathf.Min(tracked, state.Health)
                : state.Health;
            health = Mathf.Max(0f, health - slice);
            driver._laserHealth[rock] = health;
            driver.ShowDamage(rock, health, state.MaxHealth);
        }

        void LateUpdate()
        {
            // --- Session change: entity ids from the old match mean nothing now ---
            World world = EcsGameBridge.GetVisualizationWorld();
            int leaveGeneration = ClientMapHydrateCache.LeaveGeneration;
            var visualizer = EcsWorldVisualizer.Active;
            if (world == null || !world.IsCreated || visualizer == null
                || world != _world || leaveGeneration != _seenLeaveGeneration)
            {
                _world = world;
                _seenLeaveGeneration = leaveGeneration;
                ClearAll();
                return;
            }

            EntityManager em = world.EntityManager;

            // --- Server hits this frame ---
            while (AsteroidDamageBridge.TryDequeue(out Entity rock))
            {
                if (!TryReadLiveRock(em, rock, out AsteroidState state))
                    continue;
                _laserHealth.Remove(rock);
                ShowDamage(rock, state.Health, state.MaxHealth);
            }

            PruneLaserHealth(em);
            if (_live.Count > 0)
                UpdateBars(em, visualizer);
        }

        /// <summary>Shows or refreshes the bar for one rock and restarts its idle clock.</summary>
        void ShowDamage(Entity rock, float health, float maxHealth)
        {
            Bar bar = FindOrRent(rock);
            bar.LastDamageTime = Time.unscaledTime;
            bar.Ratio = Mathf.Clamp01(health / Mathf.Max(1f, Mathf.Max(health, maxHealth)));
        }

        /// <summary>Follows each rock, fades idle bars, and returns finished ones.</summary>
        void UpdateBars(EntityManager em, EcsWorldVisualizer visualizer)
        {
            Camera cam = Camera.main;
            Quaternion rotation = TheatricalWorldSpaceLabelRotation.GameplayTopDownLocalRotation;
            Vector3 screenDown = Vector3.back;
            if (TheatricalWorldSpaceLabelRotation.IsTheatricalEngaged()
                && TheatricalWorldSpaceLabelRotation.TryGetBillboard(out Quaternion billboard, out Vector3 screenUp))
            {
                rotation = billboard;
                screenDown = -screenUp;
            }

            float now = Time.unscaledTime;
            for (int i = _live.Count - 1; i >= 0; i--)
            {
                Bar bar = _live[i];
                float fade = (now - bar.LastDamageTime - HoldSeconds) / FadeSeconds;
                if (fade >= 1f
                    || !TryReadLiveRock(em, bar.Rock, out _)
                    || !visualizer.TryGetProxy(bar.Rock, out GameObject proxy)
                    || !proxy.activeInHierarchy)
                {
                    Release(i);
                    continue;
                }

                Pose(bar, proxy.transform, cam, rotation, screenDown);
                Paint(bar, 1f - Mathf.Clamp01(fade));
                if (!bar.Root.gameObject.activeSelf)
                    bar.Root.gameObject.SetActive(true);
            }
        }

        static void Pose(Bar bar, Transform rock, Camera cam, Quaternion rotation, Vector3 screenDown)
        {
            // Half the displacement is the average lump height. The full value leaves a
            // visible gap under big rocks.
            float radius = Mathf.Abs(rock.lossyScale.x)
                * (BodyCollisionMath.AsteroidMeshBaseRadius
                   + BodyCollisionMath.AsteroidVisualDisplacementLocal * 0.5f);
            float width = Mathf.Clamp(radius * WidthPerRadius, MinWidth, MaxWidth);

            Vector3 position = rock.position + screenDown * (radius + GapBelowRock + BarHeight * 0.5f);
            float scale = 1f;
            float texel = 0.025f;
            if (cam != null)
            {
                Transform lens = cam.transform;
                Vector3 toCamera = lens.position - position;

                // World size of one edge texel, so the soft edge is EdgePixels wide at any zoom.
                float depth = Mathf.Max(0.01f, -Vector3.Dot(toCamera, lens.forward));
                float viewHeight = 2f * depth * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
                texel = EdgePixels * viewHeight / Mathf.Max(1, cam.pixelHeight);

                float t = Mathf.Min(0.5f, DepthLift / Mathf.Max(0.01f, toCamera.magnitude));
                position += toCamera * t;
                scale = 1f - t;
            }

            // One local unit is one sprite texel. Y flip matches the other top-down plates.
            float unit = texel * scale;
            bar.Root.SetPositionAndRotation(position, rotation);
            bar.Root.localScale = new Vector3(unit, -unit, unit);

            float fillWidth = width * bar.Ratio;
            SetSize(bar.Outline, width + OutlinePad * 2f, BarHeight + OutlinePad * 2f, texel);
            SetSize(bar.Track, width, BarHeight, texel);
            SetSize(bar.Fill, fillWidth, BarHeight, texel);
            bar.Fill.enabled = fillWidth > 0f;
            bar.Fill.transform.localPosition = new Vector3((fillWidth - width) * 0.5f / texel, 0f, 0f);
        }

        /// <summary>
        /// Sizes one layer in world units. The half-opaque line of the soft edge sits one texel
        /// inside the quad, so the quad is one texel larger on each side.
        /// </summary>
        static void SetSize(SpriteRenderer layer, float width, float height, float texel)
        {
            var size = new Vector2(width / texel + 2f, height / texel + 2f);
            // A new size rebuilds the sliced mesh. Skip float noise.
            if ((layer.size - size).sqrMagnitude > 1e-6f)
                layer.size = size;
        }

        static void Paint(Bar bar, float alpha)
        {
            Color fill = bar.Ratio >= HealthHighRatio ? FillHigh
                : bar.Ratio >= HealthLowRatio ? FillMid
                : FillLow;
            bar.Outline.color = WithAlpha(OutlineColor, alpha);
            bar.Track.color = WithAlpha(TrackColor, alpha);
            bar.Fill.color = WithAlpha(fill, alpha);
        }

        static Color WithAlpha(Color color, float alpha)
        {
            color.a = alpha;
            return color;
        }

        /// <summary>
        /// True while the rock exists, has HP, and has not been hidden by a kill.
        /// Per-entity reads only — never a full asteroid gather.
        /// </summary>
        static bool TryReadLiveRock(EntityManager em, Entity rock, out AsteroidState state)
        {
            state = default;
            if (rock == Entity.Null || !em.Exists(rock)
                || !em.HasComponent<AsteroidState>(rock)
                || em.HasComponent<AsteroidClientCulledTag>(rock))
                return false;

            state = em.GetComponentData<AsteroidState>(rock);
            return state.IsAliveForCombat;
        }

        void PruneLaserHealth(EntityManager em)
        {
            if (_laserHealth.Count == 0)
                return;

            _staleScratch.Clear();
            foreach (var entry in _laserHealth)
            {
                if (!TryReadLiveRock(em, entry.Key, out _))
                    _staleScratch.Add(entry.Key);
            }

            for (int i = 0; i < _staleScratch.Count; i++)
                _laserHealth.Remove(_staleScratch[i]);
        }

        // --- Bar pool ---

        Bar FindOrRent(Entity rock)
        {
            int oldest = 0;
            for (int i = 0; i < _live.Count; i++)
            {
                if (_live[i].Rock == rock)
                    return _live[i];
                if (_live[i].LastDamageTime < _live[oldest].LastDamageTime)
                    oldest = i;
            }

            if (_live.Count >= MaxBars)
                Release(oldest);

            Bar bar = _idle.Count > 0 ? _idle.Pop() : CreateBar();
            bar.Rock = rock;
            _live.Add(bar);
            return bar;
        }

        void Release(int index)
        {
            Bar bar = _live[index];
            _live.RemoveAt(index);
            bar.Rock = Entity.Null;
            bar.Root.gameObject.SetActive(false);
            _idle.Push(bar);
        }

        void ClearAll()
        {
            for (int i = _live.Count - 1; i >= 0; i--)
                Release(i);
            _laserHealth.Clear();
            AsteroidDamageBridge.Clear();
        }

        /// <summary>Builds one hidden bar. <see cref="UpdateBars"/> shows it once it has a pose.</summary>
        Bar CreateBar()
        {
            var root = new GameObject("AsteroidHealthBar");
            root.SetActive(false);
            root.transform.SetParent(transform, false);
            return new Bar
            {
                Root = root.transform,
                Outline = CreateLayer(root.transform, "Outline", SortingOrder),
                Track = CreateLayer(root.transform, "Track", SortingOrder + 1),
                Fill = CreateLayer(root.transform, "Fill", SortingOrder + 2),
            };
        }

        static SpriteRenderer CreateLayer(Transform parent, string name, int sortingOrder)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var renderer = go.AddComponent<SpriteRenderer>();
            renderer.sprite = GetSprite();
            renderer.drawMode = SpriteDrawMode.Sliced;
            renderer.sharedMaterial = GetMaterial();
            renderer.sortingOrder = sortingOrder;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.allowOcclusionWhenDynamic = false;
            renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            return renderer;
        }

        /// <summary>
        /// White sprite with a transparent one-texel rim, one local unit per texel. Bilinear
        /// filtering turns the rim into the soft edge. The slice border is two texels because
        /// the ramp ends halfway into the second one, and a stretched ramp would blur the bar.
        /// </summary>
        static Sprite GetSprite()
        {
            if (s_sprite != null)
                return s_sprite;

            const int dim = 8;
            var texture = new Texture2D(dim, dim, TextureFormat.RGBA32, false)
            {
                name = "AsteroidHealthBarTex",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0,
            };

            var pixels = new Color32[dim * dim];
            for (int y = 0; y < dim; y++)
            {
                for (int x = 0; x < dim; x++)
                {
                    bool rim = x == 0 || y == 0 || x == dim - 1 || y == dim - 1;
                    pixels[y * dim + x] = new Color32(255, 255, 255, rim ? (byte)0 : (byte)255);
                }
            }

            texture.SetPixels32(pixels);
            texture.Apply(false, true);

            s_sprite = Sprite.Create(
                texture,
                new Rect(0f, 0f, dim, dim),
                new Vector2(0.5f, 0.5f),
                1f,
                0,
                SpriteMeshType.FullRect,
                new Vector4(2f, 2f, 2f, 2f));
            s_sprite.name = "AsteroidHealthBarSprite";
            return s_sprite;
        }

        static Material GetMaterial()
        {
            if (s_material != null)
                return s_material;

            Shader shader = Shader.Find("Sprites/Default");
            if (shader == null)
                shader = Shader.Find("Universal Render Pipeline/2D/Sprite-Unlit-Default");
            if (shader == null)
                shader = Shader.Find("Hidden/InternalErrorShader");
            s_material = new Material(shader)
            {
                name = "AsteroidHealthBar",
                renderQueue = (int)RenderQueue.Overlay,
            };
            return s_material;
        }
    }
}
