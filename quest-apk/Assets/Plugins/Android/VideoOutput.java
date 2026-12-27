package com.abplayer.xr;

import android.content.Context;
import android.graphics.SurfaceTexture;
import android.hardware.display.DisplayManager;
import android.opengl.*;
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
        default void picoSurfaceState(int layerId, int state) {}
        default void swapVideoSurface(Input input, Surface surface, boolean mono2Stereo) {}
        void inputReady(Input input, Surface surface);
        void prepared(Input input);
        void presented(Input input, boolean pano, long mediaMs, boolean switched);
        void presentedUnityRgb(Input input, long mediaMs, boolean switched);
        void depthStateChanged(Input owner, String state, String backend, String profile, String detail);
        void flatStereoPackingReady(int epoch);
        void failed(Input input, String reason);
    }
    static final class Input {
        final String track, content, session;
        volatile long requestedMs;
        volatile int layout, width, height;
        volatile float pixelRatio = 1;
        volatile float frameRate;
        volatile int colorSpace = -1;
        volatile int decoderDrops;
        int sourceTransfer = -1, codecTransfer = -1;
        volatile String decoderName = "pending";
        int hdrTransfer, dataSpace;
        boolean reducedPicoRgb;
        long statsStartNs, statsSwapNs, statsMaxSwapNs, statsLastSeq;
        int statsFrames, statsUnique, statsLayer;

        void updateTransfer() {
            // Prefer the transfer of the exact buffer just latched. A decoder
            // which honored KEY_COLOR_TRANSFER_REQUEST has already mapped it.
            int transfer = codecTransfer > 0 ? codecTransfer : sourceTransfer;
            if (android.os.Build.VERSION.SDK_INT >= 33) {
                dataSpace = decoder.getDataSpace();
                int actual = android.hardware.DataSpace.getTransfer(dataSpace);
                if (actual != android.hardware.DataSpace.TRANSFER_UNSPECIFIED) {
                    transfer = actual == android.hardware.DataSpace.TRANSFER_ST2084 ?
                            android.media.MediaFormat.COLOR_TRANSFER_ST2084 :
                            actual == android.hardware.DataSpace.TRANSFER_HLG ?
                            android.media.MediaFormat.COLOR_TRANSFER_HLG :
                            android.media.MediaFormat.COLOR_TRANSFER_SDR_VIDEO;
                }
            }
            hdrTransfer = transfer == android.media.MediaFormat.COLOR_TRANSFER_ST2084 ? 1 :
                    transfer == android.media.MediaFormat.COLOR_TRANSFER_HLG ? 2 : 0;
        }

        void recordSwap(int layer, int packing, int w, int h, boolean spherical, long nowNs, long swapNs, long drawnSeq) {
            if (statsStartNs == 0 || statsLayer != layer) {
                statsStartNs = nowNs;
                statsLayer = layer;
                statsUnique = statsFrames = 0;
                statsSwapNs = statsMaxSwapNs = 0;
            }
            statsFrames++;
            if (drawnSeq != statsLastSeq) { statsUnique++; statsLastSeq = drawnSeq; }
            statsSwapNs += swapNs;
            statsMaxSwapNs = Math.max(statsMaxSwapNs, swapNs);
            long elapsed = nowNs - statsStartNs;
            if (elapsed < 3_000_000_000L) return;
            Log.i("PicoVideo", String.format(java.util.Locale.ROOT,
                    "id=%d route=%s decoder=%s source=%dx%d layout=%d output=%dx%d packing=%d " +
                    "sourceTransfer=%d codecTransfer=%d dataSpace=%08x shader=%s swapHz=%.1f sourceHz=%.1f swapMs=%.2f maxMs=%.2f decoderDrops=%d",
                    layer, layer < 0 ? "scene" : layer == 0 ? "vulkan" : spherical ? "pano" : "flat", decoderName, width, height, layout,
                    w, h, packing, sourceTransfer, codecTransfer, dataSpace, hdrTransfer == 1 ? "PQ" : hdrTransfer == 2 ? "HLG" : "SDR",
                    statsFrames * 1e9 / elapsed, statsUnique * 1e9 / elapsed, statsSwapNs * 1e-6 / statsFrames,
                    statsMaxSwapNs * 1e-6, decoderDrops));
            statsStartNs = 0;
        }
        private final ArrayDeque<long[]> times = new ArrayDeque<>();
        int texture;
        private SurfaceTexture decoder;
        private Surface surface;
        final float[] matrix = new float[16];
        volatile long frameMs = -1;
        volatile long frameSeq = 0;
        volatile long picoFlatSeq = -1;
        long picoLightSeq = -1; // GL thread only
        volatile long frameReleaseNs = 0L;
        volatile boolean live = true;
        private boolean ready;
        private boolean awaitingSeekFrame;
        private boolean playerBuffering;
        private long seekBaselineSeq = -1L;
        private long seekTargetMs = -1L;
        private long seekStartedNs = 0L;
        private long seekReadyNs = 0L;

        Input(String track, String content, String session, long position, int layout) {
            this.track = track;
            this.content = content;
            this.session = session;
            requestedMs = position;
            this.layout = layout;
        }
        String tag(String value) { return track + '\u001f' + content + '\u001f' + session + '\u001f' + value; }
        // Codec metadata may arrive ahead of the image. Keep both transfer tags with the PTS.
        synchronized void metadata(long releaseNs, long ptsUs, int source, int output) {
            if (times.size() == 32) times.removeFirst();
            times.addLast(new long[] {releaseNs, ptsUs / 1000, source, output});
        }
        synchronized void retargetRequestedMs(long positionMs) {
            requestedMs = Math.max(0L, positionMs);
            times.clear();
        }
        synchronized void beginSeek(long targetMs) {
            awaitingSeekFrame = true;
            seekBaselineSeq = frameSeq;
            seekTargetMs = targetMs >= 0L ? targetMs : -1L;
            seekStartedNs = System.nanoTime();
            seekReadyNs = 0L;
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
            // MediaCodec timestamps a timed surface release in nanoseconds. Some
            // codecs use media PTS for the immediate first (possibly paused) frame.
            long[] nearest = null;
            long error = Long.MAX_VALUE;
            for (long[] t : times) {
                long d = Math.min(Math.abs(timestamp-t[0]), Math.abs(timestamp-t[1]*1000000));
                if (d < error) { nearest = t; error = d; }
            }
            if (nearest == null || error > 50000000 && times.size() != 1) return -1;
            while (times.removeFirst() != nearest) { /* earlier codec frames were superseded */ }
            long now = System.nanoTime();
            long relNs = nearest[0];
            frameReleaseNs = (relNs > 0L && Math.abs(now - relNs) <= 1_000_000_000L) ? relNs : now;
            sourceTransfer = (int) nearest[2];
            codecTransfer = (int) nearest[3];
            return nearest[1];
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
    private PicoMono2StereoPipeline mono2Stereo;
    private boolean mono2StereoWantFallback;
    private float pendingMonoFallbackStrength = NativeDepthPipeline.DEFAULT_STRENGTH;
    private float pendingMonoFallbackConvergence = NativeDepthPipeline.DEFAULT_CONVERGENCE;
    private float mono2StereoConvergence = NativeDepthPipeline.DEFAULT_CONVERGENCE;
    // Index 0 = quad, 1 = equirect. Unity reserves the ID before posting to
    // Android main. Only GL acquires/releases the native window. Never wait for
    // either thread or call EGL while holding the reservation lock.
    private final Object picoLock = new Object();
    private final int[] picoRequested = new int[2], picoRetiring = new int[2];
    private final int[] picoLayer = new int[2], picoPacking = new int[2];
    private final Surface[] picoSurfaces = new Surface[2];
    private boolean picoMode, picoMeshOutput, picoSceneVideo, picoFlatFlipY;
    private int picoDepthSharpness = NativeDepthPipeline.PICO_SHARPNESS_SOFT;
    private int sceneRetries;
    // A paused film has no next decoder frame to recover a busy import slot.
    // Retry the held frame until it has actually reached the Vulkan queue.
    private final Runnable retryScene = new Runnable() {
        @Override public void run() {
            if (panoMode || active == null || !active.live || active.frameMs < 0) return;
            drawActive();
            if (--sceneRetries > 0) gl.postDelayed(this, 70);
        }
    };
    private int picoMaxTexture;
    private int picoPanoramaVersion;
    // The last flat lighting export can still own the only AHB publication slot
    // when paused. Re-submit the held decoder image until the first panorama arrives.
    private final Runnable retryPanorama = new Runnable() {
        @Override public void run() {
            if (picoPanoramaVersion == 0) return;
            drawActive();
            gl.postDelayed(this, 100);
        }
    };
    private NativeVideoEnhancePipeline enhancePipeline;
    private String hdrSource;
    private String flatVertexSource, flatFragSource;

    private static final class FlatProgram {
        final int id;
        final int[] uniform = new int[NAMES.length];
        final int position, targetY, blur, hdr, alphaA, alphaB, monoHalf;
        final int srMode, srStrength, srLuma, saturation;

        FlatProgram(int id) {
            this.id = id;
            for (int i = 0; i < NAMES.length; i++) uniform[i] = glGetUniformLocation(id, NAMES[i]);
            position = glGetAttribLocation(id, "aPosition");
            targetY = glGetUniformLocation(id, "uTargetY");
            blur = glGetUniformLocation(id, "uBlurStrength");
            hdr = glGetUniformLocation(id, "uHdrTransfer");
            alphaA = glGetUniformLocation(id, "uAlphaA");
            alphaB = glGetUniformLocation(id, "uAlphaB");
            monoHalf = glGetUniformLocation(id, "uMonoHalf");
            srMode = glGetUniformLocation(id, "uSrMode");
            srStrength = glGetUniformLocation(id, "uSrStrength");
            srLuma = glGetUniformLocation(id, "uSrLumaTex");
            saturation = glGetUniformLocation(id, "uSaturation");
        }
    }

    private FlatProgram mainProgram, fastFlatProgram, sgsrProgram;
    private boolean sgsrProgramAttempted;

    void enablePicoMode() {
        gl.post(() -> picoMode = true);
    }
    private static final String[] NAMES = {"uTexture","uAspectRatio","uCornerRNorm","uFeatherWidth","uCrop","uLayout",
        "uTexel","uTransform","uTransition","uOutput","uImmersive","uSliderValue","uPreviewMode","uPreviewHorizontalFov","uFlatten","uFxOriginOffset","uPanoDisparity","uPanoZoom","uRelightBlend",
        "uWarpMapTex","uCutGuardTex","uOnDevice3D","uDepthMix","uWarpScale","uWarpBias","uWarpTexSize",
        "uHeldFrame","uHeldY","uHeldUV","uSyncPulse","uSyncWave","uOutwardPad","uSharedMono","uPicoPanoWrap","uRoomTransmission",
        "uLightFootprint"};
    private int program;
    private Input active, candidate, pendingPicoSwitch;
    // eglSwapBuffers only queues an image. A dropped fence or a busy Vulkan
    // import must not lose the one switch acknowledgement for the spare slot.
    // Keep retrying a held image briefly as both decoders can be paused.
    private void retryPicoSwitch(Input input, int attempts) {
        gl.postDelayed(() -> {
            if (input != pendingPicoSwitch || input != active || !input.live) return;
            drawActive();
            if (attempts > 1) retryPicoSwitch(input, attempts - 1);
        }, 100);
    }
    private boolean acknowledgePicoSwitch(Input input) {
        if (pendingPicoSwitch != input) return false;
        pendingPicoSwitch = null;
        return true;
    }
    private Input depthOwner;
    private boolean panoMode, flatEnabled, unityRgbEnabled, unityRgbHighRes;
    private boolean flatMonoHalfAllowed, flatLastDrawnMonoHalf;
    private int pendingStereoPackingEpoch = -1;
    private int unityRgbMaxW = 1280, unityRgbMaxH = 720;
    private int outputGeneration = 1;
    private int projection;
    private float corner=.08f, feather=.084f, crop=.015f, panoDisparity=0f, panoZoom=1.0f, immersive, slider=.61146724f, relightBlend=0f, outwardPad=0f, blur, screenAspect;
    private float roomTransmission=1f;
    private float pictureSaturation = 1.0f;
    private long transitionStart, transitionNs, requestedTransitionNs;
    private boolean unfolding;
    private float nativeEyeFlatten;
    private long foldingStart;
    private boolean forceCommitPending;
    private long lastPresentNs;
    private long lastDecoderFrameNs;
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
    private boolean picoDepthPrecompileScheduled;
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
    private void schedulePicoDepthPrecompile() {
        if (picoDepthPrecompileScheduled) return;
        picoDepthPrecompileScheduled = true;
        // Let the first catalog frames settle. Skip a fast start or a retired layer.
        gl.postDelayed(() -> {
            if (active != null || candidate != null || panoMode || picoPanoramaVersion != 0 ||
                picoLayer[0] <= 0 || requestedPicoSurface(false) != picoLayer[0] || depthPipeline == null) return;
            if (depthPipeline.precompilePicoLandscape()) scheduleIdle3DRelease();
        }, 2000L);
    }
    // Captured only while a frame is actually queued to the compositor.
    interface PresentedFrameListener {
        void onFrame(Input input, int width, int height, boolean switched, boolean sourcePacked);
    }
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
        if (ok[0] == 0) throw new IllegalStateException(glGetShaderInfoLog(id));
        return id;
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
        if (picoMode) {
            int[] viewport = new int[2];
            glGetIntegerv(GL_MAX_VIEWPORT_DIMS, viewport, 0);
            glGetIntegerv(GL_MAX_TEXTURE_SIZE, result, 0);
            picoMaxTexture = Math.min(result[0], Math.min(viewport[0], viewport[1]));
        }
        StringBuilder source = new StringBuilder();
        try (BufferedReader reader = new BufferedReader(new InputStreamReader(context.getAssets().open("abplayer/FlatVideo.frag"), "UTF-8"))) {
            for (String line; (line=reader.readLine())!=null;) source.append(line).append('\n');
        }
        flatVertexSource =
            "attribute vec2 aPosition; varying vec2 vTexCoord; uniform float uTargetY;" +
            "void main(){gl_Position=vec4(aPosition,0.,1.); vTexCoord=vec2(aPosition.x,-aPosition.y*uTargetY)*0.5+0.5;}";
        flatFragSource = source.toString();
        // Share one transfer function between the flat shader, held Y/UV copies and depth input.
        hdrSource = flatFragSource.substring(flatFragSource.indexOf("// BEGIN_HDR_TO_SDR"), flatFragSource.indexOf("// END_HDR_TO_SDR"));
        mainProgram = linkFlatProgram(flatFragSource);
        program = mainProgram.id;
        try {
            fastFlatProgram = linkFlatProgram(injectDefine(flatFragSource, "#define ABPLAYER_FAST_FLAT"));
        } catch (RuntimeException e) {
            Log.w("VideoOutput", "Fast flat shader compilation failed, using main shader", e);
            fastFlatProgram = null;
        }
        depthPipeline = new NativeDepthPipeline(context, isEs3, quad, (state, backend, profile, detail) ->
            events.depthStateChanged(depthOwner, state, backend, profile, detail), depthWakeupBridge);
        depthPipeline.hdrSource = hdrSource;
        depthPipeline.setPicoDepthSharpness(picoDepthSharpness);
        enhancePipeline = new NativeVideoEnhancePipeline(isEs3, quad, hdrSource);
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
    private static String injectDefine(String source, String defineLine) {
        int nl = source.indexOf('\n');
        if (nl >= 0 && source.startsWith("#extension")) {
            return source.substring(0, nl + 1) + defineLine + "\n" + source.substring(nl + 1);
        }
        return defineLine + "\n" + source;
    }

    private FlatProgram linkFlatProgram(String fragSource) {
        int vertex = shader(GL_VERTEX_SHADER, flatVertexSource);
        int fragment = shader(GL_FRAGMENT_SHADER, fragSource);
        int linked = glCreateProgram();
        glAttachShader(linked, vertex);
        glAttachShader(linked, fragment);
        glLinkProgram(linked);
        glDeleteShader(vertex);
        glDeleteShader(fragment);
        int[] ok = new int[1];
        glGetProgramiv(linked, GL_LINK_STATUS, ok, 0);
        if (ok[0] == 0) {
            String log = glGetProgramInfoLog(linked);
            glDeleteProgram(linked);
            throw new IllegalStateException(log);
        }
        return new FlatProgram(linked);
    }

    private FlatProgram ensureSgsrProgram() {
        if (sgsrProgram != null) return sgsrProgram;
        if (!sgsrProgramAttempted && flatFragSource != null) {
            sgsrProgramAttempted = true;
            try {
                sgsrProgram = linkFlatProgram(injectDefine(flatFragSource, "#define ABPLAYER_ENABLE_INLINE_SGSR"));
            } catch (RuntimeException e) {
                Log.w("VideoOutput", "Inline SGSR shader compilation failed, falling back to main shader", e);
                sgsrProgram = null;
            }
        }
        return sgsrProgram != null ? sgsrProgram : mainProgram;
    }

    private void refreshDisplayTiming() {
        float hz = 90f;
        try {
            DisplayManager dm = (DisplayManager) context.getSystemService(Context.DISPLAY_SERVICE);
            Display disp = dm != null ? dm.getDisplay(Display.DEFAULT_DISPLAY) : null;
            if (disp != null) {
                float r = disp.getRefreshRate();
                if (Float.isFinite(r) && r >= 55f && r <= 145f) hz = r;
            }
        } catch (RuntimeException ignored) {}
        displayRefreshHz = hz;
        vsyncPeriodNs = Math.max(6_000_000L, Math.round(1_000_000_000.0 / hz));
        // Exact integer multiple of display VSync period near ~122 ms (e.g. 11 ticks = 122.22 ms @ 90 Hz).
        int ticks = Math.max(4, (int) Math.round((DEFAULT_SYNC_DELAY_MS * 0.001) * hz));
        syncDelayNs = ticks * vsyncPeriodNs;
        syncDelayMs = (int) Math.round(syncDelayNs / 1_000_000.0);
        if (syncActive) {
            SpatialAudio.setSyncDelayMs(syncDelayMs + (choreographer != null ? (int) VSYNC_GPU_PHASE_OFFSET_MS : 0));
        }
    }

    /** Called when OpenXR display refresh rate changes (e.g. Cinema Match or thermal throttling). */
    void refreshDisplayTimingAsync() {
        gl.post(() -> {
            if (program == 0) return;
            refreshDisplayTiming();
            lastVsyncCallbackNs = 0L;
            vsyncIntervalSumNs = 0L;
            vsyncIntervalSamples = 0;
            vsyncRateLogged = false;
        });
    }

    void setVideoEnhanceConfig(int srMode, float srStrength) {
        gl.post(() -> {
            try {
                initialize();
                current(idle);
                if (enhancePipeline == null) return;
                enhancePipeline.configure(srMode, srStrength);
                if (active != null && active.live && active.frameMs >= 0) {
                    drawActive(false);
                }
            } catch (Exception e) {
                Log.w("VideoOutput", "setVideoEnhanceConfig failed", e);
            }
        });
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
        try {
            current(result);
            eglSwapInterval(display,0);
            return result;
        } catch (RuntimeException failure) {
            eglDestroySurface(display, result);
            throw failure;
        }
    }
    private void dropWindow(EGLSurface surface) {
        if (surface != EGL_NO_SURFACE) { current(idle); eglDestroySurface(display,surface); }
    }
    private int dimension(EGLSurface surface, int attr) {
        int[] result = new int[1];
        check(eglQuerySurface(display,surface,attr,result,0),"window size");
        return result[0];
    }
    void reservePicoSurface(int id, boolean spherical) {
        synchronized (picoLock) { picoRequested[spherical ? 1 : 0] = id; }
    }
    int requestedPicoSurface(boolean spherical) {
        synchronized (picoLock) { return picoRequested[spherical ? 1 : 0]; }
    }
    boolean retirePicoSurface(int id, boolean spherical) {
        if (id <= 0) return true;
        int index = spherical ? 1 : 0;
        synchronized (picoLock) {
            if (picoRequested[index] == id) picoRequested[index] = 0;
            // A queued bind can no longer acquire this ID. A previously completed
            // retirement must never detach a replacement window.
            if (picoLayer[index] != id) return true;
            if (picoRetiring[index] == id) return false;
            picoRetiring[index] = id;
        }
        gl.post(() -> {
            try {
                if (picoLayer[index] == id) releaseWindow(index);
            } catch (RuntimeException e) {
                Log.w("PicoVideo", "Failed to detach id=" + id, e);
            } finally {
                synchronized (picoLock) {
                    if (picoRetiring[index] == id) picoRetiring[index] = 0;
                }
            }
        });
        return false;
    }
    void bind(Surface surface, boolean spherical) {
        bind(surface, spherical, 0, 0, 0);
    }
    void bind(Surface surface, boolean spherical, int layerId, int expectedWidth, int expectedHeight) {
        gl.post(() -> {
            int index = spherical ? 1 : 0;
            if (layerId > 0 && requestedPicoSurface(spherical) != layerId) return;
            try {
                releaseWindow(index);
                if (layerId > 0) {
                    synchronized (picoLock) {
                        if (picoRequested[index] != layerId) return;
                        picoLayer[index] = layerId;
                    }
                    picoMode = true;
                    picoSurfaces[index] = surface; // borrowed from PXR, never call Surface.release()
                    if (surface == null || !surface.isValid()) throw new IllegalStateException("Invalid PICO Surface");
                }
                initialize();
                if (layerId > 0) depthPipeline.setPicoMode();
                if (spherical) {
                    if (surface != null) { pano=window(surface); panoWidth=dimension(pano,EGL_WIDTH); panoHeight=dimension(pano,EGL_HEIGHT); }
                } else {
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
                if (layerId > 0) {
                    int w = spherical ? panoWidth : flatWidth, h = spherical ? panoHeight : flatHeight;
                    if (w != expectedWidth || h != expectedHeight) {
                        throw new IllegalStateException("PICO EGL " + w + "x" + h +
                            " requested " + expectedWidth + "x" + expectedHeight);
                    }
                    if (requestedPicoSurface(spherical) != layerId) {
                        releaseWindow(index);
                        return;
                    }
                    Log.i("VideoOutput", "PICO EGL id=" + layerId + " " + w + "x" + h + " pano=" + spherical);
                    events.picoSurfaceState(layerId, 0);
                    if (!spherical) schedulePicoDepthPrecompile();
                }
                drawActive();
            } catch (Exception e) {
                if (layerId > 0 && picoLayer[index] == layerId) rejectPicoWindow(index, e);
                else if (layerId > 0) events.picoSurfaceState(layerId, -1);
                else error(active, e);
            }
        });
    }
    private void releaseWindow(int index) {
        EGLSurface old = index == 0 ? flat : pano;
        int id = picoLayer[index];
        if (program != 0 && old != EGL_NO_SURFACE) {
            if (id > 0) {
                // On retirement only, drain our GLES work before dropping the
                // producer. The PXR layer still owns the consumer until Unity polls true.
                glFinish();
                current(idle);
                if (!eglDestroySurface(display, old) && eglGetError() != EGL_BAD_SURFACE)
                    throw new IllegalStateException("Cannot detach PICO EGL surface " + id);
            } else dropWindow(old);
        }
        if (index == 0) { flat = EGL_NO_SURFACE; flatWidth = flatHeight = 0; }
        else { pano = EGL_NO_SURFACE; panoWidth = panoHeight = 0; }
        picoPacking[index] = 0;
        if (id > 0) {
            picoSurfaces[index] = null;
            synchronized (picoLock) { picoLayer[index] = 0; }
            Log.i("PicoVideo", "EGL detached id=" + id);
        }
    }
    private void rejectPicoWindow(int index, Exception e) {
        int id = picoLayer[index];
        Log.w("VideoOutput", "PICO window failed id=" + id, e);
        try { releaseWindow(index); }
        finally { events.picoSurfaceState(id, -1); }
    }
    void enablePicoMeshOutput() {
        gl.post(() -> {
            picoMode = picoMeshOutput = true;
            outputGeneration++;
            drawActive();
        });
    }
    void setPicoFlatFlipY(boolean enabled) {
        gl.post(() -> {
            if (picoFlatFlipY == enabled) return;
            picoFlatFlipY = enabled;
            // A paused surface has no next decoder callback. Refresh the held image.
            if (!picoSceneVideo && !panoMode && picoPanoramaVersion == 0 && flat != EGL_NO_SURFACE)
                scheduleGeometryDraw();
        });
    }
    void setPicoSceneVideo(boolean enabled) {
        gl.post(() -> {
            if (!picoMode || picoSceneVideo == enabled) return;
            picoSceneVideo = enabled;
            // Force a fresh swap acknowledgement on return, even if the
            // source packing on the old quad was identical.
            if (!enabled) picoPacking[0] = 0;
            gl.removeCallbacks(retryScene);
            sceneRetries = 18;
            Log.i("PicoVideo", "scene panel=" + enabled);
            retryScene.run();
        });
    }
    void unbindSync(boolean spherical) {
        final java.util.concurrent.CountDownLatch done = new java.util.concurrent.CountDownLatch(1);
        gl.post(() -> {
            try {
                releaseWindow(spherical ? 1 : 0);
                if (!spherical) {
                    flatLastDrawnMonoHalf = false;
                    if (pendingStereoPackingEpoch >= 0) {
                        int ack = pendingStereoPackingEpoch;
                        pendingStereoPackingEpoch = -1;
                        events.flatStereoPackingReady(ack);
                    }
                }
            } catch (RuntimeException e) {
                Log.w("VideoOutput", "unbindSync error", e);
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
    void routePicoPanorama(int version) {
        gl.post(() -> {
            gl.removeCallbacks(retryPanorama);
            picoPanoramaVersion = version;
            panoMode = true;
            outputGeneration++;
            disableMono2Stereo(true, true);
            if (syncActive) exitSyncImmediate(true);
            retryPanorama.run();
        });
    }
    void modes(boolean spherical, boolean enabled) {
        modes(spherical, enabled, 0);
    }
    void modes(boolean spherical, boolean enabled, int requiredPanoLayer) {
        gl.post(() -> {
            if (requiredPanoLayer > 0 && (picoLayer[1] != requiredPanoLayer ||
                    requestedPicoSurface(true) != requiredPanoLayer)) return;
            if (picoPanoramaVersion != 0 && (!spherical || requiredPanoLayer > 0)) {
                gl.removeCallbacks(retryPanorama);
                picoPanoramaVersion = 0;
                outputGeneration++;
            }
            panoMode=spherical; flatEnabled=enabled;
            if (spherical) {
                disableMono2Stereo(true, true);
                if (syncActive) exitSyncImmediate(true);
            }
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
            if (enhancePipeline != null) enhancePipeline.resetAllState();
            if (mono2Stereo != null && mono2Stereo.isActiveOrStarting()) {
                mono2Stereo.onSeek();
            }
            if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                depthPipeline.onDiscontinuity(outputGeneration);
                scheduleDepthPumpIfNeeded();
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
            } else {
                long now = System.nanoTime();
                if (syncActive && held != null && syncPausedAtNs > 0L) {
                    long delta = Math.max(0L, now - syncPausedAtNs);
                    held.shiftQueuedDisplayTimes(delta);
                }
                syncPausedAtNs = 0L;
                if (syncActive) {
                    scheduleHeldPresent();
                }
            }
        });
    }
    private PicoMono2StereoPipeline ensureMono2Stereo() {
        if (mono2Stereo != null) return mono2Stereo;
        if (!picoMode || bridge.IsPicoEmulator() || !PicoMono2StereoPipeline.isB3110Device()) return null;
        mono2Stereo = new PicoMono2StereoPipeline(context, gl, new PicoMono2StereoPipeline.Callbacks() {
            @Override public boolean ensureGlCurrent() {
                if (program == 0 || display == EGL_NO_DISPLAY || egl == EGL_NO_CONTEXT || idle == EGL_NO_SURFACE) {
                    return false;
                }
                current(idle);
                return true;
            }
            @Override public void onSwapVideoSurface(Input owner, Surface surface) {
                if (owner == null || !owner.live) return;
                if (surface != null) {
                    events.swapVideoSurface(owner, surface, true);
                } else if (owner.surface != null && owner.surface.isValid()) {
                    events.swapVideoSurface(owner, owner.surface, false);
                }
            }
            @Override public void onSbsFrameAvailable(Input owner, long mediaMs) {
                if (owner == null || !owner.live || owner != active) return;
                long nowNs = System.nanoTime();
                if (mediaMs >= 0L) {
                    owner.onFrameConsumed(mediaMs, nowNs);
                } else {
                    owner.frameSeq++;
                }
                lastDecoderFrameNs = nowNs;
                drawActive(true);
            }
            @Override public void onReady(Input owner, String backend, String profile, int audioSyncDelayMs) {
                mono2StereoWantFallback = false;
                events.depthStateChanged(owner, "ready", backend, profile, "");
            }
            @Override public void onFallbackToZipDepth(Input owner, String reason) {
                Log.w("VideoOutput", "B3110 Mono2Stereo fallback to ZipDepth: " + reason);
                if (mono2StereoWantFallback && owner != null && owner == active && depthOwner == owner) {
                    mono2StereoWantFallback = false;
                    enableZipDepthLocked(pendingMonoFallbackStrength, pendingMonoFallbackConvergence);
                }
            }
            @Override public void onStopped(Input owner) {
                if (owner != null) {
                    events.depthStateChanged(owner, "off", "None", "None", "");
                }
            }
        });
        return mono2Stereo;
    }
    private static float clampMonoConvergence(float convergence) {
        if (!Float.isFinite(convergence)) return NativeDepthPipeline.DEFAULT_CONVERGENCE;
        return Math.max(0.15f, Math.min(0.85f, convergence));
    }
    private boolean isMono2StereoRendering(Input input) {
        return mono2Stereo != null && input != null && input.layout == 0
            && projection == 0 && !panoMode && mono2Stereo.isRenderingFor(input);
    }
    private boolean isMono2StereoBusy() {
        return mono2Stereo != null && mono2Stereo.isActiveOrStarting();
    }
    private void disableMono2Stereo(boolean restoreVideoSurface, boolean emitStopped) {
        mono2StereoWantFallback = false;
        if (mono2Stereo != null && mono2Stereo.isActiveOrStarting()) {
            mono2Stereo.disable(restoreVideoSurface, emitStopped);
        }
    }
    private void enableZipDepthLocked(float strength, float convergence) {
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
        depthPipeline.enable(active, outputGeneration, strength, convergence);
        updateSyncState();
        if (active != null && active.live && active.frameMs >= 0) {
            drawActive(false);
        }
        scheduleDepthPumpIfNeeded();
    }
    void setOnDevice3D(boolean enabled, boolean immediateExit, float strength, float convergence) {
        gl.post(() -> {
            try {
                initialize();
                current(idle);
                if (enabled) {
                    cancelIdle3DRelease();
                    depthOwner = active;
                    PicoMono2StereoPipeline m2s = ensureMono2Stereo();
                    if (m2s != null && active != null && active.live && m2s.canAttempt(active)) {
                        if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                            depthPipeline.disable(true);
                        }
                        if (syncActive) exitSyncImmediate(true);
                        pendingMonoFallbackStrength = strength;
                        pendingMonoFallbackConvergence = convergence;
                        mono2StereoConvergence = clampMonoConvergence(convergence);
                        mono2StereoWantFallback = true;
                        if (m2s.enable(active, strength)) {
                            return;
                        }
                        mono2StereoWantFallback = false;
                    }
                    enableZipDepthLocked(strength, convergence);
                } else {
                    boolean wasMono = isMono2StereoBusy();
                    disableMono2Stereo(true, true);
                    boolean immediateDone = depthPipeline.disable(immediateExit);
                    if (wasMono || immediateDone || immediateExit) depthOwner = null;
                    boolean stateDrew = false;
                    if (immediateExit) {
                        exitSyncImmediate(true);
                    } else {
                        stateDrew = updateSyncState();
                    }
                    if ((wasMono || immediateDone) && !stateDrew && !syncActive && active != null && active.live && active.frameMs >= 0) {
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
            float clampedConv = clampMonoConvergence(convergence);
            boolean monoConvChanged = Math.abs(clampedConv - mono2StereoConvergence) > 0.0005f;
            mono2StereoConvergence = clampedConv;
            pendingMonoFallbackStrength = strength;
            pendingMonoFallbackConvergence = convergence;
            if (mono2Stereo != null) mono2Stereo.setStrength(strength);
            if (monoConvChanged && isMono2StereoRendering(active)) {
                scheduleGeometryDraw();
            }
            if (depthPipeline == null) return;
            depthPipeline.setParams(strength, convergence);
            if (depthPipeline.isRenderingActive() && active != null && active.live && active.frameMs >= 0) {
                scheduleGeometryDraw();
            }
        });
    }
    void setOnDevice3DSharpness(int level) {
        gl.post(() -> {
            picoDepthSharpness = level;
            if (depthPipeline == null) return;
            depthPipeline.setPicoDepthSharpness(level);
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
            float clampedConv = clampMonoConvergence(convergence);
            boolean monoConvChanged = Math.abs(clampedConv - mono2StereoConvergence) > 0.0005f;
            mono2StereoConvergence = clampedConv;
            pendingMonoFallbackStrength = strength;
            pendingMonoFallbackConvergence = convergence;
            if (mono2Stereo != null) mono2Stereo.setStrength(strength);
            if (monoConvChanged && isMono2StereoRendering(active)) {
                scheduleGeometryDraw();
            }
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
            if (mono2Stereo != null && mono2Stereo.isActiveOrStarting()) {
                mono2Stereo.onSeek();
            }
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
                if (mono2Stereo != null && mono2Stereo.isActiveOrStarting()) {
                    holder[0] = mono2Stereo.formatStatus(observedFlatHz, flatWidth, flatHeight);
                } else if (depthPipeline != null) {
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
            if (syncActive) updateSyncState();
            return;
        }
        try {
            current(idle);
            boolean redraw = depthPipeline.pump(active, outputGeneration, lastFlatSwapNs, syncActive && syncPlaying);
            boolean stateDrew = updateSyncState();
            if (redraw && !stateDrew && active != null && active.live && active.frameMs >= 0) {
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
            if (mono2Stereo != null && mono2Stereo.isActiveOrStarting() && !mono2Stereo.matchesSize(active)) {
                current(idle);
                if (mono2Stereo.canAttempt(active)) {
                    mono2StereoWantFallback = true;
                    mono2Stereo.enable(active, pendingMonoFallbackStrength);
                } else {
                    disableMono2Stereo(true, false);
                    enableZipDepthLocked(pendingMonoFallbackStrength, pendingMonoFallbackConvergence);
                }
            }
            if (!unityRgbHighRes) return;
            try {
                if (recreateLightingSurfaceIfNeeded(active) && active.frameMs >= 0) drawActive(true);
            } catch (RuntimeException e) { error(active, e); }
        });
    }
    static double picoFrameScale(int w, int h, int limit, boolean reduced) {
        double scale = limit > 0 ? Math.min(1.0, (double)limit / Math.max(w, h)) : 1.0;
        return reduced ? Math.min(scale, Math.sqrt((3840.0 * 2160.0) / ((double)w * h))) : scale;
    }
    private boolean reducePicoRgb(Input input, int width, int height, String reason) {
        if (input == null || input.reducedPicoRgb || (long)width * height <= 3840L * 2160L) return false;
        Log.w("PicoVideo", "AHB " + width + "x" + height + " rejected: " + reason + ", retrying at 4K pixels");
        input.reducedPicoRgb = true;
        return true;
    }
    private boolean recreateLightingSurfaceIfNeeded(Input input) {
        return recreateLightingSurfaceIfNeeded(input, false);
    }
    private boolean recreateLightingSurfaceIfNeeded(Input input, boolean sceneDepth) {
        int targetW = HardwareFrames.WIDTH;
        int targetH = HardwareFrames.HEIGHT;
        int targetMax = HardwareFrames.MAX_IMAGES;
        boolean picoVideo = (picoPanoramaVersion != 0 || ((picoMeshOutput || picoSceneVideo) && !panoMode)) &&
                input != null && input.width > 0 && input.height > 0;
        if (picoVideo) {
            // Keep native packing and the source resolution on hardware. The translated
            // swan flat mirror has a smaller AHB budget, unlike its panorama path.
            boolean reduced = input.reducedPicoRgb || (picoPanoramaVersion == 0 && bridge.IsPicoEmulator());
            int width = sceneDepth ? input.width*2 : input.width;
            double scale = picoFrameScale(width, input.height, picoMaxTexture, reduced);
            // Keep the same maximum area as the physical stereo surface.
            if (sceneDepth) scale = Math.min(scale, Math.min(7680.0 / width,
                Math.sqrt((7680.0 * 2160.0) / ((double)width * input.height))));
            targetW = Math.max(64, (int)(width * scale) & (sceneDepth ? ~3 : ~1));
            targetH = Math.max(64, (int)(input.height * scale) & ~1);
            targetMax = HardwareFrames.HIGHRES_MAX_IMAGES;
        } else if (unityRgbHighRes) {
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
        } else if (picoMode && input != null && input.width > 0 && input.height > 0 && !panoMode) {
            // Only the secondary lighting AHB. Keep the old pixel budget
            // but allocate it along the long axis of the packed source.
            float ratio = (float)Math.max(input.width,input.height) / Math.min(input.width,input.height);
            int major = ratio > 2.7f ? 1280 : ratio > 1.4f ? 960 : 672;
            int minor = ratio > 2.7f ? 360 : ratio > 1.4f ? 480 : 672;
            targetW = input.width >= input.height ? major : minor;
            targetH = input.width >= input.height ? minor : major;
        }
        if (light != EGL_NO_SURFACE && lighting != null && lighting.width == targetW && lighting.height == targetH && lighting.maxImages == targetMax) {
            return false;
        }
        dropWindow(light);
        light = EGL_NO_SURFACE;
        if (lighting != null) lighting.close();
        lighting = null;
        try {
            if (picoVideo && (long)targetW * targetH > 3840L * 2160L && android.os.Build.VERSION.SDK_INT >= 29 &&
                    !android.hardware.HardwareBuffer.isSupported(targetW, targetH, android.hardware.HardwareBuffer.RGBA_8888, 1,
                        android.hardware.HardwareBuffer.USAGE_GPU_SAMPLED_IMAGE | android.hardware.HardwareBuffer.USAGE_GPU_COLOR_OUTPUT))
                throw new IllegalStateException("unsupported RGBA buffer");
            lighting = new HardwareFrames(bridge, gl, targetW, targetH, targetMax);
            light = window(lighting.surface());
            if (picoVideo && (dimension(light, EGL_WIDTH) != targetW || dimension(light, EGL_HEIGHT) != targetH))
                throw new IllegalStateException("wrong EGL dimensions");
        } catch (RuntimeException | OutOfMemoryError failure) {
            if (!picoVideo || !reducePicoRgb(input, targetW, targetH, failure.toString())) throw failure;
            return recreateLightingSurfaceIfNeeded(input, sceneDepth);
        }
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
                case 0:
                    if (Math.abs(corner - value) <= 0.0001f) return;
                    corner = value;
                    break;
                case 1:
                    if (Math.abs(feather - value) <= 0.0001f) return;
                    feather = value;
                    break;
                case 2:
                    if (Math.abs(crop - value) <= 0.0001f) return;
                    crop = value;
                    break;
                case 3:
                    if (Math.abs(immersive - value) <= 0.0001f) return;
                    immersive = value;
                    break;
                case 4:
                    if (Math.abs(slider - value) <= 0.0001f) return;
                    slider = value;
                    break;
                case 5:
                    if (Math.abs(blur - value) <= 0.0001f) return;
                    blur = value;
                    break;
                case 6: {
                    int next = (int) value;
                    if (projection == next) return;
                    projection = next;
                    break;
                }
                case 7:
                    if (Math.abs(screenAspect - value) <= 0.0001f) return;
                    screenAspect = value;
                    break;
                case 8:
                    if (Math.abs(nativeEyeFlatten - value) <= 0.0001f) return;
                    nativeEyeFlatten = value;
                    break;
                case 9:
                    if (Math.abs(relightBlend - value) <= 0.0001f) return;
                    relightBlend = value;
                    break;
                case 10: {
                    float next = Math.max(0f, value);
                    if (Math.abs(outwardPad - next) <= 0.0001f) return;
                    outwardPad = next;
                    break;
                }
                case 11: {
                    float next = picoMode ? Math.max(0f, Math.min(1f, value)) : 1f;
                    float delta = Math.abs(roomTransmission - next);
                    if (delta < 0.0005f) return;
                    roomTransmission = next;
                    // While the decoder is actively presenting frames, small ambient
                    // luminance drifts are picked up by the next video frame (~16-33ms)
                    // without forcing extra 7680x2160 compositor swaps between frames.
                    if (picoMode && delta < 0.03f && active != null && active.live &&
                        (System.nanoTime() - lastDecoderFrameNs) < 60_000_000L) {
                        return;
                    }
                    break;
                }
                default: throw new IllegalArgumentException("Unknown video geometry parameter");
            }
            scheduleGeometryDraw();
        });
    }
    void flatPresentation(float aspect, float cornerV, float featherV, float outwardPadV,
                          float immersiveV, float sliderV, float relightV, float flattenV) {
        gl.post(() -> {
            float clampedPad = Math.max(0f, outwardPadV);
            if (Math.abs(screenAspect - aspect) <= 0.0001f &&
                Math.abs(corner - cornerV) <= 0.0001f &&
                Math.abs(feather - featherV) <= 0.0001f &&
                Math.abs(outwardPad - clampedPad) <= 0.0001f &&
                Math.abs(immersive - immersiveV) <= 0.0001f &&
                Math.abs(slider - sliderV) <= 0.0001f &&
                Math.abs(relightBlend - relightV) <= 0.0001f &&
                Math.abs(nativeEyeFlatten - flattenV) <= 0.0001f) {
                return;
            }
            screenAspect = aspect;
            corner = cornerV;
            feather = featherV;
            outwardPad = clampedPad;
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
        long interval = picoMode ? 22_000_000L : GEOMETRY_REDRAW_INTERVAL_NS;
        if (elapsed >= interval) {
            if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
            drawActive(false);
            return;
        }
        if (!geometryDrawScheduled) {
            geometryDrawScheduled = true;
            long delayMs = Math.max(1L, (interval - elapsed) / 1_000_000L);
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
                if (primary) { disableMono2Stereo(false, false); active=input; transitionNs=0; unfolding=false; foldingStart=0; outputGeneration++; }
                events.inputReady(input,input.surface);
            } catch (Exception e) { error(input,e); }
        });
    }
    private void frame(Input input) {
        if (!input.live || input.decoder==null) return;
        try {
            current(idle);
            input.decoder.updateTexImage();
            input.decoder.getTransformMatrix(input.matrix);
            long mediaMs=input.takeTime(input.decoder.getTimestamp());
            if (mediaMs < 0 || input.width <= 0 || input.height <= 0) return;
            if (picoMode) input.updateTransfer();
            long frameNowNs = System.nanoTime();
            input.onFrameConsumed(mediaMs, frameNowNs);
            if (input == active) lastDecoderFrameNs = frameNowNs;
            if (input != active && !input.ready && Math.abs(mediaMs-input.requestedMs) <= 250) {
                input.ready=true;
                events.prepared(input);
            }
            if (candidate!=null && switchIfAligned()) return;
            if (input == active && input.layout == 0 && !panoMode && flatEnabled && pulsePhase == 0
                    && depthPipeline != null && depthPipeline.isEnabled() && !syncActive) {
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
        gl.post(() -> { disableMono2Stereo(false, false); active=input; candidate=null; transitionNs=0; unfolding=false; foldingStart=0; outputGeneration++; drawActive(); });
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
        disableMono2Stereo(true, true);
        if (syncActive) flushSyncQueues(true);
        if (!present(next,true)) return false;
        foldingStart=0;
        forceCommitPending=false;
        active=next; candidate=null;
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
        if (active!=null && active.live && active.frameMs>=0) {
            try { present(active,false,updateLighting); } catch (RuntimeException e) { error(active,e); }
        }
    }
    private boolean present(Input input, boolean switched) { return present(input, switched, true); }
    private boolean present(Input input, boolean switched, boolean updateLighting) {
        final int panoramaVersion = picoPanoramaVersion;
        boolean spherical = panoramaVersion != 0 || (panoMode && pano != EGL_NO_SURFACE);
        EGLSurface target = spherical ? pano : flat;
        boolean drawCompositor = panoramaVersion == 0 && target != EGL_NO_SURFACE && (spherical || flatEnabled);
        if (drawCompositor && picoMode && picoLayer[spherical ? 1 : 0] != requestedPicoSurface(spherical))
            drawCompositor = false;
        boolean drawUnityRgb = panoramaVersion != 0 || (!spherical && (unityRgbEnabled || (picoMeshOutput && !panoMode)));
        if (!drawCompositor && !drawUnityRgb) return false;
        if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
        HeldFrames.Slot flatHeldSlot = null;
        long picoFlatSwapNs = 0L;
        if (drawCompositor && !spherical && syncActive && input == active && input.layout == 0) {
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
        // An opaque VR projection can hide an otherwise healthy underlay.
        // Draw the movie into the scene's own eye pass. Keep the window warm
        // for passthrough, and preserve the same decoder, held slot and depth.
        final boolean mono3d = !spherical && isMono2StereoRendering(input);
        final boolean scene = picoSceneVideo && !spherical && !panoMode &&
                (drawCompositor || picoMeshOutput);
        final boolean sceneZipDepth = scene && !mono3d && input.layout == 0 && flatHeldSlot != null &&
                flatHeldSlot.yTex != 0 && flatHeldSlot.uvTex != 0 && projection == 0 &&
                depthPipeline != null && depthPipeline.isRenderingActive();
        final boolean sceneStereo = sceneZipDepth || (scene && mono3d && input.layout == 0 && projection == 0);
        if (scene) {
            drawCompositor = false;
            drawUnityRgb = true;
        }
        if (drawCompositor) {
            int w = spherical ? panoWidth : flatWidth, h = spherical ? panoHeight : flatHeight;
            int index = spherical ? 1 : 0;
            // Do not split a 2D frame in half, even during a stereo track switch.
            boolean shared = picoLayer[index] != 0 && input.layout == 0 && (spherical || (!syncActive && !mono3d));
            boolean drewMonoHalf;
            long swapStartNs;
            try {
                drewMonoHalf = draw(input, target, w, h, index, switched, flatHeldSlot, shared);
                if (frameListener != null) frameListener.onFrame(input, w, h, switched, shared);
                swapStartNs = System.nanoTime();
                check(eglSwapBuffers(display, target), "compositor swap");
                if (picoMode && !spherical) {
                    gl.removeCallbacks(retryScene);
                    input.picoFlatSeq = flatHeldSlot == null ? input.frameSeq : flatHeldSlot.seq;
                    picoFlatSwapNs = System.nanoTime();
                    // Even a geometry redraw can expose a different frame
                    // (e.g. leaving held 3D while paused). Reuse the light
                    // only if we actually exported this frame to Unity.
                    if (input.picoFlatSeq != input.picoLightSeq) updateLighting = true;
                }
            } catch (RuntimeException e) {
                if (picoLayer[index] == 0) throw e;
                rejectPicoWindow(index, e);
                return false;
            }
            int packing = shared ? 1 : 2;
            if (picoLayer[index] != 0 && picoPacking[index] != packing) {
                picoPacking[index] = packing;
                events.picoSurfaceState(picoLayer[index], packing);
            }
            long nowNs = System.nanoTime();
            lastPresentNs = nowNs;
            if (picoMode) input.recordSwap(picoLayer[index], packing, w, h, spherical, nowNs, nowNs - swapStartNs,
                flatHeldSlot == null ? input.frameSeq : flatHeldSlot.seq);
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
            long presentedMs = (flatHeldSlot != null && flatHeldSlot.mediaMs >= 0L) ? flatHeldSlot.mediaMs : input.frameMs;
            events.presented(input, spherical, presentedMs, acknowledgePicoSwitch(input) || switched);
        }
        boolean wantUnityExport = (drawCompositor && updateLighting) || drawUnityRgb;
        if (wantUnityExport && drawCompositor && !drawUnityRgb && !switched && input.frameSeq > 3L) {
            // Throttle ambient-lighting AHB export to 20 Hz during active 60fps flat overlay playback so
            // Unity's Vulkan thread + Adreno GPU aren't saturated by 60 redundant 1280x360 imports/sec.
            if (!picoMode && (System.nanoTime() - lastLightingExportNs) < FLAT_LIGHTING_EXPORT_INTERVAL_NS) {
                wantUnityExport = false;
            }
        }
        boolean unitySwapped = false;
        if (wantUnityExport) {
            recreateLightingSurfaceIfNeeded(input,sceneStereo);
            boolean unityOnly = !drawCompositor;
            // In frame-synced 3D the decoder can be several frames ahead of
            // the display. Sample the same Y/UV slot that just reached EGL,
            // including its timestamps. Full RGB depth input stays live.
            HeldFrames.Slot displayed = picoMode && (scene || (!unityOnly && !unityRgbHighRes)) && !spherical
                && !mono3d && flatHeldSlot != null && flatHeldSlot.yTex != 0 && flatHeldSlot.uvTex != 0 ? flatHeldSlot : null;
            final long framePts = displayed != null ? displayed.mediaMs : input.frameMs;
            final long frameSeq = displayed != null ? displayed.seq : input.frameSeq;
            Runnable onPublished = unityOnly
                ? () -> {
                    if (panoramaVersion != picoPanoramaVersion || !input.live) return;
                    if (panoramaVersion == 0 && picoMode && scene == picoSceneVideo)
                        gl.removeCallbacks(retryScene);
                    final boolean commit = picoMode ? acknowledgePicoSwitch(input) : switched;
                    lastPresentNs = System.nanoTime();
                    if (panoramaVersion != 0) {
                        gl.removeCallbacks(retryPanorama);
                        events.presented(input, true, framePts, commit);
                    } else events.presentedUnityRgb(input, framePts, commit);
                }
                : null;
            if (lighting != null && light != EGL_NO_SURFACE &&
                lighting.begin(input, frameSeq, framePts, outputGeneration,
                    unityRgbHighRes || (picoMeshOutput && !spherical && input.layout == 0), unityOnly,
                    picoMode && unityOnly, panoramaVersion, picoFlatSwapNs,
                    scene ? (sceneStereo ? 1 : input.layout) : -1, onPublished)) {
                boolean swapped = false;
                try {
                    int outMode = sceneZipDepth ? 0 : spherical ? 3 : (unityRgbHighRes && !picoMeshOutput && !scene ? 4 : 2);
                    draw(input, light, lighting.width, lighting.height, outMode, false, displayed, false);
                    // Sample the display AHB before swap, never the secondary ambient-light export.
                    if (frameListener != null && picoMode && unityOnly)
                        frameListener.onFrame(input, lighting.width, lighting.height, switched, true);
                    if (scene) lighting.beforeSceneSwap(System.nanoTime());
                    long swapStartNs = System.nanoTime();
                    check(eglSwapBuffers(display, light), "lighting swap");
                    swapped = true;
                    if (picoFlatSwapNs != 0L) input.picoLightSeq = frameSeq;
                    if (picoMode && unityOnly && switched) {
                        pendingPicoSwitch = input;
                        retryPicoSwitch(input, 20);
                    }
                    lastLightingExportNs = System.nanoTime();
                    if (scene && syncActive && depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                        depthPipeline.recordFlatSwap(lastLightingExportNs,lastFlatSwapNs,
                            displayed == null ? -1L : displayed.displayAtNs);
                        lastFlatSwapNs = lastLightingExportNs;
                    }
                    if ((panoramaVersion != 0 || picoMeshOutput || scene) && unityOnly)
                        input.recordSwap(scene ? -1 : 0, input.layout == 0 && !sceneStereo ? 1 : 2, lighting.width,
                            lighting.height, spherical, lastLightingExportNs, lastLightingExportNs - swapStartNs, frameSeq);
                    unitySwapped = true;
                } catch (RuntimeException e) {
                    if (!swapped) lighting.cancelDraw();
                    if (picoMode && unityOnly && reducePicoRgb(input, lighting.width, lighting.height, e.toString()))
                        return present(input, switched, updateLighting);
                    throw e;
                }
            }
        }
        return drawCompositor || unitySwapped;
    }
    private boolean canUseFlatMonoHalf(int output, Input input, boolean useHeld) {
        return !picoMode && output == 0 && flatMonoHalfAllowed && input != null && input.layout == 0
            && !useHeld && !isMono2StereoBusy() && (depthPipeline == null || !depthPipeline.isActiveOrExiting())
            && pulsePhase == 0 && !unfolding && foldingStart == 0 && transitionNs == 0;
    }
    private boolean draw(Input input,EGLSurface target,int w,int h,int output,boolean switched,HeldFrames.Slot heldSlot,boolean sharedMono) {
        // Scene depth also uses output 0, but renders into the Unity buffer (light).
        // Only the flat compositor window needs the headset's Y correction.
        boolean flipFlat = picoMode && picoFlatFlipY && output == 0 && target == flat;
        if (output == 0 && pulsePhase != 0) {
            sampleSyncPulseValues(System.nanoTime());
        }
        boolean useMono3d = (output == 0 || output == 2) && isMono2StereoRendering(input);
        boolean useHeld = !useMono3d && (output == 0 || (picoMode && output == 2)) && syncActive &&
            heldSlot != null && heldSlot.yTex != 0 && heldSlot.uvTex != 0;
        if (output == 0 && useHeld && input.layout == 0 && projection == 0 && depthPipeline != null && depthPipeline.isRenderingActive()) {
            current(target);
            boolean sceneDepth = picoMode && target == light;
            if (picoMode) glBindFramebuffer(GL_FRAMEBUFFER, 0);
            float aspect = screenAspect > 0 ? screenAspect : input.aspect();
            depthPipeline.drawForwardMeshStereo(
                w, h, hasDepthBuffer, sceneDepth || flipFlat,
                heldSlot.yTex, heldSlot.uvTex,
                1f / Math.max(1, input.width), 1f / Math.max(1, input.height),
                aspect, sceneDepth ? 0f : corner, sceneDepth ? 0f : feather, crop,
                immersive, slider, relightBlend, outwardPad, roomTransmission, blur, syncPulse, syncWave,
                sceneDepth ? 1.0f : pictureSaturation
            );
            return false;
        }
        boolean useMonoHalf = canUseFlatMonoHalf(output, input, useHeld) && w >= 4;
        int drawW = useMonoHalf ? (w / 2) : w;
        int activeSrMode = 0;
        float activeSrStrength = 0f;
        boolean animeLumaReady = false;
        if (output == 0 && !useMono3d && enhancePipeline != null && enhancePipeline.srMode() > 0 && projection == 0 && blur <= 0.0001f) {
            activeSrMode = enhancePipeline.srMode();
            activeSrStrength = enhancePipeline.srStrength();
            // On high-pixel-count targets (e.g. PICO Space Pro 7680x2160 = 16.6M px), running 12-tap OES
            // SGSR directly per fragment costs ~199M OES YUV->RGB fetches/frame (>21ms, dropping 90->22 FPS).
            // Run SR once at capped source/1080p resolution into an RGBA8 FBO, then sample 1 tap per pixel.
            boolean highPixelTarget = (long) drawW * h > 6_000_000L;
            if (useHeld) {
                if (highPixelTarget) {
                    activeSrMode = NativeVideoEnhancePipeline.SR_MODE_OFF;
                } else if (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN) {
                    activeSrMode = NativeVideoEnhancePipeline.SR_MODE_SGSR;
                }
            } else if (highPixelTarget) {
                current(idle);
                if (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN && input.layout == 0) {
                    animeLumaReady = enhancePipeline.prepareAnimeLuma(input, outputGeneration);
                    if (animeLumaReady && enhancePipeline.prepareAnimePrepassRgb(input, outputGeneration)) {
                        activeSrMode = NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB;
                    } else if (enhancePipeline.preparePrepassRgb(input, outputGeneration, activeSrStrength)) {
                        activeSrMode = NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB;
                    } else {
                        activeSrMode = NativeVideoEnhancePipeline.SR_MODE_OFF;
                    }
                } else {
                    activeSrMode = enhancePipeline.preparePrepassRgb(input, outputGeneration, activeSrStrength)
                        ? NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB
                        : NativeVideoEnhancePipeline.SR_MODE_OFF;
                }
            } else if (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN && input.layout == 0) {
                current(idle);
                animeLumaReady = enhancePipeline.prepareAnimeLuma(input, outputGeneration);
                if (!animeLumaReady) activeSrMode = NativeVideoEnhancePipeline.SR_MODE_SGSR;
            }
        }
        float t = transitionNs > 0 ? Math.min(1f, (float) (System.nanoTime() - transitionStart) / transitionNs) : 1f;
        float flatten = foldingStart != 0 && input == active ? Math.min(1f, (float) (System.nanoTime() - foldingStart) / Math.max(1L, requestedTransitionNs)) : unfolding ? 1f - t : 0f;
        if (t >= 1f) { transitionNs = 0; unfolding = false; }
        float effectiveFlatten = picoPanoramaVersion != 0 ? 0f : Math.max(nativeEyeFlatten, output == 0 ? flatten : 0f);
        boolean waveActive = output == 0 && input.layout > 0 && effectiveFlatten > 0.0005f && effectiveFlatten < 1.0f;
        boolean useInlineSgsr = output == 0 && blur <= 0.0001f && !waveActive &&
            (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_SGSR || activeSrMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN);
        boolean useFastFlat = fastFlatProgram != null && output == 0 && projection == 0 && !useHeld &&
            blur <= 0.0001f && !waveActive && syncPulse <= 0.001f && !useInlineSgsr;
        FlatProgram prog = useFastFlat ? fastFlatProgram : (useInlineSgsr ? ensureSgsrProgram() : mainProgram);
        int[] u = prog.uniform;

        current(target);
        if (picoMode) glBindFramebuffer(GL_FRAMEBUFFER, 0);
        glViewport(0, 0, drawW, h);
        glUseProgram(prog.id);
        // The same program also draws lighting and virtual scenes in this frame.
        glUniform1f(prog.targetY, flipFlat ? -1f : 1f);
        int sampleTexture = useMono3d ? mono2Stereo.sbsTextureId() : input.texture;
        float[] sampleMatrix = useMono3d ? mono2Stereo.sbsMatrix() : input.matrix;
        float effectiveLayout = useMono3d ? 1f : input.layout;
        int sampleW = useMono3d ? mono2Stereo.sbsWidth() : input.width;
        int sampleH = useMono3d ? mono2Stereo.sbsHeight() : input.height;
        int effectiveHdr = useMono3d ? mono2Stereo.resolveHdrTransfer(input.hdrTransfer) : input.hdrTransfer;
        glActiveTexture(GL_TEXTURE0); glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, sampleTexture);
        glVertexAttribPointer(prog.position, 2, GL_FLOAT, false, 0, quad); glEnableVertexAttribArray(prog.position);
        if (u[0] >= 0) glUniform1i(u[0], 0);
        float aspect = projection != 0 ? 14f / 9f : input.aspect();
        if (u[1] >= 0) glUniform1f(u[1], output == 0 && screenAspect > 0 ? screenAspect : aspect);
        if (u[2] >= 0) glUniform1f(u[2], corner);
        if (u[3] >= 0) glUniform1f(u[3], feather);
        float effectiveCrop = useMono3d && output == 0
            ? Math.max(0f, Math.min(0.05f, crop + (mono2StereoConvergence - NativeDepthPipeline.DEFAULT_CONVERGENCE) * 0.042857f))
            : crop;
        if (u[4] >= 0) glUniform1f(u[4], effectiveCrop);
        if (u[5] >= 0) glUniform1f(u[5], effectiveLayout);
        if (u[6] >= 0) glUniform2f(u[6], 1f / Math.max(1, sampleW), 1f / Math.max(1, sampleH));
        if (u[7] >= 0) glUniformMatrix4fv(u[7], 1, false, sampleMatrix, 0);
        if (u[8] >= 0) glUniform1f(u[8], 1f);
        if (u[14] >= 0) glUniform1f(u[14], effectiveFlatten);
        if (u[15] >= 0) glUniform2f(u[15], 0f, 0f);
        if (u[9] >= 0) glUniform1f(u[9], output);
        if (u[10] >= 0) glUniform1f(u[10], immersive);
        if (u[11] >= 0) glUniform1f(u[11], slider);
        if (u[12] >= 0) glUniform1f(u[12], projection);
        if (u[13] >= 0) glUniform1f(u[13], 120);
        if (u[16] >= 0) glUniform1f(u[16], panoDisparity);
        if (u[17] >= 0) glUniform1f(u[17], panoZoom);
        if (u[18] >= 0) glUniform1f(u[18], relightBlend);
        if (prog.blur >= 0) glUniform1f(prog.blur, blur);
        if (u[19] >= 0 && depthPipeline != null) {
            glActiveTexture(GL_TEXTURE1);
            glBindTexture(GL_TEXTURE_2D, depthPipeline.activeWarpMapTexture());
            glUniform1i(u[19], 1);
        }
        if (u[20] >= 0 && depthPipeline != null) {
            glActiveTexture(GL_TEXTURE2);
            glBindTexture(GL_TEXTURE_2D, depthPipeline.cutGuardTexture());
            glUniform1i(u[20], 2);
        }
        if (u[21] >= 0) glUniform1f(u[21], 0f);
        if (u[22] >= 0) glUniform1f(u[22], 0f);
        if (u[23] >= 0) glUniform1f(u[23], 1f);
        if (u[24] >= 0) glUniform1f(u[24], 0f);
        if (u[25] >= 0 && depthPipeline != null) glUniform2f(u[25], depthPipeline.warpWidth(), depthPipeline.warpHeight());
        int fallbackTex = depthPipeline != null ? depthPipeline.whiteGuardTexture() : 0;
        if (u[26] >= 0) glUniform1f(u[26], useHeld ? 1f : 0f);
        if (u[27] >= 0) {
            glActiveTexture(GL_TEXTURE3);
            glBindTexture(GL_TEXTURE_2D, useHeld ? heldSlot.yTex : fallbackTex);
            glUniform1i(u[27], 3);
        }
        if (u[28] >= 0) {
            glActiveTexture(GL_TEXTURE4);
            glBindTexture(GL_TEXTURE_2D, useHeld ? heldSlot.uvTex : fallbackTex);
            glUniform1i(u[28], 4);
        }
        if (u[29] >= 0) glUniform1f(u[29], output == 0 ? syncPulse : 0f);
        if (u[30] >= 0) glUniform1f(u[30], output == 0 ? syncWave : 0f);
        if (u[31] >= 0) glUniform1f(u[31], output == 0 ? outwardPad : 0f);
        if (u[32] >= 0) glUniform1f(u[32], sharedMono ? 1f : 0f);
        if (u[33] >= 0) glUniform1f(u[33], picoMode && output == 1 && projection == 2 ? 1f : 0f);
        if (u[34] >= 0) glUniform1f(u[34], roomTransmission);
        if (u[35] >= 0) {
            boolean shrinkLight = picoMode && output == 2 && !picoMeshOutput && !picoSceneVideo && !unityRgbHighRes
                && (sampleW >= 1.5f * w || sampleH >= 1.5f * h);
            glUniform2f(u[35], shrinkLight ? 1f / w : 0f, shrinkLight ? 1f / h : 0f);
        }
        if (prog.hdr >= 0) glUniform1f(prog.hdr, effectiveHdr);
        if (prog.alphaA >= 0 || prog.alphaB >= 0) {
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
            if (prog.alphaA >= 0) glUniform4f(prog.alphaA, alphaK, alphaQ, alphaFeather, alphaSep);
            if (prog.alphaB >= 0) glUniform4f(prog.alphaB, alphaInnerRatio, alphaF0, alphaKRel, rel);
        }
        if (prog.monoHalf >= 0) glUniform1f(prog.monoHalf, useMonoHalf ? 1f : 0f);
        if (prog.srMode >= 0) glUniform1f(prog.srMode, activeSrMode);
        if (prog.srStrength >= 0) glUniform1f(prog.srStrength, activeSrStrength);
        if (prog.srLuma >= 0) {
            glActiveTexture(GL_TEXTURE5);
            int srTex = (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB && enhancePipeline != null)
                ? enhancePipeline.prepassRgbTexture()
                : (animeLumaReady && enhancePipeline != null ? enhancePipeline.animeLumaTexture() : fallbackTex);
            glBindTexture(GL_TEXTURE_2D, srTex);
            glUniform1i(prog.srLuma, 5);
        }
        // Apply saturation only to direct compositor layers (0=flat, 1=pano); Unity RGB/lighting
        // outputs (output >= 2) stay neutral so Unity shaders apply _VideoSaturation once without doubling.
        if (prog.saturation >= 0) glUniform1f(prog.saturation, output < 2 ? pictureSaturation : 1.0f);
        glActiveTexture(GL_TEXTURE0);
        glDrawArrays(GL_TRIANGLE_STRIP,0,4);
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
            if (pendingPicoSwitch == input) pendingPicoSwitch = null;
            if (active==input) {
                active=null;
                gl.removeCallbacks(retryScene);
                if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
                cancelIdle3DRelease();
                disableMono2Stereo(false, false);
                if (syncActive || pulsePhase != 0 || (held != null && held.count > 0)) exitSyncImmediate(true);
                if (depthPipeline != null) depthPipeline.releaseIdleResources();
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
            pendingPicoSwitch = null;
            gl.removeCallbacks(retryPanorama);
            picoPanoramaVersion = 0;
            if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
            if (depthPumpScheduled) { gl.removeCallbacks(depthPump); depthPumpScheduled = false; depthPumpDueNs = 0L; }
            gl.removeCallbacks(depthWakeupTask);
            depthWakeupPending.set(false);
            cancelHeldCallbacks();
            cancelIdle3DRelease();
            if (syncPulseScheduled) { gl.removeCallbacks(syncPulseTick); syncPulseScheduled = false; }
            if (egl!=EGL_NO_CONTEXT) {
                current(idle);
                exitSyncImmediate(true);
                if (held != null) { held.releasePrograms(); held = null; }
                if (mono2Stereo != null) { mono2Stereo.dispose(); mono2Stereo = null; }
                if (enhancePipeline != null) { enhancePipeline.dispose(); enhancePipeline = null; }
                if (depthPipeline!=null) { depthPipeline.dispose(); depthPipeline=null; }
                releaseWindow(0); releaseWindow(1); dropWindow(light);
                if (lighting!=null) lighting.close();
                if (fastFlatProgram != null) { glDeleteProgram(fastFlatProgram.id); fastFlatProgram = null; }
                if (sgsrProgram != null) { glDeleteProgram(sgsrProgram.id); sgsrProgram = null; }
                sgsrProgramAttempted = false;
                if (mainProgram != null) { glDeleteProgram(mainProgram.id); mainProgram = null; }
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
                            displayRefreshHz, vsyncPeriodNs / 1_000_000.0, avgMs, obsHz, syncDelayMs, picoMode ? 0L : VSYNC_GPU_PHASE_OFFSET_MS));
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
        long delayMs = VSYNC_GPU_PHASE_OFFSET_MS;
        if (picoMode) {
            delayMs = picoSceneVideo && !panoMode && picoPanoramaVersion == 0 && lighting != null
                ? lighting.sceneDelayMs(active, outputGeneration, refNs + vsyncPeriodNs / 2L - System.nanoTime())
                : 0L;
            if (delayMs == 0L) {
                onPresentHeld(refNs);
                return;
            }
        }
        // Keep the original cutoff for A/V sync. The existing phased callback
        // is cancelled on pause, seek, generation reset and disposal.
        pendingVsyncRefNs = refNs;
        if (heldPhaseDelayed) {
            gl.removeCallbacks(presentHeldPhased);
        }
        heldPhaseDelayed = true;
        gl.postDelayed(presentHeldPhased, delayMs);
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

    private void exitSync(boolean clearPulse, boolean releasePool) {
        syncActive = false;
        SpatialAudio.setSyncDelayMs(0);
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
            SpatialAudio.setSyncDelayMs(syncDelayMs + (!picoMode && choreographer != null ? (int) VSYNC_GPU_PHASE_OFFSET_MS : 0));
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
            if (picoMode && !picoSceneVideo && !picoMeshOutput) {
                // On PICO's independent flat quad, PicoPackingVeil renders the single
                // screen-aperture optical wave around the packing handoff; skip the
                // underlay syncPulse wave so opening 3D does not show a double wave.
                pulsePhase = 0;
                pulsePeakDone = false;
                syncPulse = 0f;
                syncWave = 0f;
            } else {
                long now = System.nanoTime();
                pulsePhase = 1;
                pulsePeakDone = true;
                pulseStartNs = now;
                pulsePeakNs = now;
                syncPulse = 1f;
                syncWave = 0f;
                pulseFadeStartNs = syncPlaying ? 0L : now;
                scheduleSyncPulseTick();
            }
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
        if (depthPipeline == null) return false;
        boolean wantEnter = depthPipeline.isEnabled() && !syncActive
            && active != null && active.live && active.frameMs >= 0 && active.layout == 0 && !panoMode && flatEnabled
            && active.width >= 64 && active.height >= 64;
        if (wantEnter) {
            if (!isEs3) {
                depthPipeline.failAndStop("GLES 3.0 required for frame-sync 3D");
                return false;
            }
            enterSyncNow();
            return false;
        }
        if (syncActive && !depthPipeline.isActiveOrExiting()) {
            // depthMix has already faded cleanly to 0; exit frame-sync immediately while retaining
            // the HeldFrames pool for 20s so toggling 2D<->3D incurs zero reallocation stutter.
            exitSync(true, false);
            if (active != null && active.live && active.frameMs >= 0) {
                drawActive(false);
                return true;
            }
            return false;
        }
        if (!syncActive && pulsePhase == 1 && !depthPipeline.isEnabled()) {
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
            "void main() {\n" +
            "    vec2 oesUv = (uTransform * vec4(vUv.x, 1.0 - vUv.y, 0.0, 1.0)).xy;\n" +
            "    vec3 rgb = texture2D(uOesTex, oesUv).rgb;\n" +
            "    float y = dot(rgb, vec3(0.2126, 0.7152, 0.0722));\n" +
            "    gl_FragColor = vec4(y, 0.0, 0.0, 1.0);\n" +
            "}\n";
        private static final String COPY_UV_FS =
            "#extension GL_OES_EGL_image_external : require\n" +
            "precision highp float;\n" +
            "uniform samplerExternalOES uOesTex;\n" +
            "uniform mat4 uTransform;\n" +
            "varying vec2 vUv;\n" +
            "void main() {\n" +
            "    // Half-res UV texel centers sit exactly between 2x2 source pixels; hardware GL_LINEAR\n" +
            "    // averages all 4 source texels in 1 tap (4x fewer OES fetches, mathematically identical).\n" +
            "    vec2 oesUv = (uTransform * vec4(vUv.x, 1.0 - vUv.y, 0.0, 1.0)).xy;\n" +
            "    vec3 rgb = texture2D(uOesTex, oesUv).rgb;\n" +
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
        private int copyYHdr, copyUvHdr;
        private String colorCopy(String shader) {
            return shader.replace("void main()", hdrSource + "void main()")
                    .replace("texture2D(uOesTex, oesUv).rgb", "toSdr(texture2D(uOesTex, oesUv).rgb)");
        }
        private int copyYProg, copyYPos, copyYOes, copyYTransform;
        private int copyUvProg, copyUvPos, copyUvOes, copyUvTransform;
        private final int[] lookupPair = new int[2];

        private void ensurePrograms() {
            if (copyYProg != 0 && copyUvProg != 0) return;
            copyYProg = link(HELD_QUAD_VS, colorCopy(COPY_Y_FS));
            copyYHdr = glGetUniformLocation(copyYProg, "uHdrTransfer");
            copyYPos = glGetAttribLocation(copyYProg, "aPosition");
            copyYOes = glGetUniformLocation(copyYProg, "uOesTex");
            copyYTransform = glGetUniformLocation(copyYProg, "uTransform");

            copyUvProg = link(HELD_QUAD_VS, colorCopy(COPY_UV_FS));
            copyUvHdr = glGetUniformLocation(copyUvProg, "uHdrTransfer");
            copyUvPos = glGetAttribLocation(copyUvProg, "aPosition");
            copyUvOes = glGetUniformLocation(copyUvProg, "uOesTex");
            copyUvTransform = glGetUniformLocation(copyUvProg, "uTransform");
        }

        private int link(String vsSrc, String fsSrc) {
            int vs = shader(GL_VERTEX_SHADER, vsSrc);
            int fs = shader(GL_FRAGMENT_SHADER, fsSrc);
            int p = glCreateProgram();
            glAttachShader(p, vs);
            glAttachShader(p, fs);
            glLinkProgram(p);
            glDeleteShader(vs);
            glDeleteShader(fs);
            int[] ok = new int[1];
            glGetProgramiv(p, GL_LINK_STATUS, ok, 0);
            if (ok[0] == 0) {
                String log = glGetProgramInfoLog(p);
                glDeleteProgram(p);
                throw new IllegalStateException("HeldFrames shader link failed: " + log);
            }
            return p;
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
            // A full 7680x4320 Y+UV frame occupies ~47.5 MiB. Allow all 14 slots on Space Pro.
            long budget = picoMode ? 704L * 1024L * 1024L : MAX_BYTES;
            int n = (int) Math.min(MAX_SLOTS, budget / Math.max(1L, frameBytes));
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
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, input.texture);
            glVertexAttribPointer(copyYPos, 2, GL_FLOAT, false, 0, quad);
            glEnableVertexAttribArray(copyYPos);
            glUniform1i(copyYOes, 0);
            glUniform1f(copyYHdr, input.hdrTransfer);
            glUniformMatrix4fv(copyYTransform, 1, false, input.matrix, 0);
            glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

            glBindFramebuffer(GL_FRAMEBUFFER, s.uvFbo);
            glViewport(0, 0, uvWidth, uvHeight);
            glUseProgram(copyUvProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, input.texture);
            glVertexAttribPointer(copyUvPos, 2, GL_FLOAT, false, 0, quad);
            glEnableVertexAttribArray(copyUvPos);
            glUniform1i(copyUvOes, 0);
            glUniform1f(copyUvHdr, input.hdrTransfer);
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
