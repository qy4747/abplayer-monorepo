Shader "Hidden/ABPlayer/MusicWorlds/WhaleSongPlankton"
{
    SubShader
    {
        Tags { "Queue"="Transparent+2" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite Off
            Blend One One, One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "WhaleSong.cginc"
            float _Role;        // 0 drifting, 1 the current line, 2 the line before
            struct Input { float4 vertex : POSITION; float2 corner : TEXCOORD0; float4 data : TEXCOORD1; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Output { float4 pos : SV_POSITION; float2 corner : TEXCOORD0; half3 tint : COLOR; UNITY_VERTEX_OUTPUT_STEREO };

            // Water shouldered aside by the leading whale.
            float3 shoved(float3 p, out float stir)
            {
                float best = 1e6;
                float3 away = 0;
                for (int k = 0; k < SPINE; k += 2)
                {
                    float3 d = p - _Spine[k].xyz;
                    float m = dot(d, d);
                    if (m < best) { best = m; away = d; }
                }
                stir = exp(-best * .11);
                return away / max(.3, sqrt(best)) * stir * 1.9;
            }
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float t = MW_TIME;
                o.corner = v.corner;
                float3 p;
                half3 tint;
                float size, stir;
                if (_Role < .5)
                {
                    // Marine snow, wrapped around the listener.
                    float3 q = frac(v.vertex.xyz + float3(.0035, -.0028, -.005) * t * lerp(.4, 1.8, v.data.x));
                    p = (q - .5) * float3(26, 14, 26);
                    p += .35 * float3(sin(t * .31 + v.data.y * 50), sin(t * .22 + v.data.z * 50), cos(t * .27 + v.data.w * 50));
                    p += shoved(p, stir);
                    float touched = 0;
                    for (int k = 0; k < 16; k++)
                    {
                        float3 d = p - _Wake[k].xyz;
                        touched = max(touched, exp(-dot(d, d) * 30) * _Wake[k].w);
                    }
                    // A chorus sets the water alight; gentle beat rings and harmonic shimmer travel through the snow.
                    float reach = length(p), note = mwHeard(v.data.w, reach / 8);
                    float4 miss = (reach - _MW_ShellAge * 8.8) / .85;
                    float ring = dot(exp(-miss * miss) * _MW_ShellPower * exp(-_MW_ShellAge * .98), 1);
                    float bloom = MW_CHORUS * smoothstep(MW_DROP * 9, MW_DROP * 9 - 3, reach);
                    // Resting water carries only a sparse snow; the full field is kept for the climax.
                    float climax = smoothstep(.3, .9, MW_CHORUS);
                    float share = .1 + .9 * climax;
                    float order = frac(v.data.y * 7.13 + v.data.z * 3.71);
                    float shown = 1 - smoothstep(share - .05, share, order);
                    float power = .05 + .18 * pow(v.data.z, 4) + (.5 + 9 * bloom) * note * note * v.data.x + ring * (.3 + .55 * climax + 4.5 * bloom) + MW_CHORD_CHANGE * .28 * climax + stir * 1.2;
                    power = power * shown * (.4 + .6 * climax) + touched * 6;
                    power *= 1 - .42 * MW_BUILD;
                    half3 harmonicTint = lerp(_Moon, _Glow, saturate(v.data.x + touched + ring * .28 + MW_CHORD_CHANGE * .35));
                    tint = lerp(harmonicTint, _MW_ColorA.rgb, saturate(step(.84, v.data.y) * .8 * bloom)) * power;
                    size = lerp(.007, .022, pow(v.data.y, 5)) * (1 + .8 * touched + .5 * bloom + .28 * saturate(ring));
                }
                else
                {
                    bool old = _Role > 1.5;
                    float2 uv = v.vertex.xy;
                    float ink = old ? tex2Dlod(_MW_PlateOld, float4(uv, 0, 1)).r * _MW_ExtentOld.z : tex2Dlod(_MW_Plate, float4(uv, 0, 1)).r * _MW_Extent.z;
                    float age = _MW_Line.x;
                    float order = (uv.x - .5) / max(.02, old ? _MW_ExtentOld.x : _MW_Extent.x) * .5 + .5;
                    float settle = old ? 1 : saturate(age * 1.3 - order * .5 - v.data.x * .2);
                    settle = settle * settle * (3 - 2 * settle);
                    float leave = saturate(((old ? age : -_MW_Line.z) + .12 - order * .2 - v.data.x * .12) * 1.4);
                    if (ink < .12 || settle <= 0 || leave >= 1) { o.pos = float4(0, 0, 0, 1); return o; }

                    float angle = (uv.x - .5) * 1.62, radius = 6.6;
                    float3 home = float3(sin(angle) * radius, .35 + (uv.y - .5) * 2.67, cos(angle) * radius);
                    // The swell carries the words. They breathe, they do not sit.
                    home.y += .16 * sin(angle * 2.4 + t * .55) + .07 * sin(angle * 5 - t * .8);
                    home.z += .22 * sin(angle * 3 - t * .4);
                    home += (v.data.yzw - .5) * .022;
                    // Keep the gathering cloud on the same swell as its destination stroke.
                    p = home + (v.data.yzw - .5) * float3(.76, .42, .6) * (1 - settle);
                    float curl = (1 - settle) * 3.1 + v.data.y * 6.28;
                    p += float3(sin(curl), cos(curl * .8), sin(curl * .7)) * settle * (1 - settle) * .5;
                    float3 current = float3(sin(home.y * 3 + t) * .5, .32 + .3 * sin(home.x * 2 + v.data.z * 5), -.7) + (v.data.wyz - .5) * 1.5;
                    p += current * leave * .3;
                    p += shoved(p, stir) * .4;

                    float sung = old ? 1 : smoothstep(order - .06, order + .06, _MW_Line.y * 1.1);
                    float note = mwHeard(abs(uv.x - .5) * 1.6, abs(uv.x - .5));
                    float twinkle = .8 + .2 * sin(t * 2.2 + v.data.x * 60);
                    tint = lerp(_Glow, half3(.86, 1, .97), lerp(.12, .75, sung));
                    tint *= lerp(.75, 2.3, sung) * twinkle * (1 + .7 * note) * smoothstep(.12, .5, ink) *
                        settle * (1 - leave) * (1 - leave) * (1 + stir);
                    size = lerp(.026, .031, v.data.y);
                    tint *= smoothstep(.5, 2.6, length(p));
                }
                o.pos = UnityObjectToClipPos(float4(mwSprite(p, v.corner, size, tint), 1));
                // Unlit snow costs nothing once its quad has no area.
                if (max(tint.r, max(tint.g, tint.b)) < .002) o.pos = float4(0, 0, 0, 1);
                o.tint = tint * MW_FADE;
                return o;
            }
            half4 frag(Output i) : SV_Target
            {
                float d = dot(i.corner, i.corner), fall = saturate(1 - d);
                return mwAdditive(mwTone(i.tint * (smoothstep(.3, .02, d) + fall * fall * fall * .3)));
            }
            ENDCG
        }
    }
}
