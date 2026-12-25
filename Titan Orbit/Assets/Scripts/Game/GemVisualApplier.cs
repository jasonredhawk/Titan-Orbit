using System.Collections.Generic;
using TitanOrbit.Data;
using TitanOrbit.Simulation;
using UnityEngine;
using UnityEngine.Rendering;

namespace TitanOrbit.Game
{
    /// <summary>
    /// [HYBRID] Builds and configures gem crystal GameObject shells for
    /// <see cref="GemVisualPool"/> and networked gem proxies in <see cref="EcsWorldVisualizer"/>.
    /// <para>
    /// Hot path is <see cref="TryCreateGemVisual"/> → pool Rent (no Instantiates).
    /// Cold path is <see cref="TryCreateGemVisualRaw"/> (Instantiates + strip + shared tint)
    /// used only when the pool must grow. Render only — sim value lives on ECS <c>GemState</c>.
    /// Gem GOs are created only after networked gem ghosts Instantiates (server pose/velocity).
    /// </para>
    /// </summary>
    public static class GemVisualApplier
    {
        const string DefaultGemPrefabPath = "Assets/Prefabs/Gem.prefab";

        /// <summary>Resources path for player builds (<c>Assets/Resources/Gem.prefab</c>).</summary>
        const string DefaultGemResourcesName = "Gem";

        /// <summary>
        /// Ordinary crystal colour from <see cref="AsteroidSettings.DefaultGemColor"/>.
        /// Alpha is only correct when URP Lit keywords/blend state are set together — see
        /// <see cref="ApplyGemTint"/>.
        /// </summary>
        static Color StandardGemTintColor => GemVisualTintColors.Standard;

        /// <summary>Last ordinary tint written onto the shared standard materials.</summary>
        static Color s_appliedStandardTint;

        /// <summary>True after <see cref="SyncStandardGemTint"/> has written a colour.</summary>
        static bool s_standardTintApplied;

        /// <summary>
        /// [TITAN-ORBIT] Extra-yield gem tint (NGO bonusGemTintColor ≈ yellow). Cosmetic only —
        /// same pickup as the red crystal.
        /// </summary>
        static readonly Color BonusGemTintColor = GemVisualTintColors.TerritoryBonus;

        /// <summary>
        /// [TITAN-ORBIT] Top-miner 5% tint — ice blue, never yellow, so it cannot be
        /// mistaken for a triangle extra sitting on the same rock.
        /// </summary>
        static readonly Color MinerCommanderTintColor = GemVisualTintColors.MinerCommander;

        /// <summary>
        /// Shared tinted material for normal (red) gem proxies.
        /// </summary>
        static Material s_sharedTintedGemMaterial;

        /// <summary>Shared yellow material for territory bonus gems.</summary>
        static Material s_sharedBonusTintedGemMaterial;

        /// <summary>Shared blue material for top-miner command-bonus gems.</summary>
        static Material s_sharedMinerTintedGemMaterial;

        /// <summary>
        /// Colour while this viewer cannot scoop the crystal yet (own spill penalty, or
        /// another ship's asteroid-destroy first dibs). One shared material — grind dumps
        /// must not allocate a material per crystal.
        /// </summary>
        public static readonly Color DisabledGemColor = Color.white;

        /// <summary>Alpha once that same gem may be scooped again.</summary>
        public const float SelfPickupReadyAlpha = 1f;

        /// <summary>Shared white material for crystals this viewer cannot scoop yet.</summary>
        static Material s_disabledWhite;

        static Material s_readyStandard;
        static Material s_readyBonus;
        static Material s_readyMiner;

        /// <summary>True after <see cref="EnsureSharedTintReady"/> finished material + keyword setup.</summary>
        static bool s_tintReady;

        /// <summary>
        /// Faceted crystal shader with a tight highlight and fresnel rim. URP Lit stayed
        /// matte against the dark space sky.
        /// </summary>
        static Shader s_gemCrystalShader;

        /// <summary>MonoBehaviour types removed so the proxy is a pure visual shell.</summary>
        static readonly HashSet<string> StripComponentNames = new HashSet<string>
        {
            "NetworkObject",
            "NetworkBehaviour",
            "ToroidalRenderer",
            "Gem",
        };

        /// <summary>
        /// [UNITY] Domain reload safety — drop static material reference across Play Mode.
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            s_sharedTintedGemMaterial = null;
            s_sharedBonusTintedGemMaterial = null;
            s_sharedMinerTintedGemMaterial = null;
            s_disabledWhite = null;
            s_readyStandard = null;
            s_readyBonus = null;
            s_readyMiner = null;
            s_tintReady = false;
            s_standardTintApplied = false;
            s_appliedStandardTint = default;
            s_gemCrystalShader = null;
        }

        /// <summary>
        /// Rents a gem visual from <see cref="GemVisualPool"/> (preferred hot path).
        /// Grows the pool via Instantiates only when idle stock is empty.
        /// </summary>
        /// <param name="gemPrefab">Crystal mesh prefab — remembered by the pool for growth.</param>
        /// <param name="gemValue">Authoritative gem value — drives visual scale only.</param>
        /// <param name="instance">Active GameObject, or null on failure.</param>
        /// <returns>True when a visual is ready to place.</returns>
        public static bool TryCreateGemVisual(GameObject gemPrefab, float gemValue, out GameObject instance) =>
            TryCreateGemVisual(gemPrefab, gemValue, GemVisualTint.Standard, out instance);

        /// <summary>Rents a gem visual and applies red or yellow from the legacy bonus flag.</summary>
        public static bool TryCreateGemVisual(
            GameObject gemPrefab, float gemValue, bool isBonusGem, out GameObject instance) =>
            TryCreateGemVisual(
                gemPrefab,
                gemValue,
                isBonusGem ? GemVisualTint.TerritoryBonus : GemVisualTint.Standard,
                out instance);

        /// <summary>
        /// Rents a gem visual and applies red, yellow (triangle), or blue (top miner).
        /// </summary>
        public static bool TryCreateGemVisual(
            GameObject gemPrefab, float gemValue, GemVisualTint tint, out GameObject instance)
        {
            GemVisualPool.EnsurePrefab(gemPrefab);
            if (!GemVisualPool.TryRent(gemValue, out instance, "GemTagProxy"))
                return false;
            ApplyGemTint(instance, tint);
            return true;
        }

        /// <summary>
        /// Cold Instantiates path used by the pool when it must grow.
        /// Prefer <see cref="TryCreateGemVisual"/> from gameplay code.
        /// </summary>
        /// <param name="gemPrefab">Source prefab (may include Rigidbody — stripped here).</param>
        /// <param name="gemValue">Initial scale value.</param>
        /// <param name="immediateStrip">
        /// When true, uses DestroyImmediate for physics/network components so PhysX never
        /// registers the proxy (pool growth / prewarm). Gameplay Rent never Instantiates.
        /// </param>
        /// <param name="instance">Created GameObject (caller parents/activates).</param>
        public static bool TryCreateGemVisualRaw(
            GameObject gemPrefab,
            float gemValue,
            bool immediateStrip,
            out GameObject instance)
        {
            instance = null;
            if (gemPrefab == null)
                return false;

            // --- Instantiates legacy prefab and strip sim/network components ---
            instance = Object.Instantiate(gemPrefab);
            instance.name = "GemTagProxy";
            StripForProxy(instance, immediateStrip);
            ApplyGemTint(instance, GemVisualTint.Standard);
            float scale = ComputeVisualScale(gemValue);
            instance.transform.localScale = Vector3.one * scale;
            return true;
        }

        /// <summary>
        /// Re-applies shared tint on an already-rented gem proxy (pool shells start red).
        /// </summary>
        public static void ApplyTintForBonusFlag(GameObject root, bool isBonusGem) =>
            ApplyGemTint(root, isBonusGem ? GemVisualTint.TerritoryBonus : GemVisualTint.Standard);

        /// <summary>Re-applies red, yellow, or blue on an already-rented gem proxy.</summary>
        public static void ApplyTint(GameObject root, GemVisualTint tint) =>
            ApplyGemTint(root, tint);

        /// <summary>
        /// Local view of a gem this ship cannot scoop yet. Blocked crystals are
        /// <see cref="DisabledGemColor"/>; once the delay on
        /// <see cref="GemExplosionSettings"/> elapses they return to their tint at
        /// <see cref="SelfPickupReadyAlpha"/>. Ships that may already pull stay on the shared tint.
        /// </summary>
        public static void ApplySelfPickupConsumeAlpha(GameObject root, GemVisualTint tint, bool blocked)
        {
            if (root == null)
                return;

            var renderer = root.GetComponentInChildren<Renderer>();
            if (renderer == null)
                return;

            EnsureConsumeAlphaMaterials(renderer);
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            Material material = ResolveConsumeAlphaMaterial(tint, blocked);
            if (material != null)
                renderer.sharedMaterial = material;
        }

        /// <summary>
        /// [TITAN-ORBIT] Builds the shared URP tint material (and warms keywords) before combat.
        /// Called from <see cref="GemVisualPool.Prewarm"/> so the first Rent does not hitch.
        /// </summary>
        /// <param name="gemPrefab">Prefab whose MeshRenderer supplies the source material.</param>
        public static void EnsureSharedTintReady(GameObject gemPrefab)
        {
            if (s_tintReady
                && s_sharedTintedGemMaterial != null
                && s_sharedBonusTintedGemMaterial != null
                && s_sharedMinerTintedGemMaterial != null)
                return;

            if (gemPrefab == null)
                gemPrefab = LoadDefaultGemPrefab();
            if (gemPrefab == null)
                return;

            // --- Build shared materials from prefab without leaving a visible GO ---
            // Instantiates briefly so we can read MeshRenderer.sharedMaterial, then destroy.
            var probe = Object.Instantiate(gemPrefab);
            probe.name = "GemTintProbe";
            probe.SetActive(false);
            ApplyGemTint(probe, GemVisualTint.Standard);
            ApplyGemTint(probe, GemVisualTint.TerritoryBonus);
            ApplyGemTint(probe, GemVisualTint.MinerCommander);
            Object.Destroy(probe);

            // --- Force URP to compile the transparent variant off the destroy frame ---
            // [UNITY] Creating a Material alone does not compile shader variants; a tiny draw does.
            // We park an invisible quad with the shared material for one frame via a warm camera
            // is heavy — instead create a disabled renderer that ShaderVariantCollection would
            // cover. Practical fallback: assign material on an active hidden mesh once.
            if (s_sharedTintedGemMaterial != null)
            {
                var warm = GameObject.CreatePrimitive(PrimitiveType.Quad);
                warm.name = "GemTintShaderWarm";
                warm.hideFlags = HideFlags.HideAndDontSave;
                var col = warm.GetComponent<Collider>();
                if (col != null)
                    Object.Destroy(col);
                var renderer = warm.GetComponent<Renderer>();
                if (renderer != null)
                {
                    renderer.sharedMaterial = s_sharedTintedGemMaterial;
                    // Off-camera but active so the first real gem is not the first draw.
                    warm.transform.position = new Vector3(0f, -10000f, 0f);
                }

                Object.Destroy(warm, 0.5f);
            }

            s_tintReady = s_sharedTintedGemMaterial != null;
        }

        /// <summary>
        /// Shared red / yellow gem tint materials after <see cref="EnsureSharedTintReady"/>.
        /// Join-load graphics warmup draws these with a hidden camera so the first crystal
        /// is not the first URP transparent compile.
        /// </summary>
        /// <param name="normal">Red crystal tint, or null if tint setup has not run.</param>
        /// <param name="bonus">Yellow bonus-gem tint, or null if tint setup has not run.</param>
        /// <returns>True when both shared materials exist.</returns>
        public static bool TryGetSharedTintMaterials(out Material normal, out Material bonus)
        {
            normal = s_sharedTintedGemMaterial;
            bonus = s_sharedBonusTintedGemMaterial;
            return normal != null && bonus != null;
        }

        /// <summary>Maps gem value to uniform local scale via inverse lerp between min and max value.</summary>
        public static float ComputeVisualScale(float gemValue) =>
            GemPresentationScale.ComputeVisualScale(gemValue);

        /// <summary>
        /// Value scale × lifetime shrink (original: full size until last 3s, then linear to zero).
        /// </summary>
        /// <param name="gemValue">Authoritative gem value.</param>
        /// <param name="spawnServerTime">Ghosted <c>GemState.SpawnServerTime</c> (ServerTick seconds).</param>
        /// <param name="nowServerTime">Current ServerTick seconds (via <c>PlanetGemMoonOrbitClock</c>).</param>
        public static float ComputeLifetimeVisualScale(float gemValue, float spawnServerTime, float nowServerTime)
        {
            float baseScale = ComputeVisualScale(Mathf.Max(0.25f, gemValue));
            if (spawnServerTime <= 0f)
                return baseScale;

            var settings = GemExplosionSettingsCache.ResolveOrDefault();
            float mul = GemExplosionMath.LifetimeScaleMultiplier(
                spawnServerTime,
                nowServerTime,
                settings.GemLifetimeSeconds,
                settings.GemShrinkDurationSeconds);
            return baseScale * mul;
        }

        /// <summary>
        /// Estimated world diameter when proxy mesh bounds are unavailable.
        /// [TITAN-ORBIT] Treats visual scale as diameter when the mesh is ~1 unit across at scale 1.
        /// </summary>
        public static float ComputeVisualDiameter(float gemValue) =>
            ComputeVisualScale(gemValue);

        /// <summary>
        /// World-space XZ diameter of a gem proxy for tractor-beam mouth sizing.
        /// Prefers local mesh bounds × lossy scale so a spinning crystal does not inflate
        /// the axis-aligned world AABB (which made the beam mouth wider than the gem).
        /// </summary>
        /// <param name="proxy">Hybrid gem GameObject (may be null).</param>
        /// <param name="gemValue">Fallback value curve when mesh is missing.</param>
        /// <returns>World diameter on the play plane (XZ).</returns>
        public static float ReadWorldDiameter(GameObject proxy, float gemValue)
        {
            if (proxy != null)
            {
                // --- Path A: local mesh size × uniform scale (rotation-stable) ---
                // [UNITY] renderer.bounds is a world AABB — a diamond spun 45° grows that box
                // even though the crystal silhouette stays the same. Tractor mouths used that
                // inflated width and looked larger than the gem.
                var meshFilter = proxy.GetComponentInChildren<MeshFilter>();
                if (meshFilter != null && meshFilter.sharedMesh != null)
                {
                    Vector3 localSize = meshFilter.sharedMesh.bounds.size;
                    Vector3 lossy = proxy.transform.lossyScale;
                    float worldX = localSize.x * Mathf.Abs(lossy.x);
                    float worldZ = localSize.z * Mathf.Abs(lossy.z);
                    float fromMesh = Mathf.Max(worldX, worldZ);
                    if (fromMesh > 0.01f)
                        return fromMesh;
                }

                // --- Path B: renderer local bounds when MeshFilter is absent ---
                var renderer = proxy.GetComponentInChildren<Renderer>();
                if (renderer != null)
                {
                    Vector3 localSize = renderer.localBounds.size;
                    Vector3 lossy = proxy.transform.lossyScale;
                    float worldX = localSize.x * Mathf.Abs(lossy.x);
                    float worldZ = localSize.z * Mathf.Abs(lossy.z);
                    float fromRenderer = Mathf.Max(worldX, worldZ);
                    if (fromRenderer > 0.01f)
                        return fromRenderer;
                }
            }

            return ComputeVisualDiameter(gemValue);
        }

        /// <summary>
        /// Tints the gem mesh red, yellow (triangle), or blue (top miner) with URP Lit alpha.
        /// Uses three shared materials (no per-Instantiates Material alloc).
        /// </summary>
        /// <param name="root">Gem proxy root (may have a child MeshRenderer).</param>
        /// <param name="tint">Which command / territory colour this crystal should read as.</param>
        static void ApplyGemTint(GameObject root, GemVisualTint tint)
        {
            var renderer = root.GetComponentInChildren<Renderer>();
            if (renderer == null)
                return;

            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;

            // --- Build shared tinted materials once from the prefab's sharedMaterial ---
            if (s_sharedTintedGemMaterial == null
                || s_sharedBonusTintedGemMaterial == null
                || s_sharedMinerTintedGemMaterial == null)
            {
                Material source = renderer.sharedMaterial != null
                    ? renderer.sharedMaterial
                    : renderer.material;
                if (s_sharedTintedGemMaterial == null)
                {
                    s_sharedTintedGemMaterial = new Material(source)
                    {
                        name = "TitanOrbit_GemTinted_Shared",
                    };
                    ConfigureUrpTransparentTint(s_sharedTintedGemMaterial, StandardGemTintColor);
                    s_appliedStandardTint = StandardGemTintColor;
                    s_standardTintApplied = true;
                }

                if (s_sharedBonusTintedGemMaterial == null)
                {
                    s_sharedBonusTintedGemMaterial = new Material(source)
                    {
                        name = "TitanOrbit_GemBonusTinted_Shared",
                    };
                    ConfigureUrpTransparentTint(s_sharedBonusTintedGemMaterial, BonusGemTintColor);
                }

                if (s_sharedMinerTintedGemMaterial == null)
                {
                    s_sharedMinerTintedGemMaterial = new Material(source)
                    {
                        name = "TitanOrbit_GemMinerTinted_Shared",
                    };
                    ConfigureUrpTransparentTint(s_sharedMinerTintedGemMaterial, MinerCommanderTintColor);
                }

                EnsureConsumeAlphaMaterials(renderer);
            }

            // Inspector edits on AsteroidSettings retint every ordinary crystal that shares this material.
            SyncStandardGemTint();

            // [UNITY] sharedMaterial — all gems of a tint class share one Material.
            if (tint == GemVisualTint.MinerCommander)
                renderer.sharedMaterial = s_sharedMinerTintedGemMaterial;
            else if (tint == GemVisualTint.TerritoryBonus)
                renderer.sharedMaterial = s_sharedBonusTintedGemMaterial;
            else
                renderer.sharedMaterial = s_sharedTintedGemMaterial;
        }

        /// <summary>
        /// One shared white material, plus one full-alpha material per tint for when the
        /// delay ends. Built once from the prefab shader so a grind burst does not clone
        /// a material per gem.
        /// </summary>
        static void EnsureConsumeAlphaMaterials(Renderer renderer)
        {
            if (s_disabledWhite != null && s_readyStandard != null)
                return;

            Material source = s_sharedTintedGemMaterial != null
                ? s_sharedTintedGemMaterial
                : renderer.sharedMaterial;
            if (source == null)
                return;

            if (s_disabledWhite == null)
                s_disabledWhite = CreateSharedTint(source, "TitanOrbit_GemTinted_DisabledWhite", DisabledGemColor);
            if (s_readyStandard == null)
                s_readyStandard = CreateSharedTint(source, "TitanOrbit_GemTinted_SelfReady", WithAlpha(StandardGemTintColor, SelfPickupReadyAlpha));
            if (s_readyBonus == null)
                s_readyBonus = CreateSharedTint(source, "TitanOrbit_GemBonusTinted_SelfReady", WithAlpha(BonusGemTintColor, SelfPickupReadyAlpha));
            if (s_readyMiner == null)
                s_readyMiner = CreateSharedTint(source, "TitanOrbit_GemMinerTinted_SelfReady", WithAlpha(MinerCommanderTintColor, SelfPickupReadyAlpha));
        }

        static Material ResolveConsumeAlphaMaterial(GemVisualTint tint, bool blocked)
        {
            if (blocked)
                return s_disabledWhite;

            if (tint == GemVisualTint.MinerCommander)
                return s_readyMiner;
            if (tint == GemVisualTint.TerritoryBonus)
                return s_readyBonus;
            return s_readyStandard;
        }

        /// <summary>
        /// Writes <see cref="AsteroidSettings.DefaultGemColor"/> onto the shared ordinary-gem
        /// materials when the Inspector value changed. No-op until those materials exist,
        /// and a colour compare when they already match — safe to call once per visual frame.
        /// </summary>
        public static void RefreshStandardTintFromSettings()
        {
            if (s_sharedTintedGemMaterial == null)
                return;
            SyncStandardGemTint();
        }

        /// <summary>Reconfigures shared ordinary-gem materials in place when the authored colour differs.</summary>
        static void SyncStandardGemTint()
        {
            Color tint = StandardGemTintColor;
            if (s_standardTintApplied && s_appliedStandardTint == tint)
                return;

            if (s_sharedTintedGemMaterial != null)
                ConfigureUrpTransparentTint(s_sharedTintedGemMaterial, tint);
            if (s_readyStandard != null)
                ConfigureUrpTransparentTint(s_readyStandard, WithAlpha(tint, SelfPickupReadyAlpha));

            s_appliedStandardTint = tint;
            s_standardTintApplied = true;
        }

        static Material CreateSharedTint(Material source, string name, Color tint)
        {
            var material = new Material(source) { name = name };
            ConfigureUrpTransparentTint(material, tint);
            return material;
        }

        static Color WithAlpha(Color color, float alpha)
        {
            color.a = alpha;
            return color;
        }

        /// <summary>
        /// Writes crystal tint + transparent queue onto <paramref name="material"/> (once at shared create).
        /// </summary>
        static void ConfigureUrpTransparentTint(Material material, Color tint)
        {
            EnsureCrystalShader(material);

            if (material.HasProperty("_BaseColor"))
                material.SetColor("_BaseColor", tint);
            if (material.HasProperty("_Color"))
                material.SetColor("_Color", tint);
            material.color = tint;

            // [UNITY] URP Lit needs keywords + blend + queue together — floats alone are not enough.
            if (material.HasProperty("_Surface"))
                material.SetFloat("_Surface", 1f);
            if (material.HasProperty("_Blend"))
                material.SetFloat("_Blend", 0f);
            if (material.HasProperty("_AlphaClip"))
                material.SetFloat("_AlphaClip", 0f);
            if (material.HasProperty("_Mode"))
                material.SetFloat("_Mode", 3f);

            material.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            material.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            if (material.HasProperty("_SrcBlendAlpha"))
                material.SetInt("_SrcBlendAlpha", (int)BlendMode.One);
            if (material.HasProperty("_DstBlendAlpha"))
                material.SetInt("_DstBlendAlpha", (int)BlendMode.OneMinusSrcAlpha);
            material.SetInt("_ZWrite", 0);

            material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            material.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            material.DisableKeyword("_ALPHAMODULATE_ON");
            material.SetShaderPassEnabled("ShadowCaster", false);

            material.SetOverrideTag("RenderType", "Transparent");
            material.renderQueue = (int)RenderQueue.Transparent;

            ApplyShinyCrystalLook(material);
        }

        /// <summary>
        /// Switches a cloned gem material onto the faceted crystal shader.
        /// </summary>
        static void EnsureCrystalShader(Material material)
        {
            if (s_gemCrystalShader == null)
                s_gemCrystalShader = Shader.Find("TitanOrbit/GemCrystal");
            if (s_gemCrystalShader != null && material.shader != s_gemCrystalShader)
                material.shader = s_gemCrystalShader;
        }

        /// <summary>
        /// Tight highlight, fresnel rim, and a little inner glow so tumbling facets sparkle.
        /// Shared materials only — no per-gem instance.
        /// </summary>
        static void ApplyShinyCrystalLook(Material material)
        {
            if (material.HasProperty("_SpecularPower"))
                material.SetFloat("_SpecularPower", 140f);
            if (material.HasProperty("_SpecularStrength"))
                material.SetFloat("_SpecularStrength", 3.2f);
            if (material.HasProperty("_FresnelPower"))
                material.SetFloat("_FresnelPower", 2.2f);
            if (material.HasProperty("_FresnelStrength"))
                material.SetFloat("_FresnelStrength", 1.15f);
            if (material.HasProperty("_InnerGlow"))
                material.SetFloat("_InnerGlow", 0.22f);
        }

        /// <summary>
        /// Removes physics, networking, and legacy Gem behaviours so proxy is render-only.
        /// </summary>
        /// <param name="root">Instantiated gem root.</param>
        /// <param name="immediate">
        /// [TITAN-ORBIT] Pool prewarm/growth uses DestroyImmediate so Rigidbody never enters PhysX.
        /// </param>
        public static void StripForProxy(GameObject root, bool immediate = false)
        {
            StripPhysicsAndNetworking(root, immediate);

            var components = root.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < components.Length; i++)
            {
                var component = components[i];
                if (component == null)
                    continue;
                // [HYBRID] Keep mesh/render shell; destroy gameplay and NetCode types.
                if (component is Transform || component is MeshFilter || component is Renderer)
                    continue;

                string typeName = component.GetType().Name;
                if (StripComponentNames.Contains(typeName) || typeName.Contains("Network"))
                    DestroyComponent(component, immediate);
            }
        }

        /// <summary>
        /// Strips colliders/rigidbodies/network behaviours. Local copy so pool growth can
        /// DestroyImmediate without changing ship proxy strip timing.
        /// </summary>
        static void StripPhysicsAndNetworking(GameObject root, bool immediate)
        {
            foreach (var col in root.GetComponentsInChildren<Collider>(true))
                DestroyComponent(col, immediate);
            foreach (var rb in root.GetComponentsInChildren<Rigidbody>(true))
                DestroyComponent(rb, immediate);
            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (component == null)
                    continue;
                string typeName = component.GetType().Name;
                if (typeName.Contains("Network") || typeName.Contains("Netcode") || typeName.Contains("ClientNetwork"))
                    DestroyComponent(component, immediate);
            }
        }

        /// <summary>Destroy vs DestroyImmediate for strip paths.</summary>
        static void DestroyComponent(Object component, bool immediate)
        {
            if (immediate)
                Object.DestroyImmediate(component);
            else
                Object.Destroy(component);
        }

        /// <summary>
        /// Loads default gem prefab — Editor AssetDatabase path, or <c>Resources/Gem</c> in players.
        /// </summary>
        public static GameObject LoadDefaultGemPrefab()
        {
#if UNITY_EDITOR
            var fromAssets = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(DefaultGemPrefabPath);
            if (fromAssets != null)
                return fromAssets;
#endif
            // [UNITY] Player builds cannot use AssetDatabase — Resources/Gem.prefab ships in builds.
            return Resources.Load<GameObject>(DefaultGemResourcesName);
        }
    }
}
