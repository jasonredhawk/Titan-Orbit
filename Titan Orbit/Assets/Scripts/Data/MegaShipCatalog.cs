using System;
using System.Collections.Generic;
using TitanOrbit.Core;
using UnityEngine;

namespace TitanOrbit.Data
{
    /// <summary>
    /// One MEGA hull in the match-wide pool. Index is stable for the life of the asset so
    /// ghosted <c>PlanetMegaShipSlotElement.CatalogIndex</c> can resolve the same prefab on
    /// every client. Chassis id is <c>MEGA_{index:000}</c> (e.g. MEGA_007).
    /// </summary>
    [Serializable]
    public class MegaShipCatalogEntry
    {
        /// <summary>0-based index into <see cref="MegaShipCatalog.entries"/>.</summary>
        public ushort catalogIndex;

        /// <summary>Visual line this hull was drawn from (drives L7 branch 0/1/2).</summary>
        public MegaShipVisualFamily visualFamily;

        /// <summary>Orbit-menu label (prefab name when empty).</summary>
        public string displayName;

        /// <summary>Visual + mount chassis. Not a NetCode ghost — StarshipGhost stays the only ship ghost.</summary>
        public GameObject prefab;

        /// <summary>
        /// True when the designer excluded this Titan. It keeps its row and its <c>MEGA_###</c> id,
        /// but <see cref="MegaShipCatalog.IsEligibleForMatch(MegaShipCatalogEntry)"/> turns it away,
        /// so no planet offers it. Set by the Use checkbox on the Ship Families screen.
        /// </summary>
        [Tooltip("Ticked = this Titan never appears in a match. The Ship Families screen has a checkbox for it.")]
        public bool leaveOut;

        /// <summary>
        /// Theatrical 3/4 hero thumbnail for the Orbit Menu ship upgrade tree.
        /// TeamA / first fallback when <see cref="teamMenuPreviewSprites"/> has no match.
        /// </summary>
        public Sprite menuPreviewSprite;

        /// <summary>
        /// Per-team theatrical thumbs (Team A–E). Same type as regular family chassis previews.
        /// </summary>
        public List<ShipFamilyTeamMenuPreview> teamMenuPreviewSprites = new List<ShipFamilyTeamMenuPreview>();

        /// <summary>Theatrical menu sprite, preferring a team tint when available.</summary>
        public Sprite GetMenuPreviewSprite(TeamManager.Team team = TeamManager.Team.None)
        {
            if (team != TeamManager.Team.None && teamMenuPreviewSprites != null)
            {
                for (int i = 0; i < teamMenuPreviewSprites.Count; i++)
                {
                    var row = teamMenuPreviewSprites[i];
                    if (row != null && row.team == team && row.sprite != null)
                        return row.sprite;
                }
            }

            return menuPreviewSprite;
        }

        /// <summary>
        /// How many times each unique part name appears on this hull. Stats live on
        /// <see cref="MegaShipCatalog.uniqueComponents"/> — this list has no numbers.
        /// </summary>
        [Tooltip("Unique part names on this hull and how many copies. Edit stats on the catalog Unique Components list.")]
        public List<MegaShipComponentCount> componentCounts = new List<MegaShipComponentCount>();

        /// <summary>
        /// Sum of unique-component stats × counts on this prefab. Written by refresh.
        /// </summary>
        [Tooltip("Sum of unique component stats × how many times each name appears. Rewritten by Refresh.")]
        public MegaShipPartStats summedStats;

        /// <summary>
        /// True when a non-firepower summed stat is still 0. Written by refresh for
        /// tooling; the inspector hides this and uses row color instead.
        /// </summary>
        [HideInInspector]
        public bool hasMissingStats;
    }

    /// <summary>
    /// Colorize team palette for one Titan visual line (CraizanStar, GalacticLeopard, GalacticOkamoto).
    /// GalacticLeopard stores Main then Parts so renderer slot 0 / 1 map correctly.
    /// </summary>
    [Serializable]
    public class MegaShipVisualFamilyTeamMaterials
    {
        public MegaShipVisualFamily visualFamily;
        public List<ShipFamilyTeamMaterialSet> teamMaterials = new List<ShipFamilyTeamMaterialSet>();
    }

    /// <summary>
    /// Shared MEGA component-stat table plus the 90-hull pool.
    /// Regular families (AstroEagle, …) do not own these numbers — MEGAs are static
    /// (<see cref="MegaShipPartStats"/> has no Extra Level fields) and are not bottom-bar upgradable.
    /// <para>
    /// [UNITY] Loaded from <c>Resources/MegaShipCatalog</c>. Edit it on the Ship Families screen,
    /// where Update Everything adds new Titan prefabs and follows renamed parts. The menu item
    /// <c>Titan Orbit / Titan Ships / Rebuild Catalog From Folders</c> recreates the sorted,
    /// re-indexed list.
    /// </para>
    /// </summary>
    [CreateAssetMenu(fileName = "MegaShipCatalog", menuName = "Titan Orbit/Titan Ship Catalog")]
    public class MegaShipCatalog : ScriptableObject
    {
        /// <summary>Resources path used by <see cref="Load"/>.</summary>
        public const string ResourcesPath = "MegaShipCatalog";

        /// <summary>Chassis-id prefix so Titan ids never collide with <c>AstroEagle_01</c>.</summary>
        public const string ChassisIdPrefix = "MEGA_";

        /// <summary>Player-facing class name (HUD, store cards, toasts). Internal ids stay <c>MEGA_###</c>.</summary>
        public const string DisplayClassName = "Titan";

        /// <summary>Uppercase Orbit Menu tree caption for a Titan hull slot.</summary>
        public const string DisplayClassCaption = "TITAN";

        /// <summary>Short pool tag when a visual family is missing (RANK 1 fallback).</summary>
        public const string DisplayClassShort = "TITAN";

        /// <summary>
        /// Fallback contributed-gem price when a Titan hull lists no component rows.
        /// A real buy uses <see cref="GetPurchaseGemCost(MegaShipCatalogEntry)"/>, which
        /// sums each part. Gem cap on Titans is 0, so the regular 2× gem-cap formula cannot price them.
        /// </summary>
        public const float DefaultPurchaseGemCost = 1200f;

        /// <summary>
        /// Ceiling for extra intercept-lead on short MEGA guns (volley cost).
        /// Must not cut a longer barrel's authored <c>bulletRange</c> — snipers
        /// are catalogued at 40 and must fly that far. Use
        /// <see cref="ClampInterceptTravel"/> when spawning a led shot.
        /// </summary>
        public const float MaxBulletTravelDistance = 28f;

        /// <summary>
        /// Flight budget for a MEGA intercept shot. Honors the barrel's own
        /// range; <see cref="MaxBulletTravelDistance"/> only caps extra lead
        /// on shorter guns so volleys cannot fly across the map.
        /// </summary>
        public static float ClampInterceptTravel(float engageRange, float leadDistance)
        {
            float engage = Mathf.Max(0.5f, engageRange);
            float travelCap = Mathf.Max(engage, MaxBulletTravelDistance);
            return Mathf.Min(leadDistance, travelCap);
        }

        /// <summary>Default acquire + travel range for rapid MEGA guns (world units). Used by a newly created catalog.</summary>
        public const float DefaultBulletAcquireRange = 20f;

        /// <summary>Default acquire + travel range for MEGA cannons (world units).</summary>
        public const float DefaultCannonAcquireRange = 24f;

        /// <summary>Default acquire + travel range for MEGA missile launchers (world units).</summary>
        public const float DefaultMissileAcquireRange = 22f;

        /// <summary>Default acquire + travel range for MEGA snipers (world units).</summary>
        public const float DefaultSniperAcquireRange = 28f;

        /// <summary>
        /// Unique-component / type-table bank field meaning "use the named default for this
        /// weapon type" (Bullets / FireballsV2 / Rockets / Photon Bolts).
        /// </summary>
        public const int InheritTypeTableBankIndex = -1;

        /// <summary>Named <see cref="BulletVfxBank"/> default for rapid MEGA guns.</summary>
        public const string DefaultWeaponBulletBankName = "Bullets";

        /// <summary>
        /// Named <see cref="BulletVfxBank"/> default for MEGA cannons.
        /// Cannons are hitscan lasers now — this bank is unused for projectiles.
        /// The live beam is <c>CannonLaserVfx</c> (Archanor LaserStatic).
        /// </summary>
        public const string DefaultWeaponCannonBankName = "FireballsV2";

        /// <summary>
        /// Named <see cref="BulletVfxBank"/> default for MEGA missiles.
        /// Rockets stay off regular-family B-key cycle; MEGA mounts may still fire them.
        /// </summary>
        public const string DefaultWeaponMissileBankName = "Rockets";

        /// <summary>Named <see cref="BulletVfxBank"/> default for MEGA snipers (Photon Bolts, not a Titan beam).</summary>
        public const string DefaultWeaponSniperBankName = "Photon Bolts";

        /// <summary>Default tracer / VFX scale when a type-table bank scale is unset (0).</summary>
        public const float DefaultWeaponBankScale = 1f;

        /// <summary>Minimum cruise speed after summing a hull (thruster-only prefabs).</summary>
        public const float MinHullMoveSpeed = 12f;

        /// <summary>Minimum acceleration after summing a hull.</summary>
        public const float MinHullAcceleration = 8f;

        /// <summary>Minimum health after summing a hull so a MEGA is never a glass cannon.</summary>
        public const float MinHullHealth = 800f;

        /// <summary>Default energy cap when the catalog sum is still 0.</summary>
        public const float DefaultHullEnergy = 1400f;

        /// <summary>Hard cap so stale catalog sums cannot return to ~3000 energy.</summary>
        public const float MaxHullEnergy = 2200f;

        /// <summary>
        /// Last-resort energy regen floor when <see cref="runtimeMinimumStats"/> is unset.
        /// Live hulls use the catalog sum (cockpit + engines + armor), not this constant.
        /// </summary>
        public const float MinHullEnergyRegen = 1f;

        /// <summary>
        /// Last-resort energy regen when a hull sum is still 0 and
        /// <see cref="runtimeDefaultStats"/> is unset. Authored catalog defaults win.
        /// </summary>
        public const float DefaultHullEnergyRegen = 25f;

        /// <summary>Optional high-end regen hint for tooling. Live hulls are not clamped to this.</summary>
        public const float MaxHullEnergyRegen = 50f;


        /// <summary>
        /// Titans pass through asteroids. Bounce, friction, and motor-reject are skipped
        /// so a field does not slow the hull. A moving overlap destroys the rock. The hull
        /// takes the shared ram self-chip, capped by the rock's Health. A stopped touch
        /// does not destroy the rock.
        /// </summary>
        public const bool PlowsAsteroids = true;

        /// <summary>Default rock-HP → MEGA hull chip (1 = equal health).</summary>
        public const float DefaultAsteroidPlowDamageMultiplier = 1f;

        /// <summary>
        /// Default plow impact VFX multiplier. 1 = mid-size rock reads as a normal boom;
        /// hull mass and cannon fire-power do not grow this.
        /// </summary>
        public const float DefaultAsteroidPlowImpactVisualScale = 1f;

        /// <summary>Smallest plow explosion (tiny residual-HP rocks stay readable).</summary>
        public const float AsteroidPlowImpactVisualMinScale = 0.35f;

        /// <summary>Largest plow explosion (full max-size rock) before the catalog slider.</summary>
        public const float AsteroidPlowImpactVisualMaxScale = 1.4f;

        /// <summary>Legacy MEGA asteroid restitution. Unused while <see cref="PlowsAsteroids"/> is true.</summary>
        public const float AsteroidBounceRestitution = 0.06f;

        /// <summary>
        /// Bump when MEGA hull collider bake changes so already-spawned hulls rebuild once.
        /// </summary>
        public const int HullColliderRevision = 5;

        /// <summary>
        /// Last-resort troop cap floor when <see cref="runtimeMinimumStats"/> is unset.
        /// Live hulls use the catalog sum (cockpit + wings), not this constant.
        /// </summary>
        public const float MinHullPeople = 400f;

        /// <summary>
        /// Last-resort troop cap when a hull sum is still 0 and
        /// <see cref="runtimeDefaultStats"/> is unset. Authored catalog defaults win.
        /// </summary>
        public const float DefaultHullPeople = 600f;

        /// <summary>Default extra world radius around a MEGA when framing the gameplay camera.</summary>
        public const float DefaultCameraHullViewPadding = 8f;

        /// <summary>Hard cap on MEGA camera height so tracers stay readable.</summary>
        public const float DefaultCameraMaxHeight = 90f;

        /// <summary>Default extra propulsion cruise contribution (5% of every engine past the fastest).</summary>
        public const float DefaultExtraEngineSpeedPercent = 0.05f;

        /// <summary>Default MEGA turret traverse when a weapon row leaves weaponRotationSpeed at 0.</summary>
        public const float DefaultWeaponRotationSpeed = 90f;

        /// <summary>Floor on MEGA turret traverse after defaults (degrees/sec).</summary>
        public const float MinWeaponRotationSpeed = 25f;

        /// <summary>Default thruster/engine jet scale boost so MEGA VFX stays visible at family scale 0.2.</summary>
        public const float DefaultThrusterVfxScale = 5f;

        /// <summary>
        /// Whole-hull multiplier vs the previous MEGA size (<c>BodyCollisionMath.TitanHullBaseScale</c>).
        /// 0.2 is about 5× smaller. Used when a family scale is unset.
        /// </summary>
        public const float DefaultGlobalScale = 0.2f;

        static MegaShipCatalog s_instance;

        [Header("Titan bullet visual")]
        [Tooltip(
            "One switch for every Titan. On: each real cannon or gun mesh under a turret fires one shell " +
            "at the full shot size (fire power ÷ Bullet Reference Fire Power), then times this hull's " +
            "family scale so the shell shrinks with the ship. Empty objects named gun, cannon, or bullet " +
            "are skipped. Cannon count does not divide the size, and fire power does not add extra shells. " +
            "Still one round — damage and the hit stay on the single server bullet. Off: one bullet at that " +
            "same size. Missiles and lasers are unchanged.")]
        public bool splitShotBulletVisual = true;

        [Header("Unique components")]
        [Tooltip("One row per part name across all MEGA prefabs (Armor1, TurretBarrel, …). Edit here; every ship that uses the name picks it up on Refresh.")]
        public List<MegaShipComponentEntry> uniqueComponents = new List<MegaShipComponentEntry>();

        [Header("Hull pool")]
        [Tooltip("All MEGA prefabs. CatalogIndex must match list index after a rebuild.")]
        public List<MegaShipCatalogEntry> entries = new List<MegaShipCatalogEntry>();

        [Header("Economy")]
        [Tooltip("Fallback gems when a Titan hull has no component rows. Live buys sum that hull's parts. Server and UI must agree.")]
        public float purchaseGemCost = DefaultPurchaseGemCost;

        [Header("Asteroid plow")]
        [Tooltip(
            "Not applied to the rock. A moving Titan destroys the asteroid outright. " +
            "Hull chip is the shared ram self-formula, capped by the rock's remaining Health. " +
            "Kept so existing catalog assets still deserialize.")]
        [Range(0f, 5f)]
        public float asteroidPlowDamageMultiplier = DefaultAsteroidPlowDamageMultiplier;

        [Tooltip(
            "Titan plow explosion size. Boom is the rock's Health vs a mid-size rock " +
            "(not hull mass or cannon scale). 1 = default; 0.5 = half.")]
        [Range(0.1f, 2f)]
        public float asteroidPlowImpactVisualScale = DefaultAsteroidPlowImpactVisualScale;

        [Header("Presentation")]
        [Tooltip("Whole-hull scale for Craizan Star MEGAs. 1 = previous size, 0.2 ≈ 5× smaller. Applied to LocalTransform.Scale (visuals, colliders, gun pads). 0 uses the legacy global fallback.")]
        [Min(0.05f)]
        public float craizanStarScale;

        [Tooltip("Whole-hull scale for Galactic Leopard MEGAs. 1 = previous size, 0.2 ≈ 5× smaller. 0 uses the legacy global fallback.")]
        [Min(0.05f)]
        public float galacticLeopardScale;

        [Tooltip("Whole-hull scale for Galactic Okamoto MEGAs. 1 = previous size, 0.2 ≈ 5× smaller. 0 uses the legacy global fallback.")]
        [Min(0.05f)]
        public float galacticOkamotoScale;

        [Header("Component stat scale")]
        [Tooltip(
            "Multiplier on Craizan Star health, health regen, energy, and energy regen. " +
            "1 = each part contributes its catalog number. Higher compensates for fewer plates. " +
            "Fire power and the other offensive stats stay as authored. 0 uses 1.")]
        [Min(0.05f)]
        public float craizanStarStatScale;

        [Tooltip(
            "Multiplier on Galactic Leopard health, health regen, energy, and energy regen. " +
            "1 = catalog numbers. Lower pulls back a family whose hulls bolt on more plates. " +
            "Fire power is not scaled. 0 uses 1.")]
        [Min(0.05f)]
        public float galacticLeopardStatScale;

        [Tooltip(
            "Multiplier on Galactic Okamoto health, health regen, energy, and energy regen. " +
            "1 = catalog numbers. Fire power is not scaled. 0 uses 1.")]
        [Min(0.05f)]
        public float galacticOkamotoStatScale;

        /// <summary>
        /// Family stat scale when the catalog field is still 0. Unlike presentation
        /// scale, an unset stat scale must not shrink the ship — 1 keeps today's numbers.
        /// </summary>
        public const float DefaultFamilyStatScale = 1f;

        /// <summary>
        /// Legacy whole-hull scale for every MEGA. Kept as fallback when a family scale is 0
        /// so existing catalog assets that never serialized the per-family fields stay the same size.
        /// </summary>
        [HideInInspector]
        public float globalScale = DefaultGlobalScale;

        [Tooltip("Cruise speed = fastest part with moveSpeed + this fraction of every other part's moveSpeed. Any unique component that authored Move counts (wing, hull, cockpit, engine, thruster, …). Default 0.05 (5%).")]
        [Range(0f, 1f)]
        public float extraEngineSpeedPercent = DefaultExtraEngineSpeedPercent;

        [Tooltip("Legacy single 5-team list. Prefer visualFamilyTeamMaterials so CraizanStar / Leopard / Okamoto keep their own Colorize masks.")]
        public List<ShipFamilyTeamMaterialSet> teamMaterials = new List<ShipFamilyTeamMaterialSet>();

        [Tooltip("Per Titan visual line: Colorize team materials (CraizanStar_Red, GalacticLeopard Main+Parts, …).")]
        public List<MegaShipVisualFamilyTeamMaterials> visualFamilyTeamMaterials =
            new List<MegaShipVisualFamilyTeamMaterials>();

        [Tooltip("Jet VFX local scale multiplier on MEGA hulls. Compensates for a small family scale (0.2 → use ~5).")]
        [Min(0.25f)]
        public float thrusterVfxScale = DefaultThrusterVfxScale;

        [Tooltip(
            "Client-only roll-while-turning and pitch-from-accel/collision profile for every MEGA hull. " +
            "Create via Assets → Create → Titan Orbit → Ship Bank Visual Settings. " +
            "Leave empty to fall back to Resources/MegaShipBankVisualSettings, then the shared ship default.")]
        public ShipBankVisualSettings bankVisualSettings;

        [Tooltip("Field of view for theatrical (3/4 hero) orbit-menu preview renders.")]
        [Range(20f, 55f)]
        public float menuPreviewTheatricalFieldOfView = 35f;

        [Tooltip("Bounds padding when framing the theatrical menu preview camera.")]
        [Min(1f)]
        public float menuPreviewBoundsPadding = 1.15f;

        [Tooltip("Clear color behind theatrical menu preview PNGs. Default is opaque black.")]
        public Color menuPreviewBackgroundColor = Color.black;

        [Header("Titan part types")]
        [Tooltip("Rapid guns / turret barrels.")]
        public MegaShipPartStats weaponBulletStats;

        [Tooltip("Turret cannons — slower, heavier than guns.")]
        public MegaShipPartStats weaponCannonStats;

        [Tooltip("Missile / rocket launchers.")]
        public MegaShipPartStats weaponMissileStats;

        [Tooltip("Sniper — high damage, high bullet speed, very slow fire rate.")]
        public MegaShipPartStats weaponSniperStats;

        [Header("Bullet type of each kind of gun")]
        [Tooltip("BulletVfxBank category for rapid MEGA guns. Named default is Bullets.")]
        [BulletVfxBankCategory(true, "Default (Bullets)")]
        public int weaponBulletBankIndex = InheritTypeTableBankIndex;

        [Tooltip("Tracer / impact visual scale for rapid MEGA guns. 1 = default bank size. 0 uses 1.")]
        [Min(0.05f)]
        public float weaponBulletBankScale = DefaultWeaponBankScale;

        [Tooltip("BulletVfxBank category for MEGA cannons. Named default is FireballsV2.")]
        [BulletVfxBankCategory(true, "Default (FireballsV2)")]
        public int weaponCannonBankIndex = InheritTypeTableBankIndex;

        [Tooltip("Tracer / impact visual scale for MEGA cannons that still fire projectiles. 1 = default bank size. 0 uses 1.")]
        [Min(0.05f)]
        public float weaponCannonBankScale = DefaultWeaponBankScale;

        [Tooltip("BulletVfxBank category for MEGA missile launchers. Named default is Rockets (target-seeking, same as store rockets).")]
        [BulletVfxBankCategory(true, "Default (Rockets)")]
        public int weaponMissileBankIndex = InheritTypeTableBankIndex;

        [Tooltip("Multiplier on the store-rocket size for this missile's fire power. 1 = the same size as a store rocket that does that damage. 0 uses 1. Does not change damage.")]
        [Min(0.05f)]
        public float weaponMissileBankScale = DefaultWeaponBankScale;

        [Tooltip("BulletVfxBank category for MEGA snipers. Named default is Laser.")]
        [BulletVfxBankCategory(true, "Default (Laser)")]
        public int weaponSniperBankIndex = InheritTypeTableBankIndex;

        [Tooltip("Multiplier on the gun fire-power size for MEGA snipers. 1 = a shell as large as a gun of that fire power (too big at sniper power). 0.4 is about 1.5× a 25-power Titan gun. 0 uses 1. Does not change damage.")]
        [Min(0.05f)]
        public float weaponSniperBankScale = DefaultWeaponBankScale;

        [Tooltip("Cockpit / bridge — troop cap and gem cargo base live here.")]
        public MegaShipPartStats cockpitStats;

        [Tooltip("Wings — extra troops and gem cargo.")]
        public MegaShipPartStats wingStats;

        [Tooltip("Engines — slow cruise + energy pool.")]
        public MegaShipPartStats engineStats;

        [Tooltip("Thrusters — slow turn.")]
        public MegaShipPartStats thrusterStats;

        [Tooltip("Tail / fins — extra turn.")]
        public MegaShipPartStats tailStats;

        [Tooltip("Armor / body / leftover parts.")]
        public MegaShipPartStats hullStats;

        [Tooltip("Cargo / hold / storage parts on Titan hulls.")]
        public MegaShipPartStats cargoStats;

        [Header("Used when a Titan has none of a stat")]
        [Tooltip("Used in-game when a hull's summed stat is 0. Firepower stays 0. Catalog sums keep the raw 0.")]
        public MegaShipPartStats runtimeDefaultStats;

        [Header("Lowest value a Titan can have")]
        [Tooltip("Floor applied in-game after defaults. Non-zero sums below this are raised. Firepower is never floored.")]
        public MegaShipPartStats runtimeMinimumStats;

        [Header("Camera")]
        [Tooltip("Optional taller follow profile while flying a MEGA. Empty = keep family camera.")]
        public CameraFollowSettings cameraFollowSettings;

        [Tooltip("Extra world radius around a MEGA hull when framing the gameplay camera.")]
        [Min(0f)]
        public float cameraHullViewPadding = DefaultCameraHullViewPadding;

        [Tooltip("Hard cap on MEGA camera height so tracers stay readable.")]
        [Min(20f)]
        public float cameraMaxHeight = DefaultCameraMaxHeight;

        /// <summary>Loads <c>Resources/MegaShipCatalog</c> once per session.</summary>
        public static MegaShipCatalog Load()
        {
            if (s_instance == null)
                s_instance = Resources.Load<MegaShipCatalog>(ResourcesPath);
            return s_instance;
        }

        /// <summary>
        /// Clears the cached catalog instance after editor rebuilds and drops Orbit Menu
        /// MEGA power-bar maxes so the next paint re-walks the new hull list.
        /// </summary>
        public static void InvalidateCache()
        {
            s_instance = null;
            ShipFamilyPowerBarNorm.InvalidateCache();
        }

        /// <summary>Formats the stable chassis id for a catalog index (<c>MEGA_007</c>).</summary>
        public static string FormatChassisId(int catalogIndex)
        {
            return ChassisIdPrefix + catalogIndex.ToString("000");
        }

        /// <summary>True when <paramref name="chassisId"/> is a MEGA hull id.</summary>
        public static bool IsMegaChassisId(string chassisId)
        {
            return !string.IsNullOrEmpty(chassisId)
                   && chassisId.StartsWith(ChassisIdPrefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Parses <c>MEGA_007</c> into catalog index 7.</summary>
        public static bool TryParseCatalogIndex(string chassisId, out ushort catalogIndex)
        {
            catalogIndex = 0;
            if (!IsMegaChassisId(chassisId))
                return false;

            string tail = chassisId.Substring(ChassisIdPrefix.Length);
            if (!int.TryParse(tail, out int parsed) || parsed < 0 || parsed > ushort.MaxValue)
                return false;

            catalogIndex = (ushort)parsed;
            return true;
        }

        /// <summary>Looks up a hull by catalog index.</summary>
        public bool TryGetEntry(int catalogIndex, out MegaShipCatalogEntry entry)
        {
            entry = null;
            if (entries == null || catalogIndex < 0 || catalogIndex >= entries.Count)
                return false;

            entry = entries[catalogIndex];
            return entry != null;
        }

        /// <summary>Looks up a hull by <c>MEGA_###</c> chassis id.</summary>
        public bool TryGetEntryByChassisId(string chassisId, out MegaShipCatalogEntry entry)
        {
            entry = null;
            if (!TryParseCatalogIndex(chassisId, out ushort index))
                return false;
            return TryGetEntry(index, out entry);
        }

        /// <summary>Prefab for a MEGA chassis id, or null.</summary>
        public GameObject GetPrefabByChassisId(string chassisId)
        {
            return TryGetEntryByChassisId(chassisId, out MegaShipCatalogEntry entry) ? entry.prefab : null;
        }

        /// <summary>Visual line for a <c>MEGA_###</c> chassis, or false when the id is unknown.</summary>
        public bool TryGetVisualFamily(string chassisId, out MegaShipVisualFamily family)
        {
            family = default;
            if (!TryGetEntryByChassisId(chassisId, out MegaShipCatalogEntry entry) || entry == null)
                return false;
            family = entry.visualFamily;
            return true;
        }

        /// <summary>
        /// Colorize team mats for one Titan visual line. Prefers
        /// <see cref="visualFamilyTeamMaterials"/>, then the legacy shared
        /// <see cref="teamMaterials"/> list.
        /// </summary>
        public List<Material> GetMaterialsForTeam(MegaShipVisualFamily family, TeamId team)
        {
            List<Material> fromFamily = FindMaterialsInSets(FindVisualFamilySets(family), team);
            if (fromFamily != null)
                return fromFamily;
            return FindMaterialsInSets(teamMaterials, team);
        }

        /// <summary>
        /// One Colorize set for a Titan visual line. Color1 comes from
        /// <see cref="TeamColor1Palette"/> at apply time, not from a per-team .mat.
        /// </summary>
        public List<Material> GetColorizeBaseMaterials(MegaShipVisualFamily family)
        {
            List<Material> fromFamily = FindColorizeBaseInSets(FindVisualFamilySets(family));
            if (fromFamily != null)
                return fromFamily;
            return FindColorizeBaseInSets(teamMaterials);
        }

        List<ShipFamilyTeamMaterialSet> FindVisualFamilySets(MegaShipVisualFamily family)
        {
            if (visualFamilyTeamMaterials == null)
                return null;
            for (int i = 0; i < visualFamilyTeamMaterials.Count; i++)
            {
                MegaShipVisualFamilyTeamMaterials row = visualFamilyTeamMaterials[i];
                if (row != null && row.visualFamily == family)
                    return row.teamMaterials;
            }

            return null;
        }

        static List<Material> FindMaterialsInSets(List<ShipFamilyTeamMaterialSet> sets, TeamId team)
        {
            if (sets == null || sets.Count == 0)
                return null;
            for (int i = 0; i < sets.Count; i++)
            {
                ShipFamilyTeamMaterialSet set = sets[i];
                if (set == null || set.materials == null || set.materials.Count == 0)
                    continue;
                if (set.team == team)
                    return set.materials;
            }

            return null;
        }

        static List<Material> FindColorizeBaseInSets(List<ShipFamilyTeamMaterialSet> sets)
        {
            if (sets == null || sets.Count == 0)
                return null;

            List<Material> fallback = null;
            for (int i = 0; i < sets.Count; i++)
            {
                ShipFamilyTeamMaterialSet set = sets[i];
                if (set == null || set.materials == null || set.materials.Count == 0)
                    continue;
                if (set.team == TeamId.TeamA)
                    return set.materials;
                if (fallback == null)
                    fallback = set.materials;
            }

            return fallback;
        }

        /// <summary>Display name for tree UI (authored name, else prefab name, else chassis id).</summary>
        public string GetDisplayName(int catalogIndex)
        {
            if (!TryGetEntry(catalogIndex, out MegaShipCatalogEntry entry) || entry == null)
                return FormatChassisId(catalogIndex);

            if (!string.IsNullOrWhiteSpace(entry.displayName))
                return entry.displayName.Trim();

            if (entry.prefab != null)
                return entry.prefab.name;

            return FormatChassisId(catalogIndex);
        }

        /// <summary>
        /// Named <see cref="BulletVfxBank"/> fallback when a type-table bank field is -1.
        /// </summary>
        public static string GetDefaultBankNameForPartType(string partType)
        {
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponSniper, StringComparison.OrdinalIgnoreCase))
                return DefaultWeaponSniperBankName;
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponMissile, StringComparison.OrdinalIgnoreCase))
                return DefaultWeaponMissileBankName;
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponCannon, StringComparison.OrdinalIgnoreCase))
                return DefaultWeaponCannonBankName;
            return DefaultWeaponBulletBankName;
        }

        /// <summary>Authored type-table bank for a weapon part type (-1 when unset).</summary>
        public int GetAuthoredTypeTableBankIndex(string partType)
        {
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponSniper, StringComparison.OrdinalIgnoreCase))
                return weaponSniperBankIndex;
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponMissile, StringComparison.OrdinalIgnoreCase))
                return weaponMissileBankIndex;
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponCannon, StringComparison.OrdinalIgnoreCase))
                return weaponCannonBankIndex;
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponBullet, StringComparison.OrdinalIgnoreCase)
                || string.Equals(partType, "Weapon", StringComparison.OrdinalIgnoreCase))
                return weaponBulletBankIndex;
            return InheritTypeTableBankIndex;
        }

        /// <summary>
        /// BulletVfxBank category for a MEGA weapon type. Authored type-table index wins;
        /// -1 resolves the named default (Bullets / FireballsV2 / Rockets / Laser).
        /// </summary>
        public int GetTypeTableBankIndex(string partType)
        {
            int authored = GetAuthoredTypeTableBankIndex(partType);
            if (authored >= 0)
                return authored;
            return ResolveNamedBankIndex(GetDefaultBankNameForPartType(partType));
        }

        /// <summary>Authored type-table tracer scale for a weapon part type (0 when unset).</summary>
        public float GetAuthoredTypeTableBankScale(string partType)
        {
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponSniper, StringComparison.OrdinalIgnoreCase))
                return weaponSniperBankScale;
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponMissile, StringComparison.OrdinalIgnoreCase))
                return weaponMissileBankScale;
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponCannon, StringComparison.OrdinalIgnoreCase))
                return weaponCannonBankScale;
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponBullet, StringComparison.OrdinalIgnoreCase)
                || string.Equals(partType, "Weapon", StringComparison.OrdinalIgnoreCase))
                return weaponBulletBankScale;
            return DefaultWeaponBankScale;
        }

        /// <summary>
        /// Tracer / impact visual scale for a MEGA weapon type. Unset (0) fields use
        /// <see cref="DefaultWeaponBankScale"/>.
        /// </summary>
        public float GetTypeTableBankScale(string partType)
        {
            float authored = GetAuthoredTypeTableBankScale(partType);
            return authored > 0.001f ? authored : DefaultWeaponBankScale;
        }

        /// <summary>
        /// Bank this unique weapon fires. Authored <see cref="MegaShipComponentEntry.bulletPrefabIndex"/>
        /// wins; -1 inherits <see cref="GetTypeTableBankIndex"/>.
        /// </summary>
        public int ResolveWeaponBankIndex(MegaShipComponentEntry row)
        {
            if (row != null && row.bulletPrefabIndex >= 0)
                return row.bulletPrefabIndex;
            return GetTypeTableBankIndex(row != null ? row.partType : null);
        }

        /// <summary>
        /// Tracer scale this unique weapon fires. Type-table scale for
        /// <see cref="MegaShipComponentEntry.partType"/> (unset fields use 1).
        /// </summary>
        public float ResolveWeaponBankScale(MegaShipComponentEntry row)
        {
            return GetTypeTableBankScale(row != null ? row.partType : null);
        }

        /// <summary>First armed unique weapon bank on a hull (HUD / ram display), or false.</summary>
        public bool TryGetFirstWeaponBankIndex(MegaShipCatalogEntry entry, out int bankIndex)
        {
            bankIndex = 0;
            if (entry?.componentCounts == null)
                return false;

            for (int i = 0; i < entry.componentCounts.Count; i++)
            {
                MegaShipComponentCount count = entry.componentCounts[i];
                if (count == null || count.count <= 0 || string.IsNullOrEmpty(count.displayName))
                    continue;
                if (!TryGetUniqueComponent(count.displayName, out MegaShipComponentEntry row) || row == null)
                    continue;
                if (!row.isWeapon && !ShipFamilyPartTypes.IsWeapon(row.partType))
                    continue;
                bankIndex = ResolveWeaponBankIndex(row);
                return true;
            }

            return false;
        }

        /// <summary>
        /// True for a rapid Titan Bullet / Gun unique row. Laser, missile, and
        /// sniper rows keep their catalog banks when the hull cycles fire types.
        /// </summary>
        public static bool IsGunClassWeaponRow(MegaShipComponentEntry row)
        {
            if (row == null)
                return false;
            if (!row.isWeapon && !ShipFamilyPartTypes.IsWeapon(row.partType))
                return false;
            if (row.isLaser || ShipFamilyPartTypes.IsWeaponCannonProfile(row.partType))
                return false;
            if (string.Equals(row.partType, ShipFamilyPartTypes.WeaponMissile, StringComparison.OrdinalIgnoreCase))
                return false;
            if (string.Equals(row.partType, ShipFamilyPartTypes.WeaponSniper, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        /// <summary>
        /// First Titan Bullet bank on this hull. Titans spawn on this original
        /// catalog type; the ship-family fleet weapon is the next B-key row.
        /// False when the chassis has no gun-class unique weapon.
        /// </summary>
        public bool TryGetFirstGunBankIndex(MegaShipCatalogEntry entry, out int bankIndex)
        {
            bankIndex = 0;
            if (entry?.componentCounts == null)
                return false;

            for (int i = 0; i < entry.componentCounts.Count; i++)
            {
                MegaShipComponentCount count = entry.componentCounts[i];
                if (count == null || count.count <= 0 || string.IsNullOrEmpty(count.displayName))
                    continue;
                if (!TryGetUniqueComponent(count.displayName, out MegaShipComponentEntry row) || row == null)
                    continue;
                if (!IsGunClassWeaponRow(row))
                    continue;
                bankIndex = ResolveWeaponBankIndex(row);
                return true;
            }

            return false;
        }

        /// <summary>Looks up a <see cref="BulletVfxBank"/> category by name; 0 (Laserbolt) when missing.</summary>
        public static int ResolveNamedBankIndex(string categoryName)
        {
            var bank = BulletVfxBank.LoadDefault();
            if (bank != null && bank.TryGetCategoryIndexByName(categoryName, out int index))
                return index;
            return 0;
        }

        /// <summary>Part-profile stats for MEGA summing. Unknown types use hull.</summary>
        public MegaShipPartStats GetStatsForPartType(string partType)
        {
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponSniper, StringComparison.OrdinalIgnoreCase))
                return weaponSniperStats;
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponMissile, StringComparison.OrdinalIgnoreCase))
                return weaponMissileStats;
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponCannon, StringComparison.OrdinalIgnoreCase))
                return weaponCannonStats;
            if (string.Equals(partType, ShipFamilyPartTypes.WeaponBullet, StringComparison.OrdinalIgnoreCase)
                || string.Equals(partType, "Weapon", StringComparison.OrdinalIgnoreCase))
                return weaponBulletStats;
            if (string.Equals(partType, ShipFamilyPartTypes.Cockpit, StringComparison.OrdinalIgnoreCase))
                return cockpitStats;
            if (string.Equals(partType, ShipFamilyPartTypes.Wing, StringComparison.OrdinalIgnoreCase))
                return wingStats;
            if (string.Equals(partType, ShipFamilyPartTypes.Engine, StringComparison.OrdinalIgnoreCase))
                return engineStats;
            if (string.Equals(partType, ShipFamilyPartTypes.Thruster, StringComparison.OrdinalIgnoreCase))
                return thrusterStats;
            if (string.Equals(partType, ShipFamilyPartTypes.Tail, StringComparison.OrdinalIgnoreCase))
                return tailStats;
            if (ShipFamilyPartTypes.IsCargoProfile(partType))
                return cargoStats;
            return hullStats;
        }

        /// <summary>Looks up a unique part by prefab child name (Armor1, TurretBarrel, …).</summary>
        public bool TryGetUniqueComponent(string displayName, out MegaShipComponentEntry entry)
        {
            entry = null;
            if (uniqueComponents == null || string.IsNullOrEmpty(displayName))
                return false;

            for (int i = 0; i < uniqueComponents.Count; i++)
            {
                var row = uniqueComponents[i];
                if (row == null || string.IsNullOrEmpty(row.displayName))
                    continue;
                if (!string.Equals(row.displayName, displayName, StringComparison.OrdinalIgnoreCase))
                    continue;
                entry = row;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Resolves combat numbers for a live MEGA barrel. Editor can use
        /// <see cref="MegaShipPartClassifier.GetPrefabAssetName"/> (PrefabUtility source).
        /// Dedicated / IL2CPP only has the instance name — if that misses the unique row,
        /// fall back to the type-table so the barrel stays armed (Local Host damage,
        /// Docker/Edgegap no-damage).
        /// </summary>
        public bool TryResolveWeaponCombat(
            Transform weapon,
            out MegaShipComponentEntry uniqueRow,
            out MegaShipPartStats rawStats,
            out string partType)
        {
            uniqueRow = null;
            rawStats = default;
            partType = MegaShipPartClassifier.ResolvePartType(weapon);

            if (weapon != null)
            {
                string assetId = MegaShipPartClassifier.GetPrefabAssetName(weapon);
                if (TryGetUniqueComponent(assetId, out uniqueRow) && uniqueRow != null)
                {
                    rawStats = uniqueRow.stats;
                    if (!string.IsNullOrEmpty(uniqueRow.partType))
                        partType = uniqueRow.partType;
                    return true;
                }

                string instanceId = MegaShipPartClassifier.StripUnityDuplicateSuffix(weapon.name);
                if (!string.IsNullOrEmpty(instanceId)
                    && !string.Equals(instanceId, assetId, StringComparison.OrdinalIgnoreCase)
                    && TryGetUniqueComponent(instanceId, out uniqueRow) && uniqueRow != null)
                {
                    rawStats = uniqueRow.stats;
                    if (!string.IsNullOrEmpty(uniqueRow.partType))
                        partType = uniqueRow.partType;
                    return true;
                }
            }

            uniqueRow = null;
            if (!ShipFamilyPartTypes.IsWeapon(partType))
                return false;

            rawStats = GetStatsForPartType(partType);
            return rawStats.firePower > 0.01f || rawStats.fireRate > 0.01f;
        }

        /// <summary>
        /// Static power-bar breakdown for a MEGA hull: sum the catalogued component stats
        /// (or walk the prefab with the type table if the list is empty), including gem cargo.
        /// <para>
        /// [TITAN-ORBIT] Catalog <c>summedStats.fireRate</c> is the sum of every gun's
        /// rate. Slot 0 of the power bar is DPS (<c>firePower × fireRate</c>), so a summed
        /// rate would inflate a 10-gun hull by 10×. We replace <c>fireRate</c> with the
        /// damage-weighted average so <c>sum(FP) × weightedRoF = sum(FP × RoF)</c>.
        /// </para>
        /// </summary>
        public ShipFamilyPowerScoreBreakdown GetPowerBreakdown(int catalogIndex)
        {
            if (!TryGetEntry(catalogIndex, out MegaShipCatalogEntry entry) || entry == null)
                return default;

            MegaShipStatsCalculator.SumFromEntry(entry, this, out ShipComponentAbilityStats summed);
            ShipFamilyPowerScoreBreakdown breakdown = ShipFamilyPowerScoreBreakdown.FromSummedShipStats(summed);

            // --- All-gun DPS (each unique part × copy count) ---
            // Catalog fireRate is summed; FP × summed RoF is not DPS. Stamp the true sum.
            float trueDps = ComputeSustainedDps(entry);
            breakdown.sustainedDps = trueDps;
            if (breakdown.firePower > 0.01f)
                breakdown.fireRate = trueDps / breakdown.firePower;
            else
                breakdown.fireRate = 0f;

            return breakdown;
        }

        /// <summary>
        /// Slowest a Titan gun can fire, in shots per second. The same floor as on regular ships.
        /// The firing code uses it too, so the listed DPS is what the gun really does.
        /// </summary>
        public const float MinGunFireRate = 0.1f;

        /// <summary>
        /// What one Titan gun fires with at its size. The match, damage totals, and stat cards all
        /// use this, so they agree.
        /// </summary>
        /// <param name="raw">Catalog stats of the gun, at size 1.</param>
        /// <param name="partType">Gun type of the part.</param>
        /// <param name="scale">Size of this copy on the hull.</param>
        public MegaShipPartStats ResolveGunStats(in MegaShipPartStats raw, string partType, Vector3 scale)
        {
            // [TITAN-ORBIT] Missing values are filled in first and the size comes after. The other way
            // round, the minimum fire rate would speed up a huge slow gun and give it free damage.
            MegaShipPartStats gun = MegaShipPartStats.ApplyPartScale(ResolveRuntimeStats(raw), partType, scale);
            gun.fireRate = Mathf.Max(MinGunFireRate, gun.fireRate);
            return gun;
        }

        /// <summary>
        /// True sustained DPS for a MEGA: <c>firePower × fireRate</c> of every gun at its
        /// size. Runtime defaults fill a missing rate so a designer-zero RoF still matches
        /// in-game guns.
        /// </summary>
        /// <param name="entry">Catalog hull row. Null returns 0.</param>
        /// <returns>Sum of per-gun DPS. 0 when the hull is unarmed or missing.</returns>
        public float ComputeSustainedDps(MegaShipCatalogEntry entry)
        {
            if (entry?.componentCounts == null || uniqueComponents == null)
                return 0f;

            float dps = 0f;
            for (int i = 0; i < entry.componentCounts.Count; i++)
            {
                MegaShipComponentCount count = entry.componentCounts[i];
                if (count == null || count.count <= 0 || string.IsNullOrEmpty(count.displayName))
                    continue;
                if (!TryGetUniqueComponent(count.displayName, out MegaShipComponentEntry row) || row == null)
                    continue;

                if (row.stats.firePower <= 0.01f)
                    continue;

                for (int copy = 0; copy < count.count; copy++)
                {
                    MegaShipPartStats gun = ResolveGunStats(row.stats, row.partType, count.GetScale(copy));
                    dps += ShipFamilyPowerScoreBreakdown.ComputeSustainedDps(gun.firePower, gun.fireRate);
                }
            }

            // Family stat scale is health and energy only. Shot damage stays catalog.
            return dps;
        }

        /// <summary>
        /// Fallback purchase cost when a hull has no parts to sum.
        /// Live Titan cards and the server charge <see cref="GetPurchaseGemCost(int)"/> instead.
        /// </summary>
        public float GetPurchaseGemCost()
        {
            return purchaseGemCost > 0.01f ? purchaseGemCost : DefaultPurchaseGemCost;
        }

        /// <summary>
        /// Contributed gems to buy the Titan in slot <paramref name="catalogIndex"/>.
        /// Every copy of a part is priced from its stats at the size it has on that prefab.
        /// Missing hulls use the fallback field.
        /// </summary>
        /// <param name="catalogIndex">Index into <see cref="entries"/> (the planet's L7 slot).</param>
        /// <returns>Whole gems. Never zero — empty hulls fall back to <see cref="GetPurchaseGemCost()"/>.</returns>
        public int GetPurchaseGemCost(int catalogIndex)
        {
            if (TryGetEntry(catalogIndex, out MegaShipCatalogEntry entry))
                return GetPurchaseGemCost(entry);

            return Mathf.RoundToInt(GetPurchaseGemCost());
        }

        /// <summary>
        /// Same as <see cref="GetPurchaseGemCost(int)"/> for a <c>MEGA_###</c> chassis id.
        /// An id that is not a Titan uses the fallback field.
        /// </summary>
        /// <param name="chassisId">Orbit-tree chassis id, for example <c>MEGA_007</c>.</param>
        public int GetPurchaseGemCostForChassisId(string chassisId)
        {
            if (TryParseCatalogIndex(chassisId, out ushort catalogIndex))
                return GetPurchaseGemCost(catalogIndex);

            return Mathf.RoundToInt(GetPurchaseGemCost());
        }

        /// <summary>
        /// Sums this hull's parts into a gem price using <see cref="StatGemRates"/>,
        /// the same table as regular gear. One plate at 15 gems, copied 15 times, adds 225.
        /// A smaller plate gives fewer stats, so it costs less.
        /// Stats are the unique-component bases (not the hull-wide runtime floors).
        /// </summary>
        /// <param name="entry">Catalog hull row. Null or an empty part list uses the fallback field.</param>
        /// <returns>Whole gems for this Titan.</returns>
        public int GetPurchaseGemCost(MegaShipCatalogEntry entry)
        {
            if (entry?.componentCounts == null || entry.componentCounts.Count == 0)
                return Mathf.RoundToInt(GetPurchaseGemCost());

            // --- Every copy of every part, at its size ---
            // [TITAN-ORBIT] Two Titans that share a visual family can still differ:
            // Kilnstar mounts fewer armor plates than the first Craizan hull, so it costs less.
            int total = 0;
            bool pricedAnyPart = false;
            for (int i = 0; i < entry.componentCounts.Count; i++)
            {
                MegaShipComponentCount count = entry.componentCounts[i];
                if (count == null || count.count <= 0 || string.IsNullOrEmpty(count.displayName))
                    continue;
                if (!TryGetUniqueComponent(count.displayName, out MegaShipComponentEntry row) || row == null)
                    continue;

                for (int copy = 0; copy < count.count; copy++)
                {
                    total += ShipComponentStoreData.GetFrozenPartGemPrice(
                        MegaShipPartStats.ApplyPartScale(row.stats, row.partType, count.GetScale(copy))
                            .ToAbilityStats());
                }

                pricedAnyPart = true;
            }

            if (!pricedAnyPart)
                return Mathf.RoundToInt(GetPurchaseGemCost());

            return Mathf.Max(1, total);
        }

        /// <summary>
        /// Legacy rock-HP → hull multiplier. Contact damage no longer reads this;
        /// Titans use the shared ram formula. Negative authored values fall back to 1.
        /// </summary>
        public float GetAsteroidPlowDamageMultiplier()
        {
            return asteroidPlowDamageMultiplier >= 0f
                ? asteroidPlowDamageMultiplier
                : DefaultAsteroidPlowDamageMultiplier;
        }

        /// <summary>
        /// Legacy plow self-chip: remaining rock Health × multiplier.
        /// Live Titan contacts use <see cref="ShipComponentRammingSuggestions"/> instead.
        /// </summary>
        public static float ComputeAsteroidPlowSelfDamage(float remainingAsteroidHealth, float multiplier)
        {
            return Mathf.Max(0f, remainingAsteroidHealth) * Mathf.Max(0f, multiplier);
        }

        /// <summary>
        /// Plow impact VFX slider. 0 / unset assets fall back to
        /// <see cref="DefaultAsteroidPlowImpactVisualScale"/>.
        /// </summary>
        public float GetAsteroidPlowImpactVisualScale()
        {
            return asteroidPlowImpactVisualScale > 0.01f
                ? asteroidPlowImpactVisualScale
                : DefaultAsteroidPlowImpactVisualScale;
        }

        /// <summary>
        /// Titan plow boom from the rock's Health. A kill sizes the explosion against a
        /// mid-size rock so a large asteroid does not become a cannon-scale blast.
        /// Mid-size rock (halfway between <see cref="AsteroidSettings.MinSize"/> and
        /// <see cref="AsteroidSettings.MaxSize"/>) maps to 1, then × catalog slider.
        /// </summary>
        public static float ComputeAsteroidPlowImpactVisualScale(
            float remainingAsteroidHealth,
            float catalogMultiplier)
        {
            // --- HP-proportional boom (not mass / cannon) ---
            // [TITAN-ORBIT] Feeding remaining HP into BulletVisualScale.ComputePerShotScale
            // treats a 105 HP rock as a 13× upgraded bullet, then ×1.75 kill. Mid rocks
            // became ~12× explosions. Size vs a mid-size rock instead.
            var settings = AsteroidSettingsCache.ResolveOrDefault();
            float midSize = (settings.MinSize + settings.MaxSize) * 0.5f;
            float referenceHp = Mathf.Max(1f, settings.ComputeMaxHealth(midSize));
            float t = Mathf.Max(0f, remainingAsteroidHealth) / referenceHp;
            float scale = AsteroidPlowImpactVisualMinScale
                          + (1f - AsteroidPlowImpactVisualMinScale) * t;
            scale = Mathf.Clamp(scale, AsteroidPlowImpactVisualMinScale, AsteroidPlowImpactVisualMaxScale);
            float mul = catalogMultiplier > 0.01f
                ? catalogMultiplier
                : DefaultAsteroidPlowImpactVisualScale;
            return Mathf.Clamp(scale * mul, 0.15f, 2.5f);
        }

        /// <summary>
        /// Legacy whole-hull MEGA scale. Existing assets that never serialized this field
        /// (0) fall back to <see cref="DefaultGlobalScale"/>. Prefer
        /// <see cref="GetScaleForFamily"/> so each visual line can differ.
        /// </summary>
        public float GetGlobalScale()
        {
            return globalScale > 0.001f ? globalScale : DefaultGlobalScale;
        }

        /// <summary>
        /// Whole-hull scale for one MEGA visual family. Unset family fields (0) use
        /// <see cref="GetGlobalScale"/> so older catalogs keep a single shared size.
        /// </summary>
        public float GetScaleForFamily(MegaShipVisualFamily family)
        {
            float authored = family switch
            {
                MegaShipVisualFamily.CraizanStar => craizanStarScale,
                MegaShipVisualFamily.GalacticLeopard => galacticLeopardScale,
                MegaShipVisualFamily.GalacticOkamoto => galacticOkamotoScale,
                _ => 0f,
            };
            float raw = authored > 0.001f ? authored : GetGlobalScale();
            return Mathf.Max(0.05f, raw);
        }

        /// <summary>Whole-hull scale for a catalog hull, or the legacy global when the entry is null.</summary>
        public float GetScaleForEntry(MegaShipCatalogEntry entry)
        {
            return entry != null ? GetScaleForFamily(entry.visualFamily) : GetGlobalScale();
        }

        /// <summary>
        /// How much health and energy count for one Titan visual line.
        /// Craizan Star hulls have fewer plates than Galactic Leopard, so the same
        /// per-part health would make Leopard much tougher. This multiplier runs
        /// on health, health regen, energy, and energy regen only. Guns and the
        /// other offensive stats stay on the catalog numbers.
        /// An unset field (0) uses <see cref="DefaultFamilyStatScale"/> (1).
        /// </summary>
        /// <param name="family">Craizan Star, Galactic Leopard, or Galactic Okamoto.</param>
        /// <returns>Multiplier greater than 0. 1 leaves catalog component numbers as authored.</returns>
        public float GetStatScaleForFamily(MegaShipVisualFamily family)
        {
            float authored = family switch
            {
                MegaShipVisualFamily.CraizanStar => craizanStarStatScale,
                MegaShipVisualFamily.GalacticLeopard => galacticLeopardStatScale,
                MegaShipVisualFamily.GalacticOkamoto => galacticOkamotoStatScale,
                _ => 0f,
            };
            return authored > 0.001f ? authored : DefaultFamilyStatScale;
        }

        /// <summary>
        /// <see cref="GetStatScaleForFamily"/> for one hull row.
        /// A missing row uses 1 so a caller with no prefab does not invent a buff.
        /// </summary>
        public float GetStatScaleForEntry(MegaShipCatalogEntry entry)
        {
            return entry != null ? GetStatScaleForFamily(entry.visualFamily) : DefaultFamilyStatScale;
        }

        /// <summary>Extra cruise fraction (0.05 = 5% of every Move contributor past the fastest).</summary>
        public float GetExtraEngineSpeedPercent()
        {
            return extraEngineSpeedPercent > 0f ? extraEngineSpeedPercent : DefaultExtraEngineSpeedPercent;
        }

        /// <summary>Theatrical menu sprite for a hull, preferring a team tint when available.</summary>
        public Sprite GetMenuPreviewSprite(int catalogIndex, TeamManager.Team team = TeamManager.Team.None)
        {
            return TryGetEntry(catalogIndex, out MegaShipCatalogEntry entry) && entry != null
                ? entry.GetMenuPreviewSprite(team)
                : null;
        }

        /// <summary>MEGA jet VFX scale boost (default 5).</summary>
        public float GetThrusterVfxScale()
        {
            return thrusterVfxScale > 0.01f ? thrusterVfxScale : DefaultThrusterVfxScale;
        }

        /// <summary>
        /// Cosmetic bank profile for MEGA hulls. Catalog field first, then
        /// <c>Resources/MegaShipBankVisualSettings</c>, then the shared ship default.
        /// </summary>
        public ShipBankVisualSettings GetBankVisualSettings()
        {
            if (bankVisualSettings != null)
                return bankVisualSettings;
            return ShipBankVisualSettings.LoadMegaDefault() ?? ShipBankVisualSettings.LoadDefault();
        }

        /// <summary>Extra radius around a MEGA hull for gameplay camera framing.</summary>
        public float GetCameraHullViewPadding()
        {
            return cameraHullViewPadding > 0f ? cameraHullViewPadding : DefaultCameraHullViewPadding;
        }

        /// <summary>Max gameplay camera height while flying a MEGA.</summary>
        public float GetCameraMaxHeight()
        {
            return cameraMaxHeight > 1f ? cameraMaxHeight : DefaultCameraMaxHeight;
        }

        /// <summary>
        /// In-game stats from a raw catalog sum: zeros become listed defaults, then
        /// non-firepower values are raised to listed minimums. Firepower may stay 0.
        /// </summary>
        public MegaShipPartStats ResolveRuntimeStats(in MegaShipPartStats raw)
        {
            MegaShipPartStats defaults = IsUnsetRuntimeBlock(runtimeDefaultStats)
                ? CreateBuiltInRuntimeDefaults()
                : runtimeDefaultStats;
            MegaShipPartStats mins = IsUnsetRuntimeBlock(runtimeMinimumStats)
                ? CreateBuiltInRuntimeMinimums()
                : runtimeMinimumStats;
            // A zero hull sum still needs a battery. A real part total uses the
            // authored runtimeMinimumStats.energyCap. Do not raise that floor to 800 —
            // the inspector minimum is the one the hull is allowed to sit on.
            if (defaults.energyCap < DefaultHullEnergy)
                defaults.energyCap = DefaultHullEnergy;
            // Troop cap and energy regen stay on the catalog: runtimeDefaultStats /
            // runtimeMinimumStats plus the raw hull sum. Do not raise authored people
            // mins to a hardcoded 400 — that flattened every Titan whose cockpit+wings
            // total was 40–300. Energy regen had the same 22/s flatten.
            return MegaShipPartStats.ApplyRuntimeDefaultsAndMinimums(raw, defaults, mins);
        }

        static bool IsUnsetRuntimeBlock(in MegaShipPartStats s)
        {
            return s.healthCap <= 0.01f
                   && s.moveSpeed <= 0.01f
                   && s.accelerationCap <= 0.01f
                   && s.turnSpeed <= 0.01f;
        }

        static MegaShipPartStats CreateBuiltInRuntimeDefaults()
        {
            return CreateStatic(
                firePower: 0f, bulletSpeed: 12f, bulletRange: DefaultBulletAcquireRange, fireRate: 1f, ramming: 8f,
                health: MinHullHealth, healthRegen: 2f, energy: DefaultHullEnergy, energyRegen: DefaultHullEnergyRegen,
                move: MinHullMoveSpeed, accel: MinHullAcceleration, turn: 4f, gems: 0f, people: DefaultHullPeople,
                weaponRotationSpeed: DefaultWeaponRotationSpeed);
        }

        static MegaShipPartStats CreateBuiltInRuntimeMinimums()
        {
            return CreateStatic(
                firePower: 0f, bulletSpeed: 8f, bulletRange: 10f, fireRate: 0.25f, ramming: 2f,
                health: MinHullHealth, healthRegen: 0.5f, energy: 0f, energyRegen: MinHullEnergyRegen,
                move: MinHullMoveSpeed, accel: MinHullAcceleration, turn: 3f, gems: 0f, people: MinHullPeople,
                weaponRotationSpeed: MinWeaponRotationSpeed);
        }

        /// <summary>
        /// True when this hull may enter a match (slots, purchase, spawn): it is armed, and the
        /// designer did not exclude it (<see cref="MegaShipCatalogEntry.leaveOut"/>).
        /// Armed = raw <see cref="MegaShipCatalogEntry.summedStats"/> firepower &gt; 0.01,
        /// or a unique-component weapon still has firepower when the stored sum is stale/zero.
        /// Does not use <see cref="ResolveRuntimeStats"/> — firepower is never defaulted from 0.
        /// </summary>
        public bool IsEligibleForMatch(int catalogIndex)
        {
            return TryGetEntry(catalogIndex, out MegaShipCatalogEntry entry) && IsEligibleForMatch(entry);
        }

        /// <summary>
        /// Same gate as <see cref="IsEligibleForMatch(int)"/> for an already-resolved hull.
        /// Null entries are never playable. Unarmed and excluded hulls stay in
        /// <see cref="entries"/> for editors.
        /// </summary>
        public bool IsEligibleForMatch(MegaShipCatalogEntry entry)
        {
            return entry != null && !entry.leaveOut && IsArmed(entry);
        }

        /// <summary>
        /// True when any of the hull's parts can do damage, whether or not the designer excluded it.
        /// </summary>
        public bool IsArmed(MegaShipCatalogEntry entry)
        {
            if (entry == null)
                return false;

            // --- Primary: catalog sum ---
            // [TITAN-ORBIT] summedStats.firePower is the raw unique-component total. Runtime
            // defaults never fill firepower, so a stored 0 really means "no guns yet."
            if (entry.summedStats.firePower > 0.01f)
                return true;

            // --- Fallback: stale sum, live unique rows ---
            // Refresh can lag a hand-edit on uniqueComponents. If any counted part still
            // has firepower, treat the hull as armed so a designer tweak is not ignored.
            return HasArmedUniqueComponentFirepower(entry);
        }

        /// <summary>
        /// Walks this hull's <see cref="MegaShipCatalogEntry.componentCounts"/> against
        /// <see cref="uniqueComponents"/>. True when any counted part has firepower &gt; 0.01.
        /// </summary>
        bool HasArmedUniqueComponentFirepower(MegaShipCatalogEntry entry)
        {
            if (entry.componentCounts == null || uniqueComponents == null)
                return false;

            for (int i = 0; i < entry.componentCounts.Count; i++)
            {
                MegaShipComponentCount count = entry.componentCounts[i];
                if (count == null || count.count <= 0 || string.IsNullOrEmpty(count.displayName))
                    continue;
                if (!TryGetUniqueComponent(count.displayName, out MegaShipComponentEntry row) || row == null)
                    continue;
                if (row.stats.firePower > 0.01f)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Every non-null catalog index — editor rebuild, unique-component refresh,
        /// theatrical previews, and visual-catalog bake. Match start uses
        /// <see cref="CollectMatchIndices"/> so unarmed and excluded hulls are not rolled in.
        /// </summary>
        public void CollectAllIndices(List<ushort> into)
        {
            into.Clear();
            if (entries == null)
                return;

            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i] == null)
                    continue;
                into.Add((ushort)i);
            }
        }

        /// <summary>
        /// Armed hulls (firepower &gt; 0) the designer did not exclude. Used by the match roll.
        /// Empty result means leave planet slots unassigned — do not fall back to other hulls.
        /// </summary>
        public void CollectMatchIndices(List<ushort> into)
        {
            into.Clear();
            if (entries == null)
                return;

            for (int i = 0; i < entries.Count; i++)
            {
                if (!IsEligibleForMatch(entries[i]))
                    continue;
                into.Add((ushort)i);
            }
        }

        /// <summary>Collects catalog indices for one visual family (editor / debug).</summary>
        public void CollectIndicesForVisualFamily(MegaShipVisualFamily family, List<ushort> into)
        {
            into.Clear();
            if (entries == null)
                return;

            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e == null || e.visualFamily != family)
                    continue;
                into.Add((ushort)i);
            }
        }

        /// <summary>
        /// Fills designer-default static MEGA stats (slow, tanky, gem hold on cockpit / wing / cargo, high people)
        /// and seeds <see cref="runtimeDefaultStats"/> / <see cref="runtimeMinimumStats"/>.
        /// Only the editor calls this, for a newly created catalog. Update Everything then works out
        /// each hull's <c>summedStats</c>, which stay raw (zeros are not baked in).
        /// </summary>
        public void ApplyDefaultStaticStats()
        {
            purchaseGemCost = DefaultPurchaseGemCost;
            if (globalScale <= 0.001f)
                globalScale = DefaultGlobalScale;
            SeedUnsetFamilyScalesFromGlobal();
            if (extraEngineSpeedPercent <= 0f)
                extraEngineSpeedPercent = DefaultExtraEngineSpeedPercent;
            if (thrusterVfxScale <= 0.01f)
                thrusterVfxScale = DefaultThrusterVfxScale;

            weaponBulletStats = CreateStatic(
                firePower: 6f, bulletSpeed: 14f, bulletRange: DefaultBulletAcquireRange, fireRate: 2f, ramming: 0f,
                health: 0f, healthRegen: 0f, energy: 4f, energyRegen: 0f,
                move: 0f, accel: 0f, turn: 0f, gems: 0f, people: 0f,
                weaponRotationSpeed: DefaultWeaponRotationSpeed);

            weaponCannonStats = CreateStatic(
                firePower: 14f, bulletSpeed: 12f, bulletRange: DefaultCannonAcquireRange, fireRate: 0.7f, ramming: 0f,
                health: 0f, healthRegen: 0f, energy: 6f, energyRegen: 0f,
                move: 0f, accel: 0f, turn: 0f, gems: 0f, people: 0f,
                weaponRotationSpeed: DefaultWeaponRotationSpeed);

            weaponMissileStats = CreateStatic(
                firePower: 18f, bulletSpeed: 10f, bulletRange: DefaultMissileAcquireRange, fireRate: 0.45f, ramming: 0f,
                health: 0f, healthRegen: 0f, energy: 8f, energyRegen: 0f,
                move: 0f, accel: 0f, turn: 0f, gems: 0f, people: 0f,
                weaponRotationSpeed: DefaultWeaponRotationSpeed);

            weaponSniperStats = CreateStatic(
                firePower: 32f, bulletSpeed: 28f, bulletRange: DefaultSniperAcquireRange, fireRate: 0.22f, ramming: 0f,
                health: 0f, healthRegen: 0f, energy: 10f, energyRegen: 0f,
                move: 0f, accel: 0f, turn: 0f, gems: 0f, people: 0f,
                weaponRotationSpeed: DefaultWeaponRotationSpeed);

            SeedUnsetTypeTableBanksFromNames();
            SeedUnsetTypeTableBankScales();

            cockpitStats = CreateStatic(
                firePower: 0f, bulletSpeed: 0f, bulletRange: 0f, fireRate: 0f, ramming: 4f,
                health: 220f, healthRegen: 3.5f, energy: 600f, energyRegen: 18f,
                move: 0f, accel: 0f, turn: 0f, gems: MegaShipStatsCalculator.HoldGemBase, people: 400f);

            wingStats = CreateStatic(
                firePower: 0f, bulletSpeed: 0f, bulletRange: 0f, fireRate: 0f, ramming: 0f,
                health: 36f, healthRegen: 0.4f, energy: 0f, energyRegen: 0f,
                move: 0f, accel: 0f, turn: 0.4f, gems: MegaShipStatsCalculator.HoldGemBase, people: 50f);

            engineStats = CreateStatic(
                firePower: 0f, bulletSpeed: 0f, bulletRange: 0f, fireRate: 0f, ramming: 0f,
                health: 40f, healthRegen: 0.3f, energy: 140f, energyRegen: 5f,
                move: 12f, accel: 8f, turn: 0f, gems: 0f, people: 0f);

            thrusterStats = CreateStatic(
                firePower: 0f, bulletSpeed: 0f, bulletRange: 0f, fireRate: 0f, ramming: 0f,
                health: 12f, healthRegen: 0.1f, energy: 0f, energyRegen: 0f,
                move: 5f, accel: 3.5f, turn: 2.2f, gems: 0f, people: 0f);

            tailStats = CreateStatic(
                firePower: 0f, bulletSpeed: 0f, bulletRange: 0f, fireRate: 0f, ramming: 0f,
                health: 16f, healthRegen: 0.1f, energy: 0f, energyRegen: 0f,
                move: 0f, accel: 0f, turn: 1.8f, gems: 0f, people: 0f);

            hullStats = CreateStatic(
                firePower: 0f, bulletSpeed: 0f, bulletRange: 0f, fireRate: 0f, ramming: 1.2f,
                health: 32f, healthRegen: 0.45f, energy: 0f, energyRegen: 0f,
                move: 0f, accel: 0f, turn: 0f, gems: 0f, people: 0f);

            cargoStats = CreateStatic(
                firePower: 0f, bulletSpeed: 0f, bulletRange: 0f, fireRate: 0f, ramming: 1.2f,
                health: 40f, healthRegen: 2f, energy: 20f, energyRegen: 0.4f,
                move: 0f, accel: 0f, turn: 0f, gems: MegaShipStatsCalculator.HoldGemBase, people: 0f);

            runtimeDefaultStats = CreateBuiltInRuntimeDefaults();
            runtimeMinimumStats = CreateBuiltInRuntimeMinimums();
            ApplyTypeTableBulletRangesToUniqueWeapons();
            ApplyTypeTableBulletBanksToUniqueWeapons();
            ApplyTypeTableVitalsToUniqueParts();
            ApplyTypeTableStatsToUniqueCargoParts();
            MegaShipComponentInventory.RecalcAllShipSums(this);
            if (cameraHullViewPadding <= 0f)
                cameraHullViewPadding = DefaultCameraHullViewPadding;
            if (cameraMaxHeight <= 1f)
                cameraMaxHeight = DefaultCameraMaxHeight;
        }

        /// <summary>
        /// Writes named-default bank indices onto type-table fields that are still inherit (-1).
        /// </summary>
        void SeedUnsetTypeTableBanksFromNames()
        {
            if (weaponBulletBankIndex < 0)
                weaponBulletBankIndex = ResolveNamedBankIndex(DefaultWeaponBulletBankName);
            if (weaponCannonBankIndex < 0)
                weaponCannonBankIndex = ResolveNamedBankIndex(DefaultWeaponCannonBankName);
            if (weaponMissileBankIndex < 0)
                weaponMissileBankIndex = ResolveNamedBankIndex(DefaultWeaponMissileBankName);
            if (weaponSniperBankIndex < 0)
                weaponSniperBankIndex = ResolveNamedBankIndex(DefaultWeaponSniperBankName);
        }

        /// <summary>
        /// Writes <see cref="DefaultWeaponBankScale"/> onto type-table scale fields that are still 0
        /// so older catalog assets show 1 in the inspector instead of an empty float.
        /// </summary>
        void SeedUnsetTypeTableBankScales()
        {
            if (weaponBulletBankScale <= 0.001f)
                weaponBulletBankScale = DefaultWeaponBankScale;
            if (weaponCannonBankScale <= 0.001f)
                weaponCannonBankScale = DefaultWeaponBankScale;
            if (weaponMissileBankScale <= 0.001f)
                weaponMissileBankScale = DefaultWeaponBankScale;
            if (weaponSniperBankScale <= 0.001f)
                weaponSniperBankScale = DefaultWeaponBankScale;
        }

        /// <summary>
        /// Writes type-table banks onto unique weapon rows that still inherit (-1) so the
        /// inspector shows the live category. Hand-picked unique overrides stay.
        /// </summary>
        void ApplyTypeTableBulletBanksToUniqueWeapons()
        {
            if (uniqueComponents == null)
                return;

            for (int i = 0; i < uniqueComponents.Count; i++)
            {
                MegaShipComponentEntry row = uniqueComponents[i];
                if (row == null)
                    continue;
                if (!row.isWeapon && !ShipFamilyPartTypes.IsWeapon(row.partType))
                    continue;
                if (row.bulletPrefabIndex >= 0)
                    continue;
                row.bulletPrefabIndex = GetTypeTableBankIndex(row.partType);
            }
        }

        /// <summary>
        /// Writes type-table <c>bulletRange</c> onto unique weapon rows so Apply Default + Refresh
        /// updates the authored catalog (no runtime 2× multiplier). Other unique-row stats stay.
        /// </summary>
        void ApplyTypeTableBulletRangesToUniqueWeapons()
        {
            if (uniqueComponents == null)
                return;

            for (int i = 0; i < uniqueComponents.Count; i++)
            {
                MegaShipComponentEntry row = uniqueComponents[i];
                if (row == null)
                    continue;
                if (!row.isWeapon && !ShipFamilyPartTypes.IsWeapon(row.partType))
                    continue;

                MegaShipPartStats table = GetStatsForPartType(row.partType);
                if (table.bulletRange <= 0.5f)
                    continue;

                MegaShipPartStats stats = row.stats;
                stats.bulletRange = table.bulletRange;
                row.stats = stats;
            }
        }

        /// <summary>
        /// Writes type-table energy / people onto cockpit, engine, wing, and cargo unique rows.
        /// </summary>
        void ApplyTypeTableVitalsToUniqueParts()
        {
            if (uniqueComponents == null)
                return;

            for (int i = 0; i < uniqueComponents.Count; i++)
            {
                MegaShipComponentEntry row = uniqueComponents[i];
                if (row == null)
                    continue;
                if (!string.Equals(row.partType, ShipFamilyPartTypes.Cockpit, StringComparison.OrdinalIgnoreCase)
                    && !ShipFamilyPartTypes.IsEngineProfile(row.partType)
                    && !string.Equals(row.partType, ShipFamilyPartTypes.Wing, StringComparison.OrdinalIgnoreCase)
                    && !ShipFamilyPartTypes.IsCargoProfile(row.partType))
                    continue;

                MegaShipPartStats table = GetStatsForPartType(row.partType);
                MegaShipPartStats stats = row.stats;
                if (table.energyCap > 0.5f)
                    stats.energyCap = table.energyCap;
                if (table.energyRegen > 0.01f)
                    stats.energyRegen = table.energyRegen;
                if (table.maxPeople > 0.5f)
                    stats.maxPeople = table.maxPeople;
                bool hold = string.Equals(row.partType, ShipFamilyPartTypes.Cockpit, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(row.partType, ShipFamilyPartTypes.Wing, StringComparison.OrdinalIgnoreCase)
                            || ShipFamilyPartTypes.IsCargoProfile(row.partType);
                if (hold && table.maxGems > 0.5f)
                    stats.maxGems = table.maxGems;
                row.stats = stats;
            }
        }

        /// <summary>
        /// Writes type-table cargo stats onto unique cargo / hold / storage rows and
        /// stamps their part type so Titan hulls pick up <see cref="cargoStats"/>.
        /// </summary>
        void ApplyTypeTableStatsToUniqueCargoParts()
        {
            if (uniqueComponents == null)
                return;

            for (int i = 0; i < uniqueComponents.Count; i++)
            {
                MegaShipComponentEntry row = uniqueComponents[i];
                if (row == null)
                    continue;
                if (!ShipFamilyPartTypes.IsCargoProfile(row.partType)
                    && !ShipFamilyPartTypes.IsCargoLikeName(row.displayName))
                    continue;

                row.partType = ShipFamilyPartTypes.Cargo;
                row.stats = cargoStats;
            }
        }

        static MegaShipPartStats CreateStatic(
            float firePower, float bulletSpeed, float bulletRange, float fireRate, float ramming,
            float health, float healthRegen, float energy, float energyRegen,
            float move, float accel, float turn, float gems, float people,
            float weaponRotationSpeed = 0f)
        {
            return new MegaShipPartStats
            {
                firePower = firePower,
                bulletSpeed = bulletSpeed,
                bulletRange = bulletRange,
                fireRate = fireRate,
                rammingPower = ramming,
                healthCap = health,
                healthRegen = healthRegen,
                energyCap = energy,
                energyRegen = energyRegen,
                moveSpeed = move,
                accelerationCap = accel,
                turnSpeed = turn,
                weaponRotationSpeed = weaponRotationSpeed,
                maxPeople = people,
                maxGems = gems,
            };
        }

        /// <summary>
        /// Copies <see cref="globalScale"/> onto any family scale that is still 0 so the
        /// inspector shows the size ships already use, then each family can be edited apart.
        /// </summary>
        void SeedUnsetFamilyScalesFromGlobal()
        {
            float fallback = GetGlobalScale();
            if (craizanStarScale <= 0.001f)
                craizanStarScale = fallback;
            if (galacticLeopardScale <= 0.001f)
                galacticLeopardScale = fallback;
            if (galacticOkamotoScale <= 0.001f)
                galacticOkamotoScale = fallback;
        }

#if UNITY_EDITOR
        void OnValidate()
        {
            if (weaponBulletStats.firePower <= 0.01f && hullStats.healthCap <= 0.01f)
                ApplyDefaultStaticStats();
            else
            {
                SeedUnsetFamilyScalesFromGlobal();
                SeedUnsetTypeTableBankScales();
            }
        }
#endif
    }
}
