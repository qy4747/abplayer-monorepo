package com.abplayer.xr;

import android.graphics.ImageFormat;
import android.graphics.Rect;
import android.hardware.HardwareBuffer;
import android.hardware.SyncFence;
import android.media.Image;
import android.media.ImageReader;
import android.opengl.GLES11Ext;
import android.opengl.GLES20;
import android.opengl.GLES30;
import android.os.Build;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.Looper;
import android.os.Process;
import android.util.Log;
import android.view.Surface;
import java.io.IOException;
import java.time.Duration;
import java.util.ArrayDeque;

/**
 * Zero-copy MediaCodec -> ImageReader (PRIVATE / USAGE_GPU_SAMPLED_IMAGE) -> AHardwareBuffer ->
 * EGLImageKHR -> GL_TEXTURE_EXTERNAL_OES frame ring, paired with a damped display-VSync media-PTS
 * phase pacer (strictly 1:1 with physical panel VSync) and 2-stage GPU budget circuit breaker
 * (Full Hz -> dynamic 72Hz panel switch -> native fps fallback).
 */
final class VfiFrameRing {
    private static final String TAG = "ABPlayerVfi";

    static final int MODE_OFF = 0;
    static final int MODE_72HZ = 1;
    static final int MODE_FULL_FPS = 2;

    static final int MAX_IMAGES = 10;
    private static final long IMAGE_USAGE_GPU_SAMPLED = 256L; // HardwareBuffer.USAGE_GPU_SAMPLED_IMAGE
    private static final long FENCE_AWAIT_MS = 10L;
    private static final long GPU_RETIRE_MAX_AGE_NS = 45_000_000L;
    private static final long MAX_PAIR_SPAN_US = 165_000L; // ~6 fps lower bound (~10-33fps nominal)
    private static final long MIN_PAIR_SPAN_US = 28_500L;  // ~35 fps upper bound (skip 50/60fps sources)
    private static final long DISCONTINUITY_JUMP_US = 240_000L;
    private static final float ENDPOINT_SNAP_EPS = 0.045f;

    static final int SLOT_FREE = 0;
    static final int SLOT_READY = 1;
    static final int SLOT_RETIRING = 2;

    interface GlBridge {
        int genOesTexture();
        void deleteOesTexture(int tex);
        long bindHardwareBuffer(HardwareBuffer buffer, int oesTex);
        void destroyEglImage(long eglImage);
        long createGpuFence();
        boolean isGpuFenceSignaled(long fence);
        default boolean awaitGpuFence(long fence, long timeoutNs) { return isGpuFenceSignaled(fence); }
        default void finishGpu() {}
        void deleteGpuFence(long fence);
    }

    static final GlBridge DEFAULT_GL_BRIDGE = new GlBridge() {
        @Override
        public int genOesTexture() {
            int[] ids = new int[1];
            GLES20.glGenTextures(1, ids, 0);
            int target = GLES11Ext.GL_TEXTURE_EXTERNAL_OES;
            GLES20.glBindTexture(target, ids[0]);
            GLES20.glTexParameteri(target, GLES20.GL_TEXTURE_MIN_FILTER, GLES20.GL_LINEAR);
            GLES20.glTexParameteri(target, GLES20.GL_TEXTURE_MAG_FILTER, GLES20.GL_LINEAR);
            GLES20.glTexParameteri(target, GLES20.GL_TEXTURE_WRAP_S, GLES20.GL_CLAMP_TO_EDGE);
            GLES20.glTexParameteri(target, GLES20.GL_TEXTURE_WRAP_T, GLES20.GL_CLAMP_TO_EDGE);
            GLES20.glBindTexture(target, 0);
            return ids[0];
        }

        @Override
        public void deleteOesTexture(int tex) {
            if (tex != 0) GLES20.glDeleteTextures(1, new int[] { tex }, 0);
        }

        @Override
        public long bindHardwareBuffer(HardwareBuffer buffer, int oesTex) {
            return PlayerAPI.BindHardwareBufferToOesTexture(buffer, oesTex);
        }

        @Override
        public void destroyEglImage(long eglImage) {
            if (eglImage != 0L) PlayerAPI.DestroyHardwareBufferEglImage(eglImage);
        }

        @Override
        public long createGpuFence() {
            return GLES30.glFenceSync(GLES30.GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
        }

        @Override
        public boolean isGpuFenceSignaled(long fence) {
            if (fence == 0L) return true;
            int res = GLES30.glClientWaitSync(fence, 0, 0L);
            return res == GLES30.GL_ALREADY_SIGNALED || res == GLES30.GL_CONDITION_SATISFIED;
        }

        @Override
        public boolean awaitGpuFence(long fence, long timeoutNs) {
            if (fence == 0L) return true;
            int res = GLES30.glClientWaitSync(fence, GLES30.GL_SYNC_FLUSH_COMMANDS_BIT, Math.max(0L, timeoutNs));
            if (res == GLES30.GL_ALREADY_SIGNALED || res == GLES30.GL_CONDITION_SATISFIED) {
                return true;
            }
            if (res == GLES30.GL_WAIT_FAILED) {
                finishGpu();
                return true;
            }
            return false;
        }

        @Override
        public void finishGpu() {
            GLES20.glFinish();
        }

        @Override
        public void deleteGpuFence(long fence) {
            if (fence != 0L) GLES30.glDeleteSync(fence);
        }
    };

    static final class Slot {
        int state = SLOT_FREE;
        int oesTex;
        long eglImage;
        Image image;
        HardwareBuffer buffer;
        long gpuFence;
        long retireQueuedNs;

        long seq = -1L;
        long ptsUs = -1L;
        long mediaMs = -1L;
        long releaseNs;
        int width;
        int height;
        int hdrTransfer;
        final float[] matrix = new float[16];
    }

    static final class Selection {
        Slot slotA;
        Slot slotB;
        float phase;
        long displayPtsUs;
        long displayMediaMs;
        int audioLeadMs;
        boolean interpolate;
    }

    private static final class PendingFrame {
        final Image image;
        final HardwareBuffer buffer;
        final long imageTimestampNs;
        final int dataSpace;
        final int bufW;
        final int bufH;
        final int cropL, cropT, cropR, cropB;

        PendingFrame(Image image, HardwareBuffer buffer, long imageTimestampNs, int dataSpace,
                     int bufW, int bufH, Rect crop) {
            this.image = image;
            this.buffer = buffer;
            this.imageTimestampNs = imageTimestampNs;
            this.dataSpace = dataSpace;
            this.bufW = bufW;
            this.bufH = bufH;
            if (crop != null && crop.width() > 0 && crop.height() > 0) {
                this.cropL = Math.max(0, crop.left);
                this.cropT = Math.max(0, crop.top);
                this.cropR = Math.min(bufW, crop.right);
                this.cropB = Math.min(bufH, crop.bottom);
            } else {
                this.cropL = 0;
                this.cropT = 0;
                this.cropR = bufW;
                this.cropB = bufH;
            }
        }

        void closeQuietly() {
            try { buffer.close(); } catch (Throwable ignored) {}
            try { image.close(); } catch (Throwable ignored) {}
        }
    }

    private final GlBridge glBridge;
    private final Handler glHandler;
    private final Runnable onFrameQueuedOnGl;
    private final Runnable onZeroCopyFailedOnGl;
    private final Slot[] slots = new Slot[MAX_IMAGES];
    private final ArrayDeque<PendingFrame> inbox = new ArrayDeque<>(MAX_IMAGES);
    private final ArrayDeque<Runnable> pendingMainCloses = new ArrayDeque<>(4);
    private final Selection selection = new Selection();
    private final Selection prewarm = new Selection();

    private HandlerThread readerThread;
    private Handler readerHandler;
    private ImageReader reader;
    private Surface readerSurface;
    private VideoOutput.Input boundOwner;
    private int readerWidth;
    private int readerHeight;
    private boolean closed;
    private boolean zeroCopyUnsupported;
    private volatile boolean readerDrainRetryPending;
    private boolean reclaimPollScheduled;

    private int requestedMode = MODE_OFF;
    private boolean mattingHoldEnabled = false;
    private long mattingDelayNs = 55_000_000L;
    private int budgetStepDown = 0; // 0 = nominal, 1 = full->72Hz stepdown, 2 = circuit-broken off
    private boolean synthesisPressure;
    private int windowSamples = 0;
    private int windowVsyncChecks = 0;
    private long windowWorkSumNs = 0L;
    private long windowMaxWorkNs = 0L;
    private int windowOverruns = 0;
    private int consecutiveOverBudgetWindows = 0;
    private long lastTelemetryLogNs = 0L;

    // Media-to-display VSync PLL clock state (speed-aware anchor model)
    private boolean clockInitialized;
    private long clockAnchorPtsUs;
    private double clockAnchorReleaseNs;
    private float clockSpeed = 1.0f;
    private double estFrameIntervalUs = 41_667.0;
    private long lastIngestedPtsUs = -1L;
    private long totalInterpolatedFrames = 0L;
    private long totalKeyframeSnaps = 0L;
    private Slot displayedSlotA;
    private Slot displayedSlotB;

    VfiFrameRing(Handler glHandler, Runnable onFrameQueuedOnGl, Runnable onZeroCopyFailedOnGl) {
        this(DEFAULT_GL_BRIDGE, glHandler, onFrameQueuedOnGl, onZeroCopyFailedOnGl);
    }

    VfiFrameRing(GlBridge glBridge, Handler glHandler, Runnable onFrameQueuedOnGl, Runnable onZeroCopyFailedOnGl) {
        this.glBridge = glBridge;
        this.glHandler = glHandler;
        this.onFrameQueuedOnGl = onFrameQueuedOnGl;
        this.onZeroCopyFailedOnGl = onZeroCopyFailedOnGl;
        for (int i = 0; i < MAX_IMAGES; i++) {
            slots[i] = new Slot();
        }
    }

    void setRequestedMode(int mode) {
        int clamped = Math.max(MODE_OFF, Math.min(MODE_FULL_FPS, mode));
        if (this.requestedMode != clamped) {
            boolean shouldReset = (this.requestedMode == MODE_OFF || clamped == MODE_OFF
                || (this.requestedMode == MODE_72HZ && clamped == MODE_FULL_FPS));
            this.requestedMode = clamped;
            if (shouldReset) {
                resetBudgetBreaker();
            }
        }
    }

    int requestedMode() { return requestedMode; }

    void setMattingHold(boolean enabled, long delayNs) {
        this.mattingHoldEnabled = enabled;
        if (delayNs > 0L) {
            this.mattingDelayNs = Math.max(38_000_000L, Math.min(180_000_000L, delayNs));
        }
    }

    boolean isMattingHoldActive() {
        return mattingHoldEnabled && !zeroCopyUnsupported && !closed;
    }

    int effectiveMode() {
        if (requestedMode == MODE_OFF || zeroCopyUnsupported || budgetStepDown >= 2) return MODE_OFF;
        if (requestedMode == MODE_FULL_FPS && budgetStepDown == 1) return MODE_72HZ;
        return requestedMode;
    }

    boolean isBudgetTripped() { return budgetStepDown >= 2; }
    int synthesisPixelLimit(boolean picoFlatMono) {
        return picoFlatMono && synthesisPressure && (long) readerWidth * readerHeight > 3_686_400L
            ? 2_073_600 : 3_686_400;
    }
    boolean isSteppedDownTo72() { return requestedMode != MODE_OFF && budgetStepDown == 1; }
    boolean isZeroCopyUnsupported() { return zeroCopyUnsupported; }
    VideoOutput.Input boundOwner() { return boundOwner; }
    Surface surface() { return readerSurface; }

    void resetBudgetBreaker() {
        budgetStepDown = 0;
        synthesisPressure = false;
        windowSamples = 0;
        windowVsyncChecks = 0;
        windowWorkSumNs = 0L;
        windowMaxWorkNs = 0L;
        windowOverruns = 0;
        consecutiveOverBudgetWindows = 0;
    }

    /** Records a VSync tick intentionally skipped by the 60fps cadence pacer on 90/120Hz panels. */
    void recordSkippedCadenceVsync(long vsyncDeltaNs, long nominalVsyncPeriodNs) {
        if (effectiveMode() == MODE_OFF) return;
        windowVsyncChecks++;
        if (nominalVsyncPeriodNs > 0L && vsyncDeltaNs > (nominalVsyncPeriodNs * 165L) / 100L
                && vsyncDeltaNs < 200_000_000L) {
            windowOverruns++;
        }
    }

    void recordRenderTelemetry(long vfiGlWorkNs, long vsyncDeltaNs, long nominalVsyncPeriodNs) {
        recordRenderTelemetry(vfiGlWorkNs, vsyncDeltaNs, nominalVsyncPeriodNs, false, 0f, "oes-zero-copy");
    }

    /** Records GL work duration and VSync interval to enforce automatic step-down / circuit break. */
    void recordRenderTelemetry(long vfiGlWorkNs, long vsyncDeltaNs, long nominalVsyncPeriodNs,
                               boolean holding, float clashRatio, String route) {
        int eff = effectiveMode();
        if (eff == MODE_OFF) return;
        long clampedWork = Math.max(0L, vfiGlWorkNs);
        // Cap single-frame cold GLSL compile outliers at 40ms in the rolling mean while preserving raw maxGpuMs
        long budgetWork = Math.min(clampedWork, 40_000_000L);
        windowSamples++;
        windowVsyncChecks++;
        windowWorkSumNs += budgetWork;
        if (clampedWork > windowMaxWorkNs) windowMaxWorkNs = clampedWork;
        if (nominalVsyncPeriodNs > 0L && vsyncDeltaNs > (nominalVsyncPeriodNs * 165L) / 100L
                && vsyncDeltaNs < 200_000_000L) {
            windowOverruns++;
        }
        if (windowSamples < 90) return;

        double avgWorkMs = (windowWorkSumNs / (double) windowSamples) / 1_000_000.0;
        double maxWorkMs = windowMaxWorkNs / 1_000_000.0;
        double overrunRatio = windowOverruns / (double) Math.max(windowSamples, windowVsyncChecks);
        windowSamples = 0;
        windowVsyncChecks = 0;
        windowWorkSumNs = 0L;
        windowMaxWorkNs = 0L;
        windowOverruns = 0;

        long nowNs = System.nanoTime();
        if (lastTelemetryLogNs == 0L || (nowNs - lastTelemetryLogNs) >= 3_000_000_000L) {
            lastTelemetryLogNs = nowNs;
            Log.i(TAG, String.format(java.util.Locale.US,
                "route=%s req=%d eff=%d stepDown=%d avgGpuMs=%.2f maxGpuMs=%.2f overrun=%.1f%% interp=%d snaps=%d hold=%d clash=%.2f%%",
                route != null ? route : "vfi", requestedMode, eff, budgetStepDown,
                avgWorkMs, maxWorkMs, overrunRatio * 100.0,
                totalInterpolatedFrames, totalKeyframeSnaps, holding ? 1 : 0, clashRatio * 100.0));
        }

        // At 72 Hz use the full-rate warning threshold to shed synthesis work before a trip.
        // Keep the lower cost until the reader/mode resets. Never discard a bad window.
        boolean fullOverBudget = avgWorkMs > 10.5 || overrunRatio > 0.28;
        if (eff == MODE_72HZ && fullOverBudget) synthesisPressure = true;
        boolean overBudget = (eff == MODE_FULL_FPS) ? fullOverBudget : (avgWorkMs > 13.2 || overrunRatio > 0.34);
        if (overBudget) {
            consecutiveOverBudgetWindows++;
            if (consecutiveOverBudgetWindows >= 2) {
                consecutiveOverBudgetWindows = 0;
                if (eff == MODE_FULL_FPS && budgetStepDown == 0) {
                    budgetStepDown = 1;
                    Log.w(TAG, String.format(java.util.Locale.US,
                        "VFI stepped down Full->72Hz (avgWorkMs=%.2f overrun=%.2f)", avgWorkMs, overrunRatio));
                } else {
                    budgetStepDown = 2;
                    Log.w(TAG, String.format(java.util.Locale.US,
                        "VFI circuit breaker tripped->native fps (avgWorkMs=%.2f overrun=%.2f)", avgWorkMs, overrunRatio));
                }
            }
        } else {
            consecutiveOverBudgetWindows = 0;
        }
    }

    /** Ensures the zero-copy ImageReader matches (owner, width, height). Returns true if active. */
    boolean ensureReader(VideoOutput.Input owner, int width, int height) {
        if (closed || zeroCopyUnsupported || owner == null || !owner.live || width < 64 || height < 64) {
            return false;
        }
        int evenW = width & ~1;
        int evenH = height & ~1;
        if (reader != null && boundOwner == owner && readerWidth == evenW && readerHeight == evenH) {
            return true;
        }
        boolean newOwner = (boundOwner != owner);
        // Serialize old ImageReader teardown through main Looper whenever a previous owner was bound,
        // even if boundOwner.live just turned false while main thread is mid ExoPlayer.release().
        boolean hadPrevOwner = (reader != null && boundOwner != null);
        Runnable closeOld = detachReaderAndSlots(false, hadPrevOwner);
        if (closeOld != null) {
            if (hadPrevOwner) {
                pendingMainCloses.addLast(closeOld);
            } else {
                closeOld.run();
            }
        }
        if (newOwner) {
            resetBudgetBreaker();
        }
        try {
            HandlerThread ht = new HandlerThread("ABPlayer VFI reader", Process.THREAD_PRIORITY_DISPLAY);
            ht.start();
            Handler rh = new Handler(ht.getLooper());
            ImageReader ir = ImageReader.newInstance(
                evenW, evenH, ImageFormat.PRIVATE, MAX_IMAGES, IMAGE_USAGE_GPU_SAMPLED);
            Surface surf = ir.getSurface();
            ir.setOnImageAvailableListener(this::onImageAvailableOnReaderThread, rh);
            this.readerThread = ht;
            this.readerHandler = rh;
            this.reader = ir;
            this.readerSurface = surf;
            this.boundOwner = owner;
            this.readerWidth = evenW;
            this.readerHeight = evenH;
            resetClock();
            return true;
        } catch (Throwable t) {
            Log.w(TAG, "Zero-copy PRIVATE ImageReader unavailable, disabling on-device VFI", t);
            zeroCopyUnsupported = true;
            // Preserve pendingMainCloses so VideoOutput can swap ExoPlayer away before closing old reader.
            Runnable failClose = detachReaderAndSlots(false, false);
            if (failClose != null) failClose.run();
            return false;
        }
    }

    private void onImageAvailableOnReaderThread(ImageReader ir) {
        if (closed || ir != reader) return;
        boolean queuedAny = false;
        boolean drainedToEmpty = false;
        for (int attempt = 0; attempt < MAX_IMAGES * 2; attempt++) {
            Image img = null;
            try {
                img = ir.acquireNextImage();
            } catch (IllegalStateException full) {
                // All MAX_IMAGES buffers are currently checked out. Drop an un-ingested inbox
                // frame first so acquisition succeeds immediately; if all buffers sit in GL slots,
                // arm a retry and ask the GL thread to reclaim so edge-triggered onImageAvailable
                // can never deadlock the MediaCodec BufferQueue.
                PendingFrame dropped = null;
                synchronized (inbox) {
                    if (!inbox.isEmpty()) dropped = inbox.removeFirst();
                }
                if (dropped != null) {
                    dropped.closeQuietly();
                    continue;
                }
                readerDrainRetryPending = true;
                glHandler.post(this::reclaimSlotForStarvedReaderOnGlThread);
                drainedToEmpty = true;
                break;
            } catch (Throwable t) {
                drainedToEmpty = true;
                break;
            }
            if (img == null) {
                drainedToEmpty = true;
                break;
            }
            boolean handedOff = false;
            HardwareBuffer hb = null;
            try {
                if (Build.VERSION.SDK_INT >= 33) {
                    try (SyncFence fence = img.getFence()) {
                        if (fence != null && fence.isValid()) {
                            fence.await(Duration.ofMillis(FENCE_AWAIT_MS));
                        }
                    } catch (IOException ignored) {}
                }
                hb = img.getHardwareBuffer();
                if (hb == null) continue;
                int ds = Build.VERSION.SDK_INT >= 33 ? img.getDataSpace() : 0;
                int bw = hb.getWidth() > 0 ? hb.getWidth() : img.getWidth();
                int bh = hb.getHeight() > 0 ? hb.getHeight() : img.getHeight();
                PendingFrame pf = new PendingFrame(img, hb, img.getTimestamp(), ds, bw, bh, img.getCropRect());
                PendingFrame dropped = null;
                synchronized (inbox) {
                    if (closed || ir != reader) {
                        pf.closeQuietly();
                        handedOff = true;
                        return;
                    }
                    if (inbox.size() >= 3) {
                        dropped = inbox.removeFirst();
                    }
                    inbox.addLast(pf);
                    handedOff = true;
                    queuedAny = true;
                }
                if (dropped != null) dropped.closeQuietly();
            } finally {
                if (!handedOff) {
                    if (hb != null) { try { hb.close(); } catch (Throwable ignored) {} }
                    try { img.close(); } catch (Throwable ignored) {}
                }
            }
        }
        if (!drainedToEmpty && !closed && ir == reader) {
            readerDrainRetryPending = true;
            glHandler.post(this::reclaimSlotForStarvedReaderOnGlThread);
        }
        if (queuedAny) {
            glHandler.post(this::drainInboxOnGlThread);
        }
    }

    private void reclaimSlotForStarvedReaderOnGlThread() {
        reclaimPollScheduled = false;
        if (closed) return;
        drainInboxOnGlThread();
        drainRetiringSlots(false);
        if (countFreeSlots() == 0) {
            int safeOldest = findOldestReclaimableReadySlot(true);
            if (safeOldest < 0) safeOldest = findOldestReclaimableReadySlot(false);
            if (safeOldest >= 0) {
                if (slots[safeOldest] == displayedSlotA) displayedSlotA = null;
                if (slots[safeOldest] == displayedSlotB) displayedSlotB = null;
                releaseSlotPayload(slots[safeOldest], false);
            }
        }
        if (countFreeSlots() == 0) {
            // Every buffer is still referenced by an unsignaled GPU fence. Never rip a live
            // HardwareBuffer out from under the GPU; retire the oldest ready slot so it frees
            // the instant its fence signals (or hits GPU_RETIRE_MAX_AGE_NS), and re-poll briefly.
            int oldest = findOldestReadySlot(false);
            if (oldest >= 0) {
                markSlotRetiring(slots[oldest]);
                drainRetiringSlots(false);
            }
        }
        scheduleReaderDrainRetryIfNeeded();
        if (readerDrainRetryPending && countFreeSlots() == 0 && !reclaimPollScheduled && !closed) {
            reclaimPollScheduled = true;
            glHandler.postDelayed(this::reclaimSlotForStarvedReaderOnGlThread, 4L);
        }
    }

    private void scheduleReaderDrainRetryIfNeeded() {
        if (!readerDrainRetryPending || closed) return;
        final ImageReader ir = this.reader;
        final Handler rh = this.readerHandler;
        if (ir == null || rh == null) return;
        if (countFreeSlots() == 0) return;
        readerDrainRetryPending = false;
        rh.post(() -> onImageAvailableOnReaderThread(ir));
    }

    /** Ingests all pending hardware frames onto GL OES textures via EGLImageKHR (zero pixel copy). */
    void drainInboxOnGlThread() {
        drainRetiringSlots(false);
        boolean ingestedAny = false;
        while (true) {
            PendingFrame pf;
            synchronized (inbox) {
                pf = inbox.pollFirst();
            }
            if (pf == null) break;
            if (closed || boundOwner == null || !boundOwner.live) {
                pf.closeQuietly();
                continue;
            }
            int generation = boundOwner.seekGen;
            long[] meta = boundOwner.takeTimePrecise(pf.imageTimestampNs, pf.dataSpace);
            if (meta == null) {
                pf.closeQuietly();
                continue;
            }
            long ptsUs = meta[0];
            long releaseNs = meta[1];
            int hdrTransfer = (int) meta[2];

            if (lastIngestedPtsUs >= 0L) {
                long deltaUs = ptsUs - lastIngestedPtsUs;
                if (deltaUs < -35_000L || deltaUs > DISCONTINUITY_JUMP_US) {
                    retireAllReadySlots();
                    drainRetiringSlots(false);
                    resetClock();
                } else if (deltaUs >= 6_000L && deltaUs <= MAX_PAIR_SPAN_US) {
                    estFrameIntervalUs = estFrameIntervalUs * 0.82 + deltaUs * 0.18;
                }
            }
            lastIngestedPtsUs = ptsUs;

            int slotIdx = acquireFreeSlot();
            if (slotIdx < 0) {
                // Prefer reclaiming an unsampled or GPU-completed ready slot without violating live fences.
                int safeOldest = findOldestReclaimableReadySlot(true);
                if (safeOldest < 0) safeOldest = findOldestReclaimableReadySlot(false);
                if (safeOldest >= 0) {
                    if (slots[safeOldest] == displayedSlotA) displayedSlotA = null;
                    if (slots[safeOldest] == displayedSlotB) displayedSlotB = null;
                    releaseSlotPayload(slots[safeOldest], false);
                    slotIdx = acquireFreeSlot();
                }
            }
            if (slotIdx < 0) {
                int oldest = findOldestReadySlot(false);
                if (oldest >= 0) {
                    markSlotRetiring(slots[oldest]);
                    drainRetiringSlots(false);
                    slotIdx = acquireFreeSlot();
                }
            }
            if (slotIdx < 0) {
                pf.closeQuietly();
                continue;
            }

            Slot s = slots[slotIdx];
            if (s.oesTex == 0) {
                s.oesTex = glBridge.genOesTexture();
            }
            long eglImg = glBridge.bindHardwareBuffer(pf.buffer, s.oesTex);
            if (eglImg == 0L) {
                pf.closeQuietly();
                Log.w(TAG, "BindHardwareBufferToOesTexture returned 0; falling back to SurfaceTexture");
                zeroCopyUnsupported = true;
                if (onZeroCopyFailedOnGl != null) onZeroCopyFailedOnGl.run();
                return;
            }

            long nowNs = System.nanoTime();
            long mediaMs = ptsUs / 1000L;
            if (!boundOwner.consumeCurrentFrame(mediaMs, nowNs, generation)) {
                glBridge.destroyEglImage(eglImg);
                pf.closeQuietly();
                continue;
            }

            s.state = SLOT_READY;
            s.eglImage = eglImg;
            s.image = pf.image;
            s.buffer = pf.buffer;
            s.gpuFence = 0L;
            s.seq = boundOwner.frameSeq;
            s.ptsUs = ptsUs;
            s.mediaMs = mediaMs;
            s.releaseNs = releaseNs > 0L ? releaseNs : nowNs;
            s.width = Math.max(1, pf.cropR - pf.cropL);
            s.height = Math.max(1, pf.cropB - pf.cropT);
            s.hdrTransfer = hdrTransfer;
            fillCropTransformMatrix(s.matrix, pf.bufW, pf.bufH, pf.cropL, pf.cropT, pf.cropR, pf.cropB);

            updateClockSample(s.ptsUs, s.releaseNs);
            trimExcessReadySlots();
            ingestedAny = true;
        }
        if (ingestedAny && onFrameQueuedOnGl != null) {
            onFrameQueuedOnGl.run();
        }
    }

    /**
     * Fills a 4x4 column-major transform matrix compatible with ABPlayer shaders that evaluate
     * (uTransform * vec4(p.x, 1.0 - p.y, 0.0, 1.0)).xy where p=(0,0) is top-left and AHB row 0 is top.
     */
    static void fillCropTransformMatrix(float[] m, int bufW, int bufH, int cropL, int cropT, int cropR, int cropB) {
        float bw = Math.max(1, bufW);
        float bh = Math.max(1, bufH);
        float u0 = cropL / bw;
        float uSpan = Math.max(1, cropR - cropL) / bw;
        float v0 = cropT / bh;
        float vSpan = Math.max(1, cropB - cropT) / bh;
        for (int i = 0; i < 16; i++) m[i] = 0f;
        m[0] = uSpan;
        m[5] = -vSpan;
        m[10] = 1f;
        m[12] = u0;
        m[13] = v0 + vSpan;
        m[15] = 1f;
    }

    void setPlaybackSpeed(float speed) {
        float clamped = (Float.isFinite(speed) && speed > 0.1f) ? speed : 1.0f;
        if (Math.abs(clockSpeed - clamped) > 0.005f) {
            clockSpeed = clamped;
            resetClock();
        }
    }

    private void updateClockSample(long ptsUs, long releaseNs) {
        float speed = (Float.isFinite(clockSpeed) && clockSpeed > 0.1f) ? clockSpeed : 1.0f;
        if (!clockInitialized) {
            clockAnchorPtsUs = ptsUs;
            clockAnchorReleaseNs = (double) releaseNs;
            clockInitialized = true;
            return;
        }
        double predictedReleaseNs = clockAnchorReleaseNs + ((double) (ptsUs - clockAnchorPtsUs)) * (1000.0 / speed);
        double errNs = (double) releaseNs - predictedReleaseNs;
        if (Math.abs(errNs) > 200_000_000.0) {
            clockAnchorPtsUs = ptsUs;
            clockAnchorReleaseNs = (double) releaseNs;
        } else {
            clockAnchorReleaseNs += errNs * 0.06;
        }
    }

    void resetClock() {
        clockInitialized = false;
        lastIngestedPtsUs = -1L;
    }

    void flushFrames() {
        synchronized (inbox) {
            while (!inbox.isEmpty()) inbox.removeFirst().closeQuietly();
        }
        retireAllReadySlots();
        drainRetiringSlots(false);
        resetClock();
    }

    boolean hasReadyFrames() {
        for (int i = 0; i < MAX_IMAGES; i++) {
            if (slots[i].state == SLOT_READY) return true;
        }
        return false;
    }

    Slot latestReadySlot() {
        Slot best = null;
        for (int i = 0; i < MAX_IMAGES; i++) {
            Slot s = slots[i];
            if (s.state == SLOT_READY && (best == null || s.ptsUs > best.ptsUs || (s.ptsUs == best.ptsUs && s.seq > best.seq))) {
                best = s;
            }
        }
        return best;
    }

    private long displayLeadNs(float playbackSpeed, long extraSyncDelayNs) {
        float speed = (Float.isFinite(playbackSpeed) && playbackSpeed > 0.1f) ? playbackSpeed : 1.0f;
        long nominalLeadNs = Math.round(estFrameIntervalUs * 1000.0 * 1.28 / speed);
        return Math.max(extraSyncDelayNs, Math.max(38_000_000L, Math.min(145_000_000L, nominalLeadNs)));
    }

    // A decoder can queue several future frames. Warming the newest pair evicts flow still in use.
    Selection pairForPrewarm(long nextVsyncNs, long vsyncPeriodNs, float playbackSpeed, long extraSyncDelayNs) {
        if (!clockInitialized || effectiveMode() == MODE_OFF) return null;
        float speed = (Float.isFinite(playbackSpeed) && playbackSpeed > 0.1f) ? playbackSpeed : 1.0f;
        bracketDisplayTime(prewarm, nextVsyncNs, vsyncPeriodNs, displayLeadNs(speed, extraSyncDelayNs), speed);
        if (prewarm.slotA == null || prewarm.slotB == null) return null;
        long spanUs = prewarm.slotB.ptsUs - prewarm.slotA.ptsUs;
        return (spanUs >= MIN_PAIR_SPAN_US && spanUs <= MAX_PAIR_SPAN_US) ? prewarm : null;
    }

    /**
     * Computes the exact bracketing pair (slotA, slotB) and interpolation phase for a display VSync.
     */
    Selection selectForDisplay(long vsyncFrameNs, long vsyncPeriodNs, float playbackSpeed,
                               long extraSyncDelayNs, boolean playing) {
        drainRetiringSlots(false);
        selection.slotA = null;
        selection.slotB = null;
        selection.phase = 0f;
        selection.interpolate = false;

        Slot latest = latestReadySlot();
        if (latest == null) return null;

        float speed = (Float.isFinite(playbackSpeed) && playbackSpeed > 0.1f) ? playbackSpeed : 1.0f;
        if (Math.abs(clockSpeed - speed) > 0.005f) {
            clockSpeed = speed;
        }
        boolean mattingOnly = mattingHoldEnabled && effectiveMode() == MODE_OFF;
        long leadNs = displayLeadNs(speed, mattingOnly ? 0L : extraSyncDelayNs);
        if (mattingOnly) {
            // Keep matting lead comfortably inside the ready-slot window (+2 VSync display lookahead)
            // so targetPtsUs stays off the oldest-slot eviction edge on 60fps / high-speed streams.
            long maxRingLeadNs = Math.max(55_000_000L,
                Math.round(estFrameIntervalUs * 1000.0 * 3.5 / speed) + 2L * Math.max(4_000_000L, vsyncPeriodNs));
            long desired = Math.max(mattingDelayNs, extraSyncDelayNs);
            leadNs = Math.max(leadNs, Math.min(desired, maxRingLeadNs));
            leadNs = Math.max(38_000_000L, Math.min(180_000_000L, leadNs));
        }
        selection.audioLeadMs = (int) Math.round(leadNs / 1_000_000.0);

        int effMode = effectiveMode();
        if (effMode == MODE_OFF && mattingHoldEnabled && playing && clockInitialized) {
            Slot earliest = bracketDisplayTime(selection, vsyncFrameNs, vsyncPeriodNs, leadNs, speed);
            Slot chosen = selection.slotA != null ? selection.slotA : earliest;
            if (chosen == null) chosen = latest;
            selection.slotA = chosen;
            selection.slotB = chosen;
            selection.phase = 0f;
            selection.interpolate = false;
            selection.displayPtsUs = chosen.ptsUs;
            selection.displayMediaMs = chosen.mediaMs;
            displayedSlotA = chosen;
            displayedSlotB = chosen;
            retireSlotsOlderThan(chosen.ptsUs, chosen, chosen);
            return selection;
        }
        if (!playing || !clockInitialized || effMode == MODE_OFF) {
            selection.slotA = latest;
            selection.slotB = latest;
            selection.displayPtsUs = latest.ptsUs;
            selection.displayMediaMs = latest.mediaMs;
            displayedSlotA = latest;
            displayedSlotB = latest;
            retireSlotsOlderThan(latest.ptsUs - 90_000L, latest, latest);
            return selection;
        }

        Slot earliest = bracketDisplayTime(selection, vsyncFrameNs, vsyncPeriodNs, leadNs, speed);
        Slot lower = selection.slotA;
        Slot upper = selection.slotB;
        long targetPtsUs = selection.displayPtsUs;

        if (lower == null) {
            // Target is slightly ahead of earliest buffered frame
            selection.slotA = earliest;
            selection.slotB = earliest;
            selection.displayPtsUs = earliest.ptsUs;
            selection.displayMediaMs = earliest.mediaMs;
            displayedSlotA = earliest;
            displayedSlotB = earliest;
            return selection;
        }

        // Release frames strictly older than lower so ImageReader keeps ample free buffers
        retireSlotsOlderThan(lower.ptsUs, lower, upper != null ? upper : lower);

        if (upper == null) {
            selection.slotA = lower;
            selection.slotB = lower;
            selection.displayPtsUs = lower.ptsUs;
            selection.displayMediaMs = lower.mediaMs;
            displayedSlotA = lower;
            displayedSlotB = lower;
            totalKeyframeSnaps++;
            return selection;
        }

        long spanUs = upper.ptsUs - lower.ptsUs;
        if (spanUs < MIN_PAIR_SPAN_US || spanUs > MAX_PAIR_SPAN_US) {
            // Source is already >=35fps (e.g. 50/60fps) or paused/sparse (<6fps): present nearest frame cleanly
            Slot chosen = (targetPtsUs - lower.ptsUs) * 2L >= spanUs ? upper : lower;
            selection.slotA = chosen;
            selection.slotB = chosen;
            selection.displayPtsUs = chosen.ptsUs;
            selection.displayMediaMs = chosen.mediaMs;
            displayedSlotA = chosen;
            displayedSlotB = chosen;
            return selection;
        }

        float rawPhase = Math.max(0f, Math.min(1f, (float) (targetPtsUs - lower.ptsUs) / (float) spanUs));
        if (rawPhase <= ENDPOINT_SNAP_EPS) {
            selection.slotA = lower;
            selection.slotB = lower;
            selection.phase = 0f;
            selection.displayPtsUs = lower.ptsUs;
            selection.displayMediaMs = lower.mediaMs;
            displayedSlotA = lower;
            displayedSlotB = lower;
            totalKeyframeSnaps++;
            return selection;
        }
        if (rawPhase >= (1f - ENDPOINT_SNAP_EPS)) {
            selection.slotA = upper;
            selection.slotB = upper;
            selection.phase = 1f;
            selection.displayPtsUs = upper.ptsUs;
            selection.displayMediaMs = upper.mediaMs;
            displayedSlotA = upper;
            displayedSlotB = upper;
            totalKeyframeSnaps++;
            return selection;
        }

        selection.slotA = lower;
        selection.slotB = upper;
        selection.phase = rawPhase;
        selection.displayPtsUs = lower.ptsUs + Math.round(rawPhase * spanUs);
        selection.displayMediaMs = selection.displayPtsUs / 1000L;
        selection.interpolate = true;
        displayedSlotA = lower;
        displayedSlotB = upper;
        totalInterpolatedFrames++;
        return selection;
    }

    private Slot bracketDisplayTime(Selection out, long vsyncFrameNs, long vsyncPeriodNs, long leadNs, float playbackSpeed) {
        float speed = (Float.isFinite(playbackSpeed) && playbackSpeed > 0.1f) ? playbackSpeed : 1.0f;
        long predictedDisplayNs = vsyncFrameNs + 2L * Math.max(4_000_000L, vsyncPeriodNs);
        double targetWallNs = (double) (predictedDisplayNs - leadNs);
        long targetPtsUs = clockAnchorPtsUs + Math.round((targetWallNs - clockAnchorReleaseNs) * (speed / 1000.0));
        Slot lower = null, upper = null, earliest = null;
        for (Slot s : slots) {
            if (s.state != SLOT_READY) continue;
            if (earliest == null || s.ptsUs < earliest.ptsUs) earliest = s;
            if (s.ptsUs <= targetPtsUs && (lower == null || s.ptsUs > lower.ptsUs)) lower = s;
            if (s.ptsUs > targetPtsUs && (upper == null || s.ptsUs < upper.ptsUs)) upper = s;
        }
        out.slotA = lower;
        out.slotB = upper;
        out.displayPtsUs = targetPtsUs;
        return earliest;
    }

    /** Attaches a fresh GPU completion fence after GL commands reading slotA / slotB have been issued. */
    void markSlotSampledByGpu(Slot slot) {
        if (slot == null || slot.state == SLOT_FREE) return;
        if (slot.gpuFence != 0L) {
            glBridge.deleteGpuFence(slot.gpuFence);
        }
        slot.gpuFence = glBridge.createGpuFence();
    }

    private int acquireFreeSlot() {
        for (int i = 0; i < MAX_IMAGES; i++) {
            if (slots[i].state == SLOT_FREE) return i;
        }
        return -1;
    }

    private int findOldestReadySlot(boolean excludeDisplayed) {
        int oldestIdx = -1;
        long oldestPts = Long.MAX_VALUE;
        for (int i = 0; i < MAX_IMAGES; i++) {
            Slot s = slots[i];
            if (s.state != SLOT_READY) continue;
            if (excludeDisplayed && (s == displayedSlotA || s == displayedSlotB)) continue;
            if (s.ptsUs < oldestPts) {
                oldestPts = s.ptsUs;
                oldestIdx = i;
            }
        }
        return oldestIdx;
    }

    private int findOldestReclaimableReadySlot(boolean excludeDisplayed) {
        int oldestIdx = -1;
        long oldestPts = Long.MAX_VALUE;
        for (int i = 0; i < MAX_IMAGES; i++) {
            Slot s = slots[i];
            if (s.state != SLOT_READY) continue;
            if (excludeDisplayed && (s == displayedSlotA || s == displayedSlotB)) continue;
            if (s.gpuFence != 0L && !glBridge.isGpuFenceSignaled(s.gpuFence)) continue;
            if (s.ptsUs < oldestPts) {
                oldestPts = s.ptsUs;
                oldestIdx = i;
            }
        }
        return oldestIdx;
    }

    private void trimExcessReadySlots() {
        while (countReadySlots() > 5) {
            int oldest = findOldestReadySlot(false);
            if (oldest < 0) break;
            // Allow 1 extra buffered slot during a decode burst only when ample free buffers
            // remain for retiring fences and MediaCodec, avoiding premature eviction of displayedSlot.
            if (countReadySlots() <= 6 && countFreeSlots() >= 3
                    && (slots[oldest] == displayedSlotA || slots[oldest] == displayedSlotB)) {
                break;
            }
            markSlotRetiring(slots[oldest]);
        }
        drainRetiringSlots(false);
    }

    private int countFreeSlots() {
        int n = 0;
        for (int i = 0; i < MAX_IMAGES; i++) {
            if (slots[i].state == SLOT_FREE) n++;
        }
        return n;
    }

    private int countReadySlots() {
        int n = 0;
        for (int i = 0; i < MAX_IMAGES; i++) {
            if (slots[i].state == SLOT_READY) n++;
        }
        return n;
    }

    private void retireSlotsOlderThan(long minKeepPtsUs, Slot keepA, Slot keepB) {
        for (int i = 0; i < MAX_IMAGES; i++) {
            Slot s = slots[i];
            if (s.state == SLOT_READY && s != keepA && s != keepB && s.ptsUs < minKeepPtsUs) {
                markSlotRetiring(s);
            }
        }
    }

    private void retireAllReadySlots() {
        displayedSlotA = null;
        displayedSlotB = null;
        for (int i = 0; i < MAX_IMAGES; i++) {
            if (slots[i].state == SLOT_READY) {
                markSlotRetiring(slots[i]);
            }
        }
    }

    private void markSlotRetiring(Slot s) {
        if (s.state != SLOT_READY) return;
        if (s == displayedSlotA) displayedSlotA = null;
        if (s == displayedSlotB) displayedSlotB = null;
        s.state = SLOT_RETIRING;
        s.retireQueuedNs = System.nanoTime();
    }

    void drainRetiringSlots(boolean forceImmediate) {
        long now = System.nanoTime();
        boolean freedAny = false;
        for (int i = 0; i < MAX_IMAGES; i++) {
            Slot s = slots[i];
            if (s.state != SLOT_RETIRING) continue;
            boolean signaled = forceImmediate
                || s.gpuFence == 0L
                || glBridge.isGpuFenceSignaled(s.gpuFence);
            if (!signaled && (now - s.retireQueuedNs) >= GPU_RETIRE_MAX_AGE_NS) {
                signaled = glBridge.awaitGpuFence(s.gpuFence, 10_000_000L);
            }
            if (!signaled) continue;
            releaseSlotPayload(s, false);
            freedAny = true;
        }
        if (freedAny) {
            scheduleReaderDrainRetryIfNeeded();
        }
    }

    private void releaseSlotPayload(Slot s, boolean deleteOesTex) {
        if (s.gpuFence != 0L) {
            glBridge.deleteGpuFence(s.gpuFence);
            s.gpuFence = 0L;
        }
        if (s.eglImage != 0L) {
            glBridge.destroyEglImage(s.eglImage);
            s.eglImage = 0L;
        }
        if (s.buffer != null) {
            try { s.buffer.close(); } catch (Throwable ignored) {}
            s.buffer = null;
        }
        if (s.image != null) {
            try { s.image.close(); } catch (Throwable ignored) {}
            s.image = null;
        }
        if (deleteOesTex && s.oesTex != 0) {
            glBridge.deleteOesTexture(s.oesTex);
            s.oesTex = 0;
        }
        s.seq = -1L;
        s.ptsUs = -1L;
        s.mediaMs = -1L;
        s.state = SLOT_FREE;
    }

    void flushPendingClosesAfterMainSwap() {
        if (pendingMainCloses.isEmpty()) return;
        final Runnable[] tasks = pendingMainCloses.toArray(new Runnable[0]);
        pendingMainCloses.clear();
        Runnable runAll = () -> {
            for (Runnable r : tasks) {
                if (r != null) r.run();
            }
        };
        try {
            new Handler(Looper.getMainLooper()).post(runAll);
            return;
        } catch (Throwable ignored) {}
        runAll.run();
    }

    private Runnable detachReaderAndSlots(boolean deleteOesTextures, boolean drainUntilClosed) {
        final ImageReader oldReader = this.reader;
        final Surface oldSurface = this.readerSurface;
        final Handler oldHandler = this.readerHandler;
        final HandlerThread oldThread = this.readerThread;
        this.reader = null;
        this.readerSurface = null;
        this.readerHandler = null;
        this.readerThread = null;
        this.boundOwner = null;
        this.readerWidth = 0;
        this.readerHeight = 0;
        this.readerDrainRetryPending = false;

        if (oldReader != null) {
            if (drainUntilClosed && oldHandler != null) {
                // Keep draining any in-flight MediaCodec output buffers until main thread completes setVideoSurface
                try {
                    oldReader.setOnImageAvailableListener(ir -> {
                        try {
                            Image img = ir.acquireNextImage();
                            if (img != null) img.close();
                        } catch (Throwable ignored) {}
                    }, oldHandler);
                } catch (Throwable ignored) {}
            } else {
                try { oldReader.setOnImageAvailableListener(null, null); } catch (Throwable ignored) {}
            }
        }
        synchronized (inbox) {
            while (!inbox.isEmpty()) inbox.removeFirst().closeQuietly();
        }
        displayedSlotA = null;
        displayedSlotB = null;
        boolean needGpuFinish = false;
        for (int i = 0; i < MAX_IMAGES; i++) {
            if (slots[i].gpuFence != 0L) {
                if (!glBridge.awaitGpuFence(slots[i].gpuFence, 30_000_000L)) {
                    needGpuFinish = true;
                    break;
                }
            }
        }
        if (needGpuFinish) {
            glBridge.finishGpu();
        }
        for (int i = 0; i < MAX_IMAGES; i++) {
            releaseSlotPayload(slots[i], deleteOesTextures);
        }
        resetClock();

        if (oldReader == null && oldSurface == null && oldThread == null) {
            return null;
        }
        Runnable closeTask = () -> {
            if (oldReader != null) {
                try { oldReader.setOnImageAvailableListener(null, null); } catch (Throwable ignored) {}
                try { oldReader.close(); } catch (Throwable ignored) {}
            }
            if (oldSurface != null) {
                try { oldSurface.release(); } catch (Throwable ignored) {}
            }
            if (oldThread != null) {
                oldThread.quitSafely();
            }
        };
        return () -> {
            if (oldHandler != null) {
                if (!oldHandler.post(closeTask)) closeTask.run();
            } else {
                closeTask.run();
            }
        };
    }

    void releaseReaderAndSlots(boolean deleteOesTextures) {
        releaseReaderAndSlots(deleteOesTextures, false);
    }

    void releaseReaderAndSlots(boolean deleteOesTextures, boolean awaitMainSurfaceSwap) {
        Runnable curClose = detachReaderAndSlots(deleteOesTextures, awaitMainSurfaceSwap);
        if (curClose != null) {
            pendingMainCloses.addLast(curClose);
        }
        if (pendingMainCloses.isEmpty()) return;
        if (awaitMainSurfaceSwap) {
            flushPendingClosesAfterMainSwap();
            return;
        }
        while (!pendingMainCloses.isEmpty()) {
            Runnable r = pendingMainCloses.removeFirst();
            if (r != null) r.run();
        }
    }

    void close() {
        if (closed) return;
        closed = true;
        releaseReaderAndSlots(true);
    }

    String formatStatus() {
        return String.format(java.util.Locale.US,
            "req=%d eff=%d stepDown=%d ready=%d interp=%d snaps=%d estMs=%.2f",
            requestedMode, effectiveMode(), budgetStepDown, countReadySlots(),
            totalInterpolatedFrames, totalKeyframeSnaps, estFrameIntervalUs / 1000.0);
    }
}
