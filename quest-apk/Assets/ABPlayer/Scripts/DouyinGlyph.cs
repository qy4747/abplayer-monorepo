#if ABPLAYER_PICO
using UnityEngine;
using UnityEngine.UI;

namespace ABPlayer
{
    // Filled icons stay sharp at any panel size without relying on emoji font coverage.
    [RequireComponent(typeof(CanvasRenderer))]
    internal sealed class DouyinGlyph : MaskableGraphic
    {
        internal bool Star;

        protected override void OnPopulateMesh(VertexHelper mesh)
        {
            mesh.Clear();
            var bounds = rectTransform.rect;
            int n = Star ? 10 : 64;
            mesh.AddVert(bounds.center, color, Vector2.zero);
            for (int i = 0; i < n; i++)
            {
                float a = 2 * Mathf.PI * i / n;
                float x = Mathf.Sin(a), y = Mathf.Cos(a);
                var p = Star ? new Vector2(x, y) * (i % 2 == 0 ? .5f : .255f)
                    : new Vector2(.5f * x * x * x, (13 * y - 5 * Mathf.Cos(2 * a) - 2 * Mathf.Cos(3 * a) - Mathf.Cos(4 * a) + 2) / 32);
                mesh.AddVert(bounds.center + p * bounds.size, color, Vector2.zero);
                mesh.AddTriangle(0, i + 1, (i + 1) % n + 1);
            }
        }
    }
}
#endif
