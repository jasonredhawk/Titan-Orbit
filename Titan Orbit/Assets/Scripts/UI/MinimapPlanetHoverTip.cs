using TitanOrbit.Core;
using TitanOrbit.Data;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Small planet tooltip for minimap blips and edge markers.
    /// The player hovers a planet disc (or the off-screen arrow) and sees the same proper world
    /// name that floats above the planet in the world (<see cref="Game.PlanetWorldStatsLabel"/>),
    /// then family + weapon type. Home worlds also stamp <c>HOME PLANET</c> under the name.
    /// Under that stack, a reservoir bar shows this world's gems against its level cap —
    /// the same dark track and left-to-right fill the leaderboard and dock header use.
    /// <para>
    /// Client presentation only — reads <see cref="MinimapBlipAnchor"/> (including
    /// <c>CurrentGems</c> and <c>PlanetLevel</c>) plus <see cref="PlanetShipFamilyConfig"/>.
    /// The cap comes from <see cref="EcsGameBridge.GetPlanetLevelGemCap"/>, the same helper
    /// the leaderboard gem bar calls. No ECS gathers, no sim writes.
    /// Paired with <see cref="MinimapController"/> (creates the hover hit pad) and
    /// <see cref="MinimapEcsEntitySync"/> (fills PlanetId / home / family / gems).
    /// </para>
    /// [TITAN-ORBIT] One shared tip instance for the whole minimap so we do not spawn a
    /// GameObject per planet. Dark void glass matches <see cref="ShipStatTooltipChrome"/>.
    /// </summary>
    public sealed class MinimapPlanetHoverTip :
        MonoBehaviour, IPointerEnterHandler, IPointerExitHandler, IPointerClickHandler
    {
        /// <summary>Minimum hover pad in canvas pixels so tiny collapsed-map discs stay clickable.</summary>
        public const float MinHitSize = 20f;

        /// <summary>World-space planet this pad belongs to. Set by <see cref="Bind"/>.</summary>
        MinimapBlipAnchor _anchor;

        /// <summary>Shared floating card — created once, shown/hidden on hover.</summary>
        static TipChrome s_Chrome;

        /// <summary>Which hover pad currently owns the tip (so Exit from an old pad cannot hide a newer hover).</summary>
        static MinimapPlanetHoverTip s_Active;

        /// <summary>Cached ScriptableObject that maps planet id → world name and ship family.</summary>
        static PlanetShipFamilyConfig s_FamilyConfig;

        /// <summary>True after we tried Resources.Load so we do not retry every hover.</summary>
        static bool s_TriedFamilyConfig;

        /// <summary>Reused by GetWorldCorners so hover placement does not allocate every LateUpdate.</summary>
        static readonly Vector3[] s_WorldCorners = new Vector3[4];

        /// <summary>World-name title on the hover card — same size the old single-line tip used.</summary>
        const float PlanetNameFontSize = 11f;

        /// <summary>Ship-family subtitle — smaller and lighter so the place name stays primary.</summary>
        const float FamilyNameFontSize = 8f;

        /// <summary>Weapon-type line under the family — smallest identity line on the card.</summary>
        const float WeaponNameFontSize = 7.5f;

        /// <summary>
        /// Caption above the reservoir track. Same size as the weapon line so the bar
        /// reads as telemetry, not a second title.
        /// </summary>
        const float GemCaptionFontSize = 7.5f;

        /// <summary>Digits inside the track. Slightly larger than the caption so the count is the readable part.</summary>
        const float GemValueFontSize = 9f;

        /// <summary>
        /// Track height in canvas pixels. Shorter than the dock header bar (18) because this
        /// card already sits on a small radar disc, but the same filled-image construction.
        /// </summary>
        const float GemBarHeight = 12f;

        /// <summary>Gap between the last identity line and the GEMS caption, and between that caption and the track.</summary>
        const float GemBarGap = 2f;

        /// <summary>Uppercase caption. Matches the leaderboard / dock reservoir, which is gem count, not population.</summary>
        const string GemCaptionText = "GEMS";

        /// <summary>
        /// Home-capital stamp on the hover card. Smaller than the place name, larger and heavier
        /// than the family line so it reads as a rank.
        /// </summary>
        const float HomeRoleFontSize = 9f;

        /// <summary>
        /// How much bigger the card is on the Comms Matrix map. The normal size is made for the small
        /// corner radar and is hard to read beside a map that fills half the screen.
        /// </summary>
        const float CommsMapScale = 1.7f;

        /// <summary>Same uppercase stamp the world-space planet label uses.</summary>
        const string HomePlanetRoleLabel = "HOME PLANET";

        /// <summary>Horizontal padding inside the card (left + right each).</summary>
        const float CardPadX = 8f;

        /// <summary>Top padding under the ice-blue rail.</summary>
        const float CardPadTop = 5f;

        /// <summary>Bottom padding under the last subtitle (or the name when none are shown).</summary>
        const float CardPadBottom = 4f;

        /// <summary>Gap between stacked identity lines on the hover card.</summary>
        const float LineGap = 1f;

        /// <summary>
        /// Tiny HUD card: dark glass fill, thin ice-blue rail, world name + smaller family subtitle.
        /// Kept smaller than the ship-stat calculation cards on purpose.
        /// </summary>
        struct TipChrome
        {
            public GameObject Root;
            public RectTransform RootRect;
            public TextMeshProUGUI NameLabel;
            public TextMeshProUGUI HomeRoleLabel;
            public TextMeshProUGUI FamilyLabel;
            public TextMeshProUGUI WeaponLabel;
            /// <summary>"GEMS" caption above the reservoir track.</summary>
            public TextMeshProUGUI GemCaption;
            /// <summary>Dark plate the fill clips inside. Top-anchored so <see cref="FitToText"/> can park it under the caption.</summary>
            public RectTransform GemBarRect;
            /// <summary>Owner-tinted horizontal fill. <c>fillAmount</c> is current gems divided by this world's cap.</summary>
            public Image GemFill;
            /// <summary>Current / cap drawn on top of the track so the numbers stay readable at any fill.</summary>
            public TextMeshProUGUI GemValue;
            public Canvas HostCanvas;
        }

        /// <summary>Last integers written into the gem value. MinValue forces the first paint after the tip hides.</summary>
        static int s_GemShownCurrent = int.MinValue;

        /// <summary>Last cap written into the gem value.</summary>
        static int s_GemShownCap = int.MinValue;

        /// <summary>Planet the last fill tint belonged to. A new hover must recolor even when the count matches.</summary>
        static int s_GemShownPlanetId = int.MinValue;

        /// <summary>Owner used for the last fill tint.</summary>
        static TeamId s_GemShownOwner;

        /// <summary>False until a hover has painted a tint, so the first planet is never skipped.</summary>
        static bool s_GemHaveOwner;

        /// <summary>1×1 white sprite shared by the track and the fill. A sliced UI sprite would not clip as a horizontal fill.</summary>
        static Sprite s_WhiteSprite;

        /// <summary>
        /// Adds (or reuses) a transparent circular hit pad on <paramref name="blipRoot"/>
        /// and binds it to <paramref name="anchor"/>. Call from planet-blip create / update.
        /// </summary>
        /// <param name="blipRoot">Planet blip RectTransform under the circular mask.</param>
        /// <param name="anchor">Hidden world anchor that holds PlanetId and family index.</param>
        /// <param name="blipSize">Current planet disc size in canvas pixels.</param>
        public static void AttachToPlanetBlip(RectTransform blipRoot, MinimapBlipAnchor anchor, float blipSize)
        {
            // --- Guard ---
            if (blipRoot == null || anchor == null)
                return;

            // --- Find or create the invisible hit pad ---
            // [UNITY] Children named HoverHit stay under the planet so the pad moves with the blip.
            Transform existing = blipRoot.Find("HoverHit");
            RectTransform hitRt;
            Image hitImg;
            MinimapPlanetHoverTip tip;
            if (existing == null)
            {
                var hitGo = new GameObject("HoverHit", typeof(RectTransform));
                hitGo.transform.SetParent(blipRoot, false);
                hitRt = hitGo.GetComponent<RectTransform>();
                hitRt.anchorMin = new Vector2(0.5f, 0.5f);
                hitRt.anchorMax = new Vector2(0.5f, 0.5f);
                hitRt.pivot = new Vector2(0.5f, 0.5f);
                hitRt.anchoredPosition = Vector2.zero;
                hitImg = hitGo.AddComponent<Image>();
                // [UNITY] alphaHitTestMinimumThreshold defaults to 0, so a fully transparent Image still receives rays.
                hitImg.color = Color.clear;
                hitImg.raycastTarget = true;
                tip = hitGo.AddComponent<MinimapPlanetHoverTip>();
            }
            else
            {
                hitRt = existing as RectTransform;
                hitImg = existing.GetComponent<Image>();
                tip = existing.GetComponent<MinimapPlanetHoverTip>();
                if (hitRt == null)
                    return;
                if (hitImg == null)
                    hitImg = existing.gameObject.AddComponent<Image>();
                if (tip == null)
                    tip = existing.gameObject.AddComponent<MinimapPlanetHoverTip>();
                hitImg.color = Color.clear;
                hitImg.raycastTarget = true;
            }

            // --- Size the pad ---
            // Disc can be smaller than a comfortable mouse target on the collapsed radar.
            float hit = Mathf.Max(MinHitSize, blipSize);
            hitRt.sizeDelta = new Vector2(hit, hit);
            tip.Bind(anchor);
        }

        /// <summary>
        /// Enables pointer hits on an existing Graphic (edge-marker arrow) and binds the planet.
        /// Edge markers live outside the circular mask, so we reuse their Image instead of adding a child.
        /// </summary>
        /// <param name="markerRoot">Edge-marker GameObject with an Image.</param>
        /// <param name="anchor">Planet (or home) anchor for that arrow.</param>
        public static void AttachToEdgeMarker(GameObject markerRoot, MinimapBlipAnchor anchor)
        {
            // --- Guard ---
            if (markerRoot == null || anchor == null)
                return;

            Image img = markerRoot.GetComponent<Image>();
            if (img == null)
                return;

            // [TITAN-ORBIT] Death-picker / comms Here clicks go through HandleMinimapClicks
            // (Input System), not EventSystem, so enabling raycast here does not steal those hits.
            img.raycastTarget = true;

            var tip = markerRoot.GetComponent<MinimapPlanetHoverTip>();
            if (tip == null)
                tip = markerRoot.AddComponent<MinimapPlanetHoverTip>();
            tip.Bind(anchor);
        }

        /// <summary>
        /// Stores the planet anchor this pad will name on hover.
        /// Called at create time and again if the same UI object is recycled.
        /// </summary>
        /// <param name="anchor">Minimap world anchor for this planet.</param>
        public void Bind(MinimapBlipAnchor anchor)
        {
            _anchor = anchor;
        }

        /// <summary>
        /// [UNITY] EventSystem hover enter. Builds the shared tip if needed, writes the world name
        /// plus home stamp / family / weapon subtitles, paints the gem reservoir bar, and shows the card.
        /// </summary>
        public void OnPointerEnter(PointerEventData eventData)
        {
            // --- Resolve names ---
            // Planet name is required — no card without a place name. Family can be blank
            // (missing catalog row) and the subtitle simply hides.
            string planetName = ResolvePlanetName(_anchor);
            if (string.IsNullOrWhiteSpace(planetName))
                return;

            EnsureChrome();
            if (s_Chrome.Root == null || s_Chrome.NameLabel == null)
                return;

            s_Active = this;
            s_Chrome.NameLabel.text = planetName;
            ApplyIdentityLines(_anchor);
            // Paint before layout so FitToText can measure the "current / cap" digits.
            ApplyGemBar(_anchor);
            s_Chrome.Root.SetActive(true);
            FitToText();
            PlaceBesideHoveredPlanet();
        }

        /// <summary>
        /// [UNITY] EventSystem click. A commander gets the order menu for this planet. Everyone
        /// else's click does nothing here, and the Comms Matrix and the respawn picker keep their
        /// own click handling in <see cref="MinimapController"/>.
        /// </summary>
        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left || !MinimapOrderMenu.CanOpen)
                return;
            HideSharedTip();
            MinimapOrderMenu.Open(_anchor, ResolvePlanetName(_anchor), eventData.position);
        }

        /// <summary>
        /// [UNITY] EventSystem hover exit. Hides the tip only if this pad still owns it
        /// (moving onto another planet fires Enter on the new pad first in some frames).
        /// </summary>
        public void OnPointerExit(PointerEventData eventData)
        {
            if (s_Active != this)
                return;

            HideSharedTip();
        }

        /// <summary>Hides the tip if this pad is destroyed, deactivated, or the blip leaves the circle.</summary>
        void OnDisable()
        {
            if (s_Active == this)
                HideSharedTip();
        }

        /// <summary>
        /// Keeps the tip glued to the hovered planet blip while this pad owns it.
        /// LateUpdate runs after <see cref="MinimapController"/> moves blips so the card tracks the disc.
        /// Also refreshes the gem bar, because deposits can change the reservoir while the pointer stays put.
        /// </summary>
        void LateUpdate()
        {
            if (s_Active != this || s_Chrome.Root == null || !s_Chrome.Root.activeSelf)
                return;

            // Deposits can change the reservoir while the card is open. Refit only when
            // the digit string changes so we do not rebuild TMP meshes every frame.
            if (ApplyGemBar(_anchor))
                FitToText();
            PlaceBesideHoveredPlanet();
        }

        /// <summary>Deactivates the shared card and clears the active-pad pointer.</summary>
        static void HideSharedTip()
        {
            s_Active = null;
            // Next hover must rewrite the count even if it matches the planet we just left.
            s_GemShownCurrent = int.MinValue;
            s_GemShownCap = int.MinValue;
            s_GemShownPlanetId = int.MinValue;
            s_GemHaveOwner = false;
            if (s_Chrome.Root != null)
                s_Chrome.Root.SetActive(false);
        }

        /// <summary>
        /// Same proper world name the world-space planet label shows (not the ship family).
        /// </summary>
        /// <param name="anchor">Planet blip anchor (null-safe).</param>
        /// <returns>Display name, or empty when config / family is missing.</returns>
        static string ResolvePlanetName(MinimapBlipAnchor anchor)
        {
            if (anchor == null)
                return string.Empty;

            PlanetShipFamilyConfig config = GetFamilyConfig();
            if (config == null)
                return string.Empty;

            // [TITAN-ORBIT] Homes name by team id (Helios, Thalassa, …). Neutrals name by
            // PlanetId (100+). Family index only matters if the designer filled planetName.
            return config.GetPlanetDisplayName(
                anchor.PlanetId,
                anchor.IsHomePlanet,
                anchor.ShipFamilyConfigIndex);
        }

        /// <summary>
        /// Ship-tree label for this planet (Astro Eagle, Cosmic Shark, …).
        /// Same catalog string hulls and the upgrade tree use — not the gun-type subtitle
        /// the world label shows under the place name.
        /// </summary>
        /// <param name="anchor">Planet blip anchor (null-safe).</param>
        /// <returns>Family display name, or empty when the catalog row is missing.</returns>
        static string ResolveFamilyName(MinimapBlipAnchor anchor)
        {
            if (anchor == null)
                return string.Empty;

            PlanetShipFamilyConfig config = GetFamilyConfig();
            if (config == null)
                return string.Empty;

            // [TITAN-ORBIT] Homes always resolve to the home family (index 0 / Astro Eagle).
            // Neutrals use the ghosted ShipFamilyConfigIndex written by MinimapEcsEntitySync.
            return config.GetFamilyDisplayName(
                anchor.PlanetId,
                anchor.IsHomePlanet,
                anchor.ShipFamilyConfigIndex);
        }

        /// <summary>
        /// Weapon-type label for this planet (Fireballs, Rift, …).
        /// Same catalog string the world-space planet and moon labels show under the family.
        /// </summary>
        static string ResolveWeaponName(MinimapBlipAnchor anchor)
        {
            if (anchor == null)
                return string.Empty;

            PlanetShipFamilyConfig config = GetFamilyConfig();
            if (config == null)
                return string.Empty;

            return config.GetPlanetBulletTypeName(
                anchor.PlanetId,
                anchor.IsHomePlanet,
                anchor.ShipFamilyConfigIndex,
                anchor.BulletBankIndex);
        }

        /// <summary>
        /// Writes the identity stack under the world name: HOME PLANET on capitals,
        /// then family and weapon on every planet.
        /// </summary>
        /// <param name="anchor">Hovered planet blip (null-safe).</param>
        static void ApplyIdentityLines(MinimapBlipAnchor anchor)
        {
            // Same rule as the crown: a captured capital is an ordinary planet.
            bool isHome = anchor != null &&
                          TeamElimination.IsStandingCapital(anchor.PlanetId, anchor.IsHomePlanet, anchor.Team);
            ApplyLine(
                s_Chrome.HomeRoleLabel,
                isHome ? HomePlanetRoleLabel : string.Empty,
                HomeRoleFontSize,
                FontStyles.Bold,
                FontWeight.Black,
                1.6f,
                new Color(0.88f, 0.92f, 0.98f, 1f));
            ApplyLine(
                s_Chrome.FamilyLabel,
                ResolveFamilyName(anchor),
                FamilyNameFontSize,
                FontStyles.Bold,
                FontWeight.Regular,
                0f,
                new Color(0.72f, 0.84f, 0.96f, 0.92f));
            // Commanders learn about the order menu right where they can use it.
            string weapon = ResolveWeaponName(anchor);
            if (MinimapOrderMenu.CanOpen)
                weapon += (string.IsNullOrEmpty(weapon) ? "" : "\n") + "<color=#FFCC52>Click to give an order</color>";
            ApplyLine(
                s_Chrome.WeaponLabel,
                weapon,
                WeaponNameFontSize,
                FontStyles.Bold,
                FontWeight.Regular,
                0f,
                new Color(0.62f, 0.78f, 0.95f, 0.82f));
        }

        /// <summary>Shows or hides one hover-card line and applies its type style.</summary>
        static void ApplyLine(
            TextMeshProUGUI label,
            string text,
            float fontSize,
            FontStyles style,
            FontWeight weight,
            float tracking,
            Color color)
        {
            if (label == null)
                return;

            bool show = !string.IsNullOrWhiteSpace(text);
            label.gameObject.SetActive(show);
            if (!show)
                return;

            label.text = text;
            label.fontSize = fontSize;
            label.fontStyle = style;
            label.fontWeight = weight;
            label.characterSpacing = tracking;
            label.color = color;
        }

        /// <summary>Loads <c>Resources/PlanetShipFamilyConfig</c> once.</summary>
        static PlanetShipFamilyConfig GetFamilyConfig()
        {
            if (s_TriedFamilyConfig)
                return s_FamilyConfig;

            s_TriedFamilyConfig = true;
            s_FamilyConfig = Resources.Load<PlanetShipFamilyConfig>("PlanetShipFamilyConfig");
            return s_FamilyConfig;
        }

        /// <summary>
        /// Builds the shared card under the minimap root (outside the circular Mask) so the
        /// name is not clipped and is not faded when the expanded map hides sibling HUD.
        /// Rebuilds if this session still has an older card that is missing the gem bar.
        /// </summary>
        void EnsureChrome()
        {
            if (s_Chrome.Root != null)
            {
                // --- Reuse current identity card ---
                if (s_Chrome.FamilyLabel != null &&
                    s_Chrome.HomeRoleLabel != null &&
                    s_Chrome.WeaponLabel != null &&
                    s_Chrome.GemFill != null &&
                    s_Chrome.GemCaption != null)
                {
                    // Hot-reload: keep the sit-on-top pivot even if this card was built with the old (0,0) pivot.
                    if (s_Chrome.RootRect != null)
                        s_Chrome.RootRect.pivot = new Vector2(0.5f, 0f);
                    return;
                }

                // --- Stale chrome (name-only, or identity lines without the gem bar) ---
                // [UNITY] Destroy the leftover GameObject so we do not leak a second tooltip.
                Destroy(s_Chrome.Root);
                s_Chrome = default;
            }

            // --- Host: minimap root, not canvas ---
            // ApplyHideNonMinimapUi fades canvas siblings when expanded. Parenting here keeps the tip visible.
            var minimap = GetComponentInParent<MinimapController>();
            Transform host = minimap != null ? minimap.transform : transform;
            Canvas canvas = host.GetComponentInParent<Canvas>();

            var root = new GameObject("MinimapPlanetNameTooltip");
            root.transform.SetParent(host, false);
            var rootRt = root.AddComponent<RectTransform>();
            // Point-anchor at the parent centre. Collapsed minimap pivot is bottom-right —
            // PlaceBesideHoveredPlanet converts pivot-local screen points into this anchor space.
            rootRt.anchorMin = new Vector2(0.5f, 0.5f);
            rootRt.anchorMax = new Vector2(0.5f, 0.5f);
            // Bottom-centre: the card sits on the planet's top, not under the cursor.
            rootRt.pivot = new Vector2(0.5f, 0f);
            rootRt.sizeDelta = new Vector2(80f, 28f);

            // [TITAN-ORBIT] Same void glass as ShipStatTooltipChrome — small nameplate, not a calc card.
            Image fill = root.AddComponent<Image>();
            fill.color = new Color(0.012f, 0.016f, 0.028f, 0.96f);
            fill.raycastTarget = false;

            var accentGo = new GameObject("Accent", typeof(RectTransform));
            accentGo.transform.SetParent(root.transform, false);
            var accentRt = accentGo.GetComponent<RectTransform>();
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.anchoredPosition = Vector2.zero;
            accentRt.sizeDelta = new Vector2(0f, 2f);
            Image accent = accentGo.AddComponent<Image>();
            accent.color = new Color(0.35f, 0.72f, 0.95f, 0.95f);
            accent.raycastTarget = false;

            // --- Identity stack: place name, optional HOME PLANET, family, weapon, then the gem bar ---
            // Labels hang from the top so FitToText can grow the card downward.
            TextMeshProUGUI nameLabel = CreateLineLabel(
                "Name",
                root.transform,
                PlanetNameFontSize,
                FontStyles.Bold,
                new Color(0.88f, 0.92f, 0.98f, 1f));
            TextMeshProUGUI homeRoleLabel = CreateLineLabel(
                "HomeRole",
                root.transform,
                HomeRoleFontSize,
                FontStyles.Bold,
                new Color(0.88f, 0.92f, 0.98f, 1f));
            TextMeshProUGUI familyLabel = CreateLineLabel(
                "Family",
                root.transform,
                FamilyNameFontSize,
                FontStyles.Bold,
                new Color(0.72f, 0.84f, 0.96f, 0.92f));
            TextMeshProUGUI weaponLabel = CreateLineLabel(
                "Weapon",
                root.transform,
                WeaponNameFontSize,
                FontStyles.Bold,
                new Color(0.62f, 0.78f, 0.95f, 0.82f));
            TextMeshProUGUI gemCaption = CreateLineLabel(
                "GemCaption",
                root.transform,
                GemCaptionFontSize,
                FontStyles.Bold,
                new Color(0.62f, 0.78f, 0.95f, 0.82f));
            gemCaption.text = GemCaptionText;
            CreateGemBar(root.transform, out RectTransform gemBarRect, out Image gemFill, out TextMeshProUGUI gemValue);

            root.transform.SetAsLastSibling();
            root.SetActive(false);

            s_Chrome = new TipChrome
            {
                Root = root,
                RootRect = rootRt,
                NameLabel = nameLabel,
                HomeRoleLabel = homeRoleLabel,
                FamilyLabel = familyLabel,
                WeaponLabel = weaponLabel,
                GemCaption = gemCaption,
                GemBarRect = gemBarRect,
                GemFill = gemFill,
                GemValue = gemValue,
                HostCanvas = canvas
            };
            s_GemShownCurrent = int.MinValue;
            s_GemShownCap = int.MinValue;
            s_GemShownPlanetId = int.MinValue;
            s_GemHaveOwner = false;
        }

        /// <summary>
        /// Builds one left-aligned HUD line under the tooltip root.
        /// Anchored to the top so the family line can sit under the world name without a layout group.
        /// </summary>
        /// <param name="objectName">Child name (Name / Family).</param>
        /// <param name="parent">Tooltip root.</param>
        /// <param name="fontSize">TMP point size.</param>
        /// <param name="style">Bold for the place name, Normal for the family subtitle.</param>
        /// <param name="color">Near-white title vs cooler caption blue.</param>
        static TextMeshProUGUI CreateLineLabel(
            string objectName,
            Transform parent,
            float fontSize,
            FontStyles style,
            Color color)
        {
            var go = new GameObject(objectName, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = Vector2.zero;
            rt.sizeDelta = new Vector2(-(CardPadX * 2f), fontSize + 4f);

            var label = go.AddComponent<TextMeshProUGUI>();
            label.fontSize = fontSize;
            label.fontStyle = style;
            label.alignment = TextAlignmentOptions.MidlineLeft;
            label.color = color;
            label.raycastTarget = false;
            label.enableWordWrapping = false;
            label.overflowMode = TextOverflowModes.Overflow;
            ApplyHudFont(label);
            return label;
        }

        /// <summary>Prefers Shift Rajdhani so the tip matches other HUD chrome.</summary>
        static void ApplyHudFont(TextMeshProUGUI tmp)
        {
            if (tmp == null)
                return;

            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            if (font != null)
                tmp.font = font;
            else if (TMP_Settings.defaultFontAsset != null)
                tmp.font = TMP_Settings.defaultFontAsset;
        }

        /// <summary>
        /// Shrinks or grows the card to the world name, any visible identity lines, and the gem bar.
        /// Parks each line from the top: name, HOME PLANET, family, weapon, then GEMS and the track.
        /// </summary>
        static void FitToText()
        {
            if (s_Chrome.NameLabel == null || s_Chrome.RootRect == null)
                return;

            // --- Measure visible lines ---
            Vector2 namePref = MeasureLine(s_Chrome.NameLabel);
            bool showHome = IsShown(s_Chrome.HomeRoleLabel);
            bool showFamily = IsShown(s_Chrome.FamilyLabel);
            bool showWeapon = IsShown(s_Chrome.WeaponLabel);
            bool showGems = s_Chrome.GemBarRect != null && s_Chrome.GemCaption != null;
            Vector2 homePref = showHome ? MeasureLine(s_Chrome.HomeRoleLabel) : Vector2.zero;
            Vector2 familyPref = showFamily ? MeasureLine(s_Chrome.FamilyLabel) : Vector2.zero;
            Vector2 weaponPref = showWeapon ? MeasureLine(s_Chrome.WeaponLabel) : Vector2.zero;
            Vector2 gemCaptionPref = showGems ? MeasureLine(s_Chrome.GemCaption) : Vector2.zero;
            Vector2 gemValuePref = showGems && s_Chrome.GemValue != null
                ? MeasureLine(s_Chrome.GemValue)
                : Vector2.zero;

            float textWidth = namePref.x;
            if (showHome)
                textWidth = Mathf.Max(textWidth, homePref.x);
            if (showFamily)
                textWidth = Mathf.Max(textWidth, familyPref.x);
            if (showWeapon)
                textWidth = Mathf.Max(textWidth, weaponPref.x);
            if (showGems)
                textWidth = Mathf.Max(textWidth, gemCaptionPref.x, gemValuePref.x);

            int extraLines = (showHome ? 1 : 0) + (showFamily ? 1 : 0) + (showWeapon ? 1 : 0);
            float gaps = extraLines * LineGap;
            float extraHeight = homePref.y + familyPref.y + weaponPref.y;
            // Caption, a small gap, and the track sit under the identity stack.
            float gemBlock = showGems ? GemBarGap + gemCaptionPref.y + GemBarGap + GemBarHeight : 0f;
            float width = Mathf.Clamp(textWidth + (CardPadX * 2f), 72f, 220f);
            float height = Mathf.Max(20f, CardPadTop + namePref.y + gaps + extraHeight + gemBlock + CardPadBottom);
            s_Chrome.RootRect.sizeDelta = new Vector2(width, height);

            // --- Park lines from the top ---
            float lineWidth = -(CardPadX * 2f);
            float y = -CardPadTop;
            PlaceLine(s_Chrome.NameLabel.rectTransform, y, namePref.y, lineWidth);
            y -= namePref.y;
            if (showHome)
            {
                y -= LineGap;
                PlaceLine(s_Chrome.HomeRoleLabel.rectTransform, y, homePref.y, lineWidth);
                y -= homePref.y;
            }

            if (showFamily)
            {
                y -= LineGap;
                PlaceLine(s_Chrome.FamilyLabel.rectTransform, y, familyPref.y, lineWidth);
                y -= familyPref.y;
            }

            if (showWeapon)
            {
                y -= LineGap;
                PlaceLine(s_Chrome.WeaponLabel.rectTransform, y, weaponPref.y, lineWidth);
                y -= weaponPref.y;
            }

            if (!showGems)
                return;

            // GEMS caption, then the track. The count lives inside the track, so it adds no extra height.
            y -= GemBarGap;
            PlaceLine(s_Chrome.GemCaption.rectTransform, y, gemCaptionPref.y, lineWidth);
            y -= gemCaptionPref.y + GemBarGap;
            PlaceLine(s_Chrome.GemBarRect, y, GemBarHeight, lineWidth);
        }

        /// <summary>True when this hover-card line exists and is currently shown.</summary>
        static bool IsShown(TextMeshProUGUI label) =>
            label != null && label.gameObject.activeSelf;

        /// <summary>Preferred size for one hover-card TMP after a mesh update.</summary>
        static Vector2 MeasureLine(TextMeshProUGUI label)
        {
            label.ForceMeshUpdate();
            return label.GetPreferredValues(label.text);
        }

        /// <summary>
        /// Sets one top-anchored line's local Y and height inside the card.
        /// </summary>
        /// <param name="rt">Name or Family RectTransform.</param>
        /// <param name="anchoredY">Negative offset from the card top (under the rail).</param>
        /// <param name="height">Preferred TMP height for this line.</param>
        /// <param name="widthDelta">Negative width inset so left/right padding stays even.</param>
        static void PlaceLine(RectTransform rt, float anchoredY, float height, float widthDelta)
        {
            if (rt == null)
                return;

            rt.anchoredPosition = new Vector2(0f, anchoredY);
            rt.sizeDelta = new Vector2(widthDelta, Mathf.Max(8f, height));
        }

        /// <summary>
        /// Builds the reservoir track under the tooltip root: dark plate, left-to-right fill,
        /// and a centered current / cap. Same construction as the leaderboard gem bar and the
        /// dock header bar, sized down for this card.
        /// </summary>
        /// <param name="parent">Tooltip root. The bar is top-anchored so <see cref="FitToText"/> can place it.</param>
        /// <param name="barRt">Track rect. Height is set later by <see cref="FitToText"/>.</param>
        /// <param name="fill">Clipped fill image. Starts empty.</param>
        /// <param name="value">Count label stretched over the track.</param>
        static void CreateGemBar(Transform parent, out RectTransform barRt, out Image fill, out TextMeshProUGUI value)
        {
            // --- Track ---
            // [UNITY] A plain Image is the empty plate. The child fill clips across it.
            var barGo = new GameObject("GemBar", typeof(RectTransform));
            barGo.transform.SetParent(parent, false);
            barRt = barGo.GetComponent<RectTransform>();
            barRt.anchorMin = new Vector2(0f, 1f);
            barRt.anchorMax = new Vector2(1f, 1f);
            barRt.pivot = new Vector2(0.5f, 1f);
            barRt.anchoredPosition = Vector2.zero;
            barRt.sizeDelta = new Vector2(-(CardPadX * 2f), GemBarHeight);
            var track = barGo.AddComponent<Image>();
            track.sprite = GetWhiteSprite();
            track.color = new Color(0.04f, 0.055f, 0.09f, 0.95f);
            track.raycastTarget = false;

            // --- Fill ---
            // [UNITY] Filled horizontal clips the owner tint from the left as the reservoir fills.
            var fillGo = new GameObject("Fill", typeof(RectTransform));
            fillGo.transform.SetParent(barGo.transform, false);
            StretchFull(fillGo.GetComponent<RectTransform>());
            fill = fillGo.AddComponent<Image>();
            fill.sprite = GetWhiteSprite();
            fill.type = Image.Type.Filled;
            fill.fillMethod = Image.FillMethod.Horizontal;
            fill.fillOrigin = (int)Image.OriginHorizontal.Left;
            fill.fillAmount = 0f;
            fill.color = new Color(0.45f, 0.62f, 0.82f, 0.92f);
            fill.raycastTarget = false;

            // --- Count ---
            // Dark outline so the digits stay readable on both the empty plate and a bright team fill.
            var valueGo = new GameObject("Value", typeof(RectTransform));
            valueGo.transform.SetParent(barGo.transform, false);
            StretchFull(valueGo.GetComponent<RectTransform>());
            value = valueGo.AddComponent<TextMeshProUGUI>();
            value.text = "0 / 0";
            value.fontSize = GemValueFontSize;
            value.fontStyle = FontStyles.Bold;
            value.alignment = TextAlignmentOptions.Center;
            value.color = new Color(0.94f, 0.96f, 1f, 1f);
            value.outlineWidth = 0.18f;
            value.outlineColor = new Color32(0, 0, 0, 220);
            value.raycastTarget = false;
            value.enableWordWrapping = false;
            value.overflowMode = TextOverflowModes.Overflow;
            ApplyHudFont(value);
        }

        /// <summary>
        /// Writes this planet's reservoir into the shared bar.
        /// Current gems come from the blip (<see cref="MinimapBlipAnchor.CurrentGems"/>).
        /// The cap is <see cref="EcsGameBridge.GetPlanetLevelGemCap"/> — home worlds start
        /// at 200 and double each level; smaller worlds scale by body size. The fill uses
        /// the owner's team color, or ice when the world is unowned.
        /// </summary>
        /// <param name="anchor">Hovered planet. Null paints an empty track.</param>
        /// <returns>True when the digit string changed, so the card should refit.</returns>
        static bool ApplyGemBar(MinimapBlipAnchor anchor)
        {
            if (s_Chrome.GemFill == null)
                return false;

            // --- Count and cap ---
            // [TITAN-ORBIT] Same rounding the leaderboard uses: whole gems, clamped to the cap.
            int level = anchor != null ? Mathf.Max(1, anchor.PlanetLevel) : 1;
            int planetId = anchor != null ? anchor.PlanetId : 0;
            // One hovered world. The cap helper reads the per-frame planet cache labels
            // already fill, so this is not a second planet gather.
            int cap = 0;
            if (planetId > 0)
                cap = Mathf.Max(0, Mathf.RoundToInt(EcsGameBridge.GetPlanetLevelGemCap(planetId, level)));

            int shown = 0;
            if (anchor != null)
                shown = Mathf.Clamp(Mathf.RoundToInt(anchor.CurrentGems), 0, cap);

            s_Chrome.GemFill.fillAmount = cap > 0 ? shown / (float)cap : 0f;

            // --- Owner tint ---
            // Skip the color write when this is still the same world and the same owner.
            TeamId owner = anchor != null ? anchor.Team : TeamId.None;
            if (!s_GemHaveOwner || owner != s_GemShownOwner || planetId != s_GemShownPlanetId)
            {
                s_GemHaveOwner = true;
                s_GemShownOwner = owner;
                s_GemShownPlanetId = planetId;
                s_Chrome.GemFill.color = GemFillForOwner(owner);
            }

            if (s_Chrome.GemValue == null || (shown == s_GemShownCurrent && cap == s_GemShownCap))
                return false;

            // Assigning .text allocates, so this only runs when the integers actually change.
            s_GemShownCurrent = shown;
            s_GemShownCap = cap;
            s_Chrome.GemValue.text = shown + " / " + cap;
            return true;
        }

        /// <summary>
        /// Fill tint for the world that owns this reservoir. Unowned worlds use ice so the
        /// track still shows a fill. Same colors as the leaderboard gem bar.
        /// </summary>
        /// <param name="owner">Planet team. <see cref="TeamId.None"/> is uncaptured.</param>
        static Color GemFillForOwner(TeamId owner)
        {
            if (owner == TeamId.None)
                return new Color(0.45f, 0.62f, 0.82f, 0.92f);

            Color color = owner.ToColor();
            color.a = 0.92f;
            return color;
        }

        /// <summary>
        /// 1×1 white sprite for the reservoir track and fill. Created once.
        /// A sliced panel sprite would not clip as a horizontal fill.
        /// </summary>
        static Sprite GetWhiteSprite()
        {
            if (s_WhiteSprite != null)
                return s_WhiteSprite;

            Texture2D texture = Texture2D.whiteTexture;
            s_WhiteSprite = Sprite.Create(
                texture,
                new Rect(0f, 0f, texture.width, texture.height),
                new Vector2(0.5f, 0.5f),
                100f);
            s_WhiteSprite.name = "MinimapPlanetHoverWhite";
            return s_WhiteSprite;
        }

        /// <summary>Stretches a widget to its parent. Used by the gem track's fill and count.</summary>
        static void StretchFull(RectTransform rt)
        {
            if (rt == null)
                return;

            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            rt.pivot = new Vector2(0.5f, 0.5f);
        }

        /// <summary>
        /// Parks the card just above the hovered planet disc (or edge arrow).
        /// <para>
        /// Collapsed radar uses pivot (1,0) bottom-right; expanded uses (0.5, 0.5).
        /// <see cref="RectTransformUtility.ScreenPointToLocalPointInRectangle"/> is pivot-local,
        /// but this card's <c>anchoredPosition</c> is centre-anchor — those only match when expanded.
        /// We convert explicitly so the name stays on the planet in both modes.
        /// </para>
        /// The tip is allowed to sit just outside the small circle (clamped to the HUD canvas,
        /// not the 150px radar) so a wide name is not shoved to the opposite side of the disc.
        /// </summary>
        void PlaceBesideHoveredPlanet()
        {
            if (s_Chrome.RootRect == null || s_Chrome.HostCanvas == null)
                return;

            var hoverRt = transform as RectTransform;
            if (hoverRt == null)
                return;

            // Planet pads live on a HoverHit child — pin to the disc itself, not the larger hit box.
            RectTransform visualRt = hoverRt;
            if (hoverRt.name == "HoverHit" && hoverRt.parent is RectTransform parentBlip)
                visualRt = parentBlip;

            var canvasRt = s_Chrome.HostCanvas.transform as RectTransform;
            if (canvasRt == null)
                return;

            RectTransform parentRt = s_Chrome.RootRect.parent as RectTransform;
            if (parentRt == null)
                parentRt = canvasRt;

            MinimapController map = MinimapController.Instance;
            float cardScale = map != null && map.IsCommsDocked ? CommsMapScale : 1f;
            s_Chrome.RootRect.localScale = new Vector3(cardScale, cardScale, 1f);

            // [UNITY] Qualify Camera — TitanOrbit.Camera is a namespace and would steal the short name.
            UnityEngine.Camera uiCam = s_Chrome.HostCanvas.renderMode == RenderMode.ScreenSpaceOverlay
                ? null
                : s_Chrome.HostCanvas.worldCamera;

            // --- Anchor point: top-centre of the disc, or screen-up from a rotated edge arrow ---
            // GetWorldCorners is clockwise from bottom-left: 0=BL, 1=TL, 2=TR, 3=BR.
            visualRt.GetWorldCorners(s_WorldCorners);
            bool rotated = Mathf.Abs(Mathf.DeltaAngle(visualRt.eulerAngles.z, 0f)) > 1f;
            Vector3 attachWorld;
            if (rotated)
            {
                // Edge arrows spin to point off-map; "local top" is not screen-up. Use the AABB centre.
                attachWorld = (s_WorldCorners[0] + s_WorldCorners[2]) * 0.5f;
            }
            else
            {
                attachWorld = (s_WorldCorners[1] + s_WorldCorners[2]) * 0.5f;
            }

            Vector2 screen = RectTransformUtility.WorldToScreenPoint(uiCam, attachWorld);
            // A few pixels above the disc so the card does not cover the population number.
            screen += new Vector2(0f, rotated ? 14f : 6f);

            if (!TryScreenToAnchoredPosition(s_Chrome.RootRect, parentRt, screen, uiCam, out Vector2 anchored))
                return;

            s_Chrome.RootRect.anchoredPosition = ClampAnchoredToCanvas(
                s_Chrome.RootRect, parentRt, canvasRt, anchored);
            s_Chrome.Root.transform.SetAsLastSibling();
        }

        /// <summary>
        /// Converts a screen pixel into <paramref name="child"/>.<c>anchoredPosition</c>.
        /// Handles the collapsed-minimap case where parent pivot ≠ child point-anchor.
        /// </summary>
        /// <returns>False when the screen point cannot be mapped into the parent rectangle.</returns>
        static bool TryScreenToAnchoredPosition(
            RectTransform child,
            RectTransform parent,
            Vector2 screen,
            UnityEngine.Camera uiCam,
            out Vector2 anchored)
        {
            anchored = default;
            if (child == null || parent == null)
                return false;

            // Pivot-local: (0,0) is parent.pivot, not the child's anchor.
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, screen, uiCam, out Vector2 fromPivot))
                return false;

            // Point-anchor children: anchoredPosition is the child's pivot relative to that anchor.
            // Anchor location in the same pivot-local space = parentSize * (anchor - pivot).
            Vector2 parentSize = parent.rect.size;
            Vector2 anchorFromPivot = Vector2.Scale(parentSize, child.anchorMin - parent.pivot);
            anchored = fromPivot - anchorFromPivot;
            return true;
        }

        /// <summary>
        /// Nudges <paramref name="anchored"/> so the card stays on the HUD canvas.
        /// Does <b>not</b> clamp to the small minimap rect — a name wider than the radar
        /// is allowed to hang into the game view.
        /// </summary>
        static Vector2 ClampAnchoredToCanvas(
            RectTransform child,
            RectTransform parent,
            RectTransform canvasRt,
            Vector2 anchored)
        {
            if (child == null || parent == null || canvasRt == null)
                return anchored;

            Vector2 size = child.rect.size;
            if (size.x < 1f)
                size = child.sizeDelta;
            size *= child.localScale.x;

            // Child AABB in parent pivot-local space (same space as ScreenPointToLocalPointInRectangle).
            Vector2 parentSize = parent.rect.size;
            Vector2 anchorFromPivot = Vector2.Scale(parentSize, child.anchorMin - parent.pivot);
            Vector2 pivotLocal = anchored + anchorFromPivot;
            Vector2 childPivot = child.pivot;
            float xMin = pivotLocal.x - size.x * childPivot.x;
            float xMax = pivotLocal.x + size.x * (1f - childPivot.x);
            float yMin = pivotLocal.y - size.y * childPivot.y;
            float yMax = pivotLocal.y + size.y * (1f - childPivot.y);

            canvasRt.GetWorldCorners(s_WorldCorners);
            Vector2 canvasMin = parent.InverseTransformPoint(s_WorldCorners[0]);
            Vector2 canvasMax = parent.InverseTransformPoint(s_WorldCorners[2]);

            const float pad = 4f;
            float dx = 0f;
            float dy = 0f;
            if (xMin < canvasMin.x + pad)
                dx = canvasMin.x + pad - xMin;
            else if (xMax > canvasMax.x - pad)
                dx = canvasMax.x - pad - xMax;
            if (yMin < canvasMin.y + pad)
                dy = canvasMin.y + pad - yMin;
            else if (yMax > canvasMax.y - pad)
                dy = canvasMax.y - pad - yMax;

            return anchored + new Vector2(dx, dy);
        }
    }
}
