Shader "Hidden/ABPlayer/MusicWorlds/WhaleSongWhale"
{
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Transparent" }
        Pass
        {
            Cull Back ZWrite On
            Blend One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "WhaleSong.cginc"
            float4 _Body;       // swim phase, voice, scale, seed
            struct Input { float4 vertex : POSITION; float3 normal : NORMAL; float2 part : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Output
            {
                float4 pos : SV_POSITION;
                float3 body : TEXCOORD0;
                float3 place : TEXCOORD1;
                float3 normal : TEXCOORD2;
                float3 eye : TEXCOORD3;
                float2 part : TEXCOORD4;
                float3 shape : TEXCOORD5;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            void spine(float along, out float3 centre, out float3 ahead)
            {
                float x = clamp(along * (SPINE - 1), 0, SPINE - 1.001);
                int k = (int)x;
                float f = x - k;
                float3 b = _Spine[k].xyz, c = _Spine[k + 1].xyz;
                float3 a = k > 0 ? _Spine[max(0, k - 1)].xyz : b * 2 - c;
                float3 e = k < SPINE - 2 ? _Spine[min(SPINE - 1, k + 2)].xyz : c * 2 - b;
                float3 m = (c - a) * .5, n = (e - b) * .5;
                float f2 = f * f, f3 = f2 * f;
                centre = b * (2 * f3 - 3 * f2 + 1) + m * (f3 - 2 * f2 + f) + c * (3 * f2 - 2 * f3) + n * (f3 - f2);
                ahead = -normalize(b * (6 * f2 - 6 * f) + m * (3 * f2 - 4 * f + 1) + c * (6 * f - 6 * f2) + n * (3 * f2 - 2 * f));
            }

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float3 b = v.vertex.xyz;
                float along = saturate(-b.z / 15.4), phase = _Body.x;
                float3 centre, ahead;
                spine(along, centre, ahead);
                float3 right = normalize(cross(float3(0, 1, 0), ahead)), up = cross(ahead, right);

                // Whales beat up and down. The stroke grows towards the flukes and lags behind the head.
                float swing = .05 + 1.15 * pow(along, 2.6);
                float wave = phase - along * 4.6;
                float y = b.y + swing * sin(wave) - .06 * sin(phase);
                float slope = swing * 4.6 / 15.4 * cos(wave);
                float3 n = v.normal;
                if (v.part.x > 1.5)
                {
                    float hinge = b.z + 13.7;
                    float pitch = .5 * cos(wave + .5);
                    y += hinge * pitch;
                    slope += pitch;
                }
                else if (v.part.x > .5)
                {
                    float flap = pow(v.part.y, 1.4) * 4.2;
                    y += flap * (.2 * sin(phase * .5 + 1) + .1);
                }
                n = normalize(float3(n.x, n.y + slope * n.z, n.z - slope * n.y));
                float3 p = centre + (right * b.x + up * y) * _Body.z;
                o.body = b;
                o.shape = v.normal;
                o.part = v.part;
                o.place = p;
                o.normal = right * n.x + up * n.y + ahead * n.z;
                o.eye = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz;
                o.pos = UnityObjectToClipPos(float4(p, 1));
                return o;
            }

            half4 frag(Output i) : SV_Target
            {
                float3 n = normalize(i.normal), gaze = i.place - i.eye;
                float range = length(gaze);
                gaze /= range;
                float along = -i.body.z / 15.4, voice = _Body.y;
                float girth = atan2(i.body.y + .15, abs(i.body.x)) / 1.5708;    // -1 belly, 0 flank, 1 back
                bool torso = i.part.x < .5;
                float facing = saturate(-dot(n, gaze));

                // Countershaded: slate back, pale throat, white under the long fins.
                float pale = torso ? smoothstep(-.12, -.5, girth + .22 * smoothstep(.25, .75, along)) * smoothstep(.72, .5, along)
                    : i.part.x < 1.5 ? smoothstep(.1, -.4, i.shape.y) : smoothstep(.1, -.4, i.shape.y) * .6;
                float mottle = seaRipple(float2(i.body.z * .8, girth * 2.2 + sign(i.body.x) * 3) + _Body.w, 2.3);
                half3 skin = lerp(half3(.012, .022, .032), half3(.13, .17, .19), pale * (.75 + .5 * mottle));

                float above = saturate(n.y * .75 + .25);
                float web = seaRipple(i.place.xz * .55 + i.place.y * .1, MW_TIME * .6);
                half3 c = skin * _Moon * (above * (1.6 + 9 * web * saturate(n.y)) + .5);
                c += seaColour(reflect(gaze, n)) * (.12 + 1.6 * pow(1 - facing, 3));
                float rim = pow(1 - facing, 3.2);
                c += _Moon * rim * (.3 + .7 * above) * (.6 + voice);

                // The song crosses the body from throat to tail.
                float delay = along * 1.5;
                half3 glow = 0;
                if (torso)
                {
                    float throat = smoothstep(-.18, -.34, girth) * smoothstep(.5, .4, along) * smoothstep(.035, .1, along);
                    float lane = i.body.x * 6.2 * lerp(1.7, 1, smoothstep(.05, .28, along));
                    float groove = abs(frac(lane) - .5) * 2, id = abs(floor(lane) + .5) - .5;
                    float width = fwidth(lane) * 2;
                    float bar = smoothstep(.34 + width, .34 - width, 1 - groove) * saturate(1.2 - width);
                    c *= 1 - .55 * throat * smoothstep(.5, .95, groove);
                    float tone = mwHeard(saturate(id / 9), delay);
                    glow += lerp(_Glow, _MW_ColorA.rgb, saturate(id / 8)) * bar * throat * tone * tone * (3 + 9 * MW_CHORUS);
                }
                // A star chart of photophores. Each has its own note.
                float2 chart = float2(along * 62, girth * (torso ? 11 : 3) + (torso ? 0 : i.part.y * 34));
                if (!torso) chart.x *= 2;
                float2 cell = floor(chart);
                float soft = fwidth(chart.x) + .02;
                for (int y = -1; y <= 1; y++)
                for (int x = -1; x <= 1; x++)
                {
                    float2 id = cell + float2(x, y);
                    float3 h = mwHash3(id + _Body.w * 7 + (i.body.x > 0 ? 141 : 100));
                    float2 away = chart - id - .15 - .7 * h.xy;
                    float big = pow(h.z, 7);
                    float r = lerp(.05, .26, big), d = length(away);
                    float dotted = smoothstep(r + soft, r - soft, d) + .3 * exp(-d * d / (r * r * 9));
                    float note = mwHeard(frac(h.x * 7.13), delay);
                    float flank = (girth - .12 + .2 * along) / .22;
                    float lateral = torso ? exp(-flank * flank) + .28 * smoothstep(0, .5, girth) : .55;
                    glow += lerp(_Glow, _MW_ColorA.rgb, h.y * h.y * .8) * dotted * lateral * (.3 + 5 * note * note) * (.35 + big) * step(.3, h.z);
                }
                c += glow * (1.5 + voice * 2 + 2 * MW_CHORUS) * (.90 + .22 * MW_KICK + .25 * MW_SNARE + .22 * MW_CHORD_CHANGE) * (1 - .42 * MW_BUILD);

                if (torso && abs(i.body.x) > .5)
                {
                    float2 side = float2(i.body.y + .3, i.body.z + 2.95);
                    float eye = length(side * float2(1.25, 1));
                    c *= smoothstep(.1, .16, eye) * .75 + .25;
                    float lid = (eye - .13) / .03;
                    c += _Moon * (smoothstep(.034, .014, length(side - float2(.035, .02))) * 1.6 + exp(-lid * lid) * .1);
                }

                float visible = seaClear(range) * smoothstep(.2, .7, range);
                bool room = _MW_Line.w > .5;
                c = mwTone(room ? c * visible : lerp(seaColour(gaze), c, visible));
                return half4(mwDither(c, i.pos.xy) * MW_FADE, (room ? saturate(visible * 1.6) : 1) * MW_FADE);
            }
            ENDCG
        }
    }
}
