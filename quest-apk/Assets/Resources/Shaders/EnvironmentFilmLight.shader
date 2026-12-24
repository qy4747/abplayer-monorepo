Shader "Hidden/ABPlayer/EnvironmentFilmLight"
{
    Properties
    {
        _MainTex ("Film", 2D) = "black" {}
        _VideoSaturation ("Video Saturation", Float) = 1.0
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always Blend One Zero
        CGINCLUDE
        #include "UnityCG.cginc"
        sampler2D _MainTex, _History;
        float4 _MainTex_TexelSize, _VideoToneGain, _VideoToneOffset;
        float _StereoLayout, _SourceIsGamma, _VideoSaturation;
        float3 _Adaptation;

        half3 linearLight(float2 uv)
        {
            half3 c = tex2Dlod(_MainTex, float4(uv,0,0)).rgb;
            if (abs(_VideoSaturation - 1.0) > 0.001)
            {
                half y = dot(c, half3(.2126, .7152, .0722));
                c = saturate(lerp(y.xxx, c, (half)_VideoSaturation));
            }
            if (_SourceIsGamma > .5) c = GammaToLinearSpace(c);
            return saturate(c * _VideoToneGain.rgb + _VideoToneOffset.rgb);
        }

        half3 film(float2 uv)
        {
            float2 extent = _StereoLayout < .5 ? float2(1,1) :
                (_StereoLayout < 1.5 ? float2(.5,1) : float2(1,.5));
            float2 border = min(.25, abs(_MainTex_TexelSize.xy)*.5);
            float2 p = clamp(uv * extent, border, extent - border);
            half3 c = linearLight(p);
            // Integrate corresponding positions from the two eyes, never a
            // second copy of the picture beside or above the first.
            if (_StereoLayout > .5) c = .5h*(c + linearLight(p + (1-extent)));
            return c;
        }

        half4 reduce(v2f_img i) : SV_Target
        {
            // Fixed rotated grid. Narrow highlights move between strata
            // without random flicker or leaking across a packed-eye seam.
            float2 d = float2(1.0/128,1.0/64);
            float2 a = d * float2(.125,.375), b = d * float2(.375,-.125);
            half3 c = .25h*(film(i.uv+a) + film(i.uv-a) + film(i.uv+b) + film(i.uv-b));
            return half4(c,1);
        }
        half4 integrate(v2f_img i) : SV_Target
        {
            // Mip 4 integrates a 16x16 footprint of the linear 128x64 grid.
            half3 c = tex2Dlod(_MainTex,float4(i.uv,0,4)).rgb;
            half3 prior = tex2Dlod(_History,float4(i.uv,0,0)).rgb;
            if (_Adaptation.z > .5)
            {
                half y = dot(c, half3(.2126,.7152,.0722));
                c = .68h * lerp(c, y.xxx, .29h);
            }
            else if (max(c.r,max(c.g,c.b)) < .0006h) return half4(0,0,0,1);
            half3 rate = lerp(_Adaptation.y, _Adaptation.x, step(prior, c));
            return half4(lerp(prior, c, rate),1);
        }
        ENDCG
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment reduce
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment integrate
            ENDCG
        }
    }
}
