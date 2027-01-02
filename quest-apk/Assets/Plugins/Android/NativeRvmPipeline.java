package com.abplayer.xr;

import android.content.Context;
import android.opengl.GLES11Ext;
import android.opengl.GLES30;
import android.os.Build;
import android.os.PowerManager;
import android.util.Log;
import java.io.BufferedInputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.Buffer;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.FloatBuffer;
import java.security.MessageDigest;
import java.util.Locale;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;

import static android.opengl.GLES20.*;

/**
 * PICO Space Pro (B3110) on-device AI portrait matting pipeline (Robust Video Matting / LiteRT)
 * running its GL passes exclusively on VideoOutput's GL thread and LiteRT inference on a dedicated
 * native worker thread (LiteRT XNNPACK on Quest 3/3S, OpenCL FP16 with XNNPACK fallback elsewhere).
 *
 * Key properties:
 *  - On-demand model download into app-private filesDir/rvm/ with HTTPS + final-redirect check,
 *    exact Content-Length & size bounds, FlatBuffers "TFL3" magic verification, optional SHA-256
 *    pinning, corrupt-cache auto-quarantine, and locked atomic .bak replacement.
 *  - Low-resolution downscale + 2-slot non-blocking GLES 3.0 PBO readback + 4-slot frame-exact RGB
 *    history ring so temporal conditioning pairs every mask with its exact source frame.
 *  - Monotonic rvmResetEpoch isolates PBOs, worker jobs, in-flight inferences, and mask slots across
 *    Seek, source switch, projection change, stereo layout change, and quality tier transitions.
 *  - Strict 120 ms mask staleness enforcement during playback + 1200 ms inference stall watchdog.
 *  - Thermal + per-frame inference budget stepped downshift with genuine cadence compute reduction
 *    (High: 1x -> Balanced: 2x -> Eco: 3x -> 220 ms smooth exit) and 15 s step-up cooldown.
 */
final class NativeRvmPipeline {
    private static final String TAG = "ABPlayerRvm";

    static final int STATE_OFF = 0;
    static final int STATE_DOWNLOADING = 1;
    static final int STATE_VERIFYING = 2;
    static final int STATE_LOADING = 3;
    static final int STATE_ACTIVE = 4;
    static final int STATE_DEGRADED = 5;
    static final int STATE_EXITING = 6;
    static final int STATE_ERROR = 7;

    static final int TIER_OFF = 0;
    static final int TIER_HIGH = 1;
    static final int TIER_BALANCED = 2;
    static final int TIER_ECO = 3;

    static final String DEFAULT_MODEL_FILENAME = "rvm_mobilenetv3_fp16.tflite";
    static final String DEFAULT_MODEL_ASSET_PATH = "Rvm/" + DEFAULT_MODEL_FILENAME;
    static final String BUNDLED_MODEL_SHA256 =
        "c0891d70d82a2d60af04d17377437b1648ac7bfb6093a1f33583a20e59ff387a";
    static final String DEFAULT_MODEL_URL = "";

    private static final long MIN_MODEL_BYTES = 1_000_000L;
    private static final long MAX_MODEL_BYTES = 64_000_000L;
    private static final int DOWNLOAD_CONNECT_TIMEOUT_MS = 12_000;
    private static final int DOWNLOAD_READ_TIMEOUT_MS = 20_000;
    private static final int DOWNLOAD_BUFFER_BYTES = 64 * 1024;

    // Thermal & inference budget thresholds (exact mirror of RvmMattingRules.cs)
    private static final int THERMAL_MODERATE_CAP = 2;
    private static final int THERMAL_SEVERE_CAP = 3;
    private static final int THERMAL_CRITICAL_EXIT = 4;
    private static final int BUDGET_WINDOW_SAMPLES = 30;
    private static final float COLD_OUTLIER_CLAMP_MS = 60.0f;
    private static final float CATASTROPHIC_SINGLE_INFER_MS = 120.0f;
    private static final int CONSECUTIVE_CATASTROPHIC_LIMIT = 3;
    private static final float HIGH_BUDGET_MS = 22.0f;
    private static final float BALANCED_BUDGET_MS = 28.0f;
    private static final float ECO_BUDGET_MS = 36.0f;
    static final long QUEST_BALANCED_INTERVAL_MS = 60L;
    static final long QUEST_ECO_INTERVAL_MS = 90L;
    private static final float QUEST_BALANCED_BUDGET_MS = 42.0f;
    private static final float QUEST_ECO_BUDGET_MS = 58.0f;
    private static final float HIGH_MAX_OVERRUN = 0.30f;
    private static final float BALANCED_MAX_OVERRUN = 0.32f;
    private static final float ECO_MAX_OVERRUN = 0.38f;
    private static final float MAX_VSYNC_OVERRUN = 0.30f;
    private static final int BAD_WINDOWS_TO_STEP_DOWN = 2;
    private static final int HEALTHY_WINDOWS_TO_STEP_UP = 3;
    private static final float RECOVERY_BUDGET_FRACTION = 0.68f;
    private static final float RECOVERY_MAX_VSYNC_OVERRUN = 0.08f;
    private static final long STEP_UP_COOLDOWN_NS = 15_000_000_000L;
    private static final long INFER_STALL_TIMEOUT_NS = 1_200_000_000L;

    private static final long FADE_IN_NS = 140_000_000L;
    private static final long SMOOTH_EXIT_NS = 220_000_000L;
    private static final long MAX_MASK_SKEW_US = 120_000L;
    private static final long GRACE_HOLD_MASK_SKEW_US = 320_000L;
    private static final long INITIAL_EPOCH_MASK_HOLD_NS = 110_000_000L;
    private static final long BACKWARD_SEEK_RESET_MS = -40L;
    private static final long FORWARD_DISCONT_RESET_MS = 350L;
    private static final long PBO_TIMEOUT_NS = 220_000_000L;
    private static final long THERMAL_POLL_INTERVAL_NS = 1_000_000_000L;
    private static final long TELEMETRY_LOG_INTERVAL_NS = 3_000_000_000L;
    private static final long UI_TELEMETRY_NOTIFY_INTERVAL_NS = 1_500_000_000L;

    private static final int RGB_RING_SLOTS = 4;
    private static final int MASK_RING_SLOTS = 6;
    private static final int PBO_COUNT = 2;
    private static final int DEFAULT_RING_LEAD_MS = 38;
    private static final int PIPELINE_HEADROOM_MS = 14;
    private static final int DISPLAY_PIPELINE_LOOKAHEAD_MS = 22;
    private static final int MAX_AUDIO_DELAY_MS = 180;

    private static final int NATIVE_STATE_INITIALIZING = 0;
    private static final int NATIVE_STATE_READY = 1;
    private static final int NATIVE_STATE_ERROR = 2;

    private static final ExecutorService DOWNLOAD_EXECUTOR = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "ABPlayerRvmDownload");
        t.setDaemon(true);
        return t;
    });

    private static final ExecutorService DESTROY_EXECUTOR = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "ABPlayerRvmDestroy");
        t.setDaemon(true);
        return t;
    });

    private static final boolean NATIVE_LOADED;
    private static final String NATIVE_LOAD_ERROR;

    static {
        boolean loaded = false;
        String err = "";
        try {
            System.loadLibrary("abplayer_rvm");
            loaded = true;
        } catch (Throwable t) {
            err = t.getMessage() != null ? t.getMessage() : t.getClass().getSimpleName();
            Log.i(TAG, "libabplayer_rvm.so unavailable on this build/device: " + err);
        }
        NATIVE_LOADED = loaded;
        NATIVE_LOAD_ERROR = err;
    }

    private static native long nativeCreateAsync(
        String modelPath,
        String runtimeLibDir,
        String cacheDir,
        String cacheKey,
        int useGpu,
        int gpuPriorityLow,
        int cpuThreads);

    private static native void nativeSetWakeupCallback(long handle, Runnable callback);
    private static native void nativeDestroy(long handle);
    private static native int nativeGetInfo(
        long handle, int[] outInts, float[] outFloats, String[] outStrings);
    private static native int nativeSubmitRgba(
        long handle, ByteBuffer rgbaDirect, int width, int height,
        long frameSeq, long mediaPtsMs, int generation, int flipY);
    private static native void nativeResetRecurrent(long handle, int newGeneration);
    private static native int nativeTryAcquireAlpha(
        long handle, ByteBuffer outAlphaDirect, long[] outLongs, int[] outInts, float[] outFloats);

    interface Listener {
        void onRvmStateChanged(
            String state, int tier, float progress, String backend,
            float inferMs, int audioDelayMs, String detail);
    }

    private static final class MaskEntry {
        int tex;
        int fbo;
        long seq = -1L;
        long ptsUs = -1L;
        int outputGen = -1;
        int resetEpoch = -1;
        int rgbTex;
        boolean valid;
    }

    private static final class RgbSlot {
        int tex;
        int fbo;
        long seq = -1L;
        int resetEpoch = -1;
        boolean valid;
    }

    private static final class VerifiedModelResult {
        final int epoch;
        final File file;
        final String sha256;

        VerifiedModelResult(int epoch, File file, String sha256) {
            this.epoch = epoch;
            this.file = file;
            this.sha256 = sha256 != null ? sha256 : "";
        }
    }

    private static final String QUAD_VS =
        "attribute vec2 aPosition;\n" +
        "varying vec2 vUv;\n" +
        "void main() {\n" +
        "    gl_Position = vec4(aPosition, 0.0, 1.0);\n" +
        "    vUv = aPosition * 0.5 + 0.5;\n" +
        "}\n";

    private static final String DOWNSCALE_OES_FS =
        "#extension GL_OES_EGL_image_external : require\n" +
        "precision highp float;\n" +
        "uniform samplerExternalOES uOesTex;\n" +
        "uniform mat4 uTransform;\n" +
        "varying vec2 vUv;\n" +
        "// COLOR_TRANSFER\n" +
        "void main() {\n" +
        "    vec2 oesUv = (uTransform * vec4(vUv.x, 1.0 - vUv.y, 0.0, 1.0)).xy;\n" +
        "    vec3 rgb = toSdr(texture2D(uOesTex, oesUv).rgb);\n" +
        "    gl_FragColor = vec4(rgb, 1.0);\n" +
        "}\n";

    // Edge-guided + motion-gated temporal EMA alpha matte stabilizer (strictly eye-bounded for SBS/OU VR180)
    private static final String CONDITION_ALPHA_FS =
        "precision highp float;\n" +
        "uniform sampler2D uRawMask;\n" +
        "uniform sampler2D uPrevMask;\n" +
        "uniform sampler2D uCurrRgb;\n" +
        "uniform sampler2D uPrevRgb;\n" +
        "uniform vec2 uTexel;\n" +
        "uniform float uLayout;\n" +
        "uniform float uHasPrev;\n" +
        "varying vec2 vUv;\n" +
        "float tapMask(vec2 uv, vec2 lo, vec2 hi) {\n" +
        "    return texture2D(uRawMask, clamp(uv, lo, hi)).r;\n" +
        "}\n" +
        "void main() {\n" +
        "    vec2 eyeSize = uLayout < 0.5 ? vec2(1.0) : (uLayout < 1.5 ? vec2(0.5, 1.0) : vec2(1.0, 0.5));\n" +
        "    float eye = uLayout < 0.5 ? 0.0 : (uLayout < 1.5 ? step(0.5, vUv.x) : step(0.5, vUv.y));\n" +
        "    vec2 lo = (1.0 - eyeSize) * eye + 0.5 * uTexel;\n" +
        "    vec2 hi = (1.0 - eyeSize) * eye + eyeSize - 0.5 * uTexel;\n" +
        "    vec2 p = clamp(vUv, lo, hi);\n" +
        "    vec3 c0 = texture2D(uCurrRgb, p).rgb;\n" +
        "    float m0 = tapMask(p, lo, hi);\n" +
        "    float wSum = 1.0;\n" +
        "    float mSum = m0;\n" +
        "    vec2 offs[4];\n" +
        "    offs[0] = vec2(-uTexel.x, 0.0);\n" +
        "    offs[1] = vec2( uTexel.x, 0.0);\n" +
        "    offs[2] = vec2(0.0, -uTexel.y);\n" +
        "    offs[3] = vec2(0.0,  uTexel.y);\n" +
        "    for (int i = 0; i < 4; i++) {\n" +
        "        vec2 q = clamp(p + offs[i], lo, hi);\n" +
        "        vec3 cq = texture2D(uCurrRgb, q).rgb;\n" +
        "        vec3 dc = cq - c0;\n" +
        "        float w = 0.55 * exp(-dot(dc, dc) * 42.0);\n" +
        "        mSum += tapMask(q, lo, hi) * w;\n" +
        "        wSum += w;\n" +
        "    }\n" +
        "    float spatial = clamp(mSum / max(wSum, 0.001), 0.0, 1.0);\n" +
        "    float outM = spatial;\n" +
        "    if (uHasPrev > 0.5) {\n" +
        "        float prevM = texture2D(uPrevMask, p).r;\n" +
        "        vec3 prevC = texture2D(uPrevRgb, p).rgb;\n" +
        "        vec3 md = c0 - prevC;\n" +
        "        float motion = clamp(length(md) * 5.2 + abs(spatial - prevM) * 2.6, 0.0, 1.0);\n" +
        "        float blendNew = mix(0.45, 0.97, smoothstep(0.04, 0.32, motion));\n" +
        "        outM = mix(prevM, spatial, blendNew);\n" +
        "    }\n" +
        "    gl_FragColor = vec4(outM, outM, outM, 1.0);\n" +
        "}\n";

    private final Context context;
    private final boolean isEs3;
    private final FloatBuffer quad;
    private final String hdrSource;
    private final Listener listener;
    private final Runnable wakeupCallback;

    // Reusable JNI query scratch buffers
    private final int[] infoInts = new int[8];
    private final float[] infoFloats = new float[1];
    private final String[] infoStrings = new String[2];
    private final long[] metaLongs = new long[2];
    private final int[] metaInts = new int[4];
    private final float[] metaFloats = new float[3];

    // Configuration & manifest
    private boolean enabled;
    private boolean exiting;
    private boolean vr180PopOutEnabled = true;
    private float threshold = 0.42f;
    private float edgeSoftness = 0.16f;
    private float foregroundBoost = 0.25f;
    private String modelUrl = DEFAULT_MODEL_URL;
    private String modelSha256 = "";

    // Lifecycle & state
    private int state = STATE_OFF;
    private int currentTier = TIER_BALANCED;
    // Platform budget ceilings (default to Quest 3 / 3S safe downgrade profile; overridable via configurePlatformBudget).
    private int maxAllowedTier = TIER_BALANCED;
    private long minIntervalBalancedNs = QUEST_BALANCED_INTERVAL_MS * 1_000_000L;
    private long minIntervalEcoNs = QUEST_ECO_INTERVAL_MS * 1_000_000L;
    private int thermalModerateCapTier = TIER_ECO;
    private int thermalSevereCapTier = TIER_OFF;
    private int thermalExitLevel = THERMAL_SEVERE_CAP;
    private long lastCaptureIssuedNs = 0L;
    private float downloadProgress = 0f;
    private String backendName = "None";
    private String lastDetail = "";
    private boolean circuitBroken;
    private boolean justBecameReady;
    private float mixWeight = 0f;
    private long mixStartNs = 0L;
    private float mixStartVal = 0f;
    private float mixTargetVal = 0f;

    // Download coordination (atomic epoch + locked file replacement)
    private final Object fileSwapLock = new Object();
    private volatile Future<?> downloadFuture;
    private final AtomicBoolean downloadCancelled = new AtomicBoolean(false);
    private final AtomicInteger downloadSessionEpoch = new AtomicInteger(0);
    private volatile VerifiedModelResult pendingVerifiedModel;
    private volatile String pendingDownloadError;
    private volatile float pendingDownloadProgress = -1f;
    private volatile boolean pendingVerifying;
    private File activeModelFile;
    private boolean activeModelIsInternalCache;

    // Native LiteRT handle & independent reset epoch
    private long engineHandle;
    private int modelInputW = 512;
    private int modelInputH = 288;
    private int modelOutputW = 512;
    private int modelOutputH = 288;
    private int currentOutputGen = 1;
    private int rvmResetEpoch = 1;
    private boolean hasValidMask;
    private boolean lastDrawUsedValidMask;
    private int lastDisplayedMaskTex;
    private int frozenExitMaskTex;
    private boolean needsTemporalReset = true;
    private boolean lastPumpPlaying;

    // Discontinuity, stall watchdog & cadence tracking
    private int lastSubmittedOutputGen = -1;
    private long lastSubmittedPtsMs = -1L;
    private String lastSourceKey = "";
    private int lastProjectionMode = 0;
    private int lastStereoLayout = 0;
    private int cadenceCounter = 0;
    private long lastCapturedSeq = -1L;
    private long pendingInferSinceNs = 0L;
    private boolean inferenceInFlight;
    private long lastMaskCompletedNs = 0L;
    private long epochResetNs = 0L;
    private long firstCaptureInEpochNs = 0L;
    private boolean hasMaskInCurrentEpoch = false;
    private int consecutivePboFailures = 0;
    private static final int MAX_CONSECUTIVE_PBO_FAILURES = 12;

    // Budget & thermal watchdog
    private int lastThermalStatus = 0;
    private long lastThermalPollNs = 0L;
    private float smoothedInferMs = 12.0f;
    private float lastInferMs = 0f;
    private int windowInferSamples = 0;
    private float windowInferSumMs = 0f;
    private float windowInferMaxMs = 0f;
    private int windowInferOverruns = 0;
    private int windowVsyncChecks = 0;
    private int windowVsyncOverruns = 0;
    private int consecutiveBadWindows = 0;
    private int consecutiveHealthyWindows = 0;
    private int consecutiveCatastrophicFrames = 0;
    private long lastStepDownNs = 0L;
    private long lastTelemetryLogNs = 0L;
    private long lastTelemetryNotifyNs = 0L;
    private float lastNotifiedInferMs = -1f;
    private boolean notifiedFirstMaskTelemetry = false;
    private int appliedAudioDelayMs = -1;
    private int lastNotifiedAudioDelayMs = 0;

    // GL resources
    private boolean glShadersReady;
    private boolean glSizeReady;
    private int downscaleProg, downscalePos, downscaleOes, downscaleMat, downscaleHdr;
    private int condProg, condPos, condRaw, condPrevMask, condCurrRgb, condPrevRgb, condTexel, condLayout, condHasPrev;
    private int whiteMaskTex;
    private int inferW = 512;
    private int inferH = 288;
    private final RgbSlot[] rgbRing = new RgbSlot[RGB_RING_SLOTS];
    private int rgbWriteIdx = 0;
    private int rawMaskTex;
    private int rawMaskW, rawMaskH;
    private int maskRingW, maskRingH;
    private ByteBuffer alphaUploadBuf;
    private final MaskEntry[] maskRing = new MaskEntry[MASK_RING_SLOTS];
    private int maskWriteIdx = 0;
    private int lastConditionedMaskIdx = -1;

    // 2-slot async PBO readback + safe unmap copy buffer
    private final int[] pboIds = new int[PBO_COUNT];
    private int pboNextIdx = 0;
    private boolean pboPending = false;
    private int pboActiveIdx = 0;
    private long pboFrameSeq = -1L;
    private long pboPtsMs = -1L;
    private int pboResetEpoch = 0;
    private long pboIssuedNs = 0L;
    private long pboSync = 0L;
    private ByteBuffer pboCopyBuf;
    private ByteBuffer es2ReadbackBuf;

    NativeRvmPipeline(Context context, boolean isEs3, FloatBuffer sharedQuad, String hdrSource,
                      Listener listener, Runnable wakeupCallback) {
        this.context = context.getApplicationContext();
        this.isEs3 = isEs3;
        this.quad = sharedQuad;
        this.hdrSource = hdrSource != null ? hdrSource : "";
        this.listener = listener;
        this.wakeupCallback = wakeupCallback;
        for (int i = 0; i < RGB_RING_SLOTS; i++) rgbRing[i] = new RgbSlot();
        for (int i = 0; i < MASK_RING_SLOTS; i++) maskRing[i] = new MaskEntry();
    }

    boolean isEnabled() { return enabled; }
    boolean isActiveOrExiting() { return enabled || exiting; }
    boolean hasValidMask() { return hasValidMask; }
    boolean hasMaskInCurrentEpoch() { return hasMaskInCurrentEpoch; }
    boolean isVisualMixActive() { return (enabled || exiting) && hasValidMask && mixWeight > 0.001f; }
    boolean isFadeAnimating() { return mixStartNs > 0L && Math.abs(mixWeight - mixTargetVal) > 0.002f; }
    boolean isVr180Enabled() { return vr180PopOutEnabled; }
    int state() { return state; }
    int currentTier() { return currentTier; }
    float threshold() { return threshold; }
    float edgeSoftness() { return edgeSoftness; }
    float foregroundBoost() { return foregroundBoost; }
    float currentMixWeight() { return mixWeight; }
    float lastInferenceMs() { return lastInferMs; }
    float maskTexelX() { return 1f / Math.max(1, maskRingW > 0 ? maskRingW : modelOutputW); }
    float maskTexelY() { return 1f / Math.max(1, maskRingH > 0 ? maskRingH : modelOutputH); }

    boolean consumeJustBecameReady() {
        if (!justBecameReady) return false;
        justBecameReady = false;
        return true;
    }

    void setAppliedAudioDelayMs(int delayMs) {
        appliedAudioDelayMs = Math.max(0, delayMs);
        if (Math.abs(appliedAudioDelayMs - lastNotifiedAudioDelayMs) >= 4
                || (appliedAudioDelayMs == 0 && lastNotifiedAudioDelayMs != 0)) {
            lastNotifiedAudioDelayMs = appliedAudioDelayMs;
            if (state == STATE_ACTIVE || state == STATE_DEGRADED) {
                notifyListener();
            }
        }
    }

    long recommendedDelayNs() {
        // VfiFrameRing projects targetPtsUs at (vsync + 2*vsyncPeriod - leadNs), so add
        // DISPLAY_PIPELINE_LOOKAHEAD_MS (~2 VSyncs at 90Hz) to the inference delay so the
        // mask finishes before the shader samples the held frame.
        int baseMs = computeAudioSyncDelayMs(DEFAULT_RING_LEAD_MS);
        int ms = Math.min(MAX_AUDIO_DELAY_MS, baseMs + DISPLAY_PIPELINE_LOOKAHEAD_MS);
        return ms * 1_000_000L;
    }

    int computeAudioSyncDelayMs(int ringLeadMs) {
        if (!enabled && !exiting) return 0;
        int base = ringLeadMs > 0 ? ringLeadMs : DEFAULT_RING_LEAD_MS;
        int inferLead = Math.round(clampFinite(smoothedInferMs, 0f, 140f, 16f)) + PIPELINE_HEADROOM_MS;
        int delay = Math.max(base, inferLead);
        return Math.max(0, Math.min(MAX_AUDIO_DELAY_MS, delay));
    }

    void setParams(float threshold, float edgeSoftness, float foregroundBoost, boolean vr180PopOut) {
        this.threshold = clampFinite(threshold, 0.05f, 0.85f, 0.42f);
        this.edgeSoftness = clampFinite(edgeSoftness, 0.02f, 0.45f, 0.16f);
        this.foregroundBoost = clampFinite(foregroundBoost, 0.0f, 1.0f, 0.25f);
        this.vr180PopOutEnabled = vr180PopOut;
    }

    void configurePlatformBudget(int maxTier, long balancedMinIntervalMs, long ecoMinIntervalMs,
                                 int moderateCapTier, int severeCapTier, int exitThermalLevel) {
        this.maxAllowedTier = (maxTier == TIER_HIGH || maxTier == TIER_BALANCED || maxTier == TIER_ECO)
            ? maxTier : TIER_BALANCED;
        this.minIntervalBalancedNs = Math.max(0L, balancedMinIntervalMs) * 1_000_000L;
        this.minIntervalEcoNs = Math.max(0L, ecoMinIntervalMs) * 1_000_000L;
        this.thermalModerateCapTier = clampTierToMax(moderateCapTier);
        this.thermalSevereCapTier = clampTierToMax(severeCapTier);
        this.thermalExitLevel = Math.max(THERMAL_MODERATE_CAP, Math.min(THERMAL_CRITICAL_EXIT, exitThermalLevel));
        if (enabled && !exiting && (state == STATE_ACTIVE || state == STATE_DEGRADED)) {
            int cap = maxTierForThermal(lastThermalStatus);
            if (cap == TIER_OFF) {
                circuitBroken = true;
                disable(false, lastThermalStatus >= THERMAL_CRITICAL_EXIT ? "thermal_critical" : "thermal_severe_exit");
            } else if (tierRank(currentTier) > tierRank(cap)) {
                applyTierChange(cap, "platform_cap");
            }
        }
    }

    void setModelManifest(String url, String sha256) {
        if (url == null || url.trim().isEmpty()) {
            this.modelUrl = DEFAULT_MODEL_URL;
        } else {
            String trimmed = url.trim();
            if (isAllowedDownloadUrl(trimmed)) {
                this.modelUrl = trimmed;
            }
        }
        this.modelSha256 = sha256 != null ? sha256.trim() : "";
    }

    String effectiveModelSha256() {
        if (modelSha256 != null && !modelSha256.isEmpty()) return modelSha256;
        return modelUrl.isEmpty() ? BUNDLED_MODEL_SHA256 : "";
    }

    void enable(int outputGeneration, int sourceW, int sourceH, int stereoLayout, int projectionMode, String sourceKey) {
        if (!NATIVE_LOADED) {
            failAndStop("rvm_native_unavailable: " + NATIVE_LOAD_ERROR);
            return;
        }
        if (!isEs3) {
            failAndStop("gles3_required");
            return;
        }
        pollThermalStatus(true);
        if (lastThermalStatus >= thermalExitLevel) {
            failAndStop(lastThermalStatus >= THERMAL_CRITICAL_EXIT ? "thermal_critical" : "thermal_severe_exit");
            return;
        }
        enabled = true;
        exiting = false;
        circuitBroken = false;
        justBecameReady = false;
        resetBudgetCounters();
        lastStepDownNs = 0L;
        currentTier = maxTierForThermal(lastThermalStatus);
        if (currentTier == TIER_OFF) {
            failAndStop(lastThermalStatus >= THERMAL_CRITICAL_EXIT ? "thermal_critical" : "thermal_severe_exit");
            return;
        }
        currentOutputGen = outputGeneration;
        lastProjectionMode = projectionMode;
        lastStereoLayout = stereoLayout;
        lastSourceKey = sourceKey != null ? sourceKey : "";
        pendingInferSinceNs = 0L;
        lastMaskCompletedNs = 0L;
        lastCaptureIssuedNs = 0L;
        consecutivePboFailures = 0;
        lastInferMs = 0f;
        smoothedInferMs = 16.0f;
        lastTelemetryNotifyNs = 0L;
        lastNotifiedInferMs = -1f;
        notifiedFirstMaskTelemetry = false;
        appliedAudioDelayMs = -1;
        lastNotifiedAudioDelayMs = -1;
        updateInferDimensions(sourceW, sourceH, stereoLayout, currentTier);
        bumpResetEpoch();

        if (engineHandle != 0L) {
            nativeResetRecurrent(engineHandle, rvmResetEpoch);
            startMixFade(1.0f, FADE_IN_NS);
            justBecameReady = true;
            transitionState(currentTier == maxAllowedTier ? STATE_ACTIVE : STATE_DEGRADED, "", true);
            return;
        }

        File cached = findValidCachedModel();
        if (cached != null) {
            downloadProgress = 1.0f;
            transitionState(STATE_LOADING, "cached", true);
            startNativeEngine(cached, cached.equals(modelCacheFile()));
        } else if (modelUrl.isEmpty() && hasBundledModelAsset()) {
            startBundledModelExtraction();
        } else if (!modelUrl.isEmpty()) {
            startModelDownload();
        } else {
            failAndStop("bundled_model_missing");
        }
    }

    boolean disable(boolean immediateExit, String reason) {
        cancelModelDownload();
        justBecameReady = false;
        pendingInferSinceNs = 0L;
        if (!enabled && !exiting) {
            bumpResetEpoch();
            destroyNativeEngineAsync();
            appliedAudioDelayMs = 0;
            lastNotifiedAudioDelayMs = 0;
            transitionState(STATE_OFF, reason != null ? reason : "", true);
            return true;
        }
        enabled = false;
        if (immediateExit || !hasValidMask || !lastDrawUsedValidMask || lastDisplayedMaskTex == 0 || mixWeight <= 0.01f) {
            exiting = false;
            mixWeight = 0f;
            hasValidMask = false;
            lastDrawUsedValidMask = false;
            lastDisplayedMaskTex = 0;
            frozenExitMaskTex = 0;
            bumpResetEpoch();
            destroyNativeEngineAsync();
            appliedAudioDelayMs = 0;
            lastNotifiedAudioDelayMs = 0;
            transitionState(STATE_OFF, reason != null ? reason : "", true);
            return true;
        }
        exiting = true;
        frozenExitMaskTex = lastDisplayedMaskTex;
        startMixFade(0.0f, SMOOTH_EXIT_NS);
        transitionState(STATE_EXITING, reason != null ? reason : "smooth_exit", true);
        return false;
    }

    void onDiscontinuity(int newOutputGen, String newSourceKey, int newProjectionMode, int stereoLayout, int srcW, int srcH) {
        currentOutputGen = newOutputGen;
        lastSourceKey = newSourceKey != null ? newSourceKey : "";
        lastProjectionMode = newProjectionMode;
        lastStereoLayout = stereoLayout;
        lastSubmittedOutputGen = newOutputGen;
        lastSubmittedPtsMs = -1L;
        lastCapturedSeq = -1L;
        cadenceCounter = 0;
        pendingInferSinceNs = 0L;
        bumpResetEpoch();
        if (engineHandle != 0L) {
            nativeResetRecurrent(engineHandle, rvmResetEpoch);
        }
        if (enabled && srcW >= 64 && srcH >= 64) {
            updateInferDimensions(srcW, srcH, stereoLayout, currentTier);
        }
    }

    /** Called on GL thread whenever a new decoded OES frame (from VfiFrameRing or SurfaceTexture) arrives. */
    void onFrameArrived(int oesTex, float[] matrix, int hdrTransfer, int srcW, int srcH,
                        int stereoLayout, int projectionMode, long frameSeq, long mediaPtsMs,
                        int outputGen, String sourceKey) {
        if (!enabled || exiting || (state != STATE_ACTIVE && state != STATE_DEGRADED)) return;
        if (engineHandle == 0L || oesTex == 0 || srcW < 64 || srcH < 64) return;
        if (frameSeq == lastCapturedSeq && outputGen == lastSubmittedOutputGen && !needsTemporalReset) return;

        currentOutputGen = outputGen;
        String safeKey = sourceKey != null ? sourceKey : "";
        boolean needReset = needsTemporalReset
            || outputGen != lastSubmittedOutputGen
            || !lastSourceKey.equals(safeKey)
            || projectionMode != lastProjectionMode
            || stereoLayout != lastStereoLayout
            || (lastSubmittedPtsMs >= 0L && mediaPtsMs >= 0L &&
                ((mediaPtsMs - lastSubmittedPtsMs) < BACKWARD_SEEK_RESET_MS ||
                 (mediaPtsMs - lastSubmittedPtsMs) > FORWARD_DISCONT_RESET_MS));
        if (needReset) {
            // Cancel any in-flight PBO BEFORE polling so pre-reset frames are never submitted!
            bumpResetEpoch();
            nativeResetRecurrent(engineHandle, rvmResetEpoch);
            needsTemporalReset = false;
            lastSourceKey = safeKey;
            lastProjectionMode = projectionMode;
            lastStereoLayout = stereoLayout;
            lastSubmittedOutputGen = outputGen;
            cadenceCounter = 0;
            lastCaptureIssuedNs = 0L;
            pendingInferSinceNs = 0L;
        }
        lastSubmittedPtsMs = mediaPtsMs;

        // Genuine compute-saving cadence decimation + platform min-interval floor:
        // Quest 3/3S targets 15/10 captures per second for 30/60 fps video, allowing for timing jitter.
        // Count frames since the last actual capture and check min-interval & PBO readiness BEFORE
        // resetting the counter so a busy PBO or interval wait delays capture cleanly without dropping a full cycle.
        int divisor = cadenceDivisorForTier(currentTier);
        if (!needReset) {
            cadenceCounter++;
            if (divisor > 1 && cadenceCounter < divisor) return;
            long minIntervalNs = minInferIntervalNsForTier(currentTier);
            if (minIntervalNs > 0L && lastCaptureIssuedNs > 0L
                    && (System.nanoTime() - lastCaptureIssuedNs) < minIntervalNs) {
                return;
            }
        }

        // Complete any ready PBO of the CURRENT epoch before issuing a new capture
        pollPboReadback();
        // Skip the GPU readback while the CPU is busy instead of queuing a stale input.
        if (!enabled || exiting || pboPending || (VideoOutput.IS_QUEST_3_FAMILY && inferenceInFlight)) return;

        ensureGlResources(srcW, srcH, stereoLayout);
        if (!glShadersReady || !glSizeReady) return;

        int dstSlotIdx = rgbWriteIdx;
        rgbWriteIdx = (rgbWriteIdx + 1) % RGB_RING_SLOTS;
        RgbSlot dstSlot = rgbRing[dstSlotIdx];

        glBindFramebuffer(GL_FRAMEBUFFER, dstSlot.fbo);
        glViewport(0, 0, inferW, inferH);
        glUseProgram(downscaleProg);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, oesTex);
        if (downscaleOes >= 0) glUniform1i(downscaleOes, 0);
        if (downscaleMat >= 0) glUniformMatrix4fv(downscaleMat, 1, false, matrix, 0);
        if (downscaleHdr >= 0) glUniform1f(downscaleHdr, hdrTransfer);
        glVertexAttribPointer(downscalePos, 2, GL_FLOAT, false, 0, quad);
        glEnableVertexAttribArray(downscalePos);
        glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

        dstSlot.seq = frameSeq;
        dstSlot.resetEpoch = rvmResetEpoch;
        dstSlot.valid = true;

        if (isEs3 && pboIds[0] != 0) {
            int pboIdx = pboNextIdx;
            pboNextIdx = (pboNextIdx + 1) % PBO_COUNT;
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, pboIds[pboIdx]);
            glPixelStorei(GL_PACK_ALIGNMENT, 1);
            GLES30.glReadPixels(0, 0, inferW, inferH, GL_RGBA, GL_UNSIGNED_BYTE, 0);
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
            pboSync = GLES30.glFenceSync(GLES30.GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
            pboActiveIdx = pboIdx;
            pboFrameSeq = frameSeq;
            pboPtsMs = mediaPtsMs;
            pboResetEpoch = rvmResetEpoch;
            pboIssuedNs = System.nanoTime();
            pboPending = true;
            // Arm capture-to-mask stall timer on real frame capture so persistent PBO/submit
            // failures cannot bypass the 1200ms watchdog while playing.
            if (pendingInferSinceNs == 0L) pendingInferSinceNs = pboIssuedNs;
            if (firstCaptureInEpochNs == 0L) firstCaptureInEpochNs = pboIssuedNs;
        } else {
            int bytes = inferW * inferH * 4;
            if (es2ReadbackBuf == null || es2ReadbackBuf.capacity() < bytes) {
                es2ReadbackBuf = ByteBuffer.allocateDirect(bytes).order(ByteOrder.nativeOrder());
            }
            es2ReadbackBuf.clear();
            glPixelStorei(GL_PACK_ALIGNMENT, 1);
            glReadPixels(0, 0, inferW, inferH, GL_RGBA, GL_UNSIGNED_BYTE, es2ReadbackBuf);
            long nowNs = System.nanoTime();
            if (pendingInferSinceNs == 0L) pendingInferSinceNs = nowNs;
            if (firstCaptureInEpochNs == 0L) firstCaptureInEpochNs = nowNs;
            if (nativeSubmitRgba(engineHandle, es2ReadbackBuf, inferW, inferH, frameSeq, mediaPtsMs, rvmResetEpoch, 0) == 1) {
                inferenceInFlight = true;
                consecutivePboFailures = 0;
            } else {
                consecutivePboFailures++;
                glBindFramebuffer(GL_FRAMEBUFFER, 0);
                if (consecutivePboFailures >= MAX_CONSECUTIVE_PBO_FAILURES) {
                    failAndStop("submit_rgba_failed");
                }
                return;
            }
        }
        glBindFramebuffer(GL_FRAMEBUFFER, 0);
        cadenceCounter = 0;
        lastCapturedSeq = frameSeq;
        lastCaptureIssuedNs = System.nanoTime();
    }

    /** Re-anchors in-flight PBO and inference stall deadlines while pumping is intentionally deferred. */
    void reanchorStallTimers() {
        long nowNs = System.nanoTime();
        if (pendingInferSinceNs > 0L) {
            pendingInferSinceNs = nowNs;
        }
        if (pboPending) {
            pboIssuedNs = nowNs;
        }
    }

    /** Pumps async download, LiteRT init/runtime errors, PBO readback, mask upload, stall watchdog & fades. */
    boolean pump(int outputGen, boolean playing) {
        currentOutputGen = outputGen;
        if (playing && !lastPumpPlaying && pendingInferSinceNs > 0L) {
            // Re-anchor stall deadline on pause -> play resume so paused time never trips timeout.
            pendingInferSinceNs = System.nanoTime();
        }
        lastPumpPlaying = playing;
        boolean redraw = false;
        pollThermalStatus(false);

        // 1. Check background download status
        if (state == STATE_DOWNLOADING || state == STATE_VERIFYING) {
            float dp = pendingDownloadProgress;
            if (dp >= 0f && Math.abs(dp - downloadProgress) >= 0.03f) {
                downloadProgress = dp;
                notifyListener();
            }
            if (pendingVerifying && state == STATE_DOWNLOADING) {
                transitionState(STATE_VERIFYING, "", false);
            }
            String dlErr;
            VerifiedModelResult readyModel;
            synchronized (fileSwapLock) {
                dlErr = pendingDownloadError;
                pendingDownloadError = null;
                readyModel = pendingVerifiedModel;
                pendingVerifiedModel = null;
            }
            if (dlErr != null) {
                failAndStop(dlErr);
                return true;
            }
            String expectedSha = effectiveModelSha256();
            if (readyModel != null
                    && readyModel.epoch == downloadSessionEpoch.get()
                    && !downloadCancelled.get()
                    && (expectedSha.isEmpty() || expectedSha.equalsIgnoreCase(readyModel.sha256))) {
                downloadProgress = 1.0f;
                transitionState(STATE_LOADING, modelUrl.isEmpty() ? "bundled" : "downloaded", false);
                startNativeEngine(readyModel.file, true);
            }
        }

        // 2. Poll native LiteRT initialization AND runtime error state
        if (engineHandle != 0L && (state == STATE_LOADING || state == STATE_ACTIVE || state == STATE_DEGRADED)) {
            int st = nativeGetInfo(engineHandle, infoInts, infoFloats, infoStrings);
            if (state == STATE_LOADING && st == NATIVE_STATE_READY) {
                modelInputW = infoInts[1] > 0 ? infoInts[1] : inferW;
                modelInputH = infoInts[2] > 0 ? infoInts[2] : inferH;
                modelOutputW = infoInts[3] > 0 ? infoInts[3] : modelInputW;
                modelOutputH = infoInts[4] > 0 ? infoInts[4] : modelInputH;
                backendName = infoStrings[0] != null ? infoStrings[0] : "LiteRT";
                startMixFade(1.0f, FADE_IN_NS);
                justBecameReady = true;
                pendingInferSinceNs = 0L;
                transitionState(currentTier == maxAllowedTier ? STATE_ACTIVE : STATE_DEGRADED, "", true);
                redraw = true;
            } else if (st == NATIVE_STATE_ERROR) {
                String err = infoStrings[1] != null && !infoStrings[1].isEmpty()
                    ? infoStrings[1] : "litert_runtime_failed";
                if (state == STATE_LOADING) {
                    quarantineCorruptInternalCache(err);
                }
                failAndStop(err);
                return true;
            }
        }

        // 3. Poll non-blocking PBO readback -> submit RGBA to LiteRT worker
        if (pboPending) {
            pollPboReadback();
        }

        // 4. Acquire completed alpha matte -> upload & condition into maskRing
        if (engineHandle != 0L && (state == STATE_ACTIVE || state == STATE_DEGRADED)) {
            if (acquireAndConditionMask(outputGen)) {
                redraw = true;
            }
        }

        // 5. Runtime stall watchdog: if inference stops producing results while playing, auto-exit
        if (enabled && !exiting && (state == STATE_ACTIVE || state == STATE_DEGRADED) && playing && pendingInferSinceNs > 0L) {
            long nowNs = System.nanoTime();
            long refNs = Math.max(pendingInferSinceNs, lastMaskCompletedNs);
            if ((nowNs - refNs) > INFER_STALL_TIMEOUT_NS) {
                Log.w(TAG, "RVM inference stalled > " + (INFER_STALL_TIMEOUT_NS / 1_000_000L) + "ms; failing back to opaque video");
                failAndStop("infer_stalled");
                return true;
            }
        }

        // 6. Evaluate thermal exit / cap immediately even between windows
        if (enabled && !exiting && (state == STATE_ACTIVE || state == STATE_DEGRADED)) {
            if (lastThermalStatus >= thermalExitLevel) {
                circuitBroken = true;
                disable(false, lastThermalStatus >= THERMAL_CRITICAL_EXIT ? "thermal_critical" : "thermal_severe_exit");
                redraw = true;
            } else {
                int cap = maxTierForThermal(lastThermalStatus);
                if (cap == TIER_OFF) {
                    circuitBroken = true;
                    disable(false, lastThermalStatus >= THERMAL_CRITICAL_EXIT ? "thermal_critical" : "thermal_severe_exit");
                    redraw = true;
                } else if (tierRank(currentTier) > tierRank(cap)) {
                    applyTierChange(cap, lastThermalStatus >= THERMAL_SEVERE_CAP ? "thermal_severe" : "thermal_moderate");
                    redraw = true;
                }
            }
        }

        // 7. Step smooth fade-in / fade-out envelope
        if (updateMixFade()) {
            redraw = true;
        }
        return redraw;
    }

    boolean needsPump() {
        return enabled || exiting || state == STATE_DOWNLOADING || state == STATE_VERIFYING || state == STATE_LOADING;
    }

    long recommendedPumpDelayMs() {
        if (exiting || (mixStartNs > 0L && Math.abs(mixWeight - mixTargetVal) > 0.002f)) return 16L;
        if (pboPending) return 4L;
        if (state == STATE_DOWNLOADING || state == STATE_VERIFYING || state == STATE_LOADING) return 50L;
        return 16L;
    }

    void recordVsyncTelemetry(long vsyncDeltaNs, long nominalVsyncPeriodNs) {
        if (!enabled || exiting || (state != STATE_ACTIVE && state != STATE_DEGRADED)) return;
        windowVsyncChecks++;
        if (nominalVsyncPeriodNs > 0L && vsyncDeltaNs > (nominalVsyncPeriodNs * 165L) / 100L
                && vsyncDeltaNs < 200_000_000L) {
            windowVsyncOverruns++;
        }
    }

    /** Returns true when frameSeq is already the latest captured frame of the current output generation & epoch. */
    boolean isLatestCapturedFrame(long frameSeq, int expectedOutputGen) {
        return frameSeq >= 0L && frameSeq == lastCapturedSeq
            && expectedOutputGen == lastSubmittedOutputGen && !needsTemporalReset;
    }

    /** Returns true when maskRing contains a valid same-gen/same-epoch mask within MAX_MASK_SKEW_US of displayPtsUs. */
    boolean hasMatchedMask(long displayPtsUs, int expectedOutputGen) {
        if (!hasValidMask) return false;
        for (int i = 0; i < MASK_RING_SLOTS; i++) {
            MaskEntry e = maskRing[i];
            if (!e.valid || e.tex == 0 || e.outputGen != expectedOutputGen || e.resetEpoch != rvmResetEpoch) continue;
            long diff = (displayPtsUs >= 0L && e.ptsUs >= 0L)
                ? Math.abs(e.ptsUs - displayPtsUs)
                : 0L;
            if (diff <= MAX_MASK_SKEW_US) return true;
        }
        return false;
    }

    /**
     * Selects the best PTS-matched alpha matte texture for the currently displayed video frame.
     * Prefers MAX_MASK_SKEW_US (120 ms) while playing, with a brief same-epoch grace hold up to
     * GRACE_HOLD_MASK_SKEW_US (320 ms) so transient GPU spikes never flash opaque video;
     * holds the last valid same-epoch mask when video playback is paused.
     */
    int selectMaskTexture(long displayPtsUs, int expectedOutputGen, boolean playing) {
        ensureWhiteMaskTexture();
        if (!hasValidMask || mixWeight <= 0.001f) {
            lastDrawUsedValidMask = false;
            lastDisplayedMaskTex = 0;
            return whiteMaskTex;
        }
        if (exiting) {
            // Only hold the exact mask that was already actively displayed when exit began;
            // never resurrect a stale mask that had already fallen back to opaque video.
            return frozenExitMaskTex != 0 ? frozenExitMaskTex : whiteMaskTex;
        }

        int tex = resolveActiveMaskTexture(displayPtsUs, expectedOutputGen, playing);
        if (tex != 0) {
            lastDrawUsedValidMask = true;
            lastDisplayedMaskTex = tex;
            return tex;
        }
        lastDrawUsedValidMask = false;
        lastDisplayedMaskTex = 0;
        return whiteMaskTex;
    }

    /** Returns true right after a seek/discontinuity while waiting briefly for the first new-epoch matte. */
    boolean shouldHoldForInitialEpochMask(int expectedOutputGen, long nowNs) {
        if (!enabled || exiting || !hasValidMask || (state != STATE_ACTIVE && state != STATE_DEGRADED)) return false;
        if (hasMaskInCurrentEpoch) {
            for (int i = 0; i < MASK_RING_SLOTS; i++) {
                MaskEntry e = maskRing[i];
                if (e.valid && e.tex != 0 && e.outputGen == expectedOutputGen && e.resetEpoch == rvmResetEpoch) {
                    return false;
                }
            }
        }
        long anchorNs = firstCaptureInEpochNs > 0L ? firstCaptureInEpochNs : epochResetNs;
        return anchorNs > 0L && (nowNs - anchorNs) < INITIAL_EPOCH_MASK_HOLD_NS;
    }

    /** Side-effect-free lookup returning the texture that selectMaskTexture would bind, or 0 for white fallback. */
    int peekMaskTexture(long displayPtsUs, int expectedOutputGen, boolean playing) {
        if (!hasValidMask || mixWeight <= 0.001f) return 0;
        if (exiting) return frozenExitMaskTex;
        return resolveActiveMaskTexture(displayPtsUs, expectedOutputGen, playing);
    }

    private int resolveActiveMaskTexture(long displayPtsUs, int expectedOutputGen, boolean playing) {
        int bestIdx = -1;
        long bestDiff = Long.MAX_VALUE;
        long bestSeq = Long.MIN_VALUE;
        int graceIdx = -1;
        long graceDiff = Long.MAX_VALUE;
        long graceSeq = Long.MIN_VALUE;
        for (int i = 0; i < MASK_RING_SLOTS; i++) {
            MaskEntry e = maskRing[i];
            if (!e.valid || e.tex == 0 || e.outputGen != expectedOutputGen || e.resetEpoch != rvmResetEpoch) continue;
            long diff = (displayPtsUs >= 0L && e.ptsUs >= 0L)
                ? Math.abs(e.ptsUs - displayPtsUs)
                : 0L;
            if (diff <= MAX_MASK_SKEW_US) {
                if (diff < bestDiff || (diff == bestDiff && e.seq > bestSeq)) {
                    bestDiff = diff;
                    bestSeq = e.seq;
                    bestIdx = i;
                }
            } else if (playing && diff <= GRACE_HOLD_MASK_SKEW_US) {
                if (diff < graceDiff || (diff == graceDiff && e.seq > graceSeq)) {
                    graceDiff = diff;
                    graceSeq = e.seq;
                    graceIdx = i;
                }
            }
        }
        if (bestIdx >= 0) return maskRing[bestIdx].tex;
        // Brief same-epoch grace hold absorbs transient GPU inference spikes without strobing
        // an opaque un-matted rectangle for 1-2 frames during active playback.
        if (graceIdx >= 0) return maskRing[graceIdx].tex;
        // While paused, keep displaying the latest conditioned mask of the exact current epoch/generation.
        if (!playing && lastConditionedMaskIdx >= 0 && lastConditionedMaskIdx < MASK_RING_SLOTS) {
            MaskEntry last = maskRing[lastConditionedMaskIdx];
            if (last.valid && last.tex != 0 && last.outputGen == expectedOutputGen && last.resetEpoch == rvmResetEpoch) {
                return last.tex;
            }
        }
        return 0;
    }

    String formatStatus() {
        return String.format(Locale.US,
            "state=%s|tier=%d|maxTier=%d|cadence=%d|minMs=%d|backend=%s|in=%dx%d|mask=%dx%d|inferMs=%.1f|delayMs=%d|thermal=%d|mix=%.2f",
            stateName(state), currentTier, maxAllowedTier, cadenceDivisorForTier(currentTier),
            minInferIntervalNsForTier(currentTier) / 1_000_000L, backendName,
            inferW, inferH, maskRingW, maskRingH, lastInferMs, Math.max(0, appliedAudioDelayMs), lastThermalStatus, mixWeight);
    }

    void releaseGlAndNative() {
        cancelModelDownload();
        enabled = false;
        exiting = false;
        bumpResetEpoch();
        destroyNativeEngineAsync();
        releaseSizeResources();
        if (downscaleProg != 0) { glDeleteProgram(downscaleProg); downscaleProg = 0; }
        if (condProg != 0) { glDeleteProgram(condProg); condProg = 0; }
        if (whiteMaskTex != 0) { glDeleteTextures(1, new int[] { whiteMaskTex }, 0); whiteMaskTex = 0; }
        glShadersReady = false;
    }

    private void bumpResetEpoch() {
        rvmResetEpoch++;
        inferenceInFlight = false;
        needsTemporalReset = true;
        epochResetNs = System.nanoTime();
        firstCaptureInEpochNs = 0L;
        lastCaptureIssuedNs = 0L;
        hasMaskInCurrentEpoch = false;
        lastDrawUsedValidMask = false;
        lastDisplayedMaskTex = 0;
        frozenExitMaskTex = 0;
        cancelPendingPbo();
        invalidateMaskRing();
        invalidateRgbRing();
    }

    // ==================== Model Download, Atomic Swap & Corrupt Cache Quarantine ====================

    private File modelCacheFile() {
        return new File(new File(context.getFilesDir(), "rvm"), DEFAULT_MODEL_FILENAME);
    }

    private File sideloadModelFile() {
        File ext = context.getExternalFilesDir("rvm");
        return ext != null ? new File(ext, DEFAULT_MODEL_FILENAME) : null;
    }

    private File findValidCachedModel() {
        File internal = modelCacheFile();
        if (validateModelFile(internal, effectiveModelSha256())) return internal;
        File side = sideloadModelFile();
        if (side != null && validateModelFile(side, modelSha256)) return side;
        return null;
    }

    private boolean hasBundledModelAsset() {
        if (context == null || context.getAssets() == null) return false;
        try (InputStream in = context.getAssets().open(DEFAULT_MODEL_ASSET_PATH)) {
            return in != null;
        } catch (Throwable ignored) {
            return false;
        }
    }

    static final int MODEL_CHECK_VALID = 0;
    static final int MODEL_CHECK_CORRUPT = 1;
    static final int MODEL_CHECK_IO_ERROR = 2;

    static boolean isModelCorruptError(String err) {
        return err != null && err.startsWith("MODEL_CORRUPT:");
    }

    private void quarantineCorruptInternalCache(String err) {
        if (!activeModelIsInternalCache || activeModelFile == null) return;
        // Only quarantine on confirmed file/schema corruption (MODEL_CORRUPT: from InvalidFlatbuffer /
        // signature mismatch, or deterministic local content check failure). Transient FileIO, OOM,
        // read IOException, or LiteRT env/buffer failures MUST preserve the cached model for offline retry.
        boolean confirmedCorrupt = isModelCorruptError(err)
            || inspectModelFile(activeModelFile, effectiveModelSha256()) == MODEL_CHECK_CORRUPT;
        if (!confirmedCorrupt) {
            Log.i(TAG, "Preserving valid cached RVM model across transient runtime/IO error: " + err);
            return;
        }
        synchronized (fileSwapLock) {
            if (activeModelFile.isFile()) {
                boolean removed = activeModelFile.delete();
                Log.w(TAG, "Quarantined corrupt cached RVM model removed=" + removed + " reason=" + err);
            }
        }
        activeModelFile = null;
        activeModelIsInternalCache = false;
    }

    private void startBundledModelExtraction() {
        cancelModelDownload();
        final int epoch;
        synchronized (fileSwapLock) {
            downloadCancelled.set(false);
            pendingVerifiedModel = null;
            pendingDownloadError = null;
            pendingDownloadProgress = 0f;
            pendingVerifying = true;
            downloadProgress = 0f;
            epoch = downloadSessionEpoch.incrementAndGet();
        }
        final String expectedSha = effectiveModelSha256();
        final File target = modelCacheFile();
        transitionState(STATE_VERIFYING, "bundled", true);
        downloadFuture = DOWNLOAD_EXECUTOR.submit(
            () -> runBundledModelExtract(epoch, DEFAULT_MODEL_ASSET_PATH, expectedSha, target));
    }

    private void startModelDownload() {
        cancelModelDownload();
        if (!isAllowedDownloadUrl(modelUrl)) {
            failAndStop("invalid_model_url");
            return;
        }
        final int epoch;
        synchronized (fileSwapLock) {
            downloadCancelled.set(false);
            pendingVerifiedModel = null;
            pendingDownloadError = null;
            pendingDownloadProgress = 0f;
            pendingVerifying = false;
            downloadProgress = 0f;
            epoch = downloadSessionEpoch.incrementAndGet();
        }
        final String urlToFetch = modelUrl;
        final String expectedSha = effectiveModelSha256();
        final File target = modelCacheFile();

        transitionState(STATE_DOWNLOADING, "", true);
        downloadFuture = DOWNLOAD_EXECUTOR.submit(() -> runModelDownload(epoch, urlToFetch, expectedSha, target));
    }

    private void runBundledModelExtract(int epoch, String assetPath, String expectedSha, File targetFile) {
        File parent = targetFile.getParentFile();
        if (parent != null && !parent.isDirectory() && !parent.mkdirs()) {
            reportDownloadError(epoch, "mkdir_failed");
            return;
        }
        File partFile = new File(parent, targetFile.getName() + "." + epoch + ".part");
        try {
            MessageDigest sha = MessageDigest.getInstance("SHA-256");
            byte[] buf = new byte[DOWNLOAD_BUFFER_BYTES];
            byte[] header = new byte[8];
            int headerRead = 0;
            long totalRead = 0L;

            try (InputStream in = new BufferedInputStream(context.getAssets().open(assetPath));
                 FileOutputStream out = new FileOutputStream(partFile)) {
                int n;
                while ((n = in.read(buf)) > 0) {
                    if (downloadCancelled.get() || epoch != downloadSessionEpoch.get() || Thread.currentThread().isInterrupted()) {
                        partFile.delete();
                        return;
                    }
                    if (totalRead + n > MAX_MODEL_BYTES) {
                        partFile.delete();
                        reportDownloadError(epoch, "model_size_exceeded");
                        return;
                    }
                    if (headerRead < 8) {
                        int copy = Math.min(8 - headerRead, n);
                        System.arraycopy(buf, 0, header, headerRead, copy);
                        headerRead += copy;
                    }
                    sha.update(buf, 0, n);
                    out.write(buf, 0, n);
                    totalRead += n;
                }
                out.getFD().sync();
            }

            if (downloadCancelled.get() || epoch != downloadSessionEpoch.get()) {
                partFile.delete();
                return;
            }
            if (totalRead < MIN_MODEL_BYTES || !hasValidTfliteMagic(header, headerRead)) {
                partFile.delete();
                reportDownloadError(epoch, "invalid_tflite_model");
                return;
            }
            String actualHex = toLowerHex(sha.digest());
            if (expectedSha != null && !expectedSha.isEmpty() && !expectedSha.equalsIgnoreCase(actualHex)) {
                partFile.delete();
                reportDownloadError(epoch, "sha256_mismatch");
                return;
            }
            commitVerifiedModelPart(epoch, parent, partFile, targetFile, totalRead, actualHex, "bundled");
        } catch (Throwable t) {
            partFile.delete();
            reportDownloadError(epoch, "extract_failed:" + t.getClass().getSimpleName());
        }
    }

    private void commitVerifiedModelPart(
            int epoch, File parent, File partFile, File targetFile,
            long totalRead, String actualHex, String sourceTag) {
        synchronized (fileSwapLock) {
            if (downloadCancelled.get() || epoch != downloadSessionEpoch.get()) {
                partFile.delete();
                return;
            }
            // On POSIX/Android ext4/f2fs, rename(2) atomically replaces targetFile without
            // ever leaving a missing-file window. Fall back to backup-swap only if direct rename fails.
            boolean replaced = partFile.renameTo(targetFile);
            if (!replaced) {
                File backupFile = new File(parent, targetFile.getName() + "." + epoch + ".bak");
                if (backupFile.exists()) backupFile.delete();
                boolean hadOld = targetFile.exists();
                if (hadOld && !targetFile.renameTo(backupFile)) {
                    partFile.delete();
                    reportDownloadErrorLocked(epoch, "backup_failed");
                    return;
                }
                if (!partFile.renameTo(targetFile)) {
                    if (hadOld && !backupFile.renameTo(targetFile)) {
                        Log.w(TAG, "Failed to restore RVM model backup after rename failure");
                    }
                    partFile.delete();
                    reportDownloadErrorLocked(epoch, "rename_failed");
                    return;
                }
                if (hadOld) backupFile.delete();
            }
            Log.i(TAG, "RVM model " + sourceTag + " verified bytes=" + totalRead + " sha256=" + actualHex.substring(0, 12));
            pendingVerifiedModel = new VerifiedModelResult(epoch, targetFile, actualHex);
        }
        if (wakeupCallback != null) wakeupCallback.run();
    }

    private void cancelModelDownload() {
        Future<?> f;
        synchronized (fileSwapLock) {
            downloadCancelled.set(true);
            downloadSessionEpoch.incrementAndGet();
            f = downloadFuture;
            downloadFuture = null;
            pendingVerifiedModel = null;
            pendingDownloadError = null;
            pendingDownloadProgress = -1f;
            pendingVerifying = false;
        }
        if (f != null) f.cancel(true);
    }

    private void runModelDownload(int epoch, String urlStr, String expectedSha, File targetFile) {
        File parent = targetFile.getParentFile();
        if (parent != null && !parent.isDirectory() && !parent.mkdirs()) {
            reportDownloadError(epoch, "mkdir_failed");
            return;
        }
        File partFile = new File(parent, targetFile.getName() + "." + epoch + ".part");
        HttpURLConnection conn = null;
        try {
            URL url = new URL(urlStr);
            conn = (HttpURLConnection) url.openConnection();
            conn.setInstanceFollowRedirects(true);
            conn.setConnectTimeout(DOWNLOAD_CONNECT_TIMEOUT_MS);
            conn.setReadTimeout(DOWNLOAD_READ_TIMEOUT_MS);
            conn.setRequestMethod("GET");
            conn.setRequestProperty("User-Agent", "ABPlayer-PICO-RVM/1.0");
            int code = conn.getResponseCode();
            URL finalUrl = conn.getURL();
            if (finalUrl == null || !"https".equalsIgnoreCase(finalUrl.getProtocol())) {
                reportDownloadError(epoch, "redirect_not_https");
                return;
            }
            if (code < 200 || code >= 300) {
                reportDownloadError(epoch, "http_" + code);
                return;
            }
            long contentLen = conn.getContentLengthLong();
            if (contentLen > MAX_MODEL_BYTES) {
                reportDownloadError(epoch, "model_too_large");
                return;
            }
            MessageDigest sha = MessageDigest.getInstance("SHA-256");
            byte[] buf = new byte[DOWNLOAD_BUFFER_BYTES];
            byte[] header = new byte[8];
            int headerRead = 0;
            long totalRead = 0L;

            try (InputStream in = new BufferedInputStream(conn.getInputStream());
                 FileOutputStream out = new FileOutputStream(partFile)) {
                int n;
                while ((n = in.read(buf)) > 0) {
                    if (downloadCancelled.get() || epoch != downloadSessionEpoch.get() || Thread.currentThread().isInterrupted()) {
                        partFile.delete();
                        return;
                    }
                    if (totalRead + n > MAX_MODEL_BYTES) {
                        partFile.delete();
                        reportDownloadError(epoch, "model_size_exceeded");
                        return;
                    }
                    if (headerRead < 8) {
                        int copy = Math.min(8 - headerRead, n);
                        System.arraycopy(buf, 0, header, headerRead, copy);
                        headerRead += copy;
                    }
                    sha.update(buf, 0, n);
                    out.write(buf, 0, n);
                    totalRead += n;
                    if (contentLen > 0L && epoch == downloadSessionEpoch.get() && !downloadCancelled.get()) {
                        pendingDownloadProgress = Math.min(0.99f, (float) totalRead / (float) contentLen);
                    }
                }
                out.getFD().sync();
            }

            if (downloadCancelled.get() || epoch != downloadSessionEpoch.get()) {
                partFile.delete();
                return;
            }
            if (epoch == downloadSessionEpoch.get() && !downloadCancelled.get()) {
                pendingVerifying = true;
            }
            if (contentLen > 0L && totalRead != contentLen) {
                partFile.delete();
                reportDownloadError(epoch, "download_truncated");
                return;
            }
            if (totalRead < MIN_MODEL_BYTES || !hasValidTfliteMagic(header, headerRead)) {
                partFile.delete();
                reportDownloadError(epoch, "invalid_tflite_model");
                return;
            }
            String actualHex = toLowerHex(sha.digest());
            if (expectedSha != null && !expectedSha.isEmpty() && !expectedSha.equalsIgnoreCase(actualHex)) {
                partFile.delete();
                reportDownloadError(epoch, "sha256_mismatch");
                return;
            }

            commitVerifiedModelPart(epoch, parent, partFile, targetFile, totalRead, actualHex, "downloaded");
        } catch (Throwable t) {
            partFile.delete();
            reportDownloadError(epoch, "download_failed:" + t.getClass().getSimpleName());
        } finally {
            if (conn != null) conn.disconnect();
        }
    }

    private void reportDownloadError(int epoch, String reason) {
        boolean notify;
        synchronized (fileSwapLock) {
            notify = reportDownloadErrorLocked(epoch, reason);
        }
        if (notify && wakeupCallback != null) wakeupCallback.run();
    }

    private boolean reportDownloadErrorLocked(int epoch, String reason) {
        if (epoch != downloadSessionEpoch.get() || downloadCancelled.get()) return false;
        pendingDownloadError = reason;
        return true;
    }

    static boolean isAllowedDownloadUrl(String url) {
        if (url == null) return false;
        String t = url.trim();
        if (t.isEmpty() || t.length() > 1024) return false;
        for (int i = 0; i < t.length(); i++) {
            char c = t.charAt(i);
            if (c < 0x20 || c == 0x7F) return false;
        }
        return t.regionMatches(true, 0, "https://", 0, 8) && t.length() > 8;
    }

    static boolean hasValidTfliteMagic(byte[] hdr, int len) {
        return hdr != null && len >= 8
            && hdr[4] == 'T' && hdr[5] == 'F' && hdr[6] == 'L' && hdr[7] == '3';
    }

    static int inspectModelFile(File f, String expectedSha256) {
        if (f == null || !f.isFile()) return MODEL_CHECK_IO_ERROR;
        long len = f.length();
        if (len < MIN_MODEL_BYTES || len > MAX_MODEL_BYTES) return MODEL_CHECK_CORRUPT;
        byte[] hdr = new byte[8];
        try (FileInputStream in = new FileInputStream(f)) {
            int r = in.read(hdr);
            if (!hasValidTfliteMagic(hdr, r)) return MODEL_CHECK_CORRUPT;
            if (expectedSha256 != null && !expectedSha256.isEmpty()) {
                MessageDigest sha = MessageDigest.getInstance("SHA-256");
                sha.update(hdr, 0, r);
                byte[] buf = new byte[DOWNLOAD_BUFFER_BYTES];
                int n;
                while ((n = in.read(buf)) > 0) sha.update(buf, 0, n);
                String actual = toLowerHex(sha.digest());
                if (!expectedSha256.equalsIgnoreCase(actual)) return MODEL_CHECK_CORRUPT;
            }
            return MODEL_CHECK_VALID;
        } catch (Throwable ignored) {
            // Distinguish transient I/O or security read errors from confirmed file corruption.
            return MODEL_CHECK_IO_ERROR;
        }
    }

    static boolean validateModelFile(File f, String expectedSha256) {
        return inspectModelFile(f, expectedSha256) == MODEL_CHECK_VALID;
    }

    private static String toLowerHex(byte[] bytes) {
        char[] hex = new char[bytes.length * 2];
        final char[] digits = "0123456789abcdef".toCharArray();
        for (int i = 0; i < bytes.length; i++) {
            int v = bytes[i] & 0xFF;
            hex[i * 2] = digits[v >>> 4];
            hex[i * 2 + 1] = digits[v & 0x0F];
        }
        return new String(hex);
    }

    // ==================== Native Engine & Mask Processing ====================

    private void startNativeEngine(File modelFile, boolean isInternalCache) {
        destroyNativeEngineAsync();
        activeModelFile = modelFile;
        activeModelIsInternalCache = isInternalCache;
        String runtimeDir = context.getApplicationInfo() != null
            ? context.getApplicationInfo().nativeLibraryDir
            : "";
        File cacheDir = new File(context.getCacheDir(), "rvm_cl_cache");
        if (!cacheDir.isDirectory()) cacheDir.mkdirs();
        String shaTag = effectiveModelSha256();
        String shaPrefix = shaTag.length() >= 8 ? shaTag.substring(0, 8) : "custom";
        String cacheKey = "rvm_v3_" + shaPrefix + "_" + modelFile.length();
        // OpenCL stalls under Quest video composition. Three XNNPACK threads take ~33 ms at 512x288.
        int cpuThreads = VideoOutput.IS_QUEST_3_FAMILY ? 3
            : Math.max(2, Math.min(4, Runtime.getRuntime().availableProcessors() / 2));
        engineHandle = nativeCreateAsync(
            modelFile.getAbsolutePath(),
            runtimeDir != null ? runtimeDir : "",
            cacheDir.getAbsolutePath(),
            cacheKey,
            VideoOutput.IS_QUEST_3_FAMILY ? 0 : 1,
            0, // Normal GPU priority (aligned with DepthEngine so 90Hz XR does not starve OpenCL)
            cpuThreads);
        if (engineHandle == 0L) {
            failAndStop("native_create_failed");
            return;
        }
        if (wakeupCallback != null) {
            nativeSetWakeupCallback(engineHandle, wakeupCallback);
        }
    }

    private void destroyNativeEngineAsync() {
        final long handle = engineHandle;
        engineHandle = 0L;
        if (handle != 0L) {
            DESTROY_EXECUTOR.submit(() -> {
                try { nativeDestroy(handle); } catch (Throwable ignored) {}
            });
        }
    }

    private void pollPboReadback() {
        if (!pboPending) return;
        long now = System.nanoTime();
        boolean signaled = false;
        boolean waitFailed = false;
        if (pboSync != 0L) {
            int res = GLES30.glClientWaitSync(pboSync, 0, 0L);
            signaled = (res == GLES30.GL_ALREADY_SIGNALED || res == GLES30.GL_CONDITION_SATISFIED);
            waitFailed = (res == GLES30.GL_WAIT_FAILED);
        }
        boolean timedOut = !signaled && (now - pboIssuedNs) >= PBO_TIMEOUT_NS;
        if (!signaled && !waitFailed && !timedOut) return;

        if (pboSync != 0L) {
            GLES30.glDeleteSync(pboSync);
            pboSync = 0L;
        }
        pboPending = false;
        if (engineHandle == 0L || !enabled || exiting || pboResetEpoch != rvmResetEpoch) {
            return;
        }
        if (!signaled || waitFailed) {
            if (lastCapturedSeq == pboFrameSeq) lastCapturedSeq = -1L;
            consecutivePboFailures++;
            if (consecutivePboFailures >= MAX_CONSECUTIVE_PBO_FAILURES) {
                failAndStop("pbo_readback_failed");
            }
            return;
        }

        int bytes = inferW * inferH * 4;
        if (pboCopyBuf == null || pboCopyBuf.capacity() < bytes) {
            pboCopyBuf = ByteBuffer.allocateDirect(bytes).order(ByteOrder.nativeOrder());
        }
        GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, pboIds[pboActiveIdx]);
        Buffer mapped = GLES30.glMapBufferRange(GLES30.GL_PIXEL_PACK_BUFFER, 0, bytes, GLES30.GL_MAP_READ_BIT);
        boolean unmapOk = false;
        if (mapped instanceof ByteBuffer) {
            ByteBuffer src = (ByteBuffer) mapped;
            src.limit(bytes);
            src.position(0);
            pboCopyBuf.clear();
            pboCopyBuf.put(src);
            pboCopyBuf.flip();
            unmapOk = GLES30.glUnmapBuffer(GLES30.GL_PIXEL_PACK_BUFFER);
        }
        GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
        if (unmapOk && nativeSubmitRgba(engineHandle, pboCopyBuf, inferW, inferH,
                pboFrameSeq, pboPtsMs, pboResetEpoch, 0) == 1) {
            inferenceInFlight = true;
            consecutivePboFailures = 0;
            if (pendingInferSinceNs == 0L) pendingInferSinceNs = System.nanoTime();
        } else {
            if (lastCapturedSeq == pboFrameSeq) lastCapturedSeq = -1L;
            consecutivePboFailures++;
            if (consecutivePboFailures >= MAX_CONSECUTIVE_PBO_FAILURES) {
                failAndStop("pbo_readback_failed");
            }
        }
    }

    private void cancelPendingPbo() {
        if (pboSync != 0L) {
            GLES30.glDeleteSync(pboSync);
            pboSync = 0L;
        }
        pboPending = false;
    }

    /** Returns ONLY the exact same-frame, same-epoch RGB texture, or 0 if overwritten/absent. */
    private int findRgbTextureForFrame(long frameSeq, int epoch) {
        for (int i = 0; i < RGB_RING_SLOTS; i++) {
            RgbSlot s = rgbRing[i];
            if (s.valid && s.tex != 0 && s.resetEpoch == epoch && s.seq == frameSeq) {
                return s.tex;
            }
        }
        return 0;
    }

    private boolean acquireAndConditionMask(int outputGen) {
        int outW = Math.max(1, modelOutputW);
        int outH = Math.max(1, modelOutputH);
        int needBytes = outW * outH;
        if (alphaUploadBuf == null || alphaUploadBuf.capacity() < needBytes) {
            alphaUploadBuf = ByteBuffer.allocateDirect(needBytes).order(ByteOrder.nativeOrder());
        }
        alphaUploadBuf.clear();
        int rc = nativeTryAcquireAlpha(engineHandle, alphaUploadBuf, metaLongs, metaInts, metaFloats);
        if (rc <= 0) return false;

        long frameSeq = metaLongs[0];
        long mediaPtsMs = metaLongs[1];
        int resultEpoch = metaInts[0];
        int w = metaInts[1];
        int h = metaInts[2];
        boolean wasReset = metaInts[3] != 0;
        float inferMs = metaFloats[0];

        if (resultEpoch != rvmResetEpoch || w <= 0 || h <= 0) return false;

        long nowNs = System.nanoTime();
        lastMaskCompletedNs = nowNs;
        inferenceInFlight = false;
        pendingInferSinceNs = 0L;
        consecutivePboFailures = 0;
        lastInferMs = inferMs;
        smoothedInferMs = smoothedInferMs * 0.85f + clampFinite(inferMs, 0f, COLD_OUTLIER_CLAMP_MS, 12f) * 0.15f;

        // Evaluate budget BEFORE publishing: if this sample triggers tier stepdown or smooth exit,
        // stop immediately so an old-epoch / old-tier mask is never re-published into the cleared ring.
        recordInferenceBudgetSample(inferMs);
        if (!enabled || exiting || resultEpoch != rvmResetEpoch) {
            return true;
        }

        ensureRawMaskTexture(w, h);
        ensureMaskRingTextures(w, h);

        alphaUploadBuf.position(0);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GL_TEXTURE_2D, rawMaskTex);
        glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
        glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, w, h, GLES30.GL_RED, GL_UNSIGNED_BYTE, alphaUploadBuf);

        int dstIdx = maskWriteIdx;
        maskWriteIdx = (maskWriteIdx + 1) % MASK_RING_SLOTS;
        MaskEntry dst = maskRing[dstIdx];
        MaskEntry prevEntry = (lastConditionedMaskIdx >= 0 && !wasReset
            && maskRing[lastConditionedMaskIdx].valid
            && maskRing[lastConditionedMaskIdx].resetEpoch == rvmResetEpoch)
            ? maskRing[lastConditionedMaskIdx] : null;
        int prevMaskTex = prevEntry != null ? prevEntry.tex : 0;
        int currRgbTex = findRgbTextureForFrame(frameSeq, rvmResetEpoch);
        // Re-verify prevEntry's RGB slot is still intact (not overwritten by a newer frame)
        // before enabling temporal motion-guided blending.
        int prevRgbTex = (prevEntry != null && currRgbTex != 0)
            ? findRgbTextureForFrame(prevEntry.seq, rvmResetEpoch) : 0;
        boolean canTemporalBlend = prevMaskTex != 0 && currRgbTex != 0 && prevRgbTex != 0;
        int guideCurrTex = currRgbTex != 0 ? currRgbTex : rawMaskTex;
        int guidePrevTex = canTemporalBlend ? prevRgbTex : guideCurrTex;

        if (glShadersReady && dst.fbo != 0) {
            glBindFramebuffer(GL_FRAMEBUFFER, dst.fbo);
            glViewport(0, 0, w, h);
            glUseProgram(condProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GL_TEXTURE_2D, rawMaskTex);
            if (condRaw >= 0) glUniform1i(condRaw, 0);
            glActiveTexture(GL_TEXTURE1);
            glBindTexture(GL_TEXTURE_2D, prevMaskTex != 0 ? prevMaskTex : rawMaskTex);
            if (condPrevMask >= 0) glUniform1i(condPrevMask, 1);
            glActiveTexture(GL_TEXTURE2);
            glBindTexture(GL_TEXTURE_2D, guideCurrTex);
            if (condCurrRgb >= 0) glUniform1i(condCurrRgb, 2);
            glActiveTexture(GL_TEXTURE3);
            glBindTexture(GL_TEXTURE_2D, guidePrevTex);
            if (condPrevRgb >= 0) glUniform1i(condPrevRgb, 3);
            if (condTexel >= 0) glUniform2f(condTexel, 1f / w, 1f / h);
            if (condLayout >= 0) glUniform1f(condLayout, lastStereoLayout);
            if (condHasPrev >= 0) glUniform1f(condHasPrev, canTemporalBlend ? 1f : 0f);
            glVertexAttribPointer(condPos, 2, GL_FLOAT, false, 0, quad);
            glEnableVertexAttribArray(condPos);
            glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            glActiveTexture(GL_TEXTURE0);
        }

        dst.seq = frameSeq;
        dst.ptsUs = mediaPtsMs >= 0L ? mediaPtsMs * 1000L : -1L;
        dst.outputGen = outputGen;
        dst.resetEpoch = rvmResetEpoch;
        dst.rgbTex = currRgbTex;
        dst.valid = true;
        lastConditionedMaskIdx = dstIdx;
        hasMaskInCurrentEpoch = true;
        hasValidMask = true;
        if (state == STATE_ACTIVE || state == STATE_DEGRADED) {
            boolean firstMask = !notifiedFirstMaskTelemetry;
            boolean periodicDue = (nowNs - lastTelemetryNotifyNs) >= UI_TELEMETRY_NOTIFY_INTERVAL_NS
                && Math.abs(lastInferMs - lastNotifiedInferMs) >= 0.5f;
            if (firstMask || periodicDue) {
                notifiedFirstMaskTelemetry = true;
                notifyListener();
            }
        }
        return true;
    }

    // ==================== Thermal & Inference Budget Circuit Breaker ====================

    private void resetBudgetCounters() {
        windowInferSamples = 0;
        windowInferSumMs = 0f;
        windowInferMaxMs = 0f;
        windowInferOverruns = 0;
        windowVsyncChecks = 0;
        windowVsyncOverruns = 0;
        consecutiveBadWindows = 0;
        consecutiveHealthyWindows = 0;
        consecutiveCatastrophicFrames = 0;
    }

    private void recordInferenceBudgetSample(float rawInferMs) {
        if (!enabled || exiting || circuitBroken) return;
        if (rawInferMs >= CATASTROPHIC_SINGLE_INFER_MS) {
            consecutiveCatastrophicFrames++;
            if (consecutiveCatastrophicFrames >= CONSECUTIVE_CATASTROPHIC_LIMIT) {
                consecutiveCatastrophicFrames = 0;
                circuitBroken = true;
                Log.w(TAG, "RVM catastrophic single-frame stall (" + CONSECUTIVE_CATASTROPHIC_LIMIT
                    + " consecutive frames >= " + CATASTROPHIC_SINGLE_INFER_MS + "ms) -> immediate smooth exit");
                disable(false, "catastrophic_infer_exit");
                return;
            }
        } else {
            consecutiveCatastrophicFrames = 0;
        }

        float clamped = Math.min(Math.max(0f, rawInferMs), COLD_OUTLIER_CLAMP_MS);
        float tierBudget = inferBudgetMsForTier(currentTier);
        windowInferSamples++;
        windowInferSumMs += clamped;
        if (rawInferMs > windowInferMaxMs) windowInferMaxMs = rawInferMs;
        if (rawInferMs > tierBudget) windowInferOverruns++;
        if (windowInferSamples < BUDGET_WINDOW_SAMPLES) return;

        float avgMs = windowInferSumMs / windowInferSamples;
        float inferOverRatio = windowInferOverruns / (float) windowInferSamples;
        float vsyncOverRatio = windowVsyncChecks > 0
            ? (windowVsyncOverruns / (float) windowVsyncChecks) : 0f;
        float maxMs = windowInferMaxMs;

        windowInferSamples = 0;
        windowInferSumMs = 0f;
        windowInferMaxMs = 0f;
        windowInferOverruns = 0;
        windowVsyncChecks = 0;
        windowVsyncOverruns = 0;

        long nowNs = System.nanoTime();
        if (lastTelemetryLogNs == 0L || (nowNs - lastTelemetryLogNs) >= TELEMETRY_LOG_INTERVAL_NS) {
            lastTelemetryLogNs = nowNs;
            Log.i(TAG, String.format(Locale.US,
                "tier=%d cadence=%d backend=%s avgInferMs=%.2f maxInferMs=%.2f inferOver=%.1f%% vsyncOver=%.1f%% thermal=%d",
                currentTier, cadenceDivisorForTier(currentTier), backendName, avgMs, maxMs,
                inferOverRatio * 100f, vsyncOverRatio * 100f, lastThermalStatus));
        }

        boolean overBudget = avgMs > tierBudget
            || inferOverRatio > maxInferOverrunForTier(currentTier)
            || vsyncOverRatio > MAX_VSYNC_OVERRUN;

        if (overBudget) {
            consecutiveHealthyWindows = 0;
            consecutiveBadWindows++;
            if (consecutiveBadWindows >= BAD_WINDOWS_TO_STEP_DOWN) {
                consecutiveBadWindows = 0;
                String reason = vsyncOverRatio > MAX_VSYNC_OVERRUN ? "vsync_overrun" : "infer_budget";
                stepDownOrExit(reason);
            }
            return;
        }

        consecutiveBadWindows = 0;
        int higher = nextHigherTier(currentTier);
        int thermalCap = maxTierForThermal(lastThermalStatus);
        boolean isHealthy = lastThermalStatus < THERMAL_MODERATE_CAP
                && higher != currentTier
                && tierRank(higher) <= tierRank(maxAllowedTier)
                && tierRank(higher) <= tierRank(thermalCap)
                && avgMs <= tierBudget * RECOVERY_BUDGET_FRACTION
                && vsyncOverRatio <= RECOVERY_MAX_VSYNC_OVERRUN;
        if (isHealthy) {
            consecutiveHealthyWindows++;
            boolean cooldownPassed = lastStepDownNs == 0L || (nowNs - lastStepDownNs) >= STEP_UP_COOLDOWN_NS;
            if (cooldownPassed && consecutiveHealthyWindows >= HEALTHY_WINDOWS_TO_STEP_UP) {
                consecutiveHealthyWindows = 0;
                applyTierChange(higher, "budget_recovered");
            }
        } else {
            consecutiveHealthyWindows = 0;
        }
    }

    private void stepDownOrExit(String baseReason) {
        int lower = nextLowerTier(currentTier);
        if (lower == TIER_OFF) {
            circuitBroken = true;
            String exitReason = "vsync_overrun".equals(baseReason) ? "vsync_overrun_exit" : "infer_budget_exit";
            Log.w(TAG, "RVM circuit breaker tripped -> smooth exit reason=" + exitReason);
            disable(false, exitReason);
        } else {
            String stepReason = "vsync_overrun".equals(baseReason) ? "vsync_overrun_stepdown" : "infer_budget_stepdown";
            applyTierChange(lower, stepReason);
        }
    }

    private void applyTierChange(int nextTier, String reason) {
        if (nextTier == currentTier || nextTier == TIER_OFF) return;
        boolean steppingDown = tierRank(nextTier) < tierRank(currentTier);
        Log.i(TAG, "RVM tier " + currentTier + " -> " + nextTier + " cadence=" + cadenceDivisorForTier(nextTier) + " reason=" + reason);
        currentTier = nextTier;
        if (steppingDown) {
            lastStepDownNs = System.nanoTime();
        }
        // Always reset rolling budget windows on tier change so old-tier samples never poison the new tier.
        // Static-tensor RVM keeps identical 512x288 geometry across all tiers (only cadence changes),
        // so preserve existing masks and recurrent states for a seamless zero-flash transition.
        resetBudgetCounters();
        cadenceCounter = 0;
        transitionState(currentTier == maxAllowedTier ? STATE_ACTIVE : STATE_DEGRADED, reason, true);
    }

    private long minInferIntervalNsForTier(int tier) {
        if (tier == TIER_ECO) return minIntervalEcoNs;
        if (tier == TIER_BALANCED || tier == TIER_HIGH) return minIntervalBalancedNs;
        return 0L;
    }

    private int clampTierToMax(int tier) {
        if (tier == TIER_OFF) return TIER_OFF;
        return tierRank(tier) > tierRank(maxAllowedTier) ? maxAllowedTier : tier;
    }

    private void pollThermalStatus(boolean force) {
        long now = System.nanoTime();
        if (!force && lastThermalPollNs != 0L && (now - lastThermalPollNs) < THERMAL_POLL_INTERVAL_NS) return;
        lastThermalPollNs = now;
        if (Build.VERSION.SDK_INT >= 29) {
            try {
                PowerManager pm = (PowerManager) context.getSystemService(Context.POWER_SERVICE);
                if (pm != null) lastThermalStatus = pm.getCurrentThermalStatus();
            } catch (RuntimeException ignored) {}
        }
    }

    static int cadenceDivisorForTier(int tier) {
        if (tier == TIER_ECO) return 3;
        if (tier == TIER_BALANCED) return 2;
        return 1;
    }

    private int maxTierForThermal(int thermal) {
        if (thermal >= thermalExitLevel) return TIER_OFF;
        if (thermal >= THERMAL_SEVERE_CAP) return thermalSevereCapTier;
        if (thermal >= THERMAL_MODERATE_CAP) return thermalModerateCapTier;
        return maxAllowedTier;
    }

    private static int nextLowerTier(int tier) {
        if (tier == TIER_HIGH) return TIER_BALANCED;
        if (tier == TIER_BALANCED) return TIER_ECO;
        return TIER_OFF;
    }

    private static int nextHigherTier(int tier) {
        if (tier == TIER_ECO) return TIER_BALANCED;
        if (tier == TIER_BALANCED) return TIER_HIGH;
        return tier;
    }

    private static int tierRank(int tier) {
        if (tier == TIER_HIGH) return 3;
        if (tier == TIER_BALANCED) return 2;
        if (tier == TIER_ECO) return 1;
        return 0;
    }

    private static float inferBudgetMsForTier(int tier) {
        if (tier == TIER_BALANCED) return VideoOutput.IS_QUEST_3_FAMILY ? QUEST_BALANCED_BUDGET_MS : BALANCED_BUDGET_MS;
        if (tier == TIER_ECO) return VideoOutput.IS_QUEST_3_FAMILY ? QUEST_ECO_BUDGET_MS : ECO_BUDGET_MS;
        return HIGH_BUDGET_MS;
    }

    private static float maxInferOverrunForTier(int tier) {
        if (tier == TIER_BALANCED) return BALANCED_MAX_OVERRUN;
        if (tier == TIER_ECO) return ECO_MAX_OVERRUN;
        return HIGH_MAX_OVERRUN;
    }

    private void updateInferDimensions(int srcW, int srcH, int stereoLayout, int tier) {
        // Static-tensor RVM (512x288) pays the same inference cost regardless of PBO downscale;
        // keep full native model resolution across all tiers (Balanced/Eco save load via cadence).
        int baseW = modelInputW > 0 ? modelInputW : 512;
        int baseH = modelInputH > 0 ? modelInputH : 288;
        boolean portrait = stereoLayout == 0 && srcW > 0 && srcH > srcW;
        int w = (portrait ? baseH : baseW) & ~1;
        int h = (portrait ? baseW : baseH) & ~1;
        if (w != inferW || h != inferH) {
            inferW = w;
            inferH = h;
            releaseRgbAndPboResources();
        }
    }

    // ==================== Smooth Mix Fade & State Reporting ====================

    private void startMixFade(float target, long durationNs) {
        mixStartNs = System.nanoTime();
        mixStartVal = mixWeight;
        mixTargetVal = target;
        if (durationNs <= 0L) {
            mixWeight = target;
            mixStartNs = 0L;
        }
    }

    private boolean updateMixFade() {
        if (mixStartNs == 0L) return false;
        long dur = exiting ? SMOOTH_EXIT_NS : FADE_IN_NS;
        float t = Math.min(1f, Math.max(0f, (System.nanoTime() - mixStartNs) / (float) dur));
        float eased = t * t * (3f - 2f * t);
        float next = mixStartVal + (mixTargetVal - mixStartVal) * eased;
        boolean changed = Math.abs(next - mixWeight) > 0.001f;
        mixWeight = next;
        if (t >= 1f) {
            mixWeight = mixTargetVal;
            mixStartNs = 0L;
            if (exiting && mixWeight <= 0.001f) {
                exiting = false;
                hasValidMask = false;
                bumpResetEpoch();
                destroyNativeEngineAsync();
                appliedAudioDelayMs = 0;
                lastNotifiedAudioDelayMs = 0;
                transitionState(STATE_OFF, lastDetail, true);
                return true;
            }
        }
        return changed;
    }

    private void failAndStop(String reason) {
        Log.w(TAG, "RVM failed: " + reason);
        cancelModelDownload();
        enabled = false;
        exiting = false;
        justBecameReady = false;
        pendingInferSinceNs = 0L;
        mixWeight = 0f;
        hasValidMask = false;
        bumpResetEpoch();
        destroyNativeEngineAsync();
        appliedAudioDelayMs = 0;
        lastNotifiedAudioDelayMs = 0;
        // Always notify listener on error so repeated identical failures never leave C# stuck in Loading.
        transitionState(STATE_ERROR, reason != null ? reason : "error", true);
    }

    private void transitionState(int nextState, String detail, boolean forceNotify) {
        String safeDetail = detail != null ? detail : "";
        boolean changed = forceNotify || state != nextState || !safeDetail.equals(lastDetail);
        state = nextState;
        lastDetail = safeDetail;
        if (changed) notifyListener();
    }

    private void notifyListener() {
        if (listener == null) return;
        lastTelemetryNotifyNs = System.nanoTime();
        lastNotifiedInferMs = lastInferMs;
        if (hasValidMask && lastInferMs > 0f) {
            notifiedFirstMaskTelemetry = true;
        }
        int reportDelay = (state == STATE_ACTIVE || state == STATE_DEGRADED || state == STATE_EXITING)
            ? (appliedAudioDelayMs >= 0 ? appliedAudioDelayMs : 0)
            : 0;
        listener.onRvmStateChanged(
            stateName(state), currentTier, downloadProgress, backendName,
            lastInferMs, reportDelay, lastDetail);
    }

    private static String stateName(int s) {
        switch (s) {
            case STATE_DOWNLOADING: return "downloading";
            case STATE_VERIFYING: return "verifying";
            case STATE_LOADING: return "loading";
            case STATE_ACTIVE: return "active";
            case STATE_DEGRADED: return "degraded";
            case STATE_EXITING: return "exiting";
            case STATE_ERROR: return "error";
            default: return "off";
        }
    }

    // ==================== GLES Resource Management ====================

    private void ensureWhiteMaskTexture() {
        if (whiteMaskTex != 0) return;
        int[] ids = new int[1];
        glGenTextures(1, ids, 0);
        whiteMaskTex = ids[0];
        glBindTexture(GL_TEXTURE_2D, whiteMaskTex);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        ByteBuffer px = ByteBuffer.allocateDirect(4);
        px.put((byte) 0xFF).put((byte) 0xFF).put((byte) 0xFF).put((byte) 0xFF).flip();
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 1, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, px);
        glBindTexture(GL_TEXTURE_2D, 0);
    }

    private void ensureGlResources(int srcW, int srcH, int stereoLayout) {
        updateInferDimensions(srcW, srcH, stereoLayout, currentTier);
        if (!glShadersReady) {
            try {
                String dsFrag = DOWNSCALE_OES_FS.replace("// COLOR_TRANSFER", hdrSource);
                downscaleProg = linkProgram(QUAD_VS, dsFrag);
                downscalePos = glGetAttribLocation(downscaleProg, "aPosition");
                downscaleOes = glGetUniformLocation(downscaleProg, "uOesTex");
                downscaleMat = glGetUniformLocation(downscaleProg, "uTransform");
                downscaleHdr = glGetUniformLocation(downscaleProg, "uHdrTransfer");

                condProg = linkProgram(QUAD_VS, CONDITION_ALPHA_FS);
                condPos = glGetAttribLocation(condProg, "aPosition");
                condRaw = glGetUniformLocation(condProg, "uRawMask");
                condPrevMask = glGetUniformLocation(condProg, "uPrevMask");
                condCurrRgb = glGetUniformLocation(condProg, "uCurrRgb");
                condPrevRgb = glGetUniformLocation(condProg, "uPrevRgb");
                condTexel = glGetUniformLocation(condProg, "uTexel");
                condLayout = glGetUniformLocation(condProg, "uLayout");
                condHasPrev = glGetUniformLocation(condProg, "uHasPrev");
                ensureWhiteMaskTexture();
                glShadersReady = true;
            } catch (RuntimeException e) {
                Log.e(TAG, "RVM GL shader compile failed", e);
                failAndStop("rvm_gl_shader_failed");
                return;
            }
        }
        if (!glSizeReady) {
            for (int i = 0; i < RGB_RING_SLOTS; i++) {
                RgbSlot s = rgbRing[i];
                int[] t = new int[1], f = new int[1];
                glGenTextures(1, t, 0);
                glGenFramebuffers(1, f, 0);
                s.tex = t[0];
                s.fbo = f[0];
                s.valid = false;
                glBindTexture(GL_TEXTURE_2D, s.tex);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
                glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, inferW, inferH, 0, GL_RGBA, GL_UNSIGNED_BYTE, null);
                glBindFramebuffer(GL_FRAMEBUFFER, s.fbo);
                glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, s.tex, 0);
            }
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            glBindTexture(GL_TEXTURE_2D, 0);
            if (isEs3) {
                GLES30.glGenBuffers(PBO_COUNT, pboIds, 0);
                int pboBytes = inferW * inferH * 4;
                for (int i = 0; i < PBO_COUNT; i++) {
                    GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, pboIds[i]);
                    GLES30.glBufferData(GLES30.GL_PIXEL_PACK_BUFFER, pboBytes, null, GLES30.GL_STREAM_READ);
                }
                GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
            }
            glSizeReady = true;
        }
    }

    private void ensureRawMaskTexture(int w, int h) {
        if (rawMaskTex != 0 && rawMaskW == w && rawMaskH == h) return;
        if (rawMaskTex != 0) glDeleteTextures(1, new int[] { rawMaskTex }, 0);
        int[] ids = new int[1];
        glGenTextures(1, ids, 0);
        rawMaskTex = ids[0];
        rawMaskW = w;
        rawMaskH = h;
        glBindTexture(GL_TEXTURE_2D, rawMaskTex);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        glTexImage2D(GL_TEXTURE_2D, 0, GLES30.GL_R8, w, h, 0, GLES30.GL_RED, GL_UNSIGNED_BYTE, null);
        glBindTexture(GL_TEXTURE_2D, 0);
    }

    private void ensureMaskRingTextures(int w, int h) {
        if (maskRing[0].tex != 0 && maskRingW == w && maskRingH == h) return;
        maskRingW = w;
        maskRingH = h;
        for (int i = 0; i < MASK_RING_SLOTS; i++) {
            MaskEntry e = maskRing[i];
            if (e.fbo != 0) { glDeleteFramebuffers(1, new int[] { e.fbo }, 0); e.fbo = 0; }
            if (e.tex != 0) { glDeleteTextures(1, new int[] { e.tex }, 0); e.tex = 0; }
            int[] t = new int[1], f = new int[1];
            glGenTextures(1, t, 0);
            glGenFramebuffers(1, f, 0);
            e.tex = t[0];
            e.fbo = f[0];
            e.valid = false;
            e.rgbTex = 0;
            glBindTexture(GL_TEXTURE_2D, e.tex);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
            glTexImage2D(GL_TEXTURE_2D, 0, GLES30.GL_R8, w, h, 0, GLES30.GL_RED, GL_UNSIGNED_BYTE, null);
            glBindFramebuffer(GL_FRAMEBUFFER, e.fbo);
            glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, e.tex, 0);
        }
        glBindFramebuffer(GL_FRAMEBUFFER, 0);
        glBindTexture(GL_TEXTURE_2D, 0);
        lastConditionedMaskIdx = -1;
        lastDrawUsedValidMask = false;
        lastDisplayedMaskTex = 0;
        frozenExitMaskTex = 0;
    }

    private void invalidateMaskRing() {
        for (int i = 0; i < MASK_RING_SLOTS; i++) {
            maskRing[i].valid = false;
            maskRing[i].seq = -1L;
            maskRing[i].ptsUs = -1L;
            maskRing[i].outputGen = -1;
            maskRing[i].resetEpoch = -1;
            maskRing[i].rgbTex = 0;
        }
        lastConditionedMaskIdx = -1;
        lastDrawUsedValidMask = false;
        lastDisplayedMaskTex = 0;
        frozenExitMaskTex = 0;
    }

    private void invalidateRgbRing() {
        for (int i = 0; i < RGB_RING_SLOTS; i++) {
            rgbRing[i].valid = false;
            rgbRing[i].seq = -1L;
            rgbRing[i].resetEpoch = -1;
        }
    }

    private void releaseRgbAndPboResources() {
        cancelPendingPbo();
        for (int i = 0; i < RGB_RING_SLOTS; i++) {
            RgbSlot s = rgbRing[i];
            if (s.fbo != 0) { glDeleteFramebuffers(1, new int[] { s.fbo }, 0); s.fbo = 0; }
            if (s.tex != 0) { glDeleteTextures(1, new int[] { s.tex }, 0); s.tex = 0; }
            s.valid = false;
        }
        if (isEs3 && pboIds[0] != 0) {
            GLES30.glDeleteBuffers(PBO_COUNT, pboIds, 0);
            pboIds[0] = 0;
            pboIds[1] = 0;
        }
        glSizeReady = false;
    }

    private void releaseSizeResources() {
        releaseRgbAndPboResources();
        if (rawMaskTex != 0) { glDeleteTextures(1, new int[] { rawMaskTex }, 0); rawMaskTex = 0; }
        rawMaskW = rawMaskH = 0;
        maskRingW = maskRingH = 0;
        for (int i = 0; i < MASK_RING_SLOTS; i++) {
            MaskEntry e = maskRing[i];
            if (e.fbo != 0) { glDeleteFramebuffers(1, new int[] { e.fbo }, 0); e.fbo = 0; }
            if (e.tex != 0) { glDeleteTextures(1, new int[] { e.tex }, 0); e.tex = 0; }
            e.valid = false;
            e.rgbTex = 0;
        }
        lastConditionedMaskIdx = -1;
        lastDrawUsedValidMask = false;
        lastDisplayedMaskTex = 0;
        frozenExitMaskTex = 0;
    }

    private static int compileShader(int type, String src) {
        int id = glCreateShader(type);
        glShaderSource(id, src);
        glCompileShader(id);
        int[] ok = new int[1];
        glGetShaderiv(id, GL_COMPILE_STATUS, ok, 0);
        if (ok[0] == 0) {
            String log = glGetShaderInfoLog(id);
            glDeleteShader(id);
            throw new IllegalStateException("RVM shader compile failed: " + log);
        }
        return id;
    }

    private static int linkProgram(String vs, String fs) {
        int v = 0, f = 0;
        try {
            v = compileShader(GL_VERTEX_SHADER, vs);
            f = compileShader(GL_FRAGMENT_SHADER, fs);
            int p = glCreateProgram();
            glAttachShader(p, v);
            glAttachShader(p, f);
            glLinkProgram(p);
            int[] ok = new int[1];
            glGetProgramiv(p, GL_LINK_STATUS, ok, 0);
            if (ok[0] == 0) {
                String log = glGetProgramInfoLog(p);
                glDeleteProgram(p);
                throw new IllegalStateException("RVM shader link failed: " + log);
            }
            return p;
        } finally {
            if (v != 0) glDeleteShader(v);
            if (f != 0) glDeleteShader(f);
        }
    }

    private static float clampFinite(float v, float min, float max, float fallback) {
        if (Float.isNaN(v) || Float.isInfinite(v)) return fallback;
        return Math.max(min, Math.min(max, v));
    }
}
