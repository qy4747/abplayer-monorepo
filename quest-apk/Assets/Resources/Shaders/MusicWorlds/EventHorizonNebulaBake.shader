Shader "Hidden/ABPlayer/MusicWorlds/EventHorizonNebulaBake"
{
    SubShader
    {
        Cull Off ZWrite Off ZTest Always Blend One Zero
        CGINCLUDE
        #include "MusicWorld.cginc"

        float noise3(float3 p)
        {
            float3 i = floor(p), f = frac(p);
            f = f * f * (3 - 2 * f);
            float2 a = i.xy + i.z * float2(37, 17), b = a + float2(37, 17);
            float low = lerp(lerp(mwHash(a), mwHash(a + float2(1, 0)), f.x), lerp(mwHash(a + float2(0, 1)), mwHash(a + 1), f.x), f.y);
            float top = lerp(lerp(mwHash(b), mwHash(b + float2(1, 0)), f.x), lerp(mwHash(b + float2(0, 1)), mwHash(b + 1), f.x), f.y);
            return lerp(low, top, f.z);
        }

        float fbm(float3 p)
        {
            float sum = 0, gain = .5;
            for (int k = 0; k < 5; k++)
            {
                sum += gain * noise3(p);
                p = float3(p.y * 1.7 - p.z * 1.2, p.z * 1.6 + p.x * 1.3, p.x * 1.5 - p.y * 1.4) + 11.3;
                gain *= .52;
            }
            return sum;
        }

        float pnoise(float2 p, float2 period)
        {
            float2 i = floor(p), f = frac(p);
            f = f * f * f * (f * (f * 6 - 15) + 10);
            float2 i0 = fmod(i + period * 8, period);
            float2 i1 = fmod(i + 1 + period * 8, period);
            return lerp(
                lerp(mwHash(float2(i0.x, i0.y)), mwHash(float2(i1.x, i0.y)), f.x),
                lerp(mwHash(float2(i0.x, i1.y)), mwHash(float2(i1.x, i1.y)), f.x),
                f.y);
        }
        ENDCG

        // Pass 0: Pre-bake the static 15-octave 3D FBM galactic nebula once into an equirectangular map.
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragNebula
            #pragma target 3.5

            half4 fragNebula(v2f_img i) : SV_Target
            {
                float az = (i.uv.x - .5) * 6.2831853;
                float el = i.uv.y * 3.14159265;
                float se = sin(el);
                float3 d = float3(se * sin(az), cos(el), se * cos(az));
                float3 q = d * 2.6 + float3(3.1, 7.7, 1.3);
                float warp = fbm(q);
                float body = fbm(q * 1.7 + warp * 2.2);
                float lanes = fbm(q * 3.1 - warp * 1.7 + 21);
                float river = exp(-pow(dot(d, normalize(float3(.42, .78, -.46))) * 2.5 + (warp - .5) * 1.3, 2));
                float gas = pow(saturate(body * 1.7 - .38), 2.4) * river * smoothstep(.68, .4, lanes);
                return half4(saturate(gas), smoothstep(.36, .7, warp), saturate(river), smoothstep(.45, .8, body));
            }
            ENDCG
        }

        // Pass 1: Pre-bake seamless periodic 3-octave disk streak noise.
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragDiskNoise
            #pragma target 3.5

            half4 fragDiskNoise(v2f_img i) : SV_Target
            {
                float r = pnoise(i.uv * float2(9, 9), float2(9, 9));
                float g = pnoise(i.uv * float2(24, 27), float2(24, 27));
                float b = pnoise(i.uv * float2(60, 64), float2(60, 64));
                return half4(r, g, b, 1);
            }
            ENDCG
        }
    }
}
