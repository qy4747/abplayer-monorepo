Shader "Hidden/ABPlayer/MusicWorlds/BloomCherry"
{
    SubShader
    {
        Tags { "RenderType"="Opaque" "Queue"="Geometry" }
        Pass
        {
            Cull Off ZWrite On
            AlphaToMask On
            CGPROGRAM
            #pragma target 3.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "Bloom.cginc"
            struct Input
            {
                float4 vertex:POSITION;
                float4 data:TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos:SV_POSITION;
                float3 uv:TEXCOORD0;
                half3 tint:COLOR;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float3 p=v.vertex.xyz;
                float4 d=v.data;
                float4 wind=bBough(p);
                p+=wind.xyz;
                half3 color;
                if (d.w<.5)
                {
                    float key=saturate(.08+.81*d.x+.55*d.y+.074*p.y);
                    color=lerp(half3(.026,.012,.026),half3(.171,.075,.068),key*key);
                    color+=half3(.31,.137,.066)*pow(saturate(1+d.y),3)*saturate(d.x);
                    o.uv=float3(d.x+.26*d.y,d.z,0);
                }
                else
                {
                    float seed=d.z, sun=d.w-1;
                    // The blossom cards are tilted in stage space, identical for both eyes.
                    float spin=6.28*seed+dot(wind.xyz,float3(1.7,.81,-1.2));
                    float3 normal=normalize(float3(.23+.51*sin(spin*3),.23+.43*cos(spin*4),-1));
                    float3 right=normalize(cross(normal,float3(0,1,0)));
                    float3 up=cross(right,normal);
                    float2 q=d.xy;
                    q.y*=.62+.38*frac(seed*79);
                    float2 rotated=float2(cos(spin)*q.x-sin(spin)*q.y,sin(spin)*q.x+cos(spin)*q.y);
                    float opened=saturate(.37+.23*B_GROW+.4*bPopulation(B_AGE-.17)+.06*B_SURGE);
                    float scale=.47+.56*smoothstep(seed-.3,seed+.2,opened);
                    p+=(rotated.x*right+rotated.y*up)*scale;
                    float gleam=saturate(.62*sun+.23*seed+.102*(p.y-1.4)+.13*wind.x);
                    color=lerp(half3(.22,.036,.087),half3(1.04,.36,.407),gleam);
                    color=lerp(color,half3(1.38,.87,.84),smoothstep(.56,1.12,gleam)*.8);
                    color*=.61+.54*sun+.123*B_SURGE;
                    color+=half3(.85,.46,.19)*wind.w*sun*(.42+.58*seed);
                    color+=half3(.16,.076,.043)*saturate(p.x+4)*saturate(3-p.y);
                    o.uv=float3(sign(d.xy),1);
                }
                o.tint=color*MW_FADE;
                o.pos=UnityObjectToClipPos(float4(p,1));
                return o;
            }

            half4 frag(Output i):SV_Target
            {
                float2 p=i.uv.xy;
                half3 c=i.tint;
                if (i.uv.z<.5)
                {
                    half4 grain=tex2D(_BloomWeather,p*float2(.58,.165));
                    half lines=smoothstep(.5,.7,grain.r+.13*grain.g);
                    half flecks=smoothstep(.68,.85,tex2D(_BloomWeather,p*float2(.14,1.17)).g);
                    c=c*(.64+.55*grain.g+.38*lines)+half3(.074,.034,.041)*flecks;
                    return half4(c,1);
                }
                // The fifth angular harmonic outlines five petals. Notch each tip.
                float r2=dot(p,p);
                float x=p.x*rsqrt(max(.0001,r2));
                float lobe=x*(x*x*(16*x*x-20)+5);
                float edge=.61+.388*lobe-.113*smoothstep(.86,1,lobe)-r2;
                half alpha=saturate(edge/max(.04,fwidth(edge))+.5);
                clip(alpha-.03);
                c*=lerp(half3(.91,.57,.62),half3(1.04,1.1,1.08),smoothstep(.015,.4,r2));
                c+=half3(.28,.112,.044)*(1-smoothstep(.004,.056,r2));
                return half4(c,alpha);
            }
            ENDCG
        }
    }
}
