Shader "Hidden/ABPlayer/MusicWorlds/LightForest"
{
    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite Off
            Blend One One, One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "MusicWorld.cginc"
            struct Input
            {
                float4 vertex : POSITION;
                float2 corner : TEXCOORD0;
                float4 data : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos : SV_POSITION;
                float2 corner : TEXCOORD0;
                half3 tint : COLOR;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float t = MW_TIME;
                float3 p = v.vertex.xyz;
                float radius = length(p.xz), reach = length(p);
                float band = saturate((p.y + 4) / 8.2);

                // Sound leaves the listener at eight metres a second: near lamps play now, far lamps play then.
                float heard = mwHeard(band * .94 + .02, radius / 8);
                float kick = mwHeard(.05, radius / 8), body = mwHeard(.34, radius / 8);

                // Calm passages stay cleanly on the rolling 3D spectrum sheet; only genuine loudness + spectral
                // fluctuation wakes the full-room forest volume (MW_CHORUS).
                float melodyY = lerp(-2.15, 1.10, MW_MELODY);
                float swell = melodyY + 1.75 * kick * exp(-radius * .05) + .90 * body + .35 * MW_KICK * exp(-radius * .08) +
                    .40 * sin(p.x * .42 + t * .5) * cos(p.z * .37 - t * .41) + .06 * radius;
                float off = (p.y - swell) / .34;
                float sheet = exp(-off * off) * (.82 + 1.75 * body + 1.35 * kick);
                float above = (p.y - swell - 4.4) / .28;
                sheet += exp(-above * above) * (.38 * body + .42 * MW_SNARE);

                // Full-room forest wakes smoothly as spectral loudness & fluctuation surge.
                // `climax` stays at zero through ordinary loudness, so the room has somewhere to go.
                float climax = smoothstep(.3, .9, MW_CHORUS);
                float front = MW_DROP * 13;
                float woken = climax * smoothstep(front, front - 2.5, reach);
                float slab = sin(dot(p, float3(.36, .5, .42)) - t * 2.1);
                slab = smoothstep(.35, 1, slab);
                float shimmer = sin(dot(p, float3(-.61, .24, .33)) + t * 1.5);
                shimmer = smoothstep(.55, 1, shimmer);
                float volume = heard * heard * 1.40 + (slab * 1.20 + shimmer * .62) * (.26 + kick) + .05;

                // Soft travelling beat rings; no harsh full-screen jitter.
                float ring = 0;
                float4 distances = _MW_ShellAge * 9.5;
                float4 miss = (reach - distances) / (.42 + .04 * distances);
                float4 pulse = exp(-miss * miss) * _MW_ShellPower * exp(-_MW_ShellAge * 1.08);
                ring = dot(pulse, 1) * lerp(.65, 1.25, MW_CHORUS);
                float snareBand = exp(-pow((p.y - melodyY) / .95, 2)) * MW_SNARE * .45 * exp(-radius * .045);
                float chordWash = MW_CHORD_CHANGE * .24 * exp(-radius * .035);
                float landing = (reach - front) / 1.1;
                float flood = exp(-landing * landing) * exp(-MW_DROP * .5) * 1.35 * step(.02, climax);

                // The resting state is one spectrum light array in front: each hanging string is a bar,
                // bass at the centre, treble out to both sides, lit from the floor up to its level. Rows further
                // back show what played a moment earlier, so the shape rolls away from the listener.
                float side = atan2(p.x, p.z);
                float arcSide = abs(side) / 1.15;
                float arrayMask = smoothstep(1, .85, arcSide) * smoothstep(2, 2.6, radius) * smoothstep(6.4, 5.4, radius);
                float freq = lerp(.02, .9, pow(saturate(arcSide), .85));
                float ago = (radius - 2) / 8;
                float lvl = mwSpectrum(freq, ago);
                float pk = max(lvl, mwSpectrumPeak(freq, ago, .7));
                const float floorY = -1.25, tallest = 2.1;
                float barTop = floorY + tallest * lvl, capY = floorY + tallest * pk + .14;
                float inBar = smoothstep(floorY - .12, floorY + .04, p.y) * smoothstep(barTop + .1, barTop - .1, p.y);
                float along = saturate((p.y - floorY) / max(.2, barTop - floorY));
                float topLamp = exp(-pow((p.y - barTop) / .13, 2)) * step(.03, lvl);
                float cap = exp(-pow((p.y - capY) / .1, 2)) * saturate((pk - lvl) * 12 + .3) * step(.03, pk);
                // Dark at the floor, brightening towards the top, so the tops trace one clear skyline.
                float spectrumArray = arrayMask * (inBar * (.06 + .55 * along * along) * (.6 + .6 * lvl) + topLamp * (.7 + 1.1 * lvl) + cap * 1.1);

                float power = spectrumArray + (sheet * .75 + volume) * woken + ring * (.55 * arrayMask + woken)
                    + (snareBand + chordWash) * woken + flood;
                float spark = v.data.x > .98 ? pow(.5 + .5 * sin(t * (1 + v.data.y * 2) + v.data.z * 60), 10) : 0;
                power += spark * (.28 + MW_HIGH + .55 * MW_HIHAT) * (.12 + .88 * climax);

                // The room holds its breath: light drains from the far lamps towards the listener.
                float remain = lerp(26, 2.4, sqrt(MW_BUILD));
                float gathered = exp(-pow((reach - remain) / .55, 2)) * MW_BUILD;
                power = power * smoothstep(remain + .6, remain - .6, reach) * (1 - .5 * MW_BUILD) + gathered * 1.4;

                // Lamps near the words step back so the words can be read.
                float2 box = float2(side / (.86 * _MW_Extent.x * 2 + .06), (p.y - .15) / (radius * .26));
                float aside = smoothstep(1.25, .75, max(abs(box.x), abs(box.y))) * _MW_Extent.z * step(0, p.z);
                power *= 1 - .8 * aside;

                float hue = band * .65 + .18 * sin(radius * .3 - t * .45) + MW_CHORD_HUE * .42;
                hue = lerp(hue, .5 + .5 * sin(dot(p, float3(.16, .21, -.19)) - t * .7) + MW_CHORD_HUE * .25, MW_CHORUS * .75);
                hue = lerp(hue, freq * .7 + .15 + MW_CHORD_HUE * .3, arrayMask * (1 - woken));
                half3 tint = mwPalette(hue);
                tint = lerp(tint, dot(tint, .33) + .24, saturate(ring * .35 + snareBand * .45 + gathered * .55 + flood * .22));

                for (int k = 0; k < 2; k++)
                {
                    float4 hand = k ? _MW_HandR : _MW_HandL;
                    float d = distance(p, hand.xyz);
                    float close = exp(-d * d * 3.2) * hand.w;
                    power += close * 1.4;
                    tint = lerp(tint, half3(1, .9, .75), close * .65);
                }
                tint *= power * 1.85 * MW_FADE * exp(-radius * .02) * ((_MW_Line.w > .5 && _ABP_StraightAlpha > .5) ? 1.35 : 1.0);
                float size = .048 * (1 + .58 * saturate(power * .42 + ring * .35));
                o.pos = UnityObjectToClipPos(float4(mwSprite(p, v.corner, size, tint), 1));
                // Dark lamps cost nothing once their quad has no area.
                if (max(tint.r, max(tint.g, tint.b)) < .003) o.pos = float4(0, 0, 0, 1);
                o.corner = v.corner;
                o.tint = tint;
                return o;
            }
            half4 frag(Output i) : SV_Target
            {
                float d = dot(i.corner, i.corner), fall = saturate(1 - d);
                float core = smoothstep(.06, .02, d);
                return mwAdditive(mwTone(i.tint * (core * .95 + pow(fall, 5) * .16)));
            }
            ENDCG
        }
    }
}