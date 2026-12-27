Shader "ABPlayer/RegisteredVenue"
{
    Properties
    {
        _MainTex ("Side and rear finishes", 2D) = "white" {}
        _SeatLight ("Calibrated photograph", 2D) = "black" {}
        _SeatDepth ("Seated visibility", 2D) = "white" {}
        _Walls ("Right, back and left lighting", 2D) = "black" {}
        _UseWalls ("Wall exposure", Float) = 1
        _Street ("Street beyond the window", Float) = 0
        _Projection ("Focal length and principal point", Vector) = (1,1,.5,.5)
        _VenueLighting ("Film tint and exposure", Vector) = (0,0,0,1)
        _BroadcastLive ("Programme live", Float) = 0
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
            sampler2D _MainTex, _SeatLight, _SeatDepth, _Walls;
            half _UseWalls, _Street;
            float4 _SeatDepth_TexelSize, _Projection;
            half4 _VenueLighting;
            half _BroadcastLive, _HideScreenHousing;
            float4 _ScreenHousingMin, _ScreenHousingMax;

            struct Input
            {
                float4 p:POSITION;
                float3 n:NORMAL;
                float4 uv:TEXCOORD0;
                half4 color:COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 p:SV_POSITION;
                float4 uv:TEXCOORD0;
                float3 ray:TEXCOORD1;
                half4 base:TEXCOORD2;
                half3 shine:TEXCOORD3;
                float3 world:TEXCOORD4;
                half3 normal:TEXCOORD5;
                float3 eye:TEXCOORD6;
                UNITY_VERTEX_INPUT_INSTANCE_ID
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_TRANSFER_INSTANCE_ID(v,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                if (_HideScreenHousing > 0.5h &&
                    v.p.x >= _ScreenHousingMin.x && v.p.x <= _ScreenHousingMax.x &&
                    v.p.y >= _ScreenHousingMin.y && v.p.y <= _ScreenHousingMax.y &&
                    v.p.z >= _ScreenHousingMin.z && v.p.z <= _ScreenHousingMax.z)
                {
                    o.p = float4(0,0,-2,1);
                    return o;
                }
                o.p = UnityObjectToClipPos(v.p);
                o.uv = v.uv;
                o.world = mul(unity_ObjectToWorld,v.p).xyz;
                o.normal = UnityObjectToWorldNormal(v.n);
                // Avoid dynamic eye-array indexing inside divergent material
                // branches in the Android multiview fragment shader.
                o.eye = _WorldSpaceCameraPos;
                o.ray = float3((v.p.xy-float2(0,1.25))*_Projection.xy,v.p.z);
                o.base = half4(4.0h*v.color.rgb*v.color.rgb,v.color.a);
                half3 view = normalize(ObjSpaceViewDir(v.p));
                half fresnel = 1.0h-saturate(dot(v.n,view));
                half spec = saturate(dot(reflect(-view,v.n),half3(-.44h,.77h,-.46h)));
                spec *= spec; spec *= spec; spec *= spec; spec *= spec;
                o.shine = (half3(.12h,.16h,.2h)*fresnel*fresnel + .28h*spec)*v.uv.w;
                return o;
            }

            // The entire street is one horizontal surface in metres. Markings
            // and reflected light continue under the sill as the viewer rises.
            half3 street(float2 p)
            {
                float stripe = abs(frac(p.y/.57+.5)-.5);
                float2 aa = max(fwidth(p),.002);
                half crossing = (1-smoothstep(1.56-aa.x,1.56+aa.x,abs(p.x+5.81))) *
                    (1-smoothstep(.134-aa.y,.134+aa.y,stripe*.57)) * step(p.y,9.82);
                half stopBar = (1-smoothstep(.08-aa.x,.08+aa.x,abs(p.x+1.22))) * step(p.y,9.82);
                half lane = 1-smoothstep(.047-aa.y,.047+aa.y,abs(abs(p.y-6.87)-.09));
                float wave = .5*sin(p.y*51+p.x*13+_Time.y)+.5*cos(p.y*73-p.x*19-_Time.y);
                // A clean patch of wet asphalt without cars, paint or window.
                float2 patchUV = float2(.547,.449)+float2(.057,.019) *
                    sin(p*float2(1.18,2.92)+float2(.042*wave,.13*wave));
                half3 asphalt = tex2Dlod(_SeatLight,float4(patchUV,0,1)).rgb;
                half3 lights = half3(.49,.24,.06)/(1+7*pow(abs(p.x+2.9+.05*wave),2)) +
                    half3(.06,.14,.23)/(1+3*p.x*p.x) +
                    half3(.44,.18,.03)/(1+10*pow(abs(p.x-7.41+.06*wave),2));
                half3 road = asphalt*.48h + lights*(.37h+.14h*wave);
                road = lerp(road,half3(.68,.46,.17),.59h*lane);
                road = lerp(road,half3(.54,.58,.6),max(stopBar,crossing)*(.66h+.056h*wave));
                float2 taxi = abs((p-float2(6.03,9.03))/float2(2.31,.61));
                half shadow = 1-smoothstep(.73,1.06,max(taxi.x,taxi.y));
                return road*(1-.83h*shadow);
            }

            half4 frag(Output i):SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(i);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                // The fixed screen aperture is always opaque black behind the film.
                half tag = i.uv.z;
                if (tag < -.5h && tag > -1.5h) return half4(0,0,0,1);
                // Keep indicator faces and window highlights visible at night.
                half practical = tag < -1.5h && tag > -3.5h ? .16h : .036h;
                half exposure = _VenueLighting.a*ABPHouseLight(practical);
                // The studio's baked mask was calibrated for a uniform colour wash.
                // Let the desk and wall finishes receive directional light too,
                // keeping the luminous signs and meter faces on their own circuit.
                half receive = i.base.a;
                if (ABPFilmActive() && _Street < .5h && (tag >= -.5h || tag < -4.5h))
                    receive = .52h + 1.3h*receive;
                if (tag >= -.5h || tag < -4.5h)
                    receive += _ABPFilmImmersion * (_Street > .5h ? .58h : .30h);
                half3 lighting = ABPVenueLight(i.world,i.normal,i.uv.w,_VenueLighting.rgb,i.eye)*receive;
                UNITY_BRANCH if (tag < -3.5h)
                {
                    if (tag > -4.5h)
                    {
                        float2 road = float2(i.ray.x/_Projection.x,i.ray.z);
                        half3 spill = _VenueLighting.rgb;
                        if (ABPFilmActive())
                        {
                            float2 ripples = float2(sin(road.y*46+road.x*9+_Time.y), cos(road.x*33-road.y*17-_Time.y));
                            float3 wet = UnityObjectToWorldNormal(normalize(float3(.045*ripples.x,1,.075*ripples.y)));
                            spill = ABPFilmDiffuse(i.world,wet) + 3.2h*ABPFilmSheen(i.world,wet,.20,i.eye);
                        }
                        return half4(street(road)*exposure + (.027h+.052h*_ABPFilmImmersion)*spill,1);
                    }
                    half3 local = i.base.rgb;
                    if (tag < -8.5h)
                        local *= tex2D(_SeatLight,i.uv.xy).rgb*3.1h;
                    else if (tag < -7.5h)
                        local *= tex2D(_MainTex,.01+i.uv.xy*.48+float2(0,.5)).rgb;
                    else if (tag < -6.5h)
                        local *= 1.63h * tex2D(_SeatLight,i.uv.xy).rgb;
                    return half4((local+.31h*i.shine)*exposure+lighting*(.009h+.21h*local),1);
                }
                float z = max(i.ray.z,.02);
                float2 uv = _Projection.zw + i.ray.xy/z;
                float2 dx = ddx(uv)*.79, dy = ddy(uv)*.79;
                float2 border = min(uv,1.0-uv);
                half weight = smoothstep(0,.035,min(border.x,border.y))*step(.09,i.ray.z);
                // Keep the previous desk, window, taxi and coffee cup out of
                // the plate when independent geometry uncovers the background.
                float2 px = float2(6,1186)+float2(1348,-1348)*uv;
                if (_Street > .5h)
                    weight *= smoothstep(99,108,px.x) * (1-smoothstep(1250,1262,px.x))
                        * (1-smoothstep(520,529,px.y));
                else
                    weight *= 1-smoothstep(482,489,px.y);
                half3 c = i.base.rgb * lerp(1.0h,tex2D(_MainTex,i.uv.xy).rgb,saturate(tag));
                // Three adjacent 90-degree camera views. Build derivatives from
                // the face-local coordinates, never across the atlas boundaries.
                float3 v = float3(i.ray.xy/_Projection.xy,i.ray.z);
                float d = max(.001,max(abs(v.x),-v.z));
                float3 direction = v/d;
                float3 fx=ddx(direction), fy=ddy(direction);
                UNITY_BRANCH if (v.z < d && weight < 1 && _UseWalls > 0)
                {
                    float side = v.x>0 ? -1.0 : 1.0;
                    float3 u = -v.z>abs(v.x) ? float3(-.5,0,0) : float3(0,0,side*.5);
                    float face = -v.z>abs(v.x) ? 1 : side+1;
                    float2 st = .5+float2(dot(u,direction),direction.y*.4);
                    half visible = 1-smoothstep(.435,.50,abs(st.y-.5));
                    float2 wallUV = float2((face+clamp(st.x,.002,.998))/3,st.y);
                    half3 surround = tex2Dgrad(_Walls,wallUV,float2(dot(u,fx)/3,fx.y*.4),
                        float2(dot(u,fy)/3,fy.y*.4)).rgb;
                    c = lerp(c,1.60h*surround,visible*_UseWalls);
                }
                UNITY_BRANCH if (weight > 0)
                {
                    float2 depth = tex2Dlod(_SeatDepth,float4(uv,0,0)).rg;
                    float delta = z/(1.0+z)-depth.r;
                    float off = depth.g*255.0-128.0;
                    half repair = step(.03,delta)*step(1.5,abs(off));
                    float2 shift = abs(off)>64.5 ? float2(0,off-sign(off)*64.0) : float2(off,0);
                    float2 src = uv+repair*shift*_SeatDepth_TexelSize.xy;
                    half3 photo = tex2Dgrad(_SeatLight,src,dx,dy).rgb;
                    weight *= max(1-smoothstep(.007,.019,delta),repair);
                    c = lerp(c,1.63h*photo,weight);
                }
                // Tags identify individual faces. No second video, per-lamp scripts
                // or additional transparent surface between the eye and the film.
                UNITY_BRANCH if (tag < -1.5h)
                {
                    if (tag > -2.5h)
                        c *= lerp(.042h,1.48h,_BroadcastLive);
                    else if (tag > -3.5h)
                    {
                        float band = floor(i.uv.x*8.0);
                        float level = .54+.23*sin(5.1*_Time.y+band)+.12*cos(8.3*_Time.y-band*2);
                        half bar = step(i.uv.y,level)*step(.22,frac(i.uv.x*8))*step(.13,frac(i.uv.y*6));
                        c += lerp(half3(.014,.46,.18),half3(.84,.38,.05),step(.72,i.uv.y))*bar*_BroadcastLive;
                    }
                }
                c += i.shine*(1-.86h*weight);
                return half4(c*exposure+lighting*(.008h+.24h*c),1);
            }
            ENDCG
        }
    }
}
