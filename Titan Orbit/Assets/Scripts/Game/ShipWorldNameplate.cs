using System.Collections.Generic;
using System.Text;
using TitanOrbit.Core;
using TitanOrbit.Diagnostics;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;

namespace TitanOrbit.Game
{
    /// <summary>
    /// World-space nameplate locked to world orientation so it does <b>not</b> spin when the hull yaws.
    /// Regular ships sit <b>screen-below</b> the hull (world −Z). Titan (MEGA) hulls lift the plate
    /// in world +Y and shift it so the profile badge sits on the hull center. Theatrical orbit
    /// billboards the same stack and parks its lower edge just above the hull along camera-up:
    /// <code>
    /// [Name] .............. [Lv N]
    /// [Score] ............. [#Rank]
    /// [---- Full Version ----]
    /// [------ Health bar -----]
    /// [      (Badge)          ]  mid-center, overlaps the three bars
    /// [------- Mine bar ------]
    /// [---- Transports bar ---]
    ///        (clear gap)
    /// [ K ] [ G ] [ T ]         fully below the medallion square
    /// </code>
    /// Name / score are left-justified; ship level / rank are right-justified inside one shared
    /// content width. Long names are truncated by cutting characters.
    /// <para>
    /// [HYBRID] Client presentation only — fed by <see cref="EcsWorldVisualizer"/>. Regular-ship
    /// clearance is half the widest local footprint (+ padding). Titan clearance is half-height
    /// above the hull, with the profile badge pinned to the hull center. Both are measured once and
    /// again after an upgrade or purchase resizes the hull; yaw must not move the plate.
    /// The label root is unparented so text/bars stay world-upright. Fully moon-docked ships hide
    /// the plate until takeoff.
    /// </para>
    /// <para>
        /// Health / gem / troop bars and the K/G/T chips are 9-sliced sprites with a 1-texel
        /// transparent rim (bilinear AA) and no motion vectors. Hard 1×1 quads crawled along
        /// pixel edges while the camera moved; TMP names stay SDF so they did not show the same shimmer.
        /// The profile medallion is taller than the three bars and draws in the overlay queue, so the
        /// K/G/T row is parked under that square — tucking it under the bars hid chips whose art
        /// fills the badge.
    /// </para>
    /// </summary>
    [DefaultExecutionOrder(67002)]
    public sealed class ShipWorldNameplate : MonoBehaviour
    {
        // --- Visual constants ---

        const int TextSortingOrder = 5002;
        const int BarSortingOrder = 5000;
        const int RoleSortingOrder = 5003;
        const int BadgeSortingOrder = 5001;
        const int PlayerBadgeSortingOrder = 5004;

        /// <summary>
        /// World scale for the unparented flat label root.
        /// Visual size ≈ fontSize × this.
        /// </summary>
        const float LabelWorldScale = 0.22f;
        const float StudioLabelWorldScale = 0.24f;

        /// <summary>Shared content width in label-local units (world width ≈ this × LabelWorldScale ≈ 3.1).</summary>
        const float ContentWidth = 14f;

        /// <summary>Primary row font — visual ≈ 2.2 world units.</summary>
        const float NameFontSize = 12f;

        /// <summary>Secondary row font — visual ≈ 1.76 world units.</summary>
        const float MetaFontSize = 9.5f;
        const float RoleLetterFontSize = 8.4f;

        const float OutlineWidth = 0.16f;
        const float FaceDilate = 0.1f;

        const float HeightAbovePlane = 0.08f;

        /// <summary>Gap past the hull edge — keep readable space under regular ships.</summary>
        const float PaddingPastHull = 0.35f;
        const float StudioPaddingPastHull = 0.55f;
        const float StudioMaxClearanceWorld = 2.2f;

        /// <summary>Gap above the hull top so MEGA plates sit over mid-center, not inside the mesh.</summary>
        const float PaddingAboveHull = 0.45f;
        const float FallbackHullExtentWorld = 0.4f;

        /// <summary>
        /// Guard so a bad bounds read can never throw a regular plate off-screen. Must stay
        /// above the biggest real hull (level 6 with grown GEAR parts), or the hull covers the plate.
        /// </summary>
        const float MaxClearanceWorld = 6f;

        /// <summary>Fraction of half-widest used as the under-ship offset (full half-extent + padding).</summary>
        const float ClearanceScale = 1.0f;

        /// <summary>Hard cap on measured half-height so a bad MEGA bounds read cannot throw the plate away.</summary>
        const float MaxHeightWorld = 8f;

        /// <summary>Bar track height in label-local units (world ≈ 0.10 after 25% thinner).</summary>
        const float BarHeight = 0.45f;
        const float RowGap = 0.15f;

        /// <summary>Size of the ALLY tag above the name (label-local).</summary>
        const float AllyTagWidth = 5.2f;
        const float AllyTagHeight = 1.25f;

        /// <summary>White, because every bright color already belongs to a team.</summary>
        static readonly Color AllyTagColor = new Color(0.93f, 0.97f, 1f, 0.96f);

        /// <summary>The truce is running out.</summary>
        static readonly Color AllyEndingColor = new Color(1f, 0.55f, 0.1f, 0.98f);
        static readonly Color AllyTextColor = new Color(0.03f, 0.05f, 0.09f, 1f);

        /// <summary>Extra gap between name and score after preferredHeight (label-local).</summary>
        const float TextRowGap = 0.3f;

        const float BadgeHeight = 0.5f;

        /// <summary>K/G/T badge square size (label-local). ~40% larger than the first pass.</summary>
        const float RoleSlotSize = 0.98f;
        const float RoleSlotGap = 0.12f;

        /// <summary>
        /// Label-local gap between the profile medallion's bottom edge and the K/G/T row.
        /// Art that fills the badge sprite used to cover the top of these chips.
        /// </summary>
        const float RoleBelowBadgeGap = 0.28f;

        /// <summary>Pixels-per-unit of the 32×32 role chip. 1px rim ÷ this = thin local AA.</summary>
        const float RoleSpritePpu = 32f;

        /// <summary>
        /// Profile emblem over the three stat bars (label-local). Taller than the bar stack
        /// so it overlaps health / mine / transports as a centered medallion.
        /// </summary>
        const float PlayerBadgeSize = 2.97f;

        /// <summary>
        /// Sharper mip than the GPU would pick from on-screen size. Still uses mipmaps so
        /// the emblem does not crawl/pixelate while the camera moves.
        /// </summary>
        const float PlayerBadgeMipBias = -0.85f;

        const float HealthHighRatio = 2f / 3f;
        const float HealthLowRatio = 1f / 3f;

        /// <summary>Discrete fill steps across the bar — fill amount stays put unless vitals change.</summary>
        const int BarFillQuantizeSteps = 128;

        /// <summary>
        /// Pixels-per-unit of the 8×8 bar sprite. 1px rim ÷ this = local-unit AA width (~0.6 screen
        /// pixels at typical follow height) so the silhouette is soft enough not to crawl.
        /// </summary>
        const float BarSpritePpu = 8f;

        /// <summary>1px transparent rim on each side — sliced size cannot shrink below this.</summary>
        const float BarSliceMinWidth = 2f / BarSpritePpu;

        /// <summary>
        /// Bump when row spacing / fonts / clearance policy change so live proxies refresh layout.
        /// </summary>
        const int LayoutVersion = 24;

        /// <summary>Max name characters before width-fit (wider plate allows longer names).</summary>
        const int MaxNameCharacters = 28;

        static readonly int RenderQueueOverlay = (int)RenderQueue.Overlay;

        static readonly Color RoleKiller = new Color(0.35f, 0.55f, 1f, 1f);
        static readonly Color RoleMiner = new Color(0.95f, 0.35f, 0.35f, 1f);
        static readonly Color RoleTransporter = new Color(0.95f, 0.85f, 0.25f, 1f);
        static readonly Color RoleQuartermaster = TeamCommanderRules.QuartermasterMint;

        static readonly Color BarBgColor = new Color(0.12f, 0.14f, 0.18f, 0.92f);
        static readonly Color HealthFillFull = new Color(0.15f, 1f, 0.25f, 0.98f);
        static readonly Color HealthFillMid = new Color(1f, 0.55f, 0.05f, 0.98f);
        static readonly Color HealthFillEmpty = new Color(1f, 0.15f, 0.12f, 0.98f);
        // Gem cargo and troops use Gem Cap / Troop Cap — not fire-power red or energy yellow.
        // Health stays a traffic light (green / amber / red) so low hull still reads as danger.
        static readonly Color GemsFill = VitalFill(2);
        static readonly Color PeopleFill = VitalFill(3);
        static readonly Color FullVersionBadgeColor = new Color(1f, 0.82f, 0.25f, 0.95f);
        static readonly Color MetaRightColor = new Color(0.85f, 0.90f, 1f, 0.95f);
        static readonly Color ScoreColor = new Color(0.95f, 0.86f, 0.55f, 1f);

        static readonly Vector3 ScreenBelowWorld = new Vector3(0f, 0f, -1f);

        static Sprite s_WhiteSprite;
        static Sprite s_BarSprite;
        static Sprite s_RoleSprite;
        static Material s_PlayerBadgeMaterial;
        static readonly StringBuilder s_NameScratch = new StringBuilder(32);

        // --- Bound identity ---

        int _networkId;

        /// <summary>
        /// Last team pushed by <see cref="ApplyPresentation"/>. Comms leader lines read this
        /// instead of an ECS ship gather.
        /// </summary>
        public TeamId PresentationTeam { get; private set; }


        // --- Hierarchy (world-space root — not a child of the yawing hull) ---

        Transform _labelRoot;
        TextMeshPro _nameText;
        TextMeshPro _shipLevelText;
        TextMeshPro _scoreText;
        TextMeshPro _rankText;
        SpriteRenderer _fullVersionBadge;
        SpriteRenderer _playerBadge;
        ThinBar _healthBar;
        ThinBar _gemsBar;
        ThinBar _peopleBar;
        RoleSlot _roleKiller;
        RoleSlot _roleMiner;
        RoleSlot _roleTransporter;
        RoleSlot _roleQuartermaster;

        /// <summary>"ALLY" above the name of a truce partner. Built the first time it is needed.</summary>
        RoleSlot _allyTag;
        bool _allyShown;
        int _cachedAllySeconds = int.MinValue;
        bool _ready;

        // --- Dirty caches ---

        string _cachedName;
        string _cachedRawName;
        string _cachedShipLevel;
        string _cachedScore;
        string _cachedRank;
        bool _cachedShowBadge;
        int _cachedBadgeId = int.MinValue;
        float _cachedHealthRatio = -1f;
        float _cachedGemsRatio = -1f;
        float _cachedPeopleRatio = -1f;
        bool _cachedKiller;
        bool _cachedMiner;
        bool _cachedTransporter;
        bool _cachedQuartermaster;
        bool _cachedVisible = true;
        bool _isMega;
        bool _studioPreview;

        /// <summary>
        /// True when the hull must be measured again on the next pose.
        /// See <see cref="InvalidateHullFootprint"/>.
        /// </summary>
        bool _footprintDirty = true;

        /// <summary>Container the hull meshes were measured in (BankPivot/Prefab, else the root).</summary>
        Transform _footprintRoot;

        /// <summary>Hull bounds center in <see cref="_footprintRoot"/> space.</summary>
        Vector3 _footprintCenter;

        /// <summary>Half of the hull's widest horizontal dimension, in ship-local units.</summary>
        float _halfWidestLocal;
        float _halfHeightLocal;

        // --- Refreshed every pose from the measured values above ---
        float _halfWidestWorld;
        float _halfHeightWorld;

        /// <summary>
        /// Ship-local hull center. Plate anchors from this point so an off-center pivot
        /// does not make the plate slide while yawing.
        /// </summary>
        Vector3 _hullCenterLocal;

        /// <summary>Which <see cref="LayoutVersion"/> was last applied to this instance.</summary>
        int _appliedLayoutVersion = -1;

        /// <summary>
        /// Label-local distance from the root (top edge) to the bottom of the stack.
        /// World height is this times the label scale. Theatrical pose uses it so the
        /// whole plate clears the hull, with the lower edge nearest the ship.
        /// </summary>
        float _stackExtentLocal;

        /// <summary>Label-local Y of the profile medallion center, from the last stack layout.</summary>
        float _badgeMidY;

        /// <summary>
        /// Label-local Y just under the transport bar (includes that bar's trailing gap).
        /// The K/G/T row starts here when no profile medallion is showing.
        /// </summary>
        float _roleAnchorAfterBars;

        struct ThinBar
        {
            public Transform Root;
            public Transform Fill;
            public SpriteRenderer FillRenderer;
        }

        struct RoleSlot
        {
            public Transform Root;
            public SpriteRenderer Bg;
            public TextMeshPro Letter;
        }

        /// <summary>
        /// Binds this nameplate to an owner NetworkId and builds the hierarchy once.
        /// </summary>
        public void Bind(int networkId)
        {
            _networkId = networkId;
            EnsureHierarchy();
        }

        /// <summary>
        /// Customize Ship studio: same plate as the match, with the player's name / badge
        /// and all three bars full. Parent the unparented label under the preview root so
        /// hiding the studio camera also hides the plate.
        /// </summary>
        public void ApplyStudioPreview(Transform previewRoot, int layer, string displayName, int badgeId, TeamId team)
        {
            _studioPreview = true;
            Bind(0);
            ApplyPresentation(
                0,
                displayName,
                badgeId,
                team == TeamId.None ? TeamId.TeamA : team,
                isDead: false,
                awaitingTeamSelection: false,
                isLandedOnMoon: false,
                isStowedInTurret: false,
                shipLevel: 1,
                matchScore: 0,
                teamRank: 1,
                health: 1f,
                maxHealth: 1f,
                currentGems: 1f,
                gemCapacity: 1f,
                currentPeople: 1,
                peopleCapacity: 1,
                isTopKiller: false,
                isTopMiner: false,
                isTopTransporter: false,
                isQuartermaster: false,
                isMega: false);

            if (_labelRoot == null)
                return;

            if (previewRoot != null)
                _labelRoot.SetParent(previewRoot, true);
            _labelRoot.gameObject.hideFlags = HideFlags.HideAndDontSave;
            SetLayerRecursive(_labelRoot.gameObject, layer);
            InvalidateHullFootprint();
            RefreshAnchorPose();
        }

        static void SetLayerRecursive(GameObject go, int layer)
        {
            if (go == null)
                return;
            go.layer = layer;
            Transform t = go.transform;
            for (int i = 0; i < t.childCount; i++)
                SetLayerRecursive(t.GetChild(i).gameObject, layer);
        }

        /// <summary>
        /// Pushes live vitals, name, ship level, match score / team rank, badge, and top-role flags.
        /// Hides the plate while the ship is dead, awaiting team pick, unteamed, fully landed on a
        /// gem moon, or stowed in a planetary defense turret (label root is unparented from the hull).
        /// </summary>
        /// <param name="isLandedOnMoon">
        /// True when <c>ShipMoonDockState</c> reports a completed moon landing
        /// (<c>MoonPlanetId != 0</c> and landing progress at the complete threshold).
        /// </param>
        /// <param name="isStowedInTurret">
        /// True when <c>ShipTurretControlState.IsControlling</c> — hull is hidden on a pad.
        /// </param>
        /// <param name="isMega">
        /// True when this hull is a Titan — plate lifts above the hull and the profile badge
        /// is pinned to the hull center instead of sitting under the ship.
        /// </param>
        /// <param name="badgeId">Filename-stable profile badge id, or 0 for none.</param>
        public void ApplyPresentation(
            int networkId,
            string displayName,
            int badgeId,
            TeamId team,
            bool isDead,
            bool awaitingTeamSelection,
            bool isLandedOnMoon,
            bool isStowedInTurret,
            int shipLevel,
            int matchScore,
            int teamRank,
            float health,
            float maxHealth,
            float currentGems,
            float gemCapacity,
            int currentPeople,
            int peopleCapacity,
            bool isTopKiller,
            bool isTopMiner,
            bool isTopTransporter,
            bool isQuartermaster,
            bool isMega,
            bool isAlly = false,
            int allySeconds = -1)
        {
            if (networkId > 0)
                _networkId = networkId;
            PresentationTeam = team;

            _isMega = isMega;
            EnsureHierarchy();
            if (!_ready || _labelRoot == null)
                return;

            EnsureLayoutCurrent();

            // --- Visibility ---
            // [TITAN-ORBIT] Moon dock: hide once fully landed (orbit-station UI owns that state).
            // Turret stow: label root is SetParent(null) so hiding the ship proxy alone is not enough.
            bool visible = !isDead
                           && !awaitingTeamSelection
                           && !isLandedOnMoon
                           && !isStowedInTurret
                           && team != TeamId.None;
            if (visible != _cachedVisible)
            {
                _labelRoot.gameObject.SetActive(visible);
                _cachedVisible = visible;
            }

            if (!visible)
                return;

            ApplyPlayerBadge(badgeId);

            // --- Row 1: Name (left) + Ship Level (right) ---
            string rawName = string.IsNullOrEmpty(displayName) ? $"Player {_networkId}" : displayName;
            bool textDirty = false;
            if (_nameText != null && rawName != _cachedRawName)
            {
                string name = FitNameToWidth(_nameText, TruncateName(rawName));
                _nameText.text = name;
                _cachedName = name;
                _cachedRawName = rawName;
                LayoutDualTextRow(_nameText, _shipLevelText);
                textDirty = true;
            }

            string levelStr = "Lv " + Mathf.Max(1, shipLevel);
            if (_shipLevelText != null && levelStr != _cachedShipLevel)
            {
                _shipLevelText.text = levelStr;
                _cachedShipLevel = levelStr;
                LayoutDualTextRow(_nameText, _shipLevelText);
                textDirty = true;
            }

            // --- Row 2: Score (left) + Rank (right) ---
            string scoreStr = Mathf.Max(0, matchScore).ToString();
            if (_scoreText != null && scoreStr != _cachedScore)
            {
                _scoreText.text = scoreStr;
                _cachedScore = scoreStr;
                LayoutDualTextRow(_scoreText, _rankText);
                textDirty = true;
            }

            string rankStr = "#" + Mathf.Max(1, teamRank);
            if (_rankText != null && rankStr != _cachedRank)
            {
                _rankText.text = rankStr;
                _cachedRank = rankStr;
                LayoutDualTextRow(_scoreText, _rankText);
                textDirty = true;
            }

            // --- Truce partner tag ---
            if (SetAllyTag(isAlly, allySeconds))
                textDirty = true;

            if (textDirty)
                ApplyStackLayout();

            // --- Full-version badge (full content width; hidden for free users) ---
            bool showBadge = ShipFullVersionBadge.IsFullVersionUser(_networkId);
            if (_fullVersionBadge != null && showBadge != _cachedShowBadge)
            {
                _fullVersionBadge.enabled = showBadge;
                _cachedShowBadge = showBadge;
            }

            // --- Thin bars (health / mine / transports) ---
            float hpRatio = maxHealth > 0.01f ? Mathf.Clamp01(health / maxHealth) : 0f;
            float gemRatio = gemCapacity > 0.01f ? Mathf.Clamp01(currentGems / gemCapacity) : 0f;
            float peopleRatio = peopleCapacity > 0
                ? Mathf.Clamp01(currentPeople / (float)peopleCapacity)
                : 0f;

            SetBarRatio(ref _healthBar, hpRatio, ref _cachedHealthRatio, HealthFillColor(hpRatio));
            SetBarRatio(ref _gemsBar, gemRatio, ref _cachedGemsRatio, GemsFill);
            SetBarRatio(ref _peopleBar, peopleRatio, ref _cachedPeopleRatio, PeopleFill);

            SetRoleSlot(ref _roleKiller, isTopKiller, ref _cachedKiller);
            SetRoleSlot(ref _roleMiner, isTopMiner, ref _cachedMiner);
            SetRoleSlot(ref _roleTransporter, isTopTransporter, ref _cachedTransporter);
            SetRoleSlot(ref _roleQuartermaster, isQuartermaster, ref _cachedQuartermaster);

            RefreshAnchorPose();
        }

        /// <summary>
        /// Shows or hides the ALLY tag. While the truce is ending it turns orange and counts down, so a
        /// partner who is about to become an enemy cannot be missed.
        /// </summary>
        /// <param name="show">True for a ship the local player has a truce with.</param>
        /// <param name="seconds">Seconds until the truce ends, or -1 while nobody ended it.</param>
        /// <returns>True when the rows below have to move.</returns>
        bool SetAllyTag(bool show, int seconds)
        {
            if (!show && !_allyShown)
                return false;

            if (show && _allyTag.Root == null)
            {
                var go = new GameObject("AllyTag");
                go.layer = _labelRoot.gameObject.layer;
                go.transform.SetParent(_labelRoot, false);
                _allyTag.Root = go.transform;
                _allyTag.Bg = CreateFullWidthBadge(go.transform, "Bg", AllyTagColor);
                _allyTag.Bg.transform.localScale = new Vector3(AllyTagWidth, AllyTagHeight, 1f);
                _allyTag.Bg.enabled = true;
                _allyTag.Letter = CreateValueText(
                    go.transform, "Label", MetaFontSize, AllyTextColor, TextAlignmentOptions.Center);
                // Dark text on a white tag needs no dark outline.
                _allyTag.Letter.outlineWidth = 0f;
                _cachedAllySeconds = int.MinValue;
            }

            if (show && seconds != _cachedAllySeconds)
            {
                _cachedAllySeconds = seconds;
                _allyTag.Letter.text = seconds >= 0 ? "ALLY " + seconds : "ALLY";
                _allyTag.Bg.color = seconds >= 0 ? AllyEndingColor : AllyTagColor;
            }

            if (show == _allyShown)
                return false;
            _allyShown = show;
            _allyTag.Root.gameObject.SetActive(show);
            return true;
        }

        /// <summary>
        /// After hybrid ship pose (66000) and <see cref="CameraFollowEcs"/> (67001) — follow the
        /// hull with a <b>fixed</b> clearance from the widest dimension. Posing earlier wrote the
        /// plate against last-frame ship position, then the visualizer moved the hull; thin bar
        /// edges picked that up as a one-pixel crawl. The hull is only measured again when an
        /// upgrade or purchase resizes it, not when it yaws.
        /// </summary>
        void LateUpdate()
        {
            if (!_ready || _labelRoot == null || !_cachedVisible)
                return;

            EnsureLayoutCurrent();
            RefreshAnchorPose();
        }

        /// <summary>
        /// Re-applies fonts + stack spacing when <see cref="LayoutVersion"/> changes
        /// (hot reload / already-spawned proxies still holding the blown-out row heights).
        /// </summary>
        void EnsureLayoutCurrent()
        {
            if (_appliedLayoutVersion == LayoutVersion || _labelRoot == null)
                return;

            RestyleBarsAndBadgeToCurrentConstants();
            ApplyStackLayout();
            LayoutDualTextRow(_nameText, _shipLevelText);
            LayoutDualTextRow(_scoreText, _rankText);
            LayoutRoleRow(_labelRoot.Find("RoleRow"));

            // Force a fresh snug clearance with the world-unit conversion fix.
            InvalidateHullFootprint();

            // Invalidate bar caches so SetBarRatio re-hides empty fills (no leftover speck).
            _cachedHealthRatio = -1f;
            _cachedGemsRatio = -1f;
            _cachedPeopleRatio = -1f;

            _appliedLayoutVersion = LayoutVersion;
        }

        /// <summary>Destroys the unparented world label when the ship proxy goes away.</summary>
        void OnDestroy()
        {
            if (_labelRoot != null)
            {
                Destroy(_labelRoot.gameObject);
                _labelRoot = null;
            }
        }

        /// <summary>
        /// Regular ships: screen-below the hull footprint by half the widest world dimension.
        /// Titan hulls: lift above the geometric center by measured half-height, then shift the
        /// plate so the profile badge (not the top of the stack) sits on that center.
        /// Theatrical orbit: the same stack billboards, and its lower edge sits just above
        /// the hull along camera-up (the gameplay world −Z anchor is only "below" in top-down).
        /// The measured hull size is kept until <see cref="InvalidateHullFootprint"/>.
        /// </summary>
        void RefreshAnchorPose()
        {
            if (_labelRoot == null)
                return;

            RefreshHullFootprint();

            // [TITAN-ORBIT] World rotation — plate stays upright while the hull turns.
            // Theatrical: face the orbiting camera and sit above the hull. Gameplay: flat −90.
            // Always rewritten here so leaving theatrical restores the top-down pose.
            float scale = _studioPreview ? StudioLabelWorldScale : LabelWorldScale;
            Vector3 labelScale = new Vector3(scale, -scale, scale);
            if (_labelRoot.localScale != labelScale)
                _labelRoot.localScale = labelScale;

            if (!_studioPreview
                && TitanOrbit.UI.TheatricalWorldSpaceLabelRotation.IsTheatricalEngaged()
                && TitanOrbit.UI.TheatricalWorldSpaceLabelRotation.TryGetBillboard(
                    out Quaternion theatricalRot, out Vector3 screenUp))
            {
                Vector3 centerWorld = transform.TransformPoint(_hullCenterLocal);
                float horizontal = Mathf.Sqrt(screenUp.x * screenUp.x + screenUp.z * screenUp.z);
                float hullAlongUp = Mathf.Max(0.12f, _halfWidestWorld) * horizontal
                    + Mathf.Max(0.12f, _halfHeightWorld) * Mathf.Abs(screenUp.y);
                // Root is the top of the stack; rows hang toward screen-down. Lift by the
                // full stack so the lower edge, not the name, clears the silhouette.
                float stackWorld = ResolveStackExtentLocal() * scale;
                Vector3 abovePos = centerWorld + screenUp * (hullAlongUp + PaddingAboveHull + stackWorld);
                _labelRoot.SetPositionAndRotation(abovePos, theatricalRot);
                return;
            }

            // Scale is already applied. Badge anchoring reads the live rotation, so write
            // the flat pose before measuring the MEGA medallion offset.
            Quaternion rot = Quaternion.Euler(-90f, 0f, 0f);
            _labelRoot.rotation = rot;
            Vector3 worldPos;
            if (_isMega)
            {
                float lift = Mathf.Clamp(
                    Mathf.Max(0.12f, _halfHeightWorld) + PaddingAboveHull,
                    0.2f,
                    MaxHeightWorld);

                Vector3 centerWorld = transform.TransformPoint(_hullCenterLocal);
                Vector3 badgeAnchor = centerWorld;
                badgeAnchor.y = centerWorld.y + lift + HeightAbovePlane;
                worldPos = WorldPosForBadgeOnAnchor(badgeAnchor);
            }
            else
            {
                float pad = _studioPreview ? StudioPaddingPastHull : PaddingPastHull;
                float maxClear = _studioPreview ? StudioMaxClearanceWorld : MaxClearanceWorld;
                float clearance = Mathf.Clamp(
                    Mathf.Max(0.1f, _halfWidestWorld) * ClearanceScale + pad,
                    0.1f,
                    maxClear);

                // Anchor from XZ hull center (not raw pivot) so yaw keeps the plate under the ship.
                Vector3 localCenter = _hullCenterLocal;
                localCenter.y = 0f;
                Vector3 centerWorld = transform.TransformPoint(localCenter);
                worldPos = centerWorld + ScreenBelowWorld * clearance;
                worldPos.y = centerWorld.y + HeightAbovePlane;
            }

            _labelRoot.SetPositionAndRotation(worldPos, rot);
        }

        /// <summary>
        /// Label-local stack height. Prefers the value recorded in <see cref="ApplyStackLayout"/>;
        /// falls back to row constants before the first layout pass.
        /// </summary>
        float ResolveStackExtentLocal()
        {
            if (_stackExtentLocal > 0.5f)
                return _stackExtentLocal;

            float barStack = BarHeight * 3f + RowGap * 2f;
            float badgeOverhang = Mathf.Max(0f, PlayerBadgeSize * 0.5f - barStack * 0.5f);
            return NameFontSize * 1.2f
                + TextRowGap
                + MetaFontSize * 1.2f
                + RowGap
                + BadgeHeight
                + RowGap
                + (BarHeight + RowGap) * 3f
                + badgeOverhang
                + RoleBelowBadgeGap
                + RoleSlotSize;
        }

        /// <summary>
        /// Label-root world position that puts the profile badge on <paramref name="badgeAnchor"/>.
        /// The stack grows in label-local −Y, so the root itself sits off the badge.
        /// Scale and rotation must already be applied on <see cref="_labelRoot"/>.
        /// </summary>
        Vector3 WorldPosForBadgeOnAnchor(Vector3 badgeAnchor)
        {
            if (_playerBadge == null)
                return badgeAnchor;

            _labelRoot.position = badgeAnchor;
            Vector3 badgeWorld = _playerBadge.transform.position;
            return badgeAnchor + (badgeAnchor - badgeWorld);
        }

        /// <summary>
        /// Measures the hull again on the next pose. Called by
        /// <see cref="ShipComponentAttributeScaleApplier"/> after an ability upgrade, a GEAR
        /// purchase / discard or a part swap, so the plate moves clear of the new hull size.
        /// </summary>
        public void InvalidateHullFootprint() => _footprintDirty = true;

        /// <summary>
        /// Measures the hull if it was resized, then converts the result to this frame's world size.
        /// Never remeasures while turning — that was the crawl bug. Overdrive and territory
        /// engine bloom are ignored on purpose, so the plate does not hop with each burst.
        /// </summary>
        void RefreshHullFootprint()
        {
            if (_footprintDirty)
            {
                MeasureHullFootprint();
                _footprintDirty = false;
            }

            // Ship level and moon docking resize the whole proxy root (a uniform scale).
            float worldPerLocal = Mathf.Abs(transform.lossyScale.x);
            _halfWidestWorld = Mathf.Max(0.12f, _halfWidestLocal * worldPerLocal);
            _halfHeightWorld = Mathf.Clamp(_halfHeightLocal * worldPerLocal, 0.12f, MaxHeightWorld);

            // ShipBankVisualApplier slides the mesh container to re-center a resized hull,
            // sometimes a few frames after the parts grew. Follow it instead of caching it.
            _hullCenterLocal = _footprintCenter;
            if (_footprintRoot != null && _footprintRoot != transform)
                _hullCenterLocal += _footprintRoot.localPosition;
        }

        /// <summary>
        /// Bounds of the hull meshes in <see cref="_footprintRoot"/> space. That container sits
        /// inside the bank pivot, so a hull that is rolled or pitched right now measures the same.
        /// </summary>
        void MeasureHullFootprint()
        {
            _footprintRoot = ShipDeathDebrisParts.FindChassisRoot(transform);

            // Local units are ~6x world: ship proxies draw at ShipPresentationScale (~0.155).
            float fallbackLocal = FallbackHullExtentWorld / Mathf.Max(0.0001f, Mathf.Abs(transform.lossyScale.x));
            _footprintCenter = Vector3.zero;
            _halfWidestLocal = fallbackLocal;
            _halfHeightLocal = fallbackLocal;

            Matrix4x4 worldToHull = _footprintRoot.worldToLocalMatrix;
            Vector3 min = Vector3.positiveInfinity;
            Vector3 max = Vector3.negativeInfinity;
            bool any = false;

            Renderer[] renderers = _footprintRoot.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (!IsVisibleHullMesh(renderer, _footprintRoot))
                    continue;

                Matrix4x4 meshToHull = worldToHull * renderer.transform.localToWorldMatrix;
                Bounds lb = renderer.localBounds;
                Vector3 c = lb.center;
                Vector3 e = lb.extents;
                for (int xi = -1; xi <= 1; xi += 2)
                for (int yi = -1; yi <= 1; yi += 2)
                for (int zi = -1; zi <= 1; zi += 2)
                {
                    Vector3 corner = meshToHull.MultiplyPoint3x4(
                        c + new Vector3(e.x * xi, e.y * yi, e.z * zi));
                    min = Vector3.Min(min, corner);
                    max = Vector3.Max(max, corner);
                    any = true;
                }
            }

            if (!any)
                return;

            Vector3 size = max - min;
            _footprintCenter = (min + max) * 0.5f;
            _halfWidestLocal = 0.5f * Mathf.Max(size.x, size.z);
            _halfHeightLocal = 0.5f * size.y;
        }

        /// <summary>
        /// True for a mesh the player sees as hull. Skips labels, jet flames, and anything switched
        /// off, which includes the hidden original parts kept for GEAR discards. Checks
        /// <c>activeSelf</c> up to the container so a hull that is itself hidden still measures.
        /// </summary>
        static bool IsVisibleHullMesh(Renderer renderer, Transform hullRoot)
        {
            if (!WorldBodyLabelLayout.IsBodyMeshRenderer(renderer))
                return false;

            for (Transform t = renderer.transform; t != null && t != hullRoot; t = t.parent)
            {
                if (!t.gameObject.activeSelf || t.name == ThrusterVfxBank.JetInstanceName)
                    return false;
            }

            return true;
        }

        void EnsureHierarchy()
        {
            if (_ready &&
                _labelRoot != null &&
                _nameText != null &&
                _shipLevelText != null &&
                _scoreText != null &&
                _rankText != null &&
                _healthBar.Root != null &&
                _roleKiller.Root != null)
                return;

            // Stale layout from older builds — rebuild cleanly.
            if (_labelRoot != null && (_shipLevelText == null || _scoreText == null || _rankText == null))
            {
                Destroy(_labelRoot.gameObject);
                _labelRoot = null;
                _ready = false;
                ClearHierarchyRefs();
            }

            if (TryRecoverExisting())
            {
                RestyleBarsAndBadgeToCurrentConstants();
                ApplyStackLayout();
                LayoutDualTextRow(_nameText, _shipLevelText);
                LayoutDualTextRow(_scoreText, _rankText);
                Transform recoveredRoleRow = _labelRoot != null ? _labelRoot.Find("RoleRow") : null;
                LayoutRoleRow(recoveredRoleRow);
                _ready = true;
                _appliedLayoutVersion = LayoutVersion;
                RefreshAnchorPose();
                return;
            }

            // --- Build world-space root (not parented to the yawing ship) ---
            _labelRoot = CreateLabelRoot("ShipNameplate");

            var nameRow = new GameObject("NameRow");
            nameRow.transform.SetParent(_labelRoot, false);
            _nameText = CreateValueText(nameRow.transform, "Name", NameFontSize, Color.white, TextAlignmentOptions.Left);
            _shipLevelText = CreateValueText(nameRow.transform, "ShipLevel", MetaFontSize, MetaRightColor, TextAlignmentOptions.Right);

            var scoreRow = new GameObject("ScoreRow");
            scoreRow.transform.SetParent(_labelRoot, false);
            _scoreText = CreateValueText(scoreRow.transform, "Score", MetaFontSize, ScoreColor, TextAlignmentOptions.Left);
            _rankText = CreateValueText(scoreRow.transform, "Rank", MetaFontSize, MetaRightColor, TextAlignmentOptions.Right);

            _fullVersionBadge = CreateFullWidthBadge(_labelRoot, "FullVersionBadge", FullVersionBadgeColor);
            _fullVersionBadge.enabled = false;

            _healthBar = CreateThinBar(_labelRoot, "HealthBar");
            _gemsBar = CreateThinBar(_labelRoot, "GemsBar");
            _peopleBar = CreateThinBar(_labelRoot, "PeopleBar");

            DestroyChildIfPresent(_labelRoot, "PlayerBadgeBack");
            _playerBadge = CreatePlayerBadgeRenderer(_labelRoot, "PlayerBadge", PlayerBadgeSortingOrder);

            var roleRow = new GameObject("RoleRow");
            roleRow.transform.SetParent(_labelRoot, false);
            _roleKiller = CreateRoleSlot(roleRow.transform, "Killer", "K", RoleKiller);
            _roleMiner = CreateRoleSlot(roleRow.transform, "Miner", "G", RoleMiner);
            _roleTransporter = CreateRoleSlot(roleRow.transform, "Transporter", "T", RoleTransporter);
            _roleQuartermaster = CreateRoleSlot(roleRow.transform, "Quartermaster", "Q", RoleQuartermaster);

            ApplyStackLayout();
            LayoutDualTextRow(_nameText, _shipLevelText);
            LayoutDualTextRow(_scoreText, _rankText);
            LayoutRoleRow(roleRow.transform);
            _ready = true;
            _appliedLayoutVersion = LayoutVersion;
            RefreshAnchorPose();
        }

        void ClearHierarchyRefs()
        {
            _nameText = null;
            _shipLevelText = null;
            _scoreText = null;
            _rankText = null;
            _fullVersionBadge = null;
            _playerBadge = null;
            _healthBar = default;
            _gemsBar = default;
            _peopleBar = default;
            _roleKiller = default;
            _roleMiner = default;
            _roleTransporter = default;
            _roleQuartermaster = default;
            _allyTag = default;
            _allyShown = false;
            _cachedAllySeconds = int.MinValue;
            _cachedName = null;
            _cachedRawName = null;
            _cachedShipLevel = null;
            _cachedScore = null;
            _cachedRank = null;
            _cachedHealthRatio = -1f;
            _cachedGemsRatio = -1f;
            _cachedPeopleRatio = -1f;
            _cachedShowBadge = false;
            _cachedBadgeId = int.MinValue;
            _isMega = false;
            InvalidateHullFootprint();
            _appliedLayoutVersion = -1;
        }

        bool TryRecoverExisting()
        {
            if (_labelRoot == null)
            {
                // May still be parented from an older build, or floating in the scene.
                Transform existing = transform.Find("ShipNameplate");
                if (existing != null)
                    _labelRoot = existing;
            }

            if (_labelRoot == null)
                return false;

            // Ensure world-space (older builds parented under the ship).
            if (_labelRoot.parent != null)
                _labelRoot.SetParent(null, true);

            Transform nameRow = _labelRoot.Find("NameRow");
            Transform scoreRow = _labelRoot.Find("ScoreRow");
            if (nameRow == null || scoreRow == null)
                return false;

            _nameText = nameRow.Find("Name")?.GetComponent<TextMeshPro>();
            _shipLevelText = nameRow.Find("ShipLevel")?.GetComponent<TextMeshPro>();
            RecoverOrMigratePlayerBadge(nameRow);
            _scoreText = scoreRow.Find("Score")?.GetComponent<TextMeshPro>();
            _rankText = scoreRow.Find("Rank")?.GetComponent<TextMeshPro>();
            _fullVersionBadge = _labelRoot.Find("FullVersionBadge")?.GetComponent<SpriteRenderer>();
            // The next paint builds a fresh tag when this ship is still a truce partner.
            DestroyChildIfPresent(_labelRoot, "AllyTag");
            _allyTag = default;
            _allyShown = false;

            _healthBar = RecoverBar(_labelRoot, "HealthBar");
            _gemsBar = RecoverBar(_labelRoot, "GemsBar");
            _peopleBar = RecoverBar(_labelRoot, "PeopleBar");

            Transform roleRow = _labelRoot.Find("RoleRow");
            if (roleRow != null)
            {
                _roleKiller = RecoverRoleSlot(roleRow, "Killer");
                _roleMiner = RecoverRoleSlot(roleRow, "Miner");
                _roleTransporter = RecoverRoleSlot(roleRow, "Transporter");
                _roleQuartermaster = RecoverRoleSlot(roleRow, "Quartermaster");
            }

            bool ok = _nameText != null &&
                      _shipLevelText != null &&
                      _scoreText != null &&
                      _rankText != null &&
                      _healthBar.Root != null &&
                      _roleKiller.Root != null;
            if (!ok)
                return false;

            ApplyReadableTextMaterial(_nameText);
            ApplyReadableTextMaterial(_shipLevelText);
            ApplyReadableTextMaterial(_scoreText);
            ApplyReadableTextMaterial(_rankText);
            return true;
        }

        /// <summary>
        /// Stack grows in label-local <b>−Y</b>. Uses TMP <c>preferredHeight</c> so score/rank
        /// sit just under the name without overlapping (fontSize ≠ fixed row slot).
        /// </summary>
        void ApplyStackLayout()
        {
            if (_labelRoot == null)
                return;

            Transform nameRow = _labelRoot.Find("NameRow");
            Transform scoreRow = _labelRoot.Find("ScoreRow");
            Transform badge = _fullVersionBadge != null ? _fullVersionBadge.transform : null;
            Transform roleRow = _labelRoot.Find("RoleRow");

            if (_nameText != null) _nameText.ForceMeshUpdate();
            if (_shipLevelText != null) _shipLevelText.ForceMeshUpdate();
            if (_scoreText != null) _scoreText.ForceMeshUpdate();
            if (_rankText != null) _rankText.ForceMeshUpdate();

            float nameH = 0.5f;
            if (_nameText != null || _shipLevelText != null)
            {
                float a = _nameText != null ? _nameText.preferredHeight : 0f;
                float b = _shipLevelText != null ? _shipLevelText.preferredHeight : 0f;
                nameH = Mathf.Max(0.35f, Mathf.Max(a, b));
            }

            float scoreH = 0.45f;
            if (_scoreText != null || _rankText != null)
            {
                float a = _scoreText != null ? _scoreText.preferredHeight : 0f;
                float b = _rankText != null ? _rankText.preferredHeight : 0f;
                scoreH = Mathf.Max(0.3f, Mathf.Max(a, b));
            }

            // Root origin = near edge (closest to hull). Grow toward −Y → screen-below.
            float y = 0f;

            if (_allyShown && _allyTag.Root != null)
            {
                y -= AllyTagHeight * 0.5f;
                _allyTag.Root.localPosition = new Vector3(0f, y, 0f);
                y -= AllyTagHeight * 0.5f + TextRowGap;
            }

            if (nameRow != null)
            {
                y -= nameH * 0.5f;
                nameRow.localPosition = new Vector3(0f, y, 0f);
                y -= nameH * 0.5f + TextRowGap;
            }

            if (scoreRow != null)
            {
                y -= scoreH * 0.5f;
                scoreRow.localPosition = new Vector3(0f, y, 0f);
                y -= scoreH * 0.5f + RowGap;
            }

            if (badge != null)
            {
                y -= BadgeHeight * 0.5f;
                badge.localPosition = new Vector3(0f, y, 0f);
                badge.localScale = new Vector3(ContentWidth, BadgeHeight, 1f);
                y -= BadgeHeight * 0.5f + RowGap;
            }

            float barsTop = y;
            PlaceBar(ref _healthBar, ref y);
            PlaceBar(ref _gemsBar, ref y);
            PlaceBar(ref _peopleBar, ref y);
            float barsBottom = y + RowGap;
            _badgeMidY = (barsTop + barsBottom) * 0.5f;
            PlacePlayerBadgeOverBars(_badgeMidY);

            // y is one RowGap under the transport bar. Role chips clear the medallion
            // when one is showing; otherwise they keep this tighter gap.
            _roleAnchorAfterBars = y;
            if (roleRow != null)
                PlaceRoleRow(roleRow);
            else
                _stackExtentLocal = Mathf.Max(1f, -y);
        }

        /// <summary>
        /// Parks K/G/T fully under the profile medallion when that sprite is visible.
        /// The medallion is taller than the three bars and uses the overlay queue, so a row
        /// aligned to the bars is covered by badges whose art reaches the sprite edge.
        /// Without a medallion the row stays one extra gap under the transport bar.
        /// </summary>
        void PlaceRoleRow(Transform roleRow)
        {
            if (roleRow == null)
                return;

            float top = _roleAnchorAfterBars;
            bool badgeShown = _playerBadge != null && _playerBadge.enabled && _playerBadge.sprite != null;
            if (badgeShown)
            {
                // Live sprite bounds, not a fixed square. Tight meshes and off-center art
                // hang lower on some badges and used to cover the chips.
                float badgeBottom = BadgeScreenDownLocalY();
                top = Mathf.Min(top, badgeBottom - RoleBelowBadgeGap);
            }
            else
            {
                top -= RowGap;
            }

            float center = top - RoleSlotSize * 0.5f;
            roleRow.localPosition = new Vector3(0f, center, 0f);
            float bottom = center - RoleSlotSize * 0.5f;
            _stackExtentLocal = Mathf.Max(1f, -bottom);
        }

        /// <summary>
        /// Parent-local Y of the profile medallion's screen-down edge (stack grows in −Y).
        /// Uses the sprite mesh bounds so padding and a shifted pivot change the clearance.
        /// </summary>
        float BadgeScreenDownLocalY()
        {
            if (_playerBadge == null || _playerBadge.sprite == null)
                return _badgeMidY - PlayerBadgeSize * 0.5f;

            Bounds mesh = _playerBadge.sprite.bounds;
            Vector3 scale = _playerBadge.transform.localScale;
            float posY = _playerBadge.transform.localPosition.y;
            float yLo = mesh.center.y - mesh.extents.y;
            float yHi = mesh.center.y + mesh.extents.y;
            float edgeLo = posY + yLo * scale.y;
            float edgeHi = posY + yHi * scale.y;
            return Mathf.Min(edgeLo, edgeHi);
        }

        void PlaceBar(ref ThinBar bar, ref float y)
        {
            if (bar.Root == null)
                return;

            float h = BarHeight;
            y -= h * 0.5f;
            bar.Root.localPosition = new Vector3(0f, y, 0f);
            y -= h * 0.5f + RowGap;
        }

        /// <summary>Left + right TMP inside <see cref="ContentWidth"/>; row height from preferredHeight.</summary>
        void LayoutDualTextRow(TextMeshPro left, TextMeshPro right)
        {
            if (left == null || right == null)
                return;

            left.ForceMeshUpdate();
            right.ForceMeshUpdate();
            float rowH = Mathf.Max(0.3f, Mathf.Max(left.preferredHeight, right.preferredHeight));
            left.rectTransform.sizeDelta = new Vector2(ContentWidth, rowH);
            right.rectTransform.sizeDelta = new Vector2(ContentWidth, rowH);
            left.transform.localPosition = Vector3.zero;
            right.transform.localPosition = Vector3.zero;
        }

        static void LayoutRoleRow(Transform roleRow)
        {
            if (roleRow == null)
                return;

            // One place per title, so the row stays centered however many titles exist.
            int slots = roleRow.childCount;
            float totalW = RoleSlotSize * slots + RoleSlotGap * Mathf.Max(0, slots - 1);
            float x = -totalW * 0.5f + RoleSlotSize * 0.5f;
            for (int i = 0; i < roleRow.childCount; i++)
            {
                roleRow.GetChild(i).localPosition = new Vector3(x, 0f, 0f);
                x += RoleSlotSize + RoleSlotGap;
            }
        }

        /// <summary>Cuts characters until the name fits the left half of the content width.</summary>
        static string TruncateName(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            string trimmed = raw.Trim();
            if (trimmed.Length > MaxNameCharacters)
                trimmed = trimmed.Substring(0, MaxNameCharacters);

            // Prefer hard char cap first; then shrink further if TMP would still overflow.
            // (PreferredWidth needs a live TMP — approximate with char budget when building.)
            return trimmed;
        }

        /// <summary>
        /// Further shrinks <paramref name="name"/> against a live TMP until it fits
        /// roughly half of <see cref="ContentWidth"/> (leaves room for ship level).
        /// </summary>
        string FitNameToWidth(TextMeshPro tmp, string name)
        {
            if (tmp == null || string.IsNullOrEmpty(name))
                return name ?? string.Empty;

            float maxW = ContentWidth * 0.58f;
            s_NameScratch.Clear();
            s_NameScratch.Append(name);
            tmp.text = name;
            tmp.ForceMeshUpdate();
            while (s_NameScratch.Length > 1 && tmp.preferredWidth > maxW)
            {
                s_NameScratch.Length -= 1;
                tmp.text = s_NameScratch.ToString();
                tmp.ForceMeshUpdate();
            }

            return tmp.text;
        }

        /// <summary>
        /// Sets sliced fill width from a 0–1 ratio. Empty bars hide the fill renderer entirely —
        /// a leftover min-width sliver flickered while flying. Size (not scale) keeps the 9-slice
        /// AA rim a constant local width so the leading edge does not stretch into a smear.
        /// </summary>
        static void SetBarRatio(ref ThinBar bar, float ratio, ref float cached, Color fillColor)
        {
            if (bar.Fill == null || bar.FillRenderer == null)
                return;

            // Quantize fill so the leading edge sits on stable steps (not every float vital tick).
            float qRatio = Mathf.Round(Mathf.Clamp01(ratio) * BarFillQuantizeSteps) / BarFillQuantizeSteps;
            float fillW = ContentWidth * qRatio;
            bool showFill = fillW >= BarSliceMinWidth;

            if (Mathf.Abs(qRatio - cached) < 0.0001f
                && bar.FillRenderer.enabled == showFill
                && (!showFill || bar.FillRenderer.color == fillColor))
                return;

            cached = qRatio;

            // --- Empty: hide fill (do not leave a colored sliver narrower than the AA rim) ---
            // [TITAN-ORBIT] While the camera moves, a tiny SpriteRenderer fill reads as blinking
            // colored artifacts on gem/people bars at 0.
            if (!showFill)
            {
                bar.FillRenderer.enabled = false;
                bar.Fill.localScale = Vector3.one;
                bar.Fill.localPosition = new Vector3(-ContentWidth * 0.5f, 0f, 0f);
                bar.FillRenderer.size = new Vector2(BarSliceMinWidth, BarHeight);
                return;
            }

            // --- Non-empty: left-aligned sliced fill inside the track ---
            bar.FillRenderer.enabled = true;
            bar.Fill.localScale = Vector3.one;
            bar.Fill.localPosition = new Vector3((-ContentWidth + fillW) * 0.5f, 0f, 0f);
            bar.FillRenderer.size = new Vector2(fillW, BarHeight);
            bar.FillRenderer.color = fillColor;
        }

        static void SetRoleSlot(ref RoleSlot slot, bool active, ref bool cached)
        {
            if (slot.Root == null || active == cached)
                return;

            cached = active;
            if (slot.Bg != null)
                slot.Bg.enabled = active;
            if (slot.Letter != null)
                slot.Letter.enabled = active;
        }

        /// <summary>
        /// Gem Cap or Troop Cap at nameplate opacity. <paramref name="vitalIndex"/> is the
        /// top-left row: 2 = gems, 3 = troops.
        /// </summary>
        static Color VitalFill(int vitalIndex)
        {
            Color c = ShipStatPalette.GetVitalBarColor(vitalIndex);
            c.a = 0.98f;
            return c;
        }

        static Color HealthFillColor(float ratio)
        {
            if (ratio >= HealthHighRatio)
            {
                float t = Mathf.InverseLerp(HealthHighRatio, 1f, ratio);
                return Color.Lerp(HealthFillMid, HealthFillFull, t);
            }

            if (ratio <= HealthLowRatio)
            {
                float t = Mathf.InverseLerp(0f, HealthLowRatio, ratio);
                return Color.Lerp(HealthFillEmpty, HealthFillMid, t);
            }

            return HealthFillMid;
        }

        /// <summary>Creates an unparented world-space label root.</summary>
        static Transform CreateLabelRoot(string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(null, false);
            go.transform.rotation = Quaternion.Euler(-90f, 0f, 0f);
            go.transform.localScale = new Vector3(LabelWorldScale, -LabelWorldScale, LabelWorldScale);
            return go.transform;
        }

        /// <summary>
        /// Applies current <see cref="ContentWidth"/> / <see cref="BarHeight"/> to recovered
        /// hierarchy (Play Mode reload or older nameplate builds).
        /// </summary>
        void RestyleBarsAndBadgeToCurrentConstants()
        {
            RestyleBar(ref _healthBar);
            RestyleBar(ref _gemsBar);
            RestyleBar(ref _peopleBar);

            if (_fullVersionBadge != null)
                _fullVersionBadge.transform.localScale = new Vector3(ContentWidth, BadgeHeight, 1f);

            if (_playerBadge != null)
            {
                _playerBadge.sortingOrder = PlayerBadgeSortingOrder;
                ApplyPlayerBadgeRendererStyle(_playerBadge);
                if (_playerBadge.enabled && _playerBadge.sprite != null)
                {
                    ApplyCrispBadgeSampling(_playerBadge.sprite);
                    ScaleSpriteToSize(_playerBadge, PlayerBadgeSize);
                }
            }

            // Fonts may be from an older build — re-apply current sizes.
            if (_nameText != null) _nameText.fontSize = NameFontSize;
            if (_shipLevelText != null) _shipLevelText.fontSize = MetaFontSize;
            if (_scoreText != null) _scoreText.fontSize = MetaFontSize;
            if (_rankText != null) _rankText.fontSize = MetaFontSize;

            RestyleRoleSlot(ref _roleKiller);
            RestyleRoleSlot(ref _roleMiner);
            RestyleRoleSlot(ref _roleTransporter);
            RestyleRoleSlot(ref _roleQuartermaster);
        }

        /// <summary>Applies current <see cref="RoleSlotSize"/> / letter font to a recovered role badge.</summary>
        static void RestyleRoleSlot(ref RoleSlot slot)
        {
            if (slot.Root == null)
                return;

            Transform bg = slot.Root.Find("Bg");
            if (bg != null)
            {
                // Older builds scaled a 1×1 quad. Size (sliced) replaces that scale.
                bg.localScale = Vector3.one;
                ApplyRoleBgStyle(bg.GetComponent<SpriteRenderer>());
            }

            if (slot.Letter != null)
            {
                slot.Letter.fontSize = RoleLetterFontSize;
                // Same plane as the chip. A local-Z bias parallax-slides the letter
                // against the square under the perspective follow camera.
                slot.Letter.transform.localPosition = Vector3.zero;
                Renderer letterRenderer = slot.Letter.GetComponent<Renderer>();
                if (letterRenderer != null)
                {
                    // Above the profile medallion (overlay queue). A shared order z-fights
                    // and lets a full-bleed badge hide the letter.
                    letterRenderer.sortingOrder = PlayerBadgeSortingOrder + 2;
                    letterRenderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
                }
            }
        }

        static void RestyleBar(ref ThinBar bar)
        {
            if (bar.Root == null)
                return;

            Transform outline = bar.Root.Find("Outline");
            if (outline != null)
                Object.Destroy(outline.gameObject);

            Transform bg = bar.Root.Find("Bg");
            if (bg != null)
            {
                bg.localScale = Vector3.one;
                var bgSr = bg.GetComponent<SpriteRenderer>();
                ApplyBarRendererStyle(bgSr, BarSortingOrder);
                if (bgSr != null)
                    bgSr.size = new Vector2(ContentWidth, BarHeight);
            }

            // Height / sliced mode only — SetBarRatio owns width/visibility (avoids a full-width flash).
            if (bar.Fill != null)
            {
                bar.Fill.localScale = Vector3.one;
                ApplyBarRendererStyle(bar.FillRenderer, BarSortingOrder + 1);
                if (bar.FillRenderer != null)
                {
                    float w = Mathf.Max(BarSliceMinWidth, bar.FillRenderer.size.x);
                    bar.FillRenderer.size = new Vector2(w, BarHeight);
                }
            }
        }

        static ThinBar CreateThinBar(Transform parent, string name)
        {
            // --- Bg + fill only (no white outline rim) ---
            var rootGo = new GameObject(name);
            rootGo.transform.SetParent(parent, false);

            var bgGo = new GameObject("Bg");
            bgGo.transform.SetParent(rootGo.transform, false);
            var bgSr = bgGo.AddComponent<SpriteRenderer>();
            bgSr.color = BarBgColor;
            ApplyBarRendererStyle(bgSr, BarSortingOrder);
            bgSr.size = new Vector2(ContentWidth, BarHeight);

            var fillGo = new GameObject("Fill");
            fillGo.transform.SetParent(rootGo.transform, false);
            // Start hidden at left edge — SetBarRatio enables + sizes on first vitals sync.
            fillGo.transform.localPosition = new Vector3(-ContentWidth * 0.5f, 0f, 0f);
            var fillSr = fillGo.AddComponent<SpriteRenderer>();
            fillSr.color = HealthFillFull;
            ApplyBarRendererStyle(fillSr, BarSortingOrder + 1);
            fillSr.size = new Vector2(BarSliceMinWidth, BarHeight);
            fillSr.enabled = false;

            return new ThinBar
            {
                Root = rootGo.transform,
                Fill = fillGo.transform,
                FillRenderer = fillSr,
            };
        }

        static ThinBar RecoverBar(Transform labelRoot, string name)
        {
            Transform root = labelRoot.Find(name);
            if (root == null)
                return default;

            // Strip legacy white Outline from older nameplate builds.
            Transform outline = root.Find("Outline");
            if (outline != null)
                Object.Destroy(outline.gameObject);

            Transform bg = root.Find("Bg");
            if (bg != null)
            {
                bg.localScale = Vector3.one;
                var bgSr = bg.GetComponent<SpriteRenderer>();
                ApplyBarRendererStyle(bgSr, BarSortingOrder);
                if (bgSr != null)
                    bgSr.size = new Vector2(ContentWidth, BarHeight);
            }

            Transform fill = root.Find("Fill");
            SpriteRenderer fillSr = fill != null ? fill.GetComponent<SpriteRenderer>() : null;
            if (fill != null)
            {
                // Height / sliced mode only — SetBarRatio owns width/visibility (avoids a full-width flash).
                fill.localScale = Vector3.one;
                ApplyBarRendererStyle(fillSr, BarSortingOrder + 1);
                if (fillSr != null)
                {
                    float w = Mathf.Max(BarSliceMinWidth, fillSr.size.x);
                    fillSr.size = new Vector2(w, BarHeight);
                }
            }

            return new ThinBar
            {
                Root = root,
                Fill = fill,
                FillRenderer = fillSr,
            };
        }

        void RecoverOrMigratePlayerBadge(Transform nameRow)
        {
            DestroyChildIfPresent(_labelRoot, "PlayerBadgeBack");
            if (nameRow != null)
                DestroyChildIfPresent(nameRow, "PlayerBadgeBack");

            _playerBadge = _labelRoot.Find("PlayerBadge")?.GetComponent<SpriteRenderer>();

            // Older builds parented the emblem on NameRow — move it onto the plate root.
            if (_playerBadge == null && nameRow != null)
            {
                Transform leftover = nameRow.Find("PlayerBadge");
                if (leftover != null)
                    leftover.SetParent(_labelRoot, false);
                _playerBadge = leftover != null
                    ? leftover.GetComponent<SpriteRenderer>()
                    : null;
            }

            if (_playerBadge == null)
                _playerBadge = CreatePlayerBadgeRenderer(_labelRoot, "PlayerBadge", PlayerBadgeSortingOrder);
            else
            {
                _playerBadge.sortingOrder = PlayerBadgeSortingOrder;
                ApplyPlayerBadgeRendererStyle(_playerBadge);
            }
        }

        void ApplyPlayerBadge(int badgeId)
        {
            int cleaned = PlayerBadgeIdUtil.Sanitize(badgeId);
            if (cleaned == _cachedBadgeId && _playerBadge != null)
                return;

            Sprite sprite = PlayerBadgeCatalog.FindSprite(cleaned);
            bool show = sprite != null;
            if (_playerBadge != null)
            {
                _playerBadge.sprite = sprite;
                _playerBadge.enabled = show;
                ApplyPlayerBadgeRendererStyle(_playerBadge);
                if (show)
                {
                    ApplyCrispBadgeSampling(sprite);
                    ScaleSpriteToSize(_playerBadge, PlayerBadgeSize);
                }
            }

            _cachedBadgeId = cleaned;
            // Medallion height changes which rows the K/G/T chips must clear.
            if (_labelRoot != null)
                PlaceRoleRow(_labelRoot.Find("RoleRow"));
        }

        void PlacePlayerBadgeOverBars(float midY)
        {
            if (_playerBadge == null)
                return;

            // Coplanar with the bars. A local-Z drop parallax-slides the medallion
            // across the plate while the ship moves under the perspective camera.
            _playerBadge.transform.localPosition = new Vector3(0f, midY, 0f);
        }

        static SpriteRenderer CreatePlayerBadgeRenderer(Transform parent, string name, int sortingOrder)
        {
            Transform existing = parent.Find(name);
            GameObject go = existing != null ? existing.gameObject : new GameObject(name);
            if (existing == null)
                go.transform.SetParent(parent, false);

            var sr = go.GetComponent<SpriteRenderer>();
            if (sr == null)
                sr = go.AddComponent<SpriteRenderer>();
            sr.sprite = null;
            sr.color = Color.white;
            sr.sortingOrder = sortingOrder;
            sr.enabled = false;
            ApplyPlayerBadgeRendererStyle(sr);
            go.transform.localScale = new Vector3(PlayerBadgeSize, PlayerBadgeSize, 1f);
            return sr;
        }

        static void ApplyPlayerBadgeRendererStyle(SpriteRenderer renderer)
        {
            if (renderer == null)
                return;

            renderer.sharedMaterial = GetPlayerBadgeMaterial();
            renderer.color = Color.white;
            renderer.drawMode = SpriteDrawMode.Simple;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.allowOcclusionWhenDynamic = false;
            if (renderer.sprite != null)
                ApplyCrispBadgeSampling(renderer.sprite);
        }

        /// <summary>
        /// Bilinear + mipmaps + a negative mip bias: sharp at nameplate size, but the GPU
        /// still has mip levels so motion does not crawl like point filtering would.
        /// </summary>
        static void ApplyCrispBadgeSampling(Sprite sprite)
        {
            if (sprite == null)
                return;

            Texture tex = sprite.texture;
            if (tex == null)
                return;

            if (tex.filterMode != FilterMode.Bilinear)
                tex.filterMode = FilterMode.Bilinear;
            if (tex.anisoLevel < 4)
                tex.anisoLevel = 4;
            if (Mathf.Abs(tex.mipMapBias - PlayerBadgeMipBias) > 0.01f)
                tex.mipMapBias = PlayerBadgeMipBias;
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
            s_PlayerBadgeMaterial.name = "ShipNameplatePlayerBadge";
            s_PlayerBadgeMaterial.renderQueue = RenderQueueOverlay;
            return s_PlayerBadgeMaterial;
        }

        static void DestroyChildIfPresent(Transform parent, string name)
        {
            if (parent == null)
                return;
            Transform child = parent.Find(name);
            if (child == null)
                return;
            if (Application.isPlaying)
                Object.Destroy(child.gameObject);
            else
                Object.DestroyImmediate(child.gameObject);
        }

        static void ScaleSpriteToSize(SpriteRenderer renderer, float targetSize)
        {
            if (renderer == null || renderer.sprite == null)
                return;

            Sprite sprite = renderer.sprite;
            float worldW = sprite.rect.width / Mathf.Max(1f, sprite.pixelsPerUnit);
            float scale = targetSize / Mathf.Max(0.01f, worldW);
            renderer.transform.localScale = new Vector3(scale, scale, 1f);
        }

        /// <summary>Full-width bling strip under the score row (hidden until entitlement exists).</summary>
        static SpriteRenderer CreateFullWidthBadge(Transform parent, string name, Color color)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var sr = go.AddComponent<SpriteRenderer>();
            sr.sprite = GetWhiteSprite();
            sr.color = color;
            sr.sortingOrder = BadgeSortingOrder;
            sr.enabled = false;
            go.transform.localScale = new Vector3(ContentWidth, BadgeHeight, 1f);
            return sr;
        }

        static RoleSlot CreateRoleSlot(Transform parent, string name, string letter, Color color)
        {
            var rootGo = new GameObject(name);
            rootGo.transform.SetParent(parent, false);

            var bgGo = new GameObject("Bg");
            bgGo.transform.SetParent(rootGo.transform, false);
            var bg = bgGo.AddComponent<SpriteRenderer>();
            bg.color = color;
            bg.enabled = false;
            ApplyRoleBgStyle(bg);

            var letterTmp = CreateValueText(rootGo.transform, "Letter", RoleLetterFontSize, Color.white, TextAlignmentOptions.Center);
            letterTmp.text = letter;
            letterTmp.enabled = false;
            letterTmp.transform.localPosition = Vector3.zero;

            var slot = new RoleSlot { Root = rootGo.transform, Bg = bg, Letter = letterTmp };
            RestyleRoleSlot(ref slot);
            return slot;
        }

        static RoleSlot RecoverRoleSlot(Transform roleRow, string name)
        {
            Transform root = roleRow.Find(name);
            if (root == null)
                return default;

            return new RoleSlot
            {
                Root = root,
                Bg = root.Find("Bg")?.GetComponent<SpriteRenderer>(),
                Letter = root.Find("Letter")?.GetComponent<TextMeshPro>(),
            };
        }

        static TextMeshPro CreateValueText(
            Transform parent,
            string name,
            float fontSize,
            Color color,
            TextAlignmentOptions align)
        {
            var textGo = new GameObject(name);
            textGo.transform.SetParent(parent, false);
            var tmp = textGo.AddComponent<TextMeshPro>();
            tmp.font = ResolveFont();
            tmp.fontSize = fontSize;
            tmp.fontStyle = FontStyles.Bold;
            tmp.alignment = align;
            tmp.verticalAlignment = VerticalAlignmentOptions.Middle;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Overflow;
            tmp.richText = false;
            tmp.color = color;
            tmp.rectTransform.sizeDelta = new Vector2(ContentWidth, Mathf.Max(0.35f, fontSize * 1.2f));
            ApplyReadableTextMaterial(tmp);
            return tmp;
        }

        static void ApplyReadableTextMaterial(TMP_Text text)
        {
            if (text == null)
                return;

            var mat = text.fontMaterial;
            if (mat == null)
                return;

            mat.EnableKeyword("OUTLINE_ON");
            if (mat.HasProperty("_OutlineColor"))
                mat.SetColor("_OutlineColor", new Color(0f, 0f, 0f, 0.85f));
            if (mat.HasProperty("_OutlineWidth"))
                mat.SetFloat("_OutlineWidth", OutlineWidth);
            if (mat.HasProperty("_OutlineSoftness"))
                mat.SetFloat("_OutlineSoftness", 0.04f);
            if (mat.HasProperty("_FaceDilate"))
                mat.SetFloat("_FaceDilate", FaceDilate);
            mat.renderQueue = RenderQueueOverlay;

            var renderer = text.GetComponent<Renderer>();
            if (renderer != null)
                renderer.sortingOrder = TextSortingOrder + 1;
        }

        static TMP_FontAsset ResolveFont()
        {
            if (TMP_Settings.defaultFontAsset != null)
                return TMP_Settings.defaultFontAsset;

            var fallback = Resources.Load<TMP_FontAsset>("Fonts & Materials/LiberationSans SDF - Fallback");
            if (fallback != null)
                return fallback;

#if UNITY_EDITOR
            return UnityEditor.AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(
                "Assets/TextMesh Pro/Resources/Fonts & Materials/LiberationSans SDF - Fallback.asset");
#else
            return null;
#endif
        }

        /// <summary>
        /// Shared look for health / gem / troop tracks: 9-sliced AA sprite, no motion vectors.
        /// [UNITY] TAA reprojects per-object motion; thin world quads write noisy vectors and
        /// shimmer. ForceNoMotion treats them as HUD chrome (camera motion only).
        /// </summary>
        static void ApplyBarRendererStyle(SpriteRenderer renderer, int sortingOrder)
        {
            if (renderer == null)
                return;

            renderer.sprite = GetBarSprite();
            renderer.drawMode = SpriteDrawMode.Sliced;
            renderer.sortingOrder = sortingOrder;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.allowOcclusionWhenDynamic = false;
            renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
        }

        /// <summary>
        /// 8×8 white sprite with a 1px transparent rim and 9-slice borders. Bilinear filtering
        /// turns that rim into a 1-texel AA so bar edges do not crawl while the camera moves.
        /// Stretching a 1×1 point sprite made the silhouette a hard mesh edge (the old jiggle).
        /// </summary>
        static Sprite GetBarSprite()
        {
            if (s_BarSprite != null)
                return s_BarSprite;

            const int dim = 8;
            var tex = new Texture2D(dim, dim, TextureFormat.RGBA32, false);
            tex.name = "ShipNameplateBarTex_v2";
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

            // [UNITY] FullRect + 1px borders so SpriteDrawMode.Sliced keeps the AA rim a fixed
            // local width instead of stretching it with the fill.
            s_BarSprite = Sprite.Create(
                tex,
                new Rect(0f, 0f, dim, dim),
                new Vector2(0.5f, 0.5f),
                BarSpritePpu,
                0,
                SpriteMeshType.FullRect,
                new Vector4(1f, 1f, 1f, 1f));
            s_BarSprite.name = "ShipNameplateBarSprite_v2";
            return s_BarSprite;
        }

        /// <summary>
        /// Soft edge + no motion vectors for K/G/T chips. Same idea as the stat bars:
        /// a 1px transparent rim, bilinear, sliced so the rim stays a fixed local width.
        /// 32px (not the bar's 8px) keeps that rim thin on a small square.
        /// </summary>
        static void ApplyRoleBgStyle(SpriteRenderer renderer)
        {
            if (renderer == null)
                return;

            renderer.sprite = GetRoleSprite();
            renderer.drawMode = SpriteDrawMode.Sliced;
            renderer.size = new Vector2(RoleSlotSize, RoleSlotSize);
            renderer.sortingOrder = RoleSortingOrder;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.allowOcclusionWhenDynamic = false;
            renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
        }

        static Sprite GetRoleSprite()
        {
            if (s_RoleSprite != null)
                return s_RoleSprite;

            const int dim = 32;
            var tex = new Texture2D(dim, dim, TextureFormat.RGBA32, false);
            tex.name = "ShipNameplateRoleTex_v1";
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

            s_RoleSprite = Sprite.Create(
                tex,
                new Rect(0f, 0f, dim, dim),
                new Vector2(0.5f, 0.5f),
                RoleSpritePpu,
                0,
                SpriteMeshType.FullRect,
                new Vector4(1f, 1f, 1f, 1f));
            s_RoleSprite.name = "ShipNameplateRoleSprite_v1";
            return s_RoleSprite;
        }

        /// <summary>
        /// 1×1 white sprite with point filtering for the full-version strip.
        /// K/G/T chips use <see cref="GetRoleSprite"/> — a hard quad crawled while flying.
        /// </summary>
        static Sprite GetWhiteSprite()
        {
            if (s_WhiteSprite != null)
                return s_WhiteSprite;

            // Own tex (do not mutate Texture2D.whiteTexture) — Point filter = sharp bar edges.
            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            tex.name = "ShipNameplateBarTex_v1";
            tex.filterMode = FilterMode.Point;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.SetPixel(0, 0, Color.white);
            tex.Apply(false, true);

            s_WhiteSprite = Sprite.Create(
                tex,
                new Rect(0f, 0f, 1f, 1f),
                new Vector2(0.5f, 0.5f),
                1f);
            s_WhiteSprite.name = "ShipNameplateWhiteSprite_v3";
            return s_WhiteSprite;
        }
    }

    /// <summary>
    /// Per-team rank for ship nameplates and scoreboards.
    /// Rank uses the ghosted match score: deposited gems, delivered troops, and half the
    /// victim's score on each enemy kill. The victim keeps the other half.
    /// </summary>
    public static class ShipMatchScoreLogic
    {
        /// <summary>Last <see cref="ComputeTeamRanks"/> snapshot (owner NetworkId → 1-based rank).</summary>
        static readonly Dictionary<int, int> s_RankByNetworkId = new Dictionary<int, int>(32);

        /// <summary>
        /// True when this 1-based team score rank is 1–3. Path-stroke thickness only —
        /// not command authority. Use <see cref="IsCommander"/> for the Command Deck.
        /// </summary>
        /// <param name="rank">1 = highest combined score on that team.</param>
        public static bool IsCommanderRank(int rank)
        {
            return TeamCommanderRules.IsCommanderRank(rank);
        }

        /// <summary>
        /// True when the last nameplate role flush listed <paramref name="networkId"/>
        /// as a living killer, miner, or troop title. A zero-score hull can still be
        /// rank 1 on an empty team; that is not a command seat.
        /// </summary>
        /// <param name="networkId">GhostOwner.NetworkId to test.</param>
        public static bool IsCommander(int networkId)
        {
            if (networkId <= 0)
                return false;

            // --- Earned titles, not score rank ---
            // ShipTopOfTeamRoles already refuses score 0 and dead hulls. We probe
            // every playable faction because this helper has no team argument.
            return ShipTopOfTeamRoles.HoldsCommandSeat(TeamId.TeamA, networkId)
                || ShipTopOfTeamRoles.HoldsCommandSeat(TeamId.TeamB, networkId)
                || ShipTopOfTeamRoles.HoldsCommandSeat(TeamId.TeamC, networkId)
                || ShipTopOfTeamRoles.HoldsCommandSeat(TeamId.TeamD, networkId)
                || ShipTopOfTeamRoles.HoldsCommandSeat(TeamId.TeamE, networkId);
        }

        /// <summary>
        /// Fills <paramref name="rankByNetworkId"/> with 1-based rank within each team
        /// (1 = highest combined score). Ties → lower NetworkId ranks better.
        /// </summary>
        public static void ComputeTeamRanks(
            IReadOnlyList<ShipTopOfTeamRoles.Candidate> candidates,
            Dictionary<int, int> rankByNetworkId)
        {
            rankByNetworkId.Clear();
            if (candidates == null || candidates.Count == 0)
                return;

            // Group living ships by team.
            var byTeam = new Dictionary<TeamId, List<ShipTopOfTeamRoles.Candidate>>(8);
            for (int i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (c.IsDead || c.Team == TeamId.None || c.OwnerNetworkId <= 0)
                    continue;

                if (!byTeam.TryGetValue(c.Team, out var list))
                {
                    list = new List<ShipTopOfTeamRoles.Candidate>(8);
                    byTeam[c.Team] = list;
                }

                list.Add(c);
            }

            foreach (var kv in byTeam)
            {
                var list = kv.Value;
                list.Sort(CompareScoreThenId);
                for (int i = 0; i < list.Count; i++)
                    rankByNetworkId[list[i].OwnerNetworkId] = i + 1;
            }

            s_RankByNetworkId.Clear();
            foreach (var kv in rankByNetworkId)
                s_RankByNetworkId[kv.Key] = kv.Value;
        }

        /// <summary>
        /// 1-based rank on that player's team from the last nameplate flush.
        /// Missing / unknown owners return false.
        /// </summary>
        public static bool TryGetTeamRank(int networkId, out int rank)
        {
            if (networkId > 0 && s_RankByNetworkId.TryGetValue(networkId, out rank) && rank > 0)
                return true;
            rank = 0;
            return false;
        }

        static int CompareScoreThenId(ShipTopOfTeamRoles.Candidate a, ShipTopOfTeamRoles.Candidate b)
        {
            int scoreA = a.Score;
            int scoreB = b.Score;
            int c = scoreB.CompareTo(scoreA);
            if (c != 0)
                return c;
            return a.OwnerNetworkId.CompareTo(b.OwnerNetworkId);
        }
    }
}
