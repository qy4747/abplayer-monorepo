Shader "Hidden/ABPlayer/MusicWorlds/EventHorizon"
{
    Properties
    {
        _Orbits ("Inverse radius by ray and sweep", 2D) = "black" {}
        _Escapes ("Total sweep of escaping rays", 2D) = "black" {}
        _Nebula ("Pre-baked galactic nebula", 2D) = "black" {}
        _DiskNoise ("Pre-baked periodic disk streak noise", 2D) = "gray" {}
    }
    SubShader
    {
        Tags { "Queue"="Background+10" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite Off
            Blend One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "MusicWorld.cginc"
            sampler2D _Orbits, _Escapes, _Nebula, _DiskNoise;
            float4 _Hole, _Axis, _Bend;

            static const float INNER = 2.7, OUTER = 9.4;
            static const float TEXT_IN = 7.8, TEXT_OUT = 18;

            struct Input { float4 vertex : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Output
            {
                float4 pos : SV_POSITION;
                float3 ray : TEXCOORD0;
                float4 holeDirDist : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                float3 eye = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz;
                o.ray = v.vertex.xyz - eye;
                float3 to = (_Hole.xyz - eye) / _Hole.w;
                float dist = length(to);
                o.holeDirDist = float4(to / max(1e-5, dist), dist);
                return o;
            }

            half3 stars(float3 d, float spread)
            {
                half3 sum = 0;
                float3 m = abs(d);
                float2 uv; float face;
                if (m.x > m.y && m.x > m.z) { uv = d.yz / m.x; face = d.x > 0 ? 1 : 2; }
                else if (m.y > m.z) { uv = d.xz / m.y; face = d.y > 0 ? 3 : 4; }
                else { uv = d.xy / m.z; face = d.z > 0 ? 5 : 6; }
                [unroll] for (int layer = 0; layer < 2; layer++)
                {
                    float scale = layer ? 74 : 27;
                    float2 q = uv * scale, cell = floor(q);
                    float3 h = mwHash3(cell + face * 131 + layer * 57);
                    if (h.z < (layer ? .518 : .611)) continue;
                    float h2 = h.z * h.z, h4 = h2 * h2, h6 = h4 * h2;
                    float bright = layer ? h6 * h.z * 1.5 : h6 * h6 * h.z * 9;
                    float2 offset = frac(q) - .5 - (h.xy - .5) * .7;
                    float size = max(.028, spread * scale * .62);
                    float invS2 = 1.0 / (size * size);
                    float d2 = dot(offset, offset) * invS2;
                    if (d2 > 8.5) continue;
                    float energy = min(1, .0011 * invS2);
                    float glow = exp(-d2);
                    float warm = frac(h.z * 91.7);
                    half3 tint = lerp(half3(.62, .78, 1), half3(1, .8, .6), warm);
                    sum += tint * glow * bright * energy;
                }
                return sum;
            }

            half3 nebula(float3 d)
            {
                float2 uv = float2(atan2(d.x, d.z) * .15915494 + .5, acos(clamp(d.y, -1.0, 1.0)) * .31830989);
                half4 n = tex2Dlod(_Nebula, float4(uv, 0, 0));
                // Cold behind the fire: the sky takes the colour the disk does not use.
                half3 tint = lerp(_MW_ColorC.rgb, _MW_ColorB.rgb, n.g);
                tint = lerp(tint, dot(tint, .4), .2);
                float grain = mwHash(floor(d.xy * 900) + floor(d.z * 900));
                return tint * (n.r * .3 + n.b * .004) + half3(.7, .8, 1) * n.b * n.a * step(.985, grain) * .05;
            }
            // The disk as a record. Radius selects a band and the angle behind the needle selects how long
            // ago it sounded, so four seconds of the song are always visible in its grooves.
            half4 disk(float r, float angle, float g, float spread)
            {
                float t = MW_TIME;
                float edge = smoothstep(INNER, INNER + .35, r) * (1 - smoothstep(OUTER - 3.4, OUTER, r));
                if (edge <= 0) return 0;
                float across = saturate((r - INNER) / (OUTER - INNER));
                float turn = angle / 6.2831853;
                float ago = frac(turn - t * .23);
                // Twenty-two grooves, one band each.
                float groove = across * 22, band = (floor(groove) + .5) / 22;
                float heard = mwHeard(saturate(lerp(across, band, .7) * .92 + .02), ago * 4.1);
                heard *= smoothstep(1, .82, ago);

                // Differential rotation shears any fixed pattern forever, so cross-fade two short-lived ones.
                float omega = 1.5 * pow(r, -1.5) * 2.4;
                float lr = log(r);
                float streaks = 0;
                [unroll] for (int k = 0; k < 2; k++)
                {
                    float life = frac(t * .055 + k * .5);
                    float swirl = turn - omega * (life - .5) * 18 / 6.2831853 + k * .37;
                    float weight = 1 - abs(life * 2 - 1);
                    half3 n = tex2Dlod(_DiskNoise, float4(swirl, lr + k * .43, 0, 0)).rgb;
                    streaks += dot(n, half3(.42, .34, .24)) * weight;
                }
                streaks = pow(saturate(streaks * 1.16), 2.6) * 2.7;
                float fine = saturate(1 - spread * 26 / 6.2831853 * 2);
                float gap = smoothstep(.5, .34, abs(frac(groove) - .5));
                float cutIn = lerp(1, .28 + .72 * gap, fine * .85);

                float heat = pow(INNER / r, 1.35);
                float shells = 0;
                if (dot(_MW_ShellPower, 1) > .002)
                {
                    float4 front = INNER + _MW_ShellAge * 6.4;
                    float4 ds = (r - front) / (.20 + .12 * _MW_ShellAge);
                    shells = dot(_MW_ShellPower * exp(-ds * ds - _MW_ShellAge * 1.35), 1);
                }
                float power = heat * (.18 + .52 * streaks) * (.68 + .48 * MW_BASS + .25 * MW_KICK) + heard * heard * (1.80 - .65 * across) * (.6 + .6 * streaks);
                power += shells * (.62 + 1.15 * streaks) * 2.05;
                power += streaks * heat * MW_SNARE * .45 + edge * MW_CHORD_CHANGE * .30;
                power *= cutIn * edge * (1 + 1.45 * MW_CHORUS) * (1 - .45 * MW_BUILD);
                float shift = pow(g, 2.3);
                power *= shift;

                float temperature = saturate(heat * 1.15 * g + heard * .26 + shells * .30 + MW_SNARE * .35 + MW_CHORD_CHANGE * .28);
                half3 cool = lerp(_MW_ColorB.rgb, _MW_ColorC.rgb, .35 * sin(MW_CHORD_HUE * 6.2831853) + .35);
                half3 warm = lerp(_MW_ColorA.rgb, _MW_ColorC.rgb, .25 * MW_CHORD_CHANGE);
                half3 tone = lerp(cool * .8, warm, smoothstep(.08, .42, temperature));
                tone = lerp(tone, half3(1, .94, .85), smoothstep(.45, 1.02, temperature));
                float cover = saturate(edge * (.34 + .75 * streaks + heard * .5));
                return half4(tone * power * 1.75, cover * .86);
            }

            float strokes(sampler2D plate, float4 extent, float r, float angle, float centre, float spread)
            {
                if (extent.z < .5) return 0;
                float across = (r - TEXT_IN) / (TEXT_OUT - TEXT_IN);
                float d = frac((angle - centre) / 6.2831853 + .5) - .5;
                // Longer lines wrap further around the hole instead of shrinking.
                float arc = lerp(.2, .36, saturate((extent.x - .12) / .34));
                float2 uv = float2(.5 + d / arc * extent.x * 2, .5 + (across - .5) * extent.y * 2.3);
                if (abs(uv.x - .5) > extent.x + .02 || abs(across - .5) > .6) return 0;
                float lod = max(0, log2(spread * 2048 / max(.1, r) * .35));
                float2 ink = tex2Dlod(plate, float4(uv, 0, lod)).rg;
                return ink.r + .16 * ink.g * ink.g;
            }

            half4 frag(Output i) : SV_Target
            {
                float3 rd = normalize(i.ray);
                float3 ch = i.holeDirDist.xyz;
                float distance = i.holeDirDist.w;
                float3 n = _Axis.xyz;
                float3 side = cross(ch, rd);
                float s = length(side), c = dot(rd, ch);
                float angle = atan2(s, c);
                bool mr = _MW_Line.w > .5;
                bool hasWords = _MW_Extent.z > .5 || (_MW_ExtentOld.z > .5 && _MW_Line.x < 2.2);
                bool hasJets = MW_CHORUS > .005 && MW_DROP > .005;
                float orbitBound = mr ? (hasWords ? .76 : .48) : (hasWords ? 1.25 : 1.0);
                float activeBound = max(orbitBound, _Bend.x + .50);
                bool outsideActive = angle > activeBound;

                if (mr && outsideActive)
                {
                    if (!hasJets) discard;
                    float3 toAxisCheck = cross(rd, n);
                    float axisLen2 = max(1e-6, dot(toAxisCheck, toAxisCheck));
                    if (abs(dot(ch, toAxisCheck)) * distance * rsqrt(axisLen2) > 2.0) discard;
                }

                float3 y = s > 1e-5 ? (rd - ch * c) / s : float3(1, 0, 0);
                float3 x = -ch;
                float pixel = 1.15 / max(512.0, _ScreenParams.y);

                // Drops and strong beats send a ripple through spacetime itself. It bends the sky without touching the lyrics.
                float ripple = 0;
                if (!mr || !outsideActive)
                {
                    if (dot(_MW_ShellPower, 1) > .002)
                    {
                        float4 front = _Bend.x + _MW_ShellAge * .68;
                        float4 d4 = angle - front;
                        ripple = dot(_MW_ShellPower * exp(-d4 * d4 * 80 - _MW_ShellAge * 1.2) * sin(d4 * 34), 1) * .019;
                    }
                    if (MW_DROP < 5.0)
                    {
                        float drop = angle - _Bend.x - MW_DROP * .5;
                        ripple += .055 * exp(-drop * drop * 26 - MW_DROP * .7) * sin(drop * 16);
                    }
                }

                float off = (angle + ripple * smoothstep(0, .25, angle) - _Bend.x) / 3.14159265;
                float ray = .5 + .5 * sign(off) * sqrt(abs(off));

                // Fast VR sky-only path outside the hole/disk/lyrics/halo cone.
                if (!mr && outsideActive && !hasJets)
                {
                    float escapeFast = tex2Dlod(_Escapes, float4(ray, .5, 0, 0)).r;
                    float snF, csF;
                    sincos(max(0, escapeFast), snF, csF);
                    float3 dFast = normalize(csF * x + snF * y);
                    half3 skyFast = (stars(dFast, pixel) + nebula(dFast)) * (1 - .6 * MW_BUILD);
                    return half4(mwDither(mwTone(skyFast), i.pos.xy) * MW_FADE, MW_FADE);
                }

                half3 light = 0;
                float through = 1;
                if (angle <= orbitBound)
                {
                    float impact = s * _Bend.y / sqrt(1 - 1 / _Bend.y);
                    float3 plane = cross(x, y);
                    float spin = dot(plane, n);

                    // The ray's own plane cuts the disk once every half turn: the direct view, then the far
                    // side bent over the top, then ever thinner copies that make up the photon ring.
                    float crossing = atan2(-dot(n, x), dot(n, y));
                    if (crossing < 0) crossing += 3.14159265;
                    float3 east = normalize(cross(n, x)), north = cross(n, east);
                    // Text sits behind the hole, reading left to right for the listener.
                    float behind = atan2(dot(-x, north), dot(-x, east));
                    float age = _MW_Line.x;
                    float centreNew = behind - .1 * exp(-age * 1.7) + .012 * age;
                    float centreOld = behind + .012 * age + .5 * age * age * .55;
                    int maxOrder = angle < _Bend.x * 1.18 ? 3 : (angle < _Bend.x * 2.55 ? 2 : 1);
                    for (int order = 0; order < maxOrder; order++)
                    {
                        float phi = crossing + order * 3.14159265;
                        float u = tex2Dlod(_Orbits, float4((phi / _Bend.w * 255 + .5) / 256, ray, 0, 0)).r;
                        if (u < 1 / (TEXT_OUT + 1) || u > 1 / INNER) continue;
                        float r = 1 / u, sn, cs;
                        sincos(phi, sn, cs);
                        float3 p = cs * x + sn * y;
                        float around = atan2(dot(p, north), dot(p, east));
                        float spread = pixel * distance * (order ? 1.6 : 1);
                        if (r < OUTER)
                        {
                            float g = sqrt(1 - 1.5 / r) / max(.35, 1 + sqrt(.5 / (r * r * r)) * impact * spin);
                            half4 ring = disk(r, around, g, spread);
                            light += through * ring.rgb;
                            through *= 1 - ring.a;
                        }

                        if (hasWords && r > TEXT_IN - .8)
                        {
                            float write = mwLineIn(.9) * mwLineOut(.7);
                            float ink = strokes(_MW_Plate, _MW_Extent, r, around, centreNew, spread);
                            float d = frac((around - centreNew) / 6.2831853 + .5) - .5;
                            float arc = lerp(.2, .36, saturate((_MW_Extent.x - .12) / .34));
                            float along = .5 + d / arc;
                            float sung = smoothstep(.05, -.02, along - _MW_Line.y);
                            float lead = exp(-abs(along - _MW_Line.y) * 16);
                            half3 tint = lerp(_MW_ColorA.rgb * .8 + .16, half3(1.6, 1.5, 1.36), sung);
                            light += through * ink * write * (tint + lead * (1 + MW_BEAT) * _MW_ColorC.rgb) * 1.25;

                            float gone = exp(-age * 2.1);
                            float old = strokes(_MW_PlateOld, _MW_ExtentOld, r + age * 2.6, around, centreOld, spread);
                            light += through * old * gone * lerp(half3(1, .4, .2), _MW_ColorA.rgb, gone) * 1.1;
                        }
                    }
                }

                bool caught = angle < _Bend.x;
                half3 sky = 0;
                if (!caught && !mr)
                {
                    float escape = tex2Dlod(_Escapes, float4(ray, .5, 0, 0)).r;
                    float sn, cs;
                    sincos(max(0, escape), sn, cs);
                    float3 d = normalize(cs * x + sn * y);
                    sky = (stars(d, pixel) + nebula(d)) * (1 - .6 * MW_BUILD);
                }
                // The photon ring: light that has circled the hole at least once.
                float rim = (angle - _Bend.x) / _Bend.x;
                if (rim > 0 && rim < 1.2) light += through * lerp(_MW_ColorA.rgb, half3(1, .95, .88), .55) *
                    (exp(-rim * 60) * 1.55 + exp(-rim * 9) * .12) * (.48 + .65 * MW_BASS + .32 * MW_KICK + MW_CHORUS);

                // Jets only exist while the chorus feeds the hole.
                if (hasJets)
                {
                    float3 to = ch * distance;
                    float3 toAxis = cross(rd, n);
                    float toAxisLen2 = max(1e-4, dot(toAxis, toAxis));
                    float apart = abs(dot(to, toAxis)) * rsqrt(toAxisLen2);
                    if (apart < 2.0)
                    {
                        float t0 = dot(cross(to, n), toAxis) / toAxisLen2;
                        float height = dot(rd * t0 - to, n);
                        float reach = abs(height);
                        float wander = .05 * reach * sin(reach * .9 - MW_TIME * 3) * smoothstep(1, 8, reach) * .3;
                        float knots = mwHeard(.1, reach * .09);
                        float core = .035 + reach * .016, sheath = .2 + reach * .11;
                        float jet = exp(-pow(apart + wander, 2) / (core * core)) * (.4 + 1.6 * knots * knots) +
                            .1 * exp(-apart * apart / (sheath * sheath));
                        jet *= exp(-reach * .16) * smoothstep(1, 2.4, reach) * step(0, t0);
                        light += jet * lerp(_MW_ColorC.rgb, half3(.85, .93, 1), .55) * MW_CHORUS * smoothstep(0, .8, MW_DROP) * 1.6 * (height < 0 ? through : 1);
                    }
                }
                // Bloom the lens of the headset would never add by itself.
                if (!caught && angle < _Bend.x + .50)
                {
                    float halo = exp(-max(0, angle - _Bend.x) * 5.5);
                    light += halo * halo * _MW_ColorA.rgb * (.04 + .1 * MW_CHORUS + .05 * MW_BASS + .07 * MW_BEAT) * through;
                }

                half3 colour = mwDither(mwTone(light + sky * through), i.pos.xy) * MW_FADE;
                float solid = mr ? saturate(max(caught ? 1 : 0, max(1 - through, dot(light, .5)))) : 1;
                return half4(colour, solid * MW_FADE);
            }
            ENDCG
        }
    }
}
