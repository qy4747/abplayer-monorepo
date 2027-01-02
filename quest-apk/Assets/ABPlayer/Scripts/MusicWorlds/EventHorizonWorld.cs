using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// A black hole whose accretion disk is the record being played. Light paths are integrated
    /// from the Schwarzschild orbit equation, so the far side of the disk and the lyrics written
    /// on it really do climb over the shadow. Lengths in the shader are in Schwarzschild radii.
    /// </summary>
    internal sealed class EventHorizonWorld : MusicWorld
    {
        const int Rays = 256, Steps = 256;
        const float Sweep = Mathf.PI * 3;
        const float Metres = 5;

        static readonly int Hole = Shader.PropertyToID("_Hole");
        static readonly int Axis = Shader.PropertyToID("_Axis");
        static readonly int Bend = Shader.PropertyToID("_Bend");
        static readonly int Orbits = Shader.PropertyToID("_Orbits");
        static readonly int Escapes = Shader.PropertyToID("_Escapes");
        static readonly int Nebula = Shader.PropertyToID("_Nebula");
        static readonly int DiskNoise = Shader.PropertyToID("_DiskNoise");

        Material sky, dust, arcMat, bakeMat;
        Mesh dome, grains, arcMesh;
        Texture2D orbits, escapes;
        RenderTexture nebula, diskNoise;
        bool baked;
        readonly ushort[] orbitTexels = new ushort[Rays * Steps];
        readonly ushort[] escapeTexels = new ushort[Rays];
        float solvedDistance = -1, approach;

        protected override void Build()
        {
            orbits = Table(Steps, Rays);
            escapes = Table(Rays, 1);
            bakeMat = Load("EventHorizonNebulaBake");
            nebula = BakeTarget(512, 256, TextureWrapMode.Repeat, TextureWrapMode.Clamp);
            diskNoise = BakeTarget(256, 256, TextureWrapMode.Repeat, TextureWrapMode.Repeat);
            BakeStaticTextures();

            sky = Load("EventHorizon");
            sky.SetTexture(Orbits, orbits);
            sky.SetTexture(Escapes, escapes);
            sky.SetTexture(Nebula, nebula);
            sky.SetTexture(DiskNoise, diskNoise);
            dome = Shell(30);
            Attach("Curved sky", dome, sky);

            var random = new System.Random(77);
            float Next() => (float)random.NextDouble();
            grains = Points(2600, _ => (new Vector3(Next(), Next(), Next()), new Vector4(Next(), Next(), Next(), Next())));
            dust = Load("EventHorizonDust");
            Attach("Infalling dust", grains, dust);

            arcMesh = BuildSpectrumArc(64);
            arcMat = Load("EventHorizonArc");
            Attach("Gravitational spectrum arc", arcMesh, arcMat);
        }

        static Mesh BuildSpectrumArc(int bars)
        {
            // Each bar has a column of grains (kind 0) and a falling peak marker (kind 1).
            int quads = bars * 2;
            var verts = new Vector3[quads * 4];
            var uvs = new Vector2[quads * 4];
            var kind = new Vector2[quads * 4];
            var tris = new int[quads * 6];
            for (int q = 0; q < quads; q++)
            {
                float u = ((q >> 1) + 0.5f) / bars, k = q & 1;
                int v = q * 4, t = q * 6;
                for (int j = 0; j < 4; j++) kind[v + j] = new Vector2(k, 0f);
                verts[v] = new Vector3(u, -1f, -1f);
                verts[v + 1] = new Vector3(u, -1f, 1f);
                verts[v + 2] = new Vector3(u, 1f, 1f);
                verts[v + 3] = new Vector3(u, 1f, -1f);
                uvs[v] = new Vector2(0f, 0f);
                uvs[v + 1] = new Vector2(1f, 0f);
                uvs[v + 2] = new Vector2(1f, 1f);
                uvs[v + 3] = new Vector2(0f, 1f);
                tris[t] = tris[t + 3] = v;
                tris[t + 1] = v + 1;
                tris[t + 2] = tris[t + 4] = v + 2;
                tris[t + 5] = v + 3;
            }
            return Finish(new Mesh { name = "EventHorizonArc", vertices = verts, uv = uvs, uv2 = kind, triangles = tris });
        }

        static Texture2D Table(int width, int height) => new(width, height, TextureFormat.RHalf, false, true)
        {
            filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave
        };

        static RenderTexture BakeTarget(int width, int height, TextureWrapMode wrapU, TextureWrapMode wrapV) =>
            new(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
            {
                filterMode = FilterMode.Bilinear, wrapModeU = wrapU, wrapModeV = wrapV,
                vrUsage = VRTextureUsage.None, hideFlags = HideFlags.HideAndDontSave
            };

        void BakeStaticTextures()
        {
            if (!bakeMat || !nebula || !diskNoise) return;
            var saved = RenderTexture.active;
            Graphics.Blit(null, nebula, bakeMat, 0);
            Graphics.Blit(null, diskNoise, bakeMat, 1);
            RenderTexture.active = saved;
            baked = true;
        }

        public override void Tick(in MusicFrame frame, MusicDirector director, float time)
        {
            if (!baked || (nebula && !nebula.IsCreated()) || (diskNoise && !diskNoise.IsCreated()))
                BakeStaticTextures();
            // Hold back while the chorus gathers (or during a hush break), then fall towards the hole and drift out again.
            float buildPull = frame.moment.Valid ? .30f : .22f;
            float hush = frame.moment.Valid && frame.moment.Section.Kind == ScoreSectionKind.Break ? .16f : 0f;
            float target = Mathf.Clamp01(director.Chorus - director.Build * buildPull - hush);
            approach += (target - approach) * (1 - Mathf.Exp(-frame.dt * (target > approach ? .85f : .3f)));
            float eased = approach * approach * (3 - 2 * approach);
            float distance = frame.passthrough ? 24 : Mathf.Lerp(23, 12, eased);
            float metres = frame.passthrough ? .105f : Metres;
            if (Mathf.Abs(distance - solvedDistance) > .15f) Solve(distance);

            float lift = (frame.passthrough ? 2 : Mathf.Lerp(7, 1, eased)) * Mathf.Deg2Rad;
            var towards = new Vector3(0, Mathf.Sin(lift), Mathf.Cos(lift));
            var hole = towards * (distance * metres);
            float barBreath = frame.moment.Valid ? Mathf.Sin(frame.moment.BarPhase * Mathf.PI * 2f) * (.5f + .9f * frame.moment.Sample.Energy) : 0f;
            float melodyTilt = (director.Melody - 0.5f) * 4.2f;
            float tilt = Mathf.Lerp(15, 23, eased) + 1.2f * Mathf.Sin(time * .11f) + barBreath * .75f + melodyTilt;
            float roll = -13 + 3 * Mathf.Sin(time * .07f) + barBreath * .55f + (director.ChordHue - 0.5f) * 3.5f;
            // Angle of the disk plane measured from the line of sight, so its face is always visible.
            var axis = Quaternion.AngleAxis(roll, towards) * Quaternion.AngleAxis(90 - tilt, Vector3.right) * -towards;

            sky.SetVector(Hole, new Vector4(hole.x, hole.y, hole.z, metres));
            sky.SetVector(Axis, axis);
            float critical = Mathf.Asin(Mathf.Min(1, 2.598076f * Mathf.Sqrt(1 - 1 / distance) / distance));
            sky.SetVector(Bend, new Vector4(critical, distance, eased, Sweep));
            dust.SetVector(Hole, new Vector4(hole.x, hole.y, hole.z, metres));
            dust.SetVector(Axis, axis);
            dust.SetVector(Bend, new Vector4(critical, distance, eased, 0));
        }

        /// <summary>
        /// For rays leaving the listener at every angle to the hole, tabulate inverse radius against
        /// the angle swept around it: u'' = 1.5u² - u. Samples crowd around the photon ring.
        /// </summary>
        void Solve(float distance)
        {
            solvedDistance = distance;
            float start = 1 / distance;
            float critical = Mathf.Asin(2.598076f * Mathf.Sqrt(1 - start) / distance);
            const float h = Sweep / (Steps - 1);
            for (int y = 0; y < Rays; y++)
            {
                float s = (y + .5f) / Rays * 2 - 1;
                float angle = Mathf.Clamp(critical + Mathf.Sign(s) * s * s * Mathf.PI, .0012f, Mathf.PI - .0012f);
                float u = start, v = start * Mathf.Sqrt(1 - start) / Mathf.Tan(angle), escape = -1;
                bool free = true;
                for (int x = 0; x < Steps; x++)
                {
                    orbitTexels[y * Steps + x] = Mathf.FloatToHalf(Mathf.Clamp(u, -.5f, 1.4f));
                    if (!free) { u += v * h; continue; }
                    // Steep paths next to the hole need finer steps than the table keeps.
                    int fine = Mathf.Abs(v) > .4f ? 12 : 3;
                    float step = h / fine;
                    for (int k = 0; k < fine && free; k++)
                    {
                        float before = u;
                        v += .5f * step * (1.5f * u * u - u);
                        u += step * v;
                        v += .5f * step * (1.5f * u * u - u);
                        if (u <= 0)
                        {
                            escape = x * h + step * (k + before / Mathf.Max(1e-6f, before - u));
                            free = false;
                            v = Mathf.Min(v, -.02f);
                        }
                        else if (u >= 1.3f) { free = false; u = 1.4f; v = 0; }
                    }
                }
                escapeTexels[y] = Mathf.FloatToHalf(escape);
            }
            orbits.SetPixelData(orbitTexels, 0);
            orbits.Apply(false);
            escapes.SetPixelData(escapeTexels, 0);
            escapes.Apply(false);
        }

        public override void Release()
        {
            base.Release();
            Discard(sky); Discard(dust); Discard(arcMat); Discard(bakeMat);
            Discard(dome); Discard(grains); Discard(arcMesh);
            Discard(orbits); Discard(escapes);
            foreach (var rt in new[] { nebula, diskNoise })
            {
                if (!rt) continue;
                rt.Release();
                Discard(rt);
            }
        }
    }
}
