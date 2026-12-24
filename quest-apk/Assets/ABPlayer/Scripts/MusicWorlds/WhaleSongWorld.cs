using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Open water at night. A humpback and her calf circle the listener, singing the song along their
    /// bodies, and her course is timed so that she crosses overhead the moment a chorus lands.
    /// </summary>
    internal sealed class WhaleSongWorld : MusicWorld
    {
        const int SpinePoints = 12, WordsWide = 440, WordsHigh = 110, WakePoints = 16;
        const float BodyLength = 15.4f, Cruise = 3.3f;

        static readonly int Spine = Shader.PropertyToID("_Spine");
        static readonly int Body = Shader.PropertyToID("_Body");
        static readonly int Wake = Shader.PropertyToID("_Wake");
        static readonly int Role = Shader.PropertyToID("_Role");
        static readonly int RibbonMode = Shader.PropertyToID("_RibbonMode");
        static readonly int Deep = Shader.PropertyToID("_Deep");
        static readonly int Moon = Shader.PropertyToID("_Moon");
        static readonly int Glow = Shader.PropertyToID("_Glow");

        // One lap, starting overhead. She comes out of the dark behind the words, crosses, and circles back.
        static readonly Vector3[] Lap =
        {
            new(0, 4.4f, 0), new(1, 5.2f, -14), new(9, 4, -25), new(22, 1, -23), new(26, -1, -6), new(19, -1, 11),
            new(4, 1, 22), new(-14, 1.5f, 29), new(-21, -2, 42), new(-11, -4, 41), new(-3.5f, -1.2f, 18)
        };

        sealed class Swimmer
        {
            public Material material;
            public float behind, scale, phase, seed, wide, turn;
            public Vector3 beside;
            public readonly Vector4[] spine = new Vector4[SpinePoints];
        }

        readonly List<Material> materials = new();
        readonly List<Mesh> meshes = new();
        readonly List<Swimmer> pod = new();
        readonly Vector4[] wake = new Vector4[WakePoints];
        Vector3[] course;
        Material plankton, words, farewell;
        float lap, travelled, speed = Cruise, voice, wakeClock;
        int wakeNext;
        bool placed, placedOnChorus;

        protected override void Build()
        {
            course = Course(out lap);
            var sea = Use("WhaleSongSea");
            var shafts = Use("WhaleSongLight");
            plankton = Use("WhaleSongPlankton");
            words = Use("WhaleSongPlankton");
            farewell = Use("WhaleSongPlankton");
            words.SetFloat(Role, 1);
            farewell.SetFloat(Role, 2);

            var random = new System.Random(19);
            float Next() => (float)random.NextDouble();
            Vector4 Any() => new(Next(), Next(), Next(), Next());
            Attach("Sea", Keep(Shell(90, 64, 40)), sea);
            var whale = Keep(HumpbackMesh.Build());
            Finish(whale);
            Join(whale, 0, 1, Vector3.zero, 1, 0);
            Join(whale, 4.5f, .43f, new Vector3(3.1f, -.6f, 0), 1, 0);
            // The rest of the pod strings out behind, so a chorus is a procession and not a single pass.
            Join(whale, 8, .92f, new Vector3(10.5f, -2.6f, 0), 1, 0);
            Join(whale, 15, 1.04f, new Vector3(-12, .4f, 0), 1, 0);
            Join(whale, 28, .9f, new Vector3(5.6f, 2.4f, 0), 1, 0);
            Join(whale, 38, .97f, new Vector3(-6.4f, .2f, 0), 1, 0);
            Join(whale, 50, .88f, new Vector3(12, 1.5f, 0), 1, 0);
            Join(whale, 63, 1, new Vector3(-8.5f, 2, 0), 1, 0);
            Join(whale, 77, .93f, new Vector3(4, .4f, 0), 1, 0);
            Join(whale, 70, 1.05f, new Vector3(0, 3, 0), 1.6f, 215);
            Attach("Moonlight", Keep(Points(64, _ =>
            {
                float a = Next() * Mathf.PI * 2, r = 5 + 21 * Mathf.Sqrt(Next());
                return (new Vector3(Mathf.Sin(a) * r + 2, 0, Mathf.Cos(a) * r + 6), Any());
            })), shafts);
            Attach("Marine snow", Keep(Points(52000, _ => (new Vector3(Next(), Next(), Next()), Any()))), plankton);
            var plate = Keep(Points(WordsWide * WordsHigh, i =>
                (new Vector3((i % WordsWide + .5f) / WordsWide, (i / WordsWide + .5f) / WordsHigh, 0), Any())));
            Attach("Words", plate, words);
            Attach("Words leaving", plate, farewell);

            // Flowing deep-sea water ribbon + darting bioluminescent fish shoal driven by live spectrum.
            var ribbonMat = Use("WhaleSongRibbon");
            ribbonMat.SetFloat(RibbonMode, 0);
            Attach("Current ribbon", Keep(BuildRibbonMesh(96, 6)), ribbonMat);
            var shoalMat = Use("WhaleSongRibbon");
            shoalMat.SetFloat(RibbonMode, 1);
            Attach("Fish shoal", Keep(Points(1100, _ => (new Vector3(Next(), Next(), Next()), Any()))), shoalMat);
        }

        static Mesh BuildRibbonMesh(int cols, int rows)
        {
            var verts = new Vector3[(cols + 1) * (rows + 1)];
            var uvs = new Vector2[verts.Length];
            var tris = new int[cols * rows * 6];
            for (int r = 0, v = 0; r <= rows; r++)
            for (int c = 0; c <= cols; c++, v++)
            {
                verts[v] = Vector3.zero;
                uvs[v] = new Vector2((float)c / cols, (float)r / rows);
            }
            for (int r = 0, t = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                int i = r * (cols + 1) + c;
                tris[t++] = i; tris[t++] = i + 1; tris[t++] = i + cols + 1;
                tris[t++] = i + 1; tris[t++] = i + cols + 2; tris[t++] = i + cols + 1;
            }
            return Finish(new Mesh { name = "WhaleSongRibbon", vertices = verts, uv = uvs, triangles = tris });
        }

        Material Use(string shader)
        {
            var material = Load(shader);
            materials.Add(material);
            return material;
        }

        Mesh Keep(Mesh mesh)
        {
            meshes.Add(mesh);
            return mesh;
        }

        void Join(Mesh mesh, float behind, float scale, Vector3 beside, float wide, float turn)
        {
            var material = Use("WhaleSongWhale");
            pod.Add(new Swimmer
            {
                material = material, behind = behind, scale = scale, beside = beside, wide = wide, turn = turn,
                seed = pod.Count * 3.7f, phase = pod.Count * 1.9f
            });
            Attach("Whale", mesh, material);
        }

        static Vector3 Curve(Vector3 a, Vector3 b, Vector3 c, Vector3 d, float t) =>
            .5f * (2 * b + (c - a) * t + (2 * a - 5 * b + 4 * c - d) * (t * t) + (3 * b - a - 3 * c + d) * (t * t * t));

        /// <summary>The lap resampled at even spacing, so distance along it can be indexed directly.</summary>
        static Vector3[] Course(out float length)
        {
            var fine = new List<Vector3>();
            int n = Lap.Length;
            for (int i = 0; i < n; i++)
            for (int k = 0; k < 40; k++)
                fine.Add(Curve(Lap[(i + n - 1) % n], Lap[i], Lap[(i + 1) % n], Lap[(i + 2) % n], k / 40f));
            fine.Add(fine[0]);
            length = 0;
            for (int i = 1; i < fine.Count; i++) length += Vector3.Distance(fine[i - 1], fine[i]);
            var even = new Vector3[512];
            float walked = 0;
            for (int i = 1, k = 0; i < fine.Count && k < even.Length; i++)
            {
                float piece = Vector3.Distance(fine[i - 1], fine[i]);
                while (k < even.Length && k * length / even.Length <= walked + piece)
                {
                    even[k] = Vector3.Lerp(fine[i - 1], fine[i], (k * length / even.Length - walked) / Mathf.Max(1e-5f, piece));
                    k++;
                }
                walked += piece;
            }
            return even;
        }

        Vector3 At(float distance)
        {
            float x = Mathf.Repeat(distance / lap, 1) * course.Length;
            int i = (int)x % course.Length;
            return Vector3.Lerp(course[i], course[(i + 1) % course.Length], x - (int)x);
        }

        /// <summary>Adjusts speed so a lap closes as the next chorus lands, if a natural pace allows it.</summary>
        float Pace(float seconds)
        {
            if (seconds > 200 || seconds < .05f) return Cruise;
            // Overhead means mid-body, not snout.
            float left = Mathf.Repeat(BodyLength * .3f - travelled, lap), best = Cruise, error = float.MaxValue;
            for (int laps = 0; laps < 5; laps++, left += lap)
            {
                float need = left / seconds, off = Mathf.Abs(Mathf.Log(Mathf.Max(.01f, need / Cruise)));
                if (off < error) { error = off; best = need; }
            }
            return best > Cruise * .5f && best < Cruise * 2.1f ? best : Cruise;
        }

        public override void Restart()
        {
            placed = placedOnChorus = false;
            speed = Cruise;
        }

        public override void Tick(in MusicFrame frame, MusicDirector director, float time)
        {
            if (frame.playing && (!placed || (!placedOnChorus && time < 2.5f && director.NextChorus < 90)))
            {
                float ahead = director.NextChorus;
                placedOnChorus = ahead < 90;
                travelled = placedOnChorus ? BodyLength * .3f - ahead * Cruise : lap * .5f;
                placed = true;
            }
            speed += (Pace(director.NextChorus) - speed) * (1 - Mathf.Exp(-frame.dt * 2));
            if (frame.playing) travelled += speed * frame.dt;
            float voiceTarget = Mathf.Max(director.Chorus, .25f);
            if (frame.moment.Valid)
                voiceTarget = Mathf.Clamp01(Mathf.Max(director.Chorus * (.72f + .28f * frame.moment.Sample.Vocal), .18f + .45f * frame.moment.Sample.Vocal));
            voice += (voiceTarget - voice) * (1 - Mathf.Exp(-frame.dt * 1.8f));

            Color.RGBToHSV(frame.c, out float hue, out float saturation, out _);
            float chordShift = (director.ChordHue - 0.5f) * 0.14f;
            var tinted = Color.HSVToRGB(Mathf.Repeat(hue + chordShift, 1f), Mathf.Min(.8f, saturation), 1).linear;
            var deep = Color.Lerp(new Color(.0015f, .017f, .05f), tinted * .032f, .3f + .16f * director.Chorus);
            var moon = Color.Lerp(new Color(.3f, .72f, 1), tinted, .3f + .22f * director.Chorus);
            var glow = Color.Lerp(new Color(.1f, .95f, .85f), tinted, .3f + .22f * director.Chorus);

            foreach (var swimmer in pod)
            {
                if (frame.playing) swimmer.phase += frame.dt * 1.25f * (speed / Cruise) / Mathf.Sqrt(swimmer.scale);
                var turn = Quaternion.Euler(0, swimmer.turn, 0);
                for (int i = 0; i < SpinePoints; i++)
                {
                    float s = travelled - swimmer.behind - i * BodyLength * swimmer.scale / (SpinePoints - 1) / swimmer.wide;
                    var here = At(s);
                    // Close ranks through the bends. Full spacing there would fold the inner whales over.
                    float off = Mathf.Abs(Mathf.Repeat(s + lap * .5f, lap) - lap * .5f) / 24;
                    float spread = swimmer.scale < .5f ? 1 : Mathf.Lerp(.45f, 1, Mathf.Exp(-off * off));
                    var right = Vector3.Cross(Vector3.up, At(s + .8f) - At(s - .8f)).normalized;
                    here = turn * (here * swimmer.wide + (right * swimmer.beside.x + Vector3.up * swimmer.beside.y) * spread);
                    swimmer.spine[i] = here;
                }
                swimmer.material.SetVectorArray(Spine, swimmer.spine);
                swimmer.material.SetVector(Body, new Vector4(swimmer.phase, voice, swimmer.scale, swimmer.seed));
            }

            Stir(frame);
            foreach (var material in new[] { plankton, words, farewell }) material.SetVectorArray(Spine, pod[0].spine);
            plankton.SetVectorArray(Wake, wake);
            foreach (var material in materials)
            {
                material.SetVector(Deep, deep);
                material.SetVector(Moon, moon);
                material.SetVector(Glow, glow);
            }
        }

        /// <summary>Hands leave a glowing trail that lingers for a second or two.</summary>
        void Stir(in MusicFrame frame)
        {
            float fade = Mathf.Exp(-frame.dt * 1.5f);
            for (int i = 0; i < WakePoints; i++) wake[i].w *= fade;
            wakeClock += frame.dt;
            if (wakeClock < .07f) return;
            wakeClock = 0;
            wake[wakeNext] = frame.leftHand;
            wake[wakeNext + 1] = frame.rightHand;
            wakeNext = (wakeNext + 2) % WakePoints;
        }

        public override void Release()
        {
            base.Release();
            foreach (var material in materials) Discard(material);
            foreach (var mesh in meshes) Discard(mesh);
        }
    }
}
