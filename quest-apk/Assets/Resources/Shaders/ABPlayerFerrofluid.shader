Shader "Hidden/ABPlayer/Ferrofluid"
{
    Properties
    {
        _SpectrumTex ("Spectrum", 2D) = "black" {}
        _ColorA ("Ice",Color) = (0,1,1,1)
        _ColorB ("Copper",Color) = (1,.4,.1,1)
        _Audio ("Frequency envelopes",Vector) = (0,0,0,0)
        _Params ("Time Fade Line Ink",Vector) = (0,1,0,0)
        _Phrase ("Lyric position",Float) = 0
        _Gather ("Energy rise",Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" }
        Pass
        {
            ZWrite On Cull Back
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            sampler2D _SpectrumTex;
            float4 _Audio,_Drums,_Params;
            float _Phrase,_Gather;
            half4 _ColorA,_ColorB;
            struct Input
            {
                float4 vertex:POSITION;
                float4 drop:TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos:SV_POSITION;
                float3 normal:TEXCOORD0;
                float3 view:TEXCOORD1;
                float3 local:TEXCOORD2;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            float2 spin(float2 xy, float a)
            {
                float s,c; sincos(a,s,c);
                return float2(c*xy.x-s*xy.y,s*xy.x+c*xy.y);
            }

            float3 current(float u,float v,float inner,float t,float impulse,float band)
            {
                float su,cu,sv,cv;
                sincos(u,su,cu);
                sincos(v,sv,cv);
                float lobe=sin(2*u-.95*t+.53*sin(t*.71));
                float fold=cos(3*u+.69*t);
                float pull=.11*sin(t*.8)+.12*_Gather;
                float3 path=float3((.83-pull)*cu,(.49-pull)*su+.145*lobe,.27*fold+.13*su);
                float radius=.195+.126*lobe+.081*fold+.058*cos(u+.72*t)+.043*_Audio.x;
                // A viscous neck closes, becomes a bead, and opens out on the next phrase.
                radius=max(.009,radius+.046*_Gather+.062*impulse*su);
                float drift=.48*sin(.82*t);
                if (inner>.5)
                {
                    path=float3(.76*cu,.53*su,.35*lobe-.13);
                    path.yz=spin(path.yz,1.17+.44*sin(t*.63));
                    radius=.017+.096*pow(saturate(.5+.5*fold),3)+.012*_Audio.y;
                }
                else
                {
                    // A short crown travels along just one exposed edge. The remaining
                    // liquid keeps its smooth silhouette even during a loud passage.
                    float field=smoothstep(.79,.984,su*cos(drift)-cu*sin(drift));
                    float comb=saturate(.5+.5*cos(u*31+t*.84));
                    float needle=field*comb*comb*comb*pow(saturate(cv),5);
                    radius+=needle*impulse*(.128+.092*band);
                    radius+=.018*sin(3*v+u*6+t)*(.45+band);
                }
                float3 p=path+max(.007,radius)*float3(cv*cu,cv*su,sv);
                p.xy=spin(p.xy,.27*sin(t*.57)+.16);
                p.yz=spin(p.yz,.36*sin(t*.59));
                return p;
            }

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float t=_Params.x;
                float3 n=v.vertex.xyz, p;
                float kick=smoothstep(.30,.76,_Audio.x*.42+_Audio.w*.58+_Drums.x*.35);
                if (v.drop.w>0)
                {
                    float3 q=v.drop.xyz;
                    float phase=t*.92+q.z*6;
                    q.xz=spin(q.xz,.41*sin(phase*.53));
                    q.y+=.12*sin(phase);
                    if(v.drop.w>.17)
                    {
                        q=float3(.28*sin(t*.85),.18*cos(t*.75),-.25+.24*sin(t*1.1));
                    }
                    float radial=.88+.18*sin(phase)+.30*kick+.12*_Params.z;
                    float3 axes=float3(1+.46*kick,.94,1);
                    p=q*radial*(1-.69*_Gather)+n*axes*v.drop.w*(1+.27*_Audio.x);
                    n=normalize(n/axes);
                }
                else
                {
                    float u=v.vertex.x, w=v.vertex.y, inner=-v.drop.w;
                    float freq=.5-.47*cos(u);
                    float band=tex2Dlod(_SpectrumTex,float4(freq,.5,0,0)).r;
                    p=current(u,w,inner,t,kick,band);
                    float3 tangent=current(u+.003,w,inner,t,kick,band)-p;
                    float3 bitangent=current(u,w+.003,inner,t,kick,band)-p;
                    n=normalize(cross(tangent,bitangent));
                }
                p.y+=.043*sin(t*.87);
                o.normal=n;
                o.view=ObjSpaceViewDir(float4(p,1));
                o.pos=UnityObjectToClipPos(float4(p,1));
                o.local=p;
                return o;
            }

            half4 frag(Output i):SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float3 n=normalize(i.normal), v=normalize(i.view);
                float3 r=reflect(-v,n);
                float f=1-saturate(dot(n,v));
                float edge=f*f*f;
                half3 tone=lerp(_ColorB.rgb,_ColorA.rgb,smoothstep(-.7,.7,r.x+.28*r.z));
                float slit=abs(r.y-.37+.16*r.z-.13*r.x);
                float top=exp2(-slit*12)+1.18*exp2(-slit*82);
                float panel=abs(abs(r.x+.21*r.z)-.77);
                float strip=(.76*exp2(-panel*16)+.74*exp2(-panel*100))*smoothstep(-.65,.35,r.y);
                float lower=exp2(-abs(r.y+.58-.18*r.x)*29)*(.25+.75*saturate(-r.z));
                float lid=pow(saturate(dot(r,normalize(float3(-.15,.86,-.51)))),16);
                float light=exp2(-abs(i.local.x-(_Phrase-.5)*2.1)*6);
                half3 metal=half3(.003,.005,.012)+tone*(.005+.027*saturate(n.y));
                metal+=tone*(.52*top+strip+lower)+(.53*top+1.38*lid)*half3(.77,.89,1);
                metal+=half3(.74,.9,1)*smoothstep(.94,1,r.y)*1.4;
                metal+=edge*(.25+.245*cos(14*f+float3(.5,2,4)+n.y*4));
                metal+=lerp(_ColorB.rgb,_ColorA.rgb,saturate(.5+i.local.x+.25*_Drums.w))*(.31+.72*saturate(n.y+.5)+light+.32*_Drums.y)*edge;
                metal*=.92+.28*_Audio.z+.24*_Audio.w+.18*_Drums.y+.14*_Drums.z;
                return half4(metal/(1+metal*.35)*_Params.y,1);
            }
            ENDCG
        }
    }
}
