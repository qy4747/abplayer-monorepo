package com.abplayer.xr;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.Arrays;

/**
 * Pure-Java (no android.* imports) whole-song audio score analyzer.
 * Consumes decoded PCM blocks stamped with MediaCodec presentationTimeUs, accumulates a 50 Hz
 * (20 ms hop) perceptual timeline, and on {@link #finish()} computes globally normalized dynamics,
 * tempo/beat/bar grids, macro sections (intro/verse/build/chorus/break/bridge/outro), and major
 * drop/climax/breakdown cues serialized into the compact little-endian ABMS v1 binary format.
 */
final class MusicScoreAnalyzer {
    static final int MAGIC = 0x534D4241; // "ABMS" little-endian
    static final int VERSION = 2;
    static final int HEADER_BYTES = 40;
    static final int FRAME_STRIDE = 16;
    static final int HOP_MS = 20;
    static final int MAX_FRAMES = 45_000; // 15 minutes cap (~720 KB payload)

    static final int FLAG_BEAT = 1;
    static final int FLAG_DOWNBEAT = 2;
    static final int FLAG_ACCENT = 4;
    static final int FLAG_SILENCE = 8;
    static final int FLAG_CHORD_CHANGE = 16;
    static final int FLAG_SNARE = 32;

    static final int SECTION_INTRO = 0;
    static final int SECTION_VERSE = 1;
    static final int SECTION_BUILD = 2;
    static final int SECTION_CHORUS = 3;
    static final int SECTION_BREAK = 4;
    static final int SECTION_BRIDGE = 5;
    static final int SECTION_OUTRO = 6;

    static final int CUE_DROP = 0;
    static final int CUE_CLIMAX = 1;
    static final int CUE_BREAKDOWN = 2;

    static final int BEAT_NORMAL = 0;
    static final int BEAT_DOWNBEAT = 1;
    static final int BEAT_ACCENT = 2;

    private static final int FFT_N = 1024;
    private static final int HALF_N = FFT_N / 2;

    private final float[] hann = new float[FFT_N];
    private final float[] cosTable = new float[HALF_N];
    private final float[] sinTable = new float[HALF_N];
    private final int[] bitRev = new int[FFT_N];

    private final float[] ring = new float[FFT_N];
    private final float[] re = new float[FFT_N];
    private final float[] im = new float[FFT_N];
    private final float[] mag = new float[HALF_N];
    private final float[] prevMag = new float[HALF_N];

    private int ringPos = 0;
    private int ringFilled = 0;
    private int hopSamples = 960;
    private int samplesSinceHop = 0;
    private int configuredRate = 0;

    // Smooth PTS clock anchored to presentationTimeUs so codec priming delay stays aligned
    // with ExoPlayer's playback timeline while multi-chunk codec outputs advance monotonically.
    private boolean clockInit = false;
    private double cursorUs = 0.0;
    private long maxEndMs = 0L;

    // Bin ranges for the 4 perceptual bands + 3-track drums + melody + 12-bin chroma.
    private int bBassLo, bBassHi;
    private int bKickHi;
    private int bLowMidLo, bLowMidHi;
    private int bMidLo, bMidHi;
    private int bHighLo, bHighHi;
    private int bSnareLo, bSnareHi;
    private int bHatLo, bHatHi;
    private int bMelodyLo, bMelodyHi;
    private int bCentroidLo, bCentroidHi;
    private final float[] logFreqNorm = new float[HALF_N];
    private final float[] melodyFreqNorm = new float[HALF_N];
    private final int[] binChroma = new int[HALF_N];
    private final float[] fifthsCos = new float[12];
    private final float[] fifthsSin = new float[12];
    private final float[] tmpChroma = new float[12];

    // Raw per-frame (20 ms bucket) accumulators; grows dynamically up to MAX_FRAMES.
    private int capacity = 4096;
    private int frameCount = 0;
    private float[] rBass = new float[capacity];
    private float[] rLowMid = new float[capacity];
    private float[] rMid = new float[capacity];
    private float[] rHigh = new float[capacity];
    private float[] rEnergy = new float[capacity];
    private float[] rOnset = new float[capacity];
    private float[] rBassOnset = new float[capacity];
    private float[] rSnare = new float[capacity];
    private float[] rHiHat = new float[capacity];
    private float[] rCentroid = new float[capacity];
    private float[] rMelody = new float[capacity];
    private float[] rVocal = new float[capacity];
    private float[] rCrisp = new float[capacity];
    private float[] rChroma = new float[capacity * 12];
    private int[] rWeight = new int[capacity];

    MusicScoreAnalyzer() {
        for (int i = 0; i < FFT_N; i++) {
            hann[i] = 0.5f * (1f - (float) Math.cos((2.0 * Math.PI * i) / (FFT_N - 1)));
            int rev = 0;
            int x = i;
            for (int b = 0; b < 10; b++) {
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
        for (int c = 0; c < 12; c++) {
            // Map pitch class onto the Circle of Fifths so closely related chords stay adjacent in hue.
            int fifth = (c * 7) % 12;
            double ang = (2.0 * Math.PI * fifth) / 12.0;
            fifthsCos[c] = (float) Math.cos(ang);
            fifthsSin[c] = (float) Math.sin(ang);
        }
        configureRate(48000);
    }

    private void configureRate(int rate) {
        configuredRate = rate;
        hopSamples = Math.max(128, (int) Math.round(rate * (HOP_MS / 1000.0)));
        double binHz = (double) rate / FFT_N;
        bBassLo = binOf(40.0, binHz);
        bBassHi = binOf(180.0, binHz);
        bKickHi = binOf(135.0, binHz);
        bLowMidLo = Math.max(bBassHi, binOf(180.0, binHz));
        bLowMidHi = binOf(550.0, binHz);
        bMidLo = Math.max(bLowMidHi, binOf(550.0, binHz));
        bMidHi = binOf(2500.0, binHz);
        bHighLo = Math.max(bMidHi, binOf(2500.0, binHz));
        bHighHi = binOf(Math.min(16000.0, rate * 0.45), binHz);
        bSnareLo = binOf(180.0, binHz);
        bSnareHi = binOf(Math.min(3400.0, rate * 0.40), binHz);
        bHatLo = binOf(Math.min(5000.0, rate * 0.32), binHz);
        bHatHi = binOf(Math.min(15000.0, rate * 0.46), binHz);
        bMelodyLo = binOf(160.0, binHz);
        bMelodyHi = binOf(Math.min(2200.0, rate * 0.35), binHz);
        bCentroidLo = binOf(150.0, binHz);
        bCentroidHi = binOf(Math.min(8000.0, rate * 0.42), binHz);

        double logMin = Math.log(150.0);
        double logMax = Math.log(Math.max(300.0, Math.min(8000.0, rate * 0.42)));
        double invSpan = 1.0 / Math.max(1e-6, logMax - logMin);
        double melMin = Math.log(160.0);
        double melMax = Math.log(Math.max(320.0, Math.min(2200.0, rate * 0.35)));
        double invMel = 1.0 / Math.max(1e-6, melMax - melMin);
        Arrays.fill(binChroma, -1);
        for (int i = 1; i < HALF_N; i++) {
            double hz = i * binHz;
            double v = (Math.log(Math.max(40.0, hz)) - logMin) * invSpan;
            logFreqNorm[i] = (float) Math.max(0.0, Math.min(1.0, v));
            double mv = (Math.log(Math.max(40.0, hz)) - melMin) * invMel;
            melodyFreqNorm[i] = (float) Math.max(0.0, Math.min(1.0, mv));
            if (hz >= 65.0 && hz <= 2400.0) {
                int midi = (int) Math.round(69.0 + 12.0 * (Math.log(hz / 440.0) / Math.log(2.0)));
                binChroma[i] = ((midi % 12) + 12) % 12;
            }
        }
    }

    private static int binOf(double hz, double binHz) {
        int b = (int) Math.round(hz / binHz);
        return Math.max(1, Math.min(HALF_N - 1, b));
    }

    /** Feeds an interleaved PCM ByteBuffer (PCM16 or PCMFloat) without mutating its position. */
    void observePcm(ByteBuffer pcm, int channels, int sampleRate, boolean isFloat, long presentationTimeUs) {
        if (pcm == null || channels < 1 || sampleRate < 8000) return;
        int stride = isFloat ? 4 : 2;
        int frameBytes = stride * channels;
        int remaining = pcm.remaining();
        int frames = remaining / frameBytes;
        if (frames <= 0) return;

        if (sampleRate != configuredRate) {
            configureRate(sampleRate);
        }
        anchorClock(presentationTimeUs, frames, sampleRate);

        double usPerSample = 1_000_000.0 / sampleRate;
        float invCh = 1f / channels;
        int pos = pcm.position();
        for (int f = 0; f < frames; f++) {
            float mono = 0f;
            for (int c = 0; c < channels; c++, pos += stride) {
                float s = isFloat ? pcm.getFloat(pos) : pcm.getShort(pos) * (1f / 32768f);
                if (isFloat && !Float.isFinite(s)) s = 0f;
                mono += s;
            }
            pushSample(mono * invCh, cursorUs);
            cursorUs += usPerSample;
        }
        long endMs = (long) Math.ceil(cursorUs / 1000.0);
        if (endMs > maxEndMs) maxEndMs = endMs;
    }

    /** Convenience method for unit tests and mono float feeds. */
    void observeMono(float[] samples, int offset, int count, int sampleRate, long presentationTimeUs) {
        if (samples == null || count <= 0 || sampleRate < 8000) return;
        if (sampleRate != configuredRate) {
            configureRate(sampleRate);
        }
        anchorClock(presentationTimeUs, count, sampleRate);
        double usPerSample = 1_000_000.0 / sampleRate;
        int end = Math.min(samples.length, offset + count);
        for (int i = offset; i < end; i++) {
            float s = samples[i];
            if (!Float.isFinite(s)) s = 0f;
            pushSample(s, cursorUs);
            cursorUs += usPerSample;
        }
        long endMs = (long) Math.ceil(cursorUs / 1000.0);
        if (endMs > maxEndMs) maxEndMs = endMs;
    }

    private void anchorClock(long ptsUs, int frames, int sampleRate) {
        if (ptsUs < 0L) {
            if (!clockInit) {
                clockInit = true;
                cursorUs = 0.0;
            }
            return;
        }
        if (!clockInit) {
            clockInit = true;
            cursorUs = ptsUs;
            return;
        }
        double diff = ptsUs - cursorUs;
        // Snap on significant discontinuity/priming jump, otherwise gently nudge if forward.
        if (Math.abs(diff) > 80_000.0 && ptsUs > cursorUs - 20_000.0) {
            cursorUs = ptsUs;
        } else if (diff > 5_000.0 && diff <= 80_000.0) {
            cursorUs += diff * 0.25;
        }
    }

    private void pushSample(float sample, double samplePtsUs) {
        ring[ringPos] = sample;
        ringPos = (ringPos + 1) & (FFT_N - 1);
        if (ringFilled < FFT_N) ringFilled++;
        if (++samplesSinceHop >= hopSamples) {
            samplesSinceHop = 0;
            // Bias slightly toward the rising transient edge (~35% back from end of window)
            // so sharp drum onsets land tightly on the audible attack.
            double centerMs = (samplePtsUs - (FFT_N * 0.35) * (1_000_000.0 / configuredRate)) / 1000.0;
            int bucket = (int) Math.floor(Math.max(0.0, centerMs) / HOP_MS);
            if (bucket >= 0 && bucket < MAX_FRAMES) {
                analyzeWindow(bucket);
            }
        }
    }

    private void ensureCapacity(int minSize) {
        if (minSize <= capacity) return;
        int next = capacity;
        while (next < minSize) next = Math.min(MAX_FRAMES, next * 2);
        rBass = Arrays.copyOf(rBass, next);
        rLowMid = Arrays.copyOf(rLowMid, next);
        rMid = Arrays.copyOf(rMid, next);
        rHigh = Arrays.copyOf(rHigh, next);
        rEnergy = Arrays.copyOf(rEnergy, next);
        rOnset = Arrays.copyOf(rOnset, next);
        rBassOnset = Arrays.copyOf(rBassOnset, next);
        rSnare = Arrays.copyOf(rSnare, next);
        rHiHat = Arrays.copyOf(rHiHat, next);
        rCentroid = Arrays.copyOf(rCentroid, next);
        rMelody = Arrays.copyOf(rMelody, next);
        rVocal = Arrays.copyOf(rVocal, next);
        rCrisp = Arrays.copyOf(rCrisp, next);
        rChroma = Arrays.copyOf(rChroma, next * 12);
        rWeight = Arrays.copyOf(rWeight, next);
        capacity = next;
    }

    private void analyzeWindow(int bucket) {
        int pos = ringPos;
        double sumSq = 0.0;
        for (int i = 0; i < FFT_N; i++) {
            float raw = ring[(pos + i) & (FFT_N - 1)];
            sumSq += raw * raw;
            int j = bitRev[i];
            re[j] = raw * hann[i];
            im[j] = 0f;
        }
        float rms = (float) Math.sqrt(sumSq / FFT_N);
        float energyDb = toPerceptual(rms, 1.0f);

        // In-place radix-2 Cooley-Tukey FFT.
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
        float fluxAll = 0f;
        float fluxKick = 0f;
        float fluxSnare = 0f;
        float fluxHat = 0f;
        Arrays.fill(tmpChroma, 0f);
        int kickHi = Math.min(HALF_N - 1, Math.max(bKickHi + 1, bBassLo + 2));
        for (int i = 1; i < HALF_N; i++) {
            float m = (float) Math.hypot(re[i], im[i]) * scale;
            mag[i] = m;
            // Log-compressed spectral flux reduces loud-section bias.
            float curLog = (float) Math.log1p(m * 120.0);
            float prevLog = (float) Math.log1p(prevMag[i] * 120.0);
            float diff = curLog - prevLog;
            if (diff > 0f) {
                if (i <= bHighHi) fluxAll += diff;
                if (i >= bBassLo && i <= kickHi) fluxKick += diff;
                if (i >= bSnareLo && i <= bSnareHi) fluxSnare += diff;
                if (i >= bHatLo && i <= bHatHi) fluxHat += diff;
            }
            int pc = binChroma[i];
            if (pc >= 0) {
                tmpChroma[pc] += m * m;
            }
            prevMag[i] = m;
        }

        float bass = bandLevel(bBassLo, bBassHi, 1.0f);
        float lowMid = bandLevel(bLowMidLo, bLowMidHi, 1.2f);
        float mid = bandLevel(bMidLo, bMidHi, 1.6f);
        float high = bandLevel(bHighLo, bHighHi, 2.2f);

        // Spectral centroid in log-frequency space (150 Hz .. 8 kHz).
        float cMass = 0f;
        float cWeighted = 0f;
        for (int i = bCentroidLo; i <= bCentroidHi; i++) {
            float v = mag[i];
            float w = v * v;
            cMass += w;
            cWeighted += w * logFreqNorm[i];
        }
        float centroid = cMass > 1e-10f ? (cWeighted / cMass) : 0.5f;

        // Vocal/tonal presence in 280..2800 Hz: peaked harmonic energy vs flat noise.
        int vLo = Math.max(bLowMidLo, (bLowMidLo + bLowMidHi) / 2);
        int vHi = Math.min(HALF_N - 1, bMidHi);
        float vSum = 0f;
        float vPeak = 0f;
        double vLogSum = 0.0;
        int vCnt = Math.max(1, vHi - vLo + 1);
        for (int i = vLo; i <= vHi; i++) {
            float m = mag[i];
            vSum += m;
            if (m > vPeak) vPeak = m;
            vLogSum += Math.log(Math.max(1e-7, m));
        }
        float vMean = vSum / vCnt;
        float geom = (float) Math.exp(vLogSum / vCnt);
        float flatness = vMean > 1e-6f ? Math.min(1f, geom / vMean) : 1f;
        float tonality = Math.max(0f, 1f - flatness);
        float vocal = Math.min(1f, mid * (0.45f + 0.55f * tonality));

        // Snare/clap transients are broadband mid-range bursts (higher flatness than pure vocal notes).
        float snarePerc = fluxSnare * (0.35f + 0.65f * flatness);

        // Pure tonal melody height (160..2200 Hz): weight only salient local spectral peaks above
        // their immediate neighbors so hi-hat noise never corrupts the melodic pitch curve.
        float mMass = 0f;
        float mWeighted = 0f;
        int mStart = Math.max(2, bMelodyLo);
        int mEnd = Math.min(HALF_N - 2, bMelodyHi);
        for (int i = mStart; i <= mEnd; i++) {
            float m = mag[i];
            if (m > mag[i - 1] && m >= mag[i + 1]) {
                float nb = 0.5f * (mag[i - 1] + mag[i + 1]);
                float prom = m - nb;
                if (prom > vMean * 0.35f) {
                    float w = prom * m;
                    mMass += w;
                    mWeighted += w * melodyFreqNorm[i];
                }
            }
        }
        float melody = mMass > 1e-9f ? (mWeighted / mMass) : centroid;

        // Spectral crest / crispness across mid+high: separates crisp staccato/drums from smooth pads.
        float crest = vMean > 1e-6f ? Math.min(1f, (vPeak / vMean) / 9.0f) : 0f;

        // Normalize 12-bin chroma vector weighted by tonality so broadband snare bursts don't pollute harmony.
        float chNormSq = 0f;
        for (int c = 0; c < 12; c++) chNormSq += tmpChroma[c] * tmpChroma[c];
        float chWeight = chNormSq > 1e-12f ? ((0.20f + 0.80f * tonality) / (float) Math.sqrt(chNormSq)) : 0f;

        ensureCapacity(bucket + 1);
        if (bucket >= frameCount) frameCount = bucket + 1;
        rBass[bucket] += bass;
        rLowMid[bucket] += lowMid;
        rMid[bucket] += mid;
        rHigh[bucket] += high;
        rEnergy[bucket] += energyDb;
        rOnset[bucket] += fluxAll;
        rBassOnset[bucket] += fluxKick;
        rSnare[bucket] += snarePerc;
        rHiHat[bucket] += fluxHat;
        rCentroid[bucket] += centroid;
        rMelody[bucket] += melody;
        rVocal[bucket] += vocal;
        rCrisp[bucket] += crest;
        int chOff = bucket * 12;
        if (chWeight > 0f) {
            for (int c = 0; c < 12; c++) rChroma[chOff + c] += tmpChroma[c] * chWeight;
        }
        rWeight[bucket] += 1;
    }

    private float bandLevel(int lo, int hi, float tilt) {
        float sum = 0f;
        float peak = 0f;
        int cnt = Math.max(1, hi - lo + 1);
        for (int i = lo; i <= hi; i++) {
            float v = mag[i];
            sum += v;
            if (v > peak) peak = v;
        }
        float combined = (sum / cnt) * 0.55f + peak * 0.45f;
        return toPerceptual(combined, tilt);
    }

    private static float toPerceptual(float amp, float tilt) {
        float db = (float) (20.0 * Math.log10(Math.max(1e-5, amp * tilt)));
        float norm = (db + 58f) / 52f;
        if (norm < 0f) return 0f;
        if (norm > 1f) return 1f;
        return norm;
    }

    /** Finalizes global analysis and returns the little-endian ABMS v1 binary payload. */
    byte[] finish() {
        int n = frameCount;
        if (n <= 0) {
            return serializeEmpty();
        }

        // 1. Average multi-hit buckets and linearly interpolate any empty buckets.
        float[] bass = new float[n];
        float[] lowMid = new float[n];
        float[] mid = new float[n];
        float[] high = new float[n];
        float[] energy = new float[n];
        float[] onset = new float[n];
        float[] bassOnset = new float[n];
        float[] snare = new float[n];
        float[] hiHat = new float[n];
        float[] centroid = new float[n];
        float[] melody = new float[n];
        float[] vocal = new float[n];
        float[] crisp = new float[n];
        float[] chroma = new float[n * 12];

        for (int i = 0; i < n; i++) {
            int w = rWeight[i];
            if (w > 0) {
                float inv = 1f / w;
                bass[i] = rBass[i] * inv;
                lowMid[i] = rLowMid[i] * inv;
                mid[i] = rMid[i] * inv;
                high[i] = rHigh[i] * inv;
                energy[i] = rEnergy[i] * inv;
                onset[i] = rOnset[i] * inv;
                bassOnset[i] = rBassOnset[i] * inv;
                snare[i] = rSnare[i] * inv;
                hiHat[i] = rHiHat[i] * inv;
                centroid[i] = rCentroid[i] * inv;
                melody[i] = rMelody[i] * inv;
                vocal[i] = rVocal[i] * inv;
                crisp[i] = rCrisp[i] * inv;
                int chOff = i * 12;
                for (int c = 0; c < 12; c++) chroma[chOff + c] = rChroma[chOff + c] * inv;
            }
        }
        fillEmptyBuckets(rWeight, n, bass, lowMid, mid, high, energy, onset, bassOnset, snare, hiHat, centroid, melody, vocal, crisp);
        fillEmptyChroma(rWeight, n, chroma);

        // 2. Global robust percentile normalization (P5..P98) so silence is 0 and real climax is ~1.
        boolean[] silence = new boolean[n];
        float rawEnergyP95 = percentile(energy, n, 0.95f);
        float silenceThresh = Math.max(0.06f, rawEnergyP95 * 0.16f);
        for (int i = 0; i < n; i++) {
            silence[i] = energy[i] < silenceThresh;
        }

        normalizeRobust(bass, n, 0.05f, 0.98f, 0.12f);
        normalizeRobust(lowMid, n, 0.05f, 0.98f, 0.12f);
        normalizeRobust(mid, n, 0.05f, 0.98f, 0.12f);
        normalizeRobust(high, n, 0.05f, 0.98f, 0.12f);
        normalizeRobust(energy, n, 0.04f, 0.985f, 0.14f);
        normalizeRobust(vocal, n, 0.06f, 0.98f, 0.12f);
        normalizeRobust(crisp, n, 0.05f, 0.98f, 0.15f);
        // Smooth melodic pitch slightly (~100 ms) so vibrato stays fluid and expressive.
        melody = smoothBox(melody, n, 2);

        // Enhance 3-track drum transients by subtracting a local ~0.4s moving floor before normalization.
        float[] enhOnset = enhanceOnsets(onset, n, 10, 0.15f);
        float[] enhKick = enhanceOnsets(bassOnset, n, 10, 0.06f);
        float[] enhSnare = enhanceOnsets(snare, n, 10, 0.12f);
        float[] enhHiHat = enhanceOnsets(hiHat, n, 8, 0.08f);
        normalizeRobust(enhOnset, n, 0.0f, 0.992f, 0.32f);
        normalizeRobust(enhKick, n, 0.0f, 0.990f, 0.22f);
        normalizeRobust(enhSnare, n, 0.0f, 0.990f, 0.25f);
        normalizeRobust(enhHiHat, n, 0.0f, 0.990f, 0.20f);

        // 2b. 12-bin Chroma harmonic change (chord progression detector) + Circle-of-Fifths tonal hue.
        float[] chordChange = new float[n];
        float[] chordHue = new float[n];
        computeHarmony(n, chroma, energy, silence, fifthsCos, fifthsSin, chordChange, chordHue);

        // 3. Structural novelty curve (comparing trailing vs leading ~4s feature windows).
        float[] novelty = computeNovelty(n, bass, lowMid, mid, high, energy, centroid, vocal, enhOnset);

        // 4. Tempo estimation & DP beat tracking (fusing kick + snare + broadband onset).
        BeatResult beatResult = trackBeats(n, enhOnset, enhKick, enhSnare, energy);

        // 5. Macro section segmentation & classification.
        Section[] sections = segmentSections(n, energy, enhOnset, centroid, novelty);

        // 6. Major Drop / Climax / Breakdown cues.
        Cue[] cues = detectCues(n, energy, enhKick, novelty, sections);

        // 7. Mark beat / downbeat / accent / silence / chord-change / snare flags per frame.
        byte[] flags = new byte[n];
        for (int i = 0; i < n; i++) {
            if (silence[i]) flags[i] |= FLAG_SILENCE;
            if (chordChange[i] >= 0.42f && !silence[i]
                    && (i == 0 || chordChange[i] >= chordChange[i - 1])
                    && (i + 1 >= n || chordChange[i] > chordChange[i + 1])) {
                flags[i] |= FLAG_CHORD_CHANGE;
            }
            if (enhSnare[i] >= 0.44f && !silence[i]
                    && (i == 0 || enhSnare[i] >= enhSnare[i - 1])
                    && (i + 1 >= n || enhSnare[i] > enhSnare[i + 1])) {
                flags[i] |= FLAG_SNARE;
            }
        }
        for (int i = 0; i < beatResult.count; i++) {
            int idx = clampInt(beatResult.timeMs[i] / HOP_MS, 0, n - 1);
            flags[idx] |= FLAG_BEAT;
            // Always stamp FLAG_DOWNBEAT on bar beat-1 even when kind is promoted to BEAT_ACCENT.
            if (beatResult.indexInBar[i] == 0 || beatResult.kind[i] == BEAT_DOWNBEAT) {
                flags[idx] |= FLAG_DOWNBEAT;
            }
            if (beatResult.kind[i] == BEAT_ACCENT) flags[idx] |= FLAG_ACCENT;
        }

        int durationMs = (int) Math.max((long) n * HOP_MS, maxEndMs);
        return serialize(
            durationMs, n,
            beatResult, sections, cues,
            bass, lowMid, mid, high, energy, enhOnset, enhKick, melody, vocal, novelty, crisp, flags,
            enhSnare, enhHiHat, chordChange, chordHue
        );
    }

    private static void fillEmptyBuckets(int[] weight, int n, float[]... arrays) {
        int lastValid = -1;
        for (int i = 0; i < n; i++) {
            if (weight[i] > 0) {
                if (lastValid >= 0 && i - lastValid > 1) {
                    int gap = i - lastValid;
                    for (int k = lastValid + 1; k < i; k++) {
                        float t = (k - lastValid) / (float) gap;
                        for (float[] arr : arrays) {
                            arr[k] = arr[lastValid] + (arr[i] - arr[lastValid]) * t;
                        }
                    }
                } else if (lastValid < 0 && i > 0) {
                    for (int k = 0; k < i; k++) {
                        for (float[] arr : arrays) arr[k] = arr[i];
                    }
                }
                lastValid = i;
            }
        }
        if (lastValid >= 0 && lastValid < n - 1) {
            for (int k = lastValid + 1; k < n; k++) {
                for (float[] arr : arrays) arr[k] = arr[lastValid];
            }
        }
    }

    private static void fillEmptyChroma(int[] weight, int n, float[] chroma) {
        int lastValid = -1;
        for (int i = 0; i < n; i++) {
            if (weight[i] > 0) {
                if (lastValid >= 0 && i - lastValid > 1) {
                    int gap = i - lastValid;
                    for (int k = lastValid + 1; k < i; k++) {
                        float t = (k - lastValid) / (float) gap;
                        int a = lastValid * 12, b = i * 12, dst = k * 12;
                        for (int c = 0; c < 12; c++) chroma[dst + c] = chroma[a + c] + (chroma[b + c] - chroma[a + c]) * t;
                    }
                } else if (lastValid < 0 && i > 0) {
                    int b = i * 12;
                    for (int k = 0; k < i; k++) System.arraycopy(chroma, b, chroma, k * 12, 12);
                }
                lastValid = i;
            }
        }
        if (lastValid >= 0 && lastValid < n - 1) {
            int a = lastValid * 12;
            for (int k = lastValid + 1; k < n; k++) System.arraycopy(chroma, a, chroma, k * 12, 12);
        }
    }

    private static void computeHarmony(
        int n, float[] chroma, float[] energy, boolean[] silence,
        float[] fifthsCos, float[] fifthsSin,
        float[] outChordChange, float[] outChordHue
    ) {
        if (n < 8) {
            Arrays.fill(outChordHue, 0.5f);
            return;
        }
        // Prefix sums per pitch class for O(1) trailing/leading 360 ms window chroma averages.
        double[][] pref = new double[12][n + 1];
        for (int c = 0; c < 12; c++) {
            double acc = 0.0;
            for (int i = 0; i < n; i++) {
                acc += chroma[i * 12 + c];
                pref[c][i + 1] = acc;
            }
        }
        int win = 18; // 360 ms each side
        float[] rawDist = new float[n];
        float prevHue = 0.5f;
        for (int i = 0; i < n; i++) {
            int l0 = Math.max(0, i - win);
            int l1 = i;
            int r0 = i;
            int r1 = Math.min(n, i + win);
            double dot = 0.0, lSq = 0.0, rSq = 0.0;
            double cosSum = 0.0, sinSum = 0.0;
            for (int c = 0; c < 12; c++) {
                double lv = (l1 > l0) ? (pref[c][l1] - pref[c][l0]) / (l1 - l0) : 0.0;
                double rv = (r1 > r0) ? (pref[c][r1] - pref[c][r0]) / (r1 - r0) : 0.0;
                dot += lv * rv;
                lSq += lv * lv;
                rSq += rv * rv;
                cosSum += rv * fifthsCos[c];
                sinSum += rv * fifthsSin[c];
            }
            if (!silence[i] && energy[i] > 0.05f && lSq > 1e-6 && rSq > 1e-6) {
                double cosSim = dot / Math.sqrt(lSq * rSq);
                double dist = Math.max(0.0, 1.0 - cosSim);
                // Keep quiet acoustic piano/guitar chord changes just as expressive as loud chorus changes.
                rawDist[i] = (float) (dist * (0.68 + 0.32 * Math.sqrt(energy[i])));
            }
            if (rSq > 1e-5 && !silence[i]) {
                double ang = Math.atan2(sinSum, cosSum); // -pi..pi
                float hue = (float) (ang / (2.0 * Math.PI));
                if (hue < 0f) hue += 1f;
                prevHue = hue;
            }
            outChordHue[i] = prevHue;
        }
        // Enhance chord-transition peaks against local ~0.8s harmonic baseline.
        float[] enh = enhanceOnsets(rawDist, n, 20, 0.03f);
        normalizeRobust(enh, n, 0.0f, 0.985f, 0.12f);
        for (int i = 0; i < n; i++) {
            float v = enh[i];
            outChordChange[i] = v > 0f ? clamp01((float) Math.sqrt(v)) : 0f;
        }
    }

    private static float percentile(float[] data, int n, float p) {
        if (n <= 0) return 0f;
        int stride = Math.max(1, n / 2048);
        int m = (n + stride - 1) / stride;
        float[] sample = new float[m];
        int k = 0;
        for (int i = 0; i < n && k < m; i += stride) sample[k++] = data[i];
        Arrays.sort(sample, 0, k);
        int idx = clampInt((int) Math.floor(p * (k - 1)), 0, k - 1);
        return sample[idx];
    }

    private static void normalizeRobust(float[] data, int n, float pLo, float pHi, float minSpan) {
        if (n <= 0) return;
        float lo = pLo > 0f ? percentile(data, n, pLo) : 0f;
        float hi = percentile(data, n, pHi);
        if (hi <= 1e-6f) {
            Arrays.fill(data, 0, n, 0f);
            return;
        }
        float span = Math.max(minSpan, hi - lo);
        float inv = 1f / span;
        for (int i = 0; i < n; i++) {
            float v = (data[i] - lo) * inv;
            if (v < 0f) v = 0f;
            else if (v > 1f) v = 1f;
            data[i] = v;
        }
    }

    private static float[] enhanceOnsets(float[] raw, int n, int halfWin, float noiseFloor) {
        float[] out = new float[n];
        double[] prefix = new double[n + 1];
        for (int i = 0; i < n; i++) prefix[i + 1] = prefix[i] + raw[i];
        for (int i = 0; i < n; i++) {
            int a = Math.max(0, i - halfWin);
            int b = Math.min(n, i + halfWin + 1);
            float localMean = (float) ((prefix[b] - prefix[a]) / Math.max(1, b - a));
            float diff = raw[i] - localMean * 1.04f - noiseFloor;
            out[i] = diff > 0f ? diff : 0f;
        }
        return out;
    }

    private static float[] computeNovelty(
        int n, float[] bass, float[] lowMid, float[] mid, float[] high,
        float[] energy, float[] centroid, float[] vocal, float[] onset
    ) {
        float[] nov = new float[n];
        int win = 180; // 3.6 seconds each side
        if (n < 40) return nov;
        if (n < win * 2) win = Math.max(15, n / 6);

        float[][] feats = { bass, lowMid, mid, high, energy, centroid, vocal, onset };
        float[] weights = { 1.2f, 0.8f, 1.0f, 0.8f, 1.8f, 0.9f, 0.9f, 1.1f };
        double[][] pref = new double[feats.length][n + 1];
        for (int f = 0; f < feats.length; f++) {
            double acc = 0.0;
            for (int i = 0; i < n; i++) {
                acc += feats[f][i];
                pref[f][i + 1] = acc;
            }
        }
        for (int i = 0; i < n; i++) {
            int l0 = Math.max(0, i - win);
            int l1 = i;
            int r0 = i;
            int r1 = Math.min(n, i + win);
            int lCnt = l1 - l0;
            int rCnt = r1 - r0;
            if (lCnt < 10 || rCnt < 10) continue;
            float distSq = 0f;
            for (int f = 0; f < feats.length; f++) {
                float lm = (float) ((pref[f][l1] - pref[f][l0]) / lCnt);
                float rm = (float) ((pref[f][r1] - pref[f][r0]) / rCnt);
                float d = rm - lm;
                distSq += d * d * weights[f];
            }
            nov[i] = (float) Math.sqrt(distSq);
        }
        normalizeRobust(nov, n, 0.05f, 0.99f, 0.10f);
        return nov;
    }

    private static final class BeatResult {
        float bpm;
        float phaseMs;
        float confidence;
        int count;
        int[] timeMs;
        int[] strength;
        int[] indexInBar;
        int[] kind;
    }

    private static BeatResult trackBeats(int n, float[] onset, float[] kickOnset, float[] snareOnset, float[] energy) {
        BeatResult res = new BeatResult();
        res.timeMs = new int[0];
        res.strength = new int[0];
        res.indexInBar = new int[0];
        res.kind = new int[0];
        if (n < 100) return res; // < 2 seconds

        // Combined rhythmic drive fusing kick (48%), snare/clap (30%), and broadband onset (22%).
        // Weight tempo autocorrelation by active energy so slow-burn tracks with long quiet
        // rubato intros still lock onto the real drum groove instead of vocal noise.
        float[] drive = new float[n];
        float[] acfDrive = new float[n];
        double mean = 0.0;
        double acfMean = 0.0;
        for (int i = 0; i < n; i++) {
            float v = kickOnset[i] * 0.48f + snareOnset[i] * 0.30f + onset[i] * 0.22f;
            drive[i] = v;
            mean += v;
            float weightedV = v * (0.12f + 0.88f * energy[i]);
            acfDrive[i] = weightedV;
            acfMean += weightedV;
        }
        mean /= n;
        acfMean /= n;
        if (mean < 0.004) return res; // silence / pure drone

        // Autocorrelation over 54.5..176 BPM -> lags 17..55 frames at 50 Hz (covers slow ballads).
        int minLag = 17; // ~176 BPM
        int maxLag = 55; // ~54.5 BPM
        float[] acf = new float[maxLag + 1];
        float[] weighted = new float[maxLag + 1];
        double zeroLag = 0.0;
        double driveVar = 0.0;
        for (int i = 0; i < n; i++) {
            double d = acfDrive[i] - acfMean;
            zeroLag += d * d;
            double dv = drive[i] - mean;
            driveVar += dv * dv;
        }
        float driveStd = (float) Math.sqrt(driveVar / n);
        float driveP99 = percentile(drive, n, 0.99f);
        if (zeroLag <= 1e-6 || driveStd < 0.015f || driveP99 < 0.15f) return res;

        float bestScore = -1f;
        int bestLag = 30; // 100 BPM fallback
        float sumWeighted = 0f;
        for (int lag = minLag; lag <= maxLag; lag++) {
            double sum = 0.0;
            int lim = n - lag;
            for (int i = 0; i < lim; i++) {
                sum += (acfDrive[i] - acfMean) * (acfDrive[i + lag] - acfMean);
            }
            float corr = (float) Math.max(0.0, sum / zeroLag);
            acf[lag] = corr;
            // Broad tempo prior centered at 100 BPM (width 0.85 oct) so 65-85 BPM ballads aren't doubled.
            double bpm = 60_000.0 / (lag * (double) HOP_MS);
            double oct = Math.log(bpm / 100.0) / Math.log(2.0);
            float prior = (float) Math.exp(-0.5 * (oct / 0.85) * (oct / 0.85));
            // Reward harmonic agreement at 2x lag (strong bar periodicity).
            float harm = 0f;
            if (lag * 2 < n / 2) {
                double hSum = 0.0;
                int hLim = n - lag * 2;
                for (int i = 0; i < hLim; i++) {
                    hSum += (acfDrive[i] - acfMean) * (acfDrive[i + lag * 2] - acfMean);
                }
                harm = (float) Math.max(0.0, hSum / zeroLag);
            }
            float score = (corr * 0.72f + harm * 0.28f) * prior;
            weighted[lag] = score;
            sumWeighted += score;
            if (score > bestScore) {
                bestScore = score;
                bestLag = lag;
            }
        }

        // Parabolic interpolation around bestLag for sub-frame BPM accuracy.
        double refinedLag = bestLag;
        if (bestLag > minLag && bestLag < maxLag) {
            float y0 = weighted[bestLag - 1];
            float y1 = weighted[bestLag];
            float y2 = weighted[bestLag + 1];
            float denom = (y0 - 2f * y1 + y2);
            if (Math.abs(denom) > 1e-6f) {
                double delta = 0.5 * (y0 - y2) / denom;
                if (Math.abs(delta) <= 0.5) refinedLag = bestLag + delta;
            }
        }

        float meanWeighted = sumWeighted / (maxLag - minLag + 1);
        float peakRatio = meanWeighted > 1e-5f ? (bestScore / meanWeighted) : 0f;
        float strengthGate = clamp01((driveP99 - 0.15f) / 0.30f) * clamp01((driveStd - 0.015f) / 0.045f);
        float confidence = clamp01((acf[bestLag] * 2.1f) * clamp01((peakRatio - 1.15f) / 1.85f) * strengthGate);
        float bpm = (float) (60_000.0 / (refinedLag * HOP_MS));
        res.bpm = bpm;
        res.confidence = confidence;

        if (confidence < 0.08f) {
            return res; // beatless / ambient track
        }

        // Smooth drive slightly (3-tap) for DP beat tracking.
        float[] smooth = new float[n];
        for (int i = 0; i < n; i++) {
            float l = i > 0 ? drive[i - 1] : drive[i];
            float r = i + 1 < n ? drive[i + 1] : drive[i];
            smooth[i] = l * 0.2f + drive[i] * 0.6f + r * 0.2f;
        }

        // Ellis-style dynamic programming beat tracker.
        int period = Math.max(minLag, Math.min(maxLag, (int) Math.round(refinedLag)));
        int loStep = Math.max(10, (int) Math.floor(refinedLag * 0.78));
        int hiStep = Math.min(n - 1, (int) Math.ceil(refinedLag * 1.25));
        float tightness = 6.5f + 5.0f * confidence;
        float[] dp = new float[n];
        int[] back = new int[n];
        Arrays.fill(back, -1);

        for (int i = 0; i < n; i++) {
            float bestPrev = 0f;
            int bestIdx = -1;
            int pStart = Math.max(0, i - hiStep);
            int pEnd = i - loStep;
            for (int p = pStart; p <= pEnd; p++) {
                double ratio = (i - p) / refinedLag;
                double logErr = Math.log(Math.max(0.25, ratio));
                float penalty = (float) (tightness * logErr * logErr);
                float cand = dp[p] - penalty;
                if (bestIdx < 0 || cand > bestPrev) {
                    bestPrev = cand;
                    bestIdx = p;
                }
            }
            dp[i] = smooth[i] + Math.max(0f, bestPrev);
            back[i] = bestIdx;
        }

        // Start backtrack from highest DP score in the final 2 beat periods.
        int tailStart = Math.max(0, n - period * 2);
        int cur = tailStart;
        for (int i = tailStart + 1; i < n; i++) {
            if (dp[i] > dp[cur]) cur = i;
        }
        int[] rev = new int[n / Math.max(1, loStep) + 8];
        int beatCount = 0;
        while (cur >= 0 && beatCount < rev.length) {
            rev[beatCount++] = cur;
            cur = back[cur];
        }
        if (beatCount < 2) return res;

        // Reverse into chronological order and cap at 4096 beats (uint16-safe).
        int finalCount = Math.min(beatCount, 4096);
        int[] frames = new int[finalCount];
        for (int i = 0; i < finalCount; i++) {
            frames[i] = rev[beatCount - 1 - i];
        }

        // Estimate 4/4 downbeat phase (0..3) by scoring strong kick + energy (and penalizing backbeat snare).
        float[] phaseScore = new float[4];
        for (int i = 0; i < finalCount; i++) {
            int f = frames[i];
            float s = kickOnset[f] * 0.62f + onset[f] * 0.22f + energy[f] * 0.16f;
            phaseScore[i & 3] += s;
        }
        int downbeatPhase = 0;
        for (int p = 1; p < 4; p++) {
            if (phaseScore[p] > phaseScore[downbeatPhase]) downbeatPhase = p;
        }

        res.count = finalCount;
        res.timeMs = new int[finalCount];
        res.strength = new int[finalCount];
        res.indexInBar = new int[finalCount];
        res.kind = new int[finalCount];
        res.phaseMs = frames[downbeatPhase < finalCount ? downbeatPhase : 0] * (float) HOP_MS;

        // Measure true local transient evidence within ±1 frame (±20 ms) for every tracked beat.
        // Quiet drumless intros/breaks stay strictly 0 (zero ghost beats), while real rhythmic beats
        // are perceptually normalized against the track's own active-beat P85 so verse kicks/snares still
        // carry unmistakable visual punch instead of getting crushed by the single loudest chorus peak.
        float[] rawPeak = new float[finalCount];
        float[] activePeaks = new float[finalCount];
        int activeCount = 0;
        for (int i = 0; i < finalCount; i++) {
            int f = frames[i];
            float pk = drive[f];
            float bPk = kickOnset[f];
            float sPk = snareOnset[f];
            if (f > 0) { pk = Math.max(pk, drive[f - 1]); bPk = Math.max(bPk, kickOnset[f - 1]); sPk = Math.max(sPk, snareOnset[f - 1]); }
            if (f + 1 < n) { pk = Math.max(pk, drive[f + 1]); bPk = Math.max(bPk, kickOnset[f + 1]); sPk = Math.max(sPk, snareOnset[f + 1]); }
            if (pk < 0.09f && bPk < 0.07f && sPk < 0.11f) {
                rawPeak[i] = 0f;
            } else {
                float v = pk * 0.66f + Math.max(bPk, sPk * 0.85f) * 0.34f;
                rawPeak[i] = v;
                activePeaks[activeCount++] = v;
            }
        }
        float activeRef = 0.35f;
        if (activeCount > 0) {
            Arrays.sort(activePeaks, 0, activeCount);
            int p85Idx = clampInt((int) Math.floor(0.85f * (activeCount - 1)), 0, activeCount - 1);
            activeRef = Math.max(0.22f, activePeaks[p85Idx]);
        }

        for (int i = 0; i < finalCount; i++) {
            int f = frames[i];
            float bPk = kickOnset[f];
            if (f > 0) bPk = Math.max(bPk, kickOnset[f - 1]);
            if (f + 1 < n) bPk = Math.max(bPk, kickOnset[f + 1]);
            int barPos = (i - downbeatPhase) & 3;
            float str;
            if (rawPeak[i] <= 0f) {
                str = 0f;
            } else {
                float norm = clamp01(rawPeak[i] / activeRef);
                float downBoost = barPos == 0 ? 0.12f : 0f;
                str = clamp01(0.36f + 0.56f * (float) Math.sqrt(norm) + downBoost);
            }
            res.timeMs[i] = f * HOP_MS;
            res.strength[i] = toByte(str);
            res.indexInBar[i] = barPos;
            if (str <= 0f) {
                res.kind[i] = barPos == 0 ? BEAT_DOWNBEAT : BEAT_NORMAL;
            } else if (barPos == 0) {
                res.kind[i] = (str > 0.84f && bPk > 0.45f) ? BEAT_ACCENT : BEAT_DOWNBEAT;
            } else {
                res.kind[i] = (str > 0.88f && onset[f] > 0.65f) ? BEAT_ACCENT : BEAT_NORMAL;
            }
        }
        return res;
    }

    private static final class Section {
        int startMs;
        int endMs;
        int kind;
        float energy;
        float peakEnergy;
        float dynamics;
        float centroid;
    }

    private static Section[] segmentSections(
        int n, float[] energy, float[] onset, float[] centroid, float[] novelty
    ) {
        int totalMs = n * HOP_MS;
        if (n < 400) { // < 8 seconds -> single section
            Section s = buildSection(0, n, energy, onset, centroid);
            s.kind = SECTION_CHORUS;
            return new Section[] { s };
        }

        int minGap = 400; // 8 seconds minimum between boundaries
        int maxBounds = 40;
        int[] bounds = new int[maxBounds + 2];
        int bCount = 0;
        bounds[bCount++] = 0;

        // Smooth novelty slightly (~1.2s) and find clear structural peaks.
        float[] smNov = smoothBox(novelty, n, 30);
        float novThresh = Math.max(0.32f, percentile(smNov, n, 0.72f));
        int[] candIdx = new int[n / 50 + 8];
        float[] candVal = new float[candIdx.length];
        int cCount = 0;
        for (int i = minGap / 2; i < n - minGap / 2; i++) {
            float v = smNov[i];
            if (v < novThresh) continue;
            if (v >= smNov[i - 1] && v > smNov[i + 1]) {
                // Verify local max over ±3s.
                int lo = Math.max(0, i - 150);
                int hi = Math.min(n - 1, i + 150);
                boolean isMax = true;
                for (int k = lo; k <= hi; k++) {
                    if (smNov[k] > v) { isMax = false; break; }
                }
                if (isMax && cCount < candIdx.length) {
                    candIdx[cCount] = i;
                    candVal[cCount] = v;
                    cCount++;
                }
            }
        }

        // Greedy selection by peak novelty height enforcing minGap.
        boolean[] picked = new boolean[cCount];
        int[] chosen = new int[maxBounds];
        int chosenCount = 0;
        int targetMax = Math.min(maxBounds, Math.max(3, totalMs / 18_000));
        while (chosenCount < targetMax) {
            int best = -1;
            for (int i = 0; i < cCount; i++) {
                if (picked[i]) continue;
                boolean far = true;
                for (int j = 0; j < chosenCount; j++) {
                    if (Math.abs(candIdx[i] - chosen[j]) < minGap) { far = false; break; }
                }
                if (!far) continue;
                if (best < 0 || candVal[i] > candVal[best]) best = i;
            }
            if (best < 0) break;
            picked[best] = true;
            chosen[chosenCount++] = candIdx[best];
        }
        Arrays.sort(chosen, 0, chosenCount);
        for (int i = 0; i < chosenCount; i++) bounds[bCount++] = chosen[i];
        bounds[bCount++] = n;

        int secCount = bCount - 1;
        Section[] sections = new Section[secCount];
        float[] secRank = new float[secCount];
        float[] sortedRank = new float[secCount];
        float meanSongEnergy = 0f;
        float maxSecEnergy = 0f;
        float minSecEnergy = 1f;
        for (int i = 0; i < secCount; i++) {
            sections[i] = buildSection(bounds[i], bounds[i + 1], energy, onset, centroid);
            float r = sections[i].energy * 0.74f + sections[i].dynamics * 0.26f;
            secRank[i] = r;
            sortedRank[i] = r;
            meanSongEnergy += sections[i].energy;
            if (sections[i].energy > maxSecEnergy) maxSecEnergy = sections[i].energy;
            if (sections[i].energy < minSecEnergy) minSecEnergy = sections[i].energy;
        }
        meanSongEnergy /= Math.max(1, secCount);
        Arrays.sort(sortedRank);
        float p72Rank = sortedRank[clampInt((int) Math.floor(0.72f * (secCount - 1)), 0, secCount - 1)];

        // Classify sections combining global energy, rhythmic dynamics, and relative rank so
        // mastered loudness-compressed tracks still separate Verse / Build / Chorus cleanly
        // without over-marking mid-energy verses as Chorus.
        float chorusFloor = Math.max(meanSongEnergy * 1.15f, maxSecEnergy * 0.84f);
        float breakCeil = Math.min(meanSongEnergy * 0.68f, 0.36f);
        boolean hasContrast = (maxSecEnergy - minSecEnergy) > 0.08f || (maxSecEnergy - meanSongEnergy) > 0.04f;
        for (int i = 0; i < secCount; i++) {
            Section s = sections[i];
            int f0 = bounds[i];
            int f1 = bounds[i + 1];
            float slope = sectionEnergySlope(energy, f0, f1);
            boolean topRanked = hasContrast && secCount >= 3 && secRank[i] >= p72Rank
                && s.energy >= Math.max(meanSongEnergy * 1.08f, maxSecEnergy * 0.80f);
            if (i == 0 && s.energy < chorusFloor * 0.90f && s.endMs <= Math.min(45_000, totalMs / 3)) {
                s.kind = SECTION_INTRO;
            } else if (i == secCount - 1 && s.energy < chorusFloor * 0.90f && (totalMs - s.startMs) <= Math.min(45_000, totalMs / 3)) {
                s.kind = SECTION_OUTRO;
            } else if ((s.energy >= chorusFloor && (hasContrast || s.peakEnergy > 0.82f)) || topRanked) {
                s.kind = SECTION_CHORUS;
            } else if (s.energy <= breakCeil) {
                s.kind = SECTION_BREAK;
            } else if (i + 1 < secCount && (sections[i + 1].energy >= chorusFloor || secRank[i + 1] >= p72Rank) && slope > 0.06f) {
                s.kind = SECTION_BUILD;
            } else if (i > secCount / 2 && Math.abs(s.centroid - sections[0].centroid) > 0.14f) {
                s.kind = SECTION_BRIDGE;
            } else {
                s.kind = SECTION_VERSE;
            }
        }
        // Guardrail: pure-audio Chorus coverage should never swallow most of the song (> 52%),
        // otherwise Chorus loses visual contrast against Verses.
        if (secCount >= 3 && totalMs > 20_000) {
            int chorusMs = 0;
            for (Section s : sections) {
                if (s.kind == SECTION_CHORUS) chorusMs += Math.max(0, s.endMs - s.startMs);
            }
            while (chorusMs > totalMs * 0.52f) {
                int weakest = -1;
                for (int i = 0; i < secCount; i++) {
                    if (sections[i].kind != SECTION_CHORUS) continue;
                    if (weakest < 0 || secRank[i] < secRank[weakest]) weakest = i;
                }
                if (weakest < 0) break;
                int otherChorus = 0;
                for (int i = 0; i < secCount; i++) if (i != weakest && sections[i].kind == SECTION_CHORUS) otherChorus++;
                if (otherChorus == 0) break;
                sections[weakest].kind = SECTION_VERSE;
                chorusMs -= Math.max(0, sections[weakest].endMs - sections[weakest].startMs);
            }
        }
        return sections;
    }

    private static Section buildSection(int f0, int f1, float[] energy, float[] onset, float[] centroid) {
        Section s = new Section();
        s.startMs = f0 * HOP_MS;
        s.endMs = f1 * HOP_MS;
        int cnt = Math.max(1, f1 - f0);
        float eSum = 0f, ePeak = 0f, oSum = 0f, cSum = 0f;
        for (int i = f0; i < f1; i++) {
            float e = energy[i];
            eSum += e;
            if (e > ePeak) ePeak = e;
            oSum += onset[i];
            cSum += centroid[i];
        }
        s.energy = clamp01(eSum / cnt);
        s.peakEnergy = clamp01(ePeak);
        s.dynamics = clamp01((oSum / cnt) * 2.4f);
        s.centroid = clamp01(cSum / cnt);
        return s;
    }

    private static float sectionEnergySlope(float[] energy, int f0, int f1) {
        int len = f1 - f0;
        if (len < 20) return 0f;
        int third = Math.max(1, len / 3);
        float start = 0f, end = 0f;
        for (int i = 0; i < third; i++) {
            start += energy[f0 + i];
            end += energy[f1 - 1 - i];
        }
        return (end - start) / third;
    }

    private static final class Cue {
        int timeMs;
        int intensity;
        int buildupDecisec;
        int kind;
    }

    private static Cue[] detectCues(
        int n, float[] energy, float[] bassOnset, float[] novelty, Section[] sections
    ) {
        if (n < 150) return new Cue[0];
        float[] smEnergy = smoothBox(energy, n, 25); // 1.0s smoothed loudness
        Cue[] buf = new Cue[32];
        int count = 0;

        // 1. Section-boundary Drops & Breakdowns.
        for (int i = 1; i < sections.length && count < buf.length - 1; i++) {
            Section prev = sections[i - 1];
            Section cur = sections[i];
            int f = clampInt(cur.startMs / HOP_MS, 0, n - 1);
            if (cur.kind == SECTION_CHORUS && (prev.kind != SECTION_CHORUS || cur.energy - prev.energy > 0.12f)) {
                // Snap drop landing to strongest nearby bass onset within [-300ms, +600ms].
                int bestF = f;
                float bestHit = bassOnset[f];
                int lo = Math.max(0, f - 15);
                int hi = Math.min(n - 1, f + 30);
                for (int k = lo; k <= hi; k++) {
                    if (bassOnset[k] > bestHit) { bestHit = bassOnset[k]; bestF = k; }
                }
                Cue c = new Cue();
                c.timeMs = bestF * HOP_MS;
                c.intensity = toByte(clamp01(cur.peakEnergy * 0.65f + bestHit * 0.35f));
                int buildMs = prev.kind == SECTION_BUILD ? (cur.startMs - prev.startMs) : Math.min(6000, cur.startMs - prev.startMs);
                c.buildupDecisec = clampInt(buildMs / 100, 10, 255);
                c.kind = CUE_DROP;
                buf[count++] = c;
            } else if (cur.kind == SECTION_BREAK && prev.energy - cur.energy > 0.22f) {
                Cue c = new Cue();
                c.timeMs = cur.startMs;
                c.intensity = toByte(clamp01((prev.energy - cur.energy) * 1.5f));
                c.buildupDecisec = 15;
                c.kind = CUE_BREAKDOWN;
                buf[count++] = c;
            }
        }

        // 2. Global Climax peak (if not already right on top of a Drop).
        int peakF = 0;
        for (int i = 1; i < n; i++) {
            if (smEnergy[i] > smEnergy[peakF]) peakF = i;
        }
        int peakMs = peakF * HOP_MS;
        boolean nearExisting = false;
        for (int i = 0; i < count; i++) {
            if (Math.abs(buf[i].timeMs - peakMs) < 4000) { nearExisting = true; break; }
        }
        if (!nearExisting && smEnergy[peakF] > 0.65f && count < buf.length) {
            Cue c = new Cue();
            c.timeMs = peakMs;
            c.intensity = toByte(clamp01(smEnergy[peakF]));
            c.buildupDecisec = 40;
            c.kind = CUE_CLIMAX;
            buf[count++] = c;
        }

        Cue[] result = Arrays.copyOf(buf, count);
        Arrays.sort(result, (a, b) -> Integer.compare(a.timeMs, b.timeMs));
        return result;
    }

    private static float[] smoothBox(float[] src, int n, int halfWin) {
        float[] out = new float[n];
        double[] pref = new double[n + 1];
        for (int i = 0; i < n; i++) pref[i + 1] = pref[i] + src[i];
        for (int i = 0; i < n; i++) {
            int a = Math.max(0, i - halfWin);
            int b = Math.min(n, i + halfWin + 1);
            out[i] = (float) ((pref[b] - pref[a]) / Math.max(1, b - a));
        }
        return out;
    }

    private static byte[] serializeEmpty() {
        ByteBuffer bb = ByteBuffer.allocate(HEADER_BYTES).order(ByteOrder.LITTLE_ENDIAN);
        bb.putInt(MAGIC);
        bb.putShort((short) VERSION);
        bb.putShort((short) FRAME_STRIDE);
        bb.putInt(0);
        bb.putInt(HOP_MS);
        bb.putInt(0);
        bb.putFloat(0f);
        bb.putFloat(0f);
        bb.putFloat(0f);
        bb.putShort((short) 0);
        bb.putShort((short) 0);
        bb.putShort((short) 0);
        bb.putShort((short) 0);
        return bb.array();
    }

    private static byte[] serialize(
        int durationMs, int frameCount,
        BeatResult beats, Section[] sections, Cue[] cues,
        float[] bass, float[] lowMid, float[] mid, float[] high,
        float[] energy, float[] onset, float[] bassOnset,
        float[] melody, float[] vocal, float[] novelty, float[] crisp, byte[] flags,
        float[] snare, float[] hiHat, float[] chordChange, float[] chordHue
    ) {
        int totalBytes = HEADER_BYTES
            + frameCount * FRAME_STRIDE
            + beats.count * 8
            + sections.length * 16
            + cues.length * 8;
        ByteBuffer bb = ByteBuffer.allocate(totalBytes).order(ByteOrder.LITTLE_ENDIAN);

        // Header (40 bytes).
        bb.putInt(MAGIC);
        bb.putShort((short) VERSION);
        bb.putShort((short) FRAME_STRIDE);
        bb.putInt(durationMs);
        bb.putInt(HOP_MS);
        bb.putInt(frameCount);
        bb.putFloat(beats.bpm);
        bb.putFloat(beats.phaseMs);
        bb.putFloat(beats.confidence);
        bb.putShort((short) beats.count);
        bb.putShort((short) sections.length);
        bb.putShort((short) cues.length);
        bb.putShort((short) 0);

        // Frames (frameCount * 16 bytes: ABMS v2).
        for (int i = 0; i < frameCount; i++) {
            bb.put((byte) toByte(bass[i]));
            bb.put((byte) toByte(lowMid[i]));
            bb.put((byte) toByte(mid[i]));
            bb.put((byte) toByte(high[i]));
            bb.put((byte) toByte(energy[i]));
            bb.put((byte) toByte(onset[i]));
            bb.put((byte) toByte(bassOnset[i]));
            bb.put((byte) toByte(melody[i]));
            bb.put((byte) toByte(vocal[i]));
            bb.put((byte) toByte(novelty[i]));
            bb.put((byte) toByte(crisp[i]));
            bb.put(flags[i]);
            bb.put((byte) toByte(snare[i]));
            bb.put((byte) toByte(hiHat[i]));
            bb.put((byte) toByte(chordChange[i]));
            bb.put((byte) toByte(chordHue[i]));
        }

        // Beats (beatCount * 8 bytes).
        for (int i = 0; i < beats.count; i++) {
            bb.putInt(beats.timeMs[i]);
            bb.put((byte) beats.strength[i]);
            bb.put((byte) beats.indexInBar[i]);
            bb.put((byte) beats.kind[i]);
            bb.put((byte) 0);
        }

        // Sections (sectionCount * 16 bytes).
        for (Section s : sections) {
            bb.putInt(s.startMs);
            bb.putInt(s.endMs);
            bb.put((byte) s.kind);
            bb.put((byte) toByte(s.energy));
            bb.put((byte) toByte(s.peakEnergy));
            bb.put((byte) toByte(s.dynamics));
            bb.putFloat(s.centroid);
        }

        // Cues (cueCount * 8 bytes).
        for (Cue c : cues) {
            bb.putInt(c.timeMs);
            bb.put((byte) c.intensity);
            bb.put((byte) c.buildupDecisec);
            bb.put((byte) c.kind);
            bb.put((byte) 0);
        }

        return bb.array();
    }

    private static float clamp01(float v) {
        if (!Float.isFinite(v) || v < 0f) return 0f;
        return v > 1f ? 1f : v;
    }

    private static int toByte(float v) {
        int b = Math.round(clamp01(v) * 255f);
        return b < 0 ? 0 : Math.min(255, b);
    }

    private static int clampInt(int v, int lo, int hi) {
        return v < lo ? lo : Math.min(hi, v);
    }
}
