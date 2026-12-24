Shader "Hidden/ABPlayer/MusicStageSpectrum"
{
    Properties
    {
        _SpectrumTex ("Spectrum 32x1", 2D) = "black" {}
        _ColorA ("Primary Color", Color) = (0.35, 0.58, 1.0, 1.0)
        _ColorB ("Secondary Color", Color) = (0.78, 0.32, 0.92, 1.0)
        _ColorC ("Accent Color", Color) = (0.28, 0.94, 0.88, 1.0)
        _Audio ("Bass Mid High Beat", Vector) = (0, 0, 0, 0)
        _Params ("Mode Time Alpha Glow", Vector) = (0, 0, 1, 1)
        _Glyph ("Active glyph", Vector) = (0, 0, 0, 0)
    }
    SubShader
    {
        Tags { "Queue"="Transparent+6" "RenderType"="Transparent" "IgnoreProjector"="True" }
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

            sampler2D _SpectrumTex;
            half4 _ColorA, _ColorB, _ColorC;
            float4 _Audio;
            float4 _Glyph;
            float4 _Params; // x=mode(0=bars, 1=ringWave, 2=haloGlow), y=time, z=alpha, w=glow

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                half4 color : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                half4 color : COLOR;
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
                o.color = v.color;
                if (_Params.x > 2.5)
                {
                    float3 seed=v.vertex.xyz;
                    float side=seed.x<.5 ? -1:1;
                    float life=frac(seed.y+_Params.y*(.16+.2*seed.z));
                    float arc=sin(life*UNITY_PI);
                    float3 p=float3(side*(.46+.62*abs(2*seed.x-1)+.12*life),
                        -.095+.32*life*life+.08*sin(6*seed.x+life*3+_Params.y),
                        -.22+.52*seed.z+.1*arc);
                    // A handful of glints shed from the current word into the room.
                    if(seed.z>.65)
                    {
                        p.x=_Glyph.x+(seed.x-.5)*life*.42;
                        p.y=.014+.16*life*life+.015*sin(seed.z*48+life*7);
                        p.z=-.05+.45*life;
                        arc*=_Glyph.z;
                    }
                    float size=(.004+.007*seed.z+.006*_Audio.z)*(.5+.5*arc);
                    p.xy+=(v.uv*2-1)*size;
                    o.pos=UnityObjectToClipPos(float4(p,1));
                    o.color=half4(.72,.93,1,arc*(.69+.47*_Audio.x+.53*_Audio.z));
                }
                return o;
            }

            half4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float mode = _Params.x;
                float t = _Params.y;
                float masterAlpha = saturate(_Params.z);
                float glow = _Params.w;

                if (mode < 0.5)
                {
                    // Mode 0: 3D Spectrum bar pill (uv.x across bar width 0..1, uv.y along bar height 0..1, color.r = band norm, color.g = energy)
                    float2 centered = abs(i.uv - 0.5) * 2.0;
                    float edgeX = smoothstep(1.0, 0.45, centered.x);
                    float edgeY = smoothstep(1.0, 0.82, centered.y);
                    float core = smoothstep(0.65, 0.0, centered.x);
                    float gradT = saturate(i.uv.y);
                    half3 bandCol = lerp(_ColorA.rgb, _ColorB.rgb, i.color.r);
                    half3 col = lerp(bandCol, _ColorC.rgb, gradT * 0.78);
                    col += half3(0.45, 0.48, 0.55) * core * pow(gradT, 1.8) * (0.4 + 0.8 * i.color.g);
                    float a = edgeX * edgeY * (0.48 + 0.52 * i.color.g) * masterAlpha;
                    return half4(col * glow, saturate(a));
                }
                else if (mode < 1.5)
                {
                    // Mode 1: Audio-reactive glowing ring / beat shockwave (uv 0..1 quad)
                    float2 p = i.uv * 2.0 - 1.0;
                    float r = length(p);
                    float ang = atan2(p.y, p.x);
                    float specU = abs(ang) / UNITY_PI;
                    float spec = tex2D(_SpectrumTex, float2(specU, 0.5)).r;
                    float targetR = 0.72 + spec * 0.14 * _Audio.x;
                    float ring = exp(-abs(r - targetR) * 28.0);
                    float softHalo = exp(-abs(r - targetR) * 8.5) * 0.42;
                    float shimmer = 0.78 + 0.22 * sin(ang * 8.0 + t * 2.4);
                    half3 col = lerp(_ColorA.rgb, _ColorC.rgb, saturate(spec * 1.2 + 0.2));
                    float a = (ring + softHalo) * shimmer * masterAlpha * smoothstep(1.0, 0.88, r);
                    return half4(col * glow, saturate(a));
                }
                else
                {
                    // Mode 2: Soft radial bokeh / vinyl backlight aura
                    float2 p = i.uv * 2.0 - 1.0;
                    float r = length(p);
                    float radial = pow(saturate(1.0 - r), 2.3);
                    float pulse = 0.75 + 0.35 * _Audio.x + 0.45 * _Audio.w;
                    half3 col = lerp(_ColorB.rgb, _ColorA.rgb, saturate(1.0 - r * 0.9)) * i.color.rgb;
                    return half4(col * pulse * glow, saturate(radial * i.color.a * masterAlpha));
                }
            }
            ENDCG
        }
    }
}
