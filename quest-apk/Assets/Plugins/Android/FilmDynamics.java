package com.abplayer.xr;

import java.nio.ByteBuffer;

/** One meter per Media3 slot. The audio thread owns the filter and envelope.
 *  Unity renews the subscription only on the visible, playing slot. */
final class FilmDynamics {
    static final int IMPACT = 1, TENSION = 2;
    static final int FLAGS_MASK = IMPACT | TENSION;
    // Bits 2..7 carry fast kick accents independently of the long impact cooldown.
    static final int KICK_SHIFT = 2;
    static final int IMPACT_SHIFT = 8, TENSION_SHIFT = 16, BASS_BUILDUP_SHIFT = 24;
    private volatile long kickUntil;
    private volatile int kick;
    private int kickHold;
    private volatile long requestedUntil, impactUntil, tensionUntil;
    private volatile int impactStrength, tensionStrength, bassBuildup;
    private volatile long lastBlock;
    private volatile int level;
    private int samples, windows, held, refractory;
    private float power, bassPower, average, bassAverage, prevMean, prevBass;
    private final float[] low = new float[8];

    int poll(long now) {
        boolean fresh = now < requestedUntil;
        requestedUntil = now + 350_000_000L;
        if (!fresh) return 0;
        int out = 0;
        if (now < kickUntil) out |= kick << KICK_SHIFT;
        if (now < impactUntil) {
            out |= IMPACT | ((impactStrength & 0xFF) << IMPACT_SHIFT);
        }
        if (now < tensionUntil) {
            out |= TENSION | ((tensionStrength & 0xFF) << TENSION_SHIFT);
        }
        int buildup = bassBuildup;
        if (buildup > 0) {
            out |= (buildup & 0x7F) << BASS_BUILDUP_SHIFT;
        }
        return out;
    }

    // The low word stays compatible with InkFrame. Measure the source before the user's volume control.
    long pollScene(long now) {
        int events = poll(now);
        long stamp = lastBlock;
        if (stamp == 0 || now - stamp > 350_000_000L) return 0;
        return ((long)level << 32) | (events & 0xffffffffL);
    }

    void flush() {
        samples = windows = held = refractory = 0;
        kickUntil = kick = kickHold = 0;
        lastBlock = impactUntil = tensionUntil = 0;
        impactStrength = tensionStrength = bassBuildup = level = 0;
        power = bassPower = average = bassAverage = prevMean = prevBass = 0;
        java.util.Arrays.fill(low, 0);
    }

    void observe(ByteBuffer pcm, int channels, int rate, boolean floats) {
        if (requestedUntil != 0) observe(pcm, channels, rate, floats, System.nanoTime());
    }

    void observe(ByteBuffer pcm, int channels, int rate, boolean floats, long now) {
        if (now >= requestedUntil || channels < 1 || channels > low.length || rate < 8000) return;
        if (now - lastBlock > 350_000_000L) flush();
        lastBlock = now;
        int stride = floats ? 4 : 2;
        int end = pcm.limit() - stride * channels;
        int window = rate / 50;
        // 150 Hz single pole. Measure channel energies independently so that
        // phase-inverted channels cannot cancel. Never move the sink's cursor.
        float k = 942.48f / (rate + 942.48f);
        for (int p = pcm.position(); p <= end;) {
            for (int c = 0; c < channels; c++, p += stride) {
                float x = floats ? pcm.getFloat(p) : pcm.getShort(p) * (1f / 32768f);
                if (floats && !Float.isFinite(x)) x = 0;
                low[c] += k * (x - low[c]);
                power += x*x;
                bassPower += low[c]*low[c];
            }
            if (++samples == window) {
                float inv = 1f / (window * channels);
                float mean = power * inv;
                level = Math.max(0, Math.min(255, Math.round(((float)Math.sqrt(mean) - .008f) * 1200f)));
                float bassMean = bassPower * inv;
                if (refractory > 0) refractory--;
                if (kickHold > 0) kickHold--;
                if (windows >= 18 && kickHold == 0 && bassMean > .0015f && bassMean > .24f * mean &&
                        bassMean > 1.75f * bassAverage && bassMean > 1.40f * prevBass) {
                    kick = Math.min(63, Math.round(19f + 44f * (bassMean - bassAverage) / .026f));
                    kickUntil = now + 105_000_000L;
                    kickHold = 10;
                }
                // Catch both full-band transients (+6.5 dB over mix) and sub-150 Hz
                // punch/explosions riding on top of loud compressed anime BGM.
                if (windows >= 18 && refractory == 0) {
                    float fullRatio = average > 1e-6f ? mean / average : 0f;
                    float bassRatio = bassAverage > 1e-6f ? bassMean / bassAverage : 0f;
                    boolean fullHit = mean > .015f && fullRatio > 4.5f && mean > prevMean * 1.45f;
                    boolean bassHit = bassMean > .008f && bassRatio > 4.2f &&
                        bassMean > prevBass * 1.55f && bassMean > .24f * mean;
                    if (fullHit || bassHit) {
                        float peakRatio = Math.max(fullHit ? fullRatio : 0f, bassHit ? bassRatio : 0f);
                        float normRatio = Math.max(0f, Math.min(1f, (float)(Math.log(Math.max(1.0, peakRatio / 4.2)) / Math.log(5.0))));
                        float normLoud = Math.max(0f, Math.min(1f, (mean - .012f) / .18f));
                        float level = .42f + .58f * (.55f * normRatio + .45f * normLoud);
                        impactStrength = Math.max(1, Math.min(255, Math.round(level * 255f)));
                        impactUntil = now + 150_000_000L;
                        refractory = 55;
                    }
                }
                float alpha = windows < 18 ? 1f / (windows + 1) : .04f;
                average += (mean - average) * alpha;
                bassAverage += (bassMean - bassAverage) * alpha;
                prevMean = mean;
                prevBass = bassMean;
                windows++;
                // Two seconds of continuous bass-rich scoring for standalone TENSION.
                // Brief spoken dialogue over steady bass decays gently (-1) instead of wiping out.
                if (mean > .0036f && bassMean > .30f * mean) {
                    held = Math.min(115, held + 1);
                } else if (bassMean > .0016f) {
                    held = Math.max(0, held - 1);
                } else {
                    held = Math.max(0, held - 3);
                }
                bassBuildup = (windows >= 18 && held >= 45)
                    ? Math.min(127, Math.round(((held - 45) / 60f) * 127f))
                    : 0;
                if (held >= 100) {
                    float sustain = Math.min(1f, (held - 95) / 20f);
                    float bassLoud = Math.max(.45f, Math.min(1f, (float)Math.sqrt(bassMean / .030f)));
                    float level = .50f + .50f * sustain * bassLoud;
                    tensionStrength = Math.max(1, Math.min(255, Math.round(level * 255f)));
                    tensionUntil = now + 280_000_000L;
                }
                power = bassPower = 0;
                samples = 0;
            }
        }
    }
}
