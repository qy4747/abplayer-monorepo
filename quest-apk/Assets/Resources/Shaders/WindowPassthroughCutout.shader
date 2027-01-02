Shader "Hidden/ABPlayer/WindowPassthroughCutout"
{
    Properties
    {
        _Aspect ("Window Aspect", Float) = 1.45
        _CornerRadius ("Corner Radius Norm", Range(0.01, 0.25)) = 0.06
        _CutoutAlpha ("Cutout Strength", Range(0, 1)) = 1
        _RimColor ("Glass Rim Color", Color) = (0.85, 0.94, 1.0, 0.45)
        _RimWidth ("Glass Rim Width Norm", Range(0.002, 0.04)) = 0.012
    }
    SubShader
    {
        // Strictly after virtual environments (<=2750), transition veil (2860), and LightController room glow (2885),
        // and strictly before PICO PackingVeil (2890), Unity video mesh (2900), and UI / popups / subtitles / cursor (>=3000).
        Tags { "Queue"="Transparent-112" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Off
        ZWrite Off
        ZTest Always

        CGINCLUDE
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

        float _Aspect;
        float _CornerRadius;
        float _CutoutAlpha;
        fixed4 _RimColor;
        float _RimWidth;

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

        float WindowRoundedSdf(float2 uv)
        {
            float aspect = max(_Aspect, 0.1);
            float halfW = 0.5 * aspect;
            float2 p = float2((uv.x - 0.5) * aspect, uv.y - 0.5);
            float r = clamp(_CornerRadius, 0.004, min(halfW, 0.5) * 0.48);
            float2 q = abs(p) - float2(halfW - r, 0.5 - r);
            return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
        }
        ENDCG

        // Pass 1: Punch clean rounded alpha=0 & RGB=0 hole in eye buffer so Quest OVRPassthroughLayer
        // and PICO SeeThrough composite through with zero virtual-scenery ghosting or dark fringe.
        Pass
        {
            Name "PassthroughCutout"
            Blend Zero OneMinusSrcAlpha, Zero OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_instancing

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float dist = WindowRoundedSdf(i.uv);
                float aa = max(0.0035, fwidth(dist) * 1.5);
                const float inset = 0.004;
                float hole = (1.0 - smoothstep(-(inset + aa), -inset, dist)) * saturate(_CutoutAlpha);
                return fixed4(0.0, 0.0, 0.0, hole);
            }
            ENDCG
        }

        // Pass 2: Subtle anti-aliased rounded glass rim strictly along the cutout border
        // (zero interior alpha contamination so the passthrough window stays crystal clear).
        Pass
        {
            Name "GlassRim"
            Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha
            ColorMask RGBA

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_instancing

            fixed4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float dist = WindowRoundedSdf(i.uv);
                float aa = max(0.0025, fwidth(dist) * 1.25);
                float rimW = clamp(_RimWidth, 0.002, 0.04);
                const float inset = 0.004;
                float outerEdge = 1.0 - smoothstep(-inset - aa * 0.5, -inset + aa, dist);
                float innerEdge = smoothstep(-(inset + rimW + aa), -(inset + rimW), dist);
                float rim = saturate(outerEdge * innerEdge) * saturate(_CutoutAlpha) * _RimColor.a;
                if (rim <= 0.001) return fixed4(0.0, 0.0, 0.0, 0.0);
                return fixed4(_RimColor.rgb, rim);
            }
            ENDCG
        }
    }
}
