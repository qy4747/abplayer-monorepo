Shader "Hidden/ABPlayer/MusicWorlds/LightForestWords"
{
    SubShader
    {
        Tags { "Queue"="Transparent+2" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite Off
            Blend One One, One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "MusicWorld.cginc"
            float _Old;
            struct Input
            {
                float4 vertex : POSITION;   // plate UV
                float2 corner : TEXCOORD0;
                float4 data : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos : SV_POSITION;
                float2 corner : TEXCOORD0;
                half3 tint : COLOR;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.corner = v.corner;
                float2 uv = v.vertex.xy;
                float ink = _Old > .5 ? tex2Dlod(_MW_PlateOld, float4(uv, 0, 1)).r * _MW_ExtentOld.z
                    : tex2Dlod(_MW_Plate, float4(uv, 0, 1)).r * _MW_Extent.z;
                float t = MW_TIME, age = _MW_Line.x;
                // Lamps gather left to right in the order the line is sung, and leave the same way.
                float order = (uv.x - .5) / max(.02, _Old > .5 ? _MW_ExtentOld.x : _MW_Extent.x) * .5 + .5;
                float settle = _Old > .5 ? 1 : saturate(age * 1.25 - order * .55 - v.data.x * .3);
                settle = 1 - pow(1 - settle, 3);
                float leave = saturate(((_Old > .5 ? age : -_MW_Line.z) + .12 - order * .2 - v.data.x * .12) * 1.6);
                o.tint = 0;
                if (ink < .12 || settle <= 0 || leave >= 1) { o.pos = float4(0, 0, 0, 1); return o; }

                float angle = (uv.x - .5) * 1.86;
                float radius = 4.7;
                float lift = mwHeard(abs(uv.x - .5) * 1.7, abs(uv.x - .5) * .7);
                float3 home = float3(sin(angle) * radius, .3 + (uv.y - .5) * 2.18, cos(angle) * radius);
                home.y += lift * .1 * (uv.y - .3);
                home *= 1 - .03 * lift * MW_CHORUS;

                // Scatter around each stroke so a long line doesn't fill the space between words.
                float3 p = home + (v.data.yzw - .5) * float3(.56, .34, .5) * (1 - settle);
                float swirl = (1 - settle) * 2.2;
                p.xz += float2(sin(swirl * 3 + v.data.y * 6), cos(swirl * 3 + v.data.z * 6)) * (1 - settle) * settle * .45;

                // Finished words drift a little and fade where they were, instead of blowing across the room.
                float3 wind = normalize(home) * lerp(-1.2, 1.4, v.data.w) + (v.data.yzw - .5) * 2.4 + float3(0, .5, 0);
                p += wind * leave * .2;

                float sung = _Old > .5 ? 1 : smoothstep(order - .05, order + .05, _MW_Line.y * 1.08);
                half whiteMix = (_MW_Line.w > .5 && _ABP_StraightAlpha > .5) ? .64 : .85;
                half3 tint = lerp(mwPalette(.15 + order * .8), half3(1, .95, .88), lerp(.18, whiteMix, sung));
                float power = lerp(.5, 1.5, sung) * (1 + .6 * lift) * smoothstep(.12, .5, ink);
                power *= settle * (1 - leave) * (1 - leave) * (1 - .25 * MW_BUILD);
                tint *= power * 1.65 * MW_FADE;
                float size = lerp(.03, .026, settle);
                o.pos = UnityObjectToClipPos(float4(mwSprite(p, v.corner, size, tint), 1));
                o.tint = tint;
                return o;
            }
            half4 frag(Output i) : SV_Target
            {
                float d = dot(i.corner, i.corner), fall = saturate(1 - d);
                return mwAdditive(mwTone(i.tint * (smoothstep(.2, .1, d) + fall * fall * fall * .3)));
            }
            ENDCG
        }
    }
}
