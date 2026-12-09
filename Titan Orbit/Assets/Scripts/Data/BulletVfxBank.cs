using System;
using System.Collections.Generic;
using System.Reflection;
using TitanOrbit.Core;
using UnityEngine;
using UnityEngine.Serialization;

namespace TitanOrbit.Data
{
    /// <summary>
    /// [HYBRID] Single project-wide projectile VFX bank (Sci-Fi Arsenal team-colored prefabs).
    /// One asset at <c>Resources/BulletVfxBank</c> so Editor and player builds share the same file
    /// (no Data + Resources duplicate to keep in sync).
    /// <para>
    /// Categories come from Demo Prefabs folders (Darts, Plasma, Rockets, Fireballs, …).
    /// Players press <b>B</b> to cycle <c>ShipLoadoutState.RuntimeBulletIndex</c> through them.
    /// Each category maps to a <see cref="BulletBankProfile"/> and team-colored prefabs. Loaded by
    /// <see cref="Game.BulletVfxDriver"/>. Presentation only — hit detection stays server-side.
    /// </para>
    /// <para>
    /// Inspector scale knobs (bank-wide + per category):
    /// <list type="bullet">
    /// <item><b>Global Visual Scale Multiplier</b> (bank) — shrink/grow every bullet VFX.</item>
            /// <item><b>Upgrade Visual Scale Multiplier</b> — not applied. Gun tracer size is
            /// fire power ÷ <b>Bullet Reference Fire Power</b> (default 4), then the global scale.
            /// Missiles use the store-rocket size for that fire power.</item>
            /// <item><b>Per-category</b> multipliers are not applied to tracer size.</item>
            /// </list>
            /// Drawn gun size is that fire-power ratio times <b>Global Visual Scale Multiplier</b>.
    /// </para>
    /// </summary>
    [CreateAssetMenu(fileName = "BulletVfxBank", menuName = "Titan Orbit/Bullet VFX Bank")]
    public class BulletVfxBank : ScriptableObject
    {
        /// <summary>[UNITY] Sole asset path — Resources so builds can <see cref="Resources.Load"/>.</summary>
        public const string ResourcesAssetPath = "Assets/Resources/BulletVfxBank.asset";

        /// <summary>Name passed to <see cref="Resources.Load"/> (no folder / extension).</summary>
        public const string ResourcesLoadName = "BulletVfxBank";

        /// <summary>
        /// One row in the bank — name, team-colored prefabs, gameplay profile, and optional
        /// per-family scale overrides (default 1 = same as bank-wide knobs).
        /// </summary>
        [Serializable]
        public class Category
        {
            public string categoryName = "Darts";

            // --- Per-family scale (relative to bank-wide knobs; 1 = 100%) ---
            [Header("Visual scale (this category)")]
            [Tooltip("Relative to bank Global Visual Scale. 1 = 100% (same as bank); 0.5 = half that family.")]
            public float globalVisualScaleMultiplier = 1f;

            [Tooltip("Relative to bank Upgrade Visual Scale. 1 = 100% of bank upgrade growth; 0.5 = half.")]
            public float upgradeVisualScaleMultiplier = 1f;

            public List<GameObject> prefabs = new List<GameObject>();
            public BulletBankProfile profile = new BulletBankProfile();
        }

        [SerializeField] List<Category> categories = new List<Category>();
        [SerializeField] GameObject fallbackImpactPrefab;

        [Header("Visual scale (all categories)")]
        [Tooltip("Multiplies every spawned bullet / impact VFX after per-shot fire-power scale. 1 = authored size; 0.25 = quarter size.")]
        [FormerlySerializedAs("visualScaleMultiplier")]
        [SerializeField] float globalVisualScaleMultiplier = 0.25f;

        [Tooltip("Not applied. Tracer size is fire power ÷ Bullet Reference Fire Power, then Global Visual Scale.")]
        [SerializeField] float upgradeVisualScaleMultiplier = 0.5f;

        [Tooltip("Gun and sniper tracer size is this shot's fire power divided by this number. Snipers then multiply by the Mega Ship Catalog Weapon Sniper bank scale. Missiles use the store-rocket size for that fire power. Lasers, turrets, and ramming do not use it.")]
        [Min(0.01f)]
        [SerializeField] float bulletReferenceFirePower = 4f;

        /// <summary>Bank-wide global VFX size on spawned instances.</summary>
        public float GlobalVisualScaleMultiplier => Mathf.Max(0.05f, globalVisualScaleMultiplier);

        /// <summary>
        /// Kept on the asset. Tracer scale does not read it — size is fire power ÷ reference,
        /// then <see cref="GlobalVisualScaleMultiplier"/>.
        /// </summary>
        public float UpgradeVisualScaleMultiplier => Mathf.Clamp01(upgradeVisualScaleMultiplier);

        /// <summary>
        /// Divisor for ship-bullet tracer size: fire power ÷ this.
        /// Inspector field on this asset. A missing or non-positive value uses 4.
        /// </summary>
        public float BulletReferenceFirePower =>
            bulletReferenceFirePower > 0.01f ? bulletReferenceFirePower : 4f;

        /// <summary>[LEGACY] Alias of <see cref="GlobalVisualScaleMultiplier"/> for older call sites.</summary>
        public float VisualScaleMultiplier => GlobalVisualScaleMultiplier;

        public int CategoryCount => categories != null ? categories.Count : 0;

        static BulletVfxBank s_Cached;

        /// <summary>
        /// Loads the single Resources bank (Editor + player builds). No Data/ folder duplicate.
        /// Cached after the first resolve — <c>Resources.Load</c> of this asset walks particle
        /// prefabs and is ~1ms on dedicated (stripped meshes), × live PD turrets = SLOW-MO.
        /// </summary>
        public static BulletVfxBank LoadDefault()
        {
            if (s_Cached != null)
                return s_Cached;

            // --- One asset only (Resources) ---
            s_Cached = Resources.Load<BulletVfxBank>(ResourcesLoadName);
#if UNITY_EDITOR
            if (s_Cached == null)
                s_Cached = UnityEditor.AssetDatabase.LoadAssetAtPath<BulletVfxBank>(ResourcesAssetPath);
#endif
            return s_Cached;
        }

        /// <summary>
        /// Finds a category index by designer <see cref="Category.categoryName"/> (case-insensitive).
        /// Used by drones: Fighter → "Bullets", Mining → "Darts".
        /// </summary>
        /// <param name="categoryName">Row name from the bank Inspector.</param>
        /// <param name="index">Zero-based category index when found.</param>
        /// <returns>True when a matching non-empty category exists.</returns>
        public bool TryGetCategoryIndexByName(string categoryName, out int index)
        {
            index = 0;
            if (categories == null || string.IsNullOrWhiteSpace(categoryName))
                return false;

            for (int i = 0; i < categories.Count; i++)
            {
                var cat = categories[i];
                if (cat == null || string.IsNullOrEmpty(cat.categoryName))
                    continue;
                if (string.Equals(cat.categoryName, categoryName, System.StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Per-category global scale relative to the bank knob. Missing/zero serializes as 1 (100%).
        /// </summary>
        /// <param name="index">Category index (<c>RuntimeBulletIndex</c>).</param>
        public float GetCategoryGlobalVisualScaleMultiplier(int index)
        {
            // --- Resolve category override (default 100%) ---
            if (!TryGetCategory(index, out Category cat))
                return 1f;

            // [UNITY] Existing assets may lack the new fields → float defaults to 0. Treat as 1.
            float v = cat.globalVisualScaleMultiplier;
            if (v <= 0.001f)
                v = 1f;
            return Mathf.Max(0.05f, v);
        }

        /// <summary>
        /// Per-category upgrade-growth scale relative to the bank knob. Missing/zero → 1 (100%).
        /// </summary>
        /// <param name="index">Category index (<c>RuntimeBulletIndex</c>).</param>
        public float GetCategoryUpgradeVisualScaleMultiplier(int index)
        {
            if (!TryGetCategory(index, out Category cat))
                return 1f;

            float v = cat.upgradeVisualScaleMultiplier;
            if (v <= 0.001f)
                v = 1f;
            return Mathf.Max(0f, v);
        }

        /// <summary>
        /// Bank global × category global — what <see cref="Entities.BulletVisualFactory"/> multiplies by.
        /// </summary>
        public float GetCombinedGlobalVisualScaleMultiplier(int index) =>
            GlobalVisualScaleMultiplier * GetCategoryGlobalVisualScaleMultiplier(index);

        /// <summary>
        /// Bank upgrade × category upgrade — growth factor for <see cref="Simulation.BulletVisualScale"/>.
        /// </summary>
        public float GetCombinedUpgradeVisualScaleMultiplier(int index) =>
            UpgradeVisualScaleMultiplier * GetCategoryUpgradeVisualScaleMultiplier(index);

        /// <summary>True when <paramref name="index"/> points at a non-null category row.</summary>
        bool TryGetCategory(int index, out Category cat)
        {
            cat = null;
            if (categories == null || index < 0 || index >= categories.Count)
                return false;
            cat = categories[index];
            return cat != null;
        }

#if UNITY_EDITOR
        /// <summary>
        /// [EDITOR] Migrates missing category scale fields (0) to 1 so the Inspector shows 100%.
        /// </summary>
        void OnValidate()
        {
            if (categories == null)
                return;
            for (int i = 0; i < categories.Count; i++)
            {
                Category cat = categories[i];
                if (cat == null)
                    continue;
                if (cat.globalVisualScaleMultiplier <= 0.001f)
                    cat.globalVisualScaleMultiplier = 1f;
                if (cat.upgradeVisualScaleMultiplier <= 0.001f)
                    cat.upgradeVisualScaleMultiplier = 1f;
            }
        }
#endif

        /// <summary>
        /// Display name for B-key cycle feedback (category row name, e.g. "Darts", "Plasma").
        /// Returns empty string when the index is out of range.
        /// </summary>
        /// <param name="index">Zero-based category index from <c>ShipLoadoutState.RuntimeBulletIndex</c>.</param>
        public string GetCategoryName(int index)
        {
            if (categories == null || index < 0 || index >= categories.Count)
                return string.Empty;

            var cat = categories[index];
            if (cat == null || string.IsNullOrEmpty(cat.categoryName))
                return $"Bank {index}";

            return cat.categoryName;
        }

        /// <summary>
        /// Wraps <see cref="GetCategoryName"/> for callers that prefer a bool success check.
        /// </summary>
        public bool TryGetCategoryName(int index, out string name)
        {
            name = GetCategoryName(index);
            return !string.IsNullOrEmpty(name);
        }

        /// <summary>
        /// Picks a prefab from category <paramref name="index"/> whose name contains the team color token.
        /// Falls back to first non-null prefab in the category.
        /// </summary>
        public GameObject GetBankPrefab(int index, TeamId team)
        {
            if (categories == null || index < 0 || index >= categories.Count)
                return null;

            var cat = categories[index];
            if (cat?.prefabs == null || cat.prefabs.Count == 0)
                return null;

            string colorName = GetColorNameForTeam(team);
            foreach (GameObject prefab in cat.prefabs)
            {
                if (prefab != null && prefab.name.IndexOf(colorName, StringComparison.OrdinalIgnoreCase) >= 0)
                    return prefab;
            }

            foreach (GameObject prefab in cat.prefabs)
            {
                if (prefab != null)
                    return prefab;
            }

            return null;
        }

        /// <summary>Sci-Fi Arsenal projectile particle child prefab for in-flight tracer.</summary>
        public GameObject GetProjectileVisualPrefab(int index, TeamId team)
        {
            GameObject bankPrefab = GetBankPrefab(index, team);
            return TryGetSciFiParticlePrefab(bankPrefab, "projectileParticle");
        }

        /// <summary>Muzzle flash prefab at fire time.</summary>
        public GameObject GetMuzzlePrefab(int index, TeamId team)
        {
            GameObject bankPrefab = GetBankPrefab(index, team);
            return TryGetSciFiParticlePrefab(bankPrefab, "muzzleParticle");
        }

        /// <summary>Impact burst prefab on hit; uses <see cref="fallbackImpactPrefab"/> when bank has none.</summary>
        public GameObject GetImpactPrefab(int index, TeamId team)
        {
            GameObject bankPrefab = GetBankPrefab(index, team);
            GameObject impact = TryGetSciFiParticlePrefab(bankPrefab, "impactParticle");
            return impact != null ? impact : fallbackImpactPrefab;
        }

        /// <summary>Gameplay profile paired with VFX category index (damage multipliers, burn, etc.).</summary>
        public bool TryGetProfile(int index, out BulletBankProfile profile)
        {
            profile = null;
            if (categories == null || index < 0 || index >= categories.Count)
                return false;

            var cat = categories[index];
            if (cat == null)
                return false;

            profile = cat.profile ?? new BulletBankProfile();
            return true;
        }

        /// <summary>[TITAN-ORBIT] Maps <see cref="TeamId"/> to Sci-Fi Arsenal color token in prefab names.</summary>
        static string GetColorNameForTeam(TeamId team)
        {
            switch (team)
            {
                case TeamId.TeamA: return "Red";
                case TeamId.TeamB: return "Blue";
                case TeamId.TeamC: return "Green";
                case TeamId.TeamD: return "Yellow";
                case TeamId.TeamE: return "Purple";
                default: return "Blue";
            }
        }

        /// <summary>
        /// Sci-Fi Arsenal lives in Assembly-CSharp; TitanOrbit.Data cannot reference it directly.
        /// Read public prefab fields from <c>SciFiProjectileScript</c> via reflection.
        /// </summary>
        static GameObject TryGetSciFiParticlePrefab(GameObject bankPrefab, string fieldName)
        {
            if (bankPrefab == null || string.IsNullOrEmpty(fieldName))
                return null;

            foreach (MonoBehaviour script in bankPrefab.GetComponents<MonoBehaviour>())
            {
                if (script == null || script.GetType().Name != "SciFiProjectileScript")
                    continue;

                FieldInfo field = script.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public);
                return field?.GetValue(script) as GameObject;
            }

            return null;
        }

    }
}
