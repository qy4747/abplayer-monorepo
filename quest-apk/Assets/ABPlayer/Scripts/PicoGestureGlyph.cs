#if ABPLAYER_PICO
using UnityEngine;
using UnityEngine.UI;

namespace ABPlayer
{
    // One non-interactive vector drawing per card. Only the moving or extended parts are tinted.
    [RequireComponent(typeof(CanvasRenderer))]
    internal sealed class PicoGestureGlyph : MaskableGraphic
    {
        internal HandAction action;

        protected override void OnPopulateMesh(VertexHelper mesh)
        {
            mesh.Clear();
            var rect = rectTransform.rect;
            float scale = rect.width / 128f;
            Vector2 pen = default;
            Color ink = Color.white;
            void Move(float x, float y) => pen = new Vector2(x, y);
            void Vertex(Vector2 p) => mesh.AddVert(new Vector2(rect.xMin + p.x * scale, rect.yMax - p.y * scale), ink, Vector2.zero);
            void Line(float x, float y)
            {
                var end = new Vector2(x, y);
                var d = (end - pen).normalized;
                var side = new Vector2(-d.y, d.x) * 1.7f;
                var overlap = d * .65f;
                int k = mesh.currentVertCount;
                Vertex(pen - overlap - side); Vertex(end + overlap - side);
                Vertex(end + overlap + side); Vertex(pen - overlap + side);
                mesh.AddTriangle(k, k + 1, k + 2);
                mesh.AddTriangle(k, k + 2, k + 3);
                pen = end;
            }
            void Bend(float cx, float cy, float x, float y)
            {
                var start = pen;
                for (int j = 1; j <= 8; j++)
                {
                    float t = j / 8f, s = 1 - t;
                    var p = s * s * start + 2 * s * t * new Vector2(cx, cy) + t * t * new Vector2(x, y);
                    Line(p.x, p.y);
                }
            }
            switch (action)
            {
                case HandAction.Back:
                    Move(50, 112); Line(50, 104); Bend(38, 97, 32, 85); Line(20, 66);
                    Bend(19, 55, 30, 60); Line(44, 75); Line(38, 34); Bend(39, 22, 50, 29);
                    Line(56, 60); Line(54, 21); Bend(60, 10, 66, 21); Line(69, 59);
                    Line(71, 26); Bend(77, 16, 83, 28); Line(82, 64); Line(87, 43);
                    Bend(94, 35, 98, 46); Line(94, 80); Bend(93, 92, 84, 104); Line(84, 112);
                    Move(44, 75); Bend(59, 74, 62, 88);
                    ink = color;
                    Move(9, 44); Bend(13, 23, 30, 14); Move(18, 44); Bend(21, 31, 32, 24);
                    Move(94, 16); Bend(111, 23, 117, 43); Move(97, 26); Bend(105, 31, 108, 42);
                    break;
                case HandAction.Seek:
                case HandAction.Volume:
                    Move(48, 100); Line(48, 94); Bend(31, 82, 31, 69); Line(31, 53);
                    Bend(30, 44, 38, 44); Line(38, 40); Bend(45, 28, 52, 40); Line(52, 53);
                    Move(52, 40); Bend(60, 22, 67, 37); Line(67, 56); Bend(64, 65, 57, 62);
                    Move(67, 38); Bend(75, 26, 82, 40); Line(82, 60); Bend(74, 72, 67, 58);
                    Move(82, 45); Bend(91, 34, 96, 49); Line(96, 64); Bend(90, 75, 82, 63);
                    Move(96, 62); Bend(97, 82, 83, 94); Line(83, 100);
                    Move(38, 44); Line(57, 56); Bend(62, 70, 50, 67); Line(42, 63);
                    Move(50, 67); Bend(61, 70, 60, 82);
                    ink = color;
                    if (action == HandAction.Seek)
                    {
                        Move(21, 53); Line(10, 64); Line(21, 75); Move(10, 64); Line(26, 64);
                        Move(107, 53); Line(118, 64); Line(107, 75); Move(118, 64); Line(102, 64);
                    }
                    else
                    {
                        Move(53, 19); Line(64, 8); Line(75, 19); Move(64, 8); Line(64, 25);
                        Move(53, 108); Line(64, 119); Line(75, 108); Move(64, 119); Line(64, 102);
                    }
                    break;
                case HandAction.Like:
                    Move(17, 59); Line(33, 59); Line(33, 101); Line(17, 101); Line(17, 59);
                    Move(33, 95); Bend(51, 104, 61, 104); Line(91, 104); Bend(105, 101, 99, 90);
                    Bend(112, 84, 104, 76); Bend(116, 70, 108, 62); Bend(118, 51, 105, 47); Line(75, 47);
                    Move(99, 90); Line(87, 90); Move(104, 76); Line(90, 76); Move(108, 62); Line(93, 62);
                    ink = color;
                    Move(33, 62); Bend(54, 44, 58, 30); Line(61, 14); Bend(82, 10, 75, 47);
                    Move(43, 18); Line(49, 27); Move(88, 23); Line(98, 16);
                    break;
                case HandAction.Collect:
                    Move(47, 113); Line(47, 104); Bend(27, 88, 31, 68); Bend(32, 57, 44, 60);
                    Line(65, 74); Bend(69, 86, 55, 85); Line(44, 79); Move(55, 85); Bend(66, 87, 65, 97);
                    Move(72, 62); Bend(77, 47, 87, 56); Line(88, 78); Bend(81, 90, 73, 80); Line(72, 62);
                    Move(87, 65); Bend(92, 56, 101, 65); Line(101, 79); Bend(97, 92, 88, 81);
                    Move(101, 79); Bend(101, 94, 86, 105); Line(86, 113);
                    ink = color;
                    Move(41, 60); Line(27, 23); Bend(29, 10, 41, 16); Line(58, 55);
                    Line(72, 13); Bend(84, 4, 87, 18); Line(73, 59);
                    break;
            }
        }
    }
}
#endif
