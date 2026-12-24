Shader "Hidden/ABPlayer/DyeFlow"
{
    Properties
    {
        _MainTex ("Previous field", 2D) = "black" {}
        _FlowNoise ("Curl noise", 2D) = "gray" {}
        _Audio ("Bass Mid High Beat", Vector) = (0,0,0,0)
        _Params ("Time Step Line Gather", Vector) = (0,0,0,0)
        _Phrase ("Position", Float) = 0
    }
    SubShader
    {
        // One persistent field shared by both eyes, never a screen-space blit.
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 3.5
            #include "UnityCG.cginc"
            sampler2D _MainTex,_FlowNoise;
            float4 _Params,_Audio,_Drums;
            float _Phrase;

            float2 swirl(float2 d,float strength)
            {
                return float2(-d.y,d.x)*(strength/(.032+dot(d,d)));
            }
            float4 frag(v2f_img i):SV_Target
            {
                float t=_Params.x, dt=_Params.y;
                float2 p=(i.uv-.5)*float2(2,1);
                float2 axis=float2(cos(t*.66),sin(t*.79));
                float2 a=float2(-.28,.02)+axis*float2(.19,.10);
                float2 b=float2(.23,-.04)+float2(sin(t*.8),cos(t*1.25))*.132;
                float2 brush=float2((_Phrase-.5)*.66,-.185);
                float2 n=tex2D(_FlowNoise,p*.62+float2(.014,-.047)*t).rg-.5;
                float2 target=swirl(p-a,.103)+swirl(p-b,-.113)+swirl(p+axis*.17,.046);
                target+=n*.32+float2(0,.065);
                target+=p*(1.15*_Audio.w+.38*_Drums.x-.95*_Params.w);
                target+=swirl(p-brush,.079*_Params.z);
                float2 motion=lerp(tex2D(_MainTex,i.uv).xy,target,.46);
                float2 uv=i.uv-motion*float2(.5,1)*dt;
                float4 prev=tex2D(_MainTex,uv);
                float2 velocity=lerp(prev.xy,target,saturate(dt*4.8));
                float2 jet=p+n*.065;
                float2 l=jet-a-float2(.08,.034*sin(4*t));
                float2 r=jet-b+float2(.067,.043*cos(3*t));
                float2 mark=jet-brush;
                float2 paint=exp2(-float2(dot(l,l),dot(r,r))*(540-320*max(_Audio.w,_Drums.x*.7)));
                paint*=float2(.095+_Audio.x+_Audio.w*1.15+_Drums.x*.65,.1+_Audio.y+_Audio.z*1.35+_Drums.y*.72+_Drums.z*.42+_Drums.w*.42);
                paint+=exp2(-dot(mark,mark)*430)*(_Params.z*1.8+_Audio.y*.52);
                float2 dye=prev.zw*exp2(-dt*.68)+paint*(dt*7);
                float2 edge=smoothstep(.0,.055,min(i.uv,1-i.uv));
                return float4(velocity,min(dye,2.35)*edge.x*edge.y);
            }
            ENDCG
        }
    }
}
