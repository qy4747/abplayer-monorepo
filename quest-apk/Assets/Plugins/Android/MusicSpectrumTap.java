package com.abplayer.xr;

import java.nio.ByteBuffer;
import java.util.Arrays;

/**
 * Demand-gated 512-point real FFT spectrum tap attached to Media3's audio processor chain.
 * Runs entirely on the audio thread with zero per-frame allocations when idle or active.
 * Output layout (36 floats):
 *   [0..31]  32 log-spaced perceptual spectrum bands (40 Hz .. 16 kHz), normalized 0..1
 *   [32]     bass energy (40..180 Hz), 0..1
 *   [33]     mid/vocal energy (250..2800 Hz), 0..1
 *   [34]     high/air energy (3200..16000 Hz), 0..1
 *   [35]     transient beat pulse envelope, 0..1
 */
final class MusicSpectrumTap {
    static final int BANDS = 32;
    static final int OUTPUT_LEN = 36;
    private static final int FFT_N = 512;
    private static final int HALF_N = FFT_N / 2;
    private static final int HOP = 256;
    private static final long ACTIVE_WINDOW_NS = 450_000_000L;

    private final float[] hann = new float[FFT_N];
    private final float[] cosTable = new float[HALF_N];
    private final float[] sinTable = new float[HALF_N];
    private final int[] bitRev = new int[FFT_N];

    private final float[] ring = new float[FFT_N];
    private final float[] re = new float[FFT_N];
    private final float[] im = new float[FFT_N];
    private final float[] mag = new float[HALF_N];
    private final float[] prevMag = new float[HALF_N];
    private final float[] smoothBands = new float[BANDS];
    private final int[] bandLo = new int[BANDS];
    private final int[] bandHi = new int[BANDS];

    private final float[][] publishBuf = new float[][] { new float[OUTPUT_LEN], new float[OUTPUT_LEN] };
    private final float[] zeroBuf = new float[OUTPUT_LEN];
    private volatile int activeSlot = 0;
    private volatile long requestedUntil = 0L;

    private int ringPos = 0;
    private int hopCount = 0;
    private int configuredRate = 0;
    private long lastBlockNs = 0L;
    private float bassAvg = 0.02f;
    private float fluxAvg = 0.02f;
    private float beatEnv = 0f;
    private int beatRefractory = 0;

    MusicSpectrumTap() {
        for (int i = 0; i < FFT_N; i++) {
            hann[i] = 0.5f * (1f - (float) Math.cos((2.0 * Math.PI * i) / (FFT_N - 1)));
            int rev = 0;
            int x = i;
            for (int b = 0; b < 9; b++) {
                rev = (rev << 1) | (x & 1);
                x >>>= 1;
            }
            bitRev[i] = rev;
        }
        for (int i = 0; i < HALF_N; i++) {
            double ang = -2.0 * Math.PI * i / FFT_N;
            cosTable[i] = (float) Math.cos(ang);
            sinTable[i] = (float) Math.sin(ang);
        }
        configureBands(48000);
    }

    private void configureBands(int sampleRate) {
        configuredRate = sampleRate;
        double minHz = 40.0;
        double maxHz = Math.min(16000.0, sampleRate * 0.45);
        if (maxHz <= minHz * 2.0) maxHz = Math.max(minHz * 2.0, sampleRate * 0.45);
        double binHz = (double) sampleRate / FFT_N;
        double ratio = Math.pow(maxHz / minHz, 1.0 / BANDS);
        for (int b = 0; b < BANDS; b++) {
            double f0 = minHz * Math.pow(ratio, b);
            double f1 = minHz * Math.pow(ratio, b + 1);
            int lo = Math.max(1, (int) Math.floor(f0 / binHz));
            int hi = Math.max(lo, Math.min(HALF_N - 1, (int) Math.ceil(f1 / binHz)));
            bandLo[b] = lo;
            bandHi[b] = hi;
        }
    }

    float[] poll(long nowNs) {
        boolean fresh = nowNs < requestedUntil;
        requestedUntil = nowNs + ACTIVE_WINDOW_NS;
        if (!fresh || (nowNs - lastBlockNs) > ACTIVE_WINDOW_NS) {
            return zeroBuf;
        }
        float[] src = publishBuf[activeSlot];
        float[] copy = new float[OUTPUT_LEN];
        System.arraycopy(src, 0, copy, 0, OUTPUT_LEN);
        return copy;
    }

    void flush() {
        ringPos = 0;
        hopCount = 0;
        lastBlockNs = 0L;
        bassAvg = 0.02f;
        fluxAvg = 0.02f;
        beatEnv = 0f;
        beatRefractory = 0;
        Arrays.fill(ring, 0f);
        Arrays.fill(prevMag, 0f);
        Arrays.fill(smoothBands, 0f);
        Arrays.fill(publishBuf[0], 0f);
        Arrays.fill(publishBuf[1], 0f);
    }

    void observe(ByteBuffer pcm, int channels, int rate, boolean floats) {
        if (requestedUntil != 0L) observe(pcm, channels, rate, floats, System.nanoTime());
    }

    void observe(ByteBuffer pcm, int channels, int rate, boolean floats, long now) {
        if (now >= requestedUntil || channels < 1 || rate < 8000) return;
        if (lastBlockNs != 0L && (now - lastBlockNs) > ACTIVE_WINDOW_NS) {
            flush();
        }
        lastBlockNs = now;
        if (rate != configuredRate) {
            configureBands(rate);
        }

        int stride = floats ? 4 : 2;
        int end = pcm.limit() - stride * channels;
        float invCh = 1f / channels;
        for (int p = pcm.position(); p <= end; ) {
            float mono = 0f;
            for (int c = 0; c < channels; c++, p += stride) {
                float s = floats ? pcm.getFloat(p) : pcm.getShort(p) * (1f / 32768f);
                if (floats && !Float.isFinite(s)) s = 0f;
                mono += s;
            }
            ring[ringPos] = mono * invCh;
            ringPos = (ringPos + 1) & (FFT_N - 1);
            if (++hopCount >= HOP) {
                hopCount = 0;
                analyzeAndPublish();
            }
        }
    }

    private void analyzeAndPublish() {
        int pos = ringPos;
        for (int i = 0; i < FFT_N; i++) {
            float sample = ring[(pos + i) & (FFT_N - 1)] * hann[i];
            int j = bitRev[i];
            re[j] = sample;
            im[j] = 0f;
        }

        for (int size = 2; size <= FFT_N; size <<= 1) {
            int half = size >>> 1;
            int step = FFT_N / size;
            for (int start = 0; start < FFT_N; start += size) {
                int tw = 0;
                for (int k = 0; k < half; k++, tw += step) {
                    float wr = cosTable[tw];
                    float wi = sinTable[tw];
                    int i0 = start + k;
                    int i1 = i0 + half;
                    float tr = wr * re[i1] - wi * im[i1];
                    float ti = wr * im[i1] + wi * re[i1];
                    re[i1] = re[i0] - tr;
                    im[i1] = im[i0] - ti;
                    re[i0] += tr;
                    im[i0] += ti;
                }
            }
        }

        float scale = 2.0f / FFT_N;
        float flux = 0f;
        for (int i = 1; i < HALF_N; i++) {
            float m = (float) Math.hypot(re[i], im[i]) * scale;
            mag[i] = m;
            float diff = m - prevMag[i];
            if (diff > 0f && i < 48) {
                flux += diff;
            }
            prevMag[i] = m;
        }

        int nextSlot = activeSlot ^ 1;
        float[] dst = publishBuf[nextSlot];
        float bassSum = 0f, midSum = 0f, highSum = 0f;
        float bassPeak = 0f, midPeak = 0f, highPeak = 0f;
        for (int b = 0; b < BANDS; b++) {
            int lo = bandLo[b];
            int hi = bandHi[b];
            float peak = 0f;
            float avg = 0f;
            int cnt = hi - lo + 1;
            for (int k = lo; k <= hi; k++) {
                float v = mag[k];
                avg += v;
                if (v > peak) peak = v;
            }
            avg /= Math.max(1, cnt);
            float combined = avg * 0.55f + peak * 0.45f;
            // Perceptual loudness tilt: subtle high-frequency lift + log compression.
            float tilt = 1.0f + (b / (float) BANDS) * 1.45f;
            float db = (float) (20.0 * Math.log10(Math.max(1e-5, combined * tilt)));
            float norm = (db + 54f) / 48f;
            if (norm < 0f) norm = 0f;
            else if (norm > 1f) norm = 1f;

            float prev = smoothBands[b];
            float alpha = norm > prev ? 0.58f : 0.24f;
            float val = prev + (norm - prev) * alpha;
            smoothBands[b] = val;
            dst[b] = val;

            if (b < 6) { bassSum += val; if (val > bassPeak) bassPeak = val; }
            else if (b < 20) { midSum += val; if (val > midPeak) midPeak = val; }
            else { highSum += val; if (val > highPeak) highPeak = val; }
        }

        float bass = (bassSum / 6f) * 0.55f + bassPeak * 0.45f;
        float mid = (midSum / 14f) * 0.55f + midPeak * 0.45f;
        float high = (highSum / 12f) * 0.55f + highPeak * 0.45f;

        if (beatRefractory > 0) beatRefractory--;
        float bassRise = bass - bassAvg;
        boolean kick = beatRefractory == 0 && ((bass > 0.24f && bassRise > 0.085f) || (flux > fluxAvg * 2.1f && bass > 0.20f));
        if (kick) {
            float strength = Math.min(1f, 0.55f + bassRise * 2.4f + bass * 0.35f);
            if (strength > beatEnv) beatEnv = strength;
            beatRefractory = 14; // ~75ms refractory at 48kHz/256 hop
        } else {
            beatEnv *= 0.935f;
            if (beatEnv < 0.002f) beatEnv = 0f;
        }
        bassAvg += (bass - bassAvg) * 0.045f;
        fluxAvg += (flux - fluxAvg) * 0.06f;

        dst[32] = bass;
        dst[33] = mid;
        dst[34] = high;
        dst[35] = beatEnv;
        activeSlot = nextSlot;
    }
}
