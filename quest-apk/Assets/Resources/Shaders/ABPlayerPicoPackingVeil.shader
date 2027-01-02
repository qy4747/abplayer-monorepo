Shader "Hidden/ABPlayer/PicoPackingVeil"
{
    Properties
    {
        _MainTex ("Video Texture", 2D) = "black" {}
        _HasVideoTex ("Has Video Tex", Float) = 0
        _StereoLayout ("Stereo Layout (0=Mono,1=SBS,2=TB)", Float) = 0
        _SourceIsGamma ("Source Is Gamma", Float) = 1
        _VideoToneGain ("Video Tone Gain", Vector) = (1, 1, 1, 1)
        _VideoToneOffset ("Video Tone Offset", Vector) = (0, 0, 0, 0)
        _VideoSaturation ("Video Saturation", Range(0, 2)) = 1
        _ScreenAspect ("Screen Aspect", Float) = 1.7777778
        _CornerRNorm ("Corner Radius Norm", Float) = 0.08
        _FeatherWidth ("Feather Width", Float) = 0.084
        _EnvHoleActive ("Environment Hole Active", Float) = 0
        _VeilMix ("Veil Coverage", Range(0, 1)) = 0
        _WaveProgress ("Optical Wave Progress", Range(0, 1)) = 0
        _WaveStrength ("Optical Wave Strength", Range(0, 2)) = 1
    }
    SubShader
    {
        // Strictly after EnvironmentScreenHole (Transparent-120 = 2880) and strictly
        // before SpatialVideo 3D mesh (2900) and all UI / subtitles / danmaku (>=3000).
        Tags { "Queue"="Transparent-110" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Off
        ZWrite Off
        ZTest Always

        // Premultiplied Porter-Duff DstOver:
        // - In virtual environments where EnvironmentScreenHole wrote dstAlpha = 1 - hole,
        //   (1 - dstAlpha) = hole preserves the environment, feathered border, and ambient halo
        //   with zero dark seam while occluding the underlay 100% when _VeilMix == 1.
        // - In passthrough where dstAlpha = 0 inside the aperture, _HoleMask matches FlatVideo.frag.
        Blend OneMinusDstAlpha One, OneMinusDstAlpha One

        Pass
        {
            Name "PackingVeil"

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_instancing

            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            float _HasVideoTex;
            float _StereoLayout;
            float _SourceIsGamma;
            float4 _VideoToneGain;
            float4 _VideoToneOffset;
            float _VideoSaturation;
            float _ScreenAspect;
            float _CornerRNorm;
            float _FeatherWidth;
            float _EnvHoleActive;
            float _VeilMix;
            float _WaveProgress;
            float _WaveStrength;

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            float ComputeRoundedSdf(float2 uv, float aspect)
            {
                float halfW = 0.5 * aspect;
                float2 p = float2((uv.x - 0.5) * aspect, uv.y - 0.5);
                float r = clamp(_CornerRNorm, 0.002, min(halfW, 0.5) * 0.95);
                float2 q = abs(p) - float2(halfW - r, 0.5 - r);
                return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
            }

            float ComputePassthroughMask(float dist)
            {
                float dFw = fwidth(dist);
                if (_FeatherWidth <= 0.0005)
                {
                    const float cleanInset = 0.003;
                    if (dist >= -cleanInset) return 0.0;
                    float aa = max(0.0045, dFw * 1.5);
                    return smoothstep(0.0, aa, -(dist + cleanInset));
                }
                const float safeInset = 0.0025;
                if (dist >= -safeInset) return 0.0;
                float depthIn = -(dist + safeInset);
                float feather = max(_FeatherWidth, 0.008);
                float g = 1.0 - saturate(depthIn / feather);
                float g2 = g * g;
                return 1.0 - (4.0 * g2 * g - 3.0 * g2 * g2);
            }

            float3 SampleVideoColor(float2 uv)
            {
                float2 inset = min(0.25, abs(_MainTex_TexelSize.xy) * 0.5);
                float2 suv = clamp(uv, inset, 1.0 - inset);
                if (_StereoLayout > 0.5 && _StereoLayout < 1.5)
                    suv.x = clamp(suv.x * 0.5, inset.x, 0.5 - inset.x);
                else if (_StereoLayout >= 1.5)
                    suv.y = 0.5 + clamp(suv.y * 0.5, inset.y, 0.5 - inset.y);

                float3 c = tex2D(_MainTex, suv).rgb;
                if (abs(_VideoSaturation - 1.0) > 0.001)
                {
                    float y = dot(c, float3(0.2126, 0.7152, 0.0722));
                    c = saturate(lerp(y.xxx, c, _VideoSaturation));
                }
                if (_SourceIsGamma > 0.5)
                    c = GammaToLinearSpace(c);
                return saturate(c * _VideoToneGain.rgb + _VideoToneOffset.rgb);
            }

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float aspect = max(_ScreenAspect, 0.2);
                float dist = ComputeRoundedSdf(i.uv, aspect);
                // Strictly clip outside the rounded screen aperture even in virtual environments
                // whose sky/atmosphere shaders leave eye-buffer alpha < 1.0.
                float geomMask = _EnvHoleActive > 0.5
                    ? (dist >= -0.0025 ? 0.0 : 1.0)
                    : ComputePassthroughMask(dist);
                float cov = saturate(geomMask * saturate(_VeilMix));
                if (cov <= 0.0005) return fixed4(0.0, 0.0, 0.0, 0.0);

                // Soft-focus 9-tap disc blur of the live synced VideoTexture (feels like optical lens refocus).
                float3 baseRgb;
                if (_HasVideoTex > 0.5)
                {
                    float blurR = lerp(0.005, 0.022, saturate(_VeilMix));
                    float2 rx = float2(blurR / aspect, 0.0);
                    float2 ry = float2(0.0, blurR);
                    float2 d1 = float2(rx.x * 0.7071, ry.y * 0.7071);
                    float2 d2 = float2(rx.x * 0.7071, -ry.y * 0.7071);
                    baseRgb = SampleVideoColor(i.uv) * 0.24
                        + (SampleVideoColor(i.uv + rx) + SampleVideoColor(i.uv - rx)
                         + SampleVideoColor(i.uv + ry) + SampleVideoColor(i.uv - ry)) * 0.11
                        + (SampleVideoColor(i.uv + d1) + SampleVideoColor(i.uv - d1)
                         + SampleVideoColor(i.uv + d2) + SampleVideoColor(i.uv - d2)) * 0.08;
                }
                else
                {
                    baseRgb = float3(0.015, 0.022, 0.032);
                }

                // Gentle dimming inside the screen hole while veiled so the optical ring reads crisply.
                float mixAmt = saturate(_VeilMix);
                baseRgb *= lerp(1.0, 0.76, mixAmt);

                // Expanding cyan-blue optical wave ring (matches FlatVideo.frag FX_TINT aesthetic).
                float2 q = float2((i.uv.x - 0.5) * aspect, i.uv.y - 0.5);
                float r = length(q);
                float maxR = 0.5 * length(float2(aspect, 1.0)) + 0.22;
                float front = saturate(_WaveProgress) * maxR;
                float band = 0.22;
                float x = saturate((front - r) / band);
                float bell = 4.0 * x * (1.0 - x);
                float crest = exp(-pow((x - 0.30) / 0.14, 2.0)) * saturate(bell * 2.5);
                float aura = bell * bell;
                float fade = smoothstep(0.0, 0.08, _WaveProgress) * (1.0 - smoothstep(0.88, 1.0, _WaveProgress));

                float3 tintCore = float3(0.46, 0.90, 1.00);
                float3 tintAura = float3(0.32, 0.58, 1.00);
                if (_SourceIsGamma > 0.5)
                {
                    tintCore = GammaToLinearSpace(tintCore);
                    tintAura = GammaToLinearSpace(tintAura);
                }
                float3 waveGlow = (tintAura * (0.28 * aura) + tintCore * (0.62 * crest)) * fade * _WaveStrength;
                float3 finalRgb = saturate(baseRgb + waveGlow * (1.0 - 0.25 * baseRgb));

                return fixed4(finalRgb * cov, cov);
            }
            ENDCG
        }
    }
}
