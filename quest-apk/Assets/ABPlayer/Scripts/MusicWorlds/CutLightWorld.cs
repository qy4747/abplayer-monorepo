using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// A dark hall with the lyric cut clean through its far wall. Two lamps move behind the wall and
    /// the only light in the room is what gets through the strokes: across the floor, up the columns
    /// and through the air around the listener.
    /// </summary>
    internal sealed class CutLightWorld : MusicWorld
    {
        const float Wall = 12.5f, PlateWidth = 20, PlateHeight = PlateWidth / 4, PlateY = 2.35f, Floor = -1.62f;

        static readonly int LampA = Shader.PropertyToID("_LampA");
        static readonly int LampB = Shader.PropertyToID("_LampB");
        static readonly int Plane = Shader.PropertyToID("_Plane");
        static readonly int Eye = Shader.PropertyToID("_Eye");
        static readonly int Mask = Shader.PropertyToID("_Mask");
        static readonly int ShaftsL = Shader.PropertyToID("_ShaftsL");
        static readonly int ShaftsR = Shader.PropertyToID("_ShaftsR");

        Material stone, motes, cut, march;
        Mesh hall, specks;
        RenderTexture mask, left, right;
        float swing, push;

        protected override void Build()
        {
            stone = Load("CutLightHall");
            motes = Load("CutLightMotes");
            cut = Load("CutLightMask");
            march = Load("CutLightShafts");
            mask = Target(1024, 256, RenderTextureFormat.R8, true);
            left = Target(768, 224, RenderTextureFormat.RGHalf, false);
            right = Target(768, 224, RenderTextureFormat.RGHalf, false);
            hall = Hall();
            Attach("Hall", hall, stone);
            var random = new System.Random(31);
            float Next() => (float)random.NextDouble();
            specks = Points(9000, _ => (new Vector3(Next(), Next(), Next()), new Vector4(Next(), Next(), Next(), Next())));
            Attach("Dust in the light", specks, motes);
            foreach (var material in new[] { stone, motes })
            {
                material.SetTexture(Mask, mask);
                material.SetTexture(ShaftsL, left);
                material.SetTexture(ShaftsR, right);
            }
            march.SetTexture(Mask, mask);
        }

        static RenderTexture Target(int width, int height, RenderTextureFormat format, bool mips) =>
            new(width, height, 0, format, RenderTextureReadWrite.Linear)
            {
                useMipMap = mips, autoGenerateMips = mips, hideFlags = HideFlags.HideAndDontSave,
                filterMode = mips ? FilterMode.Trilinear : FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp
            };

        static Mesh Hall()
        {
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var triangles = new List<int>();
            void Face(Vector3 origin, Vector3 u, Vector3 v)
            {
                int k = vertices.Count;
                var n = Vector3.Cross(u, v).normalized;
                vertices.AddRange(new[] { origin, origin + u, origin + u + v, origin + v });
                for (int i = 0; i < 4; i++) normals.Add(n);
                triangles.AddRange(new[] { k, k + 1, k + 2, k, k + 2, k + 3 });
            }
            const float half = 15, back = -24, top = 17;
            Face(new Vector3(-half, Floor, Wall), new Vector3(0, top - Floor, 0), new Vector3(half * 2, 0, 0));
            Face(new Vector3(-half, Floor, back), new Vector3(0, 0, Wall - back), new Vector3(half * 2, 0, 0));
            Face(new Vector3(-half, top, back), new Vector3(half * 2, 0, 0), new Vector3(0, 0, Wall - back));
            Face(new Vector3(-half, Floor, back), new Vector3(0, top - Floor, 0), new Vector3(0, 0, Wall - back));
            Face(new Vector3(half, Floor, back), new Vector3(0, 0, Wall - back), new Vector3(0, top - Floor, 0));
            Face(new Vector3(half, Floor, back), new Vector3(0, top - Floor, 0), new Vector3(-half * 2, 0, 0));
            for (int side = -1; side <= 1; side += 2)
            for (int i = 0; i < 6; i++)
            {
                // Free-standing slabs, turned slightly towards the wall so they catch whole words.
                float x = side * (i == 0 ? 9.4f : 7.8f + .25f * (i % 2)), z = Wall - 3.6f - i * 5.2f;
                var turn = Quaternion.Euler(0, side * 14, 0);
                Vector3 u = turn * new Vector3(.42f, 0, 0), w = turn * new Vector3(0, 0, 1.15f), h = new(0, top - Floor, 0);
                var c = new Vector3(x, Floor, z);
                Face(c - u - w, h, u * 2);
                Face(c + u + w, h, u * -2);
                Face(c - u + w, h, w * -2);
                Face(c + u - w, h, w * 2);
            }
            var mesh = new Mesh { name = "Hall" };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetTriangles(triangles, 0);
            return Finish(mesh);
        }

        public override void Tick(in MusicFrame frame, MusicDirector director, float time)
        {
            float chorus = director.Chorus, build = director.Build;
            float energyDrive = frame.moment.Valid ? Mathf.Lerp(chorus, frame.moment.Sample.Energy, 0.35f) : chorus;
            float beatKick = Mathf.Clamp01(director.Kick * 0.45f + frame.beat * 0.25f);
            float melodyLift = (director.Melody - 0.5f) * 1.15f;
            swing += frame.dt * Mathf.Lerp(.17f, .34f, energyDrive);
            float target = Mathf.Clamp01(chorus - build);
            push += (target - push) * (1 - Mathf.Exp(-frame.dt * (target > push ? 2.6f : .65f)));
            // Pressed against the wall a lamp throws a wide fan. Far behind it, near-parallel blades.
            float depth = Mathf.Max(4.2f, Mathf.Lerp(Mathf.Lerp(11, 24, build), 4.8f, push) - beatKick * 0.95f);
            float reach = depth * Mathf.Lerp(.42f, .60f, push);
            var a = new Vector3(Mathf.Sin(swing * 1.31f) * reach, PlateY + 1.05f + melodyLift + Mathf.Sin(swing * .83f) * reach * .34f, Wall + depth);
            float split = Mathf.Lerp(1.1f, 2.0f, push) * depth * .11f * (1f + director.Snare * 0.22f);
            var b = a + new Vector3(split * Mathf.Cos(swing * .7f), split * .34f * Mathf.Sin(swing * 1.1f) - melodyLift * 0.25f, .3f - director.Snare * 0.35f);
            var plane = new Vector4(Wall, PlateY, PlateWidth * .5f, PlateHeight * .5f);

            foreach (var material in new[] { stone, motes, march })
            {
                material.SetVector(LampA, new Vector4(a.x, a.y, a.z, push));
                material.SetVector(LampB, new Vector4(b.x, b.y, b.z, frame.passthrough ? 1 : 0));
                material.SetVector(Plane, plane);
            }
            Graphics.Blit(null, mask, cut);
            Integrate(left, frame.leftEye);
            Integrate(right, frame.rightEye);
        }

        void Integrate(RenderTexture target, Vector3 eye)
        {
            march.SetVector(Eye, eye);
            Graphics.Blit(null, target, march);
        }

        public override void Release()
        {
            base.Release();
            foreach (var item in new Object[] { stone, motes, cut, march, hall, specks }) Discard(item);
            foreach (var texture in new[] { mask, left, right })
            {
                texture.Release();
                Discard(texture);
            }
        }
    }
}
