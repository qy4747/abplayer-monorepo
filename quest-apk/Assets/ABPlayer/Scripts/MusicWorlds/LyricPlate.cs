using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    /// <summary>
    /// One lyric line as a texture that a world can bend, cut into a wall or fill with light.
    /// Red holds the crisp strokes, green a soft surrounding falloff.
    /// </summary>
    internal sealed class LyricPlate
    {
        public const int Width = 2048, Height = 512;
        const float Aspect = Width / (float)Height;
        static readonly int Atlas = Shader.PropertyToID("_MainTex");

        public readonly RenderTexture Texture;
        /// <summary>Half extents of the inked area in UV, then 1 when there is any ink, then the glyph count.</summary>
        public Vector4 Extent { get; private set; }
        public string Content { get; private set; } = "";

        readonly TextMeshPro main, sub;
        readonly Material brush;
        readonly List<Material> brushes = new();
        readonly Mesh mesh = new() { name = "Lyric plate", hideFlags = HideFlags.HideAndDontSave };
        readonly List<Vector3> positions = new();
        readonly List<Vector2> uvs = new();
        readonly List<List<int>> parts = new();
        readonly List<Texture> atlases = new();

        public LyricPlate(Transform parent, TMP_FontAsset font, Shader shader)
        {
            Texture = new RenderTexture(Width, Height, 0, RenderTextureFormat.RG16, RenderTextureReadWrite.Linear)
            {
                name = "Lyric plate", useMipMap = true, autoGenerateMips = false,
                filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp, anisoLevel = 4
            };
            brush = new Material(shader);
            main = Setter(parent, "Plate type", font);
            sub = Setter(parent, "Plate translation", font);
            Write("", "");
        }

        static TextMeshPro Setter(Transform parent, string name, TMP_FontAsset font)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var text = go.AddComponent<TextMeshPro>();
            if (font) text.font = font;
            text.fontSize = 10;
            text.alignment = TextAlignmentOptions.Center;
            text.richText = false;
            text.characterSpacing = 6;
            text.GetComponent<MeshRenderer>().enabled = false;
            return text;
        }

        public void Write(string line, string translation)
        {
            Content = line ?? "";
            positions.Clear();
            uvs.Clear();
            atlases.Clear();
            foreach (var part in parts) part.Clear();
            Bounds ink = default;
            int glyphs = 0;
            if (!string.IsNullOrWhiteSpace(Content))
            {
                ink = Typeset(main, Content, out glyphs);
                int split = positions.Count;
                float height = ink.size.y;
                if (!string.IsNullOrWhiteSpace(translation) && translation != Content)
                {
                    var small = Typeset(sub, translation, out _);
                    float lineHeight = main.textInfo.lineCount > 0 ? height / main.textInfo.lineCount : height;
                    float scale = Mathf.Min(.5f * lineHeight / Mathf.Max(.01f, small.size.y / Mathf.Max(1, sub.textInfo.lineCount)),
                        Mathf.Max(ink.size.x, height * 5) * 1.15f / Mathf.Max(.01f, small.size.x));
                    var offset = new Vector3(ink.center.x, ink.min.y - lineHeight * .28f - small.size.y * scale * .5f, 0);
                    for (int i = split; i < positions.Count; i++)
                        positions[i] = (positions[i] - small.center) * scale + offset;
                    ink.Encapsulate(new Bounds(offset, small.size * scale));
                }
            }

            float fit = 0;
            if (positions.Count > 0)
            {
                fit = Mathf.Min(.72f * 2 / Mathf.Max(.01f, ink.size.y), .93f * 2 * Aspect / Mathf.Max(.01f, ink.size.x));
                for (int i = 0; i < positions.Count; i++)
                {
                    var p = (positions[i] - ink.center) * fit;
                    positions[i] = new Vector3(p.x / Aspect, p.y, 0);
                }
            }
            Extent = new Vector4(ink.size.x * fit * .25f / Aspect, ink.size.y * fit * .25f, positions.Count > 0 ? 1 : 0, glyphs);
            Draw();
        }

        // Real glyph outlines, including fallback fonts, taken from the SDF atlases TMP already keeps.
        Bounds Typeset(TextMeshPro text, string content, out int glyphs)
        {
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.rectTransform.sizeDelta = new Vector2(500, 50);
            text.text = content;
            text.ForceMeshUpdate(true);
            float width = text.textBounds.size.x, height = Mathf.Max(.01f, text.textBounds.size.y);
            if (width / height > 11)
            {
                text.textWrappingMode = TextWrappingModes.Normal;
                text.rectTransform.sizeDelta = new Vector2(width * .56f, 50);
                text.ForceMeshUpdate(true);
            }
            var info = text.textInfo;
            bool any = false;
            var bounds = new Bounds();
            glyphs = 0;
            for (int i = 0; i < info.characterCount; i++)
            {
                var ch = info.characterInfo[i];
                if (!ch.isVisible) continue;
                var source = info.meshInfo[ch.materialReferenceIndex];
                var atlas = source.material ? source.material.mainTexture : null;
                if (!atlas) continue;
                int part = atlases.IndexOf(atlas);
                if (part < 0)
                {
                    part = atlases.Count;
                    atlases.Add(atlas);
                    if (parts.Count <= part) parts.Add(new List<int>());
                }
                int k = ch.vertexIndex, v = positions.Count;
                for (int q = 0; q < 4; q++)
                {
                    positions.Add(source.vertices[k + q]);
                    uvs.Add(source.uvs0[k + q]);
                }
                var indices = parts[part];
                indices.Add(v); indices.Add(v + 1); indices.Add(v + 2);
                indices.Add(v); indices.Add(v + 2); indices.Add(v + 3);
                var box = new Bounds();
                box.SetMinMax(ch.bottomLeft, ch.topRight);
                if (any) bounds.Encapsulate(box); else bounds = box;
                any = true;
                glyphs++;
            }
            return bounds;
        }

        void Draw()
        {
            mesh.Clear();
            mesh.SetVertices(positions);
            mesh.SetUVs(0, uvs);
            mesh.subMeshCount = Mathf.Max(1, atlases.Count);
            for (int i = 0; i < atlases.Count; i++) mesh.SetTriangles(parts[i], i, false);

            using var commands = new CommandBuffer { name = "Lyric plate" };
            commands.SetRenderTarget(Texture);
            commands.ClearRenderTarget(false, true, Color.clear);
            commands.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(-1, 1, -1, 1, -1, 1));
            for (int i = 0; i < atlases.Count; i++)
            {
                if (brushes.Count <= i) brushes.Add(new Material(brush));
                brushes[i].SetTexture(Atlas, atlases[i]);
                commands.DrawMesh(mesh, Matrix4x4.identity, brushes[i], i, 0);
            }
            commands.GenerateMips(Texture);
            Graphics.ExecuteCommandBuffer(commands);
        }

        public void Release()
        {
            foreach (var mat in brushes) MusicWorld.Discard(mat);
            MusicWorld.Discard(brush);
            MusicWorld.Discard(mesh);
            if (main) MusicWorld.Discard(main.gameObject);
            if (sub) MusicWorld.Discard(sub.gameObject);
            Texture.Release();
            MusicWorld.Discard(Texture);
        }
    }
}
