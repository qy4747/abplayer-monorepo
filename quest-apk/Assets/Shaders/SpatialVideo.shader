Shader "Unlit/SpatialVideo"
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
        [HideInInspector] _StereoEyeSwap ("Stereo Eye Swap", Float) = 0
        [HideInInspector] _StereoConvergenceShift ("SBS Convergence Shift", Range(-0.04, 0.04)) = 0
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
        [HideInInspector] _PhotoFeather ("Feather mono and stereo photos", Float) = 0

        [HideInInspector] _SrcBlend ("Src Blend", Float) = 5
        [HideInInspector] _DstBlend ("Dst Blend", Float) = 10
        [HideInInspector] _SrcBlendAlpha ("Src Blend Alpha", Float) = 1
        [HideInInspector] _DstBlendAlpha ("Dst Blend Alpha", Float) = 10
        [HideInInspector] _PremultiplyAlpha ("Premultiply Alpha", Float) = 0
    }
    SubShader
    {
        // Render strictly after GlowingMesh (2000) and strictly before all Queue=Transparent (3000)
        // Quest Underlay hole-punches (subtitles, popups, TopBar, laser cursor).
        Tags { "Queue"="Transparent-100" "RenderType"="Transparent" }
        ZWrite Off
        ZTest [_ScreenZTest]
        Blend [_SrcBlend] [_DstBlend], [_SrcBlendAlpha] [_DstBlendAlpha]
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex ABPlayerVideoVert
            #pragma multi_compile_instancing
            #pragma multi_compile_local _ ABP_PICO_ROOM_MESH
            #pragma fragment frag
            #include "ABPlayerVideoSampling.cginc"
            #include "ABPlayerOnDevice3D.cginc"
            sampler2D _MainTex;
            float _FixedVenue;
            float _ResolutionPaywallAlpha, _StereoLayout, _StereoEyeSwap, _StereoConvergenceShift, _PremultiplyAlpha, _PhotoFeather;
            float4 _VideoToneGain;
            float4 _VideoToneOffset;
            float _VideoSaturation;
            fixed4 frag(ABPlayerVideoVaryings i) : SV_Target {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float eye = ABPlayerResolveEye(unity_StereoEyeIndex);
                float sampleEye = (_StereoLayout > 0.5 && _StereoEyeSwap > 0.5) ? (1.0 - eye) : eye;
                float2 stereoUV = i.uv;
                if (_StereoLayout > 0.5 && _StereoLayout < 1.5 && abs(_StereoConvergenceShift) > 0.0001)
                    stereoUV.x = (stereoUV.x - 0.5) * (1.0 - abs(_StereoConvergenceShift)) + 0.5 + (0.5 - eye) * _StereoConvergenceShift;
                float2 baseUV = ABPlayerVideoEyeUV(stereoUV, sampleEye, _StereoLayout);
                bool device3D = _OnDevice3D > 0.5 && _StereoLayout < 0.5;
                float2 sampleUV = device3D ? ABPlayerOnDevice3DWarpUV(i.uv, eye) : baseUV;
                fixed4 c = tex2Dgrad(_MainTex, sampleUV, ddx(baseUV), ddy(baseUV));
                if (abs(_VideoSaturation - 1.0) > 0.001)
                {
                    fixed y = dot(c.rgb, fixed3(0.2126, 0.7152, 0.0722));
                    c.rgb = saturate(lerp(y.xxx, c.rgb, _VideoSaturation));
                }
                if (_SourceIsGamma > 0.5)
                    c.rgb = GammaToLinearSpace(c.rgb);
                c.rgb = saturate(c.rgb * _VideoToneGain.rgb + _VideoToneOffset.rgb);
                #if defined(ABP_PICO_ROOM_MESH)
                c.a *= picoMeshAlpha(i.uv);
                #else
                float coverage = _FixedVenue > 0.5 ? ABPlayerFixedScreenCoverage(i.uv) :
                    (device3D || _PhotoFeather > 0.5 ? ABPlayerFlatMeshCornerAlpha(i.uv) : 1.0);
                c.a *= _ResolutionPaywallAlpha * coverage;
                #endif
                if (_PremultiplyAlpha > 0.5)
                    c.rgb *= c.a;
                return c;
            }
            ENDCG
        }
    }
}
