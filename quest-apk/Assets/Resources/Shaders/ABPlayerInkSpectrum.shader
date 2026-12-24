Shader "Hidden/ABPlayer/InkSpectrum"
{
    Properties
    {
        _SpectrumTex ("Spectrum", 2D) = "black" {}
        _ColorA ("Color A", Color) = (0.08, 0.95, 0.85, 1)
        _ColorB ("Color B", Color) = (1, 0.69, 0.38, 1)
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
                float4 vertex : POSITION; // x = u [0..1], y = v [0..1] (0=reflection, 0.35=waterline, 1=ridge crest), z = layer (0=near, 1=far)
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                half3 tint : COLOR;
                float amp : TEXCOORD1;
                float layer : TEXCOORD2;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // A fixed, asymmetric range of peaks, so the ridge reads as mountains even in silence
            // and the music raises the summits that are already there instead of drawing a graph.
            float mountains(float u, float layer)
            {
                float s = layer * 3.7;
                float m = 0.5 + 0.5 * (0.52 * sin(u * 7.3 + 1.1 + s) + 0.3 * sin(u * 15.7 + 2.3 + s * 1.9) + 0.18 * sin(u * 33.1 + s * 4.1));
                return pow(saturate(m), 1.7);
            }

            float level(float freq, float layer)
            {
                float4 a = tex2Dlod(_SpectrumTex, float4(freq, 0.5, 0, 0));
                float4 b = tex2Dlod(_SpectrumTex, float4(saturate(freq + 0.045), 0.5, 0, 0));
                float4 c = tex2Dlod(_SpectrumTex, float4(saturate(freq - 0.045), 0.5, 0, 0));
                // Near ridge follows the live level, the far range breathes with the slow body envelope.
                float liveLvl = a.r * 0.54 + (b.r + c.r) * 0.23;
                float slowLvl = a.b * 0.54 + (b.b + c.b) * 0.23;
                return saturate(lerp(liveLvl, slowLvl, layer));
            }

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                float u = v.vertex.x;
                float row = v.vertex.y;
                float layer = v.vertex.z;
                float t = _Params.x;
                float fade = _Params.y;
                bool front = layer < 0.5;

                // Near range: bass in the middle, treble towards both shores. Far range: one sweep from
                // bass on the left to treble on the right, so the two layers never move as one.
                float sym = abs(u * 2.0 - 1.0);
                float freq = front ? lerp(0.03, 0.86, pow(sym, 0.85)) : lerp(0.03, 0.86, u);
                float amp = level(freq, layer);
                float m = mountains(u, layer);

                float edgeFade = smoothstep(0.0, 0.14, u) * smoothstep(1.0, 0.86, u);
                float angle = (u - 0.5) * (front ? 1.48 : 1.62);
                float radius = front ? 3.95 : 4.55;
                float ridge = (0.05 + 0.17 * m + 0.6 * pow(amp, 0.95) * (0.45 + 0.55 * m)) * edgeFade * (front ? 1.0 : 0.72);
                float drift = 0.02 * sin(u * 10.0 + t * (0.45 - 0.15 * layer) + layer * 2.4) * edgeFade;

                // row 0.35 = waterline, 1.0 = ink peak crest, 0.0 = soft water reflection.
                float yOff = row >= 0.35
                    ? ((row - 0.35) / 0.65) * (ridge + drift)
                    : -((0.35 - row) / 0.35) * (ridge * 0.38);

                float3 p = float3(sin(angle) * radius, -0.78 + layer * 0.1 + yOff, cos(angle) * radius);

                half3 col = lerp(_ColorA.rgb, _ColorB.rgb, saturate(layer * 0.5 + amp * 0.45 + 0.2 * _Drums.w));
                float lum = (0.12 + 0.75 * amp) * (front ? 1.0 : 0.5) * edgeFade * fade;

                o.pos = UnityObjectToClipPos(float4(p, 1));
                o.uv = float2(u, row);
                o.tint = col * lum;
                o.amp = amp;
                o.layer = layer;
                return o;
            }

            float hash(float2 p)
            {
                return frac(sin(dot(p, float2(12.9898, 78.233))) * 43758.5453);
            }

            // Dry-brush streaks: fine bristle lines along the stroke, broken up slowly along its length.
            float bristles(float2 uv)
            {
                float bristle = floor(uv.y * 46.0);
                float x = uv.x * 16.0;
                float a = hash(float2(bristle, floor(x))), b = hash(float2(bristle, floor(x) + 1.0));
                return lerp(a, b, smoothstep(0.0, 1.0, frac(x)));
            }

            half4 frag(Output i) : SV_Target
            {
                float row = i.uv.y;
                float grain = 0.62 + 0.38 * bristles(i.uv + float2(i.layer * 0.37, 0));
                float ridgeStroke = exp(-pow((row - 0.96) / 0.06, 2)) * (0.85 + 0.95 * i.amp);
                float bodyWash = smoothstep(0.35, 0.95, row) * 0.3 * grain;
                float waterline = exp(-pow((row - 0.35) / 0.035, 2)) * 0.3;
                float reflectWash = (1.0 - smoothstep(0.0, 0.35, row)) * smoothstep(0.0, 0.16, row) * 0.22
                    * (0.7 + 0.3 * sin(row * 60.0 - _Params.x * 1.4));
                half3 c = i.tint * (ridgeStroke * (0.8 + 0.2 * grain) + bodyWash + waterline + reflectWash);
                half3 toned = max(0, c / (1.0 + c * 0.5));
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
