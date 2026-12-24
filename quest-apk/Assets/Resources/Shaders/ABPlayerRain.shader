Shader "Hidden/ABPlayer/Rain"
{
    Properties
    {
        _SpectrumTex ("Band energy",2D) = "black" {}
        _Audio ("Bass Mid High Beat",Vector) = (0,0,0,0)
        _Params ("Time Fade Line Progress",Vector) = (0,1,0,0)
    }
    SubShader
    {
        Tags { "Queue"="Transparent+4" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite Off
            Blend One One, One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"
            sampler2D _SpectrumTex;
            float4 _Audio,_Drums,_Params;
            float _ABP_MusicPassthrough, _ABP_StraightAlpha;
            struct Input
            {
                float4 vertex:POSITION;
                float2 uv:TEXCOORD0;
                float2 kind:TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos:SV_POSITION;
                float3 uv:TEXCOORD0;
                half4 tint:COLOR;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float t=_Params.x;
                float3 s=v.vertex.xyz;
                float mode=v.kind.x;
                float2 d=v.uv*2-1;
                float3 p;
                float a;
                half3 color;
                if (mode<.5)
                {
                    float radius=1.3+7.8*s.y;
                    float az=(s.x-.5)*4;
                    float amp=tex2Dlod(_SpectrumTex,float4(abs(az)*.48,.5,0,0)).r;
                    float wave=sin(radius*2.6-t*1.8+sin(az*5+t))*.132+.058*sin(az*18+t*2+radius);
                    float crest=exp2(-abs(radius-1.32-frac(t*.41)*7.7)*3);
                    float lift=(.52*amp+.36*_Audio.x+.24*_Audio.w+.56*sin(az*4+t*.46))*smoothstep(.18,1,abs(az));
                    az+=.064*sin(radius*2.76+t*.76)+.14*wave;
                    p=float3(sin(az)*radius,-1.32+wave+lift+.125*crest,cos(az)*radius);
                    p.xy+=d*(.012+.014*s.z+.019*amp+.018*crest);
                    color=lerp(half3(.22,.39,1),half3(1,.49,.32),.5+.5*sin(az*4+t*.42+_Drums.w*1.6));
                    a=(.12+.38*amp+.31*crest+.14*_Drums.x+wave*2)*(.46+.54*s.z);
                }
                else if (mode>2.5)
                {
                    // Spectrum reeds standing in the water just below the words: bass in the middle,
                    // treble towards both ends. Each reed is a thin light column with its broken
                    // reflection; a drop rests on its highest recent point and slides back down.
                    float side=s.x*2-1, sym=abs(side);
                    float freq=lerp(.02,.9,pow(sym,.85));
                    float4 sp=tex2Dlod(_SpectrumTex,float4(freq,.5,0,0));
                    float nb=tex2Dlod(_SpectrumTex,float4(saturate(freq+.03),.5,0,0)).r;
                    float amp=saturate(sp.r*.75+nb*.25), peak=max(sp.g,amp), body=sp.b;
                    float edge=smoothstep(1,.8,sym);
                    float az=side*.6, radius=2.85;
                    // Stand on the same surface the ripple field draws, so reeds bob with the water.
                    float wamp=tex2Dlod(_SpectrumTex,float4(abs(az)*.48,.5,0,0)).r;
                    float wave=sin(radius*2.6-t*1.8+sin(az*5+t))*.132+.058*sin(az*18+t*2+radius);
                    float lift=(.52*wamp+.36*_Audio.x+.24*_Audio.w+.56*sin(az*4+t*.46))*smoothstep(.18,1,abs(az));
                    float3 base=float3(sin(az)*radius,-1.32+.85*(wave+lift),cos(az)*radius);
                    float3 look=normalize(base-mul(unity_WorldToObject,float4(_WorldSpaceCameraPos,1)).xyz);
                    float3 across=normalize(cross(float3(0,1,0),look));
                    float h=(.03+.64*pow(amp,.9))*edge;
                    if (v.kind.y<.5)
                    {
                        float w=.0085+.006*body;
                        float y=d.y>0 ? d.y*h : d.y*h*.42;
                        p=base+across*(d.x*w)+float3(0,y,0);
                        color=lerp(half3(.25,.42,1),half3(1,.55,.42),saturate(.2+.9*amp*amp+.25*freq));
                        a=(.22+.9*amp)*edge;
                    }
                    else
                    {
                        float hp=(.03+.64*pow(peak,.9))*edge+.022;
                        float size=.012+.008*peak;
                        float3 up=cross(look,across);
                        p=base+float3(0,hp,0)+(across*d.x+up*d.y)*size;
                        color=lerp(half3(.62,.78,1),half3(1,.82,.74),peak);
                        a=(.3+.9*peak)*edge*smoothstep(.0,.05,peak-amp+.03);
                    }
                }
                else if (mode<1.5)
                {
                    float az=(s.x-.5)*5.8;
                    float depth=2.1+6.5*s.z;
                    float fall=frac(s.y+t*(.39+.29*s.z));
                    p=float3(sin(az)*depth,4.75-6*fall,cos(az)*depth);
                    p.x+=.12*sin(t+s.y*23)+.23*fall;
                    float h=.054+.18*s.z*s.z+.10*_Audio.z+.08*_Drums.z;
                    p.xy+=float2(.0045*d.x-.067*h*d.y,h*d.y);
                    color=lerp(half3(.32,.45,1),half3(1,.51,.73),s.z);
                    a=(.12+.38*_Audio.z+.22*_Drums.z+.24*_Audio.w+.33*s.z)*smoothstep(0,.27,abs(p.y/depth))*(1-smoothstep(.91,1,fall));
                }
                else
                {
                    float az=(frac(s.x+t*.047)-.5)*4.45;
                    float depth=2.18+4.5*s.y;
                    float angle=az*4-t*1.55;
                    float band=tex2Dlod(_SpectrumTex,float4(s.z,.5,0,0)).r;
                    float launch=_Params.z*(.44+.56*s.y);
                    float altitude=.185+.084*sin(angle)+.055*cos(az*6+t*.55)+.066*band;
                    altitude+=(s.z-.5)*(.25+.13*_Audio.y);
                    p=float3(sin(az)*depth,altitude*depth,cos(az)*depth);
                    p.x+=.09*sin(t*2+s.z*50);
                    p.y+=launch*.43+.06;
                    float3 origin=float3((s.x-.5)*.83,.01+s.z*.21,2.2+.32*s.y);
                    if (s.z<.34) p=lerp(p,origin,smoothstep(.08,.98,_Params.z));
                    float flap=.72+.69*sin(t*(8+4*s.z)+s.x*124)+.28*_Drums.y+.22*_Audio.w;
                    float size=(.045+.119*s.z*s.z)*(.94+.20*_Audio.x+.12*_Drums.y);
                    float tilt=.42*cos(angle)+.24*sin(s.y*45+t);
                    float2 wing=float2(v.kind.y*v.uv.x*cos(flap),d.y*.9+v.uv.x*.3);
                    p.xy+=size*float2(wing.x*cos(tilt)-wing.y*sin(tilt),wing.x*sin(tilt)+wing.y*cos(tilt));
                    p.z-=v.uv.x*sin(flap)*size;
                    color=lerp(half3(.51,.68,1),half3(1,.52,.21),smoothstep(.19,.65,s.z+.18*_Drums.w));
                    a=(.68+.44*band+.22*_Drums.y+.24*_Audio.w)*(1-smoothstep(1.72,2.22,abs(az)));
                }
                o.tint=half4(color,max(0,a)*_Params.y);
                o.uv=float3(v.uv,mode+(mode>2.5 ? v.kind.y*.5 : 0));
                o.pos=UnityObjectToClipPos(float4(p,1));
                return o;
            }

            half4 frag(Output i):SV_Target
            {
                float2 uv=i.uv.xy, d=uv*2-1;
                float glow;
                if (i.uv.z<.5) glow=exp2(-dot(d,d)*6);
                else if (i.uv.z>3.25) glow=exp2(-dot(d,d)*4.5)*1.3;
                else if (i.uv.z>2.5)
                {
                    // uv.y .296 is the waterline: a column above, a rippled, fading reflection below.
                    const float wl=.296;
                    float core=exp2(-d.x*d.x*5);
                    float above=uv.y>wl ? (.55+.45*(uv.y-wl)/(1-wl))*smoothstep(1,.9,uv.y) : 0;
                    float k=saturate((wl-uv.y)/wl);
                    float below=uv.y<=wl ? .34*(1-k)*(1-k)*(.55+.45*sin(k*38-_Params.x*5.5)) : 0;
                    glow=core*(above+below)+exp2(-abs(uv.y-wl)*70)*exp2(-d.x*d.x*1.5)*.9;
                }
                else if (i.uv.z<1.5) glow=exp2(-abs(d.x)*3)*(1-uv.y)*(1-uv.y);
                else
                {
                    float2 q=float2(uv.x,d.y);
                    float2 u=float2(q.x-.5,q.y-.23);
                    u.y-=u.x*.63;
                    float2 l=q-float2(.32,-.32);
                    l.y+=l.x*.27;
                    float edge=min(dot(u*u,float2(4.1,9.1)),dot(l*l,float2(8.6,11.6)));
                    float veins=abs(sin(atan2(q.y,q.x)*16+q.x*3));
                    glow=(1-smoothstep(.76,1,edge))*(.27+.77*veins+.34*edge)+.12*exp2(-edge);
                    glow+=.94*exp2(-q.x*36-abs(q.y)*4);
                }
                half3 c=max(0,i.tint.rgb*(glow*i.tint.a));
                if (_ABP_MusicPassthrough>.5 && _ABP_StraightAlpha>.5)
                {
                    half p=saturate(max(c.r,max(c.g,c.b)));
                    return half4(c*lerp(1.8,1.0,p),p);
                }
                return half4(c,0);
            }
            ENDCG
        }
    }
}
