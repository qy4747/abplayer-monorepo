Shader "Hidden/ABPlayer/MusicStageDome"
{
    Properties
    {
        _CoverTex ("Album Cover", 2D) = "black" {}
        _SpectrumTex ("Spectrum 32x1", 2D) = "black" {}
        _ColorA ("Primary Color", Color) = (0.35, 0.58, 1.0, 1.0)
        _ColorB ("Secondary Color", Color) = (0.78, 0.32, 0.92, 1.0)
        _ColorC ("Accent Color", Color) = (0.28, 0.94, 0.88, 1.0)
        _Audio ("Bass Mid High Beat", Vector) = (0, 0, 0, 0)
        _StageParams ("Theme HasCover Time Fade", Vector) = (0, 0, 0, 1)
    }
    SubShader
    {
        Tags { "Queue"="Background+20" "RenderType"="Opaque" "IgnoreProjector"="True" }
        Pass
        {
            Cull Front
            ZWrite Off
            ZTest LEqual
            Blend One OneMinusSrcAlpha

            CGPROGRAM
            #pragma target 3.5
            #pragma multi_compile_instancing
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _CoverTex;
            sampler2D _SpectrumTex;
            half4 _ColorA, _ColorB, _ColorC;
            float4 _Audio;       // x=bass, y=mid, z=high, w=beat
            float4 _StageParams; // x=theme(0..3), y=hasCover(0/1), z=time, w=fade
            float _ABP_MusicPassthrough, _ABP_StraightAlpha;

            struct appdata
            {
                float4 vertex : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 localDir : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.localDir = v.vertex.xyz;
                return o;
            }

            float hash21(float2 p)
            {
                p = frac(p * float2(123.34, 456.21));
                p += dot(p, p + 45.32);
                return frac(p.x * p.y);
            }

            float noise2(float2 p)
            {
                float2 i = floor(p);
                float2 f = frac(p);
                f = f * f * (3.0 - 2.0 * f);
                float a = hash21(i);
                float b = hash21(i + float2(1.0, 0.0));
                float c = hash21(i + float2(0.0, 1.0));
                float d = hash21(i + float2(1.0, 1.0));
                return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
            }

            float fbm3(float2 p)
            {
                float v = 0.0;
                float a = 0.5;
                float2x2 rot = float2x2(0.8, 0.6, -0.6, 0.8);
                for (int i = 0; i < 3; i++)
                {
                    v += a * noise2(p);
                    p = mul(rot, p) * 2.04 + float2(1.7, 9.2);
                    a *= 0.5;
                }
                return v;
            }

            half3 sampleFlowCover(float2 uv, float t, float energy)
            {
                float2 p1 = frac(uv * 0.72 + float2(t * 0.025, sin(t * 0.19) * 0.06));
                float2 p2 = frac(uv.yx * 0.65 - float2(t * 0.018, cos(t * 0.15) * 0.05));
                half3 c1 = tex2Dlod(_CoverTex, float4(p1, 0, 5.5)).rgb;
                half3 c2 = tex2Dlod(_CoverTex, float4(p2, 0, 6.0)).rgb;
                return lerp(c1, c2, 0.5) * (0.45 + 0.35 * energy);
            }

            half starField(float3 d, float t, float high)
            {
                float2 sph = float2(atan2(d.x, d.z) * 14.0, asin(clamp(d.y, -1.0, 1.0)) * 18.0);
                float2 cell = floor(sph);
                float2 lv = frac(sph) - 0.5;
                float rnd = hash21(cell);
                if (rnd < 0.84) return 0.0;
                float2 off = float2(hash21(cell + 19.1) - 0.5, hash21(cell + 73.7) - 0.5) * 0.55;
                float dist = length(lv - off);
                float twinkle = 0.55 + 0.45 * sin(t * (2.2 + rnd * 5.0) + rnd * 40.0);
                float star = smoothstep(0.11, 0.012, dist) * twinkle * (0.5 + 0.9 * high);
                return star * smoothstep(-0.15, 0.25, d.y);
            }

            half4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float3 d = normalize(i.localDir);
                float t = _StageParams.z;
                float theme = _StageParams.x;
                float hasCover = _StageParams.y;
                float fade = saturate(_StageParams.w);

                float bass = _Audio.x;
                float mid = _Audio.y;
                float high = _Audio.z;
                float beat = _Audio.w;

                UNITY_BRANCH if (theme>5.5)
                {
                    float3 moon=normalize(float3(-.36,.245,1));
                    float r=length(d-moon);
                    float occlusion=length(d-normalize(moon+float3(.041,.032,0)));
                    float crescent=(1-smoothstep(.123,.126,r))*smoothstep(.12,.124,occlusion);
                    if (_ABP_MusicPassthrough>.5)
                    {
                        float rim=exp2(-abs(r-.124)*258);
                        float corona=exp2(-11*r)*smoothstep(.36,.08,r);
                        half3 moonCol=half3(1,.62,.38)*(crescent*(.85-.65*d.y)+.34*corona)*(.92+.21*mid);
                        moonCol+=half3(1,.54,.26)*rim*(.28+.72*crescent);
                        half alphaBase=saturate(crescent*.96+rim*(.28+.68*crescent)+.32*corona);
                        if (_ABP_StraightAlpha>.5)
                            return half4(saturate(moonCol/max(alphaBase,.001)),alphaBase*fade);
                        return half4(moonCol*fade,alphaBase*fade);
                    }
                    float haze=exp2(-abs(d.y-.11)*6.5);
                    float dusk=exp2(-r*r*4.9);
                    half3 sky=half3(.003,.004,.024)+half3(.042,.041,.16)*haze;
                    sky+=half3(.29,.061,.12)*(haze+.13)*dusk;
                    sky+=half3(1,.57,.35)*(crescent*(.5-.91*d.y)+.32*exp2(-9*r))*(.89+.21*mid);
                    sky+=half3(.98,.45,.22)*exp2(-abs(r-.124)*258)*(.18+.58*crescent);
                    sky+=half3(.33,.29,.41)*starField(d,t,high)*smoothstep(.125,.16,r);
                    return half4(sky*fade,1);
                }
                if (_ABP_MusicPassthrough>.5) return 0;
                // The liquid performances use a dark cyclorama. Reserve a quiet band
                // below the sculpture and make the orbit an off-axis light source.
                UNITY_BRANCH if (theme > 3.5)
                {
                    float ink = step(4.5,theme);
                    half3 night=half3(.002,.004,.011);
                    half3 ice=lerp(half3(.058,.24,.52), _ColorA.rgb,.22);
                    half3 gold=lerp(half3(.96,.33,.095), _ColorC.rgb,.18);
                    if (ink>.5) { ice=half3(.016,.38,.28); gold=half3(.088,.27,.47); }
                    float3 axis=normalize(float3(0,.219,1));
                    float r=length(d-axis);
                    float rim=abs(r-.277-.004*bass);
                    float azimuth=saturate(.5+d.x*1.7+d.y*.45);
                    half3 sky=lerp(gold,ice,azimuth);
                    float dusk=exp2(-4*r*r);
                    half3 light=sky*(.26*exp2(-18*r*r)+.085*dusk);
                    light+=sky*(.24*exp2(-rim*45)+.95*exp2(-rim*650))*(1-ink)*(.4+.6*abs(d.x)*3);
                    float band=exp2(-32*abs(d.y+.042));
                    light+=sky*band*(.045+.05*mid);
                    light*=.16+.84*smoothstep(-.095,.06,d.y);
                    return half4((night+light*(.86+.24*bass)) * fade,1);
                }

                float az = atan2(d.x, d.z); // -pi..pi, forward is +z (az=0)
                float2 equirect = float2(az / (2.0 * UNITY_PI) + 0.5, asin(clamp(d.y, -1.0, 1.0)) / UNITY_PI + 0.5);
                float specU = abs(az) / UNITY_PI;
                float specVal = tex2D(_SpectrumTex, float2(specU, 0.5)).r;

                half3 col = half3(0.02, 0.025, 0.045);

                if (theme < 0.5)
                {
                    // Theme 0: Nebula — 360° Apple-Music-style liquid album nebula + starfield
                    float2 flowUv = float2(az * 1.15, d.y * 2.4);
                    float n1 = fbm3(flowUv + float2(t * 0.08, -t * 0.05));
                    float n2 = fbm3(flowUv * 1.4 + float2(n1 * 1.6 - t * 0.06, n1 * 1.1 + t * 0.04));
                    half3 baseGrad = lerp(_ColorA.rgb * 0.22, _ColorB.rgb * 0.24, saturate(d.y * 0.6 + 0.45));
                    half3 cloudA = _ColorA.rgb * smoothstep(0.28, 0.85, n1) * (0.48 + 0.42 * bass);
                    half3 cloudB = _ColorB.rgb * smoothstep(0.32, 0.88, n2) * (0.42 + 0.38 * mid);
                    half3 cloudC = _ColorC.rgb * smoothstep(0.55, 0.95, n1 * n2 * 1.8) * (0.35 + 0.55 * beat);
                    col = baseGrad + cloudA + cloudB + cloudC;

                    if (hasCover > 0.5)
                    {
                        half3 coverWash = sampleFlowCover(equirect + float2(n1 * 0.08, n2 * 0.06), t, 0.65 + bass * 0.6);
                        col = lerp(col, col * 0.55 + coverWash * 1.15, 0.48);
                    }

                    // Horizon audio-reactive aurora band
                    float horizon = exp(-abs(d.y + 0.03) * (6.5 - specVal * 2.5));
                    col += lerp(_ColorA.rgb, _ColorC.rgb, specVal) * horizon * (0.22 + 0.52 * specVal + 0.35 * beat);
                    col += half3(0.85, 0.92, 1.0) * starField(d, t, high);
                }
                else if (theme < 1.5)
                {
                    // Theme 1: Cyber — Synthwave midnight sky + retro-futuristic audio sun + neon beams
                    half3 zenith = half3(0.018, 0.015, 0.065) + _ColorB.rgb * 0.08;
                    half3 horiz = lerp(_ColorB.rgb * 0.45, _ColorA.rgb * 0.38, 0.45 + 0.25 * sin(az * 2.0 + t * 0.4));
                    col = lerp(horiz, zenith, smoothstep(-0.08, 0.58, d.y));

                    // Forward synthwave sun above horizon (centered at +Z, y ~ 0.16)
                    float2 sunDelta = float2(az, d.y - 0.16);
                    float sunDist = length(sunDelta);
                    float sunRadius = 0.22 + bass * 0.028 + beat * 0.022;
                    float sunMask = smoothstep(sunRadius, sunRadius - 0.012, sunDist);
                    float stripes = smoothstep(0.0, 0.18, sin((d.y - 0.02) * 78.0 - t * 2.2) + (d.y - 0.05) * 4.5);
                    half3 sunCol = lerp(_ColorB.rgb * 1.35, _ColorC.rgb * 1.35, saturate((d.y - 0.02) * 3.2));
                    col += sunCol * sunMask * stripes * 0.95;
                    col += lerp(_ColorB.rgb, _ColorA.rgb, 0.5) * exp(-sunDist * 4.2) * (0.35 + 0.45 * beat);

                    // Audio horizon skyline pulse
                    float waveH = 0.01 + specVal * 0.16;
                    float ridge = smoothstep(waveH + 0.015, waveH - 0.015, d.y) * smoothstep(-0.08, 0.0, d.y);
                    col += _ColorC.rgb * ridge * (0.45 + 0.55 * mid);

                    // Dark below horizon so cyber floor grid pops cleanly
                    col *= smoothstep(-0.28, 0.02, d.y) * 0.85 + 0.15;
                    col += half3(0.80, 0.94, 1.0) * starField(d, t * 1.3, high);
                }
                else if (theme < 2.5)
                {
                    // Theme 2: Aurora — Volumetric overhead northern lights ribbons + tranquil deep sea night
                    half3 skyDark = half3(0.012, 0.028, 0.055) + _ColorA.rgb * 0.06;
                    half3 seaDark = half3(0.008, 0.018, 0.036);
                    col = lerp(seaDark, skyDark, smoothstep(-0.15, 0.25, d.y));

                    float upper = smoothstep(0.02, 0.35, d.y);
                    float2 aUv = float2(az * 1.6, d.y * 3.2);
                    float ribbon1 = sin(aUv.x * 2.1 + t * 0.32 + sin(aUv.y * 2.5 - t * 0.24) * 1.4);
                    float curtain1 = exp(-abs(ribbon1) * (3.2 - mid * 1.2)) * upper;
                    float ribbon2 = sin(aUv.x * 3.4 - t * 0.22 + fbm3(float2(az * 1.8, t * 0.12)) * 3.5);
                    float curtain2 = exp(-abs(ribbon2) * (3.8 - high * 1.4)) * upper;

                    half3 aurA = lerp(_ColorC.rgb, half3(0.18, 0.96, 0.68), 0.45);
                    half3 aurB = lerp(_ColorB.rgb, _ColorA.rgb, 0.5);
                    col += aurA * curtain1 * (0.48 + 0.42 * mid + 0.25 * beat);
                    col += aurB * curtain2 * (0.36 + 0.38 * high);

                    // Subtle mirror shimmer below horizon
                    float lower = smoothstep(0.02, -0.30, d.y);
                    col += (aurA * 0.22 + _ColorA.rgb * 0.18) * lower * (0.35 + 0.45 * specVal) * exp(-abs(d.y + 0.12) * 4.5);
                    col += half3(0.88, 0.96, 1.0) * starField(d, t * 0.7, high * 1.1);
                }
                else
                {
                    // Theme 3: Vinyl Lounge — Audiophile dark velvet theater with warm soft cover glow
                    half3 velvet = half3(0.022, 0.022, 0.028);
                    float forwardFocus = pow(saturate(dot(d, normalize(float3(0.0, 0.06, 1.0)))), 3.2);
                    float zenithSpot = pow(saturate(dot(d, normalize(float3(0.0, 0.82, 0.57)))), 5.0);
                    half3 tintA = lerp(half3(0.82, 0.66, 0.42), _ColorA.rgb, 0.55);
                    half3 tintB = lerp(half3(0.55, 0.42, 0.32), _ColorB.rgb, 0.45);
                    col = velvet + tintA * forwardFocus * (0.24 + 0.22 * bass + 0.18 * beat) + tintB * zenithSpot * 0.18;
                    if (hasCover > 0.5)
                    {
                        half3 softArt = sampleFlowCover(equirect, t * 0.35, 0.55);
                        col += softArt * forwardFocus * 0.32;
                    }
                    float horizonGlow = exp(-abs(d.y + 0.08) * 9.0) * (0.12 + 0.24 * specVal);
                    col += tintA * horizonGlow;
                }

                // Soft Reinhard-like roll-off so bright blooms never clip harshly in VR OLED/LCD
                col = col / (1.0 + col * 0.38);
                return half4(col * fade, 1.0);
            }
            ENDCG
        }
    }
}
