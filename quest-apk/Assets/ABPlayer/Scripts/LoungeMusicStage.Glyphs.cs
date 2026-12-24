using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace ABPlayer
{
    public sealed partial class LoungeMusicStage
    {
        GlyphCloud arriving, departing;
        static readonly int PropFlight = Shader.PropertyToID("_Flight");
        static readonly int PropGlyph = Shader.PropertyToID("_Glyph");
        Vector2 litGlyph;

        // Tessellate TMP quads in text space once per line. The vertex shader samples the
        // real glyph atlas (including fallback fonts) without ever reading it back to CPU.
        sealed class GlyphCloud
        {
            readonly Transform root;
            readonly Mesh mesh;
            readonly MeshRenderer renderer;
            readonly Shader shader;
            readonly List<Material> materials = new();
            readonly List<Vector3> positions = new();
            readonly List<Vector2> corners = new();
            readonly List<Vector4> cells = new();
            readonly List<int> indices = new();
            int activeMaterials;

            public GlyphCloud(Transform parent, Shader program, string name)
            {
                shader = program;
                mesh = new Mesh { name = name };
                mesh.MarkDynamic();
                root = Attach(parent, name, mesh, null);
                renderer = root.GetComponent<MeshRenderer>();
                renderer.enabled = false;
            }

            public void Capture(TMP_Text text, Projection layout = default, bool type = false)
            {
                activeMaterials = 0;
                renderer.enabled = false;
                if (!text || string.IsNullOrEmpty(text.text)) return;
                text.ForceMeshUpdate(true);
                var info = text.textInfo;
                positions.Clear();
                corners.Clear();
                cells.Clear();
                indices.Clear();
                const int res = 10;
                int count = Mathf.Min(info.characterCount, type ? 512 : 60);
                for (int i = 0; i < count; i++)
                {
                    var ch = info.characterInfo[i];
                    if (!ch.isVisible) continue;
                    var part = info.meshInfo[ch.materialReferenceIndex];
                    if (!part.material || !part.material.mainTexture) continue;
                    int id = ch.materialReferenceIndex;
                    while (materials.Count <= id) materials.Add(new Material(shader));
                    if (activeMaterials <= id || materials[id].mainTexture != part.material.mainTexture)
                        materials[id].mainTexture = part.material.mainTexture;
                    activeMaterials = Mathf.Max(activeMaterials, id + 1);
                    int k = ch.vertexIndex;
                    Vector3 start = part.vertices[k] * .001f;
                    Vector3 size = part.vertices[k + 2] * .001f - start;
                    Vector2 uv = part.uvs0[k], span = (Vector2)part.uvs0[k + 2] - uv;
                    Vector3 right = Vector3.right * size.x, up = Vector3.up * size.y;
                    if (layout.enabled)
                        layout.Quad(ch, i, start, start + size, out start, out right, out up);
                    if (type)
                    {
                        for (int copy=0; copy<=(layout.reflection ? 1 : 0); copy++)
                        {
                            int j = positions.Count;
                            positions.Add(start); positions.Add(start+right);
                            positions.Add(start+right+up); positions.Add(start+up);
                            corners.Add(uv); corners.Add(uv+Vector2.right*span.x);
                            corners.Add(uv+span); corners.Add(uv+Vector2.up*span.y);
                            float drift = layout.Drift(start + .5f*(right+up));
                            var properties = new Vector4(copy, drift, (i+.5f)/count, id);
                            for (int q=0; q<4; q++) cells.Add(properties);
                            indices.Add(j); indices.Add(j+1); indices.Add(j+2);
                            indices.Add(j); indices.Add(j+2); indices.Add(j+3);
                        }
                        continue;
                    }
                    for (int y = 0; y < res; y++)
                    for (int x = 0; x < res; x++)
                    {
                        var p = new Vector2((x + .5f) / res, (y + .5f) / res);
                        var center = start + right*p.x + up*p.y;
                        var atlas = uv + p * span;
                        var cell = new Vector4(atlas.x, atlas.y, (i + p.x) / count, id);
                        int v = positions.Count;
                        for (int j = 0; j < 4; j++) { positions.Add(center); cells.Add(cell); }
                        corners.Add(new Vector2(-1,-1)); corners.Add(new Vector2(1,-1));
                        corners.Add(new Vector2(1,1)); corners.Add(new Vector2(-1,1));
                        indices.Add(v); indices.Add(v+1); indices.Add(v+2);
                        indices.Add(v); indices.Add(v+2); indices.Add(v+3);
                    }
                }
                mesh.Clear();
                if (positions.Count == 0) return;
                mesh.SetVertices(positions);
                mesh.SetUVs(0, corners);
                mesh.SetUVs(1, cells);
                mesh.subMeshCount = activeMaterials;
                // Keep each fallback atlas in its own draw, including interleaved Latin / CJK.
                var slots = new Material[activeMaterials];
                for (int i = 0; i < activeMaterials; i++)
                {
                    slots[i] = materials[i];
                    if (activeMaterials > 1)
                    {
                        indices.Clear();
                        for (int v = 0; v < cells.Count; v += 4)
                        {
                            if ((int)cells[v].w != i) continue;
                            indices.Add(v); indices.Add(v+1); indices.Add(v+2);
                            indices.Add(v); indices.Add(v+2); indices.Add(v+3);
                        }
                    }
                    mesh.SetTriangles(indices, i, false);
                }
                renderer.sharedMaterials = slots;
                mesh.bounds = new Bounds(Vector3.forward, Vector3.one * 9);
            }

            public void Show(Vector3 anchor, float phase, bool outward, bool compact, float pulse, Color tint)
            {
                renderer.enabled = activeMaterials > 0 && phase >= 0 && phase < 1;
                if (!renderer.enabled) return;
                root.localPosition = anchor;
                for (int i = 0; i < activeMaterials; i++)
                {
                    materials[i].SetVector(PropFlight, new Vector4(phase, outward ? 1 : 0, compact ? 1 : 0, pulse));
                    materials[i].SetColor(PropColorA, tint);
                }
            }

            public void Project(Vector3 anchor, Vector4 state, Color tint)
            {
                renderer.enabled = activeMaterials > 0 && state.z > .001f;
                if (!renderer.enabled) return;
                root.localPosition = anchor;
                for (int i=0; i<activeMaterials; i++)
                {
                    materials[i].SetVector(PropParams, state);
                    materials[i].SetColor(PropColorA, tint);
                }
            }

            public void Release()
            {
                foreach (var mat in materials) DestroySafe(mat);
                DestroySafe(mesh);
            }
        }
    }
}
