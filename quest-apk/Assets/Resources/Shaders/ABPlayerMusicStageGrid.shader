Shader "Hidden/ABPlayer/MusicStageGrid"
{
    Properties
    {
        _SpectrumTex ("Spectrum 32x1", 2D) = "black" {}
        _FlowNoise ("Surface", 2D) = "gray" {}
        _ColorA ("Primary Color", Color) = (0.35, 0.58, 1.0, 1.0)
        _ColorB ("Secondary Color", Color) = (0.78, 0.32, 0.92, 1.0)
        _ColorC ("Accent Color", Color) = (0.28, 0.94, 0.88, 1.0)
        _Audio ("Bass Mid High Beat", Vector) = (0, 0, 0, 0)
        _Params ("Theme Time Alpha MR", Vector) = (0, 0, 1, 0)
    }
    SubShader
    {
        Tags { "Queue"="Transparent+2" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Pass
        {
            Cull Off
            ZWrite Off
            Blend SrcAlpha One

            CGPROGRAM
            #pragma target 3.5
            #pragma multi_compile_instancing
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _SpectrumTex,_FlowNoise;
            half4 _ColorA, _ColorB, _ColorC;
            float4 _Audio;
            float4 _Params; // x=theme(0..3), y=time, z=alpha, w=isMR

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            half4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float2 p = i.uv * 2.0 - 1.0; // -1..1
                float dist = length(p);
                float radialMask = smoothstep(1.0, 0.22, dist);
                if (radialMask <= 0.001) discard;

                float theme = _Params.x;
                float t = _Params.y;
                float alpha = saturate(_Params.z);
                float isMr = _Params.w;
                float bass = _Audio.x;
                float mid = _Audio.y;
                float beat = _Audio.w;
                if (theme > 3.5)
                {
                    float2 q=p-float2(0,.47);
                    float2 n=tex2D(_FlowNoise,float2(q.x*.87,q.y*4-t*.07)).xy-.5;
                    float2 warp=tex2D(_FlowNoise,q*float2(2,6)+n*.33+t*.026).yz-.5;
                    float ring=length(q)+.039*n.x+.023*warp.y;
                    float caustic=sin(92*ring-t*5+sin(31*ring-t*1.8)-n.x*.96);
                    float crest=smoothstep(.81,1,caustic);
                    float v=q.x+warp.x*.37+n.x*.17;
                    float streak=exp2(-abs(v)*11)+.46*exp2(-abs(abs(v)-.34)*12);
                    half3 light=lerp(_ColorB.rgb,_ColorA.rgb,smoothstep(-.18,.15,v));
                    float glint=saturate(.25+warp.y*2.17+n.y*1.1);
                    float surface=glint*(.19+.9*crest+beat*.32)+.047*crest*(.4+bass);
                    return half4(light,saturate(surface*streak*alpha*radialMask*.9));
                }

                float spec = tex2D(_SpectrumTex, float2(saturate(dist * 0.9), 0.5)).r;
                half3 col = 0;
                float a = 0;

                if (theme > 0.5 && theme < 1.5)
                {
                    // Cyber Synthwave scrolling neon floor grid
                    float2 gp = p * 12.0;
                    gp.y -= t * (1.8 + bass * 1.4);
                    float2 grid = abs(frac(gp - 0.5) - 0.5) / max(fwidth(gp), 0.004);
                    float lineVal = 1.0 - min(min(grid.x, grid.y), 1.0);
                    float pulseWave = exp(-abs(frac(dist * 2.5 - t * 0.55) - 0.5) * 14.0) * (0.4 + beat * 0.9);
                    col = lerp(_ColorB.rgb, _ColorC.rgb, saturate(dist * 0.9 + pulseWave));
                    a = (lineVal * (0.52 + 0.35 * spec) + pulseWave * 0.38) * radialMask;
                }
                else
                {
                    // Concentric acoustic ripple rings underneath floating vinyl stage
                    float ripple = sin(dist * 28.0 - t * (2.6 + bass * 2.2));
                    float ringLine = smoothstep(0.72, 0.98, ripple) * (0.35 + 0.65 * spec);
                    float centerGlow = exp(-dist * 3.8) * (0.28 + 0.35 * bass + 0.35 * beat);
                    float outerRing = exp(-abs(dist - (0.36 + beat * 0.05)) * 22.0);
                    col = lerp(_ColorA.rgb, _ColorC.rgb, saturate(dist * 0.8 + mid * 0.4));
                    a = (ringLine * 0.35 + centerGlow + outerRing * 0.55) * radialMask;
                }

                if (isMr > 0.5) a *= 0.55;
                return half4(col, saturate(a * alpha));
            }
            ENDCG
        }
    }
}
