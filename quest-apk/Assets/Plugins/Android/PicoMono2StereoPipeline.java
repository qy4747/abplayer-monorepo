package com.abplayer.xr;

import android.content.Context;
import android.graphics.PixelFormat;
import android.graphics.Rect;
import android.graphics.SurfaceTexture;
import android.hardware.DataSpace;
import android.hardware.HardwareBuffer;
import android.media.Image;
import android.media.ImageReader;
import android.media.MediaFormat;
import android.opengl.EGL14;
import android.opengl.EGLConfig;
import android.opengl.EGLContext;
import android.opengl.EGLDisplay;
import android.opengl.EGLSurface;
import android.opengl.GLES11Ext;
import android.os.Build;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.Looper;
import android.os.Process;
import android.os.SystemClock;
import android.util.Log;
import android.view.Surface;
import com.ss.android.spatial.videoplayer.mono2stereo.Mono2StereoJNI;
import java.io.File;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.FloatBuffer;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReference;
import org.json.JSONObject;
import static android.opengl.GLES20.*;

/**
 * PICO Space Pro (B3110) native QNN HTP V81 Mono2Stereo real-time 2D->3D backend for VideoOutput.
 *
 * Pipeline:
 *   ExoPlayer -> ImageReader (PIXEL_FORMAT_PRIVATE=34, HardwareBuffer, maxImages=8, usage=256)
 *     -> Mono2StereoJNI.procMono2StereoPipeline (B3110 native runtime + dynamic system model)
 *     -> Full-SBS SurfaceTexture (OES) on VideoOutput's GL thread
 *     -> VideoOutput FlatVideo.frag (HDR->SDR, feathering, room ambient lighting, scene panels)
 *
 * Keeping the underlying QNN/native pipeline process-warm across 3D toggles avoids repeated cold
 * initialization. All session teardown strictly drains native C++ callbacks before closing
 * ImageReader or releasing the output SBS Surface.
 */
final class PicoMono2StereoPipeline {
    private static final String TAG = "PicoMono2Stereo";
    private static final int PIXEL_FORMAT_PRIVATE = 34;
    private static final long IMAGE_READER_USAGE = 256L; // HardwareBuffer.USAGE_GPU_SAMPLED_IMAGE
    private static final int IMAGE_READER_MAX_IMAGES = 8;
    private static final int DATASPACE_TRANSFER_MASK = 0x07c00000;
    private static final int DEFAULT_AUDIO_SYNC_DELAY_MS = 55;
    private static final float MIN_TRUSTED_TRACK_FPS = 5f;
    private static final float AUDIO_SYNC_EMA_ALPHA = 0.02f;
    private static final int AUDIO_SYNC_HYSTERESIS_MS = 25;
    private static final long AUDIO_SYNC_UPDATE_COOLDOWN_MS = 4000L;
    private static final int AUDIO_SYNC_MAX_STEP_MS = 25;
    private static final int MAX_CONSECUTIVE_SUBMIT_ERRORS = 12;
    private static final int MIN_MONO2STEREO_DIM = 100;
    private static final int MAX_PHOTO_INPUT_DIM = 2048;
    private static final int EGL_OPENGL_ES3_BIT = 0x00000040;
    private static final Object PHOTO_LOCK = new Object();
    static final float MIN_STRENGTH = 0.006f;
    static final float MAX_STRENGTH = 0.030f;
    static final float MIN_NATIVE_STEREO_MODE = 0.35f;
    static final float MAX_NATIVE_STEREO_MODE = 2.25f;
    static final float DEFAULT_NATIVE_STEREO_MODE = 1.30f;
    private static final float PAUSED_RESUBMIT_MODE_EPSILON = 0.005f;
    private static final long PAUSED_RESUBMIT_DEBOUNCE_MS = 24L;
    private static final long PAUSED_IDLE_THRESHOLD_NS = 90_000_000L;
    private static final long PAUSED_SYNTHETIC_STEP_NS = 33_333_333L;

    interface Callbacks {
        boolean ensureGlCurrent();
        void onSwapVideoSurface(VideoOutput.Input input, Surface surface);
        void onSbsFrameAvailable(VideoOutput.Input input, long mediaMs);
        default void onDv5InputDetected(VideoOutput.Input input, int dv5Mode, int imageDataSpace) {}
        default void onPlanRebuildRequested(VideoOutput.Input owner) {}
        void onReady(VideoOutput.Input input, String backend, String profile, int audioSyncDelayMs);
        void onFallbackToZipDepth(VideoOutput.Input input, String reason);
        void onStopped(VideoOutput.Input input);
    }

    static final class DecodePlan {
        final int sourceWidth;
        final int sourceHeight;
        final int inputWidth;
        final int inputHeight;
        final int outputWidth;
        final int outputHeight;

        DecodePlan(int sourceWidth, int sourceHeight, int inputWidth, int inputHeight) {
            this.sourceWidth = sourceWidth;
            this.sourceHeight = sourceHeight;
            this.inputWidth = inputWidth;
            this.inputHeight = inputHeight;
            this.outputWidth = inputWidth * 2;
            this.outputHeight = inputHeight;
        }
    }

    private enum FrameRateSource {
        DECODER_TRACK,
        TIMESTAMP_STATISTICS,
        UNKNOWN
    }

    private static final class FrameRateDetector {
        private boolean completed;
        private long startNs;
        private int frameCount;
        float detectedFps;

        float addTimestamp(long timestampNs) {
            if (completed || timestampNs <= 0L) return detectedFps;
            if (startNs <= 0L) {
                startNs = timestampNs;
                frameCount = 1;
                return 0f;
            }
            long elapsed = timestampNs - startNs;
            if (elapsed < 0L) {
                reset();
                startNs = timestampNs;
                frameCount = 1;
                return 0f;
            }
            int prevCount = frameCount;
            frameCount++;
            if (elapsed < 1_000_000_000L) return 0f;
            if (frameCount < 10 || prevCount <= 0) {
                reset();
                return 0f;
            }
            float raw = prevCount * 1_000_000_000f / (float) elapsed;
            if (!Float.isFinite(raw) || raw < 1f || raw > 120f) {
                reset();
                return 0f;
            }
            completed = true;
            detectedFps = alignToStandardFps(raw);
            return detectedFps;
        }

        void reset() {
            completed = false;
            startNs = 0L;
            frameCount = 0;
            detectedFps = 0f;
        }

        private static float alignToStandardFps(float fps) {
            if (Math.abs(fps - 23.976f) < 0.5f) return 23.976f;
            if (Math.abs(fps - 24.0f) < 0.5f) return 24.0f;
            if (Math.abs(fps - 25.0f) < 0.5f) return 25.0f;
            if (Math.abs(fps - 29.97f) < 0.5f) return 29.97f;
            if (Math.abs(fps - 30.0f) < 0.8f) return 30.0f;
            if (Math.abs(fps - 50.0f) < 1.0f) return 50.0f;
            if (Math.abs(fps - 59.94f) < 1.0f) return 59.94f;
            if (Math.abs(fps - 60.0f) < 1.5f) return 60.0f;
            if (Math.abs(fps - 90.0f) < 2.0f) return 90.0f;
            if (Math.abs(fps - 120.0f) < 2.0f) return 120.0f;
            return fps;
        }
    }

    /** Best-effort reflection bridge for PICO SpaceSurface static HDR metadata. */
    private static final class SpaceSurfaceHdrReader {
        private static final AtomicBoolean getterFailed = new AtomicBoolean(false);
        private static volatile boolean resolved;
        private static volatile Method getHdrMetadataMethod;

        private static Method resolveGetter() {
            if (!resolved) {
                resolved = true;
                try {
                    Class<?> cls = Class.forName("android.view.SpaceSurface");
                    Method m = findMethod(cls, "getHdrMetadata", Surface.class);
                    getHdrMetadataMethod = m;
                } catch (Throwable ignored) {}
            }
            return getHdrMetadataMethod;
        }

        static JSONObject read(Surface surface) {
            if (surface == null || getterFailed.get()) return null;
            Method m = resolveGetter();
            if (m == null) return null;
            try {
                Object hdr = m.invoke(null, surface);
                if (hdr == null) return null;
                Object smpte = readField(hdr, "smpte2086");
                Object cta = readField(hdr, "cta8613");
                if (smpte == null && cta == null) return null;
                JSONObject out = new JSONObject();
                if (smpte != null) {
                    out.put("display_primaries", new JSONObject()
                        .put("r", xy(smpte, "primaryRedX", "primaryRedY"))
                        .put("g", xy(smpte, "primaryGreenX", "primaryGreenY"))
                        .put("b", xy(smpte, "primaryBlueX", "primaryBlueY")));
                    out.put("white_point", xy(smpte, "whitePointX", "whitePointY"));
                    out.put("max_luminance", readFloat(smpte, "maxLuminance"));
                    out.put("min_luminance", readFloat(smpte, "minLuminance"));
                }
                if (cta != null) {
                    out.put("max_content_light_level", readFloat(cta, "maxContentLightLevel"));
                    out.put("max_frame_average_light_level", readFloat(cta, "maxFrameAverageLightLevel"));
                }
                return out.length() > 0 ? out : null;
            } catch (Throwable err) {
                getterFailed.set(true);
                Log.w(TAG, "SpaceSurface HDR metadata unavailable: " + err.getMessage());
                return null;
            }
        }

        private static Method findMethod(Class<?> cls, String name, Class<?>... params) throws NoSuchMethodException {
            Class<?> cur = cls;
            while (cur != null) {
                try {
                    Method m = cur.getDeclaredMethod(name, params);
                    m.setAccessible(true);
                    return m;
                } catch (NoSuchMethodException ignored) {}
                cur = cur.getSuperclass();
            }
            Method m = cls.getMethod(name, params);
            m.setAccessible(true);
            return m;
        }

        private static Object readField(Object obj, String name) {
            Class<?> cur = obj.getClass();
            while (cur != null && cur != Object.class) {
                try {
                    Field f = cur.getDeclaredField(name);
                    f.setAccessible(true);
                    return f.get(obj);
                } catch (Throwable ignored) {}
                cur = cur.getSuperclass();
            }
            try {
                String getter = "get" + Character.toUpperCase(name.charAt(0)) + name.substring(1);
                return obj.getClass().getMethod(getter).invoke(obj);
            } catch (Throwable ignored) {
                return null;
            }
        }

        private static double readFloat(Object obj, String name) {
            Object v = readField(obj, name);
            return v instanceof Number ? ((Number) v).doubleValue() : 0.0;
        }

        private static JSONObject xy(Object obj, String x, String y) throws Exception {
            return new JSONObject().put("x", readFloat(obj, x)).put("y", readFloat(obj, y));
        }
    }

    private interface RuntimeSession {
        void onNativeProcessed(int frameIdx);
    }

    /** Process-wide warm singleton owning Mono2StereoJNI and QNN HTP V81 context. */
    private static final class NativeRuntime {
        private static final int RESULT_NOT_ACTIVE = -99;
        private static final Object LOCK = new Object();
        private static final AtomicInteger NEXT_FRAME_IDX = new AtomicInteger(1);
        private static Mono2StereoJNI jni;
        private static boolean initialized;
        private static boolean loadFailed;
        private static String loadedModelVersion = "unknown";
        private static volatile RuntimeSession activeSession;

        static int nextFrameIndex() {
            return NEXT_FRAME_IDX.getAndIncrement();
        }

        static String modelVersion() {
            return loadedModelVersion;
        }

        static boolean hasActiveSession() {
            return activeSession != null;
        }

        static int registerSession(Context context, RuntimeSession session, Surface sbsSurface, int sbsW, int sbsH) {
            synchronized (LOCK) {
                return registerSessionLocked(context, session, sbsSurface, sbsW, sbsH);
            }
        }

        static int registerPhotoSession(Context context, RuntimeSession session, Surface sbsSurface, int sbsW, int sbsH) {
            synchronized (LOCK) {
                if (activeSession != null) return -1004;
                return registerSessionLocked(context, session, sbsSurface, sbsW, sbsH);
            }
        }

        private static int registerSessionLocked(Context context, RuntimeSession session, Surface sbsSurface, int sbsW, int sbsH) {
            int initRc = ensureInitializedLocked(context.getApplicationContext());
            if (initRc != 0) return initRc;
            activeSession = session;
            int setupRc;
            try {
                setupRc = jni.setupSurface(sbsSurface, sbsW, sbsH);
            } catch (Throwable err) {
                Log.e(TAG, "setupSurface threw", err);
                setupRc = -1003;
            }
            Log.i(TAG, "setupSurface rc=" + setupRc + " size=" + sbsW + "x" + sbsH
                + " surfaceValid=" + (sbsSurface != null && sbsSurface.isValid()));
            if (setupRc != 0) {
                activeSession = null;
            }
            return setupRc;
        }

        static void unregisterSession(RuntimeSession session) {
            synchronized (LOCK) {
                if (activeSession != session) return;
                activeSession = null;
                if (jni != null) {
                    try { jni.threadSafeResetQueue(-1); } catch (Throwable ignored) {}
                    try { jni.setupSurface(null, 0, 0); } catch (Throwable ignored) {}
                }
            }
        }

        static void resetQueue(RuntimeSession session) {
            if (activeSession != session || jni == null) return;
            try { jni.threadSafeResetQueue(-1); } catch (Throwable ignored) {}
        }

        static int submit(
            RuntimeSession session,
            int frameIdx,
            int width,
            int height,
            float stereoMode,
            int seek,
            int minFrameIdx,
            float algorithmFrameRate,
            HardwareBuffer inputBuffer,
            String metadataJson
        ) {
            if (activeSession != session || jni == null) return RESULT_NOT_ACTIVE;
            try {
                return jni.procMono2StereoPipeline(
                    frameIdx,
                    new byte[0],
                    width,
                    height,
                    stereoMode,
                    seek,
                    minFrameIdx,
                    algorithmFrameRate,
                    inputBuffer,
                    null,
                    metadataJson
                );
            } catch (Throwable err) {
                Log.e(TAG, "procMono2StereoPipeline threw", err);
                return -1003;
            }
        }

        private static int ensureInitializedLocked(Context appContext) {
            if (initialized) return 0;
            if (loadFailed) return -1002;
            int prevPrio = Process.THREAD_PRIORITY_DEFAULT;
            boolean changedPrio = false;
            try {
                prevPrio = Process.getThreadPriority(Process.myTid());
                Process.setThreadPriority(Process.THREAD_PRIORITY_BACKGROUND);
                changedPrio = true;
            } catch (Throwable ignored) {}
            try {
                File baseDir;
                try {
                    baseDir = Mono2StereoModelStore.prepare(appContext);
                    String ver = Mono2StereoModelStore.readDirVersion(baseDir);
                    loadedModelVersion = ver != null ? ver : "unknown";
                } catch (Throwable err) {
                    Log.w(TAG, "Failed to prepare Mono2Stereo model: " + err.getMessage());
                    return -1001;
                }
                if (jni == null) {
                    try {
                        jni = new Mono2StereoJNI();
                    } catch (Throwable err) {
                        loadFailed = true;
                        Log.e(TAG, "Failed to load Mono2Stereo native libraries", err);
                        return -1002;
                    }
                }
                String configPath = new File(baseDir, Mono2StereoModelStore.CONFIG_FILE).getAbsolutePath();
                long t0 = SystemClock.elapsedRealtime();
                int rc;
                try {
                    rc = jni.tryStartMono2StereoPipeline(configPath, baseDir.getAbsolutePath(), baseDir.getAbsolutePath());
                } catch (Throwable err) {
                    Log.e(TAG, "tryStartMono2StereoPipeline threw", err);
                    return -1002;
                }
                long elapsed = SystemClock.elapsedRealtime() - t0;
                Log.i(TAG, "tryStartMono2StereoPipeline rc=" + rc + " elapsedMs=" + elapsed
                    + " modelVersion=" + loadedModelVersion);
                if (rc == 0) {
                    initialized = true;
                    try {
                        jni.setProcessCallback((frameIdx, resultData) -> {
                            RuntimeSession cur = activeSession;
                            if (cur != null) cur.onNativeProcessed(frameIdx);
                        });
                    } catch (Throwable err) {
                        Log.w(TAG, "setProcessCallback failed", err);
                    }
                    try {
                        jni.procMono2StereoTracker((eventName, eventData) ->
                            Log.d(TAG, "tracker event=" + eventName + " data=" + eventData));
                    } catch (Throwable err) {
                        Log.w(TAG, "procMono2StereoTracker failed", err);
                    }
                    try {
                        jni.setStringOption("feathering", "0");
                    } catch (Throwable err) {
                        Log.w(TAG, "setStringOption(feathering=0) failed", err);
                    }
                }
                return rc;
            } finally {
                if (changedPrio) {
                    try { Process.setThreadPriority(prevPrio); } catch (Throwable ignored) {}
                }
            }
        }
    }

    private static final class RetainedFrame {
        final Image image;
        final HardwareBuffer hardwareBuffer;
        final int width;
        final int height;
        final Rect cropRect;
        final int imageDataSpace;
        final Integer transform;
        final float metaFps;
        final FrameRateSource fpsSource;
        final int transferHint;
        final boolean bt2020Hint;
        final JSONObject staticHdr;
        final float algoFps;
        final long baseTimestampNs;
        final long mediaMs;
        private int refCount;
        private boolean closed;

        RetainedFrame(
            Image image,
            HardwareBuffer hardwareBuffer,
            int width,
            int height,
            Rect cropRect,
            int imageDataSpace,
            Integer transform,
            float metaFps,
            FrameRateSource fpsSource,
            int transferHint,
            boolean bt2020Hint,
            JSONObject staticHdr,
            float algoFps,
            long baseTimestampNs,
            long mediaMs,
            int initialRefs
        ) {
            this.image = image;
            this.hardwareBuffer = hardwareBuffer;
            this.width = width;
            this.height = height;
            this.cropRect = cropRect != null ? new Rect(cropRect) : null;
            this.imageDataSpace = imageDataSpace;
            this.transform = transform;
            this.metaFps = metaFps;
            this.fpsSource = fpsSource;
            this.transferHint = transferHint;
            this.bt2020Hint = bt2020Hint;
            this.staticHdr = staticHdr;
            this.algoFps = algoFps;
            this.baseTimestampNs = baseTimestampNs;
            this.mediaMs = mediaMs;
            this.refCount = initialRefs;
        }

        synchronized boolean tryAcquire() {
            if (closed || refCount <= 0 || hardwareBuffer == null || hardwareBuffer.isClosed()) {
                return false;
            }
            refCount++;
            return true;
        }

        void release() {
            boolean shouldClose = false;
            synchronized (this) {
                if (closed) return;
                if (--refCount <= 0) {
                    closed = true;
                    shouldClose = true;
                }
            }
            if (shouldClose) {
                if (hardwareBuffer != null) {
                    try { hardwareBuffer.close(); } catch (Throwable ignored) {}
                }
                if (image != null) {
                    try { image.close(); } catch (Throwable ignored) {}
                }
            }
        }
    }

    private static final class PendingFrame {
        final RetainedFrame retained;
        final long submittedAtNs;
        final boolean isResubmit;

        PendingFrame(RetainedFrame retained, long submittedAtNs, boolean isResubmit) {
            this.retained = retained;
            this.submittedAtNs = submittedAtNs;
            this.isResubmit = isResubmit;
        }

        void closeQuietly() {
            if (retained != null) {
                retained.release();
            }
        }
    }

    private final class Session implements RuntimeSession {
        final int id;
        final VideoOutput.Input owner;
        final DecodePlan plan;
        final int sbsTextureId;
        final SurfaceTexture sbsTexture;
        final Surface sbsSurface;
        final boolean expectsTenBit;
        final AtomicBoolean closed = new AtomicBoolean(false);
        final AtomicInteger dv5Epoch = new AtomicInteger(0);
        final ConcurrentHashMap<Integer, PendingFrame> pendingFrames = new ConcurrentHashMap<>();
        final FrameRateDetector fpsDetector = new FrameRateDetector();
        final AtomicInteger lastSubmittedIndex = new AtomicInteger(0);
        final Object retainedLock = new Object();
        final Runnable pausedResubmitTask = this::resubmitLatestIfIdle;
        final Map<Long, Long> tsToMediaMs = new LinkedHashMap<Long, Long>(64, 0.75f, false) {
            @Override protected boolean removeEldestEntry(Map.Entry<Long, Long> eldest) {
                return size() > 64;
            }
        };

        RetainedFrame latestRetained;
        volatile ImageReader imageReader;
        volatile Surface inputSurface;
        volatile HandlerThread readerThread;
        volatile Handler readerHandler;
        volatile boolean registered;
        volatile boolean pendingSeek;
        volatile int seekMinIndex;
        volatile float detectedFps;
        volatile long lastSubmittedMediaMs = -1L;
        volatile long lastInputImageNs;
        volatile long lastSubmittedTimestampNs;
        volatile float lastSubmittedStereoMode = Float.NaN;
        volatile boolean extreme;
        volatile boolean downscaleRebuildRequested;
        volatile JSONObject cachedStaticHdr;
        volatile int hdrReadAttempts;
        volatile int consecutiveSubmitErrors;
        volatile long lastErrorLogMs;

        Session(int id, VideoOutput.Input owner, DecodePlan plan, int sbsTextureId,
                SurfaceTexture sbsTexture, Surface sbsSurface, boolean expectsTenBit) {
            this.id = id;
            this.owner = owner;
            this.plan = plan;
            this.sbsTextureId = sbsTextureId;
            this.sbsTexture = sbsTexture;
            this.sbsSurface = sbsSurface;
            this.expectsTenBit = expectsTenBit;
        }

        @Override
        public void onNativeProcessed(int frameIdx) {
            PendingFrame pending = pendingFrames.remove(frameIdx);
            if (pending == null) return;
            long nowNs = SystemClock.elapsedRealtimeNanos();
            float latencyMs = Math.max(0f, (nowNs - pending.submittedAtNs) / 1e6f);
            pending.closeQuietly();
            consecutiveSubmitErrors = 0;
            if (!pending.isResubmit) {
                recordProcessedSample(latencyMs, nowNs, extreme);
            }
        }

        private void replaceLatestRetained(RetainedFrame next, int inputEpoch) {
            RetainedFrame toRelease;
            synchronized (retainedLock) {
                // A seek can release the slot while this frame is still being submitted.
                if (closed.get() || inputEpoch != dv5Epoch.get()) {
                    toRelease = next;
                } else {
                    toRelease = latestRetained;
                    latestRetained = next;
                }
            }
            if (toRelease != null) {
                toRelease.release();
            }
        }

        private RetainedFrame acquireLatestRetained() {
            synchronized (retainedLock) {
                if (closed.get() || latestRetained == null) return null;
                return latestRetained.tryAcquire() ? latestRetained : null;
            }
        }

        void releaseRetainedFrame() {
            RetainedFrame old;
            synchronized (retainedLock) {
                old = latestRetained;
                latestRetained = null;
            }
            if (old != null) {
                old.release();
            }
        }

        void schedulePausedResubmit() {
            if (closed.get()) return;
            Handler rh = readerHandler;
            if (rh == null) return;
            rh.removeCallbacks(pausedResubmitTask);
            rh.postDelayed(pausedResubmitTask, PAUSED_RESUBMIT_DEBOUNCE_MS);
        }

        void resubmitLatestIfIdle() {
            int inputEpoch = dv5Epoch.get();
            if (closed.get() || !registered || pendingSeek || !owner.live || owner.dvProfile5) return;
            long nowNs = SystemClock.elapsedRealtimeNanos();
            long waitNs = PAUSED_IDLE_THRESHOLD_NS - (nowNs - lastInputImageNs);
            if (lastInputImageNs > 0L && waitNs > 0L) {
                // A single adjustment just after pausing still needs a redraw if no new image arrives.
                Handler rh = readerHandler;
                if (rh != null) rh.postDelayed(pausedResubmitTask, (waitNs + 999_999L) / 1_000_000L);
                return;
            }
            float targetMode = resolveVideoStereoMode(strength, extreme);
            if (Float.isFinite(lastSubmittedStereoMode)
                && Math.abs(targetMode - lastSubmittedStereoMode) < PAUSED_RESUBMIT_MODE_EPSILON) {
                return;
            }
            RetainedFrame frame = acquireLatestRetained();
            if (frame == null) return;

            int frameIdx = NativeRuntime.nextFrameIndex();
            boolean pendingOwnsRef = false;
            try {
                long syntheticTsNs = Math.max(frame.baseTimestampNs, lastSubmittedTimestampNs) + PAUSED_SYNTHETIC_STEP_NS;
                if (frame.mediaMs >= 0L) {
                    synchronized (tsToMediaMs) {
                        tsToMediaMs.put(syntheticTsNs, frame.mediaMs);
                    }
                }
                String metadataJson = buildMetadataJson(
                    syntheticTsNs, frame.cropRect, frame.imageDataSpace, frame.transform,
                    frame.metaFps, frame.fpsSource, frame.transferHint, frame.bt2020Hint, frame.staticHdr
                );
                if (closed.get() || inputEpoch != dv5Epoch.get() || owner.dvProfile5) return;
                PendingFrame pending = new PendingFrame(frame, nowNs, true);
                pendingFrames.put(frameIdx, pending);
                pendingOwnsRef = true;
                int rc = NativeRuntime.submit(
                    this,
                    frameIdx,
                    frame.width,
                    frame.height,
                    targetMode,
                    0,
                    0,
                    frame.algoFps,
                    frame.hardwareBuffer,
                    metadataJson
                );
                if (rc < 0) {
                    if (pendingFrames.remove(frameIdx) != null) {
                        pendingOwnsRef = false;
                    }
                    Log.w(TAG, "Mono2Stereo paused resubmit failed rc=" + rc);
                } else {
                    lastSubmittedTimestampNs = syntheticTsNs;
                    lastSubmittedStereoMode = targetMode;
                    lastSubmittedIndex.set(frameIdx);
                }
            } catch (Throwable err) {
                Log.w(TAG, "Mono2Stereo paused resubmit threw: " + err.getMessage());
                if (pendingOwnsRef && pendingFrames.remove(frameIdx) != null) {
                    pendingOwnsRef = false;
                }
            } finally {
                if (!pendingOwnsRef) {
                    frame.release();
                }
            }
        }

        void onImageAvailable(ImageReader reader) {
            if (closed.get()) return;
            Image image;
            try {
                image = reader.acquireLatestImage();
            } catch (Throwable err) {
                Log.w(TAG, "acquireLatestImage failed: " + err.getMessage());
                return;
            }
            if (image == null) return;

            Handler rh = readerHandler;
            if (rh != null) {
                rh.removeCallbacks(pausedResubmitTask);
            }

            HardwareBuffer hb = null;
            RetainedFrame retained = null;
            boolean pendingOwnsRef = false;
            boolean retainedSlotAssigned = false;
            int submittedFrameIdx = -1;
            try {
                if (closed.get()) return;
                hb = image.getHardwareBuffer();
                if (hb == null || hb.isClosed()) {
                    return;
                }
                long nowNs = SystemClock.elapsedRealtimeNanos();
                long timestampNs = image.getTimestamp();
                int imageDataSpace = Build.VERSION.SDK_INT >= 33 ? image.getDataSpace() : 0;
                final int capturedDv5Epoch = dv5Epoch.get();
                long[] mediaOut = new long[1];
                int dv5Mode = owner.takeTimeAndCheckDv5(timestampNs, imageDataSpace, mediaOut);
                if (dv5Mode >= 0) {
                    final int detectedMode = dv5Mode;
                    final int detectedDs = imageDataSpace;
                    gl.post(() -> {
                        if (activeSession != Session.this || closed.get() || dv5Epoch.get() != capturedDv5Epoch) return;
                        callbacks.onDv5InputDetected(owner, detectedMode, detectedDs);
                    });
                    return;
                }
                long mediaMs = mediaOut[0];
                if (mediaMs < 0L && owner.dv5Allowed && owner.dv5StaticRestoreEnabled && owner.dvProfile5) {
                    // Metadata missed while input is already in DV5 state; do not forward an unverified DV5 frame to NPU.
                    return;
                }
                if (mediaMs >= 0L) {
                    synchronized (tsToMediaMs) {
                        tsToMediaMs.put(timestampNs, mediaMs);
                    }
                    lastSubmittedMediaMs = mediaMs;
                }
                Rect cropRect = image.getCropRect();
                Integer transform = readImageTransform(image);

                if (expectsTenBit && cachedStaticHdr == null && hdrReadAttempts < 30 && inputSurface != null) {
                    hdrReadAttempts++;
                    cachedStaticHdr = SpaceSurfaceHdrReader.read(inputSurface);
                }

                float trackFps = owner.frameRate;
                float metaFps;
                FrameRateSource fpsSource;
                if (Float.isFinite(trackFps) && trackFps >= MIN_TRUSTED_TRACK_FPS && trackFps <= 120f) {
                    metaFps = trackFps;
                    fpsSource = FrameRateSource.DECODER_TRACK;
                } else {
                    float d = detectedFps > 0f ? detectedFps : fpsDetector.addTimestamp(timestampNs);
                    if (d > 0f) {
                        detectedFps = d;
                        metaFps = d;
                        fpsSource = FrameRateSource.TIMESTAMP_STATISTICS;
                        if (!downscaleRebuildRequested && d > 30f) {
                            DecodePlan better = resolveDecodePlan(owner.width, owner.height, d);
                            if (better != null && (better.inputWidth < plan.inputWidth || better.inputHeight < plan.inputHeight)) {
                                downscaleRebuildRequested = true;
                                final float detectedForPlan = d;
                                gl.post(() -> {
                                    if (activeSession != Session.this || closed.get() || !owner.live) return;
                                    if (!Float.isFinite(owner.frameRate) || owner.frameRate < MIN_TRUSTED_TRACK_FPS) {
                                        owner.frameRate = detectedForPlan;
                                    }
                                    if (!matchesSize(owner)) {
                                        Log.i(TAG, "Mono2Stereo detected high-FPS stream (" + detectedForPlan
                                            + " fps) on " + owner.width + "x" + owner.height + "; requesting downscaled plan rebuild");
                                        callbacks.onPlanRebuildRequested(owner);
                                    }
                                });
                            }
                        }
                    } else {
                        metaFps = 0f;
                        fpsSource = FrameRateSource.UNKNOWN;
                    }
                }
                float algoFps = resolveAlgorithmFrameRate(metaFps, fpsSource);
                int transferHint = owner.codecTransfer > 0 ? owner.codecTransfer : owner.sourceTransfer;
                boolean bt2020Hint = owner.colorSpace == 6 /* C.COLOR_SPACE_BT2020 */ || transferHint == MediaFormat.COLOR_TRANSFER_ST2084 || transferHint == MediaFormat.COLOR_TRANSFER_HLG;
                String metadataJson = buildMetadataJson(
                    timestampNs, cropRect, imageDataSpace, transform,
                    metaFps, fpsSource, transferHint, bt2020Hint, cachedStaticHdr
                );

                int frameIdx = NativeRuntime.nextFrameIndex();
                int seek = 0;
                int minIdx = 0;
                if (pendingSeek) {
                    pendingSeek = false;
                    seek = 1;
                    minIdx = seekMinIndex;
                }

                int imgW = image.getWidth() > 0 ? image.getWidth() : plan.inputWidth;
                int imgH = image.getHeight() > 0 ? image.getHeight() : plan.inputHeight;
                float stereoMode = resolveVideoStereoMode(strength, extreme);
                long resolvedMediaMs = mediaMs >= 0L ? mediaMs : lastSubmittedMediaMs;

                // 2 refs: 1 for this pending native submission, 1 for latestRetained slot.
                retained = new RetainedFrame(
                    image, hb, imgW, imgH, cropRect, imageDataSpace, transform,
                    metaFps, fpsSource, transferHint, bt2020Hint, cachedStaticHdr,
                    algoFps, timestampNs, resolvedMediaMs, 2
                );
                PendingFrame pending = new PendingFrame(retained, nowNs, false);
                pendingFrames.put(frameIdx, pending);
                submittedFrameIdx = frameIdx;
                pendingOwnsRef = true;

                int rc = NativeRuntime.submit(
                    this,
                    frameIdx,
                    imgW,
                    imgH,
                    stereoMode,
                    seek,
                    minIdx,
                    algoFps,
                    hb,
                    metadataJson
                );
                if (rc < 0) {
                    if (pendingFrames.remove(frameIdx) != null) {
                        pendingOwnsRef = false;
                    }
                    handleSubmitError(this, rc);
                } else {
                    lastInputImageNs = nowNs;
                    lastSubmittedTimestampNs = timestampNs;
                    lastSubmittedStereoMode = stereoMode;
                    lastSubmittedIndex.set(frameIdx);
                    consecutiveSubmitErrors = 0;
                    retainedSlotAssigned = true;
                    replaceLatestRetained(retained, capturedDv5Epoch);
                }
            } catch (Throwable err) {
                Log.w(TAG, "Mono2Stereo frame submit failed: " + err.getMessage());
                if (pendingOwnsRef && submittedFrameIdx >= 0 && pendingFrames.remove(submittedFrameIdx) != null) {
                    pendingOwnsRef = false;
                }
            } finally {
                if (retained != null) {
                    if (!pendingOwnsRef) {
                        retained.release();
                    }
                    if (!retainedSlotAssigned) {
                        retained.release();
                    }
                } else {
                    if (hb != null) {
                        try { hb.close(); } catch (Throwable ignored) {}
                    }
                    try { image.close(); } catch (Throwable ignored) {}
                }
            }
        }

        long resolveMediaMs(long outTimestampNs) {
            synchronized (tsToMediaMs) {
                Long mapped = tsToMediaMs.remove(outTimestampNs);
                if (mapped != null) return mapped;
            }
            if (lastSubmittedMediaMs >= 0L) return lastSubmittedMediaMs;
            return owner.frameMs;
        }

        int drainPendingImages() {
            int count = 0;
            for (Integer key : new ArrayList<>(pendingFrames.keySet())) {
                PendingFrame frame = pendingFrames.remove(key);
                if (frame != null) {
                    frame.closeQuietly();
                    count++;
                }
            }
            return count;
        }
    }

    private final Context appContext;
    private final Handler gl;
    private final Callbacks callbacks;
    private final HandlerThread controlThread;
    private final Handler controlHandler;

    private final float[] sbsMatrix = new float[16];
    private final Object statsLock = new Object();

    private int sessionSeq;
    private Session activeSession; // GL thread owned
    private boolean hasSbsFrame;
    private boolean readySent;
    private int sbsHdrTransfer;
    private int sbsDataSpace;
    private volatile float strength = NativeDepthPipeline.DEFAULT_STRENGTH;
    private volatile boolean permanentlyUnavailable;
    private volatile String lastFailureReason = "";

    private float emaLatencyMs;
    private float audioSyncEmaMs;
    private float liveNativeFps;
    private long statsWindowStartNs;
    private int statsWindowFrames;
    private long lastDiagLogMs;
    private long lastAudioSyncUpdateMs;
    private int currentAudioSyncDelayMs;

    private static volatile boolean imageTransformResolved;
    private static volatile Method imageTransformMethod;
    private static volatile boolean surfaceTextureBufferFormatResolved;
    private static volatile Method surfaceTextureBufferFormatMethod;

    PicoMono2StereoPipeline(Context context, Handler glHandler, Callbacks callbacks) {
        this.appContext = context.getApplicationContext();
        this.gl = glHandler;
        this.callbacks = callbacks;
        this.controlThread = new HandlerThread("ABPlayerMono2StereoCtrl");
        this.controlThread.start();
        this.controlHandler = new Handler(controlThread.getLooper());
        android.opengl.Matrix.setIdentityM(sbsMatrix, 0);
    }

    static boolean isB3110Device() {
        return DecodeCapabilities.isB3110Device();
    }

    static boolean isSupportedOnDevice(Context context) {
        return context != null && isB3110Device() && Mono2StereoModelStore.hasModelSourceOrCache(context);
    }

    static DecodePlan resolveDecodePlan(int sourceW, int sourceH, float fps) {
        if (sourceW < MIN_MONO2STEREO_DIM || sourceH < MIN_MONO2STEREO_DIM) return null;
        if (sourceW > 4096 || sourceH > 4096 || (long) sourceW * (long) sourceH >= 16_777_216L) {
            return null;
        }
        int decW = sourceW;
        int decH = sourceH;
        int shortSide = Math.min(sourceW, sourceH);
        if (Float.isFinite(fps) && fps > 30f && shortSide > 1440) {
            float scale = 1440f / (float) shortSide;
            decW = Math.max(2, Math.round(sourceW * scale) & ~1);
            decH = Math.max(2, Math.round(sourceH * scale) & ~1);
        }
        return new DecodePlan(sourceW, sourceH, decW, decH);
    }

    static float resolveNativeStereoMode(float strength) {
        if (!Float.isFinite(strength)) return DEFAULT_NATIVE_STEREO_MODE;
        float t = (strength - MIN_STRENGTH) / (MAX_STRENGTH - MIN_STRENGTH);
        float clampedT = Math.max(0f, Math.min(1f, t));
        return MIN_NATIVE_STEREO_MODE + clampedT * (MAX_NATIVE_STEREO_MODE - MIN_NATIVE_STEREO_MODE);
    }

    // Keep the old maximum out of the regular slider, still photos and ZipDepth.
    static float resolveVideoStereoMode(float strength, boolean extreme) {
        return extreme ? 3.0f : resolveNativeStereoMode(strength);
    }

    void setExtreme(boolean enabled) {
        Session cur = activeSession;
        if (cur == null || cur.closed.get() || !readySent || cur.extreme == enabled) return;
        cur.extreme = enabled;
        cur.schedulePausedResubmit();
    }

    boolean canAttempt(VideoOutput.Input input) {
        if (permanentlyUnavailable || input == null || input.layout != 0) return false;
        if (!isB3110Device()) return false;
        if (!Mono2StereoModelStore.hasModelSourceOrCache(appContext)) return false;
        return resolveDecodePlan(input.width, input.height, input.frameRate) != null;
    }

    boolean isActiveOrStarting() {
        return activeSession != null;
    }

    boolean isRenderingFor(VideoOutput.Input input) {
        return activeSession != null && activeSession.owner == input && hasSbsFrame;
    }

    boolean isStartingFor(VideoOutput.Input input) {
        return activeSession != null && activeSession.owner == input && !hasSbsFrame;
    }

    int sbsTextureId() {
        return activeSession != null ? activeSession.sbsTextureId : 0;
    }

    float[] sbsMatrix() {
        return sbsMatrix;
    }

    int sbsWidth() {
        return activeSession != null ? activeSession.plan.outputWidth : 2;
    }

    int sbsHeight() {
        return activeSession != null ? activeSession.plan.outputHeight : 1;
    }

    int resolveHdrTransfer(int fallbackTransfer) {
        return sbsDataSpace != 0 ? sbsHdrTransfer : fallbackTransfer;
    }

    boolean matchesSize(VideoOutput.Input input) {
        if (activeSession == null || input == null || activeSession.owner != input) return false;
        DecodePlan expected = resolveDecodePlan(input.width, input.height, input.frameRate);
        if (expected == null) return false;
        return activeSession.plan.sourceWidth == expected.sourceWidth
            && activeSession.plan.sourceHeight == expected.sourceHeight
            && activeSession.plan.inputWidth == expected.inputWidth
            && activeSession.plan.inputHeight == expected.inputHeight;
    }

    void setStrength(float strength) {
        if (!Float.isFinite(strength)) return;
        float clamped = Math.max(MIN_STRENGTH, Math.min(MAX_STRENGTH, strength));
        float prevMode = resolveNativeStereoMode(this.strength);
        this.strength = clamped;
        float newMode = resolveNativeStereoMode(clamped);
        Session cur = activeSession;
        if (cur != null && !cur.closed.get()
            && (Math.abs(newMode - prevMode) >= PAUSED_RESUBMIT_MODE_EPSILON
                || (Float.isFinite(cur.lastSubmittedStereoMode)
                    && Math.abs(newMode - cur.lastSubmittedStereoMode) >= PAUSED_RESUBMIT_MODE_EPSILON))) {
            cur.schedulePausedResubmit();
        }
    }

    /** Called on VideoOutput's GL thread (with EGL context current). */
    boolean enable(VideoOutput.Input owner, float initialStrength) {
        if (owner == null) return false;
        DecodePlan plan = resolveDecodePlan(owner.width, owner.height, owner.frameRate);
        if (plan == null) return false;

        boolean prevExtreme = activeSession != null && activeSession.owner == owner && activeSession.extreme;
        setStrength(initialStrength);
        if (activeSession != null) {
            disableInternal(activeSession.owner == owner && owner.live, false);
        }

        int[] texIds = new int[1];
        glGenTextures(1, texIds, 0);
        int texId = texIds[0];
        glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, texId);
        glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);

        SurfaceTexture st = new SurfaceTexture(texId);
        st.setDefaultBufferSize(Math.max(2, plan.outputWidth), Math.max(1, plan.outputHeight));
        boolean expectsTenBit = owner.hdrTransfer != 0
            || owner.sourceTransfer == MediaFormat.COLOR_TRANSFER_ST2084
            || owner.sourceTransfer == MediaFormat.COLOR_TRANSFER_HLG
            || owner.codecTransfer == MediaFormat.COLOR_TRANSFER_ST2084
            || owner.codecTransfer == MediaFormat.COLOR_TRANSFER_HLG;
        applySurfaceTextureBufferFormat(st, expectsTenBit ? PixelFormat.RGBA_1010102 : PixelFormat.RGBA_8888);
        Surface sbsSurf = new Surface(st);

        final int sid = ++sessionSeq;
        final Session session = new Session(sid, owner, plan, texId, st, sbsSurf, expectsTenBit);
        session.extreme = prevExtreme;
        activeSession = session;
        hasSbsFrame = false;
        readySent = false;
        sbsHdrTransfer = owner.hdrTransfer;
        sbsDataSpace = 0;
        currentAudioSyncDelayMs = 0;
        synchronized (statsLock) {
            emaLatencyMs = 0f;
            audioSyncEmaMs = 0f;
            liveNativeFps = 0f;
            statsWindowStartNs = 0L;
            statsWindowFrames = 0;
            lastAudioSyncUpdateMs = 0L;
        }
        android.opengl.Matrix.setIdentityM(sbsMatrix, 0);

        st.setOnFrameAvailableListener(tex -> onSbsSurfaceFrame(session, tex), gl);

        Log.i(TAG, "Enabling B3110 Mono2Stereo sid=" + sid
            + " source=" + plan.sourceWidth + "x" + plan.sourceHeight
            + " dec=" + plan.inputWidth + "x" + plan.inputHeight
            + " sbs=" + plan.outputWidth + "x" + plan.outputHeight
            + " fps=" + owner.frameRate + " hdr10Bit=" + expectsTenBit
            + " mode=" + resolveNativeStereoMode(strength));

        controlHandler.post(() -> startSessionOnControlThread(session));
        return true;
    }

    /** Called on VideoOutput's GL thread. */
    void disable(boolean restoreVideoSurface, boolean emitStopped) {
        disableInternal(restoreVideoSurface, emitStopped);
    }

    private void disableInternal(boolean restoreVideoSurface, boolean emitStopped) {
        Session old = activeSession;
        if (old == null) return;
        activeSession = null;
        hasSbsFrame = false;
        readySent = false;
        sbsDataSpace = 0;
        currentAudioSyncDelayMs = 0;
        synchronized (statsLock) {
            audioSyncEmaMs = 0f;
            lastAudioSyncUpdateMs = 0L;
        }
        SpatialAudio.setSyncDelayMs(0);

        if (old.closed.compareAndSet(false, true)) {
            try { old.sbsTexture.setOnFrameAvailableListener(null); } catch (Throwable ignored) {}
            boolean swappedBack = restoreVideoSurface && old.owner != null && old.owner.live;
            ImageReader reader = old.imageReader;
            Handler rh = old.readerHandler;
            if (reader != null) {
                if (swappedBack && rh != null) {
                    try {
                        reader.setOnImageAvailableListener(ir -> {
                            try {
                                Image img = ir.acquireNextImage();
                                if (img != null) img.close();
                            } catch (Throwable ignored) {}
                        }, rh);
                    } catch (Throwable ignored) {}
                } else {
                    try { reader.setOnImageAvailableListener(null, null); } catch (Throwable ignored) {}
                }
            }
            if (swappedBack) {
                callbacks.onSwapVideoSurface(old.owner, null);
            }
            controlHandler.post(() -> teardownSessionOnControlThread(old, swappedBack));
            if (emitStopped) {
                callbacks.onStopped(old.owner);
            }
        }
    }

    /** Called on VideoOutput's GL thread on seek / discontinuity. */
    void onSeek() {
        Session cur = activeSession;
        if (cur == null || cur.closed.get()) return;
        cur.pendingSeek = true;
        cur.dv5Epoch.incrementAndGet();
        cur.seekMinIndex = Math.max(cur.lastSubmittedIndex.get() - 2, 0);
        Handler rh = cur.readerHandler;
        if (rh != null) {
            rh.removeCallbacks(cur.pausedResubmitTask);
        }
        cur.releaseRetainedFrame();
        controlHandler.post(() -> {
            if (cur.closed.get()) return;
            NativeRuntime.resetQueue(cur);
            int cleared = cur.drainPendingImages();
            Log.i(TAG, "Mono2Stereo seek reset minIdx=" + cur.seekMinIndex + " cleared=" + cleared);
        });
    }

    void dispose() {
        disableInternal(false, false);
        controlThread.quitSafely();
    }

    String formatStatus(float observedFlatHz, int flatWidth, int flatHeight) {
        Session cur = activeSession;
        float lat, fps;
        synchronized (statsLock) {
            lat = emaLatencyMs;
            fps = liveNativeFps;
        }
        int activeFlag = cur != null ? 1 : 0;
        int readyFlag = (cur != null && hasSbsFrame) ? 1 : 0;
        String sbsDim = cur != null ? (cur.plan.outputWidth + "x" + cur.plan.outputHeight) : "0x0";
        return String.format(Locale.ROOT,
            "active=%d ready=%d backend=PicoMono2Stereo profile=B3110-HTP-V81 model=%s sbs=%s mode=%.2f "
                + "inferMs=%.1f depthFps=%.1f syncDelayMs=%d flatHz=%.1f flat=%dx%d err=%s",
            activeFlag, readyFlag, NativeRuntime.modelVersion(), sbsDim, resolveVideoStereoMode(strength, cur != null && cur.extreme),
            lat, fps, currentAudioSyncDelayMs, observedFlatHz, flatWidth, flatHeight,
            lastFailureReason != null ? lastFailureReason : "");
    }

    private void startSessionOnControlThread(Session session) {
        if (session.closed.get()) {
            releaseGlResourcesLater(session);
            return;
        }
        int rc = NativeRuntime.registerSession(
            appContext, session, session.sbsSurface, session.plan.outputWidth, session.plan.outputHeight);
        if (rc != 0 || session.closed.get()) {
            if (rc == 0) {
                NativeRuntime.unregisterSession(session);
            }
            if (!session.closed.get()) {
                String reason = describeInitError(rc);
                if (rc == -1001 || rc == -1002) {
                    permanentlyUnavailable = true;
                }
                lastFailureReason = reason;
                Log.w(TAG, "B3110 Mono2Stereo init failed (" + reason + "), falling back to ZipDepth");
                gl.post(() -> {
                    if (activeSession == session) {
                        disableInternal(false, false);
                        callbacks.onFallbackToZipDepth(session.owner, reason);
                    }
                });
            } else {
                releaseGlResourcesLater(session);
            }
            return;
        }
        session.registered = true;

        try {
            HandlerThread rt = new HandlerThread("ABPlayerMono2StereoIn");
            rt.start();
            Handler rh = new Handler(rt.getLooper());
            ImageReader reader = ImageReader.newInstance(
                session.plan.inputWidth,
                session.plan.inputHeight,
                PIXEL_FORMAT_PRIVATE,
                IMAGE_READER_MAX_IMAGES,
                IMAGE_READER_USAGE
            );
            Surface inSurface = reader.getSurface();
            session.readerThread = rt;
            session.readerHandler = rh;
            session.imageReader = reader;
            session.inputSurface = inSurface;
            reader.setOnImageAvailableListener(session::onImageAvailable, rh);

            if (session.closed.get()) {
                teardownSessionOnControlThread(session, false);
                return;
            }
            gl.post(() -> {
                if (activeSession == session && !session.closed.get() && session.owner.live) {
                    callbacks.onSwapVideoSurface(session.owner, inSurface);
                }
            });
        } catch (Throwable err) {
            Log.e(TAG, "Failed to create Mono2Stereo ImageReader", err);
            lastFailureReason = "ImageReader init failed: " + err.getClass().getSimpleName();
            teardownSessionOnControlThread(session, false);
            gl.post(() -> {
                if (activeSession == session) {
                    disableInternal(false, false);
                    callbacks.onFallbackToZipDepth(session.owner, lastFailureReason);
                }
            });
        }
    }

    private void teardownSessionOnControlThread(Session session, boolean awaitMainSurfaceSwap) {
        if (session.registered) {
            session.registered = false;
            NativeRuntime.unregisterSession(session);
        }
        final Handler rh = session.readerHandler;
        final HandlerThread rt = session.readerThread;
        Runnable closeReader = () -> {
            if (rh != null) {
                rh.removeCallbacks(session.pausedResubmitTask);
            }
            ImageReader reader = session.imageReader;
            session.imageReader = null;
            if (reader != null) {
                try { reader.setOnImageAvailableListener(null, null); } catch (Throwable ignored) {}
            }
            session.releaseRetainedFrame();
            session.drainPendingImages();
            if (reader != null) {
                try { reader.close(); } catch (Throwable ignored) {}
            }
            Surface inSurf = session.inputSurface;
            session.inputSurface = null;
            if (inSurf != null) {
                try { inSurf.release(); } catch (Throwable ignored) {}
            }
            if (rt != null) {
                rt.quitSafely();
            }
            releaseGlResourcesLater(session);
        };
        Runnable dispatchClose = () -> {
            if (rh != null && rt != null && rt.isAlive()) {
                if (!rh.post(closeReader)) closeReader.run();
            } else {
                closeReader.run();
            }
        };
        if (awaitMainSurfaceSwap) {
            try {
                Looper mainLooper = Looper.getMainLooper();
                if (mainLooper != null) {
                    new Handler(mainLooper).post(dispatchClose);
                    return;
                }
            } catch (Throwable ignored) {}
        }
        dispatchClose.run();
    }

    private void releaseGlResourcesLater(Session session) {
        gl.post(() -> {
            boolean hasGl = callbacks.ensureGlCurrent();
            try { session.sbsSurface.release(); } catch (Throwable ignored) {}
            try { session.sbsTexture.release(); } catch (Throwable ignored) {}
            if (hasGl && session.sbsTextureId != 0) {
                try { glDeleteTextures(1, new int[] { session.sbsTextureId }, 0); } catch (Throwable ignored) {}
            }
        });
    }

    private void onSbsSurfaceFrame(Session session, SurfaceTexture tex) {
        if (activeSession != session || session.closed.get()) return;
        if (!callbacks.ensureGlCurrent()) return;
        try {
            tex.updateTexImage();
            tex.getTransformMatrix(sbsMatrix);
            if (Build.VERSION.SDK_INT >= 33) {
                int ds = tex.getDataSpace();
                sbsDataSpace = ds;
                int actual = DataSpace.getTransfer(ds);
                if (actual == DataSpace.TRANSFER_ST2084) {
                    sbsHdrTransfer = 1;
                } else if (actual == DataSpace.TRANSFER_HLG) {
                    sbsHdrTransfer = 2;
                } else if (actual != DataSpace.TRANSFER_UNSPECIFIED) {
                    sbsHdrTransfer = 0;
                } else {
                    sbsHdrTransfer = session.owner.hdrTransfer;
                }
            } else {
                sbsHdrTransfer = session.owner.hdrTransfer;
            }
            session.owner.dataSpace = sbsDataSpace;
            session.owner.hdrTransfer = sbsHdrTransfer;

            long outTsNs = tex.getTimestamp();
            long mediaMs = session.resolveMediaMs(outTsNs);
            boolean firstFrame = !hasSbsFrame;
            hasSbsFrame = true;
            if (firstFrame) {
                Log.i(TAG, "Mono2Stereo first SBS frame sbs=" + session.plan.outputWidth + "x" + session.plan.outputHeight
                    + " dataSpace=0x" + Integer.toHexString(sbsDataSpace) + " hdrTransfer=" + sbsHdrTransfer);
            }
            if (!readySent) {
                readySent = true;
                currentAudioSyncDelayMs = DEFAULT_AUDIO_SYNC_DELAY_MS;
                synchronized (statsLock) {
                    lastAudioSyncUpdateMs = SystemClock.elapsedRealtime();
                }
                SpatialAudio.setSyncDelayMs(currentAudioSyncDelayMs);
                callbacks.onReady(session.owner, "PicoMono2Stereo", "B3110-HTP-V81", currentAudioSyncDelayMs);
            }
            callbacks.onSbsFrameAvailable(session.owner, mediaMs);
        } catch (Throwable err) {
            Log.w(TAG, "Mono2Stereo SBS frame update failed: " + err.getMessage());
        }
    }

    static int nextAudioSyncDelayMs(int currentDelayMs, float smoothedLatencyMs, long elapsedSinceUpdateMs) {
        if (currentDelayMs <= 0 || !Float.isFinite(smoothedLatencyMs)) return -1;
        if (elapsedSinceUpdateMs >= 0L && elapsedSinceUpdateMs < AUDIO_SYNC_UPDATE_COOLDOWN_MS) return -1;
        int desiredDelay = Math.max(35, Math.min(120, Math.round(smoothedLatencyMs)));
        int delta = desiredDelay - currentDelayMs;
        if (Math.abs(delta) < AUDIO_SYNC_HYSTERESIS_MS) return -1;
        int step = Math.max(-AUDIO_SYNC_MAX_STEP_MS, Math.min(AUDIO_SYNC_MAX_STEP_MS, delta));
        return currentDelayMs + step;
    }

    private void recordProcessedSample(float latencyMs, long nowNs, boolean extreme) {
        int updatedDelay = -1;
        synchronized (statsLock) {
            emaLatencyMs = emaLatencyMs <= 0f ? latencyMs : (emaLatencyMs * 0.85f + latencyMs * 0.15f);
            audioSyncEmaMs = audioSyncEmaMs <= 0f
                ? latencyMs
                : (audioSyncEmaMs * (1f - AUDIO_SYNC_EMA_ALPHA) + latencyMs * AUDIO_SYNC_EMA_ALPHA);
            if (statsWindowStartNs == 0L) statsWindowStartNs = nowNs;
            statsWindowFrames++;
            long elapsedNs = nowNs - statsWindowStartNs;
            if (elapsedNs >= 100_000_000L) {
                liveNativeFps = statsWindowFrames * 1_000_000_000f / (float) elapsedNs;
            }
            if (elapsedNs >= 500_000_000L) {
                statsWindowStartNs = nowNs;
                statsWindowFrames = 0;
            }
            long nowMs = SystemClock.elapsedRealtime();
            if (readySent && currentAudioSyncDelayMs > 0) {
                long sinceUpdateMs = lastAudioSyncUpdateMs > 0L ? Math.max(0L, nowMs - lastAudioSyncUpdateMs) : AUDIO_SYNC_UPDATE_COOLDOWN_MS;
                int nextDelay = nextAudioSyncDelayMs(currentAudioSyncDelayMs, audioSyncEmaMs, sinceUpdateMs);
                if (nextDelay >= 0) {
                    currentAudioSyncDelayMs = nextDelay;
                    lastAudioSyncUpdateMs = nowMs;
                    updatedDelay = nextDelay;
                }
            }
            if (nowMs - lastDiagLogMs >= 3000L) {
                lastDiagLogMs = nowMs;
                Log.i(TAG, String.format(Locale.ROOT,
                    "Mono2Stereo stats inferMs=%.1f nativeFps=%.1f mode=%.2f syncDelayMs=%d",
                    emaLatencyMs, liveNativeFps, resolveVideoStereoMode(strength, extreme), currentAudioSyncDelayMs));
            }
        }
        if (updatedDelay >= 0) {
            SpatialAudio.setSyncDelayMs(updatedDelay);
        }
    }

    private void handleSubmitError(Session session, int code) {
        if (session.closed.get()) return;
        long nowMs = SystemClock.elapsedRealtime();
        if (nowMs - session.lastErrorLogMs >= 2000L) {
            session.lastErrorLogMs = nowMs;
            Log.w(TAG, "Mono2Stereo submit error code=" + code);
        }
        if (code == -3 || (++session.consecutiveSubmitErrors >= MAX_CONSECUTIVE_SUBMIT_ERRORS && !readySent)) {
            String reason = "native submit error " + code;
            lastFailureReason = reason;
            gl.post(() -> {
                if (activeSession == session) {
                    disableInternal(true, false);
                    callbacks.onFallbackToZipDepth(session.owner, reason);
                }
            });
        }
    }

    private static float resolveAlgorithmFrameRate(float fps, FrameRateSource source) {
        float valid = Float.isFinite(fps) && fps > 0f ? fps : 30f;
        switch (source) {
            case DECODER_TRACK:
                return Math.min(valid, 60f);
            case TIMESTAMP_STATISTICS:
                return Float.isFinite(fps) && fps > 0f ? -Math.min(fps, 60f) : -30f;
            default:
                return -30f;
        }
    }

    private static int resolveDataSpace(int dataSpace, int transferHint, boolean bt2020Hint) {
        if (dataSpace != 0) return dataSpace;
        if (Build.VERSION.SDK_INT < 33) return 0;
        int transfer;
        if (transferHint == MediaFormat.COLOR_TRANSFER_ST2084) {
            transfer = DataSpace.TRANSFER_ST2084;
        } else if (transferHint == MediaFormat.COLOR_TRANSFER_HLG) {
            transfer = DataSpace.TRANSFER_HLG;
        } else {
            return 0;
        }
        int standard = bt2020Hint ? DataSpace.STANDARD_BT2020 : DataSpace.STANDARD_BT709;
        return standard | transfer | DataSpace.RANGE_FULL;
    }

    private static String buildMetadataJson(
        long timestampNs,
        Rect cropRect,
        int dataSpace,
        Integer transform,
        float sourceFps,
        FrameRateSource fpsSource,
        int transferHint,
        boolean bt2020Hint,
        JSONObject staticHdrMetadata
    ) {
        try {
            JSONObject root = new JSONObject();
            root.put("display_timestamp", timestampNs);
            if (sourceFps > 0f) {
                root.put("source_frame_rate", (double) sourceFps);
                root.put("source_frame_rate_source", fpsSource.name());
            }
            if (transform != null) {
                root.put("transform", transform.intValue());
            }
            if (cropRect != null) {
                root.put("crop_rect", new JSONObject()
                    .put("left", cropRect.left)
                    .put("top", cropRect.top)
                    .put("right", cropRect.right)
                    .put("bottom", cropRect.bottom));
            }
            int ds = resolveDataSpace(dataSpace, transferHint, bt2020Hint);
            if (ds != 0 && Build.VERSION.SDK_INT >= 33) {
                root.put("data_space", ds);
                int transfer = ds & DATASPACE_TRANSFER_MASK;
                String hdrType = transfer == DataSpace.TRANSFER_ST2084 ? "HDR10"
                    : (transfer == DataSpace.TRANSFER_HLG ? "HLG" : "SDR");
                JSONObject hdr = new JSONObject().put("type", hdrType);
                if ("HDR10".equals(hdrType) && staticHdrMetadata != null) {
                    hdr.put("static_metadata", staticHdrMetadata);
                }
                root.put("hdr", hdr);
            }
            return root.toString();
        } catch (Throwable err) {
            return "{\"display_timestamp\":" + timestampNs + "}";
        }
    }

    private static Integer readImageTransform(Image image) {
        if (!imageTransformResolved) {
            imageTransformResolved = true;
            try {
                Method m = Image.class.getDeclaredMethod("getTransform");
                m.setAccessible(true);
                imageTransformMethod = m;
            } catch (Throwable ignored) {}
        }
        Method m = imageTransformMethod;
        if (m == null) return null;
        try {
            Object v = m.invoke(image);
            return v instanceof Integer ? (Integer) v : null;
        } catch (Throwable ignored) {
            return null;
        }
    }

    private static void applySurfaceTextureBufferFormat(SurfaceTexture st, int format) {
        if (!surfaceTextureBufferFormatResolved) {
            synchronized (PicoMono2StereoPipeline.class) {
                if (!surfaceTextureBufferFormatResolved) {
                    try {
                        Method m = SurfaceTexture.class.getDeclaredMethod("setDefaultBufferFormat", int.class);
                        m.setAccessible(true);
                        surfaceTextureBufferFormatMethod = m;
                    } catch (Throwable err) {
                        Log.w(TAG, "SurfaceTexture.setDefaultBufferFormat unavailable: " + err.getMessage());
                    }
                    surfaceTextureBufferFormatResolved = true;
                }
            }
        }
        Method m = surfaceTextureBufferFormatMethod;
        if (m == null) return;
        try {
            m.invoke(st, format);
        } catch (Throwable err) {
            surfaceTextureBufferFormatMethod = null;
            Log.w(TAG, "SurfaceTexture.setDefaultBufferFormat(" + format + ") unavailable: " + err.getMessage());
        }
    }

    private static final class PhotoSession implements RuntimeSession {
        private volatile int expectedFrameIdx = -1;
        private volatile CountDownLatch processedLatch;

        void preparePass(int frameIdx, CountDownLatch latch) {
            this.expectedFrameIdx = frameIdx;
            this.processedLatch = latch;
        }

        @Override
        public void onNativeProcessed(int frameIdx) {
            CountDownLatch latch = processedLatch;
            if (latch != null && frameIdx == expectedFrameIdx) {
                latch.countDown();
            }
        }
    }

    /**
     * Runs B3110 native Mono2Stereo inference on a single Unity RGBA32 photo (bottom-up rows, sRGB)
     * and returns an 8-byte little-endian (sbsW, sbsH) header followed by Full-SBS RGBA32 bytes
     * (bottom-up rows, sRGB). Returns null if B3110 Mono2Stereo is unavailable, busy with a video
     * session, or inference fails so the caller can fall back cleanly to ZipDepth.
     */
    static byte[] inferPhotoSbs(Context context, byte[] rgbaBytes, int width, int height, float strength) {
        if (context == null || rgbaBytes == null || !isSupportedOnDevice(context)) return null;
        if (width < MIN_MONO2STEREO_DIM || height < MIN_MONO2STEREO_DIM
            || width > MAX_PHOTO_INPUT_DIM || height > MAX_PHOTO_INPUT_DIM
            || (width & 1) != 0 || (height & 1) != 0) {
            return null;
        }
        long expectedBytes = (long) width * (long) height * 4L;
        if (rgbaBytes.length < expectedBytes) return null;

        synchronized (PHOTO_LOCK) {
            if (NativeRuntime.hasActiveSession()) {
                Log.w(TAG, "Skipping photo Mono2Stereo: active video session owns runtime");
                return null;
            }
            long startMs = SystemClock.elapsedRealtime();
            final int sbsW = width * 2;
            final int sbsH = height;
            final float stereoMode = resolveNativeStereoMode(strength);

            HandlerThread cbThread = null;
            EGLDisplay eglDpy = EGL14.EGL_NO_DISPLAY;
            EGLContext eglCtx = EGL14.EGL_NO_CONTEXT;
            EGLSurface pbufSurf = EGL14.EGL_NO_SURFACE;
            EGLSurface inputEglSurf = EGL14.EGL_NO_SURFACE;
            int srcTexId = 0;
            int sbsTexId = 0;
            int outTexId = 0;
            int outFboId = 0;
            int prog2d = 0;
            int progOes = 0;
            SurfaceTexture sbsSt = null;
            Surface sbsSurf = null;
            ImageReader reader = null;
            PhotoSession photoSession = new PhotoSession();
            boolean registered = false;
            Image activeImage = null;
            HardwareBuffer activeHb = null;

            try {
                cbThread = new HandlerThread("ABPlayerMono2StereoPhotoCb");
                cbThread.start();
                Handler cbHandler = new Handler(cbThread.getLooper());

                eglDpy = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY);
                if (eglDpy == EGL14.EGL_NO_DISPLAY) return null;
                int[] vers = new int[2];
                if (!EGL14.eglInitialize(eglDpy, vers, 0, vers, 1)) return null;

                int[] cfgAttrs = {
                    EGL14.EGL_RENDERABLE_TYPE, EGL_OPENGL_ES3_BIT,
                    EGL14.EGL_SURFACE_TYPE, EGL14.EGL_PBUFFER_BIT | EGL14.EGL_WINDOW_BIT,
                    EGL14.EGL_RED_SIZE, 8,
                    EGL14.EGL_GREEN_SIZE, 8,
                    EGL14.EGL_BLUE_SIZE, 8,
                    EGL14.EGL_ALPHA_SIZE, 8,
                    EGL14.EGL_NONE
                };
                EGLConfig[] cfgs = new EGLConfig[1];
                int[] numCfgs = new int[1];
                if (!EGL14.eglChooseConfig(eglDpy, cfgAttrs, 0, cfgs, 0, 1, numCfgs, 0)
                    || numCfgs[0] <= 0 || cfgs[0] == null) {
                    return null;
                }
                EGLConfig eglCfg = cfgs[0];
                int[] ctxAttrs = { EGL14.EGL_CONTEXT_CLIENT_VERSION, 3, EGL14.EGL_NONE };
                eglCtx = EGL14.eglCreateContext(eglDpy, eglCfg, EGL14.EGL_NO_CONTEXT, ctxAttrs, 0);
                if (eglCtx == null || eglCtx == EGL14.EGL_NO_CONTEXT) return null;

                int[] pbufAttrs = { EGL14.EGL_WIDTH, 1, EGL14.EGL_HEIGHT, 1, EGL14.EGL_NONE };
                pbufSurf = EGL14.eglCreatePbufferSurface(eglDpy, eglCfg, pbufAttrs, 0);
                if (pbufSurf == null || pbufSurf == EGL14.EGL_NO_SURFACE) return null;
                if (!EGL14.eglMakeCurrent(eglDpy, pbufSurf, pbufSurf, eglCtx)) return null;

                int[] texIds = new int[2];
                glGenTextures(2, texIds, 0);
                srcTexId = texIds[0];
                sbsTexId = texIds[1];

                glBindTexture(GL_TEXTURE_2D, srcTexId);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
                glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
                ByteBuffer srcBuf = ByteBuffer.allocateDirect((int) expectedBytes);
                srcBuf.put(rgbaBytes, 0, (int) expectedBytes);
                srcBuf.flip();
                glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, srcBuf);

                glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, sbsTexId);
                glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
                glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
                glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
                glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);

                sbsSt = new SurfaceTexture(sbsTexId);
                sbsSt.setDefaultBufferSize(sbsW, sbsH);
                applySurfaceTextureBufferFormat(sbsSt, PixelFormat.RGBA_8888);
                sbsSurf = new Surface(sbsSt);

                int regRc = NativeRuntime.registerPhotoSession(context, photoSession, sbsSurf, sbsW, sbsH);
                if (regRc != 0) {
                    Log.w(TAG, "Photo Mono2Stereo register failed rc=" + regRc);
                    return null;
                }
                registered = true;

                final AtomicReference<CountDownLatch> outLatchRef = new AtomicReference<>();
                sbsSt.setOnFrameAvailableListener(st -> {
                    CountDownLatch l = outLatchRef.get();
                    if (l != null) l.countDown();
                }, cbHandler);

                reader = ImageReader.newInstance(
                    width, height, PixelFormat.RGBA_8888, 3,
                    HardwareBuffer.USAGE_GPU_SAMPLED_IMAGE | HardwareBuffer.USAGE_GPU_COLOR_OUTPUT
                );
                final AtomicReference<CountDownLatch> imgLatchRef = new AtomicReference<>();
                reader.setOnImageAvailableListener(r -> {
                    CountDownLatch l = imgLatchRef.get();
                    if (l != null) l.countDown();
                }, cbHandler);

                inputEglSurf = EGL14.eglCreateWindowSurface(
                    eglDpy, eglCfg, reader.getSurface(), new int[] { EGL14.EGL_NONE }, 0);
                if (inputEglSurf == null || inputEglSurf == EGL14.EGL_NO_SURFACE) return null;

                prog2d = buildPhotoProgram(PHOTO_VS, PHOTO_FS_2D);
                progOes = buildPhotoProgram(PHOTO_VS, PHOTO_FS_OES);
                if (prog2d == 0 || progOes == 0) return null;

                FloatBuffer quadBuf = ByteBuffer.allocateDirect(8 * 4)
                    .order(ByteOrder.nativeOrder()).asFloatBuffer();
                quadBuf.put(new float[] { -1f, -1f, 1f, -1f, -1f, 1f, 1f, 1f }).position(0);

                Rect cropRect = new Rect(0, 0, width, height);
                float[] oesMatrix = new float[16];
                android.opengl.Matrix.setIdentityM(oesMatrix, 0);

                // Pass 0 resets the recurrent hidden state (seek=1); pass 1 refines on the same static frame.
                for (int pass = 0; pass < 2; pass++) {
                    CountDownLatch imgLatch = new CountDownLatch(1);
                    imgLatchRef.set(imgLatch);
                    if (!EGL14.eglMakeCurrent(eglDpy, inputEglSurf, inputEglSurf, eglCtx)) return null;
                    glBindFramebuffer(GL_FRAMEBUFFER, 0);
                    glViewport(0, 0, width, height);
                    drawPhotoQuad(prog2d, GL_TEXTURE_2D, srcTexId, null, quadBuf);
                    if (!EGL14.eglSwapBuffers(eglDpy, inputEglSurf)) return null;

                    if (!imgLatch.await(1500, TimeUnit.MILLISECONDS)) {
                        Log.w(TAG, "Photo Mono2Stereo input ImageReader timeout pass=" + pass);
                        return null;
                    }
                    activeImage = reader.acquireLatestImage();
                    if (activeImage == null) return null;
                    activeHb = activeImage.getHardwareBuffer();
                    if (activeHb == null || activeHb.isClosed()) return null;

                    int frameIdx = NativeRuntime.nextFrameIndex();
                    CountDownLatch procLatch = new CountDownLatch(1);
                    CountDownLatch outLatch = new CountDownLatch(1);
                    photoSession.preparePass(frameIdx, procLatch);
                    outLatchRef.set(outLatch);

                    long tsNs = 1_000_000_000L + pass * 33_333_333L;
                    String metaJson = buildMetadataJson(
                        tsNs, cropRect, 0, null, 30.0f, FrameRateSource.DECODER_TRACK, 0, false, null);
                    int submitRc = NativeRuntime.submit(
                        photoSession, frameIdx, width, height, stereoMode,
                        pass == 0 ? 1 : 0, 0, 30.0f, activeHb, metaJson);
                    if (submitRc < 0) {
                        Log.w(TAG, "Photo Mono2Stereo submit failed rc=" + submitRc + " pass=" + pass);
                        return null;
                    }
                    boolean procOk = procLatch.await(4000, TimeUnit.MILLISECONDS);
                    boolean outOk = outLatch.await(4000, TimeUnit.MILLISECONDS);
                    if (!procOk || !outOk) {
                        Log.w(TAG, "Photo Mono2Stereo timeout pass=" + pass + " procOk=" + procOk + " outOk=" + outOk);
                        return null;
                    }
                    try { activeHb.close(); } catch (Throwable ignored) {}
                    activeHb = null;
                    try { activeImage.close(); } catch (Throwable ignored) {}
                    activeImage = null;

                    if (!EGL14.eglMakeCurrent(eglDpy, pbufSurf, pbufSurf, eglCtx)) return null;
                    sbsSt.updateTexImage();
                    sbsSt.getTransformMatrix(oesMatrix);
                }

                int[] fboIds = new int[1];
                int[] outTexIds = new int[1];
                glGenFramebuffers(1, fboIds, 0);
                glGenTextures(1, outTexIds, 0);
                outFboId = fboIds[0];
                outTexId = outTexIds[0];

                glBindTexture(GL_TEXTURE_2D, outTexId);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
                glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, sbsW, sbsH, 0, GL_RGBA, GL_UNSIGNED_BYTE, null);

                glBindFramebuffer(GL_FRAMEBUFFER, outFboId);
                glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, outTexId, 0);
                if (glCheckFramebufferStatus(GL_FRAMEBUFFER) != GL_FRAMEBUFFER_COMPLETE) return null;

                glViewport(0, 0, sbsW, sbsH);
                drawPhotoQuad(progOes, GLES11Ext.GL_TEXTURE_EXTERNAL_OES, sbsTexId, oesMatrix, quadBuf);
                glFinish();

                int outPixelBytes = sbsW * sbsH * 4;
                ByteBuffer readBuf = ByteBuffer.allocateDirect(outPixelBytes);
                glPixelStorei(GL_PACK_ALIGNMENT, 1);
                glReadPixels(0, 0, sbsW, sbsH, GL_RGBA, GL_UNSIGNED_BYTE, readBuf);

                byte[] packet = new byte[8 + outPixelBytes];
                packet[0] = (byte) (sbsW & 0xff);
                packet[1] = (byte) ((sbsW >>> 8) & 0xff);
                packet[2] = (byte) ((sbsW >>> 16) & 0xff);
                packet[3] = (byte) ((sbsW >>> 24) & 0xff);
                packet[4] = (byte) (sbsH & 0xff);
                packet[5] = (byte) ((sbsH >>> 8) & 0xff);
                packet[6] = (byte) ((sbsH >>> 16) & 0xff);
                packet[7] = (byte) ((sbsH >>> 24) & 0xff);
                readBuf.rewind();
                readBuf.get(packet, 8, outPixelBytes);

                long elapsedMs = SystemClock.elapsedRealtime() - startMs;
                Log.i(TAG, "Photo Mono2Stereo ok in=" + width + "x" + height
                    + " sbs=" + sbsW + "x" + sbsH + " mode=" + stereoMode + " elapsedMs=" + elapsedMs);
                return packet;
            } catch (Throwable err) {
                Log.w(TAG, "Photo Mono2Stereo inference failed: " + err.getMessage(), err);
                return null;
            } finally {
                if (registered) {
                    NativeRuntime.unregisterSession(photoSession);
                }
                if (activeHb != null) {
                    try { activeHb.close(); } catch (Throwable ignored) {}
                }
                if (activeImage != null) {
                    try { activeImage.close(); } catch (Throwable ignored) {}
                }
                if (reader != null) {
                    try { reader.setOnImageAvailableListener(null, null); } catch (Throwable ignored) {}
                }
                if (sbsSt != null) {
                    try { sbsSt.setOnFrameAvailableListener(null); } catch (Throwable ignored) {}
                }
                if (eglDpy != EGL14.EGL_NO_DISPLAY && eglCtx != EGL14.EGL_NO_CONTEXT && pbufSurf != EGL14.EGL_NO_SURFACE) {
                    try {
                        if (EGL14.eglMakeCurrent(eglDpy, pbufSurf, pbufSurf, eglCtx)) {
                            if (outFboId != 0) glDeleteFramebuffers(1, new int[] { outFboId }, 0);
                            if (outTexId != 0) glDeleteTextures(1, new int[] { outTexId }, 0);
                            if (srcTexId != 0) glDeleteTextures(1, new int[] { srcTexId }, 0);
                            if (sbsTexId != 0) glDeleteTextures(1, new int[] { sbsTexId }, 0);
                            if (prog2d != 0) glDeleteProgram(prog2d);
                            if (progOes != 0) glDeleteProgram(progOes);
                        }
                    } catch (Throwable ignored) {}
                }
                if (eglDpy != EGL14.EGL_NO_DISPLAY) {
                    try {
                        EGL14.eglMakeCurrent(eglDpy, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT);
                    } catch (Throwable ignored) {}
                    if (inputEglSurf != EGL14.EGL_NO_SURFACE) {
                        try { EGL14.eglDestroySurface(eglDpy, inputEglSurf); } catch (Throwable ignored) {}
                    }
                    if (pbufSurf != EGL14.EGL_NO_SURFACE) {
                        try { EGL14.eglDestroySurface(eglDpy, pbufSurf); } catch (Throwable ignored) {}
                    }
                    if (eglCtx != EGL14.EGL_NO_CONTEXT) {
                        try { EGL14.eglDestroyContext(eglDpy, eglCtx); } catch (Throwable ignored) {}
                    }
                    // Never eglTerminate(EGL_DEFAULT_DISPLAY): Unity and VideoOutput share it process-wide.
                    try { EGL14.eglReleaseThread(); } catch (Throwable ignored) {}
                }
                if (reader != null) {
                    try { reader.close(); } catch (Throwable ignored) {}
                }
                if (sbsSurf != null) {
                    try { sbsSurf.release(); } catch (Throwable ignored) {}
                }
                if (sbsSt != null) {
                    try { sbsSt.release(); } catch (Throwable ignored) {}
                }
                if (cbThread != null) {
                    cbThread.quitSafely();
                }
            }
        }
    }

    private static final String PHOTO_VS =
        "attribute vec2 aPos;\n"
        + "varying vec2 vUv;\n"
        + "void main() {\n"
        + "    vUv = aPos * 0.5 + 0.5;\n"
        + "    gl_Position = vec4(aPos, 0.0, 1.0);\n"
        + "}\n";

    private static final String PHOTO_FS_2D =
        "precision mediump float;\n"
        + "varying vec2 vUv;\n"
        + "uniform sampler2D uTex;\n"
        + "void main() {\n"
        + "    gl_FragColor = texture2D(uTex, vUv);\n"
        + "}\n";

    private static final String PHOTO_FS_OES =
        "#extension GL_OES_EGL_image_external : require\n"
        + "precision mediump float;\n"
        + "varying vec2 vUv;\n"
        + "uniform samplerExternalOES uTex;\n"
        + "uniform mat4 uTexMatrix;\n"
        + "void main() {\n"
        + "    vec2 uv = (uTexMatrix * vec4(vUv, 0.0, 1.0)).xy;\n"
        + "    gl_FragColor = texture2D(uTex, uv);\n"
        + "}\n";

    private static int buildPhotoProgram(String vsSrc, String fsSrc) {
        int vs = compilePhotoShader(GL_VERTEX_SHADER, vsSrc);
        if (vs == 0) return 0;
        int fs = compilePhotoShader(GL_FRAGMENT_SHADER, fsSrc);
        if (fs == 0) {
            glDeleteShader(vs);
            return 0;
        }
        int prog = glCreateProgram();
        glAttachShader(prog, vs);
        glAttachShader(prog, fs);
        glLinkProgram(prog);
        glDeleteShader(vs);
        glDeleteShader(fs);
        int[] status = new int[1];
        glGetProgramiv(prog, GL_LINK_STATUS, status, 0);
        if (status[0] == 0) {
            Log.w(TAG, "Photo shader link failed: " + glGetProgramInfoLog(prog));
            glDeleteProgram(prog);
            return 0;
        }
        return prog;
    }

    private static int compilePhotoShader(int type, String src) {
        int shader = glCreateShader(type);
        glShaderSource(shader, src);
        glCompileShader(shader);
        int[] status = new int[1];
        glGetShaderiv(shader, GL_COMPILE_STATUS, status, 0);
        if (status[0] == 0) {
            Log.w(TAG, "Photo shader compile failed: " + glGetShaderInfoLog(shader));
            glDeleteShader(shader);
            return 0;
        }
        return shader;
    }

    private static void drawPhotoQuad(int prog, int texTarget, int texId, float[] texMatrix, FloatBuffer quad) {
        glUseProgram(prog);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(texTarget, texId);
        int uTex = glGetUniformLocation(prog, "uTex");
        if (uTex >= 0) glUniform1i(uTex, 0);
        if (texMatrix != null) {
            int uMat = glGetUniformLocation(prog, "uTexMatrix");
            if (uMat >= 0) glUniformMatrix4fv(uMat, 1, false, texMatrix, 0);
        }
        int aPos = glGetAttribLocation(prog, "aPos");
        glEnableVertexAttribArray(aPos);
        glVertexAttribPointer(aPos, 2, GL_FLOAT, false, 0, quad);
        glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);
        glDisableVertexAttribArray(aPos);
    }

    private static String describeInitError(int code) {
        switch (code) {
            case -1001: return "B3110 Mono2Stereo model unavailable";
            case -1002: return "B3110 Mono2Stereo native library init failed";
            case -1003: return "B3110 Mono2Stereo output surface setup failed";
            case -1004: return "B3110 Mono2Stereo runtime busy";
            default: return "B3110 Mono2Stereo pipeline start failed (" + code + ")";
        }
    }
}
