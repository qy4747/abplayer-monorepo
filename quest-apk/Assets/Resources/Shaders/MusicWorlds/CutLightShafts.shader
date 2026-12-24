Shader "Hidden/ABPlayer/MusicWorlds/CutLightShafts"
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
            #include "CutLight.cginc"
            float4 _Eye;

            // Seen from one eye, every sight line projects through a lamp onto a straight line across the
            // wall that starts at the same point. The light gathered along it is therefore a radial
            // average of the cut-out, which can be computed once per eye instead of per screen pixel.
            float gather(float3 lamp, float2 q)
            {
                float2 from = cutThrough(lamp, _Eye.xyz);
                float2 texels = (q - from) * float2(512, 128);
                float lod = max(0, log2(length(texels) / 56) + .4);
                float sum = 0;
                for (int i = 0; i < 56; i++)
                {
                    float s = (i + .5) / 56;
                    sum += cutMask(lerp(from, q, s), lod * .8) * (.45 + 1.1 * s);
                }
                return sum / 56;
            }
            half4 frag(v2f_img i) : SV_Target
            {
                float2 q = i.uv * 2 - 1;
                return half4(gather(_LampA.xyz, q), gather(_LampB.xyz, q), 0, 1);
            }
            ENDCG
        }
    }
}
