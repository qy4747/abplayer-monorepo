#ifndef MUSIC_WORLD_INCLUDED
#define MUSIC_WORLD_INCLUDED
#include "UnityCG.cginc"

float4 _MW_Audio;                       // bass, mid, high, beat
float4 _MW_Story;                       // chorus, build, seconds since the drop, fade
float4 _MW_Clock;                       // time, newest history row, rows per second, 1 / rows
float4 _MW_Line;                        // age, progress, seconds left, passthrough
float4 _MW_ShellAge, _MW_ShellPower;    // the last four beats still travelling
float4 _MW_Extent, _MW_ExtentOld;       // inked half size in UV, present, glyph count
float4 _MW_HandL, _MW_HandR;            // stage space, w = tracked
float4 _MW_Score;                       // beat phase, bar phase, global score energy, drop-soon ramp
float4 _MW_ScoreBands;                  // globally normalized bass, mid, high, tonal melody height
float4 _MW_Drums;                       // separated drums: kick, snare/clap, hi-hat, downbeat pulse
float4 _MW_Harmony;                     // harmonic flow: chord change impulse, chord hue (circle of fifths), melody, beat pulse
float _ABP_StraightAlpha;               // 1 on PICO straight-alpha eye compositor, 0 on premultiplied runtimes
half4 _MW_ColorA, _MW_ColorB, _MW_ColorC;
sampler2D _MW_Hist;
sampler2D _MW_Level;
sampler2D _MW_Plate, _MW_PlateOld;

#define MW_TIME _MW_Clock.x
#define MW_CHORUS _MW_Story.x
#define MW_BUILD _MW_Story.y
#define MW_DROP _MW_Story.z
#define MW_FADE _MW_Story.w
#define MW_BASS _MW_Audio.x
#define MW_MID _MW_Audio.y
#define MW_HIGH _MW_Audio.z
#define MW_BEAT _MW_Audio.w
#define MW_BEAT_PHASE _MW_Score.x
#define MW_BAR_PHASE _MW_Score.y
#define MW_SCORE_ENERGY _MW_Score.z
#define MW_DROP_SOON _MW_Score.w
#define MW_KICK _MW_Drums.x
#define MW_SNARE _MW_Drums.y
#define MW_HIHAT _MW_Drums.z
#define MW_DOWNBEAT _MW_Drums.w
#define MW_CHORD_CHANGE _MW_Harmony.x
#define MW_CHORD_HUE _MW_Harmony.y
#define MW_MELODY _MW_Harmony.z
#define MW_SCORE_BEAT _MW_Harmony.w

// What a band sounded like a moment ago. Distance divided by a speed gives sound you can watch travel.
float mwHeard(float band, float secondsAgo)
{
    float ago = min(secondsAgo * _MW_Clock.z, 124);
    return tex2Dlod(_MW_Hist, float4(band, (_MW_Clock.y - ago + .5) * _MW_Clock.w, 0, 0)).r;
}

// Analyser-style peak marker: the highest level heard recently, falling at `fall` per second since.
float mwPeak(float band, float secondsAgo, float fall)
{
    float p = mwHeard(band, secondsAgo);
    [unroll] for (int k = 1; k <= 6; k++)
        p = max(p, mwHeard(band, secondsAgo + k * .09) - k * .09 * fall);
    return p;
}

// Absolute band level a moment ago (silence is zero, a steady verse stays visible).
float mwLevel(float band, float secondsAgo)
{
    float ago = min(secondsAgo * _MW_Clock.z, 124);
    return tex2Dlod(_MW_Level, float4(band, (_MW_Clock.y - ago + .5) * _MW_Clock.w, 0, 0)).r;
}

// What a drawn spectrum should show: the steady level, with contrast accents riding on top.
float mwSpectrum(float band, float secondsAgo)
{
    return saturate(.78 * mwLevel(band, secondsAgo) + .5 * mwHeard(band, secondsAgo));
}

// Peak marker for mwSpectrum.
float mwSpectrumPeak(float band, float secondsAgo, float fall)
{
    float p = mwSpectrum(band, secondsAgo);
    [unroll] for (int k = 1; k <= 6; k++)
        p = max(p, mwSpectrum(band, secondsAgo + k * .09) - k * .09 * fall);
    return p;
}

float mwHash(float2 p)
{
    float3 q = frac(p.xyx * float3(.1031, .1030, .0973));
    q += dot(q, q.yzx + 33.33);
    return frac((q.x + q.y) * q.z);
}
float3 mwHash3(float2 p)
{
    float3 q = frac(p.xyx * float3(.1031, .1030, .0973));
    q += dot(q, q.yxz + 33.33);
    return frac((q.xxy + q.yzz) * q.zyx);
}

// Rolls bright light towards white instead of clipping one channel at a time.
half3 mwTone(half3 c)
{
    return 1 - exp(-c);
}

// Dark gradients band visibly on an 8-bit headset panel.
half3 mwDither(half3 c, float2 pixel)
{
    float n = frac(52.9829189 * frac(dot(pixel, float2(.06711056, .00583715)))) - .5;
    return max(0, c + n * (.0011 + .011 * c));
}

// A camera-facing quad that never shrinks below about a pixel, dimming instead so distant points do not crawl.
float3 mwSprite(float3 p, float2 corner, float size, inout half3 tint)
{
    float3 eye = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz;
    float3 look = p - eye;
    float range = max(.01, length(look));
    look /= range;
    float3 right = normalize(cross(float3(0, 1, .0001), look)), up = cross(look, right);
    float drawn = max(size, range * .0021);
    tint *= size * size / (drawn * drawn) * smoothstep(.12, .5, range);
    return p + (right * corner.x + up * corner.y) * drawn;
}

half3 mwPalette(float x)
{
    x = saturate(x) * 2;
    return x < 1 ? lerp(_MW_ColorC.rgb, _MW_ColorB.rgb, x) : lerp(_MW_ColorB.rgb, _MW_ColorA.rgb, x - 1);
}

float mwLineIn(float seconds) { return smoothstep(0, seconds, _MW_Line.x); }
float mwLineOut(float seconds) { return smoothstep(0, seconds, _MW_Line.z); }

// PICO composites the eye projection layer over passthrough with straight alpha
// (EyeRGB * EyeA + Room * (1 - EyeA)). In MR on PICO, lift low/mid linear glow
// slightly and write peak coverage so Blend One One, One OneMinusSrcAlpha keeps
// additive light crisp over bright walls without blowing out dense particle overlap.
half4 mwAdditive(half3 c)
{
    c = max(0, c);
    if (_MW_Line.w < .5 || _ABP_StraightAlpha < .5) return half4(c, 0);
    half p = saturate(max(c.r, max(c.g, c.b)));
    return half4(c * lerp(1.8, 1.0, p), p);
}
#endif
