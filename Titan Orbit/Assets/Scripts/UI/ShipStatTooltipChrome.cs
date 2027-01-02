using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Builds the shared sci-fi "calculation card" chrome for ship-stat hover tips
    /// (ability chips + speedometer bands). Presentation-only — no ECS reads/writes.
    /// <para>
    /// [TITAN-ORBIT] Dark void glass + thin category accent. Avoids bright Shift "Filled"
    /// sprites as the panel background (those washed out / overlapped the title). Section
    /// banners in rich text (<see cref="AppendSectionBanner"/>) split PARTS / PIPELINE / LIVE
    /// blocks inside the single TMP body.
    /// </para>
    /// Paired with <see cref="ShipAttributeUpgradeHUD"/> and <see cref="ShipSpeedometerHUD"/>.
    /// </summary>
    public static class ShipStatTooltipChrome
    {
        /// <summary>Handles returned by <see cref="Build"/> so hosts can tint accents and size the body.</summary>
        public struct Handles
        {
            /// <summary>Root GameObject (activate/deactivate on hover).</summary>
            public GameObject Root;

            /// <summary>Root rect — hosts set pivot, sizeDelta, and anchoredPosition.</summary>
            public RectTransform RootRect;

            /// <summary>Rich-text body TMP (hosts set .text from breakdown builders).</summary>
            public TextMeshProUGUI BodyLabel;

            /// <summary>Top caption ("ABILITY MATRIX" / "TELEMETRY").</summary>
            public TextMeshProUGUI CaptionLabel;

            /// <summary>Thin category/section accent along the top edge.</summary>
            public Image AccentStripe;

            /// <summary>Optional outline-only frame (muted; not accent-flooded).</summary>
            public Image FrameImage;

            /// <summary>
            /// Extra vertical padding (canvas units) to add on top of <c>preferredHeight</c>
            /// when sizing the root — covers caption strip + insets around the body.
            /// </summary>
            public float ExtraHeightPadding;

            /// <summary>Clips the body when it is taller than the card. Null until <see cref="EnableBodyScroll"/>.</summary>
            public RectTransform BodyViewport;

            /// <summary>Thin rail beside the body. Only shown while the body overflows.</summary>
            public GameObject ScrollTrack;

            /// <summary>Lit part of the rail. Its anchors are the visible slice of the body.</summary>
            public RectTransform ScrollThumb;

            /// <summary>Right-hand caption text that says how to scroll. Only shown while the body overflows.</summary>
            public TextMeshProUGUI ScrollHint;
        }

        // --- Palette: near-black glass; accents stay on the thin stripe only ---
        // [TITAN-ORBIT] User preference: dark backgrounds, keep coloured accents.
        // Fully opaque so leaderboard / ship icons cannot bleed through the tip body.
        static readonly Color FillColor = new Color(0.012f, 0.016f, 0.028f, 1f);
        static readonly Color CaptionPlateColor = new Color(0.018f, 0.028f, 0.045f, 1f);
        static readonly Color SeparatorColor = new Color(0.12f, 0.18f, 0.28f, 0.85f);
        static readonly Color FrameTint = new Color(0.22f, 0.32f, 0.45f, 0.55f);
        static readonly Color CaptionTextColor = new Color(0.62f, 0.78f, 0.95f, 0.92f);
        static readonly Color BodyTextColor = new Color(0.88f, 0.92f, 0.98f, 1f);
        static readonly Color BracketColor = new Color(0.35f, 0.55f, 0.75f, 0.55f);
        static readonly Color DefaultAccent = new Color(0.35f, 0.72f, 0.95f, 0.95f);

        /// <summary>Muted rail colour for section dividers.</summary>
        public const string SectionRailHex = "2A3A4E";

        const string LineHeightClose = "</line-height>";

        static SpinCardShiftVisuals _cachedVisuals;
        static TMP_FontAsset _cachedRajdhani;
        static bool _triedVisuals;
        static bool _triedFont;

        /// <summary>
        /// Creates a floating telemetry card under <paramref name="parent"/>.
        /// Starts inactive. Scale multipliers keep mobile / HUD scale consistent with hosts.
        /// </summary>
        /// <param name="name">GameObject name (e.g. ShipAbilityStatTooltip).</param>
        /// <param name="parent">Canvas / HUD transform that owns positioning.</param>
        /// <param name="caption">Short uppercase label in the header strip.</param>
        /// <param name="width">Initial width in canvas units (already scaled by caller).</param>
        /// <param name="height">Initial height in canvas units (already scaled by caller).</param>
        /// <param name="uiScale">Uniform scale for fonts, padding, brackets (1 = desktop).</param>
        /// <returns>Handles the host stores for show/hide, tint, and text refresh.</returns>
        public static Handles Build(
            string name,
            Transform parent,
            string caption,
            float width,
            float height,
            float uiScale)
        {
            float s = Mathf.Max(0.5f, uiScale);

            // --- Root ---
            // [UNITY] No Image on the root — children paint fill/frame so Outline cannot soft-blur the cut corners.
            var root = new GameObject(name);
            root.transform.SetParent(parent, false);
            var rootRt = root.AddComponent<RectTransform>();
            rootRt.sizeDelta = new Vector2(width, height);

            SpinCardShiftVisuals visuals = ResolveVisuals();

            // --- Opaque dark fill (solid — no bright Shift "Background Basic" wash) ---
            Image fill = CreateChildImage(root.transform, "Fill", stretch: true);
            fill.color = FillColor;
            fill.raycastTarget = false;
            // Intentional: do NOT assign innerPanelSliced — those assets read as bright coloured plates.

            // --- Outline-only frame (3px cut if available; else UI Outline) ---
            Image frame = null;
            Sprite outlineSprite = visuals != null ? visuals.iconDockSliced : null;
            if (outlineSprite != null)
            {
                // [TITAN-ORBIT] iconDock = Cut Frame 3px — hollow border, does not paint a bright fill over text.
                frame = CreateChildImage(root.transform, "Frame", stretch: true);
                frame.sprite = outlineSprite;
                frame.type = Image.Type.Sliced;
                frame.color = FrameTint;
                frame.raycastTarget = false;
            }
            else
            {
                var outline = root.AddComponent<Outline>();
                outline.effectColor = FrameTint;
                outline.effectDistance = new Vector2(1.25f * s, -1.25f * s);
            }

            // --- Title strip layout (top → bottom): accent | caption plate | separator | gap | body ---
            // [TITAN-ORBIT] Previous caption used a tall Shift accent-line 9-slice as a background,
            // which visually crashed into the first body lines. Keep each band as a solid rect.
            float edgePad = 10f * s;
            float accentH = 3f * s;
            float captionH = 20f * s;
            float separatorH = 1f * s;
            float gapAfterCaption = 8f * s;
            float bodyPadX = 12f * s;
            float bodyPadBottom = 10f * s;
            float bodyTop = edgePad * 0.35f + accentH + captionH + separatorH + gapAfterCaption;

            // Accent stripe — only bright colour on the card (hosts recolor per category).
            Image accent = CreateChildImage(root.transform, "Accent", stretch: false);
            RectTransform accentRt = accent.rectTransform;
            accentRt.anchorMin = new Vector2(0f, 1f);
            accentRt.anchorMax = new Vector2(1f, 1f);
            accentRt.pivot = new Vector2(0.5f, 1f);
            accentRt.anchoredPosition = new Vector2(0f, -edgePad * 0.35f);
            accentRt.sizeDelta = new Vector2(-(edgePad * 1.2f), accentH);
            accent.color = DefaultAccent;
            accent.raycastTarget = false;

            // Caption plate (dark, under the accent).
            GameObject captionGo = new GameObject("CaptionBar");
            captionGo.transform.SetParent(root.transform, false);
            RectTransform captionRt = captionGo.AddComponent<RectTransform>();
            captionRt.anchorMin = new Vector2(0f, 1f);
            captionRt.anchorMax = new Vector2(1f, 1f);
            captionRt.pivot = new Vector2(0.5f, 1f);
            captionRt.anchoredPosition = new Vector2(0f, -(edgePad * 0.35f + accentH));
            captionRt.sizeDelta = new Vector2(-(edgePad * 1.2f), captionH);

            Image captionBg = captionGo.AddComponent<Image>();
            captionBg.color = CaptionPlateColor;
            captionBg.raycastTarget = false;

            GameObject captionTextGo = new GameObject("Caption");
            captionTextGo.transform.SetParent(captionGo.transform, false);
            RectTransform captionTextRt = captionTextGo.AddComponent<RectTransform>();
            captionTextRt.anchorMin = Vector2.zero;
            captionTextRt.anchorMax = Vector2.one;
            captionTextRt.offsetMin = new Vector2(10f * s, 2f * s);
            captionTextRt.offsetMax = new Vector2(-10f * s, -2f * s);

            TextMeshProUGUI captionLabel = captionTextGo.AddComponent<TextMeshProUGUI>();
            captionLabel.text = string.IsNullOrEmpty(caption) ? "TELEMETRY" : caption;
            captionLabel.fontSize = 10.5f * s;
            captionLabel.fontStyle = FontStyles.Bold;
            captionLabel.characterSpacing = 2.5f;
            captionLabel.alignment = TextAlignmentOptions.MidlineLeft;
            captionLabel.color = CaptionTextColor;
            captionLabel.raycastTarget = false;
            captionLabel.enableWordWrapping = false;
            captionLabel.overflowMode = TextOverflowModes.Ellipsis;
            captionLabel.margin = Vector4.zero;
            ApplyHudFont(captionLabel);

            // Hairline separator under the caption — clear break before body text.
            Image sep = CreateChildImage(root.transform, "CaptionSeparator", stretch: false);
            RectTransform sepRt = sep.rectTransform;
            sepRt.anchorMin = new Vector2(0f, 1f);
            sepRt.anchorMax = new Vector2(1f, 1f);
            sepRt.pivot = new Vector2(0.5f, 1f);
            sepRt.anchoredPosition = new Vector2(0f, -(edgePad * 0.35f + accentH + captionH));
            sepRt.sizeDelta = new Vector2(-(edgePad * 1.6f), separatorH);
            sep.color = SeparatorColor;
            sep.raycastTarget = false;

            // --- Corner brackets (outside the text inset) ---
            float bracket = 9f * s;
            float bracketThick = 1.5f * s;
            float bracketInset = 5f * s;
            CreateCornerBracket(root.transform, "BracketTL", new Vector2(0f, 1f), new Vector2(0f, 1f),
                new Vector2(bracketInset, -bracketInset), bracket, bracketThick, true, true);
            CreateCornerBracket(root.transform, "BracketTR", new Vector2(1f, 1f), new Vector2(1f, 1f),
                new Vector2(-bracketInset, -bracketInset), bracket, bracketThick, false, true);
            CreateCornerBracket(root.transform, "BracketBL", new Vector2(0f, 0f), new Vector2(0f, 0f),
                new Vector2(bracketInset, bracketInset), bracket, bracketThick, true, false);
            CreateCornerBracket(root.transform, "BracketBR", new Vector2(1f, 0f), new Vector2(1f, 0f),
                new Vector2(-bracketInset, bracketInset), bracket, bracketThick, false, false);

            // --- Body text (clearly below caption + separator + gap) ---
            GameObject bodyGo = new GameObject("Body");
            bodyGo.transform.SetParent(root.transform, false);
            RectTransform bodyRt = bodyGo.AddComponent<RectTransform>();
            bodyRt.anchorMin = Vector2.zero;
            bodyRt.anchorMax = Vector2.one;
            bodyRt.offsetMin = new Vector2(bodyPadX, bodyPadBottom);
            bodyRt.offsetMax = new Vector2(-bodyPadX, -bodyTop);

            TextMeshProUGUI body = bodyGo.AddComponent<TextMeshProUGUI>();
            body.fontSize = 11f * s;
            body.richText = true;
            body.enableWordWrapping = true;
            body.overflowMode = TextOverflowModes.Overflow;
            body.alignment = TextAlignmentOptions.TopLeft;
            body.color = BodyTextColor;
            body.raycastTarget = false;
            body.lineSpacing = 4f;
            body.paragraphSpacing = 2f;
            ApplyHudFont(body);

            // Body last sibling so it always draws above chrome.
            bodyGo.transform.SetAsLastSibling();

            root.SetActive(false);

            return new Handles
            {
                Root = root,
                RootRect = rootRt,
                BodyLabel = body,
                CaptionLabel = captionLabel,
                AccentStripe = accent,
                FrameImage = frame,
                ExtraHeightPadding = bodyTop + bodyPadBottom + 6f * s
            };
        }

        /// <summary>
        /// Lets a card be shorter than its text. Moves the body under a clipping viewport and
        /// adds a thin rail plus a caption hint. Call once, right after <see cref="Build"/>.
        /// Nothing here takes raycasts, so the host feeds the scroll offset itself.
        /// </summary>
        /// <param name="handles">Panel built by <see cref="Build"/>. Scroll handles are filled in.</param>
        /// <param name="uiScale">Same scale the panel was built with.</param>
        /// <param name="hint">Short uppercase caption text, e.g. WHEEL TO SCROLL.</param>
        public static void EnableBodyScroll(ref Handles handles, float uiScale, string hint)
        {
            if (handles.BodyLabel == null || handles.BodyViewport != null)
                return;

            float s = Mathf.Max(0.5f, uiScale);

            // --- Viewport takes over the body's inset ---
            RectTransform bodyRt = handles.BodyLabel.rectTransform;
            var viewportGo = new GameObject("BodyViewport");
            viewportGo.transform.SetParent(handles.RootRect, false);
            RectTransform viewport = viewportGo.AddComponent<RectTransform>();
            viewport.anchorMin = bodyRt.anchorMin;
            viewport.anchorMax = bodyRt.anchorMax;
            viewport.offsetMin = bodyRt.offsetMin;
            viewport.offsetMax = bodyRt.offsetMax;
            // [UNITY] Negative padding grows the clip area, so SDF glyph edges are not shaved off.
            viewportGo.AddComponent<RectMask2D>().padding = new Vector4(-3f * s, -2f * s, -3f * s, -2f * s);

            // Body hangs from the viewport's top edge. SetBodyScroll moves it up.
            bodyRt.SetParent(viewport, false);
            bodyRt.anchorMin = new Vector2(0f, 1f);
            bodyRt.anchorMax = new Vector2(1f, 1f);
            bodyRt.pivot = new Vector2(0.5f, 1f);
            bodyRt.anchoredPosition = Vector2.zero;
            bodyRt.sizeDelta = Vector2.zero;

            // --- Rail in the right-hand padding, so the text width never changes ---
            Image track = CreateChildImage(handles.RootRect, "ScrollTrack", stretch: false);
            RectTransform trackRt = track.rectTransform;
            trackRt.anchorMin = new Vector2(1f, 0f);
            trackRt.anchorMax = new Vector2(1f, 1f);
            trackRt.pivot = new Vector2(1f, 0.5f);
            trackRt.offsetMin = new Vector2(-7f * s, viewport.offsetMin.y);
            trackRt.offsetMax = new Vector2(-4f * s, viewport.offsetMax.y);
            track.color = SeparatorColor;
            track.raycastTarget = false;

            Image thumb = CreateChildImage(track.transform, "ScrollThumb", stretch: true);
            thumb.color = CaptionTextColor;
            thumb.raycastTarget = false;

            // --- Hint shares the caption bar ---
            TextMeshProUGUI caption = handles.CaptionLabel;
            var hintGo = new GameObject("ScrollHint");
            hintGo.transform.SetParent(caption.transform.parent, false);
            RectTransform hintRt = hintGo.AddComponent<RectTransform>();
            hintRt.anchorMin = caption.rectTransform.anchorMin;
            hintRt.anchorMax = caption.rectTransform.anchorMax;
            hintRt.offsetMin = caption.rectTransform.offsetMin;
            hintRt.offsetMax = caption.rectTransform.offsetMax;
            TextMeshProUGUI hintLabel = hintGo.AddComponent<TextMeshProUGUI>();
            hintLabel.text = hint;
            hintLabel.fontSize = 9f * s;
            hintLabel.characterSpacing = 1.5f;
            hintLabel.alignment = TextAlignmentOptions.MidlineRight;
            hintLabel.color = CaptionTextColor;
            hintLabel.raycastTarget = false;
            hintLabel.enableWordWrapping = false;
            ApplyHudFont(hintLabel);

            track.gameObject.SetActive(false);
            hintGo.SetActive(false);

            handles.BodyViewport = viewport;
            handles.ScrollTrack = track.gameObject;
            handles.ScrollThumb = thumb.rectTransform;
            handles.ScrollHint = hintLabel;
        }

        /// <summary>
        /// Positions the body for one scroll offset and updates the rail.
        /// Size the card first: the visible height is read from the viewport.
        /// </summary>
        /// <param name="handles">Panel after <see cref="EnableBodyScroll"/>.</param>
        /// <param name="contentHeight">Full text height in canvas units.</param>
        /// <param name="offset">Wanted distance from the top, in canvas units.</param>
        /// <returns>The offset after clamping. 0 when the whole body fits.</returns>
        public static float SetBodyScroll(in Handles handles, float contentHeight, float offset)
        {
            if (handles.BodyViewport == null)
                return 0f;

            float visible = handles.BodyViewport.rect.height;
            float range = contentHeight - visible;
            bool overflows = range > 0.5f;
            float clamped = overflows ? Mathf.Clamp(offset, 0f, range) : 0f;

            RectTransform bodyRt = handles.BodyLabel.rectTransform;
            bodyRt.sizeDelta = new Vector2(0f, contentHeight);
            bodyRt.anchoredPosition = new Vector2(0f, clamped);

            if (handles.ScrollTrack.activeSelf != overflows)
                handles.ScrollTrack.SetActive(overflows);
            if (handles.ScrollHint.gameObject.activeSelf != overflows)
                handles.ScrollHint.gameObject.SetActive(overflows);
            if (overflows)
            {
                handles.ScrollThumb.anchorMin = new Vector2(0f, 1f - (clamped + visible) / contentHeight);
                handles.ScrollThumb.anchorMax = new Vector2(1f, 1f - clamped / contentHeight);
            }

            return clamped;
        }

        /// <summary>
        /// Recolors the accent stripe only. Frame stays muted dark — does not flood the card
        /// with category orange/green/etc. (that was the "bright background" look).
        /// </summary>
        /// <param name="handles">Panel built by <see cref="Build"/>.</param>
        /// <param name="accent">Category / section colour (alpha rewritten for the stripe).</param>
        public static void ApplyAccent(in Handles handles, Color accent)
        {
            if (handles.AccentStripe == null)
                return;

            Color c = accent;
            c.a = 0.95f;
            handles.AccentStripe.color = c;
        }

        /// <summary>Speedometer section → HUD accent (matches ODEMC family tones where possible).</summary>
        public static Color AccentForSpeedometerSection(SpeedometerStatSection section)
        {
            return section switch
            {
                SpeedometerStatSection.Speed => ShipAbilityCategoryColors.ShipForHud,
                SpeedometerStatSection.Accel => new Color(0.35f, 0.9f, 0.85f, 0.95f),
                SpeedometerStatSection.Mass => ShipAbilityCategoryColors.CargoForHud,
                SpeedometerStatSection.Ram => new Color(0.95f, 0.55f, 0.25f, 0.95f),
                SpeedometerStatSection.Bullets => ShipAbilityCategoryColors.WeaponForHud,
                _ => DefaultAccent
            };
        }

        /// <summary>Ability chip index 0–9 → power-breakdown stat colour.</summary>
        public static Color AccentForAbilityIndex(int abilityIndex)
        {
            return ShipAbilityCategoryColors.GetPowerBreakdownStatColorForHud(abilityIndex, 0.95f);
        }

        // --------------------------------------------------------------------------
        // Inner section banners (rich text "panels" inside the single TMP body)
        // -------------------------------------------------------------------------

        /// <summary>
        /// Starts a labelled inner block: a part-height gap, then one coloured title line.
        /// [TITAN-ORBIT] No TMP &lt;mark&gt; plates — those rendered as opaque grey rectangles over the tip.
        /// </summary>
        /// <param name="sb">Tip string builder.</param>
        /// <param name="title">Short uppercase section name (e.g. PARTS).</param>
        /// <param name="accentHex">6-digit hex without # (e.g. 5B9BD5).</param>
        /// <param name="note">
        /// Optional rich text on the title's own line. A formula or a one-value section
        /// goes here so it does not cost another line.
        /// </param>
        public static void AppendSectionBanner(
            StringBuilder sb, string title, string accentHex = "5B9BD5", string note = null)
        {
            if (sb == null)
                return;

            if (sb.Length > 0)
            {
                // Some callers leave their last line open.
                if (!EndsOnLineBreak(sb))
                    sb.AppendLine();
                // A full blank line per section is what pushed long cards off the screen.
                sb.Append("<line-height=45%>").AppendLine().Append(LineHeightClose);
            }

            // Text-only header — accent colour carries the section identity.
            sb.Append("<color=#").Append(accentHex).Append(">> ")
                .Append(title)
                .Append("</color>");
            if (!string.IsNullOrEmpty(note))
                sb.Append("  ").Append(note);
            sb.AppendLine();
        }

        /// <summary>True when the text so far ends a line. <see cref="AppendGridRule"/> puts a tag after its break.</summary>
        static bool EndsOnLineBreak(StringBuilder sb)
        {
            int end = sb.Length;
            if (end >= LineHeightClose.Length
                && sb.ToString(end - LineHeightClose.Length, LineHeightClose.Length) == LineHeightClose)
                end -= LineHeightClose.Length;
            return end > 0 && sb[end - 1] == '\n';
        }

        /// <summary>Thin rail between sub-blocks inside a section (PRIMARY vs EXTRAS, etc.).</summary>
        public static void AppendSubDivider(StringBuilder sb)
        {
            if (sb == null)
                return;
            // ASCII dots — Rajdhani's static atlas has no middot, and WebGL cannot bake one at runtime.
            sb.Append("<color=#").Append(SectionRailHex).Append(">. . . . . . . . . . . .</color>")
                .AppendLine();
        }

        /// <summary>
        /// Full-width telemetry rule for calculation grids (parts / mass).
        /// <paramref name="monospaceColumns"/> is the table width in characters.
        /// The hyphens use the same 0.5em monospace as the grid cells, so the
        /// line reaches the last column instead of stopping short in proportional type.
        /// The line breaks before and after it are half height, so the rule sits between
        /// two rows without adding a line to the card.
        /// </summary>
        public static void AppendGridRule(StringBuilder sb, int monospaceColumns)
        {
            if (sb == null || monospaceColumns <= 0)
                return;
            // ASCII hyphens — box-drawing rules fall back to Liberation Sans (or boxes) on WebGL.
            // [TITAN-ORBIT] Cells are <mspace=0.5em>. A proportional hyphen run is
            // shorter than that many columns, so the rule used to die before ADD.
            // [UNITY] TMP reads <line-height> at the line break, so the break that ended the
            // previous row has to move inside the tag.
            int end = sb.Length;
            if (end > 0 && sb[end - 1] == '\n')
                end--;
            if (end > 0 && sb[end - 1] == '\r')
                end--;
            sb.Length = end;
            sb.Append("<line-height=50%>");
            if (end > 0)
                sb.AppendLine();
            sb.Append("<color=#").Append(SectionRailHex).Append("><mspace=0.5em>")
                .Append(new string('-', monospaceColumns))
                .Append("</mspace></color>")
                .AppendLine()
                .Append(LineHeightClose);
        }

        /// <summary>Closing rail after a major block (optional — next banner already spaces).</summary>
        public static void AppendSectionClose(StringBuilder sb)
        {
            if (sb == null)
                return;
            sb.Append("<color=#").Append(SectionRailHex).Append(">------------------------</color>")
                .AppendLine();
        }

        // --------------------------------------------------------------------------
        // Internals
        // -------------------------------------------------------------------------

        /// <summary>Loads Resources/SpinCardShiftVisuals once (same asset orbit station uses).</summary>
        static SpinCardShiftVisuals ResolveVisuals()
        {
            if (_triedVisuals)
                return _cachedVisuals;
            _triedVisuals = true;
            // [UNITY] Resources.Load — asset lives at Assets/Resources/SpinCardShiftVisuals.asset.
            _cachedVisuals = Resources.Load<SpinCardShiftVisuals>("SpinCardShiftVisuals");
            return _cachedVisuals;
        }

        /// <summary>Prefers Shift Rajdhani; falls back to TMP default.</summary>
        static void ApplyHudFont(TextMeshProUGUI tmp)
        {
            if (tmp == null)
                return;

            TMP_FontAsset font = ResolveRajdhani();
            if (font != null)
                tmp.font = font;
            else if (TMP_Settings.defaultFontAsset != null)
                tmp.font = TMP_Settings.defaultFontAsset;
        }

        /// <summary>
        /// Prefers the Shift face referenced by Resources/SpinCardShiftVisuals so WebGL
        /// player builds get Rajdhani. AssetDatabase loads exist only in the Editor.
        /// Returns null if none found (LiberationSans still fine).
        /// </summary>
        internal static TMP_FontAsset ResolveRajdhani()
        {
            if (_triedFont)
                return _cachedRajdhani;
            _triedFont = true;

            // [UNITY] A Resources asset reference is what actually packs the SDF into WebGL.
            // Resources.Load("Rajdhani-SemiBold SDF") misses because that file is not under Resources.
            SpinCardShiftVisuals visuals = ResolveVisuals();
            if (visuals != null && visuals.rajdhaniSemiBold != null)
            {
                _cachedRajdhani = visuals.rajdhaniSemiBold;
                return _cachedRajdhani;
            }

            _cachedRajdhani = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            if (_cachedRajdhani != null)
                return _cachedRajdhani;

#if UNITY_EDITOR
            // [EDITOR] Direct path load so Editor Play Mode gets the sci-fi face without a Resources copy.
            _cachedRajdhani = UnityEditor.AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(
                "Assets/Shift - Complete Sci-Fi UI/Fonts/Rajdhani-SemiBold SDF.asset");
            if (_cachedRajdhani == null)
            {
                _cachedRajdhani = UnityEditor.AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(
                    "Assets/Shift - Complete Sci-Fi UI/Fonts/Rajdhani-Bold SDF.asset");
            }
#endif
            return _cachedRajdhani;
        }

        /// <summary>Creates a full-stretch (or empty) child Image under parent.</summary>
        internal static Image CreateChildImage(Transform parent, string name, bool stretch)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            RectTransform rt = go.AddComponent<RectTransform>();
            if (stretch)
            {
                rt.anchorMin = Vector2.zero;
                rt.anchorMax = Vector2.one;
                rt.offsetMin = Vector2.zero;
                rt.offsetMax = Vector2.zero;
            }

            return go.AddComponent<Image>();
        }

        /// <summary>One targeting-HUD bracket in each corner of <paramref name="parent"/>.</summary>
        internal static void CreateCornerBrackets(Transform parent, float inset, float armLength, float thickness)
        {
            for (int i = 0; i < 4; i++)
            {
                bool left = i % 2 == 0;
                bool top = i < 2;
                var corner = new Vector2(left ? 0f : 1f, top ? 1f : 0f);
                CreateCornerBracket(
                    parent, "Bracket", corner, corner,
                    new Vector2(left ? inset : -inset, top ? -inset : inset),
                    armLength, thickness, openRight: left, openDown: top);
            }
        }

        /// <summary>
        /// Two thin bars forming an L at a corner — classic targeting-HUD motif.
        /// </summary>
        static void CreateCornerBracket(
            Transform parent,
            string name,
            Vector2 anchorMin,
            Vector2 anchorMax,
            Vector2 anchoredPos,
            float armLength,
            float thickness,
            bool openRight,
            bool openDown)
        {
            GameObject holder = new GameObject(name);
            holder.transform.SetParent(parent, false);
            RectTransform holderRt = holder.AddComponent<RectTransform>();
            holderRt.anchorMin = anchorMin;
            holderRt.anchorMax = anchorMax;
            holderRt.pivot = anchorMin;
            holderRt.anchoredPosition = anchoredPos;
            holderRt.sizeDelta = new Vector2(armLength, armLength);

            Image h = CreateChildImage(holder.transform, "H", stretch: false);
            RectTransform hRt = h.rectTransform;
            hRt.pivot = new Vector2(openRight ? 0f : 1f, openDown ? 1f : 0f);
            hRt.anchorMin = hRt.pivot;
            hRt.anchorMax = hRt.pivot;
            hRt.anchoredPosition = Vector2.zero;
            hRt.sizeDelta = new Vector2(armLength, thickness);
            h.color = BracketColor;
            h.raycastTarget = false;

            Image v = CreateChildImage(holder.transform, "V", stretch: false);
            RectTransform vRt = v.rectTransform;
            vRt.pivot = new Vector2(openRight ? 0f : 1f, openDown ? 1f : 0f);
            vRt.anchorMin = vRt.pivot;
            vRt.anchorMax = vRt.pivot;
            vRt.anchoredPosition = Vector2.zero;
            vRt.sizeDelta = new Vector2(thickness, armLength);
            v.color = BracketColor;
            v.raycastTarget = false;
        }
    }
}
