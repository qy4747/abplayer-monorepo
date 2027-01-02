package com.abplayer.xr;

import android.content.Context;
import android.graphics.SurfaceTexture;
import android.hardware.display.DisplayManager;
import android.opengl.*;
import android.os.Build;
import android.os.Handler;
import android.os.HandlerThread;
import android.util.Log;
import android.view.Choreographer;
import android.view.Display;
import android.view.Surface;
import java.io.*;
import java.nio.*;
import java.util.ArrayDeque;
import java.util.concurrent.atomic.AtomicBoolean;
import static android.opengl.EGL14.*;
import static android.opengl.GLES20.*;

/** One EGL owner for both compositor windows. Each decoder has its own OES texture. */
final class VideoOutput {
    interface Events {
        default void swapVideoSurface(Input input, Surface surface, boolean customSurface) {}
        default void nudgeSurfaceRestore(Input input) {}
        void inputReady(Input input, Surface surface);
        void prepared(Input input);
        void presented(Input input, boolean pano, long mediaMs, boolean switched);
        void presentedUnityRgb(Input input, long mediaMs, boolean switched);
        void depthStateChanged(Input owner, String state, String backend, String profile, String detail);
        void flatStereoPackingReady(int epoch);
        default void chromaKeyFailed(String reason, int epoch) {}
        default void rvmStateChanged(int epoch, String state, int tier, float progress,
                                     String backend, float inferMs, int audioDelayMs, String detail) {}
        default void rvmShaderFailed(String reason, int epoch) {}
        void failed(Input input, String reason);
    }
    static final class Input {
        static final int DS_STANDARD_MASK = 0x3F << 16;
        static final int DS_TRANSFER_MASK = 0x1F << 22;

        static final class FrameMeta {
            final long releaseNs, mediaMs, ptsUs;
            final int sourceTransfer, codecTransfer, colorSpace, codecColorStandard, seekGen;
            final String sampleMimeType, codecs, decoderName;
            FrameMeta(long releaseNs, long mediaMs, long ptsUs, int sourceTransfer, int codecTransfer,
                      String sampleMimeType, String codecs, int colorSpace, int codecColorStandard, String decoderName,
                      int seekGen) {
                this.releaseNs = releaseNs;
                this.mediaMs = mediaMs;
                this.ptsUs = ptsUs;
                this.sourceTransfer = sourceTransfer;
                this.codecTransfer = codecTransfer;
                this.sampleMimeType = sampleMimeType != null ? sampleMimeType : "";
                this.codecs = codecs != null ? codecs : "";
                this.colorSpace = colorSpace;
                this.codecColorStandard = codecColorStandard;
                this.decoderName = decoderName != null ? decoderName : "";
                this.seekGen = seekGen;
            }
        }

        final String track, content, session;
        volatile long requestedMs;
        volatile int layout, width, height;
        volatile float pixelRatio = 1;
        private final ArrayDeque<FrameMeta> times = new ArrayDeque<>();
        int texture;
        volatile int hdrTransfer, dataSpace;
        volatile int sourceTransfer = -1, codecTransfer = -1, colorSpace = -1, codecColorStandard = -1;
        volatile String sampleMimeType = "", codecs = "", currentDecoderName = "pending", frameDecoderName = "pending";
        volatile boolean dvProfile5;
        volatile boolean dv5RestoreBlocked;
        boolean dv5FailureReported;
        volatile int dv5InputMode = 1;
        private SurfaceTexture decoder;
        private Surface surface;
        final float[] matrix = new float[16];
        volatile long frameMs = -1;
        volatile long frameSeq = 0;
        volatile long frameReleaseNs = 0L;
        volatile boolean live = true;
        private boolean ready;
        private boolean awaitingSeekFrame;
        private boolean playerBuffering;
        volatile int seekGen;
        private int rendererSeekGen;
        private boolean staleSurfaceFrame;
        private long seekBaselineSeq = -1L;
        private long seekTargetMs = -1L;
        private long seekStartedNs = 0L;
        private long seekReadyNs = 0L;
        long surfaceTextureSeq = 0L; // GL thread only: increments solely on real SurfaceTexture.updateTexImage()
        long awaitingSurfaceTextureSeq = -1L; // GL thread only: >=0 while awaiting post-swap SurfaceTexture frame
        long surfaceRestoreEpoch = 0L; // GL thread only: monotonic generation per surface restore

        Input(String track, String content, String session, long position, int layout) {
            this.track = track;
            this.content = content;
            this.session = session;
            requestedMs = position;
            this.layout = layout;
        }
        String tag(String value) { return track + '\u001f' + content + '\u001f' + session + '\u001f' + value; }
        // Codec metadata may arrive ahead of the image. Keep transfer, codec, color standard, decoder, and microsecond PTS together.
        synchronized void metadata(long releaseNs, long ptsUs, int transfer) {
            metadata(releaseNs, ptsUs, transfer, -1, sampleMimeType, codecs, colorSpace, codecColorStandard, currentDecoderName);
        }
        synchronized void metadata(long releaseNs, long ptsUs, int sourceXfer, int codecXfer,
                                   String mime, String codecStr, int cs, int codecStd, String decoderName) {
            if (times.size() == 32) times.removeFirst();
            times.addLast(new FrameMeta(releaseNs, ptsUs / 1000L, ptsUs, sourceXfer, codecXfer,
                mime, codecStr, cs, codecStd, decoderName, rendererSeekGen));
        }

        /** Returns -1 if static DV5 ICtCp->SDR restore must not run; otherwise 1 (undo BT.2020 NCL OES) or 2 (undo BT.709 OES). */
        static int detectDv5InputMode(String mime, String codecStr, int cs, int ds, int codecStd, int codecXfer,
                                      String decoder, int sourceXfer) {
            // Require explicit Profile 5 codec string; never guess on generic/empty video/dolby-vision (could be P7/P8.1).
            if (!DecodeCapabilities.isDolbyVisionProfile5Codec(codecStr)) return -1;
            // Require confirmed non-DV decoder identity (never guess while "pending" or empty, and never double-convert hardware DV decoders).
            if (decoder == null || decoder.trim().isEmpty() || "pending".equalsIgnoreCase(decoder.trim())) return -1;
            if (DecodeCapabilities.isHardwareDvDecoder(decoder)) return -1;
            int dsStandard = ds & DS_STANDARD_MASK;
            int dsTransfer = ds & DS_TRANSFER_MASK;
            int stdBt709 = 1 << 16;
            int stdBt2020 = 6 << 16;
            int xferLinear = 1 << 22;
            int xferSrgb = 2 << 22;
            int xferSmpte170M = 3 << 22;
            int xferSt2084 = 7 << 22;
            int xferHlg = 8 << 22;
            // Reject SDR, HLG, or Linear buffers/codec transfers so mapped outputs or HLG are never overwritten as PQ ICtCp.
            if (codecXfer == android.media.MediaFormat.COLOR_TRANSFER_SDR_VIDEO
                    || codecXfer == android.media.MediaFormat.COLOR_TRANSFER_HLG
                    || codecXfer == android.media.MediaFormat.COLOR_TRANSFER_LINEAR
                    || dsTransfer == xferSrgb
                    || dsTransfer == xferSmpte170M
                    || dsTransfer == xferHlg
                    || dsTransfer == xferLinear) {
                return -1;
            }
            // Require confirmed PQ transfer from the resolved buffer/codec/source transfer chain.
            int effectiveTransfer = codecXfer > 0 ? codecXfer : sourceXfer;
            if (dsTransfer != 0) {
                effectiveTransfer = dsTransfer == xferSt2084
                    ? android.media.MediaFormat.COLOR_TRANSFER_ST2084
                    : (dsTransfer == xferHlg
                        ? android.media.MediaFormat.COLOR_TRANSFER_HLG
                        : android.media.MediaFormat.COLOR_TRANSFER_SDR_VIDEO);
            }
            if (effectiveTransfer != android.media.MediaFormat.COLOR_TRANSFER_ST2084) return -1;
            // Require a known OES color standard. Only fall back to codecStd when DataSpace standard is UNSPECIFIED (0).
            if (dsStandard != 0) {
                if (dsStandard == stdBt709) return 2;
                if (dsStandard == stdBt2020) return 1;
                return -1;
            }
            if (codecStd == android.media.MediaFormat.COLOR_STANDARD_BT709) return 2;
            if (codecStd == android.media.MediaFormat.COLOR_STANDARD_BT2020) return 1;
            return -1;
        }
        synchronized void retargetRequestedMs(long positionMs) {
            requestedMs = Math.max(0L, positionMs);
            times.clear();
        }
        synchronized int beginSeek(long targetMs) {
            seekGen++;
            awaitingSeekFrame = true;
            seekBaselineSeq = frameSeq;
            seekTargetMs = targetMs >= 0L ? targetMs : -1L;
            seekStartedNs = System.nanoTime();
            seekReadyNs = 0L;
            return seekGen;
        }
        synchronized void onRendererSeek(int generation) {
            rendererSeekGen = generation;
        }
        synchronized void markDiscontinuity() {
            long now = System.nanoTime();
            // Preserve a fresh exact seek target if seek() already armed one.
            if (awaitingSeekFrame && seekTargetMs >= 0L && seekStartedNs > 0L && (now - seekStartedNs) < 500_000_000L) {
                return;
            }
            awaitingSeekFrame = true;
            seekBaselineSeq = frameSeq;
            seekTargetMs = -1L;
            seekStartedNs = now;
            seekReadyNs = 0L;
        }
        synchronized void clearPendingSeek() {
            awaitingSeekFrame = false;
            seekTargetMs = -1L;
            seekStartedNs = 0L;
            seekReadyNs = 0L;
        }
        synchronized void setPlayerBuffering(boolean buffering) {
            playerBuffering = buffering;
            if (buffering) {
                // Re-entering BUFFERING invalidates any earlier READY timestamp.
                seekReadyNs = 0L;
            }
        }
        synchronized void onPlayerReady() {
            playerBuffering = false;
            if (awaitingSeekFrame && seekReadyNs == 0L) {
                seekReadyNs = System.nanoTime();
            }
        }
        private boolean hasSeekTimedOut(long nowNs) {
            // Never expire protection while Media3 is actively buffering a seek target.
            if (playerBuffering) return false;
            if (seekStartedNs <= 0L) return false;
            if (seekReadyNs > 0L) return (nowNs - seekReadyNs) > 500_000_000L;
            return (nowNs - seekStartedNs) > 1_500_000_000L;
        }
        synchronized boolean isAwaitingSeekFrame(long nowNs) {
            if (!awaitingSeekFrame) return false;
            // Unblock only when not buffering (e.g. no-op paused seek or coarse keyframe after STATE_READY).
            if (hasSeekTimedOut(nowNs)) {
                awaitingSeekFrame = false;
                seekTargetMs = -1L;
                seekReadyNs = 0L;
                return false;
            }
            return true;
        }
        synchronized boolean consumeCurrentFrame(long mediaMs, long nowNs, int generation) {
            if (generation != seekGen) return false;
            onFrameConsumed(mediaMs, nowNs);
            return true;
        }
        synchronized void onFrameConsumed(long mediaMs, long nowNs) {
            frameMs = mediaMs;
            frameSeq++;
            if (!awaitingSeekFrame) return;
            if (frameSeq <= seekBaselineSeq) return;
            // Target-proximity allow-list: rejects both pre-seek frames AND delayed frames from
            // intermediate rapid seeks (e.g. 10s -> 40s -> 90s) until a frame near the latest target lands.
            if (seekTargetMs >= 0L && Math.abs(mediaMs - seekTargetMs) > 2000L && !hasSeekTimedOut(nowNs)) {
                return;
            }
            awaitingSeekFrame = false;
            seekTargetMs = -1L;
            seekReadyNs = 0L;
        }
        synchronized long takeTime(long timestamp) {
            long[] res = takeTimeInternal(timestamp, 0, false);
            return res != null ? (res[0] / 1000L) : -1L;
        }
        synchronized long[] takeTimePrecise(long timestamp, int imageDataSpace) {
            return takeTimeInternal(timestamp, imageDataSpace, true);
        }
        private long[] takeTimeInternal(long timestamp, int overrideDataSpace, boolean useOverride) {
            // MediaCodec timestamps a timed surface release in nanoseconds. Some
            // codecs use media PTS for the immediate first (possibly paused) frame.
            FrameMeta nearest = null;
            long error = Long.MAX_VALUE;
            for (FrameMeta t : times) {
                long ptsNs = t.ptsUs * 1000L;
                long d = Math.min(Math.abs(timestamp - t.releaseNs), Math.abs(timestamp - ptsNs));
                if (d < error) { nearest = t; error = d; }
            }
            if (nearest == null || error > 50_000_000L && times.size() != 1) return null;
            while (times.removeFirst() != nearest) { /* earlier codec frames were superseded */ }
            if (!useOverride) staleSurfaceFrame = nearest.seekGen != seekGen;
            if (nearest.seekGen != seekGen) return null;
            long now = System.nanoTime();
            long relNs = nearest.releaseNs;
            frameReleaseNs = (relNs > 0L && Math.abs(now - relNs) <= 1_000_000_000L) ? relNs : now;
            sourceTransfer = nearest.sourceTransfer;
            codecTransfer = nearest.codecTransfer;
            sampleMimeType = nearest.sampleMimeType;
            codecs = nearest.codecs;
            colorSpace = nearest.colorSpace;
            codecColorStandard = nearest.codecColorStandard;
            frameDecoderName = nearest.decoderName;
            updateTransfer(overrideDataSpace, useOverride);
            return new long[] { nearest.ptsUs, frameReleaseNs, hdrTransfer };
        }
        private void updateTransfer(int overrideDataSpace, boolean useOverride) {
            int transfer = codecTransfer > 0 ? codecTransfer : sourceTransfer;
            if (android.os.Build.VERSION.SDK_INT >= 33) {
                dataSpace = useOverride ? overrideDataSpace : (decoder != null ? decoder.getDataSpace() : 0);
                int actual = android.hardware.DataSpace.getTransfer(dataSpace);
                if (actual != android.hardware.DataSpace.TRANSFER_UNSPECIFIED) {
                    transfer = actual == android.hardware.DataSpace.TRANSFER_ST2084 ?
                            android.media.MediaFormat.COLOR_TRANSFER_ST2084 :
                            actual == android.hardware.DataSpace.TRANSFER_HLG ?
                            android.media.MediaFormat.COLOR_TRANSFER_HLG :
                            android.media.MediaFormat.COLOR_TRANSFER_SDR_VIDEO;
                }
            }
            int detectedDv5 = detectDv5InputMode(
                sampleMimeType, codecs, colorSpace, dataSpace, codecColorStandard, codecTransfer, frameDecoderName, sourceTransfer);
            if (detectedDv5 >= 0) {
                dvProfile5 = true;
                dv5InputMode = detectedDv5;
                hdrTransfer = 1;
            } else {
                dvProfile5 = false;
                dv5RestoreBlocked = false;
                dv5FailureReported = false;
                // A decoder that honoured the SDR request must bypass the shader conversion.
                hdrTransfer = transfer == android.media.MediaFormat.COLOR_TRANSFER_ST2084 ? 1 :
                        transfer == android.media.MediaFormat.COLOR_TRANSFER_HLG ? 2 : 0;
            }
        }
        float aspect() {
            return width * pixelRatio / Math.max(1, height) * (layout == 1 ? .5f : layout == 2 ? 2f : 1f);
        }
    }

    private final Events events;
    private final Context context;
    final Handler gl;
    private final HandlerThread thread = new HandlerThread("ABPlayer video GL", android.os.Process.THREAD_PRIORITY_DISPLAY);
    private final PlayerAPI bridge;
    private final FloatBuffer quad = ByteBuffer.allocateDirect(32).order(ByteOrder.nativeOrder()).asFloatBuffer();
    private EGLDisplay display = EGL_NO_DISPLAY;
    private EGLContext egl = EGL_NO_CONTEXT;
    private EGLConfig config;
    private boolean isEs3;
    private boolean hasDepthBuffer;
    private EGLSurface idle = EGL_NO_SURFACE, flat = EGL_NO_SURFACE, pano = EGL_NO_SURFACE, light = EGL_NO_SURFACE;
    private int flatWidth, flatHeight, panoWidth, panoHeight;
    private HardwareFrames lighting;
    private NativeDepthPipeline depthPipeline;
    private NativeVideoEnhancePipeline enhancePipeline;
    private VfiFrameRing vfiRing;
    private Input vfiSwappedOwner;
    private Surface vfiSwappedSurface;
    private Input vfiBreakerOwner;
    private int vfiBreakerW;
    private int vfiBreakerH;
    private boolean vfiVsyncScheduled;
    private boolean vfiFallbackScheduled;
    private long lastVfiVsyncNs;
    private float vfiPlaybackSpeed = 1.0f;
    private int appliedVfiAudioDelayMs = 0;
    private VfiFrameRing.Slot activeVfiKeyframeSlot;
    private int activeVfiSynthesizedTex;
    private long activeVfiDisplayMediaMs = -1L;
    private long lastVfiLightSeq = -1L;
    private boolean vfiHasPresentedFrame = false;
    private long lastRvmPresentedSlotSeq = -1L;
    private int lastRvmPresentedMaskTex = 0;
    private float lastRvmPresentedMix = -1f;
    private float openXrRefreshHz = 0f;
    private static final String[] NAMES = {"uTexture","uAspectRatio","uCornerRNorm","uFeatherWidth","uCrop","uLayout",
        "uTexel","uTransform","uTransition","uOutput","uImmersive","uSliderValue","uPreviewMode","uPreviewHorizontalFov","uFlatten","uFxOriginOffset","uPanoDisparity","uPanoZoom","uRelightBlend",
        "uWarpMapTex","uCutGuardTex","uOnDevice3D","uDepthMix","uWarpScale","uWarpBias","uWarpTexSize",
        "uHeldFrame","uHeldY","uHeldUV","uSyncPulse","uSyncWave","uOutwardPad","uAlphaA","uAlphaB","uMonoHalf",
        "uSrMode","uSrStrength","uSrLumaTex","uSaturation","uPanoVerticalOffset","uChromaMode","uChromaParams","uEyeSwap"};
    private static final String FLAT_VERTEX_SHADER =
        "attribute vec2 aPosition; varying vec2 vTexCoord; void main(){gl_Position=vec4(aPosition,0.,1.); vTexCoord=vec2(aPosition.x,-aPosition.y)*0.5+0.5;}";
    private static final class FlatProgram {
        final int id, position, blurLocation, hdrLocation, sharpenLocation, dv5InputModeLocation;
        final int rvmMaskLocation, rvmParamsLocation, rvmMaskTexelLocation;
        final int[] uniform = new int[NAMES.length];
        FlatProgram(int id) {
            this.id = id;
            for (int i = 0; i < NAMES.length; i++) uniform[i] = glGetUniformLocation(id, NAMES[i]);
            position = glGetAttribLocation(id, "aPosition");
            blurLocation = glGetUniformLocation(id, "uBlurStrength");
            hdrLocation = glGetUniformLocation(id, "uHdrTransfer");
            sharpenLocation = glGetUniformLocation(id, "uPictureSharpen");
            dv5InputModeLocation = glGetUniformLocation(id, "uDv5InputMode");
            rvmMaskLocation = glGetUniformLocation(id, "uRvmMaskTex");
            rvmParamsLocation = glGetUniformLocation(id, "uRvmParams");
            rvmMaskTexelLocation = glGetUniformLocation(id, "uRvmMaskTexel");
        }
    }
    private FlatProgram baseProgram, sgsrProgram, chromaProgram, rvmProgram, dv5Program, dv5ChromaProgram;
    private boolean sgsrProgramFailed, chromaProgramFailed, rvmProgramFailed, dv5ProgramFailed, dv5ChromaProgramFailed;
    private NativeRvmPipeline rvmPipeline;
    private Input rvmOwner;
    private int rvmConfigEpoch = 0;
    private int rvmMaxAllowedTier = NativeRvmPipeline.TIER_BALANCED;
    private long rvmBalancedMinIntervalMs = NativeRvmPipeline.QUEST_BALANCED_INTERVAL_MS;
    private long rvmEcoMinIntervalMs = NativeRvmPipeline.QUEST_ECO_INTERVAL_MS;
    private int rvmThermalModerateCapTier = NativeRvmPipeline.TIER_ECO;
    private int rvmThermalSevereCapTier = NativeRvmPipeline.TIER_OFF;
    private int rvmThermalExitLevel = 3;
    private boolean rvmPumpScheduled;
    private long rvmPumpDueNs;
    private String cachedGlRenderer = "";
    private final AtomicBoolean rvmWakeupPending = new AtomicBoolean(false);
    private boolean lastDrawAborted;
    private int program;
    private String flatFragmentSource;
    private String hdrSource;
    private volatile Input active;
    private Input candidate;
    private Input depthOwner;
    private boolean panoMode, flatEnabled, unityRgbEnabled, unityRgbHighRes;
    private boolean flatMonoHalfAllowed, flatLastDrawnMonoHalf;
    private int pendingStereoPackingEpoch = -1;
    private int unityRgbMaxW = 1280, unityRgbMaxH = 720;
    private int outputGeneration = 1;
    private int projection;
    private float corner=.08f, feather=.084f, crop=.015f, panoDisparity=0f, panoZoom=1.0f, panoVerticalOffset=0f, immersive, slider=.61146724f, relightBlend=0f, outwardPad=0f, blur, screenAspect;
    private float pictureSaturation = 1.0f;
    private float pictureSharpen;
    private static final int DRAW_SGSR = 1, DRAW_ANIME = 2, DRAW_RCAS = 4, DRAW_VFI = 8, DRAW_SHARPEN = 16;
    private int drawSr;
    volatile int renderedEnhancement = -1;
    private int chromaMode = 0;
    private float chromaTolerance = 0.26f, chromaSmoothness = 0.08f, chromaSpillSuppression = 0.65f;
    private boolean stereoEyeSwap = false;
    private boolean vfiSuppressedByNativeAlpha = false;
    private long transitionStart, transitionNs, requestedTransitionNs;
    private boolean unfolding;
    private float nativeEyeFlatten;
    private long foldingStart;
    private boolean forceCommitPending;
    private long lastPresentNs;
    private long lastFlatSwapNs;
    private long lastLightingExportNs;
    private float observedFlatHz;
    private boolean geometryDrawScheduled;
    private boolean depthPumpScheduled;
    private long depthPumpDueNs;
    private static final long GEOMETRY_REDRAW_INTERVAL_NS = 33_000_000L;
    private static final long FLAT_LIGHTING_EXPORT_INTERVAL_NS = 50_000_000L;
    private static final long DEFAULT_VSYNC_PERIOD_NS = 11_111_111L;
    private static final long DEFAULT_SYNC_DELAY_MS = 122L;
    private static final long VSYNC_GPU_PHASE_OFFSET_MS = 3L;
    private static final long HOLD_TOLERANCE_NS = 3_000_000L;
    private static final long PULSE_RISE_NS = 55_000_000L;
    private static final long PULSE_HOLD_MAX_NS = 150_000_000L;
    private static final long PULSE_FALL_NS = 180_000_000L;
    private static final long PULSE_WAVE_NS = 360_000_000L;
    private static final long IDLE_3D_RESOURCE_TTL_MS = 20_000L;
    private float displayRefreshHz = 90f;
    private long vsyncPeriodNs = DEFAULT_VSYNC_PERIOD_NS;
    private int syncDelayMs = (int) DEFAULT_SYNC_DELAY_MS;
    private long syncDelayNs = 11L * DEFAULT_VSYNC_PERIOD_NS;
    private Choreographer choreographer;
    private boolean heldVsyncScheduled;
    private boolean heldPhaseDelayed;
    private long pendingVsyncRefNs;
    private long lastVsyncCallbackNs;
    private long vsyncIntervalSumNs;
    private int vsyncIntervalSamples;
    private boolean vsyncRateLogged;
    private HeldFrames held;
    private boolean syncActive;
    private boolean syncPlaying = true;
    private long syncPausedAtNs;
    private int displayedSlot = -1;
    private long lastArrivedMs = -1L;
    private float syncPulse;
    private float syncWave;
    private int pulsePhase;
    private long pulseStartNs;
    private long pulsePeakNs;
    private long pulseFadeStartNs;
    private boolean pulsePeakDone;
    private boolean heldPresentScheduled;
    private boolean syncPulseScheduled;
    private boolean idle3DReleaseScheduled;
    private long syncPresentedCount, syncDroppedCount, syncOverflowCount;
    private final AtomicBoolean depthWakeupPending = new AtomicBoolean(false);
    private final Runnable geometryRedraw = () -> {
        geometryDrawScheduled = false;
        drawActive(false);
    };
    private final Runnable depthPump = () -> {
        depthPumpScheduled = false;
        depthPumpDueNs = 0L;
        tickDepthPipeline();
    };
    private final Runnable depthWakeupTask = () -> {
        depthWakeupPending.set(false);
        tickDepthPipeline();
    };
    private final Runnable depthWakeupBridge = this::onDepthWakeupFromWorker;
    private void onDepthWakeupFromWorker() {
        if (depthWakeupPending.compareAndSet(false, true)) {
            gl.post(depthWakeupTask);
        }
    }
    private final Runnable rvmPump = () -> {
        rvmPumpScheduled = false;
        rvmPumpDueNs = 0L;
        tickRvmPipeline();
    };
    private final Runnable rvmWakeupTask = () -> {
        rvmWakeupPending.set(false);
        tickRvmPipeline();
    };
    private final Runnable rvmWakeupBridge = this::onRvmWakeupFromWorker;
    private void onRvmWakeupFromWorker() {
        if (rvmWakeupPending.compareAndSet(false, true)) {
            gl.post(rvmWakeupTask);
        }
    }
    private void resetRvmPresentTracking() {
        lastRvmPresentedSlotSeq = -1L;
        lastRvmPresentedMaskTex = 0;
        lastRvmPresentedMix = -1f;
    }

    private static final String DEVICE = Build.DEVICE != null ? Build.DEVICE.toLowerCase(java.util.Locale.US) : "";
    private static final String MODEL = Build.MODEL != null ? Build.MODEL.toLowerCase(java.util.Locale.US) : "";
    static final boolean IS_QUEST_3_FAMILY = DEVICE.contains("eureka") || DEVICE.contains("panther") || MODEL.contains("quest 3");

    private boolean isRvmSupportedHardware() {
        String fp = Build.FINGERPRINT != null ? Build.FINGERPRINT.toLowerCase(java.util.Locale.US) : "";
        String hw = Build.HARDWARE != null ? Build.HARDWARE.toLowerCase(java.util.Locale.US) : "";
        String prod = Build.PRODUCT != null ? Build.PRODUCT.toLowerCase(java.util.Locale.US) : "";
        if (fp.contains("generic") || fp.contains("emulator") || MODEL.contains("emulator")
                || MODEL.contains("sdk_gphone") || hw.contains("goldfish") || hw.contains("ranchu")
                || prod.contains("sdk_gphone") || prod.contains("emulator")) {
            return false;
        }
        // Explicitly reject Quest 1 / Quest 2 / Quest Pro (XR2 Gen 1 / Adreno 650 class).
        if (DEVICE.contains("hollywood") || DEVICE.contains("monterey") || DEVICE.contains("seacliff")
                || MODEL.contains("quest 2") || MODEL.contains("quest pro")) {
            return false;
        }
        // Allow Quest 3 (eureka), Quest 3S (panther), PICO Space Pro (b3110/swan), or Adreno 740+/8xx GPUs.
        if (IS_QUEST_3_FAMILY || DEVICE.contains("b3110") || DEVICE.contains("swan") || MODEL.contains("space pro")) {
            return true;
        }
        String glRend = cachedGlRenderer != null ? cachedGlRenderer.toLowerCase(java.util.Locale.US) : "";
        return glRend.contains("adreno") && (glRend.contains("740") || glRend.contains("750") || glRend.contains("830") || glRend.contains("840"));
    }
    private final Runnable presentHeld = () -> {
        heldPresentScheduled = false;
        onPresentHeld(System.nanoTime());
    };
    private final Runnable presentHeldPhased = () -> {
        heldPhaseDelayed = false;
        onPresentHeld(pendingVsyncRefNs);
    };
    private final Choreographer.FrameCallback heldVsyncCallback = frameTimeNanos -> {
        heldVsyncScheduled = false;
        onHeldVsync(frameTimeNanos);
    };
    private final Choreographer.FrameCallback vfiVsyncCallback = frameTimeNanos -> {
        vfiVsyncScheduled = false;
        onVfiVsync(frameTimeNanos);
    };
    private final Runnable vfiFallbackTick = () -> {
        vfiFallbackScheduled = false;
        onVfiVsync(System.nanoTime());
    };
    private final Runnable syncPulseTick = () -> {
        syncPulseScheduled = false;
        onSyncPulseTick();
    };
    private final Runnable releaseIdle3DResources = () -> {
        idle3DReleaseScheduled = false;
        if (!syncActive && (depthPipeline == null || !depthPipeline.isActiveOrExiting())) {
            if (held != null) held.release();
            if (depthPipeline != null) depthPipeline.releaseIdleResources();
        }
    };
    private void cancelIdle3DRelease() {
        if (idle3DReleaseScheduled) {
            gl.removeCallbacks(releaseIdle3DResources);
            idle3DReleaseScheduled = false;
        }
    }
    private void scheduleIdle3DRelease() {
        cancelIdle3DRelease();
        idle3DReleaseScheduled = true;
        gl.postDelayed(releaseIdle3DResources, IDLE_3D_RESOURCE_TTL_MS);
    }
    // Captured only while a frame is actually queued to the compositor.
    interface PresentedFrameListener { void onFrame(Input input, int width, int height, boolean switched); }
    PresentedFrameListener frameListener;

    VideoOutput(Context context, PlayerAPI bridge, Events events) {
        this.context = context;
        this.bridge = bridge;
        this.events = events;
        quad.put(new float[] {-1,-1, 1,-1, -1,1, 1,1}).position(0);
        thread.start();
        gl = new Handler(thread.getLooper());
    }
    private static void check(boolean ok, String action) {
        if (!ok) throw new IllegalStateException(action + " EGL " + Integer.toHexString(eglGetError()));
    }
    private int shader(int type, String source) {
        int id = glCreateShader(type);
        glShaderSource(id, source);
        glCompileShader(id);
        int[] ok = new int[1];
        glGetShaderiv(id, GL_COMPILE_STATUS, ok, 0);
        if (ok[0] == 0) {
            String log = glGetShaderInfoLog(id);
            glDeleteShader(id);
            throw new IllegalStateException(log);
        }
        return id;
    }
    private FlatProgram linkFlatProgram(String fragmentSource) {
        int vertex = 0;
        int fragment = 0;
        try {
            vertex = shader(GL_VERTEX_SHADER, FLAT_VERTEX_SHADER);
            fragment = shader(GL_FRAGMENT_SHADER, fragmentSource);
            int linked = glCreateProgram();
            glAttachShader(linked, vertex);
            glAttachShader(linked, fragment);
            glLinkProgram(linked);
            int[] result = new int[1];
            glGetProgramiv(linked, GL_LINK_STATUS, result, 0);
            if (result[0] == 0) {
                String log = glGetProgramInfoLog(linked);
                glDeleteProgram(linked);
                throw new IllegalStateException(log);
            }
            return new FlatProgram(linked);
        } finally {
            if (vertex != 0) glDeleteShader(vertex);
            if (fragment != 0) glDeleteShader(fragment);
        }
    }
    private static String withShaderDefine(String source, String defineName) {
        int ext = source.indexOf("#extension");
        if (ext >= 0) {
            int nl = source.indexOf('\n', ext);
            if (nl >= 0) {
                return source.substring(0, nl + 1) + "#define " + defineName + " 1\n" + source.substring(nl + 1);
            }
        }
        return "#define " + defineName + " 1\n" + source;
    }
    private FlatProgram ensureSgsrProgram() {
        if (sgsrProgram != null) return sgsrProgram;
        if (sgsrProgramFailed || flatFragmentSource == null) return null;
        try {
            current(idle);
            sgsrProgram = linkFlatProgram(withShaderDefine(flatFragmentSource, "ABPLAYER_ENABLE_SGSR"));
            return sgsrProgram;
        } catch (RuntimeException e) {
            sgsrProgramFailed = true;
            Log.w("VideoOutput", "Failed to compile inline SGSR flat shader, falling back to base shader", e);
            return null;
        }
    }
    private FlatProgram ensureChromaProgram() {
        if (chromaProgram != null) return chromaProgram;
        if (chromaProgramFailed || flatFragmentSource == null) return null;
        try {
            current(idle);
            chromaProgram = linkFlatProgram(withShaderDefine(flatFragmentSource, "ABPLAYER_ENABLE_CHROMA_KEY"));
            return chromaProgram;
        } catch (RuntimeException e) {
            boolean wasNativeAlpha = (chromaMode == 3) || vfiSuppressedByNativeAlpha;
            chromaProgramFailed = true;
            chromaMode = 0;
            Log.w("VideoOutput", "Failed to compile chroma key flat shader, falling back to base shader", e);
            if (wasNativeAlpha) {
                gl.post(this::syncVfiSurfaceRoute);
            }
            events.chromaKeyFailed(e.getMessage() != null ? e.getMessage() : "chroma_shader_compile_failed", chromaConfigEpoch);
            return null;
        }
    }
    private FlatProgram ensureRvmProgram() {
        if (rvmProgram != null) return rvmProgram;
        if (rvmProgramFailed || flatFragmentSource == null) return null;
        try {
            current(idle);
            rvmProgram = linkFlatProgram(withShaderDefine(flatFragmentSource, "ABPLAYER_ENABLE_RVM"));
            return rvmProgram;
        } catch (RuntimeException e) {
            rvmProgramFailed = true;
            Log.w("VideoOutput", "Failed to compile RVM matting flat shader, disabling RVM", e);
            events.rvmShaderFailed(e.getMessage() != null ? e.getMessage() : "rvm_shader_compile_failed", rvmConfigEpoch);
            if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                rvmPipeline.disable(true, "rvm_shader_compile_failed");
                rvmOwner = null;
                gl.post(this::syncVfiSurfaceRoute);
            }
            return null;
        }
    }
    private FlatProgram ensureDv5Program() {
        if (dv5Program != null) return dv5Program;
        if (dv5ProgramFailed || flatFragmentSource == null) return null;
        try {
            current(idle);
            dv5Program = linkFlatProgram(withShaderDefine(flatFragmentSource, "ABPLAYER_ENABLE_DV5"));
            return dv5Program;
        } catch (RuntimeException e) {
            dv5ProgramFailed = true;
            Log.w("VideoOutput", "Failed to compile DV5 ICtCp->SDR flat shader, falling back to base shader", e);
            return null;
        }
    }
    private FlatProgram ensureDv5ChromaProgram() {
        if (dv5ChromaProgram != null) return dv5ChromaProgram;
        if (dv5ChromaProgramFailed || flatFragmentSource == null) return null;
        try {
            current(idle);
            String src = withShaderDefine(withShaderDefine(flatFragmentSource, "ABPLAYER_ENABLE_CHROMA_KEY"), "ABPLAYER_ENABLE_DV5");
            dv5ChromaProgram = linkFlatProgram(src);
            return dv5ChromaProgram;
        } catch (RuntimeException e) {
            boolean wasNativeAlpha = (chromaMode == 3) || vfiSuppressedByNativeAlpha;
            dv5ChromaProgramFailed = true;
            chromaMode = 0;
            Log.w("VideoOutput", "Failed to compile DV5+Chroma flat shader, disabling chroma key", e);
            if (wasNativeAlpha) {
                gl.post(this::syncVfiSurfaceRoute);
            }
            events.chromaKeyFailed(e.getMessage() != null ? e.getMessage() : "dv5_chroma_shader_compile_failed", chromaConfigEpoch);
            return null;
        }
    }
    private void initialize() throws IOException {
        if (program != 0) return;
        display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
        int[] result = new int[1];
        check(eglInitialize(display, result, 0, result, 0), "initialize");
        EGLConfig[] configs = new EGLConfig[1];
        boolean es3 = eglChooseConfig(display, new int[]{EGL_RENDERABLE_TYPE,EGLExt.EGL_OPENGL_ES3_BIT_KHR,EGL_SURFACE_TYPE,EGL_WINDOW_BIT|EGL_PBUFFER_BIT,
            EGL_RED_SIZE,8,EGL_GREEN_SIZE,8,EGL_BLUE_SIZE,8,EGL_ALPHA_SIZE,8,EGL_DEPTH_SIZE,16,EGL_NONE},0,configs,0,1,result,0) && result[0]>0;
        if (!es3) {
            es3 = eglChooseConfig(display, new int[]{EGL_RENDERABLE_TYPE,EGLExt.EGL_OPENGL_ES3_BIT_KHR,EGL_SURFACE_TYPE,EGL_WINDOW_BIT|EGL_PBUFFER_BIT,
                EGL_RED_SIZE,8,EGL_GREEN_SIZE,8,EGL_BLUE_SIZE,8,EGL_ALPHA_SIZE,8,EGL_NONE},0,configs,0,1,result,0) && result[0]>0;
        }
        if (!es3) {
            check(eglChooseConfig(display, new int[]{EGL_RENDERABLE_TYPE,EGL_OPENGL_ES2_BIT,EGL_SURFACE_TYPE,EGL_WINDOW_BIT|EGL_PBUFFER_BIT,
                EGL_RED_SIZE,8,EGL_GREEN_SIZE,8,EGL_BLUE_SIZE,8,EGL_ALPHA_SIZE,8,EGL_NONE},0,configs,0,1,result,0) && result[0]>0, "config");
        }
        config = configs[0];
        int[] depthBits = new int[1];
        hasDepthBuffer = eglGetConfigAttrib(display, config, EGL_DEPTH_SIZE, depthBits, 0) && depthBits[0] >= 16;
        if (es3) egl = eglCreateContext(display,config,EGL_NO_CONTEXT,new int[]{EGL_CONTEXT_CLIENT_VERSION,3,EGL_NONE},0);
        isEs3 = (egl != EGL_NO_CONTEXT);
        if (egl == EGL_NO_CONTEXT) egl = eglCreateContext(display,config,EGL_NO_CONTEXT,new int[]{EGL_CONTEXT_CLIENT_VERSION,2,EGL_NONE},0);
        check(egl != EGL_NO_CONTEXT, "create context");
        idle = eglCreatePbufferSurface(display,config,new int[]{EGL_WIDTH,1,EGL_HEIGHT,1,EGL_NONE},0);
        current(idle);
        String rend = glGetString(GL_RENDERER);
        cachedGlRenderer = rend != null ? rend : "";
        StringBuilder source = new StringBuilder();
        try (BufferedReader reader = new BufferedReader(new InputStreamReader(context.getAssets().open("abplayer/FlatVideo.frag"), "UTF-8"))) {
            for (String line; (line=reader.readLine())!=null;) source.append(line).append('\n');
        }
        flatFragmentSource = source.toString();
        hdrSource = flatFragmentSource.substring(flatFragmentSource.indexOf("// BEGIN_HDR_TO_SDR"), flatFragmentSource.indexOf("// END_HDR_TO_SDR"));
        baseProgram = linkFlatProgram(flatFragmentSource);
        program = baseProgram.id;
        depthPipeline = new NativeDepthPipeline(context, isEs3, quad, hdrSource, (state, backend, profile, detail) ->
            events.depthStateChanged(depthOwner, state, backend, profile, detail), depthWakeupBridge);
        depthPipeline.sharpenSource = flatFragmentSource.substring(
            flatFragmentSource.indexOf("// BEGIN_PICTURE_SHARPEN"),
            flatFragmentSource.indexOf("// END_PICTURE_SHARPEN"));
        enhancePipeline = new NativeVideoEnhancePipeline(isEs3, quad, hdrSource);
        vfiRing = new VfiFrameRing(gl, this::onVfiFrameIngestedOnGl, this::onVfiZeroCopyFailedOnGl);
        refreshDisplayTiming();
        try {
            choreographer = Choreographer.getInstance();
        } catch (RuntimeException e) {
            Log.w("VideoOutput", "Choreographer unavailable on GL thread, falling back to Handler pacing", e);
            choreographer = null;
        }
        held = new HeldFrames();
        lighting = new HardwareFrames(bridge, gl);
        light = window(lighting.surface());
    }
    private void refreshDisplayTiming() {
        float hz = 90f;
        if (Float.isFinite(openXrRefreshHz) && openXrRefreshHz >= 55f && openXrRefreshHz <= 245f) {
            hz = openXrRefreshHz;
        } else {
            try {
                DisplayManager dm = (DisplayManager) context.getSystemService(Context.DISPLAY_SERVICE);
                Display disp = dm != null ? dm.getDisplay(Display.DEFAULT_DISPLAY) : null;
                if (disp != null) {
                    float r = disp.getRefreshRate();
                    if (Float.isFinite(r) && r >= 55f && r <= 245f) hz = r;
                }
            } catch (RuntimeException ignored) {}
        }
        displayRefreshHz = hz;
        vsyncPeriodNs = Math.max(4_000_000L, Math.round(1_000_000_000.0 / hz));
        int ticks = Math.max(4, (int) Math.round((DEFAULT_SYNC_DELAY_MS * 0.001) * hz));
        syncDelayNs = ticks * vsyncPeriodNs;
        syncDelayMs = (int) Math.round(syncDelayNs / 1_000_000.0);
        if (syncActive) {
            applyGlobalAudioSyncDelayMs(syncDelayMs + (choreographer != null ? (int) VSYNC_GPU_PHASE_OFFSET_MS : 0));
        }
    }

    /** Called when OpenXR display refresh rate changes (e.g. VFI 72/96/100Hz, Cinema Match, or thermal throttling). */
    void refreshDisplayTimingAsync() {
        refreshDisplayTimingAsync(0f);
    }

    void refreshDisplayTimingAsync(float hz) {
        gl.post(() -> {
            if (Float.isFinite(hz) && hz >= 55f && hz <= 245f) {
                openXrRefreshHz = hz;
            }
            if (program == 0) return;
            refreshDisplayTiming();
            lastVsyncCallbackNs = 0L;
            vsyncIntervalSumNs = 0L;
            vsyncIntervalSamples = 0;
            vsyncRateLogged = false;
        });
    }

    void setVideoEnhanceConfig(int srMode, float srStrength) {
        int defaultTier = srMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN
            ? Anime4kEngine.TIER_SMALL
            : Anime4kEngine.TIER_OFF;
        int currentVfi = enhancePipeline != null ? enhancePipeline.vfiMode() : NativeVideoEnhancePipeline.VFI_MODE_OFF;
        setVideoEnhanceConfig(srMode, srStrength, defaultTier, currentVfi);
    }

    void setVideoEnhanceConfig(int srMode, float srStrength, int animeTier, int vfiMode) {
        gl.post(() -> {
            try {
                initialize();
                current(idle);
                if (enhancePipeline == null) return;
                enhancePipeline.configure(srMode, srStrength, animeTier, vfiMode);
                if (vfiRing != null && (rvmPipeline == null || !rvmPipeline.isActiveOrExiting())) {
                    vfiRing.setRequestedMode(enhancePipeline.vfiMode());
                }
                syncVfiSurfaceRoute();
                if (active != null && active.live && active.frameMs >= 0
                        && !isVfiRingRoutingActive() && !isRvmRingRoutingActive()) {
                    drawActive(false);
                }
            } catch (Exception e) {
                Log.w("VideoOutput", "setVideoEnhanceConfig failed", e);
            }
        });
    }

    void setPlaybackSpeed(float speed) {
        final float clamped = (Float.isFinite(speed) && speed > 0.1f) ? speed : 1.0f;
        gl.post(() -> {
            if (Math.abs(vfiPlaybackSpeed - clamped) > 0.005f) {
                vfiPlaybackSpeed = clamped;
                if (vfiRing != null) vfiRing.setPlaybackSpeed(clamped);
            }
        });
    }

    String glActiveTrackId() {
        Input a = active;
        return (a != null && a.live) ? a.track : "";
    }

    boolean isActiveDv5() {
        Input cur = active;
        return cur != null && cur.live && cur.dvProfile5;
    }

    String getVideoEnhanceStatusSync() {
        final String[] holder = { "eff=0|stepDown=0|hold=0|clash=0.000" };
        final java.util.concurrent.CountDownLatch latch = new java.util.concurrent.CountDownLatch(1);
        gl.post(() -> {
            try {
                int eff = vfiRing != null ? vfiRing.effectiveMode() : 0;
                int step = vfiRing != null ? (vfiRing.isBudgetTripped() ? 2 : (vfiRing.isSteppedDownTo72() ? 1 : 0)) : 0;
                int hold = (enhancePipeline != null && enhancePipeline.isVfiHolding()) ? 1 : 0;
                float clash = enhancePipeline != null ? enhancePipeline.lastClashRatio() : 0f;
                int unavail = (vfiRing != null && vfiRing.isZeroCopyUnsupported()) ? 1 : 0;
                int route = isVfiRingRoutingActive() ? 1 : 0;
                holder[0] = String.format(java.util.Locale.US,
                    "eff=%d|stepDown=%d|hold=%d|clash=%.3f|unavail=%d|route=%d", eff, step, hold, clash, unavail, route);
            } finally {
                latch.countDown();
            }
        });
        try { latch.await(200, java.util.concurrent.TimeUnit.MILLISECONDS); }
        catch (InterruptedException e) { Thread.currentThread().interrupt(); }
        return holder[0];
    }
    private void cancelHeldCallbacks() {
        if (heldPresentScheduled) {
            gl.removeCallbacks(presentHeld);
            heldPresentScheduled = false;
        }
        if (heldPhaseDelayed) {
            gl.removeCallbacks(presentHeldPhased);
            heldPhaseDelayed = false;
        }
        if (heldVsyncScheduled && choreographer != null) {
            choreographer.removeFrameCallback(heldVsyncCallback);
            heldVsyncScheduled = false;
        }
        lastVsyncCallbackNs = 0L;
    }
    private void current(EGLSurface target) {
        check(eglMakeCurrent(display,target,target,egl),"make current");
    }
    private EGLSurface window(Surface surface) {
        EGLSurface result=eglCreateWindowSurface(display,config,surface,new int[]{EGL_NONE},0);
        check(result != EGL_NO_SURFACE,"window");
        current(result);
        eglSwapInterval(display,0);
        return result;
    }
    private void dropWindow(EGLSurface surface) {
        if (surface != EGL_NO_SURFACE) { current(idle); eglDestroySurface(display,surface); }
    }
    private int dimension(EGLSurface surface, int attr) {
        int[] result = new int[1];
        check(eglQuerySurface(display,surface,attr,result,0),"window size");
        return result[0];
    }
    void bind(Surface surface, boolean spherical) {
        gl.post(() -> {
            try {
                initialize();
                if (spherical) {
                    dropWindow(pano); pano=EGL_NO_SURFACE;
                    if (surface != null) {
                        pano = window(surface);
                        panoWidth = dimension(pano, EGL_WIDTH);
                        panoHeight = dimension(pano, EGL_HEIGHT);
                        Log.i("VideoOutput", "Bound pano surface: " + panoWidth + "x" + panoHeight);
                    }
                } else {
                    dropWindow(flat); flat=EGL_NO_SURFACE; flatWidth=0; flatHeight=0;
                    flatLastDrawnMonoHalf = false;
                    if (surface != null) {
                        flat=window(surface);
                        flatWidth=dimension(flat,EGL_WIDTH);
                        flatHeight=dimension(flat,EGL_HEIGHT);
                        Log.i("VideoOutput", "Bound flat surface: " + flatWidth + "x" + flatHeight);
                    }
                    if (!flatMonoHalfAllowed && pendingStereoPackingEpoch >= 0 &&
                            (surface == null || !flatEnabled || panoMode || active == null || !active.live || active.frameMs < 0)) {
                        int ack = pendingStereoPackingEpoch;
                        pendingStereoPackingEpoch = -1;
                        events.flatStereoPackingReady(ack);
                    }
                }
                drawActive();
            } catch (Exception e) { error(active,e); }
        });
    }
    void unbindFlatSync() {
        final java.util.concurrent.CountDownLatch done = new java.util.concurrent.CountDownLatch(1);
        gl.post(() -> {
            try {
                if (program != 0) {
                    dropWindow(flat);
                    flat = EGL_NO_SURFACE;
                    flatWidth = 0;
                    flatHeight = 0;
                }
                flatLastDrawnMonoHalf = false;
                if (pendingStereoPackingEpoch >= 0) {
                    int ack = pendingStereoPackingEpoch;
                    pendingStereoPackingEpoch = -1;
                    events.flatStereoPackingReady(ack);
                }
            } catch (RuntimeException e) {
                Log.w("VideoOutput", "unbindFlatSync error", e);
            } finally {
                done.countDown();
            }
        });
        try { done.await(250, java.util.concurrent.TimeUnit.MILLISECONDS); }
        catch (InterruptedException e) { Thread.currentThread().interrupt(); }
    }
    void setFlatMonoHalfAllowed(boolean allowed, int stereoAckEpoch) {
        gl.post(() -> {
            flatMonoHalfAllowed = allowed;
            if (allowed) {
                pendingStereoPackingEpoch = -1;
                return;
            }
            if (!flatLastDrawnMonoHalf) {
                pendingStereoPackingEpoch = -1;
                events.flatStereoPackingReady(stereoAckEpoch);
                return;
            }
            pendingStereoPackingEpoch = stereoAckEpoch;
            if (flat != EGL_NO_SURFACE && flatEnabled && !panoMode && active != null && active.live &&
                    active.frameMs >= 0 && active.width > 0 && active.height > 0) {
                drawActive(false);
            } else {
                flatLastDrawnMonoHalf = false;
                pendingStereoPackingEpoch = -1;
                events.flatStereoPackingReady(stereoAckEpoch);
            }
        });
    }
    void modes(boolean spherical, boolean enabled) {
        gl.post(() -> {
            panoMode=spherical; flatEnabled=enabled;
            if (spherical && syncActive) exitSyncImmediate(true);
            if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                if (projection == 2 || (spherical && !rvmPipeline.isVr180Enabled())) {
                    rvmPipeline.disable(true, "projection_unsupported");
                    rvmOwner = null;
                } else if (active != null && active.live) {
                    rvmPipeline.onDiscontinuity(outputGeneration, active.content + "|" + active.session,
                        projection, active.layout, active.width, active.height);
                }
            }
            syncVfiSurfaceRoute();
            if (!syncPlaying) resubmitPausedFrameToRvmIfNeeded();
            scheduleRvmPumpIfNeeded();
            drawActive();
        });
    }
    void setUnityRgbOutput(boolean enabled, boolean highRes, int maxWidth, int maxHeight) {
        final int clampedW = Math.max(256, Math.min(1920, maxWidth > 0 ? maxWidth : 1280)) & ~1;
        final int clampedH = Math.max(256, Math.min(1080, maxHeight > 0 ? maxHeight : 720)) & ~1;
        gl.post(() -> {
            boolean changed = unityRgbEnabled != enabled || unityRgbHighRes != highRes
                || unityRgbMaxW != clampedW || unityRgbMaxH != clampedH;
            unityRgbEnabled = enabled;
            unityRgbHighRes = enabled && highRes;
            unityRgbMaxW = clampedW;
            unityRgbMaxH = clampedH;
            if (changed) outputGeneration++;
            if (program != 0) {
                try {
                    recreateLightingSurfaceIfNeeded(active);
                    drawActive(true);
                } catch (RuntimeException e) { error(active, e); }
            }
        });
    }
    void bumpGeneration() {
        gl.post(() -> {
            outputGeneration++;
            if (syncActive) flushSyncQueues(true);
            if (vfiRing != null) vfiRing.flushFrames();
            activeVfiKeyframeSlot = null;
            activeVfiSynthesizedTex = 0;
            activeVfiDisplayMediaMs = -1L;
            resetRvmPresentTracking();
            renderedEnhancement = -1;
            if (enhancePipeline != null) enhancePipeline.resetAllState();
            if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                depthPipeline.onDiscontinuity(outputGeneration);
                scheduleDepthPumpIfNeeded();
            }
            if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                if (active != null && active.live) {
                    rvmPipeline.onDiscontinuity(outputGeneration, active.content + "|" + active.session,
                        projection, active.layout, active.width, active.height);
                } else {
                    rvmPipeline.onDiscontinuity(outputGeneration, "", projection, 0, 0, 0);
                }
                scheduleRvmPumpIfNeeded();
            }
        });
    }
    void setPlaying(boolean playing) {
        gl.post(() -> {
            if (syncPlaying == playing) return;
            syncPlaying = playing;
            if (!playing) {
                syncPausedAtNs = System.nanoTime();
                cancelHeldCallbacks();
                cancelVfiCallbacks();
            } else {
                long now = System.nanoTime();
                if (syncActive && held != null && syncPausedAtNs > 0L) {
                    long delta = Math.max(0L, now - syncPausedAtNs);
                    held.shiftQueuedDisplayTimes(delta);
                }
                syncPausedAtNs = 0L;
                if (vfiRing != null) vfiRing.resetClock();
                if (isVfiRingRoutingActive() || isRvmRingRoutingActive()) {
                    scheduleVfiVsync();
                } else if (syncActive) {
                    scheduleHeldPresent();
                } else if (active != null && active.live && active.awaitingSurfaceTextureSeq >= 0L) {
                    scheduleSurfaceRestoreTimeout(active, active.surfaceRestoreEpoch);
                }
            }
        });
    }
    private void disableActive3DForDv5(Input owner) {
        if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
            rvmPipeline.disable(true, "dv5_unsupported");
            rvmOwner = null;
        }
        boolean had3d = (depthPipeline != null && depthPipeline.isActiveOrExiting()) || syncActive;
        if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
            depthPipeline.disable(true);
        }
        if (syncActive) {
            exitSyncImmediate(true);
        }
        if (had3d && owner != null) {
            depthOwner = null;
            events.depthStateChanged(owner, "error", "None", "None", "dv5_unsupported");
        }
    }

    void setOnDevice3D(boolean enabled, boolean immediateExit, float strength, float convergence) {
        gl.post(() -> {
            try {
                initialize();
                current(idle);
                if (enabled) {
                    cancelIdle3DRelease();
                    if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                        rvmPipeline.disable(true, "on_device_3d");
                        rvmOwner = null;
                    }
                    if (active != null && active.dvProfile5) {
                        if (depthPipeline != null && depthPipeline.isActiveOrExiting()) depthPipeline.disable(true);
                        if (syncActive) exitSyncImmediate(true);
                        depthOwner = null;
                        events.depthStateChanged(active, "error", "None", "None", "dv5_unsupported");
                        return;
                    }
                    depthOwner = active;
                    if (!isEs3) {
                        exitSyncImmediate(true);
                        depthPipeline.failAndStop("GLES 3.0 required for frame-sync 3D");
                        depthOwner = null;
                        return;
                    }
                    if (active != null && active.width >= 64 && active.height >= 64 &&
                        !canSupportHeldFrameSize(active.width, active.height)) {
                        exitSyncImmediate(true);
                        depthPipeline.failAndStop("video too large for frame sync: " + active.width + "x" + active.height);
                        depthOwner = null;
                        return;
                    }
                    teardownVfiSurfaceRoute(true);
                    depthPipeline.enable(active, outputGeneration, strength, convergence);
                    updateSyncState();
                    if (active != null && active.live && active.frameMs >= 0) {
                        drawActive(false);
                    }
                } else {
                    boolean immediateDone = depthPipeline.disable(immediateExit);
                    if (immediateDone || immediateExit) depthOwner = null;
                    boolean stateDrew = false;
                    if (immediateExit) {
                        exitSyncImmediate(true);
                    } else {
                        stateDrew = updateSyncState();
                    }
                    syncVfiSurfaceRoute();
                    if (immediateDone && !stateDrew && !syncActive && !isVfiRingRoutingActive()
                            && active != null && active.live && active.frameMs >= 0) {
                        drawActive(false);
                    }
                }
                scheduleDepthPumpIfNeeded();
            } catch (Exception e) {
                error(active, e);
            }
        });
    }
    void setOnDevice3DParams(float strength, float convergence) {
        gl.post(() -> {
            if (depthPipeline == null) return;
            depthPipeline.setParams(strength, convergence);
            if (depthPipeline.isRenderingActive() && active != null && active.live && active.frameMs >= 0) {
                scheduleGeometryDraw();
            }
        });
    }
    void setOnDevice3DAdvancedParams(
        float strength,
        float convergence,
        float depthContrast,
        float adaptiveContrast,
        boolean depthFilter,
        boolean smoothing,
        boolean edgeBlend
    ) {
        gl.post(() -> {
            if (depthPipeline == null) return;
            depthPipeline.setAdvancedParams(
                strength, convergence, depthContrast, adaptiveContrast,
                depthFilter, smoothing, edgeBlend);
            if (depthPipeline.isRenderingActive() && active != null && active.live && active.frameMs >= 0) {
                scheduleGeometryDraw();
            }
            scheduleDepthPumpIfNeeded();
        });
    }
    void notifyOnDevice3DDiscontinuity() {
        gl.post(() -> {
            if (syncActive) flushSyncQueues(true);
            if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                depthPipeline.onDiscontinuity(outputGeneration);
                scheduleDepthPumpIfNeeded();
            }
        });
    }
    String getOnDevice3DStatusSync() {
        final String[] holder = {"active=0 ready=0 backend=None"};
        final java.util.concurrent.CountDownLatch latch = new java.util.concurrent.CountDownLatch(1);
        gl.post(() -> {
            try {
                if (depthPipeline != null) {
                    holder[0] = depthPipeline.formatStatus(observedFlatHz, flatWidth, flatHeight);
                }
            } finally {
                latch.countDown();
            }
        });
        try { latch.await(500, java.util.concurrent.TimeUnit.MILLISECONDS); }
        catch (InterruptedException e) { Thread.currentThread().interrupt(); }
        return holder[0];
    }
    private void scheduleDepthPumpIfNeeded() {
        if (depthPipeline == null || !depthPipeline.needsPump()) return;
        long delayMs = depthPipeline.recommendedPumpDelayMs();
        long targetDueNs = System.nanoTime() + delayMs * 1_000_000L;
        if (depthPumpScheduled) {
            if (targetDueNs + 2_000_000L < depthPumpDueNs) {
                gl.removeCallbacks(depthPump);
                depthPumpDueNs = targetDueNs;
                gl.postDelayed(depthPump, delayMs);
            }
            return;
        }
        depthPumpScheduled = true;
        depthPumpDueNs = targetDueNs;
        gl.postDelayed(depthPump, delayMs);
    }
    private void tickDepthPipeline() {
        if (program == 0) return;
        if (depthPipeline == null || !depthPipeline.isActiveOrExiting()) {
            if (syncActive) {
                updateSyncState();
                syncVfiSurfaceRoute();
            }
            return;
        }
        try {
            current(idle);
            boolean redraw = depthPipeline.pump(active, outputGeneration, lastFlatSwapNs, syncActive && syncPlaying);
            boolean stateDrew = updateSyncState();
            if (!depthPipeline.isActiveOrExiting()) {
                syncVfiSurfaceRoute();
            }
            if (redraw && !stateDrew && !isVfiRingRoutingActive() && active != null && active.live && active.frameMs >= 0) {
                drawActive(false);
            }
            scheduleDepthPumpIfNeeded();
        } catch (RuntimeException e) {
            error(active, e);
        }
    }
    void onActiveSizeChanged() {
        gl.post(() -> {
            if (program == 0 || active == null || !active.live) return;
            try {
                boolean vfiStreamChanged = (active != vfiBreakerOwner
                    || active.width != vfiBreakerW
                    || active.height != vfiBreakerH);
                if (vfiStreamChanged) {
                    vfiBreakerOwner = active;
                    vfiBreakerW = active.width;
                    vfiBreakerH = active.height;
                    if (vfiRing != null) vfiRing.resetBudgetBreaker();
                }
                syncVfiSurfaceRoute();
                if (unityRgbHighRes && recreateLightingSurfaceIfNeeded(active) && active.frameMs >= 0) {
                    drawActive(true);
                }
            } catch (RuntimeException e) { error(active, e); }
        });
    }
    private boolean recreateLightingSurfaceIfNeeded(Input input) {
        int targetW = HardwareFrames.WIDTH;
        int targetH = HardwareFrames.HEIGHT;
        int targetMax = HardwareFrames.MAX_IMAGES;
        if (unityRgbHighRes) {
            targetMax = HardwareFrames.HIGHRES_MAX_IMAGES;
            float aspect = (input != null && input.width > 0 && input.height > 0) ? input.aspect() : (16f / 9f);
            if (!Float.isFinite(aspect) || aspect <= 0.1f || aspect > 10f) aspect = 16f / 9f;
            if (aspect >= 1f) {
                targetW = unityRgbMaxW;
                targetH = Math.round(targetW / aspect);
                if (targetH > unityRgbMaxH) {
                    targetH = unityRgbMaxH;
                    targetW = Math.round(targetH * aspect);
                }
            } else {
                // Portrait video: keep long edge bounded by max(unityRgbMaxW, unityRgbMaxH) and short edge by min(...)
                int longCap = Math.max(unityRgbMaxW, unityRgbMaxH);
                int shortCap = Math.min(unityRgbMaxW, unityRgbMaxH);
                targetH = longCap;
                targetW = Math.round(targetH * aspect);
                if (targetW > shortCap) {
                    targetW = shortCap;
                    targetH = Math.round(targetW / aspect);
                }
            }
            targetW = Math.max(64, targetW & ~1);
            targetH = Math.max(64, targetH & ~1);
        }
        if (lighting != null && lighting.width == targetW && lighting.height == targetH && lighting.maxImages == targetMax) {
            return false;
        }
        dropWindow(light);
        light = EGL_NO_SURFACE;
        if (lighting != null) lighting.close();
        lighting = new HardwareFrames(bridge, gl, targetW, targetH, targetMax);
        light = window(lighting.surface());
        return true;
    }
    void setPanoDisparity(float disparity) {
        final float clamped = (!Float.isNaN(disparity) && !Float.isInfinite(disparity))
            ? Math.max(-0.04f, Math.min(0.04f, disparity)) : 0f;
        gl.post(() -> {
            panoDisparity = clamped;
            if (active != null && active.live && active.frameMs >= 0) {
                drawActive(false);
            }
        });
    }
    void setPanoZoom(float zoom) {
        final float clamped = (!Float.isNaN(zoom) && !Float.isInfinite(zoom))
            ? Math.max(0.55f, Math.min(2.0f, zoom)) : 1.0f;
        gl.post(() -> {
            panoZoom = clamped;
            if (active != null && active.live && active.frameMs >= 0) {
                drawActive(false);
            }
        });
    }
    void setPanoVerticalOffset(float offset) {
        final float clamped = (!Float.isNaN(offset) && !Float.isInfinite(offset))
            ? Math.max(-0.04f, Math.min(0.04f, offset)) : 0f;
        gl.post(() -> {
            if (Math.abs(panoVerticalOffset - clamped) <= 0.00001f) return;
            panoVerticalOffset = clamped;
            if (active != null && active.live && active.frameMs >= 0) {
                drawActive(false);
            }
        });
    }
    private int chromaConfigEpoch = 0;

    void setChromaKeyConfig(int mode, float tolerance, float smoothness, float spillSuppression) {
        setChromaKeyConfig(mode, tolerance, smoothness, spillSuppression, 0);
    }
    void setChromaKeyConfig(int mode, float tolerance, float smoothness, float spillSuppression, int requestEpoch) {
        final int safeMode = (mode >= 0 && mode <= 3) ? mode : 0;
        final float safeTol = (!Float.isNaN(tolerance) && !Float.isInfinite(tolerance))
            ? Math.max(0.05f, Math.min(0.60f, tolerance)) : 0.26f;
        final float safeSmooth = (!Float.isNaN(smoothness) && !Float.isInfinite(smoothness))
            ? Math.max(0.01f, Math.min(0.30f, smoothness)) : 0.08f;
        final float safeSpill = (!Float.isNaN(spillSuppression) && !Float.isInfinite(spillSuppression))
            ? Math.max(0.0f, Math.min(1.0f, spillSuppression)) : 0.65f;
        gl.post(() -> {
            chromaConfigEpoch = requestEpoch;
            if (safeMode != 0 && chromaProgramFailed) {
                chromaMode = 0;
                if (vfiSuppressedByNativeAlpha) {
                    syncVfiSurfaceRoute();
                }
                events.chromaKeyFailed("chroma_shader_unavailable", requestEpoch);
                return;
            }
            boolean nativeAlphaChanged = (chromaMode == 3) != (safeMode == 3);
            if (chromaMode == safeMode &&
                Math.abs(chromaTolerance - safeTol) <= 0.0005f &&
                Math.abs(chromaSmoothness - safeSmooth) <= 0.0005f &&
                Math.abs(chromaSpillSuppression - safeSpill) <= 0.0005f) {
                if (vfiSuppressedByNativeAlpha && chromaMode != 3) {
                    syncVfiSurfaceRoute();
                }
                return;
            }
            if (safeMode != 0 && rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                rvmPipeline.disable(true, "chroma_key");
                rvmOwner = null;
                syncVfiSurfaceRoute();
            }
            chromaMode = safeMode;
            chromaTolerance = safeTol;
            chromaSmoothness = safeSmooth;
            chromaSpillSuppression = safeSpill;
            if (nativeAlphaChanged || (vfiSuppressedByNativeAlpha && chromaMode != 3)) {
                syncVfiSurfaceRoute();
            }
            if (active != null && active.live && active.frameMs >= 0) {
                drawActive(false);
            }
        });
    }
    void setRvmPlatformBudget(int maxTier, int balancedMinIntervalMs, int ecoMinIntervalMs,
                              int moderateCapTier, int severeCapTier, int thermalExitLevel) {
        gl.post(() -> {
            rvmMaxAllowedTier = maxTier;
            rvmBalancedMinIntervalMs = Math.max(0L, balancedMinIntervalMs);
            rvmEcoMinIntervalMs = Math.max(0L, ecoMinIntervalMs);
            rvmThermalModerateCapTier = moderateCapTier;
            rvmThermalSevereCapTier = severeCapTier;
            rvmThermalExitLevel = thermalExitLevel;
            if (rvmPipeline != null) {
                rvmPipeline.configurePlatformBudget(
                    rvmMaxAllowedTier, rvmBalancedMinIntervalMs, rvmEcoMinIntervalMs,
                    rvmThermalModerateCapTier, rvmThermalSevereCapTier, rvmThermalExitLevel);
            }
        });
    }
    void setRvmMattingConfig(boolean enabled, boolean immediateExit, float threshold, float edgeSoftness, float foregroundBoost,
                             boolean vr180PopOut, String modelUrl, String modelSha256, int requestEpoch) {
        gl.post(() -> {
            rvmConfigEpoch = requestEpoch;
            try {
                initialize();
                current(idle);
                if (rvmPipeline == null) {
                    if (enabled && isRvmSupportedHardware()) {
                        rvmPipeline = new NativeRvmPipeline(context, isEs3, quad, hdrSource,
                            (state, tier, progress, backend, inferMs, audioDelayMs, detail) ->
                                events.rvmStateChanged(rvmConfigEpoch, state, tier, progress, backend, inferMs, audioDelayMs, detail),
                            rvmWakeupBridge);
                        rvmPipeline.configurePlatformBudget(
                            rvmMaxAllowedTier, rvmBalancedMinIntervalMs, rvmEcoMinIntervalMs,
                            rvmThermalModerateCapTier, rvmThermalSevereCapTier, rvmThermalExitLevel);
                    } else {
                        if (enabled) events.rvmStateChanged(requestEpoch, "error", 0, 0f, "None", 0f, 0, "device_unsupported");
                        else events.rvmStateChanged(requestEpoch, "off", 0, 0f, "None", 0f, 0, "device_unsupported");
                        return;
                    }
                }
                rvmPipeline.configurePlatformBudget(
                    rvmMaxAllowedTier, rvmBalancedMinIntervalMs, rvmEcoMinIntervalMs,
                    rvmThermalModerateCapTier, rvmThermalSevereCapTier, rvmThermalExitLevel);
                rvmPipeline.setParams(threshold, edgeSoftness, foregroundBoost, vr180PopOut);
                if (modelUrl != null && !modelUrl.isEmpty()) {
                    rvmPipeline.setModelManifest(modelUrl, modelSha256);
                } else if (modelSha256 != null && !modelSha256.isEmpty()) {
                    rvmPipeline.setModelManifest(null, modelSha256);
                }
                if (enabled) {
                    if (rvmProgramFailed) {
                        events.rvmShaderFailed("rvm_shader_unavailable", requestEpoch);
                        rvmPipeline.disable(true, "rvm_shader_unavailable");
                        rvmOwner = null;
                        return;
                    }
                    if (!isRvmSupportedHardware()) {
                        rvmPipeline.disable(true, "device_unsupported");
                        rvmOwner = null;
                        return;
                    }
                    if (projection == 2 || (projection == 1 && !vr180PopOut)) {
                        rvmPipeline.disable(true, "projection_unsupported");
                        rvmOwner = null;
                        return;
                    }
                    if (active != null && active.dvProfile5) {
                        rvmPipeline.disable(true, "dv5_unsupported");
                        rvmOwner = null;
                        events.rvmStateChanged(requestEpoch, "error", 0, 0f, "None", 0f, 0, "dv5_unsupported");
                        return;
                    }
                    if (chromaMode != 0) chromaMode = 0;
                    if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                        depthPipeline.disable(true);
                        depthOwner = null;
                        if (syncActive) exitSyncImmediate(true);
                    }
                    rvmOwner = active;
                    int w = active != null ? active.width : 0;
                    int h = active != null ? active.height : 0;
                    int lay = active != null ? active.layout : 0;
                    String key = active != null ? (active.content + "|" + active.session) : "";
                    rvmPipeline.enable(outputGeneration, w, h, lay, projection, key);
                    syncVfiSurfaceRoute();
                    scheduleRvmPumpIfNeeded();
                    if (active != null && active.live && active.frameMs >= 0 && !isRvmRingRoutingActive()
                            && !active.staleSurfaceFrame && !active.isAwaitingSeekFrame(System.nanoTime())) {
                        rvmPipeline.onFrameArrived(active.texture, active.matrix, active.hdrTransfer,
                            active.width, active.height, active.layout, projection,
                            active.frameSeq, active.frameMs, outputGeneration, key);
                    }
                } else {
                    boolean immediateDone = rvmPipeline.disable(immediateExit, immediateExit ? "force_abort" : "user_off");
                    if (immediateDone) {
                        rvmOwner = null;
                        syncVfiSurfaceRoute();
                        if (active != null && active.live && active.frameMs >= 0) {
                            drawActive(false);
                        }
                    } else {
                        scheduleRvmPumpIfNeeded();
                    }
                }
            } catch (Exception e) {
                Log.w("VideoOutput", "setRvmMattingConfig failed", e);
                if (rvmPipeline != null) {
                    rvmPipeline.disable(true, "rvm_config_exception");
                } else {
                    events.rvmStateChanged(requestEpoch, enabled ? "error" : "off", 0, 0f, "None", 0f, 0, "rvm_config_exception");
                }
                rvmOwner = null;
                syncVfiSurfaceRoute();
            }
        });
    }
    void setRvmMattingParams(float threshold, float edgeSoftness, float foregroundBoost, boolean vr180PopOut) {
        gl.post(() -> {
            if (rvmPipeline == null) return;
            rvmPipeline.setParams(threshold, edgeSoftness, foregroundBoost, vr180PopOut);
            if (rvmPipeline.isActiveOrExiting() && active != null && active.live && active.frameMs >= 0) {
                scheduleGeometryDraw();
            }
        });
    }
    String getRvmMattingStatusSync() {
        final String[] holder = { "state=off|tier=0|backend=None" };
        final java.util.concurrent.CountDownLatch latch = new java.util.concurrent.CountDownLatch(1);
        gl.post(() -> {
            try {
                if (rvmPipeline != null) holder[0] = rvmPipeline.formatStatus();
            } finally {
                latch.countDown();
            }
        });
        try { latch.await(250, java.util.concurrent.TimeUnit.MILLISECONDS); }
        catch (InterruptedException e) { Thread.currentThread().interrupt(); }
        return holder[0];
    }
    private void scheduleRvmPumpIfNeeded() {
        if (rvmPipeline == null || !rvmPipeline.needsPump()) return;
        long delayMs = rvmPipeline.recommendedPumpDelayMs();
        long targetDueNs = System.nanoTime() + delayMs * 1_000_000L;
        if (rvmPumpScheduled) {
            if (targetDueNs + 2_000_000L < rvmPumpDueNs) {
                gl.removeCallbacks(rvmPump);
                rvmPumpDueNs = targetDueNs;
                gl.postDelayed(rvmPump, delayMs);
            }
            return;
        }
        rvmPumpScheduled = true;
        rvmPumpDueNs = targetDueNs;
        gl.postDelayed(rvmPump, delayMs);
    }
    boolean hasRvmMaskOnGl() {
        return rvmPipeline != null && rvmPipeline.hasMaskInCurrentEpoch();
    }
    private void resubmitPausedFrameToRvmIfNeeded() {
        if (rvmPipeline == null || !rvmPipeline.isActiveOrExiting() || rvmPipeline.hasMaskInCurrentEpoch()) return;
        if (active == null || !active.live || active.frameMs < 0 || active.dvProfile5) return;
        if (active.isAwaitingSeekFrame(System.nanoTime())) return;
        String key = active.content + "|" + active.session;
        if (isRvmRingRoutingActive()) {
            VfiFrameRing.Slot slot = (activeVfiKeyframeSlot != null && activeVfiKeyframeSlot.state == VfiFrameRing.SLOT_READY)
                ? activeVfiKeyframeSlot
                : (vfiRing != null ? vfiRing.latestReadySlot() : null);
            if (slot != null && slot.oesTex != 0 && !rvmPipeline.isLatestCapturedFrame(slot.seq, outputGeneration)) {
                if (!syncPlaying) {
                    activeVfiSynthesizedTex = 0;
                    activeVfiKeyframeSlot = slot;
                    activeVfiDisplayMediaMs = slot.mediaMs;
                }
                rvmPipeline.onFrameArrived(slot.oesTex, slot.matrix, slot.hdrTransfer,
                    active.width, active.height, active.layout, projection,
                    slot.seq, slot.mediaMs, outputGeneration, key);
                vfiRing.markSlotSampledByGpu(slot);
            }
        } else if (!active.staleSurfaceFrame && active.texture != 0 && !rvmPipeline.isLatestCapturedFrame(active.frameSeq, outputGeneration)) {
            rvmPipeline.onFrameArrived(active.texture, active.matrix, active.hdrTransfer,
                active.width, active.height, active.layout, projection,
                active.frameSeq, active.frameMs, outputGeneration, key);
        }
    }
    private void tickRvmPipeline() {
        if (program == 0 || rvmPipeline == null) return;
        if (!rvmPipeline.needsPump()) {
            if (vfiRing != null && vfiRing.isMattingHoldActive()) {
                syncVfiSurfaceRoute();
            }
            return;
        }
        try {
            current(idle);
            boolean redraw = rvmPipeline.pump(outputGeneration, syncPlaying);
            if (!rvmPipeline.isActiveOrExiting()) {
                rvmOwner = null;
                syncVfiSurfaceRoute();
                if (active != null && active.live && active.frameMs >= 0) {
                    drawActive(false);
                }
                return;
            }
            boolean justReady = rvmPipeline.consumeJustBecameReady();
            if ((justReady || !syncPlaying) && !rvmPipeline.hasMaskInCurrentEpoch()) {
                resubmitPausedFrameToRvmIfNeeded();
            }
            if (vfiRing != null && vfiRing.isMattingHoldActive()) {
                vfiRing.setMattingHold(true, rvmPipeline.recommendedDelayNs());
            } else if (rvmPipeline.isActiveOrExiting() && !isRvmRingRoutingActive()) {
                syncVfiSurfaceRoute();
            }
            if (redraw && active != null && active.live && active.frameMs >= 0) {
                if (isRvmRingRoutingActive() && syncPlaying) {
                    scheduleVfiVsync();
                } else {
                    drawActive(false);
                }
            }
            scheduleRvmPumpIfNeeded();
        } catch (RuntimeException e) {
            Log.w("VideoOutput", "tickRvmPipeline error, disabling RVM", e);
            rvmPipeline.disable(true, "rvm_tick_error");
            rvmOwner = null;
            syncVfiSurfaceRoute();
            if (active != null && active.live && active.frameMs >= 0) drawActive(false);
        }
    }
    void setStereoEyeSwap(boolean swapped) {
        gl.post(() -> {
            if (stereoEyeSwap == swapped) return;
            stereoEyeSwap = swapped;
            if (active != null && active.live && active.frameMs >= 0) {
                drawActive(false);
            }
        });
    }
    void setPictureSharpen(int value) {
        final float amount = Math.max(0, Math.min(100, value)) / 100f;
        gl.post(() -> {
            if (pictureSharpen == amount) return;
            pictureSharpen = amount;
            scheduleGeometryDraw();
        });
    }
    void setPictureSaturation(float saturation) {
        final float clamped = (!Float.isNaN(saturation) && !Float.isInfinite(saturation))
            ? Math.max(0.0f, Math.min(2.0f, saturation)) : 1.0f;
        gl.post(() -> {
            if (Math.abs(pictureSaturation - clamped) <= 0.0005f) return;
            pictureSaturation = clamped;
            scheduleGeometryDraw();
        });
    }
    void geometry(float value, int parameter) {
        gl.post(() -> {
            switch (parameter) {
                case 0: corner=value; break;
                case 1: feather=value; break;
                case 2: crop=value; break;
                case 3: immersive=value; break;
                case 4: slider=value; break;
                case 5: blur=value; break;
                case 6: {
                    int next = (int) value;
                    if (projection == next) return;
                    projection = next;
                    if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                        if (projection == 2 || (projection == 1 && !rvmPipeline.isVr180Enabled())) {
                            rvmPipeline.disable(true, "projection_unsupported");
                            rvmOwner = null;
                        } else if (active != null && active.live) {
                            rvmPipeline.onDiscontinuity(outputGeneration, active.content + "|" + active.session,
                                projection, active.layout, active.width, active.height);
                        }
                    }
                    syncVfiSurfaceRoute();
                    scheduleRvmPumpIfNeeded();
                    break;
                }
                case 7: screenAspect=value; break;
                case 8: nativeEyeFlatten=value; break;
                case 9: relightBlend=value; break;
                case 10: outwardPad=Math.max(0f,value); break;
                default: throw new IllegalArgumentException("Unknown video geometry parameter");
            }
            scheduleGeometryDraw();
        });
    }
    void flatPresentation(float aspect, float cornerV, float featherV, float outwardPadV,
                          float immersiveV, float sliderV, float relightV, float flattenV) {
        gl.post(() -> {
            screenAspect = aspect;
            corner = cornerV;
            feather = featherV;
            outwardPad = Math.max(0f, outwardPadV);
            immersive = immersiveV;
            slider = sliderV;
            relightBlend = relightV;
            nativeEyeFlatten = flattenV;
            scheduleGeometryDraw();
        });
    }
    private void scheduleGeometryDraw() {
        if (active == null || !active.live || active.frameMs < 0) return;
        long now = System.nanoTime();
        long elapsed = now - lastPresentNs;
        if (elapsed >= GEOMETRY_REDRAW_INTERVAL_NS) {
            if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
            drawActive(false);
            return;
        }
        if (!geometryDrawScheduled) {
            geometryDrawScheduled = true;
            long delayMs = Math.max(1L, (GEOMETRY_REDRAW_INTERVAL_NS - elapsed) / 1_000_000L);
            gl.postDelayed(geometryRedraw, delayMs);
        }
    }
    void open(Input input, boolean primary) {
        gl.post(() -> {
            try {
                initialize();
                current(idle);
                int[] ids=new int[1]; glGenTextures(1,ids,0); input.texture=ids[0];
                int target=GLES11Ext.GL_TEXTURE_EXTERNAL_OES;
                glBindTexture(target,input.texture);
                glTexParameteri(target,GL_TEXTURE_MIN_FILTER,GL_LINEAR); glTexParameteri(target,GL_TEXTURE_MAG_FILTER,GL_LINEAR);
                glTexParameteri(target,GL_TEXTURE_WRAP_S,GL_CLAMP_TO_EDGE); glTexParameteri(target,GL_TEXTURE_WRAP_T,GL_CLAMP_TO_EDGE);
                input.decoder=new SurfaceTexture(input.texture);
                input.surface=new Surface(input.decoder);
                input.decoder.setOnFrameAvailableListener(texture -> frame(input),gl);
                if (primary) {
                    active=input; transitionNs=0; unfolding=false; foldingStart=0; outputGeneration++;
                    resetRvmPresentTracking();
                    if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                        rvmOwner = input;
                        rvmPipeline.onDiscontinuity(outputGeneration, input.content + "|" + input.session,
                            projection, input.layout, input.width, input.height);
                    }
                }
                events.inputReady(input,input.surface);
                if (primary) {
                    syncVfiSurfaceRoute();
                    scheduleRvmPumpIfNeeded();
                }
            } catch (Exception e) { error(input,e); }
        });
    }
    private void frame(Input input) {
        if (!input.live || input.decoder==null) return;
        try {
            current(idle);
            input.decoder.updateTexImage();
            input.decoder.getTransformMatrix(input.matrix);
            int generation = input.seekGen;
            long mediaMs=input.takeTime(input.decoder.getTimestamp());
            if (mediaMs < 0 || input.width <= 0 || input.height <= 0) return;
            if (!input.consumeCurrentFrame(mediaMs, System.nanoTime(), generation)) {
                input.staleSurfaceFrame = true;
                return;
            }
            input.surfaceTextureSeq++;
            if (input.awaitingSurfaceTextureSeq >= 0L && input.surfaceTextureSeq > input.awaitingSurfaceTextureSeq) {
                disarmSurfaceTextureRestoreWait(input);
            }
            if (input != active && !input.ready && Math.abs(mediaMs-input.requestedMs) <= 250) {
                input.ready=true;
                events.prepared(input);
            }
            if (candidate!=null && switchIfAligned()) return;
            if (input == active && input.dvProfile5) {
                // DV5 streams carry raw ICtCp on OES; stop depth/3D, RVM & VFI prepass cleanly
                // which expect YCbCr/SDR inputs, and render directly through dv5Program -> 8-bit SDR.
                disableActive3DForDv5(input);
                if (isVfiRingRoutingActive() || isRvmRingRoutingActive()) syncVfiSurfaceRoute();
                drawActive();
                return;
            }
            if (input == active && rvmPipeline != null && rvmPipeline.isActiveOrExiting() && !isRvmRingRoutingActive()) {
                if (!input.isAwaitingSeekFrame(System.nanoTime())) {
                    current(idle);
                    rvmPipeline.onFrameArrived(input.texture, input.matrix, input.hdrTransfer,
                        input.width, input.height, input.layout, projection,
                        input.frameSeq, input.frameMs, outputGeneration, input.content + "|" + input.session);
                    scheduleRvmPumpIfNeeded();
                }
            }
            if (input == active && input.layout == 0 && !panoMode && flatEnabled && pulsePhase == 0
                    && !syncActive
                    && depthPipeline != null && depthPipeline.isEnabled()) {
                updateSyncState();
            }
            if (syncActive && input == active && input.layout == 0 && !panoMode && flatEnabled) {
                if (queueHeldFrame(input, mediaMs)) {
                    if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                        current(idle);
                        depthPipeline.onFrameArrived(input, outputGeneration);
                        updateSyncState();
                        scheduleDepthPumpIfNeeded();
                    } else if (syncActive) {
                        updateSyncState();
                    }
                    return;
                }
            }
            boolean stateDrew = false;
            if (input == active && input.layout == 0 && !panoMode && flatEnabled
                    && depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                current(idle);
                depthPipeline.onFrameArrived(input, outputGeneration);
                stateDrew = updateSyncState();
                scheduleDepthPumpIfNeeded();
            }
            if (input==active && !stateDrew) drawActive();
        } catch (RuntimeException e) { error(input,e); }
    }
    void commit(Input input, float seconds) {
        gl.post(() -> {
            candidate=input;
            foldingStart=0;
            forceCommitPending=false;
            requestedTransitionNs=(long)(seconds*1e9);
            try { switchIfAligned(); } catch (RuntimeException e) { error(input,e); }
        });
    }
    void forceCommit(Input input) {
        gl.post(() -> {
            if (candidate!=input || candidate==null || !candidate.live || !candidate.ready) return;
            forceCommitPending=true;
            try { switchIfAligned(); } catch (RuntimeException e) { error(input,e); }
        });
    }
    void promoteAdjacent(Input input) {
        gl.post(() -> {
            active=input; candidate=null; transitionNs=0; unfolding=false; foldingStart=0; outputGeneration++;
            resetRvmPresentTracking();
            if (input != null && input.dvProfile5) {
                disableActive3DForDv5(input);
            } else if (rvmPipeline != null && rvmPipeline.isActiveOrExiting() && input != null) {
                rvmOwner = input;
                rvmPipeline.onDiscontinuity(outputGeneration, input.content + "|" + input.session,
                    projection, input.layout, input.width, input.height);
            }
            syncVfiSurfaceRoute();
            scheduleRvmPumpIfNeeded();
            drawActive();
        });
    }
    void cancelCommit(Input input, String reason) {
        gl.post(() -> {
            if (active==input || !input.live) return;
            if (candidate==input) { candidate=null; foldingStart=0; forceCommitPending=false; }
            events.failed(input,reason);
        });
    }
    private static final long ALIGN_TOLERANCE_MS = 45L;
    private boolean switchIfAligned() {
        if (candidate==null || !candidate.live || !candidate.ready || active==null || !active.live) return false;
        boolean aligned = candidate.frameMs>=0 && active.frameMs>=0 && Math.abs(candidate.frameMs-active.frameMs) <= ALIGN_TOLERANCE_MS;
        if (foldingStart==0 && !forceCommitPending && !aligned) return false;
        Input next=candidate;
        if (active.layout!=0 && next.layout==0 && requestedTransitionNs>0) {
            if (foldingStart==0) { foldingStart=System.nanoTime(); gl.postDelayed(this::tickDepth,16); }
            if (System.nanoTime()-foldingStart<requestedTransitionNs) return false;
        }
        unfolding=active.layout==0 && next.layout!=0;
        transitionStart=System.nanoTime(); transitionNs=requestedTransitionNs;
        // Publish identity only after the new texture AND its packing have been swapped successfully.
        outputGeneration++;
        if (syncActive) flushSyncQueues(true);
        if (vfiRing != null) vfiRing.flushFrames();
        activeVfiKeyframeSlot = null;
        activeVfiSynthesizedTex = 0;
        activeVfiDisplayMediaMs = -1L;
        lastVfiLightSeq = -1L;
        resetRvmPresentTracking();
        vfiHasPresentedFrame = false;
        if (!present(next,true)) return false;
        foldingStart=0;
        forceCommitPending=false;
        active=next; candidate=null;
        if (active.dvProfile5) {
            disableActive3DForDv5(active);
        } else if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
            rvmOwner = active;
            rvmPipeline.onDiscontinuity(outputGeneration, active.content + "|" + active.session,
                projection, active.layout, active.width, active.height);
        }
        syncVfiSurfaceRoute();
        scheduleRvmPumpIfNeeded();
        if (unfolding) gl.postDelayed(this::tickDepth,16);
        return true;
    }
    private void tickDepth() {
        if (active==null || !active.live) return;
        try {
            if (candidate!=null && foldingStart!=0 && switchIfAligned()) return;
            drawActive();
            if ((candidate!=null && foldingStart!=0) || (unfolding && transitionNs>0)) gl.postDelayed(this::tickDepth,16);
        } catch (RuntimeException e) { error(active,e); }
    }
    private void drawActive() { drawActive(true); }
    private void drawActive(boolean updateLighting) {
        drawActiveResult(updateLighting);
    }
    private boolean drawActiveResult(boolean updateLighting) {
        if (active!=null && active.live && active.frameMs>=0) {
            try { return present(active,false,updateLighting); } catch (RuntimeException e) { error(active,e); }
        }
        return false;
    }
    private boolean present(Input input, boolean switched) { return present(input, switched, true); }
    private boolean present(Input input, boolean switched, boolean updateLighting) {
        boolean spherical = panoMode && pano != EGL_NO_SURFACE;
        EGLSurface target = spherical ? pano : flat;
        boolean drawCompositor = target != EGL_NO_SURFACE && (spherical || flatEnabled);
        boolean drawUnityRgb = !spherical && unityRgbEnabled;
        if (!drawCompositor && !drawUnityRgb) return false;
        if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
        HeldFrames.Slot flatHeldSlot = null;
        boolean ringSwapped = vfiSwappedOwner == input && vfiSwappedSurface != null;
        if (ringSwapped && isRvmRingRoutingActive() && syncPlaying && rvmPipeline != null
                && rvmPipeline.shouldHoldForInitialEpochMask(outputGeneration, System.nanoTime())) {
            return false;
        }
        boolean rvmDriving = isRvmRingRoutingActive() && input == active
            && activeVfiKeyframeSlot != null && activeVfiKeyframeSlot.state == VfiFrameRing.SLOT_READY;
        boolean vfiDriving = (isVfiRingRoutingActive() && input == active && !spherical
            && (activeVfiSynthesizedTex != 0 || (activeVfiKeyframeSlot != null && activeVfiKeyframeSlot.state == VfiFrameRing.SLOT_READY))) || rvmDriving;
        if (!vfiDriving && (input.staleSurfaceFrame || (rvmPipeline != null && rvmPipeline.isActiveOrExiting()
                && input.isAwaitingSeekFrame(System.nanoTime())))) return false;
        if (input.awaitingSurfaceTextureSeq >= 0L && input.surfaceTextureSeq <= input.awaitingSurfaceTextureSeq && !vfiDriving) {
            return false;
        }
        if (vfiDriving && !rvmDriving && input.layout == 0 && depthPipeline != null && depthPipeline.isActiveOrExiting()) {
            current(idle);
            long dispMs = activeVfiDisplayMediaMs >= 0L ? activeVfiDisplayMediaMs : input.frameMs;
            int guardYTex = enhancePipeline != null ? enhancePipeline.vfiBaseLumaATexture() : 0;
            depthPipeline.prepareDisplay(
                activeVfiSynthesizedTex != 0 ? -1L : (activeVfiKeyframeSlot != null ? activeVfiKeyframeSlot.seq : input.frameSeq),
                dispMs, guardYTex,
                VfiFrameRing.MAX_IMAGES, 2,
                syncPresentedCount, syncDroppedCount, syncOverflowCount,
                appliedVfiAudioDelayMs, SpatialAudio.syncAudioActive
            );
        } else if (drawCompositor && !spherical && syncActive && input == active && input.layout == 0) {
            current(idle);
            if (displayedSlot < 0) {
                if (!switched && held != null && held.hasQueued()) {
                    return false;
                }
                if (held != null) {
                    try {
                        held.ensure(input.width, input.height);
                        displayedSlot = held.snapshotFromOes(input);
                        if (displayedSlot >= 0) {
                            lastArrivedMs = input.frameMs;
                        }
                    } catch (RuntimeException e) {
                        Log.e("VideoOutput", "Failed to snapshot held frame, rolling back to 2D", e);
                        exitSyncImmediate(true);
                        if (depthPipeline != null) {
                            depthPipeline.failAndStop(e.getMessage() != null ? e.getMessage() : "Frame-sync snapshot failed");
                        }
                    }
                }
            }
            if (syncActive && displayedSlot >= 0 && held != null) {
                flatHeldSlot = held.slots[displayedSlot];
                if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                    depthPipeline.prepareDisplay(
                        flatHeldSlot.seq, flatHeldSlot.mediaMs, flatHeldSlot.yTex,
                        held.count, held.queuedCount(),
                        syncPresentedCount, syncDroppedCount, syncOverflowCount,
                        syncDelayMs, SpatialAudio.syncAudioActive
                    );
                }
            }
        }
        if (input.dvProfile5 && input.dv5RestoreBlocked) {
            return false;
        }
        if (drawCompositor) {
            int w = spherical ? panoWidth : flatWidth, h = spherical ? panoHeight : flatHeight;
            boolean drewMonoHalf = draw(input, target, w, h, spherical ? 1 : 0, switched, flatHeldSlot);
            if (lastDrawAborted) {
                return false;
            }
            if (frameListener != null) frameListener.onFrame(input, w, h, switched);
            check(eglSwapBuffers(display, target), "compositor swap");
            renderedEnhancement = drawSr | (vfiDriving && !rvmDriving ? DRAW_VFI : 0);
            long nowNs = System.nanoTime();
            lastPresentNs = nowNs;
            if (!spherical) {
                flatLastDrawnMonoHalf = drewMonoHalf;
                if (!drewMonoHalf && pendingStereoPackingEpoch >= 0) {
                    int ack = pendingStereoPackingEpoch;
                    pendingStereoPackingEpoch = -1;
                    events.flatStereoPackingReady(ack);
                }
                long prevSwapNs = lastFlatSwapNs;
                if (prevSwapNs > 0L && nowNs > prevSwapNs + 1_000_000L) {
                    float hz = 1e9f / (nowNs - prevSwapNs);
                    if (hz <= 140f) {
                        observedFlatHz = observedFlatHz <= 0.01f ? hz : (observedFlatHz * 0.85f + hz * 0.15f);
                    }
                }
                lastFlatSwapNs = nowNs;
                if (syncActive && depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                    depthPipeline.recordFlatSwap(nowNs, prevSwapNs, flatHeldSlot != null ? flatHeldSlot.displayAtNs : -1L);
                }
            }
            long presentedMs = vfiDriving && activeVfiDisplayMediaMs >= 0L
                ? activeVfiDisplayMediaMs
                : ((flatHeldSlot != null && flatHeldSlot.mediaMs >= 0L) ? flatHeldSlot.mediaMs : input.frameMs);
            events.presented(input, spherical, presentedMs, switched);
        }
        boolean wantUnityExport = (drawCompositor && updateLighting) || drawUnityRgb;
        if (wantUnityExport && drawCompositor && !drawUnityRgb && !switched && input.frameSeq > 3L) {
            // Throttle ambient-lighting AHB export to 20 Hz during active 60fps flat overlay playback so
            // Unity's Vulkan thread + Adreno GPU aren't saturated by 60 redundant 1280x360 imports/sec.
            if ((System.nanoTime() - lastLightingExportNs) < FLAT_LIGHTING_EXPORT_INTERVAL_NS) {
                wantUnityExport = false;
            }
        }
        boolean unitySwapped = false;
        if (wantUnityExport) {
            recreateLightingSurfaceIfNeeded(input);
            boolean unityOnly = !drawCompositor;
            final long framePts = input.frameMs;
            Runnable onPublished = unityOnly
                ? () -> {
                    lastPresentNs = System.nanoTime();
                    events.presentedUnityRgb(input, framePts, switched);
                }
                : null;
            if (lighting != null && light != EGL_NO_SURFACE &&
                lighting.begin(input, input.frameSeq, framePts, outputGeneration, unityRgbHighRes, unityOnly, switched, onPublished)) {
                try {
                    // Room occlusion needs both eyes packed for Unity's stereo shader.
                    int outMode = spherical ? 3 : (unityRgbHighRes && input.layout == 0 ? 4 : 2);
                    draw(input, light, lighting.width, lighting.height, outMode, false, null, unityOnly);
                    if (lastDrawAborted) {
                        lighting.cancelDraw();
                    } else {
                        check(eglSwapBuffers(display, light), "lighting swap");
                        if (unityOnly) renderedEnhancement = drawSr | (vfiDriving && !rvmDriving ? DRAW_VFI : 0);
                        lastLightingExportNs = System.nanoTime();
                        unitySwapped = true;
                    }
                } catch (RuntimeException e) {
                    lighting.cancelDraw();
                    throw e;
                }
            }
        }
        return drawCompositor || unitySwapped;
    }
    private boolean canUseFlatMonoHalf(int output, Input input, boolean useHeld) {
        return output == 0 && flatMonoHalfAllowed && input != null && input.layout == 0
            && !useHeld && (depthPipeline == null || !depthPipeline.isActiveOrExiting())
            && pulsePhase == 0 && !unfolding && foldingStart == 0 && transitionNs == 0;
    }
    private boolean draw(Input input,EGLSurface target,int w,int h,int output,boolean switched,HeldFrames.Slot heldSlot) {
        return draw(input, target, w, h, output, switched, heldSlot, false);
    }
    private boolean draw(Input input,EGLSurface target,int w,int h,int output,boolean switched,HeldFrames.Slot heldSlot,boolean unityOnly) {
        lastDrawAborted = false;
        if (output == 0 && pulsePhase != 0) {
            sampleSyncPulseValues(System.nanoTime());
        }
        boolean isDv5 = input.dvProfile5;
        boolean rvmActiveNow = rvmPipeline != null && rvmPipeline.isVisualMixActive();
        boolean vfiSynth = !isDv5 && !rvmActiveNow && output == 0 && chromaMode != 3 && isVfiRingRoutingActive() && input == active && activeVfiSynthesizedTex != 0;
        VfiFrameRing.Slot vfiKeyframe = (!isDv5 && isRvmRingRoutingActive() && input == active
                && activeVfiKeyframeSlot != null && activeVfiKeyframeSlot.state == VfiFrameRing.SLOT_READY)
            ? activeVfiKeyframeSlot
            : ((!isDv5 && output == 0 && chromaMode != 3 && isVfiRingRoutingActive() && input == active && !vfiSynth
                    && activeVfiKeyframeSlot != null && activeVfiKeyframeSlot.state == VfiFrameRing.SLOT_READY)
                ? activeVfiKeyframeSlot
                : (!isDv5 && chromaMode != 3 && isVfiRingRoutingActive() && input == active
                    && activeVfiKeyframeSlot != null && activeVfiKeyframeSlot.state == VfiFrameRing.SLOT_READY ? activeVfiKeyframeSlot : null));
        if (vfiSwappedOwner == input && vfiSwappedSurface != null && !vfiSynth && vfiKeyframe == null) {
            lastDrawAborted = true;
            return false;
        }
        boolean useHeld = !isDv5 && !rvmActiveNow && output == 0 && !vfiSynth && vfiKeyframe == null
            && syncActive && heldSlot != null && heldSlot.yTex != 0 && heldSlot.uvTex != 0;
        // Never filter the key mask, RVM matte, depth input or an auxiliary lighting export.
        float sharpen = chromaMode == 0 && !rvmActiveNow && (output < 2 || unityOnly) && (output != 0 || blur <= 0.0001f)
            ? pictureSharpen : 0f;
        drawSr = vfiSynth && enhancePipeline != null && enhancePipeline.hasFusedSharpness(activeVfiSynthesizedTex)
            ? DRAW_RCAS : 0;
        if (!isDv5 && output == 0 && chromaMode == 0 && input.layout == 0 && projection == 0 && depthPipeline != null && depthPipeline.isRenderingActive()
                && (useHeld || vfiSynth)) {
            current(target);
            float aspect = screenAspect > 0 ? screenAspect : input.aspect();
            depthPipeline.drawForwardMeshStereo(
                w, h, hasDepthBuffer,
                useHeld ? heldSlot.yTex : 0, useHeld ? heldSlot.uvTex : 0,
                vfiSynth ? activeVfiSynthesizedTex : 0,
                1f / Math.max(1, input.width), 1f / Math.max(1, input.height),
                aspect, corner, feather, crop,
                immersive, slider, relightBlend, outwardPad, blur, syncPulse, syncWave,
                pictureSaturation, sharpen
            );
            if (sharpen > 0f) drawSr |= DRAW_SHARPEN;
            return false;
        }
        boolean useMonoHalf = canUseFlatMonoHalf(output, input, useHeld) && w >= 4;
        int drawW = useMonoHalf ? (w / 2) : w;
        int activeSrMode = 0;
        float activeSrStrength = 0f;
        if (!isDv5 && !rvmActiveNow && chromaMode == 0 && output == 0 && enhancePipeline != null && enhancePipeline.srMode() > 0 && projection == 0 && blur <= 0.0001f) {
            activeSrMode = enhancePipeline.srMode();
            activeSrStrength = enhancePipeline.srStrength();
            boolean highPixelTarget = (long) drawW * h > 6_000_000L;
            if (vfiSynth) {
                // VFI already synthesized an SDR RGB frame at source resolution (with fused RCAS on highPixelTarget)
                activeSrMode = highPixelTarget
                    ? NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB
                    : NativeVideoEnhancePipeline.SR_MODE_SGSR;
            } else if (useHeld) {
                if (highPixelTarget) {
                    activeSrMode = NativeVideoEnhancePipeline.SR_MODE_OFF;
                } else if (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN) {
                    activeSrMode = NativeVideoEnhancePipeline.SR_MODE_SGSR;
                }
            } else if (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN) {
                // Genuine Anime4K v4.0.1 Mode B outputs an upscaled SDR RGBA8 texture once per video frame;
                // FlatVideo.frag samples it via SR_MODE_PREPASS_RGB (1 tap, baseProgram, zero SGSR bloat).
                current(idle);
                if (vfiKeyframe == null && input.layout == 0 && enhancePipeline.prepareAnime4kRgb(input, outputGeneration)) {
                    activeSrMode = NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB;
                } else if (highPixelTarget) {
                    activeSrMode = enhancePipeline.preparePrepassRgb(input, vfiKeyframe, outputGeneration, activeSrStrength)
                        ? NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB
                        : NativeVideoEnhancePipeline.SR_MODE_OFF;
                } else {
                    activeSrMode = NativeVideoEnhancePipeline.SR_MODE_SGSR;
                }
            } else if (highPixelTarget) {
                current(idle);
                activeSrMode = enhancePipeline.preparePrepassRgb(input, vfiKeyframe, outputGeneration, activeSrStrength)
                    ? NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB
                    : NativeVideoEnhancePipeline.SR_MODE_OFF;
            }
        }
        boolean useChroma = chromaMode != 0 && output < 2;
        boolean useRvm = !isDv5 && !useChroma && rvmActiveNow && input == active && output < 2;
        boolean useInlineSgsr = !isDv5 && !useChroma && !useRvm && (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_SGSR
            || activeSrMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN);
        if ((useChroma || useRvm) && (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_SGSR
                || activeSrMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN)) {
            activeSrMode = NativeVideoEnhancePipeline.SR_MODE_OFF;
        }
        FlatProgram activeProgram = baseProgram;
        if (isDv5) {
            FlatProgram dv5 = useChroma ? ensureDv5ChromaProgram() : ensureDv5Program();
            if (dv5 == null && useChroma) {
                useChroma = false;
                dv5 = ensureDv5Program();
            }
            if (dv5 == null) {
                // Never swap un-restored ICtCp pixels into the SDR display surface after DV5 shader failure.
                lastDrawAborted = true;
                if (output < 2 || unityOnly) {
                    input.dv5RestoreBlocked = true;
                    if (!input.dv5FailureReported) {
                        input.dv5FailureReported = true;
                        events.failed(input, "DV5_SHADER_COMPILE_FAILED");
                    }
                }
                return false;
            }
            activeProgram = dv5;
        } else if (useChroma) {
            FlatProgram chroma = ensureChromaProgram();
            if (chroma != null) {
                activeProgram = chroma;
            } else {
                useChroma = false;
            }
        } else if (useRvm) {
            FlatProgram rvm = ensureRvmProgram();
            if (rvm != null) {
                activeProgram = rvm;
            } else {
                useRvm = false;
            }
        } else if (useInlineSgsr) {
            FlatProgram sgsr = ensureSgsrProgram();
            if (sgsr != null) {
                activeProgram = sgsr;
            } else {
                activeSrMode = NativeVideoEnhancePipeline.SR_MODE_OFF;
            }
        }
        int boundOesTex = (vfiKeyframe != null && vfiKeyframe.oesTex != 0) ? vfiKeyframe.oesTex : input.texture;
        float[] boundMatrix = (vfiKeyframe != null) ? vfiKeyframe.matrix : input.matrix;
        int boundHdr = (vfiKeyframe != null) ? vfiKeyframe.hdrTransfer : input.hdrTransfer;
        int[] uniform = activeProgram.uniform;
        current(target); glViewport(0,0,drawW,h); glUseProgram(activeProgram.id);
        glUniform1f(activeProgram.hdrLocation, (isDv5 || vfiSynth || useHeld || activeSrMode == NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB) ? 0f : boundHdr);
        if (activeProgram.dv5InputModeLocation >= 0) {
            glUniform1f(activeProgram.dv5InputModeLocation, input.dv5InputMode);
        }
        glActiveTexture(GL_TEXTURE0); glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, boundOesTex);
        glVertexAttribPointer(activeProgram.position,2,GL_FLOAT,false,0,quad); glEnableVertexAttribArray(activeProgram.position);
        glUniform1i(uniform[0],0);
        float aspect=projection!=0 ? 14f/9f : input.aspect();
        glUniform1f(uniform[1],output==0 && screenAspect>0 ? screenAspect : aspect);
        glUniform1f(uniform[2],corner); glUniform1f(uniform[3],feather); glUniform1f(uniform[4],crop);
        glUniform1f(uniform[5],input.layout); glUniform2f(uniform[6],1f/input.width,1f/input.height);
        glUniformMatrix4fv(uniform[7],1,false,boundMatrix,0);
        float t=transitionNs>0 ? Math.min(1f,(float)(System.nanoTime()-transitionStart)/transitionNs) : 1f;
        float flatten=foldingStart!=0 && input==active ? Math.min(1f,(float)(System.nanoTime()-foldingStart)/Math.max(1L,requestedTransitionNs)) : unfolding ? 1f-t : 0f;
        glUniform1f(uniform[8],1f); if (t>=1f) { transitionNs=0; unfolding=false; }
        glUniform1f(uniform[14],Math.max(nativeEyeFlatten,output==0 ? flatten : 0f)); glUniform2f(uniform[15],0f,0f);
        glUniform1f(uniform[9],output); glUniform1f(uniform[10],immersive); glUniform1f(uniform[11],slider);
        glUniform1f(uniform[12],projection); glUniform1f(uniform[13],120); glUniform1f(uniform[16],panoDisparity); glUniform1f(uniform[17],panoZoom); glUniform1f(uniform[18],relightBlend); glUniform1f(activeProgram.blurLocation,blur);
        if (uniform[19] >= 0 && depthPipeline != null) {
            glActiveTexture(GL_TEXTURE1);
            glBindTexture(GL_TEXTURE_2D, depthPipeline.activeWarpMapTexture());
            glUniform1i(uniform[19], 1);
        }
        if (uniform[20] >= 0 && depthPipeline != null) {
            glActiveTexture(GL_TEXTURE2);
            glBindTexture(GL_TEXTURE_2D, depthPipeline.cutGuardTexture());
            glUniform1i(uniform[20], 2);
        }
        if (uniform[21] >= 0) glUniform1f(uniform[21], 0f);
        if (uniform[22] >= 0) glUniform1f(uniform[22], 0f);
        if (uniform[23] >= 0) glUniform1f(uniform[23], 1f);
        if (uniform[24] >= 0) glUniform1f(uniform[24], 0f);
        if (uniform[25] >= 0 && depthPipeline != null) glUniform2f(uniform[25], depthPipeline.warpWidth(), depthPipeline.warpHeight());
        int fallbackTex = depthPipeline != null ? depthPipeline.whiteGuardTexture() : 0;
        if (uniform[26] >= 0) glUniform1f(uniform[26], vfiSynth ? 2f : (useHeld ? 1f : 0f));
        if (uniform[27] >= 0) {
            glActiveTexture(GL_TEXTURE3);
            glBindTexture(GL_TEXTURE_2D, useHeld ? heldSlot.yTex : fallbackTex);
            glUniform1i(uniform[27], 3);
        }
        if (uniform[28] >= 0) {
            glActiveTexture(GL_TEXTURE4);
            glBindTexture(GL_TEXTURE_2D, useHeld ? heldSlot.uvTex : fallbackTex);
            glUniform1i(uniform[28], 4);
        }
        if (uniform[29] >= 0) glUniform1f(uniform[29], output == 0 ? syncPulse : 0f);
        if (uniform[30] >= 0) glUniform1f(uniform[30], output == 0 ? syncWave : 0f);
        if (uniform[31] >= 0) glUniform1f(uniform[31], output == 0 ? outwardPad : 0f);
        if (uniform[32] >= 0 || uniform[33] >= 0) {
            float imm = Math.max(0f, Math.min(1f, immersive));
            float sl = Math.max(0f, Math.min(1f, slider));
            float rel = Math.max(0f, Math.min(1f, relightBlend));
            float fw = feather;
            float invH = 0.084f / Math.max(fw, 0.001f);
            float alphaK = (16f + ((1.5f + 3.5f * (1f - sl)) - 16f) * imm) * invH;
            float alphaQ = 0.4f + (0.3f - 0.4f) * imm;
            float alphaInnerRatio = (1f - 0.6f * (1f - sl)) * imm;
            float alphaFeather = Math.max((fw + (fw * (0.2f / 0.084f) - fw) * imm) * (1f + (0.64f - 1f) * rel), 0.00001f);
            float alphaSep = -2f * alphaQ / (alphaK * (1f - alphaQ));
            float alphaF0 = 0.26f + (0.34f - 0.26f) * imm;
            float alphaKRel = (18f + ((6f + 6f * (1f - sl)) - 18f) * imm) * invH;
            if (uniform[32] >= 0) glUniform4f(uniform[32], alphaK, alphaQ, alphaFeather, alphaSep);
            if (uniform[33] >= 0) glUniform4f(uniform[33], alphaInnerRatio, alphaF0, alphaKRel, rel);
        }
        if (uniform[34] >= 0) glUniform1f(uniform[34], useMonoHalf ? 1f : 0f);
        if (uniform[35] >= 0) glUniform1f(uniform[35], activeSrMode);
        if (uniform[36] >= 0) glUniform1f(uniform[36], activeSrStrength);
        // Keep the slider live on a paused SR/VFI frame without rebuilding its cached texture.
        if (activeProgram.sharpenLocation >= 0) glUniform1f(activeProgram.sharpenLocation, sharpen);
        if (uniform[37] >= 0) {
            glActiveTexture(GL_TEXTURE5);
            int srTex = vfiSynth
                ? activeVfiSynthesizedTex
                : ((activeSrMode == NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB && enhancePipeline != null)
                    ? enhancePipeline.prepassRgbTexture()
                    : fallbackTex);
            glBindTexture(GL_TEXTURE_2D, srTex);
            glUniform1i(uniform[37], 5);
        }
        // Apply saturation only to direct compositor layers (0=flat, 1=pano); Unity RGB/lighting
        // outputs (output >= 2) stay neutral so Unity shaders apply _VideoSaturation once without doubling.
        if (uniform[38] >= 0) glUniform1f(uniform[38], output < 2 ? pictureSaturation : 1.0f);
        if (uniform[39] >= 0) glUniform1f(uniform[39], panoVerticalOffset);
        if (uniform[40] >= 0) glUniform1f(uniform[40], useChroma ? chromaMode : 0f);
        if (uniform[41] >= 0) glUniform4f(uniform[41], chromaTolerance, chromaSmoothness, chromaSpillSuppression, 0f);
        if (activeProgram.rvmMaskLocation >= 0 && rvmPipeline != null) {
            long displayPtsUs = (vfiKeyframe != null && vfiKeyframe.ptsUs >= 0L)
                ? vfiKeyframe.ptsUs
                : (input.frameMs >= 0L ? input.frameMs * 1000L : -1L);
            glActiveTexture(GL_TEXTURE6);
            glBindTexture(GL_TEXTURE_2D, rvmPipeline.selectMaskTexture(displayPtsUs, outputGeneration, syncPlaying));
            glUniform1i(activeProgram.rvmMaskLocation, 6);
        }
        if (activeProgram.rvmMaskTexelLocation >= 0 && rvmPipeline != null) {
            glUniform2f(activeProgram.rvmMaskTexelLocation, rvmPipeline.maskTexelX(), rvmPipeline.maskTexelY());
        }
        if (activeProgram.rvmParamsLocation >= 0 && rvmPipeline != null) {
            glUniform4f(activeProgram.rvmParamsLocation,
                rvmPipeline.threshold(),
                rvmPipeline.edgeSoftness(),
                rvmPipeline.foregroundBoost(),
                useRvm ? rvmPipeline.currentMixWeight() : 0f);
        }
        if (uniform[42] >= 0) glUniform1f(uniform[42], stereoEyeSwap ? 1f : 0f);
        glActiveTexture(GL_TEXTURE0);
        glDrawArrays(GL_TRIANGLE_STRIP,0,4);
        if (useInlineSgsr && activeProgram == sgsrProgram && uniform[35] >= 0) drawSr |= DRAW_SGSR;
        if (!vfiSynth && uniform[35] >= 0 && uniform[37] >= 0 &&
                activeSrMode == NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB)
            drawSr = enhancePipeline.prepassIsAnime() ? DRAW_ANIME : DRAW_RCAS;
        if (sharpen > 0f && activeProgram.sharpenLocation >= 0) drawSr |= DRAW_SHARPEN;
        // Retire the ImageReader buffer only after the last draw that sampled its OES texture.
        if (vfiKeyframe != null) vfiRing.markSlotSampledByGpu(vfiKeyframe);
        if (useMonoHalf && drawW < w) {
            // Clear a 4px transparent guard strip right past the left-half seam so compositor
            // bilinear/supersample filtering at u=0.5 never bleeds untouched right-half memory.
            glEnable(GL_SCISSOR_TEST);
            glScissor(drawW, 0, Math.min(4, w - drawW), h);
            glClearColor(0f, 0f, 0f, 0f);
            glClear(GL_COLOR_BUFFER_BIT);
            glDisable(GL_SCISSOR_TEST);
        }
        return useMonoHalf;
    }
    private void error(Input input, Exception e) {
        Log.e("VideoOutput","Video output failed",e);
        if (input!=null) events.failed(input,e.getClass().getSimpleName());
    }
    void close(Input input) {
        gl.post(() -> {
            if (candidate==input) candidate=null;
            if (vfiBreakerOwner == input) {
                vfiBreakerOwner = null;
                vfiBreakerW = 0;
                vfiBreakerH = 0;
            }
            if (vfiSwappedOwner == input) {
                vfiSwappedOwner = null;
                vfiSwappedSurface = null;
                cancelVfiCallbacks();
                if (vfiRing != null) {
                    vfiRing.setMattingHold(false, 0L);
                    vfiRing.releaseReaderAndSlots(false, true);
                }
                activeVfiKeyframeSlot = null;
                activeVfiSynthesizedTex = 0;
                activeVfiDisplayMediaMs = -1L;
                resetRvmPresentTracking();
                resetVfiAudioDelayIfNeeded();
            }
            if (active==input) {
                active=null;
                if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
                cancelIdle3DRelease();
                if (syncActive || pulsePhase != 0 || (held != null && held.count > 0)) exitSyncImmediate(true);
                if (depthPipeline != null) depthPipeline.releaseIdleResources();
                if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                    rvmPipeline.disable(true, "input_closed");
                    rvmOwner = null;
                }
            }
            if (input.decoder==null) return;
            current(idle);
            input.decoder.setOnFrameAvailableListener(null);
            input.surface.release(); input.decoder.release(); input.decoder=null;
            glDeleteTextures(1,new int[]{input.texture},0);
        });
    }
    void dispose() {
        gl.post(() -> {
            if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
            if (depthPumpScheduled) { gl.removeCallbacks(depthPump); depthPumpScheduled = false; depthPumpDueNs = 0L; }
            gl.removeCallbacks(depthWakeupTask);
            depthWakeupPending.set(false);
            if (rvmPumpScheduled) { gl.removeCallbacks(rvmPump); rvmPumpScheduled = false; rvmPumpDueNs = 0L; }
            gl.removeCallbacks(rvmWakeupTask);
            rvmWakeupPending.set(false);
            cancelHeldCallbacks();
            cancelVfiCallbacks();
            cancelIdle3DRelease();
            if (syncPulseScheduled) { gl.removeCallbacks(syncPulseTick); syncPulseScheduled = false; }
            if (egl!=EGL_NO_CONTEXT) {
                current(idle);
                exitSyncImmediate(true);
                if (vfiRing != null) { vfiRing.close(); vfiRing = null; }
                if (held != null) { held.releasePrograms(); held = null; }
                if (enhancePipeline != null) { enhancePipeline.dispose(); enhancePipeline = null; }
                if (depthPipeline!=null) { depthPipeline.dispose(); depthPipeline=null; }
                if (rvmPipeline != null) { rvmPipeline.releaseGlAndNative(); rvmPipeline = null; }
                dropWindow(flat); dropWindow(pano); dropWindow(light);
                if (lighting!=null) lighting.close();
                if (dv5ChromaProgram != null && dv5ChromaProgram.id != 0) { glDeleteProgram(dv5ChromaProgram.id); dv5ChromaProgram = null; }
                dv5ChromaProgramFailed = false;
                if (dv5Program != null && dv5Program.id != 0) { glDeleteProgram(dv5Program.id); dv5Program = null; }
                dv5ProgramFailed = false;
                if (rvmProgram != null && rvmProgram.id != 0) { glDeleteProgram(rvmProgram.id); rvmProgram = null; }
                rvmProgramFailed = false;
                if (chromaProgram != null && chromaProgram.id != 0) { glDeleteProgram(chromaProgram.id); chromaProgram = null; }
                if (sgsrProgram != null && sgsrProgram.id != 0) { glDeleteProgram(sgsrProgram.id); sgsrProgram = null; }
                if (baseProgram != null && baseProgram.id != 0) { glDeleteProgram(baseProgram.id); baseProgram = null; }
                program = 0;
                eglMakeCurrent(display,EGL_NO_SURFACE,EGL_NO_SURFACE,EGL_NO_CONTEXT);
                eglDestroySurface(display,idle); eglDestroyContext(display,egl); eglTerminate(display);
                eglReleaseThread();
            }
            thread.quitSafely();
        });
    }

    private boolean queueHeldFrame(Input input, long mediaMs) {
        if (held == null) held = new HeldFrames();
        try {
            current(idle);
            if (held.width != input.width || held.height != input.height || held.count < 8) {
                held.ensure(input.width, input.height);
                displayedSlot = -1;
            }
        } catch (RuntimeException e) {
            Log.e("VideoOutput", "HeldFrames alloc failed, rolling back to 2D", e);
            exitSyncImmediate(true);
            if (depthPipeline != null) {
                depthPipeline.failAndStop(e.getMessage() != null ? e.getMessage() : "Frame-sync alloc failed");
            }
            return false;
        }
        if (lastArrivedMs >= 0L && (Math.abs(mediaMs - lastArrivedMs) > 650L || mediaMs < lastArrivedMs - 50L)) {
            flushSyncQueues(false);
        }
        lastArrivedMs = mediaMs;

        int slotIdx = held.acquireFreeSlot();
        if (slotIdx < 0) {
            int oldest = held.oldestQueuedSlot();
            if (oldest >= 0) {
                if (displayedSlot >= 0) {
                    held.slots[displayedSlot].state = HeldFrames.FREE;
                    slotIdx = displayedSlot;
                }
                held.slots[oldest].state = HeldFrames.DISPLAYED;
                displayedSlot = oldest;
                syncOverflowCount++;
                syncPresentedCount++;
                drawActive(true);
                if (slotIdx < 0) {
                    int nextOldest = held.oldestQueuedSlot();
                    if (nextOldest >= 0) {
                        held.slots[nextOldest].state = HeldFrames.FREE;
                        syncDroppedCount++;
                        slotIdx = nextOldest;
                    }
                }
            }
        }
        if (slotIdx < 0) return false;

        current(idle);
        held.copyFromOes(held.slots[slotIdx], input);
        HeldFrames.Slot dst = held.slots[slotIdx];
        dst.seq = input.frameSeq;
        dst.mediaMs = mediaMs;
        long now = System.nanoTime();
        dst.displayAtNs = syncPlaying ? (input.frameReleaseNs + syncDelayNs) : now;
        dst.state = HeldFrames.QUEUED;
        scheduleHeldPresent();
        return true;
    }

    private void scheduleHeldPresent() {
        if (!syncActive || held == null) {
            cancelHeldCallbacks();
            return;
        }
        long minDisplayAt = Long.MAX_VALUE;
        for (int i = 0; i < held.count; i++) {
            HeldFrames.Slot s = held.slots[i];
            if (s.state == HeldFrames.QUEUED && s.displayAtNs < minDisplayAt) {
                minDisplayAt = s.displayAtNs;
            }
        }
        if (minDisplayAt == Long.MAX_VALUE) {
            cancelHeldCallbacks();
            return;
        }
        long now = System.nanoTime();
        if (!syncPlaying) {
            if (minDisplayAt > now + HOLD_TOLERANCE_NS) {
                cancelHeldCallbacks();
                return;
            }
            if (!heldPresentScheduled) {
                heldPresentScheduled = true;
                gl.post(presentHeld);
            }
            return;
        }
        if (choreographer != null) {
            if (heldPresentScheduled) {
                gl.removeCallbacks(presentHeld);
                heldPresentScheduled = false;
            }
            if (heldPhaseDelayed) {
                return;
            }
            if (!heldVsyncScheduled) {
                heldVsyncScheduled = true;
                choreographer.postFrameCallback(heldVsyncCallback);
            }
            return;
        }
        if (heldPresentScheduled) {
            gl.removeCallbacks(presentHeld);
            heldPresentScheduled = false;
        }
        long delayNs = minDisplayAt - now - HOLD_TOLERANCE_NS;
        long delayMs = delayNs > 0L ? (delayNs / 1_000_000L) : 0L;
        heldPresentScheduled = true;
        gl.postDelayed(presentHeld, delayMs);
    }

    private boolean hasDueHeldSlot(long refNs) {
        if (held == null) return false;
        long toleranceNs = (choreographer != null && syncPlaying) ? (vsyncPeriodNs / 2L) : HOLD_TOLERANCE_NS;
        long cutoff = refNs + toleranceNs;
        for (int i = 0; i < held.count; i++) {
            HeldFrames.Slot s = held.slots[i];
            if (s.state == HeldFrames.QUEUED && s.displayAtNs <= cutoff) return true;
        }
        return false;
    }

    private void onHeldVsync(long frameTimeNanos) {
        if (!syncActive || !syncPlaying || held == null) return;
        long now = System.nanoTime();
        long refNs = Math.abs(frameTimeNanos - now) <= 200_000_000L ? frameTimeNanos : now;
        if (!vsyncRateLogged) {
            if (lastVsyncCallbackNs > 0L) {
                long dt = refNs - lastVsyncCallbackNs;
                if (dt >= 5_000_000L && dt <= 18_500_000L) {
                    vsyncIntervalSumNs += dt;
                    vsyncIntervalSamples++;
                    if (vsyncIntervalSamples >= 8) {
                        double avgMs = (vsyncIntervalSumNs / (double) vsyncIntervalSamples) / 1_000_000.0;
                        double obsHz = avgMs > 0.01 ? (1000.0 / avgMs) : 0.0;
                        Log.i("VideoOutput", String.format(java.util.Locale.US,
                            "Sync VSync timing: displayRefreshHz=%.2f vsyncPeriodMs=%.2f observedChoreoMs=%.2f (%.2f Hz) syncDelayMs=%d phaseOffsetMs=%d",
                            displayRefreshHz, vsyncPeriodNs / 1_000_000.0, avgMs, obsHz, syncDelayMs, VSYNC_GPU_PHASE_OFFSET_MS));
                        vsyncRateLogged = true;
                    }
                }
            }
            lastVsyncCallbackNs = refNs;
        }
        if (!hasDueHeldSlot(refNs)) {
            scheduleHeldPresent();
            return;
        }
        // Shift 5120x2160 stereo mesh submission +3ms past VSync start so Adreno GPU completion
        // avoids Unity's VSync+0ms eye-buffer burst and clears OVR::TimeWarp's 50/50 deadline edge.
        pendingVsyncRefNs = refNs;
        if (heldPhaseDelayed) {
            gl.removeCallbacks(presentHeldPhased);
        }
        heldPhaseDelayed = true;
        gl.postDelayed(presentHeldPhased, VSYNC_GPU_PHASE_OFFSET_MS);
    }

    private void onPresentHeld(long refNs) {
        if (!syncActive || held == null) return;
        long now = System.nanoTime();
        long toleranceNs = (choreographer != null && syncPlaying) ? (vsyncPeriodNs / 2L) : HOLD_TOLERANCE_NS;
        long cutoff = refNs + toleranceNs;
        int bestIdx = -1;
        long bestDisplayAt = Long.MIN_VALUE;
        for (int i = 0; i < held.count; i++) {
            HeldFrames.Slot s = held.slots[i];
            if (s.state == HeldFrames.QUEUED && s.displayAtNs <= cutoff) {
                if (s.displayAtNs > bestDisplayAt || (s.displayAtNs == bestDisplayAt && (bestIdx < 0 || s.seq > held.slots[bestIdx].seq))) {
                    bestDisplayAt = s.displayAtNs;
                    bestIdx = i;
                }
            }
        }
        if (bestIdx >= 0) {
            for (int i = 0; i < held.count; i++) {
                HeldFrames.Slot s = held.slots[i];
                if (i != bestIdx && s.state == HeldFrames.QUEUED && s.displayAtNs <= cutoff) {
                    s.state = HeldFrames.FREE;
                    syncDroppedCount++;
                }
            }
            if (displayedSlot >= 0 && displayedSlot != bestIdx) {
                held.slots[displayedSlot].state = HeldFrames.FREE;
            }
            held.slots[bestIdx].state = HeldFrames.DISPLAYED;
            displayedSlot = bestIdx;
            syncPresentedCount++;
            if (pulsePhase == 1 && pulsePeakDone && pulseFadeStartNs == 0L) {
                pulseFadeStartNs = now;
            }
            drawActive(true);
        }
        scheduleHeldPresent();
    }

    private void flushSyncQueues(boolean includeDisplayed) {
        cancelHeldCallbacks();
        if (held != null) {
            if (includeDisplayed) {
                held.flushAll();
                displayedSlot = -1;
                lastArrivedMs = -1L;
            } else {
                held.flushQueued();
            }
        } else if (includeDisplayed) {
            displayedSlot = -1;
            lastArrivedMs = -1L;
        }
        if (depthPipeline != null && includeDisplayed) {
            depthPipeline.onSyncWindowReset();
        }
    }

    private void exitSyncImmediate(boolean clearPulse) {
        exitSync(clearPulse, true);
    }

    private int lastGlobalAudioSyncDelayMs = 0;

    private void applyGlobalAudioSyncDelayMs(int delayMs) {
        int clamped = Math.max(0, delayMs);
        lastGlobalAudioSyncDelayMs = clamped;
        SpatialAudio.setSyncDelayMs(clamped);
        if (clamped == 0) {
            appliedVfiAudioDelayMs = 0;
        }
    }

    private void exitSync(boolean clearPulse, boolean releasePool) {
        syncActive = false;
        // Preserve active zero-copy VFI/RVM ring audio delay when exiting an unused 3D sync path
        // (e.g. SetStereoLayout calling setOnDevice3D(false, true) while RVM is active).
        if (!isRvmRingRoutingActive() && !isVfiRingRoutingActive()) {
            applyGlobalAudioSyncDelayMs(0);
        } else if (appliedVfiAudioDelayMs != lastGlobalAudioSyncDelayMs) {
            appliedVfiAudioDelayMs = lastGlobalAudioSyncDelayMs;
        }
        cancelHeldCallbacks();
        lastVsyncCallbackNs = 0L;
        displayedSlot = -1;
        lastArrivedMs = -1L;
        if (releasePool) {
            cancelIdle3DRelease();
            if (held != null) held.release();
        } else {
            if (held != null) held.flushAll();
            scheduleIdle3DRelease();
        }
        if (clearPulse) {
            pulsePhase = 0;
            syncPulse = 0f;
            syncWave = 0f;
            pulsePeakDone = false;
            pulseStartNs = 0L;
            pulsePeakNs = 0L;
            pulseFadeStartNs = 0L;
            if (syncPulseScheduled) {
                gl.removeCallbacks(syncPulseTick);
                syncPulseScheduled = false;
            }
        }
    }

    private void enterSyncNow() {
        cancelIdle3DRelease();
        try {
            current(idle);
            refreshDisplayTiming();
            lastVsyncCallbackNs = 0L;
            vsyncIntervalSumNs = 0L;
            vsyncIntervalSamples = 0;
            vsyncRateLogged = false;
            if (held == null) held = new HeldFrames();
            held.ensure(active.width, active.height);
            syncActive = true;
            applyGlobalAudioSyncDelayMs(syncDelayMs + (choreographer != null ? (int) VSYNC_GPU_PHASE_OFFSET_MS : 0));
            displayedSlot = held.snapshotFromOes(active);
            lastArrivedMs = active.frameMs;
            syncPresentedCount = 0L;
            syncDroppedCount = 0L;
            syncOverflowCount = 0L;
            depthPipeline.onSyncWindowReset();
            // Kick depth inference immediately on the live frame (cuts paused/first-frame latency).
            depthPipeline.onFrameArrived(active, outputGeneration);
            if (!depthPipeline.isActiveOrExiting()) {
                exitSyncImmediate(true);
                return;
            }
            scheduleDepthPumpIfNeeded();
            long now = System.nanoTime();
            pulsePhase = 1;
            pulsePeakDone = true;
            pulseStartNs = now;
            pulsePeakNs = now;
            syncPulse = 1f;
            syncWave = 0f;
            pulseFadeStartNs = syncPlaying ? 0L : now;
            scheduleSyncPulseTick();
        } catch (RuntimeException e) {
            Log.e("VideoOutput", "Failed to enter frame-sync 3D, rolling back to 2D", e);
            exitSyncImmediate(true);
            if (depthPipeline != null) {
                depthPipeline.failAndStop(e.getMessage() != null ? e.getMessage() : "Frame-sync init failed");
            }
            drawActive(false);
        }
    }

    private boolean updateSyncState() {
        boolean depthWantEnter = depthPipeline != null && depthPipeline.isEnabled()
            && !isVfiRingRoutingActive()
            && active != null && active.live && !active.dvProfile5 && active.frameMs >= 0 && active.layout == 0 && !panoMode && flatEnabled
            && active.width >= 64 && active.height >= 64;
        boolean depthAlive = depthPipeline != null && depthPipeline.isActiveOrExiting() && !isVfiRingRoutingActive();

        if (depthWantEnter) {
            if (!syncActive) {
                if (!isEs3) {
                    depthPipeline.failAndStop("GLES 3.0 required for frame-sync 3D");
                    return false;
                }
                enterSyncNow();
                return false;
            }
        }
        if (syncActive && !depthAlive) {
            exitSync(true, false);
            if (active != null && active.live && active.frameMs >= 0) {
                drawActive(false);
                return true;
            }
            return false;
        }
        if (!syncActive && pulsePhase == 1 && depthPipeline != null && !depthPipeline.isEnabled()) {
            if (!pulsePeakDone) {
                pulsePeakDone = true;
                pulseFadeStartNs = System.nanoTime();
            }
            scheduleSyncPulseTick();
        }
        return false;
    }

    private void scheduleSyncPulseTick() {
        if (syncPulseScheduled || pulsePhase == 0) return;
        syncPulseScheduled = true;
        long intervalMs = (syncActive && syncPlaying) ? 33L : 16L;
        gl.postDelayed(syncPulseTick, intervalMs);
    }

    private void sampleSyncPulseValues(long now) {
        if (pulsePhase == 0) return;
        syncWave = Math.max(0f, Math.min(1f, (float) (now - pulseStartNs) / (float) PULSE_WAVE_NS));
        if (!pulsePeakDone) {
            syncPulse = Math.max(0f, Math.min(1f, (float) (now - pulseStartNs) / (float) PULSE_RISE_NS));
        } else if (pulseFadeStartNs > 0L) {
            float rem = 1f - (float) (now - pulseFadeStartNs) / (float) PULSE_FALL_NS;
            syncPulse = rem <= 0.001f ? 0f : Math.min(1f, rem);
        } else {
            syncPulse = 1f;
        }
    }

    private void onSyncPulseTick() {
        if (pulsePhase == 0) return;
        long now = System.nanoTime();
        syncWave = Math.max(0f, Math.min(1f, (float) (now - pulseStartNs) / (float) PULSE_WAVE_NS));
        if (!pulsePeakDone) {
            float progress = Math.min(1f, (float) (now - pulseStartNs) / (float) PULSE_RISE_NS);
            syncPulse = progress;
            if (progress >= 1f) {
                pulsePeakDone = true;
                pulsePeakNs = now;
                syncPulse = 1f;
                pulseFadeStartNs = now;
            }
        } else {
            if (pulsePhase == 1 && pulseFadeStartNs == 0L && (now - pulsePeakNs) >= PULSE_HOLD_MAX_NS) {
                pulseFadeStartNs = now;
            }
            if (pulseFadeStartNs > 0L) {
                float rem = 1f - (float) (now - pulseFadeStartNs) / (float) PULSE_FALL_NS;
                if (rem <= 0.001f) {
                    syncPulse = 0f;
                    syncWave = 0f;
                    pulsePhase = 0;
                    pulsePeakDone = false;
                } else {
                    syncPulse = Math.min(1f, rem);
                }
            }
        }
        boolean recentlySwapped = syncActive && syncPlaying && (now - lastFlatSwapNs) < 28_000_000L;
        if (active != null && active.live && active.frameMs >= 0 && (!recentlySwapped || pulsePhase == 0)) {
            drawActive(false);
        }
        if (pulsePhase != 0) {
            scheduleSyncPulseTick();
        }
    }

    private boolean isVfiRingRoutingActive() {
        return vfiRing != null && vfiSwappedOwner != null && vfiSwappedOwner == active
            && vfiSwappedSurface != null && vfiRing.effectiveMode() > 0;
    }

    private boolean isRvmRingRoutingActive() {
        return vfiRing != null && vfiSwappedOwner != null && vfiSwappedOwner == active
            && vfiSwappedSurface != null && vfiRing.isMattingHoldActive()
            && vfiRing.effectiveMode() == VfiFrameRing.MODE_OFF;
    }

    private void cancelVfiCallbacks() {
        if (vfiVsyncScheduled && choreographer != null) {
            choreographer.removeFrameCallback(vfiVsyncCallback);
            vfiVsyncScheduled = false;
        }
        if (vfiFallbackScheduled) {
            gl.removeCallbacks(vfiFallbackTick);
            vfiFallbackScheduled = false;
        }
        lastVfiVsyncNs = 0L;
    }

    private void scheduleVfiVsync() {
        if ((!isVfiRingRoutingActive() && !isRvmRingRoutingActive()) || !syncPlaying) return;
        if (choreographer != null) {
            if (!vfiVsyncScheduled) {
                vfiVsyncScheduled = true;
                choreographer.postFrameCallback(vfiVsyncCallback);
            }
        } else if (!vfiFallbackScheduled) {
            vfiFallbackScheduled = true;
            long delayMs = Math.max(8L, vsyncPeriodNs / 1_000_000L);
            gl.postDelayed(vfiFallbackTick, delayMs);
        }
    }

    private void resetVfiAudioDelayIfNeeded() {
        if (appliedVfiAudioDelayMs != 0 || (!syncActive && lastGlobalAudioSyncDelayMs != 0)) {
            appliedVfiAudioDelayMs = 0;
            if (!syncActive) applyGlobalAudioSyncDelayMs(0);
            if (rvmPipeline != null) rvmPipeline.setAppliedAudioDelayMs(0);
        }
    }

    private void armSurfaceTextureRestoreWait(Input owner) {
        if (owner == null || !owner.live) return;
        final long epoch = ++owner.surfaceRestoreEpoch;
        owner.awaitingSurfaceTextureSeq = owner.surfaceTextureSeq;
        gl.postDelayed(() -> {
            if (!owner.live || owner != active || owner.surfaceRestoreEpoch != epoch || owner.awaitingSurfaceTextureSeq < 0L) {
                return;
            }
            events.nudgeSurfaceRestore(owner);
        }, 220L);
        scheduleSurfaceRestoreTimeout(owner, epoch);
    }

    private void scheduleSurfaceRestoreTimeout(Input owner, long epoch) {
        gl.postDelayed(() -> {
            if (!owner.live || owner != active || owner.surfaceRestoreEpoch != epoch || owner.awaitingSurfaceTextureSeq < 0L) {
                return;
            }
            if (syncPlaying && !isVfiRingRoutingActive() && !isRvmRingRoutingActive()) {
                disarmSurfaceTextureRestoreWait(owner);
                events.failed(owner, "SURFACE_RESTORE_TIMEOUT");
            }
        }, 1800L);
    }

    private void disarmSurfaceTextureRestoreWait(Input owner) {
        if (owner == null) return;
        owner.surfaceRestoreEpoch++;
        owner.awaitingSurfaceTextureSeq = -1L;
    }

    private void teardownVfiSurfaceRoute(boolean restoreOwnerSurface) {
        cancelVfiCallbacks();
        activeVfiKeyframeSlot = null;
        activeVfiSynthesizedTex = 0;
        activeVfiDisplayMediaMs = -1L;
        lastVfiLightSeq = -1L;
        resetRvmPresentTracking();
        vfiHasPresentedFrame = false;
        boolean hadSwappedOwner = (vfiSwappedOwner != null)
            || (vfiRing != null && vfiRing.boundOwner() != null);
        boolean swappedBackToOwner = false;
        if (vfiSwappedOwner != null) {
            Input prevOwner = vfiSwappedOwner;
            vfiSwappedOwner = null;
            vfiSwappedSurface = null;
            if (restoreOwnerSurface && prevOwner.live) {
                if (prevOwner.surface != null && prevOwner.surface.isValid()) {
                    armSurfaceTextureRestoreWait(prevOwner);
                    events.swapVideoSurface(prevOwner, prevOwner.surface, false);
                    swappedBackToOwner = true;
                } else {
                    events.failed(prevOwner, "SURFACE_SWAP_INVALID");
                }
            }
        }
        // Always serialize ImageReader teardown through main Looper while an owner was bound so
        // BufferQueue is never abandoned mid ExoPlayer.release() / MediaCodec.flush().
        if (vfiRing != null) {
            vfiRing.setMattingHold(false, 0L);
            vfiRing.releaseReaderAndSlots(false, swappedBackToOwner || hadSwappedOwner);
        }
        resetVfiAudioDelayIfNeeded();
    }

    void onSurfaceSwapFailed(Input input, Surface attemptedSurface) {
        gl.post(() -> {
            if (input != null) {
                disarmSurfaceTextureRestoreWait(input);
            }
            if (vfiSwappedOwner == input && vfiSwappedSurface == attemptedSurface) {
                vfiSwappedOwner = null;
                vfiSwappedSurface = null;
                cancelVfiCallbacks();
                if (vfiRing != null) vfiRing.releaseReaderAndSlots(false, true);
                resetVfiAudioDelayIfNeeded();
            }
        });
    }

    private void syncVfiSurfaceRoute() {
        if (vfiRing == null || enhancePipeline == null) return;
        vfiSuppressedByNativeAlpha = (chromaMode == 3);
        boolean wantRvmRing = isEs3
            && isRvmSupportedHardware()
            && chromaMode == 0
            && rvmPipeline != null && rvmPipeline.isActiveOrExiting()
            && (depthPipeline == null || !depthPipeline.isActiveOrExiting())
            && active != null && active.live && !active.dvProfile5
            && (projection == 0 || (projection == 1 && rvmPipeline.isVr180Enabled()))
            && (flatEnabled || panoMode)
            && active.width >= 64 && active.height >= 64
            && active.width <= 4096 && active.height <= 4096;

        if (wantRvmRing) {
            if (syncActive) {
                exitSync(false, true);
            }
            vfiRing.setRequestedMode(VfiFrameRing.MODE_OFF);
            vfiRing.setPlaybackSpeed(vfiPlaybackSpeed);
            vfiRing.setMattingHold(true, rvmPipeline.recommendedDelayNs());
            if (vfiRing.ensureReader(active, active.width, active.height)) {
                Surface targetSurf = vfiRing.surface();
                if (vfiSwappedOwner != active || vfiSwappedSurface != targetSurf) {
                    if (vfiSwappedOwner != null && vfiSwappedOwner != active && vfiSwappedOwner.live && vfiSwappedOwner.surface != null) {
                        events.swapVideoSurface(vfiSwappedOwner, vfiSwappedOwner.surface, false);
                    }
                    vfiSwappedOwner = active;
                    vfiSwappedSurface = targetSurf;
                    activeVfiKeyframeSlot = null;
                    activeVfiSynthesizedTex = 0;
                    activeVfiDisplayMediaMs = -1L;
                    lastVfiLightSeq = -1L;
                    resetRvmPresentTracking();
                    vfiHasPresentedFrame = false;
                    events.swapVideoSurface(active, targetSurf, false);
                }
                vfiRing.flushPendingClosesAfterMainSwap();
                scheduleVfiVsync();
                return;
            }
            vfiRing.setMattingHold(false, 0L);
        } else {
            vfiRing.setMattingHold(false, 0L);
        }

        boolean wantVfi = isEs3
            && chromaMode != 3
            && (rvmPipeline == null || !rvmPipeline.isActiveOrExiting())
            && enhancePipeline.vfiMode() > 0
            && vfiRing.effectiveMode() > 0
            && (depthPipeline == null || !depthPipeline.isActiveOrExiting())
            && active != null && active.live && !active.dvProfile5
            && !panoMode && flatEnabled && projection == 0
            && active.width >= 64 && active.height >= 64
            && active.width <= 4096 && active.height <= 4096;

        if (wantVfi) {
            if (syncActive) {
                // Zero-copy VfiFrameRing replaces HeldFrames Y/UV copying while feeding NativeDepthPipeline directly
                exitSync(false, true);
            }
            vfiRing.setPlaybackSpeed(vfiPlaybackSpeed);
            if (vfiRing.ensureReader(active, active.width, active.height)) {
                vfiBreakerOwner = active;
                vfiBreakerW = active.width;
                vfiBreakerH = active.height;
                Surface targetSurf = vfiRing.surface();
                if (vfiSwappedOwner != active || vfiSwappedSurface != targetSurf) {
                    if (vfiSwappedOwner != null && vfiSwappedOwner != active && vfiSwappedOwner.live && vfiSwappedOwner.surface != null) {
                        events.swapVideoSurface(vfiSwappedOwner, vfiSwappedOwner.surface, false);
                    }
                    vfiSwappedOwner = active;
                    vfiSwappedSurface = targetSurf;
                    activeVfiKeyframeSlot = null;
                    activeVfiSynthesizedTex = 0;
                    activeVfiDisplayMediaMs = -1L;
                    lastVfiLightSeq = -1L;
                    vfiHasPresentedFrame = false;
                    events.swapVideoSurface(active, targetSurf, false);
                }
                vfiRing.flushPendingClosesAfterMainSwap();
                scheduleVfiVsync();
                return;
            }
        }

        // Tear down VFI zero-copy surface route and restore decoder's native SurfaceTexture
        teardownVfiSurfaceRoute(true);
        updateSyncState();
    }

    private void onVfiZeroCopyFailedOnGl() {
        Log.w("VideoOutput", "Zero-copy VFI binding failed, restoring SurfaceTexture route");
        syncVfiSurfaceRoute();
    }

    private void onVfiFrameIngestedOnGl() {
        boolean rvmRouting = isRvmRingRoutingActive();
        if ((!isVfiRingRoutingActive() && !rvmRouting) || active == null || !active.live) return;
        current(idle);
        VfiFrameRing.Slot latest = vfiRing.latestReadySlot();
        if (latest != null && active.dvProfile5) {
            if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                rvmPipeline.disable(true, "dv5_unsupported");
                rvmOwner = null;
            }
            syncVfiSurfaceRoute();
            return;
        }
        if (rvmRouting) {
            boolean blockedBySeek = active.isAwaitingSeekFrame(System.nanoTime());
            if (!blockedBySeek && latest != null && rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                rvmPipeline.onFrameArrived(latest.oesTex, latest.matrix, latest.hdrTransfer,
                    active.width, active.height, active.layout, projection,
                    latest.seq, latest.mediaMs, outputGeneration, active.content + "|" + active.session);
                vfiRing.markSlotSampledByGpu(latest);
                scheduleRvmPumpIfNeeded();
            }
            if (!syncPlaying && latest != null) {
                if (!blockedBySeek) {
                    activeVfiSynthesizedTex = 0;
                    activeVfiKeyframeSlot = latest;
                    activeVfiDisplayMediaMs = latest.mediaMs;
                    drawActive(true);
                } else {
                    scheduleRvmPumpIfNeeded();
                }
            } else {
                scheduleVfiVsync();
            }
            return;
        }
        if (latest != null && active.layout == 0 && depthPipeline != null && depthPipeline.isActiveOrExiting()) {
            int origTex = active.texture;
            int origHdr = active.hdrTransfer;
            float[] savedMat = new float[16];
            System.arraycopy(active.matrix, 0, savedMat, 0, 16);
            try {
                active.texture = latest.oesTex;
                active.hdrTransfer = latest.hdrTransfer;
                System.arraycopy(latest.matrix, 0, active.matrix, 0, 16);
                depthPipeline.onFrameArrived(active, outputGeneration);
                vfiRing.markSlotSampledByGpu(latest);
            } finally {
                active.texture = origTex;
                active.hdrTransfer = origHdr;
                System.arraycopy(savedMat, 0, active.matrix, 0, 16);
            }
            scheduleDepthPumpIfNeeded();
        }
        boolean depthActive = active.layout == 0 && depthPipeline != null && depthPipeline.isActiveOrExiting();
        if (!syncPlaying && latest != null) {
            if (depthActive && enhancePipeline != null
                    && enhancePipeline.bakeVfiKeyframeRgb(latest, active.width, active.height, active.layout)) {
                activeVfiSynthesizedTex = enhancePipeline.vfiRgbTexture();
            } else {
                activeVfiSynthesizedTex = 0;
            }
            activeVfiKeyframeSlot = latest;
            activeVfiDisplayMediaMs = latest.mediaMs;
            if (depthActive) vfiRing.markSlotSampledByGpu(latest);
            drawActive(true);
        } else {
            if (latest != null && enhancePipeline != null) {
                long nextVsyncNs = Math.max(lastVfiVsyncNs + vsyncPeriodNs, System.nanoTime());
                VfiFrameRing.Selection pair = vfiRing.pairForPrewarm(
                        nextVsyncNs, vsyncPeriodNs, vfiPlaybackSpeed, depthActive ? syncDelayNs : 0L);
                if (pair != null && enhancePipeline.prewarmVfiPair(
                        pair.slotA, pair.slotB, active.width, active.height, active.layout, outputGeneration)) {
                    vfiRing.markSlotSampledByGpu(pair.slotA);
                    vfiRing.markSlotSampledByGpu(pair.slotB);
                }
            }
            scheduleVfiVsync();
        }
    }

    private void onVfiVsync(long frameTimeNanos) {
        if (active == null || !active.live) return;
        long now = System.nanoTime();
        long refNs = Math.abs(frameTimeNanos - now) <= 200_000_000L ? frameTimeNanos : now;
        long vsyncDeltaNs = lastVfiVsyncNs > 0L ? (refNs - lastVfiVsyncNs) : vsyncPeriodNs;
        if (vfiHasPresentedFrame && vsyncDeltaNs > 0L && vsyncDeltaNs < (vsyncPeriodNs * 55L) / 100L) {
            scheduleVfiVsync();
            return;
        }
        lastVfiVsyncNs = refNs;
        boolean canSkipRedundantSwap = vfiHasPresentedFrame && pulsePhase == 0
            && !geometryDrawScheduled && transitionNs == 0 && foldingStart == 0;

        if (isRvmRingRoutingActive()) {
            current(idle);
            long rvmDelayNs = rvmPipeline != null ? rvmPipeline.recommendedDelayNs() : 55_000_000L;
            vfiRing.setMattingHold(true, rvmDelayNs);
            VfiFrameRing.Selection sel = vfiRing.selectForDisplay(refNs, vsyncPeriodNs, vfiPlaybackSpeed, rvmDelayNs, syncPlaying);
            if (sel == null || sel.slotA == null) {
                scheduleVfiVsync();
                return;
            }
            if (Math.abs(sel.audioLeadMs - appliedVfiAudioDelayMs) >= 4 || lastGlobalAudioSyncDelayMs != appliedVfiAudioDelayMs) {
                appliedVfiAudioDelayMs = sel.audioLeadMs;
                applyGlobalAudioSyncDelayMs(appliedVfiAudioDelayMs);
            }
            if (active.isAwaitingSeekFrame(refNs)) {
                scheduleVfiVsync();
                return;
            }
            if (rvmPipeline != null) {
                rvmPipeline.setAppliedAudioDelayMs(appliedVfiAudioDelayMs);
                rvmPipeline.recordVsyncTelemetry(vsyncDeltaNs, vsyncPeriodNs);
                if (syncPlaying && rvmPipeline.shouldHoldForInitialEpochMask(outputGeneration, refNs)) {
                    scheduleVfiVsync();
                    return;
                }
            }
            VfiFrameRing.Slot prevKey = activeVfiKeyframeSlot;
            long prevSeq = lastRvmPresentedSlotSeq;
            boolean rvmVisualActive = rvmPipeline != null && rvmPipeline.isVisualMixActive();
            int nextMaskTex = rvmVisualActive
                ? rvmPipeline.peekMaskTexture(sel.slotA.ptsUs, outputGeneration, syncPlaying)
                : 0;
            float nextMix = rvmVisualActive ? rvmPipeline.currentMixWeight() : 0f;
            boolean rvmVisualChanged = nextMaskTex != lastRvmPresentedMaskTex
                || Math.abs(nextMix - lastRvmPresentedMix) > 0.002f;
            boolean fading = rvmPipeline != null && (rvmPipeline.state() == NativeRvmPipeline.STATE_EXITING || rvmPipeline.isFadeAnimating());
            activeVfiSynthesizedTex = 0;
            activeVfiKeyframeSlot = sel.slotA;
            activeVfiDisplayMediaMs = sel.displayMediaMs;
            if (!fading && !rvmVisualChanged && canSkipRedundantSwap && prevKey == sel.slotA && prevSeq == sel.slotA.seq) {
                scheduleVfiVsync();
                return;
            }
            boolean needLight = (lastVfiLightSeq != active.frameSeq);
            if (needLight) lastVfiLightSeq = active.frameSeq;
            if (drawActiveResult(needLight)) {
                lastRvmPresentedSlotSeq = sel.slotA.seq;
                lastRvmPresentedMaskTex = nextMaskTex;
                lastRvmPresentedMix = nextMix;
                vfiHasPresentedFrame = true;
            }
            scheduleVfiVsync();
            return;
        }

        if (!isVfiRingRoutingActive()) return;
        boolean depthActive = active.layout == 0 && depthPipeline != null && depthPipeline.isActiveOrExiting();
        long extraDelayNs = depthActive ? syncDelayNs : 0L;
        current(idle);
        VfiFrameRing.Selection sel = vfiRing.selectForDisplay(refNs, vsyncPeriodNs, vfiPlaybackSpeed, extraDelayNs, syncPlaying);
        if (sel == null || sel.slotA == null) {
            scheduleVfiVsync();
            return;
        }
        if (Math.abs(sel.audioLeadMs - appliedVfiAudioDelayMs) >= 4 || lastGlobalAudioSyncDelayMs != appliedVfiAudioDelayMs) {
            appliedVfiAudioDelayMs = sel.audioLeadMs;
            applyGlobalAudioSyncDelayMs(appliedVfiAudioDelayMs);
        }

        VfiFrameRing.Slot prevKey = activeVfiKeyframeSlot;
        int prevSynthTex = activeVfiSynthesizedTex;

        if (!sel.interpolate && !depthActive && canSkipRedundantSwap && prevSynthTex == 0 && prevKey == sel.slotA) {
            vfiRing.recordSkippedCadenceVsync(vsyncDeltaNs, vsyncPeriodNs);
            scheduleVfiVsync();
            return;
        }

        long workStartNs = System.nanoTime();
        activeVfiDisplayMediaMs = sel.displayMediaMs;
        if (sel.interpolate && sel.slotB != null && enhancePipeline != null) {
            int effectiveFlatW = (canUseFlatMonoHalf(0, active, false) && flatWidth >= 4) ? (flatWidth / 2) : flatWidth;
            boolean highPixelTarget = (long) effectiveFlatW * flatHeight > 6_000_000L;
            float fusedRcas = (chromaMode == 0 && highPixelTarget && enhancePipeline.srMode() > 0) ? enhancePipeline.srStrength() : 0f;
            boolean ok = enhancePipeline.synthesizeVfiFrame(
                sel.slotA, sel.slotB,
                active.width, active.height, active.layout, outputGeneration,
                sel.phase, false, fusedRcas
            );
            vfiRing.markSlotSampledByGpu(sel.slotA);
            vfiRing.markSlotSampledByGpu(sel.slotB);
            if (ok) {
                activeVfiSynthesizedTex = enhancePipeline.vfiRgbTexture();
                activeVfiKeyframeSlot = sel.slotA;
            } else {
                VfiFrameRing.Slot chosen = sel.phase < 0.5f ? sel.slotA : sel.slotB;
                if (!depthActive && canSkipRedundantSwap && prevSynthTex == 0 && prevKey == chosen) {
                    vfiRing.recordSkippedCadenceVsync(vsyncDeltaNs, vsyncPeriodNs);
                    scheduleVfiVsync();
                    return;
                }
                activeVfiKeyframeSlot = chosen;
                activeVfiSynthesizedTex = (depthActive && enhancePipeline.bakeVfiKeyframeRgb(chosen, active.width, active.height, active.layout))
                    ? enhancePipeline.vfiRgbTexture()
                    : 0;
            }
        } else {
            activeVfiKeyframeSlot = sel.slotA;
            activeVfiSynthesizedTex = (depthActive && enhancePipeline != null
                    && enhancePipeline.bakeVfiKeyframeRgb(sel.slotA, active.width, active.height, active.layout))
                ? enhancePipeline.vfiRgbTexture()
                : 0;
            if (depthActive) vfiRing.markSlotSampledByGpu(sel.slotA);
        }
        long vfiWorkNs = System.nanoTime() - workStartNs;
        boolean needLight = (lastVfiLightSeq != active.frameSeq);
        if (needLight) lastVfiLightSeq = active.frameSeq;
        drawActive(needLight);
        vfiHasPresentedFrame = true;
        vfiRing.recordRenderTelemetry(
            vfiWorkNs, vsyncDeltaNs, vsyncPeriodNs,
            enhancePipeline != null && enhancePipeline.isVfiHolding(),
            enhancePipeline != null ? enhancePipeline.lastClashRatio() : 0f,
            depthActive ? "oes-zipdepth" : "oes-zero-copy"
        );
        if (vfiRing.effectiveMode() == VfiFrameRing.MODE_OFF) {
            syncVfiSurfaceRoute();
            return;
        }
        scheduleVfiVsync();
    }

    private static boolean canSupportHeldFrameSize(int w, int h) {
        if (w < 64 || h < 64) return false;
        int uvW = (w + 1) / 2;
        int uvH = (h + 1) / 2;
        long frameBytes = (long) w * h + 2L * uvW * uvH;
        return (HeldFrames.MAX_BYTES / Math.max(1L, frameBytes)) >= HeldFrames.MIN_SLOTS;
    }

    /** ES3 held-frame queue storing Y (R8) + half-res CbCr (RG8) for frame-exact 3D display. */
    private final class HeldFrames {
        static final int FREE = 0;
        static final int QUEUED = 1;
        static final int DISPLAYED = 2;

        static final long MAX_BYTES = 260L * 1024L * 1024L;
        static final int MIN_SLOTS = 8;
        static final int MAX_SLOTS = 14;

        private static final String HELD_QUAD_VS =
            "attribute vec2 aPosition;\n" +
            "varying vec2 vUv;\n" +
            "void main() {\n" +
            "    gl_Position = vec4(aPosition, 0.0, 1.0);\n" +
            "    vUv = aPosition * 0.5 + 0.5;\n" +
            "}\n";
        private static final String COPY_Y_FS =
            "#extension GL_OES_EGL_image_external : require\n" +
            "precision highp float;\n" +
            "uniform samplerExternalOES uOesTex;\n" +
            "uniform mat4 uTransform;\n" +
            "varying vec2 vUv;\n" +
            "// COLOR_TRANSFER\n" +
            "void main() {\n" +
            "    vec2 oesUv = (uTransform * vec4(vUv.x, 1.0 - vUv.y, 0.0, 1.0)).xy;\n" +
            "    vec3 rgb = toSdr(texture2D(uOesTex, oesUv).rgb);\n" +
            "    float y = dot(rgb, vec3(0.2126, 0.7152, 0.0722));\n" +
            "    gl_FragColor = vec4(y, 0.0, 0.0, 1.0);\n" +
            "}\n";
        private static final String COPY_UV_FS =
            "#extension GL_OES_EGL_image_external : require\n" +
            "precision highp float;\n" +
            "uniform samplerExternalOES uOesTex;\n" +
            "uniform mat4 uTransform;\n" +
            "varying vec2 vUv;\n" +
            "// COLOR_TRANSFER\n" +
            "void main() {\n" +
            "    // Half-res UV texel centers sit exactly between 2x2 source pixels; hardware GL_LINEAR\n" +
            "    // averages all 4 source texels in 1 tap (4x fewer OES fetches, mathematically identical).\n" +
            "    vec2 oesUv = (uTransform * vec4(vUv.x, 1.0 - vUv.y, 0.0, 1.0)).xy;\n" +
            "    vec3 rgb = toSdr(texture2D(uOesTex, oesUv).rgb);\n" +
            "    float y = dot(rgb, vec3(0.2126, 0.7152, 0.0722));\n" +
            "    float cb = (rgb.b - y) * (1.0 / 1.8556) + 0.5;\n" +
            "    float cr = (rgb.r - y) * (1.0 / 1.5748) + 0.5;\n" +
            "    gl_FragColor = vec4(clamp(cb, 0.0, 1.0), clamp(cr, 0.0, 1.0), 0.0, 1.0);\n" +
            "}\n";

        final class Slot {
            int yTex, yFbo;
            int uvTex, uvFbo;
            long seq = -1L;
            long mediaMs = -1L;
            long displayAtNs;
            int state = FREE;
        }

        Slot[] slots = new Slot[0];
        int count;
        int width, height, uvWidth, uvHeight;
        private int copyYProg, copyYPos, copyYOes, copyYTransform, copyYHdr;
        private int copyUvProg, copyUvPos, copyUvOes, copyUvTransform, copyUvHdr;
        private final int[] lookupPair = new int[2];

        private void ensurePrograms() {
            if (copyYProg != 0 && copyUvProg != 0) return;
            copyYProg = link(HELD_QUAD_VS, COPY_Y_FS.replace("// COLOR_TRANSFER", hdrSource));
            copyYHdr = glGetUniformLocation(copyYProg, "uHdrTransfer");
            copyYPos = glGetAttribLocation(copyYProg, "aPosition");
            copyYOes = glGetUniformLocation(copyYProg, "uOesTex");
            copyYTransform = glGetUniformLocation(copyYProg, "uTransform");

            copyUvProg = link(HELD_QUAD_VS, COPY_UV_FS.replace("// COLOR_TRANSFER", hdrSource));
            copyUvHdr = glGetUniformLocation(copyUvProg, "uHdrTransfer");
            copyUvPos = glGetAttribLocation(copyUvProg, "aPosition");
            copyUvOes = glGetUniformLocation(copyUvProg, "uOesTex");
            copyUvTransform = glGetUniformLocation(copyUvProg, "uTransform");
        }

        private int link(String vsSrc, String fsSrc) {
            int vs = 0;
            int fs = 0;
            try {
                vs = shader(GL_VERTEX_SHADER, vsSrc);
                fs = shader(GL_FRAGMENT_SHADER, fsSrc);
                int p = glCreateProgram();
                glAttachShader(p, vs);
                glAttachShader(p, fs);
                glLinkProgram(p);
                int[] ok = new int[1];
                glGetProgramiv(p, GL_LINK_STATUS, ok, 0);
                if (ok[0] == 0) {
                    String log = glGetProgramInfoLog(p);
                    glDeleteProgram(p);
                    throw new IllegalStateException("HeldFrames shader link failed: " + log);
                }
                return p;
            } finally {
                if (vs != 0) glDeleteShader(vs);
                if (fs != 0) glDeleteShader(fs);
            }
        }

        boolean canSupport(int w, int h) {
            return canSupportHeldFrameSize(w, h);
        }

        void ensure(int w, int h) {
            if (w < 64 || h < 64) throw new IllegalStateException("Invalid held video size: " + w + "x" + h);
            if (count >= MIN_SLOTS && width == w && height == h) return;
            release();
            if (!isEs3) throw new IllegalStateException("GLES 3.0 required for frame sync");
            ensurePrograms();

            int uvW = (w + 1) / 2;
            int uvH = (h + 1) / 2;
            long frameBytes = (long) w * h + 2L * uvW * uvH;
            int n = (int) Math.min(MAX_SLOTS, MAX_BYTES / Math.max(1L, frameBytes));
            if (n < MIN_SLOTS) {
                throw new IllegalStateException("video too large for frame sync: " + w + "x" + h);
            }

            while (glGetError() != GL_NO_ERROR) {}
            Slot[] next = new Slot[n];
            int allocated = 0;
            try {
                for (int i = 0; i < n; i++) {
                    Slot s = new Slot();
                    next[i] = s;
                    allocated = i + 1;
                    int[] texIds = new int[2];
                    int[] fboIds = new int[2];
                    glGenTextures(2, texIds, 0);
                    glGenFramebuffers(2, fboIds, 0);
                    s.yTex = texIds[0];
                    s.uvTex = texIds[1];
                    s.yFbo = fboIds[0];
                    s.uvFbo = fboIds[1];

                    glBindTexture(GL_TEXTURE_2D, s.yTex);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
                    glTexImage2D(GL_TEXTURE_2D, 0, GLES30.GL_R8, w, h, 0, GLES30.GL_RED, GL_UNSIGNED_BYTE, null);
                    glBindFramebuffer(GL_FRAMEBUFFER, s.yFbo);
                    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, s.yTex, 0);
                    if (i == 0) {
                        int stY = glCheckFramebufferStatus(GL_FRAMEBUFFER);
                        if (stY != GL_FRAMEBUFFER_COMPLETE) {
                            throw new IllegalStateException("Y FBO incomplete: 0x" + Integer.toHexString(stY));
                        }
                    }

                    glBindTexture(GL_TEXTURE_2D, s.uvTex);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
                    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
                    glTexImage2D(GL_TEXTURE_2D, 0, GLES30.GL_RG8, uvW, uvH, 0, GLES30.GL_RG, GL_UNSIGNED_BYTE, null);
                    glBindFramebuffer(GL_FRAMEBUFFER, s.uvFbo);
                    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, s.uvTex, 0);
                    if (i == 0) {
                        int stUv = glCheckFramebufferStatus(GL_FRAMEBUFFER);
                        if (stUv != GL_FRAMEBUFFER_COMPLETE) {
                            throw new IllegalStateException("UV FBO incomplete: 0x" + Integer.toHexString(stUv));
                        }
                    }
                }
                int err = glGetError();
                if (err != GL_NO_ERROR) {
                    throw new IllegalStateException("GL error allocating HeldFrames (" + n + " slots " + w + "x" + h + "): 0x" + Integer.toHexString(err));
                }
            } catch (RuntimeException e) {
                glBindFramebuffer(GL_FRAMEBUFFER, 0);
                glBindTexture(GL_TEXTURE_2D, 0);
                slots = next;
                count = allocated;
                release();
                throw e;
            }
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            glBindTexture(GL_TEXTURE_2D, 0);
            slots = next;
            count = n;
            width = w;
            height = h;
            uvWidth = uvW;
            uvHeight = uvH;
        }

        void copyFromOes(Slot s, Input input) {
            glBindFramebuffer(GL_FRAMEBUFFER, s.yFbo);
            glViewport(0, 0, width, height);
            glUseProgram(copyYProg);
            glUniform1f(copyYHdr, input.hdrTransfer);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, input.texture);
            glVertexAttribPointer(copyYPos, 2, GL_FLOAT, false, 0, quad);
            glEnableVertexAttribArray(copyYPos);
            glUniform1i(copyYOes, 0);
            glUniformMatrix4fv(copyYTransform, 1, false, input.matrix, 0);
            glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

            glBindFramebuffer(GL_FRAMEBUFFER, s.uvFbo);
            glViewport(0, 0, uvWidth, uvHeight);
            glUseProgram(copyUvProg);
            glUniform1f(copyUvHdr, input.hdrTransfer);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, input.texture);
            glVertexAttribPointer(copyUvPos, 2, GL_FLOAT, false, 0, quad);
            glEnableVertexAttribArray(copyUvPos);
            glUniform1i(copyUvOes, 0);
            glUniformMatrix4fv(copyUvTransform, 1, false, input.matrix, 0);
            glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

            glBindFramebuffer(GL_FRAMEBUFFER, 0);
        }

        int snapshotFromOes(Input input) {
            int idx = displayedSlot >= 0 && displayedSlot < count ? displayedSlot : acquireFreeSlot();
            if (idx < 0) return -1;
            copyFromOes(slots[idx], input);
            Slot s = slots[idx];
            s.seq = input.frameSeq;
            s.mediaMs = input.frameMs;
            s.displayAtNs = System.nanoTime();
            s.state = DISPLAYED;
            return idx;
        }

        int acquireFreeSlot() {
            for (int i = 0; i < count; i++) {
                if (slots[i].state == FREE) return i;
            }
            return -1;
        }

        int oldestQueuedSlot() {
            int best = -1;
            long bestAt = Long.MAX_VALUE;
            for (int i = 0; i < count; i++) {
                Slot s = slots[i];
                if (s.state == QUEUED) {
                    if (s.displayAtNs < bestAt || (s.displayAtNs == bestAt && (best < 0 || s.seq < slots[best].seq))) {
                        bestAt = s.displayAtNs;
                        best = i;
                    }
                }
            }
            return best;
        }

        boolean hasQueued() {
            for (int i = 0; i < count; i++) {
                if (slots[i].state == QUEUED) return true;
            }
            return false;
        }

        int queuedCount() {
            int q = 0;
            for (int i = 0; i < count; i++) {
                if (slots[i].state == QUEUED) q++;
            }
            return q;
        }

        void flushQueued() {
            for (int i = 0; i < count; i++) {
                Slot s = slots[i];
                if (s.state == QUEUED) {
                    s.state = FREE;
                    s.seq = -1L;
                    s.mediaMs = -1L;
                    s.displayAtNs = 0L;
                }
            }
        }

        void flushAll() {
            for (int i = 0; i < count; i++) {
                Slot s = slots[i];
                s.state = FREE;
                s.seq = -1L;
                s.mediaMs = -1L;
                s.displayAtNs = 0L;
            }
        }

        void shiftQueuedDisplayTimes(long deltaNs) {
            if (deltaNs <= 0L) return;
            for (int i = 0; i < count; i++) {
                Slot s = slots[i];
                if (s.state == QUEUED) s.displayAtNs += deltaNs;
            }
        }

        int[] texturesForSeq(long seq) {
            for (int i = 0; i < count; i++) {
                Slot s = slots[i];
                if (s.state != FREE && s.seq == seq && s.yTex != 0 && s.uvTex != 0) {
                    lookupPair[0] = s.yTex;
                    lookupPair[1] = s.uvTex;
                    return lookupPair;
                }
            }
            return null;
        }

        void release() {
            for (int i = 0; i < count; i++) {
                Slot s = slots[i];
                if (s == null) continue;
                if (s.yFbo != 0) { glDeleteFramebuffers(1, new int[]{s.yFbo}, 0); s.yFbo = 0; }
                if (s.uvFbo != 0) { glDeleteFramebuffers(1, new int[]{s.uvFbo}, 0); s.uvFbo = 0; }
                if (s.yTex != 0) { glDeleteTextures(1, new int[]{s.yTex}, 0); s.yTex = 0; }
                if (s.uvTex != 0) { glDeleteTextures(1, new int[]{s.uvTex}, 0); s.uvTex = 0; }
                s.state = FREE;
                s.seq = -1L;
                s.mediaMs = -1L;
                s.displayAtNs = 0L;
            }
            slots = new Slot[0];
            count = 0;
            width = 0;
            height = 0;
            uvWidth = 0;
            uvHeight = 0;
        }

        void releasePrograms() {
            release();
            if (copyYProg != 0) { glDeleteProgram(copyYProg); copyYProg = 0; }
            if (copyUvProg != 0) { glDeleteProgram(copyUvProg); copyUvProg = 0; }
        }
    }
}
