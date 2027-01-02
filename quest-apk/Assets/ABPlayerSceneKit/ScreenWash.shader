Shader "ABPlayer/Scene Kit/Screen Wash"
{
    Properties
    {
        _Color ("Base", Color) = (.13,.21,.35,1)
        _MainTex ("Baked texture", 2D) = "white" {}
        _Link ("Film light", Range(0,1)) = .45
        _Reply ("Chat pulse", Range(0,1)) = .15
        [Toggle] _ClipScreenHousing ("Hide on free screen", Float) = 0
        [HideInInspector] _HideScreenHousing ("Hide fixed screen housing", Float) = 0
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"
            #include "ABPScene.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            half4 _Color;
            half _Link, _Reply, _ClipScreenHousing, _HideScreenHousing;
            struct Input
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 position : SV_POSITION;
                float2 uv : TEXCOORD0;
                half3 tint : COLOR;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                if (_ClipScreenHousing > 0.5h && _HideScreenHousing > 0.5h)
                {
                    o.position = float4(0, 0, -2, 1);
                    return o;
                }
                o.position = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv,_MainTex);
                half3 wash = _ABPSceneTint.rgb * saturate(_ABPSceneTint.a) * _Link;
                half light = lerp(1, .56, saturate(_ABPSceneMedia.x + _ABPSceneMedia.y));
                o.tint = _Color.rgb * (light + _Reply * ABPSceneBeat(.65)) + wash;
                return o;
            }
            half4 frag(Output i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                return half4(tex2D(_MainTex,i.uv).rgb * i.tint, 1);
            }
            ENDCG
        }
    }
}
