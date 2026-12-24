package com.abplayer.xr;

import android.content.Context;
import androidx.media3.exoplayer.RenderersFactory;

/**
 * Unity-facing switches for the screen-anchored audio renderer. Unity calls these static methods by
 * name; every player built with {@link #renderersFactory} follows them live.
 */
public final class SpatialAudio {
    public static final int MODE_OFF = SpatialDsp.MODE_OFF, MODE_SPATIAL = SpatialDsp.MODE_SPATIAL,
        MODE_ANCHORED = SpatialDsp.MODE_ANCHORED;

    static final SpatialDsp.Control CONTROL = new SpatialDsp.Control();
    static volatile int syncDelayMs = 0;
    static volatile float syncSpeed = 1f;
    static volatile boolean syncAudioActive = false;
    private static final java.util.concurrent.atomic.AtomicInteger syncProcessorCount = new java.util.concurrent.atomic.AtomicInteger();
    private static volatile int targetBufferMs = 80, deviceLatencyMs = 40, bufferMs = 80;
    static { publishLatency(); }

    private SpatialAudio() {}

    static void setSyncDelayMs(int ms) {
        syncDelayMs = Math.max(0, Math.min(250, ms));
    }

    static void setSyncSpeed(float speed) {
        if (Float.isFinite(speed)) {
            syncSpeed = Math.max(0.25f, Math.min(3.0f, speed));
        }
    }

    static void adjustSyncProcessorCount(int delta) {
        int count = syncProcessorCount.addAndGet(delta);
        if (count < 0) {
            syncProcessorCount.set(0);
            count = 0;
        }
        syncAudioActive = count > 0;
    }

    /** 0 leaves the track untouched, 1 is a virtual front stage that turns with the head, 2 pins it to the screen. */
    public static void setMode(int mode) { CONTROL.setMode(mode); }
    public static int getMode() { return CONTROL.mode(); }

    public static void setPreset(int preset) { CONTROL.setPreset(preset); }
    public static int getPreset() { return CONTROL.preset(); }
    public static int getPresetCount() { return SpatialDsp.PRESETS.length; }
    public static String getPresetName(int preset) {
        return preset >= 0 && preset < SpatialDsp.PRESETS.length ? SpatialDsp.PRESETS[preset].name : "";
    }

    /** Applies scene-driven room acoustics independently of the user EQ/dynamics preset. */
    public static void setEnvironmentReverb(float roomDb, float decay, float dampHz, float size) {
        CONTROL.setEnvironmentReverb(roomDb, decay, dampHz, size);
    }

    /** Clears any active scene reverb override so the current user preset's room level applies. */
    public static void clearEnvironmentReverb() { CONTROL.clearEnvironmentReverb(); }
    public static boolean hasEnvironmentReverb() { return CONTROL.hasEnvironmentReverb(); }

    /**
     * Unit directions of the screen centre and of its left and right speakers in the head frame
     * (x right, y up, z forward), followed by the rate at which those directions currently turn:
     * d' = spin x d, in radians per second. Used in anchored mode only.
     */
    public static void setListenerPose(float cx, float cy, float cz, float lx, float ly, float lz, float rx, float ry, float rz,
            float sx, float sy, float sz) {
        CONTROL.setPose(cx, cy, cz, lx, ly, lz, rx, ry, rz, sx, sy, sz, System.nanoTime());
    }

    /**
     * AudioTrack buffer to aim for, in milliseconds. A shorter buffer lets the sound follow the head
     * sooner but underruns more easily. 0 keeps Media3's own sizing. Applies to players built later.
     */
    public static void setTargetBufferMs(int ms) { targetBufferMs = Math.max(0, ms); }
    static int targetBufferMs() { return targetBufferMs; }

    /** Latency after the AudioTrack buffer (mixer and hardware), in milliseconds. */
    public static void setDeviceLatencyMs(int ms) {
        deviceLatencyMs = Math.max(0, ms);
        publishLatency();
    }

    /** Estimated time between rendering a sample and hearing it. Anchored mode predicts the head this far ahead. */
    public static int getLatencyMs() { return bufferMs + deviceLatencyMs; }

    static void bufferChosen(int ms) {
        bufferMs = ms;
        publishLatency();
    }

    private static void publishLatency() {
        CONTROL.setLatency((bufferMs + deviceLatencyMs) * 0.001f + SpatialDsp.AIM_SECONDS);
    }

    /** Pass to ExoPlayer.Builder.setRenderersFactory. Each player gets its own processor. */
    public static RenderersFactory renderersFactory(Context context) {
        return renderersFactory(context, null);
    }

    /** Pass to ExoPlayer.Builder.setRenderersFactory. Each player gets its own processor. */
    static RenderersFactory renderersFactory(Context context, FilmDynamics dynamics) {
        return new SpatialAudioProcessor.Renderers(context, dynamics, null);
    }

    /** Pass to ExoPlayer.Builder.setRenderersFactory with an optional music spectrum tap. */
    static RenderersFactory renderersFactory(Context context, FilmDynamics dynamics, MusicSpectrumTap spectrum) {
        return new SpatialAudioProcessor.Renderers(context, dynamics, spectrum);
    }
}
