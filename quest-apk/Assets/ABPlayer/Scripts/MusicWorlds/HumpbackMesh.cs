using System;
using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// A humpback lofted from measured proportions, in metres, swimming towards +Z with its snout at the
    /// origin. UV0 is (part, distance along the part): 0 body, 1 flipper, 2 fluke.
    /// </summary>
    internal static class HumpbackMesh
    {
        static readonly float[] Stations = { 0, .015f, .05f, .12f, .2f, .3f, .4f, .5f, .6f, .7f, .8f, .9f, 1 };
        static readonly float[] Half = { .03f, .24f, .5f, .84f, 1.12f, 1.36f, 1.42f, 1.32f, 1.08f, .78f, .5f, .3f, .15f };
        static readonly float[] Back = { .02f, .1f, .2f, .4f, .66f, .92f, 1.04f, 1.02f, .92f, .74f, .54f, .38f, .22f };
        static readonly float[] Belly = { .02f, .22f, .48f, .9f, 1.24f, 1.4f, 1.32f, 1.14f, .92f, .7f, .52f, .37f, .22f };

        /// <summary>Monotone cubic through the stations. Plain splines overshoot into dents.</summary>
        static float Profile(float[] values, float u)
        {
            int i = 0;
            while (i < Stations.Length - 2 && u > Stations[i + 1]) i++;
            float Rise(int k) => (values[k + 1] - values[k]) / (Stations[k + 1] - Stations[k]);
            float Slope(int k)
            {
                if (k == 0) return Rise(0);
                if (k == values.Length - 1) return Rise(k - 1);
                float before = Rise(k - 1), after = Rise(k);
                return before * after <= 0 ? 0 : 2 * before * after / (before + after);
            }
            float width = Stations[i + 1] - Stations[i], t = Mathf.Clamp01((u - Stations[i]) / width);
            float t2 = t * t, t3 = t2 * t;
            return values[i] * (2 * t3 - 3 * t2 + 1) + Slope(i) * width * (t3 - 2 * t2 + t) +
                values[i + 1] * (3 * t2 - 2 * t3) + Slope(i + 1) * width * (t3 - t2);
        }

        static Vector3 Torso(float a, float b)
        {
            const float length = 13.7f;
            // More rings near the snout, where the outline turns fastest.
            float u = b * (.35f + .65f * b), angle = a * Mathf.PI * 2;
            float c = Mathf.Cos(angle), s = Mathf.Sin(angle);
            float x = Profile(Half, u) * Mathf.Sign(c) * Mathf.Pow(Mathf.Abs(c), .88f);
            float y = s * Profile(s > 0 ? Back : Belly, u);
            if (s > 0)
            {
                float fin = (u - .655f) / (u < .655f ? .05f : .022f);
                y += .42f * Mathf.Exp(-fin * fin) * Mathf.Pow(s, 30);
            }
            // The rostrum is flat and the head hangs slightly.
            y -= .16f * Mathf.Exp(-u * 14);
            return new Vector3(x, y, -u * length);
        }

        static Vector3 Flipper(float side, float a, float s)
        {
            var span = new Vector3(side * .74f, -.36f, -.57f).normalized;
            var flat = Vector3.ProjectOnPlane(new Vector3(side * .3f, 1, 0), span).normalized;
            var chord = Vector3.Cross(flat, span);
            if (chord.z < 0) chord = -chord;
            float round = a * Mathf.PI * 2, c = Mathf.Cos(round);
            float width = Mathf.Lerp(.58f, .3f, s) * Mathf.Sqrt(Mathf.Max(0, 1 - Mathf.Pow(s, 7))) * Mathf.Lerp(.72f, 1, Mathf.Clamp01(s * 5));
            // Humpbacks carry a row of knuckles along the leading edge.
            if (c > 0) width *= 1 + .1f * Mathf.Sin(s * 44) * Mathf.Clamp01(s * 4);
            var root = new Vector3(side * .98f, -.72f, -3.95f);
            return root + span * (s * 4.5f) + chord * (c * width) + flat * (Mathf.Sin(round) * .15f * (1 - .8f * s)) +
                Vector3.back * (s * s * .8f);
        }

        static Vector3 Fluke(float side, float a, float s)
        {
            float lead = .05f + 1.3f * Mathf.Pow(s, 1.45f);
            float trail = 1 + .35f * Mathf.Pow(s, .8f) + .2f * Mathf.Sin(s * Mathf.PI);
            float round = a * Mathf.PI * 2, blend = Mathf.Cos(round) * .5f + .5f;
            return new Vector3(side * s * 2.35f, Mathf.Sin(round) * .11f * (1 - .85f * s) + .16f * s * s,
                -13.35f - Mathf.Lerp(trail, lead, blend));
        }

        public static Mesh Build()
        {
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var parts = new List<Vector2>();
            var triangles = new List<int>();
            void Skin(Func<float, float, Vector3> shape, int around, int along, float part)
            {
                int first = vertices.Count;
                // Which way the loop winds depends on the side of the body, so ask the shape itself.
                Vector3 middle = Vector3.zero;
                for (int i = 0; i < 16; i++) middle += shape(i / 16f, .5f) / 16;
                Vector3 Normal(float a, float b) =>
                    Vector3.Cross(shape(a, b + .002f) - shape(a, b - .002f), shape(a + .004f, b) - shape(a - .004f, b)).normalized;
                bool flip = Vector3.Dot(Normal(.25f, .5f), shape(.25f, .5f) - middle) < 0;
                for (int j = 0; j <= along; j++)
                for (int i = 0; i <= around; i++)
                {
                    float a = i / (float)around, b = Mathf.Clamp(j / (float)along, .002f, .998f);
                    vertices.Add(shape(a, b));
                    normals.Add(flip ? -Normal(a, b) : Normal(a, b));
                    parts.Add(new Vector2(part, b));
                }
                for (int j = 0; j < along; j++)
                for (int i = 0; i < around; i++)
                {
                    int k = first + j * (around + 1) + i, up = k + around + 1;
                    triangles.AddRange(flip ? new[] { k, k + 1, up, k + 1, up + 1, up } : new[] { k, up, k + 1, k + 1, up, up + 1 });
                }
            }
            Skin(Torso, 72, 150, 0);
            for (int side = -1; side <= 1; side += 2)
            {
                float s = side;
                Skin((a, b) => Flipper(s, a, b), 20, 72, 1);
                Skin((a, b) => Fluke(s, a, b), 20, 36, 2);
            }
            var mesh = new Mesh { name = "Humpback" };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetUVs(0, parts);
            mesh.SetTriangles(triangles, 0);
            return mesh;
        }
    }
}
