Shader "Hidden/ABPlayer/Ink"
{
    Properties
    {
        _FlowNoise ("Flow",2D) = "gray" {}
        _Dye ("Velocity and pigments",2D) = "black" {}
        _SpectrumTex ("Band energy",2D) = "black" {}
        _ColorA ("Cool dye", Color) = (0,.6,1,1)
        _ColorB ("Warm dye", Color) = (1,.5,.2,1)
        _Audio ("Bass Mid High Beat", Vector) = (0,0,0,0)
        _Params ("Time Fade Line Ink", Vector) = (0,1,0,0)
        _Phrase ("Lyric position",Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Transparent+3" "RenderType"="Transparent" }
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
            sampler2D _FlowNoise,_SpectrumTex,_Dye;
            float4 _Audio,_Params;
            half4 _ColorA,_ColorB;
            float _Phrase;
            struct Input { float4 vertex:POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Output
            {
                float4 pos:SV_POSITION;
                float4 uv:TEXCOORD0;
                float3 dye:TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float t=_Params.x, ink=_Params.w;
                float layer=v.vertex.z-1, pair=floor(layer*.5), side=frac(layer*.5)*4-1;
                float u=v.vertex.x, h=v.vertex.y*2-1;
                if (layer<0)
                {
                    float2 uv=v.vertex.xy;
                    float4 flow=tex2Dlod(_Dye,float4(uv,0,0));
                    float az=(u-.5)*2.34;
                    float depth=5.6-min(flow.z+flow.w,1.5)*.69+flow.x*.74;
                    float3 pos=float3(depth*sin(az),1.07+h*2.55+flow.y*.41,depth*cos(az));
                    o.pos=UnityObjectToClipPos(float4(pos,1));
                    o.uv=float4(uv,0,0);
                    o.dye=float3(0,pos.y,-1);
                    return o;
                }
                float phase=pair*1.927+side*.46;
                float wave=u*8.4-t*.34+phase;
                float band=tex2Dlod(_SpectrumTex,float4(.06+.87*u,.5,0,0)).r;
                float angle=u*1.86+.04*pair;
                float depth=4.9-pair*1.04+sin(wave*.77)*.36;
                float3 p=float3(side*depth*sin(angle),.75,depth*cos(angle));
                // Two counter-rotating currents cradle the centre, then pass around the listener.
                float bend=sin(wave)*.36+cos(wave*2.21+phase)*.082;
                float envelope=sin(UNITY_PI*u);
                float width=(.29+.23*envelope+.23*band+.28*_Audio.y+.12*_Params.z);
                width*=lerp(.55,1.32,ink);
                float twist=wave*1.35+sin(wave*.6)*1.84;
                p.y+=bend*(.8+.55*ink)+.09*pair+envelope*.42;
                p.y+=h*width*(.81+.36*cos(twist));
                p.z+=h*width*sin(twist);
                p.x+=side*(h*width*.48*cos(twist*.7)-(.07+ink*.62));
                p.y+=.14*_Audio.x*sin(wave*1.63);
                o.pos=UnityObjectToClipPos(float4(p,1));
                o.uv=float4(u,h,phase,side);
                o.dye=float3(band,p.y,pair);
                return o;
            }

            half4 frag(Output i):SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float u=i.uv.x, h=i.uv.y, phase=i.uv.z, t=_Params.x;
                float ink=_Params.w;
                if (i.dye.z<0)
                {
                    float2 uv=i.uv.xy;
                    float2 warp=tex2D(_FlowNoise,uv*float2(1.7,1)-float2(.027,.009)*t).xy-.5;
                    float4 flow=tex2D(_Dye,uv+.019*warp);
                    float2 grain=tex2D(_FlowNoise,uv*float2(4.5,2.25)+flow.xy*.57+warp*.07).yz-.5;
                    float2 mist=tex2D(_Dye,uv+.023*grain+.028*flow.xy).zw;
                    float2 dye=flow.zw+mist*.34;
                    float sum=dye.x+dye.y;
                    float d=saturate(sum*(1.16+grain.y*1.55));
                    float curl=abs(mist.x-flow.z)+abs(mist.y-flow.w);
                    half3 tone=lerp(_ColorB.rgb,_ColorA.rgb,saturate(dye.y/(sum+.002)));
                    float f=exp2(-abs(sum-.46+grain.x*.36)*20);
                    half3 col=tone*tone*(.35+.45*d)+tone*(.24+grain.x)+.7*saturate(curl+.38*f);
                    float fade=smoothstep(-.37,.54,i.dye.y)*_Params.y;
                    float mask=fade*lerp(.31,.83,ink);
                    return half4(col*mask*(d*.85+.32*f),mask*d*.91);
                }
                float2 p=float2(u*1.35-t*.029,h*.125)+phase;
                // The coarse flow folds the next octave around small eddies. The two
                // independent channels keep the ink changing even when the beat is steady.
                float2 a=tex2D(_FlowNoise,p*.64+float2(0,t*.019)).rg-.5;
                float2 b=tex2D(_FlowNoise,p+float2(a.y,-a.x)*.34-float2(t*.021,0)).gb-.5;
                float2 c=tex2D(_FlowNoise,p*1.56+float2(b.y,-b.x)*.35+a*.32).rg-.5;
                float2 q=p+.24*a+.17*b+c*.092;
                float fine=tex2D(_FlowNoise,q*3.17+float2(t*.017,0)).b-.5;
                float fold=h+.91*b.x+.49*a.y+.64*c.y+.12*fine;
                float feather=1-smoothstep(.53,1,abs(h));
                float cap=smoothstep(0,.104,u)*(1-smoothstep(.70,1,u));
                float inner=1-smoothstep(.03,.74,abs(fold));
                float veil=saturate(.52+1.3*c.x+.68*b.y+fine*.7);
                float silk=exp2(-abs(fold+.14*c.x)*23);
                float veins=exp2(-abs(fold+.36*b.x+.07)*54)+.5*exp2(-abs(fold-.21)*80);
                float frost=exp2(-abs(fold-.17+.4*a.x)*13)*saturate(.2+2.5*fine);
                float alpha=cap*feather*smoothstep(-.1,.65,i.dye.y)*_Params.y;
                alpha*=lerp(.71,.87,ink);
                float speed=exp2(-abs(u-_Phrase*.86)*18);
                float strength=.32+i.dye.x*.43+_Audio.z*.43+speed*.55+_Params.z*.32;
                float shade=saturate(.5+.49*i.uv.w+.38*sin(phase+u*8));
                half3 tint=lerp(_ColorB.rgb,_ColorA.rgb,shade);
                half3 shadeCol=lerp(tint*tint,tint,saturate(veil+.25));
                float density=inner*veil;
                half3 light=shadeCol*density*(.32+veil*1.2)+tint*silk*(.17+veil*.36);
                light+=lerp(tint,half3(1,.98,.89),.39)*(veins*.62+frost*.35)*veil;
                return half4(light*alpha*strength,alpha*saturate(density*.88+silk*.34));
            }
            ENDCG
        }
    }
}
