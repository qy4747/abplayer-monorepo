Shader "Hidden/ABPlayer/MusicWorlds/EventHorizonDust"
{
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
            #include "MusicWorld.cginc"
            float4 _Hole, _Axis, _Bend;
            struct Input
            {
                float4 vertex : POSITION;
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

            // The outskirts of the disk pass underneath the listener. Grains drift along its rotation
            // and lean into the hole, which gives the distant giant a scale the eyes can measure.
            float3 path(float3 seed, float4 data, float clock)
            {
                float3 n = _Axis.xyz;
                float3 inward = normalize(_Hole.xyz - n * dot(_Hole.xyz, n));
                float3 along = cross(n, inward);
                float across = frac(seed.x + clock * lerp(.011, .03, data.x)) * 2 - 1;
                float depth = pow(seed.y, .8) * 26 - 7;
                float sag = (across * across) * (2 + depth * .12);
                float height = (seed.z - .5) * lerp(1.2, 4.2, data.y * data.y);
                return along * across * 17 + inward * (depth + sag) + n * (height - 1.55 - depth * .012);
            }

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float3 seed = v.vertex.xyz;
                float clock = MW_TIME;
                float3 p = path(seed, v.data, clock);
                float3 trail = path(seed, v.data, clock - .08 - .14 * _Bend.z) - p;
                if (dot(trail, trail) > 25) trail = 0;
                float3 eye = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz;
                float3 look = normalize(p - eye);
                float range = length(p - eye);
                float3 axis = length(trail) > 1e-4 ? normalize(trail) : float3(1, 0, 0);
                float3 wide = normalize(cross(look, axis));
                float size = lerp(.0035, .014, pow(v.data.z, 5)) * (1 + range * .05);
                p += wide * v.corner.y * size + (v.corner.x > 0 ? trail : 0) + axis * v.corner.x * size;
                o.pos = UnityObjectToClipPos(float4(p, 1));
                o.corner = v.corner;
                float heard = mwHeard(v.data.w * .9, range * .05);
                float sparkle = (.05 + .85 * heard * heard + .30 * MW_HIHAT * v.data.w) * (1 + MW_CHORUS);
                sparkle *= smoothstep(1.2, 3.2, range) * smoothstep(24, 9, range);
                half3 grainCol = lerp(_MW_ColorA.rgb, _MW_ColorC.rgb, saturate(v.data.w * .55 + MW_CHORD_CHANGE * .6));
                o.tint = lerp(grainCol, half3(1, .94, .86), saturate(v.data.w * .5 + MW_HIHAT * .45)) * sparkle * MW_FADE;
                return o;
            }
            half4 frag(Output i) : SV_Target
            {
                float fall = saturate(1 - i.corner.y * i.corner.y) * saturate(1 - i.corner.x * i.corner.x);
                return mwAdditive(i.tint * fall * fall);
            }
            ENDCG
        }
    }
}
