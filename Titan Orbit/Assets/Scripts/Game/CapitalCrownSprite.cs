using UnityEngine;

namespace TitanOrbit.Game
{
    /// <summary>
    /// The small crown that marks a team's original home planet, on the planet label and the minimap.
    /// <para>
    /// [TITAN-ORBIT] The project has no crown picture, so this draws one into a small texture the first
    /// time something asks. Everyone shares that one sprite. The dark edge is part of the picture, so it
    /// reads on any team colour. Ask <c>TeamElimination.IsStandingCapital</c> when to show it.
    /// </para>
    /// </summary>
    public static class CapitalCrownSprite
    {
        // --- Picture size ---

        const int Width = 96;
        const int Height = 72;

        /// <summary>Samples per pixel along each axis. Averaging them gives smooth edges.</summary>
        const int Samples = 4;

        /// <summary>Dark edge around the gold, in pixels.</summary>
        const float EdgePixels = 4.5f;

        /// <summary>Height over width, for callers that size it by width.</summary>
        public const float Aspect = Height / (float)Width;

        /// <summary>Warm gold. No team uses it, so it always means "capital".</summary>
        static readonly Color Gold = new Color(1f, 0.82f, 0.32f, 1f);

        /// <summary>Near-black space blue, the same family as the label outlines.</summary>
        static readonly Color Edge = new Color(0.03f, 0.04f, 0.08f, 1f);

        static Sprite s_Sprite;

        /// <summary>The shared crown. Built on first use, then cached.</summary>
        public static Sprite Get()
        {
            if (s_Sprite == null)
                s_Sprite = Build();
            return s_Sprite;
        }

        /// <summary>Paints the crown once, with smooth edges.</summary>
        static Sprite Build()
        {
            var texture = new Texture2D(Width, Height, TextureFormat.RGBA32, false)
            {
                name = "CapitalCrown",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
            };

            var pixels = new Color32[Width * Height];
            for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                // --- Average a small grid of samples inside this pixel ---
                float gold = 0f;
                float any = 0f;
                for (int sy = 0; sy < Samples; sy++)
                for (int sx = 0; sx < Samples; sx++)
                {
                    float px = x + (sx + 0.5f) / Samples;
                    float py = y + (sy + 0.5f) / Samples;
                    float distance = DistanceToCrown(px, py);
                    if (distance <= 0f)
                        gold += 1f;
                    if (distance <= EdgePixels)
                        any += 1f;
                }

                const float total = Samples * Samples;
                Color c = any > 0f ? Color.Lerp(Edge, Gold, gold / any) : Edge;
                c.a = any / total;
                pixels[y * Width + x] = c;
            }

            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            Sprite sprite = Sprite.Create(
                texture, new Rect(0f, 0f, Width, Height), new Vector2(0.5f, 0.5f), Width);
            sprite.name = "CapitalCrown";
            return sprite;
        }

        /// <summary>
        /// Distance in pixels from a point to the gold shape, 0 or less when inside. The shape is a flat
        /// band, three points rising from it, and a ball on each point.
        /// </summary>
        static float DistanceToCrown(float x, float y)
        {
            float band = BoxDistance(x, y, 16f, 9f, 80f, 19f);
            float left = TriangleDistance(x, y, new Vector2(16f, 22f), new Vector2(40f, 22f), new Vector2(13f, 50f));
            float middle = TriangleDistance(x, y, new Vector2(28f, 22f), new Vector2(68f, 22f), new Vector2(48f, 58f));
            float right = TriangleDistance(x, y, new Vector2(56f, 22f), new Vector2(80f, 22f), new Vector2(83f, 50f));
            float balls = Mathf.Min(
                BallDistance(x, y, 13f, 52f, 5.5f),
                Mathf.Min(BallDistance(x, y, 48f, 60f, 6.5f), BallDistance(x, y, 83f, 52f, 5.5f)));
            return Mathf.Min(band, Mathf.Min(balls, Mathf.Min(left, Mathf.Min(middle, right))));
        }

        /// <summary>Distance to an upright rectangle. 0 inside.</summary>
        static float BoxDistance(float x, float y, float minX, float minY, float maxX, float maxY)
        {
            float dx = Mathf.Max(minX - x, 0f, x - maxX);
            float dy = Mathf.Max(minY - y, 0f, y - maxY);
            return Mathf.Sqrt(dx * dx + dy * dy);
        }

        /// <summary>Distance to a filled circle. Negative inside.</summary>
        static float BallDistance(float x, float y, float cx, float cy, float radius)
        {
            float dx = x - cx;
            float dy = y - cy;
            return Mathf.Sqrt(dx * dx + dy * dy) - radius;
        }

        /// <summary>Distance to a filled triangle. 0 inside.</summary>
        static float TriangleDistance(float x, float y, Vector2 a, Vector2 b, Vector2 c)
        {
            var p = new Vector2(x, y);
            float ab = Cross(b - a, p - a);
            float bc = Cross(c - b, p - b);
            float ca = Cross(a - c, p - c);

            // Inside when the point is on the same side of all three edges.
            bool inside = (ab >= 0f && bc >= 0f && ca >= 0f) || (ab <= 0f && bc <= 0f && ca <= 0f);
            if (inside)
                return 0f;
            return Mathf.Min(SegmentDistance(p, a, b), Mathf.Min(SegmentDistance(p, b, c), SegmentDistance(p, c, a)));
        }

        /// <summary>2D cross product. Its sign says which side of an edge a point is on.</summary>
        static float Cross(Vector2 u, Vector2 v) => u.x * v.y - u.y * v.x;

        /// <summary>Distance from a point to a line segment.</summary>
        static float SegmentDistance(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 along = b - a;
            float t = Mathf.Clamp01(Vector2.Dot(p - a, along) / along.sqrMagnitude);
            return Vector2.Distance(p, a + along * t);
        }
    }
}
