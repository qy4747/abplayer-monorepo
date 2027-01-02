#ifndef STARSEA_MOTION_INCLUDED
#define STARSEA_MOTION_INCLUDED

// Standalone vertex helper for the Starsea GLB. Supply local positions and
// amplitudes in the same axes. uvTopDown is the original glTF TEXCOORD_0.
// style: set=0, people=1, lights=2, wave=3, beam=4, stage=5, video=6.
// The caller supplies a smooth beat envelope in [0,1]. The motion stays
// continuous through pauses in the musical pulse. No per-fan objects.
float StarseaMotion(inout float3 local, float2 uvTopDown, float4 cue,
                    float seconds, float beat, int style, float cheer)
{
    float phase = cue.z;
    float song = seconds * 2.56;
    beat = saturate(beat);
    if (style == 1 || style == 2)
    {
        float sway = 0.64 * sin(song + 0.71 * phase + 0.095 * local.x)
                   + 0.26 * sin(1.71 * seconds + phase * 2.0);
        float wave = sin(song + local.x*.31 + local.z*.17);
        local.xz += cue.xy * lerp(sway,1.2*wave,cheer*.82);
        if (style == 1)
            return 1.0 + 0.09 * cue.w * sin(phase + song * 0.71);
        return 1.0 + cue.w * (0.13 * sin(phase + song) + 0.37 * beat + cheer*.19*wave - 0.06);
    }
    if (style == 3)
        return 0.93 + 0.21 * sin(phase - song * 0.65) + 0.23 * beat;
    if (style == 4)
    {
        local.y += uvTopDown.y * 2.4 * sin(seconds * 0.59 + phase);
        return 0.69 + 0.22 * cos(phase + seconds * 0.74) + beat * 0.28;
    }
    if (style == 5)
        return 0.97 + 0.065 * beat;
    return 1.0;
}
#endif
