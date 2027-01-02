using TMPro;
using TitanOrbit.Core;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// The "ORBIT MENU" title bar that sits above the dock panels, lit in the player's team color.
    /// Same look as the rest of the HUD: void glass, targeting-corner brackets and the
    /// Rajdhani face, over a strip of the nebula the team cards use, with a small
    /// planet-and-moon emblem on each side of the name.
    /// <para>
    /// Everything is mirrored around the center. The caller owns the bar's position and
    /// size, and the close button draws on top of its right end.
    /// </para>
    /// </summary>
    sealed class OrbitMenuTitleBar : MonoBehaviour
    {
        const string NebulaResourcesPath = "UI/Backgrounds/SpaceBackground";

        // --- Palette: same values as the Escape menu and the STAT TELEMETRY card ---
        static readonly Color PlateColor = new Color(0.012f, 0.016f, 0.028f, 1f);
        static readonly Color TitleColor = new Color(0.88f, 0.92f, 0.98f, 1f);
        /// <summary>HUD blue, for a player who has no team yet.</summary>
        static readonly Color NoTeamColor = new Color(0.25f, 0.60f, 1f, 1f);
        const float GlowAlpha = 0.30f;
        const float AccentAlpha = 0.95f;
        const float BracketAlpha = 0.55f;
        /// <summary>How far the thin lines and emblems move from the team color toward white.</summary>
        const float AccentLift = 0.30f;

        /// <summary>
        /// Strip of the nebula with clouds at both ends and in the middle. About as wide
        /// for its height as the bar, so the clouds are not stretched.
        /// </summary>
        static readonly Rect NebulaStrip = new Rect(0f, 0.470f, 1f, 0.034f);
        /// <summary>Brightens the grey strip, so the clouds still show through a darker team color.</summary>
        const float NebulaGain = 1.35f;

        /// <summary>Space from the bar's edges to its corner brackets. The × uses the same inset.</summary>
        public const float BracketInset = 5f;

        const float TitleSize = 38f;
        /// <summary>TMP letter spacing, in hundredths of the font size.</summary>
        const float TitleTracking = 16f;
        const float EmblemSize = 34f;
        const float WingLength = 240f;
        const int StarsPerSide = 16;

        static Texture2D s_Fade;
        static Texture2D s_Emblem;
        static Texture2D s_Nebula;

        RawImage _nebula;
        RawImage _glow;
        RawImage[] _accents;
        Image[] _brackets;

        /// <summary>Lighter team color used on the emblems and lines. The × plate matches it.</summary>
        public Color AccentColor { get; private set; }

        /// <summary>Paints the nebula, glow, lines, emblems and brackets in the team's color.</summary>
        /// <param name="team">The player's team. None uses the plain HUD blue.</param>
        public void SetTeam(TeamId team)
        {
            Color color = team == TeamId.None ? NoTeamColor : team.ToColor();
            AccentColor = Color.Lerp(color, Color.white, AccentLift);

            if (_nebula != null)
                _nebula.color = color;
            _glow.color = WithAlpha(color, GlowAlpha);
            foreach (RawImage accent in _accents)
                accent.color = WithAlpha(AccentColor, AccentAlpha);
            foreach (Image bracket in _brackets)
                bracket.color = WithAlpha(AccentColor, BracketAlpha);
        }

        static Color WithAlpha(Color color, float alpha) => new Color(color.r, color.g, color.b, alpha);

        /// <summary>Creates the bar under <paramref name="parent"/>, stretched to fill it.</summary>
        /// <param name="parent">Dock backdrop.</param>
        /// <param name="title">Screen name. Shown in capitals like the other HUD captions.</param>
        /// <param name="font">Rajdhani Bold, or null to keep the TMP default.</param>
        /// <returns>The bar. Its anchors are the caller's to set.</returns>
        public static OrbitMenuTitleBar Build(Transform parent, string title, TMP_FontAsset font)
        {
            Image plate = ShipStatTooltipChrome.CreateChildImage(parent, "MoonDockTitleBar", stretch: true);
            plate.color = PlateColor;
            plate.raycastTarget = false;
            RectTransform bar = plate.rectTransform;
            var titleBar = plate.gameObject.AddComponent<OrbitMenuTitleBar>();

            // --- Deep space ---
            Texture2D nebula = NebulaTexture();
            if (nebula != null)
            {
                titleBar._nebula = CreateRaw(bar, "Nebula", nebula);
                Stretch(titleBar._nebula.rectTransform);
            }
            CreateStars(bar);

            // --- Light behind the name ---
            RawImage glow = CreateRaw(bar, "Glow", FadeTexture());
            titleBar._glow = glow;
            glow.rectTransform.anchorMin = new Vector2(0.5f, 0f);
            glow.rectTransform.anchorMax = new Vector2(0.5f, 1f);
            glow.rectTransform.sizeDelta = new Vector2(900f, 0f);

            var brackets = new GameObject("Brackets", typeof(RectTransform)).GetComponent<RectTransform>();
            brackets.SetParent(bar, false);
            Stretch(brackets);
            ShipStatTooltipChrome.CreateCornerBrackets(brackets, inset: BracketInset, armLength: 12f, thickness: 1.6f);
            // The menu is built while hidden, so inactive children count too.
            titleBar._brackets = brackets.GetComponentsInChildren<Image>(includeInactive: true);

            // --- wing, emblem, name, emblem, wing ---
            var row = new GameObject("TitleRow", typeof(RectTransform)).GetComponent<RectTransform>();
            row.SetParent(bar, false);
            Stretch(row);
            var hlg = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.childAlignment = TextAnchor.MiddleCenter;
            hlg.spacing = 16f;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;

            RawImage wingLeft = CreateRaw(row, "WingLeft", FadeTexture());
            wingLeft.uvRect = new Rect(0f, 0f, 0.5f, 1f);
            AddSized(wingLeft, WingLength, 2f);
            RawImage emblemLeft = CreateRaw(row, "EmblemLeft", EmblemTexture());
            emblemLeft.uvRect = new Rect(1f, 0f, -1f, 1f);
            AddSized(emblemLeft, EmblemSize, EmblemSize);

            var textGo = new GameObject("Title", typeof(RectTransform));
            textGo.transform.SetParent(row, false);
            var label = textGo.AddComponent<TextMeshProUGUI>();
            if (font != null)
                label.font = font;
            label.text = title.ToUpperInvariant();
            label.fontSize = TitleSize;
            label.characterSpacing = TitleTracking;
            // TMP also adds the spacing after the last letter. Match it on the left so the
            // name stays centered between the two emblems.
            label.margin = new Vector4(TitleSize * TitleTracking * 0.01f, 0f, 0f, 0f);
            label.alignment = TextAlignmentOptions.Center;
            label.color = TitleColor;
            label.enableWordWrapping = false;
            label.raycastTarget = false;

            RawImage emblemRight = CreateRaw(row, "EmblemRight", EmblemTexture());
            AddSized(emblemRight, EmblemSize, EmblemSize);
            RawImage wingRight = CreateRaw(row, "WingRight", FadeTexture());
            wingRight.uvRect = new Rect(0.5f, 0f, 0.5f, 1f);
            AddSized(wingRight, WingLength, 2f);

            titleBar._accents = new[] { wingLeft, emblemLeft, emblemRight, wingRight };
            titleBar.SetTeam(TeamId.None);
            return titleBar;
        }

        /// <summary>
        /// Small fixed stars toward both ends, clear of the name. The nebula's own stars are
        /// too faint to see at this size. The layout is the same every time.
        /// </summary>
        static void CreateStars(Transform bar)
        {
            for (int i = 0; i < StarsPerSide * 2; i++)
            {
                bool left = i < StarsPerSide;
                // Golden-ratio steps spread the stars without clumps or visible rows.
                float along = Mathf.Repeat((i + 1) * 0.618034f, 1f);
                float up = Mathf.Repeat((i + 1) * 0.754878f, 1f);
                float light = Mathf.Repeat((i + 1) * 0.569840f, 1f);

                float x = 0.015f + along * 0.30f;
                Image star = ShipStatTooltipChrome.CreateChildImage(bar, "Star", stretch: false);
                star.raycastTarget = false;
                star.color = new Color(0.78f, 0.88f, 1f, Mathf.Lerp(0.25f, 0.85f, light));
                star.rectTransform.anchorMin = star.rectTransform.anchorMax =
                    new Vector2(left ? x : 1f - x, Mathf.Lerp(0.14f, 0.86f, up));
                star.rectTransform.sizeDelta = Vector2.one * (light > 0.75f ? 2.6f : 1.6f);
            }
        }

        static RawImage CreateRaw(Transform parent, string name, Texture texture)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var raw = go.AddComponent<RawImage>();
            raw.texture = texture;
            raw.raycastTarget = false;
            return raw;
        }

        static void Stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
        }

        static void AddSized(RawImage raw, float width, float height)
        {
            var size = raw.gameObject.AddComponent<LayoutElement>();
            size.minWidth = size.preferredWidth = width;
            size.minHeight = size.preferredHeight = height;
        }

        /// <summary>
        /// The bar's strip of the nebula, in grey. The art is almost pure blue, so tinting it
        /// directly turns red, green and orange nearly black. Grey takes any team color.
        /// </summary>
        /// <returns>The strip, or null if the art is missing.</returns>
        static Texture2D NebulaTexture()
        {
            if (s_Nebula != null)
                return s_Nebula;

            var art = Resources.Load<Texture2D>(NebulaResourcesPath);
            if (art == null)
                return null;

            const int width = 1024;
            int height = Mathf.RoundToInt(width * NebulaStrip.height);

            // [UNITY] The art is not CPU-readable, so draw the strip to a target and read that.
            RenderTexture target = RenderTexture.GetTemporary(
                width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            RenderTexture previous = RenderTexture.active;
            Graphics.Blit(art, target, NebulaStrip.size, NebulaStrip.position);
            RenderTexture.active = target;
            var copy = new Texture2D(width, height, TextureFormat.RGBA32, mipChain: false);
            copy.ReadPixels(new Rect(0f, 0f, width, height), 0, 0, recalculateMipMaps: false);
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(target);

            Color32[] pixels = copy.GetPixels32();
            Destroy(copy);
            for (int i = 0; i < pixels.Length; i++)
            {
                Color32 p = pixels[i];
                byte light = (byte)Mathf.Min(255f, Mathf.Max(p.r, Mathf.Max(p.g, p.b)) * NebulaGain);
                pixels[i] = new Color32(light, light, light, 255);
            }

            s_Nebula = CreateTexture("OrbitMenuNebula", width, height, pixels);
            return s_Nebula;
        }

        /// <summary>White strip, clear at both ends and solid in the middle.</summary>
        static Texture2D FadeTexture()
        {
            if (s_Fade != null)
                return s_Fade;

            const int width = 128;
            var pixels = new Color32[width];
            for (int x = 0; x < width; x++)
            {
                float t = 1f - Mathf.Abs((x + 0.5f) / width * 2f - 1f);
                pixels[x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(255f * t * t * (3f - 2f * t)));
            }

            s_Fade = CreateTexture("OrbitMenuFade", width, 1, pixels);
            return s_Fade;
        }

        /// <summary>White planet with a tilted orbit ring and a moon on the ring's right end.</summary>
        static Texture2D EmblemTexture()
        {
            if (s_Emblem != null)
                return s_Emblem;

            const int size = 96;
            const float ringA = 0.80f;
            const float ringB = 0.27f;
            const float ringHalf = 0.035f;
            const float gap = 0.075f;
            const float pixel = 2f / size;
            float cos = Mathf.Cos(24f * Mathf.Deg2Rad);
            float sin = Mathf.Sin(24f * Mathf.Deg2Rad);

            var pixels = new Color32[size * size];
            for (int py = 0; py < size; py++)
            {
                for (int px = 0; px < size; px++)
                {
                    float sx = (px + 0.5f) * pixel - 1f;
                    float sy = (py + 0.5f) * pixel - 1f;
                    // Into the ring's own axes, so the ellipse is level.
                    float x = sx * cos + sy * sin;
                    float y = -sx * sin + sy * cos;

                    float planetDist = Mathf.Sqrt(x * x + y * y) - 0.42f;
                    float moonDist = Mathf.Sqrt((x - ringA) * (x - ringA) + y * y) - 0.13f;
                    float r = Mathf.Sqrt(x * x / (ringA * ringA) + y * y / (ringB * ringB));
                    float slope = Mathf.Sqrt(
                        x * x / (ringA * ringA * ringA * ringA) + y * y / (ringB * ringB * ringB * ringB))
                        / Mathf.Max(r, 0.0001f);
                    float ringDist = Mathf.Abs(r - 1f) / Mathf.Max(slope, 0.0001f) - ringHalf;

                    // The far half of the ring passes behind the planet. The near half
                    // crosses in front, with a thin gap so the two shapes stay apart.
                    float planet = Cover(planetDist, pixel);
                    if (y < 0f)
                        planet = Mathf.Min(planet, 1f - Cover(ringDist - gap, pixel));
                    float ring = Cover(ringDist, pixel);
                    if (y >= 0f)
                        ring = Mathf.Min(ring, 1f - Cover(planetDist - gap, pixel));
                    ring = Mathf.Min(ring, 1f - Cover(moonDist - gap, pixel));

                    float alpha = Mathf.Max(planet, Mathf.Max(ring, Cover(moonDist, pixel)));
                    pixels[py * size + px] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(255f * alpha));
                }
            }

            s_Emblem = CreateTexture("OrbitMenuEmblem", size, size, pixels);
            return s_Emblem;
        }

        /// <summary>1 inside a shape, 0 outside, with a one-pixel soft edge.</summary>
        static float Cover(float distance, float pixel) => Mathf.Clamp01(0.5f - distance / pixel);

        static Texture2D CreateTexture(string name, int width, int height, Color32[] pixels)
        {
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, mipChain: false)
            {
                name = name,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave,
            };
            texture.SetPixels32(pixels);
            texture.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            return texture;
        }
    }
}
