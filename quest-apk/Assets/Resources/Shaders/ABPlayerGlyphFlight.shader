Shader "Hidden/ABPlayer/GlyphFlight"
{
    Properties
    {
        _MainTex ("Font atlas",2D) = "white" {}
        _ColorA ("Pigment",Color) = (1,1,1,1)
        _Flight ("Phase Outward Compact Beat",Vector) = (0,0,0,0)
    }
    SubShader
    {
        Tags { "Queue"="Transparent+13" "RenderType"="Transparent" }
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
            float4 _Flight;
            half4 _ColorA;
            struct Input
            {
                float4 vertex:POSITION;
                float2 corner:TEXCOORD0;
                float4 cell:TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos:SV_POSITION;
                float2 uv:TEXCOORD0;
                half3 dye:TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float ink=tex2Dlod(_MainTex,float4(v.cell.xy,0,0)).a;
                if (ink<.38) { o.pos=float4(2,2,2,1); return o; }
                float3 seed=frac(v.cell.xyx*float3(1471.9,953.4,893.3));
                seed=frac(seed.yzx*3.7+seed.zxy*4.71);
                float x=v.cell.z, side=x<.5 ? -1 : 1;
                float outflow=_Flight.y, phase=_Flight.x;
                float trail=v.corner.y*(.022+.066*seed.y)*sin(UNITY_PI*phase);
                float k=saturate((phase-.16*x-.17*seed.x-trail)*1.36);
                float f=outflow>.5 ? k : 1-k;
                float3 p=v.vertex.xyz;
                float3 destination=float3((x-.5)*.52,.87+seed.z*.2,1.82+seed.y*.32);
                float size=.006;
                float opacity;
                float arc=sin(f*UNITY_PI);
                if (outflow>.5)
                {
                    k=saturate((phase+.13-.06*x-.04*seed.x)*1.13);
                    f=k;
                    arc=sin(f*UNITY_PI);
                    destination=float3(side*(.66+1.8*seed.y),.67+seed.z,1.85+seed.x*1.56);
                    // Carry the outgoing strokes behind the next line and roll them into wisps.
                    p=lerp(p,destination,f*f);
                    float angle=6*f+x*16+seed.y*1.3;
                    p.xy+=float2(side*(.54+.24*sin(angle)),.43+.18*cos(angle))*arc;
                    p.z+=.45*arc;
                    size+=f*(.012+.073*seed.z);
                    opacity=(1-smoothstep(.42,1,f))*(.39+.34*seed.y);
                }
                else
                {
                    p=lerp(p,destination,f*f*(3-2*f));
                    float bend=sin(f*5+x*6+seed.y*.52);
                    p.x+=arc*(.41*(2*x-1)+.116*bend);
                    p.y+=arc*(.11*seed.z+.055*bend);
                    p.y+=.095*(1-smoothstep(.78,.98,phase));
                    p.z+=arc*(.065+seed.z*.15);
                    size+=arc*(.006+.012*seed.y);
                    opacity=smoothstep(0,.14,k)*(.72+.26*seed.z);
                }
                if (_Flight.z>.5)
                {
                    p=lerp(v.vertex.xyz,p,.33);
                    size*=.76;
                }
                p.xy+=v.corner*size;
                o.pos=UnityObjectToClipPos(float4(p,1));
                o.uv=v.corner;
                o.dye=half3(opacity*smoothstep(.38,.53,ink),seed.z,arc*outflow);
                return o;
            }
            half4 frag(Output i):SV_Target
            {
                float r2=dot(i.uv,i.uv);
                float a=saturate(1-r2);
                float smoke=i.dye.z;
                half3 tone=lerp(_ColorA.rgb,half3(.94,.99,1),i.dye.y*.58);
                half3 light=tone*(.24+.24*_Flight.w+1.36*exp2(-r2*14));
                float curl=sin(5*i.uv.y+3*i.uv.x*i.uv.x+i.dye.y*6);
                float slit=exp2(-abs(i.uv.x-.24)*13);
                light+=half3(.77,.94,1)*slit*(1-smoke);
                light=lerp(light,tone*(.48+.24*curl),smoke);
                float alpha=a*a*i.dye.x;
                alpha*=1-.48*smoke*(1-abs(curl));
                return half4(light*alpha,alpha*.8);
            }
            ENDCG
        }
    }
}
