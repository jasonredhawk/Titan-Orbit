using System.Collections.Generic;
using SpaceGraphicsToolkit;
using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Simulation;
using Unity.Mathematics;
using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// [HYBRID] Instantiates legacy planet and asteroid prefabs as ECS presentation proxies for
    /// <see cref="EcsWorldVisualizer"/>. Strips NGO/legacy gameplay components, applies team materials,
    /// and attaches spin/moon/orbit-ring children. Render only.
    /// <para>
    /// Planet roots stay at unit scale; ECS diameter is applied to
    /// <see cref="PlanetVisualBody"/> so labels / moons / defense pads use true world sizes.
    /// </para>
    /// Also refreshes existing planet proxies in place when ghosted level/ownership changes
    /// (<see cref="RefreshPlanetVisualAppearance"/>) — required under TransformQuarantine because
    /// the old DrawPlanets rebuild path is no longer called.
    /// </summary>
    public static class WorldBodyVisualApplier
    {
        /// <summary>[UNITY] Name passed to <see cref="Resources.Load"/> (no folder / extension).</summary>
        const string ResourcesLoadName = "PlanetMaterialPool";

        /// <summary>MonoBehaviour types removed so proxies never run legacy planet sim.</summary>
        static readonly HashSet<string> StripComponentNames = new HashSet<string>
        {
            "NetworkObject",
            "NetworkBehaviour",
            "ToroidalRenderer",
            "Planet",
            "HomePlanet",
            "PlanetOrbitZone",
            "PlanetGemMoon",
            "PlanetRingsDrawer",
            "HomePlanetRingsDrawer",
            "PlanetOrbitZone",
            "OrbitZoneVisual",
            "Asteroid",
        };

        public static bool TryCreatePlanetVisual(
            GameObject homePrefab,
            GameObject neutralPrefab,
            PlanetMaterialPool materialPool,
            bool isHome,
            TeamId team,
            int planetLevel,
            int planetId,
            float worldScale,
            out GameObject instance,
            int shipFamilyConfigIndex = -1)
        {
            instance = null;
            GameObject prefab = isHome ? homePrefab : neutralPrefab;
            if (prefab == null)
                prefab = neutralPrefab != null ? neutralPrefab : homePrefab;
            if (prefab == null)
                return false;

            instance = Object.Instantiate(prefab);
            instance.name = isHome ? "HomePlanetProxy" : "PlanetTagProxy";
            StripForProxy(instance);
            RemoveUiChildren(instance);
            ApplyPlanetMaterial(instance, materialPool, isHome, team, planetId, shipFamilyConfigIndex);

            // Unit-scale root + scaled PlanetVisualBody (mesh / rings). Labels + moon stay on root.
            float size = Mathf.Max(0.25f, worldScale);
            Transform visualBody = PlanetVisualBody.EnsureAndApplyScale(instance, size);
            EnsurePlanetSpin(instance, visualBody);
            ApplyNeutralSurfaceWater(instance, planetId, isHome, ClientMapHydrateCache.MatchSeed, materialPool);

            var stats = instance.GetComponent<PlanetWorldStatsLabel>();
            if (stats == null)
                stats = instance.AddComponent<PlanetWorldStatsLabel>();
            stats.Configure(planetId);

            var moon = instance.GetComponent<PlanetGemMoonVisualProxy>();
            if (moon == null)
                moon = instance.AddComponent<PlanetGemMoonVisualProxy>();
            Material moonMaterial = CreateGemMoonMaterial(
                instance, materialPool, isHome, team, planetId, shipFamilyConfigIndex);
            moon.Configure(size, planetLevel, isHome, planetId, moonMaterial, team);
            EnsureOrbitRingVisual(instance, visualBody, size, planetLevel, team, isHome, planetId);
            MatchPresentationRoot.Adopt(instance);
            return true;
        }

        /// <summary>
        /// Reconfigures an existing planet GameObject proxy when ghosted <c>PlanetState</c> changes
        /// (gem deposit level-up, ownership capture) without Destroy+Instantiate.
        /// <para>
        /// [HYBRID] [TITAN-ORBIT] Under TransformQuarantine the visualizer cannot run the old
        /// <c>DrawPlanets</c> full gather that rebuilt proxies on <c>PlanetVisualKey</c> mismatch.
        /// Call this from the known-proxy sync path instead — per-entity reads only, no map scan.
        /// </para>
        /// </summary>
        /// <param name="instance">Existing planet proxy root created by <see cref="TryCreatePlanetVisual"/>.</param>
        /// <param name="materialPool">Team/home surface materials; used when <paramref name="materialsChanged"/>.</param>
        /// <param name="isHome">Homeworld flag from ghosted planet state.</param>
        /// <param name="team">Ownership team — tints rings and (when changed) surface/moon materials.</param>
        /// <param name="planetLevel">Current planet level — drives Saturn-style decorative ring band count.</param>
        /// <param name="planetId">Stable planet id for material seed and moon registry.</param>
        /// <param name="worldScale">ECS <c>LocalTransform.Scale</c> (world diameter).</param>
        /// <param name="materialsChanged">
        /// True when home/team identity changed (capture). Level-only updates skip material rebuild.
        /// </param>
        /// <param name="shipFamilyConfigIndex">
        /// Ghosted family index for neutral skins from <see cref="PlanetShipFamilyConfig"/>.
        /// </param>
        public static void RefreshPlanetVisualAppearance(
            GameObject instance,
            PlanetMaterialPool materialPool,
            bool isHome,
            TeamId team,
            int planetLevel,
            int planetId,
            float worldScale,
            bool materialsChanged,
            int shipFamilyConfigIndex = -1)
        {
            // --- Guard ---
            // [STANDARD] Caller may hold a destroyed Unity object if prune raced this frame.
            if (instance == null)
                return;

            worldScale = Mathf.Max(0.25f, worldScale);

            // Keep unit root + body scale in sync when ECS diameter changes.
            Transform visualBody = PlanetVisualBody.EnsureAndApplyScale(instance, worldScale);
            EnsurePlanetSpin(instance, visualBody);
            ApplyNeutralSurfaceWater(instance, planetId, isHome, ClientMapHydrateCache.MatchSeed, materialPool);

            // --- Surface material (capture / home identity only) ---
            // [TITAN-ORBIT] Level-up does not change the planet surface — only ring band count.
            if (materialsChanged)
                ApplyPlanetMaterial(instance, materialPool, isHome, team, planetId, shipFamilyConfigIndex);

            // --- Moon (orbit radius uses level; shield/tint uses team) ---
            // [HYBRID] Pass null material on level-only refresh so Configure keeps the existing mat.
            // moon.Configure also repaints the moon gem requirement from this planetLevel.
            var moon = instance.GetComponent<PlanetGemMoonVisualProxy>();
            if (moon != null)
            {
                Material moonMaterial = materialsChanged
                    ? CreateGemMoonMaterial(instance, materialPool, isHome, team, planetId, shipFamilyConfigIndex)
                    : null;
                moon.Configure(worldScale, planetLevel, isHome, planetId, moonMaterial, team);
            }

            // --- Gem requirement on the planet label ---
            // Same level-up pass as the moon. LateUpdate would catch it a frame later;
            // this call paints NEXT / 3200 in the frame the ghost level changes.
            var planetStats = instance.GetComponent<PlanetWorldStatsLabel>();
            if (planetStats != null)
                planetStats.RefreshGemRequirement();

            // --- Decorative level bands + people-transfer orbit ring (under scaled body) ---
            EnsureOrbitRingVisual(instance, visualBody, worldScale, planetLevel, team, isHome, planetId);
        }

        /// <summary>
        /// Attaches <see cref="PlanetSpinVisualProxy"/> to the scaled visual body (not the unit root).
        /// Strips a legacy spin component from the root if an older proxy still has one.
        /// </summary>
        static void EnsurePlanetSpin(GameObject planetRoot, Transform visualBody)
        {
            if (planetRoot == null)
                return;

            // Legacy: spin used to live on the scaled root — remove so it cannot reparent moon/labels.
            var legacyRootSpin = planetRoot.GetComponent<PlanetSpinVisualProxy>();
            if (legacyRootSpin != null)
                Object.Destroy(legacyRootSpin);

            if (visualBody == null)
                visualBody = PlanetVisualBody.EnsureAndApplyScale(planetRoot, 1f);
            if (visualBody == null)
                return;

            if (visualBody.GetComponent<PlanetSpinVisualProxy>() == null)
                visualBody.gameObject.AddComponent<PlanetSpinVisualProxy>();
        }

        /// <summary>
        /// Ensures a <c>PlanetRings</c> child under the scaled visual body with
        /// <see cref="PlanetOrbitRingVisual"/>, configured from the current planet state.
        /// Draw matrix uses the body so local radii (<c>world / planetSize</c>) stay correct.
        /// </summary>
        static void EnsureOrbitRingVisual(
            GameObject planetRoot,
            Transform visualBody,
            float planetSize,
            int planetLevel,
            TeamId team,
            bool isHome,
            int planetId)
        {
            if (planetRoot == null)
                return;

            if (visualBody == null)
                visualBody = PlanetVisualBody.EnsureAndApplyScale(planetRoot, planetSize);
            if (visualBody == null)
                return;

            // --- Find or create rings under the scaled body ---
            // Migrate a legacy PlanetRings that still hangs on the unit root.
            Transform ringsRoot = visualBody.Find("PlanetRings");
            if (ringsRoot == null)
            {
                Transform legacy = planetRoot.transform.Find("PlanetRings");
                if (legacy != null)
                {
                    legacy.SetParent(visualBody, false);
                    ringsRoot = legacy;
                }
            }

            if (ringsRoot == null)
            {
                var ringsGo = new GameObject("PlanetRings");
                ringsGo.transform.SetParent(visualBody, false);
                ringsRoot = ringsGo.transform;
            }

            var ringVisual = ringsRoot.GetComponent<PlanetOrbitRingVisual>();
            if (ringVisual == null)
                ringVisual = ringsRoot.gameObject.AddComponent<PlanetOrbitRingVisual>();
            // Body transform carries planetScale — same contract as the old scaled root.
            ringVisual.Configure(visualBody, planetSize, planetLevel, team, isHome, planetId);
        }

        public static Material CreateGemMoonMaterial(
            GameObject planetRoot,
            PlanetMaterialPool pool,
            bool isHome,
            TeamId team,
            int planetId,
            int shipFamilyConfigIndex = -1)
        {
            Material baseMat = TryGetPlanetSurfaceMaterial(planetRoot);
            if (baseMat == null)
                baseMat = ResolvePlanetMaterial(pool, isHome, team, planetId, shipFamilyConfigIndex);
            if (baseMat == null)
                return null;

            var moonMat = new Material(baseMat);

            if (!isHome && team != TeamId.None && pool != null)
            {
                Material neutralMat = ResolvePlanetMaterial(
                    pool, isHome: false, TeamId.None, planetId, shipFamilyConfigIndex);
                if (neutralMat != null)
                {
                    Color neutralBase = GetMaterialColor(neutralMat);
                    Color teamColor = team.ToColor();
                    Color tinted = Color.Lerp(neutralBase, teamColor, 0.2f);
                    if (moonMat.HasProperty("_Color"))
                        moonMat.SetColor("_Color", tinted);
                    if (moonMat.HasProperty("_BaseColor"))
                        moonMat.SetColor("_BaseColor", tinted);
                }
            }

            StripWaterFromGemMoonMaterial(moonMat);
            return moonMat;
        }

        static Material TryGetPlanetSurfaceMaterial(GameObject planetRoot)
        {
            // --- Attempt resolution ---
            if (planetRoot == null)
                return null;

            var sgtPlanet = planetRoot.GetComponentInChildren<SgtPlanet>(true);
            if (sgtPlanet != null && sgtPlanet.Material != null)
                return sgtPlanet.Material;

            foreach (var renderer in planetRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null || renderer is ParticleSystemRenderer)
                    continue;
                if (renderer.gameObject.name.Contains("GemMoonVisual"))
                    continue;
                if (renderer.sharedMaterial != null)
                    return renderer.sharedMaterial;
            }

            return null;
        }

        public static void StripWaterFromGemMoonMaterial(Material material)
        {
            // --- Strip components ---
            if (material == null)
                return;
            if (material.HasProperty("_HasWater"))
                material.SetFloat("_HasWater", 0f);
            if (material.HasProperty("_WaterLevel"))
                material.SetFloat("_WaterLevel", -2f);
        }

        static Color GetMaterialColor(Material material)
        {
            // --- Compute value ---
            if (material == null)
                return Color.white;
            if (material.HasProperty("_BaseColor"))
                return material.GetColor("_BaseColor");
            if (material.HasProperty("_Color"))
                return material.GetColor("_Color");
            return Color.white;
        }

        const float MinAsteroidRadius = 0.35f;
        const float BaseTextureTiling = 8f;
        const float TextureScaleRandomMin = 0.12f;
        const float TextureScaleRandomMax = 7f;
        const float BumpScaleMin = 0.15f;
        const float BumpScaleMax = 5f;
        const float DisplacementMin = 0.025f;
        const float DetailTilingMin = 12f;
        const float DetailTilingMax = 140f;

        static readonly int ShaderIdTiling = Shader.PropertyToID("_Tiling");
        static readonly int ShaderIdBumpScale = Shader.PropertyToID("_BumpScale");
        static readonly int ShaderIdDetailTiling = Shader.PropertyToID("_DetailTiling");
        static readonly int ShaderIdColor = Shader.PropertyToID("_Color");
        static readonly int ShaderIdBaseColor = Shader.PropertyToID("_BaseColor");

        /// <summary>
        /// One draw material per (source, team). PC URP has the SRP Batcher on, and the planet
        /// shader keeps <c>_Color</c> in <c>UnityPerMaterial</c>, so a MaterialPropertyBlock tint
        /// never reaches the rock. Five shared instances cover every asteroid of that team.
        /// </summary>
        static readonly Dictionary<AsteroidTintMaterialKey, Material> s_AsteroidTeamMaterials =
            new Dictionary<AsteroidTintMaterialKey, Material>(8);

        struct AsteroidTintMaterialKey : System.IEquatable<AsteroidTintMaterialKey>
        {
            public int SourceId;
            public byte Team;

            public bool Equals(AsteroidTintMaterialKey other) =>
                SourceId == other.SourceId && Team == other.Team;

            public override bool Equals(object obj) =>
                obj is AsteroidTintMaterialKey other && Equals(other);

            public override int GetHashCode() => (SourceId * 397) ^ Team;
        }

        /// <summary>[UNITY] Domain reload drops runtime team-material instances and shared asteroid meshes.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetAsteroidTeamMaterials()
        {
            s_AsteroidTeamMaterials.Clear();
            s_WebGlAsteroidMeshes = null;
            RegisterWebGlSharedMeshHooks();
        }

        public static bool TryCreateAsteroidVisual(
            GameObject asteroidPrefab,
            Vector3 worldPosition,
            float worldScale,
            out GameObject instance)
        {
            instance = null;
            if (asteroidPrefab == null)
                return false;

            // Prefab must be visual-only (SgtPlanet). Legacy NGO/Asteroid/ToroidalRenderer slots
            // on the source prefab log "referenced script is missing" during Instantiate itself —
            // StripForProxy cannot silence that; keep Assets/Prefabs/Asteroid.prefab clean.
            instance = Object.Instantiate(asteroidPrefab);
            instance.name = "AsteroidTagProxy";
            StripForProxy(instance);

            float target = Mathf.Max(0.25f, worldScale);
            instance.transform.localScale = Vector3.one * target;
            instance.transform.position = worldPosition;

            // --- Spin pivot first, then surface variation ---
            // [HYBRID] AsteroidSpinVisualProxy migrates root SgtPlanet under AsteroidSpinPivot.
            // ApplyAsteroidSurfaceVariation uses GetComponentInChildren — it must run AFTER
            // migrate so tiling / bump / displacement hit the visible body, not a destroyed root.
            EnsureAsteroidSpin(instance, worldPosition);
            ApplyAsteroidSurfaceVariation(instance, worldPosition, target);
            MatchPresentationRoot.Adopt(instance);
            return true;
        }

        /// <summary>
        /// Attaches <see cref="AsteroidSpinVisualProxy"/> and seeds a random tumble axis/speed
        /// from <paramref name="worldPosition"/>. Safe to call when the component already exists.
        /// </summary>
        /// <param name="root">Hybrid asteroid proxy root.</param>
        /// <param name="worldPosition">Spawn position used as a stable RNG seed.</param>
        public static void EnsureAsteroidSpin(GameObject root, Vector3 worldPosition)
        {
            // --- Ensure setup ---
            if (root == null)
                return;

            var spin = root.GetComponent<AsteroidSpinVisualProxy>();
            if (spin == null)
                spin = root.AddComponent<AsteroidSpinVisualProxy>();
            spin.Configure(worldPosition);
        }

        /// <summary>
        /// [TITAN-ORBIT] NGO <c>Asteroid.SetTerritoryHighlight</c> — lerp SgtPlanet <c>_Color</c> toward
        /// team color (0.7 blend) when the rock sits inside a territory triangle; restore when None.
        /// Caller resolves overlap (prefer local team) via
        /// <see cref="PlanetConnectionGraphLogic.ResolveAsteroidTintTeam"/> before calling.
        /// Caches the original material on first call via <see cref="AsteroidTerritoryTintCache"/>.
        /// <para>
        /// The color is baked into a shared per-team material. PC URP keeps the SRP Batcher on, and
        /// the planet shader stores <c>_Color</c> in <c>UnityPerMaterial</c>, so a property-block
        /// write alone leaves every rock the neutral Barren color inside a team triangle.
        /// The property block is still updated so WebGL (batcher off) matches the same color.
        /// </para>
        /// </summary>
        /// <param name="root">Asteroid hybrid proxy root.</param>
        /// <param name="team">Display territory team, or <see cref="TeamId.None"/> to clear.</param>
        /// <returns>
        /// True when the material write succeeded (or was already applied). False when
        /// <c>SgtPlanet</c> is missing — caller must <b>not</b> latch success or tint stays stuck forever.
        /// </returns>
        public static bool ApplyAsteroidTerritoryTint(GameObject root, TeamId team)
        {
            if (root == null)
                return false;

            var cache = root.GetComponent<AsteroidTerritoryTintCache>();
            if (cache == null)
                cache = root.AddComponent<AsteroidTerritoryTintCache>();

            var sgt = FindLiveAsteroidPlanet(root);
            if (sgt == null || sgt.Material == null)
                return false;

            // --- Cache the shared prefab material once (never a team clone) ---
            if (!cache.HasOriginal || cache.OriginalMaterial == null)
            {
                Material current = sgt.Material;
                if (current != null && !IsAsteroidTeamTintMaterial(current))
                    cache.OriginalMaterial = current;
                if (cache.OriginalMaterial == null)
                    return false;

                cache.OriginalColor = ReadMaterialColor(cache.OriginalMaterial);
                cache.HasOriginal = true;
            }

            Color color = team == TeamId.None
                ? cache.OriginalColor
                : Color.Lerp(cache.OriginalColor, team.ToColor(), 0.7f);

            Material draw = team == TeamId.None
                ? cache.OriginalMaterial
                : GetAsteroidTeamMaterial(cache.OriginalMaterial, team, color);
            if (draw == null)
                return false;

            // --- Skip identical writes ---
            if (cache.AppliedTeam == team && sgt.Material == draw)
                return true;

            if (sgt.Material != draw)
                sgt.Material = draw;

            // WebGL draws asteroids with the property block (SRP Batcher forced off).
            sgt.Properties.SetColor(ShaderIdColor, color);
            cache.AppliedTeam = team;
            return true;
        }

        /// <summary>Neutral <c>_Color</c> / <c>_BaseColor</c> on the prefab material.</summary>
        static Color ReadMaterialColor(Material material)
        {
            if (material == null)
                return new Color(0.5f, 0.5f, 0.5f, 1f);
            if (material.HasProperty(ShaderIdColor))
                return material.GetColor(ShaderIdColor);
            if (material.HasProperty(ShaderIdBaseColor))
                return material.GetColor(ShaderIdBaseColor);
            return new Color(0.5f, 0.5f, 0.5f, 1f);
        }

        /// <summary>True when <paramref name="material"/> is one of the shared team clones.</summary>
        static bool IsAsteroidTeamTintMaterial(Material material)
        {
            if (material == null)
                return false;
            foreach (var pair in s_AsteroidTeamMaterials)
            {
                if (pair.Value == material)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Shared team draw material cloned from <paramref name="source"/>. All rocks of one
        /// team share it so we do not allocate a material per asteroid.
        /// </summary>
        static Material GetAsteroidTeamMaterial(Material source, TeamId team, Color color)
        {
            if (source == null || team == TeamId.None)
                return source;

            var key = new AsteroidTintMaterialKey
            {
                SourceId = source.GetInstanceID(),
                Team = (byte)team,
            };
            if (s_AsteroidTeamMaterials.TryGetValue(key, out Material existing) && existing != null)
                return existing;

            var copy = new Material(source)
            {
                name = source.name + " " + team,
            };
            if (copy.HasProperty(ShaderIdColor))
                copy.SetColor(ShaderIdColor, color);
            if (copy.HasProperty(ShaderIdBaseColor))
                copy.SetColor(ShaderIdBaseColor, color);
            s_AsteroidTeamMaterials[key] = copy;
            return copy;
        }

        /// <summary>
        /// The spin migrate leaves the prefab <see cref="SgtPlanet"/> on the root until
        /// end of frame, and adds the one that actually draws under AsteroidBody.
        /// <see cref="GameObject.GetComponentInChildren{T}"/> hits the doomed root first
        /// and would bind the share onto a component that is about to be destroyed.
        /// The body then LateUpdates with no bucket and Instantiates its own mesh.
        /// </summary>
        static SgtPlanet FindLiveAsteroidPlanet(GameObject root)
        {
            if (root == null)
                return null;

            Transform body = FindNamedChild(root.transform, "AsteroidBody");
            if (body != null)
            {
                SgtPlanet onBody = body.GetComponent<SgtPlanet>();
                if (onBody != null)
                    return onBody;
            }

            return root.GetComponentInChildren<SgtPlanet>(true);
        }

        static Transform FindNamedChild(Transform root, string childName)
        {
            if (root == null)
                return null;
            if (root.name == childName)
                return root;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindNamedChild(root.GetChild(i), childName);
                if (found != null)
                    return found;
            }

            return null;
        }

        /// <summary>Same Barren asteroid texture for every rock; vary UV scale, normals, and displacement per instance.</summary>
        static void ApplyAsteroidSurfaceVariation(GameObject root, Vector3 worldPosition, float rawSize)
        {
            // --- Apply changes ---
            if (rawSize < 0.01f)
                return;

            var sgt = FindLiveAsteroidPlanet(root);
            if (sgt == null)
                return;

            int seed = unchecked((int)((long)(worldPosition.x * 1000) * 73856093
                ^ (long)(worldPosition.z * 1000) * 19349663
                ^ (long)(worldPosition.y * 100) * 83492791));
            var rng = new System.Random(seed);

            if (sgt.Material != null && sgt.Material.HasProperty(ShaderIdTiling))
            {
                float sizeTiling = BaseTextureTiling * (rawSize / MinAsteroidRadius);
                float scaleMul = Mathf.Lerp(TextureScaleRandomMin, TextureScaleRandomMax, (float)rng.NextDouble());
                sgt.Properties.SetFloat(ShaderIdTiling, sizeTiling * scaleMul);

                if (sgt.Material.HasProperty(ShaderIdBumpScale))
                {
                    float bump = Mathf.Lerp(BumpScaleMin, BumpScaleMax, (float)rng.NextDouble());
                    sgt.Properties.SetFloat(ShaderIdBumpScale, bump);
                }

                if (sgt.Material.HasProperty(ShaderIdDetailTiling))
                {
                    float detailTiling = Mathf.Lerp(DetailTilingMin, DetailTilingMax, (float)rng.NextDouble());
                    sgt.Properties.SetFloat(ShaderIdDetailTiling, detailTiling);
                }
            }

            // Share the mesh even when the material has no _Tiling. Missing tiling only
            // skips UV variation. A private Geosphere50 per rock filled ~2.1 GB and abort("OOM").
            // The property block above is what the WebGL draw actually uses. Planets bake those
            // values into a material instance; asteroids do not, so a null block draws nothing.
            if (Application.platform == RuntimePlatform.WebGLPlayer)
            {
                AssignSharedAsteroidMesh(sgt, rng);
                return;
            }

            if (sgt.Material == null || !sgt.Material.HasProperty(ShaderIdTiling))
                return;

            sgt.Displacement = Mathf.Lerp(
                DisplacementMin, BodyCollisionMath.AsteroidVisualDisplacementLocal, (float)rng.NextDouble());
            sgt.DirtyMesh();
        }

        const int WebGlAsteroidMeshBuckets = 6;

        static Mesh[] s_WebGlAsteroidMeshes;

        /// <summary>
        /// SgtPlanet asks here when a WebGL asteroid loses its share. One mesh per bucket.
        /// A private Geosphere per rock is the abort("OOM") path.
        /// </summary>
        static void RegisterWebGlSharedMeshHooks()
        {
            SgtPlanet.ResolveWebGlSharedBucket = ResolveWebGlSharedBucket;
            SgtPlanet.NotifySharedMeshDestroyed = ClearWebGlBucketForMesh;
            TitanOrbit.NetCode.TitanOrbitClientNetDiagnostics.CountPrivateMeshes =
                SgtPlanet.CountPrivateGeneratedMeshes;
        }

        static void EnsureWebGlAsteroidMeshSlots()
        {
            RegisterWebGlSharedMeshHooks();
            if (s_WebGlAsteroidMeshes == null)
                s_WebGlAsteroidMeshes = new Mesh[WebGlAsteroidMeshBuckets];
        }

        /// <summary>
        /// Returns the bucket mesh, building it once when the slot was cleared or never filled.
        /// </summary>
        static Mesh ResolveWebGlSharedBucket(SgtPlanet body, int bucket)
        {
            if (body == null)
                return null;

            EnsureWebGlAsteroidMeshSlots();
            if ((uint)bucket >= (uint)s_WebGlAsteroidMeshes.Length)
                return null;

            Mesh shared = s_WebGlAsteroidMeshes[bucket];
            if (shared != null)
                return shared;

            float t = WebGlAsteroidMeshBuckets <= 1
                ? 0f
                : bucket / (float)(WebGlAsteroidMeshBuckets - 1);
            body.Displacement = Mathf.Lerp(
                DisplacementMin, BodyCollisionMath.AsteroidVisualDisplacementLocal, t);
            shared = body.RebuildAsSharedMesh();
            s_WebGlAsteroidMeshes[bucket] = shared;
            return shared;
        }

        /// <summary>
        /// Drops a destroyed shared mesh from its slot. Called before Destroy so the
        /// reference still matches the live mesh.
        /// </summary>
        static void ClearWebGlBucketForMesh(Mesh mesh)
        {
            if (s_WebGlAsteroidMeshes == null || mesh == null)
                return;

            for (int i = 0; i < s_WebGlAsteroidMeshes.Length; i++)
            {
                if (ReferenceEquals(s_WebGlAsteroidMeshes[i], mesh))
                    s_WebGlAsteroidMeshes[i] = null;
            }
        }

        /// <summary>
        /// Reuses one displaced mesh per bucket. The prefab material stays Barren5.
        /// <see cref="SgtPlanet.Displacement"/> marks the mesh dirty, so the write happens
        /// only while building a bucket, and never after the share is locked.
        /// </summary>
        static void AssignSharedAsteroidMesh(SgtPlanet sgt, System.Random rng)
        {
            EnsureWebGlAsteroidMeshSlots();

            int bucket = rng.Next(WebGlAsteroidMeshBuckets);
            sgt.BindSharedMeshBucket(bucket);
            Mesh shared = s_WebGlAsteroidMeshes[bucket];
            if (shared != null)
            {
                sgt.AssignSharedGeneratedMesh(shared);
                return;
            }

            float t = bucket / (float)(WebGlAsteroidMeshBuckets - 1);
            sgt.Displacement = Mathf.Lerp(
                DisplacementMin, BodyCollisionMath.AsteroidVisualDisplacementLocal, t);
            s_WebGlAsteroidMeshes[bucket] = sgt.RebuildAsSharedMesh();
        }

        /// <summary>
        /// Salt so this roll does not share a stream with bullet-bank or placement RNG.
        /// </summary>
        const uint SurfaceWaterRollSalt = 0xA7E21u;

        /// <summary>
        /// Oceans on non-home planets. The planet shader already has water; neutral prefabs
        /// force <c>SgtPlanet.waterLevel</c> to 0, which hides it. Homes keep the authored level.
        /// Min and max come from <see cref="PlanetMaterialPool"/>.
        /// </summary>
        /// <param name="root">Planet proxy root (spin pivot may already have migrated <c>SgtPlanet</c>).</param>
        /// <param name="planetId">Stable <c>PlanetState.PlanetId</c>.</param>
        /// <param name="isHome">Home worlds are unchanged.</param>
        /// <param name="matchSeed">Map seed. Zero skips the roll so a later recipe can fill the oceans in.</param>
        /// <param name="pool">Surface pool. Null loads <c>Resources/PlanetMaterialPool</c>.</param>
        public static void ApplyNeutralSurfaceWater(
            GameObject root,
            int planetId,
            bool isHome,
            uint matchSeed,
            PlanetMaterialPool pool)
        {
            if (root == null || isHome || matchSeed == 0)
                return;

            if (pool == null)
                pool = LoadDefaultMaterialPool();

            float level = RollNeutralSurfaceWaterLevel(matchSeed, planetId, pool);
            var planets = root.GetComponentsInChildren<SgtPlanet>(true);
            for (int i = 0; i < planets.Length; i++)
            {
                SgtPlanet sgt = planets[i];
                if (sgt == null)
                    continue;
                EnsureWaterKeyword(sgt);
                sgt.WaterLevel = level;
            }
        }

        /// <summary>
        /// Deterministic ocean line for one planet on one map. Same seed, id, and pool range on every client.
        /// </summary>
        public static float RollNeutralSurfaceWaterLevel(uint matchSeed, int planetId, PlanetMaterialPool pool)
        {
            float min = pool != null ? pool.NeutralWaterLevelMin : 0.07f;
            float max = pool != null ? pool.NeutralWaterLevelMax : 0.26f;
            if (max < min)
            {
                float swap = min;
                min = max;
                max = swap;
            }

            uint salt = unchecked((uint)planetId * 2654435761u);
            uint index = matchSeed ^ salt ^ SurfaceWaterRollSalt;
            if (index == 0)
                index = 1u;
            var rng = Unity.Mathematics.Random.CreateFromIndex(index);
            return math.lerp(min, max, rng.NextFloat());
        }

        /// <summary>
        /// Family skins ship with <c>_WATER</c>. If a fallback material does not, instance it
        /// so the shared asset is not edited and other bodies keep their keyword state.
        /// </summary>
        static void EnsureWaterKeyword(SgtPlanet sgt)
        {
            Material mat = sgt.Material;
            if (mat == null || mat.IsKeywordEnabled("_WATER"))
                return;

            var instance = new Material(mat);
            instance.EnableKeyword("_WATER");
            if (instance.HasProperty("_HasWater"))
                instance.SetFloat("_HasWater", 1f);
            sgt.Material = instance;
        }

        public static void ApplyPlanetMaterial(
            GameObject root,
            PlanetMaterialPool pool,
            bool isHome,
            TeamId team,
            int planetId,
            int shipFamilyConfigIndex = -1)
        {
            // --- Apply changes ---
            Material mat = ResolvePlanetMaterial(pool, isHome, team, planetId, shipFamilyConfigIndex);
            if (mat == null)
                return;
            ApplyMaterialToSgtPlanets(root, mat);
        }

        /// <summary>
        /// Picks the planet surface material. Homes use tropical water by team.
        /// Neutrals prefer the material authored on <see cref="PlanetShipFamilyConfig"/> for
        /// <paramref name="shipFamilyConfigIndex"/> so each ship family has a recognizable skin;
        /// falls back to <c>planetId % pool</c> when the entry has no material assigned.
        /// </summary>
        static Material ResolvePlanetMaterial(
            PlanetMaterialPool pool,
            bool isHome,
            TeamId team,
            int planetId,
            int shipFamilyConfigIndex = -1)
        {
            // --- Resolve value ---
            if (pool == null)
                return null;

            // Homes keep team tropical water — family skin is for neutrals / captured planets.
            if (isHome && team != TeamId.None)
                return pool.GetMaterial(TeamToTropicalIndex(team), useWaterList: true);

            // --- Family skin from PlanetShipFamilyConfig ---
            if (shipFamilyConfigIndex > 0)
            {
                var familyConfig = Resources.Load<PlanetShipFamilyConfig>("PlanetShipFamilyConfig");
                Material familyMat = familyConfig != null
                    ? familyConfig.GetPlanetMaterialForConfigIndex(shipFamilyConfigIndex)
                    : null;
                if (familyMat != null)
                    return familyMat;
            }

            int seed = planetId != 0 ? planetId : 17;
            int index = Mathf.Abs(seed) % Mathf.Max(1, pool.Materials?.Count ?? 1);
            return pool.GetMaterial(index, useWaterList: false);
        }

        static int TeamToTropicalIndex(TeamId team)
        {
            // --- TeamToTropicalIndex ---
            switch (team)
            {
                case TeamId.TeamA: return 0;
                case TeamId.TeamB: return 1;
                case TeamId.TeamC: return 2;
                default: return 0;
            }
        }

        static void ApplyMaterialToSgtPlanets(GameObject root, Material mat)
        {
            // --- Apply changes ---
            if (mat == null)
                return;

            var sgtPlanets = root.GetComponentsInChildren<SgtPlanet>(true);
            for (int i = 0; i < sgtPlanets.Length; i++)
            {
                if (sgtPlanets[i] != null)
                    sgtPlanets[i].Material = mat;
            }

            if (sgtPlanets.Length > 0)
                return;

            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null || renderer is ParticleSystemRenderer)
                    continue;
                if (renderer.gameObject.name.Contains("PopulationText") ||
                    renderer.gameObject.name.Contains("PlanetStatsLabel"))
                    continue;
                renderer.sharedMaterial = mat;
            }
        }

        public static Material CreateLitMaterial(Color color)
        {
            // --- Create instance ---
            var shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            var mat = new Material(shader);
            mat.color = color;
            if (mat.HasProperty("_BaseColor"))
                mat.SetColor("_BaseColor", color);
            return mat;
        }

        public static void StripForProxy(GameObject root)
        {
            // --- Strip components ---
            ShipVisualApplier.StripPhysicsAndNetworking(root);

            var components = root.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < components.Length; i++)
            {
                var component = components[i];
                if (component == null)
                    continue;
                if (component is Transform || component is SgtPlanet)
                    continue;

                string typeName = component.GetType().Name;
                if (StripComponentNames.Contains(typeName))
                    Object.Destroy(component);
            }
        }

        static void RemoveUiChildren(GameObject root)
        {
            // --- RemoveUiChildren ---
            for (int i = root.transform.childCount - 1; i >= 0; i--)
            {
                Transform child = root.transform.GetChild(i);
                if (child.name.Contains("PopulationText") || child.name.Contains("PlanetStatsLabel"))
                    continue;
                if (child.GetComponent<Canvas>() != null)
                    Object.Destroy(child.gameObject);
            }
        }

        /// <summary>
        /// [UNITY] Loads the sole Resources pool — same path in Editor Play Mode and player builds.
        /// </summary>
        public static PlanetMaterialPool LoadDefaultMaterialPool()
        {
            // --- LoadDefaultMaterialPool ---
            return Resources.Load<PlanetMaterialPool>(ResourcesLoadName);
        }
    }
}
