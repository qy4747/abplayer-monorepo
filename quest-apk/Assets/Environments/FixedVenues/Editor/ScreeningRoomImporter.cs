using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Rendering;
using static UnityEngine.Mathf;
using static UnityEngine.Vector3;

namespace ABPlayer.Editor
{
    // One prefab, one opaque draw. Nothing is tessellated or ray traced on the headset.
    [ScriptedImporter(3, "abcinema")]
    public sealed class ScreeningRoomImporter : ScriptedImporter
    {
        public override void OnImportAsset(AssetImportContext ctx)
        {
            const string shaderPath = "Assets/Environments/FixedVenues/ScreeningRoom.shader";
            ctx.DependsOnSourceAsset(shaderPath);
            ctx.DependsOnSourceAsset("Assets/Environments/FixedVenues/Editor/ScreeningStage.cs");
            ctx.DependsOnSourceAsset("Assets/Environments/FixedVenues/Editor/ScreeningBake.cs");
            ctx.DependsOnSourceAsset("Assets/Environments/FixedVenues/Editor/ScreeningLounge.cs");
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(shaderPath);
            if (!shader) throw new InvalidOperationException(shaderPath);
            var builder = new VenueGeometry.ScreeningMesh();
            var mesh = builder.Build();
            var cloth = builder.Fibres();
            var material = new Material(shader) { name = "Wool, ceramic and smoked oak", mainTexture = cloth };
            var root = new GameObject("ScreeningRoom");
            var adapter = root.AddComponent<FixedVenueAdapter>();
            MeshRenderer Mount(GameObject node, Mesh model)
            {
                node.AddComponent<MeshFilter>().sharedMesh = model;
                var r = node.AddComponent<MeshRenderer>();
                r.shadowCastingMode = ShadowCastingMode.Off;
                r.receiveShadows = false;
                r.lightProbeUsage = LightProbeUsage.Off;
                r.reflectionProbeUsage = ReflectionProbeUsage.Off;
                r.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
                return r;
            }
            adapter.room = Mount(root, mesh);
            adapter.room.sharedMaterial = material;
            var screen = new GameObject("FixedScreen");
            screen.transform.SetParent(root.transform,false);
            screen.transform.localPosition = ScreeningRoom.Centre;
            screen.transform.localScale = new Vector3(FixedVenueAdapter.Width * ScreeningRoom.Scale,
                FixedVenueAdapter.Height * ScreeningRoom.Scale,1);
            adapter.panel = Mount(screen, Resources.GetBuiltinResource<Mesh>("Quad.fbx"));
            adapter.panel.enabled = false;
            adapter.panel.sharedMaterials = Array.Empty<Material>();
            ctx.AddObjectToAsset("screening",root);
            ctx.AddObjectToAsset("shell",mesh);
            ctx.AddObjectToAsset("fabric",cloth);
            ctx.AddObjectToAsset("finish",material);
            ctx.SetMainObject(root);
        }
    }

    sealed partial class VenueGeometry
    {
        internal sealed partial class ScreeningMesh
        {
            readonly struct Surface
            {
                public readonly Color32 albedo;
                public readonly float nap, gloss;
                public Surface(int rgb, float nap = 0, float gloss = .03f)
                {
                    albedo = new Color32((byte)(rgb >> 16),(byte)(rgb >> 8),(byte)rgb,255);
                    this.nap=nap;
                    this.gloss=gloss;
                }
                public static implicit operator Surface(int rgb) => new(rgb);
            }

            readonly List<Vector3> pos = new(), norm = new();
            readonly List<Vector4> coords = new();
            readonly List<Color32> paint = new();
            readonly List<int> index = new();
            int housingIndexStart, housingIndexEnd;
            Matrix4x4 placement = Matrix4x4.identity;
            const float HalfWidth = 2.58f, FrontWall = 3.40f, BackWall = -2.12f, Ceiling = 2.78f;
            static readonly Surface Iron = new(0x29292b,0,.48f), Brass = new(0xc2a681,0,.83f),
                OakGrey = new(0x716660,-1,.2f), Pearl = new(0xdfded8,0,.42f),
                Ash = new(0x504f50,.55f), Wool = new(0xc6c4bf,.86f), Velvet = new(0x89888b,1),
                Trim = new(0x232226,.25f), Lamp = new(0xffdcac,0,-1.8f),
                Cove = new(0xffe1b2,0,-1.45f), Marker = new(0xffc182,0,-.81f);

            void Move(Vector3 p = default,float yaw=0,float pitch=0,float roll=0) =>
                placement = Matrix4x4.TRS(p,Quaternion.Euler(pitch,yaw,roll),one);

            void Put(Vector3 p,Vector3 n,Vector2 st,Surface s)
            {
                pos.Add(placement.MultiplyPoint3x4(p));
                norm.Add(placement.MultiplyVector(n).normalized);
                paint.Add(s.albedo);
                coords.Add(new Vector4(st.x,st.y,s.nap,s.gloss));
            }

            void Join(int a,int b,int c)
            {
                var face=Cross(pos[b]-pos[a],pos[c]-pos[a]);
                if (face.sqrMagnitude<1e-20f) return;
                if (Dot(face,norm[a]+norm[b]+norm[c])<0) (c,b)=(b,c);
                index.Add(a); index.Add(b); index.Add(c);
            }
            partial void CaptureLightmapChart(int first,int cols,int rows);
            void Stitch(int first,int cols,int rows)
            {
                CaptureLightmapChart(first,cols,rows);
                for(int j=0;j<rows;j++)
                for(int i=0;i<cols;i++)
                {
                    int a=first+j*(cols+1)+i, b=a+cols+1;
                    Join(a,a+1,b); Join(a+1,b+1,b);
                }
            }

            // Metric UVs keep the pile scale consistent between seams, curtains and floor.
            void Grid(int nx,int ny,Func<float,float,Vector3> point, Vector3 facing,
                float w,float h,Surface s)
            {
                int first=pos.Count;
                for(int j=0;j<=ny;j++)
                for(int i=0;i<=nx;i++)
                {
                    float u=(float)i/nx, v=(float)j/ny;
                    var du=point(Min(1,u+.0002f),v)-point(Max(0,u-.0002f),v);
                    var dv=point(u,Min(1,v+.0002f))-point(u,Max(0,v-.0002f));
                    var n=Cross(du.normalized,dv.normalized).normalized;
                    if(facing==zero || Dot(n,facing)<0) n=-n;
                    Put(point(u,v),n,new Vector2(w*u,h*v),s);
                }
                Stitch(first,nx,ny);
            }

            void Plane(Vector3 p,Vector3 a,Vector3 b,Surface s,float step=.09f)
            {
                Grid(CeilToInt(a.magnitude/step),CeilToInt(b.magnitude/step),
                    (x,y)=>p+(x-.5f)*a+(y-.5f)*b,Cross(a,b),a.magnitude,b.magnitude,s);
            }

            static float[] Ranges(float size,float r,float pitch)
            {
                int m=Max(1,CeilToInt((size-2*r)/pitch));
                int k=r>.0001f ? (r>.07f ? 3 : 1) : 0;
                var cuts=new float[m+2*k+1];
                float edge=size*.5f;
                for(int i=0;i<k;i++)
                {
                    float x=edge-i*r/k;
                    cuts[i]=-x;
                    cuts[cuts.Length-1-i]=x;
                }
                for(int i=0;i<=m;i++) cuts[k+i]=Lerp(-edge+r,edge-r,(float)i/m);
                return cuts;
            }
            static Vector3 Padded(Vector3 p,Vector3 n,Vector3 size,float puff)
            {
                var t=new Vector3(2*p.x/size.x,2*p.y/size.y,2*p.z/size.z);
                var pad=new Vector3((1-t.y*t.y)*(1-t.z*t.z),
                    (1-t.x*t.x)*(1-t.z*t.z),(1-t.x*t.x)*(1-t.y*t.y));
                return p+Scale(n,pad)*puff;
            }

            void Block(float x,float y,float z,float w,float h,float d,Surface s,
                float radius=0,float pitch=.5f,float puff=0)
            {
                var centre=new Vector3(x,y,z);
                var size=new Vector3(w,h,d);
                float r=Min(radius,Min(w,Min(h,d))*.495f);
                var inner=size*.5f-one*r;
                for(int axis=0;axis<3;axis++)
                {
                    int a=(axis+1)%3, b=(axis+2)%3;
                    var xs=Ranges(size[a],r,pitch);
                    var ys=Ranges(size[b],r,pitch);
                    for(int k=-1;k<=1;k+=2)
                    {
                        int first=pos.Count;
                        foreach(float v in ys)
                        foreach(float u in xs)
                        {
                            Vector3 p=zero,n=zero;
                            p[a]=u;p[b]=v;p[axis]=size[axis]*.5f*k;
                            n[axis]=k;
                            if(r>0)
                            {
                                var c=Vector3.Min(inner,Vector3.Max(-inner,p));
                                n=(p-c).normalized;
                                p=c+n*r;
                            }
                            if(puff>0)
                            {
                                // Continuous upholstery bulge, tapering to the stitched perimeter.
                                Vector3 t=new(2*p.x/w,2*p.y/h,2*p.z/d);
                                p=Padded(p,n,size,puff);
                                n=(n+Scale(t,one-new Vector3(Abs(n.x),Abs(n.y),Abs(n.z)))*.18f).normalized;
                            }
                            Put(centre+p,n,axis==0 ? new Vector2(v,u) : new Vector2(u,v),s);
                        }
                        Stitch(first,xs.Length-1,ys.Length-1);
                    }
                }
            }

            // Revolved profiles for diaphragms, rolled surrounds, light fittings and ceramics.
            void Spin(Vector3 centre,Vector3 axis,Surface s,int count,params (float radius,float depth)[] profile)
            {
                var e=Abs(axis.y)>.9f ? right : Cross(axis,up).normalized;
                var f=Cross(axis,e);
                for(int k=1;k<profile.Length;k++)
                {
                    var a=profile[k-1]; var b=profile[k];
                    int first=pos.Count;
                    for(int j=0;j<2;j++)
                    for(int i=0;i<=count;i++)
                    {
                        float angle=i*2*PI/count;
                        var v=e*Cos(angle)+f*Sin(angle);
                        var ring=j==0 ? a : b;
                        // Profiles run up the outside and back towards the centre.
                        var n=(v*(b.depth-a.depth)+axis*(a.radius-b.radius)).normalized;
                        Put(centre+axis*ring.depth+v*ring.radius,n,new Vector2(angle*ring.radius,ring.depth),s);
                    }
                    Stitch(first,count,1);
                }
            }

            void Cord(Surface s,float r,int steps,Func<float,Vector3> path,Vector3 reference,int sides=6)
            {
                int first=pos.Count;
                for(int k=0;k<=steps;k++)
                {
                    float t=(float)k/steps;
                    var tangent=(path(Min(t+.001f,1))-path(Max(t-.001f,0))).normalized;
                    var a=Cross(tangent,reference).normalized;
                    var b=Cross(tangent,a);
                    for(int i=0;i<=sides;i++)
                    {
                        float angle=i*2*PI/sides;
                        var n=a*Cos(angle)+b*Sin(angle);
                        Put(path(t)+n*r,n,new Vector2(t,angle*r),s);
                    }
                }
                Stitch(first,sides,steps);
            }
            public Mesh Build()
            {
                Architecture();
                Stage();
                Lounge();
                Bake(out var lamps,out var transfer);
                var mesh=new Mesh {name="Screening Room",indexFormat=IndexFormat.UInt32};
                mesh.SetVertices(pos);
                mesh.SetNormals(norm);
                mesh.SetColors(paint);
                mesh.SetUVs(0,coords);
                mesh.SetUVs(1,lamps);
                mesh.SetUVs(2,transfer);
                mesh.SetTriangles(index,0);
                mesh.RecalculateBounds();
                Debug.Log($"[ScreeningRoom] {pos.Count} vertices, {index.Count/3} triangles");
                mesh.UploadMeshData(true);
                return mesh;
            }
        }
    }
}
