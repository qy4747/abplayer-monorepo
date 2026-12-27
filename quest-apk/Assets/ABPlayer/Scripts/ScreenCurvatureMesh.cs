using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Generates dynamic concave hemicylinder meshes matching Meta OVROverlay Cylinder geometry
    /// for EnvironmentScreenHole, Unity Mesh video fallback, fixed curved venue panels, and GlowingMesh.
    /// </summary>
    public static class ScreenCurvatureMesh
    {
        static readonly List<float> GlowSamples = new(64);

        /// <summary>
        /// Builds a flat quad or concave cylinder with the requested world-space width and height
        /// after scaling by <paramref name="lossyScale"/>.
        /// </summary>
        public static void BuildCurvedQuad(
            Mesh mesh,
            float arcWidthWorld,
            float heightWorld,
            float radiusWorld,
            Vector3 lossyScale,
            int maxColumns = 48)
        {
            if (!mesh) return;

            float sx = Mathf.Abs(lossyScale.x) > 1e-4f ? lossyScale.x : arcWidthWorld;
            float sy = Mathf.Abs(lossyScale.y) > 1e-4f ? lossyScale.y : heightWorld;
            bool validSize = arcWidthWorld > 1e-4f && heightWorld > 1e-4f;
            if (radiusWorld <= 0f || !validSize)
            {
                // The depth quad covers only the opaque interior, even when its transform spans the full screen.
                float hx = validSize ? 0.5f * arcWidthWorld / Mathf.Abs(sx) : 0.5f;
                float hy = validSize ? 0.5f * heightWorld / Mathf.Abs(sy) : 0.5f;
                mesh.Clear(false);
                mesh.vertices = new[]
                {
                    new Vector3(-hx, -hy, 0f),
                    new Vector3(-hx,  hy, 0f),
                    new Vector3( hx,  hy, 0f),
                    new Vector3( hx, -hy, 0f),
                };
                mesh.normals = new[]
                {
                    Vector3.back, Vector3.back, Vector3.back, Vector3.back
                };
                mesh.uv = new[]
                {
                    new Vector2(0f, 0f),
                    new Vector2(0f, 1f),
                    new Vector2(1f, 1f),
                    new Vector2(1f, 0f),
                };
                mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
                mesh.RecalculateBounds();
                return;
            }

            float sz = Mathf.Abs(lossyScale.z) > 1e-4f ? lossyScale.z : 1f;

            // Clamp effective arc angle strictly below 176 deg even for heavily padded halo meshes.
            float effectiveR = Mathf.Max(radiusWorld, arcWidthWorld / (176f * Mathf.Deg2Rad));
            float arcAngle = arcWidthWorld / effectiveR;
            int cols = Mathf.Clamp(Mathf.CeilToInt(arcAngle * Mathf.Rad2Deg * 0.85f), 12, Mathf.Max(12, maxColumns));

            int vertCount = (cols + 1) * 2;
            var verts = new Vector3[vertCount];
            var norms = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var tris = new int[cols * 6];

            float invSx = 1f / sx;
            float halfY = 0.5f * heightWorld / sy;
            float invSz = 1f / sz;

            for (int c = 0; c <= cols; c++)
            {
                float u = c / (float)cols;
                float arcX = (u - 0.5f) * arcWidthWorld;
                float theta = arcX / effectiveR;
                float sinT = Mathf.Sin(theta);
                float cosT = Mathf.Cos(theta);

                float lx = effectiveR * sinT * invSx;
                float lz = effectiveR * (cosT - 1f) * invSz;
                var n = new Vector3(-sinT, 0f, -cosT).normalized;

                int b = c * 2;
                int t = b + 1;
                verts[b] = new Vector3(lx, -halfY, lz);
                verts[t] = new Vector3(lx,  halfY, lz);
                norms[b] = n;
                norms[t] = n;
                uvs[b] = new Vector2(u, 0f);
                uvs[t] = new Vector2(u, 1f);

                if (c < cols)
                {
                    int ti = c * 6;
                    tris[ti]     = b;
                    tris[ti + 1] = t;
                    tris[ti + 2] = t + 2;
                    tris[ti + 3] = b;
                    tris[ti + 4] = t + 2;
                    tris[ti + 5] = b + 2;
                }
            }

            mesh.Clear(false);
            mesh.vertices = verts;
            mesh.normals = norms;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
        }

        /// <summary>
        /// Builds a padded curved hole-punch mesh whose video screen interior lies strictly on
        /// <paramref name="radiusWorld"/> (matching OVROverlay Cylinder without radius drift even on
        /// tall portrait videos with wide ambient halo padding). Any outer halo margin that would
        /// exceed the cylinder angle cap flares smoothly laterally at the wing edge depth.
        /// </summary>
        public static void BuildCurvedHoleQuad(
            Mesh mesh,
            float screenArcWidthWorld,
            float paddedArcWidthWorld,
            float heightWorld,
            float radiusWorld,
            Vector3 lossyScale,
            int maxColumns = 48)
        {
            if (!mesh) return;
            if (radiusWorld <= 0f || paddedArcWidthWorld <= 1e-4f || heightWorld <= 1e-4f)
            {
                BuildCurvedQuad(mesh, paddedArcWidthWorld, heightWorld, 0f, lossyScale, maxColumns);
                return;
            }

            float maxHalfRad = ScreenCurvatureRules.MaxHardCylinderArcDegrees * 0.5f * Mathf.Deg2Rad;
            float halfPaddedW = paddedArcWidthWorld * 0.5f;
            float maxArcHalf = radiusWorld * maxHalfRad;
            if (halfPaddedW <= maxArcHalf + 1e-4f)
            {
                BuildCurvedQuad(mesh, paddedArcWidthWorld, heightWorld, radiusWorld, lossyScale, maxColumns);
                return;
            }

            float sx = Mathf.Abs(lossyScale.x) > 1e-4f ? lossyScale.x : paddedArcWidthWorld;
            float sy = Mathf.Abs(lossyScale.y) > 1e-4f ? lossyScale.y : heightWorld;
            float sz = Mathf.Abs(lossyScale.z) > 1e-4f ? lossyScale.z : 1f;
            float invSx = 1f / sx;
            float halfY = 0.5f * heightWorld / sy;
            float invSz = 1f / sz;

            float effectiveR = Mathf.Max(radiusWorld, screenArcWidthWorld / (ScreenCurvatureRules.MaxHardCylinderArcDegrees * Mathf.Deg2Rad));
            float halfCurveArc = Mathf.Min(halfPaddedW, effectiveR * maxHalfRad);
            float thetaEdge = halfCurveArc / effectiveR;
            float xEdge = effectiveR * Mathf.Sin(thetaEdge);
            float zEdge = effectiveR * (Mathf.Cos(thetaEdge) - 1f);

            GlowSamples.Clear();
            const int wingSteps = 3;
            for (int i = 0; i < wingSteps; i++)
                GlowSamples.Add(Mathf.Lerp(-halfPaddedW, -halfCurveArc, i / (float)wingSteps));
            int innerSteps = Mathf.Clamp(Mathf.CeilToInt((2f * halfCurveArc / effectiveR) * Mathf.Rad2Deg * 0.85f), 12, Mathf.Max(12, maxColumns));
            for (int i = 0; i <= innerSteps; i++)
                GlowSamples.Add(Mathf.Lerp(-halfCurveArc, halfCurveArc, i / (float)innerSteps));
            for (int i = 1; i <= wingSteps; i++)
                GlowSamples.Add(Mathf.Lerp(halfCurveArc, halfPaddedW, i / (float)wingSteps));

            int cols = GlowSamples.Count - 1;
            int vertCount = GlowSamples.Count * 2;
            var verts = new Vector3[vertCount];
            var norms = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var tris = new int[cols * 6];
            float invPaddedW = 1f / paddedArcWidthWorld;

            for (int c = 0; c <= cols; c++)
            {
                float arcX = GlowSamples[c];
                float absArc = Mathf.Abs(arcX);
                float wx, wz;
                Vector3 n;
                if (absArc <= halfCurveArc + 1e-5f)
                {
                    float theta = arcX / effectiveR;
                    float sinT = Mathf.Sin(theta);
                    float cosT = Mathf.Cos(theta);
                    wx = effectiveR * sinT;
                    wz = effectiveR * (cosT - 1f);
                    n = new Vector3(-sinT, 0f, -cosT).normalized;
                }
                else
                {
                    float sign = arcX >= 0f ? 1f : -1f;
                    float excess = absArc - halfCurveArc;
                    wx = sign * (xEdge + excess);
                    wz = zEdge;
                    n = Vector3.back;
                }

                float u = arcX * invPaddedW + 0.5f;
                int b = c * 2;
                int t = b + 1;
                verts[b] = new Vector3(wx * invSx, -halfY, wz * invSz);
                verts[t] = new Vector3(wx * invSx,  halfY, wz * invSz);
                norms[b] = n;
                norms[t] = n;
                uvs[b] = new Vector2(u, 0f);
                uvs[t] = new Vector2(u, 1f);

                if (c < cols)
                {
                    int ti = c * 6;
                    tris[ti]     = b;
                    tris[ti + 1] = t;
                    tris[ti + 2] = t + 2;
                    tris[ti + 3] = b;
                    tris[ti + 4] = t + 2;
                    tris[ti + 5] = b + 2;
                }
            }

            mesh.Clear(false);
            mesh.vertices = verts;
            mesh.normals = norms;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
        }

        /// <summary>
        /// Builds the 60m x 60m Passthrough GlowingMesh in its local [-0.5, 0.5] quad space
        /// (SpatialVideoGlowing.shader computes p = 60 * (uv - 0.5)).
        /// Across the video screen and near-edge feather zone, vertices lie strictly on the
        /// concave screen cylinder; outside the screen bounds both horizontally and vertically,
        /// z eases smoothly back to 0 so GlowingMesh (ZWrite=1) never depth-occludes flat UI chrome.
        /// </summary>
        public static void BuildCurvedGlowingMesh(
            Mesh mesh,
            float screenLocalWidth,
            float radiusLocal,
            float quadSpan = 60f,
            float screenLocalHeight = 0f)
        {
            if (!mesh) return;

            if (radiusLocal <= 0f || screenLocalWidth <= 1e-4f)
            {
                BuildCurvedQuad(mesh, 1f, 1f, 0f, Vector3.one);
                return;
            }

            float halfSpan = quadSpan * 0.5f;
            float halfW = screenLocalWidth * 0.5f;
            float halfCurveArc = Mathf.Min(halfW + 0.03f, radiusLocal * (76f * Mathf.Deg2Rad));
            halfCurveArc = Mathf.Min(halfCurveArc, halfSpan - 1f);

            GlowSamples.Clear();
            // Left outer backdrop flare samples
            AddLeftFlare(GlowSamples, -halfSpan, -halfCurveArc);
            // Fine cylinder samples across the screen and immediate feather band
            const int innerSteps = 44;
            for (int i = 0; i <= innerSteps; i++)
            {
                float t = i / (float)innerSteps;
                GlowSamples.Add(Mathf.Lerp(-halfCurveArc, halfCurveArc, t));
            }
            // Right outer backdrop flare samples
            AddRightFlare(GlowSamples, halfCurveArc, halfSpan);

            float[] yRows;
            float[] yCurveWeights;
            if (screenLocalHeight > 1e-4f)
            {
                float halfH = screenLocalHeight * 0.5f;
                float yEdge = Mathf.Min(halfH + 0.008f, halfSpan - 0.5f);
                float yFlat = Mathf.Min(halfH + 0.026f, halfSpan - 0.1f);
                yRows = new[] { -halfSpan, -yFlat, -yEdge, yEdge, yFlat, halfSpan };
                yCurveWeights = new[] { 0f, 0f, 1f, 1f, 0f, 0f };
            }
            else
            {
                yRows = new[] { -halfSpan, halfSpan };
                yCurveWeights = new[] { 1f, 1f };
            }

            int colCount = GlowSamples.Count;
            int rowCount = yRows.Length;
            int cols = colCount - 1;
            int rows = rowCount - 1;
            int vertCount = colCount * rowCount;
            var verts = new Vector3[vertCount];
            var norms = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var tris = new int[cols * rows * 6];

            float thetaEdge = halfCurveArc / radiusLocal;
            float xEdge = radiusLocal * Mathf.Sin(thetaEdge);
            float zEdge = radiusLocal * (Mathf.Cos(thetaEdge) - 1f);
            float invSpan = 1f / quadSpan;

            for (int c = 0; c < colCount; c++)
            {
                float px = GlowSamples[c];
                float absP = Mathf.Abs(px);
                float lx, baseLz;
                Vector3 baseN;
                if (absP <= halfCurveArc + 1e-5f)
                {
                    float theta = px / radiusLocal;
                    float sinT = Mathf.Sin(theta);
                    float cosT = Mathf.Cos(theta);
                    lx = radiusLocal * sinT * invSpan;
                    baseLz = radiusLocal * (cosT - 1f);
                    baseN = new Vector3(-sinT, 0f, -cosT).normalized;
                }
                else
                {
                    float sign = px >= 0f ? 1f : -1f;
                    float excess = absP - halfCurveArc;
                    float flare = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(excess / 0.35f));
                    lx = sign * (xEdge + excess) * invSpan;
                    baseLz = Mathf.Lerp(zEdge, 0f, flare);
                    baseN = Vector3.back;
                }

                float u = px * invSpan + 0.5f;
                for (int r = 0; r < rowCount; r++)
                {
                    float py = yRows[r];
                    float ly = py * invSpan;
                    float v = ly + 0.5f;
                    float wY = yCurveWeights[r];
                    int idx = r * colCount + c;
                    verts[idx] = new Vector3(lx, ly, baseLz * wY);
                    norms[idx] = wY > 0.5f ? baseN : Vector3.back;
                    uvs[idx] = new Vector2(u, v);
                }
            }

            int ti = 0;
            for (int r = 0; r < rows; r++)
            {
                int row0 = r * colCount;
                int row1 = (r + 1) * colCount;
                for (int c = 0; c < cols; c++)
                {
                    int bl = row0 + c;
                    int tl = row1 + c;
                    int br = bl + 1;
                    int tr = tl + 1;
                    tris[ti++] = bl;
                    tris[ti++] = tl;
                    tris[ti++] = tr;
                    tris[ti++] = bl;
                    tris[ti++] = tr;
                    tris[ti++] = br;
                }
            }

            mesh.Clear(false);
            mesh.vertices = verts;
            mesh.normals = norms;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
        }

        static void AddLeftFlare(List<float> list, float minX, float leftCurve)
        {
            list.Add(minX);
            float[] offsets = { 12f, 4.5f, 1.8f, 0.55f, 0.25f };
            for (int i = 0; i < offsets.Length; i++)
            {
                float v = leftCurve - offsets[i];
                if (v > minX + 0.25f && v < leftCurve - 0.05f) list.Add(v);
            }
        }

        static void AddRightFlare(List<float> list, float rightCurve, float maxX)
        {
            float[] offsets = { 0.25f, 0.55f, 1.8f, 4.5f, 12f };
            for (int i = 0; i < offsets.Length; i++)
            {
                float v = rightCurve + offsets[i];
                if (v > rightCurve + 0.05f && v < maxX - 0.25f) list.Add(v);
            }
            list.Add(maxX);
        }
    }
}
