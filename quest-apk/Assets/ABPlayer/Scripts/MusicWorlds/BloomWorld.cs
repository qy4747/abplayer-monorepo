using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    // The planting is static. Root coordinates go to the GPU so both eyes see
    // the same bend, opening angle and wind front.
    internal sealed class BloomWorld : MusicWorld
    {
        static readonly int Score = Shader.PropertyToID("_BloomScore");
        static readonly int Verse = Shader.PropertyToID("_BloomVerse");
        static readonly int Weather = Shader.PropertyToID("_BloomWeather");
        readonly BloomScore score = new();
        Material sky, plants, drift, words, exit, bark, shower;
        Mesh dome, petals, letter, cherry, loose;
        Mesh[] meadow;
        MeshRenderer skyRenderer, arriving, departing, tree, shedding;
        MeshRenderer[] plots;
        Texture2D weather;
        int current = -2, former = -2;

        protected override void Build()
        {
            sky = Load("BloomSky");
            plants = Load("BloomField");
            drift = Load("BloomPetals");
            words = Load("BloomPetals");
            exit = Load("BloomPetals");
            bark = Load("BloomCherry");
            shower = Load("BloomPetals");
            words.SetFloat("_Role", 1);
            exit.SetFloat("_Role", 2);
            shower.SetFloat("_Role", 3);
            weather = WeatherMap();
            sky.SetTexture(Weather, weather);
            plants.SetTexture(Weather, weather);
            bark.SetTexture(Weather, weather);
            skyRenderer = Attach("Daybreak", dome = Shell(115), sky).GetComponent<MeshRenderer>();
            meadow = new Garden().Plant();
            plots = new MeshRenderer[meadow.Length];
            for (int i=0; i<meadow.Length; i++)
                plots[i] = Attach(i==0 ? "Meadow" : "Field " + i, meadow[i], plants).GetComponent<MeshRenderer>();

            var random = new System.Random(6301);
            float Next() => (float)random.NextDouble();
            Vector4 Seed() => new(Next(), Next(), Next(), Next());
            petals = Points(1900, i => (new Vector3(Next(), Next(), Next()), Seed()));
            Attach("Pollen and petals", petals, drift);
            var sakura = new CherryTree();
            tree = Attach("Flowering cherry", cherry = sakura.Grow(), bark).GetComponent<MeshRenderer>();
            const int width = 300, height = 80;
            letter = Points(width * height, i =>
            {
                var uv = new Vector3((i % width + .28f + .44f*Next()) / width,
                    (i / width + .28f + .44f*Next()) / height, 0);
                var seed = Seed();
                // Reuse the unused Z and two random channels for the supporting twig.
                if (seed.w < .27f - .19f*uv.x)
                {
                    var p = sakura.PickSunlitFlower();
                    uv.z = p.x;
                    seed.z = p.y;
                    seed.w = p.z;
                }
                return (uv, seed);
            });
            arriving = Attach("Germinate", letter, words).GetComponent<MeshRenderer>();
            departing = Attach("Scatter", letter, exit).GetComponent<MeshRenderer>();
            loose = Points(5100, i => (sakura.PickFlower(), Seed()));
            shedding = Attach("Cherry petals", loose, shower).GetComponent<MeshRenderer>();
        }

        public override void Restart()
        {
            score.Reset();
            current = former = -2;
        }

        public override void Tick(in MusicFrame f, MusicDirector director, float time)
        {
            if (skyRenderer.enabled == f.passthrough)
            {
                skyRenderer.enabled = tree.enabled = shedding.enabled = !f.passthrough;
                for (int i=1; i<plots.Length; i++) plots[i].enabled = !f.passthrough;
            }
            arriving.enabled = f.hasLine;
            departing.enabled = f.hasDepartingLine;
            long clockMs = f.AudiblePositionMs;
            score.Step(director, clockMs, f.bass, f.beat, f.playing ? f.dt : 0);
            if (f.lineIndex != current)
            {
                former = current;
                current = f.lineIndex;
            }
            // Position-based sprouting also works when entering halfway through a song.
            float growth = Mathf.SmoothStep(0, 1, clockMs / 7200f);
            var wave = new Vector4(score.Before, score.Open, score.WaveAge, score.Anticipation);
            var line = new Vector4(Mathf.Max(0,current), Mathf.Max(0,former), growth, score.Strength);
            Set(sky); Set(plants); Set(drift); Set(words); Set(exit);
            Set(bark); Set(shower);
            void Set(Material material)
            {
                material.SetVector(Score, wave);
                material.SetVector(Verse, line);
            }
        }

        public override void Release()
        {
            base.Release();
            foreach (var plot in meadow) Discard(plot);
            foreach (var item in new Object[] { sky, plants, drift, words, exit, dome, petals, letter,
                weather, bark, shower, cherry, loose })
                Discard(item);
        }

        // Tileable turbulence for sunlit cloud edges, distant meadows and mountain ridges.
        static Texture2D WeatherMap()
        {
            const int n = 256;
            var texture = new Texture2D(n, n, TextureFormat.RGBA32, true, true)
            {
                name = "Highland weather", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear
            };
            var colors = new Color32[n*n];
            var rng = new System.Random(778);
            var noise = new float[n*n];
            float At(int x, int y) => noise[(x & (n-1)) + (y & (n-1))*n];
            float Cloud(int x, int y, int period)
            {
                int a = (x/period)*period, b = (y/period)*period;
                float u = Mathf.SmoothStep(0,1,(x-a)/(float)period);
                float v = Mathf.SmoothStep(0,1,(y-b)/(float)period);
                return Mathf.Lerp(Mathf.Lerp(At(a,b),At(a+period,b),u),Mathf.Lerp(At(a,b+period),At(a+period,b+period),u),v);
            }
            for (int i=0; i<noise.Length; i++) noise[i] = (float)rng.NextDouble();
            for (int y=0; y<n; y++)
            for (int x=0; x<n; x++)
            {
                float a = Cloud(x,y,32), b = Cloud(x,y,16), c = Cloud(x,y,8);
                float d = Cloud(x,y,4), e = Cloud(x,y,2);
                colors[x+y*n] = new Color(.44f*a+.26f*b+.15f*c+.09f*d+.06f*e,
                    .5f*c+.3f*d+.2f*e, noise[x+y*n], a);
            }
            texture.SetPixels32(colors);
            texture.Apply(true,true);
            return texture;
        }

        sealed class Garden
        {
            const float Tau = Mathf.PI*2;
            readonly System.Random rng = new(7019);
            // A near bed and eight wedges keep 16-bit indices. Unity can cull wedges
            // behind the listener before running the articulation shader.
            sealed class Plot
            {
                public readonly List<Vector3> roots = new(37000);
                public readonly List<Vector4> plants = new(37000), corners = new(37000);
                public readonly List<int> indices = new(112000);

                public Mesh Upload()
                {
                    var mesh = new Mesh { name = "Wildflowers", indexFormat = IndexFormat.UInt16 };
                    mesh.SetVertices(roots);
                    mesh.SetUVs(0,plants);
                    mesh.SetUVs(1,corners);
                    mesh.SetTriangles(indices,0,true);
                    var bounds = mesh.bounds;
                    bounds.Expand(new Vector3(2.4f, 4.8f, 2.4f));
                    mesh.bounds = bounds;
                    mesh.UploadMeshData(true);
                    return mesh;
                }
            }
            readonly Plot[] plots = new Plot[9];
            Plot plot;
            Vector3 root;
            Vector4 plant;
            float R() => (float)rng.NextDouble();

            static Vector3 Soil(float x, float z)
            {
                float d = Mathf.Sqrt(x*x+z*z);
                float swell = .7f*Mathf.Sin(.19f*x+.14f*z)+.46f*Mathf.Cos(.31f*x-.17f*z)
                    + .24f*Mathf.Sin(.46f*z+.11f*x);
                float h = -1.55f + .11f*Mathf.Sin(.84f*x+.55f*z) +
                    Mathf.Min(1.68f,d*.064f)*swell + Mathf.Min(1.32f,d*.04f);
                return new Vector3(x, h, z);
            }

            int Vertex(float x, float y, float angle, int part)
            {
                int i = plot.roots.Count;
                plot.roots.Add(root);
                plot.plants.Add(plant);
                plot.corners.Add(new Vector4(x,y,angle,part));
                return i;
            }
            void Triangle(int a, int b, int c)
            {
                plot.indices.Add(a); plot.indices.Add(b); plot.indices.Add(c);
            }
            void Quad(int v, int stride=2)
            {
                Triangle(v,v+1,v+stride);
                Triangle(v+1,v+stride+1,v+stride);
            }
            void Strip(int part, float a, int steps)
            {
                for (int j=0; j<=steps; j++)
                {
                    float t = (float)j/steps;
                    int v = Vertex(-1,t,a,part);
                    Vertex(1,t,a,part);
                    if (j>0) Quad(v-2);
                }
            }

            void Scatter(float from, float to)
            {
                float r = Mathf.Sqrt(Mathf.Lerp(from*from,to*to,R())), a = Tau*R();
                plot = plots[r < 3.3f ? 0 : 1 + Mathf.Min(7,(int)(a*8/Tau))];
                root = Soil(r*Mathf.Cos(a),r*Mathf.Sin(a));
                float clump = Mathf.PerlinNoise(10+root.x*.36f, 10+root.z*.36f);
                float sun = Mathf.PerlinNoise(43+root.x*.19f, 36+root.z*.26f);
                plant = new Vector4(R(), .48f+.47f*R()+clump*.54f,
                    Mathf.Clamp01(clump*.82f + .33f*R()-.08f), sun);
            }

            void Land()
            {
                plant = Vector4.zero;
                const int sides = 96, rings = 54;
                for (int j=0; j<=rings; j++)
                for (int i=0; i<=sides; i++)
                {
                    float r = 80f*j*j/(rings*rings), a = Tau*i/sides;
                    root = Soil(r*Mathf.Cos(a), r*Mathf.Sin(a));
                    int v = Vertex(0,0,0,0);
                    if (j>0 && i>0) Quad(v-sides-2, sides+1);
                }
            }

            // Preserve the low part of the sun seed. The next two bits select a
            // silhouette, clustered by the same slow noise as the rest of the meadow.
            int Variety()
            {
                float patch = plant.w*.55f + plant.x*.45f;
                int species = patch < .405f ? 1 : patch > .59f ? 2 : 0;
                plant.w += 2 * species;
                return species;
            }

            void Flower(bool detailed)
            {
                int species = Variety();
                float a = R()*Tau;
                Strip(2,a,detailed ? 4 : 2);
                Strip(3,a,detailed ? 2 : 1);
                if (detailed) Strip(3,a+3.8f,2);
                // Cosmos, oxeye daisies and poppies differ even in silhouette.
                int count = species == 1 ? (detailed ? 16 : 12) : species == 2 ? 6 : (detailed ? 9 : 7);
                for (int j=0; j<count; j++)
                {
                    float angle = a+(j+.14f*R())*Tau/count;
                    if (!detailed) { Strip(4,angle,2); continue; }
                    if (species == 1) { Strip(4,angle,5); continue; }
                    // A three-wide cross section gives each petal a real central fold.
                    for (int k=0; k<=4; k++)
                    for (int w=-1; w<=1; w++)
                    {
                        int v = Vertex(w,.25f*k,angle,4);
                        if (w<1 && k>0) Quad(v-3,3);
                    }
                }
                Strip(5,0,1);
            }

            public Mesh[] Plant()
            {
                for (int i=0; i<plots.Length; i++) plots[i] = new Plot();
                plot = plots[0];
                Land();
                for (int i=0; i<22900; i++)
                {
                    bool near = i < 12000;
                    Scatter(.12f, near ? 6.9f : 20f);
                    float a = Tau*R();
                    int v = Vertex(-1,0,a,1);
                    Vertex(1,0,a,1);
                    if (near)
                    {
                        Vertex(-1,.61f,a,1);
                        Vertex(1,.61f,a,1);
                        Quad(v);
                        v += 2;
                    }
                    Vertex(0,1,a,1);
                    Triangle(v,v+1,v+2);
                }
                for (int i=0; i<350; i++)
                {
                    Scatter(.77f,4.65f);
                    Flower(true);
                }
                for (int i=0; i<1050; i++)
                {
                    Scatter(4.6f,10.5f);
                    Flower(false);
                }
                for (int i=0; i<4600; i++)
                {
                    Scatter(9.8f,35f);
                    Variety();
                    Strip(2,0,1);
                    Strip(6,0,1);
                }
                // Taller seed heads catch rim light in the gaps between corollas.
                for (int i=0; i<1300; i++)
                {
                    Scatter(.6f,12f);
                    bool lupin = plant.z + .55f*plant.x > .83f;
                    if (lupin) plant.w += 6;
                    Strip(2,0,1);
                    if (!lupin) Strip(7,0,1);
                    else for (int j=0; j<10; j++) Strip(8,j/9f,1);
                }
                var result = new Mesh[plots.Length];
                for (int i=0; i<plots.Length; i++) result[i]=plots[i].Upload();
                return result;
            }
        }
    }
}
