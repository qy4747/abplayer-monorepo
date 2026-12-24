#ifndef CUT_LIGHT_INCLUDED
#define CUT_LIGHT_INCLUDED
#include "MusicWorld.cginc"

float4 _LampA, _LampB;      // w: how far the chorus has pushed them, passthrough
float4 _Plane;              // wall z, plate centre y, plate half width, plate half height
sampler2D _Mask, _ShaftsL, _ShaftsR;

// Where the straight line from a lamp through a point crosses the wall, in plate units of -1..1.
float2 cutThrough(float3 lamp, float3 p)
{
    float k = (lamp.z - _Plane.x) / max(.05, lamp.z - p.z);
    float2 q = lamp.xy + (p.xy - lamp.xy) * k;
    return (q - float2(0, _Plane.y)) / _Plane.zw;
}

float cutMask(float2 q, float lod)
{
    float2 edge = smoothstep(1.02, .97, abs(q));
    return tex2Dlod(_Mask, float4(q * .5 + .5, 0, lod)).r * edge.x * edge.y;
}

// Penumbra grows with distance travelled past the wall. The lamps have a physical size.
float cutBlur(float3 lamp, float3 p)
{
    float past = max(0, _Plane.x - p.z), before = lamp.z - _Plane.x;
    return log2(1 + past / before * .16 * 1024 / (2 * _Plane.z) * before / (before + past) + past * .05);
}

// Warm lamp A reacts to chord temperature; cool lamp B snaps sharply on snare/clap and opens in chorus.
half3 lampColourA() { return lerp(_MW_ColorA.rgb, lerp(half3(1, .80, .52), _MW_ColorB.rgb, .32 * MW_CHORD_CHANGE), .52) * .84; }
half3 lampColourB() { return lerp(_MW_ColorC.rgb, half3(.55, .78, 1), .45) * saturate(lerp(.15, .70, MW_CHORUS) + .46 * MW_SNARE + .26 * MW_CHORD_CHANGE); }
#endif
