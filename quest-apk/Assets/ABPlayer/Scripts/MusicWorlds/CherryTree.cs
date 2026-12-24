using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    // A hand-shaped scaffold leaves a window for the sun. Smaller sprays grow from
    // actual rings on each limb. The same blossom positions seed the falling petals.
    internal sealed class CherryTree
    {
        const float Tau = 2 * Mathf.PI;
        readonly System.Random random = new(3419);
        readonly List<Vector3> vertices = new(56000);
        readonly List<Vector4> data = new(56000);
        readonly List<int> triangles = new(90000);
        readonly List<Vector3> flowers = new(10500);

        float R() => (float)random.NextDouble();
        float Signed() => 2 * R() - 1;
        public Vector3 PickFlower() => flowers[random.Next(flowers.Count)];

        public Vector3 PickSunlitFlower()
        {
            // The downwind edge feeds the first strokes of a line.
            var p = PickFlower();
            for (int i=0; i<5; i++)
            {
                var candidate = PickFlower();
                if (candidate.x > p.x) p = candidate;
            }
            return p;
        }

        // Horizontal coordinates run across and into the crown. Height is relative to the eye.
        static Vector3 P(float across, float y, float depth = 0) =>
            new(-5.2f + .8f*across - .6f*depth, y, 6.56f + .6f*across + .8f*depth);

        void Quad(int a, int b, int c, int d)
        {
            triangles.Add(a); triangles.Add(b); triangles.Add(c);
            triangles.Add(c); triangles.Add(b); triangles.Add(d);
        }

        // Carry the cross section along the branch so the flutes in the bark don't twist at forks.
        void Wood(Vector3[] path, float radius, float tip, int sides)
        {
            Vector3 right = Vector3.forward;
            float distance = 0;
            for (int j = 0; j < path.Length; j++)
            {
                Vector3 p = path[j];
                if (j > 0) distance += (p-path[j-1]).magnitude;
                Vector3 axis = (path[Mathf.Min(j+1,path.Length-1)] - path[Mathf.Max(0,j-1)]).normalized;
                right = Vector3.ProjectOnPlane(right, axis).normalized;
                Vector3 up = Vector3.Cross(axis, right);
                float t = j / (path.Length - 1f);
                float r = Mathf.Lerp(radius, tip, t) * (1 + .065f*Signed());
                int start = vertices.Count;
                for (int k=0; k<sides; k++)
                {
                    float angle = Tau*k/sides;
                    Vector3 normal = Mathf.Cos(angle)*right + Mathf.Sin(angle)*up;
                    float flute = 1 + .083f*Mathf.Sin(3*angle+distance) + .053f*Mathf.Cos(5*angle-distance);
                    vertices.Add(p + r*normal*flute);
                    data.Add(new Vector4(normal.x,normal.z,distance,0));
                    if (j == 0) continue;
                    int a = start + k, b = start + (k+1)%sides;
                    Quad(a-sides,b-sides,a,b);
                }
            }
        }

        void Flower(Vector3 p, float sun)
        {
            flowers.Add(p);
            int i = vertices.Count;
            float size = .046f + R()*.065f, phase = R();
            for (int k=0; k<4; k++)
            {
                vertices.Add(p);
                data.Add(new Vector4((k%2*2-1)*size,(k/2*2-1)*size,phase,1+sun));
            }
            Quad(i,i+1,i+2,i+3);
        }

        void Spray(Vector3 start, Vector3 direction, float trailing)
        {
            float a = Tau*R();
            Vector3 side = new(Mathf.Sin(a),.78f*Signed(),Mathf.Cos(a));
            Vector3 mid = start + direction*.52f + side*.083f;
            Vector3 tip = start + direction;
            tip.y -= trailing;
            Wood(new[] {start, mid, tip}, .009f, .002f, 3);
            float light = .47f + .27f*Signed() + .22f*direction.y;
            for (int j=0; j<20; j++)
            {
                float u = .21f + R()*.79f;
                Vector3 centre = u < .5f ? Vector3.Lerp(start,mid,2*u) : Vector3.Lerp(mid,tip,2*u-1);
                float r = (.068f+.156f*R()) * (1-.58f*u*u);
                Vector3 offset = new Vector3(Signed(),Signed(),Signed()) * r;
                Flower(centre + offset,Mathf.Clamp01(light + offset.y*1.54f + .14f*Signed()));
            }
        }

        void Twig(Vector3 p, Vector3 direction, float droop)
        {
            Vector3 mid = p + direction*.54f + new Vector3(.082f*Signed(), .117f, .082f*Signed());
            Vector3 end = p + direction;
            end.y -= .42f*droop;
            var nodes = new[] {p, Vector3.Lerp(p,mid,.6f)+.052f*Vector3.up, mid,
                Vector3.Lerp(mid,end,.45f)+.033f*Vector3.right, end};
            Wood(nodes,.024f,.005f,4);
            float a = R()*Tau;
            for (int j=0; j<6; j++)
            {
                a += 2.4f;
                Vector3 outwards = new(Mathf.Sin(a),.42f+.53f*Signed()-droop,Mathf.Cos(a));
                Vector3 growth = direction*.28f + outwards*(.27f+.32f*R());
                Spray(nodes[1+j*3/4],growth,droop*(.32f+.22f*R()));
            }
        }

        void Limb(float radius, int shoots, float droop, params Vector3[] knots)
        {
            const int steps = 4;
            var path = new Vector3[(knots.Length-1)*steps+1];
            for (int j=0; j<knots.Length-1; j++)
            {
                Vector3 a = knots[j], b = knots[j+1];
                Vector3 u = (b-knots[Mathf.Max(0,j-1)])*.42f;
                Vector3 v = (knots[Mathf.Min(j+2,knots.Length-1)]-a)*.42f;
                for (int k=0; k<steps; k++)
                {
                    float t=k/(float)steps;
                    Vector3 p=Vector3.Lerp(a,b,t*t*(3-2*t))+t*(1-t)*((1-t)*u-t*v);
                    if (k>0) p+=.033f*new Vector3(Signed(),Signed(),Signed());
                    path[j*steps+k]=p;
                }
            }
            path[^1]=knots[^1];
            Wood(path,radius,shoots==0 ? .133f : .015f,radius>.14f ? 10 : 6);
            float angle=R()*Tau;
            for (int j=0; j<shoots; j++)
            {
                int i=Mathf.RoundToInt((path.Length-1)*(.36f+.64f*(j+.55f)/shoots));
                Vector3 along=(path[i]-path[i-1]).normalized;
                angle+=2.4f;
                Vector3 reach=new(Mathf.Sin(angle),.22f+.44f*Signed(),Mathf.Cos(angle));
                Twig(path[i],along*.46f+reach*(.47f+.42f*R()),droop*R());
            }
        }

        public Mesh Grow()
        {
            var fork=P(-.21f,.22f);
            var elbow=P(.24f,1.18f,.13f);
            var crown=P(.07f,2.19f,-.05f);
            Limb(.389f,0,0,P(-.2f,-1.7f),P(-.09f,-.84f),P(-.27f,-.32f),fork,
                P(.13f,.77f),elbow,P(.29f,1.58f,.21f),crown);
            Limb(.18f,12,.65f,fork,P(-.8f,.79f),P(-1.28f,.86f),P(-1.91f,1.34f),P(-3.07f,1.62f,-.4f));
            Limb(.151f,10,.32f,elbow,P(-.51f,1.71f,.3f),P(-.85f,2.55f,.4f),P(-2.16f,3.54f,.74f));
            Limb(.132f,13,.16f,crown,P(.44f,2.92f),P(.3f,3.47f,.44f),P(1.21f,4.38f,.6f),P(1.64f,4.85f));
            Limb(.14f,13,.31f,elbow,P(.84f,1.91f,.5f),P(1.64f,2.1f,.64f),P(2.21f,2.57f,.51f),P(2.93f,2.66f,.18f));
            Limb(.101f,9,.17f,P(1.64f,2.1f,.64f),P(1.87f,2.79f,.65f),P(2.62f,3.41f,.79f),P(3.21f,3.81f,.62f));
            Limb(.104f,10,.62f,crown,P(-.38f,2.62f,-.78f),P(-.16f,2.91f,-1.6f),P(-.85f,2.71f,-2.3f));
            Limb(.095f,9,.28f,crown,P(.97f,2.81f,-.37f),P(1.45f,3.46f,-.84f),P(2.12f,3.68f,-1.18f));
            Limb(.12f,11,.44f,fork,P(-.56f,1.24f,.84f),P(-.32f,1.71f,1.48f),P(-.7f,2.52f,2.45f));
            var mesh=new Mesh { name="Flowering cherry" };
            mesh.SetVertices(vertices);
            mesh.SetUVs(0,data);
            mesh.SetTriangles(triangles,0);
            var bounds=mesh.bounds;
            bounds.Expand(2.4f);
            mesh.bounds=bounds;
            mesh.UploadMeshData(true);
            return mesh;
        }
    }
}
