using UnityEngine;

namespace ABPlayer
{
    public sealed partial class LoungeMusicStage
    {
        Transform rainRoot;
        Material rainMaterial;
        Mesh rainMesh;

        void EnsureRain()
        {
            if (rainRoot) return;
            // A single stereo draw. Each butterfly has two independent hinged wings.
            const int flies = 164, drops = 1800, rows = 56, cols = 116, reeds = 56;
            const int count = flies * 2 + drops + rows * cols + reeds * 2;
            var verts = new Vector3[count * 4];
            var uv = new Vector2[count * 4];
            var kind = new Vector2[count * 4];
            var tris = new int[count * 6];
            var rng = new System.Random(441);
            Vector3 Seed() => new Vector3((float)rng.NextDouble(), (float)rng.NextDouble(), (float)rng.NextDouble());
            int index = 0;
            void Quad(Vector3 seed, float mode, float sign)
            {
                int v = index * 4, k = index++ * 6;
                for (int j = 0; j < 4; j++)
                {
                    verts[v+j] = seed;
                    kind[v+j] = new Vector2(mode, sign);
                }
                uv[v] = Vector2.zero; uv[v+1] = Vector2.right; uv[v+2] = Vector2.one; uv[v+3] = Vector2.up;
                tris[k] = tris[k+3] = v; tris[k+1] = v+1; tris[k+2] = tris[k+4] = v+2; tris[k+5] = v+3;
            }
            for (int y = 0; y < rows; y++)
            for (int x = 0; x < cols; x++)
                Quad(new Vector3(x / (float)cols, y / (float)rows, (float)rng.NextDouble()), 0, 0);
            for (int i = 0; i < drops; i++) Quad(Seed(), 1, 0);
            // Spectrum reeds: one light column and one sliding drop per reed, evenly spaced.
            for (int i = 0; i < reeds; i++)
            {
                var seed = new Vector3((i + .5f) / reeds, 0, 0);
                Quad(seed, 3, 0);
                Quad(seed, 3, 1);
            }
            for (int i = 0; i < flies; i++)
            {
                var seed = Seed();
                Quad(seed, 2, -1);
                Quad(seed, 2, 1);
            }
            rainMesh = new Mesh { name = "Rain, ripples and butterflies", vertices = verts, uv = uv, uv2 = kind,
                triangles = tris, bounds = new Bounds(Vector3.zero, Vector3.one * 26) };
            rainMesh.UploadMeshData(true);
            rainMaterial = new Material(LoadStageShader("ABPlayerRain", "Hidden/ABPlayer/Rain"));
            rainMaterial.SetTexture(PropSpectrumTex, spectrumTex);
            rainRoot = Attach(performanceRoot, "Butterfly Rain", rainMesh, rainMaterial);
        }
    }
}
