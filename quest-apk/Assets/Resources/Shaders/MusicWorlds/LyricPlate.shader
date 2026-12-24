Shader "Hidden/ABPlayer/MusicWorlds/LyricPlate"
{
    Properties { _MainTex ("SDF atlas", 2D) = "black" {} }
    SubShader
    {
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            BlendOp Max
            Blend One One
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            sampler2D _MainTex;
            struct Output { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            Output vert(float4 vertex : POSITION, float2 uv : TEXCOORD0)
            {
                Output o;
                o.pos = mul(UNITY_MATRIX_VP, float4(vertex.xyz, 1));
                o.uv = uv;
                return o;
            }
            half4 frag(Output i) : SV_Target
            {
                float d = tex2D(_MainTex, i.uv).a;
                float w = max(fwidth(d) * .75, .012);
                // Slightly emboldened. Thin strokes disappear once light has to pass through them.
                return half4(smoothstep(.44 - w, .44 + w, d), smoothstep(.02, .5, d), 0, 1);
            }
            ENDCG
        }
    }
}
