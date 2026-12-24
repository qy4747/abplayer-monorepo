// Unlit/SpatialVideo with the v2 2D <-> 3D sculpted optical lens depth wave. Mirrors glsl/FlatVideo.frag.
Shader "ABPlayer/SpatialVideoDepthTransition"
{
    Properties
    {
        [HideInInspector] _ScreenZTest ("Screen depth comparison", Float) = 4
        _MainTex ("Texture", 2D) = "black" {}
        _VideoToneGain ("Video white balance", Vector) = (1,1,1,1)
        _VideoToneOffset ("Video tone offset", Vector) = (0,0,0,0)
        _VideoSaturation ("Video saturation", Range(0, 2)) = 1
        _ResolutionPaywallAlpha ("Resolution Paywall Alpha", Range(0, 1)) = 1
        [Enum(Mono,0,SideBySide,1,TopBottom,2)] _StereoLayout ("Stereo layout", Float) = 0

        [Header(Optical Lens Depth Transition)]
        _Flatten ("Flatten (0 = 3D, 1 = 2D)", Range(0, 1)) = 0
        _FxOriginOffset ("Wave Origin Offset (eye UV)", Vector) = (0, 0, 0, 0)
        _FxAspect ("Screen Aspect (0 = from texture)", Float) = 0
        _FxBand ("Wave Width (screen heights)", Range(0.05, 1.5)) = 0.36
        _FxGlow ("Wave Light", Range(0, 1)) = 0.88
        _FxRefract ("Ripple (screen heights)", Range(0, 0.04)) = 0.026
        _FxChroma ("Lens Crest Dispersion", Range(0, 0.02)) = 0.013
        _FxPop ("Spatial Pop Breath", Range(0, 0.04)) = 0.022
        _FxShape ("Shape (0 = circle, 1 = sideways)", Range(0, 1)) = 0
        _FxTint ("Wave Tint", Color) = (0.46, 0.90, 1, 1)
        [Enum(Left,0,Right,1)] _FxMonoEye ("Eye Shown While Flat", Float) = 0
        _SourceIsGamma ("Source Is Gamma", Float) = 0

        [Header(OnDevice Monocular RGBD 3D)]
        _OnDevice3D ("On-Device 3D Enabled", Range(0, 1)) = 0
        _DepthTex ("Refined Inverse Depth", 2D) = "gray" {}
        _DepthStrength ("Stereo Disparity Strength", Range(0, 0.05)) = 0.024
        _DepthConvergence ("Zero-Parallax Convergence", Range(0.1, 0.9)) = 0.58
        _DepthContrast ("Depth Contrast", Range(0.5, 1.6)) = 1.0
        _DepthMix ("Depth Blend Mix", Range(0, 1)) = 1
        _StereoEyeOverride ("Stereo Eye Override (-1=XR, 0=L, 1=R)", Float) = -1

        [Header(Flat Mesh Rounded Corner Feather)]
        _ScreenAspect ("Screen Aspect", Float) = 1.7777778
        _CornerRNorm ("Corner Radius Norm", Float) = 0
        _FeatherWidth ("Feather Width", Float) = 0
        _Immersive ("Immersive", Range(0, 1)) = 0
        _SliderValue ("Relight Slider", Range(0, 1)) = 0.61146724
        _RelightBlend ("Relight Blend", Range(0, 1)) = 0
        _OutwardFeatherMode ("Outward Feather Mode", Range(0, 1)) = 0
        [HideInInspector] _VirtualEnvFeather ("Virtual Environment Pure Feather", Range(0, 1)) = 0
        [HideInInspector] _PhotoFeather ("Feather mono and stereo stills", Float) = 0
        [HideInInspector] _SrcBlendAlpha ("Src Blend Alpha", Float) = 1
        [HideInInspector] _DstBlendAlpha ("Dst Blend Alpha", Float) = 10
    }
    SubShader
    {
        Tags { "Queue"="Transparent-100" "RenderType"="Transparent" }
        ZWrite Off
        ZTest [_ScreenZTest]
        Blend SrcAlpha OneMinusSrcAlpha, [_SrcBlendAlpha] [_DstBlendAlpha]
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex ABPlayerVideoVert
            #pragma multi_compile_instancing
            #pragma multi_compile_local _ ABP_PICO_ROOM_MESH
            #pragma fragment frag
            #include "ABPlayerVideoSampling.cginc"
            #include "ABPlayerDepthTransition.cginc"
            #include "ABPlayerOnDevice3D.cginc"

            sampler2D _MainTex;
            float4 _VideoToneGain;
            float4 _VideoToneOffset;
            float _VideoSaturation;
            float _ResolutionPaywallAlpha, _StereoLayout, _FxAspect, _FixedVenue, _PhotoFeather;

            fixed3 applyVideoSaturation(fixed3 rgb)
            {
                if (abs(_VideoSaturation - 1.0) <= 0.001) return rgb;
                fixed y = dot(rgb, fixed3(0.2126, 0.7152, 0.0722));
                return saturate(lerp(y.xxx, rgb, _VideoSaturation));
            }

            fixed4 frag(ABPlayerVideoVaryings i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float eye = ABPlayerResolveEye(unity_StereoEyeIndex);
                bool device3D = _OnDevice3D > 0.5 && _StereoLayout < 0.5;
                float coverage = _FixedVenue > 0.5 ? ABPlayerFixedScreenCoverage(i.uv) :
                    (device3D || _PhotoFeather > 0.5 ? ABPlayerFlatMeshCornerAlpha(i.uv) : 1.0);
                if (device3D)
                {
                    float2 warpedUV = ABPlayerOnDevice3DWarpUV(i.uv, eye);
                    fixed4 dCol = tex2D(_MainTex, warpedUV);
                    dCol.rgb = applyVideoSaturation(dCol.rgb);
                    if (_SourceIsGamma > 0.5)
                        dCol.rgb = GammaToLinearSpace(dCol.rgb);
                    dCol.rgb = saturate(dCol.rgb * _VideoToneGain.rgb + _VideoToneOffset.rgb);
                    dCol.a *= _ResolutionPaywallAlpha * coverage;
                    return dCol;
                }
                float2 uv = i.uv;
                float depth = 1.0;
                float blend = 1.0;
                float aura = 0.0;
                float crest = 0.0;
                float2 radialDir = float2(0.0, 0.0);
                float aspect = 1.7777778;
                if (_Flatten >= 1.0) eye = _FxMonoEye;
                bool wave = _StereoLayout > 0.5 && _Flatten > 0.0005 && _Flatten < 1.0;
                if (wave)
                {
                    float eyeShare = _StereoLayout < 1.5 ? 0.5 : 2.0;
                    aspect = _FxAspect > 0.0 ? _FxAspect : _MainTex_TexelSize.z / max(_MainTex_TexelSize.w, 1.0) * eyeShare;
                    uv -= ABPlayerDepthWave(i.uv, aspect, depth, blend, aura, crest, radialDir);
                }
                fixed4 c = tex2D(_MainTex, ABPlayerFxEyeUV(uv, eye, _StereoLayout, _MainTex_TexelSize.xy));
                if (wave)
                {
                    float chromaAmt = _FxChroma * crest;
                    float2 cOff = radialDir * chromaAmt / float2(aspect, 1.0);
                    if (chromaAmt > 0.00025)
                    {
                        c.r = tex2D(_MainTex, ABPlayerFxEyeUV(uv + cOff, eye, _StereoLayout, _MainTex_TexelSize.xy)).r;
                        c.b = tex2D(_MainTex, ABPlayerFxEyeUV(uv - cOff, eye, _StereoLayout, _MainTex_TexelSize.xy)).b;
                    }
                    if (abs(_FxMonoEye - eye) > 0.5 && blend < 0.999)
                    {
                        fixed4 mono = tex2D(_MainTex, ABPlayerFxEyeUV(uv, _FxMonoEye, _StereoLayout, _MainTex_TexelSize.xy));
                        if (chromaAmt > 0.00025)
                        {
                            mono.r = tex2D(_MainTex, ABPlayerFxEyeUV(uv + cOff, _FxMonoEye, _StereoLayout, _MainTex_TexelSize.xy)).r;
                            mono.b = tex2D(_MainTex, ABPlayerFxEyeUV(uv - cOff, _FxMonoEye, _StereoLayout, _MainTex_TexelSize.xy)).b;
                        }
                        c = lerp(mono, c, blend);
                    }
                }
                c.rgb = applyVideoSaturation(c.rgb);
                if (wave)
                {
                    #ifdef UNITY_COLORSPACE_GAMMA
                    float3 auraTint = float3(0.40, 0.56, 1.00);
                    #else
                    float3 auraTint = float3(0.1329, 0.2747, 1.0000);
                    #endif
                    float3 auraCol = lerp(_FxTint.rgb, auraTint, 0.38);
                    float3 crestCol = lerp(_FxTint.rgb, float3(0.95, 0.99, 1.00), 0.42);
                    float3 sheen = auraCol * (0.45 * aura) + crestCol * (0.95 * crest);
                    c.rgb = saturate(c.rgb + sheen * (1.0 - 0.28 * c.rgb) * _FxGlow);
                }
                if (_SourceIsGamma > 0.5)
                    c.rgb = GammaToLinearSpace(c.rgb);
                c.rgb = saturate(c.rgb * _VideoToneGain.rgb + _VideoToneOffset.rgb);
                #if defined(ABP_PICO_ROOM_MESH)
                c.a = picoMeshAlpha(i.uv);
                #else
                c.a *= _ResolutionPaywallAlpha * coverage;
                #endif
                return c;
            }
            ENDCG
        }
    }
}
