Shader "Hidden/ABPlayer/MusicWorlds/CutLightMask"
{
    SubShader
    {
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 3.5
            #include "MusicWorld.cginc"

            half4 frag(v2f_img i) : SV_Target
            {
                float2 uv = i.uv;
                // Shutters open from the baseline outwards and close towards the middle.
                float2 c = (uv - .5) / max(.01, _MW_Extent.xy);
                float open = mwLineIn(.7), shut = mwLineOut(.55);
                float shutter = smoothstep(0, .06, open * 1.1 - abs(c.y)) * smoothstep(0, .05, shut * 1.06 - abs(c.y));
                float reveal = smoothstep(0, .3, _MW_Line.x * 2.2 - (c.x * .5 + .5) * .9);
                float text = tex2Dlod(_MW_Plate, float4(uv, 0, 0)).r * shutter * reveal * _MW_Extent.z;

                // A row of slits below the words. Each one opens as far as its band is loud.
                float column = uv.x * 64;
                float id = floor(column);
                float band = abs(id - 31.5) / 32;
                float loud = mwHeard(band * .92, 0);
                float vacant = _MW_Extent.z > .5 ? 1 - shut * open : 1;
                float slim = lerp(lerp(.13, .2, MW_CHORUS), .27, vacant);
                float bar = smoothstep(slim, slim - .06, abs(frac(column) - .5));
                float centre = lerp(.045, .5, smoothstep(0, 1, vacant) * (1 - MW_BUILD));
                // Without words every other slit grows into the lancet window of a nave, tallest in the
                // middle. Any denser and the separate blades of light merge into fog.
                bar *= fmod(floor(abs(id - 31.5)), 2) < .5 ? 1 : 1 - vacant;
                float sung = (loud + mwHeard(band * .92, .05) + mwHeard(band * .92, .1)) / 3;
                float nave = .48 * (1 - .5 * band * band) * saturate(.3 + .2 * MW_CHORUS + 1.3 * sung);
                float tall = lerp(.045 * (.06 + 1.1 * loud * loud), nave, vacant) * (1 - .8 * MW_BUILD);
                float slits = bar * smoothstep(tall + .008, tall, abs(uv.y - centre)) * (.55 + .45 * loud);

                // While the chorus gathers, the room holds its breath behind a single vertical line.
                float hold = MW_BUILD * MW_BUILD;
                float needle = smoothstep(.0035, .001, abs(uv.x - .5)) * smoothstep(.5, .42, abs(uv.y - .5)) * hold;
                return max(text * (1 - .35 * hold), max(slits, needle));
            }
            ENDCG
        }
    }
}
