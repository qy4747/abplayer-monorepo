Shader "Hidden/ABPlayer/MusicWorlds/EventHorizonArc"
{
    SubShader
    {
        Tags { "Queue"="Transparent+1" "RenderType"="Transparent" }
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

            struct Input
            {
                float4 vertex : POSITION; // x = normalized bar index [0..1], y = corner [-1..1] height, z = corner [-1..1] width
                float2 uv : TEXCOORD0;
                float2 kind : TEXCOORD1;  // x = 0 bar of infalling grains, 1 falling peak marker
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos : SV_POSITION;
                float3 uv : TEXCOORD0;    // z = kind
                half3 tint : COLOR;
                float2 level : TEXCOORD1; // x = level, y = height in metres (negative under the baseline)
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                float u = v.vertex.x;
                float sym = abs(u * 2.0 - 1.0);
                float band = lerp(0.03, 0.88, pow(sym, 0.85));
                // Sound leaves the centre and reaches the far ends of the arc a quarter second later.
                float delay = 0.015 + sym * 0.24;
                float amp = mwSpectrum(band, delay) * 0.65 + mwSpectrum(saturate(band + 0.04), delay + 0.03) * 0.35;
                float peak = max(amp, mwSpectrumPeak(band, delay, 0.85));
                float edgeFade = smoothstep(0.0, 0.12, u) * smoothstep(1.0, 0.88, u);

                // Gently curved gravitational telemetry arc below the horizon.
                float angle = (u - 0.5) * 1.38;
                float radius = 7.4;
                float arcDip = -0.34 * cos(angle * 1.4);
                float reach = 1.2 * (0.85 + 0.15 * MW_CHORUS) * edgeFade;
                float barH = 0.03 + reach * pow(saturate(amp), 0.92);
                float3 center = float3(sin(angle) * radius, -1.28 + arcDip, cos(angle) * radius);
                float3 tangent = normalize(float3(cos(angle), 0.0, -sin(angle)));

                half3 cool = lerp(_MW_ColorC.rgb, half3(0.76, 0.88, 1.0), 0.35);
                half3 warm = lerp(_MW_ColorA.rgb, half3(1.0, 0.82, 0.58), 0.35);
                float3 p;
                half3 col;
                float lum, y;
                if (v.kind.x < 0.5)
                {
                    // Tall above the baseline with a short, dim reflection underneath.
                    y = v.vertex.y > 0.0 ? v.vertex.y * barH : v.vertex.y * barH * 0.32;
                    p = center + tangent * (v.vertex.z * 0.03) + float3(0, y, 0);
                    col = lerp(cool, warm, saturate(amp * 0.85 + 0.2 * MW_CHORUS + 0.2 * MW_CHORD_CHANGE));
                    lum = (0.3 + 1.4 * amp) * edgeFade * (1.0 - 0.32 * MW_BUILD);
                }
                else
                {
                    // A thin marker that rests on the recent maximum and falls back onto the bar.
                    float capY = 0.03 + reach * pow(saturate(peak), 0.92) + 0.022;
                    y = capY + v.vertex.y * 0.0085;
                    p = center + tangent * (v.vertex.z * 0.034) + float3(0, y, 0);
                    col = lerp(half3(0.85, 0.92, 1.0), warm, 0.5);
                    lum = (0.35 + 0.9 * peak) * edgeFade * saturate((peak - amp) * 10.0 + 0.4) * (1.0 - 0.32 * MW_BUILD);
                }

                o.pos = UnityObjectToClipPos(float4(p, 1));
                o.uv = float3(v.uv, v.kind.x);
                o.tint = col * lum * MW_FADE;
                o.level = float2(amp, y);
                return o;
            }

            half4 frag(Output i) : SV_Target
            {
                float x = 1.0 - abs(i.uv.x * 2.0 - 1.0);
                if (i.uv.z > 0.5)
                {
                    float yy = 1.0 - abs(i.uv.y * 2.0 - 1.0);
                    return mwAdditive(mwTone(i.tint * smoothstep(0.0, 0.4, x) * smoothstep(0.0, 0.6, yy) * 1.6));
                }
                float h = i.level.y;
                half3 c;
                if (h >= 0.0)
                {
                    // Stacked grains, a constant 3.6 cm apart however tall the bar grows.
                    float cell = frac(h / 0.036);
                    float grain = smoothstep(0.0, 0.18, cell) * smoothstep(1.0, 0.72, cell);
                    float core = smoothstep(0.0, 0.55, x);
                    c = i.tint * core * (0.25 + 0.95 * grain);
                }
                else
                {
                    float fall = saturate(-h / max(0.01, 0.32 * (0.03 + 1.2 * i.level.x)));
                    c = i.tint * smoothstep(0.0, 0.9, x) * 0.28 * (1.0 - fall) * (1.0 - fall);
                }
                float baseline = exp2(-abs(h) * 160.0) * 0.6;
                return mwAdditive(mwTone(c + i.tint * baseline));
            }
            ENDCG
        }
    }
}
