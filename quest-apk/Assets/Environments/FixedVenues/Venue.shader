Shader "ABPlayer/FixedVenue"
{
    Properties
    {
        _MainTex ("Baked surfaces", 2D) = "white" {}
        _SeatLight ("Seated lighting", 2D) = "black" {}
        _DeskLight ("Downward lighting", 2D) = "black" {}
        _SeatDepth ("Seated visibility", 2D) = "white" {}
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
            sampler2D _MainTex, _SeatLight, _SeatDepth, _DeskLight;
            half4 _VenueLighting;
            half _HideScreenHousing;
            float4 _ScreenHousingMin, _ScreenHousingMax;
            float4 _SeatDepth_TexelSize;
            struct Vertex
            {
                float4 p:POSITION;
                half3 n:NORMAL;
                float4 uv:TEXCOORD0;
                half4 color:COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Varyings
            {
                float4 p:SV_POSITION;
                float2 uv:TEXCOORD0;
                half4 base:TEXCOORD4;
                half3 shine:TEXCOORD1;
                float3 projected:TEXCOORD2;
                float4 receiver:TEXCOORD3;
                half4 finish:TEXCOORD5;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Varyings vert(Vertex v)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Varyings,o);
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
                o.uv = v.uv.xy;
                // Seat-space lighting stays on each surface as either eye moves.
                // 80 degree vertical field, 3:2, 1.3 degree downward pitch.
                float3 p = v.p.xyz - float3(0,1.25,0);
                float2 yz = float2(.9997426*p.y + .0226873*p.z, -.0226873*p.y + .9997426*p.z);
                o.projected = float3(p.x*.3972512, yz.x*.5958768, yz.y);
                // Irradiance is square-root encoded for precision in dark walnut and velvet.
                half3 lit = v.color.rgb * v.color.rgb * 4.0h;
                half3 view = normalize(ObjSpaceViewDir(v.p));
                half rim = 1.0h - saturate(dot(view, v.n));
                half3 r = reflect(-view, v.n);
                half glint = saturate(dot(r, half3(-.541h,.713h,-.446h)));
                glint *= glint;
                glint *= glint;
                glint *= glint;
                glint *= glint;
                o.receiver = float4(mul(unity_ObjectToWorld,v.p).xyz, v.color.a);
                o.finish = half4(UnityObjectToWorldNormal(v.n),v.uv.w);
                // Keep the baked material colour available for the new light
                // even when the original venue exposure has been turned down.
                half exposure = lerp(_VenueLighting.a,.61h,_ABPFilmImmersion);
                o.base = half4(lit * exposure, v.uv.z);
                o.shine = ((.12h*rim*rim + .62h*glint)*half3(1,.83,.64)*exposure)*v.uv.w;
                return o;
            }
            half4 frag(Varyings i):SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                // ScreenHousing's black backing still writes depth and the
                // letterbox bars. Other negative tags are real desk objects.
                UNITY_BRANCH if (i.base.a == -1.0h) return half4(0,0,0,1);
                // The baked material above retains .61 exposure for film bounce.
                // Scale just the static light back to the slider's actual level.
                half house = ABPHouseLight(.046h) * lerp(1,_VenueLighting.a/.61h,_ABPFilmImmersion);
                i.shine *= house;
                half receive = lerp(i.receiver.w,.40h+1.35h*i.receiver.w,_ABPFilmImmersion);
                half3 bounce = receive * ABPVenueLight(i.receiver.xyz,i.finish.xyz,i.finish.w,_VenueLighting.rgb);
                i.shine += .12h*bounce*i.finish.w;
                half3 tex = tex2D(_MainTex, i.uv).rgb;
                if (i.base.a < -5.5h) return half4(i.base.rgb*house+i.shine*.42h+bounce*.045h,1);
                half3 surface = lerp(half3(1,1,1), tex, saturate(i.base.a))*i.base.rgb;
                if (i.base.a > 2.5h && i.base.a < 3.5h) return half4(surface*house+i.shine+bounce*(.015h+.42h*surface),1);
                float z = max(i.projected.z,.02);
                float2 pos = i.projected.xy / z;
                float2 uv = pos + .5;
                float2 lookup = tex2D(_SeatDepth, float2(uv.x,.375+uv.y*.625)).rg;
                float delta = z/(1.0+z) - lookup.r;
                float offset = lookup.g*255.0 - 128.0;
                half fill = step(.03,delta) * step(1.5,abs(offset));
                if (i.base.a > 1.5h && (i.base.a < 2.5h || z < .99)) fill = 0;
                float2 shift = abs(offset)>64.5 ? float2(0, (offset-sign(offset)*64.0)*1.6) : float2(offset,0);
                float2 mapped = uv + shift*_SeatDepth_TexelSize.xy*fill;
                half visible = max(1-smoothstep(.006,.015,delta),fill*.97h)*step(.13,i.projected.z);
                // Continue the marble at the same depth behind the desk objects.
                if (i.base.a > 3.5h && z > 1.25 && pos.y < -.166)
                {
                    float side = pos.x < 0 ? -1 : 1;
                    float start = side < 0 ? .157 : .137;
                    if (abs(pos.x) > start && abs(pos.x) < .371)
                    {
                        mapped = float2(.5+side*abs(2*start-abs(pos.x)),uv.y);
                        visible = 1;
                    }
                }
                float2 gx = ddx(uv), gy = ddy(uv);
                half3 detail = tex2Dgrad(_SeatLight, mapped, gx, gy).rgb;
                // The rail and writing surface meet behind the cup. Use clean
                // wood from the same row, clear of both the folder and plaque.
                UNITY_BRANCH if (i.base.a > 3.5h && z < 1.25 && z > .696 && pos.x > .123 && pos.x < .27)
                {
                    half grainWeight = smoothstep(.123,.146,pos.x)*(1-smoothstep(.227,.27,pos.x))*
                        smoothstep(.696,.749,z)*smoothstep(-.404,-.379,pos.y);
                    float2 grain = float2(.576+abs(pos.x-.194)*.83,uv.y);
                    // Undo the seat camera pitch to keep the contact shadow on
                    // the desk below the cup, including on its far side.
                    float2 onDesk=float2(i.projected.x/.3972512,.9997426*z+.0226873*i.projected.y/.5958768);
                    float2 d=onDesk-float2(.345,.76);
                    half shadow=.16h+.71h*smoothstep(.0008,.0078,dot(d,d));
                    detail = lerp(detail,tex2Dgrad(_SeatLight,grain,gx,gy).rgb*shadow,grainWeight);
                    visible = max(visible,grainWeight);
                }
                half edge = 1-smoothstep(.435,.499,max(abs(pos.x),pos.y));
                // Co-located desk camera, 29 degree pitch, vertical field 72 degrees.
                // Calculate gradients outside the branch, skip the fourth fetch above the tabletop.
                float2 ray = (mapped-.5) * float2(2.517299,1.678199);
                float denominator = max(.1,.88539 - .46484*ray.y);
                float2 desk = float2(.44241*ray.x,.68819*(.88539*ray.y+.46484)) / denominator;
                float2 dx = ddx(desk), dy = ddy(desk);
                UNITY_BRANCH if(pos.y < -.382)
                {
                    half amount = smoothstep(.382,.492,-pos.y);
                    half3 nearLight = tex2Dgrad(_DeskLight,desk+.5,dx,dy).rgb;
                    detail = lerp(detail,nearLight,amount);
                    edge *= 1-smoothstep(.426,.49,max(abs(desk.x),abs(desk.y)));
                }
                half weight = visible*edge;
                half3 shaded = lerp(surface, detail*(1.52h*lerp(_VenueLighting.a,.61h,_ABPFilmImmersion)), weight);
                half3 result = shaded*house + i.shine*(1-.83h*weight) + bounce*(.015h+.42h*shaded);
                return half4(result * step(-.5h,i.base.a),1);
            }
            ENDCG
        }
    }
}
