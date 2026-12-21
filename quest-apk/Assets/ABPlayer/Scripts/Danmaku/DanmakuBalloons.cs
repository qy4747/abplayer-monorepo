using UnityEngine;

namespace ABPlayer
{
    public sealed partial class DanmakuMeshRenderer
    {
        bool speech;
        const int Segments = 64, BalloonVertices = 1 + Segments * 4;
        static readonly Vector2[] Contour = MakeContour();

        static Vector2[] MakeContour()
        {
            var result = new Vector2[Segments];
            float Round(float v) => Mathf.Sign(v) * Mathf.Pow(Mathf.Abs(v),.61f);
            for (int i=0; i<Segments; i++)
            {
                float a = i * (Mathf.PI * 2 / Segments);
                result[i] = new Vector2(Round(Mathf.Cos(a)), Round(Mathf.Sin(a)));
            }
            return result;
        }

        // Crisp 4-ring manga keyline: opaque matte ink fill, hard inner step to
        // solid white stroke, uniform outward normal thickness, and micro AA edge.
        void AppendBalloon(DanmakuReaction style, bool right, float edge, float x0, float x1,
            float y0, float y1, float alpha, float cos, float sin)
        {
            Vector3 MapSide(float px, float py)
            {
                float d = right ? px : -px;
                float sign = right ? 1f : -1f;
                const float back = 0.003f;
                return new Vector3(
                    sign * (edge + d * cos) + sign * sin * back,
                    py,
                    -d * sin + cos * back);
            }
            EmitComicBalloon(style, right ? 58 : 38, x0, x1, y0, y1, alpha, MapSide);
        }

        void AppendBelowComicBalloon(DanmakuReaction style, bool right, float x0, float x1,
            float y0, float y1, float alpha, Vector3 pivot, Quaternion rot)
        {
            Vector3 MapBelow(float px, float py) =>
                pivot + rot * (new Vector3(px, py, 0.003f) - pivot);
            // Tail points up-inward toward the video panel (left: ~56 deg, right: ~124 deg).
            EmitComicBalloon(style, right ? 22 : 10, x0, x1, y0, y1, alpha, MapBelow);
        }

        void EmitComicBalloon(DanmakuReaction style, int tailIndex, float x0, float x1,
            float y0, float y1, float alpha, System.Func<float, float, Vector3> mapPoint)
        {
            float x = (x0 + x1) * .5f, y = (y0 + y1) * .5f;
            float w = Mathf.Max(0.05f, (x1 - x0) * .5f), h = Mathf.Max(0.05f, (y1 - y0) * .5f);
            int start = bubbleVertices.Count;
            float clampedAlpha = Mathf.Clamp01(alpha);
            byte fillA = (byte)Mathf.Clamp(Mathf.RoundToInt(255f * clampedAlpha * 0.96f), 0, 255);
            byte lineA = (byte)Mathf.Clamp(Mathf.RoundToInt(255f * clampedAlpha), 0, 255);
            var fill = new Color32(10, 12, 16, fillA);
            var line = new Color32(242, 244, 248, lineA);
            var fade = new Color32(242, 244, 248, 0);

            void Point(float px, float py, Color32 color)
            {
                bubbleVertices.Add(mapPoint(px, py));
                bubbleUvs.Add(Vector2.zero);
                bubbleColors.Add(color);
            }
            void Triangle(int i, int j, int k)
            {
                bubbleIndices.Add(i);
                bubbleIndices.Add(j);
                bubbleIndices.Add(k);
            }

            Point(x, y, fill);
            for (int i = 0; i < Segments; i++)
            {
                Vector2 p = Contour[i];
                float r = style switch
                {
                    DanmakuReaction.Cheer or DanmakuReaction.Surprise => i % 4 == 0 ? .028f : 0f,
                    DanmakuReaction.Laugh => i % 8 == 0 ? -.010f : .008f,
                    DanmakuReaction.Tension => i % 2 == 0 ? .015f : 0f,
                    DanmakuReaction.Moved => .010f * (1f - p.x * p.x),
                    _ => 0f
                };
                int rawDist = Mathf.Abs(i - tailIndex);
                int tail = Mathf.Min(rawDist, Segments - rawDist);
                if (tail <= 2) r = tail == 0 ? .086f : tail == 1 ? .028f : 0f;

                float px = x + p.x * (w + r);
                float py = y + p.y * (h + r);
                Vector2 outDir = tail <= 1
                    ? p
                    : new Vector2(p.x / w, p.y / h);
                outDir = outDir.sqrMagnitude > 1e-6f ? outDir.normalized : p;

                float thickness = tail <= 1 ? .015f : .0105f - p.y * .0018f;
                const float feather = .0028f;
                Point(px, py, fill);
                Point(px, py, line);
                Point(px + outDir.x * thickness, py + outDir.y * thickness, line);
                Point(px + outDir.x * (thickness + feather), py + outDir.y * (thickness + feather), fade);

                int j = start + 1 + i * 4, k = start + 1 + ((i + 1) % Segments) * 4;
                Triangle(start, k, j);
                for (int s = 1; s <= 2; s++)
                {
                    Triangle(j + s, k + s, k + s + 1);
                    Triangle(j + s, k + s + 1, j + s + 1);
                }
            }
        }
    }
}
