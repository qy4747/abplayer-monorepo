Shader "Hidden/ABPlayer/MusicWorlds/WhaleSongRibbon"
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
            #include "WhaleSong.cginc"

            float _RibbonMode; // 0 = bioluminescent water ribbon mesh, 1 = silver fish shoal spectrum points

            struct Input
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                float4 data : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                half3 tint : COLOR;
                float extra : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float bandOf(float u)
            {
                // Symmetric wing layout: warm bass anchors the centre, mids & highs glide outward.
                return lerp(0.03, 0.88, pow(abs(u * 2.0 - 1.0), 0.82));
            }

            float bandAt(float u, float t, float delay)
            {
                float band = bandOf(u);
                float a = mwSpectrum(band, delay);
                float b = mwSpectrum(saturate(band + 0.045), delay + 0.03);
                float c = mwSpectrum(saturate(band - 0.045), delay + 0.03);
                float v = a * 0.54 + (b + c) * 0.23;
                // A slow current keeps the water alive in silence without masking what the music does.
                float swell = 0.05 + 0.04 * sin(u * 12.0 - t * 1.4);
                return saturate(v * (0.92 + 0.16 * MW_CHORUS) + swell * (0.3 + 0.3 * MW_SCORE_ENERGY));
            }

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float t = MW_TIME;

                if (_RibbonMode < 0.5)
                {
                    // Flowing deep-sea ribbon curved gently below the lyrics.
                    float u = v.uv.x;
                    float row = v.uv.y; // 0 = lower mirror edge, 0.5 = spine, 1 = upper crest
                    float angle = (u - 0.5) * 1.72;
                    float edgeFade = smoothstep(0.0, 0.14, u) * smoothstep(1.0, 0.86, u);
                    float amp = bandAt(u, t, 0.02 + abs(u - 0.5) * 0.12);
                    float wave = sin(u * 16.0 - t * 1.75) * 0.055 + cos(u * 9.0 + t * 0.95) * 0.035;
                    float heightSpan = (0.06 + 0.72 * amp) * edgeFade;
                    float yOff = (row - 0.42) * heightSpan * (row >= 0.42 ? 1.35 : 0.72);
                    float radius = 6.75 + 0.24 * sin(u * 8.0 - t * 0.7) - 0.16 * amp * edgeFade;
                    float3 p = float3(sin(angle) * radius, -1.32 + wave + yOff, cos(angle) * radius);

                    half3 baseCol = lerp(_Moon, _Glow, saturate(0.25 + 0.55 * amp + 0.25 * MW_CHORD_CHANGE));
                    half3 crestCol = lerp(baseCol, _MW_ColorA.rgb, saturate(0.32 * MW_CHORUS + 0.22 * MW_CHORD_CHANGE));
                    float spine = exp(-pow((row - 0.44) / 0.18, 2));
                    float topRim = smoothstep(0.72, 1.0, row);
                    float lum = (0.14 + 0.88 * amp) * (0.35 + 0.85 * spine + 0.65 * topRim) * edgeFade;
                    o.pos = UnityObjectToClipPos(float4(p, 1));
                    o.uv = float2(u, row);
                    o.tint = crestCol * lum * (1.0 - 0.35 * MW_BUILD) * MW_FADE;
                    o.extra = amp;
                }
                else
                {
                    // Bioluminescent shoal of tiny glowing fish gliding along the spectrum current.
                    float dir = v.data.w > 0.5 ? 1.0 : -1.0;
                    float u = frac(v.vertex.x + dir * t * lerp(0.014, 0.042, v.data.x));
                    float angle = (u - 0.5) * 1.78;
                    float edgeFade = smoothstep(0.0, 0.12, u) * smoothstep(1.0, 0.88, u);
                    float amp = bandAt(u, t, 0.015 + v.data.y * 0.08);
                    // Fish are flung up to the recent crest and drift back down, so peaks linger as a scattered shoal.
                    float crest = max(amp, mwSpectrumPeak(bandOf(u), 0.015 + v.data.y * 0.08, 0.55 + 0.4 * v.data.z));
                    float wave = sin(u * 16.0 - t * 1.75) * 0.055;
                    float schoolY = (v.vertex.y - 0.32) * (0.16 + 0.92 * crest) * edgeFade;
                    float flutter = sin(t * (3.2 + 3.0 * v.data.z) + v.vertex.z * 40.0) * 0.035;
                    float radius = 6.55 + (v.vertex.z - 0.5) * 0.72 - 0.14 * amp;
                    float3 p = float3(sin(angle) * radius, -1.28 + wave + schoolY + flutter, cos(angle) * radius);

                    half3 fishCol = lerp(_Glow, half3(0.88, 0.98, 1.0), saturate(v.data.y * 0.65 + amp * 0.45));
                    fishCol = lerp(fishCol, _MW_ColorA.rgb, saturate(0.28 * MW_CHORUS + 0.25 * MW_CHORD_CHANGE * v.data.x));
                    float power = (0.18 + 1.35 * amp) * (0.45 + 0.55 * v.data.z) * edgeFade * (1.0 - 0.35 * MW_BUILD);
                    float size = lerp(0.015, 0.03, v.data.y) * (0.85 + 0.55 * amp);

                    // Stretch slightly along swim direction so each spark reads like a tiny darting fish.
                    float3 eye = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz;
                    float3 look = normalize(p - eye);
                    float3 swim = normalize(float3(cos(angle) * dir, 0.15 * cos(t * 2.0 + v.data.z * 20.0), -sin(angle) * dir));
                    float3 across = normalize(cross(look, swim));
                    float3 worldPos = p + swim * (v.uv.x * size * 2.2) + across * (v.uv.y * size * 0.68);
                    o.pos = UnityObjectToClipPos(float4(worldPos, 1));
                    o.uv = v.uv;
                    o.tint = fishCol * power * MW_FADE;
                    o.extra = 1.0;
                }
                return o;
            }

            half4 frag(Output i) : SV_Target
            {
                if (_RibbonMode < 0.5)
                {
                    // Soft light ripples running along the current, never across it (fine stripes shimmer in a headset).
                    float t = MW_TIME;
                    float fil = 0.72 + 0.28 * sin(i.uv.x * 23.0 - t * 1.1 + sin(i.uv.x * 7.0 + t * 0.6) * 1.8);
                    float edgeV = smoothstep(0.0, 0.22, i.uv.y) * smoothstep(1.0, 0.78, i.uv.y);
                    float crestLine = exp(-pow((i.uv.y - 0.88) / 0.08, 2)) * (0.45 + 0.75 * i.extra);
                    half3 c = i.tint * (edgeV * fil + crestLine);
                    return mwAdditive(mwTone(c));
                }
                float2 q = i.uv;
                float d = q.x * q.x + q.y * q.y * 1.4;
                float body = smoothstep(1.0, 0.08, d);
                return mwAdditive(mwTone(i.tint * body * body));
            }
            ENDCG
        }
    }
}
