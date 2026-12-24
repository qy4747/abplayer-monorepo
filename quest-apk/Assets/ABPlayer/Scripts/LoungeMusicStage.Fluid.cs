using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    public sealed partial class LoungeMusicStage
    {
        Transform liquidRoot, liquidCore, smoke, sparkField, ferroSpectrumObj, inkSpectrumObj;
        Material metalMaterial, inkMaterial, sparkMaterial, ferroSpectrumMat, inkSpectrumMat;
        Mesh metalMesh, inkMesh, sparkMesh, ferroSpectrumMesh, inkSpectrumMesh;
        Texture2D flowNoise;
        RenderTexture field, scratch;
        Material flowStep;
        StageDynamics dynamics;
        float flowTime;
        long flowPosition;
        static readonly int PropDye = Shader.PropertyToID("_Dye");
        static readonly int PropGather = Shader.PropertyToID("_Gather");
        static readonly int PropPhrase = Shader.PropertyToID("_Phrase");
        static readonly int PropNoise = Shader.PropertyToID("_FlowNoise");

        static Transform Attach(Transform parent, string name, Mesh mesh, Material material)
        {
            var go = new GameObject(name, typeof(MeshFilter), typeof(MeshRenderer));
            go.transform.SetParent(parent, false);
            go.GetComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = go.GetComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = LightProbeUsage.Off;
            renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            return go.transform;
        }

        // Seed quads once. Position, lifetime and spread are evaluated per eye on the GPU.
        void BuildLyricSparks()
        {
            const int count = 128;
            var seed = new System.Random(388);
            var verts = new Vector3[4 * count];
            var uvs = new Vector2[4 * count];
            var tris = new int[6 * count];
            for (int i = 0; i < count; i++)
            {
                var v = new Vector3((float)seed.NextDouble(), (float)seed.NextDouble(), (float)seed.NextDouble());
                int j = i * 4, k = i * 6;
                verts[j] = verts[j + 1] = verts[j + 2] = verts[j + 3] = v;
                uvs[j] = Vector2.zero; uvs[j + 1] = Vector2.right;
                uvs[j + 2] = Vector2.one; uvs[j + 3] = Vector2.up;
                tris[k] = tris[k + 3] = j;
                tris[k + 1] = j + 1;
                tris[k + 2] = tris[k + 4] = j + 2;
                tris[k + 5] = j + 3;
            }
            sparkMesh = new Mesh { name = "Lyric sparks", vertices = verts, uv = uvs, triangles = tris,
                bounds = new Bounds(Vector3.zero, new Vector3(3, 1.5f, 1.5f)) };
            sparkMaterial = new Material(LoadStageShader("ABPlayerMusicStageSpectrum", "Hidden/ABPlayer/MusicStageSpectrum"));
            sparkField = Attach(stageRoot, "LyricSparks", sparkMesh, sparkMaterial);
        }

        void UpdateLyricSparks(float y, float beat)
        {
            sparkField.localPosition = new Vector3(0, y, 1.92f);
            sparkMaterial.SetColor(PropColorA, curColorA);
            sparkMaterial.SetColor(PropColorB, curColorC);
            sparkMaterial.SetVector(PropAudio, new Vector4(smoothSpectrum[LoungeStageRules.HighIndex], lineProgress, lyricImpulse, beat));
            sparkMaterial.SetVector(PropParams, new Vector4(3, stageTime, stageFade, 1.6f));
        }

        void EnsureLiquidScene()
        {
            if (liquidRoot) return;
            liquidRoot = new GameObject("SoundSculpture").transform;
            liquidRoot.SetParent(performanceRoot, false);
            metalMaterial = new Material(LoadStageShader("ABPlayerFerrofluid", "Hidden/ABPlayer/Ferrofluid"));
            metalMaterial.SetTexture(PropSpectrumTex, spectrumTex);
            metalMesh = MagneticSurface();
            liquidCore = Attach(liquidRoot, "Magnetic liquid", metalMesh, metalMaterial);
            liquidCore.localPosition = new Vector3(0, .7f, 3.96f);

            inkMaterial = new Material(LoadStageShader("ABPlayerInk", "Hidden/ABPlayer/Ink"));
            inkMaterial.SetTexture(PropSpectrumTex, spectrumTex);
            flowNoise = MakeNoise();
            inkMaterial.SetTexture(PropNoise, flowNoise);
            floorMat.SetTexture(PropNoise, flowNoise);
            flowStep = new Material(LoadStageShader("ABPlayerDyeFlow", "Hidden/ABPlayer/DyeFlow"));
            flowStep.SetTexture(PropNoise, flowNoise);
            inkMesh = Plumes();
            smoke = Attach(liquidRoot, "Ink currents", inkMesh, inkMaterial);

            // Bespoke world-integrated spectrum anchors for Ferrofluid (magnetic needle ring) and Ink (calligraphy mountain ridge).
            ferroSpectrumMat = new Material(LoadStageShader("ABPlayerFerrofluidSpectrum", "Hidden/ABPlayer/FerrofluidSpectrum"));
            ferroSpectrumMat.SetTexture(PropSpectrumTex, spectrumTex);
            ferroSpectrumMesh = BuildFerroSpectrumRing(64);
            ferroSpectrumObj = Attach(liquidRoot, "Magnetic spectrum ring", ferroSpectrumMesh, ferroSpectrumMat);

            inkSpectrumMat = new Material(LoadStageShader("ABPlayerInkSpectrum", "Hidden/ABPlayer/InkSpectrum"));
            inkSpectrumMat.SetTexture(PropSpectrumTex, spectrumTex);
            inkSpectrumMesh = BuildInkSpectrumRidge(96);
            inkSpectrumObj = Attach(liquidRoot, "Ink ridge spectrum", inkSpectrumMesh, inkSpectrumMat);
        }

        // One magnetic spike and one floating droplet per needle. The shader billboards both.
        static Mesh BuildFerroSpectrumRing(int needles)
        {
            int quads = needles * 2;
            var verts = new Vector3[quads * 4];
            var uvs = new Vector2[quads * 4];
            var kind = new Vector2[quads * 4];
            var tris = new int[quads * 6];
            for (int q = 0; q < quads; q++)
            {
                int i = q >> 1;
                float u = (i + .5f) / needles, k = q & 1;
                int v = q * 4, t = q * 6;
                verts[v] = new Vector3(u, 0f, -1f);
                verts[v + 1] = new Vector3(u, 0f, 1f);
                verts[v + 2] = new Vector3(u, 1f, 1f);
                verts[v + 3] = new Vector3(u, 1f, -1f);
                uvs[v] = new Vector2(0f, 0f);
                uvs[v + 1] = new Vector2(1f, 0f);
                uvs[v + 2] = new Vector2(1f, 1f);
                uvs[v + 3] = new Vector2(0f, 1f);
                for (int j = 0; j < 4; j++) kind[v + j] = new Vector2(k, 0f);
                tris[t] = tris[t + 3] = v;
                tris[t + 1] = v + 1;
                tris[t + 2] = tris[t + 4] = v + 2;
                tris[t + 5] = v + 3;
            }
            var mesh = new Mesh { name = "Magnetic spectrum ring", vertices = verts, uv = uvs, uv2 = kind, triangles = tris,
                bounds = new Bounds(new Vector3(0, 0, 3.96f), Vector3.one * 8f) };
            mesh.UploadMeshData(true);
            return mesh;
        }

        static Mesh BuildInkSpectrumRidge(int cols)
        {
            const int rows = 6;
            const int layers = 2;
            int vertsPerLayer = (cols + 1) * (rows + 1);
            var verts = new Vector3[layers * vertsPerLayer];
            var uvs = new Vector2[verts.Length];
            var tris = new int[layers * cols * rows * 6];
            int t = 0;
            for (int l = 0; l < layers; l++)
            {
                int baseV = l * vertsPerLayer;
                for (int r = 0, idx = 0; r <= rows; r++)
                for (int c = 0; c <= cols; c++, idx++)
                {
                    float u = (float)c / cols, rv = (float)r / rows;
                    verts[baseV + idx] = new Vector3(u, rv, l);
                    uvs[baseV + idx] = new Vector2(u, rv);
                }
                for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    int i = baseV + r * (cols + 1) + c;
                    tris[t++] = i; tris[t++] = i + 1; tris[t++] = i + cols + 1;
                    tris[t++] = i + 1; tris[t++] = i + cols + 2; tris[t++] = i + cols + 1;
                }
            }
            var mesh = new Mesh { name = "Ink ridge spectrum", vertices = verts, uv = uvs, triangles = tris,
                bounds = new Bounds(new Vector3(0, 0, 4f), Vector3.one * 12f) };
            mesh.UploadMeshData(true);
            return mesh;
        }

        // Two closed tubes carry different currents. Their cross-sections, paths and
        // tangents are evaluated on the GPU. Tiny free droplets fill the pinch points.
        static Mesh MagneticSurface()
        {
            var vertices = new List<Vector3>(30000);
            var droplet = new List<Vector4>(30000);
            var tris = new List<int>(165000);
            void Surface(int width, int height, Vector4 offset)
            {
                int start = vertices.Count;
                for (int j = 0; j <= height; j++)
                {
                    float phi = (j / (float)height - .5f) * Mathf.PI;
                    float cp = Mathf.Cos(phi), sp = Mathf.Sin(phi);
                    for (int i = 0; i < width; i++)
                    {
                        float angle = i * (2 * Mathf.PI / width);
                        var n = new Vector3(cp * Mathf.Sin(angle), sp, cp * Mathf.Cos(angle));
                        vertices.Add(offset.w > 0 ? n : new Vector3(angle, j * (2 * Mathf.PI / height), 0));
                        droplet.Add(offset);
                        if (j == height) continue;
                        int a = start + j * width + i, b = start + j * width + (i + 1) % width;
                        tris.Add(a); tris.Add(b); tris.Add(a + width);
                        tris.Add(b); tris.Add(b + width); tris.Add(a + width);
                    }
                }
            }
            Surface(232, 64, Vector4.zero);
            Surface(168, 28, new Vector4(0, 0, 0, -1));
            Surface(32, 26, new Vector4(.07f, .06f, -.19f, .185f));
            var rng = new System.Random(83);
            for (int i = 0; i < 76; i++)
            {
                int group = i / 5;
                float f = (float)rng.NextDouble(), p = 2.4f * group + (i % 5) * .055f;
                float r = .88f + (i % 5) * .25f + .1f * f;
                float radius = (.022f + .115f * f) / (1 + i % 5);
                Surface(12, 8, new Vector4(Mathf.Cos(p) * r, Mathf.Sin(p) * (.51f + r * .18f) + .09f,
                    .57f * Mathf.Sin(group * 1.96f), radius));
            }
            var mesh = new Mesh { name = "Magnetic surface and satellites" };
            mesh.SetVertices(vertices);
            mesh.SetUVs(1, droplet);
            mesh.SetTriangles(tris, 0);
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 6f);
            mesh.UploadMeshData(true);
            return mesh;
        }

        // A small repeatable vector texture for domain warping. Mipmaps keep the filaments
        // band limited even when viewing an oblique sheet.
        static Texture2D MakeNoise()
        {
            const int side = 256;
            var tex = new Texture2D(side, side, TextureFormat.RGBA32, true, true)
                { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear, name = "Ink turbulence" };
            var pixels = new Color32[side * side];
            var rng = new System.Random(233);
            var values = new Vector3[128 * 128];
            for (int i = 0; i < values.Length; i++)
                values[i] = new Vector3((float)rng.NextDouble(), (float)rng.NextDouble(), (float)rng.NextDouble());
            for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                Vector3 sum = Vector3.zero;
                float weight = .512f;
                for (int f = 8; f <= 128; f *= 2)
                {
                    float px = x * (f / (float)side), py = y * (f / (float)side);
                    int a = (int)px, b = (int)py;
                    int c = (a + 1) % f, d = (b + 1) % f;
                    float u = Mathf.SmoothStep(0, 1, px - a), v = Mathf.SmoothStep(0, 1, py - b);
                    sum += weight * Vector3.Lerp(Vector3.Lerp(values[a + b*f], values[c + b*f], u),
                        Vector3.Lerp(values[a + d*f], values[c + d*f], u), v);
                    weight *= .51f;
                }
                pixels[y*side+x] = new Color(sum.x, sum.y, sum.z, 1);
            }
            tex.SetPixels32(pixels);
            tex.Apply(true, true);
            return tex;
        }

        static Mesh Plumes()
        {
            // Back to front. Each curled sheet has a separate 3D spine and delay.
            const int width = 92, height = 28, sheets = 7;
            var verts = new Vector3[sheets * (width + 1) * (height + 1)];
            var tris = new int[sheets * width * height * 6];
            int k = 0, v = 0;
            for (int i = 0; i < sheets; i++)
            for (int x = 0; x <= width; x++)
            for (int y = 0; y <= height; y++, v++)
            {
                verts[v] = new Vector3(x / (float)width, y / (float)height, i);
                if (x == width || y == height) continue;
                int w = v + height + 1;
                tris[k++] = v; tris[k++] = w; tris[k++] = v+1;
                tris[k++] = w; tris[k++] = w+1; tris[k++] = v+1;
            }
            var mesh = new Mesh { name = "Curling ink sheets", vertices = verts, triangles = tris,
                bounds = new Bounds(Vector3.zero, Vector3.one * 24f) };
            mesh.UploadMeshData(true);
            return mesh;
        }

        static RenderTexture NewField()
        {
            var rt = new RenderTexture(512, 256, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = "Ink velocity and pigment", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear,
                vrUsage = VRTextureUsage.None
            };
            rt.Create();
            return rt;
        }

        float EvolveInk(Vector4 audio, Vector4 drums, float dt, in ScoreMoment moment)
        {
            dynamics.Step(audio.x, audio.y, audio.z, dt);
            // When pre-scanned score is active, pull ferrofluid droplets & ink currents inward during
            // the real pre-drop buildup so they release cleanly right as the chorus lands.
            float gather = moment.Valid ? Mathf.Max(dynamics.Gather * 0.55f, moment.Build) : dynamics.Gather;
            if (!SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf)) return gather;
            long pos = audioCtrl ? audioCtrl.AudiblePositionMs : 0;
            if (field && (!field.IsCreated() || !scratch.IsCreated() || Math.Abs(pos - flowPosition) > 650))
                ReleaseFlow();
            flowPosition = pos;
            flowTime += dt;
            if (!field)
            {
                field = NewField();
                scratch = NewField();
                var saved = RenderTexture.active;
                RenderTexture.active = field;
                GL.Clear(false, true, Color.clear);
                RenderTexture.active = saved;
                inkMaterial.SetTexture(PropDye, field);
            }
            if (flowTime < .027f) return gather;
            flowStep.SetVector(PropParams, new Vector4(stageTime, Mathf.Min(flowTime,.066f), lyricImpulse, gather));
            flowStep.SetVector(PropAudio, audio);
            flowStep.SetVector(PropDrums, drums);
            flowStep.SetFloat(PropPhrase, lineProgress);
            Graphics.Blit(field, scratch, flowStep, 0);
            (field, scratch) = (scratch, field);
            flowTime = 0;
            inkMaterial.SetTexture(PropDye, field);
            return gather;
        }

        void ReleaseFlow()
        {
            dynamics = default;
            flowTime = 0;
            if (!field) return;
            inkMaterial.SetTexture(PropDye, null);
            field.Release();
            scratch.Release();
            DestroySafe(field);
            DestroySafe(scratch);
            field = scratch = null;
        }

        void UpdateLiquidScene(Vector4 audio, Vector4 drums, float dt, in ScoreMoment moment)
        {
            bool ink = theme == MusicStageTheme.Ink;
            if (liquidCore.gameObject.activeSelf == ink) liquidCore.gameObject.SetActive(!ink);
            if (ferroSpectrumObj && ferroSpectrumObj.gameObject.activeSelf == ink) ferroSpectrumObj.gameObject.SetActive(!ink);
            if (inkSpectrumObj && inkSpectrumObj.gameObject.activeSelf != ink) inkSpectrumObj.gameObject.SetActive(ink);
            float gather = EvolveInk(audio, drums, dt, moment);
            var state = new Vector4(stageTime, stageFade, lyricImpulse, ink ? 1 : 0);
            Color cold = ink ? new Color(.08f, .95f, .85f) : Color.Lerp(new Color(.18f, .72f, 1f), curColorA, .17f);
            Color warm = ink ? new Color(1f, .69f, .38f) : Color.Lerp(new Color(1f, .42f, .16f), curColorC, .13f);
            void Apply(Material material)
            {
                if (!material) return;
                material.SetVector(PropParams, state);
                material.SetVector(PropAudio, audio);
                material.SetVector(PropDrums, drums);
                material.SetColor(PropColorA, cold);
                material.SetColor(PropColorB, warm);
                material.SetFloat(PropPhrase, lineProgress);
            }
            if (!ink)
            {
                Apply(metalMaterial);
                metalMaterial.SetFloat(PropGather, gather);
                Apply(ferroSpectrumMat);
            }
            else
            {
                Apply(inkSpectrumMat);
            }
            floorMat.SetVector(PropParams, new Vector4((float)theme, stageTime, stageFade, 0));
            floorMat.SetVector(PropAudio, audio);
            floorMat.SetColor(PropColorA, cold);
            floorMat.SetColor(PropColorB, warm);
            Apply(inkMaterial);
        }

        void ReleaseLiquidScene()
        {
            ReleaseFlow();
            DestroySafe(flowStep);
            DestroySafe(metalMaterial);
            DestroySafe(inkMaterial);
            DestroySafe(ferroSpectrumMat);
            DestroySafe(inkSpectrumMat);
            DestroySafe(metalMesh);
            DestroySafe(inkMesh);
            DestroySafe(ferroSpectrumMesh);
            DestroySafe(inkSpectrumMesh);
            DestroySafe(flowNoise);
        }
    }
}
