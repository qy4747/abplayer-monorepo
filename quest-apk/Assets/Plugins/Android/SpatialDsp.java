package com.abplayer.xr;

/**
 * Binaural renderer for stereo (2ch) and discrete surround (5.1 6ch / 7.1 8ch) programme, cheap
 * enough to run inside the Media3 audio processor chain. Stereo splits into mid (centre dialogue)
 * and side (left/right pair) so centred speech never combs against itself; 5.1/7.1 places each
 * discrete speaker on its canonical ITU-R BS.775 / Dolby 7.1 virtual layout reconstructed from
 * the head-tracked screen pose, with non-directional LFE. Each directional source is rendered in
 * the listener's head frame (x right, y up, z forward) through a spherical-head model: Woodworth
 * interaural delay plus the Brown/Duda head-shadow shelf and rear pinna dulling.
 * Also supports an independent slewed environment reverb override (wet level, crossed-feedback
 * decay, damping cutoff, room size scale) so immersive scenes can supply space-matched acoustics
 * without disturbing the user's EQ/dynamics preset.
 * No Android or Media3 types are used, so the same class runs in JVM tests.
 */
final class SpatialDsp {
    static final int MODE_OFF = 0, MODE_SPATIAL = 1, MODE_ANCHORED = 2;
    static final int CHANNELS_MONO = 1, CHANNELS_STEREO = 2, CHANNELS_5_1 = 6, CHANNELS_7_1 = 8;
    // Canonical Android AudioFormat / Media3 / FFmpeg WAVEFORMATEXTENSIBLE channel order
    // (matches Media3 DefaultAudioSink / Util.getAudioTrackChannelConfig for 6ch and 8ch PCM):
    //   5.1 (6ch): FL, FR, FC, LFE, BL(Ls), BR(Rs)
    //   7.1 (8ch): FL, FR, FC, LFE, BL(Lb), BR(Rb), SL(Ls), SR(Rs)
    static final int CH_FL = 0, CH_FR = 1, CH_FC = 2, CH_LFE = 3, CH_BL = 4, CH_BR = 5, CH_SL = 6, CH_SR = 7;

    static boolean supportsChannelCount(int channels) {
        return channels == CHANNELS_MONO || channels == CHANNELS_STEREO
            || channels == CHANNELS_5_1 || channels == CHANNELS_7_1;
    }

    /** Time constant of the direction glide. Callers add it to the latency they ask to be predicted. */
    static final float AIM_SECONDS = 0.008f;

    static final class Preset {
        final String name;
        final float[] values;
        Preset(String name, float centreDb, float sideDb, float lowDb, float highDb, float presenceDb,
                float roomDb, float thresholdDb, float ratio, float makeupDb) {
            this(name, centreDb, sideDb, lowDb, highDb, presenceDb, roomDb, thresholdDb, ratio, makeupDb, 0f, 5000f, 1f);
        }
        Preset(String name, float centreDb, float sideDb, float lowDb, float highDb, float presenceDb,
                float roomDb, float thresholdDb, float ratio, float makeupDb,
                float roomDecay, float roomDampHz, float roomSize) {
            this.name = name;
            values = new float[] {
                centreDb, sideDb, lowDb, highDb, presenceDb, gain(roomDb), thresholdDb, ratio, makeupDb,
                clamp(roomDecay, 0f, MAX_ROOM_DECAY), clamp(roomDampHz, MIN_ROOM_DAMP_HZ, MAX_ROOM_DAMP_HZ),
                clamp(roomSize, MIN_ROOM_SIZE, MAX_ROOM_SIZE)
            };
        }
    }
    private static final int CENTRE = 0, SIDE = 1, LOW = 2, HIGH = 3, PRESENCE = 4, ROOM = 5,
        THRESHOLD = 6, RATIO = 7, MAKEUP = 8, ROOM_DECAY = 9, ROOM_DAMP = 10, ROOM_SIZE = 11, PARAMS = 12;

    private static final float MIN_ROOM_DB = -60f, MAX_ROOM_DB = 0f;
    private static final float MAX_ROOM_DECAY = 0.75f, ROOM_FB_MAX = 0.88f;
    private static final float MIN_ROOM_DAMP_HZ = 800f, MAX_ROOM_DAMP_HZ = 12000f;
    private static final float MIN_ROOM_SIZE = 0.5f, MAX_ROOM_SIZE = 2.5f;

    /** Index 0 must stay neutral: with the renderer off it is passed through bit for bit. */
    static final Preset[] PRESETS = {
        new Preset("Standard", 0f, 0f, 0f, 0f, 0f, -22f, 0f, 1f, 0f),
        new Preset("Cinema", 0f, 1f, 3.5f, 1.5f, 1f, -16f, 0f, 1f, 0f),
        new Preset("Dialogue", 2f, -2.5f, -1.5f, 0f, 4.5f, -26f, 0f, 1f, 0f),
        new Preset("Night", 1f, -1f, -4f, 0f, 3f, -26f, -22f, 3f, 5f),
        new Preset("Music", 0f, 1.5f, 1.5f, 1f, 0f, -22f, 0f, 1f, 0f),
    };

    /** Centre, left and right sources of a stage straight ahead, speakers 30 degrees either side. */
    private static final float[] FRONT = {0f, 0f, 1f, -0.5f, 0f, 0.8660254f, 0.5f, 0f, 0.8660254f};

    /** Written by the Unity thread, read by every Media3 playback thread. */
    static final class Control {
        private int mode = MODE_OFF, preset;
        private final float[] dirs = FRONT.clone();
        private final float[] spin = new float[3];
        private long poseNanos;
        private boolean posed;
        private float latency;
        private boolean envReverb;
        private float envRoomGain = gain(-22f), envDecay, envDampHz = 5000f, envSize = 1f;

        synchronized void setMode(int value) { mode = Math.max(MODE_OFF, Math.min(MODE_ANCHORED, value)); }
        synchronized int mode() { return mode; }
        synchronized void setPreset(int value) { preset = Math.max(0, Math.min(PRESETS.length - 1, value)); }
        synchronized int preset() { return preset; }
        /** Seconds between rendering a sample and hearing it; anchored directions are predicted this far ahead. */
        synchronized void setLatency(float seconds) { latency = Math.max(0f, seconds); }
        synchronized float latency() { return latency; }

        /**
         * Overrides the spatial room acoustics independently of the user's EQ/dynamics preset so
         * immersive scenes (e.g. cavern, lakeside, cloud sea) can shape reflections and tail smoothly.
         */
        synchronized void setEnvironmentReverb(float roomDb, float decay, float dampHz, float size) {
            if (!Float.isFinite(roomDb) || !Float.isFinite(decay) || !Float.isFinite(dampHz) || !Float.isFinite(size)) return;
            envRoomGain = gain(clamp(roomDb, MIN_ROOM_DB, MAX_ROOM_DB));
            envDecay = clamp(decay, 0f, MAX_ROOM_DECAY);
            envDampHz = clamp(dampHz, MIN_ROOM_DAMP_HZ, MAX_ROOM_DAMP_HZ);
            envSize = clamp(size, MIN_ROOM_SIZE, MAX_ROOM_SIZE);
            envReverb = true;
        }

        synchronized void clearEnvironmentReverb() { envReverb = false; }
        synchronized boolean hasEnvironmentReverb() { return envReverb; }

        /**
         * Directions of the centre, left and right sources in the head frame, sampled at {@code nanos}
         * on the System.nanoTime clock. A direction then moves as d' = spin x d (radians per second).
         */
        synchronized void setPose(float cx, float cy, float cz, float lx, float ly, float lz, float rx, float ry, float rz,
                float sx, float sy, float sz, long nanos) {
            float c = (float) Math.sqrt(cx * cx + cy * cy + cz * cz), l = (float) Math.sqrt(lx * lx + ly * ly + lz * lz),
                r = (float) Math.sqrt(rx * rx + ry * ry + rz * rz);
            // Rejects NaN as well: every comparison with NaN is false.
            if (!(c > 1e-6f && l > 1e-6f && r > 1e-6f) || !(Math.abs(sx) + Math.abs(sy) + Math.abs(sz) < 1e3f)) return;
            dirs[0] = cx / c; dirs[1] = cy / c; dirs[2] = cz / c;
            dirs[3] = lx / l; dirs[4] = ly / l; dirs[5] = lz / l;
            dirs[6] = rx / r; dirs[7] = ry / r; dirs[8] = rz / r;
            spin[0] = sx; spin[1] = sy; spin[2] = sz;
            poseNanos = nanos; posed = true;
        }

        private synchronized void read(SpatialDsp into) {
            into.mode = mode; into.preset = preset; into.latency = latency; into.posed = posed; into.poseNanos = poseNanos;
            into.envReverb = envReverb;
            into.envRoomGain = envRoomGain; into.envDecay = envDecay; into.envDampHz = envDampHz; into.envSize = envSize;
            System.arraycopy(dirs, 0, into.poseDirs, 0, 9);
            System.arraycopy(spin, 0, into.poseSpin, 0, 3);
        }
    }

    private static final int BLOCK = 32, MAX_SOURCES = 7;
    private static final double HEAD_RADIUS = 0.0875, SOUND_SPEED = 343.0;
    // Brown/Duda give the shelf 1.05 + 0.95 cos(1.2 * incidence). Dividing by its value for a source
    // straight ahead keeps frontal dialogue as bright as the unprocessed track.
    private static final double SHADOW_FRONT = 1.05 + 0.95 * Math.cos(0.6 * Math.PI), SHADOW_MAX = 2.25;
    private static final float REAR_CUT = 0.6f;
    // An opposed speaker pair delivers the side signal about 3 dB hotter than the mid's single source.
    private static final float SIDE_TRIM = 0.70710678f;
    // Low-frequency uncorrelated power-matched surround downmix & binaural feed weights
    // (broadband loudness can rise slightly due to head-shadow high-shelf gain and room reverb).
    private static final float INV_SQRT2 = 0.70710678f;
    private static final float LFE_GAIN = 0.5f;
    private static final float SURROUND_BINAURAL_GAIN = 0.5f;
    // ITU-R BS.775-3 5.1 surround (±110 deg) and Dolby / ITU-R BS.2051 7.1 back surround (±135 deg); 7.1 sides sit at ±90 deg.
    private static final float SIN_51_SURROUND = 0.93969262f, COS_51_SURROUND = -0.34202014f;
    private static final float SIN_71_BACK = 0.70710678f, COS_71_BACK = -0.70710678f;
    private static final double REAR_HZ = 3000, LOW_HZ = 110, HIGH_HZ = 6500, PRESENCE_HZ = 2800, PRESENCE_Q = 0.9;
    private static final double FADE_SECONDS = 0.04, SWITCH_FADE_SECONDS = 0.002, MAX_AHEAD = 0.25;
    private static final float SLEW = 0.012f, CEILING = 0.98f;
    /** Shortest delay-line read; the Lagrange interpolator needs one sample either side. */
    private static final float BASE = 2f;
    private static final float[] ROOM_MS = {9.7f, 17.3f, 26.9f, 10.9f, 15.7f, 28.3f};
    private static final float ROOM_NEAR = 0.5f, ROOM_MID = -0.38f, ROOM_FAR = 0.3f;

    private final Control control;
    private final double sampleRate, nanosPerFrame;

    private int mode, preset;
    private final float[] poseDirs = new float[9], poseSpin = new float[3];
    private long poseNanos;
    private boolean posed;
    private float latency;
    private boolean envReverb;
    private float envRoomGain, envDecay, envDampHz, envSize;

    private final float[] live = PRESETS[0].values.clone();
    private final float[] target = PRESETS[0].values.clone();
    private final Biquad low = new Biquad(), high = new Biquad(), presence = new Biquad();
    // Centre, side, room, make-up, compressor threshold/slope, room feedback, room damp, room size all ramp per sample:
    // a stepped gain or tap jump is heard as zipper noise or clicks.
    private final float[] gains = new float[9], gainStep = new float[9];
    private boolean dynamics;

    private final float[][] lines;
    private final int mask;
    private int head;
    private final float itdScale, shadowDc, shadowHf, shadowPole, rearBlend, aimBlend, fadeStep;
    private final float[] delay = new float[2 * MAX_SOURCES], delayStep = new float[2 * MAX_SOURCES];
    private final float[] alpha = new float[2 * MAX_SOURCES], alphaStep = new float[2 * MAX_SOURCES];
    private final float[] shadowIn = new float[2 * MAX_SOURCES], shadowOut = new float[2 * MAX_SOURCES];
    private final float[] rear = new float[MAX_SOURCES], rearStep = new float[MAX_SOURCES], rearLow = new float[MAX_SOURCES];
    private final float[] frontAim = new float[9];
    private final float[] dir = new float[3 * MAX_SOURCES], aim = new float[3 * MAX_SOURCES];
    private boolean aimed;
    private float wet, wetStep;
    private int activeChannels = CHANNELS_STEREO, activeSources = 3;
    private boolean hasRendered;
    private float lastOutL, lastOutR;
    private float switchHoldL, switchHoldR;
    private int switchFadeRem, switchFadeTotal;

    private final float[] roomLeft, roomRight;
    private final int roomMask;
    private final float[] roomBaseTap = new float[6];
    private int roomHead;
    private float roomLowLeft, roomLowRight, roomTailLeft, roomTailRight;

    private final float attack, release, limiterRelease;
    private float envelope, hold;

    private boolean fresh = true, idle = true, rendering;
    private int pending;

    SpatialDsp(int sampleRate, Control control) {
        this.control = control;
        this.sampleRate = sampleRate;
        nanosPerFrame = 1e9 / sampleRate;
        itdScale = (float) (HEAD_RADIUS / SOUND_SPEED * sampleRate);
        int size = Integer.highestOneBit((int) (itdScale * (0.5 * Math.PI + 1.0) + BASE) + 4) << 1;
        lines = new float[MAX_SOURCES][size];
        mask = size - 1;
        double corner = 2.0 * SOUND_SPEED / HEAD_RADIUS, twice = 2.0 * sampleRate;
        shadowDc = (float) (corner / (corner + twice));
        shadowHf = (float) (twice / (corner + twice));
        shadowPole = shadowDc - shadowHf;
        rearBlend = onePole(REAR_HZ);
        aimBlend = (float) (1.0 - Math.exp(-BLOCK / (sampleRate * AIM_SECONDS)));
        fadeStep = (float) (1.0 / (FADE_SECONDS * sampleRate));
        attack = (float) (1.0 - Math.exp(-1.0 / (0.008 * sampleRate)));
        release = (float) (1.0 - Math.exp(-1.0 / (0.2 * sampleRate)));
        limiterRelease = (float) (1.0 - Math.exp(-1.0 / (0.08 * sampleRate)));
        int longest = 0;
        for (int i = 0; i < 6; i++) {
            float baseTap = Math.round(ROOM_MS[i] * 0.001f * sampleRate);
            roomBaseTap[i] = baseTap;
            longest = Math.max(longest, (int) Math.ceil(baseTap * MAX_ROOM_SIZE) + 2);
        }
        int roomSize = Integer.highestOneBit(longest + 2) << 1;
        roomLeft = new float[roomSize];
        roomRight = new float[roomSize];
        roomMask = roomSize - 1;
        derive();
        hush();
    }

    /**
     * Renders {@code frames} interleaved stereo frames. {@code playNanos} is the System.nanoTime at
     * which the first frame was handed over, before the output latency held in {@link Control}.
     * Returns false when nothing was altered, so the caller can forward its original samples.
     */
    boolean process(float[] in, float[] out, int frames, long playNanos) {
        return process(in, out, frames, CHANNELS_STEREO, playNanos);
    }

    /**
     * Renders {@code frames} interleaved PCM frames with {@code channels} channels (2, 6 for 5.1,
     * or 8 for 7.1) into stereo {@code out} (2 floats per frame). Returns false only for untouched
     * stereo bypass (MODE_OFF + Standard); surround inputs always render into {@code out} and return true.
     */
    boolean process(float[] in, float[] out, int frames, int channels, long playNanos) {
        if (frames <= 0) return false;
        if (channels != CHANNELS_STEREO && channels != CHANNELS_5_1 && channels != CHANNELS_7_1) {
            throw new IllegalArgumentException("Unsupported SpatialDsp channel count: " + channels);
        }
        if (channels != activeChannels) {
            if (hasRendered && switchFadeRem == 0) {
                armChannelSwitchBridge();
            }
            clearSignal();
            activeChannels = channels;
            activeSources = channels == CHANNELS_7_1 ? 7 : channels == CHANNELS_5_1 ? 5 : 3;
            pending = 0;
            fresh = true;
            idle = true;
        }
        boolean altered = false;
        for (int done = 0; done < frames; ) {
            if (pending == 0) {
                rendering = prepare(playNanos + (long) (done * nanosPerFrame));
                pending = BLOCK;
            }
            int count = Math.min(pending, frames - done);
            if (channels == CHANNELS_STEREO) {
                if (rendering) {
                    render(in, out, done, count);
                    applySwitchBridge(out, done, count);
                    altered = true;
                } else {
                    switchFadeRem = 0;
                    System.arraycopy(in, 2 * done, out, 2 * done, 2 * count);
                    int tail = 2 * (done + count - 1);
                    lastOutL = out[tail];
                    lastOutR = out[tail + 1];
                    hasRendered = true;
                }
            } else {
                renderSurround(in, out, done, count, channels);
                applySwitchBridge(out, done, count);
                altered = true;
            }
            done += count;
            pending -= count;
        }
        return altered;
    }

    /** Drops audio history after a seek. Mode, preset and direction carry on without a fade. */
    void flush() {
        clearSignal();
        lastOutL = lastOutR = 0f;
        switchHoldL = switchHoldR = 0f;
        switchFadeRem = 0;
        hasRendered = false;
        pending = 0;
    }

    /**
     * Drops audio history for a mid-stream channel-layout change (e.g. 5.1 <-> 7.1) while arming
     * a short de-click crossfade from the previous emitted stereo sample across the delay-line warmup.
     */
    void flushForChannelSwitch() {
        if (hasRendered) {
            armChannelSwitchBridge();
        }
        clearSignal();
        pending = 0;
    }

    /**
     * Clears transient DSP history on a redundant Media3 flush (e.g. DefaultAudioSink timestamp
     * discontinuity flush after a channel-count reconfiguration) without erasing the armed switch bridge.
     */
    void flushPreservingChannelSwitchBridge() {
        clearSignal();
        pending = 0;
    }

    /** Transfers the previous emitted stereo sample across a sample-rate + channel-count track switch. */
    void inheritSwitchBridge(SpatialDsp previous) {
        if (previous != null && (previous.hasRendered || previous.switchFadeRem > 0)) {
            lastOutL = previous.switchFadeRem > 0 ? previous.switchHoldL : previous.lastOutL;
            lastOutR = previous.switchFadeRem > 0 ? previous.switchHoldR : previous.lastOutR;
            hasRendered = true;
            armChannelSwitchBridge();
        }
    }

    private void armChannelSwitchBridge() {
        if (control.mode() == MODE_OFF && wet == 0f) {
            switchFadeRem = 0;
            return;
        }
        switchHoldL = lastOutL;
        switchHoldR = lastOutR;
        switchFadeTotal = Math.max(1, (int) Math.round(SWITCH_FADE_SECONDS * sampleRate));
        switchFadeRem = switchFadeTotal;
    }

    private void applySwitchBridge(float[] out, int offset, int count) {
        if (switchFadeRem > 0) {
            int limit = Math.min(count, switchFadeRem);
            for (int k = 0; k < limit; k++) {
                int idx = 2 * (offset + k);
                int done = switchFadeTotal - switchFadeRem + 1;
                float t = (float) done / (switchFadeTotal + 1f);
                float inv = 1f - t;
                out[idx] = switchHoldL * inv + out[idx] * t;
                out[idx + 1] = switchHoldR * inv + out[idx + 1] * t;
                switchFadeRem--;
            }
        }
        int tail = 2 * (offset + count - 1);
        lastOutL = out[tail];
        lastOutR = out[tail + 1];
        hasRendered = true;
    }

    private void fillTarget() {
        System.arraycopy(PRESETS[preset].values, 0, target, 0, PARAMS);
        if (envReverb) {
            target[ROOM] = envRoomGain;
            target[ROOM_DECAY] = envDecay;
            target[ROOM_DAMP] = envDampHz;
            target[ROOM_SIZE] = envSize;
        }
    }

    private boolean eqNeutral() {
        if (preset != 0) return false;
        float[] neutral = PRESETS[0].values;
        for (int i = 0; i < ROOM; i++) if (Math.abs(live[i] - neutral[i]) >= 1e-3f) return false;
        for (int i = THRESHOLD; i <= MAKEUP; i++) if (Math.abs(live[i] - neutral[i]) >= 1e-3f) return false;
        return true;
    }

    private boolean atTarget() {
        for (int i = 0; i < PARAMS; i++) if (Math.abs(target[i] - live[i]) >= 1e-3f) return false;
        return true;
    }

    private boolean prepare(long playNanos) {
        control.read(this);
        fillTarget();
        boolean spatial = mode != MODE_OFF;
        if (fresh) {
            fresh = false;
            System.arraycopy(target, 0, live, 0, PARAMS);
            derive();
            hush();
            wet = spatial ? 1f : 0f;
        }
        if (activeChannels == CHANNELS_STEREO && !spatial && wet == 0f && eqNeutral()) {
            if (!idle) clearSignal();
            if (!atTarget()) {
                live[ROOM] = target[ROOM];
                live[ROOM_DECAY] = target[ROOM_DECAY];
                live[ROOM_DAMP] = target[ROOM_DAMP];
                live[ROOM_SIZE] = target[ROOM_SIZE];
                derive();
                hush();
            }
            idle = true;
            return false;
        }
        idle = false;
        if (!atTarget()) slew();
        else java.util.Arrays.fill(gainStep, 0f);
        wetStep = spatial ? fadeStep : -fadeStep;
        if (spatial || wet > 0f) aim(playNanos);
        else if (aimed) clearSpatial();
        return true;
    }

    private void slew() {
        for (int i = 0; i < PARAMS; i++) {
            float gap = target[i] - live[i];
            if (Math.abs(gap) < 1e-3f) {
                live[i] = target[i];
            } else {
                live[i] += gap * SLEW;
            }
        }
        derive();
    }

    /** Lands the ramped gains and filter coefficients on their targets at once. */
    private void hush() {
        for (int i = 0; i < gains.length; i++) gains[i] += gainStep[i] * BLOCK;
        java.util.Arrays.fill(gainStep, 0f);
        low.hush();
        high.hush();
        presence.hush();
    }

    private void derive() {
        gainStep[0] = (gain(live[CENTRE]) - gains[0]) / BLOCK;
        gainStep[1] = (gain(live[SIDE]) - gains[1]) / BLOCK;
        gainStep[2] = (live[ROOM] - gains[2]) / BLOCK;
        gainStep[3] = (gain(live[MAKEUP]) - gains[3]) / BLOCK;
        gainStep[4] = (gain(live[THRESHOLD]) - gains[4]) / BLOCK;
        gainStep[5] = (1f / live[RATIO] - 1f - gains[5]) / BLOCK;
        gainStep[6] = (live[ROOM_DECAY] * ROOM_FB_MAX - gains[6]) / BLOCK;
        gainStep[7] = (onePole(live[ROOM_DAMP]) - gains[7]) / BLOCK;
        gainStep[8] = (live[ROOM_SIZE] - gains[8]) / BLOCK;
        low.shelf(false, LOW_HZ, live[LOW], sampleRate);
        high.shelf(true, HIGH_HZ, live[HIGH], sampleRate);
        presence.peak(PRESENCE_HZ, PRESENCE_Q, live[PRESENCE], sampleRate);
        dynamics = live[RATIO] > 1.001f || Math.abs(live[MAKEUP]) > 0.01f;
    }

    /** Rotates three unit vectors by {@code spin * seconds} with Rodrigues' formula. */
    static void turn(float[] from, float[] spin, double seconds, float[] to) {
        double x = spin[0], y = spin[1], z = spin[2], rate = Math.sqrt(x * x + y * y + z * z), angle = rate * seconds;
        if (!(angle > 1e-6)) {
            System.arraycopy(from, 0, to, 0, 9);
            return;
        }
        x /= rate; y /= rate; z /= rate;
        double cos = Math.cos(angle), sin = Math.sin(angle);
        for (int i = 0; i < 9; i += 3) {
            double vx = from[i], vy = from[i + 1], vz = from[i + 2], along = (x * vx + y * vy + z * vz) * (1.0 - cos);
            to[i] = (float) (vx * cos + (y * vz - z * vy) * sin + x * along);
            to[i + 1] = (float) (vy * cos + (z * vx - x * vz) * sin + y * along);
            to[i + 2] = (float) (vz * cos + (x * vy - y * vx) * sin + z * along);
        }
    }

    /**
     * Builds head-frame unit directions for 5.1 (5 speakers: FC, FL, FR, BL, BR) or 7.1
     * (7 speakers: FC, FL, FR, BL, BR, SL, SR) from the predicted front-stage screen vectors
     * (C, L, R). Orthonormalizes the virtual room horizontal plane so surround speakers stay
     * rigidly anchored to the virtual theater as the listener rotates their head in 3-DOF.
     */
    static void buildSurroundDirections(float[] frontDirs, int channels, float[] outDirs) {
        float fx = frontDirs[0], fy = frontDirs[1], fz = frontDirs[2];
        float fLen = (float) Math.sqrt(fx * fx + fy * fy + fz * fz);
        if (fLen > 1e-6f) {
            fx /= fLen; fy /= fLen; fz /= fLen;
        } else {
            fx = 0f; fy = 0f; fz = 1f;
        }
        outDirs[0] = fx; outDirs[1] = fy; outDirs[2] = fz;

        float rx = frontDirs[6] - frontDirs[3], ry = frontDirs[7] - frontDirs[4], rz = frontDirs[8] - frontDirs[5];
        float dot = rx * fx + ry * fy + rz * fz;
        rx -= dot * fx; ry -= dot * fy; rz -= dot * fz;
        float rLen = (float) Math.sqrt(rx * rx + ry * ry + rz * rz);
        boolean validSpread = rLen > 1e-4f;
        if (validSpread) {
            rx /= rLen; ry /= rLen; rz /= rLen;
        } else {
            // Degenerate screen edges: derive room right from world-up x forward = (fz, 0, -fx).
            float hLen = (float) Math.sqrt(fz * fz + fx * fx);
            if (hLen > 1e-4f) {
                rx = fz / hLen; ry = 0f; rz = -fx / hLen;
            } else {
                rx = 1f; ry = 0f; rz = 0f;
            }
        }

        if (validSpread) {
            normalizeInto(frontDirs, 3, outDirs, 3, -0.5f * rx + 0.8660254f * fx, -0.5f * ry + 0.8660254f * fy, -0.5f * rz + 0.8660254f * fz);
            normalizeInto(frontDirs, 6, outDirs, 6, 0.5f * rx + 0.8660254f * fx, 0.5f * ry + 0.8660254f * fy, 0.5f * rz + 0.8660254f * fz);
        } else {
            outDirs[3] = -0.5f * rx + 0.8660254f * fx;
            outDirs[4] = -0.5f * ry + 0.8660254f * fy;
            outDirs[5] = -0.5f * rz + 0.8660254f * fz;
            outDirs[6] = 0.5f * rx + 0.8660254f * fx;
            outDirs[7] = 0.5f * ry + 0.8660254f * fy;
            outDirs[8] = 0.5f * rz + 0.8660254f * fz;
        }

        if (channels == CHANNELS_5_1) {
            // 5.1 Surround Left (-110 deg) and Surround Right (+110 deg).
            outDirs[9] = -SIN_51_SURROUND * rx + COS_51_SURROUND * fx;
            outDirs[10] = -SIN_51_SURROUND * ry + COS_51_SURROUND * fy;
            outDirs[11] = -SIN_51_SURROUND * rz + COS_51_SURROUND * fz;
            outDirs[12] = SIN_51_SURROUND * rx + COS_51_SURROUND * fx;
            outDirs[13] = SIN_51_SURROUND * ry + COS_51_SURROUND * fy;
            outDirs[14] = SIN_51_SURROUND * rz + COS_51_SURROUND * fz;
        } else if (channels == CHANNELS_7_1) {
            // 7.1 Back Left (-135 deg), Back Right (+135 deg), Side Left (-90 deg), Side Right (+90 deg).
            outDirs[9] = -SIN_71_BACK * rx + COS_71_BACK * fx;
            outDirs[10] = -SIN_71_BACK * ry + COS_71_BACK * fy;
            outDirs[11] = -SIN_71_BACK * rz + COS_71_BACK * fz;
            outDirs[12] = SIN_71_BACK * rx + COS_71_BACK * fx;
            outDirs[13] = SIN_71_BACK * ry + COS_71_BACK * fy;
            outDirs[14] = SIN_71_BACK * rz + COS_71_BACK * fz;
            outDirs[15] = -rx; outDirs[16] = -ry; outDirs[17] = -rz;
            outDirs[18] = rx; outDirs[19] = ry; outDirs[20] = rz;
        }
    }

    private static void normalizeInto(float[] src, int srcOff, float[] dst, int dstOff, float fbX, float fbY, float fbZ) {
        float x = src[srcOff], y = src[srcOff + 1], z = src[srcOff + 2];
        float len = (float) Math.sqrt(x * x + y * y + z * z);
        if (len > 1e-6f) {
            dst[dstOff] = x / len; dst[dstOff + 1] = y / len; dst[dstOff + 2] = z / len;
        } else {
            dst[dstOff] = fbX; dst[dstOff + 1] = fbY; dst[dstOff + 2] = fbZ;
        }
    }

    private void aim(long playNanos) {
        if (mode == MODE_ANCHORED && posed) {
            double ahead = (playNanos - poseNanos) * 1e-9 + latency;
            turn(poseDirs, poseSpin, Math.max(0.0, Math.min(MAX_AHEAD, ahead)), frontAim);
        } else {
            System.arraycopy(FRONT, 0, frontAim, 0, 9);
        }
        if (activeChannels == CHANNELS_STEREO) {
            System.arraycopy(frontAim, 0, aim, 0, 9);
        } else {
            buildSurroundDirections(frontAim, activeChannels, aim);
        }
        boolean snap = !aimed;
        aimed = true;
        for (int source = 0; source < activeSources; source++) {
            int at = 3 * source;
            if (snap) {
                dir[at] = aim[at]; dir[at + 1] = aim[at + 1]; dir[at + 2] = aim[at + 2];
            } else {
                float dx = dir[at], dy = dir[at + 1], dz = dir[at + 2];
                float ax = aim[at], ay = aim[at + 1], az = aim[at + 2];
                float dot = dx * ax + dy * ay + dz * az;
                if (dot < -0.99f) {
                    // Near-antipodal target: normalized linear blend shrinks along the same axis
                    // and re-normalizes back onto the old vector. Step along a horizontal great-circle arc.
                    float tx = dz, ty = 0f, tz = -dx;
                    float tLen = (float) Math.sqrt(tx * tx + tz * tz);
                    if (tLen > 1e-4f) {
                        tx /= tLen; tz /= tLen;
                    } else {
                        tx = 1f; ty = 0f; tz = 0f;
                    }
                    double theta = Math.acos(Math.max(-1.0, Math.min(1.0, dot))) * aimBlend;
                    float c = (float) Math.cos(theta), s = (float) Math.sin(theta);
                    float nx = dx * c + tx * s, ny = dy * c + ty * s, nz = dz * c + tz * s;
                    float nLen = (float) Math.sqrt(nx * nx + ny * ny + nz * nz);
                    dir[at] = nx / nLen; dir[at + 1] = ny / nLen; dir[at + 2] = nz / nLen;
                } else {
                    float x = dx + (ax - dx) * aimBlend, y = dy + (ay - dy) * aimBlend,
                        z = dz + (az - dz) * aimBlend, length = (float) Math.sqrt(x * x + y * y + z * z);
                    if (length > 1e-3f) {
                        dir[at] = x / length; dir[at + 1] = y / length; dir[at + 2] = z / length;
                    } else {
                        dir[at] = ax; dir[at + 1] = ay; dir[at + 2] = az;
                    }
                }
            }
            double side = Math.max(-1.0, Math.min(1.0, dir[at])), lateral = Math.asin(side);
            float itd = (float) (itdScale * (lateral + side));
            // Only the far ear is delayed, so every source reaches its near ear at the same instant.
            // Splitting the delay evenly would let a panned sound comb between the centre and side
            // sources and flip its level difference above 2 kHz.
            path(2 * source, BASE + Math.max(0f, itd), shadow(0.5 * Math.PI + lateral), snap);
            path(2 * source + 1, BASE + Math.max(0f, -itd), shadow(0.5 * Math.PI - lateral), snap);
            float behind = REAR_CUT * Math.max(0f, -dir[at + 2]);
            if (snap) rear[source] = behind;
            rearStep[source] = (behind - rear[source]) / BLOCK;
        }
    }

    private void path(int index, float delayTarget, float alphaTarget, boolean snap) {
        if (snap) {
            delay[index] = delayTarget;
            alpha[index] = alphaTarget;
        }
        delayStep[index] = (delayTarget - delay[index]) / BLOCK;
        alphaStep[index] = (alphaTarget - alpha[index]) / BLOCK;
    }

    /** High-frequency gain of the head-shadow shelf for a source {@code incidence} radians off the ear axis. */
    private static float shadow(double incidence) {
        return (float) Math.min(SHADOW_MAX, (1.05 + 0.95 * Math.cos(1.2 * incidence)) / SHADOW_FRONT);
    }

    private float readRoom(float[] buf, float tap) {
        int whole = (int) tap;
        float frac = tap - whole;
        int a = (roomHead - whole) & roomMask;
        if (frac == 0f) return buf[a];
        return buf[a] + frac * (buf[(a - 1) & roomMask] - buf[a]);
    }

    private void render(float[] in, float[] out, int offset, int count) {
        for (int i = offset, end = offset + count; i < end; i++) {
            float centreGain = gains[0] += gainStep[0], sideGain = gains[1] += gainStep[1], room = gains[2] += gainStep[2],
                makeup = gains[3] += gainStep[3], threshold = gains[4] += gainStep[4], slope = gains[5] += gainStep[5],
                roomFb = gains[6] += gainStep[6], roomAlpha = gains[7] += gainStep[7], roomScale = gains[8] += gainStep[8];
            low.advance();
            high.advance();
            presence.advance();
            float l = high.left(low.left(in[2 * i])), r = high.right(low.right(in[2 * i + 1]));
            float centre = presence.left(0.5f * (l + r)) * centreGain, side = 0.5f * (l - r) * sideGain;
            float yl = centre + side, yr = centre - side;
            if (wet > 0f || wetStep > 0f) {
                wet = Math.max(0f, Math.min(1f, wet + wetStep));
                head = (head + 1) & mask;
                feed(0, centre);
                feed(1, side * SIDE_TRIM);
                feed(2, -side * SIDE_TRIM);
                float bl = tap(0) + tap(2) + tap(4), br = tap(1) + tap(3) + tap(5);
                roomHead = (roomHead + 1) & roomMask;
                float t0 = roomBaseTap[0] * roomScale, t1 = roomBaseTap[1] * roomScale, t2 = roomBaseTap[2] * roomScale;
                float t3 = roomBaseTap[3] * roomScale, t4 = roomBaseTap[4] * roomScale, t5 = roomBaseTap[5] * roomScale;
                // Crossed single-tap damped feedback (loop gain <= 0.66 < 1 at all frequencies) gives natural 0.15-1.1s tails when decay > 0.
                if (roomFb > 0f) {
                    roomTailLeft += (readRoom(roomRight, t2) - roomTailLeft) * roomAlpha;
                    roomTailRight += (readRoom(roomLeft, t5) - roomTailRight) * roomAlpha;
                    roomLeft[roomHead] = l + roomFb * roomTailLeft;
                    roomRight[roomHead] = r + roomFb * roomTailRight;
                } else {
                    roomTailLeft = roomTailRight = 0f;
                    roomLeft[roomHead] = l;
                    roomRight[roomHead] = r;
                }
                float echo = ROOM_NEAR * readRoom(roomLeft, t0)
                    + ROOM_MID * 0.5f * (readRoom(roomLeft, t1) + readRoom(roomRight, t1))
                    + ROOM_FAR * readRoom(roomRight, t2);
                roomLowLeft += (echo - roomLowLeft) * roomAlpha;
                echo = ROOM_NEAR * readRoom(roomRight, t3)
                    + ROOM_MID * 0.5f * (readRoom(roomLeft, t4) + readRoom(roomRight, t4))
                    + ROOM_FAR * readRoom(roomLeft, t5);
                roomLowRight += (echo - roomLowRight) * roomAlpha;
                yl += wet * (bl + room * roomLowLeft - yl);
                yr += wet * (br + room * roomLowRight - yr);
            }
            if (dynamics) {
                float peak = Math.max(Math.abs(yl), Math.abs(yr));
                envelope += (peak - envelope) * (peak > envelope ? attack : release);
                float level = makeup;
                if (envelope > threshold) level *= (float) Math.exp(slope * Math.log(envelope / threshold));
                yl *= level;
                yr *= level;
            }
            float peak = Math.max(Math.abs(yl), Math.abs(yr));
            if (peak > hold) hold = peak;
            else hold += (peak - hold) * limiterRelease;
            if (hold > CEILING) {
                float level = CEILING / hold;
                yl *= level;
                yr *= level;
            }
            out[2 * i] = yl;
            out[2 * i + 1] = yr;
        }
        // Recursive states that decay towards zero would otherwise linger as denormals.
        for (int i = 0; i < 6; i++) shadowOut[i] = quiet(shadowOut[i]);
        for (int i = 0; i < 3; i++) rearLow[i] = quiet(rearLow[i]);
        roomLowLeft = quiet(roomLowLeft);
        roomLowRight = quiet(roomLowRight);
        roomTailLeft = quiet(roomTailLeft);
        roomTailRight = quiet(roomTailRight);
        envelope = quiet(envelope);
        hold = quiet(hold);
        low.quiet();
        high.quiet();
        presence.quiet();
    }

    /** Renders 5.1 (6ch) or 7.1 (8ch) interleaved surround frames into binaural or downmixed stereo. */
    private void renderSurround(float[] in, float[] out, int offset, int count, int channels) {
        boolean is71 = channels == CHANNELS_7_1;
        for (int i = offset, end = offset + count; i < end; i++) {
            float centreGain = gains[0] += gainStep[0], sideGain = gains[1] += gainStep[1], room = gains[2] += gainStep[2],
                makeup = gains[3] += gainStep[3], threshold = gains[4] += gainStep[4], slope = gains[5] += gainStep[5],
                roomFb = gains[6] += gainStep[6], roomAlpha = gains[7] += gainStep[7], roomScale = gains[8] += gainStep[8];
            low.advance();
            high.advance();
            presence.advance();

            int base = i * channels;
            float fl = in[base + CH_FL];
            float fr = in[base + CH_FR];
            float fc = presence.left(in[base + CH_FC]) * centreGain;
            float lfe = in[base + CH_LFE];
            float bl = in[base + CH_BL] * sideGain;
            float br = in[base + CH_BR] * sideGain;
            float sl = is71 ? in[base + CH_SL] * sideGain : 0f;
            float sr = is71 ? in[base + CH_SR] * sideGain : 0f;

            // Standard ITU-R BS.775-3 / ATSC stereo downmix (used in MODE_OFF and as crossfade/reverb reference).
            float common = INV_SQRT2 * fc + LFE_GAIN * lfe;
            float dryL = fl + common + INV_SQRT2 * (bl + sl);
            float dryR = fr + common + INV_SQRT2 * (br + sr);
            float yl = dryL, yr = dryR;

            if (wet > 0f || wetStep > 0f) {
                wet = Math.max(0f, Math.min(1f, wet + wetStep));
                head = (head + 1) & mask;
                feed(0, fc * INV_SQRT2);
                feed(1, fl * INV_SQRT2);
                feed(2, fr * INV_SQRT2);
                feed(3, bl * SURROUND_BINAURAL_GAIN);
                feed(4, br * SURROUND_BINAURAL_GAIN);
                float binauralL = tap(0) + tap(2) + tap(4) + tap(6) + tap(8) + LFE_GAIN * lfe;
                float binauralR = tap(1) + tap(3) + tap(5) + tap(7) + tap(9) + LFE_GAIN * lfe;
                if (is71) {
                    feed(5, sl * SURROUND_BINAURAL_GAIN);
                    feed(6, sr * SURROUND_BINAURAL_GAIN);
                    binauralL += tap(10) + tap(12);
                    binauralR += tap(11) + tap(13);
                }
                roomHead = (roomHead + 1) & roomMask;
                float t0 = roomBaseTap[0] * roomScale, t1 = roomBaseTap[1] * roomScale, t2 = roomBaseTap[2] * roomScale;
                float t3 = roomBaseTap[3] * roomScale, t4 = roomBaseTap[4] * roomScale, t5 = roomBaseTap[5] * roomScale;
                if (roomFb > 0f) {
                    roomTailLeft += (readRoom(roomRight, t2) - roomTailLeft) * roomAlpha;
                    roomTailRight += (readRoom(roomLeft, t5) - roomTailRight) * roomAlpha;
                    roomLeft[roomHead] = dryL + roomFb * roomTailLeft;
                    roomRight[roomHead] = dryR + roomFb * roomTailRight;
                } else {
                    roomTailLeft = roomTailRight = 0f;
                    roomLeft[roomHead] = dryL;
                    roomRight[roomHead] = dryR;
                }
                float echo = ROOM_NEAR * readRoom(roomLeft, t0)
                    + ROOM_MID * 0.5f * (readRoom(roomLeft, t1) + readRoom(roomRight, t1))
                    + ROOM_FAR * readRoom(roomRight, t2);
                roomLowLeft += (echo - roomLowLeft) * roomAlpha;
                echo = ROOM_NEAR * readRoom(roomRight, t3)
                    + ROOM_MID * 0.5f * (readRoom(roomLeft, t4) + readRoom(roomRight, t4))
                    + ROOM_FAR * readRoom(roomLeft, t5);
                roomLowRight += (echo - roomLowRight) * roomAlpha;
                yl += wet * (binauralL + room * roomLowLeft - yl);
                yr += wet * (binauralR + room * roomLowRight - yr);
            }

            yl = high.left(low.left(yl));
            yr = high.right(low.right(yr));

            if (dynamics) {
                float peak = Math.max(Math.abs(yl), Math.abs(yr));
                envelope += (peak - envelope) * (peak > envelope ? attack : release);
                float level = makeup;
                if (envelope > threshold) level *= (float) Math.exp(slope * Math.log(envelope / threshold));
                yl *= level;
                yr *= level;
            }
            float peak = Math.max(Math.abs(yl), Math.abs(yr));
            if (peak > hold) hold = peak;
            else hold += (peak - hold) * limiterRelease;
            if (hold > CEILING) {
                float level = CEILING / hold;
                yl *= level;
                yr *= level;
            }
            out[2 * i] = yl;
            out[2 * i + 1] = yr;
        }
        int earTaps = 2 * activeSources;
        for (int i = 0; i < earTaps; i++) shadowOut[i] = quiet(shadowOut[i]);
        for (int i = 0; i < activeSources; i++) rearLow[i] = quiet(rearLow[i]);
        roomLowLeft = quiet(roomLowLeft);
        roomLowRight = quiet(roomLowRight);
        roomTailLeft = quiet(roomTailLeft);
        roomTailRight = quiet(roomTailRight);
        envelope = quiet(envelope);
        hold = quiet(hold);
        low.quiet();
        high.quiet();
        presence.quiet();
    }

    /** Writes one source sample, duller the further the source sits behind the listener. */
    private void feed(int source, float sample) {
        float behind = rear[source] += rearStep[source];
        float dull = rearLow[source] += (sample - rearLow[source]) * rearBlend;
        lines[source][head] = sample + behind * (dull - sample);
    }

    /** Reads one ear's copy of a source: fractional delay (third-order Lagrange), then head shadow. */
    private float tap(int index) {
        float wait = delay[index] += delayStep[index];
        int whole = (int) wait, at = head - whole;
        float f = wait - whole, fm1 = f - 1f, fm2 = f - 2f, fp1 = f + 1f;
        float[] line = lines[index >> 1];
        float sample = (fp1 * f * fm1 * line[(at - 2) & mask] - f * fm1 * fm2 * line[(at + 1) & mask]) * (1f / 6f)
            + (fp1 * fm1 * fm2 * line[at & mask] - fp1 * f * fm2 * line[(at - 1) & mask]) * 0.5f;
        float bright = shadowHf * (alpha[index] += alphaStep[index]);
        float shaded = (shadowDc + bright) * sample + (shadowDc - bright) * shadowIn[index] - shadowPole * shadowOut[index];
        shadowIn[index] = sample;
        shadowOut[index] = shaded;
        return shaded;
    }

    private void clearSpatial() {
        for (float[] line : lines) java.util.Arrays.fill(line, 0f);
        java.util.Arrays.fill(roomLeft, 0f);
        java.util.Arrays.fill(roomRight, 0f);
        java.util.Arrays.fill(shadowIn, 0f);
        java.util.Arrays.fill(shadowOut, 0f);
        java.util.Arrays.fill(rearLow, 0f);
        roomLowLeft = roomLowRight = roomTailLeft = roomTailRight = 0f;
        aimed = false;
    }

    private void clearSignal() {
        clearSpatial();
        low.clear();
        high.clear();
        presence.clear();
        envelope = hold = 0f;
    }

    private float onePole(double hz) { return (float) (1.0 - Math.exp(-2.0 * Math.PI * hz / sampleRate)); }
    private static float gain(float db) { return (float) Math.pow(10.0, db / 20.0); }
    private static float clamp(float value, float min, float max) { return Math.max(min, Math.min(max, value)); }
    private static float quiet(float value) { return Math.abs(value) < 1e-18f ? 0f : value; }

    /**
     * One set of RBJ cookbook coefficients with separate memory for the two channels. Coefficient
     * changes are spread across the next block: a stepped coefficient is heard as a click.
     */
    private static final class Biquad {
        private float b0 = 1f, b1, b2, a1, a2, l1, l2, r1, r2;
        private float d0, d1, d2, d3, d4;
        private int ramp;

        float left(float x) {
            float y = b0 * x + l1;
            l1 = b1 * x - a1 * y + l2;
            l2 = b2 * x - a2 * y;
            return y;
        }

        float right(float x) {
            float y = b0 * x + r1;
            r1 = b1 * x - a1 * y + r2;
            r2 = b2 * x - a2 * y;
            return y;
        }

        void shelf(boolean highShelf, double hz, double db, double rate) {
            if (!(rate > 0.0) || !(hz > 0.0) || hz >= 0.45 * rate || Math.abs(db) < 1e-5) {
                set(1.0, 0.0, 0.0, 1.0, 0.0, 0.0);
                return;
            }
            double a = Math.pow(10.0, db / 40.0), w = 2.0 * Math.PI * hz / rate, cos = Math.cos(w), flip = highShelf ? -1.0 : 1.0;
            double edge = Math.sin(w) * Math.sqrt(0.5) * 2.0 * Math.sqrt(a);
            double up = (a + 1.0) + flip * (a - 1.0) * cos, down = (a + 1.0) - flip * (a - 1.0) * cos;
            set(a * (down + edge), flip * 2.0 * a * ((a - 1.0) - flip * (a + 1.0) * cos), a * (down - edge),
                up + edge, -flip * 2.0 * ((a - 1.0) + flip * (a + 1.0) * cos), up - edge);
        }

        void peak(double hz, double q, double db, double rate) {
            if (!(rate > 0.0) || !(hz > 0.0) || !(q > 0.0) || hz >= 0.45 * rate || Math.abs(db) < 1e-5) {
                set(1.0, 0.0, 0.0, 1.0, 0.0, 0.0);
                return;
            }
            double a = Math.pow(10.0, db / 40.0), w = 2.0 * Math.PI * hz / rate, width = Math.sin(w) / (2.0 * q), cos = Math.cos(w);
            set(1.0 + width * a, -2.0 * cos, 1.0 - width * a, 1.0 + width / a, -2.0 * cos, 1.0 - width / a);
        }

        private void set(double n0, double n1, double n2, double d0, double d1, double d2) {
            this.d0 = ((float) (n0 / d0) - b0) / BLOCK;
            this.d1 = ((float) (n1 / d0) - b1) / BLOCK;
            this.d2 = ((float) (n2 / d0) - b2) / BLOCK;
            this.d3 = ((float) (d1 / d0) - a1) / BLOCK;
            this.d4 = ((float) (d2 / d0) - a2) / BLOCK;
            ramp = BLOCK;
        }

        /** Moves one sample towards the target coefficients. Called once per frame, not per channel. */
        void advance() {
            if (ramp == 0) return;
            b0 += d0; b1 += d1; b2 += d2; a1 += d3; a2 += d4;
            ramp--;
        }

        void hush() {
            b0 += d0 * ramp; b1 += d1 * ramp; b2 += d2 * ramp; a1 += d3 * ramp; a2 += d4 * ramp;
            ramp = 0;
        }

        void clear() { l1 = l2 = r1 = r2 = 0f; }
        void quiet() { l1 = SpatialDsp.quiet(l1); l2 = SpatialDsp.quiet(l2); r1 = SpatialDsp.quiet(r1); r2 = SpatialDsp.quiet(r2); }
    }
}
