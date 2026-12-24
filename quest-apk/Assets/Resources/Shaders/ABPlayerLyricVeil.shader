Shader "Hidden/ABPlayer/LyricVeil"
{
    Properties
    {
        _ColorA ("Tint", Color) = (1,1,1,1)
        _ColorB ("Edge", Color) = (1,1,1,1)
        _Params ("Time Beat Phrase Contrast", Vector) = (0,0,0,0)
    }
    SubShader
    {
        Tags { "Queue"="Transparent+12" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"
            half4 _ColorA, _ColorB;
            float4 _Params;
            struct Input { float4 vertex:POSITION; float2 uv:TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Output { float4 pos:SV_POSITION; float2 p:TEXCOORD0; UNITY_VERTEX_OUTPUT_STEREO };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos=UnityObjectToClipPos(v.vertex);
                o.p=v.uv*2-1;
                return o;
            }
            half4 frag(Output i):SV_Target
            {
                float2 p=i.p;
                float t=_Params.x;
                float mask=(1-smoothstep(.32,.99,abs(p.x)))*(1-smoothstep(.08,.93,abs(p.y)));
                float halo=exp2(-22*abs(p.y-.03))*exp2(-7*p.x*p.x);
                half3 rgb=lerp(_ColorA.rgb,_ColorB.rgb,saturate(.5+p.x+.24*sin(t*.46)));
                return half4(half3(.008,.012,.026)+halo*(.21+.22*_Params.z)*rgb,mask*_Params.w);
            }
            ENDCG
        }
    }
}
