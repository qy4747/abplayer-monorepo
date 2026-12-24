Shader "Hidden/ABPlayer/MusicWorlds/WhaleSongLight"
{
    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite Off
            Blend One One, One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "WhaleSong.cginc"
            struct Input { float4 vertex : POSITION; float2 corner : TEXCOORD0; float4 data : TEXCOORD1; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Output { float4 pos : SV_POSITION; float2 corner : TEXCOORD0; half3 tint : COLOR; UNITY_VERTEX_OUTPUT_STEREO };
            // Moonlight through the swell. Every shaft listens to one band calmly without harsh flicker.
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float3 eye = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz;
                float3 top = float3(v.vertex.x, SURFACE, v.vertex.z), bottom = top + float3(-3.2, -26, -8);
                top.xz += .7 * float2(sin(MW_TIME * .21 + v.data.x * 9), cos(MW_TIME * .17 + v.data.y * 9));
                float h = v.corner.y * .5 + .5;
                float3 p = lerp(bottom, top, h), axis = normalize(top - bottom);
                float3 across = normalize(cross(axis, p - eye));
                p += across * v.corner.x * lerp(3.2, .8, h) * lerp(.3, 1, v.data.z);
                o.pos = UnityObjectToClipPos(float4(p, 1));
                o.corner = v.corner;
                float note = mwHeard(v.data.w * .85, .1);
                float drift = .5 + .5 * sin(MW_TIME * lerp(.2, .5, v.data.y) + v.data.x * 40);
                float range = distance(v.vertex.xz + float2(-1.6, -4), eye.xz);
                half3 shaftCol = lerp(_Moon, _Glow, saturate(.22 * MW_CHORD_CHANGE + .25 * MW_CHORUS));
                o.tint = shaftCol * (.05 * drift + .30 * note * note * (1 + 2.2 * MW_CHORUS) + .08 * MW_KICK) * (1 - .8 * MW_BUILD) *
                    smoothstep(1.5, 6, range) * seaClear(range) * MW_FADE;
                return o;
            }
            half4 frag(Output i) : SV_Target
            {
                float x = 1 - i.corner.x * i.corner.x, h = i.corner.y * .5 + .5;
                return mwAdditive(mwDither(i.tint * x * x * smoothstep(1, .9, h) * h * h, i.pos.xy));
            }
            ENDCG
        }
    }
}
