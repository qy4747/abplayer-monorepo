Shader "Hidden/ABPlayer/MusicWorlds/CutLightHall"
{
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Transparent" }
        Pass
        {
            Cull Back ZWrite On
            Blend One Zero
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "CutLight.cginc"
            struct Input { float4 vertex : POSITION; float3 normal : NORMAL; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Output
            {
                float4 pos : SV_POSITION;
                float3 local : TEXCOORD0;
                float3 normal : TEXCOORD1;
                float3 eye : TEXCOORD2;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.local = v.vertex.xyz;
                o.normal = v.normal;
                o.eye = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz;
                return o;
            }

            float noise(float2 p)
            {
                float2 i = floor(p), f = frac(p);
                f = f * f * (3 - 2 * f);
                return lerp(lerp(mwHash(i), mwHash(i + float2(1, 0)), f.x), lerp(mwHash(i + float2(0, 1)), mwHash(i + 1), f.x), f.y);
            }

            float2 shafts(float2 q) { return unity_StereoEyeIndex == 0 ? tex2Dlod(_ShaftsL, float4(q, 0, 0)).rg : tex2Dlod(_ShaftsR, float4(q, 0, 0)).rg; }

            // Average light met between the eye and a point. Beyond the plate nothing gets through, so the
            // sum is taken where the line leaves it and spread over the full length.
            float along(float3 lamp, float3 eye, float3 p, float2 channel)
            {
                float2 a = cutThrough(lamp, eye), b = cutThrough(lamp, p), d = b - a;
                float2 leave = (sign(d) - a) / (d + (d < 0 ? -1e-4 : 1e-4));
                float t = min(1, max(0, min(leave.x, leave.y)));
                float value = dot(shafts((a + d * t) * .5 + .5), channel) * t;
                // Light spreads out as it leaves the lamp, and the eye reads a blade by its edges.
                float open = (lamp.z - _Plane.x) / (lamp.z - lerp(eye.z, p.z, .5));
                return value * (.22 + 2.1 * value) * lerp(.35, 1, open);
            }
            float2 air(float3 eye, float3 p)
            {
                float2 result = float2(along(_LampA.xyz, eye, p, float2(1, 0)), along(_LampB.xyz, eye, p, float2(0, 1)));
                return result * (1 - exp(-length(p - eye) * .085));
            }
            float3 surface(float3 p, float3 n, float extra)
            {
                float2 qa = cutThrough(_LampA.xyz, p), qb = cutThrough(_LampB.xyz, p);
                float3 la = normalize(_LampA.xyz - p), lb = normalize(_LampB.xyz - p);
                float2 fall = float2(_LampA.z - _Plane.x, _LampB.z - _Plane.x) / float2(_LampA.z - p.z, _LampB.z - p.z);
                fall = fall * fall * lerp(4.2, 7.0, _LampA.w);
                return lampColourA() * cutMask(qa, cutBlur(_LampA.xyz, p) + extra) * saturate(dot(n, la) + .06) * fall.x +
                    lampColourB() * cutMask(qb, cutBlur(_LampB.xyz, p) + extra) * saturate(dot(n, lb) + .06) * fall.y;
            }

            half4 frag(Output i) : SV_Target
            {
                float3 p = i.local, n = normalize(i.normal), rd = normalize(p - i.eye);
                bool wall = p.z > _Plane.x - .02 && n.z < -.5, ground = n.y > .5;
                // Calm, low-glare hall illumination; let the wall light blades carry the rhythm naturally.
                float drive = (.22 + .24 * MW_BASS + .16 * MW_KICK + .12 * MW_SNARE + .10 * MW_CHORD_CHANGE) * (1 + .85 * MW_CHORUS) * (1 - .36 * MW_BUILD);

                float2 grid = ground ? p.xz : abs(n.x) > .5 ? p.zy : p.xy;
                float rough = noise(grid * 1.7) * .5 + noise(grid * 6.3) * .3 + noise(grid * 27) * .2;
                float board = .93 + .07 * noise(float2(grid.x * .4, grid.y * 9));
                float albedo = (.1 + .13 * rough) * board;

                float3 light = 0;
                if (ground)
                {
                    // Polished black stone under a film of water. Each beat sends a sharp ripple ring out from the wall.
                    float2 slope = float2(noise(p.xz * 2.3 + MW_TIME * .35) - .5, noise(p.xz * 2.3 + 40 - MW_TIME * .3) - .5) * .02;
                    float2 outward = p.xz - float2(0, _Plane.x);
                    float radius = length(outward);
                    float4 ringDist = radius - _MW_ShellAge * 9.5;
                    float4 ringEnv = exp(-(ringDist * ringDist) / .52) * _MW_ShellPower * exp(-_MW_ShellAge * 1.2);
                    float beatWave = dot(ringEnv * sin(ringDist * 6.8), 1);
                    slope += outward / max(.1, radius) * (sin(radius * 3.4 - MW_TIME * 8) * .011 * MW_BASS + beatWave * .018);
                    float3 normal = normalize(float3(slope.x, 1, slope.y));
                    light += surface(p, normal, 0) * albedo * (.88 + .26 * saturate(dot(ringEnv, 1)));
                    float3 bounce = reflect(rd, normal);
                    if (bounce.z > .01)
                    {
                        float3 hit = p + bounce * ((_Plane.x - p.z) / bounce.z);
                        float2 q = (hit.xy - float2(0, _Plane.y)) / _Plane.zw;
                        float fresnel = .04 + .96 * pow(1 - saturate(-rd.y), 5);
                        float lod = 1.2 + (_Plane.x - p.z) * .16 + rough * .7;
                        light += (lampColourA() + lampColourB() * .7) * cutMask(q, lod) * fresnel * 2.1;
                    }
                }                else if (wall)
                {
                    float2 q = (p.xy - float2(0, _Plane.y)) / _Plane.zw;
                    float2 toA = (q - cutThrough(_LampA.xyz, i.eye)) * _Plane.zw, toB = (q - cutThrough(_LampB.xyz, i.eye)) * _Plane.zw;
                    float cut = cutMask(q, 0), spill = cutMask(q, 4.2) * .5 + cutMask(q, 5.8) * .5;
                    // Through the strokes the lamp itself is visible, and it slides behind them as you move.
                    float3 through = lampColourA() * (.55 + 3.4 * exp(-dot(toA, toA) * .35) + .9 * exp(-length(toA) * .3)) +
                        lampColourB() * (.35 + 2.4 * exp(-dot(toB, toB) * .35) + .65 * exp(-length(toB) * .3));
                    light += through * cut * 1.0;
                    light += (lampColourA() + lampColourB()) * spill * (1 - cut) * albedo * .45;
                }
                else light += surface(p, n, 0) * albedo * 1.15;

                float2 lit = air(i.eye, p);
                light += lampColourA() * lit.x * 1.8 + lampColourB() * lit.y * 1.5;
                light *= drive;
                float horizon = exp(-max(0, p.y - 6) * .12);
                light += lerp(_MW_ColorB.rgb, _MW_ColorC.rgb, .4) * .0035 * horizon;
                if (_LampB.w > .5 && _ABP_StraightAlpha > .5)
                {
                    light *= 1.85;
                    half3 c = mwDither(mwTone(light), i.pos.xy);
                    half hallVeil = .20;
                    bool pillar = !wall && !ground && n.y > -.5 && abs(p.x) < 14.0 && p.z > -22.0;
                    if (pillar)
                    {
                        hallVeil = .50 + .08 * rough;
                    }
                    else if (wall)
                    {
                        float2 q = (p.xy - float2(0, _Plane.y)) / _Plane.zw;
                        float frame = smoothstep(1.45, .85, abs(q.x)) * smoothstep(1.55, .85, abs(q.y));
                        hallVeil = lerp(.22, .50, frame);
                    }
                    else if (ground)
                    {
                        hallVeil = .14 + .34 * smoothstep(26.0, 4.0, length(p.xz));
                    }
                    half litAlpha = saturate(max(c.r, max(c.g, c.b)) * 1.15);
                    half alpha = max(hallVeil, litAlpha);
                    half3 straight = saturate(c / max(alpha, .001));
                    return half4(straight, alpha * MW_FADE);
                }
                half3 colour = mwDither(mwTone(light), i.pos.xy) * MW_FADE;
                return half4(colour, _LampB.w > .5 ? saturate(dot(colour, .5)) : MW_FADE);
            }
            ENDCG
        }
    }
}
