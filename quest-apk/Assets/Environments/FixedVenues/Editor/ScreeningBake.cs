using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using static UnityEngine.Mathf;
using static UnityEngine.Vector3;

namespace ABPlayer.Editor
{
    sealed partial class VenueGeometry
    {
        internal sealed partial class ScreeningMesh
        {
            // Packed, seamless yarn, flock, weave and wood. Build once on import.
            static float Hash(int x,int y)
            {
                unchecked
                {
                    uint h=(uint)(x*73856093 ^ y*19349663);
                    h^=h>>16; h*=0x7feb352du; h^=h>>15; h*=0x846ca68bu; h^=h>>16;
                    return (h & 65535)/65535f;
                }
            }
            static float Noise(float u,float v,int w,int h)
            {
                u*=w; v*=h;
                int x=FloorToInt(u),y=FloorToInt(v);
                float t=u-x,s=v-y;
                t=t*t*(3-2*t); s=s*s*(3-2*s);
                int x0=x&(w-1), x1=(x+1)&(w-1), y0=y&(h-1), y1=(y+1)&(h-1);
                return Lerp(Lerp(Hash(x0,y0),Hash(x1,y0),t),Lerp(Hash(x0,y1),Hash(x1,y1),t),s);
            }
            public Texture2D Fibres()
            {
                const int n=512;
                var pixels=new Color32[n*n];
                Parallel.For(0,n,new ParallelOptions{MaxDegreeOfParallelism=6},y=>
                {
                    for(int x=0;x<n;x++)
                    {
                        float u=(float)x/n,v=(float)y/n;
                        float grain=Hash(x,y);
                        float tuft=.55f*Noise(u,v,128,128)+.29f*Noise(u,v,64,64)+.16f*grain;
                        float fluff=.55f*Noise(u,v,32,32)+.25f*Noise(u,v,8,8)+.20f*Noise(u,v,256,256);
                        float knit=.5f+.33f*Cos(2*PI*(u*64+Sin(v*PI*64)*.23f))+.17f*Sin(v*PI*128);
                        float w=v+.023f*Noise(u,v,4,4)+.0035f*Noise(u,v,16,16);
                        float oak=.61f*Noise(u,w,4,128)+.24f*Noise(u,w,16,256)+.15f*grain;
                        pixels[y*n+x]=new Color(tuft,fluff,knit,oak);
                    }
                });
                var t=new Texture2D(n,n,TextureFormat.RGBA32,true,true) { name="Brushed pile",
                    wrapMode=TextureWrapMode.Repeat,filterMode=FilterMode.Trilinear,anisoLevel=3 };
                t.SetPixels32(pixels);
                t.Apply(true,true);
                return t;
            }

            // The venue BVH tests a .46 m segment. Scale its ray parameter to the
            // requested segment and stop just short of the emitter's geometry.
            static bool Hits(Occluders tree, Vector3 p, Vector3 segment)
            {
                var d=segment*(.995f/.46f);
                float Inv(float x) => Abs(x)<1e-7f ? 1e7f : 1f/x;
                return tree.Blocked(p,d,new Vector3(Inv(d.x),Inv(d.y),Inv(d.z)));
            }

            void Bake(out Vector4[] lights,out Vector4[] response)
            {
                int housingTris=(housingIndexEnd-housingIndexStart)/3;
                var faces=new Triangle[index.Count/3-housingTris];
                int cursor=0;
                for(int k=0;k<index.Count;k+=3)
                {
                    if(k>=housingIndexStart && k<housingIndexEnd) continue;
                    var a=pos[index[k]]; var b=pos[index[k+1]]; var c=pos[index[k+2]];
                    faces[cursor++]=new Triangle { a=a,b=b-a,c=c-a,centroid=(a+b+c)/3 };
                }
                var tree=new Occluders(faces,0,cursor);
                var sky=new Vector3[36];
                for(int k=0;k<sky.Length;k++)
                {
                    float y=(k+.5f)*2/sky.Length-1, r=Sqrt(1-y*y), a=2.39996323f*k;
                    sky[k]=new Vector3(r*Cos(a),y,r*Sin(a));
                }
                var wall=new List<Vector3>();
                var downlights=new List<Vector3>();
                for(int side=-1;side<=1;side+=2)
                {
                    for(int i=1;i<7;i+=2)
                        for(int j=-1;j<=1;j++)
                            wall.Add(new Vector3(side*2.295f,1.73f+.314f*j,-1.74f+i*.762f));
                    foreach(float z in new[]{-1.08f,.62f,2.26f})
                        downlights.Add(new Vector3(side*2.262f,2.52f,z));
                }
                // Integrate the display as four area lights. Each coefficient contains
                // visibility, both cosines and the solid angle of four subpatches.
                var samples=new Vector3[16];
                float w=FixedVenueAdapter.Width*ScreeningRoom.Scale;
                float h=FixedVenueAdapter.Height*ScreeningRoom.Scale;
                for(int i=0;i<16;i++)
                {
                    float u=(((i>>1)&2)+(i&1)+.5f)*.25f;
                    float v=(((i>>2)&2)+((i>>1)&1)+.5f)*.25f;
                    samples[i]=ScreeningRoom.Centre+new Vector3(w*(u-.5f),h*(v-.5f),-.009f);
                }
                var lm=new Vector4[pos.Count];
                var movie=new Vector4[pos.Count];
                Parallel.For(0,pos.Count,new ParallelOptions {MaxDegreeOfParallelism=8},i=>
                {
                    if(coords[i].w<0) return;
                    Vector3 n=norm[i], p=pos[i]+n*.002f;
                    float weight=0,visible=0;
                    foreach(var d in sky)
                    {
                        float cosine=Dot(d,n);
                        if(cosine<=0) continue;
                        weight+=cosine;
                        if(!Hits(tree,p,d*.48f)) visible+=cosine;
                    }
                    float ao=visible/Max(.1f,weight);
                    float light=0;
                    foreach(var l in wall)
                    {
                        var d=l-p;
                        float r2=d.sqrMagnitude, facing=Dot(d,n);
                        if(facing<=0 || r2>8) continue;
                        light+=.144f*facing/((.071f+r2)*Sqrt(.012f+r2))*(Hits(tree,p,d) ? .21f:1);
                    }
                    float spot=0;
                    foreach(var l in downlights)
                    {
                        var d=l-p;
                        float facing=Dot(d,n);
                        if(facing<=0 || d.y<=0) continue;
                        float a=d.y*d.y/(d.sqrMagnitude+.001f);
                        float amount=Pow(a,5)*facing/(Sqrt(d.sqrMagnitude)*(.36f+d.sqrMagnitude));
                        if(amount>.0008f && !Hits(tree,p,d)) spot+=amount*3.14f;
                    }
                    // Broad sources above either shoulder. Keep grazing gradients
                    // on the wall fabric and distinct contact shadows under the AV rack.
                    for(int side=-1;side<=1;side+=2)
                    {
                        var d=new Vector3(side*1.908f,2.595f,Clamp(p.z,-1.64f,2.576f))-p;
                        float range=d.sqrMagnitude;
                        float c=Dot(n,d)/Sqrt(Max(.001f,range));
                        if(c>0) light+=1.08f*c/(.62f+range)*(Hits(tree,p,d) ? .11f:1);
                    }
                    float cove=Exp(-7*Abs(Abs(p.x)-1.99f)-8*Abs(p.y-2.67f));
                    float plinth=Exp(-6*Abs(Abs(p.x)-2.48f)-5*Abs(p.y-.216f));
                    float wash=Exp(-4*Abs(p.z-3.05f)-4.1f*Abs(p.y-2.54f));
                    float kick=Exp(-6*Abs(p.z-2.77f)-9*Abs(p.y-.076f))*Clamp01(5*(1.77f-Abs(p.x)));
                    float washSide=Exp(-2.7f*Abs(Abs(p.x)-1.982f)-3*Abs(p.z-3.076f)-2*Abs(p.y-2.48f));
                    lm[i]=new Vector4(.032f+.968f*ao*Sqrt(ao),light+spot,1.88f*cove+.71f*wash+1.74f*washSide,1.33f*kick+1.04f*plinth);
                    Vector4 energy=Vector4.zero;
                    for(int j=0;j<samples.Length;j++)
                    {
                        Vector3 d=samples[j]-p;
                        float r2=d.sqrMagnitude, cosine=Dot(d,n);
                        if(cosine<=0 || d.z<0 || Hits(tree,p,d)) continue;
                        energy[j/4]+=w*h/(16*PI)*d.z*cosine/((.073f+r2)*(.073f+r2));
                    }
                    movie[i]=energy;
                });
                lights=lm;
                response=movie;
            }
        }
    }
}
