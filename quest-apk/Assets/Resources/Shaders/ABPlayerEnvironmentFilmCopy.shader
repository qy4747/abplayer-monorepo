Shader "Hidden/ABPlayer/EnvironmentFilmCopy"
{
    Properties
    {
        _MainTex ("Video Texture", 2D) = "black" {}
        _StereoLayout ("Stereo Layout (0=Mono,1=SBS,2=TB)", Float) = 0
        _SourceIsGamma ("Source Is Gamma", Float) = 0
        _VideoToneGain ("Video Tone Gain", Vector) = (1, 1, 1, 1)
        _VideoToneOffset ("Video Tone Offset", Vector) = (0, 0, 0, 0)
        _VideoSaturation ("Video Saturation", Float) = 1.0
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            float _StereoLayout;
            float _SourceIsGamma;
            float4 _VideoToneGain;
            float4 _VideoToneOffset;
            float _VideoSaturation;

            fixed4 frag(v2f_img i) : SV_Target
            {
                float2 uv = i.uv;
                float2 inset = min(0.25, abs(_MainTex_TexelSize.xy) * 0.5);
                if (_StereoLayout > 0.5 && _StereoLayout < 1.5)
                    uv.x = clamp(uv.x * 0.5, inset.x, 0.5 - inset.x);
                else if (_StereoLayout >= 1.5)
                    uv.y = 0.5 + clamp(uv.y * 0.5, inset.y, 0.5 - inset.y);

                fixed4 c = tex2D(_MainTex, uv);
                if (abs(_VideoSaturation - 1.0) > 0.001)
                {
                    fixed y = dot(c.rgb, fixed3(0.2126, 0.7152, 0.0722));
                    c.rgb = saturate(lerp(y.xxx, c.rgb, _VideoSaturation));
                }
                if (_SourceIsGamma > 0.5)
                    c.rgb = GammaToLinearSpace(c.rgb);
                c.rgb = saturate(c.rgb * _VideoToneGain.rgb + _VideoToneOffset.rgb);
                c.a = 1.0;
                return c;
            }
            ENDCG
        }
    }
}
