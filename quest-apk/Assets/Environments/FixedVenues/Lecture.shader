Shader "ABPlayer/Lecture"
{
    Properties
    {
        _MainTex ("Desk, paper, weave, terrazzo", 2D) = "white" {}
        _Boards ("Chalkboards, campus, notices", 2D) = "white" {}
        _SunDepth ("Baked daylight", 2D) = "white" {}
        _Window ("Window projection", Vector) = (.32,.38,5.25,12)
        _VenueLighting ("Film tint and exposure", Vector) = (0,0,0,1)
        _HideScreenHousing ("Hide fixed screen housing", Float) = 0
        _ScreenHousingMin ("Screen housing min", Vector) = (0,0,0,0)
        _ScreenHousingMax ("Screen housing max", Vector) = (0,0,0,0)
    }
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"
            #include "../EnvironmentFilmLight.cginc"
            sampler2D _MainTex, _Boards, _SunDepth;
            float4 _SunDepth_TexelSize, _Window, _ScreenHousingMin, _ScreenHousingMax;
            half4 _VenueLighting;
            half _HideScreenHousing;
            struct Input
            {
                float4 p:POSITION;
                half3 normal:NORMAL;
                float4 uv:TEXCOORD0;
                half4 color:COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos:SV_POSITION;
                float3 uv:TEXCOORD0;
                float3 sun:TEXCOORD1;
                half4 base:TEXCOORD2;
                half4 light:TEXCOORD3;
                half3 reflection:TEXCOORD4;
                float3 world:TEXCOORD5;
                half4 finish:TEXCOORD6;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                if (_HideScreenHousing > 0.5h &&
                    v.p.x >= _ScreenHousingMin.x && v.p.x <= _ScreenHousingMax.x &&
                    v.p.y >= _ScreenHousingMin.y && v.p.y <= _ScreenHousingMax.y &&
                    v.p.z >= _ScreenHousingMin.z && v.p.z <= _ScreenHousingMax.z)
                {
                    o.pos = float4(0,0,-2,1);
                    return o;
                }
                o.pos=UnityObjectToClipPos(v.p);
                o.uv=v.uv.xyz;
                o.base=half4(v.color.rgb*v.color.rgb*4,v.color.a);
                o.world=mul(unity_ObjectToWorld,v.p).xyz;
                o.finish=half4(UnityObjectToWorldNormal(v.normal),v.uv.w);
                float3 p=v.p.xyz;
                float x=p.x+_Window.z;
                o.sun=float3(.5+(p.z-x*_Window.x)/_Window.w,2*(p.y+x*_Window.y)/_Window.w,(x+.25)/_Window.w);
                half3 n=v.normal;
                half3 key=normalize(half3(-1,_Window.y,-_Window.x));
                half3 eye=normalize(ObjSpaceViewDir(v.p));
                half3 ray=reflect(-eye,n);
                half rim=1-saturate(dot(n,eye));
                half sheen=saturate(dot(ray,key));
                sheen*=sheen; sheen*=sheen; sheen*=sheen; sheen*=sheen;
                half sky=saturate(.49h-.091h*p.x)*(.55h+saturate(-n.x)+.62h*saturate(n.y));
                half down=saturate(n.y*.63h+.37h);
                half wall=saturate((p.z-3.95h)*1.4h)*saturate(n.z*-.95h);
                half wash=wall*saturate(1-abs(abs(p.x)-3.56h)*.65h)*saturate(1-abs(p.y-3.10h)*.63h);
                half3 fill=half3(.145,.152,.178)+sky*half3(.31,.46,.65)
                    +down*half3(.30,.263,.22)+wall*half3(.32,.29,.23)
                    +wash*half3(.52,.46,.32);
                o.light=half4(fill,saturate(dot(n,key)));
                o.reflection=(rim*rim*.14h+sheen*.48h)*v.uv.w*half3(1,.91,.81);
                return o;
            }
            half daylight(float3 s,half cosine)
            {
                float2 e=_SunDepth_TexelSize.xy*1.1;
                float4 z;
                z.x=tex2Dlod(_SunDepth,float4(s.xy+e*float2(.87,.37),0,0)).r;
                z.y=tex2Dlod(_SunDepth,float4(s.xy-e*float2(.87,.37),0,0)).r;
                z.z=tex2Dlod(_SunDepth,float4(s.xy+e*float2(.37,-.87),0,0)).r;
                z.w=tex2Dlod(_SunDepth,float4(s.xy-e*float2(.37,-.87),0,0)).r;
                float bias=.0008+.0018*(1-cosine);
                return dot(smoothstep(s.z-bias-.00065,s.z-bias+.00065,z),float4(.25,.25,.25,.25));
            }
            half4 frag(Output i):SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                if(i.uv.z<-.5) return half4(0,0,0,1);
                half3 albedo=i.base.rgb;
                if(i.uv.z>1.5) albedo*=tex2D(_Boards,i.uv.xy).rgb;
                else if(i.uv.z>.5) albedo*=tex2D(_MainTex,i.uv.xy).rgb;
                if(i.base.a<.5h) return half4(albedo*_VenueLighting.a*ABPHouseLight(.003h),1);
                half sun=0;
                UNITY_BRANCH if(i.light.w>.025h && i.sun.y<.63 && abs(i.sun.x-.5)<.439)
                    sun=i.light.w*daylight(i.sun,i.light.w);
                // Shut out the direct sun and the view through the windows.
                // Keep a little diffuse fill without a bright daytime floor patch.
                half3 light=i.light.rgb*ABPHouseLight(.023h)+half3(3.42,2.34,1.18)*sun*ABPHouseLight(.001h);
                half3 color=(albedo*light+i.reflection*ABPHouseLight(.014h))*_VenueLighting.a;
                half3 film=ABPVenueLight(i.world,i.finish.xyz,i.finish.w,_VenueLighting.rgb);
                return half4(color+film*(albedo*.18h+.006h)*(1+.47h*_ABPFilmImmersion),1);
            }
            ENDCG
        }
    }
}
