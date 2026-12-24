Shader "Hidden/ABPlayer/FerrofluidSpectrum"
{
    Properties
    {
        _SpectrumTex ("Spectrum", 2D) = "black" {}
        _ColorA ("Color A", Color) = (0.18, 0.72, 1, 1)
        _ColorB ("Color B", Color) = (1, 0.42, 0.16, 1)
    }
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
            #include "UnityCG.cginc"

            sampler2D _SpectrumTex;
            half4 _ColorA, _ColorB;
            float4 _Params, _Audio, _Drums;
            float _ABP_MusicPassthrough, _ABP_StraightAlpha;

            struct Input
            {
                float4 vertex : POSITION;  // x = needle index [0..1), y = height [0..1], z = side [-1..1]
                float2 uv : TEXCOORD0;
                float2 kind : TEXCOORD1;   // x = 0 spike, 1 floating droplet
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos : SV_POSITION;
                float3 uv : TEXCOORD0;     // z = kind
                half3 tint : COLOR;
                float amp : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                float u = v.vertex.x;
                float t = _Params.x;
                float fade = _Params.y;
                // A fixed magnetic compass: bass faces the listener (u = .5), treble sits behind the
                // sculpture, both flanks mirror. The layout never rotates, so a band is always in one place.
                float fromFront = abs(u - 0.5) * 2.0;
                float freq = lerp(0.02, 0.9, pow(fromFront, 0.8));
                float4 sp = tex2Dlod(_SpectrumTex, float4(freq, 0.5, 0, 0));
                float nb = tex2Dlod(_SpectrumTex, float4(saturate(freq + 0.03), 0.5, 0, 0)).r;
                float amp = saturate(sp.r * 0.75 + nb * 0.25);
                float peak = max(sp.g, amp);
                float body = sp.b;

                float angle = u * 6.2831853;
                float rx = 1.56, rz = 1.18;
                float3 ringPos = float3(sin(angle) * rx, -0.58, 3.96 + cos(angle) * rz);
                float3 radial = normalize(float3(sin(angle) / rx, 0.0, cos(angle) / rz));
                // Spikes turn to face the eye about their own axis, so the flanks never go edge-on.
                float3 eye = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz;
                float3 look = normalize(ringPos - eye);
                float3 side = normalize(cross(float3(0, 1, 0), look));
                float3 up = cross(look, side);

                half3 cold = _ColorA.rgb, warm = _ColorB.rgb;
                float y = v.vertex.y;
                float3 p;
                half3 col;
                float lum;
                if (v.kind.x < 0.5)
                {
                    // Rosensweig spike: a wide liquid foot that pinches to a needle tip and leans outwards.
                    float h = 0.045 + 0.6 * pow(amp, 0.9);
                    float taper = 0.06 + 0.94 * pow(1.0 - y, 1.6);
                    float halfW = (0.026 + 0.012 * body) * taper;
                    p = ringPos + side * (v.vertex.z * halfW)
                        + float3(0.0, y * h, 0.0)
                        + radial * (y * y * (0.05 + 0.08 * amp));
                    col = lerp(cold, warm, saturate(0.15 + 0.75 * amp + 0.18 * _Drums.w));
                    col = lerp(col, half3(0.86, 0.94, 1.0), y * y * 0.5 * amp);
                    lum = (0.2 + 0.95 * amp) * fade;
                }
                else
                {
                    // A droplet thrown off the tip hangs at the recent peak, then sinks back to the spike.
                    float hp = 0.045 + 0.6 * pow(peak, 0.9);
                    float size = 0.011 + 0.007 * peak;
                    float3 tip = ringPos + float3(0.0, hp + 0.03, 0.0) + radial * (0.05 + 0.08 * peak);
                    p = tip + (side * v.vertex.z + up * (y * 2.0 - 1.0)) * size;
                    col = lerp(half3(0.75, 0.88, 1.0), warm, 0.35 * peak);
                    lum = (0.25 + 0.9 * peak) * saturate((peak - amp) * 14.0 + 0.35) * fade;
                }

                o.pos = UnityObjectToClipPos(float4(p, 1));
                o.uv = float3(v.uv, v.kind.x);
                o.tint = col * lum;
                o.amp = amp;
                return o;
            }

            half4 frag(Output i) : SV_Target
            {
                half3 c;
                if (i.uv.z < 0.5)
                {
                    float x = i.uv.x * 2.0 - 1.0;
                    // Bright centre line with a darker liquid rim, glow pooled at the foot and the tip.
                    float core = exp2(-x * x * 7.0) + 0.25 * exp2(-x * x * 1.5);
                    float foot = smoothstep(0.0, 0.12, i.uv.y) * (0.55 + 0.45 * (1.0 - i.uv.y));
                    float tip = exp2(-pow((i.uv.y - 0.9) / 0.09, 2)) * (0.4 + 0.9 * i.amp);
                    c = i.tint * core * (foot + tip);
                }
                else
                {
                    float2 d = i.uv.xy * 2.0 - 1.0;
                    c = i.tint * exp2(-dot(d, d) * 4.0) * 1.4;
                }
                half3 toned = max(0, c / (1.0 + c * 0.45));
                if (_ABP_MusicPassthrough > 0.5 && _ABP_StraightAlpha > 0.5)
                {
                    half p = saturate(max(toned.r, max(toned.g, toned.b)));
                    return half4(toned * lerp(1.8, 1.0, p), p);
                }
                return half4(toned, 0);
            }
            ENDCG
        }
    }
}
