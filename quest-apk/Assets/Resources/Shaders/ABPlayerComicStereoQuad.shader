Shader "ABPlayer/ComicStereoQuad"
{
    Properties
    {
        _MainTex ("Full-SBS Stereo Texture", 2D) = "black" {}
        _ShowTexture ("0=Underlay Alpha Cutout, 1=Eye-Buffer Full-SBS Display", Int) = 0
        _ScreenZTest ("Screen depth comparison", Float) = 4
    }

    SubShader
    {
        // Strictly after Geometry (2000) and strictly before Queue=Transparent (3000)
        // TopBar / HintPill / Popups / Cursor Underlay cutouts.
        Tags { "Queue"="Transparent-50" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Off ZWrite Off ZTest [_ScreenZTest]
        Blend One OneMinusSrcAlpha, [_ShowTexture] OneMinusSrcAlpha

        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            half _ShowTexture;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv     : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float2 uv     : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            half4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float eye = step(0.5, (float)unity_StereoEyeIndex);
                float2 sbsUV = float2(i.uv.x * 0.5 + eye * 0.5, i.uv.y);
                half4 c = tex2D(_MainTex, sbsUV);
                return half4(c.rgb * c.a * _ShowTexture, c.a);
            }
            ENDCG
        }
    }
}
