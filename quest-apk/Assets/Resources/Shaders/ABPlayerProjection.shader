Shader "Hidden/ABPlayer/Projection"
{
    Properties
    {
        _MainTex ("SDF atlas",2D)="white" {}
        _ColorA ("Pigment",Color)=(.43,.84,1,1)
        _Params ("Time Progress Fade Beat",Vector)=(0,0,1,0)
    }
    SubShader
    {
        Tags { "Queue"="Transparent+10" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite Off
            Blend One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"
            sampler2D _MainTex;
            float4 _Params;
            half4 _ColorA;
            struct Input
            {
                float4 vertex:POSITION;
                float2 uv:TEXCOORD0;
                float4 cell:TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos:SV_POSITION;
                float4 uv:TEXCOORD0;
                float3 worldPos:TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float3 origin=float3(0,-.147,1.84);
                float3 p=v.vertex.xyz+origin;
                float t=_Params.x, drift=v.cell.y;
                p.x+=.055*sin(t*1.19+drift*5);
                p.y+=.029*sin(t*.96+drift*7);
                p.z+=.115*cos(t*.76+drift*3);
                if (v.cell.x>.5)
                {
                    p.z=4.6-.93*p.y+.21*p.x;
                    p.y=-1.153;
                    p.x+=.019*sin(p.z*27+t*2.5);
                }
                o.worldPos=p;
                o.pos=UnityObjectToClipPos(float4(p-origin,1));
                o.uv=float4(v.uv,v.cell.z,v.cell.x);
                return o;
            }
            half4 frag(Output i):SV_Target
            {
                float t=_Params.x, s=i.uv.z;
                float a=tex2D(_MainTex,i.uv.xy).a;
                float w=clamp(fwidth(a)*.69,.026,.27);
                float core=smoothstep(.46-w,.46+w,a);
                float halo=smoothstep(.05,.45,a);
                float pulse=exp2(-abs(s-_Params.y)*11);
                float3 tone=lerp(_ColorA.rgb,half3(.95,.97,1),.6+.26*sin(s*5+t*.96));
                tone+=pulse*(.23+.18*_Params.w);
                float lit=.83+.14*cos(s*7-t*.84)+.13*pulse;
                float alpha=_Params.z;
                float grain=sin(i.worldPos.z*86+t*2+.72*sin(i.worldPos.x*17+t));
                if (i.uv.w>.5)
                {
                    return half4(tone*alpha*(.13+.11*grain)*(core+.44*halo),0);
                }
                if(i.worldPos.y<-.98) lit*=.84+.16*grain;
                // A faint dark falloff around the strokes keeps projected light legible
                // over clouds and luminous ink without a stationary background panel.
                float3 intensity=(tone*core+.17*pulse*_ColorA.rgb*halo)*lit;
                return half4(intensity*alpha,alpha*saturate(core+.55*halo));
            }
            ENDCG
        }
    }
}
