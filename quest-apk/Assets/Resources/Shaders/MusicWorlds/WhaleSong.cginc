#ifndef WHALE_SONG_INCLUDED
#define WHALE_SONG_INCLUDED
#include "MusicWorld.cginc"
#define SURFACE 15.0
#define SPINE 12

float4 _Spine[SPINE];       // stage space, head first
float4 _Wake[16];           // where the hands have just been, w = strength
half3 _Deep, _Moon, _Glow;

// Folded sine turbulence. Bright filaments where the folds meet, as light does through waves.
float seaRipple(float2 p, float t)
{
    p = fmod(p + 628.3, 6.2832) - 250;
    float2 q = p;
    float sum = 1;
    for (int n = 0; n < 4; n++)
    {
        float k = t * (1 - 3.5 / (n + 1));
        q = p + float2(cos(k - q.x) + sin(k + q.y), sin(k - q.y) + cos(k + q.x));
        sum += 1 / length(float2(p.x / (sin(q.x + k) / .005), p.y / (cos(q.y + k) / .005)));
    }
    sum = 1.17 - pow(sum / 4, 1.4);
    return saturate(pow(abs(sum), 8));
}

// Water in every direction. Everything far away dissolves into this.
half3 seaColour(float3 d)
{
    float up = d.y * .5 + .5;
    half3 c = lerp(_Deep * .1, _Deep, smoothstep(0, .62, up));
    c += _Moon * pow(saturate(dot(d, normalize(float3(.1, 1, .5)))), 3) * (.12 + .06 * MW_CHORUS);
    return c * .62 * (1 + .25 * MW_BASS + .32 * MW_CHORUS + .10 * MW_CHORD_CHANGE) * (1 - .4 * MW_BUILD);
}
float seaClear(float range) { return exp(-range * .042); }
#endif
